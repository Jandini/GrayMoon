using System.Collections.Concurrent;
using System.Reflection;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Infra;

/// <summary>
/// Admission over the hierarchical lock, the three-part state, cancel ownership, join, listing and waiting.
/// Work is gated with TaskCompletionSource and time is a ManualClock; nothing waits on real time.
/// </summary>
public sealed class OperationCoordinatorTests
{
    private const int WorkspaceId = 4;
    private static readonly WorkspaceFeatureContextId ContextA = new(11);
    private static readonly WorkspaceFeatureContextId ContextB = new(12);
    private static readonly OperationDescriptor Commit = new("changes.commit", OperationRisk.Local, Structural: false, "Committing...");
    private static readonly OperationDescriptor CreateFeature = new("feature.create", OperationRisk.Local, Structural: true, "Creating...");

    private static TaskCompletionSource Latch() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static (WorkspaceOperationRunner Runner, OperationCoordinator Coordinator, ManualClock Clock) Create()
    {
        var clock = new ManualClock();
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance, clock);
        return (runner, new OperationCoordinator(runner, clock, NullLogger<OperationCoordinator>.Instance), clock);
    }

    private static OperationRequest Request(OperationDescriptor descriptor, OperationScope scope, OperationActor? actor = null) =>
        new(descriptor, scope, actor ?? OperationActor.Human);

    private static Func<IOperationContext, CancellationToken, Task<OperationOutcomeReport>> Blocked(TaskCompletionSource release, OperationOutcomeReport? report = null) =>
        async (_, _) =>
        {
            await release.Task;
            return report ?? OperationOutcomeReport.Succeeded();
        };

    [Fact]
    public async Task Two_contexts_run_the_same_intent_at_once_and_structural_waits_for_neither()
    {
        var (_, coordinator, _) = Create();
        var release = Latch();

        var a = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA)), Blocked(release));
        var b = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextB)), Blocked(release));
        var structural = coordinator.TryAdmit(Request(CreateFeature, OperationScope.Structural(WorkspaceId)), Blocked(release));
        var sameContext = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA)), Blocked(release));

        Assert.True(a.Admitted);
        Assert.True(b.Admitted);
        Assert.Equal(AdmissionRefusal.Busy, structural.Refusal);
        Assert.Equal(AdmissionRefusal.Busy, sameContext.Refusal);
        Assert.Equal(a.Id, sameContext.Holder!.Id);
        Assert.Equal(2, coordinator.ListActive(WorkspaceId).Count);

        release.SetResult();
        await coordinator.WaitAsync(a.Id!.Value, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);
        await coordinator.WaitAsync(b.Id!.Value, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);
        Assert.Empty(coordinator.ListActive(WorkspaceId));
    }

    [Fact]
    public async Task A_context_start_is_refused_while_a_structural_operation_runs()
    {
        var (_, coordinator, _) = Create();
        var release = Latch();
        var structural = coordinator.TryAdmit(Request(CreateFeature, OperationScope.Structural(WorkspaceId)), Blocked(release));

        var context = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA)), Blocked(release));

        Assert.Equal(AdmissionRefusal.Busy, context.Refusal);
        Assert.Equal(structural.Id, context.Holder!.Id);
        release.SetResult();
        Assert.Equal(ExecutionState.Settled, (await coordinator.WaitAsync(structural.Id!.Value, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None))!.State);
    }

    [Fact]
    public async Task Cancel_during_work_keeps_the_lock_until_the_work_returns_and_the_outcome_is_what_the_work_reported()
    {
        var (runner, coordinator, _) = Create();
        var entered = Latch();
        var cleanup = Latch();
        var admitted = coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA)),
            async (op, ct) =>
            {
                entered.SetResult();
                op.ReportTarget(new OperationTargetResult("repo-a", OperationOutcomeStatus.Succeeded));
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    await cleanup.Task;
                }

                return OperationOutcomeReport.Succeeded();
            });
        await entered.Task;
        var id = admitted.Id!.Value;

        Assert.Equal(CancelResult.Requested, coordinator.RequestCancel(id, OperationActor.Human, "stop"));
        Assert.Equal(CancelResult.AlreadyRequested, coordinator.RequestCancel(id, OperationActor.Human, "again"));
        Assert.Equal(ExecutionState.Cancelling, coordinator.Get(id)!.State);
        Assert.True(runner.IsContextBusy(ContextA));
        Assert.False(coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA)), Blocked(Latch())).Admitted);

        cleanup.SetResult();
        var settled = await coordinator.WaitAsync(id, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);

        // One target had changed before the cancel landed, so the run is Partial, not Cancelled.
        Assert.Equal(OperationOutcomeStatus.Partial, settled!.Outcome);
        Assert.Equal("stop", settled.CancelRequest!.Reason);
        Assert.False(runner.IsContextBusy(ContextA));
    }

    [Theory]
    [InlineData(OperationOutcomeStatus.Failed, BackgroundJobState.Faulted)]
    [InlineData(OperationOutcomeStatus.NoOp, BackgroundJobState.Completed)]
    [InlineData(OperationOutcomeStatus.Partial, BackgroundJobState.Completed)]
    public async Task A_reported_outcome_settles_the_operation_and_projects_onto_the_page_state(OperationOutcomeStatus reported, BackgroundJobState projected)
    {
        var (runner, coordinator, _) = Create();
        var release = Latch();
        var admitted = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA)), Blocked(release, new OperationOutcomeReport(reported, "done")));
        var operation = runner.GetRunningForContext(ContextA)!;

        release.SetResult();
        await operation.WhenCompleted;

        Assert.Equal(reported, coordinator.Get(admitted.Id!.Value)!.Outcome);
        Assert.False(coordinator.Get(admitted.Id!.Value)!.Unclassified);
        Assert.Equal(projected, operation.State);
    }

    [Fact]
    public async Task A_cancellation_nobody_asked_for_is_a_failure_not_an_abort()
    {
        var (_, coordinator, _) = Create();
        var id = coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA)),
            (_, _) => Task.FromException<OperationOutcomeReport>(new OperationCanceledException("internal timeout"))).Id!.Value;

        var settled = await coordinator.WaitAsync(id, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Failed, settled!.Outcome);
        Assert.Null(settled.CancelRequest);
        Assert.Empty(coordinator.ListActive(WorkspaceId));
    }

    [Fact]
    public async Task A_grant_cancels_only_its_own_operation_and_a_human_may_cancel_any()
    {
        var (_, coordinator, _) = Create();
        var release = Latch();
        var grantOne = OperationActor.McpGrant(1, "claude");
        var grantTwo = OperationActor.McpGrant(2, "codex");
        var byGrant = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA), grantOne), Blocked(release)).Id!.Value;
        var byHuman = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextB)), Blocked(release)).Id!.Value;

        Assert.Equal(CancelResult.NotAllowed, coordinator.RequestCancel(byGrant, grantTwo, null));
        Assert.Equal(CancelResult.NotAllowed, coordinator.RequestCancel(byHuman, grantOne, null));
        Assert.Equal(CancelResult.NotAllowed, coordinator.RequestCancel(byHuman, OperationActor.Rest, null));
        Assert.Null(coordinator.Get(byGrant)!.CancelRequest);
        Assert.Null(coordinator.Get(byHuman)!.CancelRequest);

        Assert.Equal(CancelResult.Requested, coordinator.RequestCancel(byGrant, grantOne with { Label = "claude 2" }, null));
        Assert.Equal(CancelResult.Requested, coordinator.RequestCancel(byHuman, OperationActor.Human, null));
        Assert.Equal(CancelResult.NotFound, coordinator.RequestCancel(OperationId.New(), OperationActor.Human, null));

        release.SetResult();
        await coordinator.WaitAsync(byGrant, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);
        await coordinator.WaitAsync(byHuman, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);
        Assert.Equal(CancelResult.AlreadySettled, coordinator.RequestCancel(byHuman, OperationActor.Human, null));
    }

    [Fact]
    public async Task A_waiter_whose_token_is_cancelled_leaves_the_operation_running()
    {
        var (_, coordinator, _) = Create();
        var release = Latch();
        var id = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA)), Blocked(release)).Id!.Value;
        using var waitCts = new CancellationTokenSource();

        var wait = coordinator.WaitAsync(id, coordinator.Get(id)!.Sequence, TimeSpan.FromHours(1), waitCts.Token);
        waitCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(ExecutionState.Running, coordinator.Get(id)!.State);
        Assert.Null(coordinator.Get(id)!.CancelRequest);
        release.SetResult();
    }

    [Fact]
    public async Task A_wait_returns_on_progress_or_when_its_time_is_up_on_the_clock()
    {
        var (_, coordinator, clock) = Create();
        var release = Latch();
        var entered = Latch();
        var progress = Latch();
        var id = coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA)),
            async (op, _) =>
            {
                entered.SetResult();
                await progress.Task;
                op.ReportProgress("Half way");
                await release.Task;
                return OperationOutcomeReport.Succeeded();
            }).Id!.Value;
        await entered.Task;
        var start = coordinator.Get(id)!.Sequence;

        var timedOut = coordinator.WaitAsync(id, start, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.False(timedOut.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(start, (await timedOut)!.Sequence);

        var onProgress = coordinator.WaitAsync(id, start, TimeSpan.FromSeconds(10), CancellationToken.None);
        progress.SetResult();
        var snapshot = await onProgress;
        Assert.Equal("Half way", snapshot!.Progress);
        Assert.True(snapshot.Sequence > start);

        release.SetResult();
        var settled = await coordinator.WaitAsync(id, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);
        Assert.Equal(ExecutionState.Settled, settled!.State);
        Assert.Equal(ExecutionState.Settled, coordinator.Get(id)!.State);
    }

    [Fact]
    public async Task Closing_the_tab_that_started_an_operation_leaves_it_running_and_another_tab_can_see_and_cancel_it()
    {
        var (runner, coordinator, _) = Create();
        var entered = Latch();
        var stopped = Latch();
        var tabA = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        var key = WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId);
        var started = tabA.StartJob(key, "Pushing...", async (_, ct) =>
        {
            entered.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                await stopped.Task;
            }
        });
        await entered.Task;
        Assert.True(started.WasStarted);

        tabA.Dispose();
        var operation = runner.GetRunning(WorkspaceId)!;
        Assert.Equal(ExecutionState.Running, operation.ExecutionState);

        using var tabB = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        var seen = tabB.GetJob(key)!;
        Assert.True(seen.WasStarted, "A viewer that attached to a running operation is not a refused start.");
        seen.Abort();
        Assert.True(seen.IsCancelling);
        stopped.SetResult();
        await operation.WhenCompleted;
        Assert.Equal(BackgroundJobState.Aborted, operation.State);
    }

    [Fact]
    public async Task Git_Changes_commits_in_two_contexts_run_at_once_and_each_page_overlay_finds_its_job_by_the_page_path()
    {
        var (runner, coordinator, _) = Create();
        var release = Latch();
        var enteredA = Latch();
        var enteredB = Latch();
        var keyA = WorkspaceJobKeys.ContextPageKey(new Uri("http://127.0.0.1/workspaces/4/changes?context=11"));
        var keyB = WorkspaceJobKeys.ContextPageKey(new Uri("http://127.0.0.1/workspaces/4/changes?context=12"));
        using var tabA = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        using var tabB = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);

        var a = tabA.StartWorkspaceJob(keyA, "Committing...", OperationDescriptors.ChangesCommit, OperationScope.Context(WorkspaceId, ContextA), async (_, _) =>
        {
            enteredA.SetResult();
            await release.Task;
        });
        var b = tabB.StartWorkspaceJob(keyB, "Committing...", OperationDescriptors.ChangesCommit, OperationScope.Context(WorkspaceId, ContextB), async (_, _) =>
        {
            enteredB.SetResult();
            await release.Task;
        });
        await Task.WhenAll(enteredA.Task, enteredB.Task);

        Assert.True(a.WasStarted);
        Assert.True(b.WasStarted);
        Assert.True(runner.IsContextBusy(ContextA));
        Assert.True(runner.IsContextBusy(ContextB));
        Assert.Equal("/workspaces/4/changes?context=11", keyA);
        Assert.Equal(BackgroundJobState.Running, tabA.GetJob(keyA)!.State);
        Assert.Equal(BackgroundJobState.Running, tabB.GetJob(keyB)!.State);
        Assert.False(tabA.IsBusyFor("/workspaces/4/other", OperationScope.Context(WorkspaceId, new WorkspaceFeatureContextId(13))));
        Assert.True(tabA.IsBusyFor("/workspaces/4/other", OperationScope.Structural(WorkspaceId)));

        using var tabC = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        var structural = tabC.StartJob(WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), "Pushing...", (_, _) => Task.CompletedTask);
        Assert.False(structural.WasStarted);

        release.SetResult();
        await Task.WhenAll(runner.ListActive(WorkspaceId).Select(o => o.WhenCompleted));
    }

    [Fact]
    public async Task An_idle_tab_on_another_context_neither_shows_nor_can_abort_a_running_Git_Changes_job()
    {
        var (runner, coordinator, _) = Create();
        var entered = Latch();
        var release = Latch();
        var keyA = WorkspaceJobKeys.ContextPageKey(new Uri("http://127.0.0.1/workspaces/4/changes?context=11"));
        var keyB = WorkspaceJobKeys.ContextPageKey(new Uri("http://127.0.0.1/workspaces/4/changes?context=12"));
        var specialKey = WorkspaceJobKeys.ContextPageKey(new Uri("http://127.0.0.1/workspaces/4/changes"));
        using var tabA = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        using var tabB = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        tabA.StartWorkspaceJob(keyA, "Committing...", OperationDescriptors.ChangesCommit, OperationScope.Context(WorkspaceId, ContextA), async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task;

        // What BackgroundJobOverlay does in tab B: the ?context= key, then the bare path.
        Assert.Null(tabB.GetJob(keyB));
        Assert.Null(tabB.GetJob(specialKey));
        Assert.False(tabB.IsBusyFor(keyB, OperationScope.Context(WorkspaceId, ContextB)));
        // A tab on context A, even one that did not start it, sees it.
        using var tabA2 = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        Assert.Equal(BackgroundJobState.Running, tabA2.GetJob(keyA)!.State);
        Assert.Equal(ExecutionState.Running, runner.GetRunningForContext(ContextA)!.ExecutionState);

        var completed = runner.GetRunningForContext(ContextA)!.WhenCompleted; // once it ended, it is not found any more
        release.SetResult();
        await completed;
    }

    [Fact]
    public async Task A_Feature_tab_neither_shows_nor_can_abort_the_special_Workspace_s_Git_Changes_job()
    {
        var (runner, coordinator, _) = Create();
        var entered = Latch();
        var release = Latch();
        var specialUri = new Uri("http://127.0.0.1/workspaces/4/changes");
        using var specialTab = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        using var featureTab = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        specialTab.StartWorkspaceJob(WorkspaceJobKeys.ContextPageKey(specialUri), "Committing...", OperationDescriptors.ChangesCommit,
            OperationScope.Context(WorkspaceId, ContextA), async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
            });
        await entered.Task;

        // The overlay of a tab on ?context=12 must not pick up the special context's job through the bare path.
        Assert.Null(featureTab.FindOverlayJob(new Uri("http://127.0.0.1/workspaces/4/changes?context=12")));
        // A tab on the special Workspace still sees it.
        using var specialTab2 = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        Assert.Equal(BackgroundJobState.Running, specialTab2.FindOverlayJob(specialUri)!.State);

        var completed = runner.GetRunningForContext(ContextA)!.WhenCompleted; // once it ended, it is not found any more
        release.SetResult();
        await completed;
    }

    [Fact]
    public async Task A_Feature_tab_still_shows_a_structural_job_of_its_page()
    {
        var (runner, coordinator, _) = Create();
        var entered = Latch();
        var release = Latch();
        using var tab = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        using var featureTab = new BackgroundJobService(coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance);
        tab.StartWorkspaceJob("/workspaces/4/changes", "Refreshing...", OperationDescriptors.PageJob("Refreshing..."),
            OperationScope.Structural(WorkspaceId), async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
            });
        await entered.Task;

        Assert.Equal(BackgroundJobState.Running, featureTab.FindOverlayJob(new Uri("http://127.0.0.1/workspaces/4/changes?context=12"))!.State);

        release.SetResult();
        await runner.GetRunning(WorkspaceId)!.WhenCompleted;
    }

    [Fact]
    public async Task A_facade_start_inside_a_covering_operation_joins_it_and_does_not_deadlock()
    {
        var (runner, coordinator, _) = Create();
        IWorkspaceOperationLock port = coordinator;
        WorkspaceOperation? outer = null;
        IWorkspaceLockedOperation? inner = null;
        var facadeRan = false;

        var admitted = coordinator.TryAdmit(
            Request(CreateFeature, OperationScope.Structural(WorkspaceId)),
            async (op, _) =>
            {
                outer = (WorkspaceOperation)op;
                // What a facade does: take the lock itself, then wait for its own start to complete.
                Assert.True(port.TryStartStructural(WorkspaceId, "enable-workspace-repository", "/workspaces/4", "Enabling...", (phase, ct) =>
                {
                    facadeRan = true;
                    phase.ReportProgress("Inside the phase");
                    return Task.CompletedTask;
                }, out inner));
                await inner!.WhenCompleted;
                return OperationOutcomeReport.Succeeded();
            });

        var settled = await coordinator.WaitAsync(admitted.Id!.Value, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);

        Assert.True(facadeRan);
        Assert.Equal(OperationOutcomeStatus.Succeeded, settled!.Outcome);
        Assert.Equal("Inside the phase", settled.Progress);
        Assert.Equal(outer!.CancellationToken, inner!.CancellationToken);
        Assert.False(runner.IsBusy(WorkspaceId));
    }

    [Fact]
    public async Task A_facade_asking_for_more_than_the_running_operation_covers_is_refused_and_never_runs()
    {
        var (_, coordinator, _) = Create();
        IWorkspaceOperationLock port = coordinator;
        bool? started = null;
        var facadeRan = false;

        var admitted = coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA)),
            (_, _) =>
            {
                started = port.TryStartStructural(WorkspaceId, "create-feature", "/workspaces/4", "Creating...", (_, _) =>
                {
                    facadeRan = true;
                    return Task.CompletedTask;
                }, out _);
                return Task.FromResult(OperationOutcomeReport.Succeeded());
            });
        await coordinator.WaitAsync(admitted.Id!.Value, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);

        Assert.False(started);
        Assert.False(facadeRan);
    }

    [Fact]
    public async Task A_facade_start_outside_any_operation_is_admitted_for_a_human_and_a_settled_ambient_is_not_joined()
    {
        var (runner, coordinator, _) = Create();
        IWorkspaceOperationLock port = coordinator;
        var leftRunning = Latch();
        Task? background = null;

        var first = coordinator.TryAdmit(Request(CreateFeature, OperationScope.Structural(WorkspaceId)), (_, _) =>
        {
            // Work the operation starts and leaves running, like Create Feature's version stage.
            background = Task.Run(async () =>
            {
                await leftRunning.Task;
                port.TryStartStructural(WorkspaceId, "late", "/workspaces/4", "Late...", (_, _) => Task.CompletedTask, out var late);
                await late.WhenCompleted;
                return late;
            });
            return Task.FromResult(OperationOutcomeReport.Succeeded());
        });
        await coordinator.WaitAsync(first.Id!.Value, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);

        leftRunning.SetResult();
        var lateOperation = await (Task<IWorkspaceLockedOperation>)background!;

        var own = Assert.IsType<WorkspaceOperation>(lateOperation);
        Assert.NotEqual(first.Id, own.Id);
        Assert.Equal(OperationOrigin.Ui, own.Actor.Origin);
        Assert.False(runner.IsBusy(WorkspaceId));
    }

    /// <summary>
    /// Regression: settling took the operation out of the active ones before it was kept as a settled one. Its lock was
    /// already released, so a reader in between was told the operation does not exist, and an MCP call that waited for it
    /// answered with the running receipt, without an outcome. The reader here runs at exactly that moment.
    /// </summary>
    [Fact]
    public async Task An_operation_stays_known_while_it_moves_from_active_to_settled()
    {
        var (runner, coordinator, _) = Create();
        var release = Latch();
        var id = coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA)), Blocked(release)).Id!.Value;
        var operation = runner.GetRunningForContext(ContextA)!;
        OperationSnapshot? read = null;
        Task<OperationSnapshot?>? wait = null;
        var moment = new BeforeFirstUse(() =>
        {
            read = coordinator.Get(id);
            wait = coordinator.WaitAsync(id, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);
        });
        typeof(OperationCoordinator).GetField("_settled", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(coordinator, new ConcurrentDictionary<OperationId, WorkspaceOperation>(moment));

        release.SetResult();
        await operation.WhenCompleted;

        Assert.NotNull(wait);
        Assert.Equal(OperationOutcomeStatus.Succeeded, read?.Outcome);
        Assert.Equal(OperationOutcomeStatus.Succeeded, (await wait)?.Outcome);
        Assert.Equal(OperationOutcomeStatus.Succeeded, coordinator.Get(id)?.Outcome);
        Assert.Empty(coordinator.ListAllActive());
    }

    /// <summary>Runs an action when a dictionary first looks at a key, which is before it adds that key.</summary>
    private sealed class BeforeFirstUse(Action action) : IEqualityComparer<OperationId>
    {
        private int _used;

        public bool Equals(OperationId x, OperationId y) => x == y;

        public int GetHashCode(OperationId id)
        {
            if (Interlocked.Exchange(ref _used, 1) == 0)
                action();
            return id.GetHashCode();
        }
    }
}
