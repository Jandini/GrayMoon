using GrayMoon.App.Data;
using GrayMoon.App.Models;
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
/// In a Feature without every repository the levels are those of its members, and an impact also covers the others, each
/// marked. What leads to or from them is read from the main checkouts (<see cref="OutsideDependencies"/>).
/// </summary>
public sealed class McpDependenciesView(WorkspaceProjectRepository projects, McpContextReads reads, IDbContextFactory<AppDbContext> dbContextFactory)
{
    public async Task<CallToolResult> ReadAsync(McpContextRef context, IReadOnlyList<int>? repositoryIds, CancellationToken cancellationToken)
    {
        var workspaceId = context.Workspace.WorkspaceId;
        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        var graph = await projects.GetRepositoryDependencyGraphAsync(workspaceId, contextId, cancellationToken);
        var outside = context.IsWorkspace ? OutsideDependencies.None : await projects.GetOutsideDependenciesAsync(workspaceId, contextId, cancellationToken);
        var isScoped = outside.Repositories.Count > 0;
        var members = graph.Nodes.Select(n => n.RepositoryId).ToHashSet();
        var nonMembers = outside.Repositories.ToDictionary(r => r.RepositoryId, r => McpNonMember.Of(r.RepositoryId, r.Reason, r.LastError));
        var names = graph.Nodes.Select(n => (n.RepositoryId, Name: n.RepositoryName))
            .Concat(nonMembers.Values.Select(n => (RepositoryId: n.Id, n.Name)))
            .ToDictionary(n => n.RepositoryId, n => n.Name);
        IReadOnlyList<RepositoryDependencyEdge> edges = [.. graph.Edges, .. outside.Edges.Select(e => new RepositoryDependencyEdge(e.DependentRepositoryId, e.ReferencedRepositoryId))];
        var outsideKinds = outside.Edges.ToDictionary(e => (e.DependentRepositoryId, e.ReferencedRepositoryId), e => e.Kinds);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var levels = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == context.ContextId)
            .Select(s => new { s.WorkspaceRepository!.RepositoryId, s.DependencyLevel })
            .ToListAsync(cancellationToken);
        var ambiguous = await db.AmbiguousPackageReferences.AsNoTracking()
            // A package of two absent repositories is ambiguous in the main checkouts and unknown in the Feature.
            .Where(a => a.DependentProject!.WorkspaceId == workspaceId && (a.DependentProject.WorkspaceFeatureContextId == context.ContextId
                || (isScoped && db.WorkspaceFeatureContexts.Any(c =>
                    c.WorkspaceFeatureContextId == a.DependentProject.WorkspaceFeatureContextId && c.Kind == WorkspaceFeatureContextKind.Workspace))))
            .Select(a => a.PackageId)
            .Distinct()
            .OrderBy(p => p)
            .Take(20)
            .ToListAsync(cancellationToken);

        var levelGroups = levels
            .Where(l => members.Contains(l.RepositoryId))
            .GroupBy(l => l.DependencyLevel)
            .OrderBy(g => g.Key ?? int.MaxValue)
            .Select(g => new { level = g.Key, repositoryIds = g.Select(x => x.RepositoryId).OrderBy(id => id).ToList() })
            .ToList();
        var unknownIds = (repositoryIds ?? []).Where(id => !names.ContainsKey(id)).ToList();
        if (unknownIds.Count > 0)
            return await reads.RefuseMissingAsync(context, unknownIds, "", cancellationToken);

        var impact = repositoryIds?.Distinct().Select(repositoryId =>
        {
            var dependsOn = edges.Where(e => e.DependentRepositoryId == repositoryId).Select(e => e.ReferencedRepositoryId).Distinct().OrderBy(id => id).ToList();
            var affected = McpCutList<int>.Of(Downstream(edges, repositoryId), id => id);
            return new
            {
                repositoryId,
                name = names[repositoryId],
                member = MemberOf(repositoryId),
                state = StateOf(repositoryId),
                dependsOn = dependsOn.Select(id => Ref(id, outsideKinds.GetValueOrDefault((repositoryId, id)))),
                affectedCount = affected.Count,
                affected = affected.Shown.Select(id => Ref(id, null)),
                affectedMoreIds = affected.MoreIds,
            };
        }).ToList();

        var unread = McpCutList<McpNamedRepository>.Of([.. outside.Unread.Select(r => new McpNamedRepository(r.RepositoryId, r.Name))], r => r.Id);
        // Named in the impact already when the call asks about repositories.
        var gaps = McpFeatureGaps.Of(repositoryIds is null ? [.. nonMembers.Values] : []);
        return McpResult.Query(
            graph.Nodes.Count == 0 && !isScoped ? McpQueryState.EmptyScope : McpQueryState.Matches,
            ambiguous.Count == 0 && unread.Count == 0 ? McpCoverage.Complete : McpCoverage.Partial,
            new
            {
                contextId = context.ContextId,
                stateRevision = context.StateRevision,
                repositoryCount = graph.Nodes.Count,
                edgeCount = graph.Edges.Count,
                levels = levelGroups,
                impact,
                ambiguousPackages = ambiguous.Count == 0 ? null : ambiguous,
                absentCount = gaps.AbsentCount,
                absentRepositories = gaps.AbsentRepositories,
                absentMoreIds = gaps.AbsentMoreIds,
                unfinishedRepositories = gaps.UnfinishedRepositories,
                addAbsentWith = nonMembers.Values.Any(n => n.IsAbsent) ? McpNonMember.AddTool : null,
                edgesUnknownCount = unread.Count == 0 ? (int?)null : unread.Count,
                edgesUnknown = unread.Count == 0 ? null : unread.Shown,
                edgesUnknownMoreIds = unread.MoreIds,
                moreNote = McpCutList.NoteFor([gaps.AbsentMoreIds, unread.MoreIds, .. (impact ?? []).Select(i => i.affectedMoreIds)]),
                note = isScoped ? OutsideNote : null,
            });

        bool? MemberOf(int id) => isScoped ? members.Contains(id) : null;
        string? StateOf(int id) => nonMembers.GetValueOrDefault(id)?.State;
        RepositoryRef Ref(int id, IReadOnlyList<RepositoryDependencyCauseKind>? kinds) => new(id, names.GetValueOrDefault(id), MemberOf(id), StateOf(id), kinds);
    }

    private const string OutsideNote =
        "Dependencies to and from a repository that is not a member are those of the main checkouts. A reference that was added in this Feature is not among them.";

    /// <param name="Member">Null when every repository is a member.</param>
    /// <param name="State">What a repository that is no member is to the Feature.</param>
    /// <param name="Kinds">Why there is a dependency on or of a repository that is no member.</param>
    private sealed record RepositoryRef(int Id, string? Name, bool? Member, string? State, IReadOnlyList<RepositoryDependencyCauseKind>? Kinds);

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
