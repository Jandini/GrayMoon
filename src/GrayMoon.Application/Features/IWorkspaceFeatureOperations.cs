using GrayMoon.Application;

namespace GrayMoon.Application.Features;

public interface IWorkspaceFeatureOperations
{
    /// <summary>
    /// <paramref name="createCodeGraphIndex"/> true starts a CodeGraph index in the new Feature root even when
    /// <c>graymoon.json</c> does not turn CodeGraph on; false starts none. Null uses the default rule
    /// (<c>FeatureCodeGraphService.ShouldIndexByDefaultAsync</c>: the CLI is installed and the switch is not
    /// <c>false</c>), which is also what the New Feature dialog ticks; <c>gm_feature_create</c> passes null. The New
    /// Feature dialog passes its checkbox. Repair still follows the definition switch.
    /// <paramref name="watchCodeGraphBuild"/> false starts the index without following its build in the overlay
    /// terminal, so the operation ends when the Feature is ready (MCP); the build goes on in the Worker either way.
    /// <paramref name="selectAsWorkspaceContext"/> true (the New Feature dialog) stores the new Feature as the
    /// Workspace's selected context, so the next page opened without <c>?context=</c> shows it. <c>gm_feature_create</c>
    /// passes false: a Feature an AI agent creates never changes the context the person has selected.
    /// <paramref name="parentPublicationConsent"/> says whether a parent branch that is not on the remote may be
    /// published by name first; without it a later pull request of the Feature would have no base branch. Null refuses
    /// with <see cref="CreateFeatureResult.ParentPublicationRequiredCondition"/> and the list, before anything changes.
    /// </summary>
    Task<CreateFeatureResult> CreateFeatureAsync(
        int workspaceId,
        string featureName,
        WorkspaceFeatureBaseKindApplication baseKind,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool? createCodeGraphIndex = null,
        bool watchCodeGraphBuild = true,
        bool selectAsWorkspaceContext = true,
        ParentPublicationConsent? parentPublicationConsent = null);

    /// <summary>
    /// Creates a Feature with the chosen repositories only, and with the Workspace repository, whose worktree is the folder of
    /// the Feature. Every check before the first change reads these repositories and no other. One that fails afterwards stays
    /// out and is named in <see cref="CreateFeatureResult.Repositories"/>; a creation that stops takes itself back
    /// (<see cref="CreateFeatureResult.FeatureNotCreatedCondition"/>). The other arguments are those of
    /// <see cref="CreateFeatureAsync"/>.
    /// </summary>
    Task<CreateFeatureResult> CreateFeatureWithRepositoriesAsync(
        int workspaceId,
        string featureName,
        IReadOnlyCollection<int> repositoryIds,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool? createCodeGraphIndex = null,
        bool watchCodeGraphBuild = true,
        bool selectAsWorkspaceContext = true,
        ParentPublicationConsent? parentPublicationConsent = null);

    /// <summary>
    /// The answer of <see cref="AddRepositoriesAsync"/> that needs no lock, or null when the addition has to start: every
    /// repository is a member already, or the call is refused. Nothing is changed.
    /// </summary>
    Task<FeatureAdditionResult?> AnswerAdditionWithoutLockAsync(
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IReadOnlyCollection<int> repositoryIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds repositories to a Feature that is Ready, each with a worktree on the branch of the Feature. It locks that Feature
    /// only, and joins the operation it runs in. Each repository has its own result, and one that fails does not stop the
    /// others. The Workspace's selected context stays.
    /// </summary>
    /// <param name="publishParentBranches">
    /// Whether the name of a parent branch that is only on this computer may be published. No commit is uploaded.
    /// </param>
    Task<FeatureAdditionResult> AddRepositoriesAsync(
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IReadOnlyCollection<int> repositoryIds,
        bool publishParentBranches,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// What the Remove Feature dialog shows when it opens: stored facts only, with no Worker command and no pull
    /// request refresh. The dialog can be confirmed from this alone; the removal does not use force.
    /// </summary>
    Task<RemoveFeatureSummary> GetRemoveFeatureSummaryAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live details of every repository of the Feature (one Worker inspection each, and one pull request
    /// refresh). Run on demand, when the user wants to review before removing or has to authorize a discard, an
    /// unlock or a forced branch delete: those consents are only honoured for what this plan showed.
    /// </summary>
    Task<RemoveFeaturePlan> AnalyzeRemoveFeatureAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default,
        IProgress<OperationProgress>? progress = null);

    Task<OperationResult> RemoveFeatureAsync(
        WorkspaceFeatureContextId featureContextId,
        RemoveFeatureOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkspaceFeatureContextInfo>> ListFeaturesAsync(
        int workspaceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Per-repository parent/source branch captured at Feature creation (RepositoryId -> ParentBranchName).
    /// Empty for the special Workspace context. Values may be null when provenance was unknown.
    /// </summary>
    Task<IReadOnlyDictionary<int, string?>> GetParentBranchNamesByRepositoryIdAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default);

    Task<bool> IsRemoveIncompleteAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default);

    Task<FeatureStatusSnapshot?> GetFeatureStatusAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default);

    /// <param name="watchCodeGraphBuild">Whether the operation follows the CodeGraph build in the overlay after a success.</param>
    Task<RepairFeatureResult> RepairFeatureAsync(
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool watchCodeGraphBuild = true);

    /// <summary>
    /// Why <see cref="RepairFeatureAsync"/> would refuse this context now, or null. It takes no lock and changes nothing;
    /// Repair asks again.
    /// </summary>
    Task<RepairFeatureResult?> GetRepairRefusalAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default);

