using GrayMoon.App.Data;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary><c>gm_changes_summary</c>: per repository, how many files are staged, changed and conflicted, from the stored Git Changes projection.</summary>
public sealed class ChangesSummaryTool(McpWorkspaceAccess access, McpContextReads reads) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_changes_summary",
        "Changes summary",
        "Uncommitted changes per repository of a context (staged, changed, conflicted counts) from the stored Git status. Repositories never scanned are reported as unknown, not clean.",
        McpSchema.Object(McpToolArguments.WorkspaceId, McpToolArguments.ContextId),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var rows = await reads.LoadAsync(context!, null, cancellationToken);
        var unknown = rows.Where(r => r.Changes is null).Select(r => new { id = r.RepositoryId, name = r.Name }).ToList();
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

        var coverage = unknown.Count == 0 && failed.Count == 0 ? McpCoverage.Complete : McpCoverage.Partial;
        var state = rows.Count == 0 ? McpQueryState.EmptyScope : changed.Count > 0 ? McpQueryState.Matches
            : coverage == McpCoverage.Complete ? McpQueryState.NoMatch : McpQueryState.Incomplete;
        return McpResult.Query(state, coverage, new
        {
            contextId = context!.ContextId,
            stateRevision = context.StateRevision,
            scopeCount = rows.Count,
            repositories = changed,
            unknown = unknown.Count == 0 ? null : unknown,
            failed = failed.Count == 0 ? null : failed,
        });
    }
}

/// <summary><c>gm_changes_details</c>: the changed paths of one repository of a context, paged, from the stored projection.</summary>
public sealed class ChangesDetailsTool(McpWorkspaceAccess access, McpContextReads reads, IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 500;

    public McpToolDefinition Definition { get; } = new(
        "gm_changes_details",
        "Changes details",
        "Changed files of one repository of a context (path, staged and worktree change kind, conflict), from the stored Git status, paged.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Integer("repositoryId", "Repository id.", required: true),
            McpToolArguments.Limit(DefaultLimit, MaxLimit),
            McpToolArguments.Cursor),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var repositoryId = call.Arguments.Int("repositoryId");
        var row = (await reads.LoadAsync(context!, [repositoryId], cancellationToken)).FirstOrDefault();
        if (row is null)
            return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments, $"Repository {repositoryId} is not in this context.");
        if (row.Changes is null)
        {
            return McpResult.Query(McpQueryState.NotReady, McpCoverage.Unknown,
                new { contextId = context!.ContextId, repositoryId, reason = "NotScanned", nextAction = "ask_user_to_open_changes" });
        }

        var limit = call.Arguments.IntOrNull("limit") ?? DefaultLimit;
        var scope = $"changes:{context!.ContextId}:{repositoryId}:{context.StateRevision}";
        if (McpToolArguments.DecodeCursor(call.Arguments.StringOrNull("cursor"), scope) is not int offset)
            return McpToolArguments.StaleCursor();

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var entries = db.WorkspaceGitContextChangeEntries.AsNoTracking()
            .Where(e => e.WorkspaceFeatureContextId == context.ContextId && e.WorkspaceRepositoryId == row.WorkspaceRepositoryId);
        var total = await entries.CountAsync(cancellationToken);
        var page = await entries
            .OrderBy(e => e.Path)
            .Skip(offset)
            .Take(limit)
            .Select(e => new { e.Path, e.OriginalPath, e.IndexChange, e.WorktreeChange, e.IsTracked, e.IsConflicted })
            .ToListAsync(cancellationToken);
        var next = offset + page.Count < total ? McpToolArguments.EncodeCursor(scope, offset + page.Count) : null;

        return McpResult.Query(
            total == 0 ? McpQueryState.NoMatch : McpQueryState.Matches,
            row.Changes.LastErrorCode is null ? McpCoverage.Complete : McpCoverage.Partial,
            new
            {
                contextId = context.ContextId,
                stateRevision = context.StateRevision,
                repositoryId,
                name = row.Name,
                scannedAt = row.Changes.WorkerScannedAt,
                total,
                files = page.Select(e => new
                {
                    path = e.Path,
                    from = e.OriginalPath,
                    staged = Kind(e.IndexChange),
                    worktree = Kind(e.WorktreeChange),
                    untracked = e.IsTracked ? (bool?)null : true,
                    conflicted = e.IsConflicted ? true : (bool?)null,
                }),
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
        ReadOnly: true);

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
        ReadOnly: true);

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
            DocumentStates.RemovalInProgress => (McpQueryState.Unavailable, "ContextBeingRemoved", "list_features"),
            DocumentStates.RootMissing => (McpQueryState.Unavailable, "ContextFolderMissing", "ask_user"),
            _ => (McpQueryState.Unavailable, "DocumentsFailed", "ask_user"),
        };
        return McpResult.Query(queryState, McpCoverage.Unknown, new { contextId, reason, message, nextAction = next });
    }
}
