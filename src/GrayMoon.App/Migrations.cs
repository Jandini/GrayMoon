using System.Data;
using System.Data.Common;
using GrayMoon.App.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App;

/// <summary>
/// Schema patches for databases created by an earlier build. EnsureCreated() only builds brand-new databases
/// from the current model; every change made after GrayMoon's first shipped release (0.1.0) needs a patch here
/// so existing installed databases come up to date too - see AGENTS.md "Database schema changes" for the pattern.
///
/// Patches run in two modes, tracked with SQLite's <c>PRAGMA user_version</c>:
/// - Step 1 ("legacy baseline", <see cref="LegacyBaselineVersion"/>) bundles every patch written before this
///   versioning scheme existed. It runs in tolerant mode: an unexpected error in one patch is logged and
///   startup continues, because real installed databases have months of history this must not refuse to open.
/// - Step 2 and later (<see cref="StrictSteps"/>) are new, versioned patches. Each one runs in its own
///   transaction; a failure rolls back and throws <see cref="DatabaseMigrationException"/>, which stops startup.
/// A backup of the database file is written with <c>VACUUM INTO</c> before any pending step runs (step 1 or
/// later), so a failed strict step never leaves a user without a way back.
/// </summary>
public static partial class Migrations
{
    internal const int LegacyBaselineVersion = 1;

