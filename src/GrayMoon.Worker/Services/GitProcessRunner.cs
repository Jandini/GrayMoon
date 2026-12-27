using System.Collections.Concurrent;
using System.Threading;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace GrayMoon.Worker.Services;

/// <summary>
/// Whether a <see cref="GitProcessRunner"/> invocation needs the per-repo write lock. <see cref="Read"/>
/// is for git commands that never write the index or working tree (diff/status/show/cat-file/rev-parse) -
/// these bypass <see cref="GitProcessRunner.RepoLocks"/> entirely so they are never blocked by a concurrent
/// checkout/merge/commit/push/fetch on the same repository. Callers passing <see cref="Read"/> must combine
/// it with the git <c>--no-optional-locks</c> flag so the command never attempts an opportunistic index
/// refresh that could collide with a concurrent writer's <c>index.lock</c>.
/// </summary>
public enum GitLockIntent
{
    Write,
    Read,
}

/// <summary>Remote-touching git operation kinds; selects the resilience pipeline in <see cref="GitProcessRunner.RunRemoteAsync"/>.</summary>
internal enum GitRemoteOperation
{
    Clone,
    Fetch,
    MinimalFetch,
    Pull,
    Push,
    LsRemote,
}

public sealed class GitProcessRunner(ICommandLineService commandLine, IOptions<GitProcessOptions> gitProcessOptions, ILogger<GitProcessRunner> logger)
{
    private static readonly string[] NetworkSubcommands = ["fetch", "pull", "push", "ls-remote"];

