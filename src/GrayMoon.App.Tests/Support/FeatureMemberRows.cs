using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests;

/// <summary>Seeds what makes a repository a member of a Feature. A Feature without such rows has no repositories.</summary>
internal static class FeatureMemberRows
{
    /// <summary>Every repository of the Workspace that has no row in the Feature yet becomes a member.</summary>
    public static async Task AddAllAsync(AppDbContext db, int contextId)
    {
        var workspaceId = await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == contextId).Select(c => c.WorkspaceId).SingleAsync();
        var links = await db.WorkspaceRepositories
            .Where(l => l.WorkspaceId == workspaceId
                && !db.WorkspaceFeatureRepositories.Any(r => r.WorkspaceFeatureContextId == contextId && r.WorkspaceRepositoryId == l.WorkspaceRepositoryId))
            .Select(l => l.WorkspaceRepositoryId)
            .ToListAsync();
        db.WorkspaceFeatureRepositories.AddRange(links.Select(id => new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = contextId,
            WorkspaceRepositoryId = id,
            WorktreePath = $@"C:\features\{contextId}\{id}",
            BaseCommitSha = "",
            State = WorkspaceFeatureRepositoryState.Ready,
            CreatedAt = DateTime.UtcNow,
        }));
        await db.SaveChangesAsync();
    }
}
