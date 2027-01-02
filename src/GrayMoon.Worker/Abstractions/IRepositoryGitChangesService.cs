using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Abstractions;

/// <summary>
/// Git-status/diff/mutation operations for the Git Changes feature, implemented against the native
/// git CLI. All paths passed in requests are repository-relative and are validated with
/// <see cref="GitRepositoryPathValidator"/> before touching git or the filesystem.
/// </summary>
public interface IRepositoryGitChangesService
{
    Task<GitChangeStatusResult> GetStatusAsync(string repoPath, long snapshotVersion, CancellationToken cancellationToken, bool includeLineStats = false);

    /// <summary>Drops what is kept for a repository that nobody reads any more. For one that keeps nothing there is nothing to do.</summary>
    void Forget(string repoPath)
    {
    }

    Task<GitDiffDocument> GetDiffAsync(string repoPath, GitDiffRequest request, CancellationToken cancellationToken);

    Task<GitMutationResult> StageAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken);

    Task<GitMutationResult> UnstageAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken);

    /// <summary>
    /// Discards unstaged changes only: restores tracked working-tree edits from the index (leaving any
    /// staged content untouched) and deletes untracked files/directories. Never touches the index/staged
    /// state - callers must unstage first if they also want to discard staged content. Takes only the files of
    /// <see cref="GitStageOperationRequest.ConfirmedPaths"/>, when there is such a list.
    /// </summary>
    Task<GitMutationResult> DiscardAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken);

    Task<GitCommitResult> CommitAsync(string repoPath, GitCommitOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken);
}

public sealed record GitChangeStatusResult
{
    public required bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public GitChangeSnapshot? Snapshot { get; init; }
}

/// <param name="OriginalPath">Only for <see cref="GitDiffComparison.WorkingTree"/>: where the last commit has the file, when it was renamed or copied.</param>
public sealed record GitDiffRequest(string? Path, GitDiffComparison Comparison, string? OriginalPath = null);

/// <param name="ConfirmedPaths">
/// Only for a discard of a folder or a repository: the files that the person was asked about, as the status named them. What the scope has beside them
/// stays. Empty discards nothing, and null everything in the scope. With <see cref="GitChangeOperationScope.ExplicitPaths"/> the paths are that list.
/// </param>
public sealed record GitStageOperationRequest(GitChangeOperationScope Scope, IReadOnlyList<string> Paths, IReadOnlyList<string>? ConfirmedPaths = null);

public sealed record GitCommitOperationRequest(string CommitMessage, bool StageAllFirst);
