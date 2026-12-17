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

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// gm_return_to_default_plan and gm_return_to_default: a repository where no commit can be lost (merged pull request,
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
        List<IReadOnlyList<int>> Analyses);

    /// <summary>
    /// Three repositories on <c>topic</c> and one on <c>main</c>: repo0 has a merged pull request (safe), repo1 has nothing
    /// beyond the default branch (safe), repo2 has commits and a pull request closed without a merge (needs review).
    /// </summary>
    private static async Task<Fixture> StartAsync()
    {
        var executions = new List<(IReadOnlyList<int>, ReturnToDefaultOptions)>();
        var analyses = new List<IReadOnlyList<int>>();
        var analyze = new Func<IReadOnlyList<int>, ReturnToDefaultPlan>[1];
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
                return Task.FromResult(OperationResult.Ok());
            },
        });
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
        return new Fixture(server, workspaceId, contextId, ids, analyze, executions, analyses);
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
        Assert.All(f.Executions, e => Assert.False(e.Options.DeleteRemoteBranch || e.Options.CloseOpenPullRequest));
        // Force only for the merged pull request; the branch with nothing beyond the default branch is deleted without it.
        Assert.Equal([f.RepositoryIds[0]], f.Executions.Single(e => e.Options.AllowForceDeleteLocalBranch).Ids);
        Assert.Equal([f.RepositoryIds[1]], f.Executions.Single(e => !e.Options.AllowForceDeleteLocalBranch).Ids);
        var blocked = receipt.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("status").GetString() == "Blocked");
        Assert.Equal("alpha-repo2", blocked.GetProperty("target").GetString());
        Assert.Contains("closed without a merge", blocked.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_plan_requests_a_review_of_only_the_risky_repositories_and_the_approval_returns_them()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));

        var (status, plan) = McpResultReader.Read(await Call(client, "gm_return_to_default_plan", new { workspaceId = f.WorkspaceId, branch = "topic" }));
        Assert.Contains("state=awaiting_approval", status);
        Assert.Empty(f.Executions);
        var statuses = plan.GetProperty("payload").GetProperty("repositories").EnumerateArray()
            .ToDictionary(r => r.GetProperty("name").GetString()!, r => r.GetProperty("status").GetString());
        Assert.Equal("safe", statuses["alpha-repo0"]);
        Assert.Equal("safe", statuses["alpha-repo1"]);
        Assert.Equal("needs_review", statuses["alpha-repo2"]);
        var approvalId = plan.GetProperty("approvalId").GetString()!;

        var pending = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, branch = "topic", approvalId })).Payload;
        Assert.Equal("ApprovalPending", pending.GetProperty("reason").GetString());
        Assert.Empty(f.Executions);

        Assert.True(await f.Server.Services.GetRequiredService<OperationApprovalStore>().ApproveAsync(approvalId));
        var receipt = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, branch = "topic", approvalId, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1], f.RepositoryIds[2]], Returned(f));
        Assert.Contains(f.RepositoryIds[2], f.Executions.Single(e => e.Options.AllowForceDeleteLocalBranch).Ids);
    }

    [Fact]
    public async Task A_change_since_the_review_returns_nothing_not_even_the_safe_repositories()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", MayAskForReview));
        var approvalId = McpResultReader.Read(await Call(client, "gm_return_to_default_plan", new { workspaceId = f.WorkspaceId })).Payload.GetProperty("approvalId").GetString()!;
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

        var (status, plan) = McpResultReader.Read(await Call(client, "gm_return_to_default_plan", new { workspaceId = f.WorkspaceId }));
        var refused = McpResultReader.Read(await Call(client, "gm_return_to_default", new { workspaceId = f.WorkspaceId, approvalId = "anything" })).Payload;

        Assert.DoesNotContain("awaiting_approval", status);
        Assert.False(plan.TryGetProperty("approvalId", out _));
        Assert.Equal("CapabilityRequired", refused.GetProperty("reason").GetString());
        Assert.Empty(f.Executions);
    }

    [Fact]
    public async Task Remote_branches_need_the_push_permission_and_go_only_for_a_merged_pull_request()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var local = await f.Server.ConnectAsync(await f.Server.GrantAsync("codex", Local));
        await using var push = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Local | McpCapabilities.RemotePush));

        var refused = McpResultReader.Read(await Call(local, "gm_return_to_default", new { workspaceId = f.WorkspaceId, deleteRemoteBranches = true })).Payload;
        Assert.Equal("CapabilityRequired", refused.GetProperty("reason").GetString());
        Assert.Empty(f.Executions);

        var receipt = McpResultReader.Read(await Call(push, "gm_return_to_default",
            new { workspaceId = f.WorkspaceId, repositoryIds = new[] { f.RepositoryIds[0], f.RepositoryIds[1] }, deleteRemoteBranches = true, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[0]], f.Executions.Single(e => e.Options.DeleteRemoteBranch).Ids);
        Assert.Equal([f.RepositoryIds[1]], f.Executions.Single(e => !e.Options.DeleteRemoteBranch).Ids);
    }

    // MCP parity (2026-12-17): the Return to Default dialog ticks "delete remote branches"; MCP kept them unless asked.
    [Fact]
    public async Task By_default_the_remote_branch_of_a_merged_pull_request_goes_as_the_dialog_does()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var push = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Local | McpCapabilities.RemotePush));

        var receipt = McpResultReader.Read(await Call(push, "gm_return_to_default",
            new { workspaceId = f.WorkspaceId, repositoryIds = new[] { f.RepositoryIds[0], f.RepositoryIds[1] }, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[0]], f.Executions.Single(e => e.Options.DeleteRemoteBranch).Ids);
        // Nothing beyond the default branch and no merged pull request: returned, its remote branch kept without review.
        Assert.Equal([f.RepositoryIds[1]], f.Executions.Single(e => !e.Options.DeleteRemoteBranch).Ids);
        Assert.DoesNotContain("skipped", receipt.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task Without_the_push_permission_the_local_part_runs_and_the_remote_step_is_reported_as_skipped()
    {
        var f = await StartAsync();
        await using var owned = f.Server;
        await using var local = await f.Server.ConnectAsync(await f.Server.GrantAsync("codex", Local));
        var selection = new { workspaceId = f.WorkspaceId, repositoryIds = new[] { f.RepositoryIds[0], f.RepositoryIds[1] } };

        var plan = McpResultReader.Read(await Call(local, "gm_return_to_default_plan", selection)).Payload;
        Assert.Contains("remote step was skipped", plan.GetProperty("payload").GetProperty("remoteStep").GetString());

        var receipt = McpResultReader.Read(await Call(local, "gm_return_to_default",
            new { selection.workspaceId, selection.repositoryIds, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1]], Returned(f));
        Assert.All(f.Executions, e => Assert.False(e.Options.DeleteRemoteBranch));
        Assert.Contains("remote step was skipped", receipt.GetProperty("summary").GetString());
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

    [Fact]
    public void A_remote_branch_with_commits_not_pulled_is_not_deleted_without_review()
    {
        var merged = McpReturnToDefault.Classify(Repo(1, "r", 2, "merged", incoming: 1), deleteRemoteBranches: true, pullRequestRefreshFailed: false);
        var unmerged = McpReturnToDefault.Classify(Repo(1, "r", 0, "open"), deleteRemoteBranches: true, pullRequestRefreshFailed: false);

        Assert.Equal(McpReturnToDefault.Kind.NeedsReview, merged.Kind);
        Assert.Equal(McpReturnToDefault.Kind.Safe, unmerged.Kind);
        Assert.False(unmerged.DeleteRemote);
    }

    // With remote deletion on by default, what an unmerged branch's remote copy holds must not turn a safe local return
    // into one that needs review: without review that copy is kept anyway.
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public void The_remote_copy_of_an_unmerged_branch_is_kept_and_never_makes_a_safe_return_need_review(int? incoming)
    {
        var entry = McpReturnToDefault.Classify(Repo(1, "r", 0, "open", incoming: incoming), deleteRemoteBranches: true, pullRequestRefreshFailed: false);

        Assert.Equal(McpReturnToDefault.Kind.Safe, entry.Kind);
        Assert.False(entry.DeleteRemote);
    }
}
