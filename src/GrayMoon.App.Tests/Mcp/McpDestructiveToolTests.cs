using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// The single merge of gm_merge (repositoryId), a destructive action (step E): it runs only after a person's one-time
/// approval of the exact action, the approval is used once, and a change since the review runs nothing.
/// </summary>
public sealed class McpDestructiveToolTests
{
    private const McpCapabilities MayMerge = McpCapabilities.Read | McpCapabilities.LocalMutation | McpCapabilities.Destructive;
    private const string Head = "0123456789abcdef0123456789abcdef01234567";

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static Task<bool> ApproveAsync(McpTestServer server, string approvalId) =>
        server.Services.GetRequiredService<OperationApprovalStore>().ApproveAsync(approvalId);

    // ---- gm_merge with repositoryId ----

    /// <summary>The merge engine's answer to which method each repository uses, for one repository with these options.</summary>
    private static IWorkspaceMergeOperations MethodsOf(MergeMethodOptions options) => McpFake<IWorkspaceMergeOperations>.Create(new()
    {
        ["PlanMethodsAsync"] = args =>
        {
            var target = ((IReadOnlyList<MergeMethodTarget>)args[1]!).Single();
            return Task.FromResult(((MergeMethod?)args[2] ?? options.Default) is { } method && options.Allowed.Contains(method)
                ? new MergeMethodPlan(new Dictionary<int, MergeMethod> { [target.RepositoryId] = method }, [], [], [])
                : new MergeMethodPlan(new Dictionary<int, MergeMethod>(), [new MergeMethodRefusal(target.RepositoryName, options.Allowed)], [], []));
        },
    }).Item1;

