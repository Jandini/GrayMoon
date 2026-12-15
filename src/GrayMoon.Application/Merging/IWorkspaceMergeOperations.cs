using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.Application.Merging;

/// <summary>
/// The dependency-aware merge workflow (design 12.3): merges the pull requests of a context wave by wave in
/// dependency order. After a wave it refreshes the context (the merged producers then use the version at the default
/// branch tip) and runs Update and Push, so the consumers' pull requests carry the merged versions before they merge.
/// Every merge is checked again just before it (live head equal to the context's pushed head, a clean mergeable state)
/// and sends the expected head to the provider. Nothing is bypassed.
/// <para>
/// In a Feature nothing is deleted; the finished Feature is removed afterwards. In the Workspace context (the main
/// checkouts) a merged producer's version is only known once its checkout is on the default branch, so every merged
/// repository returns to the default branch right after its wave, and when nothing is left to merge every other
/// repository still on the merged branch returns too. A return runs only where no commit can be lost (the rules of
/// Return to Default for AI agents); anything else stops the run for a person.
/// </para>
/// <para>
/// A repository with commits beyond its default branch on the merged branch but no open pull request would end the
/// run with its default branch on old versions, so it is <see cref="MergeTargetState.NeedsPullRequest"/>: a plan
/// with one cannot be authorized, and a run that meets one (Update and Push gave it a dependency commit) stops.
/// </para>
/// </summary>
public interface IWorkspaceMergeOperations
{
    /// <summary>Read only: the Feature's repositories with their wave, pull request and pushed head, and what blocks them.</summary>
    Task<MergePlan> PlanAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the workflow. The caller holds the Workspace's structural lock and an authorization; the run asks
    /// <see cref="MergeRun.CheckAuthorization"/> before every merge and stops when it answers a reason.
    /// </summary>
    Task<MergeRunResult> RunAsync(MergeRun run, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
}

public enum MergeTargetState
{
    /// <summary>An open pull request, pushed, waiting for its wave.</summary>
    Pending,

    /// <summary>Its pull request is merged.</summary>
    Merged,

    /// <summary>Nothing to merge (no open pull request, or read only).</summary>
    NoWork,

    /// <summary>An open pull request the workflow cannot merge as it is; the reason says why.</summary>
    Blocked,

    /// <summary>
    /// Commits beyond the default branch on the merged branch and no open pull request: they would never reach the
    /// default branch. A person opens a pull request and plans again.
    /// </summary>
    NeedsPullRequest,
}

public sealed record MergeTarget(
    int RepositoryId,
    string RepositoryName,
    int? Level,
    int? PullRequestNumber,
    string? HeadCommit,
    MergeTargetState State,
    string? Reason = null,
    string? Branch = null,
    string? DefaultBranch = null,
    int UncommittedChanges = 0);

/// <param name="IsWorkspaceContext">The main checkouts: merged repositories return to the default branch.</param>
public sealed record MergePlan(string? Refusal, IReadOnlyList<MergeTarget> Targets, bool IsWorkspaceContext = false)
{
    /// <summary>True when the plan can start: a pull request to merge, and no repository that needs one first.</summary>
    public bool CanRun => Refusal is null
        && Targets.Any(t => t.State == MergeTargetState.Pending)
        && !Targets.Any(t => t.State == MergeTargetState.NeedsPullRequest)
        && Uncommitted.Count == 0;

    /// <summary>
    /// Repositories on a merged branch with uncommitted changes (staged, changed or in conflict). The run commits,
    /// pushes and switches their branch, so a person decides what happens to the changes before it starts.
    /// </summary>
    public IReadOnlyList<MergeTarget> Uncommitted => Targets.Where(t => t.UncommittedChanges > 0).ToList();
}

/// <param name="RepositoryIds">The frozen scope: only these repositories' pull requests are merged.</param>
/// <param name="ReturnToDefault">Workspace context: after each level merges, its repositories return to the default branch
/// as the merge dialog's Return To Default does (local branch deleted, the remote one too after a merged pull request).
/// False merges one level only. A Feature is never returned.</param>
/// <param name="CheckAuthorization">Null while the authorization is still active, else the reason it is not.</param>
public sealed record MergeRun(
    int WorkspaceId,
    WorkspaceFeatureContextId ContextId,
    IReadOnlySet<int> RepositoryIds,
    MergeMethod Method,
    int MaxWaves,
    bool ReturnToDefault,
    Func<CancellationToken, Task<string?>> CheckAuthorization);

public sealed record MergeRunResult(
    OperationOutcomeStatus Status,
    string Summary,
    IReadOnlyList<OperationTargetResult> Targets,
    int Waves);
