using GrayMoon.App.Components.Shared;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using WorkspaceModel = GrayMoon.App.Models.Workspace;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceProjects : IAsyncDisposable, IDisposable
{
    [Parameter] public int WorkspaceId { get; set; }

    [Parameter, PageQuery("context")]
    public int? ContextQuery { get; set; }

    [Inject] private IJSRuntime JSRuntime { get; set; } = default!;
    [Inject] private WorkspaceContextNavigationService ContextNavigation { get; set; } = default!;
    [Inject] private IWorkspacePageAccessResolver PageAccess { get; set; } = default!;

    private readonly DebouncedQueryLoader _queryLoader = new();
    private readonly VirtualTableScrollState<WorkspaceProjectListItemDto> _virtual = new();
    private ElementReference _tbodyRef;

    private WorkspacePageAccessOutcome? _pageAccess;
    private WorkspaceModel? workspace;
    private string? errorMessage;
    private bool isInitialLoading = true;
    private bool hasLoadedOnce;
    private int? totalCount;
    private string searchTerm = string.Empty;
    private string _effectiveSearch = string.Empty;
    private bool _disposed;
    private int _loadedWorkspaceId;
    private WorkspaceFeatureContextId? _selectedContextId;
    private readonly PageContextBinding _contextBinding = new();

    private bool HasSearchFilter => !string.IsNullOrWhiteSpace(_effectiveSearch);

    private bool NoProjectsMatchSearch =>
        hasLoadedOnce && totalCount == 0 && !isInitialLoading && !string.IsNullOrWhiteSpace(_effectiveSearch);

    private void ClearSearchFilter()
    {
        searchTerm = string.Empty;
        _ = OnSearchTermChangedAsync(string.Empty);
    }

    private void OnSearchKeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Escape")
        {
            searchTerm = string.Empty;
            _ = OnSearchTermChangedAsync(string.Empty);
        }
    }

    private async Task OnSearchTermChangedAsync(string value)
    {
        // FilterSearchInput already debounces before invoking this - the actual query load only runs
        // once the user pauses typing, so no additional delay is needed here.
        searchTerm = value;
        _effectiveSearch = value;
        await ResetAndLoadFromTopAsync();
        if (!_disposed)
        {
            await InvokeAsync(StateHasChanged);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queryLoader.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _virtual.DetachAsync(JSRuntime);
        await _virtual.DisposeAsync();
        Dispose();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedWorkspaceId != WorkspaceId || workspace == null)
        {
            await OpenAsync();
            return;
        }

        // Browser back and forward change ?context= while the page stays open; the selector is not involved.
        if (!_contextBinding.QueryChanged(ContextQuery))
            return;

        var asked = _contextBinding.Ask();
        var info = await ContextNavigation.ResolveQueryChangeAsync(WorkspaceId, ContextQuery, _contextBinding.BoundQuery,
            () => !_disposed && _contextBinding.IsNewest(asked) && _contextBinding.QueryChanged(ContextQuery));
        if (info is null || !_contextBinding.IsNewest(asked) || !_contextBinding.QueryChanged(ContextQuery))
            return;

        Show(info);
        await ResetAndLoadFromTopAsync();
    }

    private async Task OpenAsync()
    {
        _loadedWorkspaceId = WorkspaceId;
        _contextBinding.OpenedWith(ContextQuery);
        var asked = _contextBinding.Ask();
        _pageAccess = await PageAccess.LoadIfAvailableAsync(WorkspaceId, WorkspacePage.Projects, async () =>
        {
            var info = await ContextNavigation.ResolveForPageAsync(WorkspaceId, ContextQuery);
            if (!_contextBinding.IsNewest(asked))
                return;
            Show(info);
            await LoadWorkspaceHeaderAsync();
            await ResetAndLoadFromTopAsync();
        });
    }

    private async Task OnSelectedContextChangedAsync(WorkspaceFeatureContextId contextId)
    {
        var asked = _contextBinding.Ask();
        var info = await ContextNavigation.ResolveSelectionAsync(WorkspaceId, contextId);
        if (!_contextBinding.IsNewest(asked))
            return;

        Show(info);
        await ResetAndLoadFromTopAsync();
    }

    private void Show(WorkspaceFeatureContextInfo info)
    {
        // The projects of the context before could not be loaded. Without its header the page has nothing to show for any context.
        if (workspace != null)
            errorMessage = null;
        _selectedContextId = info.ContextId;
        _contextBinding.Bind(info.ContextId, info.IsSpecialWorkspace);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!isInitialLoading && _virtual.Count > 0 && !_virtual.IsAttached && !_disposed)
        {
            await _virtual.AttachAsync(JSRuntime, this, _tbodyRef);
        }
    }

    private async Task LoadWorkspaceHeaderAsync()
    {
        try
        {
            isInitialLoading = true;
            errorMessage = null;
            workspace = await WorkspaceRepository.GetHeaderAsync(WorkspaceId);
            if (workspace == null)
            {
                errorMessage = "Workspace not found.";
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading workspace {WorkspaceId}", WorkspaceId);
            errorMessage = "Failed to load projects. Please try again later.";
        }
    }

    private async Task ResetAndLoadFromTopAsync()
    {
        if (_disposed)
        {
            // Left the page: the loader is disposed and there is no grid to fill.
            return;
        }

        if (workspace == null && errorMessage == null)
        {
            return;
        }

        if (errorMessage != null)
        {
            isInitialLoading = false;
            return;
        }

        // Every choice of a context begins a cycle of its own, so the generation of this one also stands for its context.
        var token = _queryLoader.BeginQueryCycle(out var generation);
        var filter = new WorkspaceProjectListFilter(WorkspaceId, _effectiveSearch, _selectedContextId?.Value);
        await _virtual.DetachAsync(JSRuntime);
        _virtual.Clear();
        totalCount = null;
        isInitialLoading = true;

        try
        {
            var count = await WorkspaceProjectListQueryService.CountAsync(filter, token);
            var ids = await WorkspaceProjectListQueryService.GetIndexAsync(filter, token);

            if (generation != _queryLoader.Generation || _disposed)
            {
                return;
            }

            totalCount = count;
            _virtual.SetIndex(ids);
            hasLoadedOnce = true;
            await EnsureVisibleHydratedAsync(token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (generation == _queryLoader.Generation && !_disposed)
            {
                Logger.LogError(ex, "Error loading projects for workspace {WorkspaceId}", WorkspaceId);
                errorMessage = "Failed to load projects. Please try again later.";
                _virtual.Clear();
            }
        }
        finally
        {
            if (generation == _queryLoader.Generation && !_disposed)
            {
                isInitialLoading = false;
            }
        }
    }

    private async Task<bool> EnsureVisibleHydratedAsync(CancellationToken cancellationToken)
    {
        var missing = _virtual.GetMissingIds(_virtual.VisibleStart, _virtual.VisibleEnd);
        if (missing.Count == 0)
        {
            return false;
        }

        var rows = await WorkspaceProjectListQueryService.GetByIdsAsync(missing, cancellationToken);
        if (cancellationToken.IsCancellationRequested || _disposed)
        {
            return false;
        }

        _virtual.CacheItems(rows.Select(r => (r.ProjectId, r)));
        return rows.Count > 0;
    }

    [JSInvokable]
    public async Task OnVirtualScroll(double scrollTop, double clientHeight)
    {
        if (_disposed || _virtual.Count == 0)
        {
            return;
        }

        var scrollGeneration = _virtual.BeginScrollUpdate();
        var queryGeneration = _queryLoader.Generation;
        var token = _queryLoader.GetQueryToken();
        var (start, end) = _virtual.ComputeRange(scrollTop, clientHeight);
        var rangeChanged = _virtual.UpdateVisibleRange(start, end);
        if (rangeChanged && _virtual.IsCurrentScroll(scrollGeneration) && !_disposed)
        {
            await InvokeAsync(StateHasChanged);
        }

        var itemsHydrated = await EnsureVisibleHydratedAsync(token);
        if (!_virtual.IsCurrentScroll(scrollGeneration)
            || queryGeneration != _queryLoader.Generation
            || _disposed)
        {
            return;
        }

        if (itemsHydrated)
        {
            await InvokeAsync(StateHasChanged);
        }
    }

    private static string GetFileName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "-";
        var name = path.Replace('\\', '/');
        var last = name.LastIndexOf('/');
        return last >= 0 ? name[(last + 1)..] : name;
    }
}
