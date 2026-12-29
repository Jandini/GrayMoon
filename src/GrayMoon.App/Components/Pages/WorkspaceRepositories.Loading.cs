using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Queries;
using Microsoft.JSInterop;
namespace GrayMoon.App.Components.Pages;
public sealed partial class WorkspaceRepositories
{
    private async Task LoadWorkspaceAsync()
    {
        var load = ++_gridLoads;
        try
        {
            isInitialLoading = true;
            _loadError = null;
            CancelBackgroundWork();
            _backgroundWorkCts = new CancellationTokenSource();
            await LoadWorkspaceHeaderAsync();
            if (workspace == null || load != _gridLoads)
            {
                return;
            }

            await ResetAndLoadFromTopAsync();
        }
        catch (Exception ex)
        {
            ShowLoadFailure(ex, load);
        }
        finally
        {
            if (load == _gridLoads)
            {
                isInitialLoading = false;
            }
        }
    }

    /// <summary>Counts the loads of the whole grid. An older one says nothing about the grid and does not end the newer one's "loading".</summary>
    private int _gridLoads;

    private void ShowLoadFailure(Exception ex, int load)
    {
        Logger.LogError(ex, "Error loading workspace {WorkspaceId}", WorkspaceId);
        if (load != _gridLoads)
        {
            return;
        }

        _loadError = "Failed to load workspace. Please try again later.";
        ClearGridState();
    }

    private async Task LoadWorkspaceHeaderAsync()
    {
        // Two loads can overlap when the context changes twice, so not through the DbContext of the tab.
        workspace = await ScopedExecutor.ExecuteAsync<WorkspaceRepository, Workspace?>(
            repo => repo.GetHeaderAsync(WorkspaceId));
        if (workspace == null)
        {
            _loadError = "Workspace not found.";
            return;
        }

        _capabilities = await CapabilitiesResolver.GetAsync(WorkspaceId);
        _presentation = WorkspaceGridPresentation.For(_capabilities);
    }
    /// <summary>True when a reload may leave the current rows on screen until its result is ready (a search edit on a loaded grid).</summary>
    internal static bool ShouldKeepRowsWhileLoading(bool requested, bool hasLoadedOnce, bool isLoading) =>
        requested && hasLoadedOnce && !isLoading;

    /// <summary>
    /// True when the result of a reload that kept the rows on screen may replace them: it is still the newest
    /// query, the page is alive, the context is the one it was read for, and no clearing reload began meanwhile.
    /// </summary>
    internal static bool ShouldApplyKeptReload(
        bool disposed, int capturedQueryGeneration, int currentQueryGeneration,
        int capturedContextGeneration, int currentContextGeneration, bool isLoading) =>
        !isLoading
        && capturedQueryGeneration == currentQueryGeneration
        && PageStateApplyGuard.ShouldApply(disposed, capturedContextGeneration, currentContextGeneration);

