using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.Application.Integration;

/// <summary>
/// The dependency-aware integration workflow (design 12.3): merges a Feature's pull requests wave by wave in
/// dependency order. After a wave it refreshes the context (the merged producers then use the version at the default
/// branch tip) and runs Update and Push, so the consumers' pull requests carry the merged versions before they merge.
/// Every merge is checked again just before it (live head equal to the context's pushed head, a clean mergeable state)
/// and sends the expected head to the provider. Nothing is bypassed and nothing is deleted. A Feature context only:
/// the Workspace context has no safe path to a merged producer's version without a checkout change.
/// </summary>
public interface IWorkspaceIntegrationOperations
{
    /// <summary>Read only: the Feature's repositories with their wave, pull request and pushed head, and what blocks them.</summary>
    Task<IntegrationPlan> PlanAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the workflow. The caller holds the Workspace's structural lock and an authorization; the run asks
    /// <see cref="IntegrationRun.CheckAuthorization"/> before every merge and stops when it answers a reason.
    /// </summary>
    Task<IntegrationRunResult> RunAsync(IntegrationRun run, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
}

public enum IntegrationTargetState
{
    /// <summary>An open pull request, pushed, waiting for its wave.</summary>
    Pending,

    /// <summary>Its pull request is merged.</summary>
    Merged,

    /// <summary>Nothing to merge (no open pull request, or read only).</summary>
    NoWork,

    /// <summary>An open pull request the workflow cannot merge as it is; the reason says why.</summary>
    Blocked,
}

public sealed record IntegrationTarget(
    int RepositoryId,
    string RepositoryName,
    int? Level,
    int? PullRequestNumber,
    string? HeadCommit,
    IntegrationTargetState State,
    string? Reason = null);

public sealed record IntegrationPlan(string? Refusal, IReadOnlyList<IntegrationTarget> Targets)
{
    /// <summary>True when the plan can start: a Feature with at least one pull request to merge.</summary>
    public bool CanRun => Refusal is null && Targets.Any(t => t.State == IntegrationTargetState.Pending);
}

/// <param name="RepositoryIds">The frozen scope: only these repositories' pull requests are merged.</param>
/// <param name="CheckAuthorization">Null while the authorization is still active, else the reason it is not.</param>
public sealed record IntegrationRun(
    int WorkspaceId,
    WorkspaceFeatureContextId ContextId,
    IReadOnlySet<int> RepositoryIds,
    MergeMethod Method,
    int MaxWaves,
    Func<CancellationToken, Task<string?>> CheckAuthorization);

public sealed record IntegrationRunResult(
    OperationOutcomeStatus Status,
    string Summary,
    IReadOnlyList<OperationTargetResult> Targets,
    int Waves);
