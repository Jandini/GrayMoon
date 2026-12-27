namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>A listed file that is saved again: a ring around its dot, and the camera that follows goes to what was saved in the last seconds.</summary>
public sealed class ActivitySaveScriptTests
{
    [Fact]
    public void A_change_is_a_new_entry_another_kind_or_a_newer_stamp_and_not_the_staging()
    {
        var scripts = new HostScripts().Run("""
            var State = window.grayMoonActivity.state;
            function entry(files) { return { files: files && new Map(files.map(function (f) { return [f[0], { path: f[0], kind: f[1], isStaged: !!f[2], isConflicted: !!f[3], stamp: f[4] === undefined ? null : f[4] }]; })) }; }
            function changed(a, b) { return State.changedFiles(a && entry(a), entry(b)).join(); }
            """);
        Assert.Equal("", scripts.Text("changed(null, [['a', 'M']])")); // the first list of a session
        Assert.Equal("", scripts.Text("changed(undefined, null)"));
        Assert.Equal("b", scripts.Text("changed([['a', 'M']], [['a', 'M'], ['b', 'A']])"));
        Assert.Equal("a", scripts.Text("changed([['a', 'M'], ['b', 'M']], [['a', 'D'], ['b', 'M']])"));
        Assert.Equal("", scripts.Text("changed([['a', 'M']], [['a', 'M', true]])"));
        Assert.Equal("a", scripts.Text("changed([['a', 'M']], [['a', 'M', false, true]])"));
        Assert.Equal("a", scripts.Text("changed([['a', 'M', false, false, '1-5']], [['a', 'M', false, false, '2-5']])"));
        // Known only on one side, the same, or gone.
        Assert.Equal("", scripts.Text("changed([['a', 'M', false, false, '1-5']], [['a', 'M']])"));
        Assert.Equal("", scripts.Text("changed([['a', 'M']], [['a', 'M', false, false, '1-5']])"));
        Assert.Equal("", scripts.Text("changed([['a', 'M', false, false, '1-5'], ['b', 'M']], [['a', 'M', false, false, '1-5']])"));

        // Gone from the list: thrown away at the same commit, committed at another one. The old path of a rename is in the new entry.
        scripts.Run("function gone(a, b, head) { var before = Object.assign(entry(a), { headSha: 'h' }), after = Object.assign(entry(b), { headSha: head }); (b[0] || {}).from && (after.files.get(b[0][0]).oldPath = b[0].from); return State.goneFiles(before, after).map(function (f) { return f.path + f.isCommitted; }).join(); }");
        Assert.Equal("btrue", scripts.Text("gone([['a', 'M'], ['b', 'M']], [['a', 'M']], 'i')"));
        Assert.Equal("bfalse", scripts.Text("gone([['a', 'M'], ['b', 'M']], [['a', 'M']], 'h')"));
        Assert.Equal("", scripts.Text("gone([['a', 'D']], [Object.assign(['b', 'R'], { from: 'a' })], 'h')"));
    }

    private const string Map = """
        var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: Array.from({ length: 60 }, function (_, i) { return 'A src/f' + i + '.cs'; }).concat(['A docs/read.md']) }] }])); M.seek(model, 1);
        var layout = L.create(model), file = M.nodeAt(model, 1, 'src/f3.cs'), folder = M.nodeAt(model, 1, 'src'), scene = gmScene(model, layout), p = scene.list.pulses;
        function viewAt(k) { var at = L.placeOf(layout, file); return { k: k, x: 800 - at.x * k, y: 450 - at.y * k }; }
        var edits = new Map(); for (var i = 0; i < 60; i++) edits.set(M.nodeAt(model, 1, 'src/f' + i + '.cs'), 2);
        S.set(scene, { edits: edits, pending: new Map([[1, 60]]) });
        """;

    [Theory]
    [InlineData(9)]
    [InlineData(3)]
    [InlineData(0.4)]
    [InlineData(0.02)]
    public void The_ring_goes_out_from_the_middle_of_the_dot_that_is_drawn(double zoom)
    {
        var scripts = new ActivityScripts().Run(Map).With("zoom", System.Text.Json.JsonSerializer.Serialize(zoom)).Run("""
            var view = viewAt(zoom); S.update(scene, view, 0); S.touch(scene, [file], 1000);
            // The mark is the nearest one with a dot: that of the file, or of a part of its folder, of the folder, of the repository.
            var e = scene.list.edits, seen = [], times = 0, best = 0, at = scene.spots.get(file) || scene.sums.get(-1) || scene.sums.get(layout.bubbleOf[file]);
            for (var i = 1; i < e.count; i++) if (Math.hypot(e.x[i] - at.x, e.y[i] - at.y) < Math.hypot(e.x[best] - at.x, e.y[best] - at.y)) best = i;
            var r = Math.max(3, e.r[best] * view.k);
            for (var t = 0; t < 1200; t += 20) { S.update(scene, view, 1000 + t); if (p.count) { times = t; seen.push([p.count, Math.hypot(p.x[0] - e.x[best], p.y[0] - e.y[best]) * view.k, p.r[0] * view.k - r, p.width[0], p.alpha[0], S.PULSE_STYLES[p.style[0]]]); } }
            var end = seen[seen.length - 1];
            """);
        Assert.True(scripts.Is("seen.every(function (s, i) { return s[0] === 1 && s[1] < 0.01 && s[2] >= -0.001 && (!i || s[2] > seen[i - 1][2]) && s[3] <= 3 && s[3] >= 1 && s[4] <= 0.91 && s[5] === 'saved'; })"), scripts.Text("JSON.stringify(seen.slice(0, 3))"));
        // Clearly beyond the dot, and it begins strong.
        Assert.True(scripts.Is("end[2] > 21 && end[2] >= Math.min(56, r * 0.35) - 1 && seen[0][3] === 3 && Math.abs(seen[0][4] - 0.9) < 0.01"), scripts.Text("JSON.stringify([r, end, seen[0]])"));
        Assert.InRange(scripts.Number("times"), 860, 900);
        Assert.False(scripts.Is("S.isAnimating(scene, 2000)"));
    }

