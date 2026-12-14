using GrayMoon.App.Data;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_changes_summary</c>: the uncommitted changes of a context. The ordinary answer is compact: per repository,
/// how many files are staged, changed and conflicted. <c>detail: files</c> lists the changed paths instead (staged and
/// worktree kind, conflict), grouped by repository and paged; they are the paths <c>gm_changes_stage</c> takes.
/// Both read the stored Git Changes projection; <c>refresh</c> reads the local Git status first, and a repository that
/// was never scanned is scanned before it is reported. Nothing here fetches. A repository without a scan is
/// "unknown", never clean, and a named repository is always accounted for: changed, clean, unknown, failed or not in
/// the context.
/// </summary>
public sealed class ChangesSummaryTool(
    McpWorkspaceAccess access, McpContextReads reads, McpLocalScan scan, IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 500;

    public McpToolDefinition Definition { get; } = new(
        "gm_changes_summary",
        "Changes",
        "What did I edit: the uncommitted changes of a whole context in one call, instead of git status each. Default: staged, changed and conflicted counts per repository. detail: files lists the changed files, paged. Stored state; refresh: true reads local Git first (no fetch), e.g. after editing. Unscanned repositories are unknown, never clean.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Enum("detail", "counts (default): counts per repository; files: each changed file with its staged and worktree state.", ["counts", "files"]),
            McpProperty.Boolean("refresh", "True to read local Git now (no fetch). Not with cursor."),
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for all of the context.", maxItems: 200),
            McpProperty.Integer("limit", $"detail files: most files to return (default {DefaultLimit}, at most {MaxLimit}).", minimum: 1, maximum: MaxLimit),
            McpProperty.String("cursor", "detail files: cursor from the previous page of the same query.", maxLength: 200)),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds")?.ToList();
        if (repositoryIds is { Count: 0 })
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it for every repository.");

        var files = call.Arguments.StringOrNull("detail") == "files";
        var refresh = call.Arguments.BoolOrNull("refresh") == true;
        if (!files && (call.Arguments.Has("limit") || call.Arguments.Has("cursor")))
        {
            return McpResult.Refused("DetailRequired", McpNextAction.FixArguments,
                "limit and cursor page the file list. Pass detail: \"files\" with them, or leave them out for the counts.");
        }

        if (refresh && call.Arguments.Has("cursor"))
        {
            return McpResult.Refused("RefreshWithCursor", McpNextAction.FixArguments,
                "refresh starts a new read, which no earlier cursor belongs to. Leave out cursor, or leave out refresh to continue paging.");
        }

        var rows = await reads.LoadAsync(context!, repositoryIds, cancellationToken);
        var notFound = repositoryIds?.Except(rows.Select(r => r.RepositoryId)).ToList() ?? [];
        // The file view names paths a caller goes on to stage, so a repository that is not in the context stops it.
        if (files && notFound.Count > 0)
        {
            return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments,
                $"Not in this context: {string.Join(", ", notFound)}.", new { repositoryIds = notFound });
        }

        var refreshed = false;
        if (refresh)
            refreshed = await scan.ScanAsync(context!, repositoryIds, cancellationToken);
        else if (rows.Where(r => r.Changes is null).Select(r => r.RepositoryId).ToList() is { Count: > 0 } never)
            refreshed = await scan.ScanAsync(context!, never, cancellationToken);
        if (refreshed)
        {
            // The scan moved the context's revision, so the context is read again with the rows.
            context = await access.GetContextAsync(context!.Workspace.WorkspaceId, context.ContextId, cancellationToken) ?? context;
            rows = await reads.LoadAsync(context, repositoryIds, cancellationToken);
        }

        var unknown = rows.Where(r => r.Changes is null).Select(r => new Named(r.RepositoryId, r.Name)).ToList();
        // Only a selection is told which of its repositories are clean: for a whole context that is every other one.
        var clean = repositoryIds is null
            ? null
            : rows.Where(r => r.Changes is { LastErrorCode: null } c && c.StagedCount + c.ChangedCount + c.ConflictCount == 0)
                .Select(r => new Named(r.RepositoryId, r.Name)).ToList();
        var source = refreshed ? "local_git" : "stored";
        return files
            ? await FilesAsync(call, context!, rows, repositoryIds, unknown, clean, source, cancellationToken)
            : Counts(context!, rows, unknown, clean, notFound, source);
    }

    private sealed record Named(int Id, string Name);

    private CallToolResult Counts(
        McpContextRef context, IReadOnlyList<McpRepositoryRow> rows, List<Named> unknown, List<Named>? clean, List<int> notFound, string source)
    {
        var failed = rows.Where(r => r.Changes?.LastErrorCode is not null)
            .Select(r => new { id = r.RepositoryId, name = r.Name, error = r.Changes!.LastErrorMessage ?? r.Changes.LastErrorCode })
            .ToList();
        var changed = rows
            .Where(r => r.Changes is { } c && c.LastErrorCode is null && c.StagedCount + c.ChangedCount + c.ConflictCount > 0)
            .Select(r => new
            {
                id = r.RepositoryId,
                name = r.Name,
                staged = r.Changes!.StagedCount,
                changed = r.Changes.ChangedCount,
                conflicts = r.Changes.ConflictCount,
            })
            .ToList();
        var scanned = rows.Where(r => r.Changes is not null).Select(r => r.Changes!.WorkerScannedAt).ToList();

        var coverage = unknown.Count == 0 && failed.Count == 0 ? McpCoverage.Complete : McpCoverage.Partial;
        var state = rows.Count == 0 ? McpQueryState.EmptyScope : changed.Count > 0 ? McpQueryState.Matches
            : coverage == McpCoverage.Complete ? McpQueryState.NoMatch : McpQueryState.Incomplete;
        return McpResult.Query(state, coverage, new
        {
            contextId = context.ContextId,
            stateRevision = context.StateRevision,
            scopeCount = rows.Count,
            // Local Git state only. The oldest read among the repositories: everything listed is at least this fresh.
            source,
            oldestScanAt = scanned.Count == 0 ? (DateTimeOffset?)null : scanned.Min(),
            repositories = changed,
            clean = clean is { Count: > 0 } ? clean : null,
            unknown = unknown.Count == 0 ? null : unknown,
            failed = failed.Count == 0 ? null : failed,
            notFound = notFound.Count == 0 ? null : notFound,
            nextAction = unknown.Count == 0 ? null : scan.UnavailableHint,
        });
    }

    private async Task<CallToolResult> FilesAsync(
        McpToolCall call, McpContextRef context, IReadOnlyList<McpRepositoryRow> rows, List<int>? repositoryIds, List<Named> unknown,
        List<Named>? clean, string source, CancellationToken cancellationToken)
    {
        var known = rows.Where(r => r.Changes is not null).OrderBy(r => r.WorkspaceRepositoryId).ToList();
        if (known.Count == 0 && unknown.Count > 0)
        {
            return McpResult.Query(McpQueryState.NotReady, McpCoverage.Unknown,
                new { contextId = context.ContextId, reason = "NotScanned", unknown, nextAction = scan.UnavailableHint });
        }

        var limit = call.Arguments.IntOrNull("limit") ?? DefaultLimit;
        // Bound to the context, the selection and the revision: a cursor of another one of them is refused.
        var scope = $"changes:{context.ContextId}:{(repositoryIds is null ? "all" : string.Join(",", repositoryIds.Order()))}:{context.StateRevision}";
        if (McpToolArguments.DecodeCursor(call.Arguments.StringOrNull("cursor"), scope) is not int offset)
            return McpToolArguments.StaleCursor();

        var linkIds = known.Select(r => r.WorkspaceRepositoryId).ToList();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var entries = db.WorkspaceGitContextChangeEntries.AsNoTracking()
            .Where(e => e.WorkspaceFeatureContextId == context.ContextId && linkIds.Contains(e.WorkspaceRepositoryId));
        var total = await entries.CountAsync(cancellationToken);
        var page = await entries
            .OrderBy(e => e.WorkspaceRepositoryId)
            .ThenBy(e => e.Path)
            .Skip(offset)
            .Take(limit)
            .Select(e => new { e.WorkspaceRepositoryId, e.Path, e.OriginalPath, e.IndexChange, e.WorktreeChange, e.IsTracked, e.IsConflicted })
            .ToListAsync(cancellationToken);
        var next = offset + page.Count < total ? McpToolArguments.EncodeCursor(scope, offset + page.Count) : null;

        var complete = unknown.Count == 0 && known.All(r => r.Changes!.LastErrorCode is null);
        return McpResult.Query(
            total == 0 ? (complete ? McpQueryState.NoMatch : McpQueryState.Incomplete) : McpQueryState.Matches,
            complete ? McpCoverage.Complete : McpCoverage.Partial,
            new
            {
                contextId = context.ContextId,
                stateRevision = context.StateRevision,
                source,
                total,
                repositories = page.GroupBy(e => e.WorkspaceRepositoryId).Select(g =>
                {
                    var row = known.First(r => r.WorkspaceRepositoryId == g.Key);
                    return new
                    {
                        repositoryId = row.RepositoryId,
                        name = row.Name,
                        scannedAt = row.Changes!.WorkerScannedAt,
                        error = row.Changes.LastErrorMessage ?? row.Changes.LastErrorCode,
                        files = g.Select(e => new
                        {
                            path = e.Path,
                            from = e.OriginalPath,
                            staged = Kind(e.IndexChange),
                            worktree = Kind(e.WorktreeChange),
                            untracked = e.IsTracked ? (bool?)null : true,
                            conflicted = e.IsConflicted ? true : (bool?)null,
                        }),
                    };
                }),
                clean = clean is { Count: > 0 } ? clean : null,
                unknown = unknown.Count == 0 ? null : unknown,
                nextCursor = next,
            });
    }

    private static string? Kind(GitChangeKind kind) =>
        kind == GitChangeKind.None ? null : kind.ToString().ToLowerInvariant();
}

