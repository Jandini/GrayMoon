using GrayMoon.App.Models;

namespace GrayMoon.App.Tests;

public sealed class ProjectDependencyGraphTests
{
    private static ProjectDependencyNode Node(int id, int repositoryId, string repositoryName)
        => new(id, $"P{id}", null, $"P{id}", repositoryId, repositoryName, ProjectType.Library);

    [Fact]
    public void ForRepository_keeps_two_repositories_with_the_same_name_apart()
    {
        // "Common" exists under two owners. Projects 1 and 2 are in one, project 3 in the other.
        var graph = new ProjectDependencyGraph(
            [Node(1, 10, "Common"), Node(2, 10, "Common"), Node(3, 20, "Common")],
            [new(1, 2)]);

        Assert.Equal([1, 2], graph.ForRepository(10).Nodes.Select(n => n.ProjectId));
        Assert.Equal([3], graph.ForRepository(20).Nodes.Select(n => n.ProjectId));
    }

    [Fact]
    public void ForRepository_adds_direct_neighbours_only_and_drops_edges_between_them()
    {
        // 1 is the repository's project; 2 uses it, it uses 3; 2 also uses 3, and 3 uses 4. 99 is not a known project.
        var graph = new ProjectDependencyGraph(
            [Node(1, 10, "A"), Node(2, 20, "B"), Node(3, 30, "C"), Node(4, 40, "D")],
            [new(2, 1), new(1, 3), new(2, 3), new(3, 4), new(1, 99)]);

        var slice = graph.ForRepository(10);

        Assert.Equal([1, 2, 3], slice.Nodes.Select(n => n.ProjectId));
        Assert.Equal([new(2, 1), new(1, 3)], slice.Edges);
    }

    [Fact]
    public void ForRepository_is_empty_without_projects()
        => Assert.Empty(new ProjectDependencyGraph([Node(1, 10, "A")], []).ForRepository(99).Nodes);
}
