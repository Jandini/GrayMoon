using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Features;

public sealed class WorkspaceFeatureContextResolver(IDbContextFactory<AppDbContext> dbContextFactory) : IWorkspaceFeatureContextResolver
{
    /// <remarks>
    /// A Workspace gets its special context from the first caller that asks, and several ask at once for a new,
    /// imported or restored Workspace (the page, the sidebar, hook syncs, parallel per-repository work). Each finds
    /// none and adds one, and the unique index lets one through. The caller that lost reads again and returns the
    /// stored context, so every caller gets the same id. The same holds for the selected-context row, which
    /// <see cref="WorkspaceSelectedFeatureContextService.SetSelectedAsync"/> can store between the check and the save.
    /// </remarks>
    public Task<WorkspaceFeatureContextId> GetOrCreateSpecialWorkspaceContextIdAsync(int workspaceId, CancellationToken cancellationToken = default)
        => DbWriteConflict.RetryAsync(() => GetOrCreateSpecialWorkspaceContextIdOnceAsync(workspaceId, cancellationToken), cancellationToken);

    /// <summary>One read-decide-save on a context of its own, so a repeat after a lost race reads what is stored now.</summary>
    private async Task<WorkspaceFeatureContextId> GetOrCreateSpecialWorkspaceContextIdOnceAsync(int workspaceId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.WorkspaceFeatureContexts
            .AsNoTracking()
            .FirstOrDefaultAsync(
                c => c.WorkspaceId == workspaceId && c.Kind == WorkspaceFeatureContextKind.Workspace,
                cancellationToken);
        if (existing is not null)
            return new WorkspaceFeatureContextId(existing.WorkspaceFeatureContextId);

        var workspace = await db.Workspaces.AsNoTracking()
            .FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException($"Workspace {workspaceId} was not found.");

        var now = DateTime.UtcNow;
        var context = new WorkspaceFeatureContext
        {
            WorkspaceId = workspaceId,
            Kind = WorkspaceFeatureContextKind.Workspace,
            CreatedAt = now,
            LastSyncedAt = workspace.LastSyncedAt,
            IsInSync = workspace.IsInSync
        };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync(cancellationToken);

        if (!await db.WorkspaceSelectedFeatureContexts.AnyAsync(s => s.WorkspaceId == workspaceId, cancellationToken))
        {
            db.WorkspaceSelectedFeatureContexts.Add(new WorkspaceSelectedFeatureContext
            {
                WorkspaceId = workspaceId,
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
                UpdatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }

        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    public async Task<WorkspaceFeatureContextInfo> GetRequiredAsync(
        WorkspaceFeatureContextId contextId,
        int? expectedWorkspaceId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.WorkspaceFeatureContexts
            .AsNoTracking()
            .Include(c => c.WorkspaceFeature)
            .Include(c => c.FeatureRepositories)
            .FirstOrDefaultAsync(c => c.WorkspaceFeatureContextId == contextId.Value, cancellationToken)
            ?? throw new InvalidOperationException($"WorkspaceFeatureContext {contextId.Value} was not found.");

        if (expectedWorkspaceId is int wsId && row.WorkspaceId != wsId)
            throw new InvalidOperationException($"WorkspaceFeatureContext {contextId.Value} does not belong to workspace {wsId}.");

        return ToInfo(row);
    }

    public async Task<IReadOnlyList<WorkspaceFeatureContextInfo>> ListForWorkspaceAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureContexts
            .AsNoTracking()
            .Include(c => c.WorkspaceFeature)
            .Include(c => c.FeatureRepositories)
            .Where(c => c.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

        return rows
            .OrderBy(c => c.Kind == WorkspaceFeatureContextKind.Workspace ? 0 : 1)
            .ThenBy(c => c.WorkspaceFeature?.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(ToInfo)
            .ToList();
    }

    public async Task<IReadOnlyDictionary<int, int>> GetFeatureCountsAsync(IReadOnlyCollection<int> workspaceIds, CancellationToken cancellationToken = default)
    {
        if (workspaceIds.Count == 0)
            return new Dictionary<int, int>();

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var counts = await db.WorkspaceFeatureContexts
            .AsNoTracking()
            .Where(c => workspaceIds.Contains(c.WorkspaceId)
                        && c.Kind != WorkspaceFeatureContextKind.Workspace
                        && c.WorkspaceFeature != null)
            .GroupBy(c => c.WorkspaceId)
            .Select(g => new { WorkspaceId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        return counts.ToDictionary(x => x.WorkspaceId, x => x.Count);
    }

    private static WorkspaceFeatureContextInfo ToInfo(WorkspaceFeatureContext row) => new()
    {
        ContextId = new WorkspaceFeatureContextId(row.WorkspaceFeatureContextId),
        WorkspaceId = row.WorkspaceId,
        IsSpecialWorkspace = row.Kind == WorkspaceFeatureContextKind.Workspace,
        WorkspaceFeatureId = row.WorkspaceFeatureId,
        FeatureName = row.WorkspaceFeature?.Name,
        LifecycleState = row.WorkspaceFeature?.LifecycleState.ToString(),
        LastError = row.WorkspaceFeature?.LastError,
        IsRemoveIncomplete = row.FeatureRepositories.Any(r =>
            r.RemovalOutcomeJson != null || r.State is WorkspaceFeatureRepositoryState.Removing or WorkspaceFeatureRepositoryState.Removed),
        LastSyncedAt = row.LastSyncedAt,
        IsInSync = row.IsInSync
    };
}
