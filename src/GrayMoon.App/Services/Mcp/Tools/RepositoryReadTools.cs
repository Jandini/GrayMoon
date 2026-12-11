using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary><c>gm_repository_details</c>: the stored state of named repositories of a context.</summary>
public sealed class RepositoryDetailsTool(McpWorkspaceAccess access, McpContextReads reads) : IMcpTool
{
    private const int MaxIds = 20;

    public McpToolDefinition Definition { get; } = new(
        "gm_repository_details",
        "Repository details",
        "Stored state of up to 20 repositories of a context, by repository id. Ids that are not in the context are listed as notFound.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Repository ids (from gm_workspace_status or gm_repository_search).", MaxIds, required: true)),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var ids = call.Arguments.IntListOrNull("repositoryIds")!;
        if (ids.Count == 0)
            return McpResult.Refused("EmptySelection", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository.");

        var rows = await reads.LoadAsync(context!, ids, cancellationToken);
        var found = rows.Select(r => r.RepositoryId).ToHashSet();
        var notFound = ids.Where(id => !found.Contains(id)).ToList();
        return McpResult.Query(
            rows.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches,
            McpCoverage.Complete,
            new
            {
                contextId = context!.ContextId,
                stateRevision = context.StateRevision,
                repositories = rows.Select(r => new
                {
                    state = McpContextReads.Project(r),
                    owner = r.Owner,
                    defaultBranch = r.DefaultBranch,
                    aheadOfDefault = r.State?.DefaultBranchAheadCommits,
                    gitVersion = r.State?.GitVersion,
                    effectiveVersion = r.State?.EffectiveVersion,
                    dependencies = r.State?.Dependencies,
                    unmatchedDependencies = r.State?.UnmatchedDeps,
                    outOfDateFileLines = r.State?.OutOfDateFileLines,
                    changesScannedAt = r.Changes?.WorkerScannedAt,
                    changesError = r.Changes?.LastErrorMessage,
                    inProgress = r.Changes is null ? null : InProgress(r.Changes),
                    pullRequest = r.PullRequest is null ? null : new
                    {
                        number = r.PullRequest.Number,
                        state = r.PullRequest.State,
                        mergeable = r.PullRequest.Mergeable,
                        mergeableState = r.PullRequest.MergeableState,
                        url = r.PullRequest.Url,
                        checkedAt = r.PullRequest.LastCheckedAt,
                    },
                }),
                notFound = notFound.Count == 0 ? null : notFound,
            });
    }

    private static string? InProgress(Models.WorkspaceGitContextRepositoryStatus s) =>
        s.IsMerging ? "merge" : s.IsRebasing ? "rebase" : s.IsCherryPicking ? "cherry_pick" : null;
}

