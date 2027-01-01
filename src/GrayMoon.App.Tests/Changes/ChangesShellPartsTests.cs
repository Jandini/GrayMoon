using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The corner of the timeline in full page at Now, and the three buttons that divide the page.</summary>
public sealed class ChangesShellPartsTests
{
    private const string Note = "New commits appear here";
    private static readonly GitChangesSummaryStats Numbers = new([new("M", "modified", 10, "Modified")], 18, 34, HasLineStats: true);

    private static string Text(string html) => Regex.Replace(Regex.Replace(html, "<[^>]*>", " "), "\\s+", " ").Trim();

    private static async Task<string> CornerAsync(Dictionary<string, object?> parameters)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(services);
        await renderer.RenderAsync<ChangesCorner>(parameters);
        return await renderer.HtmlAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_corner_has_the_numbers_with_live_on_and_off(bool isLive)
    {
        var html = await CornerAsync(new() { ["Stats"] = Numbers, ["IsLive"] = isLive });

        Assert.Equal("M 10 +18 -34", Text(html));
    }

    [Theory]
    [InlineData(true, Note)]
    [InlineData(false, "")]
    public async Task Without_files_the_corner_says_what_live_does(bool isLive, string expected) =>
        Assert.Equal(expected, Text(await CornerAsync(new() { ["Stats"] = new GitChangesSummaryStats([], 0, 0, false), ["IsLive"] = isLive })));

    [Fact]
    public async Task The_corner_says_what_is_not_known_and_which_lines_are_missing()
    {
        var now = new BranchActivityNowText(BranchActivityNowKind.NotKnown, Title: "It is not known", Text: "api: damaged", Unknown: 1);
        var stats = new GitChangesSummaryStats([], 0, 0, false) { LinesNote = new GitChangesLinesNote("counting lines", "Why") };

        var html = await CornerAsync(new() { ["Now"] = now, ["Stats"] = stats, ["IsLive"] = true });

        Assert.Equal($"{now.Label} counting lines", Text(html));
        Assert.Contains($"title=\"{now.Tooltip}\"", html, StringComparison.Ordinal);
        Assert.Contains("title=\"Why\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scan_is_in_the_corner_with_its_abort_also_without_files()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(services);
        var aborted = 0;
        await renderer.RenderAsync<ChangesCorner>(new()
        {
            ["IsLive"] = true, ["IsScanRunning"] = true, ["ScanText"] = "Refreshing 1 of 2 repositories...", ["OnAbortScan"] = EventCallback.Factory.Create(this, () => aborted++),
        });

        Assert.Equal("Refreshing 1 of 2 repositories...", Text(await renderer.HtmlAsync()));
        await renderer.ClickLabelledAsync("Abort refresh");
        Assert.Equal(1, aborted);
    }

    /// <summary>Full page at Now: the numbers leave the header, which is hidden, for the corner. Anywhere else the line below the slider is as it was.</summary>
    [Fact]
    public async Task In_full_page_at_now_the_numbers_are_in_the_corner()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: [Changed("src/a.cs"), Changed("src/b.cs")]);
        await page.OpenAsync();
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") == 1, "the map");
        await ReportAsync(isNow: true);
        Assert.Empty(Corner(await page.Renderer.HtmlAsync()));

        await page.OnPageAsync(() => page.Map.OnToggleExpanded.InvokeAsync());
        Assert.StartsWith("M 2", Corner(await page.Renderer.HtmlAsync()), StringComparison.Ordinal);

        await ReportAsync(isNow: false);
        Assert.Empty(Corner(await page.Renderer.HtmlAsync()));

        Task ReportAsync(bool isNow) => page.OnPageAsync(() => page.Map.OnReport(0, new BranchActivityReport
        {
            Phase = BranchActivityPhase.Open, RepositoryCount = 1, StepCount = 3,
            Playback = new() { State = BranchActivityPlaybackState.Paused, IsNow = isNow, StepCount = 3, AtStart = false, AtEnd = isNow, Live = false },
        }));

        static string Corner(string html) => Text(Regex.Match(html, "<div[^>]*data-activity-timeline-corner[^>]*>.*?(?=<span class=\"visually-hidden\" role=\"status\")", RegexOptions.Singleline).Value);
    }

    // ---- the buttons

    private sealed class Buttons : IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();
        public List<string> Raised { get; } = [];
        public ComponentTestRenderer Renderer { get; }

        public Buttons() => Renderer = new ComponentTestRenderer(_services);

        public Task ShowAsync(bool isPanelShown = true, bool isFullPage = false, bool isFileShown = false, string? lastFile = "src/a.cs") =>
            Renderer.RenderAsync<ChangesViewButtons>(new()
            {
                ["IsPanelShown"] = isPanelShown, ["IsFullPage"] = isFullPage, ["IsFileShown"] = isFileShown, ["LastFile"] = lastFile,
                ["IsPanelShownChanged"] = Callback("panel"), ["IsFullPageChanged"] = Callback("page"), ["IsFileShownChanged"] = Callback("file"),
            });

        private EventCallback<bool> Callback(string name) => EventCallback.Factory.Create<bool>(this, value => Raised.Add($"{name} {value}"));

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            await _services.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task Each_button_changes_only_its_own_choice(bool isPanelShown, bool isFullPage, bool isFileShown)
    {
        await using var buttons = new Buttons();
        await buttons.ShowAsync(isPanelShown, isFullPage, isFileShown);

        await buttons.Renderer.ClickLabelledAsync("Side panel");
        await buttons.Renderer.ClickLabelledAsync("Full page");
        await buttons.Renderer.ClickLabelledAsync(isFileShown ? "Map" : "File");

        Assert.Equal([$"panel {!isPanelShown}", $"page {!isFullPage}", $"file {!isFileShown}"], buttons.Raised);
    }

    [Theory]
    [InlineData(false, "File")]
    [InlineData(true, "Map")]
    public async Task The_buttons_have_the_same_order_on_both_sides(bool isFileShown, string third)
    {
        await using var buttons = new Buttons();
        await buttons.ShowAsync(isFileShown: isFileShown);

        var html = await buttons.Renderer.HtmlAsync();
        Assert.Equal(["Side panel", "Full page", third], Regex.Matches(html, "<button[^>]*aria-label=\"([^\"]*)\"").Select(m => m.Groups[1].Value));
    }

    [Fact]
    public async Task Without_a_file_that_was_open_the_map_stays()
    {
        await using var buttons = new Buttons();
        await buttons.ShowAsync(lastFile: null);

        await buttons.Renderer.ClickLabelledAsync("File");

        Assert.Empty(buttons.Raised);
        Assert.Matches("title=\"No file was opened yet\"[^>]*aria-disabled=\"true\"", await buttons.Renderer.HtmlAsync());
    }
}
