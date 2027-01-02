using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Tests.Changes;

public sealed class GitChangesSelectionMemoryTests
{
    private static readonly WorkspaceFeatureContextId One = new(1), Two = new(2);

    [Fact]
    public void Each_context_has_its_own_search_and_its_own_closed_folders()
    {
        var memory = new WorkspaceGitChangesSelectionMemory();
        var closed = new ChangesClosedFolders("abc", ["src"]);
        memory.Change(7, One, v => v with { Search = "a.cs" });
        memory.Change(7, One, v => v with { Closed = closed });
        memory.Change(7, Two, v => v with { Search = "" });

        Assert.Equal(("a.cs", closed), (memory.Of(7, One).Search, memory.Of(7, One).Closed));
        // Cleared is not the same as never searched.
        Assert.Equal(("", null), (memory.Of(7, Two).Search, memory.Of(7, Two).Closed));
        Assert.Equal(new(), memory.Of(7, new(3)));
        Assert.Equal(new(), memory.Of(8, One));
    }

    [Fact]
    public void The_context_that_was_used_longest_ago_goes_first_and_nothing_of_a_removed_Workspace_stays()
    {
        var memory = new WorkspaceGitChangesSelectionMemory();
        for (var i = 1; i <= WorkspaceGitChangesSelectionMemory.MostContexts; i++)
            memory.Change(7, new(i), v => v with { Search = "x" });
        memory.Change(7, One, v => v);
        memory.Change(8, new(1000), v => v with { Search = "y" });

        Assert.Equal(WorkspaceGitChangesSelectionMemory.MostContexts, memory.Contexts.Count);
        Assert.Equal([null, "x", "y"], new[] { memory.Of(7, Two), memory.Of(7, One), memory.Of(8, new(1000)) }.Select(v => v.Search));

        foreach (var (workspace, context) in memory.Contexts.Where(c => c.WorkspaceId == 7))
            memory.Forget(workspace, context);
        Assert.Null(memory.Of(7, One).Search);
        Assert.Single(memory.Contexts);
    }
}
