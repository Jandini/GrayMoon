namespace GrayMoon.App.Models;

/// <summary>Repository-level dependency graph for Cytoscape. Edge: dependent repo → referenced repo.</summary>
public sealed record RepositoryDependencyGraph(
    IReadOnlyList<RepositoryDependencyNode> Nodes,
    IReadOnlyList<RepositoryDependencyEdge> Edges);

/// <summary>
/// Node for repository dependency graph. <paramref name="DependencyLevel"/> is the level in the context the graph was
/// read for, and null when that context has none; a Feature never shows the Workspace's level.
/// </summary>
public sealed record RepositoryDependencyNode(
    int RepositoryId,
    string RepositoryName,
    ProjectType? RepositoryType = null,
    int? DependencyLevel = null,
    bool IsWorkspaceRepository = false);

/// <summary>Edge: DependentRepositoryId depends on ReferencedRepositoryId.</summary>
public sealed record RepositoryDependencyEdge(int DependentRepositoryId, int ReferencedRepositoryId);

/// <summary>Where a dependency between two repositories comes from.</summary>
public enum RepositoryDependencyCauseKind
{
    Project,
    GeneratedPackage,
    VersionFile,
    Custom
}

/// <summary>
/// One reason a repository depends on another. A project or generated package cause names the dependent project, what it
/// references and the version written in the project; a version file cause names the file; a custom one names nothing.
/// </summary>
public sealed record RepositoryDependencyCause(
    RepositoryDependencyCauseKind Kind,
    string? DependentName = null,
    string? ReferencedName = null,
    string? Version = null,
    bool IsTest = false);
