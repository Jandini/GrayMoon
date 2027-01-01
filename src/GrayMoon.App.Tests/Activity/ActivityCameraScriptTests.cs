namespace GrayMoon.App.Tests.Activity;

/// <summary>What part of the map is in view (<c>activity-camera.js</c>): framing, movement, and when it stays where it is.</summary>
[Trait("Category", "Slow")]
public sealed class ActivityCameraScriptTests
{
    [Fact]
    public void A_look_at_something_leaves_following_on_and_the_next_target_is_followed()
    {
        var scripts = Camera(", reducedMotion: true").Run("""
            var a = box(0, 0, 50), b = box(2500, 1500, 50);
            C.target(c, a, 0); C.look(c, b, 10); var there = c.view.cx > 1000 && c.following;
            C.target(c, a, 20); var back = c.view.cx < 1000;
            C.look(c, b, 30); C.setFollowing(c, false, 40); C.setFollowing(c, true, 50); var again = c.view.cx < 1000;
            """);

        Assert.True(scripts.Is("there && back && again && !C.look(c, null, 60)"));
    }

    [Theory]
    [InlineData("C.target(c, a, 0);")]
    [InlineData("C.overview(c, 0);")]
    public void What_is_looked_at_stays_until_the_playback_shows_something_else(string shown)
    {
        var scripts = Camera().Run($$"""
            var a = box(-2000, -1000, 50), b = box(2500, 1500, 50); {{shown}} var t = rest(0);
            C.look(c, b, t); t = rest(t); C.resize(c, 1200, 800, insets, t); t = rest(t);
            C.setWorld(c, { left: -3100, top: -2000, right: 3000, bottom: 2000 }, t); t = rest(t);
            var stayed = Math.abs(c.view.cx - 2500) < 400 && c.following;
            C.target(c, a, t); t = rest(t); C.resize(c, 1000, 700, insets, t); rest(t); var followed = c.view.cx < 0;
            """);
        Assert.True(scripts.Is("stayed && followed"));
    }

    /// <summary>The whole map stays whole when it gets larger, and the next target is followed. A camera that stays is moved by nothing else than a target.</summary>
    [Fact]
    public void The_whole_map_that_is_looked_at_grows_and_a_camera_that_stays_does_not_move()
    {
        var scripts = Camera().Run("""
            var a = box(-2000, -1000, 50), larger = { left: -9000, top: -6000, right: 9000, bottom: 6000 };
            C.target(c, a, 0); var t = rest(0); C.lookAtWhole(c, t); t = rest(t); var whole = c.view.k;
            C.setWorld(c, larger, t); t = rest(t); var grew = c.view.k < whole / 2 && c.following;
            C.target(c, a, t); t = rest(t); var followed = c.view.cx < 0;
            C.overview(c, t); t = rest(t); C.stay(c); var before = view().join();
            C.setWorld(c, { left: -20000, top: -9000, right: 20000, bottom: 9000 }, t); C.resize(c, 700, 500, insets, t); t = rest(t); var stayed = view().join() === before && c.following;
            C.target(c, a, t); t = rest(t); var goes = view().join() !== before;
            """);
        Assert.Equal("true true true true", scripts.Text("[grew, followed, stayed, goes].join(' ')"));
    }

    [Fact]
    public void A_look_arrives_also_when_following_is_switched_off_on_the_way()
    {
        var scripts = Camera().Run("""
            var a = box(-2000, -1000, 50), b = box(2500, 1500, 50); C.target(c, a, 0); var t = rest(0);
            C.look(c, b, t); C.update(c, t + 100); C.setFollowing(c, false, t + 104); rest(t + 104); var arrived = Math.abs(c.view.cx - 2500) < 400;
            C.follow(c, t += 30000); C.update(c, t + 100); C.setFollowing(c, false, t + 104); rest(t + 104); var stopped = c.view.cx > 0;
            """);
        Assert.True(scripts.Is("arrived && stopped"));
    }

    private static ActivityScripts Camera(string options = "") => PlaybackScripts.Create().Run($$"""
        var insets = { left: 0, top: 40, right: 360, bottom: 90 }, c = C.create({ width: 1600, height: 900, insets: insets {{options}} });
        C.setWorld(c, { left: -3000, top: -2000, right: 3000, bottom: 2000 }, 0);
        function box(x, y, r) { return { left: x - r, top: y - r, right: x + r, bottom: y + r }; }
        function inside(b) { var t = C.transformOf(c); return b.left * t.k + t.x >= insets.left && b.right * t.k + t.x <= 1600 - insets.right && b.top * t.k + t.y >= insets.top && b.bottom * t.k + t.y <= 900 - insets.bottom; }
        function view() { return [c.view.cx, c.view.cy, c.view.k]; }
        // Moves on until it rests; returns the end time. `each` sees every frame.
        function rest(from, each) { for (var t = from; t < from + 20000; t += 4) { var r = C.update(c, t); if (each) each(t); if (!r.moving) return t; } return Infinity; }
        // The largest speeds and changes of speed between frames of `ms`, and the largest factor by which the zoom changed within 0.2 s.
        function watch(ms) {
            var last = null, before = null, logs = [], w = { pan: 0, zoom: 0, jerk: 0, least: Infinity, factor: 1 };
            w.see = function () {
                var v = view();
                if (last) {
                    var k = Math.max(v[2], last[2]), speed = [(v[0] - last[0]) * k / ms * 1000, (v[1] - last[1]) * k / ms * 1000, Math.log(v[2] / last[2]) / ms * 1000];
                    w.pan = Math.max(w.pan, Math.hypot(speed[0], speed[1]) / 1600); w.zoom = Math.max(w.zoom, Math.abs(speed[2]));
                    if (before) w.jerk = Math.max(w.jerk, Math.hypot(speed[0] - before[0], speed[1] - before[1]) / 1600, Math.abs(speed[2] - before[2]) / 4);
                    before = speed;
                }
                last = v; w.least = Math.min(w.least, v[2]);
                logs.push(Math.log(v[2])); if (logs.length > 200 / ms + 1) logs.shift();
                w.factor = Math.max(w.factor, Math.exp(Math.abs(logs[logs.length - 1] - logs[0])));
            };
            return w;
        }
        """);

    [Theory]
    [InlineData("box(-2500, 1500, 5)")] // one file
    [InlineData("box(400, -300, 120)")] // a folder
    [InlineData("{ left: -2800, top: -50, right: 2600, bottom: 60 }")] // scattered
    [InlineData("{ left: -3000, top: -2000, right: 3000, bottom: 2000 }")] // everything
    [InlineData("{ left: 7, top: 7, right: 7, bottom: 7 }")] // no size at all
    public void The_target_is_inside_the_insets_with_room_for_labels(string bounds)
    {
        var scripts = Camera().Run($"var b = {bounds}; C.target(c, b, 0); rest(0); var t = C.transformOf(c);");

        Assert.True(scripts.Is("inside(b)"));
        Assert.True(scripts.Is("b.left * t.k + t.x >= 40 && 1600 - 360 - (b.right * t.k + t.x) >= 40 && b.top * t.k + t.y - 40 >= 25 && 900 - 90 - (b.bottom * t.k + t.y) >= 25"));
        Assert.InRange(scripts.Number("c.view.k"), 0.01, 2.5);
    }

