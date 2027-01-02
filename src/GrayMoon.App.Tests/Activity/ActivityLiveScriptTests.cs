namespace GrayMoon.App.Tests.Activity;

/// <summary>Live: the map shows where work is going on. What stands out and how, <c>activity-scene.js</c> says; what is live and where the camera goes, <c>activity-host.js</c>.</summary>
[Trait("Category", "Slow")]
public sealed class ActivityLiveScriptTests
{
    // The scene. `all()`: the levels of the marks of api, src/core, one, two, new, read, more, web, pages, pages/a.ts, lib.

    private static ActivityScripts Scripts() => PlaybackScripts.Create().Run(ActivityDimmingScriptTests.Map + """
        var p = scene.list.pulses, two = at(1, 'src/core/two.cs');
        function rings() { var r = scene.list.rings, found = []; for (var i = 0; i < r.count; i++) found.push({ style: S.RING_STYLES[r.style[i]], x: r.x[i], y: r.y[i], r: r.r[i] }); return found; }
        """);

    [Fact]
    public void Everything_that_is_not_live_steps_far_back()
    {
        var scripts = Scripts().Run("show({ live: new Set() }); var nothing = all(); show({ live: new Set([two]) });");
        Assert.True(scripts.Is("/^[0 ]+$/.test(nothing)"), scripts.Text("nothing")); // the map is dark only when something is worked on
        Assert.Equal("11 11 3 0 3 3 3 22 33 3 22", scripts.Text("all()"));
        // After the fade the names of what is dark are gone, and those of the repositories never.
        Assert.Equal("3", scripts.Text("named('one.cs')"));
        Assert.True(scripts.Is("show({}, 700)"));
        Assert.Equal("none 0 1 2", scripts.Text("[named('one.cs'), named('two.cs'), named('api'), named('web')].join(' ')"));
        Assert.True(scripts.Is("!show({}, 700) && !S.isAnimating(scene, now)"));
        // No longer live: as outside of it.
        scripts.Run("show({ live: null });");
        Assert.True(scripts.Is("all() === nothing"));
    }

    [Fact]
    public void What_a_person_looks_at_stands_out_in_the_dark()
    {
        var scripts = Scripts().Run("show({ live: new Set([two]), selected: at(2, 'pages/a.ts') });");
        Assert.Equal("00 11 3 0 3 3 3 00 11 0 22", scripts.Text("all()")); // api: a dependency leads there from the selection
        scripts.Run("show({ selected: -1, matches: [at(1, 'docs/more.md')], hovered: at(2, 'pages') });");
        Assert.Equal("11 11 3 0 3 3 0 22 00 3 22", scripts.Text("all()"));
        // A commit that arrives and is played, with nothing else live.
        scripts.Run("show({ live: new Set(), matches: [], hovered: -1, lit: [2, 3] });");
        Assert.Equal("00 11 0 3 0 0 3 22 33 3 22", scripts.Text("all()"));
    }

    [Fact]
    public void Lines_go_back_too_but_not_those_of_the_selection()
    {
        var scripts = Scripts().Run("""
            function lines() { var c = scene.list.curves, found = []; for (var i = 0; i < c.count; i++) if (c.style[i] !== 3) found.push(S.EDGE_STYLES[c.style[i]] + ' ' + c.level[i]); return found.join(); }
            show({ showAllDependencies: true, live: new Set([two]) });
            """);
        Assert.Equal("dependency 3", scripts.Text("lines()"));
        Assert.Equal("0 1 3", scripts.Text("(function () { var e = scene.list.edges, found = {}; for (var i = 0; i < e.count; i++) found[e.level[i]] = 1; return Object.keys(found).join(' '); })()"));
        scripts.Run("show({ selected: 0 });");
        Assert.Equal("dependency-selected 0", scripts.Text("lines()"));
        scripts.Run("show({ selected: -1, step: 1, lit: [1, 2], live: new Set() });");
        Assert.Equal("dependency-shown 0", scripts.Text("lines()")); // of the commit that is played
    }

    /// <summary>One mark for many files, at each zoom: a sum, one for a part of the folder, or for the whole repository. It is as bright as the live file in it.</summary>
    [Theory]
    [InlineData(0.2)]
    [InlineData(0.05)]
    [InlineData(0.012)]
    public void A_mark_that_stands_for_a_live_file_is_as_bright_as_it(double zoom)
    {
        var scripts = PlaybackScripts.Create().With("zoom", System.Text.Json.JsonSerializer.Serialize(zoom)).Run("""
            var files = Array.from({ length: 900 }, function (_, i) { return 'A big/f' + i + '.cs'; });
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: files }] }, { id: 2, name: 'web', commits: [{ sha: 'w1', at: 2, files: files }] }])); M.seek(model, 2);
            var layout = L.create(model), scene = gmScene(model, layout), live = M.nodeAt(model, 1, 'big/f7.cs'), at = L.placeOf(layout, live), view = { k: zoom, x: 800 - at.x * zoom, y: 450 - at.y * zoom };
            S.set(scene, { live: new Set([live]), edits: new Map([[live, 2]]) }); S.update(scene, view, 0);
            var n = scene.list.nodes, bright = [], dark = 0;
            for (var i = n.under; i < n.count; i++) if (S.NODE_STYLES[n.style[i]].indexOf('aggregate') === 0) { if (n.level[i] === 0) bright.push(S.NODE_STYLES[n.style[i]] + ' ' + n.alpha[i] + ' ' + model.name[model.repoOf[n.node[i]]]); else dark += S.NODE_STYLES[n.style[i]].indexOf('live') < 0 ? 1 : NaN; }
            // Its ring is around that mark.
            S.touch(scene, [live], 1000); S.update(scene, view, 1000);
            var mark = -1; for (var i = n.under; i < n.count; i++) if (n.level[i] === 0) mark = i;
            var p = scene.list.pulses, isAround = p.count === 1 && Math.hypot(p.x[0] - n.x[mark], p.y[0] - n.y[mark]) * zoom < 0.01 && p.r[0] * zoom >= n.r[mark] * zoom - 1e-3;
            """);
        Assert.Equal(["aggregate-live-modified 1 api"], scripts.Get<string[]>("bright")); // in the full color of the change, as a file, and not in the quiet one of a sum
        Assert.True(scripts.Is("dark > 0 && isAround"), scripts.Text("[dark, p.count, p.r[0] * zoom, n.r[mark] * zoom].join()"));
    }

