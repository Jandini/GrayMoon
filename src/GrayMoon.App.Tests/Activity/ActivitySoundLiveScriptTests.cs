namespace GrayMoon.App.Tests.Activity;

/// <summary>The sound in Live: a small note for a save, the full voice for a commit, and an atmosphere that comes with the work and goes with it. BA-39.2, .7, .10 and .11.</summary>
[Trait("Category", "Slow")]
public sealed class ActivitySoundLiveScriptTests
{
    // The score: a branch at its live end. `saves`: 'modified 1/src/a.cs'. `commit`: a step of the branch arrives.
    private const string Score = """
        var mode, tuning, score, model = gmLoaded([1, 2, 3].map(function (id) { return gmStory([['A', 0, 20], ['A', 20, 35], ['D', 0, 4], ['M', 20, 22], ['M', 30, 31]].map(function (c, i) { return { sha: gmHex(id * 10 + i), at: 1000 * i + 100 * id, files: gmFiles(c[0], c[1], c[2]) }; }), id, 'r' + id); }));
        function begin(theme) { tuning = A.tuningOf(theme); score = A.prepare(model, gmSchedule(), tuning); }
        function gmSchedule() { var p = P.create({}); P.open(p, model, { position: 0 }); return p.schedule; }
        function answer(t, result, state, before) { return A.notesFor(score, Object.assign({ steps: [], position: model.stepCount, changed: false, settled: false }, result), { state: state || 'Live', atEnd: true, speed: 1, isPlaying: true }, gmRoom(0.1, tuning),
            (result.steps || []).map(function () { return 8000; }), { now: t, clock: 0, isReplay: false, before: before || 'Live' }); }
        function save(t, saves) { return answer(t, { saves: saves.map(function (s) { var at = s.indexOf(' '); return { key: s.slice(at + 1), kind: s.slice(0, at), x: 8000 }; }) }); }
        function commit(t, step) { return answer(t, { steps: [step], position: step + 1, changed: true }); }
        function small(a) { return a.notes.filter(function (n) { return n.kind === 'save'; }); }
        function many(count) { return gmRange(0, count).map(function (i) { return 'modified 1/src/f' + String(i).padStart(3, '0'); }); }
        begin('Glass');
        """;

    private static ActivityScripts Live(string theme = "Glass") => ActivitySoundScriptTests.Create().Run(Score).Run($"begin('{theme}');");

    [Theory]
    [InlineData("Glass")]
    [InlineData("Deep")]
    [InlineData("Sparse")]
    [InlineData("Blade")]
    public void A_file_has_its_own_note_in_the_scale_between_D5_and_D6(string theme)
    {
        var scripts = Live(theme).Run("""
            var tones = [], levels = [], again = 0;
            for (var i = 0; i < 60; i++) { var name = 'modified ' + (1 + i % 3) + '/src/f' + i, one = small(save(i * 60000, [name]))[0], two = small(save(i * 60000 + 40000, [name]))[0]; tones.push(one.frequency); levels.push(one.level); if (one.frequency !== two.frequency) again++; }
            var scale = theme === 'Blade' ? [0, 3, 5, 7, 10] : [0, 2, 4, 7, 9];
            function half(f) { return 12 * Math.log2(f / 440) + 7; } // from D4
            """.Replace("theme ===", $"'{theme}' ===", StringComparison.Ordinal));

        Assert.Equal(0, scripts.Number("again"));
        Assert.True(scripts.Is("tones.every(function (f) { var n = Math.round(half(f)); return Math.abs(half(f) - n) < 0.001 && n >= 12 && n <= 24 && scale.indexOf(n % 12) >= 0; })"), scripts.Text("tones.join()"));
        Assert.Equal(6, scripts.Number("new Set(tones).size"));
        Assert.True(scripts.Is("levels.every(function (l) { return Math.abs(l + 30) < 0.001; })"));
        // The same name in another repository is another file.
        Assert.True(scripts.Number("new Set(gmRange(1, 9).map(function (id) { return small(save(1e8 + id * 60000, ['modified ' + id + '/a']))[0].frequency; })).size") > 1);
    }

    [Fact]
    public void A_save_is_a_short_sine_a_new_file_is_brighter_and_a_deleted_one_an_octave_lower_and_dull()
    {
        var scripts = Live().Run("var plain = small(save(0, ['modified 1/a']))[0], added = small(save(60000, ['added 1/a']))[0], gone = small(save(120000, ['deleted 1/a']))[0];");

        Assert.Equal("sine 8 500 0 0 0", scripts.Text("[plain.wave, plain.attack, plain.decay, plain.partial, plain.fifth, plain.octave].join(' ')"));
        Assert.Equal(scripts.Number("Math.pow(10, -14 / 20)"), scripts.Number("added.partial"), 6);
        Assert.Equal(scripts.Number("plain.frequency"), scripts.Number("added.frequency"));
        Assert.Equal(scripts.Number("plain.frequency / 2"), scripts.Number("gone.frequency"), 6);
        Assert.Equal([5000, 1200], scripts.Get<int[]>("[plain.tone, gone.tone]"));
    }

    [Fact]
    public void Each_repeat_within_thirty_seconds_is_softer_down_to_a_floor_and_then_it_is_new_again()
    {
        var scripts = Live().Run("function at(t) { return Math.round(small(save(t, ['modified 1/a']))[0].level * 10) / 10; }");

        Assert.Equal([-30, -34, -38, -42, -42, -42], scripts.Get<double[]>("[0, 5000, 10000, 39000, 60000, 70000].map(at)"));
        Assert.Equal([-30, -34], scripts.Get<double[]>("[100001, 102000].map(at)"));
        // What is over is forgotten.
        scripts.Run("for (var i = 0; i < 500; i++) save(200000 + i * 1000, ['modified 1/f' + i]);");
        Assert.InRange(scripts.Number("score.memory.live.files.size"), 1, 32);
    }

