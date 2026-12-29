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
/// In a Feature the merges delete nothing; when nothing is left to merge, a run with
/// <see cref="MergeRun.RemoveFeature"/> removes the finished Feature, only when nothing can be lost. In the Workspace context (the main
/// checkouts) a merged producer's version is only known once its checkout is on the default branch, so every merged
/// repository returns to the default branch right after its wave, and when nothing is left to merge every other
/// repository still on the merged branch returns too. Before each wave's Update and Push, the repositories at or
/// below its level that are still on the branch with nothing to merge (<see cref="MergeTarget.ReturnsToDefault"/>)
/// return first, so the level never pins a branch version of a producer. With no open pull request at all the plan
/// is a return to the default branch, lowest level first. A return runs only where no commit can be lost (the rules
/// of Return to Default for AI agents); anything else stops the run for a person.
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

    /// <summary>
    /// Read only: the whole wrap of a context (<see cref="WrapPlan"/>), what GrayMoon would do from the stored state, or
    /// why it cannot be authorized. The caller passes only the context.
    /// </summary>
    Task<WrapPlan> PlanWrapAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>
    /// Changes nothing in the Feature: whether a Feature with nothing left to merge can be removed without losing work
    /// (<see cref="LeftoverFeaturePlan"/>). It reads the Remove dialog's review, which also refreshes the pull requests.
    /// </summary>
    Task<LeftoverFeaturePlan> PlanLeftoverRemovalAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>
    /// Read only: the merge method of each pull request of a plan. With <paramref name="requested"/> every repository must
    /// allow it; without it each gets its own default, the one the merge dialog preselects.
    /// </summary>
    Task<MergeMethodPlan> PlanMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodTarget> targets, MergeMethod? requested, CancellationToken cancellationToken);
}

/// <param name="Error">Why the review could not be read; null when it was.</param>
/// <param name="Risks">The repositories the removal could lose work of; empty when the Feature can be removed.</param>
/// <param name="DeletesRemoteBranches">Some Feature branch was pushed, so the removal deletes the branches on the remote too.</param>
public sealed record LeftoverFeaturePlan(string? Error, IReadOnlyList<LeftoverFeatureRisk> Risks, bool DeletesRemoteBranches)
{
    public bool CanRemove => Error is null && Risks.Count == 0;

    /// <summary>Every kind of risk of every repository together.</summary>
    public FeatureRemovalRiskKinds Kinds => Risks.Aggregate(FeatureRemovalRiskKinds.None, (all, r) => all | r.Kinds);

    /// <summary>Every risk is one that can be different when it is read again, so removing the Feature later can work.</summary>
    public bool RisksCanPass => Kinds == FeatureRemovalRiskKinds.CanPass;

    /// <summary>"example-core: 2 unpushed commits, uncommitted changes; example-web: worktree locked".</summary>
    public string RiskText => string.Join("; ", Risks.Select(r => $"{r.RepositoryName}: {string.Join(", ", r.Risks)}"));
}

public sealed record LeftoverFeatureRisk(string RepositoryName, IReadOnlyList<string> Risks, FeatureRemovalRiskKinds Kinds)
{
    /// <summary>The uncommitted changes the review read; null when it could not name them.</summary>
    public UncommittedChanges? Changes { get; init; }
}

/// <summary>What the risks of a repository ask for: work that is simply not merged yet has a next step, the rest is a person's decision.</summary>
[Flags]
public enum FeatureRemovalRiskKinds
{
    None = 0,

    /// <summary>Uncommitted changes, conflicts or an unfinished merge, rebase, revert or bisect.</summary>
    Uncommitted = 1,

    /// <summary>Commits of the Feature without an open pull request.</summary>
    NeedsPullRequest = 2,

    /// <summary>An open pull request whose branch still has to be pushed.</summary>
    PullRequestOpen = 4,

    /// <summary>Anything else.</summary>
    Other = 8,

    /// <summary>Something that was not known: GitHub did not answer, a status could not be read, commits could not be counted.</summary>
    CanPass = 16,

    /// <summary>With <see cref="Uncommitted"/>: a commit is not the next step (conflicts, or a repository without a Feature branch).</summary>
    NotToCommit = 32,
}

