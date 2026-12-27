using GrayMoon.App.Data;
using GrayMoon.App.Services;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private sealed record PageJobOptions
    {
        /// <summary>When true (default), calls RefreshFromSync inside InvokeAsync after work completes without exception.</summary>
        public bool RefreshOnSuccess { get; init; } = true;
        /// <summary>When true, calls ReloadWorkspaceDataAfterCancelAsync on OperationCanceledException before re-throw.</summary>
        public bool RefreshOnCancel { get; init; } = false;
        /// <summary>Toast message shown via ToastService.Show on OperationCanceledException. Null means no toast.</summary>
        public string? CancelToast { get; init; }
        /// <summary>If set, Logger.LogError is called with this message on a general Exception catch.</summary>
        public string? FailureLogMessage { get; init; }
        /// <summary>Called with the exception on a general Exception catch (after optional FailureLogMessage logging). Null means no callback.</summary>
        public Action<Exception>? OnError { get; init; }
        /// <summary>
        /// When true (default), the job is refused while the Worker is unavailable and the Worker card in the corner
        /// says why. False only for work that talks to GitHub alone (merging pull requests).
        /// </summary>
        public bool NeedsWorker { get; init; } = true;
        /// <summary>Called on the dispatcher when the work does not run (refused, or its Feature is gone), to take back what the page showed for it.</summary>
        public Action? OnNotRun { get; init; }
    }

    /// <summary>
    /// Starts a background job under PageJobKey, wrapping the work delegate in a standard
    /// try/catch skeleton that handles OperationCanceledException and general Exception
    /// according to the supplied options.
    /// </summary>
    /// <remarks>
    /// The job takes the Workspace (structural) lock (<see cref="StartStructuralJob"/>). Work that touches only the
    /// selected context's checkouts uses <see cref="StartContextPageJob"/> instead.
    /// </remarks>
    private void StartPageJob(
        string label,
        WorkspaceFeatureContextId contextId,
        Func<BackgroundJobHandle, CancellationToken, Task> work,
        PageJobOptions? options = null)
    {
        options ??= new PageJobOptions();
        if (!_disposed && options.NeedsWorker && WorkerNotice.RefuseIfUnavailable())
        {
            options.OnNotRun?.Invoke();
            return;
        }

        StartStructuralJob(label, contextId, WrapPageJob(work, options), options.OnNotRun);
    }

    /// <summary>
    /// The one start of work that locks the whole Workspace. Such a lock does not say which Feature the work is for, so
    /// <paramref name="contextId"/> does, taken from the click: the start is refused while that Feature is being removed, and a
    /// removal waits for the work. A Feature that is gone by now gets no work either. The person reads one message each time.
    /// </summary>
    private void StartStructuralJob(
        string label,
        WorkspaceFeatureContextId contextId,
        Func<BackgroundJobHandle, CancellationToken, Task> work,
        Action? onNotRun = null)
    {
        // The key is the address of the page. After an action that read something first it can be the address of another one.
        if (_disposed)
        {
            ToastService.ShowWarning(ContextLeftMessage);
            return;
        }

        var job = JobService.StartJob(PageJobKey, label, async (handle, ct) =>
        {
            if (await IsContextGoneAsync(contextId, ct))
            {
                await InvokeAsync(() =>
                {
                    ToastService.ShowError(WorkspaceGitChanges.NothingChangedInRemovedFeature);
                    if (!_disposed)
                        onNotRun?.Invoke();
                });
                throw new InvalidOperationException(WorkspaceGitChanges.NothingChangedInRemovedFeature);
            }

            await work(handle, ct);
        }, workingContextId: contextId);
        if (!job.WasStarted)
            onNotRun?.Invoke();
    }

    private async Task<bool> IsContextGoneAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        await using var scope = ServiceScopeFactory.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        return !await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == contextId.Value, cancellationToken);
    }

    /// <summary>
    /// Like <see cref="StartPageJob"/>, for an intent that is per-context (<paramref name="descriptor"/> is not
    /// structural): the job locks only <paramref name="contextId"/>, which the caller captured when it queued the job,
    /// so work in another context of the Workspace runs at the same time. The key is that context's Repositories key
    /// (<see cref="WorkspaceJobKeys.RepositoriesContextKey"/>), which the overlay finds from the page's URL.
    /// </summary>
    private void StartContextPageJob(
        string label,
        OperationDescriptor descriptor,
        WorkspaceFeatureContextId contextId,
        Func<BackgroundJobHandle, CancellationToken, Task> work,
        PageJobOptions? options = null)
    {
        options ??= new PageJobOptions();
        if (options.NeedsWorker && WorkerNotice.RefuseIfUnavailable())
            return;

        StartContextJob(label, descriptor, contextId, WrapPageJob(work, options));
    }

    /// <summary>Starts <paramref name="work"/> as-is under the context's key and lock (see <see cref="StartContextPageJob"/>).</summary>
    private void StartContextJob(
        string label,
        OperationDescriptor descriptor,
        WorkspaceFeatureContextId contextId,
        Func<BackgroundJobHandle, CancellationToken, Task> work)
    {
        if (descriptor.Structural)
            throw new ArgumentException($"'{descriptor.Intent}' is structural; start it with StartPageJob.", nameof(descriptor));

        // _isFeatureContext is read together with the caller's captured context id, before any await.
        var key = WorkspaceJobKeys.RepositoriesContextKey(WorkspaceId, contextId.Value, _isFeatureContext);
        JobService.StartWorkspaceJob(key, label, descriptor, OperationScope.Context(WorkspaceId, contextId), work);
    }

    private Func<BackgroundJobHandle, CancellationToken, Task> WrapPageJob(
        Func<BackgroundJobHandle, CancellationToken, Task> work,
        PageJobOptions options) => async (job, ct) =>
        {
            try
            {
                await work(job, ct);
                if (options.RefreshOnSuccess)
                    await InvokeAsync(async () =>
                    {
                        if (_disposed) return;
                        // This refresh covers the sync events that arrived during the job; without the reset
                        // OnJobServiceChanged loaded the grid a second time right after it.
                        _pendingRefreshAfterJob = false;
                        await RefreshFromSync();
                    });
            }
            catch (OperationCanceledException)
            {
                if (options.RefreshOnCancel)
                    await ReloadWorkspaceDataAfterCancelAsync();
                if (options.CancelToast != null)
                    SafeInvoke(() => ToastService.Show(options.CancelToast));
                throw;
            }
            catch (Exception ex)
            {
                if (options.FailureLogMessage != null)
                    Logger.LogError(ex, options.FailureLogMessage);
                else
                    Logger.LogError(ex, "Workspace repositories page job failed for workspace {WorkspaceId}", WorkspaceId);
                options.OnError?.Invoke(ex);
                throw;
            }
        };
}
