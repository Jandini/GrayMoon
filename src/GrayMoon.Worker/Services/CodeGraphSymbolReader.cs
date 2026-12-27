using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services;

/// <summary>A bounded answer of CodeGraph about the current code.</summary>
public sealed record CodeSymbolAnswer(
    CodeSymbolOutcome Outcome,
    IReadOnlyList<CodeSymbol>? Symbols = null,
    bool IsTruncated = false,
    string? Error = null);

/// <summary>
/// Finds symbols by name in an existing CodeGraph index, through the JSON output of its commands <c>status</c> and
/// <c>query</c>. It never opens the index database, whose schema is private, and never builds or updates an index.
/// What the commands answer is recorded in <c>Fixtures/CodeGraph</c> of the Worker tests; only
/// the versions recorded there are accepted.
/// </summary>
public sealed partial class CodeGraphSymbolReader(CodeGraphCli codeGraph, IBoundedProcessRunner processes, ILogger<CodeGraphSymbolReader> logger)
{
    /// <summary>
    /// The versions the recorded output proves. A new one is added together with its recording
    /// (<c>CodeGraphLiveTests</c>): <see cref="FieldFilter"/> depends on how a version behaves, not only on its format.
    /// </summary>
    internal static readonly string[] SupportedVersions = ["1.6.2"];

    internal const int MaxSymbols = 200;
    private const int MaxOutputBytes = 8 * 1024 * 1024;
    private const int MaxTextLength = 200;

    /// <summary>
    /// Time for all processes of one question together. The App waits longer than this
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

    /// <param name="root">The context root that holds the index.</param>
    /// <param name="text">The name to search for.</param>
    public async Task<CodeSymbolAnswer> SearchAsync(string root, string? text, CancellationToken cancellationToken)
    {
        CodeSymbolAnswer answer;
        try
        {
            answer = await ReadAsync(root, text, cancellationToken);
        }
        catch (CodeGraphReadException ex)
        {
            answer = new CodeSymbolAnswer(CodeSymbolOutcome.Failed, Error: ex.Message);
        }

        // Neither the question nor a path: the log says that and why it failed, not what was asked.
        if (answer.Outcome is CodeSymbolOutcome.Failed or CodeSymbolOutcome.UnsupportedVersion)
            logger.LogWarning("CodeGraph query: {Outcome}. {Reason}", answer.Outcome, answer.Error);
        return answer;
    }

    private async Task<CodeSymbolAnswer> ReadAsync(string root, string? text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength || !SafeText.IsMatch(text) || FieldFilter.IsMatch(text))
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

        var (symbols, isTruncated) = ParseSearch(await cli.RunAsync(SearchArguments(text), cancellationToken));
        return new CodeSymbolAnswer(CodeSymbolOutcome.Ok, symbols.Take(MaxSymbols).ToList(), isTruncated);
    }

    internal static readonly string[] StatusArguments = ["status", "--json"];

    /// <summary>One more than is given to the App, so that a cut answer is known.</summary>
    internal static string[] SearchArguments(string text) => ["query", "--json", "-l", $"{MaxSymbols + 1}", "--", text];

    internal static Dictionary<string, string?> ReadEnvironment()
    {
        return new Dictionary<string, string?>
        {
            // Hides git from CodeGraph: a search needs nothing from it, and git would run the programs that a configuration
            // names. The value is this program, a file: it can never be a git directory. A folder of the Workspace could be
            // one, because a cloned repository decides what is in it.
            ["GIT_DIR"] = Environment.ProcessPath ?? throw new CodeGraphReadException("Git cannot be hidden from CodeGraph."),
            // Without this, cmd.exe runs a node.exe and node a git.exe that lies in the Workspace instead of the installed one.
            ["NoDefaultCurrentDirectoryInExePath"] = "1",
            // A read must not download a missing part of the CLI or report usage.
            ["CODEGRAPH_NO_DOWNLOAD"] = "1",
            ["CODEGRAPH_TELEMETRY"] = "0",
        };
    }

    private sealed record Cli(IBoundedProcessRunner Processes, string Executable, string Root, long Deadline)
    {
        private TimeSpan Remaining()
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

    internal sealed record IndexStatus(string? ProjectPath, string? State, bool IsOfOtherWorktree);

    /// <summary>Reads only the version when it is not a supported one: the rest may look different there.</summary>
    internal static CliStatus ReadStatus(string output) => Parse(output, root =>
    {
        var version = root.GetProperty("version").GetString();
        if (!SupportedVersions.Contains(version) || !root.GetProperty("initialized").GetBoolean())
            return new CliStatus(version, null);

        return new CliStatus(version, new IndexStatus(
            root.GetProperty("projectPath").GetString(),
            root.GetProperty("index").GetProperty("state").GetString(),
            root.GetProperty("worktreeMismatch").ValueKind != JsonValueKind.Null));
    });

    private static (List<CodeSymbol> Symbols, bool IsTruncated) ParseSearch(string output) => Parse(output, root =>
    {
        var nodes = root.EnumerateArray().Select(hit => ReadSymbol(hit.GetProperty("node"))).ToList();
        return (nodes.Where(IsSymbol).ToList(), nodes.Count > MaxSymbols);
    });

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
              || (RepositoryPathContainment.GetEscapeReason(root, reported, hasOtherRepositories: true) is null
                  && RepositoryPathContainment.GetEscapeReason(reported, root, hasOtherRepositories: true) is null);
    }

    private sealed class CodeGraphReadException(string message) : Exception(message);
}