    [Fact]
    public void One_file_rings_at_most_once_in_two_seconds_and_again_as_long_as_it_is_saved()
    {
        var scripts = new ActivityScripts().Run(Map).Run("""
            var view = viewAt(3), begins = [], was = 0; S.update(scene, view, 0);
            for (var t = 1000; t < 6000; t += 100) { S.touch(scene, [file], t); S.update(scene, view, t); if (p.count > was) begins.push(t); was = p.count; }
            """);
        Assert.Equal([1000, 3000, 5000], scripts.Get<int[]>("begins"));
        // The one that was saved while the last ring ran has its own afterwards, and then it is over.
        Assert.True(scripts.Is("scene.live.length === 2 && scene.live[1].start === 7000 || scene.live.length === 1 && scene.live[0].start === 7000"), scripts.Text("JSON.stringify(scene.live)"));
    }

    [Fact]
    public void Many_at_once_pulse_as_their_folders_and_none_with_reduced_motion()
    {
        var scripts = new ActivityScripts().Run(Map).Run("""
            var view = viewAt(3); S.update(scene, view, 0); S.touch(scene, Array.from(edits.keys()), 1000); var many = scene.live.map(function (l) { return l.node === folder; });
            scene.live = []; S.set(scene, { reducedMotion: true }); S.touch(scene, [file], 9000); var reduced = scene.live.length;
            """);
        Assert.Equal([true], scripts.Get<bool[]>("many"));
        Assert.Equal(0, scripts.Number("reduced"));
    }

    // The host. Three repositories far from each other, each with a file in src and one that many commits brought to docs.

    private const string SomeInEach = "[1, 2, 3].forEach(function (id) { save(id, ['M src/' + ['api', 'web', 'lib'][id - 1] + '.cs']); });", AllClean = "[1, 2, 3].forEach(function (id) { save(id, []); });";

