using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;

namespace GrayMoon.App.Models;

[Table("WorkspaceGitContextRepositoryStatuses")]
public sealed class WorkspaceGitContextRepositoryStatus
{
    public int WorkspaceGitContextRepositoryStatusId { get; set; }

    [Required]
    public int WorkspaceFeatureContextId { get; set; }

    [ForeignKey(nameof(WorkspaceFeatureContextId))]
    public WorkspaceFeatureContext? WorkspaceFeatureContext { get; set; }

    [Required]
    public int WorkspaceRepositoryId { get; set; }

    [ForeignKey(nameof(WorkspaceRepositoryId))]
    public WorkspaceRepositoryLink? WorkspaceRepository { get; set; }

    /// <summary>The version of the last good read; 0 when there was none (<see cref="HasResult"/>).</summary>
    public long SnapshotVersion { get; set; }
    public string? BranchName { get; set; }
    public string? HeadCommit { get; set; }
    public bool IsDetachedHead { get; set; }
    public bool IsUnbornBranch { get; set; }
    public bool IsMerging { get; set; }
    public bool IsRebasing { get; set; }
    public bool IsCherryPicking { get; set; }
    public int StagedCount { get; set; }
    public int ChangedCount { get; set; }
    public int ConflictCount { get; set; }
    public int? Insertions { get; set; }
    public int? Deletions { get; set; }
    public int? StagedInsertions { get; set; }
    public int? StagedDeletions { get; set; }

    /// <summary>
    /// Why the lines that are not staged could not be counted, one of <see cref="GrayMoon.Common.Git.GitLineStatsReasons"/>; the two numbers are null
    /// then. Null without numbers: nobody has counted these files yet.
    /// </summary>
    public string? LineStatsReason { get; set; }

    /// <summary>The same for the staged lines.</summary>
    public string? StagedLineStatsReason { get; set; }

    public DateTimeOffset WorkerScannedAt { get; set; }
    public DateTimeOffset PersistedAt { get; set; }
    /// <summary>
    /// Hash of the persisted snapshot content (every entry plus the status fields the page shows). Null for rows
    /// written before the digest existed. Equal digests mean a live update changes nothing visible.
    /// </summary>
    [MaxLength(64)]
    public string? ContentDigest { get; set; }

    /// <summary>
    /// The <see cref="SnapshotVersion"/> of the scan that first found what is stored now: these changed files with these stamps, on this
    /// <see cref="HeadCommit"/>. Every scan raises <see cref="SnapshotVersion"/>; a reader that loads the list only when it is another
    /// one goes by this. Written with the rows in one transaction and never lowered. Null only when no scan was stored.
    /// </summary>
    public long? ContentVersion { get; set; }

    /// <summary>Distinct paths persisted for this snapshot; a path can have two rows. Null for rows written before the digest existed.</summary>
    public int? PathCount { get; set; }

    /// <summary>Why the last read failed; null when it was good. The files and each other column are those of the last good read.</summary>
    public string? LastErrorCode { get; set; }
    public string? LastErrorMessage { get; set; }

    /// <summary>The version of the failed read, from the sequence of <see cref="SnapshotVersion"/>. Only a snapshot above it removes the error.</summary>
    public long? LastErrorVersion { get; set; }

    /// <summary>
    /// False when the first read failed: the row only has the error, and its zeros are no result. A reader that takes the row itself for a good
    /// read has to ask this.
    /// </summary>
    public static readonly Expression<Func<WorkspaceGitContextRepositoryStatus, bool>> HasResultExpression =
        status => status.SnapshotVersion > 0 || status.LastErrorCode == null;

    private static readonly Func<WorkspaceGitContextRepositoryStatus, bool> HasResultOf = HasResultExpression.Compile();

    /// <inheritdoc cref="HasResultExpression"/>
    [NotMapped]
    public bool HasResult => HasResultOf(this);
}
