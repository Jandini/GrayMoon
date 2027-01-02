namespace GrayMoon.App.Tests.Activity;

/// <summary>"This commit" in place of "Branch to here": what the shown commit did not touch is as dark as in Live (<c>isAlone</c> in <c>activity-scene.js</c>, the choice in <c>activity-host.js</c>).</summary>
public sealed class ActivityOneCommitScriptTests
{
    private static ActivityScripts Scripts() => PlaybackScripts.Create().Run(ActivityDimmingScriptTests.Map);

    [Fact]
    public void Only_the_files_of_the_shown_commit_have_their_full_strength()
    {
        var scripts = Scripts().Run("show({ lit: [2, 3], isAlone: true });");
        // Its files, then its folder and repository, then the other repositories, and everything else.
        Assert.Equal("11 11 0 3 0 0 3 22 33 3 22", scripts.Text("all()"));
        Assert.Equal("0 none", scripts.Text("[named('one.cs'), named('a.ts')].join(' ')"));
        // A commit without files has its repository. Without a commit nothing is dark.
        scripts.Run("show({ lit: [3, 4] });");
        Assert.Equal("22 33 3 3 3 3 3 22 33 3 11", scripts.Text("all()"));
        scripts.Run("show({ lit: [] });");
        Assert.True(scripts.Is("/^[0 ]+$/.test(all())"));
        // No dependency stands out, and nothing has a ring.
        scripts.Run("show({ lit: [1, 2], step: 1 });");
        Assert.True(scripts.Is("scene.list.rings.count === 0 && scene.levels.arrows.join() === '3,3,3'"));
    }

    /// <summary>The letters and colors are of what the shown commit did, as in the outline, and not of the whole branch up to it.</summary>
    [Fact]
    public void Its_files_have_the_letter_and_color_of_what_it_did()
    {
        var scripts = Scripts().Run(ActivityUncommittedScriptTests.Letter).Run("""
            function look(id, path) { var n = scene.list.nodes; for (var i = n.under; i < n.count; i++) if (n.node[i] === at(id, path)) return S.NODE_STYLES[n.style[i]] + ' ' + letterOf(n, i); return 'none'; }
            function looks() { return [look(1, 'src/core/one.cs'), look(1, 'docs/new.md'), look(1, 'docs/read.md')].join(', '); }
            function folder(id, path) { return look(id, path).split(' ')[0]; }
            show({ lit: [2, 3] }); var branch = looks() + ', ' + folder(1, 'src/core'); show({ isAlone: true });
            """);
        Assert.Equal("file-added A, file-added R, file-transient -, folder-added", scripts.Text("branch"));
        Assert.Equal("file-modified M, file-added R, file-deleted D", scripts.Text("looks()"));
        Assert.Equal("folder-modified", scripts.Text("folder(1, 'src/core')"));
        // What it did not touch is dark and tells what the branch did.
        Assert.Equal("file-added A, file-added A, folder-added", scripts.Text("[look(1, 'src/core/two.cs'), look(2, 'pages/a.ts'), folder(2, 'pages')].join(', ')"));
        // Another commit, and the branch again.
        scripts.Run("M.seek(model, 1); show({ lit: [0, 1] });");
        Assert.Equal("file-added A, none, file-added A", scripts.Text("looks()"));
        scripts.Run("M.seek(model, 4); show({ lit: [2, 3], isAlone: false });");
        Assert.True(scripts.Is("looks() + ', ' + folder(1, 'src/core') === branch"), scripts.Text("looks()"));
    }

