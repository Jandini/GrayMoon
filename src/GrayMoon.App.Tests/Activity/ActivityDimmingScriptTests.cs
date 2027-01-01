namespace GrayMoon.App.Tests.Activity;

/// <summary>While the camera follows, what the shown commit did not touch steps back: <c>activity-scene.js</c> says what and when, <c>activity-host.js</c> for which commits.</summary>
public sealed class ActivityDimmingScriptTests
{
    internal const string Map = """
        // Three repositories, web depends on api. Step 0: a1, 1: w1, 2: a2, 3: l1.
        function gmMap() { return gmModel(gmData('g', [
            { id: 1, name: 'api', commits: [{ sha: 'a1', at: 10, files: ['A src/core/one.cs', 'A src/core/two.cs', 'A docs/read.md', 'A docs/more.md'] }, { sha: 'a2', at: 30, files: ['M src/core/one.cs', 'R docs/read.md > docs/new.md'] }] },
            { id: 2, name: 'web', dependsOn: [1], commits: [{ sha: 'w1', at: 20, files: ['A pages/a.ts', 'A pages/b.ts', 'A app/c.ts'] }] },
            { id: 3, name: 'lib', commits: [{ sha: 'l1', at: 40, files: [] }] }])); }
        var model = gmMap(), layout, scene, view, now = 1000;
        M.seek(model, model.stepCount);
        layout = L.create(model); scene = gmScene(model, layout); view = gmView(layout, null, 2.2);
        S.resize(scene, 4000, 3000);
        function at(id, path) { return M.nodeAt(model, id, path); }
        function show(state, ms) { S.set(scene, state); now += ms || 0; return S.update(scene, view, now); }
        /** The levels of the marks of a node: circle, dot. */
        function levels(id, path) { var n = scene.list.nodes, found = []; for (var i = 0; i < n.count; i++) if (n.node[i] === at(id, path)) found.push(n.level[i]); return found.join(''); }
        function all() { return [[1, ''], [1, 'src/core'], [1, 'src/core/one.cs'], [1, 'src/core/two.cs'], [1, 'docs/new.md'], [1, 'docs/read.md'], [1, 'docs/more.md'], [2, ''], [2, 'pages'], [2, 'pages/a.ts'], [3, '']].map(function (p) { return levels(p[0], p[1]); }).join(' '); }
        /** How far something is from its own strength on the screen, by its label or mark. */
        function strength(id, path) { var n = scene.list.nodes, f = scene.list.fade; for (var i = n.under; i < n.count; i++) if (n.node[i] === at(id, path)) return n.was[i] + (n.level[i] - n.was[i]) * f; }
        function named(text) { var l = scene.list.labels, i = l.text.indexOf(text); return i < 0 ? 'none' : String(l.level[i]); }
        """;

    private static ActivityScripts Scripts() => PlaybackScripts.Create().Run(Map);

    [Fact]
    public void What_the_shown_commit_touched_stands_out_with_the_way_to_it()
    {
        var scripts = Scripts();
        scripts.Run("show({}); var none = all(); show({ lit: [2, 3] });");
        Assert.True(scripts.Is("/^[0 ]+$/.test(none)"));
        // api is lit with its circle, the folder and the file; the others of api step back a little, and web and lib as a whole.
        Assert.Equal("00 00 0 1 0 0 1 22 22 2 22", scripts.Text("all()"));
        Assert.Equal("0 2", scripts.Text("[named('api'), named('web')].join(' ')"));
        Assert.Equal("0 1 2", scripts.Text("[named('one.cs'), named('two.cs'), named('a.ts')].join(' ')"));

        // Steps that are shown together stand out together. A commit without files has its repository.
        scripts.Run("show({ lit: [1, 4] });");
        Assert.Equal("00 00 0 1 0 0 1 00 00 0 00", scripts.Text("all()"));
        scripts.Run("show({ lit: [] });");
        Assert.True(scripts.Is("all() === none"));
    }

