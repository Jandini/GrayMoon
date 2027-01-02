using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// Where the timeline is, and what the panel lists there: the working files at Now, and the files of the commit at a commit. The list, the marked row and the
/// viewer follow the stop that the map reports.
/// </summary>
public sealed partial class WorkspaceGitChanges
{
    [Inject] private IHistoricalChangesReadService HistoricalChanges { get; set; } = default!;
    [Inject] private HistoricalMarkdownRenderer HistoricalDocuments { get; set; } = default!;

    private RenderPart? _panelPart;
    private RenderPart? _timelinePart;
    private RenderPart? _viewButtonsPart;
    private ChangesViewButtons? _viewButtons;
    private ChangesListPanel? _listPanel;
    private BranchActivityView? _activityView;
    private BranchActivityTimeline? _timeline;
    private BranchActivityTimelineState _timelineState = BranchActivityTimelineState.Initial;
    private BranchActivityPanelState _panelState = NoPanelState;

    private static readonly BranchActivityPanelState NoPanelState = new(0, new(), null, null, "The map is loading.", HasCommits: false, Selection: null);

    // The map reports often while it plays, and only a part of the page shows it. With a receiver the whole page would be rendered each time.
    private EventCallback<BranchActivityTimelineState> _onTimelineChanged;
    private EventCallback<BranchActivityPanelState> _onPanelChanged;

    /// <summary>
    /// The map of a context is in the page until the next render after the page selected another one, and it can still say something: that is not about the
    /// context that is selected now.
    /// </summary>
    private bool IsSelected((int WorkspaceId, WorkspaceFeatureContextId ContextId) contextOfMap) => !_disposed && _pageContext == contextOfMap;

    private void ListenToMapOf((int WorkspaceId, WorkspaceFeatureContextId ContextId) context)
    {
        _onTimelineChanged = new EventCallback<BranchActivityTimelineState>(null, (BranchActivityTimelineState state) =>
        {
            if (IsSelected(context))
                OnTimelineChanged(state);
        });
        _onPanelChanged = new EventCallback<BranchActivityPanelState>(null, (BranchActivityPanelState state) => IsSelected(context) ? OnPanelChanged(state) : Task.CompletedTask);
    }

    private ChangesCommitStop? _commitStop;

    /// <summary>The commit at which the timeline rests. One for the page: it keeps the search and the closed folders from commit to commit.</summary>
    private ChangesCommitStop CommitStop
    {
        get
        {
            if (_commitStop is null)
            {
                _commitStop = new ChangesCommitStop(HistoricalChanges, HistoricalDocuments, WorkerNotice, Logger);
                _commitStop.Changed += OnCommitStopChanged;
            }

            return _commitStop;
        }
    }

    private bool _showsDetails;
    private bool _listsCommits;
    private bool _isListOwed;

    /// <summary>A link with <c>?q=</c> came. It is about the working files, so the page goes to Now, and no commit is shown on the way.</summary>
    private bool _isLinkOwed;

    private BranchActivitySearch? _activityMatches;
    private BranchActivityFileSteps _activityFileSteps;

    /// <summary>What the browser and the map say about the stop is here.</summary>
    private bool IsStopKnown => _remembered is not null;

    /// <summary>The list of this stop. Null while it is not known: until the browser and the map answered. While commits are played it is that of the last one whose files were ready.</summary>
    private IChangeListSource? Files => !IsStopKnown ? null : _page.Stop.IsNow ? WorkingList : CommitStop.Files;

    private HistoricalComparison Comparison => _panelState.Report.ShowsCommit ? HistoricalComparison.ThisCommit : HistoricalComparison.BranchToHere;

    /// <summary>What a click may start, so that the list offers nothing that would be refused. A running job only locks it, see <see cref="IsMutating"/>.</summary>
    private ChangeListActions Actions =>
        IsStopKnown && _page.StartMutation().IsAllowed && _pageContext is { } context && AreFilesKnown(context.ContextId)
        && !IsPaused(context.ContextId) && WorkerBridge.IsWorkerConnected
            ? ChangeListActions.All
            : ChangeListActions.None;

