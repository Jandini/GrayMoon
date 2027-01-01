using GrayMoon.App.Data;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The files view of <c>gm_workspace_status</c>: the changed files of a context (staged and worktree kind, conflict),
/// grouped by repository and paged. It reads the stored Git Changes projection; <c>refresh</c> reads the local Git status
/// first, and a repository that was never scanned is scanned before it is reported. Nothing here fetches. A repository
/// without a scan and one whose last read failed are "unknown", never clean, and a named repository is always accounted for.
/// </summary>
public sealed class McpFilesView(
    McpWorkspaceAccess access, McpContextReads reads, McpLocalScan scan, IDbContextFactory<AppDbContext> dbContextFactory)
{
    private const int DefaultLimit = 100;

    /// <param name="Error">Why the last read failed; null, and not in the answer, when there was none.</param>
    private sealed record Named(int Id, string Name, string? Error = null);

    public async Task<CallToolResult> ReadAsync(McpToolCall call, McpContextRef context, List<int>? repositoryIds, CancellationToken cancellationToken)
    {
        var rows = await reads.LoadAsync(context, repositoryIds, cancellationToken);
        // The view names paths a caller goes on to work with, so a repository that is not in the context stops it.
        var notFound = repositoryIds?.Except(rows.Select(r => r.RepositoryId)).ToList() ?? [];
        if (notFound.Count > 0)
            return await reads.RefuseMissingAsync(context, notFound, "", cancellationToken);

        var refreshed = false;
        if (call.Arguments.BoolOrNull("refresh") == true)
            refreshed = await scan.ScanAsync(context, repositoryIds, cancellationToken);
        else if (rows.Where(McpContextReads.IsNeverScanned).Select(r => r.RepositoryId).ToList() is { Count: > 0 } never)
            refreshed = await scan.ScanAsync(context, never, cancellationToken);
        if (refreshed)
        {
            // The scan moved the context's revision, so the context is read again with the rows.
            context = await access.GetContextAsync(context.Workspace.WorkspaceId, context.ContextId, cancellationToken) ?? context;
            rows = await reads.LoadAsync(context, repositoryIds, cancellationToken);
        }

        // Also one with files from its last good read: it can be clean there, or its files on another page, and then nothing else names it.
        var unknownRows = rows.Where(McpContextReads.IsUnknown).ToList();
        var unknown = unknownRows
            .Select(r => new Named(r.RepositoryId, r.Name, r.Changes?.LastErrorMessage ?? r.Changes?.LastErrorCode)).ToList();
        // Only a selection is told which of its repositories are clean: for a whole context that is every other one.
        var clean = repositoryIds is null
            ? null
            : rows.Except(unknownRows).Where(r => r.Changes is { } c && c.StagedCount + c.ChangedCount + c.ConflictCount == 0)
                .Select(r => new Named(r.RepositoryId, r.Name)).ToList();
        // Local Git state only: read now, or the stored copy.
        var source = refreshed ? "local_git" : "stored";
        var known = rows.Where(r => !McpContextReads.IsNeverScanned(r)).OrderBy(r => r.WorkspaceRepositoryId).ToList();
        if (known.Count == 0 && unknown.Count > 0)
        {
            return McpResult.Query(McpQueryState.NotReady, McpCoverage.Unknown,
                new { contextId = context.ContextId, reason = unknown.All(r => r.Error is not null) ? "ReadFailed" : "NotScanned", unknown, nextAction = scan.HintFor(unknownRows) });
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

        var complete = unknown.Count == 0;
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
