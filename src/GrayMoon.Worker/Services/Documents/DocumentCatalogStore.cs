using Microsoft.Data.Sqlite;

namespace GrayMoon.Worker.Services.Documents;

/// <summary>What the cache folder of a context root holds right now.</summary>
public enum DocumentCatalogCondition
{
    /// <summary>An owned database of the current schema.</summary>
    Ready,

    /// <summary>No database yet, or an owned one that cannot be used (other schema, damaged). The next scan builds it.</summary>
    Missing,

    /// <summary>Something that is not GrayMoon's cache is at the cache path. Nothing is written or deleted.</summary>
    Conflict,

    /// <summary>Another connection holds the database.</summary>
    Busy,
}

public readonly record struct DocumentCatalogRow(string RelativePath, long ModifiedUtcTicks);

public sealed record DocumentCatalogPage(
    IReadOnlyList<DocumentCatalogRow> Rows,
    string? NextAfter,
    long Generation,
    long? LastFullScanUtcTicks,
    bool LastScanWasPartial);

public sealed record DocumentCatalogPublishCounts(int Added, int Updated, int Removed, bool Rebuilt);

/// <summary>
/// The SQLite file of one context root: <c>&lt;root&gt;/.graymoon/documents.db</c>. Every method opens one
/// connection without pooling and closes it before it returns, so no handle on the root outlives a call. Callers
/// serialize writes per root (<see cref="DocumentCatalogCoordinator"/>).
/// </summary>
public static class DocumentCatalogStore
{
    /// <summary>"GMDC" - marks the file as a GrayMoon documents catalog.</summary>
    public const int ApplicationId = 0x474D4443;

    public const int SchemaVersion = 1;

    private const int BusyTimeoutMilliseconds = 3000;

    /// <summary>The only names the cache writes or deletes in its folder. Anything else there is never touched.</summary>
    private static readonly string[] CacheFileNames =
    [
        DocumentCatalogPaths.IgnoreFileName,
        DocumentCatalogPaths.DatabaseFileName,
        DocumentCatalogPaths.JournalFileName,
    ];

    /// <summary>"SQLite format 3" and a NUL: the first 16 bytes of every SQLite database.</summary>
    private static ReadOnlySpan<byte> SqliteHeaderMagic => "SQLite format 3\0"u8;

    /// <summary>Where the header keeps <c>PRAGMA application_id</c>: 4 bytes, big-endian.</summary>
    private const int ApplicationIdOffset = 68;

    private static int _providerReady;

    /// <summary>Loads the native SQLite library. Throws when it is missing from the install.</summary>
    public static void EnsureProvider()
    {
        if (Volatile.Read(ref _providerReady) == 1)
            return;
        SQLitePCL.Batteries_V2.Init();
        _ = SQLitePCL.raw.sqlite3_libversion_number();
        Volatile.Write(ref _providerReady, 1);
    }

    /// <summary>
    /// Null when the cache can be kept at its path; otherwise why not. Only what the cache writes or deletes is
    /// checked: a file or a link at the folder's path, a folder at one of the cache's file names, and a
    /// <c>documents.db</c> that is another program's SQLite database. Other files in the folder (GrayMoon's agent
    /// <c>context.json</c>, or anyone's) are never read, written or deleted, so they are no conflict.
    /// </summary>
    public static string? GetConflict(string contextRoot)
    {
        var folder = DocumentCatalogPaths.CacheFolder(contextRoot);
        if (File.Exists(folder))
            return $"A file named {DocumentCatalogPaths.CacheFolderName} is in the way: {folder}";
        var info = new DirectoryInfo(folder);
        if (!info.Exists)
            return null;
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            return $"{folder} is a link; the documents index is not written through a link.";

        foreach (var name in CacheFileNames)
        {
            var path = Path.Combine(folder, name);
            if (Directory.Exists(path))
                return $"A folder named {name} is in the way: {path}";
        }

        var database = DocumentCatalogPaths.DatabaseFile(contextRoot);
        if (IsForeignSqliteDatabase(database))
            return $"{database} is another program's database; the documents index does not replace it.";

        return null;
    }

