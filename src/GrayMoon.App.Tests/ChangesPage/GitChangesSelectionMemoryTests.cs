using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using Selection = GrayMoon.App.Services.GitChanges.WorkspaceGitChangesSelectionMemory.Selection;

namespace GrayMoon.App.Tests.ChangesPage;

public sealed class GitChangesSelectionMemoryTests
{
    private static readonly WorkspaceFeatureContextId One = new(1), Two = new(2);

    [Fact]
    public void Each_context_has_its_own_file_and_a_new_one_knows_the_last()
    {
        var memory = new WorkspaceGitChangesSelectionMemory();
        memory.Set(7, One, new Selection(1, "a.cs", false));
        memory.Set(7, Two, new Selection(1, "b.cs", true));

        Assert.True(memory.TryGet(7, One, out var file) && file.FilePath == "a.cs");
        Assert.False(memory.TryGet(7, new(3), out _));
        Assert.Equal("b.cs", memory.LastOf(7)!.FilePath);
        Assert.Null(memory.LastOf(8));

        memory.Clear(7, One);
        Assert.False(memory.TryGet(7, One, out _));
        Assert.Equal("b.cs", memory.LastOf(7)!.FilePath);
        memory.Clear(7, Two);
        Assert.Null(memory.LastOf(7));
    }

    [Fact]
    public void A_context_that_has_no_file_on_purpose_has_that_only_until_the_next_one()
    {
        var memory = new WorkspaceGitChangesSelectionMemory();
        memory.Change(7, One, v => v with { HasNoFile = true });
        Assert.True(memory.Of(7, One).HasNoFile);
        Assert.False(memory.Of(7, Two).HasNoFile);

        memory.Set(7, One, new Selection(1, "a.cs", false));
        Assert.False(memory.Of(7, One).HasNoFile);
    }

    [Fact]
    public void The_context_that_was_used_longest_ago_goes_first_and_nothing_of_a_removed_Workspace_stays()
    {
        var memory = new WorkspaceGitChangesSelectionMemory();
        for (var i = 1; i <= WorkspaceGitChangesSelectionMemory.MostContexts; i++)
            memory.Change(7, new(i), v => v with { MapSearch = "x" });
        memory.Set(7, One, new Selection(1, "a.cs", false));
        memory.Change(8, new(1000), v => v with { MapSearch = "y" });

        Assert.Equal(WorkspaceGitChangesSelectionMemory.MostContexts, memory.Contexts.Count);
        Assert.Equal(["", "x", "y"], new[] { memory.Of(7, Two), memory.Of(7, One), memory.Of(8, new(1000)) }.Select(v => v.MapSearch));

        foreach (var (workspace, context) in memory.Contexts.Where(c => c.WorkspaceId == 7))
            memory.Forget(workspace, context);
        Assert.Null(memory.LastOf(7));
        Assert.Single(memory.Contexts);
    }
}
