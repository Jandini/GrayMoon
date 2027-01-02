using System.Globalization;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// The list of files while rows come above, in and below what the person looks at. The browser of these tests does what <c>virtual-scroll.js</c> does with an
/// element of 520 px, and after every render it looks at what is drawn: no row in view may move, and there may be no empty place.
/// </summary>
public sealed class HistoricalChangesRowsTests
{
    private const int Row = 28;
    private const int High = 520;

    /// <summary>One row, which counts how often it is made.</summary>
    private sealed class Element : ComponentBase
    {
        public static readonly System.Threading.AsyncLocal<List<string>?> Made = new();
        [Parameter] public string Key { get; set; } = "";
        protected override void OnInitialized() => Made.Value?.Add(Key);
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) => builder.AddMarkupContent(0, $"<p>{Key}</p>");
    }

    private sealed class Browser : IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new Script()).BuildServiceProvider();
        private readonly ComponentTestRenderer _renderer;
        private HistoricalChangesRows _list = null!;
        private Dictionary<string, object?> _given = [];
        private double _shifted;
        private string _shown = "";
        private List<string> _keys = [];
        private double _empty;

        private string _html = "";
        private int _high = High;

        public double Top { get; private set; }
        public int Renders { get; private set; }
        public int Longest { get; private set; }

        /// <summary>Another place to look at than that of the last render: what it needs is not there yet.</summary>
        public bool IsAhead { get; set; }

        public Browser() => _renderer = new ComponentTestRenderer(_services) { OnDrawn = Draw };

        public async Task OpenAsync(List<GitChangesTreeRow> rows, string? selected = null, int reveal = 0)
        {
            RenderFragment<GitChangesTreeRow> content = row => builder =>
            {
                builder.OpenComponent<Element>(0);
                builder.SetKey(row.Key);
                builder.AddComponentParameter(1, nameof(Element.Key), row.Key);
                builder.CloseComponent();
            };
            _given = new() { ["Rows"] = rows, ["RowContent"] = content, ["SelectedKey"] = selected, ["Reveal"] = new GitChangesTreeReveal(reveal, false) };
            await _renderer.RenderAsync<Host>(new() { ["Given"] = _given, ["Created"] = (Action<HistoricalChangesRows>)(list => _list = list) });
            Draw(await _renderer.HtmlAsync());
            if (_high > 0)
                await TellAsync();
        }

        /// <summary>The rows are others: because files were read, or because of the person.</summary>
        public Task GiveAsync(List<GitChangesTreeRow> rows, bool isRead = true, string? selected = null, GitChangesTreeReveal? reveal = null) => _renderer.Dispatcher.InvokeAsync(() =>
        {
            _given["Rows"] = rows;
            if (isRead)
                _given["Arrivals"] = (int)(_given.GetValueOrDefault("Arrivals") ?? 0) + 1;
            if (selected is not null)
                _given["SelectedKey"] = selected;
            if (reveal is not null)
                _given["Reveal"] = reveal;
            return _list.SetParametersAsync(ParameterView.FromDictionary(_given));
        });

        public Task ScrollAsync(double top)
        {
            Top = Math.Min(top, Math.Max(0, Math.Max(Rows.Count * Row, LongestEnd) - _high));
            return TellAsync();
        }

        /// <summary>Another height, or 0 while the list is hidden. The script does what waited, and says the place only of a list that has a height.</summary>
        public async Task SizeAsync(int high)
        {
            _high = high;
            if (high == 0)
                return;
            IsAhead = true;
            Draw(_html);
            await TellAsync();
            IsAhead = false;
            Draw(_html);
        }

        /// <summary>What the script says; <paramref name="shifted"/> when rows came since it read the place.</summary>
        public Task TellAsync(double? top = null, double? shifted = null) => _renderer.Dispatcher.InvokeAsync(() => _list.OnVirtualScroll(top ?? Top, _high, shifted ?? _shifted));

        private void Draw(string html)
        {
            if (!html.Contains("data-scroll-shift", StringComparison.Ordinal))
                return;
            _html = html;
            if (_high == 0)
                return;
            Renders++;
            var shift = Number(html, "data-scroll-shift=\"([\\d.-]+)\"");
            var spaces = Regex.Matches(html, "height:([\\d.]+)px").Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
            _keys = [.. Regex.Matches(html, "<p>(.*?)</p>").Select(m => m.Groups[1].Value)];
            Longest = Math.Max(Longest, _keys.Count);
            _empty = spaces.FirstOrDefault();
            var most = Math.Max(0, spaces.Sum() + _keys.Count * Row - _high);
            Top = Math.Clamp(Top + shift - _shifted, 0, most);
            _shifted = shift;
            if (Regex.Match(html, "data-scroll-row=\"(\\d+):(\\d+):28\"") is { Success: true } row && row.Groups[1].Value != _shown)
            {
                _shown = row.Groups[1].Value;
                var at = double.Parse(row.Groups[2].Value);
                if (at < Top || at + Row > Top + _high)
                    Top = Math.Clamp(at - (_high - Row) / 2.0, 0, most);
            }

            if (!IsAhead)
            {
                Assert.True(Top <= Math.Max(0, Math.Max(Rows.Count * Row, LongestEnd) - _high), $"The list is at {Top}, behind the end of its {Rows.Count} rows.");
                Assert.True(_empty <= Top && (_empty + _keys.Count * Row >= Top + _high || _keys.LastOrDefault() == Rows.LastOrDefault()?.Key), $"There is an empty place at {Top}: {_empty} and {_keys.Count} rows.");
            }
        }

        /// <summary>Where the list may end although it has less rows: a list that is shorter than its place has an empty part below it already.</summary>
        public double LongestEnd { get; set; }

        private IReadOnlyList<GitChangesTreeRow> Rows => (IReadOnlyList<GitChangesTreeRow>)_given["Rows"]!;

        /// <summary>How far below the upper edge of the list the row is drawn.</summary>
        public double PlaceOf(string key) => _empty + _keys.IndexOf(key) * Row - Top;
        public bool IsDrawn(string key) => _keys.Contains(key);
        public string FirstInView => _keys[(int)((Top - _empty) / Row)];

        private static double Number(string html, string pattern) => double.Parse(Regex.Match(html, pattern).Groups[1].Value, CultureInfo.InvariantCulture);

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _services.DisposeAsync();
        }

        private sealed class Host : ComponentBase
        {
            [Parameter] public Dictionary<string, object?> Given { get; set; } = [];
            [Parameter] public Action<HistoricalChangesRows> Created { get; set; } = null!;

            protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
            {
                builder.OpenComponent<HistoricalChangesRows>(0);
                builder.AddMultipleAttributes(1, Given!);
                builder.AddComponentReferenceCapture(2, list => Created((HistoricalChangesRows)list));
                builder.CloseComponent();
            }
        }
    }

    /// <summary>"a40 b c300": the files of each repository, or none while it is read.</summary>
    private static List<GitChangesTreeRow> Of(string repositories) => [.. repositories.Split(' ').SelectMany(r =>
    {
        var (name, count) = (r[..1], r.Length > 1 ? int.Parse(r[1..]) : 0);
        return Enumerable.Range(0, count).Select(i => new GitChangesTreeRow { Key = $"{name}/{i}", Label = $"{i}", Kind = GitChangesTreeRowKind.File, Depth = 1, FilePath = $"{i}" })
            .Prepend(new GitChangesTreeRow { Key = name, Label = name, Kind = GitChangesTreeRowKind.Repository, Depth = 0 });
    })];

    [Theory]
    [InlineData("above", "a200 b300 c", "b/100")]
    [InlineData("above and below", "a200 b300 c50", "b/100")]
    [InlineData("below", "a b300 c50", "b/100")]
    [InlineData("few", "a3 b300 c", "b/100")]
    [InlineData("nothing", "a b300 c", "b/100")]
    public async Task Rows_that_come_move_nothing_that_is_in_view(string what, string rows, string first)
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b300 c"));
        await browser.ScrollAsync(102 * Row + 7);
        Assert.Equal(first, browser.FirstInView);

        await browser.GiveAsync(Of(rows));
        Assert.Equal(first, browser.FirstInView);
        Assert.Equal(-7, browser.PlaceOf(first));
        await browser.TellAsync();
        Assert.Equal(-7, browser.PlaceOf(first));

        // And the rest of the list is where it should be.
        browser.IsAhead = true;
        await browser.ScrollAsync(0);
        Assert.Equal("a", browser.FirstInView);
        Assert.InRange(browser.Longest, 60, 125);
        Assert.NotEqual("", what);
    }

    /// <summary>The rows of repositories that are only read are above the files, and theirs come between.</summary>
    [Theory]
    [InlineData(null, "c/0")]
    [InlineData("c/3", "c/3")]
    public async Task At_the_start_of_the_list_the_files_stay_and_not_the_rows_that_wait(string? selected, string kept)
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b c30 d"), selected);
        var place = browser.PlaceOf(kept);

        await browser.GiveAsync(Of("a b200 c30 d"));
        Assert.Equal(place, browser.PlaceOf(kept));
        await browser.GiveAsync(Of("a500 b200 c30 d"));
        Assert.Equal(place, browser.PlaceOf(kept));
        await browser.GiveAsync(Of("a500 b200 c30 d9"));
        Assert.Equal(place, browser.PlaceOf(kept));
    }

    /// <summary>The list ends below the rows in view, and cannot be scrolled as far as they need it: it gets the room, until the person scrolls back.</summary>
    [Fact]
    public async Task A_short_list_has_room_for_the_rows_to_stay()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b3"), "b/1");
        browser.LongestEnd = 10 * Row + High;
        var place = browser.PlaceOf("b/1");

        await browser.GiveAsync(Of("a10 b3"));
        Assert.Equal(place, browser.PlaceOf("b/1"));
        await browser.TellAsync();
        Assert.Equal(place, browser.PlaceOf("b/1"));

        await browser.ScrollAsync(52);
        await browser.ScrollAsync(0);
        Assert.Equal("a", browser.FirstInView);
        // 15 rows are less than the list is high: there is nothing left to scroll.
        await browser.ScrollAsync(0);
        Assert.Equal(0, browser.Top);
        await browser.GiveAsync(Of("a10 b3"));
        Assert.Equal(0, browser.Top);
    }

    /// <summary>The place that the browser says can be older than the rows that came.</summary>
    [Fact]
    public async Task A_place_from_before_the_rows_came_is_the_same_place_among_them()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b300"));
        await browser.ScrollAsync(100 * Row);
        await browser.GiveAsync(Of("a200 b300"));
        var (first, renders) = (browser.FirstInView, browser.Renders);

        await browser.TellAsync(103 * Row, shifted: 0);

        Assert.Equal(first, browser.FirstInView);
        Assert.Equal(renders, browser.Renders); // three rows further: all of that is in the page
    }

    [Fact]
    public async Task The_file_comes_into_view_with_its_rows_and_only_once()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b c"));
        await browser.GiveAsync(Of("a b300 c"), selected: "b/200", reveal: new(1, false));
        var place = browser.PlaceOf("b/200");
        Assert.InRange(place, Row, High - 2 * Row);
        await browser.TellAsync();

        await browser.GiveAsync(Of("a80 b300 c"));
        Assert.Equal(place, browser.PlaceOf("b/200"));
        await browser.GiveAsync(Of("a80 b300 c900"));
        Assert.Equal(place, browser.PlaceOf("b/200"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task After_the_person_scrolled_the_list_goes_only_where_the_person_asks(bool isAsked, bool isShown)
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a300 b c"));
        await browser.ScrollAsync(50 * Row);

        await browser.GiveAsync(Of("a300 b300 c"), selected: "b/200", reveal: new(1, isAsked));

        Assert.Equal(isShown, browser.IsDrawn("b/200"));
        if (!isShown)
            Assert.Equal("a/49", browser.FirstInView);
    }

    /// <summary>The place of rows that came is none that the person went to.</summary>
    [Fact]
    public async Task The_list_did_not_scroll_by_the_hand_of_the_person_when_rows_came()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b30 c"));
        await browser.GiveAsync(Of("a90 b30 c"));
        await browser.TellAsync();

        await browser.GiveAsync(Of("a90 b30 c300"), selected: "c/200", reveal: new(1, false));

        Assert.InRange(browser.PlaceOf("c/200"), 0, High - Row);
    }

    /// <summary>
    /// "Stage all": the files of one repository after the other come above those in view. The place would go along with them to the end of the list, and the button
    /// that takes it back is in the first row.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task A_list_that_was_sent_to_its_start_stays_there_until_the_person_goes_on(int at)
    {
        await using var list = new Browser();
        await list.OpenAsync(Of("b", 40));
        await list.ScrollAsync(at * 28);
        await list.GiveAsync(Of("b", 40), isRead: false, reveal: new(1, IsAsked: true, IsStart: true));
        Assert.Equal(0, list.Top);

        for (var more = 10; more <= 30; more += 10)
        {
            await list.GiveAsync([.. Of("a", more), .. Of("b", 40 - more)]);
            await list.TellAsync();
            Assert.Equal((0, "a0"), (list.Top, list.FirstInView));
        }

        await list.ScrollAsync(5 * 28);
        await list.GiveAsync([.. Of("0", 3), .. Of("a", 30), .. Of("b", 10)]);
        Assert.Equal("a5", list.FirstInView);

        static List<GitChangesTreeRow> Of(string name, int count) =>
            [.. Enumerable.Range(0, count).Select(i => new GitChangesTreeRow { Key = name + i, Kind = GitChangesTreeRowKind.File, Depth = 0, Label = name + i, FilePath = name + i })];
    }

    /// <summary>The wide review hides the list, and "Next change" goes on to other files.</summary>
    [Fact]
    public async Task What_was_asked_for_while_the_list_was_hidden_is_in_view_when_it_is_shown()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a300 b"), "a/3");
        await browser.SizeAsync(0);
        await browser.GiveAsync(Of("a300 b"), isRead: false, selected: "a/200", reveal: new(1, true));
        await browser.GiveAsync(Of("a300 b"), isRead: false, selected: "a/201", reveal: new(2, true));

        await browser.SizeAsync(High);

        Assert.InRange(browser.PlaceOf("a/201"), 0, High - Row);
    }

    /// <summary>The place of a row is where it is when the browser goes there, and not where it was when it was asked for.</summary>
    [Fact]
    public async Task A_row_that_was_asked_for_is_found_although_others_came_above_it_meanwhile()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b300"), "b/3");
        await browser.SizeAsync(0);
        await browser.GiveAsync(Of("a b300"), isRead: false, selected: "b/200", reveal: new(1, true));
        await browser.GiveAsync(Of("a200 b300"));
        await browser.GiveAsync(Of("a250 b300"));

        await browser.SizeAsync(High);

        Assert.InRange(browser.PlaceOf("b/200"), 0, High - Row);
        // It was asked for once: what comes later scrolls nothing.
        await browser.ScrollAsync(browser.Top - 100 * Row);
        var first = browser.FirstInView;
        await browser.GiveAsync(Of("a280 b300"));
        Assert.Equal(first, browser.FirstInView);
    }

    /// <summary>The script begins after the first render, and other rows can be there by then.</summary>
    [Fact]
    public async Task A_row_that_was_asked_for_before_the_script_began_is_found()
    {
        await using var browser = new Browser();
        await browser.SizeAsync(0);
        await browser.OpenAsync(Of("a b300"), "b/200", reveal: 1);
        await browser.GiveAsync(Of("a200 b300"));

        await browser.SizeAsync(High);

        Assert.InRange(browser.PlaceOf("b/200"), 0, High - Row);
    }

    [Fact]
    public async Task Rows_that_come_while_the_list_is_hidden_move_nothing()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b300"), "b/3");
        await browser.ScrollAsync(100 * Row + 7);
        await browser.SizeAsync(0);
        await browser.GiveAsync(Of("a200 b300"));

        await browser.SizeAsync(High);

        Assert.Equal("b/98", browser.FirstInView);
        Assert.Equal(-7, browser.PlaceOf("b/98"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(120)]
    [InlineData(281)]
    public async Task A_list_that_gets_higher_has_rows_for_all_of_it(int row)
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a300"));
        await browser.ScrollAsync(row * Row);

        await browser.SizeAsync(1800);
        await browser.SizeAsync(4000);
    }

    /// <summary>The browser goes back when the list ends earlier, and that is no act of the person.</summary>
    [Fact]
    public async Task A_list_that_gets_higher_at_its_end_was_not_scrolled_by_hand()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b100"), "b/99", reveal: 1);
        await browser.TellAsync();
        await browser.SizeAsync(1800);

        await browser.GiveAsync(Of("a b100 c300"), selected: "c/200", reveal: new(2, false));

        Assert.InRange(browser.PlaceOf("c/200"), 0, 1800 - Row);
    }

    /// <summary>The focus on "Try again" goes with its element.</summary>
    [Fact]
    public async Task A_row_stays_the_same_element_when_others_come_above_it()
    {
        List<string> made = [];
        Element.Made.Value = made;
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a b20 c"), "b/3");
        Assert.Equal(1, made.Count(k => k == "b/3"));

        await browser.GiveAsync(Of("a5 b20 c"));

        Assert.True(browser.IsDrawn("a/4"));
        Assert.Equal(1, made.Count(k => k == "b/3"));
    }

    // ---- the list gets shorter while it is scrolled

    /// <summary>1,000 files were undone or deleted, and 14 stay. Nothing of what was in view is there any more.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_list_that_gets_much_shorter_shows_its_rows(bool isRead)
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a1100"));
        await browser.ScrollAsync(double.MaxValue);

        await browser.GiveAsync(Of("a13"), isRead);

        Assert.Equal((0, "a"), (browser.Top, browser.FirstInView));
        await browser.TellAsync();
        Assert.Equal((0, "a"), (browser.Top, browser.FirstInView));
        // Afterwards it is a list as any other.
        await browser.GiveAsync(Of("a500"), selected: "a/400", reveal: new(1, true));
        Assert.InRange(browser.PlaceOf("a/400"), 0, High - Row);
    }

    /// <summary>At its end, in the middle and near the start; what goes is above, in, and below what is in view.</summary>
    [Theory]
    [InlineData(1100, 0, 1000)]
    [InlineData(1100, 900, 1100)]
    [InlineData(1100, 1000, 1085)]
    [InlineData(1100, 1090, 1101)]
    [InlineData(1100, 200, 1101)]
    [InlineData(500, 0, 400)]
    [InlineData(500, 490, 530)]
    [InlineData(500, 450, 1101)]
    [InlineData(500, 510, 1101)]
    [InlineData(30, 20, 1101)]
    [InlineData(30, 0, 1060)]
    [InlineData(30, 1, 1101)]
    public async Task A_list_that_gets_shorter_ends_with_its_last_row(int at, int from, int to)
    {
        foreach (var isRead in new[] { true, false })
        {
            await using var browser = new Browser();
            await browser.OpenAsync(Of("a1100"));
            await browser.ScrollAsync(Math.Min(at * Row, 1101 * Row - High));

            await browser.GiveAsync([.. Of("a1100").Where((_, i) => i < from || i >= to)], isRead);
            await browser.TellAsync();
            await browser.GiveAsync(Of("a1100"), isRead);
            await browser.TellAsync();
        }
    }

    [Fact]
    public async Task A_row_in_view_stays_when_rows_above_it_go()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a500 b300"));
        await browser.ScrollAsync(600 * Row + 7);
        var first = browser.FirstInView;

        await browser.GiveAsync(Of("a20 b300"));

        Assert.Equal((first, -7), (browser.FirstInView, browser.PlaceOf(first)));
    }

    /// <summary>The kept one is gone: the next one in view stays, and when none is left, the list stays at the rows before.</summary>
    [Fact]
    public async Task When_a_row_goes_its_neighbours_stay()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a500 b300"), "b/110");
        await browser.ScrollAsync(600 * Row);
        var place = browser.PlaceOf("b/111");

        await browser.GiveAsync([.. Of("a20 b300").Where(r => r.Key != "b/110")]);
        Assert.Equal(place, browser.PlaceOf("b/111"));

        // All that is in view, and repository "a" above it.
        var before = int.Parse(browser.FirstInView[2..]) - 1;
        await browser.GiveAsync([.. Of("a b300").Where(r => r.FilePath is null || int.Parse(r.FilePath) is var i && (i <= before || i > before + 40))]);
        Assert.Equal($"b/{before + 41}", browser.FirstInView);
    }

    /// <summary>The browser said its place before it had the shorter list.</summary>
    [Theory]
    [InlineData("a200")]
    [InlineData("a13")]
    public async Task A_place_behind_the_end_of_the_list_is_its_end(string rows)
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a1100"));
        await browser.ScrollAsync(1000 * Row);
        await browser.GiveAsync(Of(rows), isRead: false);

        await browser.TellAsync(1000 * Row);

        Assert.True(browser.IsDrawn(Of(rows)[^1].Key));
        var first = browser.FirstInView;
        await browser.GiveAsync(Of("a1100"));
        Assert.Equal(first, browser.FirstInView);
    }

    [Fact]
    public async Task What_the_person_opens_and_closes_does_not_move_the_place()
    {
        await using var browser = new Browser();
        await browser.OpenAsync(Of("a300 b300"), "a/60");
        await browser.ScrollAsync(50 * Row);

        // It is above the selected file, and what was pressed stays below the pointer.
        await browser.GiveAsync([.. Of("a300 b300").Where((_, i) => i is < 52 or > 58)], isRead: false);
        Assert.Equal(50 * Row, browser.Top);
        Assert.Equal("a/49", browser.FirstInView);

        await browser.GiveAsync(Of("a b3"), isRead: false);
        await browser.TellAsync();
        Assert.Equal(0, browser.Top);
    }
}
