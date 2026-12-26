using GrayMoon.Application.Features;
using GrayMoon.App.Services.Policy;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Queries;
using GrayMoon.Application.Workspaces;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
namespace GrayMoon.App.Components.Pages;
public sealed partial class WorkspaceRepositories
{
    private const string WorkspaceHeaderTitle = "Workspace";
    private const string RepositoriesHeaderTitle = "Repositories";
    private const double VirtualRowHeightPx = 48;
    private const double VirtualHeaderHeightPx = 40;
    private const int VirtualOverscanSlots = 24;
    private const int VirtualInitialViewportSlots = 48;
    private int _scrollGeneration;
    /// <summary>
    /// Bumped on Feature/Workspace context switch. Background job UI writes (e.g. sync live git info)
    /// capture the generation at job start and ignore updates if the user switched context meanwhile.
    /// </summary>
    private int _contextGeneration;
    private readonly DebouncedQueryLoader _queryLoader = new();
    private readonly Dictionary<int, WorkspaceRepositoryLink> _linkByRepoId = new();
    private readonly Dictionary<int, WorkspaceRepositoryLink> _linkByWrlId = new();
    private readonly List<VirtualSlot> _slots = new();
    private readonly HashSet<int> _tooltipLoadInFlight = new();
    private Workspace? workspace;
    /// <summary>
    /// Profile-derived capabilities of the workspace being viewed. Resolved by workspace id: Features inherit
    /// the parent Workspace's profile. Null until the first load, which the pre-profile defaults cover.
    /// </summary>
    private WorkspaceCapabilities? _capabilities;
    private bool UsesRepositoryVersioning => _capabilities?.UsesRepositoryVersioning ?? true;
    /// <summary>Grid and header presentation derived from <see cref="_capabilities"/>; rebuilt with them on every workspace load.</summary>
    private WorkspaceGridPresentation _presentation = WorkspaceGridPresentation.Legacy;
    private WorkspaceRepositoryHeaderStateDto? _headerState;
    private IReadOnlyDictionary<int, PullRequestInfo?> prByRepositoryId = new Dictionary<int, PullRequestInfo?>();
    /// <summary>The grid could not be loaded. About the page itself, so the next load takes it away.</summary>
    private string? _loadError;
    private bool isInitialLoading = true;
    private bool hasLoadedOnce;
    private int? totalCount;
    private string _effectiveSearch = string.Empty;
    private int _visibleStart;
    private int _visibleEnd = -1;
    private double _topSpacerPx;
    private double _bottomSpacerPx;
    private ElementReference _tbodyRef;
    private DotNetObjectReference<WorkspaceRepositories>? _virtualScrollDotNetRef;
    private bool _virtualScrollAttached;
    private int _loadedWorkspaceId;
    /// <summary>Scroll position read from sessionStorage for the current WorkspaceId, consumed by the next ResetAndLoadFromTopAsync(restoreScroll: true) call.</summary>
    private double? _pendingRestoreScrollTop;
    /// <summary>Scroll offset to hand to grayMoonVirtualScroll.attach on the next attach, set by ResetAndLoadFromTopAsync. 0 means "start at top" (default / search reset).</summary>
    private double _attachInitialScrollTop;
    /// <summary>Last real browser scroll position reported via OnVirtualScroll. Used by RefreshFromSync to recompute the visible slot range against a freshly rebuilt _slots list instead of reusing stale slot indices, which can point at the wrong row once a level split/merge shifts slot positions.</summary>
    private double _lastKnownScrollTopPx;
    private double _lastKnownClientHeightPx = VirtualInitialViewportSlots * VirtualRowHeightPx;
    private string ScrollStorageKey => $"graymoon:ws-repos-scroll:{WorkspaceId}";
    private bool HasRepositories => (_headerState?.TotalCount ?? 0) > 0;
    private bool hasUnmatchedDependencies => _headerState?.HasUnmatchedDependencies ?? false;
    private bool hasOutOfDateFiles => _headerState?.HasOutOfDateFiles ?? false;
    private bool hasCreatablePr => _headerState?.HasCreatablePr ?? false;
    private bool hasOpenPr => _headerState?.HasOpenPr ?? false;
    private bool allFeaturePrsCompleted => _headerState?.AllFeaturePrsCompleted ?? false;
    private bool isPushRecommended => _headerState?.IsPushRecommended ?? false;
    private int? lowestLevelNeedingWork => _headerState?.LowestLevelNeedingWork;
    private bool hasTaggedRepos => _headerState?.HasTaggedRepos ?? false;
    private bool hasReferenceRepos => _linkByRepoId.Values.Any(link => link.IsReference);
    private bool hasIncomingCommits => _headerState?.HasIncomingCommits ?? false;
    private bool? isOutOfSync => _headerState?.IsOutOfSync;
    /// <summary>
    /// The search text the rows and count on screen were loaded for. It trails <see cref="_effectiveSearch"/>
    /// while a search reload runs, so the count text and the empty-state rows describe what is shown.
    /// </summary>
    private string _appliedSearch = string.Empty;
    /// <summary>Bumped whenever <see cref="_slots"/> is replaced or cleared; a row hydration started for an older list is dropped.</summary>
    private int _slotsVersion;
    private bool HasSearchFilter => !string.IsNullOrWhiteSpace(_appliedSearch);
    private bool NoRepositoriesMatchSearch =>
        hasLoadedOnce && totalCount == 0 && !isInitialLoading && HasSearchFilter;
    private string RepositoriesModalTitle => $"Repositories for {workspace?.Name ?? "Workspace"}";
    private bool ShowRepositoriesFetchOverlay => _repositoriesModal.IsVisible && _repositoriesModal.IsFetching;
    private string RepositoriesFetchOverlayMessage => _repositoriesModal.FetchedRepositoryCount is null || _repositoriesModal.FetchedRepositoryCount == 0
        ? "Fetching repositories..."
        : $"Fetched {_repositoriesModal.FetchedRepositoryCount} {(_repositoriesModal.FetchedRepositoryCount == 1 ? "repository" : "repositories")}";
    private Dictionary<int, RepoSyncStatus> repoSyncStatus = new();
    private IReadOnlyDictionary<int, IReadOnlyList<DependencyMismatchLine>> _mismatchedDependencyLinesByRepo = new Dictionary<int, IReadOnlyList<DependencyMismatchLine>>();
    private IReadOnlyDictionary<int, IReadOnlyList<WorkspaceFileLineStatus>> _fileLineStatusByRepo = new Dictionary<int, IReadOnlyList<WorkspaceFileLineStatus>>();
    private IReadOnlyDictionary<int, IReadOnlyList<FileVersionMismatchLine>> _mismatchedFileVersionLinesByRepo = new Dictionary<int, IReadOnlyList<FileVersionMismatchLine>>();
    /// <summary>All workspace-internal package dependencies of each repository (PackageId + version as written in the .csproj). Used to populate the dependency-badge tooltip for repositories whose dependencies are up to date.</summary>
    private IReadOnlyDictionary<int, IReadOnlyList<DependencyLine>> _allDependencyLinesByRepo = new Dictionary<int, IReadOnlyList<DependencyLine>>();
    /// <summary>Per-repo (FileName, TokenName, Version) triples derived from version-file configs and current GitVersions. Drives the OK badge file-dependency tooltip.</summary>
    private IReadOnlyDictionary<int, IReadOnlyList<FileVersionDisplayLine>> _allFileVersionLinesByRepo = new Dictionary<int, IReadOnlyList<FileVersionDisplayLine>>();
    /// <summary>User-declared custom dependency repo names per dependent repository (ordering only).</summary>
    private IReadOnlyDictionary<int, IReadOnlyList<string>> _customDependencyLinesByRepo = new Dictionary<int, IReadOnlyList<string>>();
    private readonly HashSet<int> _tooltipLoadedRepoIds = new();
    /// <summary>By context. Coming back to a context shows its errors again; another one never shows them.</summary>
    private readonly Dictionary<WorkspaceFeatureContextId, ContextErrors> _errors = [];
    private HashSet<string> clickedVersions = new();
    private HashSet<int> clickedDependencyBadges = new();
    private string searchTerm = string.Empty;
    private bool _disposed;
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    /// <summary>The key of the page's structural jobs (Sync, Pull, Update, Push, ...): the path, which takes the Workspace lock.</summary>
    private string PageJobKey => new Uri(NavigationManager.Uri).AbsolutePath.ToLowerInvariant();
    private string WorkspacePanelJobKey => $"/workspaces/{WorkspaceId}";

