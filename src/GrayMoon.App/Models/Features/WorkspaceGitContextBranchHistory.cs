using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Models;

/// <summary>Where the stored history of a checkout stands. Values are persisted as numbers.</summary>
public enum BranchHistoryState
{
    /// <summary>Never read.</summary>
    Missing,

    /// <summary>The first read, or a read after <see cref="Stale"/> or <see cref="Failed"/>, is running.</summary>
    Loading,

    /// <summary>What is stored was confirmed by the last read.</summary>
    Ready,

    /// <summary>Something moved, or the checkout could not be reached. What is stored is from an earlier read.</summary>
    Stale,

    /// <summary>A merge, rebase, cherry-pick or revert is in progress. What is stored is from before it.</summary>
    Deferred,

    /// <summary>The last read failed (<see cref="WorkspaceGitContextBranchHistory.LastError"/>). What is stored is from an earlier read.</summary>
    Failed,
}

/// <summary>
/// The branch history of one checkout: one repository in one context. A cache of what Git says, written only by
/// <c>Services/BranchHistory</c>. The commits and the columns that describe them always come from the same read; a
/// read that failed, was deferred or could not reach the checkout changes only <see cref="State"/>,
/// <see cref="LastError"/>, <see cref="Coverage"/> and <see cref="Reason"/>.
/// </summary>
[Table("WorkspaceGitContextBranchHistories")]
public sealed class WorkspaceGitContextBranchHistory
{
    public int Id { get; set; }

    [Required]
    public int WorkspaceFeatureContextId { get; set; }

    [ForeignKey(nameof(WorkspaceFeatureContextId))]
    public WorkspaceFeatureContext? WorkspaceFeatureContext { get; set; }

    [Required]
    public int WorkspaceRepositoryId { get; set; }

    [ForeignKey(nameof(WorkspaceRepositoryId))]
    public WorkspaceRepositoryLink? WorkspaceRepository { get; set; }

    /// <summary>Null when HEAD is detached.</summary>
    public string? BranchName { get; set; }

    /// <summary>HEAD of the checkout; null when the repository has no commits or was never read.</summary>
    public string? TipSha { get; set; }
    public GitHistoryRangePolicy RangePolicy { get; set; }

    /// <summary>
    /// What the last answer covers. <see cref="GitHistoryCoverage.Deferred"/> and <see cref="GitHistoryCoverage.Unavailable"/>
    /// say nothing about the stored commits, which are then from an earlier read.
    /// </summary>
    public GitHistoryCoverage Coverage { get; set; }
    public string? Reason { get; set; }

    /// <summary>Full name of the ref of the parent branch.</summary>
    public string? ParentRef { get; set; }
    public GitHistoryParentSource ParentSource { get; set; }

    /// <summary>The commits whose history is left out, sorted, separated by one space; empty when there are none.</summary>
    public string ExcludedShas { get; set; } = "";

    /// <summary>
    /// The commit whose tree playback starts from: moment 0. The tip itself when there is nothing to play. Null means the
    /// empty tree (the range reaches the first commit of the repository, or there are no commits).
    /// </summary>
    public string? AnchorSha { get; set; }

    /// <summary>Default branch only: the anchor to send with the next request.</summary>
    public string? StickyAnchorSha { get; set; }

    /// <summary>The recorded start of the branch that was sent with the request of the stored answer.</summary>
    public string? RecordedBaseSha { get; set; }

    /// <summary>Identifies the stored commits; empty before the first answer.</summary>
    public string RangeKey { get; set; } = "";

    /// <summary>0 before the first answer; one more on every published change of the commits or of what describes them.</summary>
    public long Generation { get; set; }
    public BranchHistoryState State { get; set; }
    public string? LastError { get; set; }

    /// <summary>Playback steps: commits on the first-parent line after the anchor.</summary>
    public int SpineCount { get; set; }

    /// <summary>All commits of the range, side commits included.</summary>
    public int CommitCount { get; set; }

    /// <summary>
    /// UTC. When the stored answer was written. Not the time of the last check: a check that finds the same writes nothing,
    /// and <see cref="BranchHistoryState.Ready"/> is what says that the history is up to date.
    /// </summary>
    public DateTime? RefreshedAtUtc { get; set; }

    /// <summary>UTC. When Activity last showed this context.</summary>
    public DateTime? LastViewedAtUtc { get; set; }
}
