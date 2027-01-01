using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Tests.Changes;

public class GitChangesSummaryStatsTests
{
    [Fact]
    public void Null_view_is_empty()
    {
        var stats = GitChangesSummaryStats.From(null);

        Assert.Empty(stats.Kinds);
        Assert.Equal(0, stats.Insertions);
        Assert.Equal(0, stats.Deletions);
        Assert.False(stats.HasLineStats);
    }

    [Fact]
    public void Unstaged_modified_counts_as_M()
    {
        var stats = FromEntries(Entry("a.cs", worktree: GitChangeKind.Modified));

        var chip = Assert.Single(stats.Kinds);
        Assert.Equal("M", chip.Letter);
        Assert.Equal("modified", chip.StatusClass);
        Assert.Equal(1, chip.Count);
    }

    [Fact]
    public void Staging_a_changed_file_removes_it_from_kind_chips()
    {
        var before = FromEntries(Entry("a.cs", worktree: GitChangeKind.Modified));
        Assert.Equal(1, Assert.Single(before.Kinds).Count);

        var after = FromEntries(Entry("a.cs", index: GitChangeKind.Modified));
        Assert.Empty(after.Kinds);

        var unstaged = FromEntries(Entry("a.cs", worktree: GitChangeKind.Modified));
        Assert.Equal("M", Assert.Single(unstaged.Kinds).Letter);
    }

    [Fact]
    public void Staged_only_added_is_hidden_until_unstaged()
    {
        var stats = FromEntries(Entry("a.cs", index: GitChangeKind.Added));

        Assert.Empty(stats.Kinds);
    }

    [Fact]
    public void File_with_both_index_and_worktree_counts_the_changed_side()
    {
        var stats = FromEntries(Entry("a.cs", index: GitChangeKind.Added, worktree: GitChangeKind.Modified));

        Assert.Equal("M", Assert.Single(stats.Kinds).Letter);
    }

    [Fact]
    public void Conflict_counts_as_U_even_when_worktree_is_modified()
    {
        var stats = FromEntries(new WorkspaceGitChangeEntryView
        {
            Path = "a.cs",
            IndexChange = GitChangeKind.Unmerged,
            WorktreeChange = GitChangeKind.Modified,
            IsConflicted = true,
        });

        var chip = Assert.Single(stats.Kinds);
        Assert.Equal("U", chip.Letter);
        Assert.Equal("conflict", chip.StatusClass);
    }

    [Fact]
    public void Untracked_counts_on_the_A_chip()
    {
        var stats = FromEntries(Entry("new.cs", worktree: GitChangeKind.Untracked));

        var chip = Assert.Single(stats.Kinds);
        Assert.Equal("A", chip.Letter);
        Assert.Equal("added", chip.StatusClass);
    }

    [Fact]
    public void Zero_count_kinds_are_hidden_and_display_order_is_M_A_D_R_C_U_T()
    {
        var stats = FromEntries(
            Entry("m.cs", worktree: GitChangeKind.Modified),
            Entry("t.cs", worktree: GitChangeKind.TypeChanged),
            Entry("r.cs", worktree: GitChangeKind.Renamed),
            Entry("a.cs", worktree: GitChangeKind.Added));

        Assert.Equal(["M", "A", "R", "T"], stats.Kinds.Select(k => k.Letter).ToArray());
    }

    [Fact]
    public void Line_totals_sum_across_repositories_and_leave_out_one_without_changed_files()
    {
        var view = new WorkspaceGitChangesView
        {
            WorkspaceId = 1,
            Repositories =
            [
                RepoWithLines(1, "a", 10, 2, changedCount: 1),
                RepoWithLines(2, "b", null, null),
                RepoWithLines(3, "c", 1, 4, changedCount: 1),
            ],
        };

        var stats = GitChangesSummaryStats.From(view);

        Assert.Equal(11, stats.Insertions);
        Assert.Equal(6, stats.Deletions);
        Assert.True(stats.HasLineStats);
    }

