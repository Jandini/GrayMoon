using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests;

/// <summary>The audit scheduler: single-flight, coalescing, bounded, time-boxed, and the periodic pass.</summary>
[Trait("Category", "WatcherReliability")]
public sealed class GitChangesAuditSchedulerTests
{
    [Fact]
    public async Task Requests_that_arrive_while_a_fresh_audit_runs_collapse_into_it()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10));
        var gate = new TaskCompletionSource();
        rig.Scanner.Handler = (_, _, _) => gate.Task;

        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(10), GitChangesAuditReason.WorkerOnline);
        await Wait.UntilAsync(() => rig.Scanner.Calls == 1);
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(10), GitChangesAuditReason.WorkerOnline);
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(10), GitChangesAuditReason.WorkerRestarted);
        gate.SetResult();
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(1, rig.Scanner.Calls);
    }

    [Fact]
    public async Task A_request_that_arrives_after_the_running_audit_started_long_ago_queues_exactly_one_more()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10));
        var gate = new TaskCompletionSource();
        rig.Scanner.Handler = (_, _, _) => gate.Task;
        var context = new WorkspaceFeatureContextId(10);

        rig.Scheduler.Request(1, context, GitChangesAuditReason.Periodic);
        await Wait.UntilAsync(() => rig.Scanner.Calls == 1);
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        rig.Scheduler.Request(1, context, GitChangesAuditReason.WorkerOnline);
        rig.Scheduler.Request(1, context, GitChangesAuditReason.WorkerOnline);
        gate.SetResult();
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(2, rig.Scanner.Calls);
    }

    /// <summary>An audit that asked over the connection before has lost its answers, and what it still gets is from before the new one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_over_another_connection_is_not_answered_by_the_audit_that_just_started(bool isRunning)
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10));
        var first = new TaskCompletionSource();
        if (!isRunning)
            first.SetResult();
        rig.Scanner.Handler = (_, _, _) => first.Task;
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(10), GitChangesAuditReason.WorkerOnline);
        await Wait.UntilAsync(() => rig.Scanner.Calls == 1);
        if (!isRunning)
            await rig.Scheduler.WhenIdleAsync();

        rig.Tracker.OnWorkerConnected("new");
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(10), GitChangesAuditReason.WorkerOnline);
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(10), GitChangesAuditReason.WorkerOnline);
        first.TrySetResult();
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(2, rig.Scanner.Calls);
    }

    [Fact]
    public async Task Parallelism_is_bounded_across_contexts()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(1, 11).With(1, 12), maxParallel: 2);
        var gate = new TaskCompletionSource();
        rig.Scanner.Handler = (_, _, _) => gate.Task;

        foreach (var context in new[] { 10, 11, 12 })
        {
            rig.Scheduler.Request(1, new WorkspaceFeatureContextId(context), GitChangesAuditReason.Periodic);
        }

        await Wait.UntilAsync(() => rig.Scanner.Calls == 2);
        await Task.Delay(100);
        Assert.Equal(2, rig.Scanner.Calls);

        gate.SetResult();
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(3, rig.Scanner.Calls);
        Assert.Equal(2, rig.Scanner.MaxConcurrent);
    }

    [Fact]
    public async Task A_hung_scan_is_cancelled_by_its_timeout_and_the_next_audit_runs()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10));
        var context = new WorkspaceFeatureContextId(10);
        rig.Scanner.Handler = (_, _, ct) => Task.Delay(Timeout.Infinite, ct);

        rig.Scheduler.Request(1, context, GitChangesAuditReason.Periodic);
        await Wait.UntilAsync(() => rig.Scanner.Calls == 1);
        rig.Clock.Advance(TimeSpan.FromSeconds(900));
        await rig.Scheduler.WhenIdleAsync();

        rig.Scanner.Handler = (_, _, _) => Task.CompletedTask;
        rig.Scheduler.Request(1, context, GitChangesAuditReason.Periodic);
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(2, rig.Scanner.Calls);
    }

    [Fact]
    public async Task A_failed_audit_does_not_prevent_later_audits_and_completion_time_is_recorded()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10));
        var context = new WorkspaceFeatureContextId(10);
        rig.Scanner.Handler = (_, _, _) => throw new InvalidOperationException("scan failed");

        rig.Scheduler.Request(1, context, GitChangesAuditReason.Periodic);
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(rig.Clock.GetUtcNow(), rig.Scheduler.LastCompletedAt(1, context));

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Scanner.Handler = (_, _, _) => Task.CompletedTask;
        rig.Scheduler.Request(1, context, GitChangesAuditReason.Periodic);
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(2, rig.Scanner.Calls);
        Assert.Equal(rig.Clock.GetUtcNow(), rig.Scheduler.LastCompletedAt(1, context));
    }

    [Fact]
    public async Task Paused_contexts_inactive_workspaces_and_an_offline_Worker_are_not_scanned()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(1, 11));

        using (rig.Pause.Pause(1, 11))
        {
            rig.Scheduler.Request(1, new WorkspaceFeatureContextId(11), GitChangesAuditReason.Periodic);
            await rig.Scheduler.WhenIdleAsync();
        }

        rig.Scheduler.Request(2, new WorkspaceFeatureContextId(20), GitChangesAuditReason.Periodic);
        await rig.Scheduler.WhenIdleAsync();

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Tracker.OnWorkerDisconnected("w");
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(10), GitChangesAuditReason.Periodic);
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(0, rig.Scanner.Calls);
    }

    /// <summary>An audit that the pause skipped answered nobody: a request right after it is a new one.</summary>
    [Fact]
    public async Task A_request_right_after_an_audit_the_pause_skipped_runs()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(1, 11));
        var context = new WorkspaceFeatureContextId(11);
        using (rig.Pause.Pause(1, 11))
        {
            rig.Scheduler.Request(1, context, GitChangesAuditReason.Periodic);
            await rig.Scheduler.WhenIdleAsync();
        }

        Assert.Equal(0, rig.Scanner.Calls);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Scheduler.Request(1, context, GitChangesAuditReason.WorkerOnline);
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(1, rig.Scanner.Calls);
    }

    /// <summary>A pause ended while no page was open. Who opens one right after it needs the scan that was skipped.</summary>
    [Fact]
    public async Task Opening_a_workspace_right_after_an_audit_that_nobody_looked_at_scans_it()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(2, 20));
        var context = new WorkspaceFeatureContextId(20);
        rig.Scheduler.Request(2, context, GitChangesAuditReason.PauseEnded);
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(0, rig.Scanner.Calls);

        using var page = rig.Activity.Subscribe(2);
        rig.Scheduler.Request(2, context, GitChangesAuditReason.Activation);
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(1, rig.Scanner.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_audit_that_could_not_scan_answers_nobody(bool isThrown)
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10));
        var context = new WorkspaceFeatureContextId(10);
        rig.Scanner.Outcome = GitChangesScanOutcome.WorkerUnavailable;
        if (isThrown)
            rig.Scanner.Handler = (_, _, _) => throw new InvalidOperationException("scan failed");
        rig.Scheduler.Request(1, context, GitChangesAuditReason.Periodic);
        await rig.Scheduler.WhenIdleAsync();

        rig.Scheduler.Request(1, context, GitChangesAuditReason.WorkerOnline);
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(2, rig.Scanner.Calls);
    }

    /// <summary>A request that collapsed into an audit the pause stopped runs after it.</summary>
    [Fact]
    public async Task A_request_during_an_audit_the_pause_stopped_runs_once_more()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(1, 11));
        var context = new WorkspaceFeatureContextId(11);
        var gate = new TaskCompletionSource();
        rig.Scanner.Handler = (_, _, _) => gate.Task;
        rig.Scanner.Outcome = GitChangesScanOutcome.Paused;

        rig.Scheduler.Request(1, context, GitChangesAuditReason.Periodic);
        await Wait.UntilAsync(() => rig.Scanner.Calls == 1);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Scheduler.Request(1, context, GitChangesAuditReason.WorkerRestarted);
        rig.Scheduler.Request(1, context, GitChangesAuditReason.WorkerOnline);
        gate.SetResult();
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(2, rig.Scanner.Calls);

        rig.Scanner.Outcome = GitChangesScanOutcome.Scanned;
        rig.Scheduler.Request(1, context, GitChangesAuditReason.WorkerOnline);
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(3, rig.Scanner.Calls);

        // An audit that did scan answers what is asked within the window, as before.
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Scheduler.Request(1, context, GitChangesAuditReason.WorkerOnline);
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(3, rig.Scanner.Calls);
    }

    [Fact]
    public async Task The_end_of_a_pause_audits_the_context_right_after_a_skipped_audit()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(1, 11), pauseAudits: true);
        var pause = rig.Pause.Pause(1, 11);
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(11), GitChangesAuditReason.Periodic);
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(0, rig.Scanner.Calls);

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        pause.Dispose();
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(1, rig.Scanner.Calls);
    }

    /// <summary>What that audit read is older than what the pause did.</summary>
    [Fact]
    public async Task The_end_of_a_pause_audits_the_context_also_when_an_audit_finished_just_before_the_pause()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(1, 11), pauseAudits: true);
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(11), GitChangesAuditReason.WorkerOnline);
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(1, rig.Scanner.Calls);

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Pause.Pause(1, 11).Dispose();
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(2, rig.Scanner.Calls);
    }

    /// <summary>The commands of a scan that were sent already are not recalled, so it can end as a complete one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_end_of_a_pause_audits_the_context_again_after_an_audit_that_began_before_it(bool auditEndsDuringThePause)
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(1, 11), pauseAudits: true);
        var gate = new TaskCompletionSource();
        rig.Scanner.Handler = (_, _, _) => gate.Task;
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(11), GitChangesAuditReason.Periodic);
        await Wait.UntilAsync(() => rig.Scanner.Calls == 1);

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        var pause = rig.Pause.Pause(1, 11);
        if (auditEndsDuringThePause)
        {
            gate.SetResult();
            await rig.Scheduler.WhenIdleAsync();
        }

        pause.Dispose();
        gate.TrySetResult();
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(2, rig.Scanner.Calls);
    }

    /// <summary>The end of the pause of a removed Feature asks for an audit of a context that is gone.</summary>
    [Fact]
    public async Task An_audit_of_a_context_that_no_longer_exists_does_nothing_and_warns_about_nothing()
    {
        var logger = new CapturingLogger<GitChangesAuditScheduler>();
        var catalog = new FakeContextCatalog().With(1, 10).With(1, 11);
        var rig = new AuditRig(catalog, logger: logger);

        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(99), GitChangesAuditReason.PauseEnded);
        await rig.Scheduler.WhenIdleAsync();
        Assert.Equal(0, rig.Scanner.Calls);

        // It can also go away while the scan resolves its folders.
        rig.Scanner.Handler = (_, _, _) =>
        {
            catalog.Remove(1, 11);
            throw new InvalidOperationException("Feature context 11 was not found.");
        };
        rig.Scheduler.Request(1, new WorkspaceFeatureContextId(11), GitChangesAuditReason.PauseEnded);
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(1, rig.Scanner.Calls);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Fact]
    public async Task A_periodic_pass_audits_every_unpaused_context_staggered()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(1, 11).With(1, 12).With(1, 13));
        using var pause = rig.Pause.Pause(1, 13);

        var pass = rig.Scheduler.RunPeriodicPassAsync(CancellationToken.None);
        await Wait.UntilAsync(() => rig.Scanner.Calls == 1);
        await Task.Delay(100);
        Assert.Equal(1, rig.Scanner.Calls);

        await Wait.PumpAsync(rig.Clock, () => rig.Scanner.Calls == 3, GitChangesAuditScheduler.PeriodicStagger);
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        await rig.Scheduler.WhenIdleAsync();

        Assert.Equal(3, rig.Scanner.Calls);
    }

    [Fact]
    public async Task The_audit_loop_runs_on_the_configured_interval_for_viewed_workspaces_only()
    {
        var rig = new AuditRig(new FakeContextCatalog().With(1, 10).With(2, 20));

        // StartAsync queues the loop. Advance one interval after its timer is armed, then wait on the
        // wall clock. Another advance while that scan is still queued would schedule a second pass.
        await rig.Scheduler.StartAsync(CancellationToken.None);
        try
        {
            await Wait.UntilAsync(() => rig.Clock.NextTimerDelay == rig.AuditInterval);
            rig.Clock.Advance(rig.AuditInterval);
            await Wait.UntilAsync(() => rig.Scanner.Calls >= 1);
            await rig.Scheduler.WhenIdleAsync();
            Assert.Equal(1, rig.Scanner.Calls);
        }
        finally
        {
            await rig.Scheduler.StopAsync(CancellationToken.None);
        }
    }

    private sealed class AuditRig
    {
        public AuditRig(FakeContextCatalog catalog, int maxParallel = 2, CapturingLogger<GitChangesAuditScheduler>? logger = null, bool pauseAudits = false)
        {
            // As in the App when asked for: the end of a pause asks this scheduler for its audit.
            Pause = new WorkspaceGitChangesMonitoringPause(
                () => pauseAudits ? Scheduler! : new RecordingAuditScheduler(), NullLogger<WorkspaceGitChangesMonitoringPause>.Instance);
            Tracker.OnWorkerConnected("w");
            Lease = Activity.Subscribe(1);
            var gitChangesOptions = new GitChangesOptions { WatcherAuditMaxParallelContexts = maxParallel };
            AuditInterval = TimeSpan.FromMinutes(Math.Max(1, gitChangesOptions.WatcherAuditIntervalMinutes));
            Scheduler = new GitChangesAuditScheduler(
                Scanner, Activity, Pause, Tracker, catalog,
                Options.Create(gitChangesOptions),
                Clock, logger is null ? NullLogger<GitChangesAuditScheduler>.Instance : logger);
        }

        public TimeSpan AuditInterval { get; }

        public IDisposable Lease { get; }
        public ManualClock Clock { get; } = new();
        public WorkerConnectionTracker Tracker { get; } = new("1.0.0");
        public WorkspaceGitChangesActivityTracker Activity { get; } = new(Options.Create(new GitChangesOptions()));
        public WorkspaceGitChangesMonitoringPause Pause { get; }
        public ControlledScanner Scanner { get; } = new();
        public GitChangesAuditScheduler Scheduler { get; }
    }

    private sealed class ControlledScanner : IGitChangesWorkspaceScanner
    {
        private int _calls;
        private int _current;
        private int _max;

        public Func<int, int, CancellationToken, Task> Handler { get; set; } = (_, _, _) => Task.CompletedTask;

        public GitChangesScanOutcome Outcome { get; set; } = GitChangesScanOutcome.Scanned;

        public int Calls => Volatile.Read(ref _calls);

        public int MaxConcurrent => Volatile.Read(ref _max);

        public async Task<GitChangesScanOutcome> ScanWorkspaceAsync(
            int workspaceId,
            WorkspaceFeatureContextId contextId,
            CancellationToken cancellationToken,
            Action<GitChangesWorkspaceScanProgress>? onProgress = null,
            bool includeLineStats = false,
            int? repositoryId = null,
            bool persistImmediately = false)
        {
            Interlocked.Increment(ref _calls);
            var now = Interlocked.Increment(ref _current);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen)
            {
            }

            try
            {
                await Handler(workspaceId, contextId.Value, cancellationToken);
                return Outcome;
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }
}
