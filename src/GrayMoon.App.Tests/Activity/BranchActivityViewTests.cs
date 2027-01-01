using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Activity;

/// <summary>The view around the map: how the map starts and ends, what it is told, and what the page shows of its reports.</summary>
public sealed class BranchActivityViewTests
{
    private static readonly BranchActivityReport Open = new()
    {
        Phase = BranchActivityPhase.Open, RepositoryCount = 1, StepCount = 3, OutlineVersion = "a",
        Playback = new BranchActivityTimelineStatus { State = BranchActivityPlaybackState.Paused, StepCount = 3, AtStart = false, AtEnd = false },
        Moment = new BranchActivityCommit { Position = 2, RepositoryId = 1, Repository = "api", Sha = "0123456789", Subject = "Fix it", Author = "Ada", FileCount = 1 },
        Overview = new BranchActivityOverview { Totals = [0, 1, 2, 0, 0, 0] },
    };

    private static async Task<(MapFixture Fixture, List<object?> Raised)> StartAsync(Action<MapFixture>? prepare = null, Dictionary<string, object?>? more = null)
    {
        var fixture = await MapFixture.CreateAsync();
        prepare?.Invoke(fixture);
        var raised = new List<object?>();
        var parameters = new Dictionary<string, object?>
        {
            [nameof(BranchActivityView.WorkspaceId)] = fixture.Rig.Ctx.WorkspaceId,
            [nameof(BranchActivityView.ContextId)] = fixture.Rig.Workspace,
            [nameof(BranchActivityView.OnReviewRequested)] = EventCallback.Factory.Create<BranchActivityReview>(raised, r => raised.Add(r)),
            [nameof(BranchActivityView.OnSearchChanged)] = EventCallback.Factory.Create<BranchActivitySearch?>(raised, r => raised.Add(r)),
            [nameof(BranchActivityView.OnSearchRequested)] = EventCallback.Factory.Create(raised, () => raised.Add("search")),
        };
        foreach (var (name, value) in more ?? [])
            parameters[name] = value;
        await fixture.ShowAsync(parameters);
        return (fixture, raised);
    }

    /// <summary>Other parameters, as from the page around it.</summary>
    private static Task SetAsync(MapFixture fixture, params (string Name, object? Value)[] parameters) =>
        fixture.SetAsync(parameters.ToDictionary(p => p.Name, p => p.Value));

    [Fact]
    public async Task Everything_the_script_reports_has_a_place_in_dotnet_and_the_other_way_round()
    {
        var host = new HostScripts().Open().Run("host.pause(); host.goTo(2, 'web2'); host.select(1, ''); host.search('web'); host.setPending([{ repositoryId: 1, count: 1 }]);").Go(3000);
        var strict = new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        T Read<T>(string expression, params string[] onlyElsewhere)
        {
            var json = JsonSerializer.Serialize(host.Get<JsonElement>(expression));
            var value = JsonSerializer.Deserialize<T>(json, strict)!;
            using var written = JsonDocument.Parse(json);
            Assert.Equal(
                typeof(T).GetProperties().Where(p => p.GetMethod!.IsPublic && !p.GetMethod.IsStatic).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Except(onlyElsewhere).Order(),
                written.RootElement.EnumerateObject().Select(p => p.Name).Order());
            return value;
        }

        string[] ofAFile = ["kind", "net", "from"];
        var report = Read<BranchActivityReport>("last()");
        Assert.Equal((BranchActivityPhase.Open, "web2", BranchActivityNodeKind.Repository), (report.Phase, report.Moment!.Sha, report.Selection!.Kind));
        Read<BranchActivityCommit>("last().moment", ofAFile);
        Read<BranchActivitySelection>("last().selection");
        Read<BranchActivityStop>("last().stop");
        Read<BranchActivityReview>("last().stop.moment");
        Read<BranchActivityRepositoryInfo>("last().selection.about");
        Read<BranchActivityOverview>("last().overview");
        var quiet = new HostScripts().Run("server.data = gmData('n', [{ id: 1, name: 'none' }]);").Open();
        Assert.Equal(["name", "pendingCount", "repositoryId"], quiet.Get<string[]>("Object.keys(last().overview.withoutCommits[0]).sort()"));
        Read<BranchActivitySearch>("last().search");
        Read<BranchActivitySearchItem>("last().search.items[0]");
        Read<BranchActivityOutlineRow>("host.outline(0, 9).rows[0]");
        Read<BranchActivityPart<BranchActivityOutlineRow>>("host.outline(0, 9)");
        Read<BranchActivityCommit>("host.history(1, 'src/api.cs', 0, 9).rows[0]");
        Read<BranchActivityFile>("host.files(1, 'api1', 0, 9).rows[0]");
        host.Run("calls = []; host.review(null, null);");
        Read<BranchActivityReview>("named('OnReview')[0]");
        host.Run("host.visit(1, 'src/not/there.cs');").Go(1000);
        Assert.Equal("src/not/there.cs", Read<BranchActivityMissingFile>("last().selection.missing").Path);
        host.Run("calls = []; world.opensFiles = true; host.dispose(); gmMount();").Go(9000).Run("host.goLive();").Go(3000).Run("host.select(1, 'src/api.cs'); key('Enter');").Go();
        Read<BranchActivityWorkingFile>("named('OnOpen')[0]");
        Read<BranchActivityLastSeen>("(host.goLive(), 1) && { repositoryId: 1, sha: 'a', time: 1 }");
    }

    /// <summary>The panel is in the page: it gets what it shows from there, and only the map is here. It is the element that the script gets.</summary>
    [Fact]
    public async Task With_a_panel_of_the_page_there_is_only_the_map_here()
    {
        const string Mount = "grayMoonActivity.host.mount";
        ElementReference? panel = null;
        var panels = new List<BranchActivityPanelState>();
        var (fixture, _) = await StartAsync(more: new()
        {
            [nameof(BranchActivityView.PanelElement)] = (Func<ElementReference?>)(() => panel),
            [nameof(BranchActivityView.OnPanelChanged)] = EventCallback.Factory.Create<BranchActivityPanelState>(panels, panels.Add),
            [nameof(BranchActivityView.IsExpanded)] = true,
        });
        await using var _f = fixture;
        Assert.Equal(0, fixture.Browser.Count(Mount)); // the panel is not in the page yet

        panel = new ElementReference("the-panel");
        await SetAsync(fixture, (nameof(BranchActivityView.IsExpanded), false));
        var options = Assert.Single(fixture.Browser.Calls, c => c.Name == Mount).Args[1]!;
        Assert.Equal(panel, options.GetType().GetProperty("panelElement")!.GetValue(options));

        var html = await fixture.ReportAsync(Open);
        foreach (var part in new[] { "data-activity=\"panel\"", "data-activity=\"space\"", "data-activity=\"handle\"", "git-changes-splitter", "aria-label=\"Details and outline\"", "Give the map the whole page" })
            Assert.DoesNotContain(part, html, StringComparison.Ordinal);
        Assert.Contains("data-activity=\"stage\"", html, StringComparison.Ordinal);
        Assert.True(panels[^1] is { IsMapReady: true, HasCommits: true } && ReferenceEquals(panels[^1].Report.Moment, Open.Moment));

        var count = panels.Count;
        await fixture.ReportAsync(Open);
        Assert.Equal(count, panels.Count); // nothing new
    }

    /// <summary>Without a timeline the stop is Now: the uncommitted files are all that there is.</summary>
    [Fact]
    public async Task The_page_hears_of_the_stop_once_for_each_change()
    {
        var stops = new List<ChangesStop>();
        var (fixture, _) = await StartAsync(more: new()
        {
            [nameof(BranchActivityView.Remembered)] = BranchActivityRemembered.Nothing with { IsNow = false },
            [nameof(BranchActivityView.OnStopChanged)] = EventCallback.Factory.Create<ChangesStop>(stops, stops.Add),
        });
        await using var _f = fixture;
        Assert.Equal([new ChangesStop(false, false, false, null)], stops);

        var moment = new BranchActivityReview { Generation = "g", StepIndex = 1, RepositoryId = 1, Sha = "a" };
        await fixture.ReportAsync(Open with { Stop = new(false, false, false, moment) });
        await fixture.ReportAsync(Open with { Stop = new(false, false, false, moment with { }), IsSoundOn = true });
        await fixture.ReportAsync(Open with { Stop = new(true, true, false, null), IsNow = true });
        Assert.Equal([new ChangesStop(false, false, false, moment), new ChangesStop(true, true, false, null)], stops.Skip(1));

        await fixture.ReportAsync(Open with { Stop = new(false, false, false, moment) });
        await fixture.ReportAsync(new BranchActivityReport { Phase = BranchActivityPhase.Failed, Error = "No." });
        Assert.Equal(new ChangesStop(true, true, false, null), stops[^1]);
    }

