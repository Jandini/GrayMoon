using GrayMoon.Worker.Abstractions;

namespace GrayMoon.Worker.Services;

public sealed record GitRemoteIntegrateResult(
    bool Success,
    string? Branch,
    string? Version,
    int? Outgoing,
    int? Incoming,
    bool HasUpstream,
    bool MergeConflict,
    string? ErrorMessage)
{
    /// <summary>With <see cref="MergeConflict"/>: the files that conflicted, relative to the repository.</summary>
    public IReadOnlyList<string> ConflictedPaths { get; init; } = [];

    /// <summary>HEAD is detached and nothing is unfinished there, so there is no branch to pull.</summary>
    public bool NotOnBranch { get; init; }

    /// <summary>The pull took incoming commits into the branch, so the checked-out files changed.</summary>
    public bool Pulled { get; init; }

    /// <summary>The fetch before the pull failed, so nothing was pulled.</summary>
    public bool FetchFailed { get; init; }

    /// <summary>Git refused the pull because local changes would be overwritten. Nothing was changed.</summary>
    public bool LocalChangesBlockPull { get; init; }

    /// <summary>Pull-only: the branch has commits that are not on its remote branch, so nothing was pulled.</summary>
    public bool HasLocalCommits { get; init; }

    /// <summary>"merge", "rebase" or "cherry-pick" when the pull was refused because one is unfinished. Nothing was changed.</summary>
    public string? OperationInProgress { get; init; }

    /// <summary>The pull left a merge open that could not be undone, or another merge has taken its place. A merge is open in the checkout.</summary>
    public bool MergeAbortFailed { get; init; }
}

/// <summary>
/// Fetches from origin and pulls incoming commits before push or commit-sync workflows.
/// Single source of truth for remote integration (fetch + conditional pull).
/// Resolves branch via git only; Version is always null - callers that need SemVer run GitVersion themselves.
/// </summary>
public sealed class GitRemoteIntegrateService(IGitService git, IGitRepositoryReader reader)
{
    public const string LocalChangesBlockPullMessage =
        "Local changes block the pull. Nothing was changed. Discard the changes in this repository, then pull again.";

    /// <summary>
    /// HEAD is detached: a tag or commit checkout, or commits made on top of one. GrayMoon does not repair this;
    /// the message says what the state is and what the user can do.
    /// </summary>
    public const string NotOnBranchMessage =
        "Not on a branch (detached HEAD): commits made here belong to no branch and cannot be pushed. "
        + "Create a branch from the current commit, or checkout a branch, then try again.";

    /// <summary>Leaves out git's text of the pull: it says "merge conflict", which reads as if only that had happened.</summary>
    public static string AbortFailedMessage(string? abortError) =>
        "The pull stopped in the middle of a merge and could not be undone. The merge is still open in this repository: "
        + $"finish or abort it, then try again. {abortError}".TrimEnd();

    /// <summary>The merge of the pull is gone and another one is open. That one is not GrayMoon's to undo.</summary>
    public const string AnotherMergeOpenMessage =
        "Another merge is open in this repository. It was started after the pull ended, so it was not aborted. "
        + "The pull's own merge is already gone. Finish or abort the other merge yourself, then try again.";

    public static string LocalCommitsMessage(int outgoing) =>
        outgoing == 1
            ? "The repository is read only and its branch has 1 local commit that is not on the remote. Nothing was pulled."
            : $"The repository is read only and its branch has {outgoing} local commits that are not on the remote. Nothing was pulled.";

    /// <summary>
    /// Fetch, then take incoming commits by fast-forward only. For a read-only repository: nothing is merged, and a
    /// branch with commits of its own is refused before the pull so a diverged history is never touched.
    /// </summary>
    public async Task<GitRemoteIntegrateResult> IntegratePullOnlyAsync(
        string repoPath,
        string? bearerToken,
        CancellationToken cancellationToken = default)
    {
        var (fetchSuccess, fetchError) = await git.FetchAsync(repoPath, includeTags: true, bearerToken, cancellationToken);
        if (!fetchSuccess)
            return new GitRemoteIntegrateResult(false, null, null, null, null, false, false, fetchError ?? "Fetch failed") { FetchFailed = true };

        var branch = await reader.GetCurrentBranchNameAsync(repoPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(branch))
            return await NotOnBranchAsync(repoPath, cancellationToken);

        var (outgoing, incoming, hasUpstream) = await reader.GetCommitCountsAsync(repoPath, branch, null, cancellationToken);

        if (outgoing is > 0)
        {
            return new GitRemoteIntegrateResult(false, branch, null, outgoing, incoming, hasUpstream, false, LocalCommitsMessage(outgoing.Value))
            {
                HasLocalCommits = true,
            };
        }

        if (!incoming.HasValue || incoming.Value <= 0)
            return new GitRemoteIntegrateResult(true, branch, null, outgoing, incoming, hasUpstream, false, null);

        var pull = await git.PullFastForwardOnlyAsync(repoPath, branch, bearerToken, cancellationToken, skipHooks: true);
        if (!pull.Success)
        {
            return new GitRemoteIntegrateResult(
                false, branch, null, outgoing, incoming, hasUpstream, false,
                pull.LocalChangesBlock ? LocalChangesBlockPullMessage : pull.ErrorMessage ?? "Pull failed")
            {
                LocalChangesBlockPull = pull.LocalChangesBlock,
                OperationInProgress = pull.OperationInProgress,
            };
        }

        (outgoing, incoming, hasUpstream) = await reader.GetCommitCountsAsync(repoPath, branch, null, cancellationToken);
        return new GitRemoteIntegrateResult(true, branch, null, outgoing, incoming, hasUpstream, false, null) { Pulled = true };
    }

