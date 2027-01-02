namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// The places at a moment of the history (<c>activity-moment.js</c>, <c>glideSizes</c> in <c>activity-scene.js</c>, and the host): the circle of a repository, and that of a folder, has
/// the size that the files need which the branch touched up to the shown commit.
/// </summary>
public sealed class ActivityMomentScriptTests
{
    private const string Map = """
        var T = window.grayMoonActivity.moment, model = gmModel(gmData('g0', gmWorkspace(8, 5, 8))), layout = L.create(model), moment = T.create(layout), wrong = [];
        function at(position, also) { M.seek(model, position); return T.fit(moment, also || []); }
        function circles(l) { return l.repositories.map(function (a) { return { x: a.x + a.cx, y: a.y + a.cy, r: a.r }; }); }
        function everything(l) { return JSON.stringify([circles(l), l.bubbles.map(function (b) { return [b.x, b.y, b.r]; }), Array.from(l.x), Array.from(l.y), l.part ? Array.from(l.part) : 0]); }
        function check(l, what, apart) {
            var all = circles(l);
            all.forEach(function (p, i) { all.slice(i + 1).forEach(function (q, j) { if (!(apart && apart(i, i + 1 + j)) && p.r + q.r > Math.hypot(p.x - q.x, p.y - q.y) + 1e-6) wrong.push(what + ': repositories'); }); });
            l.repositories.forEach(function (a, r) {
                a.bubbles.forEach(function (n) {
                    var b = l.bubbles[n];
                    if (b.r > 0 && Math.hypot(b.x - all[r].x, b.y - all[r].y) + b.r > all[r].r + 1e-5) wrong.push(what + ': a folder outside');
                    b.files.forEach(function (f) { if (l.part && l.part[f] > 0 && Math.hypot(l.x[f] - all[r].x, l.y[f] - all[r].y) + L.FILE_R * b.scale * l.part[f] > all[r].r + 1e-5) wrong.push(what + ': a file outside'); });
                });
            });
        }
        """;

    private static ActivityScripts Scripts() => new ActivityScripts().Run(Map);

