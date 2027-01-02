namespace GrayMoon.App.Tests.Activity;

/// <summary>A selected file switches Follow on and holds the camera (<c>activity-host.js</c>). What an agent does meanwhile is seen on the map, and the camera goes there when the file is let go.</summary>
[Trait("Category", "Slow")]
public sealed class ActivityHeldFileScriptTests
{
    /// <summary>The map of <see cref="ActivityLiveScriptTests"/>: three repositories, at Now, Live and following, and nothing uncommitted. With the whole map in view.</summary>
    private static HostScripts Host(string before = "") => ActivityLiveScriptTests.Host().Run("""
        function drawn() { return [drawing.at.k, drawing.at.x, drawing.at.y].map(function (n) { return n.toFixed(2); }).join(' '); }
        /** The files that are in the picture, away from its edges. */
        function inPicture() { return [[1, 'src/api.cs'], [2, 'src/web.cs'], [3, 'src/lib.cs']].filter(function (f) { var v = drawing.at, at = L.placeOf(sceneNow.layout, node(f[0], f[1])), x = at.x * v.k + v.x, y = at.y * v.k + v.y; return x > 200 && y > 100 && x < 800 && y < 600; }).map(function (f) { return f[1].slice(4, 7); }).join(); }
        function follow() { var r = last(); return (r.isFollowing ? r.isHolding ? 'held' : 'on' : 'off') + ' ' + (r.selection ? r.selection.path : '-'); }
        function clickOn(id, path) { var at = gmScreen(id, path); press(at); release(at); }
        /** The agent commits what it saved in `api`, and the history arrives. */
        function commitApi(number) {
            server.data = gmData('g' + number, ['api', 'web', 'lib'].map(function (name, i) { return { id: i + 1, name: name, dependsOn: i === 1 ? [1] : [], commits: gmRange(0, i === 0 ? number + 1 : 6).map(function (c) { return { sha: name + c, at: 1000 * c + 100 * i, by: 'Ada', files: c > 5 ? ['M src/api.cs', 'A new/file' + c + '.cs'] : [(c ? 'M' : 'A') + ' src/' + name + '.cs', 'A docs/' + name + c + '.md'] }; }) }; }), 6);
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + (r.name === 'api' ? number : 5); });
            tip = number; host.load();
        }
        """).Run(before).Go(6000);

    private const string Away = "host.setFollowing(false); host.fit();";

    // What holds it.

    public static TheoryData<string> Ways => new()
    {
        "host.visit(3, 'src/lib.cs');",
        "host.select(3, 'src/lib.cs');",
        "host.selectFile('lib/src/lib.cs');",
        "host.showFile(3, 'src/lib.cs', false, true);",
        "clickOn(3, 'src/lib.cs');",
        "host.search('src/lib.cs'); host.stepResult(1);",
    };

    [Theory]
    [MemberData(nameof(Ways))]
    public void A_file_that_is_selected_switches_follow_on_and_holds_the_camera(string select)
    {
        var host = Host(Away).Run(select).Go(3000);
        Assert.Equal("held src/lib.cs true", host.Text("follow() + ' ' + last().playback.live"));
        var there = host.Text("drawn()");
        host.Run("touched = []; save(1, ['M src/api.cs']);").Go(9000);
        Assert.Equal(there, host.Text("drawn()"));
        Assert.Equal([1], host.Get<int[]>("touched")); // the ring is there all the same
        host.Run("commitApi(6); checkouts[1].clear(); save(1, []);").Go(12_000);
        Assert.Equal(there, host.Text("drawn()"));
        Assert.Equal("held src/lib.cs Live true", host.Text("follow() + ' ' + last().playback.state + ' ' + last().playback.atEnd"));
    }

    [Fact]
    public void The_walk_holds_it_too_and_a_choice_ends_the_walk_and_not_the_hold()
    {
        var host = Host(Away).Run("host.previous();").Go(2000).Run("host.stepFile(1);").Go(3000);
        Assert.StartsWith("held ", host.Text("follow()"), StringComparison.Ordinal);
        host.Run("host.visit(1, 'src/api.cs');").Go(3000);
        Assert.Equal("held src/api.cs", host.Text("follow()"));
    }

    /// <summary>New commits are on their way in, and the file where the walk is was thrown away. The next press goes to Now at once, and holds the file that it goes to.</summary>
    [Fact]
    public void The_walk_that_comes_to_now_holds_its_file_when_the_one_of_before_is_gone()
    {
        var host = Host("save(1, ['A new/file.cs']); save(2, ['M src/web.cs']); save(3, ['M src/lib.cs']);").Run("host.stepFile(1);").Go(2000);
        Assert.Equal("held new/file.cs", host.Text("follow()"));
        host.Run("host.setSpeed(1); commitApi(12);").Go(300).Run("revert(1, 'new/file.cs');").Go(300);
        Assert.False(host.Is("last().playback.atEnd"));
        host.Run("host.stepFile(1);").Go(2000);
        Assert.Equal("true held src/web.cs", host.Text("last().playback.atEnd + ' ' + follow()"));
    }

    [Fact]
    public void A_click_on_the_map_does_not_move_it_and_a_double_click_goes_there()
    {
        var host = Host(Away);
        var before = host.Text("drawn()");
        host.Run("clickOn(3, 'src/lib.cs');").Go(3000);
        Assert.Equal(before + " held src/lib.cs", host.Text("drawn() + ' ' + follow()"));
        host.Run("clickOn(2, 'src/web.cs'); clickOn(2, 'src/web.cs');").Go(3000);
        Assert.Equal("true held src/web.cs", host.Text("(drawing.at.k > 2) + ' ' + follow()"));
    }

