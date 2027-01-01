using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Ui;

/// <summary>
/// Issue 602: the GrayMoon logo of the expanded navbar opens https://graymoon.io. It must open outside the App:
/// a new tab in a browser, and in GrayMoon.Desktop a new-window request, which Desktop sends to the system browser.
/// A link without <c>target="_blank"</c> would replace the App in the browser tab.
/// </summary>
public sealed class NavMenuBrandLinkTests
{
    [Fact]
    public void The_logo_opens_the_product_site_outside_the_app()
    {
        var markup = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Layout", "NavMenu.razor"));
        var tag = Regex.Match(markup, "<a class=\"navbar-brand\"[^>]*>").Value;

        Assert.Contains("href=\"https://graymoon.io\"", tag);
        Assert.Contains("target=\"_blank\"", tag);
        Assert.Contains("rel=\"noopener noreferrer\"", tag);
    }

    /// <summary>The collapsed navbar hides the brand; an invisible link must not take clicks.</summary>
    [Fact]
    public void The_hidden_logo_of_the_collapsed_navbar_takes_no_clicks()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Layout", "MainLayout.razor.css"));
        var rule = Regex.Match(css, @"\.page--navbar-collapsed \.sidebar ::deep \.navbar-brand \{[^}]*\}").Value;

        Assert.Contains("pointer-events: none", rule);
    }
}
