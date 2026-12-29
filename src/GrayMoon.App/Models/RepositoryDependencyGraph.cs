using GrayMoon.Application.Features;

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

/// <summary>A repository of the Workspace that is not a member of a Feature, with the reason.</summary>
/// <param name="LastError">What stopped the repository when it was added or repaired the last time.</param>
public sealed record OutsideRepository(int RepositoryId, RepositoryNotInFeatureException Reason, string? LastError);

/// <summary>A dependency with at least one end outside the Feature.</summary>
public sealed record OutsideDependencyEdge(
    int DependentRepositoryId,
    string DependentName,
    int ReferencedRepositoryId,
    IReadOnlyList<RepositoryDependencyCauseKind> Kinds);

/// <summary>
/// What a Feature leaves out: the repositories that are not members, and the dependencies that lead to or from them. The
/// dependencies are those of the main checkouts. Nothing else of the main checkouts is in it: no version, level or branch.
/// </summary>
/// <param name="Unread">
/// Every repository, member or not, without a project in the main checkouts. A dependency of it can be missing in
/// <paramref name="Edges"/>.
/// </param>
public sealed record OutsideDependencies(
    IReadOnlyList<OutsideRepository> Repositories,
    IReadOnlyList<OutsideDependencyEdge> Edges,
    IReadOnlyList<(int RepositoryId, string Name)> Unread)
{
    public static OutsideDependencies None { get; } = new([], [], []);
}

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