    /// <summary>With the whole map in view the mark of a folder is the live file: also when only new files are in it, when another mark is on the same pixels, and for a whole repository.</summary>
    [Fact]
    public void Far_away_the_mark_of_the_folder_is_the_live_file()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var files = []; for (var d = 0; d < 60; d++) for (var i = 0; i < 3; i++) files.push('A src/d' + d + '/f' + i + '.cs');
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: files }] }, { id: 2, name: 'empty', commits: [] }])); M.seek(model, 1);
            M.setListed(model, 1, ['fresh/new.cs']); M.setListed(model, 2, ['new.cs']);
            var layout = L.create(model); L.keep(layout, 1, ['fresh/new.cs']); L.keep(layout, 2, ['new.cs']);
            function look(node, zoom, edits) {
                var scene = gmScene(model, layout), at = L.placeOf(layout, node), n = scene.list.nodes, found = [];
                S.set(scene, { live: new Set([node]), edits: edits, selected: -1 }); S.update(scene, { k: zoom, x: 800 - at.x * zoom, y: 450 - at.y * zoom }, 0);
                for (var i = n.under; i < n.count; i++) if (n.level[i] === 0) found.push(S.NODE_STYLES[n.style[i]] + ' ' + n.alpha[i]);
                return found.join();
            }
            // Of a commit that arrived, so not uncommitted: none of the sixty is hidden below its neighbour.
            var hidden = []; for (var d = 0; d < 60; d++) { var one = look(M.nodeAt(model, 1, 'src/d' + d + '/f1.cs'), 0.09, new Map()); if (one !== 'aggregate-live-added 1') hidden.push(d + ' ' + one); }
            var fresh = M.nodeAt(model, 1, 'fresh/new.cs'), only = M.nodeAt(model, 2, 'new.cs');
            var isNew = [0.3, 0.09].map(function (zoom) { return look(fresh, zoom, new Map([[fresh, 1]])); }), tiny = look(only, 0.02, new Map([[only, 1]]));
            """);
        Assert.Empty(scripts.Get<string[]>("hidden"));
        Assert.Equal(["aggregate-live-added 1", "aggregate-live-added 1"], scripts.Get<string[]>("isNew"));
        Assert.Equal("aggregate-live-added 1", scripts.Text("tiny"));
        // A folder whose live file is drawn itself is only on the way to it, and what is selected is no live file.
        scripts.Run("""
            var way = gmScene(model, layout), file = M.nodeAt(model, 1, 'src/d5/f1.cs'), at = L.placeOf(layout, file), n = way.list.nodes;
            function styleOf(node) { for (var i = n.under; i < n.count; i++) if (n.node[i] === node) return S.NODE_STYLES[n.style[i]] + ' ' + n.level[i]; }
            S.set(way, { live: new Set([file]), edits: new Map([[file, 2]]) }); S.update(way, { k: 2, x: 800 - at.x * 2, y: 450 - at.y * 2 }, 0);
            """);
        Assert.Equal(["file-modified 0", "folder-modified 1"], scripts.Get<string[]>("[styleOf(file), styleOf(M.nodeAt(model, 1, 'src/d5'))]"));
        Assert.Equal("[\"folder\",\"d5\",true]", scripts.Text("""
            (function () { S.set(way, { live: new Set([file]) }); S.update(way, { k: 0.09, x: 800 - at.x * 0.09, y: 450 - at.y * 0.09 }, 0); var under = S.hit(way, { k: 0.09, x: 800 - at.x * 0.09, y: 450 - at.y * 0.09 }, 800, 450); return JSON.stringify([under.kind, model.name[under.node], under.summary]); })()
            """));
    }

    [Fact]
    public void It_gets_dark_slowly_and_bright_again_a_little_faster()
    {
        var scripts = Scripts().Run("""
            show({ live: new Set() }); show({}, 1000);
            function until(state) { show(state); var ms = 0; while (scene.list.fade < 1 && ms < 2000) { show({}, 10); ms += 10; } return ms; }
            var dark = until({ live: new Set([two]) }), other = until({ live: new Set([two, at(2, 'pages/a.ts')]) }), hover = until({ hovered: at(3, '') }), off = until({ live: null }), at0 = strength(2, 'pages/b.ts');
            S.set(scene, { reducedMotion: true }); var reduced = until({ live: new Set([two]) });
            """);
        Assert.Equal([600, 600, 200, 300, 0, 0], scripts.Get<int[]>("[dark, other, hover, off, at0, reduced]"));
        Assert.Equal("3", scripts.Text("String(strength(1, 'src/core/one.cs'))"));
        Assert.Equal("none", scripts.Text("named('one.cs')"));
    }

    [Fact]
    public void A_fresh_file_has_a_thin_ring_and_its_name_and_loses_both_in_one_fade()
    {
        var scripts = Scripts().Run("""
            var place = L.placeOf(layout, two), k = 1.2; view = { k: k, x: 800 - place.x * k, y: 450 - place.y * k };
            show({ live: new Set([two]) }); var plain = rings().length + ' ' + named('two.cs');
            show({ live: new Set([two]), fresh: new Set([two]) }, 1000); show({}, 1000);
            var ring = rings()[0], dot = Math.min(place.r, 11 / k);
            """);
        Assert.Equal("0 none", scripts.Text("plain"));
        Assert.Equal("fresh true 3 0", scripts.Text("[ring.style, Math.hypot(ring.x - place.x, ring.y - place.y) < 0.01, Math.round((ring.r - dot) * k * 10) / 10, named('two.cs')].join(' ')"));
        Assert.True(scripts.Is("!S.isAnimating(scene, now) && p.count === 0")); // at rest it costs nothing

        // Still uncommitted: it stays bright.
        scripts.Run("show({ fresh: new Set() }); show({}, 300);");
        Assert.Equal("0 1 0.50 1 saved 3", scripts.Text("[rings().length, p.count, p.alpha[0].toFixed(2), p.width[0], S.PULSE_STYLES[p.style[0]], named('two.cs')].join(' ')"));
        scripts.Run("show({}, 400);");
        Assert.Equal("0 none 0 1 false", scripts.Text("[p.count, named('two.cs'), strength(1, 'src/core/two.cs'), scene.list.fade, S.isAnimating(scene, now)].join(' ')"));
        // Committed long ago: it goes with the rest, and as the last one it takes the dark with it.
        scripts.Run("show({ fresh: new Set([two]) }); show({}, 1000); show({ live: new Set([at(2, 'pages/a.ts')]), fresh: new Set() }); show({}, 700);");
        Assert.Equal("3 none", scripts.Text("[strength(1, 'src/core/two.cs'), named('two.cs')].join(' ')"));
    }

    [Fact]
    public void The_small_name_of_a_repository_does_not_step_back_in_the_dark()
    {
        // It is as quiet as a large one that does. Weaker nobody could read it.
        var scripts = Scripts().Run("""
            view = gmView(layout, null, 1); for (var zoom = 1; zoom > 0.01 && !scene.small.has(1); zoom *= 0.8) { view = gmView(layout, null, zoom); now += 1000; show({}); }
            show({ live: new Set([two]) }); show({}, 5000);
            var l = scene.list.labels, i = l.text.indexOf('web');
            """);
        Assert.Equal("path 0", scripts.Text("S.LABEL_STYLES[l.style[i]] + ' ' + l.level[i]"));
    }

    // The ring of a save.

    private const string Many = """
        var model = gmModel(gmData('g', [1, 2].map(function (id) { return { id: id, name: ['api', 'web'][id - 1], commits: [{ sha: 'a' + id, at: id, files: Array.from({ length: 60 }, function (_, i) { return 'A d' + i % 40 + '/f' + i + '.cs'; }) }] }; }))); M.seek(model, 2);
        var layout = L.create(model), scene = gmScene(model, layout), p = scene.list.pulses, view = gmView(layout, null, 1);
        function files(id, count) { return Array.from({ length: count }, function (_, i) { return M.nodeAt(model, id, 'd' + i % 40 + '/f' + i + '.cs'); }); }
        S.update(scene, view, 0);
        """;

    [Fact]
    public void Many_at_once_ring_at_their_folders_and_each_repository_has_its_own_limit()
    {
        var scripts = new ActivityScripts().Run(Many + """
            function touched(nodes) { scene.live = []; scene.saved.clear(); S.touch(scene, nodes, 1000); return scene.live.map(function (r) { return [model.repoOf[r.node], model.isFile[r.node]]; }); }
            function count(found, repository, isFile) { return found.filter(function (f) { return f[0] === repository && !!f[1] === isFile; }).length; }
            var few = touched(files(1, 24)), many = touched(files(1, 30)), both = touched(files(1, 60).concat(files(2, 5)));
            """);
        Assert.Equal([24, 0], scripts.Get<int[]>("[count(few, 0, true), count(few, 0, false)]"));
        Assert.Equal([0, 24], scripts.Get<int[]>("[count(many, 0, true), count(many, 0, false)]"));
        Assert.Equal([0, 24, 5], scripts.Get<int[]>("[count(both, 0, true), count(both, 0, false), count(both, 1, true)]"));
    }

    [Fact]
    public void A_ring_that_waits_starts_when_the_camera_is_there_and_asks_for_no_frame_before()
    {
        var scripts = new ActivityScripts().Run(Many + """
            var one = files(1, 1)[0], at = L.placeOf(layout, one), away = { k: view.k, x: view.x + 5000, y: view.y }, log = [];
            function look(now, v) { S.update(scene, v || view, now); log.push(p.count + ' ' + S.isAnimating(scene, now)); }
            S.touch(scene, [one], 1000, true); look(1100);
            // The camera rests, but it moves on in a moment: what is not in the picture waits for that.
            S.arrive(scene, 1200, away); look(1200, away);
            S.arrive(scene, 1300, null); look(1300);
            // A second save within the two seconds has its own time, and so nothing to do until then. A third one is the same as the second.
            S.touch(scene, [one], 2500); S.touch(scene, [one], 2600); look(2600); var wakes = S.wakesAt(scene, 2600), waiting = scene.live.length;
            look(3299); look(3300); look(4300); var over = S.wakesAt(scene, 4300);
            // An earlier moment is shown.
            S.touch(scene, [one], 9000, true); S.dropWaiting(scene); var kept = scene.live.length; S.dropSaved(scene);
            """);
        Assert.Equal(["0 false", "0 false", "1 true", "0 false", "0 false", "1 true", "0 false"], scripts.Get<string[]>("log"));
        Assert.Equal([3300, 1, 1, 0], scripts.Get<int[]>("[wakes, waiting, kept, scene.live.length]"));
        Assert.True(scripts.Is("over === Infinity"));
    }

    [Fact]
    public void A_file_without_a_place_any_more_has_its_ring_where_it_was()
    {
        var scripts = new ActivityScripts().Run(Many + """
            M.setListed(model, 1, ['d0/new.cs']); L.keep(layout, 1, ['d0/new.cs']); var node = M.nodeAt(model, 1, 'd0/new.cs'), at = L.placeOf(layout, node);
            S.set(scene, { edits: new Map([[node, 1]]) }); S.update(scene, view, 100);
            M.setListed(model, 1, []); L.keep(layout, 1, []); S.discard(scene, [node]); S.set(scene, { edits: new Map() });
            var isGone = L.placeOf(layout, node) === null;
            S.touch(scene, [node], 1000); S.update(scene, view, 1300);
            var there = Array.from({ length: p.count }, function (_, i) { return i; }).filter(function (i) { return S.PULSE_STYLES[p.style[i]] === 'saved'; }), i = there[0];
            """);
        Assert.True(scripts.Is("isGone && there.length === 1 && Math.hypot(p.x[i] - at.x, p.y[i] - at.y) < 0.01"), scripts.Text("JSON.stringify([isGone, there, at, p.x[i], p.y[i]])"));
    }

    [Fact]
    public void A_save_has_one_ring_and_a_commit_two()
    {
        var scripts = new ActivityScripts().Run(Many + """
            var one = files(1, 1)[0]; S.touch(scene, [one], 1000); S.update(scene, view, 1300); var save = p.count + ' ' + S.PULSE_STYLES[p.style[0]];
            scene.live = []; S.pulse(scene, 0, 5000); S.update(scene, view, 5300);
            var commit = Array.from({ length: p.count }, function (_, i) { return S.PULSE_STYLES[p.style[i]]; });
            """);
        Assert.Equal("1 saved", scripts.Text("save"));
        Assert.Equal(["added"], scripts.Get<string[]>("Array.from(new Set(commit))"));
        Assert.True(scripts.Is("commit.length % 2 === 0 && commit.length > 0"));
    }

    // The host. Three repositories with six commits each, at the end, Live and following, and nothing uncommitted.

    internal static HostScripts Host()
    {
        var host = new HostScripts().Run("""
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; });
            var checkouts = {}, lists = {}, versions = 10, tip = 5, isCleanNow = false, state = null, camera = null, looks = 0, touched = [];
            var sceneNow = null, setScene = S.set, replaceScene = S.replace, touch = S.touch, target = C.target, overview = C.overview;
            S.set = function (scene) { sceneNow = scene; return setScene.apply(this, arguments); };
            S.touch = function (scene, nodes) { touched.push(nodes.length); return touch.apply(this, arguments); };
            C.target = function (c) { camera = c; looks++; return target.apply(this, arguments); };
            C.overview = function (c) { camera = c; looks++; return overview.apply(this, arguments); };
            server.change = function (url) { var id = /activity\/pending\/(\d+)$/.exec(url); return !id ? null : { status: 200, body: lists[id[1]] }; };
            function name(id) { return [null, 'api', 'web', 'lib'][id]; }
            function publish(id) {
                var own = checkouts[id] = checkouts[id] || new Map();
                lists[id] = { contextId: 1, repositoryId: id, state: 'Known', version: String(++versions), headSha: name(id) + tip, count: own.size, entries: Array.from(own.values()) };
                host.setPending([1, 2, 3].filter(function (i) { return lists[i]; }).map(function (i) { return { repositoryId: i, count: lists[i].count, state: 'Known', version: lists[i].version }; }), isCleanNow);
            }
            /** Saves 'M src/api.cs' and so on. What was listed stays so. */
            function save(id, files, more) {
                checkouts[id] = checkouts[id] || new Map();
                files.forEach(function (f) { checkouts[id].set(f.slice(2), Object.assign({ path: f.slice(2), oldPath: null, kind: f[0], isStaged: false, isChanged: true, isConflicted: false, stamp: String(versions + 1) }, more)); });
                publish(id);
            }
            function revert(id, path) { checkouts[id].delete(path); publish(id); }
            function node(id, path) { return M.nodeAt(sceneNow.model, id, path); }
            /** The level of the dot of a file, and whether it is fresh. */
            function seen(id, path) { var n = drawing.list.nodes, at = node(id, path); for (var i = n.under; i < n.count; i++) if (n.node[i] === at) return n.level[i] + (sceneNow.state.fresh.has(at) ? '*' : ''); return 'none'; }
            function goalNow() { var v = C.snapshot(camera).view; return [v.cx, v.cy, v.k].map(function (n) { return n.toFixed(3); }).join(); }
            function holds(id, path) { var v = C.snapshot(camera).view, at = L.placeOf(sceneNow.layout, node(id, path)); return Math.abs(at.x - v.cx) * v.k < 500 && Math.abs(at.y - v.cy) * v.k < 350; }
            """).Open().Run("host.setSpeed(2); host.goLive(); host.goLive(); [1, 2, 3].forEach(function (id) { save(id, []); });").Go(8000);
        Assert.Equal(0, host.Number("world.frames.size"));
        Assert.Equal("Live", host.Text("last().playback.state"));
        return host;
    }

    [Fact]
    public void Nothing_live_is_not_dark_and_the_first_save_makes_it_so()
    {
        var host = Host();
        Assert.Equal("0 0 0", host.Text("[seen(1, 'src/api.cs'), seen(2, 'src/web.cs'), seen(3, 'src/lib.cs')].join(' ')")); // also what the newest commit did not touch
        host.Run("save(1, ['M src/api.cs']);").Go(6000);
        Assert.Equal("0* 3 3", host.Text("[seen(1, 'src/api.cs'), seen(1, 'docs/api1.md'), node(3, 'src/lib.cs') >= 0 && Array.from(sceneNow.levels.to)[node(3, 'src/lib.cs')]].join(' ')"));
        // Without following it is the same.
        host.Run("host.zoom(-1);").Go(1000);
        Assert.True(host.Is("!last().isFollowing && sceneNow.levels.isDark"));
        // At an earlier commit, and when it does not go on, nothing of it is there.
        host.Run("host.previous();").Go(3000);
        Assert.True(host.Is("sceneNow.state.live === null && sceneNow.state.fresh.size === 0 && !sceneNow.levels.isDark"));
        host.Run("host.goLive();").Go(6000);
        Assert.True(host.Is("sceneNow.levels.isDark"));
        // With Live off it is still Now, and the files stand out.
        host.Run("host.pause();").Go(2000);
        Assert.True(host.Is("sceneNow.levels.isDark && sceneNow.state.fresh.size === 0"));
        Assert.Equal("0", host.Text("seen(1, 'src/api.cs')"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    private const string Light = "[seen(1, 'src/api.cs'), seen(2, 'src/web.cs'), Array.from(sceneNow.levels.to)[node(3, '')]].join(' ') + ' ' + sceneNow.state.isClean";

    /// <summary>Only the page knows that there is nothing uncommitted: a count of 0 alone does not say so.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("host.pause();")]
    [InlineData("host.setFollowing(false);")]
    public void At_now_a_clean_context_has_less_light(string act)
    {
        var host = Host().Run(act).Go(2000);
        Assert.Equal("0 0 0 false", host.Text(Light));
        host.Run("isCleanNow = true; save(1, []);").Go(2000);
        Assert.Equal("2.5 2.5 1 true", host.Text(Light));
        Assert.Equal(0, host.Number("world.frames.size"));
        // Something is not known any more.
        host.Run("isCleanNow = false; save(1, []);").Go(2000);
        Assert.Equal("0 0 0 false", host.Text(Light));
        // The first uncommitted file ends it, and the rest is as dark as always.
        host.Run("isCleanNow = true; save(1, []);").Go(2000).Run("isCleanNow = false; save(1, ['M src/api.cs']);").Go(6000);
        Assert.StartsWith("0", host.Text(Light), StringComparison.Ordinal);
        Assert.Equal(3, host.Number("sceneNow.levels.to[node(2, 'src/web.cs')]"));
    }

    [Fact]
    public void Only_now_has_the_clean_look()
    {
        var host = Host().Run("isCleanNow = true; save(1, []); host.setFollowing(false);").Go(2000);
        Assert.EndsWith(" true", host.Text(Light), StringComparison.Ordinal);
        host.Run("host.previous();").Go(2000);
        Assert.Equal("0 0 0 false", host.Text(Light));
        host.Run("host.next();").Go(2000);
        Assert.Equal("2.5 2.5 1 true", host.Text(Light));
        // The scrubber over a commit, and back.
        host.Run("timelineCalls.begin(); timelineCalls.preview(3);").Go(1000);
        Assert.EndsWith(" false", host.Text(Light), StringComparison.Ordinal);
        host.Run("timelineCalls.cancel();").Go(1000);
        Assert.Equal("2.5 2.5 1 true", host.Text(Light));
        host.Run("host.replay();").Go(3000);
        Assert.EndsWith(" false", host.Text(Light), StringComparison.Ordinal);
    }

    [Fact]
    public void In_a_clean_context_the_files_of_a_new_commit_are_bright_for_a_minute()
    {
        var host = Host().Run("isCleanNow = true; save(1, []);").Go(2000).Run("""
            server.data = gmData('g2', ['api', 'web', 'lib'].map(function (name, i) { return { id: i + 1, name: name, dependsOn: i === 1 ? [1] : [], commits: gmRange(0, i === 0 ? 7 : 6).map(function (c) { return { sha: name + c, at: 1000 * c + 100 * i, by: 'Ada', files: c === 6 ? ['M src/api.cs', 'A docs/late.md'] : [(c ? 'M' : 'A') + ' src/' + name + '.cs', 'A docs/' + name + c + '.md'] }; }) }; }), 6);
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + (r.name === 'api' ? 6 : 5); });
            tip = 6; host.load();
            """).Go(9000);
        Assert.Equal("Live 19", host.Text("last().playback.state + ' ' + last().playback.stepCount"));
        // What is not fresh has the light of the clean look, and not the dark of Live.
        Assert.Equal("0* 0* 2.5", host.Text("[seen(1, 'src/api.cs'), seen(1, 'docs/late.md'), seen(1, 'docs/api1.md')].join(' ')"));
        host.Go(70_000);
        Assert.Equal("2.5 2.5 2.5", host.Text("[seen(1, 'src/api.cs'), seen(1, 'docs/late.md'), seen(1, 'docs/api1.md')].join(' ')"));
        Assert.Equal(0, host.Number("world.frames.size + world.timers.size"));
    }

    /// <summary>Two files that nobody touched, as they are on the screen at this moment, into `glows`.</summary>
    private const string Glows = """
        var glows = [], isHeldBack = false, answerNow = server.change;
        function glow(id, path) { var n = drawing.list.nodes, at = node(id, path); for (var i = n.under; i < n.count; i++) if (n.node[i] === at) return Math.round((n.was[i] + (n.level[i] - n.was[i]) * drawing.list.fade) * 1000) / 1000; return -1; }
        function look() { glows.push(glow(2, 'src/web.cs') + ' ' + glow(1, 'docs/api1.md')); }
        server.change = function (url) { return isHeldBack && url.indexOf('/pending/') > 0 ? isHeldBack : answerNow(url); };
        isCleanNow = true; save(1, []);
        """;

    private static string[] Watch(HostScripts host, int ms)
    {
        host.Run("glows = [];");
        for (var passed = 0; passed < ms; passed += 16)
            host.Go(16).Run("look();");
        return host.Get<string[]>("glows.filter(function (g, i) { return i === 0 || g !== glows[i - 1]; })");
    }

    /// <summary>The status says that something is uncommitted, and only the list says what. Until then the look stays, and then it gets darker, never brighter.</summary>
    [Theory]
    [InlineData("", "M src/api.cs")]
    [InlineData("", "A new/file.cs")]
    [InlineData("host.pause();", "M src/api.cs")]
    [InlineData("motion.matches = true; motion.fire('change', motion);", "M src/api.cs")]
    public void From_the_clean_look_the_first_uncommitted_file_makes_the_map_only_darker(string before, string file)
    {
        var host = Host().Run(Glows + before).Go(2000);
        host.Run($"isHeldBack = 'never'; isCleanNow = false; save(1, ['{file}']);");
        Assert.Equal(["2.5 2.5"], Watch(host, 1000));
        host.Run("isHeldBack = false;");
        var seen = Watch(host, 2000).Select(s => double.Parse(s.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(seen.Order(), seen);
        Assert.Equal(3, seen[^1]);
        if (before.StartsWith("motion", StringComparison.Ordinal))
            Assert.All(seen, s => Assert.True(s is 2.5 or 3));
    }

    /// <summary>Nobody knows then what is uncommitted, and the map has its usual light. The next status does not bring the look back.</summary>
    [Theory]
    [InlineData("{ status: 500, body: {} }")]
    [InlineData("'never'")]
    public void Without_the_list_the_clean_look_ends(string answer)
    {
        var host = Host().Run(Glows).Go(2000).Run($"isHeldBack = {answer}; isCleanNow = false; save(1, ['M src/api.cs']);").Go(1000);
        Assert.Equal(answer == "'never'" ? 2.5 : 0, host.Number("glow(2, 'src/web.cs')")); // one that failed is not waited for
        host.Go(5000);
        Assert.Equal("0 0", host.Text("glow(2, 'src/web.cs') + ' ' + glow(1, 'docs/api1.md')"));
        host.Run("save(1, ['M src/web.cs']);");
        Assert.Equal(["0 0"], Watch(host, 1000));
        Assert.Equal(0, host.Number("world.timers.size + world.frames.size"));
    }

    /// <summary>Nothing of it is proven any more: a state that is unknown has no list that could come.</summary>
    [Fact]
    public void An_unknown_state_ends_the_clean_look_at_once()
    {
        var host = Host().Run(Glows).Go(2000).Run("isCleanNow = false; host.setPending([{ repositoryId: 1, count: null, state: 'Unknown', version: null }], false);").Go(1000);
        Assert.Equal("0 0", host.Text("glow(2, 'src/web.cs') + ' ' + glow(1, 'docs/api1.md')"));
    }

    private const string OneMore = """
        function more(tipOfApi) {
            server.data = gmData('g' + tipOfApi, ['api', 'web', 'lib'].map(function (name, i) { return { id: i + 1, name: name, dependsOn: i === 1 ? [1] : [], commits: gmRange(0, i === 0 ? tipOfApi + 1 : 6).map(function (c) { return { sha: name + c, at: 1000 * c + 100 * i, by: 'Ada', files: c > 5 ? ['M src/api.cs', 'A docs/late' + c + '.md'] : [(c ? 'M' : 'A') + ' src/' + name + '.cs', 'A docs/' + name + c + '.md'] }; }) }; }), 6);
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + (r.name === 'api' ? tipOfApi : 5); });
            tip = tipOfApi; host.load();
        }
        """;

    [Fact]
    public void A_commit_that_arrives_in_the_clean_look_is_played_in_it()
    {
        var host = Host().Run(Glows + OneMore).Go(2000).Run("host.setSpeed(1); more(7);");
        host.Run("var played = []; setScene = (function (set) { return function (scene, s) { var r = set.apply(this, arguments); if (!last().playback.atEnd) played.push(scene.state.isClean); return r; }; })(setScene);");
        Assert.Equal(["2.5 2.5"], Watch(host, 9000));
        Assert.True(host.Is("played.length > 0 && played.every(Boolean) && last().playback.atEnd && last().stepCount === 20"), host.Text("JSON.stringify([played, last().stepCount])"));
        Assert.Equal("0* 0*", host.Text("seen(1, 'docs/late6.md') + ' ' + seen(1, 'docs/late7.md')"));
    }

    /// <summary>The look is for what arrives in it. What is played for another reason, or when something is not known any more, has the light of always.</summary>
    [Theory]
    [InlineData("more(9);", "isCleanNow = false; host.setPending([{ repositoryId: 1, count: null, state: 'Unknown', version: null }], false);")]
    [InlineData("isCleanNow = false; host.setPending([{ repositoryId: 1, count: null, state: 'Unknown', version: null }], false); more(9);", "")]
    [InlineData("isCleanNow = false; host.setPending([{ repositoryId: 1, count: null, state: 'Unknown', version: null }], false); more(9);", "isCleanNow = true; save(1, []);")]
    [InlineData("host.previous(); more(9);", "host.goLive();")]
    [InlineData("more(9);", "host.replay();")]
    public void What_is_played_for_another_reason_has_its_usual_light(string before, string during)
    {
        var host = Host().Run(Glows + OneMore).Go(2000).Run("host.setSpeed(0.5);" + before).Go(300).Run(during).Go(700);
        Assert.Equal("false false", host.Text("last().playback.atEnd + ' ' + sceneNow.state.isClean"));
    }

    /// <summary>The person switched Live off, which leaves the commits that were still to be played as not seen, and went to an earlier one. What is played when Live goes on comes from a commit.</summary>
    [Fact]
    public void Live_that_goes_on_from_a_commit_has_its_usual_light()
    {
        var host = Host().Run(Glows + OneMore).Go(2000).Run("host.setSpeed(1); more(13);").Go(300);
        Assert.Equal("false true", host.Text("last().playback.atEnd + ' ' + sceneNow.state.isClean"));
        host.Run("host.pause();").Go(300).Run("host.goTo(1, 'api8');").Go(500).Run("host.goLive();").Go(300);
        Assert.Equal("Live false false", host.Text("last().playback.state + ' ' + last().playback.atEnd + ' ' + sceneNow.state.isClean"));
    }

    /// <summary>A scrubber that was held and let go changes nothing about what is played.</summary>
    [Fact]
    public void After_a_drag_that_was_cancelled_the_look_is_there_again()
    {
        var host = Host().Run(Glows + OneMore).Go(2000).Run("host.setSpeed(0.5); more(9);").Go(300).Run("timelineCalls.begin(); timelineCalls.preview(3);").Go(300);
        Assert.False(host.Is("sceneNow.state.isClean"));
        host.Run("timelineCalls.cancel();").Go(300);
        Assert.Equal("false true", host.Text("last().playback.atEnd + ' ' + sceneNow.state.isClean"));
    }

    private const string Drawn = "[drawing.at.k, drawing.at.x, drawing.at.y].map(function (n) { return n.toFixed(2); }).join(' ')";

    /// <summary>Whether the file is in the picture.</summary>
    private const string InPicture = """
        function isSeen(id, path) { var v = drawing.at, at = L.placeOf(sceneNow.layout, node(id, path)), x = at.x * v.k + v.x, y = at.y * v.k + v.y; return x > 0 && y > 0 && x < 1000 && y < 700; }
        """;

    /// <summary>The camera had what it follows, and a page that is loaded again is no news for it: with Live on or off, and with something uncommitted or not.</summary>
    [Theory]
    [InlineData("save(1, ['M src/api.cs']); save(2, ['M src/web.cs']);", "host.goLive();")]
    [InlineData("save(1, ['M src/api.cs']); save(2, ['M src/web.cs']);", "host.goLive(); host.pause();")]
    [InlineData("save(1, ['M src/api.cs']); save(2, ['M src/web.cs']);", "motion.matches = true; motion.fire('change', motion); host.goLive(); host.pause();")]
    [InlineData("", "host.fit(); host.setFollowing(true); host.pause();")]
    public void A_reload_at_now_gives_back_the_stored_camera(string saves, string rest)
    {
        var host = Host().Run(InPicture + saves).Go(9000).Run(rest).Go(6000);
        var before = host.Text(Drawn);
        if (saves.Length > 0)
            Assert.True(host.Is("isSeen(1, 'src/api.cs') && isSeen(2, 'src/web.cs')"), before);
        host.Run("host.dispose(); gmMount();").Go(300).Run("[1, 2, 3].forEach(publish);").Go(8000);
        Assert.Equal(before, host.Text(Drawn));
        Assert.True(host.Is("last().isFollowing && last().isNow"));
    }

    /// <summary>At Now there is no commit that the camera could go back to.</summary>
    [Fact]
    public void A_new_layout_at_now_shows_the_whole_map()
    {
        var host = Host().Run("host.fit();").Go(3000);
        var whole = host.Text(Drawn);
        host.Run("host.setFollowing(true); host.pause(); host.previous();").Go(3000).Run("host.next();").Go(3000);
        Assert.NotEqual(whole, host.Text(Drawn));
        Assert.Equal(whole, host.Run("host.resetLayout();").Go(6000).Text(Drawn));
    }

    [Theory]
    [InlineData("")]
    [InlineData("host.pause();")]
    public void Follow_at_now_goes_to_all_uncommitted_files_and_without_any_it_stays(string live)
    {
        const string away = "host.setFollowing(false); [1, 2, 3, 4, 5, 6].forEach(function () { host.zoom(1); });";
        var host = Host().Run(InPicture + live + away).Go(3000);
        var before = host.Text(Drawn);
        host.Run("host.setFollowing(true);").Go(6000);
        Assert.Equal(before, host.Text(Drawn));
        Assert.True(host.Is("last().isFollowing"));

        host.Run("save(1, ['M src/api.cs']); save(2, ['M src/web.cs']);").Go(30_000).Run(away).Go(3000);
        Assert.False(host.Is("isSeen(1, 'src/api.cs') && isSeen(2, 'src/web.cs')"));
        host.Run("host.setFollowing(true);").Go(6000);
        Assert.True(host.Is("isSeen(1, 'src/api.cs') && isSeen(2, 'src/web.cs')"), host.Text(Drawn));

        // With Live off a save does not move the camera afterwards.
        before = host.Text(Drawn);
        host.Run("save(3, ['M src/lib.cs']);").Go(9000);
        Assert.Equal(live.Length > 0, before == host.Text(Drawn));
    }

    [Fact]
    public void After_a_minute_a_file_is_not_fresh_any_more_and_stays_bright_until_it_is_committed()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(2000).Run("save(1, ['M docs/api1.md']);").Go(1000).Run("save(1, ['M docs/api2.md']);").Go(4000);
        Assert.Equal("0* 0* 0*", host.Text("[seen(1, 'src/api.cs'), seen(1, 'docs/api1.md'), seen(1, 'docs/api2.md')].join(' ')"));
        Assert.Equal(0, host.Number("world.frames.size"));
        // They fall back together or in two steps of five seconds, each in one fade, and nothing is drawn before and after.
        host.Run("var falls = [], fresh = 3, frames = 0, draws = drawing.draws, began = world.now, ids = world.timers.size;");
        for (var i = 0; i < 65; i++) host.Go(1000).Run("if (sceneNow.state.fresh.size !== fresh) { fresh = sceneNow.state.fresh.size; falls.push(world.now); }");
        Assert.True(host.Is("fresh === 0 && falls.length >= 1 && falls.length <= 2"), host.Text("falls.join()"));
        Assert.True(host.Is("drawing.draws - draws > 20 && drawing.draws - draws <= 45 * falls.length"), host.Text("String(drawing.draws - draws)"));
        Assert.Equal("0 0 0", host.Text("[seen(1, 'src/api.cs'), seen(1, 'docs/api1.md'), seen(1, 'docs/api2.md')].join(' ')"));
        host.Run("draws = drawing.draws;").Go(20_000);
        Assert.Equal(0, host.Number("drawing.draws - draws + world.frames.size + world.timers.size"));

        // Saved again and again, with less than a minute between: fresh all the time, and one timer.
        host.Run("var timers = 0;");
        for (var i = 0; i < 40; i++) host.Run("save(1, ['M src/api.cs']);").Go(2500).Run("timers = Math.max(timers, world.timers.size); if (seen(1, 'src/api.cs') !== '0*') timers = 99;");
        Assert.True(host.Number("timers") <= 3, host.Text("String(timers)"));
    }

    [Fact]
    public void The_files_of_a_commit_that_arrives_are_fresh_too_and_then_the_map_comes_back()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(6000).Run("""
            var dark = [];
            server.data = gmThree('g2', 6); server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; });
            server.data = gmData('g2', ['api', 'web', 'lib'].map(function (name, i) { return { id: i + 1, name: name, dependsOn: i === 1 ? [1] : [], commits: gmRange(0, i === 0 ? 7 : 6).map(function (c) { return { sha: name + c, at: 1000 * c + 100 * i, by: 'Ada', files: c === 6 ? ['M src/api.cs', 'A docs/late.md'] : [(c ? 'M' : 'A') + ' src/' + name + '.cs', 'A docs/' + name + c + '.md'] }; }) }; }), 6);
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + (r.name === 'api' ? 6 : 5); });
            host.load();
            """);
        // The file that was uncommitted is never dark on the way from one to the other.
        for (var i = 0; i < 60; i++) host.Go(16).Run("dark.push(sceneNow.levels ? sceneNow.levels.to[node(1, 'src/api.cs')] : 0);");
        host.Run("checkouts[1].clear(); tip = 6; publish(1);").Go(9000);
        Assert.True(host.Is("dark.every(function (l) { return l === 0; }) && last().playback.stepCount === 19"), host.Text("dark.join('')"));
        Assert.Equal("0* 0* 3", host.Text("[seen(1, 'src/api.cs'), seen(1, 'docs/late.md'), seen(1, 'docs/api1.md')].join(' ')"));
        host.Go(70_000);
        Assert.True(host.Is("sceneNow.state.live.size === 0 && !sceneNow.levels.isDark"));
        Assert.Equal(0, host.Number("world.frames.size + world.timers.size"));
    }

    [Fact]
    public void Where_nobody_knows_whether_it_is_so_now_nothing_is_live()
    {
        var host = Host().Run("save(1, ['M src/api.cs']); save(2, ['M src/web.cs']);").Go(70_000).Run("""
            host.setPending([{ repositoryId: 1, count: null, state: 'Unknown', version: null }, { repositoryId: 2, count: 1, state: 'Known', version: lists[2].version }, { repositoryId: 3, count: 5000, state: 'TooMany', version: null }]);
            """).Go(3000);
        Assert.Equal("false true true", host.Text("[node(1, 'src/api.cs'), node(2, 'src/web.cs'), node(3, '')].map(function (n) { return sceneNow.state.live.has(n); }).join(' ')"));
    }

    [Fact]
    public void Staging_gives_no_ring_and_throwing_away_gives_one()
    {
        var host = Host().Run("save(1, ['M src/api.cs', 'A src/new.cs']);").Go(6000).Run("touched = []; checkouts[1].get('src/api.cs').isStaged = true; publish(1);").Go(3000);
        Assert.Equal(0, host.Number("touched.length"));
        // A file that is in the history stays, and is dark as all that is committed; the other circle is the thin one of a fresh file, which goes. One that was never committed goes, with a ring where it was.
        host.Run("revert(1, 'src/api.cs');").Go(300);
        Assert.Equal("1 3 2", host.Text("[touched.join(), seen(1, 'src/api.cs'), drawing.list.pulses.count].join(' ')"));
        host.Go(6000).Run("var before = goalNow(); touched = []; revert(1, 'src/new.cs');").Go(300);
        Assert.True(host.Is("touched.join() === '1' && drawing.list.pulses.count >= 1 && seen(1, 'src/new.cs') === 'none'"), host.Text("[touched.join(), drawing.list.pulses.count, seen(1, 'src/new.cs')].join(' ')"));
        host.Go(6000);
        Assert.True(host.Is("goalNow() === before"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void A_second_save_within_two_seconds_has_its_ring_after_them()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(6000).Run("var begins = [], was = 0, frames = 0, start = world.now; save(1, ['M src/api.cs']);");
        for (var i = 0; i < 300; i++)
        {
            if (i == 40) host.Run("save(1, ['M src/api.cs']);");
            host.Go(16).Run("var c = drawing.list.pulses.count; if (c > was) begins.push(world.now - start); was = c; if (world.frames.size) frames++;");
        }
        Assert.True(host.Is("begins.length === 2 && begins[0] < 100 && Math.abs(begins[1] - begins[0] - 2000) < 60"), host.Text("begins.join()"));
        Assert.True(host.Is("frames < 140"), host.Text("String(frames)")); // two rings, and nothing between them
    }

    // Where the camera goes.

    [Fact]
    public void Switched_on_it_follows_and_frames_what_is_not_committed_once()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(6000).Run("save(3, ['M src/lib.cs']);").Go(40_000).Run("host.pause(); host.zoom(1); host.zoom(1); host.zoom(1);").Go(3000);
        Assert.False(host.Is("last().isFollowing"));
        host.Run("host.goLive();").Go(4000);
        Assert.True(host.Is("last().isFollowing && holds(1, 'src/api.cs') && holds(3, 'src/lib.cs')"));
        // Once: a hand has the camera then, and neither a save nor the time takes it away.
        host.Run("host.zoom(1); var one = goalNow(); save(2, ['M src/web.cs']);").Go(9000);
        Assert.True(host.Is("goalNow() === one && !last().isFollowing && last().playback.state === 'Live' && sceneNow.levels.isDark && seen(2, 'src/web.cs') !== '3'"), host.Text("[one, goalNow()].join(' / ')"));
        // Until Follow is pressed.
        host.Run("host.setFollowing(true);").Go(4000);
        Assert.True(host.Is("holds(1, 'src/api.cs') && holds(2, 'src/web.cs') && holds(3, 'src/lib.cs')"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>A hand on the map or Follow off: the camera stays where it is with every save, and Live and its dark stay. Follow brings it back, and so does Live, also while it is on.</summary>
    [Theory]
    [InlineData("press({ x: 5, y: 5 }); move({ x: 65, y: 45 }); release({ x: 65, y: 45 });", "host.setFollowing(true);")]
    [InlineData("press({ x: 5, y: 5 }); move({ x: 65, y: 45 }); release({ x: 65, y: 45 });", "host.goLive();")]
    [InlineData("host.setFollowing(false);", "host.setFollowing(true);")]
    [InlineData("host.setFollowing(false);", "host.goLive();")]
    public void A_hand_or_Follow_off_ends_only_the_targeting_until_Follow_or_Live_is_pressed(string end, string back)
    {
        const string IsLiveAndDark = "last().playback.state === 'Live' && sceneNow.levels.isDark";
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(6000);
        Assert.True(host.Is("last().isFollowing && holds(1, 'src/api.cs') && !holds(3, 'src/lib.cs') && " + IsLiveAndDark));

        host.Run(end).Go(3000).Run("var one = goalNow();");
        Assert.True(host.Is("!last().isFollowing && " + IsLiveAndDark));
        // Neither another place nor the one it was at takes the camera again, for longer than any of its waits.
        host.Run("save(3, ['M src/lib.cs']);").Go(9000);
        Assert.Equal(0, host.Number("sceneNow.levels.to[node(3, 'src/lib.cs')]"));
        host.Run("save(1, ['M src/api.cs']);").Go(25_000);
        Assert.True(host.Is("goalNow() === one && !last().isFollowing && " + IsLiveAndDark), host.Text("[one, goalNow()].join(' / ')"));

        host.Run(back).Go(6000);
        Assert.True(host.Is("last().isFollowing && goalNow() !== one && holds(1, 'src/api.cs') && holds(3, 'src/lib.cs') && " + IsLiveAndDark));
        // It targets again: the next save has the camera too.
        host.Run("save(2, ['M src/web.cs']);").Go(9000);
        Assert.True(host.Is("holds(2, 'src/web.cs') && " + IsLiveAndDark));
    }

    [Fact]
    public void With_nothing_uncommitted_the_camera_stays()
    {
        var host = Host().Run("host.pause(); host.zoom(1); host.zoom(1);").Go(2000).Run("var one = goalNow(); host.goLive();").Go(4000);
        Assert.True(host.Is("goalNow() === one && last().isFollowing"));
    }

    [Fact]
    public void The_frame_gets_smaller_only_eight_seconds_after_the_last_new_place()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(5000).Run("save(3, ['M src/lib.cs']);").Go(1000);
        Assert.True(host.Is("holds(1, 'src/api.cs') && holds(3, 'src/lib.cs')"));
        host.Run("var both = goalNow(), at = world.now, left = 0;");
        for (var i = 0; i < 20 && !host.Is("left > 0"); i++) host.Run("save(3, ['M src/lib.cs']);").Go(2000).Run("if (goalNow() !== both) left = world.now - at;");
        // api was saved for the last time 20 s before the frame is without it.
        Assert.True(host.Is("left >= 13000 && holds(3, 'src/lib.cs') && !holds(1, 'src/api.cs')"), host.Text("String(left)"));
        // A place that is gone after a second is not a reason to come nearer at once.
        host = Host().Run("save(1, ['A src/new.cs']);").Go(5000).Run("save(3, ['M src/lib.cs']);").Go(1000).Run("both = goalNow(); revert(1, 'src/new.cs'); save(3, ['M src/lib.cs']);").Go(5000);
        Assert.True(host.Is("goalNow() === both"));
        host.Go(4000).Run("save(3, ['M src/lib.cs']);").Go(3000);
        Assert.True(host.Is("goalNow() !== both && holds(3, 'src/lib.cs')"));
    }

    [Fact]
    public void A_frame_wider_than_the_map_is_the_whole_map()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var camera = C.create({ width: 1600, height: 900 }); C.setWorld(camera, { left: 0, top: 0, right: 8000, bottom: 4000 }, 0);
            var wide = C.isWholeMap(camera, { left: -500, top: 0, right: 9000, bottom: 4000 }), part = C.isWholeMap(camera, { left: 0, top: 0, right: 5000, bottom: 2000 });
            """);
        Assert.True(scripts.Is("wide && !part"));
        var host = Host().Run("C.isWholeMap = function () { return true; }; save(1, ['M src/api.cs']);").Go(4000);
        Assert.True(host.Is("camera.wanted === 'overview' && holds(1, 'src/api.cs') && holds(3, 'src/lib.cs')"));
    }

    // Several agents: what happens in one repository takes nothing from another.

    /// <summary>
    /// `arrive({ web: [['M src/web.cs']] })`: new commits come, one for each list of files. `ringsOf(id, path)`: the largest ring of a save around that file now, in pixels, or 0.
    /// </summary>
    private const string Agents = """
        var extra = { api: [], web: [], lib: [] }, generation = 1;
        function arrive(more) {
            Object.keys(more).forEach(function (n) { extra[n] = extra[n].concat(more[n]); });
            server.data = gmData('n' + ++generation, ['api', 'web', 'lib'].map(function (n, i) {
                return { id: i + 1, name: n, dependsOn: i === 1 ? [1] : [], commits: gmRange(0, 6).map(function (c) { return { sha: n + c, at: 1000 * c + 100 * i, by: 'Ada', files: [(c ? 'M' : 'A') + ' src/' + n + '.cs', 'A docs/' + n + c + '.md'] }; })
                    .concat(extra[n].map(function (files, c) { return { sha: n + (6 + c), at: 6000 + 1000 * c + 100 * i, by: 'Ada', files: files }; })) };
            }), 6);
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + (5 + extra[r.name].length); });
            host.load();
        }
        function ringOf(id, path) {
            var p = drawing.list.pulses, at = L.placeOf(sceneNow.layout, node(id, path)), k = C.snapshot(camera).view.k, most = 0;
            for (var i = 0; i < p.count; i++) if (S.PULSE_STYLES[p.style[i]] === 'saved' && p.width[i] !== 1 && Math.hypot(p.x[i] - at.x, p.y[i] - at.y) * k < 2) most = Math.max(most, p.r[i] * k);
            return most;
        }
        /** When a ring begins: it was smaller, or not there, in the picture before. */
        var begins = [], was = 0;
        function watch(id, path) { var r = ringOf(id, path); if (r > 0 && (was === 0 || r < was)) begins.push(world.now); was = r; }
        """;

    /// <summary>A ring waits for the two seconds after the one before it, and meanwhile another agent commits. It comes when that commit was shown, and there are never two in two seconds.</summary>
    [Theory]
    [InlineData("arrive({ web: [['M src/web.cs']] });")]
    [InlineData("arrive({});")] // a history that is there again, without a commit
    public void A_ring_that_waits_for_its_time_survives_new_data(string news)
    {
        var host = Host().Run(Agents).Run("save(1, ['M src/api.cs']);").Go(6000).Run("save(1, ['M src/api.cs']);");
        for (var i = 0; i < 700; i++)
        {
            if (i == 30) host.Run("save(1, ['M src/api.cs']);");
            if (i == 60) host.Run(news);
            host.Go(16).Run("watch(1, 'src/api.cs');");
        }
        Assert.True(host.Is("begins.length === 2 && begins[1] - begins[0] >= 1980"), host.Text("begins.map(function (b) { return b - begins[0]; }).join()"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>The ring waits for the camera, which is on its way, when the other agent commits.</summary>
    [Fact]
    public void A_ring_that_waits_for_the_camera_survives_new_data()
    {
        var host = Host().Run(Agents).Run("save(3, ['M src/lib.cs']);").Go(9000).Run("save(1, ['M src/api.cs']);").Go(100);
        Assert.Equal(0, host.Number("ringOf(1, 'src/api.cs')"));
        host.Run("arrive({ web: [['M src/web.cs']] });");
        for (var i = 0; i < 700; i++) host.Go(16).Run("watch(1, 'src/api.cs');");
        Assert.True(host.Is("begins.length === 1"), host.Text("begins.join()"));
    }

    /// <summary>A person who goes back to an earlier commit is not shown the ring later: it was about another moment.</summary>
    [Fact]
    public void A_ring_does_not_survive_a_step_back()
    {
        var host = Host().Run(Agents).Run("save(1, ['M src/api.cs']);").Go(6000).Run("save(1, ['M src/api.cs']);").Go(500).Run("save(1, ['M src/api.cs']);").Go(300).Run("host.previous();").Go(3000).Run("host.goLive();");
        for (var i = 0; i < 500; i++) host.Go(16).Run("watch(1, 'src/api.cs');");
        Assert.Equal(0, host.Number("begins.length"));
    }

    /// <summary>The commit that a file came with is not played yet: there is no dot, and so no ring around the empty place.</summary>
    [Fact]
    public void A_file_of_a_commit_that_is_not_shown_yet_has_no_ring()
    {
        var host = Host().Run(Agents).Run("""
            var alone = 0, both = 0;
            function look(path) {
                var r = drawing.list.rings, n = drawing.list.nodes, at = node(3, path), place = at < 0 ? null : L.placeOf(sceneNow.layout, at), hasRing = false;
                for (var i = 0; place && i < r.count; i++) if (S.RING_STYLES[r.style[i]] === 'fresh' && Math.hypot(r.x[i] - place.x, r.y[i] - place.y) < 0.01) hasRing = true;
                var isThere = place !== null && seen(3, path) !== 'none';
                if (hasRing && !isThere) alone++; if (hasRing && isThere) both++;
            }
            arrive({ web: [['M src/web.cs'], ['M src/web.cs'], ['M src/web.cs']], lib: [['M src/lib.cs'], ['M src/lib.cs'], ['M src/lib.cs'], ['A docs/late.md']] });
            """);
        for (var i = 0; i < 900; i++) host.Go(16).Run("look('docs/late.md');");
        Assert.True(host.Is("alone === 0 && both > 0"), host.Text("[alone, both].join()"));
    }

    /// <summary>The files of a commit of very many are bright too, but the thin ring and the name are those of the repository. They fall back together.</summary>
    [Theory]
    [InlineData(24, "24 false 0")]
    [InlineData(25, "1 true 1")]
    public void Of_a_large_commit_the_files_are_bright_and_the_repository_has_the_ring(int files, string expected)
    {
        var host = Host().Run(Agents).Run($"var files = {files};").Run("""
            function bright() { return many.filter(function (f) { return sceneNow.levels.to[node(1, f.slice(2))] === 0; }).length; }
            var many = Array.from({ length: files }, function (_, i) { return 'A big/f' + i + '.cs'; });
            // They were uncommitted before, and saved in the same minute.
            save(1, many);
            """).Go(3000).Run("arrive({ api: [many] });").Go(500).Run("checkouts[1].clear(); tip = 6; publish(1);").Go(9000);
        Assert.Equal(files, host.Number("bright()"));
        Assert.Equal(expected, host.Text("[sceneNow.state.fresh.size, sceneNow.state.fresh.has(node(1, '')), sceneNow.state.freshSteps.length].join(' ')"));
        Assert.True(host.Is("sceneNow.levels.isDark && sceneNow.levels.to[node(1, '')] <= 1 && sceneNow.levels.to[node(2, 'src/web.cs')] === 3"));
        Assert.Equal("1 3 3", host.Text("['big', 'docs', 'docs/api0.md'].map(function (path) { return sceneNow.levels.to[node(1, path)]; }).join(' ')"));
        host.Run("var parts = 0;");
        for (var i = 0; i < 700; i++) host.Go(100).Run("if (sceneNow.levels.isDark && bright() !== files) parts++;");
        Assert.True(host.Is("parts === 0 && !sceneNow.levels.isDark && sceneNow.state.fresh.size === 0 && sceneNow.state.freshSteps.length === 0"));
        Assert.Equal(0, host.Number("world.frames.size + world.timers.size"));
    }

    /// <summary>The list says that they are committed, and their history comes later. They stay bright all the time.</summary>
    [Fact]
    public void Many_files_that_were_committed_stay_bright_until_their_commit_is_here()
    {
        var host = Host().Run(Agents).Run("""
            var many = Array.from({ length: 30 }, function (_, i) { return 'A big/f' + i + '.cs'; }), changed = many.map(function (f) { return 'M' + f.slice(1); }), dark = 0;
            function look() { if (many.some(function (f) { return sceneNow.levels.to[node(1, f.slice(2))] !== 0; })) dark++; }
            arrive({ api: [many] });
            """).Go(80_000).Run("save(1, changed);").Go(5000).Run("look();");
        Assert.True(host.Is("dark === 0 && sceneNow.levels.isDark"));
        host.Run("checkouts[1].clear(); tip = 7; publish(1);");
        for (var i = 0; i < 40; i++) host.Go(50).Run("look();");
        host.Run("arrive({ api: [changed] });");
        for (var i = 0; i < 200; i++) host.Go(50).Run("look();");
        Assert.True(host.Is("dark === 0 && sceneNow.state.fresh.size === 1"), host.Text("[dark, sceneNow.state.fresh.size].join()"));
        Assert.Equal("api7", host.Text("sceneNow.state.freshSteps.map(function (s) { return sceneNow.model.stepSha[s]; }).join()"));
    }

    /// <summary>Two large commits, and the history of neither is here. Each keeps its files, and what waited for a commit goes when it is here.</summary>
    [Fact]
    public void Two_large_commits_wait_for_their_history_side_by_side()
    {
        var host = Host().Run(Agents).Run("""
            function filesOf(folder, kind) { return Array.from({ length: 30 }, function (_, i) { return kind + ' ' + folder + '/f' + i + '.cs'; }); }
            function bright(folder) { return filesOf(folder, 'M').filter(function (f) { return sceneNow.levels.to[node(1, f.slice(2))] === 0; }).length; }
            function commit(folder) { save(1, filesOf(folder, 'M')); }
            arrive({ api: [filesOf('one', 'A').concat(filesOf('two', 'A'))] });
            """).Go(80_000).Run("commit('one');").Go(2000).Run("checkouts[1].clear(); tip = 7; publish(1);").Go(1000)
            .Run("commit('two');").Go(2000).Run("checkouts[1].clear(); tip = 8; publish(1);").Go(2000);
        Assert.Equal("30 30", host.Text("[bright('one'), bright('two')].join(' ')"));
        host.Run("arrive({ api: [filesOf('one', 'M')] });").Go(6000);
        Assert.Equal("30 30", host.Text("[bright('one'), bright('two')].join(' ')"));
        // It is taken back: nothing is left that waits for it.
        host.Run("extra.api.pop(); arrive({});").Go(6000);
        Assert.Equal("0 30", host.Text("[bright('one'), bright('two')].join(' ')"));
    }

    /// <summary>A large commit that is not on the branch any more is over at once, with its ring. One whose history is only being read again is not.</summary>
    [Fact]
    public void A_large_commit_that_is_taken_back_is_not_fresh_any_more()
    {
        var host = Host().Run(Agents).Run("arrive({ api: [Array.from({ length: 30 }, function (_, i) { return 'A big/f' + i + '.cs'; })] });").Go(9000);
        Assert.True(host.Is("sceneNow.levels.isDark && sceneNow.state.fresh.has(node(1, ''))"));
        host.Run("""
            var add = window.fetch, whole = gmData; gmData = function (g, list, n) { var d = whole(g, list.map(function (r) { return r.id === 1 ? Object.assign({}, r, { commits: [] }) : r; }), n); Object.assign(d.manifest.repositories[0], { state: 'Loading', coverage: null }); return d; };
            arrive({});
            """).Go(3000);
        Assert.True(host.Is("sceneNow.model.stepCount === 12 && sceneNow.levels.isDark && sceneNow.state.fresh.has(node(1, ''))"));
        host.Run("gmData = whole; extra.api = []; arrive({});").Go(3000);
        Assert.True(host.Is("sceneNow.model.stepCount === 18 && !sceneNow.levels.isDark && sceneNow.state.fresh.size === 0"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>A commit in another repository comes later. The numbers of the steps are others then.</summary>
    [Fact]
    public void A_large_commit_stays_bright_when_other_data_comes()
    {
        var host = Host().Run(Agents).Run("""
            var many = Array.from({ length: 30 }, function (_, i) { return 'A big/f' + i + '.cs'; });
            function bright() { return many.filter(function (f) { return sceneNow.levels.to[node(3, f.slice(2))] === 0; }).length; }
            arrive({ lib: [many] });
            """).Go(9000).Run("arrive({ api: [['M src/api.cs']] });").Go(9000);
        Assert.Equal("30 0 true", host.Text("[bright(), sceneNow.levels.to[node(1, 'src/api.cs')], sceneNow.levels.isDark].join(' ')"));
        Assert.Equal("lib6", host.Text("sceneNow.state.freshSteps.map(function (s) { return sceneNow.model.stepSha[s]; }).join()"));
    }

    /// <summary>The page is there again, and what it missed cannot be read. That is over with this answer: a commit after it is news.</summary>
    [Fact]
    public void After_a_failed_read_the_next_commit_is_fresh()
    {
        var host = Host().Run(Agents).Run("host.setShown(false); host.load();").Go(3000)
            .Run("var change = server.change; server.change = function (url) { return /manifest/.test(url) ? { status: 500, body: {} } : change(url); }; host.setShown(true);").Go(3000);
        host.Run("server.change = change; arrive({ web: [['M src/web.cs']] });").Go(6000);
        Assert.Equal("19 1 true", host.Text("[last().playback.stepCount, sceneNow.state.fresh.size, sceneNow.state.fresh.has(node(2, 'src/web.cs'))].join(' ')"));
    }

    /// <summary>The person watched when the read began. A short look elsewhere before its answer does not make the commit an old one.</summary>
    [Fact]
    public void A_commit_that_was_being_read_when_the_view_was_hidden_is_fresh_when_it_is_back()
    {
        var host = Host().Run(Agents).Run("var change = server.change; server.change = function () { return 'never'; }; arrive({ web: [['M src/web.cs']] });").Go(100)
            .Run("host.setShown(false);").Go(1000).Run("host.setShown(true);").Go(100).Run("server.change = change;").Go(6000);
        Assert.Equal("19 1 true", host.Text("[last().playback.stepCount, sceneNow.state.fresh.size, sceneNow.state.fresh.has(node(2, 'src/web.cs'))].join(' ')"));
    }

    /// <summary>A ring that is kept for after the commit is no new save: the camera and the outline were there already. Here the person goes from the commits to the files while the commits are played.</summary>
    [Fact]
    public void A_ring_that_is_kept_takes_nothing_there_again()
    {
        string Seen(string before) => Host().Run(Agents).Run("gmList('commits', 30); host.outlineShown();" + before).Go(2000).Run("save(1, ['M src/api.cs']);").Go(6000).Run("save(1, ['M src/api.cs']);").Go(500)
            .Run("save(1, ['M src/api.cs']);").Go(300).Run("arrive({ web: [['M src/web.cs'], ['M src/web.cs'], ['M src/web.cs'], ['M src/web.cs']] });").Go(400)
            .Run("gmList('files', 30); host.outlineShown();").Go(14_000).Text("[looks, last().outlineFollow.number, gmGoal()].join(' ')");
        Assert.Equal(Seen("S.takeWaiting = function () { return new Set(); };"), Seen(""));
    }

    /// <summary>Only what is played as arriving is worked on now, and not what is made up for.</summary>
    [Fact]
    public void What_is_made_up_for_is_not_fresh()
    {
        // While the page was hidden or another view was in front.
        foreach (var (leave, back) in new[] { ("host.setShown(false);", "host.setShown(true);"), ("page.hidden = true; page.fire('visibilitychange');", "page.hidden = false; page.fire('visibilitychange');") })
        {
            var host = Host().Run(Agents).Run(leave).Run("arrive({ web: [['M src/web.cs', 'A docs/night.md']] });").Go(3000).Run(back).Go(9000);
            Assert.True(host.Is("last().playback.stepCount === 19 && last().playback.atEnd && sceneNow.state.fresh.size === 0 && !sceneNow.levels.isDark"), leave);
            // The next one is news again.
            host.Run("arrive({ web: [['M src/web.cs']] });").Go(6000);
            Assert.True(host.Is("sceneNow.state.fresh.size === 1 && sceneNow.state.fresh.has(node(2, 'src/web.cs'))"), leave);
        }

        // More commits at once than are played.
        var night = Host().Run(Agents).Run("arrive({ web: gmRange(0, 100).map(function (c) { return ['A night/f' + c + '.cs']; }) });").Go(3000);
        Assert.Equal("false false true true", night.Text("[0, 39, 40, 99].map(function (c) { return sceneNow.state.fresh.has(node(2, 'night/f' + c + '.cs')); }).join(' ')"));
    }

    [Fact]
    public void With_reduced_motion_there_is_no_ring_of_a_save_and_no_fade()
    {
        var host = Host().Run("motion.matches = true; motion.fire('change', {});").Go(100).Run("var rings = 0, between = 0, turns = 0, one = null;" + Agents).Run("save(1, ['M src/api.cs']);");
        for (var i = 0; i < 700; i++) host.Go(100).Run("rings += drawing.list.pulses.count; if (drawing.list.fade < 1) between++; if (++turns === 10) one = seen(1, 'src/api.cs');");
        Assert.Equal("0 0 0*", host.Text("[rings, between, one].join(' ')"));
        Assert.Equal("0", host.Text("seen(1, 'src/api.cs')")); // it fell back, and is still uncommitted
        Assert.Equal(0, host.Number("world.frames.size + world.timers.size"));
    }

    /// <summary>The minute is over while nobody looks: nothing is drawn then, and it is right when the page is there again.</summary>
    [Theory]
    [InlineData("host.setShown(false);", "host.setShown(true);")]
    [InlineData("page.hidden = true; page.fire('visibilitychange');", "page.hidden = false; page.fire('visibilitychange');")]
    public void Files_stop_being_fresh_while_the_page_is_hidden(string leave, string back)
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(6000).Run(leave + " var draws = drawing.draws, one = goalNow();").Go(80_000);
        Assert.Equal(0, host.Number("drawing.draws - draws"));
        host.Run(back).Go(5000);
        // As it was left: Live, following, and the camera where it was.
        Assert.Equal("0 true Live", host.Text("[seen(1, 'src/api.cs'), last().isFollowing, last().playback.state].join(' ')"));
        Assert.True(host.Is("goalNow() === one && sceneNow.levels.isDark && sceneNow.state.fresh.size === 0"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void Shown_again_the_map_is_as_it_was_and_goes_live_from_there()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(6000).Run("host.zoom(1); host.zoom(1);").Go(2000).Run("host.goTo(1, 'api5'); host.setShown(false);").Go(3000).Run("host.setShown(true);").Go(500);
        host.Run("var one = goalNow();").Go(6000);
        Assert.True(host.Is("goalNow() === one && !last().isFollowing"), host.Text("JSON.stringify(last().playback)"));
        host.Run("host.goLive();").Go(4000);
        Assert.True(host.Is("last().isFollowing && holds(1, 'src/api.cs') && sceneNow.levels.isDark"));
    }

    [Fact]
    public void At_most_96_rings_of_all_repositories_run_at_a_time()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [1, 2, 3, 4, 5, 6, 7, 8].map(function (id) { return { id: id, name: 'r' + id, commits: [{ sha: 'a' + id, at: id, files: Array.from({ length: 20 }, function (_, i) { return 'A d/f' + i + '.cs'; }) }] }; }))); M.seek(model, model.stepCount);
            var layout = L.create(model), scene = gmScene(model, layout), nodes = []; S.update(scene, gmView(layout, null, 1), 0);
            for (var i = 0; i < model.nodeCount; i++) if (model.isFile[i]) nodes.push(i);
            S.touch(scene, nodes, 1000); S.update(scene, gmView(layout, null, 1), 1300);
            """);
        Assert.Equal([160, 96], scripts.Get<int[]>("[nodes.length, scene.live.length]"));
        Assert.True(scripts.Is("scene.list.pulses.count > 0 && scene.list.pulses.count <= 96"));
    }

    /// <summary>The name of what is selected goes around the buttons, the minimap and the author.</summary>
    [Fact]
    public void What_lies_over_the_picture_is_told_to_the_scene()
    {
        var host = Host().Run("""
            function lies(part, left, top, width, height) { root.querySelector('"' + part + '"').getBoundingClientRect = function () { return { left: 10 + left, top: 20 + top, right: 10 + left + width, bottom: 20 + top + height, width: width, height: height }; }; }
            lies('tools', 960, 8, 32, 200); lies('minimap', 820, 580, 168, 112); lies('author', 12, 680, 0, 0);
            host.select(1, 'src/api.cs');
            """).Go(5000);
        Assert.Equal([960, 8, 992, 208, 820, 580, 988, 692], host.Get<int[]>("sceneNow.state.covered"));
        host.Run("host.fit();").Go(5000); // the whole map: there is no minimap
        Assert.Equal([960, 8, 992, 208], host.Get<int[]>("sceneNow.state.covered"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>With Live off the map still shows what is not committed, and nothing of it moves the map: no ring and no camera for a save and for a commit.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("host.select(1, 'src/api.cs'); host.setFollowing(true);")]
    public void With_live_off_a_save_and_a_commit_only_appear(string before)
    {
        var host = Host().Run("host.pause();" + before).Go(8000).Run("var was = goalNow(), at = JSON.stringify(drawing.at); touched = []; looks = 0;");
        host.Run("save(1, ['M src/api.cs']);").Go(8000);
        Assert.Equal("0 3", host.Text("[node(1, 'src/api.cs'), node(3, 'src/lib.cs')].map(function (n) { return sceneNow.levels.to[n]; }).join(' ')"));
        Assert.Equal("0 0 true", host.Text("[touched.length, looks, JSON.stringify(drawing.at) === at].join(' ')"));
        host.Run("server.data = gmThree('g2', 7); host.load();").Go(8000);
        Assert.Equal("21 lib6 0 0 true", host.Text("[last().stepCount, last().moment.sha, touched.length, looks, JSON.stringify(drawing.at) === at].join(' ')"));
        Assert.Equal("Paused 3", host.Text("last().playback.state + ' ' + shown[shown.length - 1][1]"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }
}
