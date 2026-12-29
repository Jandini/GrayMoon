using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Data;

/// <summary>
/// Maintains <see cref="WorkspaceFeatureContext.StateRevision"/>. The two writers of per-context facts
/// (<c>WorkspaceRepositoryStateWriter</c> and the Git Changes snapshot handler) call <see cref="BumpAsync"/> after a save
/// that changed a context's rows, and <c>FeatureAdmissionService</c> when a repository becomes a member, with a single
/// <c>UPDATE ... SET StateRevision = StateRevision + 1</c>, so concurrent writers never lose an increment. The bump runs after the data is stored: a reader can at worst see new data under
/// the old revision and be told "changed" once more, never "unchanged" for data that changed.
/// </summary>
public static class ContextStateRevision
{
    /// <summary>The contexts whose repository state or Git Changes rows the pending save adds, changes or removes.</summary>
    public static IReadOnlyList<int> PendingContexts(AppDbContext db)
    {
        static bool Pending(EntityState state) => state is EntityState.Added or EntityState.Modified or EntityState.Deleted;

        return db.ChangeTracker.Entries<WorkspaceRepositoryContextState>().Where(e => Pending(e.State)).Select(e => e.Entity.WorkspaceFeatureContextId)
            .Concat(db.ChangeTracker.Entries<WorkspaceGitContextRepositoryStatus>().Where(e => Pending(e.State)).Select(e => e.Entity.WorkspaceFeatureContextId))
            .Concat(db.ChangeTracker.Entries<WorkspaceGitContextChangeEntry>().Where(e => Pending(e.State)).Select(e => e.Entity.WorkspaceFeatureContextId))
            .Distinct()
            .ToList();
    }

    public static async Task BumpAsync(AppDbContext db, IReadOnlyCollection<int> contextIds, CancellationToken cancellationToken)
    {
        if (contextIds.Count == 0)
            return;

        await db.WorkspaceFeatureContexts
            .Where(c => contextIds.Contains(c.WorkspaceFeatureContextId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.StateRevision, c => c.StateRevision + 1), cancellationToken);
    }

    public static Task BumpAsync(AppDbContext db, int contextId, CancellationToken cancellationToken) =>
        BumpAsync(db, [contextId], cancellationToken);
}