    /// <summary>
    /// Ordered strict (post-versioning) migration steps. Each unit that adds one appends a new entry here with
    /// the next free version number; never edit another unit's entry.
    /// </summary>
    internal static readonly IReadOnlyList<(int Version, string Name, Func<AppDbContext, Task> Action)> StrictSteps = new (int Version, string Name, Func<AppDbContext, Task> Action)[]
    {
        (2, "B2 orphan cleanup and WorkspaceProjects foreign key", dbContext => MigrateFeatureContextOrphanCleanupAndWorkspaceProjectsForeignKeyAsync(dbContext)),
        (3, "E1 case-insensitive Feature name index", dbContext => MigrateFeatureNameIndexCollationAsync(dbContext)),
        (4, "Workspace profile columns", dbContext => MigrateWorkspaceProfileColumnsAsync(dbContext)),
        (5, "Workspace repository role", dbContext => MigrateWorkspaceRepositoryRoleAsync(dbContext)),
        (6, "Workspace manifest drift column", dbContext => MigrateWorkspaceManifestDriftColumnAsync(dbContext)),
        (7, "Workspace recent Open-in tools", dbContext => MigrateWorkspaceOpenInRecentToolsAsync(dbContext)),
        (8, "Feature context state GitVersionPending", dbContext => MigrateContextStateGitVersionPendingAsync(dbContext)),
        (9, "SQLite read indexes", dbContext => MigrateSqliteReadIndexesAsync(dbContext)),
        (10, "Workspace pinned AI provider column", dbContext => MigrateWorkspacePinnedAiProviderColumnAsync(dbContext)),
        (11, "WorkspaceProjects identity key", dbContext => MigrateWorkspaceProjectIdentityKeyAsync(dbContext)),
        (12, "Ambiguous package reference usage", dbContext => MigrateAmbiguousPackageReferencesAsync(dbContext)),
        (13, "Git Changes path indexes", dbContext => MigrateGitChangesPathIndexesAsync(dbContext)),
        (14, "Git Changes content digest", dbContext => MigrateGitChangesContentDigestAsync(dbContext)),
        (15, "Fork support columns", dbContext => MigrateForkSupportAsync(dbContext)),
        (16, "Repair special Workspace context backfill", dbContext => MigrateSpecialWorkspaceContextBackfillRepairAsync(dbContext)),
        (17, "Repository missing-from-provider column", dbContext => MigrateRepositoryMissingFromProviderColumnAsync(dbContext)),
        (18, "Connector removed-at column", dbContext => MigrateConnectorRemovedAtColumnAsync(dbContext)),
        (19, "Reference repository columns", dbContext => MigrateReferenceRepositoriesAsync(dbContext)),
        (20, "Agent environment variables", dbContext => MigrateAgentEnvironmentVariablesAsync(dbContext)),
        (21, "Effective versions and branch baselines", dbContext => MigrateEffectiveVersionsAsync(dbContext)),
        (22, "Version file token not-checked reason", dbContext => MigrateFileVersionNotCheckedReasonAsync(dbContext)),
        (23, "Feature repository removal outcome", dbContext => MigrateFeatureRepositoryRemovalOutcomeAsync(dbContext)),
        (24, "Effective version evidence key", dbContext => MigrateEffectiveVersionEvidenceKeyAsync(dbContext)),
        (25, "Remove the terminal colour setting", dbContext => MigrateRemovedTerminalColorSchemeAsync(dbContext)),
        (26, "MCP grants and Workspace switch", dbContext => MigrateMcpAccessAsync(dbContext)),
        (27, "Context state revision", dbContext => MigrateContextStateRevisionAsync(dbContext)),
        (28, "Repository catalog freshness", dbContext => MigrateCatalogFreshnessAsync(dbContext)),
        (29, "Operation journal, holds and approvals", dbContext => MigrateOperationJournalAsync(dbContext)),
        (30, "Merge authorizations", dbContext => MigrateMergeAuthorizationsAsync(dbContext)),
        // 31 added the Workspace agent skills switch in development builds only; step 36 removes it.
        // A database past step 30 made the table under its first name and without the ReturnToDefault column.
        (32, "Merge authorizations rename and Return to Default", dbContext => MigrateMergeAuthorizationsAsync(dbContext)),
        (33, "Merge authorizations wrap", dbContext => MigrateMergeAuthorizationWrapAsync(dbContext)),
        (34, "Shared and local read only projections", dbContext => MigrateLocalSettingsProjectionAsync(dbContext)),
        (35, "Merge authorization plan lines and methods", dbContext => MigrateMergeAuthorizationPlanAsync(dbContext)),
        (36, "Remove the Workspace agent skills switch", dbContext => MigrateRemovedAgentSkillsSwitchAsync(dbContext)),
        (37, "Work authorizations", dbContext => MigrateWorkAuthorizationsAsync(dbContext)),
        (38, "Branch history", dbContext => MigrateBranchHistoryAsync(dbContext)),
        (39, "Git Changes file stamps and content version", dbContext => MigrateGitChangesFileStampsAsync(dbContext)),
        (40, "AI client permissions to the three choices", dbContext => MigrateMcpPermissionChoicesAsync(dbContext)),
        (41, "Repositories a stopped Feature removal left behind", dbContext => MigrateFeatureRemovingRowsAsync(dbContext)),
        (42, "Repositories a stopped Feature creation did not try", dbContext => MigrateFeatureUntriedRowsAsync(dbContext)),
        (43, "Agent commit mark", dbContext => MigrateAgentCommitMarkAsync(dbContext)),
        (44, "Operation that used an approval", dbContext => MigrateApprovalConsumedByOperationAsync(dbContext)),
        (45, "Git Changes version of the last error", dbContext => MigrateGitChangesErrorVersionAsync(dbContext)),
        (46, "Git Changes line count reasons", dbContext => MigrateGitChangesLineStatsReasonAsync(dbContext)),
        (47, "Git Changes index ids", dbContext => MigrateGitChangesIndexIdAsync(dbContext)),
    };

    public static Task RunAllAsync(AppDbContext dbContext, ILogger? logger = null, TimeProvider? timeProvider = null) =>
        RunAllAsync(dbContext, logger, timeProvider, IsBackupIntegrityOkAsync);

