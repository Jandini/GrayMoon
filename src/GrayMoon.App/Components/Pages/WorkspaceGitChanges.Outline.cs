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
    /// <summary>The row that the person pressed in the outline last. The map knows neither its section nor a file that has no place there.</summary>
    private GitChangesTreeRow? _outlineRow;

    private bool _isOutlineRowOnMap;

    /// <summary>What filters the tree: the search of the list, or that of the map while the map is there.</summary>
    private string TreeFilter => _mode.View == ChangesPageView.Working ? _filterQuery : _activitySearch;

    /// <summary>The file that the outline shows as selected: that of the map, or a pressed one that has no place there.</summary>
    private WorkingChangesFile? OutlineFileOf(BranchActivitySelection? selected)
    {
        if (selected is null)
            return _outlineRow is { FilePath: { } path } pressed && !_isOutlineRowOnMap ? new(pressed.WorkspaceRepositoryId, path) : null;
        return selected.Kind == BranchActivityNodeKind.File ? WorkingFileOf(selected.RepositoryId, selected.Path) : null;
    }

    private WorkingChangesFile? WorkingFileOf(int? repositoryId, string? path) =>
        path is not null && _view?.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId) is { } repository ? new(repository.WorkspaceRepositoryId, path) : null;

    private async Task SelectOnMapAsync(GitChangesTreeRow row)
    {
        if (!IsTreeOfShownContext || OpenMap is not { } map || row.FilePath is not { } path
            || _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == row.WorkspaceRepositoryId) is not { } repository)
            return;

        (_outlineRow, _isOutlineRowOnMap) = (row, true);
        var isOnMap = await map.SelectFileAsync(repository.RepositoryId, path);
        if (_disposed || !ReferenceEquals(_outlineRow, row) || isOnMap)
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

    /// <summary>"Changes" beside the map: the list of the working changes, with the file that is selected and its diff. Without one it is as the person left it.</summary>
    private async Task ShowChangesAsync(BranchActivityWorkingFile selected)
    {
        if (!IsActivityShown)
            return;

        var file = !IsTreeOfShownContext ? null
            : WorkingFileOf(selected.RepositoryId, selected.Path)
              ?? (_outlineRow is { FilePath: { } path } pressed && !_isOutlineRowOnMap ? new WorkingChangesFile(pressed.WorkspaceRepositoryId, path) : null);
        var isStaged = _outlineRow is { IsStagedSection: true } row && row.WorkspaceRepositoryId == file?.WorkspaceRepositoryId && row.FilePath == file.Path;
        if (file is not null)
            _isRestoreOwed = false; // this file is what the person wants to see, and not the one of before
        var remembering = ToggleModeAsync();
        StateHasChanged(); // the viewers of the list have to be there before the diff
        if (file is not null)
            await ShowWorkingFileAsync(new(file.WorkspaceRepositoryId, file.Path, isStaged));
        await remembering;
        // The button that was pressed is gone. This one stays, and leads back.
        if (!_disposed)
            await FocusAsync(GitChangesModeToggle.ButtonId);
    }

    /// <summary>As a click on the file in the tree, whose folders are opened first. A file that was committed or undone meanwhile is not there any more.</summary>
    private async Task ShowWorkingFileAsync(MarkdownPreviewLocation location)
    {
        try
        {
            var contextId = RequireSelectedContextId();
            var before = _selectedRow?.Key;
            if (await FindChangeSectionAsync(location) is not { } isStagedSection || IsSuperseded())
                return;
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
}
