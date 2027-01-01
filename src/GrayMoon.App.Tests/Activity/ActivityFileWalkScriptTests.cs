namespace GrayMoon.App.Tests.Activity;

/// <summary>Next and Previous file of the map: the order in <c>activity-model.js</c>, and what a press does in <c>activity-host.js</c>.</summary>
[Trait("Category", "Slow")]
public sealed class ActivityFileWalkScriptTests
{
    /// <summary>c1 has files in another order than the tree, c2 is a merge without files, c3 renames one, c4 is in the other repository.</summary>
    private const string Commits = """
        [{ id: 1, name: 'api', dependsOn: [], commits: [
             { sha: 'c1', at: 1000, files: ['A b.cs', 'A a/z.cs', 'A a.cs', 'A a/b/c.cs'] }, { sha: 'c2', at: 2000, files: [] }, { sha: 'c3', at: 3000, files: ['R b.cs > n/b.cs', 'D a.cs'] }] },
         { id: 2, name: 'web', dependsOn: [], commits: [{ sha: 'c4', at: 4000, files: ['A x.ts', 'A w.ts'] }] }]
        """;

    private static ActivityScripts Model() => PlaybackScripts.Create().Run($$"""
        var model = gmModel(gmData('g', {{Commits}}));
        var none = { count: 0, at: null, isIn: false };
        /** With a place the walk is in the list, unless it says that it is not. */
        function at(open) { return Object.assign({ isIn: open.at !== null }, open); }
        function name(to) { return to === null ? 'end' : to.uncommitted !== undefined ? 'open ' + to.uncommitted : model.stepSha[to.step] + ' ' + M.pathOf(model, to.node); }
        function go(position, selected, way, open) { return name(M.walk(model, position, selected ? M.nodeAt(model, selected[0], selected[1]) : -1, way, at(open || none))); }
        /** Everything that one button leads to from a place. */
        function all(position, selected, way, open) {
            var found = [], node = selected ? M.nodeAt(model, selected[0], selected[1]) : -1, to;
            while ((to = M.walk(model, position, node, way, open || none)) !== null && to.uncommitted === undefined && found.length < 50) { found.push(name(to)); position = to.step + 1; node = to.node; }
            return found.join(', ') + (to ? ', ' + name(to) : '');
        }
        """);

    [Fact]
    public void The_files_of_a_commit_come_in_the_order_of_the_tree()
    {
        var scripts = Model();
        Assert.Equal(["a/b/c.cs", "a/z.cs", "a.cs", "b.cs"], scripts.Get<string[]>("M.stepFiles(model, 0).map(function (n) { return M.pathOf(model, n); })"));
        Assert.True(scripts.Is("M.stepFiles(model, 0) === M.stepFiles(model, 0)")); // worked out once
        Assert.Equal(["n/b.cs", "a.cs"], scripts.Get<string[]>("M.stepFiles(model, 2).map(function (n) { return M.pathOf(model, n); })"));
    }

    [Fact]
    public void Next_goes_through_all_commits_and_previous_the_same_way_back()
    {
        var scripts = Model();
        const string way = "c1 a/b/c.cs, c1 a/z.cs, c1 a.cs, c1 b.cs, c3 n/b.cs, c3 a.cs, c4 w.ts, c4 x.ts";
        Assert.Equal(way, scripts.Text("all(0, null, 1)"));
        Assert.Equal(string.Join(", ", way.Split(", ").Reverse().Skip(1)), scripts.Text("all(4, [2, 'x.ts'], -1)"));
        Assert.Equal("end", scripts.Text("go(0, null, -1)"));
    }

    [Fact]
    public void Without_a_file_of_the_shown_commit_it_begins_there()
    {
        var scripts = Model();
        Assert.Equal("c1 a/b/c.cs|c1 b.cs", scripts.Text("go(1, null, 1) + '|' + go(1, null, -1)"));
        Assert.Equal("c1 a/b/c.cs|c1 b.cs", scripts.Text("go(1, [2, 'x.ts'], 1) + '|' + go(1, [1, 'a'], -1)"));
        // The merge has none: the commits beside it.
        Assert.Equal("c3 n/b.cs|c1 b.cs", scripts.Text("go(2, null, 1) + '|' + go(2, null, -1)"));
    }

