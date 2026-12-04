using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Data;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Documents;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Documents;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// Documents: every markdown file under the selected context root in one searchable grid, and a reading view.
/// The catalog comes from the Worker (a disposable SQLite file inside the context root); the Git state is read
/// from the stored Git Changes projection. This file holds the catalog, the grid and the session rules;
/// <c>WorkspaceDocuments.Reading.cs</c> holds the reading view.
/// </summary>
/// <remarks>
/// Page rules (<c>AGENTS.md</c>, "Blazor page jobs"): every method here runs on the dispatcher; the heavy in-memory
/// work (merge, filter, sort, tree) runs in <c>Task.Run</c> on values captured before it and is assigned after a
/// generation check. The context id is captured before the first await of every flow.
/// </remarks>
public sealed partial class WorkspaceDocuments : IAsyncDisposable
{
    private enum CatalogPhase
    {
        Loading,
        Scanning,
        Ready,
        Blocked,
    }

    [Parameter] public int WorkspaceId { get; set; }

    [Parameter, PageQuery("context")]
    public int? ContextQuery { get; set; }

    [Inject] private IWorkspaceDocumentsOperations Operations { get; set; } = default!;
    [Inject] private WorkspaceContextNavigationService ContextNavigation { get; set; } = default!;
    [Inject] private IDbContextFactory<AppDbContext> DbContextFactory { get; set; } = default!;
    [Inject] private MarkdownProseDiffService ProseDiff { get; set; } = default!;
    [Inject] private MarkdownImageEmbedder Embedder { get; set; } = default!;
    [Inject] private IToastService ToastService { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IJSRuntime JSRuntime { get; set; } = default!;
    [Inject] private ILogger<WorkspaceDocuments> Logger { get; set; } = default!;

    /// <summary>Which <c>?context=</c> value the page shows, and the guard for results that arrive late.</summary>
    private readonly PageContextBinding _contextBinding = new();

    private WorkspaceFeatureContextId? _selectedContextId;
    private bool _isSpecialWorkspace = true;
    private string? _featureName;
    private CancellationTokenSource? _sessionCts;
    private bool _disposed;

    private ElementReference _pageElement;
    private IJSObjectReference? _module;
    private DotNetObjectReference<WorkspaceDocuments>? _selfReference;
    private HubConnection? _hubConnection;

    private string? _workspaceName;
    private string? _rootLabel;

    private CatalogPhase _phase = CatalogPhase.Loading;
    private string? _blockedMessage;
    private string? _notice;

    /// <summary>The catalog as last read. Replaced, never changed in place: a background merge may be reading it.</summary>
    private IReadOnlyList<DocumentCatalogEntry> _entries = [];
    private long? _lastFullScanUtcTicks;
    private bool _lastScanWasPartial;

    private DocumentGitOverlay _overlay = DocumentGitOverlay.Empty;
    private List<DocumentRepositoryRoot> _repositoriesLongestFirst = [];
    private string? _overlayError;

    private List<DocumentRow> _rows = [];
    private Dictionary<string, DocumentRow> _rowByPath = new(StringComparer.OrdinalIgnoreCase);
    private List<DocumentRow> _visible = [];
    private IReadOnlyList<string> _highlightTerms = [];
    private int _changedCount;

    private string _query = string.Empty;
    private bool _changedOnly;
    private DocumentSortColumn _sortColumn = DocumentSortColumn.Modified;
    private bool _sortDescending = true;

    private bool _scanInFlight;
    private bool _statusRefreshInFlight;
    /// <summary>A scan of this session saw the whole folder: a search that finds nothing is final.</summary>
    private bool _scannedThisSession;
    /// <summary>The one scan a session starts by itself (missing catalog, or a search that finds nothing) was started.</summary>
    private bool _automaticScanStarted;

    private int _rebuildVersion;
    private int _overlaySignalVersion;

    private bool IsRefreshing => _scanInFlight || _statusRefreshInFlight;

    private int ChangedCount => _changedCount;

    private bool HasFilter => _changedOnly || !string.IsNullOrWhiteSpace(_query);

    private string CountText
    {
        get
        {
            if (_phase != CatalogPhase.Ready)
                return _phase == CatalogPhase.Blocked ? string.Empty : ((char)0xA0).ToString();
            var total = $"{_rows.Count:N0} {(_rows.Count == 1 ? "document" : "documents")}";
            return HasFilter ? $"{_visible.Count:N0} of {total}" : total;
        }
    }

    private string? IndexedText =>
        _phase == CatalogPhase.Ready && _lastFullScanUtcTicks is { } ticks
            ? $"- scanned {DocumentTimeText.Relative(ticks, TimeProvider.System)}{(_lastScanWasPartial ? " (some folders could not be read)" : null)}"
            : null;

    private string? IndexedTitle =>
        _lastFullScanUtcTicks is { } ticks
            ? $"The folder was last scanned for markdown files at {DocumentTimeText.Exact(ticks, TimeProvider.System)}. Refresh scans it again."
            : null;

    /// <summary>Why the Status column cannot be trusted to mean "clean"; null when Git status is available.</summary>
    private string? GitStatusUnavailableReason =>
        _overlayError
        ?? (_phase == CatalogPhase.Ready && !_overlay.Repositories.Any(r => r.HasStoredStatus)
            ? "No Git status is stored for this context yet. Refresh reads it."
            : null);

    private string EmptyTitle
    {
        get
        {
            if (_scanInFlight)
                return "Looking on disk";
            if (_rows.Count == 0)
                return "No markdown files";
            if (_changedOnly && GitStatusUnavailableReason is not null)
                return "Git status is unavailable";
            return _changedOnly && string.IsNullOrWhiteSpace(_query) ? "No changed documents" : "No documents match";
        }
    }

    private string EmptyText
    {
        get
        {
            if (_scanInFlight)
                return "Scanning the folder for markdown files...";
            if (_rows.Count == 0)
                return "This folder holds no markdown files. Refresh scans it again.";
            if (_changedOnly && GitStatusUnavailableReason is { } reason)
                return reason;
            if (_changedOnly && string.IsNullOrWhiteSpace(_query))
                return "Git reports no changed markdown file in this context.";
            return _scannedThisSession
                ? "The folder was scanned in this session and nothing matches."
                : "Nothing in the list matches. Refresh scans the folder again.";
        }
    }

    protected override async Task OnInitializedAsync()
    {
        var info = await ContextNavigation.ResolveForPageAsync(WorkspaceId, ContextQuery);
        await SelectContextAsync(info);
    }

    /// <summary>Browser back and forward change <c>?context=</c> while the page stays open; the selector is not involved.</summary>
    protected override async Task OnParametersSetAsync()
    {
        if (!_contextBinding.QueryChanged(ContextQuery))
            return;

        var info = await ContextNavigation.ResolveQueryChangeAsync(WorkspaceId, ContextQuery);
        if (_contextBinding.QueryChanged(ContextQuery))
            await SelectContextAsync(info);
    }

    private async Task OnSelectedContextChangedAsync(WorkspaceFeatureContextId contextId)
        => await SelectContextAsync(await ContextNavigation.ResolveSelectionAsync(WorkspaceId, contextId));

    private async Task SelectContextAsync(WorkspaceFeatureContextInfo info)
    {
        _selectedContextId = info.ContextId;
        _isSpecialWorkspace = info.IsSpecialWorkspace;
        _featureName = info.IsSpecialWorkspace ? null : info.FeatureName;
        _contextBinding.Bind(info.ContextId, info.IsSpecialWorkspace);
        // The requests of the context that was left end now; what they still return is dropped by the generation.
        _sessionCts?.Cancel();
        await _contextBinding.RunLatestAsync(LoadAsync);
    }

    /// <summary>Try again: a new session for the same context. The new generation drops what the old one still returns.</summary>
    private Task ReloadAsync()
    {
        if (_selectedContextId is not { } contextId)
            return Task.CompletedTask;

        _contextBinding.Bind(contextId, _isSpecialWorkspace);
        _sessionCts?.Cancel();
        return _contextBinding.RunLatestAsync(LoadAsync);
    }

    /// <summary>Starts a session: one activation of the page for one context.</summary>
    private async Task LoadAsync()
    {
        var generation = _contextBinding.Generation;
        if (_selectedContextId is not { } contextId)
            return;

        var session = new CancellationTokenSource();
        _sessionCts = session;
        var ct = session.Token;

        await ResetSessionAsync();
        _phase = CatalogPhase.Loading;
        StateHasChanged();

        try
        {
            string? workspaceName;
            await using (var db = await DbContextFactory.CreateDbContextAsync(ct))
            {
                workspaceName = await db.Workspaces.AsNoTracking()
                    .Where(w => w.WorkspaceId == WorkspaceId)
                    .Select(w => w.Name)
                    .FirstOrDefaultAsync(ct);
            }

            if (!_contextBinding.IsCurrent(generation, _disposed))
                return;

            if (workspaceName is null)
            {
                Block("Workspace not found.");
                return;
            }

            _workspaceName = workspaceName;
            _rootLabel = _featureName ?? workspaceName;

            await LoadOverlayAsync(generation, contextId, ct);
            if (!_contextBinding.IsCurrent(generation, _disposed))
                return;

            var snapshot = await Operations.ReadCatalogAsync(contextId, ct);
            if (!_contextBinding.IsCurrent(generation, _disposed))
                return;

            if (snapshot.State == DocumentStates.Missing)
            {
                // No catalog yet: the one scan this session starts by itself. It is not awaited here, so a context
                // switch is not held up by it.
                _automaticScanStarted = true;
                _phase = CatalogPhase.Scanning;
                StateHasChanged();
                _ = RunScanAsync(generation, contextId, ct, userRequested: false);
                return;
            }

            if (!snapshot.IsReady)
            {
                Block(CatalogMessage(snapshot.State, snapshot.Message));
                return;
            }

            ApplySnapshot(snapshot);
            _phase = CatalogPhase.Ready;
            await RebuildRowsAsync(generation);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to load documents for workspace {WorkspaceId}", WorkspaceId);
            if (_contextBinding.IsCurrent(generation, _disposed))
                Block("Documents could not be loaded. See logs for details.");
        }
    }

    private bool IsCurrent(int generation) => _contextBinding.IsCurrent(generation, _disposed);

    private void Block(string message)
    {
        _phase = CatalogPhase.Blocked;
        _blockedMessage = message;
        StateHasChanged();
    }

    private void ApplySnapshot(DocumentCatalogSnapshot snapshot)
    {
        _entries = snapshot.Entries;
        _lastFullScanUtcTicks = snapshot.LastFullScanUtcTicks;
        _lastScanWasPartial = snapshot.LastScanWasPartial;
    }

    /// <summary>Clears everything that belongs to the session that ended.</summary>
    private async Task ResetSessionAsync()
    {
        _rebuildVersion++;
        _overlaySignalVersion++;
        _entries = [];
        _lastFullScanUtcTicks = null;
        _lastScanWasPartial = false;
        _overlay = DocumentGitOverlay.Empty;
        _repositoriesLongestFirst = [];
        _overlayError = null;
        _rows = [];
        _rowByPath = new Dictionary<string, DocumentRow>(StringComparer.OrdinalIgnoreCase);
        _visible = [];
        _changedCount = 0;
        _blockedMessage = null;
        _notice = null;
        _scanInFlight = false;
        _statusRefreshInFlight = false;
        _scannedThisSession = false;
        _automaticScanStarted = false;
        await ResetReadingAsync();
    }

    private static string CatalogMessage(string state, string? message) =>
        !string.IsNullOrWhiteSpace(message)
            ? message
            : state switch
            {
                DocumentStates.Conflict => "The folder .graymoon-documents in this context was not created by GrayMoon, so Documents does not use it.",
                DocumentStates.RootMissing => "The folder of this context is not on disk.",
                DocumentStates.Busy => "The documents index is busy. Try again in a moment.",
                DocumentStates.RemovalInProgress => "This Feature is being removed.",
                DocumentStates.Unavailable => "The Worker is not available.",
                _ => "The documents index could not be read.",
            };

    // ---- Git overlay ----

    private async Task LoadOverlayAsync(int generation, WorkspaceFeatureContextId contextId, CancellationToken ct)
    {
        DocumentGitOverlay overlay;
        string? error = null;
        try
        {
            overlay = await Operations.GetGitOverlayAsync(WorkspaceId, contextId, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The catalog is shown without the Git layer; the Status column says "unknown".
            Logger.LogWarning(ex, "Failed to read the Git projection for the Documents page (workspace {WorkspaceId})", WorkspaceId);
            overlay = DocumentGitOverlay.Empty;
            error = "Git status could not be read. See logs for details.";
        }

        if (!_contextBinding.IsCurrent(generation, _disposed))
            return;

        _overlay = overlay;
        _overlayError = error;
        _repositoriesLongestFirst = overlay.Repositories.OrderByDescending(r => r.RelativePrefix.Length).ToList();
    }

    /// <summary>The stored projection of this context changed. Signals arrive in bursts; the last one of a burst reads.</summary>
    private async Task OnGitChangesSignalAsync()
    {
        if (_disposed || _phase != CatalogPhase.Ready || _selectedContextId is not { } contextId || _sessionCts is not { } session)
            return;

        var generation = _contextBinding.Generation;
        var version = ++_overlaySignalVersion;
        var ct = session.Token;
        try
        {
            await Task.Delay(300, ct);
            if (version != _overlaySignalVersion || !_contextBinding.IsCurrent(generation, _disposed))
                return;

            await LoadOverlayAsync(generation, contextId, ct);
            if (version != _overlaySignalVersion || !_contextBinding.IsCurrent(generation, _disposed))
                return;

            await RebuildRowsAsync(generation);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to apply a Git status update on the Documents page");
        }
    }

    // ---- Rows: merge, filter, sort ----

    private sealed record BuiltRows(
        List<DocumentRow> Rows, Dictionary<string, DocumentRow> ByPath, List<DocumentRow> Visible, int ChangedCount, bool QueryMatchesAny);

    /// <summary>Builds the rows from the catalog and the overlay, then filters and sorts them. Off the dispatcher; applied on it.</summary>
    private async Task RebuildRowsAsync(int generation)
    {
        var version = ++_rebuildVersion;
        var entries = _entries;
        var overlay = _overlay;
        var (query, changedOnly, column, descending) = (_query, _changedOnly, _sortColumn, _sortDescending);

        var built = await Task.Run(() =>
        {
            var rows = DocumentCatalogMerger.Merge(entries, overlay);
            var byPath = new Dictionary<string, DocumentRow>(rows.Count, StringComparer.OrdinalIgnoreCase);
            var changed = 0;
            foreach (var row in rows)
            {
                byPath[row.RelativePath] = row;
                if (row.IsChanged)
                    changed++;
            }

            return Filter(rows, byPath, changed, query, changedOnly, column, descending);
        });

        if (version != _rebuildVersion || !_contextBinding.IsCurrent(generation, _disposed))
            return;

        ApplyBuilt(built, query);
        _treeStale = true;
        await OnRowsChangedAsync(generation);
    }

    /// <summary>Filters and sorts the rows the page already has.</summary>
    private async Task RefilterAsync()
    {
        var generation = _contextBinding.Generation;
        var version = ++_rebuildVersion;
        var (rows, byPath, changed) = (_rows, _rowByPath, _changedCount);
        var (query, changedOnly, column, descending) = (_query, _changedOnly, _sortColumn, _sortDescending);

        var built = await Task.Run(() => Filter(rows, byPath, changed, query, changedOnly, column, descending));
        if (version != _rebuildVersion || !_contextBinding.IsCurrent(generation, _disposed))
            return;

        ApplyBuilt(built, query);
        UpdateWalkIndex();
        StateHasChanged();
        StartAutomaticScanIfNothingMatches(generation);
    }

    private static BuiltRows Filter(
        List<DocumentRow> rows, Dictionary<string, DocumentRow> byPath, int changedCount,
        string query, bool changedOnly, DocumentSortColumn column, bool descending)
    {
        var visible = DocumentRowQuery.Apply(rows, query, changedOnly, column, descending);
        // Only a query that matches no catalog row at all is a reason to look on disk; the toggle never is.
        var matchesAny = visible.Count > 0 || (changedOnly && DocumentRowQuery.AnyMatch(rows, query));
        return new BuiltRows(rows, byPath, visible, changedCount, matchesAny);
    }

    private void ApplyBuilt(BuiltRows built, string query)
    {
        _rows = built.Rows;
        _rowByPath = built.ByPath;
        _visible = built.Visible;
        _changedCount = built.ChangedCount;
        _queryMatchesAny = built.QueryMatchesAny;
        _highlightTerms = DocumentSearchMatcher.GetNameTerms(query);
    }

    /// <summary>
    /// A complete, valid query that matches nothing starts the session's one automatic scan: the file may have been
    /// created after the last scan. After a scan that saw the whole folder, nothing found is the answer.
    /// </summary>
    private void StartAutomaticScanIfNothingMatches(int generation)
    {
        if (_queryMatchesAny || _scannedThisSession || _automaticScanStarted || _scanInFlight
            || _phase != CatalogPhase.Ready || !DocumentSearchMatcher.IsCompleteQuery(_query)
            || _selectedContextId is not { } contextId || _sessionCts is not { } session)
            return;

        _automaticScanStarted = true;
        _ = RunScanAsync(generation, contextId, session.Token, userRequested: false);
    }

    private async Task OnQueryChangedAsync(string value)
    {
        _query = value ?? string.Empty;
        await RefilterAsync();
    }

    private async Task OnSearchKeyDownAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Escape" && _query.Length > 0)
        {
            _query = string.Empty;
            await RefilterAsync();
        }
        else if (e.Key is "ArrowDown" or "Enter" && _module is not null)
        {
            // From the box straight into the list: the first row takes the focus.
            await InvokeModuleAsync("focusFirstRow", _pageElement);
        }
    }

    private async Task OnChangedOnlyChangedAsync(ChangeEventArgs e)
    {
        _changedOnly = e.Value is true;
        await RefilterAsync();
    }

    private async Task OnSortAsync(DocumentSortColumn column)
    {
        if (_sortColumn == column)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = column;
            // Newest first for a time; A to Z, and problems first, for the others.
            _sortDescending = column == DocumentSortColumn.Modified;
        }

        await RefilterAsync();
    }

