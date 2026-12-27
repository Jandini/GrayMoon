using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.HistoricalChanges;

/// <summary>The tree with and without IsReadOnly, and the marker above the historical view.</summary>
public sealed class HistoricalMarkupTests
{
    private static async Task<string> RenderAsync<T>(Dictionary<string, object?> parameters, Func<ComponentTestRenderer, Task>? act = null) where T : IComponent
    {
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(new Rows()).AddSingleton<Microsoft.JSInterop.IJSRuntime>(new Script()).BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(services);
        await renderer.RenderAsync<T>(parameters);
        if (act is not null)
            await act(renderer);
        return await renderer.HtmlAsync();
    }

    private sealed class Rows : IComponentActivator
    {
        public IComponent CreateInstance(Type type) => type == typeof(Virtualize<GitChangesTreeRow>) ? new AllRows<GitChangesTreeRow>() : (IComponent)Activator.CreateInstance(type)!;
    }

    private static Dictionary<string, object?> Tree(bool isReadOnly) => new()
    {
        ["IsReadOnly"] = isReadOnly,
        ["IsMultiSelected"] = (Func<GitChangesTreeRow, bool>)(_ => true),
        ["MultiSelectionCount"] = 2,
        ["Rows"] = GitChangesTreeBuilder.Build(
            new WorkspaceGitChangesView
            {
                WorkspaceId = 1,
                Repositories =
                [
                    new WorkspaceGitChangesRepositoryView
                    {
                        WorkspaceRepositoryId = 1, RepositoryId = 1, RepositoryName = "api", ChangedCount = 1, StagedCount = 1,
                        Changes =
                        [
                            new WorkspaceGitChangeEntryView { Path = "src/a.cs", WorktreeChange = GitChangeKind.Modified, IsTracked = true },
                            new WorkspaceGitChangeEntryView { Path = "src/b.cs", IndexChange = GitChangeKind.Added, IsTracked = true },
                        ],
                    },
                ],
            },
            filterQuery: null).ToList(),
    };

    [Fact]
    public async Task The_tree_offers_its_actions_on_working_changes()
    {
        var html = await RenderAsync<GitChangesTree>(Tree(isReadOnly: false));

        // Two sections, two repositories, two folders and two files; the changed half has "Undo" as well.
        Assert.Equal(8, html.Split("git-changes-tree__actions").Length - 1);
        Assert.Equal(12, html.Split("git-changes-tree__action-btn").Length - 1);
        Assert.Equal(2, html.Split("git-changes-tree__row--multi-selected").Length - 1);
    }

    [Fact]
    public async Task A_read_only_tree_has_the_same_rows_and_no_action_whatever_it_is_given()
    {
        var html = await RenderAsync<GitChangesTree>(Tree(isReadOnly: true));

        Assert.Equal(8, html.Split("class=\"git-changes-tree__label\"").Length - 1);
        Assert.DoesNotContain("<button", html);
        Assert.DoesNotContain("git-changes-tree__actions", html);
        Assert.DoesNotContain("multi-selected", html);
    }

    [Fact]
    public async Task The_marker_names_the_commit_as_text_and_says_aloud_that_it_is_read_only()
    {
        var html = await RenderAsync<HistoricalMarker>(new() { ["Moment"] = FakeHistory.Moment() });

        // Decoded by HtmlAsync.
        Assert.Matches($"<span class=\"visually-hidden\"[^>]*>Read only, commit</span>\\s*<code[^>]*>{FakeHistory.Commit[..7]}</code>\\s*<span class=\"text-truncate historical-marker__subject\"[^>]*>Add <b>things</b></span>", html);
        Assert.DoesNotContain("\u00B7", html);
        Assert.DoesNotContain("<button", html);
        Assert.DoesNotContain("style=", html);
        Assert.DoesNotContain("not a workspace moment", html);
        // Only the subject gives way, and the hash is as large as the text beside it.
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "HistoricalMarker.razor.css"));
        Assert.Matches("\\.historical-marker > \\* \\{\\s*flex: 0 0 auto;\\s*\\}\\s*\\.historical-marker > \\.historical-marker__subject \\{\\s*flex: 0 1 auto;", css);
        Assert.Matches("\\.historical-marker \\{[^}]*align-items: baseline;", css);
        Assert.Matches("\\.historical-marker > code \\{[^}]*font-size: inherit;", css);
    }

    [Fact]
    public async Task A_side_commit_says_that_it_is_not_a_workspace_moment()
    {
        var html = await RenderAsync<HistoricalMarker>(new() { ["Moment"] = FakeHistory.Moment(isSide: true) });

        Assert.Contains($">merged by {Rig.Sha("merge")[..7]}, not a workspace moment</span>", html);
    }
}
