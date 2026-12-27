using GrayMoon.App.Models;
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

    /// <summary>
    /// The database did not take the last read of this checkout, not even that it failed. Its row can say Missing or Loading then although
    /// nobody reads it: <see cref="BranchHistoryCondition"/> is what a page shows.
    /// </summary>
    bool HasUnstoredRead(BranchHistoryKey key);

    /// <summary>The context (WorkspaceFeatureContextId) in which <see cref="HasUnstoredRead"/> changed. Raised on a background thread.</summary>
    event Action<int>? UnstoredReadsChanged;
}

/// <summary>The state of a history as a page shows it: as it is stored, but Failed where the database did not take the end of the read.</summary>
public readonly record struct BranchHistoryCondition(BranchHistoryState State, string? Error)
{
    public const string UnstoredError = "The database did not take the history. The log has the details.";

    /// <param name="stored">Null when Activity never looked at the repository.</param>
    public static BranchHistoryCondition Of(BranchHistoryState? stored, string? error, bool hasUnstoredRead) =>
        hasUnstoredRead && stored is (BranchHistoryState.Missing or BranchHistoryState.Loading)
            ? new(BranchHistoryState.Failed, UnstoredError)
            : new(stored ?? BranchHistoryState.Missing, error);
}

public sealed class BranchHistoryCache(BranchHistoryStore store, BranchHistoryHydrator hydrator) : IBranchHistoryCache
{
    public event Action<int>? UnstoredReadsChanged
    {
        add => hydrator.UnstoredReadsChanged += value;
        remove => hydrator.UnstoredReadsChanged -= value;
    }

    public bool HasUnstoredRead(BranchHistoryKey key) => hydrator.HasUnstoredRead(key);

    public async Task EnsureWatchedAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default)
    {
        await store.EnsureViewedAsync(contextId.Value, cancellationToken);

        // Also the rows that are Ready: a parent branch that moved outside GrayMoon reports nothing, and only a read finds
        // it. A read that finds nothing new starts no git process.
        var rows = await store.ListAsync(contextId.Value, null, cancellationToken);
        hydrator.Enqueue(rows
            .OrderBy(r => firstRepositoryIds?.Contains(r.RepositoryId) == true ? 0 : 1)
            .ThenBy(r => r.State == BranchHistoryState.Ready ? 1 : 0)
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