    [Fact]
    public void After_the_last_commit_come_the_uncommitted_files()
    {
        var scripts = Model();
        Assert.Equal("open 0", scripts.Text("go(4, [2, 'x.ts'], 1, { count: 2, at: null })"));
        Assert.Equal("open 1|end", scripts.Text("go(4, null, 1, { count: 2, at: 0 }) + '|' + go(4, null, 1, { count: 2, at: 1 })"));
        Assert.Equal("open 0|c4 x.ts", scripts.Text("go(4, null, -1, { count: 2, at: 1 }) + '|' + go(4, null, -1, { count: 2, at: 0 })"));
        // Its file is in the last commit too: the place in the list counts.
        Assert.Equal("open 1", scripts.Text("go(4, [2, 'w.ts'], 1, { count: 2, at: 0 })"));
        // The one between the first and the second went away; when it was committed, it goes on from the commit.
        Assert.Equal("open 1|open 0", scripts.Text("go(4, null, 1, { count: 2, at: 0.5 }) + '|' + go(4, null, -1, { count: 2, at: 0.5 })"));
        Assert.Equal("c4 x.ts", scripts.Text("go(4, [2, 'w.ts'], 1, { count: 2, at: 0.5, isIn: false })"));
        // After the commit the list goes on at the place where it was, or is at its end.
        Assert.Equal("open 1|end", scripts.Text("go(4, [2, 'x.ts'], 1, { count: 2, at: 0.5, isIn: false }) + '|' + go(4, [2, 'x.ts'], 1, { count: 2, at: 1.5, isIn: false })"));
        // No commits at all.
        Assert.Equal("open 0", scripts.Text("model = gmModel(gmData('h', [{ id: 1, name: 'api', commits: [] }])), go(0, null, 1, { count: 1, at: null })"));
    }

    /// <summary>The buttons ask after every step of a replay, so a commit is not put in order for them unless its first or last file is in question.</summary>
    [Fact]
    public void Whether_there_is_a_next_file_is_known_without_the_order()
    {
        var scripts = Model();
        Assert.Equal("", scripts.Text("""
            (function () {
                var wrong = [], opens = [none, { count: 2, at: null }, { count: 2, at: 0 }, { count: 2, at: 1 }, { count: 2, at: 0.5 }, { count: 1, at: -0.5 }, { count: 0, at: -0.5 }, { count: 2, at: 0.5, isIn: false }, { count: 2, at: 1.5, isIn: false }].map(at);
                for (var p = 0; p <= 4; p++) for (var n = -1; n < model.nodeCount; n++) opens.forEach(function (open) { [1, -1].forEach(function (way) {
                    if (n >= 0 && !model.isFile[n]) return;
                    if (M.canWalk(model, p, n, way, open) !== (M.walk(model, p, n, way, open) !== null)) wrong.push([p, n, way, open.count, open.at, open.isIn].join(' '));
                }); });
                return wrong.join(', ');
            })()
            """));
        Assert.Equal("none", scripts.Text("""
            (function () {
                model = gmModel(gmData('h', [{ id: 1, name: 'api', commits: gmRange(0, 5).map(function (i) { return { sha: 's' + i, at: i, files: ['A a' + i, 'A b' + i] }; }) }]));
                for (var p = 1; p <= 4; p++) { M.canWalk(model, p, model.eventNode[2 * p - 2], 1, none); if (p > 1) M.canWalk(model, p, model.eventNode[2 * p - 2], -1, none); }
                return model.walk ? 'ordered ' + model.walk.step : 'none';
            })()
            """));
    }

    // In the map.