    [Fact]
    public void A_far_target_is_reached_by_zooming_out_panning_and_zooming_in_without_a_jump()
    {
        var scripts = Camera().Run("""
            C.target(c, box(-2700, -1700, 40), 0); var start = rest(0); var near = c.view.k;
            C.target(c, box(2700, 1700, 40), start); var w = watch(4), end = rest(start, w.see);
            """);

        Assert.InRange(scripts.Number("w.least / near"), 0, 0.5);
        Assert.InRange(scripts.Number("w.pan"), 0.5, 2.05);
        Assert.InRange(scripts.Number("w.zoom / C.ZOOM_LIMIT"), 0.5, 1.02);
        Assert.InRange(scripts.Number("w.jerk"), 0, 0.12);
        Assert.InRange(scripts.Number("end - start"), 450, 4000);
        Assert.True(scripts.Is("inside(box(2700, 1700, 40)) && !C.isMoving(c)"));
    }

    [Theory]
    [InlineData(80)]
    [InlineData(300)]
    [InlineData(700)]
    [InlineData(1100)]
    public void A_new_target_on_the_way_goes_on_from_the_same_place_and_speed(int after)
    {
        var scripts = Camera().Run($$"""
            C.target(c, box(-2700, -1700, 40), 0); var start = rest(0), w = watch(4), t = start;
            C.target(c, box(2700, 1700, 40), start);
            for (; t < start + {{after}}; t += 4) { C.update(c, t); w.see(); }
            C.target(c, box(-2700, 1700, 60), t); C.update(c, t); w.see(); t += 4;
            for (var i = 0; i < 40; i++, t += 4) { C.update(c, t); w.see(); }
            C.target(c, box(2700, -1700, 60), t); rest(t, w.see);
            """);

        Assert.InRange(scripts.Number("w.jerk"), 0, 0.2);
        Assert.InRange(scripts.Number("w.pan"), 0.5, 3);
        Assert.InRange(scripts.Number("w.zoom"), 0.5, 6);
        Assert.True(scripts.Is("inside(box(2700, -1700, 60)) && !C.isMoving(c)"));
    }

    [Fact]
    public void The_way_depends_on_the_time_and_not_on_the_frames()
    {
        var scripts = PlaybackScripts.Create().Run("""
            function at(frames) { var c = C.create({ width: 1600, height: 900 }); C.setWorld(c, { left: -3000, top: -2000, right: 3000, bottom: 2000 }, 0);
                C.target(c, { left: 1000, top: 1000, right: 1100, bottom: 1100 }, 0); frames.forEach(function (t) { C.update(c, t); }); return JSON.stringify(c.view); }
            """);

        Assert.True(scripts.Is("at([200]) === at([16, 17, 90, 200])"));
    }

    [Fact]
    public void Targets_in_view_change_nothing()
    {
        var scripts = Camera().Run("C.target(c, box(500, 500, 150), 0); var t = rest(0), v = JSON.stringify(view()); C.target(c, box(450, 560, 80), t); var moved = C.isMoving(c); C.target(c, box(540, 470, 90), t + 500); C.update(c, t + 5000);");

        Assert.False(scripts.Is("moved || C.isMoving(c)"));
        Assert.Equal(scripts.Text("v"), scripts.Text("JSON.stringify(view())"));
    }

    [Theory]
    [InlineData("box(100, 50, 200)")] // 1.9 times smaller than alone
    [InlineData("box(-100, -50, 175)")] // 2.1 times
    public void A_change_in_view_that_is_too_small_to_read_is_gone_to(string change)
    {
        var scripts = Camera().Run($$"""
            C.target(c, box(0, 0, 375), 0); var t = rest(0), b = {{change}}, wasIn = inside(b), was = c.view.k; C.target(c, b, t + 5000); var moved = C.isMoving(c); rest(t + 5000);
            """);

        Assert.True(scripts.Is("wasIn && moved && inside(b)"));
        Assert.True(scripts.Is("c.view.k > was * 1.2 && C.frame(c, b).k / c.view.k <= 1.5001"));
    }

    [Theory]
    [InlineData(1500, 8, 0.6)] // no time to come near to every one of them: every second is shown nearer than the whole map
    [InlineData(3000, 16, 2.4)]
    public void After_changes_in_many_places_it_still_goes_to_each_of_them(int apart, int near, double zoom)
    {
        // Every place comes again after four targets. That is no swinging, and the whole map must not stay in view for it.
        var scripts = Camera().Run(FormattableString.Invariant($$"""
            var places = [box(-1500, -900, 60), box(1500, -900, 60), box(1500, 900, 60), box(-1500, 900, 60)], near = 0, out = 0;
            for (var i = 0; i < 16; i++) { var b = places[i % 4]; C.target(c, b, i * {{apart}}, {{apart}}); for (var t = i * {{apart}}; t < (i + 1) * {{apart}}; t += 16) C.update(c, t); if (!inside(b)) out++; if (c.view.k >= {{zoom}}) near++; }
            """));

        Assert.Equal(0, scripts.Number("out"));
        Assert.InRange(scripts.Number("near"), near, 16);
    }

    [Theory]
    [InlineData(1500)]
    [InlineData(3000)]
    [InlineData(6000)] // the lowest speed, with large commits
    public void A_whole_repository_and_a_file_in_it_in_turn_stay_in_view_together(int apart)
    {
        var scripts = Camera().Run($$"""
            var wide = box(0, 0, 900), small = box(500, 300, 60), t = 0, moves = 0;
            function show(b) { C.target(c, b, t); if (C.isMoving(c)) moves++; for (var end = t + {{apart}}; t < end; t += 20) C.update(c, t); }
            show(wide); show(small); var near = c.view.k; show(wide); var back = c.view.k; moves = 0;
            for (var i = 0; i < 6; i++) show(i % 2 ? wide : small);
            var held = moves; show(small); show(box(530, 320, 60));
            """);

        Assert.True(scripts.Is("near > 1.6 && back < 0.6"));
        Assert.Equal(0, scripts.Number("held"));
        Assert.True(scripts.Is("c.view.k > 1.6 && inside(box(530, 320, 60))")); // the work stays at the small place now
    }

    [Theory]
    [InlineData(1500)]
    [InlineData(1800)]
    [InlineData(3000)]
    [InlineData(6000)]
    public void The_way_back_is_held_at_every_pace_and_a_round_trip_is_not(int apart)
    {
        var scripts = Camera().Run($$"""
            var a = box(-1500, 0, 60), b = box(1500, 0, 60), d = box(0, 1500, 60);
            function after(list) { c = C.create({ width: 1600, height: 900, insets: insets }); C.setWorld(c, { left: -3000, top: -2000, right: 3000, bottom: 2000 }, 0); var t = 0; list.forEach(function (x) { C.target(c, x, t, {{apart}}); for (var end = t + {{apart}}; t < end; t += 20) C.update(c, t); }); }
            after([a, b, a]); var isHeld = inside(a) && inside(b); after([a, b, a, b]); isHeld = isHeld && inside(a) && inside(b);
            after([a, b, d, a]);
            """);

        Assert.True(scripts.Is("isHeld"));
        Assert.True(scripts.Is("inside(a) && !inside(b)"));
        if (apart >= 3000) Assert.True(scripts.Is("!inside(d) && c.view.k > 1.6")); // sooner there is no time to come so near
    }

    [Fact]
    public void Following_again_on_the_way_goes_to_the_target_of_now_without_a_jump()
    {
        var scripts = Camera().Run("""
            C.target(c, box(-2500, -1500, 40), 0); var w = watch(4), t = 0;
            for (; t < 300; t += 4) { C.update(c, t); w.see(); }
            C.setFollowing(c, false, t); for (; t < 400; t += 4) { C.update(c, t); w.see(); }
            var stops = C.isMoving(c); C.target(c, box(2500, 1500, 40), t); C.setFollowing(c, true, t); rest(t, w.see);
            """);

        Assert.True(scripts.Is("stops && c.following && inside(box(2500, 1500, 40)) && c.view.k > 1.6"));
        Assert.InRange(scripts.Number("w.jerk"), 0, 0.2);
    }

