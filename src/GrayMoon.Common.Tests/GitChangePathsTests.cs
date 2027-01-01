using GrayMoon.Common.Git;

namespace GrayMoon.Common.Tests;

public sealed class GitChangePathsTests
{
    [Theory]
    [InlineData(GitChangeKind.None, GitChangeKind.Modified, true)]
    [InlineData(GitChangeKind.None, GitChangeKind.Untracked, true)]
    [InlineData(GitChangeKind.Added, GitChangeKind.None, true)]
    [InlineData(GitChangeKind.None, GitChangeKind.Deleted, false)]
    [InlineData(GitChangeKind.Modified, GitChangeKind.Deleted, false)]
    [InlineData(GitChangeKind.Deleted, GitChangeKind.None, false)]
    // Deleted in the index, and a new file with the name is there.
    [InlineData(GitChangeKind.Deleted, GitChangeKind.Untracked, true)]
    public void An_entry_has_a_file_unless_it_is_deleted(GitChangeKind index, GitChangeKind worktree, bool hasFile)
    {
        var entry = new GitChangeEntry { Path = "a.txt", IndexChange = index, WorktreeChange = worktree };

        Assert.Equal(hasFile, GitChangePaths.HasFile(entry));
        Assert.False(GitChangePaths.HasFile(entry with { IsSubmodule = true }));
        // Only the disk knows.
        Assert.True(GitChangePaths.HasFile(entry with { IsConflicted = true }));
    }

    [Theory]
    [InlineData(10, 10, false)]
    [InlineData(10, 11, true)]
    [InlineData(0, 1_000_000, false)]
    public void A_scan_is_refused_above_the_limit_when_there_is_one(int limit, int changes, bool isAbove) =>
        Assert.Equal(isAbove, new GitChangesOptions { MaxChangesPerSnapshot = limit }.IsAboveSnapshotLimit(changes));
}
