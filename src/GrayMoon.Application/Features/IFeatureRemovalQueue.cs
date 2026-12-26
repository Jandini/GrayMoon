namespace GrayMoon.Application.Features;

/// <summary>
/// Runs Remove Feature in the background after the user confirms the dialog. Up to
/// <see cref="MaxConcurrentRemovals"/> Features are removed at the same time; the rest wait their turn.
/// A removal keeps every new start out of its Feature from the moment it is queued, and begins only after the work that
/// ran there at that moment has ended. It never cancels that work, and it is never refused because of it.
/// </summary>
public interface IFeatureRemovalQueue
{
    const int MaxConcurrentRemovals = 4;

    /// <summary>
    /// Queues the removal. Returns false when this Feature is already queued or being removed.
    /// Throws when the Feature context does not exist or is the special Workspace context.
    /// </summary>
    Task<bool> TryEnqueueAsync(
        WorkspaceFeatureContextId featureContextId,
        RemoveFeatureOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>True while the Feature is queued or being removed.</summary>
    bool IsPending(WorkspaceFeatureContextId featureContextId);

    /// <summary>The removals that wait for work in their Feature to end, oldest first.</summary>
    IReadOnlyList<FeatureRemovalWaiting> ListWaiting();

    /// <summary>
    /// Raised when a removal begins to wait for work in its Feature, when what it waits for changes, and when it no longer
    /// waits, on the thread that changed it. The state is <see cref="ListWaiting"/>.
    /// </summary>
    event Action? Waiting;

    /// <summary>Raised on a background thread when a queued removal has finished, successfully or not.</summary>
    event Action<FeatureRemovalCompleted>? Completed;
}

/// <param name="WaitsFor">The running work, as a person reads it ("Committing", "Pulling, Staging").</param>
public sealed record FeatureRemovalWaiting(
    int WorkspaceId,
    WorkspaceFeatureContextId FeatureContextId,
    string FeatureName,
    string WaitsFor,
    DateTimeOffset Since);

public sealed record FeatureRemovalCompleted(
    int WorkspaceId,
    WorkspaceFeatureContextId FeatureContextId,
    string FeatureName,
    OperationResult Result);
