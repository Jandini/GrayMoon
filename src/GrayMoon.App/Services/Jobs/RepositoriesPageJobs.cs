using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// The busy rules of the Repositories page. Work in one context of a Workspace does not make the page busy in another
/// context: the action buttons ask whether a start in the selected context would be refused now
/// (<see cref="IsBusy"/>), and the context selector is off only while this page's own overlay job runs
/// (<see cref="IsContextSelectorLocked"/>). Jobs capture their context when they are queued, so switching context while
/// another context's job runs is safe.
/// </summary>
public static class RepositoriesPageJobs
{
    /// <summary>
    /// True when a start in the selected context would be refused now: this context's own page job runs, a structural
    /// operation runs, or another person's operation holds this context. Work in another context does not count, and
    /// neither does an AI operation (its refusal is the conflict card, not a disabled button).
    /// Before the context is resolved every Workspace job counts.
    /// </summary>
    public static bool IsBusy(IBackgroundJobService jobs, int workspaceId, WorkspaceFeatureContextId? selectedContextId, bool isFeatureContext)
        => selectedContextId is { } contextId
            ? jobs.IsBusyFor(
                WorkspaceJobKeys.RepositoriesContextKey(workspaceId, contextId.Value, isFeatureContext),
                OperationScope.Context(workspaceId, contextId))
            : jobs.IsRunning(WorkspaceJobKeys.RepositoriesOverlayKey(workspaceId));

    /// <summary>
    /// True while the job the page overlay shows for <paramref name="pageUri"/> runs: this context's own page job, or a
    /// structural one. A job of another context does not lock the selector.
    /// </summary>
    public static bool IsContextSelectorLocked(IBackgroundJobService jobs, Uri pageUri)
        => jobs.FindOverlayJob(pageUri) is { State: BackgroundJobState.Running };
}
