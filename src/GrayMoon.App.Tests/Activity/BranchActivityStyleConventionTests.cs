using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.App.Tests.Documents;

namespace GrayMoon.App.Tests.Activity;

/// <summary>The styles of Branch Activity follow the theme, and none of them is left without its markup.</summary>
public sealed class BranchActivityStyleConventionTests
{
    private static readonly string Components = Path.Combine(ConventionSource.AppDirectory, "Components", "BranchActivity");
    private static readonly string Css = Regex.Replace(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "branch-activity.css")), "/\\*.*?\\*/", "", RegexOptions.Singleline);

    private static readonly string Panel = Path.Combine(ConventionSource.AppDirectory, "Components", "Changes", "ChangesListPanel.razor");
    private static readonly string Page = Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceGitChanges.razor");

    /// <summary>The parts of the page that have classes of the map.</summary>
    private static readonly string[] InPage = [.. Directory.GetFiles(Path.GetDirectoryName(Panel)!, "*.razor").Where(f => File.ReadAllText(f).Contains("branch-activity", StringComparison.Ordinal)), Page];

    private static string Markup() => string.Join('\n', Directory.EnumerateFiles(Components).Concat(InPage).Where(f => f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal)).Select(File.ReadAllText));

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
        Assert.Equal("opacity: 0; pointer-events: none;", Regex.Replace(Rule(FadedView), "\\s+", " ").Trim()); // only in theatre mode
        Assert.Equal([Faded, FadedView], Regex.Matches(Css, "([^{}]+)\\{").SelectMany(m => m.Groups[1].Value.Split(',')).Select(s => s.Trim()).Where(s => s.Contains("tools-faded", StringComparison.Ordinal)));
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
        Assert.Equal(["BranchActivityDetails.razor"], Directory.EnumerateFiles(Components, "*.razor").Append(Panel).Where(f => File.ReadAllText(f).Contains("<details", StringComparison.Ordinal)).Select(Path.GetFileName));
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
        const string All = ":is(.branch-activity, .changes-playback, .changes-view-buttons, .branch-activity-panel__switches) :is(.btn, .btn-close, .branch-activity-switch__option, .branch-activity-menu__button)";
        // What looks like two buttons and is one has the line in both parts.
        const string Line = ":is(.branch-activity, .changes-playback, .changes-view-buttons, .branch-activity-panel__switches) :is(:is(.btn, .btn-close, .branch-activity-switch__option):focus-visible, .branch-activity-menu__button:focus-visible > .btn)";
        Assert.Contains("box-shadow: none;", Rule(All + ":focus"), StringComparison.Ordinal);
        Assert.Contains("box-shadow: inset 0 -2px 0 var(--focus-ring-outer);", Rule(Line), StringComparison.Ordinal);
        Assert.True(Css.IndexOf(All + ":focus {", StringComparison.Ordinal) < Css.IndexOf(Line + " {", StringComparison.Ordinal)); // as strong, so the later one wins
        Assert.Contains("background-color: var(--bg-tertiary);", Rule(":is(.branch-activity, .changes-playback, .changes-view-buttons, .branch-activity-panel__switches) .btn-secondary:focus:not(:hover, .active)"), StringComparison.Ordinal);
        Assert.Single(Regex.Matches(Css, "focus-visible[^{}]*\\{[^}]*box-shadow")); // none for a single button

        // It is as strong as the rules it must win over, so it has to come after them.
        var app = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "App.razor"));
        foreach (var before in new[] { "bootstrap/bootstrap.min.css", "\"app.css\"" })
            Assert.InRange(app.IndexOf(before, StringComparison.Ordinal), 0, app.IndexOf("css/branch-activity.css", StringComparison.Ordinal));

        // Everything of the view is in that element, and a new kind of button has to say what its focus looks like.
        Assert.Matches("(?s)<section class=\"branch-activity[\" ].*</section>", File.ReadAllText(Path.Combine(Components, "BranchActivityView.razor")));
        var buttons = Regex.Matches(Markup(), "<button[^>]*? class=\"([^\" ]+)").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(["branch-activity-menu__button", "branch-activity-panel__item", "branch-activity-switch__option", "btn", "btn-close", "dropdown-item", "git-changes-tree__icon", "gm-callout__btn"], buttons); // dropdown-item: app.css fills the entry of a menu; the icon of a file is that of the tree
        Assert.Contains("button:focus:not(:focus-visible){outline:0}", File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "bootstrap", "bootstrap.min.css")), StringComparison.Ordinal);
    }

    /// <summary>The canvas covers a line inside the map, so the frame around it changes its color. No thickness and no shadow: the map keeps its size and its corners.</summary>
    [Fact]
    public void The_frame_around_the_map_gets_brighter_with_the_keyboard()
    {
        const string Frame = Splitter + ":has(.branch-activity__stage:focus-visible)";
        Assert.Equal("outline: none;", Rule(".branch-activity__stage:focus-visible").Trim());
        Assert.Equal("border-color: var(--focus-ring-area);", Rule(Frame).Trim());
        Assert.Contains("border: 1px solid var(--border-color);", FileTreeLookTests.Rule(FileTreeLookTests.Css("git-changes.css"), ".git-changes-splitter"), StringComparison.Ordinal); // the frame
        Assert.Matches("<div class=\"[^\"]*\\bgit-changes-splitter [\\s\\S]*<BranchActivityView\\s", File.ReadAllText(Page)); // the stage is in it
    }

    [Fact]
    public void The_list_has_a_thin_line_with_the_keyboard() =>
        Assert.Equal(["outline: 1px solid var(--focus-ring-area)", "outline-offset: -1px", "border-radius: 0.375rem"],
            Rule(".branch-activity-outline__rows:focus-visible").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The row of the keyboard is not the selected one. FileTreeLookTests holds that the dim name of a folder can be read on this background.</summary>
    [Fact]
    public void The_row_that_the_keyboard_is_at_looks_like_the_one_under_the_mouse()
    {
        const string Active = ".branch-activity-outline__rows:focus-visible .branch-activity-outline__active";
        Assert.Equal("background: var(--bg-hover);", Rule(Active + ":not(.git-changes-tree__row--selected)").Trim());
        Assert.Single(Regex.Matches(Css, "branch-activity-outline__active")); // nothing else colors it
        var tree = FileTreeLookTests.Css("git-changes.css");
        Assert.Contains("background: var(--bg-hover);", FileTreeLookTests.Rule(tree, ".git-changes-tree__row:hover"), StringComparison.Ordinal);
        Assert.Contains("background: var(--bg-active);", FileTreeLookTests.Rule(tree, ".git-changes-tree__row--selected"), StringComparison.Ordinal);
    }

    /// <summary>The frame of the focus is outside of the scrubber, and the body of the page cuts off what is outside of it.</summary>
    [Fact]
    public void The_frame_of_the_focus_has_room_at_both_ends_of_the_controls() =>
        Assert.Contains("padding-inline: 0.125rem;", File.ReadAllText(Path.Combine(Components, "BranchActivityTimeline.razor.css")), StringComparison.Ordinal);

    /// <summary>
    /// Two switches with a button needed 314.5px with the frame and the padding of the line, in Arial at 16px (measured in Chrome). Each line has one switch since, which is less. The splitter stops at the least width.
    /// </summary>
    [Fact]
    public void A_switch_fits_into_the_least_width()
    {
        Assert.Contains("gap: 0.5rem;", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
        Assert.Contains("padding: 0 0.3125rem;", Rule(".branch-activity-switch__option"), StringComparison.Ordinal);
        Assert.Contains("min-width: 20rem;", FileTreeLookTests.Rule(FileTreeLookTests.Css("git-changes.css"), ".git-changes-splitter__left"), StringComparison.Ordinal);
    }

    /// <summary>With a larger or another font the words are cut, and nothing goes over the edge.</summary>
    [Fact]
    public void The_switches_give_way()
    {
        Assert.Contains("min-width: 0;", Rule(".branch-activity-switch"), StringComparison.Ordinal);
        Assert.Matches("min-width: 0;\\s*overflow: hidden;\\s*text-overflow: ellipsis;", Rule(".branch-activity-switch__option"));
    }

    /// <summary>Below the map the panel is as wide as the page. This has to win over the least width of the side.</summary>
    [Fact]
    public void Below_the_map_the_panel_has_all_of_the_width() =>
        Assert.Matches("@media \\(max-width: 56rem\\) \\{[\\s\\S]*?\\.git-changes-splitter > \\.git-changes-splitter__left \\{[^}]*min-width: 100%;", InChanges);

    /// <summary>The switches of a commit have this line, and nothing else has it.</summary>
    [Fact]
    public void The_line_of_the_panel_has_measures_of_its_own()
    {
        Assert.Contains("<div class=\"branch-activity-panel__switches\">", File.ReadAllText(Path.Combine(Path.GetDirectoryName(Panel)!, "ChangesCommitHead.razor")), StringComparison.Ordinal);
        Assert.DoesNotMatch("(?<!<div class=\")branch-activity-panel__switches", Markup());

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
        Assert.DoesNotContain("flex-wrap", Rule(".branch-activity-panel__switches"), StringComparison.Ordinal);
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
        var elements = Regex.Matches(File.ReadAllText(Path.Combine(Components, "BranchActivityView.razor")) + File.ReadAllText(Panel) + File.ReadAllText(Page), "<[^>]*data-activity=\"(?<name>\\w+)\"[^>]*>(?<content>[^<]*)").ToDictionary(m => m.Groups["name"].Value);

        // In "tools", the buttons, and in "panel" it writes nothing: it reads how much of the picture they cover, and hears when the panel is used.
        Assert.Equal(["author", "canvas", "handle", "map", "minimap", "pageSpace", "panel", "progress", "progressText", "space", "stage", "tools", "window"], elements.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, element) in elements.Where(e => e.Key != "stage"))
        {
            Assert.DoesNotContain("@", Regex.Replace(element.Value[..^element.Groups["content"].Length], " @ref=\"\\w+\"", ""), StringComparison.Ordinal); // a reference is no value
            Assert.True(name is "tools" or "panel" || element.Groups["content"].Value.Trim().Length == 0, name);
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

    /// <summary>
    /// The renderer reads them, and it takes nothing but #rrggbb. The preview and everything else around the map keep the colors of the theme. The tint of the panel
    /// is no color of the map: only the panel in theatre mode has it.
    /// </summary>
    [Fact]
    public void The_colors_of_the_sky_are_plain_variables_that_only_the_map_uses()
    {
        var app = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "app.css"));

        Assert.Equal(["--activity-sky-back #05070c", "--activity-sky-card #0d111a", "--activity-star-cool #c7d9ff", "--activity-star-warm #ffdebd"],
            Regex.Matches(app, "(--activity-[a-z-]+):\\s*(#[0-9a-f]{6});").Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}"));
        Assert.DoesNotContain("var(--activity-", app, StringComparison.Ordinal);
        Assert.Contains("--activity-theatre-tint: rgba(5, 7, 12, 0.08);", app, StringComparison.Ordinal);
        Assert.Contains("--activity-theatre-file: rgba(5, 7, 12, 0.84);", app, StringComparison.Ordinal);

        var users = Rules.Where(r => r.Body.Contains("--activity-", StringComparison.Ordinal)).ToList();
        Assert.Equal(new HashSet<string> { ThePanel, TheFile, TheMoon, TheMoonWords, TheSky, ThePageSky, TheEarlySky }, users.Select(r => r.Selector).ToHashSet());
        Assert.All(users, r => Assert.Equal(r.Selector == TheFile ? ["--activity-theatre-file"] : r.Selector == TheMoon ? ["--activity-theatre-moon", "--activity-theatre-moon-dark"] : r.Selector == TheMoonWords ? ["--activity-theatre-words-dark"] : r.Selector is TheSky or ThePageSky or TheEarlySky ? ["--activity-sky-back"] : ["--activity-theatre-tint"], Regex.Matches(r.Body, "--activity-[a-z-]+").Select(m => m.Value).Distinct()));
    }

    /// <summary>"Nothing to commit" fades to the right as the moon behind it does, and only in theatre mode. Its end is not gone.</summary>
    [Fact]
    public void The_words_on_the_moon_fade_to_the_right_in_theatre_mode()
    {
        Assert.Equal("background: linear-gradient(to right, var(--text-secondary) 35%, var(--activity-theatre-words-dark)); background-clip: text; color: transparent;", Only(TheMoonWords));
        Assert.Contains("--activity-theatre-words-dark: rgba(214, 226, 255, 0.2);", File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "app.css")), StringComparison.Ordinal);
    }

    private const string Theatre = ".branch-activity[data-activity-theatre]", ThePanel = ".branch-activity-panel[data-activity-theatre]", TheMoon = ThePanel + " .gm-moon__bg", TheMoonWords = ThePanel + " .gm-moon__text";
    private const string Splitter = ".git-changes-splitter", Around = Splitter + ":has(" + Theatre + ")";
    private const string TheSky = Around + ":not(:has(.branch-activity--expanded)) > .branch-activity__space", ThePageSky = ".branch-activity-space:has(+ .branch-activity--expanded[data-activity-theatre])";
    private const string NoMapYet = "[data-activity-sky] " + Splitter + ":not(:has(.branch-activity[data-activity-opened], .branch-activity--none))", TheEarlySky = NoMapYet + " > .branch-activity__space";
    private const string TheFile = Around + " .changes-stage__file", FadedView = ".changes-view-buttons:not(.changes-view-buttons--in-viewer)[data-activity-theatre][data-activity-tools-faded]";
    private const string OnTheFile = TheFile + " :is(.changes-viewer__bar, .git-diff-pane-headers, .git-diff-markdown-container, .markdown-diff-viewer-header, .monaco-editor, .monaco-diff-editor, .monaco-editor-background, .monaco-editor .margin)";
    private const string Messages = ".git-changes-page:has(.branch-activity--expanded[data-activity-theatre]) .gm-strips";
    private const string Scrolling = ":is(.branch-activity-panel__content, .branch-activity-outline__rows, .git-changes-tree)";
    private const string ThumbColor = "--gm-thin-scrollbar-thumb";
    private const string LineAtRest = ThePanel + ":not([data-activity-panel-used], :hover, :has(+ .git-changes-splitter__handle:hover))";
    private const string ThumbAtRest = ThePanel + ":not([data-activity-panel-used], :hover, :has(+ .git-changes-splitter__handle:hover), :has(:focus-visible)) " + Scrolling;

    private sealed record StyleRule(string Condition, string Selector, string Body);

    /// <summary>Every rule with the at-rule around it. A rule has one entry for each selector of its list; a comma in brackets separates none.</summary>
    private static readonly List<StyleRule> Rules = Regex.Matches(Css, "(?<condition>@[^{}]+)\\{(?<rules>(?:[^{}]*\\{[^{}]*\\})*)\\s*\\}|(?<rules>[^{}@]+\\{[^{}]*\\})")
        .SelectMany(block => Regex.Matches(block.Groups["rules"].Value, "(?<selectors>[^{}]+)\\{(?<body>[^{}]*)\\}")
            .SelectMany(rule => Regex.Split(rule.Groups["selectors"].Value, ",(?![^()]*(?:\\([^()]*\\)[^()]*)*\\))")
                .Select(selector => new StyleRule(Line(block.Groups["condition"].Value), Line(selector), Line(rule.Groups["body"].Value)))))
        .ToList();

    private static List<StyleRule> TheatreRules => Rules.Where(r => new[] { Theatre, ThePanel, Around }.Any(mark => r.Selector.StartsWith(mark, StringComparison.Ordinal))).ToList();

    /// <summary>The stylesheet of the page, where the splitter around the map and the playback are.</summary>
    private static readonly string InChanges = FileTreeLookTests.Css("git-changes.css");

    private static string Line(string text) => Regex.Replace(text, "\\s+", " ").Trim();

    private static string Only(string selector, string condition = "") => Assert.Single(Rules, r => r.Selector == selector && r.Condition == condition).Body;

    /// <summary>The usual look and Documents share elements and rules with the map. So nothing of the mode applies without its mark, and no other stylesheet knows it.</summary>
    [Fact]
    public void Every_rule_of_the_theatre_mode_starts_with_its_mark()
    {
        Assert.NotEmpty(TheatreRules);
        // The page messages are outside of the section, and only the full page has stars behind them.
        Assert.Equal([ThePageSky, FadedView, Messages], Rules.Where(r => Regex.IsMatch(r.Selector, "theatre|panel-used")).Except(TheatreRules).Select(r => r.Selector));
        Assert.Equal("position: relative; z-index: 1;", Only(Messages));
        // The class of the full page is that of the page itself.
        Assert.Contains("IsExpanded=\"_page.IsFullPage\"", File.ReadAllText(Page), StringComparison.Ordinal);

        var others = Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "wwwroot"), "*.css", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "Components"), "*.css", SearchOption.AllDirectories))
            .Where(f => Path.GetFileName(f) != "branch-activity.css").ToList();
        Assert.Contains(others, f => Path.GetFileName(f) == "git-changes.css");
        Assert.DoesNotContain(others, f => Regex.IsMatch(File.ReadAllText(f), "data-activity-theatre|data-activity-panel-used|var\\(--activity-theatre"));
    }

    /// <summary>A border keeps its width and only loses its color. So a press of the button moves no text, no row and no part of the view.</summary>
    [Fact]
    public void The_theatre_mode_changes_only_what_is_painted()
    {
        string[] paint = ["background", "background-color", "border-color", "border-top-color", "border-right-color", "background-clip", "color", "content", "transition", ThumbColor];
        foreach (var rule in TheatreRules)
            Assert.All(rule.Body.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), d => Assert.Contains(d.Split(':')[0], paint));
    }

    /// <summary>The tools, the preview, the messages over the map and the rows keep their look, and the panel scrolls as it did.</summary>
    [Fact]
    public void The_theatre_mode_names_only_the_surfaces_and_the_panel_bars() =>
        Assert.Equal(
            new[]
            {
                ThePanel,
                Around,
                Around + ":not(:has(.branch-activity__stage:focus-visible))",
                Theatre + " .branch-activity__stage",
                TheSky,
                ThePanel + " " + Scrolling,
                TheMoon,
                TheMoon + "::before",
                TheMoonWords,
                LineAtRest,
                ThumbAtRest,
                TheFile,
                OnTheFile
            }.Order(StringComparer.Ordinal),
            TheatreRules.Select(r => r.Selector).Distinct().Order(StringComparer.Ordinal));

    /// <summary>The canvas is behind all of it. The panel has the tint, with a soft edge to the map: at the right, and at the top where the panel is below the map.</summary>
    [Fact]
    public void In_the_theatre_the_space_is_behind_the_body_and_the_panel_has_only_the_tint()
    {
        Assert.Equal("background: transparent;", Only(Around));
        Assert.Equal("background: transparent;", Only(Theatre + " .branch-activity__stage"));

        const string Panel = ThePanel, Narrow = "@media (max-width: 56rem)";
        Assert.Contains("background: linear-gradient(to right, var(--activity-theatre-tint) calc(100% - 8px), transparent) no-repeat;", Only(Panel), StringComparison.Ordinal);
        Assert.Contains("border-top-color: transparent;", Only(Panel), StringComparison.Ordinal); // the line between the map and the panel below it
        Assert.Equal("background: linear-gradient(to top, var(--activity-theatre-tint) calc(100% - 8px), transparent) no-repeat;", Only(Panel, Narrow));
        Assert.True(Rules.FindIndex(r => r.Selector == Panel && r.Condition == "") < Rules.FindIndex(r => r.Selector == Panel && r.Condition == Narrow)); // as strong, so the later one wins
    }

    /// <summary>The page is there for a while before its map. A map that runs, and a page that will have none, are not meant.</summary>
    [Fact]
    public void Before_there_is_a_map_the_place_for_it_is_dark_too()
    {
        Assert.Equal(["background: transparent;", "border-color: transparent;"], Rules.Where(r => r.Selector == NoMapYet).Select(r => r.Body));
        Assert.Equal("background: transparent;", Only("[data-activity-sky] .branch-activity:not([data-activity-opened], .branch-activity--none) .branch-activity__stage"));
        foreach (var sky in new[] { TheEarlySky, TheSky, ThePageSky })
            Assert.Equal("background: var(--activity-sky-back);", Only(sky));
    }

    /// <summary>Monaco draws a blue line around each text at all times, and its own background hides most of it. Here that background is gone.</summary>
    [Fact]
    public void The_text_of_a_file_has_no_frame() =>
        Assert.Contains("outline: none;", FileTreeLookTests.Rule(InChanges, ".git-diff-viewer .monaco-editor"), StringComparison.Ordinal);

    /// <summary>A flex item with a width of its own is at least that wide: beside the icon of a file a long name made the panel wider than it is, with a scrollbar for nothing.</summary>
    [Fact]
    public void A_long_name_beside_an_icon_gives_way() =>
        Assert.Contains("min-width: 0;", FileTreeLookTests.Rule(Css, ".branch-activity-panel__item"), StringComparison.Ordinal);

    /// <summary>The rule for the frame of the focus is as strong as one for the splitter in theatre mode. So the frame loses its color only without the focus.</summary>
    [Fact]
    public void In_the_theatre_the_frame_has_no_line_but_that_of_the_keyboard()
    {
        Assert.Equal("border-color: transparent;", Only(Around + ":not(:has(.branch-activity__stage:focus-visible))"));
        Assert.DoesNotContain("border-color", Only(Around), StringComparison.Ordinal);
    }

    /// <summary>Without use both are transparent. In use no rule of the mode is left, so they have the color of the usual look. The keyboard needs the place in the list, and cannot drag the line.</summary>
    [Fact]
    public void The_panel_bars_are_there_only_while_the_panel_is_used()
    {
        Assert.Equal("border-right-color: transparent;", Only(LineAtRest));
        Assert.Equal(ThumbColor + ": transparent;", Only(ThumbAtRest));
    }

    /// <summary>
    /// A thumb of two borders had a gap between them at 125 % and 150 %, which looked like a frame. So every slim scrollbar has one fill, and the theatre mode draws no thumb of its own.
    /// </summary>
    [Fact]
    public void The_thumb_of_the_slim_scrollbar_is_one_flat_fill_with_one_definition_of_its_color()
    {
        Assert.DoesNotContain("::-webkit-scrollbar", Css, StringComparison.Ordinal);

        var shared = FileTreeLookTests.Css("ai-generation.css");
        string Shared(string part) => Line(FileTreeLookTests.Rule(shared, ".gm-thin-scrollbar" + part));
        Assert.Equal($"background: var({ThumbColor}); border-radius: 3px;", Shared("::-webkit-scrollbar-thumb"));
        Assert.Equal("background: var(--border-light);", Shared("::-webkit-scrollbar-thumb:hover"));
        Assert.Contains($"scrollbar-color: var({ThumbColor}) transparent;", Shared(""), StringComparison.Ordinal); // Firefox

        // Only a registered color has a transition, and the thumb gets it from its container. Each container starts from the one definition: one in another would follow the
        // fade of the outer one with a fade of its own.
        Assert.Equal("syntax: \"<color>\"; inherits: true; initial-value: #424242;", Line(Regex.Match(shared, $"@property {ThumbColor} \\{{(?<body>[^}}]*)\\}}").Groups["body"].Value));
        Assert.Contains(ThumbColor + ": initial;", Shared(""), StringComparison.Ordinal);
        Assert.Single(Regex.Matches(shared, "#424242"));
        Assert.DoesNotContain("#424242", Css, StringComparison.Ordinal);
        Assert.Contains("--border-light: #5a5a5a;", FileTreeLookTests.Read("wwwroot", "app.css"), StringComparison.Ordinal); // under the pointer
    }

    /// <summary>These are all of the panel that scrolls. A new one has to be named in the rules above.</summary>
    [Fact]
    public void The_panel_has_three_scroll_containers()
    {
        var changes = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "HistoricalChangesRows.razor"));
        Assert.Equal(["branch-activity-outline__rows", "branch-activity-panel__content", "git-changes-tree"],
            Regex.Matches(Markup() + changes, "class=\"(?<name>[\\w-]+)[^\"]*\\bgm-thin-scrollbar\\b").Select(m => m.Groups["name"].Value).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>Chromium leaves out the rules for the thumb of a container whose <c>scrollbar-color</c> has a value.</summary>
    [Fact]
    public void The_map_leaves_the_color_of_the_scrollbar_to_the_shared_class() =>
        Assert.DoesNotContain("scrollbar-color", Css, StringComparison.Ordinal);

    [Fact]
    public void The_panel_bars_fade_quickly_and_without_a_fade_for_whom_movement_disturbs()
    {
        const string Still = "@media (prefers-reduced-motion: reduce)";
        foreach (var (selector, color) in new[] { (ThePanel, "border-right-color"), (ThePanel + " " + Scrolling, ThumbColor) })
        {
            Assert.Contains($"transition: {color} 0.2s linear;", Only(selector), StringComparison.Ordinal);
            Assert.Equal("transition: none;", Only(selector, Still));
            Assert.True(Rules.FindIndex(r => r.Selector == selector && r.Condition == "") < Rules.FindIndex(r => r.Selector == selector && r.Condition == Still)); // as strong, so the later one wins
        }

        Assert.Equal(2, TheatreRules.Count(r => r.Body.Contains("transition:", StringComparison.Ordinal) && r.Condition != Still));
    }

    /// <summary>
    /// The layers of the splitter are its own: the canvas is behind the panel and the map and not behind the page. The host of the full page is fixed, and gets its box from the script,
    /// so nothing around it is a container: that would be its frame in place of the window. A press goes through both.
    /// </summary>
    [Fact]
    public void The_canvas_has_a_place_behind_the_splitter_and_one_behind_the_full_page()
    {
        // The messages are in the first row of the stage, and the map has all of the second.
        Assert.Equal("display: grid; grid-row: 1 / 3; grid-template: subgrid / minmax(0, 1fr);", Only(".branch-activity"));
        Assert.Equal("position: relative; isolation: isolate; display: flex; grid-row: 2; min-height: 0;", Only(".branch-activity__view"));
        Assert.Equal("display: grid; grid-row: 1 / 3; grid-column: 1; grid-template: subgrid / minmax(0, 1fr);", Line(FileTreeLookTests.Rule(InChanges, ".changes-stage__map")));
        Assert.Contains("position: relative; isolation: isolate;", Line(Regex.Match(InChanges, "\\n\\.git-changes-splitter \\{[^}]*\\}").Value), StringComparison.Ordinal);
        foreach (var around in new[] { ".git-changes-splitter", ".git-changes-splitter__right", ".changes-stage", ".changes-stage__map" })
            Assert.DoesNotMatch("container|transform|filter|contain:", FileTreeLookTests.Rule(InChanges, around));
        Assert.DoesNotContain("container", Rule(".branch-activity"), StringComparison.Ordinal);

        Assert.Equal("position: absolute; inset: 0; z-index: -1; overflow: hidden; border-radius: 0.375rem; pointer-events: none;", Only(".branch-activity__space"));
        Assert.Equal("position: fixed; overflow: hidden; pointer-events: none;", Only(".branch-activity-space"));
    }

    /// <summary>
    /// On the usual page the controls, the timeline and its text have the background of the page: the space is in the splitter, and the playback is below it. It is as high as it is,
    /// over the canvas of the full page, and its narrow layout begins at its own width.
    /// </summary>
    [Fact]
    public void The_space_ends_with_the_splitter_and_is_not_behind_the_playback()
    {
        var page = File.ReadAllText(Page);
        var (splitter, space, side, playback) = (page.IndexOf("git-changes-splitter ", StringComparison.Ordinal), page.IndexOf("data-activity=\"space\"", StringComparison.Ordinal), page.IndexOf("<ChangesListPanel", StringComparison.Ordinal), page.IndexOf("class=\"changes-playback\"", StringComparison.Ordinal));
        Assert.True(splitter >= 0 && splitter < space && space < side && side < playback, $"{splitter} {space} {side} {playback}");
        Assert.Equal("container: branch-activity / inline-size; position: relative; flex: 0 0 auto; margin-top: 0.5rem;", Line(FileTreeLookTests.Rule(InChanges, ".changes-playback")));

        // In no other rule but that of its color, and nothing else in the view has a place of its own.
        Assert.Equal([".branch-activity__space", ".branch-activity__view", TheSky, TheEarlySky], Rules.Where(r => Regex.IsMatch(r.Selector, "branch-activity__(space|view)(?![\\w-])")).Select(r => r.Selector).Order(StringComparer.Ordinal));
        var timeline = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "BranchActivity", "BranchActivityTimeline.razor.css"));
        Assert.DoesNotMatch("\\.branch-activity-timeline\\s*[,{]", Css + timeline);
        Assert.DoesNotContain(Rules, r => r.Selector.StartsWith(Splitter, StringComparison.Ordinal) && Regex.IsMatch(r.Body, "(^|; )(position|order|margin[\\w-]*|grid-(area|row|column)[\\w-]*):"));
    }

    /// <summary>
    /// On the usual page the space ends in the corners of the frame of the usual look, and the frame of the keyboard focus, which is that of the splitter, fits into them.
    /// The full page has its own host for the canvas, which goes from edge to edge.
    /// </summary>
    [Fact]
    public void The_space_has_the_round_corners_of_the_frame_and_that_of_the_full_page_has_none()
    {
        static string Radius(string rule) => Regex.Match(rule, "border-radius: (?<radius>[^;]+);").Groups["radius"].Value;
        var frame = Radius(Regex.Match(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "git-changes.css")), "\\n\\.git-changes-splitter \\{[^}]*\\}").Value);

        Assert.NotEqual("", frame);
        Assert.Equal(frame, Radius(Only(".branch-activity__space")));
        Assert.Equal("", Radius(Only(".branch-activity-space")));
        Assert.DoesNotContain(Rules, r => r.Selector.StartsWith(Splitter, StringComparison.Ordinal) && r.Body.Contains("radius", StringComparison.Ordinal));
    }
}
