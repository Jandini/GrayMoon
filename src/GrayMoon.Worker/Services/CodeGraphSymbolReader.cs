using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services;

/// <summary>A bounded answer of CodeGraph, with what it can be trusted for.</summary>
public sealed record CodeSymbolAnswer(
    CodeSymbolOutcome Outcome,
    CodeSymbolFreshness Freshness = CodeSymbolFreshness.NotVerified,
    IReadOnlyList<CodeSymbol>? Symbols = null,
    bool IsTruncated = false,
    string? Error = null);

/// <summary>
/// Reads symbols from an existing CodeGraph index through the JSON output of its commands (<c>status</c>,
/// <c>files</c>, <c>query</c>, <c>callers</c>, <c>callees</c>). It never opens the index database, whose schema is private, and never
/// builds or updates an index. What the commands answer is recorded in <c>Fixtures/CodeGraph</c> of the Worker tests;
/// only the versions recorded there are accepted.
/// </summary>
public sealed partial class CodeGraphSymbolReader(CodeGraphCli codeGraph, IBoundedProcessRunner processes, ILogger<CodeGraphSymbolReader> logger)
{
    /// <summary>
    /// The versions the recorded output proves. A new one is added together with its recording
    /// (<c>CodeGraphLiveTests</c>): two rules below depend on how a version behaves, not only on its format.
    /// </summary>
    internal static readonly string[] SupportedVersions = ["1.6.2"];

    internal const int MaxSymbols = 200;
    private const int MaxOutputBytes = 8 * 1024 * 1024;
    private const int MaxTextLength = 200;

