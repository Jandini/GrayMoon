namespace GrayMoon.App.Services.Features;

/// <summary>
/// Marks Features interrupted mid-create/remove as NeedsRepair and compares Feature worktree
/// rows to the Worker's git worktree list (C2).
/// </summary>
public interface IWorkspaceFeatureReconciler
{
    /// <summary>
    /// A pass ended, whatever it did. The clean-up of a creation that failed waits for it, because it takes the structural lock and
    /// the reconciler skips a Workspace that is busy. Raised on a background thread.
    /// </summary>
    event Action? PassEnded;

    Task ReconcileAsync(CancellationToken cancellationToken = default);
}
