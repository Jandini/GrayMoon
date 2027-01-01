using System.Diagnostics;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

// A choice in the selector reaches the address only after the page has shown the context. A new page then would lose what was
// clicked in between and read the files a second time.
[KeepsInstanceOnQueryChange]
public sealed partial class WorkspaceGitChanges : IAsyncDisposable
{
    [Parameter] public int WorkspaceId { get; set; }

    /// <summary>Prefills the filter from `?q=` (e.g. the Workflow Repositories changed-files badge links here with `repo:Name`).</summary>
    [Parameter, PageQuery("q")]
    public string? IncomingFilterQuery { get; set; }

    [Parameter, PageQuery("context")]
    public int? ContextQuery { get; set; }

    private WorkspaceFeatureContextId? _selectedContextId;

    /// <summary>True for the main checkouts, and until the kind of the selected context is known.</summary>
    private bool _isSpecialWorkspace = true;

    [Inject] private IWorkspaceGitChangesMonitoringPause MonitoringPause { get; set; } = default!;
    [Inject] private IWorkspaceGitChangesReadService ReadService { get; set; } = default!;
    [Inject] private IWorkspaceGitChangesOperations GitChangesOperations { get; set; } = default!;
    [Inject] private IGitChangesWorkerClient WorkerClient { get; set; } = default!;
    [Inject] private WorkspaceGitChangesWriteQueue GitChangesWriteQueue { get; set; } = default!;
    [Inject] private IDbContextFactory<AppDbContext> DbContextFactory { get; set; } = default!;
    [Inject] private WorkspaceService WorkspaceService { get; set; } = default!;
    [Inject] private IWorkspaceContextPathResolver PathResolver { get; set; } = default!;
    [Inject] private IWorkerBridge WorkerBridge { get; set; } = default!;
    [Inject] private IToastService ToastService { get; set; } = default!;
    [Inject] private WorkerNoticeService WorkerNotice { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private ILogger<WorkspaceGitChanges> Logger { get; set; } = default!;
    [Inject] private IBackgroundJobService JobService { get; set; } = default!;
    [Inject] private WorkspaceGitChangesSelectionMemory SelectionMemory { get; set; } = default!;
    [Inject] private IGitChangesFileOrdering FileOrdering { get; set; } = default!;
    [Inject] private WorkspaceGitChangesCommitMessageMemory CommitMessageMemory { get; set; } = default!;
    [Inject] private WorkspaceGitChangesPushAfterCommitMemory PushAfterCommitMemory { get; set; } = default!;
    [Inject] private IScopedServiceExecutor ScopedExecutor { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private WorkspaceContextNavigationService ContextNavigation { get; set; } = default!;
    [Inject] private MarkdownProseDiffService MarkdownProseDiffService { get; set; } = default!;
    [Inject] private MarkdownImageEmbedder MarkdownImageEmbedder { get; set; } = default!;

    private int? _loadedWorkspaceId;
    private readonly PageContextBinding _contextBinding = new();
    private Workspace? _workspace;
    private WorkspaceGitChangesView? _view;
    private List<GitChangesTreeRow> _rows = [];
    private readonly HashSet<string> _collapsedKeys = [];
    private string _filterQuery = string.Empty;
    private string? _appliedFilterQuery;
    private string? _errorMessage;
    private bool _disposed;
    private bool _scrollSelectionIntoViewPending;

    // Selection: the currently chosen file row (diff panel wiring lands in Stage 6 - Monaco).
    private GitChangesTreeRow? _selectedRow;

    private readonly HashSet<int> _mutatingRepositoryIds = [];

    // Populated alongside _mutatingRepositoryIds with the tree row key that initiated the in-flight
    // File/Folder mutation, so the spinner shown to the user can be scoped to that exact row (and its
    // descendants, for a folder) rather than every row in the affected repository.
    private readonly Dictionary<int, string> _mutatingRowKeyByRepository = new();

    // Tracks whether the in-flight mutation for a repository is a discard (Undo) vs a stage/unstage, so
    // that a single row's two separate action buttons (Undo and Stage/Unstage) each only show their own
    // spinner - without this, both buttons on the same row would spin together since they share the same
    // row key.
    private readonly Dictionary<int, bool> _mutatingIsDiscardByRepository = new();

    protected override Task OnInitializedAsync()
    {
        JobService.Changed += OnJobServiceChanged;
        CommitGeneration.Changed += OnCommitGenerationChanged;
        if (WorkspaceId <= 0)
        {
            // No route value yet: OnParametersSetAsync reports it and the next parameter set loads the page.
            WorkerConnectionTracker.OnStateChanged(OnAiWorkerStateChanged);
            WorkerConnectionTracker.OnStateChanged(OnDiffWorkerStateChanged);
            WorkerConnectionTracker.ConnectionReplaced += OnDiffWorkerReplaced;
            return Task.CompletedTask;
        }

        ApplyIncomingFilterQuery();
        EnsureActivitySubscription();
        _ = LoadAiMenuAsync();
        WorkerConnectionTracker.OnStateChanged(OnAiWorkerStateChanged);
        WorkerConnectionTracker.OnStateChanged(OnDiffWorkerStateChanged);
        WorkerConnectionTracker.ConnectionReplaced += OnDiffWorkerReplaced;
        return ResolveContextAndStartLoadAsync();
    }

    /// <summary>Idempotently applies `?q=` to the filter box. Guarding on `_appliedFilterQuery` keeps this
    /// safe to call from every OnParametersSetAsync pass (including the frequent, typing-independent ones
    /// triggered by GitChangesUpdated/job-service activity) without repeatedly clobbering text the user has
    /// since typed - mirrors WorkspaceActions.Search.cs's ApplyIncomingSearchQuery. An address without `?q=` says nothing about
    /// the filter: the page drops it from its address when another context is chosen, and the filter stays.</summary>
    private void ApplyIncomingFilterQuery()
    {
        if (IncomingFilterQuery is not { Length: > 0 } incoming || string.Equals(incoming, _appliedFilterQuery, StringComparison.Ordinal))
        {
            return;
        }

        _appliedFilterQuery = incoming;
        _filterQuery = incoming;
        _isFilterAskedFor = true;
        ApplyTreeFilter();
    }

    /// <summary>Drops the typed filter when navigating to another workspace so the previous workspace's
    /// query does not carry over. Resets <see cref="_appliedFilterQuery"/> so a new <c>?q=</c> on the
    /// destination route can still be applied by <see cref="ApplyIncomingFilterQuery"/>.</summary>
    private void ClearFilterForWorkspaceChange()
    {
        _filterQuery = string.Empty;
        _appliedFilterQuery = null;
    }

    /// <summary>Clears the filter once every repository has no staged or changed files left (e.g. after a
    /// successful commit). Leaves <see cref="_appliedFilterQuery"/> alone so an unchanged <c>?q=</c> is not
    /// immediately re-applied on the next parameters pass. Files that could not be read are not files that are gone.</summary>
    private void ClearFilterIfNoChangesRemain()
    {
        if (_view is null || string.IsNullOrEmpty(_filterQuery) || ChangedRepositoryCount > 0)
        {
            return;
        }

        _filterQuery = string.Empty;
        if (IsTreeOfShownContext)
            Remember(v => v with { ListSearch = v.ListSearch is null ? null : string.Empty });
    }

    private void OnJobServiceChanged()
    {
        if (_disposed)
        {
            return;
        }

        _ = InvokeAsync(() =>
        {
            StartAskedScan();
            StateHasChanged();
        });
    }

    protected override async Task OnParametersSetAsync()
    {
        if (WorkspaceId <= 0)
        {
            // Seen once after a cross-workspace switch (2026-11-18): the page ran with WorkspaceId 0 and the
            // previous Workspace's ?context=. Keep what is loaded, subscribe to nothing for Workspace 0, and
            // let the next parameter set (with the route value) load normally.
            Logger.LogWarning(
                "Changes page received no Workspace id (context query {ContextQuery}, loaded workspace {LoadedWorkspaceId}) at {Uri}; parameter set ignored.",
                ContextQuery, _loadedWorkspaceId, NavigationManager.Uri);
            _errorMessage = "This page did not receive its Workspace. Reload the page if it does not recover.";
            _missingWorkspaceIdReported = true;
            return;
        }

        if (_missingWorkspaceIdReported)
        {
            _missingWorkspaceIdReported = false;
            _errorMessage = null;
        }

        var workspaceChanged = _loadedWorkspaceId is int loadedWorkspaceId && loadedWorkspaceId != WorkspaceId;
        if (workspaceChanged)
        {
            ClearFilterForWorkspaceChange();
        }

        ApplyIncomingFilterQuery();
        EnsureActivitySubscription();

        if (_loadedWorkspaceId == WorkspaceId && _contextBinding.QueryChanged(ContextQuery))
        {
            await FollowAddressAsync();
            return;
        }

        if (_loadedWorkspaceId == WorkspaceId && _view != null && _view.WorkspaceId == WorkspaceId)
        {
            ShowFilesOfTheLink();
            return;
        }

        _loadedWorkspaceId = WorkspaceId;
        // The menu is also (re)read when it was never read for this Workspace (first parameters had no id).
        ResetAiForScopeChange(reloadMenu: workspaceChanged || _aiMenuWorkspaceId != WorkspaceId);
        await ResolveContextAndStartLoadAsync();
    }

    private Task? _initialLoadTask;

    /// <summary>True while the error shown is the "no Workspace id" one, so valid parameters clear it.</summary>
    private bool _missingWorkspaceIdReported;

    /// <summary>
    /// Runs the initial (or workspace-switch) load inline instead of a background job, so opening this
    /// page (including re-opening it with a remembered file selection) never shows the
    /// BackgroundJobOverlay's "Loading changes..." LoadingOverlay - the tree itself renders as soon as
    /// the persisted projection is read, which is fast since it never sends a Worker command.
    /// </summary>
    private void StartInitialLoadJob()
    {
        // A load of another context does not count: its result is dropped when this one begins.
        if (_initialLoadTask is { IsCompleted: false } && _initialLoadContextId == _selectedContextId)
        {
            return;
        }

        _initialLoadContextId = _selectedContextId;
        _initialLoadTask = LoadAsync();
    }

    private WorkspaceFeatureContextId? _initialLoadContextId;

    /// <summary>
    /// The context whose files the tree shows. After a change of context that is the one before until the new files are read;
    /// nothing is started from the tree meanwhile.
    /// </summary>
    private WorkspaceFeatureContextId? _treeContextId;

    // Reads the persisted SQLite projection only - never sends a Worker command. Opening or reloading
    // this page must never trigger a status scan.
    private async Task LoadAsync()
    {
        // From here on every step after an await asks whether this is still the newest load.
        var generation = ++_loadGeneration;
        // What was reported before is stored, so this load reads it.
        _reportedWhileLoading.Clear();
        _isLoadRunning = true;
        try
        {
            await LoadFilesAsync(generation);
        }
        finally
        {
            if (generation == _loadGeneration)
                _isLoadRunning = false;
        }

        await ReadReportedWhileLoadingAsync(generation);
        // What was stored since it read. After a failure the next news tries again.
        if (generation == _loadGeneration && _errorMessage is null)
            await FollowStoredChangesAsync();
    }

    private async Task LoadFilesAsync(int generation)
    {
        _errorMessage = null;
        try
        {
            // Wider-review preference + pending-hide must be known before LoadProjectionAsync: Summary mode
            // calls RefreshTreeAsync while hydrating, and any of those paints would flash the file tree if
            // DiffReviewHidesFileTree is still false.
            await EnsureDiffReviewExpandedLoadedAsync();
            await ApplyPendingRestoreHideAsync(generation);

            // Fetched before the StateHasChanged below (rather than after, alongside the heavier git-status
            // read further down) so the header's Workspace name is already correct by the time this
            // intermediate render happens. Otherwise WorkspaceFeatureSelector briefly renders its
            // special-workspace fallback label ("Workspace") for the ~100-300ms the git status read takes,
            // before flipping to the real name - a longer, more noticeable flicker than the other workspace
            // pages show (they resolve the name via a similarly-fast, separate query before their own
            // heavier grid loads).
            await using (var db = await DbContextFactory.CreateDbContextAsync())
            {
                var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.WorkspaceId == WorkspaceId);
                if (generation != _loadGeneration)
                    return; // A newer load took over, and with it everything below.

                _workspace = workspace;
            }

            await ForgetRemovedContextsAsync();
            if (generation != _loadGeneration)
                return;

            StateHasChanged();

            var (contextBefore, hadSelection) = (_treeContextId, _selectedRow is not null);
            if (!await LoadProjectionAsync(generation))
                return;

            await ClearSelectionIfStaleAsync();
            if (generation != _loadGeneration)
                return;

            // Select the remembered file before the splitter paints so wider review never shows the
            // tree then hides it. Only the Worker diff fetch stays until after paint (IsDiffOwed).
            var isRestored = await TryPrepareRestoredSelectionAsync(generation);
            if (generation != _loadGeneration)
                return;

            _hideTreePendingRestore = false;
            if (!isRestored)
            {
                // The file of the context before is not in this one, so its diff goes too.
                if (hadSelection && contextBefore != _treeContextId && _selectedRow is null)
                    await ClearSelectionQuietlyAsync(clearMemory: false);

                // Remembered file is gone (or unrestorable): tree is forced visible - treat like the
                // user showed it, so the next file click does not hide it again from the old preference.
                await CollapseDiffReviewWhenTreeForcedVisibleAsync();
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to load Git Changes for workspace {WorkspaceId}", WorkspaceId);
            if (generation != _loadGeneration)
                return;

            _errorMessage = "Failed to load Changes.";
            // Files of another context are not shown under the name of this one.
            if (!IsTreeOfShownContext)
                ShowFiles(null, null, GitChangesHydrationMode.Full);
            _hideTreePendingRestore = false;
        }

        StateHasChanged();
    }

    private async Task CompletePendingPaintAsync()
    {
        if (!IsDiffOwed || !IsWorkingShown || !IsTreeOfShownContext)
            return;

        // Diff fetch is a real Worker command - never gate the tree/splitter paint above.
        if (_selectedRow is not { Kind: GitChangesTreeRowKind.File } row)
            return;

        // LoadDiffAsync takes the next request version before its first await.
        var requestVersion = _diffRequestVersion + 1;
        await LoadDiffAsync(row);

        if (_disposed)
            return;

        // Diff failed (worker offline, path gone after an external commit, etc.) - drop auto-selection
        // so the page stays on the empty "Select a file" placeholder instead of a stuck error pane.
        // Not when the user picked another file meanwhile: this request then ended without a document
        // because it was superseded, and the user's file may still be loading.
        var superseded = requestVersion != _diffRequestVersion || _selectedRow?.Key != row.Key;
        if (GitChangesRestoredSelection.ShouldDrop(superseded, _diffError != null || _selectedDiff == null))
            await ClearSelectionQuietlyAsync(clearMemory: true);
    }

    /// <summary>
    /// When wider review is on and a remembered file will be restored, hide the tree for every paint
    /// until that file is selected (including Summary hydration's intermediate RefreshTreeAsync paints).
    /// </summary>
    private async Task ApplyPendingRestoreHideAsync(int generation)
    {
        _hideTreePendingRestore = false;
        if (_disposed
            || !_diffReviewExpanded
            || _selectedRow is { Kind: GitChangesTreeRowKind.File })
        {
            return;
        }

        var isRemembered = (await RememberedSelectionsAsync()).Count > 0;
        if (generation != _loadGeneration)
            return;

        _hideTreePendingRestore = isRemembered;
        if (_hideTreePendingRestore)
            await SyncDiffReviewEscListenerAsync();
    }
    /// <summary>
    /// The Refresh button: a real, user-triggered rescan of every repository in the workspace (not just
    /// the ones currently showing changes). Always runs via the non-overlay ScanJobKey job, whether the
    /// page is showing the empty "No changes" state (inline center spinner + Abort) or an already
    /// populated tree/splitter (header scan indicator) - the panel is never covered by the full
    /// LoadingOverlay. Survives navigation via BackgroundJobService and relies on the same
    /// GitChangesUpdated -> LoadAsync pipeline for incremental per-repository updates as results stream in.
    /// </summary>
    private void ManualRefreshAsync()
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        // Own overlay job or an in-flight scan - not workspace-wide IsBusy (Push Updated elsewhere).
        switch (DecideManualRefresh(IsShownContextPaused, IsLocalGitChangesWorkRunning))
        {
            case ManualRefreshDecision.Nothing:
                return;
            case ManualRefreshDecision.SayBusy:
                ToastService.Show("Another Git Changes operation is already running.");
                return;
            default:
                StartScanJob("Refreshing repositories...");
                return;
        }
    }

    internal enum ManualRefreshDecision
    {
        Scan,
        SayBusy,
        Nothing,
    }

    /// <summary>
    /// What the Refresh button does. While the shown Feature is paused the note of the page already says why its status
    /// does not change, so the button starts nothing and says nothing.
    /// </summary>
    internal static ManualRefreshDecision DecideManualRefresh(bool shownContextPaused, bool workRunning) =>
        shownContextPaused ? ManualRefreshDecision.Nothing
        : workRunning ? ManualRefreshDecision.SayBusy
        : ManualRefreshDecision.Scan;

    private bool IsShownContextPaused => PausedContextNote.IsShownFor(MonitoringPause, _selectedContextId, _isSpecialWorkspace);

    /// <summary>
    /// Diffs are read through the Worker. Without it the diff pane says so in one quiet line instead of a diff; the tree
    /// keeps the state stored at the last scan.
    /// </summary>
    internal const string DiffNeedsWorkerText = "Worker not connected. Start the GrayMoon Worker to view diffs.";

    private bool DiffNeedsWorker => !WorkerBridge.IsWorkerConnected && _selectedDiff == null && !IsDiffLoading;

    /// <summary>
    /// The diff pane follows the Worker: a drop shows the Worker line in it, and when the Worker is back the selected
    /// file's diff loads. Runs on the tracker's thread; the first call is the current state and only records it.
    /// </summary>
    private void OnDiffWorkerStateChanged(WorkerConnectionState state)
    {
        var previous = _diffWorkerState;
        _diffWorkerState = state;
        if (_disposed || previous is null || previous == state)
            return;

        FollowDiffWorker(state);
    }

    /// <summary>Another Worker took over and the state stayed the same. What was asked over the old connection gets no answer.</summary>
    private void OnDiffWorkerReplaced()
    {
        if (!_disposed)
            FollowDiffWorker(WorkerConnectionTracker.State);
    }

    private void FollowDiffWorker(WorkerConnectionState state)
    {
        _ = InvokeAsync(async () =>
        {
            if (_disposed)
                return;
            if (state == WorkerConnectionState.Online && _selectedRow is { Kind: GitChangesTreeRowKind.File } row && _selectedDiff == null)
                await LoadDiffAsync(row);
            else
                StateHasChanged();
        });
    }

    private WorkerConnectionState? _diffWorkerState;

    private void RebuildRows()
    {
        if (_view == null)
        {
            _rows = [];
            return;
        }

        _rows = _hydrationMode == GitChangesHydrationMode.Summary
            ? (SearchActive
                ? BuildSearchRows()
                : GitChangesTreeBuilder.BuildFromCache(_view, _treeNodeCache, _collapsedKeys))
            : GitChangesTreeBuilder.Build(_view, TreeFilter, _collapsedKeys);
    }

    /// <summary>
    /// Clears the current file selection and diff (Monaco) whenever the selected file no longer has a
    /// matching change entry in the freshly-reloaded view - e.g. after a commit removes it from Staged/
    /// Changed. Runs off the underlying view rather than the rendered (filtered/collapsed) rows, so a
    /// collapsed folder or an active filter never wrongly clears a still-valid selection.
    /// </summary>
    private async Task ClearSelectionIfStaleAsync()
    {
        PruneStaleMultiSelection();

        if (_selectedRow is not { Kind: GitChangesTreeRowKind.File } row)
        {
            return;
        }

        // The answer is about this row in this tree: not about what was loaded or selected while it was looked for.
        var generation = _loadGeneration;
        if (await SelectionStillExistsAsync(row.WorkspaceRepositoryId, row.FilePath!, row.IsStagedSection)
            || generation != _loadGeneration
            || _selectedRow?.Key != row.Key)
        {
            return;
        }

        await ClearSelectionQuietlyAsync(clearMemory: true);
    }

    /// <summary>Drops any multi-selected row keys that no longer exist in the freshly-rebuilt _rows -
    /// e.g. after a stage/unstage/commit moves or removes those entries from the tree.</summary>
    private void PruneStaleMultiSelection()
    {
        if (_multiSelectedKeys.Count == 0)
        {
            return;
        }

        var currentKeys = _rows.Select(r => r.Key).ToHashSet();
        _multiSelectedKeys.RemoveWhere(key => !currentKeys.Contains(key));

        if (_multiSelectAnchorKey != null && !currentKeys.Contains(_multiSelectAnchorKey))
        {
            _multiSelectAnchorKey = null;
        }
    }

    /// <summary>
    /// Re-selects the remembered file (expanding ancestors as needed) without fetching its diff.
    /// Used from LoadAsync before the splitter paints so wider review never flashes the file tree.
    /// Skipped when this page instance already has a selection (e.g. post-mutation reload).
    /// Returns true when a file was selected and the caller should load its diff after paint.
    /// </summary>
    private async Task<bool> TryPrepareRestoredSelectionAsync(int generation)
    {
        try
        {
            if (_disposed || _selectedRow is { Kind: GitChangesTreeRowKind.File })
                return false;

            var candidates = await RememberedSelectionsAsync();
            if (candidates.Count == 0)
                return false;

            WorkspaceGitChangesSelectionMemory.Selection? remembered = null;
            foreach (var candidate in candidates)
            {
                if (_disposed || generation != _loadGeneration)
                    return false;

                var exists = await SelectionStillExistsAsync(candidate.WorkspaceRepositoryId, candidate.FilePath, candidate.IsStagedSection);
                if (_disposed || generation != _loadGeneration)
                    return false;

                if (exists)
                {
                    remembered = candidate;
                    break;
                }
            }

            if (remembered is null)
            {
                ForgetSelection();
                return false;
            }

            await EnsureAncestorsExpandedAsync(remembered.FilePath, remembered.WorkspaceRepositoryId, remembered.IsStagedSection);
            if (generation != _loadGeneration)
                return false;

            var row = FindFileRow(remembered.WorkspaceRepositoryId, remembered.FilePath, remembered.IsStagedSection);
            if (row == null)
            {
                // Still in the view but not rendered (active filter) - keep memory for a later visit. The search of the map is not the filter of the list.
                _isRestoreOwed = !IsWorkingShown;
                return false;
            }

            // Another file, or none, was chosen while this one was looked for.
            if (_selectedRow is { Kind: GitChangesTreeRowKind.File } || (_selectedContextId is { } shown && SelectionMemory.Of(WorkspaceId, shown).HasNoFile))
                return false;

            _selectedRow = row;
            if (_selectedContextId is { } contextId)
                SelectionMemory.Set(WorkspaceId, contextId, remembered); // one that came along from another context is its own from now on
            _scrollSelectionIntoViewPending = true;
            _scrollSelectionAttempts = 0;
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to restore Git Changes selection for workspace {WorkspaceId}", WorkspaceId);
            if (generation != _loadGeneration)
                return false;

            try
            {
                await ClearSelectionQuietlyAsync(clearMemory: true);
            }
            catch (Exception clearEx)
            {
                Logger.LogDebug(clearEx, "Failed to clear selection after restore failure");
            }

            return false;
        }
    }

    /// <summary>The remembered file was not selected, because the tree was that of the map and its search left the file out. It is when the list is shown.</summary>
    private bool _isRestoreOwed;

    private GitChangesTreeRow? FindFileRow(int workspaceRepositoryId, string filePath, bool isStagedSection) =>
        _rows.FirstOrDefault(r =>
            r.Kind == GitChangesTreeRowKind.File
            && r.WorkspaceRepositoryId == workspaceRepositoryId
            && r.FilePath == filePath
            && r.IsStagedSection == isStagedSection);

    /// <summary>
    /// Expands any collapsed section/repo/folder ancestors so a restored file row is present in _rows
    /// and can be scrolled into view. In summary mode, also hydrates each expanded prefix from Layer B.
    /// </summary>
    private void EnsureAncestorsExpanded(string filePath, int workspaceRepositoryId, bool isStagedSection) =>
        _ = EnsureAncestorsExpandedAsync(filePath, workspaceRepositoryId, isStagedSection);

    private async Task EnsureAncestorsExpandedAsync(string filePath, int workspaceRepositoryId, bool isStagedSection)
    {
        if (SearchActive)
        {
            await EnsureSearchHitLoadedAsync(filePath, workspaceRepositoryId, isStagedSection);
            return;
        }

        ExpandAncestorKeys(filePath, workspaceRepositoryId, isStagedSection);
        await RefreshTreeAsync();

        if (_hydrationMode == GitChangesHydrationMode.Summary)
        {
            await HydrateAncestorsForSelectionAsync(filePath, workspaceRepositoryId, isStagedSection);
            // Fetch seeds newly seen folders as collapsed; re-open the path we need for this file.
            ExpandAncestorKeys(filePath, workspaceRepositoryId, isStagedSection);
            await RefreshTreeAsync();
        }

        await PersistTreeStateAsync();
    }

    private void ExpandAncestorKeys(string filePath, int workspaceRepositoryId, bool isStagedSection)
    {
        foreach (var key in GitChangesTreeBuilder.AncestorKeysOf(filePath, workspaceRepositoryId, isStagedSection))
            _collapsedKeys.Remove(key);
    }

    private async Task HydrateAncestorsForSelectionAsync(
        string filePath,
        int workspaceRepositoryId,
        bool isStagedSection)
    {
        // Only prefixes along this file's path - not every subfolder under the repo. The file (or the next
        // folder on its path) can sit beyond the first page of a level, so page until it is cached.
        var segments = filePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var prefix = string.Empty;
        for (var i = 0; i < segments.Length; i++)
        {
            var isLast = i == segments.Length - 1;
            await FetchUntilChildAsync(
                workspaceRepositoryId,
                isStagedSection,
                prefix,
                (isLast ? "p:" : "f:") + segments[i]);

            if (!isLast)
                prefix = prefix.Length == 0 ? segments[i] : $"{prefix}/{segments[i]}";
        }
    }

    private async Task<bool> SelectionStillExistsAsync(int workspaceRepositoryId, string filePath, bool isStagedSection)
    {
        var repo = _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == workspaceRepositoryId);
        if (repo is null)
            return false;

        if (_hydrationMode == GitChangesHydrationMode.Summary
            && repo.Changes.Count == 0
            && _treeContextId is { } ctxId)
        {
            if (isStagedSection ? repo.StagedCount <= 0 : repo.ChangedCount <= 0)
                return false;

            if (SelectionExistsInNodeCache(workspaceRepositoryId, filePath, isStagedSection))
                return true;

            // Not materialised in the circuit: ask Layer B (one indexed lookup) rather than guessing.
            try
            {
                return await ReadService.EntryExistsAsync(
                    WorkspaceId, ctxId, workspaceRepositoryId, isStagedSection, filePath.Replace('\\', '/'), CancellationToken.None);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Git Changes selection existence check failed; keeping selection");
                return true;
            }
        }

        return SelectionStillExists(workspaceRepositoryId, filePath, isStagedSection);
    }