    [Fact]
    public void Wide_changes_that_only_touch_an_earlier_one_are_another_place()
    {
        // The third one meets the first at a corner. That is not the way back, and all three together would show none of them well.
        var scripts = Camera().Run("""
            var last = { left: -1000, top: 300, right: -300, bottom: 700 };
            C.target(c, { left: -1600, top: 0, right: -900, bottom: 400 }, 0); rest(0); C.target(c, { left: 1500, top: -1200, right: 2200, bottom: -800 }, 1500); rest(1500); C.target(c, last, 3100); rest(3100);
            """);

        Assert.True(scripts.Is("inside(last) && C.frame(c, last).k / c.view.k <= 1.5001"));
    }

    [Theory]
    [InlineData(300, 2)] // neighbours
    [InlineData(4000, 3)] // far apart: it went there and back before it knew
    public void Two_targets_in_turn_do_not_make_it_swing(int distance, int most)
    {
        var scripts = Camera().Run($$"""
            var moves = 0, a = box(-{{distance}} / 2, 0, 60), b = box({{distance}} / 2, 30, 60);
            for (var i = 0; i < 30; i++) { var was = JSON.stringify(view()); C.target(c, i % 2 ? b : a, i * 1500); for (var t = i * 1500; t < (i + 1) * 1500; t += 50) C.update(c, t); if (JSON.stringify(view()) !== was) moves++; }
            """);

        Assert.InRange(scripts.Number("moves"), 1, most + 1); // the last move can take longer than one target lasts
        Assert.True(scripts.Is("inside(a) && inside(b)"));
        // Later one of them is looked at closely again.
        Assert.True(scripts.Is("(C.target(c, a, 60000), rest(60000), c.view.k > 1.5 && inside(a))"));
    }

    [Fact]
    public void A_person_who_moves_the_map_is_not_moved_until_follow()
    {
        var scripts = Camera().Run("""
            C.target(c, box(1000, 1000, 50), 0); C.update(c, 200); C.panBy(c, 30, -20); var v = JSON.stringify(view());
            C.target(c, box(-2000, 0, 50), 300); C.overview(c, 400); C.target(c, box(-2000, 900, 50), 500); C.update(c, 9000);
            var stayed = JSON.stringify(view()) === v && !C.isMoving(c) && !c.following;
            C.follow(c, 9000); rest(9000);
            """);

        Assert.True(scripts.Is("stayed"));
        Assert.True(scripts.Is("c.following && inside(box(-2000, 900, 50))"));
    }

    [Fact]
    public void At_the_end_it_shows_everything_only_when_it_follows()
    {
        var scripts = Camera().Run("""
            var all = { left: -3000, top: -2000, right: 3000, bottom: 2000 }, first = inside(all);
            C.target(c, box(0, 0, 30), 0); var t = rest(0), near = inside(all); C.overview(c, t); t = rest(t); var end = inside(all);
            C.zoomAt(c, 800, 450, 4); C.overview(c, t); rest(t); var free = inside(all); C.follow(c, t); rest(t);
            """);

        Assert.True(scripts.Is("first && !near && end && !free && inside(all)"));
    }

    [Theory]
    [InlineData(300, 200, 2)]
    [InlineData(1599, 899, 0.5)]
    [InlineData(10, 700, 1000)] // more than the limit
    [InlineData(500, 450, 0.00001)]
    public void Zoom_keeps_what_is_under_the_pointer(int x, int y, double factor)
    {
        var scripts = Camera().Run(FormattableString.Invariant($$"""
            C.zoomAt(c, 800, 400, 3); function under() { var t = C.transformOf(c); return [({{x}} - t.x) / t.k, ({{y}} - t.y) / t.k]; }
            var a = under(), k = c.view.k; C.zoomAt(c, {{x}}, {{y}}, {{factor}}); var b = under(), l = C.limits(c);
            """));

        Assert.InRange(scripts.Number("Math.hypot(a[0] - b[0], a[1] - b[1])"), 0, 1e-6);
        Assert.True(scripts.Is("c.view.k !== k && c.view.k >= l.min && c.view.k <= l.max && !c.following"));
        Assert.True(scripts.Is("(k = c.view.k, C.zoomAt(c, 1, 1, 0), C.zoomAt(c, 1, 1, NaN), c.view.k === k)"));
    }

    [Fact]
    public void Panning_goes_with_the_hand_and_never_loses_the_map()
    {
        var scripts = Camera().Run("C.zoomAt(c, 800, 450, 5); var t = C.transformOf(c); C.panBy(c, 25, -10); var u = C.transformOf(c); C.panBy(c, 1e7, -1e7);");

        Assert.InRange(scripts.Number("Math.hypot(u.x - t.x - 25, u.y - t.y + 10)"), 0, 1e-6);
        // The middle of what nothing covers, 620 and 425, is then a corner of the map.
        var corner = scripts.Get<double[]>("(t = C.transformOf(c), [(620 - t.x) / t.k, (425 - t.y) / t.k])");
        Assert.Equal(-3000, corner[0], 6);
        Assert.Equal(2000, corner[1], 6);
    }

    [Fact]
    public void Fit_and_focus_are_choices_of_the_person()
    {
        var scripts = Camera().Run("C.focus(c, box(900, 900, 20), 0); var t = rest(0), close = inside(box(900, 900, 20)) && c.view.k > 1 && !c.following; C.fit(c, t); rest(t);");

        Assert.True(scripts.Is("close && !c.following && inside({ left: -3000, top: -2000, right: 3000, bottom: 2000 })"));
    }

    [Fact]
    public void With_reduced_motion_nothing_travels()
    {
        var scripts = Camera(", reducedMotion: true").Run("C.target(c, box(-2000, 900, 50), 0); var r = C.update(c, 0);");
        Assert.True(scripts.Is("!r.moving && inside(box(-2000, 900, 50))"));

        // Switched on while it moves.
        Assert.True(Camera().Is("(C.target(c, box(-2000, 900, 50), 0), C.update(c, 100), C.setReducedMotion(c, true), !C.update(c, 101).moving && inside(box(-2000, 900, 50)))"));
    }

    [Fact]
    public void At_rest_means_at_rest()
    {
        var scripts = Camera().Run("""
            C.target(c, box(700, 100, 50), 0); var t = rest(0), v = JSON.stringify(view()), still = true;
            for (var i = 0; i < 100; i++) { var r = C.update(c, t + i * 37); still = still && !r.moving && JSON.stringify(view()) === v; }
            C.target(c, box(700, 100, 50), t + 5000); C.target(c, box(700, 100, 50), t + 20000);
            """);

        Assert.True(scripts.Is("still && !C.isMoving(c)"));
        // Asking for the view that is there is no movement either.
        Assert.True(scripts.Is("(C.fit(c, 50000), rest(50000), C.fit(c, 60000), C.follow(c, 60000), rest(60000), C.overview(c, 70000), rest(70000), C.overview(c, 80000), !C.isMoving(c))"));
    }

    [Fact]
    public void A_new_size_keeps_the_middle_and_a_followed_target_in_view()
    {
        var scripts = Camera().Run("""
            C.target(c, box(700, 100, 200), 0); C.update(c, 150); var mid = view(), moving = C.isMoving(c); C.resize(c, 1300, 800, insets, 150); var after = view();
            rest(150); C.resize(c, 0, 0, insets, 9000); var hidden = c.width;
            var free = Camera2(); function Camera2() { C.panBy(c, 0, 0); var v = JSON.stringify(view()); C.resize(c, 700, 500, { right: 200 }, 9000); C.update(c, 20000); return JSON.stringify(view()) === v; }
            C.follow(c, 20000); rest(20000); var t = C.transformOf(c);
            """);

        Assert.True(scripts.Is("moving && mid[0] === after[0] && mid[1] === after[1] && mid[2] === after[2]"));
        Assert.Equal(1300, scripts.Number("hidden"));
        Assert.True(scripts.Is("free"));
        Assert.True(scripts.Is("900 * t.k + t.x <= 500 && 500 * t.k + t.x >= 0"));
    }

