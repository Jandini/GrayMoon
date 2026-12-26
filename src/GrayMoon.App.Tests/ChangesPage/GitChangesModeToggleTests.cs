using System.Text.RegularExpressions;
using GrayMoon.App.Components.GitChanges;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.ChangesPage;

/// <summary>The switch between the map and the list: what it says about the other one.</summary>
public sealed class GitChangesModeToggleTests
{
    [Theory]
    [InlineData(1, "1", "1 uncommitted file")]
    [InlineData(3, "3", "3 uncommitted files")]
    [InlineData(1250, "1,250", "1,250 uncommitted files")]
    public async Task In_activity_it_has_the_number_of_uncommitted_files(int files, string number, string words)
    {
        var html = await HtmlAsync(isActivity: true, files, unseen: 4);

        Assert.Contains($"<span class=\"git-changes-header__count\" aria-hidden=\"true\">{number}</span>", html);
        Assert.Contains($"title=\"Show the working changes - {words}\"", html);
        // The name of the button is its label, and the number is its description.
        Assert.Matches($"aria-label=\"Branch Activity\"[^>]*aria-describedby=\"git-changes-mode-news\".*<span id=\"git-changes-mode-news\" class=\"visually-hidden\">{words}</span>", html);
        Assert.Contains("role=\"status\">There are uncommitted changes</span>", html);
        Assert.DoesNotContain("git-changes-header__dot", html);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public async Task No_file_and_an_unknown_number_say_nothing(int? files)
    {
        var html = await HtmlAsync(isActivity: true, files, unseen: 4);

        Assert.Contains("title=\"Show the working changes\"", html);
        Assert.Contains("role=\"status\"></span>", html);
        Assert.DoesNotMatch("header__count|header__dot|git-changes-mode-news", html);
    }

    [Fact]
    public async Task In_the_list_it_has_the_dot_for_commits_that_were_not_seen()
    {
        var html = await HtmlAsync(isActivity: false, files: 3, unseen: 4);

        Assert.Contains("git-changes-header__dot", html);
        Assert.Contains("title=\"Show Branch Activity - 4 new commits\"", html);
        Assert.Contains("role=\"status\"></span>", html);
        Assert.DoesNotContain("git-changes-header__count", html);
    }

    private static async Task<string> HtmlAsync(bool isActivity, int? files, int unseen)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(services);
        await renderer.RenderAsync<GitChangesModeToggle>(new() { ["IsActivityShown"] = isActivity, ["UncommittedFiles"] = files, ["UnseenCommits"] = unseen });
        return Regex.Replace(await renderer.HtmlAsync(), "\\s+", " ");
    }
}
