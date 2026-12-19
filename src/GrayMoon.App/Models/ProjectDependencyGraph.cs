namespace GrayMoon.App.Models;

/// <summary>Graph for Cytoscape or similar: nodes (projects) and edges (dependencies). Edge source = dependent, target = referenced (dependent depends on referenced).</summary>
public sealed record ProjectDependencyGraph(
    IReadOnlyList<ProjectDependencyNode> Nodes,
    IReadOnlyList<ProjectDependencyEdge> Edges)
{
    /// <summary>
    /// The projects of one repository with their direct neighbours in other repositories, and only the edges that
    /// touch that repository. Empty when the repository has no projects. Matched by id: names are not unique.
    /// </summary>
    public ProjectDependencyGraph ForRepository(int repositoryId)
    {
        var own = Nodes.Where(n => n.RepositoryId == repositoryId).Select(n => n.ProjectId).ToHashSet();
        var known = Nodes.Select(n => n.ProjectId).ToHashSet();
        var edges = Edges
            .Where(e => own.Contains(e.DependentProjectId) || own.Contains(e.ReferencedProjectId))
            .Where(e => known.Contains(e.DependentProjectId) && known.Contains(e.ReferencedProjectId))
            .ToList();
        var ids = own.Concat(edges.SelectMany(e => new[] { e.DependentProjectId, e.ReferencedProjectId })).ToHashSet();
        return new ProjectDependencyGraph(Nodes.Where(n => ids.Contains(n.ProjectId)).ToList(), edges);
    }
}

/// <summary>Node for dependency graph (e.g. Cytoscape element with id, label).</summary>
public sealed record ProjectDependencyNode(
    int ProjectId,
    string Label,
    string? PackageId,
    string ProjectName,
    int RepositoryId,
    string RepositoryName,
    ProjectType ProjectType);

/// <summary>Edge for dependency graph: DependentProjectId -> ReferencedProjectId (dependent depends on referenced).</summary>
public sealed record ProjectDependencyEdge(
    int DependentProjectId,
    int ReferencedProjectId);