    /// <summary>
    /// Time for all processes of one question together, git included. The App waits longer than this
    /// (<c>CodeSymbolWorkerClient.WaitLimit</c>).
    /// </summary>
    internal TimeSpan TimeBudget { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The CLI is a <c>.cmd</c> shim on Windows, so <c>cmd.exe</c> reads the arguments too, twice. Only characters that
    /// mean nothing to it, inside or outside quotes, are passed on. The context root is never an argument: it is the
    /// working directory.
    /// </summary>
    [GeneratedRegex(@"^[\p{L}\p{Nd}_$.:#+@~,/ -]+\z")]
    private static partial Regex SafeText { get; }

    /// <summary>
    /// CodeGraph reads these as filters and applies them after it has cut the result to the limit, so a search with
    /// one can lose every hit without saying so.
    /// </summary>
    [GeneratedRegex(@"(^|\s)(kind|lang|language|path|name):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FieldFilter { get; }

    [GeneratedRegex(@"[\p{L}\p{Nd}_$.#+@~,/-]+")]
    private static partial Regex SafePathPart { get; }

    /// <param name="root">The context root that holds the index.</param>
    /// <param name="repoPath">The repository <paramref name="filePath"/> is in, at or below the root.</param>
    /// <param name="text">The name to search for, or the symbol whose relations are wanted.</param>
    /// <param name="filePath">Path in the repository, already validated. Required for every kind except Search.</param>
    /// <param name="sha">The commit the answer is wanted for; null for the current code.</param>
    public async Task<CodeSymbolAnswer> QueryAsync(
        string root, string repoPath, CodeSymbolQueryKind kind, string? text, string? filePath, string? sha, CancellationToken cancellationToken)
    {
        CodeSymbolAnswer answer;
        try
        {
            answer = await ReadAsync(root, repoPath, kind, text, filePath, sha, cancellationToken);
        }
        catch (CodeGraphReadException ex)
        {
            answer = new CodeSymbolAnswer(CodeSymbolOutcome.Failed, Error: ex.Message);
        }

        // Neither the question nor a path: the log says that and why it failed, not what was asked.
        if (answer.Outcome is CodeSymbolOutcome.Failed or CodeSymbolOutcome.UnsupportedVersion)
            logger.LogWarning("CodeGraph {Kind} query: {Outcome}. {Reason}", kind, answer.Outcome, answer.Error);
        return answer;
    }

    private async Task<CodeSymbolAnswer> ReadAsync(
        string root, string repoPath, CodeSymbolQueryKind kind, string? text, string? filePath, string? sha, CancellationToken cancellationToken)
    {
        var indexPath = filePath is null ? null : IndexPath(root, repoPath, filePath);
        if (!IsAskable(kind, text, indexPath) || (sha is not null && !GitRefArgument.IsFullCommitId(sha)))
            return new CodeSymbolAnswer(CodeSymbolOutcome.InvalidQuery);

        var executable = codeGraph.ResolveExecutable();
        if (executable is null)
            return new CodeSymbolAnswer(CodeSymbolOutcome.NotInstalled);
        if (codeGraph.IsInitRunning(root))
            return new CodeSymbolAnswer(CodeSymbolOutcome.Indexing);
        if (!CodeGraphCli.IsInitialized(root))
            return new CodeSymbolAnswer(CodeSymbolOutcome.NotIndexed);

        var cli = new Cli(processes, executable, root, Stopwatch.GetTimestamp() + (long)(TimeBudget.TotalSeconds * Stopwatch.Frequency));
        var status = ReadStatus(await cli.RunAsync(StatusArguments, cancellationToken));
        if (!SupportedVersions.Contains(status.Version))
            return new CodeSymbolAnswer(CodeSymbolOutcome.UnsupportedVersion, Error: "GrayMoon does not know this version of CodeGraph.");
        if (status.Index is not { } index || index.IsOfOtherWorktree || !IsSameFolder(root, index.ProjectPath))
            return new CodeSymbolAnswer(CodeSymbolOutcome.NotIndexed);
        if (index.State == "indexing")
            return new CodeSymbolAnswer(CodeSymbolOutcome.Indexing);

        var nodesOfFile = 0;
        if (kind == CodeSymbolQueryKind.File)
        {
            if (ReadFileNodeCount(await cli.RunAsync(FilesArguments(indexPath!), cancellationToken), indexPath!) is not { } count)
                return new CodeSymbolAnswer(CodeSymbolOutcome.NotInIndex);
            nodesOfFile = count;
        }

        var output = await cli.RunAsync(Arguments(kind, text, indexPath, index.NodeCount), cancellationToken);
        if (kind is CodeSymbolQueryKind.Callers or CodeSymbolQueryKind.Callees && IsSymbolNotFound(output, text!))
            return new CodeSymbolAnswer(CodeSymbolOutcome.NotInIndex);

        var result = kind switch
        {
            CodeSymbolQueryKind.Search => ParseSearch(output),
            CodeSymbolQueryKind.File => ParseFile(output, indexPath!, nodesOfFile),
            _ => ParseRelations(output, kind == CodeSymbolQueryKind.Callers ? "callers" : "callees", indexPath!),
        };
        if (result is null)
            return new CodeSymbolAnswer(CodeSymbolOutcome.NotInIndex);

        var (symbols, isTruncated) = result.Value;
        // A file that lost symbols on the way proves nothing; a list that is only cut to its maximum is still right.
        var isProvable = index.IsCurrent && !(kind == CodeSymbolQueryKind.File && isTruncated);
        if (sha is null)
        {
            // A reference that is not resolved yet is a caller that is missing from the answer.
            isProvable = isProvable && (kind is CodeSymbolQueryKind.Search or CodeSymbolQueryKind.File || index.PendingReferences == 0);
        }
        else
        {
            // The symbols a file declares follow from its content alone, so equal content proves them for the commit.
            // Who calls a symbol depends on every other file too, so for that nothing is ever proven.
            isProvable = isProvable && kind == CodeSymbolQueryKind.File && await IsContentOfCommitAsync(cli, repoPath, filePath!, sha, cancellationToken);
        }

        // A file can be edited and CodeGraph's own watcher can update the index at any time, so whatever the answer is
        // to prove, the state before and after the read must be the same.
        var isProven = isProvable && ReadStatus(await cli.RunAsync(StatusArguments, cancellationToken)) == status;
        var freshness = !isProven ? CodeSymbolFreshness.NotVerified : sha is null ? CodeSymbolFreshness.Current : CodeSymbolFreshness.VerifiedForCommit;
        return new CodeSymbolAnswer(CodeSymbolOutcome.Ok, freshness, symbols.Take(MaxSymbols).ToList(), isTruncated || symbols.Count > MaxSymbols);
    }

    internal static readonly string[] StatusArguments = ["status", "--json"];

    /// <summary>The filter is a start of the path; the exact path is compared on the result.</summary>
    internal static string[] FilesArguments(string indexPath) =>
        SafeStart(indexPath) is { Length: > 0 } start ? ["files", "--json", "--filter=" + start] : ["files", "--json"];

    internal static string[] Arguments(CodeSymbolQueryKind kind, string? text, string? indexPath, int nodeCount)
    {
        switch (kind)
        {
            case CodeSymbolQueryKind.Search:
                return ["query", "--json", "-l", Number(MaxSymbols + 1), "--", text!];
            case CodeSymbolQueryKind.File:
                // The filter is a part of the path and is applied after the limit, so only a limit of all nodes is sure
                // to hold the file. The exact path is compared on the result.
                return ["query", "--json", "-l", Number(Math.Max(nodeCount, 1)), "--", "path:" + SafePart(indexPath!)];
            default:
                var command = kind == CodeSymbolQueryKind.Callers ? "callers" : "callees";
                // Narrows the definitions to paths with this ending; the exact path is compared on the result.
                return [command, "--json", "-l", Number(MaxSymbols), "--file=" + SafeEnd(indexPath!), "--", text!];
        }
    }

    private static bool IsAskable(CodeSymbolQueryKind kind, string? text, string? indexPath)
    {
        var isText = text is { Length: > 0 and <= MaxTextLength } && !string.IsNullOrWhiteSpace(text) && SafeText.IsMatch(text);
        return kind switch
        {
            CodeSymbolQueryKind.Search => isText && !FieldFilter.IsMatch(text!),
            CodeSymbolQueryKind.File => indexPath is not null && SafePart(indexPath).Length > 0,
            CodeSymbolQueryKind.Callers or CodeSymbolQueryKind.Callees => isText && indexPath is not null && SafeEnd(indexPath).Length > 0,
            _ => false,
        };
    }

    /// <summary>The longest part of the path that is safe as an argument and without a space, which would end the filter.</summary>
    internal static string SafePart(string path) =>
        SafePathPart.Matches(path).Select(m => m.Value).MaxBy(p => p.Length) ?? string.Empty;

    /// <summary>The longest start of the path that is safe as an argument.</summary>
    internal static string SafeStart(string path) =>
        SafePathPart.Match(path) is { Success: true, Index: 0 } first ? first.Value : string.Empty;

    /// <summary>The longest end of the path that is safe as an argument.</summary>
    internal static string SafeEnd(string path) =>
        SafePathPart.Matches(path).LastOrDefault() is { } last && last.Index + last.Length == path.Length ? last.Value : string.Empty;

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether the file on disk has the content the commit has for this path. Git computes the id, so a checkout with
    /// other line endings still counts as the same content.
    /// </summary>
    private static async Task<bool> IsContentOfCommitAsync(Cli cli, string repoPath, string filePath, string sha, CancellationToken cancellationToken)
    {
        var inCommit = await GitObjectIdAsync(cli, repoPath, ["rev-parse", "--verify", "--quiet", $"{sha}:{filePath}"], cancellationToken);
        return inCommit is not null
               && inCommit == await GitObjectIdAsync(cli, repoPath, ["hash-object", "--", filePath], cancellationToken);
    }

    /// <summary>Through the bounded runner, which logs no arguments: they hold the path.</summary>
    private static async Task<string?> GitObjectIdAsync(Cli cli, string repoPath, string[] arguments, CancellationToken cancellationToken)
    {
        var result = await cli.Processes.RunAsync(
            new BoundedProcessRequest("git", ["--no-optional-locks", .. arguments])
            {
                WorkingDirectory = repoPath,
                MaxStdoutBytes = 4096,
                Timeout = cli.Remaining(),
                Environment = GitEnvironment(),
            },
            cancellationToken);
        var id = result.StdoutText.Trim();
        return result.ExitCode == 0 && GitRefArgument.IsFullCommitId(id) ? id : null;
    }

    /// <summary>
    /// What ties git to one repository or changes its configuration (<c>git rev-parse --local-env-vars</c>). The Worker
    /// can have inherited any of them, and an answer about another repository would prove the wrong content.
    /// </summary>
    internal static readonly string[] GitRepositoryVariables =
    [
        "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_COMMON_DIR", "GIT_CONFIG", "GIT_CONFIG_COUNT", "GIT_CONFIG_PARAMETERS",
        "GIT_DIR", "GIT_GRAFT_FILE", "GIT_IMPLICIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_NO_REPLACE_OBJECTS",
        "GIT_OBJECT_DIRECTORY", "GIT_PREFIX", "GIT_REPLACE_REF_BASE", "GIT_SHALLOW_FILE", "GIT_WORK_TREE",
    ];

    internal static Dictionary<string, string?> GitEnvironment()
    {
        var environment = GitRepositoryVariables.ToDictionary(name => name, string? (_) => null);
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GCM_INTERACTIVE"] = "never";
        environment["GIT_NO_LAZY_FETCH"] = "1";
        return environment;
    }

    internal static Dictionary<string, string?> ReadEnvironment()
    {
        var environment = GitRepositoryVariables.ToDictionary(name => name, string? (_) => null);
        // Hides git from CodeGraph. With git it only looks for changes in the root repository and misses every change in
        // the repositories below it, which that one ignores: "nothing pending" would then be wrong. Without git it
        // compares the content of every file with the index. The value is this program, a file: it can never be a git
        // directory. A folder of the Workspace could be one, because a cloned repository decides what is in it, and git
        // would then also run the programs that its configuration names.
        environment["GIT_DIR"] = Environment.ProcessPath ?? throw new CodeGraphReadException("Git cannot be hidden from CodeGraph.");
        // Without this, cmd.exe runs a node.exe and node a git.exe that lies in the Workspace instead of the installed one.
        environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        // A read must not download a missing part of the CLI or report usage.
        environment["CODEGRAPH_NO_DOWNLOAD"] = "1";
        environment["CODEGRAPH_TELEMETRY"] = "0";
        return environment;
    }

    private sealed record Cli(IBoundedProcessRunner Processes, string Executable, string Root, long Deadline)
    {
        public TimeSpan Remaining()
        {
            var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), Deadline);
            return remaining > TimeSpan.Zero ? remaining : throw new CodeGraphReadException("CodeGraph did not answer in time.");
        }

        /// <summary>The output of one command; a command that does not end well is a <see cref="CodeGraphReadException"/>.</summary>
        public async Task<string> RunAsync(string[] arguments, CancellationToken cancellationToken)
        {
            var result = await Processes.RunAsync(
                new BoundedProcessRequest(Executable, arguments)
                {
                    WorkingDirectory = Root,
                    MaxStdoutBytes = MaxOutputBytes,
                    Timeout = Remaining(),
                    Environment = ReadEnvironment(),
                },
                cancellationToken);

            if (result.TimedOut)
                throw new CodeGraphReadException("CodeGraph did not answer in time.");
            if (result.StdoutTruncated)
                throw new CodeGraphReadException("CodeGraph answered with more than GrayMoon reads.");
            if (!result.Started || result.ExitCode != 0)
                throw new CodeGraphReadException($"CodeGraph ended with exit code {result.ExitCode}.");
            return result.StdoutText;
        }
    }

    /// <param name="Index">Null when the CLI finds no index.</param>
    internal sealed record CliStatus(string? Version, IndexStatus? Index);

    /// <summary>
    /// Two equal values mean that the index did not change in between: every file that is indexed again gets a new time,
    /// also when its content is the old one again, and a file that is gone changes the counts.
    /// </summary>
    internal sealed record IndexStatus(
        string? ProjectPath, string? State, string? LastIndexed, int NodeCount, int EdgeCount, int PendingChanges, int PendingReferences, bool IsOfOtherWorktree)
    {
        /// <summary>Complete, and every file on disk has the content that is in the index.</summary>
        public bool IsCurrent => State == "complete" && PendingChanges == 0;
    }

    /// <summary>Reads only the version when it is not a supported one: the rest may look different there.</summary>
    internal static CliStatus ReadStatus(string output) => Parse(output, root =>
    {
        var version = root.GetProperty("version").GetString();
        if (!SupportedVersions.Contains(version) || !root.GetProperty("initialized").GetBoolean())
            return new CliStatus(version, null);

        var index = root.GetProperty("index");
        return new CliStatus(version, new IndexStatus(
            root.GetProperty("projectPath").GetString(),
            index.GetProperty("state").GetString(),
            root.GetProperty("lastIndexed").GetString(),
            root.GetProperty("nodeCount").GetInt32(),
            root.GetProperty("edgeCount").GetInt32(),
            root.GetProperty("pendingChanges").EnumerateObject().Sum(p => p.Value.GetInt32()),
            index.GetProperty("pendingRefs").GetInt32(),
            root.GetProperty("worktreeMismatch").ValueKind != JsonValueKind.Null));
    });

    internal static (List<CodeSymbol> Symbols, bool IsTruncated)? ParseSearch(string output) => Parse(output, root =>
    {
        var nodes = ReadNodes(root);
        return (nodes.Where(IsSymbol).ToList(), nodes.Count > MaxSymbols);
    });

    /// <summary>How many nodes the index has for the file; null when it does not hold the file.</summary>
    internal static int? ReadFileNodeCount(string output, string indexPath)
    {
        // Text with exit code 0 although JSON was asked for.
        if (!output.TrimStart().StartsWith('[') && output.Contains("No files found matching the criteria.", StringComparison.Ordinal))
            return null;

        return Parse<int?>(output, root =>
        {
            foreach (var file in root.EnumerateArray())
            {
                if (file.GetProperty("path").GetString() == indexPath)
                    return file.GetProperty("nodeCount").GetInt32();
            }

            return null;
        });
    }

    /// <param name="nodeCount">What the index has for the file. Fewer in the answer means that CodeGraph cut it.</param>
    internal static (List<CodeSymbol> Symbols, bool IsTruncated) ParseFile(string output, string indexPath, int nodeCount) => Parse(output, root =>
    {
        var nodes = ReadNodes(root).Where(n => n.Path == indexPath).ToList();
        return (nodes.Where(IsSymbol).OrderBy(n => n.Line).ToList(), nodes.Count != nodeCount);
    });

    /// <summary>Null when the file does not define the symbol; CodeGraph then answers for the other files that do.</summary>
    internal static (List<CodeSymbol> Symbols, bool IsTruncated)? ParseRelations(string output, string relation, string indexPath) =>
        Parse<(List<CodeSymbol>, bool)?>(output, root =>
        {
            var definitions = root.GetProperty("definitions").EnumerateArray()
                .Where(d => d.GetProperty("definition").GetProperty("filePath").GetString() == indexPath)
                .ToList();
            return definitions.Count == 0
                ? null
                : (definitions.SelectMany(d => d.GetProperty(relation).EnumerateArray().Select(ReadSymbol)).Distinct().ToList(),
                    definitions.Exists(d => d.GetProperty("truncated").GetBoolean()));
        });

    /// <summary>The one answer that is text with exit code 0 although JSON was asked for.</summary>
    internal static bool IsSymbolNotFound(string output, string symbol) =>
        !output.TrimStart().StartsWith('{') && output.Contains($"Symbol \"{symbol}\" not found", StringComparison.Ordinal);

    private static List<CodeSymbol> ReadNodes(JsonElement hits) =>
        hits.EnumerateArray().Select(hit => ReadSymbol(hit.GetProperty("node"))).ToList();

    private static bool IsSymbol(CodeSymbol node) => node.Kind is not ("file" or "import" or "namespace");

    private static CodeSymbol ReadSymbol(JsonElement node) => new()
    {
        Name = Text(node, "name"),
        Kind = Text(node, "kind"),
        Path = Text(node, "filePath"),
        Line = node.GetProperty("startLine").GetInt32(),
    };

    private static string Text(JsonElement node, string property) =>
        node.GetProperty(property).GetString() ?? throw new JsonException("A required value is null.");

    private static T Parse<T>(string output, Func<JsonElement, T> read)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            return read(json.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new CodeGraphReadException("CodeGraph answered in a format GrayMoon does not know.");
        }
    }

    /// <summary>
    /// The CLI looks for an index in the folders above when it finds none, and <c>cmd.exe</c> cannot start in a network
    /// folder and uses another one. Outside Windows the CLI reports its folder with links resolved.
    /// </summary>
    private static bool IsSameFolder(string root, string? reported)
    {
        if (string.IsNullOrEmpty(reported))
            return false;

        var expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var actual = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reported));
        return OperatingSystem.IsWindows()
            ? string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)
            : expected == actual
              || (RepositoryPathContainment.GetEscapeReason(root, reported) is null && RepositoryPathContainment.GetEscapeReason(reported, root) is null);
    }

    private static string IndexPath(string root, string repoPath, string filePath)
    {
        var folder = Path.GetRelativePath(root, repoPath).Replace('\\', '/');
        return folder == "." ? filePath : $"{folder}/{filePath}";
    }

    private sealed class CodeGraphReadException(string message) : Exception(message);
}
