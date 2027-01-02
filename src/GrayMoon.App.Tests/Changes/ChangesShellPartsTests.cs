using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The corner of the timeline in full page at Now, and the buttons of the view.</summary>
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

        await page.OnPageAsync(() => page.Buttons.IsFullPageChanged.InvokeAsync(true));
        Assert.StartsWith("M 2", Corner(await page.Renderer.HtmlAsync()), StringComparison.Ordinal);

        await ReportAsync(isNow: false);
        Assert.Empty(Corner(await page.Renderer.HtmlAsync()));

        Task ReportAsync(bool isNow) => page.ReportAsync(isNow ? AtNow : At());

        static string Corner(string html) => Text(Regex.Match(html, "<div[^>]*data-activity-timeline-corner[^>]*>.*?(?=<span class=\"visually-hidden\" role=\"status\")", RegexOptions.Singleline).Value);
    }

    // ---- the buttons

    private sealed class Buttons : IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();
        public List<string> Raised { get; } = [];
        public ComponentTestRenderer Renderer { get; }

        public Buttons() => Renderer = new ComponentTestRenderer(_services);

        public Task ShowAsync(bool isPanelShown = true, bool isFullPage = false, bool isFileShown = false, string? lastFile = "src/a.cs", bool isMapReady = true, bool isTheatreOn = true, string problem = "") =>
            Renderer.RenderAsync<ChangesViewButtons>(new()
            {
                ["IsPanelShown"] = isPanelShown, ["IsFullPage"] = isFullPage, ["IsFileShown"] = isFileShown, ["LastFile"] = lastFile,
                ["IsPanelShownChanged"] = Callback("panel"), ["IsFullPageChanged"] = Callback("page"), ["IsFileShownChanged"] = Callback("file"),
                ["IsMapReady"] = isMapReady, ["IsTheatreOn"] = isTheatreOn, ["TheatreProblem"] = problem, ["IsTheatreOnChanged"] = Callback("theatre"), ["IsPreviousDisabled"] = true,
                ["OnNext"] = EventCallback.Factory.Create(this, () => Raised.Add("next")), ["OnPrevious"] = EventCallback.Factory.Create(this, () => Raised.Add("previous")),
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
        await buttons.Renderer.ClickLabelledAsync("Theatre");

        Assert.Equal([$"panel {!isPanelShown}", $"page {!isFullPage}", $"file {!isFileShown}", "theatre False"], buttons.Raised);
    }

    [Theory]
    [InlineData(false, "File")]
    [InlineData(true, "Map")]
    public async Task The_buttons_have_the_same_order_on_both_sides_and_the_switch_is_in_the_corner(bool isFileShown, string last)
    {
        await using var buttons = new Buttons();
        await buttons.ShowAsync(isFileShown: isFileShown);

        var html = await buttons.Renderer.HtmlAsync();
        Assert.Equal(["Side panel", "Full page", "Theatre", last], Regex.Matches(html, "<button[^>]*aria-label=\"([^\"]*)\"").Select(m => m.Groups[1].Value));
    }

    /// <summary>The header with the two buttons is hidden then. They come first, and the others keep their order.</summary>
    [Theory]
    [InlineData(false, "file", "File")]
    [InlineData(true, "change", "Map")]
    public async Task In_full_page_next_and_previous_come_before_the_side_panel(bool isFileShown, string what, string last)
    {
        await using var buttons = new Buttons();
        await buttons.ShowAsync(isFullPage: true, isFileShown: isFileShown);

        Assert.Equal([$"Next {what}", $"Previous {what}", "Side panel", "Full page", "Theatre", last],
            Regex.Matches(await buttons.Renderer.HtmlAsync(), "<button[^>]*aria-label=\"([^\"]*)\"").Select(m => m.Groups[1].Value));
        await buttons.Renderer.ClickLabelledAsync($"Next {what}");
        await buttons.Renderer.ClickLabelledAsync($"Previous {what}"); // there is none
        Assert.Equal(["next"], buttons.Raised);
    }

    /// <summary>In the bar of the viewer they are icons like those of the zoom beside them. Over the map they are buttons. The file has the plain icon of the list, and not the one of Versions in the menu.</summary>
    [Fact]
    public async Task In_the_viewer_the_buttons_are_plain_icons()
    {
        await using var buttons = new Buttons();
        await buttons.ShowAsync(isFullPage: true, isFileShown: true);
        var html = await buttons.Renderer.HtmlAsync();
        Assert.Equal(6, Regex.Count(html, "<button"));
        Assert.Equal(6, Regex.Count(html, "<button[^>]*class=\"git-diff-expand-btn[ \"]"));
        Assert.DoesNotMatch("class=\"[^\"]*\\bbtn(-[a-z]+)?\\b(?<!expand-btn)", html);
        Assert.Contains("changes-view-buttons--in-viewer", html, StringComparison.Ordinal);

        await buttons.ShowAsync(isFullPage: true, isFileShown: false);
        html = await buttons.Renderer.HtmlAsync();
        Assert.Equal(6, Regex.Count(html, "<button[^>]*class=\"btn btn-sm btn-secondary[ \"]"));
        Assert.DoesNotContain("changes-view-buttons--in-viewer", html, StringComparison.Ordinal);
        Assert.Matches("aria-label=\"File\"[^>]*>\\s*<i class=\"bi bi-file-earmark\"", html);
    }

    /// <summary>What a press did is seen in the page. A button that stays lit would be the brightest thing beside the map.</summary>
    [Fact]
    public async Task No_button_is_lit_for_what_is_on()
    {
        await using var buttons = new Buttons();
        await buttons.ShowAsync(isPanelShown: true, isFullPage: true, isFileShown: true, isTheatreOn: true);
        var html = await buttons.Renderer.HtmlAsync();

        Assert.DoesNotMatch("class=\"[^\"]*\\bactive\\b", html);
        Assert.Equal(3, Regex.Count(html, "aria-pressed=\"true\"")); // a screen reader hears it
        var rule = Documents.FileTreeLookTests.Rule(Documents.FileTreeLookTests.Css("git-changes.css"), ".changes-view-buttons > .btn:is(:active, .disabled, :disabled)");
        Assert.Contains("background-color: var(--bg-tertiary);", rule, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true, "", "Theatre", "true", "theatre False")]
    [InlineData(true, false, "", "Theatre", "false", "theatre True")]
    [InlineData(true, true, "No stars while the map draws less detail.", "Theatre. No stars while the map draws less detail.", "true", "theatre False")]
    [InlineData(false, true, "", "Theatre needs the map", "true", null)]
    public async Task Theatre_shows_what_is_on_and_asks_for_the_other_choice(bool isMapReady, bool isOn, string problem, string title, string isPressed, string? raised)
    {
        await using var buttons = new Buttons();
        await buttons.ShowAsync(isMapReady: isMapReady, isTheatreOn: isOn, problem: problem);

        Assert.Matches($"title=\"{Regex.Escape(title)}\" aria-label=\"Theatre\"[^>]*aria-pressed=\"{isPressed}\"", Regex.Replace(await buttons.Renderer.HtmlAsync(), "\\s+", " "));
        await buttons.Renderer.ClickLabelledAsync("Theatre");
        Assert.Equal(raised is null ? [] : [raised], buttons.Raised);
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
