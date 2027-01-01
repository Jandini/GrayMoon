using System.Data.Common;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.App.Services.Worker;
using GrayMoon.Abstractions.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Sync;

/// <summary>
/// The version check stores what it found with the state rows it read. On the App's WAL file nobody else can write between
/// that read and the save, and everybody can while the check waits for the Worker. The in-memory database of the other
/// tests locks per table and cannot show it.
/// </summary>
public sealed class FileVersionStoreLockTests
{
    [Fact]
    public async Task The_write_lock_holds_from_the_read_of_the_state_rows_to_the_save_and_not_while_the_Worker_is_asked()
    {
        await using var seeded = await SyncStateTestContext.CreateAsync();
        var special = await seeded.GetSpecialContextIdAsync();
        var folder = Directory.CreateTempSubdirectory("graymoon-lock-");
        var seed = Path.Combine(folder.FullName, "seed.db");
        await using (var db = await seeded.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var file = new WorkspaceFile { WorkspaceId = seeded.WorkspaceId, RepositoryId = seeded.RepositoryId, FileName = "v.txt", FilePath = "v.txt" };
            db.WorkspaceFiles.Add(file);
            await db.SaveChangesAsync();
            db.WorkspaceFileVersionConfigs.Add(new WorkspaceFileVersionConfig { FileId = file.FileId, VersionPattern = "V={graymoon-api}" });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"VACUUM INTO {seed}");
        }

        var store = new StoreProbe();
        await using var database = await DatabaseFile.CreateAsync(seed, services =>
        {
            services.AddSingleton<IWorkerBridge>(seeded.WorkerBridge);
            services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(store));
        });
        await using var other = await database.OpenForeignAsync();
        Assert.Equal("wal", await RunAsync(other, "PRAGMA journal_mode=WAL"));
        store.CanOthersWrite = () => CanWriteAsync(other);
        var whileTheWorkerWorks = new List<bool>();
        seeded.WorkerBridge.RespondAsync("CheckFileVersions", async (_, _) =>
        {
            whileTheWorkerWorks.Add(await CanWriteAsync(other));
            return new WorkerCommandResponse(true, new { files = new[] { new { repositoryName = "graymoon-api", filePath = "v.txt", fileName = "v.txt" } } }, null);
        });

        await using (var scope = database.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<WorkspaceFileVersionService>().CheckAndPersistFileVersionStatusAsync(seeded.WorkspaceId, special);

        Assert.Equal([true], whileTheWorkerWorks);
        Assert.Equal((false, false), (store.AtTheLastRead, store.AtTheSave));
        Assert.True(await CanWriteAsync(other));
        folder.Delete(recursive: true);
    }

    /// <summary>Asked from outside the App, so only the lock of the database file answers.</summary>
    internal static async Task<bool> CanWriteAsync(SqliteConnection other)
    {
        try
        {
            await RunAsync(other, "BEGIN IMMEDIATE");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 5) // SQLITE_BUSY
        {
            return false;
        }

        await RunAsync(other, "ROLLBACK");
        return true;
    }

    internal static async Task<string?> RunAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 1;
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private sealed class StoreProbe : SaveChangesInterceptor, IDbCommandInterceptor
    {
        public Func<Task<bool>>? CanOthersWrite { get; set; }
        public bool? AtTheLastRead { get; private set; }
        public bool? AtTheSave { get; private set; }

        public async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (AtTheSave is null && CanOthersWrite is { } canWrite && command.CommandText.Contains("FROM \"WorkspaceRepositoryContextStates\"", StringComparison.Ordinal))
                AtTheLastRead = await canWrite();
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (CanOthersWrite is { } canWrite && eventData.Context!.ChangeTracker.Entries<WorkspaceRepositoryContextState>().Any())
                AtTheSave = await canWrite();
            return result;
        }
    }
}
