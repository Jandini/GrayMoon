namespace GrayMoon.Worker.Models;

/// <summary>What a forced removal of a worktree would discard, for a person to read.</summary>
/// <param name="PathCount">All changed paths, each untracked file counted.</param>
/// <param name="Entries">The first ones: those that exist nowhere else come first.</param>
public sealed record UncommittedChanges(int PathCount, IReadOnlyList<UncommittedChange> Entries);

/// <param name="Path">Relative to the worktree, with <c>/</c>, safe to show. A folder ends in <c>/</c>.</param>
/// <param name="Kind">One of the constants of <see cref="UncommittedChangeKinds"/>.</param>
/// <param name="FileCount">How many of the changed paths this entry stands for.</param>
/// <param name="OldPath">The path before a rename or copy.</param>
public sealed record UncommittedChange(string Path, string Kind, int FileCount, string? OldPath = null);

/// <summary>The values the App receives; it shows an unknown one as "changed".</summary>
public static class UncommittedChangeKinds
{
    public const string Untracked = "untracked";
    /// <summary>A folder without any tracked file.</summary>
    public const string UntrackedFolder = "untrackedFolder";
    /// <summary>A Git repository of its own inside the worktree; its files are not counted.</summary>
    public const string NestedRepository = "nestedRepository";
    public const string Added = "added";
    public const string Modified = "modified";
    public const string Deleted = "deleted";
    public const string Renamed = "renamed";
    public const string Copied = "copied";
    public const string Conflicted = "conflicted";
}
