using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Activity;

/// <summary>What the view says to the page while the map is not there yet, or cannot be there, and what is said when nothing is uncommitted.</summary>
public sealed class BranchActivityEarlyListTests
{
    private static readonly ChangesStop AtNow = new(true, true, false, null), TowardNow = new(true, false, false, null), Elsewhere = new(false, false, false, null);

    private static readonly BranchActivityReport Open = new()
    {
        Phase = BranchActivityPhase.Open, RepositoryCount = 1, StepCount = 3, OutlineVersion = "a", IsNow = true, Stop = new(true, true, false, null), Overview = new() { Totals = [0, 1, 2, 0, 0, 0] },
        Moment = new BranchActivityCommit { Position = 3, RepositoryId = 1, Repository = "api", Sha = "0123456789", Subject = "Fix it", Author = "Ada", FileCount = 1 },
    };

    private sealed record Told(List<ChangesStop> Stops, List<BranchActivityPanelState> Panels, List<string> Raised)
    {
        public ChangesStop Stop => Stops[^1];
        public BranchActivityPanelState Panel => Panels[^1];
    }

    private static async Task<(MapFixture Fixture, Told Told)> StartAsync(BranchActivityRemembered remembered, bool isHistoryFailed = false, Action<MapFixture>? prepare = null)
    {
        var fixture = await MapFixture.CreateAsync();
        prepare?.Invoke(fixture);
        var told = new Told([], [], []);
        await fixture.ShowAsync(Parameters(fixture, told, remembered, isHistoryFailed));
        return (fixture, told);
    }

    private static Dictionary<string, object?> Parameters(MapFixture fixture, Told told, BranchActivityRemembered remembered, bool isHistoryFailed = false) => new()
    {
        [nameof(BranchActivityView.WorkspaceId)] = fixture.Rig.Ctx.WorkspaceId,
        [nameof(BranchActivityView.ContextId)] = fixture.Rig.Workspace,
        [nameof(BranchActivityView.Remembered)] = remembered,
        [nameof(BranchActivityView.IsHistoryFailed)] = isHistoryFailed,
        [nameof(BranchActivityView.OnStopChanged)] = EventCallback.Factory.Create<ChangesStop>(told, told.Stops.Add),
        [nameof(BranchActivityView.OnPanelChanged)] = EventCallback.Factory.Create<BranchActivityPanelState>(told, told.Panels.Add),
        [nameof(BranchActivityView.OnRetryHistory)] = EventCallback.Factory.Create(told, () => told.Raised.Add("retry")),
    };

    private static void NoMap(MapFixture fixture) => fixture.Browser.Failures["grayMoonActivity.host.mount"] = new JSException("missing");

    // ---- before the map