    /// <summary>
    /// True when a start in the selected context would be refused now (<see cref="RepositoriesPageJobs.IsBusy"/>): this
    /// context's own job, a structural one, or another person's work in this context. A job in another context of the
    /// Workspace, or AI work, does not disable the actions here.
    /// </summary>
    private bool IsJobRunning => RepositoriesPageJobs.IsBusy(JobService, WorkspaceId, _selectedContextId, _isFeatureContext);

    /// <summary>
    /// True only while the job this page's overlay shows runs (this context's own job, or a structural one). The
    /// context selector binds here, not to <see cref="IsJobRunning"/>.
    /// </summary>
    private bool IsOwnPageJobRunning => RepositoriesPageJobs.IsContextSelectorLocked(JobService, new Uri(NavigationManager.Uri));

    /// <summary>True when either the repos page or the floating notification panel has a job for this workspace.</summary>
    private bool IsBackgroundJobRunning => IsJobRunning || JobService.IsRunning(WorkspacePanelJobKey);
    /// <summary>
    /// True when a loading overlay is actually on this page. Initial grid load no longer uses an overlay
    /// (thead stays visible with an in-grid message). <see cref="IsJobRunning"/> is also true
    /// for a mutation started on another workspace route (e.g. a Changes commit), and
    /// BackgroundJobOverlay only attaches on the originating path - so that flag must not hide the header spinner here.
    /// </summary>
    private bool IsPageOverlayVisible => ShowRepositoriesFetchOverlay || IsOwnPageJobRunning;
    private bool _pendingRefreshAfterJob;
    private int WorkerTasksPendingCount => WorkerQueueStateService.GetPendingCountForWorkspace(WorkspaceId);
    private int AppTasksPendingCount => AppBackgroundWork.GetPendingCountForWorkspace(WorkspaceId);

