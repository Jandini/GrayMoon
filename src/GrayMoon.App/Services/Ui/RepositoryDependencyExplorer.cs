using GrayMoon.App.Models;

namespace GrayMoon.App.Services.Ui;

/// <summary>A dependency that is reached only through others, and the direct dependencies that lead to it.</summary>
public sealed record IndirectDependency(RepositoryDependencyNode Node, IReadOnlyList<RepositoryDependencyNode> Through);

/// <summary>One band of the Levels view.</summary>
public sealed record DependencyLevelBand(string Title, IReadOnlyList<RepositoryDependencyNode> Nodes);

/// <summary>
/// Answers the Dependencies page's questions from one loaded repository graph: direct neighbours, what is reached through
/// others and why, and the level bands. It always covers the whole graph; what a view hides never changes an answer.
/// Edges to a repository without a node, and a repository's edge to itself, are ignored.
/// </summary>
public sealed class RepositoryDependencyExplorer
{
    private readonly Dictionary<int, RepositoryDependencyNode> _nodes;
    private readonly ILookup<int, int> _dependsOn;
    private readonly ILookup<int, int> _usedBy;

    public RepositoryDependencyExplorer(RepositoryDependencyGraph graph)
    {
        _nodes = graph.Nodes.ToDictionary(n => n.RepositoryId);
        Nodes = Sorted(_nodes.Keys);
        Edges = graph.Edges
            .Where(e => e.DependentRepositoryId != e.ReferencedRepositoryId)
            .Where(e => _nodes.ContainsKey(e.DependentRepositoryId) && _nodes.ContainsKey(e.ReferencedRepositoryId))
            .Distinct()
            .ToList();
        _dependsOn = Edges.ToLookup(e => e.DependentRepositoryId, e => e.ReferencedRepositoryId);
        _usedBy = Edges.ToLookup(e => e.ReferencedRepositoryId, e => e.DependentRepositoryId);
        Levels = Nodes
            .Where(n => !n.IsWorkspaceRepository && n.DependencyLevel.HasValue)
            .Select(n => n.DependencyLevel!.Value)
            .Distinct()
            .Order()
            .ToList();
    }

    /// <summary>Every repository, by name.</summary>
    public IReadOnlyList<RepositoryDependencyNode> Nodes { get; }

    public IReadOnlyList<RepositoryDependencyEdge> Edges { get; }

    /// <summary>The levels that have repositories, lowest first. The Workspace repository has a band of its own instead.</summary>
    public IReadOnlyList<int> Levels { get; }

    public RepositoryDependencyNode? Find(int repositoryId) => _nodes.GetValueOrDefault(repositoryId);

    public IReadOnlyList<RepositoryDependencyNode> DependsOn(int repositoryId) => Sorted(_dependsOn[repositoryId]);

    public IReadOnlyList<RepositoryDependencyNode> UsedBy(int repositoryId) => Sorted(_usedBy[repositoryId]);

    /// <summary>How many repositories use this one, directly or through others.</summary>
    public int CountAllUsedBy(int repositoryId) => Reach(_usedBy, repositoryId, repositoryId).Count;

    /// <summary>How many repositories this one uses, directly or through others.</summary>
    public int CountAllDependsOn(int repositoryId) => Reach(_dependsOn, repositoryId, repositoryId).Count;

    /// <summary>
    /// What the repository depends on only through others, each with every direct dependency that leads to it: all of those
    /// must go before the indirect one does. A route that comes back through the repository itself does not count.
    /// </summary>
    public IReadOnlyList<IndirectDependency> IndirectDependencies(int repositoryId)
    {
        var direct = DependsOn(repositoryId);
        var directIds = direct.Select(n => n.RepositoryId).ToHashSet();
        var through = new Dictionary<int, List<RepositoryDependencyNode>>();
        foreach (var dependency in direct)
        {
            foreach (var id in Reach(_dependsOn, dependency.RepositoryId, repositoryId))
            {
                if (directIds.Contains(id)) continue;
                if (!through.TryGetValue(id, out var routes))
                    through[id] = routes = [];
                routes.Add(dependency);
            }
        }

        return Sorted(through.Keys).Select(n => new IndirectDependency(n, through[n.RepositoryId])).ToList();
    }

    /// <summary>The repositories of one level with what they reference directly. Null means every repository.</summary>
    public IReadOnlySet<int> ScopeToLevel(int? level)
    {
        if (level is null)
            return _nodes.Keys.ToHashSet();
        var atLevel = Nodes.Where(n => !n.IsWorkspaceRepository && n.DependencyLevel == level).Select(n => n.RepositoryId).ToList();
        return atLevel.Concat(atLevel.SelectMany(id => _dependsOn[id])).ToHashSet();
    }

    /// <summary>The Workspace repository, then levels from the highest down, then repositories without a level.</summary>
    public IReadOnlyList<DependencyLevelBand> Bands(IReadOnlySet<int> scope)
    {
        var visible = Nodes.Where(n => scope.Contains(n.RepositoryId)).ToList();
        var bands = new List<DependencyLevelBand>();
        var workspace = visible.Where(n => n.IsWorkspaceRepository).ToList();
        if (workspace.Count > 0)
            bands.Add(new DependencyLevelBand("Workspace", workspace));
        bands.AddRange(visible
            .Where(n => !n.IsWorkspaceRepository)
            .GroupBy(n => n.DependencyLevel)
            .OrderByDescending(g => g.Key ?? int.MinValue)
            .Select(g => new DependencyLevelBand(g.Key is { } level ? $"Level {level}" : "No level", g.ToList())));
        return bands;
    }

    private List<RepositoryDependencyNode> Sorted(IEnumerable<int> ids)
        => ids.Select(id => _nodes[id])
            .OrderBy(n => n.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.RepositoryId)
            .ToList();

    /// <summary>Everything reachable from <paramref name="start"/>, without it and without passing <paramref name="excluded"/>.</summary>
    private static HashSet<int> Reach(ILookup<int, int> next, int start, int excluded)
    {
        var seen = new HashSet<int> { start, excluded };
        var queue = new Queue<int>([start]);
        while (queue.Count > 0)
        {
            foreach (var id in next[queue.Dequeue()])
            {
                if (seen.Add(id))
                    queue.Enqueue(id);
            }
        }

        seen.Remove(start);
        seen.Remove(excluded);
        return seen;
    }
}