    [Fact]
    public void What_a_person_looks_at_does_not_step_back()
    {
        var scripts = Scripts().Run("show({ lit: [3, 4], selected: at(1, 'src/core/two.cs') });");
        Assert.Equal("00 00 2 0 2 2 2 00 22 2 00", scripts.Text("all()")); // web: a dependency leads from it to the repository of the selection
        // A repository or a folder with everything in it.
        scripts.Run("show({ selected: at(1, '') });");
        Assert.Equal("00 00 0 0 0 0 0 00 22 2 00", scripts.Text("all()"));
        scripts.Run("show({ selected: -1, matches: [at(1, 'docs/more.md'), at(2, 'pages/a.ts')] });");
        Assert.Equal("00 22 2 2 2 2 0 00 00 0 00", scripts.Text("all()"));
        scripts.Run("show({ matches: [], hovered: at(2, 'pages/a.ts') });");
        Assert.Equal("22 22 2 2 2 2 2 22 22 0 00", scripts.Text("all()"));
    }

    [Fact]
    public void A_dependency_that_is_strong_stays_so()
    {
        var scripts = Scripts().Run("show({ lit: [2, 3], step: 2 });");
        Assert.Equal("[[0.8,0]]", scripts.Text("JSON.stringify(Array.from({ length: scene.list.curves.count }, function (_, i) { var c = scene.list.curves; return S.EDGE_STYLES[c.style[i]] === 'dependency-shown' ? [Math.round(c.alpha[i] * 100) / 100, c.level[i]] : null; }).filter(Boolean))"));
    }

