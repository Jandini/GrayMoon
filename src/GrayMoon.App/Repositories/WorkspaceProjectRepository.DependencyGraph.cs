using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Repositories;

public sealed partial class WorkspaceProjectRepository
{
    /// <summary>Returns repository-level dependency graph (nodes = repos, edges = repo depends on repo) across every Feature context. Includes project-derived, file-config, and custom dependency edges. Prefer the context-scoped overload below.</summary>
    public async Task<RepositoryDependencyGraph> GetRepositoryDependencyGraphAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var links = await dbContext.WorkspaceRepositories
            .AsNoTracking()
            .Include(wr => wr.Repository)
            .Where(wr => wr.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);
        if (links.Count == 0) return new RepositoryDependencyGraph(new List<RepositoryDependencyNode>(), new List<RepositoryDependencyEdge>());

        var (repoIdsInWorkspace, nameToRepoId, workspaceRoleRepoIds) = BuildGraphMembership(links);

        var projects = await GetByWorkspaceIdAsync(workspaceId, cancellationToken);
        var byProject = projects.ToDictionary(p => p.ProjectId);
        var projectEdges = await GetDependencyEdgesAsync(workspaceId, cancellationToken);
        var uniqueEdges = projectEdges
            .Where(e => byProject.ContainsKey(e.DependentProjectId) && byProject.ContainsKey(e.ReferencedProjectId))
            .Select(e => (e.DependentProjectId, e.ReferencedProjectId, (string?)null))
            .ToList();

        var edgeSets = await BuildRepoDependencyEdgeSetsAsync(
            workspaceId,
            repoIdsInWorkspace,
            nameToRepoId,
            workspaceRoleRepoIds,
            uniqueEdges,
            byProject,
            cancellationToken);

        var repoNodes = links
            .Where(wr => wr.Repository != null && !string.IsNullOrEmpty(wr.Repository.RepositoryName))
            .Select(wr => new RepositoryDependencyNode(wr.RepositoryId, wr.Repository!.RepositoryName!, wr.RepositoryType))
            .ToList();

        var edgeList = edgeSets.All.Select(e => new RepositoryDependencyEdge(e.DepRepoId, e.RefRepoId)).ToList();

