using System.Security.Cryptography;
using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>
/// Builds the projections from the stored histories and keeps the ones in use. A browser reads one in several requests
/// while the histories can change, so a projection stays available under its generation after a newer one was built. A
/// new one shares the timelines of the repositories that did not change with the one before it.
/// </summary>
/// <remarks>What is held is bounded by number and by size, the newest excepted, and each one by the time without a request.</remarks>
public sealed class BranchActivityProjectionStore(IDbContextFactory<AppDbContext> dbContextFactory, TimeProvider timeProvider) : IDisposable
{
    private readonly Lock _gate = new();

    /// <summary>The one used last is at the end.</summary>
    private readonly List<Held> _held = [];
    private readonly Dictionary<(int WorkspaceId, int ContextId), BuildTurn> _building = [];
    private ITimer? _idleTimer;
    private bool _isDisposed;

    internal int MaxHeld { get; init; } = 16;
    internal long MaxWeight { get; init; } = 128L * 1024 * 1024;
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    internal ActivityLimits Limits { get; init; } = BranchActivityProjectionBuilder.DefaultLimits;

    internal int HeldCount
    {
        get
        {
            lock (_gate)
                return _held.Count;
        }
    }

    /// <summary>What the stored histories say now. Null when the context is not in the Workspace.</summary>
    public async Task<CurrentActivity?> GetCurrentAsync(int workspaceId, int contextId, CancellationToken cancellationToken)
    {
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            if (await LoadRowsAsync(db, workspaceId, contextId, cancellationToken) is not { } rows)
                return null;
            if (Find(workspaceId, contextId, p => IsBuiltFrom(p, rows)) is { } current)
                return new CurrentActivity(rows, current);
        }

