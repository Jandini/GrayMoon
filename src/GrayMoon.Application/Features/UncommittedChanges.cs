namespace GrayMoon.Application.Features;

/// <summary>
/// The uncommitted changes of a worktree as its review read them, for a person or an agent who decides about losing them.
/// Whoever has none of these (null) does not know the changes; that is never the same as "nothing".
/// </summary>
/// <param name="PathCount">Every changed path, with each untracked file counted.</param>
/// <param name="Entries">Some of them, those that exist nowhere else first. The paths are for display only.</param>
public sealed record UncommittedChanges(int PathCount, IReadOnlyList<UncommittedChange> Entries)
{
    /// <summary>How many are named at once, to a person before the rest is asked for and to an agent.</summary>
    public const int FirstCount = 5;

    private const string FilesThatGitDoesNotShow = "files that Git ignores, such as build output or local settings, and files that Git was told not to check for changes.";
    private const string IgnoredFilesOfOneFolder = "eleted with the folder too: " + FilesThatGitDoesNotShow;
    private const string IgnoredFiles = "eleted with the folders too: " + FilesThatGitDoesNotShow
        + " GrayMoon's own folder .graymoon, with any notes kept there, is deleted too.";

    /// <summary>What no list of changes has, said wherever a person or an agent decides about removing a Feature.</summary>
    public const string IgnoredFilesNote = "D" + IgnoredFiles;

    /// <summary><see cref="IgnoredFilesNote"/> next to a list of the changes.</summary>
    public const string IgnoredFilesNotListedNote = "Not listed, but d" + IgnoredFiles;

    /// <summary><see cref="IgnoredFilesNote"/> for one worktree outside GrayMoon's Features: one folder, and nothing of GrayMoon's own in it.</summary>
    public const string WorktreeIgnoredFilesNote = "D" + IgnoredFilesOfOneFolder;

    /// <summary><see cref="WorktreeIgnoredFilesNote"/> next to a list of the changes.</summary>
    public const string WorktreeIgnoredFilesNotListedNote = "Not listed, but d" + IgnoredFilesOfOneFolder;

    /// <summary>For a worktree whose folder is gone: the index is in git's entry for it, so what was staged goes when that entry is removed. A removal can be refused (a drive that is not connected, a folder that was moved) and keeps it. Each place says so and names the entry after it.</summary>
    public const string StagedInMissingFolderGoWith = "changes that were staged in it, if there are any, go with";

    /// <summary>A repository of its own comes first: it stops the removal, so it is never behind a closed line.</summary>
    public IReadOnlyList<UncommittedChange> Entries { get; init; } = [.. (Entries ?? []).OrderBy(c => c.Kind == "nestedRepository" ? 0 : 1)];

    /// <summary>How many of the changed paths no one of <paramref name="shown"/> stands for.</summary>
    public int CountWithout(IEnumerable<UncommittedChange> shown) => Math.Max(0, PathCount - shown.Sum(c => c.FileCount));

    /// <summary>3: "notes/" (2 files, exist nowhere else) and 1 more, for an agent.</summary>
    public string Describe()
    {
        var first = Entries.Take(FirstCount).ToList();
        var more = CountWithout(first);
        return $"{PathCount}: {string.Join(", ", first.Select(c => $"{AgentText.FileName(c.Path)} ({c.What}{(c.OldPath is null ? "" : $" from {AgentText.FileName(c.OldPath)}")})"))}{(more > 0 ? $" and {more} more" : "")}";
    }
}

/// <param name="Path">Relative to the repository, with <c>/</c>; a folder ends with one.</param>
/// <param name="Kind">The Worker's word for the change; one this App does not know is only "changed".</param>
/// <param name="FileCount">How many of the counted paths this entry stands for.</param>
public sealed record UncommittedChange(string Path, string Kind, int FileCount = 1, string? OldPath = null)
{
    /// <summary>No commit has any version of it, so nothing brings it back.</summary>
    public bool ExistsNowhereElse => Kind is "untracked" or "untrackedFolder" or "added";

    /// <summary>What happened to it. A nested repository is never deleted: the Worker refuses the removal of the folder around it. A link to one looks the same in the review; it does not stop the removal, and what it points to stays (measured).</summary>
    public string What => Kind switch
    {
        "untracked" => "new, exists nowhere else",
        "untrackedFolder" => FileCount == 1 ? "1 file, exists nowhere else" : $"{FileCount} files, exist nowhere else",
        "nestedRepository" => "a repository of its own, move it out first: the folder is kept until then (if it is a link, only the link is deleted)",
        "added" => "added, exists nowhere else",
        "modified" or "deleted" or "renamed" or "copied" or "conflicted" => Kind,
        _ => "changed",
    };
}
