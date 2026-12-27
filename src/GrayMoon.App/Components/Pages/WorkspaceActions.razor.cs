using GrayMoon.App.Models;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using GrayMoon.App.Repositories;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Components.Pages;

[KeepsInstanceOnQueryChange]
public sealed partial class WorkspaceActions : IDisposable
{
    [Parameter] public int WorkspaceId { get; set; }

    /// <summary>Prefills the repository/workflow search from <c>?q=</c> (e.g. the merge-dialog checks link uses <c>repo:Name</c>).</summary>
    [Parameter, PageQuery("q")]
    public string? SearchQuery { get; set; }

    [Parameter, PageQuery("context")]
    public int? ContextQuery { get; set; }

    private WorkspacePageAccessOutcome? _pageAccess;
    private WorkspaceFeatureContextId? _selectedContextId;
    private bool _isFeatureContext;
    private IWorkspaceCiProvider _ciProvider = NoCiProvider.Instance;


    [Inject] private IWorkspacePageAccessResolver PageAccess { get; set; } = null!;
    [Inject] private IWorkspaceCiProviderResolver CiProviderResolver { get; set; } = null!;
    [Inject] private GrayMoon.Application.Workspaces.IWorkspaceCapabilitiesResolver CapabilitiesResolver { get; set; } = null!;
    [Inject] private GitHubActionsService GitHubActionsService { get; set; } = null!;
    [Inject] private IToastService ToastService { get; set; } = null!;
    [Inject] private GrayMoon.App.Services.Ui.MessageCornerService Corner { get; set; } = null!;
    [Inject] private WorkspaceRepository WorkspaceRepository { get; set; } = null!;
    [Inject] private IOptions<WorkspaceOptions> WorkspaceOptions { get; set; } = null!;
    [Inject] private IServiceScopeFactory ServiceScopeFactory { get; set; } = null!;
    [Inject] private NavigationManager NavigationManager { get; set; } = null!;
    [Inject] private ILogger<WorkspaceActions> Logger { get; set; } = null!;
    [Inject] private AppActivityStateService ActivityStateService { get; set; } = null!;
    [Inject] private WorkspaceContextNavigationService ContextNavigation { get; set; } = null!;
    [Inject] private IWorkspaceFeatureContextResolver FeatureContextResolver { get; set; } = null!;
    [Inject] private GrayMoon.App.Services.Queries.IWorkspaceRepositoryLinkListQueryService LinkListQueryService { get; set; } = null!;

    private bool _backgroundRefreshStarted;

    private int MaxConcurrency => Math.Max(1, WorkspaceOptions.Value.MaxParallelOperations);

    protected override async Task OnInitializedAsync()
    {
        ApplyIncomingSearchQuery();
        _pageAccess = await PageAccess.LoadIfAvailableAsync(WorkspaceId, WorkspacePage.Actions, async () =>
        {
            ActivityStateService.BecameActive += OnActivityBecameActive;
            _contextBinding.OpenedWith(ContextQuery);
            var info = await ContextNavigation.ResolveForPageAsync(WorkspaceId, ContextQuery);
            await SelectContextAsync(info);
        });
    }

    /// <summary>Which <c>?context=</c> value the page shows, and the guard for loads that finish late.</summary>
    private readonly PageContextBinding _contextBinding = new();

    /// <summary>Browser back and forward change <c>?context=</c> while the page stays open; the selector is not involved.</summary>
    protected override async Task OnParametersSetAsync()
    {
        ApplyIncomingSearchQuery();
        if (!_contextBinding.QueryChanged(ContextQuery))
            return;

        var asked = _contextBinding.Ask();
        var info = await ContextNavigation.ResolveQueryChangeAsync(WorkspaceId, ContextQuery, _contextBinding.BoundQuery,
            () => !_disposed && _contextBinding.IsNewest(asked) && _contextBinding.QueryChanged(ContextQuery));
        if (_contextBinding.IsNewest(asked) && info is not null && _contextBinding.QueryChanged(ContextQuery))
            await SelectContextAsync(info);
    }

    private async Task SelectContextAsync(WorkspaceFeatureContextInfo info)
    {
        if (_disposed)
            return;
        if (_selectedContextId is { } left && left != info.ContextId)
            EndWorkOfTheContextThatIsLeft();
        _selectedContextId = info.ContextId;
        _isFeatureContext = !info.IsSpecialWorkspace;
        _selectedFeatureName = info.FeatureName;
        _contextBinding.Bind(info.ContextId, info.IsSpecialWorkspace);
        await _contextBinding.RunLatestAsync(LoadWorkspaceAsync);
    }

