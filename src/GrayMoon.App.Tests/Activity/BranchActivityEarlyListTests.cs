using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Activity;

/// <summary>The panel beside a map that is not there yet, or that cannot be there, and what it says when nothing is uncommitted.</summary>
public sealed class BranchActivityEarlyListTests
{
    private const string Tree = "the tree of the page";

    private static readonly BranchActivityRemembered Files = new(ShowsOutline: true);

    private static readonly BranchActivityReport Open = new()
    {
        Phase = BranchActivityPhase.Open, RepositoryCount = 1, StepCount = 3, OutlineVersion = "a", IsNow = true, OpensChanges = true, Overview = new() { Totals = [0, 1, 2, 0, 0, 0] },
        Moment = new BranchActivityCommit { Position = 3, RepositoryId = 1, Repository = "api", Sha = "0123456789", Subject = "Fix it", Author = "Ada", FileCount = 1 },
    };

    private static async Task<(MapFixture Fixture, List<string> Raised)> StartAsync(
        BranchActivityRemembered remembered, BranchActivityWorkingFiles files = BranchActivityWorkingFiles.Some, bool isHistoryFailed = false, Action<MapFixture>? prepare = null, BranchActivityNowText? now = null)
    {
        var fixture = await MapFixture.CreateAsync();
        prepare?.Invoke(fixture);
        var raised = new List<string>();
        RenderFragment<BranchActivitySelection?> tree = selected => builder => builder.AddContent(0, $"{Tree}, {selected?.Path ?? "nothing"}");
        await fixture.Page.RenderAsync<BranchActivityView>(new()
        {
            [nameof(BranchActivityView.WorkspaceId)] = fixture.Rig.Ctx.WorkspaceId,
            [nameof(BranchActivityView.ContextId)] = fixture.Rig.Workspace,
            [nameof(BranchActivityView.WorkingChanges)] = tree,
            [nameof(BranchActivityView.Remembered)] = remembered,
            [nameof(BranchActivityView.WorkingFiles)] = files,
            [nameof(BranchActivityView.IsHistoryFailed)] = isHistoryFailed,
            [nameof(BranchActivityView.Now)] = now ?? BranchActivityNowText.Of(null, files, isHistoryFailed),
            [nameof(BranchActivityView.OnRetryHistory)] = EventCallback.Factory.Create(raised, () => raised.Add("retry")),
            [nameof(BranchActivityView.OnChangesWithoutMap)] = EventCallback.Factory.Create(raised, () => raised.Add("changes")),
        });
        return (fixture, raised);
    }

    private static string PanelOf(string html) => Regex.Match(html, "<aside[^>]*data-activity=\"panel\"[\\s\\S]*?</aside>").Value;

    private static async Task<string> PanelOf(MapFixture fixture) => PanelOf(await fixture.Page.HtmlAsync());

    private static void NoMap(MapFixture fixture) => fixture.Browser.Failures["grayMoonActivity.host.mount"] = new JSException("missing");

    // ---- the list before the map

