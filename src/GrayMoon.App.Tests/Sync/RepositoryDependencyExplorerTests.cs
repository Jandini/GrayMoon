using GrayMoon.App.Models;
using GrayMoon.App.Services.Ui;

namespace GrayMoon.App.Tests.Sync;

public sealed class RepositoryDependencyExplorerTests
{
    private const int Web = 1, Orders = 2, Common = 3, Messaging = 4, Logging = 5, Alone = 6, Root = 7;

    private static RepositoryDependencyNode Node(int id, string name, int? level, bool isWorkspace = false)
        => new(id, name, ProjectType.Package, level, isWorkspace);

    /// <summary>Web uses Orders; Orders uses Common and Messaging, and both of those use Logging.</summary>
    private static RepositoryDependencyExplorer Explorer(params RepositoryDependencyEdge[] extra)
        => new(new RepositoryDependencyGraph(
            [
                Node(Web, "Web", 4), Node(Orders, "Orders", 3), Node(Common, "Common", 2), Node(Messaging, "Messaging", 2),
                Node(Logging, "Logging", 1), Node(Alone, "Alone", null), Node(Root, "Root", 5, isWorkspace: true)
            ],
            [new(Web, Orders), new(Orders, Common), new(Orders, Messaging), new(Common, Logging), new(Messaging, Logging), .. extra]));

    private static string[] Names(IEnumerable<RepositoryDependencyNode> nodes) => nodes.Select(n => n.RepositoryName).ToArray();

    [Fact]
    public void Direct_neighbours_and_totals_are_told_apart()
    {
        var explorer = Explorer();

        Assert.Equal(["Common", "Messaging"], Names(explorer.DependsOn(Orders)));
        Assert.Equal(["Web"], Names(explorer.UsedBy(Orders)));
        Assert.Equal(3, explorer.CountAllDependsOn(Orders));
        Assert.Equal(4, explorer.CountAllUsedBy(Logging));
    }

    [Fact]
    public void An_indirect_dependency_names_every_direct_one_that_leads_to_it()
    {
        var dependency = Assert.Single(Explorer().IndirectDependencies(Orders));

        Assert.Equal("Logging", dependency.Node.RepositoryName);
        Assert.Equal(["Common", "Messaging"], Names(dependency.Through));
    }

    [Fact]
    public void A_direct_dependency_is_not_listed_as_indirect_too()
        => Assert.Empty(Explorer(new RepositoryDependencyEdge(Orders, Logging)).IndirectDependencies(Orders));

    [Fact]
    public void A_cycle_ends_and_a_route_back_through_the_repository_itself_does_not_count()
    {
        // Logging uses Orders, which closes a cycle: Common reaches Messaging only by coming back through Orders.
        var explorer = Explorer(new RepositoryDependencyEdge(Logging, Orders));

        var dependency = Assert.Single(explorer.IndirectDependencies(Orders));
        Assert.Equal("Logging", dependency.Node.RepositoryName);
        Assert.Equal(3, explorer.CountAllDependsOn(Orders));
        Assert.Equal(["Orders"], Names(Assert.Single(explorer.IndirectDependencies(Logging), d => d.Node.RepositoryId == Common).Through));
    }

    [Fact]
    public void Edges_without_a_node_and_to_itself_are_ignored()
    {
        var explorer = Explorer(new RepositoryDependencyEdge(Orders, 99), new RepositoryDependencyEdge(Orders, Orders), new RepositoryDependencyEdge(Web, Orders));

        Assert.Equal(5, explorer.Edges.Count);
        Assert.Equal(["Common", "Messaging"], Names(explorer.DependsOn(Orders)));
    }

    [Fact]
    public void Bands_go_from_the_workspace_down_and_never_leave_out_a_repository_without_a_level()
    {
        var explorer = Explorer();

        var bands = explorer.Bands(explorer.ScopeToLevel(null));

        Assert.Equal(["Workspace", "Level 4", "Level 3", "Level 2", "Level 1", "No level"], bands.Select(b => b.Title));
        Assert.Equal(["Common", "Messaging"], Names(bands[3].Nodes));
        Assert.Equal(explorer.Nodes.Count, bands.Sum(b => b.Nodes.Count));
        // The Workspace repository's own level is no scope: it has its own band.
        Assert.Equal([1, 2, 3, 4], explorer.Levels);
    }

    [Fact]
    public void A_level_scope_has_the_level_and_what_it_references_directly()
        => Assert.Equal([Orders, Common, Messaging], Explorer().ScopeToLevel(3).Order());

    [Theory]
    [InlineData("GrayMoon.Desktop.Tests", "GrayMoon.", "Desktop.", "Tests")]
    [InlineData("my-repo_name", "my-", "repo_", "name")]
    [InlineData("plain", "plain")]
    public void A_name_breaks_after_separators_and_between_words(string name, params string[] lastParts)
    {
        var parts = DependencyTypeUi.BreakableParts(name);

        Assert.Equal(name, string.Concat(parts));
        foreach (var part in lastParts.Where(p => p != "GrayMoon."))
            Assert.Contains(part, parts);
    }
}