/// <summary>
/// <c>gm_repository_search</c>: searches GrayMoon's repository catalog (the repositories its connectors listed) by name,
/// for a workspace the agent may use. Exact name first, then prefix, then substring. The answer says whether the
/// catalog was complete and when each connector last answered with its whole list.
/// </summary>
public sealed class RepositorySearchTool(McpWorkspaceAccess access, IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    private const int DefaultLimit = 10;
    private const int MaxLimit = 50;

    public McpToolDefinition Definition { get; } = new(
        "gm_repository_search",
        "Search repositories",
        "Search the GrayMoon repository catalog by name (exact, then prefix, then substring) and see which results are in the workspace. Local catalog only; says whether the catalog is complete.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.String("query", "Repository name or part of it.", required: true, maxLength: 200),
            McpProperty.String("owner", "Only repositories of this owner or organization (exact, case-insensitive).", maxLength: 200),
            McpProperty.Boolean("inWorkspace", "true: only repositories in the workspace; false: only those not in it. Omit for both."),
            McpToolArguments.Limit(DefaultLimit, MaxLimit)),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var workspaceId = call.Arguments.Int("workspaceId");
        if (await access.GetAsync(workspaceId, cancellationToken) is null)
            return McpResult.WorkspaceNotFound(workspaceId);

        var query = call.Arguments.StringOrNull("query")!.Trim();
        if (query.Length == 0)
            return McpResult.Refused("EmptyQuery", McpNextAction.FixArguments, "query is empty.");
        var owner = call.Arguments.StringOrNull("owner")?.Trim();
        var inWorkspace = call.Arguments.BoolOrNull("inWorkspace");
        var limit = call.Arguments.IntOrNull("limit") ?? DefaultLimit;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var connectors = await db.Connectors.AsNoTracking()
            .Where(c => c.RemovedAtUtc == null && c.IsActive)
            .Select(c => new { c.ConnectorId, c.ConnectorName, c.CatalogCompleteAtUtc })
            .ToListAsync(cancellationToken);
        var connectorIds = connectors.Select(c => c.ConnectorId).ToList();
        var scope = db.Repositories.AsNoTracking().Where(r => connectorIds.Contains(r.ConnectorId));
        var scopeCount = await scope.CountAsync(cancellationToken);

        var pattern = "%" + EscapeLike(query.ToLowerInvariant()) + "%";
        var matches = scope.Where(r => EF.Functions.Like(r.RepositoryName.ToLower(), pattern, "\\"));
        if (!string.IsNullOrEmpty(owner))
            matches = matches.Where(r => r.OrgName != null && r.OrgName.ToLower() == owner.ToLowerInvariant());
        var linked = db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).Select(l => l.RepositoryId);
        if (inWorkspace == true)
            matches = matches.Where(r => linked.Contains(r.RepositoryId));
        else if (inWorkspace == false)
            matches = matches.Where(r => !linked.Contains(r.RepositoryId));

        var matchCount = await matches.CountAsync(cancellationToken);
        // Bounded at the source: ranking needs only the names, and never more than a few hundred candidates.
        var candidates = await matches
            .Select(r => new { r.RepositoryId, r.RepositoryName, r.OrgName, r.ConnectorId, r.Archived, r.MissingFromProviderSinceUtc, InWorkspace = linked.Contains(r.RepositoryId) })
            .Take(500)
            .ToListAsync(cancellationToken);
        var ranked = candidates
            .OrderBy(r => Rank(r.RepositoryName, query))
            .ThenBy(r => r.RepositoryName.Length)
            .ThenBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(r => new
            {
                id = r.RepositoryId,
                name = r.RepositoryName,
                owner = r.OrgName,
                connector = connectors.First(c => c.ConnectorId == r.ConnectorId).ConnectorName,
                match = Rank(r.RepositoryName, query) switch { 0 => "exact", 1 => "prefix", _ => "substring" },
                inWorkspace = r.InWorkspace ? true : (bool?)null,
                archived = r.Archived ? true : (bool?)null,
                missingFromProvider = r.MissingFromProviderSinceUtc is null ? (bool?)null : true,
            })
            .ToList();

        var complete = connectors.Count > 0 && connectors.All(c => c.CatalogCompleteAtUtc is not null);
        var state = scopeCount == 0
            ? (complete ? McpQueryState.EmptyScope : McpQueryState.NotReady)
            : matchCount == 0 ? (complete ? McpQueryState.NoMatch : McpQueryState.Incomplete) : McpQueryState.Matches;
        return McpResult.Query(state, complete ? McpCoverage.Complete : McpCoverage.Partial, new
        {
            scopeCount,
            matchCount,
            repositories = ranked,
            catalog = connectors.Select(c => new { connector = c.ConnectorName, completeAt = c.CatalogCompleteAtUtc }),
            reason = complete ? null : connectors.Count == 0 ? "NoActiveConnector" : "CatalogNotRefreshedCompletely",
            nextAction = complete ? null : "ask_user_to_refresh_repositories",
        });
    }

    private static int Rank(string name, string query) =>
        string.Equals(name, query, StringComparison.OrdinalIgnoreCase) ? 0
        : name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1
        : 2;

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

