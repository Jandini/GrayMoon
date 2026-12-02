using GrayMoon.App.Components.Shared;
using GrayMoon.App.Models;

namespace GrayMoon.App.Tests;

/// <summary>
/// Issue 562: an open pull request left on the default branch (a standing or reverse pull request) is gray,
/// so it does not look ready to merge. Every other pull request keeps its color.
/// </summary>
public sealed class PullRequestChipDefaultBranchTests
{
    private static PullRequestInfo Open(bool? mergeable, string? state, bool inParent = false) =>
        new() { Number = 7, State = "open", Mergeable = mergeable, MergeableState = state, IsInParentRepository = inParent };

    [Theory]
    [InlineData(true, "clean")]
    [InlineData(false, "dirty")]
    [InlineData(true, "unstable")]
    [InlineData(true, "blocked")]
    [InlineData(null, "unknown")]
    public void An_open_pull_request_on_the_default_branch_is_gray_whatever_its_mergeability(bool? mergeable, string state)
    {
        var pr = Open(mergeable, state);

        Assert.Equal("pr-badge-open-default-branch", PullRequestChip.GetOpenPrClass(pr, isOnDefaultBranch: true));
        Assert.Equal("PR #7 - on the default branch", PullRequestChip.GetOpenPrTitle(pr, isOnDefaultBranch: true));
    }

    [Theory]
    [InlineData(true, "clean", "pr-badge-open-mergeable")]
    [InlineData(false, "dirty", "pr-badge-open-conflict")]
    [InlineData(true, "unstable", "pr-badge-open-checks")]
    [InlineData(true, "blocked", "pr-badge-open-blocked")]
    [InlineData(null, "unknown", "pr-badge-open-unknown")]
    public void A_pull_request_from_another_branch_keeps_its_mergeability_color(bool? mergeable, string state, string expectedClass)
    {
        var pr = Open(mergeable, state);

        Assert.Equal(expectedClass, PullRequestChip.GetOpenPrClass(pr, isOnDefaultBranch: false));
        Assert.Equal(PullRequestChip.GetOpenPrMergeabilityTitle(pr), PullRequestChip.GetOpenPrTitle(pr, isOnDefaultBranch: false));
    }

    [Fact]
    public void An_upstream_pull_request_from_a_forks_default_branch_keeps_its_color()
    {
        var pr = Open(true, "clean", inParent: true);

        Assert.False(PullRequestChip.IsDefaultBranchPullRequest(pr, isOnDefaultBranch: true));
        Assert.Equal("pr-badge-open-mergeable", PullRequestChip.GetOpenPrClass(pr, isOnDefaultBranch: true));
    }

    [Fact]
    public void Merged_and_closed_pull_requests_are_not_default_branch_pull_requests()
    {
        var merged = new PullRequestInfo { Number = 7, State = "closed", MergedAt = DateTimeOffset.UnixEpoch };
        var closed = new PullRequestInfo { Number = 7, State = "closed" };

        Assert.False(PullRequestChip.IsDefaultBranchPullRequest(merged, isOnDefaultBranch: true));
        Assert.False(PullRequestChip.IsDefaultBranchPullRequest(closed, isOnDefaultBranch: true));
    }
}
