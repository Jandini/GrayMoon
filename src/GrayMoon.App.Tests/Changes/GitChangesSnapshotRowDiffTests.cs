using GrayMoon.App.Hubs;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// Storing a snapshot writes only the rows that differ, and leaves the tables as a complete rewrite would. Triggers in
/// the database log each row that is really written, whatever SQL writes it.
/// </summary>
public sealed class GitChangesSnapshotRowDiffTests
{
    private const string ContextTable = "WorkspaceGitContextChangeEntries";
    private const string LegacyTable = "WorkspaceGitChangeEntries";

    private static GitChangeEntry Entry(string path, GitChangeKind index = GitChangeKind.None, GitChangeKind worktree = GitChangeKind.Modified) =>
        new() { Path = path, IndexChange = index, WorktreeChange = worktree };

    [Fact]
    public async Task The_same_rows_again_write_no_row_but_are_still_an_event()
    {
        await using var rig = await Rig.CreateAsync();
        GitChangeEntry[] rows = [Entry("a.txt"), Entry("b.txt")];
        await rig.StoreAsync(1, rows);
        var before = await rig.StatusAsync();
        rig.Hub.ClientsImpl.AllProxy.Sent.Clear();
        rig.Notifier.Published.Clear();
        await rig.ClearLogAsync();

        await rig.StoreAsync(2, rows);

        Assert.Equal([], await rig.LogAsync());
        var after = await rig.StatusAsync();
        Assert.Equal(before.Version + 1, after.Version);
        Assert.True(after.ScannedAt > before.ScannedAt);
        Assert.Equal(before.Revision + 1, after.Revision);
        Assert.Equal(before.Digest, after.Digest);
        Assert.Single(rig.Notifier.Published);
        Assert.Equal(["ContextGitChangesUpdated", "GitChangesUpdated"], rig.Hub.ClientsImpl.AllProxy.Sent.Select(s => s.Method));
    }

    [Fact]
    public async Task Only_added_changed_and_removed_rows_are_written_in_both_tables()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.StoreAsync(1, Entry("same.txt"), Entry("changed.txt"), Entry("removed.txt"));
        await rig.ClearLogAsync();

        GitChangeEntry[] next = [Entry("same.txt"), Entry("changed.txt", index: GitChangeKind.Modified), Entry("added.txt")];
        await rig.StoreAsync(2, next);

        var log = await rig.LogAsync();
        Assert.DoesNotContain(log, line => line.Contains("same.txt"));
        foreach (var table in new[] { ContextTable, LegacyTable })
        {
            Assert.Contains($"{table} insert added.txt", log);
            Assert.Contains($"{table} delete removed.txt", log);
            Assert.Contains(log, line => line.StartsWith(table) && line.EndsWith("changed.txt"));
        }

