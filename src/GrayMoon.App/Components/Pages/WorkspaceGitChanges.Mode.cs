using System.Text.Json;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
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
    [Inject] private IUncommittedChangesReadService UncommittedChanges { get; set; } = default!;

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
    private BranchActivityTimeline? _timeline;
    private BranchActivityTimelineState _timelineState = BranchActivityTimelineState.Initial;
    private bool _areHistoriesShown;

    /// <summary>Nothing is known about the context but its working files. The view says it in the place of the map, and its panel has the files.</summary>
    private bool _hasActivityFailed;

    /// <summary>What the browser remembers of the map, for the panel before the map is open. Null until it was read, and then there is no view. It is read again for each map: the last one changed it.</summary>
    private BranchActivityRemembered? _remembered;

    /// <summary>The context whose record is being read for <see cref="_remembered"/>. Another one does not wait for it.</summary>
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId)? _recordAskedFor;

    /// <summary>The removed context the page is leaving, or could not leave.</summary>
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId)? _leavingContext;

    /// <summary>A link with <c>?q=</c> came and its files were not shown yet.</summary>
    private bool _isFilterAskedFor;
    private bool _areRemovedContextsForgotten;
    private string _activitySearch = string.Empty;
    private BranchActivitySearch? _activityMatches;
    private BranchActivityFileSteps _activityFileSteps;

    private HistoricalMoment? _moment;
    private HistoricalComparison _comparison;
    private HistoricalFileKey? _momentFile;
    private string? _momentFileSha;
    private IReadOnlyCollection<string>? _momentClosed;
    private HistoricalSummary? _momentSummary;
    private HistoricalChangesView? _historicalView;
    private string _historicalFilter = string.Empty;
    private bool _isMomentGone;

    /// <summary>The read of a moment that is on its way. It belongs to the shown context and view: after a change of one nothing waits for it, and what it finds is neither used nor said.</summary>
    private object? _momentOpening;

    private bool _wasWorkingShown;
    private bool _wasReviewShown;
    private bool _wasMapExpanded;
    private bool _isMapExpanded;
    private bool _hasViewChanged;

    /// <summary>
    /// False for the moment after the page opened in which it is not known yet what the person chose for the context, so that it
    /// does not show one view and jump to the other.
    /// </summary>
    private bool IsViewKnown => _mode.IsHistorical || _isIntentKnown;

    private bool IsWorkingShown => IsViewKnown && _mode.View == ChangesPageView.Working;

    /// <summary>The map stays, out of sight, while one of its moments is reviewed: the way back is to the same place.</summary>
    private bool IsMapKept => IsViewKnown && _mode.View != ChangesPageView.Working;

    private bool IsActivityShown => IsViewKnown && _mode.View == ChangesPageView.Activity;

    /// <summary>The map has the whole page, as a document can have on the Documents page. As there, it is so again after another view or context.</summary>
    private bool IsMapExpanded => _isMapExpanded && IsActivityShown && !_hasActivityFailed;

    /// <summary>What is known in the place of the files, or the scan that looks for some. It has its own progress and Abort.</summary>
    private bool IsEmptyBodyShown => IsWorkingShown && _view != null && ChangedRepositoryCount == 0;

    /// <summary>For the empty body: the map has a commit to show. Also while the folders are created or removed, as the Activity button works then too.</summary>
    private bool HasCommitsToShow => !_hasActivityFailed && _activityStatus is { HasCommits: true };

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
                SearchMap(value);
                break;
            case ChangesPageView.Historical:
                _historicalFilter = value;
                RememberReview(r => r with { Search = value });
                break;
            default:
                Remember(v => v with { ListSearch = value });
                OnFilterChanged(value);
                break;
        }
    }

    private void SearchMap(string text)
    {
        _activitySearch = text;
        ApplyTreeFilter();
        Remember(v => v with { MapSearch = text });
    }

    /// <summary>The controls of this map, when they are in the page.</summary>
    private ElementReference? TimelineElementOf(int mapNumber) => _timelineState.MapNumber == mapNumber ? _timeline?.Element : null;

    private void OnTimelineChanged(BranchActivityTimelineState state) => _timelineState = state;

    /// <summary>A press in the timeline, by the name of the command in <c>activity-host.js</c>.</summary>
    private Task RunOnMapAsync(string command, params object?[] arguments) => _activityView?.RunAsync(command, arguments) ?? Task.CompletedTask;

    /// <summary>The map that is there. After the history could not be opened the field still has the one before.</summary>
    private BranchActivityView? OpenMap => IsActivityShown && !_hasActivityFailed && _remembered is not null ? _activityView : null;

    private async Task OnSearchKeyDownAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Escape" && SearchText.Length > 0)
            OnSearchTextChanged(string.Empty);
        else if (e.Key == "Enter" && OpenMap is { } map)
            await (e.ShiftKey ? map.ShowPreviousResultAsync() : map.ShowNextResultAsync());
    }

    /// <summary>The map says it also while it ends, and that can be with the page.</summary>
    private void OnActivityMatchesChanged(BranchActivitySearch? matches)
    {
        if (!_disposed)
            _activityMatches = matches;
    }

    private void OnActivityFileStepsChanged(BranchActivityFileSteps steps)
    {
        if (!_disposed)
            _activityFileSteps = steps;
    }

    private async Task FocusSearchAsync()
    {
        if (IsMapExpanded)
        {
            _isMapExpanded = false; // the box is in the header
            StateHasChanged();
        }

        if (!await FocusAsync(FilterInputId))
            ToastService.ShowWarning("The search box could not be reached. Click it to search.");
    }

    /// <summary>False when the browser is there and could not do it.</summary>
    private async Task<bool> FocusAsync(string id)
    {
        try
        {
            await Js.InvokeVoidAsync("focusElement", id);
        }
        catch (Exception ex) when (ex is JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
        }
        catch (JSException ex)
        {
            Logger.LogWarning(ex, "{Element} could not be focused", id);
            return false;
        }

        return true;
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
        _outlineRow = _rowOnItsWay = null;
        _fileToShow = null;
        _remembered = null;
        _isRestoreOwed = false;
        _mode = _mode.SwitchContext();
        CloseQuestions();
        ForgetDiff();
        ResetMarkdownLinkState(keepHistory: false);
        _openedContext = null;
        _isBridgeOpen = _isIntentKnown = false;
        _activityStatus = null;
        _now = null;
        _hasActivityFailed = false;
        TakeRememberedSearches();
        _activityMatches = null;
        _activityFileSteps = default;
        CloseMoment();
        _momentOpening = null;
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

            // Nothing is shown until the review that was open is there again, or is known to be gone.
            WorkspaceGitChangesSelectionMemory.Review? review = null;
            if (!_isIntentKnown)
            {
                ChangeMode(_mode.SwitchContext(remembered.Intent));
                review = _mode.View == ChangesPageView.Activity ? SelectionMemory.Of(context.WorkspaceId, context.ContextId).Review : null;
                _isIntentKnown = review is null;
            }

            _remembered = _mode.View == ChangesPageView.Working ? null : remembered.Map;
            ActivityBridge.Open(context.WorkspaceId, context.ContextId);
            _isBridgeOpen = true;
            _hasActivityFailed = false;
            ActivityBridge.SetLastSeen(context.ContextId, remembered.LastSeen);
            // Away and back before the bridge followed: it has nothing new to say about a context that it never left.
            if (_activityStatus is null && _latestActivityStatus is { } latest && IsOf(context, latest))
                TakeActivityStatus(latest);
            if (review is not null)
                await ReopenReviewAsync(context, review);
        }
        catch (Exception ex)
        {
            // After a render an exception ends the circuit. The working files do not need the history, so they stay.
            Logger.LogError(ex, "The history of context {ContextId} could not be opened. WorkspaceId={WorkspaceId}", context.ContextId.Value, context.WorkspaceId);
            if (_disposed || _openedContext != context)
                return;
            // It may have opened halfway: it would tell what it reads now, and never correct it.
            ActivityBridge.Close();
            _isBridgeOpen = _areHistoriesShown = false;
            _activityStatus = _latestActivityStatus = null;
            _now = null;
            _hasActivityFailed = _isIntentKnown = true;
            if (_mode.View != ChangesPageView.Working)
                _remembered ??= BranchActivityRemembered.Nothing;
        }

        StateHasChanged();
    }

    private async Task RetryActivityAsync()
    {
        _openedContext = null;
        await OpenActivityAsync();
        // The button that was pressed is gone. When it failed again there is a new one.
        if (!_disposed)
            await FocusAsync(_hasActivityFailed ? BranchActivityView.RetryHistoryId : FilterInputId);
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
        if (update.HistoryChanged && _moment is { IsUncommitted: false } moment)
            _ = CheckMomentAsync(moment);
        StateHasChanged();
        return Task.CompletedTask;
    }

    private void TakeActivityStatus(BranchActivityStatus status)
    {
        _activityStatus = status;
        if (status.Monitoring != BranchActivityMonitoring.ContextRemoved || _mode.IsContextRemoved)
            return;

        SetMode(_mode.RemoveContext());
        CloseQuestions();
        LeaveRemovedContext();
    }

    /// <summary>
    /// The Feature is gone. Who reads its history stays there and leaves with one of the two exits. As in the selector, no
    /// other context is shown while something of the page runs; the end of that is a render, and this is called after every one.
    /// </summary>
    private void LeaveRemovedContext()
    {
        if (_disposed || !_mode.MustSwitchContext || IsOwnWorkRunning || _modeContext is not { } context || _leavingContext == context)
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

    /// <param name="asked">The file whose icon leads to the map.</param>
    private void SetMode(ChangesPageMode next, GitChangesTreeRow? asked = null)
    {
        var before = _mode.View;
        _hasViewChanged |= IsViewKnown && next.View != before;
        if (next.View == before)
        {
            ChangeMode(next);
            return;
        }

        // Asked before anything of the view that is left is gone.
        var fileToShow = next.View == ChangesPageView.Activity ? FileForTheMap(asked) : null;
        if (before == ChangesPageView.Historical)
            TakeFoldersOfReview();
        ChangeMode(next);
        _fileToShow = fileToShow;
        _momentOpening = null;
        CloseQuestions();
        if (before == ChangesPageView.Historical)
            CloseMoment();
    }

    /// <summary>The list and the map show the same tree, each with its own search.</summary>
    private void ChangeMode(ChangesPageMode next)
    {
        var filter = TreeFilter;
        if (next.View != ChangesPageView.Activity)
        {
            _fileToShow = null;
            _rowOnItsWay = null;
        }

        if (next.View == ChangesPageView.Working)
            _remembered = null;
        _mode = next;
        if (TreeFilter != filter)
            ApplyTreeFilter();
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
        _momentClosed = null;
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

        if (IsMapKept && _remembered is null && _recordAskedFor != _modeContext && (_isBridgeOpen || _hasActivityFailed))
            _ = ReadRecordAsync();

        // "Commits" has to know whether there are some, also where Activity was never opened.
        if (_isBridgeOpen && IsEmptyBodyShown && !IsScanRunning && _modeContext is { } context)
            ActivityBridge.ReadMissingHistories(context.ContextId);

        var isOtherBody = _wasWorkingShown != IsWorkingShown;
        if (!isOtherBody && _wasReviewShown == _mode.IsHistorical && _wasMapExpanded == IsMapExpanded)
            return;

        _wasWorkingShown = IsWorkingShown;
        _wasReviewShown = _mode.IsHistorical;
        _wasMapExpanded = IsMapExpanded;
        await SyncDiffReviewEscListenerAsync();
        if (isOtherBody && IsWorkingShown)
            await RestoreWorkingBodyAsync();
    }

    /// <summary>
    /// The body of Working Changes has new elements: the viewers get the file that was open, and the tree scrolls to it. The
    /// rest of it is rendered from the state of the page.
    /// </summary>
    private async Task RestoreWorkingBodyAsync()
    {
        if (_isRestoreOwed)
        {
            _isRestoreOwed = false;
            _ = RestoreOwedSelectionAsync();
            return;
        }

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

    /// <summary>The file that the search of the map left out. Its diff is read and its row is scrolled to as after a load, see <see cref="CompletePendingPaintAsync"/>.</summary>
    private async Task RestoreOwedSelectionAsync()
    {
        var generation = _loadGeneration;
        // The render that asked for this ends first: the viewer is made in the next one, and has to be there before the diff.
        await Task.Yield();
        if (generation != _loadGeneration)
            return; // that load restores it itself
        if (await TryPrepareRestoredSelectionAsync(generation))
            StateHasChanged();
    }

    /// <summary>Whether the last check failed is in the status of the bridge, which knows about every check: this one, Refresh and the renewal.</summary>
    private async Task CheckHistoriesAsync()
    {
        try
        {
            await ActivityBridge.ShowActivityAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The histories could not be checked. WorkspaceId={WorkspaceId}", WorkspaceId);
        }
    }

    private Task ToggleModeAsync(GitChangesTreeRow? asked = null)
    {
        _isIntentKnown = true;
        SetMode(_mode.Toggle(), asked);
        return RememberIntentAsync();
    }

    /// <summary>"Commits" in the empty body: the Activity button of the header, but the second click of a double click does not lead back.</summary>
    private async Task ShowCommitsAsync()
    {
        if (!IsWorkingShown)
            return;

        await ToggleModeAsync();
        // The button that was pressed is gone. This one stays, and leads back.
        if (!_disposed)
            await FocusAsync(GitChangesModeToggle.ButtonId);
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
        SetMode(_mode.SwitchContext(ChangesPageIntent.ExplicitWorking));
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

        // Without a map the files can still be scanned: the button in the message tries the history again.
        var map = IsShownContextPaused ? null : OpenMap;
        if (map is not null && IsLocalGitChangesWorkRunning)
            _isScanAsked = true;
        else
            ManualRefreshAsync();
        if (map is not null)
            await map.RefreshAsync();
    }

    private Task GoToNextChangeAsync() =>
        IsActivityShown ? _activityView?.StepFileAsync(1) ?? Task.CompletedTask
        : _mode.IsHistorical ? _historicalView?.GoToNextChangeAsync() ?? Task.CompletedTask : NavigateNextChangeAsync();

    private Task GoToPreviousChangeAsync() =>
        IsActivityShown ? _activityView?.StepFileAsync(-1) ?? Task.CompletedTask
        : _mode.IsHistorical ? _historicalView?.GoToPreviousChangeAsync() ?? Task.CompletedTask : NavigatePreviousChangeAsync();

    // ---- the review of a moment

    private async Task ReviewMomentAsync(BranchActivityReview review)
    {
        if (_mode.View != ChangesPageView.Activity || _momentOpening is not null || _modeContext is not { } context)
            return;

        var opening = _momentOpening = new object();
        try
        {
            var answer = review.IsUncommitted
                ? await UncommittedChanges.OpenAsync(context.WorkspaceId, context.ContextId, review.RepositoryId)
                : review is { Generation: { } generation, StepIndex: { } step }
                ? await HistoricalChanges.OpenStepAsync(context.WorkspaceId, context.ContextId, generation, step)
                : await HistoricalChanges.OpenSideCommitAsync(context.WorkspaceId, context.ContextId, review.RepositoryId, review.Sha);
            if (_disposed || _momentOpening != opening || _mode.View != ChangesPageView.Activity)
                return;

            if (answer is not { Outcome: HistoricalOutcome.Ok, Value: { } moment })
            {
                if (review.IsUncommitted)
                    ToastService.ShowWarning(answer.Error ?? "The files could not be opened.");
                else
                    SayWhyNotReviewed(answer);
                return;
            }

            _comparison = review.Comparison == BranchComparison ? HistoricalComparison.BranchToHere : HistoricalComparison.ThisCommit;
            SetMode(_mode.ReviewMoment());
            _moment = moment;
            _momentFile = review.Path is { } path ? new HistoricalFileKey(review.RepositoryId, path) : null;
            _momentFileSha = null;
            _momentClosed = (review.IsUncommitted ? ClosedInList(review.RepositoryId) : review.Closed)?.Select(f => NodeKeyOf(f.RepositoryId, isStagedSection: false, f.Path)).ToList();
            Remember(v => v with { Review = new(moment, _comparison, _momentFile?.RepositoryId, _momentFile?.Path) { ClosedFolders = _momentClosed, HasFoldersOfMap = review.Closed is not null } });
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A moment could not be opened. WorkspaceId={WorkspaceId}, ContextId={ContextId}", context.WorkspaceId, context.ContextId.Value);
            if (!_disposed && _momentOpening == opening)
                ToastService.ShowError("The moment could not be opened. See logs for details.");
        }
        finally
        {
            if (_momentOpening == opening)
                _momentOpening = null;
        }
    }

    /// <summary>
    /// The review the person left by going elsewhere is open again, as it was. When its commit is not on the branch any more the map opens, and that is said
    /// once. What the person chose meanwhile wins.
    /// </summary>
    private async Task ReopenReviewAsync((int WorkspaceId, WorkspaceFeatureContextId ContextId) context, WorkspaceGitChangesSelectionMemory.Review review)
    {
        var isThere = false;
        try
        {
            // The uncommitted files are read when they are shown; only their repository can be gone.
            isThere = review.Moment is { IsUncommitted: true, Commit.RepositoryId: var repositoryOf }
                ? (await UncommittedChanges.OpenAsync(context.WorkspaceId, context.ContextId, repositoryOf)).Outcome == HistoricalOutcome.Ok
                : await HistoricalChanges.IsOnBranchAsync(review.Moment);
            if (!isThere && IsStillWanted())
            {
                Remember(v => v with { Review = null });
                if (!review.Moment.IsUncommitted)
                    SayWhyNotReviewed(new(HistoricalOutcome.CommitGone));
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The review could not be opened again. WorkspaceId={WorkspaceId}, ContextId={ContextId}", context.WorkspaceId, context.ContextId.Value);
            if (IsStillWanted())
                ToastService.ShowError("The moment could not be opened. See logs for details.");
        }

        if (!IsStillWanted())
            return;
        _isIntentKnown = true;
        if (!isThere || _mode.IsContextRemoved)
            return;
        ChangeMode(_mode.ReviewMoment());
        _moment = review.Moment;
        _comparison = review.Comparison;
        _momentFile = review is { FileRepositoryId: { } repositoryId, FilePath: { } path } ? new HistoricalFileKey(repositoryId, path) : null;
        _momentFileSha = review.FileSha;
        _momentClosed = review.ClosedFolders;
        _historicalFilter = review.Search;

        bool IsStillWanted() => !_disposed && !_isIntentKnown && _modeContext == context;
    }

    /// <summary>From an uncommitted file to the commit that took it. The review goes on with the commit.</summary>
    private async Task ReviewCommitAsync(ReviewedCommit commit)
    {
        if (_momentOpening is not null || _moment is not { } reviewed)
            return;

        var opening = _momentOpening = new object();
        try
        {
            var answer = await HistoricalChanges.OpenCommitAsync(reviewed.WorkspaceId, reviewed.ContextId, commit.RepositoryId, commit.Sha);
            if (_disposed || _momentOpening != opening || !ReferenceEquals(_moment, reviewed))
                return;

            if (answer is not { Outcome: HistoricalOutcome.Ok, Value: { } moment })
            {
                SayWhyNotReviewed(answer);
                return;
            }

            _comparison = HistoricalComparison.ThisCommit;
            _moment = moment;
            _momentFile = new HistoricalFileKey(commit.RepositoryId, commit.Path);
            _momentFileSha = null;
            _momentClosed = null;
            Remember(v => v with { Review = new(moment, _comparison, commit.RepositoryId, commit.Path, Search: _historicalFilter) });
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A commit could not be opened. WorkspaceId={WorkspaceId}, ContextId={ContextId}", reviewed.WorkspaceId, reviewed.ContextId.Value);
            if (!_disposed && _momentOpening == opening)
                ToastService.ShowError("The commit could not be opened. See logs for details.");
        }
        finally
        {
            if (_momentOpening == opening)
                _momentOpening = null;
        }
    }

    /// <summary>Another text when the uncommitted files or the last commit of the repository can be others.</summary>
    private string? NewestOf(HistoricalMoment moment) =>
        moment.IsUncommitted && _activityStatus?.Repositories.FirstOrDefault(r => r.Id == moment.Commit.RepositoryId) is { } repository
            ? $"{repository.PendingState} {repository.PendingVersion} {repository.TipSha}"
            : null;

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

    /// <summary>The Activity button in a review. An uncommitted file is in the list too and is open there; for a commit the list is as the person left it.</summary>
    private Task ShowWorkingChangesAsync()
    {
        var file = _moment is { IsUncommitted: true } && !_mode.IsContextRemoved && FileOfReview is { } reviewed ? WorkingFileOf(reviewed.RepositoryId, reviewed.Path) : null;
        return file is null ? Leave() : OpenChangesAsync(file, Leave);

        Task Leave() => LeaveMomentAsync(_mode.ToWorkingChanges());
    }

    /// <summary>The component of the shown moment. The reference can still be that of the review before.</summary>
    private HistoricalChangesView? ShownReview => _historicalView is { } view && _moment is not null && ReferenceEquals(view.Moment, _moment) ? view : null;

    /// <summary>The selected file of the review, or the one that it opens with while its files are read.</summary>
    private HistoricalFileKey? FileOfReview => ShownReview?.SelectedFile
        ?? (RememberedReview is { FileRepositoryId: { } repositoryId, FilePath: { } path } ? new HistoricalFileKey(repositoryId, path) : null);

    private WorkspaceGitChangesSelectionMemory.Review? RememberedReview => _modeContext is { } context ? SelectionMemory.Of(context.WorkspaceId, context.ContextId).Review : null;

    private Task LeaveMomentAsync(ChangesPageMode next, GitChangesTreeRow? asked = null)
    {
        SetMode(next, asked);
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

    private void OnMomentFileChanged(HistoricalFileKey? file) => 
        RememberReview(r => r with { FileRepositoryId = file?.RepositoryId, FilePath = file?.Path, FileSha = null });

    private void OnMomentFileShaChanged(string? sha) => RememberReview(r => r with { FileSha = sha });

    private void OnMomentClosedChanged(IReadOnlyCollection<string> folders) => RememberReview(r => r with { ClosedFolders = folders });

    /// <summary>Of this review only: the map keeps its own choice.</summary>
    private void ChangeComparison(HistoricalComparison comparison)
    {
        _comparison = comparison;
        RememberReview(r => r with { Comparison = comparison });
    }

    // ---- what the tab remembers, until a reload

    private void Remember(Func<WorkspaceGitChangesSelectionMemory.Visit, WorkspaceGitChangesSelectionMemory.Visit> change)
    {
        if (!_disposed && _modeContext is { } context)
            SelectionMemory.Change(context.WorkspaceId, context.ContextId, change);
    }

    private void RememberReview(Func<WorkspaceGitChangesSelectionMemory.Review, WorkspaceGitChangesSelectionMemory.Review> change)
    {
        if (_moment is not null)
            Remember(v => v with { Review = v.Review is { } review ? change(review) : null });
    }

    /// <summary>
    /// Before the files of the context are read, so the list is drawn with its search at once. A link with <c>?q=</c> is newer. A context in which the person
    /// searched nothing shows the text of the one before; it is not stored as its own, so clearing it there is enough.
    /// </summary>
    private void TakeRememberedSearches()
    {
        var visit = _modeContext is { } context ? SelectionMemory.Of(context.WorkspaceId, context.ContextId) : new();
        _activitySearch = visit.MapSearch;
        if (!_isFilterAskedFor)
            _filterQuery = visit.ListSearch ?? _filterQuery;
    }

    /// <summary>What was remembered of Features and Workspaces that are not there any more. Once for each visit of the page, and the files are shown also when it fails.</summary>
    private async Task ForgetRemovedContextsAsync()
    {
        if (_areRemovedContextsForgotten)
            return;

        _areRemovedContextsForgotten = true;
        var remembered = SelectionMemory.Contexts;
        if (remembered.Count == 0)
            return;

        try
        {
            var ids = remembered.Select(c => c.ContextId.Value).ToList();
            await using var db = await DbContextFactory.CreateDbContextAsync();
            var present = await db.WorkspaceFeatureContexts.Where(c => ids.Contains(c.WorkspaceFeatureContextId)).Select(c => c.WorkspaceFeatureContextId).ToListAsync();
            foreach (var gone in remembered.Where(c => !present.Contains(c.ContextId.Value)))
                SelectionMemory.Forget(gone.WorkspaceId, gone.ContextId);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What is remembered of removed Features and Workspaces could not be forgotten");
        }
    }

    // ---- what the browser remembers (activity-state.js)

    private const string BranchComparison = "branch";

    private sealed record RememberedMode(ChangesPageIntent Intent, IReadOnlyList<BranchActivityLastSeen> LastSeen, BranchActivityRemembered Map)
    {
        public static readonly RememberedMode Nothing = new(ChangesPageIntent.Auto, [], BranchActivityRemembered.Nothing);
    }

    private sealed record RememberedJson(
        string? Intent, List<BranchActivityLastSeen>? LastSeen, bool IsNow = true, BranchActivityPlace? Selected = null, bool InspectorOpen = true, bool ShowsOutline = false, bool ListsCommits = false);

    /// <summary>For a map that opens after the list was shown.</summary>
    private async Task ReadRecordAsync()
    {
        if (_modeContext is not { } context)
            return;

        _recordAskedFor = context;
        var record = BranchActivityRemembered.Nothing;
        try
        {
            record = (await ReadRememberedAsync(context.WorkspaceId, context.ContextId)).Map;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What the browser remembers of the map of context {ContextId} could not be read", context.ContextId.Value);
        }

        if (_recordAskedFor == context)
            _recordAskedFor = null;
        if (_disposed || _modeContext != context || !IsMapKept)
            return;
        _remembered ??= record;
        StateHasChanged();
    }

    private async Task<RememberedMode> ReadRememberedAsync(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        try
        {
            var json = await Js.InvokeAsync<RememberedJson?>("grayMoonActivity.host.remembered", workspaceId, contextId.Value);
            return new RememberedMode(Enum.TryParse<ChangesPageIntent>(json?.Intent, out var intent) ? intent : ChangesPageIntent.Auto, json?.LastSeen ?? [],
                json is null ? BranchActivityRemembered.Nothing : new(json.IsNow, json.Selected, json.InspectorOpen, json.ShowsOutline, json.ListsCommits));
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

    /// <summary>The person chose a view, so a review that was open is not any more.</summary>
    private Task RememberIntentAsync()
    {
        Remember(v => v with { Review = null });
        return RememberAsync(_mode.Intent);
    }

    private async Task RememberAsync(ChangesPageIntent intent)
    {
        if (_disposed || _modeContext is not { } context)
            return;

        try
        {
            await Js.InvokeAsync<bool>("grayMoonActivity.host.remember", context.WorkspaceId, context.ContextId.Value, new { intent = intent.ToString() });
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
