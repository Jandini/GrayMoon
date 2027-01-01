using GrayMoon.Common.Git;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// When something writes all the time, a change is still scanned at most the longest wait after it, and the scans keep
/// that distance; after failures the distance grows until the cause is gone. The clock stands still between the steps.
/// </summary>
public sealed class GitStatusRefreshLongestWaitTests : IDisposable
{
    private const string Repo = @"C:\repo-longest-wait";

    private readonly ManualTime _time = new();
    private readonly FakeRepositoryGitChangesService _service = new() { Delay = TimeSpan.Zero };
    private readonly GitStatusRefreshCoordinator _coordinator;

    public GitStatusRefreshLongestWaitTests() =>
        _coordinator = new GitStatusRefreshCoordinator(
            _service, new GitChangesSnapshotCache(), Options.Create(new GitChangesOptions()), NullLogger<GitStatusRefreshCoordinator>.Instance, _time);

    public void Dispose() => _coordinator.Dispose();

    /// <summary>One event every 100 ms, as a build causes them.</summary>
    private async Task WriteAsync(int milliseconds)
    {
        for (var at = 0; at < milliseconds; at += 100)
        {
            _coordinator.MarkDirty(Repo);
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await SettledAsync();
        }
    }

    /// <summary>A scan that started has ended.</summary>
    private async Task SettledAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_coordinator.GetState(Repo) is RepositoryRefreshState.Refreshing or RepositoryRefreshState.RefreshingAndDirty)
        {
            Assert.True(DateTime.UtcNow < deadline, "The scan did not end.");
            await Task.Delay(1);
        }
    }

    [Fact]
    public async Task Events_that_never_stop_are_scanned_every_two_seconds()
    {
        await WriteAsync(1900);
        Assert.Equal(0, _service.CallCount);
        await WriteAsync(100);
        Assert.Equal(1, _service.CallCount);

        await WriteAsync(1900);
        Assert.Equal(1, _service.CallCount);
        await WriteAsync(100);
        Assert.Equal(2, _service.CallCount);

        await WriteAsync(6000);
        Assert.Equal(5, _service.CallCount);
        Assert.Equal(1, _service.MaxConcurrentCallsForRepo(Repo));
    }

    [Fact]
    public async Task Events_that_stop_are_scanned_after_the_usual_quiet_time()
    {
        await WriteAsync(500);
        _time.Advance(TimeSpan.FromMilliseconds(290));
        await SettledAsync();
        Assert.Equal(0, _service.CallCount);
        _time.Advance(TimeSpan.FromMilliseconds(10));
        await SettledAsync();
        Assert.Equal(1, _service.CallCount);

        _time.Advance(TimeSpan.FromMinutes(5));
        await SettledAsync();
        Assert.Equal(1, _service.CallCount);
    }

    [Fact]
    public async Task Events_during_a_scan_get_one_scan_after_it_and_not_at_once()
    {
        _service.Delay = TimeSpan.FromMilliseconds(200);
        var running = _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        for (var i = 0; i < 5; i++)
            _coordinator.MarkDirty(Repo);
        await running;

        Assert.Equal(1, _service.CallCount);
        Assert.Equal(RepositoryRefreshState.Dirty, _coordinator.GetState(Repo));
        _time.Advance(TimeSpan.FromMilliseconds(400));
        await SettledAsync();
        _time.Advance(TimeSpan.FromMinutes(5));
        await SettledAsync();
        Assert.Equal(2, _service.CallCount);
        Assert.Equal(1, _service.MaxConcurrentCallsForRepo(Repo));
    }

    [Fact]
    public async Task A_scan_longer_than_the_longest_wait_is_not_followed_at_once()
    {
        using var hold = _service.Hold();
        var running = _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        _coordinator.MarkDirty(Repo);
        _time.Advance(TimeSpan.FromSeconds(5));
        hold.Dispose();
        await running;

        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 1);
    }

    [Fact]
    public async Task An_aborted_scan_is_not_followed_at_once()
    {
        using var hold = _service.Hold();
        using var cancel = new CancellationTokenSource();
        var running = _coordinator.RefreshNowAsync(Repo, cancel.Token);
        _coordinator.MarkDirty(Repo);
        _time.Advance(TimeSpan.FromSeconds(5));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        hold.Dispose();

        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 1);
    }

    /// <summary>With something that writes all the time, failures make the distance longer than the usual two seconds, up to ten.</summary>
    [Fact]
    public async Task Events_after_failures_are_scanned_in_growing_distances()
    {
        _service.Fails = true;
        await WriteAsync(2000);
        var scans = 1;
        Assert.Equal(scans, _service.CallCount);
        foreach (var seconds in new[] { 2, 2, 4, 8, 10, 10 })
        {
            await WriteAsync((seconds * 1000) - 100);
            Assert.Equal(scans, _service.CallCount);
            _service.Fails = scans < 6;
            await WriteAsync(100);
            Assert.Equal(++scans, _service.CallCount);
        }

        // The last one succeeded: back to the usual distance.
        await WriteAsync(1900);
        Assert.Equal(scans, _service.CallCount);
        await WriteAsync(100);
        Assert.Equal(scans + 1, _service.CallCount);
    }

    [Fact]
    public async Task An_event_after_one_failure_is_scanned_after_a_second()
    {
        await FailAsync();
        _coordinator.MarkDirty(Repo);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(1), scansBefore: 1);
    }

    [Fact]
    public async Task Without_events_a_failed_scan_is_tried_again_after_5_30_and_120_seconds()
    {
        await FailAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(5), scansBefore: 1);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(30), scansBefore: 2);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(120), scansBefore: 3);
        _time.Advance(TimeSpan.FromHours(1));
        await SettledAsync();
        Assert.Equal(4, _service.CallCount);

        // An event starts the retries over: its change is as unseen as the first one.
        _coordinator.MarkDirty(Repo);
        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 4);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(5), scansBefore: 5);
    }

    /// <summary>A scan that takes long to fail is not repeated back to back, but not put off for minutes either.</summary>
    [Theory]
    [InlineData(20, 20)]
    [InlineData(50, 30)]
    public async Task An_event_during_a_slow_scan_that_fails_waits_as_long_as_that_took(int took, int distance)
    {
        _service.Fails = true;
        _coordinator.MarkDirty(Repo);
        using (_service.Hold())
        {
            _time.Advance(TimeSpan.FromMilliseconds(400));
            _coordinator.MarkDirty(Repo);
            _time.Advance(TimeSpan.FromSeconds(took));
        }

        await SettledAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(distance), scansBefore: 1);
    }

    [Fact]
    public async Task When_the_cause_is_gone_the_scan_comes_after_the_usual_time()
    {
        await FailAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(5), scansBefore: 1);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(30), scansBefore: 2);
        _time.Advance(TimeSpan.FromSeconds(60));

        _coordinator.MarkRecovered(Repo);
        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 3);

        // The count started over too.
        _coordinator.MarkDirty(Repo);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(1), scansBefore: 4);
    }

    [Fact]
    public async Task A_failure_from_before_the_cause_was_gone_does_not_count()
    {
        _service.Fails = true;
        _coordinator.MarkDirty(Repo);
        using (_service.Hold())
        {
            _time.Advance(TimeSpan.FromMilliseconds(400));
            _time.Advance(TimeSpan.FromSeconds(20));
            _coordinator.MarkRecovered(Repo);
        }

        await SettledAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 1);
    }

    [Fact]
    public async Task The_end_of_a_suppression_scans_after_the_usual_time_when_scans_failed_before()
    {
        await FailAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(5), scansBefore: 1);

        _coordinator.BeginExternalRepositoryMutation(Repo).Dispose();
        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 2);
    }

    [Fact]
    public async Task A_successful_scan_that_somebody_asked_for_ends_the_failures()
    {
        await FailAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(5), scansBefore: 1);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(30), scansBefore: 2);
        _service.Fails = false;
        await _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        _service.Fails = true;

        _coordinator.MarkDirty(Repo);
        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 4);
        _coordinator.MarkDirty(Repo);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(1), scansBefore: 5);
    }

    /// <summary>A callback that was on the way when the timer was set again comes too early.</summary>
    [Fact]
    public async Task A_timer_callback_that_comes_too_early_starts_no_scan()
    {
        await FailAsync();
        _coordinator.MarkDirty(Repo);
        _time.RunTimersNow();
        await SettledAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(1), scansBefore: 1);
    }

    [Theory]
    [InlineData(true, "RepositoryNotFound", false)]
    [InlineData(false, "RepositoryNotFound", true)]
    [InlineData(true, "Simulated", true)]
    public async Task A_folder_that_is_waited_for_is_not_looked_for_again(bool isAwaited, string error, bool isTriedAgain)
    {
        _coordinator.FollowFolder(Repo, () => isAwaited);
        _service.ErrorCode = error;
        await FailAsync();
        Assert.Equal(isTriedAgain ? RepositoryRefreshState.Dirty : RepositoryRefreshState.Clean, _coordinator.GetState(Repo));
        _time.Advance(TimeSpan.FromSeconds(5));
        await SettledAsync();
        Assert.Equal(isTriedAgain ? 2 : 1, _service.CallCount);
    }

    /// <summary>The scan of a caller takes the place of the one that waits. When it brings no answer, the change waits on.</summary>
    [Fact]
    public async Task A_change_waits_on_when_the_scan_of_a_caller_is_cancelled()
    {
        _coordinator.MarkDirty(Repo);
        await CancelledRefreshAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 1);
    }

    [Fact]
    public async Task A_change_waits_on_when_the_scan_of_a_caller_fails()
    {
        _service.Fails = true;
        _coordinator.MarkDirty(Repo);
        await _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(1), scansBefore: 1);

        // From here on as after any failed scan.
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(5), scansBefore: 2);
    }

    [Fact]
    public async Task A_change_is_scanned_once_when_the_scan_of_a_caller_succeeds()
    {
        _coordinator.MarkDirty(Repo);
        await _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        Assert.Equal(RepositoryRefreshState.Clean, _coordinator.GetState(Repo));
        _time.Advance(TimeSpan.FromMinutes(5));
        await SettledAsync();
        Assert.Equal(1, _service.CallCount);
    }

    [Fact]
    public async Task A_retry_is_not_lost_when_the_scan_of_a_caller_is_cancelled()
    {
        await FailAsync();
        await CancelledRefreshAsync();
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(1), scansBefore: 2);
    }

    /// <summary>A second caller makes the scan of the first one run again, and that takes the change over too.</summary>
    [Fact]
    public async Task A_change_during_the_scan_of_a_caller_waits_on_when_the_follow_up_is_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        var first = _service.Hold();
        var owner = _coordinator.RefreshNowAsync(Repo, cancel.Token);
        _coordinator.MarkDirty(Repo);
        var other = _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        using var second = _service.Hold();
        first.Dispose();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _service.CallCount) == 2, TimeSpan.FromSeconds(30)));

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
        second.Dispose();
        await AssertNextScanAfterAsync(TimeSpan.FromMilliseconds(400), scansBefore: 2);
    }

    [Fact]
    public async Task A_caller_that_gives_up_leaves_no_scan_behind_when_nothing_waited()
    {
        await CancelledRefreshAsync();
        Assert.Equal(RepositoryRefreshState.Clean, _coordinator.GetState(Repo));
    }

    /// <summary>A second caller's scan begins after the cause was gone, so its failure is a new one.</summary>
    [Fact]
    public async Task A_follow_up_that_fails_counts_although_the_cause_went_during_the_scan_before()
    {
        _service.Fails = true;
        var first = _service.Hold();
        var owner = _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        _coordinator.MarkRecovered(Repo);
        var other = _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        first.Dispose();
        await Task.WhenAll(owner, other);
        await AssertNextScanAfterAsync(TimeSpan.FromSeconds(1), scansBefore: 2);
    }

    /// <summary>A large checkout can lose events every second. Each time the watcher is started again and says that it is back.</summary>
    [Fact]
    public async Task A_watcher_that_is_back_does_not_move_the_longest_wait_when_no_scan_failed()
    {
        for (var at = 0; at < 1900; at += 100)
        {
            _coordinator.MarkRecovered(Repo);
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await SettledAsync();
        }

        Assert.Equal(0, _service.CallCount);
        _coordinator.MarkRecovered(Repo);
        _time.Advance(TimeSpan.FromMilliseconds(100));
        await SettledAsync();
        Assert.Equal(1, _service.CallCount);
    }

    /// <summary>A timer drops what is less than a millisecond and would come before the time.</summary>
    [Fact]
    public void The_timer_is_set_to_whole_milliseconds_and_not_earlier()
    {
        for (var i = 0; i < 5; i++)
        {
            _coordinator.MarkDirty(Repo);
            _time.Advance(TimeSpan.FromMilliseconds(340.1));
        }

        _coordinator.MarkDirty(Repo);
        Assert.Equal(TimeSpan.FromMilliseconds(300), _time.NextTimer);
    }

    private async Task CancelledRefreshAsync()
    {
        using var hold = _service.Hold();
        using var cancel = new CancellationTokenSource();
        var running = _coordinator.RefreshNowAsync(Repo, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    private async Task FailAsync()
    {
        _service.Fails = true;
        _coordinator.MarkDirty(Repo);
        _time.Advance(TimeSpan.FromMilliseconds(400));
        await SettledAsync();
        Assert.Equal(1, _service.CallCount);
    }

    /// <summary>A timer that was set again while its callback was on the way runs it twice.</summary>
    [Fact]
    public void Two_callbacks_of_the_timer_start_one_scan()
    {
        var starts = 0;
        using var tracker = new RepositoryRefreshTracker(
            _time, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2), _ => starts++);
        tracker.ScheduleDebouncedRefresh();
        _time.RunTimersNow();
        _time.RunTimersNow();

        Assert.Equal(1, starts);
        Assert.Equal(RepositoryRefreshState.Refreshing, tracker.State);
    }

    private async Task AssertNextScanAfterAsync(TimeSpan distance, int scansBefore)
    {
        Assert.Equal(RepositoryRefreshState.Dirty, _coordinator.GetState(Repo));
        _time.Advance(distance - TimeSpan.FromMilliseconds(1));
        await SettledAsync();
        Assert.Equal(scansBefore, _service.CallCount);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await SettledAsync();
        Assert.Equal(scansBefore + 1, _service.CallCount);
    }
}
