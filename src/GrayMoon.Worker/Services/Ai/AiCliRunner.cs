using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Common.Ai;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services.Ai;

/// <summary>What the Worker knows about one provider's CLI on this machine, as the Worker's own account sees it.</summary>
public sealed record AiCliAvailability(string ProviderId, bool IsInstalled, string? ExecutablePath, string? Version, bool HasNoTools, string? Problem)
{
    /// <summary>The provider adapter's <see cref="IAiCliAdapter.KnownEnvironmentVariables"/>.</summary>
    public IReadOnlyList<KnownAgentEnvironmentVariable> KnownEnvironmentVariables { get; init; } = [];
}

/// <summary>
/// The single gateway that runs a provider CLI: resolves the executable on PATH, creates an empty private folder as the
/// working directory, writes the adapter's files there, runs the process with an argument list, stdin, a timeout and
/// capped output, interprets the answer, and deletes the folder. The CLI never sees a repository path, and prompts and
/// answers are never logged; only timings, sizes and the outcome are.
/// </summary>
public sealed class AiCliRunner(IEnumerable<IAiCliAdapter> adapters, IAiCliExecutableLocator locator, IBoundedProcessRunner runner, ILogger<AiCliRunner> logger)
{
    internal const int MaxAnswerBytes = 262_144;

    /// <summary>How many CLI version probes may run at once.</summary>
    internal const int MaxConcurrentProbes = 4;
    private const int MaxStderrBytes = 16_384;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProbeCacheLifetime = TimeSpan.FromMinutes(5);

    private readonly IReadOnlyDictionary<string, IAiCliAdapter> _adapters = adapters.ToDictionary(a => a.ProviderId, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ProviderId, string? CliName), (AiCliAvailability Availability, DateTimeOffset At)> _probeCache = new();

    // Variables that would point a child at a repository or make it interactive. They are applied after the user's
    // variables (Worker page, Environment), so a listed GIT_DIR or TERM cannot undo them.
    private static readonly IReadOnlyDictionary<string, string?> ChildEnvironment = new Dictionary<string, string?>
    {
        ["GIT_DIR"] = null,
        ["GIT_WORK_TREE"] = null,
        ["GIT_INDEX_FILE"] = null,
        ["GIT_OBJECT_DIRECTORY"] = null,
        ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = null,
        ["GIT_COMMON_DIR"] = null,
        ["NO_COLOR"] = "1",
        ["TERM"] = "dumb",
    };

