using System.Text.RegularExpressions;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The left side of Changes, of the map, of the review and of Documents: one width, and a first line of one height, so that nothing jumps from one view to the next.</summary>
public sealed class ChangesSideStyleTests
{
    private static readonly string Css = FileTreeLookTests.Css("git-changes.css");
    private static readonly string Changes = FileTreeLookTests.Read("Components", "Pages", "WorkspaceGitChanges.razor");
    private static readonly string CommitBox = FileTreeLookTests.Read("Components", "Changes", "ChangesCommitBox.razor");

    private static string Rule(string selector) => FileTreeLookTests.Rule(Css, selector);

    [Fact]
    public void The_three_views_have_one_width_and_it_is_written_once()
    {
        foreach (var markup in new[] { Changes, FileTreeLookTests.Read("Components", "BranchActivity", "BranchActivityView.razor") + FileTreeLookTests.Read("Components", "Changes", "ChangesPanel.razor"), FileTreeLookTests.Read("Components", "GitChanges", "HistoricalChangesView.razor") })
        {
            Assert.Matches("<div class=\"graymoon-splitter git-changes-splitter [^>]*data-width-of=\"activity\" data-min-width-percent=\"10\"", markup);
            Assert.Matches("class=\"graymoon-splitter__left git-changes-splitter__left[ \"]", markup);
            Assert.DoesNotContain("branch-activity-side", markup, StringComparison.Ordinal);
        }

        Assert.Matches("flex: 0 0 22rem;\\s*min-width: 20rem;", Rule(".git-changes-splitter__left"));
        Assert.DoesNotContain("git-changes-splitter__left", FileTreeLookTests.Css("branch-activity.css"), StringComparison.Ordinal);
    }

    /// <summary>The tree of Documents has the same width, and its first line is as high as the one of the other views.</summary>
    [Fact]
    public void Documents_has_the_width_and_the_first_line_of_the_other_views()
    {
        var documents = FileTreeLookTests.Css("documents.css");
        var splitter = Regex.Match(FileTreeLookTests.Read("Components", "Pages", "WorkspaceDocuments.razor"), "<div class=\"graymoon-splitter documents-reader\"[^>]*>").Value;
        Assert.Contains("data-min-width-percent=\"10\"", splitter, StringComparison.Ordinal);
        Assert.Contains("data-width-of=\"activity\"", splitter, StringComparison.Ordinal);
        Assert.Contains("class=\"graymoon-splitter__left git-changes-splitter__left documents-reader__tree ", FileTreeLookTests.Read("Components", "Pages", "WorkspaceDocuments.razor"), StringComparison.Ordinal);
        Assert.DoesNotMatch("width:|flex:", FileTreeLookTests.Rule(documents, ".documents-reader__tree"));
        var head = FileTreeLookTests.Rule(documents, ".documents-tree-head");
        Assert.Contains("border-bottom: 0;", head, StringComparison.Ordinal);
        Assert.Contains("--bg-input: var(--bg-primary);", head, StringComparison.Ordinal);
        Assert.Contains("height: var(--side-control-height);", FileTreeLookTests.Rule(documents, ".documents-tree-head .filter-search-input"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_commit_box_is_a_line_like_the_one_of_the_switches()
    {
        // One height, that is written once: the control and 0.5rem above and below it. The controls of the map are lower, in a line of that height.
        Assert.Single(Regex.Matches(File.ReadAllText(Path.Combine(Conventions.ConventionSource.AppDirectory, "wwwroot", "app.css")), "--side-control-height: 2rem;"));
        var map = FileTreeLookTests.Css("branch-activity.css");
        var switches = FileTreeLookTests.Rule(map, ".branch-activity-panel__switches");
        var area = Rule(".git-changes-workspace-commit");
        Assert.Contains("height: calc(var(--side-control-height) + 1rem);", switches, StringComparison.Ordinal);
        Assert.Matches("(^|\\s)padding: 0 0.5rem;", switches);
        Assert.Matches("(^|\\s)padding: 0.5rem;", area);
        foreach (var control in new[] { ".branch-activity-switch__option", ".branch-activity-switch__action" })
            Assert.Contains("height: 1.5rem;", FileTreeLookTests.Rule(map, control), StringComparison.Ordinal);
        foreach (var rule in new[] { switches, area })
            Assert.DoesNotContain("border", rule, StringComparison.Ordinal);

        var box = Rule("textarea.git-changes-workspace-commit__message");
        var button = Rule(".git-changes-workspace-commit__buttons > .btn");
        foreach (var part in new[] { box, button })
            Assert.Matches("(^|\\s)(min-)?height: var\\(--side-control-height\\);", part);
        foreach (var part in new[] { box, button, FileTreeLookTests.Rule(map, ".branch-activity-switch__action") })
        {
            Assert.Matches("(^|\\s)padding: (0|calc\\(.*\\)) 0.5rem;", part);
            Assert.Matches("(^|\\s)border: 0( !important)?;", part);
        }

        Assert.Contains("padding: calc((var(--side-control-height) - 1.5em) / 2) 0.5rem;", box, StringComparison.Ordinal);
        foreach (var part in new[] { box, button, switches })
            Assert.Contains("font-size: 0.85rem;", part, StringComparison.Ordinal);
    }

    /// <summary>The least width of the side has room for the box and its buttons in one line, so nothing asks for the width any more.</summary>
    [Fact]
    public void The_buttons_stay_attached_to_a_box_of_one_line_at_every_width()
    {
        Assert.DoesNotContain("git-changes-commit", Regex.Replace(Css, "@keyframes [^{]*", ""), StringComparison.Ordinal);
        Assert.Contains("display: flex;", Rule(".git-changes-workspace-commit__composer:not([data-message-long])"), StringComparison.Ordinal);
        Assert.Contains("container-type: inline-size;", Rule(".git-changes-workspace-commit"), StringComparison.Ordinal); // the width of the AI menu, 100cqw
        Assert.Contains("white-space: pre;", Rule(".git-changes-workspace-commit__composer:not([data-message-long]) .git-changes-workspace-commit__message"), StringComparison.Ordinal);
        Assert.Contains("<div class=\"git-changes-workspace-commit__composer\">", CommitBox, StringComparison.Ordinal); // git-changes-splitter.js says when it is long
    }

    /// <summary>A message of more than one line moves the control below the box. Its right edge stays, and the AI menu opens from there in both places, so no style is left for a menu at the left edge.</summary>
    [Fact]
    public void The_commit_control_stays_at_the_right_when_it_goes_below_the_box()
    {
        Assert.Contains("justify-content: flex-end;", Rule(".git-changes-workspace-commit__actions"), StringComparison.Ordinal);
        Assert.Contains("right: 0;", FileTreeLookTests.Rule(FileTreeLookTests.Css("ai-generation.css"), ".gm-ai-menu"), StringComparison.Ordinal);

        foreach (var source in new[] { Css, FileTreeLookTests.Css("ai-generation.css"), Changes, CommitBox, FileTreeLookTests.Read("Components", "Ai", "AiProviderControl.razor") })
            Assert.DoesNotMatch("gm-ai-menu--start|MenuAlign", source);
    }

    /// <summary>The box and the buttons have no frame, so a line below a button says where the keyboard is, as in the switches.</summary>
    [Fact]
    public void The_keyboard_has_a_line_below_the_commit_buttons() =>
        Assert.Contains("box-shadow: inset 0 -2px 0 var(--focus-ring-outer);", Rule(".git-changes-workspace-commit__buttons.gm-split-control > .btn:focus-visible:not(:disabled)"), StringComparison.Ordinal);
}
