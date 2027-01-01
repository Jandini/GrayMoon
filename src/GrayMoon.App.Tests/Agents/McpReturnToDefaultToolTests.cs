using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// gm_return_to_default: a repository where no commit can be lost (merged pull request,
/// nothing unpushed, or nothing beyond the default branch) returns without approval; any other is left untouched until a
/// person approved exactly what was reviewed, and a change since the review returns nothing at all.
/// </summary>
public sealed class McpReturnToDefaultToolTests
{
    private const McpCapabilities Local = McpCapabilities.Read | McpCapabilities.LocalMutation;
    private const McpCapabilities MayAskForReview = Local | McpCapabilities.Destructive;

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static ReturnToDefaultRepositoryPlan Repo(
        int id, string name, int? ahead, string? prState, int? outgoing = 0, int uncommitted = 0, bool? upstream = true, int? incoming = 0,
        string head = "aaaa", string? mergedHead = null) =>
        new(id, name, "topic", "main", IsAlreadyOnDefault: false, IsOnTag: false, CommitsAheadOfDefault: ahead ?? 0, HasUpstream: upstream == true,
            PullRequestState: prState, PullRequestNumber: prState is null ? null : 10 + id, CanDiscardLocalBranchSafely: true,
            RemoteBranchCanBeDeleted: upstream == true, RequiresExplicitDiscardConfirmation: false, BlockingReason: null)
        {
            OutgoingCommits = outgoing,
            IncomingCommits = incoming,
            UncommittedChangedFileCount = uncommitted,
            HeadCommit = head,
            AheadOfDefaultIfKnown = ahead,
            HasUpstreamIfKnown = upstream,
            MergedPullRequestHeadSha = mergedHead,
        };

    private static ReturnToDefaultPlan PlanOf(int workspaceId, params ReturnToDefaultRepositoryPlan[] repositories) =>
        new(workspaceId, repositories, CanProceedAutomatically: false, RequiresConfirmation: true, HasBlockingRepositories: false,
            BlockingReasons: [], PullRequestRefreshFailed: false, AnalysisFailed: false, AnalysisError: null);

    private sealed record Fixture(
        McpTestServer Server, int WorkspaceId, int ContextId, int[] RepositoryIds,
        Func<IReadOnlyList<int>, ReturnToDefaultPlan>[] Analyze,
        List<(IReadOnlyList<int> Ids, ReturnToDefaultOptions Options)> Executions,
        List<IReadOnlyList<int>> Analyses,
        Task?[] ReturnEnds)
    {
        public OperationApprovalStore Approvals => Server.Services.GetRequiredService<OperationApprovalStore>();
    }

