namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>In Live the outline follows what is saved and not committed, by the rules of the camera (<c>activity-host.js</c>).</summary>
public sealed class ActivityOutlineSavesScriptTests
{
    private const string Data = """
        (window.gmSaves = function (generation, more) {
            var data = gmData(generation, [
                { id: 1, name: 'api', dependsOn: [], commits: [{ sha: 'a1', at: 1000, files: ['A src/a.cs', 'A docs/b.md', 'A test/c.cs'] }] },
                { id: 2, name: 'web', dependsOn: [], commits: [{ sha: 'w1', at: 2000, files: ['A pages/p.ts'] }].concat(more || []) }], 1000);
            data.manifest.repositories.forEach(function (r) { r.tipSha = r.id === 1 ? 'a1' : more ? more[more.length - 1].sha : 'w1'; });
            return data;
        })
        """;

    private static HostScripts Host()
    {
        var host = new HostScripts(Data + "('g1')").Run("""
            var lists = {}, number = 0, hand = 0;
            server.change = function (url) { var id = /activity\/pending\/(\d+)$/.exec(url); return !id ? null : lists[id[1]] ? { status: 200, body: lists[id[1]] } : { status: 404, body: {} }; };
            var known = {};
            /** These files of a repository are not committed now, and one that never changes. */
            function save(id, version, files, head) {
                files = [id === 1 ? 'M test/c.cs' : 'A zz.ts'].concat(files);
                lists[id] = { contextId: 1, repositoryId: id, state: 'Known', version: String(version), headSha: head || (id === 1 ? 'a1' : 'w1'), count: files.length, entries: files.map(function (f) {
                    return { path: f.slice(2), oldPath: null, kind: f[0], isStaged: false, isChanged: true, isConflicted: false, stamp: '1-1' }; }) };
                known[id] = { repositoryId: id, count: files.length, state: 'Known', version: String(version) };
                host.setPending([known[1], known[2]].filter(function (k) { return k; }));
            }
            function goal() { return !last().outlineFollow || last().outlineFollow.number === number ? 'the same' : gmGoal(); }
            function mark() { number = last().outlineFollow ? last().outlineFollow.number : 0; }
            """).Open(9000).Run("host.goLive(); host.goLive(); gmList('files', 30); save(1, 3, []); save(2, 3, []);").Go(9000).Run("mark();");
        return host;
    }

    [Fact]
    public void A_saved_file_comes_into_view_and_only_its_own_folders_close_again()
    {
        var host = Host().Run("host.toggleOutline(1, ''); host.toggleOutline(1, 'docs');").Go(4000).Run("save(1, 4, ['A src/new.cs']);").Go(1000);
        Assert.Equal("new.cs", host.Text("goal()"));
        Assert.Contains("2 b.md", host.Text("gmRows()"));
        // Later others: src is closed again after the last targets, and docs, which the person opened, is not.
        for (var i = 5; i < 9; i++)
            host.Run($"save(2, {i}, ['A pages/n{i}.ts']);").Go(21000);
        Assert.Equal("n8.ts", host.Text("goal()"));
        Assert.DoesNotContain("new.cs", host.Text("gmRows()"));
        Assert.Contains("2 b.md", host.Text("gmRows()"));
    }

    [Fact]
    public void Two_movements_are_four_seconds_apart_and_the_newest_file_wins()
    {
        var host = Host().Run("save(1, 4, ['M src/a.cs']);").Go(500);
        Assert.Equal("a.cs", host.Text("goal()"));
        host.Run("mark(); save(1, 5, ['M src/a.cs', 'M docs/b.md']);").Go(500).Run("save(2, 4, ['M pages/p.ts']);").Go(2000);
        Assert.Equal("the same", host.Text("goal()"));
        host.Go(3000);
        Assert.Equal("p.ts", host.Text("goal()"));
        Assert.Equal(1, host.Number("last().outlineFollow.number - number"));
    }

    [Fact]
    public void A_commit_goes_first_and_the_saves_come_after_it()
    {
        // The second save waits for its time when the commit comes.
        var host = Host().Run("save(1, 4, ['M src/a.cs']);").Go(1000).Run("mark(); save(1, 5, ['M src/a.cs', 'A src/new.cs']); server.data = window.gmSaves('g2', [{ sha: 'w2', at: 3000, files: ['A pages/q.ts'] }]); host.load(); var seen = [];");
        for (var i = 0; i < 60; i++)
            host.Go(200).Run("var g = goal(); if (g !== 'the same' && seen[seen.length - 1] !== g) seen.push(g);");
        Assert.Equal("q.ts, new.cs", host.Text("seen.join(', ')"));
    }

