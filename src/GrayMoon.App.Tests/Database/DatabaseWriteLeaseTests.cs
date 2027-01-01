using System.Data.Common;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Tests.Conventions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App.Tests.Database;

/// <summary>
/// The write lease itself: its order, every way it ends, what a writer that waited too long is told, and the guard
/// against a write that bypasses it. A lease that is not released stops every write of the App, so each way a write
/// can end is a case here; an update of EF Core that changes one of them fails here.
/// </summary>
public sealed class DatabaseWriteLeaseTests
{
    private const int ReadOnlyError = 8;

    private static Setting Row(string key, string value = "x") => new() { Key = key, Value = value };

    // ---- Every way a write can end ----

    public static TheoryData<string> Endings() => [.. EndingCases.Keys];

    private static readonly Dictionary<string, Func<DatabaseFile, Task>> EndingCases = new()
    {
        ["commit"] = async file =>
        {
            await using var db = file.Open();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Settings.Add(Row("a"));
            await db.SaveChangesAsync();
            Assert.True(file.Gate.IsHeld);
            await transaction.CommitAsync();
            Assert.False(file.Gate.IsHeld, "a committed transaction that is not disposed yet still holds the lease");
        },
        ["commit, synchronous"] = file =>
        {
            using var db = file.Open();
            using var transaction = db.Database.BeginTransaction();
            db.Settings.Add(Row("a"));
            db.SaveChanges();
            Assert.True(file.Gate.IsHeld);
            transaction.Commit();
            Assert.False(file.Gate.IsHeld);
            return Task.CompletedTask;
        },
        ["rollback"] = async file =>
        {
            await using var db = file.Open();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Settings.Add(Row("a"));
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
            Assert.False(file.Gate.IsHeld);
        },
        ["rollback, synchronous"] = file =>
        {
            using var db = file.Open();
            using var transaction = db.Database.BeginTransaction();
            transaction.Rollback();
            Assert.False(file.Gate.IsHeld);
            return Task.CompletedTask;
        },
        ["dispose without commit"] = async file =>
        {
            await using var db = file.Open();
            await using (await db.Database.BeginTransactionAsync())
            {
                db.Settings.Add(Row("a"));
                await db.SaveChangesAsync();
            }

            Assert.False(file.Gate.IsHeld);
            Assert.Null(await file.ReadSettingAsync("a"));
        },
        ["dispose without commit, synchronous"] = file =>
        {
            using var db = file.Open();
            using (db.Database.BeginTransaction())
                db.Settings.ExecuteDelete();
            Assert.False(file.Gate.IsHeld);
            return Task.CompletedTask;
        },
        ["context disposed with an open transaction"] = async file =>
        {
            var db = file.Open();
            await db.Database.BeginTransactionAsync();
            await db.DisposeAsync();
        },
        ["context disposed with an open transaction, synchronous"] = file =>
        {
            var db = file.Open();
            db.Database.BeginTransaction();
            db.Dispose();
            return Task.CompletedTask;
        },
        ["commit fails, then dispose"] = async file =>
        {
            await using var db = file.Open();
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await BreakAForeignKeyAtCommitAsync(db);
                await Assert.ThrowsAsync<SqliteException>(() => transaction.CommitAsync());
            }

            Assert.False(file.Gate.IsHeld);
        },
        ["commit cancelled, then dispose"] = async file =>
        {
            await using var db = file.Open();
            await using (var transaction = await db.Database.BeginTransactionAsync())
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transaction.CommitAsync(new CancellationToken(canceled: true)));
            Assert.False(file.Gate.IsHeld);
        },
        ["command fails"] = async file =>
        {
            await using var db = file.Open();
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM NoSuchTable"));
            Assert.False(file.Gate.IsHeld);
        },
        ["command fails, synchronous"] = file =>
        {
            using var db = file.Open();
            Assert.Throws<SqliteException>(() => db.Database.ExecuteSqlRaw("DELETE FROM NoSuchTable"));
            Assert.False(file.Gate.IsHeld);
            return Task.CompletedTask;
        },
        ["command cancelled after it got the lease"] = async file =>
        {
            using var cancelled = new CancellationTokenSource();
            await using var db = OpenWith(file, new OnCommand(_ => cancelled.Cancel()));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.Settings.ExecuteDeleteAsync(cancelled.Token));
            Assert.False(file.Gate.IsHeld);
        },
        ["save fails"] = async file =>
        {
            await using var db = file.Open();
            db.Settings.Add(Row("seed"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.False(file.Gate.IsHeld);
        },
        ["save fails, synchronous"] = file =>
        {
            using var db = file.Open();
            db.Settings.Add(Row("seed"));
            Assert.Throws<DbUpdateException>(() => db.SaveChanges());
            Assert.False(file.Gate.IsHeld);
            return Task.CompletedTask;
        },
        ["save finds its row gone"] = async file =>
        {
            await using var db = file.Open();
            db.Settings.Update(new Setting { SettingId = 987654, Key = "gone" });
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
            Assert.False(file.Gate.IsHeld);
        },
        ["begin fails"] = async file =>
        {
            await using var other = await file.OpenForeignAsync();
            await using var otherTransaction = other.BeginTransaction();
            await using var db = await OpenImpatientAsync(file);
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.BeginTransactionAsync());
            Assert.False(file.Gate.IsHeld);
        },
        ["begin fails, synchronous"] = async file =>
        {
            await using var other = await file.OpenForeignAsync();
            await using var otherTransaction = other.BeginTransaction();
            await using var db = await OpenImpatientAsync(file);
            Assert.Throws<SqliteException>(() => db.Database.BeginTransaction());
            Assert.False(file.Gate.IsHeld);
        },
        ["another interceptor fails after the begin"] = async file =>
        {
            await using var db = OpenWith(file, new FailingAfterBegin());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.BeginTransactionAsync());
        },
        ["another interceptor fails after the begin, synchronous dispose"] = async file =>
        {
            var db = OpenWith(file, new FailingAfterBegin());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.BeginTransactionAsync());
            db.Dispose();
        },
        ["writer cancelled while it waits"] = async file =>
        {
            await using var holder = file.Open();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            using var cancel = new CancellationTokenSource();
            await using var db = file.Open();
            await using var second = file.Open();
            var begin = db.Database.BeginTransactionAsync(cancel.Token);
            var command = second.Settings.ExecuteDeleteAsync(cancel.Token);
            await Wait.UntilAsync(() => file.Gate.WaitingCount == 2);

            await cancel.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => begin);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command);
            Assert.Equal(0, file.Gate.WaitingCount);
            Assert.True(file.Gate.IsHeld, "a cancelled waiter must not release the lease of the holder");
            await transaction.CommitAsync();
            // The same context can write afterwards.
            db.Settings.Add(Row("after the cancel"));
            await db.SaveChangesAsync();
        },
    };

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task The_lease_ends_with_the_write_and_the_next_write_succeeds(string ending)
    {
        await using var file = await DatabaseFile.CreateAsync();
        file.Gate.RefuseWritesOutsideLease();
        await using (var seed = file.Open())
        {
            seed.Settings.Add(Row("seed"));
            await seed.SaveChangesAsync();
        }

        await EndingCases[ending](file);

        Assert.False(file.Gate.IsHeld);
        Assert.Equal(0, file.Gate.WaitingCount);
        await using var next = file.Open();
        next.Settings.Add(Row("next"));
        await next.SaveChangesAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("x", await file.ReadSettingAsync("next"));
        await AssertRawWriteRefusedAsync(next);
    }

    /// <summary>A lease released twice would let two writers in together: increments get lost or SQLite reports a lock.</summary>
    [Fact]
    public async Task Many_writers_that_commit_fail_and_cancel_keep_the_lease_exclusive()
    {
        await using var file = await DatabaseFile.CreateAsync();
        file.Gate.RefuseWritesOutsideLease();
        await using (var seed = file.Open())
        {
            seed.Settings.Add(Row("counter", "0"));
            await seed.SaveChangesAsync();
        }

        var expected = 0;
        await Task.WhenAll(Enumerable.Range(0, 12).Select(writer => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
            {
                await using var db = file.Open();
                switch ((writer + i) % 4)
                {
                    case 0 or 1:
                        await using (var transaction = await db.Database.BeginTransactionAsync())
                        {
                            var counter = await db.Settings.SingleAsync(s => s.Key == "counter");
                            counter.Value = (int.Parse(counter.Value!) + 1).ToString();
                            await db.SaveChangesAsync();
                            await transaction.CommitAsync();
                        }

                        Interlocked.Increment(ref expected);
                        break;
                    case 2:
                        db.Settings.Add(Row("counter"));
                        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                        break;
                    default:
                        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(1)))
                        {
                            try
                            {
                                await db.Settings.Where(s => s.Key == "nothing").ExecuteDeleteAsync(cancel.Token);
                            }
                            catch (OperationCanceledException)
                            {
                            }
                        }

                        break;
                }
            }
        })));

        Assert.Equal(expected.ToString(), await file.ReadSettingAsync("counter"));
        Assert.False(file.Gate.IsHeld);
        Assert.Equal(0, file.Gate.WaitingCount);
    }

    // ---- Order ----

    [Fact]
    public async Task Writers_get_the_lease_in_the_order_they_asked_and_a_cancelled_one_leaves_the_line()
    {
        await using var file = await DatabaseFile.CreateAsync();
        await using var holder = file.Open();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        using var cancel = new CancellationTokenSource();
        var writers = new List<Task>();
        for (var i = 0; i < 6; i++)
        {
            var key = $"writer {i}";
            var token = i == 2 ? cancel.Token : CancellationToken.None;
            // Every second one is synchronous: both kinds stand in one line.
            writers.Add(i % 2 == 1
                ? Task.Factory.StartNew(
                    () =>
                    {
                        using var db = file.Open();
                        db.Settings.Add(Row(key));
                        db.SaveChanges();
                    },
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                : Task.Run(async () =>
                {
                    await using var db = file.Open();
                    db.Settings.Add(Row(key));
                    await db.SaveChangesAsync(token);
                }));
            await Wait.UntilAsync(() => file.Gate.WaitingCount == i + 1);
        }

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writers[2]);
        Assert.Equal(5, file.Gate.WaitingCount);

        await transaction.CommitAsync();
        writers.RemoveAt(2);
        await Task.WhenAll(writers);

        await using var read = file.Open();
        Assert.Equal(
            ["writer 0", "writer 1", "writer 3", "writer 4", "writer 5"],
            await read.Settings.OrderBy(s => s.SettingId).Select(s => s.Key).ToListAsync());
    }

    [Fact]
    public async Task All_writes_inside_one_transaction_share_its_lease()
    {
        await using var file = await DatabaseFile.CreateAsync();
        file.Gate.RefuseWritesOutsideLease();
        await using var db = file.Open();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var connection = db.Database.GetDbConnection();
        var lease = file.Gate.LeaseOf(connection);
        Assert.NotNull(lease);

        db.Settings.AddRange(Row("a"), Row("b"));
        await db.SaveChangesAsync();
        Assert.Same(lease, file.Gate.LeaseOf(connection));
        await db.Settings.Where(s => s.Key == "a").ExecuteUpdateAsync(u => u.SetProperty(s => s.Value, "2"));
        await db.Database.ExecuteSqlRawAsync("DELETE FROM Settings WHERE \"Key\" = 'b'");
        db.Settings.Add(Row("a"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        await using (var raw = connection.CreateCommand())
        {
            raw.Transaction = transaction.GetDbTransaction();
            raw.CommandText = "INSERT INTO Settings(\"Key\") VALUES('raw')";
            await raw.ExecuteNonQueryAsync();
        }

        Assert.Same(lease, file.Gate.LeaseOf(connection));
        await transaction.CommitAsync();

        Assert.False(file.Gate.IsHeld);
        Assert.Equal("2", await file.ReadSettingAsync("a"));
        Assert.Null(await file.ReadSettingAsync("b"));
    }

    // ---- Waiting too long, holding too long ----

    [Fact]
    public async Task A_write_that_waited_30_seconds_fails_with_the_holder_named_and_without_values()
    {
        var clock = new ManualClock();
        await using var file = await DatabaseFile.CreateAsync(configure: s => s.AddSingleton<TimeProvider>(clock));
        var operation = TestOperations.Create(1, "create-feature", "/overlay", "Creating...");
        await using var holder = file.Open();
        IDbContextTransaction transaction;
        using (OperationAmbient.Enter(operation))
            transaction = await holder.Database.BeginTransactionAsync();
        await using var _ = transaction;
        holder.Settings.Add(Row("token", "a secret value"));
        await holder.SaveChangesAsync();
        clock.Advance(TimeSpan.FromSeconds(5));

        await using var waiter = file.Open();
        await using var command = file.Open();
        waiter.Settings.Add(Row("late"));
        var save = waiter.SaveChangesAsync();
        var update = command.Settings.ExecuteDeleteAsync();
        await Wait.UntilAsync(() => file.Gate.WaitingCount == 2);
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(save.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));

        var failure = await Assert.ThrowsAsync<DatabaseWriteTimeoutException>(() => save);
        await Assert.ThrowsAsync<DatabaseWriteTimeoutException>(() => update);
        Assert.Contains("waited 30 seconds", failure.Message);
        Assert.Contains("held for 35.0 s", failure.Message);
        Assert.Contains($"operation create-feature ({operation.Id})", failure.Message);
        Assert.Contains("INSERT INTO \"Settings\"", failure.Message);
        Assert.DoesNotContain("a secret value", failure.Message);
        // Existing code answers these by trying again or by reporting a cancel.
        Assert.Equal(typeof(Exception), typeof(DatabaseWriteTimeoutException).BaseType);

        await transaction.CommitAsync();
        Assert.Equal(0, file.Gate.WaitingCount);
        await waiter.SaveChangesAsync();
        Assert.Equal("x", await file.ReadSettingAsync("late"));
    }

    [Fact]
    public async Task The_statement_in_a_message_is_cut_after_200_characters()
    {
        var clock = new ManualClock();
        await using var file = await DatabaseFile.CreateAsync(configure: s => s.AddSingleton<TimeProvider>(clock));
        await using var holder = file.Open();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        var statement = "DELETE FROM Settings WHERE 1 = 0 /*" + new string('y', 400) + "*/";
        await holder.Database.ExecuteSqlRawAsync(statement);
        await using var waiter = file.Open();
        var write = waiter.Settings.ExecuteDeleteAsync();
        await Wait.UntilAsync(() => file.Gate.WaitingCount == 1);
        clock.Advance(DatabaseWriteGate.WaitLimit);

        var failure = await Assert.ThrowsAsync<DatabaseWriteTimeoutException>(() => write);

        Assert.EndsWith(statement[..200] + "...", failure.Message);
    }

    [Fact]
    public async Task A_lease_held_longer_than_a_second_is_logged_once()
    {
        var clock = new ManualClock();
        var log = new RecordingLogger<DatabaseWriteGate>();
        await using var file = await DatabaseFile.CreateAsync(configure: s =>
        {
            s.AddSingleton<TimeProvider>(clock);
            s.AddSingleton<ILogger<DatabaseWriteGate>>(log);
        });
        await using (var quick = file.Open())
        {
            await quick.Settings.ExecuteDeleteAsync();
            clock.Advance(TimeSpan.FromSeconds(10));
        }

        await using var db = file.Open();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.Settings.Where(s => s.Key == "slow").ExecuteDeleteAsync();
            clock.Advance(TimeSpan.FromMilliseconds(999));
            Assert.Empty(log.Entries);
            clock.Advance(TimeSpan.FromSeconds(5));
            await transaction.CommitAsync();
        }

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("a write outside an operation", entry.Message);
        Assert.Contains("DELETE FROM \"Settings\"", entry.Message);
    }

    // ---- The guard ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_works_and_afterwards_a_write_outside_the_lease_is_refused(bool from010)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "graymoon-0.1.0.db");
        await using var file = await DatabaseFile.CreateAsync(from010 ? fixture : null, createSchema: false);
        // The order of Program.cs.
        await using (var startup = file.Open())
        {
            startup.Database.EnsureCreated();
            await Migrations.RunAllAsync(startup);
            await startup.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        }

        Assert.Equal(from010 ? 1 : 0, Directory.GetFiles(Path.GetDirectoryName(file.Path)!, "*.bak-*").Length);
        file.Gate.RefuseWritesOutsideLease();

        await using var db = file.Open();
        await AssertRawWriteRefusedAsync(db);
        var returning = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.SqlQueryRaw<string>("UPDATE Settings SET Value = 'bypass' RETURNING Value").ToListAsync());
        Assert.Equal(ReadOnlyError, returning.SqliteErrorCode);

        db.Settings.Add(Row("allowed"));
        await db.SaveChangesAsync();
        await db.Settings.Where(s => s.Key == "allowed").ExecuteUpdateAsync(u => u.SetProperty(s => s.Value, "2"));
        Assert.Equal("2", await file.ReadSettingAsync("allowed"));
        await AssertRawWriteRefusedAsync(db);
    }

    [Fact]
    public async Task The_guard_belongs_to_one_container()
    {
        await using var guarded = await DatabaseFile.CreateAsync();
        await using var starting = await DatabaseFile.CreateAsync();
        guarded.Gate.RefuseWritesOutsideLease();

        await using var db = starting.Open();
        await RawWriteAsync(db);

        Assert.Equal("bypass", await starting.ReadSettingAsync("raw"));
    }

    [Fact]
    public void Program_switches_the_guard_on_after_everything_startup_writes()
    {
        var program = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Program.cs"));
        var guard = program.IndexOf("RefuseWritesOutsideLease()", StringComparison.Ordinal);

        Assert.True(guard > 0);
        foreach (var write in new[] { "EnsureCreated()", "Migrations.RunAllAsync", "ReencryptLegacyTokensAsync", "MarkUnfinishedForRecoveryAsync()", "PruneAsync()" })
            Assert.InRange(program.LastIndexOf(write, StringComparison.Ordinal), 1, guard);
        Assert.True(program.IndexOf("app.Run", StringComparison.Ordinal) > guard);
    }

    // ---- Options ----

    [Fact]
    public async Task Every_connection_has_the_pragmas_and_no_shared_cache()
    {
        await using var file = await DatabaseFile.CreateAsync();
        file.Gate.RefuseWritesOutsideLease();
        await using var first = file.Open();
        await using var second = file.Open();
        foreach (var db in new[] { first, second })
        {
            await db.Database.OpenConnectionAsync();
            Assert.DoesNotContain("Cache", db.Database.GetConnectionString());
            Assert.Equal("wal", await PragmaAsync(db, "journal_mode"));
            Assert.Equal("5000", await PragmaAsync(db, "busy_timeout"));
            Assert.Equal("1", await PragmaAsync(db, "foreign_keys"));
            Assert.Equal("1", await PragmaAsync(db, "synchronous"));
            Assert.Equal("1", await PragmaAsync(db, "query_only"));
        }
    }

    [Fact]
    public void A_configured_setting_of_the_connection_string_is_kept()
    {
        Assert.Equal("Data Source=db/graymoon.db;Default Timeout=5;Foreign Keys=True;", AppDatabase.WithDefaults("Data Source=db/graymoon.db"));
        Assert.Equal(
            "Data Source=x.db;Cache=Private;Default Timeout=9;Foreign Keys=True;",
            AppDatabase.WithDefaults("Data Source=x.db;Cache=Private;Default Timeout=9"));
    }

    [Theory]
    [InlineData("Data Source=:memory:", true)]
    [InlineData("Data Source=name;Mode=Memory;Cache=Shared", true)]
    [InlineData("Data Source=file:name?mode=memory&cache=shared", true)]
    [InlineData("Data Source=db/graymoon.db", false)]
    [InlineData("Data Source=db/graymoon.db;Cache=Shared", false)]
    public void Only_the_data_source_says_whether_a_database_is_in_memory(string connectionString, bool inMemory) =>
        Assert.Equal(inMemory, AppDatabase.IsInMemory(connectionString));

    // ---- Helpers ----

    private static AppDbContext OpenWith(DatabaseFile file, IInterceptor interceptor)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();
        options.UseAppDatabase(AppDatabase.WithDefaults($"Data Source={file.Path}"), file.Gate).AddInterceptors(interceptor);
        return new AppDbContext(options.Options);
    }

    /// <summary>A context whose begin gives up after a second instead of five when another process writes.</summary>
    private static async Task<AppDbContext> OpenImpatientAsync(DatabaseFile file)
    {
        var db = file.Open();
        await db.Database.OpenConnectionAsync();
        ((SqliteConnection)db.Database.GetDbConnection()).DefaultTimeout = 1;
        await db.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout=0;");
        return db;
    }

    /// <summary>Leaves a row without its parent; the deferred check fails the commit.</summary>
    private static async Task BreakAForeignKeyAtCommitAsync(AppDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys=ON;");
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO WorkspaceSelectedFeatureContexts(WorkspaceId, WorkspaceFeatureContextId, UpdatedAt) VALUES(4711, 4711, '2026-01-01')");
    }

    private static async Task RawWriteAsync(AppDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        await using var raw = db.Database.GetDbConnection().CreateCommand();
        raw.CommandText = "INSERT INTO Settings(\"Key\", Value) VALUES('raw', 'bypass')";
        await raw.ExecuteNonQueryAsync();
    }

    private static async Task AssertRawWriteRefusedAsync(AppDbContext db)
    {
        var refused = await Assert.ThrowsAsync<SqliteException>(() => RawWriteAsync(db));
        Assert.Equal(ReadOnlyError, refused.SqliteErrorCode);
    }

    private static async Task<string?> PragmaAsync(AppDbContext db, string name)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"PRAGMA {name};";
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class FailingAfterBegin : DbTransactionInterceptor
    {
        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("another interceptor");
    }

    private sealed class OnCommand(Action<DbCommand> action) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            action(command);
            return ValueTask.FromResult(result);
        }
    }
}
