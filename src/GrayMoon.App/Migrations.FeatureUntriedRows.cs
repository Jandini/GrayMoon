using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App;

public static partial class Migrations
{
    /// <summary>
    /// Strict step 42, values only: a creation that stopped used to leave the repositories it did not try in state
    /// <see cref="WorkspaceFeatureRepositoryState.Pending"/>, which now means "being added, not a member". They become
    /// <see cref="WorkspaceFeatureRepositoryState.NeedsRepair"/>, so Repair finishes them before the Feature is Ready again.
    /// A Feature in lifecycle Creating is left to the reconciler. Idempotent: it runs in the upgrade, before anything can add
    /// a repository to a Feature. No try/catch: a failure reaches <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateFeatureUntriedRowsAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();
        if (!await TableExistsAsync(conn, "WorkspaceFeatureRepositories"))
            return;

        var changed = await dbContext.Database.ExecuteSqlAsync($"""
            UPDATE "WorkspaceFeatureRepositories" SET "State" = {(int)WorkspaceFeatureRepositoryState.NeedsRepair}
            WHERE "State" = {(int)WorkspaceFeatureRepositoryState.Pending}
              AND "WorkspaceFeatureContextId" IN (
                SELECT c."WorkspaceFeatureContextId" FROM "WorkspaceFeatureContexts" c
                JOIN "WorkspaceFeatures" f ON f."WorkspaceFeatureId" = c."WorkspaceFeatureId"
                WHERE f."LifecycleState" = {(int)WorkspaceFeatureLifecycleState.NeedsRepair})
            """);
        logger?.LogInformation("Set {Count} Feature repositories that a stopped creation did not try to NeedsRepair.", changed);
    }
}