    /// <summary>Takes over what the browser has. The map begins with the same.</summary>
    private void TakeRemembered(BranchActivityRemembered map, ChangesStoredView view)
    {
        if (_remembered is not null)
            return;

        _remembered = _isLinkOwed ? map with { IsNow = true } : map;
        _listsCommits = map.ListsCommits;
        _page = _page.GoTo(_page.Stop with { IsNow = _remembered.IsNow });
        if (map.Selected is { Path.Length: > 0 } selected && _chosen is null)
            _chosen = (selected.RepositoryId, selected.Path, null);
        TakeView(view);
    }

    private void ForgetStop()
    {
        _remembered = null;
        _timelineState = BranchActivityTimelineState.Initial;
        _panelState = NoPanelState;
        _activityMatches = null;
        _activityFileSteps = default;
        _fileToShow = null;
        _chosen = null;
        _mapFile = null;
        ClearMark();
        _ = CommitStop.GoToAsync(0, default, null);
    }

    /// <summary>
    /// The map is at another stop. The list, the marked row and everything that was selected change in this one turn: a render in between would offer an
    /// action of one stop on a row of another.
    /// </summary>
    /// <remarks>It does not wait for the files of the commit: the script gives the next report only after the answer to this one, and a repository can take long.</remarks>
    private async Task OnStopChanged(ChangesStop stop)
    {
        if (_disposed || _pageContext is not { } context)
            return;
        if (_isLinkOwed && !stop.IsNow)
        {
            // Only the map can go there, as soon as it is open.
            if (_panelState.IsMapReady)
                await GoToNowOfLinkAsync();
            return;
        }

        if (stop == _page.Stop)
            return;
        var wasNow = _page.Stop.IsNow;
        _page = _page.GoTo(stop);
        if (wasNow && stop.IsNow)
        {
            // Commits arrive, and the list is still the one of the working files: what is selected and open in it stays.
            StopArrived?.Invoke();
            StateHasChanged();
            return;
        }

        if (wasNow != stop.IsNow)
            CloseQuestions();
        // While commits are played the list stays until the next one is there, and the marked row with it.
        if (wasNow || stop is not { IsPlaying: true, Moment: not null })
            ClearMark();
        var opening = Task.CompletedTask;
        if (stop.IsStart)
            CommitStop.GoToStart(context.WorkspaceId, context.ContextId);
        else
            opening = CommitStop.GoToAsync(context.WorkspaceId, context.ContextId, stop.IsNow ? null : stop.Moment, stop.IsPlaying);
        OpenAtCommit();
        LeaveFileOfOtherStop();
        StopArrived?.Invoke();
        LeaveRemovedContext();
        StateHasChanged();
        _ = MarkAsync();
        _ = HearOfFailureAsync(opening);
    }

    private async Task HearOfFailureAsync(Task opening)
    {
        try
        {
            await opening;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The commit could not be shown. WorkspaceId={WorkspaceId}", WorkspaceId);
            if (!_disposed)
                ToastService.ShowError("The commit could not be shown. See logs for details.");
        }
    }

    /// <summary>Raised on the circuit when the stop or what is known of its files changed, for the walk from file to file.</summary>
    private event Action? StopArrived;

    private IChangeListSource? _markedIn;

    private void OnCommitStopChanged()
    {
        if (_disposed)
            return;

        Remember(v => v with { Closed = CommitStop.Closed });
        var isOtherList = !ReferenceEquals(_markedIn, CommitStop.Files);
        _markedIn = CommitStop.Files;
        StopArrived?.Invoke();
        StateHasChanged();
        if (isOtherList) // else the person closed a folder, and the search for the row would open it again
            _ = MarkAsync();
    }