    [Fact]
    public void A_stored_view_comes_back_and_a_broken_one_is_refused()
    {
        var scripts = Camera().Run("var ok = C.restore(c, { cx: 5, cy: 6, k: 1.25 }, false), v = view(), bad = [null, {}, { cx: NaN, cy: 0, k: 1 }, { cx: 0, cy: 0, k: -1 }, { cx: 0, cy: 0, k: Infinity }].map(function (x) { return C.restore(c, x, true); });");

        Assert.True(scripts.Is("ok && !c.following"));
        Assert.Equal([5, 6, 1.25], scripts.Get<double[]>("view()"));
        Assert.DoesNotContain(true, scripts.Get<bool[]>("bad"));
    }

    private const string World = "{ left: -3000, top: -2000, right: 3000, bottom: 2000 }";

    [Theory]
    [InlineData("C.focus(c, box(900, 900, 20), t)", "box(900, 900, 20)", false)]
    [InlineData("C.fit(c, t)", World, false)]
    [InlineData("C.target(c, box(900, 900, 20), t)", "box(900, 900, 20)", true)]
    [InlineData("C.overview(c, t)", World, true)]
    public void A_new_size_on_the_way_changes_the_end_and_not_the_wish(string wish, string bounds, bool follows)
    {
        var scripts = Camera().Run($$"""
            C.target(c, box(-2500, -1500, 30), 0); var t = rest(0), w = watch(4); if (!{{(follows ? "true" : "false")}}) C.setFollowing(c, false, t);
            {{wish}}; for (var i = 0; i < 100; i++, t += 4) { C.update(c, t); w.see(); }
            t -= 4; var at = view(); insets = { left: 0, top: 20, right: 900, bottom: 60 }; C.resize(c, 1600, 700, insets, t); var same = JSON.stringify(at) === JSON.stringify(view()), moving = C.isMoving(c), end = rest(t + 4, w.see);
            var held = JSON.stringify(view()); C.update(c, end + 9000);
            """);

        Assert.True(scripts.Is("same && moving && end < t + 7000"));
        Assert.InRange(scripts.Number("w.jerk"), 0, 0.2); // the speed went on
        Assert.True(scripts.Is($"(function () {{ var u = C.transformOf(c), b = {bounds}; return b.left * u.k + u.x >= 0 && b.right * u.k + u.x <= 700 && b.top * u.k + u.y >= 20 && b.bottom * u.k + u.y <= 640; }})()"));
        Assert.Equal(follows, scripts.Is("c.following"));
        Assert.True(scripts.Is("held === JSON.stringify(view())"));
    }

    [Fact]
    public void Many_new_sizes_on_the_way_do_not_stop_it()
    {
        // The edge of the window under the hand: a size with every frame.
        var scripts = Camera().Run("C.focus(c, box(900, 900, 20), 0); for (var t = 0; t < 400; t += 16) { C.update(c, t); C.resize(c, 1600 - t, 900, insets, t); } var end = rest(t), u = C.transformOf(c);");

        Assert.True(scripts.Is("end < 8000 && c.view.k > 2 && 880 * u.k + u.x >= 0 && 920 * u.k + u.x <= c.width - 360"));
    }

    [Theory]
    [InlineData("C.focus(c, far, 0)", "far")]
    [InlineData("C.target(c, far, 0)", "far")]
    public void Many_new_sizes_do_not_slow_it_down(string wish, string bounds)
    {
        // A panel slides in for 800 ms, a size with every frame. The way covered then is compared with that of a camera nobody disturbs.
        var scripts = Camera().Run($$"""
            var far = box(2600, 1600, 20), calm = 0, start = view();
            function way() { var v = view(); return Math.hypot(v[0] - start[0], v[1] - start[1]) / Math.hypot(2600 - start[0], 1600 - start[1]); }
            {{wish}}; for (var t = 0; t <= 800; t += 16) C.update(c, t); calm = way(); var calmEnd = rest(t);
            c = C.create({ width: 1600, height: 900, insets: insets }); C.setWorld(c, {{World}}, 0);
            {{wish}}; var w = watch(16); for (t = 0; t <= 800; t += 16) { C.resize(c, 1600, 900, { left: 0, top: 40, right: 360 + t / 4, bottom: 90 }, t); C.update(c, t); w.see(); } var sized = way();
            insets.right = 560; var end = rest(t);
            """);

        Assert.InRange(scripts.Number("calm"), 0.2, 0.95);
        Assert.InRange(scripts.Number("sized / calm"), 0.85, 1.15);
        Assert.True(scripts.Is($"end <= calmEnd + 400 && inside({bounds})"));
        Assert.InRange(scripts.Number("w.jerk"), 0, 0.3);
    }

    [Theory]
    [InlineData(0.1, 1)]
    [InlineData(0.5, 1)]
    [InlineData(0.8, 1)]
    [InlineData(0.1, 40)] // the edge of the window under the hand
    public void A_long_way_in_a_window_that_becomes_small_ends_in_time(double part, int sizes)
    {
        var scripts = Camera().Run($$"""
            insets = {}; c = C.create({ width: 2560, height: 1400 }); C.setWorld(c, { left: -30000, top: -20000, right: 30000, bottom: 20000 }, 0); C.focus(c, box(-27000, -18000, 10), 0);
            var start = rest(0) + 4, w = watch(4); C.focus(c, box(27000, 18000, 10), start); var most = c.travel.duration;
            for (var t = start; t < start + most * {{part}}; t += 4) { C.update(c, t); w.see(); }
            for (var i = 1; i <= {{sizes}}; i++, t += 4) { C.resize(c, 2560 - 1960 * i / {{sizes}}, 1400 - 900 * i / {{sizes}}, {}, t - 4); C.update(c, t); w.see(); }
            var end = rest(t, w.see), u = C.transformOf(c);
            """);

        Assert.InRange(scripts.Number("end - t"), 1, 6000);
        Assert.InRange(scripts.Number("w.jerk"), 0, 0.2);
        Assert.True(scripts.Is("26990 * u.k + u.x >= 0 && 27010 * u.k + u.x <= 600 && 17990 * u.k + u.y >= 0 && 18010 * u.k + u.y <= 500"));
    }

    [Fact]
    public void A_new_size_just_before_the_end_does_not_make_it_jump()
    {
        var scripts = Camera().Run("C.focus(c, box(900, 900, 20), 0); var near = c.travel.duration - 40, w = watch(4); for (var t = 0; t < near; t += 4) { C.update(c, t); w.see(); } insets.right = 500; C.resize(c, 1600, 900, insets, t); var end = rest(t, w.see);");

        Assert.InRange(scripts.Number("w.jerk"), 0, 0.2);
        Assert.True(scripts.Is("end - t < 400 && inside(box(900, 900, 20))"));
    }

