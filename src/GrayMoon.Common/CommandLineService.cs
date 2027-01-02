using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrayMoon.Common;

/// <summary>
/// Single place for process execution and DEBUG logging (safe parameters, elapsed ms, exit code).
/// </summary>
public sealed partial class CommandLineService(ILogger<CommandLineService> logger, IOptions<ProcessExecutionOptions> options) : ICommandLineService, ICommandLineLauncher
{
    private const int MaxLoggedStreamLength = 8_000;

    private const int MaxMirrorLineLength = 4096;

    private readonly TimeSpan _defaultTimeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.DefaultTimeoutSeconds));

    public Task<CommandLineResult> RunAsync(
        string fileName,
        string arguments,
        string? workingDirectory = null,
        string? stdin = null,
        CancellationToken cancellationToken = default,
        bool streamStderrAsStdout = false,
        bool mirrorFailureOutputAsStderr = false,
        TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        => LaunchAsync(fileName, arguments, environment: null, workingDirectory, stdin, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);

    public async Task<CommandLineResult> LaunchAsync(
        string fileName,
        string arguments,
        IReadOnlyDictionary<string, string?>? environment,
        string? workingDirectory,
        string? stdin,
        CancellationToken cancellationToken,
        bool streamStderrAsStdout,
        bool mirrorFailureOutputAsStderr,
        TimeSpan? timeout,
        TimeSpan? idleTimeout)
    {
        arguments ??= "";
        var sw = Stopwatch.StartNew();
        var cwd = string.IsNullOrEmpty(workingDirectory) ? "." : workingDirectory;
        var effectiveTimeout = timeout ?? _defaultTimeout;
        logger.LogDebug(
            "Command starting {Executable} {Parameters} cwd={WorkingDirectory}",
            fileName,
            LogSafe.ForLog(arguments),
            cwd);

        ReportAmbient(new CommandLineStreamEvent(WorkerCommandStreamKind.CommandLine, $"$ {fileName} {LogSafe.ForLog(arguments)}"));

        var suppressStreamLogging = ShouldSuppressStreamLogging(fileName, arguments);
        var suppressOverlayStdout = IsGitDataCommand(fileName, arguments);
        var stderrStreamKind = streamStderrAsStdout ? WorkerCommandStreamKind.Stdout : WorkerCommandStreamKind.Stderr;

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Without this, redirected output defaults to the ambient console codepage (e.g. an OEM
            // codepage on Windows) instead of UTF-8, mangling any non-ASCII output (em dashes, emoji,
            // accented names) from git/dotnet into mojibake.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        ApplyEnvironment(startInfo, environment);
        ApplyNonInteractiveGitEnvironment(startInfo, fileName);

        using var process = StartOrNull(startInfo, out var startFailure);
        if (process == null)
        {
            sw.Stop();
            logger.LogDebug("Command {Executable} {Parameters} completed in {ElapsedMs}ms (ExitCode=-1)", fileName, LogSafe.ForLog(arguments), sw.ElapsedMilliseconds);
            return new CommandLineResult(-1, null, startFailure);
        }

        // Timeout and stream consumers must start before any stdin write: a child that emits stdout while
        // still reading stdin can fill the OS pipe and deadlock the parent if we write-all-first.
        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var idleWatch = IdleWatch.Create(idleTimeout);
        using var linkedCts = idleWatch.Link(cancellationToken, timeoutCts.Token);
        var runToken = linkedCts.Token;

        var stdoutTask = ConsumeStreamAsync(
            process.StandardOutput,
            segment => OnStreamSegment(idleWatch, fileName, suppressStreamLogging, suppressOverlayStdout, WorkerCommandStreamKind.Stdout, segment),
            runToken);
        var stderrTask = ConsumeStreamAsync(
            process.StandardError,
            segment => OnStreamSegment(idleWatch, fileName, suppressStreamLogging, suppressOverlay: false, stderrStreamKind, segment),
            runToken);

        try
        {
            if (stdin != null)
            {
                await WriteStdinAsync(
                    fileName,
                    async () =>
                    {
                        await process.StandardInput.WriteAsync(stdin.AsMemory(), runToken);
                        process.StandardInput.Close();
                    });
            }

            await process.WaitForExitAsync(runToken);
        }
        catch (OperationCanceledException) when ((timeoutCts.IsCancellationRequested || idleWatch.IsIdle) && !cancellationToken.IsCancellationRequested)
        {
            return await HandleTimeoutAsync(process, stdoutTask, stderrTask, sw, fileName, LogSafe.ForLog(arguments), idleWatch.IsIdle && !timeoutCts.IsCancellationRequested ? idleTimeout : null, effectiveTimeout);
        }
        catch (OperationCanceledException)
        {
            KillProcessTreeSafely(process);
            throw;
        }

        var stdout = await AwaitStreamSafelyAsync(stdoutTask);
        var stderr = await AwaitStreamSafelyAsync(stderrTask);
        sw.Stop();

        logger.LogDebug("Command {Executable} {Parameters} completed in {ElapsedMs}ms (ExitCode={ExitCode})", fileName, LogSafe.ForLog(arguments), sw.ElapsedMilliseconds, process.ExitCode);

        if (mirrorFailureOutputAsStderr && process.ExitCode != 0)
            MirrorCombinedOutputAsStderr(stdout, stderr);

        return new CommandLineResult(process.ExitCode, stdout, stderr);
    }

    public Task<CommandLineResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        byte[]? stdinBytes = null,
        CancellationToken cancellationToken = default,
        bool streamStderrAsStdout = false,
        bool mirrorFailureOutputAsStderr = false,
        TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        => LaunchAsync(fileName, arguments, environment: null, workingDirectory, stdinBytes, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);

    public async Task<CommandLineResult> LaunchAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environment,
        string? workingDirectory,
        byte[]? stdinBytes,
        CancellationToken cancellationToken,
        bool streamStderrAsStdout,
        bool mirrorFailureOutputAsStderr,
        TimeSpan? timeout,
        TimeSpan? idleTimeout)
    {
        arguments ??= [];
        var sw = Stopwatch.StartNew();
        var cwd = string.IsNullOrEmpty(workingDirectory) ? "." : workingDirectory;
        var effectiveTimeout = timeout ?? _defaultTimeout;
        var loggedArguments = LogSafe.ForLog(string.Join(' ', arguments));
        logger.LogDebug(
            "Command starting {Executable} {Parameters} cwd={WorkingDirectory}",
            fileName,
            loggedArguments,
            cwd);

        ReportAmbient(new CommandLineStreamEvent(WorkerCommandStreamKind.CommandLine, $"$ {fileName} {loggedArguments}"));

        var suppressStreamLogging = ShouldSuppressStreamLogging(fileName, arguments);
        var suppressOverlayStdout = IsGitDataCommand(fileName, arguments);
        var stderrStreamKind = streamStderrAsStdout ? WorkerCommandStreamKind.Stdout : WorkerCommandStreamKind.Stderr;

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinBytes != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            // See the other RunAsync overload: force UTF-8 for redirected output so git/dotnet content
            // (e.g. git show file contents) round-trips exactly instead of via the ambient console codepage.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        ApplyEnvironment(startInfo, environment);
        ApplyNonInteractiveGitEnvironment(startInfo, fileName);

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = StartOrNull(startInfo, out var startFailure);
        if (process == null)
        {
            sw.Stop();
            logger.LogDebug("Command {Executable} {Parameters} completed in {ElapsedMs}ms (ExitCode=-1)", fileName, loggedArguments, sw.ElapsedMilliseconds);
            return new CommandLineResult(-1, null, startFailure);
        }

        // See the string-stdin overload: consumers + timeout before stdin write avoid pipe deadlocks
        // (e.g. a command fed a large stdin path list that also writes a large amount to stdout).
        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var idleWatch = IdleWatch.Create(idleTimeout);
        using var linkedCts = idleWatch.Link(cancellationToken, timeoutCts.Token);
        var runToken = linkedCts.Token;

        var stdoutTask = ConsumeStreamPreservingLineEndingsAsync(
            process.StandardOutput,
            segment => OnStreamSegment(idleWatch, fileName, suppressStreamLogging, suppressOverlayStdout, WorkerCommandStreamKind.Stdout, segment),
            runToken);
        var stderrTask = ConsumeStreamPreservingLineEndingsAsync(
            process.StandardError,
            segment => OnStreamSegment(idleWatch, fileName, suppressStreamLogging, suppressOverlay: false, stderrStreamKind, segment),
            runToken);

        try
        {
            if (stdinBytes != null)
            {
                // Write raw bytes directly to the stream so the exact NUL-delimited UTF-8 payload is
                // transmitted, bypassing any console-encoding assumptions StandardInput's StreamWriter would apply.
                await WriteStdinAsync(
                    fileName,
                    async () =>
                    {
                        await process.StandardInput.BaseStream.WriteAsync(stdinBytes, runToken);
                        await process.StandardInput.BaseStream.FlushAsync(runToken);
                        process.StandardInput.Close();
                    });
            }

            await process.WaitForExitAsync(runToken);
        }
        catch (OperationCanceledException) when ((timeoutCts.IsCancellationRequested || idleWatch.IsIdle) && !cancellationToken.IsCancellationRequested)
        {
            return await HandleTimeoutAsync(process, stdoutTask, stderrTask, sw, fileName, loggedArguments, idleWatch.IsIdle && !timeoutCts.IsCancellationRequested ? idleTimeout : null, effectiveTimeout);
        }
        catch (OperationCanceledException)
        {
            KillProcessTreeSafely(process);
            throw;
        }

        var stdout = await AwaitStreamSafelyAsync(stdoutTask);
        var stderr = await AwaitStreamSafelyAsync(stderrTask);
        sw.Stop();

        logger.LogDebug("Command {Executable} {Parameters} completed in {ElapsedMs}ms (ExitCode={ExitCode})", fileName, loggedArguments, sw.ElapsedMilliseconds, process.ExitCode);

        if (mirrorFailureOutputAsStderr && process.ExitCode != 0)
            MirrorCombinedOutputAsStderr(stdout, stderr);

        return new CommandLineResult(process.ExitCode, stdout, stderr);
    }

    /// <summary>
    /// Writes the process's stdin. A process that exits (or closes its stdin) before it has read everything breaks
    /// the pipe; that is not a failure of the run: the caller gets the process's own exit code and stderr, exactly
    /// as when the write had succeeded (a Worker fallback keys on that exit code, for example for
    /// <c>--pathspec-from-file=-</c>). Cancellation still propagates.
    /// </summary>
    private async Task WriteStdinAsync(string fileName, Func<Task> write)
    {
        try
        {
            await write();
        }
        catch (IOException ex)
        {
            logger.LogDebug(ex, "Command {Executable} closed stdin before all input was written", fileName);
        }
    }

    /// <summary>
    /// Starts the process, or returns null with a reason. A missing executable (typical for
    /// <c>dotnet-gitversion</c> on a host that has not installed it) must not throw: callers treat
    /// exit code -1 as "did not run", the same as <see cref="Process.Start(ProcessStartInfo)"/> returning null.
    /// </summary>
    private static Process? StartOrNull(ProcessStartInfo startInfo, out string failure)
    {
        try
        {
            var process = Process.Start(startInfo);
            if (process is null)
            {
                failure = "Failed to start process";
                return null;
            }

            failure = "";
            return process;
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            failure = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Called when a process's timeout elapsed without the process itself observing cancellation
    /// (e.g. no interactive prompt, stuck credential manager, or a lock file it never lets go of). Kills
    /// the process tree so the OS process/handles are actually reaped (not just abandoned), drains the
    /// already-buffered stream output for diagnostics, and returns a synthetic failed result shaped
    /// exactly like a normal non-zero-exit failure so every existing caller's <c>if (exitCode != 0)</c>
    /// handling picks it up with no changes required.
    /// </summary>
    private async Task<CommandLineResult> HandleTimeoutAsync(
        Process process,
        Task<string> stdoutTask,
        Task<string> stderrTask,
        Stopwatch sw,
        string fileName,
        string loggedArguments,
        TimeSpan? idleTimeout,
        TimeSpan timeout)
    {
        KillProcessTreeSafely(process);
        var stdout = await AwaitStreamSafelyAsync(stdoutTask);
        await AwaitStreamSafelyAsync(stderrTask);
        sw.Stop();

        var message = idleTimeout is { } idle
            ? $"Operation was stopped: no output for {idle.TotalSeconds:0}s (the process appeared stuck)."
            : $"Operation timed out after {timeout.TotalSeconds:0}s.";
        logger.LogWarning(
            "Command {Executable} {Parameters} timed out after {ElapsedMs}ms ({Reason}) and was killed",
            fileName, loggedArguments, sw.ElapsedMilliseconds, idleTimeout is { } i ? $"no output for {i.TotalSeconds:0}s" : $"limit {timeout.TotalSeconds:0}s");
        ReportAmbient(new CommandLineStreamEvent(WorkerCommandStreamKind.Stderr, message));

        return new CommandLineResult(-1, stdout, message);
    }

    private static void KillProcessTreeSafely(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort: the process may have exited between the check and the kill call, or the OS
            // may refuse the kill (already exiting) - either way there is nothing further to clean up.
        }
    }

    /// <summary>Changes for one process: a value sets the variable, null removes it.</summary>
    internal static void ApplyEnvironment(ProcessStartInfo startInfo, IReadOnlyDictionary<string, string?>? environment)
    {
        if (environment is null)
            return;
        foreach (var (key, value) in environment)
        {
            if (value is null)
                startInfo.Environment.Remove(key);
            else
                startInfo.Environment[key] = value;
        }
    }

    /// <summary>
    /// Defense in depth for non-interactive Worker/App git: if authentication is missing, fail
    /// immediately instead of hanging on a credential prompt that no one can answer.
    /// </summary>
    internal static void ApplyNonInteractiveGitEnvironment(ProcessStartInfo startInfo, string fileName)
    {
        if (!string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase))
            return;

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // Git Credential Manager ignores GIT_TERMINAL_PROMPT and can open a GUI prompt; cached credentials still work.
        startInfo.Environment["GCM_INTERACTIVE"] = "never";

        var ambient = GitProcessEnvironmentAmbient.Current.Value;
        if (ambient == null)
            return;
        foreach (var (key, value) in ambient)
            startInfo.Environment[key] = value;
    }

    /// <summary>
    /// Awaits a stream-consuming task that was cancelled alongside the process (its <see cref="StreamReader.ReadAsync"/>
    /// may throw <see cref="OperationCanceledException"/> or simply return once the killed process's pipe
    /// closes) - either way the caller only needs whatever partial output was captured before cancellation,
    /// never an exception bubbling out of a diagnostic-only read.
    /// </summary>
    private static async Task<string?> AwaitStreamSafelyAsync(Task<string> streamTask)
    {
        try
        {
            return await streamTask;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Sends a failed process's output to the overlay terminal as stderr lines. A caller that turns off
    /// <c>mirrorFailureOutputAsStderr</c> to decide for itself whether a non-zero exit is a real failure calls this
    /// when it is one.
    /// </summary>
    public static void MirrorCombinedOutputAsStderr(string? stdout, string? stderr)
    {
        EmitLines(stdout);
        EmitLines(stderr);

        void EmitLines(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.None))
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var line = raw.Length > MaxMirrorLineLength
                    ? string.Concat(raw.AsSpan(0, MaxMirrorLineLength), " …")
                    : raw;

                ReportAmbient(new CommandLineStreamEvent(WorkerCommandStreamKind.Stderr, GitHubSsoAuthorization.Redact(line) ?? line));
            }
        }
    }

    /// <summary>
    /// Same segmentation as <see cref="ConsumeStreamAsync"/> for live overlay streaming, but the returned
    /// aggregate preserves every character exactly as read (no <see cref="StringBuilder.AppendLine(string?)"/>
    /// substitution of <see cref="Environment.NewLine"/> for the original line terminator). Required for git
    /// blob/file content, where the caller needs byte-faithful text - a file authored with LF endings must not
    /// come back as CRLF just because the process is running on Windows.
    /// </summary>
    private static async Task<string> ConsumeStreamPreservingLineEndingsAsync(
        StreamReader reader,
        Action<string> onSegment,
        CancellationToken cancellationToken)
    {
        var aggregate = new StringBuilder();
        var segmentBuffer = new StringBuilder();
        var afterCr = false;
        var buffer = new char[8192];

        void FlushSegment()
        {
            if (segmentBuffer.Length == 0)
                return;

            var segment = segmentBuffer.ToString();
            segmentBuffer.Clear();
            onSegment(segment);
        }

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                aggregate.Append(c);

                if (c == '\r')
                {
                    FlushSegment();
                    afterCr = true;
                }
                else if (c == '\n')
                {
                    if (afterCr)
                        afterCr = false;
                    else
                        FlushSegment();
                }
                else
                {
                    if (afterCr)
                        afterCr = false;
                    segmentBuffer.Append(c);
                }
            }
        }

        FlushSegment();
        return aggregate.ToString();
    }

    /// <summary>
    /// Reads stdout/stderr in small chunks and splits on <c>\n</c>, <c>\r\n</c>, and bare <c>\r</c>.
    /// Git clone/fetch progress uses carriage returns without newlines; <see cref="StreamReader.ReadLineAsync"/> would buffer until a newline and look "stuck".
    /// </summary>
    private static async Task<string> ConsumeStreamAsync(
        StreamReader reader,
        Action<string> onSegment,
        CancellationToken cancellationToken)
    {
        var aggregate = new StringBuilder();
        var segmentBuffer = new StringBuilder();
        var afterCr = false;
        var buffer = new char[8192];

        void FlushSegment()
        {
            if (segmentBuffer.Length == 0)
                return;

            var segment = segmentBuffer.ToString();
            segmentBuffer.Clear();
            aggregate.AppendLine(segment);
            onSegment(segment);
        }

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (c == '\r')
                {
                    FlushSegment();
                    afterCr = true;
                }
                else if (c == '\n')
                {
                    if (afterCr)
                        afterCr = false;
                    else
                        FlushSegment();
                }
                else
                {
                    if (afterCr)
                        afterCr = false;
                    segmentBuffer.Append(c);
                }
            }
        }

        FlushSegment();
        return aggregate.ToString();
    }

    private static string TruncateForLog(string text)
    {
        if (text.Length <= MaxLoggedStreamLength)
            return text;

        var omitted = text.Length - MaxLoggedStreamLength;
        return $"{text[..MaxLoggedStreamLength]} ... (truncated, {omitted} chars omitted)";
    }

    /// <summary>
    /// Git diff/show file-content commands can return large payloads; skip per-line DEBUG stream logs while
    /// still capturing stdout/stderr on the result and forwarding to any ambient overlay sink.
    /// </summary>
    private static bool ShouldSuppressStreamLogging(string fileName, string arguments)
    {
        if (!string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryGetGitSubcommand(arguments, out var subcommandAndRest))
            return false;

        if (subcommandAndRest.StartsWith("diff", StringComparison.Ordinal)
            && (subcommandAndRest.Length == 4 || subcommandAndRest[4] == ' '))
            return true;

        if (subcommandAndRest.StartsWith("status", StringComparison.Ordinal)
            && (subcommandAndRest.Length == 6 || subcommandAndRest[6] == ' '))
            return true;

        if (IsListingForParser(subcommandAndRest))
            return true;

        if (!subcommandAndRest.StartsWith("show ", StringComparison.Ordinal))
            return false;

        return subcommandAndRest.AsSpan(5).IndexOf(':') >= 0;
    }

    private static bool ShouldSuppressStreamLogging(string fileName, IReadOnlyList<string> arguments)
    {
        if (!string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase))
            return false;

        var subIdx = FindGitSubcommandIndex(arguments);
        if (subIdx < 0)
            return false;

        var subcommand = arguments[subIdx];
        if (subcommand is "diff" or "diff-tree" or "status")
            return true;

        // NUL-delimited output is data for a parser: commits with every path they changed, or every file of the repository.
        if (subcommand is "log" or "ls-files" or "ls-tree" && arguments.Contains("-z"))
            return true;

        if (!string.Equals(subcommand, "show", StringComparison.Ordinal))
            return false;

        for (var i = subIdx + 1; i < arguments.Count; i++)
        {
            if (arguments[i].Contains(':', StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// <c>git status</c> output (this feature always uses <c>--porcelain=v2 -z</c>, NUL-delimited machine
    /// format) is not useful to a human reading the live overlay terminal, and Git Changes may run it for
    /// every repository in a workspace during a single refresh - so its stdout is kept out of the overlay
    /// entirely, not just out of the DEBUG log. The command-line echo (what was scanned) still shows;
    /// only the raw payload is hidden. The same goes for <c>git ls-files -z</c> and <c>git ls-tree -z</c>, which name every file of a repository
    /// in one line; without <c>-z</c> it is a list a person can read, and shown. stderr is never suppressed here so scan errors stay visible.
    /// </summary>
    private static bool IsGitDataCommand(string fileName, string arguments)
    {
        if (!string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryGetGitSubcommand(arguments, out var subcommandAndRest))
            return false;

        return (subcommandAndRest.StartsWith("status", StringComparison.Ordinal)
                && (subcommandAndRest.Length == 6 || subcommandAndRest[6] == ' '))
            || IsListingForParser(subcommandAndRest);
    }

    private static bool IsListingForParser(string subcommandAndRest)
        => subcommandAndRest.Split(' ') is ["ls-files" or "ls-tree", .. var rest] && rest.Contains("-z");

    private static bool IsGitDataCommand(string fileName, IReadOnlyList<string> arguments)
    {
        if (!string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase))
            return false;

        var subIdx = FindGitSubcommandIndex(arguments);
        return subIdx >= 0 && (arguments[subIdx] == "status" || (arguments[subIdx] is "ls-files" or "ls-tree" && arguments.Contains("-z")));
    }

    /// <summary>
    /// Skips leading global git options (e.g. <c>--no-optional-locks</c>, <c>-C path</c>, <c>-c key=value</c>)
    /// so callers that prepend them still match subcommand-based suppress rules.
    /// </summary>
    private static int FindGitSubcommandIndex(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (arg.Length == 0 || arg[0] != '-')
                return i;

            // Global options that take the next argv as their value.
            if (arg is "-C" or "-c")
                i++;
        }

        return -1;
    }

    /// <summary>
    /// Same as <see cref="FindGitSubcommandIndex"/> for the joined-arguments overload.
    /// </summary>
    private static bool TryGetGitSubcommand(string arguments, out string subcommandAndRest)
    {
        var trimmed = arguments.TrimStart();
        while (trimmed.Length > 0 && trimmed[0] == '-')
        {
            var space = trimmed.IndexOf(' ');
            if (space < 0)
            {
                subcommandAndRest = "";
                return false;
            }

            var option = trimmed[..space];
            trimmed = trimmed[(space + 1)..].TrimStart();

            if (option is "-C" or "-c")
            {
                space = trimmed.IndexOf(' ');
                if (space < 0)
                {
                    subcommandAndRest = "";
                    return false;
                }

                trimmed = trimmed[(space + 1)..].TrimStart();
            }
        }

        if (trimmed.Length == 0)
        {
            subcommandAndRest = "";
            return false;
        }

        subcommandAndRest = trimmed;
        return true;
    }

    private void OnStreamSegment(IdleWatch idleWatch, string fileName, bool suppressStreamLogging, bool suppressOverlay, WorkerCommandStreamKind kind, string segment)
    {
        idleWatch.NoteActivity();
        if (!suppressStreamLogging)
        {
            var label = kind == WorkerCommandStreamKind.Stderr ? "stderr" : "stdout";
            logger.LogDebug("Command {Stream} ({Executable}): {Segment}", label, fileName, TruncateForLog(LogSafe.ForLog(ToReadable(segment))));
        }

        if (suppressOverlay)
        {
            return;
        }

        ReportAmbient(new CommandLineStreamEvent(kind, GitHubSsoAuthorization.Redact(segment) ?? segment));
    }

    /// <summary>
    /// For the terminal and the log only, where a NUL is drawn as a small box: the output of <c>-z</c> with each record in a line of its own. It stays one
    /// text, so that many records do not push the other lines out of the terminal. The two paths of a rename are in one line, as Git writes it without <c>-z</c>.
    /// </summary>
    private static string ToReadable(string text) =>
        text.Contains('\0') ? NumstatRename.Replace(text, "${counts}${old} => ").TrimEnd('\0').Replace('\0', '\n') : text;

    /// <summary>A rename in <c>--numstat -z</c>: the counts, an empty path, the old path, the new path, each with a NUL after it.</summary>
    [GeneratedRegex(@"(?<=^|\0)(?<counts>(?:\d+|-)\t(?:\d+|-)\t)\0(?<old>[^\0]*)\0")]
    private static partial Regex NumstatRename { get; }

    private static void ReportAmbient(CommandLineStreamEvent e)
    {
        var sink = CommandLineStreamAmbient.Current.Value;
        if (sink == null)
            return;

        var text = GitHubSsoAuthorization.Redact(ToReadable(e.Text));
        if (!string.Equals(text, e.Text, StringComparison.Ordinal))
            e = new CommandLineStreamEvent(e.Kind, text ?? "");

        try
        {
            sink(e);
        }
        catch
        {
            // Streaming must not break process execution
        }
    }
}

