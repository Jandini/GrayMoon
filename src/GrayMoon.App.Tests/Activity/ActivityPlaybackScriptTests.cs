namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// Which step is shown when (<c>activity-playback.js</c>). Every time is one of the test: nothing here waits. Where the times of a test depend on the pace, it plays at 2x,
/// where a commit has about 0.6 s.
/// </summary>
public sealed class ActivityPlaybackScriptTests
{
    private static ActivityScripts Playing(string data, string how = "{ firstVisit: true }", string options = "{}") =>
        PlaybackScripts.Create().Run($"var model = {data}, p = P.create(Object.assign({{ speed: 2 }}, {options})); P.open(p, model, {how});");

    // The schedule.

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void Every_step_is_shown_once_and_in_order_at_every_speed(double speed)
    {
        // Three groups, days without a commit, equal times, and a commit that is drawn as an aggregate.
        var scripts = Playing("""
            gmLoaded([gmStory([{ at: 0 }, { at: 0 }, { at: 60 }, { at: 90000, files: 300 }, { at: 90000 }, { at: 90060 }, { at: 9000000 }, { at: 9000001 }])], [0, 0, 0, 1, 1, 1, 2, 2])
            """).Run(FormattableString.Invariant($"P.setSpeed(p, {speed}); var run = gmPlay(p, 5000, 16, 60000);"));

        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], scripts.Get<int[]>("run.steps"));
        Assert.Equal("Live 8", scripts.Text("gmState(p)"));
        Assert.Equal(1, scripts.Number("run.settled"));
        Assert.False(scripts.Is("P.isRunning(p)"));
    }

    [Fact]
    public void The_schedule_follows_its_written_rules()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var model = gmLoaded([gmStory([
                { at: 0, files: ['M a'] }, { at: 60, files: ['M a'] }, { at: 660, files: ['M a'] }, { at: 660 + 1200, files: ['M a', 'A b'] },
                { at: 100000000, files: ['M a', 'M b', 'D b'] }, { at: 100000001, files: gmRange(0, 3000).map(function (i) { return 'A n/' + i; }) }])], [0, 0, 1, 2, 3, 4]);
            var s = P.createSchedule(model, false);
            function look(significance) { return 840 + 340 * Math.log2(1 + significance); }
            var looks = [look(1), look(1) * 0.55, look(1), look(4), look(5), 4400], quiet = [1200, 0, 320, 640, 1800, 0], worst = 0, at = 0;
            for (var i = 0; i < 6; i++) { at += quiet[i]; worst = Math.max(worst, Math.abs(s.start[i] - at)); at += looks[i]; worst = Math.max(worst, Math.abs(s.end[i] - at)); }
            """);

        Assert.InRange(scripts.Number("worst"), 0, 0.001);
        Assert.Equal(1, scripts.Number("s.pace"));
    }

    [Fact]
    public void A_long_history_runs_faster_but_never_too_fast_to_see()
    {
        var scripts = PlaybackScripts.Create().Run("""
            function pace(n) { var model = gmLoaded([gmStory(gmEven(n))]), s = P.createSchedule(model, false), least = Infinity;
                for (var i = 0; i < n; i++) least = Math.min(least, s.end[i] - s.start[i]); return [s.pace, least]; }
            """);

        Assert.Equal(1, scripts.Get<double[]>("pace(200)")[0]);
        Assert.Equal(0.5, scripts.Get<double[]>("pace(400)")[0]);
        Assert.Equal(0.3, scripts.Get<double[]>("pace(900)")[0]);
        Assert.InRange(scripts.Get<double[]>("pace(900)")[1], 200, 1000);
    }

    [Fact]
    public void The_same_input_gives_the_same_run_and_the_frame_rate_moves_no_step()
    {
        var scripts = PlaybackScripts.Create().Run("""
            function run(frame) { var p = P.create({ speed: 2 }); P.open(p, gmLoaded([gmStory(gmEven(30))]), { firstVisit: true }); return gmPlay(p, 0, frame, 100000); }
            var a = run(10), b = run(10), slow = run(50), worst = 0;
            a.log.forEach(function (l, i) { worst = Math.max(worst, Math.abs(l[0] - slow.log[i][0])); });
            """);

        Assert.True(scripts.Is("JSON.stringify(a) === JSON.stringify(b)"));
        Assert.Equal(30, scripts.Number("slow.log.length"));
        Assert.InRange(scripts.Number("worst"), 0, 50);
    }

    [Fact]
    public void A_frame_that_comes_late_does_not_jump_ahead()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(50))])").Run("P.advance(p, 0); P.advance(p, 100); var late = P.advance(p, 3600000);");

        Assert.Equal(0, scripts.Number("late.position"));
        Assert.Equal(700, scripts.Number("p.clock")); // 350 ms at 2x
    }

    /// <summary>
    /// The start and the end of every step before the four speeds became one step slower (CTL-2). In the time of the story each is twice as late now, so 2x plays to the frame as 1x did.
    /// First every rule of the schedule once: a flow, two pauses, the longest pause and the longest look. Then the first, second, middle and last commit of 400 that are twenty minutes
    /// apart, at half the time.
    /// </summary>
    [Theory]
    [InlineData("every", false, new[] { 600, 1190, 1190, 1514.5, 1674.5, 2264.5, 2584.5, 3399.227776, 4299.227776, 5158.671401, 5158.671401, 7358.671401 })]
    [InlineData("every", true, new[] { 600, 1400, 1400, 2200, 2360, 3160, 3480, 4294.727776, 5194.727776, 6054.171401, 6054.171401, 8254.171401 })]
    [InlineData("long", false, new[] { 600, 980, 1140, 1435, 91230, 91525, 182230, 182525d })]
    [InlineData("long", true, new[] { 600, 1400, 1560, 2360, 191640, 192440, 383640, 384440d })]
    public void Every_start_and_every_end_is_twice_what_it_was(string story, bool stepByStep, double[] before)
    {
        var scripts = PlaybackScripts.Create().Run($$"""
            var every = [[gmStory([
                { at: 0, files: ['M a'] }, { at: 60, files: ['M a'] }, { at: 660, files: ['M a'] }, { at: 1860, files: ['M a', 'A b'] },
                { at: 100000000, files: ['M a', 'M b', 'D b'] }, { at: 100000001, files: gmRange(0, 3000).map(function (i) { return 'A n/' + i; }) }])], [0, 0, 1, 2, 3, 4]];
            var long = [[gmStory(gmRange(0, 400).map(function (i) { return { at: i * 1200 }; }))]], shown = { every: [0, 1, 2, 3, 4, 5], long: [0, 1, 199, 399] }.{{story}};
            var s = P.createSchedule(gmLoaded.apply(null, {{story}}), {{(stepByStep ? "true" : "false")}}), now = [];
            shown.forEach(function (i) { now.push(s.start[i], s.end[i]); });
            """);

        Assert.All(scripts.Get<double[]>("now").Zip(before, (now, was) => (now, was)), t => Assert.Equal(2 * t.was, t.now, 5));
        Assert.Equal(before.Length, scripts.Number("now.length"));
    }

    /// <summary>When each commit came at half the speed number before, to the millisecond, and when the last one had its time: the way to new commits, and the story of a new map.</summary>
    [Theory]
    [InlineData("gmEven(6)", "{ position: 3, live: true }", 1, new[] { 1180, 2360, 3540 }, 4720)]
    [InlineData("gmEven(6)", "{ position: 3, live: true }", 2, new[] { 590, 1180, 1770 }, 2360)]
    [InlineData("gmEven(6)", "{ position: 3, live: true }", 4, new[] { 295, 590, 885 }, 1180)]
    [InlineData("gmEven(6)", "{ position: 3, live: true }", 8, new[] { 148, 295, 443 }, 590)]
    [InlineData("gmEven(4)", "{ firstVisit: true }", 1, new[] { 1200, 2720, 3900, 5080 }, 6260)]
    [InlineData("gmEven(4)", "{ firstVisit: true }", 2, new[] { 600, 1360, 1950, 2540 }, 3130)]
    [InlineData("gmEven(4)", "{ firstVisit: true }", 4, new[] { 300, 680, 975, 1270 }, 1565)]
    [InlineData("gmEven(4)", "{ firstVisit: true }", 8, new[] { 150, 340, 488, 635 }, 783)]
    public void The_way_to_new_commits_and_the_first_story_have_the_pace_of_the_speed(string commits, string how, int speed, int[] times, int end)
    {
        var scripts = PlaybackScripts.Create().Run($"var p = P.create({{ speed: {speed} }}); P.open(p, gmLoaded([gmStory({commits})]), {how}); var run = gmPlay(p, 0, 1, 60000);");

        Assert.Equal(times, scripts.Get<int[]>("run.log.map(function (l) { return l[0]; })"));
        Assert.Equal(end, scripts.Number("run.end"));
    }

    // Commands.

    [Fact]
    public void Every_step_can_be_reached_singly_also_in_a_group()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(12))], gmRange(0, 12).map(function () { return 0; }))", "{ position: 0 }").Run("""
            var there = [], back = [], shown = []; P.advance(p, 0);
            for (var i = 0; i < 12; i++) { P.next(p); var r = P.advance(p, i); there.push(gmState(p)); shown = shown.concat(r.steps); }
            for (i = 0; i < 12; i++) { P.previous(p); P.advance(p, i); back.push(gmState(p)); }
            P.previous(p);
            """);

        Assert.Equal(Enumerable.Range(1, 12).Select(i => $"Paused {i}"), scripts.Get<string[]>("there"));
        Assert.Equal(Enumerable.Range(0, 12), scripts.Get<int[]>("shown"));
        Assert.Equal(Enumerable.Range(0, 12).Reverse().Select(i => $"Paused {i}"), scripts.Get<string[]>("back"));
        Assert.Equal("Paused 0", scripts.Text("gmState(p)"));
    }

    [Fact]
    public void Pause_stops_and_play_goes_on_from_there()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])").Run("""
            var first = gmPlay(p, 0, 16, 5000); P.pause(p);
            var at = p.position, clock = p.clock, idle = P.advance(p, 900000), running = P.isRunning(p);
            P.play(p); P.advance(p, 1000000); var same = p.clock === clock; var rest = gmPlay(p, 1000000, 16, 60000);
            """);

        Assert.InRange(scripts.Number("at"), 3, 15);
        Assert.False(scripts.Is("idle.changed || running"));
        Assert.True(scripts.Is("same"));
        Assert.Equal(Enumerable.Range(0, 20), scripts.Get<int[]>("first.steps.concat(rest.steps)"));
    }

    [Fact]
    public void A_seek_while_playing_goes_on_playing_and_another_one_stays()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])").Run("P.advance(p, 0); P.seek(p, 15); var r = P.advance(p, 16);");

        Assert.Equal("Playing 15", scripts.Text("gmState(p)"));
        Assert.True(scripts.Is("r.changed && r.steps.length === 0")); // a jump is not an animation
        Assert.Equal([15, 16, 17, 18, 19], scripts.Get<int[]>("gmPlay(p, 32, 16, 60000).steps"));
        Assert.Equal("Paused 4", scripts.Text("(P.seek(p, 4), gmState(p))"));
        Assert.Equal("Paused 20", scripts.Text("(P.seek(p, 999), gmState(p))")); // the newest commit, and not Now
        Assert.Equal("Paused 0", scripts.Text("(P.seek(p, -5), gmState(p))"));
        Assert.Equal("Paused 0", scripts.Text("(P.seek(p, NaN), P.seek(p, undefined), gmState(p))"));
    }

    [Fact]
    public void Replay_begins_at_the_start_and_an_unknown_speed_is_refused()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(5))])", "{}").Run("P.advance(p, 0);");

        Assert.Equal("Live 5", scripts.Text("gmState(p)"));
        Assert.Equal("Playing 0", scripts.Text("(P.replay(p), gmState(p))"));
        Assert.Equal([0, 1, 2, 3, 4], scripts.Get<int[]>("gmPlay(p, 0, 16, 60000).steps"));
        Assert.False(scripts.Is("P.setSpeed(p, 1000) || P.setSpeed(p, 0) || P.setSpeed(p, NaN)"));
        Assert.Equal(2, scripts.Number("p.speed"));
        Assert.Equal(1, scripts.Number("P.create({}).speed")); // where nobody chose one
    }

    // Dragging.

    /// <summary>Everything of a playback that a drag may not change, as text.</summary>
    private const string Snapshot = """
        function gmAll(p) { return JSON.stringify([p.state, p.position, p.clock, p.rested, p.shot, p.speed, Array.from(p.unseen), P.status(p), P.isRunning(p)]); }
        """;

    [Fact]
    public void Dragging_shows_every_position_and_time_stands_still()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])").Run("""
            P.advance(p, 0); P.seek(p, 5); P.advance(p, 1); P.beginSeek(p);
            var shown = [9, 20, 3].map(function (n) { P.preview(p, n); var r = P.advance(p, 100); return r.position + ' ' + r.steps.length + ' ' + p.state + ' ' + P.status(p).isPlaying; }), running = P.isRunning(p);
            P.endSeek(p); var after = gmState(p);
            P.pause(p); P.beginSeek(p); P.preview(p, 12); P.endSeek(p); var paused = gmState(p);
            P.goLive(p); P.beginSeek(p); P.preview(p, 12); P.endSeek(p); var fromLive = gmState(p);
            P.beginSeek(p); P.preview(p, 20); P.endSeek(p); var newest = gmState(p);
            P.beginSeek(p); P.preview(p, 21); P.endSeek(p);
            """);

        Assert.Equal("Paused 20", scripts.Text("newest"));
        Assert.Equal(["9 0 Playing true", "20 0 Playing true", "3 0 Playing true"], scripts.Get<string[]>("shown"));
        Assert.False(scripts.Is("running"));
        Assert.Equal("Playing 3", scripts.Text("after"));
        Assert.Equal("Paused 12", scripts.Text("paused"));
        Assert.Equal("Paused 12", scripts.Text("fromLive"));
        Assert.Equal("Live 20", scripts.Text("gmState(p)"));
    }

    [Theory]
    [InlineData("P.open(p, model, {}); gmPlay(p, 0, 16, 60000);")] // at rest at the end
    [InlineData("P.open(p, model, {}); P.advance(p, 0); P.advance(p, 100);")] // the end, before the last step had its time
    [InlineData("P.open(p, model, { firstVisit: true }); gmPlay(p, 0, 16, 5000);")] // playing, in the middle of a step
    [InlineData("P.open(p, model, { position: 6, live: true }); gmPlay(p, 0, 16, 1500);")] // on the way to the end
    [InlineData("P.open(p, model, { position: 6, unseen: [8, 9] }); P.advance(p, 0);")] // paused
    [InlineData("P.open(p, model, {}); gmPlay(p, 0, 16, 60000); P.pause(p);")] // paused at the end
    public void A_cancelled_drag_leaves_no_trace(string before)
    {
        // The same playback with and without the drag. The camera is taken back only when it was taken away.
        var scripts = PlaybackScripts.Create().Run(Snapshot).Run($$"""
            function run(drag) {
                var model = gmLoaded([gmStory(gmEven(20))]), p = P.create({ speed: 2 }); {{before}}
                var was = gmAll(p), log = [];
                if (drag) { P.beginSeek(p); drag.forEach(function (n) { P.preview(p, n); log.push(P.advance(p, 500000)); }); P.cancelSeek(p); } else p.last = null; // time stands still in a drag
                var same = gmAll(p) === was, r = P.advance(p, 500001);
                return { same: same, first: r, away: log.some(function (l) { return l.focus !== null; }), rest: gmPlay(p, 500001, 16, 60000) };
            }
            var none = run(null), plain = run([]), moved = run([2, 11]), one = run([5]);
            """);

        Assert.True(scripts.Is("[plain, moved, one].every(function (r) { return r.same && r.first.steps.length === 0 && !r.first.settled; })"));
        Assert.True(scripts.Is("plain.first.focus === null && !plain.first.changed && moved.away && moved.first.changed && moved.first.focus !== null"));
        Assert.True(scripts.Is("[plain, moved, one].every(function (r) { return JSON.stringify(r.rest) === JSON.stringify(none.rest); })"));
    }

    [Fact]
    public void After_a_cancelled_drag_the_camera_goes_back_to_what_it_showed()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])", "{}").Run("""
            gmPlay(p, 0, 16, 60000); P.beginSeek(p); P.preview(p, 19); P.advance(p, 90000); P.cancelSeek(p); var end = P.advance(p, 90001), later = gmPlay(p, 90002, 16, 60000);
            P.seek(p, 7); var seen = P.advance(p, 200000).focus; P.beginSeek(p); P.preview(p, 6); P.advance(p, 200001); P.cancelSeek(p); var middle = P.advance(p, 200002);
            """);

        Assert.True(scripts.Is("end.focus === 'overview' && !end.settled && end.steps.length === 0 && later.settled === 0 && later.focus.length === 0"));
        Assert.True(scripts.Is("JSON.stringify(middle.focus) === JSON.stringify(seen) && middle.steps.length === 0")); // going back is not a step that was made
    }

    [Theory]
    [InlineData("play", "Playing 9", "Playing 9", "Playing 9")]
    [InlineData("pause", "Paused 9", "Paused 9", "Paused 9")]
    [InlineData("next", "Paused 10", "Paused 10", "Paused 10")]
    [InlineData("previous", "Paused 8", "Paused 8", "Paused 8")]
    [InlineData("replay", "Playing 0", "Playing 0", "Playing 0")]
    [InlineData("goLive", "Live 20", "Live 20", "Live 20")]
    [InlineData("seek", "Playing 4", "Paused 4", "Paused 4")]
    public void A_command_during_a_drag_ends_it_where_it_is_and_is_carried_out(string command, string playing, string paused, string live)
    {
        var scripts = PlaybackScripts.Create().Run($$"""
            function run(how) {
                var p = P.create({ speed: 2 }); P.open(p, gmLoaded([gmStory(gmEven(20))]), how); P.advance(p, 0);
                if (!P.beginSeek(p) || P.beginSeek(p) || !P.preview(p, 9)) return 'no drag';
                P.advance(p, 1); P.{{command}}(p, 4);
                // What the scrubber still sends says that the drag is over, and changes nothing.
                var state = gmState(p), late = P.preview(p, 15) || P.endSeek(p) || P.cancelSeek(p);
                return late || gmState(p) !== state ? 'not over' : state;
            }
            """);

        Assert.Equal(playing, scripts.Text("run({ firstVisit: true })"));
        Assert.Equal(paused, scripts.Text("run({ position: 3 })"));
        Assert.Equal(live, scripts.Text("run({})"));
    }

    [Fact]
    public void A_drag_that_ends_where_it_began_changes_nothing()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])", "{}").Run(Snapshot).Run("""
            function drag() { var was = gmAll(p), at = p.position; P.beginSeek(p); P.preview(p, 9); P.advance(p, 90000); P.preview(p, P.status(p).isNow && p.state === 'Live' ? at + 1 : at); P.advance(p, 90001); return P.endSeek(p) && gmAll(p) === was; }
            gmPlay(p, 0, 16, 60000); var end = drag(), later = gmPlay(p, 90002, 16, 60000); P.replay(p); gmPlay(p, 100000, 16, 4000); var playing = drag();
            """);

        Assert.True(scripts.Is("end && later.settled === 0 && playing && p.state === 'Playing'"));
    }

    [Theory]
    [InlineData("{ position: 5 }", 9, 0, "Paused")] // from one moment to another
    [InlineData("{ position: 5 }", 20, 1, "Paused")]
    [InlineData("{ position: 5 }", 21, 1, "Live")]
    [InlineData("{}", 19, 1, "Paused")]
    [InlineData("{}", 20, 1, "Paused")] // the newest commit is not Now
    [InlineData("{}", 21, 0, "Live")] // let go where it began
    [InlineData("{ firstVisit: true }", 9, 1, "Playing")] // it left the start
    public void The_status_changes_at_most_once_with_a_drag_and_only_at_its_end(string how, int to, int changes, string state)
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])", how).Run($$"""
            P.advance(p, 0); var was = P.revision(p), before = JSON.stringify(P.status(p)); P.beginSeek(p); P.advance(p, 1); P.preview(p, {{to}}); P.advance(p, 2);
            var during = P.revision(p) - was, same = before === JSON.stringify(P.status(p)); P.endSeek(p); P.advance(p, 3);
            """);

        Assert.True(scripts.Is("during === 0 && same"));
        Assert.Equal(changes, scripts.Number("P.revision(p) - was"));
        Assert.Equal(state, scripts.Text("P.status(p).state"));
    }

    [Fact]
    public void The_camera_gets_every_step_after_a_drag_back()
    {
        // It was told up to a later step before, while it played.
        var scripts = Playing("gmLoaded([gmStory(gmEven(30))])").Run("""
            P.setSpeed(p, 8); while (p.position < 4) P.advance(p, p.t = (p.t || 0) + 16);
            P.beginSeek(p); P.preview(p, 5); P.advance(p, 90000); P.endSeek(p); P.setSpeed(p, 2); var run = gmPlay(p, 90001, 16, 60000), next = run.focus[0];
            """);

        Assert.Equal(5, scripts.Number("next.first"));
    }

    [Fact]
    public void A_step_right_after_a_drag_without_a_movement_is_shown_as_one()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])", "{ position: 5 }").Run("P.advance(p, 0); P.beginSeek(p); P.next(p); var r = P.advance(p, 1);");

        Assert.Equal([5], scripts.Get<int[]>("r.pulses"));
        Assert.Equal("""{"first":5,"last":6}""", scripts.Text("JSON.stringify(r.focus)"));
    }

    // How long the camera has.

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public void It_says_how_long_a_focus_stays_and_not_when_the_next_commit_comes(int speed)
    {
        // Every answer is held against the moment at which the next focus, at last the overview, really came.
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])").Run($$"""
            P.setSpeed(p, {{speed}});
            var given = [], together = 0, wrong = [];
            for (var t = 0; t < 60000; t += 5) {
                var r = P.advance(p, t);
                if (r.focus) { given.push([t, P.timeToNextFocus(p)]); if (r.focus.last - r.focus.first > 1) together++; }
                if (!P.isRunning(p)) break;
            }
            for (var i = 0; i + 1 < given.length; i++) if (!(Math.abs(given[i + 1][0] - given[i][0] - given[i][1]) <= 10)) wrong.push([given[i], given[i + 1][0]]);
            """);

        Assert.Equal("[]", scripts.Text("JSON.stringify(wrong)"));
        Assert.InRange(scripts.Number("together"), 2, 20);
        Assert.True(scripts.Is("r.focus === 'overview' && given[given.length - 1][1] === Infinity"));
        Assert.InRange(scripts.Number("given.length"), 4, 20);
    }

    [Fact]
    public void Another_speed_on_the_way_counts_from_now_on()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])").Run("""
            for (var t = 0, r = null; !r || !r.focus || r.focus === 'overview'; t += 5) r = P.advance(p, t);
            for (var e = t + 300; t < e; t += 5) P.advance(p, t);
            t -= 5; var slow = P.timeToNextFocus(p); P.setSpeed(p, 8); var fast = P.timeToNextFocus(p), from = t;
            do { t += 5; r = P.advance(p, t); } while (!r.focus);
            """);

        Assert.InRange(scripts.Number("slow"), 100, 3000);
        Assert.Equal(4, scripts.Number("slow / fast"), 6);
        Assert.InRange(scripts.Number("t - from - fast"), -0.001, 5.001);
    }

    [Theory]
    [InlineData("P.pause(p);")]
    [InlineData("P.next(p); P.next(p);")]
    [InlineData("P.beginSeek(p); P.preview(p, 7);")]
    [InlineData("P.seek(p, 20); gmPlay(p, 3000, 16, 60000);")] // at the end, where it rests
    public void While_it_stands_nothing_comes_and_after_that_there_is_a_time_again(string stand)
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])").Run($"for (var t = 0; t < 2000; t += 16) P.advance(p, t); var before = P.timeToNextFocus(p); {stand} P.advance(p, 70000); var still = P.timeToNextFocus(p); P.replay(p); P.advance(p, 80000);");

        Assert.True(scripts.Is("Number.isFinite(before) && before > 0"));
        Assert.True(scripts.Is("still === Infinity"));
        Assert.Equal(600, scripts.Number("P.timeToNextFocus(p)")); // the lead-in, until the first commit
        Assert.True(scripts.Is("P.timeToNextFocus(P.create({})) === Infinity")); // nothing is open
    }

    // A new generation.

    private const string Two = """
        function gmTwo(api, lib) { return gmLoaded([gmStory(api.map(function (a) { return { at: a, sha: 'api' + a }; }))].concat(lib ? [gmStory(lib.map(function (a) { return { at: a, sha: 'lib' + a }; }), 2, 'lib')] : [])); }
        function gmAt(p) { return p.position === 0 ? 'start' : p.model.stepSha[p.position - 1]; }
        """;

    [Theory]
    [InlineData("gmTwo([100, 200, 300, 400, 500], [250])", 1, true)] // at the end
    [InlineData("gmTwo([100, 200, 300, 400], [150, 250])", 1, true)] // in the middle, before the position
    [InlineData("gmTwo([100, 200, 300, 400], [250])", 0, true)] // nothing
    [InlineData("gmTwo([100, 200, 301, 401], [250])", 2, false)] // rewritten from the third commit on
    public void While_a_moment_is_reviewed_new_commits_only_raise_the_count(string next, int unseen, bool exact)
    {
        var scripts = PlaybackScripts.Create().Run(Two).Run($"var p = P.create({{ speed: 2 }}); P.open(p, gmTwo([100, 200, 300, 400], [250]), {{ position: 4 }}); P.advance(p, 0); var before = gmAt(p), result = P.adopt(p, {next}), r = P.advance(p, 1);");

        Assert.Equal("api300", scripts.Text("before"));
        Assert.Equal(exact ? "api300" : "lib250", scripts.Text("gmAt(p)"));
        Assert.Equal(exact, scripts.Is("result.exact"));
        Assert.Equal("Paused", scripts.Text("p.state"));
        Assert.Equal(unseen, scripts.Number("p.unseen.size"));
        Assert.True(scripts.Is("r.changed && r.steps.length === 0 && r.pulses.length === 0"));
        Assert.Equal(exact, scripts.Is("r.focus === null")); // the camera has nothing new to show at the same commit
    }

    [Fact]
    public void Live_animates_what_arrives_at_the_end_and_marks_what_arrives_before_it()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300]), {}); gmPlay(p, 0, 16, 10000);
            P.adopt(p, gmTwo([100, 200, 300, 400, 500])); var tail = gmPlay(p, 20000, 16, 20000), after = P.status(p);
            P.adopt(p, gmTwo([100, 200, 300, 400, 500, 600], [])); gmPlay(p, 50000, 16, 20000);
            P.adopt(p, gmTwo([100, 200, 300, 400, 500, 600], [150])); var known = P.advance(p, 80000);
            P.adopt(p, gmTwo([100, 200, 300, 400, 500, 600], [150, 160])); var middle = P.advance(p, 80001);
            """);

        Assert.Equal([3, 4], scripts.Get<int[]>("tail.steps"));
        Assert.True(scripts.Is("after.state === 'Live' && p.unseen.size === 0 && after.atEnd"));
        Assert.Equal([1], scripts.Get<int[]>("known.pulses")); // lib was read before and had no commits
        Assert.Equal([2], scripts.Get<int[]>("middle.pulses"));
        Assert.Equal("Live 8", scripts.Text("gmState(p)"));
        Assert.True(scripts.Is("middle.focus === null && !P.isRunning(p)")); // it was at rest and stays so
    }

    [Fact]
    public void The_history_of_a_repository_that_is_read_for_the_first_time_is_not_new()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            function gmLoading() { return gmLoaded([gmStory([{ at: 100, sha: 'x' }, { at: 300, sha: 'y' }]), { id: 2, name: 'lib', state: 'Loading' }]); }
            var p = P.create({ speed: 2 }); P.open(p, gmLoading(), { position: 1 }); P.advance(p, 0);
            P.adopt(p, gmLoaded([gmStory([{ at: 100, sha: 'x' }, { at: 300, sha: 'y' }]), gmStory([{ at: 50 }, { at: 200 }], 2, 'lib'), gmStory([{ at: 60 }], 3, 'added')]));
            """);

        Assert.Equal("x", scripts.Text("gmAt(p)"));
        Assert.Equal(0, scripts.Number("p.unseen.size"));
    }

    [Fact]
    public void Rewritten_and_removed_commits_leave_a_valid_position_and_count()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300], [250]), { position: 2 });
            P.adopt(p, gmTwo([100, 200, 300, 400], [250, 260])); var two = p.unseen.size;
            P.adopt(p, gmTwo([100, 200, 300, 400])); var one = p.unseen.size, at = gmAt(p); // lib is gone
            P.adopt(p, gmTwo([])); var none = gmState(p) + ' ' + p.unseen.size; P.play(p); P.next(p); P.replay(p); P.goLive(p); P.beginSeek(p); var idle = gmState(p);
            P.adopt(p, gmTwo([900])); var first = gmPlay(p, 0, 16, 10000);
            """);

        Assert.Equal(2, scripts.Number("two"));
        Assert.Equal(1, scripts.Number("one"));
        Assert.Equal("api200", scripts.Text("at"));
        Assert.Equal("Idle 0 0", scripts.Text("none"));
        Assert.Equal("Idle 0", scripts.Text("idle"));
        Assert.Equal([0], scripts.Get<int[]>("first.steps")); // the first commit of a quiet workspace appears
        Assert.Equal("Live 1", scripts.Text("gmState(p)"));
    }

    [Fact]
    public void An_amended_last_commit_is_followed_live()
    {
        var scripts = PlaybackScripts.Create().Run(Two + "var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300]), {}); gmPlay(p, 0, 16, 10000); var result = P.adopt(p, gmTwo([100, 200, 301])), run = gmPlay(p, 20000, 16, 10000);");

        Assert.False(scripts.Is("result.exact"));
        Assert.Equal([2], scripts.Get<int[]>("run.steps"));
        Assert.Equal("api301", scripts.Text("gmAt(p)"));
    }

    [Fact]
    public void Go_live_animates_the_new_commits_at_the_end_and_a_second_time_jumps_there()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300, 400]), { position: 1 }); P.advance(p, 0);
            P.adopt(p, gmTwo([100, 200, 300, 400, 500, 600])); P.advance(p, 1);
            P.goLive(p); var r = P.advance(p, 2), from = gmState(p), unseen = p.unseen.size;
            P.goLive(p); P.advance(p, 3); var jumped = gmState(p);
            """);

        Assert.Equal("Live 4", scripts.Text("from"));
        Assert.Equal(0, scripts.Number("unseen"));
        Assert.Equal("Live 6", scripts.Text("jumped"));
    }

    [Fact]
    public void At_the_newest_commit_the_position_stays_when_commits_arrive()
    {
        var scripts = PlaybackScripts.Create().Run(Two + "var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200]), {}); gmPlay(p, 0, 16, 10000); P.previous(p); P.adopt(p, gmTwo([100, 200, 300])); P.advance(p, 1);");

        Assert.Equal("Paused 2", scripts.Text("gmState(p)"));
        Assert.Equal(1, scripts.Number("p.unseen.size"));
        Assert.Equal([2], scripts.Get<int[]>("(P.play(p), gmPlay(p, 0, 16, 10000).steps)"));
        Assert.Equal(0, scripts.Number("p.unseen.size"));
    }

    [Fact]
    public void Playing_goes_on_over_a_new_generation_without_losing_a_step()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300, 400]), { firstVisit: true }); while (p.position < 2) { P.advance(p, p.t = (p.t || 0) + 16); }
            P.adopt(p, gmTwo([100, 200, 300, 400, 500], [150])); var state = gmState(p), run = gmPlay(p, p.t, 16, 60000);
            """);

        Assert.Equal("Playing 3", scripts.Text("state"));
        Assert.Equal([3, 4, 5], scripts.Get<int[]>("run.steps"));
    }

    [Theory]
    [InlineData("{ firstVisit: true }", "{}", "Playing 0")]
    [InlineData("{ firstVisit: true }", "{ reducedMotion: true }", "Live 100")]
    [InlineData("{}", "{}", "Live 40")] // Live animates the last sixty
    [InlineData("{ live: true, position: 0 }", "{}", "Live 40")]
    public void The_history_that_arrives_after_an_empty_first_visit_plays_from_the_start(string how, string options, string state)
    {
        var scripts = Playing("gmLoaded([gmStory([])])", how, options).Run("""
            P.advance(p, 0); P.adopt(p, gmLoaded([gmStory([])])); P.advance(p, 1); P.adopt(p, gmLoaded([gmStory(gmEven(100))])); var state = gmState(p), run = gmPlay(p, 10, 16, 200000);
            P.adopt(p, gmLoaded([gmStory(gmEven(101))])); var later = gmState(p);
            """);

        Assert.Equal(state, scripts.Text("state"));
        Assert.Equal(options == "{}" ? 100 - int.Parse(state.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture) : 0, scripts.Number("run.steps.length"));
        Assert.True(scripts.Is("run.settled === 1 && P.unseenSteps(p).length === 0"));
        Assert.Equal(options == "{}" ? "Live 100" : "Live 101", scripts.Text("later"));
    }

    [Fact]
    public void Data_that_comes_right_after_a_cancelled_drag_gives_no_old_numbers()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300, 400]), { position: 3 }); P.advance(p, 0);
            P.beginSeek(p); P.preview(p, 1); P.advance(p, 1); P.cancelSeek(p); P.adopt(p, gmTwo([100, 200, 300, 400], [150, 250])); var back = P.advance(p, 2).focus;
            P.goLive(p); gmPlay(p, 3, 16, 60000); P.beginSeek(p); P.preview(p, 1); P.advance(p, 70000); P.cancelSeek(p); P.adopt(p, gmTwo([100, 200, 300, 400], [150, 250, 260])); var end = P.advance(p, 70001).focus;
            """);

        Assert.Equal("api300 1", scripts.Text("p.model && gmTwo([100, 200, 300, 400], [150, 250]).stepSha[back.first] + ' ' + (back.last - back.first)"));
        Assert.Equal("overview", scripts.Text("end"));
    }

    [Fact]
    public void After_a_rewrite_down_to_the_start_a_cancelled_drag_shows_the_overview()
    {
        // Nobody asked for an answer between the new data and the drag, or in the whole drag.
        var scripts = PlaybackScripts.Create().Run(Two + """
            function run(look) {
                var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200]), { position: 2 }); P.advance(p, 0); P.adopt(p, gmTwo([101, 201, 301]));
                P.beginSeek(p); P.preview(p, 2); if (look) P.advance(p, 1); P.cancelSeek(p); var focus = P.advance(p, 2).focus; return focus === null ? 'none' : focus === 'overview' ? focus : 'step ' + focus.first;
            }
            """);

        Assert.Equal("overview", scripts.Text("run(true)"));
        Assert.Equal("overview", scripts.Text("run(false)"));
    }

    [Fact]
    public void Two_cancelled_drags_in_a_row_bring_the_camera_back()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])", "{ position: 5 }").Run("""
            P.advance(p, 0); P.beginSeek(p); P.preview(p, 9); P.advance(p, 1); P.cancelSeek(p); P.beginSeek(p); P.preview(p, 12); P.advance(p, 2); P.cancelSeek(p); var focus = P.advance(p, 3).focus;
            """);

        Assert.Equal(4, scripts.Number("focus.first"));
    }

    [Fact]
    public void Marks_that_were_not_shown_yet_move_with_their_commits()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300], [120]), {}); gmPlay(p, 0, 16, 10000);
            P.adopt(p, gmTwo([100, 150, 200, 300], [120])); P.adopt(p, gmTwo([50, 100, 150, 200, 300], [120])); var marks = P.advance(p, 20000).pulses.map(function (s) { return p.model.stepSha[s]; }).sort();
            """);

        Assert.Equal(["api150", "api50"], scripts.Get<string[]>("marks"));
    }

    [Fact]
    public void Newer_data_waits_for_the_end_of_a_drag()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200]), { position: 1 }); var kept = p.model, next = gmTwo([100, 200, 300]);
            P.beginSeek(p); var during = P.adopt(p, next), same = p.model === kept; P.endSeek(p); var after = P.adopt(p, next);
            """);

        Assert.True(scripts.Is("during === null && same && p.model === next"));
        Assert.Equal([2], scripts.Get<int[]>("after.added"));
        Assert.Equal(["added", "arrived", "exact", "removed", "shown"], scripts.Get<string[]>("Object.keys(after).sort()"));
        Assert.Equal([2], scripts.Get<int[]>("after.arrived"));
    }

    [Theory]
    [InlineData(10000, 0)] // the last commit had its time long ago: the new one is there with the next frame
    [InlineData(200, 1)] // it did not: it keeps what is left of it, not more
    public void Live_a_new_commit_does_not_wait_for_the_last_one_again(int looked, int waits)
    {
        var scripts = PlaybackScripts.Create().Run(Two).Run($$"""
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300]), {}); gmPlay(p, 0, 10, {{looked}});
            var look = p.schedule.end[2] - p.schedule.start[2], into = p.clock - p.schedule.start[2];
            P.adopt(p, gmTwo([100, 200, 300, {{(waits == 0 ? 90000 : 400)}}])); var run = gmPlay(p, 20000, 10, 20000); // after a day the pause is not waited for either
            """);

        Assert.Equal([3], scripts.Get<int[]>("run.steps"));
        Assert.InRange(scripts.Number("run.log[0][0] - 20000"), waits * 150, waits == 0 ? 0 : scripts.Number("(look - into) / p.speed") + 10);
        Assert.Equal(1, scripts.Number("run.settled")); // and the new one has its own time
        Assert.InRange(scripts.Number("run.end - run.log[0][0]"), 300, 2000);
    }

    [Fact]
    public void The_count_of_unseen_commits_is_for_the_browser_and_the_status_does_not_change_with_it()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300]), { position: 1 }); P.advance(p, 0); var revision = p.revision;
            P.adopt(p, gmTwo([100, 200, 300, 400, 500, 600, 700, 800])); var arrived = P.advance(p, 1), adopted = p.revision - revision, counts = [], quiet = P.advance(p, 2);
            P.play(p); P.advance(p, 3); revision = p.revision;
            for (var t = 4; p.position < 7; t += 16) { var r = P.advance(p, t); if (r.show) counts.push(r.unseen); }
            """);

        Assert.True(scripts.Is("arrived.unseen === 5 && arrived.show && quiet.unseen === 5 && !quiet.show"));
        Assert.Equal(1, scripts.Number("adopted")); // the number of steps
        Assert.Equal([5, 5, 4, 3, 2, 1], scripts.Get<int[]>("counts"));
        Assert.Equal(0, scripts.Number("p.revision - revision"));
        Assert.Equal(["atEnd", "atStart", "isNow", "isPlaying", "live", "speed", "state", "stepCount"], scripts.Get<string[]>("Object.keys(P.status(p)).sort()"));
    }

    [Fact]
    public void Live_the_commit_after_an_amended_one_comes_at_once()
    {
        var scripts = PlaybackScripts.Create().Run(Two + "var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300]), {}); gmPlay(p, 0, 16, 10000); P.adopt(p, gmTwo([100, 200, 90000])); var r = P.advance(p, 20000);");

        Assert.Equal([2], scripts.Get<int[]>("r.steps"));
    }

    [Fact]
    public void A_count_that_changes_at_the_same_position_is_shown()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(9))])", "{ position: 9, unseen: [3] }").Run("P.advance(p, 0); P.goLive(p); var r = P.advance(p, 1);");

        Assert.True(scripts.Is("r.show && r.unseen === 0 && !r.changed"));
    }

    [Fact]
    public void Play_at_an_end_that_had_its_time_has_nothing_new()
    {
        var scripts = PlaybackScripts.Create().Run(Two + "var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300]), {}); gmPlay(p, 0, 16, 10000); P.pause(p); P.adopt(p, gmTwo([100, 150, 200, 300])); P.advance(p, 20000); var before = p.unseen.size; P.play(p); var r = P.advance(p, 20016);");

        Assert.True(scripts.Is("before === 1 && r.unseen === 0 && r.show && !r.settled && gmState(p) === 'Live 4'"));
    }

    [Fact]
    public void A_drag_that_is_cancelled_after_new_data_goes_back_to_the_same_commit()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var p = P.create({ speed: 2 }); P.open(p, gmTwo([100, 200, 300, 400]), { position: 3 }); P.advance(p, 0); P.adopt(p, gmTwo([100, 200, 300, 400], [150, 250])); P.advance(p, 1);
            P.beginSeek(p); P.preview(p, 1); P.advance(p, 2); P.cancelSeek(p); var focus = P.advance(p, 3).focus;
            """);

        Assert.Equal("api300", scripts.Text("p.model.stepSha[focus.first]"));
    }

    [Fact]
    public void Dragging_over_both_ends_does_not_change_the_status()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(20))])", "{ position: 5 }").Run("P.advance(p, 0); var revision = P.revision(p); P.beginSeek(p); P.advance(p, 1); [0, 20, 3, 0, 20, 0, 9].forEach(function (n, i) { P.preview(p, n); P.advance(p, i + 2); });");

        Assert.Equal(0, scripts.Number("P.revision(p) - revision"));
    }

    [Theory]
    // State before: goLive, then replay from the same state.
    [InlineData("P.open(p, gmTwo([]), {})", "Idle 0", "Idle 0")]
    [InlineData("P.open(p, model, { firstVisit: true })", "Live 5", "Playing 0")]
    [InlineData("P.open(p, model, { position: 2 })", "Live 5", "Playing 0")]
    [InlineData("P.open(p, model, { position: 2, unseen: [3, 4] })", "Live 3", "Playing 0")]
    [InlineData("P.open(p, model, { position: 3, unseen: [3, 4] })", "Live 3", "Playing 0")]
    [InlineData("P.open(p, model, { position: 5 })", "Live 5", "Playing 0")]
    [InlineData("P.open(p, model, { position: 1 }); P.beginSeek(p); P.preview(p, 4)", "Live 5", "Playing 0")]
    [InlineData("P.open(p, model, { position: 1, live: true })", "Live 5", "Playing 0")]
    [InlineData("P.open(p, model, {})", "Live 5", "Playing 0")]
    [InlineData("P.open(p, model, {}); gmPlay(p, 0, 16, 9000)", "Live 5", "Playing 0")]
    public void Go_live_and_replay_work_in_every_state(string before, string live, string replayed)
    {
        var scripts = PlaybackScripts.Create().Run(Two).Run($$"""
            function run(command) { var model = gmTwo([100, 200, 300, 400, 500]), p = P.create({ speed: 2 }); {{before}}; P[command](p); var state = gmState(p), run = gmPlay(p, 20000, 16, 60000); return { state: state, end: gmState(p), unseen: p.unseen.size, count: p.model.stepCount }; }
            var live = run('goLive'), replay = run('replay');
            """);

        Assert.Equal(live, scripts.Text("live.state"));
        Assert.Equal(replayed, scripts.Text("replay.state"));
        Assert.True(scripts.Is("[live, replay].every(function (r) { return r.end === (r.count ? 'Live 5' : 'Idle 0') && r.unseen === 0; })"));
    }

    [Fact]
    public void Go_live_at_the_end_changes_nothing_and_at_the_same_place_keeps_the_time()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(5))])", "{}").Run("""
            gmPlay(p, 0, 16, 60000); P.goLive(p); var again = gmPlay(p, 70000, 16, 60000);
            P.pause(p); P.goLive(p); var paused = gmPlay(p, 140000, 16, 60000); P.pause(p); P.play(p); var played = gmPlay(p, 210000, 16, 60000);
            P.seek(p, 5); P.advance(p, 300000); P.advance(p, 300100); var clock = p.clock; P.goLive(p); var kept = p.clock === clock;
            """);

        Assert.True(scripts.Is("again.settled + paused.settled + played.settled === 0 && again.focus.length + paused.focus.length + played.focus.length === 0"));
        Assert.True(scripts.Is("kept"));
    }

    // Opening.

    [Fact]
    public void Only_complete_data_is_opened_or_taken_over()
    {
        var scripts = PlaybackScripts.Create().Run(Two + """
            var data = gmPieces('g', [gmStory(gmEven(12).map(function () { return { files: 4 }; }))], null, 12), part = M.create(data.manifest), bare = M.create(data.manifest);
            data.pathPages.forEach(function (x) { M.addPathPage(part, x); }); M.addChunk(part, data.chunks[0]);
            data.chunks.forEach(function (x) { M.addChunk(bare, x); }); // no paths
            var p = P.create({}), q = P.create({}), whole = gmTwo([100, 200]);
            var errors = [part, bare].map(function (m) { return gmError(function () { P.open(p, m, {}); }); }), untouched = p.model === null && gmState(p) === 'Idle 0';
            P.open(p, whole, { position: 1 });
            errors.push(gmError(function () { P.open(p, part, {}); }), gmError(function () { P.adopt(p, part); }));
            var early = gmError(function () { P.adopt(q, whole); });
            """);

        Assert.All(scripts.Get<string[]>("errors"), e => Assert.Contains("complete", e, StringComparison.Ordinal));
        Assert.True(scripts.Is("untouched && p.model === whole && gmState(p) === 'Paused 1'"));
        Assert.Contains("open", scripts.Text("early"), StringComparison.Ordinal);
    }

    [Fact]
    public void Damaged_data_is_refused_with_its_reason()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var data = gmPieces('g', [gmStory(gmEven(3))]), model = M.create(data.manifest), p = P.create({});
            data.chunks[0].schemaVersion = 99; var found = gmError(function () { M.addPathPage(model, data.pathPages[0]); M.addChunk(model, data.chunks[0]); }), refused = gmError(function () { P.open(p, model, {}); });
            """);

        Assert.NotEmpty(scripts.Text("found"));
        Assert.Equal(scripts.Text("M.problem(model)"), scripts.Text("refused"));
    }

    [Fact]
    public void Before_it_is_opened_nothing_plays_and_nothing_fails()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var p = P.create({ speed: 4 }); ['play', 'pause', 'next', 'previous', 'replay', 'goLive', 'beginSeek', 'endSeek', 'cancelSeek'].forEach(function (c) { P[c](p); });
            P.seek(p, 3); P.preview(p, 3); P.setReducedMotion(p, true); var r = P.advance(p, 0);
            """);

        Assert.True(scripts.Is("gmState(p) === 'Idle 0' && !r.changed && !r.show && r.unseen === 0 && !P.isRunning(p) && P.status(p).speed === 4"));
    }

    [Fact]
    public void Unseen_steps_that_do_not_exist_are_not_counted()
    {
        Assert.Equal([7, 8], Playing("gmLoaded([gmStory(gmEven(9))])", "{ position: 3, unseen: [7, 8, 9, -1, 2.5, NaN, null, '4'] }").Get<int[]>("Array.from(p.unseen)"));
    }

    // Time.

    [Fact]
    public void A_clock_that_goes_back_skips_and_repeats_nothing()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(10))])").Run("""
            var a = gmPlay(p, 1000000, 16, 3000), clock = p.clock, back = P.advance(p, 50), same = p.clock === clock, on = P.advance(p, 66), moved = p.clock - clock;
            var b = gmPlay(p, 82, 16, 60000);
            """);

        Assert.True(scripts.Is("same && back.steps.length + on.steps.length === 0"));
        Assert.Equal(32, scripts.Number("moved"), 6); // 16 ms at 2x
        Assert.Equal(Enumerable.Range(0, 10), scripts.Get<int[]>("a.steps.concat(b.steps)"));
    }

    [Theory]
    [InlineData("{ firstVisit: true }", "Paused")]
    [InlineData("{ position: 3, live: true }", "Live 10")]
    [InlineData("{}", "Live 10")]
    public void A_time_that_is_no_number_ends_what_runs(string how, string end)
    {
        foreach (var time in new[] { "NaN", "undefined", "null", "Infinity" })
        {
            var scripts = Playing("gmLoaded([gmStory(gmEven(10))])", how).Run($"gmPlay(p, 0, 16, 1500); var at = p.position, r = P.advance(p, {time}), again = P.advance(p, {time});");

            Assert.False(scripts.Is("P.isRunning(p)"));
            Assert.Equal(end == "Paused" ? scripts.Text("'Paused ' + at") : end, scripts.Text("gmState(p)"));
            Assert.True(scripts.Is("r.steps.length === 0 && !again.changed && !again.settled && Number.isFinite(p.clock)"));
        }
    }

    [Fact]
    public void The_steps_that_are_new_can_be_asked_for()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(9))])", "{ position: 3, unseen: [8, 7] }").Run("var steps = P.unseenSteps(p); steps.push(1); var none = P.unseenSteps(P.create({}));");

        Assert.Equal([7, 8], scripts.Get<int[]>("P.unseenSteps(p)"));
        Assert.Equal(0, scripts.Number("none.length"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reduced_motion_can_change_while_it_plays(bool from)
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(12))], gmRange(0, 12).map(function () { return 0; }))", "{}", $"{{ reducedMotion: {(from ? "true" : "false")} }}").Run($$"""
            P.replay(p); var a = gmPlay(p, 0, 16, 4000), into = p.clock - p.schedule.start[p.position - 1], at = p.position;
            P.setReducedMotion(p, {{(from ? "false" : "true")}}); var kept = p.clock - p.schedule.start[p.position - 1], state = gmState(p), b = gmPlay(p, a.end, 16, 100000);
            """);

        Assert.InRange(scripts.Number("at"), 2, 10);
        Assert.Equal(scripts.Number("Math.min(into, (p.schedule.start[at] - p.schedule.start[at - 1]))"), scripts.Number("kept"), 6);
        Assert.Equal(scripts.Text("'Playing ' + at"), scripts.Text("state"));
        Assert.Equal(Enumerable.Range(0, 12), scripts.Get<int[]>("a.steps.concat(b.steps)"));
        Assert.Equal(1, scripts.Number("b.settled"));
    }

    [Fact]
    public void Reduced_motion_that_changes_during_a_drag_holds_after_it()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(12))])").Run("""
            gmPlay(p, 0, 16, 3000); var at = p.position, into = p.clock - p.schedule.start[at - 1];
            P.beginSeek(p); P.preview(p, 9); P.setReducedMotion(p, true); P.cancelSeek(p); var kept = gmState(p) + ' ' + (Math.abs(p.clock - p.schedule.start[at - 1] - into) < 1e-6);
            var q = P.create({ speed: 2 }); P.open(q, model, { position: 3, live: true }); P.advance(q, 0); P.beginSeek(q); P.preview(q, 1); P.setReducedMotion(q, true); var during = gmState(q); P.cancelSeek(q);
            """);

        Assert.Equal(scripts.Text("'Playing ' + at + ' true'"), scripts.Text("kept"));
        Assert.Equal("Live 3", scripts.Text("during"));
        Assert.Equal("Live 12", scripts.Text("gmState(q)")); // Live does not animate the way to the end
    }

    [Fact]
    public void One_commit_and_no_commit()
    {
        var one = Playing("gmLoaded([gmStory([{}])])").Run("var run = gmPlay(p, 0, 16, 10000);");
        Assert.Equal([0], one.Get<int[]>("run.steps"));
        Assert.Equal("Live 1", one.Text("gmState(p)"));

        var none = Playing("gmLoaded([{ id: 1, name: 'api' }])").Run("var r = P.advance(p, 0), t = P.track(model), d = P.describe(model, 0);");
        Assert.Equal("Idle 0", none.Text("gmState(p)"));
        Assert.True(none.Is("!P.isRunning(p) && r.steps.length === 0 && t.levels.length === 0 && t.borders.length === 0 && d.stepCount === 0 && !r.settled"));
    }

    [Fact]
    public void A_restored_moment_stays_and_a_restored_end_shows_what_is_new()
    {
        Assert.Equal("Paused 3", Playing("gmLoaded([gmStory(gmEven(9))])", "{ position: 3, unseen: [7, 8] }").Text("gmState(p)"));
        Assert.Equal("Paused 9", Playing("gmLoaded([gmStory(gmEven(9))])", "{ position: 9 }").Text("gmState(p)"));
        Assert.Equal([6, 7, 8], Playing("gmLoaded([gmStory(gmEven(9))])", "{ position: 6, live: true }").Get<int[]>("gmPlay(p, 0, 16, 60000).steps"));
        // Of very many new commits only the last ones are animated; the others are there.
        Assert.Equal("Live 440", Playing("gmLoaded([gmStory(gmEven(500))])", "{ position: 6, live: true }").Text("gmState(p)"));
    }

    [Fact]
    public void With_reduced_motion_it_opens_at_the_end_and_replay_goes_step_by_step()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(4))], [0, 0, 0, 0])", options: "{ reducedMotion: true }").Run("var opened = gmState(p); gmPlay(p, 0, 16, 5000); P.replay(p); var r = P.advance(p, 9000), pulses = 0, log = [];" +
            "for (var t = 9000; t < 30000; t += 10) { r = P.advance(p, t); pulses += r.pulses.length; r.steps.forEach(function () { log.push(t); }); }");

        Assert.Equal("Live 4", scripts.Text("opened"));
        Assert.Equal(0, scripts.Number("pulses"));
        var times = scripts.Get<double[]>("log");
        Assert.Equal(4, times.Length);
        Assert.All(times.Zip(times.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 790, 1500));

        // New commits are there at once.
        Assert.Equal("Live 7", scripts.Text("(P.adopt(p, gmLoaded([gmStory(gmEven(7))])), gmState(p))"));
    }

    [Fact]
    public void Commits_without_a_time_play_too()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var data = gmPieces('g', [gmStory(gmEven(3))]); data.chunks[0].steps.time = [null, null, 50]; data.chunks[0].steps.committedAt = [null, null, 50];
            var model = gmModel(data), p = P.create({ speed: 2 }); P.open(p, model, { firstVisit: true }); var run = gmPlay(p, 0, 16, 10000), track = P.track(model);
            """);

        Assert.Equal([0, 1, 2], scripts.Get<int[]>("run.steps"));
        Assert.True(scripts.Is("P.describe(model, 1).time === null && P.describe(model, 3).time === 50 && Number.isFinite(p.clock)"));
        Assert.Equal([1, 2], scripts.Get<int[]>("track.borders"));
    }

    // What others show.

    [Fact]
    public void The_status_changes_only_with_what_a_person_sees()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(100))])").Run("var before, first; P.advance(p, 0); first = p.revision; gmPlay(p, 16, 16, 200000); var played = p.revision - first; P.advance(p, 300000); var rest = p.revision - first - played; P.setSpeed(p, 4); P.advance(p, 300001);");

        Assert.Equal(3, scripts.Number("played")); // left the start; came to the end; is live there after the last step had its time
        Assert.Equal(0, scripts.Number("rest"));
        Assert.Equal(4, scripts.Number("p.revision - first"));
    }

    [Fact]
    public void The_camera_gets_several_steps_at_once_and_the_overview_at_the_end()
    {
        var scripts = Playing("gmLoaded([gmStory(gmEven(40))])").Run("var run = gmPlay(p, 0, 16, 60000), steps = run.focus.filter(function (f) { return f !== 'overview'; });");

        Assert.Equal("overview", scripts.Text("run.focus[0]"));
        Assert.Equal("overview", scripts.Text("run.focus[run.focus.length - 1]"));
        Assert.InRange(scripts.Number("steps.length"), 5, 20);
        Assert.Equal(Enumerable.Range(0, 40), scripts.Get<int[]>("steps.reduce(function (all, f) { return all.concat(gmRange(f.first, f.last)); }, [])"));
        Assert.Equal("""{"first":6,"last":7}""", scripts.Text("(P.seek(p, 7), JSON.stringify(P.advance(p, 100000).focus))"));
    }

    [Fact]
    public void A_large_commit_is_drawn_as_a_few_parts_that_count_every_file()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var many = gmRange(0, 8000).map(function (i) { return 'A src/part' + i % 7 + '/area' + i % 70 + '/f' + i; }), wide = gmRange(0, 100).map(function (i) { return 'A d' + i + '/f'; });
            var model = gmLoaded([gmStory([{ files: many }, { files: wide }, { files: gmRange(0, 24).map(function (i) { return 'A s/' + i; }) }, { files: gmRange(0, 25).map(function (i) { return 'A t/' + i; }) }, { files: ['R s/1 > u/1'] }])]);
            function sum(d) { return d.parts.reduce(function (n, x) { return n + x.count; }, 0); }
            var drawn = gmRange(0, 5).map(function (s) { return P.partsOf(model, s); });
            """);

        Assert.Equal(["folders 7 8000", "repository 1 100", "files 24 24", "folders 1 25", "files 1 1"], scripts.Get<string[]>("drawn.map(function (d) { return d.level + ' ' + d.parts.length + ' ' + sum(d); })"));
        Assert.Equal("src/part0", scripts.Text("M.pathOf(model, drawn[0].parts[0].node)"));
        Assert.InRange(scripts.Number("P.focusNodes(model, { first: 0, last: 5 }).length"), 1, 64);
        Assert.Equal(["s/1", "u/1"], scripts.Get<string[]>("P.focusNodes(model, { first: 4, last: 5 }).map(function (n) { return M.pathOf(model, n); }).sort()"));
    }

    [Fact]
    public void The_background_of_the_scrubber_has_one_size_and_shows_the_longest_pauses()
    {
        var scripts = PlaybackScripts.Create().Run("""
            var at = 0, list = gmRange(0, 3000).map(function (i) { at += i % 500 === 499 ? 1000000 : 700; return { at: at, files: i === 1500 ? 60 : 1 }; });
            var t = P.track(gmLoaded([gmStory(list)])), small = P.track(gmLoaded([gmStory(gmEven(4))], [0, 0, 1, 1]));
            """);

        Assert.Equal(160, scripts.Number("t.levels.length"));
        Assert.Equal(1000, scripts.Number("t.levels[80]"));
        Assert.True(scripts.Is("t.levels.every(function (l) { return l > 0 && l <= 1000; })"));
        Assert.InRange(scripts.Number("t.borders.length"), 20, 48);
        Assert.True(scripts.Is("[499, 999, 1499, 1999, 2499, 2999].every(function (b) { return t.borders.indexOf(b) >= 0; })"));
        Assert.True(scripts.Is("t.borders.every(function (b, i) { return i === 0 || b - t.borders[i - 1] > 3000 / 96; })")); // far enough apart to see
        Assert.Equal([2], scripts.Get<int[]>("small.borders"));
        Assert.Equal(4, scripts.Number("small.levels.length"));
    }

    [Fact]
    public void Thousands_of_steps_cost_little_work()
    {
        // A limit for the statements of one call, the same on every machine.
        var scripts = PlaybackScripts.Create(3_000_000).Run("var data = gmPieces('g', [gmStory(gmEven(5000).map(function () { return { files: 2 }; }))]);").Run("var model = gmModel(data);");
        scripts.Run("var p = P.create({ speed: 2 }); P.open(p, model, {}); P.track(model);");

        // Dragging through all of it, and a frame of playback.
        var small = PlaybackScripts.Create(60_000).Run("var model = gmLoaded([gmStory(gmEven(300))]), p = P.create({});").Run("P.open(p, model, {});");
        small.Run("P.beginSeek(p); for (var i = 0; i < 300; i++) P.preview(p, i * 7 % 300); P.endSeek(p);");
        Assert.Equal(5000, scripts.Number("p.position"));
        scripts.Run("function work(n) { for (var i = 0; i < n; i++) P.advance(p, 1000 + i * 16); }").Run("P.replay(p); work(5000);");
        Assert.True(scripts.Number("p.position") > 100);
    }

    // Now: the stop after the newest commit.

    /// <summary>Twenty commits at 2x. at: the state, the position, "now" where the map shows Now and "to now" on the way there, and the choice for Live. off: Now with Live off.</summary>
    private static ActivityScripts Stops(string how = "{}") => Playing("gmLoaded([gmStory(gmEven(20))])", how).Run("""
        function at() { var s = P.status(p); return [s.state, p.position, P.arrived(p) ? 'now' : s.isNow ? 'to now' : 'stop', s.live ? 'on' : 'off'].join(' '); }
        function after(act) { act(p); return at(); }
        function more(count) { return gmLoaded([gmStory(gmEven(count))]); }
        P.advance(p, 0);
        """);

    [Theory]
    [InlineData("{}", "Live 20 now on", "on")]
    [InlineData("{ live: false }", "Paused 20 now off", "off")]
    public void Now_is_one_stop_after_the_newest_commit_and_a_step_does_not_change_live(string how, string now, string live)
    {
        var scripts = Stops(how);
        Assert.Equal(now, scripts.Text("at()"));
        Assert.Equal(now, scripts.Text("after(P.next)")); // the last stop
        Assert.Equal($"Paused 20 stop {live}", scripts.Text("after(P.previous)"));
        Assert.Equal($"Paused 19 stop {live}", scripts.Text("after(P.previous)"));
        Assert.Equal($"Paused 20 stop {live}", scripts.Text("after(P.next)"));
        Assert.Equal(now, scripts.Text("after(P.next)"));
        Assert.Equal($"Paused 0 stop {live}", scripts.Text("(P.stopAt(p, 0), at())"));
        Assert.Equal(now, scripts.Text("after(P.toNow)"));
        Assert.Equal($"Paused 20 stop {live}", scripts.Text("(P.seek(p, 20), at())"));
        Assert.Equal(now, scripts.Text("after(P.play)")); // from the newest commit to Now
    }

    [Fact]
    public void Play_and_pause_switch_live_at_now_only()
    {
        var scripts = Stops();
        Assert.Equal("Paused 20 now off", scripts.Text("after(P.pause)"));
        Assert.Equal("Live 20 now on", scripts.Text("after(P.play)"));
        // A story stops at its commit, and Live is as before.
        Assert.Equal("Playing 0 stop on", scripts.Text("after(P.replay)"));
        Assert.Equal("Paused 7 stop on", scripts.Text("(P.seek(p, 7), P.pause(p), at())"));
        Assert.Equal("Playing 7 stop on", scripts.Text("after(P.play)"));
        Assert.Equal("Live 20 now on", scripts.Text("(gmPlay(p, 0, 16, 60000), at())"));

        var story = Stops("{ firstVisit: true }");
        Assert.Equal("Playing 0 to now on", story.Text("at()"));
        Assert.Equal("Paused 0 stop on", story.Text("after(P.pause)"));
        // With Live off the last step of a replay ends at Now all the same, and nothing more is played.
        var off = Stops("{ live: false }");
        Assert.Equal("Paused 20 now off", off.Text("(P.replay(p), run = gmPlay(p, 0, 16, 60000), at())"));
        Assert.Equal("20 1 false", off.Text("run.steps.length + ' ' + run.settled + ' ' + P.isRunning(p)"));
    }

    /// <summary>The last commit of a story has its time before the map is at Now: until then what is not committed would be on a map that still plays.</summary>
    [Fact]
    public void A_story_is_at_now_only_when_its_last_commit_had_its_time()
    {
        var scripts = Stops("{ firstVisit: true }").Run("var seen = []; for (var t = 0; t < 60000 && !P.arrived(p); t += 16) { var r = P.advance(p, t); if (r.position === 20 && !r.isNow) seen.push(at()); }");
        Assert.True(scripts.Is("seen.length > 5 && seen.every(function (s) { return s === 'Playing 20 to now on'; })"), scripts.Text("seen.join()"));
        Assert.Equal("Live 20 now on", scripts.Text("at()"));
    }

    [Fact]
    public void With_live_off_new_commits_are_there_at_once_and_are_counted()
    {
        var scripts = Stops("{ live: false }").Run("gmPlay(p, 0, 16, 5000); var moved = P.adopt(p, more(23)), run = gmPlay(p, 5000, 16, 20000), r = P.advance(p, 30000);");
        Assert.Equal("Paused 23 now off", scripts.Text("at()"));
        Assert.Equal("0 0 0 3 0", scripts.Text("[run.steps.length, run.focus.length, run.settled, r.unseen, moved.shown.length].join(' ')"));
        Assert.False(scripts.Is("P.isRunning(p)"));
        // Live clears the count, and plays nothing that is shown already.
        Assert.Equal("Live 23 now on", scripts.Text("after(P.goLive)"));
        Assert.Equal("0 0", scripts.Text("(run = gmPlay(p, 30000, 16, 20000), [run.steps.length, P.advance(p, 60000).unseen].join(' '))"));
    }

    /// <summary>The first new commit is played already.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void Live_off_on_the_way_to_new_commits_shows_now_without_a_step(int left)
    {
        var scripts = Stops().Run($"gmPlay(p, 0, 16, 5000); P.adopt(p, more({21 + left})); P.advance(p, 5001);");
        Assert.Equal("Live 21 to now on", scripts.Text("at()"));
        scripts.Run("P.pause(p); var r = P.advance(p, 5002), run = gmPlay(p, 5003, 16, 20000);");
        Assert.Equal($"Paused {21 + left} now off", scripts.Text("at()"));
        Assert.Equal($"true 0 0 null {left} 0 0", scripts.Text("[r.changed, r.steps.length, r.pulses.length, r.focus, r.unseen, run.steps.length, run.focus.length].join(' ').replace('  ', ' null ')"));
    }

    /// <summary>Also from one commit before the newest, where one position more would be a step that was made, with its circles and its sound.</summary>
    [Theory]
    [InlineData(19)]
    [InlineData(5)]
    public void To_now_with_live_off_moves_the_camera_and_makes_no_step(int from)
    {
        var scripts = Stops("{ live: false }").Run($"P.advance(p, 1); P.stopAt(p, {from}); P.advance(p, 2); P.toNow(p); var r = P.advance(p, 3);");
        Assert.Equal("Paused 20 now off", scripts.Text("at()"));
        Assert.Equal("true 0 0 true", scripts.Text("[r.changed, r.steps.length, r.pulses.length, r.focus !== null].join(' ')"));
    }

    [Fact]
    public void Previous_on_the_way_to_new_commits_is_one_commit_back()
    {
        var scripts = Stops().Run("gmPlay(p, 0, 16, 5000); P.adopt(p, more(25)); var t = 5000; while (p.position < 23) P.advance(p, t += 16);");
        Assert.Equal("Paused 22 stop on", scripts.Text("after(P.previous)"));
    }

    [Fact]
    public void The_browser_is_told_when_now_comes_or_goes_at_the_same_position()
    {
        var scripts = Stops().Run("P.advance(p, 1); function shown() { var r = P.advance(p, 2); return [r.show, r.isNow, r.position].join(' '); }");
        Assert.Equal("false true 20", scripts.Text("shown()"));
        Assert.Equal("true false 20", scripts.Text("(P.previous(p), shown())"));
        Assert.Equal("true true 20", scripts.Text("(P.next(p), shown())"));
        // One more than there are commits is Now, and no position.
        Assert.Equal("true false 20|true true 20|false true 20", scripts.Text("(P.beginSeek(p), P.preview(p, 20), shown()) + '|' + (P.preview(p, 21), shown()) + '|' + (P.preview(p, 99), shown())"));
        Assert.Equal("Live 20 now on", scripts.Text("after(P.endSeek)"));
        Assert.Equal("Now Fix", scripts.Text("[P.describe(model, 20, true).isNow ? 'Now' : '', P.describe(model, 20, true).sha, P.describe(model, 20, false).sha ? 'Fix' : ''].join(' ').replace('  ', ' ')"));
    }

    /// <summary>The person reads where the scrubber is held. What is not committed is on the map only when the map is there.</summary>
    [Theory]
    [InlineData("P.stopAt(p, 5);", "false 5|true 20 false|false 7")]
    [InlineData("P.stopAt(p, 20);", "false 20|true 20 false|false 7")]
    [InlineData("P.replay(p);", "false 0|true 20 false|false 7")]
    [InlineData("", "true 20|true 20 true|false 7")]
    public void The_text_follows_the_scrubber_that_is_held(string from, string expected)
    {
        var scripts = Stops().Run($"{from} function text() {{ var r = P.advance(p, 2); return r.isNow + ' ' + r.position; }}");
        Assert.Equal(expected, scripts.Text("[text(), (P.beginSeek(p), P.preview(p, 21), text() + ' ' + P.arrived(p)), (P.preview(p, 7), text())].join('|')"));
    }

    /// <summary>At Now the state and the choice say the same. At a commit and in a story it is a choice only.</summary>
    [Theory]
    [InlineData("", "false", "Paused 20 now off")]
    [InlineData("P.pause(p);", "true", "Live 20 now on")]
    [InlineData("P.pause(p);", "false", "Paused 20 now off")]
    [InlineData("P.adopt(p, more(25)); P.advance(p, 2);", "false", "Paused 25 now off")] // on the way there, as the button does it
    [InlineData("P.stopAt(p, 20);", "false", "Paused 20 stop off")]
    [InlineData("P.replay(p);", "false", "Playing 0 stop off")]
    public void The_choice_for_live_and_the_state_at_now_are_never_apart(string before, string on, string expected)
    {
        var scripts = Stops().Run($"P.advance(p, 1); {before} P.setLive(p, {on});");
        Assert.Equal(expected, scripts.Text("at()"));
    }

    /// <summary>With Live on everything is seen, also a commit that has an older time than the newest one.</summary>
    [Theory]
    [InlineData("{ position: 20, live: true, unseen: [7, 8] }", "Live 20 now on 0")]
    [InlineData("{ live: false, unseen: [7, 8] }", "Paused 20 now off 2")]
    public void A_reload_at_now_with_live_on_counts_nothing(string how, string expected)
    {
        var scripts = Stops().Run($"P.open(p, p.model, {how}); P.advance(p, 1);");
        Assert.Equal(expected, scripts.Text("at() + ' ' + P.unseenSteps(p).length"));
    }

    /// <summary>"Now" is a place to go to. Only the command that switches Live on plays what nobody saw.</summary>
    [Theory]
    [InlineData("P.toNow(p)", "Live 25 now on 0")]
    [InlineData("P.goLive(p)", "Live 20 to now on 0")]
    public void Only_go_live_plays_the_counted_commits(string act, string expected)
    {
        var scripts = Stops().Run($"P.advance(p, 1); P.stopAt(p, 20); P.adopt(p, more(25)); var counted = P.advance(p, 2).unseen; {act};");
        Assert.Equal(5, scripts.Number("counted"));
        Assert.Equal(expected, scripts.Text("at() + ' ' + P.unseenSteps(p).length"));
    }

    /// <summary>The camera goes to the newest commit from Now, and to Now with Live off once. Nothing else of Live off moves it.</summary>
    [Fact]
    public void A_step_from_now_to_the_newest_commit_is_a_place_for_the_camera()
    {
        var scripts = Stops().Run("gmPlay(p, 0, 16, 5000); function goal() { var f = P.advance(p, 6000).focus; return f ? [f.first, f.last].join('-') : 'none'; }");
        Assert.Equal("19-20", scripts.Text("(P.previous(p), goal())"));
        scripts.Run("P.pause(p); P.toNow(p); P.pause(p); P.stopAt(p, 5); goal();");
        Assert.Equal("19-20", scripts.Text("(P.toNow(p), goal())"));
        Assert.Equal("none", scripts.Text("goal()"));
        Assert.Equal("Paused 20 now off", scripts.Text("at()"));
    }

    [Fact]
    public void Without_commits_now_is_the_one_stop_and_live_is_the_choice()
    {
        var scripts = Stops().Run("p = P.create({ speed: 2 });");
        Assert.Equal("Idle 0 stop on", scripts.Text("at()")); // not opened yet
        scripts.Run("P.open(p, more(0), { firstVisit: true }); P.advance(p, 0);");
        Assert.Equal("Idle 0 now on", scripts.Text("at()"));
        Assert.Equal("Idle 0 now off", scripts.Text("after(P.pause)"));
        Assert.Equal("Idle 0 now on", scripts.Text("after(P.play)"));
        Assert.Equal("Idle 0 now off", scripts.Text("(P.pause(p), P.previous(p), P.next(p), P.stopAt(p, 0), P.toNow(p), at())"));
        // With Live off the first commits are no story.
        Assert.Equal("Paused 3 now off 3", scripts.Text("(P.adopt(p, more(3)), at() + ' ' + p.unseen.size)"));
        Assert.Equal(0, scripts.Number("gmPlay(p, 0, 16, 20000).steps.length"));
        // And when all commits go it is Now again.
        Assert.Equal("Idle 0 now off", scripts.Text("(P.previous(p), P.adopt(p, more(0)), at())"));
    }
}