    private readonly TimeSpan _defaultTimeout = TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.DefaultTimeoutSeconds));
    private readonly TimeSpan _networkTimeout = TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.NetworkTimeoutSeconds));
    private readonly TimeSpan _gitVersionTimeout = TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.GitVersionTimeoutSeconds));

    /// <summary>
    /// <see cref="Timeout.InfiniteTimeSpan"/> when <see cref="GitProcessOptions.CloneTimeoutSeconds"/> is
    /// 0 (the default) - both <see cref="CommandLineService"/>'s <c>CancellationTokenSource(TimeSpan)</c>
    /// constructor and Polly's <c>AddTimeout</c> understand that sentinel as "never time out" (the former
    /// natively; the latter is special-cased in <see cref="GitResiliencePipelines.CreateClonePipeline"/>
    /// since Polly rejects a non-positive duration), so a long-running clone is never killed or retried
    /// away just for taking a while.
    /// </summary>
    private readonly TimeSpan _cloneTimeout = ResolveCloneTimeout(gitProcessOptions.Value);

    /// <summary>
    /// Clone's liveness bound: killed only after this long with no stdout/stderr at all. Git is run with
    /// <c>--progress</c> so a healthy clone prints a progress update at least once a second; null disables it.
    /// </summary>
    private readonly TimeSpan? _cloneIdleTimeout = gitProcessOptions.Value.CloneIdleTimeoutSeconds > 0
        ? TimeSpan.FromSeconds(gitProcessOptions.Value.CloneIdleTimeoutSeconds)
        : null;

    internal static readonly ConcurrentDictionary<string, SemaphoreSlim> RepoLocks =
        new(StringComparer.OrdinalIgnoreCase);

    internal readonly ResiliencePipeline<(int ExitCode, string? Stdout, string? Stderr)> SafeDirectoryPipeline =
        GitResiliencePipelines.CreateSafeDirectoryPipeline(logger, TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.NetworkTimeoutSeconds)));

    internal readonly ResiliencePipeline<(int ExitCode, string? Stdout, string? Stderr)> ClonePipeline =
        GitResiliencePipelines.CreateClonePipeline(logger, ResolveCloneTimeout(gitProcessOptions.Value));

    internal readonly ResiliencePipeline<(int ExitCode, string? Stdout, string? Stderr)> FetchPipeline =
        GitResiliencePipelines.CreateFetchPipeline(logger, TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.NetworkTimeoutSeconds)));

    internal readonly ResiliencePipeline<(int ExitCode, string? Stdout, string? Stderr)> PullPipeline =
        GitResiliencePipelines.CreatePullPipeline(logger, TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.NetworkTimeoutSeconds)));

    internal readonly ResiliencePipeline<(int ExitCode, string? Stdout, string? Stderr)> PushPipeline =
        GitResiliencePipelines.CreatePushPipeline(logger, TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.NetworkTimeoutSeconds)));

    internal readonly ResiliencePipeline<(int ExitCode, string? Stdout, string? Stderr)> LsRemotePipeline =
        GitResiliencePipelines.CreateLsRemotePipeline(logger, TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.NetworkTimeoutSeconds)));

    internal readonly ResiliencePipeline<(int ExitCode, string? Stdout, string? Stderr)> MinimalFetchPipeline =
        GitResiliencePipelines.CreateMinimalFetchPipeline(logger, TimeSpan.FromSeconds(Math.Max(1, gitProcessOptions.Value.NetworkTimeoutSeconds)));

    /// <summary>
    /// Whether this machine's git understands <c>GIT_CONFIG_COUNT</c>/<c>GIT_CONFIG_KEY_n</c> (2.31+). Resolved by a
    /// single <c>git --version</c> the first time an authenticated remote call needs it, then cached for the life of
    /// the process (the installed git does not change while the Worker runs). Detection failure means "no", which
    /// selects the command-line transport.
    /// </summary>
    private readonly object _envConfigProbeLock = new();
    private Task<bool>? _envConfigSupport;

    private Task<bool> SupportsEnvConfigAsync()
    {
        lock (_envConfigProbeLock)
            return _envConfigSupport ??= DetectEnvConfigSupportAsync();
    }

    private async Task<bool> DetectEnvConfigSupportAsync()
    {
        try
        {
            var r = await commandLine.RunAsync("git", "--version", null, null, CancellationToken.None, false, false, _gitVersionTimeout);
            var version = GitRemoteAuth.ParseGitVersion(r.Stdout);
            var supported = r.ExitCode == 0 && GitRemoteAuth.SupportsEnvConfig(version);
            logger.LogDebug("Git remote auth transport: git {Version} -> {Transport}", version?.ToString() ?? "<unknown>", supported ? "environment" : "command line");
            return supported;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Git version probe failed; using command-line auth transport.");
            return false;
        }
    }

    /// <summary>
    /// The only entry point for git operations that talk to the remote (clone, fetch, pull, push, ls-remote).
    /// Callers pass the plain git arguments and the connector token (<c>null</c>/blank = unauthenticated); this
    /// method applies authentication, the operation's resilience pipeline, and non-interactive behaviour, so no
    /// individual caller can forget or hand-roll auth.
    /// </summary>
    internal Task<GitRemoteResult> RunRemoteAsync(
        GitRemoteOperation operation,
        string arguments,
        string workingDirectory,
        string? bearerToken,
        CancellationToken ct,
        Action? beforeAttempt = null,
        bool? mirrorFailureOutputAsStderr = null)
        => RunRemoteCoreAsync(
            operation,
            bearerToken,
            beforeAttempt,
            (argumentToken, intent, c) => RunAsync(
                "git",
                argumentToken is null ? arguments : $"{GitRemoteAuth.BuildArgumentPrefix(argumentToken)} {arguments}",
                workingDirectory,
                c,
                mirrorFailureOutputAsStderr: mirrorFailureOutputAsStderr,
                intent: intent),
            ct);

    /// <summary>
    /// The same entry point for a command that carries a ref or commit name: every argument is passed to git verbatim,
    /// never as part of a command line string.
    /// </summary>
    internal Task<GitRemoteResult> RunRemoteAsync(
        GitRemoteOperation operation,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string? bearerToken,
        CancellationToken ct,
        bool? mirrorFailureOutputAsStderr = null)
        => RunRemoteCoreAsync(
            operation,
            bearerToken,
            beforeAttempt: null,
            (argumentToken, intent, c) => RunAsync(
                "git",
                argumentToken is null ? arguments : [.. GitRemoteAuth.BuildArgumentList(argumentToken), .. arguments],
                workingDirectory,
                null,
                c,
                intent,
                mirrorFailureOutputAsStderr: mirrorFailureOutputAsStderr),
            ct);

    /// <param name="run">
    /// Runs git once. Its first argument is the token when this git can only take it on the command line, else null.
    /// </param>
    private async Task<GitRemoteResult> RunRemoteCoreAsync(
        GitRemoteOperation operation,
        string? bearerToken,
        Action? beforeAttempt,
        Func<string?, GitLockIntent, CancellationToken, Task<(int ExitCode, string? Stdout, string? Stderr)>> run,
        CancellationToken ct)
    {
        var pipeline = operation switch
        {
            GitRemoteOperation.Clone => ClonePipeline,
            GitRemoteOperation.Fetch => FetchPipeline,
            GitRemoteOperation.MinimalFetch => MinimalFetchPipeline,
            GitRemoteOperation.Pull => PullPipeline,
            GitRemoteOperation.Push => PushPipeline,
            GitRemoteOperation.LsRemote => LsRemotePipeline,
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

        // A clone's working directory is the parent (Workspace) folder shared by every repository being cloned, and the
        // repository it creates does not exist yet, so there is nothing for the per-repository write lock to protect.
        // Taking it would serialize all first-time clones of a Workspace behind that one folder lock.
        var intent = operation == GitRemoteOperation.Clone ? GitLockIntent.Read : GitLockIntent.Write;

        (int ExitCode, string? Stdout, string? Stderr) raw;
        if (string.IsNullOrWhiteSpace(bearerToken))
            raw = await pipeline.ExecuteAsync(async c => { beforeAttempt?.Invoke(); return await run(null, intent, c); }, ct);
        else if (await SupportsEnvConfigAsync())
        {
            using var _ = new GitProcessEnvironmentScope(GitRemoteAuth.BuildEnvironment(bearerToken, GitRemoteAuth.ReadExistingConfigCount()));
            raw = await pipeline.ExecuteAsync(async c => { beforeAttempt?.Invoke(); return await run(null, intent, c); }, ct);
        }
        else
        {
            raw = await pipeline.ExecuteAsync(async c => { beforeAttempt?.Invoke(); return await run(bearerToken, intent, c); }, ct);
        }

        // Stdout and stderr are redacted before any caller can log them. The authorization URL, when valid, is
        // held only on AuthorizationUrl for the pending browser action.
        return GitRemoteResult.Sanitize(raw);
    }

    internal async Task<(int ExitCode, string? Stdout, string? Stderr)> RunAsync(
        string fileName,
        string arguments,
        string? workingDirectory,
        CancellationToken ct,
        bool? streamStderrAsStdout = null,
        bool? mirrorFailureOutputAsStderr = null,
        GitLockIntent intent = GitLockIntent.Write)
    {
        if (intent == GitLockIntent.Write && RequiresRepoLock(fileName, arguments) && !string.IsNullOrWhiteSpace(workingDirectory))
        {
            var repoLock = GetRepoLock(workingDirectory);
            await repoLock.WaitAsync(ct);
            try
            {
                return await RunCoreAsync(fileName, arguments, workingDirectory, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr);
            }
            finally
            {
                repoLock.Release();
            }
        }

        if (intent != GitLockIntent.Read)
            return await RunCoreAsync(fileName, arguments, workingDirectory, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr);
        using var ceiling = StayInRepository(workingDirectory, out var failure);
        return failure is not null ? (-1, null, failure) : await RunCoreAsync(fileName, arguments, workingDirectory, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr);
    }

    /// <summary>
    /// Without a <c>.git</c> of its own, a repository that lies inside another one (each repository of a Workspace) would
    /// be answered for by that one: git searches upwards. A look at <c>.git</c> first leaves a gap, because the folder can
    /// be removed at any moment. Git compares with the real path, so a link is resolved.
    /// <paramref name="repositoryPath"/> has to be the root of the working tree: in a folder below it git finds nothing.
    /// The variable is a list, so a path that has its separator in it (<c>;</c> on Windows, <c>:</c> elsewhere) is not protected.
    /// <paramref name="failure"/>: a link could not be followed, for example because it was removed just now. Git is not
    /// started then, and the caller gets the answer of a process that did not run.
    /// </summary>
    private static GitProcessEnvironmentScope? StayInRepository(string? repositoryPath, out string? failure)
    {
        failure = null;
        if (string.IsNullOrWhiteSpace(repositoryPath))
            return null;

        var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath)));
        try
        {
            if (folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0 && folder.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(target.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = ex.Message;
            return null;
        }

        if (folder.Parent is not { } above)
            return null;

        var others = Environment.GetEnvironmentVariable(CeilingVariable);
        return new GitProcessEnvironmentScope(new Dictionary<string, string>(GitProcessEnvironmentAmbient.Current.Value ?? new Dictionary<string, string>())
        {
            [CeilingVariable] = string.IsNullOrEmpty(others) ? above.FullName : above.FullName + Path.PathSeparator + others,
        });
    }

    private const string CeilingVariable = "GIT_CEILING_DIRECTORIES";

    private async Task<(int ExitCode, string? Stdout, string? Stderr)> RunCoreAsync(
        string fileName,
        string arguments,
        string? workingDirectory,
        CancellationToken ct,
        bool? streamStderrAsStdout = null,
        bool? mirrorFailureOutputAsStderr = null)
    {
        var gitLike = IsGitLikeProgressStreaming(fileName, arguments);
        var stderrAsOut = streamStderrAsStdout ?? gitLike;
        var mirror = mirrorFailureOutputAsStderr ?? gitLike;
        var timeout = ResolveTimeout(fileName, arguments);
        var r = await commandLine.RunAsync(fileName, arguments, workingDirectory, null, ct, stderrAsOut, mirror, timeout, ResolveIdleTimeout(fileName, arguments));
        return (r.ExitCode, r.Stdout, r.Stderr);
    }

    internal async Task<(int ExitCode, string? Stdout, string? Stderr)> RunWithStdinAsync(
        string fileName,
        string arguments,
        string? workingDirectory,
        string stdinContent,
        CancellationToken ct)
    {
        if (RequiresRepoLock(fileName, arguments) && !string.IsNullOrWhiteSpace(workingDirectory))
        {
            var repoLock = GetRepoLock(workingDirectory);
            await repoLock.WaitAsync(ct);
            try
            {
                return await RunWithStdinCoreAsync(fileName, arguments, workingDirectory, stdinContent, ct);
            }
            finally
            {
                repoLock.Release();
            }
        }

        return await RunWithStdinCoreAsync(fileName, arguments, workingDirectory, stdinContent, ct);
    }

    private async Task<(int ExitCode, string? Stdout, string? Stderr)> RunWithStdinCoreAsync(
        string fileName,
        string arguments,
        string? workingDirectory,
        string stdinContent,
        CancellationToken ct)
    {
        var gitLike = IsGitLikeProgressStreaming(fileName, arguments);
        var timeout = ResolveTimeout(fileName, arguments);
        var r = await commandLine.RunAsync(fileName, arguments, workingDirectory, stdinContent, ct, gitLike, gitLike, timeout, ResolveIdleTimeout(fileName, arguments));
        return (r.ExitCode, r.Stdout, r.Stderr);
    }

    /// <summary>
    /// Argument-list based invocation for the Git Changes feature - never uses interpolated argument
    /// strings, so paths and commit messages are passed to the process verbatim with no shell/quoting
    /// risk. Mutating invocations (<paramref name="intent"/> = <see cref="GitLockIntent.Write"/>, the
    /// default) are serialized per-repository via <see cref="RepoLocks"/> like every other git
    /// invocation. Read-only invocations (<see cref="GitLockIntent.Read"/>) skip that lock entirely so
    /// they are never blocked by a concurrent write on the same repository - see <see cref="GitLockIntent"/>.
    /// They also never answer for a repository above the working directory.
    /// </summary>
    internal async Task<(int ExitCode, string? Stdout, string? Stderr)> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        byte[]? stdinBytes,
        CancellationToken ct,
        GitLockIntent intent = GitLockIntent.Write,
        bool? streamStderrAsStdout = null,
        bool? mirrorFailureOutputAsStderr = null)
    {
        if (intent == GitLockIntent.Write && RequiresRepoLock(fileName) && !string.IsNullOrWhiteSpace(workingDirectory))
        {
            var repoLock = GetRepoLock(workingDirectory);
            await repoLock.WaitAsync(ct);
            try
            {
                return await RunCoreAsync(fileName, arguments, workingDirectory, stdinBytes, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr);
            }
            finally
            {
                repoLock.Release();
            }
        }

        if (intent != GitLockIntent.Read)
            return await RunCoreAsync(fileName, arguments, workingDirectory, stdinBytes, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr);
        // Git goes to the folder of a leading -C before it looks for the repository.
        var repository = arguments is ["-C", var folder, ..] ? Path.Combine(workingDirectory ?? "", folder) : workingDirectory;
        using var ceiling = StayInRepository(repository, out var failure);
        return failure is not null ? (-1, null, failure) : await RunCoreAsync(fileName, arguments, workingDirectory, stdinBytes, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr);
    }

    /// <summary>
    /// Holds the per-repository write lock for a multi-step critical section (e.g. Commit All's
    /// <c>git add --all</c> + verify + <c>git commit</c>). Nested calls must use
    /// <see cref="RunHoldingLockAsync"/> - <see cref="RunAsync"/> would deadlock on the same
    /// non-reentrant <see cref="SemaphoreSlim"/>.
    /// </summary>
    internal async Task<T> WithRepoWriteLockAsync<T>(
        string workingDirectory,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        var repoLock = GetRepoLock(workingDirectory);
        await repoLock.WaitAsync(ct);
        try
        {
            return await action(ct);
        }
        finally
        {
            repoLock.Release();
        }
    }

    /// <summary>
    /// Runs a git/process invocation without acquiring <see cref="RepoLocks"/>. Caller must already
    /// hold the write lock via <see cref="WithRepoWriteLockAsync"/> (or deliberately accept races).
    /// </summary>
    internal Task<(int ExitCode, string? Stdout, string? Stderr)> RunHoldingLockAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        byte[]? stdinBytes,
        CancellationToken ct)
        => RunCoreAsync(fileName, arguments, workingDirectory, stdinBytes, ct);

    private async Task<(int ExitCode, string? Stdout, string? Stderr)> RunCoreAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        byte[]? stdinBytes,
        CancellationToken ct,
        bool? streamStderrAsStdout = null,
        bool? mirrorFailureOutputAsStderr = null)
    {
        var gitLike = string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase);
        var timeout = ResolveTimeout(fileName, arguments);
        var r = await commandLine.RunAsync(fileName, arguments, workingDirectory, stdinBytes, ct, streamStderrAsStdout ?? gitLike, mirrorFailureOutputAsStderr ?? gitLike, timeout, ResolveIdleTimeout(fileName, arguments));
        return (r.ExitCode, r.Stdout, r.Stderr);
    }

    internal void ReportOverlayStderr(string message)
    {
        message = GitHubSsoAuthorization.Redact(message) ?? message;
        var sink = CommandLineStreamAmbient.Current.Value;
        if (sink == null || string.IsNullOrWhiteSpace(message))
            return;

        try
        {
            sink(new CommandLineStreamEvent(WorkerCommandStreamKind.Stderr, message.Trim()));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to report overlay stderr: {Message}", message);
        }
    }

    private static SemaphoreSlim GetRepoLock(string repoPath)
    {
        var key = Path.GetFullPath(repoPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return RepoLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    }

    // dotnet-gitversion reads git HEAD/index state, so it must be serialized per-repo
    // the same way raw git commands are.
    private static bool RequiresRepoLock(string fileName, string arguments)
        => string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, "dotnet-gitversion", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase)
            && arguments.Contains("gitversion", StringComparison.OrdinalIgnoreCase));

    private static bool RequiresRepoLock(string fileName)
        => string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase);

    private static bool IsGitLikeProgressStreaming(string fileName, string arguments)
    {
        if (string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(fileName, "dotnet-gitversion", StringComparison.OrdinalIgnoreCase))
            return true;
        return string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase)
               && arguments.Contains("gitversion", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Picks the timeout tier for one invocation: GitVersion (scans full history, can be slower than a
    /// plain git call), clone and <c>checkout --progress</c> (their own unbounded-by-default tier - see
    /// <see cref="_cloneTimeout"/> and <see cref="IsProgressBoundedSubcommand(string)"/>),
    /// network (fetch/pull/push/ls-remote - can legitimately take longer on large repos/slow networks),
    /// or the default (everything else - status, diff/show, rev-parse, cat-file, add, restore, reset,
    /// commit, branch/tag queries, config, etc.).
    /// </summary>
    internal TimeSpan? ResolveIdleTimeout(string fileName, string arguments)
        => string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase) && IsProgressBoundedSubcommand(arguments)
            ? _cloneIdleTimeout
            : null;

    internal TimeSpan? ResolveIdleTimeout(string fileName, IReadOnlyList<string> arguments)
        => string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase) && IsProgressBoundedSubcommand(arguments)
            ? _cloneIdleTimeout
            : null;

    internal TimeSpan ResolveTimeout(string fileName, string arguments)
    {
        if (IsGitVersionInvocation(fileName, arguments))
            return _gitVersionTimeout;

        if (string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase))
        {
            if (IsProgressBoundedSubcommand(arguments))
                return _cloneTimeout;

            if (StartsWithNetworkSubcommand(arguments))
                return _networkTimeout;
        }

        return _defaultTimeout;
    }

    internal TimeSpan ResolveTimeout(string fileName, IReadOnlyList<string> arguments)
    {
        if (string.Equals(fileName, "git", StringComparison.OrdinalIgnoreCase))
        {
            if (IsProgressBoundedSubcommand(arguments))
                return _cloneTimeout;

            if (StartsWithNetworkSubcommand(arguments))
                return _networkTimeout;
        }

        return _defaultTimeout;
    }

    /// <summary>
    /// Commands that may run for as long as the repository is big and print progress the whole time: <c>clone</c>,
    /// and <c>checkout --progress</c> (how a new Feature worktree is filled, see
    /// <see cref="GitWorktreeService.CreateWorktreeAsync"/>). They get the clone tier: no total bound by default, only
    /// the idle bound, which their progress output keeps pushing out. A plain <c>checkout</c> stays on the default tier.
    /// </summary>
    private static bool IsProgressBoundedSubcommand(string arguments)
    {
        var sub = FindSubcommand(arguments);
        return sub == "clone" || (sub == "checkout" && HasOptionBeforeSeparator(arguments, "--progress"));
    }

    private static bool IsProgressBoundedSubcommand(IReadOnlyList<string> arguments)
    {
        var sub = FindSubcommand(arguments);
        if (sub == "clone")
            return true;
        if (sub != "checkout")
            return false;
        foreach (var arg in arguments)
        {
            if (arg == "--")
                return false;
            if (arg == "--progress")
                return true;
        }

        return false;
    }

    private static bool HasOptionBeforeSeparator(string arguments, string option)
    {
        var i = 0;
        while (TryReadToken(arguments, ref i, out var token))
        {
            if (token == "--")
                return false;
            if (token == option)
                return true;
        }

        return false;
    }

    private static bool IsGitVersionInvocation(string fileName, string arguments)
        => string.Equals(fileName, "dotnet-gitversion", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase)
            && arguments.Contains("gitversion", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 0 (or negative) means "no timeout" per <see cref="GitProcessOptions.CloneTimeoutSeconds"/>'s doc -
    /// <see cref="Timeout.InfiniteTimeSpan"/> is the sentinel both <c>CancellationTokenSource(TimeSpan)</c>
    /// and (with explicit handling) Polly's <c>AddTimeout</c> treat as "never fires".
    /// </summary>
    private static TimeSpan ResolveCloneTimeout(GitProcessOptions options)
        => options.CloneTimeoutSeconds <= 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(options.CloneTimeoutSeconds);

    /// <summary>
    /// Every fetch/pull/push/ls-remote invocation in this codebase passes the subcommand as the first
    /// token with no leading global options (see <c>GitService.cs</c>), so a simple leading-token check
    /// is sufficient here - this is not a general-purpose git argument parser.
    /// </summary>
    private static bool StartsWithNetworkSubcommand(string arguments)
    {
        var sub = FindSubcommand(arguments);
        return sub != null && Array.IndexOf(NetworkSubcommands, sub) >= 0;
    }

    private static bool StartsWithNetworkSubcommand(IReadOnlyList<string> arguments)
    {
        var sub = FindSubcommand(arguments);
        return sub != null && Array.IndexOf(NetworkSubcommands, sub) >= 0;
    }

    internal static string? FindSubcommand(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (arg.Length == 0)
                continue;
            if (arg[0] != '-')
                return arg;
            if (arg is "-C" or "-c")
                i++;
        }

        return null;
    }

    /// <summary>
    /// The git subcommand of a joined argument string, skipping leading global options (<c>-c key=value</c>,
    /// <c>-C path</c>, other <c>-x</c> flags) with quote-aware tokenizing. Clone is always invoked with
    /// <c>-c core.longpaths=true</c> (and, for authenticated remotes, a quoted <c>-c "http.extraHeader=..."</c>)
    /// ahead of the subcommand, so a plain leading-token check would never recognise it and the invocation would
    /// silently fall into the 60 s default tier.
    /// </summary>
    internal static string? FindSubcommand(string arguments)
    {
        var i = 0;
        var skipNext = false;
        while (TryReadToken(arguments, ref i, out var token))
        {
            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            if (token.Length == 0)
                continue;
            if (token[0] != '-')
                return token;
            if (token is "-C" or "-c")
                skipNext = true;
        }

        return null;
    }

    private static bool TryReadToken(string s, ref int i, out string token)
    {
        while (i < s.Length && s[i] == ' ')
            i++;
        if (i >= s.Length)
        {
            token = "";
            return false;
        }

        var sb = new System.Text.StringBuilder();
        var quoted = false;
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\' && quoted && i + 1 < s.Length)
            {
                sb.Append(s[++i]);
                continue;
            }

            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (c == ' ' && !quoted)
                break;
            sb.Append(c);
        }

        token = sb.ToString();
        return true;
    }
}

/// <summary>
/// Remote git process result. Deconstructs to redacted stdout and stderr. <see cref="AuthorizationUrl"/> is set
/// only for a validated GitHub SSO URL taken from the raw output before redaction.
/// </summary>
internal readonly record struct GitRemoteResult(int ExitCode, string? Stdout, string? Stderr, string? AuthorizationUrl)
{
    public static GitRemoteResult Sanitize((int ExitCode, string? Stdout, string? Stderr) raw)
    {
        var url = GitHubSsoAuthorization.TryExtractAuthorizationUrl(raw.Stdout, raw.Stderr);
        return new GitRemoteResult(
            raw.ExitCode,
            GitHubSsoAuthorization.Redact(raw.Stdout),
            GitHubSsoAuthorization.Redact(raw.Stderr),
            url);
    }

    public void Deconstruct(out int exitCode, out string? stdout, out string? stderr)
    {
        exitCode = ExitCode;
        stdout = Stdout;
        stderr = Stderr;
    }

    public static implicit operator (int ExitCode, string? Stdout, string? Stderr)(GitRemoteResult result)
        => (result.ExitCode, result.Stdout, result.Stderr);
}