    public async Task<IReadOnlyList<AiCliAvailability>> ProbeAsync(bool refresh, CancellationToken cancellationToken)
    {
        var ids = AiProviderIds.All.Where(_adapters.ContainsKey).ToArray();
        var results = new AiCliAvailability[ids.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, ids.Length),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentProbes, CancellationToken = cancellationToken },
            async (index, ct) => results[index] = await ProbeOneAsync(_adapters[ids[index]], cliName: null, refresh, ct));
        return results;
    }

    /// <summary>
    /// Probes one provider. Unknown ids return null. Used by host info so each CLI shares the host probe limit.
    /// <paramref name="cliName"/> is the only executable name to look for (<see cref="AiCliRequest.CliName"/>).
    /// </summary>
    internal async Task<AiCliAvailability?> ProbeProviderAsync(string providerId, string? cliName, bool refresh, CancellationToken cancellationToken)
    {
        if (!_adapters.TryGetValue(providerId, out var adapter))
            return null;
        return await ProbeOneAsync(adapter, cliName, refresh, cancellationToken);
    }

    /// <summary>The executable names to look for: the chosen one alone, or all of the adapter's. Null when the App named one the adapter does not have.</summary>
    private static IReadOnlyList<string>? NamesToFind(IAiCliAdapter adapter, string? cliName) =>
        cliName is null ? adapter.ExecutableNames
        : adapter.ExecutableNames.Contains(cliName, StringComparer.Ordinal) ? [cliName]
        : null;

    private static string UnknownCliName(string providerId) => $"The requested CLI is not one of {AiProviderIds.DisplayName(providerId)}.";

    public async Task<AiCliOutcome> GenerateAsync(string providerId, AiCliRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var operationId = Guid.NewGuid().ToString("N");
        if (!_adapters.TryGetValue(providerId, out var adapter))
            return AiCliOutcome.Failure(AiGenerationErrorKind.Configuration, $"Unknown AI provider \"{providerId}\".");
        if (request.Model is not null && !AiProviderConfiguration.IsValidModel(request.Model))
            return AiCliOutcome.Failure(AiGenerationErrorKind.Configuration, "The model name is not valid.");
        if (EnvironmentError(request.Environment) is { } environmentError)
            return AiCliOutcome.Failure(AiGenerationErrorKind.Configuration, $"An environment variable is not valid. {environmentError}");

        if (NamesToFind(adapter, request.CliName) is not { } names)
            return AiCliOutcome.Failure(AiGenerationErrorKind.Configuration, UnknownCliName(providerId));

        var executable = locator.Find(names);
        if (executable is null)
            return AiCliOutcome.Failure(AiGenerationErrorKind.NotInstalled,
                $"{AiProviderIds.DisplayName(providerId)} CLI ({names[0]}) was not found on the Worker's PATH.");

        var workDirectory = Path.Combine(Path.GetTempPath(), "graymoon-ai", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);
        var prepareStarted = Stopwatch.GetTimestamp();
        try
        {
            var invocation = adapter.Prepare(request, workDirectory);
            foreach (var (name, content) in invocation.Files)
                await File.WriteAllTextAsync(Path.Combine(workDirectory, name), content, new UTF8Encoding(false), cancellationToken);
            var prepareMs = (long)Stopwatch.GetElapsedTime(prepareStarted).TotalMilliseconds;

            // The arguments never carry the prompt (it goes through stdin or a file), so the call itself can be shown.
            ReportToOverlay(WorkerCommandStreamKind.CommandLine, $"$ {Path.GetFileName(executable)} {FormatArguments(invocation.Arguments)}");
            var processStarted = Stopwatch.GetTimestamp();
            var result = await runner.RunAsync(new BoundedProcessRequest(executable, invocation.Arguments)
            {
                WorkingDirectory = workDirectory,
                Stdin = invocation.Stdin,
                MaxStdoutBytes = MaxAnswerBytes,
                MaxStderrBytes = MaxStderrBytes,
                Timeout = timeout,
                Environment = BuildChildEnvironment(request.Environment),
            }, cancellationToken);
            var processMs = (long)Stopwatch.GetElapsedTime(processStarted).TotalMilliseconds;

            var parseStarted = Stopwatch.GetTimestamp();
            var outcome = result switch
            {
                { StartFailure: not null } => AiCliOutcome.Failure(AiGenerationErrorKind.NotInstalled, $"{AiProviderIds.DisplayName(providerId)} CLI could not be started."),
                { TimedOut: true } => AiCliOutcome.Failure(AiGenerationErrorKind.Timeout, $"{AiProviderIds.DisplayName(providerId)} did not answer within {timeout.TotalSeconds:0} seconds."),
                { StdoutTruncated: true } => AiCliOutcome.Failure(AiGenerationErrorKind.InvalidOutput, $"{AiProviderIds.DisplayName(providerId)} answered with more output than expected."),
                _ => adapter.Interpret(result, workDirectory),
            };
            var parseMs = (long)Stopwatch.GetElapsedTime(parseStarted).TotalMilliseconds;
            outcome = WithOperationId(outcome, operationId);
            outcome = WithEnvironmentFix(adapter, request, result, outcome);
            if (outcome.EnvironmentFix is { } fix)
                logger.LogWarning(
                    "AI CLI failure has a known environment fix. OperationId={OperationId} Provider={Provider} Variable={Variable}",
                    operationId, providerId, fix.Name);

            var seconds = Stopwatch.GetElapsedTime(prepareStarted).TotalSeconds;
            ReportToOverlay(
                outcome.Error == AiGenerationErrorKind.None ? WorkerCommandStreamKind.Stdout : WorkerCommandStreamKind.Stderr,
                outcome.Error == AiGenerationErrorKind.None
                    ? $"{AiProviderIds.DisplayName(providerId)} answered in {seconds:0.0} s."
                    : $"{AiProviderIds.DisplayName(providerId)} failed after {seconds:0.0} s: {outcome.Message}");

            LogGenerationOutcome(providerId, request, executable, result, outcome, operationId, prepareMs, processMs, parseMs);
            return outcome;
        }
        finally
        {
            TryDelete(workDirectory);
        }
    }

    private void LogGenerationOutcome(
        string providerId,
        AiCliRequest request,
        string executable,
        BoundedProcessResult result,
        AiCliOutcome outcome,
        string operationId,
        long prepareMs,
        long processMs,
        long parseMs)
    {
        var classification = AiCliDiagnostics.ClassifyCompletion(result, outcome);
        var (executableName, executableKind, launcherChain) = AiCliDiagnostics.DescribeExecutable(executable);
        var (pathCategory, pathHash) = AiCliDiagnostics.PathFingerprint(executable);
        var stderrCategory = AiCliDiagnostics.ClassifyStderr(result.Stderr);
        string? cachedVersion = null;
        if (_probeCache.TryGetValue((providerId, request.CliName), out var cached))
            cachedVersion = cached.Availability.Version;
        var extractedJsonValid = outcome.Json is not null;
        var elapsedMs = prepareMs + processMs + parseMs;

        logger.LogInformation(
            "AI CLI call finished. OperationId={OperationId} Provider={Provider} ModelSet={ModelSet} PromptChars={PromptChars} ElapsedMs={ElapsedMs} PrepareMs={PrepareMs} ProcessMs={ProcessMs} ParseMs={ParseMs} ExitCode={ExitCode} Started={Started} TimedOut={TimedOut} StdoutBytes={StdoutBytes} StderrChars={StderrChars} StdoutTruncated={StdoutTruncated} ExecutableName={ExecutableName} ExecutableKind={ExecutableKind} LauncherChain={LauncherChain} PathCategory={PathCategory} PathHash={PathHash} CliVersion={CliVersion} CompletionClassification={CompletionClassification} StderrCategory={StderrCategory} ExtractedJsonValid={ExtractedJsonValid} Outcome={Outcome} WarningCode={WarningCode}",
            operationId, providerId, request.Model is not null, request.SystemPrompt.Length + request.UserPrompt.Length,
            elapsedMs, prepareMs, processMs, parseMs, result.ExitCode, result.Started, result.TimedOut,
            result.Stdout.Length, result.Stderr.Length, result.StdoutTruncated,
            executableName, executableKind, launcherChain, pathCategory, pathHash, cachedVersion,
            classification, stderrCategory, extractedJsonValid, outcome.Error, outcome.Warning?.Code);

        if (classification == AiCliDiagnostics.ClassificationRecoveredNonZeroExit)
        {
            logger.LogWarning(
                "AI CLI recovered after abnormal exit. OperationId={OperationId} Provider={Provider} ExitCode={ExitCode} CompletionClassification={CompletionClassification} StderrCategory={StderrCategory} StderrSample={StderrSample} ExecutableName={ExecutableName} ExecutableKind={ExecutableKind} LauncherChain={LauncherChain} PathCategory={PathCategory} PathHash={PathHash} CliVersion={CliVersion} ExtractedJsonValid={ExtractedJsonValid} WarningCode={WarningCode}",
                operationId, providerId, result.ExitCode, classification, stderrCategory,
                AiCliDiagnostics.RedactedStderrSample(result.Stderr),
                executableName, executableKind, launcherChain, pathCategory, pathHash, cachedVersion,
                extractedJsonValid, outcome.Warning?.Code);
            AiCliDiagnostics.TryLogCursorLauncherSnapshot(logger, executable, operationId);
            return;
        }

        // The prompt is never logged. On genuine unusable replies, log sizes and a short redacted sample — never on a recovered success.
        if (outcome.Error is AiGenerationErrorKind.InvalidOutput or AiGenerationErrorKind.ProviderFailed)
            logger.LogWarning(
                "AI CLI reply was not usable. OperationId={OperationId} Provider={Provider} Error={Error} ExitCode={ExitCode} CompletionClassification={CompletionClassification} StderrCategory={StderrCategory} StdoutChars={StdoutChars} StdoutTruncated={Truncated} StderrChars={StderrChars} Stderr={Stderr} StdoutHead={Head} StdoutTail={Tail}",
                operationId, providerId, outcome.Error, result.ExitCode, classification, stderrCategory,
                result.StdoutText.Length, result.StdoutTruncated, result.Stderr.Length,
                Preview(result.Stderr, 300), Preview(result.StdoutText, 600),
                Preview(result.StdoutText.Length > 600 ? result.StdoutText[^300..] : string.Empty, 300));
    }

    /// <summary>Why the App-supplied variables cannot be applied, or null. The App is not trusted to have checked them.</summary>
    internal static string? EnvironmentError(IReadOnlyDictionary<string, string>? environment)
    {
        if (environment is null)
            return null;
        if (environment.Count > AgentEnvironment.MaxVariables)
            return $"At most {AgentEnvironment.MaxVariables} variables can be set.";
        foreach (var (name, value) in environment)
        {
            if (AgentEnvironment.NameError(name) is { } nameError)
                return nameError;
            if (AgentEnvironment.ValueError(value) is { } valueError)
                return $"{name}: {valueError}";
        }

        return null;
    }

    /// <summary>The user's variables first, then <see cref="ChildEnvironment"/> on top.</summary>
    internal static IReadOnlyDictionary<string, string?> BuildChildEnvironment(IReadOnlyDictionary<string, string>? environment)
    {
        if (environment is null || environment.Count == 0)
            return ChildEnvironment;

        var merged = new Dictionary<string, string?>(AgentEnvironment.NameComparer);
        foreach (var (name, value) in environment)
            merged[name] = value;
        foreach (var (name, value) in ChildEnvironment)
            merged[name] = value;
        return merged;
    }

    /// <summary>
    /// Attaches the adapter's fix to a failed run that really ran (started, not timed out), unless the run already had
    /// it: from the request, or inherited from the Worker's own environment. A run that had the fix and still failed
    /// gets none, so the App's one retry can never repeat.
    /// </summary>
    private static AiCliOutcome WithEnvironmentFix(IAiCliAdapter adapter, AiCliRequest request, BoundedProcessResult result, AiCliOutcome outcome)
    {
        if (outcome.Error == AiGenerationErrorKind.None || !result.Started || result.TimedOut)
            return outcome;

        var fix = adapter.SuggestEnvironmentFix(result.Stderr + "\n" + result.StdoutText);
        if (fix is null)
            return outcome;

        string? current = null;
        if (request.Environment is not null)
        {
            foreach (var (name, value) in request.Environment)
            {
                if (AgentEnvironment.NameComparer.Equals(name, fix.Name))
                    current = value;
            }
        }

        current ??= Environment.GetEnvironmentVariable(fix.Name);
        return AgentEnvironment.IsInEffect(fix, current) ? outcome : outcome with { EnvironmentFix = fix };
    }

    private static AiCliOutcome WithOperationId(AiCliOutcome outcome, string operationId)
    {
        if (outcome.Warning is null)
            return outcome;
        return outcome with { Warning = outcome.Warning with { CorrelationId = operationId } };
    }

    private async Task<AiCliAvailability> ProbeOneAsync(IAiCliAdapter adapter, string? cliName, bool refresh, CancellationToken cancellationToken)
    {
        if (NamesToFind(adapter, cliName) is not { } names)
            return new AiCliAvailability(adapter.ProviderId, false, null, null, adapter.HasNoTools, UnknownCliName(adapter.ProviderId));

        if (!refresh
            && _probeCache.TryGetValue((adapter.ProviderId, cliName), out var cached)
            && DateTimeOffset.UtcNow - cached.At < ProbeCacheLifetime)
            return cached.Availability;

        var executable = locator.Find(names);
        AiCliAvailability availability;
        if (executable is null)
        {
            availability = new AiCliAvailability(adapter.ProviderId, false, null, null, adapter.HasNoTools,
                $"{names[0]} was not found on the Worker's PATH.");
        }
        else
        {
            var result = await runner.RunAsync(new BoundedProcessRequest(executable, ["--version"])
            {
                WorkingDirectory = Path.GetTempPath(),
                MaxStdoutBytes = 4_096,
                Timeout = ProbeTimeout,
                Environment = ChildEnvironment,
            }, cancellationToken);
            var version = result.StdoutText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            availability = result.ExitCode == 0 && !string.IsNullOrEmpty(version)
                ? new AiCliAvailability(adapter.ProviderId, true, executable, version.Length > 80 ? version[..80] : version, adapter.HasNoTools, null)
                : new AiCliAvailability(adapter.ProviderId, false, executable, null, adapter.HasNoTools,
                    $"{Path.GetFileName(executable)} --version failed; reinstall or update the CLI.");
        }

        availability = availability with { KnownEnvironmentVariables = adapter.KnownEnvironmentVariables };
        _probeCache[(adapter.ProviderId, cliName)] = (availability, DateTimeOffset.UtcNow);
        return availability;
    }

    /// <summary>Streams a line to the overlay terminal of the App job that sent the command, when there is one.</summary>
    private static void ReportToOverlay(WorkerCommandStreamKind kind, string text) =>
        CommandLineStreamAmbient.Current.Value?.Invoke(new CommandLineStreamEvent(kind, text));

    /// <summary>Shell-like echo of an argument list: empty or spaced arguments are quoted so the line reads as typed.</summary>
    internal static string FormatArguments(IEnumerable<string> arguments) =>
        LogSafe.ForLog(string.Join(' ', arguments.Select(a =>
            a.Length == 0 || a.Any(c => char.IsWhiteSpace(c) || c == '"')
                ? $"\"{a.Replace("\"", "\\\"")}\""
                : a)));

    private static string Preview(string text, int maxChars)
    {
        var oneLine = text.Replace("\r", "").Replace("\n", "\\n");
        return oneLine.Length <= maxChars ? oneLine : oneLine[..maxChars] + "...";
    }

    private void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete the AI CLI working folder {Directory}", directory);
        }
    }
}

