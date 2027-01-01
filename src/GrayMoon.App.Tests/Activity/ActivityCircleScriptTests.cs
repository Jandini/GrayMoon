namespace GrayMoon.App.Tests.Activity;

/// <summary>The circles around what a commit changed: clear at every zoom, and not before the camera has arrived.</summary>
[Trait("Category", "Slow")]
public sealed class ActivityCircleScriptTests
{
    private const string Map = """
        var model, layout, scene, node;
        /** One changed file in a folder with many others, or with few. */
        function gmOpen(others) {
            var files = Array.from({ length: others }, function (_, i) { return 'A src/f' + i + '.cs'; });
            model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: files.concat(['A src/one.cs']) }, { sha: 'a2', at: 2, files: ['M src/one.cs'] }, { sha: 'a3', at: 3, files: files.slice(0, 30).map(function (f) { return f.replace('A ', 'M '); }) }] }]));
            M.seek(model, 3); layout = L.create(model); scene = gmScene(model, layout); node = M.nodeAt(model, 1, 'src/one.cs');
        }
        function viewAt(k) { var at = L.placeOf(layout, node); return { k: k, x: 800 - at.x * k, y: 450 - at.y * k }; }
        /** The radius of the mark on the screen. */
        function markAt(k) { var n = scene.list.nodes; for (var i = n.under; i < n.count; i++) if (n.node[i] === node) return n.r[i] * k; return 0; }
        /** The circles on the screen: radius, width, alpha. */
        function circles(k) { var p = scene.list.pulses; return Array.from({ length: p.count }, function (_, i) { return { r: p.r[i] * k, width: p.width[i], alpha: p.alpha[i] }; }); }
        """;

