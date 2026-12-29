using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App;

public static partial class Migrations
{
    /// <summary>
    /// Strict step 41, values only: a removal that stopped used to leave the repositories it kept in state
    /// <see cref="WorkspaceFeatureRepositoryState.Removing"/>, and no operation takes such a repository any more. What they were
    /// before was not stored, so they become <see cref="WorkspaceFeatureRepositoryState.NeedsRepair"/>, and the reconciler makes
    /// one with a complete worktree Ready. A Feature in lifecycle Removing is left alone: its removal was cut off by the App
    /// stop and is run again. Idempotent. No try/catch: a failure reaches <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateFeatureRemovingRowsAsync(AppDbContext dbContext)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();
        if (!await TableExistsAsync(conn, "WorkspaceFeatureRepositories"))
            return;

        await dbContext.Database.ExecuteSqlAsync($"""
            UPDATE "WorkspaceFeatureRepositories" SET "State" = {(int)WorkspaceFeatureRepositoryState.NeedsRepair}
            WHERE "State" = {(int)WorkspaceFeatureRepositoryState.Removing}
              AND (CASE WHEN json_valid("RemovalOutcomeJson") THEN json_extract("RemovalOutcomeJson", '$.stateBeforeRemoval') END) IS NULL
              AND "WorkspaceFeatureContextId" IN (
                SELECT c."WorkspaceFeatureContextId" FROM "WorkspaceFeatureContexts" c
                JOIN "WorkspaceFeatures" f ON f."WorkspaceFeatureId" = c."WorkspaceFeatureId"
                WHERE f."LifecycleState" = {(int)WorkspaceFeatureLifecycleState.NeedsRepair})
            """);
    }
}
