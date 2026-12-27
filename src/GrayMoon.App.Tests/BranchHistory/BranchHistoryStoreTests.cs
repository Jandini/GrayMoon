using System.Data.Common;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.Common.Git;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.BranchHistory.Rig;

namespace GrayMoon.App.Tests.BranchHistory;

/// <summary>How a history gets into the database: new rows go around <c>SaveChanges</c>, and must be the ones it would write.</summary>
public sealed class BranchHistoryStoreTests
{
    /// <summary>Counts the statements EF Core sends, and gives every connection a SQL function a trigger can call.</summary>
    private sealed class Statements : DbCommandInterceptor, IDbConnectionInterceptor
    {
        private int _count;

        public Action? OnInserted { get; set; }

        public int Take() => Interlocked.Exchange(ref _count, 0);

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref _count);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }

        public Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            ((SqliteConnection)connection).CreateFunction("row_inserted", () =>
            {
                OnInserted?.Invoke();
                return 0;
            });
            return Task.CompletedTask;
        }
    }

    private static GitHistoryCommit CommitWith(string name, int files, params string[] parents) =>
        Commit(name, parents) with { Files = [.. Enumerable.Range(0, files).Select(i => File($"src/{name}/{i}.cs"))] };

    private static async Task<(BranchHistoryTarget Target, BranchHistoryAnswer Answer)> AnswerAsync(Rig rig, params GitHistoryCommit[] commits)
    {
        rig.WorkspaceCheckout.Commits = commits;
        await rig.Store.EnsureViewedAsync(rig.Workspace.Value, CancellationToken.None);
        var target = (await rig.Store.LoadTargetAsync(new BranchHistoryKey(rig.Workspace.Value, rig.Ctx.WorkspaceRepositoryId), CancellationToken.None))!;
        var request = target.RequestFor("feature/x");
        var history = rig.WorkspaceCheckout.Answer(request);
        return (target, new BranchHistoryAnswer(request, history, commits));
    }

    /// <summary>
    /// Regression (review 2026-12-26): the first store of a long history held the write lease of the App for up to a minute,
    /// and other writes gave up. EF Core sent more statements the more files there were; none of them may depend on that.
    /// </summary>
    [Fact]
    public async Task The_number_of_statements_does_not_grow_with_the_history()
    {
        async Task<int> CountAsync(int commits, int files)
        {
            var statements = new Statements();
            await using var rig = await CreateAsync(start: false, configureDb: o => o.AddInterceptors(statements));
            var (target, answer) = await AnswerAsync(rig, [.. Enumerable.Range(0, commits).Select(i => CommitWith($"c{i}", files, i + 1 < commits ? $"c{i + 1}" : "base"))]);
            statements.Take();
            Assert.Equal(1, await rig.Store.PublishAsync(target, answer, CancellationToken.None));
            var count = statements.Take();
            Assert.Equal(commits * files, (await rig.CommitsAsync(rig.Workspace)).Sum(c => c.Files.Count));
            return count;
        }

        Assert.Equal(await CountAsync(1, 1), await CountAsync(60, 50));
    }

    /// <summary>Every kind of change, null and value in every column: what SaveChanges writes for the same rows is the measure.</summary>
    [Fact]
    public async Task The_stored_rows_are_those_that_SaveChanges_writes_and_read_back_as_the_answer()
    {
        await using var rig = await CreateAsync(start: false);
        var files = Enum.GetValues<GitChangeKind>().Select((kind, i) => new GitRevisionFileChange
        {
            Kind = kind, Path = $"src/{kind}.cs",
            OldMode = i % 2 == 0 ? "100644" : null, NewMode = i % 2 == 0 ? null : "160000", OldBlob = i % 2 == 0 ? Sha("old") : null, NewBlob = i % 2 == 0 ? null : Sha("new"),
        }).Concat([
            new() { Kind = GitChangeKind.Renamed, Path = "Zażółć/gęślą jaźń's \"file\"; DROP TABLE x.cs", OriginalPath = "日本語/ファイル 😀.txt", Similarity = 97, OldMode = "100644", NewMode = "100755", OldBlob = Sha("a"), NewBlob = Sha("b") },
            new() { Kind = GitChangeKind.Copied, Path = "0123", OriginalPath = "1e5", Similarity = 0 },
        ]).ToList();
        var (target, answer) = await AnswerAsync(rig,
            Commit("merge", "left", "right") with { Subject = "Ünïcode 😀 '--", AuthorName = "Ådä O'Neil", Files = files },
            Commit("right", "root") with { AuthoredAt = null, CommittedAt = null, Subject = "", Files = [] },
            Commit("left", "root") with { AuthoredAt = new DateTimeOffset(2026, 3, 1, 23, 59, 59, 123, TimeSpan.FromHours(5)).AddTicks(4567) },
            Commit("root", "base"));

        Assert.Equal(1, await rig.Store.PublishAsync(target, answer, CancellationToken.None));

        var stored = await rig.CommitsAsync(rig.Workspace);
        Assert.Equal(4, stored.Count);
        foreach (var commit in stored)
        {
            var given = answer.Commits.Single(c => c.Sha == commit.Sha);
            Assert.Equal((given.AuthorName, given.Subject, string.Join(' ', given.Parents), given.Files.Count), (commit.AuthorName, commit.Subject, commit.ParentShas, commit.FileCount));
            Assert.Equal((given.AuthoredAt?.UtcDateTime, given.CommittedAt?.UtcDateTime), (commit.AuthoredAtUtc, commit.CommittedAtUtc));
            Assert.Equal(
                given.Files.Select((f, seq) => (seq, f.Kind, f.Path, f.OriginalPath, f.Similarity, f.OldMode, f.NewMode, f.OldBlob, f.NewBlob)),
                commit.Files.Select(f => (f.Seq, f.Kind, f.Path, f.OriginalPath, f.Similarity, f.OldMode, f.NewMode, f.OldBlob, f.NewBlob)));
        }

        // The same rows again, by EF Core and for another history.
        var other = await rig.AddFeatureAsync("other");
        await using var db = await rig.OpenDbAsync();
        var row = new WorkspaceGitContextBranchHistory { WorkspaceFeatureContextId = other.Value, WorkspaceRepositoryId = rig.Ctx.WorkspaceRepositoryId };
        db.Add(row);
        await db.SaveChangesAsync();
        foreach (var commit in stored)
        {
            commit.Id = 0;
            commit.HistoryId = row.Id;
            commit.Files.ForEach(f => f.Id = f.CommitId = 0);
        }

        db.AddRange(stored);
        await db.SaveChangesAsync();
        foreach (var (type, order) in new[] { (typeof(WorkspaceGitContextCommit), "t.Ordinal"), (typeof(WorkspaceGitContextCommitFile), "c.Ordinal, t.Seq") })
        {
            var ours = await RawAsync(db, type, order, target.HistoryId);
            Assert.NotEmpty(ours);
            Assert.Equal(await RawAsync(db, type, order, row.Id), ours);
        }
    }

    /// <summary>The type and the value of every column as SQLite holds them, without the ids that differ.</summary>
    private static async Task<List<string>> RawAsync(AppDbContext db, Type type, string order, int historyId)
    {
        var entity = db.Model.FindEntityType(type)!;
        var columns = entity.GetProperties().Select(p => p.GetColumnName()).Where(c => c is not ("Id" or "HistoryId" or "CommitId"));
        var join = type == typeof(WorkspaceGitContextCommit) ? "c.Id = t.Id" : "c.Id = t.CommitId";
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT {string.Join(" || '|' || ", columns.Select(c => $"'{c}:' || typeof(t.{c}) || quote(t.{c})"))} "
            + $"FROM {entity.GetTableName()} t JOIN WorkspaceGitContextCommits c ON {join} WHERE c.HistoryId = {historyId} ORDER BY {order}";
        await db.Database.OpenConnectionAsync();
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(0));
        return rows;
    }

    /// <summary>A column that is added later must be in the command, or it would silently stay empty.</summary>
    [Fact]
    public async Task The_commands_write_every_column_of_their_tables()
    {
        await using var rig = await CreateAsync(start: false);
        await using var db = await rig.OpenDbAsync();
        await AssertAsync(new PreparedInsert<WorkspaceGitContextCommit>(db).Columns, "WorkspaceGitContextCommits");
        await AssertAsync(new PreparedInsert<WorkspaceGitContextCommitFile>(db).Columns, "WorkspaceGitContextCommitFiles");

        async Task AssertAsync(IReadOnlyList<string> written, string table)
        {
            var model = db.Model.GetEntityTypes().Single(e => e.GetTableName() == table).GetProperties().Select(p => p.GetColumnName());
            var stored = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info({0})", table).ToListAsync();
            Assert.Equal(model.Order(), written.Append("Id").Order());
            Assert.Equal(stored.Order(), written.Append("Id").Order());
        }
    }

    /// <summary>As the App runs: a database file whose connections refuse every write that does not hold the lease.</summary>
    [Fact]
    public async Task A_history_is_stored_under_the_write_guard_of_the_App()
    {
        await using var file = await DatabaseFile.CreateAsync();
        var row = new WorkspaceGitContextBranchHistory();
        await using (var db = file.Open())
        {
            var link = new WorkspaceRepositoryLink
            {
                Workspace = new Workspace { Name = "w" },
                Repository = new Repository
                {
                    Connector = new Connector { ConnectorName = "c", ConnectorType = ConnectorType.GitHub, ApiBaseUrl = "https://api.github.com" },
                    RepositoryName = "r", OrgName = "o", Visibility = "Public", CloneUrl = "https://github.com/o/r.git",
                },
            };
            db.Add(link);
            await db.SaveChangesAsync();
            row.WorkspaceRepositoryId = link.WorkspaceRepositoryId;
            row.WorkspaceFeatureContext = new WorkspaceFeatureContext { WorkspaceId = link.WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow };
            db.Add(row);
            await db.SaveChangesAsync();
        }

        file.Gate.RefuseWritesOutsideLease();
        var store = file.Services.GetRequiredService<BranchHistoryStore>();
        var key = new BranchHistoryKey(row.WorkspaceFeatureContextId, row.WorkspaceRepositoryId);
        // The second one moves a commit, deletes one and adds one.
        foreach (var (commits, generation) in new[]
        {
            (new[] { CommitWith("b", 3, "a"), CommitWith("a", 2, "base") }, 1L),
            ([CommitWith("c", 4, "b"), CommitWith("b", 3, "a")], 2L),
        })
        {
            var target = (await store.LoadTargetAsync(key, CancellationToken.None))!;
            var request = target.RequestFor("feature/x");
            var history = new FakeCheckout { Commits = commits }.Answer(request);

            Assert.Equal(generation, await store.PublishAsync(target, new BranchHistoryAnswer(request, history, commits), CancellationToken.None));

            Assert.False(file.Gate.IsHeld);
            await using var db = file.Open();
            Assert.Equal(
                commits.Reverse().Select(c => (c.Subject, c.Files.Count)),
                (await db.WorkspaceGitContextCommits.AsNoTracking().OrderBy(c => c.Ordinal).Select(c => new { c.Subject, c.Files.Count }).ToListAsync()).Select(c => (c.Subject, c.Count)));

            // The guard is on: the same command without the lease is refused.
            await db.Database.OpenConnectionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "DELETE FROM WorkspaceGitContextCommitFiles";
            Assert.Equal(8, (await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync())).SqliteErrorCode);
        }
    }

    /// <summary>Merges have no files of their own, so a long row of them must notice a cancel too.</summary>
    [Fact]
    public async Task A_store_of_commits_without_files_stops_at_a_cancel()
    {
        var statements = new Statements();
        await using var rig = await CreateAsync(start: false, configureDb: o => o.AddInterceptors(statements));
        await using (var db = await rig.OpenDbAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER told AFTER INSERT ON WorkspaceGitContextCommits BEGIN SELECT row_inserted(); END");
        var (target, answer) = await AnswerAsync(rig, [.. Enumerable.Range(0, 6).Select(i => CommitWith($"c{i}", 0, i < 5 ? $"c{i + 1}" : "base"))]);
        using var cancel = new CancellationTokenSource();
        var inserted = 0;
        statements.OnInserted = () =>
        {
            if (++inserted == 3)
                cancel.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Store.PublishAsync(target, answer, cancel.Token));

        Assert.Equal(3, inserted);
        Assert.Empty(await rig.CommitsAsync(rig.Workspace));
    }

    [Fact]
    public async Task A_store_that_is_cancelled_in_the_middle_leaves_the_old_history_whole()
    {
        var statements = new Statements();
        await using var rig = await CreateAsync(start: false, configureDb: o => o.AddInterceptors(statements));
        var (target, answer) = await AnswerAsync(rig, CommitWith("b", 2, "a"), CommitWith("a", 3, "base"));
        await rig.Store.PublishAsync(target, answer, CancellationToken.None);
        await using (var db = await rig.OpenDbAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER told AFTER INSERT ON WorkspaceGitContextCommitFiles BEGIN SELECT row_inserted(); END");
        (target, answer) = await AnswerAsync(rig, CommitWith("d", 5, "c"), CommitWith("c", 5, "base"));
        using var cancel = new CancellationTokenSource();
        var inserted = 0;
        statements.OnInserted = () =>
        {
            if (++inserted == 7)
                cancel.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Store.PublishAsync(target, answer, cancel.Token));

        Assert.Equal(7, inserted);
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));
        Assert.Equal([3, 2], (await rig.CommitsAsync(rig.Workspace)).Select(c => c.Files.Count));
        Assert.Equal((1, Sha("b")), ((await rig.RowAsync(rig.Workspace)).Generation, (await rig.RowAsync(rig.Workspace)).TipSha));

        statements.OnInserted = null;
        Assert.Equal(2, await rig.Store.PublishAsync(target, answer, CancellationToken.None));
        Assert.Equal(["c", "d"], await rig.SubjectsAsync(rig.Workspace));
    }
}