    [Theory]
    [InlineData(4)]
    [InlineData(300)]
    public void The_circle_of_a_file_grows_clearly_beyond_its_dot_at_every_zoom(int others)
    {
        var scripts = new ActivityScripts().Run(Map).Run($"gmOpen({others});").Run("""
            var wrong = [], whole = gmView(layout).k;
            for (var k = whole; k <= 8; k *= 1.5) {
                var view = viewAt(k), most = 0, last = 0, start = 1000;
                S.update(scene, view, 0); var dot = Math.max(3, markAt(k));
                S.pulse(scene, 1, start);
                for (var t = 0; t <= 1500; t += 20) {
                    S.update(scene, view, start + t);
                    var now = circles(k), first = now[0];
                    if (t === 0 && !(now.length === 1 && Math.abs(first.r - dot) < 0.5 && first.width >= 3.5)) wrong.push(k + ' begins ' + JSON.stringify(now) + ' at ' + dot);
                    now.forEach(function (c) { if (c.alpha > 0.35) most = Math.max(most, c.r); });
                    if (first) last = t;
                }
                // Seen well when it is as far away as the dot is large, and never less than so many pixels.
                if (most < dot * 2 || most < dot + 16) wrong.push(k + ' grows from ' + dot + ' to ' + most);
                if (last < 800 || last > 1200) wrong.push(k + ' lasts ' + last);
                if (S.isAnimating(scene, start + 1500) || scene.list.pulses.count) wrong.push(k + ' does not end');
                scene.live = [];
            }
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
    }

    [Fact]
    public void The_line_gets_thinner_and_a_second_circle_follows()
    {
        var scripts = new ActivityScripts().Run(Map).Run("""
            gmOpen(4); var view = viewAt(4), seen = [];
            S.update(scene, view, 0); S.pulse(scene, 1, 1000);
            for (var t = 0; t < 1200; t += 40) { S.update(scene, view, 1000 + t); seen.push(circles(4)); }
            var firsts = seen.slice(0, 20).map(function (c) { return c[0]; }), both = seen.filter(function (c) { return c.length === 2; });
            """);
        Assert.True(scripts.Is("firsts.every(function (c, i) { return !i || c.width < firsts[i - 1].width && c.r > firsts[i - 1].r && c.alpha < firsts[i - 1].alpha; })"), scripts.Text("JSON.stringify(firsts)"));
        Assert.True(scripts.Is("seen[0].length === 1 && both.length > 10 && both.every(function (c) { return c[1].r < c[0].r && c[1].alpha <= 0.7; })"), scripts.Text("JSON.stringify(both)"));
    }

    /// <summary>The number of a bubble is used again after it. A mark of the next one is not the same mark.</summary>
    [Fact]
    public void Every_mark_of_a_large_folder_belongs_to_its_own_bubble()
    {
        var scripts = new ActivityScripts().Run(Map).Run("""
            gmOpen(3000); var number = layout.bubbleOf[node], b = layout.bubbles[number], k = 60 / b.r;
            function ids() { var n = scene.list.nodes, found = []; scene.dirty = true; S.update(scene, viewAt(k), 0); for (var i = n.under; i < n.count; i++) if (n.node[i] === b.folder) found.push(n.id[i]); return found; }
            var before = ids(); b.id = layout.made++; var after = ids();
            """);
        Assert.True(scripts.Is("before.length > 20 && after.length === before.length && after.every(function (id) { return before.indexOf(id) < 0; })"), scripts.Text("JSON.stringify([before.length, after.length])"));
    }

    /// <summary>The circle of a folder is large already when the map is near: what it grows is in proportion, but it does not cross the whole screen.</summary>
    [Fact]
    public void The_circle_of_a_folder_grows_with_it()
    {
        var scripts = new ActivityScripts().Run(Map).Run("""
            gmOpen(300); var b = layout.bubbles[layout.bubbleOf[node]], grown = [0.05, 0.3, 1, 3].map(function (k) {
                S.update(scene, viewAt(k), 0); S.pulse(scene, 2, 1000); var most = 0, count = 0;
                for (var t = 0; t < 1200; t += 20) { S.update(scene, viewAt(k), 1000 + t); circles(k).forEach(function (c) { if (c.alpha > 0.35) most = Math.max(most, c.r); }); count = Math.max(count, scene.list.pulses.count); }
                scene.live = []; return [most - Math.max(3, b.r * k), b.r * k, count]; });
            """);
        Assert.True(scripts.Is("grown.every(function (g) { return g[0] >= 14 && g[0] >= Math.min(40, g[1] * 0.2) && g[0] <= 64 && g[2] === 2; })"), scripts.Text("JSON.stringify(grown)"));
    }

    [Fact]
    public void They_wait_for_the_camera_and_only_the_newest_ones_do()
    {
        var scripts = new ActivityScripts().Run(Map).Run("""
            gmOpen(4); var view = viewAt(1), p = scene.list.pulses, log = [];
            function at(t) { S.update(scene, view, t); log.push(p.count); }
            S.update(scene, view, 0);
            S.pulse(scene, 0, 1000, true); at(1000); at(1500); log.push(S.isAnimating(scene, 1500));
            // The next commit comes before the arrival.
            S.dropWaiting(scene); S.pulse(scene, 1, 1600, true); at(1700); log.push(scene.live.length);
            S.arrive(scene, 3000); at(3000); at(3500); at(4500); log.push(S.isAnimating(scene, 4500));
            """);
        Assert.Equal("0,0,true,0,1,1,2,0,false", scripts.Text("log.join()"));
    }

    /// <summary>They would keep the map busy for nothing. When the view comes there in time, they are seen.</summary>
    /// <summary>What was saved meanwhile waits for the circles that a person sees, and for those the camera is still on its way to.</summary>
    [Fact]
    public void Nobody_waits_for_circles_outside_of_the_view()
    {
        var scripts = new ActivityScripts().Run(Map).Run("""
            gmOpen(4); var there = viewAt(4), away = { k: 4, x: there.x + 9000, y: there.y };
            function left(view, waits) { scene.live = []; S.pulse(scene, 1, 1000, waits); S.update(scene, view, 1100); return S.timeOfCircles(scene, 1100); }
            """);
        Assert.Equal([980, 0, 1080], scripts.Get<double[]>("[left(there, false), left(away, false), left(away, true)]"));
    }

    [Fact]
    public void Circles_outside_of_the_view_need_no_frames()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: ['A src/one.cs'] }] }])); M.seek(model, 1);
            var layout = L.create(model), scene = gmScene(model, layout), at = L.placeOf(layout, M.nodeAt(model, 1, 'src/one.cs')), p = scene.list.pulses;
            function view(away) { return { k: 2, x: 800 - at.x * 2 + away, y: 450 - at.y * 2 }; }
            for (var t = 0; t < 3000; t += 500) S.update(scene, view(5000), t);
            S.pulse(scene, 0, 4000); S.update(scene, view(5000), 4100); var far = [p.count, S.isAnimating(scene, 4100)];
            S.update(scene, view(0), 4200); var near = [p.count, S.isAnimating(scene, 4200)];
            S.update(scene, view(810), 4300); var edge = p.count; // the dot is out of the view and its circle is not
            S.update(scene, view(5000), 9000); var over = [scene.live.length, S.isAnimating(scene, 9000)];
            """);
        Assert.Equal("[[0,false],[2,true],2,[0,false]]", scripts.Text("JSON.stringify([far, near, edge, over])"));
    }

