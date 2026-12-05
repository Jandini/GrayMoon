using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests;

/// <summary>
/// The structure of the Documents page that its script and stylesheet depend on. The test project renders no
/// components, so these read the markup.
/// </summary>
public sealed class WorkspaceDocumentsLayoutTests
{
    private static readonly string Markup = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceDocuments.razor"));

    private static readonly string Reading = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceDocuments.Reading.cs"));

    private static readonly string Script = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceDocuments.razor.js"));

    /// <summary>Issue 598: the tree is next to the list too, so it must not be inside the part only a document shows.</summary>
    [Fact]
    public void The_tree_column_is_outside_the_part_that_is_shown_only_with_a_document()
    {
        var splitter = Markup.IndexOf("id=\"documents-reader-splitter\"", StringComparison.Ordinal);
        var tree = Markup.IndexOf("documents-reader__tree", StringComparison.Ordinal);
        var grid = Markup.IndexOf("<DocumentsGrid", StringComparison.Ordinal);
        var pane = Markup.IndexOf("class=\"documents-reader__pane\"", StringComparison.Ordinal);

        Assert.True(splitter >= 0 && tree > splitter, "The tree column is the left side of the splitter.");
        Assert.True(grid > tree, "The list is to the right of the tree column, inside the splitter.");
        Assert.True(pane > grid, "The document pane comes after the list.");

        // The splitter itself is always shown; only the document pane depends on a document being open.
        var splitterTag = Markup[Markup.LastIndexOf('<', splitter)..Markup.IndexOf('>', splitter)];
        Assert.DoesNotContain("display:", splitterTag);
        var paneTag = Markup[pane..Markup.IndexOf('>', pane)];
        Assert.Contains("IsReading ? \"flex\" : \"none\"", paneTag);
    }

    [Fact]
    public void The_list_has_the_same_show_and_hide_tree_button_as_the_document_bar()
    {
        var toggles = Markup.Split("@onclick=\"ToggleTreeAsync\"").Length - 1;
        var icons = Markup.Split("bi bi-layout-sidebar").Length - 1;

        Assert.Equal(2, toggles);
        Assert.Equal(2, icons);
    }

    /// <summary>The page shortcuts ask the page element, which the markup marks while a document is open.</summary>
    [Fact]
    public void The_script_and_the_markup_agree_on_how_an_open_document_is_marked()
    {
        Assert.Contains("IsReading ? \"documents-page--reading\" : null", Markup);
        Assert.Contains("root.classList.contains('documents-page--reading')", Script);
    }

    /// <summary>
    /// Issue 599: in full screen the page header is hidden, and the previous / next and Back / Forward buttons
    /// went with it. The document's bar shows them then, in front of the zoom buttons and divided from them.
    /// </summary>
    [Fact]
    public void In_full_screen_the_navigation_buttons_are_in_the_document_bar_before_zoom()
    {
        var bar = Markup.IndexOf("class=\"git-diff-chrome__actions\"", StringComparison.Ordinal);
        var expanded = Markup.IndexOf("@if (IsExpanded)", bar, StringComparison.Ordinal);
        var buttons = Markup.IndexOf("@NavigationButtons(\"git-diff-expand-btn\")", bar, StringComparison.Ordinal);
        var divider = Markup.IndexOf("documents-reader__divider", buttons, StringComparison.Ordinal);
        var zoom = Markup.IndexOf("bi bi-zoom-in", bar, StringComparison.Ordinal);

        Assert.True(bar >= 0 && expanded > bar, "The bar shows the buttons only in full screen.");
        Assert.True(buttons > expanded && divider > buttons && zoom > divider, "Navigation, a divider, then zoom.");
    }

    [Fact]
    public void The_header_and_the_document_bar_render_the_same_navigation_buttons()
    {
        Assert.Equal(2, Markup.Split("@NavigationButtons(").Length - 1);
        foreach (var handler in new[] { "WalkAsync(1)", "WalkAsync(-1)", "NavigateBackAsync", "NavigateForwardAsync" })
        {
            Assert.Equal(1, Markup.Split($"@onclick=\"{handler}\"").Length - 1 + Markup.Split($"@onclick=\"() => {handler}\"").Length - 1);
        }
    }

    /// <summary>Issue 600: every breadcrumb is a button that shows its place in the tree.</summary>
    [Fact]
    public void Every_breadcrumb_is_a_button_that_shows_its_place_in_the_tree()
    {
        var crumbs = Markup.IndexOf("class=\"documents-reader__crumbs\"", StringComparison.Ordinal);
        var crumb = Markup.IndexOf("class=\"documents-reader__crumb\"", crumbs, StringComparison.Ordinal);
        var tag = Markup[Markup.LastIndexOf('<', crumb)..Markup.IndexOf("</button>", crumb, StringComparison.Ordinal)];

        Assert.StartsWith("<button type=\"button\"", tag);
        Assert.Contains("@onclick=\"() => ShowCrumbInTreeAsync(target)\"", tag);
    }

    /// <summary>The tree rows are virtualized: the script is given the position of the row, not a path to look up.</summary>
    [Fact]
    public void The_tree_is_scrolled_by_row_position()
    {
        Assert.Contains("export function revealTreeRow(root, index, rowCount, rowHeight, toTop)", Script);
        Assert.DoesNotContain("data-tree-path=\"${", Script);
    }

    /// <summary>
    /// Issue 601: the target button puts the open document at the top of the tree panel; before, the row was only
    /// brought into view and could stay at the bottom edge. Opening a document still only keeps it in view.
    /// </summary>
    [Fact]
    public void The_target_button_asks_for_the_top_of_the_panel_and_opening_a_document_does_not()
    {
        var locate = Reading[Reading.IndexOf("private async Task LocateCurrentInTreeAsync()", StringComparison.Ordinal)..];
        locate = locate[..locate.IndexOf("private bool IsInTree", StringComparison.Ordinal)];

        Assert.Contains("RevealInTree(current.RelativePath, toTop: true);", locate);
        Assert.Contains("ShowWholeTreeAsync(currentToTop: true);", locate);
        Assert.Contains("RevealInTree(loaded.Location.RelativePath);", Reading);
        Assert.Contains("if (toTop || top < tree.scrollTop)", Script);
    }
}
