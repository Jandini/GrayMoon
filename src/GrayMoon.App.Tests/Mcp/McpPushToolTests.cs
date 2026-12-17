using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// gm_push_plan and gm_push_execute: the plan comes from stored state and changes nothing; an execute pushes exactly the
/// plan's repositories and refuses, pushing nothing, when a branch or head commit moved after the plan.
/// </summary>
public sealed class McpPushToolTests
{
    private sealed class RecordingPush : IWorkspacePushOperations
    {
        public List<(IReadOnlySet<int> Ids, bool Synchronized)> Pushes { get; } = [];

        /// <summary>When set, a push signals <see cref="Entered"/> and then waits for it, holding the operation's lock.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkspacePushPlan> GetPlanAsync(int workspaceId, WorkspaceFeatureContextId contextId, int? maxLevel = null, CancellationToken cancellationToken = default, IProgress<OperationProgress>? progress = null) =>
            Task.FromResult(new WorkspacePushPlan(new HashSet<int>(), new HashSet<string>(), false));

        public Task<IReadOnlySet<int>> GetRepositoryIdsNeedingPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlySet<int> repositoryIds, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult> PushAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlySet<int> repositoryIds, bool synchronizedPush, IReadOnlySet<string> requiredPackageIds,
            IProgress<OperationProgress>? progress = null, IReadOnlySet<int>? syncedRepoIds = null, CancellationToken cancellationToken = default, string? runId = null, bool restorePackages = true)
        {
            Pushes.Add((repositoryIds, synchronizedPush));
            Entered.TrySetResult();
            return Gate is { } gate ? gate.Task.ContinueWith(_ => OperationResult.Ok(), TaskScheduler.Default) : Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> PushPendingAsync(int workspaceId, WorkspaceFeatureContextId contextId, bool synchronizedPush, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default, bool restorePackages = true) =>
            throw new NotSupportedException();

        public Task<OperationResult> PushSingleAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string? branchName, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static async Task<(McpTestServer Server, RecordingPush Push, int WorkspaceId, int ContextId, int[] RepositoryIds)> StartAsync()
    {
        var push = new RecordingPush();
        var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspacePushOperations>(push));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 3);
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        // repo0 ahead by one, repo1 a new branch, repo2 nothing to push.
        db.WorkspaceRepositoryContextStates.AddRange(
            new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[0].WorkspaceRepositoryId, BranchName = "main", HeadCommit = "aaaaaaaaaaaaaaaa", OutgoingCommits = 1, BranchHasUpstream = true, DependencyLevel = 1 },
            new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[1].WorkspaceRepositoryId, BranchName = "topic", HeadCommit = "bbbbbbbbbbbbbbbb", OutgoingCommits = 0, BranchHasUpstream = false, DependencyLevel = 2 },
            new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[2].WorkspaceRepositoryId, BranchName = "main", HeadCommit = "cccccccccccccccc", OutgoingCommits = 0, BranchHasUpstream = true, DependencyLevel = 1 });
        await db.SaveChangesAsync();
        return (server, push, workspaceId, contextId, links.Select(l => l.RepositoryId).ToArray());
    }

    [Fact]
    public async Task Push_tools_need_the_push_capability()
    {
        var (server, _, _, _, _) = await StartAsync();
        await using var _ = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit));

        var tools = await client.ListToolsAsync();
        Assert.DoesNotContain(tools, t => t.Name is "gm_push_plan" or "gm_push_execute");
    }

    [Fact]
    public async Task A_plan_lists_what_would_be_pushed_and_an_execute_pushes_exactly_that()
    {
        var (server, push, workspaceId, _, ids) = await StartAsync();
        await using var _ = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush));

        var plan = McpResultReader.Read(await Call(client, "gm_push_plan", new { workspaceId })).Payload;
        Assert.Equal([ids[0], ids[1]], plan.GetProperty("repositories").EnumerateArray().Select(r => r.GetProperty("repositoryId").GetInt32()));
        Assert.Empty(push.Pushes);

        var receipt = McpResultReader.Read(await Call(client, "gm_push_execute",
            new { workspaceId, planId = plan.GetProperty("planId").GetString(), waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var (pushed, synchronized) = Assert.Single(push.Pushes);
        Assert.Equal(new HashSet<int> { ids[0], ids[1] }, pushed);
        Assert.False(synchronized);
    }

    /// <summary>
    /// Triage 2026-12-17, #3: an agent's push took the whole-Workspace lock, so a person's Fetch was refused in every
    /// context while it ran (for minutes while it waits for packages). It now locks only its own context.
    /// </summary>
    [Fact]
    public async Task A_push_locks_only_its_context_so_a_person_s_Fetch_in_another_context_runs()
    {
        var (server, push, workspaceId, contextId, _) = await StartAsync();
        await using var _ = server;
        var feature = await AddFeatureAsync(server, workspaceId);
        push.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush));
        var planId = McpResultReader.Read(await Call(client, "gm_push_plan", new { workspaceId, contextId })).Payload.GetProperty("planId").GetString();

        await Call(client, "gm_push_execute", new { workspaceId, contextId, planId, waitMs = 0 });
        await push.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(contextId, AgentContextLockProbe.Running(server, workspaceId).Scope.ContextId?.Value);
        Assert.True(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, feature, isFeatureContext: true));
        Assert.False(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, contextId, isFeatureContext: false));
        Assert.False(AgentContextLockProbe.StructuralStarts(server, workspaceId));

        push.Gate.SetResult();
        await AgentContextLockProbe.WaitIdleAsync(server, workspaceId);
    }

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
    public async Task A_push_of_named_repositories_leaves_another_repository_that_is_ahead_out_and_says_so()
    {
        var (server, push, workspaceId, _, ids) = await StartAsync();
        await using var _ = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush));
        var selection = new[] { ids[0], ids[2] };

        var plan = McpResultReader.Read(await Call(client, "gm_push_plan", new { workspaceId, repositoryIds = selection })).Payload;

        // repo1 also has something to push, but nobody asked for it; repo2 was asked for and has nothing.
        Assert.Equal([ids[0]], plan.GetProperty("repositories").EnumerateArray().Select(r => r.GetProperty("repositoryId").GetInt32()));
        Assert.Equal([ids[1]], plan.GetProperty("notSelected").EnumerateArray().Select(r => r.GetProperty("repositoryId").GetInt32()));
        Assert.Equal([ids[2]], plan.GetProperty("nothingToPush").EnumerateArray().Select(r => r.GetInt32()));
        var planId = plan.GetProperty("planId").GetString();

        // The plan of a selection is not the plan of the context: without the selection the execute stops.
        var mismatch = McpResultReader.Read(await Call(client, "gm_push_execute", new { workspaceId, planId, waitMs = 15000 })).Payload;
        Assert.Equal("Blocked", mismatch.GetProperty("outcome").GetString());
        Assert.StartsWith("ChangedSinceReview", mismatch.GetProperty("summary").GetString());
        Assert.Empty(push.Pushes);

        var receipt = McpResultReader.Read(await Call(client, "gm_push_execute", new { workspaceId, planId, repositoryIds = selection, waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal(new HashSet<int> { ids[0] }, Assert.Single(push.Pushes).Ids);

        var empty = await Call(client, "gm_push_plan", new { workspaceId, repositoryIds = Array.Empty<int>() });
        Assert.True(empty.IsError);
        Assert.Equal("EmptySelection", McpResultReader.Read(empty).Payload.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task An_execute_after_a_head_moved_pushes_nothing()
    {
        var (server, push, workspaceId, contextId, _) = await StartAsync();
        await using var _ = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush));
        var planId = McpResultReader.Read(await Call(client, "gm_push_plan", new { workspaceId })).Payload.GetProperty("planId").GetString();

        await using (var db = await server.CreateDbAsync())
        {
            var state = await db.WorkspaceRepositoryContextStates.FirstAsync(s => s.WorkspaceFeatureContextId == contextId && s.OutgoingCommits == 1);
            state.HeadCommit = "dddddddddddddddd";
            state.OutgoingCommits = 2;
            await db.SaveChangesAsync();
        }

        var receipt = McpResultReader.Read(await Call(client, "gm_push_execute", new { workspaceId, planId, waitMs = 15000 })).Payload;

        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.StartsWith("ChangedSinceReview", receipt.GetProperty("summary").GetString());
        Assert.Equal("ask_user", receipt.GetProperty("nextAction").GetString());
        Assert.Empty(push.Pushes);
    }
}