    private static HostScripts Host(string where)
    {
        var host = new HostScripts($"gmData('g1', {Commits}, 1000)").Run("""
            server.data.manifest.repositories.forEach(function (r, i) { r.tipSha = ['c3', 'c4'][i]; });
            var lists = {};
            server.change = function (url) { var id = /activity\/pending\/(\d+)$/.exec(url); return !id ? null : lists[id[1]] ? { status: 200, body: lists[id[1]] } : { status: 404, body: {} }; };
            /** 'M path' or 'A path @ 17': the time it was saved. */
            function list(id, version, files, head) {
                lists[id] = { contextId: 1, repositoryId: id, state: 'Known', version: String(version), headSha: head || ['c3', 'c4'][id - 1], count: files.length, entries: files.map(function (f) {
                    var parts = f.slice(2).split(' @ '); return { path: parts[0], oldPath: null, kind: f[0], isStaged: false, isChanged: true, isConflicted: false, stamp: parts[1] ? parts[1] + '-5' : null }; }) };
                return { repositoryId: id, count: files.length, state: 'Known', version: String(version) };
            }
            function where() { var r = last(), s = r.selection; return (r.isNow && r.playback.atEnd && r.playback.state !== 'Playing' ? 'now' : r.playback.state) + ' ' + (r.moment ? r.moment.sha : '-') + ' ' + (s ? s.path : '-') + (r.isFollowing ? '' : ' not following') + (r.canPreviousFile ? '' : ' first') + (r.canNextFile ? '' : ' last'); }
            /** Where the camera is: the file is in the middle. */
            function isInView(id, path) { var at = gmScreen(id, path); return Math.abs(at.x - 500) < 500 && Math.abs(at.y - 350) < 350; }
            """).Open().Run("host.setSpeed(2);").Go(8600).Run(where).Go(3000);
        return host;
    }

    private static string Press(HostScripts host, int way, int times = 1)
    {
        for (var i = 0; i < times; i++)
            host.Run($"host.stepFile({way});").Go(3000);
        return host.Text("where()");
    }

    [Fact]
    public void A_press_selects_the_file_follows_and_goes_there()
    {
        var host = Host("gmList('files', 30); host.goTo(1, 'c1'); host.setFollowing(false);");
        Assert.Equal("Paused c1 a/b/c.cs", Press(host, 1).Replace(" first", "", StringComparison.Ordinal));
        Assert.Equal("c.cs", host.Text("gmGoal()"));
        Assert.True(host.Is("last().outlineFollow.isSelection && isInView(1, 'a/b/c.cs')"));
        Assert.False(host.Is("last().canPreviousFile"));

        Assert.Equal("Paused c1 b.cs", Press(host, 1, 3));
        Assert.Equal("Paused c3 n/b.cs", Press(host, 1));
        Assert.Equal("Paused c1 b.cs", Press(host, -1));
        // Without uncommitted files it ends at the newest commit.
        Assert.Equal("Paused c4 x.ts last", Press(host, 1, 4));
        Assert.Equal("Paused c4 x.ts last", Press(host, 1));
    }

    [Fact]
    public void It_stops_what_plays_and_leaves_live_alone()
    {
        var host = Host("host.goLive(); host.goLive();");
        Assert.Equal("Paused c4 x.ts last", Press(host, -1));
        Assert.True(host.Is("last().playback.live")); // the choice stays, and the walk is at a commit

        host = Host("host.goTo(1, 'c1'); host.setSpeed(1); host.play(); host.stepFile(1);");
        Assert.Equal("Paused c1", host.Text("last().playback.state + ' ' + last().moment.sha"));
    }

    [Fact]
    public void Two_presses_at_once_go_to_the_second_file()
    {
        var host = Host("host.goTo(1, 'c1'); host.stepFile(1); host.stepFile(1);");
        Assert.Equal("Paused c1 a/z.cs", host.Text("where()"));
        Assert.True(host.Is("isInView(1, 'a/z.cs')"));
    }

    [Fact]
    public void The_uncommitted_files_come_last_and_the_first_one_that_was_saved_first()
    {
        // With 18 digits, as the App sends them: more than a number holds.
        var host = Host("host.setPending([list(1, 3, ['M n/b.cs @ 638000000000000003', 'A new/late.cs @ 638000000000000004', 'M a/z.cs']), list(2, 3, ['M w.ts @ 638000000000000001', 'A a.ts'])]); host.goTo(2, 'c4'); host.pause();");
        Assert.True(host.Is("last().canNextFile"));
        Assert.Equal("Paused c4 x.ts", Press(host, -1));
        Assert.Equal("now c4 w.ts", Press(host, 1));
        Assert.Equal("now c4 n/b.cs", Press(host, 1));
        Assert.Equal("now c4 new/late.cs", Press(host, 1));
        Assert.Equal("now c4 a/z.cs", Press(host, 1));
        Assert.Equal("now c4 a.ts last", Press(host, 1));
        // The same way back, and out of it.
        Assert.Equal("now c4 w.ts", Press(host, -1, 4));
        Assert.Equal("Paused c4 x.ts", Press(host, -1));
        Assert.Equal("Paused c3 a.cs", Press(host, -1, 2));
    }

