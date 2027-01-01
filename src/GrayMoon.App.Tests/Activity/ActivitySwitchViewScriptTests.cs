namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// What the map does with the other views of the page (<c>activity-host.js</c>): the file and the folders that it takes over and gives away, and the clicks on a
/// row that go to a file and back to the whole map.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ActivitySwitchViewScriptTests
{
    private const string Data = """
        gmData('g1', [
            { id: 1, name: 'api', dependsOn: [], commits: [
                { sha: 'a1', at: 1000, files: ['A src/core/one.cs', 'A src/core/two.cs', 'A docs/guide.md'] },
                { sha: 'a2', at: 2000, files: ['M src/core/one.cs', 'A src/web/page.ts'] },
                { sha: 'a3', at: 3000, files: ['M docs/guide.md'] }] },
            { id: 2, name: 'web', dependsOn: [], commits: [{ sha: 'w1', at: 4000, files: ['A pages/home.ts'] }] }], 1000)
        """;

    private const string Helpers = """
        function closed(i) { var c = named('OnReview')[i || 0].closed; return c && c.map(function (f) { return f.repositoryId + ':' + f.path; }).join(', '); }
        function review(i) { var r = named('OnReview')[i || 0]; return [r.repositoryId, r.sha, r.path, r.comparison].join(' '); }
        /** The whole map or a file, by the zoom that the camera has when it is there. */
        function lens() { return drawing.at.k > 1.2 * whole ? 'file' : 'whole'; }
        var whole = 0, shownFiles = [];
        function show(id, path, isUncommitted, isAsked) { Promise.resolve(host.showFile(id, path, isUncommitted, isAsked)).then(function (is) { shownFiles.push(is); }); }
        var changed = [{ path: 'new/reader.h', oldPath: null, kind: 'A', isStaged: false, isChanged: true, isConflicted: false }];
        server.data.manifest.repositories.forEach(function (r, i) { r.tipSha = ['a3', 'w1'][i]; });
        server.change = function (url) { return !/activity\/pending\/2$/.exec(url) ? null : server.isSlow ? 'never' : { status: 200, body: { contextId: 1, repositoryId: 2, state: 'Known', version: server.version || '3', headSha: 'w1', count: changed.length, entries: changed } }; };
        function save(version) { server.version = version; host.setPending([{ repositoryId: 2, count: 1, state: 'Known', version: version }]); }
        """;

    /// <summary>Paused at the newest commit, with the outline in the page and the whole map in view.</summary>
    private static HostScripts Host(string data = Data) => new HostScripts(data).Run(Helpers).Open()
        .Run("host.setSpeed(2);").Go(8600).Run("host.last(); host.previous(); host.setFollowing(false); gmList('files', 30); host.fit();").Go(3000).Run("whole = drawing.at.k;");

    // The clicks on a row.

    [Theory]
    [InlineData("1, 'src/core/one.cs'")]
    [InlineData("1, 'src/core'")]
    [InlineData("2, ''")]
    public void Each_click_on_the_same_row_goes_to_it_and_to_the_whole_map_in_turn(string row)
    {
        var host = Host();
        var seen = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            host.Run($"var was = JSON.stringify(drawing.at); host.visit({row});").Go(3000);
            seen.Add(host.Text("(JSON.stringify(drawing.at) !== was) + ' ' + (Math.abs(drawing.at.k - whole) < 1e-6 ? 'whole' : 'near')"));
            Assert.True(host.Is("last().selection !== null"));
        }

        Assert.Equal(["true near", "true whole", "true near", "true whole"], seen);
    }

    [Fact]
    public void Another_file_is_always_gone_to_and_the_first_one_then_too()
    {
        var host = Host().Run("host.visit(1, 'src/core/one.cs');").Go(3000).Run("host.visit(2, 'pages/home.ts');").Go(3000);
        Assert.Equal("file pages/home.ts", host.Text("lens() + ' ' + last().selection.path"));
        host.Run("host.visit(1, 'src/core/one.cs');").Go(3000);
        Assert.Equal("file src/core/one.cs", host.Text("lens() + ' ' + last().selection.path"));
    }

    /// <summary>The camera still goes to the file: that counts as being there.</summary>
    [Fact]
    public void Two_quick_clicks_end_at_the_whole_map()
    {
        var host = Host().Run("host.visit(1, 'src/core/one.cs');").Go(50).Run("host.visit(1, 'src/core/one.cs');").Go(3000);
        Assert.Equal("whole src/core/one.cs", host.Text("lens() + ' ' + last().selection.path"));
    }

    [Theory]
    [InlineData("host.zoom(1);")]
    [InlineData("key('ArrowLeft');")]
    [InlineData("host.fit();")]
    public void After_the_person_moved_the_map_the_click_goes_to_the_file(string move)
    {
        var host = Host().Run("host.visit(1, 'src/core/one.cs');").Go(3000).Run("var there = [drawing.at.k, drawing.at.x, drawing.at.y];" + move).Go(3000);
        Assert.False(host.Is("Math.abs(drawing.at.x - there[1]) < 1"));
        host.Run("host.visit(1, 'src/core/one.cs');").Go(3000);
        Assert.True(host.Is("Math.abs(drawing.at.k - there[0]) < 1e-3 && Math.abs(drawing.at.x - there[1]) < 1 && Math.abs(drawing.at.y - there[2]) < 1"));
    }

    /// <summary>The numbers of the files are others in new data: the click is still the second one on this file, when the file is where it was.</summary>
    [Fact]
    public void New_data_is_no_movement_of_the_map_and_a_file_in_another_place_is_gone_to()
    {
        var host = Host().Run("host.visit(1, 'src/core/one.cs');").Go(3000);
        host.Run("server.data = JSON.parse(JSON.stringify(server.data).replaceAll('g1', 'g2')); host.load();").Go(3000).Run("host.visit(1, 'src/core/one.cs');").Go(3000);
        Assert.Equal("whole", host.Text("lens()"));

        host.Run("host.visit(1, 'src/core/one.cs');").Go(3000);
        host.Run("""
            var f = gmScreen(1, 'src/core/one.cs'); press(f); move({ x: f.x + 40, y: f.y + 30 }); move({ x: f.x + 90, y: f.y + 60 }); release({ x: f.x + 90, y: f.y + 60 });
            """).Go(1000).Run("host.visit(1, 'src/core/one.cs');").Go(3000);
        Assert.Equal("file", host.Text("lens()"));
    }

    /// <summary>The camera goes on following through all of the clicks.</summary>
    [Fact]
    public void While_the_camera_follows_the_clicks_do_the_same()
    {
        var host = Host().Run("host.goTo(1, 'a1'); host.setFollowing(true);").Go(3000);
        host.Run("host.visit(1, 'docs/guide.md');").Go(3000).Run("var near = drawing.at.k; host.visit(1, 'docs/guide.md');").Go(3000);
        Assert.True(host.Is("drawing.at.k < near && last().isFollowing"));
        host.Run("host.visit(1, 'docs/guide.md');").Go(3000);
        Assert.True(host.Is("Math.abs(drawing.at.k - near) < 1e-3 && last().isFollowing"));

    }

    /// <summary>A commit in another repository took the camera away from the file, which stays selected.</summary>
    [Fact]
    public void After_the_history_moved_the_map_the_click_goes_to_the_file()
    {
        var host = Host("""
            gmData('g1', [1, 2].map(function (id) { return { id: id, name: ['api', 'web'][id - 1], dependsOn: [], commits: [
                { sha: 'c' + id, at: 1000 * id, files: gmRange(0, 200).map(function (i) { return 'A d' + i % 9 + '/' + i + '.cs'; }) }, { sha: 'e' + id, at: 10000 * id, files: ['M d1/1.cs'] }] }; }), 1000)
            """).Run("host.goTo(1, 'e1'); host.setFollowing(true);").Go(3000).Run("host.visit(1, 'd1/1.cs');").Go(3000);
        host.Run("var there = [drawing.at.k, drawing.at.x]; host.next();").Go(3000);
        Assert.False(host.Is("Math.abs(drawing.at.x - there[1]) < 1"));
        host.Run("host.visit(1, 'd1/1.cs');").Go(3000);
        Assert.Equal("true true d1/1.cs", host.Text("(Math.abs(drawing.at.k - there[0]) < 1e-3 && Math.abs(drawing.at.x - there[1]) < 1) + ' ' + last().isFollowing + ' ' + last().selection.path"));
    }

    /// <summary>The history plays on: a click does not stop it, and the camera goes on with the next commit.</summary>
    [Fact]
    public void A_click_while_the_history_plays_goes_to_the_file_and_the_history_goes_on()
    {
        var host = Host().Run("host.setSpeed(1); host.replay();").Go(1500).Run("var from = last().playback.state; host.visit(1, 'src/core/one.cs');").Go(48);
        Assert.Equal("Playing Playing true src/core/one.cs", host.Text("from + ' ' + last().playback.state + ' ' + last().isFollowing + ' ' + last().selection.path"));
        host.Go(20_000);
        Assert.True(host.Is("last().playback.atEnd && last().isFollowing"));
    }

    [Fact]
    public void After_the_map_was_opened_again_the_first_click_goes_to_the_file()
    {
        var host = Host().Run("host.visit(1, 'src/core/one.cs');").Go(3000).Run("host.dispose(); gmMount();").Go(3000).Run("host.fit();").Go(3000);
        host.Run("host.visit(1, 'src/core/one.cs');").Go(3000);
        Assert.Equal("file", host.Text("lens()"));
    }

    // A file of another view.

    [Fact]
    public void A_file_that_was_asked_for_is_selected_and_in_the_middle()
    {
        var host = Host().Run("show(1, 'src/web/page.ts', false, true);").Go(3000);
        Assert.Equal("true file src/web/page.ts", host.Text("shownFiles.join() + ' ' + lens() + ' ' + last().selection.path"));
        Assert.Equal("page.ts", host.Text("gmGoal()"));
    }

    /// <summary>The person was at Changes and comes back with the same file: the map did not move meanwhile.</summary>
    [Fact]
    public void The_file_that_is_selected_already_moves_the_map_only_when_it_was_asked_for()
    {
        var host = Host().Run("host.visit(1, 'src/core/one.cs');").Go(3000).Run("host.fit();").Go(3000);
        host.Run("show(1, 'src/core/one.cs', false, false);").Go(3000);
        Assert.Equal("true whole src/core/one.cs", host.Text("shownFiles.join() + ' ' + lens() + ' ' + last().selection.path"));
        host.Run("show(1, 'src/core/one.cs', false, true);").Go(3000);
        Assert.Equal("true,true file", host.Text("shownFiles.join() + ' ' + lens()"));
    }

    /// <summary>The click always leads somewhere: to the nearest folder that is on the map, or to the repository. The details name the file and the reason.</summary>
    [Theory]
    [InlineData("show(1, 'src/core/not/here.cs', false, true);", "src/core", "NotHere")]
    [InlineData("host.visit(1, 'src/core/not/here.cs');", "src/core", "NotHere")]
    [InlineData("host.visit(1, 'not/here.cs');", "", "NotHere")]
    [InlineData("host.setPending([{ repositoryId: 1, count: 5000, state: 'TooMany', version: '9' }]); host.visit(1, 'docs/new/here.cs');", "docs", "TooMany")]
    public void A_file_without_a_place_leads_to_what_is_nearest(string act, string path, string reason)
    {
        var host = Host().Run("host.select(1, 'src/core/one.cs');").Go(1000).Run(act).Go(3000);
        Assert.Equal($"{path}|here.cs|{reason}", host.Text("[last().selection.path, last().selection.missing.path.split('/').pop(), last().selection.missing.reason].join('|')"));
        Assert.NotEqual("whole", host.Text("lens()"));

        host.Run("host.visit(1, 'docs/guide.md');").Go(1000);
        Assert.True(host.Is("last().selection.path === 'docs/guide.md' && last().selection.missing === null"));
        host.Run("show(99, 'a.cs', false, true);").Go(1000);
        Assert.True(host.Is("shownFiles[shownFiles.length - 1] === false && last().selection === null"));
    }

    /// <summary>The second click goes back to the whole map, as on every row. Another file of the same folder is another row.</summary>
    [Fact]
    public void The_clicks_on_a_file_without_a_place_go_there_and_back()
    {
        var host = Host().Run("host.visit(1, 'src/core/a.x');").Go(3000);
        Assert.NotEqual("whole", host.Text("lens()"));
        host.Run("host.visit(1, 'src/core/b.x');").Go(3000);
        Assert.NotEqual("whole", host.Text("lens()"));
        host.Run("host.visit(1, 'src/core/b.x');").Go(3000);
        Assert.Equal("whole src/core/b.x", host.Text("lens() + ' ' + last().selection.missing.path"));
    }

    /// <summary>The list with the file comes later than the click.</summary>
    [Fact]
    public void A_file_that_gets_its_place_later_is_selected_itself()
    {
        var host = Host().Run("host.last();").Go(500).Run("host.visit(2, 'new/reader.h');").Go(500).Run("save('3');").Go(3000);
        Assert.True(host.Is("last().selection.path === 'new/reader.h' && last().selection.missing === null"));
    }

    /// <summary>It is shown at the newest moment, and what is between is not played.</summary>
    [Theory]
    [InlineData("", "Live")]
    [InlineData("host.last(); host.pause();", "Paused")] // Live is off, and stays off
    public void An_uncommitted_file_is_shown_now(string before, string state)
    {
        var host = Host().Run(before + "save('3');").Go(1000).Run("host.goTo(1, 'a1');").Go(1000).Run("show(2, 'new/reader.h', true, true);").Go(100);
        Assert.Equal($"true {state} true true true", host.Text("[shownFiles.join(), last().playback.state, last().isNow, last().playback.atEnd, last().opensChanges].join(' ')"));
        host.Go(3000);
        Assert.Equal("file new/reader.h", host.Text("lens() + ' ' + last().selection.path"));
    }

    [Fact]
    public void An_uncommitted_file_waits_for_the_list_of_its_repository()
    {
        var host = Host().Run("server.isSlow = true; save('3');").Go(500).Run("show(2, 'new/reader.h', true, true);").Go(1000);
        Assert.Equal("", host.Text("shownFiles.join()"));
        host.Run("server.isSlow = false;").Go(3000);
        Assert.Equal("true file new/reader.h", host.Text("shownFiles.join() + ' ' + lens() + ' ' + last().selection.path"));
    }

    /// <summary>The first list is older than the status: the next one says whether the file is there.</summary>
    [Fact]
    public void An_uncommitted_file_waits_for_the_newest_list()
    {
        var host = Host().Run("server.isSlow = true; var later = changed; changed = [Object.assign({}, later[0], { path: 'old.h' })]; save('3');").Go(500)
            .Run("show(2, 'new/reader.h', true, true); save('4'); server.version = '3'; server.isSlow = false;");
        host.Go(16).Run("server.version = '4'; changed = later;").Go(3000);
        Assert.Equal("true new/reader.h", host.Text("shownFiles.join() + ' ' + last().selection.path"));
    }

    /// <summary>Only the status says which files are not committed: before it nobody can say that the file has no place.</summary>
    [Fact]
    public void An_uncommitted_file_waits_for_the_status()
    {
        var host = Host().Run("show(2, 'new/reader.h', true, true);").Go(3000);
        Assert.Equal("", host.Text("shownFiles.join()"));
        host.Run("save('3');").Go(3000);
        Assert.Equal("true file new/reader.h", host.Text("shownFiles.join() + ' ' + lens() + ' ' + last().selection.path"));
    }

    [Fact]
    public void An_uncommitted_file_that_the_status_has_no_list_for_leads_to_its_repository()
    {
        var host = Host().Run("show(2, 'new/reader.h', true, true); host.setPending([{ repositoryId: 2, count: null, state: 'NoCheckout', version: null }]);").Go(3000);
        Assert.Equal("true  new/reader.h", host.Text("shownFiles.join() + ' ' + last().selection.path + ' ' + last().selection.missing.path"));
    }

    /// <summary>On the canvas, before the status is here.</summary>
    [Fact]
    public void What_the_person_selects_on_the_map_meanwhile_stays()
    {
        var host = Host().Run("show(2, 'new/reader.h', true, true);").Go(1000).Run("var f = gmScreen(1, 'src/core/one.cs'); press(f); release(f);").Go(1000);
        Assert.Equal("true src/core/one.cs", host.Text("shownFiles.join() + ' ' + last().selection.path"));
        host.Run("save('3');").Go(3000);
        Assert.Equal("true src/core/one.cs", host.Text("shownFiles.join() + ' ' + last().selection.path"));
    }

    [Theory]
    [InlineData("server.isSlow = false; changed = [];", "true")] // it is not in the list: the map goes to its folder
    [InlineData("host.setShown(false);", "false")] // the page shows something else
    [InlineData("host.dispose();", "false")]
    [InlineData("show(2, 'pages/home.ts', false, true);", "false,true")] // another file
    [InlineData("host.select(1, 'src/core/one.cs'); server.isSlow = false;", "true")] // the person chose another one, which stays: there is nothing to say
    public void The_page_always_hears_what_became_of_a_file_that_it_waits_for(string act, string expected)
    {
        var host = Host().Run("server.isSlow = true; save('3');").Go(500).Run("show(2, 'new/reader.h', true, true);").Go(500).Run(act).Go(3000);
        Assert.Equal(expected, host.Text("shownFiles.join()"));
        Assert.NotEqual("new/reader.h", host.Text("String(last().selection && last().selection.path)"));
    }

    // The folders.

    [Fact]
    public void The_review_gets_what_is_closed_in_the_tree_of_the_branch()
    {
        var host = Host().Run("['', 'src', 'src/core'].forEach(function (p) { host.toggleOutline(1, p); });").Go();
        Assert.Equal("0 api, 1 docs, 1 src, 2 core, 3 one.cs, 3 two.cs, 2 web, 0 web", host.Text("gmRows().replaceAll('*', '')"));
        host.Run("host.review(null, null);").Go();
        Assert.Equal("1:docs, 1:src/web, 2:, 2:pages", host.Text("closed().split(', ').sort().join(', ')"));
    }

    [Fact]
    public void The_review_gets_what_is_closed_in_the_tree_of_the_commit_also_from_a_file()
    {
        var host = Host().Run("host.goTo(1, 'a2'); host.setShowsCommit(true);").Go(1000).Run("host.review(null, null);").Go();
        Assert.Equal("", host.Text("closed()")); // all are open there, and so they are in the review
        host.Run("host.toggleOutline(1, 'src/web'); host.reviewFile(1, 'src/core/one.cs');").Go();
        Assert.Equal("1 a2 src/core/one.cs commit|1:src/web", host.Text("review(1) + '|' + closed(1)"));
        Assert.Equal("src/core/one.cs", host.Text("last().selection.path"));
    }

    /// <summary>In Live the tree is that of the branch, and the icon of a file in it opens the review. That stops at the commit, which would be another tree.</summary>
    [Fact]
    public void The_review_from_live_gets_the_tree_that_was_shown()
    {
        var host = Host().Run("host.setShowsCommit(true); host.goLive(); host.goLive();").Go(6000).Run("host.setFollowing(false); host.toggleOutline(1, ''); host.toggleOutline(1, 'src'); host.toggleOutline(1, 'src/core');").Go();
        var open = host.Text("host.outline(0, 99).rows.filter(function (r) { return r.canExpand && !r.isExpanded; }).map(function (r) { return r.repositoryId + ':' + r.path; }).join(', ')");
        Assert.Contains("1:docs", open);
        host.Run("host.reviewFile(1, 'src/core/one.cs');").Go();
        Assert.Equal("Paused false", host.Text("last().playback.state + ' ' + last().isNow"));
        Assert.True(host.Is($"'{open}'.split(', ').every(function (one) {{ return closed().split(', ').indexOf(one) >= 0; }})"));
        Assert.True(host.Is("closed().split(', ').indexOf('1:src') < 0"));
    }

    /// <summary>What a search opens is not what the person opened: the whole tree is there again after it.</summary>
    [Fact]
    public void A_search_is_no_choice_of_folders()
    {
        var host = Host().Run("host.toggleOutline(1, '');").Go().Run("host.search('one'); host.review(null, null); host.search(''); host.review(null, null);").Go();
        Assert.Equal("1:docs, 1:src, 1:src/core, 1:src/web, 2:, 2:pages", host.Text("closed(0).split(', ').sort().join(', ')"));
        Assert.True(host.Is("closed(0) === closed(1)"));
    }

    [Theory]
    [InlineData("gmList('commits', 30);")]
    [InlineData("world.outline = null;")]
    [InlineData("host.setInspectorOpen(false);")]
    public void Without_the_tree_in_the_page_the_review_has_its_own(string act)
    {
        var host = Host().Run(act).Go().Run("host.review(null, null);").Go();
        Assert.True(host.Is("named('OnReview').length === 1 && closed() === null"));
    }

    [Fact]
    public void All_closed_folders_are_handed_over()
    {
        var host = new HostScripts("gmData('g1', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1000, files: gmRange(0, 700).map(function (i) { return 'A f' + i + '/a.cs'; }) }] }], 1000)")
            .Run(Helpers).Open().Run("host.last(); host.previous(); host.setFollowing(false); gmList('files', 30); host.toggleOutline(1, '');").Go(1000).Run("host.review(null, null);").Go();
        Assert.Equal(700, host.Number("named('OnReview')[0].closed.length"));
    }

    [Fact]
    public void The_folders_of_the_review_are_taken_over_in_the_tree_that_is_shown_and_not_in_the_other_one()
    {
        const string Folders = "host.setOutlineFolders([{ repositoryId: 1, path: '', isClosed: false }, { repositoryId: 1, path: 'src', isClosed: false }, { repositoryId: 1, path: 'src/web', isClosed: false }, { repositoryId: 1, path: 'src/core', isClosed: true }]);";
        var host = Host().Run("host.goTo(1, 'a2');").Go(1000).Run(Folders).Go();
        Assert.Equal("0 api, 1 docs, 1 src, 2 core, 2 web, 3 page.ts", host.Text("gmRows().replaceAll('*', '')"));
        host.Run("host.setShowsCommit(true);").Go();
        Assert.Equal("0 api, 1 src, 2 core, 3 one.cs, 2 web, 3 page.ts", host.Text("gmRows()"));

        host = Host().Run("host.goTo(1, 'a2'); host.setShowsCommit(true);").Go(1000).Run(Folders).Go();
        Assert.Equal("0 api, 1 src, 2 core, 2 web, 3 page.ts", host.Text("gmRows()"));
        host.Run("host.setShowsCommit(false);").Go();
        Assert.Equal("0 api", host.Text("gmRows().replaceAll('*', '')"));
    }

    /// <summary>The camera follows, and would open the folders of the shown commit.</summary>
    [Fact]
    public void Following_does_not_open_what_was_closed_in_the_review()
    {
        var host = Host().Run("host.goTo(1, 'a2'); host.setFollowing(true);").Go(3000);
        Assert.Contains("one.cs", host.Text("gmRows()"));
        host.Run("host.setOutlineFolders([{ repositoryId: 1, path: 'src', isClosed: true }]);").Go(3000);
        Assert.DoesNotContain("one.cs", host.Text("gmRows()"));
    }

    // To the other views.

    /// <summary>The icon of a file. One that the shown commits did not change has no review of its own, and the commit opens.</summary>
    [Theory]
    [InlineData("a3", "docs/guide.md", "1 a3 docs/guide.md branch")]
    [InlineData("a3", "src/core/one.cs", "1 a3 src/core/one.cs branch")]
    [InlineData("a1", "src/web/page.ts", "1 a1  branch")]
    public void The_icon_of_a_file_opens_its_review_and_the_map_does_not_move(string sha, string path, string expected)
    {
        var host = Host().Run($"host.goTo(1, '{sha}');").Go(3000).Run($"var was = JSON.stringify(drawing.at); host.reviewFile(1, '{path}');").Go(1000);
        Assert.Equal(expected, host.Text("review()"));
        Assert.Equal(path, host.Text("last().selection.path"));
        Assert.True(host.Is("JSON.stringify(drawing.at) === was"));
        host.Run("host.reviewFile(1, 'not/here.cs');").Go();
        Assert.Equal(1, host.Number("named('OnReview').length"));
    }

    [Theory]
    [InlineData("", "null null")]
    [InlineData("host.select(2, 'new/reader.h');", "2 new/reader.h")]
    [InlineData("host.select(1, 'src/core/one.cs');", "null null")] // Changes does not have it
    [InlineData("host.select(1, 'src/core');", "null null")]
    public void Changes_opens_with_the_file_that_is_selected_here(string select, string expected)
    {
        var host = Host().Run("save('3'); host.goLive(); host.goLive();").Go(6000).Run(select).Go(1000).Run("var isDone = host.leaveToChanges();").Go();
        Assert.Equal("true " + expected, host.Text("isDone + ' ' + named('OnChanges').map(function (c) { return c.repositoryId + ' ' + c.path; }).join('|')"));
    }

    [Fact]
    public void Without_data_the_page_goes_to_changes_itself()
    {
        var host = new HostScripts(Data).Run("gmMount();");
        Assert.False(host.Is("host.leaveToChanges()"));
        Assert.False(host.Is("host.showFile(1, 'src/core/one.cs', false, true)"));
        host.Run("host.setOutlineFolders([{ repositoryId: 1, path: 'src', isClosed: true }]); host.reviewFile(1, 'src/core/one.cs');");
        Assert.Equal(0, host.Number("calls.length"));
    }
}