    // ---- Scan and Refresh ----

    /// <summary>Refresh: scan the folder again and ask for one Git status refresh. Query, sort, toggle and scroll position stay.</summary>
    private async Task RefreshAsync()
    {
        if (IsRefreshing || _selectedContextId is not { } contextId || _sessionCts is not { } session)
            return;

        var generation = _contextBinding.Generation;
        var ct = session.Token;
        await Task.WhenAll(
            RunScanAsync(generation, contextId, ct, userRequested: true),
            RefreshGitStatusAsync(generation, contextId, ct));
    }

    private async Task RefreshGitStatusAsync(int generation, WorkspaceFeatureContextId contextId, CancellationToken ct)
    {
        _statusRefreshInFlight = true;
        StateHasChanged();
        try
        {
            var error = await Operations.RefreshGitStatusAsync(WorkspaceId, contextId, ct);
            if (!_contextBinding.IsCurrent(generation, _disposed))
                return;

            if (error is not null)
            {
                ToastService.ShowError(error);
                return;
            }

            // The snapshots also arrive as hub signals; this read covers a hub connection that is down.
            await LoadOverlayAsync(generation, contextId, ct);
            if (_contextBinding.IsCurrent(generation, _disposed) && _phase == CatalogPhase.Ready)
                await RebuildRowsAsync(generation);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Git status refresh failed on the Documents page (workspace {WorkspaceId})", WorkspaceId);
            if (_contextBinding.IsCurrent(generation, _disposed))
                ToastService.ShowError("Git status could not be refreshed. See logs for details.");
        }
        finally
        {
            if (_contextBinding.IsCurrent(generation, _disposed))
            {
                _statusRefreshInFlight = false;
                StateHasChanged();
            }
        }
    }