    public async Task<GitRemoteIntegrateResult> IntegrateAsync(
        string repoPath,
        string? bearerToken,
        CancellationToken cancellationToken = default)
    {
        var (fetchSuccess, fetchError) = await git.FetchAsync(repoPath, includeTags: true, bearerToken, cancellationToken);
        if (!fetchSuccess)
        {
            return new GitRemoteIntegrateResult(
                Success: false,
                Branch: null,
                Version: null,
                Outgoing: null,
                Incoming: null,
                HasUpstream: false,
                MergeConflict: false,
                ErrorMessage: fetchError ?? "Fetch failed")
            {
                FetchFailed = true,
            };
        }

        var branch = await reader.GetCurrentBranchNameAsync(repoPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(branch))
            return await NotOnBranchAsync(repoPath, cancellationToken);

        var (outgoing, incoming, hasUpstream) = await reader.GetCommitCountsAsync(repoPath, branch, null, cancellationToken);

        if (!incoming.HasValue || incoming.Value <= 0)
        {
            return new GitRemoteIntegrateResult(
                Success: true,
                Branch: branch,
                Version: null,
                Outgoing: outgoing,
                Incoming: incoming,
                HasUpstream: hasUpstream,
                MergeConflict: false,
                ErrorMessage: null);
        }

        // Skip hooks: this service recomputes commit counts itself right after the pull (below), so a
        // hook-triggered NotifyJob racing this authoritative recompute would just clobber it later.
        var pull = await git.PullAsync(repoPath, branch, bearerToken, cancellationToken, skipHooks: true);

        if (pull.MergeAbortFailed)
        {
            return new GitRemoteIntegrateResult(false, branch, null, outgoing, incoming, hasUpstream, pull.MergeConflict, pull.ErrorMessage)
            {
                ConflictedPaths = pull.ConflictedPaths,
                MergeAbortFailed = true,
            };
        }

        if (pull.OpenMerge is { } openMerge)
        {
            // Not cancellable: a cancelled abort would leave the half-done merge behind.
            var (aborted, abortError) = await git.AbortMergeAsync(repoPath, openMerge, CancellationToken.None);
            try
            {
                await git.FetchAsync(repoPath, includeTags: true, bearerToken, cancellationToken);
                (outgoing, incoming, hasUpstream) = await reader.GetCommitCountsAsync(repoPath, branch, null, cancellationToken);
            }
            catch (OperationCanceledException) when (!aborted)
            {
                // The merge is still open, and only this result says so. The counts stay those from before the pull.
            }

            return new GitRemoteIntegrateResult(
                Success: false,
                Branch: branch,
                Version: null,
                Outgoing: outgoing,
                Incoming: incoming,
                HasUpstream: hasUpstream,
                MergeConflict: pull.MergeConflict,
                ErrorMessage: aborted ? pull.ErrorMessage ?? "Merge conflict detected. Merge aborted." : abortError)
            {
                ConflictedPaths = pull.ConflictedPaths,
                MergeAbortFailed = !aborted,
            };
        }

        if (!pull.Success)
        {
            return new GitRemoteIntegrateResult(
                Success: false,
                Branch: branch,
                Version: null,
                Outgoing: outgoing,
                Incoming: incoming,
                HasUpstream: hasUpstream,
                MergeConflict: false,
                ErrorMessage: pull.ErrorMessage ?? "Pull failed")
            {
                LocalChangesBlockPull = pull.LocalChangesBlock,
                OperationInProgress = pull.OperationInProgress,
            };
        }

        (outgoing, incoming, hasUpstream) = await reader.GetCommitCountsAsync(repoPath, branch, null, cancellationToken);

        return new GitRemoteIntegrateResult(
            Success: true,
            Branch: branch,
            Version: null,
            Outgoing: outgoing,
            Incoming: incoming,
            HasUpstream: hasUpstream,
            MergeConflict: false,
            ErrorMessage: null)
        {
            Pulled = true,
        };
    }

    /// <summary>A rebase detaches HEAD, so it is named before the general advice, which would lose the rebase.</summary>
    private async Task<GitRemoteIntegrateResult> NotOnBranchAsync(string repoPath, CancellationToken cancellationToken)
    {
        var (_, operation) = await git.GetOperationInProgressAsync(repoPath, cancellationToken);
        return new GitRemoteIntegrateResult(
            false, null, null, null, null, false, false,
            operation is null ? NotOnBranchMessage : GitOperationInProgress.RefusedMessage(operation))
        {
            OperationInProgress = operation,
            NotOnBranch = operation is null,
        };
    }
}
