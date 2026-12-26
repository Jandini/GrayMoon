using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.Common.Git;
using static GrayMoon.App.Tests.BranchHistory.Rig;

namespace GrayMoon.App.Tests.BranchHistory;

/// <summary>The playback line, its start and the owner of each side commit, from the parents of the commits alone.</summary>
public sealed class BranchHistoryLayoutTests
{
    private static BranchHistoryLayout Layout(GitHistoryCommit[] commits, string[]? boundary = null, string[]? integration = null, string? head = null) =>
        BranchHistoryLayout.Create(
            new GitBranchHistory
            {
                RangeKey = "key",
                Coverage = GitHistoryCoverage.Complete,
                HeadSha = head is null ? commits.FirstOrDefault()?.Sha : Sha(head),
                ShallowBoundaryShas = (boundary ?? []).Select(Sha).ToList(),
                IntegrationMergeShas = (integration ?? []).Select(Sha).ToList(),
            },
            commits);

    private static (string, int, int?, string?)[] Rows(BranchHistoryLayout layout) =>
        layout.Commits.Select(c => (c.Commit.Subject, c.Ordinal, c.SpineIndex, c.MergedBySha)).ToArray();

    [Fact]
    public void A_straight_line_is_numbered_from_its_oldest_commit_and_starts_at_the_parent_of_that_commit()
    {
        var layout = Layout([Commit("c", "b"), Commit("b", "a"), Commit("a", "base")]);

        Assert.Equal((Sha("base"), 3), (layout.AnchorSha, layout.SpineCount));
        Assert.Equal([("a", 1, 1, null), ("b", 2, 2, null), ("c", 3, 3, null)], Rows(layout));
    }

    [Fact]
    public void Side_commits_belong_to_the_first_merge_that_brought_them_in_also_through_merges_on_the_side()
    {
        // main line: a, m1 (brings s1, s2 and what s2 merged: t), b, m2 (brings u, which starts at s1)
        var layout = Layout(
            [
                Commit("m2", "b", "u"), Commit("u", "s1"), Commit("b", "m1"), Commit("m1", "a", "s2"),
                Commit("s2", "s1", "t"), Commit("t", "base"), Commit("s1", "base"), Commit("a", "base"),
            ],
            integration: ["m2"]);

        Assert.Equal(4, layout.SpineCount);
        Assert.Equal(["a", "m1", "b", "m2"], layout.Commits.Where(c => c.SpineIndex is not null).OrderBy(c => c.SpineIndex).Select(c => c.Commit.Subject));
        Assert.All(["s1", "s2", "t"], name => Assert.Equal(Sha("m1"), layout.Commits.Single(c => c.Commit.Subject == name).MergedBySha));
        Assert.Equal(Sha("m2"), layout.Commits.Single(c => c.Commit.Subject == "u").MergedBySha);
        Assert.Equal(BranchHistoryCommitFlags.IsMerge, layout.Commits.Single(c => c.Commit.Subject == "m1").Flags);
        Assert.Equal(BranchHistoryCommitFlags.IsMerge | BranchHistoryCommitFlags.IsIntegration, layout.Commits.Single(c => c.Commit.Subject == "m2").Flags);
    }

    [Fact]
    public void A_range_that_reaches_the_first_commit_of_the_repository_starts_from_the_empty_tree()
    {
        var layout = Layout([Commit("b", "root"), Commit("root")]);

        Assert.Equal((null, 2), (layout.AnchorSha, layout.SpineCount));
    }

    [Fact]
    public void The_boundary_of_a_shallow_clone_is_the_start_and_not_a_step()
    {
        var layout = Layout([Commit("b", "cut"), Commit("cut")], boundary: ["cut"]);

        Assert.Equal((Sha("cut"), 1), (layout.AnchorSha, layout.SpineCount));
        Assert.Equal([("cut", 1, 0, null), ("b", 2, 1, null)], Rows(layout));
        Assert.Equal(BranchHistoryCommitFlags.IsShallowBoundary, layout.Commits[0].Flags);
    }

    [Fact]
    public void Without_commits_the_start_is_the_checked_out_commit()
    {
        Assert.Equal((Sha("tip"), 0), (Layout([], head: "tip").AnchorSha, Layout([], head: "tip").SpineCount));
        Assert.Null(Layout([]).AnchorSha);
    }
}