    [Fact]
    public void Two_hundred_at_once_are_four_notes_one_after_the_other_and_each_softer()
    {
        var scripts = Live().Run("var notes = small(save(0, many(200).reverse())), first = many(4).map(function (n, i) { return small(save(100000 + i * 40000, [n]))[0].frequency; });");

        Assert.Equal([0, 90, 180, 270], scripts.Get<double[]>("notes.map(function (n) { return n.after; })"));
        Assert.Equal([-30, -33, -36, -39], scripts.Get<double[]>("notes.map(function (n) { return Math.round(n.level); })"));
        Assert.True(scripts.Is("notes.every(function (n, i) { return n.frequency === first[i]; })")); // the first four by path
    }

    [Fact]
    public void What_the_score_remembers_does_not_grow_with_the_saves()
    {
        var scripts = Live().Run("for (var i = 0; i < 2000; i++) save(i * 4000, ['modified 1/f' + i]); var m = score.memory;");

        Assert.InRange(scripts.Number("m.struck.length"), 1, 6);
        Assert.InRange(scripts.Number("Math.max(m.ringing.length, m.pads.length, m.live.saves.length, m.live.sung.length, m.live.files.size)"), 1, 20);
    }

    [Fact]
    public void A_minute_has_at_most_twenty_notes_and_a_second_at_most_two()
    {
        var scripts = Live().Run("var at = []; for (var i = 0; i < 300; i++) small(save(i * 600, ['modified 1/f' + i])).forEach(function (n) { at.push(i * 600 + n.after); }); var dense = []; for (i = 0; i < 9; i++) small(save(1e6 + i * 100, ['modified 1/g' + i])).forEach(function () { dense.push(i); });");

        Assert.InRange(scripts.Number("at.length"), 50, 60); // of 300 in three minutes
        Assert.True(scripts.Is("at.every(function (t) { return at.filter(function (u) { return u >= t && u < t + 60000; }).length <= 20 && at.filter(function (u) { return u >= t && u < t + 1000; }).length <= 2; })"), scripts.Text("at.join()"));
        Assert.Equal(2, scripts.Number("dense.length"));
        // Another burst when hardly anything is left of the minute.
        Assert.InRange(scripts.Number("small(save(180500, many(200))).length"), 0, 2);
    }

    [Fact]
    public void A_revert_and_a_moment_that_is_not_live_give_nothing()
    {
        var scripts = Live().Run("var nothing = [save(0, ['reverted 1/a']), answer(0, { saves: [] }), answer(0, { saves: [{ key: '1/a', kind: 'modified', x: 0 }] }, 'Paused', 'Live'), answer(0, { saves: [{ key: '1/a', kind: 'modified', x: 0 }] }, 'Playing', 'Playing')];");

        Assert.True(scripts.Is("nothing.every(function (a) { return a.notes.length === 0 && a.live === null && a.bed === null; })"), scripts.Text("JSON.stringify(nothing)"));
        // With others in a list it is only left out.
        Assert.Equal(1, scripts.Number("small(save(5000, ['reverted 1/a', 'modified 1/b'])).length"));
    }

    /// <summary>
    /// The notes of a commit in Live, or of one that a person goes on to by hand, as they were at 1x before the speeds changed (CTL-2): kind, frequency, level, attack and decay.
    /// The speed is of a replay only.
    /// </summary>
    [Theory]
    [InlineData("Glass", "Live", 2, new[] { "swell 146.832 -34 750 1500", "ornament 220 -24.221 5 350", "ornament 246.942 -24.221 5 350", "bell 293.665 -15.221 5 2030.19" })]
    [InlineData("Glass", "Live", 5, new[] { "swell 146.832 -34 750 1500", "ornament 246.942 -24.3432 5 350", "ornament 293.665 -24.3432 5 350", "bell 329.628 -15.3432 5 1973.19" })]
    [InlineData("Glass", "Live", 6, new[] { "swell 110 -34 750 1500", "bell 246.942 -15.89 5 1717.99", "ornament 164.814 -20.89 5 1717.99" })]
    [InlineData("Glass", "Paused", 2, new[] { "bell 293.665 -15.221 5 2030.19" })]
    [InlineData("Glass", "Paused", 5, new[] { "bell 329.628 -15.3432 5 1973.19" })]
    [InlineData("Glass", "Paused", 6, new[] { "bell 246.942 -15.89 5 1717.99" })]
    [InlineData("Blade", "Live", 2, new[] { "swell 97.9989 -34 1000 2000", "pad 146.832 -23.1308 449.532 3434.58" })]
    [InlineData("Blade", "Live", 5, new[] { "swell 97.9989 -34 1000 2000", "pad 261.626 -23.444 424.479 3277.99" })]
    [InlineData("Blade", "Live", 6, new[] { "swell 110 -34 1000 2000", "pad 195.998 -24.8462 312.303 2576.89" })]
    [InlineData("Blade", "Paused", 2, new[] { "pad 146.832 -23.1308 449.532 3434.58" })]
    [InlineData("Blade", "Paused", 5, new[] { "pad 261.626 -23.444 424.479 3277.99" })]
    [InlineData("Blade", "Paused", 6, new[] { "pad 195.998 -24.8462 312.303 2576.89" })]
    public void In_live_and_with_a_single_step_the_speed_changes_no_note(string theme, string state, int step, string[] notes)
    {
        var scripts = Live(theme).Run($$"""
            function at(speed) {
                begin('{{theme}}');
                return A.notesFor(score, { steps: [{{step}}], position: {{step}} + 1, changed: true, settled: false }, { state: '{{state}}', atEnd: false, speed: speed, isPlaying: {{(state == "Live" ? "true" : "false")}} }, gmRoom(0.1, tuning), [8000],
                    { now: 1e7, clock: 0, isReplay: false, before: '{{state}}' }).notes;
            }
            function shape(n) { return [n.kind].concat([n.frequency, n.level, n.attack, n.decay].map(function (v) { return Number(v.toPrecision(6)); })).join(' '); }
            var all = P.SPEEDS.map(at);
            """);

        Assert.All(scripts.Get<string[][]>("all.map(function (notes) { return notes.map(shape); })"), told => Assert.Equal(notes, told));
        Assert.True(scripts.Is("all.every(function (notes) { return notes.every(function (n) { return Object.keys(n).every(function (k) { return typeof n[k] !== 'number' || Number.isFinite(n[k]); }); }); })"));
    }