    /// <summary>
    /// True for a SQLite database whose application id is not the catalog's. Read from the file header, without
    /// SQLite, so a busy database is no conflict. A file that is missing, unreadable, too short or not SQLite at all
    /// is not foreign: it is a damaged catalog (or one interrupted before its first commit), and the next scan
    /// replaces it.
    /// </summary>
    private static bool IsForeignSqliteDatabase(string file)
    {
        Span<byte> header = stackalloc byte[ApplicationIdOffset + 4];
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
                return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return header[..SqliteHeaderMagic.Length].SequenceEqual(SqliteHeaderMagic)
            && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[ApplicationIdOffset..]) != ApplicationId;
    }

    /// <summary>The state of the cache, without writing anything.</summary>
    public static DocumentCatalogCondition GetCondition(string contextRoot)
    {
        if (GetConflict(contextRoot) != null)
            return DocumentCatalogCondition.Conflict;
        var file = DocumentCatalogPaths.DatabaseFile(contextRoot);
        if (!File.Exists(file))
            return DocumentCatalogCondition.Missing;

        try
        {
            using var connection = Open(file, SqliteOpenMode.ReadOnly);
            return IsCurrentSchema(connection) ? DocumentCatalogCondition.Ready : DocumentCatalogCondition.Missing;
        }
        catch (SqliteException ex) when (IsBusy(ex))
        {
            return DocumentCatalogCondition.Busy;
        }
        catch (SqliteException)
        {
            // Not a database, or a damaged one (GetConflict found no other program's database): the next scan replaces it.
            return DocumentCatalogCondition.Missing;
        }
    }

    /// <summary>One page of rows in path order, after <paramref name="after"/> (null for the first page). Call only when <see cref="GetCondition"/> is Ready.</summary>
    public static DocumentCatalogPage ReadPage(string contextRoot, string? after, int take)
    {
        using var connection = Open(DocumentCatalogPaths.DatabaseFile(contextRoot), SqliteOpenMode.ReadOnly);
        using var transaction = connection.BeginTransaction(deferred: true);

        var rows = new List<DocumentCatalogRow>(Math.Min(take, 1024));
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = after is null
                ? "SELECT relative_path, modified_utc_ticks FROM documents ORDER BY relative_path LIMIT $take"
                : "SELECT relative_path, modified_utc_ticks FROM documents WHERE relative_path > $after ORDER BY relative_path LIMIT $take";
            command.Parameters.AddWithValue("$take", take + 1);
            if (after is not null)
                command.Parameters.AddWithValue("$after", after);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add(new DocumentCatalogRow(reader.GetString(0), reader.GetInt64(1)));
        }

        string? next = null;
        if (rows.Count > take)
        {
            rows.RemoveAt(rows.Count - 1);
            next = rows[^1].RelativePath;
        }

        var generation = ReadMetaLong(connection, transaction, "generation") ?? 0;
        var lastScan = ReadMetaLong(connection, transaction, "last_full_scan_utc_ticks");
        var partial = (ReadMetaLong(connection, transaction, "last_scan_was_partial") ?? 0) != 0;
        transaction.Commit();
        return new DocumentCatalogPage(rows, next, generation, lastScan, partial);
    }

    /// <summary>
    /// Replaces the catalog with what a scan saw, in one transaction. Rows under an inaccessible prefix are kept as
    /// they were. A path in <paramref name="writtenDuringScan"/> was read from disk after the scan started and keeps
    /// its newer row. Creates the cache folder and its ignore file first, and replaces an owned database that
    /// cannot be used. Throws <see cref="InvalidOperationException"/> when the cache path is not ours.
    /// </summary>
    public static DocumentCatalogPublishCounts PublishScan(
        string contextRoot,
        IReadOnlyList<DocumentCatalogRow> observed,
        IReadOnlyCollection<string> inaccessiblePrefixes,
        IReadOnlyCollection<string> writtenDuringScan,
        long scanUtcTicks,
        CancellationToken cancellationToken)
    {
        var rebuilt = EnsureDatabase(contextRoot);
        using var connection = Open(DocumentCatalogPaths.DatabaseFile(contextRoot), SqliteOpenMode.ReadWrite);
        using var transaction = connection.BeginTransaction();

        Execute(connection, transaction, "CREATE TEMP TABLE seen (relative_path TEXT PRIMARY KEY, modified_utc_ticks INTEGER NOT NULL) WITHOUT ROWID");
        Execute(connection, transaction, "CREATE TEMP TABLE keep_prefix (prefix TEXT PRIMARY KEY) WITHOUT ROWID");
        Execute(connection, transaction, "CREATE TEMP TABLE keep_path (relative_path TEXT PRIMARY KEY) WITHOUT ROWID");

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR REPLACE INTO seen (relative_path, modified_utc_ticks) VALUES ($path, $ticks)";
            var path = insert.Parameters.Add("$path", SqliteType.Text);
            var ticks = insert.Parameters.Add("$ticks", SqliteType.Integer);
            var count = 0;
            foreach (var row in observed)
            {
                if ((++count & 0x3FF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                path.Value = row.RelativePath;
                ticks.Value = row.ModifiedUtcTicks;
                insert.ExecuteNonQuery();
            }
        }

        InsertValues(connection, transaction, "INSERT OR IGNORE INTO keep_prefix (prefix) VALUES ($value)", inaccessiblePrefixes);
        InsertValues(connection, transaction, "INSERT OR IGNORE INTO keep_path (relative_path) VALUES ($value)", writtenDuringScan);

        // A row the reader wrote after the scan started is newer than what the scan saw.
        Execute(connection, transaction, "DELETE FROM seen WHERE relative_path IN (SELECT relative_path FROM keep_path)");

        var updated = Execute(connection, transaction,
            """
            UPDATE documents
            SET modified_utc_ticks = (SELECT s.modified_utc_ticks FROM seen s WHERE s.relative_path = documents.relative_path)
            WHERE EXISTS (SELECT 1 FROM seen s WHERE s.relative_path = documents.relative_path AND s.modified_utc_ticks <> documents.modified_utc_ticks)
            """);
        var added = Execute(connection, transaction,
            """
            INSERT INTO documents (relative_path, modified_utc_ticks)
            SELECT s.relative_path, s.modified_utc_ticks FROM seen s
            WHERE NOT EXISTS (SELECT 1 FROM documents d WHERE d.relative_path = s.relative_path)
            """);
        cancellationToken.ThrowIfCancellationRequested();
        var removed = Execute(connection, transaction,
            """
            DELETE FROM documents
            WHERE relative_path NOT IN (SELECT relative_path FROM seen)
              AND relative_path NOT IN (SELECT relative_path FROM keep_path)
              AND NOT EXISTS (SELECT 1 FROM keep_prefix k WHERE substr(documents.relative_path, 1, length(k.prefix)) = k.prefix)
            """);

        WriteMeta(connection, transaction, "last_full_scan_utc_ticks", scanUtcTicks);
        WriteMeta(connection, transaction, "last_scan_was_partial", inaccessiblePrefixes.Count > 0 ? 1 : 0);
        BumpGeneration(connection, transaction);
        Execute(connection, transaction, "DROP TABLE seen");
        Execute(connection, transaction, "DROP TABLE keep_prefix");
        Execute(connection, transaction, "DROP TABLE keep_path");
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return new DocumentCatalogPublishCounts(added, updated, removed, rebuilt);
    }

    /// <summary>Stores one row. Does nothing (false) when there is no usable catalog: a read never creates the cache.</summary>
    public static bool TryUpsert(string contextRoot, string relativePath, long modifiedUtcTicks)
    {
        if (GetCondition(contextRoot) != DocumentCatalogCondition.Ready)
            return false;
        using var connection = Open(DocumentCatalogPaths.DatabaseFile(contextRoot), SqliteOpenMode.ReadWrite);
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO documents (relative_path, modified_utc_ticks) VALUES ($path, $ticks)
                ON CONFLICT(relative_path) DO UPDATE SET modified_utc_ticks = excluded.modified_utc_ticks
                WHERE documents.modified_utc_ticks <> excluded.modified_utc_ticks
                """;
            command.Parameters.AddWithValue("$path", relativePath);
            command.Parameters.AddWithValue("$ticks", modifiedUtcTicks);
            if (command.ExecuteNonQuery() > 0)
                BumpGeneration(connection, transaction);
        }

        transaction.Commit();
        return true;
    }

    /// <summary>Deletes one row. Does nothing (false) when there is no usable catalog or no such row.</summary>
    public static bool TryDelete(string contextRoot, string relativePath)
    {
        if (GetCondition(contextRoot) != DocumentCatalogCondition.Ready)
            return false;
        using var connection = Open(DocumentCatalogPaths.DatabaseFile(contextRoot), SqliteOpenMode.ReadWrite);
        using var transaction = connection.BeginTransaction();
        int deleted;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM documents WHERE relative_path = $path";
            command.Parameters.AddWithValue("$path", relativePath);
            deleted = command.ExecuteNonQuery();
            if (deleted > 0)
                BumpGeneration(connection, transaction);
        }

        transaction.Commit();
        return deleted > 0;
    }

    public static bool IsBusy(SqliteException ex) =>
        ex.SqliteErrorCode is SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED;

    /// <summary>Creates the folder, the ignore file and the schema as needed. True when an unusable owned database was replaced.</summary>
    private static bool EnsureDatabase(string contextRoot)
    {
        if (GetConflict(contextRoot) is { } conflict)
            throw new InvalidOperationException(conflict);

        var folder = DocumentCatalogPaths.CacheFolder(contextRoot);
        Directory.CreateDirectory(folder);
        // The ignore file exists before the first database byte, so Git never sees the folder as a change.
        var ignore = Path.Combine(folder, DocumentCatalogPaths.IgnoreFileName);
        if (!File.Exists(ignore))
            File.WriteAllText(ignore, DocumentCatalogPaths.IgnoreFileContent);

        var file = DocumentCatalogPaths.DatabaseFile(contextRoot);
        var rebuilt = false;
        if (File.Exists(file) && GetCondition(contextRoot) == DocumentCatalogCondition.Missing)
        {
            File.Delete(file);
            var journal = Path.Combine(folder, DocumentCatalogPaths.JournalFileName);
            if (File.Exists(journal))
                File.Delete(journal);
            rebuilt = true;
        }

        if (File.Exists(file))
            return false;

        using var connection = Open(file, SqliteOpenMode.ReadWriteCreate);
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, $"PRAGMA application_id = {ApplicationId}");
        Execute(connection, transaction, $"PRAGMA user_version = {SchemaVersion}");
        Execute(connection, transaction, "CREATE TABLE documents (relative_path TEXT PRIMARY KEY, modified_utc_ticks INTEGER NOT NULL) WITHOUT ROWID");
        Execute(connection, transaction, "CREATE TABLE catalog_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID");
        transaction.Commit();
        return rebuilt;
    }

    private static SqliteConnection Open(string file, SqliteOpenMode mode)
    {
        EnsureProvider();
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = mode,
            // A pooled connection keeps the file open after Dispose, which would block the removal of a Feature folder.
            Pooling = false,
            DefaultTimeout = BusyTimeoutMilliseconds / 1000,
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var pragma = connection.CreateCommand();
            // A rollback journal, not WAL: no sidecar files stay behind and it is safe on a network share.
            pragma.CommandText = $"PRAGMA busy_timeout = {BusyTimeoutMilliseconds}; PRAGMA journal_mode = DELETE;";
            pragma.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static bool IsCurrentSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA application_id";
        if (Convert.ToInt64(command.ExecuteScalar() ?? 0L) != ApplicationId)
            return false;
        command.CommandText = "PRAGMA user_version";
        if (Convert.ToInt64(command.ExecuteScalar() ?? 0L) != SchemaVersion)
            return false;
        // Reads a table page, so a truncated or damaged file fails here and not in the middle of a page read.
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('documents', 'catalog_meta')";
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L) == 2;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command.ExecuteNonQuery();
    }

    private static void InsertValues(SqliteConnection connection, SqliteTransaction transaction, string sql, IReadOnlyCollection<string> values)
    {
        if (values.Count == 0)
            return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        var parameter = command.Parameters.Add("$value", SqliteType.Text);
        foreach (var value in values)
        {
            parameter.Value = value;
            command.ExecuteNonQuery();
        }
    }

    private static long? ReadMetaLong(SqliteConnection connection, SqliteTransaction transaction, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM catalog_meta WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() is string text && long.TryParse(text, out var value) ? value : null;
    }

    private static void WriteMeta(SqliteConnection connection, SqliteTransaction transaction, string key, long value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO catalog_meta (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static void BumpGeneration(SqliteConnection connection, SqliteTransaction transaction)
    {
        var current = ReadMetaLong(connection, transaction, "generation") ?? 0;
        WriteMeta(connection, transaction, "generation", current + 1);
    }
}
