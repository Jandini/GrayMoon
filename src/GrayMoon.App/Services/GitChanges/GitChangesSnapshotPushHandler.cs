using System.Diagnostics;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Persists a Worker-pushed Git Changes snapshot (rejecting versions older than or equal to what is
/// already persisted), then broadcasts. Context tables are always written. Legacy special-Workspace
/// tables are written only when <see cref="GitChangesOptions.WriteLegacyGitChangesTables"/> is on.
/// </summary>
public sealed class GitChangesSnapshotPushHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IHubContext<WorkspaceSyncHub> hubContext,
    ILogger<GitChangesSnapshotPushHandler> logger,
    IGitChangesLineStatsRefresh lineStatsRefresh,
    IWorkspaceHookContextAttributor attributor,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkspaceGitChangesNotifier notifier,
    IOptions<GitChangesOptions> gitChangesOptions,
    GrayMoon.App.Services.Workspaces.IRepositoryStateDriftMonitor? driftMonitor = null)
{
    /// <summary>Each id is one SQL parameter, and SQLite limits the parameters of a statement.</summary>
    private const int IdsPerDelete = 500;

    public async Task HandleAsync(GitChangesSnapshotNotification notification, CancellationToken cancellationToken)
    {
        var options = gitChangesOptions.Value;
        var pathCount = notification.Snapshot.Changes.Count;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var workspaceRepository = await db.WorkspaceRepositories
            .FirstOrDefaultAsync(
                wr => wr.WorkspaceId == notification.WorkspaceId && wr.RepositoryId == notification.RepositoryId,
                cancellationToken);

        if (workspaceRepository == null)
        {
            logger.LogWarning(
                "GitChangesSnapshotUpdated: workspace {WorkspaceId} repo {RepositoryId} not found",
                notification.WorkspaceId,
                notification.RepositoryId);
            return;
        }

        var contextId = await attributor.ResolveAsync(
            notification.WorkspaceId,
            notification.RepositoryId,
            notification.RepositoryPath,
            cancellationToken: cancellationToken);
        if (contextId is null)
        {
            logger.LogWarning(
                "GitChangesSnapshotUpdated: skipping write for unknown path {RepositoryPath} workspace {WorkspaceId} repo {RepositoryId}",
                notification.RepositoryPath, notification.WorkspaceId, notification.RepositoryId);
            return;
        }

        var contextInfo = await contextResolver.GetRequiredAsync(contextId.Value, notification.WorkspaceId, cancellationToken);
        var snapshot = notification.Snapshot;

        var existingContext = await db.WorkspaceGitContextRepositoryStatuses
            .FirstOrDefaultAsync(
                s => s.WorkspaceFeatureContextId == contextId.Value.Value
                     && s.WorkspaceRepositoryId == workspaceRepository.WorkspaceRepositoryId,
                cancellationToken);

        // Every scan that is not older than the stored one says what is checked out now, also when it brings no
        // new status (the periodic audit of an unchanged repository): the drift monitor compares it with the stored
        // repository state, which a lost Git hook leaves behind.
        if (existingContext == null || snapshot.Version >= existingContext.SnapshotVersion)
        {
            driftMonitor?.Observe(new GrayMoon.App.Services.Workspaces.RepositoryCheckoutObservation(
                notification.WorkspaceId,
                contextId.Value,
                notification.RepositoryId,
                workspaceRepository.WorkspaceRepositoryId,
                snapshot.IsUnbornBranch ? null : snapshot.HeadCommit,
                snapshot.BranchName,
                snapshot.IsDetachedHead));
        }

        if (existingContext != null && snapshot.Version <= existingContext.SnapshotVersion)
        {
            // The same snapshot arrives from both the Worker push and the scan response; an equal version is a duplicate, only a lower one is stale.
            logger.Log(snapshot.Version == existingContext.SnapshotVersion ? LogLevel.Debug : LogLevel.Information,
                "[GCDiag] GitChangesSnapshotUpdated: rejected stale or duplicate context snapshot version {IncomingVersion} <= persisted {PersistedVersion} (workspace={WorkspaceId}, repo={RepositoryId}, path={RepositoryPath})",
                snapshot.Version, existingContext.SnapshotVersion, notification.WorkspaceId, notification.RepositoryId, notification.RepositoryPath);
            return;
        }

        var writeLegacy = options.WriteLegacyGitChangesTables && contextInfo.IsSpecialWorkspace;

        // Legacy table version gate only while dual-write is on for the special Workspace. The context tables are the
        // source of truth and already accepted this version, so a legacy row that is ahead (the flag was off for a
        // while, or the row is left over) skips only the legacy write. Returning here would drop the context write.
        WorkspaceGitRepositoryStatus? existingLegacy = null;
        if (writeLegacy)
        {
            existingLegacy = await db.WorkspaceGitRepositoryStatuses
                .FirstOrDefaultAsync(s => s.WorkspaceRepositoryId == workspaceRepository.WorkspaceRepositoryId, cancellationToken);
            if (existingLegacy != null && snapshot.Version <= existingLegacy.SnapshotVersion)
            {
                logger.LogInformation(
                    "[GCDiag] GitChangesSnapshotUpdated: legacy tables not written, snapshot version {IncomingVersion} <= persisted legacy {PersistedVersion}; context tables are still written (workspace={WorkspaceId}, repo={RepositoryId})",
                    snapshot.Version, existingLegacy.SnapshotVersion, notification.WorkspaceId, notification.RepositoryId);
                writeLegacy = false;
                existingLegacy = null;
            }
        }

        var stagedCount = snapshot.Changes.Count(c => c.IsStaged);
        var changedCount = snapshot.Changes.Count(c => c.IsChanged);
        var conflictCount = snapshot.Changes.Count(c => c.IsConflicted);

        if (existingContext == null)
        {
            existingContext = new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = contextId.Value.Value,
                WorkspaceRepositoryId = workspaceRepository.WorkspaceRepositoryId
            };
            db.WorkspaceGitContextRepositoryStatuses.Add(existingContext);
        }

        ApplyStatus(existingContext, snapshot, stagedCount, changedCount, conflictCount);

        // Computed from the persisted values (line stats may carry over from the previous row), so equal digests
        // mean the page would paint exactly what it already shows.
        var contentDigest = GitChangesContentDigest.Compute(
            snapshot.Changes,
            existingContext.BranchName,
            existingContext.HeadCommit,
            existingContext.IsDetachedHead,
            existingContext.IsUnbornBranch,
            existingContext.IsMerging,
            existingContext.IsRebasing,
            existingContext.IsCherryPicking,
            existingContext.StagedCount,
            existingContext.ChangedCount,
            existingContext.ConflictCount,
            existingContext.Insertions,
            existingContext.Deletions,
            existingContext.StagedInsertions,
            existingContext.StagedDeletions);
        existingContext.ContentDigest = contentDigest;
        existingContext.PathCount = pathCount;

        if (writeLegacy)
        {
            if (existingLegacy == null)
            {
                existingLegacy = new WorkspaceGitRepositoryStatus
                {
                    WorkspaceRepositoryId = workspaceRepository.WorkspaceRepositoryId
                };
                db.WorkspaceGitRepositoryStatuses.Add(existingLegacy);
            }

            ApplyLegacyStatus(existingLegacy, snapshot, stagedCount, changedCount, conflictCount);
        }

        var rows = snapshot.Changes.Select(GitChangesRow.Of).ToList();

        // Everything above is computed before the transaction: while it is open, every other write of the App waits.
        // Inside it only the stored rows are read and the differences written.
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await StoreContextRowsAsync(db, contextId.Value.Value, workspaceRepository.WorkspaceRepositoryId, rows, cancellationToken);
            if (writeLegacy)
                await StoreLegacyRowsAsync(db, workspaceRepository.WorkspaceRepositoryId, rows, cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
            // Also when no row differs: a second save of a changed file leaves its row as it was, and the readers
            // (Documents, the check before an AI text is applied, sinceRevision) go by the revision and the scan time.
            await ContextStateRevision.BumpAsync(db, contextId.Value.Value, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        notifier.Publish(notification.WorkspaceId, contextId.Value.Value);

        await hubContext.Clients.All.SendAsync(
            "ContextGitChangesUpdated",
            notification.WorkspaceId,
            contextId.Value.Value,
            notification.RepositoryId,
            contentDigest,
            cancellationToken: cancellationToken);

        if (writeLegacy)
        {
            await hubContext.Clients.All.SendAsync(
                "GitChangesUpdated",
                notification.WorkspaceId,
                notification.RepositoryId,
                cancellationToken: cancellationToken);
        }

        if (!snapshot.Insertions.HasValue
            && !snapshot.Deletions.HasValue
            && (changedCount > 0 || stagedCount > 0))
        {
            lineStatsRefresh.RequestRepository(notification.WorkspaceId, notification.RepositoryId, contextId.Value);
        }

        logger.LogDebug(
            "[GCDiag] GitChangesSnapshotUpdated persisted: workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, version={Version}",
            notification.WorkspaceId, contextId.Value.Value, notification.RepositoryId, snapshot.Version);
    }

    private static async Task StoreContextRowsAsync(
        AppDbContext db, int contextId, int workspaceRepositoryId, IReadOnlyList<GitChangesRow> rows, CancellationToken cancellationToken)
    {
        var owned = db.WorkspaceGitContextChangeEntries
            .Where(e => e.WorkspaceFeatureContextId == contextId && e.WorkspaceRepositoryId == workspaceRepositoryId);
        var stored = await owned.AsNoTracking()
            .Select(e => new StoredGitChangesRow(
                e.WorkspaceGitContextChangeEntryId,
                new GitChangesRow(e.Path, e.OriginalPath, e.IndexChange, e.WorktreeChange, e.IsTracked, e.IsConflicted, e.IsSubmodule)))
            .ToListAsync(cancellationToken);
        var diff = GitChangesRowDiff.Compute(stored, rows);

        if (diff.RemovedIds.Count > 0 && diff.RemovedIds.Count == stored.Count)
        {
            await owned.ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            foreach (var ids in diff.RemovedIds.Chunk(IdsPerDelete))
                await owned.Where(e => ids.Contains(e.WorkspaceGitContextChangeEntryId)).ExecuteDeleteAsync(cancellationToken);
        }

        db.WorkspaceGitContextChangeEntries.AddRange(diff.Added.Select(row => row.ToContextEntry(contextId, workspaceRepositoryId)));
    }

    private static async Task StoreLegacyRowsAsync(
        AppDbContext db, int workspaceRepositoryId, IReadOnlyList<GitChangesRow> rows, CancellationToken cancellationToken)
    {
        var owned = db.WorkspaceGitChangeEntries.Where(e => e.WorkspaceRepositoryId == workspaceRepositoryId);
        var stored = await owned.AsNoTracking()
            .Select(e => new StoredGitChangesRow(
                e.WorkspaceGitChangeEntryId,
                new GitChangesRow(e.Path, e.OriginalPath, e.IndexChange, e.WorktreeChange, e.IsTracked, e.IsConflicted, e.IsSubmodule)))
            .ToListAsync(cancellationToken);
        var diff = GitChangesRowDiff.Compute(stored, rows);

        if (diff.RemovedIds.Count > 0 && diff.RemovedIds.Count == stored.Count)
        {
            await owned.ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            foreach (var ids in diff.RemovedIds.Chunk(IdsPerDelete))
                await owned.Where(e => ids.Contains(e.WorkspaceGitChangeEntryId)).ExecuteDeleteAsync(cancellationToken);
        }

        db.WorkspaceGitChangeEntries.AddRange(diff.Added.Select(row => row.ToLegacyEntry(workspaceRepositoryId)));
    }

    private static void ApplyStatus(
        WorkspaceGitContextRepositoryStatus existing,
        GitChangeSnapshot snapshot,
        int stagedCount,
        int changedCount,
        int conflictCount)
    {
        existing.SnapshotVersion = snapshot.Version;
        existing.BranchName = snapshot.BranchName;
        existing.HeadCommit = snapshot.HeadCommit;
        existing.IsDetachedHead = snapshot.IsDetachedHead;
        existing.IsUnbornBranch = snapshot.IsUnbornBranch;
        existing.IsMerging = snapshot.IsMerging;
        existing.IsRebasing = snapshot.IsRebasing;
        existing.IsCherryPicking = snapshot.IsCherryPicking;
        existing.StagedCount = stagedCount;
        existing.ChangedCount = changedCount;
        existing.ConflictCount = conflictCount;
        existing.Insertions = snapshot.Insertions.HasValue
            ? snapshot.Insertions
            : changedCount == 0 ? 0 : existing.Insertions;
        existing.Deletions = snapshot.Deletions.HasValue
            ? snapshot.Deletions
            : changedCount == 0 ? 0 : existing.Deletions;
        existing.StagedInsertions = snapshot.StagedInsertions.HasValue
            ? snapshot.StagedInsertions
            : stagedCount == 0 ? 0 : existing.StagedInsertions;
        existing.StagedDeletions = snapshot.StagedDeletions.HasValue
            ? snapshot.StagedDeletions
            : stagedCount == 0 ? 0 : existing.StagedDeletions;
        existing.WorkerScannedAt = snapshot.ScannedAt;
        existing.PersistedAt = DateTimeOffset.UtcNow;
        existing.LastErrorCode = null;
        existing.LastErrorMessage = null;
    }

    private static void ApplyLegacyStatus(
        WorkspaceGitRepositoryStatus existing,
        GitChangeSnapshot snapshot,
        int stagedCount,
        int changedCount,
        int conflictCount)
    {
        existing.SnapshotVersion = snapshot.Version;
        existing.BranchName = snapshot.BranchName;
        existing.HeadCommit = snapshot.HeadCommit;
        existing.IsDetachedHead = snapshot.IsDetachedHead;
        existing.IsUnbornBranch = snapshot.IsUnbornBranch;
        existing.IsMerging = snapshot.IsMerging;
        existing.IsRebasing = snapshot.IsRebasing;
        existing.IsCherryPicking = snapshot.IsCherryPicking;
        existing.StagedCount = stagedCount;
        existing.ChangedCount = changedCount;
        existing.ConflictCount = conflictCount;
        existing.Insertions = snapshot.Insertions.HasValue
            ? snapshot.Insertions
            : changedCount == 0 ? 0 : existing.Insertions;
        existing.Deletions = snapshot.Deletions.HasValue
            ? snapshot.Deletions
            : changedCount == 0 ? 0 : existing.Deletions;
        existing.StagedInsertions = snapshot.StagedInsertions.HasValue
            ? snapshot.StagedInsertions
            : stagedCount == 0 ? 0 : existing.StagedInsertions;
        existing.StagedDeletions = snapshot.StagedDeletions.HasValue
            ? snapshot.StagedDeletions
            : stagedCount == 0 ? 0 : existing.StagedDeletions;
        existing.WorkerScannedAt = snapshot.ScannedAt;
        existing.PersistedAt = DateTimeOffset.UtcNow;
        existing.LastErrorCode = null;
        existing.LastErrorMessage = null;
    }
}