    [Fact]
    public void The_circles_and_folders_grow_with_the_touched_files_and_end_as_the_layout_has_them()
    {
        var scripts = Scripts().Run("""
            var start = circles(at(0)), last = null, folders = null;
            for (var p = 0; p <= model.stepCount; p++) {
                var is = at(p), now = circles(is), sizes = is.bubbles.map(function (b) { return b.r; });
                check(is, 'at ' + p);
                if (last && now.some(function (c, r) { return c.r < last[r].r - 1e-9; })) wrong.push('a smaller circle at ' + p);
                if (folders && sizes.some(function (r, n) { return r < folders[n] - 1e-9; })) wrong.push('a smaller folder at ' + p);
                // Each file that was touched, and no other one.
                for (var f = 0; f < model.nodeCount; f++) if (model.isFile[f] && layout.bubbleOf[f] >= 0 && (is.part[f] === 1) !== (model.net[f] !== 0)) wrong.push('file ' + f + ' at ' + p);
                last = now; folders = sizes;
            }
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("start.every(function (c) { return c.r === L.EMPTY_R; }) && layout.repositories.every(function (a) { return a.r > 2 * L.EMPTY_R; })"));
        Assert.True(scripts.Is("JSON.stringify(last) === JSON.stringify(circles(layout)) && JSON.stringify(folders) === JSON.stringify(layout.bubbles.map(function (b) { return b.r; }))"));
    }

    /// <summary>A step, a jump, back, another selection in between, and a map that was just opened.</summary>
    [Fact]
    public void The_same_moment_has_the_same_places_on_every_way()
    {
        var scripts = Scripts().Run("""
            var before = JSON.stringify(L.snapshot(layout)), known = [], random = gmRandom(3), file = layout.bubbleOf.length - 1;
            while (!(model.isFile[file] && layout.bubbleOf[file] >= 0)) file--;
            for (var p = 0; p <= model.stepCount; p++) known.push(everything(at(p)));
            for (var i = 0; i < 60; i++) { p = Math.floor(random() * known.length); if (i % 3 === 0) at(p, [file]); if (everything(at(p)) !== known[p]) wrong.push('at ' + p); }
            moment = T.create(layout);
            if (everything(at(17)) !== known[17]) wrong.push('opened');
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("new Set(known).size > 30 && before === JSON.stringify(L.snapshot(layout))")); // what is stored is the layout, which knows nothing of the moment
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void A_dragged_circle_keeps_its_middle_and_the_others_keep_away_from_it(int count)
    {
        var scripts = Scripts().Run($$"""
            var pinned = [2, 5, 6].slice(0, {{count}});
            pinned.forEach(function (r, i) { var a = layout.repositories[r]; L.move(layout, r, a.x + 150 * (i + 1), a.y - 90 * i); L.makeRoom(layout, r); });
            var full = circles(layout);
            for (var p = 0; p <= model.stepCount; p++) {
                var is = at(p), now = circles(is);
                check(is, 'at ' + p, function (i, j) { return pinned.indexOf(i) >= 0 && pinned.indexOf(j) >= 0; });
                pinned.forEach(function (r) { if (Math.hypot(now[r].x - full[r].x, now[r].y - full[r].y) > 1e-9) wrong.push(r + ' moved at ' + p); });
            }
            var start = circles(at(0));
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("start.some(function (c, r) { return Math.hypot(c.x - full[r].x, c.y - full[r].y) > 30; })"));
    }

    [Fact]
    public void What_is_selected_is_there_before_something_touched_it()
    {
        var scripts = Scripts().Run("""
            var file = layout.bubbleOf.length - 1;
            while (!(model.isFile[file] && layout.bubbleOf[file] >= 0)) file--;
            var r = model.repoOf[file], without = at(0).repositories[r].r, is = at(0, [file]), b = is.bubbles[is.bubbleOf[file]];
            check(is, 'selected');
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("is.part[file] === 1 && b.r > 0 && is.repositories[r].r > without && Math.hypot(is.x[file] - b.x, is.y[file] - b.y) < b.r"));
    }

    /// <summary>Nothing else is pinned, so the picture after the drop is the one that the hand left.</summary>
    [Fact]
    public void A_repository_that_is_let_go_at_an_earlier_moment_stays_where_the_hand_left_it()
    {
        var scripts = Scripts().Run("""
            function apart(l) { var c = circles(l); return c.map(function (p) { return [p.x - c[3].x, p.y - c[3].y]; }); }
            var is = at(6), stored = JSON.stringify(L.snapshot(layout)), a = is.repositories[3];
            T.drag(moment, 3, a.x + 20, a.y + 400); T.drag(moment, 3, a.x + 12, a.y + 300);
            var isStored = JSON.stringify(L.snapshot(layout)) !== stored, left = apart(is);
            T.drop(moment, 3); L.makeRoom(layout, 3);
            var after = apart(at(6)), far = after.reduce(function (m, p, r) { return Math.max(m, Math.hypot(p[0] - left[r][0], p[1] - left[r][1])); }, 0);
            check(at(6), 'after');
            """);
        Assert.False(scripts.Is("isStored"));
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("L.isPinned(layout, 3) && far < 25"), scripts.Text("String(far)"));
    }

    // The way there.

    private const string Scene = """
        M.seek(model, 0);
        var shown = T.fit(moment, []), scene = gmScene(model, shown), view = gmView(layout), now = 1000;
        function draw(ms) { now += ms; S.update(scene, view, now); }
        function step(position) { shown = at(position); return S.glideSizes(scene, now, { held: -1, selected: -1, middle: null, transform: view, isStill: false, target: shown }); }
        function drawn(r) { return circles(scene.layout)[r]; }
        draw(0);
        """;