    /// <summary>
    /// One scan of the context root. A scan that fails, is cancelled, is partial or exceeds the limit leaves the
    /// list as it was and says why; it is not repeated by itself.
    /// </summary>
    private async Task RunScanAsync(int generation, WorkspaceFeatureContextId contextId, CancellationToken ct, bool userRequested)
    {
        if (_scanInFlight)
            return;

        _scanInFlight = true;
        StateHasChanged();
        try
        {
            var result = await Operations.ScanAsync(contextId, ct);
            if (!_contextBinding.IsCurrent(generation, _disposed))
                return;

            if (result.Published)
            {
                var snapshot = await Operations.ReadCatalogAsync(contextId, ct);
                if (!_contextBinding.IsCurrent(generation, _disposed))
                    return;

                if (!snapshot.IsReady)
                {
                    ReportScanProblem(CatalogMessage(snapshot.State, snapshot.Message));
                    return;
                }

                ApplySnapshot(snapshot);
                _phase = CatalogPhase.Ready;
                _blockedMessage = null;
                if (result.IsComplete)
                {
                    _scannedThisSession = true;
                    _notice = null;
                    if (userRequested)
                        ToastService.Show(ScanSummary(result));
                }
                else
                {
                    _notice = PartialScanMessage(result);
                }

                // The scan is over for the rows that are built now: a search that still finds nothing is final.
                _scanInFlight = false;
                await RebuildRowsAsync(generation);
                return;
            }

            ReportScanProblem(ScanProblemMessage(result));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Documents scan failed (workspace {WorkspaceId})", WorkspaceId);
            if (_contextBinding.IsCurrent(generation, _disposed))
                ReportScanProblem("The scan failed. See logs for details.");
        }
        finally
        {
            if (_contextBinding.IsCurrent(generation, _disposed))
            {
                _scanInFlight = false;
                StateHasChanged();
            }
        }
    }

