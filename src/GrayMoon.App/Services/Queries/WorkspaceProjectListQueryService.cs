using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Common.Search;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Queries;

/// <remarks>
/// Every read has a database context of its own. The Projects page keeps its instance when its context changes, so the list
/// of the context chosen last is read while the one before is still being read.
/// </remarks>
public sealed class WorkspaceProjectListQueryService(IDbContextFactory<AppDbContext> dbContextFactory) : IWorkspaceProjectListQueryService
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));

    public async Task<int> CountAsync(WorkspaceProjectListFilter filter, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await ApplyFilters(db.WorkspaceProjects.AsNoTracking(), filter).CountAsync(cancellationToken);
    }

    public async Task<WorkspaceProjectListPageResult> GetPageAsync(
        WorkspaceProjectListRequest request,
        CancellationToken cancellationToken = default)
    {
        var filter = new WorkspaceProjectListFilter(request.WorkspaceId, request.Search, request.WorkspaceFeatureContextId);
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = ApplyFilters(db.WorkspaceProjects.AsNoTracking(), filter);
        query = ApplySort(query);
        query = ApplyKeyset(query, request.Cursor);

        var take = Math.Max(1, request.PageSize) + 1;
        var rows = await query
            .Select(p => new WorkspaceProjectListItemDto(
                p.ProjectId,
                p.ProjectName,
                p.ProjectType,
                p.TargetFramework,
                p.ProjectFilePath,
                p.IsGenerated))
            .Take(take)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > request.PageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        WorkspaceProjectListCursor? nextCursor = null;
        if (hasMore && rows.Count > 0)
        {
            var last = rows[^1];
            nextCursor = new WorkspaceProjectListCursor(
                WorkspaceProjectSearchExpressions.GetProjectTypeSortKey(last.ProjectType),
                last.ProjectName,
                last.ProjectId);
        }

        return new WorkspaceProjectListPageResult(rows, nextCursor, hasMore);
    }

    public async Task<IReadOnlyList<int>> GetIndexAsync(
        WorkspaceProjectListFilter filter,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = ApplyFilters(db.WorkspaceProjects.AsNoTracking(), filter);
        query = ApplySort(query);
        return await query
            .Select(p => p.ProjectId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkspaceProjectListItemDto>> GetByIdsAsync(
        IReadOnlyList<int> projectIds,
        CancellationToken cancellationToken = default)
    {
        if (projectIds.Count == 0)
        {
            return Array.Empty<WorkspaceProjectListItemDto>();
        }

        var idSet = projectIds.ToHashSet();
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceProjects.AsNoTracking()
            .Where(p => idSet.Contains(p.ProjectId))
            .Select(p => new WorkspaceProjectListItemDto(
                p.ProjectId,
                p.ProjectName,
                p.ProjectType,
                p.TargetFramework,
                p.ProjectFilePath,
                p.IsGenerated))
            .ToListAsync(cancellationToken);

        var order = projectIds
            .Select((id, index) => (id, index))
            .ToDictionary(x => x.id, x => x.index);
        return rows
            .OrderBy(r => order.GetValueOrDefault(r.ProjectId, int.MaxValue))
            .ToList();
    }

    private static IQueryable<WorkspaceProject> ApplyFilters(IQueryable<WorkspaceProject> query, WorkspaceProjectListFilter filter)
    {
        query = query.Where(p => p.WorkspaceId == filter.WorkspaceId);
        if (filter.WorkspaceFeatureContextId is int contextId)
            query = query.Where(p => p.WorkspaceFeatureContextId == contextId);
        return query.ApplySearch(filter.Search, WorkspaceProjectSearchExpressions.BuildTermPredicate);
    }

    private static IQueryable<WorkspaceProject> ApplySort(IQueryable<WorkspaceProject> query) =>
        query
            .OrderBy(p => p.ProjectType == ProjectType.Service ? 0
                : p.ProjectType == ProjectType.Library ? 1
                : p.ProjectType == ProjectType.Package ? 2
                : p.ProjectType == ProjectType.Test ? 3
                : 4)
            .ThenBy(p => p.ProjectName)
            .ThenBy(p => p.ProjectId);

    private static IQueryable<WorkspaceProject> ApplyKeyset(IQueryable<WorkspaceProject> query, WorkspaceProjectListCursor? cursor)
    {
        if (cursor is null)
        {
            return query;
        }

        return query.Where(p =>
            (p.ProjectType == ProjectType.Service ? 0
                : p.ProjectType == ProjectType.Library ? 1
                : p.ProjectType == ProjectType.Package ? 2
                : p.ProjectType == ProjectType.Test ? 3
                : 4) > cursor.ProjectTypeSortKey
            || ((p.ProjectType == ProjectType.Service ? 0
                    : p.ProjectType == ProjectType.Library ? 1
                    : p.ProjectType == ProjectType.Package ? 2
                    : p.ProjectType == ProjectType.Test ? 3
                    : 4) == cursor.ProjectTypeSortKey
                && p.ProjectName.CompareTo(cursor.ProjectName) > 0)
            || ((p.ProjectType == ProjectType.Service ? 0
                    : p.ProjectType == ProjectType.Library ? 1
                    : p.ProjectType == ProjectType.Package ? 2
                    : p.ProjectType == ProjectType.Test ? 3
                    : 4) == cursor.ProjectTypeSortKey
                && p.ProjectName == cursor.ProjectName
                && p.ProjectId > cursor.ProjectId));
    }
}
