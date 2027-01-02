using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Components.Pages;

// Large-inventory filtering. In Summary mode the circuit holds no entries, so a filter is executed by
// IWorkspaceGitChangesReadService.SearchEntriesAsync and only the hits fetched so far live in the circuit
// (grown page by page as the "Loading more matches..." sentinel scrolls into view, until every match is
// listed), with the paths of all matches for the buttons (WorkspaceGitChanges.Found.cs). Small inventories (Full mode) keep the in-circuit matcher.
public sealed partial class WorkspaceGitChanges
{
    private const string SearchMoreKeyPrefix = ":search-more:";

    /// <summary>Hits fetched so far for the active filter; null when no search overlay is active.</summary>
    /// <param name="viewNumber"><see cref="_viewNumber"/> when its reading began.</param>
    private sealed class SearchState(string filter, int viewNumber)
    {
        public string Filter { get; } = filter;
        public int ViewNumber { get; } = viewNumber;
        public List<GitChangesSearchHit> Hits { get; } = [];
        public string? NextAfterKey { get; set; }
        public int? TotalMatches { get; set; }

        /// <summary>All matches, also those whose page is not read. Null until the first page is there.</summary>
        public GitChangesFoundFiles? Found { get; set; }
        public long SnapshotVersion { get; set; }
        public bool IsLoading { get; set; }

        /// <summary>The last page could not be read. Nothing reads it again by itself: that would go on in a loop.</summary>
        public bool LoadFailed { get; set; }
        public bool IsRetrying { get; set; }
        public bool HasMore => !string.IsNullOrEmpty(NextAfterKey);
    }

    private SearchState? _search;

    /// <summary>Another number says that the page knows of other files. A search that began before does not have them, so it is read again.</summary>
    private int _viewNumber;

    /// <summary>True while a debounced search is fetching its first page (the previous rows stay visible meanwhile).</summary>
    private bool _searchInFlight;

    /// <summary>Expand/collapse state of the search result tree. Separate from the browse tree and never persisted.</summary>
    private readonly HashSet<string> _searchCollapsedKeys = new(StringComparer.Ordinal);

    private CancellationTokenSource? _searchCts;

    /// <summary>True while the tree shows server-side search results instead of the browse tree.</summary>
    private bool SearchActive => _hydrationMode == GitChangesHydrationMode.Summary && _search is not null;

    private string? SearchSummaryText
    {
        get
        {
            if (!SearchActive || _search!.TotalMatches is not int total)
                return null;

            return total == 1 ? "1 match" : $"{total:N0} matches";
        }
    }

    /// <summary>Debounced search for the current filter text; each keystroke cancels the previous timer and query.</summary>
    private void ScheduleSearch()
    {
        CancelSearch();
        var cts = _searchCts = new CancellationTokenSource();
        _ = RunDebouncedSearchAsync(FilterReloadDebounceMs, cts.Token);
    }

    /// <summary>"Try again" of the search or of its next page.</summary>
    private Task RetrySearchAsync()
    {
        if (_search is not { LoadFailed: true } failed)
            return Task.CompletedTask;
        if (failed.Hits.Count > 0)
            return LoadMoreSearchAsync();
        CancelSearch();
        failed.IsRetrying = true;
        RebuildRows();
        var cts = _searchCts = new CancellationTokenSource();
        return RunDebouncedSearchAsync(delayMs: 0, cts.Token);
    }

    private async Task RunDebouncedSearchAsync(int delayMs, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delayMs, cancellationToken);
            if (_disposed)
                return;

            await InvokeAsync(async () =>
            {
                if (cancellationToken.IsCancellationRequested || _disposed)
                    return;

                // The previous rows (browse tree or earlier results) stay on screen while the first page loads and
                // are swapped for the new results in one render, so the tree never blanks between searches.
                var state = new SearchState(_filterQuery, _viewNumber) { IsLoading = true };
                _searchInFlight = true;
                StateHasChanged();

                try
                {
                    await FetchSearchPageAsync(state, cancellationToken);
                    if (cancellationToken.IsCancellationRequested || _disposed)
                        return;

                    _search = state;
                    _searchCollapsedKeys.Clear();
                    _arrivals++;
                    // What was reported while it was read has looked for the search before.
                    if (state.ViewNumber != _viewNumber)
                        await RefreshSearchAsync();
                    if (cancellationToken.IsCancellationRequested || _disposed)
                        return;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !_disposed)
                {
                    // Also a cancellation that the page did not ask for: a database that gives up.
                    // The list says it: the files of the search before are no answer to this one.
                    Logger.LogWarning(ex, "Git Changes search failed for workspace {WorkspaceId}", WorkspaceId);
                    state.LoadFailed = true;
                    _search = state;
                }
                finally
                {
                    if (!cancellationToken.IsCancellationRequested)
                        _searchInFlight = false;
                }

                RebuildRows();
                StateHasChanged();
                _workingList?.Raise();
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer keystroke.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The result of a Git Changes search could not be shown. WorkspaceId={WorkspaceId}", WorkspaceId);
        }
    }

