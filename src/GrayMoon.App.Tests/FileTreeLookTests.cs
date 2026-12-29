using System.Text.RegularExpressions;
using GrayMoon.App.Components.Documents;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.Documents;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.App.Tests.HistoricalChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests;

/// <summary>The file trees of Changes, the review, Documents and the Outline of Branch Activity are one look, written once.</summary>
public sealed class FileTreeLookTests
{
    private static readonly string[] Trees = ["GitChanges/GitChangesTree.razor", "Documents/DocumentsTree.razor", "BranchActivity/BranchActivityOutline.razor"];

    internal static string Read(params string[] path) => File.ReadAllText(Path.Combine([ConventionSource.AppDirectory, .. path]));

    internal static string Css(string file) => Regex.Replace(Read("wwwroot", "css", file), "/\\*.*?\\*/", "", RegexOptions.Singleline);

    internal static string Rule(string css, string selector) =>
        string.Join(' ', Regex.Matches(css, "(?<selectors>[^{}]+)\\{(?<body>[^{}]*)\\}").Where(m => m.Groups["selectors"].Value.Trim() == selector || m.Groups["selectors"].Value.Split(',').Any(s => s.Trim() == selector)).Select(m => m.Groups["body"].Value));

    /// <summary>Virtualize multiplies this height by the number of rows: with another height in the CSS the list jumps, and it ends in the wrong place.</summary>
    [Fact]
    public void The_rows_are_as_high_as_the_code_says()
    {
        var row = Rule(Css("git-changes.css"), ".git-changes-tree__row");

        Assert.Equal(28f, FileTree.RowHeightPx);
        Assert.Matches($"(^|\\s)height: {FileTree.RowHeightPx}px;", row);
        Assert.Contains("box-sizing: border-box;", row, StringComparison.Ordinal);
        foreach (var tree in Trees)
        {
            var markup = Read(["Components", .. tree.Split('/')]);
            Assert.DoesNotMatch("RowHeightPx\\s*=|height:", markup);
            Assert.All(Regex.Matches(markup, "ItemSize=\"([^\"]*)\""), m => Assert.Equal("FileTree.RowHeightPx", m.Groups[1].Value));
        }
    }

