using System.Diagnostics;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    private GitChangesHydrationMode _hydrationMode = GitChangesHydrationMode.Full;
    private readonly GitChangesTreeNodeCache _treeNodeCache = new();

    /// <summary>
    /// Fetches in flight, keyed by (repo, section, prefix). The value is the cache object being filled, so a
    /// fetch started against a cache that was since invalidated (live update) is recognised as orphaned and a
    /// fresh fetch for the same key is never blocked by it.
    /// </summary>
    private readonly Dictionary<string, GitChangesTreeNodeCache.PrefixPageCache> _prefixFetchInFlight =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Folder keys already given a default collapsed state in Summary mode. First sight collapses them so
    /// expanding a repo does not treat every child folder as open (which left permanent spinners).
    /// </summary>
    private readonly HashSet<string> _summaryFoldersSeeded = new(StringComparer.Ordinal);

    /// <summary>Bumped by every load of the page; an older load that finishes late must not overwrite a newer one.</summary>
    private int _loadGeneration;

    /// <summary>The newest load has not ended.</summary>
    private bool _isLoadRunning;

    /// <summary>
    /// Repositories that were reported while the newest load ran. It may have read them before, so each is read once more when it
    /// has ended. The load itself is not started again: a scan can report faster than a load takes, and the files of a newly
    /// chosen context would never be shown.
    /// </summary>
    private readonly HashSet<int> _reportedWhileLoading = [];

    private async Task ReadReportedWhileLoadingAsync(int generation)
    {
        var reported = _reportedWhileLoading.ToList();
        foreach (var repositoryId in reported)
        {
            // A newer load reads them all.
            if (_disposed || generation != _loadGeneration || _selectedContextId is not { } contextId)
                return;

            _reportedWhileLoading.Remove(repositoryId);
            await PatchRepositoryLiveAsync(WorkspaceId, contextId.Value, repositoryId);
        }
    }

    /// <summary>Another number says that the rows are others because files were read, and not because of the person.</summary>
    private int _arrivals;

    /// <summary>Counts the live reads of each repository.</summary>
    private readonly Dictionary<int, int> _patchVersions = [];

    private CancellationTokenSource? _filterReloadCts;

    /// <summary>Delay before a filter edit that needs a hydration-mode switch triggers a reload.</summary>
    private const int FilterReloadDebounceMs = 300;

    /// <summary>
    /// Opens the context with either full hydration (small inventories) or summary-first + collapsed repos
    /// (large). A filter on a large inventory stays in Summary mode and runs as a server-side search overlay.
    /// </summary>
    /// <returns>False when a newer load took over: nothing more may be done for this one.</returns>
    private async Task<bool> LoadProjectionAsync(int generation)
    {
        _countNewsBeforeLoad = Volatile.Read(ref _countNews);
        if (_selectedContextId is not WorkspaceFeatureContextId ctxId)
        {
            var workspaceView = await ReadService.GetWorkspaceAsync(WorkspaceId, CancellationToken.None);
            if (generation != _loadGeneration)
                return false;

            ShowFiles(null, workspaceView, GitChangesHydrationMode.Full);
            return true;
        }

        var options = GitChangesOptions.Value;

        var summaries = await ReadService.GetContextSummariesAsync(WorkspaceId, ctxId, CancellationToken.None);
        if (generation != _loadGeneration)
            return false;

        if (options.UseLargeHydration(summaries.TotalEntryCount))
        {
            // The rows of this context stay until everything that was open is read again.
            var before = _treeContextId == ctxId && _view is not null ? _rows : null;
            if (before is not null)
                _quietCacheRefreshDepth++;
            try
            {
                ShowFiles(ctxId, GitChangesTreeBuilder.ViewFromSummaries(summaries), GitChangesHydrationMode.Summary);
                if (before is not null)
                    _rows = before;

                // F5 / Ctrl+F5 / reload: put back whatever the user had expanded, then re-fetch those prefixes.
                var expandState = await ReadTreeStateAsync(ctxId.Value, GitChangesHydrationMode.Summary);
                if (generation != _loadGeneration)
                    return false;

                ApplyTreeState(expandState);

                await HydrateRestoredTreeAsync();
                if (generation != _loadGeneration)
                    return false;

                // A filter on a large inventory is a server-side search overlay on top of the browse tree.
                await LoadSearchForProjectionAsync(generation);
                if (generation != _loadGeneration)
                    return false;
            }
            catch when (generation == _loadGeneration)
            {
                // The pages of the rows before are not in memory any more.
                RebuildRows();
                throw;
            }
            finally
            {
                if (before is not null)
                    _quietCacheRefreshDepth--;
            }

            RebuildRows();
            return true;
        }

        var full = await ReadService.GetContextAsync(WorkspaceId, ctxId, CancellationToken.None);
        if (generation != _loadGeneration)
            return false;

        // A refresh keeps the folders as they are; a tree that opens gets the ones the person closed before it is drawn.
        var isOpening = _treeContextId != ctxId || _view is null || _hydrationMode != GitChangesHydrationMode.Full;
        var closed = isOpening ? await ReadTreeStateAsync(ctxId.Value, GitChangesHydrationMode.Full) : null;
        if (generation != _loadGeneration)
            return false;

        ShowFiles(ctxId, full, GitChangesHydrationMode.Full);
        if (closed is not null)
        {
            ApplyTreeState(closed);
            RebuildRows();
        }

        return true;
    }

    /// <summary>
    /// The one place where the tree gets the files of a context. The files, the rows, what is selected in them and the context
    /// they belong to change together, without an await in between: whoever acts on a row asks <see cref="_treeContextId"/>
    /// whose row it is. A selection does not go over to another context; <see cref="TryPrepareRestoredSelectionAsync"/>
    /// selects the same file there when it exists.
    /// </summary>
    private void ShowFiles(WorkspaceFeatureContextId? contextId, WorkspaceGitChangesView? view, GitChangesHydrationMode mode)
    {
        if (_treeContextId != contextId)
        {
            // The tree stays hidden until the same file is selected again, as when the page opens.
            _hideTreePendingRestore = DiffReviewHidesFileTree;
            _selectedRow = null;
            ForgetDiff();
            ResetMarkdownLinkState(keepHistory: false);
            ClearMultiSelection();
            ClearSearch();
            // Folders of the same path are other folders there. A refresh keeps what the person opened and closed.
            _collapsedKeys.Clear();
        }

        var wasLarge = _hydrationMode == GitChangesHydrationMode.Summary;
        _treeContextId = contextId;
        _hydrationMode = mode;
        _view = view;
        ShowCountsOfLoad();
        _treeNodeCache.Clear();
        _prefixFetchInFlight.Clear();
        _summaryFoldersSeeded.Clear();
        InvalidateWalkableFilesCache();
        // A small inventory opens expanded: only a large one gets its folders collapsed.
        if (mode == GitChangesHydrationMode.Full)
        {
            ClearSearch();
            // One that was large until now, for example before a commit, has them collapsed for that reason only.
            if (wasLarge)
                _collapsedKeys.Clear();
        }
        else
        {
            _collapsedKeys.Clear();
            GitChangesTreeBuilder.SeedCollapsedRepositories(view!, _collapsedKeys);
        }

        ClearFilterIfNoChangesRemain();
        _arrivals++;
        RebuildRows();
    }

    /// <summary>The tree can still show the context before while the files of the chosen one are read.</summary>
    private bool IsTreeOfShownContext => _treeContextId == _selectedContextId;

    /// <summary>
    /// Replaces one repository in <see cref="_view"/> when what is stored for it differs from what is shown.
    /// Never reloads sibling repositories' entries; in Summary mode it never reads this repository's entries
    /// either, only its status row, and re-fetches just the first page of each expanded prefix.
    /// </summary>
    private async Task PatchRepositoryLiveAsync(int workspaceId, int contextId, int repositoryId)
    {
        if (_selectedContextId is WorkspaceFeatureContextId selected && selected.Value != contextId)
            return;

        if (_isLoadRunning)
        {
            _reportedWhileLoading.Add(repositoryId);
            // The files of the context before stay until the load has ended.
            if (_view == null || !IsTreeOfShownContext)
                return;
        }

        // Without a resolved context yet too, and after a load that failed - fall back to a full reload.
        if (_view == null || !IsTreeOfShownContext || _treeContextId is not { } ctx)
        {
            await LoadAsync();
            return;
        }

        // Several reads of one repository can run at a time. The newest began last, so an older one that ends after it has nothing to add.
        var read = _patchVersions[repositoryId] = _patchVersions.GetValueOrDefault(repositoryId) + 1;
        // Asked before the row is read. A count that ends during the read is heard of after this, and reads the row again.
        var isCounting = LineStatsRefresh.IsCounting(workspaceId, repositoryId, ctx);
        try
        {
            var summaryMode = _hydrationMode == GitChangesHydrationMode.Summary;
            var patched = summaryMode
                ? await ReadService.GetRepositorySummaryAsync(workspaceId, ctx, repositoryId, CancellationToken.None)
                : await ReadService.GetRepositoryAsync(workspaceId, ctx, repositoryId, CancellationToken.None);
            if (_selectedContextId != ctx || _treeContextId != ctx)
                return; // Another context is shown by now, and its files are read as a whole.

            if (_patchVersions.GetValueOrDefault(repositoryId) != read)
                return;

            // The mode can change underneath us while we awaited a full reload.
            if (summaryMode != (_hydrationMode == GitChangesHydrationMode.Summary) || _view == null)
            {
                await LoadAsync();
                return;
            }

            if (patched is null)
            {
                var removed = _view.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId);
                if (removed is not null)
                    InvalidateRepositoryCaches(removed.WorkspaceRepositoryId);

                _countingRepositoryIds.Remove(repositoryId);
                _view = _view with
                {
                    Repositories = _view.Repositories
                        .Where(r => r.RepositoryId != repositoryId)
                        .ToList(),
                };
            }
            else
            {
                ReplaceRepositoryInView(patched);
                if (isCounting)
                    _countingRepositoryIds.Add(repositoryId);
                else
                    _countingRepositoryIds.Remove(repositoryId);
            }

            if (ShouldSwitchHydrationMode())
            {
                // The inventory crossed FullHydrationMaxEntries: reopen so the right mode is used.
                await LoadAsync();
                return;
            }

            if (summaryMode && patched is not null)
                await RefreshRepositoryCachesQuietlyAsync(patched.WorkspaceRepositoryId);

            // Search hits from before the snapshot may be gone or changed: re-run to the same loaded depth.
            if (summaryMode && SearchActive)
                await RefreshSearchAsync();

            InvalidateWalkableFilesCache();
            ClearFilterIfNoChangesRemain();
            // Another one is mid-way through reading its pages, and builds the rows when it has them.
            if (_quietCacheRefreshDepth == 0)
            {
                _arrivals++;
                RebuildRows();
            }

            await ClearSelectionIfStaleAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to patch Git Changes for repository {RepositoryId}", repositoryId);
            await LoadAsync();
            return;
        }

        // Another live patch is mid-way through re-fetching its repository's pages: painting now would show that
        // repository empty. That patch rebuilds the rows and paints when it finishes.
        if (_quietCacheRefreshDepth > 0)
            return;

        StateHasChanged();
    }

    /// <summary>
    /// True when the live-patched counts say the other hydration mode now applies. Summary mode switches back only when even the
    /// double-counting Staged+Changed total fits the threshold, so the distinct path count surely does and the
    /// reload cannot flap straight back into Summary.
    /// </summary>
    private bool ShouldSwitchHydrationMode()
    {
        if (_view is null)
            return false;

        var options = GitChangesOptions.Value;
        return _hydrationMode == GitChangesHydrationMode.Full
            ? options.UseLargeHydration(_view.Repositories.Sum(r => r.Changes.Count))
            : !options.UseLargeHydration(_view.Repositories.Sum(r => r.StagedCount + r.ChangedCount));
    }

    /// <summary>
    /// Greater than zero while a live snapshot is dropping and re-fetching one repository's page caches.
    /// <see cref="RefreshTreeAsync"/> skips its intermediate paints meanwhile: painting between the drop and the
    /// re-fetch showed the repository's rows as empty/"Loading..." (a flicker per snapshot, one snapshot per
    /// repository after a reload). The live patch paints once, with the fresh pages, when it finishes. A load of the
    /// context that is shown already does the same with all of its repositories.
    /// </summary>
    private int _quietCacheRefreshDepth;

    /// <summary>Drops one repository's caches and re-fetches its expanded prefixes without painting the gap.</summary>
    private async Task RefreshRepositoryCachesQuietlyAsync(int workspaceRepositoryId)
    {
        _quietCacheRefreshDepth++;
        try
        {
            InvalidateRepositoryCaches(workspaceRepositoryId);
            await RehydrateExpandedAsync(workspaceRepositoryId);
        }
        finally
        {
            _quietCacheRefreshDepth--;
        }
    }

    private void InvalidateRepositoryCaches(int workspaceRepositoryId)
    {
        _treeNodeCache.InvalidateRepository(workspaceRepositoryId);
        var prefix = $"{workspaceRepositoryId}|";
        foreach (var key in _prefixFetchInFlight.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            _prefixFetchInFlight.Remove(key);
    }

    private void ReplaceRepositoryInView(WorkspaceGitChangesRepositoryView patched)
    {
        if (_view is null)
            return;

        var list = _view.Repositories.ToList();
        var idx = list.FindIndex(r => r.RepositoryId == patched.RepositoryId
                                      || r.WorkspaceRepositoryId == patched.WorkspaceRepositoryId);
        if (idx >= 0)
            list[idx] = patched;
        else
            list.Add(patched);

        _view = _view with
        {
            Repositories = list.OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    private async Task ToggleExpandedAsync(GitChangesTreeRow row)
    {
        if (!row.HasChildren)
            return;

        // Search results have their own expand state and never fetch folder pages or persist anything.
        if (SearchActive)
        {
            await ToggleSearchExpandedAsync(row);
            return;
        }

        if (_collapsedKeys.Contains(row.Key) || IsNotRead(row))
        {
            await OpenAsync(row);
        }
        else
        {
            // Also while its first page is read: a second press takes the first one back.
            _collapsedKeys.Add(row.Key);
            await RefreshTreeAsync();
        }

        await PersistTreeStateAsync();
    }

    /// <summary>It is drawn open when its first page is there, see <see cref="GitChangesTreeBuilder.BuildFromCache"/>.</summary>
    private async Task OpenAsync(GitChangesTreeRow row)
    {
        _collapsedKeys.Remove(row.Key);
        await RefreshTreeAsync();
        if (_hydrationMode != GitChangesHydrationMode.Summary || row.IsDirectoryEntry)
            return;
        if (row.Kind == GitChangesTreeRowKind.Section)
            await HydrateSectionAsync(row.IsStagedSection, readsFailedAgain: true);
        else
            await HydrateExpandedTreeAsync(row.WorkspaceRepositoryId, row.IsStagedSection, PrefixOf(row), readsFailedAgain: true);
    }

    /// <summary>The first page could not be read, so the row is drawn closed also when the person opened it.</summary>
    private bool IsNotRead(GitChangesTreeRow row) =>
        _hydrationMode == GitChangesHydrationMode.Summary
        && row.Kind is GitChangesTreeRowKind.Repository or GitChangesTreeRowKind.Folder
        && _treeNodeCache.TryGet(row.WorkspaceRepositoryId, row.IsStagedSection, PrefixOf(row)) is { HasLoaded: false, LoadFailed: true };

    private static string PrefixOf(GitChangesTreeRow row) =>
        row.Kind == GitChangesTreeRowKind.Repository ? string.Empty : GitChangesTreeBuilder.FolderRelativePathOf(row);

    /// <summary>"Try again" in a row: of a folder or a repository, of the next page of one, or of the search.</summary>
    private async Task RetryListRowAsync(GitChangesTreeRow row)
    {
        if (IsSearchMoreRow(row))
        {
            await RetrySearchAsync();
            return;
        }

        if (row.Kind == GitChangesTreeRowKind.More)
        {
            await LoadMoreAsync(row);
            return;
        }

        if (!IsNotRead(row))
            return;
        await OpenAsync(row);
        await PersistTreeStateAsync();
    }

    /// <summary>Raised by a "Loading more..." sentinel row: fetches the next page of its prefix.</summary>
    private Task LoadMoreAsync(GitChangesTreeRow row) =>
        IsSearchMoreRow(row)
            ? LoadMoreSearchAsync()
            : row.Kind == GitChangesTreeRowKind.More
                ? FetchPrefixPageAsync(row.WorkspaceRepositoryId, row.IsStagedSection, row.PathPrefix ?? string.Empty)
                : Task.CompletedTask;

    private static string SectionKeyOf(bool isStagedSection) => isStagedSection ? "staged" : "changed";

    private static string NodeKeyOf(int workspaceRepositoryId, bool isStagedSection, string pathPrefix) =>
        string.IsNullOrEmpty(pathPrefix)
            ? $"{SectionKeyOf(isStagedSection)}/{workspaceRepositoryId}"
            : $"{SectionKeyOf(isStagedSection)}/{workspaceRepositoryId}/{pathPrefix}";

    /// <summary>
    /// Ensures the first page of <paramref name="pathPrefix"/> is cached, then does the same for every child
    /// folder the user has open (they lost their cache while an ancestor was collapsed or after a live update).
    /// Never fetches closed folders, and beyond a first page only what failed.
    /// </summary>
    /// <param name="readsFailedAgain">Only when the person asked for it: what failed is not read again by itself.</param>
    private async Task HydrateExpandedTreeAsync(int workspaceRepositoryId, bool isStagedSection, string pathPrefix, bool readsFailedAgain = false)
    {
        var cache = _treeNodeCache.TryGet(workspaceRepositoryId, isStagedSection, pathPrefix);
        if (cache is null or { HasLoaded: false, LoadFailed: false } || (readsFailedAgain && cache.LoadFailed))
            await FetchPrefixPageAsync(workspaceRepositoryId, isStagedSection, pathPrefix);

        cache = _treeNodeCache.TryGet(workspaceRepositoryId, isStagedSection, pathPrefix);
        if (cache is null)
            return;

        foreach (var child in cache.Children.ToList())
        {
            if (!child.IsFolder || child.IsDirectoryEntry)
                continue;
            if (_collapsedKeys.Contains(NodeKeyOf(workspaceRepositoryId, isStagedSection, child.Path)))
                continue;

            await HydrateExpandedTreeAsync(workspaceRepositoryId, isStagedSection, child.Path, readsFailedAgain);
        }
    }

    /// <summary>The same for every repository of a section that is open. A closed section reads nothing.</summary>
    private async Task HydrateSectionAsync(bool isStagedSection, bool readsFailedAgain = false)
    {
        foreach (var repo in _view?.Repositories.ToList() ?? [])
        {
            if (_disposed)
                return;
            await HydrateOpenRepositoryAsync(repo, isStagedSection, readsFailedAgain);
        }
    }

    private async Task HydrateOpenRepositoryAsync(WorkspaceGitChangesRepositoryView repo, bool isStagedSection, bool readsFailedAgain = false)
    {
        if ((isStagedSection ? repo.StagedCount : repo.ChangedCount) <= 0)
            return;
        if (_collapsedKeys.Contains(SectionKeyOf(isStagedSection)) || _collapsedKeys.Contains(NodeKeyOf(repo.WorkspaceRepositoryId, isStagedSection, string.Empty)))
            return;

        await HydrateExpandedTreeAsync(repo.WorkspaceRepositoryId, isStagedSection, string.Empty, readsFailedAgain);
    }

    /// <summary>Re-opens every section of one repository that is currently expanded after its caches were dropped.</summary>
    private async Task RehydrateExpandedAsync(int workspaceRepositoryId)
    {
        var repo = _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == workspaceRepositoryId);
        if (repo is null)
            return;

        foreach (var staged in new[] { true, false })
            await HydrateOpenRepositoryAsync(repo, staged);
    }

    /// <summary>
    /// Fetches the next page of direct children of one prefix into the node cache (the first page when the
    /// cache is empty). One page per call: further pages load when the "Loading more..." sentinel scrolls into
    /// view, so the circuit only holds what the user has scrolled to.
    /// </summary>
    private async Task FetchPrefixPageAsync(int workspaceRepositoryId, bool isStagedSection, string pathPrefix)
    {
        if (_treeContextId is not { } ctxId)
            return;

        var cache = _treeNodeCache.GetOrCreate(workspaceRepositoryId, isStagedSection, pathPrefix);
        if (cache.IsComplete)
            return;

        var flightKey = $"{workspaceRepositoryId}|{isStagedSection}|{pathPrefix}";
        if (_prefixFetchInFlight.TryGetValue(flightKey, out var owner) && ReferenceEquals(owner, cache))
            return;

        _prefixFetchInFlight[flightKey] = cache;
        cache.IsLoading = true;
        cache.IsRetrying = cache.LoadFailed;
        cache.LoadFailed = false;
        if (cache.Children.Count == 0 || cache.IsRetrying)
            await RefreshTreeAsync();

        bool IsCurrent() =>
            ReferenceEquals(_treeNodeCache.TryGet(workspaceRepositoryId, isStagedSection, pathPrefix), cache)
            && _prefixFetchInFlight.TryGetValue(flightKey, out var o)
            && ReferenceEquals(o, cache);

        try
        {
            var take = Math.Max(1, GitChangesOptions.Value.TreePageSize);
            var page = await ReadService.GetEntryPageAsync(
                WorkspaceId,
                ctxId,
                workspaceRepositoryId,
                isStagedSection,
                pathPrefix,
                cache.HasLoaded ? cache.NextAfterChildKey : null,
                take,
                filter: null,
                CancellationToken.None);

            if (!IsCurrent())
                return; // Invalidated by a live update while in flight; its replacement fetch owns the result.

            if (cache.HasLoaded && page.SnapshotVersion != cache.SnapshotVersion)
            {
                // A newer snapshot landed between pages: restart this prefix from its first page.
                cache.Reset(0);
                page = await ReadService.GetEntryPageAsync(
                    WorkspaceId,
                    ctxId,
                    workspaceRepositoryId,
                    isStagedSection,
                    pathPrefix,
                    afterChildKey: null,
                    take,
                    filter: null,
                    CancellationToken.None);

                if (!IsCurrent())
                    return;
            }

            cache.ApplyPage(page);
            SeedCollapsedFolderChildren(workspaceRepositoryId, isStagedSection, pathPrefix, page);
            _arrivals++;
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                cache.LoadFailed = true;
                Logger.LogWarning(ex,
                    "Git Changes prefix page fetch failed for repo {WorkspaceRepositoryId} prefix depth {PrefixDepth}",
                    workspaceRepositoryId, pathPrefix.Count(c => c == '/') + (pathPrefix.Length == 0 ? 0 : 1));
            }
        }
        finally
        {
            cache.IsLoading = cache.IsRetrying = false;
            if (_prefixFetchInFlight.TryGetValue(flightKey, out var current) && ReferenceEquals(current, cache))
                _prefixFetchInFlight.Remove(flightKey);

            EvictHiddenCaches();
            await RefreshTreeAsync();
        }
    }

    /// <summary>
    /// Fetches pages of one prefix until the child with <paramref name="childKey"/> is cached, the prefix is
    /// exhausted, or a fetch fails / makes no progress. Used to reveal a specific file that may sit beyond the first page.
    /// </summary>
    private async Task FetchUntilChildAsync(int workspaceRepositoryId, bool isStagedSection, string pathPrefix, string childKey)
    {
        while (true)
        {
            var cache = _treeNodeCache.TryGet(workspaceRepositoryId, isStagedSection, pathPrefix);
            if (cache is { HasLoaded: true })
            {
                if (cache.Children.Any(c => c.ChildKey == childKey) || cache.IsComplete || cache.LoadFailed)
                    return;
            }

            var before = cache?.Children.Count ?? -1;
            var loadedBefore = cache?.HasLoaded ?? false;
            await FetchPrefixPageAsync(workspaceRepositoryId, isStagedSection, pathPrefix);

            var after = _treeNodeCache.TryGet(workspaceRepositoryId, isStagedSection, pathPrefix);
            if (after is null or { LoadFailed: true } || (after.Children.Count == before && after.HasLoaded == loadedBefore))
                return;
        }
    }

    /// <summary>
    /// First time we see a folder under a prefix, collapse it. Expanding a repo then only shows that
    /// level; nested folders stay closed until the user opens them (and only then do we fetch).
    /// </summary>
    private void SeedCollapsedFolderChildren(
        int workspaceRepositoryId,
        bool isStagedSection,
        string pathPrefix,
        GitChangesEntryPage page)
    {
        if (_hydrationMode != GitChangesHydrationMode.Summary)
            return;

        var parentKey = NodeKeyOf(workspaceRepositoryId, isStagedSection, pathPrefix);

        foreach (var child in page.Children)
        {
            if (!child.IsFolder || child.IsDirectoryEntry)
                continue;

            var folderKey = $"{parentKey}/{child.Name}";
            if (_summaryFoldersSeeded.Add(folderKey))
                _collapsedKeys.Add(folderKey);
        }
    }

    /// <summary>
    /// Keeps retained child rows near <c>CircuitVisibleRowBudget</c> by dropping caches of prefixes the user has
    /// collapsed (or whose ancestor is collapsed). Layer B is untouched; expanding again re-fetches the first page.
    /// Caches of expanded prefixes are never dropped, so the virtualized window is always intact.
    /// </summary>
    private void EvictHiddenCaches()
    {
        var options = GitChangesOptions.Value;
        var budget = Math.Max(options.CircuitVisibleRowBudget, options.TreePageSize * 2);
        if (_treeNodeCache.TotalCachedChildren <= budget)
            return;

        // One without a page holds no rows, only that it failed, which its row says.
        _treeNodeCache.Evict((key, cache) => !cache.IsLoading && cache.HasLoaded && !IsPrefixPathExpanded(key));
    }

    private bool IsPrefixPathExpanded(GitChangesTreeNodeCache.PrefixKey key)
    {
        if (_collapsedKeys.Contains(SectionKeyOf(key.IsStagedSection)))
            return false;

        var current = NodeKeyOf(key.WorkspaceRepositoryId, key.IsStagedSection, string.Empty);
        if (_collapsedKeys.Contains(current))
            return false;

        foreach (var segment in key.PathPrefix.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = $"{current}/{segment}";
            if (_collapsedKeys.Contains(current))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Rebuild and paint on the circuit sync context. After <c>await</c> (SQLite page fetch), a bare
    /// <see cref="ComponentBase.StateHasChanged"/> can leave the spinner stuck until the next click.
    /// </summary>
    private Task RefreshTreeAsync() => InvokeAsync(() =>
    {
        if (_quietCacheRefreshDepth > 0)
            return;

        RebuildRows();
        StateHasChanged();
        _workingList?.Raise();
    });

    /// <summary>
    /// Debounced reload for filter edits that must switch hydration mode. Each keystroke cancels the previous
    /// timer, so typing triggers one reload after the user pauses instead of one per character.
    /// </summary>
    private void ScheduleFilterReload()
    {
        _filterReloadCts?.Cancel();
        _filterReloadCts?.Dispose();
        var cts = _filterReloadCts = new CancellationTokenSource();
        _ = ReloadAfterFilterDelayAsync(cts.Token);
    }

    private async Task ReloadAfterFilterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(FilterReloadDebounceMs, cancellationToken);
            if (_disposed)
                return;

            await InvokeAsync(() => LoadAsync());
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer keystroke.
        }
        catch (Exception ex) when (!_disposed)
        {
            Logger.LogWarning(ex, "Git Changes filter reload failed for workspace {WorkspaceId}", WorkspaceId);
        }
    }

    private void CancelFilterReload()
    {
        _filterReloadCts?.Cancel();
        _filterReloadCts?.Dispose();
        _filterReloadCts = null;
    }
}
