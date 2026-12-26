namespace GrayMoon.Application.BranchActivity;

/// <summary>
/// What the browser gets of Branch Activity, as JSON with these names in camel case. The numbers in
/// <see cref="ActivityEvents.Kind"/> and <see cref="ActivityEvents.NetAfter"/> are part of the format, and so are the
/// rules that turn events into the state of a path: they are in <c>GrayMoon.App.Tests/BranchActivity/BranchActivityReducer.cs</c>
/// and in the fixtures under <c>GrayMoon.App.Tests/Fixtures/BranchActivity</c>. Another meaning needs another <see cref="Version"/>.
/// </summary>
public static class ActivitySchema
{
    public const int Version = 1;
}

/// <summary>What one commit did to a path (<see cref="ActivityEvents.Kind"/>).</summary>
public enum ActivityEventKind
{
    Added = 1,
    Modified = 2,
    Deleted = 3,
    Renamed = 4,
    Copied = 5,
    TypeChanged = 6,
}

/// <summary>A path compared with the tree playback starts from (<see cref="ActivityEvents.NetAfter"/>).</summary>
public enum ActivityNetState
{
    /// <summary>No commit up to here touched the path.</summary>
    Untouched = 0,

    /// <summary>Not there at the start, there now.</summary>
    Added = 1,

    /// <summary>There at both, with another content or mode.</summary>
    Modified = 2,

    /// <summary>There at the start, gone now.</summary>
    Deleted = 3,

    /// <summary>Touched, and the same as at the start again.</summary>
    TouchedUnchanged = 4,

    /// <summary>Not there at the start and gone again.</summary>
    Transient = 5,
}

/// <summary>
/// Everything the browser needs before it asks for the pieces, for every repository of the context. It is one answer
/// whose size grows with the number of repositories and of their dependencies; it has no limit of its own.
/// </summary>
public sealed record ActivityManifest
{
    public int SchemaVersion { get; init; } = ActivitySchema.Version;
    public required int WorkspaceId { get; init; }
    public required int ContextId { get; init; }

    /// <summary>
    /// Names the commits and paths that all pieces below describe. It is part of the address of every piece and is
    /// repeated inside it. It is a hash of what they hold, so it does not change when only something else changes that
    /// this manifest says about a repository (its branch, state, coverage or dependencies).
    /// </summary>
    public required string ProjectionGeneration { get; init; }

    /// <summary>The position in this list is the <c>repoIndex</c> of all pieces.</summary>
    public required IReadOnlyList<ActivityRepository> Repositories { get; init; }
    public required int StepCount { get; init; }
    public required int EventCount { get; init; }
    public required int ChunkCount { get; init; }
    public required int PathPageCount { get; init; }
    public required ActivityLimits Limits { get; init; }
}

/// <param name="ChunkSteps">The most steps in one chunk.</param>
/// <param name="ChunkBytes">The most bytes of one chunk.</param>
/// <param name="PathPageBytes">The most bytes of one page of paths. Only a single longer name can exceed it.</param>
public sealed record ActivityLimits(int ChunkSteps, int ChunkBytes, int PathPageBytes);

public sealed record ActivityRepository
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public required bool IsReference { get; init; }

    /// <summary>Missing, Loading, Ready, Stale, Deferred or Failed: how current the stored history is.</summary>
    public required string State { get; init; }

    /// <summary>
    /// Complete, Shallow, InParent, ParentMissing, Detached, Unborn, Deferred or Unavailable; null before the first
    /// answer. Everything except Complete has a <see cref="Reason"/>.
    /// </summary>
    public string? Coverage { get; init; }

    /// <summary>None, ParentBranch, RecordedBase, PinnedBase, RecentWindow or MergedIntoParent; null before the first answer.</summary>
    public string? Policy { get; init; }
    public string? Reason { get; init; }

    /// <summary>Why the last read failed; set only while <see cref="State"/> is Failed.</summary>
    public string? Error { get; init; }

    /// <summary>Null for a detached HEAD.</summary>
    public string? Branch { get; init; }

    /// <summary>Full name of the ref of the parent branch.</summary>
    public string? ParentRef { get; init; }

    /// <summary>None, Recorded or DetectedDefault; null before the first answer.</summary>
    public string? ParentSource { get; init; }

    /// <summary>The commit of the last step; the anchor when there are no steps.</summary>
    public string? TipSha { get; init; }

    /// <summary>The commit whose tree playback starts from. Null is the empty tree.</summary>
    public string? AnchorSha { get; init; }

    /// <summary>Steps of this repository: the commits on its main line.</summary>
    public required int SpineCount { get; init; }

    /// <summary>
    /// Commits off the main line, which merges brought in. They are not steps. Both counts together are all commits of the
    /// branch. In a shallow clone they are all that is known: the commit the main line is cut off at is in neither count,
    /// because it is the start (<see cref="AnchorSha"/>).
    /// </summary>
    public required int SideCount { get; init; }

    /// <summary>Rows of the path table.</summary>
    public required int PathCount { get; init; }

    /// <summary>The page the path table starts on; it can continue on the pages after it. Null without rows.</summary>
    public int? PathPage { get; init; }

    /// <summary>Dependency level today, not at the time of a commit. Null when it is not known.</summary>
    public int? Level { get; init; }

    /// <summary>Ids of the repositories this one depends on today.</summary>
    public required IReadOnlyList<int> DependsOn { get; init; }
}

