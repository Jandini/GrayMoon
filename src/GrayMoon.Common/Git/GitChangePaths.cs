namespace GrayMoon.Common.Git;

/// <summary>How long a list of changed files can be and still be given file by file. The Worker and the App have to agree on it.</summary>
public static class GitChangePaths
{
    public const int MostListed = 1500;

    /// <summary>The paths of a scan. Git reports a path twice when it was deleted in the index and is still in the folder.</summary>
    public static int Count(IReadOnlyList<GitChangeEntry> changes) =>
        changes.Select(c => c.Path).Distinct(StringComparer.Ordinal).Count();
}
