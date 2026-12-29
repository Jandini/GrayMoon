using GrayMoon.App.Services.Features;
using System.Collections.Concurrent;
using System.Diagnostics;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Exceptions;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Worker;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Application.Workspaces;
using GrayMoon.App.Services.WorkspaceManifest;

namespace GrayMoon.App.Services.Git;

public sealed partial class WorkspaceGitService
{
    private readonly IServiceScopeFactory? _scopeFactory = scopeFactory;

    public async Task<IReadOnlyDictionary<int, RepoGitVersionInfo>> SyncAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        Action<int, int, int, RepoGitVersionInfo>? onProgress = null,
        Action? onAppSideComplete = null,
        IReadOnlyList<int>? repositoryIds = null,
        bool skipDependencyLevelPersistence = false,
        CancellationToken cancellationToken = default)
    {
        if (!_workerBridge.IsWorkerConnected)
            throw new WorkerNotConnectedException();

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            throw new InvalidOperationException($"Workspace {workspaceId} not found.");

        // SyncRepository clones a folder that is missing, so a repository the Feature does not have must never reach it.
        // The one repository that was named is refused before anything is created. A sync of several, or of everything, takes
        // the members, and its result says for each other one that was asked for why it was left out.
        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(_dbContext, contextId, cancellationToken);
        var askedIds = (repositoryIds ?? []).Distinct().ToList();
        var infoById = new Dictionary<int, RepoGitVersionInfo>();
        foreach (var repositoryId in askedIds.Where(id => !memberIds.Contains(id)))
        {
            if (await FeatureMembership.RefusalAsync(_dbContext, contextId, repositoryId, cancellationToken) is not { } refusal)
                continue;
            if (askedIds.Count == 1)
                throw refusal;
            infoById[repositoryId] = new RepoGitVersionInfo { Skipped = true, ErrorMessage = refusal.Message };
        }

        if (infoById.Count > 0 && infoById.Count == askedIds.Count)
            return infoById;

        var configuredRoot = await _workspaceService.GetRootPathForWorkspaceAsync(workspace, cancellationToken);
        await _workspaceService.CreateDirectoryAsync(workspace.Name, configuredRoot, cancellationToken);
        var workerArgs = await ResolveWorkerPathArgsAsync(workspace.WorkspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var applyRepositoryTagPin = !string.IsNullOrWhiteSpace(workspaceRepositoryName)
            && (await _contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace;

        var repos = workspace.Repositories
            .Select(link => link.Repository)
            .Where(r => r != null && memberIds.Contains(r.RepositoryId))
            .Cast<Repository>()
            .ToList();

        if (repositoryIds != null && repositoryIds.Count > 0)
            repos = repos.Where(r => repositoryIds.Contains(r.RepositoryId)).ToList();

        if (repos.Count == 0)
            return infoById;

        _logger.LogInformation("Sync triggered by user (workspace UI). Workspace={WorkspaceName}, RepoCount={RepoCount}", workspace.Name, repos.Count);

        // Batched into one set-based query (instead of one EF round-trip per repo) before the parallel block.
        if (_connectorHealthService != null)
        {
            await _connectorHealthService.EnsureConnectorsHealthyForRepositoriesAsync(
                repos.Select(r => r.RepositoryId), cancellationToken);
        }

        var divergenceByRepoId = await GetDivergenceBaseBranchesByRepositoryIdAsync(contextId, cancellationToken);

        // Features inherit the parent Workspace's profile, so this resolves by workspace id only.
        var capabilities = await ResolveRepositoryOperationCapabilitiesAsync(workspaceId, cancellationToken);

        var completedCount = 0;
        var totalCount = repos.Count;
        var activeCount = 0;
        var maxActive = new int[1];
        var fanOutStart = Stopwatch.GetTimestamp();
        using var semaphore = new SemaphoreSlim(_maxConcurrent);

        var syncTasks = repos.Select(async repo =>
        {
            await semaphore.WaitAsync(cancellationToken);
            var repoStart = Stopwatch.GetTimestamp();
            var nowActive = Interlocked.Increment(ref activeCount);
            int snapshot;
            do
            {
                snapshot = Volatile.Read(ref maxActive[0]);
                if (nowActive <= snapshot)
                    break;
            }
            while (Interlocked.CompareExchange(ref maxActive[0], nowActive, snapshot) != snapshot);
            // Hop correlation is WorkerBridge's RequestId (LogContext / file template); do not invent a parallel Guid.
            _logger.LogDebug(
                "SyncRepository dispatch WorkspaceId={WorkspaceId} ContextId={ContextId} RepositoryId={RepositoryId} Stage={Stage} ActiveCount={ActiveCount}",
                workspaceId, contextId.Value, repo.RepositoryId, "dispatch", nowActive);
            try
            {
                divergenceByRepoId.TryGetValue(repo.RepositoryId, out var divergenceBaseBranch);
                var args = new
                {
                    workspaceName = workspaceFolderName,
                    repositoryId = repo.RepositoryId,
                    repositoryName = repo.RepositoryName,
                    cloneUrl = repo.CloneUrl,
                    bearerToken = ConnectorHelpers.UnprotectToken(repo.Connector?.UserToken),
                    workspaceId,
                    workspaceRoot,
                    workspaceRepositoryName,
                    divergenceBaseBranch,
                    capabilities,
                    applyRepositoryTagPin
                };
                var response = await _workerBridge.SendCommandAsync("SyncRepository", args, cancellationToken);
                var info = ParseSyncRepositoryResponse(response);
                _logger.LogDebug(
                    "SyncRepository response WorkspaceId={WorkspaceId} ContextId={ContextId} RepositoryId={RepositoryId} Stage={Stage} ElapsedMs={ElapsedMs} ActiveCount={ActiveCount}",
                    workspaceId, contextId.Value, repo.RepositoryId, "response",
                    (long)Stopwatch.GetElapsedTime(repoStart).TotalMilliseconds, nowActive);
                var count = Interlocked.Increment(ref completedCount);
                onProgress?.Invoke(count, totalCount, repo.RepositoryId, info);
                if (count == totalCount)
                    onAppSideComplete?.Invoke();
                return (repo.RepositoryId, info);
            }
            finally
            {
                Interlocked.Decrement(ref activeCount);
                semaphore.Release();
            }
        });

        var results = await Task.WhenAll(syncTasks);
        _logger.LogInformation(
            "SyncRepository fan-out settled WorkspaceId={WorkspaceId} ContextId={ContextId} RepositoryCount={RepositoryCount} MaxActive={MaxActive} ElapsedMs={ElapsedMs} Stage={Stage}",
            workspaceId, contextId.Value, totalCount, maxActive[0],
            (long)Stopwatch.GetElapsedTime(fanOutStart).TotalMilliseconds, "fan-out");

        // Before the persist: file-config tokens are dependency edges, and the file check below reads the configurations.
        var syncedRepositoryIds = repos.Select(r => r.RepositoryId).ToHashSet();
        var syncIncludesWorkspaceRepository = workspace.Repositories.Any(l =>
            l.Role == WorkspaceRepositoryRole.Workspace && syncedRepositoryIds.Contains(l.RepositoryId));
        if (applyRepositoryTagPin && syncIncludesWorkspaceRepository)
            await ImportVersionFilesFromDefinitionAsync(workspaceId, cancellationToken);

        var persistStart = Stopwatch.GetTimestamp();
        // The fan-out start is before every SyncRepository command, so it is a safe "began at" for all of them.
        await PersistVersionsAsync(workspaceId, contextId, results, persistDependencyLevel: !skipDependencyLevelPersistence, cancellationToken, operationStartedAt: fanOutStart);
        _logger.LogDebug(
            "Sync persist settled WorkspaceId={WorkspaceId} ContextId={ContextId} RepositoryCount={RepositoryCount} Stage={Stage} ElapsedMs={ElapsedMs}",
            workspaceId, contextId.Value, totalCount, "persist",
            (long)Stopwatch.GetElapsedTime(persistStart).TotalMilliseconds);

        await ApplyDefaultTipVersionsForMergedFeatureReposAsync(workspaceId, contextId, cancellationToken);

        bool isInSync;
        if (repositoryIds != null && repositoryIds.Count > 0)
        {
            var allLinks = await _dbContext.WorkspaceRepositories
                .Where(wr => wr.WorkspaceId == workspaceId)
                .Select(wr => wr.SyncStatus)
                .ToListAsync(cancellationToken);
            isInSync = allLinks.Count > 0 && allLinks.All(s => s == RepoSyncStatus.InSync);
        }
        else
        {
            // A workspace that does not version its repositories has no version to be missing, so holding it
            // to "every row resolved a version" would leave it permanently out of sync.
            isInSync = results.All(r =>
                !r.info.FatalSyncFailure
                && (!capabilities.ShouldCalculateVersion || r.info.Version != "-")
                && r.info.Branch != "-");
        }
        await _workspaceRepository.UpdateSyncMetadataAsync(workspaceId, DateTime.UtcNow, isInSync);

        if (_fileVersionService != null)
            await _fileVersionService.CheckAndPersistFileVersionStatusAsync(workspaceId, contextId, cancellationToken);

        // D8: a Sync in the special Workspace context re-checks the Workspace definition when the synced set
        // (the whole workspace, or a subset) includes the Workspace-role repository.
        await TriggerManifestDriftCheckAsync(
            syncIncludesWorkspaceRepository,
            workspaceId,
            contextId,
            cancellationToken);

        if (applyRepositoryTagPin)
            await RecordCheckedOutTagPinsAsync(workspace, results, cancellationToken);

        _logger.LogDebug("Sync completed for workspace {WorkspaceName}", workspace.Name);
        foreach (var (repositoryId, info) in results)
            infoById[repositoryId] = info;
        return infoById;
    }

    /// <summary>
    /// Imports the <c>versionFiles</c> of the Workspace repository's <c>graymoon.json</c> into the database, so version
    /// files that arrived with the repository (a pull, a checkout) are configured. Never fails the Sync.
    /// </summary>
    private async Task ImportVersionFilesFromDefinitionAsync(int workspaceId, CancellationToken cancellationToken)
    {
        try
        {
            var merged = await _manifestService.MergeVersionFilesFromDefinitionAsync(workspaceId, cancellationToken);
            if (!merged.Success)
                _logger.LogWarning("Version files of the Workspace definition were not imported. WorkspaceId={WorkspaceId} Error={Error}", workspaceId, merged.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Importing version files from the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
        }
    }

    /// <summary>
    /// Fire-and-forget Workspace definition drift check (D8). Runs only in the special Workspace context and only
    /// when the sync included the Workspace-role repository; never throws.
    /// </summary>
    private async Task TriggerManifestDriftCheckAsync(
        bool includesWorkspaceRepository,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken)
    {
        if (_scopeFactory is null || !includesWorkspaceRepository)
            return;

        try
        {
            if ((await _contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace)
                WorkspaceManifestHooks.DetectDriftInBackground(_scopeFactory, _logger, workspaceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not schedule Workspace definition drift detection. WorkspaceId={WorkspaceId}", workspaceId);
        }
    }
    /// <summary>
    /// Repositories already checked out on a tag get that tag and its full commit hash written into
    /// <c>graymoon.json</c>. The file is not committed.
    /// </summary>
    private async Task RecordCheckedOutTagPinsAsync(
        Workspace workspace,
        IEnumerable<(int RepositoryId, RepoGitVersionInfo Info)> results,
        CancellationToken cancellationToken)
    {
        var pins = new List<WorkspaceRepositoryTagPinChange>();
        foreach (var (repositoryId, info) in results)
        {
            if (string.IsNullOrWhiteSpace(info.Tag) || !string.IsNullOrWhiteSpace(info.ErrorMessage))
                continue;

            var link = workspace.Repositories.FirstOrDefault(l =>
                l.RepositoryId == repositoryId && l.Role == WorkspaceRepositoryRole.Source);
            if (link?.Repository is null)
                continue;

            if (!GrayMoon.Common.Git.WorkspaceDefinitionTagPin.IsFullCommitHash(info.Commit))
                throw new InvalidOperationException(
                    $"Repository '{link.Repository.RepositoryName}' is on tag '{info.Tag}', but the sync did not report its full commit hash.");

            pins.Add(new WorkspaceRepositoryTagPinChange(link.Repository.CloneUrl, info.Tag, info.Commit));
        }

        if (pins.Count == 0)
            return;

        var recorded = await _manifestService.SetRepositoryTagPinsAsync(workspace.WorkspaceId, pins, cancellationToken);
        if (!recorded.Success)
            throw new InvalidOperationException(recorded.Error ?? "Could not record repository tags in the Workspace definition.");
    }

    /// <summary>Refreshes version for a single repo and persists. Returns (success, errorMessage) for caller to report and optionally stop workflow.</summary>
    /// <param name="checkFileVersions">
    /// False only for a caller that refreshes several repositories side by side and runs one file-version check for
    /// all of them afterwards (the dependency update).
    /// </param>
    public async Task<(bool Success, string? ErrorMessage)> SyncSingleRepositoryAsync(
        int repositoryId,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default,
        bool checkFileVersions = true)
    {
        var repo = await _repositoryRepository.GetByIdAsync(repositoryId, cancellationToken);
        if (repo == null)
        {
            _logger.LogWarning("Sync skipped: repository not found for id {RepositoryId}", repositoryId);
            return (false, "Repository not found.");
        }

        var isInWorkspace = await _dbContext.WorkspaceRepositories
            .AnyAsync(wr => wr.WorkspaceId == workspaceId && wr.RepositoryId == repo.RepositoryId, cancellationToken);
        if (!isInWorkspace)
        {
            _logger.LogWarning("Sync skipped: repository {RepositoryName} (id {RepositoryId}) is not linked to workspace {WorkspaceId}", repo.RepositoryName, repositoryId, workspaceId);
            return (false, "Repository is not linked to this workspace.");
        }

        if (await FeatureMembership.RefusalAsync(_dbContext, contextId, repositoryId, cancellationToken) is { } refusal)
        {
            _logger.LogWarning("Sync skipped: {Reason}", refusal.Message);
            return (false, refusal.Message);
        }

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return (false, "Workspace not found.");

        var workerArgs = await ResolveWorkerPathArgsAsync(workspace.WorkspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var divergenceByRepoId = await GetDivergenceBaseBranchesByRepositoryIdAsync(contextId, cancellationToken);
        divergenceByRepoId.TryGetValue(repo.RepositoryId, out var divergenceBaseBranch);
        var capabilities = await ResolveRepositoryOperationCapabilitiesAsync(workspaceId, cancellationToken);
        var startedAt = RepositoryStateFreshness.Now();
        var response = await _workerBridge.SendCommandAsync("RefreshRepositoryVersion", new
        {
            workspaceName = workspaceFolderName,
            repositoryName = repo.RepositoryName,
            repositoryId = repo.RepositoryId,
            workspaceRoot,
            workspaceRepositoryName,
            divergenceBaseBranch,
            capabilities
        }, cancellationToken);
        if (!response.Success)
        {
            var err = response.Error ?? "Refresh version failed.";
            _logger.LogWarning("RefreshRepositoryVersion failed for repo {RepositoryId}: {Error}", repositoryId, err);
            return (false, err);
        }

        var info = ParseRefreshRepositoryVersionResponse(response);

        await PersistVersionsAsync(workspaceId, contextId, [(repo.RepositoryId, info)], true, cancellationToken, operationStartedAt: startedAt);

        var allLinks = await _dbContext.WorkspaceRepositories
            .Where(wr => wr.WorkspaceId == workspaceId)
            .Select(wr => wr.SyncStatus)
            .ToListAsync(cancellationToken);
        var isInSync = allLinks.Count > 0 && allLinks.All(s => s == RepoSyncStatus.InSync);
        await _workspaceRepository.UpdateSyncMetadataAsync(workspaceId, DateTime.UtcNow, isInSync);

        if (_fileVersionService != null && checkFileVersions)
            await _fileVersionService.CheckAndPersistFileVersionStatusAsync(workspaceId, contextId, cancellationToken);

        await _recomputeScope.RecomputeDependencyStatsAsync(workspaceId, contextId, cancellationToken);

        await TriggerManifestDriftCheckAsync(
            workspace.Repositories.Any(l => l.Role == WorkspaceRepositoryRole.Workspace && l.RepositoryId == repo.RepositoryId),
            workspaceId,
            contextId,
            cancellationToken);

        if (_hubContext != null)
            await _hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId);
        return (true, null);
    }

    public async Task<IReadOnlyDictionary<int, RepoSyncStatus>> GetRepoSyncStatusAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        Action<int, RepoSyncStatus>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<int, RepoSyncStatus>();
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return result;

        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(_dbContext, contextId, cancellationToken);
        var workspaceRepos = workspace.Repositories.Where(link => memberIds.Contains(link.RepositoryId)).ToList();
        if (workspaceRepos.Count == 0)
            return result;

        var workerArgs = await ResolveWorkerPathArgsAsync(workspace.WorkspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var capabilities = await ResolveRepositoryOperationCapabilitiesAsync(workspaceId, cancellationToken);
        // Worker round trips only (the links are already loaded and read-only here), so they fan out bounded by
        // _maxConcurrent instead of one repository at a time. onProgress can now fire from several threads.
        var statuses = new ConcurrentDictionary<int, RepoSyncStatus>();
        using var semaphore = new SemaphoreSlim(_maxConcurrent, _maxConcurrent);
        await Task.WhenAll(workspaceRepos.Select(async wr =>
        {
            var repo = wr.Repository;
            if (repo == null) return;

            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var response = await _workerBridge.SendCommandAsync("GetRepositoryVersion", new { workspaceName = workspaceFolderName, repositoryName = repo.RepositoryName, workspaceRoot, workspaceRepositoryName, capabilities }, cancellationToken);
                RepoSyncStatus status;
                if (!response.Success || response.Data == null)
                    status = RepoSyncStatus.Error;
                else
                    status = ParseGetRepositoryVersionToStatus(response.Data, wr.GitVersion, wr.BranchName);

                statuses[repo.RepositoryId] = status;
                onProgress?.Invoke(repo.RepositoryId, status);
            }
            finally
            {
                semaphore.Release();
            }
        }));

        foreach (var (repositoryId, status) in statuses)
            result[repositoryId] = status;

        var isInSync = result.Values.All(v => v == RepoSyncStatus.InSync);
        await _workspaceRepository.UpdateIsInSyncAsync(workspaceId, isInSync);
        return result;
    }

    /// <summary>
    /// Closes out a user action: recomputes file-version and dependency stats for the given context, then
    /// broadcasts sync once so the grid refreshes. Call exactly once per action, after every
    /// repository in the batch has been written.
    /// </summary>
    public Task RecomputeAndBroadcastWorkspaceSyncedAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default)
        => _recomputeScope.CompleteAsync(workspaceId, contextId, cancellationToken);

    /// <summary>
    /// The worker-facing subset of the workspace's capabilities, to ride along on the request. Keyed on the
    /// workspace alone: a profile belongs to the parent Workspace and worktree-backed Features inherit it.
    /// </summary>
    private async Task<RepositoryOperationCapabilities> ResolveRepositoryOperationCapabilitiesAsync(
        int workspaceId,
        CancellationToken cancellationToken)
    {
        var capabilities = await _capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        return capabilities.ToRepositoryOperationCapabilities();
    }

    private async Task PersistVersionsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IEnumerable<(int RepoId, RepoGitVersionInfo info)> results,
        bool persistDependencyLevel = true,
        CancellationToken cancellationToken = default,
        long? operationStartedAt = null)
    {
        var resultList = results.ToList();
        if (resultList.Count == 0) return;

        var items = resultList
            // Every parser of a Worker response builds the snapshot; a result without one was not read from a checkout.
            .Select(r => (r.RepoId, r.info.Snapshot ?? throw new InvalidOperationException($"Repository {r.RepoId} has a version result without a state snapshot.")))
            .ToList();
        await _stateWriter.ApplyBatchAsync(
            contextId,
            workspaceId,
            items,
            new RepositoryStateWriteOptions
            {
                SyncStatus = SyncStatusWrite.Derive,
                ReconcilePullRequest = true,
                OperationStartedAt = operationStartedAt,
            },
            cancellationToken);

        // One dependency merge for the whole graph. A workspace without a dependency graph gets no edges
        // and no levels, even if a worker reported projects anyway.
        var capabilities = await _capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        if (capabilities.UsesDependencyGraph)
        {
            var syncResults = resultList.Select(r => (r.RepoId, r.info.ProjectsDetail)).ToList();
            await _workspaceProjectRepository.MergeWorkspaceProjectDependenciesAsync(workspaceId, syncResults, contextId.Value, persistDependencyLevel, cancellationToken);
        }

        // Partial sync (single repo or whole level): merge uses persistDependencyLevel false so Persist is not
        // called with a partial uniqueEdges graph. Recompute from full ProjectDependencies in DB so every
        // WorkspaceRepositoryLink gets correct DependencyLevel/Dependencies/UnmatchedDeps without syncing other repos.
        if (!persistDependencyLevel)
            await RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);

        _logger.LogInformation("Persistence: saved WorkspaceRepository link versions. WorkspaceId={WorkspaceId}, RepoCount={RepoCount}",
            workspaceId, resultList.Count);
    }

    /// <summary>
    /// For Feature contexts: when a repo's Feature PR is merged, replace context GitVersion with the
    /// InformationalVersion of the tip of <c>origin/{base}</c> (the parent branch the Feature was created from, else the
    /// default branch) so Update Dependencies writes the merged version strings into higher-level csprojs (no checkout
    /// of that branch required; its local branch must contain the remote tip).
    /// </summary>
    private async Task ApplyDefaultTipVersionsForMergedFeatureReposAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken)
    {
        var info = await _contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken);
        if (info.IsSpecialWorkspace)
            return;

        // GetGitVersionAtDefaultTip launches GitVersion unconditionally in the worker, so the gate has to be
        // here. Features inherit the parent Workspace's profile, which is why this resolves by workspace id.
        var capabilities = await _capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        if (!capabilities.UsesRepositoryVersioning)
            return;

        var mergedRepoWrlIds = await _dbContext.WorkspaceRepositoryContextPullRequests
            .AsNoTracking()
            .Where(p => p.WorkspaceFeatureContextId == contextId.Value && p.MergedAt != null)
            .Select(p => p.WorkspaceRepositoryId)
            .ToListAsync(cancellationToken);
        if (mergedRepoWrlIds.Count == 0)
            return;

        var links = await FeatureMembership.Members(_dbContext, contextId)
            .Include(l => l.Repository)
            .Where(l => l.WorkspaceId == workspaceId && mergedRepoWrlIds.Contains(l.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return;

        // A Feature's pull request merges into the branch the Feature was created from (PullRequestBaseResolver), so the
        // merged version is the one at that branch's tip; a repository without a recorded parent uses the default branch.
        var linkIds = links.Select(l => l.WorkspaceRepositoryId).ToList();
        var parentByLinkId = (await _dbContext.WorkspaceFeatureRepositories
                .AsNoTracking()
                .Where(r => r.WorkspaceFeatureContextId == contextId.Value && linkIds.Contains(r.WorkspaceRepositoryId))
                .Select(r => new { r.WorkspaceRepositoryId, r.ParentBranchName })
                .ToListAsync(cancellationToken))
            .Where(r => !string.IsNullOrWhiteSpace(r.ParentBranchName))
            .ToDictionary(r => r.WorkspaceRepositoryId, r => GrayMoon.App.Services.PullRequests.PullRequestBaseResolver.StripOrigin(r.ParentBranchName!));

        var workerArgs = await ResolveWorkerPathArgsAsync(workspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        // Probe every merged repository in parallel (each launches GitVersion in the worker, the slow part);
        // only the worker calls fan out, the shared scoped DbContext is touched sequentially below.
        using var semaphore = new SemaphoreSlim(_maxConcurrent, _maxConcurrent);
        var probes = await Task.WhenAll(links.Select(async link =>
        {
            var repoName = link.Repository?.RepositoryName;
            if (string.IsNullOrWhiteSpace(repoName))
                return (Link: link, RepoName: repoName, Payload: (DefaultTipVersionWorkerResponse?)null);

            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var response = await _workerBridge.SendCommandAsync(
                    "GetGitVersionAtDefaultTip",
                    new { workspaceName = workspaceFolderName, repositoryName = repoName, workspaceRoot, workspaceRepositoryName, branch = parentByLinkId.GetValueOrDefault(link.WorkspaceRepositoryId) },
                    cancellationToken);
                if (!response.Success || response.Data == null)
                {
                    _logger.LogDebug(
                        "GetGitVersionAtDefaultTip failed for {Repo} in Feature context {ContextId}: {Error}",
                        repoName, contextId.Value, response.Error);
                    return (Link: link, RepoName: repoName, Payload: (DefaultTipVersionWorkerResponse?)null);
                }

                var payload = WorkerResponseJson.DeserializeWorkerResponse<DefaultTipVersionWorkerResponse>(response.Data);
                if (payload is not { Success: true } || string.IsNullOrWhiteSpace(payload.Version))
                {
                    _logger.LogWarning(
                        "GetGitVersionAtDefaultTip returned no version for {Repo}: {Error}",
                        repoName, payload?.ErrorMessage);
                    return (Link: link, RepoName: repoName, Payload: (DefaultTipVersionWorkerResponse?)null);
                }

                return (Link: link, RepoName: repoName, Payload: payload);
            }
            finally
            {
                semaphore.Release();
            }
        }));

        var versions = probes.Where(p => p.Payload is not null).ToDictionary(p => p.Link.WorkspaceRepositoryId, p => p.Payload!.Version!);
        var changed = await _stateWriter.WriteMergedVersionsAsync(contextId, versions, cancellationToken);
        foreach (var (link, repoName, payload) in probes)
        {
            if (payload is null || !changed.Contains(link.WorkspaceRepositoryId))
                continue;

            _logger.LogInformation(
                "Feature context {ContextId}: set GitVersion for {Repo} from the origin/{Branch} tip to {Version}",
                contextId.Value, repoName, payload.DefaultBranch, payload.Version);
        }
    }

    private sealed class DefaultTipVersionWorkerResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("success")]
        public bool Success { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("version")]
        public string? Version { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("defaultBranch")]
        public string? DefaultBranch { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }
    }
}