    /// <summary>A link with a filter is about the working files, wherever the timeline was.</summary>
    private void ShowFilesOfTheLink()
    {
        if (!_isLinkOwed || _pageContext?.WorkspaceId != WorkspaceId || _page.IsContextRemoved)
            return;
        if (_panelState.IsMapReady)
            _ = GoToNowOfLinkAsync();
        else if (IsStopKnown && _page.Stop.IsNow && _hasActivityFailed)
            _isLinkOwed = false;
    }

    private async Task GoToNowOfLinkAsync()
    {
        _isLinkOwed = false;
        if (!_page.Stop.IsNow || !_panelState.Report.IsNow)
            await RunOnMapAsync("last");
    }

    /// <summary>The controls of this map, when they are in the page.</summary>
    private ElementReference? TimelineElementOf(int mapNumber) => _timelineState.MapNumber == mapNumber ? _timeline?.Element : null;

    private void OnTimelineChanged(BranchActivityTimelineState state)
    {
        if (_disposed)
            return;

        var isOtherMap = state.MapNumber != _timelineState.MapNumber;
        _timelineState = state;
        if (isOtherMap)
            StateHasChanged();
        else
            _timelinePart?.Renew();
    }

    private Task OnPanelChanged(BranchActivityPanelState state)
    {
        if (_disposed)
            return Task.CompletedTask;

        var isOtherMap = state.MapNumber != _panelState.MapNumber || state.IsMapReady != _panelState.IsMapReady;
        _panelState = state;
        if (state is { IsMapReady: true, Report.IsNow: true })
            _isLinkOwed = false; // where the link leads
        if (isOtherMap)
            StateHasChanged();
        else
            Renew();
        FollowSelectionOfMap(state.Selection);
        _ = GoToOwedCommitAsync(); // not waited for: the script goes on only after the answer to this
        return _isListOwed && state.IsMapReady ? ListCommitsAsync(_listsCommits) : Task.CompletedTask;

        void Renew()
        {
            _panelPart?.Renew();
            _viewButtonsPart?.Renew();
        }
    }

    /// <summary>A press in the timeline, by the name of the command in <c>activity-host.js</c>.</summary>
    private Task RunOnMapAsync(string command, params object?[] arguments) => _activityView?.RunAsync(command, arguments) ?? Task.CompletedTask;

    /// <summary>The choice is that of the map: it shows the same, and its button is the same one.</summary>
    private Task CompareAsync(HistoricalComparison comparison) => RunOnMapAsync("setShowsCommit", comparison == HistoricalComparison.ThisCommit);

    private ChangesPanelView PanelView => _showsDetails ? ChangesPanelView.Details : _listsCommits ? ChangesPanelView.Commits : ChangesPanelView.Files;

    /// <summary>The browser keeps Files or Commits. The details are for this visit only.</summary>
    private Task ShowInPanelAsync(ChangesPanelView view)
    {
        _showsDetails = view == ChangesPanelView.Details;
        return _showsDetails ? Task.CompletedTask : ListCommitsAsync(view == ChangesPanelView.Commits);
    }

    private Task ListCommitsAsync(bool listsCommits)
    {
        _listsCommits = listsCommits;
        _isListOwed = !_panelState.IsMapReady; // the map keeps it in the browser
        return RunOnMapAsync("keepPanel", listsCommits);
    }

    // ---- what is known of the working files

    /// <summary>What the page can say about the files of the shown context.</summary>
    private BranchActivityWorkingFiles FilesOfPanel =>
        IsTreeOfShownContext && ChangedRepositoryCount > 0 ? BranchActivityWorkingFiles.Some
        : _errorMessage is not null ? BranchActivityWorkingFiles.Failed // what was read before can be old, and to have no file is a claim
        : IsTreeOfShownContext && _view is not null ? BranchActivityWorkingFiles.None : BranchActivityWorkingFiles.Reading;

    private BranchActivityNowText? _now;

    /// <summary>What the panel, the header and the corner say of the uncommitted files. The page knows of a pause before the bridge does.</summary>
    private BranchActivityNowText Now => _now = BranchActivityNowText.Of(
        IsShownContextPaused && _activityStatus is { } status ? status with { Monitoring = BranchActivityMonitoring.Paused } : _activityStatus, FilesOfPanel, _hasActivityFailed, _now);

