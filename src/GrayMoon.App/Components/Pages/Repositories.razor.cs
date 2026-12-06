using GrayMoon.App.Components.Shared;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

public sealed partial class Repositories : IAsyncDisposable, IDisposable
{
    private readonly DebouncedQueryLoader _queryLoader = new();
    private readonly VirtualTableScrollState<RepositoryListItemDto> _virtual = new();
    private ElementReference _tbodyRef;

    [Inject] private IJSRuntime JSRuntime { get; set; } = default!;
    [Inject] private MessageCornerService Corner { get; set; } = default!;

    /// <summary>Keys of the fetch results in the bottom-right corner; a new fetch replaces them.</summary>
    internal static readonly string[] FetchResultKeys = ["repositories:connector-errors", "repositories:renamed", "repositories:missing"];
    private string? errorMessage;
    private string searchTerm = string.Empty;
    private string _effectiveSearch = string.Empty;
    private bool isPersisting;
    private bool isInitialLoading = true;
    private bool catalogHasAny;
    private bool hasLoadedOnce;
    private int? totalCount;
    private int? fetchedRepositoryCount;
    private CancellationTokenSource? _fetchRepositoriesCts;
    private JobTerminalBuffer? _fetchTerminal;
    private bool _disposed;

    private bool HasSearchFilter => !string.IsNullOrWhiteSpace(_effectiveSearch);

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

    /// <summary>
    /// What a repository fetch reports beside the list, as results for the bottom-right corner: connector errors,
    /// repositories renamed on the provider, and repositories the provider no longer returns that Workspaces keep.
    /// </summary>
    internal static IReadOnlyList<CornerResult> BuildFetchResults(
        IReadOnlyList<ConnectorFetchError> connectorErrors,
        IReadOnlyList<RenamedRepositoryInfo> renamed,
        IReadOnlyList<KeptRepositoryInfo> keptMissing,
        DateTime atUtc)
    {
        static string? Owner(string? org) => string.IsNullOrWhiteSpace(org) ? null : org;

        var results = new List<CornerResult>();
        if (connectorErrors.Count > 0)
            results.Add(new CornerResult(
                FetchResultKeys[0],
                MessageSeverity.Error,
                connectorErrors.Count == 1 ? "A connector could not be read" : "Connectors could not be read",
                "The repositories of the connectors below were not fetched.",
                connectorErrors.Select(error => new CornerLine(error.ConnectorName, error.Message)).ToList(),
                atUtc));
        if (renamed.Count > 0)
            results.Add(new CornerResult(
                FetchResultKeys[1],
                MessageSeverity.Warning,
                renamed.Count == 1 ? "A repository was renamed" : "Repositories were renamed",
                "They were renamed on the provider and updated here automatically.",
                renamed.Select(rename => new CornerLine(rename.OldName, Owner: Owner(rename.OrgName), RenamedTo: rename.NewName)).ToList(),
                atUtc));
        if (keptMissing.Count > 0)
            results.Add(new CornerResult(
                FetchResultKeys[2],
                MessageSeverity.Warning,
                "Not found on the provider",
                "Their connector no longer returns them. They are kept because Workspaces use them.",
                keptMissing.Select(kept => new CornerLine(kept.RepositoryName, "Used by " + string.Join(", ", kept.WorkspaceNames), Owner(kept.OrgName))).ToList(),
                atUtc));
        return results;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _fetchRepositoriesCts?.Cancel();
        _fetchRepositoriesCts?.Dispose();
        _queryLoader.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _virtual.DetachAsync(JSRuntime);
        await _virtual.DisposeAsync();
        Dispose();
    }

    protected override async Task OnInitializedAsync()
    {
        try
        {
            catalogHasAny = await RepositoryListQueryService.AnyAsync();
            if (!catalogHasAny)
            {
                await ReloadRepositoriesAsync();
                catalogHasAny = await RepositoryListQueryService.AnyAsync();
            }

            await ResetAndLoadFromTopAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading repositories");
            errorMessage = "Failed to load repositories. Please try again later.";
            isInitialLoading = false;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!isInitialLoading && _virtual.Count > 0 && !_virtual.IsAttached && !_disposed)
        {
            await _virtual.AttachAsync(JSRuntime, this, _tbodyRef);
        }
    }

    private async Task ResetAndLoadFromTopAsync()
    {
        if (_disposed)
        {
            // Left the page: the loader is disposed and there is no grid to fill.
            return;
        }

        var token = _queryLoader.BeginQueryCycle(out var generation);
        await _virtual.DetachAsync(JSRuntime);
        _virtual.Clear();
        totalCount = null;
        isInitialLoading = true;
        errorMessage = null;

        try
        {
            var filter = BuildFilter();
            totalCount = await RepositoryListQueryService.CountAsync(filter, token);
            var ids = await RepositoryListQueryService.GetMatchingIdsAsync(filter, token);
            if (generation != _queryLoader.Generation || _disposed)
            {
                return;
            }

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
                Logger.LogError(ex, "Error loading repository list");
                errorMessage = "Failed to load repositories. Please try again later.";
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

        var rows = await RepositoryListQueryService.GetByIdsAsync(missing, cancellationToken);
        if (cancellationToken.IsCancellationRequested || _disposed)
        {
            return false;
        }

        _virtual.CacheItems(rows.Select(r => (r.RepositoryId, r)));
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

    private RepositoryListFilter BuildFilter() =>
        new(_effectiveSearch, null);

    private void AbortFetchRepositories()
    {
        _fetchRepositoriesCts?.Cancel();
    }

    private async Task ReloadRepositoriesAsync()
    {
        _fetchRepositoriesCts?.Cancel();
        _fetchRepositoriesCts?.Dispose();
        _fetchRepositoriesCts = new CancellationTokenSource();

        _fetchTerminal = new JobTerminalBuffer();
        try
        {
            isPersisting = true;
            fetchedRepositoryCount = null;
            await InvokeAsync(StateHasChanged);
            errorMessage = null;
            foreach (var key in FetchResultKeys)
                Corner.Remove(key);

            var progress = new Progress<int>(count =>
            {
                fetchedRepositoryCount = count;
                _ = InvokeAsync(StateHasChanged);
            });
            using var terminal = TerminalSinkContext.Use(_fetchTerminal);
            var result = await RepositoryService.RefreshRepositoriesAsync(progress, _fetchRepositoriesCts.Token);
            foreach (var fetchResult in BuildFetchResults(result.ConnectorErrors, result.RenamedRepositories, result.KeptMissingFromProvider, DateTime.UtcNow))
                Corner.Post(fetchResult);
            catalogHasAny = await RepositoryListQueryService.AnyAsync();
            await ResetAndLoadFromTopAsync();
        }
        catch (OperationCanceledException)
        {
            if (_disposed)
            {
                // Leaving the page cancels the fetch; there is no grid left to reload.
                return;
            }

            catalogHasAny = await RepositoryListQueryService.AnyAsync();
            await ResetAndLoadFromTopAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error refreshing repositories");
            errorMessage = "Failed to refresh repositories. Please try again later.";
        }
        finally
        {
            isPersisting = false;
            if (!_disposed)
            {
                await InvokeAsync(StateHasChanged);
            }
        }
    }
}
