namespace GrayMoon.Common.Git;

/// <summary>Which commits were left out to get the commits of a checkout.</summary>
public enum GitHistoryRangePolicy
{
    /// <summary>There is no range: <see cref="GitHistoryCoverage"/> says why.</summary>
    None,

    /// <summary>Commits reachable from HEAD that the parent branch does not have.</summary>
    ParentBranch,

    /// <summary>
    /// Commits since the one recorded when the branch was created, because the parent branch is not in this repository or
    /// no branch is checked out.
    /// </summary>
    RecordedBase,

    /// <summary>Commits made on top of the commit a tag pin or a read only snapshot was created at.</summary>
    PinnedBase,

    /// <summary>The default branch: the commits after an anchor on its own first-parent line.</summary>
    RecentWindow,

    /// <summary>
    /// The parent has every commit because a merge commit brought them in: the commits of that merge. Last, because the
    /// values travel as numbers.
    /// </summary>
    MergedIntoParent,
}

/// <summary>What a branch history covers. Everything except <see cref="Complete"/> carries a reason a person can read.</summary>
public enum GitHistoryCoverage
{
    Complete,

    /// <summary>A shallow clone: the commits are listed down to the boundary of the clone and can be incomplete.</summary>
    Shallow,

    /// <summary>The parent already has every commit, and nothing says which of them were made on this branch.</summary>
    InParent,

    /// <summary>The parent branch is not in this repository and no recorded start of the branch can be used.</summary>
    ParentMissing,

    /// <summary>No branch is checked out and no recorded start can be used.</summary>
    Detached,

    /// <summary>The repository has no commits yet.</summary>
    Unborn,

    /// <summary>A merge, rebase, cherry-pick or revert is in progress, so HEAD is not where it will end up.</summary>
    Deferred,

    /// <summary>The checkout is not there, or the Git of this computer is too old. One that is there and damaged is a failed read.</summary>
    Unavailable,
}

/// <summary>Where the parent branch came from.</summary>
public enum GitHistoryParentSource
{
    None,

    /// <summary>GrayMoon recorded it when the branch was created.</summary>
    Recorded,

    /// <summary>Nothing was recorded, so the default branch of the repository was used.</summary>
    DetectedDefault,
}

/// <summary>One changed path of a commit or of a comparison. Paths are Git identities: case sensitive, forward slashes.</summary>
public sealed record GitRevisionFileChange
{
    public required GitChangeKind Kind { get; init; }
    public required string Path { get; init; }

    /// <summary>The source of a rename or a copy.</summary>
    public string? OriginalPath { get; init; }

    /// <summary>Similarity Git measured for a rename or a copy, 0 to 100.</summary>
    public int? Similarity { get; init; }

    /// <summary>File mode on the old side (<c>100644</c>, <c>120000</c>, <c>160000</c>); null when the path is not there.</summary>
    public string? OldMode { get; init; }
    public string? NewMode { get; init; }

    /// <summary>Object id on the old side (the commit id for a submodule); null when the path is not there.</summary>
    public string? OldBlob { get; init; }
    public string? NewBlob { get; init; }
}

/// <summary>One commit with the paths it changed against its first parent (against nothing for a root commit).</summary>
public sealed record GitHistoryCommit
{
    public required string Sha { get; init; }
    public required IReadOnlyList<string> Parents { get; init; }
    public required string AuthorName { get; init; }

    /// <summary>UTC; null when the commit holds no date Git can read.</summary>
    public DateTimeOffset? AuthoredAt { get; init; }

    /// <summary>UTC; null when the commit holds no date Git can read.</summary>
    public DateTimeOffset? CommittedAt { get; init; }

    /// <summary>At most <see cref="MaxTextLength"/> characters.</summary>
    public required string Subject { get; init; }

    /// <summary>Empty for a commit at the boundary of a shallow clone: what it changed is not known there.</summary>
    public required IReadOnlyList<GitRevisionFileChange> Files { get; init; }

    /// <summary>True on every page of a commit except its last one: more of its files follow on the next page.</summary>
    public bool FilesContinue { get; init; }

    public const int MaxTextLength = 1000;
}

/// <summary>What the App knows about the origin of the checked-out branch.</summary>
public sealed record GitBranchHistoryRequest
{
    /// <summary>The recorded parent branch, with or without <c>origin/</c>; null when none is recorded.</summary>
    public string? ParentBranch { get; init; }

    /// <summary>The commit recorded when the branch, the pin or the snapshot was created; null when none is recorded.</summary>
    public string? RecordedBaseSha { get; init; }

    /// <summary>The checkout is pinned to a tag or is a read only snapshot. Only used while no branch is checked out.</summary>
    public bool IsPinned { get; init; }

    /// <summary><see cref="GitBranchHistory.StickyAnchorSha"/> of the answer before this one, for the default branch.</summary>
    public string? StickyAnchorSha { get; init; }

    /// <summary><see cref="GitBranchHistory.RangeKey"/> the App has. When it still applies, no commit is read.</summary>
    public string? KnownRangeKey { get; init; }