        return new RepositoryDependencyGraph(repoNodes, edgeList);
    }

    /// <summary>Returns repository-level dependency graph scoped to a single context (null reproduces the legacy, unscoped behavior above): the project graph, dependency levels and unmatched-dependency comparisons feeding it all read that context's own data, never a Feature falling back to the Workspace's shared rows. For Cytoscape.</summary>
    public async Task<RepositoryDependencyGraph> GetRepositoryDependencyGraphAsync(int workspaceId, WorkspaceFeatureContextId? contextId, CancellationToken cancellationToken = default)
    {
        var loaded = await LoadContextDependencyEdgesAsync(workspaceId, contextId, cancellationToken);
        if (loaded is null) return new RepositoryDependencyGraph([], []);

        var levels = await GetContextDependencyLevelsAsync(loaded.Links, contextId, cancellationToken);
        var repoNodes = loaded.Links
            .Where(wr => wr.Repository != null && !string.IsNullOrEmpty(wr.Repository.RepositoryName))
            .Select(wr => new RepositoryDependencyNode(
                wr.RepositoryId,
                wr.Repository!.RepositoryName!,
                wr.RepositoryType,
                levels.GetValueOrDefault(wr.WorkspaceRepositoryId),
                wr.Role == WorkspaceRepositoryRole.Workspace))
            .ToList();

        var edgeList = loaded.EdgeSets.All.Select(e => new RepositoryDependencyEdge(e.DepRepoId, e.RefRepoId)).ToList();

        return new RepositoryDependencyGraph(repoNodes, edgeList);
    }

    /// <summary>
    /// Every reason <paramref name="dependentRepositoryId"/> depends directly on <paramref name="referencedRepositoryId"/>
    /// in one context. Built from the same edge sets as the repository graph, so a pair has causes exactly when the graph
    /// has its edge. Projects come first (tests after the others), then version files, then a custom dependency.
    /// </summary>
    public async Task<IReadOnlyList<RepositoryDependencyCause>> GetRepositoryDependencyCausesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int dependentRepositoryId,
        int referencedRepositoryId,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadContextDependencyEdgesAsync(workspaceId, contextId, cancellationToken);
        var pair = (dependentRepositoryId, referencedRepositoryId);
        if (loaded is null || !loaded.EdgeSets.All.Contains(pair))
            return [];

        var causes = new List<RepositoryDependencyCause>();
        if (loaded.EdgeSets.ProjectDerived.Contains(pair) || loaded.EdgeSets.GeneratedPackage.Contains(pair))
        {
            var dependentIds = loaded.ProjectsById.Values.Where(p => p.RepositoryId == dependentRepositoryId).Select(p => p.ProjectId).ToList();
            var referencedIds = loaded.ProjectsById.Values.Where(p => p.RepositoryId == referencedRepositoryId).Select(p => p.ProjectId).ToList();
            var rows = await dbContext.ProjectDependencies
                .AsNoTracking()
                .Where(d => dependentIds.Contains(d.DependentProjectId) && referencedIds.Contains(d.ReferencedProjectId))
                .Select(d => new { d.DependentProjectId, d.ReferencedProjectId, d.Version })
                .ToListAsync(cancellationToken);
            causes.AddRange(rows
                .Select(row =>
                {
                    var dependent = loaded.ProjectsById[row.DependentProjectId];
                    var referenced = loaded.ProjectsById[row.ReferencedProjectId];
                    return new RepositoryDependencyCause(
                        referenced.IsGenerated ? RepositoryDependencyCauseKind.GeneratedPackage : RepositoryDependencyCauseKind.Project,
                        dependent.ProjectName,
                        referenced.IsGenerated ? referenced.PackageId ?? referenced.ProjectName : referenced.ProjectName,
                        row.Version,
                        dependent.ProjectType == ProjectType.Test);
                })
                .Distinct()
                .OrderBy(c => c.IsTest)
                .ThenBy(c => c.DependentName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ReferencedName, StringComparer.OrdinalIgnoreCase));
        }

        causes.AddRange(loaded.EdgeSets.VersionFiles
            .Where(f => f.DepRepoId == dependentRepositoryId && f.RefRepoId == referencedRepositoryId)
            .Select(f => f.FilePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(path => new RepositoryDependencyCause(RepositoryDependencyCauseKind.VersionFile, path)));

        if (loaded.EdgeSets.Custom.Contains(pair))
            causes.Add(new RepositoryDependencyCause(RepositoryDependencyCauseKind.Custom));

        return causes;
    }

    /// <summary>
    /// The repositories that a Feature does not have as members, and every dependency with one of them at an end. A Feature
    /// knows no project of them, so the edges are those of the main checkouts. None for the special Workspace context, and for
    /// a Feature with every repository.
    /// </summary>
    public async Task<OutsideDependencies> GetOutsideDependenciesAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        var outside = await FeatureMembership.NonMembersAsync(dbContext, workspaceId, contextId, cancellationToken);
        if (outside.Count == 0)
            return OutsideDependencies.None;

        var special = await dbContext.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId && c.Kind == WorkspaceFeatureContextKind.Workspace)
            .Select(c => (int?)c.WorkspaceFeatureContextId)
            .FirstOrDefaultAsync(cancellationToken);
        // Without the context of the main checkouts nothing is known about a repository outside.
        var main = special is { } id ? await LoadContextDependencyEdgesAsync(workspaceId, new WorkspaceFeatureContextId(id), cancellationToken) : null;
        // A generated package comes from the settings of a version file, so it does not say that the projects were read.
        var withProjects = main?.ProjectsById.Values.Where(p => !p.IsGenerated).Select(p => p.RepositoryId).ToHashSet() ?? [];
        var repositories = outside.ConvertAll(o => new OutsideRepository(o.RepositoryId, o.Reason, o.LastError));
        var names = await dbContext.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId)
            .Select(l => new { l.RepositoryId, Name = l.Repository!.RepositoryName })
            .ToDictionaryAsync(l => l.RepositoryId, l => l.Name, cancellationToken);
        // Also a member: what it uses outside the Feature is known only from its projects in the main checkouts.
        var unread = names.Where(n => !withProjects.Contains(n.Key)).OrderBy(n => n.Key).Select(n => (n.Key, n.Value)).ToList();
        if (main is null)
            return new OutsideDependencies(repositories, [], unread);

        var outsideIds = repositories.Select(r => r.RepositoryId).ToHashSet();
        var edges = main.EdgeSets.All
            .Where(e => outsideIds.Contains(e.DepRepoId) || outsideIds.Contains(e.RefRepoId))
            .Select(e => new OutsideDependencyEdge(e.DepRepoId, names[e.DepRepoId], e.RefRepoId, main.EdgeSets.KindsOf(e)))
            .OrderBy(e => e.DependentRepositoryId)
            .ThenBy(e => e.ReferencedRepositoryId)
            .ToList();
        return new OutsideDependencies(repositories, edges, unread);
    }

    private sealed record ContextDependencyEdges(
        List<WorkspaceRepositoryLink> Links,
        Dictionary<int, WorkspaceProject> ProjectsById,
        RepoDependencyEdgeSets EdgeSets);

    /// <summary>The repositories, projects and edge sets of one context. Null when the workspace has no repositories.</summary>
    private async Task<ContextDependencyEdges?> LoadContextDependencyEdgesAsync(int workspaceId, WorkspaceFeatureContextId? contextId, CancellationToken cancellationToken)
    {
        // Both ends of an edge are repositories of the context: a repository a Feature does not have is not in its graph.
        var links = await (contextId is { } id ? FeatureMembership.Members(dbContext, id) : dbContext.WorkspaceRepositories.AsNoTracking())
            .Include(wr => wr.Repository)
            .Where(wr => wr.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);
        if (links.Count == 0) return null;

        var (repoIdsInWorkspace, nameToRepoId, workspaceRoleRepoIds) = BuildGraphMembership(links);

        var projects = await GetByWorkspaceIdAsync(workspaceId, contextId, cancellationToken);
        var byProject = projects.ToDictionary(p => p.ProjectId);
        var projectEdges = await GetDependencyEdgesAsync(workspaceId, contextId, cancellationToken);
        var uniqueEdges = projectEdges
            .Where(e => byProject.ContainsKey(e.DependentProjectId) && byProject.ContainsKey(e.ReferencedProjectId))
            .Select(e => (e.DependentProjectId, e.ReferencedProjectId, (string?)null))
            .ToList();

        var edgeSets = await BuildRepoDependencyEdgeSetsAsync(
            workspaceId,
            repoIdsInWorkspace,
            nameToRepoId,
            workspaceRoleRepoIds,
            uniqueEdges,
            byProject,
            cancellationToken,
            contextId?.Value);

        return new ContextDependencyEdges(links, byProject, edgeSets);
    }

    /// <summary>
    /// Dependency levels by workspace repository id. The special Workspace (and the unscoped read) keeps them on the shared
    /// link; a Feature has its own state rows, and a repository without one has no known level.
    /// </summary>
    private async Task<Dictionary<int, int?>> GetContextDependencyLevelsAsync(
        List<WorkspaceRepositoryLink> links,
        WorkspaceFeatureContextId? contextId,
        CancellationToken cancellationToken)
    {
        if (contextId is { } id)
        {
            var isSpecialWorkspace = await dbContext.WorkspaceFeatureContexts
                .AsNoTracking()
                .AnyAsync(c => c.WorkspaceFeatureContextId == id.Value && c.Kind == WorkspaceFeatureContextKind.Workspace, cancellationToken);
            if (!isSpecialWorkspace)
            {
                return await dbContext.WorkspaceRepositoryContextStates
                    .AsNoTracking()
                    .Where(s => s.WorkspaceFeatureContextId == id.Value)
                    .ToDictionaryAsync(s => s.WorkspaceRepositoryId, s => s.DependencyLevel, cancellationToken);
            }
        }

        return links.ToDictionary(l => l.WorkspaceRepositoryId, l => l.DependencyLevel);
    }

    /// <summary>Returns referenced repository IDs derived from csproj and file-version config for the given dependent repository (implicit, non-custom edges).</summary>
    public async Task<HashSet<int>> GetImplicitReferencedRepoIdsAsync(
        int workspaceId,
        int dependentRepositoryId,
        CancellationToken cancellationToken = default)
    {
        var bySource = await GetImplicitReferencedRepoIdsBySourceAsync(workspaceId, dependentRepositoryId, cancellationToken);
        var result = new HashSet<int>(bySource.FromProject);
        result.UnionWith(bySource.FromFile);
        result.UnionWith(bySource.FromPackage);
        return result;
    }

    /// <summary>Returns implicit referenced repository IDs for the given dependent, split by csproj vs version-file source.</summary>
    public async Task<ImplicitReferencedRepoIdsBySource> GetImplicitReferencedRepoIdsBySourceAsync(
        int workspaceId,
        int dependentRepositoryId,
        CancellationToken cancellationToken = default)
    {
        var graph = await LoadWorkspaceRepoDependencyGraphAsync(workspaceId, cancellationToken);
        if (graph is null || !graph.RepoIdsInWorkspace.Contains(dependentRepositoryId))
            return new ImplicitReferencedRepoIdsBySource([], [], []);

        var fromProject = new HashSet<int>();
        foreach (var (dep, @ref) in graph.EdgeSets.ProjectDerived)
        {
            if (dep == dependentRepositoryId)
                fromProject.Add(@ref);
        }

        var fromFile = new HashSet<int>();
        foreach (var (dep, @ref) in graph.EdgeSets.FileConfig)
        {
            if (dep == dependentRepositoryId)
                fromFile.Add(@ref);
        }

        var fromPackage = new HashSet<int>();
        foreach (var (dep, @ref) in graph.EdgeSets.GeneratedPackage)
        {
            if (dep == dependentRepositoryId)
                fromPackage.Add(@ref);
        }

        return new ImplicitReferencedRepoIdsBySource(fromProject, fromFile, fromPackage);
    }

    /// <summary>
    /// Repo IDs that must not appear in the custom-dependencies picker for the given dependent
    /// because adding them would create a cycle. Already-existing dependencies of the dependent are excluded from this set.
    /// The Workspace-role repository is always in it: nothing may depend on it (see <see cref="IsEdgeIntoWorkspaceRole"/>).
    /// </summary>
    public async Task<HashSet<int>> GetCircularCustomDependencyRepoIdsAsync(
        int workspaceId,
        int dependentRepositoryId,
        CancellationToken cancellationToken = default)
    {
        var graph = await LoadWorkspaceRepoDependencyGraphAsync(workspaceId, cancellationToken);
        if (graph is null || !graph.RepoIdsInWorkspace.Contains(dependentRepositoryId))
            return [];

        var allEdges = graph.EdgeSets.All.ToHashSet();
        var forwardAdjacency = BuildForwardAdjacency(allEdges);
        var existingDepsOfDependent = allEdges
            .Where(e => e.DepRepoId == dependentRepositoryId)
            .Select(e => e.RefRepoId)
            .ToHashSet();

        var circular = new HashSet<int>();
        foreach (var candidateRepoId in graph.RepoIdsInWorkspace)
        {
            if (candidateRepoId == dependentRepositoryId)
                continue;
            if (IsEdgeIntoWorkspaceRole(graph.WorkspaceRoleRepoIds, candidateRepoId))
            {
                circular.Add(candidateRepoId);
                continue;
            }
            if (existingDepsOfDependent.Contains(candidateRepoId))
                continue;
            if (WouldCreateCycleOnAdd(allEdges, forwardAdjacency, dependentRepositoryId, candidateRepoId))
                circular.Add(candidateRepoId);
        }

        return circular;
    }

    private static Dictionary<int, List<int>> BuildForwardAdjacency(HashSet<(int DepRepoId, int RefRepoId)> edges)
    {
        var adjacency = new Dictionary<int, List<int>>();
        foreach (var (dep, @ref) in edges)
        {
            if (!adjacency.TryGetValue(dep, out var refs))
            {
                refs = [];
                adjacency[dep] = refs;
            }

            refs.Add(@ref);
        }

        return adjacency;
    }

    private static bool WouldCreateCycleOnAdd(
        HashSet<(int DepRepoId, int RefRepoId)> edges,
        Dictionary<int, List<int>> forwardAdjacency,
        int dependentRepositoryId,
        int candidateRepositoryId)
    {
        if (dependentRepositoryId == candidateRepositoryId)
            return true;
        if (edges.Contains((dependentRepositoryId, candidateRepositoryId)))
            return false;

        var visited = new HashSet<int> { candidateRepositoryId };
        var queue = new Queue<int>();
        queue.Enqueue(candidateRepositoryId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current == dependentRepositoryId)
                return true;
            if (!forwardAdjacency.TryGetValue(current, out var refs))
                continue;
            foreach (var next in refs)
            {
                if (visited.Add(next))
                    queue.Enqueue(next);
            }
        }

        return false;
    }

    private sealed record WorkspaceRepoDependencyGraph(
        HashSet<int> RepoIdsInWorkspace,
        HashSet<int> WorkspaceRoleRepoIds,
        RepoDependencyEdgeSets EdgeSets);

    private async Task<WorkspaceRepoDependencyGraph?> LoadWorkspaceRepoDependencyGraphAsync(
        int workspaceId,
        CancellationToken cancellationToken)
    {
        var links = await dbContext.WorkspaceRepositories
            .AsNoTracking()
            .Include(wr => wr.Repository)
            .Where(wr => wr.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return null;

        var (repoIdsInWorkspace, nameToRepoId, workspaceRoleRepoIds) = BuildGraphMembership(links);

        var projects = await GetByWorkspaceIdAsync(workspaceId, cancellationToken);
        var byProject = projects.ToDictionary(p => p.ProjectId);
        var projectEdges = await GetDependencyEdgesAsync(workspaceId, cancellationToken);
        var uniqueEdges = projectEdges
            .Where(e => byProject.ContainsKey(e.DependentProjectId) && byProject.ContainsKey(e.ReferencedProjectId))
            .Select(e => (e.DependentProjectId, e.ReferencedProjectId, (string?)null))
            .ToList();

        var edgeSets = await BuildRepoDependencyEdgeSetsAsync(
            workspaceId,
            repoIdsInWorkspace,
            nameToRepoId,
            workspaceRoleRepoIds,
            uniqueEdges,
            byProject,
            cancellationToken);

        return new WorkspaceRepoDependencyGraph(repoIdsInWorkspace, workspaceRoleRepoIds, edgeSets);
    }

    private sealed record RepoDependencyEdgeSets(
        HashSet<(int DepRepoId, int RefRepoId)> ProjectDerived,
        HashSet<(int DepRepoId, int RefRepoId)> GeneratedPackage,
        HashSet<(int DepRepoId, int RefRepoId)> FileConfig,
        List<(int DepRepoId, int RefRepoId, string FilePath)> VersionFiles,
        HashSet<(int DepRepoId, int RefRepoId)> Custom,
        List<(int DepRepoId, int RefRepoId)> All)
    {
        public IReadOnlyList<RepositoryDependencyCauseKind> KindsOf((int DepRepoId, int RefRepoId) edge)
        {
            var kinds = new List<RepositoryDependencyCauseKind>();
            if (ProjectDerived.Contains(edge))
                kinds.Add(RepositoryDependencyCauseKind.Project);
            if (GeneratedPackage.Contains(edge))
                kinds.Add(RepositoryDependencyCauseKind.GeneratedPackage);
            if (FileConfig.Contains(edge))
                kinds.Add(RepositoryDependencyCauseKind.VersionFile);
            if (Custom.Contains(edge))
                kinds.Add(RepositoryDependencyCauseKind.Custom);
            return kinds;
        }
    }

    /// <summary>
    /// Every repository of the Workspace takes part in the dependency graph, the Workspace-role repository too: its own
    /// .csproj files, version files and custom dependencies make it depend on source repositories. It is the top of the
    /// graph, so <c>WorkspaceRoleRepoIds</c> lets edge builders drop any edge pointing at it (see <see cref="IsEdgeIntoWorkspaceRole"/>).
    /// </summary>
    private static (HashSet<int> RepoIds, Dictionary<string, int> NameToRepoId, HashSet<int> WorkspaceRoleRepoIds) BuildGraphMembership(
        IEnumerable<WorkspaceRepositoryLink> links)
    {
        var repoIds = new HashSet<int>();
        var workspaceRoleRepoIds = new HashSet<int>();
        var nameToRepoId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var wr in links)
        {
            repoIds.Add(wr.RepositoryId);
            if (wr.Role == WorkspaceRepositoryRole.Workspace)
                workspaceRoleRepoIds.Add(wr.RepositoryId);
            if (wr.Repository != null && !string.IsNullOrEmpty(wr.Repository.RepositoryName))
            {
                var name = wr.Repository.RepositoryName.Trim();
                if (!nameToRepoId.ContainsKey(name))
                    nameToRepoId[name] = wr.RepositoryId;
            }
        }

        return (repoIds, nameToRepoId, workspaceRoleRepoIds);
    }

    /// <summary>
    /// True when <paramref name="referencedRepoId"/> is the Workspace-role repository. Nothing may depend on it: it records
    /// the state of every source repository, so it is always updated and pushed last, and an edge into it (a source .csproj
    /// referencing one of its projects, a version-file token or a custom dependency naming it) would only create a cycle.
    /// </summary>
    private static bool IsEdgeIntoWorkspaceRole(IReadOnlySet<int> workspaceRoleRepoIds, int referencedRepoId)
        => workspaceRoleRepoIds.Contains(referencedRepoId);

    private async Task<RepoDependencyEdgeSets> BuildRepoDependencyEdgeSetsAsync(
        int workspaceId,
        HashSet<int> repoIdsInWorkspace,
        Dictionary<string, int> nameToRepoId,
        HashSet<int> workspaceRoleRepoIds,
        List<(int DependentProjectId, int ReferencedProjectId, string? Version)> uniqueEdges,
        Dictionary<int, WorkspaceProject> byProject,
        CancellationToken cancellationToken,
        int? workspaceFeatureContextId = null)
    {
        // Split project-derived edges into real (physical .csproj to .csproj) and generated-package edges (the
        // referenced project is a virtual/generated WorkspaceProject inferred from a configured .csproj version
        // file) so the Custom Dependencies dialog can badge them distinctly, even though both flow into the same
        // dependency-level/push/restore machinery via the "All" union below.
        var projectDerivedRepoEdges = new HashSet<(int DepRepoId, int RefRepoId)>();
        var generatedPackageRepoEdges = new HashSet<(int DepRepoId, int RefRepoId)>();
        foreach (var (depId, refId, _) in uniqueEdges)
        {
            if (!byProject.TryGetValue(depId, out var depProj) || !byProject.TryGetValue(refId, out var refProj)) continue;
            if (depProj.RepositoryId == refProj.RepositoryId) continue;
            if (!repoIdsInWorkspace.Contains(depProj.RepositoryId) || !repoIdsInWorkspace.Contains(refProj.RepositoryId)) continue;
            if (IsEdgeIntoWorkspaceRole(workspaceRoleRepoIds, refProj.RepositoryId)) continue;

            if (refProj.IsGenerated)
                generatedPackageRepoEdges.Add((depProj.RepositoryId, refProj.RepositoryId));
            else
                projectDerivedRepoEdges.Add((depProj.RepositoryId, refProj.RepositoryId));
        }

        var fileConfigRepoEdges = new HashSet<(int DepRepoId, int RefRepoId)>();
        var versionFiles = new List<(int DepRepoId, int RefRepoId, string FilePath)>();
        var configs = await versionConfigRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken);

        // Context-scoped "missing on disk" check (§7/AGENTS.md "Feature-context scoping") when a context was
        // supplied: WorkspaceFile.IsMissingOnDisk alone is the special Workspace's own answer, so a Feature's
        // file-config dependency edges must instead read that Feature's own WorkspaceFileContextState row
        // (falling back to the shared flag only when no such row exists and this is the special Workspace).
        // Callers that did not pass a context (existing dependency-graph-visualization call sites, unchanged
        // in this pass) keep the legacy shared-flag-only behavior.
        Dictionary<int, bool?>? missingFlagsByFileId = null;
        if (workspaceFeatureContextId is int ctxId)
        {
            var isSpecialWorkspace = await dbContext.WorkspaceFeatureContexts
                .AsNoTracking()
                .Where(c => c.WorkspaceFeatureContextId == ctxId)
                .Select(c => c.Kind == WorkspaceFeatureContextKind.Workspace)
                .FirstOrDefaultAsync(cancellationToken);
            var fileIds = configs.Where(c => c.File != null).Select(c => c.File!.FileId).Distinct().ToList();
            var states = await dbContext.WorkspaceFileContextStates
                .AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == ctxId && fileIds.Contains(s.FileId))
                .ToDictionaryAsync(s => s.FileId, cancellationToken);
            missingFlagsByFileId = new Dictionary<int, bool?>();
            foreach (var fileId in fileIds)
            {
                if (states.TryGetValue(fileId, out var state))
                    missingFlagsByFileId[fileId] = state.IsMissingOnDisk;
                else if (isSpecialWorkspace)
                    missingFlagsByFileId[fileId] = configs.First(c => c.File!.FileId == fileId).File!.IsMissingOnDisk;
                else
                    missingFlagsByFileId[fileId] = null;
            }
        }

        foreach (var cfg in configs)
        {
            var isMissing = missingFlagsByFileId != null
                ? cfg.File != null && (missingFlagsByFileId.GetValueOrDefault(cfg.File.FileId) == true)
                : cfg.File?.IsMissingOnDisk == true;
            if (isMissing) continue;
            var fileRepoId = cfg.File?.RepositoryId;
            if (!fileRepoId.HasValue || fileRepoId.Value == 0 || !repoIdsInWorkspace.Contains(fileRepoId.Value)) continue;
            var dependentRepoId = fileRepoId.Value;
            var tokens = WorkspaceFileVersionService.ExtractTokens(cfg.VersionPattern);
            foreach (var token in tokens)
            {
                if (!nameToRepoId.TryGetValue(token.RepositoryName, out var referencedRepoId)) continue;
                if (referencedRepoId == dependentRepoId) continue;
                if (IsEdgeIntoWorkspaceRole(workspaceRoleRepoIds, referencedRepoId)) continue;
                fileConfigRepoEdges.Add((dependentRepoId, referencedRepoId));
                versionFiles.Add((dependentRepoId, referencedRepoId, cfg.File!.FilePath));
            }
        }

        var customRepoEdges = (await customDependencyRepository.GetRepoEdgesByWorkspaceIdAsync(workspaceId, cancellationToken))
            .Where(e => repoIdsInWorkspace.Contains(e.DepRepoId) && repoIdsInWorkspace.Contains(e.RefRepoId)
                && !IsEdgeIntoWorkspaceRole(workspaceRoleRepoIds, e.RefRepoId))
            .ToHashSet();

        var allRepoEdges = projectDerivedRepoEdges
            .Union(generatedPackageRepoEdges)
            .Union(fileConfigRepoEdges)
            .Union(customRepoEdges)
            .Distinct()
            .ToList();

        return new RepoDependencyEdgeSets(projectDerivedRepoEdges, generatedPackageRepoEdges, fileConfigRepoEdges, versionFiles, customRepoEdges, allRepoEdges);
    }
}