    [Theory]
    [InlineData("C.focus(c, box(900, 900, 20), 0)", "C.resize(c, 1600, 900, { left: 0, top: 40, right: 500, bottom: 90 }, t)", 40)]
    [InlineData("C.focus(c, box(900, 900, 20), 0)", "C.resize(c, 1600, 900, { left: 0, top: 40, right: 500, bottom: 90 }, t)", 900)]
    [InlineData("C.zoomAt(c, 800, 400, 6); C.fit(c, 0)", "C.setWorld(c, { left: -5000, top: -2000, right: 3000, bottom: 2000 }, t)", 40)]
    public void A_time_that_is_none_ends_a_turned_travel_too(string wish, string turn, int before)
    {
        foreach (var time in new[] { "NaN", "undefined", "null", "Infinity", "-Infinity" })
        foreach (var call in new[] { "C.update(c, n)", "C.resize(c, 1500, 900, insets, n)", $"C.setWorld(c, {World}, n)", "C.focus(c, box(0, 0, 20), n)", "C.fit(c, n)", "C.follow(c, n)", "C.target(c, box(0, 0, 20), n)", "C.follow(c, t + 4); C.target(c, box(0, 0, 20), n)", "C.overview(c, n)", "C.setFollowing(c, false, n)", "C.setFollowing(c, true, n)" })
        {
            var scripts = Camera().Run($$"""
                function sound(v) { return typeof v === 'number' ? Number.isFinite(v) : !v || typeof v !== 'object' || Object.keys(v).every(function (k) { return sound(v[k]); }); }
                {{wish}}; var near = c.travel.duration - {{before}}; for (var t = 0; t < near; t += 4) C.update(c, t);
                {{turn}}; C.update(c, t + 4); var n = {{time}}; {{call}}; var stored = sound(c); C.update(c, n); stored = stored && sound(c) && !C.isMoving(c); C.update(c, t + 8); stored = stored && sound(c) && !C.isMoving(c);
                """);

            Assert.True(scripts.Is("stored"), $"{call} with {time}");
        }
    }

    [Theory]
    [InlineData("C.resize(c, 1600, 900, { left: 0, top: 40, right: 900, bottom: 90 }, t)")] // the inspector opens
    [InlineData("C.resize(c, 1000, 900, { left: 0, top: 40, right: 360, bottom: 90 }, t)")] // a much smaller window
    [InlineData("C.resize(c, 2560, 1400, { left: 0, top: 40, right: 360, bottom: 90 }, t)")] // a much larger one
    [InlineData("C.setWorld(c, { left: -9000, top: -2000, right: 3000, bottom: 6000 }, t)")] // much more on the map
    public void A_turn_is_never_more_than_half_as_much_again_as_fast(string turn)
    {
        foreach (var wish in new[] { "C.focus(c, box(2700, 1700, 40), start)", "C.fit(c, start)" })
        foreach (var part in new[] { "0.2", "0.3", "0.4", "0.5", "0.6", "0.8", "0.97" })
        {
            var scripts = Camera().Run($$"""
                C.focus(c, box(-2700, -1700, 40), 0); var start = rest(0) + 4; {{wish}}; var turnAt = c.travel.duration * {{part}}, pan = 0, zoom = 0, last = null;
                function see() { var v = view(), side = Math.max(c.width, c.height); if (last) { pan = Math.max(pan, Math.hypot(v[0] - last[0], v[1] - last[1]) * Math.sqrt(v[2] * last[2]) / side * 250); zoom = Math.max(zoom, Math.abs(Math.log(v[2] / last[2])) * 250); } last = v; }
                for (var t = start; t < start + turnAt; t += 4) { var was = view(); C.update(c, t); see(); } t -= 4;
                var now = view(), sideBefore = Math.max(c.width, c.height), before = Math.hypot(now[0] - was[0], now[1] - was[1]) * Math.sqrt(now[2] * was[2]) / sideBefore * 250; {{turn}}; var side = Math.max(c.width, c.height), had = before * sideBefore / side, end = rest(t + 4, see);
                """);

            Assert.True(scripts.Is("pan <= Math.max(C.PAN_LIMIT * 1.51, had * 1.01) && zoom <= C.ZOOM_LIMIT * 1.51 && end < t + 7000"), $"{wish} at {part}: pan {scripts.Number("pan")}, zoom {scripts.Number("zoom")}, {scripts.Number("end - t")} ms");
        }
    }

    [Fact]
    public void Sizes_that_go_on_after_the_end_of_the_way_are_followed_closely()
    {
        var scripts = Camera().Run("""
            C.target(c, box(900, 900, 200), 0); var worst = 0; for (var t = 0; t < 6000; t += 16) { insets.right = 360 + t / 12; C.resize(c, 1600, 900, insets, t); C.update(c, t); if (t > 3000) worst = Math.max(worst, inside(box(900, 900, 180)) ? 0 : 1); }
            var end = rest(t);
            """);

        Assert.True(scripts.Is("worst === 0 && end - t < 700 && inside(box(900, 900, 200))"));
    }

    [Theory]
    [InlineData("C.target(c, box(2500, 1500, 20), 0)", true)]
    [InlineData("C.panBy(c, 900, 0); C.follow(c, 0)", true)]
    [InlineData("C.focus(c, box(2500, 1500, 20), 0)", false)]
    [InlineData("C.zoomAt(c, 800, 400, 6); C.fit(c, 0)", false)]
    public void No_longer_following_ends_only_what_following_began(string wish, bool stops)
    {
        var scripts = Camera().Run($$"""
            {{wish}}; var goal = JSON.stringify(c.travel.to), w = watch(4); for (var t = 0; t < 300; t += 4) { C.update(c, t); w.see(); }
            var before = view(); C.setFollowing(c, false, t); var end = rest(t, w.see), after = view(), way = Math.hypot(after[0] - before[0], after[1] - before[1]) * before[2] / 1600;
            C.target(c, box(-2000, 0, 50), end); var stayed = !C.isMoving(c);
            """);

        Assert.Equal(!stops, scripts.Is("JSON.stringify({ cx: c.view.cx, cy: c.view.cy, k: c.view.k }) === goal"));
        Assert.True(scripts.Is("!c.following && stayed"));
        Assert.InRange(scripts.Number("w.jerk"), 0, 0.2); // no jump and no sudden stop
        if (stops)
        {
            Assert.InRange(scripts.Number("end - t"), 50, 400);
            Assert.InRange(scripts.Number("way"), 0, 0.3);
        }
    }

    [Fact]
    public void A_new_size_while_it_comes_to_a_stop_does_not_start_it_again()
    {
        var scripts = Camera().Run("C.target(c, box(2500, 1500, 20), 0); for (var t = 0; t < 300; t += 4) C.update(c, t); C.setFollowing(c, false, t); var to = JSON.stringify(c.travel.to); C.resize(c, 1500, 900, insets, t + 40); C.setWorld(c, { left: -4000, top: -2000, right: 3000, bottom: 2000 }, t + 60); var end = rest(t + 64);");

        Assert.True(scripts.Is("end - t < 500 && JSON.stringify(c.view) === to"));
    }

    [Fact]
    public void No_longer_following_without_a_time_stops_where_it_is_seen()
    {
        var scripts = Camera().Run("C.target(c, box(2500, 1500, 20), 0); C.update(c, 200); var v = JSON.stringify(view()); C.setFollowing(c, false);");

        Assert.True(scripts.Is("!C.isMoving(c) && JSON.stringify(view()) === v"));
    }

    [Fact]
    public void What_is_stored_is_where_it_goes_and_whether_it_follows()
    {
        var scripts = Camera().Run("""
            var none = C.snapshot(C.create({ width: 5, height: 5 })); C.focus(c, box(900, 900, 20), 0); C.update(c, 50); var going = C.snapshot(c); rest(54);
            var d = C.create({ width: 1600, height: 900, insets: insets }); C.restore(d, going.view, going.following); C.setWorld(d, {{World}}, 0);
            """.Replace("{{World}}", World, StringComparison.Ordinal));

        Assert.True(scripts.Is("none.view === null && none.following && !going.following"));
        Assert.True(scripts.Is("JSON.stringify(going.view) === JSON.stringify(c.view) && Math.abs(d.view.cx - c.view.cx) + Math.abs(d.view.cy - c.view.cy) < 1e-6 && d.view.k === c.view.k && !d.following"));
    }