    [Theory]
    [InlineData("Glass")]
    [InlineData("Blade")]
    public void A_live_commit_has_the_notes_it_has_in_a_replay(string theme)
    {
        var scripts = Live(theme).Run("""
            function shape(n) { return [n.kind, n.wave, n.frequency.toFixed(3), n.level.toFixed(3), n.attack, n.decay.toFixed(1), n.after.toFixed(0), n.partial.toFixed(4), n.fifth.toFixed(4), n.tone.toFixed(1), n.sag, n.bend].join(' '); }
            function voices(a) { return a.notes.filter(function (n) { return n.kind !== 'swell'; }).map(shape); }
            var same = 0, kinds = new Set();
            gmRange(0, model.stepCount).forEach(function (s) {
                if (s === score.peak) return;
                begin(tuning.mode === 'Blade' ? 'Blade' : 'Glass');
                var start = score.schedule.start, alone = Object.assign({}, score, { schedule: { start: start.map(function (_, i) { return i * 60000; }) } });
                var replay = A.notesFor(alone, { steps: [s], position: s + 1, changed: true, settled: false }, { state: 'Playing', speed: 2, isPlaying: true }, gmRoom(0.1, tuning), [8000], { now: 1e7, clock: s * 60000, isReplay: true, before: 'Playing' });
                begin(tuning.mode === 'Blade' ? 'Blade' : 'Glass');
                var live = commit(1e7, s);
                if (voices(live).length > 0 && voices(live).join() === voices(replay).join()) same++;
                live.notes.forEach(function (n) { kinds.add(n.kind); });
            });
            var of = model.stepCount - (score.peak >= 0 ? 1 : 0);
            """);

        Assert.Equal(scripts.Number("of"), scripts.Number("same"));
        if (theme == "Glass") Assert.True(scripts.Is("kinds.has('ornament')"));
    }

    [Fact]
    public void A_commit_moves_the_bass_and_the_first_of_a_repository_arrives_and_there_is_one_in_two_seconds()
    {
        var scripts = Live().Run("""
            var steps = [0, 1, 2].map(function (r) { return Array.from(model.stepRepo).lastIndexOf(r); }), first = Array.from(model.stepRepo).indexOf(0);
            function told(a) { return a.notes.filter(function (n) { return n.kind === 'swell' || n.kind === 'bell' || n.kind === 'pad'; }).map(function (n) { return n.kind; }).join() + ' ' + score.mode.roots.indexOf(a.bed.root); }
            """);

        Assert.Equal("swell,bell 0", scripts.Text("told(commit(0, steps[0]))"));
        Assert.Equal("swell,bell 1", scripts.Text("told(commit(3000, steps[1]))"));
        Assert.Equal(" 0", scripts.Text("told(commit(4000, first))")); // too soon for a voice
        Assert.Equal("bell 0", scripts.Text("told(commit(6000, first))"));
        Assert.Equal(" 0", scripts.Text("(function () { var a = answer(8000, { saves: [{ key: '2/a', kind: 'modified', x: 0 }], position: first + 1 }); return told(a); })()")); // a save moves nothing
        // After a rest they arrive anew.
        Assert.Equal("swell,bell 1", scripts.Text("told(commit(60000, steps[1]))"));
    }

    [Fact]
    public void The_bed_comes_with_the_first_save_steps_back_in_long_work_and_goes_when_nothing_happens()
    {
        var scripts = Live().Run("var log = []; for (var t = 0; t <= 300000; t += 10000) log.push([t, save(t, ['modified 1/a']).live]); function at(t) { return log[t / 10000][1]; }");

        Assert.Equal("-36 4000 true", scripts.Text("[at(0).level, at(0).glide, at(0).isEntering].join(' ')"));
        Assert.Equal("-36 false", scripts.Text("[at(170000).level, at(170000).isEntering].join(' ')"));
        Assert.Equal("-44 60000 false", scripts.Text("[at(180000).level, at(180000).glide, at(180000).isEntering].join(' ')"));
        Assert.Equal(-44, scripts.Number("at(300000).level"));
        // Each of them says when it is over, if nothing comes.
        Assert.True(scripts.Is("log.every(function (l) { return l[1].restAfter === 45000 && l[1].fade === 8000; })"));
        Assert.True(scripts.Is("answer(310000, {}).live === null && answer(400000, {}).notes.length === 0"));
        // It is back at the first level only after a rest.
        Assert.Equal("-44", scripts.Text("'' + save(344000, ['modified 1/a']).live.level"));
        Assert.Equal("-36 true", scripts.Text("(function (l) { return l.level + ' ' + l.isEntering; })(save(389000, ['modified 1/a']).live)"));
    }