    /// <summary>
    /// Set on every page after the first: where that page starts, exactly as the page before returned it. The other
    /// properties are ignored then.
    /// </summary>
    public GitHistoryContinuation? Continuation { get; init; }
}

/// <summary>Where the next page of a history starts. It names commits, not refs, so all pages describe one range.</summary>
public sealed record GitHistoryContinuation
{
    public required string RangeKey { get; init; }
    public required GitHistoryRangePolicy RangePolicy { get; init; }
    public required GitHistoryCoverage Coverage { get; init; }
    public required string HeadSha { get; init; }
    public required IReadOnlyList<string> ExcludedShas { get; init; }
    public required int SkipCommits { get; init; }
    public required int SkipFiles { get; init; }
}

/// <summary>
/// One page of the history of a checkout, newest commit first (children before their parents). The first page carries
/// everything; a page after it carries the range it belongs to (<see cref="RangeKey"/>, <see cref="RangePolicy"/>,
/// <see cref="Coverage"/>, <see cref="HeadSha"/>, <see cref="ExcludedShas"/>), its commits and <see cref="Next"/>.
/// </summary>
public sealed record GitBranchHistory
{
    /// <summary>
    /// The range is the one of <see cref="GitBranchHistoryRequest.KnownRangeKey"/>. Everything except
    /// <see cref="Commits"/>, <see cref="IntegrationMergeShas"/> and <see cref="Next"/> is filled in.
    /// </summary>
    public bool NotModified { get; init; }

    /// <summary>
    /// Identifies the commits of the range: equal keys mean equal commits with equal files. The name of the branch and
    /// the reason are not part of it. Empty for <see cref="GitHistoryCoverage.Deferred"/> and
    /// <see cref="GitHistoryCoverage.Unavailable"/>, where nothing was resolved.
    /// </summary>
    public required string RangeKey { get; init; }

    public required GitHistoryCoverage Coverage { get; init; }

    /// <summary>Set for every coverage except <see cref="GitHistoryCoverage.Complete"/>, and for
    /// <see cref="GitHistoryRangePolicy.RecordedBase"/> and <see cref="GitHistoryRangePolicy.MergedIntoParent"/>.</summary>
    public string? Reason { get; init; }
    public GitHistoryRangePolicy RangePolicy { get; init; }
    public GitHistoryParentSource ParentSource { get; init; }

    /// <summary>Null for a detached HEAD.</summary>
    public string? BranchName { get; init; }
    public string? HeadSha { get; init; }

    /// <summary>The parent branch as a full ref name: the one of origin when it exists, else the local one.</summary>
    public string? ParentRef { get; init; }

    /// <summary>Where the parent is now: its branch on origin and its local branch, when they exist and differ.</summary>
    public IReadOnlyList<string> ParentShas { get; init; } = [];

    /// <summary>The commits whose history is left out of the range, sorted.</summary>
    public IReadOnlyList<string> ExcludedShas { get; init; } = [];

    /// <summary>Default branch only: the anchor to send with the next request. Null while the whole history is in the range.</summary>
    public string? StickyAnchorSha { get; init; }

    /// <summary>Commits of the range at the boundary of a shallow clone. Their parents exist but are not on this computer.</summary>
    public IReadOnlyList<string> ShallowBoundaryShas { get; init; } = [];

    /// <summary>
    /// Merges of the range that brought in commits of the parent branch. Known only for
    /// <see cref="GitHistoryRangePolicy.ParentBranch"/> and <see cref="GitHistoryRangePolicy.MergedIntoParent"/>; empty
    /// means "unknown" for every other policy.
    /// </summary>
    public IReadOnlyList<string> IntegrationMergeShas { get; init; } = [];

    public IReadOnlyList<GitHistoryCommit> Commits { get; init; } = [];
    public GitHistoryContinuation? Next { get; init; }
}

/// <summary>One page of the files that differ between two trees.</summary>
public sealed record GitRevisionComparison
{
    public required IReadOnlyList<GitRevisionFileChange> Files { get; init; }

    /// <summary>The offset of the next page; null on the last one.</summary>
    public int? NextOffset { get; init; }
}

public enum GitTreeEntryKind
{
    File,
    Folder,
    Symlink,
    Submodule,
}

public sealed record GitTreeEntry
{
    public required string Name { get; init; }
    public required GitTreeEntryKind Kind { get; init; }
}

/// <summary>One page of the direct children of a folder in the tree of a commit.</summary>
public sealed record GitRevisionTreePage
{
    public required IReadOnlyList<GitTreeEntry> Entries { get; init; }
    public int? NextOffset { get; init; }
}

/// <summary>Both sides of one file between two commits, read from Git objects only.</summary>
public sealed record GitRevisionFileDiff
{
    public required GitDiffDocument Document { get; init; }

    /// <summary>What a person should know about the content shown (a Git LFS pointer, a symbolic link, a submodule).</summary>
    public string? Note { get; init; }
}
