using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>gm_merge_plan / gm_merge_execute: one person's authorization starts one run for its own client and Feature.</summary>
public sealed class McpMergeToolTests
{
    private const McpCapabilities Everything = McpCapabilities.Read | McpCapabilities.LocalMutation | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive;

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static readonly MergePlan Plan = new(null,
    [
        new MergeTarget(1, "example-core", 1, 11, new string('a', 40), MergeTargetState.Pending),
        new MergeTarget(2, "example-web", 2, 12, new string('b', 40), MergeTargetState.Pending),
        new MergeTarget(3, "example-docs", 1, null, null, MergeTargetState.NoWork, "no open pull request"),
    ]);

    /// <summary>A Feature made from release/2.0: open example-web's pull request, merge both levels, pull, update, remove.</summary>
    private static readonly WrapPlan Wrap = new(null, Plan,
        [new WrapPullRequest(2, "example-web", 2, "feature-one", "release/2.0")],
        [new WrapBaseCheckout(1, "example-core", "release/2.0", false), new WrapBaseCheckout(2, "example-web", "release/2.0", false)],
        UpdatesWorkspace: true,
        RemovesFeature: true);

    private static async Task<(McpTestServer Server, int WorkspaceId, int FeatureId, int WorkspaceContextId, List<MergeRun> Runs)> StartAsync(
        Func<Task>? beforeWave = null, List<string?>? checks = null, MergePlan? plan = null, TimeSpan? approvalWait = null, WrapPlan? wrap = null)
    {
        var runs = new List<MergeRun>();
        var (merging, _) = McpFake<IWorkspaceMergeOperations>.Create(new()
        {
            ["PlanAsync"] = _ => Task.FromResult(plan ?? Plan),
            ["PlanWrapAsync"] = _ => Task.FromResult(wrap ?? Wrap),
            ["RunAsync"] = args =>
            {
                var run = (MergeRun)args[0]!;
                runs.Add(run);
                return RunAsync(run);
            },
        });
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddScoped(_ => merging);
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
        return (server, workspaceId, context.WorkspaceFeatureContextId, workspaceContextId, runs);

        async Task<MergeRunResult> RunAsync(MergeRun run)
        {
            if (beforeWave is not null)
                await beforeWave();
            var active = await run.CheckAuthorization(CancellationToken.None);
            checks?.Add(active);
            return new MergeRunResult(active is null ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Blocked, active ?? "2 pull requests were merged in 2 waves.", [], 2);
        }
    }

    [Fact]
    public async Task An_execute_called_before_the_person_decided_waits_for_the_authorization_and_then_runs()
    {
        var (server, workspaceId, contextId, _, runs) = await StartAsync(approvalWait: TimeSpan.FromSeconds(30));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var authorizationId = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;

        var call = Call(client, "gm_merge_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 });
        await Task.Delay(200);
        Assert.False(call.IsCompleted);
        Assert.Empty(runs);

        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));

