namespace GrayMoon.Worker.Models;

/// <summary>
/// Live facts about one worktree, probed on the developer's machine for <c>InspectWorktree</c>.
/// Every status-dependent field is null when the worktree folder does not exist or the probe itself
/// failed, so callers never mistake "could not check" for "clean" or "zero".
/// </summary>
/// <param name="IsRegistered">True when the worktree path appears in <c>git worktree list --porcelain</c> for the main repository.</param>
/// <param name="Exists">True when the worktree folder exists on disk.</param>
/// <param name="IsLocked">True when the worktree is locked (<c>git worktree lock</c>).</param>
/// <param name="LockReason">Optional lock reason when <paramref name="IsLocked"/> is true.</param>
/// <param name="HeadSha">HEAD commit SHA, or null when it could not be determined.</param>
/// <param name="Branch">Current branch short name, or null when HEAD is detached.</param>
/// <param name="IsDirty">True when <c>git status --porcelain=v1</c> reports any change; null when the status probe failed.</param>
/// <param name="StagedCount">Count of staged (index) changes; null when the status probe failed.</param>
/// <param name="UnstagedCount">Count of unstaged (working tree) changes; null when the status probe failed.</param>
/// <param name="UntrackedCount">Count of untracked files; null when the status probe failed.</param>
/// <param name="ConflictCount">Count of unmerged (conflicted) paths; null when the status probe failed.</param>
/// <param name="HasUpstream">True when the current branch has a configured upstream.</param>
/// <param name="AheadOfUpstream">Commits on HEAD not on the upstream; null when there is no upstream.</param>
/// <param name="BehindUpstream">Commits on the upstream not on HEAD; null when there is no upstream.</param>
/// <param name="AheadOfDefault">Commits on HEAD not on <c>origin/&lt;defaultBranch&gt;</c>; null when that ref is missing.</param>
/// <param name="Error">Null on success; otherwise a short description of what could not be determined.</param>
/// <param name="FeatureBranchExists">True when the requested Feature branch exists; null when none was requested (09 SB-2, plan unit I1).</param>
/// <param name="FeatureBranchSha">HEAD commit SHA of the Feature branch; null when it does not exist or none was requested.</param>
/// <param name="FeatureBranchAheadOfDefault">Commits on the Feature branch not on <c>origin/&lt;defaultBranch&gt;</c>; null when the Feature branch or that ref is missing, or none was requested.</param>
/// <param name="FeatureBranchHasUpstream">True when the Feature branch has a configured upstream; null when it does not exist or none was requested.</param>
/// <param name="FeatureBranchAheadOfUpstream">Commits on the Feature branch not on its upstream; null when there is no upstream, the branch is missing, or none was requested.</param>
public sealed record WorktreeInspectionResult(
    bool IsRegistered,
    bool Exists,
    bool IsLocked,
    string? LockReason,
    string? HeadSha,
    string? Branch,
    bool? IsDirty,
    int? StagedCount,
    int? UnstagedCount,
    int? UntrackedCount,
    int? ConflictCount,
    bool? HasUpstream,
    int? AheadOfUpstream,
    int? BehindUpstream,
    int? AheadOfDefault,
    string? Error,
    bool? FeatureBranchExists = null,
    string? FeatureBranchSha = null,
    int? FeatureBranchAheadOfDefault = null,
    bool? FeatureBranchHasUpstream = null,
    int? FeatureBranchAheadOfUpstream = null,
    // True when HEAD is contained in a remote-tracking branch. Probed only when the current branch has no upstream or
    // HEAD is detached; null otherwise, and when git could not say.
    bool? HeadOnRemote = null,
    // True while a merge, rebase, cherry-pick, revert or bisect is unfinished in this worktree; null when its git directory could not
    // be found. A rebase can be in progress with a clean working tree, so IsDirty alone does not show it.
    bool? HasOperationInProgress = null,
    // The uncommitted state in one opaque value (WorkingTreeFingerprint). Null when it was not requested, when the folder
    // does not exist, and when it could not be determined; Error says why in the last case.
    string? WorkingTreeFingerprint = null,
    // Only for an existing folder that is not registered: true when nothing in it can be somebody's work, because
    // GrayMoon recorded its own removal of the worktree or the folder has no files; false when the content is unknown.
    bool? IsRemovalLeftover = null,
    // Whether this is a complete worktree: registered, with a .git of its own, and its first checkout ended. False when one of
    // these is known not to be so; null when the folder is not registered or it could not be determined (Error says why).
    bool? IsFinished = null,
    // What a forced removal would discard, from the same git output as WorkingTreeFingerprint. Null when the fingerprint is null
    // or the entries could not be told apart: not known, never "nothing".
    UncommittedChanges? Uncommitted = null);