    [Theory]
    [InlineData("host.select(1, 'n/b.cs');")]
    [InlineData("host.search('n/b.cs'); host.stepResult(1);")]
    public void A_selected_uncommitted_file_is_where_the_walk_goes_on(string select)
    {
        const string open = "host.goLive(); host.goLive(); host.setPending([list(1, 3, ['M a/z.cs @ 11', 'M n/b.cs @ 12', 'A new.cs @ 13']), list(2, 3, ['M w.ts @ 10'])]);";
        Assert.Equal("now c4 new.cs last", Press(Host(open + select), 1));
        var host = Host(open + select);
        Assert.Equal("now c4 a/z.cs", Press(host, -1));
        Assert.Equal("now c4 w.ts", Press(host, -1));
        Assert.Equal("Paused c4 x.ts", Press(host, -1));

        // The last one has no next.
        Assert.Equal("now c4 new.cs not following last", Host(open).Run("host.select(1, 'new.cs');").Go().Text("where()"));
        // One that the newest commit changed too is the uncommitted one at Now, and that of the commit one step back.
        Assert.Equal("now c4 a/z.cs", Press(Host(open + "host.select(2, 'w.ts');"), 1));
        Assert.Equal("Paused c4 x.ts", Press(Host(open + "host.select(2, 'w.ts'); host.previous();"), 1));
        // Without a selection Now is the place between the newest commit and the list.
        Assert.Equal("now c4 w.ts", Press(Host(open), 1));
        Assert.Equal("Paused c4 x.ts", Press(Host(open), -1));
        // A file that only the newest commit has is the one of that commit.
        Assert.Equal("Paused c4 w.ts", Press(Host(open + "host.select(2, 'x.ts');"), -1));
        // At an earlier commit they do not exist.
        Assert.Equal("Paused c1 a/b/c.cs first", Press(Host(open + "host.goTo(1, 'c1'); host.select(1, 'n/b.cs');"), 1));
    }

    /// <summary>The last file of the newest commit is uncommitted too. The walk comes from the commit, so the list begins at its first file and not at that one.</summary>
    [Fact]
    public void From_the_newest_commit_the_list_begins_at_its_first_file()
    {
        var host = Host("host.goLive(); host.goLive(); host.setPending([list(1, 3, ['M a/z.cs @ 11']), list(2, 3, ['M x.ts @ 20'])]); host.previous(); host.select(2, 'x.ts');");
        Assert.Equal("now c4 a/z.cs", Press(host, 1));
        Assert.Equal("now c4 x.ts last", Press(host, 1));
        Assert.Equal("now c4 a/z.cs", Press(host, -1));
        Assert.Equal("Paused c4 x.ts", Press(host, -1));
    }

    /// <summary>Now is after the newest commit, also when there is no list: nothing comes next, and the last file of that commit is the one before.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("host.select(2, 'w.ts');")]
    [InlineData("host.select(1, 'a.cs');")]
    public void At_now_without_uncommitted_files_only_the_way_back_is_there(string select)
    {
        var host = Host("host.goLive(); host.goLive();" + select);
        Assert.Equal("false true", host.Text("last().canNextFile + ' ' + last().canPreviousFile"));
        var before = host.Text("where()");
        Assert.Equal(before, Press(host, 1));
        Assert.Equal("Paused c4 x.ts last", Press(host, -1));
        Assert.Equal("Paused c4 w.ts", Press(host, -1));
    }

    [Fact]
    public void An_agent_that_saves_does_not_change_the_order_of_the_walk()
    {
        var host = Host("host.goLive(); host.setPending([list(1, 3, ['M a/z.cs @ 11', 'M n/b.cs @ 12', 'A new.cs @ 13'])]);");
        Assert.Equal("now c4 a/z.cs", Press(host, 1));
        // The first is saved again, a new one comes, and one goes.
        host.Run("host.setPending([list(1, 4, ['M a/z.cs @ 21', 'M n/b.cs @ 12', 'A old.cs @ 10'])]);").Go(1000);
        Assert.Equal("now c4 n/b.cs", Press(host, 1));
        Assert.Equal("now c4 old.cs last", Press(host, 1));
        // The one it stands at is thrown away: it goes on from its place.
        host.Run("host.setPending([list(1, 5, ['M a/z.cs @ 21', 'M n/b.cs @ 12'])]);").Go(1000);
        Assert.Equal("now c4 n/b.cs", Press(host, -1).Replace(" last", "", StringComparison.Ordinal));
        Assert.Equal("now c4 a/z.cs", Press(host, -1));
    }

