using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>Use the supported CodeGraph CLI JSON contract, never the private SQLite schema.
/// Only explicit read operations are accepted. No indexing or source mutation is triggered here.</summary>
public sealed class ExploreCodeGraphCommand(CodeGraphCli codeGraph, ICommandLineService commandLine)
    : ICommandHandler<ExploreCodeGraphRequest, ExploreCodeGraphResponse>
{
    private const int SearchLimit = 200;
    private const int VisibleLimit = 50;
    private const int CallLimit = 30;
    private const int MaxJsonLength = 2_000_000;
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(12);

    public async Task<ExploreCodeGraphResponse> ExecuteAsync(ExploreCodeGraphRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Root) || !Directory.Exists(request.Root))
            return Result("Unavailable", "The active context folder is missing.");
        var root = Path.GetFullPath(request.Root);
        var executable = codeGraph.ResolveExecutable();
        if (executable is null) return Result("NotInstalled", "CodeGraph is not installed on the Worker.");
        if (codeGraph.IsInitRunning(root)) return Result("Indexing", "CodeGraph is indexing this context.");
        if (!CodeGraphCli.IsInitialized(root)) return Result("NotIndexed", "Enable or build CodeGraph in the workspace or feature settings.");
        if (request.Operation == "status")
        {
            if (!string.IsNullOrWhiteSpace(request.Scope) && !Within(root, Path.GetFullPath(request.Scope)))
                return Result("Unavailable", "The repository is outside the indexed context.");
            return Result("Ready");
        }

        try
        {
            if (request.Operation == "search")
            {
                if (!SafeSearch(request.Search)) return Result("InvalidQuery", "Enter a symbol name (letters, digits, spaces, dots or underscores).");
                var scope = Path.GetFullPath(request.Scope ?? root);
                if (!Within(root, scope)) return Result("Unavailable", "The repository is outside the indexed context.");
                if (!string.IsNullOrWhiteSpace(request.ProjectFile))
                {
                    var project = Path.GetFullPath(request.ProjectFile.Replace('\\', Path.DirectorySeparatorChar), scope);
                    if (!Within(scope, project)) return Result("Unavailable", "The project is outside the repository.");
                    scope = Path.GetDirectoryName(project) ?? scope;
                }
                var output = await RunAsync(executable, root, ["query", "--json", "--limit", SearchLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--", request.Search!.Trim()], cancellationToken);
                using var json = JsonDocument.Parse(output);
                return ParseSearch(json.RootElement, root, scope);
            }

            if (request.Operation == "calls" && request.Symbol is { } symbol &&
                SafeSymbol(symbol.Name) && SafeFile(symbol.FilePath) && Within(root, Path.GetFullPath(symbol.FilePath, root)))
            {
                var response = Result("Ready");
                response.Nodes.Add(symbol);
                foreach (var direction in new[] { "callers", "callees" })
                {
                    var output = await RunAsync(executable, root,
                        [direction, "--json", "--limit", CallLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--file", symbol.FilePath, "--", symbol.Name], cancellationToken);
                    using var json = JsonDocument.Parse(output);
                    if (!AppendCalls(json.RootElement, symbol, direction, response))
                        return Result("Unsupported", "CodeGraph could not resolve this exact definition unambiguously. Search again or upgrade CodeGraph.");
                }
                return response;
            }
            return Result("InvalidQuery", "Unsupported CodeGraph operation or symbol.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Do not return CLI output or paths from errors; an incompatible index or CLI is optional.
            return Result("Unavailable", "CodeGraph query failed or its JSON contract is unsupported. Check the index and installed version.");
        }
    }

    private async Task<string> RunAsync(string executable, string root, string[] args, CancellationToken ct)
    {
        var result = await commandLine.RunAsync(executable, args, root, [], ct, timeout: QueryTimeout);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout) || result.Stdout.Length > MaxJsonLength)
            throw new InvalidOperationException("CodeGraph query failed or exceeded its output budget.");
        return result.Stdout;
    }

    internal static ExploreCodeGraphResponse ParseSearch(JsonElement json, string root, string scope)
    {
        if (json.ValueKind != JsonValueKind.Array) throw new JsonException("Expected CodeGraph search array.");
        var response = Result("Ready");
        response.Truncated = json.GetArrayLength() >= SearchLimit;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in json.EnumerateArray())
        {
            if (!item.TryGetProperty("node", out var node)) throw new JsonException("Missing search node.");
            var parsed = ParseNode(node);
            if (parsed is null || !Within(scope, Path.GetFullPath(parsed.FilePath, root)) || !ids.Add(parsed.Id)) continue;
            if (response.Nodes.Count == VisibleLimit) { response.Truncated = true; break; }
            response.Nodes.Add(parsed);
        }
        if (response.Truncated) response.Message = "Bounded search; refine the symbol name for more precise results.";
        return response;
    }

    internal static bool AppendCalls(JsonElement json, CodeExplorerNode symbol, string direction, ExploreCodeGraphResponse response)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("definitions", out var definitions) ||
            definitions.ValueKind != JsonValueKind.Array) return false;
        foreach (var definition in definitions.EnumerateArray())
        {
            if (!definition.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Array ||
                roots.GetArrayLength() != 1 || roots[0].GetString() != symbol.Id) continue;
            if (!definition.TryGetProperty(direction, out var neighbors) || neighbors.ValueKind != JsonValueKind.Array) return false;
            foreach (var item in neighbors.EnumerateArray().Take(CallLimit))
            {
                var node = ParseNode(item);
                if (node is null) continue;
                if (response.Nodes.All(n => n.Id != node.Id)) response.Nodes.Add(node);
                var edge = direction == "callers" ? new CodeExplorerEdge(node.Id, symbol.Id) : new CodeExplorerEdge(symbol.Id, node.Id);
                if (!response.Edges.Contains(edge)) response.Edges.Add(edge);
            }
            response.Truncated |= neighbors.GetArrayLength() >= CallLimit ||
                definition.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True;
            response.Stale |= json.TryGetProperty("changedOnDisk", out var changed) &&
                changed.ValueKind == JsonValueKind.Array && changed.GetArrayLength() > 0;
            return true;
        }
        return false;
    }

    private static CodeExplorerNode? ParseNode(JsonElement node)
    {
        var id = ReadString(node, "id");
        var name = ReadString(node, "name");
        var kind = ReadString(node, "kind");
        var file = ReadString(node, "filePath")?.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || string.IsNullOrWhiteSpace(name) ||
            name.Length > 500 || string.IsNullOrWhiteSpace(kind) || !SafeFile(file)) return null;
        var line = node.TryGetProperty("startLine", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var value) ? value : 0;
        return new CodeExplorerNode(id, name, kind, file!, line);
    }

    private static string? ReadString(JsonElement node, string property) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool SafeSearch(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 160 &&
        value.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or ' ');
    private static bool SafeSymbol(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 160 &&
        value.All(c => char.IsLetterOrDigit(c) || c is '_' or '.');
    private static bool SafeFile(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 1000 &&
        !Path.IsPathRooted(value) && value.Split('/', '\\').All(p => p.Length > 0 && p != "." && p != "..") &&
        value.All(c => char.IsLetterOrDigit(c) || c is '/' or '\\' or '.' or '_' or '-' or ' ' or '(' or ')');
    private static bool Within(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }
    private static ExploreCodeGraphResponse Result(string outcome, string? message = null) => new() { Outcome = outcome, Message = message };
}