    /// <summary>Test seam: <paramref name="isBackupIntegrityOk"/> stands in for the integrity check of the written backup.</summary>
    internal static async Task RunAllAsync(AppDbContext dbContext, ILogger? logger, TimeProvider? timeProvider, Func<string, Task<bool>> isBackupIntegrityOk)
    {
        logger ??= NullLogger.Instance;
        timeProvider ??= TimeProvider.System;

        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        var version = await GetUserVersionAsync(conn);
        var legacyPending = version < LegacyBaselineVersion;
        var strictPending = StrictSteps.Where(s => s.Version > version).OrderBy(s => s.Version).ToList();

        string? backupPath = null;
        if (legacyPending || strictPending.Count > 0)
            backupPath = await BackupDatabaseAsync(conn, logger, timeProvider, isBackupIntegrityOk);

        if (legacyPending)
        {
            await RunLegacyBaselineAsync(dbContext, logger);
            await SetUserVersionAsync(conn, LegacyBaselineVersion);
        }

        // Older strict steps load Workspaces, links and Feature repositories through EF, and the EF model already has
        // the reference columns. Add them first; strict step 19 repeats this idempotently and records the version.
        if (strictPending.Count > 0)
        {
            await MigrateReferenceRepositoriesAsync(dbContext, logger);
            // Strict step 16 inserts context state rows through EF; strict step 21 repeats this idempotently.
            await AddEffectiveVersionColumnsAsync(conn);
            // The same reason: strict step 24 repeats this idempotently.
            await AddEffectiveVersionEvidenceKeyColumnAsync(conn);
            // Older strict steps load Workspaces and Feature contexts through EF, whose model has these columns;
            // strict steps 26, 27 and 28 repeat them idempotently and record the version.
            await MigrateMcpAccessAsync(dbContext, logger);
            await MigrateContextStateRevisionAsync(dbContext, logger);
            await MigrateCatalogFreshnessAsync(dbContext, logger);
            // Strict step 16 loads links through EF, whose model has the shared and local read only columns; strict
            // step 34 repeats this idempotently. The reference columns above exist by now, so the backfill reads them.
            await MigrateLocalSettingsProjectionAsync(dbContext, logger);
            // Strict step 16 copies Git Changes rows through EF, whose model has these columns; strict step 39 repeats it idempotently.
            await MigrateGitChangesFileStampsAsync(dbContext, logger);
            // The same reason: strict step 45 repeats it idempotently.
            await MigrateGitChangesErrorVersionAsync(dbContext, logger);
            // Only the columns, for the same reason: strict step 46 also removes old counts, and that once.
            await AddGitChangesLineStatsReasonColumnsAsync(dbContext);
            // Strict step 16 copies Git Changes rows through EF; strict step 47 repeats this idempotently.
            await MigrateGitChangesIndexIdAsync(dbContext, logger);
            // Strict step 16 inserts context state rows through EF; strict step 43 repeats this idempotently.
            await MigrateAgentCommitMarkAsync(dbContext, logger);
        }

        foreach (var step in strictPending)
            await RunStrictStepAsync(dbContext, step.Version, step.Name, step.Action, backupPath, logger);
    }

    private static async Task RunLegacyBaselineAsync(AppDbContext dbContext, ILogger logger)
    {
        await SeedDefaultWorkspaceRootPathAsync(dbContext, logger);
        await MigrateWorkspaceRepositoriesHasSelfFileVersionTokenAsync(dbContext, logger);
        await MigrateWorkspaceProjectsIsGeneratedAsync(dbContext, logger);
        await MigrateDropGitHubApiUsageHourlyAsync(dbContext, logger);
        await MigrateWorkspacesExcludeAiWorkflowsAsync(dbContext, logger);
        await MigrateWorkspaceGitRepositoryStatusLineStatsAsync(dbContext, logger);
        // Role must exist before any legacy step loads WorkspaceRepositoryLink through EF (strict step 5 repeats it idempotently).
        // These two are also strict steps (5 and 15), so they have no catch of their own; the baseline is tolerant,
        // so here they get the same catch shape as every other baseline patch.
        await RunTolerantLegacyStepAsync(dbContext, nameof(MigrateWorkspaceRepositoryRoleAsync), () => MigrateWorkspaceRepositoryRoleAsync(dbContext, logger), logger);
        await RunTolerantLegacyStepAsync(dbContext, nameof(MigrateForkSupportAsync), () => MigrateForkSupportAsync(dbContext, logger), logger);
        await RunTolerantLegacyStepAsync(dbContext, nameof(MigrateReferenceRepositoriesAsync), () => MigrateReferenceRepositoriesAsync(dbContext, logger), logger);
        await MigrateWorkspaceFeatureContextSchemaAsync(dbContext, logger);
        // The Feature context tables exist now; add their fork columns before anything reads them through EF.
        await RunTolerantLegacyStepAsync(dbContext, nameof(MigrateForkSupportAsync), () => MigrateForkSupportAsync(dbContext, logger), logger);
        await RunTolerantLegacyStepAsync(dbContext, nameof(MigrateReferenceRepositoriesAsync), () => MigrateReferenceRepositoriesAsync(dbContext, logger), logger);
    }