    /// <summary>
    /// The level header's "Push Updated" button shows on the level the header's "Push Updated > Level N Only" item names,
    /// and only while the header shows Push Updated (same rule as the header, so the two never disagree).
    /// </summary>
    private bool ShowsLevelPushUpdated(int? levelKey) =>
        WorkspaceRepositoriesLevelHeader.DetermineShowsPushUpdated(
            levelKey,
            lowestLevelNeedingWork,
            WorkspaceRepositoriesHeader.DetermineUpdateControl(_presentation.ShowDependencyUpdateActions, hasUnmatchedDependencies, hasIncomingCommits));

    /// <summary>
    /// The level header's "merge" badge shows on the lowest level that still has an open pull request, on the Workspace only.
    /// The level comes from the header state (all repositories), not from the rows virtual scrolling has loaded.
    /// </summary>
    private bool ShowsLevelMerge(int? levelKey) =>
        WorkspaceRepositoriesLevelHeader.DetermineShowsMerge(levelKey, _headerState?.LowestLevelWithOpenPr, _isFeatureContext);

    /// <summary>Disabled exactly when the header's Push Updated is.</summary>
    private bool LevelPushUpdatedDisabled =>
        WorkspaceRepositoriesHeader.DetermineUpdateDisabled(_isReadOnlyContext, workspace != null, _headerState?.TotalCount ?? 0, IsJobRunning, WorkerTasksPendingCount);
    private const int RefreshDebounceMs = 200;
    private CancellationTokenSource? _refreshDebounceCts;
    private readonly object _refreshDebounceLock = new();
    private CancellationTokenSource? _backgroundWorkCts;
    private const string TagBlockedActionMessage = RepositoryOperationPolicy.OnTagMessage;
    private int TableColSpan => _presentation.ColumnCount;
    internal enum VirtualSlotKind
    {
        LevelHeader,
        WorkspaceHeader,
        /// <summary>"Repositories" header over the Source rows of a flat grid that has a Workspace-role row.</summary>
        SourcesHeader,
        Row,
    }
    internal sealed record VirtualSlot(
        VirtualSlotKind Kind,
        int? LevelKey,
        int WorkspaceRepositoryId,
        int RepositoryId,
        int LevelRepoCount,
        int StripeIndex);
    /// <summary>Asks the policy about a row of the selected context.</summary>
    private bool Allows(WorkspaceRepositoryLink link, RepositoryOperation operation) =>
        link.Allows(operation, _isFeatureContext);