/// <summary>Turns a failed CLI run into a short, redacted, user-facing reason.</summary>
public static partial class AiCliErrors
{
    [GeneratedRegex(@"(?i)(not logged in|log ?in|logged out|unauthori[sz]ed|authenticat|\b401\b|invalid api key|api key|credential|session expired|token expired)", RegexOptions.CultureInvariant)]
    private static partial Regex AuthPattern();

    [GeneratedRegex(@"(?i)model.{0,80}(not found|invalid|unknown|not available|unsupported|not supported|does not exist|may not exist|no access|unrecognized)|unrecognized_model|cannot use this model", RegexOptions.CultureInvariant)]
    private static partial Regex ModelPattern();

    [GeneratedRegex(@"(?i)(unknown option|unexpected argument|unrecognized (option|argument)|invalid value for|unknown feature|unknown command)", RegexOptions.CultureInvariant)]
    private static partial Regex CliPattern();

    public static AiCliOutcome FromProcess(BoundedProcessResult result) =>
        Classify(string.IsNullOrWhiteSpace(result.Stderr) ? result.StdoutText : result.Stderr + "\n" + result.StdoutText);

    public static AiCliOutcome Classify(string? text)
    {
        var sample = (text ?? string.Empty).Length > 4_096 ? text![..4_096] : text ?? string.Empty;
        var kind = ModelPattern().IsMatch(sample) ? AiGenerationErrorKind.UnsupportedModel
            : CliPattern().IsMatch(sample) ? AiGenerationErrorKind.UnsupportedCli
            : AuthPattern().IsMatch(sample) ? AiGenerationErrorKind.NotAuthenticated
            : AiGenerationErrorKind.ProviderFailed;
        return AiCliOutcome.Failure(kind, Summarize(sample, kind));
    }