    [Theory]
    [InlineData("root.fire('pointermove', { target: world.outline, clientX: ++hand, clientY: 5 });", "")] // a hand in the list
    [InlineData("host.setFollowing(false);", "host.setFollowing(true);")]
    [InlineData("page.hidden = true; page.fire('visibilitychange', {});", "page.hidden = false; page.fire('visibilitychange', {});")]
    public void What_was_saved_long_ago_moves_nothing(string away, string back)
    {
        var host = Host().Run("save(1, 4, ['M src/a.cs']);").Go(500).Run("mark(); save(1, 5, ['M src/a.cs', 'M docs/b.md']);").Go(500);
        for (var i = 0; i < 25; i++)
            host.Run(away).Go(1000);
        Assert.Equal("the same", host.Text("goal()"));
        host.Run("mark();" + back).Go(9000);
        Assert.DoesNotContain("b.md", host.Text("goal()"));
    }

    [Fact]
    public void While_the_person_goes_from_file_to_file_it_stays()
    {
        var host = Host().Run("host.stepFile(1);").Go(4500).Run("mark(); save(1, 4, ['M src/a.cs']);").Go(6000);
        Assert.Equal("the same", host.Text("goal()"));
        // The choice of the person ends that, and what came meanwhile does not take the list away from it.
        host.Run(ClickNear).Go(9000);
        Assert.Equal("p.ts", host.Text("goal()"));
        Assert.True(host.Is("last().isFollowing"));

        // Without a choice following goes on, as the camera does: to the commit, and then to what was saved meanwhile.
        host = Host().Run("host.stepFile(1);").Go(4500).Run("mark(); save(1, 4, ['A src/new.cs']);").Go(2000);
        Assert.Equal("the same", host.Text("goal()"));
        host.Run("host.goLive();").Go(9000);
        Assert.Equal("new.cs", host.Text("goal()"));
    }

    private const string Click = "var at = gmScreen(1, 'test/c.cs'); press(at); release(at);", ClickNear = "var at = gmScreen(2, 'pages/p.ts'); press(at); release(at);"; // near: where the walk took the camera

    /// <summary>What was saved before the choice of the person does not take the outline away from it, and what is saved later does.</summary>
    [Theory]
    [InlineData("", Click, "c.cs")]
    [InlineData("host.stepFile(1);", ClickNear, "p.ts")]
    [InlineData("", "host.visit(1, 'test/c.cs');", "the same")] // a row of the outline is in view already
    public void A_save_that_waits_ends_with_a_choice(string walk, string choose, string goal)
    {
        var host = Host().Run("save(1, 4, ['M src/a.cs']);").Go(1000).Run("save(1, 5, ['M src/a.cs', 'M docs/b.md']);").Go(200);
        if (walk.Length > 0)
            host.Run(walk).Go(4500);
        host.Run("mark(); " + choose).Go(9000);
        Assert.Equal(goal, host.Text("goal()"));
        Assert.True(host.Is("last().isFollowing"));
        Assert.EndsWith(goal == "p.ts" ? goal : "c.cs", host.Text("last().selection.path"), StringComparison.Ordinal);
        host.Run("mark(); save(1, 6, ['M src/a.cs', 'M docs/b.md', 'A src/new.cs']);").Go(5000);
        Assert.Equal("new.cs", host.Text("goal()"));
    }

    /// <summary>A press of the walk is no new choice: only its start drops what waits.</summary>
    [Fact]
    public void What_was_saved_during_the_walk_comes_after_the_commit_also_after_another_press()
    {
        var host = Host().Run("host.stepFile(1);").Go(1000).Run("save(1, 4, ['A src/new.cs']);").Go(1000).Run("host.stepFile(1);").Go(1000).Run("mark(); host.goLive(); var seen = [];");
        for (var i = 0; i < 50; i++)
            host.Go(200).Run("var g = goal(); if (g !== 'the same' && seen[seen.length - 1] !== g) seen.push(g);");
        Assert.Equal("p.ts, new.cs", host.Text("seen.join(', ')"));
    }

    /// <summary>The selection of before the search comes back by itself, and is no choice.</summary>
    [Fact]
    public void The_end_of_a_search_keeps_what_waits()
    {
        var host = Host().Run("host.visit(1, 'test/c.cs');").Go(1000).Run("save(1, 4, ['M src/a.cs']);").Go(1000).Run("save(1, 5, ['M src/a.cs', 'M docs/b.md']);").Go(200);
        host.Run("mark(); host.search('c.cs');").Go(200).Run("host.search('');").Go(9000);
        Assert.Equal("b.md", host.Text("goal()"));
    }

    [Fact]
    public void A_search_opens_nothing_for_a_file_that_was_not_found()
    {
        var host = Host().Run("host.search('b.md');").Go(5000).Run("mark(); var rows = gmRows(); save(1, 4, ['M src/a.cs']);").Go(6000);
        Assert.Equal("the same", host.Text("goal()"));
        Assert.True(host.Is("gmRows() === rows"));
        host.Run("save(1, 5, ['M src/a.cs', 'M docs/b.md']);").Go(6000);
        Assert.Equal("b.md", host.Text("goal()"));
    }

    [Fact]
    public void At_rest_it_asks_for_nothing()
    {
        var host = Host().Run("save(1, 4, ['M src/a.cs']);").Go(30000).Run("var reports = calls.length;").Go(60000);
        Assert.True(host.Is("calls.length === reports && world.frames.size === 0"));
    }
}