/// <summary>A run that merges nothing and only removes a leftover Feature, as the person authorized it.</summary>
/// <param name="DeleteRemoteBranches">What the person read: the pushed Feature branches are deleted on the remote, or no branch is.</param>
public sealed record LeftoverFeatureRemoval(bool DeleteRemoteBranches);

/// <summary>A pull request to merge: open (its number), or not opened yet (the base branch it will merge into).</summary>
public sealed record MergeMethodTarget(int RepositoryId, string RepositoryName, int? PullRequestNumber, string? BaseBranch = null);

/// <param name="Methods">The method per repository; only complete when <see cref="NotAllowed"/> and <see cref="Unknown"/> are empty.</param>
/// <param name="NotAllowed">Repositories that forbid the requested method (or every method), with the ones they allow.</param>
/// <param name="Unknown">Repositories GitHub did not answer for: their allowed methods are not known.</param>
/// <param name="RulesUnread">Repositories whose rulesets could not be read; their method comes from the repository's own switches.</param>
public sealed record MergeMethodPlan(
    IReadOnlyDictionary<int, MergeMethod> Methods,
    IReadOnlyList<MergeMethodRefusal> NotAllowed,
    IReadOnlyList<string> Unknown,
    IReadOnlyList<string> RulesUnread);

public sealed record MergeMethodRefusal(string RepositoryName, IReadOnlyList<MergeMethod> Allowed);

/// <summary>
/// "Wrap the Workspace up": everything left to take a context's work home, under one authorization given before
/// anything runs. The main checkouts: open the missing pull requests (text by GrayMoon's pinned AI provider), the merge
/// run with Return To Default, and every repository ends on its default branch. A Feature: the same pull requests and
/// merge run into each repository's base branch; after each wave the main checkouts on that base are pulled, so the
/// merged producers' versions can be read from the base tip; at the end the main checkouts' Update and Push when a base
/// is not the default branch; and last the Feature is removed, only when nothing can be lost.
/// </summary>
/// <param name="Refusal">Why the plan cannot be authorized; null when it can.</param>
/// <param name="PullRequestsToOpen">Opened at the start of the run, each to the base GrayMoon resolves.</param>
/// <param name="BaseCheckouts">A Feature: the main checkouts pulled after their repository's pull request merged.</param>
/// <param name="UpdatesWorkspace">A Feature with a base other than the default branch: Update and Push of the main
/// checkouts on that base at the end, so the base uses the merged packages.</param>
/// <param name="RemovesFeature">A Feature: removed last, when its removal cannot lose anything.</param>
public sealed record WrapPlan(
    string? Refusal,
    MergePlan Merge,
    IReadOnlyList<WrapPullRequest> PullRequestsToOpen,
    IReadOnlyList<WrapBaseCheckout> BaseCheckouts,
    bool UpdatesWorkspace,
    bool RemovesFeature)
{
    /// <summary>The repositories whose pull requests the run merges: the open ones and the ones it opens.</summary>
    public IReadOnlyList<int> Scope =>
    [
        .. Merge.Targets.Where(t => t.State is MergeTargetState.Pending or MergeTargetState.Blocked).Select(t => t.RepositoryId)
            .Union(PullRequestsToOpen.Select(p => p.RepositoryId)).Order(),
    ];
}

public sealed record WrapPullRequest(int RepositoryId, string RepositoryName, int? Level, string HeadBranch, string BaseBranch);

/// <summary>A main checkout on <paramref name="BaseBranch"/>, pulled after the Feature's pull request of its repository merged.</summary>
public sealed record WrapBaseCheckout(int RepositoryId, string RepositoryName, string BaseBranch, bool IsDefaultBranch);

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

/// <param name="ReturnsToDefault">
/// The main checkouts only: on the merged branch with nothing to merge and safe to return (no pull request and no
/// commits beyond the default branch, or its pull request merged; not read only). It returns to the default branch
/// before the Update and Push of the first wave at or above its level, or at the end of the run.
/// </param>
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
    int UncommittedChanges = 0,
    bool ReturnsToDefault = false)
{
    /// <summary>The first uncommitted paths, for a refusal that names them.</summary>
    public IReadOnlyList<string> UncommittedPaths { get; init; } = [];
}

