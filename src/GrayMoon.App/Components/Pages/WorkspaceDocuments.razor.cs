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
[KeepsInstanceOnQueryChange]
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
    [Inject] private WorkspaceDocumentsViewMemory ViewMemory { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IJSRuntime JSRuntime { get; set; } = default!;
    [Inject] private ILogger<WorkspaceDocuments> Logger { get; set; } = default!;
    [Inject] private AppActivityStateService ActivityStateService { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;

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
    /// <summary>The status letters the documents carry, with their counts.</summary>
    private IReadOnlyList<DocumentStatusLetter> _statusLetters = [];
    /// <summary>The toggles of the search box: <see cref="_statusLetters"/> and what is switched on.</summary>
    private IReadOnlyList<DocumentStatusLetter> _statusToggles = [];

    private string _query = string.Empty;
    /// <summary>The status letters switched on. Replaced, never changed in place: a rebuild reads it off the dispatcher.</summary>
    private HashSet<string> _statusFilter = new(StringComparer.Ordinal);
    private DocumentSortColumn _sortColumn = DocumentSortColumn.Modified;
    private bool _sortDescending = true;

    /// <summary>What asked for a scan.</summary>
    private enum ScanCause
    {
        /// <summary>The user's Refresh: its result is reported.</summary>
        Refresh,
        /// <summary>No catalog yet, or a search that finds nothing.</summary>
        Missing,
        /// <summary>The list was behind the disk (<see cref="_scheduler"/>). It runs without a message when it succeeds.</summary>
        Planned,
    }

    /// <summary>Knows whether the list is behind the disk and when it is scanned again by itself.</summary>
    private DocumentRefreshScheduler _scheduler = default!;

    private bool _scanInFlight;
    private bool _statusRefreshInFlight;
    /// <summary>A scan of this session saw the whole folder: a search that finds nothing is final.</summary>
    private bool _scannedThisSession;
    /// <summary>The one scan a session starts by itself (missing catalog, or a search that finds nothing) was started.</summary>
    private bool _automaticScanStarted;

    private int _rebuildVersion;
    /// <summary>The stored projection changed since it was last read.</summary>
    private bool _overlaySignalled;
    /// <summary>The repositories (RepositoryId) whose status changed since the projection was last read.</summary>
    private readonly HashSet<int> _signalledRepositories = [];
    /// <summary>One loop reads the projection; a signal that arrives meanwhile makes it read once more.</summary>
    private bool _overlayReadRunning;

    private bool IsRefreshing => _scanInFlight || _statusRefreshInFlight;

    private string RefreshStatusText => _scanInFlight ? "Scanning for documents..." : "Refreshing Git status...";

    private bool HasStatusFilter => _statusFilter.Count > 0;

    private static string StatusToggleTitle(DocumentStatusLetter toggle, bool on)
    {
        var count = $"{toggle.Count:N0} {(toggle.Count == 1 ? "document" : "documents")}";
        return on
            ? $"{toggle.Label}: {count}. Shown. Click to stop filtering by it."
            : $"{toggle.Label}: {count}. Click to show only these.";
    }

    private bool HasFilter => HasStatusFilter || !string.IsNullOrWhiteSpace(_query);

    /// <summary>A search a folder click produced, and the phrase it was built around.</summary>
    private sealed record FolderSearch(string Query, string Phrase);

    /// <summary>The last folder click. It counts only while the search is still the one it produced.</summary>
    private FolderSearch? _folderSearch;

    /// <summary>
    /// What the tree follows of the search. After a folder click that is the phrase without the folder: the tree
    /// would otherwise shrink to the clicked folder, and no other folder could be clicked.
    /// </summary>
    private string TreeListQuery =>
        _folderSearch is { } search && string.Equals(search.Query, _query, StringComparison.Ordinal) ? search.Phrase : _query;

    /// <summary>
    /// A folder of the tree was clicked while the list is shown: the search becomes that folder, as <c>path:</c>,
    /// and the phrase that was there. The folder of an earlier click is replaced, not added to.
    /// </summary>
    private async Task SearchFolderAsync(string folderPath)
    {
        var phrase = TreeListQuery;
        var query = DocumentSearchMatcher.InFolder(phrase, folderPath);
        if (query.Length > GrayMoon.Common.Search.FilterSearchExpression.MaxQueryLength)
        {
            ToastService.Show("The search would be too long with this folder.");
            return;
        }

        _folderSearch = new FolderSearch(query, phrase);
        if (string.Equals(query, _query, StringComparison.Ordinal))
            return;

        _query = query;
        RememberView();
        await RefilterAsync();
    }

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
            ? $"Scanned {DocumentTimeText.Relative(ticks, TimeProvider.System)}{(_lastScanWasPartial ? " (some folders could not be read)" : null)}"
            : null;

    private string? IndexedTitle =>
        _lastFullScanUtcTicks is { } ticks
            ? $"The folder was last scanned for markdown files at {DocumentTimeText.Exact(ticks, TimeProvider.System)}. Refresh scans it again."
            : null;

    /// <summary>In place of the scan time while files changed after the last scan; null when nothing new is known.</summary>
    private string? BehindText =>
        _phase != CatalogPhase.Ready || !_scheduler.IsBehind
            ? null
            : _scheduler.StoppedReason is null ? "Changes found, refreshing soon" : "May be out of date";

    private string? BehindTitle =>
        _scheduler.StoppedReason switch
        {
            null => "Files changed after the last scan of the folder. The list is updated by itself.",
            // Only the Worker card says that the Worker is away.
            var reason when MessageText.IsWorkerUnavailable(reason) => "The last scan failed. Refresh scans the folder now.",
            var reason => $"The last scan failed: {reason.TrimEnd('.')}. Refresh scans the folder now.",
        };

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
            if (HasStatusFilter && GitStatusUnavailableReason is not null)
                return "Git status is unavailable";
            return HasStatusFilter && string.IsNullOrWhiteSpace(_query) ? "No documents with this status" : "No documents match";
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
            if (HasStatusFilter && GitStatusUnavailableReason is { } reason)
                return reason;
            if (HasStatusFilter && string.IsNullOrWhiteSpace(_query))
                return "Git reports no markdown file with the selected status in this context.";
            return _scannedThisSession
                ? "The folder was scanned in this session and nothing matches."
                : "Nothing in the list matches. Refresh scans the folder again.";
        }
    }

    protected override async Task OnInitializedAsync()
    {
        _scheduler = new DocumentRefreshScheduler(Clock, OnScanDue);
        _scheduler.SetHidden(ActivityStateService.State == AppActivityState.Hidden);
        _reloads = new DocumentReloadPacer(Clock, OnReloadDue);
        _reloads.SetHidden(ActivityStateService.State == AppActivityState.Hidden);
        ActivityStateService.StateChanged += OnActivityStateChanged;

        // Back on the page in the same tab: the search and the toggles are there from the first render; the
        // document that was open is opened again once the rows are there (RestoreViewAsync). Until then the
        // page shows the document's pane as loading, never the list.
        _viewToRestore = ViewMemory.Get(WorkspaceId);
        if (_viewToRestore is { } view)
        {
            _query = view.Query;
            _statusFilter = new HashSet<string>(view.StatusLetters, StringComparer.Ordinal);
            _restoringDocument = view.DocumentPath is not null;
        }

        var asked = _contextBinding.Ask();
        _contextBinding.OpenedWith(ContextQuery);
        var info = await ContextNavigation.ResolveForPageAsync(WorkspaceId, ContextQuery);
        if (_contextBinding.IsNewest(asked))
            await SelectContextAsync(info);
    }

    /// <summary>What this page showed before it was left; taken once, by the first session whose rows are loaded.</summary>
    private WorkspaceDocumentsViewMemory.View? _viewToRestore;

    /// <summary>
    /// The page was left with a document open and that document is not on screen again yet. The document's pane is
    /// shown as loading in place of the list, so the list is not seen for a moment first. It ends with the restore,
    /// whatever its outcome, and when the session cannot get to it (blocked, or a first scan).
    /// </summary>
    private bool _restoringDocument;

    /// <summary>The document's pane is on screen: with a document, or while the one of the last visit is opened again.</summary>
    private bool ShowsReader => IsReading || _restoringDocument;

    /// <summary>Opens the document that was open when the page was left, when it is still a document of this context.</summary>
    private async Task RestoreViewAsync(WorkspaceFeatureContextId contextId)
    {
        var view = _viewToRestore;
        _viewToRestore = null;
        try
        {
            if (view is { DocumentPath: { } path } && view.ContextId == contextId && _rowByPath.ContainsKey(path))
                await ShowAsync(new DocumentLocation(path, view.Staged), heading: null, DocumentTrailStep.Push);
        }
        finally
        {
            // Shown or not: the page is the document or the list from here on.
            if (_restoringDocument)
            {
                _restoringDocument = false;
                if (!_disposed)
                    StateHasChanged();
            }
        }
    }

    /// <summary>Stores what is shown now, for the next visit of the page in this tab.</summary>
    private void RememberView()
    {
        if (_disposed || _selectedContextId is not { } contextId)
            return;

        ViewMemory.Set(WorkspaceId, new WorkspaceDocumentsViewMemory.View(
            contextId, _current?.RelativePath, _current?.Staged ?? false, _query, _statusFilter));
    }

    /// <summary>Browser back and forward change <c>?context=</c> while the page stays open; the selector is not involved.</summary>
    protected override async Task OnParametersSetAsync()
    {
        if (!_contextBinding.QueryChanged(ContextQuery))
            return;

        var asked = _contextBinding.Ask();
        var info = await ContextNavigation.ResolveQueryChangeAsync(WorkspaceId, ContextQuery, _contextBinding.BoundQuery,
            () => !_disposed && _contextBinding.IsNewest(asked) && _contextBinding.QueryChanged(ContextQuery));
        if (_contextBinding.IsNewest(asked) && info is not null && _contextBinding.QueryChanged(ContextQuery))
            await SelectContextAsync(info);
    }

    private async Task OnSelectedContextChangedAsync(WorkspaceFeatureContextId contextId)
    {
        var asked = _contextBinding.Ask();
        var info = await ContextNavigation.ResolveSelectionAsync(WorkspaceId, contextId);
        if (_contextBinding.IsNewest(asked))
            await SelectContextAsync(info);
    }

    private async Task SelectContextAsync(WorkspaceFeatureContextInfo info)
    {
        // The page can be left while the context is looked up.
        if (_disposed)
            return;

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
        // It can have waited for its turn while the page was left.
        var generation = _contextBinding.Generation;
        if (_disposed || _selectedContextId is not { } contextId)
            return;

        var session = new CancellationTokenSource();
        _sessionCts = session;
        var ct = session.Token;

        await ResetSessionAsync();
        if (!IsStillShown(generation))
            return;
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
                _restoringDocument = false;
                StateHasChanged();
                _ = RunScanAsync(generation, contextId, ct, ScanCause.Missing);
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
            if (!_contextBinding.IsCurrent(generation, _disposed))
                return;

            ReadMissedOverlaySignal();
            await RestoreViewAsync(contextId);
            if (_contextBinding.IsCurrent(generation, _disposed))
                RememberView();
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

    private bool IsStillShown(int generation) => _contextBinding.IsCurrent(generation, _disposed);

    private void Block(string message)
    {
        _phase = CatalogPhase.Blocked;
        _blockedMessage = message;
        _restoringDocument = false;
        StateHasChanged();
    }

    private void ApplySnapshot(DocumentCatalogSnapshot snapshot)
    {
        _entries = snapshot.Entries;
        _lastFullScanUtcTicks = snapshot.LastFullScanUtcTicks;
        _lastScanWasPartial = snapshot.LastScanWasPartial;
        _scheduler.OnCatalogRead(snapshot.LastFullScanUtcTicks);
    }

    /// <summary>Clears everything that belongs to the session that ended.</summary>
    private async Task ResetSessionAsync()
    {
        _rebuildVersion++;
        _overlaySignalled = false;
        _signalledRepositories.Clear();
        _overlayReadRunning = false;
        _scheduler.Reset();
        _entries = [];
        _lastFullScanUtcTicks = null;
        _lastScanWasPartial = false;
        _overlay = DocumentGitOverlay.Empty;
        _repositoriesLongestFirst = [];
        _overlayError = null;
        _rows = [];
        _rowByPath = new Dictionary<string, DocumentRow>(StringComparer.OrdinalIgnoreCase);
        _visible = [];
        _statusLetters = [];
        _statusToggles = DocumentStatusFilter.Toggles(_statusLetters, _statusFilter);
        _blockedMessage = null;
        _notice = null;
        _scanInFlight = false;
        _statusRefreshInFlight = false;
        _scannedThisSession = false;
        _automaticScanStarted = false;
        _folderSearch = null;
        await ResetReadingAsync();
    }

    private static string CatalogMessage(string state, string? message) =>
        !string.IsNullOrWhiteSpace(message)
            ? message
            : state switch
            {
                DocumentStates.Conflict => "The folder .graymoon in this context was not created by GrayMoon, so Documents does not use it.",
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
        _scheduler.OnGitStatus(overlay.NewestStatusUtcTicks);
    }

    /// <summary>
    /// The stored projection of this context changed. Signals arrive in bursts: one read, a moment after the first
    /// signal, covers those that came meanwhile, and later ones do not postpone it. A signal that arrives before
    /// the list is there is read when it is (<see cref="ReadMissedOverlaySignal"/>).
    /// </summary>
    private async Task OnGitChangesSignalAsync()
    {
        _overlaySignalled = true;
        if (_disposed || _overlayReadRunning || _phase != CatalogPhase.Ready
            || _selectedContextId is not { } contextId || _sessionCts is not { } session)
            return;

        var generation = _contextBinding.Generation;
        var ct = session.Token;
        _overlayReadRunning = true;
        try
        {
            while (_overlaySignalled)
            {
                await Task.Delay(300, ct);
                if (!_contextBinding.IsCurrent(generation, _disposed))
                    return;

                _overlaySignalled = false;
                var signalled = _signalledRepositories.ToHashSet();
                _signalledRepositories.Clear();
                await LoadOverlayAsync(generation, contextId, ct);
                if (!_contextBinding.IsCurrent(generation, _disposed))
                    return;

                await RebuildRowsAsync(generation);
                if (!_contextBinding.IsCurrent(generation, _disposed))
                    return;

                // After the rows: they say whether the document is read as a file or as a change. A second save of a
                // changed file leaves its row as it was, so the signal itself is the reason to read.
                if (_loaded?.Repository is { } owner && signalled.Contains(owner.RepositoryId))
                    _reloads.Signal();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to apply a Git status update on the Documents page");
        }
        finally
        {
            // The loop of a session that ended leaves the flag to the new one.
            if (_contextBinding.IsCurrent(generation, _disposed))
                _overlayReadRunning = false;
        }
    }

    /// <summary>The list is there now: a signal that came while it was loaded or scanned for the first time is read.</summary>
    private void ReadMissedOverlaySignal()
    {
        if (_overlaySignalled)
            _ = OnGitChangesSignalAsync();
    }

    // ---- Rows: merge, filter, sort ----

    private sealed record BuiltRows(
        List<DocumentRow> Rows, Dictionary<string, DocumentRow> ByPath, List<DocumentRow> Visible,
        IReadOnlyList<DocumentStatusLetter> StatusLetters, bool QueryMatchesAny);

    /// <summary>Builds the rows from the catalog and the overlay, then filters and sorts them. Off the dispatcher; applied on it.</summary>
    private async Task RebuildRowsAsync(int generation)
    {
        var version = ++_rebuildVersion;
        var entries = _entries;
        var overlay = _overlay;
        var (query, statusFilter, column, descending) = (_query, _statusFilter, _sortColumn, _sortDescending);

        var built = await Task.Run(() =>
        {
            var rows = DocumentCatalogMerger.Merge(entries, overlay);
            var byPath = new Dictionary<string, DocumentRow>(rows.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
                byPath[row.RelativePath] = row;

            return Filter(rows, byPath, DocumentStatusFilter.Summarize(rows), query, statusFilter, column, descending);
        });

        if (version != _rebuildVersion || !_contextBinding.IsCurrent(generation, _disposed))
            return;

        ApplyBuilt(built, query);
        MarkTreeStale();
        await OnRowsChangedAsync(generation);
    }

    /// <summary>Filters and sorts the rows the page already has.</summary>
    private async Task RefilterAsync()
    {
        var generation = _contextBinding.Generation;
        var version = ++_rebuildVersion;
        var (rows, byPath, letters) = (_rows, _rowByPath, _statusLetters);
        var (query, statusFilter, column, descending) = (_query, _statusFilter, _sortColumn, _sortDescending);

        var built = await Task.Run(() => Filter(rows, byPath, letters, query, statusFilter, column, descending));
        if (version != _rebuildVersion || !_contextBinding.IsCurrent(generation, _disposed))
            return;

        ApplyBuilt(built, query);
        UpdateWalkIndex();
        await RebuildTreeAsync();
        if (!_contextBinding.IsCurrent(generation, _disposed))
            return;

        StateHasChanged();
        StartAutomaticScanIfNothingMatches(generation);
    }

    private static BuiltRows Filter(
        List<DocumentRow> rows, Dictionary<string, DocumentRow> byPath, IReadOnlyList<DocumentStatusLetter> statusLetters,
        string query, IReadOnlySet<string> statusFilter, DocumentSortColumn column, bool descending)
    {
        var visible = DocumentRowQuery.Apply(rows, query, statusFilter, column, descending);
        // Only a query that matches no catalog row at all is a reason to look on disk; a status toggle never is.
        var matchesAny = visible.Count > 0 || (statusFilter.Count > 0 && DocumentRowQuery.AnyMatch(rows, query));
        return new BuiltRows(rows, byPath, visible, statusLetters, matchesAny);
    }

    private void ApplyBuilt(BuiltRows built, string query)
    {
        _rows = built.Rows;
        _rowByPath = built.ByPath;
        _visible = built.Visible;
        _statusLetters = built.StatusLetters;
        _statusToggles = DocumentStatusFilter.Toggles(_statusLetters, _statusFilter);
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
        _ = RunScanAsync(generation, contextId, session.Token, ScanCause.Missing);
    }

    private async Task OnQueryChangedAsync(string value)
    {
        value ??= string.Empty;
        var changed = !string.Equals(value, _query, StringComparison.Ordinal);
        _query = value;
        // Typing a search is asking for the list: the document gives way, and Back returns to it.
        if (changed && IsReading)
            await CloseReaderAsync();
        RememberView();
        await RefilterAsync();
    }

    private async Task OnSearchKeyDownAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Escape" && _query.Length > 0)
        {
            _query = string.Empty;
            RememberView();
            await RefilterAsync();
        }
        else if (e.Key == "Enter" && HasFilter)
        {
            // Enter after a search opens its first result. The list is filtered again first, so that it is the
            // list of the text that is in the box now, whatever an earlier filter run was still doing.
            await RefilterAsync();
            if (_visible.Count > 0)
                await OpenFromGridAsync(_visible[0]);
        }
        else if (e.Key is "ArrowDown" or "Enter" && _module is not null)
        {
            // From the box straight into the list: the first row takes the focus.
            await InvokeModuleAsync("focusFirstRow", _pageElement);
        }
    }

    /// <summary>Switches one status letter on or off. The letters switched on are shown together.</summary>
    private async Task ToggleStatusAsync(string letter)
    {
        var next = new HashSet<string>(_statusFilter, StringComparer.Ordinal);
        if (!next.Remove(letter))
            next.Add(letter);
        _statusFilter = next;
        _statusToggles = DocumentStatusFilter.Toggles(_statusLetters, next);
        RememberView();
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

    /// <summary>The timer of a planned scan fired, on the thread pool. Whether a scan is due is decided on the dispatcher, for the context shown then.</summary>
    private void OnScanDue()
    {
        if (_disposed)
            return;

        _ = InvokeAsync(() =>
            !_disposed && _selectedContextId is { } contextId && _sessionCts is { } session && _scheduler.IsScanDue()
                ? RunScanAsync(_contextBinding.Generation, contextId, session.Token, ScanCause.Planned)
                : Task.CompletedTask);
    }

    private void OnActivityStateChanged(AppActivityState state) =>
        _ = InvokeAsync(() =>
        {
            _scheduler.SetHidden(state == AppActivityState.Hidden);
            _reloads.SetHidden(state == AppActivityState.Hidden);
        });

    /// <summary>
    /// Refresh: one Git status refresh, then a scan of the folder. The scan starts after the status refresh has
    /// ended: beside it, the new status would be newer than the scan and start another one. Query, sort, toggle and
    /// scroll position stay.
    /// </summary>
    private async Task RefreshAsync()
    {
        if (IsRefreshing || _selectedContextId is not { } contextId || _sessionCts is not { } session)
            return;

        var generation = _contextBinding.Generation;
        var ct = session.Token;
        _statusRefreshInFlight = true;
        _scheduler.Hold();
        StateHasChanged();
        try
        {
            await RefreshGitStatusAsync(generation, contextId, ct);
            if (!_contextBinding.IsCurrent(generation, _disposed))
                return;

            // No render in between: the header goes from one text to the other and Refresh stays disabled.
            _statusRefreshInFlight = false;
            await RunScanAsync(generation, contextId, ct, ScanCause.Refresh);
        }
        finally
        {
            if (_contextBinding.IsCurrent(generation, _disposed))
            {
                _statusRefreshInFlight = false;
                _scheduler.Release();
                StateHasChanged();
            }
        }
    }

    private async Task RefreshGitStatusAsync(int generation, WorkspaceFeatureContextId contextId, CancellationToken ct)
    {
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
    }

    /// <summary>
    /// One scan of the context root. A scan that fails, is cancelled, is partial or exceeds the limit leaves the
    /// list as it was and says why; it is not repeated by itself.
    /// </summary>
    private async Task RunScanAsync(int generation, WorkspaceFeatureContextId contextId, CancellationToken ct, ScanCause cause)
    {
        if (_scanInFlight)
            return;

        _scanInFlight = true;
        _scheduler.OnScanStarted();
        StateHasChanged();
        var ended = false;
        string? failure = "The scan was cancelled.";

        // Once, and only for the scan's own session: what the rows of the result start is another scan.
        void End()
        {
            if (ended || !_contextBinding.IsCurrent(generation, _disposed))
                return;
            ended = true;
            _scanInFlight = false;
            _scheduler.OnScanEnded(failure);
        }

        void Fail(string message)
        {
            failure = message;
            ReportScanProblem(message);
        }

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
                    Fail(CatalogMessage(snapshot.State, snapshot.Message));
                    return;
                }

                ApplySnapshot(snapshot);
                _phase = CatalogPhase.Ready;
                _blockedMessage = null;
                if (result.IsComplete)
                {
                    _scannedThisSession = true;
                    _notice = null;
                    if (cause == ScanCause.Refresh)
                        ToastService.Show(ScanSummary(result));
                }
                else if (cause != ScanCause.Planned || _notice is not null)
                {
                    // A notice the user dismissed does not come back with every planned scan; the header still says it.
                    _notice = PartialScanMessage(result);
                }

                // The scan is over for the rows that are built now: a search that still finds nothing is final.
                failure = null;
                End();
                await RebuildRowsAsync(generation);
                if (_contextBinding.IsCurrent(generation, _disposed))
                    ReadMissedOverlaySignal();
                return;
            }

            Fail(ScanProblemMessage(result));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Documents scan failed (workspace {WorkspaceId})", WorkspaceId);
            if (_contextBinding.IsCurrent(generation, _disposed))
                Fail("The scan failed. See logs for details.");
        }
        finally
        {
            End();
            if (_contextBinding.IsCurrent(generation, _disposed))
                StateHasChanged();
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
        _hubConnection.On<int, int, int, string?>("ContextGitChangesUpdated", (workspaceId, contextId, repositoryId, _) =>
        {
            if (workspaceId != WorkspaceId || _disposed)
                return Task.CompletedTask;

            return InvokeAsync(() =>
            {
                if (_selectedContextId is not { } selected || selected.Value != contextId)
                    return Task.CompletedTask;

                _signalledRepositories.Add(repositoryId);
                return OnGitChangesSignalAsync();
            });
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

    /// <summary>A page shortcut from the script: Escape, Alt+Left, Alt+Right, Alt+Up, Alt+Down.</summary>
    [JSInvokable]
    public Task OnShortcutAsync(string name)
    {
        if (_disposed)
            return Task.CompletedTask;

        return name switch
        {
            "back" => NavigateBackAsync(),
            "forward" => NavigateForwardAsync(),
            // Escape first gives the page header back, then returns to the list.
            "return" when IsExpanded => CollapseExpandedAsync(),
            "return" when IsReading => ReturnToGridAsync(),
            "previous" when IsReading => WalkAsync(-1),
            "next" when IsReading => WalkAsync(1),
            _ => Task.CompletedTask,
        };
    }

    private Task CollapseExpandedAsync()
    {
        _expanded = false;
        StateHasChanged();
        return Task.CompletedTask;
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
        ActivityStateService.StateChanged -= OnActivityStateChanged;
        _scheduler?.Dispose();
        _reloads?.Dispose();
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