    private static async Task<(McpTestServer Server, int WorkspaceId, int RepositoryId, List<object?[]> Merges)> StartMergeAsync(
        TimeSpan? approvalWait = null, MergeMethodOptions? methods = null, MergeResult? answer = null)
    {
        var merges = new List<object?[]>();
        var (pullRequests, _) = McpFake<IWorkspacePullRequestOperations>.Create(new()
        {
            ["MergeAsync"] = args =>
            {
                merges.Add(args);
                return Task.FromResult(answer ?? new MergeResult(true, null));
            },
        });
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddScoped(_ => pullRequests);
            s.AddScoped(_ => MethodsOf(methods ?? GrayMoon.App.Tests.Operations.TestMergeMethods.All));
            if (approvalWait is { } wait)
                s.AddSingleton(new GrayMoon.App.Services.Mcp.Tools.McpApprovalWait(wait));
        });
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var db = await server.CreateDbAsync();
        var link = db.WorkspaceRepositories.Single(l => l.WorkspaceId == workspaceId);
        db.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest
        {
            WorkspaceRepositoryId = link.WorkspaceRepositoryId, PullRequestNumber = 7, State = "open", LastCheckedAt = DateTime.UtcNow,
        });
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "feature-one", HeadCommit = Head, BranchHasUpstream = true, DependencyLevel = 8,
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
        Assert.DoesNotContain((await local.ListToolsAsync()), t => t.Name == "gm_merge");
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayMerge));
        var merge = new { workspaceId, repositoryId, method = "squash" };

        var (status, requested) = McpResultReader.Read(await Call(client, "gm_merge", merge));
        Assert.Contains("state=awaiting_approval", status);
        var approvalId = requested.GetProperty("approvalId").GetString()!;

        var pending = McpResultReader.Read(await Call(client, "gm_merge", new { workspaceId, repositoryId, method = "squash", approvalId })).Payload;
        Assert.Equal("ApprovalPending", pending.GetProperty("reason").GetString());
        Assert.Empty(merges);

        Assert.True(await ApproveAsync(server, approvalId));
        // The branch moved after the person approved: the approval is for another commit.
        await SetHeadAsync(server, Head.Replace('0', 'e'));
        var otherHead = McpResultReader.Read(await Call(client, "gm_merge",
            new { workspaceId, repositoryId, method = "squash", approvalId, waitMs = 15000 })).Payload;
        await SetHeadAsync(server, Head);
        Assert.Equal("Blocked", otherHead.GetProperty("outcome").GetString());
        Assert.Empty(merges);

        var receipt = McpResultReader.Read(await Call(client, "gm_merge",
            new { workspaceId, repositoryId, method = "squash", approvalId, waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        var args = Assert.Single(merges);
        Assert.Equal((repositoryId, 7, MergeMethod.Squash, Head), ((int)args[1]!, (int)args[2]!, (MergeMethod)args[3]!, (string)args[4]!));

        var again = McpResultReader.Read(await Call(client, "gm_merge",
            new { workspaceId, repositoryId, method = "squash", approvalId })).Payload;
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
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayMerge));
        var approvals = server.Services.GetRequiredService<OperationApprovalStore>();

        var call = Call(client, "gm_merge",
            new { workspaceId, repositoryId, method = "squash", waitMs = 15000 });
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
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayMerge));
        var approvals = server.Services.GetRequiredService<OperationApprovalStore>();

        var call = Call(client, "gm_merge",
            new { workspaceId, repositoryId, method = "squash" });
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
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayMerge));
        var approvalId = McpResultReader.Read(await Call(client, "gm_merge",
            new { workspaceId, repositoryId, method = "merge" })).Payload.GetProperty("approvalId").GetString()!;

        Assert.True(await server.Services.GetRequiredService<OperationApprovalStore>().DenyAsync(approvalId, "user_ui"));

        var denied = McpResultReader.Read(await Call(client, "gm_merge",
            new { workspaceId, repositoryId, method = "merge", approvalId })).Payload;
        Assert.Equal("ApprovalDenied", denied.GetProperty("reason").GetString());
        var refresh = McpResultReader.Read(await Call(client, "gm_workspace_refresh", new { workspaceId })).Payload;
        Assert.Equal("ApprovalDenied", refresh.GetProperty("reason").GetString());
        Assert.Empty(merges);
    }

    private static async Task SetHeadAsync(McpTestServer server, string head, int outgoing = 0, bool upstream = true)
    {
        await using var db = await server.CreateDbAsync();
        await db.WorkspaceRepositoryContextStates.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.HeadCommit, head).SetProperty(x => x.OutgoingCommits, outgoing).SetProperty(x => x.BranchHasUpstream, upstream));
    }

    /// <summary>GrayMoon passes the head itself, so it has to be the one the pull request has: pushed and up to date.</summary>
    [Fact]
    public async Task A_merge_needs_the_pushed_head_and_a_stored_pull_request_and_takes_no_argument_of_a_run()
    {
        var (server, workspaceId, repositoryId, merges) = await StartMergeAsync();
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayMerge));
        async Task<string?> ReasonAsync(object arguments) => McpResultReader.Read(await Call(client, "gm_merge", arguments)).Payload.GetProperty("reason").GetString();

        await SetHeadAsync(server, Head, outgoing: 1);
        Assert.Equal("HeadNotCurrent", await ReasonAsync(new { workspaceId, repositoryId }));
        await SetHeadAsync(server, Head, upstream: false);
        Assert.Equal("HeadNotCurrent", await ReasonAsync(new { workspaceId, repositoryId }));
        await SetHeadAsync(server, "0123abc");
        Assert.Equal("HeadNotCurrent", await ReasonAsync(new { workspaceId, repositoryId }));
        await SetHeadAsync(server, Head);
        Assert.Equal("InvalidArgument", await ReasonAsync(new { workspaceId, repositoryId, wrap = true }));
        Assert.Equal("InvalidArgument", await ReasonAsync(new { workspaceId, approvalId = "a" }));
        await using (var db = await server.CreateDbAsync())
            await db.WorkspaceRepositoryPullRequests.ExecuteDeleteAsync();
        Assert.Equal("PullRequestNotFound", await ReasonAsync(new { workspaceId, repositoryId }));

        Assert.Empty(await server.Services.GetRequiredService<OperationApprovalStore>().ListPendingAsync());
        Assert.Empty(merges);
    }

    /// <summary>Regression (session report 2026-12-18, section 2): the method was required, and a forbidden one failed only at GitHub.</summary>
    [Fact]
    public async Task A_merge_without_a_method_uses_the_repository_s_default_and_a_forbidden_one_requests_nothing()
    {
        var (server, workspaceId, repositoryId, merges) = await StartMergeAsync(TimeSpan.FromSeconds(30), GrayMoon.App.Tests.Operations.TestMergeMethods.Only(MergeMethod.Merge));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayMerge));
        var approvals = server.Services.GetRequiredService<OperationApprovalStore>();

        var refused = McpResultReader.Read(await Call(client, "gm_merge",
            new { workspaceId, repositoryId, method = "squash" })).Payload;
        Assert.Equal("MergeMethodNotAllowed", refused.GetProperty("reason").GetString());
        Assert.Contains("(allowed: merge)", refused.GetProperty("message").GetString());
        Assert.Empty(await approvals.ListPendingAsync());

        var call = Call(client, "gm_merge", new { workspaceId, repositoryId, waitMs = 15000 });
        Assert.True(await approvals.ApproveAsync(await PendingApprovalIdAsync(approvals)));
        await call.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(MergeMethod.Merge, (MergeMethod)Assert.Single(merges)[3]!);
    }

    [Fact]
    public async Task A_method_GitHub_refuses_at_the_merge_is_named_by_its_reason()
    {
        var (server, workspaceId, repositoryId, _) = await StartMergeAsync(TimeSpan.FromSeconds(30), answer: new MergeResult(false, "Squash merges are not allowed on this repository.", MethodNotAllowed: true));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayMerge));
        var approvals = server.Services.GetRequiredService<OperationApprovalStore>();

        var call = Call(client, "gm_merge", new { workspaceId, repositoryId, waitMs = 15000 });
        Assert.True(await approvals.ApproveAsync(await PendingApprovalIdAsync(approvals)));
        var receipt = McpResultReader.Read(await call.WaitAsync(TimeSpan.FromSeconds(30))).Payload;

        Assert.Equal("Failed", receipt.GetProperty("outcome").GetString());
        Assert.StartsWith("MergeMethodNotAllowed: Squash merges are not allowed", receipt.GetProperty("summary").GetString());
    }

    /// <summary>
    /// Regression (session report 2026-12-18, section 3): after a refused wrap the agent merged the top-level Workspace
    /// repository alone while 22 pull requests it depends on were open, so its main named versions that were not merged.
    /// </summary>
    [Theory]
    [InlineData("feature-one", "open", true)]
    [InlineData("feature-one", "closed", false)]
    [InlineData("other-work", "open", false)]
    public async Task A_merge_before_the_pull_requests_it_depends_on_is_refused_and_requests_nothing(string lowerBranch, string lowerState, bool refusedOutOfOrder)
    {
        var (server, workspaceId, repositoryId, merges) = await StartMergeAsync();
        await using var owned = server;
        int lowerId;
        await using (var db = await server.CreateDbAsync())
        {
            var contextId = db.WorkspaceFeatureContexts.Single(c => c.WorkspaceId == workspaceId).WorkspaceFeatureContextId;
            var repository = new Repository { RepositoryName = "example-core", OrgName = "example", CloneUrl = "https://github.com/example/example-core.git", ConnectorId = db.Repositories.First().ConnectorId };
            var lower = new WorkspaceRepositoryLink { WorkspaceId = workspaceId, Repository = repository, DefaultBranchName = "main" };
            db.WorkspaceRepositories.Add(lower);
            await db.SaveChangesAsync();
            lowerId = lower.RepositoryId;
            db.WorkspaceRepositoryContextStates.Add(
                new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = lower.WorkspaceRepositoryId, BranchName = lowerBranch, HeadCommit = Head, DependencyLevel = 3 });
            db.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest { WorkspaceRepositoryId = lower.WorkspaceRepositoryId, PullRequestNumber = 22, State = lowerState, LastCheckedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", MayMerge));
        var approvals = server.Services.GetRequiredService<OperationApprovalStore>();

        var (status, payload) = McpResultReader.Read(await Call(client, "gm_merge", new { workspaceId, repositoryId }));

        if (refusedOutOfOrder)
        {
            Assert.Equal("refused reason=OutOfDependencyOrder nextAction=ask_user", status);
            Assert.Contains("example-core #22 (level 3)", payload.GetProperty("message").GetString());
            Assert.Empty(await approvals.ListPendingAsync());
            // The lowest open level itself may still merge alone.
            Assert.Contains("awaiting_approval", McpResultReader.Read(await Call(client, "gm_merge",
                new { workspaceId, repositoryId = lowerId })).Status);
        }
        else
        {
            Assert.Contains("awaiting_approval", status);
        }

        Assert.Empty(merges);
    }
}
