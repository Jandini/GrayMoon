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
}