    /// <summary>
    /// What refreshes the rows of a context ends with it, and what asks about them closes. The rows of the next context are
    /// refreshed once, as when the page opens. Workflows that were confirmed are still started: <see cref="_bulkCts"/>.
    /// </summary>
    private void EndWorkOfTheContextThatIsLeft()
    {
        Interlocked.Increment(ref _refreshGeneration);
        _cts.Cancel();
        _cts.Dispose();
        _cts = new CancellationTokenSource();
        isRefreshing = false;
        _refreshTotal = 0;
        _refreshCompleted = 0;
        _backgroundRefreshStarted = false;
        rows = [];
        lock (_pendingRepositorySyncIds)
            _pendingRepositorySyncIds.Clear();
        _logsModalVisible = false;
        _rerunMenuOpen = false;
        _openRerunLineMenuKey = null;
    }

    protected override void OnAfterRender(bool firstRender)
    {
        // Not gated on firstRender: the first render can happen while OnInitializedAsync is still loading,
        // so both steps are retried on every render until they have run once.
        if (PageRealtimeGate.ShouldStartOnce(_backgroundRefreshStarted, isLoading, rows.Count > 0, _disposed))
        {
            _backgroundRefreshStarted = true;
            StartBackgroundRefresh();
        }

        if (PageRealtimeGate.ShouldAttachHub(_hubConnection != null, workspace != null && errorMessage == null, _disposed))
        {
            _hubConnection = WorkspaceSyncHubConnectionHelper.Create(NavigationManager);

            _hubConnection.On<int>("WorkspaceSynced", async (workspaceId) =>
            {
                if (workspaceId != WorkspaceId) return;
                await OnContextSyncedAsync();
            });

            _hubConnection.On<int, int>("RepositorySynced", async (workspaceId, repositoryId) =>
            {
                if (workspaceId != WorkspaceId) return;
                await OnRepositorySyncedAsync(repositoryId);
            });

            // A hook sync of a Feature raises only the Context* events (the two above are sent for the special Workspace),
            // so a push from a Feature never started the refresh that shows its running workflows.
            _hubConnection.On<int, int>("ContextSynced", async (workspaceId, contextId) =>
            {
                if (workspaceId != WorkspaceId || !_isFeatureContext || _selectedContextId?.Value != contextId) return;
                await OnContextSyncedAsync();
            });

            _hubConnection.On<int, int, int>("ContextRepositorySynced", async (workspaceId, contextId, repositoryId) =>
            {
                if (workspaceId != WorkspaceId || !_isFeatureContext || _selectedContextId?.Value != contextId) return;
                await OnRepositorySyncedAsync(repositoryId);
            });

            _ = WorkspaceSyncHubConnectionHelper.TryStartAsync(_hubConnection, Logger);
        }
    }

    private async Task OnContextSyncedAsync()
    {
        _syncDebounceCts?.Cancel();
        _syncDebounceCts?.Dispose();
        _syncDebounceCts = new CancellationTokenSource();
        var cts = _syncDebounceCts;
        try
        {
            await Task.Delay(SyncDebounceMs, cts.Token);
            await InvokeAsync(RefreshFromSyncAsync);
        }
        catch (OperationCanceledException) { /* debounced */ }
        finally
        {
            if (cts == _syncDebounceCts)
            {
                _syncDebounceCts?.Dispose();
                _syncDebounceCts = null;
            }
        }
    }

    private async Task OnRepositorySyncedAsync(int repositoryId)
    {
        lock (_pendingRepositorySyncIds)
            _pendingRepositorySyncIds.Add(repositoryId);

        _repositorySyncDebounceCts?.Cancel();
        _repositorySyncDebounceCts?.Dispose();
        _repositorySyncDebounceCts = new CancellationTokenSource();
        var cts = _repositorySyncDebounceCts;
        try
        {
            await Task.Delay(SyncDebounceMs, cts.Token);
            await InvokeAsync(RefreshFromRepositorySyncAsync);
        }
        catch (OperationCanceledException) { /* debounced */ }
        finally
        {
            if (cts == _repositorySyncDebounceCts)
            {
                _repositorySyncDebounceCts?.Dispose();
                _repositorySyncDebounceCts = null;
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        ActivityStateService.BecameActive -= OnActivityBecameActive;
        _bulkCts.Cancel();
        _bulkCts.Dispose();
        _cts.Cancel();
        _cts.Dispose();
        _syncDebounceCts?.Cancel();
        _syncDebounceCts?.Dispose();
        _repositorySyncDebounceCts?.Cancel();
        _repositorySyncDebounceCts?.Dispose();
        lock (_pendingRepositorySyncIds)
            _pendingRepositorySyncIds.Clear();
        WorkspaceSyncHubConnectionHelper.DisposeFireAndForget(_hubConnection);
    }
    private async Task OnSelectedContextChangedAsync(WorkspaceFeatureContextId contextId)
    {
        var asked = _contextBinding.Ask();
        var info = await ContextNavigation.ResolveSelectionAsync(WorkspaceId, contextId);
        if (_contextBinding.IsNewest(asked))
            await SelectContextAsync(info);
    }
}