    /// <summary>The header added 0 for a repository that nobody had counted, and the sum was too low (C1-1, C1-4).</summary>
    [Fact]
    public void One_repository_without_numbers_removes_the_sum()
    {
        var stats = GitChangesSummaryStats.From(View(
            RepoWithLines(1, "a", 10, 2, changedCount: 1),
            RepoWithLines(2, "b", null, null, changedCount: 1)));

        Assert.False(stats.HasLineStats);
        Assert.Equal((0, 0), (stats.Insertions, stats.Deletions));
    }

    /// <summary>Numbers of files that are not there any more belong to nothing that the header shows.</summary>
    [Fact]
    public void Leftover_lines_of_a_repository_without_changed_files_are_not_added()
    {
        var stats = GitChangesSummaryStats.From(View(
            RepoWithLines(1, "a", 10, 2, changedCount: 1),
            RepoWithLines(2, "b", 100, 100)));

        Assert.Equal((10, 2), (stats.Insertions, stats.Deletions));
    }

    [Fact]
    public void Line_totals_use_unstaged_fields_only()
    {
        var view = new WorkspaceGitChangesView
        {
            WorkspaceId = 1,
            Repositories =
            [
                RepoWithLines(1, "a", 10, 2, stagedInsertions: 4, stagedDeletions: 1, changedCount: 1),
            ],
        };

        var stats = GitChangesSummaryStats.From(view);
        Assert.Equal(10, stats.Insertions);
        Assert.Equal(2, stats.Deletions);
        Assert.True(stats.HasLineStats);
    }

    [Fact]
    public void Zero_line_stats_are_hidden()
    {
        var view = new WorkspaceGitChangesView
        {
            WorkspaceId = 1,
            Repositories = [RepoWithLines(1, "a", 0, 0, changedCount: 1)],
        };

        var stats = GitChangesSummaryStats.From(view);

        Assert.False(stats.HasLineStats);
        Assert.Equal(0, stats.Insertions);
        Assert.Equal(0, stats.Deletions);
    }

    /// <summary>The two numbers were 10 and 2 here, and only hidden. They belong to no file that is shown, so they are not in the sum either.</summary>
    [Fact]
    public void Leftover_line_stats_are_hidden_when_nothing_is_changed()
    {
        var view = new WorkspaceGitChangesView
        {
            WorkspaceId = 1,
            Repositories = [RepoWithLines(1, "a", 10, 2)],
        };

        var stats = GitChangesSummaryStats.From(view);

        Assert.False(stats.HasLineStats);
        Assert.Equal(0, stats.Insertions);
        Assert.Equal(0, stats.Deletions);
        Assert.Null(stats.LinesNote);
    }

    [Fact]
    public void While_one_repository_is_counted_the_header_says_that_and_names_only_it()
    {
        var stats = GitChangesSummaryStats.From(
            View(Without(1, "a", reason: GitLineStatsReasons.NumstatFailed), Without(2, "b"), RepoWithLines(3, "c", 5, 5, changedCount: 1)),
            Counting(2, 3));

        Assert.Equal(new GitChangesLinesNote("counting lines", "The lines are being counted: b"), stats.LinesNote);
        Assert.False(stats.HasLineStats);
    }

    /// <summary>Numbers that are there stay while the repository is counted again, and files that are staged need no numbers.</summary>
    [Fact]
    public void A_count_of_a_repository_that_needs_none_is_not_said()
    {
        var stats = GitChangesSummaryStats.From(View(RepoWithLines(1, "a", 5, 1, changedCount: 1), RepoWithLines(2, "b", null, null)), Counting(1, 2));

        Assert.Equal((5, 1, true), (stats.Insertions, stats.Deletions, stats.HasLineStats));
        Assert.Null(stats.LinesNote);
    }

    [Fact]
    public void All_zero_says_nothing() =>
        Assert.Null(GitChangesSummaryStats.From(View(RepoWithLines(1, "a", 0, 0, changedCount: 1))).LinesNote);