    /// <summary>The page lists the uncommitted files from this, so the list is there before the script and stays until the map is open.</summary>
    [Fact]
    public async Task The_stop_is_now_before_the_script_and_until_the_map_is_open()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = await MapFixture.CreateAsync();
        await using var _f = fixture;
        fixture.Browser.HeldMount = held;
        var told = new Told([], [], []);
        var rendering = fixture.ShowAsync(Parameters(fixture, told, BranchActivityRemembered.Nothing));
        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 1);
        Assert.Equal((TowardNow, false), (told.Stop, told.Panel.IsMapReady));
        held.SetResult();
        await rendering;

        foreach (var phase in new[] { BranchActivityPhase.Loading, BranchActivityPhase.Waiting, BranchActivityPhase.Failed })
        {
            await fixture.ReportAsync(new() { Phase = phase });
            Assert.Equal((phase is BranchActivityPhase.Failed ? AtNow : TowardNow, false), (told.Stop, told.Panel.IsMapReady));
        }

        // Toward Now, in a catch-up or in the first story.
        await fixture.ReportAsync(Open with { Stop = new(true, false, true, null) });
        Assert.Equal((new ChangesStop(true, false, true, null), true), (told.Stop, told.Panel.IsMapReady));
        await fixture.ReportAsync(Open);
        Assert.Equal(AtNow, told.Stop);
        await fixture.ReportAsync(Open with { IsNow = false, Stop = new(false, false, false, null) });
        Assert.Equal(Elsewhere with { IsStart = true }, told.Stop);
    }

    [Fact]
    public async Task The_remembered_file_is_selected_until_the_map_says_what_is()
    {
        var (fixture, told) = await StartAsync(new(Selected: new(1, "src/a.cs")));
        await using var _f = fixture;
        Assert.Equal((1, "src/a.cs"), (told.Panel.Selection!.RepositoryId, told.Panel.Selection.Path));
        await fixture.ReportAsync(new() { Phase = BranchActivityPhase.Loading });
        Assert.Equal("src/a.cs", told.Panel.Selection!.Path);
        await fixture.ReportAsync(Open);
        Assert.Null(told.Panel.Selection);
    }

    /// <summary>The list does not come first and go then. Without a map it is all there is, wherever the person was.</summary>
    [Fact]
    public async Task At_an_earlier_stop_it_is_now_only_when_no_map_will_be()
    {
        var earlier = BranchActivityRemembered.Nothing with { IsNow = false };
        var (fixture, told) = await StartAsync(earlier);
        await using (fixture)
        {
            Assert.Equal((Elsewhere, "The map is loading."), (told.Stop, told.Panel.NoMapText));
            // Its stored commit is gone, and it opens at Now.
            await fixture.ReportAsync(Open with { Notice = "end" });
            Assert.Equal(AtNow, told.Stop);
        }

        (fixture, told) = await StartAsync(earlier);
        await using (fixture)
        {
            await fixture.ReportAsync(new() { Phase = BranchActivityPhase.Failed });
            Assert.Equal(AtNow, told.Stop);
        }

        (fixture, told) = await StartAsync(earlier, prepare: NoMap);
        await using (fixture)
            Assert.Equal(AtNow, told.Stop);
        (fixture, told) = await StartAsync(earlier, isHistoryFailed: true);
        await using (fixture)
        {
            Assert.Equal(AtNow, told.Stop);
            Assert.Empty(fixture.Browser.Calls); // the record stays as it is
        }
    }

    /// <summary>One try after the other: the page does not go to and fro between the files and the stop of the last visit.</summary>
    [Fact]
    public async Task After_a_failure_it_stays_at_now_until_the_map_is_open()
    {
        var (fixture, told) = await StartAsync(BranchActivityRemembered.Nothing with { IsNow = false });
        await using var _f = fixture;

        foreach (var phase in new[] { BranchActivityPhase.Failed, BranchActivityPhase.Loading, BranchActivityPhase.Failed, BranchActivityPhase.Waiting })
        {
            await fixture.ReportAsync(new() { Phase = phase });
            Assert.True(told.Stop.IsNow, phase.ToString());
        }

        await fixture.ReportAsync(Open with { IsNow = false, Stop = new(false, false, false, null) });
        Assert.False(told.Stop.IsNow);
    }

    [Theory]
    [InlineData(false, "The map is loading.")]
    [InlineData(true, "There is no map, so this cannot be shown.")]
    public async Task What_needs_the_map_says_why_it_is_empty(bool hasFailed, string text)
    {
        var (fixture, told) = await StartAsync(BranchActivityRemembered.Nothing, prepare: hasFailed ? NoMap : null);
        await using var _f = fixture;
        Assert.Equal(text, told.Panel.NoMapText);
        Assert.Null(told.Panel.Script);
    }

    // ---- a history that cannot be opened

    [Fact]
    public async Task A_history_that_cannot_be_opened_is_said_in_the_place_of_the_map_and_starts_none()
    {
        var (fixture, told) = await StartAsync(BranchActivityRemembered.Nothing, isHistoryFailed: true);
        await using var _f = fixture;
        Assert.Matches("data-activity=\"stage\"[\\s\\S]*Branch Activity could not be opened\\.[\\s\\S]*Try again", await fixture.Page.HtmlAsync());
        Assert.Equal(0, fixture.Browser.Count("grayMoonActivity.host.mount"));
        await fixture.ClickAsync("Try again");
        Assert.Equal(["retry"], told.Raised);

        await fixture.SetAsync(new() { ["IsHistoryFailed"] = false });

        await fixture.UntilAsync(() => fixture.Browser.Count("grayMoonActivity.host.mount") == 1);
        Assert.DoesNotContain("could not be opened", await fixture.Page.HtmlAsync());
    }

    [Fact]
    public async Task A_history_that_fails_later_ends_the_map()
    {
        var (fixture, told) = await StartAsync(BranchActivityRemembered.Nothing);
        await using var _f = fixture;
        await fixture.ReportAsync(Open);
        await fixture.SetAsync(new() { ["IsHistoryFailed"] = true });
        Assert.Equal(1, fixture.Browser.Count("dispose"));
        Assert.Contains("could not be opened", await fixture.Page.HtmlAsync());
        Assert.Equal((AtNow, false), (told.Stop, told.Panel.IsMapReady));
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
        WorkspaceId = 1, ContextId = 1, Monitoring = BranchActivityMonitoring.Active, HasCommits = true, Repositories = repositories,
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
        Assert.Equal("2 uncommitted files are not shown yet", Say(two with { HasCommits = !two.HasCommits }, BranchActivityWorkingFiles.None, between).Text);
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
    public async Task Without_a_history_and_files_it_says_why_it_knows_nothing_and_can_try_again()
    {
        await using var fixture = await MapFixture.CreateAsync();
        var raised = new List<string>();
        await fixture.Page.RenderAsync<BranchActivityNowState>(new()
        {
            ["Now"] = BranchActivityNowText.Of(null, BranchActivityWorkingFiles.None, isHistoryFailed: true), ["OnRetryHistory"] = EventCallback.Factory.Create(raised, () => raised.Add("retry")),
        });
        var html = await fixture.Page.HtmlAsync();
        Assert.Contains(NotKnown, html);
        Assert.Contains("Branch Activity could not be opened.", html);
        await fixture.ClickAsync("Try again");
        Assert.Equal(["retry"], raised);
    }
}
