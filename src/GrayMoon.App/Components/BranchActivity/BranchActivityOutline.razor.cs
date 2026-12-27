using GrayMoon.App.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>
/// One list with the length of all rows. Only the rows in view and <see cref="MostReserve"/> before and after them are read and in the page; <c>virtual-scroll.js</c>
/// says what is in view. When rows come or go above that, the browser keeps what the person sees at its place, and here is counted along.
/// </summary>
public sealed partial class BranchActivityOutline(IJSRuntime js, ILogger<BranchActivityOutline> logger) : IDisposable
{
    internal const int MostRows = 200; // that the script gives in one answer
    private const int MostReserve = 40;
    private const int Jump = 10;
    private const int VisibleAtFirst = 40; // until the browser said how high the list is
    private const float RowHeight = FileTree.RowHeightPx;

    [Parameter, EditorRequired] public BranchActivityScript Script { get; set; } = null!;

    /// <summary><see cref="BranchActivityReport.OutlineVersion"/>: another text reads the rows again.</summary>
    [Parameter, EditorRequired] public string Version { get; set; } = "";

    /// <summary><see cref="BranchActivityReport.OutlineFollow"/>: another number goes there.</summary>
    [Parameter] public BranchActivityFollow? Follow { get; set; }

    /// <summary>Commits in place of the files. The switch is in the row above, beside that of the panel.</summary>
    [Parameter] public bool ShowsCommits { get; set; }

    /// <summary><see cref="BranchActivityReport.OutlineCommit"/>: another text is another tree, which begins at its first row.</summary>
    [Parameter] public string Commit { get; set; } = "";

    private bool IsOfCommit => Commit.Length > 0;

    /// <summary>The lists show only what this found; null without a search.</summary>
    [Parameter] public BranchActivitySearch? Search { get; set; }

    private string FilterText(BranchActivitySearch search) =>
        Total == 0 && _readText == search.Text ? IsOfCommit && !_showsCommits ? "Nothing matches in this commit." : "Nothing matches."
        : $"Only what matches: {(_showsCommits ? BranchActivityText.Count(search.Commits, "commit", "commits") : BranchActivityText.Count(search.Files, "file", "files"))}";

    private readonly string _id = "branch-activity-row-" + Guid.NewGuid().ToString("N");
    private BranchActivityPart<BranchActivityOutlineRow> _nodes = BranchActivityPart<BranchActivityOutlineRow>.Empty;
    private BranchActivityPart<BranchActivityCommit> _commits = BranchActivityPart<BranchActivityCommit>.Empty;
    private bool _showsCommits;
    private ElementReference _list;
    private DotNetObjectReference<BranchActivityOutline>? _self;
    private bool? _attached; // to the list of commits, or to that of the files
    private double _top; // how far the list is scrolled
    private double _height;
    private string? _jump; // read by virtual-scroll.js: another text scrolls there before the rows of the same render are drawn
    private int _jumps;
    private double? _jumpTo;
    private int _offset; // the first row that is in the page
    private int _active; // in the whole list, also when it is scrolled away; -1: following left it behind
    private (int RepositoryId, string Name)? _activeRow; // which one that is, when rows come or go above it
    private bool _isMoving; // the keyboard or a search goes to a row that is not read yet
    private int? _followed; // the number of the last goal
    private int? _goal; // the row of the whole list that is read now, and then has to come into view
    private int? _mustFollow;
    private bool _isTold;
    private bool _mustTell;
    private (bool Commits, int Offset, int Count, int Active) _wanted; // where the reading goes; what is shown changes only together with its rows
    private int _read;
    private string _text = ""; // of the search
    private string _said = ""; // to a screen reader, when the rows for another text or of the other list are there
    private string _commit = ""; // that the rows are read for
    private bool _isOtherTree; // no row of it is known yet
    private string? _readText; // the one that the rows are for, null while the other list is read
    private (bool Commits, double Top, int Active, (int, string)? ActiveRow)? _before; // where the list was before the search
    private string? _shownVersion;
    private bool _mustReveal;
    private bool _isDisposed;

