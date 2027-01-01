namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// When the preview of the map (the minimap) is visible (<c>activity-host.js</c> with <c>activity-fade.js</c>). The mark on the stage says that it is faded, and
/// <c>hidden</c> says that nobody needs it, because the whole map is in view. A faded preview takes no cursor in a browser, so no test sends it one, except in a drag:
/// the pointer of a drag is captured and goes on.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ActivityPreviewFadeScriptTests
{
    private const int JustBefore = 2992, OneFrame = 16;

    /// <summary>`marks`: each time the preview was faded (true) or shown (false). `away`: a place on the map without anything. `file`: a file on the map.</summary>
    private const string Helpers = """
        var marks = [], steps = 0, touch = { pointerType: 'touch' }, two = { pointerType: 'touch', pointerId: 2 }, away = { x: 5, y: 690 };
        function isFaded() { return 'data-activity-preview-faded' in parts.stage.attributes; }
        function isHidden() { return 'hidden' in parts.minimap.attributes; }
        function watchMarks() {
            var stage = parts.stage, set = stage.toggleAttribute;
            stage.toggleAttribute = function (name, on) { if (name === 'data-activity-preview-faded') marks.push(on); return set.apply(this, arguments); };
        }
        function moves() { steps++; move({ x: away.x + steps % 7, y: away.y }); }
        function drags(more) { press(away, more); move({ x: away.x + 20, y: away.y - 10 }, more); }
        function drops(more) { release({ x: away.x + 20, y: away.y - 10 }, more); }
        function twice(at) { press(at); release(at); press(at); release(at); }
        function wheel(delta) { parts.stage.fire('wheel', { clientX: 400, clientY: 300, deltaY: delta, deltaMode: 0, target: parts.stage }); }
        function at(dx) { var m = middle(); return { x: m.x + (dx || 0), y: m.y }; }
        """;

    /// <summary>The map rests at a commit and follows, a part of it is in view, and the preview is faded.</summary>
    private static HostScripts Faded(string before = "")
    {
        var host = new HostScripts().Run(Helpers + before).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000).Run("host.goTo(1, 'api3');").Go(6000);
        Assert.Equal((true, false, true), (host.Is("isFaded()"), host.Is("isHidden()"), host.Is("last().isFollowing")));
        Assert.Equal([0, 0], host.Get<int[]>("[world.frames.size, world.timers.size]"));
        return host.Run("watchMarks();");
    }

    /// <summary>The person moved the map, and the cursor is not on the preview.</summary>
    private static HostScripts Shown(string how = "host.zoom(1);")
    {
        var host = Faded().Run(how).Go(500);
        Assert.Equal((false, false), (host.Is("isFaded()"), host.Is("isHidden()")));
        return host;
    }

    /// <summary>The show time begins at this moment, and not before.</summary>
    private static void FadesFromNow(HostScripts host)
    {
        Assert.False(host.Is("isFaded()"));
        Assert.False(host.Go(JustBefore).Is("isFaded()"));
        Assert.True(host.Go(OneFrame).Is("isFaded()"));
    }

    /// <summary>A selected file switches Follow on, and then the map needs no preview.</summary>
    [Fact]
    public void A_file_that_is_selected_fades_it_at_once()
    {
        var host = Shown();
        Assert.False(host.Is("last().isFollowing"));
        Assert.True(host.Run("host.select(2, 'src/web.cs');").Go(2 * OneFrame).Is("last().isFollowing && isFaded()"));
    }

    private static void Stays(HostScripts host) => Assert.False(host.Go(20_000).Is("isFaded()"));

    // CTL-4.1.

    [Fact]
    public void It_is_faded_from_the_first_moment_and_when_the_map_opens()
    {
        var host = new HostScripts("gmThree('g1', 40)").Run(Helpers + "gmMount();");
        Assert.True(host.Is("isFaded()"));
        host.Run("watchMarks();").Go(6000);
        Assert.Equal(("open", true, 0d), (host.Text("last().phase"), host.Is("isFaded()"), host.Number("marks.length")));
    }

    // CTL-4.2 and 4.4.

    [Theory]
    [InlineData("press({ x: 400, y: 300 }, touch); press({ x: 500, y: 300 }, two); move({ x: 520, y: 300 }, two);", "release({ x: 520, y: 300 }, two); release({ x: 400, y: 300 }, touch);")]
    [InlineData("drags();", "drops();")]
    [InlineData("drags(touch);", "drops(touch);")]
    [InlineData("wheel(-100);", "")]
    [InlineData("mini('pointerdown', at(20));", "mini('pointerup', at());")]
    [InlineData("mini('pointerdown', at(), 1, touch); mini('pointermove', at(20), 1, touch);", "mini('pointerup', at(), 1, touch);")]
    [InlineData("key('ArrowLeft');", "")]
    [InlineData("key('ArrowDown');", "")]
    [InlineData("key('+');", "")]
    [InlineData("key('-');", "")]
    [InlineData("host.zoom(1);", "")]
    [InlineData("host.zoom(-1);", "")]
    public void A_movement_by_hand_shows_it_and_the_show_time_begins_with_the_end_of_the_last_one(string act, string end)
    {
        var host = Faded().Run("var was = JSON.stringify(drawing.at);" + act);
        Assert.False(host.Is("isFaded()"));
        host.Run(end).Go(2000);
        Assert.True(host.Is("JSON.stringify(drawing.at) !== was && !isHidden()"));

        FadesFromNow(host.Run(act + end));
        Assert.Equal("false true", host.Text("marks.join(' ')"));
    }

    // CTL-4.3 and 4.6.

    [Theory]
    [InlineData("for (var i = 0; i < 5; i++) moves();", false)]
    [InlineData("press(away); release(away);", false)]
    [InlineData("press(away); move({ x: away.x + 2, y: away.y }); release(away);", false)] // no drag yet
    [InlineData("host.goTo(2, 'web1');", true)] // the camera follows
    [InlineData("host.replay();", true)]
    [InlineData("host.goLive(); server.data = gmThree('g2', 8); host.load();", true)]
    [InlineData("var f = gmScreen(1, 'src/api.cs'); press(f); move({ x: f.x + 40, y: f.y + 30 }); move({ x: f.x + 60, y: f.y + 30 }); release({ x: f.x + 60, y: f.y + 30 });", false)]
    [InlineData("var f = gmScreen(1, 'src/api.cs'); press(f, touch); move({ x: f.x + 40, y: f.y + 30 }, touch); page.fire('keydown', { key: 'Escape', target: page.body }); release(f, touch);", false)]
    [InlineData("host.select(2, 'src/web.cs');", false)]
    [InlineData("host.visit(3, '');", true)]
    [InlineData("twice(gmScreen(1, ''));", true)]
    [InlineData("parts.stage.clientWidth = 700; parts.stage.clientHeight = 500; world.sizes.act();", true)]
    [InlineData("key('0');", true)]
    [InlineData("host.fit();", true)]
    [InlineData("twice(away);", true)]
    [InlineData("host.resetLayout();", false)]
    public void Nothing_else_shows_it_also_not_for_one_frame(string act, bool movesTheCamera)
    {
        var host = Faded().Run("var was = JSON.stringify(drawing.at);" + act).Go(8000);
        Assert.Equal((0d, true), (host.Number("marks.length"), host.Is("isFaded()")));
        if (movesTheCamera)
            Assert.True(host.Is("JSON.stringify(drawing.at) !== was"));
    }

    [Theory]
    [InlineData("moves();")]
    [InlineData("press(away); release(away);")]
    [InlineData("host.select(2, 'src');")] // a file switches Follow on, and that fades it at once
    [InlineData("parts.stage.fire('pointerleave', point(away));")]
    [InlineData("window.fire('blur');")]
    [InlineData("key('Shift');")]
    public void What_does_not_show_it_does_not_keep_it_longer_either(string what)
    {
        var host = Faded().Run("moves(); host.zoom(1);").Go(2000).Run(what).Go(992 - OneFrame);
        Assert.False(host.Is("isFaded()"));
        Assert.True(host.Go(2 * OneFrame).Is("isFaded()"));
    }

    // CTL-4.5, 4.11 and 4.12, and the edge case of a drag that stands still.

    [Theory]
    [InlineData("mini('pointermove', at());", "moves();")]
    [InlineData("mini('pointerover', at());", "moves();")] // it came below a cursor at rest
    [InlineData("mini('pointermove', at());", "parts.stage.fire('pointerleave', point(away));")]
    [InlineData("mini('pointerdown', at());", "mini('pointerup', at());")]
    [InlineData("mini('pointerdown', at(), 1, touch);", "mini('pointerup', at(), 1, touch);")]
    [InlineData("mini('pointermove', at()); mini('pointerdown', at()); mini('pointermove', at(9));", "mini('pointerup', at()); moves();")]
    [InlineData("mini('pointerdown', at());", "mini('lostpointercapture', at());")]
    [InlineData("mini('pointerdown', at());", "mini('pointercancel', at());")]
    [InlineData("mini('pointerdown', at());", "window.fire('blur');")]
    [InlineData("mini('pointerdown', at());", "host.setShown(false);")]
    [InlineData("mini('pointermove', at());", "host.setShown(false);")]
    [InlineData("drags();", "drops();")]
    [InlineData("drags();", "key('Escape');")]
    [InlineData("drags();", "parts.stage.fire('pointercancel', point(away));")]
    [InlineData("drags();", "parts.stage.fire('lostpointercapture', point(away));")]
    [InlineData("drags();", "window.fire('blur');")]
    [InlineData("drags();", "host.setShown(false);")]
    [InlineData("press({ x: 400, y: 300 }, touch); press({ x: 500, y: 300 }, two); move({ x: 520, y: 300 }, two);", "release({ x: 520, y: 300 }, two);")]
    [InlineData("press({ x: 400, y: 300 }, touch); press({ x: 500, y: 300 }, two); move({ x: 520, y: 300 }, two);", "window.fire('blur');")]
    [InlineData("press({ x: 400, y: 300 }, touch); press({ x: 500, y: 300 }, two); move({ x: 520, y: 300 }, two);", "host.setShown(false);")]
    public void While_it_is_used_or_the_map_is_dragged_it_stays_and_the_show_time_begins_afterwards(string begin, string end)
    {
        var host = Shown().Run(begin);
        Stays(host);
        FadesFromNow(host.Run(end));
        Assert.Equal("false true", host.Text("marks.join(' ')"));
    }

    [Fact]
    public void A_drag_in_it_that_the_browser_lost_is_over_and_the_next_one_works()
    {
        foreach (var lost in new[] { "window.fire('blur');", "host.setShown(false); host.setShown(true);", "mini('lostpointercapture', at());" })
        {
            var host = Shown("mini('pointerdown', at());").Run(lost).Go(4000);
            Assert.True(host.Is("isFaded()"), lost);
            // The browser can still send its movements, as long as the button is pressed: they move nothing and show nothing.
            host.Run("var was = JSON.stringify(drawing.at); mini('pointermove', at(30)); mini('pointermove', at(40));").Go(100);
            Assert.True(host.Is("isFaded() && JSON.stringify(drawing.at) === was"), lost);

            Stays(host.Run("mini('pointerup', at()); mini('pointerdown', at(30));"));
            Assert.True(host.Is("JSON.stringify(drawing.at) !== was"), lost);
            FadesFromNow(host.Run("mini('pointerup', at());"));
        }
    }

    [Fact]
    public void Another_pointer_does_not_end_a_drag_in_it()
    {
        var host = Shown("mini('pointerdown', at(), 7, touch);");
        Stays(host.Run("mini('pointerdown', at(), 8, touch); mini('pointerup', at(), 8, touch);"));
        FadesFromNow(host.Run("mini('pointerup', at(), 7, touch);"));
    }

    /// <summary>One movement of the hand in three parts. The preview is there from the first to the last, and each part leaves no hold for the next.</summary>
    [Fact]
    public void A_drag_that_becomes_a_pinch_and_a_drag_again_neither_flickers_nor_leaves_a_hold()
    {
        var host = Faded().Run("drags(touch);").Go(2000);
        host.Run("press({ x: 500, y: 300 }, two); move({ x: 520, y: 320 }, two);").Go(5000);
        host.Run("release({ x: 520, y: 320 }, two); move({ x: 60, y: 600 }, touch);").Go(5000);
        Assert.Equal("false", host.Text("marks.join(' ')"));

        FadesFromNow(host.Run("release({ x: 60, y: 600 }, touch);"));
        Assert.Equal("false true", host.Text("marks.join(' ')"));
        FadesFromNow(host.Run("host.zoom(1);"));
    }

    [Fact]
    public void The_finger_that_is_left_of_a_pinch_holds_it_only_when_it_moves()
    {
        var host = Shown("press({ x: 400, y: 300 }, touch); press({ x: 500, y: 300 }, two); move({ x: 520, y: 300 }, two);");
        FadesFromNow(host.Run("release({ x: 520, y: 300 }, two);"));
        Stays(host.Run("move({ x: 430, y: 300 }, touch);"));
        FadesFromNow(host.Run("release({ x: 430, y: 300 }, touch);"));
    }

    // CTL-4.7 and 4.9.

    [Theory]
    [InlineData("")]
    [InlineData("mini('pointermove', at());")]
    [InlineData("mini('pointerdown', at());")]
    public void With_the_whole_map_in_view_nobody_needs_it_whatever_holds_it(string hold)
    {
        var host = Shown().Run(hold + "for (var i = 0; i < 12; i++) host.zoom(-1);").Go(OneFrame);
        Assert.Equal((true, false), (host.Is("isHidden()"), host.Is("isFaded()")));
        host.Run("for (var i = 0; i < 12; i++) host.zoom(1);").Go(OneFrame);
        Assert.Equal((false, false), (host.Is("isHidden()"), host.Is("isFaded()")));
    }

    [Fact]
    public void A_map_without_repositories_has_none()
    {
        var host = Shown().Run("server.data = gmData('g2', []); host.load();").Go(1000);
        Assert.Equal((0d, true), (host.Number("last().repositoryCount"), host.Is("isHidden()")));
    }

    [Fact]
    public void While_it_is_faded_it_goes_on_with_the_map_so_that_it_is_right_when_it_comes()
    {
        var host = Faded().Run("""
            var seen = [];
            function windowOf() { return ['x', 'y', 'width', 'height'].map(function (n) { return parts.window.attributes[n]; }); }
            function rightOf() { var t = drawing.at; return [-t.x / t.k, -t.y / t.k, 1000 / t.k, 700 / t.k]; }
            host.goTo(2, 'web1');
            """);
        for (var i = 0; i < 60; i++)
            host.Go(OneFrame).Run("if (JSON.stringify(windowOf()) !== JSON.stringify(rightOf())) throw new Error('not the view'); if (seen.indexOf(windowOf().join()) < 0) seen.push(windowOf().join());");
        Assert.True(host.Is("isFaded() && !isHidden() && seen.length > 5"));
    }

    // CTL-4.8 and 4.13. They win over a hold (CTL-4.5): "at once" is what the person asked for just now.

    [Theory]
    [InlineData("host.setFollowing(true);")]
    [InlineData("key('f');")]
    [InlineData("key('l');")]
    [InlineData("host.goLive();")]
    [InlineData("host.replay();")]
    [InlineData("host.fit();")]
    [InlineData("key('0');")]
    [InlineData("twice(away);")]
    public void To_follow_and_to_see_the_whole_map_fades_it_at_once_also_when_something_holds_it(string act)
    {
        foreach (var hold in new[] { "", "mini('pointermove', at());", "mini('pointerdown', at());", "mini('pointerdown', at(), 1, touch);" })
        {
            var host = Shown().Run("marks = [];" + hold + act).Go(2 * OneFrame);
            Assert.True(host.Is("isFaded()"), hold);
            // It takes no cursor from now on, so the browser says that the cursor at rest is on the map. That and the way of the camera change nothing.
            host.Run("parts.stage.fire('pointerover', point({ x: at().x / 2 - 10, y: at().y / 2 - 20 }));").Go(8000);
            Assert.Equal("true", host.Text("marks.join(' ')"));

            // Nothing is left of the hold.
            FadesFromNow(host.Run("mini('pointerup', at()); mini('pointerup', at(), 1, touch); host.zoom(1); host.zoom(1);"));
        }
    }

    [Theory]
    [InlineData("host.zoom(1);")]
    [InlineData("wheel(-100);")]
    [InlineData("key('ArrowLeft');")]
    [InlineData("drags(); drops();")]
    [InlineData("mini('pointerdown', at(20)); mini('pointerup', at());")]
    public void To_follow_in_the_same_frame_as_a_movement_fades_it_too(string act)
    {
        var host = Faded().Run(act + "host.setFollowing(true);").Go(2 * OneFrame);
        Assert.Equal((true, "false true"), (host.Is("isFaded()"), host.Text("marks.join(' ')")));
    }

    [Fact]
    public void To_follow_fades_it_also_while_nobody_needs_it()
    {
        var host = Shown().Run("host.first(); for (var i = 0; i < 12; i++) host.zoom(-1);").Go(100);
        Assert.Equal((true, false), (host.Is("isHidden()"), host.Is("isFaded()")));
        host.Run("host.setFollowing(true);").Go(2 * OneFrame);
        Assert.Equal((true, true), (host.Is("isHidden()"), host.Is("isFaded()")));
    }

    [Fact]
    public void A_drag_of_the_map_gives_way_to_following_and_holds_again_when_it_goes_on()
    {
        var host = Shown("drags();").Run("key('f');").Go(2 * OneFrame);
        Assert.True(host.Is("isFaded()"));
        Assert.True(host.Go(5000).Is("isFaded()"));

        Stays(host.Run("move({ x: away.x + 60, y: away.y - 40 });"));
        FadesFromNow(host.Run("release({ x: away.x + 60, y: away.y - 40 });"));
    }

    /// <summary>The pointer of a drag is captured: the browser goes on sending it to the preview, although that takes no other one.</summary>
    [Theory]
    [InlineData("undefined", "moves();")]
    [InlineData("touch", "")]
    public void A_drag_in_it_gives_way_too_and_only_its_next_movement_brings_it_back(string kind, string leave)
    {
        foreach (var act in new[] { "key('f');", "host.fit();" })
        {
            var host = Shown().Run($"var how = {kind}, m = at(); mini('pointermove', m, 1, how); mini('pointerdown', m, 1, how); mini('pointermove', m, 1, how); {act}").Go(2 * OneFrame);
            Assert.True(host.Is("isFaded()"), act);
            // At the same place, because something changed below the cursor.
            Assert.True(host.Run("if (!how) { mini('pointerover', m); parts.stage.fire('pointermove', point(m, { target: parts.minimap, clientX: m.x / 2, clientY: m.y / 2 })); }").Go(3000).Is("isFaded()"), act);

            Stays(host.Run("mini('pointermove', { x: m.x + 40, y: m.y }, 1, how);"));
            FadesFromNow(host.Run("mini('pointerup', m, 1, how);" + leave));
        }
    }

    [Fact]
    public void A_drag_that_brought_it_back_with_one_movement_leaves_the_cursor_on_it()
    {
        var host = Shown().Run("var m = at(); mini('pointermove', m); mini('pointerdown', m); host.fit();").Go(500);
        host.Run("mini('pointermove', { x: m.x + 40, y: m.y }); mini('pointerup', { x: m.x + 40, y: m.y });");
        Stays(host);
        FadesFromNow(host.Run("moves();"));
    }

    [Fact]
    public void A_cursor_that_lies_where_it_comes_back_holds_it()
    {
        var host = Shown().Run("var m = at(); mini('pointermove', m); key('f');").Go(3000);
        Assert.True(host.Is("isFaded()"));
        // A key shows it, and the browser says that it is below the cursor now.
        Stays(host.Run("key('ArrowLeft'); mini('pointerover', m);"));
        FadesFromNow(host.Run("moves();"));
    }

    // CTL-6.1 to 6.5.

    [Fact]
    public void A_fade_draws_nothing_moves_nothing_and_tells_the_page_nothing()
    {
        var host = Faded("""
            var covered = [], setScene = S.set; S.set = function (scene, what) { if (what.covered) covered.push(what.covered.join()); return setScene.apply(this, arguments); };
            """).Run("""
            parts.minimap.getBoundingClientRect = function () { return { left: 830, top: 580, right: 1002, bottom: 712, width: 172, height: 132 }; };
            host.select(1, 'src/api.cs'); host.zoom(1);
            """).Go(2000).Run("covered = []; world.sizes.act();").Go(500);
        Assert.False(host.Is("isFaded()"));
        Assert.Contains("820,560,992,692", host.Text("covered.join(' ')"), StringComparison.Ordinal);

        host.Run("var draws = drawing.draws, view = JSON.stringify(drawing.at), names = covered[covered.length - 1]; reports = []; calls = [];").Go(6000);
        Assert.True(host.Is("isFaded()"));
        Assert.Equal([0, 0, 0, 0, 0], host.Get<int[]>("[drawing.draws - draws, reports.length, calls.length, world.timers.size, world.frames.size]"));

        // The names keep their places too: a faded preview covers as much as a visible one.
        host.Run("covered = []; world.sizes.act();").Go(1000);
        Assert.True(host.Is("covered.length > 0 && covered.every(function (c) { return c === names; }) && JSON.stringify(drawing.at) === view"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("host.zoom(1);")]
    [InlineData("drags();")]
    [InlineData("mini('pointerdown', at()); mini('pointermove', at(9));")]
    public void After_the_end_no_timer_no_listener_and_no_mark_is_left(string before)
    {
        var host = Faded().Run(before + "var stage = parts.stage; host.dispose();");
        Assert.Equal([0, 0, 0], host.Get<int[]>("[world.listeners, world.timers.size, Object.keys(stage.attributes).length]"));
        host.Run("moves(); key('+'); window.fire('blur');").Go(5000);
        Assert.Equal([0, 0], host.Get<int[]>("[world.timers.size, Object.keys(stage.attributes).length]"));
    }

    [Fact]
    public void A_new_map_on_the_same_stage_begins_with_a_faded_preview()
    {
        var host = Shown().Run("""
            var stage = parts.stage, ask = root.querySelector;
            root.querySelector = function (s) { return s === '[data-activity="stage"]' ? parts.stage = stage : ask(s); };
            host.dispose(); server.data.manifest.contextId = 2; gmMount(2);
            """);
        Assert.Equal((true, true), (host.Is("parts.stage === stage"), host.Is("isFaded()")));
        host.Go(3500);
        Assert.Equal(("open", true), (host.Text("last().phase"), host.Is("isFaded()")));
    }
}