    [Fact]
    public void The_whole_map_keeps_the_file()
    {
        var host = Host(Away);
        var whole = host.Text("drawn()");
        host.Run("host.visit(3, 'src/lib.cs');").Go(3000).Run("host.visit(3, 'src/lib.cs');").Go(3000);
        Assert.Equal(whole + " held src/lib.cs", host.Text("drawn() + ' ' + follow()"));
        host.Run("save(1, ['M src/api.cs']);").Go(9000);
        Assert.Equal(whole, host.Text("drawn()"));
    }

    [Theory]
    [InlineData("host.visit(3, 'src');")]
    [InlineData("host.visit(3, '');")]
    [InlineData("host.select(3, 'src');")]
    public void A_folder_or_a_repository_holds_nothing(string select)
    {
        var host = Host(Away).Run(select).Go(3000);
        Assert.StartsWith("off ", host.Text("follow()"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_after_a_file_lets_it_go_and_follow_stays_on()
    {
        var host = Host(Away).Run("host.visit(3, 'src/lib.cs');").Go(3000).Run("host.visit(3, 'src');").Go(3000);
        Assert.Equal("on src", host.Text("follow()"));
        host.Run("save(1, ['M src/api.cs']);").Go(9000);
        Assert.Equal("api", host.Text("inPicture()"));
    }

    /// <summary>It leads to its repository, and the camera holds a file only.</summary>
    [Fact]
    public void A_file_without_a_place_holds_nothing_and_lets_the_other_one_go()
    {
        var host = Host(Away).Run("host.visit(3, 'not/here.cs');").Go(1000);
        Assert.Equal("off ", host.Text("follow()"));
        host.Run("host.visit(3, 'src/lib.cs');").Go(3000).Run("host.visit(3, 'not/here.cs');").Go(1000);
        Assert.Equal("on ", host.Text("follow()"));
    }

    // What lets it go.

    /// <summary>However long ago it was: the person looked at the file all that time.</summary>
    [Theory]
    [InlineData("host.clearSelection();", 5000)]
    [InlineData("host.clearSelection();", 50_000)]
    [InlineData("var v = drawing.at; press({ x: 5, y: 5 }); release({ x: 5, y: 5 });", 5000)] // an empty place of the map
    public void Without_the_selection_the_camera_goes_to_what_came_meanwhile(string clear, int after)
    {
        var host = Host("save(2, ['M src/web.cs']);").Run("host.visit(3, 'src/lib.cs');").Go(3000).Run("save(1, ['M src/api.cs']);").Go(after);
        Assert.Equal("lib", host.Text("inPicture()"));
        host.Run(clear).Go(6000);
        Assert.Equal("api on -", host.Text("inPicture() + ' ' + follow()")); // not web, which was there before
    }

    [Fact]
    public void A_commit_that_came_meanwhile_is_gone_to_as_well()
    {
        var host = Host("host.visit(3, 'src/lib.cs');").Run("commitApi(6);").Go(40_000);
        Assert.DoesNotContain("api", host.Text("inPicture()"), StringComparison.Ordinal);
        host.Run("host.clearSelection();").Go(6000);
        Assert.Equal("api on -", host.Text("inPicture() + ' ' + follow()"));
    }

    /// <summary>Another file in between is still the same look away from the work.</summary>
    [Fact]
    public void A_save_waits_through_several_files()
    {
        var host = Host("host.visit(3, 'src/lib.cs');").Run("save(1, ['M src/api.cs']);").Go(3000).Run("host.visit(2, 'src/web.cs');").Go(3000).Run("host.clearSelection();").Go(6000);
        Assert.Equal("api", host.Text("inPicture()"));
    }

    [Fact]
    public void Saves_that_are_far_apart_in_time_are_looked_at_together()
    {
        var host = Host("host.visit(2, 'src/web.cs');").Run("save(1, ['M src/api.cs']);").Go(30_000).Run("save(3, ['M src/lib.cs']);").Go(5000).Run("host.clearSelection();").Go(6000);
        Assert.True(host.Is("holds(1, 'src/api.cs') && holds(3, 'src/lib.cs')"));
    }

    [Fact]
    public void Without_anything_new_the_camera_stays_when_the_selection_is_cleared()
    {
        var host = Host("save(1, ['M src/api.cs']);").Run("host.visit(3, 'src/lib.cs');").Go(3000);
        var there = host.Text("drawn()");
        host.Run("host.clearSelection();").Go(6000);
        Assert.Equal(there + " on -", host.Text("drawn() + ' ' + follow()"));
    }

    [Theory]
    [InlineData("host.goLive();")]
    [InlineData("host.previous(); host.play();")]
    public void Live_and_play_let_it_go_and_the_camera_goes_to_the_work(string act)
    {
        var host = Host("host.visit(3, 'src/lib.cs');").Run("save(1, ['M src/api.cs']); save(2, ['M src/web.cs']);").Go(5000).Run("host.pause();").Go(500);
        Assert.Equal("held src/lib.cs", host.Text("follow()")); // Live off is a pause of what moves the map, and the file was still
        host.Run(act).Go(9000);
        Assert.Equal("on src/lib.cs", host.Text("follow()"));
        if (act == "host.goLive();")
            Assert.True(host.Is("holds(1, 'src/api.cs') && holds(2, 'src/web.cs')"));
    }

    [Theory]
    [InlineData("host.first();")]
    [InlineData("host.previous();")]
    [InlineData("host.goTo(1, 'api2');")]
    [InlineData("host.previous(); host.visit(3, 'src/lib.cs'); host.last();")]
    [InlineData("timelineCalls.begin(); timelineCalls.preview(4); timelineCalls.commit();")]
    [InlineData("timelineCalls.begin(); timelineCalls.cancel();")]
    public void Another_stop_lets_it_go(string act)
    {
        var host = Host("host.visit(3, 'src/lib.cs');").Run(act).Go(3000);
        Assert.Equal("on src/lib.cs", host.Text("follow()"));
    }

    /// <summary>At Now there is nothing to go to but what is not committed: as with Follow, and never the newest commit.</summary>
    [Theory]
    [InlineData("host.last();", true)]
    [InlineData("host.last();", false)]
    [InlineData("host.goLive();", true)]
    [InlineData("host.goLive();", false)]
    public void Now_and_live_pressed_at_now_go_to_all_that_is_not_committed_or_stay(string press, bool isLive)
    {
        const string select = "host.goTo(3, 'lib5'); host.last(); host.visit(1, 'src/api.cs');";
        var host = Host(isLive ? "" : "host.pause();").Run(select).Go(4000);
        var there = host.Text("drawn()");
        host.Run(press).Go(6000);
        Assert.Equal(there + " on src/api.cs", host.Text("drawn() + ' ' + follow()"));

        host = Host("save(2, ['M src/web.cs']); save(3, ['M src/lib.cs']);" + (isLive ? "" : "host.pause();")).Run(select).Go(40_000).Run(press).Go(6000);
        Assert.Equal("true true on src/api.cs", host.Text("holds(2, 'src/web.cs') + ' ' + holds(3, 'src/lib.cs') + ' ' + follow()"));
    }

    /// <summary>Keys and buttons that change nothing at Now: the file is let go, and the camera stays when everything is committed.</summary>
    [Theory]
    [InlineData("key('End');")]
    [InlineData("key(']');")]
    [InlineData("host.next();")]
    [InlineData("host.play();")]
    public void What_changes_nothing_at_now_does_not_go_to_the_newest_commit(string press)
    {
        var host = Host().Run("host.goTo(3, 'lib5'); host.last(); host.visit(1, 'src/api.cs');").Go(4000);
        var there = host.Text("drawn()");
        host.Run(press).Go(6000);
        Assert.Equal(there + " on src/api.cs true", host.Text("drawn() + ' ' + follow() + ' ' + last().isNow"));
    }

    /// <summary>At the start there is no commit: the map is shown whole there, and not what the camera was to go to before.</summary>
    [Theory]
    [InlineData("key('[');")]
    [InlineData("key('Home');")]
    [InlineData("host.first();")]
    public void What_changes_nothing_at_the_start_shows_the_start(string press)
    {
        // The folder of what is selected is there before something touched it, so the whole map is a little wider with it.
        var host = Host().Run("host.select(1, 'src/api.cs'); host.first(); host.fit();").Go(4000);
        var start = host.Text("drawn()");
        host.Run("host.setFollowing(false); host.zoom(1); host.goTo(3, 'lib5'); host.first(); host.visit(1, 'src/api.cs');").Go(4000);
        Assert.NotEqual(start, host.Text("drawn()"));
        host.Run(press).Go(6000);
        Assert.Equal(start + " on src/api.cs", host.Text("drawn() + ' ' + follow()"));
    }

    /// <summary>A new map followed nothing yet, and has no target from before.</summary>
    [Theory]
    [InlineData("host.first();", "key('[');")]
    [InlineData("host.first();", "key('Home');")]
    [InlineData("host.goTo(1, 'api5');", "host.goTo(1, 'api5');")]
    public void After_a_reload_it_goes_to_what_is_shown(string stop, string press)
    {
        // What is selected is on the map before something touched it: also in the picture to compare with.
        var host = Host().Run("host.select(3, 'src/lib.cs'); host.setFollowing(false); host.setFollowing(true);" + stop).Go(4000);
        var there = host.Text("drawn()");
        host.Run("host.visit(3, 'src/lib.cs');").Go(4000).Run(Reload).Go(2000).Run(Publish).Go(3000);
        Assert.Equal("held src/lib.cs", host.Text("follow()"));
        host.Run(press).Go(6000);
        Assert.Equal(there + " on src/lib.cs", host.Text("drawn() + ' ' + follow()"));
    }

    /// <summary>They are played after the reload, behind the held file.</summary>
    [Fact]
    public void Commits_from_the_time_away_are_gone_to_at_the_end_of_the_hold()
    {
        var host = Host("host.visit(3, 'src/lib.cs');").Run("host.dispose(); commitApi(8); gmMount();").Go(2000).Run(Publish).Go(40_000);
        Assert.Equal("true held src/lib.cs", host.Text("last().isNow + ' ' + follow()"));
        var there = host.Text("drawn()");
        host.Run("host.clearSelection();").Go(6000);
        Assert.NotEqual(there, host.Text("drawn()"));
    }

    [Fact]
    public void A_file_that_is_gone_when_its_search_ends_is_not_held()
    {
        var host = Host("save(3, ['A new/file.cs']);").Run("host.visit(3, 'new/file.cs');").Go(3000);
        Assert.Equal("held new/file.cs", host.Text("follow()"));
        host.Run("host.search('web');").Go(1000).Run("revert(3, 'new/file.cs');").Go(6000).Run("host.search('');").Go(3000);
        Assert.StartsWith("on ", host.Text("follow()"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_commit_that_is_shown_already_is_gone_to()
    {
        var host = Host().Run("host.goTo(1, 'api5');").Go(4000);
        var commit = host.Text("drawn()");
        host.Run("host.visit(3, 'src/lib.cs');").Go(4000).Run("host.goTo(1, 'api5');").Go(4000);
        Assert.Equal(commit + " on src/lib.cs", host.Text("drawn() + ' ' + follow()"));
    }

    /// <summary>The map goes to Now for the file that was asked for, over commits that are long there. Nothing came meanwhile.</summary>
    [Theory]
    [InlineData("host.goTo(1, 'api5'); host.visit(1, 'src/api.cs');", "host.showFile(2, 'src/web.cs', true, true);")]
    [InlineData("host.goTo(3, 'lib5'); host.stepFile(1); host.stepFile(1);", "host.stepFile(1);")]
    public void A_way_to_now_of_the_map_itself_is_nothing_that_came(string before, string way)
    {
        var host = Host("save(2, ['M src/web.cs']);").Run(before).Go(3000);
        Assert.False(host.Is("last().isNow"));
        host.Run(way).Go(4000);
        Assert.Equal("true held src/web.cs", host.Text("last().isNow + ' ' + follow()"));
        var there = host.Text("drawn()");
        host.Run("host.clearSelection();").Go(6000);
        Assert.Equal(there, host.Text("drawn()"));
    }

    /// <summary>The commits have it under its old name, which keeps its mark; a new file has only the new one.</summary>
    [Theory]
    [InlineData("src/lib.cs", "save(3, ['R src/renamed.cs'], { oldPath: 'src/lib.cs' });", "held src/lib.cs")]
    [InlineData("new/file.cs", "revert(3, 'new/file.cs'); save(3, ['A new/renamed.cs']);", "on -")]
    public void A_held_file_that_is_renamed(string path, string rename, string expected)
    {
        var host = Host("save(3, ['A new/file.cs']);").Run($"host.visit(3, '{path}');").Go(3000);
        Assert.Equal("held " + path, host.Text("follow()"));
        host.Run(rename).Go(6000);
        Assert.Equal(expected, host.Text("follow()"));
    }

    [Fact]
    public void A_step_shows_its_commit()
    {
        var host = Host("host.goTo(3, 'lib5'); host.visit(3, 'src/lib.cs');").Run("host.goTo(1, 'api2');").Go(4000);
        Assert.Equal("api on", host.Text("inPicture() + ' ' + follow().split(' ')[0]"));
    }

    [Theory]
    [InlineData("host.zoom(1);")]
    [InlineData("press({ x: 5, y: 5 }); move({ x: 60, y: 60 }); release({ x: 60, y: 60 });")]
    public void A_movement_by_hand_switches_follow_off(string move)
    {
        var host = Host("host.visit(3, 'src/lib.cs');").Run(move).Go(3000);
        Assert.Equal("off src/lib.cs", host.Text("follow()"));
    }

    [Fact]
    public void The_button_lets_it_go_and_switched_on_again_it_follows_the_work()
    {
        var host = Host("host.visit(3, 'src/lib.cs');").Run("save(1, ['M src/api.cs']);").Go(5000);
        var there = host.Text("drawn()");
        host.Run("key('f');").Go(3000);
        Assert.Equal(there + " off src/lib.cs true", host.Text("drawn() + ' ' + follow() + ' ' + last().playback.live"));
        host.Run("key('f');").Go(6000);
        Assert.Equal("api on src/lib.cs", host.Text("inPicture() + ' ' + follow()"));
    }

    [Fact]
    public void With_live_off_nothing_moves_and_nothing_rings()
    {
        var host = Host("host.pause(); host.visit(3, 'src/lib.cs');").Run("touched = [];");
        var there = host.Text("drawn()");
        host.Run("save(1, ['M src/api.cs']); commitApi(6);").Go(9000);
        Assert.Equal(there + " held src/lib.cs", host.Text("drawn() + ' ' + follow()"));
        host.Run("host.clearSelection();").Go(6000);
        Assert.Equal(there + " on - false", host.Text("drawn() + ' ' + follow() + ' ' + last().playback.live"));
        Assert.Equal(0, host.Number("touched.length"));
    }

    [Theory]
    [InlineData("files", "lib.cs")]
    [InlineData("commits", "lib5")]
    public void An_outline_that_opens_later_goes_to_the_held_file_or_to_the_shown_commit(string kind, string expected)
    {
        var host = Host("host.visit(3, 'src/lib.cs');").Run($"gmList('{kind}', 5); host.outlineShown();").Go(500);
        Assert.Equal(expected, host.Text(kind == "files" ? "gmGoal()" : "host.commits(last().outlineFollow.row, 1).rows[0].sha"));
    }

    // The file itself changes.

    [Theory]
    [InlineData("save(3, ['M src/lib.cs']);", "checkouts[3].clear(); save(3, []);", "src/lib.cs", "held")] // undone, and the commits have it
    [InlineData("save(1, ['A new/file6.cs']);", "checkouts[1].clear(); save(1, []);", "new/file6.cs", "on")] // a new one that is thrown away
    [InlineData("save(1, ['A new/file6.cs']);", "commitApi(6); checkouts[1].clear(); save(1, []);", "new/file6.cs", "held")] // committed
    public void It_is_let_go_when_it_has_no_mark_any_more(string save, string then, string path, string expected)
    {
        var host = Host(save).Run($"host.visit({(path.StartsWith("src", StringComparison.Ordinal) ? 3 : 1)}, '{path}');").Go(3000);
        Assert.Equal("held " + path, host.Text("follow()"));
        host.Run(then).Go(12_000);
        Assert.StartsWith(expected + " ", host.Text("follow()"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_camera_that_is_at_the_file_goes_to_its_new_place()
    {
        const string drag = "var f = gmScreen(3, 'src/lib.cs'); press(f); move({ x: f.x + 60, y: f.y + 40 }); move({ x: f.x + 90, y: f.y + 60 }); release({ x: f.x + 90, y: f.y + 60 });";
        var host = Host();
        const string place = "(function (p) { return p.x.toFixed(1) + ' ' + p.y.toFixed(1); })(L.placeOf(sceneNow.layout, node(3, 'src/lib.cs')))";
        foreach (var act in new[] { "host.unpin();", "host.resetLayout();" })
        {
            host.Run(drag).Go(2000).Run("host.visit(3, 'src/lib.cs');").Go(3000);
            var (before, view) = (host.Text(place), host.Text("drawn()"));
            host.Run(act).Go(4000);
            Assert.NotEqual(before, host.Text(place));
            Assert.Equal("held src/lib.cs", host.Text("follow()"));
            var after = host.Text("drawn()");
            Assert.NotEqual(view, after);
            // The same as who goes there now.
            host.Run("host.zoom(1); host.visit(3, 'src/lib.cs');").Go(3000);
            Assert.Equal(host.Text("drawn()"), after);
        }
    }

    /// <summary>The person looks at the whole map, or at something else: a new layout does not take the camera to the file, and shows the whole map.</summary>
    [Fact]
    public void A_camera_that_is_elsewhere_does_not_go_to_the_new_place()
    {
        var host = Host(Away).Run("clickOn(3, 'src/lib.cs');").Go(1000).Run("host.resetLayout();").Go(4000);
        var after = host.Text("drawn()");
        Assert.Equal("held src/lib.cs", host.Text("follow()"));
        host.Run("host.fit();").Go(3000);
        Assert.Equal(host.Text("drawn()"), after);
    }

    // A replay, the way to Now, a search and a reload.

    [Fact]
    public void A_replay_goes_on_and_the_camera_stays_at_the_file()
    {
        var host = Host(Away).Run("host.setSpeed(1); host.replay();").Go(1500).Run("host.visit(3, 'src/lib.cs');").Go(3000);
        // The circles get larger on the way, and its repository goes to another place on the map: the picture of the file stays where it is.
        const string There = "(function () { var at = gmScreen(3, 'src/lib.cs'); return [drawing.at.k, at.x, at.y].map(function (n) { return n.toFixed(2); }).join(' '); })()";
        var there = host.Text(There);
        Assert.Equal("Playing", host.Text("last().playback.state"));
        host.Go(30_000);
        Assert.Equal(there + " held src/lib.cs Live", host.Text(There + " + ' ' + follow() + ' ' + last().playback.state"));
    }

    /// <summary>A file that no commit has is on the map at Now only.</summary>
    [Theory]
    [InlineData("", "true")]
    [InlineData("host.pause();", "false")]
    public void Toward_now_a_file_without_a_place_goes_there_at_once(string live, string expected)
    {
        var host = Host(live).Run("host.goTo(1, 'api5');").Go(1000).Run("save(1, ['A new/file.cs']); host.setSpeed(1);").Go(500)
            .Run(live.Length == 0 ? "commitApi(12); host.goLive();" : "host.last();").Go(300);
        if (live.Length == 0)
            Assert.Equal("true false", host.Text("last().isNow + ' ' + last().playback.atEnd"));
        host.Run("var is = null; Promise.resolve(host.visit(1, 'new/file.cs')).then(function (r) { is = r; });").Go(3000);
        Assert.Equal($"true true held new/file.cs {expected}", host.Text("is + ' ' + last().playback.atEnd + ' ' + follow() + ' ' + last().playback.live"));
    }

    [Theory]
    [InlineData("host.visit(3, 'src/lib.cs');", "held src/lib.cs")]
    [InlineData("host.visit(3, 'src/lib.cs'); host.zoom(1);", "off src/lib.cs")]
    [InlineData("host.visit(3, 'src/lib.cs'); host.setFollowing(false); host.setFollowing(true);", "on src/lib.cs")]
    [InlineData("host.visit(3, 'src/lib.cs'); host.clearSelection();", "on -")]
    public void The_end_of_a_search_brings_back_the_hold_and_the_view(string before, string expected)
    {
        var host = Host(before);
        var there = host.Text("drawn()");
        host.Run("host.search('src/web.cs'); host.stepResult(1);").Go(3000);
        Assert.Equal("held src/web.cs", host.Text("follow()"));
        host.Run("host.search('');").Go(4000);
        Assert.Equal(there + " " + expected, host.Text("drawn() + ' ' + follow()"));
    }

    /// <summary>A click on the map leaves the camera where it is, and then neither another size of the map nor a page that is opened again takes it to a commit or to the whole map.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(Reload)]
    [InlineData("host.dispose(); commitApi(8); gmMount();")] // the commits that are played are where the camera would go
    public void Another_size_does_not_move_a_held_camera(string between)
    {
        const string view = "(function (v) { return [v.cx, v.cy, v.k].map(function (n) { return n.toFixed(1); }).join(' '); })({ cx: (parts.stage.clientWidth / 2 - drawing.at.x) / drawing.at.k, cy: (parts.stage.clientHeight / 2 - drawing.at.y) / drawing.at.k, k: drawing.at.k })";
        var host = Host("host.visit(3, 'src/lib.cs');").Run("press({ x: 900, y: 690 }); move({ x: 500, y: 690 }); move({ x: 100, y: 690 }); release({ x: 100, y: 690 });").Go(1000).Run("clickOn(1, 'src/api.cs');").Go(1000);
        if (between.Length > 0)
            host.Run(between).Go(2000).Run(Publish).Go(3000);
        Assert.Equal("held src/api.cs", host.Text("follow()"));
        var before = host.Text(view);
        host.Run("parts.stage.clientWidth = 500; parts.stage.clientHeight = 300; world.sizes.act();").Go(3000);
        Assert.Equal(before, host.Text(view));
    }

    /// <summary>The camera was at the file when the page was left, and goes with it afterwards too. The first click on its row is still no second one.</summary>
    [Fact]
    public void After_a_reload_the_camera_still_goes_with_the_file()
    {
        var host = Host(Away).Run("var f = gmScreen(3, 'src/lib.cs'); press(f); move({ x: f.x + 60, y: f.y + 40 }); move({ x: f.x + 90, y: f.y + 60 }); release({ x: f.x + 90, y: f.y + 60 });").Go(1000)
            .Run("host.visit(3, 'src/lib.cs');").Go(3000).Run(Reload).Go(2000).Run(Publish).Go(3000);
        var before = host.Text("drawn()");
        host.Run("host.visit(3, 'src/lib.cs');").Go(3000);
        Assert.Equal(before, host.Text("drawn()"));
        host.Run(Reload).Go(2000).Run(Publish).Go(3000).Run("host.unpin();").Go(3000);
        var after = host.Text("drawn()");
        Assert.NotEqual(before, after);
        host.Run("host.zoom(1); host.visit(3, 'src/lib.cs');").Go(3000);
        Assert.Equal(host.Text("drawn()"), after);
    }

    private const string Reload = "host.dispose(); gmMount();", Publish = "[1, 2, 3].forEach(publish);";

    [Theory]
    [InlineData("host.visit(3, 'src/lib.cs');", "held src/lib.cs")]
    [InlineData("save(3, ['A new/file.cs']);", "held new/file.cs")]
    [InlineData("host.visit(3, 'src/lib.cs'); host.setFollowing(false); host.setFollowing(true);", "on src/lib.cs")] // the selection alone holds nothing
    [InlineData("host.visit(3, 'src/lib.cs'); host.zoom(1);", "off src/lib.cs")]
    public void After_a_reload_it_is_as_before(string before, string expected)
    {
        var host = Host(before);
        if (expected.Contains("new/", StringComparison.Ordinal))
            host.Run("host.visit(3, 'new/file.cs');").Go(4000);
        Assert.Equal(expected, host.Text("follow()"));
        var there = host.Text("drawn()");
        host.Run(Reload).Go(2000).Run(Publish).Go(4000);
        Assert.Equal(there + " " + expected, host.Text("drawn() + ' ' + follow()"));
        host.Run("save(1, ['M src/api.cs']);").Go(9000);
        Assert.Equal(!expected.StartsWith("on", StringComparison.Ordinal), there == host.Text("drawn()"));
    }

    [Theory]
    [InlineData(true, "held new/file.cs")]
    [InlineData(false, "on -")] // it was thrown away while the page was not there
    public void After_a_reload_into_new_commits_a_new_file_is_waited_for(bool isThere, string expected)
    {
        var host = Host("save(3, ['A new/file.cs']);").Run("host.visit(3, 'new/file.cs'); host.setSpeed(1);").Go(4000);
        var there = host.Text("drawn()");
        host.Run("host.dispose();" + (isThere ? "" : "checkouts[3].clear();") + "commitApi(12); gmMount();").Go(300).Run(Publish).Go(700);
        Assert.False(host.Is("last().playback.atEnd"));
        Assert.Equal(there, host.Text("drawn()"));
        host.Go(30_000);
        Assert.Equal("true " + expected, host.Text("last().playback.atEnd + ' ' + follow()"));
        if (isThere)
            Assert.Equal(there, host.Text("drawn()"));
    }

    /// <summary>What opens is the file at the shown commit when no walk is on, and the map stays.</summary>
    [Fact]
    public void A_held_file_is_no_walk()
    {
        var host = Host("gmList('files', 30); host.goTo(3, 'lib5'); host.visit(3, 'src/lib.cs');").Run("host.goTo(3, 'lib3'); host.visit(3, 'src/lib.cs');").Go(2000).Run("key('Enter');").Go(500);
        Assert.Equal("lib3 src/lib.cs", host.Text("last().stop.moment.sha + ' ' + named('OnOpen')[0].path"));
        // At Now the walk begins at the file that is selected, and not at the start of the list.
        host = Host("save(1, ['M src/api.cs', 'A new/file.cs']); save(3, ['M src/lib.cs']);").Run("host.visit(1, 'src/api.cs');").Go(2000).Run("host.stepFile(1);").Go(2000);
        Assert.NotEqual("held src/api.cs", host.Text("follow()"));
        host.Run("host.stepFile(-1);").Go(2000);
        Assert.Equal("held src/api.cs", host.Text("follow()"));
    }

    // Follow at Now.

    /// <summary>With Live off the person pressed Follow and left Now before the camera moved. Nothing of that is left at the next return.</summary>
    [Fact]
    public void A_follow_that_was_left_moves_nothing_later()
    {
        var host = Host("save(1, ['M src/api.cs']); save(2, ['M src/web.cs']);").Run("save(1, ['M src/api.cs']);").Go(300).Run("save(3, ['M src/lib.cs']);").Go(300)
            .Run("host.pause(); host.setFollowing(false); host.setFollowing(true); host.previous();").Go(6000);
        host.Run("looks = 0; host.next();").Go(200).Run("var there = C.snapshot(camera).view.k;").Go(6000);
        Assert.InRange(host.Number("looks"), 0, 1); // to the newest commit, and not to all the files afterwards
        Assert.Equal("lib", host.Text("inPicture()"));
    }

    // What the camera showed is gone.

    private const string Many = "[['bulk', 3], ['tests', 2]].forEach(function (b) { var all = []; for (var d = 0; d < 20; d++) for (var f = 0; f < 15; f++) all.push('A ' + b[0] + '/d' + d + '/F' + f + '.txt'); save(b[1], all); });";

    /// <summary>The marks between the panel and the right edge.</summary>
    private const string Marks = """
        function marks() {
            var n = 0, v = drawing.at, model = sceneNow.model;
            for (var i = 0; i < model.nodeCount; i++) { var at = L.placeOf(sceneNow.layout, i); if (!at || M.isUnlisted(model, i)) continue; var x = at.x * v.k + v.x, y = at.y * v.k + v.y; if (x > 0 && y > 0 && x < 1000 && y < 700) n++; }
            return n;
        }
        /** The new file that is the farthest away from everything that is committed. */
        function farthest() {
            var model = sceneNow.model, rest = [], best = null, most = -1;
            for (var i = 0; i < model.rowEnd; i++) { var at = L.placeOf(sceneNow.layout, i); if (at) rest.push(at); }
            checkouts[3].forEach(function (f, path) {
                var p = L.placeOf(sceneNow.layout, node(3, path)), least = p ? Math.min.apply(null, rest.map(function (o) { return Math.hypot(o.x - p.x, o.y - p.y); })) : -1;
                if (least > most) { most = least; best = path; }
            });
            return best;
        }
        """;

    /// <summary>One of many new files is held, in a part of the map that has nothing else, and that part goes away.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("host.pause();")]
    public void When_the_held_file_goes_with_all_around_it_the_camera_shows_the_map(string live)
    {
        var host = Host(Marks + Many).Run("host.visit(3, farthest());" + live).Go(4000);
        Assert.StartsWith("held bulk/", host.Text("follow()"), StringComparison.Ordinal);

        host.Run("checkouts[3].clear(); save(3, []); checkouts[2].clear(); save(2, []);").Go(12_000);

        Assert.Equal("on -", host.Text("follow()"));
        Assert.True(host.Is("marks() > 0"), host.Text("marks() + ' ' + drawn()"));
        var there = host.Text("drawn()");
        host.Run(Reload).Go(2000).Run(Publish).Go(4000);
        Assert.Equal(there, host.Text("drawn()"));
    }

    /// <summary>The same while the page was away: the stored view is of a map that is not there any more.</summary>
    [Theory]
    [InlineData("host.visit(3, farthest());")]
    [InlineData("host.visit(3, farthest()); host.clearSelection();")]
    public void A_stored_view_of_what_is_gone_is_not_kept(string before)
    {
        var host = Host(Marks + Many).Run(before).Go(4000);

        host.Run("host.dispose(); checkouts[3].clear(); checkouts[2].clear(); gmMount();").Go(2000).Run(Publish).Go(6000);

        Assert.True(host.Is("marks() > 0"), host.Text("marks() + ' ' + drawn()"));
    }

    /// <summary>The list of another repository never comes. Nothing is waited for that cannot come.</summary>
    [Theory]
    [InlineData("not in the status")]
    [InlineData("not known")]
    [InlineData("no answer")]
    public void A_list_that_never_comes_does_not_keep_the_camera_at_an_empty_place(string other)
    {
        var host = Host(Marks + Many).Run("host.visit(3, farthest());").Go(4000);

        host.Run($$"""
            var other = '{{other}}', change = server.change;
            server.change = function (url) { return /pending\/1$/.test(url) ? { status: 500, body: {} } : change(url); };
            [2, 3].forEach(function (id) { checkouts[id].clear(); lists[id] = Object.assign({}, lists[id], { version: String(++versions), count: 0, entries: [] }); });
            var statuses = [2, 3].map(function (i) { return { repositoryId: i, count: 0, state: 'Known', version: lists[i].version }; });
            if (other === 'not known') statuses.push({ repositoryId: 1, count: null, state: 'Unknown', version: null });
            if (other === 'no answer') statuses.push({ repositoryId: 1, count: 2, state: 'Known', version: String(++versions) });
            host.setPending(statuses, false);
            """).Go(12_000);

        Assert.True(host.Is("marks() > 0"), host.Text("marks() + ' ' + drawn()"));
    }

    /// <summary>The move to the saved files waits for a moment. The camera does not go to the whole map before it.</summary>
    [Fact]
    public void From_an_empty_place_to_saved_files_it_is_one_movement()
    {
        var host = Host(Marks + Many + "var wholes = 0, lookAtWhole = C.lookAtWhole; C.lookAtWhole = function () { wholes++; return lookAtWhole.apply(this, arguments); };")
            .Run("host.visit(3, farthest());").Go(3000).Run("host.clearSelection(); save(3, ['A bulk/d0/F0.txt']);").Go(300);
        host.Run("host.visit(3, farthest());").Go(300);

        host.Run("checkouts[2].clear(); save(2, []); checkouts[3].clear(); save(3, ['M src/lib.cs']);").Go(12_000);

        Assert.Equal("0 true", host.Text("wholes + ' ' + holds(3, 'src/lib.cs')"));
    }

    /// <summary>The move to the saved file waits, and that file is thrown away before it.</summary>
    [Fact]
    public void A_move_to_saved_files_that_has_no_goal_any_more_ends_at_the_whole_map()
    {
        var host = Host(Marks + Many).Run("host.visit(3, farthest());").Go(3000).Run("host.clearSelection(); save(3, ['A bulk/d0/F0.txt']);").Go(300);
        host.Run("host.visit(3, farthest());").Go(300);

        host.Run("checkouts[2].clear(); save(2, []); checkouts[3].clear(); save(3, ['A new/file.cs']);").Go(100).Run("checkouts[3].clear(); save(3, []);").Go(12_000);

        Assert.True(host.Is("marks() > 0"), host.Text("marks() + ' ' + drawn()"));
    }

    /// <summary>After a reload the new files have no places until their lists are here. The camera waits there for them.</summary>
    [Fact]
    public void A_reload_waits_at_the_place_of_new_files()
    {
        var host = Host(Marks + Many).Run("host.visit(3, farthest());").Go(4000);
        var there = host.Text("drawn() + ' ' + follow()");

        host.Run(Reload).Go(3000).Run(Publish).Go(6000);

        Assert.Equal(there, host.Text("drawn() + ' ' + follow()"));
    }

    [Fact]
    public void A_view_that_the_person_moved_stays_where_it_is()
    {
        var host = Host(Marks + Many).Run("host.visit(3, farthest());").Go(4000).Run("host.zoom(1);").Go(2000);
        var there = host.Text("drawn()");

        host.Run("checkouts[3].clear(); save(3, []); checkouts[2].clear(); save(2, []);").Go(9000);

        Assert.Equal(there + " off -", host.Text("drawn() + ' ' + follow()"));
    }

    /// <summary>Nothing was held: the camera followed to some new files, and they go away.</summary>
    [Fact]
    public void What_the_camera_followed_to_goes_away_too()
    {
        var host = Host(Marks).Run("save(3, ['A bulk/x/1.txt', 'A bulk/x/2.txt']);").Go(9000);
        Assert.True(host.Is("holds(3, 'bulk/x/1.txt')"));

        host.Run("checkouts[3].clear(); save(3, []);").Go(12_000);

        Assert.True(host.Is("marks() > 0"), host.Text("marks() + ' ' + drawn()"));
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("commit, and the list is here first")]
    [InlineData("rename")]
    public void A_held_file_that_is_committed_or_renamed_with_many_others(string what)
    {
        var host = Host(Marks + Many).Run("host.visit(3, 'bulk/d9/F7.txt');").Go(4000);

        if (what == "rename")
        {
            host.Run("var old = Array.from(checkouts[3].keys()); checkouts[3].clear(); save(3, old.map(function (p) { return 'A ' + p.replace('bulk', 'moved'); }));").Go(12_000);
        }
        else
        {
            const string arrive = "host.load();", list = "checkouts[3].clear(); save(3, []);";
            host.Run("""
                var all = Array.from(checkouts[3].keys());
                server.data = gmData('many', ['api', 'web', 'lib'].map(function (name, i) { return { id: i + 1, name: name, dependsOn: i === 1 ? [1] : [], commits: gmRange(0, 7).map(function (c) { return { sha: name + c, at: 1000 * c + 100 * i, by: 'Ada', files: c > 5 ? i === 2 ? all.map(function (p) { return 'A ' + p; }) : ['M src/' + name + '.cs'] : [(c ? 'M' : 'A') + ' src/' + name + '.cs', 'A docs/' + name + c + '.md'] }; }) }; }), 6);
                server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 6; });
                tip = 6;
                """);
            if (what == "commit")
                host.Run(arrive + list).Go(20_000);
            else
                host.Run(list).Go(1000).Run(arrive).Go(20_000);
        }

        Assert.Equal(what == "rename" ? "on -" : "held bulk/d9/F7.txt", host.Text("follow()"));
        Assert.True(host.Is("marks() > 0"), host.Text("marks() + ' ' + drawn()"));
        Assert.True(host.Is(what == "rename" ? "holds(3, 'moved/d9/F7.txt')" : "holds(3, 'bulk/d9/F7.txt')"));
    }

    /// <summary>One file goes and its neighbours stay in the picture: the camera stays too.</summary>
    [Fact]
    public void When_only_the_held_file_goes_the_camera_stays()
    {
        var host = Host(Marks + "save(3, ['A src/new.cs', 'A src/other.cs']);").Run("host.visit(3, 'src/new.cs');").Go(4000);
        var there = host.Text("drawn()");

        host.Run("revert(3, 'src/new.cs');").Go(9000);

        Assert.Equal(there + " on -", host.Text("drawn() + ' ' + follow()"));
    }
}