    private int Total => _showsCommits ? _commits.Total : _nodes.Total;
    private int RowCount => _showsCommits ? _commits.Rows.Count : _nodes.Rows.Count;
    private string? ActiveId => IsHere(_active) ? RowId(_active) : null;
    private int First => (int)(_top / RowHeight);
    private int Visible => _height > 0 ? (int)Math.Ceiling(_height / RowHeight) + 1 : VisibleAtFirst;

    private int Reserve => Math.Clamp((MostRows - Visible) / 2, 0, MostReserve);

    /// <summary>The row is in the page.</summary>
    private bool IsHere(int row) => row >= _offset && row < _offset + RowCount;

    /// <summary>Where the map was before this list came is no news; it hears that the list is there, and says where to go.</summary>
    protected override void OnInitialized() => (_followed, _commit) = (Follow?.Number, Commit);

    protected override async Task OnParametersSetAsync()
    {
        var goal = Follow is { } follow && follow.Number != _followed && follow.IsCommits == ShowsCommits ? follow : null;
        if (_shownVersion == Version && _wanted.Commits == ShowsCommits && goal is null)
            return;
        _shownVersion = Version;
        var text = Search?.Text ?? "";
        var isOtherText = text != _text;
        if (_text.Length == 0 && isOtherText)
            _before = (_wanted.Commits, _top, _wanted.Active, _activeRow);
        _text = text;
        var isOtherCommit = _commit != Commit;
        _commit = Commit;
        if (isOtherCommit && !ShowsCommits)
            _before = null; // the place in the tree of another commit
        if (isOtherText || _wanted.Commits != ShowsCommits)
            _said = "";
        if (_wanted.Commits != ShowsCommits)
        {
            _wanted = (ShowsCommits, 0, Visible + 2 * Reserve, 0);
            _top = 0; // another list in the page
            _activeRow = null;
            _goal = _mustFollow = null;
            _isTold = false;
            _readText = null;
        }

        if (isOtherText)
        {
            // Another list: from its start, and after the search from where it was before.
            var back = text.Length == 0 && _before is { } before && before.Commits == ShowsCommits ? _before : null;
            _wanted = (ShowsCommits, back is null ? 0 : OffsetFor((int)(back.Value.Top / RowHeight)), Visible + 2 * Reserve, back?.Active ?? 0);
            _jumpTo = back?.Top;
            _activeRow = back?.ActiveRow;
            _isMoving = back is null;
            _goal = null;
            if (text.Length == 0)
                _before = null;
        }

        if (goal is not null)
        {
            _followed = goal.Number;
            _goal = goal.Row;
            _jumpTo = null;
            GoToWindowOf(goal.Row);
            // The keyboard goes on from what the person chose, and not from where it was. The work takes it nowhere, also when a selection is still being read.
            _isMoving = goal.IsSelection;
            if (goal.IsSelection)
                _wanted = _wanted with { Active = goal.Row };
        }

        // Another tree begins at its first row, also under a hand. Only what the person selected, or a tree that is not of one commit, has a goal further down.
        if (isOtherCommit && !ShowsCommits)
        {
            _isOtherTree = true;
            if (goal is null or { IsSelection: false, Row: 0 })
            {
                _wanted = (false, 0, Visible + 2 * Reserve, _wanted.Active);
                _goal = _mustFollow = null;
                _isMoving = false;
                _jumpTo = 0;
            }
        }

        if (_wanted.Count == 0)
            _wanted = _wanted with { Count = Visible + 2 * Reserve };
        await ReadAsync();
        _mustReveal |= isOtherText && goal is null && text.Length > 0;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_attached != _showsCommits)
        {
            _attached = _showsCommits;
            await AttachAsync();
        }

        if (_mustTell)
        {
            _mustTell = false;
            await Script.RunAsync("outlineShown");
        }

        if (_mustFollow is { } row)
        {
            _mustFollow = null;
            if (IsHere(row))
                await Script.RunAsync("revealFollowed", RowId(row));
        }

