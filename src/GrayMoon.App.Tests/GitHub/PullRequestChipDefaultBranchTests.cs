using GrayMoon.App.Components.Shared;
using GrayMoon.App.Models;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// Issue 562: an open pull request left on the default branch (a standing or reverse pull request) is gray,
/// so it does not look ready to merge. Issue 593: a merged or closed one on the default branch is gray as well.
/// Pull requests of other branches and of the upstream repository keep their color.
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

        Assert.Equal("pr-badge-default-branch", PullRequestChip.GetOpenPrClass(pr, isOnDefaultBranch: true));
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

    private static PullRequestInfo Merged(bool inParent = false) =>
        new() { Number = 7, State = "closed", MergedAt = DateTimeOffset.UnixEpoch, IsInParentRepository = inParent };

    private static PullRequestInfo Closed(bool inParent = false) =>
        new() { Number = 7, State = "closed", IsInParentRepository = inParent };

    [Fact]
    public void Merged_and_closed_pull_requests_on_the_default_branch_are_gray_and_say_why()
    {
        Assert.Equal("pr-badge-default-branch", PullRequestChip.GetMergedPrClass(Merged(), isOnDefaultBranch: true));
        Assert.Equal("pr-badge-default-branch", PullRequestChip.GetClosedPrClass(Closed(), isOnDefaultBranch: true));
        Assert.Equal(" - on the default branch", PullRequestChip.GetDefaultBranchTitleSuffix(Merged(), isOnDefaultBranch: true));
        Assert.Equal(" - on the default branch", PullRequestChip.GetDefaultBranchTitleSuffix(Closed(), isOnDefaultBranch: true));
    }

    [Fact]
    public void Merged_and_closed_pull_requests_of_another_branch_keep_purple_and_red()
    {
        Assert.Equal("pr-badge-merged", PullRequestChip.GetMergedPrClass(Merged(), isOnDefaultBranch: false));
        Assert.Equal("pr-badge-closed", PullRequestChip.GetClosedPrClass(Closed(), isOnDefaultBranch: false));
        Assert.Equal(string.Empty, PullRequestChip.GetDefaultBranchTitleSuffix(Merged(), isOnDefaultBranch: false));
    }

    [Fact]
    public void Merged_and_closed_upstream_pull_requests_keep_their_color_on_the_default_branch()
    {
        Assert.Equal("pr-badge-merged", PullRequestChip.GetMergedPrClass(Merged(inParent: true), isOnDefaultBranch: true));
        Assert.Equal("pr-badge-closed", PullRequestChip.GetClosedPrClass(Closed(inParent: true), isOnDefaultBranch: true));
        Assert.Equal(string.Empty, PullRequestChip.GetDefaultBranchTitleSuffix(Closed(inParent: true), isOnDefaultBranch: true));
    }

    /// <summary>The gray rule exists once in app.css, under the class the chip writes for open, merged and closed.</summary>
    [Fact]
    public void The_stylesheet_has_one_gray_rule_for_the_class_the_chip_uses()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "app.css"));

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(css, @"\.pr-badge-default-branch\b"));
        Assert.DoesNotContain("pr-badge-open-default-branch", css);
    }
}
