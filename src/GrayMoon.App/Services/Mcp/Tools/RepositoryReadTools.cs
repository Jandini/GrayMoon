using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_workspace_dependencies</c>: the dependency levels of a context, or the impact of one repository (what it depends
/// on directly, and every repository that depends on it, transitively). Package ids with several producers create no
/// edge in GrayMoon; they are listed so the graph is never read as complete when it is not.
/// </summary>
public sealed class WorkspaceDependenciesTool(
    McpWorkspaceAccess access,
    WorkspaceProjectRepository projects,
    IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    private const int MaxEdges = 200;

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_dependencies",
        "Workspace dependencies",
        "Which repositories depend on which: the dependency levels of a context; with repositoryId, what it depends on and every repository downstream of it (transitively). includeEdges lists edges (capped at 200).",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Integer("repositoryId", "Repository to report the impact of."),
            McpProperty.Boolean("includeEdges", "Also list the dependency edges (dependent -> referenced).")),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var workspaceId = context!.Workspace.WorkspaceId;
        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        var graph = await projects.GetRepositoryDependencyGraphAsync(workspaceId, contextId, cancellationToken);
        var names = graph.Nodes.ToDictionary(n => n.RepositoryId, n => n.RepositoryName);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var levels = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == context.ContextId)
            .Select(s => new { s.WorkspaceRepository!.RepositoryId, s.DependencyLevel })
            .ToListAsync(cancellationToken);
        var ambiguous = await db.AmbiguousPackageReferences.AsNoTracking()
            .Where(a => a.DependentProject!.WorkspaceId == workspaceId && a.DependentProject.WorkspaceFeatureContextId == context.ContextId)
            .Select(a => a.PackageId)
            .Distinct()
            .OrderBy(p => p)
            .Take(20)
            .ToListAsync(cancellationToken);

        var levelGroups = levels
            .Where(l => names.ContainsKey(l.RepositoryId))
            .GroupBy(l => l.DependencyLevel)
            .OrderBy(g => g.Key ?? int.MaxValue)
            .Select(g => new { level = g.Key, repositoryIds = g.Select(x => x.RepositoryId).OrderBy(id => id).ToList() })
            .ToList();
        var edges = call.Arguments.BoolOrNull("includeEdges") == true
            ? graph.Edges.Take(MaxEdges).Select(e => new[] { e.DependentRepositoryId, e.ReferencedRepositoryId }).ToList()
            : null;

        object? impact = null;
        if (call.Arguments.IntOrNull("repositoryId") is int repositoryId)
        {
            if (!names.ContainsKey(repositoryId))
                return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments, $"Repository {repositoryId} is not in this context.");

            var dependsOn = graph.Edges.Where(e => e.DependentRepositoryId == repositoryId).Select(e => e.ReferencedRepositoryId).Distinct().OrderBy(id => id).ToList();
            var dependents = Downstream(graph.Edges, repositoryId);
            impact = new
            {
                repositoryId,
                name = names[repositoryId],
                dependsOn = dependsOn.Select(id => new { id, name = names.GetValueOrDefault(id) }),
                affected = dependents.Select(id => new { id, name = names.GetValueOrDefault(id) }),
                affectedCount = dependents.Count,
            };
        }

        return McpResult.Query(
            graph.Nodes.Count == 0 ? McpQueryState.EmptyScope : McpQueryState.Matches,
            ambiguous.Count == 0 ? McpCoverage.Complete : McpCoverage.Partial,
            new
            {
                contextId = context.ContextId,
                stateRevision = context.StateRevision,
                repositoryCount = graph.Nodes.Count,
                edgeCount = graph.Edges.Count,
                levels = levelGroups,
                impact,
                edges,
                edgesTruncated = edges is not null && graph.Edges.Count > MaxEdges ? true : (bool?)null,
                ambiguousPackages = ambiguous.Count == 0 ? null : ambiguous,
            });
    }

    /// <summary>Every repository that depends on <paramref name="repositoryId"/>, directly or through others, in breadth-first order.</summary>
    internal static IReadOnlyList<int> Downstream(IReadOnlyList<Models.RepositoryDependencyEdge> edges, int repositoryId)
    {
        var dependentsOf = edges.ToLookup(e => e.ReferencedRepositoryId, e => e.DependentRepositoryId);
        var seen = new HashSet<int> { repositoryId };
        var order = new List<int>();
        var queue = new Queue<int>([repositoryId]);
        while (queue.Count > 0)
        {
            foreach (var dependent in dependentsOf[queue.Dequeue()])
            {
                if (seen.Add(dependent))
                {
                    order.Add(dependent);
                    queue.Enqueue(dependent);
                }
            }
        }

        return order;
    }
}
