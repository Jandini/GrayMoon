using GrayMoon.App.Data;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App;

public static partial class Migrations
{
    public static async Task MigrateBranchActivityHistoryAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        await dbContext.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "WorkspaceBranchActivityHistories" (
                "WorkspaceFeatureContextId" INTEGER NOT NULL,
                "WorkspaceRepositoryId" INTEGER NOT NULL,
                "Tip" TEXT NULL,
                "ReadStartedUtcTicks" INTEGER NOT NULL,
                "Payload" TEXT NOT NULL,
                PRIMARY KEY ("WorkspaceFeatureContextId", "WorkspaceRepositoryId"),
                FOREIGN KEY ("WorkspaceFeatureContextId") REFERENCES "WorkspaceFeatureContexts" ("WorkspaceFeatureContextId") ON DELETE CASCADE,
                FOREIGN KEY ("WorkspaceRepositoryId") REFERENCES "WorkspaceRepositories" ("WorkspaceRepositoryId") ON DELETE CASCADE
            );
            """);
        await dbContext.Database.ExecuteSqlRawAsync("""
            CREATE INDEX IF NOT EXISTS "IX_WorkspaceBranchActivityHistories_WorkspaceRepositoryId"
            ON "WorkspaceBranchActivityHistories" ("WorkspaceRepositoryId");
            """);
        logger?.LogDebug("Branch Activity history cache is present.");
    }
}