/// <summary>
/// <c>gm_documents_search</c>: searches the markdown catalog of a context root by file name or folder. Reads the stored
/// catalog only; it never scans. A catalog that is missing or was built from a partial scan is reported as such.
/// </summary>
public sealed class DocumentsSearchTool(McpWorkspaceAccess access, IWorkspaceDocumentsOperations documents) : IMcpTool
{
    private const int DefaultLimit = 20;
    private const int MaxLimit = 100;

    public McpToolDefinition Definition { get; } = new(
        "gm_documents_search",
        "Search documents",
        "Search the markdown files of a context root by name or folder (case-insensitive substring of the relative path). Reads the stored catalog; never scans the disk.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.String("query", "Part of the file name or folder path. Omit to list the newest documents.", maxLength: 200),
            McpToolArguments.Limit(DefaultLimit, MaxLimit)),
        McpCapabilities.Read,
        ReadOnly: true,
        Deferred: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var catalog = await documents.ReadCatalogAsync(new WorkspaceFeatureContextId(context!.ContextId), cancellationToken);
        if (!catalog.IsReady)
            return McpDocumentStates.NotReady(context.ContextId, catalog.State, catalog.Message);

        var query = call.Arguments.StringOrNull("query")?.Trim();
        var limit = call.Arguments.IntOrNull("limit") ?? DefaultLimit;
        var matches = string.IsNullOrEmpty(query)
            ? catalog.Entries.OrderByDescending(e => e.ModifiedUtcTicks).ToList()
            : catalog.Entries
                .Where(e => e.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => FileName(e.RelativePath).Contains(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(e => e.RelativePath.Length)
                .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

        var coverage = catalog.LastScanWasPartial ? McpCoverage.Partial : McpCoverage.Complete;
        var state = catalog.Entries.Count == 0 ? McpQueryState.EmptyScope
            : matches.Count > 0 ? McpQueryState.Matches
            : coverage == McpCoverage.Complete ? McpQueryState.NoMatch : McpQueryState.Incomplete;
        return McpResult.Query(state, coverage, new
        {
            contextId = context.ContextId,
            scopeCount = catalog.Entries.Count,
            matchCount = matches.Count,
            documents = matches.Take(limit).Select(e => new { path = e.RelativePath, modifiedAt = new DateTime(e.ModifiedUtcTicks, DateTimeKind.Utc) }),
            scannedAt = catalog.LastFullScanUtcTicks is long t ? new DateTime(t, DateTimeKind.Utc) : (DateTime?)null,
            partialScan = catalog.LastScanWasPartial ? true : (bool?)null,
        });
    }

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];
}

