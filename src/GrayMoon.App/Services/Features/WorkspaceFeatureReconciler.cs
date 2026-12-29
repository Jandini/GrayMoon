using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// Reconciles stuck Feature lifecycle rows and worktree inventory when the Worker connects.
/// Never deletes worktrees or takes a structural lock.
/// </summary>
public sealed class WorkspaceFeatureReconciler(
    IServiceScopeFactory scopeFactory,
    WorkerConnectionTracker connectionTracker,
    IWorkspaceOperationLock operationLock,
    HostInfoCache hostInfo,
    ILogger<WorkspaceFeatureReconciler> logger,
    IFeatureRemovalQueue? removalQueue = null) : IWorkspaceFeatureReconciler, IHostedService
{
    internal const string InterruptedCreating = "Interrupted while creating";
    internal const string InterruptedRemoving = "Interrupted while removing";

    public event Action? PassEnded;

    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private readonly object _throttleLock = new();
    private DateTime _lastReconcileUtc = DateTime.MinValue;

    /// <summary>Minimum gap between reconciles. Overridable in tests.</summary>
    internal TimeSpan ReconcileMinInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Max concurrent Worker commands during one reconcile. Overridable in tests.</summary>
    internal int WorkerCallParallelism { get; set; } = 4;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        connectionTracker.OnStateChanged(OnWorkerStateChanged);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        connectionTracker.RemoveStateChanged(OnWorkerStateChanged);
        return Task.CompletedTask;
    }

    private void OnWorkerStateChanged(WorkerConnectionState state)
    {
        if (state != WorkerConnectionState.Online)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await ReconcileAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Feature reconcile failed after Worker connect");
            }
        });
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (!_reconcileGate.Wait(0))
            return;

        try
        {
            lock (_throttleLock)
            {
                var elapsed = DateTime.UtcNow - _lastReconcileUtc;
                if (_lastReconcileUtc != DateTime.MinValue && elapsed < ReconcileMinInterval)
                    return;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var workerBridge = scope.ServiceProvider.GetRequiredService<IWorkerBridge>();
            if (!workerBridge.IsWorkerConnected)
                return;

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            var pathResolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
            var contextResolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();

            var startedAt = Stopwatch.GetTimestamp();
            logger.LogInformation("Feature Reconcile started.");
            var counts = new ReconcileCounts();
            try
            {
                counts.Interrupted = await InterruptStuckFeaturesAsync(dbFactory, cancellationToken);
                await ReconcileWorktreesAsync(dbFactory, pathResolver, contextResolver, workerBridge, counts, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Feature Reconcile finished. DurationMs={DurationMs} Outcome={Outcome}",
                    (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                    ex is OperationCanceledException ? "Cancelled" : "Failed");
                throw;
            }

            logger.LogInformation(
                "Feature Reconcile finished. DurationMs={DurationMs} Outcome={Outcome} Interrupted={Interrupted} Recovered={Recovered} MissingWorktrees={MissingWorktrees} UntrackedWorktrees={UntrackedWorktrees} FailedWorkspaces={FailedWorkspaces}",
                (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                counts.FailedWorkspaces == 0 ? "Succeeded" : "PartlyFailed",
                counts.Interrupted,
                counts.Recovered,
                counts.MissingWorktrees,
                counts.UntrackedWorktrees,
                counts.FailedWorkspaces);

            // A pass that is not complete does not keep the next connect from trying again.
            if (counts.FailedWorkspaces > 0)
                return;

            lock (_throttleLock)
                _lastReconcileUtc = DateTime.UtcNow;
        }
        finally
        {
            _reconcileGate.Release();
            Listeners.Tell(PassEnded, listener => listener(), logger);
        }
    }

    private sealed class ReconcileCounts
    {
        public int Interrupted;
        public int Recovered;
        public int MissingWorktrees;
        public int UntrackedWorktrees;
        public int FailedWorkspaces;
    }

    private async Task<int> InterruptStuckFeaturesAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var stuck = await db.WorkspaceFeatures
            .Where(f => f.LifecycleState == WorkspaceFeatureLifecycleState.Creating
                || f.LifecycleState == WorkspaceFeatureLifecycleState.Removing)
            .ToListAsync(cancellationToken);

        // A queued Remove takes no Workspace lock, so "not structurally busy" does not mean nobody owns this
        // Feature. One that is queued or being removed right now is not interrupted (review 2026-11-10).
        var stuckIds = stuck.Select(f => f.WorkspaceFeatureId).ToList();
        var contextIdByFeatureId = new Dictionary<int, int>();
        if (stuckIds.Count > 0)
        {
            var contexts = await db.WorkspaceFeatureContexts.AsNoTracking()
                .Where(c => c.WorkspaceFeatureId != null && stuckIds.Contains(c.WorkspaceFeatureId.Value))
                .Select(c => new { FeatureId = c.WorkspaceFeatureId!.Value, c.WorkspaceFeatureContextId })
                .ToListAsync(cancellationToken);
            foreach (var context in contexts)
                contextIdByFeatureId[context.FeatureId] = context.WorkspaceFeatureContextId;
        }

        var interrupted = 0;
        foreach (var feature in stuck)
        {
            if (operationLock.IsWorkspaceStructurallyBusy(feature.WorkspaceId))
                continue;
            if (contextIdByFeatureId.TryGetValue(feature.WorkspaceFeatureId, out var contextId)
                && IsRemovalPending(contextId))
                continue;

            var message = feature.LifecycleState == WorkspaceFeatureLifecycleState.Creating
                ? InterruptedCreating
                : InterruptedRemoving;
            // The creation was one of the whole Workspace: a repository it did not reach is missing, not "being added". It is
            // in the same save as the state of the Feature.
            if (feature.LifecycleState == WorkspaceFeatureLifecycleState.Creating)
            {
                foreach (var row in await db.WorkspaceFeatureRepositories
                    .Where(r => r.WorkspaceFeatureContextId == contextId && r.State != WorkspaceFeatureRepositoryState.Ready)
                    .ToListAsync(cancellationToken))
                    row.State = WorkspaceFeatureRepositoryState.NeedsRepair;
            }

            feature.LifecycleState = WorkspaceFeatureLifecycleState.NeedsRepair;
            feature.LastError = message;
            feature.UpdatedAt = DateTime.UtcNow;
            interrupted++;
            logger.LogWarning(
                "Feature Reconcile marked an interrupted Feature NeedsRepair. WorkspaceId={WorkspaceId} FeatureId={FeatureId} FeatureName={FeatureName} Reason={Reason}",
                feature.WorkspaceId, feature.WorkspaceFeatureId, feature.Name, message);
        }

        if (interrupted > 0)
            await db.SaveChangesAsync(cancellationToken);
        return interrupted;
    }

    private async Task ReconcileWorktreesAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        IWorkspaceContextPathResolver pathResolver,
        IWorkspaceFeatureContextResolver contextResolver,
        IWorkerBridge workerBridge,
        ReconcileCounts counts,
        CancellationToken cancellationToken)
    {
        List<WorkspaceFeatureContext> featureContexts;
        Dictionary<int, Workspace> workspaces;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            featureContexts = await db.WorkspaceFeatureContexts
                .AsNoTracking()
                .Include(c => c.WorkspaceFeature)
                .Include(c => c.FeatureRepositories)
                .Where(c => c.Kind == WorkspaceFeatureContextKind.Feature && c.WorkspaceFeature != null)
                .ToListAsync(cancellationToken);
            if (featureContexts.Count == 0)
                return;

            var workspaceIds = featureContexts.Select(c => c.WorkspaceId).Distinct().ToList();
            workspaces = await db.Workspaces
                .AsNoTracking()
                .Where(w => workspaceIds.Contains(w.WorkspaceId))
                .ToDictionaryAsync(w => w.WorkspaceId, cancellationToken);
        }

        foreach (var workspaceGroup in featureContexts.GroupBy(c => c.WorkspaceId))
        {
            if (operationLock.IsWorkspaceStructurallyBusy(workspaceGroup.Key))
                continue;
            if (!workspaces.TryGetValue(workspaceGroup.Key, out var workspace))
                continue;

            try
            {
                await ReconcileWorkspaceAsync(
                    dbFactory, pathResolver, contextResolver, workerBridge, workspace, [.. workspaceGroup], featureContexts, workspaces, counts, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The other Workspaces do not depend on this one, which can have been deleted meanwhile.
                counts.FailedWorkspaces++;
                logger.LogWarning(ex, "Feature Reconcile could not finish a Workspace. WorkspaceId={WorkspaceId}", workspaceGroup.Key);
            }
        }
    }

    private async Task ReconcileWorkspaceAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        IWorkspaceContextPathResolver pathResolver,
        IWorkspaceFeatureContextResolver contextResolver,
        IWorkerBridge workerBridge,
        Workspace workspace,
        IReadOnlyList<WorkspaceFeatureContext> ownContexts,
        IReadOnlyList<WorkspaceFeatureContext> allContexts,
        IReadOnlyDictionary<int, Workspace> workspaces,
        ReconcileCounts counts,
        CancellationToken cancellationToken)
    {
        var workspaceId = workspace.WorkspaceId;
        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, WorkerCallParallelism),
            CancellationToken = cancellationToken,
        };
        var repoIds = ownContexts.SelectMany(c => c.FeatureRepositories).Select(r => r.WorkspaceRepositoryId).Distinct().ToList();
        var special = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);

        var listByRepoId = new ConcurrentDictionary<int, IReadOnlyList<GitWorktreeInfo>>();
        await Parallel.ForEachAsync(repoIds, parallel, async (repoId, ct) =>
        {
            if (await SafeMainPathAsync(pathResolver, special, repoId, ct) is not { } mainPath)
                return;

            try
            {
                var listResp = await workerBridge.SendCommandAsync(WorkerHubMethods.ListGitWorktrees, new { mainRepositoryPath = mainPath }, ct);
                if (!listResp.Success || listResp.Data is null)
                    return;

                if (WorkerResponseJson.DeserializeWorkerResponse<ListWorktreesWorkerResponse>(listResp.Data)?.Worktrees is { } worktrees)
                    listByRepoId[repoId] = worktrees;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Reconcile ListGitWorktrees failed for workspace {WorkspaceId} repo {RepoId}", workspaceId, repoId);
            }
        });

        // Judged from successful lists only. A registered worktree can still be unfinished or without its folder.
        var listed = ownContexts
            .Where(c => !IsRemovalPending(c.WorkspaceFeatureContextId))
            .SelectMany(c => c.FeatureRepositories)
            .Where(row => listByRepoId.ContainsKey(row.WorkspaceRepositoryId))
            .Select(row => (Row: row, Registered: FindRegistered(listByRepoId[row.WorkspaceRepositoryId], row.WorktreePath)))
            .ToList();
        var marksMissingFolders = listed.Any(l => l is { Row.State: WorkspaceFeatureRepositoryState.Ready, Registered: not null })
            && await DoesGitMarkMissingFoldersAsync(workerBridge, cancellationToken);
        var answers = new ConcurrentDictionary<int, WorktreeReadiness>();
        await Parallel.ForEachAsync(
            listed.Where(l => HasToBeAsked(l.Row.State, l.Registered, marksMissingFolders)).Select(l => l.Row),
            parallel,
            async (row, ct) => answers[row.WorkspaceFeatureRepositoryId] = await WorktreeReadiness.AskAsync(
                workerBridge,
                logger,
                await SafeMainPathAsync(pathResolver, special, row.WorkspaceRepositoryId, ct),
                row.WorktreePath,
                ct));

        foreach (var featureContext in ownContexts)
            await StoreReadinessAsync(dbFactory, featureContext, answers, counts, cancellationToken);

        await StoreUntrackedWorktreesAsync(dbFactory, workspace, [.. listByRepoId.Values], allContexts, workspaces, counts, cancellationToken);
    }

    private async Task StoreReadinessAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        WorkspaceFeatureContext featureContext,
        IReadOnlyDictionary<int, WorktreeReadiness> answers,
        ReconcileCounts counts,
        CancellationToken cancellationToken)
    {
        var known = featureContext.FeatureRepositories
            .Where(r => answers.TryGetValue(r.WorkspaceFeatureRepositoryId, out var answer) && answer.State != WorktreeReadinessState.NotKnown)
            .ToDictionary(r => r.WorkspaceFeatureRepositoryId);
        if (known.Count == 0)
            return;

        var contextId = featureContext.WorkspaceFeatureContextId;
        var stored = new List<(int WorkspaceRepositoryId, WorktreeReadiness Answer)>();
        var isStored = await TryStoreAsync(dbFactory, featureContext, async (db, feature) =>
        {
            var ids = known.Keys.ToList();
            var withState = await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == contextId)
                .Select(s => s.WorkspaceRepositoryId).ToListAsync(cancellationToken);
            foreach (var row in await db.WorkspaceFeatureRepositories.Where(r => ids.Contains(r.WorkspaceFeatureRepositoryId)).ToListAsync(cancellationToken))
            {
                var answer = answers[row.WorkspaceFeatureRepositoryId];
                if (row.State != known[row.WorkspaceFeatureRepositoryId].State)
                    continue;

                if (answer.State == WorktreeReadinessState.Ready)
                {
                    // Without a state row nothing of the repository is stored. Repair reads it before it is a member.
                    if (row.State == WorkspaceFeatureRepositoryState.Ready || !withState.Contains(row.WorkspaceRepositoryId))
                        continue;
                    row.State = WorkspaceFeatureRepositoryState.Ready;
                    row.LastError = null;
                    stored.Add((row.WorkspaceRepositoryId, answer));
                    continue;
                }

                // What an operation recorded says more than what is found now.
                if (row.State == WorkspaceFeatureRepositoryState.NeedsRepair && !string.IsNullOrWhiteSpace(row.LastError))
                    continue;

                row.State = WorkspaceFeatureRepositoryState.NeedsRepair;
                row.LastError = answer.Reason;
                stored.Add((row.WorkspaceRepositoryId, answer));
                if (feature.LifecycleState == WorkspaceFeatureLifecycleState.Ready
                    || (feature.LifecycleState == WorkspaceFeatureLifecycleState.NeedsRepair && string.IsNullOrWhiteSpace(feature.LastError)))
                {
                    feature.LifecycleState = WorkspaceFeatureLifecycleState.NeedsRepair;
                    feature.LastError = answer.Reason;
                    feature.UpdatedAt = DateTime.UtcNow;
                }
            }

            return stored.Count > 0;
        }, cancellationToken);
        if (!isStored)
            return;

        foreach (var (workspaceRepositoryId, answer) in stored)
        {
            if (answer.State == WorktreeReadinessState.Ready)
            {
                counts.Recovered++;
                logger.LogDebug(
                    "Feature Reconcile found a finished worktree and marked the repository Ready. WorkspaceId={WorkspaceId} FeatureId={FeatureId} FeatureName={FeatureName} WorkspaceRepositoryId={WorkspaceRepositoryId}",
                    featureContext.WorkspaceId, featureContext.WorkspaceFeatureId, featureContext.WorkspaceFeature!.Name, workspaceRepositoryId);
                continue;
            }

            counts.MissingWorktrees++;
            logger.LogWarning(
                "Feature Reconcile found a worktree that is not ready. WorkspaceId={WorkspaceId} FeatureId={FeatureId} FeatureName={FeatureName} WorkspaceRepositoryId={WorkspaceRepositoryId} Reason={Reason}",
                featureContext.WorkspaceId, featureContext.WorkspaceFeatureId, featureContext.WorkspaceFeature!.Name, workspaceRepositoryId, answer.Reason);
        }
    }

    /// <summary>Worktrees under the managed Feature storage root that no Feature has a row for.</summary>
    private async Task StoreUntrackedWorktreesAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        Workspace workspace,
        IReadOnlyList<IReadOnlyList<GitWorktreeInfo>> lists,
        IReadOnlyList<WorkspaceFeatureContext> allContexts,
        IReadOnlyDictionary<int, Workspace> workspaces,
        ReconcileCounts counts,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workspace.ManagedFeatureStorageRoot))
            return;

        bool IsOwner(WorkspaceFeatureContext context, string path) =>
            workspaces.TryGetValue(context.WorkspaceId, out var owner)
            && !string.IsNullOrWhiteSpace(owner.ManagedFeatureStorageRoot)
            && IsPathUnder(path, WorkerPath.Combine(owner.ManagedFeatureStorageRoot, context.WorkspaceFeature!.Name));

        var trackedPaths = allContexts.SelectMany(c => c.FeatureRepositories).Select(r => r.WorktreePath).ToList();
        var untracked = lists
            .SelectMany(worktrees => worktrees)
            .Where(wt => !wt.IsBare && !string.IsNullOrWhiteSpace(wt.WorktreePath)
                && IsPathUnder(wt.WorktreePath, workspace.ManagedFeatureStorageRoot)
                && !trackedPaths.Any(p => PathsEqualNormalized(p, wt.WorktreePath)))
            .Select(wt => wt.WorktreePath!)
            .DistinctBy(NormalizePathKey, StringComparer.OrdinalIgnoreCase);
        foreach (var path in untracked)
        {
            counts.UntrackedWorktrees++;
            if (allContexts.FirstOrDefault(c => IsOwner(c, path)) is not { } owner)
            {
                logger.LogWarning("Untracked worktree under Feature storage root with no Feature record: {WorktreePath}", path);
                continue;
            }

            await TryStoreAsync(dbFactory, owner, (_, feature) =>
            {
                feature.LifecycleState = WorkspaceFeatureLifecycleState.NeedsRepair;
                feature.LastError = UntrackedWorktreeError(path);
                feature.UpdatedAt = DateTime.UtcNow;
                return Task.FromResult(true);
            }, cancellationToken);
        }
    }

    /// <summary>
    /// Stores what was found about a Feature, but only while it is still the Feature that was read before the Worker was asked.
    /// An operation can have started, ended or deleted it since, and what that stored is its own. The write lock holds from the
    /// look at the Feature to the save, so nothing comes in between. False when nothing was stored.
    /// </summary>
    private async Task<bool> TryStoreAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        WorkspaceFeatureContext featureContext,
        Func<AppDbContext, WorkspaceFeature, Task<bool>> change,
        CancellationToken cancellationToken)
    {
        var read = featureContext.WorkspaceFeature!;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (operationLock.IsWorkspaceStructurallyBusy(featureContext.WorkspaceId) || IsRemovalPending(featureContext.WorkspaceFeatureContextId))
            return false;

        // Every operation sets UpdatedAt, so one that left the same state behind is seen too.
        var feature = await db.WorkspaceFeatures.FirstOrDefaultAsync(f => f.WorkspaceFeatureId == read.WorkspaceFeatureId, cancellationToken);
        if (feature is null || feature.LifecycleState != read.LifecycleState || feature.UpdatedAt != read.UpdatedAt)
            return false;
        // What a failed creation of chosen repositories left is removed as it is, and it never needs repair.
        if (feature.LifecycleState == WorkspaceFeatureLifecycleState.CreatingScoped)
            return false;
        if (!await change(db, feature))
            return false;

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        read.LifecycleState = feature.LifecycleState;
        read.UpdatedAt = feature.UpdatedAt;
        return true;
    }

    /// <summary>
    /// Whether the list of the host's git marks an entry without its folder, which git does since 2.31. GrayMoon works with
    /// older ones too. The version comes from the host check that the App keeps; an unknown one is not trusted.
    /// </summary>
    private async Task<bool> DoesGitMarkMissingFoldersAsync(IWorkerBridge workerBridge, CancellationToken cancellationToken)
    {
        var version = (await hostInfo.GetAsync(workerBridge, refresh: false, cancellationToken)).Read?.Versions.GitVersion;
        var parts = version?.Split('.') ?? [];
        return parts.Length >= 2
            && int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor)
            && (major, minor).CompareTo((2, 31)) >= 0;
    }

    private bool IsRemovalPending(int featureContextId) =>
        removalQueue?.IsPending(new WorkspaceFeatureContextId(featureContextId)) == true;

    /// <summary>
    /// The main checkout path, or null when the lookup failed. Null means "unknown": the readiness check then
    /// answers <see cref="WorktreeReadinessState.NotKnown"/> and the row is left as it is for this pass, never marked missing.
    /// </summary>
    private async Task<string?> SafeMainPathAsync(
        IWorkspaceContextPathResolver pathResolver,
        WorkspaceFeatureContextId special,
        int workspaceRepositoryId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await pathResolver.GetRepositoryPathAsync(special, workspaceRepositoryId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not resolve the main checkout path of workspace repository {WorkspaceRepositoryId}; its Feature worktree is not checked in this pass.", workspaceRepositoryId);
            return null;
        }
    }

    private static GitWorktreeInfo? FindRegistered(IReadOnlyList<GitWorktreeInfo> worktrees, string? expectedPath)
    {
        if (string.IsNullOrWhiteSpace(expectedPath))
            return null;

        foreach (var wt in worktrees)
        {
            if (PathsEqualNormalized(wt.WorktreePath, expectedPath))
                return wt;
        }

        return null;
    }

    /// <summary>
    /// Whether the Worker has to look at the worktree of a row. Git's list marks an entry whose folder or .git file is gone as
    /// prunable (<paramref name="marksMissingFolders"/>), but not when it is locked, so a Ready row with neither costs no
    /// further call. A NeedsRepair row that was never created has no entry; Repair creates it. A Pending row belongs to the
    /// step that adds the repository, which scans it and knows why it failed: it is neither asked about nor written.
    /// </summary>
    private static bool HasToBeAsked(WorkspaceFeatureRepositoryState state, GitWorktreeInfo? registered, bool marksMissingFolders) => state switch
    {
        WorkspaceFeatureRepositoryState.NeedsRepair => registered is not null,
        WorkspaceFeatureRepositoryState.Ready => !marksMissingFolders || registered is null or { IsPrunable: true } or { IsLocked: true },
        _ => false,
    };

    internal static string NormalizePathKey(string path) => WorkerPath.Normalize(path);

    internal static bool PathsEqualNormalized(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        return string.Equals(NormalizePathKey(left), NormalizePathKey(right), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsPathUnder(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            return false;

        var p = NormalizePathKey(path);
        var r = NormalizePathKey(root);
        var sep = WorkerPath.IsPosix(r) ? '/' : '\\';
        return p.Equals(r, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(r + sep, StringComparison.OrdinalIgnoreCase);
    }

    internal static string UntrackedWorktreeError(string path) =>
        $"Worktree {path} has no record in GrayMoon";

    private sealed class ListWorktreesWorkerResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("worktrees")]
        public List<GitWorktreeInfo>? Worktrees { get; set; }
    }
}
