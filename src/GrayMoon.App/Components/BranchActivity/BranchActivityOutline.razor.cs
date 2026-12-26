using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace GrayMoon.App.Components.BranchActivity;

public sealed partial class BranchActivityOutline
{
    internal const int PageSize = 100;
    private const int Jump = 10;

    [Parameter, EditorRequired] public BranchActivityScript Script { get; set; } = null!;

    /// <summary><see cref="BranchActivityReport.OutlineVersion"/>: another text reads the rows again.</summary>
    [Parameter, EditorRequired] public string Version { get; set; } = "";

    /// <summary><see cref="BranchActivityReport.OutlineFollow"/>: another number goes there.</summary>
    [Parameter] public BranchActivityFollow? Follow { get; set; }

    /// <summary>Commits in place of the files. The switch is in the row above, beside that of the panel.</summary>
    [Parameter] public bool ShowsCommits { get; set; }

    private readonly string _id = "branch-activity-row-" + Guid.NewGuid().ToString("N");
    private BranchActivityPart<BranchActivityOutlineRow> _nodes = BranchActivityPart<BranchActivityOutlineRow>.Empty;
    private BranchActivityPart<BranchActivityCommit> _commits = BranchActivityPart<BranchActivityCommit>.Empty;
    private bool _showsCommits;
    private int _offset;
    private int _active; // -1: the row of the keyboard is not among these
    private (int RepositoryId, string Name)? _activeRow; // which one that is, when rows come or go above it
    private bool _isMoving; // the keyboard or a button goes to a row that is not read yet
    private int? _followed; // the number of the last goal
    private int? _goal; // the row of the whole list that is read now, and then has to come into view
    private int? _mustFollow;
    private bool _isTold;
    private bool _mustTell;
    private (bool Commits, int Offset, int Active) _wanted; // where the reading goes; what is shown changes only together with its rows
    private int _read;
    private string? _shownVersion;
    private bool _mustReveal;

    private int Total => _showsCommits ? _commits.Total : _nodes.Total;
    private int RowCount => _showsCommits ? _commits.Rows.Count : _nodes.Rows.Count;
    private string? ActiveId => RowCount > 0 && _active >= 0 ? RowId(_active) : null;

    /// <summary>Where the map was before this list came is no news; it hears that the list is there, and says where to go.</summary>
    protected override void OnInitialized() => _followed = Follow?.Number;

    protected override async Task OnParametersSetAsync()
    {
        var goal = Follow is { } follow && follow.Number != _followed && follow.IsCommits == ShowsCommits ? follow : null;
        if (_shownVersion == Version && _wanted.Commits == ShowsCommits && goal is null)
            return;
        _shownVersion = Version;
        if (_wanted.Commits != ShowsCommits)
        {
            _wanted = (ShowsCommits, 0, 0);
            _activeRow = null;
            _goal = _mustFollow = null;
            _isTold = false;
        }

        if (goal is not null)
        {
            _followed = goal.Number;
            _goal = goal.Row;
            _wanted = _wanted with { Offset = goal.Row / PageSize * PageSize };
        }

        await ReadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_mustTell)
        {
            _mustTell = false;
            await Script.RunAsync("outlineShown");
        }

        if (_mustFollow is { } row)
        {
            _mustFollow = null;
            if (row >= _offset && row < _offset + RowCount)
                await Script.RunAsync("revealFollowed", RowId(row - _offset));
        }