    [Fact]
    public void A_new_map_on_the_way_to_all_of_it_is_shown_whole()
    {
        var scripts = Camera().Run("""
            C.focus(c, box(900, 900, 20), 0); var t = rest(0); C.fit(c, t); C.update(c, t + 100); C.setWorld(c, { left: -9000, top: -2000, right: 3000, bottom: 2000 }, t + 100); rest(t + 100);
            var fitted = inside({ left: -9000, top: -2000, right: 3000, bottom: 2000 }), v = JSON.stringify(view()); C.setWorld(c, { left: -20000, top: -2000, right: 3000, bottom: 2000 }, t + 9000);
            """);

        Assert.True(scripts.Is("fitted && !C.isMoving(c) && JSON.stringify(view()) === v")); // at rest a view the person chose stays
    }

    [Theory]
    [InlineData("setWorld restore target", "stored", "target")]
    [InlineData("restore setWorld target", "stored", "target")]
    [InlineData("restore target setWorld", "stored", "target")]
    [InlineData("target restore setWorld", "stored", "stored")]
    [InlineData("target setWorld restore", "stored", "stored")]
    [InlineData("setWorld target restore", "stored", "stored")]
    [InlineData("setWorld", "world", "world")]
    [InlineData("target setWorld", "target", "target")]
    [InlineData("overview setWorld", "world", "world")]
    [InlineData("restore setWorld", "stored", "stored")]
    [InlineData("focus setWorld", "target", "target")]
    [InlineData("fit setWorld", "world", "world")]
    [InlineData("follow resize setWorld", "world", "world")]
    public void The_order_of_the_first_calls_loses_nothing(string order, string free, string following)
    {
        var scripts = PlaybackScripts.Create().Run($$"""
            var world = {{World}}, box = { left: 900, top: 900, right: 960, bottom: 960 };
            function run(follows) {
                var c = C.create({ width: 1600, height: 900 }), t = 0;
                var calls = { setWorld: function () { C.setWorld(c, world, t); }, restore: function () { C.restore(c, { cx: 500, cy: -300, k: 1.5 }, follows); }, target: function () { C.target(c, box, t); },
                    overview: function () { C.overview(c, t); }, focus: function () { C.focus(c, box, t); }, fit: function () { C.fit(c, t); }, follow: function () { C.follow(c, t); }, resize: function () { C.resize(c, 1500, 900, null, t); } };
                '{{order}}'.split(' ').forEach(function (name) { calls[name](); C.update(c, t += 16); });
                for (var i = 0; i < 2000; i++) C.update(c, t += 16);
                return c.view.cx === 500 && c.view.cy === -300 && c.view.k === 1.5 ? 'stored' : c.view.k > 1.6 && C.contains(c, c.view, box) ? 'target' : C.contains(c, c.view, world) ? 'world' : 'other';
            }
            """);

        Assert.Equal(free, scripts.Text("run(false)"));
        Assert.Equal(following, scripts.Text("run(true)"));
    }

