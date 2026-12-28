using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.Application;

public sealed record UnattendedReturnToDefaultResult(bool Completed, string? AbortReason)
{
    /// <summary>
    /// One sentence per repository whose remote or local branch could not be deleted. The repository is on the default
    /// branch, also when another one failed; the caller reports these as a warning, never silently.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Repositories the policy left out of the return (read only, on a tag), with the reason. They were not touched.</summary>
    public IReadOnlyList<RepositorySkip> Skipped { get; init; } = [];
}

/// <summary>Wording shared by every caller that reports a Return to Default whose branch delete failed.</summary>
public static class ReturnToDefaultWarnings
{
    /// <summary>One line for a toast or a response message that sums up the warnings of a run. Null without warnings.</summary>
    public static string? Summarize(IReadOnlyList<string>? warnings) => warnings switch
    {
        null or { Count: 0 } => null,
        { Count: 1 } => warnings[0],
        _ => $"{warnings.Count} repositories returned to the default branch, but a branch was not deleted. {warnings[0]} (and {warnings.Count - 1} more)",
    };
}

/// <summary>Why one repository in an unattended return batch did not finish. <see cref="None"/> when it completed.</summary>
public enum UnattendedReturnFailureStage
{
    None = 0,
    Fetch,
    PullRequestRefresh,
    Eligibility,
    Execution,
    Cancelled
}

/// <summary>
/// One repository's outcome from <see cref="IWorkspaceSyncOperations.ReturnToDefaultBatchAsync"/>.
/// <see cref="MutationCompleted"/> stays true when Git finished even if the later workspace refresh fails.
/// </summary>
public sealed record UnattendedReturnToDefaultRepositoryResult(
    int RepositoryId,
    bool Completed,
    string? AbortReason,
    UnattendedReturnFailureStage FailureStage,
    bool MutationAttempted,
    bool MutationCompleted)
{
    /// <summary>For a completed return whose remote or local branch could not be deleted: the sentence that says so.</summary>
    public string? Warning { get; init; }
}

/// <summary>
/// Per-repository unattended return results plus the single workspace reconciliation that follows the batch.
/// <see cref="ReconciliationSucceeded"/> is true when reconciliation was not needed.
/// </summary>
public sealed record UnattendedReturnToDefaultBatchResult(
    IReadOnlyList<UnattendedReturnToDefaultRepositoryResult> Results,
    bool ReconciliationAttempted,
    bool ReconciliationSucceeded,
    string? ReconciliationError)
{
    public const string CancelledMessage = "Return to default branch was cancelled.";

    /// <summary>Repositories the policy left out of the batch (read only, on a tag), with the reason. Their result is completed and they were not touched.</summary>
    public IReadOnlyList<RepositorySkip> Skipped { get; init; } = [];

    /// <summary>One sentence per returned repository whose remote or local branch could not be deleted, in the order of <see cref="Results"/>.</summary>
    public IReadOnlyList<string> Warnings => [.. Results.Where(result => result.Warning is not null).Select(result => result.Warning!)];
}

/// <summary>Per-repository facts for a Return-to-Default safety decision. Describes state and consequences, not UI.</summary>
public sealed record ReturnToDefaultRepositoryPlan(
    int RepositoryId,
    string RepositoryName,
    string? CurrentBranch,
    string? DefaultBranch,
    bool IsAlreadyOnDefault,
    bool IsOnTag,
    int CommitsAheadOfDefault,
    bool HasUpstream,
    string? PullRequestState,
    int? PullRequestNumber,
    bool CanDiscardLocalBranchSafely,
    bool RemoteBranchCanBeDeleted,
    bool RequiresExplicitDiscardConfirmation,
    string? BlockingReason,
    // Left out because the repository is read-only (IsOnTag is then true as well: "left out of Return to Default").
    bool IsReference = false)
{
    /// <summary>Commits on the branch that its upstream does not have (unpushed). Null when unknown or without an upstream.</summary>
    public int? OutgoingCommits { get; init; }

    /// <summary>Commits on the upstream branch that the local branch does not have. Null when unknown or without an upstream.</summary>
    public int? IncomingCommits { get; init; }

    /// <summary>Files with uncommitted changes in the checkout, from the stored Git Changes projection.</summary>
    public int UncommittedChangedFileCount { get; init; }

    /// <summary>HEAD commit of the checkout, from the stored state.</summary>
    public string? HeadCommit { get; init; }

    /// <summary>
    /// The stored commits beyond the default branch, null when never computed. <see cref="CommitsAheadOfDefault"/>
    /// reads null as 0; a caller that must not lose commits reads this instead.
    /// </summary>
    public int? AheadOfDefaultIfKnown { get; init; }

    /// <summary>Whether the branch has an upstream, null when not known. <see cref="HasUpstream"/> reads null as false.</summary>
    public bool? HasUpstreamIfKnown { get; init; }

    /// <summary>
    /// For a merged pull request: the commit it merged (the branch tip GitHub merged, also after a squash or rebase),
    /// from the refresh of this analysis. Null when there is none or it is not known.
    /// </summary>
    public string? MergedPullRequestHeadSha { get; init; }

    /// <summary>
    /// The pull request refresh of this analysis got no answer for this repository. <see cref="PullRequestState"/> is then what
    /// was stored earlier, and is no reason to discard commits.
    /// </summary>
    public bool PullRequestStateUnknown { get; init; }
}

