using System.ComponentModel.DataAnnotations.Schema;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Models;

[Flags]
public enum BranchHistoryCommitFlags
{
    None = 0,
    IsMerge = 1,

    /// <summary>A merge that brought commits of the parent branch in.</summary>
    IsIntegration = 2,

    /// <summary>At the boundary of a shallow clone: its parents and its files are not known.</summary>
    IsShallowBoundary = 4,
}

/// <summary>One commit in the range of a <see cref="WorkspaceGitContextBranchHistory"/>.</summary>
[Table("WorkspaceGitContextCommits")]
public sealed class WorkspaceGitContextCommit
{
    public int Id { get; set; }
    public int HistoryId { get; set; }

    [ForeignKey(nameof(HistoryId))]
    public WorkspaceGitContextBranchHistory? History { get; set; }

    public string Sha { get; set; } = "";

    /// <summary>1 for the oldest commit; a commit always comes after its parents.</summary>
    public int Ordinal { get; set; }

    /// <summary>In Git's order, separated by one space; empty for a root commit and at a shallow boundary.</summary>
    public string ParentShas { get; set; } = "";

    /// <summary>The Worker cuts it at <see cref="GitHistoryCommit.MaxTextLength"/>. App and Worker have the same version, so it is not checked here.</summary>
    public string AuthorName { get; set; } = "";

    /// <summary>UTC; null when the commit holds no date Git can read.</summary>
    public DateTime? AuthoredAtUtc { get; set; }

    /// <summary>UTC; null when the commit holds no date Git can read.</summary>
    public DateTime? CommittedAtUtc { get; set; }

    /// <summary>First line of the message, cut by the Worker at <see cref="GitHistoryCommit.MaxTextLength"/> as <see cref="AuthorName"/>.</summary>
    public string Subject { get; set; } = "";

    /// <summary>
    /// The playback step of a commit on the first-parent line, from 1. 0 for a shallow boundary commit that is itself the
    /// anchor. Null for a side commit.
    /// </summary>
    public int? SpineIndex { get; set; }

    /// <summary>Side commits: the merge on the first-parent line that brought this commit in.</summary>
    public string? MergedBySha { get; set; }
    public BranchHistoryCommitFlags Flags { get; set; }
    public int FileCount { get; set; }
    public List<WorkspaceGitContextCommitFile> Files { get; set; } = [];
}