    /// <summary>
    /// Three repositories on <c>topic</c> and one on <c>main</c>: repo0 has a merged pull request (safe), repo1 has nothing
    /// beyond the default branch (safe), repo2 has commits and a pull request closed without a merge (needs review).
    /// </summary>
    private static async Task<Fixture> StartAsync()
    {
        var executions = new List<(IReadOnlyList<int>, ReturnToDefaultOptions)>();
        var analyses = new List<IReadOnlyList<int>>();
        var analyze = new Func<IReadOnlyList<int>, ReturnToDefaultPlan>[1];
        var returnEnds = new Task?[1];
        var (sync, _) = McpFake<IWorkspaceSyncOperations>.Create(new()
        {
            ["AnalyzeReturnToDefaultAsync"] = args =>
            {
                var ids = (IReadOnlyList<int>)args[2]!;
                lock (analyses)
                    analyses.Add(ids);
                return Task.FromResult(analyze[0](ids));
            },
            ["ExecuteReturnToDefaultAsync"] = args =>
            {
                lock (executions)
                    executions.Add(((IReadOnlyList<int>)args[2]!, (ReturnToDefaultOptions)args[3]!));
                return ReturnedAsync();
            },
        });
        async Task<OperationResult> ReturnedAsync()
        {
            await (returnEnds[0] ?? Task.CompletedTask);
            return OperationResult.Ok();
        }

        var server = await McpTestServer.StartAsync(s => s.AddScoped(_ => sync));
        server.Worker.IsWorkerConnected = true;
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 4);
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        for (var i = 0; i < links.Count; i++)
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                BranchName = i == 3 ? "main" : "topic", HeadCommit = "aaaa", BranchHasUpstream = true,
            });
        }

        await db.SaveChangesAsync();
        var ids = links.Select(l => l.RepositoryId).ToArray();
        analyze[0] = requested => PlanOf(workspaceId, new[]
        {
            Repo(ids[0], "alpha-repo0", ahead: 2, prState: "merged", mergedHead: "aaaa"),
            Repo(ids[1], "alpha-repo1", ahead: 0, prState: null),
            Repo(ids[2], "alpha-repo2", ahead: 3, prState: "closed"),
        }.Where(r => requested.Contains(r.RepositoryId)).ToArray());
        return new Fixture(server, workspaceId, contextId, ids, analyze, executions, analyses, returnEnds);
    }

    private static int[] Returned(Fixture f) => f.Executions.SelectMany(e => e.Ids).Order().ToArray();

    [Fact]
    public async Task Safe_repositories_return_without_approval_and_a_risky_one_is_left_untouched()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Local));

        var receipt = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, waitMs = 15000 })).Payload;

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        // The whole Workspace means every repository off its default branch; repo3 is on main and is never read.
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1], f.RepositoryIds[2]], Assert.Single(f.Analyses).Order().ToArray());
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1]], Returned(f));
        // Decided 2026-12-17: a remote branch with nothing to lose goes as the dialog does, without the push permission.
        Assert.All(f.Executions, e => Assert.True(e.Options.DeleteRemoteBranch && !e.Options.CloseOpenPullRequest));
        // Force only for the merged pull request; the branch with nothing beyond the default branch is deleted without it.
        Assert.Equal([f.RepositoryIds[0]], f.Executions.Single(e => e.Options.AllowForceDeleteLocalBranch).Ids);
        Assert.Equal([f.RepositoryIds[1]], f.Executions.Single(e => !e.Options.AllowForceDeleteLocalBranch).Ids);
        var blocked = receipt.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("status").GetString() == "Blocked");
        Assert.Equal("alpha-repo2", blocked.GetProperty("target").GetString());
        Assert.Contains("closed without a merge", blocked.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_safe_ones_return_at_once_and_a_review_of_only_the_risky_one_is_requested_in_the_same_call()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));

        var first = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, branch = "topic", waitMs = 15000 })).Payload;
        Assert.Equal("Partial", first.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1]], Returned(f));
        var approvals = f.Server.Services.GetRequiredService<OperationApprovalStore>();
        var requested = Assert.Single(await approvals.ListPendingAsync());
        Assert.StartsWith("Return 1 repository of", requested.Summary);
        Assert.Contains("alpha-repo2", requested.Summary);
        Assert.DoesNotContain("alpha-repo0", requested.Summary);
        var approvalId = requested.ApprovalId;
        Assert.Contains($"approvalId {approvalId}", first.GetProperty("summary").GetString());
        // The agent goes on and calls again: that open call is what the decision ends.
        Assert.Equal("wait", first.GetProperty("nextAction").GetString());
        Assert.Contains("do other work, then call", first.GetProperty("summary").GetString());
        f.Executions.Clear();

        var pending = McpResultReader.Read(await f.Server.AnswerAtLimitAsync(
            Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, branch = "topic", approvalId }))).Payload;
        Assert.Equal("ApprovalPending", pending.GetProperty("reason").GetString());
        Assert.Empty(f.Executions);

        Assert.True(await f.Server.Services.GetRequiredService<OperationApprovalStore>().ApproveAsync(approvalId));
        var receipt = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, branch = "topic", approvalId, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Contains(f.RepositoryIds[2], Returned(f));
        Assert.Contains(f.RepositoryIds[2], f.Executions.Single(e => e.Options.AllowForceDeleteLocalBranch).Ids);
    }

    [Fact]
    public async Task A_change_since_the_review_returns_nothing_not_even_the_safe_repositories()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));
        await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, waitMs = 15000 });
        var approvalId = Assert.Single(await f.Server.Services.GetRequiredService<OperationApprovalStore>().ListPendingAsync()).ApprovalId;
        f.Executions.Clear();
        Assert.True(await f.Server.Services.GetRequiredService<OperationApprovalStore>().ApproveAsync(approvalId));

        // A commit landed on the risky branch after the person looked.
        var ids = f.RepositoryIds;
        f.Analyze[0] = _ => PlanOf(f.WorkspaceId,
            Repo(ids[0], "alpha-repo0", ahead: 2, prState: "merged", mergedHead: "aaaa"),
            Repo(ids[1], "alpha-repo1", ahead: 0, prState: null),
            Repo(ids[2], "alpha-repo2", ahead: 4, prState: "closed", head: "bbbb"));
        var receipt = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, approvalId, waitMs = 15000 })).Payload;

        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.Empty(f.Executions);
    }

    [Fact]
    public async Task A_client_that_may_not_ask_for_review_gets_no_approval_and_cannot_use_one()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("codex", Local));

        var receipt = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, waitMs = 15000 })).Payload;
        f.Executions.Clear();
        var refused = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, approvalId = "anything" })).Payload;

        Assert.Contains("ask the user to return them in GrayMoon", receipt.GetProperty("summary").GetString());
        Assert.Empty(await f.Server.Services.GetRequiredService<OperationApprovalStore>().ListPendingAsync());
        Assert.Equal("CapabilityRequired", refused.GetProperty("reason").GetString());
        Assert.Empty(f.Executions);
    }

    /// <summary>Requests the review of repo2, the only one that needs it, and returns the approval id.</summary>
    private static async Task<string> RequestedReviewAsync(Fixture f, McpClient client)
    {
        await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, repositoryIds = new[] { f.RepositoryIds[2] }, waitMs = 15000 });
        return Assert.Single(await f.Approvals.ListPendingAsync()).ApprovalId;
    }

    private static Task<CallToolResult> ReturnReviewedAsync(Fixture f, McpClient client, string approvalId, int waitMs = 15000) =>
        Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, repositoryIds = new[] { f.RepositoryIds[2] }, approvalId, waitMs });

    [Theory]
    [InlineData(true, "wait")]
    [InlineData(false, "ask_user")]
    public async Task Only_a_requested_review_gives_the_next_action_wait(bool mayAsk, string nextAction)
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", mayAsk ? MayAskForReview : Local));

        var (status, receipt) = McpResultReader.Read(await Call(client, "gm_return_to_default",
            new { workspaceId = f.WorkspaceId, repositoryIds = new[] { f.RepositoryIds[2] }, waitMs = 15000 }));

        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.Equal(nextAction, receipt.GetProperty("nextAction").GetString());
        Assert.EndsWith($"nextAction={nextAction}", status);
        Assert.Equal(mayAsk ? 1 : 0, (await f.Approvals.ListPendingAsync()).Count);
    }

    [Fact]
    public async Task A_call_with_the_approval_waits_for_the_person_and_then_returns_the_repository()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));
        var approvalId = await RequestedReviewAsync(f, client);

        var call = ReturnReviewedAsync(f, client, approvalId);
        await f.Server.UntilCallWaitsAsync(call);
        Assert.Empty(f.Executions);
        Assert.True(await f.Approvals.ApproveAsync(approvalId));

        Assert.Equal("Succeeded", McpResultReader.Read(await call.WaitAsync(TimeSpan.FromSeconds(30))).Payload.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[2]], Returned(f));
    }

    /// <summary>Regression: the Workspace and the permissions of the client were read before the wait only.</summary>
    [Theory]
    [InlineData("closed", "WorkspaceNotFoundOrInaccessible")]
    [InlineData("reduced", "CapabilityRequired")]
    public async Task What_a_person_takes_away_while_the_call_waits_counts_at_the_start(string change, string reason)
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        var (grant, token) = await f.Server.Grants.CreateAsync("claude", MayAskForReview);
        await using var client = await f.Server.ConnectAsync(token);
        var approvalId = await RequestedReviewAsync(f, client);
        f.Analyses.Clear();

        var call = ReturnReviewedAsync(f, client, approvalId);
        await f.Server.UntilCallWaitsAsync(call);
        if (change == "reduced")
        {
            await f.Server.Grants.SetCapabilitiesAsync(grant.GrantId, Local);
        }
        else
        {
            await using var db = await f.Server.CreateDbAsync();
            await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, false));
        }

        Assert.True(await f.Approvals.ApproveAsync(approvalId));
        var refused = McpResultReader.Read(await call.WaitAsync(TimeSpan.FromSeconds(30))).Payload;

        Assert.Equal(reason, refused.GetProperty("reason").GetString());
        if (change == "reduced")
            Assert.Contains("ask_to_merge_or_remove", refused.GetProperty("message").GetString());
        Assert.Empty(f.Analyses);
        Assert.Empty(f.Executions);
    }

    /// <summary>Regression: the return ran, its receipt was lost with the call, and the repeated call answered ApprovalUsed.</summary>
    [Fact]
    public async Task A_call_dropped_after_the_decision_is_repeated_and_gets_the_receipt_of_the_return()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));
        var approvalId = await RequestedReviewAsync(f, client);
        var returnEnds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.ReturnEnds[0] = returnEnds.Task;

        using var dropped = new CancellationTokenSource();
        var call = client.CallToolAsync("gm_return_to_default",
            new Dictionary<string, object?> { ["workspaceId"] = f.WorkspaceId, ["repositoryIds"] = new[] { f.RepositoryIds[2] }, ["approvalId"] = approvalId, ["waitMs"] = 15000 },
            cancellationToken: dropped.Token).AsTask();
        await f.Server.UntilCallWaitsAsync(call);
        Assert.True(await f.Approvals.ApproveAsync(approvalId));
        for (var i = 0; i < 1200 && Count() == 0; i++)
            await Task.Delay(25);
        Assert.Equal(1, Count());
        await dropped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        returnEnds.SetResult();

        var receipt = McpResultReader.Read(await ReturnReviewedAsync(f, client, approvalId)).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.True(receipt.GetProperty("replayed").GetBoolean());
        Assert.Equal((await f.Approvals.GetAsync(approvalId))!.ConsumedByOperationId!.Value.Value, receipt.GetProperty("operationId").GetString());
        Assert.Equal(1, Count());

        int Count()
        {
            lock (f.Executions)
                return f.Executions.Count;
        }
    }

    [Fact]
    public async Task An_operation_that_ends_before_it_uses_the_approval_leaves_it_for_the_next_call()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));
        var approvalId = await RequestedReviewAsync(f, client);
        Assert.True(await f.Approvals.ApproveAsync(approvalId));

        var readable = f.Analyze[0];
        f.Analyze[0] = _ => PlanOf(f.WorkspaceId) with { AnalysisFailed = true, AnalysisError = "The Worker did not answer." };
        var blocked = McpResultReader.Read(await ReturnReviewedAsync(f, client, approvalId)).Payload;
        Assert.Equal("Blocked", blocked.GetProperty("outcome").GetString());
        Assert.Empty(f.Executions);

        f.Analyze[0] = readable;
        var receipt = McpResultReader.Read(await ReturnReviewedAsync(f, client, approvalId)).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.NotEqual(blocked.GetProperty("operationId").GetString(), receipt.GetProperty("operationId").GetString());
        Assert.False(receipt.TryGetProperty("replayed", out _));
        Assert.Equal([f.RepositoryIds[2]], Returned(f));
    }

    // Decided 2026-12-17: the remote delete does not depend on the push permission. The old code refused an explicit
    // true without it, and with the argument left out kept the remote branches and reported the remote step as skipped.
    [Fact]
    public async Task Without_the_push_permission_safe_remote_branches_go_as_the_dialog_does()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var local = await f.Server.ConnectAsync(await f.Server.GrantAsync("codex", Local));
        var selection = new { workspaceId = f.WorkspaceId, repositoryIds = new[] { f.RepositoryIds[0], f.RepositoryIds[1] } };

        var receipt = McpResultReader.Read(await Call(local, "gm_return_to_default",
            new { selection.workspaceId, selection.repositoryIds, deleteRemoteBranches = true, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1]], Returned(f));
        Assert.All(f.Executions, e => Assert.True(e.Options.DeleteRemoteBranch));
        Assert.DoesNotContain("skipped", receipt.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task An_explicit_false_keeps_the_remote_branches()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var local = await f.Server.ConnectAsync(await f.Server.GrantAsync("codex", Local));

        var receipt = McpResultReader.Read(await Call(local, "gm_return_to_default",
            new { workspaceId = f.WorkspaceId, repositoryIds = new[] { f.RepositoryIds[0], f.RepositoryIds[1] }, deleteRemoteBranches = false, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1]], Returned(f));
        Assert.All(f.Executions, e => Assert.False(e.Options.DeleteRemoteBranch));
        Assert.All(receipt.GetProperty("targets").EnumerateArray(), t => Assert.Contains("remote branch was kept", t.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task A_remote_branch_that_could_hold_work_goes_only_after_the_person_approved_it()
    {
        // repo1 has nothing beyond the default branch, but its remote branch has commits that were never pulled.
        var f = await StartAsync();
        await using var owned = f.Server;
        var ids = f.RepositoryIds;
        f.Analyze[0] = requested => PlanOf(f.WorkspaceId,
            new[] { Repo(ids[1], "alpha-repo1", ahead: 0, prState: null, incoming: 2) }.Where(r => requested.Contains(r.RepositoryId)).ToArray());
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));
        var selection = new { workspaceId = f.WorkspaceId, repositoryIds = new[] { ids[1] } };

        var unapproved = McpResultReader.Read(await Call(client, "gm_return_to_default", new { selection.workspaceId, selection.repositoryIds, waitMs = 15000 })).Payload;
        Assert.Equal("Blocked", unapproved.GetProperty("outcome").GetString());
        Assert.Empty(f.Executions);

        var store = f.Server.Services.GetRequiredService<OperationApprovalStore>();
        var approvalId = Assert.Single(await store.ListPendingAsync()).ApprovalId;
        Assert.Contains("remote branch is deleted too in: alpha-repo1", (await store.GetAsync(approvalId))!.Summary);
        Assert.True(await store.ApproveAsync(approvalId));

        var receipt = McpResultReader.Read(await Call(client, "gm_return_to_default", new { selection.workspaceId, selection.repositoryIds, approvalId, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        // Regression: "Returned 1 repositories".
        Assert.StartsWith("Returned 1 repository to the default branch", receipt.GetProperty("summary").GetString());
        var run = Assert.Single(f.Executions);
        Assert.Equal([ids[1]], run.Ids);
        Assert.True(run.Options.DeleteRemoteBranch);
    }

    [Fact]
    public async Task A_Feature_context_is_refused()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using (var db = await f.Server.CreateDbAsync())
        {
            var now = DateTime.UtcNow;
            var feature = new WorkspaceFeature { WorkspaceId = f.WorkspaceId, Name = "topic", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
            db.WorkspaceFeatures.Add(feature);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext { WorkspaceId = f.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));

            var refused = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, contextId = context.WorkspaceFeatureContextId })).Payload;

            Assert.Equal("NotWorkspace", refused.GetProperty("reason").GetString());
        }

        Assert.Empty(f.Analyses);
        Assert.Empty(f.Executions);
    }

    // ---- the safety rule ----

    [Theory]
    [InlineData(2, "merged", 0, 0, true, null, true)]       // merged pull request, everything pushed
    [InlineData(0, null, 0, 0, true, null, true)]            // nothing beyond the default branch
    [InlineData(2, "merged", 2, 0, false, "aaaa", true)]     // squash merged, head branch auto-deleted and pruned: the tip is what was merged
    [InlineData(3, "closed", 0, 0, true, null, false)]       // closed without a merge: its commits are on no default branch
    [InlineData(3, "open", 0, 0, true, null, false)]
    [InlineData(3, null, 0, 0, true, null, false)]
    [InlineData(2, "merged", 1, 0, true, null, false)]       // commits made after the merge and never pushed
    [InlineData(2, "merged", 3, 0, false, "bbbb", false)]    // merged, but the tip moved on and there is no upstream
    [InlineData(0, null, 0, 2, true, null, false)]           // uncommitted changes
    [InlineData(2, "merged", null, 0, false, null, false)]   // no upstream: the commits may exist only here
    [InlineData(null, null, null, 0, null, null, false)]     // nothing known: never read as zero
    [InlineData(2, "merged", 0, 0, null, null, false)]       // upstream not known
    [InlineData(2, "merged", null, 0, true, null, false)]    // unpushed count not known
    public void Safe_means_no_commit_can_be_lost(int? ahead, string? prState, int? outgoing, int uncommitted, bool? upstream, string? mergedHead, bool safe)
    {
        var entry = McpReturnToDefault.Classify(Repo(1, "r", ahead, prState, outgoing, uncommitted, upstream, mergedHead: mergedHead), deleteRemoteBranches: false, pullRequestRefreshFailed: false);

        Assert.Equal(safe ? McpReturnToDefault.Kind.Safe : McpReturnToDefault.Kind.NeedsReview, entry.Kind);
        Assert.Equal(safe, entry.Risks.Count == 0);
    }

    [Fact]
    public void A_stored_state_that_was_never_counted_needs_review_through_the_real_classifier()
    {
        var dto = new GrayMoon.App.Services.Queries.WorkspaceRepositoryLinkListItemDto(
            WorkspaceRepositoryId: 10, WorkspaceId: 1, RepositoryId: 1, RepositoryName: "repo", CloneUrl: "https://example/repo.git", GitVersion: null,
            BranchName: "topic", CheckedOutTag: null, DefaultBranchName: "main", OutgoingCommits: null, IncomingCommits: null,
            DefaultBranchBehindCommits: null, DefaultBranchAheadCommits: null, BranchHasUpstream: null, SyncStatus: RepoSyncStatus.NeedsSync,
            DependencyLevel: null, Dependencies: null, UnmatchedDeps: null, OutOfDateFileRepos: null, RepositoryType: null, HasNewerTag: null,
            HasSelfFileVersionToken: null, PullRequestState: null, PullRequestNumber: null, PullRequestHtmlUrl: null, PullRequestMergedAt: null,
            PullRequestMergeable: null, PullRequestMergeableState: null, PullRequestChangedFiles: null, Archived: false, UncommittedChangedFileCount: 0,
            VersionHeadCommit: "cccc");

        var plan = GrayMoon.App.Services.Orchestration.WorkspaceSyncHandler.ClassifyRepository(dto);
        var entry = McpReturnToDefault.Classify(plan, deleteRemoteBranches: false, pullRequestRefreshFailed: false);

        // The page's classifier reads the unknown count as 0 and calls the branch safe to discard; the agent's does not.
        Assert.True(plan.CanDiscardLocalBranchSafely);
        Assert.Equal("cccc", plan.HeadCommit);
        Assert.Equal(McpReturnToDefault.Kind.NeedsReview, entry.Kind);
    }

    [Fact]
    public void A_remote_branch_holding_commits_after_the_merge_is_not_deleted_without_review()
    {
        var movedOn = McpReturnToDefault.Classify(Repo(1, "r", 3, "merged", mergedHead: "bbbb"), deleteRemoteBranches: true, pullRequestRefreshFailed: false);
        var atMerge = McpReturnToDefault.Classify(Repo(1, "r", 3, "merged", mergedHead: "aaaa"), deleteRemoteBranches: true, pullRequestRefreshFailed: false);

        Assert.Equal(McpReturnToDefault.Kind.NeedsReview, movedOn.Kind);
        Assert.Equal(McpReturnToDefault.Kind.Safe, atMerge.Kind);
        Assert.True(atMerge.DeleteRemote && atMerge.Force);
    }

    [Fact]
    public void An_unreadable_pull_request_state_never_counts_as_merged()
    {
        var entry = McpReturnToDefault.Classify(Repo(1, "r", 2, "merged"), deleteRemoteBranches: false, pullRequestRefreshFailed: true);

        Assert.Equal(McpReturnToDefault.Kind.NeedsReview, entry.Kind);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, false)]
    [InlineData(null, false)]
    public void A_repository_GitHub_did_not_answer_for_is_safe_only_with_nothing_beyond_the_default_branch(int? ahead, bool safe)
    {
        var unknown = Repo(1, "r", ahead, "merged", mergedHead: "aaaa") with { PullRequestStateUnknown = true, MergedPullRequestHeadSha = null };
        var known = Repo(2, "s", 2, "merged", mergedHead: "aaaa");

        var entries = McpReturnToDefault.Classify(PlanOf(1, unknown, known), deleteRemoteBranches: true);

        Assert.Equal(safe ? McpReturnToDefault.Kind.Safe : McpReturnToDefault.Kind.NeedsReview, entries[0].Kind);
        Assert.False(entries[0].PullRequestMerged);
        Assert.Equal(!safe, entries[0].Force);
        // One silent answer does not make the others unknown.
        Assert.Equal(McpReturnToDefault.Kind.Safe, entries[1].Kind);
    }

    [Fact]
    public void A_remote_branch_with_commits_not_pulled_is_not_deleted_without_review()
    {
        var merged = McpReturnToDefault.Classify(Repo(1, "r", 2, "merged", incoming: 1), deleteRemoteBranches: true, pullRequestRefreshFailed: false);
        var unmerged = McpReturnToDefault.Classify(Repo(1, "r", 0, "open"), deleteRemoteBranches: true, pullRequestRefreshFailed: false);

        Assert.Equal(McpReturnToDefault.Kind.NeedsReview, merged.Kind);
        // Nothing beyond the default branch and every remote commit pulled: nothing to lose, so the remote branch goes.
        Assert.Equal(McpReturnToDefault.Kind.Safe, unmerged.Kind);
        Assert.True(unmerged.DeleteRemote);
    }

    // Decided 2026-12-17: the remote branch goes with the return, as the dialog does. When it holds (or may hold)
    // commits that were not pulled, deleting it could lose work, so the return needs the person's review and the
    // approval covers the remote delete. With deleteRemoteBranches false the remote copy stays and the return is safe.
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public void A_remote_copy_that_could_hold_work_needs_review_unless_it_is_kept(int? incoming)
    {
        var deleted = McpReturnToDefault.Classify(Repo(1, "r", 0, "open", incoming: incoming), deleteRemoteBranches: true, pullRequestRefreshFailed: false);
        var kept = McpReturnToDefault.Classify(Repo(1, "r", 0, "open", incoming: incoming), deleteRemoteBranches: false, pullRequestRefreshFailed: false);

        Assert.Equal(McpReturnToDefault.Kind.NeedsReview, deleted.Kind);
        Assert.True(deleted.DeleteRemote);
        Assert.Equal(McpReturnToDefault.Kind.Safe, kept.Kind);
        Assert.False(kept.DeleteRemote);
    }
}
