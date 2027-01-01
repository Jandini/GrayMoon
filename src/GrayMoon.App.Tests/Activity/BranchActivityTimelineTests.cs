using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Tests.Conventions;
using Jint;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Activity;

/// <summary>The playback controls: what the component shows and raises, and the scrubber, which the browser handles alone.</summary>
public sealed class BranchActivityTimelineTests
{
    private static readonly string[] Commands = ["OnFirst", "OnPrevious", "OnPlay", "OnPause", "OnNext", "OnLast", "OnReplay", "OnGoLive"];

    private static readonly BranchActivityTimelineStatus Paused = new() { State = BranchActivityPlaybackState.Paused, StepCount = 340, AtStart = false, AtEnd = false };

    private static string Component(string extension) =>
        File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "BranchActivity", "BranchActivityTimeline.razor" + extension));

    private static async Task<(string Html, List<string> Raised)> RenderAsync(BranchActivityTimelineStatus status, Func<ComponentTestRenderer, Task>? act = null, bool isWaiting = false, bool isUnavailable = false, Dictionary<string, object?>? more = null)
    {
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new MapBrowser()).BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(services);
        var raised = new List<string>();
        var parameters = Commands.ToDictionary(name => name, name => (object?)EventCallback.Factory.Create(raised, () => raised.Add(name)));
        parameters["Status"] = status;
        parameters["IsWaiting"] = isWaiting;
        if (isUnavailable)
            parameters["IsUnavailable"] = true;
        parameters["OnSpeedChanged"] = EventCallback.Factory.Create<double>(raised, speed => raised.Add(FormattableString.Invariant($"speed {speed}")));
        foreach (var (name, value) in more ?? [])
            parameters[name] = value;
        await renderer.RenderAsync<BranchActivityTimeline>(parameters);
        var html = await renderer.HtmlAsync();
        if (act is not null)
            await act(renderer);
        return (html, raised);
    }

    private static readonly string[] Labels = ["First commit", "Previous commit", "Play", "Replay", "Next commit", "Now"];

    /// <summary>The group of the step buttons. What stands beside it is not in it.</summary>
    private static string StepsOf(string html) => Regex.Match(html, "<div[^>]*aria-label=\"Steps\"[^>]*>(?<buttons>[\\s\\S]*?)</div>").Groups["buttons"].Value;

    [Fact]
    public async Task All_controls_are_before_the_timeline_in_the_order_of_a_player()
    {
        var (html, _) = await RenderAsync(Paused);
        var buttons = Regex.Matches(StepsOf(html), "aria-label=\"(?<label>[^\"]+)\"[^>]*>\\s*(?:<i class=\"bi (?<icon>[a-z-]+)\"[^>]*></i>|<svg class=\"(?<icon>branch-activity-timeline__icon)\"[\\s\\S]*?</svg>)\\s*</button>");
        Assert.Equal(
            Labels.Select(label => label + (label == "Replay" ? " bi-arrow-counterclockwise" : " branch-activity-timeline__icon")),
            buttons.Select(b => b.Groups["label"].Value + " " + b.Groups["icon"].Value));
        Assert.DoesNotContain("Stop", html);
        Assert.Matches("title=\"Play from the start\" aria-label=\"Replay\"", html);
        Assert.DoesNotMatch("<(button|select)", html[html.IndexOf("type=\"range\"", StringComparison.Ordinal)..]);
        Assert.Matches("aria-label=\"Replay\"[\\s\\S]*<button[^>]*aria-label=\"Speed 1x\"[\\s\\S]*bi-broadcast", html);
        Assert.DoesNotContain("<select", html);
        Assert.DoesNotContain("Sound", html); // on the map, and the theme in Settings
    }

    /// <summary>A branch without commits has the choice for Live. A map that failed has nothing that a press could reach.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Without_an_open_map_the_live_button_cannot_be_pressed(bool isUnavailable, int presses)
    {
        var (html, raised) = await RenderAsync(new() { IsNow = true }, async renderer =>
        {
            if (!isUnavailable)
                await PressLiveAsync(renderer);
        }, isUnavailable: isUnavailable);
        Assert.Equal(isUnavailable, Regex.IsMatch(html, "<button[^>]*\\sdisabled(=\"[^\"]*\")?[^>]*>\\s*<i class=\"bi bi-broadcast\""));
        Assert.Equal(presses, raised.Count);
    }

    /// <summary>One family: a triangle to where it goes, with a bar at the ends, filled for "Play", and two filled bars as high as it for "Pause". Two triangles look like fast forward.</summary>
    [Fact]
    public async Task The_steps_have_the_agreed_shapes()
    {
        var (paused, _) = await RenderAsync(Paused);
        var (playing, _) = await RenderAsync(Playing);
        static string Shapes(string html, string label)
        {
            var icon = Regex.Match(html, $"aria-label=\"{label}\"[^>]*>\\s*<svg(?<head>[^>]*)>(?<shapes>[\\s\\S]*?)</svg>\\s*</button>");
            foreach (var attribute in new[] { "viewBox=\"0 0 16 16\"", "width=\"16\"", "height=\"16\"", "fill=\"none\"", "stroke=\"currentColor\"", "stroke-width=\"1.25\"", "stroke-linejoin=\"round\"", "stroke-linecap=\"round\"", "aria-hidden=\"true\"", "focusable=\"false\"" })
                Assert.Contains(attribute, icon.Groups["head"].Value, StringComparison.Ordinal);
            return string.Join(" + ", Regex.Matches(icon.Groups["shapes"].Value, "<(?:path|rect) (?<what>[^>]*?)\\s*/?>").Select(m => Regex.Replace(m.Groups["what"].Value, " b-[a-z0-9]+", "")));
        }
        Assert.Equal(
            ["d=\"M13 3v10l-8-5z\" + d=\"M3 3v10\"", "d=\"M11.5 3v10l-8-5z\"", "d=\"M4.5 3v10l8-5z\" fill=\"currentColor\"", "d=\"M4.5 3v10l8-5z\"", "d=\"M3 3v10l8-5z\" + d=\"M13 3v10\""],
            Labels.Where(label => label != "Replay").Select(label => Shapes(paused, label)));
        Assert.Equal("x=\"4.5\" y=\"3\" width=\"2.5\" height=\"10\" rx=\".5\" fill=\"currentColor\" + x=\"9\" y=\"3\" width=\"2.5\" height=\"10\" rx=\".5\" fill=\"currentColor\"", Shapes(playing, "Pause"));
    }

    /// <summary>The timeline takes what the controls leave, so none of them may change its width: not with "Live", and not with the number of new commits.</summary>
    [Fact]
    public void The_number_of_new_commits_takes_no_room_from_the_timeline()
    {
        Assert.Matches("__unseen \\{[^}]*position: absolute;", Component(".css"));
        Assert.Contains("class=\"btn btn-sm text-nowrap flex-shrink-0 position-relative ", Component(""), StringComparison.Ordinal);
    }

    /// <summary>The name is what a press does. In Live the button is grey, also on the way to the newest commit: a new commit changes nothing of it.</summary>
    [Theory]
    [MemberData(nameof(PlayStates))]
    public async Task Play_and_pause_are_one_button(string state, string name, string icon, string classes, bool isGrey)
    {
        var (html, _) = await RenderAsync(StatusOf(state));
        var steps = Regex.Matches(StepsOf(html), "<button[^>]*>[\\s\\S]*?</button>").Select(m => m.Value).ToList();
        Assert.Equal(6, steps.Count);
        var button = steps[2];
        Assert.Contains($"aria-label=\"{name}\"", button, StringComparison.Ordinal);
        Assert.Contains($"class=\"{classes}\"", button, StringComparison.Ordinal);
        Assert.Contains($"aria-disabled=\"{(isGrey ? "true" : "false")}\"", button, StringComparison.Ordinal);
        Assert.Equal(icon == "bars" ? 2 : 0, Regex.Count(button, "<rect "));
        Assert.Equal(icon == "bars" ? 0 : 1, Regex.Count(button, "<path "));
        Assert.DoesNotContain("aria-pressed", string.Concat(steps), StringComparison.Ordinal); // the name says it
    }

    public static TheoryData<string, string, string, string, bool> PlayStates => new()
    {
        // .btn-sm.btn-outline-secondary (app.css) has no background, also when it is active.
        { "playing", "Pause", "bars", "btn btn-sm btn-secondary active", false },
        { "paused", "Play", "triangle", "btn btn-sm btn-outline-secondary", false },
        { "live", "Play", "triangle", "btn btn-sm btn-outline-secondary", true },
        { "catching up", "Play", "triangle", "btn btn-sm btn-outline-secondary", true },
        { "now with live off", "Play", "triangle", "btn btn-sm btn-outline-secondary", true },
        { "the newest commit", "Play", "triangle", "btn btn-sm btn-outline-secondary", false },
        { "a first story at its last commit", "Pause", "bars", "btn btn-sm btn-secondary active", false },
        { "no commits", "Play", "triangle", "btn btn-sm btn-outline-secondary", true },
    };

    private static BranchActivityTimelineStatus StatusOf(string state) => state switch
    {
        "playing" => Playing,
        "paused" => Paused,
        "live" => AtNow,
        "catching up" => AtNow with { AtEnd = false },
        "now with live off" => AtNowWithLiveOff,
        "the newest commit" => AtTheNewestCommit,
        "a first story at its last commit" => Playing with { IsNow = true, AtEnd = true },
        "no commits" => WithoutCommits,
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    /// <summary>Two buttons in two branches are two elements for Blazor: the one with the focus would go, and the focus with it.</summary>
    [Fact]
    public void Play_and_pause_are_one_element_that_keeps_the_focus()
    {
        var steps = StepsOf(Component(""));
        Assert.Equal(6, Regex.Count(steps, "<button\\b"));
        Assert.DoesNotMatch("@key|@if|@switch", steps);
        Assert.Contains("branch-activity-timeline__replay", steps, StringComparison.Ordinal);
    }

    /// <summary>Its icon is one of the font, so it needs the whole padding of the button.</summary>
    [Fact]
    public async Task Replay_does_not_get_the_padding_of_the_drawn_icons()
    {
        Assert.Contains(".branch-activity-timeline__row > .btn-group:first-child > .btn:not(.branch-activity-timeline__replay) {", Component(".css"), StringComparison.Ordinal);
        Assert.Matches("class=\"[^\"]*\\bbranch-activity-timeline__replay\"[^>]*aria-label=\"Replay\"", (await RenderAsync(Paused)).Html);
    }

    /// <summary>What is wider than the page is cut off, and the timeline stands last: without the line it was out of sight.</summary>
    [Fact]
    public void On_a_narrow_window_the_timeline_gives_way_and_then_has_a_line_of_its_own()
    {
        var css = Component(".css");
        Assert.Matches("__row \\{[^}]*flex-wrap: wrap;", css);
        Assert.Matches("__scrubber \\{[^}]*flex: 1 1 0;[^}]*min-width: 4rem;", css);
    }

    [Fact]
    public async Task Every_button_raises_its_own_event()
    {
        var (_, paused) = await RenderAsync(Paused, async r =>
        {
            foreach (var label in Labels)
                await r.ClickLabelledAsync(label);
            await r.ClickLabelledAsync("Speed 1x");
            await r.ClickAsync("4x");
        });
        Assert.Equal(["OnFirst", "OnPrevious", "OnPlay", "OnReplay", "OnNext", "OnLast", "speed 4"], paused);
    }

    [Fact]
    public async Task While_it_plays_the_button_pauses() =>
        Assert.Equal(["OnPause"], (await RenderAsync(Playing, page => page.ClickLabelledAsync("Pause"))).Raised);

    /// <summary>Also "play" would do something: it ends the walk from file to file.</summary>
    [Theory]
    [InlineData("live")]
    [InlineData("catching up")]
    [InlineData("now with live off")]
    public async Task At_now_a_press_on_play_raises_nothing_and_the_button_names_live(string state)
    {
        var (html, raised) = await RenderAsync(StatusOf(state), page => page.ClickLabelledAsync("Play"));
        Assert.Empty(raised);
        Assert.Equal("There is nothing to play here. The Live button switches Live on and off.", PlayTitle(html));
    }

    [Fact]
    public async Task The_button_names_the_key_where_the_key_does_the_same()
    {
        Assert.Equal("Play from here (Space)", PlayTitle((await RenderAsync(Paused)).Html));
        Assert.Equal("Pause at this commit (Space)", PlayTitle((await RenderAsync(Playing)).Html));
        Assert.Equal("Go to Now (Space)", PlayTitle((await RenderAsync(AtTheNewestCommit)).Html));
    }

    private static string PlayTitle(string html) => Regex.Match(html, "<button[^>]*title=\"(?<title>[^\"]*)\" aria-label=\"(Play|Pause)\"").Groups["title"].Value;

    /// <summary>The state changed and the browser still shows the button from before: the press does what the person read on it, and never the opposite.</summary>
    [Fact]
    public async Task A_press_does_what_the_button_showed()
    {
        var (_, raised) = await RenderAsync(Paused, async page =>
        {
            var browser = new TaskCompletionSource();
            page.BrowserShows = browser.Task;
            var play = page.KeptClickLabelled("Play");
            await play();
            await page.SetParametersAsync(new() { ["Status"] = Playing });
            Assert.Contains("aria-label=\"Pause\"", await page.HtmlAsync(), StringComparison.Ordinal);
            await play(); // the second of two fast presses
            var pause = page.KeptClickLabelled("Pause");
            await page.SetParametersAsync(new() { ["Status"] = Paused });
            await pause();
            browser.SetResult();
        });
        Assert.Equal(["OnPlay", "OnPlay", "OnPause"], raised);
    }

    [Fact]
    public async Task The_live_button_says_whether_it_is_on()
    {
        var (paused, _) = await RenderAsync(Paused);
        Assert.Matches("<button[^>]*title=\"Go to Now and follow new commits and saved files \\(L\\)\"[^>]*aria-pressed=\"false\"", paused);
        Assert.Matches("<button[^>]*btn-outline-secondary[^>]*>\\s*<i class=\"bi bi-broadcast\"", paused);

        var (live, _) = await RenderAsync(AtNow);
        Assert.Matches("<button[^>]*title=\"New commits and saved files move the map. Press to stay at Now without that.\"[^>]*aria-pressed=\"true\"", live);
        // Blue while it is on, as the other buttons of that color.
        Assert.Matches("<button[^>]*btn-primary[^>]*>\\s*<i class=\"bi bi-broadcast\"", live);
        // It is one switch: the state is in aria-pressed, never in the name. The name is not visible, and after it comes the number of new
        // commits that the browser writes. A label would hide that.
        foreach (var html in new[] { paused, live })
            Assert.Matches("bi-broadcast\"[^>]*></i><span class=\"visually-hidden\"[^>]*>Go live</span>\\s*<span class=\"badge [^>]*></span><span class=\"visually-hidden\" data-activity-timeline=\"unseenText\"", html);
        Assert.DoesNotMatch("aria-label=\"(Go live|Live)", paused + live);
    }

    /// <summary>One button with the look of two: the speed and an arrow, and the whole of it opens the menu.</summary>
    [Fact]
    public async Task The_speed_is_one_button_with_an_arrow_and_says_its_value()
    {
        var html = (await RenderAsync(Paused with { Speed = 8 })).Html;
        var speed = Regex.Match(html, "<button[^>]*aria-label=\"Speed 8x\"[^>]*>(?<parts>[\\s\\S]*?)</button>");
        Assert.Matches("title=\"Speed\"[^>]*aria-haspopup=\"menu\"[^>]*aria-expanded=\"false\"", speed.Value);
        Assert.Matches("</button>\\s*</div>\\s*<button[^>]*>\\s*<i class=\"bi bi-broadcast\"", html); // Live is the next one
        Assert.Equal(["btn btn-sm btn-outline-secondary branch-activity-menu__value 8x", "btn btn-sm btn-outline-secondary dropdown-toggle dropdown-toggle-split gm-split-toggle "],
            Regex.Matches(speed.Groups["parts"].Value, "<span class=\"(?<class>[^\"]*)\"[^>]*>(?<text>[^<]*)</span>").Select(p => p.Groups["class"].Value + " " + p.Groups["text"].Value));
        // As wide as the widest speed, so that the chosen one moves nothing beside it, and the menu is only as wide as its entries, also when that is narrower than the button.
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "branch-activity.css"));
        Assert.Matches("__value \\{\\s*min-width: calc\\(2ch \\+ 1rem \\+ 2px\\);[^}:]*\\}", css);
        Assert.Matches("\\.branch-activity-menu__button ~ \\.dropdown-menu \\{\\s*width: max-content;\\s*min-width: 0;", css);
    }

    [Fact]
    public async Task The_speeds_open_upwards_without_a_check_mark_and_the_chosen_one_is_named()
    {
        Assert.DoesNotContain("role=\"menu\"", (await RenderAsync(Paused)).Html);
        var open = "";
        var (_, raised) = await RenderAsync(Paused with { Speed = 2 }, async r =>
        {
            await r.ClickLabelledAsync("Speed 2x");
            open = await r.HtmlAsync();
            await r.ClickAsync("8x");
            Assert.DoesNotContain("role=\"menu\"", await r.HtmlAsync());
        });

        Assert.Equal(["speed 8"], raised);
        Assert.Matches("aria-label=\"Speed 2x\"[^>]*aria-haspopup=\"menu\"[^>]*aria-expanded=\"true\"", open);
        Assert.Matches("<ul class=\"dropdown-menu show [^\"]*gm-split-menu--up\"[^>]*role=\"menu\"[^>]*tabindex=\"-1\"", open);
        Assert.Equal(["1x false", "2x true", "4x false", "8x false"],
            Regex.Matches(open, "role=\"menuitemradio\" aria-checked=\"(?<on>\\w+)\"[^>]*>\\s*(?<name>[\\w.]+)").Select(m => m.Groups["name"].Value + " " + m.Groups["on"].Value));
        // The button says which one is chosen, and a screen reader hears it in the menu too.
        Assert.DoesNotContain("<i", Regex.Match(open, "<ul[^>]*role=\"menu\"[\\s\\S]*?</ul>").Value, StringComparison.Ordinal);
        Assert.Matches("branch-activity-menu__value\">2x</span>", open);
        Assert.Matches("gm-split-menu--up \\{[^}]*top: auto;[^}]*bottom: 100%;", File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "split-button.css")));
    }

    private static readonly Func<IReadOnlyDictionary<string, object?>, bool> SpeedControl = attributes => (attributes.GetValueOrDefault("class") as string)?.StartsWith("dropup", StringComparison.Ordinal) == true;

    [Fact]
    public async Task The_speeds_close_with_escape_and_the_button_and_nothing_is_chosen()
    {
        var (_, raised) = await RenderAsync(Paused, async r =>
        {
            foreach (var close in new Func<Task>[] { () => r.PressAsync("Escape", SpeedControl), () => r.ClickLabelledAsync("Speed 1x") })
            {
                await r.ClickLabelledAsync("Speed 1x");
                await r.PressAsync("a", SpeedControl);
                Assert.Contains("role=\"menu\"", await r.HtmlAsync());
                await close();
                Assert.DoesNotContain("role=\"menu\"", await r.HtmlAsync());
            }
        });
        Assert.Empty(raised);

        // Before there is a playback nothing opens, and on an empty map nothing can be pressed.
        await RenderAsync(new(), async r =>
        {
            await r.ClickLabelledAsync("Speed 1x");
            Assert.DoesNotContain("role=\"menu\"", await r.HtmlAsync());
        }, isWaiting: true);
        Assert.Matches("<button[^>]*aria-label=\"Speed 1x\"[^>]*\\sdisabled", (await RenderAsync(new())).Html);
    }

    /// <summary>What is not there yet is grey, also in the controls that are components of their own.</summary>
    [Fact]
    public void All_controls_are_grey_while_there_is_no_playback() =>
        Assert.Matches("__row ::deep :is\\(\\.btn\\[aria-disabled=\"true\"\\], \\[aria-disabled=\"true\"\\] > \\.btn\\) \\{\\s*opacity: 0\\.65;", Component(".css"));

    [Fact]
    public async Task The_details_have_room_above_them_and_the_time_is_as_bright_as_the_subject()
    {
        Assert.Matches("<span class=\"[^\"]*branch-activity-timeline__time[^\"]*\" data-activity-timeline=\"time\"", (await RenderAsync(Paused)).Html);
        Assert.Matches("__time,\\s*\\.branch-activity-timeline__subject \\{\\s*color: var\\(--text-primary\\);", Component(".css"));
        Assert.Matches("__position \\{[^}]*margin-top: 0\\.375rem;[^}]*min-height: 1\\.5em;", Component(".css"));
    }

    /// <summary>The page shows something of its own there, with Live on and off. Then the note is gone, and nothing refers to it.</summary>
    [Fact]
    public async Task The_corner_is_in_the_place_of_the_note()
    {
        foreach (var status in new[] { AtNow, AtNowWithLiveOff, Paused })
        {
            var (html, _) = await RenderAsync(status, more: new() { ["Corner"] = (RenderFragment)(b => b.AddMarkupContent(0, "<b>M 10</b>")) });
            Assert.Matches("data-activity-timeline=\"subject\"[^>]*></bdi>\\s*<div class=\"[^\"]*ms-auto\"[^>]*><b>M 10</b></div>\\s*</div>", html);
            Assert.DoesNotContain("New commits appear here", html, StringComparison.Ordinal);
            Assert.DoesNotContain("aria-describedby", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_timeline_without_a_map_says_why()
    {
        const string Why = "The histories could not be opened.";
        Assert.Contains($"aria-label=\"Playback\" title=\"{Why}\"", (await RenderAsync(new(), isUnavailable: true, more: new() { ["UnavailableReason"] = Why })).Html, StringComparison.Ordinal);
        Assert.DoesNotContain(Why, (await RenderAsync(Paused, more: new() { ["UnavailableReason"] = Why })).Html, StringComparison.Ordinal);
    }

    /// <summary>The subject goes to the right end of its line when nothing comes after it.</summary>
    [Fact]
    public async Task The_subject_is_on_the_right_when_there_is_no_note()
    {
        static string LineOf(string html) => Regex.Match(html, "<div class=\"branch-activity-timeline__position[\\s\\S]*?</div>").Value;
        Assert.Matches("data-activity-timeline=\"subject\"[^>]*></bdi>\\s*</div>", LineOf((await RenderAsync(Paused)).Html));
        Assert.Matches("data-activity-timeline=\"subject\"[^>]*></bdi>\\s*<span class=\"[^\"]*ms-auto\"[^>]*>New commits appear here</span>\\s*</div>", LineOf((await RenderAsync(AtNow)).Html));
        Assert.Matches("__subject:last-child \\{\\s*margin-left: auto;\\s*\\}", Component(".css"));
        // A long one is shortened, and pushes nothing.
        Assert.Matches("__subject \\{[^}]*overflow: hidden;[^}]*text-overflow: ellipsis;[^}]*\\}", Component(".css"));
        Assert.Matches("__subject \\{[^}]*flex: 0 1 auto;[^}]*min-width: 0;", Component(".css"));
    }

    private static readonly BranchActivityTimelineStatus Playing = Paused with { State = BranchActivityPlaybackState.Playing, IsPlaying = true };

    private static readonly BranchActivityTimelineStatus AtNow = Paused with { State = BranchActivityPlaybackState.Live, IsNow = true, IsPlaying = true, AtEnd = true };

    private static readonly BranchActivityTimelineStatus AtNowWithLiveOff = Paused with { IsNow = true, Live = false, AtEnd = true };

    private static readonly BranchActivityTimelineStatus AtTheNewestCommit = Paused with { AtEnd = true };

    /// <summary>As the playback has it: Now is the one stop, and Live is on or off.</summary>
    private static readonly BranchActivityTimelineStatus WithoutCommits = new() { IsNow = true };

    [Fact]
    public async Task At_the_newest_commit_there_is_nothing_to_play_and_it_says_that_new_ones_appear()
    {
        const string Note = "New commits appear here";
        var (end, _) = await RenderAsync(AtNow);
        Assert.Matches("aria-label=\"Play\"[^>]*aria-disabled=\"true\"", end);
        // Why it is grey is said to who does not see the note.
        var note = Regex.Match(end, "aria-label=\"Play\"[^>]*aria-describedby=\"(?<id>[^\"]+)\"").Groups["id"].Value;
        Assert.Matches($"id=\"{note}\"[^>]*>{Note}</span>", end);
        Assert.NotEmpty(note);

        // On the way to it, before it, at the newest commit, and at Now with Live off.
        foreach (var (status, name, isGrey) in new[] { (AtNow with { AtEnd = false }, "Play", "true"), (Playing, "Pause", "false"), (AtTheNewestCommit, "Play", "false"), (AtNowWithLiveOff, "Play", "true") })
        {
            var (html, _) = await RenderAsync(status);
            Assert.Matches($"aria-label=\"{name}\"[^>]*aria-disabled=\"{isGrey}\"", html);
            Assert.DoesNotContain(Note, html);
            Assert.DoesNotContain("aria-describedby", html);
        }
    }

    [Fact]
    public async Task Until_the_playback_can_do_something_the_controls_are_there_and_grey_and_raise_nothing()
    {
        var (html, raised) = await RenderAsync(new(), async page =>
        {
            foreach (var label in Labels)
                await page.ClickLabelledAsync(label);
            await PressLiveAsync(page);
        }, isWaiting: true);
        Assert.Empty(raised);
        // Not disabled: who has the focus on one keeps it, and it works with the first status.
        Assert.Equal(8, Regex.Count(html, "<button\\b[^>]*aria-disabled=\"true\""));
        Assert.DoesNotMatch("<button\\b[^>]*\\sdisabled", html);

        // Everything that takes place later has it already.
        static List<string> Elements(string page) => Regex.Matches(page, "<(\\w+)[^>]*?(?:class=\"([^\"]*)\")").Select(m => m.Groups[1].Value + " " + m.Groups[2].Value).ToList();
        Assert.Equal(Elements((await RenderAsync(Paused)).Html), Elements(html));
    }

    private static Task PressLiveAsync(ComponentTestRenderer page) => page.ClickWhereAsync(attributes => attributes.ContainsKey("aria-pressed") && !attributes.ContainsKey("aria-label") && ((string)attributes["class"]!).StartsWith("btn ", StringComparison.Ordinal));

    [Fact]
    public async Task Live_is_a_switch_also_without_commits()
    {
        Assert.Equal(["OnPause"], (await RenderAsync(AtNow, PressLiveAsync)).Raised);
        Assert.Equal(["OnGoLive"], (await RenderAsync(AtNowWithLiveOff, PressLiveAsync)).Raised);
        Assert.Equal(["OnGoLive"], (await RenderAsync(AtTheNewestCommit, PressLiveAsync)).Raised);
        // Without commits it is the choice alone.
        Assert.Equal(["OnPause"], (await RenderAsync(WithoutCommits, PressLiveAsync)).Raised);
        Assert.Equal(["OnGoLive"], (await RenderAsync(WithoutCommits with { Live = false }, PressLiveAsync)).Raised);
    }

    [Fact]
    public async Task One_place_speaks_politely()
    {
        var (html, _) = await RenderAsync(Paused);
        Assert.Single(Regex.Matches(html, "role=\"status\"|aria-live="));
    }

    [Fact]
    public async Task At_the_ends_the_buttons_keep_the_focus_and_without_commits_nothing_can_be_pressed()
    {
        var (start, _) = await RenderAsync(Paused with { AtStart = true });
        foreach (var label in new[] { "First commit", "Previous commit" })
            Assert.Matches($"aria-label=\"{label}\"[^>]*aria-disabled=\"true\"", start);
        // After the newest commit there is one more stop, and a first story is not there while its last commit is shown.
        foreach (var label in new[] { "Next commit", "Now" })
        {
            foreach (var status in new[] { AtNow, AtNowWithLiveOff })
                Assert.Matches($"aria-label=\"{label}\"[^>]*aria-disabled=\"true\"", (await RenderAsync(status)).Html);
            foreach (var status in new[] { AtTheNewestCommit, Playing with { IsNow = true, AtEnd = true }, AtNow with { AtEnd = false } })
                Assert.Matches($"aria-label=\"{label}\"[^>]*aria-disabled=\"false\"", (await RenderAsync(status)).Html);
        }
        Assert.DoesNotMatch("<(button|input|select)[^>]*\\sdisabled", start);

        // Only Live is left then: Now is the one stop.
        var (empty, _) = await RenderAsync(WithoutCommits);
        Assert.Equal(Regex.Count(empty, "<(button|input|select)\\b") - 1, Regex.Count(empty, "<(button|input|select)\\b[^>]*\\sdisabled"));
        Assert.DoesNotMatch("aria-pressed=\"true\"[^>]*\\sdisabled", empty);
    }

    [Fact]
    public async Task Every_control_has_a_name_and_no_button_wraps()
    {
        var (html, _) = await RenderAsync(Paused);

        foreach (Match control in Regex.Matches(html, "<(input|select)\\b[^>]*>"))
            Assert.Contains("aria-label=", control.Value);
        foreach (Match button in Regex.Matches(html, "<button\\b(?<attributes>[^>]*)>(?<content>.*?)</button>", RegexOptions.Singleline))
            Assert.Contains(Regex.Replace(button.Groups["content"].Value, "<[^>]*>", "").Trim().Length > 0 ? "text-nowrap" : "aria-label=", button.Groups["attributes"].Value);
    }

    [Fact]
    public void What_the_browser_writes_is_never_rendered_from_a_value()
    {
        var elements = Regex.Matches(Component(""), "<[^>]*data-activity-timeline=\"(?<name>\\w+)\"[^>]*>(?<content>[^<]*)").ToList();

        Assert.Equal(["unseen", "unseenText", "density", "borders", "range", "count", "time", "repository", "subject", "announcement"], elements.Select(m => m.Groups["name"].Value));
        Assert.All(elements, m => Assert.Empty(m.Groups["content"].Value.Trim()));
        Assert.All(elements, m => Assert.DoesNotContain("@", m.Value.Replace("disabled=\"@IsEmpty\"", "", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_component_and_the_playback_have_the_same_speeds_and_status()
    {
        var scripts = PlaybackScripts.Create().Run("var p = P.create({ speed: 2 }); P.open(p, gmLoaded([gmStory(gmEven(9))]), { position: 4, unseen: [7, 8] });");

        Assert.Equal([1, 2, 4, 8], BranchActivityTimeline.Speeds);
        Assert.Equal(BranchActivityTimeline.Speeds, scripts.Get<double[]>("P.SPEEDS"));
        Assert.Equal(
            new BranchActivityTimelineStatus { State = BranchActivityPlaybackState.Paused, IsNow = false, Live = true, StepCount = 9, AtStart = false, AtEnd = false, Speed = 2 },
            scripts.Get<BranchActivityTimelineStatus>("P.status(p)"));
        Assert.Equal(
            typeof(BranchActivityTimelineStatus).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Where(n => n != "equalityContract").Order(),
            scripts.Get<string[]>("Object.keys(P.status(p))").Order());
        // The states are the same.
        var names = Regex.Matches(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-playback.js")), "'(Idle|Playing|Paused|Seeking|Live)'").Select(m => m.Groups[1].Value);
        Assert.Equal(Enum.GetNames<BranchActivityPlaybackState>().Order(), names.Distinct().Order());
    }

    // The script of the component, on a stand-in for its elements.

    private const string Page = """
        function gmElement() {
            var listeners = [];
            return { attributes: {}, writes: 0, text: '', value: '0', max: '0', get textContent() { return this.text; }, set textContent(v) { this.text = v; this.writes++; },
                set innerHTML(v) { throw new Error('markup'); }, setAttribute(n, v) { this.attributes[n] = v; }, listeners: listeners,
                addEventListener(t, h) { listeners.push([t, h]); }, removeEventListener(t, h) { var i = listeners.findIndex(function (l) { return l[0] === t && l[1] === h; }); if (i < 0) throw new Error(t); listeners.splice(i, 1); },
                fire(t, e) { listeners.slice().forEach(function (l) { if (l[0] === t) l[1](e || {}); }); } };
        }
        var page = gmElement(), parts = {}, calls = [];
        // The window: 900 high, and what it has of the timeline. `corner` is what the message corner reads.
        var view = page.defaultView = gmElement(), sized = [], measured = 0, corner = {}, box = { top: 800, bottom: 900, height: 100 };
        view.innerHeight = 900;
        view.ResizeObserver = function (act) { var on = false; sized.push(function () { if (on) act(); }); this.observe = function () { on = true; act(); }; this.disconnect = function () { on = false; }; };
        page.documentElement = { style: { setProperty: function (n, v) { corner[n] = v; }, removeProperty: function (n) { delete corner[n]; } } };
        function gmScroll(hasTimeline) { view.fire('scroll', { target: { contains: function (e) { return hasTimeline && e === root; } } }); return JSON.stringify(corner); }
        function gmPlace(top, height) { box = { top: top, bottom: top + height, height: height }; }
        function gmSized() { sized.forEach(function (act) { act(); }); return JSON.stringify(corner); }
        var root = { ownerDocument: page, isConnected: true, getBoundingClientRect: function () { measured++; return box; }, querySelector(s) { var n = /^\[data-activity-timeline="(\w+)"\]$/.exec(s)[1]; return parts[n] = parts[n] || gmElement(); } };
        var escape = { key: 'Escape', preventDefault() {}, stopPropagation() {} };
        function move(value) { parts.range.value = String(value); parts.range.fire('input'); }
        function release(value) { page.fire('pointerup'); parts.range.value = String(value); parts.range.fire('change'); }
        function info(position, more) { return Object.assign({ position: position, stepCount: 340, time: 1700000000, repository: 'api', subject: 'Fix ' + position, author: 'Ada', sha: 'a' }, more || {}); }
        function drag(values) { parts.range.fire('pointerdown'); values.forEach(function (v) { parts.range.value = String(v); parts.range.fire('input'); }); }
        function gmCalls() { var c = calls.join(' '); calls = []; return c; }
        """;

    private const string Mount = """
        var active = false, timeline; // whether the playback has a drag, as in activity-playback.js
        function gmMount() { timeline = mount(root, { begin() { active = true; calls.push('begin'); return true; }, preview(n) { calls.push(n); return active; },
            commit() { var was = active; active = false; calls.push('commit'); return was; }, cancel() { var was = active; active = false; calls.push('cancel'); return was; } }); }
        """;

    private static Engine Browser(bool mounted = true)
    {
        var engine = new Engine();
        engine.Execute("var window = globalThis;");
        foreach (var name in new[] { "model", "layout", "scene" })
            engine.Execute(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", $"activity-{name}.js")));
        engine.Execute(Component(".js").Replace("\nexport ", "\n", StringComparison.Ordinal));
        engine.Execute(Page);
        engine.Execute(Mount);
        if (mounted)
            engine.Execute("gmMount();");
        return engine;
    }

    private static string Text(Engine browser, string expression) => browser.Evaluate($"String({expression})").AsString();

    [Fact]
    public void Dragging_stays_in_the_browser_and_ends_once()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(12), { playing: false, now: 0 }); drag([13, 14, 200]); timeline.show(info(100), { playing: false, now: 1 }); var during = parts.range.value + ' ' + parts.count.text;");
        Assert.Equal("200 100 of 340", Text(browser, "during")); // the text follows, the thumb stays under the hand

        browser.Execute("page.fire('pointerup'); parts.range.fire('change');");
        Assert.Equal("begin 13 14 200 commit", Text(browser, "gmCalls()"));

        // Back to where it began: the browser raises no change event.
        browser.Execute("drag([150, 200]); page.fire('pointerup');");
        Assert.Equal("begin 150 200 commit", Text(browser, "gmCalls()"));

        // A key.
        browser.Execute("parts.range.value = '201'; parts.range.fire('input'); parts.range.fire('change'); page.fire('pointerup');");
        Assert.Equal("begin 201 commit", Text(browser, "gmCalls()"));

        // A click elsewhere on the page.
        browser.Execute("page.fire('pointerup'); page.fire('pointercancel'); page.fire('keydown', { key: 'Escape' });");
        Assert.Equal("", Text(browser, "gmCalls()"));
    }

    [Fact]
    public void Escape_and_a_lost_pointer_go_back()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(12), { playing: false, now: 0 }); var stopped = 0, e = { key: 'Escape', preventDefault() { stopped++; }, stopPropagation() { stopped++; } }; drag([99]); page.fire('keydown', e); parts.range.fire('change'); page.fire('pointerup');");
        Assert.Equal("begin 99 cancel", Text(browser, "gmCalls()"));
        Assert.Equal("12 2", Text(browser, "parts.range.value + ' ' + stopped"));

        browser.Execute("drag([50]); page.fire('pointercancel');");
        Assert.Equal("begin 50 cancel", Text(browser, "gmCalls()"));
    }

    [Fact]
    public void Text_from_git_is_only_ever_text()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(3, { subject: '<img src=x onerror=1>\\u202Egnp.exe\\n' + 'x'.repeat(5000), repository: 'a\\u0007b' }), { playing: false, now: 0 });");

        // As on the map: a character that turns the direction is one visible sign, and a control character a space.
        Assert.StartsWith("<img src=x onerror=1>\uFFFDgnp.exe x", Text(browser, "parts.subject.text"), StringComparison.Ordinal);
        Assert.True(browser.Evaluate("parts.subject.text.length <= 200 && parts.range.attributes['aria-valuetext'].length < 300").AsBoolean());
        Assert.Equal("a b", Text(browser, "parts.repository.text"));
        Assert.DoesNotContain("\u202E", Text(browser, "parts.range.attributes['aria-valuetext'] + parts.subject.title + parts.announcement.text"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_start_no_commits_and_a_date_that_is_none_have_words()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(0, { time: null, repository: '', subject: '' }), { playing: false, now: 0 });");
        Assert.Equal("0 of 340, Start of the branch", Text(browser, "parts.range.attributes['aria-valuetext']"));
        browser.Execute("timeline.show(info(1, { time: 1e15 }), { playing: false, now: 0 });");
        Assert.Equal("1 of 340, api, Fix 1", Text(browser, "parts.range.attributes['aria-valuetext']"));
        browser.Execute("timeline.show({ position: 0, stepCount: 0, time: null, repository: '', subject: '' }, { playing: false, now: 0 });");
        Assert.Equal("Now", Text(browser, "parts.range.attributes['aria-valuetext']"));
    }

    [Fact]
    public void Now_is_the_stop_after_the_newest_commit_and_names_no_commit()
    {
        var browser = Browser();
        const string All = "[parts.range.value, parts.range.max, parts.range.attributes['aria-valuetext'], parts.count.text, parts.time.text, parts.repository.text, parts.subject.text, parts.subject.title, parts.announcement.text].join('|')";
        browser.Execute("timeline.show(info(340, { isNow: true }), { playing: false, now: 0 });");
        Assert.Equal("341|341|Now|Now|||||Now", Text(browser, All));
        // The newest commit has its own stop, and all of its text.
        browser.Execute("timeline.show(info(340, { time: null }), { playing: false, now: 6000 });");
        Assert.Equal("340|341|340 of 340, api, Fix 340|340 of 340||api|Fix 340|Fix 340|340 of 340, api, Fix 340", Text(browser, All));
        // Its End key goes to Now, and Escape takes it back.
        browser.Execute("drag([341]); page.fire('keydown', escape);");
        Assert.Equal("begin 341 cancel 340", Text(browser, "gmCalls() + ' ' + parts.range.value"));
        browser.Execute("timeline.show({ position: 0, stepCount: 0, isNow: true, time: null, repository: '', subject: '' }, { playing: false, now: 0 });");
        Assert.Equal("0|0|Now", Text(browser, "[parts.range.value, parts.range.max, parts.count.text].join('|')"));
    }

    [Fact]
    public void A_screen_reader_is_not_told_every_step()
    {
        var browser = Browser();
        browser.Execute("for (var i = 0; i < 100; i++) timeline.show(info(i), { playing: true, now: i * 200 }); var played = parts.announcement.writes; timeline.show(info(200), { playing: false, now: 20001 });");
        Assert.Equal("4", Text(browser, "played")); // 20 seconds
        Assert.Contains("200 of 340", Text(browser, "parts.announcement.text"));

        browser.Execute("page.activeElement = parts.range; timeline.show(info(201), { playing: false, now: 30000 });");
        Assert.DoesNotContain("201", Text(browser, "parts.announcement.text"));
    }

    [Fact]
    public void The_background_is_drawn_and_dispose_takes_every_listener_away()
    {
        // Now is the fifth stop of four commits, so the commits take four of five parts.
        var browser = Browser();
        browser.Execute("timeline.setTrack({ stepCount: 4, levels: [1000, 0, 500, 1], borders: [2] });");
        Assert.Equal("M0.0 100V20.0H200.0V100ZM400.0 100V60.0H600.0V100ZM600.0 100V99.9H800.0V100Z", Text(browser, "parts.density.attributes.d"));
        Assert.Equal("M400.0 0V100 5", Text(browser, "parts.borders.attributes.d + ' ' + parts.range.max"));
        browser.Execute("timeline.setTrack({ stepCount: 0, levels: [], borders: [] });");

        Assert.True(browser.Evaluate("page.listeners.length + parts.range.listeners.length > 0").AsBoolean());
        browser.Execute("timeline.dispose();");
        Assert.Equal("0", Text(browser, "page.listeners.length + parts.range.listeners.length"));
    }

    [Fact]
    public void After_escape_the_hand_that_still_holds_the_thumb_moves_nothing()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(12), { playing: false, now: 0 }); drag([99]); page.fire('keydown', escape); gmCalls(); move(120); var held = parts.range.value; move(130); release(131);");
        Assert.Equal("12 ,12", Text(browser, "held + ' ' + gmCalls() + ',' + parts.range.value"));

        // The next drag and the next key are new.
        browser.Execute("drag([50]); release(50); move(51); parts.range.fire('change');");
        Assert.Equal("begin 50 commit begin 51 commit", Text(browser, "gmCalls()"));

        // Escape during a key press holds nothing: there is no pointer that would be let go.
        browser.Execute("move(60); page.fire('keydown', escape); parts.range.fire('change'); move(61); parts.range.fire('change');");
        Assert.Equal("begin 60 cancel begin 61 commit 61", Text(browser, "gmCalls() + ' ' + parts.range.value"));
    }

    [Fact]
    public void After_escape_and_a_release_nobody_saw_the_next_key_counts()
    {
        var browser = Browser();
        // Let go outside the window, for example: no pointerup comes.
        browser.Execute("timeline.show(info(12), { playing: false, now: 0 }); drag([99]); page.fire('keydown', escape); gmCalls(); page.fire('keydown', { key: 'Shift' }); move(98); var held = gmCalls();");
        browser.Execute("page.fire('keydown', { key: 'ArrowRight' }); move(13); parts.range.fire('change');");

        Assert.Equal("|begin 13 commit|13|0", Text(browser, "held + '|' + gmCalls() + '|' + parts.range.value + '|' + page.listeners.length"));
    }

    [Fact]
    public void A_drag_that_is_cut_off_from_outside_commits_nothing_when_the_pointer_is_let_go()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(12), { playing: false, now: 0 }); timeline.cancel(); drag([99]); timeline.cancel(); move(98); release(98);");
        Assert.Equal("begin 99 cancel 12", Text(browser, "gmCalls() + ' ' + parts.range.value"));

        // The release was never seen: the next click anywhere moves nothing, and the thumb can be taken again.
        browser.Execute("drag([50]); timeline.cancel(); page.fire('pointerup');");
        Assert.Equal("begin 50 cancel", Text(browser, "gmCalls()"));
        browser.Execute("drag([51]); release(51);");
        Assert.Equal("begin 51 commit", Text(browser, "gmCalls()"));
    }

    [Fact]
    public void A_command_that_ended_the_drag_ends_it_for_the_hand_too()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(12), { playing: false, now: 0 }); drag([99]); active = false; timeline.show(info(100), { playing: false, now: 1 }); gmCalls(); move(140); move(150); release(150);");
        Assert.Equal("140 100", Text(browser, "gmCalls() + ' ' + parts.range.value"));

        // Let go without another move.
        browser.Execute("drag([99]); active = false; timeline.show(info(98), { playing: false, now: 2 }); page.fire('pointerup'); parts.range.fire('change');");
        Assert.Equal("98", Text(browser, "parts.range.value"));

        // The playback goes on, and the thumb with it.
        browser.Execute("timeline.show(info(105), { playing: true, now: 3 });");
        Assert.Equal("105", Text(browser, "parts.range.value"));
    }

    [Fact]
    public void Dispose_during_a_drag_cancels_it()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(12), { playing: false, now: 0 }); drag([99]); timeline.dispose(); timeline.dispose(); page.fire('pointerup');");
        Assert.Equal("begin 99 cancel 12 0", Text(browser, "gmCalls() + ' ' + parts.range.value + ' ' + (page.listeners.length + parts.range.listeners.length)"));
    }

    [Fact]
    public void A_mount_nobody_disposes_leaves_nothing_on_the_page()
    {
        var browser = Browser();
        Assert.Equal("0", Text(browser, "page.listeners.length"));
        browser.Execute("drag([20]); var during = page.listeners.length; release(20);");
        Assert.Equal("true 0", Text(browser, "(during > 0) + ' ' + page.listeners.length"));

        // A press without a movement.
        browser.Execute("parts.range.fire('pointerdown'); page.fire('pointerup');");
        Assert.Equal("0 begin 20 commit", Text(browser, "page.listeners.length + ' ' + gmCalls()"));

        // The element goes away under the hand.
        browser.Execute("drag([30]); root.isConnected = false; page.fire('pointerup');");
        Assert.Equal("begin 30 cancel 0", Text(browser, "gmCalls() + ' ' + (page.listeners.length + parts.range.listeners.length)"));

        // Or between two steps.
        browser.Execute("root.isConnected = true; gmMount(); drag([30]); root.isConnected = false; timeline.show(info(31), { playing: true, now: 0 });");
        Assert.Equal("begin 30 cancel 0", Text(browser, "gmCalls() + ' ' + (page.listeners.length + parts.range.listeners.length)"));
    }

    [Fact]
    public void The_message_corner_is_lifted_above_the_controls_while_they_are_on_the_screen()
    {
        const string None = "{}";
        static string At(int height) => $$"""{"--gm-corner-lift":"{{height}}px"}""";
        var browser = Browser();
        Assert.Equal(At(100), Text(browser, "JSON.stringify(corner)"));

        // The controls take two lines, the window gets lower, the page is scrolled: always as high as they reach.
        Assert.Equal(At(141), Text(browser, "(gmPlace(759.5, 140.5), gmSized())"));
        Assert.Equal(At(241), Text(browser, "(view.innerHeight = 1000, view.fire('resize'), JSON.stringify(corner))"));
        Assert.Equal(At(40), Text(browser, "(gmPlace(960, 100), gmScroll(true))"));
        Assert.Equal(None, Text(browser, "(gmPlace(1200, 100), gmScroll(true))"));
        Assert.Equal(None, Text(browser, "(gmPlace(-300, 100), gmScroll(true))"));

        // A list that the controls are not in does not move them, so nothing is measured for it.
        Assert.Equal("0", Text(browser, "(measured = 0, gmScroll(false), measured)"));

        // The list of changes in place of the map, and back.
        Assert.Equal(At(100), Text(browser, "(gmPlace(900, 100), gmSized())"));
        Assert.Equal(None, Text(browser, "(gmPlace(0, 0), gmSized())"));
        Assert.Equal(At(100), Text(browser, "(gmPlace(900, 100), gmSized())"));

        browser.Execute("timeline.dispose();");
        Assert.Equal(None, Text(browser, "gmSized()"));
        Assert.Equal("0", Text(browser, "view.listeners.length"));
    }

    [Fact]
    public void Another_page_gets_the_corner_back_and_the_next_map_keeps_it()
    {
        var browser = Browser();
        // Another page came without a dispose: the browser says that the element has no size.
        Assert.Equal("{} 0", Text(browser, "(root.isConnected = false, gmPlace(0, 0), gmSized()) + ' ' + view.listeners.length"));

        // The map is started again: the new controls are there before the old ones are told.
        browser.Execute("root.isConnected = true; gmPlace(800, 100); gmMount(); var old = timeline; root = Object.assign({}, root); gmMount(); old.dispose();");
        Assert.Equal("""{"--gm-corner-lift":"100px"}""", Text(browser, "JSON.stringify(corner)"));
    }

    [Fact]
    public void While_two_controls_live_the_newest_one_places_the_corner()
    {
        var browser = Browser();
        // The old ones measure last, and another size than the new ones.
        browser.Execute("var old = timeline, before = box; root = Object.assign({}, root, { getBoundingClientRect: function () { return { top: 700, bottom: 900, height: 200 }; } }); gmMount(); box = { top: 850, bottom: 900, height: 50 }; sized[0]();");
        Assert.Equal("""{"--gm-corner-lift":"200px"}""", Text(browser, "JSON.stringify(corner)"));
        browser.Execute("view.fire('resize'); old.dispose();");
        Assert.Equal("""{"--gm-corner-lift":"200px"}""", Text(browser, "JSON.stringify(corner)"));

        // New ones that are not on the screen take the place of the old ones as well.
        browser.Execute("root = Object.assign({}, root, { getBoundingClientRect: function () { return { top: 0, bottom: 0, height: 0 }; } }); gmMount();");
        Assert.Equal("{}", Text(browser, "JSON.stringify(corner)"));
    }

    [Fact]
    public void Without_the_script_of_the_map_the_mount_says_what_is_missing()
    {
        var browser = Browser(mounted: false);
        browser.Execute("function gmError() { try { gmMount(); return ''; } catch (e) { return e.message; } } var kept = window.grayMoonActivity; window.grayMoonActivity = undefined; var none = gmError(); window.grayMoonActivity = {}; var part = gmError();");

        Assert.Contains("activity-scene.js", Text(browser, "none"), StringComparison.Ordinal);
        Assert.Equal(Text(browser, "none"), Text(browser, "part"));
        Assert.Equal("0", Text(browser, "page.listeners.length"));
    }

    [Fact]
    public void A_commit_without_a_text_has_none()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(3, { subject: null, repository: undefined, time: null }), { playing: false, now: 0 });");
        Assert.Equal("3 of 340||", Text(browser, "parts.range.attributes['aria-valuetext'] + '|' + parts.subject.text + '|' + parts.repository.text"));
    }

    [Fact]
    public void The_browser_writes_the_number_of_new_commits()
    {
        var browser = Browser();
        browser.Execute("function count(n) { timeline.show(info(3), { playing: false, now: 0, unseen: n }); return parts.unseen.text + '|' + parts.unseenText.text; }");

        Assert.Equal("12|, 12 new commits", Text(browser, "count(12)"));
        Assert.Equal("1|, 1 new commit", Text(browser, "count(1)"));
        Assert.Equal("|", Text(browser, "count(0)"));
    }

    [Fact]
    public void A_clock_that_goes_back_does_not_silence_the_position()
    {
        var browser = Browser();
        browser.Execute("timeline.show(info(3), { playing: true, now: 1e9 }); timeline.show(info(4), { playing: true, now: 10 });");
        Assert.Contains("4 of 340", Text(browser, "parts.announcement.text"), StringComparison.Ordinal);
    }

    /// <summary>The scrubber on the playback itself: the two agree about when a drag is over.</summary>
    [Fact]
    public void The_scrubber_and_the_playback_agree()
    {
        var scripts = PlaybackScripts.Create().Run(Component(".js").Replace("\nexport ", "\n", StringComparison.Ordinal)).Run(Page).Run("""
            var p = P.create({}), timeline = mount(root, { begin: function () { return P.beginSeek(p); }, preview: function (n) { return P.preview(p, n); }, commit: function () { return P.endSeek(p); }, cancel: function () { return P.cancelSeek(p); } }), t = 0;
            function frame() { var r = P.advance(p, t += 16); if (r.show) timeline.show(P.describe(p.model, r.position), { playing: P.isRunning(p), now: t, unseen: r.unseen }); }
            P.open(p, gmLoaded([gmStory(gmEven(30))]), { position: 5 }); frame(); var log = [];
            drag([9, 12]); frame(); P.next(p); frame(); move(20); frame(); log.push(gmState(p) + ' ' + parts.range.value); release(20); frame(); log.push(gmState(p) + ' ' + parts.range.value);
            drag([3]); frame(); release(3); frame(); log.push(gmState(p) + ' ' + parts.range.value);
            drag([25]); frame(); page.fire('keydown', escape); frame(); move(26); frame(); release(27); frame(); log.push(gmState(p) + ' ' + parts.range.value);
            """);

        Assert.Equal(["Paused 13 13", "Paused 13 13", "Paused 3 3", "Paused 3 3"], scripts.Get<string[]>("log"));
    }
}
