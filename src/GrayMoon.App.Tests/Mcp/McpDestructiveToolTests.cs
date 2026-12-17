using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// Destructive MCP tools (step E): a standalone merge and a Feature removal run only after a person's one-time
/// approval of the exact action, the approval is used once, and a change since the review runs nothing.
/// </summary>
public sealed class McpDestructiveToolTests
{
    private const McpCapabilities MayRemoveOrMerge = McpCapabilities.Read | McpCapabilities.LocalMutation | McpCapabilities.Destructive;
    private const string Head = "0123456789abcdef0123456789abcdef01234567";

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static Task<bool> ApproveAsync(McpTestServer server, string approvalId) =>
        server.Services.GetRequiredService<OperationApprovalStore>().ApproveAsync(approvalId);

    // ---- gm_pull_request_merge ----

    private static async Task<(McpTestServer Server, int WorkspaceId, int RepositoryId, List<object?[]> Merges)> StartMergeAsync(TimeSpan? approvalWait = null)
    {
        var merges = new List<object?[]>();
        var (pullRequests, _) = McpFake<IWorkspacePullRequestOperations>.Create(new()
        {
            ["MergeAsync"] = args =>
            {
                merges.Add(args);
                return Task.FromResult(new MergeResult(true, null));
            },
        });
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddScoped(_ => pullRequests);
            if (approvalWait is { } wait)
                s.AddSingleton(new GrayMoon.App.Services.Mcp.Tools.McpApprovalWait(wait));
        });
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var db = await server.CreateDbAsync();
        var link = db.WorkspaceRepositories.Single(l => l.WorkspaceId == workspaceId);
        db.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest
        {
            WorkspaceRepositoryId = link.WorkspaceRepositoryId, PullRequestNumber = 7, State = "open", LastCheckedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return (server, workspaceId, link.RepositoryId, merges);
    }

    [Fact]
    public async Task A_merge_runs_once_only_after_a_person_approved_that_exact_merge()
    {
        var (server, workspaceId, repositoryId, merges) = await StartMergeAsync();
        await using var owned = server;
        await using var local = await server.ConnectAsync(await server.GrantAsync("codex"));
        Assert.DoesNotContain((await local.ListToolsAsync()), t => t.Name == "gm_pull_request_merge");
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));
        var merge = new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head, method = "squash" };

        var (status, requested) = McpResultReader.Read(await Call(client, "gm_pull_request_merge", merge));
        Assert.Contains("state=awaiting_approval", status);
        var approvalId = requested.GetProperty("approvalId").GetString()!;

        var pending = McpResultReader.Read(await Call(client, "gm_pull_request_merge", new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head, method = "squash", approvalId })).Payload;
        Assert.Equal("ApprovalPending", pending.GetProperty("reason").GetString());
        Assert.Empty(merges);

        Assert.True(await ApproveAsync(server, approvalId));
        var otherHead = McpResultReader.Read(await Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head.Replace('0', 'e'), method = "squash", approvalId, waitMs = 15000 })).Payload;
        Assert.Equal("Blocked", otherHead.GetProperty("outcome").GetString());
        Assert.Empty(merges);

        var receipt = McpResultReader.Read(await Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head, method = "squash", approvalId, waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var args = Assert.Single(merges);
        Assert.Equal((repositoryId, 7, MergeMethod.Squash, Head), ((int)args[1]!, (int)args[2]!, (MergeMethod)args[3]!, (string)args[4]!));

        var again = McpResultReader.Read(await Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head, method = "squash", approvalId })).Payload;
        Assert.Equal("ApprovalUsed", again.GetProperty("reason").GetString());
        Assert.Single(merges);
    }

    // The 2026-12-13 session: the request returned at once, the person approved, and nothing told the agent, so the
    // pull request was never merged. The request now waits for the decision and merges by itself.
    [Fact]
    public async Task A_merge_request_that_is_approved_while_it_waits_merges_in_the_same_call()
    {
        var (server, workspaceId, repositoryId, merges) = await StartMergeAsync(TimeSpan.FromSeconds(30));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));
        var approvals = server.Services.GetRequiredService<OperationApprovalStore>();

        var call = Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head, method = "squash", waitMs = 15000 });
        var approvalId = await PendingApprovalIdAsync(approvals);
        Assert.False(call.IsCompleted);
        Assert.Empty(merges);

        Assert.True(await approvals.ApproveAsync(approvalId));

        var receipt = McpResultReader.Read(await call.WaitAsync(TimeSpan.FromSeconds(30))).Payload;
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Single(merges);
    }

    [Fact]
    public async Task A_merge_request_that_is_denied_while_it_waits_merges_nothing()
    {
        var (server, workspaceId, repositoryId, merges) = await StartMergeAsync(TimeSpan.FromSeconds(30));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));
        var approvals = server.Services.GetRequiredService<OperationApprovalStore>();

        var call = Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head, method = "squash" });
        Assert.True(await approvals.DenyAsync(await PendingApprovalIdAsync(approvals), "user_ui"));

        var denied = McpResultReader.Read(await call.WaitAsync(TimeSpan.FromSeconds(30))).Payload;
        Assert.Equal("ApprovalDenied", denied.GetProperty("reason").GetString());
        Assert.Empty(merges);
    }

    private static async Task<string> PendingApprovalIdAsync(OperationApprovalStore approvals)
    {
        for (var attempt = 0; attempt < 600; attempt++)
        {
            if ((await approvals.ListPendingAsync()).FirstOrDefault() is { } pending)
                return pending.ApprovalId;
            await Task.Delay(50);
        }

        throw new TimeoutException("The merge call did not request an approval.");
    }

    [Fact]
    public async Task A_denied_merge_runs_nothing_and_holds_AI_work_in_that_context()
    {
        var (server, workspaceId, repositoryId, merges) = await StartMergeAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));
        var approvalId = McpResultReader.Read(await Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head, method = "merge" })).Payload.GetProperty("approvalId").GetString()!;

        Assert.True(await server.Services.GetRequiredService<OperationApprovalStore>().DenyAsync(approvalId, "user_ui"));

        var denied = McpResultReader.Read(await Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = Head, method = "merge", approvalId })).Payload;
        Assert.Equal("ApprovalDenied", denied.GetProperty("reason").GetString());
        var refresh = McpResultReader.Read(await Call(client, "gm_workspace_refresh", new { workspaceId })).Payload;
        Assert.Equal("ApprovalDenied", refresh.GetProperty("reason").GetString());
        Assert.Empty(merges);
    }

    [Fact]
    public async Task A_merge_needs_the_full_head_and_a_stored_open_pull_request()
    {
        var (server, workspaceId, repositoryId, merges) = await StartMergeAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));

        var shortHead = McpResultReader.Read(await Call(client, "gm_pull_request_merge", new { workspaceId, repositoryId, pullRequestNumber = 7, expectedHeadSha = "0123abc", method = "merge" })).Payload;
        var unknown = McpResultReader.Read(await Call(client, "gm_pull_request_merge", new { workspaceId, repositoryId, pullRequestNumber = 8, expectedHeadSha = Head, method = "merge" })).Payload;

        Assert.Equal("ExpectedHeadInvalid", shortHead.GetProperty("reason").GetString());
        Assert.Equal("PullRequestNotFound", unknown.GetProperty("reason").GetString());
        Assert.Empty(merges);
    }

    // ---- gm_feature_remove_plan / gm_feature_remove ----

    private sealed class GatedRemovalQueue : IFeatureRemovalQueue
    {
        public List<(WorkspaceFeatureContextId Context, RemoveFeatureOptions Options)> Enqueued { get; } = [];
        public TaskCompletionSource Enqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action<FeatureRemovalCompleted>? Completed;

        public Task<bool> TryEnqueueAsync(WorkspaceFeatureContextId featureContextId, RemoveFeatureOptions options, CancellationToken cancellationToken = default)
        {
            Enqueued.Add((featureContextId, options));
            Enqueue.TrySetResult();
            return Task.FromResult(true);
        }

        public bool IsPending(WorkspaceFeatureContextId featureContextId) => false;

        public void Complete(int workspaceId, WorkspaceFeatureContextId context, OperationResult result) =>
            Completed?.Invoke(new FeatureRemovalCompleted(workspaceId, context, "feature-one", result));
    }

    private static RemoveFeaturePlan Plan(string head, bool dirty = false) => new()
    {
        Success = true,
        Classification = RemoveFeatureClassification.Completed,
        Summary = "Every pull request is merged.",
        Repositories = [new RemoveFeatureRepositoryPlan
        {
            WorkspaceRepositoryId = 1, RepositoryName = "alpha-repo0", BranchName = "feature-one", HeadCommit = head,
            WorktreeExists = true, LiveStatusEstablished = true, HasUncommittedChanges = dirty, PullRequestNumber = 3, PullRequestMerged = true,
        }],
    };

    private static async Task<(McpTestServer Server, int WorkspaceId, int FeatureContextId, GatedRemovalQueue Queue, Func<RemoveFeaturePlan>[] Plan, int WorkspaceContextId)> StartRemovalAsync(TimeSpan? approvalWait = null)
    {
        var queue = new GatedRemovalQueue();
        Func<RemoveFeaturePlan>[] plan = [() => Plan(Head)];
        var (features, _) = McpFake<IWorkspaceFeatureOperations>.Create(new()
        {
            ["AnalyzeRemoveFeatureAsync"] = _ => Task.FromResult(plan[0]()),
        });
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddScoped(_ => features);
            s.AddSingleton<IFeatureRemovalQueue>(queue);
            if (approvalWait is { } wait)
                s.AddSingleton(new GrayMoon.App.Services.Mcp.Tools.McpApprovalWait(wait));
        });
        server.Worker.IsWorkerConnected = true;
        var (workspaceId, workspaceContextId) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var db = await server.CreateDbAsync();
        var now = DateTime.UtcNow;
        var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "feature-one", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        return (server, workspaceId, context.WorkspaceFeatureContextId, queue, plan, workspaceContextId);
    }

    [Fact]
    public async Task An_approved_removal_runs_through_the_removal_queue_without_force_and_settles_when_it_ends()
    {
        var (server, workspaceId, contextId, queue, _, _) = await StartRemovalAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));

        var (status, plan) = McpResultReader.Read(await Call(client, "gm_feature_remove_plan", new { workspaceId, contextId }));
        Assert.Contains("state=awaiting_approval", status);
        var approvalId = plan.GetProperty("approvalId").GetString()!;
        var early = McpResultReader.Read(await Call(client, "gm_feature_remove", new { workspaceId, contextId, approvalId })).Payload;
        Assert.Equal("ApprovalPending", early.GetProperty("reason").GetString());
        Assert.Empty(queue.Enqueued);

        Assert.True(await ApproveAsync(server, approvalId));
        var receipt = McpResultReader.Read(await Call(client, "gm_feature_remove", new { workspaceId, contextId, approvalId, waitMs = 0 })).Payload;
        await queue.Enqueue.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var (enqueuedContext, options) = Assert.Single(queue.Enqueued);
        Assert.Equal(contextId, enqueuedContext.Value);
        Assert.False(options.AllowDiscardUncommitted || options.AllowForceDeleteLocalBranches || options.AllowUnlockWorktrees || options.DeleteRemoteBranches);
        Assert.NotNull(options.AnalyzedPlan);
        var operationId = receipt.GetProperty("operationId").GetString()!;
        var running = McpResultReader.Read(await Call(client, "gm_operation_status", new { operationId, waitMs = 0 })).Payload;
        Assert.NotEqual("settled", running.GetProperty("state").GetString());

        queue.Complete(workspaceId, new WorkspaceFeatureContextId(contextId), new OperationResult(true));

        var settled = McpResultReader.Read(await Call(client, "gm_operation_status", new { operationId, waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", settled.GetProperty("outcome").GetString());
    }

    private static RemoveFeaturePlan PushedPlan() => new()
    {
        Success = true,
        Classification = RemoveFeatureClassification.Completed,
        Summary = "Every pull request is merged.",
        Repositories = [new RemoveFeatureRepositoryPlan
        {
            WorkspaceRepositoryId = 1, RepositoryName = "alpha-repo0", BranchName = "feature-one", HeadCommit = Head,
            WorktreeExists = true, LiveStatusEstablished = true, PullRequestNumber = 3, PullRequestMerged = true,
            FeatureBranchName = "feature-one", FeatureBranchExists = true, FeatureBranchHasUpstream = true, FeatureBranchSha = Head,
        }],
    };

    // MCP parity (2026-12-17): the Remove dialog ticks "Delete remote branches" when a Feature branch was pushed;
    // gm_feature_remove never deleted them.
    [Fact]
    public async Task An_approved_removal_deletes_the_pushed_Feature_branches_on_the_remote_as_the_dialog_does()
    {
        var (server, workspaceId, contextId, queue, plan, _) = await StartRemovalAsync();
        plan[0] = PushedPlan;
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge | McpCapabilities.RemotePush));

        var requested = McpResultReader.Read(await Call(client, "gm_feature_remove_plan", new { workspaceId, contextId })).Payload;
        Assert.True(requested.GetProperty("repositories").EnumerateArray().Single().GetProperty("deletesRemoteBranch").GetBoolean());
        var approvalId = requested.GetProperty("approvalId").GetString()!;
        Assert.True(await ApproveAsync(server, approvalId));
        await Call(client, "gm_feature_remove", new { workspaceId, contextId, approvalId, waitMs = 0 });
        await queue.Enqueue.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var (_, options) = Assert.Single(queue.Enqueued);
        Assert.True(options.DeleteRemoteBranches);
        Assert.False(options.AllowDiscardUncommitted || options.AllowForceDeleteLocalBranches || options.AllowUnlockWorktrees);
        queue.Complete(workspaceId, new WorkspaceFeatureContextId(contextId), new OperationResult(true));
    }

    [Fact]
    public async Task Without_the_push_permission_the_approved_removal_still_deletes_the_pushed_branches_the_person_saw()
    {
        // Decided 2026-12-17: the remote delete does not depend on the agent's push permission. The person's approval
        // covers it, so the summary they approve names it. The old code kept the remote branches and said the step was skipped.
        var (server, workspaceId, contextId, queue, plan, _) = await StartRemovalAsync();
        plan[0] = PushedPlan;
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));

        var requested = McpResultReader.Read(await Call(client, "gm_feature_remove_plan", new { workspaceId, contextId })).Payload;
        Assert.True(requested.GetProperty("repositories").EnumerateArray().Single().GetProperty("deletesRemoteBranch").GetBoolean());
        var approvalId = requested.GetProperty("approvalId").GetString()!;
        var approval = await server.Services.GetRequiredService<OperationApprovalStore>().GetAsync(approvalId);
        Assert.Contains("delete 1 pushed Feature branches on the remote", approval!.Summary);
        Assert.True(await ApproveAsync(server, approvalId));
        var receipt = McpResultReader.Read(await Call(client, "gm_feature_remove", new { workspaceId, contextId, approvalId, waitMs = 0 })).Payload;
        await queue.Enqueue.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(Assert.Single(queue.Enqueued).Options.DeleteRemoteBranches);
        queue.Complete(workspaceId, new WorkspaceFeatureContextId(contextId), new OperationResult(true));
        var settled = McpResultReader.Read(await Call(client, "gm_operation_status",
            new { operationId = receipt.GetProperty("operationId").GetString(), waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", settled.GetProperty("outcome").GetString());
        Assert.DoesNotContain("skipped", settled.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task A_removal_called_before_the_person_decided_waits_for_the_approval_and_then_runs()
    {
        var (server, workspaceId, contextId, queue, _, _) = await StartRemovalAsync(TimeSpan.FromSeconds(30));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));
        var approvalId = McpResultReader.Read(await Call(client, "gm_feature_remove_plan", new { workspaceId, contextId })).Payload.GetProperty("approvalId").GetString()!;

        var call = Call(client, "gm_feature_remove", new { workspaceId, contextId, approvalId, waitMs = 0 });
        await Task.Delay(200);
        Assert.False(call.IsCompleted);
        Assert.Empty(queue.Enqueued);

        Assert.True(await ApproveAsync(server, approvalId));

        var receipt = McpResultReader.Read(await call.WaitAsync(TimeSpan.FromSeconds(30))).Payload;
        Assert.NotNull(receipt.GetProperty("operationId").GetString());
        await queue.Enqueue.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(queue.Enqueued);
        queue.Complete(workspaceId, new WorkspaceFeatureContextId(contextId), new OperationResult(true));
    }

    [Fact]
    public async Task A_change_since_the_review_removes_nothing()
    {
        var (server, workspaceId, contextId, queue, plan, _) = await StartRemovalAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));
        var approvalId = McpResultReader.Read(await Call(client, "gm_feature_remove_plan", new { workspaceId, contextId })).Payload.GetProperty("approvalId").GetString()!;
        Assert.True(await ApproveAsync(server, approvalId));

        plan[0] = () => Plan(Head, dirty: true);
        var receipt = McpResultReader.Read(await Call(client, "gm_feature_remove", new { workspaceId, contextId, approvalId, waitMs = 15000 })).Payload;

        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.Empty(queue.Enqueued);
    }

    [Fact]
    public async Task The_Workspace_context_is_never_removed()
    {
        var (server, workspaceId, _, queue, _, workspaceContextId) = await StartRemovalAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayRemoveOrMerge));

        var refused = McpResultReader.Read(await Call(client, "gm_feature_remove_plan", new { workspaceId, contextId = workspaceContextId })).Payload;

        Assert.Equal("NotAFeature", refused.GetProperty("reason").GetString());
        Assert.Empty(queue.Enqueued);
    }
}
