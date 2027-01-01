using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Orchestration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>gm_workspace_prepare: the shared prepare (with its fetch gate), the dialog's defaults, never a push, an update only with the commit capability.</summary>
public sealed class McpWorkspacePrepareToolTests
{
    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static async Task<(McpTestServer Server, int WorkspaceId, List<object?[]> Calls)> StartAsync(
        Func<object?[], PrepareWorkspaceResult> answer, WorkspaceType type = WorkspaceType.DotNetDependency)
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
        await using (var db = await server.CreateDbAsync())
            await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, type));
        return (server, workspaceId, calls);
    }

    [Fact]
    public async Task One_call_without_options_creates_the_branches_and_updates_the_dependencies_as_the_dialog_does()
    {
        var (server, workspaceId, calls) = await StartAsync(_ =>
            new PrepareWorkspaceResult(true, new Dictionary<int, string>(), Update: DependencyUpdateRunResult.Ok(new HashSet<int> { 2 })));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var args = Assert.Single(calls);
        Assert.Equal((true, false, false), ((bool)args[5]!, (bool)args[6]!, (bool)args[7]!));
        Assert.Equal(new HashSet<int> { 1, 2 }, (IReadOnlySet<int>)args[4]!);
        Assert.Contains("1 repositories updated and committed", receipt.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task A_repository_on_a_tag_is_left_out_and_reported_unless_it_is_named()
    {
        var (server, workspaceId, calls) = await StartAsync(_ => new PrepareWorkspaceResult(true, new Dictionary<int, string>()));
        await using var owned = server;
        await using (var db = await server.CreateDbAsync())
        {
            var contextId = await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceId == workspaceId).Select(c => c.WorkspaceFeatureContextId).SingleAsync();
            var linkId = await db.WorkspaceRepositories.Where(l => l.RepositoryId == 2).Select(l => l.WorkspaceRepositoryId).SingleAsync();
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = linkId, CheckedOutTag = "v1.0.0" });
            await db.SaveChangesAsync();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));
        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", waitMs = 15000 })).Payload;
        await Call(client, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", repositoryIds = new[] { 2 }, waitMs = 15000 });

        Assert.Equal(new HashSet<int> { 1 }, (IReadOnlySet<int>)calls[0][4]!);
        Assert.Contains("On a tag", receipt.GetRawText());
        Assert.Equal(new HashSet<int> { 2 }, (IReadOnlySet<int>)calls[1][4]!);
    }

    [Fact]
    public async Task A_profile_without_dependency_updates_prepares_branches_only()
    {
        var (server, workspaceId, calls) = await StartAsync(_ => new PrepareWorkspaceResult(true, new Dictionary<int, string>()), WorkspaceType.Basic);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude"));

        var refused = McpResultReader.Read(await Call(client, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", updateDependencies = true })).Payload;
        Assert.Equal("NotSupportedByProfile", refused.GetProperty("reason").GetString());
        await Call(client, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", waitMs = 15000 });

        Assert.False((bool)Assert.Single(calls)[5]!);
    }

    [Fact]
    public async Task A_failed_update_is_partial_and_names_the_level_and_the_reason()
    {
        var (server, workspaceId, _) = await StartAsync(args =>
        {
            ((Action<int, string>)args[11]!)(0, "The packages could not be verified.");
            return new PrepareWorkspaceResult(true, new Dictionary<int, string>(), Update: DependencyUpdateRunResult.Failed());
        });
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", waitMs = 15000 })).Payload;

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        Assert.Contains("The packages could not be verified.", receipt.GetRawText());
    }

    [Fact]
    public async Task A_prepare_never_pushes_or_restores_and_an_update_needs_the_commit_capability()
    {
        var (server, workspaceId, calls) = await StartAsync(_ => new PrepareWorkspaceResult(true, new Dictionary<int, string>()));
        await using var owned = server;
        await using var local = await server.ConnectAsync(await server.GrantAsync("claude"));

        var refused = McpResultReader.Read(await Call(local, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x" })).Payload;
        Assert.Equal("CapabilityRequired", refused.GetProperty("reason").GetString());
        Assert.Empty(calls);

        var receipt = McpResultReader.Read(await Call(local, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", repositoryIds = new[] { 1 }, updateDependencies = false, waitMs = 15000 })).Payload;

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
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit));

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_prepare", new { workspaceId, branchName = "feature/x", waitMs = 15000 })).Payload;

        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.Equal(PrepareWorkspaceOrchestrator.FetchFailedMessage, receipt.GetProperty("summary").GetString());
    }
}