    /// <summary>
    /// Applies a filter edit in Summary mode: blank returns to the browse tree, anything else schedules the
    /// debounced server-side search. Supersedes a pending hydration-mode reload.
    /// </summary>
    private void ApplySummaryFilter(string value)
    {
        CancelFilterReload();
        if (string.IsNullOrWhiteSpace(value))
        {
            ClearSearch();
            RebuildRows();
            return;
        }

        ScheduleSearch();
    }

    /// <summary>
    /// Every file row matching the current filter (all when blank), read page by page from Layer B. Used for
    /// change-walk order only; the caller holds the list weakly and the circuit never keeps it.
    /// </summary>
    private async Task<List<GitChangesTreeRow>> CollectWalkableFilesFromSearchAsync()
    {
        var inventory = _view!;
        var state = new SearchState(_filterQuery, _viewNumber);
        do
        {
            await FetchSearchPageAsync(state, CancellationToken.None);
        }
        while (state.HasMore);

        var byRepo = state.Hits
            .GroupBy(h => h.WorkspaceRepositoryId)
            .ToDictionary(g => g.Key, g => g.Select(h => h.Entry).ToList());
        var view = inventory with
        {
            Repositories = inventory.Repositories
                .Where(r => byRepo.ContainsKey(r.WorkspaceRepositoryId))
                .Select(r => r with { Changes = byRepo[r.WorkspaceRepositoryId] })
                .ToList(),
        };

        return GitChangesTreeBuilder.Build(view, filterQuery: null)
            .Where(r => r.Kind == GitChangesTreeRowKind.File)
            .ToList();
    }