/// <summary>
/// <c>gm_workspace_dependencies</c>: the dependency levels of a context, or the impact of one repository (what it depends
/// on directly, and every repository that depends on it, transitively). Package ids with several producers create no
/// edge in GrayMoon; they are listed so the graph is never read as complete when it is not.
/// </summary>
public sealed class WorkspaceDependenciesTool(
    McpWorkspaceAccess access,
    WorkspaceProjectRepository projects,
    IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    private const int MaxEdges = 200;

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_dependencies",
        "Workspace dependencies",
        "Repository dependency levels of a context; with repositoryId, what that repository depends on and everything that depends on it (transitively). includeEdges lists edges (capped at 200).",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Integer("repositoryId", "Repository to report the impact of."),
            McpProperty.Boolean("includeEdges", "Also list the dependency edges (dependent -> referenced).")),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var workspaceId = context!.Workspace.WorkspaceId;
        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        var graph = await projects.GetRepositoryDependencyGraphAsync(workspaceId, contextId, cancellationToken);
        var names = graph.Nodes.ToDictionary(n => n.RepositoryId, n => n.RepositoryName);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var levels = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == context.ContextId)
            .Select(s => new { s.WorkspaceRepository!.RepositoryId, s.DependencyLevel })
            .ToListAsync(cancellationToken);
        var ambiguous = await db.AmbiguousPackageReferences.AsNoTracking()
            .Where(a => a.DependentProject!.WorkspaceId == workspaceId && a.DependentProject.WorkspaceFeatureContextId == context.ContextId)
            .Select(a => a.PackageId)
            .Distinct()
            .OrderBy(p => p)
            .Take(20)
            .ToListAsync(cancellationToken);

        var levelGroups = levels
            .Where(l => names.ContainsKey(l.RepositoryId))
            .GroupBy(l => l.DependencyLevel)
            .OrderBy(g => g.Key ?? int.MaxValue)
            .Select(g => new { level = g.Key, repositoryIds = g.Select(x => x.RepositoryId).OrderBy(id => id).ToList() })
            .ToList();
        var edges = call.Arguments.BoolOrNull("includeEdges") == true
            ? graph.Edges.Take(MaxEdges).Select(e => new[] { e.DependentRepositoryId, e.ReferencedRepositoryId }).ToList()
            : null;

        object? impact = null;
        if (call.Arguments.IntOrNull("repositoryId") is int repositoryId)
        {
            if (!names.ContainsKey(repositoryId))
                return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments, $"Repository {repositoryId} is not in this context.");

            var dependsOn = graph.Edges.Where(e => e.DependentRepositoryId == repositoryId).Select(e => e.ReferencedRepositoryId).Distinct().OrderBy(id => id).ToList();
            var dependents = Downstream(graph.Edges, repositoryId);
            impact = new
            {
                repositoryId,
                name = names[repositoryId],
                dependsOn = dependsOn.Select(id => new { id, name = names.GetValueOrDefault(id) }),
                affected = dependents.Select(id => new { id, name = names.GetValueOrDefault(id) }),
                affectedCount = dependents.Count,
            };
        }

        return McpResult.Query(
            graph.Nodes.Count == 0 ? McpQueryState.EmptyScope : McpQueryState.Matches,
            ambiguous.Count == 0 ? McpCoverage.Complete : McpCoverage.Partial,
            new
            {
                contextId = context.ContextId,
                stateRevision = context.StateRevision,
                repositoryCount = graph.Nodes.Count,
                edgeCount = graph.Edges.Count,
                levels = levelGroups,
                impact,
                edges,
                edgesTruncated = edges is not null && graph.Edges.Count > MaxEdges ? true : (bool?)null,
                ambiguousPackages = ambiguous.Count == 0 ? null : ambiguous,
            });
    }

    /// <summary>Every repository that depends on <paramref name="repositoryId"/>, directly or through others, in breadth-first order.</summary>
    internal static IReadOnlyList<int> Downstream(IReadOnlyList<Models.RepositoryDependencyEdge> edges, int repositoryId)
    {
        var dependentsOf = edges.ToLookup(e => e.ReferencedRepositoryId, e => e.DependentRepositoryId);
        var seen = new HashSet<int> { repositoryId };
        var order = new List<int>();
        var queue = new Queue<int>([repositoryId]);
        while (queue.Count > 0)
        {
            foreach (var dependent in dependentsOf[queue.Dequeue()])
            {
                if (seen.Add(dependent))
                {
                    order.Add(dependent);
                    queue.Enqueue(dependent);
                }
            }
        }

        return order;
    }
}

/// <summary><c>gm_pull_request_list</c>: the pull request GrayMoon has stored for each repository of a context.</summary>
public sealed class PullRequestListTool(McpWorkspaceAccess access, McpContextReads reads) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_pull_request_list",
        "List pull requests",
        "The pull request GrayMoon has stored for each repository of a context (one per repository, for its current branch), as last checked.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Enum("state", "Only pull requests in this state (default any).", ["open", "merged", "closed", "any"])),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var wanted = call.Arguments.StringOrNull("state") ?? "any";
        var rows = await reads.LoadAsync(context!, null, cancellationToken);
        var withPr = rows.Where(r => r.PullRequest?.Number is not null).ToList();
        var selected = withPr
            .Where(r => wanted == "any" || string.Equals(r.PullRequest!.State, wanted, StringComparison.OrdinalIgnoreCase))
            .Select(r => new
            {
                repositoryId = r.RepositoryId,
                repository = r.Name,
                branch = r.State?.BranchName,
                number = r.PullRequest!.Number,
                state = r.PullRequest.State,
                mergeable = r.PullRequest.Mergeable,
                mergeableState = r.PullRequest.MergeableState,
                url = r.PullRequest.Url,
                checkedAt = r.PullRequest.LastCheckedAt,
            })
            .ToList();

        return McpResult.Query(
            rows.Count == 0 ? McpQueryState.EmptyScope : selected.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches,
            McpCoverage.Complete,
            new { contextId = context!.ContextId, scopeCount = rows.Count, withPullRequest = withPr.Count, pullRequests = selected });
    }
}
