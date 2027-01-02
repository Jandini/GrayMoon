using System.Collections.Concurrent;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    /// <summary>Also said by the Repositories page.</summary>
    internal const string NothingChangedInRemovedFeature = "This Feature was removed, so nothing was changed.";

    /// <summary>
    /// A click that changes a checkout, with the context it was made in. Every step up to the Worker call and the stored result
    /// takes the context from here: the page can show another one by then, also without a person who chose it.
    /// </summary>
    /// <param name="IsFeature">Only the folders of a Feature are created and removed, so only such a context can be paused for that.</param>
    private sealed record PageMutation(ChangesMutationStart Start, int WorkspaceId, WorkspaceFeatureContextId ContextId, bool IsFeature)
    {
        public MutationProgress Progress { get; } = new();

        /// <summary>The job that does it. None for a file or a folder, which needs none.</summary>
        public BackgroundJobHandle? Job { get; set; }
    }

    /// <summary>How far a mutation came, for the one message that is said when its context goes away. Used by several repositories at once.</summary>
    private sealed class MutationProgress
    {
        private readonly ConcurrentDictionary<int, (string Name, bool IsDone)> _repositories = new();
        private volatile bool _isContextGone;
        private volatile IReadOnlyDictionary<int, string> _pushes = new Dictionary<int, string>();

        public bool IsContextGone => _isContextGone;

        public void ContextIsGone() => _isContextGone = true;

        /// <summary>Its Worker call follows. Until it is <see cref="Done"/> nobody knows how far it came.</summary>
        public void Sent(MutationCheckout checkout) => _repositories[checkout.RepositoryId] = (checkout.RepositoryName, false);

        public void Done(MutationCheckout checkout) => _repositories[checkout.RepositoryId] = (checkout.RepositoryName, true);

        /// <summary>The push of these follows. Until <see cref="Pushed"/> nobody knows how far it came.</summary>
        public void PushSent(IEnumerable<int> repositoryIds) => _pushes = repositoryIds.ToDictionary(id => id, _ => PushUnknown);

        public void NotPushed(IEnumerable<int> repositoryIds) => _pushes = repositoryIds.ToDictionary(id => id, _ => PushNotStarted);

        /// <summary>
        /// A repository is only called pushed when the Worker confirmed it. One without an error and without a confirmation was
        /// left out when the push reports a success, and is not known when it stopped.
        /// </summary>
        public void Pushed(OperationResult result) => _pushes = _pushes.Keys.ToDictionary(id => id, id =>
            result.PushedRepositoryIds?.Contains(id) == true ? PushDone
            : result.RepoErrors?.GetValueOrDefault(id) is { } error ? error
            : result is { Success: true, PushedRepositoryIds: not null } ? PushNotStarted
            : PushUnknown);

        public bool IsPushIncomplete => _pushes.Values.Any(state => state != PushDone);

        private const string PushUnknown = "?", PushNotStarted = "-", PushDone = "+";

        public string ContextGoneText() => WorkText() + PushText();

        private string PushText()
        {
            string Listed(string state) => string.Join(", ", _pushes.Where(p => p.Value == state).Select(p => NameOf(p.Key)).Order(StringComparer.OrdinalIgnoreCase));
            var failed = _pushes.Where(p => p.Value is not (PushUnknown or PushNotStarted or PushDone))
                .Select(p => $"{NameOf(p.Key)} ({p.Value.TrimEnd('.')})").Order(StringComparer.OrdinalIgnoreCase).ToList();
            var text = Listed(PushDone) is { Length: > 0 } done ? $" Pushed: {done}." : "";
            if (Listed(PushNotStarted) is { Length: > 0 } left)
                text += $" Not pushed: {left}.";
            if (failed.Count > 0)
                text += $" The push failed in {string.Join(", ", failed)}.";
            if (Listed(PushUnknown) is { Length: > 0 } unknown)
                text += $" It is not known whether {unknown} {(unknown.Contains(',') ? "were" : "was")} pushed.";
            return text;
        }

        private string NameOf(int repositoryId) => _repositories.TryGetValue(repositoryId, out var repository) ? repository.Name : repositoryId.ToString();

        private string WorkText()
        {
            var (done, open) = (Names(true), Names(false));
            return (done, open) switch
            {
                ("", "") => NothingChangedInRemovedFeature,
                ("", _) => "This Feature was removed while the work was running. Some files may have been changed.",
                (_, "") => $"This Feature was removed before the work was finished. Already done in {done}.",
                _ => $"This Feature was removed before the work was finished. Already done in {done}. Some files may have been changed in {open}.",
            };
        }

        private string Names(bool isDone) =>
            string.Join(", ", _repositories.Values.Where(r => r.IsDone == isDone).Select(r => r.Name).Order(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Ends a job whose context went away. <see cref="SayContextGoneAsync"/> has said it.</summary>
    private sealed class ContextGoneException(string message) : InvalidOperationException(message);

    /// <summary>
    /// The first thing such a click does, before any question, message or await. Null when nothing may be started. That the Worker is away
    /// is the one reason that is said: the page shows all the others.
    /// </summary>
    /// <param name="repositories">The WorkspaceRepositoryId of each row of the click. A row of a commit has none, and nothing may be started for it.</param>
    private PageMutation? StartMutation(params IEnumerable<int> repositories) =>
        repositories.All(id => id > 0) && _pageContext is { } context && _page.StartMutation() is { IsAllowed: true } start && MayMutate(context.WorkspaceId, context.ContextId)
            ? new PageMutation(start, context.WorkspaceId, context.ContextId, IsFeature: !_isSpecialWorkspace)
            : null;

    /// <summary>
    /// The answer to a question, asked before its dialog closes: what waited for its end can change the view then. The page shows the same
    /// since the question, and everything that the click needed is still so.
    /// </summary>
    private bool MayConfirm(PageMutation? mutation) => mutation is not null && _page.MayConfirm(mutation.Start) && MayMutate(mutation.WorkspaceId, mutation.ContextId);

    /// <summary>Besides what the page shows: the files of the list are those of this context and were read, nothing else changes it, and the Worker is there.</summary>
    private bool MayMutate(int workspaceId, WorkspaceFeatureContextId contextId) =>
        AreFilesKnown(contextId) && !IsPaused(contextId)
        && !JobService.IsBusyFor(PageJobKey, OperationScope.Context(workspaceId, contextId)) && !WorkerNotice.RefuseIfUnavailable();

    private bool AreFilesKnown(WorkspaceFeatureContextId contextId) => _view is not null && _treeContextId == contextId && _errorMessage is null;

    private bool IsPaused(WorkspaceFeatureContextId contextId) => PausedContextNote.IsShownFor(MonitoringPause, contextId, _isSpecialWorkspace);

    /// <summary>The page path plus the URL's <c>?context=</c> (<see cref="WorkspaceJobKeys.ContextPageKey"/>), as BackgroundJobOverlay builds it.</summary>
    private string PageJobKey => WorkspaceJobKeys.ContextPageKey(new Uri(NavigationManager.Uri));

    /// <summary>
    /// Sibling of <see cref="PageJobKey"/> that does not match the URL path, so nothing
    /// covers the page for any Git Changes status rescan (empty-state, on-open warm-up, or
    /// manual Refresh). Shared with Repositories via <see cref="WorkspaceJobKeys.GitChangesScanKey"/>
    /// so StartJob idempotency coalesces overlapping requests.
    /// </summary>
    private string ScanJobKey => WorkspaceJobKeys.GitChangesScanKey(WorkspaceId);

    /// <summary>
    /// True only when THIS page's own job is actually running under <see cref="PageJobKey"/>
    /// (commit, bulk stage/unstage/discard, etc.).
    /// Uses <see cref="IBackgroundJobService.GetJob"/> so a Repositories Push Updated / Sync on the same
    /// workspace (another key) does NOT count.
    /// Feature-selector disable binds here - not to <see cref="IsJobRunning"/>.
    /// </summary>
    private bool IsOwnPageJobRunning =>
        JobService.GetJob(PageJobKey) is { State: BackgroundJobState.Running };

    /// <summary>Something this page started still changes a checkout: a job, or a file or folder action, which has none.</summary>
    private bool IsOwnWorkRunning => IsOwnPageJobRunning || _mutatingRepositoryIds.Count > 0;

    /// <summary>
    /// True when any process-wide workspace mutation is in flight for this workspace: this page's own
    /// job OR a Repositories Push/Update/Sync/etc. (via <see cref="IBackgroundJobService.IsRunning"/>
    /// falling through to <c>IWorkspaceOperationRunner.IsBusy</c>).
    /// Use this to block starting another mutating action (commit buttons, stage-all, discard-all).
    /// Do NOT use this to disable the Feature selector - that falsely locks the selector while Push
    /// Updated runs on Repositories even when Changes is idle / showing "No changes".
    /// Do NOT use this to disable the AI provider control either: generation takes no Workspace lock (see
    /// <see cref="IsAiControlDisabled"/>).
    /// </summary>
    /// <remarks>
    /// Git Changes work locks only the selected context, so work running in another context of the Workspace does
    /// not count here; a structural operation (or any Workspace job when no context is selected yet) does.
    /// </remarks>
    private bool IsJobRunning => _selectedContextId is { } contextId
        ? JobService.IsBusyFor(PageJobKey, OperationScope.Context(WorkspaceId, contextId))
        : JobService.IsRunning(PageJobKey);

    /// <summary>
    /// True while a Git Changes status scan (<c>:scan</c> key) is running - warm-up, empty-state
    /// Refresh, or header Refresh. Scans are read-only git-status work; they do not disable the
    /// Feature selector (switching aborts the scan instead - see <see cref="OnSelectedContextChangedAsync"/>).
    /// </summary>
    private bool IsScanRunning => JobService.IsRunning(ScanJobKey);

    /// <summary>
    /// Local Changes work owned by this page: own mutation job OR a status scan.
    /// Used for refresh coalescing and line-stats warm-up gating - never for Feature-selector disable
    /// (that is <see cref="IsOwnPageJobRunning"/> only).
    /// </summary>
    private bool IsLocalGitChangesWorkRunning => IsOwnPageJobRunning || IsScanRunning;

    private string? ScanStatus =>
        JobService.GetJob(ScanJobKey) is { State: BackgroundJobState.Running } job
            ? job.DisplayMessage
            : null;

    /// <summary>
    /// Starts a background job under PageJobKey - the page shows it in its own place (<c>isShownInPlace</c>): a strip at
    /// the bottom of the map or the file, with the log of the job (<see cref="JobLogStrip"/>). Reserved for operations that touch many
    /// files or repositories (commit, whole-repository/section/multi-repository stage-unstage, manual
    /// refresh) - single-file/folder stage/unstage stay on the lightweight inline indicator instead.
    /// </summary>
    /// <remarks>
    /// The job takes the lock of the context of the click (<paramref name="descriptor"/> is a
    /// per-context intent), so Git Changes work in two contexts of one Workspace runs at the same time. The key stays
    /// the page path, which a job of the Repositories page has in the same way.
    /// </remarks>
    private void StartPageJob(
        PageMutation mutation,
        string label,
        OperationDescriptor descriptor,
        Func<BackgroundJobHandle, CancellationToken, Task> work)
    {
        StartPageJobFor(mutation, PageJobKey, label, descriptor, async (job, ct) =>
        {
            if (await HasLeftAsync(mutation))
                await SayFailureAsync(mutation, LeftReason);
            else
                await work(job, ct);
        });
    }

    private const string LeftReason = "The timeline left Now, so nothing was changed.";

    /// <summary>
    /// Asked again right before the files are touched: the person went to a commit since the click, and the list is about that one now. Another context and the
    /// end of the page are no such change: what was clicked is done in its own context then, as always.
    /// </summary>
    private async Task<bool> HasLeftAsync(PageMutation mutation)
    {
        var hasLeft = false;
        await InvokeAsync(() => hasLeft =
            !_disposed && !_page.IsContextRemoved && _pageContext == (mutation.WorkspaceId, mutation.ContextId) && !_page.MayConfirm(mutation.Start));
        return hasLeft;
    }

    /// <summary>
    /// <see cref="StartPageJob"/> with the key the caller captured earlier: a commit whose message the AI
    /// wrote first starts when the message is ready, maybe after the user switched context or left the page, and it
    /// still commits in the context, and shows under the key, of the click.
    /// </summary>
    private void StartPageJobFor(
        PageMutation mutation,
        string jobKey,
        string label,
        OperationDescriptor descriptor,
        Func<BackgroundJobHandle, CancellationToken, Task> work)
    {
        var scope = descriptor.Structural
            ? OperationScope.Structural(mutation.WorkspaceId)
            : OperationScope.Context(mutation.WorkspaceId, mutation.ContextId);
        JobService.StartWorkspaceJob(jobKey, label, descriptor, scope, async (job, ct) =>
        {
            mutation.Job = job;
            try
            {
                // Before the first repository: a job for several must not decide what to do from the empty state of a
                // context that is gone.
                if (!await IsContextGoneAsync(mutation))
                    await work(job, ct);
                await SayContextGoneAsync(mutation);
                await SayWhereNoStripIsAsync(mutation, job, job.FailureText);
                await InvokeAsync(async () =>
                {
                    if (!_disposed)
                        await LoadAsync();
                });

                // It did nothing, or only a part, or nobody knows: that is stored as a failure. The person has read why.
                if (mutation.Progress.IsContextGone)
                    throw new ContextGoneException(mutation.Progress.ContextGoneText());
            }
            catch (ContextGoneException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                await SayContextGoneAsync(mutation);
                await SayWhereNoStripIsAsync(mutation, job, job.FailureText, hasNoStrip: true);
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Git Changes background job failed");
                if (await IsFoundGoneAsync(mutation))
                    await SayContextGoneAsync(mutation);

                throw;
            }
        }, isShownInPlace: true, workingContextId: mutation.ContextId);
    }

    /// <summary>
    /// Workspace scan under ScanJobKey, without a strip - used by the empty-state Refresh and the
    /// manual Refresh button (on-open warm-up is started by <see cref="IWorkspaceGitChangesActivation"/>).
    /// Survives page navigation (circuit-scoped BackgroundJobService); the empty-state UI
    /// and the header's scan indicator both bind to IsScanRunning / ScanStatus when the page is
    /// mounted, so the panel is never fully hidden behind a rescan.
    /// Context id is captured when the job is queued so a later Feature switch cannot retarget
    /// an in-flight scan (the switch aborts the scan separately).
    /// </summary>
    private void StartScanJob(string label)
    {
        // Captured when the scan is queued - do not re-read _selectedContextId inside the job.
        var contextId = RequireSelectedContextId();
        JobService.StartJob(ScanJobKey, label, async (job, ct) =>
        {
            try
            {
                await Scanner.ScanWorkspaceAsync(WorkspaceId, contextId, ct, progress =>
                    job.ReportProgress($"Refreshing {progress.Completed} of {progress.Total} repositories..."), includeLineStats: true);

                await InvokeAsync(async () =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    await LoadAsync();
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Git Changes refresh failed for workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => ToastService.ShowError("Refresh failed. See logs for details."));
                throw;
            }
        });
    }

    private void AbortScan()
    {
        _isScanAsked = false;
        JobService.GetJob(ScanJobKey)?.Abort();
    }

    /// <summary>
    /// Refresh was pressed in Activity while other work of this page ran. A scan that runs may have read a repository before
    /// it changed, so one more scan follows when the work ends. Only used on the dispatcher.
    /// </summary>
    private bool _isScanAsked;

    /// <summary>Called whenever a job changes, also after its end.</summary>
    private void StartAskedScan()
    {
        FollowScan();
        if (_isScanAsked && !_disposed && !IsLocalGitChangesWorkRunning)
        {
            _isScanAsked = false;
            if (!IsShownContextPaused && !_page.IsContextRemoved && WorkerBridge.IsWorkerConnected)
                StartScanJob("Refreshing repositories...");
        }

        RequestOwedCount();
    }

    private void SafeInvoke(Action callback)
    {
        if (_disposed)
        {
            return;
        }

        _ = InvokeAsync(() =>
        {
            if (!_disposed)
            {
                callback();
                StateHasChanged();
            }
        });
    }
}
