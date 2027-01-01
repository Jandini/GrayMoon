using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application.Features;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// Regression (2026-12-15): Claude Code opened in the GrayMoon Workspace folder saw only Edx1 in the workspace list
/// (GrayMoon was not on for agents, and there was no .graymoon/context.json) and took Edx1 for the target. An agent
/// now asks with its working directory, and the folder of a Workspace that is off is answered as such.
/// </summary>
public sealed class McpWorkspacePathTests
{
    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static async Task<int> AddFeatureAsync(McpTestServer server, int workspaceId)
    {
        await using var db = await server.CreateDbAsync();
        var now = DateTime.UtcNow;
        var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "feature-one", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        return context.WorkspaceFeatureContextId;
    }

    [Fact]
    public async Task A_working_directory_names_its_own_Workspace_and_context_and_never_another_one_that_is_on()
    {
        await using var server = await McpTestServer.StartAsync();
        var (edx, edxContext) = await server.AddWorkspaceAsync("Edx1");
        var (_, grayMoonContext) = await server.AddWorkspaceAsync("GrayMoon", mcpEnabled: false);
        var feature = await AddFeatureAsync(server, edx);
        server.Folders.Roots[edxContext] = @"C:\Workspace\Edx1";
        server.Folders.Roots[grayMoonContext] = @"C:\Workspace\GrayMoon";
        // A Feature folder under the user profile, deeper than any Workspace root.
        server.Folders.Roots[feature] = @"C:\Users\me\.graymoon\Edx1\features\feature-one";
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var main = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"c:/workspace/edx1/src/Core/" })).Payload;
        var inFeature = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"C:\Users\me\.graymoon\Edx1\features\feature-one\Core" })).Payload;
        var off = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"C:\Workspace\GrayMoon\GrayMoon.Desktop" })).Payload;
        var outside = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"C:\Workspace\GrayMoonOther" })).Payload;
        var both = McpResultReader.Read(await Call(client, "gm_workspace_status", new { workspaceId = edx, path = @"C:\Workspace\Edx1" })).Payload;

        Assert.Equal(edx, main.GetProperty("workspaceId").GetInt32());
        Assert.Equal(edxContext, main.GetProperty("contextId").GetInt32());
        Assert.Equal("workspace", main.GetProperty("context").GetString());
        Assert.Equal(feature, inFeature.GetProperty("contextId").GetInt32());
        Assert.Equal("feature feature-one", inFeature.GetProperty("context").GetString());
        Assert.Equal("WorkspaceNotOpenToAgents", off.GetProperty("reason").GetString());
        Assert.DoesNotContain("GrayMoon\"", off.GetRawText());
        Assert.DoesNotContain("Edx1", off.GetRawText());
        Assert.Equal("NotInWorkspace", outside.GetProperty("reason").GetString());
        Assert.Equal("InvalidArgument", both.GetProperty("reason").GetString());
    }

    /// <summary>
    /// Regression (2026-12-15): the GrayMoon Workspace's committed graymoon.json said "mcp": true, but this computer's
    /// stored copy said off because nobody had opened its AI agents tab here, so agents never saw it. The folder's
    /// Workspace is now answered from its file when the copy says off.
    /// </summary>
    [Fact]
    public async Task A_Workspace_whose_file_turns_agents_on_is_found_though_the_stored_copy_said_off()
    {
        await using var server = await McpTestServer.StartAsync();
        var (grayMoon, grayMoonContext) = await server.AddWorkspaceAsync("GrayMoon", mcpEnabled: false);
        var (unread, unreadContext) = await server.AddWorkspaceAsync("Unread", mcpEnabled: false);
        var (_, offContext) = await server.AddWorkspaceAsync("Off", mcpEnabled: false);
        server.Folders.Roots[grayMoonContext] = @"C:\Workspace\GrayMoon";
        server.Folders.Roots[unreadContext] = @"C:\Workspace\Unread";
        server.Folders.Roots[offContext] = @"C:\Workspace\Off";
        server.Switches.Values[grayMoon] = true;
        server.Switches.Values[unread] = null;
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var found = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"C:\Workspace\GrayMoon\GrayMoon" })).Payload;
        var notRead = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"C:\Workspace\Unread" })).Payload;
        var off = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"C:\Workspace\Off" })).Payload;
        var listed = McpResultReader.Read(await Call(client, "gm_workspace_status", new { })).Payload.GetRawText();

        Assert.Equal(grayMoon, found.GetProperty("workspaceId").GetInt32());
        Assert.Equal(grayMoonContext, found.GetProperty("contextId").GetInt32());
        Assert.Equal("WorkspaceSwitchNotRead", notRead.GetProperty("reason").GetString());
        Assert.Equal("WorkspaceNotOpenToAgents", off.GetProperty("reason").GetString());
        // The read refreshed the stored copy: the Workspace is listed from now on, the others are not.
        Assert.Contains("GrayMoon", listed);
        Assert.DoesNotContain("Unread", listed);
    }

    [Fact]
    public async Task A_folder_that_could_not_be_resolved_makes_an_unmatched_directory_unknown_rather_than_outside()
    {
        await using var server = await McpTestServer.StartAsync();
        var (_, context) = await server.AddWorkspaceAsync("Edx1");
        await server.AddWorkspaceAsync("Other");
        server.Folders.Roots[context] = @"C:\Workspace\Edx1";
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var unknown = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"C:\Workspace\Other" })).Payload;
        var found = McpResultReader.Read(await Call(client, "gm_workspace_status", new { path = @"C:\Workspace\Edx1" })).Payload;

        Assert.Equal("PathNotResolved", unknown.GetProperty("reason").GetString());
        Assert.Equal(context, found.GetProperty("contextId").GetInt32());
    }

    [Theory]
    [InlineData(@"C:\Workspace\GrayMoon", @"C:\Workspace\GrayMoon", true)]
    [InlineData(@"C:\Workspace\GrayMoon\", @"c:/workspace/graymoon/GrayMoon", true)]
    [InlineData(@"C:\Workspace\GrayMoon", @"C:\Workspace\GrayMoon.Release", false)]
    [InlineData(@"C:\Workspace\GrayMoon", @"C:\Workspace", false)]
    [InlineData("/home/me/ws", "/home/me/ws/repo", true)]
    [InlineData("/home/me/ws", "/home/me/WS/repo", false)]
    public void A_folder_contains_itself_and_what_is_below_it_only(string root, string path, bool expected) =>
        Assert.Equal(expected, McpPathContexts.Contains(root, path));
}
