using System.Text.RegularExpressions;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// The page toolbar (<c>workspace-repos-header-actions</c>: context selector, search and buttons) stays on one line
/// on every page; the search box gives up the space when the page is narrow (app.css). Bootstrap's
/// <c>flex-wrap</c> class is <c>!important</c>, so on that row it moved the buttons to a second line, and on the
/// Versions page the changing header height made the layout flicker between one and two lines.
/// </summary>
public sealed class HeaderToolbarConventionTests
{
    [Fact]
    public void No_page_toolbar_row_wraps()
    {
        var offenders = Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "Components"), "*.razor", SearchOption.AllDirectories)
            .Where(file => Regex.IsMatch(File.ReadAllText(file), "class=\"[^\"]*\\bworkspace-repos-header-actions\\b[^\"]*\\bflex-wrap\\b|class=\"[^\"]*\\bflex-wrap\\b[^\"]*\\bworkspace-repos-header-actions\\b"))
            .Select(ConventionSource.Relative)
            .ToList();

        Assert.Empty(offenders);
    }
}