    // The host.

    private const string Watch = """
        var S = window.grayMoonActivity.scene, C = window.grayMoonActivity.camera, pulse = S.pulse, seen = [], moving = false, updated = C.update;
        S.pulse = function (scene, step, now, waits) { seen.push({ step: step, at: world.now, waits: !!waits }); return pulse.apply(this, arguments); };
        C.update = function () { var r = updated.apply(this, arguments); moving = r.moving; return r; };
        """;

    private static HostScripts Rested(string first = "")
    {
        var host = new HostScripts("gmThree('g1', 12)").Run(Watch + first).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(8000);
        Assert.Equal(0, host.Number("world.frames.size"));
        return host;
    }

    /// <summary>The newest commit is a stop as every other one. Now, after it, is no commit.</summary>
    [Fact]
    public void The_newest_commit_has_its_circles_and_now_has_none()
    {
        var host = Rested().Run("host.previous(); host.previous(); host.setFollowing(false); host.fit();").Go(6000).Run("seen = []; host.next();").Go(48);
        Assert.Equal("1 35 true", host.Text("[seen.length, seen[0].step, drawing.list.pulses.count > 0].join(' ')"));
        host.Go(6000).Run("host.next();").Go(48);
        Assert.Equal("1 0 true", host.Text("[seen.length, drawing.list.pulses.count, last().isNow].join(' ')"));
    }

