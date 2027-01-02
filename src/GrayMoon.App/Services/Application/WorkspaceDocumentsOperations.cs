using System.Text.Json.Serialization;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Application;

/// <summary>
/// Documents: the catalog and the files come from the Worker (three commands on a context root), the Git layer from
/// the stored Git Changes projection of the context. Nothing here runs git, starts a watcher or writes the App
/// database. Only a scan writes: the Worker's index file below the context root. Each call creates its own short-lived <see cref="AppDbContext"/>.
/// </summary>
public sealed class WorkspaceDocumentsOperations(
    IWorkerBridge workerBridge,
    IWorkspaceContextPathResolver pathResolver,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitChangesWorkerClient gitChangesWorkerClient,
    IGitChangesWorkspaceScanner gitChangesScanner,
    IWorkspaceOperationLock operationLock,
    ILogger<WorkspaceDocumentsOperations> logger) : IWorkspaceDocumentsOperations
{
    /// <summary>Rows asked for per catalog page. The Worker caps it at the same number.</summary>
    internal const int CatalogPageSize = 5000;

    /// <summary>How often a catalog read starts over because a write landed between two pages.</summary>
    private const int MaxCatalogReadAttempts = 3;

    public async Task<DocumentCatalogSnapshot> ReadCatalogAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return new DocumentCatalogSnapshot(DocumentStates.Unavailable, unavailable, [], null, false);

        var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            var entries = new List<DocumentCatalogEntry>();
            string? after = null;
            long? generation = null;
            long? lastScan = null;
            var partial = false;
            var restart = false;

            while (true)
            {
                WorkerCommandResponse response;
                using (TerminalSinkContext.Suppress())
                {
                    response = await workerBridge.SendCommandAsync(
                        WorkerHubMethods.ReadDocumentCatalog,
                        new
                        {
                            workspaceRoot = args.WorkspaceRoot,
                            workspaceName = args.WorkspaceFolderName,
                            workspaceRepositoryName = args.WorkspaceRepositoryName,
                            after,
                            take = CatalogPageSize,
                        },
                        cancellationToken);
                }

                var page = response.Success ? WorkerResponseJson.DeserializeWorkerResponse<CatalogPageResponse>(response.Data) : null;
                if (page is null)
                    return new DocumentCatalogSnapshot(DocumentStates.Failed, response.Error ?? "The Worker returned no catalog.", [], null, false);
                if (page.State != DocumentStates.Ready)
                    return new DocumentCatalogSnapshot(page.State ?? DocumentStates.Failed, page.Message, [], null, false);

                // A write between two pages can move rows across the cursor; read the catalog again from its start.
                if (generation is long known && known != page.Generation)
                {
                    restart = true;
                    break;
                }

                generation = page.Generation;
                lastScan = page.LastFullScanUtcTicks;
                partial = page.LastScanWasPartial;
                foreach (var row in page.Rows)
                {
                    if (!string.IsNullOrEmpty(row.RelativePath))
                        entries.Add(new DocumentCatalogEntry(row.RelativePath, row.ModifiedUtcTicks));
                }

                if (string.IsNullOrEmpty(page.NextAfter))
                    break;
                after = page.NextAfter;
            }

            if (!restart)
                return new DocumentCatalogSnapshot(DocumentStates.Ready, null, entries, lastScan, partial);
            if (attempt >= MaxCatalogReadAttempts)
                return new DocumentCatalogSnapshot(DocumentStates.Busy, "The documents index kept changing while it was read. Try again.", [], null, false);
        }
    }

    public async Task<DocumentScanResult> ScanAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return FailedScan(DocumentStates.Unavailable, unavailable);

        // The scan writes its index into the folder of the Feature, without a lock.
        if (!operationLock.TryEnterContextUse(contextId, "Scanning documents...", out var use))
            return FailedScan(DocumentStates.RemovalInProgress, AdmissionRefusals.ContextRemovingText);

        using var _ = use;
        var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        WorkerCommandResponse response;
        // Progress lines only keep the command alive; they are not a command log for an overlay terminal.
        using (TerminalSinkContext.Suppress())
        {
            response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.ReconcileDocumentCatalog,
                new
                {
                    workspaceRoot = args.WorkspaceRoot,
                    workspaceName = args.WorkspaceFolderName,
                    workspaceRepositoryName = args.WorkspaceRepositoryName,
                },
                cancellationToken);
        }

        var data = response.Success ? WorkerResponseJson.DeserializeWorkerResponse<ScanResponse>(response.Data) : null;
        if (data is null)
            return FailedScan(DocumentStates.Failed, response.Error ?? "The Worker returned no scan result.");

        return new DocumentScanResult(
            data.Outcome ?? DocumentStates.Failed,
            data.Message,
            data.DocumentCount,
            data.Added,
            data.Updated,
            data.Removed,
            data.Rebuilt,
            data.InaccessiblePrefixes ?? [],
            data.InaccessibleCount,
            data.DurationMilliseconds);
    }

    public async Task<DocumentFileResult> ReadFileAsync(
        WorkspaceFeatureContextId contextId, string relativePath, bool asImage, CancellationToken cancellationToken)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return new DocumentFileResult(DocumentStates.Unavailable, unavailable, null, null, null, null);

        var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        WorkerCommandResponse response;
        using (TerminalSinkContext.Suppress())
        {
            response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.ReadDocumentFile,
                new
                {
                    workspaceRoot = args.WorkspaceRoot,
                    workspaceName = args.WorkspaceFolderName,
                    workspaceRepositoryName = args.WorkspaceRepositoryName,
                    relativePath,
                    asBase64 = asImage,
                },
                cancellationToken);
        }

        var data = response.Success ? WorkerResponseJson.DeserializeWorkerResponse<FileResponse>(response.Data) : null;
        if (data is null)
            return new DocumentFileResult(DocumentStates.Failed, response.Error ?? $"The Worker returned nothing for {relativePath}.", null, null, null, null);

        byte[]? bytes = null;
        if (data.State == DocumentStates.Ok && asImage && !string.IsNullOrEmpty(data.ContentBase64))
        {
            try
            {
                bytes = Convert.FromBase64String(data.ContentBase64);
            }
            catch (FormatException)
            {
                return new DocumentFileResult(DocumentStates.Failed, $"The Worker returned unreadable bytes for {relativePath}.", null, null, null, null);
            }
        }

        return new DocumentFileResult(
            data.State ?? DocumentStates.Failed, data.Message, data.Content, bytes, data.ContentType, data.ModifiedUtcTicks);
    }

    public async Task<DocumentGitOverlay> GetGitOverlayAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        var contextRoot = WorkerPath.Normalize(await pathResolver.GetContextRootAsync(contextId, cancellationToken));

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var links = await FeatureMembership.Members(db, contextId)
            .Where(l => l.WorkspaceId == workspaceId)
            .Select(l => new { l.WorkspaceRepositoryId, l.RepositoryId, RepositoryName = l.Repository!.RepositoryName })
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return DocumentGitOverlay.Empty;

        // Context tables only: a Feature reads its own projection, never the Workspace's.
        var statusTimes = await db.WorkspaceGitContextRepositoryStatuses
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value)
            .Where(WorkspaceGitContextRepositoryStatus.HasResultExpression)
            .Select(s => new { s.WorkspaceRepositoryId, s.WorkerScannedAt })
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId, s => s.WorkerScannedAt.UtcTicks, cancellationToken);

        var paths = await pathResolver.GetMemberPathsAsync(
            contextId, links.Select(l => l.WorkspaceRepositoryId).ToList(), cancellationToken);

        var repositories = new List<DocumentRepositoryRoot>(links.Count);
        foreach (var link in links)
        {
            if (!paths.TryGetValue(link.WorkspaceRepositoryId, out var path))
                continue;
            // A repository whose working tree is outside the context root (an external worktree) is not part of it.
            if (TryGetRelativePrefix(contextRoot, WorkerPath.Normalize(path)) is not { } prefix)
                continue;
            repositories.Add(new DocumentRepositoryRoot(
                link.WorkspaceRepositoryId,
                link.RepositoryId,
                link.RepositoryName ?? string.Empty,
                prefix,
                statusTimes.ContainsKey(link.WorkspaceRepositoryId)));
        }

        if (repositories.Count == 0)
            return DocumentGitOverlay.Empty;

        var known = repositories.Select(r => r.WorkspaceRepositoryId).ToList();
        // The extension filter runs in SQL (LIKE is case-insensitive for ASCII in SQLite), so a large change set
        // is never loaded to find its few documents. The exact check follows in memory.
        var rows = await db.WorkspaceGitContextChangeEntries
            .AsNoTracking()
            .Where(e => e.WorkspaceFeatureContextId == contextId.Value && known.Contains(e.WorkspaceRepositoryId))
            .Where(e =>
                EF.Functions.Like(e.Path, "%.md")
                || EF.Functions.Like(e.Path, "%.markdown")
                || EF.Functions.Like(e.Path, "%.mdown")
                || EF.Functions.Like(e.Path, "%.mkdn")
                || EF.Functions.Like(e.Path, "%.mkd")
                || EF.Functions.Like(e.Path, "%.mdwn")
                || EF.Functions.Like(e.Path, "%.mkdown")
                || EF.Functions.Like(e.Path, "%.mdtxt")
                || EF.Functions.Like(e.Path, "%.mdtext")
                || EF.Functions.Like(e.Path, "%.markdn")
                || EF.Functions.Like(e.Path, "%.mdc"))
            .Select(e => new { e.WorkspaceRepositoryId, e.Path, e.OriginalPath, e.IndexChange, e.WorktreeChange, e.IsConflicted, e.IsSubmodule })
            .ToListAsync(cancellationToken);

        var changes = rows
            .Where(e => !e.IsSubmodule && MarkdownFileExtensions.IsMarkdownPath(e.Path))
            .Select(e => new DocumentChange(e.WorkspaceRepositoryId, e.Path, e.OriginalPath, e.IndexChange, e.WorktreeChange, e.IsConflicted))
            .ToList();

        // Only the repositories below the context root: a scan of it does not see the files of the others.
        long? newestStatus = null;
        foreach (var id in known)
        {
            if (statusTimes.TryGetValue(id, out var ticks) && ticks > (newestStatus ?? 0))
                newestStatus = ticks;
        }

        return new DocumentGitOverlay(repositories, changes, newestStatus);
    }

    public async Task<DocumentDiffResult> GetDiffAsync(
        WorkspaceFeatureContextId contextId, int workspaceRepositoryId, string repositoryPath, bool staged, CancellationToken cancellationToken)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return new DocumentDiffResult(false, unavailable, null);

        string? repositoryName;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            repositoryName = await db.WorkspaceRepositories
                .AsNoTracking()
                .Where(l => l.WorkspaceRepositoryId == workspaceRepositoryId)
                .Select(l => l.Repository!.RepositoryName)
                .FirstOrDefaultAsync(cancellationToken);

            if (string.IsNullOrEmpty(repositoryName))
                return new DocumentDiffResult(false, "The repository of this document is no longer part of the Workspace.", null);
            if (await FeatureMembership.RefusalByLinkAsync(db, contextId, workspaceRepositoryId, cancellationToken) is { } refusal)
                return new DocumentDiffResult(false, refusal.Message, null);
        }

        var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        GitChangesDiffResult result;
        using (TerminalSinkContext.Suppress())
        {
            result = await gitChangesWorkerClient.GetDiffAsync(
                args.WorkspaceRoot, args.WorkspaceFolderName, repositoryName, args.WorkspaceRepositoryName,
                repositoryPath, staged ? GitDiffComparison.Staged : GitDiffComparison.Unstaged, cancellationToken);
        }

        return new DocumentDiffResult(result.Success && result.Diff != null, result.ErrorMessage, result.Diff);
    }

    public async Task<string?> RefreshGitStatusAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return unavailable;

        try
        {
            using (TerminalSinkContext.Suppress())
            {
                // A paused context is no error: the page shows a note, the stored state stays, and the end of the pause
                // asks for a scan.
                await gitChangesScanner.ScanWorkspaceAsync(workspaceId, contextId, cancellationToken, includeLineStats: true);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Git status refresh for the Documents page failed (workspace {WorkspaceId}, context {ContextId})", workspaceId, contextId.Value);
            return "Git status could not be refreshed. See logs for details.";
        }
    }

    public async Task<string?> GetImageTokenAsync(int workspaceRepositoryId, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var connector = await db.WorkspaceRepositories
                .AsNoTracking()
                .Where(l => l.WorkspaceRepositoryId == workspaceRepositoryId)
                .Select(l => l.Repository!.Connector)
                .FirstOrDefaultAsync(cancellationToken);
            return connector is { ConnectorType: ConnectorType.GitHub }
                ? ConnectorHelpers.UnprotectToken(connector.UserToken)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to resolve a GitHub token for document images");
            return null;
        }
    }

    /// <summary>
    /// The folder of <paramref name="path"/> relative to <paramref name="root"/> with <c>/</c> separators: empty when
    /// they are the same folder, null when the path is not at or below the root. Both paths have the Worker host's
    /// shape; a Windows-shaped pair is compared without regard to case.
    /// </summary>
    internal static string? TryGetRelativePrefix(string root, string path)
    {
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path))
            return null;
        var posix = WorkerPath.IsPosix(root);
        var comparison = posix ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(root, path, comparison))
            return string.Empty;
        var separator = posix ? '/' : '\\';
        var rootWithSeparator = root.EndsWith(separator) ? root : root + separator;
        return path.StartsWith(rootWithSeparator, comparison)
            ? path[rootWithSeparator.Length..].Replace('\\', '/')
            : null;
    }

    private static DocumentScanResult FailedScan(string outcome, string message) =>
        new(outcome, message, 0, 0, 0, 0, false, [], 0, 0);

    private sealed class CatalogRow
    {
        [JsonPropertyName("p")] public string? RelativePath { get; set; }

        [JsonPropertyName("t")] public long ModifiedUtcTicks { get; set; }
    }

    private sealed class CatalogPageResponse
    {
        public string? State { get; set; }
        public string? Message { get; set; }
        public List<CatalogRow> Rows { get; set; } = [];
        public string? NextAfter { get; set; }
        public long Generation { get; set; }
        public long? LastFullScanUtcTicks { get; set; }
        public bool LastScanWasPartial { get; set; }
    }

    private sealed class ScanResponse
    {
        public string? Outcome { get; set; }
        public string? Message { get; set; }
        public int DocumentCount { get; set; }
        public int Added { get; set; }
        public int Updated { get; set; }
        public int Removed { get; set; }
        public bool Rebuilt { get; set; }
        public List<string>? InaccessiblePrefixes { get; set; }
        public int InaccessibleCount { get; set; }
        public long DurationMilliseconds { get; set; }
    }

    private sealed class FileResponse
    {
        public string? State { get; set; }
        public string? Message { get; set; }
        public string? Content { get; set; }
        public string? ContentBase64 { get; set; }
        public string? ContentType { get; set; }
        public long? ModifiedUtcTicks { get; set; }
    }
}