    Task<RollbackFeatureResult> RollbackFeatureAsync(
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public enum WorkspaceFeatureBaseKindApplication
{
    CurrentWorkspace = 0
}

public sealed record CreateFeatureResult
{
    /// <summary>
    /// <see cref="Condition"/> when the user pressed Abort before the Feature was saved: nothing was created, and
    /// <see cref="Error"/> holds the text to show. An Abort after the Feature was saved is <c>NeedsRepair</c>.
    /// </summary>
    public const string CancelledCondition = "Cancelled";

    /// <summary>
    /// <see cref="Condition"/> when parent branches have to be published and the call carried no consent for them:
    /// <see cref="ParentPublications"/> lists them. Nothing was published or created.
    /// </summary>
    public const string ParentPublicationRequiredCondition = "ParentPublicationRequired";

    /// <summary>
    /// <see cref="Condition"/> when a parent branch that is not on the remote has commits no remote branch has:
    /// <see cref="ParentProblems"/> lists them. Nothing was published or created.
    /// </summary>
    public const string ParentHasUnpushedCommitsCondition = "ParentHasUnpushedCommits";

    /// <summary>
    /// <see cref="Condition"/> when a parent branch could not be checked or published. No Feature was created;
    /// <see cref="PublishedParentBranches"/> lists what was published before, <see cref="ParentBranchesFoundOnRemote"/>
    /// what the push found there already. Both stay on the remote.
    /// </summary>
    public const string ParentPublicationFailedCondition = "ParentPublicationFailed";

    /// <summary>
    /// <see cref="Condition"/> when a creation of chosen repositories did not finish. It was taken back, or what is left of it
    /// is removed later, so the result names no context; the Feature is created again under a different name.
    /// </summary>
    public const string FeatureNotCreatedCondition = "FeatureNotCreated";

    public bool Success { get; init; }
    public string? Error { get; init; }
    /// <summary>With <see cref="Success"/>: the Feature is there, and a step that follows its creation failed or was stopped.</summary>
    public string? Warning { get; init; }
    public string? Condition { get; init; }
    public WorkspaceFeatureContextId? ContextId { get; init; }
    public int? WorkspaceFeatureId { get; init; }
    /// <summary>What became of each repository. Only for a creation of chosen repositories that succeeded; null otherwise.</summary>
    public IReadOnlyList<FeatureAdditionRepository>? Repositories { get; init; }
    /// <summary>The folder of the Feature, together with <see cref="Repositories"/>.</summary>
    public string? RootFolder { get; init; }
    /// <summary>
    /// When <see cref="Condition"/> is <c>BranchExists</c>, the repositories (and refs) that already
    /// have the requested Feature name. Null for every other condition.
    /// </summary>
    public IReadOnlyList<CreateFeatureBranchCollision>? BranchCollisions { get; init; }
    /// <summary>Total Workspace repositories considered when checking collisions; null when not a BranchExists failure.</summary>
    public int? TotalRepositoryCount { get; init; }
    /// <summary>The parent branches that wait for consent (<see cref="ParentPublicationRequiredCondition"/>).</summary>
    public IReadOnlyList<ParentBranchPublication> ParentPublications { get; init; } = [];
    /// <summary>The parent branches this Create published, whatever its outcome. They are never taken back.</summary>
    public IReadOnlyList<ParentBranchPublication> PublishedParentBranches { get; init; } = [];
    /// <summary>
    /// The parent branches that had to be published and were on the remote, at that commit, when the push arrived: an
    /// earlier attempt whose answer was lost made them, or somebody else did. They are never taken back either.
    /// </summary>
    public IReadOnlyList<ParentBranchPublication> ParentBranchesFoundOnRemote { get; init; } = [];
    /// <summary>The parent branches that stopped Create, with the reason of each.</summary>
    public IReadOnlyList<ParentBranchProblem> ParentProblems { get; init; } = [];
}

/// <summary>One repository where the requested Feature branch name already exists (E5).</summary>
public sealed class CreateFeatureBranchCollision
{
    public string RepositoryName { get; init; } = "";
    public IReadOnlyList<string> Refs { get; init; } = [];
}

public sealed class RemoveFeatureOptions
{
    public bool AllowDiscardUncommitted { get; init; }
    public bool AllowForceDeleteLocalBranches { get; init; }
    /// <summary>When true (default), delete local Feature branches after removing worktrees (D4).</summary>
    public bool DeleteLocalBranches { get; init; } = true;
    /// <summary>When true, delete remote Feature branches with a lease (D4). Default false; the dialog sets this when remotes exist.</summary>
    public bool DeleteRemoteBranches { get; init; }
    /// <summary>True when the user authorized unlocking locked worktrees before removal (D5).</summary>
    public bool AllowUnlockWorktrees { get; init; }
    /// <summary>
    /// When true, the removal queue pulls the main checkouts that are behind before it removes the Feature: each on the branch
    /// it is on, never a push. A checkout that cannot be pulled is reported and does not stop the removal. Default false: the
    /// queue then only fetches.
    /// </summary>
    public bool PullWorkspace { get; init; }
    /// <summary>
    /// The live details the user reviewed in the Remove dialog, when they did. Remove never analyzes on its own.
    /// Without it nothing is forced: <see cref="AllowDiscardUncommitted"/>, <see cref="AllowUnlockWorktrees"/> and
    /// <see cref="AllowForceDeleteLocalBranches"/> apply only to the repositories this plan showed with that risk,
    /// at the commit it showed, and a discard only to the uncommitted changes it showed
    /// (<see cref="RemoveFeatureRepositoryPlan.WorkingTreeFingerprint"/>).
    /// </summary>
    public RemoveFeaturePlan? AnalyzedPlan { get; init; }
}

public sealed class RemoveFeaturePlan
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public RemoveFeatureClassification Classification { get; init; }
    public IReadOnlyList<RemoveFeatureRepositoryPlan> Repositories { get; init; } = [];
    public bool IsAutomaticallySafe { get; init; }
    /// <summary>
    /// True when the live pull request refresh for this Feature's repos could not be completed
    /// (offline, rate limit). Not automatically safe in that case, but Remove is not disabled for it;
    /// only Unknown disk state (<see cref="RemoveFeatureRepositoryPlan.WorktreeStatusUnknown"/>) does that.
    /// </summary>
    public bool PullRequestStatusUnknown { get; init; }
    public string Summary { get; init; } = "";
}

public enum RemoveFeatureClassification
{
    Completed = 0,
    Abandoned = 1,
    Active = 2,
    NeedsRepair = 3
}

public sealed class RemoveFeatureRepositoryPlan
{
    public int WorkspaceRepositoryId { get; init; }
    public string RepositoryName { get; init; } = "";
    public string? WorktreePath { get; init; }
    public bool WorktreeExists { get; init; }
    /// <summary>
    /// True when the Worker could not confirm the worktree's disk state (not connected, old Worker,
    /// or InspectWorktree failed). Unknown is distinct from Missing: the folder may still exist.
    /// </summary>
    public bool WorktreeStatusUnknown { get; init; }
    public string? BranchName { get; init; }
    public string? HeadCommit { get; init; }
    public bool HasUncommittedChanges { get; init; }
    public bool HasStagedChanges { get; init; }
    public bool HasConflicts { get; init; }
    /// <summary>
    /// The uncommitted changes this review saw, as one opaque value of the Worker. A discard sends it back, and the Worker
    /// discards nothing when they are others by then. Null when they could not be read: then this review authorizes no
    /// discard, and <see cref="DiscardUnavailableReason"/> says why.
    /// </summary>
    public string? WorkingTreeFingerprint { get; init; }
    /// <summary>What a discard would delete, by name. Null when the review could not name the changes.</summary>
    public UncommittedChanges? Changes { get; init; }
    /// <summary>Why the uncommitted changes of this repository cannot be discarded; null when they can, or when there are none.</summary>
    public string? DiscardUnavailableReason { get; init; }
    /// <summary>
    /// True when a consent to discard can cover this repository: a discard is bound to the commit and the changes that were
    /// reviewed, so without one of them there is nothing to agree to.
    /// </summary>
    public bool CanDiscard => DiscardUnavailableReason is null
        && !string.IsNullOrWhiteSpace(WorkingTreeFingerprint)
        && !string.IsNullOrWhiteSpace(HeadCommit);
    /// <summary>
    /// True when the folder is there but Git no longer knows it as a worktree of the repository (cloned again, for example).
    /// Nobody can tell what it holds, so the removal keeps it, unless it <see cref="IsRemovalLeftover"/>.
    /// <see cref="Warning"/> says what happens to it.
    /// </summary>
    public bool IsUnregisteredFolder { get; init; }
    /// <summary>For such a folder: true when it is the rest of an earlier removal, which the removal deletes.</summary>
    public bool IsRemovalLeftover { get; init; }
    /// <summary>
    /// True when a live Feature-worktree status scan succeeded. Unknown or failed status is never
    /// treated as clean for automatic-safe classification.
    /// </summary>
    public bool LiveStatusEstablished { get; init; }
    public int? OutgoingCommits { get; init; }
    public bool HasUpstream { get; init; }
    /// <summary>Commits on HEAD not on the default branch, live from the Worker. Null means unknown, never treated as zero.</summary>
    public int? AheadOfDefault { get; init; }
    public int? PullRequestNumber { get; init; }
    public string? PullRequestState { get; init; }
    public bool? PullRequestMerged { get; init; }
    /// <summary>True when the worktree is locked (<c>git worktree lock</c>), live from the Worker. False on an older Worker that does not report this (D5).</summary>
    public bool IsLocked { get; init; }
    /// <summary>Optional lock reason when <see cref="IsLocked"/> is true.</summary>
    public string? LockReason { get; init; }
    public string? Warning { get; init; }

