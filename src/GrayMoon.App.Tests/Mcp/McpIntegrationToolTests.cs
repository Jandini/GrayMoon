using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Integration;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>gm_integration_plan / gm_integration_execute: one person's authorization starts one run for its own client and Feature.</summary>
public sealed class McpIntegrationToolTests
{
    private const McpCapabilities Everything = McpCapabilities.Read | McpCapabilities.LocalMutation | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive;

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static readonly IntegrationPlan Plan = new(null,
    [
        new IntegrationTarget(1, "example-core", 1, 11, new string('a', 40), IntegrationTargetState.Pending),
        new IntegrationTarget(2, "example-web", 2, 12, new string('b', 40), IntegrationTargetState.Pending),
        new IntegrationTarget(3, "example-docs", 1, null, null, IntegrationTargetState.NoWork, "no open pull request"),
    ]);

    private static async Task<(McpTestServer Server, int WorkspaceId, int FeatureId, int WorkspaceContextId, List<IntegrationRun> Runs)> StartAsync(
        Func<Task>? beforeWave = null, List<string?>? checks = null, IntegrationPlan? plan = null, TimeSpan? approvalWait = null)
    {
        var runs = new List<IntegrationRun>();
        var (integration, _) = McpFake<IWorkspaceIntegrationOperations>.Create(new()
        {
            ["PlanAsync"] = _ => Task.FromResult(plan ?? Plan),
            ["RunAsync"] = args =>
            {
                var run = (IntegrationRun)args[0]!;
                runs.Add(run);
                return RunAsync(run);
            },
        });
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddScoped(_ => integration);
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

        async Task<IntegrationRunResult> RunAsync(IntegrationRun run)
        {
            if (beforeWave is not null)
                await beforeWave();
            var active = await run.CheckAuthorization(CancellationToken.None);
            checks?.Add(active);
            return new IntegrationRunResult(active is null ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Blocked, active ?? "2 pull requests were merged in 2 waves.", [], 2);
        }
    }

