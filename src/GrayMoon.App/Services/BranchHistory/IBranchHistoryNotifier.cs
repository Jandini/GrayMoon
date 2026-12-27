namespace GrayMoon.App.Services.BranchHistory;

/// <summary>The stored history of one checkout, or its state, changed.</summary>
/// <param name="Generation">
/// The stored generation. It stays the same when only the state, the coverage or the error changed.
/// </param>
public readonly record struct BranchHistoryChange(int WorkspaceId, int ContextId, int RepositoryId, long Generation);

/// <summary>
/// In-process fan-out of stored history changes. Raised on a background thread: a component marshals with
/// <c>InvokeAsync</c> and removes its handler when it is disposed.
/// </summary>
public interface IBranchHistoryNotifier
{
    event Action<BranchHistoryChange>? Changed;

    void Publish(BranchHistoryChange change);
}

public sealed class BranchHistoryNotifier(ILogger<BranchHistoryNotifier> logger) : IBranchHistoryNotifier
{
    public event Action<BranchHistoryChange>? Changed;

    public void Publish(BranchHistoryChange change)
    {
        foreach (var handler in Changed?.GetInvocationList().Cast<Action<BranchHistoryChange>>() ?? [])
        {
            try
            {
                handler(change);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "A subscriber to branch history changes failed. ContextId={ContextId}", change.ContextId);
            }
        }
    }
}
