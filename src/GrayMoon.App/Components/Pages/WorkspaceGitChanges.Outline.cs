using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The working changes beside the map of Branch Activity. It is the tree of Working Changes, with the same rows, folders and paging. Only its filter is that of the
/// view that shows it (<see cref="TreeFilter"/>), and a click selects on the map in place of opening the diff.
/// </summary>
public sealed partial class WorkspaceGitChanges
{
    /// <summary>The row of the file that the person pressed in the outline, or came with from the list. The map knows neither its section nor a file that has no place there.</summary>
    private GitChangesTreeRow? _outlineRow;

    private bool _isOutlineRowOnMap;

    /// <summary>The pressed row, until the open map answered. It is marked at once.</summary>
    private GitChangesTreeRow? _rowOnItsWay;

    /// <summary>What the panel beside the map can say about the files of the shown context.</summary>
    private BranchActivityWorkingFiles FilesOfPanel =>
        IsTreeOfShownContext && ChangedRepositoryCount > 0 ? BranchActivityWorkingFiles.Some
        : _errorMessage is not null ? BranchActivityWorkingFiles.Failed // what was read before can be old, and to have no file is a claim
        : IsTreeOfShownContext && _view is not null ? BranchActivityWorkingFiles.None : BranchActivityWorkingFiles.Reading;

    private BranchActivityNowText? _now;

    /// <summary>What the list, the header and the panel beside the map say of the uncommitted files. The page knows of a pause before the bridge does.</summary>
    private BranchActivityNowText Now => _now = BranchActivityNowText.Of(
        IsShownContextPaused && _activityStatus is { } status ? status with { Monitoring = BranchActivityMonitoring.Paused } : _activityStatus, FilesOfPanel, _hasActivityFailed, _now);

    /// <summary>There are files, and none is one that was searched for.</summary>
    private bool HasNoMatch => ChangedRepositoryCount > 0 && _rows.Count == 0 && !_searchInFlight && !string.IsNullOrWhiteSpace(TreeFilter);

    /// <summary>What the map takes over from the view before, until it is open and has it. It belongs to the shown context, and ends when the map is left.</summary>
    private BranchActivityFileToShow? _fileToShow;

    /// <summary>What filters the tree: the search of the list, or that of the map while the map is there.</summary>
    private string TreeFilter => _mode.View == ChangesPageView.Working ? _filterQuery : _activitySearch;

    /// <summary>The file that the outline shows as selected: one that the map did not take yet, else that of the map, or a pressed one that has no place there.</summary>
    private WorkingChangesFile? OutlineFileOf(BranchActivitySelection? selected) =>
        (FileOf(_rowOnItsWay) ?? FileThatWaits) is { } chosen ? chosen
        : selected is null ? FileWithoutPlace
        : selected.Kind == BranchActivityNodeKind.File ? WorkingFileOf(selected.RepositoryId, selected.Path) : null;

    private WorkingChangesFile? FileWithoutPlace => _outlineRow is { } pressed && !_isOutlineRowOnMap ? FileOf(pressed) : null;

    private static WorkingChangesFile? FileOf(GitChangesTreeRow? row) => row is { FilePath: { } path } ? new(row.WorkspaceRepositoryId, path) : null;

    // The tree has the ids of the repositories in the Workspace, the map and the reviews those of the repositories.

