namespace GrayMoon.App.Tests.Activity;

/// <summary>The way of the circles to another size and place (<c>glide</c> in <c>activity-scene.js</c>, <c>carry</c> in <c>activity-camera.js</c>, and the host).</summary>
public sealed class ActivityGrowthScriptTests
{
    private const string Map = """
        var all = gmWorkspace(8, 5, 8).map(function (r) { return Object.assign(r, { dependsOn: [] }); }), number = 0;
        function many(count, folder, from) { return Array.from({ length: count }, function (_, i) { return (folder || 'many') + '/n' + ((from || 0) + i) + '.cs'; }); }
        var model = gmModel(gmData('g0', all)), layout = L.create(model), scene = gmScene(model, layout), view = gmView(layout), now = 1000, wrong = [];
        function draw(ms) { now += ms; S.update(scene, view, now); }
        function glide(options) { return S.glide(scene, now, Object.assign({ held: -1, middle: null, isStill: false }, options)); }
        /** The circle of a repository in the list, which is what is drawn and what a click hits. */
        function circle(r) { var n = scene.list.nodes; for (var i = 0; i < n.under; i++) if (n.node[i] === r) return { x: n.x[i], y: n.y[i], r: n.r[i] }; }
        draw(0);
        """;

    private static ActivityScripts Scripts() => new ActivityScripts().Run(Map);

    [Fact]
    public void A_circle_goes_to_its_new_size_without_a_jump_both_ways()
    {
        var scripts = Scripts().Run("""
            function way() { var sizes = [circle(0).r]; for (var i = 0; i < 50; i++) { draw(16); sizes.push(circle(0).r); } return sizes; }
            var small = circle(0).r;
            L.keep(layout, 1, many(400)); glide(); var up = way();
            L.keep(layout, 1, []); glide(); var wait = way();
            L.tighten(layout, Infinity); glide(); var down = way(), isOver = !S.isAnimating(scene, now + 1000) || scene.glide === null;
            function steps(list) { return list.slice(1).map(function (r, i) { return r - list[i]; }); }
            """);
        Assert.True(scripts.Is("up[50] > small * 1.3 && wait.every(function (r) { return r === up[50]; }) && Math.abs(down[50] - small) < 0.01 && isOver"), scripts.Text("[small, up[50], down[50]].join()"));
        Assert.True(scripts.Is("steps(up).every(function (d) { return d >= 0 && d < (up[50] - small) * 0.12; }) && steps(down).every(function (d) { return d <= 0 && d > (small - up[50]) * 0.12; })"), scripts.Text("steps(up).join()"));
        Assert.True(scripts.Is("up[20] < up[50] && up[39] === up[50]")); // 600 ms
    }

    [Theory]
    [InlineData("S.set(scene, { reducedMotion: true }); L.keep(layout, 1, many(400)); glide();")]
    [InlineData("L.keep(layout, 1, many(400)); glide({ isStill: true });")]
    [InlineData("L.keep(layout, 1, many(400)); glide(); draw(50); S.set(scene, { reducedMotion: true });")]
    public void With_reduced_motion_and_out_of_sight_it_is_there_at_once(string change)
    {
        var scripts = Scripts().Run(change + " draw(16);");
        Assert.True(scripts.Is("Math.abs(circle(0).r - layout.repositories[0].r) < 0.01 && circle(0).r > 200 && scene.glide === null"));
    }

