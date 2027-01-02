namespace GrayMoon.Common.Git;

/// <summary>What the Worker and the App have to agree on about a list of changed files.</summary>
public static class GitChangePaths
{
    /// <summary>How long a list can be and still be given file by file, with stamps.</summary>
    public const int MostListed = 1500;

    /// <summary>The paths of a scan. Git reports a path twice when it was deleted in the index and is still in the folder.</summary>
    public static int Count(IReadOnlyList<GitChangeEntry> changes) =>
        changes.Select(c => c.Path).Distinct(StringComparer.Ordinal).Count();

    /// <summary>A repository of its own in the folder, which Git lists as one new folder. It adds no line, whatever is in it.</summary>
    public static bool IsInnerRepository(GitChangeEntry entry) => !entry.IsTracked && entry.Path.EndsWith('/');

    /// <summary>
    /// Whether the entry is about a file on the disk, which can have a stamp. A path deleted in the index can still be in the folder; that file has an
    /// entry of its own. In a conflict the same letters say which side deleted it, so there only the disk knows.
    /// </summary>
    public static bool HasFile(GitChangeEntry entry) =>
        !entry.IsSubmodule
        && (entry.IsConflicted
            || (entry.WorktreeChange != GitChangeKind.Deleted
                && (entry.IndexChange, entry.WorktreeChange) != (GitChangeKind.Deleted, GitChangeKind.None)));
}
