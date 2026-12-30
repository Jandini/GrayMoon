namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>What the browser draws (<c>activity-scene.js</c>): the level of detail, the labels, the style of every state, and what is under a point.</summary>
[Trait("Category", "BranchActivityScript")]
public sealed class ActivitySceneScriptTests
{
    private const string Small = """
        var model = gmModel(gmData('g', [
            { id: 1, name: 'api', level: 2, dependsOn: [2], commits: [
                { sha: '1', at: 1, files: ['A new.txt', 'M changed.txt', 'M gone.txt', 'M same.txt', 'A short.txt', 'A was.txt'] },
                { sha: '2', at: 2, files: ['M changed.txt', 'D gone.txt', 'U same.txt', 'D short.txt', 'R was.txt > src/is.txt'] }] },
            { id: 2, name: 'lib', level: 1, commits: [{ sha: '3', at: 3, files: ['M lib.txt'] }] },
            { id: 3, name: 'alone', level: 1, commits: [{ sha: '4', at: 4, files: ['M alone.txt'] }] },
            { id: 4, name: 'broken', state: 'Failed', coverage: 'Unavailable' }, { id: 5, name: 'late', state: 'Stale' }, { id: 6, name: 'first', state: 'Loading' }]));
        var layout = L.create(model, null);
        M.seek(model, model.stepCount);
        """;

    [Fact]
    public void Every_state_of_a_file_has_its_own_style()
    {
        var scripts = new ActivityScripts().Run(Small + "var scene = gmScene(model, layout); S.update(scene, gmView(layout), 0);");

        Assert.Equal(
            ["file-added", "file-modified", "file-deleted", "file-touched-unchanged", "file-transient", "file-transient", "file-added"],
            scripts.Get<string[]>("['new.txt', 'changed.txt', 'gone.txt', 'same.txt', 'short.txt', 'was.txt', 'src/is.txt'].map(function (p) { return gmStyle(scene, p); })"));
        Assert.Equal([2, 1, 2], scripts.Get<int[]>("['changed.txt', 'new.txt', 'src/is.txt'].map(function (p) { var n = M.nodeAt(model, 1, p); return gmNodes(scene).find(function (d) { return d.id === n; }).heat; })"));
        Assert.Equal(
            ["area", "area", "area", "area-unavailable", "area-stale", "area-loading"],
            scripts.Get<string[]>("gmNodes(scene).filter(function (n) { return n.style.startsWith('area'); }).map(function (n) { return n.style; })"));
    }

    [Fact]
    public void Before_the_first_commit_the_repositories_are_there_and_nothing_else()
    {
        var scripts = new ActivityScripts().Run(Small + "M.seek(model, 0); var scene = gmScene(model, layout); S.update(scene, gmView(layout), 0);");

        Assert.Equal(["repository"], scripts.Get<string[]>("Array.from(new Set(gmNodes(scene).filter(function (n) { return !n.under; }).map(function (n) { return n.style; })))"));
        Assert.Equal(6, scripts.Number("gmNodes(scene).filter(function (n) { return n.style === 'repository'; }).length"));
        Assert.Equal(["alone", "api", "broken", "first", "late", "lib"], scripts.Get<string[]>("scene.list.labels.text.slice().sort()"));
        Assert.Equal(0, scripts.Number("scene.list.edges.count + scene.list.curves.count + scene.list.rings.count"));
    }