    /// <summary>A page that starts another map while it hears of this one has the state of the other one afterwards.</summary>
    [Fact]
    public async Task What_a_map_that_ended_meanwhile_would_say_is_not_said()
    {
        var (stops, panels) = (new List<ChangesStop>(), new List<BranchActivityPanelState>());
        MapFixture? shown = null;
        var (fixture, _) = await StartAsync(more: new()
        {
            [nameof(BranchActivityView.OnStopChanged)] = EventCallback.Factory.Create<ChangesStop>(stops, stops.Add),
            [nameof(BranchActivityView.OnPanelChanged)] = EventCallback.Factory.Create<BranchActivityPanelState>(panels, async state =>
            {
                panels.Add(state);
                if (shown is not { } page || state.Report.Phase is not BranchActivityPhase.Open)
                    return;
                shown = null;
                await page.View.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(BranchActivityView.IsHistoryFailed)] = true }));
            }),
        });
        await using var _f = fixture;
        shown = fixture;
        await fixture.ReportAsync(Open with { Stop = new(false, false, false, new() { Sha = "a" }) });
        Assert.DoesNotContain(stops, stop => stop.Moment is not null);
        Assert.Equal((new ChangesStop(true, true, false, null), 1), (stops[^1], panels[^1].MapNumber));
    }

    [Fact]
    public async Task A_covered_map_is_told_so_also_when_it_starts_covered_and_a_file_is_opened_in_the_page()
    {
        var opened = new List<BranchActivityWorkingFile>();
        var (fixture, _) = await StartAsync(more: new()
        {
            [nameof(BranchActivityView.IsCovered)] = true,
            [nameof(BranchActivityView.OnOpenFile)] = EventCallback.Factory.Create<BranchActivityWorkingFile>(opened, opened.Add),
        });
        await using var _f = fixture;
        await SetAsync(fixture, (nameof(BranchActivityView.IsCovered), false));
        await SetAsync(fixture, (nameof(BranchActivityView.IsCovered), false));
        Assert.Equal(["setCovered(true)", "setCovered(false)"], fixture.Browser.Commands.Where(c => c.StartsWith("setCovered", StringComparison.Ordinal)));
        Assert.DoesNotContain("setShown(false)", fixture.Browser.Commands);

        var file = new BranchActivityWorkingFile(1, "a.cs");
        await fixture.OnPageAsync(() => fixture.View.OnOpen(7, file)); // of another map
        await fixture.OnPageAsync(() => fixture.View.OnOpen(0, file));
        Assert.Equal([file], opened);
    }

    [Fact]
    public async Task The_details_say_why_a_file_is_not_on_the_map()
    {
        var (fixture, _) = await StartAsync(more: new() { [nameof(BranchActivityView.Remembered)] = BranchActivityRemembered.Nothing with { ShowsOutline = false } });
        await using var _f = fixture;
        var selection = new BranchActivitySelection { Kind = BranchActivityNodeKind.Folder, RepositoryId = 1, Path = "docs", Title = "docs", Missing = new("docs/a.md", "docs/a.md", "TooMany") };
        Assert.Matches("<bdi>docs/a\\.md</bdi> is in here\\. There are too many uncommitted files", await fixture.ReportAsync(Open with { Selection = selection }));
        Assert.DoesNotContain("is in here", await fixture.ReportAsync(Open with { Selection = selection with { Missing = null } }), StringComparison.Ordinal);
    }

    /// <summary>It is one of the buttons of the map: the one before the last, and in nothing but its icon and words another one than its neighbor.</summary>
    [Fact]
    public async Task The_speaker_is_before_the_button_of_the_panel_which_is_the_last_and_looks_like_it()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;

        foreach (var isOn in new[] { false, true })
        {
            var tools = ToolsOf(await fixture.ReportAsync(Open with { IsSoundOn = isOn, IsInspectorOpen = isOn, SoundProblem = isOn ? "" : "Not said while it is off." }));
            var last = Regex.Matches(tools, "<button[\\s\\S]*?</button>").Select(b => b.Value).TakeLast(2).ToList();
            Assert.Equal(["Sound", "Details and outline"], last.Select(b => Regex.Match(b, "aria-label=\"([^\"]*)\"").Groups[1].Value));
            Assert.Contains($"title=\"Sound (M)\" aria-label=\"Sound\" aria-pressed=\"{(isOn ? "true" : "false")}\"", last[0], StringComparison.Ordinal);
            Assert.Contains($"<i class=\"bi {(isOn ? "bi-volume-up" : "bi-volume-mute")}\" aria-hidden=\"true\"></i>", last[0], StringComparison.Ordinal);
            Assert.Equal(last[1].Replace("title=\"Details and outline\"", "title=\"Sound (M)\"", StringComparison.Ordinal).Replace("Details and outline", "Sound", StringComparison.Ordinal).Replace("bi-layout-sidebar", isOn ? "bi-volume-up" : "bi-volume-mute", StringComparison.Ordinal), last[0]);
        }
    }

    /// <summary>What a screen reader says of the map: the keys, and that its buttons are not always in sight.</summary>
    [Fact]
    public async Task The_map_is_described_with_what_space_does_and_when_its_tools_appear()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        var html = await fixture.ReportAsync(Open);

        var id = Regex.Match(html, "data-activity=\"stage\"[^>]*aria-describedby=\"([^\"]+)\"").Groups[1].Value;
        var help = Regex.Match(html, $"<span id=\"{id}\" class=\"visually-hidden\">([^<]*)</span>").Groups[1].Value;
        Assert.Contains("Space plays or pauses, ", help, StringComparison.Ordinal);
        Assert.Contains(" The map tools appear with the keyboard focus.", help, StringComparison.Ordinal);
        Assert.DoesNotContain("plays or stops", help, StringComparison.Ordinal);
    }

    /// <summary>Only the tools of the map fade (<c>branch-activity.css</c>). While there is no map, the button of the full page is alone, and it stays.</summary>
    [Fact]
    public async Task The_full_page_button_that_is_alone_is_not_marked_as_the_tools_of_the_map()
    {
        var (fixture, _) = await StartAsync(more: new() { [nameof(BranchActivityView.IsExpanded)] = true });
        await using var _f = fixture;

        foreach (var phase in new[] { BranchActivityPhase.Loading, BranchActivityPhase.Failed })
        {
            var alone = ToolsOf(await fixture.ReportAsync(new BranchActivityReport { Phase = phase }));
            Assert.StartsWith("<div class=\"branch-activity__tools\">", alone, StringComparison.Ordinal);
            Assert.Equal("Show the page header", Assert.Single(Regex.Matches(alone, "<button[^>]*aria-label=\"([^\"]*)\"")).Groups[1].Value);
        }

        Assert.Matches("^<div class=\"branch-activity__tools\"[^>]* data-activity=\"tools\">", ToolsOf(await fixture.ReportAsync(Open)));
    }

    /// <summary>The script marks the stage when something over the map is faded. The page writes the same stage for every report, so no render takes a mark away or adds one.</summary>
    [Fact]
    public async Task No_report_changes_an_attribute_of_the_stage()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;

        var stages = new List<string>();
        foreach (var report in new[] { new BranchActivityReport { Phase = BranchActivityPhase.Loading }, Open with { IsFollowing = false, IsInspectorOpen = false }, Open with { IsFollowing = true, IsSoundOn = true, IsInspectorOpen = true, ShowsCommit = true, ShowsAllDependencies = true }, new BranchActivityReport { Phase = BranchActivityPhase.Gone } })
            stages.Add(Assert.Single(Regex.Matches(await fixture.ReportAsync(report), "<div [^>]*data-activity=\"stage\"[^>]*>")).Value);

        Assert.Single(stages.Distinct());
        Assert.DoesNotContain("faded", stages[0], StringComparison.Ordinal);
    }

    private static string ToolsOf(string html) => Regex.Match(html, "<div class=\"branch-activity__tools\"[\\s\\S]*?</div>").Value;

    [Fact]
    public async Task The_speaker_shows_what_is_reported_and_asks_for_the_other_choice()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;

        var html = await fixture.ReportAsync(Open);
        Assert.Matches("aria-label=\"Sound\"[^>]*aria-pressed=\"false\"", html);
        await fixture.Page.ClickLabelledAsync("Sound");
        html = await fixture.ReportAsync(Open with { IsSoundOn = true, SoundProblem = "Not yet." });
        Assert.Matches("title=\"Sound \\(M\\)\\. Not yet\\.\"[^>]*aria-pressed=\"true\"", html);
        await fixture.Page.ClickLabelledAsync("Sound");
        Assert.Equal(["setSound(true)", "setSound(false)"], fixture.Browser.Commands.Where(c => c.StartsWith("setSound", StringComparison.Ordinal)));
        Assert.Contains("M switches the sound", html);

        // Which theme it has is a choice of the Settings.
        Assert.DoesNotContain("Sound theme", html, StringComparison.Ordinal);
    }

    /// <summary>On until the person switches it off. The icon is that of a film: the stars are the sign of the AI controls.</summary>
    [Fact]
    public async Task Theatre_has_a_button_that_shows_what_is_reported_and_asks_for_the_other_choice()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        static string Button(string html) => Regex.Match(ToolsOf(html), "<button[^>]*aria-label=\"Theatre\"[^>]*>[\\s\\S]*?</button>").Value;

        var on = Button(await fixture.ReportAsync(Open));
        Assert.Contains("title=\"Theatre\" aria-label=\"Theatre\" aria-pressed=\"true\"", on, StringComparison.Ordinal);
        Assert.Contains("btn-secondary active\"", on, StringComparison.Ordinal);
        Assert.Contains("<i class=\"bi bi-film\" aria-hidden=\"true\"></i>", on, StringComparison.Ordinal);
        await fixture.Page.ClickLabelledAsync("Theatre");

        var off = Button(await fixture.ReportAsync(Open with { IsTheatreOn = false, TheatreProblem = "This browser does not keep the choice." }));
        Assert.Contains("title=\"Theatre. This browser does not keep the choice.\" aria-label=\"Theatre\" aria-pressed=\"false\"", off, StringComparison.Ordinal);
        Assert.DoesNotContain("active", off, StringComparison.Ordinal);
        await fixture.Page.ClickLabelledAsync("Theatre");

        var plain = Button(await fixture.ReportAsync(Open with { TheatreProblem = "No stars while the map draws less detail." }));
        Assert.Contains("title=\"Theatre. No stars while the map draws less detail.\" aria-label=\"Theatre\" aria-pressed=\"true\"", plain, StringComparison.Ordinal);

        Assert.Equal(["setTheatre(false)", "setTheatre(true)"], fixture.Browser.Commands.Where(c => c.StartsWith("set", StringComparison.Ordinal)));
    }

    /// <summary>The element whose start tag has <paramref name="mark"/>, with all that is in it.</summary>
    private static string ElementWith(string html, string mark)
    {
        var start = Assert.Single(Regex.Matches(html, $"<(?<name>\\w+)\\b[^>]*{Regex.Escape(mark)}[^>]*>"));
        var depth = 0;
        foreach (Match tag in Regex.Matches(html[start.Index..], $"<(?<end>/?){start.Groups["name"].Value}\\b[^>]*>"))
        {
            depth += tag.Groups["end"].Length > 0 ? -1 : 1;
            if (depth == 0)
                return html.Substring(start.Index, tag.Index + tag.Length);
        }

        throw new InvalidOperationException("It has no end: " + mark);
    }

    /// <summary>One space can be behind the panel and the map, and the one of the full page behind the playback bar too. The page messages are in neither. The body is all of the view, and the playback comes after the section. The panel is beside the stage, so the map hears nothing of it.</summary>
    [Fact]
    public async Task The_space_is_behind_the_panel_and_the_map_and_that_of_the_full_page_behind_all_of_it()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        var html = await fixture.ReportAsync(Open with { Notice = "end" });

        // Before the section and not in it: the map of the next context comes in another section.
        Assert.Matches("^\\s*<div class=\"branch-activity-space\" data-activity=\"pageSpace\" aria-hidden=\"true\"></div>\\s*<section ", html);
        var section = ElementWith(html, "aria-label=\"Branch Activity\"");
        var view = ElementWith(section, "class=\"branch-activity__view\"");
        Assert.Matches("^<section [^>]*>\\s*<div class=\"gm-strips\">[\\s\\S]*</div>\\s*$", section[..section.IndexOf(view, StringComparison.Ordinal)]);
        Assert.Matches("^\\s*</section>$", section[(section.IndexOf(view, StringComparison.Ordinal) + view.Length)..]);
        Assert.DoesNotContain("gm-strips", view, StringComparison.Ordinal);

        var body = ElementWith(view, "id=\"activity-splitter\"");
        Assert.Matches("^<div class=\"branch-activity__view\">\\s*<div class=\"branch-activity__space\" data-activity=\"space\" aria-hidden=\"true\"></div>\\s*$", view[..view.IndexOf(body, StringComparison.Ordinal)]);
        Assert.Matches("^\\s*</div>$", view[(view.IndexOf(body, StringComparison.Ordinal) + body.Length)..]);
        Assert.Matches("^\\s*<div class=\"branch-activity-timeline\"", html[(html.IndexOf(section, StringComparison.Ordinal) + section.Length)..]); // the page has it, outside of the map

        var stage = ElementWith(body, "data-activity=\"stage\"");
        Assert.Contains("branch-activity-panel__content", ElementWith(body, "data-activity=\"panel\""), StringComparison.Ordinal);
        Assert.Matches("^<div class=\"graymoon-splitter__handle [^>]*></div>$", ElementWith(body, "data-activity=\"handle\""));
        Assert.DoesNotContain("branch-activity-panel", stage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-activity=\"handle\"", stage, StringComparison.Ordinal);
        foreach (var inFreeArea in new[] { "canvas", "author", "minimap", "progressText", "tools" })
            Assert.Contains($"data-activity=\"{inFreeArea}\"", stage, StringComparison.Ordinal);
        Assert.Contains("No repositories", ElementWith(await fixture.ReportAsync(new BranchActivityReport { Phase = BranchActivityPhase.Empty }), "data-activity=\"stage\""), StringComparison.Ordinal);
    }

    /// <summary>The script and the stylesheet know the full page from this class. The marks of the look are written by the script alone.</summary>
    [Fact]
    public async Task The_full_page_is_a_class_of_the_section_and_no_render_writes_a_mark_of_the_script()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        async Task<string> SectionAsync() => Assert.Single(Regex.Matches(await fixture.Page.HtmlAsync(), "<section [^>]*aria-label=\"Branch Activity\"[^>]*>")).Value;

        await fixture.ReportAsync(Open);
        Assert.Matches("class=\"branch-activity ?\"", await SectionAsync());
        await SetAsync(fixture, (nameof(BranchActivityView.IsExpanded), true));
        Assert.Contains("class=\"branch-activity branch-activity--expanded\"", await SectionAsync(), StringComparison.Ordinal);
        Assert.DoesNotMatch("data-activity-(theatre|panel-used)", await fixture.Page.HtmlAsync());
        await SetAsync(fixture, (nameof(BranchActivityView.IsExpanded), false));
        Assert.Matches("class=\"branch-activity ?\"", await SectionAsync());
        Assert.DoesNotMatch("data-activity-(theatre|panel-used)", await fixture.Page.HtmlAsync());
    }

    /// <summary>A map that starts can draw in the page host before the old map ends. A new element would take the picture of the page with it.</summary>
    [Fact]
    public async Task The_page_host_stays_when_another_map_starts_in_another_section()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        List<(string Section, string? PageSpace)> Mounts()
        {
            return fixture.Browser.Calls.Where(c => c.Name == "grayMoonActivity.host.mount")
                .Select(c => (((ElementReference)c.Args[0]!).Id, (c.Args[1]!.GetType().GetProperty("pageSpace")?.GetValue(c.Args[1]) as ElementReference?)?.Id)).ToList();
        }

        Assert.False(string.IsNullOrEmpty(Assert.Single(Mounts()).PageSpace));

        // Renders with and without page messages, and the full page, between the two maps.
        await fixture.ReportAsync(Open with { Notice = "end" });
        await SetAsync(fixture, (nameof(BranchActivityView.IsExpanded), true));
        await fixture.ReportAsync(Open);
        await SetAsync(fixture, ("ContextId", new WorkspaceFeatureContextId(77)));
        await fixture.UntilAsync(() => Mounts().Count == 2);

        var mounts = Mounts();
        Assert.NotEqual(mounts[0].Section, mounts[1].Section);
        Assert.Equal(mounts[0].PageSpace, mounts[1].PageSpace);
    }

    /// <summary>Without the first the keyboard stays on the button, and without the second a press outside does not close the menu (gm-ai-menu.js).</summary>
    [Fact]
    public async Task An_open_menu_has_the_focus_and_hears_what_is_pressed_outside()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        await fixture.ReportAsync(Open);
        fixture.Browser.Forget();

        await fixture.Page.ClickLabelledAsync("Speed 1x");
        var focus = Assert.Single(fixture.Browser.Calls, c => c.Name == "Blazor._internal.domWrapper.focus");
        var watch = Assert.Single(fixture.Browser.Calls, c => c.Name == "gmAiMenu.watch");
        Assert.Equal(((ElementReference)focus.Args[0]!).Id, ((ElementReference)watch.Args[0]!).Id); // both the menu
    }

    [Fact]
    public async Task The_map_starts_once_with_its_context_and_ends_with_the_component()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;

        var mount = Assert.Single(fixture.Browser.Calls, c => c.Name == "grayMoonActivity.host.mount");
        var options = JsonSerializer.SerializeToElement(mount.Args[1]!.GetType().GetProperties().Where(p => p.PropertyType == typeof(int)).ToDictionary(p => p.Name, p => p.GetValue(mount.Args[1])));
        Assert.Equal((fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace.Value, 0), (options.GetProperty("workspaceId").GetInt32(), options.GetProperty("contextId").GetInt32(), options.GetProperty("number").GetInt32()));

        await fixture.ReportAsync(Open);
        Assert.Equal(1, fixture.Browser.Count("grayMoonActivity.host.mount"));

        await fixture.OnPageAsync(async () => await fixture.View.DisposeAsync());
        await fixture.OnPageAsync(async () => await fixture.View.DisposeAsync());
        Assert.Equal(1, fixture.Browser.Count("dispose"));
        // What was on its way changes nothing any more.
        await fixture.ReportAsync(Open with { Notice = "end" });
        fixture.Browser.Forget();
        await fixture.OnPageAsync(() => fixture.View.ShowNextResultAsync());
        Assert.Empty(fixture.Browser.Commands);
    }

    /// <summary>Now is no commit, so there is nothing to review. The button of the map in the header and Enter lead to the working changes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task At_Now_the_panel_has_no_button_and_the_script_still_leads_to_the_changes(bool isMoment)
    {
        var asked = new List<BranchActivityWorkingFile>();
        var (fixture, raised) = await StartAsync(more: new() { [nameof(BranchActivityView.OnChangesRequested)] = EventCallback.Factory.Create<BranchActivityWorkingFile>(this, asked.Add) });
        await using var _f = fixture;
        static string ActionOf(string html) => Regex.Match(html, "<button[^>]*branch-activity-switch__action[^>]*>[^<]*</button>").Value;
        var report = Open with { Moment = isMoment ? Open.Moment : null };

        var review = ActionOf(await fixture.ReportAsync(report));
        Assert.Contains(">Review<", review);
        Assert.Equal(!isMoment, review.Contains("disabled"));

        Assert.Equal("", ActionOf(await fixture.ReportAsync(report with { IsNow = true, OpensChanges = true })));
        await fixture.OnPageAsync(() => fixture.View.OnChanges(0, new(1, "src/a.cs")));
        await fixture.OnPageAsync(() => fixture.View.OnChanges(7, new(1, "of a map that ended")));
        Assert.Equal([new BranchActivityWorkingFile(1, "src/a.cs")], asked);
        Assert.DoesNotContain(raised, r => r is BranchActivityReview);
    }

    /// <summary>The list of files is the tree of the page while the map shows what is not committed, and only then.</summary>
    [Fact]
    public async Task The_outline_lists_the_working_changes_while_the_map_shows_them()
    {
        RenderFragment<BranchActivitySelection?> tree = selected => builder => builder.AddContent(0, "the tree of the page, " + (selected?.Path ?? "nothing"));
        var (fixture, _) = await StartAsync(f => f.Browser.Answer("outline", _ => new BranchActivityPart<BranchActivityOutlineRow>(1, [new() { RepositoryId = 1, Name = "of the commits", Kind = BranchActivityNodeKind.Repository, State = "Ready" }])), new() { [nameof(BranchActivityView.WorkingChanges)] = tree, [nameof(BranchActivityView.WorkingFiles)] = BranchActivityWorkingFiles.Some });
        await using var _f = fixture;
        await fixture.ReportAsync(Open with { IsInspectorOpen = true });
        await fixture.ClickAsync("Outline");

        var html = await fixture.ReportAsync(Open with { IsInspectorOpen = true, IsNow = true, HasUncommitted = true, OpensChanges = true, Selection = new() { RepositoryId = 1, Path = "src/a.cs", Title = "a.cs", Kind = BranchActivityNodeKind.File } });
        Assert.Contains("the tree of the page, src/a.cs", html);
        Assert.DoesNotContain("of the commits", html);
        await fixture.ClickAsync("Commits");
        Assert.DoesNotContain("the tree of the page", await fixture.Page.HtmlAsync());
        await fixture.ClickAsync("Files");
        Assert.Contains("the tree of the page", await fixture.Page.HtmlAsync());

        html = await fixture.ReportAsync(Open with { IsInspectorOpen = true });
        Assert.DoesNotContain("the tree of the page", html);
        Assert.Contains("of the commits", html);
    }

    [Fact]
    public async Task Until_the_first_status_the_controls_take_no_command_and_keep_none()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = await MapFixture.CreateAsync();
        await using var _f = fixture;
        fixture.Browser.HeldMount = held;
        var rendering = fixture.ShowAsync(new() { ["WorkspaceId"] = fixture.Rig.Ctx.WorkspaceId, ["ContextId"] = fixture.Rig.Workspace });
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 1);

        async Task PressAsync(bool isGrey)
        {
            Assert.Matches($"aria-label=\"Play\"[^>]*aria-disabled=\"{(isGrey ? "true" : "false")}\"", await fixture.Page.HtmlAsync());
            await fixture.Page.ClickLabelledAsync("Play");
        }

        await PressAsync(isGrey: true);
        held.SetResult();
        await rendering;
        // The map is started, and a first visit reads for seconds.
        await PressAsync(isGrey: true);
        await fixture.ReportAsync(new BranchActivityReport { Phase = BranchActivityPhase.Waiting });
        await PressAsync(isGrey: true);
        Assert.DoesNotContain("play()", fixture.Browser.Commands);

        await fixture.ReportAsync(Open);
        Assert.DoesNotContain("play()", fixture.Browser.Commands);
        await PressAsync(isGrey: false);
        Assert.Single(fixture.Browser.Commands, "play()");
    }

    [Fact]
    public async Task The_panel_is_the_left_side_of_the_splitter_and_stays_in_the_page_when_it_is_hidden()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        await fixture.ReportAsync(Open);
        var html = await fixture.Page.HtmlAsync();
        // The parts git-changes-splitter.js looks for, in this order, and a width for each Workspace that the review has too.
        Assert.Matches($"<div class=\"graymoon-splitter git-changes-splitter branch-activity__body *\" id=\"activity-splitter\" data-workspace-id=\"{fixture.Rig.Ctx.WorkspaceId}\" data-width-of=\"activity\" data-min-width-percent=\"\\d+\"", html);
        Assert.Matches("<aside class=\"graymoon-splitter__left git-changes-splitter__left branch-activity-panel\"[\\s\\S]*</aside>\\s*<div class=\"graymoon-splitter__handle [^>]*></div>\\s*<div class=\"graymoon-splitter__right branch-activity__stage\" data-activity=\"stage\"", html);
        Assert.Contains("Fix it", html);

        // The script knows the element it set the width of.
        await fixture.ReportAsync(Open with { IsInspectorOpen = false });
        html = await fixture.Page.HtmlAsync();
        Assert.Contains("branch-activity__body git-changes-splitter--review-expanded\"", html);
        Assert.Matches("<aside class=\"graymoon-splitter__left [^>]*>\\s*</aside>", html);
    }

    [Fact]
    public async Task Details_or_outline_and_files_or_commits_are_two_switches_in_one_row()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Browser.Answer("outline", _ => BranchActivityPart<BranchActivityOutlineRow>.Empty).Answer("commits", _ => new BranchActivityPart<BranchActivityCommit>(1, [Open.Moment!]));
        await fixture.ReportAsync(Open);
        Assert.DoesNotContain(">Commits</button>", await fixture.Page.HtmlAsync());

        await fixture.Page.ClickAsync("Outline");
        var html = await fixture.Page.HtmlAsync();
        Assert.Matches("branch-activity-panel__switches\">\\s*<div class=\"branch-activity-switch\" role=\"group\" aria-label=\"What the panel shows\">[\\s\\S]*?</div>\\s*<div class=\"branch-activity-switch\" role=\"group\" aria-label=\"What the outline lists\">", html);
        Assert.DoesNotMatch("branch-activity-switch[\\s\\S]*?btn-outline", html[html.IndexOf("branch-activity-panel__switches", StringComparison.Ordinal)..html.IndexOf("branch-activity-panel__content", StringComparison.Ordinal)]);
        Assert.Contains("role=\"tree\"", html);

        await fixture.Page.ClickAsync("Commits");
        Assert.Contains("role=\"listbox\"", await fixture.Page.HtmlAsync());
        // Details and back: the outline still lists what the person chose.
        await fixture.Page.ClickAsync("Details");
        await fixture.Page.ClickAsync("Outline");
        Assert.Contains("role=\"listbox\"", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task Review_is_at_the_end_of_the_line_of_the_switches_and_needs_a_commit()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Browser.Answer("outline", _ => BranchActivityPart<BranchActivityOutlineRow>.Empty);
        const string Last = "<button type=\"button\" class=\"btn btn-primary branch-activity-switch__action text-nowrap\" title=\"{0}\"{1}>Review</button>\\s*</div>\\s*<div class=\"branch-activity-panel__content";
        await fixture.ReportAsync(Open);
        Assert.Matches(string.Format(Last, "Review this moment \\(Enter\\)", ""), await fixture.Page.HtmlAsync());

        await fixture.Page.ClickAsync("Outline");
        Assert.Matches(string.Format(Last, "Review this moment \\(Enter\\)", ""), await fixture.Page.HtmlAsync());
        await fixture.Page.ClickAsync("Review");
        Assert.Equal("review(null, null)", fixture.Browser.Commands[^1]);

        await fixture.ReportAsync(Open with { Moment = null });
        Assert.Matches(string.Format(Last, "There is no commit at this moment", " disabled(=\"[^\"]*\")?"), await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task A_map_that_is_ready_after_the_page_was_left_is_ended()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = await MapFixture.CreateAsync();
        await using var _f = fixture;
        fixture.Browser.HeldMount = held;
        var rendering = fixture.ShowAsync(new() { ["WorkspaceId"] = fixture.Rig.Ctx.WorkspaceId, ["ContextId"] = fixture.Rig.Workspace });
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 1);

        await fixture.OnPageAsync(async () => await fixture.View.DisposeAsync());
        Assert.Equal(0, fixture.Browser.Count("dispose"));
        held.SetResult();
        await rendering;

        await fixture.UntilAsync(() => fixture.Browser.Count("dispose") == 1);
    }

    [Fact]
    public async Task Another_context_gets_another_map_and_the_old_one_is_not_heard_any_more()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        await fixture.ReportAsync(Open);

        await SetAsync(fixture, ("ContextId", new WorkspaceFeatureContextId(77)));
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 2);

        // What the first map learned about the speed of the machine is for the second one too.
        var visits = fixture.Browser.Calls.Where(c => c.Name == "grayMoonActivity.host.mount").Select(c => c.Args[1]!.GetType().GetProperty("visit")?.GetValue(c.Args[1]) as string).ToList();
        Assert.False(string.IsNullOrEmpty(visits[0]));
        Assert.Equal(visits[0], visits[1]);
        Assert.Equal(1, fixture.Browser.Count("dispose"));
        Assert.DoesNotContain("Fix it", await fixture.Page.HtmlAsync());
        Assert.DoesNotContain("Fix it", await fixture.ReportAsync(Open, number: 0));
        Assert.Contains("Fix it", await fixture.ReportAsync(Open, number: 1));
    }

    [Fact]
    public async Task The_end_of_a_map_takes_back_its_own_search_and_not_that_of_the_next_one()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (fixture, raised) = await StartAsync(f => f.Browser.Wait = name => name == "dispose" ? held.Task : Task.CompletedTask);
        await using var _f = fixture;
        var (first, second) = (new BranchActivitySearch("old", 1, 0, []), new BranchActivitySearch("new", 2, 0, []));
        await fixture.ReportAsync(Open with { Search = first });

        // The old script takes its time to end, and the next map is there before that.
        var changing = SetAsync(fixture, ("ContextId", new WorkspaceFeatureContextId(77)));
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 2);
        await fixture.ReportAsync(Open with { Search = second }, number: 1);
        held.SetResult();
        await changing;

        Assert.Equal([first, null, second], raised);
    }

    /// <summary>
    /// The map ends while the bridge is open: the page went to another context, or (disposed) to the list of the working changes. A page that ends closes the
    /// bridge first, see <c>ChangesPageModeTests.What_was_seen_last_is_known_after_the_map_ended</c>.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_was_seen_last_reaches_the_bridge_for_the_context_of_the_map_that_ends(bool isDisposed)
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Rig.WorkspaceCheckout.Commits = [Rig.Commit("two", "one"), Rig.Commit("one")];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        BranchActivityStatus? status = null;
        // The page shows the update before the bridge is done with it. Held here, because it is a matter of luck otherwise.
        var delivered = new TaskCompletionSource();
        using var page = fixture.Bridge.Subscribe(async work => { await fixture.OnPageAsync(work); if (status is { UnseenCommits: 1 }) await delivered.Task; }, update => { status = update.Status; return Task.CompletedTask; });
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilToldAsync(() => status is not null);
        // The map says it while it ends.
        fixture.Browser.Answer("dispose", _ => { fixture.View.OnLastSeen(0, [new(fixture.Rig.Ctx.RepositoryId, Rig.Commit("one").Sha, null)]); return null; });

        if (isDisposed)
            await fixture.OnPageAsync(async () => await fixture.View.DisposeAsync());
        else
            await SetAsync(fixture, ("ContextId", new WorkspaceFeatureContextId(77)));

        await fixture.UntilToldAsync(() => status!.UnseenCommits == 1);
        // Afterwards it is not heard any more: the bridge would begin to read at once. That the update above is still on its way out says nothing.
        await fixture.OnPageAsync(() => { fixture.View.OnLastSeen(0, []); return Task.CompletedTask; });
        Assert.False(fixture.Bridge.IsReading);
        fixture.Bridge.SetLastSeen(fixture.Rig.Workspace, []);
        Assert.True(fixture.Bridge.IsReading); // so it would have been noticed
        delivered.SetResult();
    }

    [Fact]
    public async Task A_refresh_that_fails_late_says_nothing_about_the_next_context()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => fixture.Browser.Count("load") == 1);
        await fixture.ReportAsync(Open);
        var refreshing = Task.CompletedTask;
        fixture.Cache.Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.OnPageAsync(() => { refreshing = fixture.View.RefreshAsync(); return Task.CompletedTask; });
        Assert.False(refreshing.IsCompleted);
        await SetAsync(fixture, ("ContextId", new WorkspaceFeatureContextId(77)));
        fixture.Cache.Held.SetException(new InvalidOperationException("The database is busy."));
        await fixture.UntilAsync(() => refreshing.IsCompleted);

        Assert.DoesNotContain("could not be refreshed", await fixture.Page.HtmlAsync());
        var logged = Assert.Single(fixture.Log.Entries, e => e.Message.Contains("could not refresh", StringComparison.Ordinal));
        Assert.EndsWith("context " + fixture.Rig.Workspace, logged.Message);
    }

    [Theory]
    [InlineData("context")]
    [InlineData("dispose")]
    public async Task A_search_ends_for_the_page_when_its_map_ends(string how)
    {
        var (fixture, raised) = await StartAsync(more: new() { ["SearchText"] = "api" });
        await using var _f = fixture;
        await fixture.ReportAsync(Open with { Search = new("api", 2, -1, []) });
        Assert.Single(raised);

        if (how == "context")
            await SetAsync(fixture, ("ContextId", new WorkspaceFeatureContextId(77)));
        else
            await fixture.OnPageAsync(async () => await fixture.View.DisposeAsync());

        Assert.Equal(2, raised.Count);
        Assert.Null(raised[1]);
        if (how == "dispose")
            return;
        // The next map is told of the text that is still in the box.
        await fixture.UntilAsync(() => fixture.Browser.Count("search") == 2);
        Assert.Equal(2, raised.Count);
    }

    [Fact]
    public async Task A_map_that_starts_out_of_sight_is_told_so()
    {
        var (fixture, _) = await StartAsync(more: new() { ["IsShown"] = false });
        await using var _f = fixture;
        Assert.Equal(["setShown(false)"], fixture.Browser.Commands);
    }

    [Fact]
    public async Task What_the_bridge_said_before_the_page_passed_the_context_is_not_lost()
    {
        var (fixture, _) = await StartAsync(more: new() { ["ContextId"] = new WorkspaceFeatureContextId(77) });
        await using var _f = fixture;
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => !fixture.Bridge.IsBusy);
        Assert.Equal(0, fixture.Browser.Count("setPending"));

        await SetAsync(fixture, ("ContextId", fixture.Rig.Workspace));

        await fixture.UntilAsync(() => fixture.Browser.Count("setPending") == 1);
    }

    [Fact]
    public async Task A_missing_script_is_an_error_with_a_way_to_try_again()
    {
        var (fixture, _) = await StartAsync(f => f.Browser.Failures["grayMoonActivity.host.mount"] = new JSException("Could not find 'grayMoonActivity.host.mount'."));
        await using var _f = fixture;
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("The map could not be started.", html);
        Assert.Contains("gm-callout--strip", html);

        fixture.Browser.Failures.Clear();
        await fixture.Page.ClickAsync("Try again");
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 2);
        Assert.DoesNotContain("could not be started", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task Without_a_map_the_controls_wait_for_nothing_until_it_is_tried_again()
    {
        const string Disabled = "aria-label=\"Play\"[^>]*\\sdisabled", Waiting = "aria-label=\"Play\"(?![^>]*\\sdisabled)[^>]*aria-disabled=\"true\"";
        var (fixture, _) = await StartAsync(f => f.Browser.Failures["grayMoonActivity.host.mount"] = new JSException("Could not find 'grayMoonActivity.host.mount'."));
        await using var _f = fixture;
        Assert.Matches(Disabled, await fixture.Page.HtmlAsync());

        fixture.Browser.Failures.Clear();
        var held = fixture.Browser.HeldMount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trying = fixture.Page.ClickAsync("Try again");
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 2);
        Assert.Matches(Waiting, await fixture.Page.HtmlAsync());

        held.SetResult();
        await trying;
        await fixture.ReportAsync(Open, 1);
        await fixture.Page.ClickLabelledAsync("Play");
        Assert.Single(fixture.Browser.Commands, "play()");
    }

    public static TheoryData<string, BranchActivityReport, string[]> States => new()
    {
        { "failed", new() { Phase = BranchActivityPhase.Failed, Error = "The database is busy." }, ["The history could not be loaded.", "The database is busy.", "Try again"] },
        { "empty", new() { Phase = BranchActivityPhase.Empty }, ["No repositories"] },
        { "gone", new() { Phase = BranchActivityPhase.Gone }, ["This Feature is not here any more"] },
        { "no renderer", Open with { RendererError = "No renderer is loaded." }, ["The map cannot be drawn.", "No renderer is loaded.", "Try again", "Show the outline"] },
        { "newer data failed", Open with { LoadError = "GrayMoon did not answer." }, ["Newer commits could not be loaded.", "Try again"] },
        { "rewritten", Open with { Notice = "rewritten" }, ["no longer on the branch", "Close"] },
        { "storage", Open with { StorageProblem = "full" }, ["does not keep the position"] },
        { "no commits", new() { Phase = BranchActivityPhase.Open, RepositoryCount = 2, Overview = new() }, ["No commits yet", "2 repositories"] },
        { "before the first commit", Open with { Moment = null }, ["Start of the branch"] },
    };

    [Theory]
    [MemberData(nameof(States))]
    public async Task Every_state_says_what_it_is(string name, BranchActivityReport report, string[] texts)
    {
        Assert.NotEmpty(name);
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        var html = await fixture.ReportAsync(report);
        Assert.All(texts, text => Assert.Contains(text, html, StringComparison.Ordinal));
        // Live is a choice on an open map only.
        Assert.Equal(report.Phase != BranchActivityPhase.Open, Regex.IsMatch(html, "<button[^>]*\\sdisabled(=\"[^\"]*\")?[^>]*>\\s*<i class=\"bi bi-broadcast\""));
        Assert.DoesNotContain("Worker", html, StringComparison.Ordinal);
    }

    private static string StageOf(string html) => html[html.IndexOf("data-activity=\"canvas\"", StringComparison.Ordinal)..html.IndexOf("branch-activity-timeline", StringComparison.Ordinal)];

    private const string ShownBar = "<div class=\"branch-activity__state\"[^>]*(?<!\\shidden[^>]*)>\\s*<p[^>]*data-activity=\"progressText\"";
    private const string HiddenBar = "<div class=\"branch-activity__state\"[^>]*\\shidden[^>]*>\\s*<p[^>]*data-activity=\"progressText\"";

    /// <summary>One line and one bar for all that is done before the map is there, in one place, and the map opens by itself.</summary>
    [Fact]
    public async Task Reading_has_the_bar_and_the_place_of_loading_and_nothing_to_press()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        var loading = await fixture.ReportAsync(new BranchActivityReport { Phase = BranchActivityPhase.Loading });
        Assert.Matches(ShownBar, StageOf(loading));

        // Also the panel keeps its place: else the map, and the bar in the middle of it, would be somewhere else.
        Assert.Equal(loading, await fixture.ReportAsync(new BranchActivityReport { Phase = BranchActivityPhase.Waiting }));
        Assert.DoesNotContain("<button", StageOf(loading), StringComparison.Ordinal);
        Assert.DoesNotContain("branch-activity__state-title", loading, StringComparison.Ordinal);

        Assert.Matches(HiddenBar, StageOf(await fixture.ReportAsync(Open)));
    }

    /// <summary>Nobody reads: a bar would say that something goes on.</summary>
    [Theory]
    [InlineData("paused", "GrayMoon is creating or removing these folders")]
    [InlineData("away", "Not read yet")]
    [InlineData("check failed", "Not read yet")]
    public async Task Histories_that_nobody_reads_have_a_text_and_no_bar(string why, string text)
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        using var lease = why == "paused" ? fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace.Value) : null;
        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = why != "away";
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        if (why == "check failed")
        {
            fixture.Cache.Failure = new InvalidOperationException("The database failed.");
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Bridge.ShowActivityAsync());
        }

        await fixture.ReportAsync(new BranchActivityReport { Phase = BranchActivityPhase.Waiting });
        await fixture.UntilAsync(() => fixture.Page.HtmlAsync().Result.Contains($"<h2 class=\"branch-activity__state-title\">{text}</h2>", StringComparison.Ordinal));
        Assert.Matches(HiddenBar, StageOf(await fixture.Page.HtmlAsync()));
    }

    [Fact]
    public async Task The_buttons_reach_the_map()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        await fixture.ReportAsync(Open with { IsFollowing = true });
        fixture.Browser.Forget();

        foreach (var label in new[] { "Zoom in", "Zoom out", "Show the whole map", "Follow the changes", "This commit", "Show all dependencies", "Reset the layout", "Play", "Next commit", "Previous commit", "First commit", "Now", "Replay", "Details and outline" })
            await fixture.Page.ClickLabelledAsync(label);
        await fixture.Page.ClickWhereAsync(a => (a.GetValueOrDefault("aria-label") as string)?.StartsWith("Speed ", StringComparison.Ordinal) == true);
        await fixture.Page.ClickAsync("4x");

        Assert.Equal(["zoom(1)", "zoom(-1)", "fit()", "setFollowing(false)", "setShowsCommit(true)", "setAllDependencies(true)", "resetLayout()", "play()", "next()", "previous()", "first()", "last()", "replay()", "setInspectorOpen(false)", "setSpeed(4)"],
            fixture.Browser.Commands.Where(c => !c.StartsWith("files(", StringComparison.Ordinal)));

        await fixture.ReportAsync(Open with { Playback = Open.Playback with { State = BranchActivityPlaybackState.Playing, IsPlaying = true } });
        fixture.Browser.Forget();
        await fixture.Page.ClickLabelledAsync("Pause");
        Assert.Equal(["pause()"], fixture.Browser.Commands.Where(c => !c.StartsWith("files(", StringComparison.Ordinal)));
    }

    /// <summary>What the map shows is chosen on the map. Its title says what is on and what a press does.</summary>
    [Fact]
    public async Task One_commit_or_the_branch_is_a_switch_beside_the_one_that_follows()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        static string Button(string html) => Regex.Match(ToolsOf(html), "<button[^>]*aria-label=\"This commit\"[^>]*>\\s*<i class=\"bi bi-layers-half\"[^>]*></i>").Value;

        var off = await fixture.ReportAsync(Open);
        Assert.Equal(["Give the map the whole page", "Zoom in", "Zoom out", "Show the whole map", "Follow the changes", "This commit", "Show all dependencies", "Reset the layout", "Theatre", "Sound", "Details and outline"],
            Regex.Matches(ToolsOf(off), "<button[^>]*aria-label=\"([^\"]*)\"").Select(m => m.Groups[1].Value));
        Assert.Contains("aria-pressed=\"false\"", Button(off), StringComparison.Ordinal);
        Assert.DoesNotContain(" active", Button(off), StringComparison.Ordinal);
        Assert.Contains("title=\"The branch up to the shown commit is shown. Press to let only the files of that commit stand out.\"", Button(off), StringComparison.Ordinal);

        var on = await fixture.ReportAsync(Open with { ShowsCommit = true });
        Assert.Contains("aria-pressed=\"true\"", Button(on), StringComparison.Ordinal);
        Assert.Contains(" active", Button(on), StringComparison.Ordinal);
        Assert.Contains("title=\"Only the files of the shown commit stand out. Press to show the branch up to it.\"", Button(on), StringComparison.Ordinal);

        var live = await fixture.ReportAsync(Open with { ShowsCommit = true, Playback = Open.Playback with { State = BranchActivityPlaybackState.Live, IsNow = true } });
        Assert.Contains("title=\"Now shows what is not committed. At a commit, only the files of that commit stand out. Press to show the branch up to it there.\"", Button(live), StringComparison.Ordinal);
        Assert.Contains("title=\"Now shows what is not committed. At a commit, the branch up to it is shown. Press for only the files of that commit there.\"", Button(await fixture.ReportAsync(Open with { Playback = Open.Playback with { IsNow = true, Live = false } })), StringComparison.Ordinal); // also with Live off
        // A commit is shown, and the title is about the map again.
        Assert.Equal(Button(off), Button(await fixture.ReportAsync(Open)));
        Assert.Equal(Button(on), Button(await fixture.ReportAsync(Open with { ShowsCommit = true })));
        Assert.DoesNotContain("branch-activity-switch", live[live.IndexOf("<div class=\"branch-activity-timeline\"", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Newer_histories_are_loaded_and_edits_are_passed_on()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => fixture.Browser.Count("load") == 1 && fixture.Browser.Count("setPending") == 1);

        await fixture.Rig.ScanAsync(fixture.Rig.Workspace, null, "feature/x", changedFiles: 3);
        await using (var db = await fixture.Rig.OpenDbAsync())
            await db.WorkspaceGitContextRepositoryStatuses.ExecuteUpdateAsync(s => s.SetProperty(r => r.PathCount, 3));
        fixture.Rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace.Value);
        await fixture.UntilAsync(() => fixture.Browser.Count("setPending") == 2);

        Assert.Equal(1, fixture.Browser.Count("load"));
        Assert.Matches("\"repositoryId\":\\d+,\"count\":3,\"state\":\"Known\",\"version\":\"\\d+\",\"gap\":\"\\d+:\\d+\\.\\d+\"", fixture.Browser.Commands.Last(c => c.StartsWith("setPending", StringComparison.Ordinal)));
    }

    /// <summary>The name stays, and the state says on or off. Only the title says what the camera is at.</summary>
    [Theory]
    [InlineData(false, false, "Follow the changes (F)")]
    [InlineData(true, false, "Follow the changes (F)")]
    [InlineData(true, true, "Following the selected file (F)")]
    public async Task The_follow_button_says_that_a_file_is_held(bool isFollowing, bool isHolding, string title)
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        var html = await fixture.ReportAsync(Open with { IsFollowing = isFollowing, IsHolding = isHolding });
        Assert.Contains($"title=\"{title}\" aria-label=\"Follow the changes\" aria-pressed=\"{(isFollowing ? "true" : "false")}\"", html);
    }

    /// <summary>The script does not compute it: whether the state of every checkout is known, only the bridge can say.</summary>
    [Fact]
    public async Task The_map_is_told_whether_nothing_is_uncommitted()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => fixture.Browser.Count("setPending") == 1);
        Assert.EndsWith("false", Told(), StringComparison.Ordinal); // no status was read yet

        await fixture.Rig.StoreAsync(fixture.Rig.Workspace, 10, Rig.Sha("one"));
        await fixture.UntilAsync(() => Told().EndsWith("true", StringComparison.Ordinal));
        await fixture.Rig.FailAsync(fixture.Rig.Workspace, 11, "GitError", "git failed");
        await fixture.UntilAsync(() => Told().EndsWith("false", StringComparison.Ordinal));

        string Told() => fixture.Browser.Commands.Last(c => c.StartsWith("setPending", StringComparison.Ordinal)).TrimEnd(')', ']', ' ');
    }

    [Fact]
    public async Task When_every_history_failed_the_map_says_so_and_offers_refresh()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Rig.WorkspaceCheckout.Commits = [Rig.Commit("one")];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        await fixture.Rig.SetRowAsync(fixture.Rig.Workspace, row => row.State = GrayMoon.App.Models.BranchHistoryState.Failed);
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => fixture.Browser.Count("setPending") == 1);

        Assert.DoesNotContain("No history could be read.", await fixture.Page.HtmlAsync());
        Assert.Contains("No history could be read.", await fixture.ReportAsync(Open));
    }

    [Fact]
    public async Task A_state_that_could_not_be_read_is_not_shown_as_a_current_one()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        await using (var db = await fixture.Rig.OpenDbAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE WorkspaceGitContextBranchHistories RENAME TO Away");
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => fixture.Browser.Count("setPending") == 1);

        Assert.Contains("The state of the repositories could not be read.", await fixture.Page.HtmlAsync());
        Assert.Equal(0, fixture.Browser.Count("load"));
    }

    [Fact]
    public async Task Refresh_reads_again_but_not_without_a_worker()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => fixture.Browser.Count("load") == 1);
        await fixture.ReportAsync(Open);

        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await fixture.OnPageAsync(() => fixture.View.RefreshAsync());
        await fixture.Rig.SettleAsync();
        Assert.Equal(1, fixture.Notice.Attention); // the Worker card says it, and nothing else does
        Assert.Empty(fixture.Rig.WorkspaceCheckout.Requests);

        fixture.Rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        await fixture.OnPageAsync(() => fixture.View.RefreshAsync());
        await fixture.UntilAsync(() => fixture.Rig.WorkspaceCheckout.Requests.Count == 1);
    }

    [Fact]
    public async Task What_the_browser_saw_reaches_the_bridge()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        fixture.Rig.WorkspaceCheckout.Commits = [Rig.Commit("two", "one"), Rig.Commit("one")];
        await fixture.Rig.OpenAsync(fixture.Rig.Workspace);
        BranchActivityStatus? status = null;
        using var page = fixture.Bridge.Subscribe(work => fixture.OnPageAsync(work), update => { status = update.Status; return Task.CompletedTask; });
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => status is not null);

        await fixture.OnPageAsync(() => { fixture.View.OnLastSeen(0, [new(fixture.Rig.Ctx.RepositoryId, Rig.Commit("one").Sha, null)]); return Task.CompletedTask; });

        await fixture.UntilAsync(() => status!.UnseenCommits == 1);
    }

    [Fact]
    public async Task Search_goes_to_the_map_and_its_results_to_the_page()
    {
        var (fixture, raised) = await StartAsync(more: new() { ["SearchText"] = " api " });
        await using var _f = fixture;
        Assert.Equal(["search(\"api\")"], fixture.Browser.Commands);

        var search = new BranchActivitySearch("api", 2, -1, [new("file", "src/<b>api</b>.cs", "web", null), new("author", "Ada", "", "0123456789")]);
        var html = await fixture.ReportAsync(Open with { Search = search });
        await fixture.ReportAsync(Open with { Search = search with { Items = search.Items.ToList() }, OutlineVersion = "b" });
        Assert.Same(search, Assert.Single(raised));
        Assert.Contains("2 results", html);
        Assert.Contains("Git author, last commit 0123456", html);

        await SetAsync(fixture, ("SearchText", ""));
        await fixture.ReportAsync(Open);
        Assert.Equal("search(\"\")", fixture.Browser.Commands.Last(c => c.StartsWith("search", StringComparison.Ordinal)));
        Assert.Null(raised[^1]);
        await fixture.OnPageAsync(() => fixture.View.OnFocusSearch(0));
        Assert.Equal("search", raised[^1]);
    }

    [Fact]
    public async Task While_the_page_shows_something_else_the_map_waits()
    {
        var (fixture, raised) = await StartAsync();
        await using var _f = fixture;
        var review = new BranchActivityReview { Generation = "g", StepIndex = 1, RepositoryId = 1, Sha = "a" };
        await fixture.OnPageAsync(() => fixture.View.OnReview(0, review));
        Assert.Same(review, Assert.Single(raised));

        await SetAsync(fixture, ("IsShown", false));
        await SetAsync(fixture, ("IsShown", false));
        await SetAsync(fixture, ("IsShown", true));
        Assert.Equal(["setShown(false)", "setShown(true)"], fixture.Browser.Commands);
    }

    // What the map takes over from the other views of the page.

    private static readonly BranchActivityFileToShow Asked = new(1, "src/a.cs", IsUncommitted: false, Folders: [new(1, ""), new(1, "docs", IsClosed: false)]);

    private static (string Name, object? Value) Tells(List<(BranchActivityFileToShow File, bool IsOnMap)> told) =>
        (nameof(BranchActivityView.OnFileShown), EventCallback.Factory.Create<(BranchActivityFileToShow File, bool IsOnMap)>(told, t => told.Add(t)));

    private static List<string> TakenOver(MapFixture fixture) =>
        fixture.Browser.Commands.Where(c => c.StartsWith("showFile", StringComparison.Ordinal) || c.StartsWith("setOutlineFolders", StringComparison.Ordinal)).ToList();

    /// <summary>The file is shown after the folders, which would close the ones above it again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_of_another_view_is_shown_once_as_soon_as_the_map_is_open(bool isOnMap)
    {
        var (fixture, _) = await StartAsync(f => f.Browser.Answer("showFile", _ => isOnMap));
        await using var _f = fixture;
        List<(BranchActivityFileToShow File, bool IsOnMap)> told = [];
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), Asked), Tells(told));
        Assert.Empty(TakenOver(fixture));

        await fixture.ReportAsync(Open);
        Assert.Equal(
            ["setOutlineFolders([{\"RepositoryId\":1,\"Path\":\"\",\"IsClosed\":true},{\"RepositoryId\":1,\"Path\":\"docs\",\"IsClosed\":false}])", "showFile(1, \"src/a.cs\", false, true)"],
            TakenOver(fixture));
        var (file, wasOnMap) = Assert.Single(told);
        Assert.Same(Asked, file);
        Assert.Equal(isOnMap, wasOnMap);

        // Another report or another render of the page is not another wish; the same file asked for again is.
        await fixture.ReportAsync(Open with { OutlineVersion = "b" });
        await SetAsync(fixture, (nameof(BranchActivityView.IsExpanded), true));
        Assert.Single(told);
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), Asked with { Folders = null }));
        Assert.Equal(2, told.Count);
        Assert.Equal(3, TakenOver(fixture).Count);
    }

    [Fact]
    public async Task Without_a_file_only_the_folders_are_taken_over()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        List<(BranchActivityFileToShow File, bool IsOnMap)> told = [];
        await fixture.ReportAsync(Open);
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), Asked with { Path = null, IsAsked = false }), Tells(told));
        Assert.StartsWith("setOutlineFolders(", Assert.Single(TakenOver(fixture)), StringComparison.Ordinal);
        Assert.True(Assert.Single(told).IsOnMap);
    }

    [Fact]
    public async Task While_the_page_shows_something_else_no_file_is_shown()
    {
        var (fixture, _) = await StartAsync(more: new() { [nameof(BranchActivityView.IsShown)] = false });
        await using var _f = fixture;
        await fixture.ReportAsync(Open);
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), Asked));
        Assert.Empty(TakenOver(fixture));

        await SetAsync(fixture, (nameof(BranchActivityView.IsShown), true));
        Assert.Equal(2, TakenOver(fixture).Count);
        // The map is told first that it is shown: a hidden one would not go there.
        Assert.True(fixture.Browser.Commands.IndexOf("setShown(true)") < fixture.Browser.Commands.IndexOf(TakenOver(fixture)[0]));
    }

    /// <summary>The map waits for the status and the list, and not the page: only the map knows when the person selects something else meanwhile. The answer can take longer than the minute that Blazor gives a call.</summary>
    [Fact]
    public async Task An_uncommitted_file_is_given_to_the_map_before_the_status_is_here_and_without_a_time_limit()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        await fixture.ReportAsync(Open);
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), new BranchActivityFileToShow(1, "new.cs", IsUncommitted: true)));
        Assert.Equal(["showFile(1, \"new.cs\", true, true)"], TakenOver(fixture));
        Assert.Equal(0, fixture.Browser.Count("setPending"));
        Assert.DoesNotContain("showFile", fixture.Browser.Limited);
    }

    /// <summary>The script sends its next report only after the answer to this one, and the bridge the next status, which the map needs to answer.</summary>
    [Fact]
    public async Task While_the_map_looks_for_the_file_reports_and_statuses_go_on()
    {
        var held = new TaskCompletionSource();
        var (fixture, _) = await StartAsync(f => { f.Browser.Wait = name => name == "showFile" ? held.Task : Task.CompletedTask; f.Browser.Answer("showFile", _ => true); });
        await using var _f = fixture;
        List<(BranchActivityFileToShow File, bool IsOnMap)> told = [];
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), Asked), Tells(told));

        var reporting = fixture.ReportAsync(Open);
        await fixture.UntilAsync(() => fixture.Browser.Count("showFile") == 1);
        await fixture.UntilAsync(() => reporting.IsCompleted);
        Assert.Contains("No renderer is loaded.", await fixture.ReportAsync(Open with { RendererError = "No renderer is loaded." }));
        fixture.Bridge.Open(fixture.Rig.Ctx.WorkspaceId, fixture.Rig.Workspace);
        await fixture.UntilAsync(() => fixture.Browser.Count("setPending") == 1 && !fixture.Bridge.IsBusy);
        Assert.Empty(told);

        held.SetResult();
        await fixture.UntilAsync(() => told.Count == 1);
        Assert.True(told[0].IsOnMap);
    }

    /// <summary>Only the map can say that a file has no place there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_an_answer_nothing_is_said_about_the_file(bool isGone)
    {
        var (fixture, _) = await StartAsync(f => f.Browser.Failures["showFile"] = isGone ? new TaskCanceledException() : new JSException("It failed."));
        await using var _f = fixture;
        List<(BranchActivityFileToShow File, bool IsOnMap)> told = [];
        await fixture.ReportAsync(Open);
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), Asked), Tells(told));
        await fixture.UntilAsync(() => fixture.Browser.Count("showFile") == 1);
        await fixture.OnPageAsync(() => Task.CompletedTask);
        Assert.Empty(told);
        Assert.Equal(isGone ? 0 : 1, fixture.Log.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error));
    }

    /// <summary>The answer can wait for a list of files. When the map ended meanwhile, it is not about the next one.</summary>
    [Fact]
    public async Task An_answer_of_a_map_that_ended_is_not_told()
    {
        var held = new TaskCompletionSource();
        var (fixture, _) = await StartAsync(f => f.Browser.Wait = name => name == "showFile" ? held.Task : Task.CompletedTask);
        await using var _f = fixture;
        List<(BranchActivityFileToShow File, bool IsOnMap)> told = [];
        await fixture.ReportAsync(Open);
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), Asked), Tells(told));
        Assert.Equal(1, fixture.Browser.Count("showFile"));
        await SetAsync(fixture, (nameof(BranchActivityView.ContextId), new WorkspaceFeatureContextId(77)));
        await fixture.OnPageAsync(() => { held.SetResult(); return Task.CompletedTask; });
        await fixture.OnPageAsync(() => Task.CompletedTask); // after what was waiting
        Assert.Empty(told);
    }

    /// <summary>The person chose another file while the map still looked for the first one, or for its folders.</summary>
    [Theory]
    [InlineData("showFile", 2)]
    [InlineData("setOutlineFolders", 1)] // the late one must not take the map back
    public async Task Only_the_file_that_the_page_wants_now_is_told(string slow, int shown)
    {
        var held = new TaskCompletionSource();
        var waits = new Queue<Task>([held.Task]);
        var (fixture, _) = await StartAsync(f => f.Browser.Wait = name => name == slow && waits.TryDequeue(out var wait) ? wait : Task.CompletedTask);
        await using var _f = fixture;
        List<(BranchActivityFileToShow File, bool IsOnMap)> told = [];
        await fixture.ReportAsync(Open);
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), Asked), Tells(told));
        Assert.Empty(waits);
        var second = new BranchActivityFileToShow(1, "b.cs", IsUncommitted: false);
        await SetAsync(fixture, (nameof(BranchActivityView.FileToShow), second));
        await fixture.OnPageAsync(() => { held.SetResult(); return Task.CompletedTask; });
        await fixture.OnPageAsync(() => Task.CompletedTask); // after what was waiting

        Assert.Same(second, Assert.Single(told).File);
        Assert.Equal(shown, fixture.Browser.Count("showFile"));
        Assert.Equal("showFile(1, \"b.cs\", false, true)", TakenOver(fixture)[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_map_says_whether_it_leads_to_changes(bool hasData)
    {
        var (fixture, _) = await StartAsync(f => f.Browser.Answer("leaveToChanges", _ => hasData));
        await using var _f = fixture;
        var leads = !hasData;
        await fixture.OnPageAsync(async () => leads = await fixture.View.LeaveToChangesAsync());
        Assert.Equal(hasData, leads);
        Assert.Contains("leaveToChanges()", fixture.Browser.Commands);
    }

    /// <summary>The page goes to Changes itself then.</summary>
    [Fact]
    public async Task A_map_that_could_not_start_does_not_lead_to_changes()
    {
        var (fixture, _) = await StartAsync(f => f.Browser.Failures["grayMoonActivity.host.mount"] = new JSException("Could not find 'grayMoonActivity.host.mount'."));
        await using var _f = fixture;
        var leads = true;
        await fixture.OnPageAsync(async () => leads = await fixture.View.LeaveToChangesAsync());
        Assert.False(leads);
    }

    [Fact]
    public async Task A_browser_that_is_gone_is_not_an_error()
    {
        var (fixture, _) = await StartAsync();
        await using var _f = fixture;
        await fixture.ReportAsync(Open);
        foreach (var name in new[] { "zoom", "dispose" })
            fixture.Browser.Failures[name] = new JSDisconnectedException("gone");

        await fixture.Page.ClickLabelledAsync("Zoom in");
        await fixture.OnPageAsync(async () => await fixture.View.DisposeAsync());

        Assert.DoesNotContain(fixture.Log.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
    }
}