    private static HostScripts Host(bool isFollowing = true, string first = SomeInEach)
    {
        var host = new HostScripts();
        host.Run("""
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; });
            var lists = {}, versions = 10, S = window.grayMoonActivity.scene, C = window.grayMoonActivity.camera, touch = S.touch, target = C.target, touched = [], camera = null, layoutNow = null;
            S.touch = function (scene, nodes, now) { touched.push(nodes.length); layoutNow = scene.layout; return touch.apply(this, arguments); };
            var setScene = S.set; S.set = function (scene) { layoutNow = scene.layout; return setScene.apply(this, arguments); };
            C.target = function (c) { camera = c; return target.apply(this, arguments); };
            server.change = function (url) { var id = /activity\/pending\/(\d+)$/.exec(url); return !id ? null : { status: 200, body: lists[id[1]] }; };
            var stored = {}, tip = 5;
            /** Files that are saved at this moment: 'M src/api.cs'. What was listed stays listed. */
            function save(id, files) {
                var own = stored[id] = stored[id] || new Map(), version = String(++versions);
                files.forEach(function (f) { own.set(f.slice(2), { path: f.slice(2), oldPath: null, kind: f[0], isStaged: false, isChanged: true, isConflicted: false, stamp: version }); });
                lists[id] = { contextId: 1, repositoryId: id, state: 'Known', version: version, headSha: [null, 'api', 'web', 'lib'][id] + tip, count: own.size, entries: Array.from(own.values()) };
                host.setPending([1, 2, 3].filter(function (i) { return lists[i]; }).map(function (i) { return { repositoryId: i, count: lists[i].count, state: 'Known', version: lists[i].version }; }));
            }
            function goalNow() { var v = C.snapshot(camera).view; return [v.cx, v.cy, v.k].map(function (n) { return n.toFixed(3); }).join(); }
            /** Whether the camera goes to a view that has these places. */
            function holds(files) { var v = C.snapshot(camera).view; return files.every(function (f) { var at = L.placeOf(layoutNow, M.nodeAt(layoutNow.model, f[0], f[1])); return Math.abs(at.x - v.cx) * v.k < 500 && Math.abs(at.y - v.cy) * v.k < 350; }); }
            /** Whether the camera is aimed at this file, and not at the whole map. It stands still when that is in view already. */
            function aimsAt(id, path) { var w = camera.wanted, at = L.placeOf(layoutNow, M.nodeAt(layoutNow.model, id, path)); return w !== 'overview' && at.x >= w.left && at.x <= w.right && at.y >= w.top && at.y <= w.bottom; }
            var L = window.grayMoonActivity.layout;
            """).Open().Run("host.goLive(); host.goLive();").Go(6000);
        if (!isFollowing) host.Run("host.setFollowing(false);").Go(3000);
        host.Run(first).Go(6000);
        Assert.Equal(0, host.Number("world.frames.size + touched.length"));
        return host;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_second_save_pulses_and_only_the_camera_that_follows_goes_there(bool isFollowing)
    {
        var host = Host(isFollowing).Run("var before = drawing.at, seen = 0; save(1, ['M src/api.cs']);");
        for (var i = 0; i < 250; i++) host.Go(16).Run("if (drawing.list.pulses.count) seen++;");
        Assert.Equal([1], host.Get<int[]>("touched"));
        Assert.InRange(host.Number("seen"), 45, 62);
        Assert.Equal(isFollowing, host.Is("before.k !== drawing.at.k"));
        if (isFollowing) Assert.True(host.Is("holds([[1, 'src/api.cs']]) && drawing.at.k > 1.5 * before.k"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void Two_places_give_a_wider_frame_and_moves_are_four_seconds_apart()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(1000).Run("var one = goalNow(); save(3, ['M src/lib.cs']);").Go(1000);
        Assert.True(host.Is("goalNow() === one"));
        host.Go(2500);
        Assert.True(host.Is("goalNow() !== one && holds([[1, 'src/api.cs'], [3, 'src/lib.cs']])"));
        // Both go on, one after the other: the frame has them, and it does not swing.
        host.Run("var both = goalNow(), other = 0;");
        for (var i = 0; i < 8; i++) host.Run($"save({(i % 2 == 0 ? 1 : 3)}, ['M src/{(i % 2 == 0 ? "api" : "lib")}.cs']);").Go(1500).Run("if (goalNow() !== both) other++;");
        Assert.Equal(0, host.Number("other"));
        // Only one of them goes on: after 20 s it is alone.
        for (var i = 0; i < 12; i++) host.Run("save(3, ['M src/lib.cs']);").Go(2000);
        Assert.True(host.Is("holds([[3, 'src/lib.cs']]) && !holds([[1, 'src/api.cs']])"));
        host.Go(10_000);
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>The person goes from file to file: the camera stays, and goes to what was saved afterwards.</summary>
    [Fact]
    public void While_a_person_looks_at_files_the_camera_waits()
    {
        var host = Host().Run("host.stepFile(-1);").Go(4000).Run("var one = goalNow(); save(1, ['M src/api.cs']);").Go(5000);
        Assert.True(host.Is("goalNow() === one && touched.length === 1"), host.Text("JSON.stringify([one, goalNow(), touched])"));
        host.Run("host.goLive();").Go(6000);
        Assert.True(host.Is("holds([[1, 'src/api.cs']])"));
    }

    /// <summary>The outline opens the way to the saved file.</summary>
    [Fact]
    public void The_outline_follows_too()
    {
        var host = Host().Run("host.pause(); host.goLive(); gmList('files', 30); host.outlineShown();").Go(6000).Run("host.setFollowing(false); host.toggleOutline(1, ''); if (/api.cs/.test(gmRows())) host.toggleOutline(1, ''); host.setFollowing(true);").Go(6000).Run("var before = gmRows(); save(2, ['M src/web.cs']);").Go(6000);
        Assert.Contains("web.cs", host.Text("gmRows()"));
        host.Run("save(1, ['M src/api.cs']);").Go(6000);
        Assert.Contains("api.cs", host.Text("gmRows()"));
        Assert.Equal("api.cs", host.Text("gmGoal()"));
    }

    /// <summary>A person who chooses something keeps the camera: what was saved before it, and waits for its time, is not gone to any more. The next save is.</summary>
    [Theory]
    [InlineData("host.visit(3, 'docs/lib1.md');", 1, "src/api.cs", "[3, 'src/lib.cs']")]
    [InlineData("var at = L.placeOf(layoutNow, M.nodeAt(layoutNow.model, 2, 'src/web.cs')), v = drawing.at, p = { x: at.x * v.k + v.x, y: at.y * v.k + v.y }; press(p); release(p);", 3, "src/lib.cs", "[1, 'src/api.cs']")]
    public void A_choice_of_the_person_drops_the_save_that_waits(string choose, int repositoryId, string next, string other)
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(1000).Run("save(3, ['M src/lib.cs']);").Go(1000).Run(choose).Go(300);
        host.Run("var one = goalNow();").Go(8000);
        Assert.True(host.Is("goalNow() === one && camera.following"), host.Text("JSON.stringify([one, goalNow()])"));
        host.Run($"save({repositoryId}, ['M {next}']);").Go(6000);
        Assert.True(host.Is($"goalNow() !== one && holds([[{repositoryId}, '{next}']]) && !holds([{other}])"), host.Text("JSON.stringify([one, goalNow()])"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>What is saved during the walk from file to file waits, however many presses follow. Go live shows all that is not committed.</summary>
    [Theory]
    [InlineData("host.stepFile(1);", "host.goLive();", true)]
    [InlineData("host.stepFile(1); host.stepFile(1); host.stepFile(-1);", "host.goLive();", true)]
    [InlineData("host.stepFile(1);", "host.clearSelection();", false)]
    public void A_save_during_the_walk_waits_for_its_end(string presses, string end, bool isAll)
    {
        var host = Host().Run("host.stepFile(1);").Go(5000).Run("save(1, ['M src/api.cs']);").Go(1000);
        foreach (var press in presses.Split(' ')) host.Run(press).Go(1500);
        host.Run("var one = goalNow(); function zoom() { return C.snapshot(camera).view.k; }").Run(end).Go(1500);
        Assert.True(host.Is(isAll ? "holds([[1, 'src/api.cs'], [2, 'src/web.cs'], [3, 'src/lib.cs']])" : "holds([[1, 'src/api.cs']]) && zoom() > 2"), host.Text("JSON.stringify([one, goalNow()])"));
        host.Run("one = goalNow();").Go(5000);
        Assert.True(host.Is("goalNow() === one"), host.Text("goalNow()"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>The walk went back to earlier commits: Go live plays what is after them, and then the camera goes to what is not committed.</summary>
    [Fact]
    public void A_save_during_a_walk_through_earlier_commits_waits_for_those_after_them()
    {
        var host = Host().Run("host.stepFile(1);").Go(3000).Run("save(1, ['M src/api.cs']);").Go(1000);
        for (var i = 0; i < 4; i++) host.Run("host.stepFile(-1);").Go(800);
        Assert.False(host.Is("last().playback.atEnd"));
        host.Run("host.goLive();").Go(11_000);
        Assert.True(host.Is("last().playback.atEnd && holds([[1, 'src/api.cs'], [2, 'src/web.cs'], [3, 'src/lib.cs']])"), host.Text("JSON.stringify([goalNow(), last().playback])"));
    }

    /// <summary>The walk can end without Go live: the camera goes to what was saved then too, as the outline does.</summary>
    [Theory]
    [InlineData("host.search('web');", "host.search('');")]
    [InlineData("", "timelineCalls.begin(); timelineCalls.commit();")]
    public void However_the_walk_ends_the_camera_and_the_outline_go_to_the_save(string during, string end)
    {
        var host = Host().Run("gmList('files', 30); host.outlineShown();").Go(2000).Run("host.stepFile(1);").Go(3000).Run(during).Go(1000).Run("save(1, ['M src/api.cs']);").Go(1000).Run(end).Go(8000);
        Assert.True(host.Is("holds([[1, 'src/api.cs']]) && C.snapshot(camera).view.k > 2"), host.Text("goalNow()"));
        Assert.Equal("api.cs", host.Text("gmGoal()"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>The search was there before the walk, and the walk went back to an earlier commit: the end of the search brings the present back.</summary>
    [Fact]
    public void The_end_of_a_search_that_the_walk_began_in_brings_camera_and_outline_to_the_save()
    {
        var host = Host().Run("gmList('files', 30); host.outlineShown();").Go(2000).Run("host.search('web');").Go(1000).Run("host.stepFile(1);").Go(2000).Run("save(1, ['M src/api.cs']);").Go(1000);
        for (var i = 0; i < 6; i++) host.Run("host.stepFile(-1);").Go(500);
        Assert.False(host.Is("last().playback.atEnd"));
        host.Run("host.search('');").Go(9000);
        Assert.True(host.Is("last().playback.atEnd && holds([[1, 'src/api.cs']]) && C.snapshot(camera).view.k > 2"), host.Text("JSON.stringify([goalNow(), last().playback])"));
        Assert.Equal("api.cs", host.Text("gmGoal()"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>The scrubber goes over an earlier moment and back: what waits is not lost there, for the camera and for the outline.</summary>
    [Fact]
    public void A_scrubber_that_comes_back_to_the_end_loses_no_save()
    {
        var host = Host().Run("gmList('files', 30); host.outlineShown();").Go(2000).Run("save(2, ['M src/web.cs']);").Go(1000).Run("save(1, ['M src/api.cs']);").Go(200);
        host.Run("timelineCalls.begin(); timelineCalls.preview(1);").Go(1500).Run("timelineCalls.preview(18);").Go(500);
        host.Run("var held = goalNow(); timelineCalls.commit();").Go(9000);
        Assert.True(host.Is("holds([[1, 'src/api.cs']]) && aimsAt(1, 'src/api.cs')"), host.Text("JSON.stringify([goalNow(), camera.wanted])"));
        Assert.Equal("api.cs", host.Text("gmGoal()"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>Agents save while the person is at an earlier moment, and every status is asked for then. What was saved in the last seconds is there after Go live.</summary>
    [Theory]
    [InlineData("host.stepFile(1);", "save(1, ['M src/api.cs']);", "BACK")] // saved during the walk, before it went back
    [InlineData("host.stepFile(1);", "BACK", "save(1, ['M src/api.cs']);")] // saved while an earlier commit is shown
    [InlineData("save(2, ['M src/web.cs']);", "save(1, ['M src/api.cs']);", "host.previous();")] // it waited for its time, without a walk
    public void What_is_saved_while_an_earlier_moment_is_shown_is_not_lost(string first, string second, string third)
    {
        var host = Host().Run("gmList('files', 30); host.outlineShown();").Go(2000);
        foreach (var act in new[] { first, second, third })
        {
            if (act != "BACK") host.Run(act).Go(700);
            else for (var i = 0; i < 6; i++) host.Run("host.stepFile(-1);").Go(400);
        }
        Assert.False(host.Is("last().playback.atEnd"));
        // The status of another repository, twice.
        host.Run("save(3, []);").Go(300).Run("save(3, []);").Go(300).Run("host.goLive();").Go(10_000);
        Assert.True(host.Is("last().playback.atEnd && holds([[1, 'src/api.cs']]) && aimsAt(1, 'src/api.cs')"), host.Text("JSON.stringify([goalNow(), camera.wanted])"));
        Assert.Equal("api.cs", host.Text("gmGoal()"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>What was dropped is not in the frame of what comes after it either.</summary>
    [Fact]
    public void A_dropped_save_is_not_in_the_frame_of_the_next_one()
    {
        var host = Host().Run("save(2, ['M src/web.cs']);").Go(1000).Run("save(1, ['M src/api.cs']);").Go(500).Run("host.visit(3, 'docs/lib1.md');").Go(1000).Run("save(3, ['M src/lib.cs']);").Go(6000);
        Assert.True(host.Is("holds([[3, 'src/lib.cs']]) && !holds([[1, 'src/api.cs']])"), host.Text("goalNow()"));
    }

    /// <summary>The file that was saved is thrown away before its time comes: nothing waits any more, and Go live goes on as without it.</summary>
    [Fact]
    public void A_save_that_is_not_listed_any_more_does_not_wait()
    {
        var host = Host().Run("host.stepFile(1);").Go(2000).Run("var expected = 0, expect = C.expect; save(1, ['M src/more.cs']);").Go(700).Run("stored[1].delete('src/more.cs'); save(1, []);").Go(700);
        host.Run("C.expect = function () { expected++; return expect.apply(this, arguments); }; host.goLive();").Go(6000);
        Assert.Equal(0, host.Number("expected"));
    }

    /// <summary>Nothing that was saved before the page was away moves the camera after it.</summary>
    [Theory]
    [InlineData("page.hidden = true; page.fire('visibilitychange');", "page.hidden = false; page.fire('visibilitychange');")]
    [InlineData("host.setShown(false);", "host.setShown(true);")]
    public void What_waited_when_the_page_went_away_is_dropped(string leave, string back)
    {
        var host = Host().Run("save(2, ['M src/web.cs']);").Go(1000).Run("save(1, ['M src/api.cs']);").Go(500).Run("var one = goalNow(); " + leave).Go(1000).Run(back).Go(500).Run("save(3, []); host.setFollowing(true);").Go(6000);
        Assert.True(host.Is("goalNow() === one"), host.Text("JSON.stringify([one, goalNow()])"));
        host.Run("save(3, ['M src/lib.cs']);").Go(6000);
        Assert.True(host.Is("goalNow() !== one && holds([[3, 'src/lib.cs']])"));
    }

    /// <summary>In Live following is about all that is not committed, and not about the last save.</summary>
    [Fact]
    public void Follow_off_and_on_at_once_goes_to_all_of_them()
    {
        var host = Host().Run("save(2, ['M src/web.cs']);").Go(1000).Run("save(1, ['M src/api.cs']);").Go(500).Run("host.setFollowing(false); host.setFollowing(true);").Go(8000);
        Assert.True(host.Is("holds([[1, 'src/api.cs'], [2, 'src/web.cs'], [3, 'src/lib.cs']])"), host.Text("goalNow()"));
    }

    /// <summary>Follow off drops what waits. Switched on again, the camera goes to all that is not committed, the outline to the newest commit, and both to what is saved after that.</summary>
    [Fact]
    public void Follow_off_drops_the_save_that_waits()
    {
        var host = Host().Run("gmList('files', 30); host.outlineShown(); save(2, ['M src/web.cs']);").Go(1000).Run("save(1, ['M src/api.cs']);").Go(500);
        host.Run("host.setFollowing(false);").Go(500).Run("host.setFollowing(true);").Go(8000);
        Assert.True(host.Is("holds([[1, 'src/api.cs'], [2, 'src/web.cs'], [3, 'src/lib.cs']])"), host.Text("JSON.stringify([goalNow(), [1, 2, 3].map(function (i) { return holds([[i, 'src/' + ['api', 'web', 'lib'][i - 1] + '.cs']]); })])"));
        Assert.Contains("lib", host.Text("gmGoal()"));
        host.Run("save(1, ['M src/api.cs']);").Go(6000);
        Assert.True(host.Is("holds([[1, 'src/api.cs']])"));
        Assert.Equal("api.cs", host.Text("gmGoal()"));
    }

    /// <summary>What waited when the walk began is dropped, as by any other choice.</summary>
    [Fact]
    public void The_start_of_the_walk_drops_the_save_that_waits()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(1000).Run("save(2, ['M src/web.cs']);").Go(1000).Run("host.stepFile(1);").Go(5000);
        host.Run("host.goLive();").Go(6000);
        Assert.True(host.Is("holds([[1, 'src/api.cs'], [2, 'src/web.cs'], [3, 'src/lib.cs']])"), host.Text("goalNow()"));
    }

    // Work begins in a clean repository.

    /// <summary>A repository without changes has a list: the empty one. The first file after it is news, more than any other.</summary>
    [Theory]
    [InlineData(AllClean, "", "A src/new.cs", "new.cs")]
    [InlineData(AllClean, "", "M src/api.cs", "api.cs")]
    [InlineData(AllClean, "save(1, []); save(1, []);", "A src/new.cs", "new.cs")] // another status without changes, as after a commit
    [InlineData(SomeInEach, "stored[1] = null; save(1, []);", "A src/new.cs", "new.cs")] // everything was thrown away or committed
    [InlineData(SomeInEach, "stored[1] = null; save(1, []);", "M src/api.cs", "api.cs")]
    public void The_first_save_in_a_clean_repository_is_followed(string first, string then, string saved, string name)
    {
        var host = Host(first: first).Run("host.pause(); host.goLive(); gmList('files', 30); host.outlineShown();").Go(6000).Run(then).Go(6000);
        host.Run($"var one = goalNow(); touched = []; save(1, ['{saved}']);").Go(6000);
        Assert.Equal([1], host.Get<int[]>("touched"));
        Assert.True(host.Is($"goalNow() !== one && holds([[1, '{saved[2..]}']])"));
        Assert.Equal(name, host.Text("gmGoal()"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>Its files can have come at any time meanwhile.</summary>
    [Fact]
    public void Files_that_came_to_a_clean_repository_while_nobody_listened_are_not_saved_just_now()
    {
        var host = Host(first: AllClean).Run(Away).Run("away = true; save(1, []);").Go(3000).Run("save(1, ['A src/new.cs']); var one = goalNow(); away = false; save(1, []);").Go(6000);
        Assert.True(host.Is("goalNow() === one && touched.length === 0 && signs() > 0"), host.Text("JSON.stringify([one, goalNow(), touched, signs()])"));
        // Clean again after such a time: the next file is one that somebody saw coming.
        host.Run("away = true; save(1, []);").Go(3000).Run("stored[1] = null; away = false; save(1, []);").Go(6000).Run("save(1, ['A src/other.cs']);").Go(6000);
        Assert.Equal([1], host.Get<int[]>("touched"));
    }

    [Fact]
    public void The_empty_list_of_a_clean_repository_needs_no_question()
    {
        var host = Host(first: AllClean).Run("save(1, []); save(2, []);").Go(1000);
        Assert.Equal(0, host.Number("server.asked.filter(function (u) { return /pending/.test(u); }).length"));
        var state = host.Run("""
            var State = window.grayMoonActivity.state;
            function status(p, count, version, state) { return State.pendingStatus(p, [{ repositoryId: 1, count: count, state: state || 'Known', version: version }]); }
            function listed(p, version, files) { return State.takePending(State.askPending(p, 1, version), 1, { contextId: 1, repositoryId: 1, state: 'Known', version: version, headSha: 'h', entries: files.map(function (f) { return { path: f, kind: 'M' }; }) }); }
            function news(a, b) { return State.changedFiles(a.get(1), b.get(1)).join(); }
            var none = State.noPending(), clean = status(none, 0, '1'), begun = listed(status(clean, 1, '2'), '2', ['a.cs']);
            var unknown = status(none, null, null, 'Unknown'), first = listed(status(unknown, 1, '2'), '2', ['a.cs']);
            var gap = status(clean, null, null, 'Unknown'), after = listed(status(gap, 1, '2'), '2', ['a.cs']), tooMany = status(clean, 5000, null, 'TooMany'), fewer = listed(status(tooMany, 1, '3'), '3', ['a.cs']);
            """);
        Assert.Equal("a.cs", state.Text("news(clean, begun)"));
        Assert.Equal(["", "", ""], state.Get<string[]>("[news(unknown, first), news(status(gap, 1, '2'), after), news(status(tooMany, 1, '3'), fewer)]"));
        // A list that really came has a commit, and says when what was committed is in the history: it is asked for again.
        Assert.Equal([0, 1], state.Get<int[]>("[State.wantedPending(status(clean, 0, '2')).length, State.wantedPending(status(listed(status(begun, 0, '3'), '3', []), 0, '4')).length]"));
        // An answer from before the repository was clean changes nothing.
        Assert.True(state.Is("(function () { var asked = State.askPending(status(none, 2, '1'), 1, '1'), now = status(asked, 0, '2'); return listed(now, '1', ['old.cs']).get(1).files.size === 0; })()"));
    }

    // What nobody listened to.

    /// <summary>The first list after such a time sums it up: it is right at once, and nothing of it was saved just now. The next change counts again.</summary>
    [Theory]
    [InlineData("page.hidden = true; page.fire('visibilitychange');", "page.hidden = false; page.fire('visibilitychange');", true)]
    [InlineData("host.setShown(false);", "host.setShown(true);", true)]
    [InlineData("host.setShown(false);", "host.setShown(true);", false)] // nothing changed meanwhile
    [InlineData("away = true; save(1, []);", "away = false; save(1, []);", true)] // the Worker
    [InlineData("away = true; save(1, []);", "away = false; host.setPending(statuses());", false)]
    [InlineData("fails = true; save(1, ['D src/api.cs']);", "fails = false;", true)] // the list did not come
    public void What_changed_while_nobody_listened_is_not_saved_just_now(string leave, string back, bool isChanged)
    {
        var host = Host().Run(Away).Run(leave).Go(3000);
        if (isChanged) host.Run("save(1, ['A src/new.cs', 'M docs/api1.md']);").Go(3000);
        host.Run("var one = goalNow(); " + back);
        if (isChanged && leave.StartsWith("fails", StringComparison.Ordinal)) host.Run("save(1, ['A src/more.cs']);");
        host.Go(6000);
        Assert.True(host.Is("goalNow() === one && touched.length === 0"), host.Text("JSON.stringify([one, goalNow(), touched])"));
        Assert.Equal(isChanged, host.Is("signs() > 6"));
        host.Run("save(1, ['M src/api.cs']);").Go(6000);
        Assert.True(host.Is("goalNow() !== one && touched.length === 1 && touched[0] === 1"), host.Text("JSON.stringify(touched)"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>
    /// The App names the last time in which it could not listen, for each repository: <c>gap</c>, a text that is only compared. It is null until the repository was scanned after the last one, because the first
    /// status after a reconnect still has the old version. Each step: gap, version and the files that are there.
    /// </summary>
    [Theory]
    [InlineData("['7:3.1', 1, 'a'], ['7:3.1', 2, 'a b']", "b")] // the first number of a session is no gap
    [InlineData("['7:3.1', 1, 'a'], ['7:4.0', 2, 'a b']", "")]
    [InlineData("['7:3.1', 1, 'a'], ['7:4.0', 2, 'a b'], ['7:4.0', 3, 'a b c']", "c")]
    [InlineData("['7:3.1', 1, 'a'], [null, 1, 'a'], ['7:4.0', 2, 'a b']", "")] // the old version is back before the scan
    [InlineData("['7:3.1', 1, 'a'], [null, 1, 'a'], ['7:4.0', 1, 'a'], ['7:4.0', 2, 'a b']", "b")] // the scan found nothing new
    [InlineData("['7:3.1', 1, 'a'], [null, 1, 'a'], ['7:3.1', 1, 'a'], ['7:3.1', 2, 'a b']", "b")]
    [InlineData("[null, 1, 'a'], ['7:3.1', 2, 'a b']", "")]
    [InlineData("[null, 1, ''], ['7:3.1', 2, 'b']", "")] // clean as far as anybody knew
    [InlineData("['7:3.1', 1, ''], ['7:4.0', 2, 'b']", "")]
    [InlineData("['7:3.1', 1, ''], ['7:3.1', 2, 'b']", "b")]
    [InlineData("[undefined, 1, 'a'], [undefined, 2, 'a b']", "b")]
    public void A_time_in_which_the_App_could_not_listen_is_a_gap_too(string steps, string news)
    {
        var scripts = new HostScripts().Run($$"""
            var State = window.grayMoonActivity.state, now = State.noPending(), news = '';
            [{{steps}}].forEach(function (s) {
                var files = s[2] ? s[2].split(' ') : [], status = { repositoryId: 1, count: files.length, state: 'Known', version: String(s[1]) };
                if (s[0] !== undefined) status.gap = s[0];
                now = State.pendingStatus(now, [status]); news = '';
                State.wantedPending(now).forEach(function (w) {
                    var before = now.get(1);
                    now = State.takePending(State.askPending(now, 1, w.version), 1, { contextId: 1, repositoryId: 1, state: 'Known', version: String(w.version), headSha: 'h', entries: files.map(function (f) { return { path: f, kind: 'M' }; }) });
                    news = State.changedFiles(before, now.get(1)).join(' ');
                });
            });
            """);
        Assert.Equal(news, scripts.Text("news"));
    }

    /// <summary>A list that was asked for before such a time can have what came in it, and arrive before the status that says so.</summary>
    [Theory]
    [InlineData("'7:3.1'", "b")]
    [InlineData("'7:4.0'", "")]
    [InlineData("null", "")]
    [InlineData("undefined", "b")]
    public void A_list_from_after_such_a_time_is_no_news_either(string gap, string news)
    {
        var scripts = new HostScripts().Run($$"""
            var State = window.grayMoonActivity.state, now = State.noPending(), before = null, found = [];
            function status(count, version, gap) { now = State.pendingStatus(now, [{ repositoryId: 1, count: count, state: 'Known', version: version, gap: gap }]); }
            function list(version, files, gap) {
                var answer = { contextId: 1, repositoryId: 1, state: 'Known', version: version, headSha: 'h', entries: files.split(' ').map(function (f) { return { path: f, kind: 'M' }; }) };
                if (gap !== undefined) answer.gap = gap;
                before = now; now = State.takePending(State.askPending(now, 1, BigInt(version)), 1, answer); found.push(State.changedFiles(before.get(1), now.get(1)).join(' '));
            }
            status(1, '1', '7:3.1'); list('1', 'a', '7:3.1'); status(2, '2', '7:3.1'); list('3', 'a b', {{gap}});
            var last = {{gap}} === undefined ? '7:3.1' : {{gap}} || '7:4.0';
            status(2, '3', last); status(3, '4', last); list('4', 'a b c', last);
            """);
        Assert.Equal(["", news, "c"], scripts.Get<string[]>("found"));
    }

    private const string Away = """
        var away = false, fails = false, plain = server.change, set = host.setPending;
        server.change = function (url) { return fails && /pending/.test(url) ? { status: 500, body: {} } : plain(url); };
        function statuses() { return [1, 2, 3].map(function (i) { return { repositoryId: i, count: away ? null : lists[i].count, state: away ? 'Unknown' : 'Known', version: away ? null : lists[i].version }; }); }
        host.setPending = function (given) { set(away ? statuses() : given); };
        function signs() { return drawing.list.edits.count; }
        """;

    // The commit and the saves.

    /// <summary>The commit goes first and its circles run. What was saved in that time is taken together afterwards.</summary>
    [Fact]
    public void Saves_wait_for_a_commit_and_its_circles()
    {
        var host = Host().Run("""
            var looks = [], moves = [], runs = 0, frame = C.boundsForSaves, went = C.overview, aimed = C.target;
            function watch(own) { return function (c) { var was = JSON.stringify(C.snapshot(c).view), r = own.apply(this, arguments); if (JSON.stringify(C.snapshot(c).view) !== was) moves.push(world.now); return r; }; }
            C.boundsForSaves = function () { looks.push([world.now, moves.length ? world.now - moves[moves.length - 1] : 1e9, C.isMoving(camera), drawing.list.pulses.count > 0]); return frame.apply(this, arguments); };
            C.target = watch(aimed); C.overview = watch(went);
            save(2, ['M src/web.cs']);
            server.data = gmThree('g2', 7); server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 6; }); tip = 6; host.load();
            """).Go(300);
        Assert.True(host.Is("moves.length > 1 && looks.length === 1"), host.Text("JSON.stringify([moves, looks])")); // the commit did not wait for the save before it
        host.Run("save(1, ['M src/api.cs']);").Go(700).Run("save(3, ['M src/lib.cs']);").Go(15000);
        Assert.True(host.Is("looks.length === 2 && looks[1][1] >= 4000 && !looks[1][2] && !looks[1][3]"), host.Text("JSON.stringify([moves, looks])"));
        Assert.True(host.Is("holds([[1, 'src/api.cs'], [3, 'src/lib.cs']])"));
    }

    /// <summary>A save in view moves nothing, so the next one elsewhere does not wait for it.</summary>
    [Fact]
    public void Only_a_movement_makes_the_next_one_wait()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(6000).Run("var one = goalNow(); save(1, ['M src/api.cs']);").Go(500);
        Assert.True(host.Is("goalNow() === one"));
        host.Run("save(3, ['M src/lib.cs']);").Go(200);
        Assert.True(host.Is("goalNow() !== one"));
    }

    [Theory]
    [InlineData("host.setFollowing(false);")]
    [InlineData("host.setShown(false);")]
    [InlineData("page.hidden = true; page.fire('visibilitychange');")]
    public void A_movement_that_waits_is_forgotten_when_nobody_follows_or_looks(string act)
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(1500).Run("save(3, ['M src/lib.cs']);").Go(1000).Run(act + " var one = goalNow();").Go(8000);
        Assert.True(host.Is("goalNow() === one"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    // At rest.

    [Fact]
    public void A_ring_outside_of_the_view_asks_for_no_frames()
    {
        var host = Host(false).Run("host.fit();").Go(3000).Run("var at = gmScreen(3, 'src/lib.cs'); for (var i = 0; i < 12; i++) parts.stage.fire('wheel', point(gmScreen(3, 'src/lib.cs'), { deltaY: -300, deltaMode: 0 }));").Go(5000);
        host.Run("touched = []; save(1, ['M src/api.cs']);").Go(150);
        Assert.True(host.Is("touched.length === 1 && drawing.list.pulses.count === 0 && world.frames.size === 0"), host.Text("JSON.stringify([touched, drawing.list.pulses.count, world.frames.size])"));
        // One in view does.
        host.Run("save(3, ['M src/lib.cs']);").Go(100);
        Assert.True(host.Is("drawing.list.pulses.count === 1 && world.frames.size === 1"));
        host.Go(2000);
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void It_is_never_nearer_than_the_folder_allows()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(6000);
        Assert.True(host.Is("""
            (function () { var node = M.nodeAt(layoutNow.model, 1, 'src/api.cs'), b = layoutNow.bubbles[layoutNow.bubbleOf[node]], k = C.snapshot(camera).view.k; return 2 * b.r * k <= 0.4 * 700 + 1; })()
            """));
    }

    [Fact]
    public void A_new_file_is_followed_too_and_an_earlier_moment_stays()
    {
        var host = Host().Run("save(2, ['A brand/new.cs']);").Go(6000);
        Assert.True(host.Is("holds([[2, 'brand/new.cs']]) && touched.length === 1"));
        host.Run("host.previous();").Go(6000).Run("var one = goalNow(); touched = []; save(1, ['M src/api.cs']);").Go(6000);
        Assert.True(host.Is("goalNow() === one && touched.length === 0"));
    }
}
