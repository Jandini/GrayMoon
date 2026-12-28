using GrayMoon.Common;
using GrayMoon.Worker.Abstractions;

namespace GrayMoon.Worker.Services;

/// <summary>
/// The choke point for every process the Worker launches: a process with a working directory pins that folder for its
/// whole life, so it runs under a shared <see cref="IRepositoryAccess"/> lease on that directory. A folder being removed
/// refuses new processes (<see cref="PathUnderRemovalException"/>) and evicts running ones: the lease's yield token
/// cancels the call, and <see cref="CommandLineService"/> kills the process tree on cancellation. Only processes started
/// here are ever terminated. <see cref="RepositoryBoundary"/> keeps each of them inside the repository it is started in.
/// </summary>
public sealed class RepositoryAccessCommandLineService(ICommandLineLauncher inner, IRepositoryAccess access) : ICommandLineService
{
    public Task<CommandLineResult> RunAsync(
        string fileName,
        string arguments,
        string? workingDirectory = null,
        string? stdin = null,
        CancellationToken cancellationToken = default,
        bool streamStderrAsStdout = false,
        bool mirrorFailureOutputAsStderr = false,
        TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        => RepositoryAccessGuard.RunAsync(
            access,
            workingDirectory,
            GitAccessClassifier.Classify(fileName, arguments),
            cancellationToken,
            async ct =>
            {
                var boundary = RepositoryBoundary.Decide(fileName, arguments, workingDirectory);
                return boundary.Refusal is { } refusal
                    ? NotStarted(refusal, mirrorFailureOutputAsStderr)
                    : await inner.LaunchAsync(fileName, arguments, boundary.Environment, workingDirectory, stdin, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);
            });

    public Task<CommandLineResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        byte[]? stdinBytes = null,
        CancellationToken cancellationToken = default,
        bool streamStderrAsStdout = false,
        bool mirrorFailureOutputAsStderr = false,
        TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        => RepositoryAccessGuard.RunAsync(
            access,
            workingDirectory,
            GitAccessClassifier.Classify(fileName, arguments),
            cancellationToken,
            async ct =>
            {
                var boundary = RepositoryBoundary.Decide(fileName, arguments, workingDirectory);
                return boundary.Refusal is { } refusal
                    ? NotStarted(refusal, mirrorFailureOutputAsStderr)
                    : await inner.LaunchAsync(fileName, arguments, boundary.Environment, workingDirectory, stdinBytes, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);
            });

    /// <summary>The answer of a process that did not run, as for a program that is missing.</summary>
    private static CommandLineResult NotStarted(string refusal, bool mirrorFailureOutputAsStderr)
    {
        if (mirrorFailureOutputAsStderr)
            CommandLineService.MirrorCombinedOutputAsStderr(null, refusal);
        return new CommandLineResult(-1, null, refusal);
    }
}

/// <summary>
/// The bounded runner behind the same lease as <see cref="RepositoryAccessCommandLineService"/>: a process started in a
/// folder holds a shared lease on it for its whole life, and a folder being removed refuses or evicts it. The same
/// <see cref="RepositoryBoundary"/> holds here.
/// </summary>
public sealed class RepositoryAccessBoundedProcessRunner(IBoundedProcessRunner inner, IRepositoryAccess access) : IBoundedProcessRunner
{
    public Task<BoundedProcessResult> RunAsync(BoundedProcessRequest request, CancellationToken cancellationToken)
        => RepositoryAccessGuard.RunAsync(
            access,
            request.WorkingDirectory,
            GitAccessClassifier.Classify(request.FileName, request.Arguments),
            cancellationToken,
            async ct =>
            {
                var boundary = RepositoryBoundary.Decide(request.FileName, request.Arguments, request.WorkingDirectory, request.Environment);
                return boundary.Refusal is { } refusal
                    ? new BoundedProcessResult(-1, [], false, string.Empty, false, refusal)
                    : await inner.RunAsync(request with { Environment = boundary.Environment }, ct);
            });
}

/// <summary>Runs a process launch under a shared <see cref="IRepositoryAccess"/> lease on its working directory.</summary>
internal static class RepositoryAccessGuard
{
    public static async Task<T> RunAsync<T>(
        IRepositoryAccess access,
        string? workingDirectory,
        RepositoryAccessKind kind,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<T>> run)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return await run(cancellationToken);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var lease = access.TryAcquireShared(workingDirectory, kind, forceTerminate: () => Cancel(linked))
                          ?? throw new PathUnderRemovalException(workingDirectory);
        using var evict = lease.Yield.Register(() => Cancel(linked));
        try
        {
            return await run(linked.Token);
        }
        catch (OperationCanceledException) when (lease.Yield.IsCancellationRequested || access.IsUnderRemoval(workingDirectory))
        {
            // Also when the caller cancelled at the same time: it must learn that nothing may be cleaned up there any more.
            throw new PathUnderRemovalException(workingDirectory);
        }
    }