    [Fact]
    public void With_a_journey_they_start_on_arrival_and_without_one_at_once()
    {
        var host = Rested().Run("host.previous(); host.previous(); host.previous(); host.previous();").Go(6000).Run("host.fit(); host.setFollowing(false);").Go(6000).Run("host.setFollowing(true); seen = []; host.next(); var first = null, wrong = 0;");
        for (var i = 0; i < 300; i++) host.Go(16).Run("if (drawing.list.pulses.count) { if (moving) wrong++; if (first === null) first = world.now; }");
        Assert.True(host.Is("seen.length === 1 && seen[0].waits && wrong === 0 && first !== null && first - seen[0].at >= 400"), host.Text("JSON.stringify([seen, wrong, first])"));
        Assert.Equal(0, host.Number("world.frames.size"));

        // Nobody travels, so they start with the step.
        host.Run("seen = []; host.setFollowing(false); host.next();").Go(48);
        Assert.True(host.Is("seen.length === 1 && !seen[0].waits && drawing.list.pulses.count > 0"), host.Text("JSON.stringify(seen)"));
        host.Go(3000);
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void A_step_back_forgets_the_ones_that_wait()
    {
        var host = Rested().Run("host.previous(); host.previous(); host.previous();").Go(6000).Run("host.fit();").Go(6000).Run("host.setFollowing(true); seen = []; host.next();").Go(48);
        Assert.True(host.Is("seen.length === 1 && seen[0].waits && drawing.list.pulses.count === 0"));
        var isDrawn = false;
        host.Run("host.previous();");
        for (var i = 0; i < 250; i++) isDrawn |= host.Go(16).Is("drawing.list.pulses.count > 0");
        Assert.False(isDrawn);
    }

    /// <summary>A long frame at a high speed goes over several commits. The circles are about the one that is shown.</summary>
    [Fact]
    public void Of_several_steps_in_one_frame_only_the_newest_has_circles()
    {
        var host = Rested().Run("host.setSpeed(8); host.replay(); seen = []; var most = 0, sum = 0;");
        for (var i = 0; i < 12; i++) host.Run("var at = last().moment, count = seen.length; gmTurn(700); most = Math.max(most, seen.length - count); sum += seen.length - count;");
        Assert.True(host.Is("sum > 2 && most === 1"), host.Text("JSON.stringify([most, sum, seen])"));
        host.Go(12_000);
        Assert.True(host.Is("seen[seen.length - 1].step === 35 && world.frames.size === 0"), host.Text("JSON.stringify(seen[seen.length - 1])"));
    }

    /// <summary>However the journey ends, the circles run once and then nothing is left that needs a frame.</summary>
    [Theory]
    [InlineData("press({ x: 2, y: 2 }); move({ x: 32, y: 12 }); release({ x: 32, y: 12 });", "")] // by hand
    [InlineData("host.pause();", "")] // Stop
    [InlineData("host.setShown(false);", "host.setShown(true);")] // away and back
    [InlineData("page.hidden = true; page.fire('visibilitychange');", "page.hidden = false; page.fire('visibilitychange');")]
    public void Circles_that_wait_run_once_after_the_journey_ends_in_another_way(string act, string back)
    {
        var host = Rested().Run("host.previous(); host.previous(); host.previous();").Go(6000).Run("host.fit();").Go(6000).Run("host.setFollowing(true); seen = []; host.next();").Go(100);
        Assert.True(host.Is("seen.length === 1 && seen[0].waits && moving && drawing.list.pulses.count === 0"));
        host.Run(act);
        if (back != "")
        {
            host.Go(5000);
            Assert.Equal(0, host.Number("world.frames.size + drawing.list.pulses.count"));
            host.Run(back);
        }
        host.Run("var runs = 0, was = 0, frames = 0;");
        for (var i = 0; i < 400; i++) host.Go(16).Run("var is = drawing.list.pulses.count > 0 ? 1 : 0; if (is && !was) runs++; frames += is; was = is;");
        Assert.True(host.Is("runs === 1 && frames > 50 && frames < 75 && seen.length === 1"), host.Text("JSON.stringify([runs, frames, seen])"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void With_reduced_motion_there_are_none()
    {
        var host = Rested("motion.matches = true;").Run("host.previous(); host.previous();").Go(3000).Run("seen = []; host.next();").Go(1000);
        Assert.Equal(0, host.Number("seen.length + drawing.list.pulses.count"));
    }

    /// <summary>The camera arrives a little before the next target, so that the circles are seen. The playback is not slower for it.</summary>
    [Fact]
    public void The_camera_is_told_to_arrive_before_the_next_target()
    {
        var host = Rested().Run("""
            var P = window.grayMoonActivity.playback, target = C.target, rest = P.timeToNextFocus, times = [], own = 0;
            C.target = function (camera, bounds, now, time) { times.push([time, own]); return target.apply(this, arguments); };
            P.timeToNextFocus = function (p) { return own = rest(p); };
            host.replay();
            """).Go(6000);
        Assert.True(host.Is("times.length > 2 && times.every(function (t) { return t[1] === Infinity ? t[0] === Infinity : Math.abs(t[0] - Math.max(t[1] - 700, t[1] / 2)) < 1e-6; })"), host.Text("JSON.stringify(times)"));
    }
}
