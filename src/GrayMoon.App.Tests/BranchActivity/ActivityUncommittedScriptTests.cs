namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The light dot of uncommitted files on the map: where it is (<c>activity-scene.js</c>) and when (<c>activity-host.js</c>).</summary>
public sealed class ActivityUncommittedScriptTests
{
    private const string Map = """
        var model = gmModel(gmData('g', [
            { id: 1, name: 'api', commits: [{ sha: 'a1', at: 10, files: ['A src/core/one.cs', 'A src/core/two.cs', 'A docs/read.md'] }, { sha: 'a2', at: 30, files: ['M src/core/one.cs'] }] },
            { id: 2, name: 'web', commits: [{ sha: 'w1', at: 20, files: ['A pages/a.ts', 'A pages/b.ts', 'A app/c.ts'] }] },
            { id: 3, name: 'lib', commits: [{ sha: 'l1', at: 5, files: ['A x.c'] }] }]));
        M.seek(model, model.stepCount);
        var layout = L.create(model), scene = gmScene(model, layout), view = gmView(layout, null, 2.2), now = 1000;
        S.resize(scene, 4000, 3000);
        function at(id, path) { return M.nodeAt(model, id, path); }
        function show(state, ms) { S.set(scene, state); now += ms || 0; S.update(scene, view, now); }
        function nameOf(node) { return node < model.repoCount ? model.name[node] : M.pathOf(model, node); }
        /** The dots: what they are at, their letter, and '?' when nobody knows whether that is so now. */
        function dots() {
            var e = scene.list.edits, found = [];
            for (var i = 0; i < e.count; i++) found.push(nameOf(e.node[i]) + ' ' + (S.EDIT_KINDS[e.kind[i]] || '-') + (e.isUnknown[i] ? '?' : ''));
            return found.sort().join(', ');
        }
        /** Every dot has the place and the size of a mark that is drawn. */
        function isAtMarks() {
            var e = scene.list.edits, n = scene.list.nodes;
            return Array.from({ length: e.count }, function (_, i) { return i; }).every(function (i) { for (var j = n.under; j < n.count; j++) if (n.x[j] === e.x[i] && n.y[j] === e.y[i] && n.r[j] === e.r[i]) return true; return false; });
        }
        function kinds(list) { return new Map(list.map(function (f) { return [at(f[0], f[1]), S.EDIT_KINDS.indexOf(f[2])]; })); }
        """;

    private static ActivityScripts Scripts() => PlaybackScripts.Create().Run(Map);

    // Where.

    [Fact]
    public void A_file_with_uncommitted_changes_and_its_repository_have_a_dot()
    {
        var scripts = Scripts().Run("show({}); var none = scene.list.edits.count; show({ pending: new Map([[1, 2], [2, 0]]), edits: kinds([[1, 'src/core/one.cs', 'M'], [1, 'docs/read.md', '!']]) });");
        Assert.Equal(0, scripts.Number("none"));
        Assert.Equal("api -, docs/read.md !, src/core/one.cs M", scripts.Text("dots()"));
        Assert.True(scripts.Is("isAtMarks()"));
        Assert.True(scripts.Is("S.EDIT_KINDS.join() === ',A,M,D,R,C,T,!'"));
        // It has no ring any more.
        Assert.Equal(["match", "selected", "fresh"], scripts.Get<string[]>("S.RING_STYLES"));
        Assert.Equal(0, scripts.Number("scene.list.rings.count"));

        scripts.Run("show({ pending: new Map(), edits: new Map() });");
        Assert.Equal("", scripts.Text("dots()"));
    }

