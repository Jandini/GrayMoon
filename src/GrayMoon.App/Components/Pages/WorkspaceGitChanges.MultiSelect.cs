using GrayMoon.App.Services.GitChanges;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    private readonly HashSet<string> _multiSelectedKeys = [];
    private string? _multiSelectAnchorKey;

    private bool IsMultiSelected(GitChangesTreeRow row) => _multiSelectedKeys.Contains(row.Key);

    private void ClearMultiSelection()
    {
        _multiSelectedKeys.Clear();
        _multiSelectAnchorKey = null;
    }

    private void StageSelectedAsync() => StageFiles(SelectedRows, unstage: false);

    private void UnstageSelectedAsync() => StageFiles(SelectedRows, unstage: true);

    private IEnumerable<GitChangesTreeRow> SelectedRows => _rows.Where(r => r.Kind == GitChangesTreeRowKind.File && _multiSelectedKeys.Contains(r.Key));
}
