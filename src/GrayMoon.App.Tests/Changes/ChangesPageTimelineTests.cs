using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using Microsoft.AspNetCore.Components;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The page has the timeline and the map has its script: they belong together although neither is in the other.</summary>
public sealed class ChangesPageTimelineTests
{
    private const string Mount = "grayMoonActivity.host.mount";

    private static async Task<ChangesPageFixture> OpenAsync()
    {
        var page = await CreateAsync();
        await page.ScanAsync();
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Browser.Count(Mount) == 1, "the map");
        return page;
    }

    private static BranchActivityReport Report => new()
    {
        Phase = BranchActivityPhase.Open, RepositoryCount = 1, StepCount = 3,
        Playback = new() { State = BranchActivityPlaybackState.Paused, StepCount = 3, AtStart = false, AtEnd = false },
    };

    private static ElementReference ElementOf(ChangesPageFixture page, int mount, string name)
    {
        var options = page.Browser.Calls.Where(c => c.Name == Mount).ElementAt(mount).Args[1]!;
        return (ElementReference)options.GetType().GetProperty(name)!.GetValue(options)!;
    }

    [Fact]
    public async Task The_timeline_is_outside_of_the_map_and_below_it()
    {
        await using var page = await OpenAsync();
        await page.OnPageAsync(() => page.Map.OnReport(0, Report));
        var html = await page.Renderer.HtmlAsync();

        Assert.Single(Regex.Matches(html, "class=\"branch-activity-timeline\""));
        var start = html.IndexOf("<section class=\"branch-activity", StringComparison.Ordinal);
        var depth = 0;
        var end = Regex.Matches(html[start..], "<(/?)section\\b").First(tag => (depth += tag.Groups[1].Length == 0 ? 1 : -1) == 0).Index + start; // the map has sections in it
        Assert.Matches("^</section>\\s*(</div>\\s*){2}<div class=\"changes-playback\"[^>]*>\\s*<div class=\"branch-activity-timeline\"", html[end..]);

        // The script gets both elements: it looks for neither in its root.
        var ids = new[] { "timelineElement", "panelElement" }.Select(name => ElementOf(page, 0, name).Id).ToList();
        Assert.Equal(2, ids.Distinct().Count(id => !string.IsNullOrEmpty(id)));
    }

    [Fact]
    public async Task A_report_reaches_the_timeline_and_a_press_in_it_reaches_the_map()
    {
        await using var page = await OpenAsync();
        Assert.Matches("aria-label=\"Play\"[^>]*aria-disabled=\"true\"", await page.Renderer.HtmlAsync());

        await page.OnPageAsync(() => page.Map.OnReport(0, Report));
        Assert.Matches("aria-label=\"Play\"[^>]*aria-disabled=\"false\"", await page.Renderer.HtmlAsync());
        await page.Renderer.ClickLabelledAsync("Play");
        Assert.Contains("play()", page.Browser.Commands);

        await page.OnPageAsync(() => page.Map.OnReport(0, Report with { Playback = Report.Playback with { State = BranchActivityPlaybackState.Playing, IsPlaying = true } }));
        Assert.Contains("aria-label=\"Pause\"", await page.Renderer.HtmlAsync(), StringComparison.Ordinal);
    }

    /// <summary>The script of a map that ends still writes its last word. It does not write it in the controls of the next one.</summary>
    [Fact]
    public async Task Another_map_gets_a_timeline_of_its_own()
    {
        await using var page = await OpenAsync();
        await page.OnPageAsync(() => page.Map.OnReport(0, new BranchActivityReport { Phase = BranchActivityPhase.Open }));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature);
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(feature));
        await page.UntilAsync(() => page.Browser.Count(Mount) == 2, "the next map");

        Assert.NotEqual(ElementOf(page, 0, "timelineElement").Id, ElementOf(page, 1, "timelineElement").Id);
    }
}
