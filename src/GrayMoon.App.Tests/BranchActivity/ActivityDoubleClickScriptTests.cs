namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// A double click on a file: the camera goes to it, and when it is there already the review opens. <c>activity-camera.js</c> says what "there" is, and
/// <c>activity-host.js</c> what is opened.
/// </summary>
[Trait("Category", "BranchActivityScript")]
public sealed class ActivityDoubleClickScriptTests
{
    // What is close enough.

    private const string Views = """
        function gmBox(x, y, r) { return { left: x - r, top: y - r, right: x + r, bottom: y + r }; }
        // A camera at rest over a large map, with 190 pixels at the right covered; a file at (0, 0) in a frame of 90 around it.
        var frame = gmBox(0, 0, 90), file = gmBox(0, 0, 4);
        function gmAt(view) { var c = C.create({ width: 1000, height: 700, insets: { right: 190 } }); C.setWorld(c, gmBox(0, 0, 3000), 0); C.restore(c, view, false); return c; }
        var wish = C.frame(gmAt({ cx: 0, cy: 0, k: 1 }), frame);
        function close(cx, cy, k) { return C.isClose(gmAt({ cx: cx, cy: cy, k: k }), frame, file); }
        """;

    [Fact]
    public void A_file_is_close_from_four_fifths_of_its_frame_on_and_also_when_the_person_is_nearer()
    {
        var scripts = PlaybackScripts.Create().Run(Views);
        Assert.True(scripts.Is("wish.k > 1"));
        Assert.Equal([false, true, true, true], scripts.Get<bool[]>("[0.79, 0.81, 1, 3].map(function (share) { return close(wish.cx, wish.cy, wish.k * share); })"));
    }

    [Fact]
    public void All_of_it_has_to_be_where_nothing_covers_it()
    {
        // At k = 2 the file is 8 pixels in radius: from the left border, to the 190 covered pixels, from the top and to the bottom.
        var scripts = PlaybackScripts.Create().Run(Views).Run("function on(x, y) { return close((500 - x) / 2, (350 - y) / 2, 2); }");
        Assert.Equal([true, false, true, false, true, false, true, false], scripts.Get<bool[]>("[on(9, 300), on(7, 300), on(801, 300), on(803, 300), on(400, 9), on(400, 7), on(400, 691), on(400, 693)]"));
    }

    [Fact]
    public void On_the_way_there_it_is_not_close_yet()
    {
        var scripts = PlaybackScripts.Create().Run(Views).Run("""
            var c = gmAt({ cx: 2000, cy: 0, k: 0.3 }), t = 0, log = [C.isClose(c, frame, file)];
            C.focus(c, frame, t); log.push(C.isClose(c, frame, file));
            // The view is good enough before the camera is at rest.
            while (C.update(c, t += 16).moving) if (C.isClose(c, frame, file)) log.push('too early');
            log.push(C.isClose(c, frame, file));
            """);
        Assert.Equal("[false,false,true]", scripts.Text("JSON.stringify(log)"));
    }

    /// <summary>Otherwise a double click would send the camera to where it is, again and again.</summary>
    [Fact]
    public void After_the_camera_went_there_it_is_always_close()
    {
        var scripts = PlaybackScripts.Create().Run(Views).Run("""
            var random = gmRandom(11), missed = [], count = 0;
            function some(from, to) { return from + (to - from) * random(); }
            for (var i = 0; i < 400; i++) {
                // From a window of a few pixels to a large one, covered in part or nearly whole; maps smaller than the frame and very wide ones; files at the rim.
                var w = some(3, i % 3 ? 2500 : 60), h = some(3, i % 5 ? 1400 : 40), size = Math.exp(some(2, 10)), x = some(-size, size), y = i % 2 ? size : some(-size, size), r = some(4, 95);
                var c = C.create({ width: w, height: h, insets: { right: some(0, w), left: i % 7 ? 0 : some(0, w), top: some(0, h / 2) } }), target = gmBox(x, y, some(0.5, Math.min(4, r))), around = gmBox(x, y, r), t = 1000;
                C.setWorld(c, gmBox(0, 0, size), 0);
                if (i % 4 === 0) C.setReducedMotion(c, true);
                C.zoomAt(c, w / 2, h / 2, Math.exp(some(-3, 3)));
                C[i % 2 ? 'look' : 'focus'](c, around, t);
                while (C.update(c, t += 16).moving) count++;
                if (!C.isClose(c, around, target)) missed.push([i, w, h, size, r].join(' '));
            }
            """);
        Assert.Equal([], scripts.Get<string[]>("missed"));
        Assert.True(scripts.Is("count > 1000"));
    }

