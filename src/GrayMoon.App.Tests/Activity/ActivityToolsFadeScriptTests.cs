namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// When the map tools fade (<c>activity-host.js</c> with <c>activity-fade.js</c>). The mark on the stage says it, and no mark means visible. The time of a test
/// goes on in frames of 16 ms: 2992 ms after the last use the tools are still there, and one frame later they fade.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ActivityToolsFadeScriptTests
{
    private const int JustBefore = 2992, OneFrame = 16;

    /// <summary>
    /// `isFaded()`; `button`: one of the map tools; `away`: a place on the map without anything; `moves()`: the cursor goes to another place there, on the map or on what is given.
    /// </summary>
    private const string Helpers = """
        function isFaded() { return 'data-activity-tools-faded' in parts.stage.attributes; }
        var button = null, steps = 0, away = { x: 5, y: 690 };
        function place() { return { x: away.x + steps % 7, y: away.y }; }
        function moves(target) { steps++; move(place(), { target: target || parts.stage }); }
        function findTools() { button = Object.assign(gmElement('button'), { up: root.querySelector('[data-activity="tools"]') }); }
        function focus(on, looks) { page.activeElement = on; on.looks = looks === undefined ? [':focus-visible'] : looks; parts.stage.fire(on === button ? 'focusin' : 'focusout', { target: button }); }
        """;

    /// <summary>The map rests in Live, the cursor lies on it, and the tools are faded.</summary>
    private static HostScripts Faded(string data = "gmThree('g1', 6)", string before = "")
    {
        var host = new HostScripts(data).Run(Helpers + before).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000).Run("findTools(); moves();").Go(200);
        Assert.Equal("open Live", host.Text("last().phase + ' ' + last().playback.state"));
        Assert.Equal((true, 0d), (host.Is("isFaded()"), host.Number("world.frames.size")));
        return host;
    }

    /// <summary>The show time begins at this moment, and not before.</summary>
    private static void FadesFromNow(HostScripts host)
    {
        Assert.False(host.Is("isFaded()"));
        Assert.False(host.Go(JustBefore).Is("isFaded()"));
        Assert.True(host.Go(OneFrame).Is("isFaded()"));
    }

    /// <summary>
    /// The buttons of the view stand beside the stage, in an element around both, which the open file is in too. <c>around(at, on)</c>: the browser tells that element of a movement there.
    /// </summary>
    private const string ViewButtons = """
        var view = world.viewButtons = gmElement('div'), both = view.parentElement = gmElement('div'), viewButton = Object.assign(gmElement('button'), { up: view });
        view.contains = function (e) { return e === view || e === viewButton; };
        function isViewFaded() { return 'data-activity-tools-faded' in view.attributes; }
        function around(at, on, type) { both.fire(type || 'pointermove', point(at, { target: on || both })); }
        """;

    /// <summary>They fade with the tools of the map. Over an open file the map is covered and hears nothing, so there a movement is heard by the element around both.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_buttons_of_the_view_fade_with_the_tools(bool isCovered)
    {
        var host = Faded(before: ViewButtons);
        Assert.True(host.Is("isViewFaded()"));
        host.Run((isCovered ? "host.setCovered(true); " : "") + "around({ x: 5, y: 5 });").Go(6000);
        Assert.True(host.Is("isViewFaded()"));

        host.Run("around({ x: 6, y: 5 });");
        Assert.False(host.Is("isViewFaded()"));
        FadesFromNow(host);
        Assert.True(host.Is("isViewFaded()"));
        host.Run("around({ x: 6, y: 5 });"); // what comes below a cursor at rest is no movement
        Assert.True(host.Is("isViewFaded()"));

        // Whoever is on a button keeps them, and the time begins when the cursor leaves it.
        Assert.False(host.Run("around({ x: 90, y: 5 }, viewButton, 'pointerover');").Go(9000).Is("isViewFaded()"));
        FadesFromNow(host.Run("around({ x: 91, y: 50 });"));
        Assert.False(host.Run("around({ x: 90, y: 5 }, viewButton);").Go(9000).Is("isViewFaded()"));
        FadesFromNow(host.Run("both.fire('pointerleave', point({ x: 0, y: 0 }));"));
    }

    [Fact]
    public void The_keyboard_focus_holds_the_buttons_of_the_view_and_at_the_end_no_mark_is_left()
    {
        var host = Faded(before: ViewButtons).Run("page.activeElement = viewButton; viewButton.looks = [':focus-visible']; view.fire('focusin', { target: viewButton });");
        Assert.False(host.Go(9000).Is("isViewFaded()"));
        FadesFromNow(host.Run("page.activeElement = page.body; view.fire('focusout', { target: viewButton });"));

        Assert.True(host.Is("'data-activity-theatre' in view.attributes")); // only then the styles let them fade
        host.Run("host.setTheatre(false);").Go(200);
        Assert.False(host.Is("'data-activity-theatre' in view.attributes"));
        host.Run("host.dispose();");
        Assert.False(host.Is("isViewFaded()"));
    }

    // CTL-3.1 to 3.3.

    [Fact]
    public void The_tools_are_there_when_the_map_opens_and_the_show_time_begins_then()
    {
        var host = new HostScripts("gmThree('g1', 40)").Run(Helpers + "var openedAt = 0, fadedAt = 0; gmMount();");
        for (var i = 0; i < 300; i++)
            host.Go(OneFrame).Run("if (!openedAt && last() && last().phase === 'open') openedAt = world.now; if (!fadedAt && isFaded()) fadedAt = world.now;");

        Assert.True(host.Is("openedAt > 0"));
        Assert.InRange(host.Number("fadedAt - openedAt"), 2900, 3100);
    }

    [Fact]
    public void A_long_load_takes_nothing_from_the_show_time()
    {
        var host = new HostScripts().Run(Helpers + "server.change = function () { return 'never'; }; gmMount();").Go(10_000);
        Assert.Equal((false, "loading"), (host.Is("isFaded()"), host.Text("last().phase")));

        host.Run("server.change = function () { return null; };").Go(400);
        Assert.Equal("open", host.Text("last().phase"));
        Assert.False(host.Go(2500).Is("isFaded()"));
        Assert.True(host.Go(600).Is("isFaded()"));
    }

    [Fact]
    public void Each_movement_of_the_cursor_shows_them_and_starts_the_show_time_again()
    {
        var host = Faded().Run("moves();");
        Assert.False(host.Is("isFaded()"));

        FadesFromNow(host.Go(2000).Run("moves();"));
        // Also over the preview, which keeps its events for itself.
        FadesFromNow(host.Run("steps++; mini('pointermove', { x: 50 + steps, y: 50 });"));
    }

    [Fact]
    public void Newer_data_does_not_show_them_and_a_map_that_opens_again_does()
    {
        var host = Faded().Run("server.data = gmThree('g2', 8); host.load();").Go(1000);
        Assert.Equal((24, true), (host.Number("last().stepCount"), host.Is("isFaded()")));

        host.Run("server.change = function () { return { status: 404, body: {} }; }; host.load();").Go(200);
        Assert.Equal((true, "gone"), (host.Is("isFaded()"), host.Text("last().phase")));
        host.Run("server.change = function () { return null; }; server.data = gmThree('g3', 9); host.load();").Go(400);
        Assert.Equal((false, "open"), (host.Is("isFaded()"), host.Text("last().phase")));
    }

    // CTL-3.4, 3.5 and 3.8.

    [Theory]
    [InlineData("moves(button);", "moves();")]
    [InlineData("moves(button);", "parts.stage.fire('pointerleave', point(place()));")]
    [InlineData("press(place(), { target: button });", "page.fire('pointerup', point(place(), { target: page.body, buttons: 0 }));")]
    [InlineData("press(place(), { target: button });", "release(place(), { target: button });")]
    [InlineData("focus(button);", "focus(page.body);")]
    [InlineData("focus(button); moves(button);", "moves(); focus(page.body);")]
    public void While_they_are_used_they_stay_and_the_show_time_begins_afterwards(string begin, string end)
    {
        var host = Faded().Run("moves();").Go(1000).Run(begin).Go(20_000);
        Assert.False(host.Is("isFaded()"));
        Assert.Equal(0, host.Number("world.timers.size"));

        FadesFromNow(host.Run(end));
    }

    [Fact]
    public void The_keyboard_focus_brings_them_back_at_once_and_holds_them()
    {
        var host = Faded().Run("focus(button);");
        Assert.False(host.Is("isFaded()"));
        Assert.False(host.Go(20_000).Is("isFaded()"));
    }

    // CTL-3.6.

    [Fact]
    public void A_focus_from_the_mouse_holds_nothing_until_a_key_makes_it_visible()
    {
        var host = Faded().Run("focus(button, []);");
        Assert.True(host.Is("isFaded()"));

        host.Run("button.looks = [':focus-visible']; key('Shift', button);");
        Assert.False(host.Is("isFaded()"));
        Assert.False(host.Go(20_000).Is("isFaded()"));
    }

    [Fact]
    public void A_browser_that_does_not_know_the_look_of_a_focus_keeps_them()
    {
        var host = Faded().Run("focus(button, null);");
        Assert.False(host.Go(20_000).Is("isFaded()"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("'no element'")]
    [InlineData("Object.assign(gmElement('input'), { looks: [':focus-visible'] })")]
    public void A_focus_beside_the_tools_is_none_of_theirs(string active)
    {
        var host = Faded().Run($"page.activeElement = {active}; parts.stage.fire('focusin', {{ target: parts.stage }}); key('Shift');");
        Assert.Equal((true, 0d), (host.Is("isFaded()"), host.Number("world.warnings.length")));
    }

    /// <summary>The page takes the buttons away when the map is gone, and a browser does not always say that the focus went with them.</summary>
    [Fact]
    public void The_focus_of_tools_that_are_gone_ends_when_the_map_opens_again()
    {
        var host = Faded().Run("focus(button); server.change = function () { return { status: 404, body: {} }; }; host.load();").Go(200);
        host.Run("page.activeElement = page.body; server.change = function () { return null; }; server.data = gmThree('g2', 8); host.load();").Go(400);
        Assert.Equal((false, "open"), (host.Is("isFaded()"), host.Text("last().phase")));
        Assert.True(host.Go(3000).Is("isFaded()"));
    }

    // CTL-3.9.

    [Fact]
    public void A_press_on_the_map_shows_them_without_a_movement_and_holds_nothing()
    {
        FadesFromNow(Faded().Run("press(place());"));
        FadesFromNow(Faded().Run("press(place()); release(place());"));
    }

    [Fact]
    public void A_touch_shows_them_until_the_last_finger_is_lifted()
    {
        var host = Faded().Run("press(place(), { pointerType: 'touch', pointerId: 5 });");
        Assert.False(host.Is("isFaded()"));
        Assert.False(host.Go(20_000).Is("isFaded()"));

        host.Run("press({ x: 400, y: 600 }, { pointerType: 'touch', pointerId: 6 });").Go(1000).Run("release(place(), { pointerType: 'touch', pointerId: 5 });");
        Assert.False(host.Go(20_000).Is("isFaded()"));
        FadesFromNow(host.Run("release({ x: 400, y: 600 }, { pointerType: 'touch', pointerId: 6 });"));
    }

    [Fact]
    public void A_finger_leaves_no_hold_of_a_cursor()
    {
        var host = Faded().Run("""
            var touch = { pointerType: 'touch', pointerId: 5, target: button };
            press(place(), touch); steps++; move(place(), touch); parts.stage.fire('pointerover', point(place(), touch)); release(place(), touch);
            """);
        FadesFromNow(host);

        // And its place is none of the cursor: the next event of that one is at the place where it was.
        host.Run("steps--; parts.stage.fire('pointerover', point(place()));");
        Assert.True(host.Is("isFaded()"));
    }

    // CTL-3.11.

    [Theory]
    [InlineData("", "key('f');")]
    [InlineData("", "key('m');")]
    [InlineData("", "key('ArrowLeft');")] // it ends Follow
    [InlineData("host.setFollowing(false);", "key('l');")]
    [InlineData("host.goTo(1, 'api2'); host.setFollowing(false);", "key('ArrowDown', page.body, { altKey: true });")]
    [InlineData("host.goTo(1, 'api2'); host.setFollowing(false);", "key('ArrowUp', page.body, { altKey: true });")]
    public void A_shortcut_that_changes_one_of_them_shows_them(string before, string press)
    {
        var host = Faded().Run(before);
        Assert.True(host.Is("isFaded()"));

        FadesFromNow(host.Run("var event = " + press));
        Assert.True(host.Is("event.defaultPrevented"));
    }

    [Theory]
    [InlineData("host.setFollowing(false);", "key('ArrowLeft');")]
    [InlineData("host.setFollowing(false);", "key('+');")]
    [InlineData("", "key('Escape');")]
    [InlineData("", "key('[');")]
    [InlineData("", "key('f', gmElement('input'));")]
    [InlineData("", "key('f', page.body, { ctrlKey: true });")]
    public void Another_key_does_not(string before, string press)
    {
        var host = Faded().Run(before + press);
        Assert.True(host.Is("isFaded()"));
        Assert.True(host.Go(1000).Is("isFaded()"));
    }

    [Theory]
    [InlineData("host.setFollowing(false); key('+');")]
    [InlineData("key('Escape');")]
    [InlineData("page.fire('pointermove', point({ x: 2000, y: 5 }, { target: page.body, buttons: 0 }));")]
    [InlineData("parts.stage.fire('pointerover', point(place()));")]
    [InlineData("parts.stage.fire('pointerleave', point(place()));")]
    [InlineData("window.fire('blur');")]
    [InlineData("host.setSound(true);")] // not from the person at the map
    public void What_does_not_show_them_does_not_keep_them_longer_either(string what)
    {
        var host = Faded().Run("moves();").Go(2000).Run(what).Go(992 - OneFrame);
        Assert.False(host.Is("isFaded()"));
        Assert.True(host.Go(2 * OneFrame).Is("isFaded()"));
    }

    // CTL-3.12.

    [Theory]
    [InlineData("gmThree('g1', 40)", "host.setSpeed(1); host.replay();", "Playing")]
    [InlineData("gmThree('g1', 6)", "host.goTo(1, 'api2'); host.pause();", "Paused")]
    [InlineData("gmThree('g1', 6)", "host.setSpeed(8); host.goLive(); host.goLive();", "Live")]
    [InlineData("gmData('n', [{ id: 1, name: 'none' }])", "", "Idle")]
    public void The_rules_are_the_same_in_every_state(string data, string command, string state)
    {
        var host = new HostScripts(data).Run(Helpers).Open().Run(command + "findTools(); moves(); moves();");
        FadesFromNow(host);
        host.Run("moves();").Go(1000).Run("moves(button);").Go(4000);
        Assert.False(host.Is("isFaded()"));
        FadesFromNow(host.Run("moves();"));
        Assert.Equal(state, host.Text("last().playback.state"));
    }

    // CTL-3.16.

    [Fact]
    public void A_cursor_at_rest_shows_nothing()
    {
        var host = new HostScripts().Run(Helpers).Open(4000);
        Assert.True(host.Is("isFaded()"));

        // The first one only says where it is. After it the same place is no movement, whatever lies there now.
        foreach (var same in new[] { "move(place());", "move(place());", "parts.stage.fire('pointerover', point(place()));", "parts.stage.fire('pointerover', point(place(), { target: parts.minimap }));" })
            Assert.True(host.Run(same).Go(32).Is("isFaded()"), same);

        Assert.False(host.Run("steps++; move(place());").Is("isFaded()"));
        host.Go(4000).Run("steps++; parts.stage.fire('pointerover', point(place()));");
        Assert.False(host.Is("isFaded()"));
    }

    // CTL-3.17, and a map that is hidden.

    [Theory]
    [InlineData("press(place(), { target: button });", "window.fire('blur');")]
    [InlineData("press(place(), { target: button });", "page.fire('pointercancel', point(place(), { target: page.body, buttons: 0 }));")]
    [InlineData("press(place(), { target: button });", "page.fire('pointermove', point({ x: 2000, y: 5 }, { target: page.body, buttons: 0 }));")]
    [InlineData("press(place(), { pointerType: 'touch', target: button });", "window.fire('blur');")]
    [InlineData("press(place(), { pointerType: 'touch', target: button });", "page.fire('pointercancel', point(place(), { pointerType: 'touch', target: page.body, buttons: 0 }));")]
    [InlineData("press(place(), { pointerType: 'touch', pointerId: 3 }); press(place(), { pointerType: 'touch', pointerId: 4, target: button });", "window.fire('blur');")]
    [InlineData("moves(button);", "host.setShown(false);")]
    [InlineData("press(place(), { target: button });", "host.setShown(false); host.setShown(true);")] // the button was lifted while the map was hidden
    [InlineData("press(place(), { pointerType: 'touch', target: button });", "host.setShown(false); host.setShown(true);")]
    [InlineData("press(place(), { pointerType: 'touch' });", "host.setShown(false);")]
    public void What_the_browser_loses_holds_nothing_any_more(string begin, string lost)
    {
        var host = Faded().Run("moves();" + begin).Go(20_000);
        Assert.False(host.Is("isFaded()"));

        FadesFromNow(host.Run(lost));
    }

    [Fact]
    public void A_press_that_goes_on_beside_the_map_is_still_one()
    {
        var host = Faded().Run("press(place(), { target: button }); page.fire('pointermove', point({ x: 2000, y: 5 }, { target: page.body }));");
        Assert.False(host.Go(20_000).Is("isFaded()"));
        // Another pointer without a button is not this one.
        host.Run("page.fire('pointermove', point({ x: 2000, y: 5 }, { target: page.body, pointerId: 9, buttons: 0 })); page.fire('pointerup', point({ x: 2000, y: 5 }, { target: page.body, pointerId: 9, buttons: 0 }));");
        Assert.False(host.Go(20_000).Is("isFaded()"));
    }

    // CTL-6.1 to 6.5.

    [Fact]
    public void A_fade_draws_nothing_moves_nothing_and_tells_the_page_nothing()
    {
        var host = Faded(before: """
            var covered = [], setScene = S.set; S.set = function (scene, what) { if (what.covered) covered.push(what.covered.join()); return setScene.apply(this, arguments); };
            """).Run("""
            button.up.getBoundingClientRect = function () { return { left: 970, top: 28, right: 1002, bottom: 228, width: 32, height: 200 }; };
            host.select(1, 'src/api.cs');
            """).Go(5000).Run("covered = []; world.sizes.act();").Go(1000);
        Assert.Equal("960,8,992,208", host.Text("covered.join(' ')"));

        host.Run("var draws = drawing.draws, view = JSON.stringify(drawing.at); reports = []; calls = [];");
        for (var i = 0; i < 40; i++)
            host.Run("moves();").Go(100);
        Assert.False(host.Is("isFaded()"));
        host.Go(5000);
        Assert.True(host.Is("isFaded()"));
        Assert.Equal([0, 0, 0, 0, 0], host.Get<int[]>("[drawing.draws - draws, reports.length, calls.length, world.timers.size, world.frames.size]"));

        // The names keep their places too: faded tools cover as much as visible ones.
        host.Run("world.sizes.act();").Go(1000);
        Assert.Equal("960,8,992,208 960,8,992,208", host.Text("covered.join(' ')"));
        Assert.True(host.Is("drawing.draws > draws && JSON.stringify(drawing.at) === view"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("moves();")]
    [InlineData("moves(button);")]
    [InlineData("press(place(), { pointerType: 'touch' });")]
    public void After_the_end_no_timer_no_listener_and_no_mark_is_left(string before)
    {
        var host = Faded().Run(before + "var stage = parts.stage; host.dispose();");
        Assert.Equal([0, 0, 0], host.Get<int[]>("[world.listeners, world.timers.size, Object.keys(stage.attributes).length]"));

        host.Run("moves(); focus(button); key('f'); window.fire('blur');").Go(5000);
        Assert.Equal([0, 0], host.Get<int[]>("[world.timers.size, Object.keys(stage.attributes).length]"));
    }

    [Fact]
    public void A_new_map_on_the_same_stage_begins_with_visible_tools()
    {
        var host = Faded().Run("""
            var stage = parts.stage, ask = root.querySelector;
            root.querySelector = function (s) { return s === '[data-activity="stage"]' ? parts.stage = stage : ask(s); };
            host.dispose(); server.data.manifest.contextId = 2; gmMount(2);
            """).Go(400);
        Assert.Equal((true, "open", false), (host.Is("parts.stage === stage"), host.Text("last().phase"), host.Is("isFaded()")));
        Assert.True(host.Go(3000).Is("isFaded()"));
    }

    // STR-4.9.

    [Fact]
    public void The_button_of_the_theatre_mode_neither_shows_the_tools_nor_hides_them()
    {
        var host = Faded().Run("host.setTheatre(false);").Go(500);
        Assert.True(host.Is("isFaded()"));

        host.Run("moves(); host.setTheatre(true);");
        FadesFromNow(host);
    }
}
