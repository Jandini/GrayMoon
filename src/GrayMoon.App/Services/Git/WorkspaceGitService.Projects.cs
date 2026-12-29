using GrayMoon.App.Services.Features;
using GrayMoon.Application.Repositories.Policy;
using System.Collections.Concurrent;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Exceptions;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Git;

public sealed partial class WorkspaceGitService
{
    /// <summary>Refreshes project and package reference data from .csproj files on disk (no git). Merges into WorkspaceProjects and ProjectDependencies. When <paramref name="repositoryIds"/> is set, only those repos are refreshed.</summary>
    public async Task RefreshWorkspaceProjectsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        Action<int, int, int>? onProgress = null,
        Action<int, string>? onRepoError = null,
        IReadOnlySet<int>? repositoryIds = null,
        CancellationToken cancellationToken = default)
    {
        if (!await DiscoversDotNetProjectsAsync(workspaceId, cancellationToken))
            return;

        if (!_workerBridge.IsWorkerConnected)
            throw new InvalidOperationException("Worker not connected. Start the GrayMoon Worker to refresh projects.");

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            throw new InvalidOperationException($"Workspace {workspaceId} not found.");

        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(_dbContext, contextId, cancellationToken);
        var repos = workspace.Repositories
            .Select(link => link.Repository)
            .Where(r => r != null && memberIds.Contains(r.RepositoryId))
            .Cast<Repository>()
            .ToList();

        if (repositoryIds != null && repositoryIds.Count > 0)
            repos = repos.Where(r => repositoryIds.Contains(r.RepositoryId)).ToList();

        var skippedIds = await GetSkippedRepositoryIdsAsync(
            workspaceId, contextId, RepositoryOperation.RefreshProjects, RepositorySubjectSource.Context, cancellationToken);
        if (skippedIds.Count > 0)
            repos = repos.Where(r => !skippedIds.Contains(r.RepositoryId)).ToList();

        if (repos.Count == 0)
        {
            _logger.LogInformation("RefreshWorkspaceProjects: no repositories for workspace {WorkspaceName}", workspace.Name);
            return;
        }

        _logger.LogInformation("RefreshWorkspaceProjects: Workspace={WorkspaceName}, RepoCount={RepoCount}", workspace.Name, repos.Count);

        var completedCount = 0;
        var totalCount = repos.Count;
        using var semaphore = new SemaphoreSlim(_maxConcurrent);
        var workerArgs = await ResolveWorkerPathArgsAsync(workspace.WorkspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var capabilities = await ResolveRepositoryOperationCapabilitiesAsync(workspaceId, cancellationToken);

        var syncResults = await Task.WhenAll(repos.Select(async repo =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var args = new { workspaceName = workspaceFolderName, repositoryName = repo.RepositoryName, workspaceRoot, workspaceRepositoryName, maxParallelOperations = _maxConcurrent, capabilities };
                var response = await _workerBridge.SendCommandAsync("RefreshRepositoryProjects", args, cancellationToken);
                if (!response.Success)
                {
                    onRepoError?.Invoke(repo.RepositoryId, response.Error ?? "Refresh projects failed");
                    var c = Interlocked.Increment(ref completedCount);
                    onProgress?.Invoke(c, totalCount, repo.RepositoryId);
                    return (repo.RepositoryId, ProjectsDetail: (IReadOnlyList<SyncProjectInfo>?)null);
                }
                var projectsDetail = GetAuthoritativeProjectsDetail(response.Data);
                var c2 = Interlocked.Increment(ref completedCount);
                onProgress?.Invoke(c2, totalCount, repo.RepositoryId);
                return (repo.RepositoryId, ProjectsDetail: projectsDetail);
            }
            finally
            {
                semaphore.Release();
            }
        }));

        // The shared link is the special Workspace's own row: a Feature's scan never writes it (Feature-context scoping,
        // and a Feature's Update runs beside other contexts under its own lock).
        if (await IsSpecialWorkspaceContextAsync(workspaceId, contextId, cancellationToken))
        {
            var repoIdsToUpdate = syncResults.Select(r => r.RepositoryId).ToList();
            var linksToUpdate = await _dbContext.WorkspaceRepositories
                .Where(wr => wr.WorkspaceId == workspaceId && repoIdsToUpdate.Contains(wr.RepositoryId))
                .ToListAsync(cancellationToken);
            foreach (var r in syncResults)
            {
                var link = linksToUpdate.FirstOrDefault(l => l.RepositoryId == r.RepositoryId);
                if (link != null && r.ProjectsDetail is not null)
                    link.RepositoryType = ComputeRepositoryType(r.ProjectsDetail);
            }
        }

        // Projects, edges, levels and the staged repository types commit together; a failed or unscanned repository is left as it was.
        await _workspaceProjectRepository.ReconcileProjectSnapshotAsync(
            workspaceId,
            contextId.Value,
            syncResults.Select(r => ProjectScanOutcome.FromProjectsDetail(r.RepositoryId, r.ProjectsDetail)).ToList(),
            mergeEdges: true,
            persistDependencyLevel: true,
            cancellationToken);

        _logger.LogDebug("RefreshWorkspaceProjects completed for workspace {WorkspaceName}", workspace.Name);
    }

    /// <summary>Refreshes project and package reference data for a single repository. Merges into WorkspaceProjects and ProjectDependencies for that repo only, then recomputes dependency stats. Returns true if refresh succeeded.</summary>
    public async Task<bool> RefreshSingleRepositoryProjectsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        Action<int, string>? onRepoError = null,
        CancellationToken cancellationToken = default)
    {
        if (!await DiscoversDotNetProjectsAsync(workspaceId, cancellationToken))
            return false;

        if (!_workerBridge.IsWorkerConnected)
            throw new InvalidOperationException("Worker not connected. Start the GrayMoon Worker to refresh projects.");

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            throw new InvalidOperationException($"Workspace {workspaceId} not found.");

        var repo = workspace.Repositories.Select(l => l.Repository).FirstOrDefault(r => r != null && r.RepositoryId == repositoryId);
        if (repo == null)
            throw new InvalidOperationException($"Repository {repositoryId} not found in workspace.");

        if (await FeatureMembership.RefusalAsync(_dbContext, contextId, repositoryId, cancellationToken) is { } refusal)
        {
            onRepoError?.Invoke(repositoryId, refusal.Message);
            return false;
        }

        var refreshDecision = await _operationPolicy.EvaluateAsync(
            workspaceId, contextId, RepositoryOperation.RefreshProjects, repositoryId, RepositorySubjectSource.Context, cancellationToken);
        if (!refreshDecision.IsAllowed)
            return false;

        var workerArgs = await ResolveWorkerPathArgsAsync(workspace.WorkspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var capabilities = await ResolveRepositoryOperationCapabilitiesAsync(workspaceId, cancellationToken);
        var args = new { workspaceName = workspaceFolderName, repositoryName = repo.RepositoryName, workspaceRoot, workspaceRepositoryName, maxParallelOperations = _maxConcurrent, capabilities };
        var response = await _workerBridge.SendCommandAsync("RefreshRepositoryProjects", args, cancellationToken);
        if (!response.Success)
        {
            onRepoError?.Invoke(repositoryId, response.Error ?? "Refresh projects failed");
            return false;
        }

        var projectsDetail = GetAuthoritativeProjectsDetail(response.Data);

        if (projectsDetail is not null && await IsSpecialWorkspaceContextAsync(workspaceId, contextId, cancellationToken))
        {
            var link = await _dbContext.WorkspaceRepositories
                .FirstOrDefaultAsync(wr => wr.WorkspaceId == workspaceId && wr.RepositoryId == repositoryId, cancellationToken);
            if (link != null)
                link.RepositoryType = ComputeRepositoryType(projectsDetail);
        }

        await _workspaceProjectRepository.ReconcileProjectSnapshotAsync(
            workspaceId,
            contextId.Value,
            [ProjectScanOutcome.FromProjectsDetail(repositoryId, projectsDetail)],
            mergeEdges: true,
            persistDependencyLevel: true,
            cancellationToken);
        _logger.LogDebug("RefreshSingleRepositoryProjects completed for workspace {WorkspaceName}, repo {RepositoryId}", workspace.Name, repositoryId);
        return true;
    }

    /// <summary>Runs update for a single repository only: refresh that repo's projects, sync its dependencies, recompute and broadcast. Same behavior as Update but scoped to one repo (no commits). Stops on first error.</summary>
    public async Task RunUpdateSingleRepositoryAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        Action<string>? onProgressMessage = null,
        Action<int, string>? onRepoError = null,
        CancellationToken cancellationToken = default)
    {
        if (!_workerBridge.IsWorkerConnected)
            throw new InvalidOperationException("Worker not connected.");

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            throw new InvalidOperationException($"Workspace {workspaceId} not found.");

        var updateDecision = await _operationPolicy.EvaluateAsync(
            workspaceId, contextId, RepositoryOperation.UpdateDependencies, repositoryId, RepositorySubjectSource.Context, cancellationToken);
        if (!updateDecision.IsAllowed)
            return;

        onProgressMessage?.Invoke("Refreshing repository projects...");
        var refreshOk = await RefreshSingleRepositoryProjectsAsync(workspaceId, contextId, repositoryId, onRepoError: onRepoError, cancellationToken: cancellationToken);
        if (!refreshOk)
            return;

        onProgressMessage?.Invoke("Syncing dependencies...");
        var syncedIds = await SyncDependenciesAsync(workspaceId, contextId, repoIdsToSync: new HashSet<int> { repositoryId }, onProgress: (c, t, _) => onProgressMessage?.Invoke($"Synced dependencies {c} of {t}"), onRepoError: onRepoError, cancellationToken: cancellationToken);
        await RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);
        _logger.LogDebug("RunUpdateSingleRepository completed for workspace {WorkspaceName}, repo {RepositoryId}, synced={Count}", workspace.Name, repositoryId, syncedIds.Count);
    }

    /// <summary>Gets the list of repos that need dependency updates, with levels, scoped to <paramref name="contextId"/>. Used to detect single vs multi-level and to drive update-with-commit flow. When <paramref name="repositoryIds"/> is set, only those repos are considered.</summary>
    public async Task<(IReadOnlyList<SyncDependenciesRepoPayload> Payload, bool IsMultiLevel)> GetUpdatePlanAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlySet<int>? repositoryIds = null, CancellationToken cancellationToken = default)
    {
        if (!await UsesDependencyAwareUpdateAsync(workspaceId, cancellationToken))
            return (Array.Empty<SyncDependenciesRepoPayload>(), false);

        var payloads = await _workspaceProjectRepository.GetSyncDependenciesPayloadAsync(workspaceId, contextId.Value, cancellationToken);
        var skippedIds = await GetSkippedRepositoryIdsAsync(
            workspaceId, contextId, RepositoryOperation.UpdateDependencies, RepositorySubjectSource.Context, cancellationToken);

        var withUpdates = payloads
            .Where(p => p.ProjectUpdates.Count > 0 && !skippedIds.Contains(p.RepoId))
            .ToList();
        if (repositoryIds != null && repositoryIds.Count > 0)
            withUpdates = withUpdates.Where(p => repositoryIds.Contains(p.RepoId)).ToList();
        if (withUpdates.Count == 0)
            return (withUpdates, false);

        var levelsWithUpdates = withUpdates.Select(p => p.DependencyLevel ?? 0).Distinct().ToList();
        var isMultiLevel = levelsWithUpdates.Count > 1;
        return (withUpdates, isMultiLevel);
    }

    /// <summary>Syncs dependency versions in .csproj files to match the current version of each referenced package source. Only repos with at least one mismatched dependency are updated. When <paramref name="repoIdsToSync"/> is set, only those repos are synced. Returns the set of repo IDs where the worker reported UpdatedCount &gt; 0.</summary>
    public async Task<IReadOnlySet<int>> SyncDependenciesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        Action<int, int, int>? onProgress = null,
        Action<int, string>? onRepoError = null,
        IReadOnlySet<int>? repoIdsToSync = null,
        CancellationToken cancellationToken = default)
    {
        if (!_workerBridge.IsWorkerConnected)
            throw new InvalidOperationException("Worker not connected. Start the GrayMoon Worker to sync dependencies.");

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            throw new InvalidOperationException($"Workspace {workspaceId} not found.");

        if (!await UsesDependencyAwareUpdateAsync(workspaceId, cancellationToken))
            return new HashSet<int>();

        var payloads = await _workspaceProjectRepository.GetSyncDependenciesPayloadAsync(workspaceId, contextId.Value, cancellationToken);
        var skippedIds = await GetSkippedRepositoryIdsAsync(
            workspaceId, contextId, RepositoryOperation.UpdateDependencies, RepositorySubjectSource.Context, cancellationToken);

        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(_dbContext, contextId, cancellationToken);
        var toSync = payloads
            .Where(p => memberIds.Contains(p.RepoId) && p.ProjectUpdates.Count > 0 && (repoIdsToSync == null || repoIdsToSync.Contains(p.RepoId)))
            .Where(p => !skippedIds.Contains(p.RepoId))
            .ToList();

        if (toSync.Count == 0)
        {
            _logger.LogInformation("Sync dependencies: no mismatched dependencies for workspace {WorkspaceName} (filtered)", workspace.Name);
            return new HashSet<int>();
        }

        _logger.LogInformation("Sync dependencies: Workspace={WorkspaceName}, RepoCount={RepoCount}", workspace.Name, toSync.Count);

        var completedCount = 0;
        var totalCount = toSync.Count;
        var failedRepoIds = new ConcurrentDictionary<int, bool>();
        var syncedRepoIds = new ConcurrentDictionary<int, bool>();
        var workerArgs = await ResolveWorkerPathArgsAsync(workspace.WorkspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;

        var repoTasks = toSync.Select(async repo =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var projectUpdates = repo.ProjectUpdates
                .Select(p => new
                {
                    projectPath = p.ProjectPath,
                    packageUpdates = p.PackageUpdates.Select(u => new { packageId = u.PackageId, newVersion = u.NewVersion }).ToList()
                })
                .ToList();

            var args = new
            {
                workspaceName = workspaceFolderName,
                repositoryName = repo.RepoName,
                projectUpdates,
                workspaceRoot,
                workspaceRepositoryName
            };

            var response = await _workerBridge.SendCommandAsync("SyncRepositoryDependencies", args, cancellationToken);
            if (!response.Success)
            {
                failedRepoIds.TryAdd(repo.RepoId, true);
                onRepoError?.Invoke(repo.RepoId, response.Error ?? "Sync dependencies failed");
            }
            else
            {
                var syncResponse = response.Data != null
                    ? WorkerResponseJson.DeserializeWorkerResponse<SyncRepositoryDependenciesResponse>(response.Data)
                    : null;
                if (syncResponse?.UpdatedCount > 0)
                    syncedRepoIds.TryAdd(repo.RepoId, true);
            }

            var c = Interlocked.Increment(ref completedCount);
            onProgress?.Invoke(c, totalCount, repo.RepoId);
        });

        await Task.WhenAll(repoTasks);

        // Only a repo where the worker really changed a file may have its declared versions recorded. A repo the worker
        // left untouched (0 updated) still differs from the referenced version on disk, so recording the target would
        // show green until the next read of that repo's files turns it red again.
        var updatesToPersist = toSync
            .Where(r => syncedRepoIds.ContainsKey(r.RepoId))
            .SelectMany(r => r.ProjectUpdates.SelectMany(p => p.PackageUpdates.Select(u => (r.RepoId, p.ProjectPath, u.PackageId, u.NewVersion))))
            .ToList();
        if (updatesToPersist.Count > 0)
            await _workspaceProjectRepository.UpdateProjectDependencyVersionsAsync(workspaceId, updatesToPersist, contextId.Value, cancellationToken);

        if (_fileVersionService != null)
            await _fileVersionService.CheckAndPersistFileVersionStatusAsync(workspaceId, contextId, cancellationToken);

        await _recomputeScope.RecomputeDependencyStatsAsync(workspaceId, contextId, cancellationToken);

        _logger.LogDebug("Sync dependencies completed for workspace {WorkspaceName}. Synced {SyncedCount} repos (with changes), persisted {UpdateCount} versions", workspace.Name, syncedRepoIds.Count, updatesToPersist.Count);
        return syncedRepoIds.Keys.ToHashSet();
    }

    /// <summary>
    /// Project discovery, reconciliation and the dependency edges built from it exist only for a workspace
    /// that discovers .NET projects. Gated here, at the orchestration boundary, so a Basic workspace never
    /// asks the worker for a scan and never reaches <see cref="WorkspaceProjectRepository"/>'s merge paths.
    /// </summary>
    private async Task<bool> DiscoversDotNetProjectsAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var capabilities = await _capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        if (capabilities.DiscoversDotNetProjects)
            return true;

        _logger.LogDebug("Project refresh skipped: workspace {WorkspaceId} does not discover .NET projects", workspaceId);
        return false;
    }

    /// <summary>
    /// Rewriting package references to match the versions of the repositories that produce them exists only
    /// for a workspace that uses dependency-aware update. Gated here so a Basic workspace never asks the worker
    /// to touch a project file.
    /// </summary>
    private async Task<bool> UsesDependencyAwareUpdateAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var capabilities = await _capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        if (capabilities.UsesDependencyAwareUpdate)
            return true;

        _logger.LogDebug("Dependency update skipped: workspace {WorkspaceId} does not use dependency-aware update", workspaceId);
        return false;
    }
}
