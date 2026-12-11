using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>gm_workspace_update: needs the commit capability and a .NET Dependency profile, and never pushes.</summary>
public sealed class McpWorkspaceUpdateToolTests
{
    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    [Fact]
    public async Task An_update_runs_the_level_update_for_the_context_reports_each_repository_and_calls_nothing_else()
    {
        object?[]? asked = null;
        var (update, fake) = McpFake<IWorkspaceUpdateOperations>.Create(new()
        {
            ["UpdateAsync"] = args =>
            {
                asked = args;
                ((Action<int, string>)args[4]!)(2, "The package is not published.");
                return Task.FromResult(DependencyUpdateRunResult.Ok(new HashSet<int> { 1 }));
            },
        });
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton(update));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        await using (var db = await server.CreateDbAsync())
        {
            await db.Workspaces.Where(w => w.WorkspaceId == workspaceId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, WorkspaceType.DotNetDependency));
        }

        await using var basic = await server.ConnectAsync(await server.GrantAsync("claude"));
        Assert.DoesNotContain(await basic.ListToolsAsync(), t => t.Name == "gm_workspace_update");

        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));
        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_update", new { workspaceId, repositoryIds = new[] { 1, 2 }, waitMs = 15000 })).Payload;

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        Assert.Equal(["UpdateAsync"], fake.Calls);
        Assert.Equal(contextId, ((WorkspaceFeatureContextId)asked![1]!).Value);
        Assert.Equal(new HashSet<int> { 1, 2 }, (IReadOnlySet<int>)asked[6]!);
        Assert.Contains("nothing was pushed", receipt.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task A_basic_workspace_is_refused()
    {
        var (update, fake) = McpFake<IWorkspaceUpdateOperations>.Create([]);
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton(update));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));

        Assert.Equal("NotSupportedByProfile", McpResultReader.Read(await Call(client, "gm_workspace_update", new { workspaceId }))
            .Payload.GetProperty("reason").GetString());
        Assert.Empty(fake.Calls);
    }
}