/// <summary>One page of the path tables of all repositories, in the order of the manifest.</summary>
public sealed record ActivityPathPage
{
    public int SchemaVersion { get; init; } = ActivitySchema.Version;
    public required string ProjectionGeneration { get; init; }
    public required int Page { get; init; }
    public required int PageCount { get; init; }
    public required IReadOnlyList<ActivityPathSection> Sections { get; init; }
}

/// <summary>
/// Consecutive rows of the table of one repository. A row is one segment of a path. Rows are in the order in which the
/// commits first name them, a folder before what is in it, so commits added at the end add rows at the end. A row
/// can be a file and a folder: Git allows <c>a</c> to be deleted and <c>a/b</c> to be added.
/// </summary>
public sealed record ActivityPathSection
{
    public required int RepoIndex { get; init; }

    /// <summary>The number of the first row here, counted from 0 in the table of the repository.</summary>
    public required int FirstRow { get; init; }

    /// <summary>The row of the folder, always a lower number in the same table; -1 at the top.</summary>
    public required IReadOnlyList<int> ParentIndex { get; init; }

    /// <summary>Untrusted text.</summary>
    public required IReadOnlyList<string> Name { get; init; }
}

/// <summary>
/// Consecutive steps and events. Numbers count over all chunks. The events of a step come in the chunk of the step and,
/// when they do not fit, in the chunks after it.
/// </summary>
public sealed record ActivityEventChunk
{
    public int SchemaVersion { get; init; } = ActivitySchema.Version;
    public required string ProjectionGeneration { get; init; }
    public required int Chunk { get; init; }
    public required int ChunkCount { get; init; }
    public required int FirstStep { get; init; }
    public required int FirstEvent { get; init; }
    public required int FirstAuthor { get; init; }

    /// <summary>
    /// Git author names that appear here for the first time, numbered from <see cref="FirstAuthor"/>. Untrusted text, and
    /// no proof of who or what wrote the commit.
    /// </summary>
    public required IReadOnlyList<string> Authors { get; init; }
    public required ActivitySteps Steps { get; init; }
    public required ActivityEvents Events { get; init; }
}

/// <summary>One entry in every column for each step. A step moves one repository to its next commit.</summary>
public sealed record ActivitySteps
{
    public required IReadOnlyList<int> RepoIndex { get; init; }

    /// <summary>Where the repository is after the step: 0 is the anchor, so its first step is 1.</summary>
    public required IReadOnlyList<int> SpineIndex { get; init; }
    public required IReadOnlyList<string> Sha { get; init; }

    /// <summary>
    /// Seconds since 1970 that place the step on the timeline. Never lower than the step before it. Null while neither the
    /// commit nor one before it in its repository has a readable date; these steps come first. After a clock in the future
    /// many steps have one time: <see cref="CommittedAt"/> has the date to show.
    /// </summary>
    public required IReadOnlyList<long?> Time { get; init; }

    /// <summary>The committer date as Git has it, in seconds since 1970; null when it cannot be read.</summary>
    public required IReadOnlyList<long?> CommittedAt { get; init; }
    public required IReadOnlyList<int> AuthorIndex { get; init; }

    /// <summary>1: a merge. 2: a merge that brought in the parent branch (always with 1).</summary>
    public required IReadOnlyList<int> Flags { get; init; }

    /// <summary>Steps with the same number belong together visually: one repository, one author, minutes apart.</summary>
    public required IReadOnlyList<int> GroupId { get; init; }

    /// <summary>Untrusted text.</summary>
    public required IReadOnlyList<string> Subject { get; init; }

    /// <summary>All events of the step, also those in later chunks.</summary>
    public required IReadOnlyList<int> EventCount { get; init; }

    /// <summary>Commits this merge brought in.</summary>
    public required IReadOnlyList<int> SideCount { get; init; }
}

/// <summary>One entry in every column for each path a step changed.</summary>
public sealed record ActivityEvents
{
    public required IReadOnlyList<int> StepIndex { get; init; }

    /// <summary>Row in the path table of the repository of the step.</summary>
    public required IReadOnlyList<int> PathIndex { get; init; }