    private static string Summarize(string text, AiGenerationErrorKind kind)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => !l.StartsWith("warning", StringComparison.OrdinalIgnoreCase))
            ?? string.Empty;
        line = EvidenceRedactor.LooksSecret(line) ? EvidenceRedactor.Placeholder : line;
        if (line.Length > 300)
            line = line[..300];

        var prefix = kind switch
        {
            AiGenerationErrorKind.NotAuthenticated => "The CLI is not signed in. Sign in with the CLI on the Worker machine, then retry.",
            AiGenerationErrorKind.UnsupportedModel => "The CLI does not accept the configured model. Check ai.providers in graymoon.json.",
            AiGenerationErrorKind.UnsupportedCli => "This CLI version does not support the options GrayMoon uses. Update the CLI.",
            _ => "The CLI failed.",
        };
        return line.Length == 0 ? prefix : $"{prefix} ({line})";
    }
}

/// <summary>Resolves a CLI executable by name, the way the Worker's account would start it.</summary>
public interface IAiCliExecutableLocator
{
    string? Find(IReadOnlyList<string> names);
}

/// <summary>
/// Finds a CLI on the Worker's PATH, in PATH order like a shell does. On Windows, within one folder a native <c>.exe</c>
/// wins over a <c>.cmd</c>/<c>.bat</c> shim; PowerShell-only shims are not runnable without a shell and are skipped.
/// </summary>
public sealed class PathAiCliExecutableLocator : IAiCliExecutableLocator
{
    public string? Find(IReadOnlyList<string> names)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var directories = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim().Trim('"'))
            .Where(d => d.Length > 0)
            .ToList();
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat"] : [""];

        foreach (var name in names)
        {
            foreach (var directory in directories)
            {
                foreach (var extension in extensions)
                {
                    try
                    {
                        var candidate = Path.Combine(directory, name + extension);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch (ArgumentException)
                    {
                        // A malformed PATH entry; skip it.
                    }
                }
            }
        }

        return null;
    }
}
