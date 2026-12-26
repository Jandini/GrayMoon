namespace GrayMoon.Application.Features;

public interface IWorkspaceExternalWorktreeOperations
{
    Task<ExternalWorktreeCleanupPlan> AnalyzeExternalWorktreeCleanupAsync(
        int workspaceId,
        int workspaceRepositoryId,
        string worktreePath,
        CancellationToken cancellationToken = default);

    Task<OperationResult> RemoveExternalWorktreeAsync(
        int workspaceId,
        int workspaceRepositoryId,
        string worktreePath,
        ExternalWorktreeCleanupOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class ExternalWorktreeCleanupOptions
{
    public bool AllowForceRemoveDirty { get; init; }
    /// <summary>
    /// <see cref="ExternalWorktreeCleanupPlan.WorkingTreeFingerprint"/> of the plan the person saw. Without it
    /// <see cref="AllowForceRemoveDirty"/> discards nothing.
    /// </summary>
    public string? ReviewedWorkingTreeFingerprint { get; init; }
    /// <summary><see cref="ExternalWorktreeCleanupPlan.HeadCommit"/> of the same plan; needed like the fingerprint.</summary>
    public string? ReviewedHeadCommit { get; init; }
    public bool DeleteLocalBranch { get; init; }
    public bool AllowForceDeleteLocalBranch { get; init; }
}

public sealed class ExternalWorktreeCleanupPlan
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string RepositoryName { get; init; } = "";
    public string? BranchName { get; init; }
    public string WorktreePath { get; init; } = "";
    public string? HeadCommit { get; init; }
    /// <summary>The folder is there. Without it Git can still list the worktree; then a removal deletes only that entry.</summary>
    public bool WorktreeExists { get; init; }
    /// <summary>Git lists the worktree and its folder is not there; with an unknown status only git says so, which also misses a folder without its .git file. What was staged in it lives in Git's entry, which is all that a removal deletes.</summary>
    public bool IsFolderGone { get; init; }
    public bool IsDirty { get; init; }
    /// <summary>A merge, rebase, cherry-pick, revert or bisect is unfinished. It ends with the folder, also when no file is changed, so a removal needs force.</summary>
    public bool HasOperationInProgress { get; init; }
    /// <summary>
    /// True when the Worker could not confirm the worktree's disk state (not connected, old Worker,
    /// or InspectWorktree failed). Unknown is distinct from Missing: the folder may still exist.
    /// </summary>
    public bool WorktreeStatusUnknown { get; init; }
    public bool CanRemoveNormally { get; init; }
    public bool RequiresForce { get; init; }
    /// <summary>As <see cref="RemoveFeatureRepositoryPlan.WorkingTreeFingerprint"/>.</summary>
    public string? WorkingTreeFingerprint { get; init; }
    /// <summary>The changes that <see cref="WorkingTreeFingerprint"/> stands for. Null when the review could not name them.</summary>
    public UncommittedChanges? Changes { get; init; }
    /// <summary>As <see cref="RemoveFeatureRepositoryPlan.DiscardUnavailableReason"/>.</summary>
    public string? DiscardUnavailableReason { get; init; }
    public string Summary { get; init; } = "";
}

public interface IWorkspaceNativeLaunchService
{
    Task<NativeLaunchPaths?> ResolveContextLaunchPathsAsync(
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The context folder only. Opening a tool uses this so the launch does not wait
    /// for every repository path.
    /// </summary>
    Task<string?> ResolveContextRootAsync(
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default);
}

public sealed class NativeLaunchPaths
{
    public required string ContextRoot { get; init; }
    public IReadOnlyList<NativeLaunchRepositoryPath> Repositories { get; init; } = [];
}

public sealed class NativeLaunchRepositoryPath
{
    public required int WorkspaceRepositoryId { get; init; }
    public required string RepositoryName { get; init; }
    public required string Path { get; init; }
}
