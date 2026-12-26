using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.BranchHistory;

/// <summary>
/// What a page asks of the branch history cache. The histories themselves are read from the
/// <c>WorkspaceGitContext*</c> tables; <see cref="IBranchHistoryNotifier"/> says when they changed.
/// </summary>
public interface IBranchHistoryCache
{
    /// <summary>
    /// Activity shows this context: every repository gets its row, the context counts as viewed now, and each repository is
    /// checked against its checkout in the background. Does nothing for a context that does not exist.
    /// </summary>
    /// <param name="firstRepositoryIds">RepositoryId values to read before the others (selected and visible).</param>
    Task EnsureWatchedAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the histories of this context, or of some of its repositories, against their checkouts now, whatever their
    /// state. A repository that joined the context since it was opened is read too.
    /// </summary>
    /// <param name="repositoryIds">RepositoryId values; null for every repository of the context.</param>
    Task RequestRefreshAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? repositoryIds = null, CancellationToken cancellationToken = default);
}

public sealed class BranchHistoryCache(BranchHistoryStore store, BranchHistoryHydrator hydrator) : IBranchHistoryCache
{
    public async Task EnsureWatchedAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default)
    {
        await store.EnsureViewedAsync(contextId.Value, cancellationToken);

        // Also the rows that are Ready: a parent branch that moved outside GrayMoon reports nothing, and only a read finds
        // it. A read that finds nothing new starts no git process.
        var rows = await store.ListAsync(contextId.Value, null, cancellationToken);
        hydrator.Enqueue(rows
            .OrderBy(r => firstRepositoryIds?.Contains(r.RepositoryId) == true ? 0 : 1)
            .ThenBy(r => r.State == Models.BranchHistoryState.Ready ? 1 : 0)
            .Select(r => r.Key));
        hydrator.ForgetDeleted();
    }

    public async Task RequestRefreshAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? repositoryIds = null, CancellationToken cancellationToken = default)
    {
        await store.AddMissingAsync(contextId.Value, repositoryIds, cancellationToken);
        hydrator.Enqueue((await store.ListAsync(contextId.Value, repositoryIds, cancellationToken)).Select(r => r.Key));
    }
}
