using GrayMoon.Common.Git;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// A scan that failed is reported when nothing tries it again: at once for somebody who asked, after the last retry for the watcher.
/// The clock stands still between the steps.
/// </summary>
public sealed class GitStatusScanFailureReportTests : IDisposable
{
    private const string Repo = @"C:\repo-scan-failure";

    private readonly ManualTime _time = new();
    private readonly FakeRepositoryGitChangesService _service = new() { Delay = TimeSpan.Zero };
    private readonly List<GitChangesScanFailure> _failures = [];
    private readonly List<long> _snapshots = [];
    private GitStatusRefreshCoordinator _coordinator;

    public GitStatusScanFailureReportTests() => _coordinator = Create(new GitChangesOptions());

    private GitStatusRefreshCoordinator Create(GitChangesOptions options)
    {
        _coordinator?.Dispose();
        _coordinator = new GitStatusRefreshCoordinator(
            _service, new GitChangesSnapshotCache(), Options.Create(options), NullLogger<GitStatusRefreshCoordinator>.Instance, _time);
        _coordinator.ScanFailed += failure => { lock (_failures) _failures.Add(failure); };
        _coordinator.SnapshotReady += (_, snapshot) => { lock (_failures) _snapshots.Add(snapshot.Version); };
        return _coordinator;
    }

    public void Dispose() => _coordinator.Dispose();

    private List<GitChangesScanFailure> Failures
    {
        get { lock (_failures) return [.. _failures]; }
    }

