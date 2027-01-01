using System.Net;
using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Agents;

/// <summary>The MCP gate's parts on their own: token, limiter, loopback rule, strict schemas, migrations.</summary>
public sealed class McpAccessUnitTests
{
    [Fact]
    public void A_token_carries_256_random_bits_and_parses_only_from_a_bearer_header()
    {
        var token = McpToken.Create();
        var other = McpToken.Create();

        Assert.StartsWith(McpToken.Prefix, token);
        Assert.Equal(32, Convert.FromBase64String(Pad(token[McpToken.Prefix.Length..])).Length);
        Assert.NotEqual(token, other);
        Assert.Equal(token, McpToken.FromAuthorizationHeader("Bearer " + token));
        Assert.Null(McpToken.FromAuthorizationHeader("Basic " + token));
        Assert.Null(McpToken.FromAuthorizationHeader("Bearer "));
        Assert.Null(McpToken.FromAuthorizationHeader("Bearer " + new string('a', 500)));
        Assert.True(McpToken.HashesEqual(McpToken.Hash(token), McpToken.Hash(token)));
        Assert.False(McpToken.HashesEqual(McpToken.Hash(token), McpToken.Hash(other)));

        static string Pad(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return s + new string('=', (4 - s.Length % 4) % 4);
        }
    }

    [Fact]
    public void The_limiter_blocks_after_the_maximum_and_forgets_after_the_window()
    {
        var clock = new ManualClock();
        var limiter = new McpFailedAttemptLimiter(clock);
        for (var i = 0; i < McpFailedAttemptLimiter.MaxFailures - 1; i++)
            limiter.RecordFailure("127.0.0.1");
        Assert.Null(limiter.RetryAfter("127.0.0.1"));

        limiter.RecordFailure("127.0.0.1");
        clock.Advance(TimeSpan.FromSeconds(20));

        Assert.Equal(TimeSpan.FromSeconds(40), limiter.RetryAfter("127.0.0.1"));
        Assert.Null(limiter.RetryAfter("::1"));
        clock.Advance(TimeSpan.FromSeconds(40));
        Assert.Null(limiter.RetryAfter("127.0.0.1"));
    }

