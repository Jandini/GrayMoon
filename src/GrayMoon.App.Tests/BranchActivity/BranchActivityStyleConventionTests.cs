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

    /// <summary>
    /// The host writes the mark on the stage. A press at the place of faded tools goes to the map from the first moment, and the keyboard and a screen reader still
    /// find the buttons: they have no <c>visibility</c> and no <c>display</c> there. The button that is alone while there is no map has no <c>data-activity</c>, and nothing else has the mark.
    /// </summary>
    [Fact]
    public void Faded_tools_take_no_press_and_stay_there_for_the_keyboard()
    {
        const string Faded = ".branch-activity__stage[data-activity-tools-faded] > .branch-activity__tools[data-activity=\"tools\"]";
        Assert.Equal("opacity: 0; pointer-events: none;", Regex.Replace(Rule(Faded), "\\s+", " ").Trim());
        Assert.Equal([Faded], Regex.Matches(Css, "([^{}]+)\\{").SelectMany(m => m.Groups[1].Value.Split(',')).Select(s => s.Trim()).Where(s => s.Contains("tools-faded", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_tools_fade_quickly_and_without_a_fade_for_whom_movement_disturbs()
    {
        Assert.Contains("transition: opacity 0.2s linear;", Rule(".branch-activity__tools"), StringComparison.Ordinal);
        var still = Regex.Match(Css, "@media \\(prefers-reduced-motion: reduce\\) \\{(?<rules>(?:[^{}]*\\{[^{}]*\\})*)\\s*\\}");
        Assert.Matches("\\.branch-activity__tools[^{}]*\\{\\s*transition: none;\\s*\\}", still.Groups["rules"].Value);
        Assert.InRange(Css.IndexOf("transition: opacity 0.2s linear;", StringComparison.Ordinal), 0, still.Index); // as strong, so the later one wins
    }

    /// <summary>A press and the cursor at the place of a faded preview are for the map from the first moment. Nobody needs a preview that is <c>hidden</c>, whatever the mark says.</summary>
    [Fact]
    public void A_faded_preview_takes_no_press_and_no_cursor_and_fades_as_quickly_as_the_tools()
    {
        const string Preview = ".branch-activity__minimap", Faded = ".branch-activity__stage[data-activity-preview-faded] > " + Preview;
        Assert.Equal("opacity: 0; pointer-events: none;", Regex.Replace(Rule(Faded), "\\s+", " ").Trim());
        Assert.Equal([Faded], Regex.Matches(Css, "([^{}]+)\\{").SelectMany(m => m.Groups[1].Value.Split(',')).Select(s => s.Trim()).Where(s => s.Contains("preview-faded", StringComparison.Ordinal)));
        Assert.Equal("display: none;", Rule(Preview + "[hidden]").Trim());

        Assert.Contains("transition: opacity 0.2s linear;", Rule(Preview), StringComparison.Ordinal);
        var still = Regex.Match(Css, "@media \\(prefers-reduced-motion: reduce\\) \\{(?<rules>(?:[^{}]*\\{[^{}]*\\})*)\\s*\\}");
        Assert.Matches("\\.branch-activity__minimap[^{}]*\\{\\s*transition: none;\\s*\\}", still.Groups["rules"].Value);
        Assert.InRange(Css.LastIndexOf("transition: opacity 0.2s linear;", StringComparison.Ordinal), 0, still.Index); // as strong, so the later one wins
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

    /// <summary>In a list the letters are small and in one column. Beside its number a letter is as large as the number.</summary>
    [Fact]
    public void In_a_total_the_letter_is_as_large_as_the_number_and_both_stay_together()
    {
        Assert.Contains("font: inherit;", Rule(".branch-activity-panel__total > .git-changes-tree__status"), StringComparison.Ordinal);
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
        const string All = ":is(.branch-activity, .branch-activity-panel__switches) :is(.btn, .btn-close, .branch-activity-switch__option, .branch-activity-menu__button)";
        // What looks like two buttons and is one has the line in both parts.
        const string Line = ":is(.branch-activity, .branch-activity-panel__switches) :is(:is(.btn, .btn-close, .branch-activity-switch__option):focus-visible, .branch-activity-menu__button:focus-visible > .btn)";
        Assert.Contains("box-shadow: none;", Rule(All + ":focus"), StringComparison.Ordinal);
        Assert.Contains("box-shadow: inset 0 -2px 0 var(--focus-ring-outer);", Rule(Line), StringComparison.Ordinal);
        Assert.True(Css.IndexOf(All + ":focus {", StringComparison.Ordinal) < Css.IndexOf(Line + " {", StringComparison.Ordinal)); // as strong, so the later one wins
        Assert.Contains("background-color: var(--bg-tertiary);", Rule(":is(.branch-activity, .branch-activity-panel__switches) .btn-secondary:focus:not(:hover, .active)"), StringComparison.Ordinal);
        Assert.Single(Regex.Matches(Css, "focus-visible[^{}]*\\{[^}]*box-shadow")); // none for a single button

        // It is as strong as the rules it must win over, so it has to come after them.
        var app = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "App.razor"));
        foreach (var before in new[] { "bootstrap/bootstrap.min.css", "\"app.css\"" })
            Assert.InRange(app.IndexOf(before, StringComparison.Ordinal), 0, app.IndexOf("css/branch-activity.css", StringComparison.Ordinal));

        // Everything of the view is in that element, and a new kind of button has to say what its focus looks like.
        Assert.Matches("(?s)<section class=\"branch-activity\".*</section>", File.ReadAllText(Path.Combine(Components, "BranchActivityView.razor")));
        var buttons = Regex.Matches(Markup(), "<button[^>]*? class=\"([^\" ]+)").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(["branch-activity-menu__button", "branch-activity-panel__item", "branch-activity-switch__option", "btn", "btn-close", "dropdown-item", "gm-callout__btn"], buttons); // dropdown-item: app.css fills the entry of a menu
    }

    /// <summary>The canvas covers a line inside the map, so the frame around it changes its color. No thickness and no shadow: the map keeps its size and its corners.</summary>
    [Fact]
    public void The_frame_around_the_map_gets_brighter_with_the_keyboard()
    {
        const string Frame = ".branch-activity__body:has(> .branch-activity__stage:focus-visible)";
        Assert.Equal("outline: none;", Rule(".branch-activity__stage:focus-visible").Trim());
        Assert.Equal("border-color: var(--focus-ring-outer);", Rule(Frame).Trim());
        Assert.Contains("border: 1px solid var(--border-color);", FileTreeLookTests.Rule(FileTreeLookTests.Css("git-changes.css"), ".git-changes-splitter"), StringComparison.Ordinal); // the frame
        Assert.Matches("<div class=\"[^\"]*\\bgit-changes-splitter branch-activity__body ", Markup()); // one element has both, and the stage is in it
    }

    [Fact]
    public void The_list_has_a_thin_line_with_the_keyboard() =>
        Assert.Equal(["outline: 1px solid var(--focus-ring-outer)", "outline-offset: -1px", "border-radius: 0.375rem"],
            Rule(".branch-activity-outline__rows:focus-visible").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The frame of the focus is outside of the scrubber, and the body of the page cuts off what is outside of it.</summary>
    [Fact]
    public void The_frame_of_the_focus_has_room_at_both_ends_of_the_controls() =>
        Assert.Contains("padding-inline: 0.125rem;", File.ReadAllText(Path.Combine(Components, "BranchActivityTimeline.razor.css")), StringComparison.Ordinal);

    /// <summary>
    /// The two switches with "Changes", the widest button, need 314.5px with the frame and the padding of the line, in Arial at 16px (measured in Chrome). The splitter stops at the least width.
    /// </summary>
    [Fact]
    public void Both_switches_and_the_button_fit_into_the_least_width()
    {
        Assert.Contains("gap: 0.5rem;", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.Contains("padding: 0 0.3125rem;", Rule(".branch-activity-switch__option"), StringComparison.Ordinal);
        Assert.Contains("min-width: 20rem;", FileTreeLookTests.Rule(FileTreeLookTests.Css("git-changes.css"), ".git-changes-splitter__left"), StringComparison.Ordinal);
    }

    /// <summary>With a larger or another font the switches give way, and "Review" and "Changes" are never cut off.</summary>
    [Fact]
    public void The_switches_give_way_and_the_button_does_not()
    {
        Assert.Contains("min-width: 0;", Rule(".branch-activity-switch"), StringComparison.Ordinal);
        Assert.Matches("min-width: 0;\\s*overflow: hidden;\\s*text-overflow: ellipsis;", Rule(".branch-activity-switch__option"));
        Assert.Contains("flex: 0 0 auto;", Rule(".branch-activity-switch__action"), StringComparison.Ordinal);
    }

    /// <summary>Below the map the panel is as wide as the view. This has to win over the least width of the side, which is in another stylesheet.</summary>
    [Fact]
    public void Below_the_map_the_panel_has_all_of_the_width() =>
        Assert.Contains("min-width: 100%;", Rule(".branch-activity__body > .branch-activity-panel"), StringComparison.Ordinal);

    /// <summary>"Review" and "Back" stand at the same place: the map and the read-only Changes have the same line in a side of the same width.</summary>
    [Fact]
    public void The_line_of_the_panel_and_the_one_of_the_review_are_the_same()
    {
        var (map, review) = (File.ReadAllText(Path.Combine(Components, "BranchActivityView.razor")), File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "HistoricalChangesView.razor")));
        foreach (var markup in new[] { map, review })
        {
            Assert.Single(Regex.Matches(markup, "<div class=\"branch-activity-panel__switches\">"));
        }

        // All of its measures are its own; no line is below it.
        Assert.Contains("height: calc(var(--side-control-height) + 1rem);", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.Contains("padding: 0 0.5rem;", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.Contains("font-size: 0.85rem;", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.DoesNotContain("border", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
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

        // In "tools", the buttons, it writes nothing: it reads how much of the picture they cover.
        Assert.Equal(["author", "canvas", "map", "minimap", "progress", "progressText", "stage", "tools", "window"], elements.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, element) in elements.Where(e => e.Key != "stage"))
        {
            Assert.DoesNotContain("@", element.Value[..^element.Groups["content"].Length], StringComparison.Ordinal);
            Assert.True(name == "tools" || element.Groups["content"].Value.Trim().Length == 0, name);
        }
    }

    [Fact]
    public void The_host_draws_only_with_the_registered_renderer()
    {
        // The host takes what is registered. A stand-in in it would hide that activity-renderer.js is missing or fails.
        var host = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-host.js"));
        Assert.DoesNotMatch("getContext\\(|activity\\.renderer\\s*=\\s*[^={]", host[host.IndexOf("(function", StringComparison.Ordinal)..]);
    }

    /// <summary>One quiet bar for all of the loading: reading the commits, loading the history and arranging the map.</summary>
    [Fact]
    public void The_bar_of_the_loading_is_gray_in_every_step()
    {
        var css = FileTreeLookTests.Css("branch-activity.css");
        Assert.Contains("background: var(--text-secondary);", FileTreeLookTests.Rule(css, ".branch-activity__progress-bar"), StringComparison.Ordinal);
        Assert.DoesNotContain("data-reading", css, StringComparison.Ordinal);
    }

    /// <summary>The renderer reads them, and it takes nothing but #rrggbb. The preview and everything else around the map keep the colors of the theme.</summary>
    [Fact]
    public void The_colors_of_the_sky_are_plain_variables_that_only_the_map_uses()
    {
        var app = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "app.css"));

        Assert.Equal(["--activity-sky-back #05070c", "--activity-sky-card #0d111a", "--activity-star-cool #c7d9ff", "--activity-star-warm #ffdebd"],
            Regex.Matches(app, "(--activity-[a-z-]+):\\s*(#[0-9a-f]{6});").Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}"));
        Assert.DoesNotContain("var(--activity-", app, StringComparison.Ordinal);
        Assert.DoesNotContain("--activity-", Css, StringComparison.Ordinal);
    }
}