    [Fact]
    public void A_file_that_was_thrown_away_with_live_off_is_left_out()
    {
        const string three = "host.goLive(); host.goLive(); host.setPending([list(1, 3, ['M a/z.cs @ 11', 'M n/b.cs @ 12', 'A new.cs @ 13'])]);";
        var host = Host(three);
        Assert.Equal("now c4 a/z.cs", Press(host, 1));
        host.Run("host.pause(); host.setPending([list(1, 4, ['M a/z.cs @ 11', 'A new.cs @ 13'])]);").Go(1000);
        Assert.Equal("now c4 new.cs last", Press(host, 1));

        // Nothing is left: there is no next one, and the one before is in the newest commit.
        host = Host(three);
        Press(host, 1);
        host.Run("host.pause(); host.setPending([list(1, 4, [])]);").Go(1000);
        Assert.Equal("now c4 a/z.cs last", Press(host, 1));
        Assert.Equal("Paused c4 x.ts last", Press(host, -1));
        Assert.False(host.Is("last().playback.live"));

        // The same with Live on. When the walk ends, a new commit has the camera and the outline again.
        host = Host("gmList('files', 30); " + three);
        Press(host, 1);
        host.Run("host.setPending([list(1, 4, [])]);").Go(1000);
        Assert.Equal("now c4 a/z.cs last", Press(host, 1));
        host.Run("host.goLive();").Go(3000).Run(NewCommit).Go(9000);
        Assert.Equal("away.ts", host.Text("gmGoal()"));
    }

    private const string NewCommit = $$"""
        var more = gmData('g2', {{Commits}}.map(function (r) { if (r.id === 2) r.commits.push({ sha: 'c5', at: 9000, files: ['A far/away.ts'] }); return r; }), 1000);
        more.manifest.repositories.forEach(function (r, i) { r.tipSha = ['c3', 'c5'][i]; });
        server.data = more; host.load();
        """;

    [Theory]
    [InlineData("gmList('files', 30); host.goLive(); host.goLive(); host.previous();", "host.visit(1, 'a.cs');", "a.cs")] // a row of the outline
    [InlineData("gmList('files', 30); host.goLive(); host.goLive(); host.previous(); host.setFollowing(false);", "var at = gmScreen(2, 'w.ts'); press(at); release(at);", "w.ts")] // on the map; following would go to x.ts
    public void What_the_person_selects_after_the_walk_stays_in_the_outline(string where, string select, string goal)
    {
        var host = Host(where + " host.toggleOutline(1, '');").Run("host.stepFile(1);").Go(3000);
        Assert.Equal("w.ts", host.Text("gmGoal()"));
        host.Run("var number = last().outlineFollow.number; " + select).Go(6000);
        Assert.Equal(goal, host.Text("last().selection.path"));
        Assert.True(host.Is($"last().outlineFollow.number === number || gmGoal() === '{goal}'"));
        Assert.True(host.Is("last().isFollowing"));
    }

    /// <summary>An agent commits while the person goes through the commit before.</summary>
    [Fact]
    public void A_new_commit_during_the_walk_leaves_out_no_file()
    {
        var host = Host("host.goLive(); host.goLive(); host.previous();");
        Assert.Equal("Paused c4 w.ts", Press(host, 1));
        host.Run(NewCommit).Go(6000);
        Assert.Equal("c4 w.ts", host.Text("last().moment.sha + ' ' + last().selection.path"));
        Assert.True(host.Is("last().canNextFile && last().canPreviousFile"));
        Assert.Equal("Paused c4 x.ts", Press(host, 1));
        Assert.Equal("Paused c5 far/away.ts last", Press(host, 1));

        // The commit of the walk is gone: from what is shown, which is the commit before it.
        host = Host("host.goLive(); host.goLive(); host.previous();");
        Press(host, 1);
        host.Run(NewCommit.Replace("'g2', ", "'g2', JSON.parse(JSON.stringify(", StringComparison.Ordinal).Replace("return r; }), 1000)", "return r; })).replaceAll('c4', 'c9')), 1000)", StringComparison.Ordinal)).Go(9000);
        Assert.Equal("Paused c3 n/b.cs", Press(host, 1));
    }

