using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The styles of Branch Activity follow the theme, and none of them is left without its markup.</summary>
public sealed class BranchActivityStyleConventionTests
{
    private static readonly string Components = Path.Combine(ConventionSource.AppDirectory, "Components", "BranchActivity");
    private static readonly string Css = Regex.Replace(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "branch-activity.css")), "/\\*.*?\\*/", "", RegexOptions.Singleline);

    private static string Markup() => string.Join('\n', Directory.EnumerateFiles(Components).Where(f => f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal)).Select(File.ReadAllText));

    [Fact]
    public void Every_color_is_a_variable_of_the_theme()
    {
        Assert.DoesNotMatch("#[0-9a-fA-F]{3,8}\\b|rgba?\\(|hsla?\\(|color-mix\\(|:\\s*(white|black|red|green|blue|gray|grey|yellow|orange)\\b", Css);
        Assert.DoesNotContain("prefers-color-scheme", Css, StringComparison.Ordinal);
        var known = Regex.Matches(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "app.css")), "(--[a-z-]+)\\s*:").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Empty(Regex.Matches(Css, "var\\((--[a-z-]+)").Select(m => m.Groups[1].Value).Where(name => !known.Contains(name)).Distinct());
    }

    [Fact]
    public void Every_class_has_markup_and_every_class_in_the_markup_has_a_rule()
    {
        static HashSet<string> Names(string text) => Regex.Matches(text, "\\bbranch-activity(?!-(timeline|help|row))(-[a-z]+)*((__|--)[a-z]+(-[a-z]+)*)*").Select(m => m.Value).ToHashSet();
        var used = Names(Regex.Replace(Markup(), "/css/branch-activity\\.css", ""));
        var defined = Regex.Matches(Css, "\\.(branch-activity[a-z_-]*)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Empty(defined.Except(used));
        Assert.Empty(used.Except(defined));
    }

    /// <summary>The declarations of all rules with this selector, also in a list of selectors.</summary>
    private static string Rule(string selector) => string.Join(' ', Regex.Matches(Css, "(?<selectors>[^{}]+)\\{(?<body>[^{}]*)\\}").Where(m => m.Groups["selectors"].Value.Trim() == selector || m.Groups["selectors"].Value.Split(',').Any(s => s.Trim() == selector)).Select(m => m.Groups["body"].Value));

    [Fact]
    public void The_author_has_a_background_over_the_map_and_no_box_without_a_name()
    {
        Assert.Contains("background: var(--bg-secondary);", Rule(".branch-activity__author"), StringComparison.Ordinal);
        Assert.Contains("display: none;", Rule(".branch-activity__author:empty"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_hash_has_a_fixed_width_and_gets_its_color_under_the_pointer()
    {
        Assert.Contains("flex: 0 0 auto;", Rule(".branch-activity-panel__sha"), StringComparison.Ordinal);
        // Without the pointer only: then it has the gold of every hash (code in app.css).
        Assert.DoesNotContain("color", Rule(".branch-activity-panel__sha"), StringComparison.Ordinal);
        Assert.Matches(":where\\(\\.branch-activity-outline__commit, \\.branch-activity-panel__item\\):not\\(:hover\\) > \\.branch-activity-panel__sha \\{\\s*color: var\\(--text-secondary\\);", Css);
    }

    [Fact]
    public void In_the_outline_the_name_gives_way_and_the_number_of_files_does_not() =>
        Assert.Contains("flex: 0 0 auto;", Rule(".branch-activity-outline__detail"), StringComparison.Ordinal);

    /// <summary>The lists of the panel and the file trees have the same gray icons.</summary>
    [Fact]
    public void The_icons_of_the_lists_have_the_gray_of_the_trees() =>
        Assert.Contains("color: var(--text-secondary);", Rule(".branch-activity-panel__item > .bi"), StringComparison.Ordinal);

    /// <summary>Three signs where the others have one: what they need more lies outside the column on both sides, so that the letters above and below stay where they are.</summary>
    [Fact]
    public void Added_and_removed_again_has_the_room_of_one_letter_and_a_total_stays_in_one_piece()
    {
        var both = Rule(".branch-activity-letter--both");
        Assert.DoesNotContain("letter-spacing", both, StringComparison.Ordinal);
        Assert.Contains("width: 1.3rem;", both, StringComparison.Ordinal);
        Assert.Contains("margin-inline: -0.1rem;", both, StringComparison.Ordinal); // 1.1rem in the row, as .git-changes-tree__status
        Assert.Matches("margin-inline: 0\\.\\d+em;", Rule(".branch-activity-letter__plus"));
        // In a total nothing is above or below: the number is as far away as from the other letters.
        Assert.Contains("margin-inline: 0;", Rule(".branch-activity-panel__total > .git-changes-tree__status"), StringComparison.Ordinal);
        Assert.Contains("white-space: nowrap;", Rule(".branch-activity-panel__total"), StringComparison.Ordinal);
        Assert.Contains("width: auto;", Rule(".branch-activity-panel__total > .git-changes-tree__status"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_type_of_a_change_does_not_give_way()
    {
        Assert.Contains("flex: 0 0 auto;", Rule(".branch-activity-panel__kind"), StringComparison.Ordinal);
        Assert.DoesNotMatch("overflow: hidden|text-overflow", Rule(".branch-activity-panel__kind"));
    }

    [Fact]
    public void Every_part_that_opens_has_the_chevron_of_the_Changes_tree()
    {
        // The triangle of the browser is away, and only one component has the element at all.
        Assert.Equal(["BranchActivityDetails.razor"], Directory.EnumerateFiles(Components, "*.razor").Where(f => File.ReadAllText(f).Contains("<details", StringComparison.Ordinal)).Select(Path.GetFileName));
        Assert.Contains("list-style: none;", Rule(".branch-activity-details__summary"), StringComparison.Ordinal);
        Assert.Contains("display: none;", Rule(".branch-activity-details__summary::-webkit-details-marker"), StringComparison.Ordinal); // Safari
        Assert.Contains("rotate(90deg)", Rule("details[open] > .branch-activity-details__summary > .branch-activity-details__chevron"), StringComparison.Ordinal);
    }

    [Fact]
    public void What_scrolls_in_the_panel_has_the_thin_scrollbar()
    {
        foreach (var name in new[] { "branch-activity-panel__content", "branch-activity-outline__rows" })
        {
            Assert.Contains("overflow-y: auto;", Rule("." + name), StringComparison.Ordinal);
            Assert.All(Regex.Matches(Markup(), $"class=\"{name}[^\"]*\""), m => Assert.Contains("gm-thin-scrollbar", m.Value, StringComparison.Ordinal));
        }
    }

    /// <summary>Bootstrap and app.css frame and color a button that has the focus, which it keeps after a click. One rule takes that away from all buttons of the map and of the line that the review has too.</summary>
    [Fact]
    public void No_button_keeps_a_frame_after_a_click_and_the_keyboard_has_a_line()
    {
        const string All = ":is(.branch-activity, .branch-activity-panel__switches) :is(.btn, .btn-close, .branch-activity-switch__option)";
        Assert.Contains("box-shadow: none;", Rule(All + ":focus"), StringComparison.Ordinal);
        Assert.Contains("box-shadow: inset 0 -2px 0 var(--focus-ring-outer);", Rule(All + ":focus-visible"), StringComparison.Ordinal);
        Assert.True(Css.IndexOf(All + ":focus {", StringComparison.Ordinal) < Css.IndexOf(All + ":focus-visible", StringComparison.Ordinal)); // as strong, so the later one wins
        Assert.Contains("background-color: var(--bg-tertiary);", Rule(":is(.branch-activity, .branch-activity-panel__switches) .btn-secondary:focus:not(:hover, .active)"), StringComparison.Ordinal);
        Assert.Single(Regex.Matches(Css, "focus-visible[^{}]*\\{[^}]*box-shadow")); // none for a single button

        // It is as strong as the rules it must win over, so it has to come after them.
        var app = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "App.razor"));
        foreach (var before in new[] { "bootstrap/bootstrap.min.css", "\"app.css\"" })
            Assert.InRange(app.IndexOf(before, StringComparison.Ordinal), 0, app.IndexOf("css/branch-activity.css", StringComparison.Ordinal));

        // Everything of the view is in that element, and a new kind of button has to say what its focus looks like.
        Assert.Matches("(?s)<section class=\"branch-activity\".*</section>", File.ReadAllText(Path.Combine(Components, "BranchActivityView.razor")));
        var buttons = Regex.Matches(Markup(), "<button[^>]*? class=\"([^\" ]+)").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(["branch-activity-panel__item", "branch-activity-switch__option", "btn", "btn-close", "gm-callout__btn"], buttons);
    }

    /// <summary>The frame of the focus is outside of the scrubber, and the body of the page cuts off what is outside of it.</summary>
    [Fact]
    public void The_frame_of_the_focus_has_room_at_both_ends_of_the_controls() =>
        Assert.Contains("padding-inline: 0.125rem;", File.ReadAllText(Path.Combine(Components, "BranchActivityTimeline.razor.css")), StringComparison.Ordinal);

    [Fact]
    public void The_width_of_the_panel_does_not_depend_on_the_order_of_the_stylesheets() =>
        Assert.Matches("flex: 0 0 22rem;\\s*min-width: 20.5rem;", Rule(".git-changes-splitter > .branch-activity-side"));

    /// <summary>"Review" and "Back" stand at the same place: the map and the read-only Changes have the same line in a side of the same width.</summary>
    [Fact]
    public void The_line_of_the_panel_and_the_one_of_the_review_are_the_same()
    {
        var (map, review) = (File.ReadAllText(Path.Combine(Components, "BranchActivityView.razor")), File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "HistoricalChangesView.razor")));
        foreach (var markup in new[] { map, review })
        {
            Assert.Matches("graymoon-splitter__left git-changes-splitter__left branch-activity-side", markup);
            Assert.Single(Regex.Matches(markup, "<div class=\"branch-activity-panel__switches\">"));
            Assert.Matches("data-width-of=\"activity\" data-min-width-percent=\"10\"", markup);
        }

        // All of its measures are its own; no line is below it.
        Assert.Contains("padding: 0.5rem;", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.Contains("font-size: 0.8125rem;", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.DoesNotContain("border", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.DoesNotMatch("(padding|gap)", Rule(".git-changes-splitter > .branch-activity-side"));
    }

    /// <summary><c>.btn:focus</c> in app.css frames a button after a click too. In the search box a line below says where the keyboard is, and a click leaves nothing.</summary>
    [Fact]
    public void The_buttons_in_the_search_box_have_no_frame_after_a_click()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "git-changes.css"));
        Assert.Matches("\\.git-changes-header__segment:focus,\\s*\\.git-changes-header__segment:active:focus \\{\\s*box-shadow: none;", css);
        Assert.Matches("\\.git-changes-header__segment:focus-visible,\\s*\\.git-changes-header__segment:active:focus-visible \\{[^}]*box-shadow: inset 0 -2px 0 var\\(--focus-ring-outer\\);", css);
    }

    [Fact]
    public void The_switches_are_flat()
    {
        Assert.Contains("border: 0;", Rule(".branch-activity-switch__option"), StringComparison.Ordinal);
        // With "Review" at the end, all in one line at the least width of the panel.
        Assert.DoesNotContain("flex-wrap", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.Contains("margin-left: auto;", Rule(".branch-activity-switch__action"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_message_corner_stays_above_the_playback()
    {
        // BranchActivityTimeline.razor.js measures how high it is while it is on the screen. Without it the corner is where it always was.
        var corner = Regex.Match(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "messages.css")), "\\.gm-corner \\{(?<body>[^}]*)\\}").Groups["body"].Value;
        Assert.Contains("bottom: calc(1.25rem + var(--gm-corner-lift, 0px));", corner, StringComparison.Ordinal);
        // The cards have less room by as much. An open agent request scrolls only because of this height.
        Assert.Contains("max-height: calc(100vh - var(--topbar-height) - 2.5rem - var(--gm-corner-lift, 0px));", corner, StringComparison.Ordinal);
        // More cards than a low window has room for go up from there, not down over the controls.
        Assert.Contains("justify-content: flex-end;", corner, StringComparison.Ordinal);
        Assert.Contains("'--gm-corner-lift'", File.ReadAllText(Path.Combine(Components, "BranchActivityTimeline.razor.js")), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_button_with_text_stays_on_one_line_and_every_other_one_has_a_name()
    {
        foreach (Match button in Regex.Matches(Markup(), "<button\\b(?<attributes>(?:[^>\"]|\"[^\"]*(?:\"[^\"]*\"[^\"]*)*?\")*)>(?<content>.*?)</button>", RegexOptions.Singleline))
        {
            var attributes = button.Groups["attributes"].Value;
            if (attributes.Contains("branch-activity-panel__item", StringComparison.Ordinal))
                continue; // a row of a list: its text ends with an ellipsis or goes on below
            var hasText = Regex.Replace(button.Groups["content"].Value, "<[^>]*>", "").Trim().Length > 0;
            Assert.Contains(hasText ? "text-nowrap" : "aria-label=", attributes, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void What_the_browser_writes_is_never_rendered_from_a_value()
    {
        var elements = Regex.Matches(File.ReadAllText(Path.Combine(Components, "BranchActivityView.razor")), "<[^>]*data-activity=\"(?<name>\\w+)\"[^>]*>(?<content>[^<]*)").ToDictionary(m => m.Groups["name"].Value);

        Assert.Equal(["author", "canvas", "map", "minimap", "progress", "progressText", "stage", "window"], elements.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, element) in elements.Where(e => e.Key != "stage"))
        {
            Assert.DoesNotContain("@", element.Value, StringComparison.Ordinal);
            Assert.True(element.Groups["content"].Value.Trim().Length == 0, name);
        }
    }

    [Fact]
    public void The_host_draws_only_with_the_registered_renderer()
    {
        // The host takes what is registered. A stand-in in it would hide that activity-renderer.js is missing or fails.
        var host = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-host.js"));
        Assert.DoesNotMatch("getContext\\(|activity\\.renderer\\s*=\\s*[^={]", host[host.IndexOf("(function", StringComparison.Ordinal)..]);
    }
}
