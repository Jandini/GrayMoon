using System.Data;
using GrayMoon.App.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App;

public static partial class Migrations
{
    /// <summary>
    /// Strict step 34: the shared and local projections of the read only state (graymoon.json and graymoon.local.json).
    /// Adds <c>WorkspaceRepositories.SharedIsReference</c> and <c>LocalIsReference</c>, and
    /// <c>Workspaces.SharedReferenceDefault</c>, <c>LocalReferenceDefault</c> and <c>LocalSettingsProblem</c>. No local
    /// file existed before this step, so the state stored until now is the shared state: the shared columns are
    /// filled from <c>IsReference</c> and <c>ReferenceDefault</c>, and the local ones stay null (inherit). Idempotent:
    /// the copy runs only when the column was added.
    /// </summary>
    public static async Task MigrateLocalSettingsProjectionAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (await TableExistsAsync(conn, "WorkspaceRepositories"))
        {
            if (!await ColumnExistsAsync(conn, "WorkspaceRepositories", "SharedIsReference"))
            {
                await ExecuteNonQueryAsync(conn, "ALTER TABLE WorkspaceRepositories ADD COLUMN SharedIsReference INTEGER NOT NULL DEFAULT 0");
                await ExecuteNonQueryAsync(conn, "UPDATE WorkspaceRepositories SET SharedIsReference = IsReference");
            }

            if (!await ColumnExistsAsync(conn, "WorkspaceRepositories", "LocalIsReference"))
                await ExecuteNonQueryAsync(conn, "ALTER TABLE WorkspaceRepositories ADD COLUMN LocalIsReference INTEGER NULL");
        }

        if (await TableExistsAsync(conn, "Workspaces"))
        {
            if (!await ColumnExistsAsync(conn, "Workspaces", "SharedReferenceDefault"))
            {
                await ExecuteNonQueryAsync(conn, "ALTER TABLE Workspaces ADD COLUMN SharedReferenceDefault INTEGER NOT NULL DEFAULT 0");
                await ExecuteNonQueryAsync(conn, "UPDATE Workspaces SET SharedReferenceDefault = ReferenceDefault");
            }

            if (!await ColumnExistsAsync(conn, "Workspaces", "LocalReferenceDefault"))
                await ExecuteNonQueryAsync(conn, "ALTER TABLE Workspaces ADD COLUMN LocalReferenceDefault INTEGER NULL");

            await AddNullableTextColumnIfMissingAsync(conn, "Workspaces", "LocalSettingsProblem");
        }

        logger?.LogDebug("Shared and local read only projections are present.");
    }

    private static async Task<bool> ColumnExistsAsync(System.Data.Common.DbConnection conn, string table, string column)
    {
        await using var check = conn.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
        return Convert.ToInt32(await check.ExecuteScalarAsync()) > 0;
    }
}
