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
/// A failed read is stored beside the last good result, in the context table only: nobody reads the error of the legacy one.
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
    GrayMoon.App.Services.Workspaces.IRepositoryStateDriftMonitor? driftMonitor = null,
    WorkspaceGitChangesListening? listening = null,
    IWorkspaceGitChangesMonitoringPause? monitoringPause = null)
{
    /// <summary>Each id is one SQL parameter, and SQLite limits the parameters of a statement.</summary>
    private const int IdsPerDelete = 500;

    private const int LongestErrorCode = 100;
    private const int LongestErrorMessage = 2000;

    public async Task HandleAsync(
        GitChangesSnapshotNotification notification, CancellationToken cancellationToken, ListeningPoint heardAt = default)
    {
        var options = gitChangesOptions.Value;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        if (await FindCheckoutAsync(
                db, "GitChangesSnapshotUpdated", notification.WorkspaceId, notification.RepositoryId, notification.RepositoryPath, cancellationToken)
            is not var (workspaceRepository, contextId))
        {
            return;
        }

        var contextInfo = await contextResolver.GetRequiredAsync(contextId, notification.WorkspaceId, cancellationToken);
        var snapshot = notification.Snapshot;

        var existingContext = await db.WorkspaceGitContextRepositoryStatuses
            .FirstOrDefaultAsync(
                s => s.WorkspaceFeatureContextId == contextId.Value
                     && s.WorkspaceRepositoryId == workspaceRepository.WorkspaceRepositoryId,
                cancellationToken);

        // Every scan that is not older than the stored one says what is checked out now, also when it brings no
        // new status (the periodic audit of an unchanged repository): the drift monitor compares it with the stored
        // repository state, which a lost Git hook leaves behind.
        if (existingContext == null || snapshot.Version >= existingContext.SnapshotVersion)
        {
            driftMonitor?.Observe(new GrayMoon.App.Services.Workspaces.RepositoryCheckoutObservation(
                notification.WorkspaceId,
                contextId,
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
            // The answer of a scan often comes after the push of the same snapshot, and only it knows when the scan was asked for.
            if (listening?.Note(contextId.Value, notification.RepositoryId, existingContext.SnapshotVersion, heardAt) == true)
            {
                notifier.Publish(notification.WorkspaceId, contextId.Value);
                await ForgetIfRemovedAsync();
            }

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

        var errorBefore = existingContext?.LastErrorCode;
        var headBefore = existingContext?.HeadCommit;
        if (existingContext == null)
        {
            existingContext = new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = contextId.Value,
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
        existingContext.PathCount = GitChangePaths.Count(snapshot.Changes);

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

        var files = snapshot.Changes.Select(change => (GitChangesRow.Of(change), change.Stamp)).ToList();

        // Everything above is computed before the transaction: while it is open, every other write of the App waits.
        // Inside it only the stored rows are read and the differences written.
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var isSameList = !await StoreContextRowsAsync(db, contextId.Value, workspaceRepository.WorkspaceRepositoryId, files, cancellationToken);
            // In this transaction, so nobody reads the new list with the version of the old one. Higher than every earlier one: a
            // snapshot that is not newer than the stored one was rejected above, also when the clock of the Worker went back.
            if (!isSameList || headBefore != snapshot.HeadCommit || existingContext.ContentVersion is null)
                existingContext.ContentVersion = snapshot.Version;
            if (writeLegacy)
                await StoreLegacyRowsAsync(db, workspaceRepository.WorkspaceRepositoryId, files, cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
            // Also when no row differs: a second save of a changed file whose stamp is not known leaves its row as it was, and the readers
            // (Documents, the check before an AI text is applied, sinceRevision) go by the revision and the scan time.
            await ContextStateRevision.BumpAsync(db, contextId.Value, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        // After the commit: a reader that still has the older status must not take it for a new one.
        var isNoted = listening?.Note(contextId.Value, notification.RepositoryId, snapshot.Version, heardAt) == true;
        notifier.Publish(notification.WorkspaceId, contextId.Value);

        await hubContext.Clients.All.SendAsync(
            "ContextGitChangesUpdated",
            notification.WorkspaceId,
            contextId.Value,
            notification.RepositoryId,
            // The digest is of the files and the state. A page that has the same one still has the error that went.
            errorBefore == existingContext.LastErrorCode ? contentDigest : null,
            cancellationToken: cancellationToken);

        if (writeLegacy)
        {
            await hubContext.Clients.All.SendAsync(
                "GitChangesUpdated",
                notification.WorkspaceId,
                notification.RepositoryId,
                cancellationToken: cancellationToken);
        }

        // A count that failed is not asked for again: the answer would come back here. The next change, refresh or visit does so.
        if (!snapshot.Insertions.HasValue
            && !snapshot.Deletions.HasValue
            && snapshot.LineStatsReason is null
            && (changedCount > 0 || stagedCount > 0))
        {
            lineStatsRefresh.RequestRepository(notification.WorkspaceId, notification.RepositoryId, contextId);
        }

        logger.LogDebug(
            "[GCDiag] GitChangesSnapshotUpdated persisted: workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, version={Version}",
            notification.WorkspaceId, contextId.Value, notification.RepositoryId, snapshot.Version);

        if (isNoted)
            await ForgetIfRemovedAsync();

        // The context can have been removed, and forgotten, since the status was stored. The last step: the status is stored and told already,
        // so a look that fails is no failure of it.
        async Task ForgetIfRemovedAsync()
        {
            try
            {
                if (!await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == contextId.Value, cancellationToken))
                    listening!.ForgetContext(contextId.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "[GCDiag] could not look whether the context still exists: workspace={WorkspaceId}, context={ContextId}",
                    notification.WorkspaceId, contextId.Value);
            }
        }
    }

    /// <summary>
    /// Stores that a checkout could not be read, and keeps everything of the last good read. A failure that is not newer than what is stored is
    /// dropped, and so is one of a paused context: nothing is known of it until the scan that the end of the pause asks for. The same failure again
    /// moves only its version: a repository that is not cloned fails at each read, and no reader has to read again for it.
    /// </summary>
    public async Task HandleFailureAsync(GitChangesScanFailedNotification failure, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        if (await FindCheckoutAsync(
                db, "GitChangesScanFailed", failure.WorkspaceId, failure.RepositoryId, failure.RepositoryPath, cancellationToken)
            is not var (workspaceRepository, contextId))
        {
            return;
        }

        var status = await db.WorkspaceGitContextRepositoryStatuses
            .FirstOrDefaultAsync(
                s => s.WorkspaceFeatureContextId == contextId.Value && s.WorkspaceRepositoryId == workspaceRepository.WorkspaceRepositoryId,
                cancellationToken);
        var isPaused = monitoringPause?.IsPaused(contextId.Value) == true;
        // Without a row there is no version, and that is below each one.
        if (isPaused || failure.Version <= status?.SnapshotVersion || failure.Version <= status?.LastErrorVersion)
        {
            logger.LogInformation(
                "[GCDiag] GitChangesScanFailed: not stored, version {IncomingVersion}, persisted {PersistedVersion}, persisted failure {FailureVersion}, paused {IsPaused} (workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, error={ErrorCode})",
                failure.Version, status?.SnapshotVersion, status?.LastErrorVersion, isPaused, failure.WorkspaceId, contextId.Value, failure.RepositoryId, failure.ErrorCode);
            return;
        }

        if (status == null)
        {
            status = new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = contextId.Value,
                WorkspaceRepositoryId = workspaceRepository.WorkspaceRepositoryId,
                PersistedAt = DateTimeOffset.UtcNow,
            };
            db.WorkspaceGitContextRepositoryStatuses.Add(status);
        }

        var (code, text) = (Shortened(failure.ErrorCode, LongestErrorCode), failure.ErrorMessage is { } message ? Shortened(message, LongestErrorMessage) : null);
        var isKnown = (status.LastErrorCode, status.LastErrorMessage) == (code, text);
        (status.LastErrorCode, status.LastErrorMessage, status.LastErrorVersion) = (code, text, failure.Version);
        if (isKnown)
        {
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.SaveChangesAsync(cancellationToken);
            await ContextStateRevision.BumpAsync(db, contextId.Value, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        notifier.Publish(failure.WorkspaceId, contextId.Value);
        // Without a digest: the files are the same, and the page has to read the error.
        await hubContext.Clients.All.SendAsync(
            "ContextGitChangesUpdated",
            failure.WorkspaceId,
            contextId.Value,
            failure.RepositoryId,
            (string?)null,
            cancellationToken: cancellationToken);

        logger.LogDebug(
            "[GCDiag] GitChangesScanFailed persisted: workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, version={Version}, error={ErrorCode}",
            failure.WorkspaceId, contextId.Value, failure.RepositoryId, failure.Version, failure.ErrorCode);
    }

    private static string Shortened(string text, int longest) => text.Length <= longest ? text : text[..longest];

    /// <summary>The repository and the context that a path belongs to; null, with a warning, when there is none.</summary>
    private async Task<(WorkspaceRepositoryLink Repository, WorkspaceFeatureContextId ContextId)?> FindCheckoutAsync(
        AppDbContext db, string source, int workspaceId, int repositoryId, string? repositoryPath, CancellationToken cancellationToken)
    {
        var workspaceRepository = await db.WorkspaceRepositories
            .FirstOrDefaultAsync(wr => wr.WorkspaceId == workspaceId && wr.RepositoryId == repositoryId, cancellationToken);
        if (workspaceRepository == null)
        {
            logger.LogWarning("{Source}: workspace {WorkspaceId} repo {RepositoryId} not found", source, workspaceId, repositoryId);
            return null;
        }

        var contextId = await attributor.ResolveAsync(workspaceId, repositoryId, repositoryPath, cancellationToken: cancellationToken);
        if (contextId is null)
        {
            logger.LogWarning(
                "{Source}: skipping write for unknown path {RepositoryPath} workspace {WorkspaceId} repo {RepositoryId}",
                source, repositoryPath, workspaceId, repositoryId);
            return null;
        }

        return (workspaceRepository, contextId.Value);
    }

    /// <returns>True when a row differed.</returns>
    private static async Task<bool> StoreContextRowsAsync(
        AppDbContext db, int contextId, int workspaceRepositoryId, IReadOnlyList<(GitChangesRow Row, GitFileStamp? Stamp)> files, CancellationToken cancellationToken)
    {
        var owned = db.WorkspaceGitContextChangeEntries
            .Where(e => e.WorkspaceFeatureContextId == contextId && e.WorkspaceRepositoryId == workspaceRepositoryId);
        var stored = await owned.AsNoTracking()
            .Select(e => new StoredGitChangesRow(
                e.WorkspaceGitContextChangeEntryId,
                new GitChangesRow(e.Path, e.OriginalPath, e.IndexChange, e.WorktreeChange, e.IsTracked, e.IsConflicted, e.IsSubmodule),
                e.FileWriteTicks == null || e.FileLength == null ? null : new GitFileStamp(e.FileWriteTicks.Value, e.FileLength.Value)))
            .ToListAsync(cancellationToken);
        var diff = GitChangesRowDiff.Compute(stored, files);

        if (diff.RemovedIds.Count > 0 && diff.RemovedIds.Count == stored.Count)
        {
            await owned.ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            foreach (var ids in diff.RemovedIds.Chunk(IdsPerDelete))
                await owned.Where(e => ids.Contains(e.WorkspaceGitContextChangeEntryId)).ExecuteDeleteAsync(cancellationToken);
        }

        foreach (var (id, stamp) in diff.Saved)
        {
            var row = db.Attach(new WorkspaceGitContextChangeEntry { WorkspaceGitContextChangeEntryId = id });
            row.Property(e => e.FileWriteTicks).CurrentValue = stamp?.WriteTicks;
            row.Property(e => e.FileLength).CurrentValue = stamp?.Length;
            // Said, not detected: a stamp that is not known any more is null, as in the new object.
            row.Property(e => e.FileWriteTicks).IsModified = true;
            row.Property(e => e.FileLength).IsModified = true;
        }

        db.WorkspaceGitContextChangeEntries.AddRange(diff.Added.Select(file => file.Row.ToContextEntry(contextId, workspaceRepositoryId, file.Stamp)));
        return !diff.IsEmpty;
    }

    private static async Task StoreLegacyRowsAsync(
        AppDbContext db, int workspaceRepositoryId, IReadOnlyList<(GitChangesRow Row, GitFileStamp? Stamp)> files, CancellationToken cancellationToken)
    {
        var owned = db.WorkspaceGitChangeEntries.Where(e => e.WorkspaceRepositoryId == workspaceRepositoryId);
        var stored = await owned.AsNoTracking()
            .Select(e => new StoredGitChangesRow(
                e.WorkspaceGitChangeEntryId,
                new GitChangesRow(e.Path, e.OriginalPath, e.IndexChange, e.WorktreeChange, e.IsTracked, e.IsConflicted, e.IsSubmodule),
                null))
            .ToListAsync(cancellationToken);
        // These tables have no stamp.
        var diff = GitChangesRowDiff.Compute(stored, [.. files.Select(file => (file.Row, (GitFileStamp?)null))]);

        if (diff.RemovedIds.Count > 0 && diff.RemovedIds.Count == stored.Count)
        {
            await owned.ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            foreach (var ids in diff.RemovedIds.Chunk(IdsPerDelete))
                await owned.Where(e => ids.Contains(e.WorkspaceGitChangeEntryId)).ExecuteDeleteAsync(cancellationToken);
        }

        db.WorkspaceGitChangeEntries.AddRange(diff.Added.Select(file => file.Row.ToLegacyEntry(workspaceRepositoryId)));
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
        // A read that failed after the one of this snapshot still says that the state is not known. With the same version the snapshot is the
        // newer one: for a read without an answer the App takes the next version itself, and the clock of the Worker can have gone back to it.
        if (existing.LastErrorVersion is null || snapshot.Version >= existing.LastErrorVersion)
        {
            existing.LastErrorCode = null;
            existing.LastErrorMessage = null;
            existing.LastErrorVersion = null;
        }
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
