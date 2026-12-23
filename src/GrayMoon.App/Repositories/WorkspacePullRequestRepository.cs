using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Repositories;

/// <summary>Persistence for pull request state per workspace-repository link. Single place for all PR table read/write.</summary>
public sealed class WorkspacePullRequestRepository(IDbContextFactory<AppDbContext> dbContextFactory, ILogger<WorkspacePullRequestRepository> logger)
{
    /// <summary>Returns persisted PR state for all repositories in the workspace, keyed by RepositoryId. Missing row yields null (no PR or not yet checked).</summary>
    public async Task<IReadOnlyDictionary<int, PullRequestInfo?>> GetByWorkspaceIdAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var links = await dbContext.WorkspaceRepositories
            .AsNoTracking()
            .Include(wr => wr.PullRequest)
            .Where(wr => wr.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

        var result = new Dictionary<int, PullRequestInfo?>();
        foreach (var link in links)
        {
            if (link.PullRequest == null) continue;
            // A row that records no pull request in either repository means "checked, none" (null value, key present).
            result[link.RepositoryId] = link.PullRequest.ToPullRequestInfo();
        }
        return result;
    }

    /// <summary>
    /// Context-aware counterpart of <see cref="GetByWorkspaceIdAsync"/> — reads
    /// <see cref="WorkspaceRepositoryContextPullRequest"/> for the given Feature context instead of the
    /// legacy workspace-link PR row. Keyed by RepositoryId. Missing row omitted (no PR or not yet checked).
    /// </summary>
    public async Task<IReadOnlyDictionary<int, PullRequestInfo?>> GetByWorkspaceIdContextAsync(
        int workspaceId, int contextId, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var rows = await dbContext.WorkspaceRepositoryContextPullRequests
            .AsNoTracking()
            .Where(pr => pr.WorkspaceFeatureContextId == contextId
                         && pr.WorkspaceRepository!.WorkspaceId == workspaceId)
            .Include(pr => pr.WorkspaceRepository)
            .ToListAsync(cancellationToken);

        var result = new Dictionary<int, PullRequestInfo?>();
        foreach (var row in rows)
        {
            if (row.WorkspaceRepository == null) continue;
            result[row.WorkspaceRepository.RepositoryId] = row.ToPullRequestInfo();
        }
        return result;
    }

    /// <summary>
    /// Inserts or updates the PR row for the given workspace-repo link. Pass null to persist "no PR" with LastCheckedAt.
    /// Uses its own factory-created <see cref="AppDbContext"/> (rather than a shared, circuit-scoped instance) because
    /// callers such as bulk merge run many of these concurrently via a bounded <c>Task.WhenAll</c> fan-out - a shared
    /// context there throws "A second operation was started on this context instance before a previous operation
    /// completed." and can leave the shared instance unusable for the rest of the circuit (e.g. the Git Changes page).
    /// </summary>
    /// <remarks>
    /// Every Upsert method of this class reads the row, decides and saves, and nothing serializes its callers
    /// (the polling loop of each open tab, the hook sync, a forced refresh inside an operation). Each one
    /// therefore runs its whole read-decide-save through <see cref="DbWriteConflict.RetryAsync(Func{Task}, CancellationToken)"/>
    /// on a new context per attempt, so a caller that lost the race reads what the other one stored and still
    /// stores what it was asked to store.
    /// </remarks>
    /// <returns>True when a field a badge shows changed (<see cref="HasBadgeChanges"/>); every Upsert method answers the same.</returns>
    public async Task<bool> UpsertAsync(int workspaceRepositoryId, PullRequestInfo? pr, CancellationToken cancellationToken = default)
    {
        var changed = false;
        await DbWriteConflict.RetryAsync(async () => changed = await UpsertOnceAsync(workspaceRepositoryId, pr, cancellationToken), cancellationToken);
        logger.LogTrace("Upserted PR for WorkspaceRepositoryId={WorkspaceRepositoryId}, PR#={Number}", workspaceRepositoryId, pr?.Number);
        return changed;
    }

    /// <summary>
    /// True when the pending save adds or removes a pull request row or changes one of its fields other than
    /// <c>LastCheckedAt</c>: what a reader shows changed, so it is told (a poll that found the same answer is not news).
    /// </summary>
    private static bool HasBadgeChanges(AppDbContext dbContext)
    {
        dbContext.ChangeTracker.DetectChanges();
        return dbContext.ChangeTracker.Entries().Any(e => e.State is EntityState.Added or EntityState.Deleted
            || e.State == EntityState.Modified && e.Properties.Any(p => p.IsModified && p.Metadata.Name != nameof(WorkspaceRepositoryPullRequest.LastCheckedAt)));
    }

