using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Policy;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Search;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Queries;

/// <summary>
/// Link-list queries use a factory so each call owns a short-lived DbContext.
/// That avoids concurrent-use races when Blazor circuits share work across Job.Run, scroll, and tooltips.
/// </summary>
public sealed class WorkspaceRepositoryLinkListQueryService(IDbContextFactory<AppDbContext> dbContextFactory)
    : IWorkspaceRepositoryLinkListQueryService
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory =
        dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));

    public async Task<int> CountAsync(
        WorkspaceRepositoryLinkListFilter filter,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await ApplyFilters(Links(db, contextId, isSpecialWorkspace), filter).CountAsync(cancellationToken);
    }

    public async Task<WorkspaceRepositoryLinkListPageResult> GetPageAsync(
        WorkspaceRepositoryLinkListRequest request,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var filter = new WorkspaceRepositoryLinkListFilter(request.WorkspaceId, request.Search);
        var query = ApplyFilters(Links(db, contextId, isSpecialWorkspace), filter);
        query = ApplySort(query, db, contextId, isSpecialWorkspace);
        query = ApplyKeyset(query, request.Cursor, db, contextId, isSpecialWorkspace);

        var take = Math.Max(1, request.PageSize) + 1;
        var rows = await Project(query, db, contextId, isSpecialWorkspace).Take(take).ToListAsync(cancellationToken);

        var hasMore = rows.Count > request.PageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        WorkspaceRepositoryLinkListCursor? nextCursor = null;
        if (hasMore && rows.Count > 0)
        {
            var last = rows[^1];
            nextCursor = ToCursor(last);
        }

        return new WorkspaceRepositoryLinkListPageResult(rows, nextCursor, hasMore);
    }

    public async Task<WorkspaceRepositoryHeaderStateDto> GetHeaderStateAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        WorkspaceCapabilities? capabilities = null,
        CancellationToken cancellationToken = default)
    {
        // Without the dependency graph there are no levels or unmatched counts to aggregate (and any left
        // over from an earlier profile must not drive the header), so those queries are not run at all.
        var usesDependencyGraph = (capabilities ?? WorkspaceCapabilities.Legacy).UsesDependencyGraph;

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var linkQuery = Links(db, contextId, isSpecialWorkspace)
            .Where(wr => wr.WorkspaceId == workspaceId);

        if (isSpecialWorkspace || contextId is null)
        {
            if (!usesDependencyGraph)
            {
                var basic = await linkQuery
                    .GroupBy(_ => 1)
                    .Select(g => new
                    {
                        Total = g.Count(),
                        OutOfDateFiles = g.Count(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.UpdateVersionFiles, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                            && (wr.OutOfDateFileRepos ?? 0) > 0),
                        Push = g.Count(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.Push, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                            && RepositoryOperationPolicyExpressions.HasCommitsToPush(wr.OutgoingCommits)),
                        Incoming = g.Count(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.Pull, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                            && (wr.IncomingCommits ?? 0) > 0),
                        Tagged = g.Count(wr => RepositoryOperationPolicyExpressions.IsOnTag(wr.CheckedOutTag)),
                        OutOfSync = g.Count(wr => wr.SyncStatus != RepoSyncStatus.InSync),
                        CreatablePr = g.Count(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.CreatePullRequest, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                            && (wr.DefaultBranchAheadCommits ?? 0) > 0
                            && (wr.PullRequest == null
                                || (wr.PullRequest.MergedAt == null
                                    && wr.PullRequest.State != "open"
                                    && wr.PullRequest.State != "closed"
                                && wr.PullRequest.ParentPullRequestNumber == null))),
                        OpenPr = g.Count(wr => wr.PullRequest != null
                            && wr.PullRequest.PullRequestNumber != null
                            && wr.PullRequest.State == "open"),
                    })
                    .ExpandRepositoryPolicy()
                    .SingleOrDefaultAsync(cancellationToken);

                return new WorkspaceRepositoryHeaderStateDto(
                    basic?.Total ?? 0,
                    false,
                    (basic?.Push ?? 0) > 0,
                    (basic?.Incoming ?? 0) > 0,
                    (basic?.Tagged ?? 0) > 0,
                    (basic?.OutOfSync ?? 0) > 0,
                    null,
                    (basic?.CreatablePr ?? 0) > 0,
                    (basic?.OpenPr ?? 0) > 0,
                    HasOutOfDateFiles: (basic?.OutOfDateFiles ?? 0) > 0);
            }

            var legacy = await linkQuery
                .GroupBy(_ => 1)
                .Select(g => new
                {
                    Total = g.Count(),
                    Unmatched = g.Count(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.UpdateDependencies, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                        && ((wr.UnmatchedDeps ?? 0) > 0 || (wr.OutOfDateFileRepos ?? 0) > 0)),
                    Push = g.Count(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.Push, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                        && RepositoryOperationPolicyExpressions.HasCommitsToPush(wr.OutgoingCommits)),
                    Incoming = g.Count(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.Pull, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                        && (wr.IncomingCommits ?? 0) > 0),
                    Tagged = g.Count(wr => RepositoryOperationPolicyExpressions.IsOnTag(wr.CheckedOutTag)),
                    OutOfSync = g.Count(wr => wr.SyncStatus != RepoSyncStatus.InSync),
                    Lowest = g.Min(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.UpdateDependencies, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                        && ((wr.UnmatchedDeps ?? 0) > 0 || (wr.OutOfDateFileRepos ?? 0) > 0)
                        ? wr.DependencyLevel
                        : null),
                    CreatablePr = g.Count(wr => RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.CreatePullRequest, wr.CheckedOutTag, wr.Role, wr.IsReference, false, wr.Repository!.Archived)
                        && (wr.DefaultBranchAheadCommits ?? 0) > 0
                        && (wr.PullRequest == null
                            || (wr.PullRequest.MergedAt == null
                                && wr.PullRequest.State != "open"
                                && wr.PullRequest.State != "closed"
                                && wr.PullRequest.ParentPullRequestNumber == null))),
                    OpenPr = g.Count(wr => wr.PullRequest != null
                        && wr.PullRequest.PullRequestNumber != null
                        && wr.PullRequest.State == "open"),
                    LowestOpenPr = g.Min(wr => wr.Role == WorkspaceRepositoryRole.Source
                        && wr.PullRequest != null
                        && wr.PullRequest.PullRequestNumber != null
                        && wr.PullRequest.State == "open"
                        ? wr.DependencyLevel
                        : null),
                })
                .ExpandRepositoryPolicy()
                .SingleOrDefaultAsync(cancellationToken);

            return new WorkspaceRepositoryHeaderStateDto(
                legacy?.Total ?? 0,
                (legacy?.Unmatched ?? 0) > 0,
                (legacy?.Push ?? 0) > 0,
                (legacy?.Incoming ?? 0) > 0,
                (legacy?.Tagged ?? 0) > 0,
                (legacy?.OutOfSync ?? 0) > 0,
                legacy?.Lowest,
                (legacy?.CreatablePr ?? 0) > 0,
                (legacy?.OpenPr ?? 0) > 0,
                LowestLevelWithOpenPr: legacy?.LowestOpenPr);
        }

        var cid = contextId.Value.Value;
        var joined =
            from wr in linkQuery
            join s in db.WorkspaceRepositoryContextStates.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == cid)
                on wr.WorkspaceRepositoryId equals s.WorkspaceRepositoryId into states
            from state in states.DefaultIfEmpty()
            join pr in db.WorkspaceRepositoryContextPullRequests.AsNoTracking().Where(p => p.WorkspaceFeatureContextId == cid)
                on wr.WorkspaceRepositoryId equals pr.WorkspaceRepositoryId into prs
            from pr in prs.DefaultIfEmpty()
            join fr in db.WorkspaceFeatureRepositories.AsNoTracking().Where(fr => fr.WorkspaceFeatureContextId == cid)
                on wr.WorkspaceRepositoryId equals fr.WorkspaceRepositoryId into featureRepos
            from featureRepo in featureRepos.DefaultIfEmpty()
            select new { wr, state, pr, isReferenceSnapshot = featureRepo != null && featureRepo.IsReferenceSnapshot, archived = wr.Repository!.Archived };

        if (!usesDependencyGraph)
        {
            var basicFeature = await joined
                .GroupBy(_ => 1)
                .Select(g => new
                {
                    Total = g.Count(),
                    OutOfDateFiles = g.Count(x => x.state != null
                        && RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.UpdateVersionFiles, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived)
                        && (x.state.OutOfDateFileRepos ?? 0) > 0),
                    Push = g.Count(x => x.state != null
                        && RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.Push, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived)
                        && RepositoryOperationPolicyExpressions.HasCommitsToPush(x.state.OutgoingCommits)),
                    Incoming = g.Count(x => x.state != null
                        && RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.Pull, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived)
                        && (x.state.IncomingCommits ?? 0) > 0),
                    Tagged = g.Count(x => x.state != null && RepositoryOperationPolicyExpressions.IsOnTag(x.state.CheckedOutTag)),
                    OutOfSync = g.Count(x => x.state == null || x.state.SyncStatus != RepoSyncStatus.InSync),
                    CreatablePr = g.Count(x => x.state != null
                        && RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.CreatePullRequest, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived)
                        && (x.pr == null || (x.pr.MergedAt == null && x.pr.State != "open" && x.pr.State != "closed" && x.pr.ParentPullRequestNumber == null))
                        && (
                            (x.state.DefaultBranchAheadCommits ?? 0) > 0
                            || db.WorkspaceFeatureRepositories.Any(fr =>
                                fr.WorkspaceFeatureContextId == cid
                                && fr.WorkspaceRepositoryId == x.wr.WorkspaceRepositoryId
                                && fr.BaseCommitSha != null
                                && x.state.HeadCommit != null
                                && fr.BaseCommitSha != x.state.HeadCommit))),
                    OpenPr = g.Count(x => x.pr != null && x.pr.PullRequestNumber != null && x.pr.State == "open"),
                    AnyPr = g.Count(x => x.pr != null && (x.pr.PullRequestNumber != null || x.pr.ParentPullRequestNumber != null)),
                    ParentOpenPr = g.Count(x => x.pr != null && x.pr.ParentPullRequestNumber != null && x.pr.ParentState == "open"),
                })
                .ExpandRepositoryPolicy()
                .SingleOrDefaultAsync(cancellationToken);

            var basicOpen = (basicFeature?.OpenPr ?? 0) > 0;
            var basicCreatable = (basicFeature?.CreatablePr ?? 0) > 0;
            return new WorkspaceRepositoryHeaderStateDto(
                basicFeature?.Total ?? 0,
                false,
                (basicFeature?.Push ?? 0) > 0,
                (basicFeature?.Incoming ?? 0) > 0,
                (basicFeature?.Tagged ?? 0) > 0,
                (basicFeature?.OutOfSync ?? 0) > 0,
                null,
                basicCreatable,
                basicOpen,
                (basicFeature?.AnyPr ?? 0) > 0 && !basicOpen && !basicCreatable && (basicFeature?.ParentOpenPr ?? 0) == 0,
                (basicFeature?.OutOfDateFiles ?? 0) > 0);
        }

        var feature = await joined
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Unmatched = g.Count(x => (x.state == null || RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.UpdateDependencies, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived))
                    && x.state != null
                    && ((x.state.UnmatchedDeps ?? 0) > 0 || (x.state.OutOfDateFileRepos ?? 0) > 0)),
                Push = g.Count(x => x.state != null
                    && RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.Push, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived)
                    && RepositoryOperationPolicyExpressions.HasCommitsToPush(x.state.OutgoingCommits)),
                Incoming = g.Count(x => x.state != null
                    && RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.Pull, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived)
                    && (x.state.IncomingCommits ?? 0) > 0),
                Tagged = g.Count(x => x.state != null && RepositoryOperationPolicyExpressions.IsOnTag(x.state.CheckedOutTag)),
                OutOfSync = g.Count(x => x.state == null || x.state.SyncStatus != RepoSyncStatus.InSync),
                Lowest = g.Min(x => x.state != null
                    && RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.UpdateDependencies, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived)
                    && ((x.state.UnmatchedDeps ?? 0) > 0 || (x.state.OutOfDateFileRepos ?? 0) > 0)
                    ? x.state.DependencyLevel
                    : null),
                CreatablePr = g.Count(x => x.state != null
                    && RepositoryOperationPolicyExpressions.Allows(RepositoryOperation.CreatePullRequest, x.state.CheckedOutTag, x.wr.Role, x.wr.IsReference, x.isReferenceSnapshot, x.archived)
                    && (x.pr == null || (x.pr.MergedAt == null && x.pr.State != "open" && x.pr.State != "closed" && x.pr.ParentPullRequestNumber == null))
                    && (
                        (x.state.DefaultBranchAheadCommits ?? 0) > 0
                        || db.WorkspaceFeatureRepositories.Any(fr =>
                            fr.WorkspaceFeatureContextId == cid
                            && fr.WorkspaceRepositoryId == x.wr.WorkspaceRepositoryId
                            && fr.BaseCommitSha != null
                            && x.state.HeadCommit != null
                            && fr.BaseCommitSha != x.state.HeadCommit))),
                OpenPr = g.Count(x => x.pr != null && x.pr.PullRequestNumber != null && x.pr.State == "open"),
                AnyPr = g.Count(x => x.pr != null && (x.pr.PullRequestNumber != null || x.pr.ParentPullRequestNumber != null)),
                    ParentOpenPr = g.Count(x => x.pr != null && x.pr.ParentPullRequestNumber != null && x.pr.ParentState == "open"),
            })
            .ExpandRepositoryPolicy()
            .SingleOrDefaultAsync(cancellationToken);

        var hasOpenPr = (feature?.OpenPr ?? 0) > 0;
        var hasCreatablePr = (feature?.CreatablePr ?? 0) > 0;
        // An upstream pull request that is still open keeps the Feature unfinished, but it is not a pull request GrayMoon can merge,
        // so it must not turn on HasOpenPr (the merge actions).
        var allFeaturePrsCompleted = (feature?.AnyPr ?? 0) > 0 && !hasOpenPr && !hasCreatablePr && (feature?.ParentOpenPr ?? 0) == 0;

        return new WorkspaceRepositoryHeaderStateDto(
            feature?.Total ?? 0,
            (feature?.Unmatched ?? 0) > 0,
            (feature?.Push ?? 0) > 0,
            (feature?.Incoming ?? 0) > 0,
            (feature?.Tagged ?? 0) > 0,
            (feature?.OutOfSync ?? 0) > 0,
            feature?.Lowest,
            hasCreatablePr,
            hasOpenPr,
            allFeaturePrsCompleted);
    }

    public async Task<IReadOnlyList<WorkspaceRepositoryLinkIndexEntry>> GetIndexAsync(
        WorkspaceRepositoryLinkListFilter filter,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = ApplyFilters(Links(db, contextId, isSpecialWorkspace), filter);
        query = ApplySort(query, db, contextId, isSpecialWorkspace);

        if (isSpecialWorkspace || contextId is null)
        {
            return await query
                .Select(wr => new WorkspaceRepositoryLinkIndexEntry(
                    wr.WorkspaceRepositoryId,
                    wr.RepositoryId,
                    wr.DependencyLevel,
                    wr.Role))
                .ToListAsync(cancellationToken);
        }

        var cid = contextId.Value.Value;
        return await query
            .Select(wr => new WorkspaceRepositoryLinkIndexEntry(
                wr.WorkspaceRepositoryId,
                wr.RepositoryId,
                db.WorkspaceRepositoryContextStates
                    .Where(s => s.WorkspaceFeatureContextId == cid && s.WorkspaceRepositoryId == wr.WorkspaceRepositoryId)
                    .Select(s => s.DependencyLevel)
                    .FirstOrDefault(),
                wr.Role))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkspaceRepositoryLinkListItemDto>> GetByIdsAsync(
        int workspaceId,
        IReadOnlyList<int> workspaceRepositoryIds,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        if (workspaceRepositoryIds.Count == 0)
        {
            return Array.Empty<WorkspaceRepositoryLinkListItemDto>();
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var idSet = workspaceRepositoryIds.ToHashSet();
        var rows = await Project(
                Links(db, contextId, isSpecialWorkspace)
                    .Where(wr => wr.WorkspaceId == workspaceId && idSet.Contains(wr.WorkspaceRepositoryId)),
                db,
                contextId,
                isSpecialWorkspace)
            .ToListAsync(cancellationToken);

        var order = workspaceRepositoryIds
            .Select((id, index) => (id, index))
            .ToDictionary(x => x.id, x => x.index);
        return rows
            .OrderBy(r => order.GetValueOrDefault(r.WorkspaceRepositoryId, int.MaxValue))
            .ToList();
    }

    public async Task<IReadOnlyList<int>> GetRepositoryIdsAtLevelAsync(
        int workspaceId,
        int? levelKey,
        string? search,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var filter = new WorkspaceRepositoryLinkListFilter(workspaceId, search);
        var query = ApplyFilters(Links(db, contextId, isSpecialWorkspace), filter);

        if (isSpecialWorkspace || contextId is null)
        {
            return await query
                .Where(wr => wr.Role != WorkspaceRepositoryRole.Workspace && wr.DependencyLevel == levelKey)
                .OrderBy(wr => wr.WorkspaceRepositoryId)
                .Select(wr => wr.RepositoryId)
                .ToListAsync(cancellationToken);
        }

        var cid = contextId.Value.Value;
        return await query
            .Where(wr => wr.Role != WorkspaceRepositoryRole.Workspace)
            .Where(wr => db.WorkspaceRepositoryContextStates
                .Where(s => s.WorkspaceFeatureContextId == cid && s.WorkspaceRepositoryId == wr.WorkspaceRepositoryId)
                .Select(s => s.DependencyLevel)
                .FirstOrDefault() == levelKey)
            .OrderBy(wr => wr.WorkspaceRepositoryId)
            .Select(wr => wr.RepositoryId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkspaceRepositoryLinkListItemDto>> GetAllSnapshotsAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = Links(db, contextId, isSpecialWorkspace)
            .Where(wr => wr.WorkspaceId == workspaceId);
        query = ApplySort(query, db, contextId, isSpecialWorkspace);
        return await Project(query, db, contextId, isSpecialWorkspace).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetGitVersionNameMapAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        if (isSpecialWorkspace || contextId is null)
        {
            var rows = await db.WorkspaceRepositories.AsNoTracking()
                .Where(wr => wr.WorkspaceId == workspaceId
                    && wr.Repository != null
                    && wr.GitVersion != null
                    && wr.GitVersion != string.Empty)
                .Select(wr => new { wr.Repository!.RepositoryName, wr.GitVersion })
                .ToListAsync(cancellationToken);

            return ToNameVersionMap(rows.Select(r => (r.RepositoryName, r.GitVersion)));
        }

        var cid = contextId.Value.Value;
        var contextRows = await Links(db, contextId, isSpecialWorkspace)
            .Where(wr => wr.WorkspaceId == workspaceId && wr.Repository != null)
            .Select(wr => new
            {
                wr.Repository!.RepositoryName,
                GitVersion = db.WorkspaceRepositoryContextStates
                    .Where(s => s.WorkspaceFeatureContextId == cid && s.WorkspaceRepositoryId == wr.WorkspaceRepositoryId)
                    .Select(s => s.GitVersion)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        return ToNameVersionMap(contextRows.Select(r => (r.RepositoryName, r.GitVersion)));
    }

    /// <summary>
    /// Builds the name-to-version lookup used for version-token tooltips. Repository names are not unique in
    /// this workspace's data (two different repos can share a display name), so a plain
    /// <c>ToDictionary</c> would throw on a duplicate key - keep the first match instead, same as before this
    /// was factored out.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ToNameVersionMap(IEnumerable<(string RepositoryName, string? GitVersion)> rows) =>
        rows
            .Where(r => !string.IsNullOrWhiteSpace(r.RepositoryName) && !string.IsNullOrEmpty(r.GitVersion))
            .GroupBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().GitVersion!, StringComparer.OrdinalIgnoreCase);

    public async Task<WorkspaceRepositoryLinkListItemDto?> GetSnapshotAsync(
        int workspaceId,
        int repositoryId,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await Project(
                Links(db, contextId, isSpecialWorkspace)
                    .Where(wr => wr.WorkspaceId == workspaceId && wr.RepositoryId == repositoryId),
                db,
                contextId,
                isSpecialWorkspace)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<int, WorkspaceRepositoryLinkListItemDto>> GetSnapshotsAsync(
        int workspaceId,
        IReadOnlyCollection<int> repositoryIds,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repositoryIds);
        var result = new Dictionary<int, WorkspaceRepositoryLinkListItemDto>();
        if (repositoryIds.Count == 0)
            return result;

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var idList = repositoryIds.Distinct().ToList();
        var rows = await Project(
                Links(db, contextId, isSpecialWorkspace)
                    .Where(wr => wr.WorkspaceId == workspaceId && idList.Contains(wr.RepositoryId)),
                db,
                contextId,
                isSpecialWorkspace)
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
            result.TryAdd(row.RepositoryId, row);
        return result;
    }

    /// <summary>The repositories a list is about: every repository of the Workspace, or the members of a Feature.</summary>
    private static IQueryable<WorkspaceRepositoryLink> Links(AppDbContext db, WorkspaceFeatureContextId? contextId, bool isSpecialWorkspace) =>
        isSpecialWorkspace || contextId is not { } id ? db.WorkspaceRepositories.AsNoTracking() : FeatureMembership.Members(db, id);

    private static IQueryable<WorkspaceRepositoryLink> ApplyFilters(
        IQueryable<WorkspaceRepositoryLink> query,
        WorkspaceRepositoryLinkListFilter filter)
    {
        query = query.Where(wr => wr.WorkspaceId == filter.WorkspaceId);
        return query.ApplySearch(filter.Search, WorkspaceRepositoryLinkSearchExpressions.BuildTermPredicate);
    }

    /// <summary>
    /// Sort/keyset/level-grouping must read the same source as <see cref="Project"/>: the shared link's
    /// <c>DependencyLevel</c>/<c>RepositoryType</c>/<c>Dependencies</c> for the special Workspace, or a
    /// correlated lookup into that context's <see cref="WorkspaceRepositoryContextState"/> row for a Feature
    /// (null when that context has no state row yet - never the Workspace's own value). See design doc §6.4.
    /// </summary>
    private static IQueryable<WorkspaceRepositoryLink> ApplySort(
        IQueryable<WorkspaceRepositoryLink> query,
        AppDbContext db,
        WorkspaceFeatureContextId? contextId,
        bool isSpecialWorkspace)
    {
        if (isSpecialWorkspace || contextId is null)
        {
            return query
                .OrderBy(wr => wr.Role == WorkspaceRepositoryRole.Workspace ? 0 : 1)
                .ThenByDescending(wr => wr.DependencyLevel ?? int.MinValue)
                .ThenBy(wr => wr.RepositoryType == ProjectType.Service ? 0
                    : wr.RepositoryType == ProjectType.Package ? 1
                    : wr.RepositoryType == ProjectType.Executable ? 2
                    : wr.RepositoryType == ProjectType.Library ? 3
                    : wr.RepositoryType == ProjectType.Test ? 4
                    : 5)
                .ThenByDescending(wr => wr.Dependencies ?? int.MinValue)
                .ThenBy(wr => wr.WorkspaceRepositoryId);
        }

        var cid = contextId.Value.Value;
        var joined =
            from wr in query
            join s in db.WorkspaceRepositoryContextStates.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == cid)
                on wr.WorkspaceRepositoryId equals s.WorkspaceRepositoryId into states
            from state in states.DefaultIfEmpty()
            select new { wr, state };

        return joined
            .OrderBy(x => x.wr.Role == WorkspaceRepositoryRole.Workspace ? 0 : 1)
            .ThenByDescending(x => (x.state != null ? x.state.DependencyLevel : null) ?? int.MinValue)
            .ThenBy(x => x.state == null || x.state.RepositoryType == null ? 5
                : x.state.RepositoryType == ProjectType.Service ? 0
                : x.state.RepositoryType == ProjectType.Package ? 1
                : x.state.RepositoryType == ProjectType.Executable ? 2
                : x.state.RepositoryType == ProjectType.Library ? 3
                : x.state.RepositoryType == ProjectType.Test ? 4
                : 5)
            .ThenByDescending(x => (x.state != null ? x.state.Dependencies : null) ?? int.MinValue)
            .ThenBy(x => x.wr.WorkspaceRepositoryId)
            .Select(x => x.wr);
    }

    private static IQueryable<WorkspaceRepositoryLink> ApplyKeyset(
        IQueryable<WorkspaceRepositoryLink> query,
        WorkspaceRepositoryLinkListCursor? cursor,
        AppDbContext db,
        WorkspaceFeatureContextId? contextId,
        bool isSpecialWorkspace)
    {
        if (cursor is null)
        {
            return query;
        }

        // The Workspace-role row sorts before everything (ApplySort), and a Workspace has at most one.
        // A cursor on it resumes at the first Source row; a cursor on a Source row never returns it again.
        if (cursor.RoleSortKey == 0)
        {
            return query.Where(wr => wr.Role != WorkspaceRepositoryRole.Workspace
                || wr.WorkspaceRepositoryId > cursor.WorkspaceRepositoryId);
        }

        query = query.Where(wr => wr.Role != WorkspaceRepositoryRole.Workspace);

        if (isSpecialWorkspace || contextId is null)
        {
            return query.Where(wr =>
                (wr.DependencyLevel ?? int.MinValue) < cursor.DependencyLevelSortKey
                || ((wr.DependencyLevel ?? int.MinValue) == cursor.DependencyLevelSortKey
                    && (wr.RepositoryType == ProjectType.Service ? 0
                        : wr.RepositoryType == ProjectType.Package ? 1
                        : wr.RepositoryType == ProjectType.Executable ? 2
                        : wr.RepositoryType == ProjectType.Library ? 3
                        : wr.RepositoryType == ProjectType.Test ? 4
                        : 5) > cursor.RepositoryTypeSortKey)
                || ((wr.DependencyLevel ?? int.MinValue) == cursor.DependencyLevelSortKey
                    && (wr.RepositoryType == ProjectType.Service ? 0
                        : wr.RepositoryType == ProjectType.Package ? 1
                        : wr.RepositoryType == ProjectType.Executable ? 2
                        : wr.RepositoryType == ProjectType.Library ? 3
                        : wr.RepositoryType == ProjectType.Test ? 4
                        : 5) == cursor.RepositoryTypeSortKey
                    && (wr.Dependencies ?? int.MinValue) < cursor.DependenciesSortKey)
                || ((wr.DependencyLevel ?? int.MinValue) == cursor.DependencyLevelSortKey
                    && (wr.RepositoryType == ProjectType.Service ? 0
                        : wr.RepositoryType == ProjectType.Package ? 1
                        : wr.RepositoryType == ProjectType.Executable ? 2
                        : wr.RepositoryType == ProjectType.Library ? 3
                        : wr.RepositoryType == ProjectType.Test ? 4
                        : 5) == cursor.RepositoryTypeSortKey
                    && (wr.Dependencies ?? int.MinValue) == cursor.DependenciesSortKey
                    && wr.WorkspaceRepositoryId > cursor.WorkspaceRepositoryId));
        }

        var cid = contextId.Value.Value;
        var joined =
            from wr in query
            join s in db.WorkspaceRepositoryContextStates.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == cid)
                on wr.WorkspaceRepositoryId equals s.WorkspaceRepositoryId into states
            from state in states.DefaultIfEmpty()
            select new { wr, state };

        return joined.Where(x =>
            ((x.state != null ? x.state.DependencyLevel : null) ?? int.MinValue) < cursor.DependencyLevelSortKey
            || (((x.state != null ? x.state.DependencyLevel : null) ?? int.MinValue) == cursor.DependencyLevelSortKey
                && (x.state == null || x.state.RepositoryType == null ? 5
                    : x.state.RepositoryType == ProjectType.Service ? 0
                    : x.state.RepositoryType == ProjectType.Package ? 1
                    : x.state.RepositoryType == ProjectType.Executable ? 2
                    : x.state.RepositoryType == ProjectType.Library ? 3
                    : x.state.RepositoryType == ProjectType.Test ? 4
                    : 5) > cursor.RepositoryTypeSortKey)
            || (((x.state != null ? x.state.DependencyLevel : null) ?? int.MinValue) == cursor.DependencyLevelSortKey
                && (x.state == null || x.state.RepositoryType == null ? 5
                    : x.state.RepositoryType == ProjectType.Service ? 0
                    : x.state.RepositoryType == ProjectType.Package ? 1
                    : x.state.RepositoryType == ProjectType.Executable ? 2
                    : x.state.RepositoryType == ProjectType.Library ? 3
                    : x.state.RepositoryType == ProjectType.Test ? 4
                    : 5) == cursor.RepositoryTypeSortKey
                && ((x.state != null ? x.state.Dependencies : null) ?? int.MinValue) < cursor.DependenciesSortKey)
            || (((x.state != null ? x.state.DependencyLevel : null) ?? int.MinValue) == cursor.DependencyLevelSortKey
                && (x.state == null || x.state.RepositoryType == null ? 5
                    : x.state.RepositoryType == ProjectType.Service ? 0
                    : x.state.RepositoryType == ProjectType.Package ? 1
                    : x.state.RepositoryType == ProjectType.Executable ? 2
                    : x.state.RepositoryType == ProjectType.Library ? 3
                    : x.state.RepositoryType == ProjectType.Test ? 4
                    : 5) == cursor.RepositoryTypeSortKey
                && ((x.state != null ? x.state.Dependencies : null) ?? int.MinValue) == cursor.DependenciesSortKey
                && x.wr.WorkspaceRepositoryId > cursor.WorkspaceRepositoryId))
            .Select(x => x.wr);
    }

    /// <summary>
    /// Projects link rows to grid DTOs. For the special Workspace context (or when no context is supplied,
    /// preserving legacy callers), fields are read straight off <see cref="WorkspaceRepositoryLink"/> as before.
    /// For a Feature context, the checkout/PR/dependency fields are overlaid from
    /// <see cref="WorkspaceRepositoryContextState"/> / <see cref="WorkspaceRepositoryContextPullRequest"/> /
    /// <see cref="WorkspaceGitContextChangeEntry"/> for that context - see design doc §6.4/§6.5/§23.
    /// Repository-identity fields (name, clone URL, archived, default branch name) are shared across
    /// contexts and always come from the link/Repository.
    /// </summary>
    private static IQueryable<WorkspaceRepositoryLinkListItemDto> Project(
        IQueryable<WorkspaceRepositoryLink> query,
        AppDbContext db,
        WorkspaceFeatureContextId? contextId,
        bool isSpecialWorkspace)
    {
        if (isSpecialWorkspace || contextId is null)
        {
            // The effective version is per context: the special Workspace reads its own state row and branch baseline
            // (none for legacy callers without a context).
            var specialCid = contextId?.Value ?? -1;
            var special =
                from wr in query
                join s in db.WorkspaceRepositoryContextStates.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == specialCid)
                    on wr.WorkspaceRepositoryId equals s.WorkspaceRepositoryId into states
                from state in states.DefaultIfEmpty()
                join b in db.WorkspaceRepositoryBranchBaselines.AsNoTracking().Where(b => b.WorkspaceFeatureContextId == specialCid)
                    on new { Id = wr.WorkspaceRepositoryId, Branch = wr.BranchName } equals new { Id = b.WorkspaceRepositoryId, Branch = (string?)b.BranchName } into baselines
                from baseline in baselines.DefaultIfEmpty()
                select new { wr, state, baseline };

            return special.Select(x => new WorkspaceRepositoryLinkListItemDto(
                x.wr.WorkspaceRepositoryId,
                x.wr.WorkspaceId,
                x.wr.RepositoryId,
                x.wr.Repository != null ? x.wr.Repository.RepositoryName : string.Empty,
                x.wr.Repository != null ? x.wr.Repository.CloneUrl : string.Empty,
                x.wr.GitVersion,
                x.wr.BranchName,
                x.wr.CheckedOutTag,
                x.wr.DefaultBranchName,
                x.wr.OutgoingCommits,
                x.wr.IncomingCommits,
                x.wr.DefaultBranchBehindCommits,
                x.wr.DefaultBranchAheadCommits,
                x.wr.BranchHasUpstream,
                x.wr.SyncStatus,
                x.wr.DependencyLevel,
                x.wr.Dependencies,
                x.wr.UnmatchedDeps,
                x.wr.OutOfDateFileRepos,
                x.wr.RepositoryType,
                x.wr.HasNewerTag,
                x.wr.HasSelfFileVersionToken,
                x.wr.PullRequest != null ? x.wr.PullRequest.State : null,
                x.wr.PullRequest != null ? x.wr.PullRequest.PullRequestNumber : null,
                x.wr.PullRequest != null ? x.wr.PullRequest.HtmlUrl : null,
                x.wr.PullRequest != null ? x.wr.PullRequest.MergedAt : null,
                x.wr.PullRequest != null ? x.wr.PullRequest.Mergeable : null,
                x.wr.PullRequest != null ? x.wr.PullRequest.MergeableState : null,
                x.wr.PullRequest != null ? x.wr.PullRequest.ChangedFiles : null,
                x.wr.Repository != null && x.wr.Repository.Archived,
                db.WorkspaceGitContextChangeEntries.Count(e =>
                    e.WorkspaceRepositoryId == x.wr.WorkspaceRepositoryId
                    && (contextId != null
                        ? e.WorkspaceFeatureContextId == contextId.Value.Value
                        : db.WorkspaceFeatureContexts.Any(c =>
                            c.WorkspaceFeatureContextId == e.WorkspaceFeatureContextId
                            && c.WorkspaceId == x.wr.WorkspaceId
                            && c.Kind == WorkspaceFeatureContextKind.Workspace))),
                HeadCommit: null,
                FeatureBaseCommitSha: null,
                ParentBranchName: null,
                FeaturePinnedTag: null,
                IsReference: x.wr.IsReference,
                IsReferenceSnapshot: false,
                FeatureSourceBranchName: null,
                Role: x.wr.Role,
                GitVersionPending: null,
                IsFork: x.wr.Repository != null && x.wr.Repository.IsFork,
                ParentCloneUrl: x.wr.Repository != null ? x.wr.Repository.ParentCloneUrl : null,
                ParentPullRequestNumber: x.wr.PullRequest != null ? x.wr.PullRequest.ParentPullRequestNumber : null,
                ParentPullRequestState: x.wr.PullRequest != null ? x.wr.PullRequest.ParentState : null,
                ParentPullRequestHtmlUrl: x.wr.PullRequest != null ? x.wr.PullRequest.ParentHtmlUrl : null,
                ParentPullRequestMergedAt: x.wr.PullRequest != null ? x.wr.PullRequest.ParentMergedAt : null,
                ParentPullRequestMergeable: x.wr.PullRequest != null ? x.wr.PullRequest.ParentMergeable : null,
                ParentPullRequestMergeableState: x.wr.PullRequest != null ? x.wr.PullRequest.ParentMergeableState : null,
                ParentPullRequestChangedFiles: x.wr.PullRequest != null ? x.wr.PullRequest.ParentChangedFiles : null,
                EffectiveVersion: x.state != null ? x.state.EffectiveVersion : null,
                EffectiveVersionKind: x.state != null ? x.state.EffectiveVersionKind : null,
                EffectiveVersionCommitSha: x.state != null ? x.state.EffectiveVersionCommitSha : null,
                EffectiveVersionReasonCode: x.state != null ? x.state.EffectiveVersionReasonCode : null,
                VersionHeadCommit: x.state != null ? x.state.HeadCommit : null,
                BaselineParentBranchName: x.baseline != null ? x.baseline.ParentBranchName : null,
                BaselineCommitSha: x.baseline != null ? x.baseline.BaseCommitSha : null,
                AgentHeadCommit: x.state != null ? x.state.AgentHeadCommit : null,
                AgentOutgoingCommits: x.state != null ? x.state.AgentOutgoingCommits : null));
        }

        var cid = contextId.Value.Value;
        var joined =
            from wr in query
            join s in db.WorkspaceRepositoryContextStates.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == cid)
                on wr.WorkspaceRepositoryId equals s.WorkspaceRepositoryId into states
            from state in states.DefaultIfEmpty()
            join pr in db.WorkspaceRepositoryContextPullRequests.AsNoTracking().Where(p => p.WorkspaceFeatureContextId == cid)
                on wr.WorkspaceRepositoryId equals pr.WorkspaceRepositoryId into prs
            from pr in prs.DefaultIfEmpty()
            join fr in db.WorkspaceFeatureRepositories.AsNoTracking().Where(f => f.WorkspaceFeatureContextId == cid)
                on wr.WorkspaceRepositoryId equals fr.WorkspaceRepositoryId into frs
            from featureRepo in frs.DefaultIfEmpty()
            select new { wr, state, pr, featureRepo };

        return joined.Select(x => new WorkspaceRepositoryLinkListItemDto(
            x.wr.WorkspaceRepositoryId,
            x.wr.WorkspaceId,
            x.wr.RepositoryId,
            x.wr.Repository != null ? x.wr.Repository.RepositoryName : string.Empty,
            x.wr.Repository != null ? x.wr.Repository.CloneUrl : string.Empty,
            x.state != null ? x.state.GitVersion : null,
            x.state != null ? x.state.BranchName : null,
            x.state != null ? x.state.CheckedOutTag : null,
            x.wr.DefaultBranchName,
            x.state != null ? x.state.OutgoingCommits : null,
            x.state != null ? x.state.IncomingCommits : null,
            x.state != null ? x.state.DefaultBranchBehindCommits : null,
            x.state != null ? x.state.DefaultBranchAheadCommits : null,
            x.state != null ? x.state.BranchHasUpstream : null,
            x.state != null ? x.state.SyncStatus : RepoSyncStatus.NeedsSync,
            x.state != null ? x.state.DependencyLevel : null,
            x.state != null ? x.state.Dependencies : null,
            x.state != null ? x.state.UnmatchedDeps : null,
            x.state != null ? x.state.OutOfDateFileRepos : null,
            x.state != null ? x.state.RepositoryType : null,
            x.state != null ? x.state.HasNewerTag : null,
            x.state != null ? x.state.HasSelfFileVersionToken : null,
            x.pr != null ? x.pr.State : null,
            x.pr != null ? x.pr.PullRequestNumber : null,
            x.pr != null ? x.pr.HtmlUrl : null,
            x.pr != null ? x.pr.MergedAt : null,
            x.pr != null ? x.pr.Mergeable : null,
            x.pr != null ? x.pr.MergeableState : null,
            x.pr != null ? x.pr.ChangedFiles : null,
            x.wr.Repository != null && x.wr.Repository.Archived,
            db.WorkspaceGitContextChangeEntries.Count(e => e.WorkspaceFeatureContextId == cid && e.WorkspaceRepositoryId == x.wr.WorkspaceRepositoryId),
            HeadCommit: x.state != null ? x.state.HeadCommit : null,
            FeatureBaseCommitSha: x.featureRepo != null ? x.featureRepo.BaseCommitSha : null,
            ParentBranchName: x.featureRepo != null ? x.featureRepo.ParentBranchName : null,
            FeaturePinnedTag: x.featureRepo != null ? x.featureRepo.PinnedTag : null,
            IsReference: x.wr.IsReference,
            IsReferenceSnapshot: x.featureRepo != null && x.featureRepo.IsReferenceSnapshot,
            FeatureSourceBranchName: x.featureRepo != null ? x.featureRepo.SourceBranchName : null,
            Role: x.wr.Role,
            GitVersionPending: x.state != null ? x.state.GitVersionPending : null,
            IsFork: x.wr.Repository != null && x.wr.Repository.IsFork,
            ParentCloneUrl: x.wr.Repository != null ? x.wr.Repository.ParentCloneUrl : null,
            ParentPullRequestNumber: x.pr != null ? x.pr.ParentPullRequestNumber : null,
            ParentPullRequestState: x.pr != null ? x.pr.ParentState : null,
            ParentPullRequestHtmlUrl: x.pr != null ? x.pr.ParentHtmlUrl : null,
            ParentPullRequestMergedAt: x.pr != null ? x.pr.ParentMergedAt : null,
            ParentPullRequestMergeable: x.pr != null ? x.pr.ParentMergeable : null,
            ParentPullRequestMergeableState: x.pr != null ? x.pr.ParentMergeableState : null,
            ParentPullRequestChangedFiles: x.pr != null ? x.pr.ParentChangedFiles : null,
            EffectiveVersion: x.state != null ? x.state.EffectiveVersion : null,
            EffectiveVersionKind: x.state != null ? x.state.EffectiveVersionKind : null,
            EffectiveVersionCommitSha: x.state != null ? x.state.EffectiveVersionCommitSha : null,
            EffectiveVersionReasonCode: x.state != null ? x.state.EffectiveVersionReasonCode : null,
            VersionHeadCommit: x.state != null ? x.state.HeadCommit : null,
            BaselineParentBranchName: x.featureRepo != null && x.featureRepo.PinnedTag == null && !x.featureRepo.IsReferenceSnapshot ? x.featureRepo.ParentBranchName : null,
            BaselineCommitSha: x.featureRepo != null && x.featureRepo.PinnedTag == null && !x.featureRepo.IsReferenceSnapshot ? x.featureRepo.BaseCommitSha : null,
            AgentHeadCommit: x.state != null ? x.state.AgentHeadCommit : null,
            AgentOutgoingCommits: x.state != null ? x.state.AgentOutgoingCommits : null));
    }

    private static WorkspaceRepositoryLinkListCursor ToCursor(WorkspaceRepositoryLinkListItemDto dto) =>
        new(
            dto.DependencyLevel ?? int.MinValue,
            WorkspaceRepositoryLinkSearchExpressions.GetRepositoryTypeSortKey(dto.RepositoryType),
            dto.Dependencies ?? int.MinValue,
            dto.WorkspaceRepositoryId,
            dto.Role == WorkspaceRepositoryRole.Workspace ? 0 : 1);
}

