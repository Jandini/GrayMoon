using GrayMoon.App.Data;
using GrayMoon.App.Services.Ai;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests;

/// <summary>The Cursor CLI choice for tests that are not about it: nothing is saved, so the Worker is told no CLI name.</summary>
internal static class TestCursorCli
{
    private const string ConnectionString = "Data Source=no-cursor-cli-choice;Mode=Memory;Cache=Shared";

    private static readonly Lazy<CursorCliChoice> Shared = new(() =>
    {
        var keepAlive = new SqliteConnection(ConnectionString);
        keepAlive.Open();
        var factory = new Factory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(ConnectionString).Options, keepAlive);
        using var db = factory.CreateDbContext();
        db.Database.EnsureCreated();
        return new CursorCliChoice(factory);
    });

    public static CursorCliChoice NoChoice => Shared.Value;

    private sealed class Factory(DbContextOptions<AppDbContext> options, SqliteConnection keepAlive) : IDbContextFactory<AppDbContext>
    {
        /// <summary>The database lives as long as one connection to it is open.</summary>
        private readonly SqliteConnection _keepAlive = keepAlive;

        public AppDbContext CreateDbContext()
        {
            GC.KeepAlive(_keepAlive);
            return new AppDbContext(options);
        }
    }
}
