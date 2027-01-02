using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.GitChanges;

/// <summary>
/// The rows of the one tree of files. The files of the repositories come one after the other, also above what the person looks at. The rows in view stay where they are
/// then: the rows, the empty place for those above, and the place of the list change in one render, which <c>virtual-scroll.js</c> does before the browser draws.
/// <c>Virtualize</c> cannot do that, it asks the browser first and shows an empty list meanwhile.
/// </summary>
public sealed partial class HistoricalChangesRows : IDisposable
{
    private const int Reserve = 40; // rows before and after those in view
    private const int VisibleAtFirst = 40; // until the browser said how high the list is
    private const float RowHeight = FileTree.RowHeightPx;

    [Inject] private IJSRuntime Js { get; set; } = null!;
    [Inject] private ILogger<HistoricalChangesRows> Logger { get; set; } = null!;

    [Parameter, EditorRequired] public IReadOnlyList<GitChangesTreeRow> Rows { get; set; } = [];
    [Parameter, EditorRequired] public RenderFragment<GitChangesTreeRow> RowContent { get; set; } = null!;
    [Parameter] public string? EmptyMessage { get; set; }
    [Parameter] public string? SelectedKey { get; set; }

    /// <summary><see cref="GitChangesTree.Arrivals"/></summary>
    [Parameter] public int Arrivals { get; set; }

    /// <summary><see cref="GitChangesTree.Reveal"/></summary>
    [Parameter] public GitChangesTreeReveal Reveal { get; set; }

    /// <summary><see cref="GitChangesTree.StaysAtStart"/></summary>
    [Parameter] public bool StaysAtStart { get; set; }

    private ElementReference _list;
    private DotNetObjectReference<HistoricalChangesRows>? _self;
    private IReadOnlyList<GitChangesTreeRow> _rows = [];
    private int _arrivals;
    private int _reveal;
    private double _top; // how far the list is scrolled
    private double _height;
    private double _shift; // how far rows in view went down since the list is there
    private double _room; // below the last row, so that the list can be scrolled as far as the rows in view need it
    private int _first; // the first row that is in the page
    private int _end; // after the last one that was drawn
    private string? _shownRow; // read by virtual-scroll.js, as _shift
    private string? _shownKey;
    private int _shows;
    private bool _isShowing; // the browser did not say yet where the shown row is
    private bool _isMovedByHand;
    private bool _isHeldAtStart; // see GitChangesTreeReveal.IsStart
    private bool _hasFocus; // it had it, for example on "Try again"
    private bool _isDisposed;

    private double Height => _height > 0 ? _height : VisibleAtFirst * RowHeight;
    private int Visible => (int)Math.Ceiling(Height / RowHeight) + 1;
    private int FirstInView => (int)(_top / RowHeight);
    private int End => Math.Min(Rows.Count, _first + Visible + 2 * Reserve);
    private double MostTop => Math.Max(0, Rows.Count * RowHeight + _room - Height);

    protected override void OnParametersSet()
    {
        if (!ReferenceEquals(Rows, _rows))
        {
            var before = _rows;
            _rows = Rows;
            if (Arrivals != _arrivals)
                KeepPlace(before);
            else
                _room = 0;
            // The browser goes there once, for the number, and maybe only later: when the list is shown, or when the script begins.
            if (IndexOf(Rows, _shownKey) is >= 0 and var shown)
                NameShownRow(shown);
            _top = Math.Min(_top, MostTop);
            MoveWindow();
        }

        _arrivals = Arrivals;
        if (Reveal.Number == _reveal)
            return;
        _reveal = Reveal.Number;
        if (Reveal.IsStart)
        {
            (_isHeldAtStart, _isMovedByHand) = (true, false);
            Show(0);
            return;
        }

        _isHeldAtStart &= !Reveal.IsAsked;
        if (Reveal.IsAsked || !_isMovedByHand && !_isHeldAtStart)
            Show(IndexOf(Rows, SelectedKey));
    }

    private void KeepPlace(IReadOnlyList<GitChangesTreeRow> before)
    {
        // Empty below the last row. A list that gets shorter gets no more of it: it would be behind its own end, where there are no rows.
        var empty = Math.Max(0, _top + Height - before.Count * RowHeight);
        _room = 0;
        if (_top == 0 && !_isMovedByHand && (_isHeldAtStart || StaysAtStart && !_hasFocus))
            return;
        var (first, last) = (FirstInView, Math.Min(before.Count, (int)Math.Ceiling((_top + Height) / RowHeight)) - 1);
        if (first > last)
            return;
        // The selected file; else what has files, because the row of a repository says only that it is being read; else what is at the top.
        var kept = IndexOf(before, SelectedKey);
        for (var i = first; i <= last && (kept < first || kept > last); i++)
        {
            if (before[i].Kind is GitChangesTreeRowKind.Folder or GitChangesTreeRowKind.File)
                kept = i;
        }

        if (kept < first || kept > last)
            kept = first;
        var now = IndexOf(Rows, before[kept].Key);
        if (now < 0 && NeighbourOf(kept, before, first, last) is { } neighbour)
            (kept, now) = neighbour;
        if (now < 0)
            return;
        var moved = Math.Max((now - kept) * RowHeight, -_top);
        _top += moved;
        _shift += moved;
        _first = Math.Max(0, _first + now - kept);
        if (_top > 0 && kept >= first && kept <= last)
            _room = Math.Clamp(_top + Height - Rows.Count * RowHeight, 0, empty);
    }

