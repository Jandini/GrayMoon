using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Merging;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// Remove Feature reserves its context when it is confirmed, waits for the work that runs there, and only then removes
/// anything. It used to take no lock and wait for nothing, so the Worker cut off a commit, a pull or an undo that was
/// running in the Feature. The real queue, coordinator, facade and removal run here over a real EF Core model; only the
/// Worker is replaced. Work is gated with TaskCompletionSource, nothing sleeps.
/// </summary>
public sealed class RemoveFeatureWaitsForRunningWorkTests
{
    private const string FeatureName = "feat-waits";
    private const string RemovingText = "This Feature is being removed.";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly OperationDescriptor Commit = OperationDescriptors.ChangesCommit;
    private static readonly OperationDescriptor Pull = new("test.pull", OperationRisk.Local, Structural: true, "Pulling...");

    // ---- It waits ----

    [Fact]
    public async Task The_removal_starts_only_after_the_operation_of_the_Feature_has_settled()
    {
        await using var s = await Scenario.CreateAsync();
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));

        await s.ConfirmRemovalAsync();
        await s.AssertWaitsAsync("Committing");

        work.Release.SetResult();
        Assert.True((await s.CompletedAsync()).Result.Success);
        Assert.True(s.SettledBeforeRemoval(work.Id));
    }

    [Fact]
    public async Task The_removal_starts_only_after_the_structural_operation_of_the_Workspace_has_settled()
    {
        await using var s = await Scenario.CreateAsync();
        var work = s.Start(Pull, OperationScope.Structural(s.WorkspaceId));

        await s.ConfirmRemovalAsync();
        await s.AssertWaitsAsync("Pulling");

        work.Release.SetResult();
        Assert.True((await s.CompletedAsync()).Result.Success);
        Assert.True(s.SettledBeforeRemoval(work.Id));
    }

    [Theory]
    [InlineData("discard", "Undoing changes")]
    [InlineData("stage", "Staging")]
    [InlineData("unstage", "Unstaging")]
    [InlineData("commit", "Committing")]
    public async Task The_removal_starts_only_after_a_file_click_in_flight_has_ended(string kind, string waitsFor)
    {
        await using var s = await Scenario.CreateAsync();
        s.Worker.Gate = Latch();
        var click = s.FileClickAsync(kind, s.Feature);
        await s.Worker.Entered.Task.WaitAsync(Patience);

        await s.ConfirmRemovalAsync();
        await s.AssertWaitsAsync(waitsFor);

        s.Worker.Gate.SetResult();
        Assert.Null(await click.WaitAsync(Patience));
        Assert.True((await s.CompletedAsync()).Result.Success);
    }

    [Fact]
    public async Task The_removal_waits_for_everything_that_ran_when_it_was_confirmed()
    {
        await using var s = await Scenario.CreateAsync();
        s.Worker.Gate = Latch();
        var click = s.FileClickAsync("stage", s.Feature);
        await s.Worker.Entered.Task.WaitAsync(Patience);
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));

        await s.ConfirmRemovalAsync();
        await s.AssertWaitsAsync("Committing, Staging");

        work.Release.SetResult();
        // The reason is what it still waits for, not what has ended.
        await s.AssertWaitsNowForAsync("Staging");

        s.Worker.Gate.SetResult();
        Assert.Null(await click.WaitAsync(Patience));
        Assert.True((await s.CompletedAsync()).Result.Success);
    }

    [Fact]
    public async Task The_removal_waits_for_a_file_change_that_the_running_work_began_after_the_confirmation()
    {
        // The change outlives the operation that began it, so waiting for the operation is not enough.
        await using var s = await Scenario.CreateAsync();
        s.Worker.Gate = Latch();
        var confirmed = Latch();
        Task<string?>? click = null;
        var admitted = s.Coordinator.TryAdmit(
            new OperationRequest(Commit, OperationScope.Context(s.WorkspaceId, s.Feature), OperationActor.Human),
            async (_, _) =>
            {
                await confirmed.Task;
                click = s.FileClickAsync("stage", s.Feature);
                await s.Worker.Entered.Task;
                return OperationOutcomeReport.Succeeded();
            });
        await s.ConfirmRemovalAsync();
        await s.AssertWaitsAsync("Committing");
        confirmed.SetResult();

        await s.SettledAsync(admitted.Id!.Value);
        await s.AssertWaitsNowForAsync("Staging");

        s.Worker.Gate.SetResult();
        Assert.Null(await click!.WaitAsync(Patience));
        Assert.True((await s.CompletedAsync()).Result.Success);
    }

    [Theory]
    [InlineData("runner")]
    [InlineData("coordinator")]
    public async Task A_listener_that_throws_keeps_neither_the_operation_nor_the_removal_from_ending(string listener)
    {
        // A component of a closed tab can still be told, and throws.
        await using var s = await Scenario.CreateAsync();
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));
        var told = 0;
        if (listener == "runner")
        {
            s.Coordinator.Runner.Changed += () => throw new ObjectDisposedException("a closed tab");
            s.Coordinator.Runner.Changed += () => Interlocked.Increment(ref told);
        }
        else
        {
            s.Coordinator.Changed += _ => throw new ObjectDisposedException("a closed tab");
            s.Coordinator.Changed += _ => Interlocked.Increment(ref told);
        }

        await s.ConfirmRemovalAsync();
        work.Release.SetResult();

        Assert.True((await s.CompletedAsync()).Result.Success);
        Assert.True(told > 0);
    }

    [Fact]
    public async Task A_listener_that_throws_does_not_fail_the_work_that_reports_or_the_click_that_starts_it()
    {
        await using var s = await Scenario.CreateAsync();
        s.Coordinator.Runner.Changed += () => throw new ObjectDisposedException("a closed tab");

        var admitted = s.Coordinator.TryAdmit(
            new OperationRequest(Commit, OperationScope.Context(s.WorkspaceId, s.Feature), OperationActor.Human),
            (op, _) =>
            {
                op.ReportProgress(new OperationProgress("Committing 1 of 2..."));
                return Task.FromResult(OperationOutcomeReport.Succeeded("both"));
            });

        var settled = await s.SettledAsync(admitted.Id!.Value);
        Assert.Equal((OperationOutcomeStatus.Succeeded, "both"), (settled.Outcome, settled.OutcomeMessage));
    }

    // ---- Nothing new starts in the Feature ----

    [Fact]
    public async Task Work_of_the_Workspace_that_began_after_the_confirmation_cannot_step_into_the_Feature()
    {
        // The start named no Feature, so it was admitted; its inner step is what reaches the Feature.
        await using var s = await Scenario.CreateAsync();
        await s.ConfirmAndHoldRemovalAsync();
        string? file = null;
        var phaseStarted = true;
        var admitted = s.Coordinator.TryAdmit(
            new OperationRequest(Pull, OperationScope.Structural(s.WorkspaceId), OperationActor.Human),
            async (_, _) =>
            {
                file = await s.FileClickAsync("commit", s.Feature);
                phaseStarted = ((IWorkspaceOperationLock)s.Coordinator).TryStartContext(
                    s.Feature, s.WorkspaceId, "test.phase", "overlay", "Pulling...", (_, _) => Task.CompletedTask, out _);
                return OperationOutcomeReport.Succeeded();
            });

        await s.SettledAsync(admitted.Id!.Value);
        Assert.Equal(RemovingText, file);
        Assert.False(phaseStarted);
        Assert.Equal(0, s.Worker.Calls);
    }

    [Fact]
    public async Task The_operation_that_asked_for_the_removal_cannot_change_the_Feature_while_it_is_deleted()
    {
        await using var s = await Scenario.CreateAsync();
        string? file = null;
        var admitted = s.Coordinator.TryAdmit(
            new OperationRequest(Commit, OperationScope.Context(s.WorkspaceId, s.Feature), OperationActor.McpGrant(1, "Example agent")),
            async (_, _) =>
            {
                await s.ConfirmAndHoldRemovalAsync();
                file = await s.FileClickAsync("stage", s.Feature);
                return OperationOutcomeReport.Succeeded();
            });

        await s.SettledAsync(admitted.Id!.Value);
        Assert.Equal(RemovingText, file);
        Assert.Equal(0, s.Worker.Calls);
    }

    [Fact]
    public async Task A_start_in_the_Feature_after_the_removal_was_confirmed_is_refused_as_ContextRemoving()
    {
        await using var s = await Scenario.CreateAsync();
        var work = s.Start(Pull, OperationScope.Structural(s.WorkspaceId));
        await s.ConfirmRemovalAsync();

        // While it waits, also with the Workspace busy: the reason is the removal, not the holder.
        s.AssertRefusedAsRemoving(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)));

        // And while it runs.
        s.Refresh.LetRunFinish = Latch();
        work.Release.SetResult();
        await s.Refresh.RunStarted.Task.WaitAsync(Patience);
        s.AssertRefusedAsRemoving(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)));

        s.Refresh.LetRunFinish.SetResult();
        Assert.True((await s.CompletedAsync()).Result.Success);
    }

    [Fact]
    public async Task A_structural_start_that_names_the_Feature_being_removed_is_refused()
    {
        await using var s = await Scenario.CreateAsync();
        await s.ConfirmAndHoldRemovalAsync();

        s.AssertRefusedAsRemoving(s.TryStart(Pull, OperationScope.Structural(s.WorkspaceId), s.Feature));

        s.Refresh.LetRunFinish!.SetResult();
        Assert.True((await s.CompletedAsync()).Result.Success);
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("unstage")]
    [InlineData("discard")]
    [InlineData("commit")]
    public async Task A_file_click_in_the_Feature_being_removed_fails_with_the_text_and_sends_nothing(string kind)
    {
        await using var s = await Scenario.CreateAsync();
        await s.ConfirmAndHoldRemovalAsync();

        Assert.Equal(RemovingText, await s.FileClickAsync(kind, s.Feature));
        Assert.Equal(0, s.Worker.Calls);

        // The Workspace's own files are not part of the removal.
        Assert.Null(await s.FileClickAsync(kind, s.Special));
        Assert.Equal(1, s.Worker.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_page_job_in_the_Feature_being_removed_does_not_run_and_says_why(bool structural)
    {
        await using var s = await Scenario.CreateAsync();
        await s.ConfirmAndHoldRemovalAsync();
        var toast = new ToastService();
        using var tab = new BackgroundJobService(s.Coordinator, toast, NullLogger<BackgroundJobService>.Instance);
        var ran = false;

        var handle = structural
            ? tab.StartJob($"/workspaces/{s.WorkspaceId}", "Pulling...", (_, _) => { ran = true; return Task.CompletedTask; }, workingContextId: s.Feature)
            : tab.StartWorkspaceJob($"/workspaces/{s.WorkspaceId}/changes?context={s.Feature.Value}", "Committing...", Commit,
                OperationScope.Context(s.WorkspaceId, s.Feature), (_, _) => { ran = true; return Task.CompletedTask; });

        Assert.False(handle.WasStarted);
        Assert.NotEqual(BackgroundJobState.Running, handle.State);
        Assert.Equal(RemovingText, Assert.Single(toast.Toasts).Message);
        Assert.False(tab.HasRunningJobs);
        Assert.Empty(s.Coordinator.ListActive(s.WorkspaceId));
        Assert.False(ran);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repair_and_Roll_back_of_the_Feature_being_removed_are_refused_and_change_nothing(bool repair)
    {
        await using var s = await Scenario.CreateAsync();
        await s.ConfirmAndHoldRemovalAsync();
        await using var scope = s.Ctx.CreateScope();
        var features = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();

        var error = repair
            ? (await features.RepairFeatureAsync(s.Feature)).Error
            : (await features.RollbackFeatureAsync(s.Feature)).Error;

        Assert.Equal(RemovingText, error);
        Assert.Empty(s.Ctx.WorkerBridge.Calls);
        await s.AssertFeatureUnchangedAsync();
    }

    // ---- What must keep working ----

    [Fact]
    public async Task Work_of_the_rest_of_the_Workspace_goes_on_while_a_removal_waits_and_runs()
    {
        await using var s = await Scenario.CreateAsync();
        s.Worker.Gate = Latch();
        var click = s.FileClickAsync("stage", s.Feature);
        await s.Worker.Entered.Task.WaitAsync(Patience);
        await s.ConfirmRemovalAsync();
        await s.AssertWaitsAsync("Staging");

        await RunsAsync(Pull, OperationScope.Structural(s.WorkspaceId));

        s.Refresh.LetRunFinish = Latch();
        s.Worker.Gate.SetResult();
        await click.WaitAsync(Patience);
        await s.Refresh.RunStarted.Task.WaitAsync(Patience);
        await RunsAsync(Pull, OperationScope.Structural(s.WorkspaceId));
        await RunsAsync(Commit, OperationScope.Context(s.WorkspaceId, s.Special));

        s.Refresh.LetRunFinish.SetResult();
        Assert.True((await s.CompletedAsync()).Result.Success);

        async Task RunsAsync(OperationDescriptor descriptor, OperationScope scope)
        {
            var started = s.Start(descriptor, scope, s.Special);
            started.Release.SetResult();
            await s.SettledAsync(started.Id);
        }
    }

    [Fact]
    public async Task Work_that_already_runs_in_the_Feature_can_finish_its_remaining_files()
    {
        // Commit All stages and commits repository after repository; the removal is confirmed in the middle of it.
        await using var s = await Scenario.CreateAsync();
        var confirmed = Latch();
        string? second = "not run";
        var admitted = s.Coordinator.TryAdmit(
            new OperationRequest(Commit, OperationScope.Context(s.WorkspaceId, s.Feature), OperationActor.Human),
            async (_, _) =>
            {
                await confirmed.Task;
                second = await s.FileClickAsync("commit", s.Feature);
                return OperationOutcomeReport.Succeeded();
            });
        Assert.True(admitted.Admitted);

        await s.ConfirmRemovalAsync();
        confirmed.SetResult();

        Assert.True((await s.CompletedAsync()).Result.Success);
        Assert.Null(second);
        Assert.True(s.SettledBeforeRemoval(admitted.Id!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_removal_queued_from_inside_the_Features_own_operation_completes(bool structural)
    {
        // The end of a merge run: the operation waits for the removal it queued (MergeWrapSteps.QueueRemovalAsync).
        await using var s = await Scenario.CreateAsync();
        var admitted = s.Coordinator.TryAdmit(
            new OperationRequest(
                structural ? Pull : Commit,
                structural ? OperationScope.Structural(s.WorkspaceId) : OperationScope.Context(s.WorkspaceId, s.Feature),
                OperationActor.McpGrant(1, "Example agent")),
            async (_, _) =>
            {
                await s.ConfirmRemovalAsync();
                var removed = await s.CompletedAsync();
                return removed.Result.Success ? OperationOutcomeReport.Succeeded("removed") : OperationOutcomeReport.Failed("kept");
            });
        Assert.True(admitted.Admitted);

        Assert.Equal("removed", (await s.SettledAsync(admitted.Id!.Value)).OutcomeMessage);
        Assert.Empty(s.Queue.ListWaiting());
    }

    [Fact]
    public async Task The_end_of_a_merge_run_removes_its_own_Feature()
    {
        // The production step, called as gm_merge calls it: from the work of the operation that holds the Feature.
        await using var s = await Scenario.CreateAsync();
        s.RespondInspectClean();
        await using var scope = s.Ctx.CreateScope();
        var steps = s.MergeSteps(scope);

        var admitted = s.Coordinator.TryAdmit(
            new OperationRequest(new("merge.run", OperationRisk.Destructive, Structural: false, "Merging..."),
                OperationScope.Context(s.WorkspaceId, s.Feature), OperationActor.McpGrant(1, "Example agent")),
            async (_, ct) =>
            {
                var removal = await steps.RemoveFeatureAsync(s.WorkspaceId, s.Feature, ct);
                return removal.Removed ? OperationOutcomeReport.Succeeded("removed") : OperationOutcomeReport.Failed(removal.Message);
            });

        Assert.Equal("removed", (await s.SettledAsync(admitted.Id!.Value)).OutcomeMessage);
        Assert.False(s.Queue.IsPending(s.Feature));
    }

    [Fact]
    public async Task A_merge_run_that_ends_after_a_person_confirmed_the_removal_leaves_it_to_that_removal()
    {
        await using var s = await Scenario.CreateAsync();
        s.RespondInspectClean();
        var confirmed = Latch();
        await using var scope = s.Ctx.CreateScope();
        var steps = s.MergeSteps(scope);
        var admitted = s.Coordinator.TryAdmit(
            new OperationRequest(new("merge.run", OperationRisk.Destructive, Structural: false, "Merging..."),
                OperationScope.Context(s.WorkspaceId, s.Feature), OperationActor.McpGrant(1, "Example agent")),
            async (_, ct) =>
            {
                await confirmed.Task;
                var removal = await steps.RemoveFeatureAsync(s.WorkspaceId, s.Feature, ct);
                return OperationOutcomeReport.Succeeded(removal.Message);
            });
        await s.ConfirmRemovalAsync();
        Assert.Equal("Merging", Assert.Single(s.Queue.ListWaiting()).WaitsFor);
        confirmed.SetResult();

        // The run does not wait for the removal that waits for the run.
        Assert.Equal("The Feature was kept: it is already being removed.", (await s.SettledAsync(admitted.Id!.Value)).OutcomeMessage);
        Assert.True((await s.CompletedAsync()).Result.Success);
        Assert.True(s.SettledBeforeRemoval(admitted.Id!.Value));
    }

    [Fact]
    public async Task Two_file_clicks_in_two_repositories_run_side_by_side()
    {
        await using var s = await Scenario.CreateAsync();
        await using (var db = await s.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var secondLinkId = await db.WorkspaceRepositories.Where(l => l.RepositoryId == s.SecondRepositoryId).Select(l => l.WorkspaceRepositoryId).SingleAsync();
            await WorkspaceRoleTestHelpers.AddFeatureRowAsync(db, s.Feature, secondLinkId, $@"C:\Users\test\.graymoon\test-ws\features\{FeatureName}\graymoon-web");
        }

        s.Worker.Gate = Latch();
        s.Worker.ExpectedTogether = 2;

        var first = s.FileClickAsync("stage", s.Feature);
        var second = s.FileClickAsync("discard", s.Feature, s.SecondRepositoryId);
        // Both are in the Worker before either has answered.
        await s.Worker.AllEntered.Task.WaitAsync(Patience);

        s.Worker.Gate.SetResult();
        Assert.Null(await first.WaitAsync(Patience));
        Assert.Null(await second.WaitAsync(Patience));
        Assert.Equal(["graymoon-api", "graymoon-web"], s.Worker.Repositories.Order());
    }

    // ---- The reservation always ends ----

    [Fact]
    public async Task An_App_shutdown_while_the_removal_waits_drops_it_and_leaves_the_Feature_unchanged()
    {
        await using var s = await Scenario.CreateAsync();
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));
        await s.ConfirmRemovalAsync();
        await s.AssertWaitsAsync("Committing");

        await s.Queue.StopAsync(CancellationToken.None).WaitAsync(Patience);

        Assert.False(s.Queue.IsPending(s.Feature));
        Assert.Empty(s.Queue.ListWaiting());
        work.Release.SetResult();
        await s.SettledAsync(work.Id);
        // The reservation is gone with the entry, and the removal did not start when the work ended.
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)).Admitted);
        Assert.False(s.Refresh.RunStarted.Task.IsCompleted);
        Assert.Empty(s.Ctx.WorkerBridge.Calls);
        await s.AssertFeatureUnchangedAsync();
    }

    [Fact]
    public async Task The_stop_is_not_over_while_a_removal_that_waited_is_still_being_dropped()
    {
        // Not started: the test takes the last step of the stop itself, so it needs no time to see whether that step waits.
        var log = new HeldLog("dropped at shutdown");
        await using var s = await Scenario.CreateAsync(log: log, start: false);
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));
        await s.ConfirmRemovalAsync();

        var stopApplication = Task.Run(s.Host.StopApplication);
        await log.Entered.Task.WaitAsync(Patience);
        // It waits no more and is not released yet.
        Assert.Empty(s.Queue.ListWaiting());
        Assert.True(s.Queue.IsPending(s.Feature));
        var drop = s.Queue.DropNotStartedAsync();
        var isOverTooEarly = drop.IsCompleted;
        log.Release.SetResult();
        await drop.WaitAsync(Patience);
        await stopApplication.WaitAsync(Patience);

        Assert.False(isOverTooEarly);
        Assert.False(s.Queue.IsPending(s.Feature));
        work.Release.SetResult();
        await s.SettledAsync(work.Id);
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)).Admitted);
        Assert.False(s.Refresh.RunStarted.Task.IsCompleted);
        Assert.Empty(s.Ctx.WorkerBridge.Calls);
        await s.AssertFeatureUnchangedAsync();
    }

    [Theory]
    [InlineData(true)] // the host cancels the start before the background work has a thread: it never runs
    [InlineData(false)] // the host never got as far as starting the queue
    public async Task A_stop_drops_the_removals_of_a_queue_whose_background_work_never_ran(bool isStarted)
    {
        await using var s = await Scenario.CreateAsync(start: false);
        await s.ConfirmRemovalAsync();
        var other = await s.AddFeatureAsync("feat-other");
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, other));
        Assert.True(await s.Queue.TryEnqueueAsync(other, new RemoveFeatureOptions()));
        if (isStarted)
        {
            // The same state as a stop right after the start, without having to win that race.
            await s.Queue.StartAsync(new CancellationToken(canceled: true));
            Assert.Equal(TaskStatus.Canceled, s.Queue.ExecuteTask!.Status);
        }

        await s.Queue.StopAsync(CancellationToken.None).WaitAsync(Patience);

        Assert.False(s.Queue.IsPending(s.Feature));
        Assert.False(s.Queue.IsPending(other));
        Assert.Empty(s.Queue.ListWaiting());
        work.Release.SetResult();
        await s.SettledAsync(work.Id);
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)).Admitted);
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, other)).Admitted);
        Assert.False(s.Refresh.RunStarted.Task.IsCompleted);
        Assert.Empty(s.Ctx.WorkerBridge.Calls);
        await s.AssertFeatureUnchangedAsync();
    }

    [Fact]
    public async Task An_App_shutdown_while_the_queue_still_starts_drops_the_removals_in_line_and_those_that_wait()
    {
        var recovery = new HeldScopes();
        await using var s = await Scenario.CreateAsync(scopes: recovery);
        await recovery.Entered.Task.WaitAsync(Patience);
        await s.ConfirmRemovalAsync();
        var other = await s.AddFeatureAsync("feat-other");
        s.Start(Commit, OperationScope.Context(s.WorkspaceId, other));
        Assert.True(await s.Queue.TryEnqueueAsync(other, new RemoveFeatureOptions()));

        var stop = s.Queue.StopAsync(CancellationToken.None);
        recovery.Release.SetResult();
        await stop.WaitAsync(Patience);

        Assert.False(s.Queue.IsPending(s.Feature));
        Assert.False(s.Queue.IsPending(other));
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)).Admitted);
        Assert.False(s.Refresh.RunStarted.Task.IsCompleted);
        Assert.Empty(s.Ctx.WorkerBridge.Calls);
        await s.AssertFeatureUnchangedAsync();
    }

    [Fact]
    public async Task Work_that_ends_because_the_App_stops_does_not_start_the_removal_that_waited_for_it()
    {
        // The host tells everyone it is stopping before it stops the queue; an operation that ends then must not let a
        // removal begin that the stop cuts short a moment later.
        await using var s = await Scenario.CreateAsync();
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));
        await s.ConfirmRemovalAsync();
        await s.AssertWaitsAsync("Committing");

        s.Host.StopApplication();
        work.Release.SetResult();
        await s.SettledAsync(work.Id);
        await Wait.UntilAsync(() => !s.Queue.IsPending(s.Feature));

        Assert.False(s.Refresh.RunStarted.Task.IsCompleted);
        Assert.Empty(s.Ctx.WorkerBridge.Calls);
        await s.AssertFeatureUnchangedAsync();
    }

    [Theory]
    [InlineData("before it is confirmed")]
    [InlineData("while the Workspace is refreshed first")]
    public async Task A_removal_that_did_not_begin_does_not_begin_once_the_App_stops(string when)
    {
        // Nothing ran in the Feature, so it never waited.
        await using var s = await Scenario.CreateAsync();
        if (when == "before it is confirmed")
        {
            s.Host.StopApplication();
            await s.ConfirmRemovalAsync();
        }
        else
        {
            await s.ConfirmAndHoldRemovalAsync();
            s.Host.StopApplication();
            s.Refresh.LetRunFinish!.TrySetResult();
        }

        await Wait.UntilAsync(() => !s.Queue.IsPending(s.Feature));

        Assert.Empty(s.Ctx.WorkerBridge.Calls);
        await s.AssertFeatureUnchangedAsync();
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)).Admitted);
    }

    [Fact]
    public async Task A_removal_still_in_line_at_shutdown_is_dropped_and_its_Feature_takes_work_again()
    {
        await using var s = await Scenario.CreateAsync();
        s.Refresh.LetRunFinish = Latch();
        for (var i = 0; i < IFeatureRemovalQueue.MaxConcurrentRemovals; i++)
            Assert.True(await s.Queue.TryEnqueueAsync(await s.AddFeatureAsync($"feat-other-{i}"), new RemoveFeatureOptions()));
        await Wait.UntilAsync(() => s.Refresh.Runs == IFeatureRemovalQueue.MaxConcurrentRemovals);
        await s.ConfirmRemovalAsync();

        await s.Queue.StopAsync(CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(IFeatureRemovalQueue.MaxConcurrentRemovals, s.Refresh.Runs);
        Assert.False(s.Queue.IsPending(s.Feature));
        await s.AssertFeatureUnchangedAsync();
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)).Admitted);
    }

    [Fact]
    public async Task Awaited_work_that_commits_does_not_widen_the_consent_to_discard()
    {
        // The review showed changes at one commit. The commit that ran on moves HEAD; the consent still names the reviewed one.
        await using var s = await Scenario.CreateAsync();
        var head = "reviewed-commit";
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, args =>
        {
            var expected = System.Text.Json.JsonSerializer.SerializeToElement(args).GetProperty("expectedHeadSha").GetString();
            return expected == head
                ? new WorkerCommandResponse(true, new { success = true }, null)
                : new WorkerCommandResponse(false, new { success = false, failureKind = "ChangedSinceReview", errorMessage = "New commits since the review." }, "New commits since the review.");
        });
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));
        int link;
        await using (var db = await s.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            link = await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == s.Feature.Value).Select(r => r.WorkspaceRepositoryId).FirstAsync();
        Assert.True(await s.Queue.TryEnqueueAsync(s.Feature, new RemoveFeatureOptions
        {
            AllowDiscardUncommitted = true,
            AnalyzedPlan = new RemoveFeaturePlan
            {
                Success = true,
                Repositories =
                [
                    new RemoveFeatureRepositoryPlan
                    {
                        WorkspaceRepositoryId = link, WorktreeExists = true, LiveStatusEstablished = true, HasUncommittedChanges = true,
                        HeadCommit = head, WorkingTreeFingerprint = "reviewed-changes",
                    },
                ],
            },
        }));

        head = "new-commit";
        work.Release.SetResult();

        var result = (await s.CompletedAsync()).Result;
        Assert.False(result.Success);
        Assert.Contains("New commits since the review.", result.Error);
        WorkerCommandCounts.Of(s.Ctx.WorkerBridge).AssertCount(WorkerHubMethods.RemoveGitWorktree, 1);
    }

    [Fact]
    public async Task A_new_Feature_with_the_name_of_the_removed_one_takes_work()
    {
        await using var s = await Scenario.CreateAsync();
        await s.ConfirmRemovalAsync();
        Assert.True((await s.CompletedAsync()).Result.Success);

        var again = await s.AddFeatureAsync(FeatureName);

        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, again)).Admitted);
        Assert.Null(await s.FileClickAsync("stage", again));
        Assert.True(await s.Queue.TryEnqueueAsync(again, new RemoveFeatureOptions()));
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("exception")]
    public async Task After_a_removal_that_failed_the_Feature_takes_work_again(string failure)
    {
        await using var s = await Scenario.CreateAsync(failRemoval: failure == "exception");
        if (failure == "refused")
            s.Ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, _ => new WorkerCommandResponse(
                false, new { success = false, failureKind = "PathInUse", errorMessage = "The folder is in use." }, "The folder is in use."));

        await s.ConfirmRemovalAsync();
        Assert.False((await s.CompletedAsync()).Result.Success);

        Assert.False(s.Queue.IsPending(s.Feature));
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)).Admitted);
        Assert.Null(await s.FileClickAsync("stage", s.Feature));
    }

    /// <summary>The refusal says "Commit them", so a repository that was kept has to be what it was before the removal.</summary>
    [Theory]
    [InlineData(WorkspaceFeatureRepositoryState.Ready)]
    [InlineData(WorkspaceFeatureRepositoryState.Pending)]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair)]
    public async Task A_refused_removal_puts_the_repositories_it_kept_back_to_the_state_they_had(WorkspaceFeatureRepositoryState before)
    {
        await using var s = await Scenario.CreateAsync();
        int second;
        await using (var db = await s.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            second = await db.WorkspaceRepositories.Where(l => l.RepositoryId == s.SecondRepositoryId).Select(l => l.WorkspaceRepositoryId).SingleAsync();
        await FeatureMembershipPathTests.SetRowAsync(s.Ctx, s.Feature, second, before);
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, _ => new WorkerCommandResponse(
            false, new { success = false, failureKind = "UncommittedChanges", errorMessage = "changes" }, "changes"));

        await s.ConfirmRemovalAsync();
        Assert.False((await s.CompletedAsync()).Result.Success);

        await using (var db = await s.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var states = await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == s.Feature.Value)
                .ToDictionaryAsync(r => r.WorkspaceRepositoryId, r => r.State);
            Assert.Equal((WorkspaceFeatureRepositoryState.Ready, before), (states[s.Ctx.WorkspaceRepositoryId], states[second]));
        }

        Assert.Null(await s.FileClickAsync("commit", s.Feature));
        // The removal is still not finished: it is continued, not repaired.
        await using var scope = s.Ctx.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().IsRemoveIncompleteAsync(s.Feature));
    }

    [Fact]
    public async Task After_a_removal_that_succeeded_its_context_is_not_reserved_any_more()
    {
        await using var s = await Scenario.CreateAsync();
        await s.ConfirmRemovalAsync();
        Assert.True((await s.CompletedAsync()).Result.Success);

        // A test of the reservation only: nothing in the App starts work in a context that is gone.
        Assert.True(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)).Admitted);
    }

    [Fact]
    public async Task Confirming_twice_queues_one_removal_and_keeps_its_reservation()
    {
        await using var s = await Scenario.CreateAsync();
        await s.ConfirmAndHoldRemovalAsync();

        Assert.False(await s.Queue.TryEnqueueAsync(s.Feature, new RemoveFeatureOptions()));
        s.AssertRefusedAsRemoving(s.TryStart(Commit, OperationScope.Context(s.WorkspaceId, s.Feature)));

        s.Refresh.LetRunFinish!.SetResult();
        Assert.True((await s.CompletedAsync()).Result.Success);
    }

    [Fact]
    public async Task Waiting_removals_take_none_of_the_removal_slots()
    {
        await using var s = await Scenario.CreateAsync();
        var waiting = new List<WorkspaceFeatureContextId>();
        for (var i = 0; i < IFeatureRemovalQueue.MaxConcurrentRemovals; i++)
        {
            var context = await s.AddFeatureAsync($"feat-other-{i}");
            waiting.Add(context);
            s.Start(Commit, OperationScope.Context(s.WorkspaceId, context));
            Assert.True(await s.Queue.TryEnqueueAsync(context, new RemoveFeatureOptions()));
        }

        await s.ConfirmRemovalAsync();

        Assert.Equal(s.Feature, (await s.CompletedAsync()).FeatureContextId);
        Assert.All(waiting, c => Assert.True(s.Queue.IsPending(c)));
        Assert.Equal(waiting, s.Queue.ListWaiting().Select(w => w.FeatureContextId));
    }

    // ---- The card ----

    [Fact]
    public async Task Every_tab_shows_why_a_removal_waits_until_it_starts()
    {
        await using var s = await Scenario.CreateAsync();
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));
        await using var early = await Tab.OpenAsync(s.Queue);
        Assert.Empty(early.Corner.Results);

        await s.ConfirmRemovalAsync();

        const string text = "Removing feat-waits waits for this to finish: Committing.";
        Assert.Contains(text, await early.Page.HtmlWhenAsync(html => html.Contains(text)));
        // A tab that was opened, or reloaded, while it waits.
        await using var late = await Tab.OpenAsync(s.Queue);
        Assert.Contains(text, await late.Page.HtmlAsync());
        // Closed by the person: another removal that begins to wait does not bring it back.
        late.Corner.Close(Assert.Single(late.Corner.Results).Key);
        var other = await s.AddFeatureAsync("feat-other");
        Assert.True(s.Queue.IsPending(s.Feature));
        s.Start(Commit, OperationScope.Context(s.WorkspaceId, other));
        Assert.True(await s.Queue.TryEnqueueAsync(other, new RemoveFeatureOptions()));
        Assert.Equal("Removing feat-other waits for this to finish: Committing.", Assert.Single(late.Corner.Results).Title);
        Assert.Equal(2, early.Corner.Results.Count);

        s.Refresh.LetRunFinish = Latch();
        work.Release.SetResult();
        await s.Refresh.RunStarted.Task.WaitAsync(Patience);
        await early.Page.HtmlWhenAsync(html => !html.Contains(text));
        Assert.Contains("feat-other", Assert.Single(early.Corner.Results).Title);
    }

    [Fact]
    public async Task The_card_names_what_the_removal_still_waits_for()
    {
        await using var s = await Scenario.CreateAsync();
        s.Worker.Gate = Latch();
        _ = s.FileClickAsync("stage", s.Feature);
        await s.Worker.Entered.Task.WaitAsync(Patience);
        var work = s.Start(Commit, OperationScope.Context(s.WorkspaceId, s.Feature));
        await using var tab = await Tab.OpenAsync(s.Queue);
        await using var closed = await Tab.OpenAsync(s.Queue);
        await s.ConfirmRemovalAsync();
        await tab.Page.HtmlWhenAsync(html => html.Contains("waits for this to finish: Committing, Staging."));
        closed.Corner.Close(Assert.Single(closed.Corner.Results).Key);

        work.Release.SetResult();

        await tab.Page.HtmlWhenAsync(html => html.Contains("waits for this to finish: Staging.") && !html.Contains("Committing"));
        Assert.Single(tab.Corner.Results);
        // The new text does not bring back a card the person closed.
        Assert.Empty(closed.Corner.Results);
    }

    [Fact]
    public async Task A_removal_that_need_not_wait_shows_no_card()
    {
        await using var s = await Scenario.CreateAsync();
        await using var tab = await Tab.OpenAsync(s.Queue);
        await s.ConfirmAndHoldRemovalAsync();

        Assert.Empty(s.Queue.ListWaiting());
        Assert.Empty(tab.Corner.Results);
    }

    /// <summary>One browser tab: its own message corner over the App's one queue.</summary>
    private sealed class Tab(ServiceProvider services, ComponentTestRenderer page) : IAsyncDisposable
    {
        public ComponentTestRenderer Page => page;

        public MessageCornerService Corner => services.GetRequiredService<MessageCornerService>();

        public static async Task<Tab> OpenAsync(IFeatureRemovalQueue queue)
        {
            var services = new ServiceCollection()
                .AddSingleton(queue)
                .AddSingleton<IToastService, ToastService>()
                .AddSingleton<MessageCornerService>()
                .AddLogging()
                .AddSingleton<LateMergeFailures>()
                .BuildServiceProvider();
            var page = new ComponentTestRenderer(services);
            await page.RenderAsync<MessageCorner>();
            return new Tab(services, page);
        }

        public async ValueTask DisposeAsync()
        {
            await page.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private static TaskCompletionSource Latch() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One Workspace with two repositories and a Ready Feature of the first, and the queue running.</summary>
    private sealed class Scenario : IAsyncDisposable
    {
        private readonly TaskCompletionSource<FeatureRemovalCompleted> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _waiting = Latch();
        private readonly List<TaskCompletionSource> _releases = [];

        public required SyncStateTestContext Ctx { get; init; }
        public required FeatureRemovalQueue Queue { get; init; }
        public required RecordingRefresh Refresh { get; init; }
        public required GatedWorkerClient Worker { get; init; }
        public required ManualClock Clock { get; init; }
        public required StoppableHost Host { get; init; }
        public required WorkspaceFeatureContextId Feature { get; init; }
        public required WorkspaceFeatureContextId Special { get; init; }
        public required int SecondRepositoryId { get; init; }

        public int WorkspaceId => Ctx.WorkspaceId;
        public OperationCoordinator Coordinator => Ctx.Resolve<OperationCoordinator>();

        public static async Task<Scenario> CreateAsync(
            bool failRemoval = false, ILogger<FeatureRemovalQueue>? log = null, HeldScopes? scopes = null, bool start = true)
        {
            var clock = new ManualClock();
            var worker = new GatedWorkerClient();
            var host = new StoppableHost();
            var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IHostApplicationLifetime>(host);
                services.AddSingleton<IGitChangesWorkerClient>(worker);
                services.AddScoped<IWorkspaceGitChangesReadService>(_ => null!);
                services.AddScoped<IWorkspaceGitChangesOperations, WorkspaceGitChangesOperations>();
                if (failRemoval)
                    services.AddSingleton<IWorkspaceGitChangesMonitoringPause>(new ThrowingPause());
            });
            ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
            ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

            var refresh = new RecordingRefresh();
            var scopeFactory = ctx.Resolve<IServiceScopeFactory>();
            if (scopes is not null)
                (scopes.Inner, scopeFactory) = (scopeFactory, scopes);
            var queue = ActivatorUtilities.CreateInstance<FeatureRemovalQueue>(
                ctx.Resolve<IServiceProvider>(), new NoFolderCleanup(), refresh, log ?? ctx.Resolve<ILogger<FeatureRemovalQueue>>(), scopeFactory);
            var scenario = new Scenario
            {
                Ctx = ctx,
                Queue = queue,
                Refresh = refresh,
                Worker = worker,
                Clock = clock,
                Host = host,
                Feature = await AddFeatureAsync(ctx, FeatureName),
                Special = await ctx.GetSpecialContextIdAsync(),
                SecondRepositoryId = await AddRepositoryAsync(ctx),
            };
            refresh.Running = () => scenario.Coordinator.ListActive(scenario.WorkspaceId).Select(o => o.Id);
            queue.Completed += c => scenario._completed.TrySetResult(c);
            queue.Waiting += () => scenario._waiting.TrySetResult();
            if (start)
                await queue.StartAsync(CancellationToken.None);
            return scenario;
        }

        public Task<WorkspaceFeatureContextId> AddFeatureAsync(string name) => AddFeatureAsync(Ctx, name);

        public (OperationId Id, TaskCompletionSource Release) Start(OperationDescriptor descriptor, OperationScope scope, WorkspaceFeatureContextId? workingContext = null)
        {
            var release = Latch();
            _releases.Add(release);
            var admitted = Coordinator.TryAdmit(
                new OperationRequest(descriptor, scope, OperationActor.Human, WorkingContextId: workingContext),
                async (_, _) =>
                {
                    await release.Task;
                    return OperationOutcomeReport.Succeeded();
                });
            Assert.True(admitted.Admitted, admitted.Refusal?.ToString());
            return (admitted.Id!.Value, release);
        }

        public AdmissionResult TryStart(OperationDescriptor descriptor, OperationScope scope, WorkspaceFeatureContextId? workingContext = null) =>
            Coordinator.TryAdmit(
                new OperationRequest(descriptor, scope, OperationActor.Human, WorkingContextId: workingContext),
                (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded()));

        public void AssertRefusedAsRemoving(AdmissionResult result)
        {
            Assert.False(result.Admitted);
            Assert.Equal(AdmissionRefusal.ContextRemoving, result.Refusal);
            Assert.Null(result.Holder);
        }

        public async Task ConfirmRemovalAsync() => Assert.True(await Queue.TryEnqueueAsync(Feature, new RemoveFeatureOptions()));

        /// <summary>The removal is running and stands still before it changed anything.</summary>
        public async Task ConfirmAndHoldRemovalAsync()
        {
            Refresh.LetRunFinish = Latch();
            await ConfirmRemovalAsync();
            await Refresh.RunStarted.Task.WaitAsync(Patience);
        }

        /// <summary>The first of the two that happens decides: the removal says it waits, or it starts.</summary>
        public async Task AssertWaitsAsync(string waitsFor)
        {
            await Task.WhenAny(_waiting.Task, Refresh.RunStarted.Task).WaitAsync(Patience);
            Assert.False(Refresh.RunStarted.Task.IsCompleted, "The removal started while work was running in the Feature.");
            var waiting = Assert.Single(Queue.ListWaiting());
            Assert.Equal((WorkspaceId, Feature, FeatureName, waitsFor, Clock.GetUtcNow()),
                (waiting.WorkspaceId, waiting.FeatureContextId, waiting.FeatureName, waiting.WaitsFor, waiting.Since));
            Assert.Empty(Ctx.WorkerBridge.Calls);
            await AssertFeatureUnchangedAsync();
        }

        /// <summary>The removal goes on waiting, for this and nothing else; it says so, or it starts.</summary>
        public async Task AssertWaitsNowForAsync(string waitsFor)
        {
            var said = Latch();
            void Look()
            {
                if (Queue.ListWaiting() is [var only] && only.WaitsFor == waitsFor)
                    said.TrySetResult();
            }

            Queue.Waiting += Look;
            Look();
            await Task.WhenAny(said.Task, Refresh.RunStarted.Task).WaitAsync(Patience);
            Queue.Waiting -= Look;
            Assert.False(Refresh.RunStarted.Task.IsCompleted, "The removal started while work was running in the Feature.");
        }

        public void RespondInspectClean() => Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true, isDirty = false, stagedCount = 0, unstagedCount = 0, untrackedCount = 0, conflictCount = 0, hasOperationInProgress = false,
            branch = FeatureName, hasUpstream = false, aheadOfDefault = 0,
            featureBranchExists = true, featureBranchAheadOfDefault = 0, featureBranchHasUpstream = false,
        });

        public MergeWrapSteps MergeSteps(AsyncServiceScope scope) => new(null!, null!, null!, null!, null!, null!,
            scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>(), Queue, null!, Host, new FakeMainCheckoutsPull());

        public Task<FeatureRemovalCompleted> CompletedAsync() => _completed.Task.WaitAsync(Patience);

        public async Task<OperationSnapshot> SettledAsync(OperationId id)
        {
            var snapshot = await Coordinator.WaitAsync(id, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None).WaitAsync(Patience);
            Assert.True(snapshot!.State.IsFinished());
            return snapshot;
        }

        public bool SettledBeforeRemoval(OperationId id) => Refresh.RanAfter(id);

        /// <summary>One click on a file of a repository, as the page sends it; null when it succeeded, else its error.</summary>
        public async Task<string?> FileClickAsync(string kind, WorkspaceFeatureContextId context, int? repositoryId = null)
        {
            await using var scope = Ctx.CreateScope();
            var changes = scope.ServiceProvider.GetRequiredService<IWorkspaceGitChangesOperations>();
            var id = repositoryId ?? Ctx.RepositoryId;
            string[] paths = ["docs/a file.md"];
            if (kind == "commit")
            {
                var commit = await changes.CommitAsync(WorkspaceId, context, id, "message", stageAllFirst: true, CancellationToken.None);
                Assert.Equal(commit.Success, commit.ErrorMessage is null);
                return commit.ErrorMessage;
            }

            var result = kind switch
            {
                "stage" => await changes.StageAsync(WorkspaceId, context, id, GitChangeOperationScope.ExplicitPaths, paths, CancellationToken.None),
                "unstage" => await changes.UnstageAsync(WorkspaceId, context, id, GitChangeOperationScope.ExplicitPaths, paths, CancellationToken.None),
                _ => await changes.DiscardAsync(WorkspaceId, context, id, GitChangeOperationScope.ExplicitPaths, paths, paths, CancellationToken.None),
            };
            Assert.Equal(result.Success, result.ErrorMessage is null);
            return result.ErrorMessage;
        }

        public async Task AssertFeatureUnchangedAsync()
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var feature = await db.WorkspaceFeatures.AsNoTracking().SingleAsync(f => f.Name == FeatureName);
            Assert.Equal(WorkspaceFeatureLifecycleState.Ready, feature.LifecycleState);
            Assert.Null(feature.LastError);
            var row = await db.WorkspaceFeatureRepositories.AsNoTracking().SingleAsync(r => r.WorkspaceFeatureContextId == Feature.Value);
            Assert.Equal(WorkspaceFeatureRepositoryState.Ready, row.State);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var release in _releases)
                release.TrySetResult();
            Refresh.LetRunFinish?.TrySetResult();
            Worker.Gate?.TrySetResult();
            await Queue.StopAsync(CancellationToken.None);
            Queue.Dispose();
            await Ctx.DisposeAsync();
        }

        private static async Task<WorkspaceFeatureContextId> AddFeatureAsync(SyncStateTestContext ctx, string name)
        {
            await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var workspace = await db.Workspaces.FirstAsync(w => w.WorkspaceId == ctx.WorkspaceId);
            workspace.ManagedFeatureStorageRoot = @"C:\Users\test\.graymoon\test-ws\features";
            var now = new DateTime(2026, 10, 28, 9, 0, 0, DateTimeKind.Utc);
            var feature = new WorkspaceFeature
            {
                WorkspaceId = ctx.WorkspaceId,
                Name = name,
                LifecycleState = WorkspaceFeatureLifecycleState.Ready,
                BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.WorkspaceFeatures.Add(feature);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext
            {
                WorkspaceId = ctx.WorkspaceId,
                Kind = WorkspaceFeatureContextKind.Feature,
                WorkspaceFeatureId = feature.WorkspaceFeatureId,
                CreatedAt = now,
                IsInSync = true,
            };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
                WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
                WorktreePath = $@"C:\Users\test\.graymoon\test-ws\features\{name}\graymoon-api",
                State = WorkspaceFeatureRepositoryState.Ready,
                BaseCommitSha = "abc123",
                CreatedAt = now,
            });
            await db.SaveChangesAsync();
            return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
        }

        private static async Task<int> AddRepositoryAsync(SyncStateTestContext ctx)
        {
            await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var repository = new Repository
            {
                ConnectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync(),
                RepositoryName = "graymoon-web",
                OrgName = "acme",
                Visibility = "Public",
                CloneUrl = "https://github.com/acme/graymoon-web.git",
            };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync();
            db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { WorkspaceId = ctx.WorkspaceId, RepositoryId = repository.RepositoryId });
            await db.SaveChangesAsync();
            return repository.RepositoryId;
        }
    }

    /// <summary>Holds the thread that logs the first line with <paramref name="text"/> until it is released.</summary>
    private sealed class HeldLog(string text) : ILogger<FeatureRemovalQueue>
    {
        public TaskCompletionSource Entered { get; } = Latch();
        public TaskCompletionSource Release { get; } = Latch();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains(text) && Entered.TrySetResult())
                Release.Task.Wait(Patience);
        }
    }

    /// <summary>Holds the first scope, which is the one of the recovery at the start, until it is released.</summary>
    private sealed class HeldScopes : IServiceScopeFactory
    {
        public IServiceScopeFactory? Inner { get; set; }
        public TaskCompletionSource Entered { get; } = Latch();
        public TaskCompletionSource Release { get; } = Latch();

        public IServiceScope CreateScope()
        {
            if (Entered.TrySetResult())
                Release.Task.Wait(Patience);
            return Inner!.CreateScope();
        }
    }

    /// <summary>The first step of a removal that runs; nothing of the Feature is touched before it has ended.</summary>
    private sealed class RecordingRefresh : IWorkspaceRemoteRefresh
    {
        private OperationId[] _runningWhenItRan = [];
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public TaskCompletionSource RunStarted { get; } = Latch();

        /// <summary>When set, RunAsync ends only when this does.</summary>
        public TaskCompletionSource? LetRunFinish { get; set; }

        /// <summary>The operations that hold a lock now.</summary>
        public Func<IEnumerable<OperationId>> Running { get; set; } = () => [];

        public bool RanAfter(OperationId id) => RunStarted.Task.IsCompleted && !_runningWhenItRan.Contains(id);

        public async Task<IReadOnlyDictionary<int, string>> RunAsync(
            int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default, bool startedAfterThisCall = false)
        {
            _runningWhenItRan = [.. Running()];
            Interlocked.Increment(ref _runs);
            RunStarted.TrySetResult();
            if (LetRunFinish is { } gate)
                await gate.Task.WaitAsync(cancellationToken);
            return new Dictionary<int, string>();
        }
    }

    private sealed class NoFolderCleanup : IFeatureFolderCleanupService
    {
        public void RequestSweep(int workspaceId)
        {
        }

        public Task SweepAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void ArmRetry(int workspaceId)
        {
        }
    }

    private sealed class ThrowingPause : IWorkspaceGitChangesMonitoringPause
    {
        public event Action<int>? Changed
        {
            add { }
            remove { }
        }

        public IDisposable Pause(int workspaceId, int contextId) => throw new InvalidOperationException("The removal broke.");

        public bool IsPaused(int contextId) => false;

        public long EndedPauses(int contextId) => 0;

        public void Forget(int contextId)
        {
        }
    }

    private sealed class StoppableHost : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }

    /// <summary>The Worker's file changes; with <see cref="Gate"/> set they stay in flight until it is released.</summary>
    private sealed class GatedWorkerClient : IGitChangesWorkerClient
    {
        private readonly List<string> _repositories = [];

        public TaskCompletionSource? Gate { get; set; }
        public int ExpectedTogether { get; set; } = 1;
        public TaskCompletionSource Entered { get; } = Latch();
        public TaskCompletionSource AllEntered { get; } = Latch();

        public int Calls => Repositories.Count;

        public IReadOnlyList<string> Repositories
        {
            get
            {
                lock (_repositories)
                    return _repositories.ToArray();
            }
        }

        private async Task RunAsync(string repositoryName)
        {
            lock (_repositories)
            {
                _repositories.Add(repositoryName);
                if (_repositories.Count == ExpectedTogether)
                    AllEntered.TrySetResult();
            }

            Entered.TrySetResult();
            if (Gate is { } gate)
                await gate.Task;
        }

        public async Task<GitChangesCommitResult> CommitAsync(
            string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
            string commitMessage, bool stageAllFirst, CancellationToken cancellationToken)
        {
            await RunAsync(repositoryName);
            return new GitChangesCommitResult { Success = true, CommitSha = "abc" };
        }

        public async Task<GitChangesMutationResult> StageAsync(
            string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
            GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            await RunAsync(repositoryName);
            return new GitChangesMutationResult { Success = true };
        }

        public async Task<GitChangesMutationResult> UnstageAsync(
            string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
            GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            await RunAsync(repositoryName);
            return new GitChangesMutationResult { Success = true };
        }

        public async Task<GitChangesMutationResult> DiscardAsync(
            string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
            GitChangeOperationScope scope, IReadOnlyList<string> paths, IReadOnlyList<string> confirmedPaths, CancellationToken cancellationToken)
        {
            await RunAsync(repositoryName);
            return new GitChangesMutationResult { Success = true };
        }

        public Task<GitChangesStatusResult> GetStatusAsync(
            string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
            int workspaceId, int repositoryId, CancellationToken cancellationToken, bool includeLineStats = false) =>
            throw new NotSupportedException();

        public Task<GitChangesDiffResult> GetDiffAsync(
            string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
            string path, GitDiffComparison comparison, CancellationToken cancellationToken, string? originalPath = null) =>
            throw new NotSupportedException();

        public Task<GitChangesFileTextResult> GetFileTextAsync(
            string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
            string path, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