    /// <summary>The selected file is committed while the walk is in the list, and another commit follows in the other repository: all of that is shown, and then the rest of the list.</summary>
    [Fact]
    public void When_the_file_is_committed_the_walk_goes_on_in_its_commit_and_then_in_the_list()
    {
        const string two = "host.goLive(); host.goLive(); host.setPending([list(1, 3, ['M b/first.cs @ 10', 'M a/z.cs @ 11', 'A new.cs @ 13'])]);";
        var host = Host(two);
        Assert.Equal("now c4 a/z.cs", Press(host, 1, 2));
        host.Run($$"""
            var more = gmData('g2', {{Commits}}.map(function (r) {
                r.commits.push(r.id === 1 ? { sha: 'c5', at: 9000, files: ['M a/z.cs', 'A a/zz.cs'] } : { sha: 'c6', at: 9100, files: ['A far/away.ts'] }); return r; }), 1000);
            more.manifest.repositories.forEach(function (r, i) { r.tipSha = ['c5', 'c6'][i]; });
            server.data = more; host.load(); host.setPending([list(1, 4, ['M b/first.cs @ 10', 'A new.cs @ 13'], 'c5')]);
            """).Go(9000);
        Assert.Equal("c6 a/z.cs", host.Text("last().moment.sha + ' ' + last().selection.path"));
        Assert.Equal("Paused c5 a/zz.cs", Press(host, 1));
        Assert.Equal("Paused c6 far/away.ts", Press(host, 1));
        Assert.Equal("now c6 new.cs last", Press(host, 1)); // not b/first.cs again
        Assert.Equal("now c6 b/first.cs", Press(host, -1));
    }

    /// <summary>The commit where the walk came to the list is gone, and the selected file is not in the list any more: an old commit that has it is not the next one.</summary>
    [Fact]
    public void Without_the_commit_of_its_start_the_walk_stays_in_the_list()
    {
        var host = Host("host.goLive(); host.goLive(); host.setPending([list(1, 3, ['M b/first.cs @ 10', 'M a/z.cs @ 11', 'A new.cs @ 13'])]);");
        Assert.Equal("now c4 a/z.cs", Press(host, 1, 2));
        host.Run($"server.data = JSON.parse(JSON.stringify(gmData('g2', {Commits}, 1000)).replaceAll('c4', 'c9')); host.load(); host.setPending([list(1, 4, ['M b/first.cs @ 10', 'A new.cs @ 13'])]);").Go(9000);
        Assert.Equal("now c9 new.cs last", Press(host, 1));
    }

    [Fact]
    public void Previous_and_a_reset_during_the_walk()
    {
        var host = Host("host.goLive(); host.goLive(); host.previous();");
        Press(host, 1);
        host.Run(NewCommit).Go(9000);
        Assert.Equal("Paused c3 a.cs", Press(host, -1));

        // The commit of the walk is not there any more, and nothing took its place.
        host = Host("host.goLive(); host.goLive(); host.previous();");
        Press(host, 1);
        host.Run($"server.data = gmData('g2', {Commits}.map(function (r) {{ if (r.id === 2) r.commits = []; return r; }}), 1000); host.load();").Go(9000);
        Assert.Contains("c3 n/b.cs", Press(host, 1));
    }

    /// <summary>A newer commit came, and the person looks at a file of the one before.</summary>
    [Theory]
    [InlineData("host.review(null, null);")]
    [InlineData("key('Enter');")]
    [InlineData("var p = gmScreen(2, 'w.ts'); press(p); release(p); press(p); release(p);")]
    public void The_review_during_the_walk_is_that_of_its_commit(string open)
    {
        var host = Host("host.goLive(); host.goLive(); host.previous();");
        Press(host, 1);
        host.Run(NewCommit).Go(9000).Run(open).Go(1000);
        Assert.Equal("1 c4 w.ts false", host.Text("[named('OnReview').length, named('OnReview')[0].sha, named('OnReview')[0].path, named('OnReview')[0].isUncommitted].join(' ')"));
    }