    /// <summary>The row to keep is gone. Another one that is in view stays; when all of them are gone, the one before them, and then the one after them.</summary>
    private (int Before, int Now)? NeighbourOf(int gone, IReadOnlyList<GitChangesTreeRow> before, int first, int last)
    {
        var places = new Dictionary<string, int>(Rows.Count);
        for (var i = 0; i < Rows.Count; i++)
            places.TryAdd(Rows[i].Key, i);
        return Find(gone + 1, last, 1) ?? Find(gone - 1, first, -1) ?? Find(first - 1, 0, -1) ?? Find(last + 1, before.Count - 1, 1);

        (int, int)? Find(int from, int to, int step)
        {
            for (var i = from; step > 0 ? i <= to : i >= to; i += step)
            {
                if (places.TryGetValue(before[i].Key, out var now))
                    return (i, now);
            }

            return null;
        }
    }

    private void Show(int row)
    {
        var top = row * RowHeight;
        if (row < 0 || row >= Rows.Count || (_height > 0 && top >= _top && top + RowHeight <= _top + _height))
            return;
        _shows++;
        _shownKey = Rows[row].Key;
        NameShownRow(row);
        _isShowing = true;
        _top = Math.Clamp(top - (Height - RowHeight) / 2, 0, MostTop);
        MoveWindow();
    }

    private void NameShownRow(int row) => _shownRow = $"{_shows}:{FileTree.Px(row * RowHeight)}:{FileTree.Px(RowHeight)}";

    /// <summary>
    /// Side by side in one part, so that the keys count among them: a row that has another place stays the same element, and keeps the focus.
    /// </summary>
    private RenderFragment RowsInPage => builder =>
    {
        _end = End;
        for (var i = _first; i < _end; i++)
            RowContent(Rows[i])(builder);
    };

    /// <summary>Half of the reserve is left when other rows come into the page, so the list does not wait for them.</summary>
    private bool MoveWindow()
    {
        if (_first <= Math.Max(0, FirstInView - Reserve / 2) && End >= Math.Min(Rows.Count, FirstInView + Visible + Reserve / 2))
            return false;
        _first = Math.Max(0, FirstInView - Reserve);
        return true;
    }

    /// <summary>The person is in the list, also with the keyboard.</summary>
    internal void OnFocusIn() => _hasFocus = true;

    /// <summary>The person scrolled, or the list was scrolled to a row.</summary>
    /// <param name="shifted">What the browser knew of <see cref="_shift"/>. Rows that came since then are not in <paramref name="top"/>.</param>
    [JSInvokable]
    public void OnVirtualScroll(double top, double height, double shifted)
    {
        if (_isDisposed)
            return;
        top += _shift - shifted;
        // A browser with a zoom has no whole pixels.
        // A list that gets higher ends earlier, and the browser goes back to that place.
        var most = Math.Max(0, Rows.Count * RowHeight + _room - height);
        // It can be said before the browser had a shorter list.
        top = Math.Min(top, most);
        _isMovedByHand |= !_isShowing && Math.Abs(top - Math.Min(_top, most)) > 1.5;
        (_top, _height, _isShowing) = (top, height, false);
        var room = Math.Min(_room, Math.Max(0, _top + _height - Rows.Count * RowHeight));
        var isLess = room < _room;
        _room = room;
        // A higher list needs more rows also where it is.
        if (MoveWindow() || isLess || _end < Math.Min(Rows.Count, FirstInView + Visible + Reserve / 2))
            StateHasChanged();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
            return;
        try
        {
            _self = DotNetObjectReference.Create(this);
            await Js.InvokeVoidAsync("grayMoonVirtualScroll.attach", _list, _self, 0, _top);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException or ObjectDisposedException)
        {
            Logger.LogDebug(ex, "The browser went away while the list of files started");
        }
    }

    private static int IndexOf(IReadOnlyList<GitChangesTreeRow> rows, string? key)
    {
        for (var i = 0; key is not null && i < rows.Count; i++)
        {
            if (rows[i].Key == key)
                return i;
        }

        return -1;
    }

    public void Dispose()
    {
        _isDisposed = true;
        _self?.Dispose();
    }
}