        if (!_mustReveal)
            return;
        _mustReveal = false;
        await Script.RunAsync("reveal", RowId(_active));
    }

    private async Task AttachAsync()
    {
        try
        {
            _self ??= DotNetObjectReference.Create(this);
            await js.InvokeVoidAsync("grayMoonVirtualScroll.attach", _list, _self, 0, _top);
        }
        catch (Exception ex) when (BranchActivityScript.IsGone(ex))
        {
            logger.LogDebug(ex, "Branch Activity: the browser went away while the outline started");
        }
    }

    /// <summary>The person scrolled, or the list has another height.</summary>
    [JSInvokable]
    public async Task OnVirtualScroll(double top, double height)
    {
        if (_isDisposed)
            return;
        _height = height;
        // It is on the way to a row, and where that is will be known with the rows.
        if (_isMoving || _goal is not null || _jumpTo is not null)
            return;
        _top = top;
        var (offset, end) = _wanted.Offset == _offset ? (_offset, _offset + RowCount) : (_wanted.Offset, _wanted.Offset + _wanted.Count);
        // Half of the reserve is left when the next rows are read, so the list does not wait for them.
        if ((offset == 0 || First - Reserve / 2 >= offset) && (end >= Total || First + Visible + Reserve / 2 <= end))
            return;
        _wanted = _wanted with { Offset = OffsetFor(First), Count = Visible + 2 * Reserve };
        await ReadAsync();
        StateHasChanged();
    }

    private int OffsetFor(int first) => Math.Max(0, first - Reserve);

    /// <summary>The rows to read are those around this one.</summary>
    private void GoToWindowOf(int row) => _wanted = _wanted with { Offset = OffsetFor(row - Visible / 2), Count = Visible + 2 * Reserve };

    /// <summary>Marks a row of the list, after it was read when it is not in the page.</summary>
    private Task GoToAsync(int row)
    {
        row = Math.Clamp(row, 0, Math.Max(0, Total - 1));
        var isReading = row < _wanted.Offset || row >= _wanted.Offset + _wanted.Count;
        if (isReading)
            GoToWindowOf(row);
        _wanted = _wanted with { Active = row };
        if (isReading)
        {
            _isMoving = true;
            return ReadAsync();
        }

        if (_wanted.Offset == _offset && IsHere(row))
            SetActive(row);
        else
            _isMoving = true; // with the rows that are being read
        return Task.CompletedTask;
    }

    private async Task ReadAsync()
    {
        var (read, text, moved) = (++_read, _text, 0);
        while (true)
        {
            var (commits, offset, count, _) = _wanted;
            var nodes = commits ? _nodes : await Script.OutlineAsync(offset, count);
            var list = commits ? await Script.CommitsAsync(offset, count) : _commits;
            if (read != _read || _isDisposed)
                return; // Something newer is on its way.
            var total = commits ? list.Total : nodes.Total;
            if (offset > 0 && offset + count > total && Math.Max(0, total - count) is var last && last < offset)
            {
                _wanted = _wanted with { Offset = last }; // the list is shorter than where it was, or its end has the room for more
                continue;
            }

            var isStaying = commits == _showsCommits && !_isMoving && _goal is null && _jumpTo is null;
            // How far the rows in view went down in the list, or up; null when none of them was read.
            var shift = commits == _showsCommits ? ShiftOf(i => commits ? (list.Rows[i].RepositoryId, list.Rows[i].Sha) : (nodes.Rows[i].RepositoryId, nodes.Rows[i].Path), offset, commits ? list.Rows.Count : nodes.Rows.Count) : null;
            if (isStaying && moved == 0 && shift is null && _top > 0 && RowCount > 0 && total != Total && total > 0)
            {
                // More came above than the reserve has rows.
                moved = total - Total;
                _wanted = _wanted with { Offset = Math.Clamp(offset + moved, 0, total - 1) };
                continue;
            }

            if (isStaying && moved != 0 && shift is null)
                _jumpTo = _top + moved * RowHeight; // all of what was in view is gone: what is there now
            (_showsCommits, _offset, _nodes, _commits) = (commits, offset, nodes, list);
            _top = Math.Clamp(_top > 0 ? _top + (shift ?? 0) * RowHeight : 0, 0, MostTop);
            if (_jumpTo is { } top)
                JumpTo(top);
            else if ((_goal ?? (_isMoving ? _wanted.Active : null)) is { } goal && (shift is null || !IsHere(First) || !IsHere(Math.Min(First + Visible, Total) - 1)))
                JumpTo(goal * RowHeight - _height / 3); // too far to scroll there through rows that are in the page
            _jumpTo = null;
            // When following left the row of the keyboard behind, nothing takes its place, and a screen reader says nothing.
            var known = _isMoving || _activeRow is not { } row ? -1 : IndexOf(row);
            // In another tree the same number is another file.
            var isLeftBehind = known < 0 && !_isMoving && (_goal is not null || _active < 0 || _isOtherTree);
            SetActive(known >= 0 ? known : isLeftBehind ? -1 : Math.Clamp(_wanted.Active + (_isMoving ? 0 : shift ?? 0), 0, Math.Max(0, total - 1)));
            _wanted = _wanted with { Active = _active };
            _isMoving = _isOtherTree = false;
            _mustFollow = _goal ?? _mustFollow;
            _goal = null;
            _readText = text;
            if (_said.Length == 0 && Search is { } search)
                _said = FilterText(search);
            _mustTell |= !_isTold;
            _isTold = true;
            return;
        }
    }

    private double MostTop => Math.Max(0, Total * RowHeight - _height);

    private void JumpTo(double top)
    {
        _top = Math.Round(Math.Clamp(top, 0, MostTop));
        _jump = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{++_jumps}:{_top}");
    }

    private int? ShiftOf(Func<int, (int, string)> rowAt, int offset, int count)
    {
        var rows = new Dictionary<(int, string), int>();
        for (var i = 0; i < count; i++)
            rows[rowAt(i)] = offset + i;
        for (var i = Math.Max(First, _offset); i < First + Visible && IsHere(i); i++)
        {
            if (rows.TryGetValue(RowAt(i), out var now))
                return now - i;
        }

        return null;
    }

    private (int RepositoryId, string Name) RowAt(int row) => _showsCommits
        ? (_commits.Rows[row - _offset].RepositoryId, _commits.Rows[row - _offset].Sha)
        : (_nodes.Rows[row - _offset].RepositoryId, _nodes.Rows[row - _offset].Path);

    private int IndexOf((int RepositoryId, string Name) row)
    {
        for (var i = _offset; IsHere(i); i++)
        {
            if (RowAt(i) == row)
                return i;
        }

        return -1;
    }

    private void SetActive(int index)
    {
        _active = index;
        if (IsHere(index))
            _activeRow = RowAt(index);
    }

    /// <summary>What the shown commit changed first among the rows that are in the page, or the first row in view.</summary>
    private int CurrentRow()
    {
        for (var i = 0; i < RowCount; i++)
        {
            if (_showsCommits ? _commits.Rows[i].IsCurrent : _nodes.Rows[i].IsCurrent)
                return _offset + i;
        }

        return First;
    }

    internal async Task OnKeyAsync(KeyboardEventArgs e)
    {
        if (RowCount == 0 || e.CtrlKey || e.AltKey || e.MetaKey)
            return;
        if (_wanted.Active < 0 && e.Key is not ("Home" or "End"))
        {
            // Following went on without the keyboard. Its first key marks where the list is.
            if (e.Key is "ArrowDown" or "ArrowUp" or "ArrowLeft" or "ArrowRight" or "PageDown" or "PageUp" or "Enter" or " ")
                await MoveAsync(CurrentRow());
            return;
        }

        switch (e.Key)
        {
            case "ArrowDown": await MoveAsync(_wanted.Active + 1); break;
            case "ArrowUp": await MoveAsync(_wanted.Active - 1); break;
            case "PageDown": await MoveAsync(_wanted.Active + Jump); break;
            case "PageUp": await MoveAsync(_wanted.Active - Jump); break;
            case "Home": await MoveAsync(0); break;
            case "End": await MoveAsync(Total - 1); break;
            // The rest is done to a row. After following left the marked one behind there is none until Home or End was read, and one that was scrolled away comes back first.
            case "Enter" or " " or "ArrowRight" or "ArrowLeft" when _active >= 0 && !IsHere(_active) && _wanted.Active == _active:
                await MoveAsync(_active);
                if (IsHere(_active))
                    await ActOnAsync(e.Key);
                break;
            case var key when IsHere(_active): await ActOnAsync(key); break;
        }
    }

    private Task ActOnAsync(string key) => key switch
    {
        "Enter" or " " => ActAsync(_active),
        "ArrowRight" when !_showsCommits => OpenOrEnterAsync(),
        "ArrowLeft" when !_showsCommits => CloseOrLeaveAsync(),
        _ => Task.CompletedTask,
    };

    private async Task MoveAsync(int row)
    {
        await GoToAsync(row);
        _mustReveal = true;
    }

    private async Task OpenOrEnterAsync()
    {
        if (NodeAt(_active) is not { CanExpand: true } node)
            return;
        if (node.IsExpanded)
            await MoveAsync(_active + 1);
        else
            await ToggleAsync(_active);
    }

    private async Task CloseOrLeaveAsync()
    {
        var node = NodeAt(_active);
        if (node is { CanExpand: true, IsExpanded: true })
        {
            await ToggleAsync(_active);
            return;
        }

        // The folder can be far above, with more files than the page has. Whatever comes while its rows are read has the last word: the rows can have moved.
        var (read, active) = (_read, _wanted.Active);
        for (var (end, rows, offset) = (_active, _nodes.Rows, _offset); node.Depth > 0;)
        {
            for (var i = end - 1; i >= offset; i--)
            {
                if (rows[i - offset].Depth >= node.Depth)
                    continue;
                await MoveAsync(i);
                return;
            }

            if (offset == 0)
                return;
            (end, offset) = (offset, Math.Max(0, offset - MostRows));
            rows = (await Script.OutlineAsync(offset, end - offset)).Rows;
            if (_isDisposed || read != _read || active != _wanted.Active || rows.Count < end - offset)
                return;
        }
    }

    private BranchActivityOutlineRow NodeAt(int row) => _nodes.Rows[row - _offset];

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
        var node = NodeAt(index);
        return node.CanExpand ? Script.RunAsync("toggleOutline", node.RepositoryId, node.Path) : Task.CompletedTask;
    }

    private Task ActAsync(int index)
    {
        Mark(index);
        return _showsCommits
            ? Script.RunAsync("goTo", _commits.Rows[index - _offset].RepositoryId, _commits.Rows[index - _offset].Sha)
            : Script.RunAsync("visit", NodeAt(index).RepositoryId, NodeAt(index).Path);
    }

    private string RowId(int row) => $"{_id}-{row}";

    public void Dispose()
    {
        _isDisposed = true;
        _self?.Dispose();
    }

    private static string? Expanded(BranchActivityOutlineRow node) => node.CanExpand ? node.IsExpanded ? "true" : "false" : null;

    private static string Icon(BranchActivityNodeKind kind) => kind switch
    {
        BranchActivityNodeKind.Repository => "bi-git",
        BranchActivityNodeKind.File => "bi-file-earmark",
        _ => "bi-folder",
    };

    /// <summary>An open folder shows below it what it has. The numbers of a repository are about all of it and stay.</summary>
    private static bool HasNumbers(BranchActivityOutlineRow node) => node is not { Kind: BranchActivityNodeKind.Folder, IsExpanded: true };

    /// <summary>What a repository or a folder has at the right, where a file has its letter.</summary>
    private static string Detail(BranchActivityOutlineRow node) =>
        node is { Kind: BranchActivityNodeKind.Repository, State: { } state } && state != "Ready" ? BranchActivityText.State(state)
        : node.Uncommitted is { Count: 0 } ? "Status unknown"
        : node.Uncommitted is { NotListed: > 0 and var left } ? $"{left.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} not listed"
        : node.TouchedCount > 0 && HasNumbers(node) ? BranchActivityText.Count(node.TouchedCount, "file", "files")
        : "";
}
