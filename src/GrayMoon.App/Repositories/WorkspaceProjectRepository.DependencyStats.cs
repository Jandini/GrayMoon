using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Repositories;

public sealed partial class WorkspaceProjectRepository
{
    /// <summary>Recomputes DependencyLevel, Dependencies, and UnmatchedDeps for the special Workspace context and persists to WorkspaceRepositoryLink. Use after a repository version change (e.g. notify job) so the grid can refresh without re-reading .csproj files.</summary>
    public async Task RecomputeAndPersistRepositoryDependencyStatsAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var contextId = await ResolveSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        await RecomputeAndPersistRepositoryDependencyStatsAsync(workspaceId, contextId, cancellationToken);
    }

    /// <summary>Recomputes DependencyLevel, Dependencies, and UnmatchedDeps from current DB state (workspace projects, project dependencies, and file version configs) scoped to <paramref name="workspaceFeatureContextId"/> and persists to <see cref="WorkspaceRepositoryContextState"/> for that context. The special Workspace context additionally mirrors the result onto <see cref="WorkspaceRepositoryLink"/> for legacy readers.</summary>
    public async Task RecomputeAndPersistRepositoryDependencyStatsAsync(int workspaceId, int workspaceFeatureContextId, CancellationToken cancellationToken = default)
    {
        var workspaceProjects = await GetByWorkspaceIdAsync(workspaceId, workspaceFeatureContextId, cancellationToken);

        var uniqueEdges = new List<(int DependentProjectId, int ReferencedProjectId, string? Version)>();
        if (workspaceProjects.Count > 0)
        {
            var projectIds = workspaceProjects.Select(p => p.ProjectId).ToHashSet();
            var depRows = await dbContext.ProjectDependencies
                .AsNoTracking()
                .Where(d => projectIds.Contains(d.DependentProjectId) && projectIds.Contains(d.ReferencedProjectId))
                .Select(d => new { d.DependentProjectId, d.ReferencedProjectId, d.Version })
                .ToListAsync(cancellationToken);
            uniqueEdges = depRows
                .GroupBy(d => (d.DependentProjectId, d.ReferencedProjectId))
                .Select(g => (g.Key.DependentProjectId, g.Key.ReferencedProjectId, g.First().Version))
                .ToList();
        }

        await PersistRepositoryDependencyLevelAndDependenciesAsync(workspaceId, workspaceFeatureContextId, workspaceProjects, uniqueEdges, cancellationToken);
    }

    /// <summary>Computes dependency level and dependency count per member of the given context (<see cref="FeatureMembership.Members"/>) and persists them onto <see cref="WorkspaceRepositoryContextState"/> (and, for the special Workspace context, onto <see cref="WorkspaceRepositoryLink"/> as well). Merges project-derived repo edges with file-config repo edges (version pattern tokens).</summary>
    private async Task PersistRepositoryDependencyLevelAndDependenciesAsync(
        int workspaceId,
        int workspaceFeatureContextId,
        List<WorkspaceProject> workspaceProjects,
        List<(int DependentProjectId, int ReferencedProjectId, string? Version)> uniqueEdges,
        CancellationToken cancellationToken)
    {
        var isSpecialWorkspace = await dbContext.WorkspaceFeatureContexts
            .AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == workspaceFeatureContextId)
            .Select(c => c.Kind == WorkspaceFeatureContextKind.Workspace)
            .FirstOrDefaultAsync(cancellationToken);

        var links = await FeatureMembership.Members(dbContext, new WorkspaceFeatureContextId(workspaceFeatureContextId)).AsTracking()
            .Include(wr => wr.Repository)
            .ToListAsync(cancellationToken);
        if (links.Count == 0) return;

        var (repoIdsInWorkspace, nameToRepoId, workspaceRoleRepoIds) = BuildGraphMembership(links);

        // A Feature row whose own GitVersion has not been computed yet cannot be compared against: its edges are
        // pending, never matched or mismatched. The special Workspace context never carries the flag.
        // A Feature without its own state row for a repository does not know that repository's version either; it is
        // never the Workspace's (I6), so its edges are pending too. A row whose stored inheritance is valid for its HEAD
        // (I10) is not pending: dependents use the inherited version, which does not need its own GitVersion.
        var contextStateFlags = await dbContext.WorkspaceRepositoryContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == workspaceFeatureContextId)
            .Select(s => new { s.WorkspaceRepositoryId, s.GitVersionPending, s.HeadCommit, s.EffectiveVersion, s.EffectiveVersionKind, s.EffectiveVersionCommitSha })
            .ToListAsync(cancellationToken);
        var linkIdsWithState = contextStateFlags.Select(s => s.WorkspaceRepositoryId).ToHashSet();
        var pendingLinkIds = contextStateFlags
            .Where(s => s.GitVersionPending == true
                && !EffectiveVersionRules.IsInherited(s.EffectiveVersionKind, s.EffectiveVersion, s.EffectiveVersionCommitSha, s.HeadCommit))
            .Select(s => s.WorkspaceRepositoryId)
            .ToHashSet();
        var pendingRepoIds = isSpecialWorkspace
            ? new HashSet<int>()
            : links
                .Where(l => !linkIdsWithState.Contains(l.WorkspaceRepositoryId) || pendingLinkIds.Contains(l.WorkspaceRepositoryId))
                .Select(l => l.RepositoryId)
                .ToHashSet();

        // The same expected version the update plan compares against (the effective version), so a badge and the
        // update plan always agree.
        var (versionByRepo, _) = await GetContextVersionAndLevelByRepoAsync(workspaceId, workspaceFeatureContextId, cancellationToken);

        var byProject = workspaceProjects.Count > 0 ? workspaceProjects.ToDictionary(p => p.ProjectId) : new Dictionary<int, WorkspaceProject>();
        var edgeSets = await BuildRepoDependencyEdgeSetsAsync(
            workspaceId,
            repoIdsInWorkspace,
            nameToRepoId,
            workspaceRoleRepoIds,
            uniqueEdges,
            byProject,
            cancellationToken,
            workspaceFeatureContextId);
        var allRepoEdges = edgeSets.All;

        var inDegree = repoIdsInWorkspace.ToDictionary(id => id, _ => 0);
        var revEdges = repoIdsInWorkspace.ToDictionary(id => id, _ => new List<int>());
        foreach (var (depRepoId, refRepoId) in allRepoEdges)
        {
            if (!repoIdsInWorkspace.Contains(depRepoId) || !repoIdsInWorkspace.Contains(refRepoId)) continue;
            inDegree[depRepoId]++;
            revEdges[refRepoId].Add(depRepoId);
        }

        var levelByRepo = new Dictionary<int, int>();
        var queue = new Queue<int>(repoIdsInWorkspace.Where(rid => inDegree[rid] == 0));
        var currentLevel = 1;
        var remaining = repoIdsInWorkspace.Count;
        while (queue.Count > 0)
        {
            var levelSize = queue.Count;
            for (var i = 0; i < levelSize; i++)
            {
                var repoId = queue.Dequeue();
                levelByRepo[repoId] = currentLevel;
                remaining--;
                foreach (var depRepoId in revEdges[repoId])
                {
                    inDegree[depRepoId]--;
                    if (inDegree[depRepoId] == 0)
                        queue.Enqueue(depRepoId);
                }
            }
            currentLevel++;
        }

        var depCountByRepo = repoIdsInWorkspace.ToDictionary(id => id, _ => 0);
        foreach (var (depRepoId, _) in allRepoEdges)
            depCountByRepo[depRepoId] = depCountByRepo.GetValueOrDefault(depRepoId, 0) + 1;

        var unmatchedCountByRepo = repoIdsInWorkspace.ToDictionary(id => id, _ => 0);
        var unmatchedRepoEdges = new HashSet<(int DepRepoId, int RefRepoId)>();
        var pendingDependentRepoIds = new HashSet<int>();
        foreach (var (depId, refId, version) in uniqueEdges)
        {
            if (!byProject.TryGetValue(depId, out var depProj) || !byProject.TryGetValue(refId, out var refProj)) continue;
            if (depProj.RepositoryId == refProj.RepositoryId) continue;
            if (!repoIdsInWorkspace.Contains(depProj.RepositoryId) || !repoIdsInWorkspace.Contains(refProj.RepositoryId)) continue;
            if (IsEdgeIntoWorkspaceRole(workspaceRoleRepoIds, refProj.RepositoryId)) continue;
            if (pendingRepoIds.Contains(refProj.RepositoryId))
            {
                pendingDependentRepoIds.Add(depProj.RepositoryId);
                continue;
            }
            var refRepoVersion = versionByRepo.GetValueOrDefault(refProj.RepositoryId);
            var depVersion = version?.Trim() ?? "";
            var refVersion = refRepoVersion?.Trim() ?? "";
            if (depVersion != refVersion)
                unmatchedRepoEdges.Add((depProj.RepositoryId, refProj.RepositoryId));
        }
        foreach (var (depRepoId, _) in unmatchedRepoEdges)
            unmatchedCountByRepo[depRepoId] = unmatchedCountByRepo.GetValueOrDefault(depRepoId, 0) + 1;

        // The Workspace-role repository is always the top level, wherever its own edges would place it: it records the
        // state of every source repository, so it is updated and pushed after all of them (same rule as
        // GetContextVersionAndLevelByRepoAsync applies to every level-by-level walk).
        var sourceLevels = levelByRepo.Where(kv => !workspaceRoleRepoIds.Contains(kv.Key)).Select(kv => kv.Value).ToList();
        var workspaceRoleLevel = (sourceLevels.Count > 0 ? sourceLevels.Max() : 0) + 1;
        foreach (var repoId in workspaceRoleRepoIds)
            levelByRepo[repoId] = workspaceRoleLevel;

        int? dependencyLevelForRepo(int repoId)
        {
            if (remaining != 0) return null;
            return levelByRepo.TryGetValue(repoId, out var l) ? l : (int?)null;
        }

        var existingStates = await dbContext.WorkspaceRepositoryContextStates
            .Where(s => s.WorkspaceFeatureContextId == workspaceFeatureContextId
                && links.Select(l => l.WorkspaceRepositoryId).Contains(s.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);
        var stateByLinkId = existingStates.ToDictionary(s => s.WorkspaceRepositoryId);

        foreach (var link in links)
        {
            var level = dependencyLevelForRepo(link.RepositoryId);
            var deps = depCountByRepo.GetValueOrDefault(link.RepositoryId, 0);
            // null = pending: the version-derived comparison for this repository is not known yet.
            int? unmatched = pendingDependentRepoIds.Contains(link.RepositoryId)
                ? null
                : unmatchedCountByRepo.GetValueOrDefault(link.RepositoryId, 0);

            if (!stateByLinkId.TryGetValue(link.WorkspaceRepositoryId, out var state))
            {
                state = new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = workspaceFeatureContextId,
                    WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                    SyncStatus = link.SyncStatus
                };
                dbContext.WorkspaceRepositoryContextStates.Add(state);
            }

            state.DependencyLevel = level;
            state.Dependencies = deps;
            state.UnmatchedDeps = unmatched;

            if (isSpecialWorkspace)
            {
                link.DependencyLevel = level;
                link.Dependencies = deps;
                link.UnmatchedDeps = unmatched;
            }
        }
        // A state row added above can have been stored by the state writer meanwhile: the stats then go onto that row.
        await dbContext.SaveAdoptingStoredStateRowsAsync(
            (lost, stored) =>
            {
                stored.DependencyLevel = lost.DependencyLevel;
                stored.Dependencies = lost.Dependencies;
                stored.UnmatchedDeps = lost.UnmatchedDeps;
            },
            cancellationToken);
        logger.LogDebug("Persistence: WorkspaceRepositoryContextStates DependencyLevel/Dependencies. WorkspaceId={WorkspaceId}, ContextId={ContextId}, LinkCount={Count}", workspaceId, workspaceFeatureContextId, links.Count);
    }
}
