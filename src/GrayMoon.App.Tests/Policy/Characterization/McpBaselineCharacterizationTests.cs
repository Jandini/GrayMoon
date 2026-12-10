using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Security;
using GrayMoon.Application.Features;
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

    // Phase 2.2: Abort must become "cancellation requested", and Aborted only a settled fact.
    [Fact]
    public async Task Abort_reports_Aborted_while_the_work_still_runs_and_holds_the_lock()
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

        ((WorkspaceOperation)operation).Abort();

        Assert.Equal(BackgroundJobState.Aborted, ((WorkspaceOperation)operation).State);
        Assert.False(operation.WhenCompleted.IsCompleted);
        Assert.True(runner.IsContextBusy(context));

        cleanupMayFinish.SetResult();
        await operation.WhenCompleted;
        Assert.False(runner.IsContextBusy(context));
    }

    // Phase 2.2: the outcome must come from what the work did, not from the abort click.
    [Fact]
    public async Task Work_that_finishes_despite_an_abort_is_still_recorded_as_Aborted()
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
        Assert.Equal(BackgroundJobState.Aborted, ((WorkspaceOperation)operation).State);
    }

    // Phase 1.3 / 2.1: the lifecycle has no place for a business outcome, so a failed or partial result that
    // does not throw ends as Completed.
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
    }

    // Phase 1.2: every running operation of a workspace must be listable.
    [Fact]
    public async Task GetRunning_shows_one_operation_when_two_contexts_run()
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

        release.SetResult();
        await Task.WhenAll(first.WhenCompleted, second.WhenCompleted);
    }

    // Phase 1.2 / 2.2: a refused start must not hand the refused caller the other caller's operation to abort.
    [Fact]
    public async Task A_refused_start_returns_the_running_operation_and_the_refused_caller_can_abort_it()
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

        var started = runner.TryStartContext(
            context, WorkspaceId, "second", WorkspaceJobKeys.ContextOverlayKey(WorkspaceId, 1), "Second...",
            (_, _) => Task.CompletedTask,
            out var handedToSecondCaller);

        Assert.False(started);
        Assert.Same(first, handedToSecondCaller);

        ((WorkspaceOperation)handedToSecondCaller).Abort();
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

    // Phase 3.1: /mcp is neither a REST path nor a hub path, so only the Host header is checked for it today.
    // A page on another site that reaches a loopback host passes with its Origin unchecked.
    [Fact]
    public async Task A_post_to_mcp_with_a_foreign_origin_passes_the_request_security_middleware()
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
        Assert.True(reachedNext);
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