/// <param name="IsWorkspaceContext">The main checkouts: merged repositories return to the default branch.</param>
public sealed record MergePlan(string? Refusal, IReadOnlyList<MergeTarget> Targets, bool IsWorkspaceContext = false)
{
    /// <summary>The code of <see cref="Refusal"/> for a caller that reads data (<see cref="GrayMoon.Application.Features.RepositoryNotInFeatureException.NeedsRepairCode"/>), or null when it has none.</summary>
    public string? RefusalCode { get; init; }

    /// <summary>
    /// True when the plan can start: a pull request to merge (or, in the main checkouts, a repository to return to the
    /// default branch), and no repository that needs a pull request first.
    /// </summary>
    public bool CanRun => Refusal is null
        && (HasPullRequestsToMerge || IsWorkspaceContext && Targets.Any(t => t.ReturnsToDefault))
        && !Targets.Any(t => t.State == MergeTargetState.NeedsPullRequest)
        && Uncommitted.Count == 0;

    /// <summary>At least one open pull request to merge; false for a plan that only returns repositories to the default branch.</summary>
    public bool HasPullRequestsToMerge => Targets.Any(t => t.State == MergeTargetState.Pending);

    /// <summary>
    /// The branches the plan treats as merged: those of the repositories with a pull request or, in the main checkouts
    /// without any, the branches its writable repositories are on other than their default branch.
    /// </summary>
    public IReadOnlySet<string> Branches { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// False in a Workspace without a dependency graph (the Basic profile): no repository has a level, no package of one
    /// is used by another, so the order of the merges cannot matter. Every pull request is then in one wave
    /// (<see cref="SingleWave"/>), and no Update and Push runs before it.
    /// </summary>
    public bool UsesDependencyLevels { get; init; } = true;

    /// <summary>The wave of a Workspace without dependency levels.</summary>
    public const int SingleWave = 1;

    /// <summary>The wave <paramref name="target"/> merges in: its dependency level, or <see cref="SingleWave"/> without levels.</summary>
    public int? WaveOf(MergeTarget target) => UsesDependencyLevels ? target.Level : SingleWave;

    /// <summary>
    /// Repositories on a merged branch with uncommitted changes (staged, changed or in conflict). The run commits,
    /// pushes and switches their branch, so a person decides what happens to the changes before it starts.
    /// </summary>
    public IReadOnlyList<MergeTarget> Uncommitted => Targets.Where(t => t.UncommittedChanges > 0).ToList();
}

/// <param name="RepositoryIds">The frozen scope: only these repositories' pull requests are merged.</param>
/// <param name="Methods">The merge method of each repository in scope, fixed by the plan the person authorized.</param>
/// <param name="ReturnToDefault">Workspace context: after each level merges, its repositories return to the default branch
/// as the merge dialog's Return To Default does (local branch deleted, the remote one too after a merged pull request).
/// False merges one level only. A Feature is never returned.</param>
/// <param name="CheckAuthorization">Null while the authorization is still active, else the reason it is not.</param>
/// <param name="Wrap">The whole wrap (<see cref="WrapPlan"/>): open the missing pull requests first, in a Feature pull
/// the main checkouts on the base after each wave, and the follow-up at the end.</param>
/// <param name="RemoveFeature">A Feature: when nothing is left to merge, it is removed last, only when nothing can be lost.
/// A wrap does this without it. Never set for a run that leaves pull requests open.</param>
/// <param name="Leftover">A Feature with nothing left to merge: the run is only its removal, after its risks are read again.</param>
public sealed record MergeRun(
    int WorkspaceId,
    WorkspaceFeatureContextId ContextId,
    IReadOnlySet<int> RepositoryIds,
    IReadOnlyDictionary<int, MergeMethod> Methods,
    int MaxWaves,
    bool ReturnToDefault,
    Func<CancellationToken, Task<string?>> CheckAuthorization,
    bool Wrap = false,
    bool RemoveFeature = false,
    LeftoverFeatureRemoval? Leftover = null);

public sealed record MergeRunResult(
    OperationOutcomeStatus Status,
    string Summary,
    IReadOnlyList<OperationTargetResult> Targets,
    int Waves);