    [Theory]
    [InlineData("Glass")]
    [InlineData("Blade")]
    public void The_more_is_saved_the_brighter_is_the_bed_up_to_the_middle(string theme)
    {
        var scripts = Live(theme).Run("var one = save(0, ['modified 1/a']).bed.cutoff, more = save(10000, many(12)).bed.cutoff, most = save(20000, many(200)).bed.cutoff, later = save(60000 * 5, ['modified 1/a']).bed, half = Math.sqrt(tuning.bedDark * tuning.bedBright);");

        Assert.True(scripts.Is("tuning.bedDark <= one && one < more && more < most && later.cutoff === one"), scripts.Text("[one, more, most].join()"));
        Assert.Equal(scripts.Number("half"), scripts.Number("most"), 3);
        Assert.False(scripts.Is("later.isWide"));
    }

    [Fact]
    public void After_ten_minutes_of_rest_the_bed_enters_with_a_swell_and_after_two_it_does_not()
    {
        var scripts = Live().Run("function swells(a) { return a.notes.filter(function (n) { return n.kind === 'swell'; }).map(function (n) { return Math.round(n.level) + ' ' + score.mode.swells.indexOf(n.frequency); }).join(); } var root = model.stepRepo[model.stepCount - 1];");

        Assert.Equal(scripts.Text("'-34 ' + root"), scripts.Text("swells(save(0, ['modified 1/a']))"));
        Assert.Equal("", scripts.Text("swells(save(120000, ['modified 1/a']))"));
        Assert.Equal(scripts.Text("'-34 ' + root"), scripts.Text("swells(save(720000, ['modified 1/a']))"));
        // A commit has its own, and not two.
        Assert.Equal(scripts.Text("'-34 ' + root"), scripts.Text("swells(commit(1500000, model.stepCount - 1))"));
    }

    [Theory]
    [InlineData("Glass")]
    [InlineData("Deep")]
    [InlineData("Sparse")]
    [InlineData("Blade")]
    public void Saves_and_commits_together_stay_under_the_cap(string theme)
    {
        var scripts = Live(theme).Run("var all = []; for (var t = 0; t < 60000; t += 250) { var a = t % 2000 ? save(t, many(t % 3000 ? 1 : 200)) : commit(t, t / 2000 % model.stepCount); a.notes.forEach(function (n) { all.push(Object.assign({ t: t + n.after }, n)); }); }");

        Assert.InRange(scripts.Number("gmLoudest(all, tuning) - tuning.cap"), -30, 0.15);
    }

    // The player.

    private static ActivityScripts Playing() => ActivitySoundScriptTests.Create().Run(ActivitySoundScriptTests.Audio).Run("""
        function story(n) { return gmLoaded([gmStory(gmQuiet(n))]); }
        var page = gmPage(story(3), {}), sound = page.sound, layout = L.create(story(3), null); P.goLive(page.p); while (P.isRunning(page.p)) page.go(200);
        A.setOn(sound, true, page.p);
        // Files are saved. No frame comes with it but the one that shows the ring.
        function saved() { A.feed(sound, page.p, { steps: [], position: page.p.position, changed: false, settled: false, saves: Array.from(arguments).map(function (key) { return { key: key, kind: 'modified', x: 8000 }; }) }, P.status(page.p), layout, page.camera(), page.now); }
        // The person moves the map for a second.
        function pan() { for (var i = 0; i < 50; i++) { page.now += 20; gmRun(0.02); page.x += 200; A.move(sound, page.camera(), page.now); } }
        function rest(seconds) { page.now += 1000 * seconds; gmRun(seconds); }
        """).Run("gmRun(2);");

    [Fact]
    public void Live_is_silent_until_the_first_save_and_silent_and_asleep_after_the_last()
    {
        var scripts = Playing();
        Assert.Equal("suspended 0", scripts.Text("contexts[0].state + ' ' + sound.graph.voices.length"));

        scripts.Run("contexts[0].isBuilt = true; var kept = contexts[0].connected; saved('1/a');").Run("");
        Assert.Equal("running 2", scripts.Text("contexts[0].state + ' ' + sound.graph.voices.length")); // with the swell
        Assert.Equal(scripts.Number("Math.pow(10, (-36 - T.bedLevel) / 20)"), scripts.Number("gmLevel(sound.graph.bedGate.gain)"), 6);
        // It is timed by the clock of the audio: 45 s, a fade of 8 s, and the engine sleeps.
        Assert.InRange(scripts.Number("gmAt(sound.graph.gate.gain, contexts[0].currentTime + 44)"), 0.99, 1);
        Assert.InRange(scripts.Number("gmAt(sound.graph.gate.gain, contexts[0].currentTime + 52.9)"), 0, 0.001);
        scripts.Run("rest(52);");
        Assert.Equal("running", scripts.Text("contexts[0].state"));
        scripts.Run("rest(1.1);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        Assert.Equal(0, scripts.Number("sound.graph.voices.length + contexts[0].jumps"));
        Assert.Equal(scripts.Number("kept"), scripts.Number("contexts[0].connected"));
    }

    [Fact]
    public void Each_save_puts_the_end_off_and_after_a_rest_the_bed_comes_in_slowly_again()
    {
        var scripts = Playing().Run("for (var i = 0; i < 6; i++) { saved('1/a' + i); rest(40); }");
        Assert.Equal("running", scripts.Text("contexts[0].state"));

        scripts.Run("rest(20);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        scripts.Run("saved('1/b');").Run("var now = contexts[0].currentTime, bed = sound.graph.bedGate.gain, share = Math.pow(10, (-36 - T.bedLevel) / 20);");
        Assert.Equal("running", scripts.Text("contexts[0].state"));
        Assert.InRange(scripts.Number("gmAt(bed, now + 0.25) / share"), 0, 0.05);
        Assert.InRange(scripts.Number("gmAt(bed, now + 1.5) / share"), 0.3, 0.8);
        Assert.InRange(scripts.Number("gmAt(bed, now + 6) / share"), 0.95, 1);
    }

    [Fact]
    public void The_flight_is_heard_as_long_as_the_atmosphere_is_there()
    {
        var scripts = Playing().Run("var idle = contexts[0].all.length; pan();");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.flightGate.gain)"));

        scripts.Run("saved('1/a');").Run("var before = sound.graph.flight.gain.events.length; pan();");
        Assert.Equal(1, scripts.Number("gmLevel(sound.graph.flightGate.gain)"));
        Assert.True(scripts.Is("sound.flight.speed > 0.3"));

        scripts.Run("rest(60); var speed = JSON.stringify(sound.graph.flight.gain.events); pan();");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        Assert.True(scripts.Is("JSON.stringify(sound.graph.flight.gain.events) === speed"));
    }

    [Theory]
    [InlineData("P.pause(page.p); page.tick();")]
    [InlineData("P.pause(page.p); P.seek(page.p, 0); page.tick();")]
    [InlineData("A.setVisible(sound, false);")]
    public void Stopped_or_hidden_the_atmosphere_goes_within_eight_seconds(string act)
    {
        var scripts = Playing().Run("saved('1/a');").Run("rest(3);").Run(act);

        Assert.False(scripts.Is("gmIsHeard()"));
        scripts.Run("rest(8);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.gate.gain)"));
        // Hidden or stopped, a save is nothing.
        scripts.Run("saved('1/b');").Run("");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
    }