    /// <summary>
    /// Runs one legacy-baseline patch in tolerant mode: a failure is logged and startup continues. The change
    /// tracker is cleared so entities a failed patch left Added are not flushed by a later step's SaveChanges.
    /// </summary>
    internal static async Task RunTolerantLegacyStepAsync(AppDbContext dbContext, string name, Func<Task> action, ILogger logger)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            dbContext.ChangeTracker.Clear();
            logger.LogError(ex, "Legacy migration step {StepName} failed; continuing startup.", name);
        }
    }

    /// <summary>
    /// Runs one strict-mode step in its own transaction. Rolls back and throws
    /// <see cref="DatabaseMigrationException"/> on any failure, so the schema is never left half-applied.
    /// Internal so unit tests can exercise failure handling directly, without needing a real entry in
    /// <see cref="StrictSteps"/>.
    /// </summary>
    internal static async Task RunStrictStepAsync(
        AppDbContext dbContext,
        int version,
        string name,
        Func<AppDbContext, Task> action,
        string? backupPath,
        ILogger logger)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync();
        try
        {
            await action(dbContext);
            // Not ExecuteSqlRawAsync: SQLite's PRAGMA grammar does not accept a bound parameter for the
            // value, so this goes through a plain ADO.NET command (enlisted in the same transaction) instead
            // of an EF Core raw-SQL API. version is an internal int, never user input.
            var conn = dbContext.Database.GetDbConnection();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction.GetDbTransaction();
                cmd.CommandText = $"PRAGMA user_version = {version};";
                await cmd.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            logger.LogError(ex, "Migration step {Version} ({Name}) failed and was rolled back.", version, name);
            throw new DatabaseMigrationException(version, name, backupPath, ex);
        }
    }

    private static async Task<int> GetUserVersionAsync(DbConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = await cmd.ExecuteScalarAsync();
        return result is null ? 0 : Convert.ToInt32(result);
    }

    private static async Task SetUserVersionAsync(DbConnection conn, int version)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA user_version = {version};";
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Backs up the database file with <c>VACUUM INTO</c> (a plain file copy of an open WAL database can be
    /// corrupt) before a pending migration step runs. Skipped for non-file-backed databases (in-memory tests)
    /// and for a database with nothing to lose (missing or empty file, or no row in any table - a brand-new
    /// install). Keeps the 3 newest backups next to the database file and deletes older ones.
    /// A backup that cannot be written, or that fails its integrity check, stops the migration with a
    /// <see cref="DatabaseMigrationException"/> naming the path and the cause: no step runs without a way back.
    /// </summary>
    private static async Task<string?> BackupDatabaseAsync(DbConnection conn, ILogger logger, TimeProvider timeProvider, Func<string, Task<bool>> isBackupIntegrityOk)
    {
        var dataSource = conn.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug("Skipping pre-migration database backup: database is not file-backed.");
            return null;
        }

        if (!await HasAnyDataAsync(conn))
        {
            logger.LogDebug("Skipping pre-migration database backup: the database is new and holds no data.");
            return null;
        }

        var directory = Path.GetDirectoryName(dataSource);
        if (string.IsNullOrEmpty(directory))
            directory = Directory.GetCurrentDirectory();

        var fileName = Path.GetFileName(dataSource);
        var backupFileName = $"{fileName}.bak-{timeProvider.GetUtcNow().UtcDateTime:yyyyMMdd-HHmmss}";
        var backupPath = Path.Combine(directory, backupFileName);

        try
        {
            Directory.CreateDirectory(directory);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "VACUUM INTO $backupPath;";
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = "$backupPath";
            parameter.Value = backupPath;
            cmd.Parameters.Add(parameter);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Pre-migration database backup to {BackupPath} failed; no migration step was run.", backupPath);
            throw new DatabaseMigrationException(
                $"The pre-migration database backup could not be written to '{backupPath}': {ex.Message} " +
                "No migration step was run and the database is unchanged. Free disk space or fix the folder permissions, then start GrayMoon again.",
                backupPath,
                ex);
        }

        if (!await isBackupIntegrityOk(backupPath))
        {
            logger.LogError("Pre-migration database backup at {BackupPath} failed its integrity check; no migration step was run.", backupPath);
            throw new DatabaseMigrationException(
                $"The pre-migration database backup at '{backupPath}' failed its integrity check. " +
                "No migration step was run and the database is unchanged. The database may be damaged: check it before starting GrayMoon again.",
                backupPath,
                innerException: null);
        }

        logger.LogInformation("Created pre-migration database backup at {BackupPath}.", backupPath);

        PruneOldBackups(directory, fileName, logger);

        return backupPath;
    }

    /// <summary>
    /// False when a backup would hold nothing: the database file is missing or empty, or no table has a row
    /// (a database EnsureCreated just built). A probe that fails counts as "has data", so the backup still runs.
    /// </summary>
    private static async Task<bool> HasAnyDataAsync(DbConnection conn)
    {
        try
        {
            var tables = new List<string>();
            await using (var listCmd = conn.CreateCommand())
            {
                listCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
                await using var reader = await listCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    tables.Add(reader.GetString(0));
            }

            if (tables.Count == 0)
                return false;

            foreach (var table in tables)
            {
                await using var existsCmd = conn.CreateCommand();
                // Table names come from sqlite_master, not from user input; quote them for safety anyway.
                existsCmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM \"{table.Replace("\"", "\"\"")}\");";
                if (Convert.ToInt32(await existsCmd.ExecuteScalarAsync()) != 0)
                    return true;
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    private static async Task<bool> IsBackupIntegrityOkAsync(string backupPath)
    {
        try
        {
            await using var connection = new SqliteConnection($"Data Source={backupPath}");
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            var result = await cmd.ExecuteScalarAsync() as string;
            return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void PruneOldBackups(string directory, string dbFileName, ILogger logger)
    {
        try
        {
            var stale = Directory.GetFiles(directory, $"{dbFileName}.bak-*")
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .Skip(3);
            foreach (var old in stale)
                File.Delete(old);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to prune old database backups in {Directory}.", directory);
        }
    }

    /// <summary>
    /// Adds the WorkspaceRepositories.HasSelfFileVersionToken column for local dev databases created before this
    /// column existed. EnsureCreated() only creates missing tables, not missing columns on tables that already
    /// exist, so an existing db/graymoon.db from an earlier build would otherwise throw "no such column" on any
    /// query against WorkspaceRepositories. Safe to keep even pre-release since it only ever adds a nullable
    /// column and is a no-op once the column exists.
    /// </summary>
    public static async Task MigrateWorkspaceRepositoriesHasSelfFileVersionTokenAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        try
        {
            var conn = dbContext.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('WorkspaceRepositories') WHERE name = 'HasSelfFileVersionToken'";
            if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync()) > 0)
                return;

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE WorkspaceRepositories ADD COLUMN HasSelfFileVersionToken INTEGER NULL";
            await alterCmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            // Table doesn't exist yet (fresh db, EnsureCreated will create it with the column already present).
            logger.LogError(ex, "Legacy migration step MigrateWorkspaceRepositoriesHasSelfFileVersionTokenAsync failed; continuing startup.");
        }
    }

    /// <summary>
    /// Adds the WorkspaceProjects.IsGenerated column (virtual/generated NuGet package rows) for local dev databases
    /// created before this column existed. EnsureCreated() only creates missing tables, not missing columns on
    /// tables that already exist, so an existing db/graymoon.db from an earlier build would otherwise throw
    /// "no such column: w.IsGenerated" on any query that reads WorkspaceProjects (including workspace sync).
    /// Safe to keep even pre-release since it only ever adds a column with a default value and is a no-op once
    /// the column exists.
    /// </summary>
    public static async Task MigrateWorkspaceProjectsIsGeneratedAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        try
        {
            var conn = dbContext.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('WorkspaceProjects') WHERE name = 'IsGenerated'";
            if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync()) > 0)
                return;

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE WorkspaceProjects ADD COLUMN IsGenerated INTEGER NOT NULL DEFAULT 0";
            await alterCmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            // Table doesn't exist yet (fresh db, EnsureCreated will create it with the column already present).
            logger.LogError(ex, "Legacy migration step MigrateWorkspaceProjectsIsGeneratedAsync failed; continuing startup.");
        }
    }

    /// <summary>
    /// Seeds the global workspace root path setting (Settings.WorkspaceRootPath) with C:\Workspace the first
    /// time the app runs against a fresh database - i.e. whenever no row for that key exists yet. Skipped once
    /// a row exists (including an explicitly cleared one), so it never overrides a user's own choice.
    /// </summary>
    public static async Task SeedDefaultWorkspaceRootPathAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        try
        {
            var conn = dbContext.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Settings'";
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 0)
                return;

            cmd.CommandText = "SELECT COUNT(*) FROM Settings WHERE Key = @key";
            var keyParam = cmd.CreateParameter();
            keyParam.ParameterName = "@key";
            keyParam.Value = Repositories.AppSettingRepository.WorkspaceRootPathKey;
            cmd.Parameters.Add(keyParam);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0)
                return;

            cmd.CommandText = "INSERT INTO Settings (Key, Value) VALUES (@key, @value)";
            var valueParam = cmd.CreateParameter();
            valueParam.ParameterName = "@value";
            valueParam.Value = @"C:\Workspace";
            cmd.Parameters.Add(valueParam);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            // Seed may already be applied or table doesn't exist yet
            logger.LogError(ex, "Legacy migration step SeedDefaultWorkspaceRootPathAsync failed; continuing startup.");
        }
    }

    /// <summary>
    /// Drops GitHubApiUsageHourly if a prior build created it via EnsureCreated. Usage counters are now
    /// in-memory only, so the table is unused. No-op when the table was never created.
    /// </summary>
    public static async Task MigrateDropGitHubApiUsageHourlyAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        try
        {
            var conn = dbContext.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='GitHubApiUsageHourly'";
            if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync()) == 0)
                return;

            await using var dropCmd = conn.CreateCommand();
            dropCmd.CommandText = "DROP TABLE IF EXISTS GitHubApiUsageHourly";
            await dropCmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            // Table doesn't exist or already dropped.
            logger.LogError(ex, "Legacy migration step MigrateDropGitHubApiUsageHourlyAsync failed; continuing startup.");
        }
    }

    /// <summary>
    /// Adds the Workspaces.ExcludeAiWorkflows column for local dev databases created before this column existed.
    /// EnsureCreated() only creates missing tables, not missing columns on tables that already exist, so an
    /// existing db/graymoon.db from an earlier build would otherwise throw "no such column" on any query against
    /// Workspaces. Safe to keep even pre-release since it only ever adds a column with a default value and is a
    /// no-op once the column exists.
    /// </summary>
    public static async Task MigrateWorkspacesExcludeAiWorkflowsAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        try
        {
            var conn = dbContext.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'ExcludeAiWorkflows'";
            if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync()) > 0)
                return;

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE Workspaces ADD COLUMN ExcludeAiWorkflows INTEGER NOT NULL DEFAULT 1";
            await alterCmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            // Table doesn't exist yet (fresh db, EnsureCreated will create it with the column already present).
            logger.LogError(ex, "Legacy migration step MigrateWorkspacesExcludeAiWorkflowsAsync failed; continuing startup.");
        }
    }

    /// <summary>
    /// Adds WorkspaceGitRepositoryStatus.Insertions and Deletions for local databases created before
    /// header line stats existed. EnsureCreated() only creates missing tables, not missing columns.
    /// </summary>
    public static async Task MigrateWorkspaceGitRepositoryStatusLineStatsAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        try
        {
            var conn = dbContext.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitRepositoryStatus", "Insertions");
            await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitRepositoryStatus", "Deletions");
            await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitRepositoryStatus", "StagedInsertions");
            await AddNullableIntegerColumnIfMissingAsync(conn, "WorkspaceGitRepositoryStatus", "StagedDeletions");
        }
        catch (Exception ex)
        {
            // Table doesn't exist yet (fresh db, EnsureCreated will create it with the columns already present).
            logger.LogError(ex, "Legacy migration step MigrateWorkspaceGitRepositoryStatusLineStatsAsync failed; continuing startup.");
        }
    }

    /// <summary>
    /// Adds the three Workspaces profile columns (Type, VersioningMode, CiProvider) and, on the one run that
    /// creates them, backfills every existing row to the .NET triple
    /// (DotNetDependency / GitVersion / GitHubActions).
    ///
    /// The backfill is a compatibility requirement, not a convenience: every Workspace that exists at the
    /// moment the columns are created predates workspace profiles, so it must keep behaving as a .NET
    /// Dependency + GitVersion + GitHub Actions Workspace with no user action. It therefore runs only on the
    /// branch that just created the columns. Once the columns exist their values are the user's own choices,
    /// and an unconditional UPDATE would stomp a Workspace deliberately switched to Basic on the next startup.
    ///
    /// On a brand-new database the columns already exist, because EnsureCreated() built them from the model
    /// with the Basic/None/None model defaults; nothing is added and the backfill correctly does not run - and
    /// even if it did, there are no rows yet.
    ///
    /// Workspace type is never inferred from whether projects currently exist: a .NET Workspace may legitimately
    /// have none right now.
    ///
    /// This is strict step 4, so it deliberately has no try/catch - a failure must propagate to
    /// <see cref="RunStrictStepAsync"/> so the step rolls back and startup stops.
    /// </summary>
    public static async Task MigrateWorkspaceProfileColumnsAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;

        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        var addedAny = false;
        foreach (var columnName in new[] { "Type", "VersioningMode", "CiProvider" })
            addedAny |= await AddWorkspaceProfileColumnIfMissingAsync(conn, columnName);

        if (!addedAny)
            return;

        await using var backfillCmd = conn.CreateCommand();
        backfillCmd.CommandText = "UPDATE Workspaces SET Type = 1, VersioningMode = 1, CiProvider = 1";
        var backfilled = await backfillCmd.ExecuteNonQueryAsync();

        logger.LogInformation(
            "Backfilled {RowCount} pre-profile Workspace row(s) to DotNetDependency / GitVersion / GitHubActions.",
            backfilled);
    }

    /// <summary>
    /// Adds WorkspaceRepositories.Role (0 = Source, 1 = Workspace) and the filtered unique index that allows at
    /// most one Workspace-role link per Workspace. Strict step 5: no try/catch, a failure propagates to
    /// <see cref="RunStrictStepAsync"/>.
    /// </summary>
    public static async Task MigrateWorkspaceRepositoryRoleAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('WorkspaceRepositories') WHERE name = 'Role'";
            if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync()) == 0)
            {
                await using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = "ALTER TABLE WorkspaceRepositories ADD COLUMN Role INTEGER NOT NULL DEFAULT 0";
                await alterCmd.ExecuteNonQueryAsync();
            }
        }

        await using var indexCmd = conn.CreateCommand();
        indexCmd.CommandText =
            "CREATE UNIQUE INDEX IF NOT EXISTS IX_WorkspaceRepositories_WorkspaceId_WorkspaceRole " +
            "ON WorkspaceRepositories(WorkspaceId) WHERE Role = 1";
        await indexCmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Adds Workspaces.ManifestDriftDetectedAt (nullable TEXT, EF stores DateTime as TEXT in SQLite). Strict step 6:
    /// no try/catch, a failure propagates to <see cref="RunStrictStepAsync"/>. Idempotent.
    /// </summary>
    public static async Task MigrateWorkspaceManifestDriftColumnAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await AddNullableTextColumnIfMissingAsync(conn, "Workspaces", "ManifestDriftDetectedAt");
    }

    /// <summary>
    /// Adds Workspaces.PinnedAiProviderId (nullable TEXT): the AI provider pinned on this machine for the Workspace.
    /// Strict step 10: no try/catch, a failure propagates to <see cref="RunStrictStepAsync"/>. Idempotent.
    /// </summary>
    public static async Task MigrateWorkspacePinnedAiProviderColumnAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await AddNullableTextColumnIfMissingAsync(conn, "Workspaces", "PinnedAiProviderId");
    }

    /// <summary>
    /// Recent Open-in tools for the feature-selector bar. Strict step 7. Idempotent.
    /// </summary>
    /// <summary>
    /// Environment variables for the AI agents GrayMoon starts (Worker page, Environment). The name is NOCASE so the
    /// unique index refuses "Path" beside "PATH" in one scope.
    /// </summary>
    public static async Task MigrateAgentEnvironmentVariablesAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS "AgentEnvironmentVariables" (
                "AgentEnvironmentVariableId" INTEGER NOT NULL CONSTRAINT "PK_AgentEnvironmentVariables" PRIMARY KEY AUTOINCREMENT,
                "Scope" TEXT NOT NULL,
                "Name" TEXT COLLATE NOCASE NOT NULL,
                "ProtectedValue" TEXT NOT NULL,
                "Position" INTEGER NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentEnvironmentVariables_Scope_Name" ON "AgentEnvironmentVariables" ("Scope", "Name");
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task MigrateWorkspaceOpenInRecentToolsAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS "WorkspaceOpenInRecentTools" (
                "WorkspaceId" INTEGER NOT NULL,
                "ToolId" TEXT NOT NULL,
                "Position" INTEGER NOT NULL,
                CONSTRAINT "PK_WorkspaceOpenInRecentTools" PRIMARY KEY ("WorkspaceId", "ToolId"),
                CONSTRAINT "FK_WorkspaceOpenInRecentTools_Workspaces_WorkspaceId" FOREIGN KEY ("WorkspaceId") REFERENCES "Workspaces" ("WorkspaceId") ON DELETE CASCADE
            );
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Additive read indexes. Strict step 9. Idempotent. Does not change unique constraints or collation.
    /// </summary>
    public static async Task MigrateSqliteReadIndexesAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        foreach (var sql in new[]
        {
            """CREATE INDEX IF NOT EXISTS "IX_WorkspaceFeatureContexts_WorkspaceId" ON "WorkspaceFeatureContexts" ("WorkspaceId")""",
            """CREATE INDEX IF NOT EXISTS "IX_WorkspaceFileLineStatuses_Workspace_Context_Repo" ON "WorkspaceFileLineStatuses" ("WorkspaceId", "WorkspaceFeatureContextId", "RepositoryId")""",
            """CREATE INDEX IF NOT EXISTS "IX_WorkspaceFeatureRepositories_WorkspaceRepositoryId" ON "WorkspaceFeatureRepositories" ("WorkspaceRepositoryId")""",
        })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// Adds one Workspaces profile column when it is absent. Returns true only when the column was actually
    /// created, which is what makes the profile backfill run exactly once.
    /// </summary>
    private static async Task<bool> AddWorkspaceProfileColumnIfMissingAsync(DbConnection conn, string columnName)
    {
        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = '{columnName}'";
        if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync()) > 0)
            return false;

        await using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE Workspaces ADD COLUMN {columnName} INTEGER NOT NULL DEFAULT 0";
        await alterCmd.ExecuteNonQueryAsync();
        return true;
    }

    private static async Task AddNullableIntegerColumnIfMissingAsync(System.Data.Common.DbConnection conn, string tableName, string columnName)
    {
        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{tableName}') WHERE name = '{columnName}'";
        if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync()) > 0)
            return;

        await using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} INTEGER NULL";
        await alterCmd.ExecuteNonQueryAsync();
    }
}
