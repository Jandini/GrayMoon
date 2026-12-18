using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_workspace_list</c>: the Workspaces open to agents, with the special Workspace context id, the repository
/// count and the Feature count. Counts are aggregates; no repository row is loaded.
/// </summary>
public sealed class WorkspaceListTool(McpWorkspaceAccess access, IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_list",
        "List workspaces",
        "The workspaces open to AI agents (ids, counts, main context id) and what this client may do. Needed only without .graymoon/context.json.",
        McpSchema.Empty,
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var workspaces = await access.ListAsync(cancellationToken);
        var ids = workspaces.Select(w => w.WorkspaceId).ToList();

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var repositoryCounts = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => ids.Contains(l.WorkspaceId))
            .GroupBy(l => l.WorkspaceId)
            .Select(g => new { WorkspaceId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.WorkspaceId, x => x.Count, cancellationToken);
        var contexts = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => ids.Contains(c.WorkspaceId))
            .Select(c => new { c.WorkspaceId, c.WorkspaceFeatureContextId, c.Kind })
            .ToListAsync(cancellationToken);

        var items = workspaces.Select(w => new Item(
            w.WorkspaceId,
            w.Name,
            w.IsDefault ? true : null,
            repositoryCounts.GetValueOrDefault(w.WorkspaceId),
            contexts.FirstOrDefault(c => c.WorkspaceId == w.WorkspaceId && c.Kind == WorkspaceFeatureContextKind.Workspace)?.WorkspaceFeatureContextId,
            contexts.Count(c => c.WorkspaceId == w.WorkspaceId && c.Kind == WorkspaceFeatureContextKind.Feature)))
            .ToList();

        return McpResult.Query(
            items.Count == 0 ? McpQueryState.EmptyScope : McpQueryState.Matches,
            McpCoverage.Complete,
            new Payload(items.Count, items, McpAccessInfo.Of(call.Caller)));
    }

    private sealed record Payload(int Count, IReadOnlyList<Item> Workspaces, McpAccessInfo Access);

    private sealed record Item(int Id, string Name, bool? IsDefault, int RepositoryCount, int? WorkspaceContextId, int FeatureCount);
}