    /// <summary>Saves, deletions, commits, commits undone and calm in any order, each while the last one can be on its way.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(11)]
    public void Nothing_covers_something_else_and_nothing_jumps_at_any_moment(int seed)
    {
        var scripts = Scripts().Run($$"""
            var random = gmRandom({{seed}}), lists = {}, glides = 0, generation = 0;
            function pick(n) { return Math.floor(random() * n); }
            function places(l) {
                var found = new Map();
                l.repositories.forEach(function (a) {
                    found.set('r' + a.id, [a.x + a.cx, a.y + a.cy, a.r]);
                    a.bubbles.forEach(function (n) { var b = l.bubbles[n]; found.set('b' + b.id, [b.x, b.y, b.r]); b.files.forEach(function (f) { found.set('f' + f, [l.x[f], l.y[f], l.part ? l.part[f] : 1]); }); });
                });
                return found;
            }
            function check(l, what) {
                l.repositories.forEach(function (a, i) {
                    l.repositories.slice(i + 1).forEach(function (b) { if (a.r + b.r > Math.hypot(a.x + a.cx - b.x - b.cx, a.y + a.cy - b.y - b.cy) + 1e-6) wrong.push(what + ': repositories'); });
                    a.bubbles.forEach(function (n, j) {
                        var p = l.bubbles[n];
                        if (p.r <= 0) return;
                        if (Math.hypot(p.x - a.x - a.cx, p.y - a.y - a.cy) + p.r > a.r + 1e-5) wrong.push(what + ': a folder outside');
                        a.bubbles.slice(j + 1).forEach(function (m) { var q = l.bubbles[m]; if (q.r > 0 && p.r + q.r > Math.hypot(p.x - q.x, p.y - q.y) + 1e-5) wrong.push(what + ': folders'); });
                        p.files.forEach(function (f) { var part = l.part ? l.part[f] : 1; if (part > 0 && Math.hypot(l.x[f] - a.x - a.cx, l.y[f] - a.y - a.cy) + L.FILE_R * p.scale * part > a.r + 1e-5) wrong.push(what + ': a file outside'); });
                    });
                });
            }
            for (var round = 0; round < 45 && wrong.length === 0; round++) {
                var r = 1 + pick(8), list = lists[r] || (lists[r] = []), kind = pick(6), before = places(scene.layout), old = layout, own = all[r - 1];
                if (kind < 2) list.push.apply(list, many(1 + pick(kind ? 150 : 10), ['new' + pick(4), 'src/Part' + pick(4), 'src/Part1/Area' + pick(6)][pick(3)], round * 1000));
                if (kind === 2) list.splice(pick(list.length + 1), pick(100));
                if (kind === 3) L.tighten(layout, Infinity);
                if (kind === 4) own.commits = own.commits.concat([{ sha: 'x' + round, at: 90000 + round, files: list.splice(0, pick(40)).concat(['deep' + pick(3) + '/c' + round]).map(function (p) { return 'A ' + p; }) }]);
                if (kind === 5 && own.commits.length > 1) own.commits = own.commits.slice(0, -1);
                if (kind > 3) { model = gmModel(gmData('g' + ++generation, all)); layout = L.update(layout, model); }
                Object.keys(lists).forEach(function (id) { L.keep(layout, +id, lists[id]); });
                if (layout !== old) S.replace(scene, model, layout);
                var by = glide({ middle: { x: 0, y: 0 } }), what = round + ' kind ' + kind, last = places(scene.layout);
                if (scene.glide) glides++;
                // It begins where everything was, moved with the camera.
                before.forEach(function (p, key) { var q = last.get(key); if (q && (key[0] === 'r' || layout === old) && Math.hypot(p[0] + by.x - q[0], p[1] + by.y - q[1]) + (key[0] === 'f' ? 0 : Math.abs(p[2] - q[2])) > 1e-6) wrong.push(what + ': ' + key + ' jumps at the start'); });
                for (var i = pick(2) ? 40 : pick(30); i > 0; i--) {
                    draw(16); check(scene.layout, what + ' ' + i);
                    var is = places(scene.layout); is.forEach(function (p, key) { var q = last.get(key); if (q && Math.hypot(p[0] - q[0], p[1] - q[1]) > 60) wrong.push(what + ': ' + key + ' jumps'); }); last = is;
                }
            }
            wrong = wrong.slice(0, 5);
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("glides > 20"));
    }

    [Fact]
    public void A_click_hits_what_is_drawn_on_the_way()
    {
        var scripts = Scripts().Run("""
            L.keep(layout, 1, many(600)); glide();
            var tests = 0;
            for (var i = 0; i < 12; i++) {
                draw(40);
                for (var r = 0; r < model.repoCount; r++) {
                    var c = circle(r), x = c.x * view.k + view.x, y = (c.y - c.r) * view.k + view.y, inside = S.hit(scene, view, x, y + 2), outside = S.hit(scene, view, x, y - 2);
                    if (!inside || model.repoOf[inside.node] !== r) wrong.push(i + ' not hit ' + r);
                    if (outside && outside.kind === 'area' && outside.node === r) wrong.push(i + ' hit outside ' + r);
                    tests++;
                }
            }
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.Equal(96, scripts.Number("tests"));
    }

    /// <summary>The repository that the person looks at stands still, and so does a held file.</summary>
    [Theory]
    [InlineData("middle: { x: at.x, y: at.y }")]
    [InlineData("held: file")]
    public void What_the_person_looks_at_stands_still(string anchor)
    {
        var scripts = Scripts().Run($$"""
            // The neighbour of the one that grows, which goes aside the farthest.
            function far(r) { var a = layout.repositories[r]; return [a.x, a.y]; }
            var was = layout.repositories.map(function (_, r) { return far(r); }), starts = new Map();
            L.keep(layout, 1, many(900));
            var ways = was.map(function (p, r) { return Math.hypot(p[0] - far(r)[0], p[1] - far(r)[1]); }), most = ways.indexOf(Math.max.apply(null, ways));
            var at = circle(most), file = model.firstNode[most]; while (!model.isFile[file]) file++;
            var spot = [scene.layout.x[file], scene.layout.y[file]], start = scene.rest, x = start.x[file], y = start.y[file], by = glide({ {{anchor}} });
            for (var i = 0; i < 50; i++) { var d = Math.hypot(scene.layout.x[file] - by.x - x, scene.layout.y[file] - by.y - y); if (d > 1e-6) wrong.push(i + ' is off by ' + d); draw(16); }
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("ways[most] > 5 && Math.abs(Math.hypot(by.x, by.y) - ways[most]) < 1e-6"), scripts.Text("ways.join()"));
    }

    /// <summary>Under the hand of the person the end of a way moves. What is on its way does not jump for that.</summary>
    [Fact]
    public void A_drag_begins_in_the_middle_of_a_movement_without_a_jump()
    {
        var scripts = Scripts().Run("""
            L.keep(layout, 1, many(900)); glide(); draw(100);
            var before = circle(1), others = circle(0), a = layout.repositories[1];
            L.move(layout, 1, a.x + 3, a.y); S.update(scene, view, now);
            var after = circle(1), same = circle(0);
            for (var i = 0; i < 50; i++) draw(16);
            var end = circle(1);
            """);
        Assert.True(scripts.Is("Math.abs(after.x - before.x - 3) < 0.01 && Math.abs(after.y - before.y) < 0.01 && same.x === others.x && same.r === others.r"));
        Assert.True(scripts.Is("Math.abs(end.x - a.x - a.cx) < 0.01 && Math.abs(end.y - a.y - a.cy) < 0.01"));
    }

    [Fact]
    public void The_names_of_the_repositories_do_not_come_and_go_on_the_way()
    {
        var scripts = Scripts().Run("""
            function names() { var l = scene.list.labels, found = []; for (var i = 0; i < l.count; i++) if (l.id[i] >= 0 && l.id[i] < model.repoCount) found.push(l.text[i]); return found.sort(); }
            for (var i = 0; i < 80; i++) draw(16);
            var changes = {}, last = names(), first = last.length;
            L.keep(layout, 1, many(300)); glide();
            for (i = 0; i < 80; i++) { draw(16); var is = names(); is.concat(last).forEach(function (n) { if ((is.indexOf(n) < 0) !== (last.indexOf(n) < 0)) changes[n] = (changes[n] || 0) + 1; }); last = is; }
            """);
        Assert.True(scripts.Is("first > 3 && last.length === first && Object.keys(changes).every(function (n) { return changes[n] <= 2; })"), scripts.Text("first + ' names, ' + last.length + ' at the end, ' + JSON.stringify(changes)"));
    }

    // In the page.

    private static HostScripts Host() => new HostScripts().Run("""
        server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; });
        var lists = {};
        server.change = function (url) { var id = /activity\/pending\/(\d+)$/.exec(url); return !id ? null : lists[id[1]] ? { status: 200, body: lists[id[1]] } : { status: 404, body: {} }; };
        function list(id, version, count) {
            lists[id] = { contextId: 1, repositoryId: id, state: 'Known', version: String(version), headSha: ['api', 'web', 'lib'][id - 1] + 5, count: count, entries: Array.from({ length: count }, function (_, i) { return { path: 'many/n' + i + '.cs', oldPath: null, kind: 'A', isStaged: false, isChanged: true, isConflicted: false }; }) };
            host.setPending([{ repositoryId: id, count: count, state: 'Known', version: String(version) }]);
        }
        var scene = null, update = S.update, watch = function () { }; S.update = function (s) { scene = s; var result = update.apply(this, arguments); watch(); return result; };
        /** A circle as it is on the screen. */
        function seen(r) { var n = scene.list.nodes, v = drawing.at; for (var i = 0; i < n.under; i++) if (n.node[i] === r) return [n.x[i] * v.k + v.x, n.y[i] * v.k + v.y, n.r[i], n.r[i] * v.k]; }
        """).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000);

    [Fact]
    public void The_circle_follows_the_files_while_the_map_is_open()
    {
        var host = Host().Run("var small = seen(0)[2], sizes = []; watch = function () { sizes.push(seen(0)[2]); }; list(1, 2, 300);").Go(3000).Run("var large = seen(0)[2], up = sizes; sizes = []; list(1, 3, 0);").Go(8000)
            .Run("var soon = seen(0)[2];").Go(4000).Run("var end = seen(0)[2];");
        Assert.True(host.Is("large > small * 1.5 && soon === large && Math.abs(end - small) < 0.01"), host.Text("[small, large, soon, end].join()"));
        Assert.True(host.Is("new Set(up).size > 20 && new Set(sizes).size > 20"), host.Text("[new Set(up).size, new Set(sizes).size].join()"));
    }

    /// <summary>A person looks at one repository, and another one grows or gets smaller.</summary>
    [Fact]
    public void A_view_that_the_person_moved_stays_where_it_is()
    {
        var host = Host().Run("parts.stage.fire('wheel', point({ x: seen(1)[0], y: seen(1)[1] }, { deltaY: -300, deltaMode: 0 }));").Go(1000)
            .Run("host.zoom(1);").Go(1000);
        // The one in the middle of the picture is the one that the person looks at.
        host.Run("var s = seen(1); press({ x: 20, y: 20 }); move({ x: 20 + size()[0] / 2 - s[0], y: 20 + size()[1] / 2 - s[1] }); release({ x: 20 + size()[0] / 2 - s[0], y: 20 + size()[1] / 2 - s[1] }); function size() { return [parts.stage.clientWidth, parts.stage.clientHeight]; }").Go(1000);
        host.Run("""
            var most = 0, before = null, k = drawing.at.k;
            function place() { var a = scene.target.repositories[1]; return a.x + '/' + a.y; }
            function look() { var s = seen(1); if (!before) before = s; most = Math.max(most, Math.hypot(s[0] - before[0], s[1] - before[1])); }
            look(); var was = place(); list(1, 2, 900);
            """);
        for (var i = 0; i < 60; i++) host.Go(50).Run("look();");
        Assert.True(host.Is("was !== place()"), "the neighbour did not go aside: this shows nothing");
        host.Run("list(1, 3, 0);");
        for (var i = 0; i < 240; i++) host.Go(50).Run("look();");
        Assert.True(host.Is("scene.target.repositories[0].r < 200 && most < 0.01 && drawing.at.k === k"), host.Text("[scene.target.repositories[0].r, most, k, drawing.at.k].join()"));
    }

    /// <summary>The map has the end of the way from the start, and the picture is still on it: a click is about the picture.</summary>
    [Fact]
    public void A_click_in_the_page_selects_the_file_that_is_drawn_there_on_the_way()
    {
        var host = Host().Run("""
            var wrong = [], far = 0;
            list(1, 2, 900);
            """);
        for (var i = 0; i < 40; i++) host.Go(50).Run("""
            // Of the two neighbours one can stand still, when the picture goes along with it.
            var found = [[2, 'docs/web1.md'], [3, 'docs/lib1.md']].filter(function (f) {
                var at = gmScreen(f[0], f[1]), end = L.placeOf(scene.target, gmNode(f[0], f[1]));
                return Math.hypot(end.x * drawing.at.k + drawing.at.x - at.x, end.y * drawing.at.k + drawing.at.y - at.y) > 12;
            })[0];
            if (found) { var at = gmScreen(found[0], found[1]); press(at); release(at); }
            """).Go(1).Run("if (found) { far++; host.outline(0, 1); if (!last().selection || last().selection.path !== found[1]) wrong.push(JSON.stringify(last().selection)); }");
        Assert.Equal([], host.Get<string[]>("wrong"));
        Assert.True(host.Is("far > 0"), "nothing was on its way: this shows nothing");
    }

    /// <summary>The frame of the last saves goes along too. Else the next one would hold an empty place where the repository was.</summary>
    [Fact]
    public void The_frame_of_the_saves_goes_along_with_a_repository_that_makes_room()
    {
        var host = Host().Run("""
            var camera = window.grayMoonActivity.camera, whole = camera.isWholeMap, ask = camera.boundsForSaves, by = 0, carry = camera.carry, asked = null, frames = [];
            camera.carry = function (c, x, y) { by += Math.hypot(x, y); return carry.apply(this, arguments); };
            camera.boundsForSaves = function () { return asked = ask.apply(this, arguments); };
            camera.isWholeMap = function (c, b) { frames.push([b.left - asked.left, b.top - asked.top, b.right - asked.right, b.bottom - asked.bottom].reduce(function (m, d) { return Math.max(m, Math.abs(d)); }, 0)); return whole.apply(this, arguments); };
            // Each call has the state of all repositories, as in the App.
            var set = host.setPending, known = {}; host.setPending = function (some) { some.forEach(function (one) { known[one.repositoryId] = one; }); return set(Object.keys(known).map(function (id) { return known[id]; })); };
            host.setFollowing(true); list(1, 1, 0); list(2, 1, 0);
            """).Go(3000).Run("frames = []; by = 0; list(2, 2, 3);").Go(2500).Run("var first = frames.length; list(1, 2, 900);").Go(700).Run("list(1, 3, 0);").Go(300).Run("list(2, 3, 4);").Go(5000);
        Assert.True(host.Is("first > 0 && frames.length > first && by > 20"), host.Text("[first, frames.length, by].join()") + " shows nothing");
        Assert.InRange(host.Number("frames[frames.length - 1]"), 0, 0.01);
    }

    /// <summary>Neither a list that arrives during a drag nor the time that is over settles something under the hand.</summary>
    [Fact]
    public void No_circle_gets_smaller_while_something_is_dragged()
    {
        var host = Host().Run("list(1, 2, 300);").Go(3000).Run("""
            var large = seen(0)[2], at = gmScreen(2, 'docs/web1.md'); press(at); move({ x: at.x + 30, y: at.y + 5 });
            list(1, 3, 0);
            """).Go(20000).Run("var held = seen(0)[2]; move({ x: at.x + 31, y: at.y + 5 }); release({ x: at.x + 31, y: at.y + 5 });").Go(500).Run("var soon = seen(0)[2];").Go(12000);
        Assert.True(host.Is("held === large && soon === large && seen(0)[2] < large * 0.8"), host.Text("[large, held, soon, seen(0)[2]].join()"));
        host.Run("list(1, 4, 300);").Go(3000).Run("list(1, 5, 0);").Go(8000).Run("large = seen(0)[2]; at = gmScreen(2, 'docs/web1.md'); press(at); move({ x: at.x + 30, y: at.y + 5 });").Go(20000).Run("held = seen(0)[2]; release({ x: at.x + 30, y: at.y + 5 });").Go(2000);
        Assert.True(host.Is("held === large && seen(0)[2] < large * 0.8"), host.Text("[large, held, seen(0)[2]].join()"));
    }

    [Fact]
    public void A_map_without_its_timeline_is_refused_before_it_listens_to_anything()
    {
        var host = new HostScripts().Run("""
            var heard = 0, error = '', listen = page.addEventListener; page.addEventListener = function () { heard++; return listen && listen.apply(this, arguments); };
            try { window.grayMoonActivity.host.mount(root, { workspaceId: 1, contextId: 1, visit: 'a visit' }); } catch (e) { error = e.message; }
            """);
        Assert.Contains("timelineElement", host.Text("error"));
        Assert.Equal(0, host.Number("heard"));
    }

    /// <summary>The size means the number of files, and not the moment that is shown.</summary>
    [Fact]
    public void Steps_through_the_history_move_nothing()
    {
        var host = Host().Run("list(1, 2, 200);").Go(3000).Run("function places() { return scene.target.repositories.map(function (a) { return [a.x, a.y, a.cx, a.cy, a.r].join(); }).join(); } var before = places(), others = [];");
        for (var i = 0; i < 4; i++) host.Run("host.previous();").Go(3000).Run("if (places() !== before) others.push('back');");
        host.Run("host.last();").Go(20000).Run("if (places() !== before) others.push('now');");
        Assert.True(host.Is("scene.target.repositories[0].r > 130"));
        Assert.Equal("", host.Text("others.join()"));
    }
}