    /// <summary>Far away one mark stands for the files of a repository, in the color of what the commit did to them.</summary>
    [Fact]
    public void The_mark_that_stands_for_its_files_has_the_color_of_the_commit()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var files = Array.from({ length: 900 }, function (_, i) { return ' big/f' + i + '.cs'; }), model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1, files: files.map(function (f) { return 'A' + f; }) }, { sha: 'a2', at: 2, files: ['D' + files[7], 'D' + files[8], 'M' + files[9]] }] }]));
            M.seek(model, 2); var layout = L.create(model), at = L.placeOf(layout, M.nodeAt(model, 1, 'big/f7.cs'));
            function bright(isAlone, zoom) {
                var scene = gmScene(model, layout), n = scene.list.nodes, found = {}; S.set(scene, { lit: [1, 2], isAlone: isAlone }); S.update(scene, { k: zoom, x: 800 - at.x * zoom, y: 450 - at.y * zoom }, 0);
                for (var i = n.under; i < n.count; i++) if (n.level[i] === 0 && /^aggregate/.test(S.NODE_STYLES[n.style[i]])) found[S.NODE_STYLES[n.style[i]].split('-').pop()] = 1;
                return Object.keys(found).join();
            }
            """);
        foreach (var zoom in new[] { "0.05", "0.012" })
            Assert.Equal("deleted added", scripts.Text($"bright(true, {zoom}) + ' ' + bright(false, {zoom})"));
    }

    [Fact]
    public void What_a_person_looks_at_can_be_read()
    {
        var scripts = Scripts().Run("show({ lit: [3, 4], isAlone: true, selected: at(1, 'src/core/two.cs') });");
        Assert.Equal("00 11 3 0 3 3 3 00 33 3 11", scripts.Text("all()")); // web and api: the dependency of the selection
        Assert.Equal(0, scripts.Number("scene.levels.arrows[0]"));
        scripts.Run("show({ selected: -1, matches: [at(1, 'docs/more.md')], hovered: at(2, 'pages/a.ts') });");
        Assert.Equal("11 33 3 3 3 3 0 22 33 0 11", scripts.Text("all()"));
    }

    /// <summary>Far away one mark stands for all files of a repository. It is as dark as they are, and not as its circle and name: else it outshines what is lit.</summary>
    [Theory]
    [InlineData("isAlone: true")]
    [InlineData("live: new Set()")]
    public void The_sum_of_a_repository_is_as_dark_as_its_files(string dark)
    {
        var scripts = Scripts().Run($$"""
            view = gmView(layout, null, 0.02); var none = '';
            function sum(id) { var n = scene.list.nodes; for (var i = n.under; i < n.count; i++) if (n.node[i] === at(id, '') && /^aggregate/.test(S.NODE_STYLES[n.style[i]])) return n.was[i] + '>' + n.level[i]; return 'none'; }
            show({}); show({}, 1000); show({ lit: [2, 3], {{dark}} }); var first = sum(1) + ' ' + sum(2); show({}, 1000);
            show({ lit: [1, 2] }); var second = sum(1) + ' ' + sum(2); show({}, 1000);
            show({ selected: at(1, '') }); var third = sum(1);
            """);
        Assert.Equal("0>0 0>3", scripts.Text("first"));
        Assert.Equal("0>3 3>0", scripts.Text("second"));
        Assert.Equal("3>0", scripts.Text("third"));
    }

    [Fact]
    public void The_choice_changes_the_light_in_one_fade()
    {
        var scripts = Scripts().Run("""
            show({ lit: [2, 3] }); show({}, 1000); var log = [strength(2, 'pages/a.ts')];
            show({ isAlone: true }); for (var i = 0; i < 6; i++) { show({}, 50); log.push(strength(2, 'pages/a.ts')); } var over = S.isAnimating(scene, now);
            show({ isAlone: false }); show({}, 300); log.push(strength(2, 'pages/a.ts'));
            S.set(scene, { reducedMotion: true }); show({ isAlone: true }); log.push(strength(2, 'pages/a.ts'));
            """);
        Assert.True(scripts.Is("log[0] === 2 && log.slice(1, 6).every(function (v, i) { return v > log[i]; }) && log[6] === 3 && !over && log[7] === 2 && log[8] === 3"), scripts.Text("log.join()"));
    }

    /// <summary>One commit where it can be seen. Those that follow each other faster than that stand out together, each lot for as long.</summary>
    [Fact]
    public void Commits_that_nobody_could_see_one_by_one_stand_out_together()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var model = gmLoaded([gmStory(gmEven(400))]);
            function run(speed) {
                var p = P.create({ speed: speed }), t = 0, found = [], known = ''; P.open(p, model, {}); P.replay(p); P.advance(p, 0);
                while (p.position < 400) { t += 16; P.advance(p, t); var now = P.stepsShown(p, p.position); if (now.join() !== known) { known = now.join(); found.push([t, now[0], now[1], p.position]); } }
                return found.filter(function (f) { return f.length === 4 && f[1] !== undefined; });
            }
            var slow = run(1), fast = run(8);
            function areInOrder(list) { return list.every(function (f, i) { return f[1] < f[3] && f[2] >= f[3] && (i === 0 || f[1] === list[i - 1][2]); }); }
            var q = P.create({ speed: 8 }); P.open(q, model, { position: 100 });
            """);
        Assert.True(scripts.Is("slow.length === 400 && slow.every(function (f) { return f[2] - f[1] === 1; })"));
        Assert.True(scripts.Is("areInOrder(slow) && areInOrder(fast)"));
        Assert.True(scripts.Is("fast.slice(1, -1).every(function (f, i) { return fast[i + 2][0] - f[0] >= 284; })"), scripts.Text("JSON.stringify(fast.slice(0, 5))"));
        Assert.True(scripts.Is("fast.some(function (f) { return f[2] - f[1] > 3; })"));
        // Nothing runs: it is the commit itself, at every speed. Before the first one there is none.
        Assert.Equal("[99,100] []", scripts.Text("JSON.stringify(P.stepsShown(q, 100)) + ' ' + JSON.stringify(P.stepsShown(q, 0))"));
    }

    // The host. Three repositories with six commits each, at the end and Live.

    private static HostScripts Host()
    {
        var host = new HostScripts().Run("""
            /** The level of the dot of a file. */
            function level(id, path) { var n = drawing.list.nodes, at = gmNode(id, path); for (var i = n.under; i < n.count; i++) if (n.node[i] === at) return n.level[i]; return 'none'; }
            function levels() { return [level(1, 'src/api.cs'), level(2, 'src/web.cs'), level(3, 'src/lib.cs')].join(' '); }
            """).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000);
        Assert.Equal(0, host.Number("world.frames.size"));
        return host;
    }

    [Fact]
    public void It_holds_at_every_commit_with_and_without_following()
    {
        var host = Host().Run("host.setShowsCommit(true);").Go(1000);
        Assert.True(host.Is("last().showsCommit === true"));
        Assert.Equal("0 0 0", host.Text("levels()")); // Live has its own rules, and nothing is worked on
        host.Run("host.previous();").Go(1000);
        Assert.EndsWith(" 3 0", host.Text("levels()")); // the camera went to the commit, and api can be out of the picture
        host.Run("host.setFollowing(false); host.fit();").Go(3000);
        Assert.Equal("3 3 0", host.Text("levels()"));
        host.Run("host.previous();").Go(1000);
        Assert.Equal("3 0 3", host.Text("levels()"));
        host.Run("host.setFollowing(true); host.previous();").Go(3000);
        Assert.StartsWith("0 3 ", host.Text("levels()")); // the camera went nearer, and lib can be out of the picture
        host.Run("host.goLive();").Go(9000);
        Assert.Equal("0 0 0 Live", host.Text("levels() + ' ' + last().playback.state"));
        host.Run("host.previous();").Go(1000);
        host.Run("host.setFollowing(false); host.fit();").Go(3000);
        Assert.Equal("3 3 0", host.Text("levels()"));
        host.Run("host.setShowsCommit(false);").Go(1000);
        Assert.Equal("0 0 0", host.Text("levels()"));
        host.Run("host.setShowsCommit(true); host.first();").Go(3000);
        Assert.True(host.Is("Array.from(drawing.list.nodes.level.subarray(0, drawing.list.nodes.count)).every(function (l) { return l === 0; })"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>
    /// A merge is one step, and its files are what it brings to the branch (<see cref="GitOracleTests.A_merge_is_one_step_and_the_commits_it_brought_in_are_not_applied_again"/>). Those are
    /// lit, and not what the commits beside it touched: in steps, on the scrubber, after a jump, in a replay and with the camera that follows.
    /// </summary>
    [Fact]
    public void A_merge_lights_what_it_brings_itself()
    {
        var host = new HostScripts("""
            (function () {
                var data = gmData('g1', [{ id: 1, name: 'api', commits: [
                    { sha: 'a0', at: 1000, files: ['A src/old.cs', 'A src/one.cs', 'A src/two.cs'] }, { sha: 'a1', at: 2000, files: ['M src/one.cs'] },
                    { sha: 'merge', at: 3000, files: ['A src/side.cs', 'M src/old.cs'] }, { sha: 'a3', at: 4000, files: ['M src/two.cs'] }] }]);
                data.chunks[0].steps.flags[2] = 1; data.chunks[0].steps.sideCount[2] = 2; data.manifest.repositories[0].sideCount = 2;
                return data;
            })()
            """).Run("""
            function level(path) { var n = drawing.list.nodes, at = gmNode(1, path); for (var i = n.under; i < n.count; i++) if (n.node[i] === at) return n.level[i]; return 'none'; }
            function levels() { return last().moment.sha + ' ' + ['src/old.cs', 'src/one.cs', 'src/two.cs', 'src/side.cs'].map(level).join(' '); }
            """).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000).Run("host.previous(); host.setFollowing(false); host.setShowsCommit(true);").Go(1000);
        const string Merge = "merge 0 3 3 0";
        Assert.Equal("a3 3 3 0 3", host.Text("levels()"));
        host.Run("host.previous();").Go(1000);
        Assert.Equal(Merge, host.Text("levels()"));
        host.Run("host.previous();").Go(1000);
        Assert.StartsWith("a1 3 0 3 ", host.Text("levels()"), StringComparison.Ordinal);
        host.Run("timelineCalls.begin(); timelineCalls.preview(3);").Go(1000);
        Assert.EndsWith(" 0 3 3 0", host.Text("levels()"), StringComparison.Ordinal); // the report has the old commit until the hand lets go
        host.Run("timelineCalls.commit(); host.last();").Go(1000).Run("host.goTo(1, 'merge');").Go(1000);
        Assert.Equal(Merge, host.Text("levels()"));

        host.Run("host.setSpeed(1); host.replay(); host.setFollowing(false); var seen = [];");
        for (var i = 0; i < 1500 && !host.Is("last().playback.state !== 'Playing' && seen.length > 0"); i++)
            host.Go(16).Run("if (last().playback.state === 'Playing' && last().moment && last().moment.sha === 'merge' && seen.indexOf(levels()) < 0) seen.push(levels());");
        Assert.Contains(Merge, host.Get<string[]>("seen"));

        host.Run("host.goTo(1, 'merge'); host.setFollowing(true);").Go(4000);
        Assert.Equal("true 0 0", host.Text("last().isFollowing + ' ' + level('src/old.cs') + ' ' + level('src/side.cs')"));
    }

    [Fact]
    public void The_scrubber_shows_the_commit_under_it()
    {
        var host = Host().Run("host.setShowsCommit(true); timelineCalls.begin(); timelineCalls.preview(17);").Go(1000);
        Assert.Equal("3 0 3", host.Text("levels()"));
        host.Run("timelineCalls.commit();").Go(1000);
        Assert.Equal("3 0 3", host.Text("levels()"));
    }

    /// <summary>The choice in the middle of a replay: it goes on, and camera and selection stay.</summary>
    [Fact]
    public void The_choice_stops_nothing()
    {
        var host = Host().Run("host.replay(); host.setFollowing(false); host.select(1, 'src/api.cs');").Go(3000)
            .Run("function spot() { var at = gmScreen(1, 'src/api.cs'); return [at.x, at.y, drawing.at.k].map(function (v) { return v.toFixed(3); }).join(); } var before = last(), was = spot(); host.setShowsCommit(true);").Go(1500); // what the camera shows, which goes along with the circles
        Assert.True(host.Is("last().playback.state === 'Playing' && last().isHolding && last().selection.path === 'src/api.cs' && spot() === was"));
        Assert.True(host.Is("last().moment.position > before.moment.position"));
    }

    [Fact]
    public void It_is_kept_with_the_context()
    {
        var host = Host().Run("host.setShowsCommit(true); host.setSpeed(4);").Go(3000);
        Assert.True(host.Is("(function () { var kept = window.grayMoonActivity.state.open(window.localStorage, 1, 1).state; return kept.showsCommit === true && kept.speed === 4; })()"));
    }
}