    /// <summary>A repository whose row is not loaded is not held back here; the service decides when the operation runs.</summary>
    private bool IsRepoAllowed(int repositoryId, RepositoryOperation operation) =>
        TryGetLink(repositoryId) is not { } link || Allows(link, operation);

    private WorkspaceRepositoryLink? TryGetLink(int repositoryId) =>
        _linkByRepoId.TryGetValue(repositoryId, out var link) ? link : null;
    private async Task<WorkspaceRepositoryLink?> TryGetLinkAsync(int repositoryId)
    {
        if (_linkByRepoId.TryGetValue(repositoryId, out var link))
        {
            return link;
        }
        var context = ShownContext;
        var dto = await LinkListQueryService.GetSnapshotAsync(
            WorkspaceId, repositoryId, context.Id, !context.IsFeature);
        if (dto is null)
        {
            return null;
        }
        link = WorkspaceRepositoryLinkListMapper.ToLink(dto);
        if (IsShown(context))
        {
            CacheLink(link, WorkspaceRepositoryLinkListMapper.ToPullRequestInfo(dto));
        }
        return link;
    }
    private async Task<IReadOnlyList<WorkspaceRepositoryLink>> GetAllLinksForOperationAsync(ContextView context)
    {
        var snapshots = await LinkListQueryService.GetAllSnapshotsAsync(WorkspaceId, context.Id, !context.IsFeature);
        return snapshots.Select(WorkspaceRepositoryLinkListMapper.ToLink).ToList();
    }

    /// <summary>The persisted link plus pull request for each of the given repositories, read straight from the database.</summary>
    /// <remarks>
    /// Unlike <see cref="TryGetLink"/> and <see cref="TryGetLinkAsync"/> this never serves the grid's
    /// in-memory cache. Eligibility and safety decisions for an action must see what the state writer just
    /// persisted; the cache is only as fresh as the last render, so filtering on it is how a repository that
    /// has already moved to its default branch still gets queued for another sync.
    /// </remarks>
    private async Task<IReadOnlyDictionary<int, FreshLinkState>> GetFreshLinkStatesAsync(ContextView context, IReadOnlyCollection<int> repositoryIds)
    {
        if (repositoryIds.Count == 0)
            return new Dictionary<int, FreshLinkState>();

        var wanted = repositoryIds.ToHashSet();
        var snapshots = await LinkListQueryService.GetAllSnapshotsAsync(WorkspaceId, context.Id, !context.IsFeature);
        return snapshots
            .Where(dto => wanted.Contains(dto.RepositoryId))
            .ToDictionary(
                dto => dto.RepositoryId,
                dto => new FreshLinkState(
                    WorkspaceRepositoryLinkListMapper.ToLink(dto),
                    WorkspaceRepositoryLinkListMapper.ToPullRequestInfo(dto)));
    }

    private sealed record FreshLinkState(WorkspaceRepositoryLink Link, PullRequestInfo? PullRequest)
    {
        /// <summary>True when the branch's pull request is merged or closed, which is what makes discarding the branch safe even with commits ahead of default.</summary>
        public bool IsPullRequestMergedOrClosed =>
            PullRequest != null && (PullRequest.IsMerged || string.Equals(PullRequest.State, "closed", StringComparison.OrdinalIgnoreCase));