    /// <summary>With a list on screen the reason is shown above it; without one it is the page's state.</summary>
    private void ReportScanProblem(string message)
    {
        if (_phase == CatalogPhase.Ready)
        {
            _notice = message;
            StateHasChanged();
        }
        else
        {
            Block(message);
        }
    }

    private static string ScanSummary(DocumentScanResult result)
    {
        var total = $"{result.DocumentCount:N0} {(result.DocumentCount == 1 ? "document" : "documents")}";
        if (result.Rebuilt)
            return $"{total} found.";
        return result.Added + result.Updated + result.Removed == 0
            ? $"{total}. Nothing changed on disk."
            : $"{total}: {result.Added:N0} new, {result.Updated:N0} updated, {result.Removed:N0} removed.";
    }

    private static string PartialScanMessage(DocumentScanResult result)
    {
        var shown = string.Join(", ", result.InaccessiblePrefixes.Take(3));
        var more = result.InaccessibleCount > 3 ? $" and {result.InaccessibleCount - 3:N0} more" : null;
        return $"{result.InaccessibleCount:N0} {(result.InaccessibleCount == 1 ? "folder" : "folders")} could not be read ({shown}{more}). "
               + "Documents under them are listed as they were. Refresh tries again.";
    }

    private static string ScanProblemMessage(DocumentScanResult result) =>
        !string.IsNullOrWhiteSpace(result.Message)
            ? result.Message
            : result.Outcome switch
            {
                DocumentStates.Cancelled => "The scan was cancelled. The list is as it was.",
                DocumentStates.LimitExceeded => "This folder holds more markdown files than Documents lists. The list is as it was.",
                _ => CatalogMessage(result.Outcome, null),
            };

