using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Activity;

/// <summary>What <c>activity-host.js</c> does between the page, the App and the modules.</summary>
[Trait("Category", "Slow")]
public sealed class ActivityHostScriptTests
{
    private const int UntilRest = 40_000;

    /// <summary>A person who was here before and is at the end.</summary>
    private static HostScripts Rested(string data = "gmThree('g1', 6)")
    {
        var host = new HostScripts(data).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000);
        Assert.Equal("Live", host.Text("last().playback.state"));
        Assert.Equal(0, host.Number("world.frames.size"));
        return host;
    }

    [Fact]
    public void The_first_visit_loads_plays_to_the_end_and_rests_without_frames()
    {
        var host = new HostScripts("gmThree('g1', 12)").Open().Run("host.setSpeed(2);");
        Assert.Equal("open Playing", host.Text("last().phase + ' ' + last().playback.state"));
        Assert.InRange(host.Number("server.most"), 2, 4);

        host.Go(UntilRest);

        Assert.Equal("Live true lib11", host.Text("last().playback.state + ' ' + last().playback.atEnd + ' ' + last().moment.sha"));
        Assert.Equal("36 0 true", host.Text("shown[shown.length - 1].join(' ')"));
        Assert.Equal("", host.Text("parts.author.textContent")); // the map is at Now, which is no commit
        var draws = host.Number("drawing.draws");
        Assert.True(draws > 100);
        host.Go(5000);
        Assert.Equal((draws, 0d, 0d), (host.Number("drawing.draws"), host.Number("world.frames.size"), host.Number("world.timers.size")));
    }

    [Fact]
    public void While_it_plays_dotnet_hears_of_each_step_but_at_most_twice_in_a_second()
    {
        var host = new HostScripts("gmThree('g1', 40)").Open().Run("host.setSpeed(2);").Go(1000).Run("reports = [];").Go(10_000);

        Assert.Equal("Playing", host.Text("last().playback.state"));
        Assert.InRange(host.Number("reports.length"), 5, 21);
        Assert.True(host.Is("last().moment.position === shown[shown.length - 1][0]"));

        host.Run("host.setSpeed(8);").Go(500).Run("reports = []; shown = [];").Go(5_000);
        Assert.InRange(host.Number("reports.length"), 8, 11);
        Assert.True(host.Number("shown.length") > host.Number("reports.length"));
    }

    [Fact]
    public void Without_a_renderer_the_data_is_there_and_the_report_says_why_there_is_no_map()
    {
        var host = new HostScripts().Run("var kept = window.grayMoonActivity.renderer; window.grayMoonActivity.renderer = undefined;").Open();
        Assert.Equal("open No renderer is loaded.", host.Text("last().phase + ' ' + last().rendererError"));
        Assert.Equal(3, host.Run("host.last();").Go().Number("host.outline(0, 100).total"));

        host.Run("window.grayMoonActivity.renderer = kept; host.tryAgain();").Go();
        Assert.True(host.Is("last().rendererError === null && drawing.draws > 0"));
    }

    [Fact]
    public void A_renderer_that_is_not_ready_is_called_again_until_it_is()
    {
        // The camera comes to rest long before the renderer is ready.
        var host = Rested().Run("drawing.unready = 1e6; host.zoom(1);").Go(5000).Run("var draws = drawing.draws;").Go(1000);
        Assert.InRange(host.Number("drawing.draws - draws"), 30, 70);

        host.Run("drawing.unready = 3; draws = drawing.draws;").Go(5000);
        Assert.Equal([0, 4, 0], host.Get<int[]>("[drawing.unready, drawing.draws - draws, world.frames.size]"));
    }

    [Fact]
    public void A_renderer_that_fails_is_ended_and_begins_again_only_when_asked()
    {
        var host = Rested().Run("drawing.fails = true; host.fit();").Go();
        Assert.Equal("The GPU is gone. 1 1", host.Text("last().rendererError + ' ' + drawing.made + ' ' + drawing.ended"));

        host.Run("drawing.fails = false; host.zoom(1);").Go();
        Assert.Equal(1, host.Number("drawing.made"));
        host.Run("host.tryAgain();").Go();
        Assert.Equal("null 2", host.Text("last().rendererError + ' ' + drawing.made"));
    }

    [Fact]
    public void A_renderer_that_fails_while_the_map_rests_is_reported()
    {
        // The browser took the graphics away: the renderer asks for one frame and fails in it. Before that nothing draws.
        var host = Rested().Run("drawing.fails = true; var draws = drawing.draws;").Go(3000);
        Assert.Equal("null 0 0", host.Text("last().rendererError + ' ' + (drawing.draws - draws) + ' ' + world.frames.size"));

        host.Run("drawing.ask();").Go();
        Assert.Equal("The GPU is gone. 1 0", host.Text("last().rendererError + ' ' + drawing.ended + ' ' + world.frames.size"));
    }

    [Fact]
    public void A_renderer_that_fails_while_the_page_is_hidden_is_reported_when_it_is_seen_again()
    {
        var host = Rested().Run("page.hidden = true; page.fire('visibilitychange'); drawing.fails = true; var draws = drawing.draws; drawing.ask();").Go(3000);
        Assert.Equal("null 0 0", host.Text("last().rendererError + ' ' + drawing.ended + ' ' + world.frames.size"));

        host.Run("page.hidden = false; page.fire('visibilitychange');").Go();
        Assert.Equal("The GPU is gone. 1 0", host.Text("last().rendererError + ' ' + drawing.ended + ' ' + world.frames.size"));
    }

    [Fact]
    public void A_piece_that_fails_ends_the_load_and_try_again_loads_all_of_it()
    {
        var host = new HostScripts().Run("server.change = function (url) { return /chunks\\/g1\\/2/.test(url) ? { status: 500, body: { detail: 'The database is busy.' } } : null; };").Open();
        Assert.Equal("failed The database is busy.", host.Text("last().phase + ' ' + last().error"));
        Assert.Equal(0, host.Number("server.open.length"));

        host.Run("server.change = function () { return null; }; host.tryAgain();").Go();
        Assert.Equal("open null", host.Text("last().phase + ' ' + last().error"));
    }

    [Fact]
    public void A_damaged_piece_is_a_failed_load_and_not_a_map()
    {
        var host = new HostScripts().Run("server.data.chunks[1].events.kind = [1];").Open();
        Assert.Equal("failed", host.Text("last().phase"));
        Assert.False(host.Is("last().error === null"));
    }

    [Fact]
    public void A_failed_load_of_newer_data_leaves_the_map_and_says_so()
    {
        var host = Rested().Run("server.change = function () { return { status: 500, body: {} }; }; host.load();").Go();
        Assert.Equal("open The App answered with status 500.", host.Text("last().phase + ' ' + last().loadError"));
        Assert.Equal(18, host.Number("last().stepCount"));

        host.Run("server.change = function () { return null; }; host.tryAgain();").Go();
        Assert.True(host.Is("last().loadError === null"));
    }

    /// <summary>
    /// `gmHistories(generation, read, more)`: as many commits as `read` says for each repository; null is one whose first read is not over. `told`: each other line, with the
    /// share of the bar.
    /// </summary>
    private const string Histories = """
        function gmHistories(generation, read, state) {
            var data = gmData(generation, read.map(function (count, i) { return { id: i + 1, name: 'repository' + i, commits: gmRange(0, count || 0).map(function (c) { return { sha: generation + i + '-' + c, at: 1000 * c + i, files: ['A f' + c + '.cs'] }; }) }; }));
            read.forEach(function (count, i) { if (count === null) { data.manifest.repositories[i].coverage = null; data.manifest.repositories[i].state = state || 'Loading'; } });
            server.data = data;
        }
        function gmLine() {
            return [parts.progressText.textContent, parts.progress.style.width, parts.progress.parentNode.attributes['aria-valuenow']].join(' ');
        }
        """;

    [Fact]
    public void It_waits_for_the_first_histories_while_they_are_read_and_opens_by_itself_when_each_has_an_answer()
    {
        var host = new HostScripts().Run(Histories + "gmHistories('g1', [3, null, null]);").Open();
        Assert.Equal("waiting", host.Text("last().phase"));
        Assert.Equal("Loading commits... 33% 33", host.Text("gmLine()"));

        // The share is written by the script: .NET has nothing to render for it.
        host.Run("reports = []; gmHistories('g2', [3, 1, null], 'Missing'); host.load();").Go();
        Assert.Equal("Loading commits... 67% 67", host.Text("gmLine()"));
        Assert.Equal(0, host.Number("reports.length"));

        // Any answer is one, also that it could not be read. Nothing takes the place of the full bar before the first piece is here.
        host.Run("gmHistories('g3', [3, 1, null], 'Failed'); server.change = function (url) { return /manifest/.test(url) ? null : 'never'; }; host.load();").Go();
        Assert.Equal("loading", host.Text("last().phase"));
        Assert.Equal("Loading commits... 100% 100", host.Text("gmLine()"));

        host.Run("server.change = function (url) { return /chunks/.test(url) ? 'never' : null; };").Go();
        Assert.Equal("Loading the history... 35% 35", host.Text("gmLine()"));
        host.Run("server.change = function () { return null; };").Go();
        Assert.Equal("open 4", host.Text("last().phase + ' ' + last().stepCount"));
    }

    /// <summary>A history comes as a whole, so a count would stand still at 0 commits in 0 repositories until the first one is there.</summary>
    [Theory]
    [InlineData("[null, null]", "0% 0")]
    [InlineData("[1, null]", "50% 50")]
    [InlineData("[0, null]", "50% 50")]
    [InlineData("[1, 1233, null, null]", "50% 50")]
    public void The_text_has_no_numbers_and_the_bar_is_the_share_of_the_repositories(string read, string expected) =>
        Assert.Equal("Loading commits... " + expected, new HostScripts().Run(Histories + $"gmHistories('g1', {read});").Open().Text("gmLine()"));

    /// <summary>A repository can join or leave meanwhile.</summary>
    [Theory]
    [InlineData("[2, 1, null, null]", "50% 50")]
    [InlineData("[5, 0, null, null, null, null, null]", "50% 50")]
    [InlineData("[5, null]", "50% 50")]
    [InlineData("[2, 1, 4, null]", "75% 75")]
    public void The_bar_never_goes_back(string read, string expected)
    {
        var host = new HostScripts().Run(Histories + "gmHistories('g1', [5, 0, null, null]);").Open();
        Assert.Equal("Loading commits... 50% 50", host.Text("gmLine()"));
        host.Run($"gmHistories('g2', {read}); host.load();").Go();
        Assert.Equal("Loading commits... " + expected, host.Text("gmLine()"));
    }

    [Fact]
    public void When_the_last_repository_leaves_while_its_history_is_read_the_map_says_that_there_is_none()
    {
        var host = new HostScripts().Run(Histories + "gmHistories('g1', [null]);").Open().Run("gmHistories('g2', []); host.load();").Go();
        Assert.Equal("empty Loading commits... 0% 0", host.Text("last().phase + ' ' + gmLine()"));
    }

    [Fact]
    public void Histories_that_are_there_already_are_not_waited_for()
    {
        var host = new HostScripts().Run(Histories + "gmHistories('g1', [3, 1]); server.change = function (url) { return /manifest/.test(url) ? null : 'never'; };").Open();
        Assert.Equal("Loading the history... 0% 0", host.Text("gmLine()"));
    }

    [Fact]
    public void A_generation_that_is_gone_while_it_loads_is_replaced_by_the_new_one()
    {
        var host = new HostScripts().Run("gmMount();").Go(32).Run("server.data = gmThree('g2', 7);").Go(400);
        Assert.Equal("open 21", host.Text("last().phase + ' ' + last().stepCount"));
        Assert.Equal(2, host.Number("server.asked.filter(function (u) { return /manifest/.test(u); }).length"));
    }

    [Fact]
    public void Requests_that_end_with_their_generation_are_no_problem_to_report()
    {
        // One piece answers that the generation is gone while the others are still on their way.
        var host = new HostScripts().Run("""
            server.change = function (url) { return /g1\/0$/.test(url) && /paths/.test(url) ? { status: 409, body: {} } : /g1/.test(url) ? 'never' : null; };
            gmMount();
            """).Go(32).Run("server.data = gmThree('g2', 7);").Go(400);
        Assert.Equal("open 21 ", host.Text("last().phase + ' ' + last().stepCount + ' ' + world.warnings.join('; ')"));
    }

    [Fact]
    public void Newer_data_waits_for_the_hand_and_keeps_the_commit_the_pin_and_the_selection()
    {
        var host = Rested().Run("host.goTo(2, 'web3'); host.select(1, 'src/api.cs');").Go(8000).Run("""
            var from = gmScreen(1, 'src/api.cs'), to = { x: from.x + 60, y: from.y + 40 };
            press(from); move({ x: from.x + 30, y: from.y }); move(to); server.data = gmThree('g2', 8); host.load();
            """).Go(1000);
        Assert.Equal(18, host.Number("last().stepCount"));

        host.Run("release(to);").Go(1000);

        Assert.Equal("24 web3 src/api.cs true Paused", host.Text("last().stepCount + ' ' + last().moment.sha + ' ' + last().selection.path + ' ' + last().selection.isPinned + ' ' + last().playback.state"));
        Assert.Equal([1, 1], host.Get<int[]>("[drawing.made, drawing.ended + 1]"));
    }

    /// <summary>Nobody hears the release when the page or the map goes out of sight, and new data waits for the hand.</summary>
    [Theory]
    [InlineData("page.hidden = true; page.fire('visibilitychange');", "page.hidden = false; page.fire('visibilitychange');")]
    [InlineData("host.setShown(false);", "host.setShown(true);")]
    public void A_drag_of_the_scrubber_that_is_cut_off_moves_nothing_and_holds_nothing(string hide, string show)
    {
        var host = Rested().Run("host.goTo(3, 'lib5'); timelineCalls.begin(); timelineCalls.preview(4);").Go();
        Assert.Equal(4, host.Number("shown[shown.length - 1][0]"));

        host.Run($"server.data = gmThree('g2', 8); host.load(); {hide}").Go().Run(show).Go(1000);

        Assert.Equal("1 24 Paused", host.Text("world.cutDrags + ' ' + last().stepCount + ' ' + last().playback.state"));
        Assert.Equal("lib5", host.Text("last().moment.sha")); // where the drag began, and not where the thumb was
    }

    [Fact]
    public void The_scrubber_holds_newer_data_too()
    {
        var host = Rested().Run("timelineCalls.begin(); timelineCalls.preview(4); reports = []; server.data = gmThree('g2', 8); host.load();").Go(1000);
        Assert.Equal(4, host.Number("shown[shown.length - 1][0]"));
        Assert.True(host.Is("reports.every(function (r) { return r.stepCount === 18; })"));

        host.Run("timelineCalls.commit();").Go(1000);
        Assert.Equal("24 api1", host.Text("last().stepCount + ' ' + last().moment.sha"));
    }

    [Fact]
    public void A_key_before_there_is_a_map_does_nothing_then_and_later()
    {
        const string Now = "[last().phase, last().playback.state, last().stepCount, last().isFollowing, last().moment && last().moment.sha].join(' ')";
        var expected = new HostScripts().Open().Text(Now);
        var host = new HostScripts().Run("server.change = function () { return 'never'; };").Open();
        host.Run("[' ', 'l', 'f', ']', 'Home', 'End', 'Enter', '/'].forEach(function (key) { page.fire('keydown', { key: key, target: page.body, preventDefault: function () { throw new Error(key); } }); });").Go();
        Assert.Equal("loading", host.Text("last().phase.toLowerCase()"));
        Assert.Equal(0, host.Number("named('OnFocusSearch').length + named('OnOpen').length"));
        host.Run("server.change = function () { return null; };").Go(400);
        Assert.Equal(expected, host.Text(Now));
    }

    [Fact]
    public void The_overview_notes_what_a_person_has_to_know_and_counts_those_without_commits()
    {
        var host = new HostScripts();
        host.Run("""
            var commits = [{ sha: 'c1', at: 100, files: ['A src/a.cs'] }];
            server.data = gmData('n', [{ id: 1, name: 'worked', commits: commits }, { id: 2, name: 'parent', coverage: 'InParent' }, { id: 3, name: 'none' }, { id: 4, name: 'edited', coverage: 'InParent' },
                { id: 5, name: 'shallow', coverage: 'Shallow' }, { id: 6, name: 'orphan', coverage: 'ParentMissing' }, { id: 7, name: 'detached', coverage: 'Detached' }, { id: 8, name: 'away', coverage: 'Unavailable' },
                { id: 9, name: 'old', state: 'Stale', coverage: 'InParent' }, { id: 10, name: 'broken', state: 'Failed' }, { id: 11, name: 'empty', coverage: 'Unborn' }]);
            """).Open().Run("host.setPending([{ repositoryId: 2, count: 0 }, { repositoryId: 4, count: 3 }]);").Go(3000);

        Assert.Equal("shallow,orphan,detached,away,old,broken,empty", host.Text("last().overview.notes.map(function (n) { return n.name; }).join()"));
        // Every repository without a commit is in one of the two; what is known of uncommitted files stays beside its name.
        const string Quiet = "last().overview.withoutCommits.map(function (n) { return [n.repositoryId, n.name, n.pendingCount].join(' '); }).join()";
        Assert.Equal("2 parent 0,3 none ,4 edited 3", host.Text(Quiet));
        // Uncommitted files are about now.
        host.Run("host.goTo(1, 'c1'); host.previous();").Go(1000);
        Assert.Equal("2 parent ,3 none ,4 edited ", host.Text(Quiet));
    }

    /// <summary>The words are about the commit that the person was at. At Now there is none, and a later stop is another one.</summary>
    [Fact]
    public void Now_has_no_word_about_a_commit_that_a_rewrite_removed()
    {
        var host = Rested().Run("host.goTo(1, 'api5');").Go().Run("server.data = gmThree('g2', 5); host.load();").Go(1000);
        Assert.Equal("rewritten", host.Text("last().notice"));
        host.Run("host.last();").Go(1000);
        Assert.True(host.Is("last().isNow && last().notice === null"));
        host.Run("host.previous();").Go(1000);
        Assert.True(host.Is("!last().isNow && last().notice === null"));

        // The newest commits are rewritten while the map is at Now, also with Live.
        foreach (var way in new[] { "host.last();", "host.goLive();" })
        {
            host = Rested().Run(way + " var told = reports.length;").Go(6000).Run("server.data = gmThree('g2', 5); host.load();").Go(3000);
            Assert.True(host.Is("last().isNow && reports.slice(told).every(function (r) { return r.notice === null; })"), way);
        }
    }

    [Fact]
    public void A_commit_that_a_rewrite_removed_is_said()
    {
        var host = Rested().Run("host.goTo(1, 'api5');").Go().Run("server.data = gmThree('g2', 5); host.load();").Go(1000);
        // The last commit before it in the story, of any repository.
        Assert.Equal("rewritten lib4", host.Text("last().notice + ' ' + last().moment.sha"));
        host.Run("host.dismissNotice();").Go();
        Assert.True(host.Is("last().notice === null"));
    }

    [Fact]
    public void The_same_commits_with_another_description_are_not_loaded_again()
    {
        var host = Rested().Run("server.asked = []; server.data.manifest.repositories[1].state = 'Failed'; server.data.manifest.repositories[1].error = 'no access'; host.load();").Go();
        Assert.Equal(1, host.Number("server.asked.length"));
        Assert.Equal("web no access", host.Text("last().overview.notes.map(function (n) { return n.name + ' ' + n.error; }).join()"));

        host.Run("server.data.manifest.repositories[1].state = 'Ready'; delete server.data.manifest.repositories[1].error; host.load();").Go();
        Assert.Equal(0, host.Number("last().overview.notes.length"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(48)]
    [InlineData(400)]
    [InlineData(4000)]
    public void Disposal_leaves_nothing_at_any_moment_and_can_be_repeated(int after)
    {
        var host = new HostScripts().Run("gmMount();").Go(after).Run("host.dispose(); host.dispose();");

        Assert.Equal([0, 0, 0, 0, 0, 1], host.Get<int[]>("[world.listeners, world.observers, world.timers.size, world.frames.size, server.open.length, timelineEnds]"));
        Assert.True(host.Is("drawing.made === drawing.ended"));
        host.Run("reports = []; host.load(); host.play(); host.outline(0, 5); host.search('a'); server.asked = [];").Go(2000);
        Assert.Equal([0, 0, 0, 0], host.Get<int[]>("[reports.length, server.asked.length, world.timers.size, world.frames.size]"));
        Assert.Empty(host.Get<string[]>("world.warnings"));
    }

    [Fact]
    public void Disposal_in_the_middle_of_a_drag_is_clean()
    {
        var host = Rested().Run("var from = gmScreen(1, ''); press(from); move({ x: from.x + 30, y: from.y }); server.data = gmThree('g2', 8); host.load();").Go().Run("host.dispose();").Go();
        Assert.Equal([0, 0, 0, 0], host.Get<int[]>("[world.listeners, world.timers.size, world.frames.size, server.open.length]"));
    }

    [Theory]
    [InlineData("page.hidden = true; page.fire('visibilitychange');", "page.hidden = false; page.fire('visibilitychange');")]
    [InlineData("gmSights(false, [root, world.timeline]);", "gmSights(true, [root, world.timeline]);")]
    [InlineData("host.setShown(false);", "host.setShown(true);")]
    public void Out_of_view_nothing_moves_and_nothing_is_loaded(string hide, string show)
    {
        var host = new HostScripts().Open().Run("host.setSpeed(2); " + hide + "var position = shown.length, draws = drawing.draws; server.data = gmThree('g2', 7); host.load();").Go(3000);
        Assert.Equal([0, 0], host.Get<int[]>("[shown.length - position, drawing.draws - draws]"));
        Assert.Equal(0, host.Number("world.frames.size"));

        host.Run(show).Go(1000);
        Assert.Equal(21, host.Number("last().stepCount"));
        Assert.True(host.Is("drawing.draws > draws && shown.length > position"));
    }

    /// <summary>In a low window the map can be scrolled away while the timeline is still there: what the person does with it has to go on.</summary>
    [Fact]
    public void The_playback_and_the_keys_go_on_while_only_the_map_is_scrolled_away()
    {
        var host = Rested().Run("""
            host.goTo(1, 'api0'); gmSights(false, [parts.stage, root]); var from = shown.length; host.play();
            """).Go(3000);
        Assert.True(host.Is("shown.length > from + 1"));
        host.Run("host.pause(); key('Home');").Go();
        Assert.Equal(0, host.Number("shown[shown.length - 1][0]"));

        host.Run("host.play(); gmSights(false, [world.timeline]); from = shown.length;").Go(3000);
        Assert.Equal([0, 0], host.Get<int[]>("[shown.length - from, world.frames.size]"));
    }

    /// <summary>The file viewer lies over the map. The timeline is beside it and goes on, and with it the reports for the list of the files.</summary>
    [Fact]
    public void A_covered_map_is_not_drawn_and_its_playback_goes_on()
    {
        var host = Rested().Run("host.goTo(1, 'api0'); host.setCovered(true);").Go().Run("var draws = drawing.draws, at = JSON.stringify(drawing.at), from = shown.length, told = reports.length; host.play();").Go(3000);
        Assert.True(host.Is("parts.stage.inert && shown.length > from + 1 && reports.length > told && last().moment.sha !== 'api0'"));
        Assert.Equal(0, host.Number("drawing.draws - draws"));

        host.Run("host.pause(); host.goTo(2, 'web2'); host.select(1, ''); var steps = last().stepCount; server.data = gmThree('g2', 7); host.load();").Go(3000);
        Assert.Equal(0, host.Number("drawing.draws - draws"));
        Assert.True(host.Is("last().stepCount > steps && last().selection.repositoryId === 1"));
        Assert.Equal(0, host.Number("world.frames.size")); // nothing plays, so it asks for no frame

        host.Run("host.setCovered(false);").Go(2000);
        Assert.True(host.Is("!parts.stage.inert && drawing.draws > draws"));
    }

    /// <summary>
    /// After a reload with a file open the stars are behind the panel as they were before it, and the person sees no other panel until the file is closed. One picture is enough for that:
    /// the map itself is not seen. In the usual look nothing of it is, so nothing is drawn.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void A_map_that_begins_covered_draws_one_still_picture_for_the_space_of_the_theatre_mode(bool isTheatre, int draws)
    {
        var host = new HostScripts("gmThree('g1', 6)").Run("world.isCovered = true;" + (isTheatre ? "" : "stored.set('graymoon.activity.v1.sky', '0');")).Open().Go(6000);
        Assert.Equal("open", host.Text("last().phase"));
        Assert.True(host.Is($"parts.stage.inert && ('data-activity-theatre' in root.attributes) === {(isTheatre ? "true" : "false")}"));
        Assert.Equal(draws, host.Number("drawing.draws"));

        host.Run("host.pause();").Go(1000);
        Assert.Equal([draws, 0], host.Get<int[]>("[drawing.draws, world.frames.size]"));

        host.Run("host.setCovered(false);").Go(1000);
        Assert.True(host.Is($"!parts.stage.inert && drawing.draws > {draws}"));
    }

    /// <summary>The fade of a commit and its circles are on their way when the file opens, and the next change of the size comes before they end: the picture stays, so it has their end.</summary>
    [Theory]
    [InlineData("drawing.list.pulses.count > 0")]
    [InlineData("drawing.list.fade < 0.5")]
    public void The_still_picture_has_every_fade_and_circle_at_its_end(string isOnItsWay)
    {
        var host = Rested().Run("host.setFollowing(true); host.goTo(1, 'api0');").Go(3000).Run("host.next(); gmTurn(16);");
        for (var i = 0; i < 100 && !host.Is(isOnItsWay); i++)
            host.Run("gmTurn(16);");
        Assert.True(host.Is(isOnItsWay));

        host.Run("host.setCovered(true); var draws = drawing.draws; gmStageAt(10, 20, 1100, 720); gmSized(parts.stage, parts.space); gmTurn(16);");
        Assert.Equal([1, 1, 0], host.Get<int[]>("[drawing.draws - draws, drawing.list.fade, drawing.list.pulses.count]"));
    }

    /// <summary>A renderer that is not ready goes on with the same picture. With another list for each moment of a playback it would begin again each time.</summary>
    [Fact]
    public void A_renderer_that_is_not_ready_gets_the_same_still_picture_again_while_it_plays()
    {
        var host = Rested().Run("host.goTo(1, 'api0'); host.setCovered(true);").Go(1000)
            .Run("host.play(); var draws = drawing.draws, moments = shown.length; drawing.unready = 200; gmStageAt(10, 20, 1100, 720); gmSized(parts.stage, parts.space); gmTurn(16); var version = drawing.list.version;").Go(2500);
        Assert.True(host.Is("drawing.draws - draws > 50 && shown.length > moments + 1 && drawing.list.version === version"));

        host.Run("drawing.unready = 0;").Go(100).Run("draws = drawing.draws;").Go(1000);
        Assert.Equal(0, host.Number("drawing.draws - draws"));
    }

    /// <summary>The camera goes to what the playback showed meanwhile, and not before the map is seen again.</summary>
    [Theory]
    [InlineData("host.goTo(1, 'api0');")]
    [InlineData("key('End');")] // the whole map, where the next commit is in the picture already, only too small
    public void The_camera_of_a_covered_map_stays_and_follows_afterwards(string from)
    {
        const string Camera = "JSON.stringify([drawing.at.k, drawing.at.x, drawing.at.y].map(Math.round))";
        HostScripts Shown() => Rested().Run("host.setFollowing(true); " + from).Go(3000);
        var open = Shown().Go(3000).Run("host.goTo(2, 'web2');").Go(3000); // as long after the last target as below
        var host = Shown().Run($"var before = {Camera}; host.setCovered(true); host.goTo(2, 'web2');").Go(3000);
        Assert.True(host.Is($"{Camera} === before"));
        Assert.NotEqual(host.Text("before"), open.Text(Camera));

        host.Run("host.setCovered(false);").Go(3000);
        Assert.Equal(open.Text(Camera), host.Text(Camera));
    }

    [Fact]
    public void Only_the_keys_of_the_timeline_reach_a_covered_map()
    {
        var host = Rested().Run("host.goTo(2, 'web2'); host.select(1, 'src/api.cs'); host.setCovered(true);").Go().Run("""
            calls = [];
            function told() { return [last().isFollowing, last().isSoundOn, last().selection && last().selection.path].join(); }
            var before = told(), taken = ['ArrowLeft', '+', '-', '0', 'f', 'm', 'Enter', '/'].filter(function (k) { return key(k).defaultPrevented; });
            if (key('ArrowDown', null, { altKey: true }).defaultPrevented) taken.push('the next file');
            """).Go();
        Assert.Equal("", host.Text("taken.join()"));
        Assert.True(host.Is("told() === before && named('OnOpen').length + calls.filter(function (c) { return c[0] === 'OnFocusSearch'; }).length === 0"));

        Assert.True(host.Is("[' ', ' ', '[', ']', 'End', 'l', 'Home'].every(function (k) { return key(k).defaultPrevented; })"));
        Assert.Equal(0, host.Go().Number("shown[shown.length - 1][0]"));

        host.Run("host.setCovered(false);").Go();
        Assert.True(host.Is("key('f').defaultPrevented"));
    }

    /// <summary>The timeline and the panel are beside the map in the page. Their buttons take the keys of the map as they did inside of it, and anything else does not.</summary>
    [Fact]
    public void The_keys_work_from_the_timeline_and_the_panel_outside_of_the_map()
    {
        var host = Rested().Run("""
            root.contains = world.timeline.contains = parts.panel.contains = function (e) { return e.place === this; };
            function from(place) { return Object.assign(gmElement('button'), { place: place }); }
            """);
        Assert.Equal([true, true, true, false], host.Get<bool[]>("[root, world.timeline, parts.panel, null].map(function (place) { return key('f', from(place)).defaultPrevented; })"));
    }

    /// <summary>
    /// Where the focus is decides. The brackets and l are the timeline's in the whole page. Space, Home and End scroll or press in a document, a picture, a tree and the panel, and there
    /// they stay. A text that is written or read keeps all of them.
    /// </summary>
    [Fact]
    public void The_keys_of_the_timeline_leave_space_home_and_end_to_what_has_the_focus()
    {
        var host = Rested().Run("""
            [root, article, parts.stage, world.timeline, parts.panel].forEach(function (part) { part.contains = function (e) { return (e.places || []).indexOf(this) >= 0; }; });
            function from(tag, places, more) { return Object.assign(gmElement(tag), { places: places, up: null }, more || {}); }
            function taken(target) { return [' ', 'Home', '[', ']', 'End', 'l', 'f', '0'].filter(function (k) { return key(k, target).defaultPrevented; }).join(''); }
            """);
        foreach (var nowhere in new[] { "page.body", "page.documentElement", "from('div', [root, article, parts.stage])", "from('div', [article, world.timeline])" })
            Assert.Equal(" Home[]Endlf0", host.Text($"taken({nowhere})"));
        Assert.Equal("[]lf0", host.Text("taken(from('div', [article, parts.panel]))"));
        Assert.Equal("[]lf0", host.Text("taken(from('div', [root, article, parts.panel]))")); // the panel inside of the map
        Assert.Equal("[]l", host.Text("taken(from('article', [article]))")); // a rendered document, a picture or a tree beside the map
        Assert.Equal("[]l", host.Text("taken(from('a', []))")); // the menu of the App
        // A button that was clicked keeps the focus. Space presses it, and the rest is as without it.
        Assert.Equal("Home[]Endlf0", host.Text("taken(from('button', [article, world.timeline]))"));
        Assert.Equal("Home[]Endlf0", host.Text("taken(from('button', [root, article, parts.stage]))"));
        Assert.Equal("[]lf0", host.Text("taken(from('button', [root, article, parts.panel]))")); // the icon of a file, in a list that scrolls
        Assert.Equal("[]l", host.Text("taken(from('button', [article]))")); // of the viewer
        host.Run("host.setCovered(true);").Go();
        Assert.Equal("[]l", host.Text("taken(from('article', [article]))"));
        Assert.Equal(" Home[]Endl", host.Text("taken(page.body)"));
        host.Run("page.over = [Object.assign(gmElement(), { mark: '[aria-modal=\"true\"]', getClientRects: function () { return [1]; } })]; window.getComputedStyle = function () { return { visibility: 'visible' }; };");
        Assert.Equal("", host.Text("taken(from('article', [article])) + taken(page.body)"));
        host.Run("page.over = [];");
        foreach (var field in new[] { "input", "textarea", "[contenteditable]", "[role=\"textbox\"]", ".monaco-editor" })
            Assert.Equal("", host.Text($"taken(from('article', [article], {{ closest: function (s) {{ return s.split(', ').indexOf({System.Text.Json.JsonSerializer.Serialize(field)}) >= 0 ? this : null; }} }}))"));
    }

    /// <summary>What the page does at a stop: a moment where a commit is shown, also while commits are played.</summary>
    [Fact]
    public void The_report_says_where_the_timeline_is()
    {
        const string Stop = "[last().stop.isNow, last().stop.arrived, last().stop.isPlaying, last().stop.moment && last().stop.moment.sha].join()";
        var host = Rested();
        Assert.Equal("true,true,false,", host.Text(Stop)); // Live alone is no playback
        host.Run("host.goTo(2, 'web2');").Go(500);
        Assert.Equal("false,false,false,web2", host.Text(Stop));
        host.Run("host.setShowsCommit(true);").Go(600);
        Assert.Equal("g1 commit 2 true", host.Text("[last().stop.moment.generation, last().stop.moment.comparison, last().stop.moment.repositoryId, last().stop.moment.stepIndex === last().moment.position - 1].join(' ')"));
        host.Run("host.setShowsCommit(false);").Go(600);
        Assert.Equal("branch", host.Text("last().stop.moment.comparison"));

        host.Run("host.goTo(1, 'api0'); host.play();").Go(600);
        Assert.True(host.Is("last().stop.isPlaying && last().stop.moment.sha === last().moment.sha"));
        host.Run("host.pause();").Go(600);
        Assert.True(host.Is("!last().stop.isPlaying && last().stop.moment !== null"));
        host.Run("host.first();").Go(600);
        Assert.Equal("false,false,false,", host.Text(Stop)); // before the first commit

        host.Run("host.last(); host.goLive();").Go(600).Run("server.data = gmThree('g2', 7); host.load();").Go(200);
        Assert.Equal("true,false,true,", host.Text(Stop)); // new commits are on their way
    }

    /// <summary>The first visit plays by itself, and the page reads its commits as those of a replay. At its end it is at Now.</summary>
    [Fact]
    public void A_story_that_began_with_the_map_is_at_its_commits()
    {
        var host = new HostScripts().Open().Go(2000);
        Assert.True(host.Is("last().playback.state === 'Playing' && last().playback.isNow && !last().isNow && !last().stop.isNow && last().stop.isPlaying && last().stop.moment.sha === last().moment.sha"));

        host.Run("host.last();").Go(600);
        Assert.True(host.Is("last().isNow && last().stop.isNow && last().stop.moment === null"));
    }

    /// <summary>The person made the first commits of a new Feature in the open page, and goes on with the files that are not committed.</summary>
    [Fact]
    public void The_first_commits_of_an_open_map_leave_the_page_at_now()
    {
        var host = new HostScripts("gmThree('g0', 0)").Open().Run("server.data = gmThree('g1', 2); host.load();").Go(900);
        Assert.True(host.Is("last().playback.state === 'Playing' && last().stop.isNow && last().stop.moment === null"), host.Text("JSON.stringify(last().playback)"));

        // More of them, while the first ones are played.
        host.Run("server.data = gmThree('g2', 4); host.load();").Go(900);
        Assert.True(host.Is("last().stepCount === 12 && last().playback.state === 'Playing' && last().stop.isNow"));
        host.Run("host.replay();").Go(1500);
        Assert.False(host.Is("last().stop.isNow"));
    }

    /// <summary>The map can open before the histories were read. What comes then was not made just now: it is the story of a first visit.</summary>
    [Fact]
    public void Histories_that_are_read_after_the_map_opened_are_a_story_too()
    {
        var host = new HostScripts("gmThree('g0', 0)").Run("server.data.manifest.repositories.forEach(function (r) { r.state = 'Reading'; r.spineCount = 0; });").Open().Run("server.data = gmThree('g1', 2); host.load();").Go(2000);

        Assert.True(host.Is("last().playback.state === 'Playing' && !last().stop.isNow && last().stop.moment !== null"), host.Text("JSON.stringify(last().playback)"));
    }

    /// <summary>Enter and a double click open the file as the stop has it, and nothing without one.</summary>
    [Fact]
    public void Enter_and_a_double_click_open_the_file_in_the_page()
    {
        const string Called = "JSON.stringify(calls)", Opened = """[["OnOpen",{"repositoryId":1,"path":"src/api.cs"}]]""";
        var host = new HostScripts("gmThree('g1', 6)").Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000).Run("host.goTo(1, 'api2');").Go(3000);
        host.Run("calls = []; key('Enter'); host.select(1, 'src');").Go(1000).Run("key('Enter');").Go();
        Assert.Equal("[]", host.Text(Called));

        host.Run("host.select(1, 'src/api.cs');").Go(3000).Run("key('Enter');").Go();
        Assert.Equal(Opened, host.Text(Called));
        // A key that is held sends itself again and again.
        host.Run("calls = []; key('Enter'); var held = [1, 2, 3].map(function () { return key('Enter', null, { repeat: true }).defaultPrevented; });").Go();
        Assert.Equal(Opened, host.Text(Called));
        Assert.True(host.Is("held.every(Boolean)"));
        host.Run("calls = []; var f = gmScreen(1, 'src/api.cs'); press(f); release(f); press(f); release(f);").Go(500);
        Assert.Equal(Opened, host.Text(Called));

        host.Run("host.goTo(1, 'api0'); host.play();").Go(300).Run("host.select(1, 'src/api.cs'); key('Enter');").Go(600);
        Assert.Equal("Paused", host.Text("last().playback.state"));
    }

    /// <summary>The panel is beside the map in the page, and the element around both has the space: the map goes on below the panel, which gets the look too.</summary>
    [Fact]
    public void The_space_goes_on_below_a_panel_outside_of_the_map()
    {
        HostScripts Shown(bool isOutside) => new HostScripts("gmThree('g1', 6)").Run($"world.isPanelOutside = {(isOutside ? "true" : "false")};").Open().Go(3000).Run("gmPanelBeside();" + (isOutside ? " places.space = places.body; places.body = [368, 19, 1001, 702];" : "") + " gmSized(parts.stage, parts.space);").Go(1000);
        var (inside, outside) = (Shown(false), Shown(true));
        Assert.True(outside.Is("world.around && isTheatre() && 'data-activity-theatre' in parts.panel.attributes"));
        Assert.False(inside.Is("'data-activity-theatre' in parts.panel.attributes"));
        Assert.Equal(outside.Number("parts.panel.getBoundingClientRect().left - parts.space.getBoundingClientRect().left"), outside.Number("drawing.area.clip.left"));
        Assert.Equal(inside.Number("drawing.area.free"), outside.Number("drawing.area.free"));
    }

    /// <summary>After a click on a button it has the focus. It needs Space and Enter and no other key. In the panel the arrows are for the list that it is in.</summary>
    [Fact]
    public void A_button_with_the_focus_keeps_what_presses_it_and_a_field_keeps_every_key()
    {
        var host = Rested().Run("host.select(1, 'src/api.cs');").Go(3000).Run("""
            function told() { return [last().isFollowing, last().isSoundOn].join(); }
            var before = told(), log = [], button = gmElement('button'), at = shown.length;
            [' ', 'Enter'].forEach(function (k) { log.push(key(k, button).defaultPrevented); });
            parts.stage.contains = world.timeline.contains = function (e) { return !e.isInPanel; };
            var inPanel = Object.assign(gmElement('button'), { isInPanel: true });
            ['ArrowDown', 'ArrowLeft', 'Home', 'End'].forEach(function (k) { log.push(key(k, inPanel).defaultPrevented); });
            var calm = shown.length === at && calls.every(function (c) { return c[0] !== 'OnOpen'; });
            """);
        Assert.True(host.Is("calm && !log.some(Boolean)"));
        host.Run("var x = drawing.at.x; log = ['ArrowLeft', '+'].map(function (k) { return key(k, button).defaultPrevented; });").Go(1000);
        Assert.True(host.Is("log.every(Boolean) && drawing.at.x !== x"));
        host.Run("host.setFollowing(true);").Go(1000);

        Assert.Equal("true true", host.Run("var one = key('f', button).defaultPrevented, two = key('M', button).defaultPrevented;").Go().Text("one + ' ' + two"));
        Assert.True(host.Is("told() !== before && last().isSoundOn"));
        host.Run("before = told(); ['input', 'select', 'textarea'].forEach(function (tag) { key('f', gmElement(tag)); key('m', gmElement(tag)); }); key('m', button, { ctrlKey: true });").Go();
        Assert.True(host.Is("told() === before"));
    }

    [Fact]
    public void Keys_work_on_the_page_but_not_in_a_control_or_under_a_dialog()
    {
        var host = Rested().Run("""
            function at() { var s = shown[shown.length - 1]; return s[2] ? 'Now' : String(s[0]); }
            var log = [];
            key('['); log.push(at()); key('['); log.push(at()); key(']'); log.push(at()); key('Home'); log.push(at()); key('End'); log.push(at());
            ['input', 'select', 'textarea'].forEach(function (tag) { key('Home', gmElement(tag)); log.push(at()); });
            key('Home', Object.assign(gmElement('div'), { isOutside: true })); log.push(at());
            key('Home', null, { ctrlKey: true }); log.push(at());
            page.over = [gmOver('[aria-modal="true"]')]; key('Home'); log.push(at()); page.over = [];
            var list = gmElement('data-activity-keys'), inList = key('Home', list); log.push(at()); key('[', list); log.push(at());
            var other = key('x');
            """);
        Assert.Equal(["18", "17", "18", "0", "Now", "Now", "Now", "Now", "Now", "Now", "Now", "Now", "18"], host.Get<string[]>("log"));
        Assert.True(host.Is("inList.defaultPrevented && !other.defaultPrevented"));

        host.Run("key('Home'); key(' ');").Go();
        Assert.Equal("Playing", host.Text("last().playback.state"));
        host.Run("key(' ');").Go();
        Assert.Equal("Paused", host.Text("last().playback.state"));
        host.Run("key('L');").Go();
        Assert.Equal("Live", host.Text("last().playback.state"));
        host.Run("var k = drawing.at.k; key('+');").Go();
        Assert.True(host.Is("drawing.at.k > k && !last().isFollowing"));
        host.Run("var x = drawing.at.x; key('ArrowLeft');").Go();
        Assert.Equal(60, host.Number("Math.round(drawing.at.x - x)"));
        host.Run("key('f');").Go();
        Assert.True(host.Is("last().isFollowing"));
        host.Run("key('/'); key('Enter');").Go();
        Assert.Equal(1, host.Number("named('OnFocusSearch').length"));
        Assert.Equal(0, host.Number("named('OnOpen').length")); // no file is selected
    }

    /// <summary>Space with the focus on no control, and the buttons: the same two commands.</summary>
    [Theory]
    [InlineData("key(' ');", "key(' ');")]
    [InlineData("host.pause();", "host.play();")]
    public void Pause_stays_at_the_shown_commit_and_play_goes_on_from_there(string pause, string play)
    {
        const string Now = "last().playback.state + ' ' + shown[shown.length - 1][0]";
        var host = Rested().Run("host.goTo(2, 'web2');").Go();
        Assert.Equal("Paused web2", host.Text("last().playback.state + ' ' + last().moment.sha"));

        host.Run("var from = shown[shown.length - 1][0], before = shown.length;" + play).Go(3000);
        Assert.Equal("Playing", host.Text("last().playback.state"));
        Assert.True(host.Is("shown.slice(before).every(function (s) { return s[0] >= from && s[0] <= from + 5; }) && shown[shown.length - 1][0] > from"));

        host.Run("var at = shown[shown.length - 1][0];" + pause).Go(5000);
        Assert.Equal(host.Text("'Paused ' + at"), host.Text(Now));

        // At Now there is nothing to play, and both switch Live off and on.
        host.Run("host.last();").Go();
        Assert.Equal("Paused 18", host.Run(pause).Go().Text(Now));
        Assert.Equal("Live 18", host.Run(play).Go().Text(Now));
        // On the way there Now is shown at once.
        host.Run("server.data = gmThree('g2', 12); host.load();").Go(1500);
        Assert.Equal("Live false", host.Text("last().playback.state + ' ' + last().playback.atEnd"));
        host.Run("at = shown[shown.length - 1][0];" + pause).Go(5000);
        Assert.InRange(host.Number("at"), 18, 35);
        Assert.Equal("Paused 36 true false", host.Text(Now + " + ' ' + last().isNow + ' ' + last().playback.live"));
    }

    /// <summary>The browser presses the button. In Live "Play" is grey and does nothing, so Space on it does nothing either.</summary>
    [Fact]
    public void Space_on_a_button_is_left_to_the_button()
    {
        var host = Rested().Run("var at = shown.length, space = key(' ', gmElement('button'));").Go(1000);
        Assert.Equal("Live false", host.Text("last().playback.state + ' ' + !!space.defaultPrevented"));
        Assert.True(host.Is("shown.length === at"));
    }

    [Fact]
    public void Replay_begins_at_the_start_and_follows()
    {
        var host = Rested().Run("host.setFollowing(false);").Go().Run("shown = []; host.replay();").Go(3000);
        Assert.Equal("Playing true 0", host.Text("last().playback.state + ' ' + last().isFollowing + ' ' + shown[0][0]"));
        Assert.True(host.Is("shown[shown.length - 1][0] > 0"));
    }

    [Fact]
    public void While_the_scrubber_is_dragged_in_a_replay_it_is_still_playing()
    {
        var host = Rested().Run("host.goTo(2, 'web2'); host.play();").Go(500).Run("reports = []; timelineCalls.begin(); timelineCalls.preview(10);").Go(2000).Run("timelineCalls.preview(12); host.setSpeed(4);").Go(2000);
        Assert.Equal(12, host.Number("shown[shown.length - 1][0]"));
        // The drag itself is not reported. The other speed is, and the state is with it.
        Assert.Equal("4 Playing", host.Text("last().playback.speed + ' ' + last().playback.state"));

        host.Run("timelineCalls.commit();").Go(1500);
        Assert.Equal("Playing true", host.Text("last().playback.state + ' ' + (last().moment.position > 12)"));
    }

    [Theory]
    [InlineData("[aria-modal=\"true\"]")]
    [InlineData("dialog[open]")]
    [InlineData(".modal.show")]
    [InlineData(".loading-overlay.show")]
    [InlineData("[role=\"menu\"]")]
    [InlineData(".dropdown-menu.show")]
    public void Only_what_is_really_shown_over_the_page_takes_the_keys(string mark)
    {
        // The error message of MainLayout is always in the page and says aria-modal; its style hides it.
        var host = Rested().Run($$"""
            function at() { return shown[shown.length - 1][0]; }
            var log = [], mark = '{{mark}}', closed = gmOver('[aria-modal="true"]', 'none');
            page.over = [closed, gmOver(mark, 'none'), gmOver(mark, 'block', 'hidden')]; key('['); log.push(at());
            page.over.push(gmOver(mark)); var under = key('['); log.push(at());
            page.over.pop(); key('['); log.push(at());
            """);
        Assert.Equal([18, 18, 17], host.Get<int[]>("log"));
        Assert.False(host.Is("under.defaultPrevented"));
    }

    [Fact]
    public void The_dialogs_and_menus_of_the_App_carry_a_mark_that_the_keys_look_for()
    {
        var markup = Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "Components"), "*.razor", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        var classes = markup.SelectMany(text => Regex.Matches(text, "class=\"([^\"]*)\"")).Select(m => m.Groups[1].Value.Split(' ')).ToList();
        foreach (var name in new[] { "modal", "dropdown-menu" })
        {
            var marked = classes.Where(c => c.Contains(name)).ToList();
            Assert.NotEmpty(marked);
            Assert.All(marked, c => Assert.Contains("show", c));
        }
        Assert.Contains(markup, text => text.Contains("class=\"loading-overlay @(IsVisible ? \"show\" : \"\")", StringComparison.Ordinal));
    }

    [Fact]
    public void The_wheel_zooms_at_the_pointer_and_the_background_pans()
    {
        var host = Rested().Run("""
            var at = { x: 300, y: 200 }, before = drawing.at, world0 = { x: (at.x - before.x) / before.k, y: (at.y - before.y) / before.k };
            var wheel = parts.stage.fire('wheel', point(at, { deltaY: -200, deltaMode: 0 }));
            """).Go();
        Assert.True(host.Is("wheel.defaultPrevented && drawing.at.k > before.k"));
        Assert.True(host.Is("Math.abs(world0.x * drawing.at.k + drawing.at.x - 300) < 0.01 && Math.abs(world0.y * drawing.at.k + drawing.at.y - 200) < 0.01"));

        host.Run("before = drawing.at; press({ x: 2, y: 2 }); move({ x: 22, y: 12 }); release({ x: 22, y: 12 });").Go();
        Assert.Equal([20, 10], host.Get<int[]>("[Math.round(drawing.at.x - before.x), Math.round(drawing.at.y - before.y)]"));
        Assert.True(host.Is("last().selection === null"));
    }

    private const string Zoom = "parts.stage.fire('wheel', point({ x: 200, y: 150 }, { deltaY: -300, deltaMode: 0 }));";

    /// <summary>Several commits are one target, so it is not the time to the next commit. After steps by hand and another speed it is the time from now on.
    /// 700 ms of it, at most half, are kept for looking.</summary>
    [Theory]
    [InlineData("host.replay();")]
    [InlineData("host.setSpeed(4); host.replay();")]
    [InlineData("host.goTo(1, 'api0'); host.pause(); host.next(); host.next(); host.setSpeed(8); host.setSpeed(2); host.play();")]
    public void The_camera_hears_how_long_a_target_is_shown(string play)
    {
        var host = Rested().Run($$"""
            var camera = window.grayMoonActivity.camera, given = [], target = camera.target, overview = camera.overview;
            camera.target = function (c, bounds, now, time) { given.push([now, time]); return target(c, bounds, now, time); };
            camera.overview = function (c, now) { given.push([now, null]); return overview(c, now); };
            {{play}}
            """).Go(60000).Run("""
            var still = given.filter(function (g) { return g[1] === Infinity; }).length, wrong = [], timed = 0;
            given.forEach(function (g, i) { if (g[1] === null || g[1] === Infinity) return; timed++; var shown = given[i + 1][0] - g[0]; if (!(Math.abs(Math.max(shown - 700, shown / 2) - g[1]) <= 17)) wrong.push([g[1], given[i + 1][0] - g[0]]); });
            """);

        Assert.Equal("[]", host.Text("JSON.stringify(wrong)"));
        Assert.InRange(host.Number("timed"), 3, 18);
        Assert.Equal(play.Contains("next", StringComparison.Ordinal), host.Number("still") >= 2);
    }

    [Fact]
    public void Replay_follows_the_work_again()
    {
        var host = new HostScripts("gmThree('g1', 40)").Open(1200).Run("host.setSpeed(2); host.pause();" + Zoom).Go(1500);
        Assert.False(host.Is("last().isFollowing"));

        host.Run("var before = drawing.at; host.replay();").Go(3000);
        Assert.True(host.Is("last().isFollowing"));
        Assert.True(host.Is("Math.hypot(drawing.at.x - before.x, drawing.at.y - before.y) > 5"));
    }

    [Theory]
    [InlineData("host.pause(); key('Home');", "host.goTo(1, 'api20');")]
    [InlineData("host.pause(); key('Home');", "timelineCalls.begin(); timelineCalls.preview(9); timelineCalls.commit();")]
    [InlineData("host.replay();", "host.pause();")]
    public void The_names_come_soon_after_a_jump_and_after_a_pause(string before, string act)
    {
        var host = new HostScripts("gmThree('g1', 40)").Run("""
            var zoomed = 0, came = 0, wasPlaying = [], wasWaiting = false, k = 0, update = S.update;
            S.update = function (s, t, now) {
                var result = update(s, t, now);
                if (Math.abs(t.k / k - 1) > 0.0002) zoomed = now;
                if (wasWaiting && !s.names.isWaiting) came = now;
                wasWaiting = s.names.isWaiting; k = t.k; wasPlaying.push(s.state.isPlaying);
                return result;
            };
            """).Open(1200).Run("host.setSpeed(2); " + before).Go(before.Contains("replay") ? 700 : 4000);
        host.Run("var act = world.now; came = 0; wasPlaying = [];" + act).Go(4000);

        Assert.True(host.Is("zoomed > act - 700")); // the view did zoom
        Assert.InRange(host.Number("came - Math.max(zoomed, act)"), 0, 350);
        Assert.False(host.Is("wasPlaying.pop()"));
    }

    [Fact]
    public void The_map_knows_while_a_replay_runs()
    {
        var host = new HostScripts("gmThree('g1', 40)").Run("var isPlaying, update = S.update; S.update = function (s, t, now) { isPlaying = s.state.isPlaying; return update(s, t, now); };").Open(1200).Run("host.setSpeed(2); host.replay();").Go(500);
        Assert.True(host.Is("isPlaying"));
        host.Run("host.pause();").Go(100);
        Assert.False(host.Is("isPlaying"));
    }

    [Fact]
    public void Play_after_a_pause_leaves_the_view_that_the_person_chose()
    {
        var host = new HostScripts("gmThree('g1', 40)").Open(1200).Run("host.setSpeed(2); host.replay();").Go(1000).Run(Zoom + "host.pause();").Go(1500);
        host.Run("""
            var scene = null, updateIt = S.update; S.update = function (s) { scene = s; return updateIt.apply(this, arguments); };
            /** Where the repository in the middle of the picture is on the screen, which stands still while circles get larger. */
            function middleArea() { var m = middle(), a = scene.layout.repositories.filter(function (a) { return Math.hypot(a.x + a.cx - m.x, a.y + a.cy - m.y) <= a.r; })[0]; return a ? { id: a.id, x: a.x * drawing.at.k + drawing.at.x, y: a.y * drawing.at.k + drawing.at.y } : { id: 0, x: drawing.at.x, y: drawing.at.y }; }
            host.zoom(1); host.zoom(-1);
            """).Go(1000);
        host.Run("var before = drawing.at, was = middleArea(), position = shown[shown.length - 1][0]; host.play();").Go(3000);
        Assert.True(host.Is("shown[shown.length - 1][0] > position")); // it plays
        Assert.False(host.Is("last().isFollowing"));
        Assert.True(host.Is("drawing.at.k === before.k && middleArea().id === was.id && Math.hypot(middleArea().x - was.x, middleArea().y - was.y) < 0.01"), host.Text("JSON.stringify([was, middleArea()])"));
    }

    [Fact]
    public void Two_fingers_zoom_and_one_that_stays_goes_on_with_the_map()
    {
        var host = Rested().Run("""
            var before = drawing.at, two = { pointerId: 2, pointerType: 'touch' }, one = { pointerType: 'touch' };
            press({ x: 400, y: 300 }, one); press({ x: 500, y: 300 }, two); move({ x: 550, y: 300 }, two); move({ x: 350, y: 300 }, one);
            """).Go();
        Assert.Equal(2, host.Number("Math.round(100 * drawing.at.k / before.k) / 100"));

        host.Run("release({ x: 550, y: 300 }, two); before = drawing.at; move({ x: 360, y: 310 }, one); release({ x: 360, y: 310 }, one);").Go();
        Assert.Equal([10, 10], host.Get<int[]>("[Math.round(drawing.at.x - before.x), Math.round(drawing.at.y - before.y)]"));
        Assert.Equal(0, host.Number("last().selection === null ? 0 : 1"));
    }

    [Fact]
    public void A_click_selects_a_double_click_goes_there_and_the_background_lets_go()
    {
        var host = Rested().Run("var at = gmScreen(1, ''); press(at); release(at);").Go(600);
        Assert.Equal("Repository api", host.Text("last().selection.kind + ' ' + last().selection.repository"));

        host.Run("var k = drawing.at.k; press(at); release(at); press(at); release(at);").Go(3000);
        Assert.True(host.Is("drawing.at.k > k && !last().isFollowing && last().selection.repositoryId === 1"));

        host.Run("host.fit();").Go(3000).Run("press({ x: 1, y: 1 }); release({ x: 1, y: 1 });").Go();
        Assert.True(host.Is("last().selection === null"));
    }

    [Fact]
    public void The_minimap_moves_the_view_and_the_map_below_it_hears_nothing()
    {
        var host = Rested().Run("host.select(1, ''); host.goTo(1, 'api3');").Go(3000).Run("""
            var k = drawing.at.k, was = middle(), to = { x: was.x + 60, y: was.y - 40 };
            mini('pointerdown', to); mini('pointerup', to);
            """).Go();
        Assert.Equal([60, -40, 0], host.Get<int[]>("[Math.round(middle().x - was.x), Math.round(middle().y - was.y), Math.round(1000 * (drawing.at.k - k))]"));
        Assert.Equal("api", host.Text("last().selection && last().selection.repository"));

        // Two quick clicks are two clicks.
        host.Run("mini('pointerdown', to); mini('pointerup', to); mini('pointerdown', to); mini('pointerup', to);").Go(3000);
        Assert.Equal([60, -40, 0], host.Get<int[]>("[Math.round(middle().x - was.x), Math.round(middle().y - was.y), Math.round(1000 * (drawing.at.k - k))]"));

        // A drag goes in the scale of the minimap, and ends when it is let go.
        host.Run("mini('pointerdown', was); mini('pointermove', { x: was.x + 50, y: was.y + 30 });").Go();
        Assert.Equal([50, 30], host.Get<int[]>("[Math.round(middle().x - was.x), Math.round(middle().y - was.y)]"));
        host.Run("mini('pointerup', { x: was.x + 50, y: was.y + 30 }); mini('pointermove', { x: was.x + 90, y: was.y + 90 });").Go();
        Assert.Equal([50, 30], host.Get<int[]>("[Math.round(middle().x - was.x), Math.round(middle().y - was.y)]"));

        // The map below does not count a finger on the minimap as one of its own.
        host.Run("mini('pointerdown', was, 7);").Go().Run("var before = drawing.at; press({ x: 2, y: 2 }); move({ x: 22, y: 12 }); release({ x: 22, y: 12 }); mini('pointerup', was, 7);").Go();
        Assert.Equal([20, 10, 0], host.Get<int[]>("[Math.round(drawing.at.x - before.x), Math.round(drawing.at.y - before.y), Math.round(1000 * (drawing.at.k - k))]"));

        host.Run("var wheel = parts.minimap.fire('wheel', { clientX: 5, clientY: 5, deltaY: -300, deltaMode: 0, target: parts.minimap });").Go();
        Assert.True(host.Is("wheel.defaultPrevented && Math.abs(drawing.at.k - k) < 1e-9 && last().selection.repository === 'api'"));
    }

    /// <summary>
    /// It does not hold the layout to know that: hidden it would keep an old one with its whole model. That nothing does cannot be asked here, because the script engine of the
    /// tests holds objects itself.
    /// </summary>
    [Fact]
    public void The_minimap_is_drawn_anew_after_new_data_also_when_that_came_while_it_was_hidden()
    {
        var host = Rested().Run("""
            var drawnScene = window.grayMoonActivity.scene, replaceIt = drawnScene.replace, updateIt = drawnScene.update, arranged = null, drawn = null;
            drawnScene.update = function (scene) { drawn = scene; return updateIt.apply(this, arguments); };
            drawnScene.replace = function (scene, model, layout) { arranged = layout; layout.revision = 7; return replaceIt.apply(this, arguments); };
            function isHidden() { return 'hidden' in parts.minimap.attributes; }
            function isRight() { return JSON.stringify(parts.map.children.map(function (d) { return [d.attributes.cx, d.attributes.cy, d.attributes.r]; })) === JSON.stringify(drawn.target.repositories.map(function (a) { return [a.x + a.cx, a.y + a.cy, a.reach]; })); }
            host.goTo(1, 'api3');
            """).Go(3000).Run("server.data = gmThree('g2', 8); host.load();").Go(1000);
        Assert.True(host.Is("!isHidden() && isRight()"));
        // From far away, so that the larger map is whole in the view too.
        host.Run("host.fit();").Go(6000).Run("for (var i = 0; i < 5; i++) host.zoom(-1);").Go(3000);
        Assert.True(host.Is("isHidden()"));

        // More files in each repository. The number of the layout is the same as before: it counts for one layout only.
        host.Run("""
            server.data = gmData('g3', ['api', 'web', 'lib'].map(function (name, i) {
                return { id: i + 1, name: name, dependsOn: [], commits: gmRange(0, 9).map(function (c) { return { sha: name + c, at: 1000 * c + 100 * i, by: 'Ada', files: gmRange(0, 40).map(function (f) { return (c ? 'M' : 'A') + ' src/f' + f + '.cs'; }) }; }) };
            }), 6);
            host.load();
            """).Go(1000);
        Assert.True(host.Is("isHidden() && !isRight() && arranged.revision === 7"));
        host.Run("for (var i = 0; i < 9; i++) host.zoom(1);").Go(3000);
        Assert.True(host.Is("!isHidden() && isRight()"));
    }

    [Fact]
    public void A_drag_on_the_minimap_goes_on_with_new_data_and_ends_when_the_map_is_hidden()
    {
        var host = Rested().Run("host.goTo(1, 'api3');").Go(3000).Run("""
            var was = middle(); mini('pointerdown', was); server.data = gmThree('g2', 8); host.load();
            """).Go(1000);
        // Only something that is dragged on the map itself holds new data back.
        Assert.Equal(24, host.Number("last().stepCount"));
        host.Run("mini('pointermove', { x: was.x + 50, y: was.y + 30 });").Go();
        Assert.Equal([50, 30], host.Get<int[]>("[Math.round(middle().x - was.x), Math.round(middle().y - was.y)]"));

        host.Run("host.setShown(false); mini('pointermove', { x: was.x - 40, y: was.y }); host.setShown(true);").Go().Run("mini('pointermove', { x: was.x - 40, y: was.y });").Go();
        Assert.Equal([50, 30], host.Get<int[]>("[Math.round(middle().x - was.x), Math.round(middle().y - was.y)]"));
        // And the next press works.
        host.Run("mini('pointerdown', was); mini('pointerup', was);").Go();
        Assert.Equal([0, 0], host.Get<int[]>("[Math.round(middle().x - was.x), Math.round(middle().y - was.y)]"));
    }

    [Fact]
    public void A_third_finger_stops_the_map_until_one_is_left()
    {
        var host = Rested().Run("""
            var one = { pointerType: 'touch' }, two = { pointerId: 2, pointerType: 'touch' }, three = { pointerId: 3, pointerType: 'touch' };
            press({ x: 400, y: 300 }, one); press({ x: 500, y: 300 }, two); press({ x: 600, y: 300 }, three);
            """).Go().Run("var before = drawing.at; move({ x: 300, y: 200 }, one); move({ x: 700, y: 400 }, three);").Go();
        Assert.True(host.Is("before.k === drawing.at.k && before.x === drawing.at.x"));

        host.Run("release({ x: 700, y: 400 }, three); release({ x: 500, y: 300 }, two); move({ x: 310, y: 220 }, one); release({ x: 310, y: 220 }, one);").Go();
        Assert.Equal([10, 20, 0], host.Get<int[]>("[Math.round(drawing.at.x - before.x), Math.round(drawing.at.y - before.y), last().selection === null ? 0 : 1]"));
    }

    [Fact]
    public void The_map_does_not_move_away_from_the_hand()
    {
        var host = Rested().Run("host.setFollowing(true);").Go(3000);
        Assert.True(host.Is("last().isFollowing"));

        host.Run("var from = gmScreen(2, ''); press(from); move({ x: from.x + 90, y: from.y });").Go();

        Assert.True(host.Is("last().isFollowing === false"));
    }

    [Fact]
    public void Escape_takes_a_drag_back_and_leaves_no_pin()
    {
        var host = Rested().Run("host.select(2, '');").Go(3000).Run("var from = gmScreen(2, ''); press(from); move({ x: from.x + 90, y: from.y + 70 });").Go();
        Assert.True(host.Is("Math.hypot(gmScreen(2, '').x - from.x, gmScreen(2, '').y - from.y) > 50"));
        host.Run("key('Escape'); release(from);").Go(3000);
        Assert.False(host.Is("last().selection.isPinned"));

        host.Run("from = gmScreen(2, ''); press(from); move({ x: from.x + 90, y: from.y + 70 }); release({ x: from.x + 90, y: from.y + 70 });").Go(3000);
        Assert.True(host.Is("last().selection.isPinned"));
        host.Run("host.unpin();").Go();
        Assert.False(host.Is("last().selection.isPinned"));
    }

    [Fact]
    public void A_search_from_before_the_map_is_open_is_done_when_it_opens()
    {
        var host = new HostScripts().Run("gmMount(); host.search('web3');").Go(400);
        Assert.Equal("open web3 1", host.Text("last().phase + ' ' + last().search.text + ' ' + Math.min(1, last().search.total)"));
    }

    [Fact]
    public void A_map_that_begins_out_of_sight_loads_when_it_is_shown()
    {
        // The page mounts it and says in the same moment that it shows something else.
        var host = new HostScripts().Run("gmMount(); host.setShown(false);").Go(2000);
        Assert.Equal(0, host.Number("drawing.draws"));
        host.Run("host.setShown(true);").Go(400);
        Assert.True(host.Is("last().phase === 'open' && drawing.draws > 0"));
    }

    [Fact]
    public void What_dotnet_did_not_get_is_sent_with_the_next_occasion_and_not_in_a_loop()
    {
        var host = new HostScripts().Run("gmMount(); isCut = true;").Go(3000);
        Assert.Equal(0, host.Number("reports.length + calls.length"));
        host.Run("host.pause();").Go(3000).Run("world.cut = 0;").Go(5000);
        Assert.Equal(0, host.Number("world.cut"));

        host.Run("isCut = false; host.dismissNotice();").Go();
        Assert.Equal("open", host.Text("last().phase"));
    }

    [Fact]
    public void Another_visit_goes_on_where_the_last_one_was()
    {
        var host = Rested().Run("host.goTo(2, 'web2'); host.select(3, 'docs'); host.setAllDependencies(true); host.setSpeed(4);").Go(3000).Run("var view = drawing.at; host.dispose(); gmMount();").Go(400);

        Assert.Equal("Paused web2 docs true 4 false", host.Text("[last().playback.state, last().moment.sha, last().selection.path, last().showsAllDependencies, last().playback.speed, last().isFollowing].join(' ')"));
        Assert.True(host.Is("Math.abs(view.k - drawing.at.k) < 1e-6 && Math.abs(view.x - drawing.at.x) < 0.01"));
        // Another context has its own.
        host.Run("host.dispose(); server.data.manifest.contextId = 2; gmMount(2);").Go(400);
        Assert.Equal("Playing", host.Text("last().playback.state"));
    }

    /// <summary>What the panel shows and which folders of the outline are open, also when the map is left right after the change.</summary>
    [Fact]
    public void Another_visit_has_the_panel_and_the_open_folders_of_the_outline()
    {
        const string Rows = "host.outline(0, 100).rows.map(function (r) { return r.name; })";
        static string Lists(int context) => $"String(window.grayMoonActivity.host.remembered(1, {context}).listsCommits)";
        var host = Rested();
        Assert.Equal("false", host.Text(Lists(1)));
        host.Run($"host.goTo(1, 'api3');").Go().Run($"host.toggleOutline(1, ''); host.toggleOutline(1, 'docs'); host.toggleOutline(2, ''); host.toggleOutline(2, ''); host.keepPanel(true); var before = {Rows}; host.dispose(); gmMount();").Go(400);

        Assert.Equal("true", host.Text(Lists(1)));
        Assert.Contains("api0.md", host.Get<string[]>("before"));
        Assert.Equal(host.Get<string[]>("before"), host.Get<string[]>(Rows));

        host.Run("host.dispose(); server.data.manifest.contextId = 2; gmMount(2);").Go(400);
        Assert.Equal("false", host.Text(Lists(2)));
    }

    /// <summary>A visit that opens with a review has the map behind it, without a size, until the person goes back to it.</summary>
    [Fact]
    public void A_map_that_opens_behind_a_review_has_its_place_when_it_is_shown()
    {
        var host = Rested().Run("host.goTo(2, 'web2'); host.select(3, 'docs');").Go(3000).Run("var view = Object.assign({}, drawing.at); host.dispose(); world.isNotShown = true; gmMount(); host.setShown(false);").Go(2000);
        // Left from the review: nothing is lost.
        host.Run("host.dispose(); gmMount(); host.setShown(false);").Go(2000);

        host.Run("parts.stage.clientWidth = 1000; parts.stage.clientHeight = 700; host.setShown(true);").Go(400);

        Assert.Equal("web2 docs", host.Text("last().moment.sha + ' ' + last().selection.path"));
        Assert.True(host.Is("Math.abs(view.k - drawing.at.k) < 1e-6 && Math.abs(view.x - drawing.at.x) < 0.01 && Math.abs(view.y - drawing.at.y) < 0.01"));
    }

    /// <summary>A replay that nobody stopped is not a moment that somebody chose: a map that stands still at the start for good would be the result.</summary>
    [Theory]
    [InlineData("", 0)] // left in the moment in which the map opened
    [InlineData("page.hidden = true; page.fire('visibilitychange'); page.hidden = false;", 0)] // the same, without a farewell: a reload
    [InlineData("", 3000)] // left in the middle
    public void A_replay_that_was_left_goes_on_at_the_next_visit(string leave, int after)
    {
        var host = new HostScripts("gmThree('g1', 12)").Run("gmMount();").Go(200).Run("host.setSpeed(2);").Go(after);
        Assert.Equal("open Playing", host.Text("last().phase + ' ' + last().playback.state"));
        host.Run($"var at = shown[shown.length - 1][0]; {leave} host.dispose(); server.data = gmThree('g2', 14); gmMount();").Go(200);

        Assert.Equal("Playing", host.Text("last().playback.state"));
        Assert.True(host.Is("shown[0][0] === at && (at > 0) === " + (after > 0 ? "true" : "false")), host.Text("at + ' ' + shown[0][0]"));
        host.Go(UntilRest);
        Assert.Equal("Live true", host.Text("last().playback.state + ' ' + last().playback.atEnd"));
    }

    [Theory]
    [InlineData("host.pause(); host.goTo(2, 'web2');")]
    [InlineData("host.pause(); key('Home');")] // the start is a moment too, when somebody went there
    public void A_moment_that_the_person_chose_stays_also_after_new_commits(string choose)
    {
        var host = new HostScripts().Open().Run(choose + " var at = shown[shown.length - 1][0];").Go(1000).Run("host.dispose(); server.data = gmThree('g2', 8); gmMount();").Go(3000);
        Assert.True(host.Is("last().playback.state === 'Paused' && shown[shown.length - 1][0] === at"));
        Assert.Equal(6, host.Number("shown[shown.length - 1][1]"));
    }

    [Fact]
    public void What_was_seen_is_stored_when_the_map_opens()
    {
        var host = new HostScripts().Run("gmMount();").Go(200);
        Assert.Equal(["api5", "web5", "lib5"], host.Get<string[]>("JSON.parse(stored.get(Array.from(stored.keys()).find(function (k) { return /1\\.1$/.test(k); }))).lastSeen.map(function (s) { return s[1]; })"));
    }

    /// <summary>B-13: a file lies over the map, and a commit arrives with Live on. The playback has it, the person has not seen it.</summary>
    [Theory]
    [InlineData(true, "api5")]
    [InlineData(false, "api7")]
    public void What_arrives_at_a_covered_map_does_not_count_as_seen(bool isCovered, string seen)
    {
        var host = Rested().Run($"host.setCovered({(isCovered ? "true" : "false")}); server.data = gmThree('g2', 8); host.load();").Go(UntilRest).Run("host.dispose();");
        Assert.Equal("Live true 24", host.Text("last().playback.state + ' ' + last().playback.atEnd + ' ' + last().stepCount"));
        Assert.Equal(seen, host.Text("JSON.parse(stored.get(Array.from(stored.keys()).find(function (k) { return /1\\.1$/.test(k); }))).lastSeen[0][1]"));
    }

    [Fact]
    public void Reset_clears_the_arrangement_and_not_the_time()
    {
        var host = Rested().Run("host.goTo(2, 'web2'); host.select(2, '');").Go(3000).Run("var from = gmScreen(2, ''); press(from); move({ x: from.x + 90, y: from.y }); release({ x: from.x + 90, y: from.y });").Go();
        Assert.True(host.Is("last().selection.isPinned"));
        host.Run("host.resetLayout();").Go(3000);

        Assert.Equal("web2 false", host.Text("last().moment.sha + ' ' + last().selection.isPinned"));
        Assert.Equal(0, host.Number("host.outline(0, 9).rows.length - 3"));
        // It is still selected: one circle is gold.
        Assert.Equal(1, host.Number("Array.from(drawing.list.nodes.style.subarray(0, drawing.list.nodes.count)).filter(function (s) { return window.grayMoonActivity.scene.NODE_STYLES[s] === 'area-selected'; }).length"));
    }

    private const string PullAway = """
            var C = window.grayMoonActivity.camera, make = C.setWorld, camera = null; C.setWorld = function (c) { camera = c; return make.apply(this, arguments); };
            function sees(id, path) { try { var at = gmScreen(id, path); } catch (e) { return false; } return at.x > 0 && at.x < 1000 && at.y > 0 && at.y < 700; }
            var from = gmScreen(2, ''); press(from); move({ x: from.x + 2500, y: from.y + 900 }); release({ x: from.x + 2500, y: from.y + 900 });
            """;

    /// <summary>A repository was pulled to another place while its commit is shown: Follow goes to where the commit is now, also at an earlier moment.</summary>
    [Fact]
    public void Follow_switched_on_after_a_pull_shows_the_commit_at_its_new_place()
    {
        var host = Rested().Run("host.goTo(2, 'web2');").Go(4000).Run(PullAway).Go(1000);
        Assert.False(host.Is("camera.following"));

        host.Run("host.setFollowing(true);").Go(4000);
        Assert.True(host.Is("camera.following && last().moment.sha === 'web2' && sees(2, 'src/web.cs')"));
    }

    /// <summary>The camera that follows goes to where the commit is now, and not to where it was.</summary>
    [Fact]
    public void After_a_reset_the_camera_shows_the_commit_at_its_new_place()
    {
        var host = Rested().Run(PullAway).Go().Run("host.setFollowing(true); host.goTo(2, 'web2');").Go(4000);
        Assert.True(host.Is("sees(2, 'src/web.cs')"));

        host.Run("host.resetLayout();").Go(5000);
        Assert.True(host.Is("last().selection === null || !last().selection.isPinned"));
        Assert.True(host.Is("camera.following && sees(2, 'src/web.cs')"));
    }

    /// <summary>What a merge brought in is no step of the map. The page lists its files all the same, and the map stays at the merge.</summary>
    [Fact]
    public void A_merged_commit_is_the_moment_of_the_page_until_the_person_goes_on()
    {
        const string Moment = "JSON.stringify(last().stop.moment)", Merge = """{"generation":"g1","stepIndex":9,"repositoryId":1,"sha":"api3","path":null,"comparison":"branch"}""";
        var host = Rested().Run("""
            server.change = function (url) {
                return /side\/g1\/1\/api3\?offset=0/.test(url) ? { status: 200, body: { schemaVersion: 1, projectionGeneration: 'g1', repositoryId: 1, mergeSha: 'api3', commits: [{ sha: 's0', author: 'Eve', committedAt: 5, subject: 'x', flags: 0, fileCount: 2 }], nextOffset: null } } : null;
            };
            host.goTo(1, 'api3'); host.sideCommits(1, 'api3', false);
            """).Go(1000);
        Assert.Equal(Merge, host.Text(Moment));

        host.Run("host.showSideCommit(1, 's0');").Go();
        Assert.Equal("""{"generation":null,"stepIndex":null,"repositoryId":1,"sha":"s0","path":null,"comparison":"branch"}""", host.Text(Moment));
        // The page names this one and not the merge, from the first moment on.
        const string Side = "(function (c) { return c === null ? 'none' : [c.repositoryId, c.repository, c.sha, c.subject, c.author, c.fileCount, c.mergedBySha].join(); })(last().sideCommit)";
        Assert.Equal("1,api,s0,x,Eve,2,api3", host.Text(Side));
        Assert.Equal("api3 Paused", host.Text("last().moment.sha + ' ' + last().playback.state"));
        host.Run("host.setShowsCommit(true);").Go();
        Assert.Equal("s0 commit", host.Text("last().stop.moment.sha + ' ' + last().stop.moment.comparison"));
        host.Run("host.setShowsCommit(false); host.showSideCommit(1, 's0');").Go(); // the same one again leads back
        Assert.Equal(Merge, host.Text(Moment));
        Assert.Equal("none", host.Text(Side));

        // One that the merge did not bring in, and one of another repository.
        host.Run("host.showSideCommit(1, 'other'); host.showSideCommit(2, 's0');").Go();
        Assert.Equal(Merge, host.Text(Moment));

        // It is gone with the next step, and does not come back with the merge.
        host.Run("host.showSideCommit(1, 's0');").Go().Run("key(']');").Go(1000);
        Assert.False(host.Is("last().stop.moment.sha === 's0' || last().sideCommit !== null || last().moment.sha === 'api3'"));
        host.Run("host.goTo(1, 'api3');").Go(1000);
        Assert.Equal(Merge, host.Text(Moment));
        host.Run("host.goLive(); host.showSideCommit(1, 's0');").Go(1000);
        Assert.True(host.Is("last().stop.moment === null"));
    }

    [Fact]
    public void Search_marks_walks_and_goes_back_to_where_it_began()
    {
        var host = Rested().Run("host.goTo(3, 'lib4');").Go(3000).Run("var view = drawing.at; host.search('web');").Go();
        Assert.True(host.Is("last().search.total > 3 && last().search.index === -1 && drawing.list.rings.count > 0"));

        host.Run("host.stepResult(1); host.stepResult(1); host.stepResult(-1);").Go(3000);
        Assert.Equal("0 repository web", host.Text("last().search.index + ' ' + last().search.items[0].kind + ' ' + last().selection.repository"));
        host.Run("host.showResult(last().search.items.findIndex(function (i) { return i.kind === 'commit'; }));").Go(3000);
        Assert.Equal("web", host.Text("last().moment.repository"));

        host.Run("host.search('');").Go(500);
        Assert.Equal("lib4 null null", host.Text("last().moment.sha + ' ' + last().selection + ' ' + last().search"));
        Assert.True(host.Is("Math.abs(view.k - drawing.at.k) < 1e-6 && Math.abs(view.x - drawing.at.x) < 0.01"));
    }

    /// <summary>
    /// What a browser remembers from the time when a folder could show files that no commit touched: the opened folders, a selection and a pin on such a file. The rest of it
    /// is used, nothing is asked for or reported, and the next save leaves the opened folders out.
    /// </summary>
    [Fact]
    public void What_was_remembered_of_untouched_files_ends_quietly()
    {
        var host = Rested().Run("host.select(1, 'src'); var from = gmScreen(1, 'src'); press(from); move({ x: from.x + 60, y: from.y }); release({ x: from.x + 60, y: from.y });").Go(1000).Run("""
            host.dispose();
            var stateKey = Array.from(stored.keys()).find(function (k) { return /1\.1$/.test(k); }), raw = JSON.parse(stored.get(stateKey)), pins = JSON.stringify(raw.pins), camera = JSON.stringify(raw.camera);
            raw.expanded = [[1, 'src'], [2, '']]; raw.selected = [1, 'src/quiet.cs']; raw.pins.push([1, 'src/quiet.cs', 5, 5, 1]);
            stored.set(stateKey, JSON.stringify(raw)); server.asked = []; world.warnings = []; reports = [];
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; r.anchorSha = 'start'; });
            gmMount();
            """).Go(1000);
        Assert.Equal("open null null", host.Text("last().phase + ' ' + last().selection + ' ' + last().notice"));
        Assert.Equal("", host.Text("server.asked.filter(function (u) { return /tree/.test(u); }).join() + world.warnings.join()"));

        // Leaving saves. The view and the moved place are as they were.
        host.Run("host.dispose(); var kept = JSON.parse(stored.get(stateKey));");
        Assert.True(host.Is("!('expanded' in kept) && JSON.stringify(kept.camera) === camera && JSON.stringify(kept.pins[0]) === JSON.stringify(JSON.parse(pins)[0])"), host.Text("JSON.stringify([kept, pins, camera])"));
        host.Run("gmMount();").Go(1000).Run("host.select(1, 'src');").Go(1000);
        Assert.True(host.Is("last().selection.isPinned"));
    }

    [Fact]
    public void A_manifest_that_is_gone_is_asked_for_again_like_every_other_piece()
    {
        var host = new HostScripts().Run("var gone = 2; server.change = function (url) { return /manifest/.test(url) && gone-- > 0 ? { status: 409, body: {} } : null; };").Open();
        Assert.Equal("open", host.Text("last().phase"));

        host = new HostScripts().Run("server.change = function (url) { return /manifest/.test(url) ? { status: 409, body: {} } : null; };").Open();
        Assert.Equal("failed The histories change faster than they can be loaded. true", host.Text("last().phase + ' ' + last().error + ' ' + (server.asked.length < 10)"));
    }

    [Fact]
    public void Positions_that_the_browser_does_not_keep_are_counted_once()
    {
        var host = Rested().Run("""
            var save = window.grayMoonActivity.state.save, unsaved = 3;
            window.grayMoonActivity.state.save = function () { var r = save.apply(null, arguments); r.dropped.pins = unsaved; return r; };
            host.zoom(1);
            """).Go(1000).Run("host.zoom(1);").Go(1000).Run("host.zoom(1); host.select(1, '');").Go(1000).Run("host.select(2, '');").Go(1000);
        Assert.Equal(3, host.Number("last().forgottenPins"));
        host.Run("unsaved = 2; host.zoom(1);").Go(1000);
        Assert.Equal(2, host.Number("last().forgottenPins"));
    }

    [Fact]
    public void Repositories_whose_arrangement_has_no_room_are_counted_and_the_one_in_the_middle_is_remembered()
    {
        var host = Rested().Run("""
            var save = window.grayMoonActivity.state.save, cut = 2, looked = [];
            window.grayMoonActivity.state.save = function (store, state) { var r = save.apply(null, arguments); r.dropped.whole = cut; looked = state.looked; return r; };
            host.zoom(1);
            """).Go(1000).Run("host.zoom(1);").Go(1000);
        Assert.Equal(2, host.Number("last().forgottenPlaces"));
        host.Run("cut = 0; host.visit(1, 'src/api.cs');").Go(5000).Run("var first = looked.join(); host.visit(2, 'src/web.cs');").Go(5000);
        Assert.Equal(0, host.Number("last().forgottenPlaces"));
        Assert.Equal("1 2", host.Text("first.split(',').pop() + ' ' + looked[looked.length - 1]"));
        Assert.True(host.Is("new Set(looked).size === looked.length"));
    }

    [Fact]
    public void Edits_are_marked_only_where_the_newest_commit_is_shown()
    {
        var host = Rested().Run("""
            function badges() { return last().hasUncommitted ? 1 : 0; }
            host.select(1, ''); host.setPending([{ repositoryId: 1, count: 4 }]);
            """).Go();
        Assert.Equal("Live 1 4", host.Text("last().playback.state + ' ' + badges() + ' ' + last().selection.about.pendingCount"));

        // Live, but on the way to new commits.
        host.Run("server.data = gmThree('g2', 9); host.load();").Go(100);
        Assert.Equal("Live false 0 null false", host.Text("last().playback.state + ' ' + last().playback.atEnd + ' ' + badges() + ' ' + last().selection.about.pendingCount + ' ' + last().selection.about.isLive"));

        host.Go(60_000);
        Assert.Equal("true 1 4", host.Text("last().playback.atEnd + ' ' + badges() + ' ' + last().selection.about.pendingCount"));
    }

    [Fact]
    public void Edits_that_are_not_committed_belong_to_now()
    {
        var host = Rested().Run("host.setPending([{ repositoryId: 1, count: 4 }, { repositoryId: 2, count: null }]); host.select(1, '');").Go();
        Assert.Equal("4 1", host.Text("last().selection.about.pendingCount + ' ' + (last().hasUncommitted ? 1 : 0)"));
        host.Run("host.select(2, '');").Go();
        Assert.True(host.Is("last().selection.about.pendingCount === null && last().selection.about.isLive"));

        host.Run("host.goTo(1, 'api2'); host.select(1, '');").Go();
        Assert.Equal("null false 0", host.Text("last().selection.about.pendingCount + ' ' + last().selection.about.isLive + ' ' + (last().hasUncommitted ? 1 : 0)"));
    }

    [Fact]
    public void A_held_preview_of_an_earlier_moment_is_not_now()
    {
        var host = Rested().Run("""
            function badges() { return last().hasUncommitted ? 1 : 0; }
            function now() { return badges() + ' ' + last().selection.about.pendingCount + ' ' + last().stop.arrived; }
            host.select(1, ''); host.setPending([{ repositoryId: 1, count: 4 }]);
            """).Go(3000);
        Assert.Equal("1 4 true", host.Text("now()"));

        // Held where it was. One step before that is the newest commit, which is not now.
        host.Run("timelineCalls.begin(); timelineCalls.preview(19);").Go(1000);
        Assert.Equal("1 4 true", host.Text("now()"));
        host.Run("timelineCalls.preview(18);").Go(1000);
        Assert.Equal("0 null false", host.Text("now()"));
        host.Run("timelineCalls.preview(19);").Go(1000);
        Assert.Equal("1 4 true", host.Text("now()"));
        host.Run("reports = reports.slice(-1); timelineCalls.preview(4);").Go(1000);
        Assert.Equal("0 null false", host.Text("now()"));

        // Only the change is told, and not faster than before.
        host.Run("reports = reports.slice(-1);");
        for (var i = 0; i < 20; i++)
            host.Run($"timelineCalls.preview({4 + i % 3});").Go(20);
        host.Go(1000);
        Assert.Equal(1, host.Number("reports.length"));
        for (var i = 0; i < 20; i++)
            host.Run($"timelineCalls.preview({(i % 2 == 0 ? 19 : 4)});").Go(20);
        host.Go(1000);
        Assert.InRange(host.Number("reports.length"), 1, 4);

        host.Run("timelineCalls.preview(19);").Go(1000);
        Assert.Equal("1 4 true", host.Text("now()"));
        host.Run("timelineCalls.preview(4);").Go(1000).Run("timelineCalls.cancel();").Go(1000);
        Assert.Equal("Live 1 4 true", host.Text("last().playback.state + ' ' + now()"));
        host.Run("timelineCalls.begin(); timelineCalls.preview(4); timelineCalls.preview(19); timelineCalls.commit();").Go(1000);
        Assert.Equal("Live 1 4 true", host.Text("last().playback.state + ' ' + now()"));
        host.Run("timelineCalls.begin(); timelineCalls.preview(4); timelineCalls.commit();").Go(1000);
        Assert.Equal("Paused 0 null false", host.Text("last().playback.state + ' ' + now()"));
    }

    // The outline follows the work while the camera does.

    /// <summary>One commit after the other: two folders of one repository, another repository, and a commit with many folders.</summary>
    private static HostScripts Trail(string kind = "files", int rows = 30) => new HostScripts("""
        gmData('g1', [
            { id: 1, name: 'api', dependsOn: [], commits: [
                { sha: 'a1', at: 1000, files: ['A src/core/one.cs', 'A src/core/two.cs'] }, { sha: 'a2', at: 3000, files: ['A docs/guide.md'] },
                { sha: 'a3', at: 5000, files: ['M src/core/one.cs'] }, { sha: 'a4', at: 6000, files: ['M docs/guide.md'] }, { sha: 'a5', at: 7000, files: ['M src/core/two.cs'] } ] },
            { id: 2, name: 'web', dependsOn: [], commits: [
                { sha: 'w1', at: 2000, files: ['A pages/home.ts'] }, { sha: 'w2', at: 8000, files: ['A pages/end.ts'] }, { sha: 'w3', at: 9000, files: ['M pages/end.ts'] }, { sha: 'w4', at: 10000, files: ['M pages/end.ts'] },
                { sha: 'w5', at: 11000, files: gmRange(0, 60).map(function (i) { return 'A many/f' + Math.floor(i / 6) + '/' + i + '.ts'; }) } ] }], 1000)
        """).Open().Run("host.setSpeed(2);").Go(8600).Run($"host.pause(); host.goTo(1, 'a1'); gmList('{kind}', {rows}); host.outlineShown();").Go();

    [Fact]
    public void The_outline_opens_the_way_to_what_the_commit_changed_and_closes_it_later()
    {
        var host = Trail();
        Assert.Equal("0 api, 1 src, 2 core, 3 one.cs*, 3 two.cs*", host.Text("gmRows()"));
        Assert.Equal("one.cs", host.Text("gmGoal()"));

        host.Run("host.next();").Go(); // w1
        Assert.Contains("0 web, 1 pages, 2 home.ts*", host.Text("gmRows()"));
        Assert.Equal("home.ts", host.Text("gmGoal()"));

        // Three commits later nothing needed src any more; the person opened docs, and that stays.
        host.Run("host.goTo(2, 'w2');").Go().Run("host.toggleOutline(1, ''); host.toggleOutline(1, ''); host.toggleOutline(1, 'docs');").Go();
        host.Run("host.next();").Go().Run("host.next();").Go().Run("host.previous();").Go();
        Assert.Equal("0 api, 1 docs, 2 guide.md, 1 src, 0 web, 1 pages, 2 end.ts*, 2 home.ts", host.Text("gmRows()"));
    }

    [Fact]
    public void What_the_person_closed_is_not_opened_again_until_following_begins_anew()
    {
        var host = Trail().Run("host.toggleOutline(1, 'src/core');").Go().Run("host.goTo(1, 'a3');").Go();
        Assert.Equal("0 api, 1 docs, 1 src, 2 core*, 0 web", host.Text("gmRows()"));
        Assert.Equal("core", host.Text("gmGoal()"));

        host.Run("host.setFollowing(false); host.setFollowing(true);").Go();
        Assert.Contains("1 src, 2 core, 3 one.cs*", host.Text("gmRows()"));
    }

    [Fact]
    public void Of_many_folders_only_those_that_fit_are_opened()
    {
        var host = Trail(rows: 26).Run("host.goTo(2, 'w5');").Go(700);

        var rows = host.Text("gmRows()");
        // web, many and its 10 folders are 13 rows with api and pages; each folder has six files.
        Assert.Contains("2 f0, 3 0.ts*", rows);
        Assert.Matches("2 f1, 3 \\d+\\.ts\\*", rows); // the height of a row counts, not that of the empty place that stands before the rows
        Assert.Contains("2 f9*", rows);
        Assert.InRange(host.Number("host.outline(0, 200).total"), 14, 34);
        Assert.Equal("0.ts", host.Text("gmGoal()"));
        // One folder is opened also where it does not fit.
        Assert.Contains("3 0.ts*", Trail(rows: 3).Run("host.goTo(2, 'w5');").Go(700).Text("gmRows()"));
    }

    [Fact]
    public void Two_places_in_turn_do_not_open_and_close_the_outline()
    {
        var host = Trail().Run("host.goTo(1, 'a2');").Go().Run("host.goTo(1, 'a3');").Go();
        var before = host.Text("gmRows().replaceAll('*', '')");

        host.Run("host.goTo(1, 'a4');").Go();
        Assert.Equal(before, host.Text("gmRows().replaceAll('*', '')"));
        host.Run("host.goTo(1, 'a5');").Go();
        Assert.Equal(before, host.Text("gmRows().replaceAll('*', '')"));
        Assert.Equal("two.cs", host.Text("gmGoal()"));
    }

    [Theory]
    [InlineData("root.fire('pointermove', { target: world.outline, clientX: 5, clientY: 5 });")]
    [InlineData("root.fire('pointerdown', { target: world.outline, clientX: 5, clientY: 5 });")]
    [InlineData("root.fire('wheel', { target: world.outline });")]
    [InlineData("root.fire('keydown', { target: world.outline });")]
    public void The_outline_waits_for_the_hand_in_it(string act)
    {
        var host = Trail().Run(act).Run("host.next(); var was = last().outlineFollow.number;").Go(2500);
        Assert.Equal("true true", host.Text("last().isFollowing + ' ' + (last().outlineFollow.number === was)"));
        Assert.DoesNotContain("home.ts", host.Text("gmRows()"));

        // A list that moves under a resting pointer is no movement of the hand.
        host.Run("root.fire('pointermove', { target: world.outline, clientX: 5, clientY: 5 });").Go(act.Contains("pointer", StringComparison.Ordinal) ? 700 : 3300);
        Assert.Equal("home.ts", host.Text("gmGoal()"));
    }

    [Fact]
    public void What_is_chosen_in_the_outline_leaves_following_on()
    {
        var host = Trail().Go(6000).Run("var at = drawing.at; host.visit(2, '');").Go(6000);
        Assert.True(host.Is("last().isFollowing && last().selection.repositoryId === 2 && (drawing.at.x !== at.x || drawing.at.k !== at.k)"));

        host.Run("host.goTo(1, 'a2');").Go(200);
        Assert.True(host.Is("last().isFollowing"));
        Assert.Equal("guide.md", host.Text("gmGoal()"));
        // Elsewhere the choice of a folder ends it, and without following the outline goes to a file as before.
        host.Run("host.select(1, 'docs');").Go();
        Assert.True(host.Is("!last().isFollowing"));
        Assert.Equal("docs", host.Text("gmGoal()"));
        // The row that was pressed is in view: the list does not move below the pointer. A file switches following on.
        host.Run("var was = last().outlineFollow.number; host.visit(1, 'docs/guide.md');").Go();
        Assert.True(host.Is("last().isFollowing && last().selection.path === 'docs/guide.md' && last().outlineFollow.number === was"));
        // What was selected elsewhere is said to be that: the keyboard of the list goes on from it.
        host.Run("host.select(1, 'docs/guide.md');").Go();
        Assert.True(host.Is("last().outlineFollow.number !== was && last().outlineFollow.isSelection"));
    }

    /// <summary>A press on the map ends the wait for the hand in the list, although it reports nothing itself.</summary>
    [Fact]
    public void The_outline_goes_on_as_soon_as_the_hand_is_elsewhere()
    {
        var host = Trail().Run("root.fire('wheel', { target: world.outline }); host.next();").Go(200);
        Assert.DoesNotContain("home.ts", host.Text("gmRows()"));
        host.Run("root.fire('pointerdown', { target: page.body, clientX: 5, clientY: 5 });").Go(50);
        Assert.Equal("home.ts", host.Text("gmGoal()"));
    }

    // What is selected elsewhere comes into view in the outline, whether the camera follows or not.

    [Theory]
    [InlineData("host.showResult(0);")]
    [InlineData("host.stepResult(1);")]
    public void A_commit_that_was_found_is_what_the_person_chose_in_the_list_of_commits(string act)
    {
        var host = Trail("commits").Run("host.search('w2');").Go().Run(act).Go();
        Assert.True(host.Is("last().isFollowing"));
        Assert.Equal("w2 true true", host.Text("(function (f) { return host.commits(f.row, 1).rows[0].sha + ' ' + f.isCommits + ' ' + f.isSelection; })(last().outlineFollow)"));
    }

    [Theory]
    [InlineData("host.search('end.ts'); host.stepResult(1);")] // Enter in the search
    [InlineData("host.search('end.ts'); host.showResult(0);")]
    [InlineData("host.select(2, 'pages/end.ts');")]
    [InlineData("host.selectFile('web/pages/end.ts');")]
    public void What_is_selected_comes_into_view_in_the_outline(string select)
    {
        // The person closed the folder before and has a hand in the list; following is off.
        var host = Trail().Run("host.goTo(2, 'w4');").Go().Run("host.toggleOutline(2, 'pages'); host.setFollowing(false);").Go();
        Assert.DoesNotContain("end.ts", host.Text("gmRows()"));
        Assert.True(host.Is("last().outlineFollow === null"));

        host.Run("root.fire('wheel', { target: world.outline }); " + select).Go(100);

        Assert.Equal("pages/end.ts", host.Text("last().selection.path"));
        Assert.Equal("end.ts", host.Text("gmGoal()"));
        Assert.Contains("0 web, 1 pages, 2 end.ts*", host.Text("gmRows()"));
    }

    [Fact]
    public void A_click_on_the_map_brings_the_row_into_view_and_following_goes_on()
    {
        var host = Trail().Run("host.goTo(2, 'w4');").Go(6000).Run("var at = gmScreen(1, ''); press(at); release(at);").Go(100);

        Assert.Equal("1 true", host.Text("last().selection.repositoryId + ' ' + last().isFollowing"));
        Assert.Equal("api", host.Text("gmGoal()"));
        host.Run("host.goTo(1, 'a2');").Go(600);
        Assert.Equal("guide.md", host.Text("gmGoal()"));
    }

    [Fact]
    public void An_outline_that_opens_later_goes_to_what_is_selected()
    {
        var host = Trail().Run("host.goTo(2, 'w4'); host.setFollowing(false); var was = world.outline; world.outline = null;").Go();
        host.Run("host.select(1, 'docs/guide.md');").Go();
        Assert.True(host.Is("last().outlineFollow === null"));

        host.Run("world.outline = was; host.outlineShown();").Go();
        Assert.Equal("guide.md", host.Text("gmGoal()"));
    }

    [Fact]
    public void A_commit_that_the_search_goes_to_comes_into_view_in_the_list_of_commits()
    {
        var host = Trail("commits").Run("host.setFollowing(false);").Go().Run("host.search('w2');").Go().Run("host.stepResult(1);").Go(100);

        Assert.Equal("w2", host.Text("last().moment.sha"));
        Assert.Equal("w2 true", host.Text("host.commits(last().outlineFollow.row, 1).rows[0].sha + ' ' + last().outlineFollow.isCommits"));
    }

    [Fact]
    public void A_search_for_something_that_is_not_there_yet_goes_to_the_folder_it_will_be_in()
    {
        var host = Trail().Run("host.goTo(2, 'w1'); host.setFollowing(false);").Go().Run("host.select(2, 'pages/end.ts');").Go();

        Assert.Equal("pages", host.Text("gmGoal()"));
    }

    [Fact]
    public void Without_following_the_outline_stays_and_goes_there_when_it_begins_again()
    {
        var host = Trail().Run("host.setFollowing(false);").Go().Run("host.goTo(2, 'w1');").Go();
        Assert.Equal("0 api, 1 src, 2 core, 3 one.cs, 3 two.cs, 0 web*", host.Text("gmRows()"));
        Assert.True(host.Is("last().outlineFollow === null"));

        host.Run("root.fire('wheel', { target: world.outline }); host.setFollowing(true);").Go(100);
        Assert.Equal("home.ts", host.Text("gmGoal()"));
    }

    [Fact]
    public void An_outline_that_is_not_in_view_costs_nothing_and_the_map_never_changes()
    {
        var with = Trail().Run("host.goTo(2, 'w5');").Go(6000);
        var without = Trail().Run("world.outline = null; host.goTo(2, 'w5');").Go(6000);

        Assert.True(without.Is("last().outlineFollow === null"));
        Assert.DoesNotContain("many", without.Text("gmRows()"));
        Assert.Equal(without.Text("drawing.list.nodes.count + ' ' + drawing.at.k + ' ' + drawing.at.x"), with.Text("drawing.list.nodes.count + ' ' + drawing.at.k + ' ' + drawing.at.x"));
        Assert.Equal(without.Number("server.asked.length"), with.Number("server.asked.length"));
    }

    [Fact]
    public void In_a_replay_the_outline_moves_at_most_twice_in_a_second_and_ends_at_the_last_commit()
    {
        var host = Trail().Run("host.setSpeed(8); host.replay(); var moves = [], known = last().outlineFollow && last().outlineFollow.number;");
        for (var i = 0; i < 700; i++)
            host.Run("gmTurn(16); if (last().outlineFollow && last().outlineFollow.number !== known) { known = last().outlineFollow.number; moves.push(world.now); }");

        Assert.True(host.Is("moves.length > 1 && moves.every(function (t, i) { return i === 0 || t - moves[i - 1] >= 480; })"), host.Text("moves.join()"));
        Assert.Equal("0.ts", host.Text("gmGoal()"));
    }

    [Theory]
    [InlineData("host.next();", "home.ts")]
    [InlineData("host.goTo(1, 'a2'); host.previous();", "home.ts")]
    [InlineData("host.last();", "0.ts")]
    [InlineData("host.goTo(2, 'w2');", "end.ts")]
    [InlineData("timelineCalls.begin(); timelineCalls.preview(8); timelineCalls.commit();", "end.ts")]
    [InlineData("world.outline = null; host.goTo(2, 'w2'); host.pause(); gmTurn(16); gmList('files', 30); host.outlineShown();", "end.ts")]
    public void Every_way_to_a_commit_opens_its_files(string go, string file)
    {
        // The pointer went over the list on its way to the button, and the button is pressed.
        var host = Trail().Go(1000).Run("root.fire('pointermove', { target: world.outline, clientX: 5, clientY: 5 }); root.fire('pointerdown', { target: gmElement('button'), clientX: 50, clientY: 500 });");
        host.Run(go).Go(100);
        Assert.Equal(file, host.Text("gmGoal()"));
        // The files of the newest commit are in view at Now too, and there it is not the shown one.
        Assert.Contains(file, host.Text("gmRows()"));
        Assert.Equal(!host.Is("last().stop.arrived"), host.Text("gmRows()").Contains(file + "*", StringComparison.Ordinal));
    }

    [Fact]
    public void First_and_last_jump_and_nothing_plays()
    {
        var host = Trail().Run("host.replay();").Go(2000).Run("host.first();").Go(3000);
        Assert.Equal("Paused 0", host.Text("last().playback.state + ' ' + shown[shown.length - 1][0]"));
        host.Run("host.replay();").Go(2000).Run("key('Home');").Go(3000);
        Assert.Equal("Paused 0", host.Text("last().playback.state + ' ' + shown[shown.length - 1][0]"));
        host.Run("host.last();").Go();
        Assert.Equal("Live 10", host.Text("last().playback.state + ' ' + shown[shown.length - 1][0]"));
    }

    [Fact]
    public void In_the_list_of_commits_it_goes_to_the_shown_one()
    {
        var host = Trail("commits").Run("host.goTo(2, 'w2');").Go();

        Assert.Equal("w2 true", host.Text("(function (c) { return c.sha + ' ' + c.isCurrent; })(host.commits(last().outlineFollow.row, 1).rows[0])"));
        Assert.False(host.Is("last().outlineFollow.isSelection")); // the work goes there, not the person
        Assert.DoesNotContain("pages", host.Text("gmRows()"));
        // The other list is shown now: it goes there at once.
        host.Run("gmList('files', 30); host.outlineShown();").Go();
        Assert.Equal("end.ts", host.Text("gmGoal()"));
    }

    [Theory]
    [InlineData(100, null)] // it is in view
    [InlineData(590, 490)] // too low: a third from the top
    [InlineData(-400, -500)]
    public void The_list_scrolls_only_when_the_row_is_not_in_view(int top, int? by)
    {
        var host = Trail().Run($$"""
            var scrolled = null; page.activeElement = 'the focus';
            Object.assign(world.outline, { clientHeight: 300, getBoundingClientRect: function () { return { top: 50 }; }, scrollBy: function (o) { scrolled = o; } });
            page.getElementById = function () { return { closest: function () { return world.outline; }, getBoundingClientRect: function () { return { top: 50 + {{top}}, height: 20 }; } }; };
            host.revealFollowed('row');
            """);
        Assert.Equal(by is null ? "null" : by + " smooth", host.Text("scrolled ? scrolled.top + ' ' + scrolled.behavior : 'null'"));

        host.Run("motion.matches = true; host.revealFollowed('row');");
        Assert.True(host.Is("scrolled === null || scrolled.behavior === 'auto'"));
    }

    [Fact]
    public void The_lists_hold_everything_of_a_moment_in_parts()
    {
        var host = Rested().Run("host.goTo(1, 'api3');").Go().Run("host.toggleOutline(1, ''); host.toggleOutline(1, 'docs');");
        Assert.Equal(["0 api", "1 docs", "2 api0.md", "2 api1.md", "2 api2.md", "2 api3.md", "1 src", "0 web", "0 lib"], host.Get<string[]>("host.outline(0, 100).rows.map(function (r) { return r.depth + ' ' + r.name; })"));
        Assert.Equal("9 api1.md api2.md", host.Text("host.outline(3, 2).total + ' ' + host.outline(3, 2).rows.map(function (r) { return r.name; }).join(' ')"));

        Assert.Equal("18 lib5 true", host.Text("(function (c) { return c.total + ' ' + c.rows[0].sha + ' ' + c.rows[0].isAhead; })(host.commits(0, 1))"));
        Assert.Equal(["api3", "api2", "api1", "api0"], host.Get<string[]>("host.history(1, 'src/api.cs', 0, 50).rows.map(function (r) { return r.sha; })"));
        Assert.Equal(["api3"], host.Get<string[]>("host.history(1, 'docs/api3.md', 0, 50).rows.map(function (r) { return r.sha; })"));
        Assert.Equal(4, host.Number("host.history(1, 'docs', 0, 50).total"));
        Assert.Equal(["docs/api3.md 1", "src/api.cs 2"], host.Get<string[]>("host.files(1, 'api3', 0, 50).rows.map(function (f) { return f.path + ' ' + f.kind; }).sort()"));
    }

    [Fact]
    public void Merged_commits_come_in_pages_and_a_generation_that_is_gone_loads_the_new_one()
    {
        var host = Rested().Run("""
            server.change = function (url) {
                var at = /side\/g1\/1\/api3\?offset=(\d+)/.exec(url);
                return at ? { status: 200, body: { schemaVersion: 1, projectionGeneration: 'g1', repositoryId: 1, mergeSha: 'api3', commits: [{ sha: 's' + at[1], author: 'Eve', committedAt: 5, subject: '<b>x</b>', flags: 0, fileCount: 2 }], nextOffset: at[1] === '0' ? 1 : null } } : null;
            };
            var got = null; function take(r) { got = r; }
            host.sideCommits(1, 'api3', false).then(take);
            """).Go();
        Assert.Equal("s0 true <b>x</b>", host.Text("got.rows.map(function (r) { return r.sha; }).join() + ' ' + got.hasMore + ' ' + got.rows[0].subject"));
        host.Run("host.sideCommits(1, 'api3', true).then(take);").Go();
        Assert.Equal("s0,s1 false", host.Text("got.rows.map(function (r) { return r.sha; }).join() + ' ' + got.hasMore"));

        host.Run("server.data = gmThree('g2', 7); host.sideCommits(1, 'api4', false).then(take);").Go(1000);
        Assert.Equal("21", host.Text("String(last().stepCount)"));
        Assert.NotEqual("", host.Text("got.problem"));
    }

    [Fact]
    public void Another_pixel_ratio_is_drawn_at_once_also_when_the_map_rests()
    {
        // The window goes to another screen: its size in CSS pixels stays, so nothing else asks for a frame, and the map would stay blurred.
        var host = new HostScripts().Run("motion.matches = true;").Open().Go(3000);
        Assert.Equal(0, host.Number("world.frames.size"));
        host.Run("var draws = drawing.draws, sizes = drawing.sizes.length; gmRatio(1.5);").Go();

        Assert.True(host.Is("drawing.draws > draws && drawing.sizes.length === sizes + 1"), host.Text("[draws, drawing.draws, sizes, drawing.sizes.length].join()"));
        host.Run("draws = drawing.draws; gmRatio(2);").Go();
        Assert.True(host.Is("drawing.draws > draws && drawing.sizes.length === sizes + 2"));
    }

    [Fact]
    public void Reduced_motion_opens_at_the_end_and_follows_a_change_of_the_setting()
    {
        var host = new HostScripts().Run("motion.matches = true;").Open();
        Assert.Equal("Live", host.Text("last().playback.state"));
        Assert.Equal(18, host.Number("shown[shown.length - 1][0]"));
        host.Run("motion.matches = false; motion.fire('change'); host.replay();").Go();
        Assert.Equal("Playing", host.Text("last().playback.state"));
    }

    [Theory]
    [InlineData(32, 0, false)] // a slow screen
    [InlineData(16, 0, false)]
    [InlineData(16, 48, true)] // a slow machine: frames are missed again and again
    public void Only_a_machine_that_cannot_keep_up_gets_less_detail(int frame, int late, bool expected)
    {
        var host = new HostScripts("gmThree('g1', 40)").Run("gmMount();");
        host.Run("var set = S.set, reduced = false; S.set = function (scene, changes) { if (changes.reducedDetail) reduced = true; return set(scene, changes); };");
        for (var i = 0; i < 300; i++)
            host.Run($"gmTurn({(late > 0 && i % 5 == 0 ? late : frame)});");
        Assert.Equal(expected, host.Is("reduced"));
    }

    /// <summary>A map that moves all the time on a screen. `play`: seconds, the rate, and how many refreshes a frame with work takes, one after the other, or a function that says which. One without work takes one, and `left` counts those. `less` is true while there is less detail, `changes` says when that changed. `hand`: seconds in which the hand moves the map every so many refreshes.</summary>
    private const string Screen = """
        var set = S.set, reduced = false, frame = 0, screenTime = 0, update = S.update, updates = 0, had = -1, left = 0, less = false, changes = [];
        S.update = function () { updates++; return update.apply(null, arguments); };
        S.set = function (scene, values) {
            if ('reducedDetail' in values && values.reducedDetail !== less) { less = values.reducedDetail; reduced = reduced || less; changes.push({ at: world.now, less: less }); }
            return set(scene, values);
        };
        /** A machine for which the whole detail is too much. */
        function weak() { return less ? [1] : [1, 3, 2, 3]; }
        function play(seconds, rate, refreshes, late) {
            for (var end = world.now + seconds * 1000; world.now < end; frame++) {
                if (world.frames.size === 0) { host.replay(); if (world.frames.size === 0) throw new Error('The map does not move.'); }
                var each = typeof refreshes === 'function' ? refreshes() : refreshes;
                if (updates === had) left++;
                screenTime = Math.max(screenTime, world.now - 20) + (1000 / rate) * (updates === had ? 1 : each[frame % each.length]);
                had = updates;
                // The callback comes after the time stamp of its frame, now and then much later.
                gmTurn(screenTime + (late && frame % 40 === 0 ? late : 0.2) - world.now, screenTime);
            }
        }
        function hand(seconds, rate, refreshes, every, act) {
            for (var end = world.now + seconds * 1000, n = 0; world.now < end; n++) {
                // What the hand does while a frame is worked on is heard before the next one.
                if (n % (every || 1) === 0) act(n);
                screenTime = Math.max(screenTime, world.now - 20) + (1000 / rate) * (updates === had ? 1 : refreshes[n % refreshes.length]);
                had = updates;
                gmTurn(screenTime + 0.2 - world.now, screenTime);
            }
        }
        function pan(n) { move({ x: 22 + n % 40, y: 12 }); }
        function wheel(n) { parts.stage.fire('wheel', point({ x: 500, y: 350 }, { deltaY: n % 40 < 20 ? 4 : -4, deltaMode: 0 })); }
        /** The whole computer stands still, and nobody says so. */
        function stop(milliseconds) { screenTime = world.now + milliseconds; gmTurn(milliseconds + 0.2, screenTime); }
        """;

    private static HostScripts Watched(int commits = 40) => new HostScripts($"gmThree('g1', {commits})").Open(1200).Run(Screen + "host.setSpeed(2); screenTime = world.now;");

    [Theory]
    [InlineData(30, 12)]
    [InlineData(30, 18)]
    [InlineData(60, 12)]
    [InlineData(120, 6)]
    [InlineData(144, 5)]
    public void A_callback_that_comes_late_now_and_then_takes_no_detail_away(int rate, int late)
    {
        // Late once and in time again: between the callbacks there is a short gap then, which is not the pace of the screen.
        var host = Watched().Run($"play(12, {rate}, [1], {late});");
        Assert.False(host.Is("reduced"));
    }

    [Theory]
    [InlineData(60, 30)]
    [InlineData(144, 30)]
    [InlineData(30, 60)]
    [InlineData(144, 60)]
    [InlineData(60, 144)]
    public void Another_screen_takes_no_detail_away_and_a_slow_machine_is_still_found_there(int first, int second)
    {
        var host = Watched().Run($"play(6, {first}, [1]); play(12, {second}, [1]);");
        Assert.False(host.Is("reduced"));

        // More than 24 ms and more than one refresh, again and again.
        host.Run($"play(8, {second}, [{(second == 144 ? "1, 5, 6, 5" : "1, 3, 2, 3")}]);");
        Assert.True(host.Is("reduced"));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(30)]
    public void A_load_of_half_a_second_takes_no_detail_away_also_when_the_screen_changes_after_it(int rate)
    {
        var host = Watched().Run($"play(12, {rate}, [1]); play(0.5, {rate}, [1, 3, 2, 3]); play(5, {rate}, [1]);");
        Assert.False(host.Is("reduced"));
        Assert.False(host.Run("play(12, 30, [1]);").Is("reduced"));
    }

    [Fact]
    public void There_and_back_and_there_again_within_seconds_takes_no_detail_away()
    {
        Assert.False(Watched().Run("play(6, 60, [1]); play(4, 30, [1]); play(3, 60, [1]); play(12, 30, [1]);").Is("reduced"));
    }

    [Theory]
    [InlineData("1, 3, 2, 3")]
    [InlineData("3")]
    [InlineData("1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 3")] // one of 13 frames
    public void A_machine_that_was_slow_from_the_start_gets_less_detail(string refreshes)
    {
        Assert.True(Watched().Run($"play(8, 60, [{refreshes}]);").Is("reduced"));
    }

    [Fact]
    public void Asking_for_the_pace_of_the_screen_leaves_out_single_frames_and_only_once()
    {
        var host = Watched().Run("play(6, 60, [1]); var missed = 0, most = 0, row = 0; for (var i = 0; i < 600; i++) { var before = updates; play(0.03, 30, [1]); if (updates === before) { missed++; most = Math.max(most, ++row); } else row = 0; }");
        Assert.InRange(host.Number("missed"), 1, 4);
        Assert.Equal(1, host.Number("most")); // one after the other they would be a stop that can be seen
        Assert.False(host.Is("reduced"));
    }

    [Theory]
    [InlineData("20")]
    [InlineData("16, 24, 18")]
    [InlineData("20, 1")] // every second one
    [InlineData("150")] // more than two seconds each: the question alone takes a minute then
    public void The_slowest_machine_gets_less_detail_too(string refreshes)
    {
        Assert.True(Watched().Run($"play(100, 60, [{refreshes}]);").Is("reduced"));
    }

    [Fact]
    public void A_machine_that_was_never_quick_gets_less_detail()
    {
        // Another visit knows nothing yet, and every frame of it is slow, also those of the opening.
        var host = Watched().Run("host.dispose(); gmMount(1, 'another visit');");
        for (var i = 0; i < 20; i++)
            host.Run("gmTurn(330);");
        Assert.True(host.Run("screenTime = world.now; play(60, 60, [20]);").Is("reduced"));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(5_000)]
    [InlineData(28_800_000)]
    public void A_single_stop_of_the_computer_is_not_a_slow_machine(int milliseconds)
    {
        // A little later in the two seconds each time.
        var host = Watched().Run($"for (var i = 0; i < 20; i++) {{ play(2.1, 60, [1]); stop({milliseconds}); }} play(6, 60, [1]);");
        Assert.False(host.Is("reduced"));
        Assert.Equal(0, host.Number("left")); // and no reason to ask the screen
    }

    [Theory]
    [InlineData("pan")]
    [InlineData("wheel")]
    public void A_map_that_only_the_hand_moves_is_watched_too(string act)
    {
        var host = Watched().Run("host.goLive(); host.pause();").Go(3000).Run("press({ x: 2, y: 2 }); move({ x: 22, y: 12 });");
        host.Run($"hand(12, 60, [1], 1, {act});");
        Assert.False(host.Is("reduced"));
        Assert.True(host.Run($"hand(12, 60, [1, 3, 2, 3], 1, {act});").Is("less"));

        // Calm movement by hand brings it back, but not under the hand.
        host.Run($"hand(45, 60, [1], 1, {act});");
        Assert.True(host.Is("less"));
        Assert.False(host.Run("release({ x: 22, y: 12 });").Go(3000).Is("less"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void A_slow_hand_is_not_a_slow_machine_and_draws_nothing_more()
    {
        // Without stars: those are drawn until they are dark again, see the next test.
        var host = Watched().Run("host.setTheatre(false); host.goLive(); host.pause();").Go(3000).Run("press({ x: 2, y: 2 }); move({ x: 22, y: 12 });").Go(400); // until nothing is dimmed any more
        host.Run("var draws = drawing.draws, moves = 0; hand(30, 60, [1], 7, function (n) { moves++; pan(n / 7); });").Go(100);
        Assert.False(host.Is("reduced"));
        Assert.Equal(0, host.Number("left"));
        Assert.Equal(host.Number("moves"), host.Number("drawing.draws - draws"));
    }

    [Fact]
    public void A_slow_hand_under_stars_is_not_a_slow_machine_either()
    {
        // The stars stay bright between two movements of the hand, so there are pictures in between. They end after the last movement.
        var host = Watched().Run("host.goLive(); host.pause();").Go(3000).Run("press({ x: 2, y: 2 }); move({ x: 22, y: 12 });").Go(2000);
        host.Run("var draws = drawing.draws, moves = 0; hand(30, 60, [1], 7, function (n) { moves++; pan(n / 7); });");
        Assert.True(host.Is("drawing.draws - draws > moves"));
        Assert.False(host.Is("reduced"));
        Assert.Equal(0, host.Number("left"));
        Assert.Equal(0, host.Go(2000).Number("world.frames.size"));
    }

    [Theory]
    [InlineData("1, 3, 2, 3")]
    [InlineData("3")]
    [InlineData("3, 4, 5")]
    [InlineData("20")]
    public void A_slow_machine_is_asked_for_the_pace_only_when_it_can_change_something(string refreshes)
    {
        // Four frames each time: at first, and then once in a minute.
        var host = Watched().Run($"play(20, 60, [{refreshes}]);");
        Assert.True(host.Is("less"));
        Assert.InRange(host.Number("left"), 4, 9);
        host.Run($"left = 0; play(300, 60, [{refreshes}]);");
        Assert.Equal(1, host.Number("changes.length"));
        Assert.InRange(host.Number("left"), 4, 24);
    }

    [Fact]
    public void A_slow_screen_is_asked_once()
    {
        var host = Watched().Run("play(300, 30, [1]);");
        Assert.False(host.Is("reduced"));
        Assert.InRange(host.Number("left"), 0, 5);
    }

    [Fact]
    public void Before_detail_comes_back_the_screen_is_asked_whether_the_movement_was_calm()
    {
        // From a slow screen to a quicker one, where the frames are as slow as before: for the old screen that is calm.
        var host = Watched(6).Run("play(4, 30, [1]); play(8, 30, [1, 3, 2, 3]);");
        Assert.True(host.Is("less"));
        host.Run("play(60, 60, [2, 2.9, 2.9]);");
        Assert.True(host.Is("less"));
    }

    /// <summary>Without the whole detail since a load of six seconds. A replay is short here, so the map comes to rest often.</summary>
    private static HostScripts AfterALoad() => Watched(6).Run("play(4, 60, [1]); play(6, 60, [1, 3, 2, 3]);");

    [Fact]
    public void Detail_comes_back_at_rest_after_calm_movement()
    {
        var host = AfterALoad();
        Assert.True(host.Is("less"));
        host.Run("play(25, 60, [1]);");
        Assert.True(host.Is("less"));

        host.Run("play(60, 60, [1]);");
        Assert.False(host.Is("less"));
        Assert.Equal(2, host.Number("changes.length"));
        Assert.InRange(host.Number("changes[1].at - changes[0].at"), 30_000, 60_000);

        // It is in the picture, and then nothing is drawn any more.
        host.Run("host.goLive(); host.pause();").Go(4000);
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void Detail_comes_back_only_when_nothing_moves_and_with_one_drawing()
    {
        var host = AfterALoad().Run("var atRest = null, before = S.set; S.set = function (scene, values) { if (values.reducedDetail === false && less) atRest = { frames: world.frames.size, draws: drawing.draws }; return before(scene, values); };");
        host.Run("for (var i = 0; i < 6000 && !atRest; i++) play(0.01, 60, [1]);");
        Assert.True(host.Is("atRest !== null"));
        Assert.Equal(1, host.Number("world.frames.size")); // the one that draws it
        host.Go(3000);
        Assert.Equal(0, host.Number("world.frames.size"));
        Assert.Equal(1, host.Number("drawing.draws - atRest.draws"));
    }

    [Fact]
    public void Detail_does_not_come_back_under_the_hand()
    {
        // The replay is long here and still runs when the calm time is over.
        var host = Watched().Run("play(4, 60, [1]); play(6, 60, [1, 3, 2, 3]); play(45, 60, [1]); press({ x: 2, y: 2 }); move({ x: 22, y: 12 }); host.pause();").Go(3000);
        host.Run("move({ x: 42, y: 22 });").Go();
        Assert.True(host.Is("less"));
        Assert.False(host.Run("release({ x: 42, y: 22 });").Go().Is("less"));
    }

    [Fact]
    public void A_slow_time_begins_the_calm_time_again()
    {
        var host = AfterALoad().Run("play(20, 60, [1]); play(3, 60, [1, 3, 2, 3]); play(20, 60, [1]);");
        Assert.True(host.Is("less"));
        Assert.False(host.Run("play(45, 60, [1]);").Is("less"));
    }

    [Fact]
    public void Standing_still_is_no_calm_movement()
    {
        var host = AfterALoad().Run("host.goLive(); host.pause();").Go(60_000);
        Assert.True(host.Is("less"));
    }

    [Fact]
    public void Another_screen_does_not_keep_the_detail_away()
    {
        Assert.False(AfterALoad().Run("play(80, 30, [1]);").Is("less"));
    }

    [Fact]
    public void A_machine_that_is_too_slow_for_the_whole_detail_settles()
    {
        // Ten minutes of movement: less, and four times back for some seconds. The calm time is 30, 60, 120 and 240 s then.
        var host = Watched(6).Run("play(600, 60, weak);");
        Assert.Equal("less more less more less more less more less", host.Text("changes.map(function (c) { return c.less ? 'less' : 'more'; }).join(' ')"));
        Assert.Equal("30 60 120 240", host.Text("[1, 3, 5, 7].map(function (i) { var s = (changes[i].at - changes[i - 1].at) / 1000; return [240, 120, 60, 30].find(function (c) { return s >= c; }); }).join(' ')"));

        // The longest calm time is eight minutes.
        host.Run("changes = []; play(1100, 60, weak);");
        Assert.InRange(host.Number("changes.length"), 2, 4);
    }

    [Fact]
    public void A_machine_that_is_slow_with_less_detail_too_does_not_get_it_back()
    {
        Assert.Equal(1, Watched(6).Run("play(300, 60, [1, 3, 2, 3]);").Number("changes.length"));
    }

    [Fact]
    public void Another_context_keeps_what_is_known_of_the_machine_and_another_visit_does_not()
    {
        var host = AfterALoad();
        host.Run("host.dispose(); server.data.manifest.contextId = 2; gmMount(2);").Go(1200);
        Assert.True(host.Is("less"));
        host.Run("screenTime = world.now; play(80, 60, [1]);");
        Assert.False(host.Is("less"));

        host.Run("play(6, 60, [1, 3, 2, 3]);");
        Assert.True(host.Is("less"));
        host.Run("less = false; host.dispose(); server.data.manifest.contextId = 1; gmMount(1, 'another visit');").Go(1200);
        Assert.False(host.Is("less"));
    }

    [Fact]
    public void With_reduced_motion_a_replay_brings_the_detail_back_too()
    {
        var host = Watched(6).Run("motion.matches = true; motion.fire('change', {}); play(8, 60, [1, 3, 2, 3]);");
        Assert.True(host.Is("less"));
        Assert.False(host.Run("play(80, 60, [1]);").Is("less"));
    }

    /// <summary>A new size clears the canvas, so it is given only in the frame that draws right after it: the map follows the splitter without a flicker.</summary>
    [Fact]
    public void Under_the_hand_on_the_splitter_the_map_takes_its_new_size_with_a_drawing_and_never_starts_again()
    {
        var host = Rested().Run("""
            var draws = drawing.draws, sizes = drawing.sizes.length, asked = server.asked.length, alone = 0;
            for (var i = 1; i <= 20; i++) {
                parts.stage.clientWidth = 1000 - 10 * i;
                world.sizes.act();
                world.sizes.act(); // twice before one frame
                if (drawing.sizes.length !== sizes + i - 1) alone++;
                gmTurn(16);
                if (drawing.draws - draws !== i || drawing.sizes.length !== sizes + i) alone++;
            }
            """);
        Assert.Equal([0, 1, 0, 0, 800], host.Get<int[]>("[alone, drawing.made, drawing.ended, server.asked.length - asked, drawing.sizes[drawing.sizes.length - 1][0]]"));
    }

    [Fact]
    public void Empty_gone_and_without_commits_are_states()
    {
        Assert.Equal("empty", new HostScripts("gmData('g', [])").Open().Text("last().phase"));
        Assert.Equal("gone", new HostScripts().Run("server.change = function () { return { status: 404, body: {} }; };").Open().Text("last().phase"));

        var quiet = new HostScripts("gmThree('g', 0)").Open(2000);
        Assert.Equal("open 0 Idle 3", quiet.Text("[last().phase, last().stepCount, last().playback.state, last().repositoryCount].join(' ')"));
        Assert.Equal(0, quiet.Number("world.frames.size"));
        quiet.Run("server.data = gmThree('g2', 2); host.load();").Go(1000);
        Assert.Equal("Playing", quiet.Text("last().playback.state"));
    }

    /// <summary>The panel is drawn from it before there is a map.</summary>
    [Fact]
    public void The_page_learns_what_the_panel_shows_without_a_map()
    {
        const string told = "JSON.stringify(window.grayMoonActivity.host.remembered(1, 1))";
        Assert.Equal("""{"isNow":true,"selected":null,"listsCommits":false}""", new HostScripts().Text(told));
        var host = Rested().Run("host.goTo(1, 'api1'); host.select(1, 'src/api.cs'); host.keepPanel(true); host.dispose();");
        Assert.EndsWith("\"isNow\":false,\"selected\":{\"repositoryId\":1,\"path\":\"src/api.cs\"},\"listsCommits\":true}", host.Text(told));
    }

    // The stars behind the map (activity-sky.js). `placeOfStars()`: where they are in the last picture.

    private const string StarHelpers = """
        function placeOfStars() { return [drawing.stars.x, drawing.stars.y, drawing.stars.fly].join(); }
        function drag() { press({ x: 5, y: 690 }); move({ x: 60, y: 640 }); }
        function drop() { release({ x: 60, y: 640 }); }
        function kept() { var l = last(); return JSON.stringify([drawing.at, l.selection, l.playback, l.moment, l.isFollowing, l.isSoundOn, l.search]); }
        """;

    private static HostScripts UnderStars() => Rested().Run(StarHelpers);

    [Fact]
    public void The_stars_are_on_until_somebody_switches_them_off()
    {
        var host = UnderStars();

        Assert.True(host.Is("last().isTheatreOn && last().theatreProblem === '' && drawing.look === true && drawing.stars.glow === 0.6 && drawing.stars.tile === 1050"));
        Assert.False(host.Is("stored.has('graymoon.activity.v1.sky')"));
    }

    [Fact]
    public void After_a_movement_the_stars_get_darker_and_then_nothing_is_drawn()
    {
        var host = UnderStars().Run("""
            drag(); drop();
            var movedAt = 0, restedAt = 0, brightest = 0, was = '';
            for (var i = 0; i < 600 && !restedAt; i++) {
                gmTurn(16);
                if (JSON.stringify(drawing.at) !== was) { was = JSON.stringify(drawing.at); movedAt = world.now; }
                brightest = Math.max(brightest, drawing.stars.glow);
                if (world.frames.size === 0) restedAt = world.now;
            }
            """);

        Assert.InRange(host.Number("brightest"), 0.8, 1);
        Assert.InRange(host.Number("restedAt - movedAt"), 900, 1200);
        Assert.Equal(0.6, host.Number("drawing.stars.glow"));
        var draws = host.Number("drawing.draws");
        host.Go(5000);
        Assert.Equal((draws, 0d, 0d), (host.Number("drawing.draws"), host.Number("world.frames.size"), host.Number("world.timers.size")));
    }

    [Theory]
    [InlineData("drag();")]
    [InlineData("parts.stage.fire('wheel', { clientX: 400, clientY: 300, deltaY: -100, deltaMode: 0, target: parts.stage });")]
    [InlineData("press({ x: 400, y: 300 }, { pointerType: 'touch' }); press({ x: 500, y: 300 }, { pointerType: 'touch', pointerId: 2 }); move({ x: 560, y: 300 }, { pointerType: 'touch', pointerId: 2 });")]
    [InlineData("key('ArrowLeft');")]
    [InlineData("key('+');")]
    [InlineData("host.zoom(-1);")]
    [InlineData("var m = middle(); mini('pointerdown', { x: m.x + 60, y: m.y });")]
    [InlineData("host.setFollowing(true); host.goTo(1, 'api1');")]
    [InlineData("host.goLive(); host.setFollowing(true); server.data = gmThree('g2', 9); host.load();")]
    public void Every_movement_of_the_camera_moves_the_stars(string act)
    {
        var host = UnderStars().Run("host.zoom(1); host.zoom(1);").Go(5000);
        Assert.Equal((0.6, 0d), (host.Number("drawing.stars.glow"), host.Number("world.frames.size")));

        // In several runs: what the host asked the server for comes only between two of them.
        host.Run("var before = placeOfStars(), brightest = 0, isElsewhere = false;" + act);
        for (var part = 0; part < 40; part++)
            host.Run("for (var i = 0; i < 10; i++) { gmTurn(16); brightest = Math.max(brightest, drawing.stars.glow); isElsewhere = isElsewhere || placeOfStars() !== before; }");

        Assert.True(host.Is("isElsewhere"));
        Assert.InRange(host.Number("brightest"), 0.75, 1);
    }

    [Fact]
    public void The_playback_moves_no_star_while_the_camera_stands()
    {
        var host = new HostScripts("gmThree('g1', 40)").Open().Run(StarHelpers + "host.replay(); host.zoom(1);").Go(3000);
        Assert.False(host.Is("last().isFollowing"));

        host.Run("var skies = new Set(), steps = shown.length, draws = drawing.draws; for (var i = 0; i < 300; i++) { gmTurn(16); skies.add(placeOfStars() + ' ' + drawing.stars.glow); }");

        Assert.Equal("Playing", host.Text("last().playback.state"));
        Assert.True(host.Is("shown.length > steps + 1 && drawing.draws > draws + 10"));
        Assert.Equal(1, host.Number("skies.size"));
    }

    [Fact]
    public void A_repository_that_is_dragged_moves_no_star()
    {
        var host = UnderStars().Run("host.setFollowing(false); host.select(2, '');").Go(3000).Run("var before = placeOfStars(), camera = JSON.stringify(drawing.at), from = gmScreen(2, ''); press(from); move({ x: from.x + 90, y: from.y + 70 });").Go();

        Assert.True(host.Is("Math.hypot(gmScreen(2, '').x - from.x, gmScreen(2, '').y - from.y) > 50 && JSON.stringify(drawing.at) === camera"));
        Assert.True(host.Is("placeOfStars() === before && drawing.stars.glow === 0.6"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_map_takes_every_press_whether_there_are_stars_or_not(bool isOn)
    {
        var host = UnderStars().Run($"host.setTheatre({(isOn ? "true" : "false")}); host.select(1, '');").Go(3000);
        Assert.True(host.Is("last().selection !== null"));

        host.Run("press({ x: 1, y: 1 }); release({ x: 1, y: 1 });").Go();
        Assert.True(host.Is("last().selection === null"));
        host.Run("var x = drawing.at.x; drag();").Go();
        Assert.True(host.Is("drawing.at.x > x + 40"));
    }

    [Fact]
    public void The_button_changes_the_look_of_the_map_that_is_there_and_nothing_else()
    {
        var host = UnderStars().Run("host.select(1, ''); host.setSound(true); host.zoom(1);").Go(5000).Run("var before = kept(); host.setTheatre(false);").Go();

        Assert.True(host.Is("kept() === before && !last().isTheatreOn && drawing.look === false && drawing.stars === null"));
        Assert.Equal("0", host.Text("stored.get('graymoon.activity.v1.sky')"));
        host.Run("host.setTheatre(true);").Go();
        Assert.True(host.Is("kept() === before && last().isTheatreOn && drawing.look === true && drawing.stars.glow === 0.6"));
        Assert.Equal([1, 0, 2, 0], host.Get<int[]>("[drawing.made, drawing.ended, drawing.changed, world.frames.size]"));
    }

    [Fact]
    public void Stars_that_are_switched_off_while_they_get_darker_ask_for_no_more_frames()
    {
        var host = UnderStars().Run("drag(); drop();").Go(64);
        host.Run("for (var i = 0, was = ''; i < 200 && was !== JSON.stringify(drawing.at); i++) { was = JSON.stringify(drawing.at); gmTurn(16); }");
        Assert.True(host.Is("drawing.stars.glow > 0.7 && world.frames.size === 1"));

        host.Run("host.setTheatre(false);").Go(48);
        Assert.True(host.Is("drawing.stars === null && world.frames.size === 0"));
    }

    [Fact]
    public void Before_the_first_picture_the_choice_is_the_look_the_map_begins_with()
    {
        var host = new HostScripts().Run("gmMount(); host.setTheatre(false);").Go(400);

        Assert.True(host.Is("last().phase === 'open' && drawing.looks.length === 1 && drawing.look === false && drawing.changed === 0 && drawing.stars === null"));
    }

    [Fact]
    public void While_the_map_failed_the_button_is_only_the_choice()
    {
        var host = UnderStars().Run("drawing.fails = true; host.fit();").Go().Run("drawing.fails = false; var draws = drawing.draws; host.setTheatre(false);").Go(1000);

        Assert.Equal("The GPU is gone. 1 false", host.Text("last().rendererError + ' ' + drawing.made + ' ' + last().isTheatreOn"));
        Assert.True(host.Is("drawing.draws === draws && world.frames.size === 0"));
    }

    [Fact]
    public void When_the_stars_are_what_fails_the_map_is_back_without_them()
    {
        var host = UnderStars().Run("drawing.starsFail = true; host.fit();").Go();
        Assert.Equal("The GPU is gone.", host.Text("last().rendererError"));
        // Nothing hides it: with the stars it fails again.
        host.Run("host.tryAgain();").Go();
        Assert.Equal("The GPU is gone. 2", host.Text("last().rendererError + ' ' + drawing.made"));

        host.Run("host.setTheatre(false); host.tryAgain();").Go();
        Assert.True(host.Is("last().rendererError === null && drawing.made === 3 && drawing.look === false && drawing.stars === null"));
    }

    /// <summary>The messages of a feature that is gone and of one without repositories lie over a map that was there. Only a failure ends it.</summary>
    [Theory]
    [InlineData("server.change = function () { return { status: 404, body: {} }; };", "gone")]
    [InlineData("server.data = gmData('g2', []);", "empty")]
    public void A_message_over_the_map_leaves_its_look(string change, string phase)
    {
        Assert.Equal((phase, 0d), (new HostScripts().Run(change).Open().Text("last().phase"), new HostScripts().Run(change).Open().Number("drawing.made")));

        var host = UnderStars().Run(change + "host.load();").Go(1000);
        Assert.Equal(phase, host.Text("last().phase"));
        Assert.Equal([1, 0, 0], host.Get<int[]>("[drawing.made, drawing.ended, drawing.changed]"));
        Assert.True(host.Is("drawing.look === true"));
    }

    private const string LessDetail = "No stars while the map draws less detail.", NotKept = "This browser does not keep the choice.";

    [Fact]
    public void With_less_detail_there_are_no_stars_and_the_button_says_why()
    {
        var host = AfterALoad();
        Assert.True(host.Is("less && drawing.stars === null && drawing.look === true && last().isTheatreOn"));
        Assert.Equal(LessDetail, host.Text("last().theatreProblem"));

        // Off is off, without a reason.
        Assert.Equal("", host.Run("host.setTheatre(false); play(0.2, 60, [1]);").Text("last().theatreProblem"));
        // What is wrong with the picture is said first, then that the browser does not keep the choice.
        host.Run("var setItem = window.localStorage.setItem; window.localStorage.setItem = function () { throw new Error('full'); }; host.setTheatre(true); play(0.2, 60, [1]);");
        Assert.Equal(LessDetail, host.Text("last().theatreProblem"));

        host.Run("play(90, 60, [1]);");
        Assert.True(host.Is("!less && drawing.stars !== null && drawing.look === true"));
        Assert.Equal(NotKept, host.Text("last().theatreProblem"));
    }

    [Fact]
    public void Pictures_in_which_only_the_stars_get_darker_say_nothing_of_the_machine()
    {
        // The camera moves for one frame, and all that comes after it is late.
        var host = Watched().Run("host.pause(); host.setFollowing(false);").Go(4000).Run("var late = 0; for (var i = 0; i < 60; i++) { host.zoom(i % 2 ? 1 : -1); for (var j = 0; j < 40; j++) gmTurn(16); var at = JSON.stringify(drawing.at); while (world.frames.size) { gmTurn(60); if (JSON.stringify(drawing.at) === at) late++; } }");

        Assert.True(host.Is("late > 400"));
        Assert.False(host.Is("reduced"));
    }

    [Fact]
    public void The_detail_comes_back_as_soon_as_without_stars()
    {
        // The same movements: the hand moves the map all the time.
        static HostScripts Run(bool isOn) => Watched().Run($"host.setTheatre({(isOn ? "true" : "false")}); host.pause();").Go(4000)
            .Run("screenTime = world.now; press({ x: 12, y: 12 }); for (var n = 0; n < 6000 && changes.length < 2; n++) { if (n % 600 === 599) { release({ x: 22, y: 12 }); for (var i = 0; i < 60; i++) gmTurn(16); press({ x: 12, y: 12 }); screenTime = world.now; } move({ x: 22 + n % 40, y: 12 }); var each = n < 500 ? [1, 3, 2, 3][n % 4] : 1; screenTime = Math.max(screenTime, world.now - 20) + each * 1000 / 60; gmTurn(screenTime + 0.2 - world.now, screenTime); }");

        var with = Run(true);
        Assert.Equal(2, with.Number("changes.length"));
        Assert.Equal(Run(false).Text("JSON.stringify(changes)"), with.Text("JSON.stringify(changes)"));
    }

    [Fact]
    public void With_reduced_motion_the_stars_stand_still_also_when_it_changes_while_the_map_is_open()
    {
        const string Watch = "var skies = new Set(), brightest = 0; drag(); for (var i = 0; i < 100; i++) { gmTurn(16); skies.add(placeOfStars() + ' ' + drawing.stars.glow); brightest = Math.max(brightest, drawing.stars.glow); } drop();";
        var host = new HostScripts().Run("motion.matches = true;").Open().Go(6000).Run(StarHelpers + "var camera = JSON.stringify(drawing.at);" + Watch);
        Assert.True(host.Is("JSON.stringify(drawing.at) !== camera && skies.size === 1 && drawing.stars.glow === 0.6"));

        host.Run("motion.matches = false; motion.fire('change');").Go().Run(Watch);
        Assert.True(host.Is("skies.size > 5 && brightest > 0.7"));

        // In the middle of it.
        host.Run("drag(); gmTurn(16); var before = placeOfStars(); motion.matches = true; motion.fire('change');").Go(32);
        Assert.True(host.Is("placeOfStars() === before && drawing.stars.glow === 0.6"));
    }

    [Theory]
    [InlineData("page.hidden = true; page.fire('visibilitychange');", "page.hidden = false; page.fire('visibilitychange');")]
    public void Nothing_gets_darker_after_the_map_was_out_of_sight(string hide, string show)
    {
        var host = UnderStars().Run("drag(); drop();").Go(200);
        Assert.True(host.Is("drawing.stars.glow > 0.7"));

        host.Run(hide).Go(500);
        Assert.Equal(0, host.Number("world.frames.size"));
        host.Run("var before = placeOfStars(), brightest = 0;" + show + "for (var i = 0; i < 5; i++) { gmTurn(16); brightest = Math.max(brightest, drawing.stars.glow); }");
        Assert.True(host.Is("brightest === 0.6 && placeOfStars() === before && world.frames.size === 0"));
    }

    [Fact]
    public void A_choice_that_the_browser_does_not_keep_holds_for_the_next_map_of_the_page()
    {
        var host = UnderStars().Run("var setItem = window.localStorage.setItem; window.localStorage.setItem = function () { throw new Error('full'); }; host.setTheatre(false);").Go();
        Assert.Equal(NotKept, host.Text("last().theatreProblem"));

        host.Run("host.dispose(); server.data.manifest.contextId = 2; gmMount(2);").Go(1000);
        Assert.True(host.Is("!last().isTheatreOn && drawing.look === false"));
        Assert.Equal(NotKept, host.Text("last().theatreProblem"));

        host.Run("window.localStorage.setItem = setItem; host.setTheatre(true);").Go();
        Assert.True(host.Is("last().isTheatreOn && last().theatreProblem === '' && stored.get('graymoon.activity.v1.sky') === '1'"));
    }

    [Fact]
    public void Another_map_begins_with_the_stored_choice_and_one_that_is_open_keeps_its_own()
    {
        var host = UnderStars().Run("stored.set('graymoon.activity.v1.sky', '0'); host.zoom(1);").Go(2000);
        Assert.True(host.Is("last().isTheatreOn && drawing.look === true"));

        host.Run("host.dispose(); server.data.manifest.contextId = 2; gmMount(2);").Go(1000);
        Assert.True(host.Is("!last().isTheatreOn && drawing.look === false && drawing.stars === null"));
    }

    // The theatre mode. What the page has to say of it is in the marks of the section; `area` is what the renderer gets of the free area.

    /// <summary>`resizes`: what the camera and the scene were given; the marks of the section go into `drawing.steps` too.</summary>
    private const string TheatreHelpers = StarHelpers + """
        var resizes = { camera: [], scene: [] }, resizeCamera = C.resize, resizeScene = S.resize, setMark = root.toggleAttribute, covered = null, setScene = S.set;
        C.resize = function (c, width, height) { resizes.camera.push([width, height].join()); return resizeCamera.apply(this, arguments); };
        S.resize = function (scene, width, height, reach) { resizes.scene.push([width, height, reach ? reach.left : 'none'].join()); return resizeScene.apply(this, arguments); };
        S.set = function (scene, what) { if (what.covered) covered = what.covered.join(); return setScene.apply(this, arguments); };
        root.toggleAttribute = function (name, on) { if (name === 'data-activity-theatre') drawing.steps.push(on ? 'mark' : 'no mark'); setMark.call(this, name, on); };
        function areaNow() { var a = drawing.area; return a && [a.x, a.y, a.width, a.height, a.free].join() + ' ' + [a.clip.left, a.clip.top, a.clip.right, a.clip.bottom].join(); }
        function sizeNow() { return drawing.sizes[drawing.sizes.length - 1].join(); }
        function holderNow() { return drawing.holder === parts.canvas ? 'stage' : drawing.holder === parts.space ? 'view' : drawing.holder === pageSpace ? 'page' : 'nothing'; }
        """;

    /// <summary>The map rests in the theatre look, and no panel is open.</summary>
    private static HostScripts Theatre() => Rested().Run(TheatreHelpers);

    /// <summary>The same with the panel beside the map.</summary>
    private static HostScripts BesideThePanel() => Theatre().Run("gmPanelBeside(); gmSized(parts.stage, parts.space);").Go(1000);

    [Fact]
    public void The_page_has_the_theatre_look_from_the_start_and_keeps_it_with_the_first_picture()
    {
        var host = new HostScripts().Run(TheatreHelpers + "gmMount();");
        Assert.True(host.Is("drawing.draws === 0"));
        for (var i = 0; i < 60 && host.Is("drawing.draws === 0"); i++)
        {
            Assert.True(host.Is("isTheatre()"));
            host.Go(16);
        }

        Assert.Equal("mark boxes resize draw", host.Text("drawing.steps.slice(0, 4).join(' ')"));
        Assert.True(host.Is("drawing.steps.indexOf('no mark') < 0"));
        Assert.Equal((true, "view", 0d, 1d), (host.Is("isTheatre()"), host.Text("holderNow()"), host.Number("drawing.places"), host.Number("parts.space.children.length")));
        Assert.True(host.Is("drawing.looks.length === 1 && drawing.look === true"));
    }

    /// <summary>The page is on the screen before it has a map, and its styles go by the document then.</summary>
    [Fact]
    public void The_document_knows_the_choice_before_there_is_a_map_and_the_map_says_that_it_is_open()
    {
        const string IsDark = "'data-activity-sky' in page.documentElement.attributes", IsOpen = "'data-activity-opened' in root.attributes";
        var host = new HostScripts();
        Assert.True(host.Is($"{IsDark} && !({IsOpen})")); // without a choice it is on
        host.Run("stored.set('graymoon.activity.v1.sky', '0'); window.grayMoonActivity.host.remembered(1, 1);");
        Assert.False(host.Is(IsDark));

        host.Run("gmMount();");
        Assert.True(host.Is(IsOpen));
        host.Run("host.setTheatre(true);");
        Assert.True(host.Is(IsDark));
    }

    /// <summary>Blazor gives the document the attributes that the new page came with, and the mark is not one of them.</summary>
    [Fact]
    public void The_document_still_knows_the_choice_after_a_navigation()
    {
        var host = new HostScripts().Run("page.documentElement.attributes = {}; world.navigated.forEach(function (act) { act(); });");

        Assert.True(host.Is("'data-activity-sky' in page.documentElement.attributes"));
    }

    /// <summary>Nothing is drawn, so the page changes at once.</summary>
    [Fact]
    public void While_the_map_loads_the_button_and_the_full_page_change_the_look_at_once()
    {
        var host = new HostScripts().Run(TheatreHelpers + "places.main = [180, 0, 1400, 900]; places.article = [180, 56, 1400, 844]; gmMount(); gmExpand(true);");
        Assert.Equal("180px 56px 1400px 844px", host.Text("[pageSpace.style.left, pageSpace.style.top, pageSpace.style.width, pageSpace.style.height].join(' ')"));
        Assert.True(host.Is("isTheatre() && !host.setTheatre(false) && !isTheatre() && !host.setTheatre(true) && isTheatre() && drawing.draws === 0"));
    }

    [Fact]
    public void Switched_off_from_the_beginning_the_map_is_as_it_always_was()
    {
        var host = new HostScripts().Run("stored.set('graymoon.activity.v1.sky', '0');" + TheatreHelpers).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000).Run("gmPanelBeside(); gmSized(parts.stage, parts.space);").Go(1000);

        Assert.Equal(("stage", "1000,700,1", "null", false), (host.Text("holderNow()"), host.Text("sizeNow()"), host.Text("String(drawing.area)"), host.Is("isTheatre()")));
        Assert.True(host.Is("drawing.look === false && drawing.stars === null && drawing.places === 0 && drawing.steps.indexOf('boxes') < 0"));
        Assert.True(host.Is("resizes.scene.every(function (r) { return r === '1000,700,none'; })"), host.Text("resizes.scene.join(' ')"));
        // What is not the stage asks for nothing then, the class of the full page neither.
        Assert.Equal(0, host.Number("world.frames.size"));
        host.Run("var draws = drawing.draws, cameras = resizes.camera.length; gmSized(parts.space, main); gmExpand(true); main.fire('scroll'); parts.stage.parentElement.fire('scroll');");
        Assert.Equal((0d, 0d, 0d), (host.Number("world.frames.size"), host.Number("drawing.draws - draws"), host.Number("resizes.camera.length - cameras")));
    }

    [Fact]
    public void A_press_changes_the_picture_and_the_page_in_one_frame()
    {
        var host = BesideThePanel().Run("host.setTheatre(false); drawing.steps = [];");
        Assert.Equal((true, "1360,702,1"), (host.Is("isTheatre()"), host.Text("sizeNow()")));
        host.Run("gmTurn(16);");
        Assert.Equal("look place resize draw no mark", host.Text("drawing.steps.join(' ')"));
        Assert.Equal(("stage", "1000,700,1", "null", false), (host.Text("holderNow()"), host.Text("sizeNow()"), host.Text("String(drawing.area)"), host.Is("isTheatre()")));

        host.Go(1000).Run("host.setTheatre(true); drawing.steps = [];");
        Assert.False(host.Is("isTheatre()"));
        host.Run("gmTurn(16);");
        Assert.Equal("look place boxes resize draw mark", host.Text("drawing.steps.join(' ')"));
        Assert.Equal(("view", "1360,702,1", true), (host.Text("holderNow()"), host.Text("sizeNow()"), host.Is("isTheatre()")));
        Assert.Equal((1d, 0d), (host.Number("drawing.made"), host.Number("drawing.ended")));
    }

    [Fact]
    public void A_press_moves_no_camera_and_keeps_everything_that_the_person_chose()
    {
        var host = BesideThePanel().Run("host.pause(); host.select(1, 'src/api.cs'); host.setSound(true); host.search('api'); host.zoom(1);").Go(5000)
            .Run("var before = kept(), cameras = resizes.camera.length; host.setTheatre(false);").Go(1000);
        Assert.True(host.Is("kept() === before && resizes.camera.length === cameras"));

        host.Run("host.setTheatre(true);").Go(1000);
        Assert.True(host.Is("kept() === before && resizes.camera.length === cameras"));
    }

    [Fact]
    public void Beside_the_panel_the_map_goes_on_below_it_and_the_camera_knows_the_free_area_only()
    {
        var host = BesideThePanel();

        Assert.Equal("359,1,1000,700,359 0,0,1360,702", host.Text("areaNow()"));
        Assert.Equal("1000,700", host.Text("resizes.camera[resizes.camera.length - 1]"));
        Assert.Equal("1000,700,359", host.Text("resizes.scene[resizes.scene.length - 1]"));

        // The middle of the free area stays in the middle.
        host.Run("var was = middle(); host.zoom(1);").Go(3000);
        Assert.True(host.Is("Math.hypot(middle().x - was.x, middle().y - was.y) < 0.01"));
        host.Run("var m = middle(), to = { x: m.x + 60, y: m.y + 20 }; mini('pointerdown', to); mini('pointerup', to);").Go(3000);
        Assert.True(host.Is("Math.hypot(middle().x - to.x, middle().y - to.y) < 0.01"));
    }

    [Fact]
    public void New_data_keeps_how_far_the_map_goes_on_below_the_panel()
    {
        // Without the reach the scene has marks to 180 px left of the stage.
        var host = BesideThePanel().Run("""
            function mostLeft() { var n = drawing.list.nodes, least = 0; for (var i = 0; i < n.count; i++) least = Math.min(least, n.x[i] * drawing.at.k + drawing.at.x); return least; }
            host.zoom(1); host.zoom(1);
            """).Go(2000).Run("for (var i = 0; i < 5; i++) key('ArrowRight');").Go(2000);
        Assert.True(host.Number("mostLeft()") < -200, host.Text("String(mostLeft())"));

        host.Run("var version = drawing.list.version; server.data = gmThree('g2', 8); host.load();").Go(3000);
        Assert.True(host.Is("last().stepCount === 24 && drawing.list.version > version"));
        Assert.True(host.Number("mostLeft()") < -200, host.Text("String(mostLeft())"));
    }

    [Fact]
    public void Without_a_panel_beside_it_the_map_is_drawn_in_the_stage_only()
    {
        var host = Theatre().Run("host.zoom(1);").Go();
        Assert.Equal("0,0,1000,700,0 0,0,1000,700", host.Text("areaNow()"));

        // Open and closed again.
        host.Run("gmPanelBeside(); gmSized(parts.stage, parts.space);").Go(500).Run("places.panel = [0, 0, 0, 0]; gmStageAt(10, 20, 1358, 700); gmSized(parts.stage);").Go(500);
        Assert.Equal("1,1,1358,700,0 1,1,1359,701", host.Text("areaNow()"));
        Assert.Equal("1358,700,none", host.Text("resizes.scene[resizes.scene.length - 1]"));
    }

    /// <summary>The body scrolls then, and the canvas does not: only what the body shows of the stage gets the map.</summary>
    [Theory]
    [InlineData(0, "0,0,600,300,0 0,0,600,300")]
    [InlineData(120, "0,-120,600,300,0 0,0,600,180")]
    [InlineData(400, "0,-400,600,300,0 0,0,600,0")]
    public void Above_the_panel_the_map_stays_in_what_is_seen_of_the_stage(int gone, string area)
    {
        var host = Theatre().Run("gmPanelBelow(0); gmSized(parts.stage, parts.space);").Go(3000).Run($"var cameras = resizes.camera.length; gmPanelBelow({gone}); parts.stage.parentElement.fire('scroll');").Go(100);

        Assert.Equal(area, host.Text("areaNow()"));
        Assert.Equal(("600,300,none", 0d), (host.Text("resizes.scene[resizes.scene.length - 1]"), host.Number("resizes.camera.length - cameras")));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    /// <summary>A new size clears the canvas, and beside the panel that keeps its size: only the free area is another one.</summary>
    [Fact]
    public void Under_the_hand_on_the_splitter_the_space_keeps_its_size()
    {
        var host = BesideThePanel().Run("""
            var draws = drawing.draws, sizes = drawing.sizes.length, cameras = resizes.camera.length, wrong = 0;
            for (var i = 1; i <= 20; i++) {
                places.panel = [10, 20, 352 + 10 * i, 700];
                gmStageAt(368 + 10 * i, 20, 1000 - 10 * i, 700);
                gmSized(parts.stage);
                gmTurn(16);
                if (drawing.draws - draws !== i || resizes.camera.length - cameras !== i || drawing.area.free !== 359 + 10 * i || drawing.area.width !== 1000 - 10 * i) wrong++;
            }
            """);

        Assert.Equal([0, 0, 1], host.Get<int[]>("[wrong, drawing.sizes.length - sizes, drawing.made]"));
        Assert.Equal("800,700,559", host.Text("resizes.scene[resizes.scene.length - 1]"));
    }

    [Fact]
    public void One_change_of_the_window_is_one_new_size_for_the_camera()
    {
        var host = BesideThePanel().Run("var cameras = resizes.camera.length; gmStageAt(368, 20, 1200, 700); places.body = [9, 19, 1560, 702]; gmSized(parts.stage, parts.space, main);").Go(100);
        Assert.Equal((1d, "1560,702,1"), (host.Number("resizes.camera.length - cameras"), host.Text("sizeNow()")));

        // In a low window the stage keeps its least height, and only the body gets lower.
        host.Run("places.body = [9, 19, 1560, 640]; gmSized(parts.space);").Go(100);
        Assert.Equal((1d, "1560,640,1"), (host.Number("resizes.camera.length - cameras"), host.Text("sizeNow()")));
    }

    [Fact]
    public void On_the_full_page_the_space_is_all_below_the_top_bar_and_beside_the_menu()
    {
        // The browser says that the class is another one; no box has another size.
        var host = BesideThePanel().Run("places.main = [180, 0, 1400, 900]; places.article = [180, 56, 1400, 844]; gmExpand(true); drawing.steps = [];").Go(16);

        Assert.Equal(("page", "180px 56px 1400px 844px"), (host.Text("holderNow()"), host.Text("[pageSpace.style.left, pageSpace.style.top, pageSpace.style.width, pageSpace.style.height].join(' ')")));
        Assert.Equal("place resize draw", host.Text("drawing.steps.join(' ')"));
        Assert.Equal(("1400,844,1", "188,-36,1000,700,188 -171,-37,1189,665"), (host.Text("sizeNow()"), host.Text("areaNow()")));
        // The margin beside the body is no part of the map.
        Assert.Equal("1000,700,359", host.Text("resizes.scene[resizes.scene.length - 1]"));
        Assert.True(host.Is("isTheatre()"));

        host.Run("host.setTheatre(false);").Go(100);
        Assert.Equal(("stage", 0d), (host.Text("holderNow()"), host.Number("pageSpace.children.length")));
        host.Run("host.setTheatre(true);").Go(100);
        Assert.Equal("page", host.Text("holderNow()"));
        host.Run("gmExpand(false);").Go(100);
        Assert.Equal(("view", "1360,702,1", 0d), (host.Text("holderNow()"), host.Text("sizeNow()"), host.Number("pageSpace.children.length")));
        Assert.Equal((1d, 0d), (host.Number("drawing.made"), host.Number("world.frames.size")));
    }

    /// <summary>A file is open over the map. The space is still seen below the panel, so each change of it is one picture, with the camera where it was.</summary>
    [Theory]
    [InlineData("gmExpand(true);", "page", "1400,844,1", 188)]
    [InlineData("places.panel = [0, 0, 0, 0]; gmStageAt(10, 20, 1358, 700); gmSized(parts.stage);", "view", "1360,702,1", 0)]
    [InlineData("gmStageAt(368, 20, 1200, 760); places.body = [9, 19, 1560, 762]; gmSized(parts.stage, parts.space, main);", "view", "1560,762,1", 359)]
    [InlineData("places.body = [9, 19, 1360, 790]; gmSized(parts.space);", "view", "1360,790,1", 359)]
    [InlineData("host.setTheatre(false);", "stage", "1000,700,1", -1)]
    public void The_space_of_a_covered_map_follows_its_size_and_look(string change, string holder, string size, int belowPanel)
    {
        var host = BesideThePanel().Run("places.main = [180, 0, 1400, 900]; places.article = [180, 56, 1400, 844]; host.setCovered(true);").Go(1000)
            .Run($"var draws = drawing.draws, at = JSON.stringify(drawing.at); {change}").Go(1000);

        Assert.Equal((holder, size, belowPanel), (host.Text("holderNow()"), host.Text("sizeNow()"), (int)host.Number("drawing.area ? drawing.area.free : -1")));
        Assert.Equal(belowPanel >= 0, host.Is("isTheatre()"));
        Assert.Equal([1, 0], host.Get<int[]>("[drawing.draws - draws, world.frames.size]"));
        Assert.True(host.Is("JSON.stringify(drawing.at) === at"));

        // What runs below the file draws nothing more.
        host.Run("host.play();").Go(2000);
        Assert.Equal(1, host.Number("drawing.draws - draws"));
    }

    [Fact]
    public void The_theatre_mode_that_is_switched_on_over_a_covered_map_is_there_at_once()
    {
        var host = BesideThePanel().Run("host.setTheatre(false);").Go(500).Run("host.setCovered(true);").Go(500).Run("var draws = drawing.draws; host.setTheatre(true);").Go(500);

        Assert.Equal(("view", "1360,702,1", true), (host.Text("holderNow()"), host.Text("sizeNow()"), host.Is("isTheatre()")));
        Assert.Equal([1, 0], host.Get<int[]>("[drawing.draws - draws, world.frames.size]"));
    }

    /// <summary>After the graphics card was lost the canvas is empty, and the letters can come later.</summary>
    [Fact]
    public void A_covered_map_is_drawn_when_its_renderer_asks_for_it_until_it_is_ready()
    {
        var host = BesideThePanel().Run("host.setCovered(true);").Go(500).Run("var draws = drawing.draws; drawing.unready = 2; drawing.ask();").Go(500);

        Assert.Equal([3, 0], host.Get<int[]>("[drawing.draws - draws, world.frames.size]"));
    }

    /// <summary>In the usual look the canvas is only where the file lies over it.</summary>
    [Fact]
    public void Without_the_theatre_mode_a_covered_map_is_not_drawn_for_a_new_size()
    {
        var host = BesideThePanel().Run("host.setTheatre(false);").Go(500).Run("host.setCovered(true);").Go(500)
            .Run("var draws = drawing.draws; gmStageAt(368, 20, 1200, 760); gmSized(parts.stage, parts.space, main); drawing.ask();").Go(500);
        Assert.Equal(0, host.Number("drawing.draws - draws"));

        host.Run("host.setCovered(false);").Go(500);
        Assert.Equal("1200,760,1", host.Text("sizeNow()"));
    }

    [Fact]
    public void The_offsets_are_those_of_the_real_box_of_the_page_host()
    {
        var host = BesideThePanel().Run("places.lost = [7, -4]; gmExpand(true);").Go(100);

        Assert.Equal("0px 56px", host.Text("[pageSpace.style.left, pageSpace.style.top].join(' ')"));
        Assert.Equal("361,-32,1000,700,361 2,-33,1362,669", host.Text("areaNow()"));
    }

    [Theory]
    [InlineData("gmSized(main);")]
    [InlineData("main.fire('scroll');")]
    public void The_full_page_follows_the_menu_of_the_App_and_the_scroll_of_the_page(string tell)
    {
        var host = BesideThePanel().Run("gmExpand(true);").Go(100).Run("places.main = [60, 0, 1500, 900]; places.article = [60, 40, 1500, 860];" + tell).Go(100);

        Assert.Equal(("60px 40px", "1500,860,1"), (host.Text("[pageSpace.style.left, pageSpace.style.top].join(' ')"), host.Text("sizeNow()")));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void The_full_page_can_be_the_first_picture()
    {
        var host = new HostScripts().Run(TheatreHelpers + "gmExpand(true);").Open();
        Assert.Equal(("page", true, 0d), (host.Text("holderNow()"), host.Is("isTheatre()"), host.Number("drawing.places")));
    }

    [Theory]
    [InlineData("root.up = page;")]
    [InlineData("missing = ['pageSpace'];")]
    public void Without_a_page_host_or_without_the_page_around_it_the_view_has_the_space(string without)
    {
        var host = new HostScripts().Run(TheatreHelpers + without + "gmExpand(true);").Open();

        Assert.Equal(("view", true, 0d), (host.Text("holderNow()"), host.Is("isTheatre()"), host.Number("Object.keys(pageSpace.style).length")));
        Assert.Empty(host.Get<string[]>("world.warnings"));
    }

    [Fact]
    public void A_page_without_the_new_elements_has_the_usual_look()
    {
        var host = new HostScripts().Run(TheatreHelpers + "missing = ['space', 'pageSpace', 'panel', 'handle']; root.up = page;").Open().Go(3000).Run("host.setTheatre(false);").Go().Run("host.setTheatre(true); gmExpand(true); window.fire('blur');").Go();

        Assert.True(host.Is("last().phase === 'open' && last().isTheatreOn && last().rendererError === null"));
        Assert.Equal(("stage", false, "null", false), (host.Text("holderNow()"), host.Is("isTheatre()"), host.Text("String(drawing.area)"), host.Is("drawing.look")));
        Assert.Empty(host.Get<string[]>("world.warnings"));
        host.Run("host.dispose();");
        Assert.Equal([0, 0], host.Get<int[]>("[world.listeners, world.observers]"));
    }

    /// <summary>Blazor makes a new section for a new map, and the page host stays. The next one can draw before the one before it has ended.</summary>
    [Fact]
    public void The_next_map_keeps_its_canvas_in_the_page_host_when_the_one_before_ends()
    {
        var host = new HostScripts().Run(TheatreHelpers + "gmExpand(true);").Open().Run("var first = host, canvas = pageSpace.children[0]; gmMount(1, 'another visit');").Go(1000);
        Assert.Equal((2d, true), (host.Number("pageSpace.children.length"), host.Is("pageSpace.children[0] === canvas")));

        host.Run("canvas = pageSpace.children[1]; var style = JSON.stringify(pageSpace.style); first.dispose();").Go(200);
        Assert.Equal((1d, true), (host.Number("pageSpace.children.length"), host.Is("pageSpace.children[0] === canvas && JSON.stringify(pageSpace.style) === style")));
    }

    [Theory]
    [InlineData("drawing.fails = true; host.fit();", "The GPU is gone.")]
    [InlineData("drawing.placeFails = true; gmExpand(true);", "It cannot be moved.")]
    public void A_map_that_fails_gives_the_page_its_usual_look_until_it_draws_again(string fail, string error)
    {
        var host = Theatre();
        Assert.True(host.Is("isTheatre()"));

        host.Run(fail).Go(100);
        Assert.Equal((error, false), (host.Text("last().rendererError"), host.Is("isTheatre()")));
        Assert.Equal([0, 0, 0], host.Get<int[]>("[parts.canvas.children.length, parts.space.children.length, pageSpace.children.length]"));

        host.Run("drawing.fails = drawing.placeFails = false; host.tryAgain();").Go(100);
        Assert.Equal((true, 2d), (host.Is("isTheatre()"), host.Number("drawing.made")));
    }

    /// <summary>
    /// The page hides the map and gives the class of the full page away in one step, and shows it again the same way. The host hears of both only a few pictures later (`hides` and
    /// `returns`, then `setShown`). Nothing of a map that is hidden has a size.
    /// </summary>
    private const string Hiding = """
        var was = null;
        function hides() {
            was = { places: places, width: parts.stage.clientWidth, height: parts.stage.clientHeight, isFull: root.classList.contains('branch-activity--expanded') };
            places = Object.assign({}, places, { stage: [0, 0], body: [0, 0, 0, 0], panel: [0, 0, 0, 0] });
            parts.stage.clientWidth = parts.stage.clientHeight = 0;
            if (was.isFull) gmExpand(false);
            gmSized(parts.stage, parts.space);
        }
        function returns() { places = was.places; parts.stage.clientWidth = was.width; parts.stage.clientHeight = was.height; if (was.isFull) gmExpand(true); gmSized(parts.stage, parts.space); }
        function lookNow() { return [isTheatre(), holderNow(), sizeNow(), areaNow()].join(' '); }
        """;

    /// <summary>The review and Changes are shown in place of the map. After it the page draws the map before the host can.</summary>
    [Theory]
    [InlineData(false, "view")]
    [InlineData(true, "page")]
    public void A_map_that_is_shown_again_has_its_last_look_and_picture_at_once(bool isFull, string holder)
    {
        var host = BesideThePanel().Run(Hiding + (isFull ? "gmExpand(true);" : "")).Go(500).Run("var look = lookNow(), moves = drawing.places, sizes = drawing.sizes.length;");
        Assert.Equal((true, holder), (host.Is("isTheatre()"), host.Text("holderNow()")));

        // The map still draws until the host hears that it is hidden: nothing of it may go to another place then.
        host.Run("hides(); host.zoom(1);").Go(48).Run("host.setShown(false);").Go(500);
        Assert.True(host.Is("lookNow() === look && drawing.places === moves && drawing.sizes.length === sizes"), host.Text("lookNow()"));

        host.Run("returns();").Go(48);
        Assert.True(host.Is("lookNow() === look && drawing.places === moves"), host.Text("lookNow()"));
        host.Run("var draws = drawing.draws; host.setShown(true);").Go(48);
        Assert.True(host.Is("lookNow() === look && drawing.places === moves && drawing.draws > draws"), host.Text("lookNow()"));
    }

    [Fact]
    public void Another_window_over_the_browser_leaves_the_look()
    {
        Assert.True(Theatre().Run("page.hidden = true; page.fire('visibilitychange');").Go(500).Is("isTheatre()"));
    }

    [Fact]
    public void What_the_map_missed_while_it_was_hidden_comes_with_one_picture()
    {
        // The mode was switched in the moment before. The picture is the old one, and so is the page.
        var host = BesideThePanel().Run(Hiding + "host.setTheatre(false); hides();").Go(48).Run("host.setShown(false);").Go(500).Run("returns();");
        Assert.True(host.Is("isTheatre() && holderNow() === 'view'"));
        host.Run("host.setShown(true);").Go(16);
        Assert.Equal((false, "stage", "1000,700,1", "null"), (host.Is("isTheatre()"), host.Text("holderNow()"), host.Text("sizeNow()"), host.Text("String(drawing.area)")));

        // The window has another size now.
        host = BesideThePanel().Run(Hiding + "hides(); host.setShown(false);").Go(500).Run("returns(); places.body = [9, 19, 1160, 662]; gmSized(parts.space); host.setShown(true);").Go(16);
        Assert.Equal((true, "1160,662,1"), (host.Is("isTheatre()"), host.Text("sizeNow()")));
    }

    [Fact]
    public void A_map_that_fails_or_ends_while_it_is_hidden_loses_the_look()
    {
        // The browser took the graphics and did not give them back: the renderer asks for a picture and says it there.
        var host = Theatre().Run(Hiding + "hides(); host.setShown(false); drawing.fails = true; drawing.ask();").Go(500).Run("returns(); host.setShown(true);").Go(16);
        Assert.Equal(("The GPU is gone.", false), (host.Text("last().rendererError"), host.Is("isTheatre()")));

        host = Theatre().Run(Hiding + "hides(); host.setShown(false); host.dispose();");
        Assert.Equal([0, 0, 0], host.Get<int[]>("[Object.keys(root.attributes).length, parts.space.children.length, drawing.made - drawing.ended]"));
    }

    /// <summary>The browser would stretch a picture whose box is not as large as its pixels. The holder cuts what is too much; too little would show the page behind it.</summary>
    [Fact]
    public void The_canvas_has_whole_pixels_and_covers_all_of_a_space_that_has_not()
    {
        var host = Theatre().Run("gmPanelBeside(); places.body = [9, 19, 1378.40625, 724.125]; gmSized(parts.stage, parts.space);").Go(1000);
        Assert.Equal(("view", "1379,725,1"), (host.Text("holderNow()"), host.Text("sizeNow()")));

        host.Run("places.main = [0.25, 0, 1500.5, 900.75]; places.article = [0.25, 56.25, 1500.5, 844.5]; gmExpand(true);").Go(100);
        Assert.Equal(("page", "1501,845,1"), (host.Text("holderNow()"), host.Text("sizeNow()")));
        Assert.Equal("0.25px 56.25px 1500.5px 844.5px", host.Text("[pageSpace.style.left, pageSpace.style.top, pageSpace.style.width, pageSpace.style.height].join(' ')"));
        // The offsets are those of the boxes as they are.
        Assert.Equal((367.75, -36.25), (host.Number("drawing.area.x"), host.Number("drawing.area.y")));
    }

    [Fact]
    public void The_end_of_the_map_takes_the_marks_away()
    {
        var host = Theatre().Run("parts.panel.fire('touchstart', { target: parts.panel });");
        Assert.True(host.Is("isTheatre() && isUsed()"));
        host.Run("host.dispose();");
        Assert.Equal([0, 0, 0, 0], host.Get<int[]>("[Object.keys(root.attributes).length, world.timers.size, world.listeners, world.observers]"));
    }

    [Fact]
    public void With_less_detail_only_the_stars_go()
    {
        var host = AfterALoad().Run(TheatreHelpers + "gmPanelBeside(); gmSized(parts.stage, parts.space); play(0.2, 60, [1]);");

        Assert.True(host.Is("less && isTheatre() && drawing.stars === null && drawing.look === true"));
        Assert.Equal("359,1,1000,700,359 0,0,1360,702", host.Text("areaNow()"));
    }

    [Fact]
    public void With_reduced_motion_the_stars_of_the_whole_space_stand_still()
    {
        var host = new HostScripts().Run("motion.matches = true;" + TheatreHelpers).Open().Go(3000).Run("gmPanelBeside(); gmSized(parts.stage, parts.space);").Go(500)
            .Run("var before = placeOfStars(); host.zoom(1); host.zoom(1);").Go(500);
        Assert.True(host.Is("isTheatre() && placeOfStars() === before && drawing.stars.glow === 0.6"));
    }

    [Fact]
    public void The_stars_have_the_size_of_the_space_and_the_middle_of_the_free_area()
    {
        var host = BesideThePanel().Run("var asked = null, step = window.grayMoonActivity.sky.step; window.grayMoonActivity.sky.step = function (sky, t, width, height, now, isStill, spaceWidth, spaceHeight) { asked = [width, height, spaceWidth, spaceHeight].join(); return step.apply(this, arguments); }; host.zoom(1);").Go(500);

        Assert.Equal("1000,700,1360,702", host.Text("asked"));
        Assert.Equal(1360 * 1.05, host.Number("drawing.stars.tile"), 6);
    }

    /// <summary>The light of the map gets less from 15 px below the panel on, in 48 px: 33 of them are in the free area.</summary>
    [Fact]
    public void The_name_of_what_is_selected_goes_around_the_soft_edge_beside_the_panel()
    {
        var host = BesideThePanel().Run("host.select(1, 'src/api.cs');").Go(3000);
        Assert.Equal("0,0,33,700", host.Text("covered"));

        host.Run("host.setTheatre(false);").Go(500);
        Assert.Equal("", host.Text("covered"));
        host.Run("host.setTheatre(true);").Go(500);
        Assert.Equal("0,0,33,700", host.Text("covered"));
        host.Run("places.panel = [0, 0, 0, 0]; gmStageAt(10, 20, 1358, 700); gmSized(parts.stage);").Go(500);
        Assert.Equal("", host.Text("covered"));
    }

    // Now: the stop after the newest commit.

    private const string Stop = "[last().playback.state, last().moment ? last().moment.sha : '-', last().stop.arrived ? 'Now' : 'Commit', last().playback.live ? 'on' : 'off'].join(' ')";

    /// <summary>Enter opens the selected file and nothing else. At Now it is that of the page's own list, and one step back that of the newest commit.</summary>
    [Fact]
    public void Enter_opens_the_selected_file_at_now_and_at_a_commit_and_leaves_the_stop()
    {
        var host = Rested();
        Assert.Equal("Live lib5 Now on", host.Text(Stop));
        host.Run("key('Enter');").Go();
        Assert.Equal(0, host.Number("named('OnOpen').length")); // no file is selected
        host.Run("host.select(1, 'src/api.cs');").Go(3000).Run("key('Enter');").Go();
        Assert.Equal("1 src/api.cs Live lib5 Now on", host.Text($"named('OnOpen').length + ' ' + named('OnOpen')[0].path + ' ' + {Stop}"));
        host.Run("key('[');").Go();
        Assert.Equal("Paused lib5 Commit on", host.Text(Stop));
        host.Run("key('Enter');").Go();
        Assert.Equal("2 src/api.cs Paused lib5 Commit on", host.Text($"named('OnOpen').length + ' ' + named('OnOpen')[1].path + ' ' + {Stop}"));
        Assert.Equal("Live lib5 Now on", host.Run("key(']');").Go().Text(Stop));
    }

    /// <summary>What leads away from Now does not switch Live off: the next End is as before.</summary>
    [Theory]
    [InlineData("host.goTo(2, 'web3');")]
    [InlineData("host.first();")]
    [InlineData("host.goTo(3, 'lib5');")]
    [InlineData("host.previous();")]
    [InlineData("host.stepFile(-1);")]
    [InlineData("timelineCalls.begin(); timelineCalls.preview(18); timelineCalls.commit();")]
    public void To_leave_now_keeps_the_choice_for_live(string act)
    {
        foreach (var (choice, state, live) in new[] { ("", "Live", "on"), ("host.pause();", "Paused", "off") })
        {
            var host = Rested().Run(choice).Go().Run(act).Go(3000);
            Assert.Matches($"^Paused \\S+ Commit {live}$", host.Text(Stop));
            Assert.False(host.Is("last().isNow"));
            Assert.Equal($"{state} lib5 Now {live}", host.Run("host.last();").Go(6000).Text(Stop));
        }
    }

    /// <summary>The icon of a row opens that file, and the map stays at Now.</summary>
    [Fact]
    public void The_icon_of_a_file_opens_it_at_now()
    {
        var host = Rested().Run("host.openFile(1, 'src/api.cs');").Go();
        Assert.Equal("1 src/api.cs src/api.cs Live lib5 Now on", host.Text($"named('OnOpen').length + ' ' + named('OnOpen')[0].path + ' ' + last().selection.path + ' ' + {Stop}"));
    }

    /// <summary>On the way to Now the panel has the list already. The map shows the files when it arrived.</summary>
    [Fact]
    public void On_the_way_to_now_the_panel_lists_the_uncommitted_files_and_the_map_shows_them_when_it_arrived()
    {
        const string shown = "[last().hasUncommitted, last().stop.arrived, last().isNow].join(' ')";
        var host = Rested().Run("host.setPending([{ repositoryId: 1, count: 4 }]);").Go(1000);
        Assert.Equal("true true true", host.Text(shown));
        host.Run("server.data = gmThree('g2', 9); host.load();").Go(1500);
        Assert.Equal("Live false", host.Text("last().playback.state + ' ' + last().playback.atEnd"));
        Assert.Equal("false false true", host.Text(shown));
        host.Go(60_000);
        Assert.Equal("true true true", host.Text(shown));
        Assert.Equal("false false false", host.Run("host.previous();").Go(1000).Text(shown));
        // A replay is not on the way to Now.
        Assert.Equal("false false false", host.Run("host.replay();").Go(1000).Text(shown));
    }

    [Theory]
    [InlineData("", "Live lib5 Now on")]
    [InlineData("host.pause();", "Paused lib5 Now off")]
    [InlineData("host.previous();", "Paused lib5 Commit on")]
    [InlineData("host.pause(); host.goTo(1, 'api2');", "Paused api2 Commit off")]
    public void The_end_of_a_search_is_the_stop_from_before_it(string before, string expected)
    {
        foreach (var during in new[] { "host.stepResult(1);", "host.goLive();", "host.stepResult(1); host.last(); host.pause();" })
        {
            var host = Rested().Run(before).Go(3000);
            Assert.Equal(expected, host.Text(Stop));
            host.Run("host.search('web3');").Go().Run(during).Go(3000).Run("host.search('');").Go(6000);
            Assert.Equal(expected, host.Text(Stop));
        }
    }

    /// <summary>The commit of the stop was rewritten meanwhile, so the end of the search is Now, as after a reload. Live is as it was before, and the map does what it says.</summary>
    [Theory]
    [InlineData("", "host.last(); key(' ');", "Live lib5 Now on")]
    [InlineData("host.pause();", "host.goLive();", "Paused lib5 Now off")]
    [InlineData("", "host.stepResult(1); key(' '); key(' ');", "Live lib5 Now on")]
    public void The_end_of_a_search_whose_stop_is_gone_is_now(string before, string during, string expected)
    {
        var host = Rested().Run(before + " host.goTo(1, 'api2');").Go(3000).Run("host.search('web3');").Go().Run(during).Go(3000)
            .Run("server.data = JSON.parse(JSON.stringify(gmThree('g2', 6)).replaceAll('api2', 'other')); host.load();").Go(3000).Run("host.search('');").Go(6000);
        Assert.Equal(expected, host.Text(Stop));
        Assert.True(host.Is("last().isNow"));
    }

    /// <summary>End and the end of a search go to Now at once, also with commits that nobody saw. L plays them.</summary>
    [Theory]
    [InlineData("host.previous();", "host.last();", true)]
    [InlineData("host.previous();", "key('End');", true)]
    [InlineData("host.search('web3'); host.goTo(1, 'api2');", "host.search('');", true)]
    [InlineData("host.previous();", "host.goLive();", false)]
    public void What_goes_to_now_plays_nothing(string before, string act, bool isThere)
    {
        var host = Rested().Run(before).Go(3000).Run("server.data = gmThree('g2', 9); host.load();").Go(3000).Run(act).Go(50);
        Assert.Equal($"Live 27 {(isThere ? "true" : "false")}", host.Text("[last().playback.state, last().stepCount, last().playback.atEnd].join(' ')"));
    }

    /// <summary>The author, the area and the dependencies of the newest commit, and its row in the list of commits.</summary>
    private const string Marks = """
        (function () {
            var n = drawing.list.nodes, active = 0, c = drawing.list.curves, strong = 0;
            for (var i = 0; i < n.count; i++) if (/-active$/.test(S.NODE_STYLES[n.style[i]])) active++;
            for (i = 0; i < c.count; i++) if (S.EDGE_STYLES[c.style[i]] === 'dependency-shown') strong++;
            return [parts.author.textContent, active > 0, strong > 0, host.commits(0, 100).rows.filter(function (r) { return r.isCurrent; }).map(function (r) { return r.sha; }).join()].join('|');
        })()
        """;

    /// <summary>Now is no commit: nothing on the map or in the lists says that the newest one is shown. At the commit, in a replay and on the way to Now it is.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("host.pause();")]
    public void At_now_nothing_has_a_mark_of_the_newest_commit(string live)
    {
        var host = Rested().Run(live).Go(1000);
        Assert.Equal("|false|false|", host.Text(Marks));
        var version = host.Text("last().outlineVersion");
        host.Run("host.previous();").Go(3000);
        Assert.Matches("^Git author: \\w+\\|true\\|(true|false)\\|lib5$", host.Text(Marks));
        Assert.NotEqual(version, host.Text("last().outlineVersion")); // the page reads the rows again
        host.Run("host.next();").Go(3000);
        Assert.Equal("|false|false|", host.Text(Marks));

        host.Run("timelineCalls.begin(); timelineCalls.preview(18);").Go(300);
        Assert.StartsWith("Git author: ", host.Text(Marks), StringComparison.Ordinal);
        host.Run("timelineCalls.preview(19);").Go(300);
        Assert.StartsWith("|false", host.Text(Marks), StringComparison.Ordinal);
        host.Run("timelineCalls.cancel();").Go(300).Run("host.replay();").Go(2000);
        Assert.Matches("^Git author: \\w+\\|true", host.Text(Marks));
    }

    [Fact]
    public void On_the_way_to_now_the_commit_that_is_played_has_its_marks()
    {
        var host = Rested().Run("server.data = gmThree('g2', 9); host.load();").Go(1200);
        Assert.Equal("Live false", host.Text("last().playback.state + ' ' + last().playback.atEnd"));
        Assert.Matches("^Git author: \\w+\\|true", host.Text(Marks));
        host.Go(12_000);
        Assert.Equal("|false|false|", host.Text(Marks));
    }

    /// <summary>The position is the same, and the outline shows the commit all the same.</summary>
    [Fact]
    public void From_now_to_the_newest_commit_the_outline_goes_to_the_commit()
    {
        var host = Rested().Run("gmList('files', 30); host.outlineShown();").Go(3000).Run("host.select(1, 'src/api.cs'); host.setFollowing(true);").Go(3000).Run("var number = last().outlineFollow.number; host.previous();").Go(3000);
        Assert.Equal("true lib.cs", host.Text("(last().outlineFollow.number > number) + ' ' + gmGoal()"));
    }

    /// <summary>Without commits Space switches Live, which is the only choice there is.</summary>
    [Fact]
    public void Space_switches_live_on_a_branch_without_commits()
    {
        var host = new HostScripts("gmData('g1', [{ id: 1, name: 'api', commits: [] }])").Open();
        const string live = "last().playback.state + ' ' + last().playback.live + ' ' + last().stop.arrived";
        Assert.Equal("Idle true true", host.Text(live));
        Assert.Equal("Idle false true", host.Run("key(' ');").Go().Text(live));
        Assert.Equal("Idle true true", host.Run("key(' ');").Go().Text(live));
    }

    [Fact]
    public void Now_with_live_off_is_there_again_after_a_reload()
    {
        var host = Rested().Run("host.pause();").Go(3000).Run("host.dispose(); server.data = gmThree('g2', 7);").Open(3000);
        Assert.Equal("Paused lib6 Now off", host.Text(Stop));
        Assert.Equal("3 null", host.Text("shown[shown.length - 1][1] + ' ' + last().notice"));
    }
}