        var receipt = McpResultReader.Read(await call.WaitAsync(TimeSpan.FromSeconds(30))).Payload;
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Single(runs);
    }

    /// <summary>
    /// Regression (Edx1, 2026-12-15): the call waited for the person inside the tool call, the client cancelled it
    /// after 28 s, and the approval given at 58 s reached no one. The run now starts at once and waits for the decision
    /// itself; every call for the same authorization follows that one run, so nothing is lost when a call ends.
    /// </summary>
    [Fact]
    public async Task Calls_made_before_the_decision_follow_one_run_that_starts_when_the_person_authorizes()
    {
        var (server, workspaceId, contextId, _, runs) = await StartAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var authorizationId = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;

        var first = Call(client, "gm_merge_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 });
        var second = Call(client, "gm_merge_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000, idempotencyKey = "other-key" });
        await Task.Delay(200);
        Assert.Empty(runs);

        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));

        var a = McpResultReader.Read(await first.WaitAsync(TimeSpan.FromSeconds(30))).Payload;
        var b = McpResultReader.Read(await second.WaitAsync(TimeSpan.FromSeconds(30))).Payload;
        Assert.Equal("Succeeded", a.GetProperty("outcome").GetString());
        Assert.Equal(a.GetProperty("operationId").GetString(), b.GetProperty("operationId").GetString());
        Assert.Single(runs);
    }

    [Fact]
    public async Task A_denial_while_the_run_waits_ends_it_with_nothing_merged()
    {
        var (server, workspaceId, contextId, _, runs) = await StartAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var authorizationId = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;

        var call = Call(client, "gm_merge_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 });
        await Task.Delay(200);
        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().DenyAsync(authorizationId, "user_ui"));

        var receipt = McpResultReader.Read(await call.WaitAsync(TimeSpan.FromSeconds(30))).Payload;
        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.Contains("denied", receipt.GetProperty("summary").GetString());
        Assert.Empty(runs);
    }

    [Fact]
    public async Task One_authorization_starts_one_run_with_the_frozen_scope_for_its_own_client_only()
    {
        var (server, workspaceId, contextId, _, runs) = await StartAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        await using var other = await server.ConnectAsync(await server.GrantAsync("codex", Everything));

        var (status, plan) = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId, method = "squash" }));
        Assert.Contains("state=awaiting_approval", status);
        var authorizationId = plan.GetProperty("authorizationId").GetString()!;
        var foreign = McpResultReader.Read(await Call(other, "gm_merge_execute", new { workspaceId, contextId, authorizationId })).Payload;
        Assert.Equal("AuthorizationNotFound", foreign.GetProperty("reason").GetString());

        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));
        Assert.Empty(runs);

        var receipt = McpResultReader.Read(await Call(client, "gm_merge_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var run = Assert.Single(runs);
        Assert.Equal(new HashSet<int> { 1, 2 }, run.RepositoryIds);
        Assert.Equal(MergeMethod.Squash, run.Method);
        var again = McpResultReader.Read(await Call(client, "gm_merge_execute", new { workspaceId, contextId, authorizationId })).Payload;
        Assert.Equal("AuthorizationUsed", again.GetProperty("reason").GetString());
        Assert.Single(runs);
    }

    [Theory]
    [InlineData("narrowed", "revoked or narrowed")]
    [InlineData("revoked", "revoked or narrowed")]
    [InlineData("workspace-off", "no longer lets AI agents")]
    public async Task A_run_merges_no_further_wave_once_the_client_lost_its_access_or_the_Workspace_was_turned_off(string change, string expected)
    {
        // Security review H-2: the check before each wave looked only at the authorization.
        McpTestServer? server = null;
        var grantId = 0;
        var checks = new List<string?>();
        var (started, workspaceId, contextId, _, runs) = await StartAsync(checks: checks, beforeWave: async () =>
        {
            switch (change)
            {
                case "narrowed":
                    Assert.True(await server!.Grants.SetCapabilitiesAsync(grantId, McpCapabilities.Read | McpCapabilities.Destructive));
                    break;
                case "revoked":
                    Assert.True(await server!.Grants.RevokeAsync(grantId));
                    break;
                default:
                    await using (var db = await server!.CreateDbAsync())
                        await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, false));
                    break;
            }
        });
        server = started;
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        grantId = (await server.Grants.ListActiveAsync()).Single(g => g.ClientId == "claude").GrantId;
        var authorizationId = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;
        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));

        await Call(client, "gm_merge_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 });

        Assert.Single(runs);
        Assert.Contains(expected, Assert.Single(checks));
    }

    [Fact]
    public async Task Merge_needs_commit_push_and_destructive()
    {
        var (server, workspaceId, contextId, _, runs) = await StartAsync();
        await using var owned = server;
        await using var mergeOnly = await server.ConnectAsync(await server.GrantAsync("cursor", McpCapabilities.Read | McpCapabilities.Destructive));

        var refused = McpResultReader.Read(await Call(mergeOnly, "gm_merge_plan", new { workspaceId, contextId, method = "merge" })).Payload;

        Assert.Equal("CapabilityRequired", refused.GetProperty("reason").GetString());
        Assert.Empty(runs);
    }

    [Fact]
    public async Task The_main_checkouts_are_planned_and_the_person_is_told_that_checkouts_return_to_default()
    {
        var (server, workspaceId, _, workspaceContextId, runs) = await StartAsync(plan: Plan with
        {
            IsWorkspaceContext = true,
            Targets = [.. Plan.Targets.Select(t => t with { Branch = "feature-one", DefaultBranch = "main" })],
        });
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));

        var (status, plan) = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = workspaceContextId, method = "squash" }));

        Assert.Contains("state=awaiting_approval", status);
        Assert.Contains("return to the default branch", plan.GetProperty("effects").GetString());
        var authorizationId = plan.GetProperty("authorizationId").GetString()!;
        var authorization = await server.Services.GetRequiredService<MergeAuthorizationStore>().GetAsync(authorizationId);
        Assert.Contains("the main checkouts", authorization!.Summary);
        Assert.Contains("returns to the default branch", authorization.Summary);
        Assert.Contains("remote branches of merged pull requests", authorization.Summary);
        Assert.True(authorization.ReturnToDefault);
        Assert.Empty(runs);

        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));
        await Call(client, "gm_merge_execute", new { workspaceId, contextId = workspaceContextId, authorizationId, waitMs = 15000 });
        Assert.True(Assert.Single(runs).ReturnToDefault);
    }

    [Fact]
    public async Task Return_to_Default_off_is_one_level_of_the_main_checkouts_and_never_given_for_a_Feature()
    {
        var (server, workspaceId, featureId, workspaceContextId, runs) = await StartAsync(plan: Plan with
        {
            IsWorkspaceContext = true,
            Targets = [.. Plan.Targets.Select(t => t with { Branch = "feature-one", DefaultBranch = "main" })],
        });
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var store = server.Services.GetRequiredService<MergeAuthorizationStore>();

        var manyLevels = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = workspaceContextId, method = "merge", returnToDefault = false })).Payload;
        var inFeature = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = featureId, method = "merge", returnToDefault = true })).Payload;
        var oneLevel = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = workspaceContextId, method = "merge", returnToDefault = false, maxWaves = 1 })).Payload;

        Assert.Equal("InvalidArgument", manyLevels.GetProperty("reason").GetString());
        Assert.Equal("InvalidArgument", inFeature.GetProperty("reason").GetString());
        var authorization = await store.GetAsync(oneLevel.GetProperty("authorizationId").GetString()!);
        Assert.False(authorization!.ReturnToDefault);
        Assert.Contains("Return to Default is off", authorization.Summary);
        Assert.Empty(runs);
    }

    [Fact]
    public async Task A_plan_with_a_repository_that_needs_a_pull_request_requests_no_authorization()
    {
        var (server, workspaceId, contextId, _, _) = await StartAsync(plan: new MergePlan(null,
        [
            new MergeTarget(1, "example-core", 1, 11, new string('a', 40), MergeTargetState.Pending, null, "feature-one", "main"),
            new MergeTarget(2, "example-client", 2, null, new string('c', 40), MergeTargetState.NeedsPullRequest,
                "1 commits beyond main on feature-one and no open pull request; open one and plan again", "feature-one", "main"),
        ]));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));

        var refused = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId, method = "merge" })).Payload;

        Assert.Equal("NeedsPullRequest", refused.GetProperty("reason").GetString());
        Assert.Contains("example-client", refused.GetProperty("message").GetString());
        await using var db = await server.CreateDbAsync();
        Assert.Empty(db.MergeAuthorizations);
    }

    /// <summary>
    /// Regression (issue 2, 2026-12-17): with no open pull request gm_merge_plan answered "nothing to merge" and the
    /// branch stayed checked out. The main checkouts now get a return-to-default plan, lowest level first, and the run
    /// starts with an empty merge scope.
    /// </summary>
    [Fact]
    public async Task The_main_checkouts_without_pull_requests_get_a_return_to_default_plan()
    {
        var returnOnly = new MergePlan(null,
        [
            new MergeTarget(1, "example-core", 1, null, new string('a', 40), MergeTargetState.NoWork, "no open pull request", "feature-one", "main", ReturnsToDefault: true),
            new MergeTarget(2, "example-web", 2, null, new string('b', 40), MergeTargetState.NoWork, "no open pull request", "feature-one", "main", ReturnsToDefault: true),
        ], IsWorkspaceContext: true) { Branches = new HashSet<string> { "feature-one" } };
        var (server, workspaceId, _, workspaceContextId, runs) = await StartAsync(plan: returnOnly);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));

        var (status, plan) = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = workspaceContextId, method = "merge" }));
        var off = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = workspaceContextId, method = "merge", returnToDefault = false, maxWaves = 1 }));

        Assert.Contains("state=awaiting_approval", status);
        Assert.Equal(["example-core"], plan.GetProperty("returns")[0].GetProperty("repositories").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(1, plan.GetProperty("returns")[0].GetProperty("level").GetInt32());
        Assert.DoesNotContain("awaiting_approval", off.Status);
        var authorizationId = plan.GetProperty("authorizationId").GetString()!;
        var authorization = await server.Services.GetRequiredService<MergeAuthorizationStore>().GetAsync(authorizationId);
        Assert.Contains("lowest level first", authorization!.Summary);
        Assert.True(authorization.ReturnToDefault);

        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));
        await Call(client, "gm_merge_execute", new { workspaceId, contextId = workspaceContextId, authorizationId, waitMs = 15000 });
        var run = Assert.Single(runs);
        Assert.Empty(run.RepositoryIds);
        Assert.True(run.ReturnToDefault);
    }

    [Fact]
    public async Task A_merge_approval_of_one_client_cannot_be_used_by_another()
    {
        var (server, workspaceId, _, workspaceContextId, _) = await StartAsync();
        await using var owned = server;
        await using var db = await server.CreateDbAsync();
        var link = db.WorkspaceRepositories.Single(l => l.WorkspaceId == workspaceId);
        db.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest { WorkspaceRepositoryId = link.WorkspaceRepositoryId, PullRequestNumber = 7, State = "open", LastCheckedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        await using var other = await server.ConnectAsync(await server.GrantAsync("codex", Everything));
        var merge = new { workspaceId, repositoryId = link.RepositoryId, pullRequestNumber = 7, expectedHeadSha = new string('a', 40), method = "merge" };
        var approvalId = McpResultReader.Read(await Call(client, "gm_pull_request_merge", merge)).Payload.GetProperty("approvalId").GetString()!;
        Assert.True(await server.Services.GetRequiredService<OperationApprovalStore>().ApproveAsync(approvalId));

        var foreign = McpResultReader.Read(await Call(other, "gm_pull_request_merge",
            new { workspaceId, repositoryId = link.RepositoryId, pullRequestNumber = 7, expectedHeadSha = new string('a', 40), method = "merge", approvalId })).Payload;

        Assert.Equal("ApprovalNotFound", foreign.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_merge_authorization_is_not_a_single_pull_request_approval()
    {
        var (server, workspaceId, featureId, _, _) = await StartAsync();
        await using var owned = server;
        await using var db = await server.CreateDbAsync();
        var link = db.WorkspaceRepositories.Single(l => l.WorkspaceId == workspaceId);
        db.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest { WorkspaceRepositoryId = link.WorkspaceRepositoryId, PullRequestNumber = 7, State = "open", LastCheckedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var authorizationId = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = featureId, method = "merge" })).Payload.GetProperty("authorizationId").GetString()!;
        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));

        var merge = McpResultReader.Read(await Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId = link.RepositoryId, pullRequestNumber = 7, expectedHeadSha = new string('a', 40), method = "merge", approvalId = authorizationId })).Payload;

        Assert.Equal("ApprovalNotFound", merge.GetProperty("reason").GetString());
    }

    /// <summary>
    /// Triage 2026-12-17, #3: a merge run took the whole-Workspace lock in every context, so while an agent merged a
    /// Feature (minutes, waiting for CI) a person's Fetch was refused everywhere. A Feature's run now locks only the
    /// Feature; another operation in the Feature and a structural one are still refused.
    /// </summary>
    [Fact]
    public async Task A_Feature_s_merge_run_locks_only_the_Feature_so_a_person_s_Fetch_in_the_Workspace_runs()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (server, workspaceId, featureId, workspaceContextId, _) = await StartAsync(beforeWave: async () =>
        {
            entered.SetResult();
            await gate.Task;
        });
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var authorizationId = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = featureId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;
        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));

        await Call(client, "gm_merge_execute", new { workspaceId, contextId = featureId, authorizationId, waitMs = 0 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(featureId, AgentContextLockProbe.Running(server, workspaceId).Scope.ContextId?.Value);
        Assert.True(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, workspaceContextId, isFeatureContext: false));
        Assert.False(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, featureId, isFeatureContext: true));
        Assert.False(AgentContextLockProbe.StructuralStarts(server, workspaceId));

        gate.SetResult();
        await AgentContextLockProbe.WaitIdleAsync(server, workspaceId);
    }

    /// <summary>
    /// The Workspace context's merge run stays structural: its Sync of the special Workspace links the repositories the
    /// Workspace definition adds and writes graymoon.json, and it returns repositories to the default branch.
    /// </summary>
    [Fact]
    public async Task The_Workspace_context_s_merge_run_still_locks_the_whole_Workspace()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (server, workspaceId, featureId, workspaceContextId, _) = await StartAsync(beforeWave: async () =>
        {
            entered.SetResult();
            await gate.Task;
        });
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var authorizationId = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = workspaceContextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;
        Assert.True(await server.Services.GetRequiredService<MergeAuthorizationStore>().ApproveAsync(authorizationId));

        await Call(client, "gm_merge_execute", new { workspaceId, contextId = workspaceContextId, authorizationId, waitMs = 0 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(AgentContextLockProbe.Running(server, workspaceId).Scope.IsStructural);
        Assert.False(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, featureId, isFeatureContext: true));
        Assert.False(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, workspaceContextId, isFeatureContext: false));

        gate.SetResult();
        await AgentContextLockProbe.WaitIdleAsync(server, workspaceId);
    }

    /// <summary>
    /// "Wrap the feature up": one authorization covers opening the pull request, the merges, the pulls of the main
    /// checkouts, their Update and Push and the removal. Those touch the main checkouts, so the run locks the whole
    /// Workspace even for a Feature (decision 7), and the person reads every step before approving.
    /// </summary>
    [Fact]
    public async Task A_Feature_s_wrap_is_authorized_once_with_every_step_and_locks_the_whole_Workspace()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (server, workspaceId, featureId, workspaceContextId, runs) = await StartAsync(beforeWave: async () =>
        {
            entered.SetResult();
            await gate.Task;
        });
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));

        var payload = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = featureId, method = "squash", wrap = true })).Payload;
        var authorizationId = payload.GetProperty("authorizationId").GetString()!;
        var store = server.Services.GetRequiredService<MergeAuthorizationStore>();
        var stored = (await store.GetAsync(authorizationId))!;
        Assert.True(stored.Wrap);
        Assert.Equal([1, 2], stored.RepositoryIds.Order());
        Assert.Contains("Open 1 pull requests (example-web into release/2.0)", stored.Summary);
        Assert.Contains("Update and Push of the main checkouts", stored.Summary);
        Assert.Contains("Feature feature-one is removed", stored.Summary);
        Assert.Equal("example-web", payload.GetProperty("pullRequestsToOpen")[0].GetProperty("repository").GetString());
        Assert.True(await store.ApproveAsync(authorizationId));

        await Call(client, "gm_merge_execute", new { workspaceId, contextId = featureId, authorizationId, waitMs = 0 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(Assert.Single(runs).Wrap);
        Assert.True(AgentContextLockProbe.Running(server, workspaceId).Scope.IsStructural);
        Assert.False(AgentContextLockProbe.PersonFetchStarts(server, workspaceId, workspaceContextId, isFeatureContext: false));

        gate.SetResult();
        await AgentContextLockProbe.WaitIdleAsync(server, workspaceId);
    }

    [Fact]
    public async Task A_wrap_takes_no_wave_limit_or_return_choice_and_a_refused_wrap_requests_nothing()
    {
        var refused = Wrap with { Refusal = "example-web (2) has uncommitted changes. Nothing was planned; ask the user to commit or discard them, then plan again." };
        var (server, workspaceId, featureId, _, _) = await StartAsync(wrap: refused);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));

        var withWaves = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = featureId, method = "squash", wrap = true, maxWaves = 1 }));
        var unavailable = McpResultReader.Read(await Call(client, "gm_merge_plan", new { workspaceId, contextId = featureId, method = "squash", wrap = true }));

        Assert.Contains("reason=InvalidArgument", withWaves.Status);
        Assert.Contains("reason=WrapUnavailable", unavailable.Status);
        Assert.Contains("uncommitted changes", unavailable.Payload.GetProperty("message").GetString());
        Assert.Empty(await server.Services.GetRequiredService<MergeAuthorizationStore>().ListOpenAsync());
    }
}