/// <summary>Workspace-level Return-to-Default analysis produced by <see cref="IWorkspaceSyncOperations.AnalyzeReturnToDefaultAsync"/>.</summary>
public sealed record ReturnToDefaultPlan(
    int WorkspaceId,
    IReadOnlyList<ReturnToDefaultRepositoryPlan> Repositories,
    bool CanProceedAutomatically,
    bool RequiresConfirmation,
    bool HasBlockingRepositories,
    IReadOnlyList<string> BlockingReasons,
    bool PullRequestRefreshFailed,
    bool AnalysisFailed,
    string? AnalysisError)
{
    public static ReturnToDefaultPlan Failed(int workspaceId, string error) => new(
        workspaceId,
        Array.Empty<ReturnToDefaultRepositoryPlan>(),
        CanProceedAutomatically: false,
        RequiresConfirmation: false,
        HasBlockingRepositories: true,
        BlockingReasons: [error],
        PullRequestRefreshFailed: false,
        AnalysisFailed: true,
        AnalysisError: error);
}

/// <summary>Explicit destructive choices for Return-to-Default execution. Callers must not infer consent from transport.</summary>
public sealed record ReturnToDefaultOptions(
    bool DeleteRemoteBranch,
    bool AllowForceDeleteLocalBranch,
    bool CloseOpenPullRequest);

public interface IWorkspaceSyncOperations
{
    Task<IReadOnlyDictionary<int, RepoGitVersionInfo>> SyncAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int>? repositoryIds,
        bool skipDependencyLevelPersistence,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress,
        Action<int, RepoGitVersionInfo> updateRepoGitInfo,
        Action<int, RepoSyncStatus> setRepoSyncStatus);

    /// <summary>
    /// Freshness + safety analysis for Return to Default. Fetch failure yields <see cref="ReturnToDefaultPlan.AnalysisFailed"/>.
    /// PR refresh failure (<see cref="ReturnToDefaultRepositoryPlan.PullRequestStateUnknown"/>) for a repository whose return could lose commits yields a plan with <see cref="ReturnToDefaultPlan.PullRequestRefreshFailed"/> and
    /// <see cref="ReturnToDefaultPlan.CanProceedAutomatically"/> false (does not invent merged/closed).
    /// </summary>
    Task<ReturnToDefaultPlan> AnalyzeReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Executes Return to Default for the given repositories with explicit options.
    /// Continues after per-repository failures and reports them via <see cref="OperationResult.RepoErrors"/>.
    /// </summary>
    Task<OperationResult> ExecuteReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        ReturnToDefaultOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Unattended Return to Default: analyze, require automatic eligibility, then execute with
    /// documented unattended options (delete remote when upstream exists, force-delete local when GitHub answered, do not close PRs).
    /// Aborts the batch on the first blocking condition or execution failure.
    /// </summary>
    Task<UnattendedReturnToDefaultResult> ReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Unattended Return to Default for a bulk follow-up. Each distinct repository is planned and executed
    /// on its own, bounded by the workspace parallel limit. One repository's blocker or failure does not
    /// stop the others. Workspace recompute and broadcast run once after every admitted mutation has settled.
    /// </summary>
    Task<UnattendedReturnToDefaultBatchResult> ReturnToDefaultBatchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    Task<OperationResult> PullAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Pulls one repository with a merge as <see cref="PullAsync"/> does, and never pushes: local commits stay local
    /// (the AI agent's <c>gm_workspace_refresh</c> with <c>pull</c>). A merge conflict is reported as the Pull button reports it.
    /// </summary>
    Task<OperationResult> PullWithoutPushAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Pulls every checkout of the context that is behind its remote branch, one after another, each on the branch it is
    /// on; never pushes. The caller fetches first and passes what failed. A read-only repository is only fast-forwarded and
    /// a checkout on a tag is left out. One failed pull does not stop the next, and the derived state is recomputed once
    /// at the end. Cancellation is reported per repository and not thrown.
    /// </summary>
    Task<PullBehindResult> PullBehindAsync(PullBehindRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);

    Task<OperationResult> PullLevelAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    Task<OperationResult> UndoPushAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        bool keepChanges,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    Task<OperationResult> QuickFetchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int>? repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);
}
