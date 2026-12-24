using System.Text.RegularExpressions;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// The folder lists of the context selector (the Open in flyout and a pinned tool button) used to stop at
/// eight rows with a system-width scrollbar. A taller window can show more folders, up to one third of the
/// app height, and a longer list uses the shared thin scrollbar.
/// </summary>
public sealed class FeatureSelectorFolderMenuTests
{
    private static string Component(string extension) =>
        File.ReadAllText(Path.Combine(
            ConventionSource.AppDirectory, "Components", "Features", "WorkspaceFeatureSelector" + extension));

    private static string WithoutComments(string css) =>
        Regex.Replace(css, @"/\*.*?\*/", " ", RegexOptions.Singleline);

    private static string RuleBody(string css, string selector)
    {
        var match = Regex.Match(css, $@"(?:^|[}}\s]){Regex.Escape(selector)}\s*\{{(?<body>[^}}]*)\}}", RegexOptions.Multiline);
        Assert.True(match.Success, $"WorkspaceFeatureSelector.razor.css has no rule '{selector}'.");
        return match.Groups["body"].Value;
    }

    [Fact]
    public void Both_folder_lists_use_the_shared_thin_scrollbar()
    {
        // The Open in flyout list is built in a RenderFragment after @code.
        var razor = Component(".razor");

        var menus = Regex.Matches(razor, @"<ul\b[\s\S]*?>");
        var folderMenus = menus.Cast<Match>()
            .Where(menu => menu.Value.Contains("workspace-feature-selector__dir-menu", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, folderMenus.Count);
        foreach (var menu in folderMenus)
        {
            Assert.Contains("gm-thin-scrollbar", menu.Value, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_folder_list_grows_with_the_app_and_stops_at_one_third_of_its_height()
    {
        var css = WithoutComments(Component(".razor.css"));
        var menu = RuleBody(css, ".workspace-feature-selector__dir-menu");

        Assert.DoesNotMatch(@"max-height\s*:\s*calc\(\s*8\s*\*\s*2rem\s*\)", menu);
        Assert.Matches(@"max-height\s*:\s*calc\(\s*100vh\s*/\s*3\s*\)", menu);
        Assert.Matches(@"overflow-y\s*:\s*auto", menu);
    }

    [Fact]
    public void The_folder_list_does_not_keep_the_system_width_scrollbar_rules()
    {
        var css = WithoutComments(Component(".razor.css"));

        Assert.DoesNotMatch(
            @"\.workspace-feature-selector__dir-menu[^{]*\{[^}]*scrollbar-(?:width|color)\s*:",
            css);
        Assert.DoesNotMatch(
            @"\.workspace-feature-selector__dir-menu::-webkit-scrollbar",
            css);
    }
}
