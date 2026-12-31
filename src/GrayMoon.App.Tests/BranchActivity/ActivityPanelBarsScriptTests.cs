namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// When the scrollbar of the panel and the splitter show that the person uses the panel (<c>activity-host.js</c> with <c>activity-fade.js</c>). The mark on the
/// section says it. The time of a test goes on in frames of 16 ms: 240 ms after the last use the mark is still there, and one frame later it goes.
/// </summary>
[Trait("Category", "BranchActivityScript")]
public sealed class ActivityPanelBarsScriptTests
{
    private const int JustBefore = 240, OneFrame = 16;

    /// <summary>`rows`: the list of the outline in the panel, which has the keys of a list for itself, `other`: another one there. `scrolls`: the browser scrolled it. `follows`: the host scrolls `rows` to a row below.</summary>
    private const string Helpers = """
        var rows = null, other = null;
        function list() { return Object.assign(gmElement('data-activity-outline'), { up: parts.panel, closest: function (s) { return s === '[data-activity-keys]' ? this : null; }, clientHeight: 300, scrollHeight: 2000, scrollTop: 0, scrollBy: function (o) { this.scrollTop += o.top; } }); }
        function scrolls(one) { (one || rows).fire('scroll', { target: one || rows }); }
        function ends(one) { (one || rows).fire('scrollend', { target: one || rows }); }
        function input(type, more) { rows.fire(type, Object.assign({ target: rows }, more || {})); }
        function follows(top) {
            page.getElementById = function () { return { closest: function () { return rows; }, getBoundingClientRect: function () { return { top: 20 + (top === undefined ? 600 : top), height: 20 }; } }; };
            host.revealFollowed('row');
        }
        function down(more) { parts.handle.fire('pointerdown', gmPointer({ pointerId: 1, pointerType: 'mouse', target: parts.handle }, Object.assign({ buttons: 1 }, more || {}))); }
        function anywhere(type, more) { page.fire(type, gmPointer({ pointerId: 1, pointerType: 'mouse', target: page.body }, more || {})); }
        """;

