using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace GrayMoon.App.Data;

/// <summary>How the App opens its SQLite database: the connection string defaults and the options of every production <see cref="AppDbContext"/>.</summary>
public static class AppDatabase
{
    /// <summary>
    /// Adds the settings the App needs to a configured connection string; a setting that is already there is kept.
    /// The shared cache is not one of them: with it readers wait for the writer, and <c>busy_timeout</c> does not apply.
    /// </summary>
    public static string WithDefaults(string connectionString)
    {
        connectionString = EnsureSetting(connectionString, "Default Timeout=", "Default Timeout=5");
        return EnsureSetting(connectionString, "Foreign Keys=", "Foreign Keys=True");
    }

    /// <summary>The options of every <see cref="AppDbContext"/> of the App: pragmas on each connection, and the write lease.</summary>
    internal static DbContextOptionsBuilder UseAppDatabase(this DbContextOptionsBuilder options, string connectionString, DatabaseWriteGate gate)
    {
        options.UseSqlite(connectionString).AddInterceptors(SqliteConnectionPragmasInterceptor.Instance);
        // A memory database is a test's: its connections share one cache, where SQLite itself locks per table.
        if (!IsInMemory(connectionString))
        {
            options.AddInterceptors(new DatabaseWriteInterceptor(gate));
            options.ReplaceService<IRelationalTransactionFactory, LeasedTransactionFactory>();
        }

        return options;
    }

    /// <summary>Decided by the data source: a database file can be opened with a shared cache too.</summary>
    internal static bool IsInMemory(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        var source = builder.DataSource;
        return builder.Mode == SqliteOpenMode.Memory
            || source.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || (source.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                && (source.Contains(":memory:", StringComparison.OrdinalIgnoreCase) || source.Contains("mode=memory", StringComparison.OrdinalIgnoreCase)));
    }

    private static string EnsureSetting(string connectionString, string keyPrefix, string assignment)
    {
        if (connectionString.Contains(keyPrefix, StringComparison.OrdinalIgnoreCase))
            return connectionString;
        if (!connectionString.EndsWith(';'))
            connectionString += ';';
        return connectionString + assignment + ';';
    }
}