        // One build at a time for a context: requests that come together build once. Contexts do not wait for each other.
        var turn = EnterTurn(workspaceId, contextId);
        try
        {
            await turn.Semaphore.WaitAsync(cancellationToken);
            try
            {
                return await BuildAsync(workspaceId, contextId, cancellationToken);
            }
            finally
            {
                turn.Semaphore.Release();
            }
        }
        finally
        {
            LeaveTurn(workspaceId, contextId, turn);
        }
    }

    /// <summary>
    /// The projection of this generation: one that is held, or the current one when it is that. GenerationGone means that
    /// the browser has to start again with the manifest.
    /// </summary>
    public async Task<(ActivityOutcome Outcome, BranchActivityProjection? Projection)> GetAsync(
        int workspaceId, int contextId, string generation, CancellationToken cancellationToken)
    {
        if (Find(workspaceId, contextId, p => p.Generation == generation) is { } held)
        {
            // It is older than the question: what was removed since is not shown any more.
            if (await LoadRepositoryIdsAsync(workspaceId, contextId, cancellationToken) is not { } present)
            {
                Drop(h => h.WorkspaceId == workspaceId && h.ContextId == contextId);
                return (ActivityOutcome.NotFound, null);
            }

            if (held.Repositories.All(r => present.Contains(r.RepositoryId)))
                return (ActivityOutcome.Ok, held);
            Drop(h => ReferenceEquals(h.Projection, held));
            return (ActivityOutcome.GenerationGone, null);
        }

        var current = await GetCurrentAsync(workspaceId, contextId, cancellationToken);
        return current is null ? (ActivityOutcome.NotFound, null)
            : current.Projection.Generation == generation ? (ActivityOutcome.Ok, current.Projection)
            : (ActivityOutcome.GenerationGone, null);
    }

    /// <summary>
    /// One page of the commits a merge brought in, oldest first, or null when the stored history is no longer this one.
    /// </summary>
    public async Task<List<WorkspaceGitContextCommit>?> GetSideCommitsAsync(
        TimelineSource source, string mergeSha, int offset, int count, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var commits = await db.WorkspaceGitContextCommits.AsNoTracking()
            .Where(c => c.HistoryId == source.HistoryId && c.MergedBySha == mergeSha)
            .OrderBy(c => c.Ordinal)
            .Skip(offset)
            .Take(count)
            .ToListAsync(cancellationToken);
        // Asked afterwards: the generation only goes up, so when it is still this one, it was during the read.
        var isSame = await db.WorkspaceGitContextBranchHistories.AnyAsync(h => h.Id == source.HistoryId && h.Generation == source.Generation, cancellationToken);
        return isSame ? commits : null;
    }

    /// <summary>
    /// The timelines that have these commits, by repository. The newest projection counts; a browser can still show a commit that only an older one has.
    /// </summary>
    /// <param name="commits">The start of the branch and the commit, for each repository.</param>
    /// <returns>Nothing for a commit that no stored history has any more, and for a repository that left the context.</returns>
    public async Task<Dictionary<int, RepositoryTimeline>> FindTimelinesAsync(
        int workspaceId, int contextId, IReadOnlyCollection<(int RepositoryId, string? AnchorSha, string Sha)> commits, CancellationToken cancellationToken)
    {
        if (await LoadRepositoryIdsAsync(workspaceId, contextId, cancellationToken) is not { } present)
            return [];

        var wanted = commits.Where(c => present.Contains(c.RepositoryId)).ToList();
        var found = FindIn(HeldProjections(workspaceId, contextId));
        if (found.Count < wanted.Count && await GetCurrentAsync(workspaceId, contextId, cancellationToken) is { } current)
            found = FindIn([.. HeldProjections(workspaceId, contextId), current.Projection]);
        return found;

        Dictionary<int, RepositoryTimeline> FindIn(List<BranchActivityProjection> projections)
        {
            var timelines = new Dictionary<int, RepositoryTimeline>();
            foreach (var (repositoryId, anchorSha, sha) in wanted)
            {
                var timeline = Enumerable.Reverse(projections)
                    .Select(p => p.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId))
                    .FirstOrDefault(r => r is not null && r.AnchorSha == anchorSha && r.IndexOf(sha) >= 0);
                if (timeline is not null)
                    timelines.Add(repositoryId, timeline);
            }

            return timelines;
        }
    }

    /// <summary>The files of a commit that a merge brought in, as Git listed them. Null when the context has no such commit.</summary>
    public async Task<List<GitRevisionFileChange>?> GetFilesOfSideCommitAsync(int workspaceId, int contextId, int repositoryId, string sha, CancellationToken cancellationToken)
    {
        if (await FindRepositoryNameAsync(workspaceId, contextId, repositoryId, cancellationToken) is null)
            return null;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var commits = await db.WorkspaceGitContextCommits.AsNoTracking()
            .Where(c => c.Sha == sha && c.SpineIndex == null && c.History!.WorkspaceFeatureContextId == contextId && c.History.WorkspaceRepository!.RepositoryId == repositoryId)
            .Select(c => new { Files = c.Files.OrderBy(f => f.Seq).Select(f => new { f.Kind, f.Path, f.OriginalPath }).ToList() })
            .ToListAsync(cancellationToken);
        return commits is [var commit, ..] ? commit.Files.ConvertAll(f => new GitRevisionFileChange { Kind = f.Kind, Path = f.Path, OriginalPath = f.OriginalPath }) : null;
    }

    /// <summary>The name of a repository of the context. Null when the context or the repository is not in the Workspace.</summary>
    public async Task<string?> FindRepositoryNameAsync(int workspaceId, int contextId, int repositoryId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await FeatureMembership.WithHistory(db, new WorkspaceFeatureContextId(contextId))
            .Where(l => l.RepositoryId == repositoryId
                && db.WorkspaceFeatureContexts.Any(c => c.WorkspaceFeatureContextId == contextId && c.WorkspaceId == workspaceId))
            .Select(l => l.Repository!.RepositoryName)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _isDisposed = true;
            _held.Clear();
            _idleTimer?.Dispose();
        }
    }

    private async Task<CurrentActivity?> BuildAsync(int workspaceId, int contextId, CancellationToken cancellationToken)
    {
        List<ActivityRepositoryRow>? rows;
        var timelines = new Dictionary<int, RepositoryTimeline>();
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            // Everything is read from one state of the database, so one pass is enough however often the histories change. A
            // deferred transaction takes no lock from the writers; the one EF Core begins would be a write transaction.
            await db.Database.OpenConnectionAsync(cancellationToken);
            await using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(snapshot, cancellationToken);

            rows = await LoadRowsAsync(db, workspaceId, contextId, cancellationToken);
            if (rows is null)
                return null;
            // The request before this one may have built it.
            if (Find(workspaceId, contextId, p => IsBuiltFrom(p, rows)) is { } existing)
                return new CurrentActivity(rows, existing);

            var known = NewestTimelines(workspaceId, contextId);
            foreach (var row in rows)
            {
                if (known.TryGetValue(row.RepositoryId, out var timeline) && IsBuiltFrom(timeline, row))
                    timelines.Add(row.RepositoryId, timeline);
            }

            var changed = rows.Where(r => !timelines.ContainsKey(r.RepositoryId)).ToList();
            foreach (var timeline in await LoadTimelinesAsync(db, changed, cancellationToken))
                timelines.Add(timeline.RepositoryId, timeline);
        }

        var repositories = rows.ConvertAll(r => timelines[r.RepositoryId]);
        var projection = BranchActivityProjectionBuilder.Build(GenerationOf(workspaceId, contextId, repositories), repositories, Limits);
        Hold(new Held(workspaceId, contextId, projection));
        return new CurrentActivity(rows, projection);
    }

    private static bool IsBuiltFrom(BranchActivityProjection projection, List<ActivityRepositoryRow> rows) =>
        projection.Repositories.Count == rows.Count && projection.Repositories.Zip(rows).All(r => IsBuiltFrom(r.First, r.Second));

    private static bool IsBuiltFrom(RepositoryTimeline timeline, ActivityRepositoryRow row) =>
        timeline.RepositoryId == row.RepositoryId && timeline.Name == row.Name && timeline.Source == SourceOf(row);

    /// <summary>Null when the context is not in the Workspace.</summary>
    private async Task<HashSet<int>?> LoadRepositoryIdsAsync(int workspaceId, int contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == contextId && c.WorkspaceId == workspaceId, cancellationToken))
            return null;
        return await FeatureMembership.WithHistory(db, new WorkspaceFeatureContextId(contextId)).Select(l => l.RepositoryId).ToHashSetAsync(cancellationToken);
    }

    private static async Task<List<ActivityRepositoryRow>?> LoadRowsAsync(AppDbContext db, int workspaceId, int contextId, CancellationToken cancellationToken)
    {
        var kind = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == contextId && c.WorkspaceId == workspaceId)
            .Select(c => (WorkspaceFeatureContextKind?)c.Kind)
            .FirstOrDefaultAsync(cancellationToken);
        if (kind is null)
            return null;

        var isFeature = kind != WorkspaceFeatureContextKind.Workspace;
        var rows = await (
            from link in FeatureMembership.WithHistory(db, new WorkspaceFeatureContextId(contextId))
            join stored in db.WorkspaceGitContextBranchHistories.AsNoTracking().Where(h => h.WorkspaceFeatureContextId == contextId)
                on link.WorkspaceRepositoryId equals stored.WorkspaceRepositoryId into histories
            from history in histories.DefaultIfEmpty()
            select new
            {
                link.RepositoryId,
                link.Repository!.RepositoryName,
                // A Feature decided it when it was created; the Workspace can have changed since.
                IsReference = isFeature
                    ? db.WorkspaceFeatureRepositories.Any(r => r.WorkspaceFeatureContextId == contextId && r.WorkspaceRepositoryId == link.WorkspaceRepositoryId && r.IsReferenceSnapshot)
                    : link.IsReference,
                History = history,
            })
            .ToListAsync(cancellationToken);
        return rows
            .Select(r => new ActivityRepositoryRow(r.RepositoryId, r.RepositoryName ?? "", r.IsReference, r.History))
            .OrderBy(r => r.Name, StringComparer.Ordinal)
            .ThenBy(r => r.RepositoryId)
            .ToList();
    }

    /// <param name="db">With a transaction: the queries belong together.</param>
    private static async Task<List<RepositoryTimeline>> LoadTimelinesAsync(AppDbContext db, List<ActivityRepositoryRow> rows, CancellationToken cancellationToken)
    {
        var historyIds = rows.Where(r => r.History is not null).Select(r => r.History!.Id).ToList();
        var line = db.WorkspaceGitContextCommits.AsNoTracking().Where(c => historyIds.Contains(c.HistoryId) && c.SpineIndex > 0);

        var commits = (await line
            .OrderBy(c => c.HistoryId).ThenBy(c => c.SpineIndex)
            .Select(c => new { c.Id, c.HistoryId, c.Sha, c.CommittedAtUtc, c.AuthorName, c.Subject, c.Flags })
            .ToListAsync(cancellationToken))
            .ToLookup(c => c.HistoryId);
        var sides = (await db.WorkspaceGitContextCommits.AsNoTracking()
            .Where(c => historyIds.Contains(c.HistoryId) && c.SpineIndex == null)
            .OrderBy(c => c.HistoryId).ThenBy(c => c.Ordinal)
            .Select(c => new { c.HistoryId, c.Sha, c.MergedBySha, c.Flags, c.FileCount })
            .ToListAsync(cancellationToken))
            .ToLookup(s => s.HistoryId);

        // The files are read once, in the order in which they are used, and none is kept as a row.
        await using var files = (
            from commit in line
            join file in db.WorkspaceGitContextCommitFiles.AsNoTracking() on commit.Id equals file.CommitId
            orderby commit.HistoryId, commit.SpineIndex, file.Seq
            select new StoredFile(file.CommitId, new TimelineFile(file.Kind, file.Path, file.OriginalPath, file.OldMode, file.NewMode, file.OldBlob, file.NewBlob)))
            .AsAsyncEnumerable()
            .GetAsyncEnumerator(cancellationToken);
        var hasFile = await files.MoveNextAsync();

        var timelines = new List<RepositoryTimeline>(rows.Count);
        foreach (var row in rows.OrderBy(r => r.History?.Id))
        {
            var historyId = row.History?.Id ?? 0;
            var sideCounts = sides[historyId].Where(s => s.MergedBySha is not null).CountBy(s => s.MergedBySha!, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
            var builder = new RepositoryTimelineBuilder(row.RepositoryId, row.Name, SourceOf(row), row.History?.AnchorSha);
            foreach (var side in sides[historyId])
                builder.AddSideCommit(side.Sha, side.MergedBySha, side.Flags, side.FileCount);
            foreach (var commit in commits[historyId])
            {
                builder.AddCommit(new TimelineCommit(
                    commit.Sha, commit.CommittedAtUtc, commit.AuthorName, commit.Subject, commit.Flags, sideCounts.GetValueOrDefault(commit.Sha)));
                for (; hasFile && files.Current.CommitId == commit.Id; hasFile = await files.MoveNextAsync())
                    builder.AddFile(files.Current.File);
            }

            timelines.Add(builder.Build());
        }

        return timelines;
    }

    private static TimelineSource? SourceOf(ActivityRepositoryRow row) =>
        row.History is { } history ? new TimelineSource(history.Id, history.Generation) : null;

    /// <summary>
    /// A hash of everything the pieces hold. What only describes a repository (branch, state, coverage, dependencies) is in the
    /// manifest alone and does not change it, although it can change the generation of the stored history. Made of the
    /// content and not of the key of the range: that key says which commits were asked for, and the files Git finds for
    /// them can depend on its version and settings. The rules of the pieces are in it as <see cref="ActivitySchema.Version"/>.
    /// </summary>
    private string GenerationOf(int workspaceId, int contextId, List<RepositoryTimeline> repositories)
    {
        var parts = JsonSerializer.SerializeToUtf8Bytes(new object[]
        {
            ActivitySchema.Version, workspaceId, contextId, Limits, repositories.ConvertAll(r => new object[] { r.RepositoryId, r.Name, r.ContentKey }),
        });
        return Convert.ToHexStringLower(SHA256.HashData(parts))[..32];
    }

    private BuildTurn EnterTurn(int workspaceId, int contextId)
    {
        lock (_gate)
        {
            if (!_building.TryGetValue((workspaceId, contextId), out var turn))
                _building.Add((workspaceId, contextId), turn = new BuildTurn());
            turn.Users++;
            return turn;
        }
    }

    private void LeaveTurn(int workspaceId, int contextId, BuildTurn turn)
    {
        lock (_gate)
        {
            if (--turn.Users == 0)
                _building.Remove((workspaceId, contextId));
        }
    }

    private BranchActivityProjection? Find(int workspaceId, int contextId, Predicate<BranchActivityProjection> isWanted)
    {
        lock (_gate)
        {
            var index = _held.FindLastIndex(h => h.WorkspaceId == workspaceId && h.ContextId == contextId && isWanted(h.Projection));
            if (index < 0)
                return null;
            var found = _held[index] with { LastUse = timeProvider.GetUtcNow() };
            _held.RemoveAt(index);
            _held.Add(found);
            return found.Projection;
        }
    }

    /// <summary>The one used last is at the end.</summary>
    private List<BranchActivityProjection> HeldProjections(int workspaceId, int contextId)
    {
        lock (_gate)
            return [.. _held.Where(h => h.WorkspaceId == workspaceId && h.ContextId == contextId).Select(h => h.Projection)];
    }

    private void Hold(Held projection)
    {
        lock (_gate)
        {
            if (_isDisposed)
                return;
            // The same content under a new description: only the sources of the timelines are others.
            _held.RemoveAll(h => h.WorkspaceId == projection.WorkspaceId && h.ContextId == projection.ContextId && h.Projection.Generation == projection.Projection.Generation);
            _held.Add(projection with { LastUse = timeProvider.GetUtcNow() });
            while (_held.Count > 1 && (_held.Count > MaxHeld || _held.Sum(h => h.Projection.Weight) > MaxWeight))
                _held.RemoveAt(0);
            _idleTimer ??= timeProvider.CreateTimer(_ => DropIdle(), null, IdleLimit, Timeout.InfiniteTimeSpan);
        }
    }

    private void Drop(Predicate<Held> isUnwanted)
    {
        lock (_gate)
            _held.RemoveAll(isUnwanted);
    }

    private Dictionary<int, RepositoryTimeline> NewestTimelines(int workspaceId, int contextId)
    {
        lock (_gate)
        {
            return _held.FindLast(h => h.WorkspaceId == workspaceId && h.ContextId == contextId)?.Projection.Repositories.ToDictionary(r => r.RepositoryId) ?? [];
        }
    }

    private void DropIdle()
    {
        lock (_gate)
        {
            var now = timeProvider.GetUtcNow();
            _held.RemoveAll(h => h.LastUse + IdleLimit <= now);
            if (_held.Count > 0)
            {
                // The one used last is at the end, so the first one is due next.
                _idleTimer?.Change(_held[0].LastUse + IdleLimit - now, Timeout.InfiniteTimeSpan);
                return;
            }

            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    private sealed record Held(int WorkspaceId, int ContextId, BranchActivityProjection Projection, DateTimeOffset LastUse = default);

    /// <summary>Lives as long as somebody builds or waits.</summary>
    private sealed class BuildTurn
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed record StoredFile(int CommitId, TimelineFile File);
}

/// <param name="Rows">In the order of the repositories of the projection.</param>
public sealed record CurrentActivity(IReadOnlyList<ActivityRepositoryRow> Rows, BranchActivityProjection Projection);
