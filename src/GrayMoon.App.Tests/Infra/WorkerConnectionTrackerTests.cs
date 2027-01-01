using GrayMoon.App.Services;

namespace GrayMoon.App.Tests.Infra;

public sealed class WorkerConnectionTrackerTests
{
    [Fact]
    public void A_connection_that_takes_over_is_told_once_and_counts_also_when_the_state_stays_Online()
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        var log = new List<string>();
        tracker.OnStateChanged(state => log.Add(state.ToString()));
        tracker.ConnectionReplaced += () => log.Add("replaced");
        log.Clear();
        List<string> Do(Action act)
        {
            log.Clear();
            var before = tracker.ConnectionNumber;
            act();
            return [.. log, $"+{tracker.ConnectionNumber - before}"];
        }

        Assert.Equal(["Online", "+1"], Do(() => tracker.OnWorkerConnected("old")));
        Assert.Equal(["+0"], Do(() => tracker.OnWorkerConnected("old")));
        Assert.Equal(["replaced", "+1"], Do(() => tracker.OnWorkerConnected("new")));
        Assert.Equal(["+0"], Do(() => tracker.OnWorkerDisconnected("old")));
        Assert.Equal(["Offline", "+1"], Do(() => tracker.OnWorkerDisconnected("new")));
        // The newer one can end first: commands go to the older one again.
        Do(() => { tracker.OnWorkerConnected("a"); tracker.OnWorkerConnected("b"); });
        Assert.Equal(["replaced", "+1"], Do(() => tracker.OnWorkerDisconnected("b")));
    }

    [Fact]
    public void A_listener_that_fails_keeps_no_other_one_from_hearing_of_another_connection()
    {
        var logger = new CapturingLogger<WorkerConnectionTracker>();
        var tracker = new WorkerConnectionTracker(logger);
        tracker.OnWorkerConnected("old");
        var heard = 0;
        tracker.ConnectionReplaced += () => throw new InvalidOperationException("broken");
        tracker.ConnectionReplaced += () => heard++;

        tracker.OnWorkerConnected("new");

        Assert.Equal(1, heard);
        Assert.Contains("broken", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void A_listener_that_fails_keeps_no_other_one_from_hearing_of_another_state()
    {
        var logger = new CapturingLogger<WorkerConnectionTracker>();
        var tracker = new WorkerConnectionTracker(logger);
        var isBroken = false;
        tracker.OnStateChanged(_ =>
        {
            if (isBroken)
                throw new InvalidOperationException("broken");
        });
        var heard = new List<WorkerConnectionState>();
        tracker.OnStateChanged(heard.Add);
        isBroken = true;

        tracker.OnWorkerConnected("one");

        Assert.Equal([WorkerConnectionState.Offline, WorkerConnectionState.Online], heard);
        Assert.Contains("broken", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void BeginSelfUpdate_survives_disconnect_and_stale_reconnect_until_matching_version()
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.OnWorkerConnected("old");
        tracker.ReportWorkerSemVer("old", "1.0.0");
        Assert.Equal(WorkerConnectionState.VersionMismatch, tracker.State);

        tracker.BeginSelfUpdate();
        Assert.True(tracker.IsSelfUpdateInProgress);

        tracker.OnWorkerDisconnected("old");
        Assert.Equal(WorkerConnectionState.Offline, tracker.State);
        Assert.True(tracker.IsSelfUpdateInProgress);

        // Installer can restart the old binary before the new files are in place.
        tracker.OnWorkerConnected("old-again");
        tracker.ReportWorkerSemVer("old-again", "1.0.0");
        Assert.Equal(WorkerConnectionState.VersionMismatch, tracker.State);
        Assert.True(tracker.IsSelfUpdateInProgress);

        tracker.OnWorkerDisconnected("old-again");
        tracker.OnWorkerConnected("new");
        Assert.Equal(WorkerConnectionState.Online, tracker.State);
        Assert.True(tracker.IsSelfUpdateInProgress);

        tracker.ReportWorkerSemVer("new", "2.0.0");
        Assert.Equal(WorkerConnectionState.Online, tracker.State);
        Assert.False(tracker.IsSelfUpdateInProgress);
    }

    [Fact]
    public void EndSelfUpdate_clears_in_progress_without_changing_connection_state()
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.OnWorkerConnected("old");
        tracker.ReportWorkerSemVer("old", "1.0.0");
        tracker.BeginSelfUpdate();
        tracker.OnWorkerDisconnected("old");

        var raised = new List<WorkerConnectionState>();
        tracker.OnStateChanged(raised.Add);
        raised.Clear();

        tracker.EndSelfUpdate();

        Assert.False(tracker.IsSelfUpdateInProgress);
        Assert.Equal(WorkerConnectionState.Offline, tracker.State);
        Assert.Equal(WorkerConnectionState.Offline, Assert.Single(raised));
    }

    [Fact]
    public void ReportLogonPasswordFailure_ends_installing_and_clears_after_the_worker_returns()
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.OnWorkerConnected("old");
        tracker.ReportWorkerSemVer("old", "1.0.0");
        tracker.BeginSelfUpdate();
        tracker.OnWorkerDisconnected("old");
        Assert.True(tracker.IsSelfUpdateInProgress);

        var raised = new List<WorkerConnectionState>();
        tracker.OnStateChanged(raised.Add);
        raised.Clear();

        tracker.ReportLogonPasswordFailure();

        Assert.True(tracker.LogonPasswordRequired);
        Assert.False(tracker.IsSelfUpdateInProgress);
        Assert.Equal(WorkerConnectionState.Offline, Assert.Single(raised));

        tracker.ReportLogonPasswordFailure();
        Assert.True(tracker.LogonPasswordRequired);

        tracker.OnWorkerConnected("new");
        tracker.ReportWorkerSemVer("new", "2.0.0");
        Assert.False(tracker.LogonPasswordRequired);
        Assert.Equal(WorkerConnectionState.Online, tracker.State);
    }

    [Fact]
    public void ReportLogonPasswordFailure_ignores_a_worker_that_is_not_updating()
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.OnWorkerConnected("w");
        tracker.ReportWorkerSemVer("w", "2.0.0");

        tracker.ReportLogonPasswordFailure();

        Assert.False(tracker.LogonPasswordRequired);
        Assert.Equal(WorkerConnectionState.Online, tracker.State);
    }

    [Fact]
    public void ReportWorkerSemVer_notifies_when_a_matching_version_leaves_the_state_online()
    {
        var tracker = new WorkerConnectionTracker("1.0.0");
        var versions = new List<string?>();
        tracker.OnStateChanged(_ => versions.Add(tracker.WorkerSemVer));
        versions.Clear();

        tracker.OnWorkerConnected("w");
        tracker.ReportWorkerSemVer("w", "1.0.0");

        Assert.Equal(WorkerConnectionState.Online, tracker.State);
        Assert.Equal(new string?[] { null, "1.0.0" }, versions);
    }

    [Fact]
    public void ReportWorkerSemVer_mismatch_is_a_single_transition_off_the_unversioned_online()
    {
        var tracker = new WorkerConnectionTracker("1.0.0");
        var raised = new List<WorkerConnectionState>();
        tracker.OnStateChanged(raised.Add);
        raised.Clear();

        tracker.OnWorkerConnected("w");
        tracker.ReportWorkerSemVer("w", "0.9.0");

        Assert.Equal(WorkerConnectionState.VersionMismatch, tracker.State);
        Assert.Equal(
            [WorkerConnectionState.Online, WorkerConnectionState.VersionMismatch],
            raised);
    }

    [Fact]
    public void ReportWorkerSemVer_same_matching_version_again_does_not_notify()
    {
        var tracker = new WorkerConnectionTracker("1.0.0");
        tracker.OnWorkerConnected("w");
        tracker.ReportWorkerSemVer("w", "1.0.0");

        var raised = new List<WorkerConnectionState>();
        tracker.OnStateChanged(raised.Add);
        raised.Clear();

        tracker.ReportWorkerSemVer("w", "1.0.0");

        Assert.Empty(raised);
    }

    [Fact]
    public void BeginSelfUpdate_from_a_state_handler_does_not_deadlock()
    {
        var tracker = new WorkerConnectionTracker("1.0.0");
        var started = new ManualResetEventSlim(false);
        tracker.OnStateChanged(_ =>
        {
            tracker.BeginSelfUpdate();
            started.Set();
        });

        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
        Assert.True(tracker.IsSelfUpdateInProgress);
    }

    [Fact]
    public void ReportInstallFailure_ends_installing_and_clears_after_a_matching_worker_returns()
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.OnWorkerConnected("old");
        tracker.ReportWorkerSemVer("old", "1.0.0");
        tracker.BeginSelfUpdate();
        tracker.OnWorkerDisconnected("old");

        var raised = new List<WorkerConnectionState>();
        tracker.OnStateChanged(raised.Add);
        raised.Clear();

        tracker.ReportInstallFailure();

        Assert.True(tracker.InstallFailed);
        Assert.False(tracker.IsSelfUpdateInProgress);
        Assert.Equal(WorkerConnectionState.Offline, Assert.Single(raised));

        tracker.OnWorkerConnected("new");
        tracker.ReportWorkerSemVer("new", "2.0.0");
        Assert.False(tracker.InstallFailed);
    }

    [Fact]
    public void ReportInstallFailure_is_ignored_when_no_update_is_running_and_a_new_update_clears_it()
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.ReportInstallFailure();
        Assert.False(tracker.InstallFailed);

        tracker.BeginSelfUpdate();
        tracker.ReportInstallFailure();
        Assert.True(tracker.InstallFailed);

        tracker.BeginSelfUpdate();
        Assert.False(tracker.InstallFailed);
        Assert.True(tracker.IsSelfUpdateInProgress);
    }

    [Fact]
    public void An_update_that_never_finishes_is_failed_by_the_timeout()
    {
        var clock = new ManualClock();
        var tracker = new WorkerConnectionTracker("2.0.0", TimeSpan.FromMinutes(15), clock);
        tracker.BeginSelfUpdate();

        clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromTicks(1));
        Assert.False(tracker.InstallFailed);
        Assert.True(tracker.IsSelfUpdateInProgress);

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(tracker.InstallFailed);
        Assert.False(tracker.IsSelfUpdateInProgress);
    }

    [Fact]
    public void The_timeout_of_a_finished_update_does_not_fail_a_newer_one()
    {
        var clock = new ManualClock();
        var tracker = new WorkerConnectionTracker("2.0.0", TimeSpan.FromMinutes(10), clock);
        tracker.BeginSelfUpdate();
        tracker.EndSelfUpdate();
        clock.Advance(TimeSpan.FromMinutes(4));
        tracker.BeginSelfUpdate();

        // Past the first update's deadline (10 min), before the newer one's (14 min).
        clock.Advance(TimeSpan.FromMinutes(7));
        Assert.False(tracker.InstallFailed);
        Assert.True(tracker.IsSelfUpdateInProgress);

        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(tracker.InstallFailed);
        Assert.False(tracker.IsSelfUpdateInProgress);
    }

    [Fact]
    public void A_finished_update_leaves_no_timeout_armed()
    {
        var clock = new ManualClock();
        var tracker = new WorkerConnectionTracker("2.0.0", TimeSpan.FromMinutes(10), clock);
        tracker.BeginSelfUpdate();
        Assert.NotNull(clock.NextTimerDelay);

        tracker.EndSelfUpdate();

        Assert.Null(clock.NextTimerDelay);
    }
}
