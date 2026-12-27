using GrayMoon.Application.Features;
using GrayMoon.Abstractions.Exceptions;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private Task SyncAsync()
    {
        if (workspace == null || !HasRepositories || IsJobRunning) return Task.CompletedTask;
        var skipDependencyLevelPersistence = !string.IsNullOrEmpty(PageErrorText);
        return RunSyncJobAsync(null, "Synchronizing...", skipDependencyLevelPersistence);
    }

    private Task SyncLevelAsync(List<int> repositoryIds)
    {
        if (workspace == null || repositoryIds == null || repositoryIds.Count == 0 || IsJobRunning) return Task.CompletedTask;
        var label = $"Synchronizing {repositoryIds.Count} {(repositoryIds.Count == 1 ? "repository" : "repositories")}...";
        return RunSyncJobAsync(repositoryIds, label, skipDependencyLevelPersistence: true);
    }

    private Task SyncSingleRepoAsync(int repositoryId)
    {
        if (workspace == null || !HasRepositories || IsJobRunning) return Task.CompletedTask;
        return RunSyncJobAsync(new[] { repositoryId }, "Synchronizing repository...", skipDependencyLevelPersistence: true);
    }

    private void ShowConfirmSyncLevel(List<int> repositoryIds)
    {
        var filtered = repositoryIds.Where(id => IsRepoAllowed(id, RepositoryOperation.SyncLevel)).ToList();
        if (filtered.Count == 0)
        {
            ToastService.Show("All repositories in this level are on tags; checkout a branch first.");
            return;
        }
        const int confirmThreshold = 10;
        if (filtered.Count < confirmThreshold)
            _ = SyncLevelAsync(filtered);
        else
            ShowConfirm($"Do you want to sync {filtered.Count} repositories in this level?", () => SyncLevelAsync(filtered));
    }

    private Task FetchLevelAsync(int? levelKey) => ForLevelAsync(levelKey, FetchForIdsAsync);

    /// <summary>Header-menu "Fetch Repositories" over an explicit repository id set.</summary>
    private Task FetchForIdsAsync(IReadOnlyList<int> repositoryIds)
    {
        if (workspace == null || IsJobRunning) return Task.CompletedTask;
        var repoIds = repositoryIds.ToList();
        if (repoIds.Count == 0) return Task.CompletedTask;
        var label = $"Fetching {repoIds.Count} {(repoIds.Count == 1 ? "repository" : "repositories")}...";
        var jobContextId = RequireSelectedContextId();
        StartContextPageJob(label, OperationDescriptors.RepositoriesFetch, jobContextId, async (job, ct) =>
        {
            var result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(
                svc => svc.QuickFetchAsync(
                    WorkspaceId, jobContextId,
                    repoIds,
                    job.ToOperationProgress(),
                    ct),
                ct);
            SafeInvoke(() => ApplyFetchResult(jobContextId, result, repoIds));
        }, new PageJobOptions
        {
            CancelToast = "Fetch cancelled.",
            OnError = ex =>
            {
                Logger.LogError(ex, "Fetch failed for a dependency level in workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => SetPageError(jobContextId, "Fetch failed. Check the logs for details."));
            }
        });
        return Task.CompletedTask;
    }

    private Task QuickFetchAsync()
    {
        if (workspace == null || !HasRepositories || IsJobRunning) return Task.CompletedTask;
        if (WorkerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;

        var jobContextGeneration = _contextGeneration;
        var jobContextId = RequireSelectedContextId();
        // Fetch locks only the selected context: a Fetch or a person's work in another context runs beside it.
        StartContextJob("Fetching commits...", OperationDescriptors.RepositoriesFetch, jobContextId, async (job, ct) =>
        {
            try
            {
                var result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(
                    svc => svc.QuickFetchAsync(
                        WorkspaceId, jobContextId,
                        repositoryIds: null,
                        job.ToOperationProgress(),
                        ct),
                    ct);

                await InvokeAsync(async () =>
                {
                    if (_disposed) return;
                    var isShown = jobContextGeneration == _contextGeneration;
                    ApplyFetchResult(jobContextId, result, isShown ? _linkByRepoId.Keys : []);
                    if (!isShown)
                        return;
                    await ReloadWorkspaceDataFromFreshScopeAsync();
                    if (jobContextGeneration != _contextGeneration)
                        return;
                    ApplySyncStateFromLoadedItems();
                    StateHasChanged();
                });
            }
            catch (OperationCanceledException)
            {
                if (jobContextGeneration == _contextGeneration)
                    await ReloadWorkspaceDataAfterCancelAsync();
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Quick Fetch failed for workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => SetPageError(jobContextId, "Fetch failed. Check the logs for details."));
                throw;
            }
        });
        return Task.CompletedTask;
    }

    private void ApplyFetchResult(WorkspaceFeatureContextId jobContextId, OperationResult result, IEnumerable<int>? attemptedRepoIds)
    {
        if (result.RepoErrors is { Count: > 0 })
            ApplyRepositoryErrors(jobContextId, result.RepoErrors);

        if (attemptedRepoIds != null)
        {
            foreach (var id in attemptedRepoIds)
            {
                if (result.RepoErrors is null || !result.RepoErrors.ContainsKey(id))
                    ClearRepositoryError(jobContextId, id);
            }
        }

        if (result.RepoErrors is not { Count: > 0 }
            && !result.Success
            && !string.IsNullOrWhiteSpace(result.Error))
        {
            SetPageError(jobContextId, result.Error);
        }
    }

    private Task RunSyncJobAsync(IReadOnlyList<int>? repositoryIds, string jobLabel, bool skipDependencyLevelPersistence)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;

        var jobContextGeneration = _contextGeneration;
        var jobContextId = RequireSelectedContextId();
        StartStructuralJob(jobLabel, jobContextId, async (job, ct) =>
        {
            try
            {
                var repoGitInfos = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, IReadOnlyDictionary<int, RepoGitVersionInfo>>(
                    svc => svc.SyncAsync(
                        WorkspaceId, jobContextId,
                        repositoryIds,
                        skipDependencyLevelPersistence,
                        cancellationToken: ct,
                        progress: job.ToOperationProgress(),
                        updateRepoGitInfo: (repoId, info) => SafeInvoke(() =>
                        {
                            // Context switched while this job was running — don't clobber the new grid.
                            if (jobContextGeneration != _contextGeneration)
                                return;
                            if (info.FatalSyncFailure)
                                return;
                            if (_linkByRepoId.TryGetValue(repoId, out var wr))
                            {
                                wr.GitVersion = info.Version == "-" ? null : info.Version;
                                wr.BranchName = info.Branch == "-" ? null : info.Branch;
                                wr.Projects = info.Projects;
                                wr.OutgoingCommits = info.OutgoingCommits;
                                wr.IncomingCommits = info.IncomingCommits;
                            }
                        }),
                        // Runs on the job thread: the dictionary is read by the markup, so write it on the dispatcher.
                        setRepoSyncStatus: (repoId, status) => SafeInvoke(() =>
                        {
                            if (jobContextGeneration != _contextGeneration)
                                return;
                            repoSyncStatus[repoId] = status;
                        })));

                await InvokeAsync(async () =>
                {
                    if (_disposed) return;
                    foreach (var (repoId, info) in repoGitInfos)
                        ErrorsOf(jobContextId).ApplySync(repoId, info);
                    if (jobContextGeneration != _contextGeneration)
                        return;
                    await ReloadWorkspaceDataFromFreshScopeAsync();
                    // The sync may have added repositories from the Workspace definition, or found it changed.
                    InvalidateManifestDriftDetails();
                    if (jobContextGeneration != _contextGeneration)
                        return;
                    ApplySyncStateFromLoadedItems();
                    StateHasChanged();
                });
            }
            catch (OperationCanceledException)
            {
                if (jobContextGeneration == _contextGeneration)
                    await ReloadWorkspaceDataAfterCancelAsync();
                throw;
            }
            catch (WorkerNotConnectedException ex)
            {
                // The Worker went away during the sync: the Worker card says so, not a page strip.
                Logger.LogError(ex, "Sync failed for workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => WorkerNotice.RefuseIfUnavailable());
                throw;
            }
            catch (ConnectorHealthException ex)
            {
                Logger.LogError(ex, "Sync failed for workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => SetPageError(jobContextId, $"Sync failed. {ex.Message}"));
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Sync failed for workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => SetPageError(jobContextId, "Sync failed. An unexpected error occurred. Check the logs for details."));
                throw;
            }
        });
        return Task.CompletedTask;
    }
}
