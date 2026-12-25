using GrayMoon.App.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App.Tests;

/// <summary>
/// A WAL database file opened with the options of the running App: the connection string Program.cs builds and the
/// context factory <see cref="GrayMoonServiceRegistration"/> registers. In-memory test databases keep the shared
/// cache and have no write lease, so a test about writers waiting for each other needs this.
/// </summary>
internal sealed class DatabaseFile : IAsyncDisposable
{
    private readonly string _directory;
    private readonly WebApplication _app;

    private DatabaseFile(string directory, string path, WebApplication app)
    {
        _directory = directory;
        Path = path;
        _app = app;
    }

    public string Path { get; }
    public IServiceProvider Services => _app.Services;
    public IDbContextFactory<AppDbContext> Factory => Services.GetRequiredService<IDbContextFactory<AppDbContext>>();

    /// <param name="copyFrom">A database file to start from; without it the current schema is created.</param>
    public static async Task<DatabaseFile> CreateAsync(string? copyFrom = null, Action<IServiceCollection>? configure = null, bool createSchema = true)
    {
        var directory = Directory.CreateTempSubdirectory("graymoon-db-").FullName;
        var path = System.IO.Path.Combine(directory, "graymoon.db");
        if (copyFrom is not null)
            File.Copy(copyFrom, path);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddGrayMoonServices(builder.Configuration, AppDatabase.WithDefaults($"Data Source={path}"));
        configure?.Invoke(builder.Services);
        // Built, not started: only the database services are used.
        var file = new DatabaseFile(directory, path, builder.Build());
        if (copyFrom is null && createSchema)
        {
            await using var db = file.Open();
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        }

        return file;
    }

    public DatabaseWriteGate Gate => Services.GetRequiredService<DatabaseWriteGate>();

    public AppDbContext Open() => Factory.CreateDbContext();

    /// <summary>A connection of another process: plain ADO.NET, outside the App's options and its line of writers.</summary>
    public async Task<SqliteConnection> OpenForeignAsync()
    {
        var connection = new SqliteConnection($"Data Source={Path};Pooling=False");
        await connection.OpenAsync();
        return connection;
    }

    public async Task<string?> ReadSettingAsync(string key)
    {
        await using var db = Open();
        return await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).SingleOrDefaultAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A pooled handle of a parallel test's ClearAllPools can hold the file for a moment; it is a temp folder.
        }
    }
}