    private async Task<bool> UpsertOnceAsync(int workspaceRepositoryId, PullRequestInfo? pr, CancellationToken cancellationToken)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var now = DateTime.UtcNow;
        var existing = await dbContext.WorkspaceRepositoryPullRequests
            .FirstOrDefaultAsync(prr => prr.WorkspaceRepositoryId == workspaceRepositoryId, cancellationToken);

        if (existing != null)
        {
            existing.PullRequestNumber = pr?.Number;
            existing.State = pr?.State;
            existing.Mergeable = pr?.Mergeable;
            existing.MergeableState = pr?.MergeableState;
            existing.HtmlUrl = pr?.HtmlUrl;
            existing.MergedAt = pr?.MergedAt;
            existing.ChangedFiles = pr?.ChangedFiles;
            existing.LastCheckedAt = now;
        }
        else
        {
            dbContext.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest
            {
                WorkspaceRepositoryId = workspaceRepositoryId,
                PullRequestNumber = pr?.Number,
                State = pr?.State,
                Mergeable = pr?.Mergeable,
                MergeableState = pr?.MergeableState,
                HtmlUrl = pr?.HtmlUrl,
                MergedAt = pr?.MergedAt,
                ChangedFiles = pr?.ChangedFiles,
                LastCheckedAt = now
            });
        }

        var changed = HasBadgeChanges(dbContext);
        await dbContext.SaveChangesAsync(cancellationToken);
        return changed;
    }

    /// <summary>
    /// Inserts or updates every PR row on one factory context and one save. Null <see cref="PullRequestInfo"/>
    /// clears the scalar fields and keeps the row, matching <see cref="UpsertAsync"/>.
    /// </summary>
    public async Task<bool> UpsertManyAsync(
        IReadOnlyList<(int WorkspaceRepositoryId, PullRequestInfo? Pr)> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
            return false;

        var changed = false;
        await DbWriteConflict.RetryAsync(
            async () =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
                var ids = items.Select(i => i.WorkspaceRepositoryId).Distinct().ToList();
                var existing = await dbContext.WorkspaceRepositoryPullRequests
                    .Where(prr => ids.Contains(prr.WorkspaceRepositoryId))
                    .ToListAsync(cancellationToken);
                var byId = existing.ToDictionary(prr => prr.WorkspaceRepositoryId);
                var now = DateTime.UtcNow;
                foreach (var (workspaceRepositoryId, pr) in items)
                {
                    if (!byId.TryGetValue(workspaceRepositoryId, out var row))
                    {
                        row = new WorkspaceRepositoryPullRequest { WorkspaceRepositoryId = workspaceRepositoryId };
                        dbContext.WorkspaceRepositoryPullRequests.Add(row);
                        byId[workspaceRepositoryId] = row;
                    }

                    ApplyLegacy(row, pr, now);
                }

                changed = HasBadgeChanges(dbContext);
                await dbContext.SaveChangesAsync(cancellationToken);
            },
            cancellationToken);
        return changed;
    }

    /// <summary>
    /// Inserts, updates, or removes the PR row for a Feature context (<see cref="WorkspaceRepositoryContextPullRequest"/>),
    /// keyed by (ContextId, WorkspaceRepositoryId) rather than the legacy WorkspaceRepositoryId-only row - see design
    /// doc §17. Pass null to remove the row (no PR / no branch to have one).
    /// </summary>
    public async Task<bool> UpsertContextAsync(int contextId, int workspaceRepositoryId, PullRequestInfo? pr, CancellationToken cancellationToken = default)
    {
        var changed = false;
        await DbWriteConflict.RetryAsync(async () => changed = await UpsertContextOnceAsync(contextId, workspaceRepositoryId, pr, cancellationToken), cancellationToken);
        if (pr != null)
        {
            logger.LogTrace(
                "Upserted context PR for ContextId={ContextId}, WorkspaceRepositoryId={WorkspaceRepositoryId}, PR#={Number}",
                contextId, workspaceRepositoryId, pr.Number);
        }
        return changed;
    }

    private async Task<bool> UpsertContextOnceAsync(int contextId, int workspaceRepositoryId, PullRequestInfo? pr, CancellationToken cancellationToken)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var existing = await dbContext.WorkspaceRepositoryContextPullRequests
            .FirstOrDefaultAsync(
                prr => prr.WorkspaceFeatureContextId == contextId && prr.WorkspaceRepositoryId == workspaceRepositoryId,
                cancellationToken);

        if (pr == null)
        {
            if (existing != null)
            {
                dbContext.WorkspaceRepositoryContextPullRequests.Remove(existing);
                await dbContext.SaveChangesAsync(cancellationToken);
                return true;
            }
            return false;
        }

        var now = DateTime.UtcNow;
        if (existing != null)
        {
            existing.PullRequestNumber = pr.Number;
            existing.State = pr.State;
            existing.Mergeable = pr.Mergeable;
            existing.MergeableState = pr.MergeableState;
            existing.HtmlUrl = pr.HtmlUrl;
            existing.MergedAt = pr.MergedAt;
            existing.ChangedFiles = pr.ChangedFiles;
            existing.LastCheckedAt = now;
        }
        else
        {
            dbContext.WorkspaceRepositoryContextPullRequests.Add(new WorkspaceRepositoryContextPullRequest
            {
                WorkspaceFeatureContextId = contextId,
                WorkspaceRepositoryId = workspaceRepositoryId,
                PullRequestNumber = pr.Number,
                State = pr.State,
                Mergeable = pr.Mergeable,
                MergeableState = pr.MergeableState,
                HtmlUrl = pr.HtmlUrl,
                MergedAt = pr.MergedAt,
                ChangedFiles = pr.ChangedFiles,
                LastCheckedAt = now
            });
        }

        var changed = HasBadgeChanges(dbContext);
        await dbContext.SaveChangesAsync(cancellationToken);
        return changed;
    }

    /// <summary>
    /// Inserts, updates, or removes every context PR row on one factory context and one save.
    /// Null <see cref="PullRequestInfo"/> deletes the row, matching <see cref="UpsertContextAsync"/>.
    /// </summary>
    public async Task<bool> UpsertContextManyAsync(
        int contextId,
        IReadOnlyList<(int WorkspaceRepositoryId, PullRequestInfo? Pr)> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
            return false;

        var changed = false;
        await DbWriteConflict.RetryAsync(
            async () =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
                var ids = items.Select(i => i.WorkspaceRepositoryId).Distinct().ToList();
                var existing = await dbContext.WorkspaceRepositoryContextPullRequests
                    .Where(prr => prr.WorkspaceFeatureContextId == contextId && ids.Contains(prr.WorkspaceRepositoryId))
                    .ToListAsync(cancellationToken);
                var byId = existing.ToDictionary(prr => prr.WorkspaceRepositoryId);
                var now = DateTime.UtcNow;
                foreach (var (workspaceRepositoryId, pr) in items)
                {
                    byId.TryGetValue(workspaceRepositoryId, out var row);
                    if (pr == null)
                    {
                        if (row != null)
                        {
                            dbContext.WorkspaceRepositoryContextPullRequests.Remove(row);
                            byId.Remove(workspaceRepositoryId);
                        }

                        continue;
                    }

                    if (row == null)
                    {
                        row = new WorkspaceRepositoryContextPullRequest
                        {
                            WorkspaceFeatureContextId = contextId,
                            WorkspaceRepositoryId = workspaceRepositoryId
                        };
                        dbContext.WorkspaceRepositoryContextPullRequests.Add(row);
                        byId[workspaceRepositoryId] = row;
                    }

                    ApplyContext(row, pr, now);
                }

                changed = HasBadgeChanges(dbContext);
                await dbContext.SaveChangesAsync(cancellationToken);
            },
            cancellationToken);
        return changed;
    }

    /// <summary>
    /// Fork-aware counterpart of <see cref="UpsertManyAsync"/>: writes both the pull request in the cloned repository and the one in its
    /// upstream repository on one factory context and one save. <see cref="BranchPullRequests.None"/> clears both slots and keeps the row.
    /// With <see cref="BranchPullRequests.ParentUnknown"/> the stored upstream slot is left as it is.
    /// </summary>
    public async Task<bool> UpsertBranchPullRequestsManyAsync(
        IReadOnlyList<(int WorkspaceRepositoryId, BranchPullRequests Prs)> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
            return false;

        var changed = false;
        await DbWriteConflict.RetryAsync(
            async () =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
                var ids = items.Select(i => i.WorkspaceRepositoryId).Distinct().ToList();
                var existing = await dbContext.WorkspaceRepositoryPullRequests
                    .Where(prr => ids.Contains(prr.WorkspaceRepositoryId))
                    .ToListAsync(cancellationToken);
                var byId = existing.ToDictionary(prr => prr.WorkspaceRepositoryId);
                var now = DateTime.UtcNow;
                foreach (var (workspaceRepositoryId, prs) in items)
                {
                    if (!byId.TryGetValue(workspaceRepositoryId, out var row))
                    {
                        row = new WorkspaceRepositoryPullRequest { WorkspaceRepositoryId = workspaceRepositoryId };
                        dbContext.WorkspaceRepositoryPullRequests.Add(row);
                        byId[workspaceRepositoryId] = row;
                    }

                    ApplyLegacy(row, prs.Own, now);
                    if (!prs.ParentUnknown)
                        ApplyParent(row, prs.Parent);
                }

                changed = HasBadgeChanges(dbContext);
                await dbContext.SaveChangesAsync(cancellationToken);
            },
            cancellationToken);
        return changed;
    }

    /// <summary>Fork-aware counterpart of <see cref="UpsertContextManyAsync"/>. A <see cref="BranchPullRequests"/> with neither slot deletes the row, unless it is <see cref="BranchPullRequests.ParentUnknown"/> and the row holds an upstream pull request.</summary>
    public async Task<bool> UpsertContextBranchPullRequestsManyAsync(
        int contextId,
        IReadOnlyList<(int WorkspaceRepositoryId, BranchPullRequests Prs)> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
            return false;

        var changed = false;
        await DbWriteConflict.RetryAsync(
            async () =>
            {
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
                var ids = items.Select(i => i.WorkspaceRepositoryId).Distinct().ToList();
                var existing = await dbContext.WorkspaceRepositoryContextPullRequests
                    .Where(prr => prr.WorkspaceFeatureContextId == contextId && ids.Contains(prr.WorkspaceRepositoryId))
                    .ToListAsync(cancellationToken);
                var byId = existing.ToDictionary(prr => prr.WorkspaceRepositoryId);
                var now = DateTime.UtcNow;
                foreach (var (workspaceRepositoryId, prs) in items)
                {
                    byId.TryGetValue(workspaceRepositoryId, out var row);
                    if (prs.Own == null && prs.Parent == null && !(prs.ParentUnknown && row?.ParentPullRequestNumber != null))
                    {
                        if (row != null)
                        {
                            dbContext.WorkspaceRepositoryContextPullRequests.Remove(row);
                            byId.Remove(workspaceRepositoryId);
                        }

                        continue;
                    }

                    if (row == null)
                    {
                        row = new WorkspaceRepositoryContextPullRequest
                        {
                            WorkspaceFeatureContextId = contextId,
                            WorkspaceRepositoryId = workspaceRepositoryId
                        };
                        dbContext.WorkspaceRepositoryContextPullRequests.Add(row);
                        byId[workspaceRepositoryId] = row;
                    }

                    ApplyContext(row, prs.Own, now);
                    if (!prs.ParentUnknown)
                        ApplyParent(row, prs.Parent);
                }

                changed = HasBadgeChanges(dbContext);
                await dbContext.SaveChangesAsync(cancellationToken);
            },
            cancellationToken);
        return changed;
    }

    private static void ApplyParent(WorkspaceRepositoryPullRequest row, PullRequestInfo? pr)
    {
        row.ParentPullRequestNumber = pr?.Number;
        row.ParentState = pr?.State;
        row.ParentMergeable = pr?.Mergeable;
        row.ParentMergeableState = pr?.MergeableState;
        row.ParentHtmlUrl = pr?.HtmlUrl;
        row.ParentMergedAt = pr?.MergedAt;
        row.ParentChangedFiles = pr?.ChangedFiles;
    }

    private static void ApplyParent(WorkspaceRepositoryContextPullRequest row, PullRequestInfo? pr)
    {
        row.ParentPullRequestNumber = pr?.Number;
        row.ParentState = pr?.State;
        row.ParentMergeable = pr?.Mergeable;
        row.ParentMergeableState = pr?.MergeableState;
        row.ParentHtmlUrl = pr?.HtmlUrl;
        row.ParentMergedAt = pr?.MergedAt;
        row.ParentChangedFiles = pr?.ChangedFiles;
    }

    private static void ApplyLegacy(WorkspaceRepositoryPullRequest row, PullRequestInfo? pr, DateTime now)
    {
        row.PullRequestNumber = pr?.Number;
        row.State = pr?.State;
        row.Mergeable = pr?.Mergeable;
        row.MergeableState = pr?.MergeableState;
        row.HtmlUrl = pr?.HtmlUrl;
        row.MergedAt = pr?.MergedAt;
        row.ChangedFiles = pr?.ChangedFiles;
        row.LastCheckedAt = now;
    }

    private static void ApplyContext(WorkspaceRepositoryContextPullRequest row, PullRequestInfo? pr, DateTime now)
    {
        row.PullRequestNumber = pr?.Number;
        row.State = pr?.State;
        row.Mergeable = pr?.Mergeable;
        row.MergeableState = pr?.MergeableState;
        row.HtmlUrl = pr?.HtmlUrl;
        row.MergedAt = pr?.MergedAt;
        row.ChangedFiles = pr?.ChangedFiles;
        row.LastCheckedAt = now;
    }
}