    [Fact]
    public void Every_tree_has_the_same_classes_the_same_indent_and_the_thin_scrollbar()
    {
        foreach (var tree in Trees)
        {
            var markup = Read(["Components", .. tree.Split('/')]);
            foreach (var part in new[] { "git-changes-tree__row", "git-changes-tree__row--selected", "git-changes-tree__toggle", "git-changes-tree__icon", "git-changes-tree__label" })
                Assert.Contains(part, markup, StringComparison.Ordinal);
            Assert.NotEmpty(Regex.Matches(markup, "style=\"@FileTree\\.Indent\\("));
            Assert.DoesNotContain("padding-left", markup, StringComparison.Ordinal);
            Assert.Matches("class=\"[^\"]*gm-thin-scrollbar[^\"]*\"", markup);
        }

        // Chromium draws the slim scrollbar only where nothing sets the two standard properties.
        Assert.DoesNotContain("scrollbar-", Rule(Css("git-changes.css"), ".git-changes-tree"), StringComparison.Ordinal);
        Assert.DoesNotContain(".git-changes-tree::-webkit-scrollbar", Css("git-changes.css"), StringComparison.Ordinal);
        Assert.DoesNotContain("scrollbar-", Rule(Css("documents.css"), ".documents-reader__tree .documents-tree"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_indent_is_one_rem_for_each_level_and_ends_where_a_name_would_have_no_room()
    {
        Assert.Equal("padding-left: 0rem", FileTree.Indent(0));
        Assert.Equal("padding-left: 3rem", FileTree.Indent(3));
        Assert.Equal(FileTree.Indent(12), FileTree.Indent(500));
    }

    [Fact]
    public void The_names_have_one_size_and_weight()
    {
        var css = Css("git-changes.css");
        Assert.Contains("font-size: 0.85rem;", Rule(css, ".git-changes-tree"), StringComparison.Ordinal);
        Assert.Contains("font-size: 0.85rem;", Rule(Css("branch-activity.css"), ".branch-activity-panel"), StringComparison.Ordinal); // the Outline is in it
        Assert.Contains("font-weight: 600;", Rule(css, ".git-changes-tree__row--repository"), StringComparison.Ordinal);
        Assert.Contains("color: var(--text-secondary);", Rule(css, ".git-changes-tree__icon"), StringComparison.Ordinal);
    }

    /// <summary>The number beside a repository is quiet, also in a bold row.</summary>
    [Fact]
    public void The_number_beside_a_bold_repository_is_not_bold()
    {
        Assert.Contains("font-weight: 400;", Rule(Css("git-changes.css"), ".git-changes-tree__detail"), StringComparison.Ordinal);
        Assert.Contains("font-weight: 400;", Rule(Css("branch-activity.css"), ".branch-activity-outline__detail"), StringComparison.Ordinal);
    }

    /// <summary>The rows begin and end at the same place in every tree. The Outline has the inset from the panel, and the uncommitted Outline is a tree inside of that panel: it must not get it twice.</summary>
    [Fact]
    public void Every_tree_has_the_inset_of_the_Outline_and_none_has_it_twice()
    {
        var css = Css("git-changes.css");
        Assert.Contains("padding-inline: 0.5rem;", Rule(Css("branch-activity.css"), ".branch-activity-panel__content"), StringComparison.Ordinal);
        Assert.Contains("margin-inline: 0.5rem;", Rule(css, ".graymoon-splitter__left > .git-changes-tree"), StringComparison.Ordinal);
        // No other rule moves the rows: only a tree that is itself in the side has the inset, and the first row is right below the line above it.
        Assert.DoesNotMatch("padding|margin", Rule(css, ".git-changes-tree"));
        Assert.DoesNotMatch("padding|margin", Rule(css, ".git-changes-tree--kept"));
        Assert.DoesNotContain(":not(.git-changes-tree--kept)", css, StringComparison.Ordinal);
        Assert.DoesNotMatch("(padding|margin)(-inline|-left|-right)?:", Rule(Css("documents.css"), ".documents-reader__tree .documents-tree"));
        Assert.DoesNotMatch("search-summary[^\"]*\\bp[xse]-", Read("Components", "GitChanges", "GitChangesTree.razor"));
        // The same free place below the rows, for all three views.
        Assert.Contains("padding-bottom: 0.5rem;", Rule(css, ".git-changes-splitter__left"), StringComparison.Ordinal);
        Assert.DoesNotContain("padding", Rule(Css("branch-activity.css"), ".branch-activity-panel"), StringComparison.Ordinal);
        // The bar above the tree of Documents begins and ends with the rows.
        Assert.Contains("padding: 0.3rem 0.5rem;", Rule(Css("documents.css"), ".documents-tree-head"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The letter and the number of files stand where they stand in the views without buttons. The buttons come in their place under the pointer, with the
    /// keyboard, and while one of them works. :focus-within would keep them after a click, and display: none at rest would keep the keyboard out.
    /// </summary>
    [Fact]
    public void The_buttons_of_a_row_have_no_place_of_their_own_and_take_the_one_of_the_letter()
    {
        const string Shown = ".git-changes-tree__row:is(:hover, :has(.git-changes-tree__action-btn:focus-visible), :has(.git-changes-tree__actions .git-changes-tree__action-spinner)):has(.git-changes-tree__action-btn)";
        var css = Css("git-changes.css");
        var rest = Rule(css, ".git-changes-tree__actions");
        foreach (var declaration in new[] { "position: absolute;", "opacity: 0;", "pointer-events: none;" })
            Assert.Contains(declaration, rest, StringComparison.Ordinal);
        Assert.DoesNotMatch("display: none|visibility|transition", rest); // a transition would fade over the letter that is back
        Assert.Contains("position: relative;", Rule(css, ".git-changes-tree__row:has(> .git-changes-tree__actions)"), StringComparison.Ordinal);

        var shown = Rule(css, Shown + " > .git-changes-tree__actions");
        foreach (var declaration in new[] { "position: static;", "opacity: 1;", "pointer-events: auto;" })
            Assert.Contains(declaration, shown, StringComparison.Ordinal);
        Assert.Contains("display: none;", Rule(css, Shown + " > :is(.git-changes-tree__detail, .git-changes-tree__status)"), StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(css, "[^{}]*git-changes-tree__actions[^{}]*(?=\\{)").Count(m => !m.Value.Contains("> :is", StringComparison.Ordinal))); // no other rule for them
        Assert.DoesNotMatch("git-changes-tree__[^{}]*focus-within", css);
    }

    /// <summary>A number of files is quiet text at the end of the row, as in the Outline, and not a pill.</summary>
    [Fact]
    public void The_trees_of_files_say_how_many_files_in_words()
    {
        foreach (var file in new[] { "GitChanges/GitChangesTree.razor", "GitChanges/GitChangesRepositoryLabel.razor", "Documents/DocumentsTree.razor" })
            Assert.DoesNotContain("git-changes-tree__count-badge", Read(["Components", .. file.Split('/')]), StringComparison.Ordinal);
        var detail = Rule(Css("git-changes.css"), ".git-changes-tree__detail");
        Assert.Contains("color: var(--text-secondary);", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("background", detail, StringComparison.Ordinal);
    }

    /// <summary>In Changes a click on the icon copies the path. In the Outline and in Documents it is only a picture and must not look like a button.</summary>
    [Fact]
    public void Only_an_icon_with_an_action_looks_like_one()
    {
        var css = Css("git-changes.css");
        Assert.DoesNotContain("cursor", Rule(css, ".git-changes-tree__icon"), StringComparison.Ordinal);
        Assert.DoesNotContain(".git-changes-tree__icon:hover", css, StringComparison.Ordinal);
        Assert.Contains("cursor: pointer;", Rule(css, ".git-changes-tree__icon--action"), StringComparison.Ordinal);
        Assert.Contains("color: var(--text-primary);", Rule(css, ".git-changes-tree__icon--action:hover"), StringComparison.Ordinal);
        // Changes and Documents have it from .git-changes-tree.
        Assert.Contains("user-select: none;", Rule(css, ".git-changes-tree"), StringComparison.Ordinal);
        Assert.Contains("user-select: none;", Rule(Css("branch-activity.css"), ".branch-activity-outline__rows"), StringComparison.Ordinal);
    }

    /// <summary>The line of the shown files is drawn inside of the row, so a round corner would bend it.</summary>
    [Fact]
    public void The_line_of_the_shown_files_is_straight()
    {
        var css = Css("git-changes.css");
        Assert.Contains("box-shadow: inset 2px 0 0 var(--info);", Rule(css, ".git-changes-tree__row--current"), StringComparison.Ordinal);
        Assert.Contains("border-radius: 0 0.25rem 0.25rem 0;", Rule(css, ".git-changes-tree__row--current"), StringComparison.Ordinal);
        Assert.DoesNotContain("margin", Rule(css, ".git-changes-tree__row"), StringComparison.Ordinal);
        Assert.True(css.IndexOf(".git-changes-tree__row {", StringComparison.Ordinal) < css.IndexOf(".git-changes-tree__row--current {", StringComparison.Ordinal)); // as strong, so the later one wins
    }

    /// <summary>The buttons fit into the row, and each is large enough to hit (WCAG 2.5.8: 24 px).</summary>
    [Fact]
    public void The_buttons_of_a_row_are_24_pixels_and_no_higher_than_the_row()
    {
        var button = Rule(Css("git-changes.css"), ".git-changes-tree__action-btn");
        Assert.Matches("(^|\\s)width: 1.5rem;\\s*height: 1.5rem;", button);
        Assert.InRange(FileTree.RowHeightPx, 24f, 100f);
    }

    /// <summary>
    /// App.razor scrolls the first .git-changes-tree of the page to the selected file. The map stays in the page behind Changes and the review, before
    /// their trees, so the Outline has the rows and not that class.
    /// </summary>
    [Fact]
    public void The_outline_is_not_taken_for_the_tree_of_Changes() =>
        Assert.DoesNotMatch("class=\"([^\"]* )?git-changes-tree[ \"]", Read("Components", "BranchActivity", "BranchActivityOutline.razor"));

    /// <summary>The list beside the dependency graph has the rows of these trees too, and keeps the look that it had.</summary>
    [Fact]
    public void The_list_of_the_dependency_graph_keeps_its_rows()
    {
        var row = Rule(Read("Components", "Dependencies", "DependencyInspector.razor.css"), ".deps-inspector__row");
        foreach (var declaration in new[] { "height: 28px;", "gap: 0.35rem;", "padding-right: 0.5rem;", "border-radius: 0.2rem;" })
            Assert.Contains(declaration, row, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repository_in_Documents_has_the_Git_icon_and_a_folder_is_a_folder_open_or_closed()
    {
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(new RowsWithoutWindow()).BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(services);
        await renderer.RenderAsync<DocumentsTree>(new()
        {
            ["Rows"] = new List<DocumentTreeRow>
            {
                new("d:api", true, 0, "api", "api", true, 2, null, IsRepository: true),
                new("d:api/docs", true, 1, "docs", "api/docs", true, 2, null),
                new("d:notes", true, 0, "notes", "notes", false, 1, null),
            },
        });
        var html = await renderer.HtmlAsync();

        Assert.Equal(["bi-git", "bi-folder", "bi-folder"], Regex.Matches(html, "git-changes-tree__icon\"[^>]*><i class=\"bi ([a-z0-9-]+)\"").Select(m => m.Groups[1].Value));
        Assert.Equal(["2 files", "2 files", "1 file"], Regex.Matches(html, "git-changes-tree__detail\">([^<]+)<").Select(m => m.Groups[1].Value));
        Assert.DoesNotContain("git-changes-tree__count-badge", html, StringComparison.Ordinal);
        // Bold, as in the other trees; the number of its files is not.
        Assert.Matches("git-changes-tree__row--repository[^>]*>(?:(?!role=\"treeitem\")[\\s\\S])*<span class=\"git-changes-tree__repo-name\"[^>]*>api</span>", html);
        Assert.Single(Regex.Matches(html, "git-changes-tree__row--repository"));
        Assert.Equal(["1", "2", "1"], Regex.Matches(html, "role=\"treeitem\" aria-level=\"([0-9]+)\"").Select(m => m.Groups[1].Value));
    }

    private sealed class RowsWithoutWindow : IComponentActivator
    {
        public IComponent CreateInstance(Type type) => type == typeof(Virtualize<DocumentTreeRow>) ? new AllRows<DocumentTreeRow>() : (IComponent)Activator.CreateInstance(type)!;
    }
}