    /// <summary>The first reason that is true is said: that of the count itself, then the read, then what keeps a count from starting.</summary>
    [Theory]
    [InlineData(GitLineStatsReasons.NewFileNotRead, true, true, true, "A new file could not be read")]
    [InlineData(GitLineStatsReasons.LineCountTimedOut, true, true, true, "The count of the new files took too long")]
    [InlineData(GitLineStatsReasons.NumstatFailed, true, true, true, "The count failed")]
    [InlineData(null, true, true, true, "The repository could not be read")]
    [InlineData(null, false, true, true, "Monitoring is paused while GrayMoon creates or removes folders")]
    [InlineData(null, false, false, true, "The Worker is not connected")]
    [InlineData(null, false, false, false, "Not counted yet")]
    public void The_reason_is_in_the_title(string? reason, bool hasReadFailed, bool isPaused, bool isWorkerAway, string expected)
    {
        var status = GitChangesLineCountStatus.Idle with { IsPaused = isPaused, IsWorkerAway = isWorkerAway };

        var note = GitChangesSummaryStats.From(View(Without(1, "a", reason, hasReadFailed ? "Failed" : null)), status).LinesNote;

        Assert.Equal(new GitChangesLinesNote("lines not read", expected + ": a"), note);
    }

    /// <summary>Its numbers are those of the last good read, and the files can be others by now.</summary>
    [Theory]
    [InlineData("Failed", null)]
    [InlineData(null, "The HEAD is damaged.")]
    public void Old_numbers_of_a_repository_whose_last_read_failed_are_not_known(string? code, string? message)
    {
        var view = View(
            RepoWithLines(1, "a", 10, 2, changedCount: 1),
            RepoWithLines(2, "b", 5, 5, changedCount: 1) with { LastErrorCode = code, LastErrorMessage = message });

        var stats = GitChangesSummaryStats.From(view, GitChangesLineCountStatus.Idle with { IsDoubtShown = true });
        Assert.Equal((0, 0, false), (stats.Insertions, stats.Deletions, stats.HasLineStats));
        Assert.Null(stats.LinesNote);

        Assert.Equal("The repository could not be read: b", GitChangesSummaryStats.From(view).LinesNote?.Title);
    }

    /// <summary>"1 not known" in the same header has the same reason in its tooltip. What only the count knows is still said.</summary>
    [Fact]
    public void A_reason_that_the_header_gives_already_is_not_said_again()
    {
        var away = GitChangesLineCountStatus.Idle with { IsWorkerAway = true, IsDoubtShown = true };
        Assert.Null(GitChangesSummaryStats.From(View(Without(1, "a")), away).LinesNote);
        Assert.Null(GitChangesSummaryStats.From(View(Without(1, "a")), away with { IsPaused = true }).LinesNote);

        var failed = View(Without(1, "a", error: "Failed"));
        Assert.Null(GitChangesSummaryStats.From(failed, GitChangesLineCountStatus.Idle with { IsDoubtShown = true }).LinesNote);
        Assert.False(GitChangesSummaryStats.From(failed, GitChangesLineCountStatus.Idle with { IsDoubtShown = true }).HasLineStats);

        var both = View(Without(1, "a", error: "Failed"), Without(2, "b", GitLineStatsReasons.NumstatFailed));
        Assert.Equal("The count failed: b", GitChangesSummaryStats.From(both, away).LinesNote?.Title);
        Assert.Equal("Not counted yet: a", GitChangesSummaryStats.From(View(Without(1, "a")), GitChangesLineCountStatus.Idle with { IsDoubtShown = true }).LinesNote?.Title);
    }

