using System.Reflection;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Tests.Conventions;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// Agents opened from a Workspace's menu kept the address /ai-operations, which is not a Workspace address, so
/// the menu switched to the main one. It now opens under the Workspace, and the page answers there too.
/// </summary>
public sealed class AiOperationsNavigationTests
{
    [Fact]
    public void The_page_answers_under_a_Workspace_and_takes_its_id()
    {
        var routes = typeof(AiOperations).GetCustomAttributes<RouteAttribute>().Select(r => r.Template).ToList();

        Assert.Contains("/ai-operations", routes);
        Assert.Contains("/workspaces/{WorkspaceId:int}/ai-operations", routes);
        Assert.NotNull(typeof(AiOperations).GetProperty(nameof(AiOperations.WorkspaceId))?.GetCustomAttribute<ParameterAttribute>());
    }

    [Fact]
    public void The_Workspace_menu_links_to_the_page_under_the_Workspace_and_the_main_menu_to_the_plain_page()
    {
        var markup = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Layout", "NavMenu.razor"));
        var links = Regex.Matches(markup, "<NavLink[^>]*aria-label=\"Agents\"[^>]*>").Select(m => m.Value).ToList();

        Assert.Equal(2, links.Count);
        Assert.Contains("href=\"@WorkspaceHref(\"ai-operations\")\"", links[0]);
        Assert.Contains("href=\"ai-operations\"", links[1]);
    }

    [Fact]
    public void Agents_comes_right_after_Repositories_in_both_menus()
    {
        var markup = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Layout", "NavMenu.razor"));
        var labels = Regex.Matches(markup, "data-nav-label=\"(?<label>[^\"]+)\"").Select(m => m.Groups["label"].Value).ToList();
        var workspaceMenuEnd = labels.IndexOf("Home", 1);

        Assert.True(workspaceMenuEnd > 0);
        foreach (var menu in new[] { labels.Take(workspaceMenuEnd).ToList(), labels.Skip(workspaceMenuEnd).ToList() })
        {
            Assert.Equal(menu.IndexOf("Repositories") + 1, menu.IndexOf("Agents"));
        }
    }
}