    [Fact]
    public async Task An_execute_called_before_the_person_decided_waits_for_the_authorization_and_then_runs()
    {
        var (server, workspaceId, contextId, _, runs) = await StartAsync(approvalWait: TimeSpan.FromSeconds(30));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var authorizationId = McpResultReader.Read(await Call(client, "gm_integration_plan", new { workspaceId, contextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;

        var call = Call(client, "gm_integration_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 });
        await Task.Delay(200);
        Assert.False(call.IsCompleted);
        Assert.Empty(runs);

        Assert.True(await server.Services.GetRequiredService<IntegrationAuthorizationStore>().ApproveAsync(authorizationId));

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
        var authorizationId = McpResultReader.Read(await Call(client, "gm_integration_plan", new { workspaceId, contextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;

        var first = Call(client, "gm_integration_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 });
        var second = Call(client, "gm_integration_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000, idempotencyKey = "other-key" });
        await Task.Delay(200);
        Assert.Empty(runs);

        Assert.True(await server.Services.GetRequiredService<IntegrationAuthorizationStore>().ApproveAsync(authorizationId));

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
        var authorizationId = McpResultReader.Read(await Call(client, "gm_integration_plan", new { workspaceId, contextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;

        var call = Call(client, "gm_integration_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 });
        await Task.Delay(200);
        Assert.True(await server.Services.GetRequiredService<IntegrationAuthorizationStore>().DenyAsync(authorizationId, "user_ui"));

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

        var (status, plan) = McpResultReader.Read(await Call(client, "gm_integration_plan", new { workspaceId, contextId, method = "squash" }));
        Assert.Contains("state=awaiting_approval", status);
        var authorizationId = plan.GetProperty("authorizationId").GetString()!;
        var foreign = McpResultReader.Read(await Call(other, "gm_integration_execute", new { workspaceId, contextId, authorizationId })).Payload;
        Assert.Equal("AuthorizationNotFound", foreign.GetProperty("reason").GetString());

        Assert.True(await server.Services.GetRequiredService<IntegrationAuthorizationStore>().ApproveAsync(authorizationId));
        Assert.Empty(runs);

        var receipt = McpResultReader.Read(await Call(client, "gm_integration_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var run = Assert.Single(runs);
        Assert.Equal(new HashSet<int> { 1, 2 }, run.RepositoryIds);
        Assert.Equal(MergeMethod.Squash, run.Method);
        var again = McpResultReader.Read(await Call(client, "gm_integration_execute", new { workspaceId, contextId, authorizationId })).Payload;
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
        var authorizationId = McpResultReader.Read(await Call(client, "gm_integration_plan", new { workspaceId, contextId, method = "squash" }))
            .Payload.GetProperty("authorizationId").GetString()!;
        Assert.True(await server.Services.GetRequiredService<IntegrationAuthorizationStore>().ApproveAsync(authorizationId));

        await Call(client, "gm_integration_execute", new { workspaceId, contextId, authorizationId, waitMs = 15000 });

        Assert.Single(runs);
        Assert.Contains(expected, Assert.Single(checks));
    }

    [Fact]
    public async Task Integration_needs_commit_push_and_destructive()
    {
        var (server, workspaceId, contextId, _, runs) = await StartAsync();
        await using var owned = server;
        await using var mergeOnly = await server.ConnectAsync(await server.GrantAsync("cursor", McpCapabilities.Read | McpCapabilities.Destructive));

        var refused = McpResultReader.Read(await Call(mergeOnly, "gm_integration_plan", new { workspaceId, contextId, method = "merge" })).Payload;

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

        var (status, plan) = McpResultReader.Read(await Call(client, "gm_integration_plan", new { workspaceId, contextId = workspaceContextId, method = "squash" }));

        Assert.Contains("state=awaiting_approval", status);
        Assert.Contains("return to the default branch", plan.GetProperty("effects").GetString());
        var authorizationId = plan.GetProperty("authorizationId").GetString()!;
        var authorization = await server.Services.GetRequiredService<IntegrationAuthorizationStore>().GetAsync(authorizationId);
        Assert.Contains("the main checkouts", authorization!.Summary);
        Assert.Contains("returns to its default branch", authorization.Summary);
        Assert.Empty(runs);
    }

    [Fact]
    public async Task A_plan_with_a_repository_that_needs_a_pull_request_requests_no_authorization()
    {
        var (server, workspaceId, contextId, _, _) = await StartAsync(plan: new IntegrationPlan(null,
        [
            new IntegrationTarget(1, "example-core", 1, 11, new string('a', 40), IntegrationTargetState.Pending, null, "feature-one", "main"),
            new IntegrationTarget(2, "example-client", 2, null, new string('c', 40), IntegrationTargetState.NeedsPullRequest,
                "1 commits beyond main on feature-one and no open pull request; open one and plan again", "feature-one", "main"),
        ]));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));

        var refused = McpResultReader.Read(await Call(client, "gm_integration_plan", new { workspaceId, contextId, method = "merge" })).Payload;

        Assert.Equal("NeedsPullRequest", refused.GetProperty("reason").GetString());
        Assert.Contains("example-client", refused.GetProperty("message").GetString());
        await using var db = await server.CreateDbAsync();
        Assert.Empty(db.IntegrationAuthorizations);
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
    public async Task An_integration_authorization_is_not_a_merge_approval()
    {
        var (server, workspaceId, featureId, _, _) = await StartAsync();
        await using var owned = server;
        await using var db = await server.CreateDbAsync();
        var link = db.WorkspaceRepositories.Single(l => l.WorkspaceId == workspaceId);
        db.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest { WorkspaceRepositoryId = link.WorkspaceRepositoryId, PullRequestNumber = 7, State = "open", LastCheckedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Everything));
        var authorizationId = McpResultReader.Read(await Call(client, "gm_integration_plan", new { workspaceId, contextId = featureId, method = "merge" })).Payload.GetProperty("authorizationId").GetString()!;
        Assert.True(await server.Services.GetRequiredService<IntegrationAuthorizationStore>().ApproveAsync(authorizationId));

        var merge = McpResultReader.Read(await Call(client, "gm_pull_request_merge",
            new { workspaceId, repositoryId = link.RepositoryId, pullRequestNumber = 7, expectedHeadSha = new string('a', 40), method = "merge", approvalId = authorizationId })).Payload;

        Assert.Equal("ApprovalNotFound", merge.GetProperty("reason").GetString());
    }
}
