using System.Diagnostics;
using GrayMoon.Worker.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services.Documents;

/// <summary>Outcome names shared with the App (sent as text).</summary>
public static class DocumentCatalogOutcomes
{
    public const string Ready = "ready";
    public const string Missing = "missing";
    public const string Conflict = "conflict";
    public const string RootMissing = "rootMissing";
    public const string Busy = "busy";
    public const string RemovalInProgress = "removalInProgress";
    public const string Success = "success";
    public const string Partial = "partial";
    public const string Cancelled = "cancelled";
    public const string LimitExceeded = "limitExceeded";
    public const string Failed = "failed";
}

public sealed record DocumentCatalogReadResult(string State, DocumentCatalogPage? Page, string? Message);

public sealed record DocumentReconcileResult(
    string Outcome,
    string? Message,
    int DocumentCount,
    int Added,
    int Updated,
    int Removed,
    bool Rebuilt,
    IReadOnlyList<string> InaccessiblePrefixes,
    int InaccessibleCount,
    long DurationMilliseconds);

/// <summary>
/// Owns the order of work on each root's catalog: one scan at a time (a second request joins the running one),
/// one writer at a time, and a row read from disk while a scan runs is never overwritten by that scan's older
/// picture. Every operation holds a shared <see cref="IRepositoryAccess"/> lease on the root for as long as it
/// has a handle there, so removing a Feature folder never waits for the catalog.
/// </summary>
public sealed class DocumentCatalogCoordinator(
    IRepositoryAccess access,
    DocumentDiscoveryService discovery,
    TimeProvider timeProvider,
    ILogger<DocumentCatalogCoordinator> logger)
{
    /// <summary>How many inaccessible folders a response names; the total is reported next to it.</summary>
    internal const int MaxReportedInaccessible = 20;

    private readonly Dictionary<string, RootEntry> _entries =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class RootEntry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Task<DocumentReconcileResult>? Scan;
        public HashSet<string>? WrittenDuringScan;
        public int Users;
    }

    /// <summary>Roots with an entry right now. For tests: the map must be empty when nothing runs.</summary>
    internal int ActiveRootCount
    {
        get
        {
            lock (_entries)
                return _entries.Count;
        }
    }

    public static string NormalizeRoot(string contextRoot) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(contextRoot));

    public DocumentCatalogReadResult ReadPage(string contextRoot, string? after, int take)
    {
        var root = NormalizeRoot(contextRoot);
        using var lease = access.TryAcquireShared(root, RepositoryAccessKind.ReadOnly);
        if (lease is null)
            return new DocumentCatalogReadResult(DocumentCatalogOutcomes.RemovalInProgress, null, "The folder is being removed.");
        if (!Directory.Exists(root))
            return new DocumentCatalogReadResult(DocumentCatalogOutcomes.RootMissing, null, $"The folder {root} does not exist or is offline.");

        try
        {
            switch (DocumentCatalogStore.GetCondition(root))
            {
                case DocumentCatalogCondition.Conflict:
                    return new DocumentCatalogReadResult(DocumentCatalogOutcomes.Conflict, null, DocumentCatalogStore.GetConflict(root));
                case DocumentCatalogCondition.Busy:
                    return new DocumentCatalogReadResult(DocumentCatalogOutcomes.Busy, null, "The documents index is in use by another program.");
                case DocumentCatalogCondition.Missing:
                    return new DocumentCatalogReadResult(DocumentCatalogOutcomes.Missing, null, null);
            }

            return new DocumentCatalogReadResult(DocumentCatalogOutcomes.Ready, DocumentCatalogStore.ReadPage(root, after, take), null);
        }
        catch (SqliteException ex) when (DocumentCatalogStore.IsBusy(ex))
        {
            return new DocumentCatalogReadResult(DocumentCatalogOutcomes.Busy, null, "The documents index is in use by another program.");
        }
        catch (SqliteException ex)
        {
            // Damaged between the check and the read: the next scan replaces it.
            logger.LogWarning(ex, "Documents catalog of {Root} could not be read", root);
            return new DocumentCatalogReadResult(DocumentCatalogOutcomes.Missing, null, null);
        }
    }

    /// <summary>Scans the root and replaces its catalog. A call that arrives while a scan of the same root runs gets that scan's result.</summary>
    public async Task<DocumentReconcileResult> ReconcileAsync(string contextRoot, Action<string>? reportProgress, CancellationToken cancellationToken)
    {
        var root = NormalizeRoot(contextRoot);
        var entry = Acquire(root);
        try
        {
            Task<DocumentReconcileResult> scan;
            lock (entry)
            {
                if (entry.Scan is { IsCompleted: false } running)
                {
                    scan = running;
                }
                else
                {
                    // The scan holds its own use of the entry, so a caller that stops waiting does not free it.
                    Acquire(root);
                    scan = entry.Scan = Task.Run(() => RunScanAsync(root, entry, reportProgress, cancellationToken), CancellationToken.None);
                }
            }

            try
            {
                return await scan.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Empty(DocumentCatalogOutcomes.Cancelled, "The scan was cancelled.", 0);
            }
        }
        finally
        {
            Release(root, entry);
        }
    }

    /// <summary>
    /// Stores (or, with null ticks, deletes) the row of a file that was just read from disk. Waits for the writer
    /// gate, so it never overlaps a scan's publish step, and is remembered so that scan keeps this newer value.
    /// A failure is logged and reported as false: the read itself already succeeded.
    /// </summary>
    public async Task<bool> WriteRowAsync(string contextRoot, string relativePath, long? modifiedUtcTicks, CancellationToken cancellationToken)
    {
        var root = NormalizeRoot(contextRoot);
        var entry = Acquire(root);
        try
        {
            using var lease = access.TryAcquireShared(root, RepositoryAccessKind.ReadOnly);
            if (lease is null)
                return false;

            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (entry)
                    entry.WrittenDuringScan?.Add(relativePath);
                return modifiedUtcTicks is long ticks
                    ? DocumentCatalogStore.TryUpsert(root, relativePath, ticks)
                    : DocumentCatalogStore.TryDelete(root, relativePath);
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Documents catalog row of {Path} under {Root} could not be written", relativePath, root);
            return false;
        }
        finally
        {
            Release(root, entry);
        }
    }

    private async Task<DocumentReconcileResult> RunScanAsync(
        string root, RootEntry entry, Action<string>? reportProgress, CancellationToken callerToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var lease = access.TryAcquireShared(root, RepositoryAccessKind.ReadOnly);
            if (lease is null)
                return Empty(DocumentCatalogOutcomes.RemovalInProgress, "The folder is being removed.", watch.ElapsedMilliseconds);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, lease.Yield);
            var token = linked.Token;
            try
            {
                if (!Directory.Exists(root))
                    return Empty(DocumentCatalogOutcomes.RootMissing, $"The folder {root} does not exist or is offline.", watch.ElapsedMilliseconds);
                if (DocumentCatalogStore.GetConflict(root) is { } conflict)
                    return Empty(DocumentCatalogOutcomes.Conflict, conflict, watch.ElapsedMilliseconds);

                lock (entry)
                    entry.WrittenDuringScan = new HashSet<string>(StringComparer.Ordinal);
                var scanTicks = timeProvider.GetUtcNow().UtcTicks;

                DocumentDiscoveryResult found;
                try
                {
                    found = discovery.Discover(root, token, reportProgress);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Empty(DocumentCatalogOutcomes.RootMissing, $"The folder {root} could not be read: {ex.Message}", watch.ElapsedMilliseconds);
                }

                if (found.LimitExceeded)
                {
                    return Empty(
                        DocumentCatalogOutcomes.LimitExceeded,
                        $"More than {DocumentDiscoveryService.MaxCatalogDocuments:N0} markdown files are under {root}. The index was not changed.",
                        watch.ElapsedMilliseconds);
                }

                reportProgress?.Invoke($"Found {found.Rows.Count} documents in {found.DirectoriesVisited} folders; writing the index");

                DocumentCatalogPublishCounts counts;
                await entry.Gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    string[] written;
                    lock (entry)
                        written = [.. entry.WrittenDuringScan ?? []];
                    counts = DocumentCatalogStore.PublishScan(root, found.Rows, found.InaccessiblePrefixes, written, scanTicks, token);
                }
                finally
                {
                    entry.Gate.Release();
                }

                var partial = found.InaccessiblePrefixes.Count > 0;
                logger.LogInformation(
                    "Documents scan of {Root}: {Outcome}, {Documents} documents, {Folders} folders, +{Added} ~{Updated} -{Removed}, {Inaccessible} unreadable folders, rebuilt={Rebuilt}, {Elapsed} ms",
                    root, partial ? "partial" : "success", found.Rows.Count, found.DirectoriesVisited,
                    counts.Added, counts.Updated, counts.Removed, found.InaccessiblePrefixes.Count, counts.Rebuilt, watch.ElapsedMilliseconds);

                return new DocumentReconcileResult(
                    partial ? DocumentCatalogOutcomes.Partial : DocumentCatalogOutcomes.Success,
                    partial ? $"{found.InaccessiblePrefixes.Count} folder(s) could not be read; their documents were kept as they were." : null,
                    found.Rows.Count,
                    counts.Added,
                    counts.Updated,
                    counts.Removed,
                    counts.Rebuilt,
                    [.. found.InaccessiblePrefixes.Take(MaxReportedInaccessible)],
                    found.InaccessiblePrefixes.Count,
                    watch.ElapsedMilliseconds);
            }
            catch (OperationCanceledException)
            {
                return lease.Yield.IsCancellationRequested
                    ? Empty(DocumentCatalogOutcomes.RemovalInProgress, "The folder is being removed.", watch.ElapsedMilliseconds)
                    : Empty(DocumentCatalogOutcomes.Cancelled, "The scan was cancelled.", watch.ElapsedMilliseconds);
            }
            catch (SqliteException ex) when (DocumentCatalogStore.IsBusy(ex))
            {
                return Empty(DocumentCatalogOutcomes.Busy, "The documents index is in use by another program.", watch.ElapsedMilliseconds);
            }
            catch (InvalidOperationException ex)
            {
                // The cache path stopped being ours between the check and the write.
                return Empty(DocumentCatalogOutcomes.Conflict, ex.Message, watch.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Documents scan of {Root} failed", root);
                return Empty(DocumentCatalogOutcomes.Failed, $"The documents index could not be written: {ex.Message}", watch.ElapsedMilliseconds);
            }
        }
        finally
        {
            lock (entry)
                entry.WrittenDuringScan = null;
            Release(root, entry);
        }
    }

    private static DocumentReconcileResult Empty(string outcome, string? message, long elapsed) =>
        new(outcome, message, 0, 0, 0, 0, false, [], 0, elapsed);

    private RootEntry Acquire(string root)
    {
        lock (_entries)
        {
            if (!_entries.TryGetValue(root, out var entry))
                _entries[root] = entry = new RootEntry();
            entry.Users++;
            return entry;
        }
    }

    private void Release(string root, RootEntry entry)
    {
        lock (_entries)
        {
            if (--entry.Users > 0)
                return;
            // Bounded: a root nobody works on has no entry.
            if (_entries.TryGetValue(root, out var current) && ReferenceEquals(current, entry))
                _entries.Remove(root);
        }
    }
}