    /// <summary>
    /// True when the Feature holds this repository as a read-only snapshot: detached at
    /// <see cref="BaseCommitSha"/>, with no Feature branch to delete.
    /// </summary>
    public bool IsReferenceSnapshot { get; init; }

    /// <summary>The commit the Feature repository was created at.</summary>
    public string? BaseCommitSha { get; init; }

    /// <summary>
    /// True when the Workspace had this repository on a tag, so the Feature holds it detached at
    /// <see cref="BaseCommitSha"/>, with no Feature branch to delete. A read-only snapshot can be on a tag too.
    /// </summary>
    public bool IsPinnedToTag { get; init; }

    /// <summary>True for a read-only snapshot that is still as it was created (<see cref="IsUnchangedDetachedCheckout"/>).</summary>
    public bool IsUnchangedReferenceSnapshot => IsReferenceSnapshot && IsUnchangedDetachedCheckout;

    /// <summary>
    /// True for a repository the Feature holds without a branch (a read-only snapshot or one on a tag) whose HEAD is
    /// still the commit it was created at. No commit was added to it, so removing it loses none; how far that commit
    /// is from the default branch says nothing about that. A commit made there moves HEAD, and an unknown HEAD is
    /// never treated as unchanged.
    /// </summary>
    public bool IsUnchangedDetachedCheckout =>
        (IsReferenceSnapshot || IsPinnedToTag)
        && HeadCommit is { Length: > 0 } head
        && BaseCommitSha is { Length: > 0 } baseCommit
        && string.Equals(head, baseCommit, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when HEAD holds commits of this Feature that are not on the default branch. The history of an
    /// <see cref="IsUnchangedDetachedCheckout"/> is not the Feature's work, so it never counts. The one rule for
    /// <see cref="AheadOfDefault"/> as a risk: the Remove dialog and the removal that ends a merge run both ask it.
    /// </summary>
    public bool HasOwnCommitsNotOnDefault => AheadOfDefault is > 0 && !IsUnchangedDetachedCheckout;

    /// <summary>
    /// The branch Remove actually deletes for this repository: the Feature's own name, or null for a
    /// tag-pinned repository or a read-only snapshot (no branch is ever deleted for it). Set regardless of what
    /// the worktree is currently checked out to (09 SB-2).
    /// </summary>
    public string? FeatureBranchName { get; init; }

    /// <summary>Live current branch short name from the Worker; null when detached or unknown.</summary>
    public string? CheckedOutBranch { get; init; }

    /// <summary>
    /// True for a non-pinned repository whose <see cref="CheckedOutBranch"/> differs from
    /// <see cref="FeatureBranchName"/> (ordinal comparison; a null <see cref="CheckedOutBranch"/>
    /// counts as different). Always false for a tag-pinned repository (09 SB-2).
    /// </summary>
    public bool IsOffFeatureBranch { get; init; }

    /// <summary>True when <see cref="FeatureBranchName"/> exists as a ref, live from the Worker. Null when there is no Feature branch to check, or unknown (older Worker).</summary>
    public bool? FeatureBranchExists { get; init; }

    /// <summary>Commits on the Feature branch not on the default branch, live from the Worker. Null means unknown, never treated as zero (09 SB-2).</summary>
    public int? FeatureBranchAheadOfDefault { get; init; }

    /// <summary>True when the Feature branch has a configured upstream, live from the Worker. Null when unknown.</summary>
    public bool? FeatureBranchHasUpstream { get; init; }

    /// <summary>
    /// True when Remove has a local Feature branch to delete: the Remove dialog offers (and ticks) "Delete local
    /// branches" when any repository has one.
    /// </summary>
    public bool HasLocalFeatureBranchToDelete => FeatureBranchName is not null && FeatureBranchExists != false;

    /// <summary>
    /// True when the Feature branch was pushed (it has an upstream), so Remove has a remote Feature branch to delete. The
    /// Remove dialog ticks "Delete remote branches" when any repository has one, and the wrap of <c>gm_merge</c> does the same.
    /// </summary>
    public bool HasRemoteFeatureBranchToDelete => FeatureBranchName is not null && FeatureBranchHasUpstream == true;

    /// <summary>Commits on the Feature branch not on its upstream, live from the Worker. Null when unknown.</summary>
    public int? FeatureBranchAheadOfUpstream { get; init; }

    /// <summary>SHA of the Feature branch tip, live from the Worker. Used for lease-based remote delete (D4). Null when unknown or missing.</summary>
    public string? FeatureBranchSha { get; init; }

    /// <summary>
    /// Head commit of the merged pull request for this Feature branch, from the refresh that built this plan.
    /// Null when the pull request is not merged, the refresh did not return it, or it is unknown.
    /// </summary>
    public string? MergedPullRequestHeadSha { get; init; }

    /// <summary>
    /// True when the Feature branch tip is the commit a merged pull request merged. Squash and rebase
    /// merges are not ancestors of the default branch, but this commit is exactly what landed.
    /// </summary>
    public bool LocalBranchCoveredByMergedPullRequest =>
        PullRequestMerged == true
        && FeatureBranchSha is { Length: > 0 } local
        && MergedPullRequestHeadSha is { Length: > 0 } head
        && string.Equals(local, head, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when Remove must ask before deleting this local Feature branch. A merged pull request covers
    /// the branch only when the refresh succeeded and the local tip is that pull request's head; any other
    /// commits ahead of the default branch still need an explicit force delete.
    /// </summary>
    public bool NeedsForceDeleteAuthorization(bool pullRequestStatusUnknown) =>
        // A read-only snapshot has no Feature branch, so there is no branch delete to authorize.
        !IsReferenceSnapshot
        && (EffectiveAheadOfDefault ?? 0) > 0
        && (pullRequestStatusUnknown || !LocalBranchCoveredByMergedPullRequest);

    /// <summary>
    /// Commits ahead of the default branch for whichever branch Remove will actually delete: the
    /// Feature branch for a non-pinned repository (even when the worktree has drifted to another
    /// branch), or this repository's own <see cref="AheadOfDefault"/> when there is no Feature branch
    /// to judge (a tag-pinned repository, or a plan built without setting <see cref="FeatureBranchName"/>).
    /// Zero for an <see cref="IsUnchangedDetachedCheckout"/>: its history is not work of the Feature.
    /// Null means unknown, never zero (09 SB-2).
    /// </summary>
    public int? EffectiveAheadOfDefault =>
        IsUnchangedDetachedCheckout ? 0
        : FeatureBranchName is null ? AheadOfDefault
        : FeatureBranchAheadOfDefault;

    /// <summary>
    /// Commits not on its upstream for whichever branch Remove will actually delete, with the same
    /// fallback rule as <see cref="EffectiveAheadOfDefault"/> (09 SB-2).
    /// </summary>
    public int? EffectiveOutgoingCommits => FeatureBranchName is null ? OutgoingCommits : FeatureBranchAheadOfUpstream;
}