    [Theory]
    [InlineData(3, "Not counted yet: r1, r2, r3")]
    [InlineData(4, "Not counted yet: r1, r2, r3 and 1 other")]
    [InlineData(6, "Not counted yet: r1, r2, r3 and 3 others")]
    public void At_most_three_repositories_are_named(int repositories, string expected)
    {
        var view = View([.. Enumerable.Range(1, repositories).Select(i => Without(i, $"r{i}"))]);

        Assert.Equal(expected, GitChangesSummaryStats.From(view).LinesNote?.Title);
        Assert.Equal(expected.Replace("Not counted yet", "The lines are being counted"),
            GitChangesSummaryStats.From(view, Counting([.. Enumerable.Range(1, repositories)])).LinesNote?.Title);
    }

    [Fact]
    public void Each_reason_has_its_line()
    {
        var view = View(
            Without(1, "a", GitLineStatsReasons.NumstatFailed), Without(2, "b"), Without(3, "c", GitLineStatsReasons.NumstatFailed),
            Without(4, "d", GitLineStatsReasons.NewFileNotRead));

        Assert.Equal(
            string.Join(Environment.NewLine, "The count failed: a, c", "Not counted yet: b", "and 1 other"),
            GitChangesSummaryStats.From(view).LinesNote?.Title);
    }

    [Fact]
    public void The_kinds_of_files_stay_without_numbers()
    {
        var view = View(Repo(1, "a", Entry("a.cs", worktree: GitChangeKind.Modified)) with { ChangedCount = 1 });

        var stats = GitChangesSummaryStats.From(view);

        Assert.Equal("M", Assert.Single(stats.Kinds).Letter);
        Assert.Equal("lines not read", stats.LinesNote?.Text);
    }

    [Fact]
    public void Copied_and_deleted_use_tree_status_classes()
    {
        var stats = FromEntries(
            Entry("c.cs", worktree: GitChangeKind.Copied),
            Entry("d.cs", worktree: GitChangeKind.Deleted));

        Assert.Equal("modified", stats.Kinds.Single(k => k.Letter == "C").StatusClass);
        Assert.Equal("deleted", stats.Kinds.Single(k => k.Letter == "D").StatusClass);
    }

    private static WorkspaceGitChangesView View(params WorkspaceGitChangesRepositoryView[] repositories) =>
        new() { WorkspaceId = 1, Repositories = repositories };

    private static WorkspaceGitChangesRepositoryView Without(int id, string name, string? reason = null, string? error = null) =>
        RepoWithLines(id, name, null, null, changedCount: 1) with { LineStatsReason = reason, LastErrorCode = error };

    private static GitChangesLineCountStatus Counting(params int[] repositoryIds) => new(repositoryIds.ToHashSet());

    private static GitChangesSummaryStats FromEntries(params WorkspaceGitChangeEntryView[] entries)
    {
        var view = new WorkspaceGitChangesView
        {
            WorkspaceId = 1,
            Repositories = [Repo(1, "repo", entries)],
        };
        return GitChangesSummaryStats.From(view);
    }

    private static WorkspaceGitChangeEntryView Entry(
        string path,
        GitChangeKind index = GitChangeKind.None,
        GitChangeKind worktree = GitChangeKind.None) => new()
    {
        Path = path,
        IndexChange = index,
        WorktreeChange = worktree,
    };

    private static WorkspaceGitChangesRepositoryView Repo(int id, string name, params WorkspaceGitChangeEntryView[] changes) => new()
    {
        WorkspaceRepositoryId = id,
        RepositoryId = id,
        RepositoryName = name,
        Changes = changes,
    };

    private static WorkspaceGitChangesRepositoryView RepoWithLines(
        int id,
        string name,
        int? insertions,
        int? deletions,
        int? stagedInsertions = null,
        int? stagedDeletions = null,
        int changedCount = 0) => new()
    {
        WorkspaceRepositoryId = id,
        RepositoryId = id,
        RepositoryName = name,
        Insertions = insertions,
        Deletions = deletions,
        StagedInsertions = stagedInsertions,
        StagedDeletions = stagedDeletions,
        ChangedCount = changedCount,
        Changes = [],
    };
}
