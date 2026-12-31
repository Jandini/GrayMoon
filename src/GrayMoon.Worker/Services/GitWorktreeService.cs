using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Models;
using Microsoft.Extensions.Logging;
using static GrayMoon.Worker.Services.GitCliOutput;

namespace GrayMoon.Worker.Services;

/// <summary>
/// Feature worktree lifecycle (list / create / remove / inspect) over native <c>git worktree</c>, including the
/// residue-cleanup safety guards. Local repository facts come from <see cref="IGitRepositoryReader"/>;
/// worktree add/remove stay on the git CLI.
/// </summary>
public sealed class GitWorktreeService(
    GitProcessRunner runner,
    IGitRepositoryReader reader,
    ILogger<GitWorktreeService> logger,
    IRepositoryAccess access,
    IRepositoryConfigurationInitializer? configuration = null) : IGitWorktreeService
{
    // Windows core.longpaths policy. Normally set when a repository is cloned, attached or first synced; this is the
    // first-use fallback for repositories (and Features) from before that, and costs a lookup once it has succeeded.
    private readonly IRepositoryConfigurationInitializer _configuration =
        configuration ?? new RepositoryConfigurationInitializer(access);

    /// <summary>The creates that run right now, with the path of the worktree each one writes. The task ends with the create.</summary>
    private readonly ConcurrentDictionary<TaskCompletionSource, string> _runningCreates = new();

    /// <summary>One create at a time for each worktree path, see <see cref="CreateWorktreeAsync"/>.</summary>
    private readonly CreateTurns _createTurns = new();

    /// <summary>
    /// How often a create that waits for another one says so. The App gives up on a command that sends no line for
    /// <c>WorkerBridge:CommandTimeoutSeconds</c> (240 by default), and the create it waits for has no upper limit.
    /// </summary>
    internal TimeSpan CreateWaitReportInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The worktree paths that a create holds or waits for.</summary>
    internal int CreateTurnCount => _createTurns.Count;

    private static readonly char[] PathSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    private static readonly int[] ResidueDeleteRetryDelaysMs = [200, 400, 800, 1600, 3200];

    // Upper bound for the whole residue walk, so a very large or slow folder cannot hang the Remove dialog; what is left is
    // reported as residue. The retries wait about 6 s in total, however many files are locked.
    private static readonly TimeSpan ResidueCleanupBudget = TimeSpan.FromSeconds(15);

    public async Task<(bool Success, IReadOnlyList<GitWorktreeInfo> Worktrees, string? ErrorCode, string? ErrorMessage)> ListWorktreesAsync(
        string mainRepositoryPath,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mainRepositoryPath) || !Directory.Exists(mainRepositoryPath))
            return (false, [], "RepositoryNotFound", "Repository not found.");

        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git",
            ["worktree", "list", "--porcelain"],
            mainRepositoryPath,
            null,
            ct,
            GitLockIntent.Read);

        if (exitCode != 0)
        {
            var error = CombineOutput(stdout, stderr) ?? "git worktree list failed";
            logger.LogError("Git worktree list failed for {RepoPath}. ExitCode={ExitCode}", mainRepositoryPath, exitCode);
            return (false, [], "GitFailed", error);
        }

        return (true, GitWorktreePorcelainParser.Parse(stdout), null, null);
    }

    public async Task<(bool Success, GitWorktreeInfo? Worktree, bool AlreadyExisted, string? ErrorCode, string? ErrorMessage)> CreateWorktreeAsync(
        string mainRepositoryPath,
        string worktreePath,
        string? branchName,
        string baseCommitSha,
        CancellationToken ct,
        bool requireBranchAtBase = false)
    {
        if (string.IsNullOrWhiteSpace(mainRepositoryPath) || !Directory.Exists(mainRepositoryPath))
            return (false, null, false, "RepositoryNotFound", "Repository not found.");
        if (string.IsNullOrWhiteSpace(worktreePath))
            return (false, null, false, "InvalidWorktreePath", "worktreePath is required.");
        if (string.IsNullOrWhiteSpace(baseCommitSha))
            return (false, null, false, "InvalidBaseCommit", "baseCommitSha is required.");

        string canonicalWorktreePath;
        try
        {
            canonicalWorktreePath = Path.GetFullPath(worktreePath);
        }
        catch (Exception ex)
        {
            return (false, null, false, "InvalidWorktreePath", ex.Message);
        }

        // The App repeats a create whose answer it lost, and the first one can still be writing the files. To the checks below
        // it looks like one that was cut off, so they would stop it and delete its files. The repeat takes what it leaves.
        using var turn = await _createTurns.TakeAsync(
            RepositoryPathKey.Normalize(canonicalWorktreePath),
            CreateWaitReportInterval,
            () => CommandLineStreamAmbient.Current.Value?.Invoke(new CommandLineStreamEvent(
                WorkerCommandStreamKind.Stdout, $"Waiting for the create of '{canonicalWorktreePath}' that still runs...\n")),
            ct);
        return await CreateWorktreeInTurnAsync(mainRepositoryPath, canonicalWorktreePath, branchName, baseCommitSha, requireBranchAtBase, ct);
    }

    private async Task<(bool Success, GitWorktreeInfo? Worktree, bool AlreadyExisted, string? ErrorCode, string? ErrorMessage)> CreateWorktreeInTurnAsync(
        string mainRepositoryPath,
        string canonicalWorktreePath,
        string? branchName,
        string baseCommitSha,
        bool requireBranchAtBase,
        CancellationToken ct)
    {
        var detach = string.IsNullOrWhiteSpace(branchName);
        var timingStartedAt = Stopwatch.GetTimestamp();
        var (listOk, worktrees, listCode, listError) = await ListWorktreesAsync(mainRepositoryPath, ct);
        if (!listOk)
            return (false, null, false, listCode, listError);
        var preListMs = (long)Stopwatch.GetElapsedTime(timingStartedAt).TotalMilliseconds;

        // Set when git still has an entry for this path, but its folder is gone or empty.
        GitWorktreeInfo? replaced = null;
        // The branch was here before this create. It is checked out as it is: never created, moved, reset or deleted.
        var useExistingBranch = false;
        var existingAtPath = GitWorktreeOccupancy.FindByPath(worktrees, canonicalWorktreePath);
        if (existingAtPath != null)
        {
            var matches = detach
                ? existingAtPath.IsDetached
                  && string.Equals(existingAtPath.HeadSha, baseCommitSha, StringComparison.OrdinalIgnoreCase)
                : GitWorktreeOccupancy.MatchesExpected(existingAtPath, branchName);
            if (!matches)
            {
                return (false, existingAtPath, false, "WorktreePathConflict",
                    $"Path already hosts a worktree on branch '{existingAtPath.BranchName ?? "(detached)"}'.");
            }

            // Only this entry lets a branch that exists be taken over; every other one is refused below, whatever its commit.
            if (requireBranchAtBase && !detach
                && await GetRevisionShaAsync(mainRepositoryPath, $"refs/heads/{branchName}", ct) is { } tip
                && !string.Equals(tip, baseCommitSha, StringComparison.OrdinalIgnoreCase))
            {
                return (false, existingAtPath, false, CreateGitWorktreeErrorCodes.BranchNotAtBase,
                    $"Branch '{branchName}' in '{mainRepositoryPath}' is at {tip}, not at {baseCommitSha} where this repository joins the Feature. "
                    + "Nothing was changed. Keep its commits on another branch and set it back to that commit. Then try again.");
            }

            var (state, stateError) = await ReadCreateStateAsync(mainRepositoryPath, canonicalWorktreePath, ct);
            if (state == CreateState.Unknown)
            {
                var canStartOver = await CanStartOverAsync(mainRepositoryPath, canonicalWorktreePath, existingAtPath, baseCommitSha, ct);
                return (false, null, false, "WorktreeUnfinished", DescribeNoIndex(canonicalWorktreePath, canStartOver));
            }

            if (state == CreateState.Disconnected)
                return (false, null, false, WorktreeRemovalErrorCodes.DisconnectedFolder, DescribeDisconnected(mainRepositoryPath, canonicalWorktreePath));
            if (state == CreateState.Unreadable)
            {
                logger.LogWarning("Git cannot read the worktree at {WorktreePath}: {Error}", canonicalWorktreePath, stateError);
                return (false, null, false, WorktreeRemovalErrorCodes.WorktreeUnreadable,
                    $"{DescribeUnreadable(mainRepositoryPath, canonicalWorktreePath)} Then try again.");
            }

            if (state == CreateState.NoFolder)
            {
                if (CheckRegistrationMayBeReplaced(existingAtPath, canonicalWorktreePath) is { } kept)
                    return (false, null, false, kept.Code, kept.Message);
                if (FindMovedWorktree(canonicalWorktreePath) is { } movedTo)
                {
                    return (false, null, false, WorktreeRemovalErrorCodes.WorktreeMoved,
                        $"{DescribeMoved(canonicalWorktreePath, movedTo)} Move it back. Then try again.");
                }

                if (!detach && await FindUnfinishedUseOfBranchAsync(mainRepositoryPath, branchName!, ct) is { } inUse)
                    return (false, null, false, "BranchOccupied", inUse);

                logger.LogWarning(
                    "Worktree at {WorktreePath} is registered but its folder is gone or empty; creating it again.", canonicalWorktreePath);
                replaced = existingAtPath;
                worktrees = worktrees.Where(w => !ReferenceEquals(w, existingAtPath)).ToList();
                useExistingBranch = !detach && await GetRevisionShaAsync(mainRepositoryPath, $"refs/heads/{branchName}", ct) != null;
            }

            if (state == CreateState.Finished)
            {
                // It is in use again (Repair), so nothing may still say that its folder is waiting to be deleted.
                if (PendingDeleteMarker.Withdraw(canonicalWorktreePath) is { } stillMarked)
                    return (false, null, false, "PendingDeleteMarkerInUse", stillMarked);

                DeleteCreateRecord(canonicalWorktreePath);
                logger.LogInformation(
                    "Worktree already exists at {WorktreePath} on {Branch}; treating create as idempotent success.",
                    canonicalWorktreePath, branchName ?? "(detached)");
                return (true, existingAtPath, true, null, null);
            }

            // Registered but never finished: the files of an earlier create were not all written (its process was
            // killed, or the Worker stopped). Without an index it holds no staged work and no commit, so it is removed
            // and created again below instead of being reported as an existing, finished worktree.
            if (state == CreateState.Unfinished)
            {
                // What refuses the create below refuses it here already: once the worktree is gone, a branch that stays has no
                // entry that says whose it is, and every later create is refused because of it.
                if (!detach && GitWorktreeOccupancy.FindByBranch(worktrees.Where(w => !ReferenceEquals(w, existingAtPath)), branchName) is { } user)
                    return (false, user, false, "BranchOccupied", $"Branch '{branchName}' is already checked out at '{user.WorktreePath}'.");
                if (!detach && await FindUnfinishedUseOfBranchAsync(mainRepositoryPath, branchName!, ct) is { } inUse)
                    return (false, null, false, "BranchOccupied", inUse);
                // Given back at once: the removal claims the folder for itself.
                using (var free = access.TryAcquireShared(canonicalWorktreePath, RepositoryAccessKind.Mutating))
                {
                    if (free == null)
                        return (false, null, false, "PathUnderRemoval", DescribeUnderRemoval(canonicalWorktreePath));
                }

                logger.LogWarning(
                    "Worktree at {WorktreePath} was never finished (no index); removing it to create it again.", canonicalWorktreePath);
                var unfinishedError = await RemoveUnfinishedExistingWorktreeAsync(mainRepositoryPath, canonicalWorktreePath, branchName, baseCommitSha, ct);
                if (unfinishedError != null)
                {
                    return (false, null, false, "WorktreeUnfinished",
                        $"The worktree at '{canonicalWorktreePath}' was not finished, and it could not be removed to create it again: {unfinishedError}");
                }

                useExistingBranch = !detach && await GetRevisionShaAsync(mainRepositoryPath, $"refs/heads/{branchName}", ct) != null;
                (listOk, worktrees, listCode, listError) = await ListWorktreesAsync(mainRepositoryPath, ct);
                if (!listOk)
                    return (false, null, false, listCode, listError);
            }
        }

        var branchOccupied = detach ? null : GitWorktreeOccupancy.FindByBranch(worktrees, branchName);
        if (branchOccupied != null)
        {
            return (false, branchOccupied, false, "BranchOccupied",
                $"Branch '{branchName}' is already checked out at '{branchOccupied.WorktreePath}'.");
        }

        // Nothing says whose branch it is, so it is neither taken over nor deleted.
        if (!detach && !useExistingBranch && await GetRevisionShaAsync(mainRepositoryPath, $"refs/heads/{branchName}", ct) != null)
        {
            if (await FindUnfinishedUseOfBranchAsync(mainRepositoryPath, branchName!, ct) is { } inUse)
                return (false, null, false, "BranchOccupied", inUse);
            return (false, null, false, "GitFailed", await DescribeBranchWithoutWorktreeAsync(mainRepositoryPath, branchName!, ct));
        }

        // Held from the checks below until git has created the worktree. A removal or a leftover-folder sweep claims
        // the folder (or the Feature root above it) exclusively, so it either finishes before this starts - the lease
        // is then refused - or waits for this add and sees the new worktree in its re-check, instead of deleting a
        // worktree that appeared between its check and its delete.
        using var addLease = access.TryAcquireShared(canonicalWorktreePath, RepositoryAccessKind.Mutating);
        if (addLease == null)
        {
            return (false, null, false, "PathUnderRemoval", DescribeUnderRemoval(canonicalWorktreePath));
        }

        using var running = new RunningCreate(_runningCreates, canonicalWorktreePath);

        if (File.Exists(canonicalWorktreePath))
        {
            return (false, null, false, "PathExists",
                $"Worktree path already exists on disk: {canonicalWorktreePath}");
        }

        if (replaced != null)
            DeleteEmptySubfolders(canonicalWorktreePath);

        // An existing, empty folder is allowed (D1): residue cleanup can legitimately leave an empty
        // worktree folder behind, and git worktree add works fine with an empty target directory.
        if (Directory.Exists(canonicalWorktreePath) && Directory.EnumerateFileSystemEntries(canonicalWorktreePath).Any())
        {
            return (false, null, false, "PathExists",
                $"Worktree path already exists on disk: {canonicalWorktreePath}");
        }

        var parent = Path.GetDirectoryName(canonicalWorktreePath);
        if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
            logger.LogInformation("Created worktree parent directory: {Path}", parent);
        }

        // Feature worktrees live deeper than Workspace checkouts; allow paths over 260 characters on Windows.
        var longPathsStartedAt = Stopwatch.GetTimestamp();
        _configuration.EnsureWindowsLongPaths(mainRepositoryPath, ct);
        var longPathsMs = (long)Stopwatch.GetElapsedTime(longPathsStartedAt).TotalMilliseconds;

        // Only git's own lock gets here (CheckRegistrationMayBeReplaced); a single --force stops at any lock.
        if (replaced is { IsLocked: true })
        {
            var (unlockExit, unlockStdout, unlockStderr) = await runner.RunAsync(
                "git", ["worktree", "unlock", canonicalWorktreePath], mainRepositoryPath, null, ct);
            if (unlockExit != 0)
                return (false, null, false, "GitFailed", CombineOutput(unlockStdout, unlockStderr) ?? "git worktree unlock failed");
        }

        // Offline-safe: start from local commit SHA; never --force for normal creation. With a registration to replace it is
        // git's own way to do that: only the entry of this path goes, in the same process that writes the new one, and git still
        // refuses when the entry is locked or the folder is no longer empty (measured with git 2.55). It does not check
        // whether the branch is in use; that was done above.
        // --no-checkout: registering the worktree is quick, but writing its files takes as long as the checkout of the
        // original clone did, and git worktree add prints nothing while it does that when its output is not a terminal.
        // The files are written by the checkout below instead, which can be told to report progress.
        string[] what = detach
            ? ["--detach", "--", canonicalWorktreePath, baseCommitSha]
            : useExistingBranch
                ? ["--", canonicalWorktreePath, branchName!]
                : ["-b", branchName!, "--", canonicalWorktreePath, baseCommitSha];
        string[] addArgs = ["worktree", "add", "--no-checkout", .. replaced == null ? Array.Empty<string>() : ["--force"], .. what];
        var addStartedAt = Stopwatch.GetTimestamp();
        // A removal that outwaits its grace period cancels the lease; the add then stops instead of racing the delete.
        using var addCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, addLease.Yield);
        int exitCode;
        string? stdout;
        string? stderr;
        try
        {
            (exitCode, stdout, stderr) = await runner.RunAsync(
                "git",
                addArgs,
                mainRepositoryPath,
                null,
                addCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            await UndoAddAsync();
            throw;
        }

        var addMs = (long)Stopwatch.GetElapsedTime(addStartedAt).TotalMilliseconds;

        if (exitCode != 0)
        {
            var error = CombineOutput(stdout, stderr) ?? "git worktree add failed";
            logger.LogError(
                "Git worktree add failed for {RepoPath}. Branch={Branch}, Path={WorktreePath}, ExitCode={ExitCode}",
                mainRepositoryPath, branchName, canonicalWorktreePath, exitCode);
            var leftError = await UndoAddAsync();
            return (false, null, false, "GitFailed", leftError == null
                ? error
                : $"{error} Removing what git had created before that failed too ({leftError}).");
        }

        // From here on the folder is a live worktree. The marker of a removed Feature that had this path, or a folder above it,
        // would vouch for whatever is written here once git loses the registration.
        if (PendingDeleteMarker.Withdraw(canonicalWorktreePath) is { } markerInUse)
        {
            var undoError = await UndoAsync();
            return (false, null, false, "PendingDeleteMarkerInUse", undoError == null
                ? markerInUse
                : $"{markerInUse} Removing the unfinished worktree failed too ({undoError}).");
        }

        WriteCreateRecord(canonicalWorktreePath);

        // --progress makes git report "Updating files: n% (x/y)" although its output is not a terminal. Those lines
        // are the heartbeat: GitProcessRunner gives this command the clone tier (no total bound by default, killed only
        // after CloneIdleTimeoutSeconds without output), and every line streamed to the App also restarts the App's
        // own inactivity window for this Worker command. --force populates the empty index and working tree from HEAD.
        var checkoutStartedAt = Stopwatch.GetTimestamp();
        string? checkoutError;
        try
        {
            var (checkoutExit, checkoutStdout, checkoutStderr) = await runner.RunAsync(
                "git",
                ["checkout", "--progress", "--force"],
                canonicalWorktreePath,
                null,
                addCancellation.Token);
            checkoutError = checkoutExit == 0
                ? null
                : CombineOutput(checkoutStdout, checkoutStderr) ?? "git checkout failed";
        }
        catch (OperationCanceledException)
        {
            await UndoAsync();
            throw;
        }

        var checkoutMs = (long)Stopwatch.GetElapsedTime(checkoutStartedAt).TotalMilliseconds;
        if (checkoutError != null)
        {
            logger.LogError(
                "Git checkout of new worktree failed for {RepoPath}. Branch={Branch}, Path={WorktreePath}. {Error}",
                mainRepositoryPath, branchName, canonicalWorktreePath, checkoutError);
            if (useExistingBranch)
            {
                return (false, null, false, "CheckoutFailed",
                    $"Writing the worktree files failed. Branch '{branchName}' and its commits are unchanged. Try again. {checkoutError}");
            }

            var cleanupError = await UndoAsync();
            return (false, null, false, "CheckoutFailed", cleanupError == null
                ? $"Writing the worktree files failed; the worktree was removed again. {checkoutError}"
                : $"Writing the worktree files failed, and removing the unfinished worktree failed too ({cleanupError}). {checkoutError}");
        }

        DeleteCreateRecord(canonicalWorktreePath);

        var verifyStartedAt = Stopwatch.GetTimestamp();
        var (verifyOk, after, verifyCode, verifyError) = await ListWorktreesAsync(mainRepositoryPath, ct);
        if (!verifyOk)
            return (false, null, false, verifyCode, verifyError);
        var verifyMs = (long)Stopwatch.GetElapsedTime(verifyStartedAt).TotalMilliseconds;

        var created = GitWorktreeOccupancy.FindByPath(after, canonicalWorktreePath)
            ?? GitWorktreeOccupancy.FindByBranch(after, branchName);
        if (created == null)
        {
            return (false, null, false, "VerifyFailed",
                "Worktree was created but could not be found in git worktree list.");
        }

        logger.LogInformation(
            "Git worktree created for {RepoPath}. Branch={Branch}, Path={WorktreePath}, Head={Head}. PreListMs={PreListMs} LongPathsMs={LongPathsMs} AddMs={AddMs} CheckoutMs={CheckoutMs} VerifyListMs={VerifyListMs}",
            mainRepositoryPath, created.BranchName, created.WorktreePath, created.HeadSha, preListMs, longPathsMs, addMs, checkoutMs, verifyMs);
        return (true, created, false, null, null);

        // With a branch that was already here the unfilled worktree stays registered. The next try finds it unfinished and creates it
        // again; without the entry nothing would say that the branch belongs to this worktree, and it would be refused.
        async Task<string?> UndoAsync() => useExistingBranch
            ? null
            : await RemoveUnfilledWorktreeAsync(mainRepositoryPath, canonicalWorktreePath, branchName, baseCommitSha);

        async Task<string?> UndoAddAsync()
        {
            if (useExistingBranch)
                return null;
            // Given back first: the removal claims the folder for itself.
            addLease.Dispose();
            return await RemoveWhatAddLeftAsync(mainRepositoryPath, canonicalWorktreePath, branchName, baseCommitSha);
        }
    }

    /// <summary>
    /// Undoes a <c>git worktree add</c> that failed or was killed. Git makes the branch first and registers the worktree after
    /// that, so either can be there without the rest, and a branch that belongs to no worktree refuses every later create of
    /// that name. The branch did not exist right before the add, and it goes only while it is at the base commit and no worktree
    /// uses it. Runs uncancellable, since it also runs after a cancellation. Returns null on success, else what failed.
    /// </summary>
    private async Task<string?> RemoveWhatAddLeftAsync(string mainRepositoryPath, string worktreePath, string? createdBranch, string baseCommitSha)
    {
        string? error;
        try
        {
            var (listOk, worktrees, _, listError) = await ListWorktreesAsync(mainRepositoryPath, CancellationToken.None);
            if (!listOk)
                error = listError ?? "The worktrees could not be read.";
            else if (GitWorktreeOccupancy.FindByPath(worktrees, worktreePath) is not null)
                error = await RemoveUnfinishedExistingWorktreeAsync(mainRepositoryPath, worktreePath, createdBranch, baseCommitSha, CancellationToken.None);
            else
                error = string.IsNullOrWhiteSpace(createdBranch)
                    ? null
                    : await DeleteBranchAtBaseAsync(mainRepositoryPath, createdBranch, baseCommitSha, CancellationToken.None);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (error is null)
            logger.LogInformation("Nothing is left of the worktree add at {WorktreePath} (branch {Branch})", worktreePath, createdBranch ?? "(detached)");
        else
            logger.LogError("Could not remove what the worktree add left at {WorktreePath} (branch {Branch}): {Error}", worktreePath, createdBranch ?? "(detached)", error);
        return error;
    }

    /// <summary>
    /// Why the entry of a worktree whose folder is gone or empty is kept, or null when it may be replaced. A lock is how a
    /// person says that the folder is only away for now, for example on a drive that is not connected.
    /// </summary>
    private static (string Code, string Message)? CheckRegistrationMayBeReplaced(GitWorktreeInfo registration, string worktreePath)
    {
        if (registration.IsLocked && registration.LockReason?.Trim() != GitInitializingLock)
        {
            var reason = string.IsNullOrWhiteSpace(registration.LockReason) ? "" : $" Lock reason: {SafeText.Escape(registration.LockReason.Trim())}.";
            return (WorktreeRemovalErrorCodes.WorktreeLocked,
                $"The worktree at '{worktreePath}' is locked and its folder is not there, so nothing was changed.{reason} "
                + "Bring the folder back (it can be on a drive that is not connected), or unlock the worktree, then try again.");
        }

        return DescribeMissingDrive(worktreePath) is { } missing
            ? (WorktreeRemovalErrorCodes.DriveNotConnected, $"{missing} Then try again.")
            : null;
    }

    private static string? DescribeMissingDrive(string worktreePath)
        => Path.GetPathRoot(worktreePath) is { Length: > 0 } drive && !Directory.Exists(drive)
            ? $"The worktree at '{worktreePath}' is on '{drive}', which is not connected, so nothing was changed. Connect it."
            : null;

    private static string? CombineOutput(string? stdout, string? stderr)
        => GitCliOutput.CombineOutput(stdout, stderr) is { } output ? SafeText.Output(output) : null;

    private static string DescribeUnderRemoval(string worktreePath)
        => $"Worktree path is being removed: {worktreePath}. Try again when the removal has finished.";

    /// <summary>The rename keeps every commit, the reflog and the upstream, also when the branch was pushed (measured with git 2.55).</summary>
    private async Task<string> DescribeBranchWithoutWorktreeAsync(string mainRepositoryPath, string branchName, CancellationToken ct)
    {
        var kept = $"{branchName}-kept";
        for (var n = 2; await GetRevisionShaAsync(mainRepositoryPath, $"refs/heads/{kept}", ct) != null; n++)
            kept = $"{branchName}-kept-{n}";
        return $"Branch '{branchName}' already exists and belongs to no worktree, so it was not touched. To keep its commits, rename it: "
            + $"run 'git branch -m \"{branchName}\" \"{kept}\"' in '{mainRepositoryPath}'. Then try again. "
            + $"The Feature then starts without them; to bring them back, merge '{kept}' into it.";
    }

    /// <summary>
    /// Which worktree has <paramref name="branchName"/> in an unfinished rebase or bisect, as a message, or null. HEAD is
    /// detached during both, so the inventory does not show it, and <c>git worktree add --force</c> does not look: the branch
    /// would be checked out here and moved there at the end of the rebase (measured with git 2.55).
    /// </summary>
    private async Task<string?> FindUnfinishedUseOfBranchAsync(string mainRepositoryPath, string branchName, CancellationToken ct)
    {
        const string unknown = "Could not check whether another worktree uses the branch, so nothing was changed.";
        if (await GitDirectoryLocator.ResolveGitDirAsync(runner, mainRepositoryPath, ct) is not { } gitDir)
            return unknown;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullName = $"refs/heads/{branchName}";
        try
        {
            var commonDirFile = Path.Combine(gitDir, "commondir");
            var commonDir = File.Exists(commonDirFile) ? Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonDirFile).Trim())) : gitDir;
            var linked = Path.Combine(commonDir, "worktrees");
            foreach (var folder in Directory.Exists(linked) ? Directory.GetDirectories(linked).Prepend(commonDir) : [commonDir])
            {
                // rebase --update-refs moves the branches in "update-refs" as well.
                string[] files = [Path.Combine("rebase-merge", "head-name"), Path.Combine("rebase-merge", "update-refs"), Path.Combine("rebase-apply", "head-name"), "BISECT_START"];
                var used = files.Select(f => Path.Combine(folder, f)).Where(File.Exists).SelectMany(File.ReadAllLines)
                    .Any(l => string.Equals(l.Trim(), fullName, comparison) || string.Equals(l.Trim(), branchName, comparison));
                if (!used)
                    continue;

                var link = Path.Combine(folder, "gitdir");
                var where = File.Exists(link) ? Path.GetDirectoryName(File.ReadAllText(link).Trim()) : mainRepositoryPath;
                return $"Branch '{branchName}' is in use by an unfinished rebase or bisect at '{where}'. Finish or abort it, then try again.";
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{unknown} {ex.Message}";
        }
    }

    private enum CreateState
    {
        /// <summary>It has an index.</summary>
        Finished,
        /// <summary>The folder is missing, or there is nothing in it but empty folders.</summary>
        NoFolder,
        /// <summary>Files without the <c>.git</c> file of a worktree: unknown content.</summary>
        Disconnected,
        /// <summary>Git cannot follow its <c>.git</c> file.</summary>
        Unreadable,
        /// <summary>Its create was provably interrupted, or it holds no file at all.</summary>
        Unfinished,
        /// <summary>No index, files, and nothing that says why.</summary>
        Unknown,
    }

    /// <summary>In the worktree's own git directory while <see cref="CreateWorktreeAsync"/> writes its files.</summary>
    private const string CreateRecordFileName = "graymoon-create-unfinished";

    /// <summary>The reason git gives its own lock while <c>git worktree add</c> runs.</summary>
    private const string GitInitializingLock = "initializing";

    /// <summary>
    /// For <see cref="CreateState.Unknown"/>. It has to be right for a finished worktree that lost its index and for a create
    /// that was cut off, because nothing tells them apart (a file that is missing can also be one a person deleted).
    /// <c>git read-tree HEAD</c> writes nothing but the index; <c>git reset</c> also ends an unfinished merge or cherry-pick
    /// (measured with git 2.55). Both fail while an <c>index.lock</c> is there. The <c>.git</c> file has to stay to start
    /// over: with it alone <see cref="ReadCreateStateAsync"/> reports an unfinished create.
    /// </summary>
    /// <param name="canStartOver">Whether deleting the files is offered, see <see cref="CanStartOverAsync"/>.</param>
    private static string DescribeNoIndex(string worktreePath, bool canStartOver)
    {
        var indexLock = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath) is { } gitDir ? Path.Combine(gitDir, "index.lock") : null;
        var unlock = File.Exists(indexLock) ? $"make sure that no git command runs in it, delete '{indexLock}', then " : "";
        return $"The worktree at '{worktreePath}' has no index, so it was kept as it is. "
            + (canStartOver ? "If it holds no work of yours, delete everything in it except the '.git' file and try again. " : "")
            + $"To keep your work, {unlock}run 'git read-tree HEAD' in it and try again. "
            + "Look at the changes before you commit: files that were not written show as deleted, and half-written ones as modified.";
    }

    /// <summary>
    /// Whether a person can delete the files of a worktree without an index and loses nothing but them: it has no commits of
    /// its own, no resolved conflicts of an open merge, cherry-pick or rebase, and no submodule or other repository in it.
    /// </summary>
    private async Task<bool> CanStartOverAsync(
        string mainRepositoryPath, string worktreePath, GitWorktreeInfo registration, string baseCommitSha, CancellationToken ct)
        => string.Equals(registration.HeadSha, baseCommitSha, StringComparison.OrdinalIgnoreCase)
           && FindNestedRepository(worktreePath) is null
           && await ProbeOperationInProgressAsync(worktreePath, ct, runFrom: mainRepositoryPath) == false;

    /// <summary>
    /// The next step for <see cref="CreateState.Disconnected"/>. Deleting the folder is never the advice while a repository is in
    /// it: the folder of a Feature is itself the worktree of the Workspace repository, and holds all the other worktrees.
    /// <c>git worktree repair</c> writes a lost <c>.git</c> file again and touches nothing else (measured with git 2.55).
    /// </summary>
    private static string DescribeDisconnected(string mainRepositoryPath, string worktreePath)
    {
        if (IsLink(worktreePath))
            return $"{DescribeLink(worktreePath)} Remove the link, not what it points to, and try again.";

        var kept = $"'{worktreePath}': {WorktreeRemovalErrorCodes.DisconnectedFolderKept}";
        if (Directory.Exists(Path.Combine(worktreePath, ".git")))
            return $"{kept} It is a Git repository of its own now. Move it to another place, and try again.";
        return FindNestedRepository(worktreePath) is { } nested
            ? $"{kept} It has lost its '.git' file, and there is a repository in it at {SafeText.Quote(nested)} that can hold work. "
              + $"To connect it again, run 'git worktree repair' in '{mainRepositoryPath}' and try again."
            : $"{kept} Check it, delete it yourself, and try again.";
    }

    private static string DescribeLink(string path)
        => $"'{path}' is a link to '{SafeText.Escape(new DirectoryInfo(path).LinkTarget ?? "")}' and not a worktree of its repository, so it was kept.";

    /// <summary>A junction or symbolic link, also one whose target is gone. What cannot be told counts as one: it is not known to be empty.</summary>
    private static bool IsLink(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Where a person moved the folder of a worktree to, or null. Its <c>.git</c> file still leads to the entry of the old place;
    /// a new worktree there would take the entry over, with what is staged, and both folders would use it. Git does not record a
    /// move, so only a rename nearby is found: of the folder itself, or of the Feature folder it is in.
    /// </summary>
    private static string? FindMovedWorktree(string worktreePath)
    {
        if (Path.GetDirectoryName(worktreePath) is not { Length: > 0 } parent)
            return null;

        var candidates = Folders(parent);
        if (Path.GetDirectoryName(parent) is { Length: > 0 } above)
            candidates = candidates.Concat(Folders(above).Select(f => Path.Combine(f, Path.GetFileName(worktreePath))));
        return candidates.FirstOrDefault(c => !GitWorktreeOccupancy.PathsEqual(c, worktreePath) && UsesEntryOf(c, worktreePath));

        static IEnumerable<string> Folders(string folder) => Directory.Exists(folder)
            ? Directory.EnumerateDirectories(folder, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
            : [];

        static bool UsesEntryOf(string candidate, string path)
        {
            try
            {
                if (!File.Exists(Path.Combine(candidate, ".git")) || GitDirectoryLocator.TryReadGitDirFromWorkTree(candidate) is not { } gitDir)
                    return false;
                var link = Path.Combine(gitDir, "gitdir");
                return File.Exists(link)
                       && GitWorktreeOccupancy.PathsEqual(Path.GetDirectoryName(Path.GetFullPath(File.ReadAllText(link).Trim(), gitDir)), path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
    }

    /// <summary>A copy has the same <c>.git</c> file as a moved folder, so the text has to be right for both.</summary>
    private static string DescribeMoved(string worktreePath, string movedTo)
        => $"The worktree folder '{worktreePath}' was moved or copied to '{SafeText.Escape(movedTo)}', which still uses the entry git has for the old place, "
           + "so nothing was changed.";

    /// <summary>Only for a registered worktree: its entry knows the folder, so the repair can write the <c>.git</c> file again (measured with git 2.55).</summary>
    private static string DescribeUnreadable(string mainRepositoryPath, string worktreePath)
        => $"The '.git' file of the worktree at '{worktreePath}' does not lead to its repository, so it was kept as it is. "
           + $"To connect it, run 'git worktree repair' in '{mainRepositoryPath}'.";

    /// <summary>
    /// Whether the checkout of a registered worktree ever completed. Git writes the index at the end of the checkout, so a
    /// worktree with one is finished. One without can be unfinished, or finished with its index deleted later, and then
    /// its files can be work. Only a trace of the interrupted create tells: git's "initializing" lock while
    /// <c>git worktree add</c> itself runs, or GrayMoon's record while the separate checkout of
    /// <see cref="CreateWorktreeAsync"/> runs (git leaves no lock then, measured with git 2.55; a stale
    /// <c>index.lock</c> proves nothing, any git command can leave one).
    /// The <c>.git</c> file is looked for first: without one the folder is no worktree any more, and git only says that it
    /// is not a repository.
    /// Git is started in the main repository: the check also runs while a removal holds the worktree exclusively.
    /// </summary>
    private async Task<(CreateState State, string? Error)> ReadCreateStateAsync(string mainRepositoryPath, string worktreePath, CancellationToken ct)
    {
        // Only the main checkout has a .git folder. Anywhere else it is a repository somebody made there.
        var dotGit = Path.Combine(worktreePath, ".git");
        if (!File.Exists(dotGit) && !(Directory.Exists(dotGit) && GitWorktreeOccupancy.PathsEqual(mainRepositoryPath, worktreePath)))
            return (HoldsNothing(worktreePath) ? CreateState.NoFolder : CreateState.Disconnected, null);

        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath);
        if (gitDir is null)
        {
            var (exitCode, stdout, stderr) = await runner.RunAsync(
                "git", ["-C", worktreePath, "--no-optional-locks", "rev-parse", "--absolute-git-dir"], mainRepositoryPath, null, ct, GitLockIntent.Read);
            gitDir = stdout?.Trim();
            if (exitCode != 0 || string.IsNullOrEmpty(gitDir))
                return (CreateState.Unreadable, CombineOutput(stdout, stderr));
        }

        if (File.Exists(Path.Combine(gitDir, "index")))
            return (CreateState.Finished, null);
        if (File.Exists(Path.Combine(gitDir, CreateRecordFileName)) || IsLockedByGitItself(gitDir))
            return (CreateState.Unfinished, null);

        // Cut off before the checkout began: there is only the .git file, and nothing to lose.
        var (count, _) = ScanResidueFiles(worktreePath);
        return (count == 1 && File.Exists(dotGit) ? CreateState.Unfinished : CreateState.Unknown, null);
    }

    /// <summary>
    /// Whether the folder is missing or has nothing but empty folders in it. One that cannot be read holds something, and so does
    /// a link: what it points to is not this folder.
    /// </summary>
    private static bool HoldsNothing(string folder)
    {
        if (IsLink(folder) || File.Exists(folder))
            return false;
        if (!Directory.Exists(folder))
            return true;
        try
        {
            return new DirectoryInfo(folder).EnumerateFileSystemInfos()
                .All(e => e is DirectoryInfo && HoldsNothing(e.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Deletes the empty folders in <paramref name="folder"/>, never a file. What stays is found by the check that follows.</summary>
    private void DeleteEmptySubfolders(string folder)
    {
        if (!Directory.Exists(folder))
            return;
        try
        {
            foreach (var child in new DirectoryInfo(folder).GetDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                DeleteEmptySubfolders(child.FullName);
                child.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete the empty folders in {Folder}.", folder);
        }
    }

    private static bool IsLockedByGitItself(string gitDir)
    {
        try
        {
            var lockFile = Path.Combine(gitDir, "locked");
            return File.Exists(lockFile) && File.ReadAllText(lockFile).Trim() == GitInitializingLock;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void WriteCreateRecord(string worktreePath)
    {
        try
        {
            if (GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath) is { } gitDir)
            {
                File.WriteAllText(
                    Path.Combine(gitDir, CreateRecordFileName),
                    "GrayMoon is writing the files of this worktree. When this file is left behind, that was interrupted.\n");
                return;
            }

            logger.LogWarning("Could not record the create of {WorktreePath}: its git directory was not found.", worktreePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not record the create of {WorktreePath}. If it is interrupted now, its folder is kept.", worktreePath);
        }
    }

    private void DeleteCreateRecord(string worktreePath)
    {
        try
        {
            if (GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath) is { } gitDir)
                File.Delete(Path.Combine(gitDir, CreateRecordFileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The worktree has its index now, which counts first. The next Repair tries again.
            logger.LogWarning(ex, "Could not delete the create record of {WorktreePath}.", worktreePath);
        }
    }

    /// <summary>
    /// Removes a registered worktree found unfinished by <see cref="ReadCreateStateAsync"/>, through
    /// <see cref="RemoveWorktreeCoreAsync"/> (releases the Worker's own handles on it, checks it again, clears git's
    /// "initializing" lock, and removes the folder), then the Feature branch when it still points at the base commit, so the create can start
    /// over. A branch that has moved stays, and the create checks it out. Returns null on success, else what failed.
    /// </summary>
    private async Task<string?> RemoveUnfinishedExistingWorktreeAsync(
        string mainRepositoryPath, string worktreePath, string? branchName, string baseCommitSha, CancellationToken ct)
    {
        var (removed, _, removeCode, removeError, _) = await RemoveWorktreeCoreAsync(
            mainRepositoryPath, worktreePath, force: true, unfinishedCreate: true, ct);
        if (!removed)
            return removeError ?? removeCode ?? "git worktree remove failed";

        if (string.IsNullOrWhiteSpace(branchName))
            return null;

        var tip = await GetRevisionShaAsync(mainRepositoryPath, $"refs/heads/{branchName}", CancellationToken.None);
        return tip != null && !string.Equals(tip, baseCommitSha, StringComparison.OrdinalIgnoreCase)
            ? null
            : await DeleteBranchAtBaseAsync(mainRepositoryPath, branchName, baseCommitSha, CancellationToken.None);
    }

    /// <summary>
    /// Why a worktree that a create left unfinished may not be thrown away, or null when it may. Nobody reviews that
    /// removal, and git's status reports every file as a change, so this is checked instead, under the exclusive claim:
    /// it is still unfinished, only git's own lock is on it, and every file in it is one the checkout wrote. The files are
    /// for <see cref="DescribeChangeSince"/> right before the delete.
    /// </summary>
    private async Task<(string? Kept, Dictionary<string, FileMark> Files)> CheckUnfinishedCreateAsync(
        string mainRepositoryPath, string worktreePath, GitWorktreeInfo registration, string? lockReason, CancellationToken ct)
    {
        if (registration.IsLocked && !string.Equals(lockReason, GitInitializingLock, StringComparison.Ordinal))
        {
            return ("The worktree is locked, so it was kept."
                + (string.IsNullOrWhiteSpace(lockReason) ? "" : $" Lock reason: {SafeText.Escape(lockReason.Trim())}."), []);
        }

        if (!Directory.Exists(worktreePath))
            return (null, []);
        var (state, error) = await ReadCreateStateAsync(mainRepositoryPath, worktreePath, ct);
        switch (state)
        {
            case CreateState.Finished:
                return ("It was finished in the meantime, so it was kept. Try again.", []);
            case CreateState.Unknown:
                return (DescribeNoIndex(worktreePath, canStartOver: false), []);
            case CreateState.NoFolder:
                return ("Its folder was emptied in the meantime. Try again.", []);
            case CreateState.Disconnected:
                return (DescribeDisconnected(mainRepositoryPath, worktreePath), []);
            case CreateState.Unreadable:
                logger.LogWarning("Git cannot read the worktree at {WorktreePath}: {Error}", worktreePath, error);
                return (DescribeUnreadable(mainRepositoryPath, worktreePath), []);
        }

        return await CheckOnlyCheckedOutFilesAsync(mainRepositoryPath, worktreePath, registration.HeadSha, ct);
    }

    /// <summary>
    /// Null when every file in <paramref name="worktreePath"/> is one of <paramref name="commit"/> as the checkout writes it, whole or
    /// cut off; else why the folder is kept. A file that git did not compare never counts as unchanged. The files are the ones that
    /// were compared, for <see cref="DescribeChangeSince"/> right before the delete.
    /// </summary>
    private async Task<(string? Kept, Dictionary<string, FileMark> Files)> CheckOnlyCheckedOutFilesAsync(string mainRepositoryPath, string worktreePath, string? commit, CancellationToken ct)
    {
        const string unknown = "Its files could not be compared with the ones of the commit, so it was kept.";
        if (string.IsNullOrWhiteSpace(commit))
            return (unknown, []);

        Dictionary<string, FileMark> files;
        try
        {
            files = ReadFileMarks(worktreePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"{unknown} {ex.Message}", []);
        }

        if (files.Count == 0)
            return (null, files);

        try
        {
            var (kept, error) = await CompareFilesAsync(mainRepositoryPath, worktreePath, commit.Trim(), files.Keys, ct);
            return (error is null ? kept : $"{unknown} {error}".TrimEnd(), files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"{unknown} {ex.Message}", files);
        }
    }

    /// <summary>What shows that a file was written while this class worked. It never decides whose file it is.</summary>
    private readonly record struct FileMark(long Length, DateTime LastWriteTimeUtc, string? LinkTarget);

    /// <summary>Every file and link in <paramref name="worktreePath"/> but its <c>.git</c>, by relative path. Throws when a folder cannot be read.</summary>
    private static Dictionary<string, FileMark> ReadFileMarks(string worktreePath)
    {
        var files = new Dictionary<string, FileMark>(StringComparer.Ordinal);
        if (!Directory.Exists(worktreePath))
            return files;

        VisitResidueEntries(worktreePath, entry =>
        {
            var name = Path.GetRelativePath(worktreePath, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
            if (name == ".git")
                return;
            var isLink = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            // The listing of a folder can be older than the file while a program still has it open.
            entry.Refresh();
            var mark = new FileMark(
                !isLink && entry is FileInfo { Exists: true } file ? file.Length : -1, entry.LastWriteTimeUtc, isLink ? entry.LinkTarget : null);
            // Linux allows names that are not valid text, and two of them can read the same: one would stand for both.
            if (!files.TryAdd(name, mark))
                throw new IOException($"Two files have a name that reads {SafeText.Quote(name)}.");
        }, throwWhenUnreadable: true);
        return files;
    }

    /// <summary>
    /// Null when <paramref name="worktreePath"/> still holds exactly <paramref name="files"/>; else why it is kept. Comparing takes
    /// longer the larger the repository is, so this comes once more directly before the delete.
    /// </summary>
    private static string? DescribeChangeSince(string worktreePath, Dictionary<string, FileMark> files)
    {
        try
        {
            var now = ReadFileMarks(worktreePath);
            var changed = now.Where(f => !files.TryGetValue(f.Key, out var before) || before != f.Value).Select(f => f.Key)
                .Concat(files.Keys.Where(name => !now.ContainsKey(name))).FirstOrDefault();
            return changed is null ? null : $"A file in it changed while it was checked ({SafeText.Quote(changed)}), so it was kept. Try again.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Its files could not be read again before the delete, so it was kept. {ex.Message}";
        }
    }

    /// <summary>In the worktree's own git directory while its files are compared.</summary>
    private const string CompareFolderName = "graymoon-compare";

    private const string MoveFilesOut = "Move your files out of it, then try again.";

    /// <summary>
    /// Why the worktree is kept for one of the files in it (<paramref name="names"/>, as they are on the disk), or null when each is
    /// a file of <paramref name="commit"/> with nothing in it that git would commit. A filter of the repository can drop
    /// something on commit, and git does not report that as a change either. It is not
    /// asked who wrote a file: one that is empty or an exact beginning of what the checkout writes is a file the checkout was cut off
    /// in, and nothing is lost with it. Git says what the checkout writes, with its line endings and filters: it reads the commit into
    /// an index of its own, lists what differs, and checks only that out into an empty folder. There the attributes come from
    /// the commit, also when the <c>.gitattributes</c> of the worktree is itself cut off (measured with git 2.55 and 2.43, with
    /// Git LFS, links, and checkouts of one and four workers killed in the middle).
    /// Git is asked about the whole commit, never about names from the disk: it compares names exactly, and one it does not find
    /// gives no difference and exit code 0. So every file of the commit is compared, one git does not find or cannot look at is listed
    /// as different, and a file here that belongs to exactly one of the commit and is not listed was compared and is the same.
    /// Not <c>git diff</c>: it leaves out a file it cannot look at (a path that is too long for it) and still exits with 0.
    /// </summary>
    private async Task<(string? Kept, string? Error)> CompareFilesAsync(
        string mainRepositoryPath, string worktreePath, string commit, IReadOnlyCollection<string> names, CancellationToken ct)
    {
        if (GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath) is not { } gitDir)
            return (null, "Its git directory was not found.");

        var folder = Path.Combine(gitDir, CompareFolderName);
        var tree = Path.Combine(folder, "tree");
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(tree);
        try
        {
            using var index = new GitProcessEnvironmentScope(new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(folder, "index") });
            var (exitCode, stdout, stderr) = await runner.RunAsync(
                "git", ["-C", worktreePath, "read-tree", commit], mainRepositoryPath, null, ct);
            if (exitCode != 0)
                return (null, CombineOutput(stdout, stderr) ?? "git read-tree failed");

            (exitCode, stdout, stderr) = await runner.RunAsync(
                "git", ["-C", worktreePath, "ls-files", "-v", "-z"], mainRepositoryPath, null, ct, GitLockIntent.Read);
            if (exitCode != 0)
                return (null, CombineOutput(stdout, stderr) ?? "git ls-files failed");

            // Each with its tag: "H" is a file git compares with the disk, one it skips or assumes to be unchanged has another letter.
            var committed = (stdout ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .ToLookup(entry => entry[2..], OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (names.FirstOrDefault(name => !committed.Contains(name)) is { } foreign)
                return ($"It holds a file that is not from the repository ({SafeText.Quote(foreign)}), so it was kept. {MoveFilesOut}", null);

            // On Windows the disk can have another case than the commit, and two files of the commit can be one file there.
            var nameOnDisk = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                if (committed[name].ToArray() is not [['H', ' ', .. var committedName]] || !nameOnDisk.TryAdd(committedName, name))
                    return ($"It holds a file that git could not compare ({SafeText.Quote(name)}), so it was kept. {MoveFilesOut}", null);
            }

            (exitCode, stdout, stderr) = await runner.RunAsync(
                "git", ["-C", worktreePath, "ls-files", "--modified", "-z"], mainRepositoryPath, null, ct, GitLockIntent.Read);
            if (exitCode != 0)
                return (null, CombineOutput(stdout, stderr) ?? "git ls-files --modified failed");

            // The rest of the list was not written yet.
            var differ = (stdout ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(nameOnDisk.ContainsKey).ToList();
            if (differ.Count == 0)
                return (null, null);

            (exitCode, stdout, stderr) = await runner.RunAsync(
                "git", [$"--git-dir={gitDir}", $"--work-tree={tree}", "checkout-index", "-z", "--stdin"], mainRepositoryPath,
                Encoding.UTF8.GetBytes(string.Join('\0', differ) + "\0"), ct);
            if (exitCode != 0)
                return (null, CombineOutput(stdout, stderr) ?? "git checkout-index failed");

            // One that git did not find under the name of the commit fails here, when it is opened.
            return differ.Find(name => !IsBeginningOf(Path.Combine(worktreePath, name), Path.Combine(tree, name))) is { } other
                ? ($"It holds a file with content that is not in the commit ({SafeText.Quote(nameOnDisk[other])}), so it was kept. {MoveFilesOut}", null)
                : (null, null);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It goes with the entry of the worktree; the next comparison deletes it first.
                logger.LogWarning(ex, "Could not delete {Folder} after comparing files.", folder);
            }
        }
    }

    private static bool IsBeginningOf(string path, string wholePath)
    {
        var file = new FileInfo(path);
        var whole = new FileInfo(wholePath);
        if (file.LinkTarget is not null || whole.LinkTarget is not null)
            return file.LinkTarget == whole.LinkTarget;
        if (!whole.Exists)
            return false;

        using var have = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var want = whole.OpenRead();
        if (have.Length > want.Length)
            return false;

        var haveBuffer = new byte[81_920];
        var wantBuffer = new byte[haveBuffer.Length];
        int read;
        while ((read = have.ReadAtLeast(haveBuffer, haveBuffer.Length, throwOnEndOfStream: false)) > 0)
        {
            if (want.ReadAtLeast(wantBuffer.AsSpan(0, read), read, throwOnEndOfStream: false) != read
                || !haveBuffer.AsSpan(0, read).SequenceEqual(wantBuffer.AsSpan(0, read)))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Deletes a Feature branch that a create made and nothing has used: only while it still points at
    /// <paramref name="baseCommitSha"/>, so a branch that has moved (has commits of its own) is never deleted. A branch
    /// that does not exist counts as deleted. Returns null on success, else what failed.
    /// Git compares the commit itself while it holds the lock on the branch; <c>git branch -D</c> would delete a commit made after
    /// the check. What <c>branch -D</c> does besides is done here: it refuses a branch in use, and removes its config section
    /// (the reflog goes with the ref in both). With <c>--no-deref</c> a symbolic ref goes itself, not the branch it points to; the
    /// commit is compared all the same (measured with git 2.55).
    /// </summary>
    private async Task<string?> DeleteBranchAtBaseAsync(string mainRepositoryPath, string branchName, string baseCommitSha, CancellationToken ct)
    {
        var (tipExit, tipStdout, _) = await runner.RunAsync(
            "git", ["rev-parse", "--verify", "--quiet", "--end-of-options", $"refs/heads/{branchName}^{{commit}}"],
            mainRepositoryPath, null, ct, GitLockIntent.Read);
        if (tipExit != 0)
            return null;

        var tip = tipStdout?.Trim();
        if (!string.Equals(tip, baseCommitSha, StringComparison.OrdinalIgnoreCase))
            return $"Branch '{branchName}' was left in place because it has moved from the base commit {baseCommitSha} to {tip}.";

        var (listOk, worktrees, _, listError) = await ListWorktreesAsync(mainRepositoryPath, ct);
        if (!listOk)
            return $"Branch '{branchName}' was left in place because the worktrees could not be read. {listError}".TrimEnd();
        if (GitWorktreeOccupancy.FindByBranch(worktrees, branchName) is { } user)
            return $"Branch '{branchName}' was left in place because it is checked out at '{user.WorktreePath}'.";
        if (await FindUnfinishedUseOfBranchAsync(mainRepositoryPath, branchName, ct) is { } inUse)
            return inUse;

        var (deleteExit, deleteStdout, deleteStderr) = await runner.RunAsync(
            "git", ["update-ref", "--no-deref", "-d", $"refs/heads/{branchName}", tip!], mainRepositoryPath, null, ct);
        if (deleteExit != 0)
            return $"Branch '{branchName}' was left in place. {CombineOutput(deleteStdout, deleteStderr)}".TrimEnd();

        await RemoveBranchConfigAsync(mainRepositoryPath, branchName, ct);
        return null;
    }

    /// <summary>The settings of a deleted branch (upstream, description): a later branch of that name would inherit them.</summary>
    private async Task RemoveBranchConfigAsync(string mainRepositoryPath, string branchName, CancellationToken ct)
    {
        var section = $"branch.{branchName}";
        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git", ["config", "--local", "--name-only", "-z", "--list"], mainRepositoryPath, null, ct, GitLockIntent.Read);
        if (exitCode == 0)
        {
            // The part after the last dot is the name of the setting; a branch name can have dots of its own.
            if (!(stdout ?? "").Split('\0').Any(k => k.LastIndexOf('.') is var dot and > 0 && k[..dot] == section))
                return;
            (exitCode, stdout, stderr) = await runner.RunAsync(
                "git", ["config", "--local", "--remove-section", section], mainRepositoryPath, null, ct);
        }

        if (exitCode != 0)
            logger.LogWarning("Branch {Branch} was deleted, but its settings in {RepoPath} were not: {Error}", branchName, mainRepositoryPath, CombineOutput(stdout, stderr));
    }

    /// <summary>
    /// Undoes a <c>git worktree add --no-checkout</c> whose checkout did not finish, so a half-written worktree is never
    /// left registered (a later Create or Repair would otherwise accept it as already there). Removes the worktree and,
    /// when the add created a branch, that branch: it was made a moment ago at the base commit and holds no work.
    /// Runs uncancellable, since it also runs after a cancellation. Returns null on success, else what failed.
    /// </summary>
    private async Task<string?> RemoveUnfilledWorktreeAsync(string mainRepositoryPath, string worktreePath, string? createdBranch, string baseCommitSha)
    {
        var failures = new List<string>();
        try
        {
            var (kept, files) = await CheckOnlyCheckedOutFilesAsync(mainRepositoryPath, worktreePath, baseCommitSha, CancellationToken.None);
            kept ??= DescribeChangeSince(worktreePath, files);
            if (kept is not null)
            {
                logger.LogWarning("Unfinished worktree {WorktreePath} was not removed: {Reason}", worktreePath, kept);
                return kept;
            }

            var (removeExit, removeStdout, removeStderr) = await runner.RunAsync(
                "git", ["worktree", "remove", "--force", "--", worktreePath], mainRepositoryPath, null, CancellationToken.None);
            if (removeExit != 0)
                failures.Add(CombineOutput(removeStdout, removeStderr) ?? "git worktree remove failed");
            else if (!string.IsNullOrWhiteSpace(createdBranch)
                     && await DeleteBranchAtBaseAsync(mainRepositoryPath, createdBranch, baseCommitSha, CancellationToken.None) is { } branchError)
            {
                failures.Add(branchError);
            }
        }
        catch (Exception ex)
        {
            failures.Add(ex.Message);
        }

        if (failures.Count == 0)
        {
            logger.LogInformation("Removed unfinished worktree {WorktreePath} (branch {Branch})", worktreePath, createdBranch ?? "(detached)");
            return null;
        }

        var error = string.Join(" ", failures);
        logger.LogError("Could not remove unfinished worktree {WorktreePath} (branch {Branch}): {Error}", worktreePath, createdBranch ?? "(detached)", error);
        return error;
    }

    public Task<(bool Success, bool AlreadyRemoved, string? ErrorCode, string? ErrorMessage, WorktreeResidueResult Residue)> RemoveWorktreeAsync(
        string mainRepositoryPath,
        string worktreePath,
        bool force,
        CancellationToken ct,
        string? featureRootPath = null,
        string? featureStorageRoot = null,
        bool unlock = false,
        string? expectedHeadSha = null,
        string? expectedWorkingTreeFingerprint = null,
        IReadOnlyCollection<string>? repositoryFolderPaths = null)
        => RemoveWorktreeCoreAsync(
            mainRepositoryPath, worktreePath, force, unfinishedCreate: false, ct,
            featureRootPath, featureStorageRoot, unlock, expectedHeadSha, expectedWorkingTreeFingerprint, repositoryFolderPaths);

    /// <param name="unfinishedCreate">
    /// The Worker's own cleanup of a worktree whose create was interrupted: instead of a review it has to pass
    /// <see cref="CheckUnfinishedCreateAsync"/>. Every other forced removal discards only what was reviewed.
    /// </param>
    private async Task<(bool Success, bool AlreadyRemoved, string? ErrorCode, string? ErrorMessage, WorktreeResidueResult Residue)> RemoveWorktreeCoreAsync(
        string mainRepositoryPath,
        string worktreePath,
        bool force,
        bool unfinishedCreate,
        CancellationToken ct,
        string? featureRootPath = null,
        string? featureStorageRoot = null,
        bool unlock = false,
        string? expectedHeadSha = null,
        string? expectedWorkingTreeFingerprint = null,
        IReadOnlyCollection<string>? repositoryFolderPaths = null)
    {
        if (string.IsNullOrWhiteSpace(mainRepositoryPath) || !Directory.Exists(mainRepositoryPath))
            return (false, false, "RepositoryNotFound", "Repository not found.", WorktreeResidueResult.None);
        if (string.IsNullOrWhiteSpace(worktreePath))
            return (false, false, "InvalidWorktreePath", "worktreePath is required.", WorktreeResidueResult.None);

        string canonicalWorktreePath;
        try
        {
            canonicalWorktreePath = Path.GetFullPath(worktreePath);
        }
        catch (Exception ex)
        {
            return (false, false, "InvalidWorktreePath", ex.Message, WorktreeResidueResult.None);
        }

        var (repositoryFolders, notInside) = NormalizeFoldersInside(repositoryFolderPaths, canonicalWorktreePath);
        if (notInside is not null)
            return (false, false, WorktreeRemovalErrorCodes.InvalidRepositoryFolder, $"{notInside}, so nothing was removed.", WorktreeResidueResult.None);

        // Also covers Features created before long-path support was added. Done before the exclusive claim below (the
        // config write takes its own short lease on the main repository and must not run while a claim covers it).
        _configuration.EnsureWindowsLongPaths(mainRepositoryPath, ct);

        // Git runs in the main repository while the claim below is held, so the claim must not cover that folder. When it
        // would, this is a request to remove the main checkout, and it is answered before anything there is evicted.
        if (RepositoryPathKey.IsUnderOrEqual(RepositoryPathKey.Normalize(mainRepositoryPath), RepositoryPathKey.Normalize(canonicalWorktreePath)))
        {
            var (known, inventory, code, error) = await ListWorktreesAsync(mainRepositoryPath, ct);
            if (!known)
                return (false, false, code, error, WorktreeResidueResult.None);
            return IsPrimaryWorktree(inventory, canonicalWorktreePath)
                ? (false, false, "CannotRemovePrimary", "Cannot remove the primary repository worktree.", WorktreeResidueResult.None)
                : (false, false, "InvalidWorktreePath", "The worktree to remove contains the repository folder the removal runs in.", WorktreeResidueResult.None);
        }

        // Removal always wins over the Worker's own handles: watchers on this folder are released, git processes and other
        // holders inside it are cancelled (and killed if they ignore that), and nothing new may start there until this
        // method ends. Programs the Worker did not start are never touched; they are the residue cleanup's problem.
        IRepositoryExclusiveScope removalScope;
        try
        {
            removalScope = await access.AcquireExclusiveAsync([canonicalWorktreePath], ct);
        }
        catch (RepositoryAccessException ex)
        {
            logger.LogError(ex, "Could not release the Worker's own handles on {WorktreePath}", canonicalWorktreePath);
            return (false, false, "ReleaseFailed", ex.Message, WorktreeResidueResult.None);
        }

        using var releaseScope = removalScope;

        var (listOk, worktrees, listCode, listError) = await ListWorktreesAsync(mainRepositoryPath, ct);
        if (!listOk)
            return (false, false, listCode, listError, WorktreeResidueResult.None);

        var existing = GitWorktreeOccupancy.FindByPath(worktrees, canonicalWorktreePath);
        if (existing == null)
        {
            if (CheckDisconnectedFolder(canonicalWorktreePath) is { } kept)
            {
                logger.LogWarning(
                    "Worktree {WorktreePath} is absent from the inventory and its folder was kept: {Code}. {Message}",
                    canonicalWorktreePath, kept.Code, kept.Message);
                var (keptCount, keptSample) = ScanResidueFiles(canonicalWorktreePath);
                return (false, false, kept.Code, kept.Message, new WorktreeResidueResult(true, keptCount, keptSample, kept.Message));
            }

            logger.LogInformation("Worktree {WorktreePath} already absent from inventory; treating remove as success.", canonicalWorktreePath);
            var residueWhenAlreadyGone = await RemoveWorktreeResidueAsync(
                mainRepositoryPath, canonicalWorktreePath, featureRootPath, featureStorageRoot, isRegisteredWorktree: false, ct);
            return (true, true, null, null, residueWhenAlreadyGone);
        }

        // Never remove the main (first / primary) worktree via this primitive.
        if (IsPrimaryWorktree(worktrees, canonicalWorktreePath))
        {
            return (false, false, "CannotRemovePrimary", "Cannot remove the primary repository worktree.", WorktreeResidueResult.None);
        }

        // A forced removal discards what the user reviewed, and an unforced one that names a commit is for a worktree
        // without work of its own. A worktree that is on another commit since then (new commits, a checkout) is neither,
        // and is kept. The commit is the one of the inventory just read.
        if (!string.IsNullOrWhiteSpace(expectedHeadSha)
            && !string.Equals(existing.HeadSha, expectedHeadSha.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (
                false, false, WorktreeRemovalErrorCodes.ChangedSinceReview,
                force
                    ? "The folder is on another commit than when its changes were reviewed, so nothing was discarded."
                    : "The folder is on another commit than expected, so it was kept.",
                WorktreeResidueResult.None);
        }

        var lockReason = existing.IsLocked && (unlock || unfinishedCreate)
            ? await ReadLockReasonAsync(mainRepositoryPath, existing, canonicalWorktreePath, ct)
            : null;
        Dictionary<string, FileMark>? checkedFiles = null;
        if (unfinishedCreate)
        {
            (var inUse, checkedFiles) = await CheckUnfinishedCreateAsync(mainRepositoryPath, canonicalWorktreePath, existing, lockReason, ct);
            if (inUse is not null)
                return (false, false, "WorktreeUnfinished", inUse, WorktreeResidueResult.None);
            unlock = true;
        }

        // The lock is a fact of the inventory just read: it is not learned from the text of git's refusal.
        if (existing.IsLocked && !unlock)
        {
            var reason = string.IsNullOrWhiteSpace(existing.LockReason) ? "" : $" Lock reason: {SafeText.Escape(existing.LockReason.Trim())}.";
            return (false, false, WorktreeRemovalErrorCodes.WorktreeLocked, $"The worktree is locked.{reason}", WorktreeResidueResult.None);
        }

        // What git worktree remove does not protect. It refuses modified and untracked files and submodules, and
        // nothing else: a nested repository inside an ignored folder, a clean worktree in the middle of a rebase,
        // merge or cherry-pick, and commits only a detached HEAD holds are all deleted with exit code 0 (git 2.55).
        var guard = await CheckRemovalGuardsAsync(mainRepositoryPath, canonicalWorktreePath, existing, force, ct);
        if (guard is { } blocked)
        {
            logger.LogWarning(
                "Worktree {WorktreePath} was not removed: {Code}. {Message}", canonicalWorktreePath, blocked.Code, blocked.Message);
            return (false, false, blocked.Code, blocked.Message, WorktreeResidueResult.None);
        }

        // Compared here only to leave the lock alone when the answer is already known. The comparison that counts is the
        // one right before git's delete.
        var discardNeedsReview = force && !unfinishedCreate;
        if (discardNeedsReview && existing.IsLocked
            && await CheckReviewedChangesAsync(mainRepositoryPath, canonicalWorktreePath, expectedHeadSha, expectedWorkingTreeFingerprint, repositoryFolders, ct) is { } alreadyChanged)
        {
            logger.LogWarning("Worktree {WorktreePath} was not removed: {Message}", canonicalWorktreePath, alreadyChanged);
            return (false, false, WorktreeRemovalErrorCodes.ChangedSinceReview, alreadyChanged, WorktreeResidueResult.None);
        }

        // The consent to unlock was for a removal. When the worktree stays, whoever locked it gets the lock back: without
        // it a later plain removal, a move or a prune would touch a folder that was protected.
        var unlocked = false;
        try
        {
            // D5: unlock is only authorized after explicit consent, surfaced in the Remove dialog when
            // InspectWorktree reports the worktree as locked. A failed unlock is logged and the remove below is
            // attempted anyway, so git reports the real reason for any remaining failure.
            if (existing.IsLocked)
            {
                // Set before git runs: a cancelled unlock may have done its work, and locking a locked worktree changes nothing.
                unlocked = true;
                var (unlockExitCode, unlockStdout, unlockStderr) = await runner.RunAsync(
                    "git", new[] { "worktree", "unlock", canonicalWorktreePath }, mainRepositoryPath, null, ct);
                unlocked = unlockExitCode == 0;
                if (!unlocked)
                {
                    logger.LogWarning(
                        "git worktree unlock failed for {WorktreePath}: {Error}",
                        canonicalWorktreePath, CombineOutput(unlockStdout, unlockStderr));
                }
            }

            var result = await DeleteWorktreeAsync(
                mainRepositoryPath, canonicalWorktreePath, existing, force, discardNeedsReview, expectedHeadSha, expectedWorkingTreeFingerprint,
                repositoryFolders, checkedFiles, featureRootPath, featureStorageRoot, ct);
            if (!result.Success && unlocked
                && await LockAgainAsync(mainRepositoryPath, canonicalWorktreePath, lockReason) is { } lockError)
            {
                return (
                    false, false, result.ErrorCode,
                    $"{result.ErrorMessage} The worktree was locked before and could not be locked again: {lockError}", result.Residue);
            }

            return (result.Success, false, result.ErrorCode, result.ErrorMessage, result.Residue);
        }
        catch when (unlocked)
        {
            // Not known whether git had already removed it; then there is nothing left to lock, and that is only logged.
            await LockAgainAsync(mainRepositoryPath, canonicalWorktreePath, lockReason);
            throw;
        }
    }

    /// <summary>
    /// The last part of a removal, under the exclusive claim and after every guard: compares the uncommitted changes with
    /// the reviewed ones when that is needed, looks at the repository folders in the worktree once more, and for an unfinished create
    /// at <paramref name="checkedFiles"/>, lets git delete the worktree, and cleans up what git left behind.
    /// </summary>
    private async Task<(bool Success, string? ErrorCode, string? ErrorMessage, WorktreeResidueResult Residue)> DeleteWorktreeAsync(
        string mainRepositoryPath,
        string canonicalWorktreePath,
        GitWorktreeInfo registration,
        bool force,
        bool discardNeedsReview,
        string? expectedHeadSha,
        string? expectedWorkingTreeFingerprint,
        IReadOnlyCollection<string> repositoryFolders,
        Dictionary<string, FileMark>? checkedFiles,
        string? featureRootPath,
        string? featureStorageRoot,
        CancellationToken ct)
    {
        // Last, so nothing of this method stands between the comparison and git's delete.
        if (discardNeedsReview
            && await CheckReviewedChangesAsync(mainRepositoryPath, canonicalWorktreePath, expectedHeadSha, expectedWorkingTreeFingerprint, repositoryFolders, ct) is { } notReviewed)
        {
            logger.LogWarning("Worktree {WorktreePath} was not removed: {Message}", canonicalWorktreePath, notReviewed);
            return (false, WorktreeRemovalErrorCodes.ChangedSinceReview, notReviewed, WorktreeResidueResult.None);
        }

        // After the comparison, which can take seconds and does not see ignored folders.
        foreach (var folder in repositoryFolders)
        {
            if (CheckRepositoryFolderMayGo(folder, Path.GetRelativePath(canonicalWorktreePath, folder)) is not { } holdsWork)
                continue;

            logger.LogWarning(
                "Worktree {WorktreePath} was not removed because of {Folder}: {Code}. {Message}",
                canonicalWorktreePath, folder, holdsWork.Code, holdsWork.Message);
            return (false, holdsWork.Code, holdsWork.Message, WorktreeResidueResult.None);
        }

        if (checkedFiles is not null && DescribeChangeSince(canonicalWorktreePath, checkedFiles) is { } changedSince)
        {
            logger.LogWarning("Unfinished worktree {WorktreePath} was not removed: {Message}", canonicalWorktreePath, changedSince);
            return (false, "WorktreeUnfinished", changedSince, WorktreeResidueResult.None);
        }

        // Git removes the entry of a missing folder, but not of an empty one ("'.git' does not exist").
        if (Directory.Exists(canonicalWorktreePath) && HoldsNothing(canonicalWorktreePath))
        {
            DeleteEmptySubfolders(canonicalWorktreePath);
            try
            {
                Directory.Delete(canonicalWorktreePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The empty worktree folder {WorktreePath} could not be deleted.", canonicalWorktreePath);
                return (false, "FolderNotDeleted", $"The empty folder '{canonicalWorktreePath}' could not be deleted. {ex.Message}", WorktreeResidueResult.None);
            }
        }

        // Without --force git looks for changes with a git status of its own. It follows the person's configuration, and with
        // status.showUntrackedFiles=no it deletes a worktree full of new files (measured with git 2.55). It always looks at submodules.
        string[] args = force
            ? ["worktree", "remove", "--force", "--", canonicalWorktreePath]
            : ["-c", "status.showUntrackedFiles=normal", "worktree", "remove", "--", canonicalWorktreePath];

        var (exitCode, stdout, stderr) = await runner.RunAsync("git", args, mainRepositoryPath, null, ct);
        var gitError = exitCode != 0 ? CombineOutput(stdout, stderr) ?? "git worktree remove failed" : null;

        // Exit 0 means git unregistered the worktree and deleted its folder: the inventory is not read again (one git
        // process per repository of a Feature, on machines where a process costs over a second). After a failure it
        // is read, because git can fail after it has already unregistered the worktree.
        if (gitError != null)
        {
            var (verifyOk, after, _, _) = await ListWorktreesAsync(mainRepositoryPath, ct);
            if (!verifyOk)
                return (false, "GitFailed", gitError, WorktreeResidueResult.None);

            if (GitWorktreeOccupancy.FindByPath(after, canonicalWorktreePath) != null)
            {
                // Still registered: git genuinely refused. Why is established from the worktree itself, not from
                // the wording of git's message: a worktree that has changes was refused for them.
                var refusedForChanges = !force && await HasUncommittedChangesAsync(mainRepositoryPath, canonicalWorktreePath, ct);
                logger.LogError(
                    "Git worktree remove failed for {RepoPath}. Path={WorktreePath}, Force={Force}, ExitCode={ExitCode}, UncommittedChanges={UncommittedChanges}",
                    mainRepositoryPath, canonicalWorktreePath, force, exitCode, refusedForChanges);
                return (
                    false,
                    refusedForChanges ? WorktreeRemovalErrorCodes.UncommittedChanges : "GitFailed",
                    gitError, WorktreeResidueResult.None);
            }

            // Git unregistered the worktree all the same. On Windows, deleting the directory itself can fail
            // (for example a file still open elsewhere) even though git already removed its own bookkeeping;
            // residue cleanup below retries the folder and reports the truth instead of a bare git error.
            logger.LogWarning(
                "Git worktree remove exited {ExitCode} for {WorktreePath} but the worktree is unregistered; checking for leftover files. {Error}",
                exitCode, canonicalWorktreePath, gitError);
        }
        else
        {
            logger.LogInformation("Git worktree removed for {RepoPath}. Path={WorktreePath}, Force={Force}", mainRepositoryPath, canonicalWorktreePath, force);
        }

        // This method unregistered the worktree, so what is left is residue. The record of that comes first: a cleanup that is
        // cut off, or that an open file stops, can then be finished later. Without a record the folder would be kept.
        var residue = await RemoveWorktreeResidueAsync(
            mainRepositoryPath, canonicalWorktreePath, featureRootPath, featureStorageRoot, isRegisteredWorktree: false, ct);
        return (true, null, null, residue with { Registration = registration });
    }

    /// <summary>
    /// Why the folder of a worktree that git no longer knows is kept, or null when it may be cleaned up. The registration is
    /// gone after GrayMoon's own removal, and just as well after somebody deleted the main repository and cloned it again;
    /// only a pending-delete marker tells the two apart. Nothing can say which files are work, because without the
    /// registration there is no index and no commit to compare with.
    /// </summary>
    private static (string Code, string Message)? CheckDisconnectedFolder(string worktreePath)
    {
        if (!Directory.Exists(worktreePath) || ScanResidueFiles(worktreePath).Count == 0)
            return null;

        var dotGit = Path.Combine(worktreePath, ".git");
        var isRepository = Directory.Exists(dotGit)
            || (File.Exists(dotGit) && FeatureFolderCleaner.IsLiveWorktreePointer(worktreePath, dotGit));
        if ((isRepository ? "." : FindNestedRepository(worktreePath)) is { } nested)
            return NestedRepositoryRefusal(nested);

        return PendingDeleteMarker.Covers(worktreePath)
            ? null
            : (WorktreeRemovalErrorCodes.DisconnectedFolder, WorktreeRemovalErrorCodes.DisconnectedFolderMessage);
    }

    /// <summary>
    /// Why a repository folder inside a worktree that is about to be deleted is kept, or null when it may go with it: it is gone,
    /// it has no files, or GrayMoon recorded its removal. A link or a folder that cannot be read is not known to be empty.
    /// </summary>
    private static (string Code, string Message)? CheckRepositoryFolderMayGo(string folder, string name)
    {
        if (!Path.Exists(folder))
            return null;

        var isLink = File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint);
        if (!isLink && CheckDisconnectedFolder(folder) is { Code: WorktreeRemovalErrorCodes.NestedRepository })
            return NestedRepositoryRefusal(FindNestedRepository(folder) is { } inner ? Path.Combine(name, inner) : name);

        return !isLink && Directory.Exists(folder) && (HoldsNothing(folder) || PendingDeleteMarker.Covers(folder))
            ? null
            : (WorktreeRemovalErrorCodes.DisconnectedFolder, $"{name}: {WorktreeRemovalErrorCodes.DisconnectedFolderMessage}");
    }

    private static (List<string> Folders, string? Error) NormalizeFoldersInside(IReadOnlyCollection<string>? paths, string parent)
    {
        var folders = new List<string>();
        foreach (var path in paths ?? [])
        {
            if (!TryNormalizeFolderInside(path, parent, out var folder))
                return ([], $"'{SafeText.Escape(path ?? "")}' is not a folder inside '{parent}'");
            folders.Add(folder);
        }

        return (folders, null);
    }

    private static bool TryNormalizeFolderInside(string? path, string parent, out string folder)
    {
        folder = "";
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path))
            return false;

        folder = RepositoryPathKey.Normalize(path);
        return IsStrictlyUnderResiduePath(folder, RepositoryPathKey.Normalize(parent), RepositoryPathKey.DeletionComparison);
    }

    private static (string Code, string Message) NestedRepositoryRefusal(string nested) => (
        WorktreeRemovalErrorCodes.NestedRepository,
        nested == "."
            ? "The folder is a Git repository of its own. Move it out."
            : $"The folder contains another Git repository at {SafeText.Quote(nested)}. Move it out.");

    private static bool IsPrimaryWorktree(IReadOnlyList<GitWorktreeInfo> worktrees, string worktreePath)
        => worktrees.FirstOrDefault(w => !w.IsBare && !string.IsNullOrWhiteSpace(w.WorktreePath)) is { } primary
           && GitWorktreeOccupancy.PathsEqual(primary.WorktreePath, worktreePath);

    /// <summary>
    /// The reason somebody gave when locking the worktree, as git stored it: the inventory prints a reason with quotes,
    /// line breaks or non-ASCII letters escaped. Only a worktree whose git directory cannot be found (a damaged
    /// <c>.git</c> file) has nothing better than the printed form.
    /// </summary>
    private async Task<string?> ReadLockReasonAsync(
        string mainRepositoryPath, GitWorktreeInfo registration, string worktreePath, CancellationToken ct)
    {
        // Without a .git of its own the folder has no git directory to look into.
        var gitDir = Path.Exists(Path.Combine(worktreePath, ".git"))
            ? await GitDirectoryLocator.ResolveGitDirAsync(runner, worktreePath, ct, runFrom: mainRepositoryPath)
            : null;
        var lockFile = gitDir is null ? null : Path.Combine(gitDir, "locked");
        return lockFile is not null && File.Exists(lockFile)
            ? (await File.ReadAllTextAsync(lockFile, ct)).TrimEnd('\r', '\n')
            : registration.LockReason;
    }

    /// <summary>Locks a worktree again that this removal unlocked. Also runs after a cancellation. Null on success, else what git said.</summary>
    private async Task<string?> LockAgainAsync(string mainRepositoryPath, string worktreePath, string? reason)
    {
        string[] arguments = string.IsNullOrEmpty(reason)
            ? ["worktree", "lock", worktreePath]
            : ["worktree", "lock", "--reason", reason, worktreePath];
        var (exitCode, stdout, stderr) = await runner.RunAsync("git", arguments, mainRepositoryPath, null, CancellationToken.None);
        if (exitCode == 0)
            return null;

        var error = CombineOutput(stdout, stderr) ?? "git worktree lock failed";
        logger.LogWarning("Worktree {WorktreePath} could not be locked again: {Error}", worktreePath, error);
        return error;
    }

    /// <summary>
    /// Whether the uncommitted changes of the worktree are still the reviewed ones. Null when they are, or when the
    /// folder is gone or empty and there is nothing to discard; else why the removal is refused. A state that cannot be read
    /// is a refusal: it is not known to be what was reviewed. So is a request that does not name both parts of what was
    /// reviewed, the commit (compared by the caller) and the changes.
    /// </summary>
    private async Task<string?> CheckReviewedChangesAsync(
        string mainRepositoryPath, string worktreePath, string? expectedHeadSha, string? expectedFingerprint,
        IReadOnlyCollection<string> repositoryFolders, CancellationToken ct)
    {
        const string changed =
            "Its uncommitted changes are not the ones that were reviewed, so nothing was discarded. Review the details.";

        if (HoldsNothing(worktreePath))
            return null;
        if (string.IsNullOrWhiteSpace(expectedHeadSha) || string.IsNullOrWhiteSpace(expectedFingerprint))
            return changed;

        var status = await ProbeWorktreeStatusAsync(worktreePath, ct, includeFingerprint: true, runFrom: mainRepositoryPath, repositoryFolders);
        if (status.Fingerprint is null)
            return $"Its uncommitted changes could not be compared with the ones that were reviewed, so nothing was discarded. {status.Error}";

        return string.Equals(status.Fingerprint, expectedFingerprint.Trim(), StringComparison.OrdinalIgnoreCase) ? null : changed;
    }

    /// <summary>
    /// The checks a removal needs on top of git's own, under the exclusive claim and right before the command. Null
    /// when the removal may go on.
    /// <list type="bullet">
    /// <item>A folder that is no working tree of its own is never asked about: git has no answer there.
    /// Empty or gone, it may go, unless its drive is missing or a folder nearby still uses the entry: what is staged there would be
    /// lost with it. With files, as a link, or with a <c>.git</c> file that leads nowhere, it is kept.</item>
    /// <item>A nested repository anywhere in the worktree stops the removal, with or without force: it may hold
    /// commits that exist nowhere else, and it was never part of what a "discard uncommitted changes" consent showed.</item>
    /// <item>Commits that only this worktree's detached HEAD holds stop it, with or without force: discarding
    /// uncommitted changes is not dropping commits. This comes first and needs no folder: the entry alone holds them.</item>
    /// <item>An unfinished merge, rebase, cherry-pick, revert or bisect stops a non-force removal. With force the caller saw it
    /// (the inspection reports it as a conflict) and authorized the discard.</item>
    /// </list>
    /// Ignored files are not a reason to stop: they are build output by the repository's own declaration and go
    /// with the worktree, as git itself decides.
    /// </summary>
    private async Task<(string Code, string Message)?> CheckRemovalGuardsAsync(
        string mainRepositoryPath,
        string worktreePath,
        GitWorktreeInfo registration,
        bool force,
        CancellationToken ct)
    {
        if (registration.IsDetached && !string.IsNullOrWhiteSpace(registration.HeadSha))
        {
            var preserved = await IsCommitHeldByARefAsync(mainRepositoryPath, registration.HeadSha!, ct);
            if (preserved != true)
            {
                return (
                    WorktreeRemovalErrorCodes.UnpreservedCommits,
                    preserved == false
                        ? $"The checked-out commit {Shorten(registration.HeadSha!)} is not on any branch or tag, so removing the folder would lose it. "
                          + $"Create a branch for it (git branch <name> {registration.HeadSha})."
                        : "Could not check whether the checked-out commit is on a branch or tag, so the folder was kept.");
            }
        }

        var (state, stateError) = await ReadCreateStateAsync(mainRepositoryPath, worktreePath, ct);
        if (state == CreateState.NoFolder)
        {
            if (DescribeMissingDrive(worktreePath) is { } missingDrive)
            {
                // Not "git worktree prune": that drops the entry of every missing folder, also of one that was moved, with what is
                // staged there. This needs no --force while the folder is missing, but it stops at a lock (measured with git 2.55).
                var unlock = registration.IsLocked ? $"'git worktree unlock \"{worktreePath}\"' and then " : "";
                return (WorktreeRemovalErrorCodes.DriveNotConnected,
                    $"{missingDrive} If it is gone for good, run {unlock}'git worktree remove \"{worktreePath}\"' in '{mainRepositoryPath}'.");
            }

            return FindMovedWorktree(worktreePath) is { } movedTo
                // At the old place this removal deletes it, ignored files included; somebody may have copied it to keep it. Inside the
                // Feature folder it is not safe either: without its .git file it is a part of the Workspace repository's worktree.
                ? (WorktreeRemovalErrorCodes.WorktreeMoved,
                    $"{DescribeMoved(worktreePath, movedTo)} Move it back if it may be deleted with the Feature. "
                    + "To keep it, first commit or copy what is staged there, then delete its '.git' file "
                    + "and move it out of the Feature folder if it is in there.")
                : null;
        }

        if (state == CreateState.Unreadable)
        {
            logger.LogWarning("Git cannot read the worktree at {WorktreePath}: {Error}", worktreePath, stateError);
            return (WorktreeRemovalErrorCodes.WorktreeUnreadable, DescribeUnreadable(mainRepositoryPath, worktreePath));
        }

        if (state == CreateState.Disconnected && IsLink(worktreePath))
        {
            return (WorktreeRemovalErrorCodes.DisconnectedFolder,
                $"{DescribeLink(worktreePath)} Remove the link, not what it points to.");
        }

        var nested = state == CreateState.Disconnected && Directory.Exists(Path.Combine(worktreePath, ".git")) ? "." : FindNestedRepository(worktreePath);
        if (nested is not null)
            return NestedRepositoryRefusal(nested);
        if (state == CreateState.Disconnected)
            return (WorktreeRemovalErrorCodes.DisconnectedFolder, WorktreeRemovalErrorCodes.DisconnectedFolderMessage);

        if (!force && await ProbeOperationInProgressAsync(worktreePath, ct, runFrom: mainRepositoryPath) == true)
        {
            return (
                WorktreeRemovalErrorCodes.OperationInProgress,
                "A merge, rebase, cherry-pick, revert or bisect is not finished in this folder. Finish or abort it."
                // Left behind when the last conflict was committed by hand; for a revert as well (measured with git 2.55).
                + (GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath) is { } gitDir && Directory.Exists(Path.Combine(gitDir, "sequencer"))
                    ? " If it is only left over, run 'git cherry-pick --quit' in this folder: that ends a cherry-pick or revert and changes no file."
                    : ""));
        }

        return null;
    }

    /// <summary>
    /// True when a branch, a remote-tracking branch or a tag contains <paramref name="commit"/>; false when none
    /// does; null when git could not answer. Another worktree's detached HEAD does not count: it is not a ref.
    /// </summary>
    private async Task<bool?> IsCommitHeldByARefAsync(string mainRepositoryPath, string commit, CancellationToken ct)
    {
        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git",
            ["for-each-ref", "--count=1", "--format=%(refname)", "--contains", commit.Trim(), "refs/heads", "refs/remotes", "refs/tags"],
            mainRepositoryPath,
            null,
            ct,
            GitLockIntent.Read);
        if (exitCode != 0)
        {
            logger.LogWarning(
                "Git for-each-ref --contains failed for {RepoPath}. ExitCode={ExitCode}, Output={Output}",
                mainRepositoryPath, exitCode, CombineOutput(stdout, stderr));
            return null;
        }

        return !string.IsNullOrWhiteSpace(stdout);
    }

    /// <summary>
    /// The first folder below <paramref name="worktreePath"/> that is a Git repository or worktree of its own (it has
    /// a <c>.git</c> folder or file), as a path relative to the worktree; null when there is none. The worktree's own
    /// top-level <c>.git</c> file is not one. Never enters a junction or symbolic link, and does not look inside a
    /// nested repository it found. Folders that cannot be read are skipped: git's removal fails on them anyway.
    /// </summary>
    internal static string? FindNestedRepository(string worktreePath)
    {
        var pending = new Stack<string>();
        pending.Push(worktreePath);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            IEnumerable<DirectoryInfo> children;
            try
            {
                children = new DirectoryInfo(folder).EnumerateDirectories();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                // Git's own data is never walked. A folder is only entered after it was found to have no ".git", and
                // the worktree's own top-level ".git" is a file (the primary checkout was refused before this).
                if (string.Equals(child.Name, ".git", StringComparison.OrdinalIgnoreCase))
                    continue;

                var dotGit = Path.Combine(child.FullName, ".git");
                // What is left of a worktree GrayMoon removed can still have its .git file; git knows nothing of it any more.
                var isRecordedLeftover = File.Exists(dotGit)
                    && !FeatureFolderCleaner.IsLiveWorktreePointer(child.FullName, dotGit) && PendingDeleteMarker.Covers(child.FullName);
                if (Path.Exists(dotGit) && !isRecordedLeftover)
                    return Path.GetRelativePath(worktreePath, child.FullName);

                pending.Push(child.FullName);
            }
        }

        return null;
    }

    /// <summary>True when the worktree has staged, unstaged, untracked or conflicted entries. A status that cannot be read is not evidence of changes.</summary>
    private async Task<bool> HasUncommittedChangesAsync(string mainRepositoryPath, string worktreePath, CancellationToken ct)
    {
        if (!Path.Exists(Path.Combine(worktreePath, ".git")))
            return false;

        var status = await ProbeWorktreeStatusAsync(worktreePath, ct, runFrom: mainRepositoryPath);
        return status.Success && status.Staged + status.Unstaged + status.Untracked + status.Conflicts > 0;
    }

    private static string Shorten(string sha) => sha.Length > 10 ? sha[..10] : sha;

    /// <summary>
    /// After Git's own worktree removal, deletes any leftover files in <paramref name="worktreePath"/> with a
    /// custom walk (retries, reparse-point-safe) when every safety guard in
    /// <see cref="ValidateResidueRemovalGuards"/> passes, and reports anything left when it does not or when
    /// deletion could not finish (for example a file still open elsewhere). When <paramref name="featureRootPath"/>
    /// becomes empty afterward, it is removed too. Without <paramref name="featureRootPath"/> or
    /// <paramref name="featureStorageRoot"/>, nothing is deleted and only today's folder state is reported.
    /// </summary>
    private async Task<WorktreeResidueResult> RemoveWorktreeResidueAsync(
        string mainRepositoryPath,
        string worktreePath,
        string? featureRootPath,
        string? featureStorageRoot,
        bool isRegisteredWorktree,
        CancellationToken ct)
    {
        var guardFailure = ValidateResidueRemovalGuards(worktreePath, mainRepositoryPath, featureRootPath, featureStorageRoot, isRegisteredWorktree);

        if (!Directory.Exists(worktreePath))
        {
            if (guardFailure == null)
                TryRemoveEmptyFeatureRoot(featureRootPath);
            return WorktreeResidueResult.None;
        }

        if (guardFailure != null)
        {
            logger.LogWarning("Worktree residue cleanup skipped for {WorktreePath}: {Guard}", worktreePath, guardFailure);
            // The worktree of the Workspace repository is the Feature folder itself, which only the folder cleanup deletes. That
            // cleanup needs the record too. Outside the Feature storage nothing is ever deleted later, so nothing is recorded.
            if (FeatureFolderCleaner.ValidatePaths(featureStorageRoot, worktreePath) == null)
                WriteResidueRecord(worktreePath);
            var (skippedCount, skippedSample) = ScanResidueFiles(worktreePath);
            return new WorktreeResidueResult(true, skippedCount, skippedSample, guardFailure);
        }

        // Written before the first file is deleted; the cleanup deletes it last, when nothing else is left.
        WriteResidueRecord(worktreePath);
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(ResidueCleanupBudget);
            try
            {
                await DeleteFolderRecursivelyWithRetryAsync(worktreePath, budget.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Worktree residue cleanup for {WorktreePath} stopped after {Seconds}s; reporting what is left.", worktreePath, ResidueCleanupBudget.TotalSeconds);
            }
        }

        if (Directory.Exists(worktreePath))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(worktreePath).Any())
                    Directory.Delete(worktreePath, false);
            }
            catch
            {
                // Best effort; the residue scan below reports the true state either way.
            }
        }

        if (Directory.Exists(worktreePath))
        {
            var (remainingCount, remainingSample) = ScanResidueFiles(worktreePath);
            var message = remainingCount > 0
                ? "Some files could not be deleted. They may still be open in another program."
                : "The worktree folder could not be removed.";
            logger.LogWarning("Worktree residue remains at {WorktreePath}: {Count} file(s). {Message}", worktreePath, remainingCount, message);
            return new WorktreeResidueResult(true, remainingCount, remainingSample, message);
        }

        TryRemoveEmptyFeatureRoot(featureRootPath);
        return WorktreeResidueResult.None;
    }

    /// <summary>
    /// Records in the folder that GrayMoon removed its worktree and only its cleanup is not finished, so a later removal
    /// or the sweep may finish it. A folder without files needs no record.
    /// </summary>
    private void WriteResidueRecord(string worktreePath)
    {
        var record = PendingDeleteMarker.TryRead(worktreePath) is { } earlier && earlier.Names(worktreePath)
            ? earlier
            : new PendingDeleteMarker(Path.TrimEndingDirectorySeparator(worktreePath), null, null, DateTime.UtcNow);
        try
        {
            if (Directory.Exists(worktreePath) && ScanResidueFiles(worktreePath).Count > 0)
                File.WriteAllText(Path.Combine(worktreePath, PendingDeleteMarker.FileName), record.Render());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                ex, "Could not record that {WorktreePath} is only waiting to be deleted. If its cleanup does not finish, the folder is kept.", worktreePath);
        }
    }

    /// <summary>
    /// Deletes <paramref name="featureRootPath"/> only when it exists and is empty. A reparse point at
    /// this level is never treated as empty content and is left alone (should not occur for a Feature root).
    /// </summary>
    private void TryRemoveEmptyFeatureRoot(string? featureRootPath)
    {
        if (string.IsNullOrWhiteSpace(featureRootPath) || !Directory.Exists(featureRootPath))
            return;

        try
        {
            if (!Directory.EnumerateFileSystemEntries(featureRootPath).Any())
            {
                Directory.Delete(featureRootPath, false);
                logger.LogInformation("Removed empty Feature root folder {FeatureRootPath}.", featureRootPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not remove Feature root folder {FeatureRootPath}.", featureRootPath);
        }
    }

    /// <summary>
    /// Checks every safety guard before any residue deletion is allowed. Returns null when all guards pass,
    /// or a short description of the first guard that failed. Pure (no deletion); callers must still check
    /// disk state separately. Depth is checked before the Feature-root relationship so a path that is both
    /// too shallow and outside the root is reported as too shallow, matching the dedicated test for that guard.
    /// </summary>
    internal static string? ValidateResidueRemovalGuards(
        string worktreePath,
        string mainRepositoryPath,
        string? featureRootPath,
        string? featureStorageRoot,
        bool isRegisteredWorktree)
    {
        if (string.IsNullOrWhiteSpace(featureStorageRoot) || string.IsNullOrWhiteSpace(featureRootPath))
            return "No Feature storage root was provided; residue was only reported, not removed.";

        string normalizedWorktreePath;
        string normalizedMainRepositoryPath;
        string normalizedFeatureRootPath;
        string normalizedFeatureStorageRoot;
        try
        {
            normalizedWorktreePath = NormalizeResiduePath(worktreePath);
            normalizedMainRepositoryPath = NormalizeResiduePath(mainRepositoryPath);
            normalizedFeatureRootPath = NormalizeResiduePath(featureRootPath);
            normalizedFeatureStorageRoot = NormalizeResiduePath(featureStorageRoot);
        }
        catch (Exception ex)
        {
            return $"Could not resolve the Feature storage paths: {ex.Message}";
        }

        // Guard: at least 2 levels below featureStorageRoot (features\<FeatureName>\<Repo>).
        var relativeToStorageRoot = Path.GetRelativePath(normalizedFeatureStorageRoot, normalizedWorktreePath);
        var escapesStorageRoot = relativeToStorageRoot.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relativeToStorageRoot);
        if (!escapesStorageRoot)
        {
            var depthSegments = relativeToStorageRoot.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (depthSegments.Length < 2)
                return "Worktree path is too shallow under the Feature storage root.";
        }

        // Guard: worktreePath is strictly under featureStorageRoot\<FeatureName>\, and featureRootPath
        // equals featureStorageRoot\<FeatureName>. Worktrees under the legacy drive-root path fail here.
        var featureRootParent = Path.GetDirectoryName(normalizedFeatureRootPath);
        if (!string.Equals(featureRootParent, normalizedFeatureStorageRoot, RepositoryPathKey.DeletionComparison)
            || !IsStrictlyUnderResiduePath(normalizedWorktreePath, normalizedFeatureRootPath, RepositoryPathKey.DeletionComparison))
        {
            return "Worktree path is not under this Feature's storage root.";
        }

        // Guard: never the primary repository checkout, and never a path that contains it.
        if (string.Equals(normalizedWorktreePath, normalizedMainRepositoryPath, StringComparison.OrdinalIgnoreCase)
            || IsStrictlyUnderResiduePath(normalizedMainRepositoryPath, normalizedWorktreePath, StringComparison.OrdinalIgnoreCase))
        {
            return "Worktree path is or contains the primary repository checkout.";
        }

        // Guard: must not currently be a registered worktree.
        if (isRegisteredWorktree)
            return "Path is still a registered Git worktree.";

        // Guard: a real repository has a .git directory at its top level; a linked worktree does not.
        if (Directory.Exists(Path.Combine(normalizedWorktreePath, ".git")))
            return "Path contains a .git directory and looks like a real repository, not a linked worktree.";

        return null;
    }

    private static string NormalizeResiduePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsStrictlyUnderResiduePath(string path, string potentialAncestor, StringComparison comparison)
    {
        var prefix = potentialAncestor + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, comparison);
    }

    /// <summary>Counts files under <paramref name="folderPath"/> (never entering a reparse point) and samples up to 5 relative paths. GrayMoon's own pending-delete marker is not one of them. No deletion.</summary>
    internal static (int Count, List<string> Sample) ScanResidueFiles(string folderPath)
    {
        var count = 0;
        var sample = new List<string>();
        VisitResidueEntries(folderPath, entry =>
        {
            if (entry.Name == PendingDeleteMarker.FileName)
                return;
            count++;
            if (sample.Count < 5)
                sample.Add(Path.GetRelativePath(folderPath, entry.FullName));
        });
        return (count, sample);
    }

    private static void VisitResidueEntries(string folderPath, Action<FileSystemInfo> onFileOrLink, bool throwWhenUnreadable = false)
    {
        var folder = new DirectoryInfo(folderPath);
        IEnumerable<FileSystemInfo> entries;
        if (throwWhenUnreadable)
        {
            entries = folder.EnumerateFileSystemInfos();
        }
        else
        {
            try
            {
                entries = folder.EnumerateFileSystemInfos();
            }
            catch
            {
                return;
            }
        }

        foreach (var entry in entries)
        {
            var isReparsePoint = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (entry is DirectoryInfo && !isReparsePoint)
            {
                VisitResidueEntries(entry.FullName, onFileOrLink, throwWhenUnreadable);
                continue;
            }

            // A file, or a reparse point (junction/symlink): never enter the link, only count/report it.
            onFileOrLink(entry);
        }
    }

    /// <summary>
    /// Deletes everything under <paramref name="folderPath"/> with a custom walk (never
    /// <c>Directory.Delete(path, true)</c>): clears read-only attributes and deletes reparse points
    /// (junctions/symlinks) as the link itself without entering them. Every entry is tried once before anything waits, so
    /// a file that is still open in another program never keeps the others from being deleted. What failed with an
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> is then tried again, all of it together,
    /// up to 5 times (after 200, 400, 800, 1600, 3200 ms).
    /// Leaves whatever it could not delete in place; the caller reports that as residue. The pending-delete marker of a
    /// folder goes last and only when nothing else is left in it: it is what allows a later pass to delete the rest.
    /// <paramref name="retry"/> false tries each entry once, for a caller that will run again later anyway.
    /// </summary>
    internal static async Task DeleteFolderRecursivelyWithRetryAsync(string folderPath, CancellationToken ct, bool retry = true)
    {
        var maxAttempt = retry ? ResidueDeleteRetryDelaysMs.Length : 0;
        for (var attempt = 0; !DeleteFolderContent(folderPath, ct) && attempt < maxAttempt; attempt++)
            await Task.Delay(ResidueDeleteRetryDelaysMs[attempt], ct);
    }

    /// <summary>One pass over the content of a folder, without waiting. False when another pass may delete more.</summary>
    private static bool DeleteFolderContent(string folderPath, CancellationToken ct)
    {
        List<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(folderPath).EnumerateFileSystemInfos().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not readable: the caller can still delete the folder itself when it is empty, and reports it when it stays.
            return true;
        }

        var done = true;
        var record = entries.Find(e => e is FileInfo && e.Name == PendingDeleteMarker.FileName);
        foreach (var entry in entries)
        {
            if (ReferenceEquals(entry, record))
                continue;

            ct.ThrowIfCancellationRequested();
            var isReparsePoint = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            // A folder that still has content cannot be deleted, so it is not tried.
            if (entry is DirectoryInfo && !isReparsePoint && !DeleteFolderContent(entry.FullName, ct))
                done = false;
            else
                done &= DeleteResidueEntry(entry);
        }

        if (record != null && IsOnlyEntry(folderPath, record.Name))
            done &= DeleteResidueEntry(record);
        return done;
    }

    private static bool IsOnlyEntry(string folderPath, string name)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folderPath).All(e => Path.GetFileName(e) == name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>False when the entry could not be deleted now and a later try may succeed.</summary>
    private static bool DeleteResidueEntry(FileSystemInfo entry)
    {
        try
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                entry.Attributes &= ~FileAttributes.ReadOnly;

            // A folder without recursion: the entry itself only (reparse point: the link; otherwise an already emptied folder).
            entry.Delete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // ArgumentException: attributes the file system does not accept.
            return false;
        }
    }

    public async Task<WorktreeInspectionResult> InspectWorktreeAsync(
        string mainRepositoryPath,
        string worktreePath,
        string? defaultBranch,
        string? featureBranch,
        CancellationToken ct,
        bool includeWorkingTreeFingerprint = false,
        IReadOnlyCollection<string>? repositoryFolderPaths = null)
    {
        if (string.IsNullOrWhiteSpace(mainRepositoryPath) || !Directory.Exists(mainRepositoryPath))
            return new WorktreeInspectionResult(false, false, false, null, null, null, null, null, null, null, null, null, null, null, null, "Repository not found.");
        if (string.IsNullOrWhiteSpace(worktreePath))
            return new WorktreeInspectionResult(false, false, false, null, null, null, null, null, null, null, null, null, null, null, null, "worktreePath is required.");

        string canonicalWorktreePath;
        try
        {
            canonicalWorktreePath = Path.GetFullPath(worktreePath);
        }
        catch (Exception ex)
        {
            return new WorktreeInspectionResult(false, false, false, null, null, null, null, null, null, null, null, null, null, null, null, ex.Message);
        }

        var (repositoryFolders, notInside) = NormalizeFoldersInside(repositoryFolderPaths, canonicalWorktreePath);
        if (notInside is not null)
            return new WorktreeInspectionResult(false, false, false, null, null, null, null, null, null, null, null, null, null, null, null, $"{notInside}, so nothing was read.");

        // The files of a create that still runs look like changes somebody made. It runs on when the App that asked for it has
        // ended (real run of 2026-12-26). Whoever asks for the changes decides about them, so that answer waits for exactly this
        // create. Without the fingerprint the question is only whether the worktree is finished, and "not yet" answers it.
        if (includeWorkingTreeFingerprint)
        {
            var ended = Task.WhenAll(_runningCreates.Where(c => GitWorktreeOccupancy.PathsEqual(c.Value, canonicalWorktreePath)).Select(c => c.Key.Task));
            if (!ended.IsCompleted)
            {
                logger.LogInformation("Reading the changes of {WorktreePath} waits for its create, which still writes the files.", canonicalWorktreePath);
                var waitStartedAt = Stopwatch.GetTimestamp();
                try
                {
                    await ended.WaitAsync(ct);
                }
                finally
                {
                    logger.LogInformation(
                        "Waiting for the create of {WorktreePath} is over. WaitedMs={WaitedMs} CreateEnded={CreateEnded}",
                        canonicalWorktreePath, (long)Stopwatch.GetElapsedTime(waitStartedAt).TotalMilliseconds, ended.IsCompleted);
                }
            }
        }

        var (listOk, worktrees, _, listError) = await ListWorktreesAsync(mainRepositoryPath, ct);
        if (!listOk)
            return new WorktreeInspectionResult(false, false, false, null, null, null, null, null, null, null, null, null, null, null, null, listError ?? "Failed to list worktrees.");

        var registered = GitWorktreeOccupancy.FindByPath(worktrees, canonicalWorktreePath);
        var isRegistered = registered != null;
        var isLocked = registered?.IsLocked ?? false;
        var lockReason = registered?.LockReason;

        if (!Directory.Exists(canonicalWorktreePath))
        {
            return new WorktreeInspectionResult(isRegistered, false, isLocked, lockReason, null, null, null, null, null, null, null, null, null, null, null, null,
                IsFinished: isRegistered ? false : null);
        }

        bool? isRemovalLeftover = null;
        if (!isRegistered)
        {
            // Git forgets a worktree before its folder is deleted and the record written. An answer from that moment would
            // call our own leftovers unknown content.
            using var lease = access.TryAcquireShared(canonicalWorktreePath, RepositoryAccessKind.ReadOnly);
            if (lease == null)
            {
                return new WorktreeInspectionResult(
                    false, true, false, null, null, null, null, null, null, null, null, null, null, null, null,
                    "The folder is being removed right now. Ask again when that has finished.");
            }

            isRemovalLeftover = CheckDisconnectedFolder(canonicalWorktreePath) is null;
        }

        // Git has no answer for a folder that is no working tree of its own, so it is not asked.
        CreateState? state = isRegistered ? (await ReadCreateStateAsync(mainRepositoryPath, canonicalWorktreePath, ct)).State : null;
        if (state is CreateState.NoFolder or CreateState.Disconnected || (!isRegistered && !Path.Exists(Path.Combine(canonicalWorktreePath, ".git"))))
        {
            return new WorktreeInspectionResult(
                isRegistered, true, isLocked, lockReason, null, null, null, null, null, null, null, null, null, null, null,
                HoldsNothing(canonicalWorktreePath)
                    ? "The folder is empty."
                    : "The folder has files but is not connected to its repository, so its state cannot be read.",
                IsRemovalLeftover: isRemovalLeftover,
                IsFinished: isRegistered ? false : null);
        }

        // One status process answers HEAD, the branch, its upstream with the ahead and behind counts, and the changes.
        // They were six processes; a process costs over a second on some machines, and Remove Feature inspects every
        // repository of the Feature (logs of 2026-11-25: 16 to 26 s per inspection).
        var status = await ProbeWorktreeStatusAsync(canonicalWorktreePath, ct, includeWorkingTreeFingerprint, repositoryFolders: repositoryFolders);
        var statusOk = status.Success;
        var statusError = status.Error;
        var (staged, unstaged, untracked, conflicts) = (status.Staged, status.Unstaged, status.Untracked, status.Conflicts);
        var headSha = status.HeadSha;
        var branch = status.Branch;
        bool? isDirty = statusOk ? staged + unstaged + untracked + conflicts > 0 : null;

        var (uncommitted, uncommittedError) = status.Entries is null ? (null, null) : await ReadUncommittedChangesAsync(canonicalWorktreePath, status.Entries, ct);
        statusError ??= uncommittedError;

        bool? hasUpstream = null;
        int? aheadOfUpstream = null;
        int? behindUpstream = null;
        if (!string.IsNullOrWhiteSpace(branch))
        {
            hasUpstream = status.HasUpstream;
            aheadOfUpstream = status.AheadOfUpstream;
            behindUpstream = status.BehindUpstream;
        }

        // A Feature worktree carries its own persisted "divergence base" (the branch it was actually
        // created from - its parent, which can itself be another unmerged, not-yet-pushed Feature
        // branch, not necessarily the repository's true default branch). "Ahead of default" must be
        // judged against that parent when one was recorded, or deleting a nested Feature branch
        // would be reported as losing every commit the parent branch is already ahead of main by,
        // even though those commits stay reachable from the parent branch and are never actually
        // lost. Falls back to the repository's true default branch when no divergence base was
        // recorded, or it no longer resolves to an existing ref.
        var aheadOfDefaultCompareRefs = await ResolveAheadOfDefaultCompareRefsAsync(canonicalWorktreePath, branch, defaultBranch, ct);

        var aheadOfDefault = await ProbeAheadOfDefaultForRefAsync(canonicalWorktreePath, aheadOfDefaultCompareRefs, "HEAD", ct);

        bool? featureBranchExists = null;
        string? featureBranchSha = null;
        int? featureBranchAheadOfDefault = null;
        bool? featureBranchHasUpstream = null;
        int? featureBranchAheadOfUpstream = null;
        if (!string.IsNullOrWhiteSpace(featureBranch) && string.Equals(featureBranch, branch, StringComparison.Ordinal))
        {
            // The worktree is on its Feature branch, the normal case: the branch is HEAD, so its answers are the ones
            // already read above and no further git process runs.
            featureBranchSha = headSha;
            featureBranchExists = headSha != null;
            if (featureBranchExists == true)
            {
                featureBranchAheadOfDefault = aheadOfDefault;
                featureBranchHasUpstream = hasUpstream == true;
                featureBranchAheadOfUpstream = aheadOfUpstream;
            }
        }
        else if (!string.IsNullOrWhiteSpace(featureBranch))
        {
            featureBranchSha = await GetRevisionShaAsync(canonicalWorktreePath, $"refs/heads/{featureBranch}", ct);
            featureBranchExists = featureBranchSha != null;
            if (featureBranchExists == true)
            {
                var featureCompareRefs = await ResolveAheadOfDefaultCompareRefsAsync(canonicalWorktreePath, featureBranch, defaultBranch, ct);
                featureBranchAheadOfDefault = await ProbeAheadOfDefaultForRefAsync(
                    canonicalWorktreePath, featureCompareRefs, $"refs/heads/{featureBranch}", ct);
                var (featureUpstreamKnown, featureAhead) = await ProbeFeatureBranchUpstreamCountAsync(
                    canonicalWorktreePath, featureBranch, ct);
                featureBranchHasUpstream = featureUpstreamKnown;
                featureBranchAheadOfUpstream = featureAhead;
            }
        }

        return new WorktreeInspectionResult(
            isRegistered,
            true,
            isLocked,
            lockReason,
            headSha,
            branch,
            isDirty,
            statusOk ? staged : null,
            statusOk ? unstaged : null,
            statusOk ? untracked : null,
            statusOk ? conflicts : null,
            hasUpstream,
            aheadOfUpstream,
            behindUpstream,
            aheadOfDefault,
            statusError,
            featureBranchExists,
            featureBranchSha,
            featureBranchAheadOfDefault,
            featureBranchHasUpstream,
            featureBranchAheadOfUpstream,
            headSha != null && hasUpstream != true ? await ProbeHeadOnRemoteAsync(canonicalWorktreePath, ct) : null,
            await ProbeOperationInProgressAsync(canonicalWorktreePath, ct),
            status.Fingerprint,
            isRemovalLeftover,
            state switch
            {
                CreateState.Finished => true,
                null or CreateState.Unreadable => null,
                _ => false,
            },
            uncommitted);
    }

    /// <summary>
    /// The changes to show for a review. The entries are the ones of the fingerprint; the index is only asked which folders have
    /// tracked files, to tell a new folder from new files in an old one, and only when a new file lies in a folder.
    /// </summary>
    private async Task<(UncommittedChanges? Changes, string? Error)> ReadUncommittedChangesAsync(
        string worktreePath, IReadOnlyList<WorkingTreeFingerprint.Entry> entries, CancellationToken ct)
    {
        if (!UncommittedChangeReader.NeedsTrackedFolders(entries))
            return (UncommittedChangeReader.Read(entries, new HashSet<string>()), null);

        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git", ["--no-optional-locks", "ls-files", "-z"], worktreePath, null, ct, GitLockIntent.Read);
        return exitCode == 0
            ? (UncommittedChangeReader.Read(entries, UncommittedChangeReader.TrackedFolders(stdout)), null)
            : (null, $"The uncommitted changes could not be listed. {CombineOutput(stdout, stderr)}".TrimEnd());
    }

    /// <summary>
    /// True while a merge, rebase, cherry-pick, revert or bisect is unfinished in the worktree, read from the marker files of its git
    /// directory; null when that directory could not be found. Between two commits of a cherry-pick or revert of several, only
    /// the <c>sequencer</c> folder is there.
    /// </summary>
    private async Task<bool?> ProbeOperationInProgressAsync(string worktreePath, CancellationToken ct, string? runFrom = null)
    {
        var gitDir = await GitDirectoryLocator.ResolveGitDirAsync(runner, worktreePath, ct, runFrom);
        if (gitDir is null)
            return null;

        return File.Exists(Path.Combine(gitDir, "MERGE_HEAD"))
            || File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD"))
            || File.Exists(Path.Combine(gitDir, "REVERT_HEAD"))
            || File.Exists(Path.Combine(gitDir, "BISECT_LOG"))
            || Directory.Exists(Path.Combine(gitDir, "sequencer"))
            || Directory.Exists(Path.Combine(gitDir, "rebase-merge"))
            || Directory.Exists(Path.Combine(gitDir, "rebase-apply"));
    }

    /// <summary>
    /// True when HEAD is contained in at least one remote-tracking branch; null when git could not say. Nothing is
    /// fetched, so the answer is about the local remote-tracking refs.
    /// </summary>
    private async Task<bool?> ProbeHeadOnRemoteAsync(string repoPath, CancellationToken ct)
    {
        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git",
            ["branch", "-r", "--contains", "HEAD", "--format=%(refname)"],
            repoPath,
            null,
            ct,
            GitLockIntent.Read,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        if (exitCode != 0)
        {
            logger.LogWarning("Git branch -r --contains (InspectWorktree head on remote) failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return null;
        }

        return (stdout ?? "")
            .Split('\n')
            .Any(line => line.Trim().StartsWith("refs/remotes/", StringComparison.Ordinal));
    }

    /// <summary>
    /// The refs to count "ahead of default" of <paramref name="branch"/> (null on a detached HEAD) against: those of the worktree's own parent branch
    /// (<see cref="IGitRepositoryReader.GetParentBranchRefsAsync"/>, the rule the commit counts use too), or
    /// <see cref="OriginDefaultRef.ToOriginBranchRef"/> of <paramref name="defaultBranch"/> when there are none.
    /// Empty when that does not exist here either, null when git could not say which refs exist.
    /// </summary>
    private async Task<IReadOnlyList<string>?> ResolveAheadOfDefaultCompareRefsAsync(string repoPath, string? branch, string? defaultBranch, CancellationToken ct)
    {
        var parentRefs = await reader.GetParentBranchRefsAsync(repoPath, branch, ct);
        if (parentRefs is not { Count: 0 })
            return parentRefs;

        return OriginDefaultRef.ToOriginBranchRef(defaultBranch) is { } defaultRef && await reader.RefExistsAsync(repoPath, defaultRef, ct)
            ? [defaultRef]
            : [];
    }

    /// <summary>
    /// The commits of <paramref name="tip"/> (HEAD, or a Feature branch that is not checked out) that are on none of
    /// <paramref name="compareRefs"/>. Null when there is nothing to compare with or git fails.
    /// </summary>
    private async Task<int?> ProbeAheadOfDefaultForRefAsync(string repoPath, IReadOnlyList<string>? compareRefs, string tip, CancellationToken ct)
    {
        if (compareRefs is null or { Count: 0 })
            return null;

        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git",
            ParentBranchRefs.CountArguments(tip, compareRefs),
            repoPath,
            null,
            ct,
            GitLockIntent.Read,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        if (exitCode != 0)
        {
            logger.LogWarning("Git rev-list (InspectWorktree Feature branch ahead of default) failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return null;
        }

        return int.TryParse((stdout ?? "").Trim(), out var count) ? count : (int?)null;
    }

    /// <summary>
    /// Like <see cref="ProbeUpstreamCountsAsync"/> but for an arbitrary local branch instead of
    /// always HEAD, so a Feature branch's upstream state can be judged without checking it out
    /// (09 SB-2, plan unit I1). Behind-count is not needed by any caller, so it is not computed.
    /// </summary>
    private async Task<(bool HasUpstream, int? Ahead)> ProbeFeatureBranchUpstreamCountAsync(string repoPath, string branchName, CancellationToken ct)
    {
        var upstreamRef = await reader.GetUpstreamRefAsync(repoPath, branchName, ct);
        if (string.IsNullOrWhiteSpace(upstreamRef) || !await reader.RefExistsAsync(repoPath, upstreamRef, ct))
            return (false, null);

        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git",
            ["rev-list", "--left-right", "--count", "--end-of-options", $"{upstreamRef}...refs/heads/{branchName}"],
            repoPath,
            null,
            ct,
            GitLockIntent.Read,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        if (exitCode != 0)
        {
            logger.LogWarning("Git rev-list --left-right (InspectWorktree Feature branch upstream count) failed for {RepoPath}. ExitCode={ExitCode}, Stdout={Stdout}, Stderr={Stderr}", repoPath, exitCode, stdout, stderr);
            return (true, null);
        }

        var parts = (stdout ?? "").Trim().Split('\t', StringSplitOptions.RemoveEmptyEntries);
        var ahead = parts.Length >= 2 && int.TryParse(parts[1], out var a) ? a : (int?)null;
        return (true, ahead);
    }

    /// <summary>
    /// SHA of a revision if it exists, or null. Uses <c>rev-parse --verify --quiet</c> so a missing
    /// ref is a silent non-zero exit instead of a visible Git error (same reasoning as <see cref="IGitRepositoryReader.RefExistsAsync"/>).
    /// </summary>
    private async Task<string?> GetRevisionShaAsync(string repoPath, string revision, CancellationToken ct)
    {
        var (exitCode, stdout, _) = await runner.RunAsync(
            "git",
            ["rev-parse", "--verify", "--quiet", "--end-of-options", revision],
            repoPath,
            null,
            ct,
            GitLockIntent.Read,
            streamStderrAsStdout: true,
            mirrorFailureOutputAsStderr: false);
        if (exitCode != 0)
            return null;

        var sha = (stdout ?? "").Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    /// <summary>
    /// What one <c>git status --porcelain=v2 --branch</c> says about a worktree. The upstream is the branch's
    /// configured one and nothing else: no upstream, or one whose ref is gone, is <see cref="HasUpstream"/> false with
    /// null counts, never a count against the default branch or a Feature divergence base.
    /// </summary>
    private sealed record WorktreeStatusProbe(
        bool Success,
        string? HeadSha,
        string? Branch,
        int Staged,
        int Unstaged,
        int Untracked,
        int Conflicts,
        bool HasUpstream,
        int? AheadOfUpstream,
        int? BehindUpstream,
        string? Error,
        string? Fingerprint = null,
        IReadOnlyList<WorkingTreeFingerprint.Entry>? Entries = null);

    /// <summary>
    /// What it lists is said here and not left to the person's configuration: with <c>status.showUntrackedFiles=no</c> new files are
    /// missing from the answer, with <c>diff.ignoreSubmodules</c> or <c>submodule.x.ignore</c> what is in the place of a submodule.
    /// Somebody would discard, or delete as clean, what was never shown.
    /// </summary>
    private static readonly string[] StatusArguments =
        ["--no-optional-locks", "status", "--porcelain=v2", "-z", "--branch", "--ignore-submodules=none", "--untracked-files=normal"];

    /// <summary>Names every file of an untracked folder; without that a file added to such a folder changes nothing in the output.</summary>
    private static readonly string[] FingerprintStatusArguments = [.. StatusArguments[..^1], "--untracked-files=all"];

    /// <summary>
    /// With <paramref name="includeFingerprint"/> the same process also answers the fingerprint; when that cannot be
    /// computed the counts are still right, <c>Fingerprint</c> is null and <c>Error</c> says why.
    /// A removal passes <paramref name="runFrom"/>, the main repository: it holds the worktree folder exclusively, and no
    /// process may start in it. A repository at exactly one of <paramref name="repositoryFolders"/> is not counted. Only when
    /// git names every file does a path that ends in <c>/</c> stand for a repository, so with them it always does.
    /// </summary>
    private async Task<WorktreeStatusProbe> ProbeWorktreeStatusAsync(
        string repoPath, CancellationToken ct, bool includeFingerprint = false, string? runFrom = null, IReadOnlyCollection<string>? repositoryFolders = null)
    {
        var leftOut = repositoryFolders is not { Count: > 0 }
            ? null
            : repositoryFolders.Select(f => Path.GetRelativePath(repoPath, f).Replace(Path.DirectorySeparatorChar, '/') + "/")
                .ToHashSet(RepositoryPathKey.DeletionComparer);
        var arguments = includeFingerprint || leftOut is not null ? FingerprintStatusArguments : StatusArguments;
        var (exitCode, stdout, stderr) = await runner.RunAsync(
            "git",
            runFrom is null ? arguments : ["-C", repoPath, .. arguments],
            runFrom ?? repoPath,
            null,
            ct,
            GitLockIntent.Read);
        if (exitCode != 0)
            return new WorktreeStatusProbe(false, null, null, 0, 0, 0, 0, false, null, null, CombineOutput(stdout, stderr) ?? "git status failed");

        var parsed = GitPorcelainV2Parser.Parse(stdout);
        var upstream = GitPorcelainV2Parser.ParseUpstream(stdout);
        var staged = 0;
        var unstaged = 0;
        var untracked = 0;
        var conflicts = 0;
        var changes = parsed.Changes.Where(c => c.WorktreeChange != GitChangeKind.Untracked || leftOut?.Contains(c.Path) != true).ToList();
        foreach (var change in changes)
        {
            if (change.IsConflicted)
            {
                conflicts++;
                continue;
            }
            if (change.WorktreeChange == GitChangeKind.Untracked)
            {
                untracked++;
                continue;
            }
            if (change.IsStaged)
                staged++;
            if (change.IsChanged)
                unstaged++;
        }

        if (staged + unstaged + untracked + conflicts > 0)
        {
            // Remove Feature shows "Has uncommitted changes" from these counts. The log names the first files, because
            // without them nobody could tell afterwards what had changed a worktree (logs of 2026-11-24).
            logger.LogInformation(
                "Worktree {RepoPath} has uncommitted changes: staged={Staged}, unstaged={Unstaged}, untracked={Untracked}, conflicts={Conflicts}. First entries: {Entries}",
                repoPath, staged, unstaged, untracked, conflicts, string.Join(" | ", changes.Take(5).Select(c => c.Path)));
        }

        var (fingerprint, fingerprintError, entries) = includeFingerprint
            ? WorkingTreeFingerprint.Compute(repoPath, stdout, leftOut)
            : (null, null, null);

        return new WorktreeStatusProbe(
            true,
            parsed.HeadCommit,
            parsed.IsDetachedHead ? null : parsed.BranchName,
            staged, unstaged, untracked, conflicts,
            upstream.Exists, upstream.Exists ? upstream.Ahead : null, upstream.Exists ? upstream.Behind : null,
            fingerprintError,
            fingerprint,
            entries);
    }

    /// <summary>One turn at a time for each path. A path is known only while somebody holds its turn or waits for it.</summary>
    private sealed class CreateTurns
    {
        private readonly Dictionary<string, Turn> _turns = new(StringComparer.OrdinalIgnoreCase);

        public int Count
        {
            get
            {
                lock (_turns)
                    return _turns.Count;
            }
        }

        /// <param name="reportWait">Called each time <paramref name="reportInterval"/> has passed and the turn is not free yet.</param>
        public async Task<IDisposable> TakeAsync(string path, TimeSpan reportInterval, Action reportWait, CancellationToken ct)
        {
            Turn? turn;
            lock (_turns)
            {
                if (!_turns.TryGetValue(path, out turn))
                    _turns[path] = turn = new Turn();
                turn.Users++;
            }

            try
            {
                while (!await turn.Free.WaitAsync(reportInterval, ct))
                    reportWait();
            }
            catch
            {
                Leave(path, turn);
                throw;
            }

            return new Held(this, path, turn);
        }

        /// <summary>Counted under the lock that hands out the turn, so nobody can get one that is being forgotten.</summary>
        private void Leave(string path, Turn turn)
        {
            lock (_turns)
            {
                if (--turn.Users == 0)
                    _turns.Remove(path);
            }
        }

        private sealed class Turn
        {
            public SemaphoreSlim Free { get; } = new(1, 1);

            public int Users { get; set; }
        }

        private sealed class Held(CreateTurns turns, string path, Turn turn) : IDisposable
        {
            public void Dispose()
            {
                turn.Free.Release();
                turns.Leave(path, turn);
            }
        }
    }

    private sealed class RunningCreate : IDisposable
    {
        private readonly ConcurrentDictionary<TaskCompletionSource, string> _all;
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RunningCreate(ConcurrentDictionary<TaskCompletionSource, string> all, string worktreePath)
        {
            _all = all;
            _all[_ended] = worktreePath;
        }

        public void Dispose()
        {
            _all.TryRemove(_ended, out _);
            _ended.TrySetResult();
        }
    }
}
