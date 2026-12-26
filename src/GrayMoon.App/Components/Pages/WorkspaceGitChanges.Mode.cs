using System.Text.Json;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// What the page shows: Working Changes, Branch Activity or the read-only review of a commit. The rules are those of
/// <see cref="ChangesPageMode"/>; here are its events and what follows from them. The body of Working Changes is rendered
/// only while it is shown; everything it needs to be the same again is state of the page.
/// </summary>
public sealed partial class WorkspaceGitChanges
{
    [Inject] private BranchActivityBridge ActivityBridge { get; set; } = default!;
    [Inject] private IHistoricalChangesReadService HistoricalChanges { get; set; } = default!;

    private const string FilterInputId = "git-changes-filter";

    private ChangesPageMode _mode = ChangesPageMode.For();

    /// <summary>The context <see cref="_mode"/> is about. Views get this one: <see cref="WorkspaceId"/> can already be that of the next.</summary>
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId)? _modeContext;

    /// <summary>The context that was, or is being, opened in <see cref="ActivityBridge"/>.</summary>
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId)? _openedContext;

    private bool _isBridgeOpen;

    /// <summary>What the browser remembers was read, or the person chose before it was.</summary>
    private bool _isIntentKnown;

    private IDisposable? _activitySubscription;
    private BranchActivityStatus? _activityStatus;
    private BranchActivityStatus? _latestActivityStatus; // of whatever context the bridge spoke last
    private BranchActivityView? _activityView;
    private bool _areHistoriesShown;
    private bool _historyCheckFailed;

    /// <summary>Nothing is known about the context but its working files: neither whether it is clean nor its history.</summary>
    private bool _hasActivityFailed;

    /// <summary>The removed context the page is leaving, or could not leave.</summary>
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId)? _leavingContext;

    /// <summary>A link with <c>?q=</c> came and its files were not shown yet.</summary>
    private bool _isFilterAskedFor;
    private string _activitySearch = string.Empty;
    private BranchActivitySearch? _activityMatches;

    private HistoricalMoment? _moment;
    private HistoricalComparison _comparison;
    private HistoricalFileKey? _momentFile;
    private HistoricalSummary? _momentSummary;
    private HistoricalChangesView? _historicalView;
    private string _historicalFilter = string.Empty;
    private bool _isMomentGone;
    private bool _isMomentOpening;

    private bool _wasWorkingShown;
    private bool _hasViewChanged;

    /// <summary>
    /// False for the moment after the page opened in which it is not known yet which view belongs to the context, so that it
    /// does not show one and jump to the other. Uncommitted changes settle it at once.
    /// </summary>
    private bool IsViewKnown => _mode.IsHistorical
        || (_isIntentKnown && (_mode.Intent != ChangesPageIntent.Auto || _activityStatus is not null || _hasActivityFailed || ChangedRepositoryCount > 0));

    private bool IsWorkingShown => IsViewKnown && _mode.View == ChangesPageView.Working;

    /// <summary>The map stays, out of sight, while one of its moments is reviewed: the way back is to the same place.</summary>
    private bool IsMapKept => IsViewKnown && _mode.View != ChangesPageView.Working;

    private bool IsActivityShown => IsViewKnown && _mode.View == ChangesPageView.Activity;

    /// <summary>"No changes", or the scan that looks for some. It has its own progress and Abort.</summary>
    private bool IsEmptyBodyShown => IsWorkingShown && _view != null && ChangedRepositoryCount == 0;

    private string SearchText => _mode.View switch
    {
        ChangesPageView.Activity => _activitySearch,
        ChangesPageView.Historical => _historicalFilter,
        _ => _filterQuery,
    };

    private void OnSearchTextChanged(string value)
    {
        switch (_mode.View)
        {
            case ChangesPageView.Activity:
                _activitySearch = value;
                if (value.Length > 0)
                    UseMap();
                break;
            case ChangesPageView.Historical:
                _historicalFilter = value;
                break;
            default:
                OnFilterChanged(value);
                break;
        }
    }

    private async Task OnSearchKeyDownAsync(KeyboardEventArgs e)
    {
        if (_mode.View != ChangesPageView.Activity || _activityView is not { } map)
            return;
        if (e.Key == "Escape")
            _activitySearch = string.Empty;
        else if (e.Key == "Enter")
            await (e.ShiftKey ? map.ShowPreviousResultAsync() : map.ShowNextResultAsync());
    }

    /// <summary>The map says it also while it ends, and that can be with the page.</summary>
    private void OnActivityMatchesChanged(BranchActivitySearch? matches)
    {
        if (!_disposed)
            _activityMatches = matches;
    }

    private async Task FocusSearchAsync()
    {
        try
        {
            await Js.InvokeVoidAsync("focusElement", FilterInputId);
        }
        catch (Exception ex) when (ex is JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
        }
        catch (JSException ex)
        {
            Logger.LogWarning(ex, "The search box could not be focused");
            ToastService.ShowWarning("The search box could not be reached. Click it to search.");
        }
    }

    // ---- the context

    /// <summary>
    /// The page shows this context from now on. Called wherever <see cref="_selectedContextId"/> is set, in the same turn, so
    /// that nothing of the context before is shown or can be answered for this one.
    /// </summary>
    private void SelectModeContext(WorkspaceFeatureContextId contextId)
    {
        var context = (WorkspaceId, contextId);
        if (_modeContext == context)
            return;

        _modeContext = context;
        _mode = _mode.SwitchContext();
        CloseQuestions();
        ForgetDiff();
        ResetMarkdownLinkState(keepHistory: false);
        _openedContext = null;
        _isBridgeOpen = _isIntentKnown = false;
        _activityStatus = null;
        _historyCheckFailed = _hasActivityFailed = false;
        _activitySearch = string.Empty;
        _activityMatches = null;
        CloseMoment();
        ActivityBridge.HideActivity();
        _areHistoriesShown = false;
    }

    /// <summary>
    /// Runs after a render: never while prerendering, and after a page that this one replaced was disposed. That page closed
    /// the bridge, which both use.
    /// </summary>
    private async Task OpenActivityAsync()
    {
        if (_disposed || _modeContext is not { } context || _openedContext == context)
            return;

        _openedContext = context;
        _activitySubscription ??= ActivityBridge.Subscribe(InvokeAsync, OnActivityUpdateAsync);
        try
        {
            var remembered = await ReadRememberedAsync(context.WorkspaceId, context.ContextId);
            if (_disposed || _openedContext != context)
                return;

            if (!_isIntentKnown)
            {
                _isIntentKnown = true;
                if (remembered.Intent != ChangesPageIntent.Auto)
                    _mode = _mode.SwitchContext(remembered.Intent, _mode.Changes);
            }

            ActivityBridge.Open(context.WorkspaceId, context.ContextId);
            _isBridgeOpen = true;
            ActivityBridge.SetLastSeen(context.ContextId, remembered.LastSeen);
            // Away and back before the bridge followed: it has nothing new to say about a context that it never left.
            if (_activityStatus is null && _latestActivityStatus is { } latest && IsOf(context, latest))
                TakeActivityStatus(latest);
        }
        catch (Exception ex)
        {
            // After a render an exception ends the circuit. The working files do not need the history, so they stay.
            Logger.LogError(ex, "The history of context {ContextId} could not be opened. WorkspaceId={WorkspaceId}", context.ContextId.Value, context.WorkspaceId);
            if (_disposed || _openedContext != context)
                return;
            _hasActivityFailed = _isIntentKnown = true;
        }

        StateHasChanged();
    }

    private Task RetryActivityAsync()
    {
        // The bridge may have opened halfway, and would take a second Open for the same.
        ActivityBridge.Close();
        _hasActivityFailed = _isBridgeOpen = _areHistoriesShown = false;
        _openedContext = null;
        return OpenActivityAsync();
    }

    private static bool IsOf((int WorkspaceId, WorkspaceFeatureContextId ContextId) context, BranchActivityStatus status) =>
        status.WorkspaceId == context.WorkspaceId && status.ContextId == context.ContextId.Value;

    private Task OnActivityUpdateAsync(BranchActivityUpdate update)
    {
        if (_disposed)
            return Task.CompletedTask;

        _latestActivityStatus = update.Status;
        if (_modeContext is not { } context || !IsOf(context, update.Status))
            return Task.CompletedTask;

        TakeActivityStatus(update.Status);
        if (update.HistoryChanged && _moment is { } moment)
            _ = CheckMomentAsync(moment);
        StateHasChanged();
        return Task.CompletedTask;
    }

    private void TakeActivityStatus(BranchActivityStatus status)
    {
        FollowChanges(status);
        _activityStatus = status;
        if (status.Monitoring != BranchActivityMonitoring.ContextRemoved || _mode.IsContextRemoved)
            return;

        SetMode(_mode.RemoveContext());
        CloseQuestions();
        LeaveRemovedContext();
    }

    /// <summary>
    /// Auto follows the changes for as long as the page is open, but it takes nothing away: while a question is open or
    /// something this page started still runs, the view stays, and the next render after that catches up.
    /// </summary>
    private void FollowChanges(BranchActivityStatus status)
    {
        var next = _mode.SetChanges(status.Changes);
        if (next != _mode && (next.View == _mode.View || !(IsQuestionOpen || IsOwnWorkRunning)))
            SetMode(next);
    }

    /// <summary>After every render: what waited for a question or for work that has ended.</summary>
    private void CatchUp()
    {
        if (_disposed)
            return;

        var before = _mode;
        if (_activityStatus is { } status)
            FollowChanges(status);
        LeaveRemovedContext();
        if (_mode != before)
            StateHasChanged();
    }

    /// <summary>
    /// The Feature is gone. Who reads its history stays there and leaves with one of the two exits. As in the selector, no
    /// other context is shown while something of the page runs; the end of that is a render, and it goes on then.
    /// </summary>
    private void LeaveRemovedContext()
    {
        if (!_mode.MustSwitchContext || IsOwnWorkRunning || _modeContext is not { } context || _leavingContext == context)
            return;

        _leavingContext = context;
        _ = SelectWorkspaceAfterRemovalAsync(context.WorkspaceId, context.ContextId);
    }

    private async Task SelectWorkspaceAfterRemovalAsync(int workspaceId, WorkspaceFeatureContextId removed)
    {
        try
        {
            var workspace = await ContextNavigation.ResolveSelectionAsync(workspaceId, removed);
            if (_disposed || _modeContext != (workspaceId, removed) || workspace.ContextId == removed)
                return;
            if (IsOwnWorkRunning)
            {
                _leavingContext = null;
                return;
            }

            await OnSelectedContextChangedAsync(workspace.ContextId);
            NavigationManager.NavigateTo(FeatureRemovalDeparture.WorkspacePath(NavigationManager.Uri), replace: true);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The Workspace could not be shown after context {ContextId} was removed. WorkspaceId={WorkspaceId}", removed.Value, workspaceId);
            if (!_disposed)
                ToastService.ShowError("This Feature was removed. Select another one.");
        }
    }

    // ---- the view

    private void SetMode(ChangesPageMode next)
    {
        var before = _mode.View;
        _hasViewChanged |= IsViewKnown && next.View != before;
        _mode = next;
        if (next.View == before)
            return;

        CloseQuestions();
        if (before == ChangesPageView.Historical)
            CloseMoment();
    }

    /// <summary>What a dialog asks is about what the page showed when it opened. <see cref="ChangesPageMode.MayConfirm"/> refuses an answer that was on its way.</summary>
    private void CloseQuestions()
    {
        if (_confirmModal.IsVisible)
            CloseConfirmModal();
        if (_defaultBranchWarningModal.IsVisible)
            CloseDefaultBranchWarningModal();
    }

    private void CloseMoment()
    {
        _moment = null;
        _momentFile = null;
        _momentSummary = null;
        _isMomentGone = false;
        _historicalFilter = string.Empty;
    }

    /// <summary>What follows from the view that was just rendered. Runs after every render and does nothing while the view is the same.</summary>
    private async Task FollowShownViewAsync()
    {
        if (_disposed)
            return;

        if (_isBridgeOpen && _areHistoriesShown != IsMapKept)
        {
            _areHistoriesShown = IsMapKept;
            if (_areHistoriesShown)
                _ = CheckHistoriesAsync();
            else
                ActivityBridge.HideActivity();
        }

        if (_wasWorkingShown == IsWorkingShown)
            return;

        _wasWorkingShown = IsWorkingShown;
        await SyncDiffReviewEscListenerAsync();
        if (IsWorkingShown)
            await RestoreWorkingBodyAsync();
    }

    /// <summary>
    /// The body of Working Changes has new elements: the viewers get the file that was open, and the tree scrolls to it. The
    /// rest of it is rendered from the state of the page.
    /// </summary>
    private async Task RestoreWorkingBodyAsync()
    {
        if (IsDiffOwed || _selectedRow is not { Kind: GrayMoon.App.Services.GitChanges.GitChangesTreeRowKind.File })
            return;

        _scrollSelectionIntoViewPending = true;
        _scrollSelectionAttempts = 0;
        if (_linkedDocument is not null)
        {
            await PushLinkedDocumentAsync(heading: null);
            return;
        }

        if (_selectedDiff is not { } diff || !RendersInMonaco(diff.State))
            return;

        if (_diffViewerRef is { } viewer)
            await viewer.SetDiffAsync(diff);
        if (ReferenceEquals(diff, _selectedDiff) && IsMarkdownFile && _mdSurface == MdSurface.Preview)
            await PushMarkdownPreviewAsync();
    }

    private async Task CheckHistoriesAsync()
    {
        var context = _modeContext;
        _historyCheckFailed = false;
        try
        {
            await ActivityBridge.ShowActivityAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The histories could not be checked. WorkspaceId={WorkspaceId}", WorkspaceId);
            if (_disposed || _modeContext != context)
                return;
            _historyCheckFailed = true;
            StateHasChanged();
        }
    }

    private void UseMap() => SetMode(_mode.UseMap());

    private Task ToggleModeAsync()
    {
        _isIntentKnown = true;
        // What Auto waits for can be the view the person asks for.
        var followed = _activityStatus is { } status ? _mode.SetChanges(status.Changes) : _mode;
        SetMode(followed.View != _mode.View ? followed.UseMap() : _mode.Toggle());
        return RememberIntentAsync();
    }

    /// <summary>
    /// A link with a filter is about the working files, whatever the context showed last. Only for this visit: what the
    /// browser remembers is what the person chose.
    /// </summary>
    private void ShowFilesOfTheLink()
    {
        if (!_isFilterAskedFor || _modeContext?.WorkspaceId != WorkspaceId || _mode.IsContextRemoved)
            return;

        _isFilterAskedFor = false;
        _isIntentKnown = true;
        SetMode(_mode.SwitchContext(ChangesPageIntent.ExplicitWorking, _mode.Changes));
        CloseQuestions();
    }

    /// <summary>
    /// The Refresh button. The status scan is the same in every view; the histories are checked too while they are in view, and
    /// they do not wait for a scan that runs already. Another scan follows that one (<see cref="StartAskedScan"/>).
    /// </summary>
    private async Task RefreshAsync()
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        if (_mode.IsContextRemoved)
        {
            ToastService.Show("This Feature was removed. There is nothing left to refresh.");
            return;
        }

        var map = IsActivityShown && !IsShownContextPaused ? _activityView : null;
        if (map is not null && IsLocalGitChangesWorkRunning)
            _isScanAsked = true;
        else
            ManualRefreshAsync();
        if (map is not null)
            await map.RefreshAsync();
    }

    private Task GoToNextChangeAsync() =>
        _mode.IsHistorical ? _historicalView?.GoToNextChangeAsync() ?? Task.CompletedTask : NavigateNextChangeAsync();

    private Task GoToPreviousChangeAsync() =>
        _mode.IsHistorical ? _historicalView?.GoToPreviousChangeAsync() ?? Task.CompletedTask : NavigatePreviousChangeAsync();

    // ---- the review of a moment

    private async Task ReviewMomentAsync(BranchActivityReview review)
    {
        if (_mode.View != ChangesPageView.Activity || _isMomentOpening || _modeContext is not { } context)
            return;

        _isMomentOpening = true;
        try
        {
            var answer = review is { Generation: { } generation, StepIndex: { } step }
                ? await HistoricalChanges.OpenStepAsync(context.WorkspaceId, context.ContextId, generation, step)
                : await HistoricalChanges.OpenSideCommitAsync(context.WorkspaceId, context.ContextId, review.RepositoryId, review.Sha);
            if (_disposed || _modeContext != context || _mode.View != ChangesPageView.Activity)
                return;

            if (answer is not { Outcome: HistoricalOutcome.Ok, Value: { } moment })
            {
                SayWhyNotReviewed(answer);
                return;
            }

            _comparison = review.Comparison == BranchComparison ? HistoricalComparison.BranchToHere : HistoricalComparison.ThisCommit;
            SetMode(_mode.ReviewMoment());
            _moment = moment;
            _momentFile = review.Path is { } path ? new HistoricalFileKey(review.RepositoryId, path) : null;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A moment could not be opened. WorkspaceId={WorkspaceId}, ContextId={ContextId}", context.WorkspaceId, context.ContextId.Value);
            if (!_disposed)
                ToastService.ShowError("The moment could not be opened. See logs for details.");
        }
        finally
        {
            _isMomentOpening = false;
        }
    }

    private void SayWhyNotReviewed(HistoricalAnswer<HistoricalMoment> answer)
    {
        // The Worker card says it, but only while the Worker is away, and a toast with the same words is never shown.
        var wasWorkerAway = answer.Outcome == HistoricalOutcome.WorkerUnavailable || MessageText.IsWorkerUnavailable(answer.Error);
        if (wasWorkerAway && WorkerNotice.RefuseIfUnavailable())
            return;
        ToastService.ShowWarning(answer.Outcome switch
        {
            _ when wasWorkerAway => "The commit could not be read a moment ago. Try again.",
            HistoricalOutcome.GenerationGone => "The history changed a moment ago. Try again when the map has it.",
            HistoricalOutcome.NotFound or HistoricalOutcome.CommitGone => "This commit is no longer in the history of the branch.",
            _ => answer.Error ?? "The moment could not be opened.",
        });
    }

    /// <summary>The history changed while a moment is reviewed. The review stays; the person decides when to leave it.</summary>
    private async Task CheckMomentAsync(HistoricalMoment moment)
    {
        try
        {
            var isGone = !await HistoricalChanges.IsOnBranchAsync(moment);
            if (_disposed || !ReferenceEquals(_moment, moment))
                return;
            _isMomentGone = isGone;
            StateHasChanged();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "It could not be checked whether a reviewed commit is still on the branch. WorkspaceId={WorkspaceId}", moment.WorkspaceId);
        }
    }

    private Task BackToActivityAsync() => LeaveMomentAsync(_mode.BackToActivity());

    private Task ShowWorkingChangesAsync() => LeaveMomentAsync(_mode.ToWorkingChanges());

    private Task LeaveMomentAsync(ChangesPageMode next)
    {
        SetMode(next);
        _leavingContext = null;
        var remembering = RememberIntentAsync();
        LeaveRemovedContext();
        return remembering;
    }

    private void OnMomentSummaryChanged(HistoricalSummary? summary)
    {
        if (_moment is not null)
            _momentSummary = summary;
    }

    private Task ChangeComparisonAsync(HistoricalComparison comparison)
    {
        _comparison = comparison;
        return RememberAsync(null, comparison == HistoricalComparison.BranchToHere ? BranchComparison : "commit");
    }

    // ---- what the browser remembers (activity-state.js)

    private const string BranchComparison = "branch";

    private sealed record RememberedMode(ChangesPageIntent Intent, IReadOnlyList<BranchActivityLastSeen> LastSeen)
    {
        public static readonly RememberedMode Nothing = new(ChangesPageIntent.Auto, []);
    }

    private sealed record RememberedJson(string? Intent, List<BranchActivityLastSeen>? LastSeen);

    private async Task<RememberedMode> ReadRememberedAsync(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        try
        {
            var json = await Js.InvokeAsync<RememberedJson?>("grayMoonActivity.host.remembered", workspaceId, contextId.Value);
            return new RememberedMode(Enum.TryParse<ChangesPageIntent>(json?.Intent, out var intent) ? intent : ChangesPageIntent.Auto, json?.LastSeen ?? []);
        }
        catch (Exception ex) when (ex is JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            return RememberedMode.Nothing;
        }
        catch (Exception ex) when (ex is JSException or JsonException)
        {
            Logger.LogWarning(ex, "What the browser remembers of context {ContextId} could not be read", contextId.Value);
            return RememberedMode.Nothing;
        }
    }

    private Task RememberIntentAsync() => RememberAsync(_mode.Intent, null);

    private async Task RememberAsync(ChangesPageIntent? intent, string? comparison)
    {
        if (_disposed || _modeContext is not { } context)
            return;

        try
        {
            await Js.InvokeAsync<bool>("grayMoonActivity.host.remember", context.WorkspaceId, context.ContextId.Value, new { intent = intent?.ToString(), comparison });
        }
        catch (Exception ex) when (ex is JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
        }
        catch (JSException ex)
        {
            Logger.LogWarning(ex, "The view of context {ContextId} could not be remembered", context.ContextId.Value);
        }
    }
}