    // What is opened.

    /// <summary>Live at the end: 'both.cs' changes in both commits, 'first.cs' only in the first, 'gone.cs' and 'came.cs' are deleted, 'back.cs' is as at the start again.</summary>
    private static HostScripts Host(string more = "") => new HostScripts("""
        gmData('g', [
            { id: 1, name: 'api', commits: [
                { sha: 'a1', at: 10, files: ['A src/both.cs', 'M src/first.cs', 'A src/came.cs', 'M src/back.cs', 'M src/old.cs'] },
                { sha: 'a2', at: 20, files: ['M src/both.cs', 'D src/gone.cs', 'D src/came.cs', 'U src/back.cs', 'R src/old.cs > src/new.cs'] },
                { sha: 'a3', at: 30, files: ['A src/last.cs', 'D src/first2.cs'] }] },
            { id: 2, name: 'web', commits: [{ sha: 'w1', at: 25, files: ['A pages/web.cs'] }] }])
        """).Run(Clicks + more).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000);

    private const string Clicks = """
            function twice(id, path, more) { var at = gmScreen(id, path); for (var i = 0; i < 2; i++) { press(at, more); release(at, more); } }
            /** The camera goes to the file. Then it is there. */
            function go(id, path) { host.select(id, path); }
            function opened() { return named('OnReview').map(function (r) { return [r.repositoryId, r.sha, r.stepIndex, r.path, r.comparison, r.generation].join(' '); }).join(', '); }
            """;

    [Fact]
    public void The_first_double_click_goes_there_and_the_next_one_opens_the_review()
    {
        var host = Host().Run("go(1, 'src/last.cs');").Go(3000).Run("host.fit();").Go(3000).Run("host.zoom(-1);").Go(1000);
        host.Run("var k = drawing.at.k; go(1, 'src/last.cs');").Go(3000).Run("host.zoom(-1); host.zoom(-1); var before = drawing.at.k;").Go(500);

        host.Run("twice(1, 'src/last.cs');").Go(100);
        Assert.Equal("", host.Text("opened()"));
        // The camera is still on its way.
        host.Run("twice(1, 'src/last.cs');").Go(5000);
        Assert.Equal("", host.Text("opened()"));

        host.Run("twice(1, 'src/last.cs');").Go(1000);
        Assert.Equal("1 a3 3 src/last.cs branch g", host.Text("opened()"));
        Assert.Equal("src/last.cs", host.Text("last().selection.path"));
    }

    [Theory]
    [InlineData("a3", 1, "src/last.cs", "1 a3 3 src/last.cs commit g")]
    [InlineData("a3", 1, "src/both.cs", "1 a3 3 src/both.cs branch g")]
    [InlineData("a3", 1, "src/gone.cs", "1 a3 3 src/gone.cs branch g")] // deleted before
    [InlineData("a3", 2, "pages/web.cs", "2 w1 2 pages/web.cs branch g")] // the last commit of its own repository
    [InlineData("a3", 1, "src/came.cs", "")] // added and removed again: it is not in the list of the branch
    [InlineData("a3", 1, "src/back.cs", "")]
    [InlineData("a2", 1, "src/both.cs", "1 a2 1 src/both.cs commit g")]
    [InlineData("a2", 1, "src/came.cs", "1 a2 1 src/came.cs commit g")]
    [InlineData("a2", 1, "src/old.cs", "1 a2 1 src/new.cs commit g")] // renamed in this commit: its row has the new path
    [InlineData("a2", 1, "src/first.cs", "1 a2 1 src/first.cs branch g")]
    [InlineData("a2", 2, "pages/web.cs", "")] // no commit up to here
    public void With_this_commit_the_shown_commit_decides_what_is_compared(string commit, int repositoryId, string path, string expected)
    {
        var host = Host().Run($"host.goTo(1, '{commit}'); host.setShowsCommit(true); go({repositoryId}, '{path}');").Go(5000).Run($"var was = last().moment.sha; twice({repositoryId}, '{path}');").Go(3000);
        Assert.Equal(expected, host.Text("opened()"));
        Assert.True(host.Is("last().moment.sha === was"));
        Assert.True(host.Is("last().showsCommit"));
    }

    /// <summary>The review shows what the map shows. What the branch as a whole did not change can only be seen in its commit.</summary>
    [Theory]
    [InlineData("a3", "src/last.cs", "1 a3 3 src/last.cs branch g")]
    [InlineData("a2", "src/both.cs", "1 a2 1 src/both.cs branch g")]
    [InlineData("a2", "src/came.cs", "1 a2 1 src/came.cs commit g")] // added before and removed now
    [InlineData("a2", "src/back.cs", "1 a2 1 src/back.cs commit g")]
    [InlineData("a3", "src/came.cs", "")]
    public void With_the_branch_up_to_here_the_review_is_about_the_branch(string commit, string path, string expected)
    {
        var host = Host().Run($"host.goTo(1, '{commit}'); go(1, '{path}');").Go(5000).Run($"var was = last().moment.sha; twice(1, '{path}');").Go(3000);
        Assert.Equal(expected, host.Text("opened()"));
        Assert.True(host.Is("last().moment.sha === was"));
    }

    [Theory]
    [InlineData(true, "src/last.cs", "1 a3 3 src/last.cs commit g")]
    [InlineData(true, "src/both.cs", "1 a3 3 src/both.cs branch g")]
    [InlineData(true, null, "1 a3 3  commit g")]
    [InlineData(false, "src/last.cs", "1 a3 3 src/last.cs branch g")]
    [InlineData(false, null, "1 a3 3  branch g")]
    public void The_button_opens_with_the_same_choice(bool showsCommit, string? path, string expected)
    {
        var host = Host().Run($"host.pause(); host.setShowsCommit({(showsCommit ? "true" : "false")});").Go(500);
        if (path is not null)
            host.Run($"go(1, '{path}');").Go(3000);
        host.Run("host.review(null, null);").Go(500);
        Assert.Equal(expected, host.Text("opened()"));
    }

    /// <summary>For a selected file the button does what a double click does. One without anything to review leaves the commit.</summary>
    [Theory]
    [InlineData("a2", 1, "src/old.cs", "1 a2 1 src/new.cs commit g")] // renamed in this commit
    [InlineData("a2", 1, "src/first.cs", "1 a2 1 src/first.cs branch g")]
    [InlineData("a3", 2, "pages/web.cs", "2 w1 2 pages/web.cs branch g")] // of another repository
    [InlineData("a3", 1, "src/came.cs", "1 a3 3  commit g")] // in neither list
    [InlineData("a3", 1, "src", "1 a3 3  commit g")] // a folder
    public void The_button_opens_what_a_double_click_on_the_file_opens(string commit, int repositoryId, string path, string expected)
    {
        var host = Host().Run($"host.goTo(1, '{commit}'); host.setShowsCommit(true); go({repositoryId}, '{path}');").Go(5000).Run("var was = last().moment.sha; host.review(null, null);").Go(1000);
        Assert.Equal(expected, host.Text("opened()"));
        Assert.True(host.Is("last().moment.sha === was && last().playback.state === 'Paused'"));
    }

    /// <summary>In Live the changes that are not committed come first. The review of them has no commit, and the map stays live behind it.</summary>
    [Theory]
    [InlineData("src/both.cs", "src/both.cs")]
    [InlineData("src/new file.cs", "src/new file.cs")] // no commit has it
    [InlineData("src/last.cs", "src/later.cs")] // renamed and not committed: the list has the new path
    [InlineData("src/later.cs", "src/later.cs")]
    [InlineData("src/new.cs", "")] // nothing uncommitted: as before
    public void A_file_with_uncommitted_changes_opens_these(string path, string expected)
    {
        var host = Host(Uncommitted).Run("save('Known');").Go(6000).Run($"go(1, '{path}');").Go(5000).Run("twiceSelected();").Go(1000);
        var one = "{\"generation\":null,\"stepIndex\":null,\"repositoryId\":1,\"sha\":\"\",\"path\":\"" + expected + "\",\"comparison\":\"commit\",\"isUncommitted\":true,\"closed\":null}";
        if (expected == "") { Assert.Equal("1 a3 3 src/new.cs branch g", host.Text("opened()")); return; }
        Assert.Equal(one, host.Text("JSON.stringify(named('OnReview')[0])"));
        Assert.Equal("Live", host.Text("last().playback.state"));
        // Enter and the button lead to the list where the person can work with it.
        host.Run("key('Enter'); host.review(null, null);").Go(500);
        Assert.Equal($"1 {expected}|1 {expected}", host.Text("named('OnChanges').map(function (c) { return c.repositoryId + ' ' + c.path; }).join('|')"));
        Assert.Equal(1, host.Number("named('OnReview').length"));
    }

    [Theory]
    [InlineData("host.previous();", "1 a2 1 src/both.cs branch g")] // an earlier moment
    [InlineData("save('TooMany');", "1 a3 3 src/both.cs branch g")] // nobody knows the files any more
    public void Without_a_list_that_counts_now_the_commits_are_reviewed(string act, string expected)
    {
        var host = Host(Uncommitted).Run("save('Known');").Go(6000).Run($"{act} go(1, 'src/both.cs');").Go(500).Run("if (last().moment.sha === 'w1') host.previous(); go(1, 'src/both.cs');").Go(5000).Run("twice(1, 'src/both.cs');").Go(1000);
        Assert.Equal(expected, host.Text("opened()"));
    }

    private const string Uncommitted = """
        server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.id === 1 ? 'a3' : 'w1'; });
        var version = 1, files = [['src/both.cs', 'M', null], ['src/new file.cs', 'A', null], ['src/later.cs', 'R', 'src/last.cs']];
        server.change = function (url) {
            return !/activity\/pending\/1$/.test(url) ? null : { status: 200, body: { contextId: 1, repositoryId: 1, state: 'Known', version: String(version), headSha: 'a3', count: files.length,
                entries: files.map(function (f) { return { path: f[0], oldPath: f[2], kind: f[1], isStaged: false, isChanged: true, isConflicted: false, stamp: null }; }) } };
        };
        /** Where the ring of the selected file is: the data of the server does not know a new one. */
        function twiceSelected() { var r = drawing.list.rings, t = drawing.at, at = { x: r.x[0] * t.k + t.x, y: r.y[0] * t.k + t.y }; for (var i = 0; i < 2; i++) { press(at); release(at); } }
        function save(state) { host.setPending([{ repositoryId: 1, count: files.length, state: state, version: String(++version) }]); }
        """;

    /// <summary>'one' became 'two' and then 'three'. In the list of the branch only the newest path is left. 'three' is renamed once more only later.</summary>
    [Theory]
    [InlineData("a4", "src/one.cs", "1 a4 3 src/three.cs branch g")]
    [InlineData("a4", "src/two.cs", "1 a4 3 src/three.cs branch g")]
    [InlineData("a4", "src/three.cs", "1 a4 3 src/three.cs branch g")]
    [InlineData("a3", "src/one.cs", "1 a3 2 src/three.cs commit g")]
    [InlineData("a2", "src/one.cs", "1 a2 1 src/two.cs commit g")]
    [InlineData("a5", "src/one.cs", "1 a5 4 src/four.cs commit g")]
    [InlineData("a6", "src/one.cs", "1 a6 5 src/one.cs commit g")] // another file has the old path now
    [InlineData("a6", "src/two.cs", "1 a6 5 src/four.cs branch g")]
    [InlineData("a7", "src/three.cs", "1 a7 6 src/four.cs commit g")] // and in the end it was deleted
    public void A_file_that_was_renamed_away_opens_with_its_newest_path(string commit, string path, string expected)
    {
        var host = new HostScripts("""
            gmData('g', [{ id: 1, name: 'api', commits: [
                { sha: 'a1', at: 10, files: ['A src/one.cs'] }, { sha: 'a2', at: 20, files: ['R src/one.cs > src/two.cs'] }, { sha: 'a3', at: 30, files: ['R src/two.cs > src/three.cs'] },
                { sha: 'a4', at: 40, files: ['A src/other.cs'] }, { sha: 'a5', at: 50, files: ['R src/three.cs > src/four.cs'] }, { sha: 'a6', at: 60, files: ['A src/one.cs'] }, { sha: 'a7', at: 70, files: ['D src/four.cs'] }] }])
            """).Run(Clicks).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000).Run($"host.setShowsCommit(true); host.goTo(1, '{commit}'); go(1, '{path}');").Go(5000).Run($"twice(1, '{path}');").Go(3000);
        Assert.Equal(expected, host.Text("opened()"));
    }

    [Fact]
    public void The_map_says_what_a_double_click_does_while_the_pointer_is_over_a_file_that_is_close()
    {
        var host = Host().Run("go(1, 'src/last.cs');").Go(5000).Run("function title() { return parts.stage.title || ''; } var at = gmScreen(1, 'src/last.cs'); move(at);").Go(100);
        Assert.Equal("Double-click to review", host.Text("title()"));
        Assert.Equal(0, host.Number("world.frames.size"));
        // On the empty map, and after the pointer has left.
        host.Run("move({ x: 4, y: 4 });").Go(100);
        Assert.Equal("", host.Text("title()"));
        host.Run("move(at);").Go(100).Run("parts.stage.fire('pointerleave', point(at));").Go(100);
        Assert.Equal("", host.Text("title()"));
        // By touch there is no pointer over it.
        host.Run("move(at, { pointerType: 'touch' });").Go(100);
        Assert.Equal("", host.Text("title()"));

        // The map moves below the pointer.
        host.Run("move(at);").Go(100).Run("host.fit();").Go(3000);
        Assert.Equal("", host.Text("title()"));
        // On the way to a file it is not close yet, and then the file comes below the pointer that rests.
        host.Run("move({ x: 500, y: 350 }); go(1, 'src/last.cs');").Go(5000).Run("var late = gmScreen(1, 'src/last.cs'); move(late); host.zoom(-1); host.zoom(-1); host.zoom(-1);").Go(3000);
        Assert.Equal("", host.Text("title()"));
        // While a button is down.
        host.Run("go(1, 'src/last.cs');").Go(5000).Run("late = gmScreen(1, 'src/last.cs'); move(late);").Go(100);
        Assert.Equal("Double-click to review", host.Text("title()"));
        host.Run("press(late); move({ x: late.x + 1, y: late.y });").Go(100);
        Assert.Equal("", host.Text("title()"));
    }

    [Fact]
    public void A_file_that_has_nothing_to_review_promises_nothing()
    {
        var host = Host().Run("go(1, 'src/back.cs');").Go(5000).Run("move(gmScreen(1, 'src/back.cs'));").Go(100);
        Assert.Equal("", host.Text("parts.stage.title || ''"));
    }

    [Fact]
    public void The_playback_waits_only_when_the_review_opens()
    {
        var host = Host().Run("host.goTo(1, 'a1'); go(1, 'src/both.cs');").Go(5000).Run("host.play(); twice(1, '');").Go(32);
        Assert.Equal("Playing", host.Text("last().playback.state"));
        Assert.Equal("", host.Text("opened()"));

        host = Host().Run("host.goTo(1, 'a1'); go(1, 'src/both.cs');").Go(5000).Run("host.play(); twice(1, 'src/both.cs');").Go(1000);
        Assert.Equal("Paused 1 a1 0 src/both.cs branch g", host.Text("last().playback.state + ' ' + opened()"));
    }

    [Theory]
    [InlineData("twice(1, '');")] // a repository
    [InlineData("twice(1, 'src/both.cs', { pointerType: 'touch' });")]
    [InlineData("twice(1, 'src/both.cs', { pointerType: 'pen' });")]
    [InlineData("var at = gmScreen(1, 'src/both.cs'); press(at); release(at);")]
    public void Only_the_mouse_on_a_file_opens_the_review(string act)
    {
        var host = Host().Run("go(1, 'src/both.cs');").Go(5000).Run(act).Go(3000);
        Assert.Equal("", host.Text("opened()"));
    }
}