    [Fact]
    public void The_sum_of_many_files_is_as_bright_as_the_brightest_of_them()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var files = Array.from({ length: 900 }, function (_, i) { return 'A big/f' + i + '.cs'; });
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: files }, { sha: 'a2', at: 2, files: ['M big/f7.cs'] }] }])); M.seek(model, 2);
            var layout = L.create(model), scene = gmScene(model, layout), view = gmView(layout, null, 0.2);
            S.set(scene, { lit: [1, 2] }); S.update(scene, view, 0);
            var n = scene.list.nodes, bright = 0, dim = 0;
            for (var i = n.under; i < n.count; i++) if (S.NODE_STYLES[n.style[i]].indexOf('aggregate') === 0) { if (n.level[i] === 0) bright++; else dim++; }
            """);
        Assert.Equal(1, scripts.Number("bright"));
        Assert.True(scripts.Is("dim > 10"));
    }

    [Fact]
    public void The_change_is_soft_and_goes_on_from_what_is_on_the_screen()
    {
        var scripts = Scripts().Run("""
            show({ lit: [2, 3] }); show({}, 1000);
            var log = [strength(2, 'pages/a.ts')], builds = 0;
            show({ lit: [1, 2] }); log.push(strength(2, 'pages/a.ts'));
            for (var i = 0; i < 5; i++) { if (show({}, 20)) builds++; log.push(strength(2, 'pages/a.ts')); }
            var animates = S.isAnimating(scene, now);
            // Back before it is over.
            show({ lit: [2, 3] }); var back = strength(2, 'pages/a.ts');
            show({}, 200); var end = strength(2, 'pages/a.ts') + ' ' + scene.list.fade + ' ' + S.isAnimating(scene, now + 5000);
            """);
        Assert.True(scripts.Is("log[0] === 2 && log[1] === 2 && log.slice(2).every(function (v, i) { return v < log[i + 1]; }) && Math.abs(log[6] - 1) < 0.01"), scripts.Text("log.join()"));
        Assert.Equal(0, scripts.Number("builds")); // the list stays the same while it fades
        Assert.True(scripts.Is("animates && Math.abs(back - log[6]) < 0.01"), scripts.Text("String(back)"));
        Assert.Equal("2 1 false", scripts.Text("end"));
    }

    [Fact]
    public void With_reduced_motion_it_is_at_once()
    {
        var scripts = Scripts().Run("show({ lit: [2, 3], reducedMotion: true }); show({}, 1000); show({ lit: [1, 2] });");
        Assert.Equal("0 1", scripts.Text("strength(2, 'pages/a.ts') + ' ' + scene.list.fade"));
    }

    [Fact]
    public void Newer_data_goes_on_with_what_was_lit()
    {
        var scripts = Scripts().Run("""
            show({ lit: [2, 3] }); show({}, 1000);
            var next = gmMap(); M.seek(next, next.stepCount); model = next; layout = L.update(layout, next);
            S.replace(scene, model, layout, { lit: [2, 3] });
            show({ lit: [1, 2] });
            """);
        Assert.Equal("2 0", scripts.Text("strength(2, 'pages/a.ts') + ' ' + scene.list.fade"));
    }

    // The clean look: at Now, and proven to have nothing that is not committed.

    /// <summary>How much of its own color each mark of <c>all()</c> has, by the strengths of the marks.</summary>
    private const string Light = """
        function lightOf(level) { var s = S.STRENGTHS, i = Math.min(2, Math.floor(level)); return Math.round((s[i] + (s[i + 1] - s[i]) * (level - i)) * 1000) / 1000; }
        function lightAt(id, path) { var n = scene.list.nodes, found = []; for (var i = 0; i < n.count; i++) if (n.node[i] === at(id, path)) found.push(lightOf(n.level[i])); return Array.from(new Set(found)).join('/'); }
        function lights() { return [[1, ''], [1, 'src/core'], [1, 'src/core/one.cs'], [1, 'docs/new.md'], [2, ''], [2, 'pages'], [2, 'pages/a.ts'], [3, '']].map(function (p) { return lightAt(p[0], p[1]); }).join(' '); }
        """;

    [Fact]
    public void Without_anything_uncommitted_the_whole_map_has_less_light()
    {
        var scripts = Scripts().Run(Light + "show({ live: new Set(), isClean: true, showAllDependencies: true });");
        Assert.Equal("0.7 0.4 0.4 0.4 0.7 0.4 0.4 0.7", scripts.Text("lights()"));
        Assert.Equal("0.7 0.4", scripts.Text("S.CLEAN.repository + ' ' + S.CLEAN.rest")); // the one place of the two values
        Assert.True(scripts.Is("(function (c) { return c.count > 0 && Array.from(c.level.subarray(0, c.count)).every(function (l) { return lightOf(l) === 0.4; }); })(scene.list.curves)"));
        scripts.Run("show({ live: null, isClean: false }, 1000);");
        Assert.Equal("1 1 1 1 1 1 1 1", scripts.Text("lights()"));
    }

    /// <summary>The colors are those of the net state: only the strength is another one.</summary>
    [Fact]
    public void The_clean_look_changes_no_color()
    {
        var scripts = Scripts().Run("function styles() { var n = scene.list.nodes; return Array.from(n.style.subarray(0, n.count)).join(); } show({}); var before = styles(); show({ live: new Set(), isClean: true }, 1000);");
        Assert.True(scripts.Is("styles() === before"));
    }

    [Theory]
    [InlineData("selected: at(1, 'docs/new.md')", "1 0.4 0.4 1 1 0.4 0.4 0.7")] // and the circles of its dependencies, as always
    [InlineData("matches: [at(2, 'pages/a.ts')]", "0.7 0.4 0.4 0.4 0.7 0.7 1 0.7")]
    [InlineData("hovered: at(2, 'pages/a.ts')", "0.7 0.4 0.4 0.4 0.7 0.4 1 0.7")]
    [InlineData("hovered: at(3, '')", "0.7 0.4 0.4 0.4 0.7 0.4 0.4 1")]
    [InlineData("live: new Set([at(1, 'src/core/one.cs')]), fresh: new Set([at(1, 'src/core/one.cs')])", "0.7 0.7 1 0.4 0.7 0.4 0.4 0.7")]
    public void In_the_clean_look_what_a_person_looks_at_and_what_is_fresh_has_its_full_light(string state, string expected)
    {
        var scripts = Scripts().Run(Light + $"show(Object.assign({{ live: new Set(), isClean: true }}, {{ {state} }}));");
        Assert.Equal(expected, scripts.Text("lights()"));
    }

    [Fact]
    public void Names_can_be_read_in_the_clean_look()
    {
        var scripts = Scripts().Run("show({ live: new Set(), isClean: true });");
        // At the third strength of a name that of a repository has a contrast of 4.5 to 1 (ActivityRendererScriptTests).
        Assert.Equal("1 1 2 2", scripts.Text("['api', 'web', 'one.cs', 'a.ts'].map(named).join(' ')"));
        // A small one is quiet already and does not step back.
        Assert.Equal("0", scripts.Text("[0.5, 0.2, 0.1, 0.05, 0.02].map(function (zoom) { view = gmView(layout, null, zoom); show({}, 1000); var l = scene.list.labels; for (var i = 0; i < l.count; i++) if (l.style[i] === 1 && l.id[i] >= 0 && l.id[i] < 3) return String(l.level[i]); return ''; }).filter(function (found, i, all) { return found !== '' && all.indexOf(found) === i; }).join()"));
    }

    /// <summary>From the full light to less, and never below it on the way: the strengths between are lower and lower.</summary>
    [Theory]
    [InlineData("{ live: new Set(), isClean: true }", "{}", 600)]
    [InlineData("{ live: null, isClean: false }", "{ live: new Set(), isClean: true }", 300)]
    [InlineData("{ live: new Set([at(2, 'pages/b.ts')]), isClean: false }", "{ live: new Set(), isClean: true }", 600)] // the first uncommitted file
    public void The_clean_look_comes_and_goes_in_the_time_of_live(string to, string from, int duration)
    {
        var scripts = Scripts().Run(Light + $$"""
            show({{from}}); show({}, 2000); show({{to}});
            var seen = [lightOf(strength(1, 'docs/more.md'))], start = now;
            while (S.isAnimating(scene, now) && now < start + 5000) { show({}, 20); seen.push(lightOf(strength(1, 'docs/more.md'))); }
            var took = now - start, sign = Math.sign(seen[seen.length - 1] - seen[0]);
            """);
        Assert.Equal(duration, scripts.Number("took"));
        Assert.True(scripts.Is("sign !== 0 && seen.every(function (v, i) { return i === 0 || (v - seen[i - 1]) * sign >= 0; })"), scripts.Text("seen.join()"));
    }

    private const string Glow = """
        /** The level that a name has on the screen at this moment; `style`: 1 for a small one of a repository. */
        function glow(text, style) { var l = scene.list.labels, f = scene.list.fade; for (var i = 0; i < l.count; i++) if (l.text[i] === text && (style === undefined || l.style[i] === style)) return l.was[i] + (l.level[i] - l.was[i]) * f; return null; }
        /** Shows one state after the other, each for its time, and returns the largest step of the name between two pictures. */
        function largestStep(states, ms, text, style) {
            var largest = 0, last = glow(text, style);
            states.forEach(function (state) { for (var t = 0; t <= ms; t += 20) { show(t === 0 ? state : {}, t === 0 ? 0 : 20); var is = glow(text, style); if (is === null || last === null) throw new Error('no name'); largest = Math.max(largest, Math.abs(is - last)); last = is; } });
            return largest;
        }
        var clean = { live: new Set(), isClean: true, fresh: new Set() }, off = { live: null, isClean: false, fresh: new Set() }, work = { live: new Set([at(2, 'pages/b.ts')]), isClean: false, fresh: new Set() };
        """;

    /// <summary>In the middle of a fade another one begins: a name goes on from what is on the screen, and not from what its dot has.</summary>
    [Theory]
    [InlineData("clean", "[work, clean, work, clean]", "a.ts")]
    [InlineData("off", "[clean, off, clean, off]", "a.ts")]
    [InlineData("work", "[clean, off, clean]", "web")]
    public void A_name_does_not_jump_when_the_look_changes_in_the_middle_of_a_fade(string from, string states, string name)
    {
        var scripts = Scripts().Run(Glow + $"show({from}); show({{}}, 2000); var step = largestStep({states}, 200, '{name}');");
        Assert.InRange(scripts.Number("step"), 0.001, 0.25); // in 20 ms of 300 or more, over at most three levels
    }

    /// <summary>A small name of a repository has its whole strength before, during and after the clean look.</summary>
    [Fact]
    public void A_small_name_of_a_repository_does_not_flicker()
    {
        var scripts = Scripts().Run(Glow + """
            function zoomTo(k) { view = gmView(layout, null, k); show({}, 2000); return glow('web', 1) !== null; }
            var isFound = [0.5, 0.2, 0.1, 0.05].some(zoomTo), step = isFound ? largestStep([clean, off, clean, work, off], 200, 'web', 1) : -1;
            """);
        Assert.Equal(0, scripts.Number("step"));
        // Beside a commit in the usual light it is another repository as always.
        Assert.Equal("2", scripts.Text("show({ live: null, isClean: false, lit: [0, 1] }, 0), show({}, 2000), String(glow('web', 1))"));
    }

    /// <summary>The look belongs to the data that it was shown with. New data has it only when the host says so.</summary>
    [Fact]
    public void Newer_data_does_not_keep_the_clean_look_by_itself()
    {
        var scripts = Scripts().Run("show({ live: new Set(), isClean: true }); S.replace(scene, model, layout, {}); show({});");
        Assert.Equal("0 0 0 false", scripts.Text("Array.from(scene.levels.sums).join(' ') + ' ' + scene.state.isClean"));
    }

    /// <summary>A circle that is the way to a match has the strength of the untouched circles. Its one mark for all files is bright for the match and not dark for that.</summary>
    [Theory]
    [InlineData("matches: [at(2, 'pages/a.ts')]", "2.5 1 2.5")]
    [InlineData("hovered: at(3, '')", "2.5 2.5 0")]
    [InlineData("selected: at(1, 'docs/new.md')", "0 0 2.5")] // web depends on api
    [InlineData("lit: [2, 3]", "0 2.5 2.5")]
    [InlineData("live: null, isClean: false, isAlone: true, lit: [3, 4]", "3 3 1")] // a commit without files, in "This commit"
    public void The_mark_of_a_small_repository_knows_whether_something_in_it_stands_out(string state, string expected)
    {
        var scripts = Scripts().Run($"show(Object.assign({{ live: new Set(), isClean: true }}, {{ {state} }}));");
        Assert.Equal(expected, scripts.Text("Array.from(scene.levels.sums).join(' ')"));
    }

    /// <summary>The look of work that is going on is for that alone. A match and a selection in a folder that is drawn as one mark are bright, and nothing more.</summary>
    [Theory]
    [InlineData("matches: [PICKED]", false)]
    [InlineData("selected: PICKED", false)]
    [InlineData("live: new Set([PICKED]), fresh: new Set([PICKED])", true)]
    [InlineData("freshSteps: [1]", true)]
    public void In_the_clean_look_only_work_looks_like_work(string state, bool isWork)
    {
        var scripts = Scripts().Run("""
            var zooms = [2.2, 1, 0.5, 0.2, 0.1, 0.05, 0.02], found = new Set(), bright = 0;
            function look(node, state) {
                zooms.forEach(function (k) {
                    view = gmView(layout, null, k); show(Object.assign({ live: new Set(), isClean: true }, state(node)), 2000);
                    var n = scene.list.nodes;
                    for (var i = n.under; i < n.count; i++) { var style = S.NODE_STYLES[n.style[i]]; if (style.indexOf('aggregate') !== 0 || n.level[i] !== 0) continue; bright++; found.add(style.indexOf('live') >= 0 ? 'live' : 'plain'); }
                });
            }
            """).Run($"look(at(2, 'pages/a.ts'), function (PICKED) {{ return {{ {state} }}; }});")
            .Run("""
            model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: Array.from({ length: 900 }, function (_, i) { return 'A big/f' + i + '.cs'; }) }, { sha: 'a2', at: 2, files: ['M big/f7.cs'] }] }])); M.seek(model, 2);
            layout = L.create(model); scene = gmScene(model, layout); S.resize(scene, 4000, 3000); zooms = [1, 0.5, 0.2, 0.05];
            """).Run($"look(at(1, 'big/f7.cs'), function (PICKED) {{ return {{ {state} }}; }});");
        Assert.True(scripts.Is("bright > 3"), scripts.Text("String(bright)"));
        Assert.Equal(isWork, scripts.Is("found.has('live')"));
    }

    /// <summary>The two values of the look can be any between the strengths of the levels. One that is not is no strength that a mark can have.</summary>
    [Fact]
    public void The_strengths_of_the_clean_look_are_ones_that_a_level_has()
    {
        var scripts = Scripts().Run("var least = S.STRENGTHS[S.STRENGTHS.length - 1];");
        Assert.True(scripts.Is("[S.CLEAN.repository, S.CLEAN.rest].every(function (s) { return s >= least && s <= 1; }) && S.STRENGTHS[0] === 1"));
        Assert.Equal("0 1 2.5 3", scripts.Text("[1, 0.7, 0.4, 0.25].map(S.levelOf).join(' ')"));
    }

    [Fact]
    public void With_reduced_motion_the_clean_look_is_there_at_once()
    {
        var scripts = Scripts().Run(Light + "show({ reducedMotion: true }); show({ live: new Set(), isClean: true });");
        Assert.True(scripts.Is("scene.list.fade === 1 && lightOf(strength(1, 'docs/more.md')) === 0.4"));
    }

    // The host.

    /// <summary>Three repositories with six commits each, at the end and following.</summary>
    private static HostScripts Host()
    {
        var host = new HostScripts().Run("""
            function count(level) { var n = drawing.list.nodes, c = 0; for (var i = 0; i < n.count; i++) if (n.level[i] === level) c++; return c; }
            function dims() { return count(1) + count(2) > 0; }
            """).Open().Run("host.setSpeed(2); host.goLive(); host.goLive(); host.setFollowing(true);").Go(6000);
        Assert.Equal(0, host.Number("world.frames.size"));
        return host;
    }

    [Fact]
    public void Only_while_the_camera_follows_and_only_with_a_commit()
    {
        var host = Host();
        // In Live it is not the last commit that stands out, but what is worked on (ActivityLiveScriptTests).
        Assert.False(host.Is("dims()"));
        host.Run("host.previous();").Go(1000);
        Assert.True(host.Is("last().isFollowing && dims()"));
        host.Run("host.setFollowing(false);").Go(1000);
        Assert.False(host.Is("dims()"));
        host.Run("host.setFollowing(true);").Go(3000);
        Assert.True(host.Is("dims()"));
        host.Run("host.first();").Go(3000);
        Assert.False(host.Is("dims()"));
        Assert.Equal(0, host.Number("world.frames.size"));
        // A movement by hand ends following.
        host.Run("host.last(); host.previous();").Go(3000);
        Assert.True(host.Is("dims()"));
        host.Run("host.zoom(1);").Go(1000);
        Assert.False(host.Is("dims()"));
    }

    /// <summary>The camera shows several commits at once when they follow each other quickly. What stands out changes with it and not with every commit.</summary>
    [Fact]
    public void At_a_high_speed_nothing_flickers()
    {
        var host = new HostScripts("gmThree('g1', 60)").Open().Run("host.setSpeed(8); host.replay();").Go(100).Run("""
            var S2 = window.grayMoonActivity.scene, set = S2.set, changes = [], lit = '';
            S2.set = function (scene, what) { set(scene, what); if (what.lit && String(what.lit) !== lit) { lit = String(what.lit); changes.push([world.now, what.lit[0], what.lit[1]]); } };
            """).Go(12_000);
        Assert.True(host.Is("changes.length >= 3"), host.Text("JSON.stringify(changes)"));
        Assert.True(host.Is("changes.slice(2, -1).every(function (c, i) { return c[0] - changes[i + 1][0] > 600; })"), host.Text("JSON.stringify(changes)"));
        Assert.True(host.Is("changes.some(function (c) { return c[2] - c[1] > 3; })"));
    }

    [Fact]
    public void The_fade_is_drawn_and_then_nothing_is()
    {
        var host = Host().Run("var draws = drawing.draws, version = drawing.list.version; host.select(2, 'src/web.cs');").Go(3000);
        Assert.Equal(0, host.Number("world.frames.size"));
        host.Run("draws = drawing.draws;").Go(5000);
        Assert.True(host.Is("drawing.draws === draws && drawing.list.fade === 1"));
    }

    [Fact]
    public void What_is_under_the_mouse_stands_out_while_something_steps_back()
    {
        var host = Host().Run("host.previous();").Go(1000).Run("""
            function level() { var n = drawing.list.nodes; for (var i = n.under; i < n.count; i++) if (n.node[i] === gmNode(1, '')) return n.level[i]; }
            var before = level(), spot = gmScreen(1, ''); move(spot);
            """).Go(500);
        Assert.Equal("2 0", host.Text("before + ' ' + level()"));
        host.Run("parts.stage.fire('pointerleave', point({ x: -5, y: 0 }));").Go(500);
        Assert.Equal(2, host.Number("level()"));
        Assert.Equal(0, host.Number("world.frames.size"));
        host.Run("move(spot, { pointerType: 'touch' });").Go(500);
        Assert.Equal(2, host.Number("level()"));
    }
}
