using System.Globalization;
using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>What is not known can be read: in the header it stands apart, and in the panel it has a title and a reason.</summary>
public sealed class ChangesPageStateLookTests
{
    private static readonly string Css = FileTreeLookTests.Css("git-changes.css");
    private static readonly string Panel = FileTreeLookTests.Css("branch-activity.css");
    private static readonly string App = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "app.css"));

    /// <summary>The chip was beside the number of repositories in one piece of text: "3 of 4 repositories1 not known".</summary>
    [Fact]
    public async Task Each_chip_of_the_header_has_the_gap_of_the_header()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await page.WhenAsync(h => h.Contains(GitChangesLinesNoteText) && h.Contains("1 of 1 repository"));
        AssertChipsAreApart(await page.Renderer.HtmlAsync(), GitChangesLinesNoteText);

        await page.FailAsync("The HEAD is damaged.");

        AssertChipsAreApart(await page.WhenAsync(h => h.Contains("1 not known")), "1 not known");
        Assert.Contains("gap: 1.1rem;", FileTreeLookTests.Rule(Css, ".git-changes-header__summary"), StringComparison.Ordinal);
        // The name has a margin to the number of repositories. Without that number it would be added to the gap.
        Assert.Contains("margin-inline-end: 0;", FileTreeLookTests.Rule(Css, ".git-changes-header__lead .workspace-subtitle-name:last-child"), StringComparison.Ordinal);
        Assert.DoesNotContain("margin", FileTreeLookTests.Rule(Css, ".git-changes-header__not-known"), StringComparison.Ordinal);
    }

    private const string GitChangesLinesNoteText = Services.GitChanges.GitChangesLinesNote.NotRead;

    /// <summary>Only the children of the summary have its gap. The lead is one child, with the name and the number of repositories.</summary>
    private static void AssertChipsAreApart(string html, string chip)
    {
        var summary = html[html.IndexOf("git-changes-header__summary\"", StringComparison.Ordinal)..];
        var before = summary[..summary.IndexOf(chip, StringComparison.Ordinal)];
        var depth = Regex.Count(before, "<span") - Regex.Count(before, "</span>");
        Assert.Equal(1, depth); // in no span but its own
    }

    [Fact]
    public async Task What_is_not_known_has_a_title_and_the_reason_below_it()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        await page.OpenListAsync();
        await page.WhenAsync(h => h.Contains(">Nothing to commit<"));

        await page.FailAsync("The HEAD is damaged.");

        var html = await page.WhenAsync(h => h.Contains(">It is not known what is uncommitted<"));
        Assert.Matches("<h3 class=\"branch-activity-panel__title\">It is not known[^<]*</h3>\\s*<p class=\"branch-activity-panel__quiet\"[^>]*>Could not be read", html);
    }

    [Fact]
    public async Task A_history_that_cannot_be_opened_is_readable_too()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        await page.OpenListAsync();

        Assert.Matches("branch-activity-panel__title\">It is not known[\\s\\S]*branch-activity-panel__quiet\"[^>]*>Branch Activity could not be opened\\.", await page.WhenAsync(h => h.Contains("Branch Activity could not be opened.")));
    }

    /// <summary>The title says the doubt, and the quiet line below it the reason. The panel has the background of the page.</summary>
    [Fact]
    public void The_words_of_a_doubt_have_a_contrast_of_4_5_on_the_page()
    {
        foreach (var part in new[] { "title", "quiet" })
        {
            var ink = ColorOf(Regex.Match(FileTreeLookTests.Rule(Panel, $".branch-activity-panel__{part}"), "(?<![-\\w])color: ([^;]+);").Groups[1].Value);
            Assert.InRange(Contrast(ink, ColorOf("var(--bg-primary)")), 4.5, 21);
        }
    }

    private static double[] ColorOf(string value)
    {
        var name = Regex.Match(value, "^var\\((--[\\w-]+)\\)$").Groups[1].Value;
        var hex = Regex.Match(App, $"{name}: #([0-9a-f]{{6}});").Groups[1].Value;
        return [.. Enumerable.Range(0, 3).Select(i => (double)Convert.ToInt32(hex.Substring(i * 2, 2), 16))];
    }

    private static double Contrast(double[] a, double[] b)
    {
        var (x, y) = (Light(a), Light(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);

        static double Light(double[] color)
        {
            var parts = color.Select(c => c / 255).Select(c => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4)).ToArray();
            return 0.2126 * parts[0] + 0.7152 * parts[1] + 0.0722 * parts[2];
        }
    }
}
