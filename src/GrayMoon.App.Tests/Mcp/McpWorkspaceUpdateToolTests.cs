using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// gm_workspace_update: needs the commit capability and a .NET Dependency profile, never pushes, and asks the user
/// before committing on a default branch, as the Repositories page warns.
/// </summary>
public sealed class McpWorkspaceUpdateToolTests
{
    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    /// <summary>The page's default-branch review: the given repositories have an update and sit on their default branch.</summary>
    private static IWorkspaceUpdateAndPushOperations Review(params UpdateAndPushDefaultBranchTarget[] onDefault) =>
        McpFake<IWorkspaceUpdateAndPushOperations>.Create(new()
        {
            ["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview(
                onDefault, onDefault.Select(t => t.RepositoryId).ToHashSet())),
        }).Item1;

    private static async Task<(int WorkspaceId, int ContextId)> DotNetWorkspaceAsync(McpTestServer server)
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        await using var db = await server.CreateDbAsync();
        await db.Workspaces.Where(w => w.WorkspaceId == workspaceId)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, WorkspaceType.DotNetDependency));
        return (workspaceId, contextId);
    }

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
        await using var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton(update);
            s.AddSingleton(Review());
        });
        var (workspaceId, contextId) = await DotNetWorkspaceAsync(server);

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

    // MCP parity (2026-12-17): the page warns before Update commits on a default branch; gm_workspace_update committed silently.
    [Fact]
    public async Task An_update_that_would_commit_on_a_default_branch_asks_the_user_first()
    {
        var (update, fake) = McpFake<IWorkspaceUpdateOperations>.Create(new()
        {
            ["UpdateAsync"] = _ => Task.FromResult(DependencyUpdateRunResult.Ok(new HashSet<int> { 1 })),
        });
        await using var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton(update);
            s.AddSingleton(Review(new UpdateAndPushDefaultBranchTarget(1, "alpha-repo0", "main")));
        });
        var (workspaceId, _) = await DotNetWorkspaceAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));

        var refused = await Call(client, "gm_workspace_update", new { workspaceId });
        Assert.True(refused.IsError);
        var payload = McpResultReader.Read(refused).Payload;
        Assert.Equal("DefaultBranchCommits", payload.GetProperty("reason").GetString());
        Assert.Equal("ask_user", payload.GetProperty("nextAction").GetString());
        Assert.Equal("alpha-repo0", payload.GetProperty("details").GetProperty("repositories").EnumerateArray().Single().GetProperty("name").GetString());
        Assert.Empty(fake.Calls);

        // A subset that leaves the repository out is not asked about.
        var other = McpResultReader.Read(await Call(client, "gm_workspace_update", new { workspaceId, repositoryIds = new[] { 2 }, waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", other.GetProperty("outcome").GetString());

        var receipt = McpResultReader.Read(await Call(client, "gm_workspace_update", new { workspaceId, allowDefaultBranch = true, waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal(["UpdateAsync", "UpdateAsync"], fake.Calls);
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
