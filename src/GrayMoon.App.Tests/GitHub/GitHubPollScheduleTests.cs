using GrayMoon.App.Components.Pages;
using GrayMoon.App.Models;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// Issue 567: the Repositories and Actions pages asked GitHub about every row every 2 seconds (up to about 200
/// calls a minute on a small Workspace, almost all 304s that the hourly quota does not show). The poll rate now
/// follows what can change and is bounded for a large Workspace.
/// </summary>
public sealed class GitHubPollScheduleTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);

    private static PullRequestInfo OpenPr(bool? mergeable = true, string? mergeableState = "clean") =>
        new() { Number = 7, State = "open", Mergeable = mergeable, MergeableState = mergeableState };

    [Fact]
    public void A_branch_without_a_pull_request_is_not_asked_again_on_the_next_tick()
    {
        Assert.False(PullRequestPollSchedule.IsDue(BranchPullRequests.None, Tick));
        Assert.False(PullRequestPollSchedule.IsDue(BranchPullRequests.None, TimeSpan.FromSeconds(59)));
        Assert.True(PullRequestPollSchedule.IsDue(BranchPullRequests.None, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void A_merged_or_closed_pull_request_is_polled_like_no_pull_request()
    {
        var merged = new BranchPullRequests(new PullRequestInfo { Number = 7, State = "closed", MergedAt = DateTimeOffset.UnixEpoch }, null);
        var closed = new BranchPullRequests(new PullRequestInfo { Number = 7, State = "closed" }, null);

        Assert.Equal(PullRequestPollSchedule.Quiet, PullRequestPollSchedule.Interval(merged));
        Assert.Equal(PullRequestPollSchedule.Quiet, PullRequestPollSchedule.Interval(closed));
    }

    [Fact]
    public void An_open_pull_request_is_asked_every_15_seconds()
    {
        var open = new BranchPullRequests(OpenPr(), null);

        Assert.False(PullRequestPollSchedule.IsDue(open, Tick));
        Assert.True(PullRequestPollSchedule.IsDue(open, TimeSpan.FromSeconds(15)));
    }

    [Theory]
    [InlineData(null, "clean")]
    [InlineData(true, "unknown")]
    [InlineData(null, null)]
    public void An_open_pull_request_GitHub_is_still_checking_is_asked_on_every_tick(bool? mergeable, string? mergeableState)
    {
        var settling = new BranchPullRequests(OpenPr(mergeable, mergeableState), null);

        Assert.True(PullRequestPollSchedule.IsDue(settling, TimeSpan.Zero));
    }

    [Fact]
    public void The_pull_request_in_the_parent_repository_counts_too()
    {
        var parentOpen = new BranchPullRequests(null, OpenPr());
        var parentSettling = new BranchPullRequests(null, OpenPr(mergeable: null));

        Assert.Equal(PullRequestPollSchedule.Open, PullRequestPollSchedule.Interval(parentOpen));
        Assert.Equal(PullRequestPollSchedule.Settling, PullRequestPollSchedule.Interval(parentSettling));
    }

    [Theory]
    [InlineData(AppActivityState.Active, 1, 2000)]
    [InlineData(AppActivityState.Active, 4, 2000)]
    [InlineData(AppActivityState.Active, 10, 5000)]
    [InlineData(AppActivityState.Active, 60, 30000)]
    [InlineData(AppActivityState.Idle, 4, 5000)]
    [InlineData(AppActivityState.Idle, 60, 30000)]
    [InlineData(AppActivityState.Hidden, 4, 30000)]
    [InlineData(AppActivityState.Hidden, 100, 50000)]
    [InlineData(AppActivityState.Active, 0, 2000)]
    public void Actions_poll_delay_follows_activity_and_grows_with_the_running_rows(AppActivityState state, int runningRows, int expectedMs)
    {
        Assert.Equal(expectedMs, WorkspaceActionsPollSchedule.DelayMs(state, runningRows));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(25)]
    [InlineData(400)]
    public void Actions_poll_never_makes_more_than_its_call_budget(int runningRows)
    {
        var delayMs = WorkspaceActionsPollSchedule.DelayMs(AppActivityState.Active, runningRows);
        var callsPerSecond = runningRows * WorkspaceActionsPollSchedule.CallsPerRow * 1000.0 / delayMs;

        Assert.True(callsPerSecond <= WorkspaceActionsPollSchedule.MaxCallsPerSecond, $"{callsPerSecond} calls a second");
    }
}