    [Theory]
    [InlineData("192.168.1.20")]
    [InlineData("10.0.0.5")]
    [InlineData(null)]
    public async Task A_peer_that_is_not_loopback_is_refused_before_the_token_is_looked_at(string? address)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite(connection));
        var provider = services.BuildServiceProvider();
        var clock = new ManualClock();
        var access = new McpAccessState(provider.GetRequiredService<IServiceScopeFactory>());
        access.SetForTest(true);
        var limiter = new McpFailedAttemptLimiter(clock);
        var reachedNext = false;
        var middleware = new McpAccessMiddleware(
            _ => { reachedNext = true; return Task.CompletedTask; },
            access,
            new McpGrantStore(provider.GetRequiredService<IDbContextFactory<AppDbContext>>(), clock),
            limiter,
            NullLogger<McpAccessMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Method = "POST";
        context.Connection.RemoteIpAddress = address is null ? null : IPAddress.Parse(address);

        // No database schema exists: reaching the grant store would throw.
        await middleware.InvokeAsync(context);

        Assert.False(reachedNext);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public void A_strict_schema_rejects_unknown_wrongly_typed_out_of_range_and_missing_arguments()
    {
        var schema = McpSchema.Object(
            McpProperty.Integer("workspaceId", "Workspace id.", required: true),
            McpProperty.Enum("kind", "Kind.", ["a", "b"]),
            McpProperty.IntegerArray("repositoryIds", "Ids.", maxItems: 2),
            McpProperty.String("text", "Text.", maxLength: 3));

        Assert.Null(schema.Validate(Args(new { workspaceId = 1, kind = "a", repositoryIds = new[] { 1, 2 }, text = "abc" })));
        Assert.Null(schema.Validate(Args(new { workspaceId = 1, repositoryIds = Array.Empty<int>() })));
        Assert.Contains("Missing", schema.Validate(Args(new { kind = "a" })));
        Assert.Contains("Unknown argument 'extra'", schema.Validate(Args(new { workspaceId = 1, extra = 1 })));
        Assert.Contains("integer", schema.Validate(Args(new { workspaceId = "1" })));
        Assert.Contains("between", schema.Validate(Args(new { workspaceId = 0 })));
        Assert.Contains("one of", schema.Validate(Args(new { workspaceId = 1, kind = "c" })));
        Assert.Contains("at most 2", schema.Validate(Args(new { workspaceId = 1, repositoryIds = new[] { 1, 2, 3 } })));
        Assert.Contains("positive", schema.Validate(Args(new { workspaceId = 1, repositoryIds = new[] { -1 } })));
        Assert.Contains("at most 3", schema.Validate(Args(new { workspaceId = 1, text = "abcd" })));

        var json = schema.Json;
        Assert.False(json.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("workspaceId", Assert.Single(json.GetProperty("required").EnumerateArray()).GetString());
    }

    [Fact]
    public void An_empty_id_list_is_kept_apart_from_a_missing_one()
    {
        var arguments = new McpArguments(Args(new { repositoryIds = Array.Empty<int>() }));

        Assert.NotNull(arguments.IntListOrNull("repositoryIds"));
        Assert.Empty(arguments.IntListOrNull("repositoryIds")!);
        Assert.Null(arguments.IntListOrNull("other"));
    }

    [Fact]
    public async Task A_version_25_database_gets_the_grant_table_and_both_switch_columns_and_keeps_its_rows()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        db.Workspaces.Add(new Models.Workspace { Name = "kept", RootPath = @"C:\example\kept" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await ExecuteAsync(connection, "DROP TABLE McpGrants;");
        await ExecuteAsync(connection, "ALTER TABLE Workspaces DROP COLUMN McpEnabled;");
        await ExecuteAsync(connection, "ALTER TABLE WorkspaceFeatureContexts DROP COLUMN StateRevision;");
        await ExecuteAsync(connection, "ALTER TABLE Connectors DROP COLUMN CatalogCompleteAtUtc;");
        await ExecuteAsync(connection, "PRAGMA user_version = 25;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, new ManualClock(), _ => Task.FromResult(true));

        Assert.Equal(Migrations.StrictSteps.Max(s => s.Version), (int)await ScalarAsync(connection, "PRAGMA user_version;"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'McpGrants'"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT McpEnabled FROM Workspaces WHERE Name = 'kept'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('WorkspaceFeatureContexts') WHERE name = 'StateRevision'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('Connectors') WHERE name = 'CatalogCompleteAtUtc'"));
        await Migrations.MigrateMcpAccessAsync(db);
        await Migrations.MigrateCatalogFreshnessAsync(db);
        await Migrations.MigrateContextStateRevisionAsync(db);
    }

    [Fact]
    public async Task A_version_35_database_loses_the_agent_skills_column_and_setting_and_keeps_everything_else()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        db.Workspaces.Add(new Models.Workspace { Name = "kept", RootPath = @"C:\example\kept", McpEnabled = true });
        db.Settings.Add(new Models.Setting { Key = Migrations.RemovedAgentIntegrationReplacedTargetsKey, Value = "[\"claude\"]" });
        db.Settings.Add(new Models.Setting { Key = Repositories.AppSettingRepository.TerminalShowByDefaultKey, Value = "true" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        // What a development build's step 31 left behind.
        await ExecuteAsync(connection, "ALTER TABLE Workspaces ADD COLUMN AgentSkillsEnabled INTEGER NOT NULL DEFAULT 1;");
        await ExecuteAsync(connection, "PRAGMA user_version = 35;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, new ManualClock(), _ => Task.FromResult(true));

        Assert.Equal(Migrations.StrictSteps.Max(s => s.Version), await ScalarAsync(connection, "PRAGMA user_version;"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'AgentSkillsEnabled'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT McpEnabled FROM Workspaces WHERE Name = 'kept'"));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM Settings WHERE Key = '{Migrations.RemovedAgentIntegrationReplacedTargetsKey}'"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM Settings WHERE Key = '{Repositories.AppSettingRepository.TerminalShowByDefaultKey}'"));

        // Idempotent, and a database that never had them is left as it is.
        await Migrations.MigrateRemovedAgentSkillsSwitchAsync(db);
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM Workspaces"));
    }

    [Fact]
    public async Task A_version_31_database_renames_its_integration_authorizations_and_keeps_each_row_with_Return_to_Default_on()
    {
        // The table shipped as IntegrationAuthorizations, without ReturnToDefault, in databases already past step 30.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        await ExecuteAsync(connection, "DROP TABLE MergeAuthorizations;");
        await ExecuteAsync(connection, """
            CREATE TABLE "IntegrationAuthorizations" (
                "AuthorizationId" TEXT NOT NULL CONSTRAINT "PK_IntegrationAuthorizations" PRIMARY KEY,
                "McpGrantId" INTEGER NOT NULL, "WorkspaceId" INTEGER NOT NULL, "ContextId" INTEGER NOT NULL,
                "RepositoryIds" TEXT NOT NULL, "Method" INTEGER NOT NULL, "MaxWaves" INTEGER NOT NULL,
                "PlanFingerprint" TEXT NOT NULL, "Summary" TEXT NOT NULL, "State" INTEGER NOT NULL,
                "RequestedAt" TEXT NOT NULL, "ExpiresAt" TEXT NOT NULL, "DecidedAt" TEXT NULL, "ClosedAt" TEXT NULL);
            CREATE INDEX "IX_IntegrationAuthorizations_State" ON "IntegrationAuthorizations" ("State");
            INSERT INTO "IntegrationAuthorizations" VALUES ('a1', 1, 2, 3, '4', 0, 10, 'plan', 'Integrate', 1, '2026-12-15 10:00:00', '2026-12-15 14:00:00', NULL, NULL);
            PRAGMA user_version = 31;
            """);

        await Migrations.RunAllAsync(db, NullLogger.Instance, new ManualClock(), _ => Task.FromResult(true));

        Assert.Equal((long)Migrations.StrictSteps.Max(s => s.Version), await ScalarAsync(connection, "PRAGMA user_version;"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%IntegrationAuthorizations%'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'IX_MergeAuthorizations_State'"));
        var row = await db.MergeAuthorizations.SingleAsync();
        Assert.Equal("a1", row.AuthorizationId);
        Assert.True(row.ReturnToDefault);
        Assert.False(row.Wrap);
    }

    // Step 33: a database already at step 32 has no Wrap column; its authorizations stay plain merge runs.
    [Fact]
    public async Task A_version_32_database_gets_the_wrap_column_and_keeps_its_authorizations_as_merge_runs()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        await ExecuteAsync(connection, "DROP TABLE MergeAuthorizations;");
        await ExecuteAsync(connection, """
            CREATE TABLE "MergeAuthorizations" (
                "AuthorizationId" TEXT NOT NULL CONSTRAINT "PK_MergeAuthorizations" PRIMARY KEY,
                "McpGrantId" INTEGER NOT NULL, "WorkspaceId" INTEGER NOT NULL, "ContextId" INTEGER NOT NULL,
                "RepositoryIds" TEXT NOT NULL, "Method" INTEGER NOT NULL, "MaxWaves" INTEGER NOT NULL,
                "ReturnToDefault" INTEGER NOT NULL DEFAULT 1,
                "PlanFingerprint" TEXT NOT NULL, "Summary" TEXT NOT NULL, "State" INTEGER NOT NULL,
                "RequestedAt" TEXT NOT NULL, "ExpiresAt" TEXT NOT NULL, "DecidedAt" TEXT NULL, "ClosedAt" TEXT NULL);
            CREATE INDEX "IX_MergeAuthorizations_State" ON "MergeAuthorizations" ("State");
            INSERT INTO "MergeAuthorizations" VALUES ('a1', 1, 2, 3, '4', 0, 10, 1, 'plan', 'Merge', 1, '2026-12-15 10:00:00', '2026-12-15 14:00:00', NULL, NULL);
            PRAGMA user_version = 32;
            """);

        await Migrations.RunAllAsync(db, NullLogger.Instance, new ManualClock(), _ => Task.FromResult(true));

        Assert.Equal((long)Migrations.StrictSteps.Max(s => s.Version), await ScalarAsync(connection, "PRAGMA user_version;"));
        var row = await db.MergeAuthorizations.SingleAsync();
        Assert.Equal("a1", row.AuthorizationId);
        Assert.False(row.Wrap);
        Assert.True(row.ReturnToDefault);
    }

    // Step 37: a database of the release before work authorizations. A grant that only reads gets nothing more, also not from
    // step 40, which moves the other earlier permissions (McpPermissionChoicesMigrationTests); the receipts stay.
    [Fact]
    public async Task A_version_36_database_gets_the_work_authorizations_and_keeps_its_grants_and_receipts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        // A fresh database has everything: the step changes nothing.
        await Migrations.MigrateWorkAuthorizationsAsync(db);
        var fresh = await SchemaAsync(connection);
        db.McpGrants.Add(new Models.Mcp.McpGrant { ClientId = "claude", Name = "kept", TokenHash = "hash", Capabilities = 1, CreatedAt = DateTime.UtcNow });
        db.OperationReceipts.Add(new Models.Operations.OperationReceipt { OperationId = "op1", Intent = "changes.commit", WorkspaceId = 1, ActorLabel = "claude", AcceptedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await ExecuteAsync(connection, "DROP TABLE WorkAuthorizations;");
        await ExecuteAsync(connection, "ALTER TABLE McpGrants DROP COLUMN MaxCapabilities;");
        await ExecuteAsync(connection, "ALTER TABLE OperationReceipts DROP COLUMN AuthorizationId;");
        await ExecuteAsync(connection, "PRAGMA user_version = 36;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, new ManualClock(), _ => Task.FromResult(true));

        Assert.Equal((long)Migrations.StrictSteps.Max(s => s.Version), await ScalarAsync(connection, "PRAGMA user_version;"));
        var grant = await db.McpGrants.AsNoTracking().SingleAsync();
        Assert.Equal(("kept", 1, (int?)null), (grant.Name, grant.Capabilities, grant.MaxCapabilities));
        Assert.Null((await db.OperationReceipts.AsNoTracking().SingleAsync()).AuthorizationId);
        Assert.Empty(await db.WorkAuthorizations.ToListAsync());

        // The migrated table has the columns and indexes of a fresh one, and running the step again changes nothing.
        var migrated = await SchemaAsync(connection);
        Assert.Equal(fresh, migrated);
        await Migrations.MigrateWorkAuthorizationsAsync(db);
        Assert.Equal(migrated, await SchemaAsync(connection));

        static async Task<List<string>> SchemaAsync(SqliteConnection connection)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT 'column ' || t.name || '.' || c.name || ' ' || c.type || ' ' || c."notnull" || ' ' || c.pk
                FROM (SELECT 'WorkAuthorizations' AS name UNION SELECT 'McpGrants' UNION SELECT 'OperationReceipts') t, pragma_table_info(t.name) c
                UNION SELECT 'index ' || i.name || ' ' || i."unique" || ' ' || i.partial FROM pragma_index_list('WorkAuthorizations') i
                ORDER BY 1
                """;
            var lines = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                lines.Add(reader.GetString(0));
            return lines;
        }
    }

    /// <summary>A development build made the table before it had the column; CREATE TABLE IF NOT EXISTS leaves such a table as it is.</summary>
    [Fact]
    public async Task A_version_36_database_with_an_older_work_authorizations_table_gets_the_requested_hours_and_keeps_its_rows()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        db.WorkAuthorizations.Add(new Models.Operations.WorkAuthorizationRecord
        {
            AuthorizationId = "wa_1", McpGrantId = 1, WorkspaceId = 1, ContextId = 2, Capabilities = 1, RequestedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await ExecuteAsync(connection, "ALTER TABLE WorkAuthorizations DROP COLUMN RequestedHours;");
        await ExecuteAsync(connection, "PRAGMA user_version = 36;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, new ManualClock(), _ => Task.FromResult(true));

        Assert.Equal(1, await ScalarAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('WorkAuthorizations') WHERE name = 'RequestedHours' AND type = 'INTEGER' AND \"notnull\" = 0;"));
        var row = await db.WorkAuthorizations.AsNoTracking().SingleAsync();
        Assert.Equal(("wa_1", (int?)null), (row.AuthorizationId, row.RequestedHours));
    }

    // Step 44: who used an approval was not recorded before, so an old row stays used without an operation.
    [Fact]
    public async Task A_version_43_database_gets_the_operation_of_an_approval_and_keeps_its_approvals()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        db.OperationApprovals.Add(new Models.Operations.OperationApprovalRecord
        {
            ApprovalId = "a1", McpGrantId = 1, Intent = "pull-request.merge", WorkspaceId = 2, ContextId = 3, ArgumentsFingerprint = "args", EvidenceFingerprint = "evidence",
            Summary = "Merge", State = (int)GrayMoon.Application.Operations.ApprovalState.Consumed, RequestedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow, ConsumedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        const string column = "SELECT COUNT(*) FROM pragma_table_info('OperationApprovals') WHERE name = 'ConsumedByOperationId' AND type = 'TEXT' AND \"notnull\" = 0;";
        // The migrated column is the one of a fresh database.
        Assert.Equal(1L, await ScalarAsync(connection, column));
        await ExecuteAsync(connection, "ALTER TABLE OperationApprovals DROP COLUMN ConsumedByOperationId;");
        await ExecuteAsync(connection, "PRAGMA user_version = 43;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, new ManualClock(), _ => Task.FromResult(true));

        Assert.Equal((long)Migrations.StrictSteps.Max(s => s.Version), await ScalarAsync(connection, "PRAGMA user_version;"));
        Assert.Equal(1L, await ScalarAsync(connection, column));
        var row = await db.OperationApprovals.AsNoTracking().SingleAsync();
        Assert.Equal(("a1", (int)GrayMoon.Application.Operations.ApprovalState.Consumed, (string?)null), (row.ApprovalId, row.State, row.ConsumedByOperationId));
        await Migrations.MigrateApprovalConsumedByOperationAsync(db);
    }

    [Fact]
    public void The_principal_of_a_request_carries_the_ceiling_and_a_ceiling_adds_commit_and_push_only()
    {
        var caller = new McpCaller(4, "claude", McpCapabilities.Default, McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive);
        Assert.Equal(caller, McpAccessMiddleware.FromPrincipal(McpAccessMiddleware.ToPrincipal(caller)));
        Assert.Equal(McpCapabilities.Commit | McpCapabilities.RemotePush, caller.Extras);
        Assert.True(caller.IsOptedIn);

        var plain = new McpCaller(4, "claude", McpCapabilities.Default);
        Assert.Equal(plain, McpAccessMiddleware.FromPrincipal(McpAccessMiddleware.ToPrincipal(plain)));
        Assert.Equal((McpCapabilities.Default, false), (plain.Ceiling, plain.IsOptedIn));
        // A ceiling the base already has adds nothing.
        Assert.False((plain with { Capabilities = McpCapabilities.Default | McpCapabilities.Commit, MaxCapabilities = McpCapabilities.Commit }).IsOptedIn);
    }

    private static Dictionary<string, JsonElement> Args(object value) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(value))!;

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}
