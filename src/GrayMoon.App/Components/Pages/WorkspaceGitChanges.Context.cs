using System.Text.Json;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The context that the page shows: its histories, what the browser and the circuit remember of it, and its end. What the page shows of it is
/// <see cref="ChangesPageState"/>.
/// </summary>
public sealed partial class WorkspaceGitChanges
{
    [Inject] private BranchActivityBridge ActivityBridge { get; set; } = default!;

    private const string FilterInputId = "git-changes-filter";

    private ChangesPageState _page = ChangesPageState.New();

    /// <summary>The context <see cref="_page"/> is about. Parts of the page get this one: <see cref="WorkspaceId"/> can already be that of the next.</summary>
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId)? _pageContext;

    /// <summary>The context that was, or is being, opened in <see cref="ActivityBridge"/>.</summary>
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId)? _openedContext;

    private bool _isBridgeOpen;
    private bool _areHistoriesShown;
    private IDisposable? _activitySubscription;
    private BranchActivityStatus? _activityStatus;
    private BranchActivityStatus? _latestActivityStatus; // of whatever context the bridge spoke last

    /// <summary>Nothing is known about the context but its working files. The page is at Now then, and the map says why it is not there.</summary>
    private bool _hasActivityFailed;

    /// <summary>What the browser remembers of the map. Null until it was read: then it is not known where the timeline is, and there is no map.</summary>
    private BranchActivityRemembered? _remembered;

    /// <summary>The removed context the page is leaving, or could not leave.</summary>
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId)? _leavingContext;

    private bool _areRemovedContextsForgotten;

    /// <summary>
    /// The page shows this context from now on. Called wherever <see cref="_selectedContextId"/> is set, in the same turn, so
    /// that nothing of the context before is shown or can be answered for this one.
    /// </summary>
    private void SelectPageContext(WorkspaceFeatureContextId contextId)
    {
        var context = (WorkspaceId, contextId);
        if (_pageContext == context)
            return;

        _pageContext = context;
        ListenToMapOf(context);
        _page = _page.SwitchContext();
        CloseQuestions();
        ForgetFile();
        var visit = SelectionMemory.Of(WorkspaceId, contextId);
        CommitStop.Closed = visit.Closed; // before the stop ends, which tells what is closed
        ForgetStop();
        _openedContext = null;
        _isBridgeOpen = _areHistoriesShown = _hasActivityFailed = false;
        _activityStatus = null;
        _now = null;
        ActivityBridge.HideActivity();

        // A link with ?q= is newer. A context in which nothing was searched shows the text of the one before.
        if (!_isLinkOwed && visit.Search is { } search)
            _filterQuery = search;
        _ = CommitStop.SearchAsync(_filterQuery);
    }

    /// <summary>
    /// Runs after a render: never while prerendering, and after a page that this one replaced was disposed. That page closed
    /// the bridge, which both use.
    /// </summary>
    private async Task OpenActivityAsync()
    {
        if (_disposed || _pageContext is not { } context || _openedContext == context)
            return;

        _openedContext = context;
        _activitySubscription ??= ActivityBridge.Subscribe(InvokeAsync, OnActivityUpdateAsync);
        try
        {
            var map = await ReadRememberedAsync(context.WorkspaceId, context.ContextId);
            var view = await ReadViewAsync(context.WorkspaceId, context.ContextId);
            if (_disposed || _openedContext != context)
                return;

            TakeRemembered(map, view);
            ActivityBridge.Open(context.WorkspaceId, context.ContextId);
            _isBridgeOpen = true;
            _hasActivityFailed = false;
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
            // It may have opened halfway: it would tell what it reads now, and never correct it.
            ActivityBridge.Close();
            _isBridgeOpen = _areHistoriesShown = false;
            _activityStatus = _latestActivityStatus = null;
            _now = null;
            _hasActivityFailed = true;
            _remembered ??= BranchActivityRemembered.Nothing;
        }

        StateHasChanged();
        await MarkAsync();
    }

    /// <summary>Once for each context. The bridge asks for the histories while somebody looks at them, and this page always does.</summary>
    private void ShowHistories()
    {
        if (_disposed || !_isBridgeOpen || _areHistoriesShown)
            return;

        _areHistoriesShown = true;
        _ = CheckHistoriesAsync();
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
        if (_pageContext is not { } context || !IsOf(context, update.Status))
            return Task.CompletedTask;

        TakeActivityStatus(update.Status);
        if (update.HistoryChanged)
            _revision++; // a commit can have taken what is open
        StateHasChanged();
        return Task.CompletedTask;
    }

    private void TakeActivityStatus(BranchActivityStatus status)
    {
        _activityStatus = status;
        if (status.Monitoring != BranchActivityMonitoring.ContextRemoved || _page.IsContextRemoved)
            return;

        _page = _page.RemoveContext();
        CloseQuestions();
        LeaveRemovedContext();
    }

    /// <summary>
    /// The Feature is gone. Who reads a commit of it stays there and leaves with the step to Now. As in the selector, no
    /// other context is shown while something of the page runs; the end of that is a render, and this is called after every one.
    /// </summary>
    private void LeaveRemovedContext()
    {
        if (_disposed || !_page.MustSwitchContext || IsOwnWorkRunning || _pageContext is not { } context || _leavingContext == context)
            return;

        _leavingContext = context;
        _ = SelectWorkspaceAfterRemovalAsync(context.WorkspaceId, context.ContextId);
    }

    private async Task SelectWorkspaceAfterRemovalAsync(int workspaceId, WorkspaceFeatureContextId removed)
    {
        try
        {
            var workspace = await ContextNavigation.ResolveSelectionAsync(workspaceId, removed);
            if (_disposed || _pageContext != (workspaceId, removed) || workspace.ContextId == removed)
                return;
            if (IsOwnWorkRunning || !_page.MustSwitchContext)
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

    /// <summary>What a dialog asks is about what the page showed when it opened. <see cref="ChangesPageState.MayConfirm"/> refuses an answer that was on its way.</summary>
    private void CloseQuestions()
    {
        if (_confirmModal.IsVisible)
            CloseConfirmModal();
        if (_defaultBranchWarningModal.IsVisible)
            CloseDefaultBranchWarningModal();
    }

    /// <summary>
    /// The Refresh button. The status scan and the check of the histories do not wait for each other. While other work of the page runs, the scan
    /// follows it (<see cref="StartAskedScan"/>).
    /// </summary>
    private async Task RefreshAsync()
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        if (_page.IsContextRemoved)
        {
            ToastService.Show("This Feature was removed. There is nothing left to refresh.");
            return;
        }

        // Without a map the files can still be scanned: the button in its place tries the history again.
        var map = IsShownContextPaused || _hasActivityFailed ? null : _activityView;
        if (map is not null && IsLocalGitChangesWorkRunning)
            _isScanAsked = true;
        else
            ManualRefreshAsync();
        if (map is not null)
            await map.RefreshAsync();
    }

    /// <summary>"Refresh" of one repository in the details.</summary>
    private Task RefreshRepositoryAsync(int repositoryId) => _activityView?.RefreshAsync(repositoryId) ?? Task.CompletedTask;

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

    // ---- what the tab remembers, until a reload

    private void Remember(Func<WorkspaceGitChangesSelectionMemory.Visit, WorkspaceGitChangesSelectionMemory.Visit> change)
    {
        if (!_disposed && _pageContext is { } context)
            SelectionMemory.Change(context.WorkspaceId, context.ContextId, change);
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

    private sealed record RememberedJson(bool IsNow = true, BranchActivityPlace? Selected = null, bool ListsCommits = false);

    private async Task<BranchActivityRemembered> ReadRememberedAsync(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        try
        {
            if (await Js.InvokeAsync<RememberedJson?>("grayMoonActivity.host.remembered", workspaceId, contextId.Value) is { } json)
                return new(json.IsNow, json.Selected, ListsCommits: json.ListsCommits);
        }
        catch (Exception ex) when (ex is JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is JSException or JsonException)
        {
            Logger.LogWarning(ex, "What the browser remembers of context {ContextId} could not be read", contextId.Value);
        }

        return BranchActivityRemembered.Nothing;
    }
}