    /// <summary>From one mark for a repository to every file by itself: what is uncommitted can be seen at each zoom.</summary>
    [Fact]
    public void What_is_not_drawn_itself_has_its_dot_at_the_mark_that_stands_for_it()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var files = Array.from({ length: 700 }, function (_, i) { return 'A big/f' + i + '.cs'; }).concat(Array.from({ length: 60 }, function (_, i) { return 'A d' + i + '/x.cs'; }));
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: files }] }, { id: 2, name: 'web', commits: [{ sha: 'w1', at: 2, files: ['A a.ts'] }] }])); M.seek(model, 2);
            var layout = L.create(model), wrong = [], sums = 0, whole = 0, single = 0;
            for (var zoom = 0.02; zoom < 8; zoom *= 1.25) ['big/f7.cs', 'd31/x.cs'].forEach(function (path) {
                var node = M.nodeAt(model, 1, path), place = L.placeOf(layout, node), k = gmView(layout).k * zoom, scene = gmScene(model, layout), e = scene.list.edits, n = scene.list.nodes, own = 0;
                S.set(scene, { pending: new Map([[1, 1]]), edits: new Map([[node, 2]]) });
                S.update(scene, { k: k, x: 800 - place.x * k, y: 450 - place.y * k }, 0);
                for (var i = 0; i < e.count; i++) {
                    // A mark that is drawn, and the folder of the file or the file: with its letter only at the file itself.
                    var j = n.under; while (j < n.count && !(n.x[j] === e.x[i] && n.y[j] === e.y[i] && n.r[j] === e.r[i])) j++;
                    if (j === n.count) wrong.push(zoom + ' ' + path + ' is at no mark');
                    if (e.node[i] === 0) continue; // the repository
                    own++;
                    var isFile = e.node[i] === node;
                    if (!(isFile || e.node[i] === model.parent[node]) || (e.kind[i] > 0) !== isFile) wrong.push(zoom + ' ' + path + ' is at another mark');
                    if (isFile) single++; else sums++;
                }
                var isWhole = layout.repositories[0].r * k < 24;
                if (isWhole) whole++;
                if (own !== (isWhole ? 0 : 1) || isWhole && e.count !== 1) wrong.push(zoom + ' ' + path + ' has ' + own + ' of ' + e.count);
            });
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("sums > 5 && whole > 2 && single > 5"), scripts.Text("[sums, whole, single].join()"));
    }

    [Fact]
    public void A_file_that_no_commit_up_to_here_changed_is_shown_when_it_is_uncommitted()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: ['A a/x.cs', 'A b/y.cs'] }] }]));
            M.seek(model, 0); var layout = L.create(model), scene = gmScene(model, layout), node = M.nodeAt(model, 1, 'b/y.cs');
            S.set(scene, { edits: new Map([[node, 2]]) }); S.update(scene, gmView(layout), 0);
            """);
        Assert.True(scripts.Is("model.net[node] === 0 && Array.from(scene.list.edits.node.subarray(0, scene.list.edits.count)).indexOf(node) >= 0"));
    }

    [Fact]
    public void A_status_that_is_unknown_or_too_long_is_said_at_the_repository()
    {
        var scripts = Scripts().Run("""
            function names() { return scene.list.labels.text.filter(function (t) { return /uncommitted|status/.test(t); }).sort(); }
            view = gmView(layout);
            show({ pending: new Map([[1, 1], [2, 2000]]), statuses: new Map([[1, 'Unknown'], [2, 'TooMany'], [3, 'Unknown']]), edits: kinds([[1, 'src/core/one.cs', 'M']]) });
            """);
        Assert.Equal("api -?, src/core/one.cs M?, web -", scripts.Text("dots()"));
        Assert.Equal(["2000 uncommitted changes, too many to draw", "status unknown", "status unknown"], scripts.Get<string[]>("names()"));
        scripts.Run("show({ statuses: new Map() }); show({}, 5000);");
        Assert.Equal("api -, src/core/one.cs M, web -", scripts.Text("dots()"));
        Assert.Equal(["1 uncommitted change", "2000 uncommitted changes"], scripts.Get<string[]>("names()"));
    }

    [Fact]
    public void A_name_does_not_lie_over_a_dot()
    {
        var scripts = Scripts().Run("""
            var covered = 0, seen = 0;
            for (var z = 1; z < 6; z *= 1.15) {
                var v = gmView(layout, null, z), all = [];
                for (var i = model.repoCount; i < model.nodeCount; i++) if (model.isFile[i]) all.push([i, 2]);
                var s = gmScene(model, layout); S.resize(s, 4000, 3000);
                S.set(s, { pending: new Map([[1, 1], [2, 1], [3, 1]]), edits: new Map(all) }); S.update(s, v, 0);
                var e = s.list.edits, l = s.list.labels;
                for (var i = 0; i < e.count; i++) for (var j = 0; j < l.count; j++) {
                    var d = S.dotOf(e.r[i] * v.k), x = e.x[i] * v.k + d.away, y = e.y[i] * v.k - d.away, w = l.text[j].length * 2.5, lx = l.x[j] * v.k + l.align[j] * (w + 5), ly = l.y[j] * v.k + l.offset[j];
                    if (!(d.r > 0)) throw new Error('no size');
                    seen++;
                    // Well inside the text, however wide the letters are.
                    if (Math.abs(x - lx) < w && y > ly + 2 && y < ly + 11) covered++;
                }
            }
            """);
        Assert.Equal(0, scripts.Number("covered"));
        Assert.True(scripts.Is("seen > 100"));
    }

    // Together with what steps back.

    [Fact]
    public void Uncommitted_files_stand_out_beside_the_shown_commit()
    {
        var scripts = Scripts().Run("""
            function level(id, path) { return Array.from({ length: scene.list.nodes.count }, function (_, i) { return i; }).filter(function (i) { return scene.list.nodes.node[i] === at(id, path); }).map(function (i) { return scene.list.nodes.level[i]; }).join(''); }
            function levels() { return [[1, 'src/core/one.cs'], [1, 'src/core/two.cs'], [2, ''], [2, 'pages'], [2, 'pages/a.ts'], [2, 'pages/b.ts'], [2, 'app/c.ts'], [3, '']].map(function (p) { return level(p[0], p[1]); }).join(' '); }
            show({ lit: [3, 4] }); var before = levels();
            show({ edits: kinds([[2, 'pages/a.ts', 'M']]), pending: new Map([[2, 1]]) }, 1000); var known = levels();
            show({ statuses: new Map([[2, 'Unknown']]) }, 1000); var unknown = levels();
            """);
        Assert.Equal("0 1 22 22 2 2 2 22", scripts.Text("before"));
        Assert.Equal("0 1 00 00 0 1 1 22", scripts.Text("known"));
        // Not known: only the dot is weaker. A file that steps back and a dot that does are never both at one place.
        Assert.Equal("0 1 00 00 0 1 1 22", scripts.Text("unknown"));
        Assert.Equal("pages/a.ts M?, web -?", scripts.Text("dots()"));
        Assert.False(scripts.Is("S.isAnimating(scene, now + 5000)"));
    }

    [Fact]
    public void A_file_that_becomes_uncommitted_comes_forward_softly_and_newer_data_does_not_dim_it()
    {
        var scripts = Scripts().Run("""
            function weak(id, path) { var n = scene.list.nodes, f = scene.list.fade; for (var i = n.under; i < n.count; i++) if (n.node[i] === at(id, path)) return n.was[i] + (n.level[i] - n.was[i]) * f; }
            show({ lit: [3, 4] }); show({}, 1000);
            var edits = kinds([[2, 'pages/a.ts', 'M']]);
            show({ edits: edits }); var log = [weak(2, 'pages/a.ts')]; show({}, 100); log.push(weak(2, 'pages/a.ts')); show({}, 1000); log.push(weak(2, 'pages/a.ts'));
            S.replace(scene, model, layout, { lit: [3, 4], edits: edits }); show({}); log.push(weak(2, 'pages/a.ts'));
            """);
        Assert.True(scripts.Is("log[0] === 2 && log[1] > 0 && log[1] < 2 && log[2] === 0 && log[3] === 0"), scripts.Text("log.join()"));
    }

    // Files that no commit has.

    private const string New = """
        /** The places come from the layout, as the host does it. */
        function place(list) {
            [1, 2, 3].forEach(function (id) { L.keep(layout, id, list.filter(function (f) { return f[0] === id; }).map(function (f) { return f[1]; })); });
            return kinds(list);
        }
        /** The mark of a file: its look, its sign, and whether it is new. */
        function mark(id, path) { var n = scene.list.nodes; for (var i = n.under; i < n.count; i++) if (n.node[i] === at(id, path)) return S.NODE_STYLES[n.style[i]] + ' ' + S.SIGNS[n.sign[i]] + ' ' + n.isNew[i]; return 'none'; }
        """;

    /// <summary>The dashes say that a file is new, and not that the branch did not know it: a file that is changed for the first time is not new.</summary>
    [Fact]
    public void A_file_without_a_commit_looks_like_its_change_and_only_a_new_one_is_dashed()
    {
        var scripts = Scripts().Run(New).Run("show({ edits: place([[1, 'src/core/new.cs', 'A'], [1, 'src/core/named.cs', 'R'], [1, 'copy/c.cs', 'C'], [2, 'pages/old.ts', 'M'], [2, 'pages/gone.ts', 'D'], [2, 'pages/both.ts', '!'], [2, 'pages/link', 'T'], [3, 'x.c', 'M']]) });");
        Assert.Equal(["file-added none 1", "file-added renamed 1", "file-added copied 1", "file-modified none 0", "file-deleted none 0", "file-modified none 0", "file-modified type-changed 0", "file-added none 0"],
            scripts.Get<string[]>("[[1, 'src/core/new.cs'], [1, 'src/core/named.cs'], [1, 'copy/c.cs'], [2, 'pages/old.ts'], [2, 'pages/gone.ts'], [2, 'pages/both.ts'], [2, 'pages/link'], [3, 'x.c']].map(function (f) { return mark(f[0], f[1]); })"));
        Assert.True(scripts.Is("isAtMarks() && scene.list.edits.count === 8"));
        // Without the edits nothing is drawn there, also when the place is kept.
        scripts.Run("show({ edits: new Map() });");
        Assert.Equal("none none", scripts.Text("mark(1, 'src/core/new.cs') + ' ' + mark(1, 'copy/c.cs')"));
    }

    [Fact]
    public void New_files_can_be_seen_at_every_zoom()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var files = Array.from({ length: 300 }, function (_, i) { return 'A big/f' + i + '.cs'; }).concat(Array.from({ length: 60 }, function (_, i) { return 'A d' + i + '/x.cs'; }));
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: files }] }])); M.seek(model, 1);
            var layout = L.create(model), wrong = [], many = Array.from({ length: 150 }, function (_, i) { return 'brand/many/n' + i + '.cs'; });
            L.keep(layout, 1, many.concat(['big/new.cs', 'one/new.cs']));
            for (var zoom = 0.02; zoom < 8; zoom *= 1.25) ['big/new.cs', 'one/new.cs', 'brand/many/n149.cs'].forEach(function (path) {
                var node = M.nodeAt(model, 1, path), place = L.placeOf(layout, node), k = gmView(layout).k * zoom, scene = gmScene(model, layout), e = scene.list.edits, n = scene.list.nodes;
                S.set(scene, { pending: new Map([[1, 1]]), edits: new Map([[node, 1]]) });
                S.update(scene, { k: k, x: 800 - place.x * k, y: 450 - place.y * k }, 0);
                for (var i = 0; i < e.count; i++) { var j = n.under; while (j < n.count && !(n.x[j] === e.x[i] && n.y[j] === e.y[i] && n.r[j] === e.r[i])) j++; if (j === n.count) wrong.push(zoom + ' ' + path + ' is at no mark'); }
                var isWhole = layout.repositories[0].r * k < 24;
                if (e.count !== (isWhole ? 1 : 2)) wrong.push(zoom + ' ' + path + ' has ' + e.count);
            });
            """);
        Assert.Equal([], scripts.Get<string[]>("wrong"));
    }

    [Fact]
    public void A_folder_says_how_many_new_files_have_no_place()
    {
        var scripts = Scripts().Run(New).Run("""
            show({ edits: place([[1, 'src/core/new.cs', 'A']]), more: new Map([[at(1, 'src/core'), 12], [at(1, 'docs'), 1]]) });
            var texts = scene.list.labels.text.filter(function (t) { return /more/.test(t); }).sort();
            """);
        Assert.Equal(["docs, 1 more new file", "src/core, 12 more new files"], scripts.Get<string[]>("texts"));
        // Its own dot has the sign for them.
        Assert.Equal("docs -, src/core -, src/core/new.cs A", scripts.Text("dots()"));
        Assert.True(scripts.Is("isAtMarks()"));
        scripts.Run("show({ more: new Map() });");
        Assert.Equal("src/core/new.cs A", scripts.Text("dots()"));
    }

    /// <summary>It never was there at that moment. An entry that the repository does have, and no commit here touched, is shown in an opened folder.</summary>
    [Fact]
    public void An_opened_folder_does_not_show_a_file_that_was_never_committed()
    {
        var scripts = Scripts().Run(New).Run("""
            var added = M.addTreePage(model, { schemaVersion: 1, repositoryId: 1, sha: 'x', folder: 'src/core', entries: [{ name: 'quiet.cs', kind: 'File' }], nextOffset: null }); L.addNodes(layout, added);
            var open = new Set([at(1, 'src/core')]);
            show({ expanded: open, edits: place([[1, 'src/core/new.cs', 'A']]) }); var live = mark(1, 'src/core/new.cs') + ', ' + mark(1, 'src/core/quiet.cs');
            // An earlier moment: the place is kept, the file is not there. Neither when it is still selected or found.
            show({ edits: new Map(), step: 0, selected: at(1, 'src/core/new.cs'), matches: [at(1, 'src/core/new.cs')] }); var earlier = mark(1, 'src/core/new.cs') + ', ' + mark(1, 'src/core/quiet.cs');
            // Thrown away.
            show({ edits: place([]), selected: -1, matches: [] }); var gone = mark(1, 'src/core/new.cs') + ', ' + mark(1, 'src/core/quiet.cs');
            """);
        Assert.Equal("file-added none 1, file none 0", scripts.Text("live"));
        Assert.Equal("none, file none 0", scripts.Text("earlier"));
        Assert.Equal("none, file none 0", scripts.Text("gone"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_file_that_is_thrown_away_fades(bool isReduced)
    {
        var scripts = Scripts().Run(New).Run($"show({{ reducedMotion: {(isReduced ? "true" : "false")}, edits: place([[1, 'src/core/new.cs', 'A'], [2, 'pages/a.ts', 'M']]) }}, 1000);").Run("""
            var place0 = L.placeOf(layout, at(1, 'src/core/new.cs')), p = scene.list.pulses, before = p.count;
            S.discard(scene, [at(1, 'src/core/new.cs')]); show({ edits: place([]) }); var first = [p.count, p.x[0], p.y[0], p.alpha[0], S.PULSE_STYLES[p.style[0]], p.r[0]], runs = S.isAnimating(scene, now), marks = mark(1, 'src/core/new.cs');
            show({}, 80); var half = [p.count, p.alpha[0], p.r[0] === first[5]]; show({}, 80); var last = p.count, rests = !S.isAnimating(scene, now + 1000);
            """);
        Assert.Equal("0 none", scripts.Text("before + ' ' + marks"));
        Assert.True(scripts.Is("last === 0 && rests"));
        // A file with a history stays, and only its dot goes.
        if (isReduced) Assert.True(scripts.Is("first[0] === 0 && half[0] === 0"));
        else Assert.True(scripts.Is("first[0] === 1 && first[1] === Math.fround(place0.x) && first[2] === Math.fround(place0.y) && first[3] > 0.7 && first[4] === 'added' && runs && half[0] === 1 && half[1] < first[3] && half[1] > 0 && half[2]"), scripts.Text("JSON.stringify([first, half, runs])"));
    }

    // The dot of a repository.

    [Fact]
    public void The_dot_of_a_repository_is_brighter_while_its_commit_is_shown()
    {
        var scripts = Scripts().Run("""
            function styles() { var n = scene.list.nodes, s = {}; for (var i = n.under; i < n.count; i++) if (n.node[i] < model.repoCount) s[model.name[n.node[i]]] = S.NODE_STYLES[n.style[i]]; return s.api + ' ' + s.web; }
            show({ step: 3, selected: at(2, '') }); var one = styles(); show({ step: 2 }); var two = styles();
            """);
        Assert.Equal("repository-active repository-added", scripts.Text("one"));
        Assert.Equal("repository-added repository-active", scripts.Text("two"));
    }

    // The host.

    private static HostScripts Host()
    {
        var host = new HostScripts();
        host.Run("""
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; });
            var lists = {};
            server.change = function (url) { var id = /activity\/pending\/(\d+)$/.exec(url); return !id ? null : lists[id[1]] ? { status: 200, body: lists[id[1]] } : { status: 404, body: {} }; };
            /** '! a.cs' is in conflict. The answer is the status that names the list. */
            function list(id, version, files) {
                lists[id] = {
                    contextId: 1, repositoryId: id, state: 'Known', version: String(version), headSha: { 1: 'api5', 2: 'web5', 3: 'lib5' }[id], count: files.length,
                    entries: files.map(function (f) { return { path: f.slice(2), oldPath: null, kind: f[0] === '!' ? 'M' : f[0], isStaged: false, isChanged: true, isConflicted: f[0] === '!', stamp: null }; })
                };
                return { repositoryId: id, count: files.length, state: 'Known', version: String(version) };
            }
            function dots() {
                var e = drawing.list.edits, kinds = window.grayMoonActivity.scene.EDIT_KINDS, found = [];
                for (var i = 0; i < e.count; i++) found.push(['1 ', '2 ', '3 ', '1 src/api.cs', '2 src/web.cs'].filter(function (p) { return gmNode(Number(p[0]), p.slice(2)) === e.node[i]; }).join() + ' ' + kinds[e.kind[i]] + (e.isUnknown[i] ? '?' : ''));
                return found.sort().join(' | ');
            }
            """).Open().Run("host.goLive(); host.goLive(); host.fit();").Go(6000);
        Assert.Equal(0, host.Number("world.frames.size"));
        return host;
    }

    [Fact]
    public void The_dots_come_with_the_list_and_only_where_the_newest_commit_is_shown()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['M src/api.cs', 'A new.txt'])]);").Go(1000);
        Assert.Equal(" A | 1   | 1 src/api.cs M", host.Text("dots()")); // the first one is the new file, which the history does not have
        Assert.Equal(0, host.Number("world.frames.size"));

        host.Run("host.goTo(1, 'api2');").Go(3000);
        Assert.Equal("", host.Text("dots()"));
        host.Run("host.last();").Go(3000);
        Assert.Equal(" A | 1   | 1 src/api.cs M", host.Text("dots()")); // the first one is the new file, which the history does not have

        host.Run("host.setPending([list(1, 4, ['! src/api.cs'])]);").Go(1000);
        Assert.Equal("1   | 1 src/api.cs !", host.Text("dots()"));
        host.Run("host.setPending([list(1, 5, [])]);").Go(1000);
        Assert.Equal("", host.Text("dots()"));
    }

    [Fact]
    public void A_new_file_gets_a_place_and_keeps_it_when_it_is_committed()
    {
        var host = Host().Run("""
            var L2 = window.grayMoonActivity.layout, keep = L2.keep, live = null;
            L2.keep = function (layout) { live = layout.model; return keep.apply(this, arguments); };
            function where(id, path) { var node = M.nodeAt(live, id, path), n = drawing.list.nodes; for (var i = n.under; i < n.count; i++) if (n.node[i] === node) return [n.x[i], n.y[i], S.NODE_STYLES[n.style[i]], n.isNew[i]]; return null; }
            var S = window.grayMoonActivity.scene;
            host.setPending([list(1, 3, ['A src/new.cs', 'M src/api.cs', 'A brand/x.cs'])]);
            """).Go(2000).Run("var a = where(1, 'src/new.cs'), b = where(1, 'brand/x.cs');");
        Assert.Equal("file-added 1 file-added 1", host.Text("[a[2], a[3], b[2], b[3]].join(' ')"));
        Assert.Equal(4, host.Number("drawing.list.edits.count"));
        Assert.Equal(0, host.Number("world.frames.size"));
        Assert.Equal("Known 3: A brand/x.cs, M src/api.cs, A src/new.cs", host.Text("host.uncommitted(1, 0, 9).state + ' ' + host.uncommitted(1, 0, 9).total + ': ' + host.uncommitted(1, 0, 9).rows.map(function (r) { return r.kind + ' ' + r.path; }).join(', ')"));

        // Discarded: gone, and what was selected there is not selected any more.
        host.Run("host.select(1, 'brand/x.cs');").Go(3000);
        Assert.Equal("brand/x.cs", host.Text("last().selection.path"));
        host.Run("host.setPending([list(1, 4, ['A src/new.cs'])]);").Go(3000);
        Assert.True(host.Is("where(1, 'brand/x.cs') === null && last().selection === null"), host.Text("JSON.stringify(last().selection)"));

        // The commit that has it.
        host.Run("""
            var data = gmThree('g9', 6, { api: { commits: gmRange(0, 6).map(function (c) { return { sha: 'api' + c, at: 1000 * c, by: 'Ada', files: [(c ? 'M' : 'A') + ' src/api.cs', 'A docs/api' + c + '.md'] }; }).concat([{ sha: 'api6', at: 90000, by: 'Ada', files: ['A src/new.cs', 'A src/other.cs'] }]) } });
            data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + (r.id === 1 ? 6 : 5); });
            var c0 = where(1, ''), c = where(1, 'src/new.cs');
            server.data = data; host.setPending([list(1, 5, [])]); host.load();
            """).Go(8000);
        Assert.True(host.Is("(function () { var d = where(1, 'src/new.cs'), d0 = where(1, ''); return d && d[3] === 0 && Math.hypot(d[0] - d0[0] - c[0] + c0[0], d[1] - d0[1] - c[1] + c0[1]) < 1e-3; })()"));
    }

    /// <summary>Only what the list does not have any more was thrown away. Another moment, a commit and new numbers of the nodes are something else.</summary>
    [Fact]
    public void A_mark_fades_only_when_its_file_was_thrown_away()
    {
        const string faded = "drawing.list.pulses.count > 0 && Array.from(drawing.list.pulses.width).slice(0, drawing.list.pulses.count).indexOf(2) >= 0";
        var host = Host().Run("host.setFollowing(false); host.setPending([list(1, 3, ['A src/new.cs', 'A brand/x.cs'])]);").Go(3000);
        int Fades(string act) { var n = 0; host.Run(act); for (var i = 0; i < 40; i++) if (host.Go(16).Is(faded)) n++; host.Go(3000); return n; }

        Assert.Equal(0, Fades("host.previous();"));
        Assert.Equal(0, Fades("host.goLive();"));
        host.Go(3000);
        Assert.Equal(4, host.Number("drawing.list.edits.count + 1"));
        Assert.InRange(Fades("host.setPending([list(1, 4, ['A brand/x.cs'])]);"), 5, 15);
        Assert.Equal(0, Fades("""
            var data = gmThree('g9', 6, { api: { commits: gmRange(0, 6).map(function (c) { return { sha: 'api' + c, at: 1000 * c, by: 'Ada', files: [(c ? 'M' : 'A') + ' src/api.cs', 'A docs/api' + c + '.md'] }; }).concat([{ sha: 'api6', at: 90000, by: 'Ada', files: ['A brand/x.cs', 'A first/of.cs'] }]) } });
            data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + (r.id === 1 ? 6 : 5); });
            server.data = data; var committed = list(1, 5, []); lists[1].headSha = 'api6'; host.setPending([committed]); host.load();
            """));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>Files that are not shown there take no places and move nobody's view. They get them on the return, those of one moment in the order of their paths.</summary>
    [Theory]
    [InlineData("host.goTo(1, 'api2');", true)]
    [InlineData("host.goTo(1, 'api2');", false)]
    [InlineData("key('Home');", true)]
    [InlineData("key('Home');", false)]
    public void New_files_do_not_move_the_view_of_an_earlier_moment(string earlier, bool isFollowing)
    {
        var host = Host().Run($"host.setFollowing(true); host.pause(); {earlier}").Go(6000).Run($"host.setFollowing({(isFollowing ? "true" : "false")});").Go(3000).Run("var before = drawing.at, asked = 0, L3 = window.grayMoonActivity.layout, keep3 = L3.keep; L3.keep = function () { var r = keep3.apply(this, arguments); if (r.changed) asked++; return r; };");
        host.Run("host.setPending([list(1, 3, Array.from({ length: 120 }, function (_, i) { return 'A brand' + (i % 12) + '/x' + i + '.cs'; }))]);").Go(5000);
        Assert.True(host.Is("asked === 0 && ['k', 'x', 'y'].every(function (f) { return drawing.at[f] === before[f]; })"), host.Text("JSON.stringify([asked, before, drawing.at])"));
        host.Run("host.goLive();").Go(8000);
        Assert.True(host.Is("asked === 1 && drawing.list.edits.count > 100"), host.Text("JSON.stringify([asked, drawing.list.edits.count])"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>At an earlier moment it was not there: not in the outline, not in a search. The selection stays for the return, and the map does not draw it.</summary>
    [Fact]
    public void A_never_committed_file_has_no_name_at_an_earlier_moment()
    {
        const string there = """
            function there() { return [host.outline(0, 200).rows.some(function (r) { return r.name === 'new.cs'; }), host.outline(0, 200).rows.some(function (r) { return r.name === 'brand'; }), last().search.total, (last().selection || {}).path || null].join(); }
            """;
        var host = Host().Run(there).Run("host.setPending([list(1, 3, ['A src/new.cs', 'A brand/new.cs'])]);").Go(3000).Run("host.toggleOutline(1, ''); host.toggleOutline(1, 'src'); host.openFolder(1, ''); host.openFolder(1, 'src'); host.select(1, 'src/new.cs'); host.search('new.cs');").Go(3000);
        Assert.Equal("true,true,2,src/new.cs", host.Text("there()"));
        host.Run("host.previous();").Go(3000);
        Assert.Equal("false,false,0,src/new.cs", host.Text("there()"));
        Assert.Equal(0, host.Number("drawing.list.rings.count"));
        // Newer data arrives there.
        host.Run("server.data = gmThree('g2', 6); server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; }); host.load();").Go(3000);
        Assert.Equal("false,false,0,src/new.cs", host.Text("there()"));
        host.Run("host.goLive();").Go(6000);
        Assert.Equal("true,true,2,src/new.cs", host.Text("there()"));
    }

    /// <summary>The whole way: what one visit saw is there in the next one, with the files that were committed in between.</summary>
    [Fact]
    public void A_new_file_is_at_its_place_on_the_next_visit()
    {
        const string where = """
            function find(id, path) { var node = M.nodeAt(live, id, path), n = drawing.list.nodes; for (var i = n.under; i < n.count; i++) if (n.node[i] === node) return [n.x[i], n.y[i]]; return null; }
            function away(id, path) { var a = find(id, path), b = find(id, ''); return a && [a[0] - b[0], a[1] - b[1]].map(function (v) { return Math.round(v * 1000); }).join(); }
            var layouts = window.grayMoonActivity.layout, keep = layouts.keep, live = null; layouts.keep = function (layout) { live = layout.model; return keep.apply(this, arguments); };
            """;
        // Saved one after the other: taken again both at once they would change places.
        var host = Host().Run(where).Run("host.setPending([list(1, 3, ['A src/z.cs'])]);").Go(3000).Run("host.setPending([list(1, 4, ['A src/z.cs', 'A src/a.cs'])]);").Go(3000)
            .Run("var before = [away(1, 'src/z.cs'), away(1, 'src/a.cs')]; host.dispose();");
        Assert.True(host.Is("before.every(Boolean)"));
        host.Run("gmMount();").Go(3000).Run("host.setPending([list(1, 4, ['A src/z.cs', 'A src/a.cs'])]);").Go(6000);
        Assert.Equal(host.Text("before.join(' ')"), host.Text("[away(1, 'src/z.cs'), away(1, 'src/a.cs')].join(' ')"));
    }

    [Fact]
    public void Before_the_history_is_there_nothing_gets_a_place()
    {
        var host = Host().Run("server.data.manifest.repositories[1].state = 'Loading'; host.load();").Go(3000).Run("host.setPending([list(2, 3, ['A src/new.cs'])]);").Go(1000);
        Assert.Equal("2  ", host.Text("dots()"));
        host.Run("server.data.manifest.repositories[1].state = 'Ready'; host.load();").Go(3000);
        Assert.Equal(2, host.Number("drawing.list.edits.count"));
    }

    [Fact]
    public void Nothing_gets_a_place_while_something_is_dragged()
    {
        var host = Host().Run("var at = gmScreen(1, 'src/api.cs'), count = drawing.list.edits.count; press(at); move({ x: at.x + 30, y: at.y + 10 });").Go(100)
            .Run("host.setPending([list(1, 3, ['A src/new.cs'])]);").Go(1000);
        Assert.Equal("1  ", host.Text("dots()"));
        host.Run("release({ x: at.x + 30, y: at.y + 10 });").Go(1000);
        Assert.Equal(2, host.Number("drawing.list.edits.count"));
    }

    [Fact]
    public void An_unknown_status_keeps_the_dots_and_weakens_them()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['M src/api.cs'])]);").Go(1000).Run("host.setPending([{ repositoryId: 1, count: null, state: 'Unknown', version: '3' }]);").Go(1000);
        Assert.Equal("1  ? | 1 src/api.cs M?", host.Text("dots()"));
        Assert.True(host.Is("drawing.list.labels.text.indexOf('status unknown') >= 0"));
        host.Run("host.setPending([list(1, 3, ['M src/api.cs'])]);").Go(1000);
        Assert.Equal("1   | 1 src/api.cs M", host.Text("dots()"));
    }

    [Fact]
    public void A_repository_without_a_checkout_has_neither_dots_nor_an_unknown_status()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['M src/api.cs'])]);").Go(1000).Run("host.setPending([{ repositoryId: 1, count: null, state: 'NoCheckout', version: null }]);").Go(1000);
        Assert.Equal("", host.Text("dots()"));
        Assert.True(host.Is("drawing.list.labels.text.indexOf('status unknown') < 0"));
        Assert.Equal("NoCheckout 0", host.Text("host.uncommitted(1, 0, 9).state + ' ' + host.uncommitted(1, 0, 9).total"));
        // The same version again after it has one.
        host.Run("host.setPending([list(1, 3, ['M src/api.cs'])]);").Go(1000);
        Assert.Equal("1   | 1 src/api.cs M", host.Text("dots()"));
    }

    [Fact]
    public void Newer_data_keeps_the_dots_in_the_same_frame()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['M src/api.cs'])]);").Go(1000).Run("""
            var missing = 0, frames = 0, S2 = window.grayMoonActivity.scene, update = S2.update, before = null;
            S2.update = function (scene, t, now) { var again = update(scene, t, now); frames++; before = scene.model.generation; if (scene.list.edits.count !== 2) missing++; return again; };
            var data = JSON.parse(JSON.stringify(server.data)); data.manifest.projectionGeneration = 'g9'; data.chunks.forEach(function (c) { c.projectionGeneration = 'g9'; }); data.pathPages.forEach(function (p) { p.projectionGeneration = 'g9'; }); server.data = data; host.load();
            """).Go(6000);
        Assert.Equal("g9", host.Text("before"));
        Assert.True(host.Is("frames > 0 && missing === 0"), host.Text("frames + ' ' + missing"));
        Assert.Equal("1   | 1 src/api.cs M", host.Text("dots()"));
    }
}
