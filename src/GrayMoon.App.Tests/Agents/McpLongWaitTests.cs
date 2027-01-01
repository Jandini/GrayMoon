using System.Net;
using System.Text.Json;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// The long waits of <c>gm_authorization</c> and <c>gm_operation</c> through real HTTP, and the start of an operation by a
/// client whose access changed since its call came in. The clock moves only by hand, so only what a test does ends a wait.
/// </summary>
public sealed class McpLongWaitTests
{
    private const string Authorization = "gm_authorization";
    private const string Operation = "gm_operation";
    private const string AccessRemoved = "The access of this client was removed or replaced.";
    private const McpCapabilities Everything = McpCapabilities.Default | McpCaller.Elevatable | McpCapabilities.Destructive;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private sealed class Fixture : IAsyncDisposable
    {
        public required McpTestServer Server { get; init; }
        public required McpClient Client { get; init; }
        public required string Token { get; init; }
        public required int GrantId { get; init; }
        public required int WorkspaceId { get; init; }
        public required int ContextId { get; init; }
        public required string AuthorizationId { get; init; }
        public required OperationId OperationId { get; init; }

        /// <summary>Ends the work of the operation.</summary>
        public required TaskCompletionSource Release { get; init; }

        public WorkAuthorizationStore Store => Server.Services.GetRequiredService<WorkAuthorizationStore>();
        public OperationCoordinator Coordinator => Server.Services.GetRequiredService<OperationCoordinator>();

        public (int Access, int Grants, int Store) Subscribers => (
            McpCallWaitTests.SubscribersOf(Server.Access, nameof(McpAccessState.Changed)),
            McpCallWaitTests.SubscribersOf(Server.Grants, nameof(McpGrantStore.Changed)),
            McpCallWaitTests.SubscribersOf(Store, nameof(WorkAuthorizationStore.Changed)));

        public object Arguments(string tool, int? waitMs) => tool == Authorization
            ? new { action = "get", authorizationId = AuthorizationId, waitMs }
            : new { operationId = OperationId.Value, waitMs };

        /// <summary>Asks for the pending authorization, or for the running operation.</summary>
        public Task<CallToolResult> CallAsync(string tool, int? waitMs = McpCallWait.MaxWaitMs, bool withProgress = true) =>
            Call(Client, tool, Arguments(tool, waitMs), withProgress);

        public Task BegunAsync(TimeSpan limit) => McpCallWaitTests.UntilAsync(() => Server.Clock.TimerDelays.Contains(limit));

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            await Client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    /// <summary>A client with a pending authorization and a running operation of its own.</summary>
    private static async Task<Fixture> StartAsync(string clientId = "claude")
    {
        var server = await McpTestServer.StartAsync();
        var (grant, token) = await server.Grants.CreateAsync(clientId, McpCapabilities.Default, maxCapabilities: McpCaller.Elevatable);
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("example");
        var context = new WorkspaceFeatureContextId(contextId);
        var request = await server.Services.GetRequiredService<WorkAuthorizationStore>().RequestAsync(grant.GrantId, workspaceId, context, McpCaller.Elevatable, null, null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admission = server.Services.GetRequiredService<OperationCoordinator>().TryAdmit(
            new OperationRequest(OperationDescriptors.ChangesCommit, OperationScope.Context(workspaceId, context), McpOperations.Actor((await server.Grants.GetActiveAsync(grant.GrantId))!)),
            async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
                return OperationOutcomeReport.Succeeded();
            });
        Assert.True(admission.Admitted);
        await entered.Task.WaitAsync(Deadline);
        return new Fixture
        {
            Server = server, Client = await server.ConnectAsync(token), Token = token, GrantId = grant.GrantId, WorkspaceId = workspaceId, ContextId = contextId,
            AuthorizationId = request.Authorization.AuthorizationId, OperationId = admission.Id!.Value, Release = release,
        };
    }

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments, bool withProgress = false) =>
        client.CallToolAsync(
            tool,
            JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))!.Where(a => a.Value is not null).ToDictionary(),
            withProgress ? new Progress<ProgressNotificationValue>() : null).AsTask();

    private static (string? State, string? Next) StateOf(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        var payload = McpResultReader.Read(result).Payload;
        return (payload.GetProperty("state").GetString(), payload.GetProperty("nextAction").GetString());
    }

    private static (string? Reason, string? Next, string? Message) RefusalOf(CallToolResult result)
    {
        Assert.True(result.IsError);
        var payload = McpResultReader.Read(result).Payload;
        return (payload.GetProperty("reason").GetString(), payload.GetProperty("nextAction").GetString(), payload.GetProperty("message").GetString());
    }

    /// <summary>What the tool says of undecided or unfinished work.</summary>
    private static (string? State, string? Next) StillOpen(string tool) => tool == Authorization ? ("awaiting_approval", "wait") : ("running", "check_operation");

    /// <summary>A person closes the Workspace to agents during the wait: the operation is not shown any more, also when it ended.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_operation_of_a_Workspace_closed_during_the_wait_is_not_shown(bool ends)
    {
        await using var f = await StartAsync();
        var waiting = f.CallAsync(Operation);
        await f.BegunAsync(TimeSpan.FromMinutes(30));
        await using (var db = await f.Server.CreateDbAsync())
            await db.Workspaces.Where(w => w.WorkspaceId == f.WorkspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, false));

        if (ends)
            f.Release.SetResult();
        else
            f.Server.Clock.Advance(TimeSpan.FromMinutes(30));

        Assert.Equal("OperationNotFound", RefusalOf(await waiting.WaitAsync(Deadline)).Reason);
    }

    // ---- waitMs

    [Theory]
    [InlineData(Authorization, null)]
    [InlineData(Authorization, 0)]
    [InlineData(Operation, 0)]
    public async Task A_call_that_asks_for_no_wait_is_answered_at_once(string tool, int? waitMs)
    {
        await using var f = await StartAsync();

        Assert.Equal(StillOpen(tool), StateOf(await f.CallAsync(tool, waitMs).WaitAsync(Deadline)));
    }

    [Theory]
    [InlineData(Operation, null, 5)]
    [InlineData(Operation, 7000, 7)]
    [InlineData(Authorization, 7000, 7)]
    public async Task A_call_waits_as_long_as_it_asks_and_gm_operation_5_seconds_by_default(string tool, int? waitMs, int seconds)
    {
        await using var f = await StartAsync();

        var waiting = f.CallAsync(tool, waitMs);
        await f.BegunAsync(TimeSpan.FromSeconds(seconds));
        Assert.False(waiting.IsCompleted);
        f.Server.Clock.Advance(TimeSpan.FromSeconds(seconds));

        Assert.Equal(StillOpen(tool), StateOf(await waiting.WaitAsync(Deadline)));
    }

    [Theory]
    [InlineData(Operation, "claude", true, 30 * 60)]
    [InlineData(Operation, "cursor", true, 30 * 60)]
    [InlineData(Operation, "codex", true, 280)]
    [InlineData(Operation, "claude", false, 45)]
    [InlineData(Authorization, "codex", true, 280)]
    [InlineData(Authorization, "claude", false, 45)]
    public async Task A_longer_waitMs_ends_at_the_wait_limit_with_the_answer_for_open_work(string tool, string clientId, bool withProgress, int seconds)
    {
        await using var f = await StartAsync(clientId);

        var waiting = f.CallAsync(tool, McpCallWait.MaxWaitMs, withProgress);
        await f.BegunAsync(TimeSpan.FromSeconds(seconds));
        Assert.False(waiting.IsCompleted);
        f.Server.Clock.Advance(TimeSpan.FromSeconds(seconds));

        Assert.Equal(StillOpen(tool), StateOf(await waiting.WaitAsync(Deadline)));
        // The request itself ends after 30 minutes, the longest wait.
        Assert.Equal(seconds < 30 * 60 ? WorkAuthorizationState.Pending : WorkAuthorizationState.Expired, (await f.Store.GetAsync(f.AuthorizationId))!.State);
        Assert.Null(f.Coordinator.Get(f.OperationId)!.CancelRequest);
    }

    [Theory]
    [InlineData(Authorization)]
    [InlineData(Operation)]
    public async Task The_largest_waitMs_is_1800000(string tool)
    {
        await using var f = await StartAsync();
        object Unknown(int waitMs) => tool == Authorization
            ? new { action = "get", authorizationId = "wa_unknown", waitMs }
            : new { operationId = "unknown", waitMs };

        Assert.EndsWith("NotFound", RefusalOf(await Call(f.Client, tool, Unknown(1_800_000))).Reason);
        await Assert.ThrowsAsync<McpProtocolException>(() => Call(f.Client, tool, Unknown(1_800_001)));
        await Assert.ThrowsAsync<McpProtocolException>(() => Call(f.Client, tool, Unknown(-1)));
    }

    [Fact]
    public async Task A_wait_for_a_request_ends_when_the_request_expires()
    {
        await using var f = await StartAsync();
        f.Server.Clock.Advance(TimeSpan.FromMinutes(10));

        var waiting = f.CallAsync(Authorization);
        await f.BegunAsync(TimeSpan.FromMinutes(20));
        f.Server.Clock.Advance(TimeSpan.FromMinutes(20));

        Assert.Equal(("expired", "ask_user"), StateOf(await waiting.WaitAsync(Deadline)));
    }

    // ---- the decision and the end of the operation

    [Theory]
    [InlineData(true, "approved", "none")]
    [InlineData(false, "denied", "ask_user")]
    public async Task The_decision_ends_a_long_wait_directly(bool approve, string state, string next)
    {
        await using var f = await StartAsync();
        var before = f.Subscribers;
        var waiting = f.CallAsync(Authorization);
        await f.BegunAsync(TimeSpan.FromMinutes(30));
        Assert.Equal((before.Access + 1, before.Grants + 1, before.Store + 1), f.Subscribers);

        Assert.True(approve ? await f.Store.ApproveAsync(f.AuthorizationId, TimeSpan.FromHours(1)) : await f.Store.DenyAsync(f.AuthorizationId));

        Assert.Equal((state, next), StateOf(await waiting.WaitAsync(Deadline)));
        Assert.Equal(before, f.Subscribers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_end_of_the_operation_ends_a_long_wait_directly(bool cancel)
    {
        await using var f = await StartAsync();
        var before = f.Subscribers;
        var waiting = cancel
            ? Call(f.Client, Operation, new { operationId = f.OperationId.Value, cancel, waitMs = McpCallWait.MaxWaitMs }, withProgress: true)
            : f.CallAsync(Operation);
        await f.BegunAsync(TimeSpan.FromMinutes(30));
        Assert.False(waiting.IsCompleted);

        f.Release.SetResult();

        Assert.Equal("settled", StateOf(await waiting.WaitAsync(Deadline)).State);
        Assert.Equal(before, f.Subscribers);
    }

    // ---- the call is dropped, GrayMoon closes

    /// <summary>
    /// A client drops a call by closing its connection, with a session (<c>initialize</c>) and without one, or says so in a
    /// message of its session.
    /// </summary>
    [Theory]
    [InlineData(Authorization, McpRawCalls.Newest, false)]
    [InlineData(Authorization, "2025-11-25", false)]
    [InlineData(Authorization, "2025-11-25", true)]
    [InlineData(Operation, McpRawCalls.Newest, false)]
    [InlineData(Operation, "2025-11-25", false)]
    [InlineData(Operation, "2025-11-25", true)]
    public async Task A_dropped_call_ends_its_wait_and_the_request_and_the_operation_stay(string tool, string protocol, bool byMessage)
    {
        await using var f = await StartAsync();
        var before = f.Subscribers;
        using var http = f.Server.CreateHttpClient();
        using var deadline = new CancellationTokenSource(Deadline);
        var session = await McpRawCalls.InitializeAsync(f.Server, http, f.Token, protocol);
        using var request = McpRawCalls.ToolCall(f.Server, f.Token, protocol, session, tool, f.Arguments(tool, McpCallWait.MaxWaitMs));
        using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await f.BegunAsync(TimeSpan.FromMinutes(30));
            Assert.NotEqual(before, f.Subscribers);
            if (byMessage)
            {
                using var cancelled = McpRawCalls.Cancelled(f.Server, f.Token, protocol, session!);
                using var accepted = await http.SendAsync(cancelled, deadline.Token);
                Assert.True(accepted.IsSuccessStatusCode, $"{accepted.StatusCode}");
                await McpCallWaitTests.UntilAsync(() => f.Subscribers == before);
            }
        }

        await McpCallWaitTests.UntilAsync(() => f.Subscribers == before && !f.Server.Clock.TimerDelays.Contains(TimeSpan.FromMinutes(30)));

        var operation = f.Coordinator.Get(f.OperationId)!;
        Assert.Equal((ExecutionState.Running, null), (operation.State, operation.CancelRequest));
        Assert.True(await f.Store.ApproveAsync(f.AuthorizationId, TimeSpan.FromHours(1)));
    }

    [Theory]
    [InlineData(Authorization)]
    [InlineData(Operation)]
    public async Task A_long_wait_ends_at_once_when_GrayMoon_closes(string tool)
    {
        await using var f = await StartAsync();
        var before = f.Subscribers;
        var waiting = f.CallAsync(tool);
        await f.BegunAsync(TimeSpan.FromMinutes(30));

        f.Server.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        Assert.Equal(StillOpen(tool), StateOf(await waiting.WaitAsync(Deadline)));
        Assert.Equal(before, f.Subscribers);
    }

    // ---- a person takes the access away

    /// <summary>
    /// Revoking and replacing the grant also end its pending authorization in the same moment: the answer is still that the
    /// access is gone, not that the request was revoked.
    /// </summary>
    [Theory]
    [InlineData(Authorization)]
    [InlineData(Operation)]
    public async Task A_revoked_grant_ends_the_long_wait_with_the_reason(string tool)
    {
        await using var f = await StartAsync();

        await AssertRefusedAsync(f, tool, async () => Assert.True(await f.Server.Grants.RevokeAsync(f.GrantId)), AccessRemoved);

        Assert.Equal(WorkAuthorizationState.Revoked, (await f.Store.GetAsync(f.AuthorizationId))!.State);
    }

    [Theory]
    [InlineData(Authorization)]
    [InlineData(Operation)]
    public async Task A_replaced_grant_ends_the_long_wait_with_the_reason(string tool)
    {
        await using var f = await StartAsync();

        await AssertRefusedAsync(f, tool, () => f.Server.Grants.CreateAsync("claude", McpCapabilities.Default), AccessRemoved);

        Assert.Equal(WorkAuthorizationState.Revoked, (await f.Store.GetAsync(f.AuthorizationId))!.State);
    }

    [Theory]
    [InlineData(Authorization)]
    [InlineData(Operation)]
    public async Task Switching_AI_access_off_ends_the_long_wait_with_the_reason(string tool)
    {
        await using var f = await StartAsync();

        await AssertRefusedAsync(f, tool, () => f.Server.Access.SetEnabledAsync(false), "A person switched off AI access.");

        Assert.Equal(WorkAuthorizationState.Pending, (await f.Store.GetAsync(f.AuthorizationId))!.State);
    }

    private static async Task AssertRefusedAsync(Fixture f, string tool, Func<Task> change, string message)
    {
        var before = f.Subscribers;
        var waiting = f.CallAsync(tool);
        await f.BegunAsync(TimeSpan.FromMinutes(30));

        await change();

        Assert.Equal(("CapabilityRequired", "ask_user", message), RefusalOf(await waiting.WaitAsync(Deadline)));
        Assert.Equal(before, f.Subscribers);
        // The operation is the person's to stop: losing the access does not cancel it.
        Assert.Null(f.Coordinator.Get(f.OperationId)!.CancelRequest);
    }

    [Fact]
    public async Task A_grant_reduced_below_its_request_answers_that_the_request_was_revoked()
    {
        await using var f = await StartAsync();
        var waiting = f.CallAsync(Authorization);
        await f.BegunAsync(TimeSpan.FromMinutes(30));

        Assert.True(await f.Server.Grants.SetCeilingAsync(f.GrantId, null));

        Assert.Equal(("revoked", "ask_user"), StateOf(await waiting.WaitAsync(Deadline)));
    }

    // ---- the start of an operation reads the grant again

    /// <summary>A start as a tool makes it after a wait: with the grant the call came with.</summary>
    private sealed class Starter(McpTestServer server, int workspaceId, int contextId, McpCaller caller)
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CallToolResult> StartAsync(McpCapabilities needed, bool ownApproval = false, TimeSpan? timeLeft = null) =>
            server.Services.GetRequiredService<McpOperations>().StartAsync(
                new McpOperationStart(caller, OperationDescriptors.ChangesCommit, OperationScope.Structural(workspaceId), null, "fingerprint",
                    TimeSpan.FromSeconds(15), server.Clock.GetUtcNow() + (timeLeft ?? TimeSpan.FromMinutes(1)), contextId, needed, ownApproval),
                async (_, _) =>
                {
                    Interlocked.Increment(ref _runs);
                    await Release.Task;
                    return OperationOutcomeReport.Succeeded();
                },
                CancellationToken.None);

        public async Task AssertNothingStartedAsync()
        {
            Assert.Equal(0, Runs);
            Assert.Empty(server.Services.GetRequiredService<OperationCoordinator>().ListActive(workspaceId));
            await using var db = await server.CreateDbAsync();
            Assert.Empty(await db.OperationReceipts.ToListAsync());
        }
    }

    /// <summary>A client that may do the same everywhere, so its access depends on no context.</summary>
    private static async Task<(Starter Starter, int GrantId)> StarterAsync(McpTestServer server)
    {
        var (grant, _) = await server.Grants.CreateAsync("claude", Everything);
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("example");
        var caller = (await server.Grants.GetActiveAsync(grant.GrantId))!;
        Assert.False(caller.DependsOnContext);
        // The work ends at once: a start that is not refused then fails the test by its answer, not by hanging.
        var starter = new Starter(server, workspaceId, contextId, caller);
        starter.Release.SetResult();
        return (starter, grant.GrantId);
    }

    /// <summary>Regression: the grant the call came with was believed for a client that may do the same everywhere.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_start_with_a_grant_that_is_gone_starts_nothing(bool replaced, bool ownApproval)
    {
        await using var server = await McpTestServer.StartAsync();
        var (starter, grantId) = await StarterAsync(server);
        if (replaced)
            await server.Grants.CreateAsync("claude", Everything);
        else
            Assert.True(await server.Grants.RevokeAsync(grantId));

        var refusal = RefusalOf(await starter.StartAsync(McpMergeNeeds, ownApproval).WaitAsync(Deadline));

        Assert.Equal(("CapabilityRequired", "ask_user", AccessRemoved), refusal);
        await starter.AssertNothingStartedAsync();
    }

    private const McpCapabilities McpMergeNeeds = McpCaller.Elevatable | McpCapabilities.Destructive;

    /// <summary>Regression, as above. The refusal names what is missing now, not what the call lacked when it came.</summary>
    [Theory]
    [InlineData(McpCapabilities.Default | McpCaller.Elevatable, "CapabilityRequired", McpCapabilities.Destructive)]
    [InlineData(McpCapabilities.Read, "CapabilityRequired", McpMergeNeeds)]
    [InlineData(McpCapabilities.Default | McpCapabilities.CommitInFeatures | McpCapabilities.RemotePush | McpCapabilities.Destructive, "AuthorizationRequired", McpCapabilities.Commit)]
    public async Task A_start_with_a_reduced_grant_starts_nothing_and_names_what_is_missing_now(McpCapabilities reduced, string reason, McpCapabilities missing)
    {
        await using var server = await McpTestServer.StartAsync();
        var (starter, grantId) = await StarterAsync(server);
        Assert.True(await server.Grants.SetCapabilitiesAsync(grantId, reduced));

        var result = await starter.StartAsync(McpMergeNeeds).WaitAsync(Deadline);

        var refusal = RefusalOf(result);
        Assert.Equal((reason, "ask_user"), (refusal.Reason, refusal.Next));
        var names = McpCapabilityPresets.NamesOf(missing);
        Assert.Equal(names, McpResultReader.Read(result).Payload.GetProperty("details").GetProperty("missing").EnumerateArray().Select(m => m.GetString()));
        Assert.Contains(string.Join(", ", names), refusal.Message);
        await starter.AssertNothingStartedAsync();
    }

    [Fact]
    public async Task A_start_with_an_unchanged_grant_does_its_work()
    {
        await using var server = await McpTestServer.StartAsync();
        var (starter, _) = await StarterAsync(server);

        Assert.Equal(("settled", "none"), StateOf(await starter.StartAsync(McpMergeNeeds).WaitAsync(Deadline)));
        Assert.Equal(1, starter.Runs);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    [InlineData(-60)]
    public async Task The_wait_for_a_started_operation_gets_only_the_time_the_call_has_left(int secondsLeft)
    {
        await using var server = await McpTestServer.StartAsync();
        var (grant, _) = await server.Grants.CreateAsync("claude", Everything);
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("example");
        var starter = new Starter(server, workspaceId, contextId, (await server.Grants.GetActiveAsync(grant.GrantId))!);
        try
        {
            var waiting = starter.StartAsync(McpMergeNeeds, timeLeft: TimeSpan.FromSeconds(secondsLeft));
            if (secondsLeft > 0)
            {
                await McpCallWaitTests.UntilAsync(() => starter.Runs == 1 && server.Clock.TimerDelays.Contains(TimeSpan.FromSeconds(secondsLeft)));
                server.Clock.Advance(TimeSpan.FromSeconds(secondsLeft));
            }

            Assert.Equal(("running", "check_operation"), StateOf(await waiting.WaitAsync(Deadline)));
        }
        finally
        {
            starter.Release.SetResult();
        }
    }
}