    /// <summary>A step that is shown for 30 ms, and the next one: nothing jumps, nothing covers something else, and the end is the same as at once.</summary>
    [Theory]
    [InlineData(32)]
    [InlineData(200)]
    [InlineData(900)]
    public void Steps_run_into_each_other_without_a_jump(int pause)
    {
        var scripts = Scripts().Run(Scene + $$"""
            var steps = 0;
            for (var p = 1; p <= model.stepCount; p++) {
                var before = circles(scene.layout);
                if (!step(p)) wrong.push('not done at ' + p);
                circles(scene.layout).forEach(function (c, r) { if (Math.hypot(c.x - before[r].x, c.y - before[r].y) + Math.abs(c.r - before[r].r) > 1 / view.k) wrong.push('a jump at ' + p); });
                for (var t = 0; t < {{pause}}; t += 16) { draw(16); check(scene.layout, 'after ' + p); if (scene.glide) steps++; }
            }
            draw(700);
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong.slice(0, 5)"));
        Assert.True(scripts.Is("steps > 40 && scene.glide === null && scene.layout === shown && JSON.stringify(circles(shown)) === JSON.stringify(circles(layout))"), scripts.Text("String(steps)"));
    }

    [Fact]
    public void The_way_back_ends_at_the_small_circles_and_with_reduced_motion_it_is_there_at_once()
    {
        var scripts = Scripts().Run(Scene + """
            step(model.stepCount); draw(700); var large = drawn(0).r; step(0); draw(100); var between = drawn(0).r; draw(600); var small = drawn(0).r;
            S.set(scene, { reducedMotion: true }); step(model.stepCount); var soon = drawn(0).r, isMoving = scene.glide !== null;
            """);
        Assert.True(scripts.Is("small === L.EMPTY_R && between < large && between > small && soon === large && !isMoving"), scripts.Text("[large, between, small, soon].join()"));
    }

    /// <summary>The smallest circle has its name.</summary>
    [Fact]
    public void A_repository_without_a_touched_file_is_there_with_its_name()
    {
        var scripts = Scripts().Run(Scene + "view = gmView(shown); draw(3000); draw(3000); var named = scene.list.labels.id.slice(0, scene.list.labels.count);");
        Assert.True(scripts.Is("model.manifest.repositories.every(function (_, r) { return Array.from(named).indexOf(r) >= 0; }) && gmNodes(scene).filter(function (n) { return n.under && n.node < 8 && n.r === L.EMPTY_R; }).length === 8"), scripts.Text("Array.from(named).join()"));
    }

    // In the page.

    /// <summary>At Now, following, with 200 files in `api` that no commit has.</summary>
    private static HostScripts Host() => new HostScripts("gmThree('g1', 12)").Run("""
        server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 11; });
        var list = { contextId: 1, repositoryId: 1, state: 'Known', version: '1', headSha: 'api11', count: 200, entries: Array.from({ length: 200 }, function (_, i) { return { path: 'many/n' + i + '.cs', oldPath: null, kind: 'A', isStaged: false, isChanged: true, isConflicted: false }; }) };
        server.change = function (url) { return /activity\/pending\/1$/.test(url) ? { status: 200, body: list } : /activity\/pending\//.test(url) ? { status: 404, body: {} } : null; };
        var scene = null, update = S.update; S.update = function (s) { scene = s; return update.apply(this, arguments); };
        function files() { host.setPending([{ repositoryId: 1, count: 200, state: 'Known', version: '1' }]); }
        function radii() { return scene.target.repositories.map(function (a) { return a.r; }); }
        /** What is where, whatever the camera does. The folders can have other numbers after a reload. */
        function picture() { var l = scene.target, a = l.repositories[0]; return JSON.stringify([l.repositories.map(function (b) { return [b.x + b.cx - a.x - a.cx, b.y + b.cy - a.y - a.cy, b.r].map(function (v) { return v.toFixed(4); }); }), l.bubbles.map(function (b) { return b.r.toFixed(4); }).sort()]); }
        function screen(r) { var n = scene.list.nodes, v = drawing.at; for (var i = 0; i < n.under; i++) if (n.node[i] === r) return { x: n.x[i] * v.k + v.x, y: n.y[i] * v.k + v.y, r: n.r[i] * v.k }; }
        """).Open().Run("files(); host.setSpeed(2); host.goLive();").Go(8000);

    [Fact]
    public void Steps_through_the_history_give_the_circles_their_size_and_now_brings_it_back()
    {
        var host = Host().Run("var full = picture(), now = radii(), wrong = [], earlier = [];");
        Assert.True(host.Is("now[0] > 100"), host.Text("now.join()"));
        for (var i = 0; i < 36; i++) host.Run("host.previous();").Go(50).Run("earlier.push(picture());");
        host.Run("host.first();").Go(3000).Run("var first = radii();");
        Assert.True(host.Is("first.every(function (r) { return r === 30; })"), host.Text("JSON.stringify([now, first])"));
        host.Run("host.last();").Go(20000);
        Assert.True(host.Is("picture() === full"), host.Text("JSON.stringify([last().isNow, last().playback, radii()])"));
        host.Run("host.goTo(2, 'web3');").Go(3000).Run("var jumped = picture();").Run("host.first();").Go(3000).Run("host.replay();").Go(900).Run("host.pause(); host.goTo(2, 'web3');").Go(3000);
        Assert.True(host.Is("picture() === jumped && earlier.indexOf(jumped) >= 0 && jumped !== full"), host.Text("picture() + ' ' + jumped"));
        host.Run("host.dispose(); gmMount();").Go(3000).Run("files();").Go(3000);
        Assert.True(host.Is("last().moment.sha === 'web3' && picture() === jumped"), host.Text("picture() + ' ' + jumped")); // after a reload
    }

    /// <summary>The arrival of a commit in Live takes nothing away and brings it back.</summary>
    [Fact]
    public void A_commit_that_arrives_in_live_makes_no_circle_smaller()
    {
        var host = Host().Run("""
            var least = radii(), updateIt = S.update, seen = new Set(); S.update = function (s) { seen.add(shown[shown.length - 1][0]); s.target.repositories.forEach(function (a, r) { least[r] = Math.min(least[r], a.r); }); return updateIt.apply(this, arguments); };
            var before = radii(); host.setSpeed(1); server.data = gmThree('g2', 14); host.load();
            """).Go(12000);
        Assert.True(host.Is("seen.size > 2 && least.every(function (r, i) { return r >= before[i] - 1e-6; })"), host.Text("JSON.stringify([before, least, seen.size])"));
    }

    /// <summary>A held file while it plays, and one that is only selected, without Follow, while the person steps. Nothing touched it yet at the first ones.</summary>
    [Theory]
    [InlineData("host.setSpeed(1); host.play(); host.visit(3, 'docs/lib7.md');", "", true)]
    [InlineData("host.visit(3, 'docs/lib7.md'); host.setFollowing(false);", "host.next();", false)]
    public void The_file_that_the_person_chose_stays_where_it_is_while_circles_get_another_size(string choose, string step, bool isHeld)
    {
        var host = Host().Run("host.first();").Go(3000).Run(choose).Go(2500)
            .Run("var at = gmScreen(3, 'docs/lib7.md'), k = drawing.at.k, most = 0, was = picture(), from = shown[shown.length - 1][0];");
        for (var i = 0; i < (isHeld ? 240 : 60); i++)
            host.Run(i % 3 == 0 ? step : "").Go(i % 3 * 100 + 16).Run("var p = gmScreen(3, 'docs/lib7.md'); most = Math.max(most, Math.hypot(p.x - at.x, p.y - at.y));");
        Assert.Equal(isHeld, host.Is("last().isHolding"));
        Assert.True(host.Is("shown[shown.length - 1][0] > from + 4 && picture() !== was && most < 0.01 && drawing.at.k === k"), host.Text("[from, shown[shown.length - 1][0], most, k, drawing.at.k].join()"));
    }

    [Fact]
    public void While_it_plays_the_camera_has_the_shown_commit_in_the_picture_at_its_place_then()
    {
        var host = Host().Run("host.first();").Go(4000).Run("host.setSpeed(1); host.play(); var out = [], steps = new Set();");
        for (var i = 0; i < 400; i++) host.Go(50).Run("""
            var s = scene.state.step;
            if (s >= 0 && !steps.has(s) && !scene.glide) { steps.add(s); var c = screen(scene.model.stepRepo[s]); if (c.x + c.r < 0 || c.y + c.r < 0 || c.x - c.r > 1000 || c.y - c.r > 700) out.push(s + ' ' + JSON.stringify(c)); }
            """);
        Assert.True(host.Is("steps.size > 5"), host.Text("String(steps.size)"));
        Assert.Equal([], host.Get<string[]>("out"));
    }

    [Fact]
    public void A_drag_at_a_commit_leaves_the_repository_under_the_hand_and_the_other_ones_where_they_were()
    {
        var host = Host().Run("host.goTo(2, 'web3');").Go(3000).Run("host.fit();").Go(3000).Run("""
            var others = [screen(0), screen(2)], c = screen(1), grip = { x: c.x + c.r * 0.9, y: c.y }, to = { x: grip.x + 30, y: grip.y + 260 }, hit = S.hit(scene, drawing.at, grip.x, grip.y);
            press(grip); move({ x: grip.x + 10, y: grip.y + 10 }); move(to);
            """).Go(100).Run("var held = screen(1); release(to);").Go(3000);
        Assert.Equal(1, host.Number("hit.node"));
        Assert.True(host.Is("Math.hypot(held.x - c.x - 30, held.y - c.y - 260) < 0.01"), host.Text("JSON.stringify([c, held])"));
        Assert.True(host.Is("Math.hypot(screen(1).x - held.x, screen(1).y - held.y) < 0.01"), host.Text("JSON.stringify([held, screen(1)])"));
        Assert.True(host.Is("[screen(0), screen(2)].every(function (p, i) { return Math.hypot(p.x - others[i].x, p.y - others[i].y) < 40; })"), host.Text("JSON.stringify([others, screen(0), screen(2)])"));
        host.Run("host.select(2, '');").Go(200);
        Assert.True(host.Is("last().selection.isPinned"));
    }

    [Fact]
    public void Escape_takes_back_a_drag_at_a_commit()
    {
        var host = Host().Run("host.goTo(2, 'web3');").Go(3000).Run("host.fit();").Go(3000).Run("var was = picture(), c = screen(1), grip = { x: c.x + c.r * 0.9, y: c.y }; press(grip); move({ x: grip.x + 30, y: grip.y + 200 });").Go(100)
            .Run("var held = picture(); key('Escape'); release(grip);").Go(3000);
        Assert.True(host.Is("held !== was && picture() === was"));
    }

    [Fact]
    public void The_minimap_and_the_whole_map_are_those_of_the_moment()
    {
        var host = Host().Run("host.first();").Go(5000);
        Assert.True(host.Is("[0, 1, 2].every(function (r) { var c = screen(r); return c.x - c.r > 0 && c.x + c.r < 1000 && c.r > 30; })"), host.Text("JSON.stringify([screen(0), screen(1), screen(2)])"));
        host.Run("for (var i = 0; i < 6; i++) host.zoom(1);").Go(2000);
        Assert.Equal(host.Text("scene.target.repositories.map(function (a) { return a.reach; }).join()"), host.Text("parts.map.children.map(function (d) { return d.attributes.r; }).join()"));
    }
}
