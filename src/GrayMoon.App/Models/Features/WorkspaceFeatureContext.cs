using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GrayMoon.App.Models;

[Table("WorkspaceFeatureContexts")]
public sealed class WorkspaceFeatureContext
{
    public int WorkspaceFeatureContextId { get; set; }

    [Required]
    public int WorkspaceId { get; set; }

    [ForeignKey(nameof(WorkspaceId))]
    public Workspace? Workspace { get; set; }

    public WorkspaceFeatureContextKind Kind { get; set; } = WorkspaceFeatureContextKind.Workspace;

    public int? WorkspaceFeatureId { get; set; }

    [ForeignKey(nameof(WorkspaceFeatureId))]
    public WorkspaceFeature? WorkspaceFeature { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? LastSyncedAt { get; set; }

    public bool IsInSync { get; set; }

    /// <summary>
    /// Bumped (an atomic <c>+ 1</c> in SQL) whenever per-context repository state or the context's Git Changes
    /// projection is written. A reader that saw revision N and sees N again knows those facts did not change.
    /// Not persisted across a rebuild of the database; the value only ever grows while the row exists.
    /// </summary>
    public long StateRevision { get; set; }

    public ICollection<WorkspaceRepositoryContextState> RepositoryStates { get; set; } = new List<WorkspaceRepositoryContextState>();

    public ICollection<WorkspaceFeatureRepository> FeatureRepositories { get; set; } = new List<WorkspaceFeatureRepository>();
}
