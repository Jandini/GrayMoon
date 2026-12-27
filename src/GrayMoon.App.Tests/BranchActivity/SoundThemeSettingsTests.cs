using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Tests.Mcp;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>Settings, Branch Activity: the page with the real scripts and the storage of a browser behind it.</summary>
public sealed class SoundThemeSettingsTests
{
    private const string Key = "graymoon.activity.v1.soundTheme";

    /// <summary>A browser without GrayMoon Desktop. What the page asks the map's scripts for goes to them, and the answer comes back as JSON.</summary>
    private sealed class Browser(HostScripts scripts) : IJSRuntime
    {
        public bool HasScripts { get; set; } = true;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (!identifier.StartsWith("grayMoonActivity.", StringComparison.Ordinal))
                return ValueTask.FromResult<TValue>(default!);
            if (!HasScripts)
                throw new JSException("Could not find 'grayMoonActivity'.");
            var answer = scripts.Text($"JSON.stringify(window.{identifier}({string.Join(", ", (args ?? []).Select(a => JsonSerializer.Serialize(a)))}))");
            return ValueTask.FromResult(JsonSerializer.Deserialize<TValue>(answer, JsonSerializerOptions.Web)!);
        }
    }

    private static async Task WithPageAsync(string before, Func<ComponentTestRenderer, HostScripts, Task> act, bool hasScripts = true)
    {
        var scripts = new HostScripts().Run(before);
        await using var context = await SyncStateTestContext.CreateAsync(configureServices: services => McpCeilingSettingsTests.AddSettingsPage(services, new Browser(scripts) { HasScripts = hasScripts }));
        await using var scope = context.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceOpenInRecentTools>().InDesktopWebView = false;
        await using var page = new ComponentTestRenderer(scope.ServiceProvider);
        await page.RenderAsync<Settings>();
        await act(page, scripts);
    }

    private static Task ChooseAsync(ComponentTestRenderer page, string theme) => page.SelectAsync(select => Equals(select.GetValueOrDefault("id"), "soundTheme"), theme);

    private static string SectionOf(string html) => Regex.Match(html, "<section class=\"settings-section\" aria-labelledby=\"settingsBranchActivity\"[\\s\\S]*?</section>").Value;

    [Theory]
    [InlineData("", "Blade")] // nobody chose
    [InlineData($"stored.set('{Key}', 'Deep');", "Deep")]
    [InlineData($"stored.set('{Key}', 'Base');", "Blade")] // one that is gone
    public Task The_row_has_the_themes_of_the_script_and_the_one_that_is_kept(string before, string chosen) => WithPageAsync(before, async (page, scripts) =>
    {
        var section = SectionOf(await page.HtmlWhenAsync(h => h.Contains(">Blade</option>", StringComparison.Ordinal)));
        Assert.Matches("<label class=\"settings-row__name\" for=\"soundTheme\"[^>]*>Sound theme</label>", section);
        Assert.Equal(["Glass", "Deep", "Sparse", "Blade"], Regex.Matches(section, "<option value=\"(\\w+)\"[^>]*>\\1</option>").Select(m => m.Groups[1].Value));
        Assert.Equal([chosen], ComponentTestRenderer.SelectedOptions(section));
        Assert.Contains("speaker button on the map", section, StringComparison.Ordinal);
        Assert.DoesNotContain("text-danger", section, StringComparison.Ordinal);
        // Looking changes nothing.
        Assert.Equal(before.Length == 0 ? "" : before.Contains("Deep", StringComparison.Ordinal) ? "Deep" : "Base", scripts.Text($"stored.get('{Key}') || ''"));
    });

    [Fact]
    public Task A_choice_is_kept_in_the_browser_and_switches_no_sound_on() => WithPageAsync("", async (page, scripts) =>
    {
        await page.HtmlWhenAsync(h => h.Contains(">Blade</option>", StringComparison.Ordinal));
        await ChooseAsync(page, "Sparse");

        Assert.Equal(["Sparse"], ComponentTestRenderer.SelectedOptions(SectionOf(await page.HtmlAsync())));
        Assert.Equal("Sparse", scripts.Text($"stored.get('{Key}')"));
        Assert.Equal(1, scripts.Number("stored.size"));
    });

    [Fact]
    public Task A_choice_that_the_browser_does_not_keep_goes_back_and_the_row_says_so() => WithPageAsync("var keep = window.localStorage.setItem; window.localStorage.setItem = function () { throw new Error('QuotaExceededError'); };", async (page, scripts) =>
    {
        await page.HtmlWhenAsync(h => h.Contains(">Blade</option>", StringComparison.Ordinal));
        await ChooseAsync(page, "Glass");

        var section = SectionOf(await page.HtmlAsync());
        Assert.Matches("<div class=\"settings-row__result text-danger\" role=\"alert\"[^>]*>This browser did not store the sound theme", section);
        Assert.Equal(["Blade"], ComponentTestRenderer.SelectedOptions(section));

        // The next one that works takes the message away.
        scripts.Run("window.localStorage.setItem = keep;");
        await ChooseAsync(page, "Glass");
        section = SectionOf(await page.HtmlAsync());
        Assert.DoesNotContain("text-danger", section, StringComparison.Ordinal);
        Assert.Equal(["Glass"], ComponentTestRenderer.SelectedOptions(section));
    });

    /// <summary>What cannot be read is not shown as a choice of the person, and what the map uses then is said.</summary>
    [Theory]
    [InlineData("window.localStorage.getItem = function () { throw new Error('SecurityError'); };", true, "This browser does not let GrayMoon read the sound theme, so the map uses Blade.")]
    [InlineData("", false, "Could not read the sound theme. Reload the page to try again.")]
    public Task A_theme_that_cannot_be_read_is_said_in_the_row(string before, bool hasScripts, string text) => WithPageAsync(before, async (page, _) =>
    {
        var section = SectionOf(await page.HtmlWhenAsync(h => h.Contains("read the sound theme", StringComparison.Ordinal)));
        Assert.Matches("text-danger\" role=\"alert\"[^>]*>" + Regex.Escape(text), section);
        Assert.Matches("<select[^>]*id=\"soundTheme\"[^>]*\\sdisabled", section);
        Assert.Empty(ComponentTestRenderer.SelectedOptions(section));
    }, hasScripts);
}