    [Fact]
    public void Back_in_live_after_the_view_was_hidden_the_next_save_brings_the_bed_in_anew()
    {
        var scripts = Playing().Run("saved('1/a');").Run("rest(3); A.setVisible(sound, false); rest(9); A.setVisible(sound, true);").Run("");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));

        scripts.Run("saved('1/b');").Run("var now = contexts[0].currentTime, share = Math.pow(10, (-36 - T.bedLevel) / 20);");
        Assert.Equal("running", scripts.Text("contexts[0].state"));
        Assert.InRange(scripts.Number("gmAt(sound.graph.bedGate.gain, now + 0.25) / share"), 0, 0.05);
        Assert.InRange(scripts.Number("gmAt(sound.graph.bedGate.gain, now + 8) / share"), 0.95, 1);
        Assert.Equal(1, scripts.Number("gmLevel(sound.graph.gate.gain) + gmLevel(sound.graph.flightGate.gain) - 1 + 1 - gmLevel(sound.graph.air.gain) + (sound.graph.resting ? 1 : 0)"));
    }

    /// <summary>The engine may take a while to wake. What was planned for Live is not heard when that is over by then.</summary>
    [Theory]
    [InlineData("P.pause(page.p); page.tick();")]
    [InlineData("P.pause(page.p); P.seek(page.p, 0); page.tick();")]
    public void Live_that_ends_while_the_engine_still_wakes_brings_no_bed(string act)
    {
        var scripts = Playing().Run("isSlow = true; saved('1/a'); page.now += 300;").Run(act).Run("contexts[0].finish();").Run("gmRun(1);");

        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.bedGate.gain) + sound.graph.voices.length"));
        scripts.Run("isSlow = false; rest(8);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
    }

    /// <summary>While everything fades the bed itself is still open, and a save opens the way out at once: the bed must not jump out behind it.</summary>
    [Theory]
    [InlineData(46)]
    [InlineData(48)]
    [InlineData(50)]
    [InlineData(52)]
    [InlineData(60)] // the engine sleeps
    public void A_save_during_the_fade_or_after_it_does_not_let_the_bed_jump_out(double seconds)
    {
        var scripts = Playing().Run("saved('1/a');").Run($$"""
            rest({{seconds}}); var g = sound.graph, ends = contexts[0].currentTime;
            function heard(gate, t) { return gmAt(g.gate.gain, t) * gmAt(gate.gain, t); }
            var bed = heard(g.bedGate, ends), flight = heard(g.flightGate, ends); saved('1/b');
            """).Run("var from = contexts[0].currentTime, most = 0, air = 0; for (var i = 0; i < 250; i++) { most = Math.max(most, heard(g.bedGate, from + i / 1000)); if (i < 15) air = Math.max(air, heard(g.flightGate, from + i / 1000)); } var share = Math.pow(10, (-36 - T.bedLevel) / 20);");

        Assert.InRange(scripts.Number("most / share"), 0, scripts.Number("bed / share") * 1.1 + 0.05);
        Assert.InRange(scripts.Number("air"), 0, scripts.Number("flight") * 1.1 + 0.05);
        Assert.InRange(scripts.Number("gmAt(g.bedGate.gain, from + 8) / share"), 0.95, 1);
        Assert.InRange(scripts.Number("gmAt(g.flightGate.gain, from + 3)"), 0.95, 1);
    }

    [Fact]
    public void After_a_long_time_of_work_and_a_look_elsewhere_the_bed_is_not_the_low_one_of_long_work()
    {
        var scripts = Playing().Run("for (var i = 0; i < 24; i++) { saved('1/a'); rest(10); }").Run("var low = Math.pow(10, (-44 - T.bedLevel) / 20), share = Math.pow(10, (-36 - T.bedLevel) / 20), before = gmLevel(sound.graph.bedGate.gain);");
        Assert.InRange(scripts.Number("before / low"), 0.95, 1.1);

        scripts.Run("A.setVisible(sound, false); rest(9); A.setVisible(sound, true); saved('1/b'); rest(10);").Run("");
        Assert.InRange(scripts.Number("gmLevel(sound.graph.bedGate.gain) / share"), 0.95, 1);
    }

    /// <summary>The end of a replay plans that the flight goes. What happens in Live before that takes it back.</summary>
    [Fact]
    public void A_save_soon_after_the_end_of_a_replay_keeps_the_flight()
    {
        var scripts = Playing().Run("P.replay(page.p); page.tick(); A.start(sound, page.p);").Run("while (sound.isReplay) page.go(20); page.go(1000);");
        Assert.Equal("Live", scripts.Text("P.status(page.p).state"));
        Assert.InRange(scripts.Number("gmAt(sound.graph.flightGate.gain, contexts[0].currentTime + 8)"), 0, 0.01); // planned

        scripts.Run("saved('1/a');").Run("var now = contexts[0].currentTime, share = Math.pow(10, (-36 - T.bedLevel) / 20);");
        Assert.InRange(scripts.Number("gmAt(sound.graph.flightGate.gain, now + 8)"), 0.99, 1);
        Assert.InRange(scripts.Number("gmAt(sound.graph.bedGate.gain, now + 8) / share"), 0.95, 1);
        Assert.InRange(scripts.Number("gmAt(sound.graph.gate.gain, now + 8)"), 0.99, 1);
    }

    [Fact]
    public void A_replay_after_live_has_the_whole_bed()
    {
        var scripts = Playing().Run("saved('1/a');").Run("rest(3); P.replay(page.p); page.tick(); A.start(sound, page.p);").Run("page.go(2000);");

        Assert.Equal(1, scripts.Number("gmLevel(sound.graph.bedGate.gain)"));
        Assert.True(scripts.Is("sound.isReplay && gmIsHeard() && sound.graph.resting === null"));
    }

    // The map, with made-up files that are saved.

    private static HostScripts Map() => ActivitySoundHostScriptTests.Host().Run("""
        server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; });
        var lists = {}, versions = 10, entries = {}, S = window.grayMoonActivity.scene, told = [], fedSaves = [], rings = [], tellSaves = Sound.feed, scenes = null;
        Sound.feed = function (s, p, result) { if (result.saves) fedSaves.push({ at: world.now, saves: result.saves.map(function (x) { return x.kind + ' ' + x.key; }) }); return tellSaves.apply(null, arguments); };
        var touched = S.touch; S.touch = function (scene) { scenes = scene; return touched.apply(null, arguments); };
        server.change = function (url) { var id = /activity\/pending\/(\d+)$/.exec(url); return !id ? null : { status: 200, body: lists[id[1]] }; };
        // 'M src/api.cs' is saved; '- src/api.cs' is thrown away; 'S src/api.cs' is only staged.
        function save(id, files) {
            var own = entries[id] = entries[id] || new Map(), version = String(++versions);
            files.forEach(function (f) { var path = f.slice(2); if (f[0] === '-') own.delete(path); else if (f[0] === 'S') own.set(path, Object.assign({}, own.get(path), { isStaged: true })); else own.set(path, { path: path, oldPath: null, kind: f[0], isStaged: false, isChanged: true, isConflicted: false, stamp: version }); });
            lists[id] = { contextId: 1, repositoryId: id, state: 'Known', version: version, headSha: [null, 'api', 'web', 'lib'][id] + 5, count: own.size, entries: Array.from(own.values()) };
            host.setPending([1, 2, 3].filter(function (i) { return lists[i]; }).map(function (i) { return { repositoryId: i, count: lists[i].count, state: 'Known', version: lists[i].version }; }));
        }
        function heardSaves() { return fedSaves.map(function (f) { return f.saves.join('+'); }).join(' | '); }
        function engine() { return contexts.length ? contexts[contexts.length - 1].state : 'none'; }
        /** The bells that ring, and what the score planned: the notes of saves, and whether a commit had its voice. */
        function bells() { return sound.graph ? sound.graph.voices.filter(function (v) { return v.isBell; }).length : 0; }
        function planned() { var m = sound.score && sound.score.memory; return m ? m.live.sung.length + ' ' + (m.liveAt > 0) : 'nothing'; }
        /** A new Feature: the first commit is the one of api, and more can follow. */
        function gmFirst(generation, count) { var data = gmData(generation, ['api', 'web', 'lib'].map(function (name, i) { return { id: i + 1, name: name, commits: gmRange(0, i ? 0 : count).map(function (c) { return { sha: name + c, at: 1000 * (c + 1), files: ['M src/api.cs'] }; }) }; })); data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; }); return data; }
        """);

    private static HostScripts Host() => Map().Open().Run("host.setSpeed(2); host.goLive();").Go(60000).Run("save(1, ['M src/api.cs']); save(2, ['M src/web.cs']); save(3, ['M src/lib.cs']);").Go(8000).Run("host.setSound(true); fedSaves = [];").Go(1000).Run("gmRun(2); fedSaves = [];");

    [Fact]
    public void A_save_is_heard_when_its_ring_begins_also_the_one_that_waits()
    {
        var host = Host();
        Assert.Equal("suspended 0", host.Text("engine() + ' ' + world.frames.size"));
        host.Run("var began = []; function look() { scenes.live.forEach(function (p) { if (p.isSaved && p.start !== null && p.start <= world.now && began.indexOf(p) < 0) { began.push(p); rings.push(world.now); } }); } save(1, ['M src/api.cs']);");
        for (var i = 0; i < 30; i++) host.Go(16).Run("look();");
        host.Run("save(1, ['M src/api.cs']);"); // inside two seconds
        for (var i = 0; i < 300; i++) host.Go(16).Run("look();");

        Assert.Equal("modified 1/src/api.cs | modified 1/src/api.cs", host.Text("heardSaves()"));
        Assert.Equal(2, host.Number("rings.length"));
        Assert.True(host.Is("rings.every(function (t, i) { return Math.abs(t - fedSaves[i].at) <= 16; }) && rings[1] - rings[0] >= 2000"), host.Text("JSON.stringify([rings, fedSaves])"));
        Assert.Equal("running", host.Text("engine()"));
    }

    [Fact]
    public void The_kind_of_the_change_is_told_and_a_revert_and_the_staging_are_nothing()
    {
        var host = Host().Run("save(1, ['A docs/new.md']);").Go(6000).Run("save(2, ['D src/web.cs']);").Go(6000);
        Assert.Equal("added 1/docs | deleted 2/src/web.cs", host.Text("heardSaves().replace('docs/new.md', 'docs')"));

        host.Run("fedSaves = []; var before = sound.graph.voices.length; save(1, ['S src/api.cs']);").Go(4000).Run("save(3, ['- src/lib.cs']);").Go(4000);
        Assert.DoesNotContain("modified", host.Text("heardSaves()"));
        Assert.DoesNotContain("deleted", host.Text("heardSaves()"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("motion.matches = true; motion.fire('change', { matches: true });")] // no ring: the mark is there at once
    public void A_burst_is_one_list_and_at_most_the_rings_of_a_repository(string before)
    {
        var host = Host().Run(before).Go(500).Run("save(1, Array.from({ length: 200 }, function (_, i) { return 'A gen/d' + String(i % 40).padStart(2, '0') + '/f' + i + '.cs'; }));").Go(6000);

        Assert.Equal(1, host.Number("fedSaves.length"));
        Assert.InRange(host.Number("fedSaves[0].saves.length"), 1, 24);
        Assert.True(host.Is("fedSaves[0].saves.every(function (s) { return s.indexOf('added 1/') === 0; })"), host.Text("heardSaves()"));
    }

    [Fact]
    public void At_an_earlier_commit_and_while_the_page_is_hidden_no_save_is_told_also_not_afterwards()
    {
        var host = Host().Run("host.previous();").Go(3000).Run("fedSaves = []; save(1, ['M src/api.cs']);").Go(4000).Run("host.goLive();").Go(6000);
        Assert.Equal("", host.Text("heardSaves()"));

        host.Run("page.hidden = true; page.fire('visibilitychange'); save(2, ['M src/web.cs']);").Go(4000).Run("page.hidden = false; page.fire('visibilitychange');").Go(6000);
        Assert.Equal("", host.Text("heardSaves()"));
        host.Run("save(2, ['M src/web.cs']);").Go(4000);
        Assert.Equal("modified 2/src/web.cs", host.Text("heardSaves()"));
    }

    // A branch without commits: the usual start of the work in a new Feature. The map is Live there, and so is the ear.

    /// <summary>`isKnown`: the person had the map open before, so that the first commit is not a story that plays from the start.</summary>
    private static HostScripts New(bool isKnown = false) => Map().Run("server.data = gmFirst('g1', 0);").Open().Run("host.setSpeed(2);" + (isKnown ? " host.dispose(); gmMount();" : "")).Go(400).Run("save(1, []); save(2, []); save(3, []);").Go(400).Run("host.setSound(true);").Go(1000).Run("gmRun(2); fedSaves = [];");

    [Fact]
    public void Without_commits_a_save_is_heard_as_in_live_and_afterwards_the_engine_sleeps()
    {
        var host = New();
        Assert.Equal("Idle suspended 0", host.Text("[last().playback.state, engine(), bells()].join(' ')"));

        host.Run("save(1, ['M src/api.cs']);").Go(3000);
        Assert.Equal("modified 1/src/api.cs", host.Text("heardSaves()"));
        Assert.Equal("running 1 1 false", host.Text("[engine(), bells(), planned()].join(' ')"));

        host.Go(70000).Run("gmRun(73);");
        Assert.Equal("suspended", host.Text("engine()"));
        Assert.Equal(0, host.Number("world.frames.size"));
        Assert.Equal(0, host.Number("world.timers.size"));
        Assert.Equal("", host.Text("world.warnings.join()"));
    }

    [Fact]
    public void Without_commits_the_files_that_are_there_at_the_opening_are_silent()
    {
        var host = Map().Run("server.data = gmFirst('g1', 0);").Run("stored.set('graymoon.activity.v1.sound', '1');").Run("gmMount(); save(1, ['M src/api.cs', 'A src/new.cs']);").Go(100).Run("page.fire('pointerup', { target: parts.stage });").Go(4000).Run("gmRun(2);");

        Assert.Equal("Idle suspended 0", host.Text("[last().playback.state, engine(), bells()].join(' ')"));
        Assert.Equal("", host.Text("heardSaves()"));
        host.Run("save(1, ['M src/api.cs']);").Go(3000);
        Assert.Equal("1", host.Text("String(bells())"));
    }

    /// <summary>At the first visit the playback goes from Idle over Playing to Live, and at a later one at once.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_first_commit_is_heard_once_as_a_live_commit_is_and_the_atmosphere_goes_on(bool isKnown)
    {
        // What a commit sounds like in a branch that has some.
        var usual = Map().Run("server.data = gmFirst('g1', 1);").Open().Run("host.setSpeed(2); host.goLive(); save(1, []); save(2, []); save(3, []);").Go(60000).Run("host.setSound(true);").Go(1000).Run("gmRun(2); save(1, ['M src/other.cs']);").Go(3000).Run("gmRun(4); server.data = gmFirst('g2', 2); host.load();").Go(1500);
        Assert.Equal("1 true", usual.Text("planned()"));

        var host = New(isKnown).Run("save(1, ['M src/other.cs']);").Go(3000).Run("gmRun(4); var since = sound.score.memory.live.since; server.data = gmFirst('g2', 1); host.load();").Go(1500);
        Assert.Equal("1 true", host.Text("planned()"));
        Assert.Equal(usual.Number("bells()"), host.Number("bells()"));
        Assert.True(host.Number("bells()") > 0);
        Assert.True(host.Is("engine() === 'running' && sound.score.memory.live.since === since && !sound.isReplay"));

        // Not once more on the way to Live, and the next one is an ordinary one.
        host.Run("var at = sound.score.memory.liveAt;").Go(8000);
        Assert.Equal("Live", host.Text("last().playback.state"));
        Assert.True(host.Is("sound.score.memory.liveAt === at"));
        host.Run("server.data = gmFirst('g3', 2); host.load();").Go(1500);
        Assert.True(host.Is("sound.score.memory.liveAt > at"));
        Assert.Equal("", host.Text("world.warnings.join()"));
    }

    /// <summary>What is made up for was not made just now.</summary>
    [Fact]
    public void Commits_that_were_not_made_just_now_are_silent_in_it()
    {
        var host = Map().Run("server.data = gmFirst('g1', 0);").Open().Run("host.setSpeed(2); host.setSound(true);").Go(1000)
            .Run("gmRun(2); page.hidden = true; page.fire('visibilitychange'); server.data = gmFirst('g2', 1); host.load(); page.hidden = false; page.fire('visibilitychange');").Go(9000);

        Assert.Equal("Live 0", host.Text("last().playback.state + ' ' + bells()"));
        Assert.True(host.Is("last().stepCount > 0 && engine() === 'suspended'"), host.Text("engine()"));
    }

    /// <summary>A history that is read for the first time after the map opened is the story of a first visit, and is heard as one.</summary>
    [Fact]
    public void A_history_that_is_read_for_the_first_time_is_heard_as_a_story()
    {
        var host = Map().Run("server.data = gmFirst('g1', 0); server.data.manifest.repositories[0].state = 'Failed';").Open().Run("host.setSpeed(2); host.setSound(true);").Go(1000)
            .Run("gmRun(2); server.data = gmFirst('g2', 9); host.load();").Go(1500);

        Assert.True(host.Is("last().playback.state === 'Playing' && sound.isReplay && engine() === 'running'"), host.Text("last().playback.state + ' ' + engine()"));
        host.Go(8000);
        Assert.Equal("Live", host.Text("last().playback.state"));
        Assert.True(host.Number("bells()") > 0);
    }

    [Fact]
    public void Paused_on_the_way_the_first_commit_is_the_end_of_the_atmosphere()
    {
        var host = New().Run("save(1, ['M src/other.cs']);").Go(3000).Run("server.data = gmFirst('g2', 3); host.load();").Go(300).Run("host.pause(); gmRun(9);").Go(300);

        Assert.Equal("Paused suspended", host.Text("last().playback.state + ' ' + engine()"));
    }

    /// <summary>With Live off both are there at once and nobody hears them; with Live on they are heard.</summary>
    [Theory]
    [InlineData("host.pause();", false)]
    [InlineData("", true)]
    public void At_now_with_live_off_a_save_and_a_commit_are_silent(string live, bool isHeard)
    {
        var host = Map().Run("server.data = gmFirst('g1', 2);").Open().Run("host.setSpeed(2); host.goLive(); save(1, []); save(2, []); save(3, []);").Go(60000).Run("host.setSound(true);").Go(1000).Run("gmRun(2);").Run(live)
            .Go(1000).Run("var told = []; gmRun(4); save(1, ['M src/api.cs']);").Go(3000);
        Assert.Equal(isHeard, host.Text("heardSaves()") != "");
        host.Run("fedSaves = []; gmRun(70);").Go(65000).Run("gmRun(140); var was = bells(), liveAt = sound.score ? sound.score.memory.liveAt : 0; server.data = gmFirst('g2', 3); host.load();").Go(1500);
        Assert.Equal(3, host.Number("last().stepCount"));
        Assert.Equal(isHeard, host.Is("bells() > was && sound.score.memory.liveAt > liveAt"));
        Assert.Equal(isHeard, host.Is("engine() === 'running'"));
    }

    [Fact]
    public void At_rest_there_is_no_frame_no_timer_and_no_engine()
    {
        var host = Host().Run("save(1, ['M src/api.cs']);").Go(3000);
        Assert.Equal("running", host.Text("engine()"));
        // What the map has of its own is over after its minute of fresh files.
        host.Go(70000).Run("gmRun(73);");

        Assert.Equal("suspended", host.Text("engine()"));
        Assert.Equal(0, host.Number("world.frames.size"));
        Assert.Equal(0, host.Number("world.timers.size"));
        // Nothing of it needs a frame of the map: with the sound off there are as many draws.
        host.Run("var draws = drawing.draws; told = [];").Go(20000);
        Assert.Equal(0, host.Number("drawing.draws - draws + told.length"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("motion.matches = true; motion.fire('change', { matches: true });")]
    public void Switched_on_during_a_ring_the_saves_before_it_are_not_told(string before)
    {
        var host = Host().Run(before).Run("host.setSound(false);").Go(500).Run("fedSaves = []; save(1, ['M src/api.cs']);").Go(3000).Run("host.setSound(true);").Go(3000).Run("save(2, ['M src/web.cs']);").Go(3000);
        Assert.Equal("modified 2/src/web.cs", host.Text("heardSaves()"));
    }

    [Fact]
    public void Live_that_is_kept_over_a_reload_is_silent_until_a_press()
    {
        var host = Host().Run("host.dispose(); contexts = []; gmMount(1);").Go(2000).Run("host.goLive();").Go(60000).Run("lists = {}; entries = {}; save(1, ['M src/api.cs']);").Go(4000).Run("save(1, ['M src/api.cs']);").Go(4000);
        Assert.Equal(0, host.Number("contexts.length"));

        host.Run("isRefused = true; page.fire('pointerup', { target: parts.stage });").Go(100);
        Assert.Equal("The browser has not started the sound yet.", host.Text("last().soundProblem"));
        host.Run("isRefused = false; page.fire('pointerup', { target: parts.stage });").Go(100).Run("save(1, ['M src/api.cs']);").Go(4000);
        Assert.Equal("", host.Text("last().soundProblem"));
        Assert.Equal("running", host.Text("engine()"));
    }
}
