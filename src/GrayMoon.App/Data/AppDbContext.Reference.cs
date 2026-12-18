using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Data;

/// <summary>
/// The Workspace repository is never a reference repository: it is where GrayMoon writes the Workspace definition.
/// Every save of this context enforces that, so no writer has to remember it.
/// </summary>
public partial class AppDbContext
{
    private void KeepWorkspaceRepositoryWritable()
    {
        foreach (var entry in ChangeTracker.Entries<WorkspaceRepositoryLink>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
                continue;

            if (entry.Entity.Role != WorkspaceRepositoryRole.Workspace)
                continue;

            if (entry.Entity.IsReference)
                entry.Entity.IsReference = false;
            if (entry.Entity.SharedIsReference)
                entry.Entity.SharedIsReference = false;
            if (entry.Entity.LocalIsReference is not null)
                entry.Entity.LocalIsReference = null;
        }
    }
}

/// <summary>
/// The one rule that turns the shared and local read only state into the effective state every reader uses:
/// this computer's override when there is one, else the shared value. The Workspace repository is never read only.
/// </summary>
public static class WorkspaceReferenceProjection
{
    public static bool Effective(bool shared, bool? local) => local ?? shared;

    /// <summary>Sets the shared state of a link and recomputes its effective state.</summary>
    public static void SetShared(WorkspaceRepositoryLink link, bool shared)
    {
        link.SharedIsReference = link.Role == WorkspaceRepositoryRole.Source && shared;
        Recompute(link);
    }

    /// <summary>Sets this computer's override of a link (null: inherit) and recomputes its effective state.</summary>
    public static void SetLocal(WorkspaceRepositoryLink link, bool? local)
    {
        link.LocalIsReference = link.Role == WorkspaceRepositoryRole.Source ? local : null;
        Recompute(link);
    }

    public static void Recompute(WorkspaceRepositoryLink link) =>
        link.IsReference = link.Role == WorkspaceRepositoryRole.Source && Effective(link.SharedIsReference, link.LocalIsReference);

    public static void SetSharedDefault(Workspace workspace, bool shared)
    {
        workspace.SharedReferenceDefault = shared;
        workspace.ReferenceDefault = Effective(workspace.SharedReferenceDefault, workspace.LocalReferenceDefault);
    }

    public static void SetLocalDefault(Workspace workspace, bool? local)
    {
        workspace.LocalReferenceDefault = local;
        workspace.ReferenceDefault = Effective(workspace.SharedReferenceDefault, workspace.LocalReferenceDefault);
    }

    /// <summary>A new Source link: the shared default is its shared state. A different local default is applied later from the file.</summary>
    public static WorkspaceRepositoryLink NewSource(int workspaceId, int repositoryId, bool sharedDefault) => new()
    {
        WorkspaceId = workspaceId,
        RepositoryId = repositoryId,
        SyncStatus = RepoSyncStatus.NeedsSync,
        SharedIsReference = sharedDefault,
        IsReference = sharedDefault,
    };
}
