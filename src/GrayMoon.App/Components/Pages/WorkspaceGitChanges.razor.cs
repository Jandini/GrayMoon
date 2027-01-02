using GrayMoon.App.Components.BranchActivity;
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
        WorkerConnectionTracker.OnStateChanged(OnAiWorkerStateChanged);
        WorkerConnectionTracker.ConnectionReplaced += OnWorkerReplaced;
        if (WorkspaceId <= 0)
        {
            // No route value yet: OnParametersSetAsync reports it and the next parameter set loads the page.
            return Task.CompletedTask;
        }

        ApplyIncomingFilterQuery();
        EnsureActivitySubscription();
        _ = LoadAiMenuAsync();
        return ResolveContextAndStartLoadAsync();
    }

    /// <summary>Idempotently applies `?q=` to the filter box. Guarding on `_appliedFilterQuery` keeps this
    /// safe to call from every OnParametersSetAsync pass (including the frequent, typing-independent ones
    /// triggered by job-service activity) without repeatedly clobbering text the user has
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
        _isLinkOwed = true;
        ApplyTreeFilter();
        _ = CommitStop.SearchAsync(incoming);
    }

    /// <summary>Drops the typed filter when navigating to another workspace so the previous workspace's
    /// query does not carry over. Resets <see cref="_appliedFilterQuery"/> so a new <c>?q=</c> on the
    /// destination route can still be applied by <see cref="ApplyIncomingFilterQuery"/>.</summary>
    private void ClearFilterForWorkspaceChange()
    {
        _filterQuery = string.Empty;
        _appliedFilterQuery = null;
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
    /// strip of a job - the tree itself renders as soon as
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
        // What was stored since it read.
        if (generation == _loadGeneration)
            await LookForNewsAsync();
    }

    private async Task LoadFilesAsync(int generation)
    {
        _errorMessage = null;
        try
        {
            // Before the files: a hidden panel does not appear for a moment.
            await ReadPanelChoiceAsync();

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

            if (!await LoadProjectionAsync(generation))
                return;

            await ClearSelectionIfStaleAsync();
            if (generation != _loadGeneration)
                return;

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
        }

        StateHasChanged();
        _workingList?.Raise();
    }

    /// <summary>
    /// The Refresh button: a real, user-triggered rescan of every repository in the workspace (not just
    /// the ones currently showing changes). Always runs via the ScanJobKey job, which has no strip, whether the
    /// page is showing the empty "No changes" state (inline center spinner + Abort) or an already
    /// populated tree/splitter (header scan indicator) - the panel is never covered by the full
    /// LoadingOverlay. Survives navigation via BackgroundJobService. Each result is stored as it comes in, and
    /// <see cref="IWorkspaceGitChangesNotifier"/> tells the page to read the repositories that differ.
    /// </summary>
    private void ManualRefreshAsync()
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        // Own job or an in-flight scan - not workspace-wide IsBusy (Push Updated elsewhere).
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
            : GitChangesTreeBuilder.Build(_view, _filterQuery, _collapsedKeys);
    }

    /// <summary>
    /// The marked row follows its file through what was read: to the other section when it was staged, and away when it is gone, for example after a commit.
    /// Looked up in the files and not in the rows, so a closed folder or a search never takes the mark away.
    /// </summary>
    private async Task ClearSelectionIfStaleAsync()
    {
        PruneStaleMultiSelection();
        if (!_page.Stop.IsNow)
            return;

        if (_selectedRow is { Kind: GitChangesTreeRowKind.File } row)
        {
            // The answer is about this row in this tree: not about what was loaded or selected while it was looked for.
            var generation = _loadGeneration;
            if (await SelectionStillExistsAsync(row.WorkspaceRepositoryId, row.FilePath!, row.IsStagedSection)
                || generation != _loadGeneration
                || _selectedRow?.Key != row.Key
                || !_page.Stop.IsNow)
            {
                return;
            }

            _selectedRow = null;
        }

        await MarkAsync();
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
            // What else is open below the folders that opened can have lost its pages.
            await HydrateSectionAsync(isStagedSection);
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

    private void OnFilterChanged(string value)
    {
        _filterQuery = value;
        InvalidateWalkableFilesCache();
        ApplyTreeFilter();
    }

    /// <summary>The tree gets the files that the search leaves. Files that are not read yet get it when they are.</summary>
    private void ApplyTreeFilter()
    {
        if (_view is null)
            return;

        var value = _filterQuery;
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

    /// <summary>The selection of several files. Only working files have it: it is for stage, unstage and undo.</summary>
    private void SelectSeveral(GitChangesFileSelectEventArgs args)
    {
        var row = args.Row;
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
        CancelSearch();
        CommitGeneration.Changed -= OnCommitGenerationChanged;
        WorkerConnectionTracker.RemoveStateChanged(OnAiWorkerStateChanged);
        WorkerConnectionTracker.ConnectionReplaced -= OnWorkerReplaced;
        JobService.Changed -= OnJobServiceChanged;
        StopFollowing();
        ReleaseActivitySubscription();
        StopArrived?.Invoke(); // who waits for a stop waits no more
        if (_commitStop is not null)
        {
            _commitStop.Changed -= OnCommitStopChanged;
            _commitStop.Dispose();
        }

        await ReleaseEscapeAsync();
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
        if (_pageContext is { } before && before.ContextId != info.ContextId)
        {
            if (before.WorkspaceId == workspaceId)
                AbortScan();
            else
                _isScanAsked = false;
        }

        _selectedContextId = info.ContextId;
        _contextBinding.Bind(info.ContextId, info.IsSpecialWorkspace);
        SelectPageContext(info.ContextId);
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
        _isLinkOwed = false;
        return OnSelectedContextChangedAsync(contextId);
    }

    private async Task OnSelectedContextChangedAsync(WorkspaceFeatureContextId contextId)
    {
        var asked = _contextBinding.Ask();
        // Scans keep a captured context id; abort so a warm-up/Refresh for the previous context
        // cannot keep writing snapshots after the user switched. Mutation jobs of the page stay
        // blocked via IsOwnPageJobRunning on the selector instead (RequireSelectedContextId
        // mid-commit would retarget writes).
        AbortScan();
        _selectedContextId = contextId;
        SelectPageContext(contextId);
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