    [Fact]
    public async Task The_list_is_there_before_the_script_and_stays_until_the_map_is_open()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = await MapFixture.CreateAsync();
        await using var _f = fixture;
        fixture.Browser.HeldMount = held;
        RenderFragment<BranchActivitySelection?> tree = _ => builder => builder.AddContent(0, Tree);
        var rendering = fixture.Page.RenderAsync<BranchActivityView>(new()
        {
            ["WorkspaceId"] = fixture.Rig.Ctx.WorkspaceId, ["ContextId"] = fixture.Rig.Workspace, ["WorkingChanges"] = tree, ["Remembered"] = Files, ["WorkingFiles"] = BranchActivityWorkingFiles.Some,
        });
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 1);
        Assert.Contains(Tree, await PanelOf(fixture));
        held.SetResult();
        await rendering;

        foreach (var phase in new[] { BranchActivityPhase.Loading, BranchActivityPhase.Waiting, BranchActivityPhase.Failed })
            Assert.Contains(Tree, PanelOf(await fixture.ReportAsync(new() { Phase = phase })));
        // Toward Now, in a catch-up or in the first story.
        Assert.Contains(Tree, PanelOf(await fixture.ReportAsync(Open with { OpensChanges = false })));
        Assert.Contains(Tree, PanelOf(await fixture.ReportAsync(Open)));
        Assert.DoesNotContain(Tree, PanelOf(await fixture.ReportAsync(Open with { IsNow = false, OpensChanges = false })));
    }

    [Fact]
    public async Task The_remembered_file_is_marked_until_the_map_says_what_is_selected()
    {
        var (fixture, _) = await StartAsync(Files with { Selected = new(1, "src/a.cs") });
        await using var _f = fixture;
        Assert.Contains($"{Tree}, src/a.cs", await PanelOf(fixture));
        Assert.Contains($"{Tree}, src/a.cs", PanelOf(await fixture.ReportAsync(new() { Phase = BranchActivityPhase.Loading })));
        Assert.Contains($"{Tree}, nothing", PanelOf(await fixture.ReportAsync(Open)));
    }

    [Fact]
    public async Task A_panel_that_was_closed_is_closed_from_the_first_picture()
    {
        var (fixture, _) = await StartAsync(Files with { IsInspectorOpen = false });
        await using var _f = fixture;
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains("git-changes-splitter--review-expanded", html);
        Assert.DoesNotContain("<button", PanelOf(html));
    }

    /// <summary>The list does not come first and go then. Without a map it is all there is, wherever the person was.</summary>
    [Fact]
    public async Task At_an_earlier_stop_the_list_is_only_there_when_no_map_will_be()
    {
        var earlier = Files with { IsNow = false };
        var (fixture, _) = await StartAsync(earlier);
        await using (fixture)
        {
            var panel = await PanelOf(fixture);
            Assert.DoesNotContain(Tree, panel);
            Assert.Contains("The map is loading.", panel);
            Assert.DoesNotContain("Show the files", panel);
            // Its stored commit is gone, and it opens at Now.
            Assert.Contains(Tree, PanelOf(await fixture.ReportAsync(Open with { Notice = "end" })));
        }

        (fixture, _) = await StartAsync(earlier);
        await using (fixture)
            Assert.Contains(Tree, PanelOf(await fixture.ReportAsync(new() { Phase = BranchActivityPhase.Failed })));
        (fixture, _) = await StartAsync(earlier, prepare: NoMap);
        await using (fixture)
            Assert.Contains(Tree, await PanelOf(fixture));
        (fixture, _) = await StartAsync(earlier, isHistoryFailed: true);
        await using (fixture)
        {
            Assert.Contains(Tree, await PanelOf(fixture));
            Assert.Empty(fixture.Browser.Calls); // the record stays as it is
        }
    }

    /// <summary>What the browser remembers is read by a script too, so it can be missing. Without a map the files are all that the panel has.</summary>
    [Theory]
    [InlineData("script")]
    [InlineData("history")]
    [InlineData("phase")]
    public async Task Without_a_map_the_panel_opens_on_the_files(string failure)
    {
        foreach (var remembered in new[] { BranchActivityRemembered.Nothing, Files with { ListsCommits = true } })
        {
            var (fixture, _) = await StartAsync(remembered, isHistoryFailed: failure == "history", prepare: failure == "script" ? NoMap : null);
            await using var _f = fixture;
            if (failure == "phase")
                await fixture.ReportAsync(new() { Phase = BranchActivityPhase.Failed, Panel = new(remembered.ShowsOutline, remembered.ListsCommits) });

            Assert.Contains(Tree, await PanelOf(fixture));
            Assert.DoesNotContain("keepPanel", string.Join(' ', fixture.Browser.Commands)); // nobody chose it
            if (failure == "phase") // the next attempt worked
                Assert.DoesNotContain(Tree, PanelOf(await fixture.ReportAsync(Open with { Panel = new(remembered.ShowsOutline, remembered.ListsCommits) })));
        }
    }

    /// <summary>One try after the other: the panel does not go to and fro between the files and the tab of the last visit.</summary>
    [Fact]
    public async Task After_a_failure_the_files_stay_until_the_map_is_open()
    {
        var (fixture, _) = await StartAsync(Files with { ListsCommits = true, IsNow = false });
        await using var _f = fixture;
        var tabs = new BranchActivityPanelTabs(ShowsOutline: true, ListsCommits: true);

        foreach (var phase in new[] { BranchActivityPhase.Failed, BranchActivityPhase.Loading, BranchActivityPhase.Failed, BranchActivityPhase.Waiting })
            Assert.Contains(Tree, PanelOf(await fixture.ReportAsync(new() { Phase = phase, Panel = tabs })));

        Assert.DoesNotContain(Tree, PanelOf(await fixture.ReportAsync(Open with { Panel = tabs })));
    }

    [Theory]
    [InlineData(false, "The map is loading.")]
    [InlineData(true, "There is no map")]
    public async Task A_tab_that_needs_the_map_says_why_it_is_empty_and_leads_to_the_list(bool hasFailed, string text)
    {
        foreach (var remembered in new[] { Files with { ShowsOutline = false }, Files with { ListsCommits = true } })
        {
            var (fixture, _) = await StartAsync(remembered, prepare: hasFailed ? NoMap : null);
            await using var _f = fixture;
            if (hasFailed)
                await fixture.ClickAsync(remembered.ListsCommits ? "Commits" : "Details");
            var panel = await PanelOf(fixture);
            Assert.Contains(text, panel);
            Assert.DoesNotContain(Tree, panel);

            await fixture.ClickAsync("Show the files");

            Assert.Contains(Tree, await PanelOf(fixture));
        }
    }

    /// <summary>The choice was made before the map was open. The map has an older one, and gets this one.</summary>
    [Fact]
    public async Task A_tab_that_is_chosen_early_stays_and_is_kept()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = await MapFixture.CreateAsync();
        await using var _f = fixture;
        fixture.Browser.HeldMount = held;
        RenderFragment<BranchActivitySelection?> tree = _ => builder => builder.AddContent(0, Tree);
        var rendering = fixture.Page.RenderAsync<BranchActivityView>(new()
        {
            ["WorkspaceId"] = fixture.Rig.Ctx.WorkspaceId, ["ContextId"] = fixture.Rig.Workspace, ["WorkingChanges"] = tree, ["Remembered"] = BranchActivityRemembered.Nothing, ["WorkingFiles"] = BranchActivityWorkingFiles.Some,
        });
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 1);
        await fixture.ClickAsync("Outline");
        held.SetResult();
        await rendering;

        var panel = PanelOf(await fixture.ReportAsync(Open with { Panel = new(ShowsOutline: false, ListsCommits: false) }));

        Assert.Contains(Tree, panel);
        Assert.Contains("keepPanel(True, False)", fixture.Browser.Commands, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Without_a_choice_the_tabs_are_those_of_the_map()
    {
        var (fixture, _) = await StartAsync(Files);
        await using var _f = fixture;
        Assert.DoesNotContain(Tree, PanelOf(await fixture.ReportAsync(Open with { Panel = new(ShowsOutline: false, ListsCommits: false) })));
        Assert.Equal(0, fixture.Browser.Count("keepPanel"));
    }

    [Fact]
    public async Task Changes_leads_to_the_list_of_the_page_without_a_map()
    {
        var (fixture, raised) = await StartAsync(Files);
        await using var _f = fixture;
        await fixture.ClickAsync("Changes");
        Assert.Equal(["changes"], raised);
        Assert.Equal(0, fixture.Browser.Count("review"));
    }

    // ---- a history that cannot be opened

    [Fact]
    public async Task A_history_that_cannot_be_opened_is_said_in_the_place_of_the_map_and_starts_none()
    {
        var (fixture, raised) = await StartAsync(Files, isHistoryFailed: true);
        await using var _f = fixture;
        var html = await fixture.Page.HtmlAsync();
        Assert.Matches("data-activity=\"stage\"[\\s\\S]*Branch Activity could not be opened\\.[\\s\\S]*Try again", html);
        Assert.DoesNotContain("Try again", PanelOf(html)); // the files are there
        Assert.Equal(0, fixture.Browser.Count("grayMoonActivity.host.mount"));
        await fixture.ClickAsync("Try again");
        Assert.Equal(["retry"], raised);

        await fixture.OnPageAsync(() => fixture.View.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["IsHistoryFailed"] = false })));

        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 1);
        Assert.DoesNotContain("could not be opened", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task A_history_that_fails_later_ends_the_map()
    {
        var (fixture, _) = await StartAsync(Files);
        await using var _f = fixture;
        await fixture.ReportAsync(Open);
        await fixture.OnPageAsync(() => fixture.View.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["IsHistoryFailed"] = true })));
        Assert.Equal(1, fixture.Browser.Count("dispose"));
        Assert.Contains("could not be opened", await fixture.Page.HtmlAsync());
    }

    // ---- nothing uncommitted

    private static BranchActivityRepositoryStatus Repository(int id, string name, BranchActivityUnknownReason? unknown = null, string? error = null, bool hasCheckout = true) =>
        new(id, "Ready", "Complete", null, null, unknown is null && hasCheckout ? 0 : null)
        {
            Name = name, Gap = unknown is null ? "1" : null, ReadError = error,
            PendingState = !hasCheckout ? BranchActivityPendingState.NoCheckout : unknown is null ? BranchActivityPendingState.Known : BranchActivityPendingState.Unknown,
        };

    private static BranchActivityStatus Status(params BranchActivityRepositoryStatus[] repositories) => new()
    {
        WorkspaceId = 1, ContextId = 1, Monitoring = BranchActivityMonitoring.Active, UnseenCommits = 0, HasCommits = true, Repositories = repositories,
        UncommittedFiles = repositories.Any(r => r.PendingState == BranchActivityPendingState.Unknown) ? null : 0,
    };

    private static async Task<string> SayAsync(BranchActivityStatus? status, BranchActivityWorkingFiles files = BranchActivityWorkingFiles.None, bool isHistoryFailed = false, bool hasCommits = true, bool isMapReady = true)
    {
        await using var fixture = await MapFixture.CreateAsync();
        await fixture.Page.RenderAsync<BranchActivityNowState>(new()
        {
            ["Now"] = BranchActivityNowText.Of(status, files, isHistoryFailed), ["HasFiles"] = files == BranchActivityWorkingFiles.Some, ["HasCommits"] = hasCommits, ["IsMapReady"] = isMapReady,
        });
        return await fixture.Page.HtmlAsync();
    }

    private const string NotKnown = "It is not known what is uncommitted", Clean = "Nothing to commit", Newest = "Review the newest commit";

    [Fact]
    public async Task A_clean_context_says_so_and_offers_the_newest_commit()
    {
        var clean = Status(Repository(1, "api"), Repository(2, "web", hasCheckout: false));
        Assert.True(clean.IsClean);
        var html = await SayAsync(clean);
        Assert.Contains(Clean, html);
        Assert.Matches($"<button(?![^>]*\\sdisabled)[^>]*>{Newest}</button>", html);
        Assert.Matches($"<button[^>]*\\sdisabled[^>]*>{Newest}</button>", await SayAsync(clean, isMapReady: false));
        html = await SayAsync(clean, hasCommits: false);
        Assert.Contains(Clean, html);
        Assert.DoesNotContain("<button", html);
    }

    public static TheoryData<string, BranchActivityStatus?, BranchActivityWorkingFiles, string[]> Unknown => new()
    {
        { "paused", Status(Repository(1, "api")) with { Monitoring = BranchActivityMonitoring.Paused }, BranchActivityWorkingFiles.None, [NotKnown, "Monitoring is paused"] },
        { "away", Status(Repository(1, "api")) with { Monitoring = BranchActivityMonitoring.WorkerAway }, BranchActivityWorkingFiles.None, [NotKnown, "The Worker is not connected."] },
        { "not read", Status(Repository(1, "api", BranchActivityUnknownReason.NotRead)), BranchActivityWorkingFiles.None, [NotKnown, "No read since the last interruption: api."] },
        { "failed", Status(Repository(1, "api", BranchActivityUnknownReason.ReadFailed, "bad HEAD"), Repository(2, "web")), BranchActivityWorkingFiles.None, [NotKnown, "Could not be read: api.", "bad HEAD"] },
        {
            "both", Status(Repository(1, "api", BranchActivityUnknownReason.NotRead), Repository(2, "web", BranchActivityUnknownReason.ReadFailed, "bad HEAD")), BranchActivityWorkingFiles.None,
            [NotKnown, "Could not be read, or not since the last interruption: web, api."]
        },
        { "database", Status(Repository(1, "api")) with { IsReadFailed = true }, BranchActivityWorkingFiles.None, [NotKnown, "The state of the repositories could not be read."] },
        { "files", Status(Repository(1, "api")), BranchActivityWorkingFiles.Failed, [NotKnown, "The working changes could not be loaded."] },
    };

    [Theory]
    [MemberData(nameof(Unknown))]
    public async Task What_is_not_known_is_never_said_to_be_nothing(string name, BranchActivityStatus? status, BranchActivityWorkingFiles files, string[] texts)
    {
        Assert.NotEmpty(name);
        var html = await SayAsync(status, files);
        Assert.All(texts, text => Assert.Contains(text, html));
        Assert.DoesNotContain(Clean, html);
        Assert.DoesNotContain(Newest, html);
    }

    /// <summary>The page or the bridge is a moment behind the other one.</summary>
    [Fact]
    public async Task Until_both_have_answered_nothing_is_claimed()
    {
        foreach (var html in new[]
        {
            await SayAsync(null), await SayAsync(Status(Repository(1, "api")), BranchActivityWorkingFiles.Reading),
        })
        {
            Assert.DoesNotContain(Clean, html);
            Assert.DoesNotContain(NotKnown, html);
            Assert.Contains("Reading", html);
        }
    }

    /// <summary>The page and the bridge hear of a commit or a save one after the other.</summary>
    [Fact]
    public void Between_two_answers_nothing_is_claimed_and_reading_is_not_said_again()
    {
        var clean = Status(Repository(1, "api"));
        var two = Status(Repository(1, "api") with { PendingCount = 2 }) with { UncommittedFiles = 2 };
        BranchActivityNowText Say(BranchActivityStatus? status, BranchActivityWorkingFiles files, BranchActivityNowText? before) => BranchActivityNowText.Of(status, files, false, before);

        // A commit: the page has no file any more, and the bridge still counts two.
        var files = Say(two, BranchActivityWorkingFiles.Some, null);
        Assert.Equal((BranchActivityNowKind.Files, null), (files.Kind, files.Text));
        Assert.True(files.IsZeroKnown);
        var between = Say(two, BranchActivityWorkingFiles.None, files);
        Assert.Equal((null, null, false, null), (between.Title, between.Text, between.IsZeroKnown, between.Label));
        Assert.Equal(between, Say(two, BranchActivityWorkingFiles.None, between)); // a render in between
        // The next answer of the bridge ends it, whatever it is.
        Assert.Equal("2 uncommitted files are not shown yet", Say(two with { UnseenCommits = 1 }, BranchActivityWorkingFiles.None, between).Text);
        var nothing = Say(clean, BranchActivityWorkingFiles.None, between);
        Assert.Equal(BranchActivityNowKind.Clean, nothing.Kind);

        // A save: the bridge knows it first, or for good when the news for the page was lost. Then "clean" is wrong.
        var toCome = Say(two, BranchActivityWorkingFiles.None, nothing);
        Assert.Equal((BranchActivityNowKind.FilesToCome, "2 uncommitted files are not shown yet", false), (toCome.Kind, toCome.Text, toCome.IsZeroKnown));
        Assert.Equal(toCome, Say(two, BranchActivityWorkingFiles.None, toCome));
        Assert.Equal(BranchActivityNowKind.Files, Say(two, BranchActivityWorkingFiles.Some, toCome).Kind);

        // A load of the page, and another look at the same context.
        Assert.Same(nothing, Say(clean, BranchActivityWorkingFiles.Reading, nothing));
        // Nobody proves it without the bridge.
        foreach (var read in new[] { BranchActivityWorkingFiles.None, BranchActivityWorkingFiles.Reading })
            Assert.Equal(BranchActivityNowKind.Reading, Say(null, read, nothing).Kind);
        // A doubt counts more than what was said before.
        Assert.Equal(BranchActivityNowKind.NotKnown, Say(clean with { Monitoring = BranchActivityMonitoring.Paused }, BranchActivityWorkingFiles.Reading, nothing).Kind);
        Assert.Equal(BranchActivityNowKind.NotKnown, Say(clean with { Monitoring = BranchActivityMonitoring.WorkerAway }, BranchActivityWorkingFiles.Reading, nothing).Kind);
        Assert.Equal(BranchActivityNowKind.HistoryFailed, BranchActivityNowText.Of(clean, BranchActivityWorkingFiles.Reading, true, nothing).Kind);
        Assert.Equal(BranchActivityNowKind.Reading, Say(two, BranchActivityWorkingFiles.Reading, nothing).Kind); // clean is not true any more
        // After a failure there is nothing to keep.
        Assert.Equal(BranchActivityNowKind.Reading, Say(null, BranchActivityWorkingFiles.None, BranchActivityNowText.Of(clean, BranchActivityWorkingFiles.None, true, nothing)).Kind);
    }

    [Fact]
    public void A_context_without_repositories_is_not_read_for_ever()
    {
        var text = BranchActivityNowText.Of(Status(), BranchActivityWorkingFiles.None, false);
        Assert.Equal((BranchActivityNowKind.NoCheckout, "No repositories here"), (text.Kind, text.Title));
    }

    /// <summary>Above the list there is room for one line, and the tooltip has all of it.</summary>
    [Fact]
    public async Task Only_the_first_line_of_an_error_is_said()
    {
        var error = "\r\n " + new string('x', 200) + "\r\nsecond";
        var status = Status(Repository(1, "api", BranchActivityUnknownReason.ReadFailed, error));
        var said = BranchActivityNowText.Of(status, BranchActivityWorkingFiles.Some, false);
        Assert.Equal("Could not be read: api. " + new string('x', 160) + "...", said.Text);
        Assert.Contains("second", said.Tooltip);
        Assert.Equal("Could not be read: api. " + error.Trim(), said.Tooltip); // whole, and once
        Assert.Contains("second", await SayAsync(status));
        Assert.Equal("Could not be read: api. bad HEAD", BranchActivityNowText.Of(Status(Repository(1, "api", BranchActivityUnknownReason.ReadFailed, "bad HEAD\nmore")), BranchActivityWorkingFiles.None, false).Text);
        // With several, each error has its name.
        status = Status(Repository(1, "api", BranchActivityUnknownReason.ReadFailed, "bad"), Repository(2, "web", BranchActivityUnknownReason.ReadFailed, "worse"));
        Assert.Equal(string.Join(Environment.NewLine, "Could not be read: api, web.", "api: bad", "web: worse"), BranchActivityNowText.Of(status, BranchActivityWorkingFiles.Some, false).Tooltip);
    }

    /// <summary>A button inside would be spoken with the text.</summary>
    [Fact]
    public async Task The_buttons_are_outside_the_spoken_text()
    {
        foreach (var html in new[] { await SayAsync(Status(Repository(1, "api"))), await SayAsync(null, isHistoryFailed: true) })
            Assert.Matches("<div role=\"status\">(?:(?!<button)[\\s\\S])*?</div>\\s*<button", html);
    }

    [Fact]
    public async Task Beside_files_one_line_names_three_repositories_at_most()
    {
        BranchActivityRepositoryStatus Failed(int id) => Repository(id, "r" + id, BranchActivityUnknownReason.ReadFailed, "no");
        Assert.DoesNotContain("<p", await SayAsync(Status(Repository(1, "api")), BranchActivityWorkingFiles.Some));
        var html = await SayAsync(Status(Repository(9, "api"), Failed(1)), BranchActivityWorkingFiles.Some);
        Assert.Contains("Could not be read: r1.", html);
        Assert.Single(Regex.Matches(html, "<p\\b"));
        Assert.Contains("Could not be read: r1, r2, r3.", await SayAsync(Status(Failed(1), Failed(2), Failed(3)), BranchActivityWorkingFiles.Some));
        Assert.Contains("Could not be read: r1, r2, r3 and 2 others.", await SayAsync(Status(Failed(1), Failed(2), Failed(3), Failed(4), Failed(5)), BranchActivityWorkingFiles.Some));
        Assert.Contains("Could not be read: r1, r2, r3 and 1 other.", await SayAsync(Status(Failed(1), Failed(2), Failed(3), Failed(4))));
    }

    [Fact]
    public async Task Without_a_checkout_there_is_nothing_to_commit_in_and_no_button()
    {
        var html = await SayAsync(Status(Repository(1, "api", hasCheckout: false)));
        Assert.Contains("No repository has a checkout here", html);
        Assert.DoesNotContain(Clean, html);
        Assert.DoesNotContain("<button", html);
        // Its folders are only on their way.
        Assert.Contains("Monitoring is paused", await SayAsync(Status(Repository(1, "api", hasCheckout: false)) with { Monitoring = BranchActivityMonitoring.Paused }));
    }

    [Fact]
    public async Task Without_a_history_and_files_the_panel_says_why_it_knows_nothing_and_can_try_again()
    {
        var (fixture, raised) = await StartAsync(Files, BranchActivityWorkingFiles.None, isHistoryFailed: true);
        await using var _f = fixture;
        var panel = await PanelOf(fixture);
        Assert.Contains(NotKnown, panel);
        Assert.Contains("Branch Activity could not be opened.", panel);
        Assert.DoesNotContain(Tree, panel);
        await fixture.Page.ClickWhereAsync(a => a.TryGetValue("class", out var c) && c is "btn btn-sm btn-outline-secondary text-nowrap");
        Assert.Equal(["retry"], raised);
    }

    /// <summary>At Now it is at the top in every tab, so that the files of commits below it do not look like uncommitted ones. At a commit it is not there.</summary>
    [Fact]
    public async Task The_panel_says_it_at_now_in_every_tab()
    {
        var (fixture, _) = await StartAsync(Files, BranchActivityWorkingFiles.None, prepare: f => f.Browser.Answer("outline", _ => new BranchActivityPart<BranchActivityOutlineRow>(1, [new() { RepositoryId = 1, Name = "of the commits", Kind = BranchActivityNodeKind.Repository, State = "Ready" }])),
            now: BranchActivityNowText.Of(Status(Repository(1, "api", BranchActivityUnknownReason.NotRead)), BranchActivityWorkingFiles.None, false));
        await using var _f = fixture;
        var panel = PanelOf(await fixture.ReportAsync(Open));
        Assert.Contains(NotKnown, panel);
        Assert.DoesNotContain("of the commits", panel);
        Assert.DoesNotContain(Tree, panel);
        await fixture.ClickAsync("Details");
        Assert.Contains(NotKnown, await PanelOf(fixture));
        await fixture.ClickAsync("Outline");

        panel = PanelOf(await fixture.ReportAsync(Open with { IsNow = false, OpensChanges = false }));

        Assert.DoesNotContain(NotKnown, panel);
        Assert.Contains("of the commits", panel);
    }
}