    private WorkingChangesFile? WorkingFileOf(int? repositoryId, string? path) =>
        path is not null && _view?.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId) is { } repository ? new(repository.WorkspaceRepositoryId, path) : null;

    private HistoricalFileKey? MapFileOf(GitChangesTreeRow? row) =>
        row is { FilePath: { } path } && _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == row.WorkspaceRepositoryId) is { } repository ? new(repository.RepositoryId, path) : null;

    // ---- to the map

    /// <summary>
    /// What the map takes over from the list or the review that is left: the selected file, or the one whose icon was pressed. The outline of what is not
    /// committed is the tree of the list, so only the review of a commit has folders to give, and only when it took them from the outline: one that opened while
    /// that was not on the screen has its own, which say nothing about it.
    /// </summary>
    private BranchActivityFileToShow? FileForTheMap(GitChangesTreeRow? asked)
    {
        if (!_mode.IsHistorical)
        {
            if (!IsTreeOfShownContext || _view is null)
                return null;
            var row = asked ?? _selectedRow;
            var selected = MapFileOf(row);
            (_outlineRow, _isOutlineRowOnMap) = (selected is null ? null : row, true);
            return selected is null ? null : new(selected.RepositoryId, selected.Path, IsUncommitted: true, IsAsked: asked is not null);
        }

        if (_moment is not { } moment)
            return null;

        // The rows of a review have the id of the repository.
        var file = asked is { FilePath: { } path } ? new HistoricalFileKey(asked.WorkspaceRepositoryId, path) : FileOfReview;
        var folders = !moment.IsUncommitted && RememberedReview is { HasFoldersOfMap: true } ? ShownReview?.Folders() : null;
        if (file is not null && !(moment.IsUncommitted && IsOutlineRow(file.RepositoryId, file.Path)))
            _outlineRow = null;
        return file is null && folders is not { Count: > 0 }
            ? null
            : new(file?.RepositoryId ?? moment.Commit.RepositoryId, file?.Path, moment.IsUncommitted, IsAsked: asked is not null, folders);
    }

    private bool IsOutlineRow(int repositoryId, string? path) => MapFileOf(_outlineRow) is { } file && file.RepositoryId == repositoryId && file.Path == path;

    /// <summary>The icon of a file, in the list and in a review: the map with this file selected.</summary>
    private async Task ShowOnMapAsync(GitChangesTreeRow row)
    {
        if (row.FilePath is null || !(_mode.IsHistorical || (IsWorkingShown && IsTreeOfShownContext)))
            return;

        await (_mode.IsHistorical ? LeaveMomentAsync(_mode.BackToActivity(), row) : ToggleModeAsync(row));
        // The icon that was pressed is gone. This button stays, and leads back.
        if (!_disposed)
            await FocusAsync(GitChangesModeToggle.ButtonId);
    }

    /// <summary>The map looked for the file. One that was only selected before is not spoken of when it has no place there.</summary>
    private void OnFileShownOnMap((BranchActivityFileToShow File, bool IsOnMap) shown)
    {
        if (_disposed || !ReferenceEquals(shown.File, _fileToShow))
            return;

        _fileToShow = null;
        if (shown.IsOnMap)
            return;
        if (shown.File.IsUncommitted && IsOutlineRow(shown.File.RepositoryId, shown.File.Path))
            _isOutlineRowOnMap = false;
        if (shown.File is { IsAsked: true, Path: { } path })
            ToastService.Show($"{System.IO.Path.GetFileName(path.TrimEnd('/'))} has no place on the map.");
    }

    private async Task SelectOnMapAsync(GitChangesTreeRow row)
    {
        if (!IsActivityShown || !IsTreeOfShownContext || MapFileOf(row) is not { } file)
            return;

        (_outlineRow, _isOutlineRowOnMap) = (row, true);
        if (OpenMap is not { IsMapReady: true } map)
        {
            _rowOnItsWay = null;
            _fileToShow = new(file.RepositoryId, file.Path, IsUncommitted: true); // the map takes it when it opens
            return;
        }

        _fileToShow = null; // this one was chosen later
        _rowOnItsWay = row;
        var isOnMap = await map.SelectFileAsync(file.RepositoryId, file.Path);
        if (ReferenceEquals(_rowOnItsWay, row))
            _rowOnItsWay = null;
        // A map that ended meanwhile has no answer.
        if (_disposed || !ReferenceEquals(_outlineRow, row) || !ReferenceEquals(OpenMap, map) || isOnMap)
            return;

        _isOutlineRowOnMap = false;
        ToastService.Show($"{row.Label} has no place on the map: there are too many new files. \"Changes\" shows it.");
    }

    /// <summary>A file that was selected on the map comes into view in the tree, also from below folders that are closed.</summary>
    private async Task OpenFoldersOfAsync(WorkingChangesFile file)
    {
        // What a search on a large inventory did not find is not looked for in all of its pages.
        if (!IsTreeOfShownContext || SearchActive)
            return;

        var location = new MarkdownPreviewLocation(file.WorkspaceRepositoryId, file.Path, IsStagedSection: false);
        if (await FindChangeSectionAsync(location) is { } isStagedSection && !_disposed && IsTreeOfShownContext)
            await EnsureAncestorsExpandedAsync(file.Path, file.WorkspaceRepositoryId, isStagedSection);
    }

    // ---- from the map

    /// <summary>The Activity button in the list and beside the map. The other view shows the same tree with the same file.</summary>
    private async Task SwitchViewAsync()
    {
        if (!IsActivityShown)
        {
            await ToggleModeAsync();
            return;
        }

        var context = _modeContext;
        if (OpenMap is { } map && await map.LeaveToChangesAsync())
            return; // it said what is selected, see ShowChangesAsync
        if (_disposed || !IsActivityShown || _modeContext != context)
            return;

        // There is no map that knows it. The list is as the person left it, unless a file was asked for meanwhile.
        if ((FileThatWaits ?? FileWithoutPlace ?? RememberedFile) is { } file)
            await OpenChangesAsync(file, () => ToggleModeAsync());
        else
            await ToggleModeAsync();
    }

    /// <summary>The uncommitted file that the map did not take yet.</summary>
    private WorkingChangesFile? FileThatWaits => _fileToShow is { IsUncommitted: true } waiting ? WorkingFileOf(waiting.RepositoryId, waiting.Path) : null;

    /// <summary>The file that was selected on the map last, while the outline marks it without a map.</summary>
    private WorkingChangesFile? RememberedFile =>
        _remembered is { Selected: { Path.Length: > 0 } place } && (_remembered.IsNow || _hasActivityFailed) && WorkingFileOf(place.RepositoryId, place.Path) is { } file && _rows.Any(r => FileOf(r) == file) ? file : null;

    /// <summary>"Changes" beside the map: the list with the file that is selected and its diff. Without one none is selected there either.</summary>
    private Task ShowChangesAsync(BranchActivityWorkingFile selected) =>
        IsActivityShown ? OpenChangesAsync(FileThatWaits ?? WorkingFileOf(selected.RepositoryId, selected.Path) ?? FileWithoutPlace, () => ToggleModeAsync()) : Task.CompletedTask;

    /// <summary>The icon of a file beside the map.</summary>
    private Task OpenFromOutlineAsync(GitChangesTreeRow row)
    {
        if (!IsActivityShown || !IsTreeOfShownContext || FileOf(row) is not { } file)
            return Task.CompletedTask;

        (_outlineRow, _isOutlineRowOnMap) = (row, true);
        return OpenChangesAsync(file, () => ToggleModeAsync());
    }

    /// <summary>Goes to the list with this file, or with none selected. A file that is still open there keeps its diff.</summary>
    private async Task OpenChangesAsync(WorkingChangesFile? file, Func<Task> leave)
    {
        // Until the files of the context are read its list knows no file. It opens with the one that is remembered of it.
        var isListKnown = IsTreeOfShownContext && _view is not null;
        // The map has one mark for a file that is staged and changed again.
        var isStaged = file is not null && (FileOf(_outlineRow) == file ? _outlineRow : FileOf(_selectedRow) == file ? _selectedRow : null) is { IsStagedSection: true };
        var isOpen = file is not null && FileOf(_selectedRow) == file && _selectedRow!.IsStagedSection == isStaged;
        if (isListKnown)
            _isRestoreOwed = false; // what is selected here is what the person sees there, and not the one of before

        // All in this turn: after a wait the page can show another view or context.
        var leaving = leave();
        var clearing = isListKnown && file is null ? SelectNoFileAsync() : Task.CompletedTask;
        StateHasChanged(); // the viewers of the list have to be there before the diff
        if (isListKnown && file is not null && !isOpen)
            await ShowWorkingFileAsync(new(file.WorkspaceRepositoryId, file.Path, isStaged));
        await clearing;
        await leaving;
        // The button that was pressed can be gone. This one stays, and leads back.
        if (!_disposed)
            await FocusAsync(GitChangesModeToggle.ButtonId);
    }

    /// <summary>The map has no file, so the list has none: also not again after the next load. Another context keeps its own.</summary>
    private Task SelectNoFileAsync()
    {
        ClearMultiSelection();
        var clearing = ClearSelectionQuietlyAsync(clearMemory: true);
        Remember(v => v with { HasNoFile = true });
        return clearing;
    }

    /// <summary>As a click on the file in the tree, whose folders are opened first. A file that was committed or undone meanwhile is not there any more.</summary>
    private async Task ShowWorkingFileAsync(MarkdownPreviewLocation location)
    {
        try
        {
            var contextId = RequireSelectedContextId();
            var before = _selectedRow?.Key;
            var section = await FindChangeSectionAsync(location);
            if (IsSuperseded())
                return;
            if (section is not { } isStagedSection)
            {
                await SelectNoFileAsync();
                return;
            }

            var row = await FindOrBuildChangeRowAsync(location with { IsStagedSection = isStagedSection });
            if (row is null || IsSuperseded())
                return;

            SelectFile(new GitChangesFileSelectEventArgs(row, CtrlKey: false, ShiftKey: false));
            _scrollSelectionIntoViewPending = true;
            _scrollSelectionAttempts = 0;
            StateHasChanged();

            // Another context or view, or another file that the person chose meanwhile, wins.
            bool IsSuperseded() => _disposed || _selectedContextId != contextId || !IsTreeOfShownContext || !IsWorkingShown || (_selectedRow is { } now && now.Key != before);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The selected file could not be shown in Changes. WorkspaceId={WorkspaceId}", WorkspaceId);
            if (!_disposed)
                ToastService.ShowError($"Could not open {location.FilePath}.");
        }
    }

    // ---- the review of uncommitted files: its folders are those of the list, where a folder can be in both sections

    /// <summary>The folders of a repository that are closed in the list, in one section or in both. Null when the list does not hold all of its files, or they are not read yet.</summary>
    private List<BranchActivityFolder>? ClosedInList(int repositoryId)
    {
        if (!IsTreeOfShownContext || _hydrationMode != GitChangesHydrationMode.Full || _view?.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId) is not { } repository)
            return null;

        return new[] { true, false }
            .Select(isStagedSection => NodeKeyOf(repository.WorkspaceRepositoryId, isStagedSection, string.Empty))
            .SelectMany(root => _collapsedKeys.Where(key => key == root || key.StartsWith(root + "/", StringComparison.Ordinal)).Select(key => key[root.Length..].TrimStart('/')))
            .Distinct()
            .Select(path => new BranchActivityFolder(repositoryId, path))
            .ToList();
    }

    /// <summary>What the person opened and closed in the review of uncommitted files is so in the list, and with it beside the map. The rest stays as it is there.</summary>
    private void TakeFoldersOfReview()
    {
        if (_moment is not { IsUncommitted: true, Commit.RepositoryId: var repositoryId } || ShownReview is not { } review || ClosedInList(repositoryId) is not { } closed
            || _view?.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId) is not { } repository)
            return;

        var before = closed.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var changed = review.Folders().Where(f => f.RepositoryId == repositoryId && f.IsClosed != before.Contains(f.Path)).ToList();
        if (changed.Count == 0)
            return;

        // A folder that is in one section only is closed there only: the keys are kept, and would close it later in the other one.
        var there = new[] { true, false }
            .SelectMany(isStagedSection => repository.Changes.Where(c => isStagedSection ? c.IsStaged : c.IsChanged)
                .SelectMany(c => GitChangesTreeBuilder.AncestorKeysOf(c.Path, repository.WorkspaceRepositoryId, isStagedSection)))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var folder in changed)
        {
            string[] keys = [NodeKeyOf(repository.WorkspaceRepositoryId, true, folder.Path), NodeKeyOf(repository.WorkspaceRepositoryId, false, folder.Path)];
            if (folder.IsClosed)
                _collapsedKeys.UnionWith(keys.Where(there.Contains));
            else
                _collapsedKeys.ExceptWith(keys);
        }

        RebuildRows();
        _ = PersistTreeStateAsync();
    }
}
