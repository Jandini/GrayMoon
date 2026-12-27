using GrayMoon.Application.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Queries;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private HubConnection? _hubConnection;

    [Inject] private OperationCoordinator Operations { get; set; } = default!;
    private CancellationTokenSource? _fetchRepositoriesCts;

    private async Task OnAfterRenderRealtimeAsync(bool firstRender)
    {
        if (firstRender)
        {
            try { await JSRuntime.InvokeVoidAsync("focusElement", "workspace-repos-search"); } catch { /* ignore */ }
        }
        // Not gated on firstRender: the first render can happen before the workspace is loaded.
        if (PageRealtimeGate.ShouldAttachHub(_hubConnection != null, workspace != null, _disposed))
        {
            _hubConnection = WorkspaceSyncHubConnectionHelper.Create(NavigationManager);
            _hubConnection.On<int>("WorkspaceSynced", async (workspaceId) =>
            {
                if (workspaceId != WorkspaceId) return;
                await RefreshFromSyncDebouncedAsync();
            });
            // A hook sync of a Feature raises only the Context* events (WorkspaceSynced is sent for the special
            // Workspace), so without this a Feature grid showed a commit or checkout made in a terminal only at its
            // next reload. The special Workspace keeps WorkspaceSynced: it is always sent with its ContextSynced.
            _hubConnection.On<int, int>("ContextSynced", async (workspaceId, contextId) =>
            {
                if (workspaceId != WorkspaceId || !_isFeatureContext || _selectedContextId?.Value != contextId) return;
                await RefreshFromSyncDebouncedAsync();
            });
            // A pull request of the shown context was opened, merged, closed or changed state, by this page, another
            // tab, a merge run or an MCP tool: the visible rows are read again now instead of at the next poll.
            _hubConnection.On<int, int>(WorkspacePullRequestService.PullRequestsChangedEvent, (workspaceId, contextId) =>
            {
                if (workspaceId != WorkspaceId || _selectedContextId?.Value != contextId) return Task.CompletedTask;
                return RefreshPullRequestBadgesAsync(contextId);
            });
            _hubConnection.On<int, int, int, string>("RepositoryError", (workspaceId, contextId, repositoryId, msg) =>
            {
                if (workspaceId != WorkspaceId) return;
                SafeInvoke(() => ShowHookError(new WorkspaceFeatureContextId(contextId), repositoryId, msg));
            });
            _hubConnection.On<int, int>("GitChangesUpdated", async (workspaceId, repositoryId) =>
            {
                if (workspaceId != WorkspaceId) return;
                try
                {
                    await InvokeAsync(() => ReadRowAgainAsync(repositoryId));
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "GitChangesUpdated snapshot refresh failed for workspace {WorkspaceId} repo {RepositoryId}", workspaceId, repositoryId);
                }
            });
            _ = WorkspaceSyncHubConnectionHelper.TryStartAsync(_hubConnection, Logger);
        }
    }

    /// <summary>Reads one loaded row again; its Git Changes were updated. Dispatcher only.</summary>
    private async Task ReadRowAgainAsync(int repositoryId)
    {
        if (_disposed)
            return;
        if (IsBackgroundJobRunning)
        {
            _pendingRefreshAfterJob = true;
            return;
        }

        if (!_linkByRepoId.ContainsKey(repositoryId))
            return;

        var context = ShownContext;
        var dto = await LinkListQueryService.GetSnapshotAsync(WorkspaceId, repositoryId, context.Id, !context.IsFeature);
        if (dto is null || !IsShown(context))
            return;

        CacheLink(WorkspaceRepositoryLinkListMapper.ToLink(dto), WorkspaceRepositoryLinkListMapper.ToPullRequestInfo(dto));
        StateHasChanged();
    }

    /// <summary>
    /// Reads the visible rows again after <see cref="WorkspacePullRequestService.PullRequestsChangedEvent"/>, so a badge
    /// changes as soon as its pull request row was stored. Not deferred to the end of a running job: the rows are only
    /// re-read, as the page poll does every tick, and applied on the dispatcher for the context the event named.
    /// </summary>
    private async Task RefreshPullRequestBadgesAsync(int contextId)
    {
        if (_disposed)
            return;
        try
        {
            await InvokeAsync(async () =>
            {
                if (_disposed || _selectedContextId?.Value != contextId)
                    return;
                await RefreshVisibleRowsAsync();
                if (!_disposed && _selectedContextId?.Value == contextId)
                    StateHasChanged();
            });
        }
        catch (ObjectDisposedException)
        {
            // The page went away while the rows were read; the next page reads them itself.
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Pull request badge refresh failed for workspace {WorkspaceId} context {ContextId}; the next poll shows it", WorkspaceId, contextId);
        }
    }

    /// <summary>Reloads the grid after a sync event, once for a run of events; deferred to the end of a running job.</summary>
    private async Task RefreshFromSyncDebouncedAsync()
    {
        if (IsBackgroundJobRunning)
        {
            _pendingRefreshAfterJob = true;
            return;
        }
        CancellationTokenSource cts;
        lock (_refreshDebounceLock)
        {
            _refreshDebounceCts?.Cancel();
            _refreshDebounceCts?.Dispose();
            _refreshDebounceCts = new CancellationTokenSource();
            cts = _refreshDebounceCts;
        }
        try
        {
            await Task.Delay(RefreshDebounceMs, cts.Token);
            await InvokeAsync(() => RefreshFromSync());
        }
        catch (OperationCanceledException)
        {
            /* debounced */
        }
        finally
        {
            lock (_refreshDebounceLock)
            {
                if (cts == _refreshDebounceCts)
                {
                    _refreshDebounceCts?.Dispose();
                    _refreshDebounceCts = null;
                }
            }
        }
    }

    /// <summary>Drops a grid refresh that is waiting for the debounce or for the end of a job. Dispatcher only.</summary>
    private void CancelPendingGridRefresh()
    {
        _pendingRefreshAfterJob = false;
        lock (_refreshDebounceLock)
        {
            _refreshDebounceCts?.Cancel();
        }
    }

    private void OnQueueStateChanged(object? sender, EventArgs e) => _ = InvokeAsync(StateHasChanged);

    /// <summary>
    /// An AI agent's operation in this Workspace: the grid follows it as it goes (debounced, since every step reports
    /// progress) and reloads as soon as it ends, so what the agent merged, pushed or returned shows at once instead of
    /// at the next sync event or poll. Raised on the coordinator's threads; the reload loads off the dispatcher and
    /// applies on it.
    /// </summary>
    private void OnOperationChanged(OperationSnapshot snapshot)
    {
        if (_disposed || !AgentActivity.IsAgentOperationIn(snapshot, WorkspaceId))
            return;
        if (snapshot.State.IsFinished())
            _ = RefreshFromSync();
        else
            _ = RefreshFromSyncDebouncedAsync();
    }

    private void OnJobServiceChanged()
    {
        if (_disposed) return;
        var shouldRefreshAfterJob = _pendingRefreshAfterJob && !IsBackgroundJobRunning;
        if (shouldRefreshAfterJob)
            _pendingRefreshAfterJob = false;
        // Overlay / IsJobRunning UI only. Grid refresh runs inside job bodies
        // (RefreshOnSuccess / ReloadWorkspaceDataAfterCancelAsync), not here.
        _ = InvokeAsync(async () =>
        {
            if (_disposed) return;
            StateHasChanged();
            // Debounced, so a context switch that follows the job at once (Create Feature selects the new
            // Feature) cancels it in CancelPendingGridRefresh instead of loading the context being left.
            if (shouldRefreshAfterJob)
                await RefreshFromSyncDebouncedAsync();
        });
    }

    private void SafeInvoke(Action callback)
    {
        if (_disposed) return;
        _ = InvokeAsync(() => { if (!_disposed) { callback(); StateHasChanged(); } });
    }
}
