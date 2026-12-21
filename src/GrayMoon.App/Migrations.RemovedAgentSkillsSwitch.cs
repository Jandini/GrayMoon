using System.Data;
using GrayMoon.App.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App;

public static partial class Migrations
{
    /// <summary>The App setting that recorded which user-level skill folders replaced the Workspace copies; nothing reads it now.</summary>
    internal const string RemovedAgentIntegrationReplacedTargetsKey = "AgentIntegration.ReplacedTargets";

    /// <summary>
    /// Strict step 36: removes the retired Workspace skills switch. Drops <c>Workspaces.AgentSkillsEnabled</c> (added by
    /// a development build as step 31, which no longer exists) and deletes the
    /// <c>AgentIntegration.ReplacedTargets</c> setting. GrayMoon no longer writes or retires skill copies in a Workspace
    /// repository; GrayMoon Desktop installs the skills per user. Idempotent: a database that never had them is left
    /// as it is. No try/catch: a failure reaches <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateRemovedAgentSkillsSwitchAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (await TableExistsAsync(conn, "Workspaces"))
        {
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'AgentSkillsEnabled'";
            if (Convert.ToInt32(await check.ExecuteScalarAsync()) > 0)
                await ExecuteNonQueryAsync(conn, "ALTER TABLE Workspaces DROP COLUMN AgentSkillsEnabled");
        }

        if (await TableExistsAsync(conn, "Settings"))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """DELETE FROM "Settings" WHERE "Key" = $key""";
            var key = cmd.CreateParameter();
            key.ParameterName = "$key";
            key.Value = RemovedAgentIntegrationReplacedTargetsKey;
            cmd.Parameters.Add(key);
            await cmd.ExecuteNonQueryAsync();
        }

        logger?.LogDebug("The Workspace agent skills switch is removed.");
    }
}
