using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Policy;
using GrayMoon.App.Services.Queries;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;

namespace GrayMoon.App.Services.Application;

public sealed class WorkspaceSyncOperations(
    WorkspaceSyncHandler syncHandler,
    WorkspaceCommitSyncHandler commitSyncHandler,
    WorkspaceUndoPushHandler undoPushHandler,
    WorkspaceRepository workspaceRepository,
    WorkspaceGitService workspaceGitService,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkspaceRepositoryLinkListQueryService linkListQueryService,
    IWorkspaceIncomingRepositories incomingRepositories,
    IWorkspaceRepositoryOperationPolicy operationPolicy,
    ILogger<WorkspaceSyncOperations> logger) : IWorkspaceSyncOperations
{
    public async Task<IReadOnlyDictionary<int, RepoGitVersionInfo>> SyncAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int>? repositoryIds,
        bool skipDependencyLevelPersistence,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress,
        Action<int, RepoGitVersionInfo> updateRepoGitInfo,
        Action<int, RepoSyncStatus> setRepoSyncStatus)
    {
        var results = await syncHandler.RunSyncAsync(
            workspaceId,
            contextId,
            repositoryIds,
            skipDependencyLevelPersistence,
            cancellationToken,
            progress,
            updateRepoGitInfo,
            setRepoSyncStatus);

        // Null and empty both mean every repository, as in the sync itself.
        var incoming = await AddIncomingRepositoriesAsync(
            workspaceId, contextId, repositoryIds is { Count: > 0 } ? repositoryIds : null, progress, cancellationToken);
        if (incoming.AddedRepositoryIds.Count == 0)
            return results;

        // The first sync of the added repositories clones them, inside the same operation.
        var addedResults = await syncHandler.RunSyncAsync(
            workspaceId,
            contextId,
            incoming.AddedRepositoryIds,
            skipDependencyLevelPersistence: false,
            cancellationToken,
            GrayMoon.App.Services.WorkspaceManifest.WorkspaceIncomingRepositories.AddedProgress(progress),
            updateRepoGitInfo,
            setRepoSyncStatus);

        var all = new Dictionary<int, RepoGitVersionInfo>(results);
        foreach (var (repositoryId, info) in addedResults)
            all[repositoryId] = info;
        return all;
    }

    /// <summary>
    /// After a Sync or Pull in the special Workspace that handled the Workspace repository: links the repositories
    /// its definition lists and the Workspace does not have (issue 590). A Feature context never does this.
    /// </summary>
    private async Task<IncomingRepositoriesResult> AddIncomingRepositoriesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int>? handledRepositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (handledRepositoryIds is { Count: 0 })
            return IncomingRepositoriesResult.None;

        var context = await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken);
        if (!context.IsSpecialWorkspace)
            return IncomingRepositoriesResult.None;

        var incoming = await incomingRepositories.AddAsync(workspaceId, handledRepositoryIds, progress, cancellationToken);
        foreach (var warning in incoming.Warnings)
            logger.LogWarning("Workspace definition repositories: {Warning} WorkspaceId={WorkspaceId}", warning, workspaceId);
        return incoming;
    }

    /// <summary>
    /// The incoming-repository step of a Pull whose own work is in <paramref name="result"/>. The added repositories
    /// are synced (cloned) here; one that could not be synced is reported on its row, and a failed follow-up step as
    /// a warning. The pull's own outcome is kept.
    /// </summary>
    private async Task<OperationResult> WithIncomingRepositoriesAsync(
        OperationResult result,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> pulledRepositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var incoming = await AddIncomingRepositoriesAsync(workspaceId, contextId, pulledRepositoryIds, progress, cancellationToken);
        var warnings = incoming.Warnings.ToList();
        var repoErrors = result.RepoErrors is null
            ? new Dictionary<int, string>()
            : new Dictionary<int, string>(result.RepoErrors);

        if (incoming.AddedRepositoryIds.Count > 0)
        {
            try
            {
                var infos = await syncHandler.RunSyncAsync(
                    workspaceId,
                    contextId,
                    incoming.AddedRepositoryIds,
                    skipDependencyLevelPersistence: false,
                    cancellationToken,
                    GrayMoon.App.Services.WorkspaceManifest.WorkspaceIncomingRepositories.AddedProgress(progress),
                    (_, _) => { },
                    (_, _) => { });
                foreach (var (repositoryId, info) in infos)
                {
                    if (info.FatalSyncFailure)
                        repoErrors[repositoryId] = string.IsNullOrWhiteSpace(info.ErrorMessage) ? "Sync failed." : info.ErrorMessage;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Syncing the repositories added from the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
                warnings.Add($"{string.Join(", ", incoming.AddedNames)} was added from the Workspace definition but could not be synced: {ex.Message}");
            }
        }

        if (warnings.Count == 0 && repoErrors.Count == (result.RepoErrors?.Count ?? 0))
            return result;

        var updated = result with { RepoErrors = repoErrors.Count > 0 ? repoErrors : null };
        return result.Success && warnings.Count > 0
            ? updated with { Warnings = warnings, WarningSummary = string.Join(" ", warnings) }
            : updated;
    }

    public Task<ReturnToDefaultPlan> AnalyzeReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => syncHandler.AnalyzeReturnToDefaultAsync(workspaceId, contextId, repositoryIds, progress, cancellationToken);

    public Task<OperationResult> ExecuteReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        ReturnToDefaultOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => syncHandler.ExecuteReturnToDefaultAsync(workspaceId, contextId, repositoryIds, options, progress, cancellationToken);

    public Task<UnattendedReturnToDefaultResult> ReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => syncHandler.ReturnToDefaultUnattendedAsync(workspaceId, contextId, repositoryIds, progress, cancellationToken);

    public Task<UnattendedReturnToDefaultBatchResult> ReturnToDefaultBatchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => syncHandler.ReturnToDefaultUnattendedBatchAsync(workspaceId, contextId, repositoryIds, progress, cancellationToken);

    public Task<OperationResult> PullAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => PullCoreAsync(workspaceId, contextId, repositoryId, skipPush: false, progress, cancellationToken);

    public Task<OperationResult> PullWithoutPushAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => PullCoreAsync(workspaceId, contextId, repositoryId, skipPush: true, progress, cancellationToken);

    private async Task<OperationResult> PullCoreAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        bool skipPush,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string? pageError = null;
        var repoErrors = new Dictionary<int, string>();
        await commitSyncHandler.CommitSyncAsync(
            workspaceId,
            contextId,
            repositoryId,
            cancellationToken,
            progress,
            (id, msg) =>
            {
                if (!string.IsNullOrWhiteSpace(msg))
                    repoErrors[id] = msg;
            },
            err => pageError = err,
            skipPush);

        if (repoErrors.Count > 0)
            return OperationResult.Fail("Pull failed.", repoErrors);
        if (!string.IsNullOrWhiteSpace(pageError))
            return OperationResult.Fail(pageError);

        return await WithIncomingRepositoriesAsync(
            OperationResult.Ok(), workspaceId, contextId, [repositoryId], progress, cancellationToken);
    }

    public async Task<PullBehindResult> PullBehindAsync(PullBehindRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        // Read on its own token: a cancellation is reported per repository, and for that they have to be known.
        var context = await contextResolver.GetRequiredAsync(request.ContextId, request.WorkspaceId, CancellationToken.None);
        var rows = (await linkListQueryService.GetAllSnapshotsAsync(request.WorkspaceId, request.ContextId, context.IsSpecialWorkspace, CancellationToken.None))
            .Where(row => request.RepositoryIds?.Contains(row.RepositoryId) != false)
            .Where(row => row.IncomingCommits > 0 || request.FetchErrors.ContainsKey(row.RepositoryId))
            .OrderBy(row => row.DependencyLevel ?? int.MaxValue)
            .ThenBy(row => row.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = new Dictionary<int, PullBehindRepository>();
        foreach (var row in rows)
        {
            var decision = RepositoryOperationPolicy.Evaluate(RepositoryOperation.Pull, RepositoryOperationScope.Bulk, row.ToPolicySubject(!context.IsSpecialWorkspace));
            if (!decision.IsAllowed)
                results[row.RepositoryId] = new(row.RepositoryId, row.RepositoryName, PullBehindOutcome.Skipped, $"Not pulled: {decision.Message}");
            else if (request.FetchErrors.TryGetValue(row.RepositoryId, out var fetchError))
                results[row.RepositoryId] = new(row.RepositoryId, row.RepositoryName, PullBehindOutcome.FetchFailed, PullBehindAnswers.FetchFailedMessage(fetchError));
        }

        var warnings = new List<string>();
        var toPull = rows.Where(row => !results.ContainsKey(row.RepositoryId)).ToDictionary(row => row.RepositoryId);
        if (toPull.Count > 0)
        {
            var started = 0;
            var (answers, refreshError) = await commitSyncHandler.PullOneByOneWithoutPushAsync(
                request.WorkspaceId,
                request.ContextId,
                [.. rows.Select(row => row.RepositoryId).Where(toPull.ContainsKey)],
                repositoryId => progress.Report($"Pulling {toPull[repositoryId].RepositoryName} ({++started} of {toPull.Count})..."),
                cancellationToken);
            foreach (var answer in answers)
                results[answer.RepositoryId] = PullBehindAnswers.Classify(toPull[answer.RepositoryId], answer);
            if (refreshError is not null)
                warnings.Add(refreshError);
        }

        var pulledIds = results.Values.Where(r => r.Outcome == PullBehindOutcome.Pulled).Select(r => r.RepositoryId).ToList();
        if (pulledIds.Count > 0 && context.IsSpecialWorkspace && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (request.AddIncomingRepositories)
                {
                    var added = await WithIncomingRepositoriesAsync(
                        OperationResult.Ok(), request.WorkspaceId, request.ContextId, pulledIds, progress, cancellationToken);
                    warnings.AddRange(added.Warnings ?? []);
                    warnings.AddRange(added.RepoErrors?.Values.Select(error => $"A repository the Workspace definition added could not be synced: {error}") ?? []);
                }
                else if (await incomingRepositories.DescribeMissingAsync(request.WorkspaceId, pulledIds, cancellationToken) is { } missing)
                {
                    warnings.Add(missing);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                warnings.Add("Cancelled before the repositories of the pulled Workspace definition were checked. Run Sync to add new ones.");
            }
        }

        return new PullBehindResult([.. rows.Select(row => results[row.RepositoryId])]) { Warnings = warnings };
    }

    public async Task<OperationResult> PullLevelAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string? pageError = null;
        var repoErrors = new Dictionary<int, string>();
        var skipped = await commitSyncHandler.CommitSyncLevelAsync(
            workspaceId,
            contextId,
            repositoryIds,
            cancellationToken,
            (completed, total) =>
            {
                progress.Report($"Pulled {completed} of {total}", completed, total);
                return Task.CompletedTask;
            },
            (id, msg) =>
            {
                if (!string.IsNullOrWhiteSpace(msg))
                    repoErrors[id] = msg;
            },
            err => pageError = err);

        // A repository whose pull failed or that the policy left out did not bring a new definition.
        var pulled = repositoryIds
            .Where(id => !repoErrors.ContainsKey(id) && skipped.All(skip => skip.RepositoryId != id))
            .ToList();
        var result = repoErrors.Count > 0
            ? OperationResult.Fail("Pull failed.", repoErrors) with { Skipped = skipped }
            : !string.IsNullOrWhiteSpace(pageError)
                ? OperationResult.Fail(pageError)
                : OperationResult.Ok() with { Skipped = skipped };
        if (!string.IsNullOrWhiteSpace(pageError) && repoErrors.Count == 0)
            return result;

        return await WithIncomingRepositoriesAsync(result, workspaceId, contextId, pulled, progress, cancellationToken);
    }

    public async Task<OperationResult> UndoPushAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        bool keepChanges,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return OperationResult.Fail("Workspace not found.");

        var repos = workspace.Repositories.ToList();

        // The shared WorkspaceRepositoryLink row's OutgoingCommits/BranchName/CheckedOutTag are only kept in
        // sync for the special Workspace context (see WorkspaceRepositoryStateWriter.ApplyAsync). For a Feature
        // context those fields live in WorkspaceRepositoryContextState instead, so without this overlay the
        // handler's "has outgoing commits" filter sees stale/zero values and silently undoes nothing.
        var contextInfo = await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken);
        IReadOnlyList<RepositorySkip> skipped = [];
        if (!contextInfo.IsSpecialWorkspace)
        {
            // Read-only repositories and those on a tag have nothing to undo and stay unnamed, as before.
            skipped = [.. (await operationPolicy.PartitionAsync(workspaceId, contextId, RepositoryOperation.UndoPush, cancellationToken: cancellationToken)).Skipped
                .Where(skip => skip.Reason == RepositoryOperationReason.NotInFeature)];
            var liveByRepoId = (await linkListQueryService.GetAllSnapshotsAsync(
                    workspaceId, contextId, isSpecialWorkspace: false, cancellationToken))
                .ToDictionary(dto => dto.RepositoryId);

            // The snapshots are the members of the Feature. Any other repository would keep the outgoing commits of the main
            // checkout, and they are not this Feature's to undo.
            repos.RemoveAll(wr => !liveByRepoId.ContainsKey(wr.RepositoryId));
            foreach (var wr in repos)
            {
                var live = liveByRepoId[wr.RepositoryId];
                wr.BranchName = live.BranchName;
                wr.CheckedOutTag = live.CheckedOutTag;
                wr.OutgoingCommits = live.OutgoingCommits;
            }
        }

        var results = await undoPushHandler.RunUndoPushAsync(
            workspaceId,
            contextId,
            repos,
            keepChanges,
            progress,
            cancellationToken);

        var errors = results
            .Where(r => !r.Success && !string.IsNullOrWhiteSpace(r.Error))
            .ToDictionary(r => r.RepositoryId, r => r.Error!);

        return (errors.Count == 0
            ? OperationResult.Ok()
            : OperationResult.Fail("Undo push failed for one or more repositories.", errors)) with { Skipped = skipped };
    }

    public async Task<OperationResult> QuickFetchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int>? repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var errors = await workspaceGitService.QuickFetchAsync(
            workspaceId,
            contextId,
            repositoryIds,
            onProgress: (done, total) => progress.Report($"Fetched {done} of {total}", done, total),
            cancellationToken);
        return errors.Count == 0
            ? OperationResult.Ok()
            : OperationResult.Fail("Fetch failed.", errors);
    }
}