/// <summary>
/// Inactivity watchdog: a process that keeps producing output is alive, so every output segment pushes the
/// deadline out again; only a process that stays silent for the whole window is cancelled. Disabled when no
/// window is given (zero cost, never cancels).
/// </summary>
internal sealed class IdleWatch : IDisposable
{
    private readonly CancellationTokenSource? _cts;
    private readonly TimeSpan _window;

    private IdleWatch(TimeSpan? window)
    {
        if (window is { } w && w > TimeSpan.Zero && w != Timeout.InfiniteTimeSpan)
        {
            _window = w;
            _cts = new CancellationTokenSource(w);
        }
    }

    public static IdleWatch Create(TimeSpan? window) => new(window);

    public bool IsIdle => _cts?.IsCancellationRequested == true;

    public void NoteActivity()
    {
        try
        {
            _cts?.CancelAfter(_window);
        }
        catch (ObjectDisposedException)
        {
            // The call already finished.
        }
    }

    public CancellationTokenSource Link(CancellationToken external, CancellationToken timeout)
        => _cts is null
            ? CancellationTokenSource.CreateLinkedTokenSource(external, timeout)
            : CancellationTokenSource.CreateLinkedTokenSource(external, timeout, _cts.Token);

    public void Dispose() => _cts?.Dispose();
}