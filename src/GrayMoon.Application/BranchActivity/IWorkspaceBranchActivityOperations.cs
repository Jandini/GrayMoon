using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.Application.BranchActivity;

/// <summary>What a page that shows Branch Activity asks for. All of it only reads the checkouts; nothing changes a repository.</summary>
public interface IWorkspaceBranchActivityOperations
{
    /// <summary>
    /// Activity shows this context: its histories are checked now and kept current from now on. A page that stays open
    /// calls it again every few days.
    /// </summary>
    /// <param name="firstRepositoryIds">Repositories to read before the others (selected and visible).</param>
    Task EnsureWatchedAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default);

    /// <param name="repositoryIds">Null for every repository of the context.</param>
    Task RequestRefreshAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? repositoryIds = null, CancellationToken cancellationToken = default);

    /// <summary>The last commit against the file in the folder, whatever of it is staged. The Worker refuses a path that leads out of the repository.</summary>
    /// <param name="originalPath">The source of a rename or a copy.</param>
    Task<HistoricalAnswer<GitRevisionFileDiff>> GetPendingDiffAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string path, string? originalPath, CancellationToken cancellationToken = default);

    /// <summary>A file in the folder as it is now, for the preview of a document. Refused like a comparison.</summary>
    Task<HistoricalAnswer<HistoricalFileContent>> GetPendingFileAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string path, CancellationToken cancellationToken = default);
}