        if (!_mustReveal)
            return;
        _mustReveal = false;
        await Script.RunAsync("reveal", RowId(_active));
    }

    /// <summary>Marks a row of the list, on another page after that was read.</summary>
    private Task GoToAsync(int row)
    {
        row = Math.Clamp(row, 0, Math.Max(0, Total - 1));
        var offset = row / PageSize * PageSize;
        var isReading = offset != _wanted.Offset;
        _wanted = _wanted with { Offset = offset, Active = row - offset };
        if (isReading)
        {
            _isMoving = true;
            return ReadAsync();
        }

        if (offset == _offset)
            SetActive(Math.Min(row - offset, Math.Max(0, RowCount - 1)));
        return Task.CompletedTask;
    }

    private async Task ReadAsync()
    {
        var read = ++_read;
        while (true)
        {
            var (commits, offset, _) = _wanted;
            var nodes = commits ? _nodes : await Script.OutlineAsync(offset, PageSize);
            var list = commits ? await Script.CommitsAsync(offset, PageSize) : _commits;
            if (read != _read)
                return; // Something newer is on its way.
            var (count, total) = commits ? (list.Rows.Count, list.Total) : (nodes.Rows.Count, nodes.Total);
            if (count == 0 && total > 0 && offset > 0)
            {
                _wanted = _wanted with { Offset = (total - 1) / PageSize * PageSize }; // the list became shorter than where it was
                continue;
            }

            (_showsCommits, _offset, _nodes, _commits) = (commits, offset, nodes, list);
            // When following left the row of the keyboard behind, nothing takes its place, and a screen reader says nothing.
            var known = _isMoving || _activeRow is not { } row ? -1 : IndexOf(row);
            var isLeftBehind = known < 0 && !_isMoving && (_goal is not null || _active < 0);
            SetActive(known >= 0 ? known : isLeftBehind ? -1 : Math.Clamp(_wanted.Active, 0, Math.Max(0, count - 1)));
            _wanted = _wanted with { Active = _active };
            _isMoving = false;
            _mustFollow = _goal ?? _mustFollow;
            _goal = null;
            _mustTell |= !_isTold;
            _isTold = true;
            return;
        }
    }

    private (int RepositoryId, string Name) RowAt(int index) => _showsCommits
        ? (_commits.Rows[index].RepositoryId, _commits.Rows[index].Sha)
        : (_nodes.Rows[index].RepositoryId, _nodes.Rows[index].Path);

    private int IndexOf((int RepositoryId, string Name) row)
    {
        for (var i = 0; i < RowCount; i++)
        {
            if (RowAt(i) == row)
                return i;
        }

        return -1;
    }

    private void SetActive(int index)
    {
        _active = index;
        if (index >= 0 && index < RowCount)
            _activeRow = RowAt(index);
    }

    /// <summary>What the shown commit changed first on this page, or the first row.</summary>
    private int CurrentRow()
    {
        for (var i = 0; i < RowCount; i++)
        {
            if (_showsCommits ? _commits.Rows[i].IsCurrent : _nodes.Rows[i].IsCurrent)
                return i;
        }

        return 0;
    }

    internal async Task OnKeyAsync(KeyboardEventArgs e)
    {
        if (RowCount == 0 || e.CtrlKey || e.AltKey || e.MetaKey)
            return;
        if (_wanted.Active < 0 && e.Key is not ("Home" or "End"))
        {
            // Following went on without the keyboard. Its first key marks where the list is.
            if (e.Key is "ArrowDown" or "ArrowUp" or "ArrowLeft" or "ArrowRight" or "PageDown" or "PageUp" or "Enter" or " ")
                await MoveAsync(_offset + CurrentRow());
            return;
        }

        switch (e.Key)
        {
            case "ArrowDown": await MoveAsync(_wanted.Offset + _wanted.Active + 1); break;
            case "ArrowUp": await MoveAsync(_wanted.Offset + _wanted.Active - 1); break;
            case "PageDown": await MoveAsync(_wanted.Offset + _wanted.Active + Jump); break;
            case "PageUp": await MoveAsync(_wanted.Offset + _wanted.Active - Jump); break;
            case "Home": await MoveAsync(0); break;
            case "End": await MoveAsync(Total - 1); break;
            case "Enter" or " ": await ActAsync(_active); break;
            case "ArrowRight" when !_showsCommits: await OpenOrEnterAsync(); break;
            case "ArrowLeft" when !_showsCommits: await CloseOrLeaveAsync(); break;
        }
    }

    private async Task MoveAsync(int row)
    {
        await GoToAsync(row);
        _mustReveal = true;
    }

    private async Task OpenOrEnterAsync()
    {
        if (_nodes.Rows[_active] is not { CanExpand: true } node)
            return;
        if (node.IsExpanded)
            await MoveAsync(_offset + _active + 1);
        else
            await ToggleAsync(_active);
    }

    private async Task CloseOrLeaveAsync()
    {
        var node = _nodes.Rows[_active];
        if (node is { CanExpand: true, IsExpanded: true })
        {
            await ToggleAsync(_active);
            return;
        }

        for (var i = _active - 1; i >= 0; i--)
        {
            if (_nodes.Rows[i].Depth >= node.Depth)
                continue;
            await MoveAsync(_offset + i);
            return;
        }
    }

    // The script reports another version for each of these, and that reads the rows again.

    private void Mark(int index)
    {
        SetActive(index);
        if (_wanted.Offset == _offset)
            _wanted = _wanted with { Active = index };
    }

    private Task ToggleAsync(int index)
    {
        Mark(index);
        var node = _nodes.Rows[index];
        return node.CanExpand ? Script.RunAsync("toggleOutline", node.RepositoryId, node.Path) : Task.CompletedTask;
    }

    private Task ActAsync(int index)
    {
        Mark(index);
        return _showsCommits
            ? Script.RunAsync("goTo", _commits.Rows[index].RepositoryId, _commits.Rows[index].Sha)
            : Script.RunAsync("visit", _nodes.Rows[index].RepositoryId, _nodes.Rows[index].Path);
    }

    private string RowId(int index) => $"{_id}-{index}";

    private static string? Expanded(BranchActivityOutlineRow node) => node.CanExpand ? node.IsExpanded ? "true" : "false" : null;

    private static string Indent(int depth) => (0.25 + Math.Min(depth, 12) * 0.9).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Icon(BranchActivityNodeKind kind) => kind switch
    {
        BranchActivityNodeKind.Repository => "bi-folder",
        BranchActivityNodeKind.File => "bi-file-earmark",
        _ => "bi-folder",
    };

    /// <summary>What a repository or a folder has at the right, where a file has its letter.</summary>
    private static string Detail(BranchActivityOutlineRow node) =>
        node is { Kind: BranchActivityNodeKind.Repository, State: { } state } && state != "Ready" ? BranchActivityText.State(state)
        : node.TouchedCount > 0 ? BranchActivityText.Count(node.TouchedCount, "file", "files")
        : "";
}
