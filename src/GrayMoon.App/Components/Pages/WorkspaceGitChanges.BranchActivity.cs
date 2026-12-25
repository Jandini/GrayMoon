using GrayMoon.Application.Features;
using GrayMoon.App.Components.GitChanges;
using Microsoft.AspNetCore.Components.Web;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    // Explicit mode is independent of automatic clean/dirty changes.
    private bool? _branchActivityMode;
    private string _branchActivityFilter = "";
    private int _branchActivityRefresh;
    private BranchActivity? _branchActivityRef;
    private WorkspaceFeatureContextId? _branchActivityProjectionContext;

    private bool ShowBranchActivity => _view is not null && _selectedContextId is not null
        && _branchActivityProjectionContext == _selectedContextId
        && !IsOwnPageJobRunning && !IsShownContextPaused && (_branchActivityMode ?? ChangedRepositoryCount == 0);

    private void ToggleBranchActivity()
    {
        if (IsOwnPageJobRunning) return;
        _branchActivityMode = !ShowBranchActivity;
        if (_branchActivityMode == true)
        {
            CloseConfirmModal();
            CloseDefaultBranchWarningModal();
        }
    }

    private void KeepHistoricalActivityVisible() => _branchActivityMode = true;

    private void OnChangesHeaderFilter(string value)
    {
        if (ShowBranchActivity) _branchActivityFilter = value;
        else OnFilterChanged(value);
    }

    private Task OnActivityFilterCommandAsync(KeyboardEventArgs key) =>
        ShowBranchActivity && key.Key == "Enter" && _branchActivityRef is not null
            ? _branchActivityRef.NavigateMatchAsync(_branchActivityFilter, key.ShiftKey ? -1 : 1)
            : Task.CompletedTask;

    private void RefreshChangesAndActivity()
    {
        _branchActivityRefresh++;
        ManualRefreshAsync();
    }

    private void ResetBranchActivityMode()
    {
        _branchActivityMode = null;
        _branchActivityProjectionContext = null;
        _branchActivityFilter = "";
    }
}