    private async Task PassAsync(TimeSpan time)
    {
        _time.Advance(time);
        await WaitAsync(() => _coordinator.GetState(Repo) is not (RepositoryRefreshState.Refreshing or RepositoryRefreshState.RefreshingAndDirty));
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "It did not happen.");
            await Task.Delay(1);
        }
    }

    private async Task WatcherScanAsync()
    {
        _coordinator.MarkDirty(Repo);
        await PassAsync(TimeSpan.FromMilliseconds(400));
    }

    [Fact]
    public async Task A_scan_of_the_watcher_is_reported_once_and_only_after_the_last_retry()
    {
        _service.Fails = true;
        await WatcherScanAsync();
        await PassAsync(TimeSpan.FromSeconds(5));
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(3, _service.CallCount);
        Assert.Empty(Failures);

        await PassAsync(TimeSpan.FromSeconds(120));
        await WaitAsync(() => Failures.Count > 0);
        await PassAsync(TimeSpan.FromHours(1));

        Assert.Equal(4, _service.CallCount);
        Assert.Equal(new GitChangesScanFailure(Repo, _service.ObservedVersions.Last(), "Simulated", "Simulated failure."), Assert.Single(Failures));
    }

    [Fact]
    public async Task A_retry_that_succeeds_leaves_nothing_to_report()
    {
        _service.Fails = true;
        await WatcherScanAsync();
        _service.Fails = false;
        await PassAsync(TimeSpan.FromSeconds(5));
        await PassAsync(TimeSpan.FromHours(1));

        Assert.Single(_snapshots);
        Assert.Empty(Failures);
    }

    [Theory]
    [InlineData("TooManyChanges", false)]
    [InlineData("RepositoryNotFound", true)]
    public async Task A_scan_of_the_watcher_that_is_not_tried_again_is_reported_at_once(string error, bool isAwaited)
    {
        _coordinator.FollowFolder(Repo, () => isAwaited);
        _service.Fails = true;
        _service.ErrorCode = error;
        await WatcherScanAsync();
        await WaitAsync(() => Failures.Count > 0);
        await PassAsync(TimeSpan.FromHours(1));

        Assert.Equal(1, _service.CallCount);
        Assert.Equal((error, _service.ObservedVersions.Last()), Assert.Single(Failures) is var f ? (f.ErrorCode, f.Version) : default);
    }

    [Fact]
    public async Task A_scan_that_somebody_asked_for_is_reported_at_once()
    {
        _service.Fails = true;
        await _coordinator.RefreshNowAsync(Repo, CancellationToken.None);

        Assert.Equal(new GitChangesScanFailure(Repo, _service.ObservedVersions.Last(), "Simulated", "Simulated failure."), Assert.Single(Failures));
    }

    /// <summary>The scan of the watcher may be tried again. The one after it is for the caller, who gets the failure as the answer.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task A_caller_that_waited_for_the_scan_of_the_watcher_has_its_failure_reported_at_once_and_only_once(int retries)
    {
        Create(new GitChangesOptions { WatcherScanRetryDelaysSeconds = [.. Enumerable.Repeat(3600, retries)] });
        _service.Fails = true;
        var hold = _service.Hold();
        _coordinator.MarkDirty(Repo);
        _time.Advance(TimeSpan.FromMilliseconds(400));
        var asked = _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        hold.Dispose();

        Assert.False((await asked).Success);
        Assert.Equal(2, _service.CallCount);
        Assert.Equal(_service.ObservedVersions.Last(), Assert.Single(Failures).Version);

        // The end of the watcher's scan comes right after the answer of the caller, and a second report would come with it.
        await Task.Delay(100);
        Assert.Single(Failures);
    }

    /// <summary>A scan without a result has no version of its own. The next one puts the failure above each scan before it.</summary>
    [Fact]
    public async Task A_scan_that_threw_is_reported_above_each_scan_before_it_and_below_the_next_one()
    {
        _service.Throws = new InvalidOperationException("git is not there.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _coordinator.RefreshNowAsync(Repo, CancellationToken.None));

        var failure = Assert.Single(Failures);
        Assert.Equal(("ScanError", "git is not there."), (failure.ErrorCode, failure.ErrorMessage));
        Assert.True(failure.Version > _service.ObservedVersions.Max());

        _service.Throws = null;
        await _coordinator.RefreshNowAsync(Repo, CancellationToken.None);
        Assert.True(Assert.Single(_snapshots) > failure.Version);
    }

    [Fact]
    public async Task A_scan_of_the_watcher_that_threw_is_reported_after_the_last_retry()
    {
        Create(new GitChangesOptions { WatcherScanRetryDelaysSeconds = [5] });
        _service.Throws = new InvalidOperationException("git is not there.");
        await WatcherScanAsync();
        Assert.Empty(Failures);

        await PassAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(() => Failures.Count > 0);

        Assert.Equal("git is not there.", Assert.Single(Failures).ErrorMessage);
    }

    [Fact]
    public async Task A_scan_of_the_watcher_over_its_time_limit_is_a_failure_with_a_text()
    {
        Create(new GitChangesOptions { WatcherScanRetryDelaysSeconds = [], WatcherScanTimeoutSeconds = 1 });
        using var hold = _service.Hold();
        await WatcherScanAsync();
        await WaitAsync(() => Failures.Count > 0);

        var failure = Assert.Single(Failures);
        Assert.Equal(("ScanTimedOut", "Reading the Git status took longer than the limit of 1 s."), (failure.ErrorCode, failure.ErrorMessage));
        Assert.True(failure.Version > _service.ObservedVersions.Max());
    }

    [Fact]
    public async Task A_scan_that_is_refused_for_a_folder_under_removal_is_no_failure()
    {
        Create(new GitChangesOptions { WatcherScanRetryDelaysSeconds = [] });
        _service.Fails = true;
        _service.ErrorCode = "PathUnderRemoval";
        await WatcherScanAsync();
        await _coordinator.RefreshNowAsync(Repo, CancellationToken.None);

        Assert.Equal(2, _service.CallCount);
        Assert.Empty(Failures);
    }

    [Fact]
    public async Task A_scan_that_its_caller_cancelled_is_no_failure()
    {
        using var hold = _service.Hold();
        using var cancel = new CancellationTokenSource();
        var asked = _coordinator.RefreshNowAsync(Repo, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);

        Assert.Empty(Failures);
    }

    [Fact]
    public void A_scan_of_a_folder_that_is_no_longer_watched_is_not_given_up_and_so_not_reported()
    {
        using var tracker = new RepositoryRefreshTracker(_time, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2), _ => { });
        Assert.True(tracker.TryBeginRefresh(out _));
        tracker.Dispose();
        tracker.EndRefresh(ScanOutcome.Failed, out _);

        Assert.Equal(AfterFailure.AnotherScan, tracker.ScheduleRetry([]).Next);
    }

    /// <summary>A caller's scan began between the failure and its retry. When that caller goes away, the retry must still come.</summary>
    [Fact]
    public void A_retry_waits_on_when_the_scan_of_a_caller_that_took_its_place_is_cancelled()
    {
        using var tracker = new RepositoryRefreshTracker(_time, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2), _ => { });
        Assert.True(tracker.TryBeginRefresh(out _));
        tracker.EndRefresh(ScanOutcome.Failed, out _);
        Assert.True(tracker.TryBeginRefresh(out _));
        Assert.Equal(AfterFailure.AnotherScan, tracker.ScheduleRetry([5]).Next);
        tracker.AbortRefresh(ScanOutcome.Abandoned, out _);

        Assert.Equal(RepositoryRefreshState.Dirty, tracker.State);
    }
}
