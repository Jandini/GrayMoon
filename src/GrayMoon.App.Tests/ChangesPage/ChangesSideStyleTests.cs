using System.Text.RegularExpressions;

namespace GrayMoon.App.Tests.ChangesPage;

/// <summary>The left side of Changes, of the map and of the review: one width, and a first line of one height, so that nothing jumps from one view to the next.</summary>
public sealed class ChangesSideStyleTests
{
    private static readonly string Css = FileTreeLookTests.Css("git-changes.css");
    private static readonly string Changes = FileTreeLookTests.Read("Components", "Pages", "WorkspaceGitChanges.razor");

    private static string Rule(string selector) => FileTreeLookTests.Rule(Css, selector);

    [Fact]
    public void The_three_views_have_one_width_and_it_is_written_once()
    {
        foreach (var markup in new[] { Changes, FileTreeLookTests.Read("Components", "BranchActivity", "BranchActivityView.razor"), FileTreeLookTests.Read("Components", "GitChanges", "HistoricalChangesView.razor") })
        {
            Assert.Matches("<div class=\"graymoon-splitter git-changes-splitter [^>]*data-width-of=\"activity\" data-min-width-percent=\"10\"", markup);
            Assert.Matches("class=\"graymoon-splitter__left git-changes-splitter__left[ \"]", markup);
            Assert.DoesNotContain("branch-activity-side", markup, StringComparison.Ordinal);
        }

        Assert.Matches("flex: 0 0 22rem;\\s*min-width: 20rem;", Rule(".git-changes-splitter__left"));
        Assert.DoesNotContain("git-changes-splitter__left", FileTreeLookTests.Css("branch-activity.css"), StringComparison.Ordinal);
    }

    /// <summary>The tree of Documents has a width of its own. On a wide window the 20 percent of the script would be more than its least width.</summary>
    [Fact]
    public void Documents_keeps_its_own_width_and_gets_as_narrow_as_its_style_says()
    {
        var splitter = Regex.Match(FileTreeLookTests.Read("Components", "Pages", "WorkspaceDocuments.razor"), "<div class=\"graymoon-splitter documents-reader\"[^>]*>").Value;
        Assert.Contains("data-min-width-percent=\"10\"", splitter, StringComparison.Ordinal);
        Assert.DoesNotContain("data-width-of", splitter, StringComparison.Ordinal);
        Assert.Contains("min-width: 12rem;", FileTreeLookTests.Rule(FileTreeLookTests.Css("documents.css"), ".documents-reader__tree"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_commit_box_is_a_line_like_the_one_of_the_switches()
    {
        var switches = FileTreeLookTests.Rule(FileTreeLookTests.Css("branch-activity.css"), ".branch-activity-panel__switches");
        var area = Rule(".git-changes-workspace-commit");
        foreach (var rule in new[] { switches, area })
        {
            Assert.Matches("(^|\\s)padding: 0.5rem;", rule);
            Assert.DoesNotContain("border", rule, StringComparison.Ordinal);
        }

        // One line of text and 0.125rem above and below it, in the box and in the buttons, as in the switches.
        var box = Rule("textarea.git-changes-workspace-commit__message");
        var button = Rule(".git-changes-workspace-commit__buttons > .btn");
        foreach (var part in new[] { box, button, FileTreeLookTests.Rule(FileTreeLookTests.Css("branch-activity.css"), ".branch-activity-switch__action") })
        {
            Assert.Matches("(^|\\s)padding: 0.125rem 0.5rem;", part);
            Assert.Matches("(^|\\s)border: 0( !important)?;", part);
        }

        Assert.Contains("min-height: calc(1.5em + 0.25rem);", box, StringComparison.Ordinal);
        foreach (var part in new[] { box, button, switches })
            Assert.Contains("font-size: 0.85rem;", part, StringComparison.Ordinal);
    }

    /// <summary>The least width of the side has room for the box and its buttons in one line, so nothing asks for the width any more.</summary>
    [Fact]
    public void The_buttons_stay_attached_to_the_empty_box_at_every_width()
    {
        Assert.DoesNotContain("git-changes-commit", Regex.Replace(Css, "@keyframes [^{]*", ""), StringComparison.Ordinal);
        Assert.Contains("display: flex;", Rule(".git-changes-workspace-commit__composer--attached"), StringComparison.Ordinal);
        Assert.Contains("container-type: inline-size;", Rule(".git-changes-workspace-commit"), StringComparison.Ordinal); // the width of the AI menu, 100cqw
        Assert.Contains("git-changes-workspace-commit__composer--attached", Changes, StringComparison.Ordinal);
    }

    /// <summary>The box and the buttons have no frame, so a line below a button says where the keyboard is, as in the switches.</summary>
    [Fact]
    public void The_keyboard_has_a_line_below_the_commit_buttons() =>
        Assert.Contains("box-shadow: inset 0 -2px 0 var(--focus-ring-outer);", Rule(".git-changes-workspace-commit__buttons.gm-split-control > .btn:focus-visible:not(:disabled)"), StringComparison.Ordinal);
}
