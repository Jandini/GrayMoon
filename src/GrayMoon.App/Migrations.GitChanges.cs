using System.Data;
using GrayMoon.App.Data;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App;

public static partial class Migrations
{
    /// <summary>
    /// Path indexes for Git Changes Layer B prefix/search queries. Strict step 13. Idempotent.
    /// Replaces the (context, repo) index whose prefix is covered by the new (context, repo, Path) index.
    /// </summary>
    public static async Task MigrateGitChangesPathIndexesAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await using (var drop = conn.CreateCommand())
        {
            drop.CommandText = """DROP INDEX IF EXISTS "IX_WorkspaceGitContextChangeEntries_Context_Repo";""";
            await drop.ExecuteNonQueryAsync();
        }

        foreach (var sql in new[]
        {
            """
            CREATE INDEX IF NOT EXISTS "IX_WorkspaceGitContextChangeEntries_Context_Repo_Path"
            ON "WorkspaceGitContextChangeEntries" ("WorkspaceFeatureContextId", "WorkspaceRepositoryId", "Path")
            """,
            """
            CREATE INDEX IF NOT EXISTS "IX_WorkspaceGitContextChangeEntries_Context_Path"
            ON "WorkspaceGitContextChangeEntries" ("WorkspaceFeatureContextId", "Path")
            """,
        })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        logger?.LogDebug("Git Changes path indexes are present.");
    }

    /// <summary>
    /// Content digest and distinct path count on the context repository status. Strict step 14. Idempotent,
    /// nullable columns only: rows written before this step stay null until their next snapshot.
    /// </summary>
    public static async Task MigrateGitChangesContentDigestAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await AddNullableTextColumnIfMissingAsync(conn, "WorkspaceGitContextRepositoryStatuses", "ContentDigest");
        await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitContextRepositoryStatuses", "PathCount");

        logger?.LogDebug("Git Changes content digest columns are present.");
    }

    /// <summary>
    /// The stamp of a changed file, and since which scan a repository has its list. Strict step 39. Idempotent. The stamps come with
    /// the next scan. The list of a repository that was scanned before counts as new at its last scan, so no reader meets a null there.
    /// </summary>
    public static async Task MigrateGitChangesFileStampsAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "WorkspaceGitContextChangeEntries"))
            return;

        await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitContextChangeEntries", "FileWriteTicks");
        await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitContextChangeEntries", "FileLength");
        await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitContextRepositoryStatuses", "ContentVersion");
        await ExecuteNonQueryAsync(conn, """
            UPDATE "WorkspaceGitContextRepositoryStatuses" SET "ContentVersion" = "SnapshotVersion"
            WHERE "ContentVersion" IS NULL AND "SnapshotVersion" > 0;
            """);

        logger?.LogDebug("Git Changes file stamp and content version columns are present.");
    }

    /// <summary>The version of the last failed read of a repository. Strict step 45. Idempotent. No failure was stored before it, so each row keeps null.</summary>
    public static async Task MigrateGitChangesErrorVersionAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "WorkspaceGitContextRepositoryStatuses"))
            return;

        await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitContextRepositoryStatuses", "LastErrorVersion");

        logger?.LogDebug("Git Changes error version column is present.");
    }

    /// <summary>
    /// Why the lines of a repository could not be counted. Strict step 46. The counts from before could be too low, because a failed count was stored
    /// as 0, large new files were left out and a save kept the older numbers. They go for each repository with files; the page counts again.
    /// </summary>
    public static async Task MigrateGitChangesLineStatsReasonAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        await AddGitChangesLineStatsReasonColumnsAsync(dbContext);
        var conn = dbContext.Database.GetDbConnection();
        if (!await TableExistsAsync(conn, "WorkspaceGitContextRepositoryStatuses"))
            return;

        await ExecuteNonQueryAsync(conn, """
            UPDATE "WorkspaceGitContextRepositoryStatuses"
            SET "Insertions" = NULL, "Deletions" = NULL, "StagedInsertions" = NULL, "StagedDeletions" = NULL
            WHERE "ChangedCount" > 0 OR "StagedCount" > 0;
            """);

        logger?.LogDebug("Git Changes line count reason columns are present, and the older counts are gone.");
    }

    /// <summary>The columns of <see cref="MigrateGitChangesLineStatsReasonAsync"/> alone. Idempotent, and it changes no row: it runs before each later step too.</summary>
    internal static async Task AddGitChangesLineStatsReasonColumnsAsync(AppDbContext dbContext)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "WorkspaceGitContextRepositoryStatuses"))
            return;

        await AddNullableTextColumnIfMissingAsync(conn, "WorkspaceGitContextRepositoryStatuses", "LineStatsReason");
        await AddNullableTextColumnIfMissingAsync(conn, "WorkspaceGitContextRepositoryStatuses", "StagedLineStatsReason");
    }

    /// <summary>The id of the staged content of a file with a change on both sides. Strict step 47. Idempotent. The ids come with the next scan.</summary>
    public static async Task MigrateGitChangesIndexIdAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "WorkspaceGitContextChangeEntries"))
            return;

        await AddNullableTextColumnIfMissingAsync(conn, "WorkspaceGitContextChangeEntries", "IndexId");

        logger?.LogDebug("Git Changes index id column is present.");
    }
}