    private static void Cancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The call already finished; nothing to cancel.
        }
    }
}

/// <summary>
/// Decides whether a process only reads its working directory (cancelled at once when the folder is removed) or may
/// change it (given a grace period first). Anything not known to be read-only counts as changing.
/// </summary>
public static class GitAccessClassifier
{
    private static readonly HashSet<string> ReadOnlyGit = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "diff", "diff-tree", "diff-index", "log", "show", "rev-parse", "rev-list", "cat-file", "for-each-ref",
        "ls-files", "ls-tree", "ls-remote", "merge-base", "describe", "name-rev", "blame", "shortlog", "grep",
        "check-ignore", "show-ref", "count-objects", "var", "version", "--version", "cherry", "range-diff", "whatchanged",
    };

    // Options that take their value as the next token and so must be skipped when looking for the subcommand.
    private static readonly HashSet<string> OptionsWithValue = new(StringComparer.OrdinalIgnoreCase) { "-c", "-C", "--git-dir", "--work-tree", "--namespace" };

    public static RepositoryAccessKind Classify(string fileName, string? arguments) =>
        Classify(fileName, Tokenize(arguments));

    public static RepositoryAccessKind Classify(string fileName, IReadOnlyList<string>? arguments)
    {
        if (!IsGit(fileName) || arguments is null)
        {
            return RepositoryAccessKind.Mutating;
        }

        var index = 0;
        while (index < arguments.Count && arguments[index].StartsWith('-'))
        {
            var option = arguments[index];
            index += OptionsWithValue.Contains(option) ? 2 : 1;
            if (option.Equals("--version", StringComparison.OrdinalIgnoreCase))
            {
                return RepositoryAccessKind.ReadOnly;
            }
        }

        if (index >= arguments.Count)
        {
            return RepositoryAccessKind.Mutating;
        }

        var sub = arguments[index];
        var rest = arguments.Skip(index + 1).ToList();
        if (ReadOnlyGit.Contains(sub))
        {
            return RepositoryAccessKind.ReadOnly;
        }

        return sub.ToLowerInvariant() switch
        {
            "branch" => rest.Any(a => a is "--show-current" or "--list" or "-l" or "--contains" or "--merged" or "--no-merged" or "-a" or "-r" or "-v" or "-vv")
                ? RepositoryAccessKind.ReadOnly : RepositoryAccessKind.Mutating,
            "worktree" => rest.FirstOrDefault() == "list" ? RepositoryAccessKind.ReadOnly : RepositoryAccessKind.Mutating,
            "config" => rest.Any(a => a is "--get" or "--get-all" or "--get-regexp" or "--list" or "-l")
                ? RepositoryAccessKind.ReadOnly : RepositoryAccessKind.Mutating,
            "stash" => rest.FirstOrDefault() == "list" ? RepositoryAccessKind.ReadOnly : RepositoryAccessKind.Mutating,
            "remote" => rest.Count == 0 || rest.All(a => a is "-v" or "--verbose") || rest.FirstOrDefault() is "show" or "get-url"
                ? RepositoryAccessKind.ReadOnly : RepositoryAccessKind.Mutating,
            "tag" => rest.Count == 0 || rest.Any(a => a is "-l" or "--list" or "--contains")
                ? RepositoryAccessKind.ReadOnly : RepositoryAccessKind.Mutating,
            _ => RepositoryAccessKind.Mutating,
        };
    }

    internal static bool IsGit(string fileName) =>
        string.Equals(Path.GetFileNameWithoutExtension(fileName), "git", StringComparison.OrdinalIgnoreCase);

    /// <summary>The folders of the <c>-C</c> options in front of the subcommand, in order.</summary>
    internal static IEnumerable<string> FolderOptions(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index < arguments.Count && arguments[index].StartsWith('-'); index += OptionsWithValue.Contains(arguments[index]) ? 2 : 1)
        {
            if (arguments[index] == "-C" && index + 1 < arguments.Count)
                yield return arguments[index + 1];
        }
    }

    /// <summary>Splits at every space and knows no quotes, so a path cannot be read from it.</summary>
    internal static IReadOnlyList<string> Tokenize(string? arguments) =>
        string.IsNullOrWhiteSpace(arguments)
            ? []
            : arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
