using GrayMoon.Common.Git;
using GrayMoon.Worker.Services.GitChanges;
using LibGit2Sharp;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// Which commits belong to a checkout, one test per case the Worker decides. Real git reads every range; the expected
/// commits are written out, newest first.
/// </summary>
[Trait("Category", "Slow")]
public sealed class BranchRangeTests : IDisposable
{
    private readonly HistoryRepository _repo = new();

    public void Dispose() => _repo.Dispose();

    private const string CanHoldCommitsOfTheParent =
        "This is a shallow clone that does not reach far enough back, so commits of the parent branch can be listed as commits of this branch.";

    private Task<GitBranchHistory> ReadAsync(GitBranchHistoryRequest? request = null, BranchRangeResolver? ranges = null) =>
        _repo.Reader(ranges: ranges).GetBranchHistoryAsync(_repo.Path, request ?? new GitBranchHistoryRequest(), CancellationToken.None);

    private static IEnumerable<string> Shas(GitBranchHistory history) => history.Commits.Select(c => c.Sha);

    [Fact]
    public async Task A_branch_shows_the_commits_its_recorded_parent_does_not_have()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var f2 = _repo.Commit("f2", f1);
        _repo.CheckOut("feature", f2);

        var history = await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First });

        Assert.Equal([f2, f1], Shas(history));
        Assert.Equal((GitHistoryCoverage.Complete, GitHistoryRangePolicy.ParentBranch, GitHistoryParentSource.Recorded),
            (history.Coverage, history.RangePolicy, history.ParentSource));
        Assert.Equal(("feature", f2, "refs/remotes/origin/main"), (history.BranchName, history.HeadSha, history.ParentRef));
        Assert.Equal([_repo.First], history.ParentShas);
        Assert.Equal([_repo.First], history.ExcludedShas);
        Assert.Null(history.Reason);
        Assert.Matches("^[0-9a-f]{64}$", history.RangeKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_branches_of_the_parent_are_left_out_whichever_is_ahead(bool originIsAhead)
    {
        var m1 = _repo.Commit("m1", _repo.First);
        var m2 = _repo.Commit("m2", m1);
        var f1 = _repo.Commit("f1", m2);
        _repo.Branch(originIsAhead ? "origin/main" : "main", m2);
        _repo.CheckOut("feature", f1);

        var history = await ReadAsync(new() { ParentBranch = "origin/main" });

        Assert.Equal([f1], Shas(history));
        Assert.Equal(originIsAhead ? [m2, _repo.First] : [_repo.First, m2], history.ParentShas);
        Assert.Equal(new[] { m2, _repo.First }.Order(StringComparer.Ordinal), history.ExcludedShas);
    }

    [Fact]
    public async Task A_push_leaves_the_range_as_it_was()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.CheckOut("feature", f1);
        var request = new GitBranchHistoryRequest { ParentBranch = "main" };
        var before = await ReadAsync(request);

        _repo.Git("push", "-q", "-u", "origin", "feature");
        Assert.Equal(f1, _repo.Git("rev-parse", "refs/remotes/origin/feature").Trim());
        var after = await ReadAsync(request);
        _repo.Processes.Clear();
        var known = await ReadAsync(request with { KnownRangeKey = before.RangeKey });

        Assert.Equal(before.RangeKey, after.RangeKey);
        Assert.Equal([f1], Shas(after));
        Assert.True(known.NotModified);
        Assert.Equal(before.RangeKey, known.RangeKey);
        Assert.Equal("feature", known.BranchName);
        Assert.Empty(known.Commits);
        Assert.Equal(0, _repo.Processes.Count);
    }

    /// <summary>The key names commits and not the branch, so an unchanged range still says which branch it is.</summary>
    [Fact]
    public async Task A_renamed_branch_keeps_its_range_and_the_answer_has_the_new_name()
    {
        _repo.CheckOut("feature", _repo.Commit("f1", _repo.First));
        var request = new GitBranchHistoryRequest { ParentBranch = "main" };
        var before = await ReadAsync(request);

        _repo.Git("branch", "-m", "renamed");
        var after = await ReadAsync(request with { KnownRangeKey = before.RangeKey });

        Assert.True(after.NotModified);
        Assert.Equal(("feature", "renamed"), (before.BranchName, after.BranchName));
    }

    [Fact]
    public async Task A_parent_that_moves_on_changes_the_range_and_takes_merged_commits_out_of_it()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var f2 = _repo.Commit("f2", f1);
        _repo.CheckOut("feature", f2);
        var request = new GitBranchHistoryRequest { ParentBranch = "main" };
        var before = await ReadAsync(request);

        _repo.Branch("origin/main", _repo.Merge(_repo.First, f1));
        var after = await ReadAsync(request with { KnownRangeKey = before.RangeKey });

        Assert.False(after.NotModified);
        Assert.NotEqual(before.RangeKey, after.RangeKey);
        Assert.Equal([f2], Shas(after));
    }

    [Fact]
    public async Task An_amended_branch_has_a_new_range_without_the_old_commit()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.CheckOut("feature", f1);
        var before = await ReadAsync(new() { ParentBranch = "main" });
        var amended = _repo.Commit("f1 amended", _repo.First);
        _repo.Branch("feature", amended);

        var after = await ReadAsync(new() { ParentBranch = "main", KnownRangeKey = before.RangeKey });

        Assert.Equal([amended], Shas(after));
        Assert.NotEqual(before.RangeKey, after.RangeKey);
    }

    [Fact]
    public async Task A_merge_of_the_parent_is_marked_as_integration_and_a_merge_of_own_work_is_not()
    {
        var m1 = _repo.Commit("m1", _repo.First);
        var f1 = _repo.Commit("f1", _repo.First);
        var side = _repo.Commit("side", f1);
        var own = _repo.Merge(f1, side);
        var integration = _repo.Merge(own, m1);
        _repo.Branch("origin/main", m1);
        _repo.CheckOut("feature", integration);

        var history = await ReadAsync(new() { ParentBranch = "main" });

        Assert.Equal(new[] { f1, side, own, integration }.Order(), Shas(history).Order());
        Assert.Equal([integration], history.IntegrationMergeShas);
    }

    // ---------------------------------------------------------------- merged into the parent

    private static void AssertMerged(GitBranchHistory history, string[] excluded, string[] commits, params string[] integrations)
    {
        Assert.Equal((GitHistoryCoverage.Complete, GitHistoryRangePolicy.MergedIntoParent), (history.Coverage, history.RangePolicy));
        Assert.Equal("Merged into main. The commits the merge brought in are shown.", history.Reason);
        Assert.Equal(excluded.Order(StringComparer.Ordinal), history.ExcludedShas);
        Assert.Equal(commits, Shas(history));
        Assert.Equal(integrations, history.IntegrationMergeShas);
    }

    [Fact]
    public async Task A_merged_branch_that_had_taken_in_the_parent_shows_only_its_own_commits()
    {
        var m1 = _repo.Commit("m1", _repo.First);
        var m2 = _repo.Commit("m2", m1);
        var f1 = _repo.Commit("f1", _repo.First);
        var sync = _repo.Merge(f1, m1);
        var f2 = _repo.Commit("f2", sync);
        _repo.Branch("origin/main", _repo.Commit("m3", _repo.Merge(m2, f2)));
        _repo.CheckOut("feature", f2);

        var history = await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First });

        AssertMerged(history, [m2, _repo.First], [f2, sync, f1], sync);
        Assert.Equal("refs/remotes/origin/main", history.ParentRef);
        Assert.Equal(GitHistoryParentSource.Recorded, history.ParentSource);
    }

    [Fact]
    public async Task A_branch_rebased_and_then_merged_shows_no_commit_it_was_rebased_onto()
    {
        var m1 = _repo.Commit("m1", _repo.First);
        var f1 = _repo.Commit("f1", m1);
        _repo.Branch("origin/main", _repo.Merge(m1, f1));
        _repo.CheckOut("feature", f1);

        // The recorded base is still the commit before the rebase.
        AssertMerged(await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First }), [m1, _repo.First], [f1]);
    }

    [Fact]
    public async Task A_branch_merged_without_fast_forward_into_a_parent_that_had_not_moved_shows_its_commits()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var f2 = _repo.Commit("f2", f1);
        _repo.Branch("origin/main", _repo.Merge(_repo.First, f2));
        _repo.CheckOut("feature", f2);

        AssertMerged(await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First }), [_repo.First], [f2, f1]);
    }

    [Fact]
    public async Task A_merged_branch_needs_no_recorded_base()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var m1 = _repo.Commit("m1", _repo.First);
        _repo.Branch("origin/main", _repo.Merge(m1, f1));
        _repo.CheckOut("feature", f1);

        // The local main still is at the first commit and does not have the branch.
        AssertMerged(await ReadAsync(new() { ParentBranch = "main" }), [m1, _repo.First], [f1]);
        Assert.Equal(GitHistoryParentSource.DetectedDefault, (await ReadAsync()).ParentSource);
    }

    [Fact]
    public async Task A_branch_merged_twice_shows_the_commits_since_the_first_merge()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var firstMerge = _repo.Merge(_repo.First, f1);
        var f2 = _repo.Commit("f2", f1);
        _repo.Branch("origin/main", _repo.Merge(firstMerge, f2));
        _repo.CheckOut("feature", f2);

        AssertMerged(await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First }), [firstMerge, _repo.First], [f2]);
    }

    [Fact]
    public async Task A_branch_that_came_in_with_another_branch_shows_its_own_commits()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var other = _repo.Merge(_repo.Commit("o1", _repo.First), f1);
        var m1 = _repo.Commit("m1", _repo.First);
        _repo.Branch("origin/main", _repo.Merge(m1, _repo.Commit("o2", other)));
        _repo.CheckOut("feature", f1);

        AssertMerged(await ReadAsync(new() { ParentBranch = "main" }), [m1, _repo.First], [f1]);
    }

    [Fact]
    public async Task Both_branches_of_the_parent_may_have_the_branch_from_different_merges()
    {
        var m1 = _repo.Commit("m1", _repo.First);
        var local = _repo.Commit("l1", _repo.First);
        var sync = _repo.Merge(_repo.Commit("f1", _repo.First), m1);
        var f2 = _repo.Commit("f2", _repo.Merge(sync, local));
        _repo.Branch("origin/main", _repo.Merge(m1, f2));
        _repo.Branch("main", _repo.Merge(local, f2));
        _repo.CheckOut("feature", f2);

        var history = await ReadAsync(new() { ParentBranch = "main" });

        Assert.Equal(new[] { m1, local }.Order(StringComparer.Ordinal), history.ExcludedShas);
        Assert.DoesNotContain(m1, Shas(history));
        Assert.DoesNotContain(local, Shas(history));
        Assert.Equal(4, history.Commits.Count);
        Assert.Equal(2, history.IntegrationMergeShas.Count);
    }

    [Fact]
    public async Task A_branch_of_the_parent_that_does_not_have_the_merge_is_left_out_as_it_is()
    {
        var m1 = _repo.Commit("m1", _repo.First);
        var f1 = _repo.Commit("f1", m1);
        _repo.Branch("main", m1);
        _repo.Branch("origin/main", _repo.Merge(_repo.First, f1));
        _repo.CheckOut("feature", f1);

        AssertMerged(await ReadAsync(new() { ParentBranch = "main" }), [m1, _repo.First], [f1]);
    }

    [Fact]
    public async Task A_fast_forward_of_one_branch_of_the_parent_wins_over_a_merge_into_the_other()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.Branch("main", _repo.Commit("later", f1));
        _repo.Branch("origin/main", _repo.Merge(_repo.First, f1));
        _repo.CheckOut("feature", f1);

        var history = await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First });

        Assert.Equal((GitHistoryCoverage.InParent, GitHistoryRangePolicy.None), (history.Coverage, history.RangePolicy));
        Assert.Empty(history.Commits);
    }

    [Fact]
    public async Task A_merged_branch_without_a_commit_of_its_own_is_in_its_parent()
    {
        // Created at a commit of another branch and never worked on: what the merge brought in is not its work.
        var o1 = _repo.Commit("o1", _repo.First);
        _repo.Branch("origin/main", _repo.Merge(_repo.First, o1));
        _repo.CheckOut("feature", o1);

        var history = await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = o1 });

        Assert.Equal(GitHistoryCoverage.InParent, history.Coverage);
        Assert.Empty(history.Commits);
    }

    [Fact]
    public async Task The_key_of_a_merged_branch_survives_a_push_and_a_parent_that_moves_on()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var merge = _repo.Merge(_repo.Commit("m1", _repo.First), f1);
        _repo.Branch("origin/main", merge);
        _repo.CheckOut("feature", f1);
        var request = new GitBranchHistoryRequest { ParentBranch = "main", RecordedBaseSha = _repo.First };
        var before = await ReadAsync(request);

        _repo.Git("push", "-q", "-u", "origin", "feature");
        var pushed = await ReadAsync(request with { KnownRangeKey = before.RangeKey });
        _repo.Branch("origin/main", _repo.Commit("m3", _repo.Commit("m2", merge)));
        var moved = await ReadAsync(request with { KnownRangeKey = before.RangeKey });

        Assert.Equal(GitHistoryRangePolicy.MergedIntoParent, before.RangePolicy);
        Assert.True(pushed.NotModified);
        Assert.True(moved.NotModified);
        Assert.Equal(before.RangeKey, moved.RangeKey);
    }

    [Fact]
    public async Task A_merge_far_down_the_line_of_the_parent_is_found_from_a_linked_worktree()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var m1 = _repo.Commit("m1", _repo.First);
        var tip = _repo.Merge(m1, f1);
        for (var i = 0; i < 300; i++)
            tip = _repo.Commit("later" + i, _ => { }, tip);
        _repo.Branch("origin/main", tip);
        _repo.Branch("feature", f1);
        var worktree = Path.Combine(_repo.Root, "worktree");
        _repo.Git("worktree", "add", "-q", worktree, "feature");

        var history = await _repo.Reader().GetBranchHistoryAsync(worktree, new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal("feature", history.BranchName);
        AssertMerged(history, [m1, _repo.First], [f1]);
    }

    [Fact]
    public async Task A_shallow_clone_that_ends_at_the_merge_cannot_see_the_merge_and_says_what_the_list_can_hold()
    {
        // The merge is there, but without its parents nothing connects it to the branch.
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.Branch("main", _repo.Commit("m2", _repo.Merge(_repo.Commit("m1", _repo.First), f1)));
        _repo.CheckOut("feature", f1);

        var history = await _repo.Reader().GetBranchHistoryAsync(ShallowClone(depth: 2), new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal((GitHistoryCoverage.Shallow, GitHistoryRangePolicy.ParentBranch), (history.Coverage, history.RangePolicy));
        Assert.Equal(CanHoldCommitsOfTheParent, history.Reason);
    }

    [Fact]
    public async Task A_shallow_clone_whose_boundary_is_the_branch_itself_is_in_its_parent()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.Branch("main", _repo.Commit("m1", f1));
        _repo.CheckOut("feature", f1);
        var clone = ShallowClone(depth: 1);
        HistoryRepository.GitIn(clone, "fetch", "-q", "--depth", "2", "origin", "main");
        Assert.Contains(f1, File.ReadAllText(Path.Combine(clone, ".git", "shallow")));

        var history = await _repo.Reader().GetBranchHistoryAsync(clone, new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal((GitHistoryCoverage.InParent, GitHistoryRangePolicy.None), (history.Coverage, history.RangePolicy));
    }

    [Fact]
    public async Task A_merge_inside_a_shallow_clone_is_found()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var m1 = _repo.Commit("m1", _repo.First);
        _repo.Branch("main", _repo.Merge(m1, f1));
        _repo.CheckOut("feature", f1);

        var history = await _repo.Reader().GetBranchHistoryAsync(ShallowClone(depth: 3), new() { ParentBranch = "main" }, CancellationToken.None);

        AssertMerged(history, [m1], [f1]);
    }

    // ---------------------------------------------------------------- other results of a merge

    [Fact]
    public async Task A_squash_merged_branch_keeps_its_commits()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.Branch("origin/main", _repo.Commit("squash", tree => _repo.Put(tree, "f1.txt", "f1\n"), _repo.First));
        _repo.CheckOut("feature", f1);

        var history = await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First });

        Assert.Equal([f1], Shas(history));
        Assert.Equal(GitHistoryRangePolicy.ParentBranch, history.RangePolicy);
    }

    [Fact]
    public async Task A_fast_forwarded_branch_is_in_its_parent_and_shows_no_commit_of_others()
    {
        // The branch took over two commits of the parent and the parent went on: nothing tells whose they are.
        var m1 = _repo.Commit("m1", _repo.First);
        var m2 = _repo.Commit("m2", m1);
        _repo.Branch("origin/main", _repo.Commit("m3", m2));
        _repo.CheckOut("feature", m2);

        var history = await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First });

        Assert.Empty(history.Commits);
        Assert.Equal((GitHistoryCoverage.InParent, GitHistoryRangePolicy.None), (history.Coverage, history.RangePolicy));
        Assert.Equal("All commits of this branch are in main.", history.Reason);
        Assert.Empty(history.ExcludedShas);
        Assert.Equal(0, _repo.Processes.Count);
    }

    [Fact]
    public async Task A_new_branch_level_with_its_parent_has_no_commits()
    {
        _repo.CheckOut("feature", _repo.First);

        var history = await ReadAsync(new() { ParentBranch = "main", RecordedBaseSha = _repo.First });

        Assert.Equal(GitHistoryCoverage.InParent, history.Coverage);
        Assert.Empty(history.Commits);
    }

    [Fact]
    public async Task A_stacked_branch_is_measured_against_its_parent_and_not_against_main()
    {
        var p1 = _repo.Commit("p1", _repo.First);
        var c1 = _repo.Commit("c1", p1);
        _repo.Branch("parent", p1);
        _repo.CheckOut("child", c1);

        var history = await ReadAsync(new() { ParentBranch = "parent", RecordedBaseSha = p1 });

        Assert.Equal([c1], Shas(history));
        Assert.Equal("refs/heads/parent", history.ParentRef);
    }

    [Fact]
    public async Task A_stacked_branch_whose_parent_was_deleted_does_not_take_over_the_parents_commits()
    {
        var p1 = _repo.Commit("p1", _repo.First);
        var c1 = _repo.Commit("c1", p1);
        _repo.CheckOut("child", c1);

        var withBase = await ReadAsync(new() { ParentBranch = "parent", RecordedBaseSha = p1 });
        var withoutBase = await ReadAsync(new() { ParentBranch = "parent" });
        var withForeignBase = await ReadAsync(new() { ParentBranch = "parent", RecordedBaseSha = _repo.Commit("rewritten", _repo.First) });

        Assert.Equal([c1], Shas(withBase));
        Assert.Equal((GitHistoryCoverage.Complete, GitHistoryRangePolicy.RecordedBase), (withBase.Coverage, withBase.RangePolicy));
        Assert.Null(withBase.ParentRef);
        Assert.Contains("since the branch was created", withBase.Reason);
        foreach (var unknown in new[] { withoutBase, withForeignBase })
        {
            Assert.Empty(unknown.Commits);
            Assert.Equal((GitHistoryCoverage.ParentMissing, GitHistoryRangePolicy.None), (unknown.Coverage, unknown.RangePolicy));
            Assert.Equal("The parent branch parent is not in this repository.", unknown.Reason);
        }
    }

    [Theory]
    [InlineData("--upload-pack=x")]
    [InlineData("a..b")]
    [InlineData("with space")]
    public async Task A_parent_name_that_is_no_ref_name_is_a_parent_that_is_not_there(string name)
    {
        _repo.CheckOut("feature", _repo.Commit("f1", _repo.First));

        var history = await ReadAsync(new() { ParentBranch = name });

        Assert.Equal(GitHistoryCoverage.ParentMissing, history.Coverage);
    }

    [Fact]
    public async Task A_branch_without_a_recorded_parent_is_measured_against_the_default_branch_of_origin()
    {
        var d1 = _repo.Commit("d1", _repo.First);
        var f1 = _repo.Commit("f1", d1);
        _repo.Branch("origin/develop", d1);
        _repo.Git("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/develop");
        _repo.CheckOut("feature", f1);

        var history = await ReadAsync();

        Assert.Equal([f1], Shas(history));
        Assert.Equal((GitHistoryRangePolicy.ParentBranch, GitHistoryParentSource.DetectedDefault), (history.RangePolicy, history.ParentSource));
        Assert.Equal("refs/remotes/origin/develop", history.ParentRef);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_default_branch_on_origin_the_local_main_is_the_default_branch(bool originHasOtherBranches)
    {
        _repo.DeleteRef("refs/remotes/origin/main");
        if (originHasOtherBranches)
            _repo.Branch("origin/release", _repo.First);
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.CheckOut("feature", f1);

        var history = await ReadAsync();

        Assert.Equal([f1], Shas(history));
        Assert.Equal("refs/heads/main", history.ParentRef);
    }

    [Fact]
    public async Task A_branch_with_no_parent_and_no_default_branch_says_so()
    {
        _repo.DeleteRef("refs/remotes/origin/main");
        _repo.CheckOut("feature", _repo.Commit("f1", _repo.First));
        _repo.DeleteRef("refs/heads/main");

        var history = await ReadAsync();

        Assert.Equal(GitHistoryCoverage.ParentMissing, history.Coverage);
        Assert.Empty(history.Commits);
    }

    [Fact]
    public async Task The_default_branch_shows_a_window_whose_anchor_stays_until_the_limit()
    {
        var ranges = new BranchRangeResolver(_repo.Access) { RecentWindowSize = 3, RecentWindowLimit = 5 };
        var line = new List<string> { _repo.First };
        for (var i = 1; i <= 5; i++)
            line.Add(_repo.Commit("m" + i, line[^1]));
        _repo.CheckOut("main", line[5]);

        var first = await ReadAsync(ranges: ranges);
        Assert.Equal(GitHistoryRangePolicy.RecentWindow, first.RangePolicy);
        Assert.Equal((line[2], GitHistoryCoverage.Complete), (first.StickyAnchorSha, first.Coverage));
        Assert.Equal([line[5], line[4], line[3]], Shas(first));

        // Not pushed yet, then pushed: neither the anchor nor the key moves.
        _repo.Git("push", "-q", "origin", "main");
        var pushed = await ReadAsync(new() { StickyAnchorSha = first.StickyAnchorSha, KnownRangeKey = first.RangeKey }, ranges);
        Assert.True(pushed.NotModified);
        Assert.Equal(line[2], pushed.StickyAnchorSha);

        // Two more commits: five lie after the anchor, which is the limit.
        line.Add(_repo.Commit("m6", line[^1]));
        line.Add(_repo.Commit("m7", line[^1]));
        _repo.Branch("main", line[7]);
        var grown = await ReadAsync(new() { StickyAnchorSha = first.StickyAnchorSha }, ranges);
        Assert.Equal(line[2], grown.StickyAnchorSha);
        Assert.Equal(5, grown.Commits.Count);

        line.Add(_repo.Commit("m8", line[^1]));
        _repo.Branch("main", line[8]);
        var moved = await ReadAsync(new() { StickyAnchorSha = first.StickyAnchorSha }, ranges);
        Assert.Equal(line[5], moved.StickyAnchorSha);
        Assert.Equal([line[8], line[7], line[6]], Shas(moved));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(201)]
    public async Task The_window_has_an_anchor_from_the_201st_commit_on(int commits)
    {
        var tip = _repo.First;
        for (var i = 1; i < commits; i++)
            tip = _repo.Commit("m" + i, _ => { }, tip);
        _repo.CheckOut("main", tip);

        var history = await ReadAsync();

        Assert.Equal(200, history.Commits.Count);
        Assert.Equal(commits == 200 ? null : _repo.First, history.StickyAnchorSha);
        Assert.Equal(commits == 200 ? [] : [_repo.First], history.ExcludedShas);
    }

    [Fact]
    public async Task The_window_ignores_an_anchor_that_is_not_on_the_first_parent_line()
    {
        var side = _repo.Commit("side", _repo.First);
        var m1 = _repo.Commit("m1", _repo.First);
        var merge = _repo.Merge(m1, side);
        _repo.CheckOut("main", merge);

        var history = await ReadAsync(new() { StickyAnchorSha = side }, new BranchRangeResolver(_repo.Access) { RecentWindowSize = 2, RecentWindowLimit = 5 });

        Assert.Equal(_repo.First, history.StickyAnchorSha);
        Assert.Equal(new[] { merge, m1, side }.Order(), Shas(history).Order());
        Assert.Empty(history.IntegrationMergeShas);
    }

    [Fact]
    public async Task A_default_branch_shorter_than_the_window_shows_its_root_commit_with_every_file_added()
    {
        var history = await ReadAsync();

        var root = Assert.Single(history.Commits);
        Assert.Equal((_repo.First, 0), (root.Sha, root.Parents.Count));
        var file = Assert.Single(root.Files);
        Assert.Equal((GitChangeKind.Added, "README.md"), (file.Kind, file.Path));
        Assert.Null(history.StickyAnchorSha);
        Assert.Empty(history.ExcludedShas);
        Assert.Equal(GitHistoryCoverage.Complete, history.Coverage);
    }

    [Fact]
    public async Task A_pinned_checkout_has_no_commits_until_one_is_made_on_the_detached_head()
    {
        _repo.Detach(_repo.First);
        var request = new GitBranchHistoryRequest { IsPinned = true, RecordedBaseSha = _repo.First };
        var quiet = await ReadAsync(request);
        Assert.Equal(0, _repo.Processes.Count);

        var d1 = _repo.Commit("d1", _repo.First);
        _repo.Detach(d1);
        var worked = await ReadAsync(request);

        Assert.Empty(quiet.Commits);
        Assert.Equal((GitHistoryCoverage.Complete, GitHistoryRangePolicy.PinnedBase), (quiet.Coverage, quiet.RangePolicy));
        Assert.Null(quiet.BranchName);
        Assert.Equal([d1], Shas(worked));
        Assert.Equal(GitHistoryRangePolicy.PinnedBase, worked.RangePolicy);
        Assert.NotEqual(quiet.RangeKey, worked.RangeKey);
    }

    [Fact]
    public async Task A_detached_head_uses_the_recorded_base_or_says_that_nothing_is_known()
    {
        var d1 = _repo.Commit("d1", _repo.First);
        _repo.Detach(d1);

        var known = await ReadAsync(new() { RecordedBaseSha = _repo.First, ParentBranch = "main" });
        var unknown = await ReadAsync();
        var pinnedUnknown = await ReadAsync(new() { IsPinned = true });

        Assert.Equal([d1], Shas(known));
        Assert.Equal(GitHistoryRangePolicy.RecordedBase, known.RangePolicy);
        Assert.Equal((GitHistoryCoverage.Detached, GitHistoryRangePolicy.None), (unknown.Coverage, unknown.RangePolicy));
        Assert.Equal(GitHistoryCoverage.Detached, pinnedUnknown.Coverage);
        Assert.All([unknown, pinnedUnknown], h => Assert.Empty(h.Commits));
        Assert.All([unknown, pinnedUnknown], h => Assert.NotNull(h.Reason));
    }

    [Fact]
    public async Task A_pin_that_cannot_be_used_says_why()
    {
        var other = _repo.Commit("other", _repo.First);
        _repo.Detach(_repo.Commit("d1", _repo.First));
        var missing = new string('a', 40);

        async Task<string?> ReasonFor(string? sha)
        {
            var history = await ReadAsync(new() { IsPinned = true, RecordedBaseSha = sha });
            Assert.Equal((GitHistoryCoverage.Detached, 0), (history.Coverage, history.Commits.Count));
            return history.Reason;
        }

        Assert.StartsWith("The commit this checkout was pinned at is not known,", await ReasonFor(null));
        Assert.StartsWith("The commit this checkout was pinned at (aaaaaaa) is not in this repository,", await ReasonFor(missing));
        Assert.StartsWith($"The checked-out commit is not based on the commit this checkout was pinned at ({other[..7]}),", await ReasonFor(other));
    }

    [Fact]
    public async Task A_branch_recorded_as_its_own_parent_is_measured_against_the_default_branch()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.CheckOut("feature", f1);
        var branch = await ReadAsync(new() { ParentBranch = "origin/feature" });
        _repo.CheckOut("main", f1);
        var main = await ReadAsync(new() { ParentBranch = "main" });

        Assert.Equal([f1], Shas(branch));
        Assert.Equal((GitHistoryRangePolicy.ParentBranch, GitHistoryParentSource.DetectedDefault), (branch.RangePolicy, branch.ParentSource));
        Assert.Equal(GitHistoryRangePolicy.RecentWindow, main.RangePolicy);
        Assert.Equal([f1, _repo.First], Shas(main));
    }

    [Theory]
    [InlineData("MERGE_HEAD")]
    [InlineData("CHERRY_PICK_HEAD")]
    [InlineData("rebase-merge/interactive")]
    [InlineData("rebase-merge/head-name")]
    [InlineData("rebase-apply/rebasing")]
    [InlineData("rebase-apply/next")]
    [InlineData("REVERT_HEAD")]
    [InlineData("REVERT_HEAD", "sequencer/todo")]
    [InlineData("CHERRY_PICK_HEAD", "sequencer/todo")]
    [InlineData("MERGE_HEAD", null, true)]
    [InlineData("rebase-merge/interactive", null, true)]
    [InlineData("REVERT_HEAD", null, true)]
    public async Task An_operation_in_progress_defers_the_read(string marker, string? second = null, bool inLinkedWorktree = false)
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var checkout = _repo.Path;
        if (inLinkedWorktree)
        {
            _repo.Branch("feature", f1);
            checkout = Path.Combine(_repo.Root, "worktree");
            _repo.Git("worktree", "add", "-q", checkout, "feature");
        }
        else
        {
            _repo.CheckOut("feature", f1);
        }

        foreach (var name in new[] { marker, second }.OfType<string>())
        {
            var path = Path.Combine(checkout, HistoryRepository.GitIn(checkout, "rev-parse", "--git-path", name).Trim());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, _repo.First + "\n");
        }

        var history = await _repo.Reader().GetBranchHistoryAsync(checkout, new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal((GitHistoryCoverage.Deferred, ""), (history.Coverage, history.RangeKey));
        Assert.False(history.NotModified);
        Assert.Empty(history.Commits);
        Assert.Equal(0, _repo.Processes.Count);
    }

    [Fact]
    public async Task An_unborn_branch_has_a_name_and_no_commits()
    {
        _repo.Git("symbolic-ref", "HEAD", "refs/heads/empty");

        var history = await ReadAsync(new() { ParentBranch = "main" });

        Assert.Equal((GitHistoryCoverage.Unborn, "empty"), (history.Coverage, history.BranchName));
        Assert.Null(history.HeadSha);
        Assert.Empty(history.Commits);
    }

    [Fact]
    public async Task An_unrelated_root_commit_in_the_range_is_listed_with_its_files()
    {
        var root = _repo.Commit("other root");
        var f1 = _repo.Commit("f1", root);
        _repo.CheckOut("orphan", f1);

        var history = await ReadAsync(new() { ParentBranch = "main" });

        Assert.Equal([f1, root], Shas(history));
        Assert.Equal(GitChangeKind.Added, Assert.Single(history.Commits[1].Files).Kind);
        Assert.Equal(GitHistoryCoverage.Complete, history.Coverage);
    }

    [Fact]
    public async Task A_shallow_clone_lists_down_to_its_boundary_and_does_not_call_the_boundary_a_root()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var f2 = _repo.Commit("f2", f1);
        var f3 = _repo.Commit("f3", f2);
        _repo.CheckOut("feature", f3);
        var clone = ShallowClone(depth: 2);
        var reader = _repo.Reader();

        var history = await reader.GetBranchHistoryAsync(clone, new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal([f3, f2], Shas(history));
        Assert.Equal(GitHistoryCoverage.Shallow, history.Coverage);
        Assert.Equal("This is a shallow clone, so older commits can be missing.", history.Reason);
        Assert.Equal([f2], history.ShallowBoundaryShas);
        Assert.Equal("f3.txt", Assert.Single(history.Commits[0].Files).Path);
        Assert.Empty(history.Commits[1].Files);

        var known = await reader.GetBranchHistoryAsync(clone, new() { ParentBranch = "main", KnownRangeKey = history.RangeKey }, CancellationToken.None);
        Assert.True(known.NotModified);
        Assert.Equal(GitHistoryCoverage.Shallow, known.Coverage);
        Assert.Equal([f2], known.ShallowBoundaryShas);

        // No ref moves, but the range now has commits it did not have before.
        HistoryRepository.GitIn(clone, "fetch", "-q", "--unshallow");
        var full = await reader.GetBranchHistoryAsync(clone, new() { ParentBranch = "main", KnownRangeKey = history.RangeKey }, CancellationToken.None);
        Assert.False(full.NotModified);
        Assert.Equal([f3, f2, f1], Shas(full));
        Assert.Equal(GitHistoryCoverage.Complete, full.Coverage);
        Assert.Equal("f2.txt", Assert.Single(full.Commits[1].Files).Path);
    }

    [Fact]
    public async Task A_shallow_clone_that_holds_the_whole_range_is_complete()
    {
        var m1 = _repo.Commit("m1", _repo.First);
        var m2 = _repo.Commit("m2", m1);
        var f1 = _repo.Commit("f1", m2);
        _repo.Branch("main", m2);
        _repo.CheckOut("feature", f1);

        var history = await _repo.Reader().GetBranchHistoryAsync(ShallowClone(depth: 2), new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal([f1], Shas(history));
        Assert.Equal(GitHistoryCoverage.Complete, history.Coverage);
        Assert.Empty(history.ShallowBoundaryShas);
    }

    [Fact]
    public async Task A_range_that_joins_its_parent_below_the_boundary_is_not_called_complete()
    {
        // The clone knows the whole branch but only the tip of main, so nothing shows that First is main's too.
        var f1 = _repo.Commit("f1", _repo.First);
        var m1 = _repo.Commit("m1", _repo.First);
        var m2 = _repo.Commit("m2", m1);
        _repo.Branch("main", m2);
        _repo.CheckOut("feature", f1);
        var clone = ShallowClone(depth: 2);
        HistoryRepository.GitIn(clone, "fetch", "-q", "--depth", "5", "origin", "feature");
        Assert.Equal(m1, File.ReadAllText(Path.Combine(clone, ".git", "shallow")).Trim());

        var history = await _repo.Reader().GetBranchHistoryAsync(clone, new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal([f1, _repo.First], Shas(history));
        Assert.Equal((GitHistoryCoverage.Shallow, CanHoldCommitsOfTheParent), (history.Coverage, history.Reason));
        Assert.Empty(history.ShallowBoundaryShas);
    }

    [Fact]
    public async Task A_range_that_joins_its_parent_above_and_below_the_boundary_is_not_called_complete()
    {
        // The branch took in m2, where the clone is cut. That m1 is a commit of main too lies below the cut.
        var m1 = _repo.Commit("m1", _repo.First);
        var m2 = _repo.Commit("m2", m1);
        var f1 = _repo.Commit("f1", m1);
        _repo.Branch("main", m2);
        _repo.Branch("origin/main", m2);
        _repo.CheckOut("feature", _repo.Merge(f1, m2));
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, ".git", "shallow"), m2 + "\n");

        var history = await ReadAsync(new() { ParentBranch = "main" });

        Assert.Contains(m1, Shas(history));
        Assert.Equal((GitHistoryCoverage.Shallow, CanHoldCommitsOfTheParent), (history.Coverage, history.Reason));
    }

    [Fact]
    public async Task A_branch_that_shares_no_commit_with_a_whole_parent_is_complete_in_a_shallow_clone()
    {
        var root = _repo.Commit("other root");
        _repo.CheckOut("orphan", root);
        // The cut belongs to a branch that plays no part.
        var cut = _repo.Commit("x2", _repo.Commit("x1", _repo.First));
        _repo.Branch("unrelated", cut);
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, ".git", "shallow"), cut + "\n");

        var history = await ReadAsync(new() { ParentBranch = "main" });

        Assert.Equal([root], Shas(history));
        Assert.Equal((GitHistoryCoverage.Complete, null), (history.Coverage, history.Reason));
    }

    [Fact]
    public async Task A_shallow_worktree_reads_the_boundary_of_the_common_folder()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var f2 = _repo.Commit("f2", f1);
        _repo.CheckOut("feature", f2);
        var clone = ShallowClone(depth: 1);
        var worktree = Path.Combine(_repo.Root, "worktree");
        HistoryRepository.GitIn(clone, "worktree", "add", "-q", "-b", "other", worktree, "origin/feature");
        Assert.True(File.Exists(Path.Combine(worktree, ".git")));

        var history = await _repo.Reader().GetBranchHistoryAsync(worktree, new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal("other", history.BranchName);
        Assert.Equal([f2], history.ShallowBoundaryShas);
        Assert.Empty(Assert.Single(history.Commits).Files);
    }

    [Fact]
    public async Task A_missing_checkout_is_unavailable_and_not_empty()
    {
        var history = await _repo.Reader().GetBranchHistoryAsync(Path.Combine(_repo.Root, "gone"), new(), CancellationToken.None);

        Assert.Equal((GitHistoryCoverage.Unavailable, ""), (history.Coverage, history.RangeKey));
        Assert.NotNull(history.Reason);
    }

    /// <summary>A clone of the history drawn so far, on <c>feature</c>, with a limited depth per branch.</summary>
    private string ShallowClone(int depth)
    {
        _repo.Git("push", "-q", "--force", "origin", "main", "feature");
        HistoryRepository.GitIn(_repo.Root, "clone", "-q", "--no-single-branch", "--depth", depth.ToString(), "--branch", "feature", new Uri(_repo.OriginPath).AbsoluteUri, "shallow");
        return Path.Combine(_repo.Root, "shallow");
    }
}