        await rig.AssertStoredAsync(next);
    }

    [Fact]
    public async Task A_file_saved_again_is_one_updated_row_and_nothing_for_the_Changes_page()
    {
        await using var rig = await Rig.CreateAsync();
        var (a, b, c) = (Entry("a.txt") with { Stamp = new(1, 1) }, Entry("b.txt") with { Stamp = new(2, 2) }, Entry("c.txt") with { Stamp = new(3, 3) });
        await rig.StoreAsync(1, a, b, c);
        var ids = await rig.IdsAsync();
        var before = await rig.StatusAsync();
        rig.Hub.ClientsImpl.AllProxy.Sent.Clear();
        await rig.ClearLogAsync();

        var saved = b with { Stamp = new(20, 2) };
        await rig.StoreAsync(2, a, saved, c);

        Assert.Equal([$"{ContextTable} update b.txt"], await rig.LogAsync());
        Assert.Equal(ids, await rig.IdsAsync());
        await rig.AssertStoredAsync(a, saved, c);
        // The page paints again only when this is another one.
        Assert.Equal(before.Digest, (await rig.StatusAsync()).Digest);
        Assert.Equal(before.Digest, rig.Hub.ClientsImpl.AllProxy.Sent.Single(s => s.Method == "ContextGitChangesUpdated").Args[3]);

        await rig.ClearLogAsync();
        await rig.StoreAsync(3, a, saved, c);
        Assert.Equal([], await rig.LogAsync());

        // Not known any more: a stamp that stayed would say that the file is as it was.
        await rig.StoreAsync(4, a, Entry("b.txt"), c);
        Assert.Equal([$"{ContextTable} update b.txt"], await rig.LogAsync());
        await rig.AssertStoredAsync(a, Entry("b.txt"), c);
    }

    /// <summary>A file deleted in the index and still on disk can have two entries for its path.</summary>
    [Fact]
    public async Task Two_entries_for_one_path_are_two_rows()
    {
        await using var rig = await Rig.CreateAsync();
        var deleted = Entry("twice.txt", index: GitChangeKind.Deleted, worktree: GitChangeKind.None);
        var untracked = new GitChangeEntry { Path = "twice.txt", WorktreeChange = GitChangeKind.Added, IsTracked = false };
        await rig.StoreAsync(1, deleted, untracked);
        await rig.AssertStoredAsync(deleted, untracked);
        await rig.ClearLogAsync();

        await rig.StoreAsync(2, deleted, untracked);
        Assert.Equal([], await rig.LogAsync());
        await rig.AssertStoredAsync(deleted, untracked);

        await rig.StoreAsync(3, untracked);
        Assert.Equal([$"{ContextTable} delete twice.txt", $"{LegacyTable} delete twice.txt"], await rig.LogAsync());
        await rig.AssertStoredAsync(untracked);
    }

    [Fact]
    public async Task Equal_rows_are_counted()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.StoreAsync(1, Entry("a.txt"), Entry("a.txt"));
        await rig.ClearLogAsync();

        await rig.StoreAsync(2, Entry("a.txt"), Entry("a.txt"));
        Assert.Equal([], await rig.LogAsync());

        await rig.StoreAsync(3, Entry("a.txt"));
        await rig.AssertStoredAsync(Entry("a.txt"));

        await rig.StoreAsync(4, Entry("a.txt"), Entry("a.txt"), Entry("a.txt"));
        await rig.AssertStoredAsync(Entry("a.txt"), Entry("a.txt"), Entry("a.txt"));
    }

    /// <summary>Every column counts, and rows of any size of difference end as the snapshot says.</summary>
    [Fact]
    public async Task Any_sequence_of_snapshots_ends_with_exactly_the_rows_of_the_last_one()
    {
        await using var rig = await Rig.CreateAsync();
        var random = new Random(20261225);
        for (var version = 1; version <= 40; version++)
        {
            var rows = Enumerable.Range(0, random.Next(0, version % 10 == 0 ? 1300 : 40)).Select(_ => new GitChangeEntry
            {
                Path = "p" + random.Next(0, 30),
                OriginalPath = random.Next(3) switch { 0 => null, 1 => "", _ => "old" },
                IndexChange = (GitChangeKind)random.Next(0, 3),
                WorktreeChange = (GitChangeKind)random.Next(0, 3),
                IsTracked = random.Next(2) == 0,
                IsConflicted = random.Next(2) == 0,
                IsSubmodule = random.Next(2) == 0,
                Stamp = random.Next(2) == 0 ? null : new GitFileStamp(random.Next(2), random.Next(2)),
            }).ToArray();

            await rig.StoreAsync(version, rows);

            await rig.AssertStoredAsync(rows);
        }
    }

    [Fact]
    public async Task Rows_of_another_context_and_repository_stay()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.StoreAsync(1, Entry("a.txt"));
        var otherContext = await rig.AddRowOfAnotherContextAsync("a.txt");

        await rig.StoreAsync(2);

        await using var db = rig.Open();
        Assert.Equal(otherContext, Assert.Single(await db.WorkspaceGitContextChangeEntries.AsNoTracking().ToListAsync()).WorkspaceFeatureContextId);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly GitChangesTestDbContext _ctx;
        private readonly GitChangesSnapshotPushHandler _handler;

        private Rig(GitChangesTestDbContext ctx)
        {
            _ctx = ctx;
            _handler = GitChangesPushHandlerTestFactory.Create(ctx, Hub, notifier: Notifier);
        }

        public FakeHubContext<WorkspaceSyncHub> Hub { get; } = new();
        public RecordingGitChangesNotifier Notifier { get; } = new();

        public GrayMoon.App.Data.AppDbContext Open() => new(_ctx.Options);

        public static async Task<Rig> CreateAsync()
        {
            var ctx = await GitChangesTestDbContext.CreateAsync();
            await ctx.DbContext.Database.ExecuteSqlRawAsync("CREATE TABLE RowLog(Id INTEGER PRIMARY KEY, Line TEXT NOT NULL)");
            foreach (var table in new[] { ContextTable, LegacyTable })
            {
                foreach (var (operation, row) in new[] { ("insert", "NEW"), ("update", "NEW"), ("delete", "OLD") })
                {
                    var sql = $"CREATE TRIGGER log_{table}_{operation} AFTER {operation} ON {table} BEGIN INSERT INTO RowLog(Line) VALUES('{table} {operation} ' || {row}.Path); END";
                    await ctx.DbContext.Database.ExecuteSqlRawAsync(sql);
                }
            }

            return new Rig(ctx);
        }

        public Task StoreAsync(long version, params GitChangeEntry[] rows) => _handler.HandleAsync(
            new GitChangesSnapshotNotification
            {
                WorkspaceId = _ctx.WorkspaceId,
                RepositoryId = _ctx.RepositoryId,
                Snapshot = new GitChangeSnapshot
                {
                    Version = version,
                    BranchName = "main",
                    HeadCommit = "abc123",
                    Changes = rows,
                    ScannedAt = DateTimeOffset.UnixEpoch.AddMinutes(version),
                },
            },
            CancellationToken.None);

        public Task ClearLogAsync() => _ctx.DbContext.Database.ExecuteSqlRawAsync("DELETE FROM RowLog");

        public async Task<IReadOnlyList<string>> LogAsync() =>
            await _ctx.DbContext.Database.SqlQueryRaw<string>("SELECT Line AS Value FROM RowLog ORDER BY Id").ToListAsync();

        public async Task<(long Version, DateTimeOffset? ScannedAt, long Revision, string? Digest)> StatusAsync()
        {
            await using var db = Open();
            var status = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync();
            var revision = await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == status.WorkspaceFeatureContextId)
                .Select(c => c.StateRevision).SingleAsync();
            return (status.SnapshotVersion, status.WorkerScannedAt, revision, status.ContentDigest);
        }

        public async Task<IReadOnlyList<string>> IdsAsync()
        {
            await using var db = Open();
            return await db.WorkspaceGitContextChangeEntries.OrderBy(e => e.Path).Select(e => e.WorkspaceGitContextChangeEntryId + " " + e.Path).ToListAsync();
        }

        public async Task AssertStoredAsync(params GitChangeEntry[] rows)
        {
            static string Text(string path, string? original, GitChangeKind index, GitChangeKind worktree, bool tracked, bool conflicted, bool submodule) =>
                $"{path}|{original ?? "null"}|{index}|{worktree}|{tracked}|{conflicted}|{submodule}";

            var expected = rows.Select(r => Text(r.Path, r.OriginalPath, r.IndexChange, r.WorktreeChange, r.IsTracked, r.IsConflicted, r.IsSubmodule)).Order().ToList();
            await using var db = Open();
            Assert.Equal(
                rows.Select(r => Text(r.Path, r.OriginalPath, r.IndexChange, r.WorktreeChange, r.IsTracked, r.IsConflicted, r.IsSubmodule) + $"|{r.Stamp?.WriteTicks}|{r.Stamp?.Length}").Order(),
                (await db.WorkspaceGitContextChangeEntries.AsNoTracking().ToListAsync())
                .Select(r => Text(r.Path, r.OriginalPath, r.IndexChange, r.WorktreeChange, r.IsTracked, r.IsConflicted, r.IsSubmodule) + $"|{r.FileWriteTicks}|{r.FileLength}").Order());
            Assert.Equal(expected, (await db.WorkspaceGitChangeEntries.AsNoTracking().ToListAsync())
                .Select(r => Text(r.Path, r.OriginalPath, r.IndexChange, r.WorktreeChange, r.IsTracked, r.IsConflicted, r.IsSubmodule)).Order());
        }

        public async Task<int> AddRowOfAnotherContextAsync(string path)
        {
            await using var db = Open();
            var context = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, _ctx.WorkspaceId, "other");
            db.WorkspaceGitContextChangeEntries.Add(new GrayMoon.App.Models.WorkspaceGitContextChangeEntry
            {
                WorkspaceFeatureContextId = context.Value,
                WorkspaceRepositoryId = _ctx.WorkspaceRepositoryId,
                Path = path,
            });
            await db.SaveChangesAsync();
            return context.Value;
        }

        public ValueTask DisposeAsync() => _ctx.DisposeAsync();
    }
}