    /// <summary>The map rests, and nobody uses the panel.</summary>
    private static HostScripts Rested(string before = "")
    {
        var host = new HostScripts().Run(before + Helpers).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000).Run("rows = list(); other = list();");
        Assert.Equal((false, 0d, 0d), (host.Is("isUsed()"), host.Number("world.timers.size"), host.Number("world.frames.size")));
        return host;
    }

    /// <summary>The 250 ms begin at this moment, and nothing stays after them.</summary>
    private static void EndsFromNow(HostScripts host)
    {
        Assert.True(host.Is("isUsed()"));
        Assert.True(host.Go(JustBefore).Is("isUsed()"));
        Assert.False(host.Go(OneFrame).Is("isUsed()"));
        Assert.Equal((0d, 0d), (host.Number("world.timers.size"), host.Number("world.frames.size")));
    }

    // THR-4.2, 4.3: a scroll.

    [Theory]
    [InlineData("input('wheel');")]
    [InlineData("input('keydown', { key: 'PageDown' });")]
    [InlineData("input('pointerdown', { pointerId: 1, buttons: 1 });")]
    public void A_scroll_right_after_an_input_in_the_panel_counts(string act)
    {
        var host = Rested().Run(act);
        Assert.False(host.Is("isUsed()")); // an input alone is no scroll

        EndsFromNow(host.Go(JustBefore).Run("scrolls();"));
    }

    [Fact]
    public void A_scroll_that_counted_goes_on_for_as_long_as_it_moves()
    {
        // A wheel that turned once: the browser scrolls smoothly after it, and no other input comes.
        var host = Rested().Run("input('wheel');");
        for (var i = 0; i < 20; i++)
            Assert.True(host.Run("scrolls();").Is("isUsed()"));
        for (var i = 0; i < 10; i++)
            Assert.True(host.Go(200).Run("scrolls();").Is("isUsed()"));
        EndsFromNow(host);
    }

    [Theory]
    [InlineData("scrolls();")]
    [InlineData("input('wheel'); for (var i = 0; i < 17; i++) gmTurn(16); scrolls();")] // too long ago
    [InlineData("parts.stage.fire('wheel', { clientX: 400, clientY: 300, deltaY: -1, deltaMode: 0, target: parts.stage }); scrolls();")] // not in the panel
    [InlineData("input('wheel'); parts.stage.parentElement.fire('scroll', { target: parts.stage.parentElement });")] // the scroll is not in the panel
    public void Any_other_scroll_does_not(string act)
    {
        Assert.False(Rested().Run(act).Is("isUsed()"));
    }

    // D23: a scroll of the host.

    [Theory]
    [InlineData("")]
    [InlineData("input('wheel');")]
    [InlineData("input('keydown', { key: 'ArrowDown' });")]
    public void What_the_host_scrolls_never_counts_also_not_right_after_an_input(string before)
    {
        var host = Rested().Run(before + "follows();");
        Assert.True(host.Is("rows.scrollTop > 0"));
        for (var i = 0; i < 20; i++)
            Assert.False(host.Run("scrolls();").Go(OneFrame).Is("isUsed()"));
        Assert.Equal((0d, 0d), (host.Number("world.timers.size"), host.Number("world.frames.size")));

        // The browser can tell the last movement after the end too.
        Assert.False(host.Run("ends(); scrolls();").Is("isUsed()"));
    }

    [Fact]
    public void A_scroll_of_the_host_does_not_continue_one_of_the_person()
    {
        var host = Rested().Run("input('wheel'); scrolls();").Go(96).Run("follows();");
        for (var i = 0; i < 9; i++)
            Assert.True(host.Run("scrolls();").Go(OneFrame).Is("isUsed()"));
        Assert.False(host.Run("scrolls();").Go(OneFrame).Is("isUsed()"));

        host.Run("ends(); scrolls();");
        Assert.False(host.Is("isUsed()"));
        EndsFromNow(host.Run("input('wheel'); scrolls();"));
    }

    [Fact]
    public void While_the_host_scrolls_one_list_the_person_can_scroll_another()
    {
        var host = Rested().Run("follows(); input('wheel'); ends(other); scrolls();");
        Assert.False(host.Is("isUsed()")); // the end of the other list was not that of this one
        Assert.True(host.Run("scrolls(other);").Is("isUsed()"));
    }

    [Theory]
    [InlineData("rows.scrollTop = 1700;", 600)] // at the lower end
    [InlineData("rows.scrollTop = 0;", -40)] // at the upper end
    [InlineData("rows.scrollHeight = 300;", 600)] // nothing to scroll
    public void A_list_that_cannot_move_is_not_waited_for(string before, int top)
    {
        // The browser says no end of a scroll that did not happen.
        EndsFromNow(Rested().Run($"{before} follows({top}); input('wheel'); scrolls();"));
    }

    [Fact]
    public void A_list_that_went_away_in_its_scroll_is_not_waited_for()
    {
        EndsFromNow(Rested().Run("follows(); rows.isConnected = false; rows = list(); input('wheel'); scrolls();"));

        // The same list after the review was open: hidden, it said no end.
        EndsFromNow(Rested().Run("follows(); host.setShown(false); host.setShown(true);").Go(1000).Run("input('wheel'); scrolls();"));
    }

    // A touch.

    [Fact]
    public void A_touch_counts_from_its_beginning_and_with_each_movement()
    {
        var host = Rested().Run("input('touchstart');");
        Assert.True(host.Is("isUsed()"));
        for (var i = 0; i < 10; i++)
            Assert.True(host.Go(200).Run("input('touchmove');").Is("isUsed()"));
        // The list goes on after the finger.
        Assert.True(host.Go(200).Run("scrolls();").Is("isUsed()"));
        EndsFromNow(host);
    }

    // A drag of the splitter.

    [Theory]
    [InlineData("anywhere('pointerup', { buttons: 0 });")]
    [InlineData("anywhere('pointercancel');")]
    [InlineData("anywhere('pointermove', { buttons: 0 });")] // it was lifted outside of the window
    [InlineData("window.fire('blur');")]
    public void A_drag_of_the_splitter_counts_until_it_ends_also_without_a_movement(string end)
    {
        var host = Rested().Run("down();");
        Assert.True(host.Is("isUsed()"));
        Assert.Equal(0, host.Number("world.timers.size"));
        Assert.True(host.Go(10_000).Is("isUsed()"));
        Assert.True(host.Run("anywhere('pointermove', { buttons: 1 }); anywhere('pointerup', { pointerId: 9, buttons: 0 }); anywhere('pointermove', { pointerId: 9, buttons: 0 });").Go(1000).Is("isUsed()"));

        EndsFromNow(host.Run(end));
    }

    [Fact]
    public void A_drag_that_begins_right_after_another_one_holds_too()
    {
        var host = Rested().Run("down(); anywhere('pointerup', { buttons: 0 });").Go(100).Run("down();").Go(1000);
        Assert.True(host.Is("isUsed()"));
        EndsFromNow(host.Run("anywhere('pointerup', { buttons: 0 });"));
    }

    // THR-8.2, 8.3.

    [Fact]
    public void The_use_of_the_panel_draws_nothing_and_tells_the_page_nothing()
    {
        var host = Rested().Run("var draws = drawing.draws; reports = []; calls = [];")
            .Run("input('wheel'); scrolls(); ends(); input('touchstart'); input('touchmove'); down(); anywhere('pointerup', { buttons: 0 }); parts.panel.fire('pointerover', { target: parts.panel }); parts.panel.fire('pointermove', { target: parts.panel });");
        Assert.Equal(0, host.Number("world.frames.size"));

        host.Go(1000);
        Assert.Equal([0, 0, 0, 0, 0], host.Get<int[]>("[drawing.draws - draws, reports.length, calls.length, world.timers.size, world.frames.size]"));
    }

    [Fact]
    public void All_listeners_of_the_panel_are_passive()
    {
        var host = Rested("""
            var hard = [], create = gmElement;
            gmElement = function (tag) { var one = create(tag), add = one.addEventListener; one.addEventListener = function (type, act, how) { if (this === parts.panel || this === parts.handle) { if (!how || !how.passive) hard.push(type); } return add.apply(this, arguments); }; return one; };
            """);
        Assert.Equal((0d, true), (host.Number("hard.length"), host.Is("parts.panel.fired.length > 0 && parts.handle.fired.length > 0")));
    }
}
