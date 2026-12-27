using System.Text.RegularExpressions;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.App.Tests.Conventions;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests;

/// <summary>A path in a list or a dialog: a person looks for the file, so the folder gives way and the name never does.</summary>
public sealed class FilePathTests
{
    [Theory]
    [InlineData("src/GrayMoon.App/Components/", "BranchActivityInspector.razor")]
    [InlineData("", "README.md")]
    [InlineData("web/", "old/")]
    [InlineData("", "/")] // no path of Git, and still something to read
    public async Task A_path_has_a_folder_that_gives_way_and_a_name_that_stays(string folder, string name)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);

        await page.RenderAsync<FilePath>(new() { ["Path"] = folder + name });

        Assert.Equal("<span class=\"file-path\" " + Parts(folder, name), Unscoped(await page.HtmlAsync()).Trim());
    }

    [Fact]
    public void The_folder_is_cut_off_and_a_long_name_goes_on_in_the_next_line()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Shared", "FilePath.razor.css"));

        Assert.Matches("flex: 0 1 auto;[\\s\\S]*text-overflow: ellipsis", Rule("folder"));
        Assert.Matches("flex: 0 0 auto;[\\s\\S]*max-width: 100%;[\\s\\S]*overflow-wrap: anywhere", Rule("name"));
        Assert.DoesNotMatch("overflow: hidden|text-overflow", Rule("name"));

        string Rule(string part) => Assert.Single(Regex.Matches(css, "\\.file-path__" + part + " \\{(?<body>[^}]*)\\}")).Groups["body"].Value;
    }

    /// <summary>The panel of Branch Activity is narrow, and a single letter in a second line is no help. The title has all of it.</summary>
    [Fact]
    public void In_the_rows_of_the_map_a_long_name_is_cut_off()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "branch-activity.css"));

        var rule = Assert.Single(Regex.Matches(css, "\\.branch-activity-panel__text \\.file-path__name \\{(?<body>[^}]*)\\}")).Groups["body"].Value;

        Assert.Matches("overflow: hidden;\\s*text-overflow: ellipsis;\\s*white-space: nowrap;", rule);
    }

    /// <summary>The rest of the markup after the class, for the tests of the places that show a path.</summary>
    internal static string Parts(string folder, string name) =>
        $"title=\"{folder}{name}\">{(folder.Length > 0 ? $"<bdi class=\"file-path__folder\">{folder}</bdi>" : "")}<bdi class=\"file-path__name\">{name}</bdi></span>";

    /// <summary>The markup without the attributes that tie an element to its scoped stylesheet.</summary>
    internal static string Unscoped(string html) => Regex.Replace(html, " b-[a-z0-9]{10}(=\"\")?(?=[ >])", "");
}
