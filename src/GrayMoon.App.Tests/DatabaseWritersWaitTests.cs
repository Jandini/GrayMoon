using System.Diagnostics;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests;

/// <summary>
/// One writer never makes another one fail, and never blocks a reader. A burst of Git Changes snapshots made Create
/// Feature fail with "database table is locked": a blocked writer polled for 5 seconds and then gave up.
/// </summary>
public sealed class DatabaseWritersWaitTests
{
    /// <summary>Longer than the command timeout and the busy timeout (both 5 seconds): a writer that polls has given up by then.</summary>
    private static readonly TimeSpan LongWrite = TimeSpan.FromMilliseconds(6500);

    private static readonly (string Name, Func<AppDbContext, string, Task> Write)[] Forms =
    [
        ("SaveChangesAsync, one row", (db, key) =>
        {
            db.Settings.Add(new Setting { Key = key, Value = "new" });
            return db.SaveChangesAsync();
        }),
        ("SaveChangesAsync, many rows", (db, key) =>
        {
            db.Settings.Add(new Setting { Key = key, Value = "new" });
            db.Settings.AddRange(Enumerable.Range(0, 50).Select(i => new Setting { Key = $"{key}-{i}", Value = "x" }));
            return db.SaveChangesAsync();
        }),
        ("SaveChanges", (db, key) =>
        {
            db.Settings.Add(new Setting { Key = key, Value = "new" });
            db.SaveChanges();
            return Task.CompletedTask;
        }),
        ("ExecuteUpdateAsync", (db, key) => db.Settings.Where(s => s.Key == "old " + key).ExecuteUpdateAsync(u => u.SetProperty(s => s.Key, key))),
        ("ExecuteUpdate", (db, key) =>
        {
            db.Settings.Where(s => s.Key == "old " + key).ExecuteUpdate(u => u.SetProperty(s => s.Key, key));
            return Task.CompletedTask;
        }),
        ("ExecuteDeleteAsync", (db, key) => db.Settings.Where(s => s.Key == "old " + key).ExecuteDeleteAsync()),
        ("ExecuteDelete", (db, key) =>
        {
            db.Settings.Where(s => s.Key == "old " + key).ExecuteDelete();
            return Task.CompletedTask;
        }),
        ("ExecuteSqlRawAsync", (db, key) => db.Database.ExecuteSqlRawAsync("UPDATE Settings SET \"Key\" = {0} WHERE \"Key\" = {1}", key, "old " + key)),
        ("BeginTransactionAsync", async (db, key) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Settings.Add(new Setting { Key = key, Value = "new" });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }),
    ];

    [Fact]
    [Trait("Category", "Long")]
    public async Task Every_form_of_write_waits_for_a_write_that_takes_longer_than_the_command_timeout()
    {
        await using var file = await DatabaseFile.CreateAsync();
        await using (var seed = file.Open())
        {
            seed.Settings.AddRange(Forms.Where(f => f.Name.StartsWith("Execute", StringComparison.Ordinal)).Select(f => new Setting { Key = "old " + f.Name, Value = "old" }));
            await seed.SaveChangesAsync();
        }

        await using var holder = file.Open();
        var transaction = await holder.Database.BeginTransactionAsync();
        holder.Settings.Add(new Setting { Key = "holder", Value = "1" });
        await holder.SaveChangesAsync();

        // The synchronous forms block their thread, so each write gets its own.
        var writes = Forms.Select(form => Task.Factory.StartNew(
            async () =>
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await using var db = file.Open();
                    await form.Write(db, form.Name);
                    return null;
                }
                catch (Exception ex)
                {
                    return $"{form.Name} failed after {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s: {(ex.InnerException ?? ex).Message}";
                }
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToList();

        await Task.Delay(LongWrite);
        await transaction.CommitAsync();
        await transaction.DisposeAsync();

        var failures = (await Task.WhenAll(writes)).OfType<string>().ToList();
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

        await using var read = file.Open();
        var keys = await read.Settings.AsNoTracking().Select(s => s.Key).ToListAsync();
        Assert.Contains("holder", keys);
        Assert.DoesNotContain(keys, key => key.StartsWith("old ", StringComparison.Ordinal));
        Assert.Equal(
            Forms.Select(f => f.Name).Where(name => !name.StartsWith("ExecuteDelete", StringComparison.Ordinal)).Order(),
            keys.Where(key => Forms.Any(f => f.Name == key)).Order());
    }

    [Fact]
    public async Task A_reader_is_not_blocked_by_an_open_write_and_sees_the_last_committed_state()
    {
        await using var file = await DatabaseFile.CreateAsync();
        await using (var seed = file.Open())
        {
            seed.Settings.Add(new Setting { Key = "k", Value = "committed" });
            await seed.SaveChangesAsync();
        }

        await using var writer = file.Open();
        await using var transaction = await writer.Database.BeginTransactionAsync();
        await writer.Settings.ExecuteUpdateAsync(u => u.SetProperty(s => s.Value, "not committed"));

        Assert.Equal("committed", await file.ReadSettingAsync("k"));

        await transaction.CommitAsync();
        Assert.Equal("not committed", await file.ReadSettingAsync("k"));
    }
}