    /// <summary>The newer commit deleted the file, so the branch as a whole did not change it. Up to the commit of the walk it did, and that is what is opened.</summary>
    [Theory]
    [InlineData("host.review(null, null);")]
    [InlineData("var p = gmScreen(2, 'w.ts'); press(p); release(p); press(p); release(p);")]
    public void The_review_during_the_walk_compares_as_at_its_commit(string open)
    {
        var host = Host("host.goLive(); host.goLive(); host.previous();");
        Press(host, 1);
        host.Run(NewCommit.Replace("A far/away.ts", "D w.ts")).Go(9000);
        Assert.Equal("c4 5", host.Text("last().moment.sha + ' ' + last().stepCount"));
        host.Run(open).Go(1000);
        Assert.Equal("1 c4 w.ts branch", host.Text("[named('OnReview').length, named('OnReview')[0].sha, named('OnReview')[0].path, named('OnReview')[0].comparison].join(' ')"));
    }

    [Theory]
    [InlineData("host.goLive();")]
    [InlineData("key('l');")]
    [InlineData("host.setFollowing(false); host.setFollowing(true);")]
    public void A_new_commit_does_not_take_the_camera_away_until_the_walk_ends(string end)
    {
        var host = Host("gmList('files', 30); host.goLive(); host.setPending([list(1, 3, ['M a/z.cs @ 11'])]);");
        Assert.StartsWith("now c4 a/z.cs", Press(host, 1));
        host.Run($$"""
            var at = JSON.stringify(drawing.at), row = last().outlineFollow.number;
            var next = gmData('g2', {{Commits}}, 1000), more = gmData('g2', {{Commits}}.map(function (r) { if (r.id === 2) r.commits.push({ sha: 'c5', at: 9000, files: ['A far/away.ts'] }); return r; }), 1000);
            more.manifest.repositories.forEach(function (r, i) { r.tipSha = ['c3', 'c5'][i]; });
            server.data = more; host.load();
            """).Go(9000);
        Assert.Equal("c5 true true", host.Text("[last().moment.sha, JSON.stringify(drawing.at) === at, last().outlineFollow.number === row].join(' ')"));
        // While something is not committed the camera stays with that.
        host.Run("host.setPending([list(1, 4, [])]);").Go(500).Run(end).Go(6000);
        Assert.Equal("false away.ts", host.Text("(JSON.stringify(drawing.at) === at) + ' ' + gmGoal()"));
        Assert.True(host.Is("isInView(2, 'far/away.ts')"));
    }

    [Fact]
    public void Alt_with_an_arrow_walks_and_an_arrow_alone_moves_the_map()
    {
        var host = Host("host.goTo(1, 'c1');").Run("key('ArrowDown', null, { altKey: true });").Go(3000);
        Assert.Equal("Paused c1 a/b/c.cs first", host.Text("where()"));
        host.Run("key('ArrowDown', null, { altKey: true }); key('ArrowDown', null, { altKey: true }); key('ArrowUp', null, { altKey: true });").Go(3000);
        Assert.Equal("Paused c1 a/z.cs", host.Text("where()"));
        host.Run("key('ArrowDown');").Go(1000);
        Assert.Equal("Paused c1 a/z.cs not following", host.Text("where()"));
        // In a field the keys are those of the field.
        host.Run("key('ArrowDown', Object.assign(gmElement('input'), { closest: function (s) { return s.indexOf('input') >= 0 ? this : null; } }), { altKey: true });").Go(1000);
        Assert.StartsWith("Paused c1 a/z.cs", host.Text("where()"));
    }

    [Fact]
    public void The_search_stays_as_it_is()
    {
        var host = Host("host.goTo(1, 'c1'); host.search('z.cs');");
        Press(host, 1);
        Assert.Equal("z.cs -1 1", host.Text("last().search.text + ' ' + last().search.index + ' ' + last().search.total"));
        Assert.Equal("a/b/c.cs", host.Text("last().selection.path"));
    }

    [Fact]
    public void In_the_list_of_commits_the_commit_comes_into_view()
    {
        var host = Host("gmList('commits', 30); host.goTo(1, 'c1');");
        Press(host, 1, 5);
        Assert.Equal("c3", host.Text("host.commits(last().outlineFollow.row, 1).rows[0].sha"));
    }
}