    // ---- the search: one text for the list, the commits and the map

    private void OnSearchTextChanged(string value)
    {
        Remember(v => v with { Search = value });
        OnFilterChanged(value);
        _ = CommitStop.SearchAsync(value);
    }

    /// <summary>What the map found for the text that is in the box now.</summary>
    private BranchActivitySearch? ShownSearch => _panelState is { IsMapReady: true, Report.Search: { } search } && search.Text == _filterQuery.Trim() ? search : null;

    private async Task OnSearchKeyDownAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Escape" && _filterQuery.Length > 0)
        {
            OnSearchTextChanged(string.Empty);
        }
        else if (e.Key == "Enter" && _panelState.IsMapReady && _activityMatches is not null && _activityView is { } map)
        {
            await ShowFileAsync(false); // the results are places on the map
            await (e.ShiftKey ? map.ShowPreviousResultAsync() : map.ShowNextResultAsync());
        }
    }

    /// <summary>The map says it also while it ends, and that can be with the page.</summary>
    private void OnActivityMatchesChanged(BranchActivitySearch? matches)
    {
        if (!_disposed)
            _activityMatches = matches;
    }

    private void OnActivityFileStepsChanged(BranchActivityFileSteps steps)
    {
        if (!_disposed)
            _activityFileSteps = steps;
    }

    private async Task FocusSearchAsync()
    {
        if (_page.IsFullPage)
        {
            _page = _page with { IsFullPage = false }; // the box is in the header
            StateHasChanged();
        }

        if (!await FocusAsync(FilterInputId))
            ToastService.ShowWarning("The search box could not be reached. Click it to search.");
    }

    // ---- the file that is selected: one for the list and the map, and the open one while the viewer is shown

    /// <summary>The row of it in the shown list. Null while the list has none.</summary>
    private GitChangesTreeRow? _selectedRow;

    /// <summary>The file that the person selected last, in the list or on the map.</summary>
    private (int RepositoryId, string Path, bool? IsStaged)? _chosen;

    /// <summary>What the map has selected, as far as the page heard.</summary>
    private (int RepositoryId, string Path)? _mapFile;

    /// <summary>Selections of the list that the map did not take yet.</summary>
    private int _selecting;

    /// <summary>What the map takes over as soon as it is open.</summary>
    private BranchActivityFileToShow? _fileToShow;

    private GitChangesTreeReveal _reveal;
    private int _markNumber;

    private (int RepositoryId, string Path, bool? IsStaged)? FileToMark =>
        _page is { IsFileShown: true, File: { } open } ? (open.RepositoryId, open.Path, open.IsStagedSide) : _chosen;

    private string? OpenFileKey => _page is { IsFileShown: true, File: { } open } && _selectedRow is { } row && FileOf(row) == (open.RepositoryId, open.Path) ? row.Key : null;

    private static (int RepositoryId, string Path)? FileOf(GitChangesTreeRow? row) => row is { Kind: GitChangesTreeRowKind.File, FilePath: { } path } ? (row.RepositoryId, path) : null;

    /// <summary>A press that was on its way when the list changed is about a row that is not there any more.</summary>
    private bool IsShownRow(GitChangesTreeRow row) => row.IsOfCommit == !_page.Stop.IsNow && Files?.State.Rows.Any(r => r.Key == row.Key) == true;

    private void ClearMark()
    {
        _markNumber++;
        _selectedRow = null;
        ClearMultiSelection();
    }

    /// <summary>Looks for the row of the selected file in the list of this stop, also below folders that are closed.</summary>
    /// <param name="isAsked">The person went to the file, so the list goes there too.</param>
    private async Task MarkAsync(bool isAsked = false)
    {
        if (_disposed || FileToMark is not { } file || Files is not { } files)
            return;

        var number = ++_markNumber;
        GitChangesTreeRow? row;
        try
        {
            row = await files.FindAsync(file.RepositoryId, file.Path, _page.Stop.IsNow ? file.IsStaged : null);
            if (row is null && file.IsStaged is not null && number == _markNumber)
                row = await files.FindAsync(file.RepositoryId, file.Path, null);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The row of the selected file could not be found. WorkspaceId={WorkspaceId}", WorkspaceId);
            return;
        }

        if (_disposed || number != _markNumber || !ReferenceEquals(files, Files))
            return;
        if (row is not null && (isAsked || _selectedRow?.Key != row.Key))
            _reveal = new(_reveal.Number + 1, isAsked);
        _selectedRow = row;
        StateHasChanged();
    }

    /// <summary>The person selected something on the map, or went to a place there with the search or a step.</summary>
    private void FollowSelectionOfMap(BranchActivitySelection? selected)
    {
        (int RepositoryId, string Path)? file = selected is null ? null
            : selected.Missing is { } missing ? (selected.RepositoryId, missing.Path)
            : selected.Kind == BranchActivityNodeKind.File ? (selected.RepositoryId, selected.Path) : null;
        if (file == _mapFile)
            return;

        _mapFile = file;
        // What the map did not take yet was chosen later than what it says.
        if (_selecting > 0 || _fileToShow is not null || (_chosen is { } chosen && file == (chosen.RepositoryId, chosen.Path)))
            return;

        _chosen = file is { } there ? (there.RepositoryId, there.Path, null) : null;
        if (_page.IsFileShown)
            return;
        ClearMark();
        _panelPart?.Renew();
        _ = MarkAsync(isAsked: true);
    }

    private void SelectRow(GitChangesTreeRow row, (int RepositoryId, string Path) file)
    {
        _markNumber++;
        _selectedRow = row;
        _chosen = (file.RepositoryId, file.Path, _page.Stop.IsNow ? row.IsStagedSection : null);
    }

    /// <summary>A click on a file: it is selected here and on the map, and with the viewer shown it is opened there.</summary>
    private Task SelectRowAsync(GitChangesFileSelectEventArgs args)
    {
        var row = args.Row;
        if (!IsShownRow(row) || FileOf(row) is not { } file)
            return Task.CompletedTask;

        if (_page.Stop.IsNow)
            SelectSeveral(args);
        SelectRow(row, file);
        if (_page.IsFileShown)
            Open(row, file);
        return SelectOnMapAsync(file);
    }

    private async Task SelectOnMapAsync((int RepositoryId, string Path) file)
    {
        if (_activityView is not { IsMapReady: true } map)
        {
            _fileToShow = new(file.RepositoryId, file.Path, IsUncommitted: _page.Stop.IsNow, IsAsked: false); // the map takes it when it opens
            return;
        }

        _fileToShow = null; // this one was chosen later
        _selecting++;
        try
        {
            await map.SelectFileAsync(file.RepositoryId, file.Path);
        }
        finally
        {
            _selecting--;
        }
    }

    /// <summary>The icon of the open file: the map, with this file in view.</summary>
    private async Task ShowOnMapAsync(GitChangesTreeRow row)
    {
        if (!IsShownRow(row) || FileOf(row) is not { } file)
            return;

        SelectRow(row, file);
        _fileToShow = new(file.RepositoryId, file.Path, IsUncommitted: _page.Stop.IsNow);
        await ShowFileAsync(false);
    }

    /// <summary>The map looked for the file, and leads to the nearest place when it has none there.</summary>
    private void OnFileShownOnMap((BranchActivityFileToShow File, bool IsOnMap) shown)
    {
        if (!_disposed && ReferenceEquals(shown.File, _fileToShow))
            _fileToShow = null;
    }

    private Task CopyPathOfRowAsync(GitChangesTreeRow row) => _page.Stop.IsNow ? CopyPathAsync(row) : Files is CommitListSource files ? CopyPathAsync(files, row) : Task.CompletedTask;
}
