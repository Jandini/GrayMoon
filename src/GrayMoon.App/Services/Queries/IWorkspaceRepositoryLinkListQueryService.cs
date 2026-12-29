using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;

namespace GrayMoon.App.Services.Queries;

public interface IWorkspaceRepositoryLinkListQueryService
{
    const int DefaultChunkSize = 50;

    /// <summary>
    /// How many rows <see cref="GetPageAsync"/> has for the filter. <paramref name="contextId"/> and
    /// <paramref name="isSpecialWorkspace"/> as there: a Feature counts only the repositories it has.
    /// </summary>
    Task<int> CountAsync(
        WorkspaceRepositoryLinkListFilter filter,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <paramref name="contextId"/>/<paramref name="isSpecialWorkspace"/> select which context's checkout/PR/
    /// dependency state is overlaid onto the returned rows. Omit them (or pass <paramref name="isSpecialWorkspace"/>
    /// true) to read the special Workspace's state straight off the shared link, matching legacy behavior.
    /// </summary>
    Task<WorkspaceRepositoryLinkListPageResult> GetPageAsync(
        WorkspaceRepositoryLinkListRequest request,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <paramref name="capabilities"/> is the workspace's profile; null keeps the pre-profile behaviour. Without
    /// <see cref="WorkspaceCapabilities.UsesDependencyGraph"/> no dependency aggregate is queried at all:
    /// <see cref="WorkspaceRepositoryHeaderStateDto.HasUnmatchedDependencies"/> is false,
    /// <see cref="WorkspaceRepositoryHeaderStateDto.LowestLevelNeedingWork"/> is null and
    /// <see cref="WorkspaceRepositoryHeaderStateDto.HasOutOfDateFiles"/> is computed instead.
    /// </summary>
    Task<WorkspaceRepositoryHeaderStateDto> GetHeaderStateAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        WorkspaceCapabilities? capabilities = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ordered lightweight index for virtual scroll (same sort as the grid).
    /// <paramref name="contextId"/>/<paramref name="isSpecialWorkspace"/> select which context's dependency
    /// level drives the sort/level-grouping, matching <see cref="GetPageAsync"/>.
    /// </summary>
    Task<IReadOnlyList<WorkspaceRepositoryLinkIndexEntry>> GetIndexAsync(
        WorkspaceRepositoryLinkListFilter filter,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);

    /// <summary>Hydrates full list DTOs for the given workspace-repository link PKs.</summary>
    Task<IReadOnlyList<WorkspaceRepositoryLinkListItemDto>> GetByIdsAsync(
        int workspaceId,
        IReadOnlyList<int> workspaceRepositoryIds,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <paramref name="contextId"/>/<paramref name="isSpecialWorkspace"/> select which context's dependency
    /// level is matched against <paramref name="levelKey"/>, matching <see cref="GetPageAsync"/>.
    /// </summary>
    Task<IReadOnlyList<int>> GetRepositoryIdsAtLevelAsync(
        int workspaceId,
        int? levelKey,
        string? search,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkspaceRepositoryLinkListItemDto>> GetAllSnapshotsAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <paramref name="contextId"/>/<paramref name="isSpecialWorkspace"/> select whose checked-out
    /// <c>GitVersion</c> is used, matching <see cref="GetPageAsync"/>.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetGitVersionNameMapAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);

    Task<WorkspaceRepositoryLinkListItemDto?> GetSnapshotAsync(
        int workspaceId,
        int repositoryId,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Batch form of <see cref="GetSnapshotAsync"/> in one pass. Keyed by repository id; a repository with no
    /// link in the workspace is absent from the result (where the single call returns null).
    /// </summary>
    Task<IReadOnlyDictionary<int, WorkspaceRepositoryLinkListItemDto>> GetSnapshotsAsync(
        int workspaceId,
        IReadOnlyCollection<int> repositoryIds,
        WorkspaceFeatureContextId? contextId = null,
        bool isSpecialWorkspace = true,
        CancellationToken cancellationToken = default);
}
