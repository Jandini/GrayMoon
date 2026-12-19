using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The dependencies view of <c>gm_workspace_status</c>: the dependency levels of a context and, for each named
/// repository, its impact (what it depends on directly, and every repository that depends on it, transitively). Package
/// ids with several producers create no edge in GrayMoon; they are listed so the graph is never read as complete when it
/// is not.
/// </summary>
public sealed class McpDependenciesView(WorkspaceProjectRepository projects, IDbContextFactory<AppDbContext> dbContextFactory)
{
    public async Task<CallToolResult> ReadAsync(McpContextRef context, IReadOnlyList<int>? repositoryIds, CancellationToken cancellationToken)
    {
        var workspaceId = context.Workspace.WorkspaceId;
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
        var unknownIds = (repositoryIds ?? []).Where(id => !names.ContainsKey(id)).ToList();
        if (unknownIds.Count > 0)
            return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments, $"Not in this context: {string.Join(", ", unknownIds)}.", new { repositoryIds = unknownIds });

        var impact = repositoryIds?.Distinct().Select(repositoryId =>
        {
            var dependsOn = graph.Edges.Where(e => e.DependentRepositoryId == repositoryId).Select(e => e.ReferencedRepositoryId).Distinct().OrderBy(id => id).ToList();
            var dependents = Downstream(graph.Edges, repositoryId);
            return new
            {
                repositoryId,
                name = names[repositoryId],
                dependsOn = dependsOn.Select(id => new { id, name = names.GetValueOrDefault(id) }),
                affected = dependents.Select(id => new { id, name = names.GetValueOrDefault(id) }),
                affectedCount = dependents.Count,
            };
        }).ToList();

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
