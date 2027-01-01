using System.Text.RegularExpressions;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Changes;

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

    private static EventCallback<GitChangesTreeRow> Into(List<GitChangesTreeRow> rows) => EventCallback.Factory.Create<GitChangesTreeRow>(new object(), rows.Add);

    /// <summary>The titles of the buttons at the end of the rows, one entry for each row that has some.</summary>
    private static List<string> ButtonsOf(string html) =>
        Regex.Matches(html, "<span class=\"git-changes-tree__actions\"[^>]*>(.*?)</span>", RegexOptions.Singleline)
            .Select(m => string.Join(", ", Regex.Matches(m.Groups[1].Value, "<button[^>]*\\stitle=\"([^\"]*)\"").Select(b => b.Groups[1].Value))).ToList();

    /// <summary>The rows have buttons, and each of them only copies.</summary>
    internal static void AssertOnlyCopies(string html)
    {
        var buttons = ButtonsOf(html);
        Assert.NotEmpty(buttons);
        Assert.All(buttons, b => Assert.Contains(b, new[] { "Copy path", "Copy all paths" }));
        Assert.Equal(buttons.Count, html.Split("git-changes-tree__action-btn").Length - 1);
    }

    [Fact]
    public async Task Every_row_copies_its_paths_and_the_button_stands_before_undo_and_stage()
    {
        var tree = Tree(isReadOnly: false);
        tree["OnCopyPath"] = Into([]);
        var html = await RenderAsync<GitChangesTree>(tree);

        Assert.Equal(
            [
                "Copy all paths, Unstage all items in Staged", "Copy all paths, Unstage repository", "Copy all paths, Unstage folder", "Copy path, Unstage selected",
                "Copy all paths, Undo all changes in Changed, Stage all items in Changed", "Copy all paths, Undo all changes in repository, Stage repository",
                "Copy all paths, Undo all changes in folder, Stage folder", "Copy path, Undo selected, Stage selected",
            ],
            ButtonsOf(html));
        // The name says of which row it is.
        Assert.Equal(
            [
                "Copy all paths: Staged", "Copy all paths: api", "Copy all paths: src", "Copy path: b.cs",
                "Copy all paths: Changed", "Copy all paths: api", "Copy all paths: src", "Copy path: a.cs",
            ],
            Regex.Matches(html, "aria-label=\"(Copy [^\"]*)\"").Select(m => m.Groups[1].Value));
    }

    [Fact]
    public async Task A_read_only_tree_copies_paths_and_does_nothing_else()
    {
        var tree = Tree(isReadOnly: true);
        tree["OnCopyPath"] = Into([]);
        var html = await RenderAsync<GitChangesTree>(tree);

        AssertOnlyCopies(html);
        Assert.Equal(8, ButtonsOf(html).Count);
        Assert.Equal(8, html.Split("<button").Length - 1);
    }

    private static GitChangesTreeRow Row(GitChangesTreeRowKind kind, string label) => new() { Key = $"changed/1/{label}", Kind = kind, Depth = 0, Label = label, WorkspaceRepositoryId = 1 };

    [Fact]
    public async Task A_row_without_a_path_has_no_copy_button_and_an_untracked_folder_has_one_path()
    {
        var copied = new List<GitChangesTreeRow>();
        var html = await RenderAsync<GitChangesTree>(new()
        {
            ["IsReadOnly"] = true,
            ["OnCopyPath"] = Into(copied),
            ["Rows"] = new List<GitChangesTreeRow>
            {
                Row(GitChangesTreeRowKind.Repository, "failed") with { StateText = "Could not be read", CanRetry = true },
                Row(GitChangesTreeRowKind.Repository, "reading") with { StateText = "Reading...", IsLoadingChildren = true },
                Row(GitChangesTreeRowKind.Folder, "nested") with { FilePath = "nested/", IsDirectoryEntry = true },
            },
        }, renderer => renderer.ClickWhereAsync(a => a.GetValueOrDefault("title") as string == "Copy path"));

        Assert.Equal(["Copy path"], ButtonsOf(html));
        Assert.Equal("nested/", Assert.Single(copied).FilePath);
    }

    [Fact]
    public async Task Only_files_and_sections_have_an_icon_and_a_folder_that_loads_has_a_still_sign()
    {
        var html = await RenderAsync<GitChangesTree>(Tree(isReadOnly: false));
        Assert.Equal(["bi-pencil-square", "bi-file-earmark", "bi-pencil", "bi-file-earmark"], Regex.Matches(html, "<span class=\"git-changes-tree__icon\"[^>]*><i class=\"bi ([a-z-]+)\"").Select(m => m.Groups[1].Value));
        Assert.Equal(4, html.Split("git-changes-tree__icon").Length - 1);

        // A still sign that the style lays over the arrow, so that the name does not move.
        var loading = await RenderAsync<GitChangesTree>(new() { ["Rows"] = new List<GitChangesTreeRow> { Row(GitChangesTreeRowKind.Folder, "src") with { HasChildren = true, IsExpanded = false, IsLoadingChildren = true } } });
        Assert.Matches("<span class=\"git-changes-tree__toggle\"[^>]*>\\s*<i class=\"bi bi-chevron-right\"[^>]*></i>\\s*<i class=\"bi bi-hourglass git-changes-tree__wait\"", loading);
        Assert.DoesNotMatch("git-changes-tree__icon|spinner", loading);
    }

    [Fact]
    public async Task What_could_not_be_read_has_try_again_in_its_row_also_the_next_page()
    {
        var retried = new List<GitChangesTreeRow>();
        var html = await RenderAsync<GitChangesTree>(new()
        {
            ["OnRetry"] = Into(retried),
            ["Rows"] = new List<GitChangesTreeRow>
            {
                Row(GitChangesTreeRowKind.Folder, "src") with { HasChildren = true, StateText = "Could not be read", CanRetry = true },
                Row(GitChangesTreeRowKind.More, "More files") with { StateText = "Could not be read", CanRetry = true },
            },
        }, renderer => renderer.ClickLabelledAsync("Try again: More files"));

        Assert.Equal("More files", Assert.Single(retried).Label);
        Assert.Contains("aria-label=\"Try again: src\"", html);
    }

    [Fact]
    public async Task Without_actions_what_is_selected_stays_marked_and_nothing_can_be_changed()
    {
        var tree = Tree(isReadOnly: false);
        tree["Actions"] = GrayMoon.App.Components.Changes.ChangeListActions.None;
        var html = await RenderAsync<GitChangesTree>(tree);

        Assert.DoesNotContain("<button", html);
        Assert.Equal(2, html.Split("git-changes-tree__row--multi-selected").Length - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_icon_of_a_file_is_a_button_that_shows_the_file_in_the_other_view(bool isReadOnly)
    {
        var shown = new List<GitChangesTreeRow>();
        var tree = Tree(isReadOnly);
        tree["OnShowOnMap"] = Into(shown);
        var html = await RenderAsync<GitChangesTree>(tree, renderer => renderer.ClickLabelledAsync("Show on the map: a.cs"));

        Assert.Equal("src/a.cs", Assert.Single(shown).FilePath);
        // One for each file. The rows of this tree are no stop for Tab, so the button has to be one.
        Assert.Equal(2, Regex.Matches(html, "<button type=\"button\" class=\"git-changes-tree__icon git-changes-tree__icon--action\" title=\"Show on the map\"").Count);
        Assert.Equal(2, html.Split("git-changes-tree__icon--action").Length - 1);
        Assert.DoesNotContain("tabindex", html);
    }

    [Fact]
    public async Task In_the_outline_of_uncommitted_files_the_icon_opens_Changes()
    {
        var (opened, selected) = (new List<GitChangesTreeRow>(), new List<GitChangesTreeRow>());
        var html = await RenderAsync<WorkingChangesOutline>(
            new() { ["Rows"] = Tree(isReadOnly: true)["Rows"], ["OnOpenFile"] = Into(opened), ["OnSelectFile"] = Into(selected), ["OnCopyPath"] = Into([]) },
            renderer => renderer.ClickLabelledAsync("Show in Changes: a.cs"));

        Assert.Equal("src/a.cs", Assert.Single(opened).FilePath);
        Assert.Empty(selected);
        AssertOnlyCopies(html);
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