    /// <summary>
    /// Rebuilds the grid from the top. With <paramref name="keepRowsWhileLoading"/> (search edits) the rows,
    /// the count and the table already on screen stay until the new result is read, and are then replaced in
    /// one render, so the grid never blanks between searches. Without it the grid is cleared first (first
    /// load, context switch).
    /// </summary>
    private async Task ResetAndLoadFromTopAsync(bool restoreScroll = true, bool keepRowsWhileLoading = false)
    {
        if (workspace == null)
        {
            return;
        }

        var restoreScrollTop = restoreScroll ? _pendingRestoreScrollTop : null;
        _pendingRestoreScrollTop = null;
        if (!restoreScroll)
        {
            await WriteScrollTopAsync(0);
        }

        if (_disposed)
        {
            return;
        }
        await _reloadGate.WaitAsync();
        var generation = 0;
        var keepRows = false;
        try
        {
            if (_disposed)
            {
                return;
            }
            var token = _queryLoader.BeginQueryCycle(out generation);
            keepRows = ShouldKeepRowsWhileLoading(keepRowsWhileLoading, hasLoadedOnce, isInitialLoading);
            var context = ShownContext;
            var contextId = context.Id;
            var isWorkspaceContext = !context.IsFeature;
            var search = _effectiveSearch;
            if (!keepRows)
            {
                ClearGridState(clearHeaderState: false);
                isInitialLoading = true;
                _virtualScrollAttached = false;
                _attachInitialScrollTop = 0;
            }
            try
            {
                var filter = new WorkspaceRepositoryLinkListFilter(WorkspaceId, search);
                if (!keepRows)
                {
                    var headerState = await LinkListQueryService.GetHeaderStateAsync(
                        WorkspaceId, contextId, isWorkspaceContext, _capabilities, token);
                    var count = await LinkListQueryService.CountAsync(filter, contextId, isWorkspaceContext, token);
                    var index = await LinkListQueryService.GetIndexAsync(
                        filter, contextId, isWorkspaceContext, token);
                    if (generation != _queryLoader.Generation || token.IsCancellationRequested || !IsShown(context))
                    {
                        return;
                    }
                    _headerState = headerState;
                    totalCount = count;
                    _appliedSearch = search;
                    BuildSlots(index);
                    hasLoadedOnce = true;
                    _loadedWorkspaceId = WorkspaceId;
                    var (initialStart, initialEnd) = ComputeInitialRange(restoreScrollTop);
                    UpdateVisibleRange(initialStart, Math.Max(-1, initialEnd));
                    await EnsureSlotsHydratedAsync(initialStart, initialEnd, token);
                    if (generation != _queryLoader.Generation || !IsShown(context))
                    {
                        return;
                    }
                    _attachInitialScrollTop = restoreScrollTop is > 0 ? restoreScrollTop.Value : 0;
                    ApplySyncStateFromLoadedItems();
                    return;
                }

                // Search edit: read everything into locals first. The page fields the markup reads change only
                // in the swap below, so a render that happens while the queries run still shows the old rows.
                var newHeaderState = await LinkListQueryService.GetHeaderStateAsync(
                    WorkspaceId, contextId, isWorkspaceContext, _capabilities, token);
                var newCount = await LinkListQueryService.CountAsync(filter, contextId, isWorkspaceContext, token);
                var newIndex = await LinkListQueryService.GetIndexAsync(filter, contextId, isWorkspaceContext, token);
                var topRowIds = ComputeSlots(newIndex, _presentation.GroupByDependencyLevel)
                    .Take(VirtualInitialViewportSlots)
                    .Where(slot => slot.Kind == VirtualSlotKind.Row)
                    .Select(slot => slot.WorkspaceRepositoryId)
                    .ToList();
                IReadOnlyList<WorkspaceRepositoryLinkListItemDto> topRows = topRowIds.Count == 0
                    ? []
                    : await LinkListQueryService.GetByIdsAsync(
                        WorkspaceId, topRowIds, contextId, isWorkspaceContext, token);
                if (!ShouldApplyKeptReload(
                        _disposed, generation, _queryLoader.Generation,
                        context.Generation, _contextGeneration, isInitialLoading))
                {
                    return;
                }

                ClearGridState(clearHeaderState: false);
                _headerState = newHeaderState;
                totalCount = newCount;
                _appliedSearch = search;
                BuildSlots(newIndex);
                _loadedWorkspaceId = WorkspaceId;
                var (topStart, topEnd) = ComputeInitialRange(null);
                UpdateVisibleRange(topStart, Math.Max(-1, topEnd));
                ApplyItemsFromDtos(topRows, replace: false);
                // Same tbody element: attach again so the script scrolls it back to the top for the new result.
                _virtualScrollAttached = false;
                _attachInitialScrollTop = 0;
                ApplySyncStateFromLoadedItems();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (generation == _queryLoader.Generation && IsShown(context))
                {
                    Logger.LogError(ex, "Error loading repositories for workspace {WorkspaceId}", WorkspaceId);
                    _loadError = "Failed to load workspace. Please try again later.";
                    ClearGridState();
                }
            }
            finally
            {
                // A reload that kept the rows never raised the flag, so it must not lower one a clearing reload raised.
                // Nor may one that was cancelled or whose context was left: another load is on its way.
                if (!keepRows && generation == _queryLoader.Generation && !token.IsCancellationRequested && IsShown(context))
                {
                    isInitialLoading = false;
                }
            }
        }
        finally
        {
            _reloadGate.Release();
        }
    }
    /// <summary>The row ids of the slots <paramref name="start"/> to <paramref name="end"/>; empty for an empty grid or range.</summary>
    private List<int> RowIdsInSlotRange(int start, int end)
    {
        var ids = new List<int>();
        if (_slots.Count == 0 || end < start)
        {
            return ids;
        }
        start = Math.Clamp(start, 0, _slots.Count - 1);
        end = Math.Clamp(end, start, _slots.Count - 1);
        for (var i = start; i <= end; i++)
        {
            if (_slots[i].Kind == VirtualSlotKind.Row)
            {
                ids.Add(_slots[i].WorkspaceRepositoryId);
            }
        }
        return ids;
    }
    private async Task<bool> EnsureSlotsHydratedAsync(int start, int end, CancellationToken cancellationToken)
    {
        if (_slots.Count == 0 || end < start)
        {
            return false;
        }
        start = Math.Clamp(start, 0, _slots.Count - 1);
        end = Math.Clamp(end, start, _slots.Count - 1);
        var missingIds = new List<int>();
        for (var i = start; i <= end; i++)
        {
            var slot = _slots[i];
            if (slot.Kind != VirtualSlotKind.Row)
            {
                continue;
            }
            if (!_linkByWrlId.ContainsKey(slot.WorkspaceRepositoryId))
            {
                missingIds.Add(slot.WorkspaceRepositoryId);
            }
        }
        if (missingIds.Count == 0)
        {
            return false;
        }
        var context = ShownContext;
        var slotsVersion = _slotsVersion;
        var dtos = await LinkListQueryService.GetByIdsAsync(
            WorkspaceId, missingIds, context.Id, !context.IsFeature, cancellationToken);
        // Rows read for a slot list that was replaced meanwhile (a search result swapped in) are not in the new grid.
        if (cancellationToken.IsCancellationRequested || !IsShown(context) || slotsVersion != _slotsVersion)
        {
            return false;
        }
        ApplyItemsFromDtos(dtos, replace: false);
        return dtos.Count > 0;
    }
    /// <summary>Walks slot heights to find the slot-index range whose pixel bounds overlap [rangeStart, rangeEnd). Shared by live scrolling (OnVirtualScroll) and initial-load scroll restore (ComputeInitialRange) so both use identical slot-height math.</summary>
    private (int Start, int End) ComputeRangeForPixelWindow(double rangeStart, double rangeEnd)
    {
        if (_slots.Count == 0)
        {
            return (0, -1);
        }
        if (rangeStart < 0)
        {
            rangeStart = 0;
        }
        var start = 0;
        var end = _slots.Count - 1;
        double cumulative = 0;
        var foundStart = false;
        for (var i = 0; i < _slots.Count; i++)
        {
            var height = SlotHeight(_slots[i]);
            var slotBottom = cumulative + height;
            if (!foundStart && slotBottom > rangeStart)
            {
                start = i;
                foundStart = true;
            }
            if (cumulative < rangeEnd)
            {
                end = i;
            }
            else if (foundStart)
            {
                break;
            }
            cumulative = slotBottom;
        }
        if (!foundStart)
        {
            start = 0;
            end = Math.Min(_slots.Count - 1, VirtualInitialViewportSlots - 1);
        }
        return (start, end);
    }
    /// <summary>Computes the slot range to pre-hydrate before the first render: the default top window, or - when a saved scroll offset is being restored - the window around that offset. The offset is clamped against the *current* total height first so a workspace that shrank since the value was saved (repos removed) still resolves to a valid, bottom-most range instead of falling back to the top.</summary>
    private (int Start, int End) ComputeInitialRange(double? restoreScrollTop)
    {
        var defaultEnd = Math.Min(_slots.Count - 1, VirtualInitialViewportSlots - 1);
        if (_slots.Count == 0 || restoreScrollTop is not > 0)
        {
            return (0, defaultEnd);
        }
        var estimatedViewportPx = VirtualInitialViewportSlots * VirtualRowHeightPx;
        var maxScrollTop = Math.Max(0, TotalScrollHeightPx() - estimatedViewportPx);
        var clampedScrollTop = Math.Clamp(restoreScrollTop.Value, 0, maxScrollTop);
        var rangeStart = clampedScrollTop - (VirtualOverscanSlots * VirtualRowHeightPx);
        var rangeEnd = clampedScrollTop + estimatedViewportPx + (VirtualOverscanSlots * VirtualRowHeightPx);
        return ComputeRangeForPixelWindow(rangeStart, rangeEnd);
    }
    /// <summary>Best-effort write of the tbody scroll offset to sessionStorage from C# (used when a reset must explicitly clear a stale offset, e.g. search). Live scroll persistence during normal scrolling happens in JS (virtual-scroll.js) without a round-trip.</summary>
    private async Task WriteScrollTopAsync(double value)
    {
        try
        {
            await JSRuntime.InvokeVoidAsync(
                "graymoonSessionStorageSet",
                ScrollStorageKey,
                value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }
    [JSInvokable]
    public async Task OnVirtualScroll(double scrollTop, double clientHeight)
    {
        if (_disposed || _slots.Count == 0)
        {
            return;
        }

        _lastKnownScrollTopPx = scrollTop;
        _lastKnownClientHeightPx = clientHeight;

        var scrollGeneration = Interlocked.Increment(ref _scrollGeneration);
        var queryGeneration = _queryLoader.Generation;
        var token = _queryLoader.GetQueryToken();
        var rangeStart = scrollTop - (VirtualOverscanSlots * VirtualRowHeightPx);
        var rangeEnd = scrollTop + clientHeight + (VirtualOverscanSlots * VirtualRowHeightPx);
        var (start, end) = ComputeRangeForPixelWindow(rangeStart, rangeEnd);

        var rangeChanged = UpdateVisibleRange(start, end);
        if (rangeChanged && scrollGeneration == _scrollGeneration && !_disposed)
        {
            await InvokeAsync(StateHasChanged);
        }

        var itemsHydrated = await EnsureSlotsHydratedAsync(start, end, token);
        if (scrollGeneration != _scrollGeneration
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
    private async Task AttachVirtualScrollAsync()
    {
        // A default ElementReference (tbody not rendered yet, e.g. under the loading overlay) reaches JS as a plain object.
        if (_disposed || _virtualScrollAttached || _slots.Count == 0 || _tbodyRef.Id is null)
        {
            return;
        }
        try
        {
            _virtualScrollDotNetRef ??=DotNetObjectReference.Create(this);
            await JSRuntime.InvokeVoidAsync(
                "grayMoonVirtualScroll.attach",
                _tbodyRef,
                _virtualScrollDotNetRef,
                TotalScrollHeightPx(),
                _attachInitialScrollTop,
                ScrollStorageKey);
            _virtualScrollAttached = true;
        }
        catch (JSDisconnectedException)
        {
        }
        catch (JSException)
        {
            // Stale element reference after a re-render; the next render retries. Must not escape OnAfterRenderAsync and kill the circuit.
        }
        catch (InvalidOperationException)
        {
        }
    }
    private async Task DetachVirtualScrollAsync()
    {
        if (!_virtualScrollAttached)
        {
            return;
        }
        try
        {
            await JSRuntime.InvokeVoidAsync("grayMoonVirtualScroll.detach", _tbodyRef);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        _virtualScrollAttached = false;
    }
    /// <summary>Reads the rows on screen again, with the count and the header state. Dropped when the grid was rebuilt or changed its context meanwhile. Dispatcher only.</summary>
    private async Task RefreshVisibleRowsAsync(CancellationToken cancellationToken = default)
    {
        var context = ShownContext;
        var slotsVersion = _slotsVersion;
        var filter = new WorkspaceRepositoryLinkListFilter(WorkspaceId, _appliedSearch);
        var ids = RowIdsInSlotRange(_visibleStart, _visibleEnd);
        var headerState = await LinkListQueryService.GetHeaderStateAsync(
            WorkspaceId, context.Id, !context.IsFeature, _capabilities, cancellationToken);
        var count = await LinkListQueryService.CountAsync(filter, context.Id, !context.IsFeature, cancellationToken);
        IReadOnlyList<WorkspaceRepositoryLinkListItemDto> rows = ids.Count == 0
            ? []
            : await LinkListQueryService.GetByIdsAsync(WorkspaceId, ids, context.Id, !context.IsFeature, cancellationToken);
        if (!IsShown(context) || slotsVersion != _slotsVersion)
        {
            return;
        }

        _headerState = headerState;
        totalCount = count;
        ApplyItemsFromDtos(rows, replace: false);
    }
    private async Task RefreshBranchesForRepositoryAsync(int repositoryId)
    {
        try
        {
            var contextId = RequireSelectedContextId();
            await ScopedExecutor.ExecuteAsync<IWorkspaceBranchOperations>(
                svc => svc.RefreshBranchesAsync(WorkspaceId, contextId, repositoryId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Branch refresh after PR merge failed for RepositoryId={RepositoryId}", repositoryId);
        }
    }
    /// <summary>Reload workspace after abort/cancel using a fresh scope. Safe to call from background job bodies. Marshals the reload onto the Blazor dispatcher so it does not race circuit-scoped DbContext use. Swallows disposal exceptions so abort does not cascade errors when the circuit or context is already disposed.</summary>
    private async Task ReloadWorkspaceDataAfterCancelAsync()
    {
        if (_disposed) return;
        try
        {
            await InvokeAsync(async () =>
            {
                if (_disposed) return;
                await ReloadWorkspaceDataFromFreshScopeAsync();
                ApplySyncStateFromLoadedItems();
                StateHasChanged();
            });
        }
        catch (ObjectDisposedException ex)
        {
            Logger.LogDebug(ex, "Reload after cancel skipped (context disposed) for workspace {WorkspaceId}", WorkspaceId);
        }
        catch (InvalidOperationException ex)
        {
            Logger.LogDebug(ex, "Reload after cancel skipped (invalid operation, e.g. circuit disposed) for workspace {WorkspaceId}", WorkspaceId);
        }
    }
    /// <summary>Reloads the grid from a fresh scope (fresh DbContext) so it shows current DB values.
    /// Safe to await from a background job body: the data is loaded on the calling thread into a
    /// <see cref="WorkspaceReloadSnapshot"/> and the page fields are assigned only on the dispatcher
    /// (see <see cref="RefreshFromSync"/>). A disposed page (user navigated away) must not fault the job.</summary>
    private Task ReloadWorkspaceDataFromFreshScopeAsync() => RefreshFromSync();

    /// <summary>What a reload read, plus the context it was read for. Built off the dispatcher; holds no page state.</summary>
    private sealed record WorkspaceReloadSnapshot(
        Workspace? Workspace,
        IReadOnlyList<WorkspaceRepositoryLinkIndexEntry> Index,
        WorkspaceRepositoryHeaderStateDto? HeaderState,
        string Search,
        ContextView Context,
        CancellationToken QueryToken)
    {
        public int ContextGeneration => Context.Generation;
    }

    /// <summary>Load step: reads the header, index and header state. Assigns no page field, so it may run on a job thread.</summary>
    private async Task<WorkspaceReloadSnapshot> LoadWorkspaceReloadSnapshotAsync()
    {
        var context = ShownContext;
        var contextId = context.Id;
        var isWorkspaceContext = !context.IsFeature;
        var capabilities = _capabilities;
        var search = _effectiveSearch;
        var token = _queryLoader.GetQueryToken();
        var w = await ScopedExecutor.ExecuteAsync<WorkspaceRepository, Workspace?>(
            repo => repo.GetHeaderAsync(WorkspaceId));
        if (w == null)
        {
            return new WorkspaceReloadSnapshot(null, [], null, search, context, token);
        }
        // Rebuild index when levels/order may have changed.
        var filter = new WorkspaceRepositoryLinkListFilter(WorkspaceId, search);
        var index = await LinkListQueryService.GetIndexAsync(filter, contextId, isWorkspaceContext, token);
        var headerState = await LinkListQueryService.GetHeaderStateAsync(
            WorkspaceId, contextId, isWorkspaceContext, capabilities, token);
        return new WorkspaceReloadSnapshot(w, index, headerState, search, context, token);
    }

    /// <summary>Apply step: swaps the page collections. Must run on the dispatcher (the markup reads these fields).
    /// Drops the snapshot when the page is gone or the user switched context since it was loaded.</summary>
    private async Task ApplyWorkspaceReloadSnapshotAsync(WorkspaceReloadSnapshot snapshot)
    {
        if (!PageStateApplyGuard.ShouldApply(_disposed, snapshot.ContextGeneration, _contextGeneration))
        {
            return;
        }
        if (snapshot.Workspace == null)
        {
            _loadError = "Workspace not found.";
            ClearGridState();
            StateHasChanged();
            return;
        }
        workspace = snapshot.Workspace;
        // The visible slot range is recomputed below from the live scroll pixel position rather than reusing
        // old slot indices, since a level split/merge shifts slot positions in the rebuilt list.
        BuildSlots(snapshot.Index);
        totalCount = snapshot.Index.Count;
        _appliedSearch = snapshot.Search;
        _headerState = snapshot.HeaderState;
        var rangeStart = _lastKnownScrollTopPx - (VirtualOverscanSlots * VirtualRowHeightPx);
        var rangeEnd = _lastKnownScrollTopPx + _lastKnownClientHeightPx + (VirtualOverscanSlots * VirtualRowHeightPx);
        var (rebuiltStart, rebuiltEnd) = ComputeRangeForPixelWindow(rangeStart, rangeEnd);
        UpdateVisibleRange(rebuiltStart, Math.Max(-1, rebuiltEnd));
        // The rows on screen are read before the old ones are dropped. Dropping them first left the grid without
        // rows for the time of the query, and any render in between (a job or Git Changes event) showed that as a
        // flicker: five times in 18 s after a Create Feature (logs of 2026-11-25, round 2).
        // Awaited on the dispatcher: the continuation (and the row swap) stays there.
        var slotsVersion = _slotsVersion;
        var rows = await LinkListQueryService.GetByIdsAsync(
            WorkspaceId, RowIdsInSlotRange(_visibleStart, _visibleEnd), snapshot.Context.Id, !snapshot.Context.IsFeature, snapshot.QueryToken);
        if (!PageStateApplyGuard.ShouldApply(_disposed, snapshot.ContextGeneration, _contextGeneration)
            || snapshot.QueryToken.IsCancellationRequested
            || slotsVersion != _slotsVersion)
        {
            return;
        }
        _tooltipLoadedRepoIds.Clear();
        _tooltipLoadInFlight.Clear();
        ApplyItemsFromDtos(rows, replace: true);
        if (_virtualScrollAttached)
        {
            try
            {
                await JSRuntime.InvokeVoidAsync("grayMoonVirtualScroll.setTotalHeight", _tbodyRef, TotalScrollHeightPx());
            }
            catch (JSDisconnectedException) { }
            catch (InvalidOperationException) { }
        }
        ApplySyncStateFromLoadedItems();
        StateHasChanged();
    }

    /// <summary>Called when WorkspaceSynced is received (or after an operation): refresh header + visible rows only.
    /// Callable from any thread: the load step runs where it is called, the apply step always on the dispatcher.</summary>
    /// <param name="onFailed">Runs when the repositories could not be read again. Not for a page that was left: it shows nothing any more.</param>
    private async Task RefreshFromSync(Action? onFailed = null)
    {
        if (_disposed) return;
        await _reloadGate.WaitAsync();
        try
        {
            if (_disposed) return;
            try
            {
                LogGridLoad("refresh");
                var snapshot = await LoadWorkspaceReloadSnapshotAsync();
                if (_disposed) return;
                await InvokeAsync(() => ApplyWorkspaceReloadSnapshotAsync(snapshot));
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException ex)
            {
                Logger.LogDebug(ex, "Reload skipped (page or context disposed) for workspace {WorkspaceId}", WorkspaceId);
            }
            catch (InvalidOperationException ex)
            {
                // Only the dispatcher hand-off of a torn-down circuit lands here now; the swap itself runs on the dispatcher.
                Logger.LogDebug(ex, "Reload skipped (circuit gone) for workspace {WorkspaceId}", WorkspaceId);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "RefreshFromSync failed for workspace {WorkspaceId}", WorkspaceId);
                if (!_disposed)
                    onFailed?.Invoke();
            }
        }
        finally
        {
            _reloadGate.Release();
        }
    }
    private void CancelBackgroundWork()
    {
        try
        {
            _backgroundWorkCts?.Cancel();
            _backgroundWorkCts?.Dispose();
        }
        catch
        {
        }
        _backgroundWorkCts = null;
        _queryLoader.CancelQuery();
    }
    private async Task EnsureTooltipDataForRepoAsync(int repositoryId)
    {
        if (!_presentation.ShowDependencyMetrics)
        {
            return;
        }
        if (_tooltipLoadedRepoIds.Contains(repositoryId) || !_tooltipLoadInFlight.Add(repositoryId))
        {
            return;
        }
        try
        {
            // Captured before the first await: a context switch while the queries run must not mix two
            // contexts' lines, and a result for the old context is dropped below.
            var contextId = RequireSelectedContextId();
            var isFeatureContext = _isFeatureContext;
            var contextGeneration = _contextGeneration;
            await using var scope = ServiceScopeFactory.CreateAsyncScope();
            var projectRepo = scope.ServiceProvider.GetRequiredService<WorkspaceProjectRepository>();
            var fileVersionService = scope.ServiceProvider.GetRequiredService<WorkspaceFileVersionService>();
            var customDepRepo = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryCustomDependencyRepository>();
            var mismatched = await projectRepo.GetMismatchedDependencyLinesForRepoAsync(WorkspaceId, repositoryId, contextId);
            var allDeps = await projectRepo.GetPackageDependencyLinesForRepoAsync(WorkspaceId, repositoryId, contextId);
            var mismatchedFiles = await fileVersionService.GetMismatchedFileVersionLinesForRepoAsync(WorkspaceId, contextId, repositoryId);
            var fileStatuses = await fileVersionService.GetFileLineStatusForRepoAsync(WorkspaceId, contextId, repositoryId);
            var linkListQuery = scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryLinkListQueryService>();
            var repoVersionMap = await linkListQuery.GetGitVersionNameMapAsync(
                WorkspaceId, contextId, !isFeatureContext);
            var allFileLines = await fileVersionService.GetAllFileVersionLinesForRepoAsync(WorkspaceId, contextId, repositoryId, repoVersionMap);
            var custom = await customDepRepo.GetCustomDependencyNamesForRepoAsync(WorkspaceId, repositoryId);
            if (!PageStateApplyGuard.ShouldApply(_disposed, contextGeneration, _contextGeneration))
                return;
            var mismatchDict = _mismatchedDependencyLinesByRepo as Dictionary<int, IReadOnlyList<DependencyMismatchLine>>
                ?? _mismatchedDependencyLinesByRepo.ToDictionary(kv => kv.Key, kv => kv.Value);
            mismatchDict[repositoryId] = mismatched
                .Select(t => new DependencyMismatchLine(t.PackageId, t.CurrentVersion, t.NewVersion))
                .ToList();
            _mismatchedDependencyLinesByRepo = mismatchDict;
            var allDepDict = _allDependencyLinesByRepo as Dictionary<int, IReadOnlyList<DependencyLine>>
                ?? _allDependencyLinesByRepo.ToDictionary(kv => kv.Key, kv => kv.Value);
            allDepDict[repositoryId] = allDeps.Select(t => new DependencyLine(t.PackageId, t.Version)).ToList();
            _allDependencyLinesByRepo = allDepDict;
            var mismatchFileDict = _mismatchedFileVersionLinesByRepo as Dictionary<int, IReadOnlyList<FileVersionMismatchLine>>
                ?? _mismatchedFileVersionLinesByRepo.ToDictionary(kv => kv.Key, kv => kv.Value);
            mismatchFileDict[repositoryId] = mismatchedFiles
                .Select(t => new FileVersionMismatchLine(t.FileName, t.TokenName, t.CurrentValue, t.ExpectedValue, t.NotCheckedReason))
                .ToList();
            _mismatchedFileVersionLinesByRepo = mismatchFileDict;
            var fileStatusDict = _fileLineStatusByRepo as Dictionary<int, IReadOnlyList<WorkspaceFileLineStatus>>
                ?? _fileLineStatusByRepo.ToDictionary(kv => kv.Key, kv => kv.Value);
            fileStatusDict[repositoryId] = fileStatuses;
            _fileLineStatusByRepo = fileStatusDict;
            var allFileDict = _allFileVersionLinesByRepo as Dictionary<int, IReadOnlyList<FileVersionDisplayLine>>
                ?? _allFileVersionLinesByRepo.ToDictionary(kv => kv.Key, kv => kv.Value);
            allFileDict[repositoryId] = allFileLines
                .Select(t => new FileVersionDisplayLine(t.FileName, t.TokenName, t.Version))
                .ToList();
            _allFileVersionLinesByRepo = allFileDict;
            var customDict = _customDependencyLinesByRepo as Dictionary<int, IReadOnlyList<string>>
                ?? _customDependencyLinesByRepo.ToDictionary(kv => kv.Key, kv => kv.Value);
            customDict[repositoryId] = custom;
            _customDependencyLinesByRepo = customDict;
            _tooltipLoadedRepoIds.Add(repositoryId);
            // MERGE NOTE (keep when merging into branches ahead of main):
            // Tooltip markup is omitted until this load finishes. If the user is still hovering
            // when we render it, mouseenter does not re-fire, so dependency-badge-tooltip.js never
            // positions the popup (it remains at -9999px) while the metrics-block title hint still
            // shows — requiring a leave/re-hover. Reposition after this render; the JS file also
            // MutationObserver-watches for the tip. Dropping either path reintroduces the bug.
            await InvokeAsync(async () =>
            {
                StateHasChanged();
                await Task.Yield();
                try
                {
                    await JSRuntime.InvokeVoidAsync("grayMoonDependencyBadgeTooltip.repositionOpen");
                }
                catch (JSDisconnectedException)
                {
                }
                catch (InvalidOperationException)
                {
                    // Circuit/JS runtime gone (navigated away) during lazy tooltip load.
                }
            });
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Tooltip load failed for RepositoryId={RepositoryId}", repositoryId);
        }
        finally
        {
            _tooltipLoadInFlight.Remove(repositoryId);
        }
    }
    private void OnDependencyBadgeMouseEnter(int repositoryId) =>
        _ = EnsureTooltipDataForRepoAsync(repositoryId);
}