    /// <summary><see cref="ActivityEventKind"/>.</summary>
    public required IReadOnlyList<int> Kind { get; init; }

    /// <summary>The source of a rename or a copy, else -1. The source of a rename is gone after the step and has no event of its own.</summary>
    public required IReadOnlyList<int> FromPathIndex { get; init; }

    /// <summary><see cref="ActivityNetState"/> of the path after the step.</summary>
    public required IReadOnlyList<int> NetAfter { get; init; }
}

/// <summary>Commits that one merge brought in, oldest first. They are never applied: the merge has their changes.</summary>
public sealed record ActivitySideCommits
{
    public int SchemaVersion { get; init; } = ActivitySchema.Version;
    public required string ProjectionGeneration { get; init; }
    public required int RepositoryId { get; init; }
    public required string MergeSha { get; init; }
    public required IReadOnlyList<ActivitySideCommit> Commits { get; init; }

    /// <summary>The offset of the next page; null on the last one.</summary>
    public int? NextOffset { get; init; }
}

public sealed record ActivitySideCommit
{
    public required string Sha { get; init; }

    /// <summary>The first parent, the other side of "this commit". Null for a root commit and at a shallow boundary.</summary>
    public string? ParentSha { get; init; }

    /// <summary>Untrusted text.</summary>
    public required string Author { get; init; }
    public long? CommittedAt { get; init; }

    /// <summary>Untrusted text.</summary>
    public required string Subject { get; init; }

    /// <summary>1: a merge. 2: brought in the parent branch. 4: at the boundary of a shallow clone, its files are not known.</summary>
    public required int Flags { get; init; }
    public required int FileCount { get; init; }
}

/// <summary>Direct children of a folder in the tree of a commit, for the parts of a repository no step touched.</summary>
public sealed record ActivityTreePage
{
    public int SchemaVersion { get; init; } = ActivitySchema.Version;
    public required int RepositoryId { get; init; }
    public required string Sha { get; init; }

    /// <summary>Empty for the root of the repository.</summary>
    public required string Folder { get; init; }
    public required IReadOnlyList<ActivityTreeEntry> Entries { get; init; }

    /// <summary>The offset of the next page; null on the last one.</summary>
    public int? NextOffset { get; init; }
}

/// <param name="Name">Untrusted text.</param>
/// <param name="Kind">File, Folder, Symlink or Submodule.</param>
public sealed record ActivityTreeEntry(string Name, string Kind);

/// <summary>The uncommitted files of one repository, always all of them.</summary>
public sealed record ActivityPendingFiles
{
    public int SchemaVersion { get; init; } = ActivitySchema.Version;
    public required int ContextId { get; init; }
    public required int RepositoryId { get; init; }

    /// <summary>Known, TooMany or Unknown.</summary>
    public required string State { get; init; }

    /// <summary>
    /// Rises when the files, a <see cref="ActivityPendingEntry.Stamp"/> or <see cref="HeadSha"/> are others, and not with a scan that found the same again. Of two answers for a
    /// repository the one with the higher version is the newer. A text of digits, because a number in JavaScript cannot hold it exactly.
    /// Null when it was never scanned.
    /// </summary>
    public required string? Version { get; init; }

    /// <summary>
    /// A text such as 7:3.1, to compare for equality only. Another one than that of an earlier list: nobody listened for a time between the two, and what differs can be from
    /// that time. Null when the repository was not scanned since such a time. It belongs to the scan of this list.
    /// </summary>
    public required string? Gap { get; init; }

    /// <summary>The commit the files are compared with. Null on a branch without a commit and when it was never scanned.</summary>
    public required string? HeadSha { get; init; }

    /// <summary>Paths, as many as <see cref="Entries"/> has; null when it is not known now.</summary>
    public required int? Count { get; init; }

    /// <summary>By path, each path once. Null unless <see cref="State"/> is Known: no list is not an empty list.</summary>
    public required IReadOnlyList<ActivityPendingEntry>? Entries { get; init; }
}

/// <param name="Path">Untrusted text.</param>
/// <param name="OldPath">Untrusted text. The source of a rename or a copy, else null. The source of a rename has no entry of its own.</param>
/// <param name="Kind">A, M, D, R, C or T, compared with the last commit; an untracked file is A.</param>
/// <param name="IsStaged">Something of it is in the index.</param>
/// <param name="IsChanged">Something of it is only in the folder; an untracked file is. Both can be true.</param>
/// <param name="Stamp">
/// Another text for the same path means that the file was saved again. Only to compare. Null when it is not known, as for a deleted file: that
/// says nothing, so two stamps count only when both are there.
/// </param>
public sealed record ActivityPendingEntry(string Path, string? OldPath, string Kind, bool IsStaged, bool IsChanged, bool IsConflicted, string? Stamp);
