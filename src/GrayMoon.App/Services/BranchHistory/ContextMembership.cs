using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.BranchHistory;

/// <summary>
/// Which repositories a context has for Branch Activity: every repository of the Workspace except those a removal took out of
/// the Feature. One rule for who gets a history and who is shown: a repository that is shown and gets none is waited for
/// for ever. One that is being removed still belongs to it, because a removal can stop halfway.
/// </summary>
internal static class ContextMembership
{
    /// <summary>The repositories that left their Feature. Not tracked.</summary>
    public static IQueryable<WorkspaceFeatureRepository> RemovedRepositories(AppDbContext db) =>
        db.WorkspaceFeatureRepositories.AsNoTracking().Where(r => r.State == WorkspaceFeatureRepositoryState.Removed);

    /// <summary>The repositories of one context of the Workspace. Not tracked. The caller checks that the context is one of it.</summary>
    public static IQueryable<WorkspaceRepositoryLink> RepositoriesOf(AppDbContext db, int workspaceId, int contextId)
    {
        var removed = RemovedRepositories(db);
        return db.WorkspaceRepositories.AsNoTracking().Where(l => l.WorkspaceId == workspaceId
            && !removed.Any(r => r.WorkspaceFeatureContextId == contextId && r.WorkspaceRepositoryId == l.WorkspaceRepositoryId));
    }
}