        /// <summary>True when the repository is on a branch other than its default and so has somewhere to sync to.</summary>
        public bool NeedsReturnToDefault =>
            Link.Allows(RepositoryOperation.ReturnToDefault)
            && !string.IsNullOrWhiteSpace(Link.BranchName)
            && !string.Equals(Link.BranchName, Link.DefaultBranchName, StringComparison.Ordinal);
    }
    private Task<IReadOnlyList<int>> GetRepositoryIdsAtLevelAsync(ContextView context, int? levelKey) =>
        LinkListQueryService.GetRepositoryIdsAtLevelAsync(
            WorkspaceId, levelKey, _appliedSearch, context.Id, !context.IsFeature);
    private WorkspaceRepositoryLink? FindLink(IReadOnlyList<WorkspaceRepositoryLink> links, int repositoryId) =>
        links.FirstOrDefault(w => w.RepositoryId == repositoryId);
    private void ClearGridState(bool clearHeaderState = true)
    {
        _slotsVersion++;
        _slots.Clear();
        _linkByRepoId.Clear();
        _linkByWrlId.Clear();
        prByRepositoryId = new Dictionary<int, PullRequestInfo?>();
        repoSyncStatus = new();
        _visibleStart = 0;
        _visibleEnd = -1;
        _topSpacerPx = 0;
        _bottomSpacerPx = 0;
        totalCount = null;
        // Keep header action flags (Create PR / Branch / …) during context reload so the primary
        // button does not flash to a different label while the new header state is in flight.
        if (clearHeaderState)
            _headerState = null;
        _tooltipLoadedRepoIds.Clear();
        _tooltipLoadInFlight.Clear();
        _mismatchedDependencyLinesByRepo = new Dictionary<int, IReadOnlyList<DependencyMismatchLine>>();
        _allDependencyLinesByRepo = new Dictionary<int, IReadOnlyList<DependencyLine>>();
        _mismatchedFileVersionLinesByRepo = new Dictionary<int, IReadOnlyList<FileVersionMismatchLine>>();
        _fileLineStatusByRepo = new Dictionary<int, IReadOnlyList<WorkspaceFileLineStatus>>();
        _allFileVersionLinesByRepo = new Dictionary<int, IReadOnlyList<FileVersionDisplayLine>>();
        _customDependencyLinesByRepo = new Dictionary<int, IReadOnlyList<string>>();
    }
    /// <summary>Workspace-role repository ids of the current (search-filtered, context-scoped) grid index; the Workspace header menu acts on these.</summary>
    private IReadOnlyList<int> _workspaceRoleRepositoryIds = [];
    /// <summary>Source repository ids of the current grid index; the flat grid's "Repositories" header menu acts on these.</summary>
    private IReadOnlyList<int> _sourceRepositoryIds = [];
    private void BuildSlots(IReadOnlyList<WorkspaceRepositoryLinkIndexEntry> index)
    {
        _workspaceRoleRepositoryIds = GetRepositoryIdsByRole(index, workspaceRole: true);
        _sourceRepositoryIds = GetRepositoryIdsByRole(index, workspaceRole: false);
        _slotsVersion++;
        _slots.Clear();
        _slots.AddRange(ComputeSlots(index, _presentation.GroupByDependencyLevel));
    }

    /// <summary>Repository ids of the index entries that are (workspaceRole true) or are not (false) Workspace-role, in index order. Source of the Workspace and Repositories header bulk actions.</summary>
    internal static IReadOnlyList<int> GetRepositoryIdsByRole(
        IReadOnlyList<WorkspaceRepositoryLinkIndexEntry> index,
        bool workspaceRole) =>
        index.Where(e => (e.Role == WorkspaceRepositoryRole.Workspace) == workspaceRole)
            .Select(e => e.RepositoryId)
            .ToList();

