using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Common.Git;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.BranchHistory;

/// <summary>Strict step 38: the three branch history tables, on an existing database and on a new one.</summary>
public sealed class BranchHistoryMigrationTests
{
    private static readonly string[] Tables = ["WorkspaceGitContextBranchHistories", "WorkspaceGitContextCommits", "WorkspaceGitContextCommitFiles"];

    [Fact]
    public async Task A_version_37_database_gets_the_schema_of_the_model_and_keeps_its_data()
    {
        await using var connection = await OpenAsync();
        await using var db = Context(connection);
        await db.Database.CreateSchemaAsync();
        var expected = Describe(connection);
        Assert.Equal(3 + 5, expected.Count(line => line.StartsWith("object", StringComparison.Ordinal)));
        db.Settings.Add(new Setting { Key = "kept", Value = "yes" });
        await db.SaveChangesAsync();
        Execute(connection, string.Concat(Tables.Reverse().Select(t => $"DROP TABLE {t};")) + "PRAGMA user_version = 37;");
        Assert.Empty(Describe(connection));

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));

        Assert.Equal(expected, Describe(connection));
        Assert.Equal((long)Migrations.StrictSteps.Max(s => s.Version), Scalar(connection, "PRAGMA user_version;"));
        Assert.Equal("yes", Scalar(connection, "SELECT Value FROM Settings WHERE Key = 'kept'"));
    }

    [Fact]
    public async Task On_a_new_database_the_step_changes_nothing_also_when_it_runs_twice()
    {
        await using var connection = await OpenAsync();
        await using var db = Context(connection);
        await db.Database.CreateSchemaAsync();
        var expected = Describe(connection);

        var step = Migrations.StrictSteps.Single(s => s.Version == 38);
        await Migrations.RunStrictStepAsync(db, step.Version, step.Name, step.Action, null, NullLogger.Instance);
        await Migrations.MigrateBranchHistoryAsync(db, NullLogger.Instance);

        Assert.Equal(expected, Describe(connection));
    }

    [Fact]
    public async Task The_migrated_tables_hold_a_history_and_go_with_its_context()
    {
        await using var rig = await Rig.CreateAsync(start: false);
        await using var db = await rig.OpenDbAsync();
        await db.Database.ExecuteSqlRawAsync(string.Concat(Tables.Reverse().Select(t => $"DROP TABLE {t};")));
        await Migrations.MigrateBranchHistoryAsync(db);
        var feature = await rig.AddFeatureAsync("feat");
        db.WorkspaceGitContextCommits.Add(new WorkspaceGitContextCommit
        {
            Sha = Rig.Sha("a"),
            History = new WorkspaceGitContextBranchHistory { WorkspaceFeatureContextId = feature.Value, WorkspaceRepositoryId = rig.Ctx.WorkspaceRepositoryId, RangePolicy = GitHistoryRangePolicy.MergedIntoParent },
            Files = [new WorkspaceGitContextCommitFile { Kind = GitChangeKind.Deleted, Path = new string('p', 5000) }],
        });
        await db.SaveChangesAsync();
        Assert.Equal(GitHistoryRangePolicy.MergedIntoParent, (await rig.RowAsync(feature)).RangePolicy);

        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
        await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == feature.Value).ExecuteDeleteAsync();

        Assert.Equal(0, await db.WorkspaceGitContextCommitFiles.CountAsync());
        Assert.Equal(0, await db.WorkspaceGitContextCommits.CountAsync());
        Assert.Equal(0, await db.WorkspaceGitContextBranchHistories.CountAsync());
    }

    /// <summary>Columns, indexes and foreign keys of the three tables, in a form that does not depend on how the SQL was written.</summary>
    private static List<string> Describe(SqliteConnection connection)
    {
        var names = string.Join(',', Tables.Select(t => $"'{t}'"));
        var lines = Rows(connection, $"SELECT 'object', type, name, tbl_name FROM sqlite_master WHERE tbl_name IN ({names}) ORDER BY name");
        foreach (var table in Tables)
        {
            lines.AddRange(Rows(connection, $"SELECT '{table}', name, type, \"notnull\", dflt_value, pk FROM pragma_table_info('{table}') ORDER BY cid"));
            lines.AddRange(Rows(connection, $"SELECT '{table}', \"table\", \"from\", \"to\", on_delete FROM pragma_foreign_key_list('{table}') ORDER BY \"from\""));
            lines.AddRange(Rows(connection, $"SELECT '{table}', l.name, l.\"unique\", i.name FROM pragma_index_list('{table}') l, pragma_index_info(l.name) i ORDER BY l.name, i.seqno"));
        }

        return lines;
    }

    private static List<string> Rows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(string.Join(' ', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "null" : reader.GetValue(i))));
        return rows;
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static AppDbContext Context(SqliteConnection connection) => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