    // ---- Browser side ----

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _disposed)
            return;

        _hubConnection = WorkspaceSyncHubConnectionHelper.Create(NavigationManager);
        // (workspaceId, contextId, repositoryId, contentDigest): the stored projection of one repository changed.
        _hubConnection.On<int, int, int, string?>("ContextGitChangesUpdated", (workspaceId, contextId, _, _) =>
        {
            if (workspaceId != WorkspaceId || _disposed)
                return Task.CompletedTask;

            return InvokeAsync(() =>
                _selectedContextId is { } selected && selected.Value == contextId
                    ? OnGitChangesSignalAsync()
                    : Task.CompletedTask);
        });
        _ = WorkspaceSyncHubConnectionHelper.TryStartAsync(_hubConnection, Logger);

        try
        {
            _module = await JSRuntime.InvokeAsync<IJSObjectReference>("import", "./Components/Pages/WorkspaceDocuments.razor.js");
            _selfReference = DotNetObjectReference.Create(this);
            await _module.InvokeVoidAsync("init", _pageElement, _selfReference);
            await LoadPreferencesAsync();
        }
        catch (JSDisconnectedException)
        {
        }
        catch (JSException ex)
        {
            Logger.LogDebug(ex, "The Documents page script could not be started");
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>A page shortcut from the script: Escape, Alt+Left, Alt+Up, Alt+Down.</summary>
    [JSInvokable]
    public Task OnShortcutAsync(string name)
    {
        if (_disposed || !IsReading)
            return Task.CompletedTask;

        return name switch
        {
            "return" => ReturnToGridAsync(),
            "back" => GoBackAsync(),
            "previous" => WalkAsync(-1),
            "next" => WalkAsync(1),
            _ => Task.CompletedTask,
        };
    }

    private async Task InvokeModuleAsync(string identifier, params object?[] args)
    {
        if (_module is null || _disposed)
            return;

        try
        {
            await _module.InvokeVoidAsync(identifier, args);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (JSException ex)
        {
            Logger.LogDebug(ex, "Documents page script call {Identifier} failed", identifier);
        }
        catch (InvalidOperationException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();

        if (_hubConnection is not null)
        {
            // Disposing the connection removes its handlers.
            await _hubConnection.DisposeAsync();
        }

        if (_module is not null)
        {
            try
            {
                await _module.InvokeVoidAsync("dispose", _pageElement);
                await _module.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
            }
            catch (JSException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        _selfReference?.Dispose();
    }
}