    /// <summary>
    /// Pure slot layout for the virtualized grid. With <paramref name="groupByDependencyLevel"/> every
    /// dependency level (including the null "No dependencies" group) gets a header slot before its rows.
    /// Without it the grid is a flat list of rows: no level header slots at all, never a synthetic level group.
    /// A Workspace-role row is never part of a level group: it is laid out first, under its own
    /// <see cref="VirtualSlotKind.WorkspaceHeader"/> slot (both with and without level grouping).
    /// A flat grid that has a Workspace-role row and at least one Source row also gets a
    /// <see cref="VirtualSlotKind.SourcesHeader"/> slot ("Repositories") before the Source rows; a flat grid
    /// without a Workspace-role row, and a level-grouped grid, never do.
    /// </summary>
    internal static List<VirtualSlot> ComputeSlots(
        IReadOnlyList<WorkspaceRepositoryLinkIndexEntry> index,
        bool groupByDependencyLevel)
    {
        var slots = new List<VirtualSlot>(index.Count);
        if (index.Count == 0)
        {
            return slots;
        }
        var stripeIndex = 0;
        var workspaceEntries = index.Where(e => e.Role == WorkspaceRepositoryRole.Workspace).ToList();
        var sourceEntries = workspaceEntries.Count == 0
            ? index
            : index.Where(e => e.Role != WorkspaceRepositoryRole.Workspace).ToList();
        if (workspaceEntries.Count > 0)
        {
            slots.Add(new VirtualSlot(VirtualSlotKind.WorkspaceHeader, null, 0, 0, workspaceEntries.Count, -1));
            foreach (var entry in workspaceEntries)
            {
                slots.Add(new VirtualSlot(
                    VirtualSlotKind.Row,
                    null,
                    entry.WorkspaceRepositoryId,
                    entry.RepositoryId,
                    0,
                    stripeIndex++));
            }
        }
        if (!groupByDependencyLevel)
        {
            if (workspaceEntries.Count > 0 && sourceEntries.Count > 0)
            {
                slots.Add(new VirtualSlot(VirtualSlotKind.SourcesHeader, null, 0, 0, sourceEntries.Count, -1));
            }
            foreach (var entry in sourceEntries)
            {
                slots.Add(new VirtualSlot(
                    VirtualSlotKind.Row,
                    null,
                    entry.WorkspaceRepositoryId,
                    entry.RepositoryId,
                    0,
                    stripeIndex++));
            }
            return slots;
        }
        var levelCounts = new Dictionary<int, int>();
        foreach (var entry in sourceEntries)
        {
            var levelKey = entry.DependencyLevel ?? int.MinValue;
            levelCounts[levelKey] = levelCounts.GetValueOrDefault(levelKey) + 1;
        }
        var previousLevel = int.MinValue;
        var hasPrevious = false;
        foreach (var entry in sourceEntries)
        {
            var levelKey = entry.DependencyLevel ?? int.MinValue;
            if (!hasPrevious || levelKey != previousLevel)
            {
                slots.Add(new VirtualSlot(
                    VirtualSlotKind.LevelHeader,
                    entry.DependencyLevel,
                    0,
                    0,
                    levelCounts[levelKey],
                    -1));
                previousLevel = levelKey;
                hasPrevious = true;
            }
            slots.Add(new VirtualSlot(
                VirtualSlotKind.Row,
                entry.DependencyLevel,
                entry.WorkspaceRepositoryId,
                entry.RepositoryId,
                0,
                stripeIndex++));
        }
        return slots;
    }
    private static string StripeClass(int stripeIndex) => VirtualScrollUi.StripeClass(stripeIndex);
    internal static double SlotHeight(VirtualSlot slot) =>
        slot.Kind != VirtualSlotKind.Row ? VirtualHeaderHeightPx : VirtualRowHeightPx;
    private double TotalScrollHeightPx()
    {
        double total = 0;
        foreach (var slot in _slots)
        {
            total += SlotHeight(slot);
        }
        return total;
    }
    private void CacheLink(WorkspaceRepositoryLink link, PullRequestInfo? prInfo)
    {
        _linkByRepoId[link.RepositoryId] = link;
        _linkByWrlId[link.WorkspaceRepositoryId] = link;
        var prDict = prByRepositoryId as Dictionary<int, PullRequestInfo?>
            ?? prByRepositoryId.ToDictionary(kv => kv.Key, kv => kv.Value);
        prDict[link.RepositoryId] = prInfo;
        prByRepositoryId = prDict;
        repoSyncStatus[link.RepositoryId] = link.SyncStatus;
    }
    private void ApplyItemsFromDtos(IReadOnlyList<WorkspaceRepositoryLinkListItemDto> dtos, bool replace)
    {
        if (replace)
        {
            _linkByRepoId.Clear();
            _linkByWrlId.Clear();
            prByRepositoryId = new Dictionary<int, PullRequestInfo?>();
            repoSyncStatus = new();
        }
        foreach (var dto in dtos)
        {
            var link = WorkspaceRepositoryLinkListMapper.ToLink(dto);
            CacheLink(link, WorkspaceRepositoryLinkListMapper.ToPullRequestInfo(dto));
        }
    }
    private void ApplySyncStateFromLoadedItems()
    {
        if (_linkByRepoId.Count == 0)
        {
            return;
        }
        _ = InvokeAsync(StateHasChanged);
    }
    private IEnumerable<WorkspaceRepositoryLink> GetHydratedLinksAtLevel(int? levelKey) =>
        _linkByRepoId.Values.Where(wr => wr.Role != WorkspaceRepositoryRole.Workspace && wr.DependencyLevel == levelKey);
    private IEnumerable<WorkspaceRepositoryLink> GetHydratedWorkspaceRoleLinks() =>
        _linkByRepoId.Values.Where(wr => wr.Role == WorkspaceRepositoryRole.Workspace);
    private IEnumerable<WorkspaceRepositoryLink> GetHydratedSourceLinks() =>
        _linkByRepoId.Values.Where(wr => wr.Role != WorkspaceRepositoryRole.Workspace);
    private bool IsLevelActionsDisabled(int? levelKey) => NoRepositoryAllowsLevelActions(GetHydratedLinksAtLevel(levelKey));
    /// <summary>The level buttons are off when no loaded repository of the group takes part in a level action (today: all are on a tag).</summary>
    private static bool NoRepositoryAllowsLevelActions(IEnumerable<WorkspaceRepositoryLink> group)
    {
        var hydrated = group.ToList();
        if (hydrated.Count == 0)
        {
            return false;
        }
        return hydrated.All(wr => !wr.Allows(RepositoryOperation.SyncLevel));
    }
    /// <summary>Returns true when the visible window actually changed.</summary>
    private bool UpdateVisibleRange(int start, int end)
    {
        if (_slots.Count == 0)
        {
            var wasEmpty = _visibleEnd < 0 && _visibleStart == 0 && _topSpacerPx == 0 && _bottomSpacerPx == 0;
            _visibleStart = 0;
            _visibleEnd = -1;
            _topSpacerPx = 0;
            _bottomSpacerPx = 0;
            return !wasEmpty;
        }

        start = Math.Clamp(start, 0, _slots.Count - 1);
        end = Math.Clamp(end, start, _slots.Count - 1);
        if (start == _visibleStart && end == _visibleEnd)
        {
            return false;
        }

        _visibleStart = start;
        _visibleEnd = end;
        double top = 0;
        for (var i = 0; i < start; i++)
        {
            top += SlotHeight(_slots[i]);
        }
        double bottom = 0;
        for (var i = end + 1; i < _slots.Count; i++)
        {
            bottom += SlotHeight(_slots[i]);
        }
        _topSpacerPx = top;
        _bottomSpacerPx = bottom;
        return true;
    }
    private IReadOnlyList<VirtualSlot> VisibleSlots
    {
        get
        {
            if (_slots.Count == 0 || _visibleEnd < _visibleStart)
            {
                return Array.Empty<VirtualSlot>();
            }
            var list = new List<VirtualSlot>(_visibleEnd - _visibleStart + 1);
            for (var i = _visibleStart; i <= _visibleEnd && i < _slots.Count; i++)
            {
                list.Add(_slots[i]);
            }
            return list;
        }
    }
}
