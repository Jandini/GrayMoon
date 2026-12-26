using GrayMoon.App.Services.BranchHistory;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Application;

public sealed class WorkspaceBranchActivityOperations(IBranchHistoryCache cache) : IWorkspaceBranchActivityOperations
{
    public Task EnsureWatchedAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default) =>
        cache.EnsureWatchedAsync(contextId, firstRepositoryIds, cancellationToken);

    public Task RequestRefreshAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? repositoryIds = null, CancellationToken cancellationToken = default) =>
        cache.RequestRefreshAsync(contextId, repositoryIds, cancellationToken);
}