    [Fact]
    public void Only_the_lines_that_belong_to_nothing_shown_or_selected_step_back()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', ['a', 'b', 'c', 'd', 'alone'].map(function (name, i) { return { id: i + 1, name: name, dependsOn: i % 2 ? [i] : i === 4 ? [5, 99] : [], commits: [{ sha: name, at: 1000 * i, files: ['A x.cs'] }] }; })));
            var layout = L.create(model, null); M.seek(model, model.stepCount);
            function alphas(values) { var scene = gmScene(model, layout, Object.assign({ showAllDependencies: true }, values)), c = scene.list.curves; S.update(scene, gmView(layout), 0); return Array.from({ length: c.count }, function (_, i) { return [c.from[i], c.to[i], c.alpha[i].toFixed(2)].join(' '); }); }
            """);
        Assert.Equal(["1 0 0.45", "3 2 0.45"], scripts.Get<string[]>("alphas({})"));
        Assert.Equal(["3 2 0.12", "1 0 0.80"], scripts.Get<string[]>("alphas({ selected: 0 })"));
        // Some commit is shown nearly always. Whoever asks for all lines sees them then too.
        Assert.Equal(["1 0 0.45", "3 2 0.80"], scripts.Get<string[]>("alphas({ step: 3 })"));
        // Nothing stands out when the selected one has no line (itself and one that is not here are none): as without a selection.
        Assert.Equal(["1 0 0.45", "3 2 0.80"], scripts.Get<string[]>("alphas({ selected: 4, step: 3 })"));
        // Those of the commit are not gold but blue, and as strong with the button as without it.
        Assert.Equal(["3 2 0.80", "1 0 0.80"], scripts.Get<string[]>("alphas({ selected: 0, step: 3 })"));
        Assert.Equal(["3 2 0.80", "1 0 0.80"], scripts.Get<string[]>("alphas({ selected: 0, step: 3, showAllDependencies: false })"));
    }

    [Fact]
    public void Dependencies_show_for_the_selection_the_activity_or_on_request()
    {
        var scripts = new ActivityScripts().Run(Small + """
            function curves(state) { var scene = gmScene(model, layout, state), c = scene.list.curves, result = []; S.update(scene, gmView(layout), 0);
                for (var i = 0; i < c.count; i++) result.push(S.EDGE_STYLES[c.style[i]] + ' ' + model.name[c.from[i]] + ' ' + model.name[c.to[i]]); return result; }
            function activeAreas(state) { var scene = gmScene(model, layout, state); S.update(scene, gmView(layout), 0); return gmNodes(scene).filter(function (n) { return n.style === 'area-active'; }).map(function (n) { return n.node; }); }
            """);

        Assert.Empty(scripts.Get<string[]>("curves({})"));
        Assert.Empty(scripts.Get<string[]>("curves({ selected: 2 })"));
        // Gold for what a person selected, also where the shown commit has the same line.
        Assert.Equal(["dependency-selected api lib"], scripts.Get<string[]>("curves({ selected: 1 })"));
        Assert.Equal(["dependency-selected api lib"], scripts.Get<string[]>("curves({ selected: 1, step: 2 })"));
        // Blue for the shown commit, gray for all others that were asked for.
        Assert.Equal(["dependency-shown api lib"], scripts.Get<string[]>("curves({ step: 2 })"));
        Assert.Equal(["dependency-shown api lib"], scripts.Get<string[]>("curves({ step: 2, showAllDependencies: true })"));
        Assert.Equal(["dependency-selected api lib"], scripts.Get<string[]>("curves({ step: 2, selected: 1, showAllDependencies: true })"));
        Assert.Equal(["dependency api lib"], scripts.Get<string[]>("curves({ showAllDependencies: true })"));
        Assert.Equal(["dependency-shown api lib", "origin was.txt is.txt"], scripts.Get<string[]>("curves({ step: 1 })"));
        Assert.Equal(["dependency-selected api lib", "origin was.txt is.txt"], scripts.Get<string[]>("curves({ selected: M.nodeAt(model, 1, 'src/is.txt') })"));
        Assert.Equal([0], scripts.Get<int[]>("activeAreas({ step: 1 })"));
        // The blue circle is the one of the commit, the gold one that of the selection.
        Assert.Equal([0], scripts.Get<int[]>("activeAreas({ step: 1, selected: 1 })"));
        Assert.Empty(scripts.Get<int[]>("activeAreas({ selected: 1 })"));
    }

    [Fact]
    public void A_selected_repository_has_its_own_circle_and_its_name_in_gold_and_nothing_around_it()
    {
        var scripts = new ActivityScripts().Run(Small + """
            function seen(state) {
                var scene = gmScene(model, layout, state), l = scene.list.labels, area = layout.repositories[0]; S.update(scene, gmView(layout), 0);
                var circles = gmNodes(scene).filter(function (n) { return n.node === 0 && n.under && Math.abs(n.r - area.r) < 0.01; }).map(function (n) { return n.style; });
                return scene.list.rings.count + ' ' + circles.join() + ' ' + S.LABEL_STYLES[l.style[Array.from(l.id.slice(0, l.count)).indexOf(0)]] + ' ' + gmStyle(scene, '', 1);
            }
            """);

        Assert.Equal("0 area-selected selected repository", scripts.Text("seen({ selected: 0 }).replace(/ repository-(?!active).*/, ' repository')"));
        Assert.Equal("0 area-selected selected repository-active", scripts.Text("seen({ selected: 0, step: 1 })"));
        Assert.Equal("0 area-active highlighted repository-active", scripts.Text("seen({ step: 1 })"));
    }

    /// <summary>The label of the selected node as it is on the screen: its text, and whether all of it is in the picture.</summary>
    private const string Chosen = """
        function nameOf(scene, view, id) {
            var l = scene.list.labels, i = Array.from(l.id.slice(0, l.count)).indexOf(id), twice = Array.from(l.id.slice(0, l.count)).filter(function (o) { return o === id; }).length;
            if (i < 0) return null;
            var text = l.text[i], half = text.length * 4, x = l.x[i] * view.k + view.x + l.align[i] * (half + S.BESIDE_PX), y = l.y[i] * view.k + view.y + l.offset[i];
            return { text: text, style: S.LABEL_STYLES[l.style[i]], once: twice === 1, isIn: x - half >= 0 && x + half <= scene.width && y >= 0 && y + 13 <= scene.height, x: x, y: y };
        }
        """;

    [Fact]
    public void The_selected_file_has_its_name_at_every_zoom_also_where_its_dot_is_tiny_or_one_of_many()
    {
        // 900 files in one folder: far away they are one mark, then sums, then dots side by side.
        var scripts = new ActivityScripts().Run(Chosen + """
            var files = Array.from({ length: 900 }, function (_, i) { return 'A big/file-' + i + '.cs'; });
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: '1', at: 1, files: files }] }, { id: 2, name: 'lib', commits: [{ sha: '2', at: 2, files: ['A x.cs'] }] }]));
            var layout = L.create(model, null), wrong = [], tried = 0; M.seek(model, model.stepCount);
            [0, 450, 899].forEach(function (n) {
                var node = M.nodeAt(model, 1, 'big/file-' + n + '.cs');
                [false, true].forEach(function (reducedDetail) { for (var k = 0.01; k < 30; k *= 1.5) {
                    var scene = gmScene(model, layout, { selected: node, step: 0, reducedDetail: reducedDetail }), view = { k: k, x: 800 - layout.x[node] * k, y: 450 - layout.y[node] * k };
                    S.update(scene, view, 0);
                    var name = nameOf(scene, view, node);
                    tried++;
                    if (!name || name.text !== 'file-' + n + '.cs' || name.style !== 'selected' || !name.once || !name.isIn) wrong.push(n + ' at ' + k + ': ' + JSON.stringify(name));
                    if (S.isAnimating(scene, 1000)) wrong.push(n + ' at ' + k + ' does not rest');
                } });
            });
            """);
        Assert.Empty(scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Number("tried") > 100);
    }

    /// <summary>The gap between two circles can be shorter than a line with its head. Then the line begins in the first one, and only as far in as it needs.</summary>
    [Theory]
    [InlineData(600, 300, 300)] // they touch
    [InlineData(610, 300, 300)]
    [InlineData(610, 590, 8)]
    [InlineData(700, 300, 300)] // there is room
    [InlineData(700, 5, 5)]
    public void The_line_of_a_dependency_crosses_no_more_of_its_circle_than_its_head_needs(int distance, int source, int target)
    {
        var scripts = new ActivityScripts().Run(Small + $$"""
            var a = layout.repositories[0], b = layout.repositories[1], bad = [];
            function put(area, x, y, r) { area.x = x - area.cx; area.y = y - area.cy; area.r = r; }
            put(a, 1000, 500, {{source}}); put(b, 1000 + {{distance}}, 500, {{target}});
            [0.05, 0.3, 0.6, 2].forEach(function (k) {
                [{ showAllDependencies: true }, { selected: 0 }, { selected: 1 }].forEach(function (state) {
                    var scene = gmScene(model, layout, state), c = scene.list.curves; S.update(scene, { k: k, x: 800 - 1300 * k, y: 450 - 500 * k }, 0);
                    var length = Math.hypot(c.x2[0] - c.x1[0], c.y2[0] - c.y1[0]) * k, inside = ({{source}} - Math.hypot(c.x1[0] - 1000, c.y1[0] - 500)) * k;
                    if (Math.hypot(c.x1[0] - 1000 - {{distance}}, c.y1[0] - 500) < {{target}}) bad.push(k + ' begins in the target');
                    if (c.count !== 1 || length < 11.9 || inside > 12.1 || inside > 0.1 && length > 12.1 || inside < -0.1 && {{distance}} - {{target}} > 12 / k) bad.push([k, length.toFixed(1), inside.toFixed(1)].join(' '));
                });
            });
            """);
        Assert.Empty(scripts.Get<string[]>("bad"));
    }

    /// <summary>
    /// In pixels, because the 12 of the shortest line are: `gap` is what is free between the two edges, below 0 they overlap. In every direction and at every zoom the line ends on the edge
    /// of the second circle. It begins on the edge of the first one, or 12 pixels before its end when less is free, and on the side
    /// that the first one is on. One that lies in the second begins in its middle, or 12 pixels before the end when that is further.
    /// </summary>
    [Theory]
    [InlineData("apart", 200, 60, 90)]
    [InlineData("a gap under 12 pixels", 8, 60, 90)]
    [InlineData("touching", 0, 60, 90)]
    [InlineData("overlapping", -40, 60, 90)]
    [InlineData("the first inside the second", -90, 20, 90)]
    [InlineData("the first inside the second, near its edge", -25, 20, 90)]
    [InlineData("the second inside the first", -80, 90, 20)]
    [InlineData("apart, the second smaller than 12 pixels", 200, 60, 5)]
    [InlineData("a gap under 12 pixels, the second smaller than 12 pixels", 8, 60, 5)]
    [InlineData("touching, the second smaller than 12 pixels", 0, 60, 5)]
    [InlineData("the second smaller than 12 pixels and inside the first", -30, 60, 5)]
    public void The_line_of_a_dependency_goes_from_edge_to_edge_or_is_12_pixels_long(string how, int gap, int source, int target)
    {
        var scripts = new ActivityScripts().Run(Small + $$"""
            var a = layout.repositories[0], b = layout.repositories[1], bad = [], ra = {{source}}, rb = {{target}}, distance = ra + rb + {{gap}};
            function put(area, x, y, r) { area.x = x - area.cx; area.y = y - area.cy; area.r = r; }
            [0.05, 0.3, 1, 4].forEach(function (k) {
                for (var turn = 0; turn < 12; turn++) {
                    put(a, 1000, 500, ra / k); put(b, 1000 + distance / k * Math.cos(turn * Math.PI / 6), 500 + distance / k * Math.sin(turn * Math.PI / 6), rb / k);
                    var scene = gmScene(model, layout, { showAllDependencies: true }), c = scene.list.curves, bx = b.x + b.cx, by = b.y + b.cy;
                    S.update(scene, { k: k, x: 800 - 1000 * k, y: 450 - 500 * k }, 0);
                    var length = Math.hypot(c.x2[0] - c.x1[0], c.y2[0] - c.y1[0]) * k, end = Math.hypot(c.x2[0] - bx, c.y2[0] - by) * k, start = Math.hypot(c.x1[0] - bx, c.y1[0] - by) * k;
                    var first = Math.hypot(c.x1[0] - 1000, c.y1[0] - 500) * k, isInside = distance < rb, where = k + ' ' + turn + ': ';
                    if (c.count !== 1 || model.name[c.from[0]] !== 'api') bad.push(where + 'another line');
                    if (Math.abs(end - rb) > 0.1) bad.push(where + 'ends ' + end.toFixed(1) + ' from the middle of the second');
                    if (isInside ? start > rb : start < rb) bad.push(where + 'begins on the wrong side');
                    if ({{gap}} >= 12 ? Math.abs(first - ra) > 0.1 : isInside && rb - distance > 12 ? first > 0.1 : Math.abs(length - 12) > 0.1) bad.push(where + 'begins ' + first.toFixed(1) + ' from the middle of the first, with a length of ' + length.toFixed(1));
                }
            });
            """);
        Assert.True(scripts.Is("bad.length === 0"), how + ": " + scripts.Text("bad.slice(0, 6).join('; ')"));
    }

    /// <summary>What comes later in the list is drawn over what is before it, whatever the order of the repositories is.</summary>
    [Theory]
    [InlineData(0, 2, "4 dependency,2 dependency-shown,0 dependency-selected")]
    [InlineData(4, 2, "0 dependency,2 dependency-shown,4 dependency-selected")]
    [InlineData(2, 0, "4 dependency,0 dependency-shown,2 dependency-selected")]
    public void The_dependencies_of_the_selection_come_after_those_of_the_commit_and_these_after_the_others(int selected, int shown, string expected)
    {
        var scripts = new ActivityScripts().Run($$"""
            var model = gmModel(gmData('g', [0, 1, 2, 3, 4, 5].map(function (i) { return { id: i + 1, name: 'r' + i, dependsOn: i % 2 ? [] : [i + 2], commits: [{ sha: 's' + i, at: 1000 * i, files: ['A a.txt'] }] }; })));
            M.seek(model, model.stepCount);
            var layout = L.create(model, null), scene = gmScene(model, layout, { showAllDependencies: true, selected: {{selected}}, step: {{shown}} }), c = scene.list.curves;
            S.update(scene, gmView(layout), 0);
            """);
        Assert.Equal(expected, scripts.Text("Array.from({ length: c.count }, function (_, i) { return c.from[i] + ' ' + S.EDGE_STYLES[c.style[i]]; }).join()"));
    }

    /// <summary>Gold is the name of what is selected and of nothing else. Its ring is light, and the repository around it stays as it is: name, place and circle.</summary>
    [Fact]
    public void Only_what_is_selected_has_the_gold_name()
    {
        var scripts = new ActivityScripts().Run(Small + Chosen + """
            function seen(state) {
                var scene = gmScene(model, layout, state), view = gmView(layout, null, 0.9), l = scene.list.labels, r = scene.list.rings; S.update(scene, view, 0);
                return { gold: l.text.filter(function (_, i) { return S.LABEL_STYLES[l.style[i]] === 'selected'; }).join(), own: JSON.stringify(nameOf(scene, view, 0)), blue: l.text.filter(function (_, i) { return S.LABEL_STYLES[l.style[i]] === 'highlighted'; }).join(),
                    rings: Array.from({ length: r.count }, function (_, i) { return S.RING_STYLES[r.style[i]]; }).sort().join(), arrows: Array.from({ length: scene.list.curves.count }, function (_, i) { return S.EDGE_STYLES[scene.list.curves.style[i]]; }).filter(function (s) { return s.indexOf('dependency') === 0; }).join() };
            }
            var file = M.nodeAt(model, 1, 'src/is.txt'), plain = seen({}), one = seen({ selected: file }), folder = seen({ selected: M.nodeAt(model, 1, 'src') });
            var found = seen({ matches: [file, M.nodeAt(model, 1, 'new.txt')] }), both = seen({ matches: [file, M.nodeAt(model, 1, 'new.txt')], selected: file });
            """);
        Assert.Equal(["", "is.txt", "src"], scripts.Get<string[]>("[plain.gold, one.gold, folder.gold]"));
        Assert.True(scripts.Is("plain.own !== 'null' && one.own === plain.own && folder.own === plain.own"), scripts.Text("[plain.own, one.own, folder.own].join(' ')"));
        Assert.Equal(["selected", "selected"], scripts.Get<string[]>("[one.rings, folder.rings]"));
        Assert.Equal(["dependency-selected", "dependency-selected"], scripts.Get<string[]>("[one.arrows, folder.arrows]"));
        // A search found the selected file too: gold wins, and the other one stays blue.
        Assert.Equal(["", "is.txt"], scripts.Get<string[]>("[found.gold, both.gold]"));
        Assert.Equal("new.txt", scripts.Text("both.blue"));
        Assert.True(scripts.Is("found.blue.split(',').sort().join() === 'is.txt,new.txt'"), scripts.Text("found.blue"));
    }

    /// <summary>Between two builds the mark grows with the zoom. The name goes with its edge, or it would lie in it and jump out with the next build.</summary>
    [Theory]
    [InlineData("big")]
    [InlineData("big/f7.cs")]
    public void The_name_of_what_is_selected_stays_at_the_edge_while_the_view_zooms(string path)
    {
        var scripts = new ActivityScripts().Run(Chosen).With("path", System.Text.Json.JsonSerializer.Serialize(path)).Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: '1', at: 1, files: Array.from({ length: 500 }, function (_, i) { return 'A big/f' + i + '.cs'; }) }] }])), layout = L.create(model, null); M.seek(model, 1);
            var node = M.nodeAt(model, 1, path), scene = gmScene(model, layout, { selected: node }), at = L.placeOf(layout, node), wrong = [], steps = 0, gaps = [];
            function viewAt(k) { return { k: k, x: 800 - at.x * k, y: 300 - at.y * k }; }
            [0.12, 0.3, 2.6].forEach(function (from) {
                steps++; S.update(scene, viewAt(from), steps * 2000); S.update(scene, viewAt(from), steps * 2000 + 1000);
                var c = scene.chosen;
                for (var k = from; k < from * 1.11; k *= 1.01) {
                    if (S.update(scene, viewAt(k), steps * 2000 + 1000 + k)) { wrong.push('built at ' + k); break; }
                    var l = scene.list.labels, i = Array.from(l.id.slice(0, l.count)).findIndex(function (_, n) { return S.LABEL_STYLES[l.style[n]] === 'selected'; });
                    // From the middle of the mark to the anchor in pixels, less the radius of the mark: the gap to its edge.
                    gaps.push(Math.abs(Math.hypot(l.x[i] - c.x, l.y[i] - c.y) * k - c.r * k));
                }
            });
            """);
        Assert.Empty(scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("gaps.length > 20 && gaps.every(function (g) { return g < 0.5; })"), scripts.Text("gaps.map(function (g) { return g.toFixed(1); }).join()"));
    }

    /// <summary>Buttons, the minimap and the name of the author lie over the picture. The name goes around them as it does at the edge.</summary>
    [Fact]
    public void The_name_of_the_selected_file_does_not_lie_below_what_covers_the_picture()
    {
        var scripts = new ActivityScripts().Run(Small + Chosen + """
            var node = M.nodeAt(model, 1, 'changed.txt'), covered = [1550, 8, 1590, 300, 1420, 780, 1592, 892, 12, 872, 300, 892], scene = gmScene(model, layout, { selected: node, covered: covered }), wrong = [], tried = 0, now = 0;
            function show(x, y) {
                var view = { k: 3, x: x - layout.x[node] * 3, y: y - layout.y[node] * 3 };
                S.update(scene, view, now += 16);
                var name = nameOf(scene, view, node), half = name.text.length * 3.2, version = scene.list.version;
                tried++;
                if (!name.isIn) wrong.push(x + ' ' + y + ' is out');
                for (var i = 0; i < covered.length; i += 4) if (name.x + half > covered[i] && name.x - half < covered[i + 2] && name.y + 13 > covered[i + 1] && name.y < covered[i + 3]) wrong.push(x + ' ' + y + ' is below ' + i / 4);
                if (S.update(scene, view, now += 16) || scene.list.version !== version) wrong.push(x + ' ' + y + ' is built again at rest');
            }
            // Slowly past each of them, so that the list is built only when it has to be.
            for (var y = 0; y <= 900; y += 6) show(1480, y);
            for (var x = 1300; x <= 1600; x += 6) [150, 760, 790, 895].forEach(function (y) { show(x, y); });
            for (var x = 0; x <= 400; x += 6) [850, 865, 895].forEach(function (y) { show(x, y); });
            """);
        Assert.Empty(scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Number("tried") > 400);
    }

    [Fact]
    public void Other_names_make_way_for_the_one_of_the_selected_file()
    {
        var scripts = new ActivityScripts().Run(Chosen + """
            var model = gmModel(gmData('g', gmWorkspace(30, 6, 10))), layout = L.create(model, null), wrong = [], names = 0; M.seek(model, model.stepCount);
            for (var node = model.repoCount; node < model.nodeCount; node += 97) if (model.isFile[node]) [0.4, 1, 1.7, 3].forEach(function (k) {
                var view = { k: k, x: 700 - layout.x[node] * k, y: 400 - layout.y[node] * k }, scene = gmScene(model, layout, { step: model.stepCount - 1 });
                S.update(scene, view, 0); // the names of the others are there already
                S.set(scene, { selected: node });
                S.update(scene, view, 16);
                var l = scene.list.labels, own = nameOf(scene, view, node), at = own && { x: own.x, y: own.y };
                names += l.count;
                if (!own || own.text !== S.displayText(model.name[node], 34)) { wrong.push(node + ' at ' + k); return; }
                for (var i = 0; i < l.count; i++) {
                    if (l.id[i] === node) continue;
                    var other = nameOf(scene, view, l.id[i]);
                    if (Math.abs(other.x - at.x) < (other.text.length + own.text.length) * 2.5 && Math.abs(other.y - at.y) < 13) wrong.push(node + ' at ' + k + ' under ' + other.text);
                }
            });
            """);
        Assert.Empty(scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Number("names") > 200);
    }

    [Fact]
    public void At_the_edge_the_name_of_the_selected_file_stays_in_the_picture_while_the_view_moves()
    {
        var scripts = new ActivityScripts().Run(Small + Chosen + """
            var node = M.nodeAt(model, 1, 'changed.txt'), scene = gmScene(model, layout, { selected: node }), wrong = [], rebuilt = 0, now = 0;
            function show(x, y) {
                var view = { k: 3, x: x - layout.x[node] * 3, y: y - layout.y[node] * 3 };
                if (S.update(scene, view, now += 16)) rebuilt++;
                var version = scene.list.version;
                if (S.update(scene, view, now += 16) || scene.list.version !== version) wrong.push(x + ' ' + y + ' is built again at rest');
                return nameOf(scene, view, node);
            }
            for (var x = 0; x <= 1600; x += 20) [0, 3, 450, 897, 900].forEach(function (y) { var name = show(x, y); if (!name || !name.isIn || !name.once) wrong.push(x + ' ' + y + ' ' + JSON.stringify(name)); });
            for (var y = 0; y <= 900; y += 20) [0, 3, 1597, 1600].forEach(function (x) { var name = show(x, y); if (!name || !name.isIn) wrong.push(x + ' ' + y + ' ' + JSON.stringify(name)); });
            // A mark that is not in the picture has none, and gets it when it comes.
            show(-60, 450);
            var gone = nameOf(scene, { k: 3, x: 0, y: 0 }, node);
            show(800, 450);
            while (scene.returns < Infinity || scene.names.isWaiting) { now += 1000; show(800, 450); } // names that made way come back after a time
            rebuilt = 0;
            for (var x = 800; x < 900; x += 10) show(x, 450);
            """);
        Assert.Empty(scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("gone === null"));
        // In the middle a movement costs nothing.
        Assert.Equal(0, scripts.Number("rebuilt"));
    }

    [Theory]
    [InlineData(600, 100, 90)]
    [InlineData(600, 20, 420)] // the bend of the whole curve lies in the target
    [InlineData(600, 420, 20)]
    [InlineData(600, 20, 575)]
    [InlineData(600, 300, 300)] // they touch
    [InlineData(600, 299, 300)]
    [InlineData(300, 200, 260)] // one lies partly in the other
    [InlineData(100, 400, 30)] // the target lies in the source
    [InlineData(100, 30, 400)] // the source lies in the target
    [InlineData(401, 30, 400)] // it lies on the edge of it
    [InlineData(399, 30, 400)]
    [InlineData(5, 30, 400)]
    [InlineData(0, 30, 400)]
    public void The_line_of_a_dependency_ends_on_the_edge_of_the_target_with_the_head_on_it(int distance, int source, int target)
    {
        var scripts = new ActivityScripts().Run(Small + $$"""
            var a = layout.repositories[0], b = layout.repositories[1], bad = [];
            function put(area, x, y, r) { area.x = x - area.cx; area.y = y - area.cy; area.r = r; }
            for (var turn = 0; turn < 12; turn++) {
                put(a, 1000, 500, {{source}});
                put(b, 1000 + {{distance}} * Math.cos(turn * Math.PI / 6), 500 + {{distance}} * Math.sin(turn * Math.PI / 6), {{target}});
                var scene = gmScene(model, layout, { showAllDependencies: true }), c = scene.list.curves, k = 0.6;
                S.update(scene, { k: k, x: 800 - 1000 * k, y: 450 - 500 * k }, 0);
                var bx = b.x + b.cx, by = b.y + b.cy, head = Math.hypot(c.x2[0] - c.cx[0], c.y2[0] - c.cy[0]), length = Math.hypot(c.x2[0] - c.x1[0], c.y2[0] - c.y1[0]);
                var inward = ((bx - c.x2[0]) * (c.x2[0] - c.cx[0]) + (by - c.y2[0]) * (c.y2[0] - c.cy[0])) / head / {{target}};
                if (Math.abs(Math.hypot(c.x2[0] - bx, c.y2[0] - by) - {{target}}) > 0.1) bad.push(turn + ' does not end on the edge');
                // The renderer turns the head as the line goes from its bend to its end. That has to be a real direction, and one that crosses the edge.
                if (!(head * k > 4)) bad.push(turn + ' has no direction');
                if (!(Math.abs(inward) > 0.7) || (inward > 0) !== ({{distance}} >= {{target}})) bad.push(turn + ' has a head in a wrong direction: ' + inward);
                if (!(length * k > 9)) bad.push(turn + ' is hidden by its head');
            }
            """);

        Assert.Empty(scripts.Get<string[]>("bad"));
    }

    [Fact]
    public void Matches_selection_and_uncommitted_changes_are_marked_and_move_nothing()
    {
        var scripts = new ActivityScripts().Run(Small + """
            M.seek(model, 1);
            var plain = gmScene(model, layout), scene = gmScene(model, layout), found = M.search(model, 'lib.txt', 5).nodes, view = gmView(layout);
            S.update(plain, view, 0);
            S.set(scene, { matches: found, selected: M.nodeAt(model, 1, 'new.txt'), pending: new Map([[1, 3], [3, 1], [2, 0], [99, 4]]) });
            S.update(scene, view, 0);
            var rings = [], r = scene.list.rings;
            for (var i = 0; i < r.count; i++) rings.push(S.RING_STYLES[r.style[i]]);
            """);

        Assert.Equal(["match", "selected"], scripts.Get<string[]>("rings"));
        Assert.Equal(["1 uncommitted change", "3 uncommitted changes"], scripts.Get<string[]>("scene.list.labels.text.filter(function (t) { return t.indexOf('uncommitted') > 0; }).sort()"));
        // The match is not touched yet at this moment, and is shown with the way to it all the same.
        Assert.Equal("file", scripts.Text("gmStyle(scene, 'lib.txt', 2)"));
        Assert.Equal("0 nodes", scripts.Text("gmStyle(plain, 'lib.txt', 2)"));
        Assert.True(scripts.Is("gmNodes(plain).every(function (n) { return gmNodes(scene).some(function (o) { return o.id === n.id && o.x === n.x && o.y === n.y; }); })"));
    }

    [Fact]
    public void Far_away_a_repository_is_one_mark_then_its_folders_then_its_files()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', gmWorkspace(30, 8, 16))), layout = L.create(model, null), scene = gmScene(model, layout);
            M.seek(model, model.stepCount);
            function kinds(k) {
                var b = L.boundsOf(layout), result = { files: 0, folders: 0, repositories: 0 };
                S.update(scene, { k: k, x: 800 - (b.left + b.right) / 2 * k, y: 450 - (b.top + b.bottom) / 2 * k }, 0);
                gmNodes(scene).forEach(function (n) { if (n.style.startsWith('file')) result.files++; else if (n.style.startsWith('aggregate')) { if (n.node < 30) result.repositories++; else result.folders++; } });
                return result;
            }
            """);

        Assert.Equal(new Detail(0, 0, 30), scripts.Get<Detail>("kinds(0.05)"));
        var middle = scripts.Get<Detail>("kinds(0.3)");
        Assert.True(middle is { Files: 0, Folders: > 200, Repositories: 0 }, middle.ToString());
        var near = scripts.Get<Detail>("kinds(1)");
        Assert.True(near is { Files: > 100, Folders: 0 }, near.ToString());
        // Only what is in view: near by there are fewer files than there are.
        Assert.True(near.Files < scripts.Number("model.isFile.filter(function (f) { return f; }).length"));
    }

    private sealed record Detail(int Files, int Folders, int Repositories);

    [Fact]
    public void Nothing_outside_the_view_is_in_the_list_and_every_id_is_there_once()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', gmWorkspace(20, 8, 12))), layout = L.create(model, null), scene = gmScene(model, layout), outside = 0, twice = 0, unknown = 0, total = 0, middles = 0;
            M.seek(model, model.stepCount);
            [0.6, 1, 2, 5, 12].forEach(function (zoom) {
                var view = gmView(layout, [4], zoom);
                S.update(scene, view, 0);
                var nodes = gmNodes(scene), ids = new Set(), circles = new Set(nodes.filter(function (n) { return n.under; }).map(function (n) { return n.node; }));
                total += nodes.length;
                nodes.forEach(function (n) {
                    var x = n.x * view.k + view.x, y = n.y * view.k + view.y, r = n.r * view.k;
                    // The middle of a repository or folder comes with its circle, also when only the edge of that is in view.
                    var middle = !n.under && /^(repository|folder)-/.test(n.style) && circles.has(n.node);
                    if (middle) middles++;
                    else if (x + r < -1600 * 0.2 || x - r > 1600 * 1.2 || y + r < -900 * 0.2 || y - r > 900 * 1.2) outside++;
                    if (ids.has(n.id)) twice++;
                    ids.add(n.id);
                    if (n.style === undefined || n.heat > 4) unknown++;
                });
            });
            """);

        Assert.Equal([0, 0, 0], scripts.Get<int[]>("[outside, twice, unknown]"));
        Assert.True(scripts.Number("total") > 300 && scripts.Number("total - middles") > 200);
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(4, "")]
    [InlineData(16, "")]
    [InlineData(16, "reducedDetail: true")]
    public void Labels_cover_neither_each_other_nor_a_node_of_something_else(int zoom, string state)
    {
        var scripts = new ActivityScripts().Run($$"""
            var model = gmModel(gmData('g', gmWorkspace(8, 8, 12))), layout = L.create(model, null), scene = gmScene(model, layout, { {{state}} }), view = gmView(layout, null, {{zoom}});
            M.seek(model, model.stepCount);
            S.update(scene, view, 0);
            var l = scene.list.labels, boxes = [], bad = [];
            for (var i = 0; i < l.count; i++) {
                var half = l.text[i].length * [6, 5, 6][l.style[i]] / 2, x = l.x[i] * view.k + view.x, y = l.y[i] * view.k + view.y + l.offset[i];
                x += l.align[i] * (half + 5);
                boxes.push({ text: l.text[i], repository: l.id[i] >= 0 && l.id[i] < 8, x0: x - half, x1: x + half, y0: y + 1, y1: y + 12 });
            }
            boxes.forEach(function (a, i) {
                boxes.slice(i + 1).forEach(function (b) { if (a.x0 < b.x1 && a.x1 > b.x0 && a.y0 < b.y1 && a.y1 > b.y0) bad.push(a.text + ' on ' + b.text); });
                if (!a.repository) gmNodes(scene).forEach(function (n) { var x = n.x * view.k + view.x, y = n.y * view.k + view.y; if (!n.under && n.r * view.k > 2 && x > a.x0 && x < a.x1 && y > a.y0 && y < a.y1) bad.push(a.text + ' on a node'); });
            });
            """);

        Assert.Empty(scripts.Get<string[]>("bad"));
        Assert.True(scripts.Number("l.count") > 5);
        Assert.True(scripts.Number("l.count") <= 220);
    }

    [Fact]
    public void What_is_under_a_point_is_what_is_drawn_there()
    {
        var scripts = new ActivityScripts().Run(Small + """
            var scene = gmScene(model, layout), view = gmView(layout);
            S.update(scene, view, 0);
            function at(x, y) { var h = S.hit(scene, view, x * view.k + view.x, y * view.k + view.y); return h ? h.kind + ' ' + model.name[h.node] : 'nothing'; }
            function on(path) { var p = L.placeOf(layout, M.nodeAt(model, 1, path)); return at(p.x, p.y); }
            var area = layout.repositories[3], bounds = L.boundsOf(layout);
            """);

        Assert.Equal(["file new.txt", "file is.txt", "folder src", "repository api"], scripts.Get<string[]>("['new.txt', 'src/is.txt', 'src', ''].map(on)"));
        Assert.Equal("area broken", scripts.Text("at(area.x + area.cx + area.r * 0.8, area.y + area.cy)"));
        Assert.Equal("nothing", scripts.Text("at(bounds.left - 500, bounds.top)"));
        scripts.Run("var far = { k: 0.02, x: 800, y: 450 }; S.update(scene, far, 0); var p = layout.repositories[0], sum = S.hit(scene, far, (p.x + p.cx) * 0.02 + 800, (p.y + p.cy) * 0.02 + 450);");
        Assert.Equal("true", scripts.Text("String(sum !== null && sum.summary)"));
    }

    [Fact]
    public void A_folder_with_thousands_of_files_shows_sums_until_there_is_room()
    {
        var scripts = new ActivityScripts().Run("""
            var files = []; for (var i = 0; i < 8000; i++) files.push((i % 3 ? 'A' : 'M') + ' data/record-' + i + '.json');
            var model = gmModel(gmData('g', [{ id: 1, name: 'data', commits: [{ sha: '1', at: 1, files: files.concat(['A tool/a.cs', 'A tool/b.cs']) }] }])), layout = L.create(model, null), folder = M.nodeAt(model, 1, 'data');
            M.seek(model, 1);
            var scene = gmScene(model, layout);
            function count(zoom) { S.update(scene, gmView(layout, [folder], zoom), 0); var nodes = gmNodes(scene); return [nodes.filter(function (n) { return n.style.startsWith('aggregate'); }).length, nodes.filter(function (n) { return n.style.startsWith('file'); }).length]; }
            var whole = count(1), text = scene.list.labels.text.slice(), styles = new Set(gmNodes(scene).map(function (n) { return n.style; })), near = count(6);
            S.pulse(scene, 0, 1000);
            """);

        var whole = scripts.Get<int[]>("whole");
        Assert.InRange(whole[0], 100, 600);
        Assert.Contains("data (8000 files)", scripts.Get<string[]>("text"));
        // The small folder beside it still shows its files.
        Assert.Equal(2, whole[1]);
        var near = scripts.Get<int[]>("near");
        Assert.Equal(0, near[0]);
        Assert.InRange(near[1], 100, 6000);
        Assert.Equal(2, scripts.Number("scene.live.length"));
    }

    // A zoom at 60 frames a second, in and out. `back` has the names of folders and files that went and were there again within half a second.
    private const string Zoom = """
        var model = gmModel(gmData('g', gmWorkspace(12, 24, 6), 120)), layout = L.create(model, null), now = 0, back = [], gone = new Map(), shown = new Set();
        M.seek(model, model.stepCount);
        var scene = gmScene(model, layout), box = L.boundsOf(layout), cx = (box.left + box.right) / 2, cy = (box.top + box.bottom) / 2;
        function ids() { return new Set(Array.from(scene.list.labels.id.slice(0, scene.list.labels.count)).filter(function (_, i) { return scene.list.labels.style[i] === 1; })); }
        function step(k) {
            now += 1000 / 60;
            var again = S.update(scene, { k: k, x: 800 - cx * k, y: 450 - cy * k }, now), there = ids();
            there.forEach(function (id) { if (!shown.has(id) && now - gone.get(id) < 500) back.push(id); });
            shown.forEach(function (id) { if (!there.has(id)) gone.set(id, now); });
            shown = there;
            return again;
        }
        """;

    [Fact]
    public void Names_do_not_go_and_come_back_while_the_view_moves()
    {
        var scripts = new ActivityScripts().Run(Zoom + "for (var i = 0; i <= 120; i++) step(0.3 * Math.pow(24, i / 120)); for (i = 120; i >= 0; i--) step(0.3 * Math.pow(24, i / 120));");

        Assert.True(scripts.Number("gone.size") > 50);
        Assert.Equal(0, scripts.Number("back.length"));
    }

    [Fact]
    public void Names_of_repositories_do_not_blink_when_the_activity_goes_from_one_to_the_next()
    {
        // The active repository has its name first and can cover the one beside it. Ten steps a second.
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', gmWorkspace(60, 3, 6), 120)), layout = L.create(model, null), scene = gmScene(model, layout), box = L.boundsOf(layout), gone = new Map(), shown = new Map(), back = 0;
            M.seek(model, model.stepCount);
            var k = Math.min(1600 / (box.right - box.left), 900 / (box.bottom - box.top)), view = { k: k, x: 800 - k * (box.left + box.right) / 2, y: 450 - k * (box.top + box.bottom) / 2 };
            for (var i = 0; i < 100; i++) {
                S.set(scene, { step: i }); S.update(scene, view, i * 100);
                var l = scene.list.labels, there = new Map(); for (var n = 0; n < l.count; n++) there.set(l.id[n], l.style[n]);
                there.forEach(function (style, id) { if (style !== 2 && !shown.has(id) && i * 100 - gone.get(id) < 500) back++; });
                shown.forEach(function (_, id) { if (!there.has(id)) gone.set(id, i * 100); });
                shown = there;
            }
            """);

        Assert.True(scripts.Number("gone.size") > 3);
        Assert.Equal(0, scripts.Number("back"));
    }

    [Theory]
    [InlineData("0.6", 12)]
    [InlineData("1", 22)]
    public void Names_of_repositories_keep_their_places_during_a_replay(string zoom, int names)
    {
        // The view rests, and 180 steps bring dots and names. A name can go to another place for two reasons only: a dot comes where it is, or the name of
        // the active repository has no other place. Neither happens here. It was 24 and 28 times when names that are new could take the place too.
        var scripts = new ActivityScripts().Run($$"""
            var model = gmModel(gmData('g', gmWorkspace(60, 3, 6), 120)), layout = L.create(model, null), scene = gmScene(model, layout), box = L.boundsOf(layout), shown = new Map(), moved = 0, count = 0;
            var k = {{zoom}} * Math.min(1600 / (box.right - box.left), 900 / (box.bottom - box.top)), view = { k: k, x: 800 - k * (box.left + box.right) / 2, y: 450 - k * (box.top + box.bottom) / 2 };
            for (var i = 0; i < model.stepCount; i++) {
                M.seek(model, i + 1); S.set(scene, { step: i }); S.update(scene, view, i * 700);
                var l = scene.list.labels, there = new Map(); for (var n = 0; n < l.count; n++) if (l.id[n] >= 0 && l.id[n] < 60) there.set(l.id[n], l.y[n] + '/' + l.offset[n]);
                there.forEach(function (place, id) { if (shown.has(id) && shown.get(id) !== place) moved++; });
                count += there.size; shown = there;
            }
            """);

        Assert.Equal(0, scripts.Number("moved"));
        Assert.True(scripts.Number("count / model.stepCount") > names);
    }

    [Theory]
    [InlineData("Contoso.File.Mail|Contoso.File.Tape|Contoso.File", "Mail|Tape|Contoso.File")]
    [InlineData("Contoso.Mail|Contoso.Tape|Contoso", "Mail|Tape|Contoso")] // the one that is only the shared part keeps it
    [InlineData("Contoso|Contoso.Mail|Contoso.Tape", "Contoso|Mail|Tape")]
    [InlineData("shop-api|shop-web", "api|web")]
    [InlineData("team/shop_api|team/shop_web", "api|web")]
    [InlineData("Contoso.Mail|Contoso.Mapi", "Mail|Mapi")] // "Contoso.Ma" is no part
    [InlineData("shopapi|shopweb", "shopapi|shopweb")]
    [InlineData("Contoso.Mail|Other.Tape", "Contoso.Mail|Other.Tape")]
    [InlineData("Mail|Mail.Mail", "Mail|Mail.Mail")] // two would be the same
    [InlineData("Mail|mail.MAIL", "Mail|mail.MAIL")]
    [InlineData("shop-1|shop-2", "shop-1|shop-2")] // a number alone is no name
    [InlineData("Contoso.|Contoso.Mail", "Contoso.|Contoso.Mail")] // nothing would be left
    [InlineData(".github|.config", ".github|.config")]
    [InlineData("Contoso.Mail", "Contoso.Mail")]
    public void What_all_names_of_repositories_begin_with_is_left_out(string names, string expected)
    {
        Assert.Equal(expected, new ActivityScripts().Text($"S.shortNames('{names}'.split('|')).join('|')"));
    }

    // Circles of all sizes close to each other, and the box of every name on the screen.
    private const string Close = """
        var words = ['Archive', 'Backup', 'Catalog', 'Database', 'Exchange', 'Formatting', 'Geometry', 'Hashing'];
        var data = gmWorkspace(32, 6, 9); data.forEach(function (r, i) { r.name = 'Contoso.' + (i % 2 ? 'File.' : '') + words[i % 8] + (i < 8 ? '' : 'ABC'[i / 8 - 1 | 0]); r.commits.length = i === 13 ? 6 : i % 3 ? 0 : 2; });
        var model = gmModel(gmData('g', data, 120)), layout = L.create(model, null), scene = gmScene(model, layout), box = L.boundsOf(layout), bad = [], across = [], texts = new Map(), named = 0;
        S.resize(scene, 784, 530);
        function look(zoom, now, nearer) {
            var k = zoom * Math.min(724 / (box.right - box.left), 470 / (box.bottom - box.top)), v = { k: k, x: 392 - k * (box.left + box.right) / 2, y: 265 - k * (box.top + box.bottom) / 2 }, l = scene.list.labels;
            S.update(scene, v, now);
            for (var i = 0; i < l.count; i++) {
                if (l.id[i] < 0 || l.id[i] >= 32) continue;
                named++;
                if (!texts.has(l.id[i])) texts.set(l.id[i], new Set());
                texts.get(l.id[i]).add(l.text[i]);
                var wide = l.text[i].length * [7, 6, 7][l.style[i]], left = l.x[i] * v.k + v.x + (l.align[i] === 0 ? -wide / 2 : l.align[i] > 0 ? 5 : -5 - wide), top = l.y[i] * v.k + v.y + l.offset[i], high = [15, 13, 15][l.style[i]];
                var far = layout.repositories.map(function (a, r) {
                    var x = (a.x + a.cx) * v.k + v.x, y = (a.y + a.cy) * v.k + v.y;
                    return { r: r, d: Math.max(0, Math.hypot(Math.max(left - x, 0, x - left - wide), Math.max(top - y, 0, y - top - high)) - a.r * v.k) };
                });
                far.forEach(function (o) { if (o.r !== l.id[i] && o.d < far[l.id[i]].d + (nearer === undefined ? 3 : nearer)) bad.push(zoom + ' ' + l.text[i] + ': ' + far[l.id[i]].d.toFixed(1) + ' to its own circle, ' + o.d.toFixed(1) + ' to that of ' + model.name[o.r]); });
                if (l.style[i] !== 2) gmNodes(scene).forEach(function (n) { var x = n.x * v.k + v.x, y = n.y * v.k + v.y, r = n.r * v.k; if (!n.under && r > 2 && x > left && x < left + wide && y > top + 1 && y < top + high - 2) across.push(zoom + ' ' + l.text[i]); });
            }
        }
        """;

    [Fact]
    public void The_name_of_a_repository_is_clearly_nearest_to_its_own_circle()
    {
        var scripts = new ActivityScripts().Run(Close + """
            var now = 0;
            for (var i = 0; i < model.stepCount; i++) { M.seek(model, i + 1); S.set(scene, { step: i }); look(1, now += 700); }
            // While the view zooms no name may be nearer to another circle (a pixel for the width that is only estimated here), and at rest it is as before.
            for (i = 0; i < 60; i++) look(3.6 * Math.pow(6, -i / 60), now += 50, -1);
            for (i = 0; i < 60; i++) look(0.6 * Math.pow(6, i / 60), now += 50, -1);
            look(3.6, now += 5000);
            """);

        Assert.True(scripts.Number("named") > 500);
        Assert.Empty(scripts.Get<string[]>("bad.slice(0, 10)"));
    }

    // The camera goes in and out, rests a second at both ends, and a commit follows each time. All changes a person sees are counted.
    private const string Camera = """
        var now = 0, came = 0, goes = 0, jumps = 0, elsewhere = 0, prev = new Map(), last = new Map();
        function frame(zoom) {
            now += 16; look(zoom, now);
            var there = new Map(Array.from(scene.named).filter(function (n) { return n[0] >= 0 && n[0] < 32; }));
            there.forEach(function (p, id) { if (!prev.has(id)) { came++; if (last.has(id) && last.get(id) !== p) elsewhere++; } else if (prev.get(id) !== p) jumps++; last.set(id, p); });
            prev.forEach(function (_, id) { if (!there.has(id)) goes++; });
            prev = there;
        }
        function travel(from, to) { for (var i = 1; i <= 50; i++) frame(from * Math.pow(to / from, i / 50)); }
        function rest(zoom, milliseconds) { for (var i = 0; i < milliseconds; i += 16) frame(zoom); }
        """;

    [Fact]
    public void Names_do_not_come_and_go_with_the_camera_during_a_replay()
    {
        // Twelve ways in and out. It was 331 changes when names were chosen while the camera moved.
        var scripts = new ActivityScripts().Run(Close + Camera + """
            S.set(scene, { isPlaying: true }); M.seek(model, 1); rest(0.8, 1000); came = goes = jumps = elsewhere = 0;
            for (var turn = 0; turn < 12; turn++) { M.seek(model, turn + 2); S.set(scene, { step: turn + 1 }); if (turn % 2) travel(2.4, 0.8); else travel(0.8, 2.4); rest(turn % 2 ? 0.8 : 2.4, 1000); }
            """);

        Assert.InRange(scripts.Number("goes + jumps + elsewhere"), 0, 40);
        Assert.True(scripts.Number("prev.size") >= 5);
    }

    [Fact]
    public void Names_that_are_not_there_come_when_the_view_rests_and_then_nothing_happens()
    {
        var scripts = new ActivityScripts().Run(Close + Camera + "M.seek(model, model.stepCount); rest(0.6, 1000); var far = prev.size; came = 0; travel(0.6, 2); rest(2, 200);");
        Assert.Equal(0, scripts.Number("came"));

        scripts.Run("rest(2, 300);");
        Assert.True(scripts.Number("came") > 2);
        scripts.Run("rest(2, 1000);"); // those that went on the way have their time
        Assert.False(scripts.Is("S.isAnimating(scene, now)"));
        scripts.Run("var version = scene.list.version; rest(2, 3000);");
        Assert.True(scripts.Is("scene.list.version === version"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_a_replay_that_runs_lets_the_names_wait_longer(bool isPlaying)
    {
        // A step while nothing plays is a jump to a moment: no next commit moves the camera again.
        var scripts = new ActivityScripts().Run(Close + Camera + "M.seek(model, 1); rest(0.6, 1000); S.set(scene, { step: 1, isPlaying: " + (isPlaying ? "true" : "false") + " }); came = 0; travel(0.6, 2); rest(2, 200);");
        Assert.Equal(0, scripts.Number("came"));
        scripts.Run("rest(2, 300);");
        Assert.Equal(!isPlaying, scripts.Is("came > 2"));

        // A pause ends the wait.
        scripts.Run("rest(2, 800); S.set(scene, { isPlaying: false }); rest(2, 32);");
        Assert.True(scripts.Number("came") > 2);
    }

    [Fact]
    public void After_steps_of_the_wheel_the_names_have_the_distance_of_a_view_at_rest()
    {
        // The last step is the zoom of the view at rest, so nothing else changes any more.
        var scripts = new ActivityScripts().Run(Close + Camera + """
            M.seek(model, model.stepCount);
            for (var from = 0.5; from < 2.4; from += 0.17) for (var way = -1; way < 2; way += 2) {
                var zoom = from; rest(zoom, 3000);
                for (var s = 0; s < 6; s++) { zoom *= Math.exp(way * 0.15); rest(zoom, 96); }
                rest(zoom, 3000); bad.length = across.length = named = 0; look(zoom, now += 16);
                if (bad.length || across.length || !named) throw new Error(zoom + ' ' + named + ' ' + bad.concat(across).join());
            }
            """);
        Assert.True(scripts.Is("named > 0"));
    }

    [Theory]
    [InlineData("pending: new Map(layout.repositories.map(function (a) { return [a.id, 3]; }))", "pending: new Map()")]
    [InlineData("matches: files.slice(0, 40)", "matches: []")]
    [InlineData("matches: files.slice(0, 40), selected: 13", "matches: [], selected: -1")]
    [InlineData("matches: [0, 3, 6, 9, 12, 15, 18, 21, 24, 27, 30]", "matches: []")]
    public void What_was_in_the_way_of_a_name_leaves_room_for_it_when_it_goes(string there, string gone)
    {
        var scripts = new ActivityScripts().Run(Close + Camera + "var there = function () { return { " + there + " }; }, gone = { " + gone + " };" + """
            M.seek(model, model.stepCount);
            var files = []; for (var i = model.repoCount; i < model.net.length; i++) if (model.isFile[i] && model.net[i]) files.push(i);
            [0.6, 0.8, 1, 1.3, 1.7, 2.2].forEach(function (zoom) {
                rest(zoom, 3000); S.set(scene, there()); rest(zoom, 3000); S.set(scene, gone); rest(zoom, 3000);
                // Testing every place finds no name more.
                var names = prev.size; scene.names.chosenAt = 0; scene.dirty = true; rest(zoom, 3000);
                if (prev.size !== names) throw new Error(zoom + ': ' + names + ', and there is room for ' + prev.size);
            });
            """);
        Assert.True(scripts.Number("prev.size") > 0);
    }

    [Fact]
    public void A_pulse_has_the_color_of_its_dot()
    {
        // A renamed file is not modified on the map, and a copied one is not added.
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: '1', at: 1, files: ['A new.txt', 'M old.txt', 'D gone.txt', 'R was.txt > is.txt', 'C one.txt > two.txt', 'T kind.txt'] }] }]));
            var layout = L.create(model, null); M.seek(model, 1);
            var scene = gmScene(model, layout); S.pulse(scene, 0, 0); S.update(scene, gmView(layout), 10);
            var pulses = Array.from({ length: scene.list.pulses.count }, function (_, i) { return model.name[scene.live[i].node] + ' ' + S.PULSE_STYLES[scene.list.pulses.style[i]]; });
            """);
        Assert.Equal(["new.txt added", "old.txt modified", "gone.txt deleted", "is.txt renamed", "two.txt modified", "kind.txt modified"], scripts.Get<string[]>("pulses"));
    }

    [Fact]
    public void No_place_is_tested_again_for_a_circle_whose_situation_did_not_change()
    {
        // A place that is free of other names and dots is compared with all circles. That is counted.
        var scripts = new ActivityScripts().Run(Close + Camera + """
            M.seek(model, model.stepCount); rest(1, 1000);
            var tests = 0; layout.repositories.every = function (act) { tests++; return Array.prototype.every.call(this, act); };
            function again(change) { tests = 0; change(); var version = scene.list.version; now += 1000; S.update(scene, view(), now); return scene.list.version === version ? -1 : tests; }
            function view() { var k = Math.min(724 / (box.right - box.left), 470 / (box.bottom - box.top)); return { k: k, x: 392 - k * (box.left + box.right) / 2, y: 265 - k * (box.top + box.bottom) / 2 }; }
            var same = again(function () { scene.dirty = true; }), other = again(function () { S.set(scene, { matches: [3] }); }), whole = again(function () { scene.names.chosenAt = scene.names.heldAt = 1; scene.dirty = true; });
            """);

        Assert.Equal(0, scripts.Number("same"));
        Assert.True(scripts.Is("other > 0 && other < whole / 3"), scripts.Text("other + ' of ' + whole"));
    }

    [Fact]
    public void Only_a_name_that_is_looked_for_lies_across_the_dots_of_its_circle()
    {
        var scripts = new ActivityScripts().Run(Close + "M.seek(model, model.stepCount); [0.7, 1, 1.5, 2.5].forEach(function (z, i) { look(z, i * 2000); });");
        Assert.Empty(scripts.Get<string[]>("across"));

        // Found by a search: each of them has a name then where it can have one.
        scripts.Run("var before = named; named = 0; S.set(scene, { matches: [0, 3, 6, 9, 12, 13, 15, 18] }); look(1, 20000); var found = Array.from(scene.list.labels.style.slice(0, scene.list.labels.count)).filter(function (s) { return s === 2; }).length;");
        Assert.True(scripts.Number("found") >= 6);
    }

    [Fact]
    public void Names_do_not_change_between_long_and_short_during_a_replay()
    {
        var scripts = new ActivityScripts().Run(Close + "for (var i = 0; i < model.stepCount; i++) { M.seek(model, i + 1); S.set(scene, { step: i, matches: i % 5 ? [] : [3] }); look(1 + (i % 7) / 10, i * 700); }");

        Assert.True(scripts.Number("texts.size") > 15);
        Assert.True(scripts.Is("Array.from(texts.values()).every(function (t) { return t.size === 1; }) && Array.from(texts).every(function (t) { return !/Contoso/.test(Array.from(t[1])[0]); })"));
    }

    [Fact]
    public void A_very_small_repository_has_a_small_name_and_it_does_not_change_back_and_forth()
    {
        var scripts = new ActivityScripts().Run(Close + """
            var small = 1, r = layout.repositories[small].r, unit = Math.min(724 / (box.right - box.left), 470 / (box.bottom - box.top)), styles = [];
            function styleAt(pixels, now) { look(pixels / r / unit, now); var l = scene.list.labels, i = Array.from(l.id.slice(0, l.count)).indexOf(small); styles.push(i < 0 ? 'none' : S.LABEL_STYLES[l.style[i]]); }
            layout.repositories.forEach(function (a, i) { if (i !== small) a.x += 100000; }); // alone, so that it always has a place
            box = { left: layout.repositories[small].x + layout.repositories[small].cx - 1000, right: layout.repositories[small].x + layout.repositories[small].cx + 1000, top: layout.repositories[small].y + layout.repositories[small].cy - 1000, bottom: layout.repositories[small].y + layout.repositories[small].cy + 1000 };
            unit = Math.min(724 / 2000, 470 / 2000);
            [12, 15, 13, 15, 19, 15, 12].forEach(function (p, i) { scene.dirty = true; styleAt(p, i * 2000); });
            """);

        Assert.Equal("path path path path repository repository path", scripts.Text("styles.join(' ')"));
    }

    [Fact]
    public void A_repository_whose_name_only_waits_is_not_reported_as_one_without_a_name()
    {
        // The page lists what is in `unnamed`. A name that went a moment ago can come back, so it is not on the list before that is decided, and then it is.
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', gmWorkspace(60, 3, 6), 120)), layout = L.create(model, null), scene = gmScene(model, layout), box = L.boundsOf(layout), had = new Map(), early = 0, waited = 0, now = 0;
            M.seek(model, model.stepCount);
            var k = Math.min(1600 / (box.right - box.left), 900 / (box.bottom - box.top)), view = { k: k, x: 800 - k * (box.left + box.right) / 2, y: 450 - k * (box.top + box.bottom) / 2 };
            function named() { return new Set(Array.from(scene.list.labels.id.slice(0, scene.list.labels.count)).filter(function (id) { return id >= 0 && id < 60; })); }
            function step() {
                S.update(scene, view, now);
                var there = named();
                there.forEach(function (r) { had.set(r, now); });
                had.forEach(function (at, r) { if (there.has(r) || now - at > 600) return; waited++; if (scene.list.unnamed.indexOf(r) >= 0) early++; });
            }
            for (var i = 0; i < 100; i++, now += 100) { S.set(scene, { step: i }); step(); }
            for (i = 0; i < 100 && S.isAnimating(scene, now); i++, now += 100) step();
            var there = named(), missing = []; for (var r = 0; r < 60; r++) if (!there.has(r)) missing.push(r);
            """);

        Assert.True(scripts.Number("waited") > 3);
        Assert.Equal(0, scripts.Number("early"));
        Assert.True(scripts.Is("i < 100 && missing.length > 0 && missing.join() === scene.list.unnamed.join()"), scripts.Text("i + ': ' + missing.join() + ' / ' + scene.list.unnamed.join()"));
    }

    [Fact]
    public void A_name_that_waits_is_there_soon_after_the_view_rests_and_then_nothing_happens()
    {
        // In, and at once back to where it began: what went on the way has to be there again, without another movement.
        var scripts = new ActivityScripts().Run(Zoom + """
            step(0.8); var before = shown.size, k = 0.8;
            for (var i = 0; i < 12; i++) step(k *= 1.05);
            for (i = 0; i < 12; i++) step(k /= 1.05);
            var least = shown.size, frames = 0, builds = 0;
            while (S.isAnimating(scene, now) && frames < 200) { frames++; if (step(k)) builds++; }
            var version = scene.list.version;
            for (i = 0; i < 100; i++) step(k);
            """);

        Assert.True(scripts.Is("least < before && shown.size >= before - 2"), scripts.Text("[before, least, shown.size].join()"));
        Assert.True(scripts.Is("frames > 5 && frames < 90 && builds > 0"), scripts.Text("frames + ' ' + builds"));
        Assert.Equal(0, scripts.Number("scene.list.version - version"));
    }

    [Fact]
    public void A_pulse_ends_and_the_list_is_built_only_when_something_changed()
    {
        var scripts = new ActivityScripts().Run(Small + """
            var scene = gmScene(model, layout), view = gmView(layout), builds = [];
            function step(now, v) { builds.push(S.update(scene, v || view, now)); }
            step(0); step(16);
            S.pulse(scene, 1, 100);
            step(100); var during = [S.isAnimating(scene, 100), scene.list.pulses.count];
            step(2000); var after = [S.isAnimating(scene, 2000), scene.list.pulses.count];
            step(2001, { k: view.k * 1.05, x: view.x, y: view.y });
            step(2002, { k: view.k * 1.3, x: view.x, y: view.y });
            M.seek(model, 1); step(2003, { k: view.k * 1.3, x: view.x, y: view.y });
            L.move(layout, 1, 5000, 0); step(2004, { k: view.k * 1.3, x: view.x, y: view.y });
            step(2005, { k: view.k * 1.3, x: view.x, y: view.y });
            """);

        Assert.Equal([true, false, false, false, false, true, true, true, false], scripts.Get<bool[]>("builds"));
        Assert.Equal("[true,5]", scripts.Text("JSON.stringify(during)"));
        Assert.Equal("[false,0]", scripts.Text("JSON.stringify(after)"));
    }

    [Fact]
    public void Text_from_a_repository_cannot_change_direction_or_run_on()
    {
        var scripts = new ActivityScripts();

        Assert.Equal("\uFFFDgnp\uFFFD.exe", scripts.Text(@"S.displayText('\u202Egnp\u2066.exe', 30)"));
        Assert.Equal("a b", scripts.Text(@"S.displayText('a\nb', 30)"));
        Assert.Equal("a b", scripts.Text(@"S.displayText('a\u0007b', 30)"));
        Assert.Equal("ThisIsAVeryLongNam...eFile.razor", scripts.Text("S.displayText('ThisIsAVeryLongNameThatGoesOnAndOn' + 'x'.repeat(5000) + 'TheFile.razor', 32)"));
        Assert.Equal(20, scripts.Number(@"Array.from(S.displayText('\uD83D\uDE00'.repeat(50), 20)).length"));
        Assert.True(scripts.Is("S.NODE_STYLES.length === 38 && new Set(S.NODE_STYLES).size === 38"));
    }

    [Fact]
    public void Renamed_copied_and_type_changed_files_have_a_sign_besides_their_style()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: '1', at: 1, files: ['R old.txt > new.txt', 'C a.txt > b.txt', 'T link', 'A plain.txt', 'M other.txt'] }] }])), layout = L.create(model, null);
            M.seek(model, 1);
            var scene = gmScene(model, layout), n = scene.list.nodes, signs = {};
            S.update(scene, gmView(layout), 0);
            for (var i = 0; i < n.count; i++) if (n.node[i] >= model.repoCount && model.isFile[n.node[i]]) signs[model.name[n.node[i]]] = S.SIGNS[n.sign[i]] + ' ' + S.NODE_STYLES[n.style[i]];
            """);

        Assert.Equal("renamed file-added", scripts.Text("signs['new.txt']"));
        Assert.Equal("copied file-added", scripts.Text("signs['b.txt']"));
        Assert.Equal("type-changed file-modified", scripts.Text("signs['link']"));
        Assert.Equal(["none file-added", "none file-modified", "none file-deleted"], scripts.Get<string[]>("['plain.txt', 'other.txt', 'old.txt'].map(function (f) { return signs[f]; })"));
    }

    [Fact]
    public void A_repository_without_room_for_its_name_is_reported()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(60, 3, 6).map(function (r) { return Object.assign(r, { name: 'a-rather-long-repository-name-' + r.id }); }), model = gmModel(gmData('g', all)), layout = L.create(model, null), scene = gmScene(model, layout);
            M.seek(model, model.stepCount);
            function check(zoom) {
                S.update(scene, gmView(layout, null, zoom), 0);
                var v = gmView(layout, null, zoom), named = new Set(), l = scene.list.labels, shown = gmNodes(scene).filter(function (n) {
                    var x = n.x * v.k + v.x, y = n.y * v.k + v.y, r = n.r * v.k;
                    return n.under && n.style.indexOf('area') === 0 && x + r > 0 && y + r > 0 && x - r < scene.width && y - r < scene.height; }).map(function (n) { return n.node; });
                for (var i = 0; i < l.count; i++) if (l.id[i] >= 0 && l.id[i] < 60) named.add(l.id[i]);
                return JSON.stringify(shown.filter(function (r) { return !named.has(r); }).sort(function (a, b) { return a - b; })) === JSON.stringify(scene.list.unnamed);
            }
            var far = check(0.3), missing = scene.list.unnamed.length, near = check(3);
            """);

        Assert.True(scripts.Is("far && near"));
        Assert.InRange(scripts.Number("missing"), 1, 59);
    }

    [Fact]
    public void Marks_on_the_same_pixels_do_not_hide_another_kind_of_change()
    {
        var scripts = new ActivityScripts().Run("""
            var files = []; for (var f = 0; f < 700; f++) files.push((f % 97 === 5 ? 'D' : 'A') + ' src/Part' + f + '/file.cs');
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: '1', at: 1, files: files }] }])), layout = L.create(model, null), scene = gmScene(model, layout);
            M.seek(model, 1);
            function marks(k) { S.update(scene, { k: k, x: 800, y: 450 }, 0); return gmNodes(scene).filter(function (n) { return n.style.indexOf('aggregate-') === 0; }); }
            var least = 25 / layout.repositories[0].r, lost = [], hidden = [], before = null;
            for (var k = least; k < 0.5; k *= 1.01) {
                S.set(scene, { step: -1 }); scene.dirty = true;
                var now = marks(k), ids = new Set(now.map(function (n) { return n.id; }));
                if (before) before.forEach(function (id) { if (!ids.has(id)) lost.push(id); });
                before = ids;
                if (k === least) var first = now;
            }
            var deleted = first.filter(function (n) { return n.style === 'aggregate-deleted'; });
            // Every deleted folder has a red mark within a few pixels.
            model.isFile.forEach(function (isFile, node) {
                if (!isFile || model.net[node] !== 3) return;
                var at = L.placeOf(layout, model.parent[node]);
                if (!deleted.some(function (n) { return Math.hypot(n.x - at.x, n.y - at.y) * least < 15; })) hidden.push(node);
            });
            """);

        Assert.True(scripts.Number("first.length") < 700);
        Assert.Empty(scripts.Get<int[]>("hidden"));
        // Coming nearer only adds marks, so nothing blinks.
        Assert.Empty(scripts.Get<int[]>("lost"));
    }

    [Fact]
    public void Setting_what_is_set_already_changes_nothing()
    {
        var scripts = new ActivityScripts().Run(Small + """
            var scene = gmScene(model, layout), view = gmView(layout), pending = new Map([[1, 2]]);
            function rebuilt(changes) { S.set(scene, changes); return S.update(scene, view, 0); }
            rebuilt({ selected: 1, matches: [2, 3], pending: pending });
            var same = [rebuilt({}), rebuilt({ selected: 1 }), rebuilt({ matches: [2, 3] }), rebuilt({ pending: new Map([[1, 2]]) }), rebuilt({ reducedDetail: false })];
            pending.set(1, 5);
            var changed = [rebuilt({ pending: pending }), rebuilt({ matches: [2, 4] }), rebuilt({ matches: [2] }), rebuilt({ selected: -1 }), rebuilt({ step: 1 })];
            """);

        Assert.All(scripts.Get<bool[]>("same"), Assert.False);
        Assert.All(scripts.Get<bool[]>("changed"), Assert.True);
    }

    [Fact]
    public void A_step_adds_up_only_the_folders_it_changes()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(6, 10, 9), model = gmModel(gmData('g', all)), layout = L.create(model, null), scene = gmScene(model, layout), read = 0;
            M.seek(model, 30); S.update(scene, gmView(layout), 0);
            layout.bubbles.forEach(function (b) { var each = b.files.forEach; b.files.forEach = function (f, t) { read++; return each.call(b.files, f, t); }; });
            function list(scene) { return JSON.stringify(gmNodes(scene)); }
            var different = [], steps = [31, 32, 33, 32, 31, 40, 39, 60, 59, 2, 3];
            var far = Object.assign(gmView(layout), { k: 0.3 });
            S.update(scene, far, 0); read = 0;
            M.seek(model, 31); S.update(scene, far, 0); var one = read;
            steps.forEach(function (s) { M.seek(model, s); S.update(scene, far, 0); var fresh = gmScene(model, layout); S.update(fresh, far, 0); if (list(fresh) !== list(scene)) different.push(s); });
            """);

        Assert.Equal(0, scripts.Number("one"));
        Assert.Empty(scripts.Get<int[]>("different"));
    }

    [Theory]
    [InlineData(@"a\u061Cb")]
    [InlineData(@"a\u00ADb")]
    [InlineData(@"a\u034Fb")]
    [InlineData(@"a\u115Fb")]
    [InlineData(@"a\u180Eb")]
    [InlineData(@"a\u200Bb")]
    [InlineData(@"a\u200Db")]
    [InlineData(@"a\u200Fb")]
    [InlineData(@"a\u2028b")]
    [InlineData(@"a\u202Eb")]
    [InlineData(@"a\u2066b")]
    [InlineData(@"a\u2800b")]
    [InlineData(@"a\u3164b")]
    [InlineData(@"a\uFE0Fb")]
    [InlineData(@"a\uFEFFb")]
    [InlineData(@"a\uFFA0b")]
    [InlineData(@"a\uFFF9b")]
    [InlineData(@"a\uD800b")]
    [InlineData(@"a\uDC00b")]
    [InlineData(@"a\uDB40\uDC41b")]
    [InlineData(@"a\u200B\u202E\u2066b")]
    public void A_character_nobody_can_see_is_shown_as_a_sign(string text)
    {
        Assert.Equal("a\uFFFDb", new ActivityScripts().Text($"S.displayText('{text}', 30)"));
    }

    [Fact]
    public void Marks_on_a_letter_cannot_pile_up_over_the_map()
    {
        var scripts = new ActivityScripts();

        Assert.Equal(3, scripts.Number(@"S.displayText('Z' + '\u0300\u0301\u0302\u0489'.repeat(200) + 'a', 30).length - 2"));
        // What languages and emoji need stays.
        Assert.True(scripts.Is(@"['Vie\u0323\u0302t.md', '\u05E9\u05B8\u05C1', '\uD83D\uDC69\u200D\uD83D\uDCBB.txt', '\u2764\uFE0F.md', '\u0645\u06CC\u200C\u062E'].every(function (t) { return S.displayText(t, 30) === t; })"));
    }

    [Theory]
    [InlineData("00A0")]
    [InlineData("2000")]
    [InlineData("2003")]
    [InlineData("200A")]
    [InlineData("202F")]
    [InlineData("205F")]
    [InlineData("3000")]
    public void An_unusual_space_is_not_shown_as_an_ordinary_one(string code)
    {
        Assert.Equal("a\u2423b c", new ActivityScripts().Text($@"S.displayText('a\u{code}b c', 30)"));
    }

    [Fact]
    public void An_ideographic_space_between_ideographs_is_an_ordinary_space()
    {
        var scripts = new ActivityScripts();

        Assert.Equal("\u8A2D\u8A08\u3000\u66F8.md", scripts.Text(@"S.displayText('\u8A2D\u8A08\u3000\u66F8.md', 30)"));
        Assert.Equal("\uD842\uDFB7\u3000\uD842\uDFB7", scripts.Text(@"S.displayText('\uD842\uDFB7\u3000\uD842\uDFB7', 30)")); // an ideograph of two halves
        // An emoji has two halves too, and is none.
        Assert.Equal("\uD83D\uDE00\u2423\u66F8", scripts.Text(@"S.displayText('\uD83D\uDE00\u3000\u66F8', 30)"));
        Assert.Equal("\u66F8\u2423\uD83D\uDE00", scripts.Text(@"S.displayText('\u66F8\u3000\uD83D\uDE00', 30)"));
        // Where nobody expects it, it is shown: next to other letters, at an end, and more than one of them.
        Assert.Equal("\u66F8\u2423.md", scripts.Text(@"S.displayText('\u66F8\u3000.md', 30)"));
        Assert.Equal("\u66F8\u2423", scripts.Text(@"S.displayText('\u66F8\u3000', 30)"));
        Assert.Equal("\u66F8\u2423\u2423\u66F8", scripts.Text(@"S.displayText('\u66F8\u3000\u3000\u66F8', 30)"));
    }

    [Fact]
    public void The_sums_are_right_after_more_changes_than_are_remembered_and_with_new_files_and_new_data()
    {
        var scripts = new ActivityScripts().Run("""
            function many(s, count) { return Array.from({ length: count }, function (_, i) { return (s === 0 ? 'A' : 'M') + ' src/Part' + i % 9 + '/f' + i + '.cs'; }); }
            var commits = [{ sha: '0', at: 0, files: many(0, 1500) }];
            for (var c = 1; c < 66; c++) commits.push({ sha: '' + c, at: c, files: many(c, 140 + c % 9) }); // few enough to be carried up one by one
            function made(g, count) { return gmModel(gmData(g, [{ id: 1, name: 'api', commits: commits.slice(0, count) }, { id: 2, name: 'web', commits: [{ sha: 'w', at: 200, files: ['D src/Part0/x'] }] }])); }
            var model = made('g', 62), layout = L.create(model, null), scene = gmScene(model, layout), different = [], logs = new Set(), partly = 0;
            function check(name) {
                var view = Object.assign(gmView(layout), { k: 0.35 }), fresh = gmScene(model, layout), log = model.changes;
                if (scene.summary && scene.summary.changes === log && scene.summary.read < log.node.length) partly++;
                logs.add(log);
                S.update(scene, view, 0); S.update(fresh, view, 0);
                ['totals', 'touched', 'events'].forEach(function (f) { if (JSON.stringify(Array.from(scene.summary[f])) !== JSON.stringify(Array.from(fresh.summary[f]))) different.push(name + ' ' + f); });
                if (JSON.stringify(gmNodes(fresh)) !== JSON.stringify(gmNodes(scene))) different.push(name);
            }
            for (var s = 0; s <= model.stepCount; s++) { M.seek(model, s); check('step ' + s); }
            [60, 5, 4, 5, 6, 7, 62].forEach(function (s) { M.seek(model, s); check('back ' + s); });
            var added = Array.from({ length: 40 }, function (_, i) { return 'src/Part1/new' + i; });
            L.keep(layout, 1, added); check('placed');
            // A new folder: that is a bubble which was not there.
            var count = layout.bubbles.length; L.keep(layout, 1, added.concat('src/Part1/Own/a', 'src/Part1/Own/b')); count = layout.bubbles.length - count; check('placed in it');
            M.seek(model, 2); check('after the new files');
            var next = made('h', 66); layout = L.update(layout, next); model = next; M.seek(model, 60); S.replace(scene, model, layout); check('new data');
            for (s = 61; s <= model.stepCount; s++) { M.seek(model, s); check('new ' + s); }
            """);

        Assert.Empty(scripts.Get<string[]>("different"));
        Assert.Equal(1, scripts.Number("count"));
        // The memory was full more than once, and some steps were only added up.
        Assert.True(scripts.Number("Array.from(logs).filter(function (l) { return l.node.length >= 4096; }).length") >= 2);
        Assert.True(scripts.Number("partly") >= 50);
    }

    // The reach: the map goes on at the left of the picture, below the panel of theatre mode.

    /// <summary>
    /// `both(k, left, state)`: the same view for a new scene that ends with the picture and for one with a reach of 300 pixels, with the middle of the map `left` pixels right of the edge.
    /// `namesOf` and `marksOf`: what is in the list, each as one text, with its place on the screen.
    /// </summary>
    private const string Reach = """
        var REACH = 300;
        function sceneOf(reach, state) { var scene = S.create(model, layout); S.resize(scene, 1600, 900, reach ? { left: reach } : undefined); S.set(scene, state || {}); return scene; }
        function namesOf(scene, view) {
            var l = scene.list.labels, result = [];
            for (var i = 0; i < l.count; i++) result.push({ id: l.id[i], style: l.style[i], x: l.x[i] * view.k + view.x, all: [l.id[i], l.text[i], l.x[i], l.y[i], l.offset[i], l.style[i], l.align[i]].join('|') });
            return result;
        }
        function marksOf(scene, view) { return gmNodes(scene).map(function (n) { return { x: n.x * view.k + view.x, y: n.y * view.k + view.y, r: n.r * view.k, node: n.node, under: n.under, style: n.style, all: JSON.stringify(n) }; }); }
        function textsOf(items) { return items.map(function (o) { return o.all; }); }
        function missing(all, among) { var known = new Set(textsOf(among)); return textsOf(all).filter(function (t) { return !known.has(t); }); }
        function isInPicture(o) { return o.x >= 0; }
        var bounds = L.boundsOf(layout), cx = (bounds.left + bounds.right) / 2, cy = (bounds.top + bounds.bottom) / 2;
        function viewAt(k, left) { return { k: k, x: left - cx * k, y: 450 - cy * k }; }
        function both(k, left, state) {
            var b = { view: viewAt(k, left), without: sceneOf(0, state), reaching: sceneOf(REACH, state) };
            S.update(b.without, b.view, 0); S.update(b.reaching, b.view, 0);
            return b;
        }
        """;

    private const string Twelve = "var model = gmModel(gmData('g', gmWorkspace(12, 24, 6), 120)), layout = L.create(model, null); M.seek(model, model.stepCount);";

    [Fact]
    public void Without_a_reach_or_with_one_of_nothing_every_list_is_the_same()
    {
        var scripts = new ActivityScripts().Run(Twelve + Reach + """
            var plain = S.create(model, layout), zero = S.create(model, layout), now = 0, wrong = 0, frames = 0, peeking = 0;
            function listOf(scene) { return JSON.stringify([scene.list, Array.from(scene.named), scene.shows.size, scene.returns === Infinity ? '' : scene.returns]); }
            function frame(k, left, ms) {
                now += ms; S.resize(plain, 1600, 900); S.resize(zero, 1600, 900, { left: 0 });
                var view = viewAt(k, left); S.update(plain, view, now); S.update(zero, view, now);
                frames++; if (listOf(plain) !== listOf(zero)) wrong++;
                peeking += namesOf(plain, view).filter(function (o) { return o.x < 0; }).length;
            }
            for (var i = 0; i < 12; i++) frame(0.3 * Math.pow(1.2, i), 800, 16);
            for (i = 0; i < 12; i++) frame(2.2, 700 - i * 60, 300);
            """);

        Assert.Equal(24, scripts.Number("frames"));
        Assert.Equal(0, scripts.Number("wrong"));
        // A name whose anchor is a little outside and that is still partly in the picture is there, in its turn.
        Assert.True(scripts.Number("peeking") > 0);
    }

    [Theory]
    [InlineData(0.8, 100)]
    [InlineData(1.6, 400)]
    [InlineData(3, 100)]
    public void With_a_reach_the_marks_go_on_below_the_panel_and_those_of_the_picture_stay(double k, int left)
    {
        // What a wider picture shows, whose left edge is that of the reach.
        var scripts = new ActivityScripts().Run(Twelve + Reach + FormattableString.Invariant($"var b = both({k}, {left}, {{ selected: 0, showAllDependencies: true, matches: [model.repoCount + 3] }});") + """
            var wide = S.create(model, layout), view = { k: b.view.k, x: b.view.x + REACH, y: b.view.y };
            S.resize(wide, 1600 + REACH, 900); S.set(wide, { selected: 0, showAllDependencies: true, matches: [model.repoCount + 3] }); S.update(wide, view, 0);
            function isBelow(o) { return o.x + o.r > -REACH && o.x - o.r < 0; }
            var below = marksOf(b.reaching, b.view).filter(isBelow), expected = marksOf(wide, view).map(function (o) { o.x -= REACH; return o; }).filter(isBelow);
            var edges = b.reaching.list.edges.count - b.without.list.edges.count, curves = b.reaching.list.curves.count - b.without.list.curves.count;
            """);

        Assert.Empty(scripts.Get<string[]>("missing(marksOf(b.without, b.view), marksOf(b.reaching, b.view))"));
        Assert.Empty(scripts.Get<string[]>("missing(expected, below)"));
        Assert.True(scripts.Number("below.length") > 10);
        Assert.True(scripts.Number("missing(below, marksOf(b.without, b.view)).length") > 0);
        Assert.True(scripts.Is("edges >= 0 && curves >= 0 && edges + curves > 0"));
    }

    [Fact]
    public void The_list_is_built_again_when_the_end_of_the_reach_passes_what_was_built()
    {
        var scripts = new ActivityScripts().Run(Twelve + Reach + """
            var scene = sceneOf(REACH), start = viewAt(2, 400), now = 1000; S.update(scene, start, now); now += 1000; S.update(scene, start, now);
            function builds(way) { S.update(scene, start, now += 1000); return S.update(scene, { k: 2, x: start.x + way, y: start.y }, now += 1000); }
            // 288 pixels were built beyond the reach, and 288 are what the view can move.
            var told = [builds(280), builds(296)];
            // Another reach is another list. The same one in a new object is not.
            S.update(scene, start, now += 1000);
            S.resize(scene, 1600, 900, { left: REACH }); told.push(S.update(scene, start, now += 1000));
            S.resize(scene, 1600, 900, { left: 340 }); told.push(S.update(scene, start, now += 1000), scene.built.left * 2 + start.x);
            S.resize(scene, 1600, 900); told.push(S.update(scene, start, now += 1000), scene.built.left * 2 + start.x);
            """);

        Assert.Equal([false, true, false, true], scripts.Get<bool[]>("told.slice(0, 4)"));
        Assert.Equal(-340 - 288, scripts.Number("told[4]"), 6);
        Assert.True(scripts.Is("told[5]"));
        Assert.Equal(-288, scripts.Number("told[6]"), 6);
    }

    [Theory]
    [InlineData(-350, true)] // the picture leaves some dots for the reach, and not enough for all of it
    [InlineData(100, false)] // it needs more than there are
    public void The_dots_of_the_picture_do_not_change_when_the_reach_has_files_too(int left, bool hasRest)
    {
        // 7 repositories with 6 folders of 250 files: 6000 dots are enough for 24 folders.
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', Array.from({ length: 7 }, function (_, r) { return { id: r + 1, name: 'repository-' + r, commits: [{ sha: 's' + r, at: r + 1, files: Array.from({ length: 1500 }, function (_, i) { return 'A part-' + (i % 6) + '/file-' + i + '.cs'; }) }] }; })));
            var layout = L.create(model, null); M.seek(model, model.stepCount);
            """ + Reach + FormattableString.Invariant($"var b = both(0.5, {left});") + """
            // The picture is built with 288 pixels more on this side.
            function isOnlyInReach(o) { return (o.x + o.reach) * b.view.k + b.view.x < -288; }
            function shown(scene, isReach) { return Array.from(scene.shows).filter(function (o) { return o.files.length > 0 && isOnlyInReach(o) === isReach; }).map(function (o) { return o.id; }).sort(function (a, b) { return a - b; }); }
            var inReach = layout.bubbles.filter(function (o) { return o.files.length > 0 && isOnlyInReach(o) && (o.x + o.reach) * b.view.k + b.view.x >= -288 - REACH; }).length, picture = shown(b.reaching, false).length, reach = shown(b.reaching, true).length;
            """);

        Assert.Equal(scripts.Get<int[]>("shown(b.without, false)"), scripts.Get<int[]>("shown(b.reaching, false)"));
        Assert.Equal(24, scripts.Number("picture + reach"));
        Assert.True(scripts.Number("inReach") > scripts.Number("reach"));
        Assert.Equal(hasRest, scripts.Number("reach") > 0);
    }

    [Fact]
    public void A_name_keeps_its_place_while_it_goes_below_the_panel()
    {
        var scripts = new ActivityScripts().Run(Twelve + Reach + """
            function slide(reach) {
                var scene = sceneOf(reach), k = 3, from = viewAt(k, 400), now = 1000; S.update(scene, from, now); S.update(scene, from, now += 1000);
                var first = namesOf(scene, from).filter(function (o) { return o.x >= 0 && o.x < 500; }), places = new Map(first.map(function (o) { return [o.id, scene.named.get(o.id)]; })), lost = new Set(), moved = new Set();
                for (var d = 0; d <= 800; d += 20) {
                    S.update(scene, { k: k, x: from.x - d, y: from.y }, now += 16);
                    first.forEach(function (o) { if (o.x - d <= -REACH) return; if (!scene.named.has(o.id)) lost.add(o.id); else if (scene.named.get(o.id) !== places.get(o.id)) moved.add(o.id); });
                }
                // With a new list what is further left than the reach has no name any more.
                scene.dirty = true; var end = { k: k, x: from.x - 800, y: from.y }; S.update(scene, end, now += 16);
                return { count: first.length, repositories: first.filter(function (o) { return o.id >= 0 && o.id < 12; }).length, lost: lost.size, moved: moved.size, beyond: namesOf(scene, end).filter(function (o) { return o.x < -reach - 250; }).length };
            }
            var reaching = slide(REACH), without = slide(0);
            """);

        Assert.InRange(scripts.Number("reaching.count"), 10, 220);
        Assert.True(scripts.Number("reaching.repositories") > 0);
        Assert.Equal([0, 0, 0], scripts.Get<int[]>("[reaching.lost, reaching.moved, reaching.beyond]"));
        Assert.True(scripts.Number("without.lost") > 0);
    }

    [Fact]
    public void Names_below_the_panel_go_around_the_marks_there()
    {
        var scripts = new ActivityScripts().Run(Twelve + Reach + """
            var across = [], names = 0;
            [0.8, 1.6, 3].forEach(function (k) {
                var b = both(k, 100), marks = marksOf(b.reaching, b.view).filter(function (m) { return !m.under && m.r > 2; }), l = b.reaching.list.labels;
                for (var i = 0; i < l.count; i++) {
                    // Only the middle of the text, which is surely covered whatever the font is.
                    var x = l.x[i] * k + b.view.x, y = l.y[i] * k + b.view.y + l.offset[i] + 7, half = l.text[i].length * 2;
                    if (l.align[i] !== 0 || x + half > -110 || x - half < -REACH) continue;
                    names++;
                    marks.forEach(function (m) { if (m.x > x - half && m.x < x + half && Math.abs(m.y - y) < 4) across.push(k + ' ' + l.text[i]); });
                }
            });
            """);

        Assert.Empty(scripts.Get<string[]>("across"));
        Assert.True(scripts.Number("names") > 10);
    }

    [Theory]
    [InlineData(0.8, 100)]
    [InlineData(1.6, 400)]
    [InlineData(3, 400)]
    public void The_names_of_the_picture_come_before_those_below_the_panel(double k, int left)
    {
        var scripts = new ActivityScripts().Run(Twelve + Reach + FormattableString.Invariant($"var b = both({k}, {left});") + """
            // A repository can have its circle on both sides (see below), so the order is that of the files and folders.
            var names = namesOf(b.reaching, b.view), order = names.filter(function (o) { return o.id < 0 || o.id >= model.repoCount; }).map(isInPicture);
            """);

        // Nothing in the picture went for a name below the panel, and those follow all the others.
        Assert.Empty(scripts.Get<string[]>("missing(namesOf(b.without, b.view).filter(isInPicture), names)"));
        Assert.True(scripts.Is("order.lastIndexOf(true) < order.indexOf(false)"));
        Assert.True(scripts.Number("names.filter(function (o) { return o.x < -100; }).length") > 0);
        Assert.InRange(scripts.Number("names.length"), 1, 220);
    }

    [Fact]
    public void When_the_picture_needs_all_the_names_there_is_none_below_the_panel()
    {
        // With reduced detail there are 110. With the selection of a file, and with one that was found, in the reach too: also these wait.
        var scripts = new ActivityScripts().Run(Twelve + Reach + """
            var k = 0.8, view = viewAt(k, 700), found = Array.from({ length: model.nodeCount }, function (_, n) { return n; }).filter(function (n) { var x = layout.x[n] * k + view.x, y = layout.y[n] * k + view.y; return model.isFile[n] && model.net[n] > 0 && x < -50 && x > -REACH + 50 && y > 50 && y < 850; }).slice(0, 5);
            var full = both(k, 700, { reducedDetail: true }), more = both(k, 700, { reducedDetail: true, matches: found, selected: found[0] }), room = both(k, 700, { matches: found, selected: found[0] });
            function below(b) { return namesOf(b.reaching, b.view).filter(function (o) { return o.x < 0; }); }
            function inPicture(b) { return namesOf(b.reaching, b.view).filter(isInPicture).length; }
            """);

        Assert.Equal(5, scripts.Number("found.length"));
        Assert.Equal([110, 0], scripts.Get<int[]>("[inPicture(full), below(full).length]"));
        Assert.Equal([110, 0], scripts.Get<int[]>("[inPicture(more), below(more).length]"));
        Assert.Empty(scripts.Get<string[]>("missing(namesOf(full.without, full.view).filter(isInPicture), namesOf(full.reaching, full.view))"));
        // Where there is room they have their names, the selected one in its style.
        Assert.True(scripts.Is("below(room).some(function (o) { return o.id === found[0] && o.style === S.LABEL_STYLES.indexOf('selected'); })"));
        Assert.True(scripts.Is("below(room).some(function (o) { return found.indexOf(o.id) > 0 && o.style === S.LABEL_STYLES.indexOf('highlighted'); })"));
    }

    [Fact]
    public void A_repository_that_is_partly_in_the_picture_has_its_name_there_and_what_has_none_is_the_same()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(60, 3, 6).map(function (r) { return Object.assign(r, { name: 'a-rather-long-repository-name-' + r.id }); }), model = gmModel(gmData('g', all)), layout = L.create(model, null); M.seek(model, model.stepCount);
            """ + Reach + """
            var wrong = [], unnamed = 0, straddling = 0;
            [0.15, 0.25, 0.4, 0.8, 1.6].forEach(function (k) { [0, 150, 500].forEach(function (left) {
                var b = both(k, left), names = new Map(namesOf(b.reaching, b.view).map(function (o) { return [o.id, o]; }));
                if (JSON.stringify(b.without.list.unnamed) !== JSON.stringify(b.reaching.list.unnamed)) wrong.push(k + ' ' + left + ' unnamed');
                unnamed += b.reaching.list.unnamed.length;
                namesOf(b.without, b.view).forEach(function (o) {
                    if (o.id < 0 || o.id >= 60) return;
                    var area = layout.repositories[o.id]; if ((area.x + area.cx) * k + b.view.x < 0) straddling++;
                    if (!names.has(o.id) || names.get(o.id).all !== o.all) wrong.push(k + ' ' + left + ' ' + o.all);
                });
            }); });
            """);

        Assert.Empty(scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Number("unnamed") > 10);
        Assert.True(scripts.Number("straddling") > 0);
    }

    [Theory]
    [InlineData(0.25, -300, 0.6)]
    [InlineData(0.35, -300, 0.5)]
    [InlineData(0.3, -500, 0.6)]
    public void A_name_that_went_below_the_panel_comes_back_when_the_view_rests(double k, int left, double zoom)
    {
        // Circles come nearer to each other while the view zooms out, and some lose their names. After that nothing but the time can bring them back.
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', gmWorkspace(60, 3, 6).map(function (r) { return Object.assign(r, { name: 'a-rather-long-repository-name-' + r.id }); }))), layout = L.create(model, null); M.seek(model, model.stepCount);
            """ + Reach + FormattableString.Invariant($"var k = {k}, left = {left}, zoom = {zoom};") + """
            var scene = sceneOf(REACH), view = viewAt(k, left), now = 1000; S.update(scene, view, now); S.update(scene, view, now += 1000);
            function names() { return namesOf(scene, view).filter(function (o) { return o.id >= 0 && o.id < 60; }).map(function (o) { return o.id; }).sort(function (a, b) { return a - b; }); }
            for (var i = 1; i <= 30; i++) { view = viewAt(k * Math.pow(zoom, i / 30), left); S.update(scene, view, now += 16); }
            for (i = 0; i < 100; i++) S.update(scene, view, now += 16);
            var rested = names(); scene.dirty = true; S.update(scene, view, now += 16);
            """);

        Assert.Equal(scripts.Get<int[]>("names()"), scripts.Get<int[]>("rested"));
        Assert.True(scripts.Number("rested.length") > 2);
        Assert.False(scripts.Is("S.isAnimating(scene, now)"));
    }

    [Fact]
    public void Pulses_and_the_name_of_the_selected_file_keep_to_the_picture()
    {
        var scripts = new ActivityScripts().Run(Twelve + Chosen + Reach + """
            var k = 3, node = model.name.indexOf('File0-0-1.cs'), told = [], names = [];
            [-150, 6].forEach(function (x) {
                var scene = sceneOf(REACH, { selected: node }), view = { k: k, x: x - layout.x[node] * k, y: 450 - layout.y[node] * k };
                S.update(scene, view, 0); S.touch(scene, [node], 1000); S.update(scene, view, 1100);
                told.push(scene.list.pulses.count > 0); names.push(nameOf(scene, view, node));
            });
            """);

        Assert.Equal([false, true], scripts.Get<bool[]>("told"));
        // Below the panel its name is where any name is. In the picture all of it is there.
        Assert.True(scripts.Is("names[0] !== null && names[0].x < 0 && !names[0].isIn"));
        Assert.True(scripts.Is("names[1] !== null && names[1].isIn && names[1].style === 'selected'"));
    }
}