    /// <summary>Cancels any pending or in-flight search query (does not clear the results).</summary>
    private void CancelSearch()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
    }

    /// <summary>Leaves search mode: the browse tree (and its page caches, untouched meanwhile) is shown again.</summary>
    private void ClearSearch()
    {
        CancelSearch();
        _searchInFlight = false;
        _search = null;
        _searchCollapsedKeys.Clear();
    }

    /// <summary>
    /// Fetches one page into <paramref name="state"/> (the first page when it holds no hits yet). If a newer
    /// snapshot landed between pages the cursor is stale, so the search restarts from its first page.
    /// </summary>
    private async Task FetchSearchPageAsync(SearchState state, CancellationToken cancellationToken)
    {
        if (_treeContextId is not { } ctxId)
        {
            state.IsLoading = false;
            return;
        }

        state.IsLoading = true;
        state.IsRetrying = state.LoadFailed;
        state.LoadFailed = false;
        try
        {
            var take = Math.Max(1, GitChangesOptions.Value.TreePageSize);
            var after = state.Hits.Count == 0 ? null : state.NextAfterKey;
            var page = await ReadService.SearchEntriesAsync(
                WorkspaceId, ctxId, state.Filter, after, take, cancellationToken);

            if (after is not null && page.SnapshotVersion != state.SnapshotVersion)
            {
                state.Hits.Clear();
                state.NextAfterKey = null;
                state.TotalMatches = null;
                state.Found = null;
                page = await ReadService.SearchEntriesAsync(
                    WorkspaceId, ctxId, state.Filter, afterKey: null, take, cancellationToken);
            }

            state.SnapshotVersion = page.SnapshotVersion;
            state.Hits.AddRange(page.Hits);
            state.NextAfterKey = page.NextAfterKey;
            state.TotalMatches ??= page.TotalMatchCount;
            state.Found ??= page.Found;
        }
        finally
        {
            state.IsLoading = state.IsRetrying = false;
        }
    }

    /// <summary>Raised by the search "Loading more matches..." sentinel: fetches the next page of hits.</summary>
    private async Task LoadMoreSearchAsync()
    {
        var state = _search;
        if (state is null || state.IsLoading || !state.HasMore)
            return;

        var token = _searchCts?.Token ?? CancellationToken.None;
        try
        {
            var reading = FetchSearchPageAsync(state, token);
            if (state.IsRetrying)
                await RefreshTreeAsync();
            await reading;
            _arrivals++;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Git Changes search page fetch failed for workspace {WorkspaceId}", WorkspaceId);
            state.LoadFailed = true;
        }

        if (ReferenceEquals(_search, state))
            await RefreshTreeAsync();
    }

    /// <summary>
    /// Runs the first search page synchronously with the projection load (open / reload), so the first paint
    /// already shows results. Clears the overlay when the filter is blank.
    /// </summary>
    private async Task LoadSearchForProjectionAsync(int generation)
    {
        if (string.IsNullOrWhiteSpace(_filterQuery))
        {
            ClearSearch();
            return;
        }

        // The search it ends leaves the sign to the next one, which is this load.
        CancelSearch();
        _searchInFlight = false;
        _searchCollapsedKeys.Clear();
        var state = new SearchState(_filterQuery, _viewNumber);
        await FetchSearchPageAsync(state, CancellationToken.None);
        if (generation == _loadGeneration)
            _search = state;
    }

    /// <summary>
    /// After a live snapshot the old cursor and hits are stale: re-run the search, fetching pages until the
    /// user's already-loaded depth is restored (or the matches run out), so their scroll position survives. Until then the
    /// buttons take nothing (<see cref="FoundFiles"/>). When it cannot be read, the list says it as it does for any search.
    /// </summary>
    private async Task RefreshSearchAsync()
    {
        var previous = _search;
        if (previous is null)
            return;

        var depth = previous.Hits.Count;
        var state = new SearchState(previous.Filter, _viewNumber);
        try
        {
            await FetchSearchPageAsync(state, CancellationToken.None);
            while (state.HasMore && state.Hits.Count < depth)
                await FetchSearchPageAsync(state, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Git Changes search could not be read again for workspace {WorkspaceId}", WorkspaceId);
            state.LoadFailed = true;
        }

        // Not when the tree got the files of another context, or the filter another text, meanwhile. Two repositories can be reported at a time: the one
        // that is reported last has the newest files, whichever ends first.
        if (_search is { } shown && shown.Filter == state.Filter && shown.ViewNumber < state.ViewNumber)
            _search = state;
    }

    /// <summary>
    /// Search result rows: the loaded hits grouped by section, repository and folder (every folder open by
    /// default), plus a sentinel while more matches exist. Section counts are hidden until every page is
    /// loaded because they would otherwise count only the hits fetched so far.
    /// </summary>
    private List<GitChangesTreeRow> BuildSearchRows()
    {
        var state = _search!;
        var hasFailed = state.LoadFailed || state.IsRetrying;
        if (state.Hits.Count == 0 && hasFailed)
            return [MoreRow("The search failed")];

        var byRepo = state.Hits
            .GroupBy(h => h.WorkspaceRepositoryId)
            .ToDictionary(g => g.Key, g => g.Select(h => h.Entry).ToList());

        var view = _view! with
        {
            Repositories = _view.Repositories
                .Where(r => byRepo.ContainsKey(r.WorkspaceRepositoryId))
                .Select(r => r with { Changes = byRepo[r.WorkspaceRepositoryId] })
                .ToList(),
        };

        var rows = GitChangesTreeBuilder.Build(view, filterQuery: null, _searchCollapsedKeys);
        if (state.HasMore)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Kind == GitChangesTreeRowKind.Section)
                    rows[i] = rows[i] with { Count = null };
            }

            rows.Add(MoreRow(hasFailed ? "More matches" : "Loading more matches..."));
        }

        return rows;

        GitChangesTreeRow MoreRow(string label) => new()
        {
            Key = $"{SearchMoreKeyPrefix}{state.Hits.Count}",
            Kind = GitChangesTreeRowKind.More,
            Depth = 1,
            Label = label,
            StateText = hasFailed && state.Hits.Count > 0 ? GitChangesTreeBuilder.NotRead : null,
            CanRetry = state.LoadFailed,
            IsRetrying = state.IsRetrying,
        };
    }

    private static bool IsSearchMoreRow(GitChangesTreeRow row) =>
        row.Kind == GitChangesTreeRowKind.More
        && row.Key.StartsWith(SearchMoreKeyPrefix, StringComparison.Ordinal);

    private async Task ToggleSearchExpandedAsync(GitChangesTreeRow row)
    {
        if (!_searchCollapsedKeys.Remove(row.Key))
            _searchCollapsedKeys.Add(row.Key);

        await RefreshTreeAsync();
    }

    /// <summary>
    /// Reveals a file in the search results: opens its ancestors, then pages further hits until the file's
    /// row exists (or the matches are exhausted, e.g. the file does not match the filter).
    /// </summary>
    private async Task EnsureSearchHitLoadedAsync(string filePath, int workspaceRepositoryId, bool isStagedSection)
    {
        var section = isStagedSection ? "staged" : "changed";
        var current = $"{section}/{workspaceRepositoryId}";
        _searchCollapsedKeys.Remove(section);
        _searchCollapsedKeys.Remove(current);
        var segments = filePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = $"{current}/{segments[i]}";
            _searchCollapsedKeys.Remove(current);
        }

        RebuildRows();
        while (_search is { HasMore: true, IsLoading: false } state
               && FindFileRow(workspaceRepositoryId, filePath, isStagedSection) is null)
        {
            var before = state.Hits.Count;
            await LoadMoreSearchAsync();
            RebuildRows();
            if (_search is null || _search.Hits.Count == before)
                break;
        }

        await RefreshTreeAsync();
    }
}
