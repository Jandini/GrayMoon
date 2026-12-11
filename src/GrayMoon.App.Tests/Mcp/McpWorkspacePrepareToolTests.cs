using System.Text.Json;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>gm_workspace_prepare: the shared prepare (with its fetch gate), never a push, an update only with the commit capability.</summary>
public sealed class McpWorkspacePrepareToolTests
{
    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static async Task<(McpTestServer Server, int WorkspaceId, List<object?[]> Calls)> StartAsync(Func<object?[], PrepareWorkspaceResult> answer)
    {
        var calls = new List<object?[]>();
        var (operations, _) = McpFake<IWorkspacePreparationOperations>.Create(new()
        {
            ["PrepareAsync"] = args =>
            {
                calls.Add(args);
                return Task.FromResult(answer(args));
            },
        });
        var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        return (server, workspaceId, calls);
    }

    [Fact]
    public async Task A_prepare_never_pushes_or_restores_and_an_update_needs_the_commit_capability()
    {
        var (server, workspaceId, calls) = await StartAsync(_ => new PrepareWorkspaceResult(true, new Dictionary<int, string>()));
        await using var owned = server;
        await using var local = await server.ConnectAsync(await server.GrantAsync("claude"));

        var refused = McpResultReader.Read(await Call(local, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", updateDependencies = true })).Payload;
        Assert.Equal("CapabilityRequired", refused.GetProperty("reason").GetString());
        Assert.Empty(calls);

        var receipt = McpResultReader.Read(await Call(local, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", repositoryIds = new[] { 1 }, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var args = Assert.Single(calls);
        Assert.Equal(("feature/x", "__default__"), ((string)args[2]!, (string)args[3]!));
        Assert.Equal((false, false, false), ((bool)args[5]!, (bool)args[6]!, (bool)args[7]!));
        Assert.Contains("Nothing was pushed", receipt.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task A_failed_fetch_gate_is_blocked_and_says_why()
    {
        var (server, workspaceId, _) = await StartAsync(args =>
        {
            ((Action<int, string>)args[10]!)(2, "Fetch failed: unable to access the remote");
            ((Action<int, string>)args[11]!)(0, PrepareWorkspaceOrchestrator.FetchFailedMessage);
            return PrepareWorkspaceResult.BranchesFailed(new Dictionary<int, string> { [2] = "Fetch failed: unable to access the remote" });
        });
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude"));

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", waitMs = 15000 })).Payload;

        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.Equal(PrepareWorkspaceOrchestrator.FetchFailedMessage, receipt.GetProperty("summary").GetString());
    }
}
