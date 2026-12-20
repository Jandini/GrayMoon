using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Security;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Policy.Characterization;

/// <summary>
/// MCP phase 0: what the code does today at the seams the MCP work changes. Every test here passes on the
/// baseline and records a behaviour that a later phase replaces; when that phase lands, the test is rewritten
/// to assert the new rule (it must not be deleted without a successor). See docs/mcp/phase-0 in the workspace
/// repository.
/// </summary>
public sealed class McpBaselineCharacterizationTests
{
    private const int WorkspaceId = 9;

    // Inverted in step B (contract 8.3): Abort is a cancel request. The operation shows Cancelling, still projects
    // Running and keeps its lock until the work returns; Aborted is only a settled fact.
    [Fact]
    public async Task Abort_is_a_cancel_request_and_the_operation_holds_its_lock_until_the_work_returns()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        var entered = NewLatch();
        var cleanupMayFinish = NewLatch();
        var context = new WorkspaceFeatureContextId(1);

        Assert.True(runner.TryStartContext(
            context, WorkspaceId, "push", WorkspaceJobKeys.ContextOverlayKey(WorkspaceId, 1), "Pushing...",
            async (_, ct) =>
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    // Cleanup that outlives the cancellation request, like a git process that is still exiting.
                    await cleanupMayFinish.Task;
                }
            },
            out var operation));
        await entered.Task;

        var concrete = (WorkspaceOperation)operation;
        concrete.Abort();

        Assert.Equal(BackgroundJobState.Running, concrete.State);
        Assert.Equal(ExecutionState.Cancelling, concrete.ExecutionState);
        Assert.Equal(OperationOrigin.Ui, concrete.CancelRequest!.Actor.Origin);
        Assert.False(operation.WhenCompleted.IsCompleted);
        Assert.True(runner.IsContextBusy(context));

        cleanupMayFinish.SetResult();
        await operation.WhenCompleted;
        Assert.False(runner.IsContextBusy(context));
        Assert.Equal(BackgroundJobState.Aborted, concrete.State);
        Assert.Equal(OperationOutcomeStatus.Cancelled, concrete.Outcome);
    }

    // Inverted in step B (contract 8.3): the outcome comes from what the work did, not from the abort click; the
    // cancel request is kept beside it.
    [Fact]
    public async Task Work_that_finishes_despite_an_abort_is_Completed_with_the_cancel_request_recorded()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        var entered = NewLatch();
        var finish = NewLatch();
        var sideEffectDone = false;

        Assert.True(runner.TryStartContext(
            new WorkspaceFeatureContextId(1), WorkspaceId, "push", WorkspaceJobKeys.ContextOverlayKey(WorkspaceId, 1), "Pushing...",
            async (_, _) =>
            {
                entered.SetResult();
                // A step that cannot be cancelled once started, like a push the remote already accepted.
                await finish.Task;
                sideEffectDone = true;
            },
            out var operation));
        await entered.Task;

        ((WorkspaceOperation)operation).Abort();
        finish.SetResult();
        await operation.WhenCompleted;

        Assert.True(sideEffectDone);
        var concrete = (WorkspaceOperation)operation;
        Assert.Equal(BackgroundJobState.Completed, concrete.State);
        Assert.Equal(OperationOutcomeStatus.Succeeded, concrete.Outcome);
        Assert.NotNull(concrete.CancelRequest);
    }

    // Still true for a legacy delegate that returns only a Task (contract 8.3): it is Completed and flagged
    // unclassified, so the callers still to migrate can be counted. Work that reports an outcome is settled from it
    // (OperationCoordinatorTests).
    [Fact]
    public async Task Work_that_returns_normally_is_Completed_whatever_it_achieved()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        var businessResultSucceeded = true;

        Assert.True(runner.TryStartContext(
            new WorkspaceFeatureContextId(1), WorkspaceId, "push", WorkspaceJobKeys.ContextOverlayKey(WorkspaceId, 1), "Pushing...",
            (_, _) =>
            {
                businessResultSucceeded = false;
                return Task.CompletedTask;
            },
            out var operation));
        await operation.WhenCompleted;

        Assert.False(businessResultSucceeded);
        Assert.Equal(BackgroundJobState.Completed, ((WorkspaceOperation)operation).State);
        Assert.True(((WorkspaceOperation)operation).ToSnapshot().Unclassified);
    }

    // Inverted in step B (contract 8.4): every running operation of a Workspace is listable. GetRunning stays a
    // one-operation projection for its old callers.
    [Fact]
    public async Task ListActive_shows_every_operation_when_two_contexts_run()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        var release = NewLatch();
        var first = StartBlockedContext(runner, 1, release);
        var second = StartBlockedContext(runner, 2, release);

        var shown = runner.GetRunning(WorkspaceId);

        Assert.NotNull(shown);
        Assert.Contains(shown, new[] { first, second });
        Assert.NotSame(first, second);
        Assert.NotNull(runner.GetRunningForContext(new WorkspaceFeatureContextId(1)));
        Assert.NotNull(runner.GetRunningForContext(new WorkspaceFeatureContextId(2)));
        var listed = TestCoordinator.Over(runner).ListActive(WorkspaceId);
        Assert.Equal(2, listed.Count);
        Assert.Equal(
            new[] { ((WorkspaceOperation)first).Id.Value, ((WorkspaceOperation)second).Id.Value }.Order(StringComparer.Ordinal),
            listed.Select(s => s.Id.Value).Order(StringComparer.Ordinal));

        release.SetResult();
        await Task.WhenAll(first.WhenCompleted, second.WhenCompleted);
    }

    // Inverted in step B (contract 8.4): a refused start gets a snapshot of the holder and nothing that can cancel it,
    // through the coordinator and through a page's refused job handle.
    [Fact]
    public async Task A_refused_start_gets_only_a_snapshot_and_cannot_abort_the_running_operation()
    {
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        var entered = NewLatch();
        var observedCancel = NewLatch();
        var context = new WorkspaceFeatureContextId(1);

        Assert.True(runner.TryStartContext(
            context, WorkspaceId, "first", WorkspaceJobKeys.ContextOverlayKey(WorkspaceId, 1), "First...",
            async (_, ct) =>
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    observedCancel.SetResult();
                    throw;
                }
            },
            out var first));
        await entered.Task;

        var coordinator = TestCoordinator.Over(runner);
        var refusal = coordinator.TryAdmit(
            new OperationRequest(
                OperationDescriptors.PageJob("Second...") with { Structural = false },
                OperationScope.Context(WorkspaceId, context),
                OperationActor.Human),
            (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded()));

        Assert.False(refusal.Admitted);
        Assert.Equal(AdmissionRefusal.Busy, refusal.Refusal);
        Assert.Equal(((WorkspaceOperation)first).Id, refusal.Holder!.Id);

        using var tab = new BackgroundJobService(coordinator, new GrayMoon.App.Services.Ui.ToastService(), NullLogger<BackgroundJobService>.Instance);
        var refusedHandle = tab.StartJob(WorkspaceJobKeys.ContextOverlayKey(WorkspaceId, 1), "Second...", (_, _) => Task.CompletedTask);
        Assert.False(refusedHandle.WasStarted);
        refusedHandle.Abort();

        Assert.False(observedCancel.Task.IsCompleted);
        Assert.Null(((WorkspaceOperation)first).CancelRequest);
        Assert.Equal(ExecutionState.Running, ((WorkspaceOperation)first).ExecutionState);

        // A human viewer of the running operation (not a refused start) may still cancel it.
        coordinator.RequestCancel(((WorkspaceOperation)first).Id, OperationActor.Human, null);
        await observedCancel.Task;
        await first.WhenCompleted;
    }

    // Phase 3.5: an explicit empty selection must mean nothing, not everything.
    [Fact]
    public async Task An_empty_repository_id_restriction_returns_every_repository()
    {
        await using var ctx = await ListQueryTestContext.CreateAsync();
        var all = await ctx.RepositoryQuery.CountAsync(new RepositoryListFilter(null, null));

        var withEmptyRestriction = await ctx.RepositoryQuery.CountAsync(new RepositoryListFilter(null, Array.Empty<int>()));

        Assert.True(all > 0);
        Assert.Equal(all, withEmptyRestriction);
    }

    // Phase 3.5: a search term with a field the catalog does not know must be rejected, not treated as a match.
    [Fact]
    public async Task A_search_term_with_an_unknown_field_matches_every_repository()
    {
        await using var ctx = await ListQueryTestContext.CreateAsync();
        var all = await ctx.RepositoryQuery.CountAsync(new RepositoryListFilter(null, null));

        var withUnknownField = await ctx.RepositoryQuery.CountAsync(new RepositoryListFilter("nosuchfield:zzzzzz", null));

        Assert.Equal(all, withUnknownField);
    }

    // Phase 3.1 (inverted in step A): /mcp used to be neither a REST path nor a hub path, so only the Host header
    // was checked and a page on another site that reached a loopback host passed with its Origin unchecked. Any
    // Origin on /mcp is now refused before the request reaches the MCP gate.
    [Fact]
    public async Task A_post_to_mcp_with_a_foreign_origin_is_refused_by_the_request_security_middleware()
    {
        var reachedNext = false;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AllowedHosts"] = null })
            .Build();
        var middleware = new RequestSecurityMiddleware(
            _ =>
            {
                reachedNext = true;
                return Task.CompletedTask;
            },
            Options.Create(new SecurityOptions()),
            configuration,
            NullLogger<RequestSecurityMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Method = "POST";
        context.Request.Host = new HostString("localhost:8384");
        context.Request.Headers.Origin = "http://attacker.example.com";

        await middleware.InvokeAsync(context);

        Assert.False(RequestSecurityMiddleware.IsRestPath("/mcp"));
        Assert.False(reachedNext);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    private static TaskCompletionSource NewLatch() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static IWorkspaceLockedOperation StartBlockedContext(WorkspaceOperationRunner runner, int contextId, TaskCompletionSource release)
    {
        Assert.True(runner.TryStartContext(
            new WorkspaceFeatureContextId(contextId), WorkspaceId, "push", WorkspaceJobKeys.ContextOverlayKey(WorkspaceId, contextId), "Pushing...",
            async (_, _) => await release.Task,
            out var operation));
        return operation;
    }
}
