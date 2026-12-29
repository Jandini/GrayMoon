using System.Threading.Channels;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.App.Services.Orchestration;

/// <summary>
/// The update lane of <see cref="UpdateAndPushOrchestrator"/>. Implemented by <see cref="DependencyUpdateOrchestrator"/>;
/// the interface exists so the pipeline wiring (hand-off order, failure settling) can be tested with fake lanes.
/// </summary>
public interface IDependencyUpdateLane
{
    Task<DependencyUpdateRunResult> RunAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress,
        Action<int, string> onRepoError,
        Action<int, string> onLevelError,
        Action? onAppSideComplete = null,
        IReadOnlySet<int>? repoIdsToUpdate = null,
        string? commitMessage = null,
        bool includeDepsInCommitMessage = true,
        int? maxLevel = null,
        string? runId = null,
        Func<DependencyLevelCompletion, Task>? onLevelCompleted = null,
        IReadOnlySet<int>? onlyRepositoryIds = null);

    /// <summary>
    /// The result of a run that the level hand-off stopped, so <see cref="RunAsync"/> could not return one: no failure, and
    /// what the run left out. <paramref name="maxLevel"/> is that of the run.
    /// </summary>
    Task<DependencyUpdateRunResult> DescribeStoppedRunAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int? maxLevel,
        string? runId,
        CancellationToken cancellationToken);
}

/// <summary>
/// The push lane of <see cref="UpdateAndPushOrchestrator"/>. Implemented by <see cref="WorkspacePushService"/>; see
/// <see cref="IDependencyUpdateLane"/> for why it is an interface.
/// </summary>
public interface IPushLane
{
    Task<bool> CanRunPushLaneAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int? maxLevel,
        CancellationToken cancellationToken);

    /// <param name="onLevelPushed">Called once a level's push returned, with the level and the ids of the repositories that were pushed (not the ones that failed): they are on the remote whatever happens next.</param>
    /// <param name="onSkipped">Called once, before the first level, with the repositories the policy leaves out of the push (read only, on a tag), so the run can name them.</param>
    Task<int> RunPushLaneAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        ChannelReader<DependencyLevelCompletion> completedLevels,
        IProgress<OperationProgress>? progress = null,
        Action<int, string>? onRepoError = null,
        Action<int, string>? onLevelError = null,
        bool restorePackages = true,
        string? runId = null,
        CancellationToken cancellationToken = default,
        Action<IReadOnlyList<RepositorySkip>>? onSkipped = null,
        Action<int, IReadOnlyList<int>>? onLevelPushed = null);
}
