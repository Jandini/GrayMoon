using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.BranchHistory;

/// <summary>
/// The only reader and writer of the stored branch histories. A write names the row it read by its id and its
/// generation, so an answer that comes back after the row was deleted or replaced changes nothing. No Worker call is
/// made here, and none is made by a caller while a transaction is open.
/// </summary>
public sealed class BranchHistoryStore(
    IDbContextFactory<AppDbContext> dbContextFactory, IOptions<BranchHistoryOptions> options, TimeProvider timeProvider)
{
    private const int IdsPerStatement = 500;

    /// <summary>Commits, with their files, that one transaction of the cleanup deletes.</summary>
    private const int CommitsPerPiece = 200;

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;
    private DateTime WatchedSince => UtcNow.AddDays(-options.Value.WatchedDays);

    /// <summary>Gives every repository of the context a row and marks the context as viewed now.</summary>
    public async Task EnsureViewedAsync(int contextId, CancellationToken cancellationToken)
    {
        // Two tabs can open the same context: the one that loses the insert reads again.
        await DbWriteConflict.RetryAsync(async () =>
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            await AddRowsAsync(db, WithoutRow(db).Where(c => c.ContextId == contextId), cancellationToken);

            var now = UtcNow;
            await db.WorkspaceGitContextBranchHistories
                .Where(h => h.WorkspaceFeatureContextId == contextId)
                .ExecuteUpdateAsync(s => s.SetProperty(h => h.LastViewedAtUtc, now), cancellationToken);
        }, cancellationToken);
    }

    /// <summary>Gives the repositories that joined the context since it was opened a row, which counts as viewed when the context was. In a context without any row they count as viewed now.</summary>
    /// <param name="repositoryIds">RepositoryId values; null for all.</param>
    public Task AddMissingAsync(int contextId, IReadOnlyCollection<int>? repositoryIds, CancellationToken cancellationToken) =>
        DbWriteConflict.RetryAsync(async () =>
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            await AddRowsAsync(
                db, WithoutRow(db).Where(c => c.ContextId == contextId && (repositoryIds == null || repositoryIds.Contains(c.RepositoryId))), cancellationToken);
        }, cancellationToken);

    /// <param name="repositoryIds">RepositoryId values; null for all.</param>
    public async Task<List<BranchHistoryRowInfo>> ListAsync(int contextId, IReadOnlyCollection<int>? repositoryIds, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = InUse(db).Where(h => h.WorkspaceFeatureContextId == contextId);
        if (repositoryIds is not null)
            rows = rows.Where(h => repositoryIds.Contains(h.WorkspaceRepository!.RepositoryId));
        return await rows
            .OrderBy(h => h.Id)
            .Select(h => new BranchHistoryRowInfo(
                new BranchHistoryKey(h.WorkspaceFeatureContextId, h.WorkspaceRepositoryId), h.WorkspaceRepository!.RepositoryId, h.State))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The watched histories that the status scans show to be out of date, because HEAD or the branch is another one, and
    /// those without an answer. Whether one of the latter is worth another read depends on what the read before it saw,
    /// which the caller knows. One query; an edit in the working tree ends here. A history nobody watches is only marked,
    /// and read when it is opened.
    /// </summary>
    /// <param name="contextId"><see cref="IWorkspaceGitChangesNotifier.AllContexts"/> for every context of the Workspace.</param>
    public async Task<List<BranchHistoryCandidate>> FindMovedAsync(int workspaceId, int contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var watchedSince = WatchedSince;
        var moved = await (
            from history in InUse(db)
            join status in db.WorkspaceGitContextRepositoryStatuses.Where(WorkspaceGitContextRepositoryStatus.HasResultExpression)
                on new { history.WorkspaceFeatureContextId, history.WorkspaceRepositoryId }
                equals new { status.WorkspaceFeatureContextId, status.WorkspaceRepositoryId }
            where history.WorkspaceFeatureContext!.WorkspaceId == workspaceId
                && (contextId == IWorkspaceGitChangesNotifier.AllContexts || history.WorkspaceFeatureContextId == contextId)
                && (history.State != BranchHistoryState.Ready
                    || ((status.HeadCommit != null || status.IsUnbornBranch) && history.TipSha != status.HeadCommit)
                    || (status.HeadCommit != null && history.BranchName != (status.IsDetachedHead ? null : status.BranchName)))
            select new
            {
                history.Id,
                history.State,
                IsWatched = history.LastViewedAtUtc >= watchedSince,
                Status = status,
            })
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        await MarkStaleAsync(db, moved.Where(m => !m.IsWatched && m.State == BranchHistoryState.Ready).Select(m => m.Id).ToList(), cancellationToken);
        return moved.Where(m => m.IsWatched)
            .Select(m => new BranchHistoryCandidate(new BranchHistoryKey(m.Status.WorkspaceFeatureContextId, m.Status.WorkspaceRepositoryId), m.State, Scanned(m.Status)))
            .ToList();
    }

    /// <summary>
    /// The watched histories of these repositories in every context. The others are marked, as in <see cref="FindMovedAsync"/>.
    /// A repository that is new in a watched context gets its row here: the first Sync after it was added is its first signal.
    /// </summary>
    public async Task<List<BranchHistoryKey>> FindByRepositoryAsync(IReadOnlyCollection<int> workspaceRepositoryIds, CancellationToken cancellationToken)
    {
        var watchedSince = WatchedSince;
        await DbWriteConflict.RetryAsync(async () =>
        {
            await using var adding = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            await AddRowsAsync(
                adding,
                WithoutRow(adding).Where(c => workspaceRepositoryIds.Contains(c.WorkspaceRepositoryId)
                    && adding.WorkspaceGitContextBranchHistories.Any(h => h.WorkspaceFeatureContextId == c.ContextId && h.LastViewedAtUtc >= watchedSince)),
                cancellationToken);
        }, cancellationToken);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await InUse(db)
            .Where(h => workspaceRepositoryIds.Contains(h.WorkspaceRepositoryId))
            .Select(h => new { h.Id, h.State, h.WorkspaceFeatureContextId, h.WorkspaceRepositoryId, IsWatched = h.LastViewedAtUtc >= watchedSince })
            .ToListAsync(cancellationToken);

        await MarkStaleAsync(db, rows.Where(r => !r.IsWatched && r.State == BranchHistoryState.Ready).Select(r => r.Id).ToList(), cancellationToken);
        return rows.Where(r => r.IsWatched).Select(r => new BranchHistoryKey(r.WorkspaceFeatureContextId, r.WorkspaceRepositoryId)).ToList();
    }

    /// <summary>The watched histories whose last read did not give an answer.</summary>
    /// <param name="contextId">Null for every context.</param>
    public async Task<List<BranchHistoryKey>> FindUnansweredAsync(int? contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var watchedSince = WatchedSince;
        return await InUse(db)
            .Where(h => h.LastViewedAtUtc >= watchedSince
                && (contextId == null || h.WorkspaceFeatureContextId == contextId)
                && h.State != BranchHistoryState.Ready && h.State != BranchHistoryState.Loading)
            .OrderByDescending(h => h.LastViewedAtUtc)
            .Select(h => new BranchHistoryKey(h.WorkspaceFeatureContextId, h.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Every stored history, of any state.</summary>
    public async Task<List<BranchHistoryKey>> ListKeysAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceGitContextBranchHistories
            .Select(h => new BranchHistoryKey(h.WorkspaceFeatureContextId, h.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);
    }

    /// <summary>What a read of this checkout has to know. Null when the row, its context or its repository is gone, or the repository left the Feature.</summary>
    public async Task<BranchHistoryTarget?> LoadTargetAsync(BranchHistoryKey key, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var found = await (
            from history in InUse(db)
            join context in db.WorkspaceFeatureContexts on history.WorkspaceFeatureContextId equals context.WorkspaceFeatureContextId
            join link in db.WorkspaceRepositories on history.WorkspaceRepositoryId equals link.WorkspaceRepositoryId
            where history.WorkspaceFeatureContextId == key.ContextId && history.WorkspaceRepositoryId == key.WorkspaceRepositoryId
            select new
            {
                History = history,
                context.WorkspaceId,
                FeatureName = context.WorkspaceFeature == null ? null : context.WorkspaceFeature.Name,
                link.RepositoryId,
                link.Repository!.RepositoryName,
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (found is null)
            return null;

        var origins = new Dictionary<string, RecordedOrigin>(StringComparer.Ordinal);
        string? ownBranch = null;
        string? detachedBase = null;
        var isPinned = false;
        if (found.FeatureName is { } featureName)
        {
            var created = await db.WorkspaceFeatureRepositories.AsNoTracking()
                .Where(r => r.WorkspaceFeatureContextId == key.ContextId && r.WorkspaceRepositoryId == key.WorkspaceRepositoryId)
                .Select(r => new { r.ParentBranchName, r.BaseCommitSha, r.PinnedTag, r.IsReferenceSnapshot })
                .FirstOrDefaultAsync(cancellationToken);
            if (created is not null)
            {
                detachedBase = Trimmed(created.BaseCommitSha);
                isPinned = created.PinnedTag is not null || created.IsReferenceSnapshot;
                // The recorded parent belongs to the branch of the Feature. On any other branch nothing is recorded.
                ownBranch = FeatureBranchPolicy.ExpectedBranch(featureName, created.PinnedTag, created.IsReferenceSnapshot);
                if (ownBranch is not null)
                    origins[ownBranch] = new RecordedOrigin(Trimmed(created.ParentBranchName), detachedBase);
            }
        }
        else
        {
            var baselines = await db.WorkspaceRepositoryBranchBaselines.AsNoTracking()
                .Where(b => b.WorkspaceFeatureContextId == key.ContextId && b.WorkspaceRepositoryId == key.WorkspaceRepositoryId)
                .Select(b => new { b.BranchName, b.ParentBranchName, b.BaseCommitSha })
                .ToListAsync(cancellationToken);
            foreach (var baseline in baselines)
                origins[baseline.BranchName] = new RecordedOrigin(Trimmed(baseline.ParentBranchName), Trimmed(baseline.BaseCommitSha));
        }

        // Only saves a second question: the answer says which branch it is about.
        var status = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking()
            .Where(WorkspaceGitContextRepositoryStatus.HasResultExpression)
            .Where(s => s.WorkspaceFeatureContextId == key.ContextId && s.WorkspaceRepositoryId == key.WorkspaceRepositoryId)
            .FirstOrDefaultAsync(cancellationToken);
        var likelyBranch = status is { HeadCommit: not null }
            ? (status.IsDetachedHead ? null : status.BranchName)
            : await db.WorkspaceRepositoryContextStates.AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == key.ContextId && s.WorkspaceRepositoryId == key.WorkspaceRepositoryId)
                .Select(s => s.BranchName)
                .FirstOrDefaultAsync(cancellationToken) ?? ownBranch;
        return new BranchHistoryTarget(
            key, found.WorkspaceId, found.RepositoryId, found.RepositoryName, found.History, status is null ? null : Scanned(status), likelyBranch, origins, detachedBase, isPinned);
    }

    /// <summary>The version of the last stored status scan of the checkout; null when there is none.</summary>
    public async Task<long?> FindScanVersionAsync(BranchHistoryKey key, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceGitContextRepositoryStatuses
            .Where(WorkspaceGitContextRepositoryStatus.HasResultExpression)
            .Where(s => s.WorkspaceFeatureContextId == key.ContextId && s.WorkspaceRepositoryId == key.WorkspaceRepositoryId)
            .Select(s => (long?)s.SnapshotVersion)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>As <see cref="SetStateAsync"/> with Failed, for a read that could not even load its target. Null when the row is gone.</summary>
    public async Task<BranchHistoryChange?> SetFailedAsync(BranchHistoryKey key, string error, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.WorkspaceGitContextBranchHistories
            .Where(h => h.WorkspaceFeatureContextId == key.ContextId && h.WorkspaceRepositoryId == key.WorkspaceRepositoryId)
            .Select(h => new { h.Id, h.Generation, h.WorkspaceFeatureContext!.WorkspaceId, h.WorkspaceRepository!.RepositoryId })
            .FirstOrDefaultAsync(cancellationToken);
        return row is not null && await SetStateAsync(row.Id, BranchHistoryState.Failed, error, cancellationToken)
            ? new BranchHistoryChange(row.WorkspaceId, key.ContextId, row.RepositoryId, row.Generation)
            : null;
    }

    /// <summary>Changes only the state and the error; everything stored stays. False when the row is gone.</summary>
    public async Task<bool> SetStateAsync(int historyId, BranchHistoryState state, string? error, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceGitContextBranchHistories
            .Where(h => h.Id == historyId)
            .ExecuteUpdateAsync(s => s.SetProperty(h => h.State, state).SetProperty(h => h.LastError, error), cancellationToken) > 0;
    }

    /// <summary>
    /// Stores an answer that says nothing about the commits: an operation is in progress, or the checkout cannot be
    /// reached. The stored history stays and its generation with it. False when nothing was stored: the same answer is
    /// there already (every scan during a merge asks again), or the row is gone.
    /// </summary>
    public async Task<bool> KeepAsync(BranchHistoryTarget target, GitBranchHistory answer, CancellationToken cancellationToken)
    {
        // A read leaves a deferred row as it is until the answer; every other one was changed since it was loaded.
        var row = target.Row;
        if (row.State == BranchHistoryState.Deferred && (row.Coverage, row.Reason) == (answer.Coverage, answer.Reason))
            return false;

        var state = answer.Coverage == GitHistoryCoverage.Deferred ? BranchHistoryState.Deferred : BranchHistoryState.Stale;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceGitContextBranchHistories
            .Where(h => h.Id == target.HistoryId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.State, state)
                .SetProperty(h => h.Coverage, answer.Coverage)
                .SetProperty(h => h.Reason, answer.Reason)
                .SetProperty(h => h.LastError, (string?)null), cancellationToken) > 0;
    }

    /// <summary>
    /// Stores an answer in one transaction. Commits that are still in the range keep their rows and files, new ones are
    /// added, and those that left the range are deleted. An answer that finds what is stored writes nothing: a sync asks
    /// for every watched history of its repositories. Returns the generation now stored, or null when the row the read
    /// started from is gone: the answer is dropped then. A history has no upper limit, and every other write of the App
    /// waits while it is stored: new rows are ready before the transaction begins, and go in with prepared commands.
    /// </summary>
    public async Task<long?> PublishAsync(BranchHistoryTarget target, BranchHistoryAnswer answer, CancellationToken cancellationToken)
    {
        var (request, history, commits) = answer;
        var row = target.Row;
        var changed = !history.NotModified
            || row.BranchName != history.BranchName
            || row.Coverage != history.Coverage
            || row.Reason != history.Reason
            || row.ParentRef != history.ParentRef
            || row.ParentSource != history.ParentSource
            || row.StickyAnchorSha != history.StickyAnchorSha
            || row.RecordedBaseSha != request.RecordedBaseSha;
        if (!changed && row.State == BranchHistoryState.Ready)
            return row.Generation;

        var generation = row.Generation + (changed ? 1 : 0);
        var layout = history.NotModified ? null : BranchHistoryLayout.Create(history, commits);
        var anchorSha = layout is null ? row.AnchorSha : layout.AnchorSha;
        var spineCount = layout?.SpineCount ?? row.SpineCount;
        var commitCount = layout?.Commits.Count ?? row.CommitCount;
        var excluded = string.Join(' ', history.ExcludedShas);
        var now = UtcNow;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // Compared outside the transaction: only this read writes the commits of the row, and the first statement in the
        // transaction finds out when the row itself is another one.
        var difference = layout is null ? null : await CompareAsync(db, row.Id, layout, cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await db.WorkspaceGitContextBranchHistories
            .Where(h => h.Id == row.Id && h.Generation == row.Generation)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.BranchName, history.BranchName)
                .SetProperty(h => h.TipSha, history.HeadSha)
                .SetProperty(h => h.RangePolicy, history.RangePolicy)
                .SetProperty(h => h.Coverage, history.Coverage)
                .SetProperty(h => h.Reason, history.Reason)
                .SetProperty(h => h.ParentRef, history.ParentRef)
                .SetProperty(h => h.ParentSource, history.ParentSource)
                .SetProperty(h => h.ExcludedShas, excluded)
                .SetProperty(h => h.AnchorSha, anchorSha)
                .SetProperty(h => h.StickyAnchorSha, history.StickyAnchorSha)
                .SetProperty(h => h.RecordedBaseSha, request.RecordedBaseSha)
                .SetProperty(h => h.RangeKey, history.RangeKey)
                .SetProperty(h => h.Generation, generation)
                .SetProperty(h => h.State, BranchHistoryState.Ready)
                .SetProperty(h => h.LastError, (string?)null)
                .SetProperty(h => h.SpineCount, spineCount)
                .SetProperty(h => h.CommitCount, commitCount)
                .SetProperty(h => h.RefreshedAtUtc, now), cancellationToken);
        if (updated == 0)
            return null;

        if (difference is not null)
        {
            foreach (var ids in difference.CommitsWithoutTheirFiles.Chunk(IdsPerStatement))
                await db.WorkspaceGitContextCommitFiles.Where(f => ids.Contains(f.CommitId)).ExecuteDeleteAsync(cancellationToken);
            foreach (var ids in difference.GoneCommits.Chunk(IdsPerStatement))
                await db.WorkspaceGitContextCommits.Where(c => ids.Contains(c.Id)).ExecuteDeleteAsync(cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            Insert(db, difference, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return generation;
    }

    /// <summary>When the App starts: a read that the App was stopped in did not finish. Returns the number of histories.</summary>
    public async Task<int> MarkInterruptedAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceGitContextBranchHistories
            .Where(h => h.State == BranchHistoryState.Loading)
            .ExecuteUpdateAsync(s => s.SetProperty(h => h.State, BranchHistoryState.Stale), cancellationToken);
    }

    /// <summary>
    /// Deletes the histories without an owner (their context or repository is gone, or the repository left the Feature)
    /// and those nobody looked at for the retention time. In pieces, each its own short transaction, so other writes get
    /// their turn between two of them.
    /// </summary>
    public async Task<(int Orphaned, int Expired)> DeleteUnusedAsync(CancellationToken cancellationToken)
    {
        var expiry = UtcNow.AddDays(-options.Value.RetentionDays);
        var orphaned = await DeleteInPiecesAsync(
            db =>
            {
                var owned = InUse(db)
                    .Where(h => db.WorkspaceFeatureContexts.Any(c => c.WorkspaceFeatureContextId == h.WorkspaceFeatureContextId)
                        && db.WorkspaceRepositories.Any(l => l.WorkspaceRepositoryId == h.WorkspaceRepositoryId))
                    .Select(h => h.Id);
                return db.WorkspaceGitContextBranchHistories.Where(h => !owned.Contains(h.Id));
            },
            cancellationToken);
        var expired = await DeleteInPiecesAsync(
            db => db.WorkspaceGitContextBranchHistories.Where(h => h.LastViewedAtUtc == null || h.LastViewedAtUtc < expiry),
            cancellationToken);
        return (orphaned, expired);
    }

    private async Task<int> DeleteInPiecesAsync(
        Func<AppDbContext, IQueryable<WorkspaceGitContextBranchHistory>> unused, CancellationToken cancellationToken)
    {
        List<int> historyIds;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
            historyIds = await unused(db).Select(h => h.Id).ToListAsync(cancellationToken);

        var deleted = 0;
        foreach (var historyId in historyIds)
        {
            bool? isDeleted;
            do
            {
                isDeleted = await DeletePieceAsync(historyId, unused, cancellationToken);
            }
            while (isDeleted is null);

            if (isDeleted.Value)
                deleted++;
        }

        return deleted;
    }

    /// <summary>
    /// Deletes some commits of an unused history, or the history when it has none left. True when the history is deleted,
    /// null when there is more, false when it is no longer unused: somebody opened it.
    /// </summary>
    private async Task<bool?> DeletePieceAsync(
        int historyId, Func<AppDbContext, IQueryable<WorkspaceGitContextBranchHistory>> unused, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Before the first commit goes, the row says that it holds no history. If it is opened now it is read whole.
        var stillUnused = await unused(db)
            .Where(h => h.Id == historyId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.State, BranchHistoryState.Missing)
                .SetProperty(h => h.RangeKey, "")
                .SetProperty(h => h.TipSha, (string?)null)
                .SetProperty(h => h.AnchorSha, (string?)null)
                .SetProperty(h => h.SpineCount, 0)
                .SetProperty(h => h.CommitCount, 0)
                .SetProperty(h => h.Generation, h => h.Generation + 1), cancellationToken);
        if (stillUnused == 0)
            return false;

        var commitIds = await db.WorkspaceGitContextCommits
            .Where(c => c.HistoryId == historyId)
            .OrderBy(c => c.Id)
            .Select(c => c.Id)
            .Take(CommitsPerPiece)
            .ToListAsync(cancellationToken);
        if (commitIds.Count > 0)
        {
            await db.WorkspaceGitContextCommitFiles.Where(f => commitIds.Contains(f.CommitId)).ExecuteDeleteAsync(cancellationToken);
            await db.WorkspaceGitContextCommits.Where(c => commitIds.Contains(c.Id)).ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            await db.WorkspaceGitContextBranchHistories.Where(h => h.Id == historyId).ExecuteDeleteAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return commitIds.Count > 0 ? null : true;
    }

    private static void Insert(AppDbContext db, CommitDifference difference, CancellationToken cancellationToken)
    {
        using var insertCommit = difference.CommitInsert.Prepare(db);
        using var insertFile = difference.FileInsert.Prepare(db);
        var commitId = difference.FileInsert.IndexOf(nameof(WorkspaceGitContextCommitFile.CommitId));
        foreach (var (commit, files) in difference.NewCommits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            insertCommit.Insert(commit);
            var id = insertCommit.ReadLastId();
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                file[commitId] = id;
                insertFile.Insert(file);
            }
        }

        foreach (var file in difference.NewFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            insertFile.Insert(file);
        }
    }

    /// <summary>What has to change so that the stored commits are those of <paramref name="layout"/>. Moved commits are staged on <paramref name="db"/>.</summary>
    private static async Task<CommitDifference> CompareAsync(AppDbContext db, int historyId, BranchHistoryLayout layout, CancellationToken cancellationToken)
    {
        var wanted = layout.Commits.ToDictionary(p => p.Commit.Sha, StringComparer.Ordinal);
        var stored = await db.WorkspaceGitContextCommits.Where(c => c.HistoryId == historyId).ToListAsync(cancellationToken);

        var gone = new List<int>();
        var withoutFiles = new List<int>();
        var commitInsert = new PreparedInsert<WorkspaceGitContextCommit>(db);
        var fileInsert = new PreparedInsert<WorkspaceGitContextCommitFile>(db);
        var newFiles = new List<object?[]>();
        foreach (var commit in stored)
        {
            if (!wanted.Remove(commit.Sha, out var placed))
            {
                gone.Add(commit.Id);
                withoutFiles.Add(commit.Id);
                db.Entry(commit).State = EntityState.Detached;
                continue;
            }

            // A commit never changes, but at the boundary of a shallow clone Git does not know its parents and files.
            // After a deeper fetch it does.
            var wasBoundary = commit.Flags.HasFlag(BranchHistoryCommitFlags.IsShallowBoundary);
            if (wasBoundary != placed.Flags.HasFlag(BranchHistoryCommitFlags.IsShallowBoundary) || commit.FileCount != placed.Commit.Files.Count)
            {
                withoutFiles.Add(commit.Id);
                newFiles.AddRange(FilesOf(placed.Commit, commit.Id).Select(fileInsert.ValuesOf));
            }

            Place(commit, placed);
        }

        var newCommits = wanted.Values.OrderBy(p => p.Ordinal).Select(placed =>
        {
            var commit = new WorkspaceGitContextCommit
            {
                HistoryId = historyId,
                Sha = placed.Commit.Sha,
                AuthorName = placed.Commit.AuthorName,
                AuthoredAtUtc = placed.Commit.AuthoredAt?.UtcDateTime,
                CommittedAtUtc = placed.Commit.CommittedAt?.UtcDateTime,
                Subject = placed.Commit.Subject,
            };
            Place(commit, placed);
            // The id of the commit is not known yet.
            return (commitInsert.ValuesOf(commit), FilesOf(placed.Commit, commitId: 0).Select(fileInsert.ValuesOf).ToList());
        }).ToList();
        return new CommitDifference(gone, withoutFiles, commitInsert, newCommits, fileInsert, newFiles);
    }

    private static void Place(WorkspaceGitContextCommit commit, PlacedCommit placed)
    {
        commit.Ordinal = placed.Ordinal;
        commit.ParentShas = string.Join(' ', placed.Commit.Parents);
        commit.SpineIndex = placed.SpineIndex;
        commit.MergedBySha = placed.MergedBySha;
        commit.Flags = placed.Flags;
        commit.FileCount = placed.Commit.Files.Count;
    }

    private static IEnumerable<WorkspaceGitContextCommitFile> FilesOf(GitHistoryCommit commit, int commitId) =>
        commit.Files.Select((file, seq) => new WorkspaceGitContextCommitFile
        {
            CommitId = commitId,
            Seq = seq,
            Kind = file.Kind,
            Path = file.Path,
            OriginalPath = file.OriginalPath,
            Similarity = file.Similarity,
            OldMode = file.OldMode,
            NewMode = file.NewMode,
            OldBlob = file.OldBlob,
            NewBlob = file.NewBlob,
        });

    private static async Task MarkStaleAsync(AppDbContext db, List<int> historyIds, CancellationToken cancellationToken)
    {
        foreach (var ids in historyIds.Chunk(IdsPerStatement))
        {
            await db.WorkspaceGitContextBranchHistories
                .Where(h => ids.Contains(h.Id) && h.State == BranchHistoryState.Ready)
                .ExecuteUpdateAsync(s => s.SetProperty(h => h.State, BranchHistoryState.Stale), cancellationToken);
        }
    }

    private sealed class CheckoutWithoutRow
    {
        public int ContextId { get; init; }
        public int WorkspaceRepositoryId { get; init; }
        public int RepositoryId { get; init; }
    }

    /// <summary>
    /// The repositories of every context (<see cref="FeatureMembership.WithHistory"/>) that have no history row yet. A removal deletes the
    /// row when the repository leaves. A row that is added at that moment stays, empty and not shown, until the next start of
    /// the App.
    /// </summary>
    private static IQueryable<CheckoutWithoutRow> WithoutRow(AppDbContext db)
    {
        var rows = FeatureMembership.RowsWithHistory(db);
        return from context in db.WorkspaceFeatureContexts
            join link in db.WorkspaceRepositories on context.WorkspaceId equals link.WorkspaceId
            where !db.WorkspaceGitContextBranchHistories.Any(h => h.WorkspaceFeatureContextId == context.WorkspaceFeatureContextId
                    && h.WorkspaceRepositoryId == link.WorkspaceRepositoryId)
                && (context.Kind == WorkspaceFeatureContextKind.Workspace
                    || rows.Any(r => r.WorkspaceFeatureContextId == context.WorkspaceFeatureContextId
                        && r.WorkspaceRepositoryId == link.WorkspaceRepositoryId))
            select new CheckoutWithoutRow
            {
                ContextId = context.WorkspaceFeatureContextId,
                WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                RepositoryId = link.RepositoryId,
            };
    }

    /// <summary>
    /// Adds the rows. A new one was last viewed when its context was, so it is watched as long as the others; in a context
    /// without any row that is now. Must run in <see cref="DbWriteConflict"/>: another caller can add the same row.
    /// </summary>
    private async Task AddRowsAsync(AppDbContext db, IQueryable<CheckoutWithoutRow> checkouts, CancellationToken cancellationToken)
    {
        var missing = await checkouts
            .Select(c => new
            {
                c.ContextId,
                c.WorkspaceRepositoryId,
                ViewedAt = db.WorkspaceGitContextBranchHistories.Where(h => h.WorkspaceFeatureContextId == c.ContextId).Max(h => (DateTime?)h.LastViewedAtUtc),
            })
            .ToListAsync(cancellationToken);
        if (missing.Count == 0)
            return;

        var now = UtcNow;
        db.WorkspaceGitContextBranchHistories.AddRange(missing.Select(m => new WorkspaceGitContextBranchHistory
        {
            WorkspaceFeatureContextId = m.ContextId,
            WorkspaceRepositoryId = m.WorkspaceRepositoryId,
            LastViewedAtUtc = m.ViewedAt ?? now,
        }));
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Not tracked. Only the repositories their context has (<see cref="FeatureMembership.WithHistory"/>): any other one has no checkout there to read.</summary>
    private static IQueryable<WorkspaceGitContextBranchHistory> InUse(AppDbContext db)
    {
        var rows = FeatureMembership.RowsWithHistory(db);
        return db.WorkspaceGitContextBranchHistories.AsNoTracking()
            .Where(h => db.WorkspaceFeatureContexts.Any(c => c.WorkspaceFeatureContextId == h.WorkspaceFeatureContextId && c.Kind == WorkspaceFeatureContextKind.Workspace)
                || rows.Any(r => r.WorkspaceFeatureContextId == h.WorkspaceFeatureContextId && r.WorkspaceRepositoryId == h.WorkspaceRepositoryId));
    }

    private static ScannedCheckout Scanned(WorkspaceGitContextRepositoryStatus status) => new(
        new CheckoutView(status.HeadCommit, status.BranchName, status.IsDetachedHead, status.IsUnbornBranch, status.LastErrorCode is not null), status.SnapshotVersion);

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <param name="CommitsWithoutTheirFiles">Commits whose stored files go, because the commit goes or its files are stored again.</param>
    /// <param name="NewCommits">The values of each new commit and of its files, which still miss its id.</param>
    /// <param name="NewFiles">The values of the files that are stored again, for a commit that stays.</param>
    private sealed record CommitDifference(
        IReadOnlyList<int> GoneCommits,
        IReadOnlyList<int> CommitsWithoutTheirFiles,
        PreparedInsert<WorkspaceGitContextCommit> CommitInsert,
        IReadOnlyList<(object?[] Commit, List<object?[]> Files)> NewCommits,
        PreparedInsert<WorkspaceGitContextCommitFile> FileInsert,
        IReadOnlyList<object?[]> NewFiles);
}