    [Fact]
    public void Before_there_is_a_map_a_hand_moves_nothing()
    {
        var scripts = PlaybackScripts.Create().Run($"var c = C.create({{ width: 1600, height: 900 }}); C.panBy(c, 40, 40); C.zoomAt(c, 5, 5, 3); C.setWorld(c, {World}, 0);");

        Assert.True(scripts.Is($"c.following && C.contains(c, c.view, {World})"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("undefined")]
    [InlineData("{}")]
    [InlineData("{ left: NaN, top: 0, right: 1, bottom: 1 }")]
    [InlineData("{ left: 0, top: 0, right: Infinity, bottom: 1 }")]
    [InlineData("{ left: -1e308, top: 0, right: 1e308, bottom: 1 }")]
    [InlineData("{ left: 5, top: 0, right: 1, bottom: 1 }")]
    [InlineData("{ left: '1', top: 0, right: 2, bottom: 1 }")]
    public void Bounds_that_are_none_are_refused_and_change_nothing(string bounds)
    {
        var scripts = Camera().Run($$"""
            C.target(c, box(900, 900, 20), 0); var t = rest(0), b = {{bounds}}, before = JSON.stringify(c);
            var answers = [C.setWorld(c, b, t), C.target(c, b, t), C.focus(c, b, t)], framed = C.frame(c, b), after = JSON.stringify(c);
            var taken = C.setWorld(c, {{World}}, t) && C.target(c, box(0, 0, 20), t) && C.focus(c, box(0, 0, 20), t);
            """);

        Assert.True(scripts.Is("answers.every(function (a) { return a === false; }) && framed === null && before === after && taken"));
    }

    [Fact]
    public void Numbers_that_are_none_never_move_it_away_or_for_ever()
    {
        var scripts = Camera().Run("""
            var bad = [NaN, Infinity, -Infinity, undefined, null], ends = [];
            function fine() { var u = C.transformOf(c); return [u.k, u.x, u.y, c.width, c.height].every(Number.isFinite) && u.k > 0; }
            C.focus(c, box(900, 900, 20), 0); rest(0); var v = JSON.stringify(view());
            bad.forEach(function (n) { C.panBy(c, n, 0); C.panBy(c, 0, n); C.zoomAt(c, n, 5, 2); C.zoomAt(c, 5, n, 2); C.zoomAt(c, 5, 5, n); C.resize(c, n, 900, insets, 0); C.resize(c, 1600, n, insets, 0); });
            var kept = JSON.stringify(view()) === v && c.width === 1600;
            bad.forEach(function (n) { C.resize(c, 1600, 900, { left: n, top: -50, right: n, bottom: n }, 0); ends.push(fine()); });
            // A time that is none ends the movement at its goal.
            bad.forEach(function (n, i) { C.focus(c, box(i % 2 ? 900 : -900, 0, 20), n); for (var k = 0; k < 3; k++) C.update(c, n); ends.push(fine() && !C.isMoving(c) && C.contains(c, c.view, box(i % 2 ? 900 : -900, 0, 20))); });
            """);

        Assert.True(scripts.Is("kept"));
        Assert.All(scripts.Get<bool[]>("ends"), Assert.True);
    }

    [Theory]
    [InlineData(100000000)] // the computer slept
    [InlineData(-100000000)] // another clock
    public void A_clock_that_jumps_neither_ends_nor_stops_a_movement(double jump)
    {
        var scripts = Camera().Run(FormattableString.Invariant($$"""
            C.focus(c, box(2500, 1500, 20), 1e9); var w = watch(4), t = 1e9; for (; t < 1e9 + 300; t += 4) { C.update(c, t); w.see(); }
            var before = view(); t += {{jump}}; C.update(c, t); var after = view(), moving = C.isMoving(c); t += 4; w = watch(4); var end = rest(t, w.see);
            """));

        Assert.True(scripts.Is("moving && end - t < 5000 && end - t > 300 && inside(box(2500, 1500, 20))"));
        Assert.InRange(scripts.Number("w.pan"), 0.3, 2.2);
        // At most a quarter of a second of the way in one frame.
        Assert.InRange(scripts.Number("Math.hypot(after[0] - before[0], after[1] - before[1]) * Math.max(before[2], after[2]) / 1600"), 0, 0.6);
    }

    [Fact]
    public void Targets_from_before_the_clock_went_back_are_forgotten()
    {
        // The clock begins again. With the old targets it would think for hours that it only just left them, and frame them together.
        var scripts = Camera().Run("""
            C.target(c, box(-600, 0, 60), 1e9); rest(1e9); C.target(c, box(600, 0, 60), 1e9 + 5000); rest(1e9 + 5000);
            C.target(c, box(-600, 0, 60), 10); rest(10); var near = c.view.k;
            """);

        Assert.True(scripts.Is("near > 1.5 && inside(box(-600, 0, 60))"));
    }

    [Theory]
    [InlineData("C.zoomAt(c, 1599, 899, 1.3)")] // away from the map: next to it there is nothing to see
    [InlineData("C.zoomAt(c, 0, 0, 1.3)")]
    [InlineData("C.panBy(c, 400, 0); C.zoomAt(c, 0, 0, 1.2)")]
    [InlineData("C.panBy(c, 900, 900); C.zoomAt(c, 0, 0, 0.7)")]
    public void Zooming_cannot_lose_the_map(string hand)
    {
        var scripts = Camera().Run($$"""
            var ok = true; for (var i = 0; i < 60; i++) { {{hand}}; var u = C.transformOf(c), x = (620 - u.x) / u.k, y = (425 - u.y) / u.k; ok = ok && x >= -3000.001 && x <= 3000.001 && y >= -2000.001 && y <= 2000.001; }
            """);

        Assert.True(scripts.Is("ok"));
    }

    [Fact]
    public void A_map_that_became_smaller_does_not_pull_a_hand_back()
    {
        var scripts = Camera().Run("""
            C.focus(c, box(2900, 1900, 20), 0); var t = rest(0); C.setWorld(c, { left: -500, top: -500, right: 500, bottom: 500 }, t);
            var a = view(); C.panBy(c, 10, 10); var b = view(); C.panBy(c, -500, -500); var d = view();
            """);

        Assert.Equal(-10, scripts.Number("(b[0] - a[0]) * a[2]"), 6);
        Assert.True(scripts.Is("d[0] === b[0] && d[1] === b[1]")); // but it goes no farther away
    }

    [Theory]
    [InlineData(1600, 900, 4000, 3000)] // more is covered than there is
    [InlineData(300, 200, 360, 90)] // a narrow window under the inspector
    [InlineData(1, 1, 0, 0)]
    [InlineData(1, 1, 360, 90)]
    public void A_viewport_with_no_room_still_shows_the_target_and_comes_to_rest(int width, int height, int right, int bottom)
    {
        var scripts = PlaybackScripts.Create().Run($$"""
            var c = C.create({ width: {{width}}, height: {{height}}, insets: { left: 0, top: 0, right: {{right}}, bottom: {{bottom}} } }), ends = [], t = 0; C.setWorld(c, {{World}}, 0);
            function rest() { var from = t; for (; t < from + 20000; t += 16) if (!C.update(c, t).moving) return t - from; return Infinity; }
            function seen(x, y) { var u = C.transformOf(c); return Number.isFinite(u.x) && Number.isFinite(u.y) && u.k > 0 && x * u.k + u.x >= 0 && x * u.k + u.x <= {{width}} && y * u.k + u.y >= 0 && y * u.k + u.y <= {{height}}; }
            var shown = seen(0, 0);
            C.target(c, { left: -2600, top: -1600, right: -2500, bottom: -1500 }, t); ends.push(rest()); shown = shown && seen(-2550, -1550);
            C.target(c, { left: 2500, top: 1500, right: 2600, bottom: 1600 }, t); ends.push(rest()); shown = shown && seen(2550, 1550);
            C.overview(c, t); ends.push(rest()); shown = shown && seen(0, 0);
            C.panBy(c, 5, 5); C.zoomAt(c, 0, 0, 2); C.resize(c, 1600, 900, null, t); C.fit(c, t); ends.push(rest());
            """);

        Assert.True(scripts.Is("shown"));
        Assert.All(scripts.Get<double[]>("ends"), end => Assert.InRange(end, 0, 7000));
        Assert.True(scripts.Is($"C.contains(c, c.view, {World})"));
    }

    [Fact]
    public void Where_everything_is_covered_a_quarter_still_counts_as_free()
    {
        var scripts = PlaybackScripts.Create().Run($"var c = C.create({{ width: 1000, height: 800, insets: {{ left: 200, top: 0, right: 1800, bottom: 0 }} }}); C.setWorld(c, {World}, 0); var u = C.transformOf(c);");

        Assert.Equal(200, scripts.Number("u.x"), 6); // 75 of the left, 675 of the right: the middle of 75 to 325
        Assert.InRange(scripts.Number("6000 * u.k"), 150, 250);
    }

    /// <summary>Playback, model and camera together, as the host runs them.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public void A_whole_replay_keeps_what_changes_in_view_and_comes_to_rest(int speed)
    {
        var scripts = Camera().Run($$"""
            var model = gmModel(gmData('g', gmWorkspace(8, 12, 6))), layout = L.create(model, null), p = P.create({ speed: {{speed}} }), seen = [], out = 0, was = null, frames = 0, w = watch(16), t = 0;
            C.setWorld(c, L.boundsOf(layout), 0); P.open(p, model, { firstVisit: true });
            for (; t < 400000; t += 16) {
                var r = P.advance(p, t); frames++;
                if (r.changed) M.seek(model, r.position);
                seen = seen.concat(r.steps);
                if (r.focus === 'overview') C.overview(c, t);
                else if (r.focus) {
                    if (was && !inside(was)) out++;
                    was = C.boundsFor(layout, P.focusNodes(model, r.focus)); C.target(c, was, t, P.timeToNextFocus(p));
                }
                var moving = C.update(c, t).moving; w.see();
                if (!P.isRunning(p) && !moving) break;
            }
            var next = P.advance(p, t + 5000), v = JSON.stringify(view()); C.update(c, t + 5000);
            """);

        Assert.Equal(Enumerable.Range(0, 96), scripts.Get<int[]>("seen"));
        Assert.Equal(96, scripts.Number("model.position"));
        Assert.Equal(0, scripts.Number("out")); // every target was reached before the next one came
        Assert.InRange(scripts.Number("w.pan"), 0, 3);
        Assert.True(scripts.Is("t < 400000 && !next.changed && next.focus === null && JSON.stringify(view()) === v && inside(L.boundsOf(layout))"));
    }

    [Theory]
    [InlineData("C.overview(c, 0); var t = rest(0); C.target(c, box(900, 500, 20), t);")] // in
    [InlineData("C.target(c, box(900, 500, 20), 0); var t = rest(0); C.target(c, { left: -2500, top: -1500, right: 2500, bottom: 1500 }, t);")] // out
    [InlineData("C.target(c, box(-1100, 0, 20), 0); var t = rest(0); C.target(c, box(1100, 0, 20), t);")] // over
    [InlineData("C.target(c, box(-2700, 0, 20), 0); var t = rest(0); C.target(c, box(2700, 0, 20), t); for (var e = t + 700; t < e; t += 4) C.update(c, t); C.target(c, box(-2700, 0, 20), t);")] // over, and back on the way
    public void The_scale_never_doubles_or_halves_like_a_cut(string change)
    {
        var scripts = Camera().Run($"{change} var from = c.view.k, w = watch(4), end = rest(t, w.see);");

        Assert.InRange(scripts.Number("w.factor"), 1.2, 1.7);
        Assert.InRange(scripts.Number("end - t"), 450, 4000);
        Assert.False(scripts.Is("C.isMoving(c)"));
    }

    [Theory]
    [InlineData(700)]
    [InlineData(1500)]
    [InlineData(5000)]
    public void A_far_target_is_shown_as_near_as_the_time_allows(int apart)
    {
        var scripts = Camera().Run($$"""
            var a = box(-1400, 0, 20), b = box(1400, 0, 20), next = box(1400, 100, 20), t = 0;
            function show(target) { C.target(c, target, t, {{apart}}); for (var e = t + {{apart}}; t < e; t += 4) C.update(c, t); }
            function nearness(target) { return c.view.k / C.frame(c, target).k; }
            show(box(-1400, 90, 20)); show(a); show(a); show(b); var goal = C.snapshot(c).view.k / C.frame(c, b).k, there = inside(b), rests = !C.isMoving(c);
            show(next); show(next); show(next);
            """);

        Assert.True(scripts.Is("inside(next) && nearness(next) >= 1 / 1.5001")); // the work stayed there
        if (apart == 700) Assert.InRange(scripts.Number("goal"), 0.1, 0.5);
        else Assert.True(scripts.Is("there && rests"));
        if (apart == 5000) Assert.InRange(scripts.Number("goal"), 0.66, 1.01);
    }

    /// <summary>Two steps by hand, or a drag, say nothing about the time there is afterwards.</summary>
    [Fact]
    public void After_quick_targets_there_is_time_again()
    {
        var scripts = Camera().Run("""
            var places = [box(1400, 0, 20), box(-1400, 900, 20), box(1400, 900, 20), box(-1400, -900, 20)], far = 0, t = 1100;
            C.target(c, box(-1400, 0, 20), 1000, 100); C.update(c, 1000); C.target(c, box(-1400, 90, 20), t);
            for (var e = t + 3000; t < e; t += 4) C.update(c, t);
            places.forEach(function (b) { C.target(c, b, t, 3000); for (var e = t + 3000; t < e; t += 4) C.update(c, t); if (!inside(b) || C.frame(c, b).k / c.view.k > 1.5001) far++; });
            """);

        Assert.Equal(0, scripts.Number("far"));
    }

    [Fact]
    public void After_a_pause_or_with_reduced_motion_there_is_time_to_go_in()
    {
        var scripts = Camera().Run("""
            C.target(c, box(-2700, 0, 20), 0, 100); C.target(c, box(-2700, 90, 20), 100); var t = rest(100);
            C.target(c, box(2700, 0, 20), 60000); rest(60000); var later = c.view.k;
            C.setReducedMotion(c, true); C.target(c, box(-2700, 0, 20), 60100, 100); var still = c.view.k;
            """);

        Assert.InRange(scripts.Number("later"), 2, 2.5);
        Assert.InRange(scripts.Number("still"), 2, 2.5);
    }

    /// <summary>Thirty-two repositories, and the work goes from one to another nearly every time: the most the camera has to do.</summary>
    [Theory]
    [InlineData(2, 22)]
    [InlineData(4, 8)]
    public void A_replay_of_a_large_workspace_is_calm_and_still_goes_to_the_work(int speed, int leastMoves)
    {
        var scripts = Camera().Run($$"""
            var all = Array.from({ length: 32 }, function (_, r) { return { id: r + 1, name: 'repository-' + r, level: r % 5, dependsOn: r % 5 ? [r] : [], commits: [] }; });
            for (var i = 0; i < 60; i++) all[i * 13 % 32].commits.push({ sha: 's' + i, at: 3000 * i, files: ['A src/Part' + i % 3 + '/File' + i + '.cs'] });
            var model = gmLoaded(all, gmRange(0, 60)), layout = L.create(model, null), p = P.create({ speed: {{speed}} }), w = watch(16), shot = null, targets = 0, out = 0, late = 0, moves = 0, from = null, moving = false;
            C.setWorld(c, L.boundsOf(layout), 0); P.open(p, model, { firstVisit: true });
            for (var t = 0; t < 400000; t += 16) {
                var r = P.advance(p, t);
                if (r.focus && shot) { targets++; if (!inside(shot)) out++; if (moving) late++; if (Math.hypot(c.view.cx - from[0], c.view.cy - from[1]) * c.view.k > 80) moves++; }
                if (r.focus) shot = null;
                if (r.focus === 'overview') C.overview(c, t);
                else if (r.focus) { shot = C.boundsFor(layout, P.focusNodes(model, r.focus)); from = view(); C.target(c, shot, t, P.timeToNextFocus(p)); }
                moving = C.update(c, t).moving; w.see();
                if (!P.isRunning(p) && !moving) break;
            }
            """);

        Assert.InRange(scripts.Number("w.factor"), 1.2, 1.7);
        Assert.Equal(0, scripts.Number("out")); // every target is in view before the next one comes
        Assert.Equal(0, scripts.Number("late")); // and the camera rests there
        Assert.InRange(scripts.Number("moves"), leastMoves, scripts.Number("targets"));
    }

    /// <summary>Twelve repositories, and the work stays in one of them for a few commits.</summary>
    [Theory]
    [InlineData(2, 9)]
    [InlineData(4, 9)]
    [InlineData(8, 6)]
    public void A_replay_goes_to_where_the_work_is_and_shows_it_large_enough(int speed, int leastMoves)
    {
        var scripts = Camera().Run($$"""
            var all = Array.from({ length: 12 }, function (_, r) { return { id: r + 1, name: 'repository-' + r, level: r % 4, dependsOn: r % 4 ? [r] : [], commits: [] }; });
            for (var i = 0; i < 60; i++) { let run = Math.floor(i / 4); all[run * 5 % 12].commits.push({ sha: 's' + i, at: 3000 * run + 60 * (i % 4), files: gmRange(0, 3).map(function (f) { return 'A src/Part' + run % 3 + '/File' + i + '-' + f + '.cs'; }) }); }
            var model = gmLoaded(all, gmRange(0, 60).map(function (i) { return Math.floor(i / 4); })), layout = L.create(model, null), p = P.create({ speed: {{speed}} }), targets = 0, small = 0, out = 0, moves = 0, w = watch(16), shot = null, from = null;
            C.setWorld(c, L.boundsOf(layout), 0); P.open(p, model, { firstVisit: true });
            function judge() {
                if (!shot) return;
                targets++; if (!inside(shot)) out++; if (C.frame(c, shot).k / c.view.k > 1.5001) small++;
                if (Math.hypot(c.view.cx - from[0], c.view.cy - from[1]) * c.view.k > 80) moves++;
            }
            for (var t = 0; t < 400000; t += 16) {
                var r = P.advance(p, t);
                if (r.focus) { judge(); shot = null; }
                if (r.focus === 'overview') C.overview(c, t);
                else if (r.focus) { shot = C.boundsFor(layout, P.focusNodes(model, r.focus)); from = view(); C.target(c, shot, t, P.timeToNextFocus(p)); }
                var moving = C.update(c, t).moving; w.see();
                if (!P.isRunning(p) && !moving) break;
            }
            """);

        Assert.Equal(0, scripts.Number("out"));
        Assert.Equal(0, scripts.Number("small"));
        Assert.InRange(scripts.Number("moves"), leastMoves, scripts.Number("targets"));
        Assert.InRange(scripts.Number("w.pan"), 0, 3);
        Assert.InRange(scripts.Number("w.zoom / C.ZOOM_LIMIT"), 0, 1.51);
    }

    [Fact]
    public void A_file_is_framed_with_its_folder_and_the_map_is_not_changed()
    {
        var scripts = Camera().Run("""
            var model = gmModel(gmData('g', gmWorkspace(6, 6, 8))), layout = L.create(model, null), before = JSON.stringify([Array.from(layout.x), Array.from(layout.y), layout.bubbles, layout.repositories]), revision = layout.revision;
            var file = model.eventNode[0], at = L.placeOf(layout, file), bubble = layout.bubbles[at.bubble], b = C.boundsFor(layout, [file]);
            C.setWorld(c, L.boundsOf(layout), 0); C.target(c, b, 0); rest(0);
            """);

        Assert.True(scripts.Is("b.left <= bubble.x - bubble.r && b.right >= bubble.x + bubble.r && b.right - b.left < 200 && inside(b)"));
        Assert.True(scripts.Is("C.boundsFor(layout, []) === null"));
        Assert.True(scripts.Is("layout.revision === revision && before === JSON.stringify([Array.from(layout.x), Array.from(layout.y), layout.bubbles, layout.repositories])"));
    }
}
