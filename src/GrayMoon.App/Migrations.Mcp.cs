using System.Data;
using GrayMoon.App.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App;

public static partial class Migrations
{
    /// <summary>
    /// Strict step 26: the MCP access tables. Creates <c>McpGrants</c> (one row per agent client grant; only the
    /// token's hash is stored) and adds <c>Workspaces.McpEnabled</c> (the per-Workspace "Let AI agents use GrayMoon"
    /// switch, off for every existing Workspace). Idempotent. No try/catch: a failure reaches
    /// <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateMcpAccessAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "McpGrants" (
                "McpGrantId" INTEGER NOT NULL CONSTRAINT "PK_McpGrants" PRIMARY KEY AUTOINCREMENT,
                "ClientId" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "TokenHash" TEXT NOT NULL,
                "Capabilities" INTEGER NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "RevokedAt" TEXT NULL,
                "LastSeenAt" TEXT NULL,
                "LastClientName" TEXT NULL,
                "LastClientVersion" TEXT NULL
            )
            """);
        await ExecuteNonQueryAsync(conn, """
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_McpGrants_TokenHash" ON "McpGrants" ("TokenHash")
            """);

        if (await TableExistsAsync(conn, "Workspaces"))
        {
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'McpEnabled'";
            if (Convert.ToInt32(await check.ExecuteScalarAsync()) == 0)
                await ExecuteNonQueryAsync(conn, "ALTER TABLE Workspaces ADD COLUMN McpEnabled INTEGER NOT NULL DEFAULT 0");
        }

        logger?.LogDebug("McpGrants and Workspaces.McpEnabled are present.");
    }

    /// <summary>
    /// Strict step 27: adds <c>WorkspaceFeatureContexts.StateRevision</c>, the per-context counter that MCP reads
    /// report so a caller can ask "what changed since revision N". Existing contexts start at 0. Idempotent.
    /// </summary>
    public static async Task MigrateContextStateRevisionAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "WorkspaceFeatureContexts"))
            return;

        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('WorkspaceFeatureContexts') WHERE name = 'StateRevision'";
        if (Convert.ToInt32(await check.ExecuteScalarAsync()) == 0)
            await ExecuteNonQueryAsync(conn, "ALTER TABLE WorkspaceFeatureContexts ADD COLUMN StateRevision INTEGER NOT NULL DEFAULT 0");

        logger?.LogDebug("WorkspaceFeatureContexts.StateRevision is present.");
    }

    /// <summary>
    /// Strict step 40: gives every grant one of the three choices of Settings, so no client has a set the page cannot show.
    /// Read alone is "Look only", commit and push everywhere is "Work everywhere on its own", and every other set is "Work in
    /// Features". The numbers are the values of <c>McpCapabilities</c> of this step's day, never read from the code: a later
    /// change of a choice must not change what this step does, and needs a step of its own. Idempotent.
    /// </summary>
    public static async Task MigrateMcpPermissionChoicesAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "McpGrants"))
            return;

        // The column comes with step 37; a database can run the steps out of order in tests only.
        await AddNullableIntegerColumnIfMissingAsync(conn, "McpGrants", "MaxCapabilities");
        // Read 1, local 2, commit 4, push 8, ask to merge or remove 16, commit in Features 32. Every right side reads the old row.
        await ExecuteNonQueryAsync(conn, """
            UPDATE McpGrants SET
                Capabilities = CASE
                    WHEN Capabilities = 1 AND (COALESCE(MaxCapabilities, 0) & 12) = 0 THEN 1
                    WHEN (Capabilities & 12) = 12 THEN 31
                    ELSE 51 END,
                MaxCapabilities = CASE
                    WHEN Capabilities = 1 AND (COALESCE(MaxCapabilities, 0) & 12) = 0 THEN NULL
                    WHEN (Capabilities & 12) = 12 THEN NULL
                    ELSE 12 END
            """);
        // An open work authorization for a commit alone allows nothing any more: it would stand in the way of the request for a
        // push. It ends as when a person changes the choice in Settings (State 0 pending, 1 approved, 4 revoked).
        if (await TableExistsAsync(conn, "WorkAuthorizations"))
        {
            await ExecuteNonQueryAsync(conn, """
                UPDATE WorkAuthorizations SET State = 4, DecidedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
                WHERE State IN (0, 1) AND (Capabilities & 8) = 0 AND ExpiresAt > strftime('%Y-%m-%d %H:%M:%f', 'now')
                """);
        }

        logger?.LogDebug("Every MCP grant has one of the three choices.");
    }

    /// <summary>
    /// Strict step 28: adds the nullable <c>Connectors.CatalogCompleteAtUtc</c>, the time a connector last answered with
    /// its whole repository list. Existing connectors start with null (unknown until their next complete refresh).
    /// Idempotent.
    /// </summary>
    public static async Task MigrateCatalogFreshnessAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "Connectors"))
            return;

        await AddNullableTextColumnIfMissingAsync(conn, "Connectors", "CatalogCompleteAtUtc");
        logger?.LogDebug("Connectors.CatalogCompleteAtUtc is present.");
    }

    /// <summary>
    /// Strict step 29: the operation journal of AI (MCP) operations (<c>OperationReceipts</c>), the person's holds on
    /// AI work (<c>OperationHolds</c>) and one-time approvals (<c>OperationApprovals</c>). New tables only. Idempotent.
    /// </summary>
    public static async Task MigrateOperationJournalAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "OperationReceipts" (
                "OperationReceiptId" INTEGER NOT NULL CONSTRAINT "PK_OperationReceipts" PRIMARY KEY AUTOINCREMENT,
                "OperationId" TEXT NOT NULL,
                "Intent" TEXT NOT NULL,
                "WorkspaceId" INTEGER NOT NULL,
                "ContextId" INTEGER NULL,
                "Origin" INTEGER NOT NULL,
                "McpGrantId" INTEGER NULL,
                "ActorLabel" TEXT NOT NULL,
                "IdempotencyKey" TEXT NULL,
                "ArgumentsFingerprint" TEXT NULL,
                "ExecutionState" INTEGER NOT NULL,
                "Outcome" INTEGER NULL,
                "Unclassified" INTEGER NOT NULL,
                "Summary" TEXT NULL,
                "TargetsJson" TEXT NULL,
                "CancelOrigin" INTEGER NULL,
                "CancelActorLabel" TEXT NULL,
                "CancelReason" TEXT NULL,
                "CancelRequestedAt" TEXT NULL,
                "AcceptedAt" TEXT NOT NULL,
                "SettledAt" TEXT NULL
            )
            """);
        // A database that ran an earlier build of this step has the table without the idempotency columns.
        foreach (var column in new[] { "IdempotencyKey", "ArgumentsFingerprint" })
        {
            await using var check = conn.CreateCommand();
            check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('OperationReceipts') WHERE name = '{column}'";
            if (Convert.ToInt32(await check.ExecuteScalarAsync()) == 0)
                await ExecuteNonQueryAsync(conn, $"ALTER TABLE OperationReceipts ADD COLUMN {column} TEXT NULL");
        }

        await ExecuteNonQueryAsync(conn, """CREATE UNIQUE INDEX IF NOT EXISTS "IX_OperationReceipts_OperationId" ON "OperationReceipts" ("OperationId")""");
        await ExecuteNonQueryAsync(conn, """CREATE UNIQUE INDEX IF NOT EXISTS "IX_OperationReceipts_Idempotency" ON "OperationReceipts" ("McpGrantId", "Intent", "IdempotencyKey") WHERE "IdempotencyKey" IS NOT NULL""");
        await ExecuteNonQueryAsync(conn, """CREATE INDEX IF NOT EXISTS "IX_OperationReceipts_WorkspaceId_ContextId" ON "OperationReceipts" ("WorkspaceId", "ContextId")""");
        await ExecuteNonQueryAsync(conn, """CREATE INDEX IF NOT EXISTS "IX_OperationReceipts_McpGrantId" ON "OperationReceipts" ("McpGrantId")""");
        await ExecuteNonQueryAsync(conn, """CREATE INDEX IF NOT EXISTS "IX_OperationReceipts_ExecutionState" ON "OperationReceipts" ("ExecutionState")""");

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "OperationHolds" (
                "OperationHoldRecordId" INTEGER NOT NULL CONSTRAINT "PK_OperationHolds" PRIMARY KEY AUTOINCREMENT,
                "WorkspaceId" INTEGER NOT NULL,
                "ContextId" INTEGER NULL,
                "Reason" INTEGER NOT NULL,
                "OperationId" TEXT NULL,
                "PlacedBy" TEXT NOT NULL,
                "PlacedAt" TEXT NOT NULL,
                "ReleasedAt" TEXT NULL
            )
            """);
        await ExecuteNonQueryAsync(conn, """CREATE INDEX IF NOT EXISTS "IX_OperationHolds_WorkspaceId" ON "OperationHolds" ("WorkspaceId")""");

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "OperationApprovals" (
                "ApprovalId" TEXT NOT NULL CONSTRAINT "PK_OperationApprovals" PRIMARY KEY,
                "McpGrantId" INTEGER NOT NULL,
                "Intent" TEXT NOT NULL,
                "WorkspaceId" INTEGER NOT NULL,
                "ContextId" INTEGER NULL,
                "ArgumentsFingerprint" TEXT NOT NULL,
                "EvidenceFingerprint" TEXT NOT NULL,
                "Summary" TEXT NOT NULL,
                "State" INTEGER NOT NULL,
                "RequestedAt" TEXT NOT NULL,
                "ExpiresAt" TEXT NOT NULL,
                "DecidedAt" TEXT NULL,
                "ConsumedAt" TEXT NULL
            )
            """);
        await ExecuteNonQueryAsync(conn, """CREATE INDEX IF NOT EXISTS "IX_OperationApprovals_State" ON "OperationApprovals" ("State")""");

        logger?.LogDebug("OperationReceipts, OperationHolds and OperationApprovals are present.");
    }

    /// <summary>
    /// Strict step 30: the merge workflow's authorizations (<c>MergeAuthorizations</c>). A table made under its first
    /// name (<c>IntegrationAuthorizations</c>) is renamed, and one made before the <c>ReturnToDefault</c> column existed
    /// gets it.
    /// Idempotent. No try/catch: a failure reaches <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateMergeAuthorizationsAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (await TableExistsAsync(conn, "IntegrationAuthorizations") && !await TableExistsAsync(conn, "MergeAuthorizations"))
        {
            await ExecuteNonQueryAsync(conn, """ALTER TABLE "IntegrationAuthorizations" RENAME TO "MergeAuthorizations" """);
            await ExecuteNonQueryAsync(conn, """DROP INDEX IF EXISTS "IX_IntegrationAuthorizations_State" """);
        }

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "MergeAuthorizations" (
                "AuthorizationId" TEXT NOT NULL CONSTRAINT "PK_MergeAuthorizations" PRIMARY KEY,
                "McpGrantId" INTEGER NOT NULL,
                "WorkspaceId" INTEGER NOT NULL,
                "ContextId" INTEGER NOT NULL,
                "RepositoryIds" TEXT NOT NULL,
                "Method" INTEGER NOT NULL,
                "MaxWaves" INTEGER NOT NULL,
                "ReturnToDefault" INTEGER NOT NULL DEFAULT 1,
                "PlanFingerprint" TEXT NOT NULL,
                "Summary" TEXT NOT NULL,
                "State" INTEGER NOT NULL,
                "RequestedAt" TEXT NOT NULL,
                "ExpiresAt" TEXT NOT NULL,
                "DecidedAt" TEXT NULL,
                "ClosedAt" TEXT NULL
            )
            """);
        await ExecuteNonQueryAsync(conn, """CREATE INDEX IF NOT EXISTS "IX_MergeAuthorizations_State" ON "MergeAuthorizations" ("State")""");

        // Added after the table first shipped: a table made before has no ReturnToDefault column.
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('MergeAuthorizations') WHERE name = 'ReturnToDefault'";
            if (Convert.ToInt32(await check.ExecuteScalarAsync()) == 0)
                await ExecuteNonQueryAsync(conn, """ALTER TABLE "MergeAuthorizations" ADD COLUMN "ReturnToDefault" INTEGER NOT NULL DEFAULT 1""");
        }

        logger?.LogDebug("MergeAuthorizations is present.");
    }

    /// <summary>
    /// Strict step 33: <c>MergeAuthorizations.Wrap</c>, the whole wrap of a context under one authorization. Older rows
    /// were plain merge runs (0). Idempotent. No try/catch: a failure reaches <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateMergeAuthorizationWrapAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('MergeAuthorizations') WHERE name = 'Wrap'";
        if (Convert.ToInt32(await check.ExecuteScalarAsync()) == 0)
            await ExecuteNonQueryAsync(conn, """ALTER TABLE "MergeAuthorizations" ADD COLUMN "Wrap" INTEGER NOT NULL DEFAULT 0""");
        logger?.LogDebug("MergeAuthorizations.Wrap is present.");
    }

    /// <summary>
    /// Strict step 35: <c>MergeAuthorizations.PlanLines</c> (what the person approved, so a refused run says what changed)
    /// and <c>Methods</c> (the merge method per repository). Null on older rows. Idempotent. No try/catch: a failure
    /// reaches <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateMergeAuthorizationPlanAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        foreach (var column in new[] { "PlanLines", "Methods" })
        {
            await using var check = conn.CreateCommand();
            check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('MergeAuthorizations') WHERE name = '{column}'";
            if (Convert.ToInt32(await check.ExecuteScalarAsync()) == 0)
                await ExecuteNonQueryAsync(conn, $"""ALTER TABLE "MergeAuthorizations" ADD COLUMN "{column}" TEXT NULL""");
        }

        logger?.LogDebug("MergeAuthorizations.PlanLines and Methods are present.");
    }

    /// <summary>
    /// Strict step 37: the work authorizations (<c>WorkAuthorizations</c>), what a grant may be given for one Feature
    /// (<c>McpGrants.MaxCapabilities</c>, null for every existing grant: nothing more) and which authorization admitted an
    /// operation (<c>OperationReceipts.AuthorizationId</c>). Idempotent. No try/catch: a failure reaches
    /// <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateWorkAuthorizationsAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "WorkAuthorizations" (
                "AuthorizationId" TEXT NOT NULL CONSTRAINT "PK_WorkAuthorizations" PRIMARY KEY,
                "McpGrantId" INTEGER NOT NULL,
                "WorkspaceId" INTEGER NOT NULL,
                "ContextId" INTEGER NOT NULL,
                "Capabilities" INTEGER NOT NULL,
                "Note" TEXT NULL,
                "RequestedHours" INTEGER NULL,
                "State" INTEGER NOT NULL,
                "RequestedAt" TEXT NOT NULL,
                "DecidedAt" TEXT NULL,
                "ExpiresAt" TEXT NOT NULL,
                "LastUsedAt" TEXT NULL
            )
            """);
        // A table made by an earlier development build has no RequestedHours column.
        await AddNullableIntegerColumnIfMissingAsync(conn, "WorkAuthorizations", "RequestedHours");
        await ExecuteNonQueryAsync(conn, """CREATE INDEX IF NOT EXISTS "IX_WorkAuthorizations_State" ON "WorkAuthorizations" ("State")""");
        await ExecuteNonQueryAsync(conn, """CREATE UNIQUE INDEX IF NOT EXISTS "IX_WorkAuthorizations_Open" ON "WorkAuthorizations" ("McpGrantId", "ContextId") WHERE "State" IN (0, 1)""");
        await AddNullableIntegerColumnIfMissingAsync(conn, "McpGrants", "MaxCapabilities");
        await AddNullableTextColumnIfMissingAsync(conn, "OperationReceipts", "AuthorizationId");
        logger?.LogDebug("WorkAuthorizations, McpGrants.MaxCapabilities and OperationReceipts.AuthorizationId are present.");
    }

    /// <summary>
    /// Strict step 44: adds the nullable <c>OperationApprovals.ConsumedByOperationId</c>, the operation that used an approval.
    /// Existing rows keep null: who used them was not recorded. Idempotent. No try/catch: a failure reaches
    /// <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateApprovalConsumedByOperationAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "OperationApprovals"))
            return;

        await AddNullableTextColumnIfMissingAsync(conn, "OperationApprovals", "ConsumedByOperationId");
        logger?.LogDebug("OperationApprovals.ConsumedByOperationId is present.");
    }
}