/// <summary>
/// <c>gm_documents_read</c>: reads one markdown file of a context root. The path must be an entry of the stored catalog,
/// so this never reads an arbitrary file; the Worker validates it again.
/// </summary>
public sealed class DocumentsReadTool(McpWorkspaceAccess access, IWorkspaceDocumentsOperations documents) : IMcpTool
{
    private const int MaxCharacters = 200_000;

    public McpToolDefinition Definition { get; } = new(
        "gm_documents_read",
        "Read document",
        "Read one markdown document of a context root by the path gm_documents_search returned. Only catalogued documents can be read. Long documents are cut at 200000 characters.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.String("path", "Relative path exactly as gm_documents_search returned it.", required: true, maxLength: 1024)),
        McpCapabilities.Read,
        ReadOnly: true,
        Deferred: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var contextId = new WorkspaceFeatureContextId(context!.ContextId);
        var catalog = await documents.ReadCatalogAsync(contextId, cancellationToken);
        if (!catalog.IsReady)
            return McpDocumentStates.NotReady(context.ContextId, catalog.State, catalog.Message);

        var path = call.Arguments.StringOrNull("path")!;
        var entry = catalog.Entries.FirstOrDefault(e => string.Equals(e.RelativePath, path, StringComparison.Ordinal));
        if (entry is null)
        {
            return McpResult.Refused("DocumentNotInCatalog", McpNextAction.RefineQuery,
                "That path is not a document of this context. Use a path gm_documents_search returned.");
        }

        var file = await documents.ReadFileAsync(contextId, entry.RelativePath, asImage: false, cancellationToken);
        if (file.IsMissing)
            return McpResult.Refused("DocumentMissing", McpNextAction.RefineQuery, "The document is no longer on disk.");
        if (!file.IsOk)
            return McpDocumentStates.NotReady(context.ContextId, file.State, file.Message);

        var content = file.Content ?? string.Empty;
        var truncated = content.Length > MaxCharacters;
        return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new
        {
            contextId = context.ContextId,
            path = entry.RelativePath,
            modifiedAt = file.ModifiedUtcTicks is long t ? new DateTime(t, DateTimeKind.Utc) : (DateTime?)null,
            length = content.Length,
            truncated = truncated ? true : (bool?)null,
            content = truncated ? content[..MaxCharacters] : content,
        });
    }
}

/// <summary>How a documents state the Worker returned becomes a query result.</summary>
internal static class McpDocumentStates
{
    public static CallToolResult NotReady(int contextId, string state, string? message)
    {
        var (queryState, reason, next) = state switch
        {
            DocumentStates.Missing => (McpQueryState.NotReady, "CatalogNotBuilt", "ask_user_to_open_documents"),
            DocumentStates.Unavailable => (McpQueryState.Unavailable, "WorkerUnavailable", "start_worker"),
            DocumentStates.Busy => (McpQueryState.NotReady, "Busy", "wait"),
            DocumentStates.RemovalInProgress => (McpQueryState.Unavailable, "ContextBeingRemoved", "list_contexts"),
            DocumentStates.RootMissing => (McpQueryState.Unavailable, "ContextFolderMissing", "ask_user"),
            _ => (McpQueryState.Unavailable, "DocumentsFailed", "ask_user"),
        };
        return McpResult.Query(queryState, McpCoverage.Unknown, new { contextId, reason, message, nextAction = next });
    }
}
