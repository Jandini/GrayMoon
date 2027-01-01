using System.Reflection;
using GrayMoon.App.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Tests.Ui;

/// <summary>
/// The Files page was renamed Versions. Its new address is <c>/versions</c>, and the old <c>/files</c> address
/// still opens it, so bookmarks and links written before the rename keep working.
/// </summary>
public sealed class WorkspaceVersionsRouteTests
{
    [Fact]
    public void The_Versions_page_answers_its_new_and_its_old_address()
    {
        var templates = typeof(WorkspaceVersions).GetCustomAttributes<RouteAttribute>().Select(r => r.Template).ToList();

        Assert.Equal(2, templates.Count);
        Assert.Contains("/workspaces/{WorkspaceId:int}/versions", templates);
        Assert.Contains("/workspaces/{WorkspaceId:int}/files", templates);
    }
}
