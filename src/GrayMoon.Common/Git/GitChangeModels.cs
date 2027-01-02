namespace GrayMoon.Common.Git;

/// <summary>Git status change kind for a single index or worktree column (porcelain v2 XY codes).</summary>
public enum GitChangeKind
{
    None,
    Added,
    Modified,
    Deleted,
    Renamed,
    Copied,
    TypeChanged,
    Unmerged,
    Untracked,
}

/// <summary>
/// What the file system says about a changed file. Another stamp for the same path means that the file was saved again,
/// which <c>git status</c> does not show. A tool that writes the same bytes again counts as a save.
/// </summary>
public sealed record GitFileStamp(long WriteTicks, long Length);

/// <summary>A single changed path from a git status scan. May carry both an index and a worktree change.</summary>
public sealed record GitChangeEntry
{
    public required string Path { get; init; }
    public string? OriginalPath { get; init; }

    public GitChangeKind IndexChange { get; init; }
    public GitChangeKind WorktreeChange { get; init; }

    public bool IsTracked { get; init; } = true;
    public bool IsConflicted { get; init; }
    public bool IsSubmodule { get; init; }

    /// <summary>
    /// Null when it is not known: no file on disk, a submodule or a folder, a scan of more than <see cref="GitChangePaths.MostListed"/>
    /// paths, or a Worker that does not send it.
    /// </summary>
    public GitFileStamp? Stamp { get; init; }

    /// <summary>
    /// For an entry with a change on both sides, the id of its content in the index; in a conflict the ids of its stages. Another part of a file can be staged
    /// without a save: then only this is another one. Null for the other entries, whose kinds and stamp say it, and from a Worker that does not send it.
    /// </summary>
    public string? IndexId { get; init; }

    public bool IsStaged => IndexChange != GitChangeKind.None;
    public bool IsChanged => WorktreeChange != GitChangeKind.None;
}

/// <summary>A versioned point-in-time git status scan for one repository.</summary>
public sealed record GitChangeSnapshot
{
    public required long Version { get; init; }

    public required string BranchName { get; init; }
    public string? HeadCommit { get; init; }

    public bool IsDetachedHead { get; init; }
    public bool IsUnbornBranch { get; init; }
    public bool IsMerging { get; init; }
    public bool IsRebasing { get; init; }
    public bool IsCherryPicking { get; init; }

    public required IReadOnlyList<GitChangeEntry> Changes { get; init; }
    public required DateTimeOffset ScannedAt { get; init; }

    /// <summary>Unstaged line additions from <c>git diff --numstat</c>. Null when this scan
    /// did not compute line stats (watcher / background sweep).</summary>
    public int? Insertions { get; init; }

    /// <summary>Unstaged line deletions from <c>git diff --numstat</c>. Null when this scan
    /// did not compute line stats.</summary>
    public int? Deletions { get; init; }

    /// <summary>Staged line additions from <c>git diff --cached --numstat</c>. Null when not computed.</summary>
    public int? StagedInsertions { get; init; }

    /// <summary>Staged line deletions from <c>git diff --cached --numstat</c>. Null when not computed.</summary>
    public int? StagedDeletions { get; init; }

    /// <summary>
    /// Why this scan could not count the lines that are not staged, one of <see cref="GitLineStatsReasons"/>; the two numbers are null then. Null with
    /// numbers, and for a scan that did not count. Nothing counts again by itself.
    /// </summary>
    public string? LineStatsReason { get; init; }

    /// <summary>The same for the staged lines. Each pair of numbers fails alone.</summary>
    public string? StagedLineStatsReason { get; init; }
}

/// <summary>Why the lines of a repository could not be counted. Its files are known all the same.</summary>
public static class GitLineStatsReasons
{
    /// <summary><c>git diff --numstat</c> failed.</summary>
    public const string NumstatFailed = "NumstatFailed";

    /// <summary>A new file is gone again or cannot be read, for example because another program has locked it.</summary>
    public const string NewFileNotRead = "NewFileNotRead";

    /// <summary>The count of the new files took longer than its limit.</summary>
    public const string LineCountTimedOut = "LineCountTimedOut";
}

/// <summary>Explicit scope for a stage/unstage mutation - never inferred from currently rendered UI state.</summary>
public enum GitChangeOperationScope
{
    ExplicitPaths,
    Folder,
    Repository,
    MultipleRepositories,
    EntireSection,
}

/// <summary>Which two states a diff compares.</summary>
public enum GitDiffComparison
{
    /// <summary>HEAD -&gt; Index.</summary>
    Staged,

    /// <summary>Index -&gt; Working tree.</summary>
    Unstaged,

    /// <summary>One commit -&gt; another commit. Never the index or the working tree.</summary>
    Revision,

    /// <summary>The last commit -&gt; the file in the folder, whatever of it is staged.</summary>
    WorkingTree,
}

/// <summary>Special-case content state a diff viewer must render without attempting a normal text diff.</summary>
public enum GitDiffContentState
{
    Normal,
    NewFile,
    DeletedFile,
    Binary,
    TooLarge,
    UnsupportedEncoding,
    Error,
}

/// <summary>Original/modified content pair for one file's diff, plus enough metadata to render special states safely.</summary>
public sealed record GitDiffDocument
{
    /// <summary>The <see cref="Note"/> of a file whose text did not change.</summary>
    public const string SameTextNote = "The text is the same as in the last commit. Line endings, the encoding or the byte order mark can differ.";

    public required string Path { get; init; }
    public string? OriginalPath { get; init; }
    public required GitDiffComparison Comparison { get; init; }
    public required GitDiffContentState State { get; init; }

    public string? OriginalContent { get; init; }
    public string? ModifiedContent { get; init; }
    public long? OriginalSizeBytes { get; init; }
    public long? ModifiedSizeBytes { get; init; }

    public string? LanguageId { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>Only with <see cref="GitDiffContentState.Error"/>: one of <see cref="GitRevisionErrorCodes"/>, or null.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Only for <see cref="GitDiffComparison.WorkingTree"/>: what a person should know about the content shown, as in <see cref="GitRevisionFileDiff.Note"/>.</summary>
    public string? Note { get; init; }
}

/// <summary>Result of a stage/unstage mutation. Always carries the post-operation snapshot when successful.</summary>
public sealed record GitMutationResult
{
    public required bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public GitChangeSnapshot? Snapshot { get; init; }
}

/// <summary>Result of a commit operation for a single repository.</summary>
public sealed record GitCommitResult
{
    public required bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? CommitSha { get; init; }

    /// <summary>The one parent of the new commit; null for a first commit, a merge commit, or when it could not be read.</summary>
    public string? ParentSha { get; init; }
    public GitChangeSnapshot? Snapshot { get; init; }
}
