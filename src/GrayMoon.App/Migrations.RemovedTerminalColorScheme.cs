using System.Data;
using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App;

public static partial class Migrations
{
    /// <summary>
    /// Strict step 25: deletes the <c>Terminal.ColorScheme</c> setting. The green log colour was removed and yellow is
    /// the only one, so nothing reads the row any more. Idempotent. No try/catch: a failure reaches
    /// <see cref="RunStrictStepAsync"/>, which rolls back.
    /// </summary>
    public static async Task MigrateRemovedTerminalColorSchemeAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        if (!await TableExistsAsync(conn, "Settings"))
            return;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """DELETE FROM "Settings" WHERE "Key" = $key""";
        var key = cmd.CreateParameter();
        key.ParameterName = "$key";
        key.Value = AppSettingRepository.RemovedTerminalColorSchemeKey;
        cmd.Parameters.Add(key);
        var removed = await cmd.ExecuteNonQueryAsync();
        logger?.LogDebug("Removed {Count} Terminal.ColorScheme setting row(s).", removed);
    }
}
