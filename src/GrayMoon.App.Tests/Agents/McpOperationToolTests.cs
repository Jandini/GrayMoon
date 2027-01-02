using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// Step D core: the operation path every MCP mutation tool takes, through real HTTP. A request never owns the work, a
/// retry with the same key gets the same operation, a person's stop holds AI work, an agent cancels only its own
/// operations, and a commit needs the commit permission.
/// </summary>
public sealed class McpOperationToolTests
{
    private sealed class GatedGitChanges : IWorkspaceGitChangesOperations
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public List<(string Kind, GitChangeOperationScope Scope, IReadOnlyList<string> Paths, string? Message)> Seen { get; } = [];

        public Task<WorkspaceGitChangesView?> GetAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<WorkspaceGitChangesView?>(null);

        public async Task<GitChangesCommitResult> CommitAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string commitMessage, bool stageAllFirst, CancellationToken cancellationToken)
        {
            await RunAsync("commit", GitChangeOperationScope.Repository, [], commitMessage + (stageAllFirst ? " [stage-all]" : string.Empty));
            return new GitChangesCommitResult { Success = true, CommitSha = "0123456789abcdef0123456789abcdef01234567" };
        }

        public async Task<GitChangesMutationResult> StageAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            await RunAsync("stage", scope, paths, null);
            return new GitChangesMutationResult { Success = true };
        }

        public async Task<GitChangesMutationResult> UnstageAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            await RunAsync("unstage", scope, paths, null);
            return new GitChangesMutationResult { Success = true };
        }

        public Task<GitChangesMutationResult> DiscardAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, IReadOnlyList<string> confirmedPaths, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private async Task RunAsync(string kind, GitChangeOperationScope scope, IReadOnlyList<string> paths, string? message)
        {
            Interlocked.Increment(ref Calls);
            lock (Seen)
                Seen.Add((kind, scope, paths, message));
            Entered.TrySetResult();
            await Release.Task;
        }
    }

    private sealed record Fixture(McpTestServer Server, GatedGitChanges Changes, int WorkspaceId, int ContextId, int RepositoryId) : IAsyncDisposable
    {
        public OperationCoordinator Coordinator => Server.Services.GetRequiredService<OperationCoordinator>();

        public ValueTask DisposeAsync()
        {
            Changes.Release.TrySetResult();
            return Server.DisposeAsync();
        }
    }

    private static async Task<Fixture> StartAsync()
    {
        var changes = new GatedGitChanges();
        var server = await McpTestServer.StartAsync(services => services.AddSingleton<IWorkspaceGitChangesOperations>(changes));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 1);
        await using var db = await server.CreateDbAsync();
        var link = await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceId == workspaceId);
        db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, Path = "src/a.cs",
            WorktreeChange = GitChangeKind.Modified, IsTracked = true,
        });
        await db.SaveChangesAsync();
        return new Fixture(server, changes, workspaceId, contextId, link.RepositoryId);
    }

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments, CancellationToken cancellationToken = default) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)), cancellationToken: cancellationToken).AsTask();

    private static string OperationId(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        return McpResultReader.Read(result).Payload.GetProperty("operationId").GetString()!;
    }

    private static string Reason(CallToolResult result)
    {
        Assert.True(result.IsError);
        return McpResultReader.Read(result).Payload.GetProperty("reason").GetString()!;
    }

    private const McpCapabilities Committer = McpCapabilities.Default | McpCapabilities.Commit;

    private static object Commit(Fixture f, string key = "k1", int waitMs = 0, string message = "Add a") =>
        new { workspaceId = f.WorkspaceId, repositoryId = f.RepositoryId, message, idempotencyKey = key, waitMs };

    [Fact]
    public async Task A_commit_is_admitted_runs_off_the_request_and_settles_into_a_journaled_receipt()
    {
        await using var f = await StartAsync();
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync(capabilities: Committer));

        var accepted = await Call(client, "gm_changes_commit", Commit(f));
        var (status, payload) = McpResultReader.Read(accepted);
        Assert.StartsWith("operationId=", status);
        Assert.Equal("running", payload.GetProperty("state").GetString());
        Assert.Equal("check_operation", payload.GetProperty("nextAction").GetString());
        await f.Changes.Entered.Task;

        f.Changes.Release.SetResult();
        var settled = McpResultReader.Read(await Call(client, "gm_operation", new { operationId = OperationId(accepted), waitMs = 15000 })).Payload;
        Assert.Equal("settled", settled.GetProperty("state").GetString());
        Assert.Equal("Succeeded", settled.GetProperty("outcome").GetString());
        Assert.Equal("none", settled.GetProperty("nextAction").GetString());
        var (kind, _, _, message) = Assert.Single(f.Changes.Seen);
        Assert.Equal(("commit", "Add a [stage-all]"), (kind, message));

        var view = await f.Server.Services.GetRequiredService<OperationJournal>().GetAsync(new OperationId(OperationId(accepted)));
        Assert.Equal(ExecutionState.Settled, view!.State);
        Assert.Equal("changes.commit", view.Intent);
    }

    [Fact]
    public async Task Two_concurrent_calls_with_one_key_start_one_operation_and_another_argument_set_is_refused()
    {
        await using var f = await StartAsync();
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync(capabilities: Committer));

        var results = await Task.WhenAll(Call(client, "gm_changes_commit", Commit(f)), Call(client, "gm_changes_commit", Commit(f)));
        Assert.Equal(OperationId(results[0]), OperationId(results[1]));
        Assert.Contains(results, r => McpResultReader.Read(r).Payload.TryGetProperty("replayed", out _));

        var other = await Call(client, "gm_changes_commit",
            Commit(f, message: "Another"));
        Assert.Equal("IdempotencyKeyReused", Reason(other));

        f.Changes.Release.SetResult();
        await Call(client, "gm_operation", new { operationId = OperationId(results[0]), waitMs = 15000 });
        // After it settled the key is answered from the journal: still the same operation, still one run.
        Assert.Contains("Same request as before", McpResultReader.Text(await Call(client, "gm_changes_commit", Commit(f))));
        Assert.Equal(1, f.Changes.Calls);
    }

    [Fact]
    public async Task A_request_dropped_during_the_wait_leaves_the_operation_running_with_no_cancel()
    {
        await using var f = await StartAsync();
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync(capabilities: Committer));
        using var drop = new CancellationTokenSource();

        var call = Call(client, "gm_changes_commit", Commit(f, waitMs: 15000), drop.Token);
        await f.Changes.Entered.Task;
        drop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        var operation = Assert.Single(f.Coordinator.ListActive(f.WorkspaceId));
        Assert.Null(operation.CancelRequest);
        f.Changes.Release.SetResult();
        var settled = McpResultReader.Read(await Call(client, "gm_operation", new { operationId = operation.Id.Value, waitMs = 15000 })).Payload;
        Assert.Equal("Succeeded", settled.GetProperty("outcome").GetString());
        Assert.False(settled.TryGetProperty("cancel", out _));
        Assert.Equal(1, f.Changes.Calls);
    }

    [Fact]
    public async Task A_person_s_stop_holds_new_AI_work_but_a_retry_of_the_stopped_request_gets_its_receipt()
    {
        await using var f = await StartAsync();
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync(capabilities: Committer));
        var id = OperationId(await Call(client, "gm_changes_commit", Commit(f)));
        await f.Changes.Entered.Task;

        Assert.Equal(CancelResult.Requested, f.Coordinator.RequestCancel(new OperationId(id), OperationActor.Human, "not now"));
        f.Changes.Release.SetResult();

        var retry = McpResultReader.Read(await Call(client, "gm_changes_commit", Commit(f, waitMs: 15000))).Payload;
        Assert.Equal(id, retry.GetProperty("operationId").GetString());
        Assert.Equal("user_ui", retry.GetProperty("cancel").GetProperty("requestedBy").GetString());
        Assert.Equal("ask_user", retry.GetProperty("nextAction").GetString());

        var fresh = await Call(client, "gm_changes_commit", Commit(f, key: "k2"));
        Assert.Equal("UserAbortPending", Reason(fresh));
        Assert.Equal("ask_user", McpResultReader.Read(fresh).Payload.GetProperty("nextAction").GetString());
    }

    [Fact]
    public async Task A_denied_approval_hold_is_reported_as_ApprovalDenied()
    {
        await using var f = await StartAsync();
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync(capabilities: Committer));
        f.Server.Services.GetRequiredService<OperationHoldStore>().Place(
            OperationScope.Context(f.WorkspaceId, new WorkspaceFeatureContextId(f.ContextId)), OperationHoldReason.ApprovalDenied, null, "GrayMoon");

        Assert.Equal("ApprovalDenied", Reason(await Call(client, "gm_changes_commit", Commit(f))));
        Assert.Equal(0, f.Changes.Calls);
    }

    [Fact]
    public async Task An_agent_cancels_its_own_operation_without_a_hold_and_cannot_see_or_cancel_another_grant_s()
    {
        await using var f = await StartAsync();
        await using var owner = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Committer));
        await using var other = await f.Server.ConnectAsync(await f.Server.GrantAsync("codex", Committer));
        var id = OperationId(await Call(owner, "gm_changes_commit", Commit(f)));
        await f.Changes.Entered.Task;

        Assert.Equal("OperationNotFound", Reason(await Call(other, "gm_operation", new { cancel = true, operationId = id })));
        Assert.Equal("OperationNotFound", Reason(await Call(other, "gm_operation", new { operationId = id, waitMs = 0 })));
        Assert.Null(f.Coordinator.Get(new OperationId(id))!.CancelRequest);

        var cancelling = McpResultReader.Read(await Call(owner, "gm_operation", new { cancel = true, operationId = id, waitMs = 0 })).Payload;
        Assert.Equal("cancelling", cancelling.GetProperty("state").GetString());
        Assert.Equal("agent_client", cancelling.GetProperty("cancel").GetProperty("requestedBy").GetString());
        f.Changes.Release.SetResult();
        await Call(owner, "gm_operation", new { operationId = id, waitMs = 15000 });

        Assert.Empty(f.Server.Services.GetRequiredService<OperationHoldStore>().ListActive());
        Assert.NotEqual(true, (await Call(owner, "gm_changes_commit", Commit(f, key: "k2"))).IsError);
    }

    [Fact]
    public async Task A_busy_context_is_refused_with_a_description_of_the_holder_and_no_handle()
    {
        await using var f = await StartAsync();
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync(capabilities: Committer));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var human = f.Coordinator.TryAdmit(
            new OperationRequest(OperationDescriptors.ChangesCommit, OperationScope.Context(f.WorkspaceId, new WorkspaceFeatureContextId(f.ContextId)), OperationActor.Human),
            async (_, _) => { await release.Task; return OperationOutcomeReport.Succeeded(); });
        Assert.True(human.Admitted);

        var refused = await Call(client, "gm_changes_commit", Commit(f));
        Assert.Equal("OperationBusy", Reason(refused));
        var details = McpResultReader.Read(refused).Payload.GetProperty("details");
        Assert.Equal("user_ui", details.GetProperty("startedBy").GetString());
        Assert.DoesNotContain(human.Id!.Value.Value, McpResultReader.Read(refused).Payload.GetRawText());
        release.SetResult();
    }

    [Theory]
    [InlineData("gm_changes_commit")] // locks its context
    [InlineData("gm_workspace_refresh")] // locks the whole Workspace and names the context it works for
    public async Task A_start_in_a_Feature_that_is_being_removed_is_refused_and_leaves_no_operation(string tool)
    {
        await using var f = await StartAsync();
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync(capabilities: Committer));
        Assert.True(f.Coordinator.TryBeginClosing(new WorkspaceFeatureContextId(f.ContextId), f.WorkspaceId, out var closing));

        var refused = await Call(client, tool, tool == "gm_changes_commit"
            ? Commit(f)
            : new { workspaceId = f.WorkspaceId, contextId = f.ContextId, waitMs = 0 });

        Assert.Equal("ContextRemoving", Reason(refused));
        var payload = McpResultReader.Read(refused).Payload;
        Assert.StartsWith("This Feature is being removed.", payload.GetProperty("message").GetString());
        // The list has nothing about a removal that waits, so the agent must not read it as "it is over".
        Assert.Contains("gm_workspace_status with view contexts still shows it as before", payload.GetProperty("message").GetString());
        Assert.Contains("If the removal fails, the Feature stays and can be used again.", payload.GetProperty("message").GetString());
        Assert.Equal("list_contexts", payload.GetProperty("nextAction").GetString());
        Assert.Empty(f.Coordinator.ListActive(f.WorkspaceId));
        Assert.Empty(f.Changes.Seen);

        // The removal failed and its reservation ended: the same call is a new request, not a replay.
        closing.Dispose();
        if (tool == "gm_changes_commit")
            OperationId(await Call(client, tool, Commit(f)));
    }

    [Fact]
    public async Task Commit_needs_the_commit_capability_and_stages_everything_when_nothing_is_staged_as_the_page_offers()
    {
        await using var f = await StartAsync();
        await using var local = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude"));
        Assert.DoesNotContain(await local.ListToolsAsync(), t => t.Name == "gm_changes_commit");

        await using var committer = await f.Server.ConnectAsync(await f.Server.GrantAsync("codex", McpCapabilities.Default | McpCapabilities.Commit));
        f.Changes.Release.SetResult();
        Assert.StartsWith("Committed.", McpResultReader.Text(await Call(committer, "gm_changes_commit",
            new { workspaceId = f.WorkspaceId, repositoryId = f.RepositoryId, message = "Add a", waitMs = 15000 })));
        // Nothing is staged, so the Changes page offers Commit All: the commit stages every change first.
        Assert.Equal(("commit", "Add a [stage-all]"), (f.Changes.Seen[0].Kind, f.Changes.Seen[0].Message));
    }

    [Fact]
    public async Task A_person_widens_a_grant_in_place_and_the_next_call_sees_it()
    {
        await using var f = await StartAsync();
        var (grant, token) = await f.Server.Grants.CreateAsync("claude", McpCapabilities.Default);
        await using var client = await f.Server.ConnectAsync(token);
        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name == "gm_changes_commit");

        Assert.True(await f.Server.Grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Default | McpCapabilities.Commit));
        Assert.Contains(await client.ListToolsAsync(), t => t.Name == "gm_changes_commit");
        await Assert.ThrowsAsync<ArgumentException>(() => f.Server.Grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Commit));

        await f.Server.Grants.RevokeAsync(grant.GrantId);
        Assert.False(await f.Server.Grants.SetCapabilitiesAsync(grant.GrantId, McpCapabilities.Read));
        Assert.All(McpCapabilityPresets.All, p => Assert.True(p.Capabilities.HasFlag(McpCapabilities.Read)));
    }

    [Fact]
    public async Task List_and_target_results_show_only_this_grant_s_operations()
    {
        await using var f = await StartAsync();
        await using var owner = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Committer));
        await using var other = await f.Server.ConnectAsync(await f.Server.GrantAsync("codex", Committer));
        f.Changes.Release.SetResult();
        Assert.StartsWith("Committed.", McpResultReader.Text(await Call(owner, "gm_changes_commit", Commit(f, waitMs: 15000))));

        var list = McpResultReader.Read(await Call(owner, "gm_operation", new { workspaceId = f.WorkspaceId })).Payload;
        var listed = Assert.Single(list.GetProperty("operations").EnumerateArray());
        Assert.Equal("changes.commit", listed.GetProperty("intent").GetString());
        var id = listed.GetProperty("operationId").GetString();
        Assert.Empty(McpResultReader.Read(await Call(other, "gm_operation", new { })).Payload.GetProperty("operations").EnumerateArray());

        var details = McpResultReader.Read(await Call(owner, "gm_operation", new { operationId = id, targets = "all" })).Payload;
        Assert.Equal("Succeeded", Assert.Single(details.GetProperty("targets").EnumerateArray()).GetProperty("status").GetString());
        Assert.Equal(1, details.GetProperty("targetsTotal").GetInt32());
        Assert.Equal("settled", details.GetProperty("state").GetString());
        var problems = McpResultReader.Read(await Call(owner, "gm_operation", new { operationId = id, targets = "problems" })).Payload;
        Assert.Equal(0, problems.GetProperty("targetsTotal").GetInt32());
        Assert.Equal("OperationNotFound", Reason(await Call(other, "gm_operation", new { operationId = id, targets = "all" })));
        Assert.Equal("InvalidArgument", Reason(await Call(owner, "gm_operation", new { cancel = true })));
        Assert.Equal("InvalidArgument", Reason(await Call(owner, "gm_operation", new { operationId = id, unresolvedOnly = true })));
        Assert.Equal("TargetsRequired", Reason(await Call(owner, "gm_operation", new { operationId = id, limit = 5 })));
    }

    [Fact]
    public void The_fingerprint_ignores_the_key_and_the_wait_and_sees_every_other_argument()
    {
        static Dictionary<string, JsonElement> Args(object o) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(o))!;

        var a = McpOperations.Fingerprint("changes.stage", Args(new { workspaceId = 1, paths = new[] { "a" }, idempotencyKey = "x", waitMs = 0 }));
        Assert.Equal(a, McpOperations.Fingerprint("changes.stage", Args(new { waitMs = 900, paths = new[] { "a" }, workspaceId = 1, idempotencyKey = "y" })));
        Assert.NotEqual(a, McpOperations.Fingerprint("changes.stage", Args(new { workspaceId = 1, paths = new[] { "b" } })));
        Assert.NotEqual(a, McpOperations.Fingerprint("changes.unstage", Args(new { workspaceId = 1, paths = new[] { "a" } })));
    }
}
