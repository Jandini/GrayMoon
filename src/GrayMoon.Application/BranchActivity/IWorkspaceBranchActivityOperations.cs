using GrayMoon.Application.Features;

namespace GrayMoon.Application.BranchActivity;

/// <summary>What a page that shows Branch Activity asks for. Both only read the checkouts, in the background; neither changes a repository.</summary>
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
}
