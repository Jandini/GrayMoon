using GrayMoon.App.Models;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.App.Services.Application;

public sealed class WorkspaceUpdateOperations(
    WorkspaceUpdateHandler updateHandler,
    UpdateAndPushOrchestrator updateAndPushOrchestrator,
    WorkspaceGitService workspaceGitService,
    WorkspaceOperationOutcomeStore outcomes,
    IWorkspaceRepositoryOperationPolicy operationPolicy) : IWorkspaceUpdateOperations
{
    public Task<(IReadOnlyList<SyncDependenciesRepoPayload> Payload, bool IsMultiLevel)> GetUpdatePlanAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? repositoryIds = null,
        CancellationToken cancellationToken = default)
        => workspaceGitService.GetUpdatePlanAsync(workspaceId, contextId, repositoryIds, cancellationToken);

    public async Task<DependencyUpdateRunResult> UpdateAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress,
        Action<int, string> setRepositoryError,
        Action<int, string> setLevelError,
        IReadOnlySet<int>? repoIdsToUpdate = null,
        string? commitMessage = null,
        bool includeDepsInCommitMessage = true,
        int? maxLevel = null,
        string? runId = null)
    {
        var recorder = outcomes.Begin(workspaceId, contextId, "Update", runId);
        if (await RefuseWhileNeedsRepairAsync(contextId, recorder, setLevelError, cancellationToken))
            return DependencyUpdateRunResult.Failed();

        return await updateHandler.RunUpdateAsync(
            workspaceId,
            contextId,
            cancellationToken,
            progress,
            (repoId, message) => { recorder.Repository(repoId, message); setRepositoryError(repoId, message); },
            (level, message) => { recorder.Level(level, message); setLevelError(level, message); },
            repoIdsToUpdate: repoIdsToUpdate,
            commitMessage: commitMessage,
            includeDepsInCommitMessage: includeDepsInCommitMessage,
            maxLevel: maxLevel,
            runId: runId);
    }

    public async Task<UpdateAndPushResult> UpdateAndPushAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        Action<OperationProgress> reportOverlay,
        Action<int, string> setRepositoryError,
        Action<int, string> setLevelError,
        string? commitMessage = null,
        bool includeDepsInCommitMessage = true,
        int? maxLevel = null,
        bool restorePackages = true,
        string? runId = null,
        Action<UpdateAndPushLevelProgress>? onLevel = null)
    {
        var recorder = outcomes.Begin(workspaceId, contextId, "Update and Push", runId);
        // Pipelined: the run ends here, there is no sequential one to do instead.
        if (await RefuseWhileNeedsRepairAsync(contextId, recorder, setLevelError, cancellationToken))
            return new UpdateAndPushResult(true, DependencyUpdateRunResult.Failed(), null);

        return await updateAndPushOrchestrator.RunAsync(
            workspaceId,
            contextId,
            cancellationToken,
            reportOverlay,
            (repoId, message) => { recorder.Repository(repoId, message); setRepositoryError(repoId, message); },
            (level, message) => { recorder.Level(level, message); setLevelError(level, message); },
            commitMessage,
            includeDepsInCommitMessage,
            maxLevel,
            restorePackages,
            runId,
            onLevel);
    }

    public Task<int> RestorePackagesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => workspaceGitService.RestoreAllWorkspacePackagesAsync(workspaceId, contextId, progress.ToMessageAction(), cancellationToken);

    public Task<int> RestoreSyncedPackagesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int> syncedRepoIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => workspaceGitService.RestoreSyncedWorkspacePackagesAsync(
            workspaceId,
            contextId,
            syncedRepoIds,
            progress.ToMessageAction(),
            cancellationToken);

    /// <summary>
    /// A member of the Feature that lost its worktree can hold work and versions the others use, so nothing of the Feature is
    /// updated without it. True when the run was refused and the reason was reported.
    /// </summary>
    private async Task<bool> RefuseWhileNeedsRepairAsync(
        WorkspaceFeatureContextId contextId, WorkspaceOperationOutcomeStore.Recorder recorder, Action<int, string> setLevelError, CancellationToken cancellationToken)
    {
        if (await operationPolicy.GetPublishingRefusalAsync(contextId, cancellationToken) is not { } refusal)
            return false;
        recorder.Level(0, refusal);
        setLevelError(0, refusal);
        return true;
    }

    public async Task UpdateSingleRepositoryAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        Action<string>? onProgressMessage = null,
        Action<int, string>? onRepoError = null,
        CancellationToken cancellationToken = default)
    {
        if (await operationPolicy.GetPublishingRefusalAsync(contextId, cancellationToken) is { } refusal)
        {
            (onRepoError ?? throw new InvalidOperationException(refusal))(repositoryId, refusal);
            return;
        }

        await workspaceGitService.RunUpdateSingleRepositoryAsync(
            workspaceId,
            contextId,
            repositoryId,
            onProgressMessage: onProgressMessage,
            onRepoError: onRepoError,
            cancellationToken: cancellationToken);
    }

    public Task RecomputeAndBroadcastWorkspaceSyncedAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default)
        => workspaceGitService.RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);
}
