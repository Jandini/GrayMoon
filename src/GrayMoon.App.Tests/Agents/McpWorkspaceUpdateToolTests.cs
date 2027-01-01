using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// The update mode of gm_publish: needs the commit capability and a .NET Dependency profile, never pushes, and asks the user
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
        Assert.DoesNotContain(await basic.ListToolsAsync(), t => t.Name == "gm_publish");

        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));
        var receipt = McpResultReader.Read(await Call(client, "gm_publish", new { mode = "update", workspaceId, repositoryIds = new[] { 1, 2 }, waitMs = 15000 })).Payload;

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        Assert.Equal(["UpdateAsync"], fake.Calls);
        Assert.Equal(contextId, ((WorkspaceFeatureContextId)asked![1]!).Value);
        Assert.Equal(new HashSet<int> { 1, 2 }, (IReadOnlySet<int>)asked[6]!);
        Assert.Contains("nothing was pushed", receipt.GetProperty("summary").GetString());
    }

    /// <summary>R23: each of the three calls that update names the repositories the Feature lacks and a member depends on.</summary>
    [Fact]
    public async Task The_receipt_of_an_update_lists_the_absent_repositories_a_member_depends_on()
    {
        var result = DependencyUpdateRunResult.Ok(new HashSet<int> { 1 }) with
        {
            AbsentDependencies = [new AbsentDependency(7, "absent-lib", ["package reference", "version file"], ["alpha-repo0"])],
        };
        var (update, _) = McpFake<IWorkspaceUpdateOperations>.Create(new() { ["UpdateAsync"] = _ => Task.FromResult(result) });
        await using var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton(update);
            s.AddSingleton(Review());
        });
        var (workspaceId, contextId) = await DotNetWorkspaceAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));

        var receipt = McpResultReader.Read(await Call(client, "gm_publish", new { mode = "update", workspaceId, waitMs = 15000 })).Payload;

        // The update did what it was asked to do.
        Assert.Equal(("Succeeded", "none"), (receipt.GetProperty("outcome").GetString(), receipt.GetProperty("nextAction").GetString()));
        var target = receipt.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("target").GetString() == "absent-lib");
        Assert.Equal("Skipped", target.GetProperty("status").GetString());
        Assert.Equal((7, "RepositoryNotInFeature"), (target.GetProperty("detail").GetProperty("repositoryId").GetInt32(), target.GetProperty("detail").GetProperty("reason").GetString()));
        Assert.Equal(
            "Not in this Feature. alpha-repo0 depends on it (package reference, version file), and Update left that as it is. gm_feature_add_repositories adds it when it has to change too.",
            target.GetProperty("message").GetString());

        var names = new Dictionary<int, string>();
        var pushed = McpUpdateAndPush.ToReport(
            new UpdateAndPushExecutionResult("run", workspaceId, new WorkspaceFeatureContextId(contextId), UpdateAndPushStatus.Completed, "Done.", Update: result),
            names, names, new McpUpdateAndPush.LaneProgress(names));
        var prepared = WorkspacePrepareTool.ToReport(new PrepareWorkspaceResult(true, names, result), names, names, "feature/x", new HashSet<int>(), names, []);
        Assert.All([pushed, prepared], report => Assert.Equal(7, Assert.Single(report.Targets!, t => t.Target == "absent-lib").Detail!.RepositoryId));
    }

    // MCP parity (2026-12-17): the page warns before Update commits on a default branch; the tool committed silently.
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

        var refused = await Call(client, "gm_publish", new { mode = "update", workspaceId });
        Assert.True(refused.IsError);
        var payload = McpResultReader.Read(refused).Payload;
        Assert.Equal("DefaultBranchCommits", payload.GetProperty("reason").GetString());
        Assert.Equal("ask_user", payload.GetProperty("nextAction").GetString());
        Assert.Equal("alpha-repo0", payload.GetProperty("details").GetProperty("repositories").EnumerateArray().Single().GetProperty("name").GetString());
        Assert.Empty(fake.Calls);

        // A subset that leaves the repository out is not asked about.
        var other = McpResultReader.Read(await Call(client, "gm_publish", new { mode = "update", workspaceId, repositoryIds = new[] { 2 }, waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", other.GetProperty("outcome").GetString());

        var receipt = McpResultReader.Read(await Call(client, "gm_publish", new { mode = "update", workspaceId, allowDefaultBranch = true, waitMs = 15000 })).Payload;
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

        Assert.Equal("NotSupportedByProfile", McpResultReader.Read(await Call(client, "gm_publish", new { mode = "update", workspaceId }))
            .Payload.GetProperty("reason").GetString());
        Assert.Empty(fake.Calls);
    }

    /// <summary>
    /// Triage 2026-12-17, #3: Update and Push took the whole-Workspace lock, so while an agent updated and pushed a
    /// Feature (minutes, waiting for packages) a person's Fetch was refused in every context. It now locks only the
    /// Feature; another operation in the Feature and a structural one are still refused.
    /// </summary>
    [Fact]
    public async Task Update_and_push_locks_only_its_Feature_so_a_person_s_Fetch_in_the_Workspace_runs()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (operations, _) = McpFake<IWorkspaceUpdateAndPushOperations>.Create(new()
        {
            ["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview([], new HashSet<int>())),
            ["ExecuteAsync"] = args => RunAsync((UpdateAndPushCommand)args[0]!),
        });
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
        var (workspaceId, workspaceContextId) = await DotNetWorkspaceAsync(server);
        int featureId;
        await using (var db = await server.CreateDbAsync())
        {
            var now = DateTime.UtcNow;
            var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "feature-one", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
            db.WorkspaceFeatures.Add(feature);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            featureId = context.WorkspaceFeatureContextId;
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush));
        await Call(client, "gm_publish", new { workspaceId, contextId = featureId, waitMs = 0 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(featureId, AgentContextLockProbe.Running(server, workspaceId).Scope.ContextId?.Value);
        Assert.True(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, workspaceContextId, isFeatureContext: false));
        Assert.False(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, featureId, isFeatureContext: true));
        Assert.False(AgentContextLockProbe.StructuralStarts(server, workspaceId));

        gate.SetResult();
        await AgentContextLockProbe.WaitIdleAsync(server, workspaceId);

        async Task<UpdateAndPushExecutionResult> RunAsync(UpdateAndPushCommand command)
        {
            entered.SetResult();
            await gate.Task;
            return new UpdateAndPushExecutionResult("run", command.WorkspaceId, command.ContextId, UpdateAndPushStatus.NothingToPush, "Update complete. Nothing to push.");
        }
    }
}