    private bool SelectionStillExists(int workspaceRepositoryId, string filePath, bool isStagedSection)
    {
        var repo = _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == workspaceRepositoryId);
        if (repo is null)
            return false;

        if (repo.Changes.Count > 0)
        {
            return repo.Changes.Any(c =>
                c.Path == filePath && (isStagedSection ? c.IsStaged : c.IsChanged));
        }

        if (_hydrationMode != GitChangesHydrationMode.Summary)
            return false;

        // Large mode: entries may only live in the node cache until a folder is expanded.
        if (SelectionExistsInNodeCache(workspaceRepositoryId, filePath, isStagedSection))
            return true;

        // Not yet hydrated for this path - keep selection while the section still reports files.
        return isStagedSection ? repo.StagedCount > 0 : repo.ChangedCount > 0;
    }

    private bool SelectionExistsInNodeCache(int workspaceRepositoryId, string filePath, bool isStagedSection)
    {
        var normalized = filePath.Replace('\\', '/');
        foreach (var prefix in PrefixesAlongPath(normalized))
        {
            var page = _treeNodeCache.TryGet(workspaceRepositoryId, isStagedSection, prefix);
            if (page is null)
                continue;

            if (page.Children.Any(c =>
                    !c.IsFolder
                    && c.Entry is not null
                    && string.Equals(c.Entry.Path, normalized, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> PrefixesAlongPath(string filePath)
    {
        yield return string.Empty;
        var segments = filePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
            yield return string.Join('/', segments.Take(i + 1));
    }

    private async Task ClearSelectionQuietlyAsync(bool clearMemory)
    {
        _selectedRow = null;
        ForgetDiff();
        ResetMarkdownLinkState(keepHistory: false);
        _scrollSelectionIntoViewPending = false;
        _hideTreePendingRestore = false;

        if (clearMemory)
        {
            ForgetSelection();
        }

        if (_diffViewerRef != null)
        {
            await _diffViewerRef.ClearAsync();
        }

        await ClearMarkdownViewerAsync();
        // Tree is forced visible without a file - same as the user showing it (persist collapsed).
        await CollapseDiffReviewWhenTreeForcedVisibleAsync();
    }

    /// <summary>Renders to wait for the selected row to appear in the flattened list before giving up on the scroll.</summary>
    private const int MaxScrollSelectionAttempts = 12;

    private int _scrollSelectionAttempts;

    /// <summary>
    /// Scrolls the virtualized tree to the selected file. The row may not be in the DOM yet (virtualization, or the
    /// tree has not rendered since the selection was restored), so the scroll goes by the row's index in the
    /// flattened list. Stays pending across a few renders until the row exists and is in view.
    /// </summary>
    private async Task ScrollSelectionIntoViewIfPendingAsync()
    {
        if (!_scrollSelectionIntoViewPending || _disposed || !IsWorkingShown || _selectedRow is not { Kind: GitChangesTreeRowKind.File } selected)
        {
            return;
        }

        var index = _rows.FindIndex(r => r.Key == selected.Key);
        if (index < 0)
        {
            // Not rendered yet (still loading its folder pages) - try again on a later render, but not forever.
            if (++_scrollSelectionAttempts >= MaxScrollSelectionAttempts)
            {
                _scrollSelectionIntoViewPending = false;
            }

            return;
        }

        try
        {
            var inView = await Js.InvokeAsync<bool>("scrollSelectedGitChangesRowIntoView", index, FileTree.RowHeightPx);
            if (inView || ++_scrollSelectionAttempts >= MaxScrollSelectionAttempts)
            {
                _scrollSelectionIntoViewPending = false;
            }
        }
        catch (JSDisconnectedException)
        {
            _scrollSelectionIntoViewPending = false;
        }
        catch (Exception ex)
        {
            _scrollSelectionIntoViewPending = false;
            Logger.LogDebug(ex, "Failed to scroll restored Git Changes selection into view");
        }
    }
    private void OnFilterChanged(string value)
    {
        _filterQuery = value;
        InvalidateWalkableFilesCache();
        ApplyTreeFilter();
    }

    /// <summary>The tree gets the files that <see cref="TreeFilter"/> leaves. Files that are not read yet get it when they are.</summary>
    private void ApplyTreeFilter()
    {
        if (_view is null)
            return;

        var value = TreeFilter;
        // Large inventory: the circuit holds no entries, so filtering is a debounced server-side search.
        if (_hydrationMode == GitChangesHydrationMode.Summary)
        {
            ApplySummaryFilter(value);
            return;
        }

        // Anything else supersedes a pending mode-switch reload (e.g. the filter was cleared before it fired).
        CancelFilterReload();

        if (_hydrationMode == GitChangesHydrationMode.Full
            && string.IsNullOrWhiteSpace(value)
            && GitChangesOptions.Value.UseLargeHydration(
                _view.Repositories.Sum(r => r.Changes.Count)))
        {
            ScheduleFilterReload();
            return;
        }

        RebuildRows();
    }

    private Task ToggleExpanded(GitChangesTreeRow row) => ToggleExpandedAsync(row);

    private void SelectFile(GitChangesFileSelectEventArgs args)
    {
        var row = args.Row;
        // A file of the context before, while the files of the chosen one are read, is nothing that can be opened there.
        if (row.Kind != GitChangesTreeRowKind.File || !IsTreeOfShownContext)
        {
            return;
        }

        if (args.ShiftKey && _multiSelectAnchorKey != null)
        {
            ApplyShiftRangeSelection(row);
        }
        else if (args.CtrlKey)
        {
            ApplyCtrlToggleSelection(row);
        }
        else
        {
            _multiSelectedKeys.Clear();
            _multiSelectAnchorKey = row.Key;
        }

        _selectedRow = row;
        RememberSelection(row);
        // The row is selected either way; without the Worker its diff is not read and the Worker card says why.
        if (WorkerNotice.RefuseIfUnavailable())
        {
            AskForDiff(row, isRead: false);
            return;
        }

        _ = LoadDiffAsync(row);
    }

    /// <summary>Ctrl+click toggles a File row in/out of the multi-selection. If nothing was selected yet,
    /// the previously-focused row (if any) is seeded into the set first so a single ctrl+click after a
    /// plain click starts a proper 2-item selection.</summary>
    private void ApplyCtrlToggleSelection(GitChangesTreeRow row)
    {
        if (_multiSelectedKeys.Count == 0 && _selectedRow is { Kind: GitChangesTreeRowKind.File } previous)
        {
            _multiSelectedKeys.Add(previous.Key);
        }

        if (!_multiSelectedKeys.Add(row.Key))
        {
            _multiSelectedKeys.Remove(row.Key);
        }

        _multiSelectAnchorKey = row.Key;
    }

    /// <summary>Shift+click selects the contiguous range of File rows (in current tree order) between the
    /// last anchor and the clicked row, replacing any previous selection. The anchor itself is left
    /// unchanged so repeated shift-clicks keep adjusting the range from the same starting point.</summary>
    private void ApplyShiftRangeSelection(GitChangesTreeRow row)
    {
        var rows = _rows;
        var anchorIndex = -1;
        var targetIndex = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Key == _multiSelectAnchorKey)
            {
                anchorIndex = i;
            }

            if (rows[i].Key == row.Key)
            {
                targetIndex = i;
            }
        }

        if (anchorIndex < 0 || targetIndex < 0)
        {
            _multiSelectedKeys.Clear();
            _multiSelectedKeys.Add(row.Key);
            _multiSelectAnchorKey = row.Key;
            return;
        }

        var start = Math.Min(anchorIndex, targetIndex);
        var end = Math.Max(anchorIndex, targetIndex);

        _multiSelectedKeys.Clear();
        for (var i = start; i <= end; i++)
        {
            if (rows[i].Kind == GitChangesTreeRowKind.File)
            {
                _multiSelectedKeys.Add(rows[i].Key);
            }
        }
    }

    // While a page job (bulk stage/unstage, commit, manual refresh) is running, disable every action
    // button - not just the affected repository - since only one page job can run at a time anyway.
    private bool IsMutating(int workspaceRepositoryId) => _mutatingRepositoryIds.Contains(workspaceRepositoryId) || IsJobRunning;

    // True only for the exact row (and exact action - Undo vs Stage/Unstage) that was clicked - never its
    // descendants, siblings, the row's other action button, or any other row in the repository.
    // GitChangesTree calls this to decide whether a File/Folder action button shows a spinner instead of
    // its icon.
    private bool IsRowMutating(GitChangesTreeRow row, bool isDiscard) =>
        _mutatingRowKeyByRepository.TryGetValue(row.WorkspaceRepositoryId, out var mutatingKey)
        && row.Key == mutatingKey
        && _mutatingIsDiscardByRepository.GetValueOrDefault(row.WorkspaceRepositoryId) == isDiscard;

    // File and folder scopes are fast, frequent clicks during diff review - keep them on the lightweight
    // inline indicator (_mutatingRepositoryIds) rather than the full LoadingOverlay. Whole-repository
    // scope stages/unstages every tracked and untracked file in one repository and can take a moment, so
    // it gets the same overlay+terminal treatment as commit and the section-wide bulk actions.
    private Task StageAsync(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, string rowKey)
    {
        if (StartMutation() is not { } mutation)
            return Task.CompletedTask;
        if (scope == GitChangeOperationScope.Repository)
            return RunRepositoryScopedMutationJobAsync(mutation, workspaceRepositoryId, isStage: true);

        return RunMutationAsync(mutation, workspaceRepositoryId, rowKey, isDiscard: false, async checkout =>
        {
            var result = await GitChangesOperations.StageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, paths, CancellationToken.None);
            await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage);
        });
    }

    private Task UnstageAsync(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, string rowKey)
    {
        if (StartMutation() is not { } mutation)
            return Task.CompletedTask;
        if (scope == GitChangeOperationScope.Repository)
            return RunRepositoryScopedMutationJobAsync(mutation, workspaceRepositoryId, isStage: false);

        return RunMutationAsync(mutation, workspaceRepositoryId, rowKey, isDiscard: false, async checkout =>
        {
            var result = await GitChangesOperations.UnstageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, paths, CancellationToken.None);
            await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage);
        });
    }

    private Task RunRepositoryScopedMutationJobAsync(PageMutation mutation, int workspaceRepositoryId, bool isStage)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;

        if (IsJobRunning)
        {
            return Task.CompletedTask;
        }

        StartPageJob(
            mutation,
            isStage ? "Staging repository..." : "Unstaging repository...",
            isStage ? OperationDescriptors.ChangesStage : OperationDescriptors.ChangesUnstage,
            async (job, ct) =>
            {
                var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId);
                if (checkout is null)
                {
                    await SayFailureAsync(mutation, refusal);
                    return;
                }

                var result = isStage
                    ? await GitChangesOperations.StageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, GitChangeOperationScope.Repository, [], ct)
                    : await GitChangesOperations.UnstageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, GitChangeOperationScope.Repository, [], ct);

                // reload:false - StartPageJob's own ReloadOnSuccess (properly dispatcher-marshalled via
                // InvokeAsync) does the final LoadAsync() once this job body returns; calling LoadAsync's
                // StateHasChanged directly from here would run off the Blazor circuit's sync context.
                await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage, reload: false);
            });

        return Task.CompletedTask;
    }

    private async Task RunMutationAsync(PageMutation mutation, int workspaceRepositoryId, string rowKey, bool isDiscard, Func<MutationCheckout, Task> action)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        if (!_mutatingRepositoryIds.Add(workspaceRepositoryId))
        {
            return; // A mutation for this repository is already in flight.
        }

        _mutatingRowKeyByRepository[workspaceRepositoryId] = rowKey;
        _mutatingIsDiscardByRepository[workspaceRepositoryId] = isDiscard;
        StateHasChanged();

        try
        {
            var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId);
            if (checkout is null)
                await SayFailureAsync(mutation, refusal);
            else
                await action(checkout);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Git Changes mutation failed for workspace-repository {WorkspaceRepositoryId}", workspaceRepositoryId);
            await SayFailureAsync(mutation, "Operation failed. See logs for details.");
        }
        finally
        {
            _mutatingRepositoryIds.Remove(workspaceRepositoryId);
            _mutatingRowKeyByRepository.Remove(workspaceRepositoryId);
            _mutatingIsDiscardByRepository.Remove(workspaceRepositoryId);
            StateHasChanged();
        }

        await SayContextGoneAsync(mutation);
    }

    /// <summary>
    /// Persists a mutation's returned snapshot through the same handler used for Worker-pushed
    /// snapshots, so stage/unstage/commit never create a separate optimistic front-end truth - the tree
    /// always re-renders from the persisted SQLite projection, reloaded once the write completes.
    /// <paramref name="reload"/> is false for multi-repository fan-out, which reloads once after every
    /// repository's result has been persisted rather than once per repository.
    /// </summary>
    /// <param name="showError">False for the multi-repository operations, which name the repository and the reason in
    /// their own summary instead of one anonymous toast per failure.</param>
    private async Task PersistMutationResultAsync(MutationCheckout checkout, bool success, GitChangeSnapshot? snapshot, string? errorMessage, bool reload = true, bool showError = true)
    {
        if (success)
        {
            checkout.Mutation.Progress.Done(checkout);
        }
        else if (showError)
        {
            await SayFailureAsync(checkout.Mutation, errorMessage ?? "Operation failed.");
        }

        if (snapshot == null)
        {
            return;
        }

        // The path says which context the snapshot belongs to: it is the one the mutation was made in, resolved before it.
        await GitChangesWriteQueue.EnqueueAndWaitAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = checkout.Mutation.WorkspaceId,
            RepositoryId = checkout.RepositoryId,
            RepositoryPath = checkout.Path,
            Snapshot = snapshot,
        }, CancellationToken.None);

        if (reload)
            await LoadAsync();
    }

    /// <summary>The checkout a mutation is for, with everything that is needed to reach it and to store what came of it.</summary>
    private sealed record MutationCheckout(PageMutation Mutation, int RepositoryId, string RepositoryName, string Path, WorkerWorkspaceArgs Worker);

    /// <summary>
    /// The checkout in the context of the click, or why there is none. A context that is gone meanwhile is a refusal: the
    /// repository exists in the Workspace too, where nobody asked for anything.
    /// </summary>
    private async Task<(MutationCheckout? Checkout, string Refusal)> ResolveCheckoutAsync(PageMutation mutation, int workspaceRepositoryId)
    {
        MutationCheckout checkout;
        try
        {
            if (await ResolveRepositoryAsync(mutation.ContextId, workspaceRepositoryId) is not { } repository)
                return (null, "Repository not found or workspace root is not configured.");

            checkout = new MutationCheckout(
                mutation,
                repository.RepositoryId,
                repository.RepositoryName,
                await PathResolver.GetRepositoryPathAsync(mutation.ContextId, workspaceRepositoryId),
                new WorkerWorkspaceArgs(repository.Root, repository.WorkspaceName, repository.WorkspaceRepositoryName));
        }
        catch (InvalidOperationException ex)
        {
            // A context that is gone has no path, and neither has a repository the Feature does not have. Everything else is
            // an error of its own.
            if (!await IsContextGoneAsync(mutation))
            {
                if (ex is RepositoryNotInFeatureException)
                    return (null, ex.Message);
                throw;
            }

            Logger.LogInformation(ex, "The context {ContextId} was removed before its repository could be found", mutation.ContextId.Value);
            return (null, ContextGoneReason);
        }

        // Asked after everything was read, so what was read was still true.
        if (await IsContextGoneAsync(mutation))
            return (null, ContextGoneReason);

        mutation.Progress.Sent(checkout);
        return (checkout, string.Empty);
    }

    /// <summary>For the terminal and the log, beside the name of a repository. The person reads one message for the whole mutation.</summary>
    private const string ContextGoneReason = "This Feature was removed.";

    private async Task<bool> IsContextGoneAsync(PageMutation mutation)
    {
        if (mutation.Progress.IsContextGone)
            return true;

        await using var db = await DbContextFactory.CreateDbContextAsync();
        var isThere = await db.WorkspaceFeatureContexts.AsNoTracking()
            .AnyAsync(c => c.WorkspaceFeatureContextId == mutation.ContextId.Value && c.WorkspaceId == mutation.WorkspaceId);
        if (!isThere)
            mutation.Progress.ContextIsGone();
        return !isThere;
    }

    /// <summary>
    /// What went wrong in a mutation, in words for the person. When the context is gone that is the reason for everything that
    /// fails from then on, and <see cref="SayContextGoneAsync"/> says it once.
    /// </summary>
    private async Task SayFailureAsync(PageMutation mutation, string text)
    {
        if (!await IsFoundGoneAsync(mutation))
            await InvokeAsync(() => ToastService.ShowError(text));
    }

    /// <summary><see cref="IsContextGoneAsync"/> while something failed already: a question that fails does not replace that failure.</summary>
    private async Task<bool> IsFoundGoneAsync(PageMutation mutation)
    {
        try
        {
            return await IsContextGoneAsync(mutation);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not find out whether the context {ContextId} still exists", mutation.ContextId.Value);
            return false;
        }
    }

    /// <summary>
    /// The last thing a mutation does. On the dispatcher, and also when the page was left meanwhile: the message belongs to the
    /// work and not to the page. How the mutation ended does not depend on it: when it cannot be shown, the log has it.
    /// </summary>
    private async Task SayContextGoneAsync(PageMutation mutation)
    {
        if (!mutation.Progress.IsContextGone)
            return;

        var text = mutation.Progress.ContextGoneText();
        try
        {
            await InvokeAsync(() => ToastService.ShowError(text));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Could not show the message: {Message}", text);
        }
    }

    private async Task<(string Root, string WorkspaceName, string RepositoryName, int RepositoryId, string? WorkspaceRepositoryName)?> ResolveRepositoryAsync(
        WorkspaceFeatureContextId contextId, int workspaceRepositoryId)
    {
        await using var db = await DbContextFactory.CreateDbContextAsync();
        var link = await db.WorkspaceRepositories
            .Include(l => l.Workspace)
            .Include(l => l.Repository)
            .FirstOrDefaultAsync(l => l.WorkspaceRepositoryId == workspaceRepositoryId);

        if (link?.Workspace == null || link.Repository == null)
        {
            return null;
        }

        if (await FeatureMembership.RefusalByLinkAsync(db, contextId, workspaceRepositoryId, CancellationToken.None) is { } refusal)
            throw refusal;

        var workerArgs = await PathResolver.GetWorkerArgsAsync(contextId);
        var root = workerArgs.WorkspaceRoot;
        var folderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        return string.IsNullOrWhiteSpace(root) ? null : (root, folderName, link.Repository.RepositoryName, link.RepositoryId, workspaceRepositoryName);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // Before the first await: the page that replaces this one opens the same bridge.
        _activitySubscription?.Dispose();
        ActivityBridge.Close();
        CancelFilterReload();
        CommitGeneration.Changed -= OnCommitGenerationChanged;
        WorkerConnectionTracker.RemoveStateChanged(OnAiWorkerStateChanged);
        WorkerConnectionTracker.RemoveStateChanged(OnDiffWorkerStateChanged);
        WorkerConnectionTracker.ConnectionReplaced -= OnDiffWorkerReplaced;
        JobService.Changed -= OnJobServiceChanged;
        GitChangesNotifier.Changed -= OnChangesStored;
        ReleaseActivitySubscription();
        await UnbindDiffReviewEscListenerAsync();
    }
    private async Task ResolveContextAndStartLoadAsync()
    {
        // Never throws: an exception here is unhandled in the parameter lifecycle and ends the circuit.
        var workspaceId = WorkspaceId;
        var asked = _contextBinding.Ask();
        _contextBinding.OpenedWith(ContextQuery);
        var info = await ContextNavigation.TryResolveForPageAsync(workspaceId, ContextQuery);
        if (_disposed || workspaceId != WorkspaceId || !_contextBinding.IsNewest(asked))
            return;

        if (info is null)
        {
            _errorMessage = "Workspace not found.";
            return;
        }

        // As in OnSelectedContextChangedAsync. The key of a scan belongs to its Workspace, so another Workspace has none to abort.
        if (_modeContext is { } before && before.ContextId != info.ContextId)
        {
            if (before.WorkspaceId == workspaceId)
                AbortScan();
            else
                _isScanAsked = false;
        }

        _selectedContextId = info.ContextId;
        _contextBinding.Bind(info.ContextId, info.IsSpecialWorkspace);
        SelectModeContext(info.ContextId);
        ShowFilesOfTheLink();
        _isSpecialWorkspace = info.IsSpecialWorkspace;
        RestoreWorkspaceCommitMessage();
        StartInitialLoadJob();
    }

    private WorkspaceFeatureContextId RequireSelectedContextId()
        => _selectedContextId
           ?? throw new InvalidOperationException("Workspace Feature context is not resolved for this page.");

    /// <summary>Browser back and forward, and the address that follows a choice in the selector. That one names what is shown already.</summary>
    private async Task FollowAddressAsync()
    {
        var asked = _contextBinding.Ask();
        var info = await ContextNavigation.ResolveQueryChangeAsync(WorkspaceId, ContextQuery, _contextBinding.BoundQuery,
            () => !_disposed && _contextBinding.IsNewest(asked));
        if (_disposed || !_contextBinding.IsNewest(asked))
            return;

        if (info is not null && info.ContextId != _selectedContextId)
            await OnSelectedContextChangedAsync(info.ContextId);
        ShowFilesOfTheLink();
    }

    /// <summary>The choice in the selector. It is newer than a link whose files were not shown yet.</summary>
    private Task ChooseContextAsync(WorkspaceFeatureContextId contextId)
    {
        _isFilterAskedFor = false;
        return OnSelectedContextChangedAsync(contextId);
    }

    private async Task OnSelectedContextChangedAsync(WorkspaceFeatureContextId contextId)
    {
        var asked = _contextBinding.Ask();
        // Scans keep a captured context id; abort so a warm-up/Refresh for the previous context
        // cannot keep writing snapshots after the user switched. Page overlay mutations stay
        // blocked via IsOwnPageJobRunning on the selector instead (RequireSelectedContextId
        // mid-commit would retarget writes).
        AbortScan();
        _selectedContextId = contextId;
        SelectModeContext(contextId);
        _isSpecialWorkspace = true;
        _contextBinding.Bind(contextId, isSpecialWorkspace: false);
        _aiLocalError = null;
        RestoreWorkspaceCommitMessage();
        StartInitialLoadJob();
        var info = await ContextNavigation.ResolveSelectionAsync(WorkspaceId, contextId);
        // Another context can have been selected meanwhile.
        if (_disposed || !_contextBinding.IsNewest(asked))
            return;

        _isSpecialWorkspace = info.IsSpecialWorkspace;
        _contextBinding.Bind(contextId, info.IsSpecialWorkspace);
        await InvokeAsync(StateHasChanged);
    }
}
