using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// What the replay of a story sounds like (<c>activity-sound.js</c>, BA-39): the notes, the flight and when the engine runs. Nothing here makes a sound:
/// the score is numbers, and the player gets an engine of the test that writes down what it is asked for.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ActivitySoundScriptTests
{
    private const string Helpers = """
        var A = window.grayMoonActivity.sound, T = A.TUNING, size = { width: 1600, height: 900 }, world = { left: 0, top: 0, right: 16000, bottom: 9000 };

        // A commit whose bell has the degree n % 5 of the scale.
        function gmHex(n) { return n.toString(16).padStart(8, '0') + '00000000000000000000000000000000'; }
        function gmFiles(sign, from, to) { return gmRange(from, to).map(function (i) { return sign + ' src/f' + i; }); }
        // Commits that only change one file that is there, but the ones that are given.
        function gmQuiet(count, others, every) { return gmRange(0, count).map(function (i) { return Object.assign({ sha: gmHex(i + 7), at: i * (every || 1000), files: [(i ? 'M' : 'A') + ' src/f0'] }, others && others[i]); }); }
        function gmFlags(model, flags) { Object.keys(flags).forEach(function (s) { model.stepFlags[s] = flags[s]; }); return model; }

        function gmSight(cx, k) { return { cx: cx, cy: 4500, k: k || 0.1 }; }
        function gmRoom(k, tuning) { return A.flightFor(A.createFlight(tuning), gmSight(8000, k), size, world, 0).room; }

        // The replay of a story as the page runs it. o: { speed, frame, tuning, places (world x by repository), isReplay, playback }. notes have the time they begin at.
        function gmSound(model, o) {
            o = o || {};
            var p = P.create(o.playback || {}), notes = [], beds = [], t = 0, room = gmRoom(0.1, o.tuning), struck = [], before = '';
            P.setSpeed(p, o.speed || 2); // the one at which a bell rings as long as it does by itself, with time for its ornaments
            P.open(p, model, { firstVisit: true });
            var score = A.prepare(model, p.schedule, o.tuning);
            for (; t < 600000 && P.isRunning(p); t += o.frame || 16) {
                var r = P.advance(p, t), status = P.status(p), answer = A.notesFor(score, r, status, room, r.steps.map(function (s) { return o.places ? o.places[model.stepRepo[s]] : 8000; }), { now: t, clock: p.clock, isReplay: o.isReplay !== false, before: before });
                before = status.state;
                answer.notes.forEach(function (n) { notes.push(Object.assign({ t: t + n.after, steps: r.steps }, n)); });
                if (answer.bed) beds.push(Object.assign({ t: t, steps: r.steps }, answer.bed));
                r.steps.forEach(function (s) { struck.push([t, s]); });
            }
            return { notes: notes, beds: beds, steps: struck, score: score, playback: p, room: room };
        }
        function gmKind(run, kind) { return run.notes.filter(function (n) { return n.kind === kind; }); }
        function gmTones(run) { return run.notes.reduce(function (all, n) { return all.concat([n.frequency], n.fifth > 0 ? [n.below] : [], n.octave > 0 ? [n.lower] : []); }, []); }
        function gmIsInScale(f) { var n = Math.round(12 * Math.log2(f / 440)) + 7; return Math.abs(440 * Math.pow(2, (n - 7) / 12) - f) < 0.01 && [0, 2, 4, 7, 9].indexOf((n % 12 + 12) % 12) >= 0; }
        function gmIs(f, hertz) { return Math.abs(f - hertz) < 0.1; }

        // The most of all notes together, in dBFS, as the player lets them rise and fall, with bed and flight at their loudest.
        function gmLoudest(notes, tuning) {
            function at(time) { return notes.reduce(function (sum, n) { var s = time - n.t; return sum + (s < 0 ? 0 : Math.pow(10, n.level / 20) * (s < n.attack ? s / n.attack : Math.pow(10, -3 * (s - n.attack) / n.decay))); }, 0); }
            var most = 0;
            notes.forEach(function (n) { most = Math.max(most, at(n.t + n.attack), at(n.t + n.attack / 2)); });
            return 20 * Math.log10(most + [tuning.bedLevel + tuning.bedFar, tuning.flightTop, tuning.settleLevel].concat(tuning.humTop === null ? [] : [tuning.humTop]).reduce(function (sum, level) { return sum + Math.pow(10, level / 20); }, 0));
        }

        // A flight: view(t) is where the camera is at t ms. Returns every answer with its time.
        function gmFlight(view, ms, frame) { var state = A.createFlight(), log = []; for (var t = 0; t <= ms; t += frame || 16) log.push(Object.assign({ t: t }, A.flightFor(state, view(t), size, world, t))); return log; }
        // To the right at a share of the camera's limit, from `from` to `to` ms.
        function gmWay(t, from, to, share) { return Math.max(0, Math.min(t, to) - from) / 1000 * C.PAN_LIMIT * share * 1600 / 0.1; }
        function gmPan(share, from, to) { return function (t) { return gmSight(gmWay(t, from, to, share)); }; }
        """;

    // The cap holds in the time of the story. A note begins with the frame after its commit, so in the ear two of them can be nearer by one frame: dB.
    private const double Frame = 0.25;

    internal static ActivityScripts Create() =>
        PlaybackScripts.Create()
            .Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-sound.js")))
            .Run(Helpers);

    // The bells.

    [Fact]
    public void The_same_history_gives_the_same_notes()
    {
        var scripts = Create().Run("""
            function run(frame) { return gmSound(gmLoaded([gmStory(gmQuiet(20, { 5: { files: gmFiles('A', 1, 40) } })), gmStory(gmQuiet(9), 2, 'web')]), { frame: frame }).notes; }
            var a = run(16), b = run(16), slow = run(50);
            function told(notes) { return notes.map(function (n) { return [n.kind, n.frequency, n.decay]; }); }
            """);

        Assert.True(scripts.Number("a.length") > 25);
        Assert.True(scripts.Is("JSON.stringify(a) === JSON.stringify(b)"));
        Assert.True(scripts.Is("JSON.stringify(told(a)) === JSON.stringify(told(slow))"), "The frame rate changed a note.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Glass")]
    [InlineData("Deep")]
    [InlineData("Sparse")]
    public void Every_bell_is_in_the_scale_and_the_two_notes_that_are_held_back_come_once(string preset)
    {
        // Every degree in both octaves, as each kind of commit: also those that an octave lower would be the held back F#3.
        var scripts = Create().Run($$"""
            var tuning = A.tuningOf('{{preset}}'), signs = ['A', 'M', 'D'], lists = [1, 2].map(function (id) { return gmStory(gmRange(0, 41).map(function (i) {
                return { sha: gmHex(i), at: i * 1000 * id, files: i === 40 ? gmFiles('A', 1000, id === 1 ? 1600 : 1001) : gmFiles(signs[i % 3], i * 100, i * 100 + (i % 4 === 3 ? 90 : 1 + i % 5)) }; }), id, 'r' + id); });
            var model = gmFlags(gmLoaded(lists), { 11: 1, 12: 1, 13: 1, 14: 1, 15: 1, 16: 1, 17: 1, 18: 3 }), run = gmSound(model, { tuning: tuning });
            var bells = run.notes.filter(function (n) { return n.kind === 'bell' || n.kind === 'ornament'; }), tones = gmTones(run), wrong = gmTones({ notes: bells }).filter(function (f) { return !gmIsInScale(f); });
            """);

        Assert.Equal([], scripts.Get<double[]>("wrong"));
        Assert.True(scripts.Number("bells.length") >= 82);
        Assert.Equal(1, scripts.Number("tones.filter(function (f) { return gmIs(f, 830.6); }).length"));
        Assert.Equal("peak", scripts.Text("run.notes.filter(function (n) { return gmIs(n.frequency, 830.6); })[0].kind"));
        Assert.Equal(1, scripts.Number("tones.filter(function (f) { return gmIs(f, 185); }).length"));
        Assert.Equal("final", scripts.Text("run.notes.filter(function (n) { return gmIs(n.frequency, 185); })[0].kind"));
        Assert.False(scripts.Is("run.beds.some(function (b) { return gmIs(b.root, 185); })"));
    }

    /// <summary>
    /// What the presets without a mode of their own sound like, before there was one (BA-39.14): every note and every order for the bed of a story with each kind of commit, and a flight.
    /// The file is written by hand from `gmRecorded`, and only when these presets are to sound otherwise.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("Glass")]
    [InlineData("Deep")]
    [InlineData("Sparse")]
    public void The_presets_of_before_sound_as_they_did_to_the_note(string preset)
    {
        var recorded = File.ReadAllLines(Path.Combine(ConventionSource.AppDirectory, "..", "GrayMoon.App.Tests", "TestAssets", "activity-sound-notes.txt"))
            .SkipWhile(l => l != $"[{preset}]").Skip(1).TakeWhile(l => !l.StartsWith('[')).ToArray();

        Assert.True(recorded.Length > 60);
        Assert.Equal(recorded, Create().Run(Recorded).Get<string[]>($"gmRecorded('{preset}')"));
    }

    private const string Recorded = """
        function gmRecorded(preset) {
            var tuning = A.tuningOf(preset), lines = [], signs = 'AMMDA', lists = gmRange(1, 5).map(function (id) { return gmStory(gmRange(0, 9).map(function (i) {
                var size = i % 4 === 3 ? 90 : 1 + (i * id) % 7, isLargest = id === 2 && i === 5;
                return { sha: gmHex(i * 3 + id), at: i * 4000 + id * (i % 2 ? 300 : 900), files: isLargest ? gmFiles('A', 2000, 2700) : gmFiles(i ? signs[(i + id) % 5] : 'A', i * 40, i * 40 + size) }; }), id, 'r' + id); });
            var model = gmFlags(gmLoaded(lists), { 9: 1, 14: 1, 22: 3, 30: 1 });
            // Six digits, so that another machine with another last bit writes the same.
            function write(name, values) { lines.push(name + ' ' + values.map(function (v) { return typeof v === 'number' ? Number(v.toPrecision(6)) : v; }).join(' ')); }
            [2, 8].forEach(function (speed) {
                var run = gmSound(model, { speed: speed, tuning: tuning, places: [2000, 6000, 10000, 14000] }), last = '';
                run.score.steps.forEach(function (s, i) { write('step', [s.index, s.kind, s.weight, s.warmth, s.root, s.isFirst, run.score.density[i]]); });
                run.notes.forEach(function (n) { write(n.kind, [n.t, n.frequency, n.level, n.attack, n.decay, n.pan, n.partial, n.fifth, n.below, n.octave, n.lower, n.tone]); });
                run.beds.forEach(function (b) { var now = [b.root, b.cutoff, b.isWide, b.level]; if (now.join() === last) return; last = now.join(); write('bed', [b.t].concat(now)); });
            });
            var state = A.createFlight(tuning);
            for (var t = 0; t < 6000; t += 50) { var f = A.flightFor(state, { cx: gmWay(t, 500, 2500, 0.9), cy: 4500, k: 0.1 * Math.exp(Math.max(0, t - 3000) / 1500) }, size, world, t), r = f.room; if (t % 250 === 0 || f.settle) write('flight', [t, f.level, f.cutoff, f.pan, f.settle, r.wet, r.dry, r.tone, r.bed, r.width]); }
            return lines;
        }
        """;

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void Only_a_commit_four_times_the_median_is_the_peak(int size, bool isPeak)
    {
        var scripts = Create().Run($$"""
            var plain = gmSound(gmLoaded([gmStory(gmRange(0, 9).map(function (i) { return { sha: gmHex(i), files: gmRange(0, i === 6 ? {{size}} : 1).map(function (f) { return 'M src/f' + f; }) }; }))]));
            """);

        Assert.Equal(isPeak ? 6 : -1, scripts.Number("plain.score.peak"));
        Assert.Equal(isPeak ? 1 : 0, scripts.Number("gmKind(plain, 'peak').length"));
        Assert.Equal(isPeak ? 3 : 0, scripts.Number("gmKind(plain, 'bloom').length"));
    }

    [Fact]
    public void Of_two_equally_large_commits_the_last_one_is_the_peak() =>
        Assert.Equal(7, Create().Run("var run = gmSound(gmLoaded([gmStory(gmQuiet(9, { 3: { files: gmFiles('A', 100, 150) }, 7: { files: gmFiles('A', 200, 250) } }))]));").Number("run.score.peak"));

    [Fact]
    public void A_commit_with_five_thousand_files_is_one_voice()
    {
        // The second one of two such commits is the peak; the first is a bell like every other, a longer one with the octave below.
        var scripts = Create().Run("""
            var run = gmSound(gmLoaded([gmStory(gmQuiet(9, { 3: { files: gmFiles('M', 0, 5000) }, 7: { files: gmFiles('M', 0, 5000) } }))]));
            var large = run.notes.filter(function (n) { return n.steps.indexOf(3) >= 0; }), peak = run.notes.filter(function (n) { return n.steps.indexOf(7) >= 0; });
            """);

        Assert.Equal(["bell"], scripts.Get<string[]>("large.map(function (n) { return n.kind; })"));
        Assert.True(scripts.Is("large[0].octave > 0 && gmIs(large[0].lower * 2, large[0].frequency) && large[0].decay === T.bellLong"));
        Assert.True(scripts.Is("run.notes.filter(function (n) { return n.kind === 'bell'; }).every(function (n) { return n.level <= T.bellLoud; })"));
        Assert.Equal(["peak", "bloom", "bloom", "bloom"], scripts.Get<string[]>("peak.map(function (n) { return n.kind; })"));
        Assert.True(scripts.Is("run.notes.every(function (n) { return [n.partial, n.fifth, n.octave].filter(function (v) { return v > 0; }).length <= 2; })"), "A voice has more than three oscillators.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Glass")]
    [InlineData("Deep")]
    [InlineData("Blade")]
    public void Many_commits_in_a_second_are_at_most_six_notes_and_stay_under_the_cap(string preset)
    {
        // 600 commits run at the highest speed: about 35 a second.
        var scripts = Create().Run($$"""
            var tuning = A.tuningOf('{{preset}}'), run = gmSound(gmLoaded([gmStory(gmQuiet(600, { 400: { files: gmFiles('A', 100, 300) } }, 60))], gmRange(0, 600).map(function (s) { return Math.floor(s / 10); })), { speed: 8, tuning: tuning });
            var notes = run.notes.filter(function (n) { return ['bell', 'ornament', 'peak', 'pad'].indexOf(n.kind) >= 0; }), most = 0, commits = 0;
            notes.forEach(function (n) { most = Math.max(most, notes.filter(function (o) { return o.t >= n.t && o.t < n.t + 1000; }).length); });
            run.steps.forEach(function (s) { commits = Math.max(commits, run.steps.filter(function (o) { return o[0] >= s[0] && o[0] < s[0] + 1000; }).length); });
            """);

        Assert.InRange(scripts.Number("commits"), 30, 600);
        Assert.InRange(scripts.Number("most"), scripts.Number("T.notesPerSecond") - 2, scripts.Number("T.notesPerSecond"));
        Assert.Equal(1, scripts.Number("gmKind(run, 'peak').length"));
        Assert.InRange(scripts.Number("gmLoudest(run.notes, tuning)"), scripts.Number("tuning.cap") - 11, scripts.Number("tuning.cap") + Frame);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void In_a_dense_story_the_frame_rate_changes_neither_which_notes_sound_nor_how_loud_they_are(int speed)
    {
        var scripts = Create().Run($$"""
            var random = gmRandom(3), commits = gmRange(0, 150).map(function (i) { return { sha: gmHex(i), at: i * 60, files: i === 90 ? gmFiles('A', 1000, 1900) : gmFiles(i % 4 ? 'M' : 'A', 0, 1 + Math.floor(random() * 60)) }; });
            var model = gmLoaded([gmStory(commits)], gmRange(0, 150).map(function (s) { return Math.floor(s / 6); }));
            function told(frame) { return JSON.stringify(gmSound(model, { speed: {{speed}}, frame: frame }).notes.map(function (n) { return [n.kind, Math.round(n.frequency), n.decay, Math.round(n.level * 1e6) / 1e6]; })); }
            var usual = told(1000 / 60), others = [4, 1000 / 24, 100, 249].filter(function (frame) { return told(frame) !== usual; });
            """);

        Assert.True(scripts.Number("JSON.parse(usual).length") > 30);
        Assert.Equal([], scripts.Get<double[]>("others"));
    }

    [Theory]
    [InlineData("", 8)]
    [InlineData("Glass", 8)]
    [InlineData("Deep", 8)]
    [InlineData("Sparse", 8)]
    [InlineData("Blade", 4)] // pads ring longer, and what finds no room under the cap is silent
    public void The_swell_of_an_arrival_counts_for_the_cap(string preset, int least)
    {
        // Eight repositories arrive one after the other, each with a commit as loud as one can be.
        var scripts = Create().Run($$"""
            var tuning = A.tuningOf('{{preset}}'), run = gmSound(gmLoaded(gmRange(0, 8).map(function (r) { return gmStory([{ sha: gmHex(r), at: r, files: gmFiles('M', 0, 1200) }], r + 1, 'r' + r); }), gmRange(0, 8).map(function () { return 0; })), { speed: 8, tuning: tuning });
            """);

        Assert.InRange(scripts.Number("gmKind(run, 'swell').length"), least, 8);
        Assert.InRange(scripts.Number("gmLoudest(run.notes, tuning)"), -30, scripts.Number("tuning.cap") + Frame);
    }

    [Fact]
    public void Of_commits_that_are_too_near_the_largest_is_heard_and_a_little_louder()
    {
        var scripts = Create().Run("""
            var model = gmLoaded([gmStory(gmRange(0, 30).map(function (i) { return { sha: gmHex(i), at: i, files: gmRange(0, i === 17 ? 3 : 1).map(function (f) { return 'M src/f' + f; }) }; }))], gmRange(0, 30).map(function () { return 0; }));
            var run = gmSound(model, { speed: 8 }), alone = gmSound(model), mine = function (r) { return r.notes.filter(function (n) { return n.kind === 'bell' && n.steps.indexOf(17) >= 0; }); };
            """);

        Assert.Equal(1, scripts.Number("mine(run).length"));
        Assert.True(scripts.Is("gmIs(mine(run)[0].frequency, mine(alone)[0].frequency) && mine(run)[0].level > mine(alone)[0].level + 0.5 && mine(run)[0].level <= T.bellLoud"));
        Assert.Equal(30, scripts.Number("gmKind(alone, 'bell').length"));
    }

    [Fact]
    public void Speed_changes_how_many_notes_sound_and_no_pitch()
    {
        var scripts = Create().Run("""
            var model = gmLoaded([gmStory(gmQuiet(60, { 20: { files: gmFiles('A', 1, 5) }, 40: { files: gmFiles('A', 100, 160) } }, 60)), gmStory(gmQuiet(20, null, 170), 2, 'web')]), runs = P.SPEEDS.map(function (s) { return gmSound(model, { speed: s }); });
            // The bell of a commit is the same at every speed that lets it sound.
            var known = new Map(), other = 0;
            runs.forEach(function (run) { run.notes.forEach(function (n) { if (n.kind !== 'bell' && n.kind !== 'peak') return; var own = n.steps.filter(function (s) { return run.steps.some(function (l) { return l[1] === s; }); }); if (own.length !== 1) return;
                if (!known.has(own[0])) known.set(own[0], n.frequency); else if (known.get(own[0]) !== n.frequency) other++; }); });
            var counts = runs.map(function (r) { return gmKind(r, 'bell').length + gmKind(r, 'peak').length; });
            """);

        Assert.Equal(0, scripts.Number("other"));
        Assert.True(scripts.Number("known.size") > 60);
        Assert.Equal([80, 80, 79, 60], scripts.Get<int[]>("counts"));
        Assert.True(scripts.Is("counts[3] < counts[2] && counts[2] < counts[1]"));
        // Only the lowest speed lets them ring longer.
        Assert.Equal(scripts.Number("T.slowDecay"), scripts.Number("gmKind(runs[0], 'bell')[5].decay / gmKind(runs[1], 'bell')[5].decay"), 6);
        Assert.Equal(scripts.Number("gmKind(runs[1], 'bell')[0].decay"), scripts.Number("gmKind(runs[2], 'bell')[0].decay"));
    }

    /// <summary>One large commit: its bell, and with Blade its pad, has the longest time there is. 1x is the slow one, where it rings longer (CTL-2).</summary>
    [Theory]
    [InlineData("", 1, true)]
    [InlineData("", 2, false)]
    [InlineData("", 4, false)]
    [InlineData("", 8, false)]
    [InlineData("Blade", 1, true)]
    [InlineData("Blade", 2, false)]
    [InlineData("Blade", 4, false)]
    [InlineData("Blade", 8, false)]
    public void Only_at_the_lowest_speed_a_replay_rings_longer(string preset, int speed, bool isLonger)
    {
        var scripts = Create().Run($$"""
            var tuning = A.tuningOf('{{preset}}'), run = gmSound(gmLoaded([gmStory([{ sha: gmHex(1), at: 0, files: gmFiles('A', 0, 1200) }])]), { speed: {{speed}}, tuning: tuning });
            var kind = '{{preset}}' === 'Blade' ? 'pad' : 'bell', long = kind === 'pad' ? tuning.padLong : tuning.bellLong;
            """);

        Assert.Equal(1, scripts.Number("gmKind(run, kind).length"));
        Assert.Equal(isLonger ? 1.3 : 1, scripts.Number("gmKind(run, kind)[0].decay / long"), 6);
    }

    [Fact]
    public void A_jump_a_drag_and_one_commit_back_are_silent_and_one_commit_on_is_one_bell_without_a_bed()
    {
        var scripts = Create().Run("""
            var model = gmLoaded([gmStory(gmQuiet(12, { 4: { files: gmFiles('A', 1, 9) }, 6: { files: gmFiles('A', 100, 160) } }))]), p = P.create({}), now = 0, told;
            P.open(p, model, { position: 3 });
            var score = A.prepare(model, p.schedule);
            var state = '';
            function answer(isReplay) { var before = state, r = P.advance(p, now += 5000), s = P.status(p); state = s.state; return A.notesFor(score, r, s, gmRoom(0.1), r.steps.map(function () { return 8000; }), { now: now, clock: p.clock, isReplay: !!isReplay, before: before }); }
            function after(act, isReplay) { act(); var a = answer(isReplay); return a.notes.map(function (n) { return n.kind; }).join() + (a.bed ? ' bed' : ''); }
            after(function () { }); // the first answer after `open`
            """);

        Assert.Equal("", scripts.Text("after(function () { P.seek(p, 9); })"));
        Assert.Equal("", scripts.Text("after(function () { P.previous(p); })"));
        Assert.Equal("", scripts.Text("after(function () { P.beginSeek(p); P.preview(p, 2); })"));
        Assert.Equal("", scripts.Text("after(function () { P.preview(p, 3); })"));
        Assert.Equal("", scripts.Text("after(function () { P.endSeek(p); })"));
        Assert.Equal("bell", scripts.Text("after(function () { P.next(p); })"));
        Assert.Equal("bell", scripts.Text("after(function () { P.next(p); })")); // eight added files: without the small notes before it
        Assert.Equal("bell", scripts.Text("after(function () { P.next(p); P.advance(p, now += 1); P.next(p); })")); // the largest one, without its chord
        // While a replay sounds, the bed goes on under a held scrubber.
        scripts.Run("P.replay(p); answer(true);");
        Assert.Equal(" bed", scripts.Text("after(function () { P.beginSeek(p); P.preview(p, 7); }, true)"));
    }

    [Fact]
    public void A_live_commit_is_one_bell_in_two_seconds_and_an_answer_without_a_step_is_nothing()
    {
        var scripts = Create().Run("""
            function story(n) { return gmLoaded([gmStory(gmQuiet(n, { 12: { files: gmFiles('A', 1, 200) } }))]); }
            var p = P.create({ speed: 2 }), now = 0, score = null;
            P.open(p, story(10), {});
            var state = '';
            function answer() { var before = state, r = P.advance(p, now), s = P.status(p); state = s.state; score = A.prepare(p.model, p.schedule, T, score); return A.notesFor(score, r, s, gmRoom(0.1), r.steps.map(function () { return 8000; }), { now: now, clock: p.clock, isReplay: false, before: before }); }
            // Everything that sounds in 1.5 s.
            function told() { var all = ''; for (var i = 0; i < 15; i++, now += 100) { var a = answer(); all += a.notes.map(function (n) { return n.kind; }).filter(function (k) { return k !== 'swell' && k !== 'ornament'; }).join(); } return all; }
            told();
            """);

        Assert.Equal("", scripts.Text("told()"));
        Assert.Equal("bell", scripts.Text("(P.adopt(p, story(11)), told())"));
        Assert.Equal("", scripts.Text("(P.adopt(p, story(12)), told())"));
        Assert.Equal("bell", scripts.Text("(P.adopt(p, story(13)), told())"));
        Assert.Equal("", scripts.Text("(now += 5000, told())"));
    }

    [Fact]
    public void A_story_that_nobody_started_is_silent_also_at_its_end()
    {
        var scripts = Create().Run("var run = gmSound(gmLoaded([gmStory(gmQuiet(12))]), { isReplay: false, frame: 250, speed: 8 });");

        Assert.Equal("Live 12", scripts.Text("gmState(run.playback)"));
        Assert.Equal(0, scripts.Number("run.notes.length + run.beds.length"));
    }

    [Fact]
    public void Files_that_were_touched_before_make_a_bell_warm()
    {
        var scripts = Create().Run("""
            var run = gmSound(gmLoaded([gmStory([
                { files: ['A a', 'A b'] }, { files: ['A c'] }, { files: ['M a', 'M b', 'M c'] }, { files: ['M a', 'M z'] }, { files: ['R a > d'] }, { files: ['A y', 'A x'] }
            ].map(function (c, i) { return Object.assign({ sha: gmHex(i), at: i * 1000 }, c); }))])), bells = gmKind(run, 'bell');
            """);

        Assert.Equal([0, 0, 1, 0.5, 1, 0], scripts.Get<double[]>("run.score.steps.map(function (s) { return s.warmth; })"));
        Assert.True(scripts.Is("bells[1].partial > 0 && bells[1].fifth === 0 && bells[1].tone === T.bellTone"));
        Assert.True(scripts.Is("bells[2].partial === 0 && bells[2].fifth > 0 && Math.abs(bells[2].tone - T.bellWarmTone) < 0.01"));
        Assert.True(scripts.Is("bells[3].partial > 0 && bells[3].partial < bells[1].partial && bells[3].fifth > 0 && bells[3].fifth < bells[2].fifth"));
    }

    [Fact]
    public void The_kind_of_a_commit_is_heard_when_there_is_time_for_it()
    {
        var scripts = Create().Run("""
            var model = gmFlags(gmLoaded([gmStory([{ files: gmFiles('A', 0, 9) }, { files: gmFiles('A', 10, 15) }, { files: ['A one'] }, { files: gmFiles('M', 0, 3) }, { files: gmFiles('D', 0, 3) }, { files: ['M src/f4'] }, { files: ['M src/f4'] }, { files: gmFiles('A', 100, 200) }]
                .map(function (c, i) { return Object.assign({ sha: gmHex(5 + i % 2), at: i * 1000 }, c); }))]), { 5: 1, 6: 3 }), run = gmSound(model);
            function of(step) { return run.notes.filter(function (n) { return n.steps[0] === step && n.kind !== 'final' && n.kind !== 'swell'; }).map(function (n) { return n.kind[0] + Math.round(n.frequency); }).join(' '); }
            """);

        Assert.Equal("o440 o494 b587", scripts.Text("of(0)")); // the first commit is D5, and a repository's first notes rise to it
        Assert.Equal("o247 o294 b330", scripts.Text("of(1)"));
        Assert.Equal("o247 b294", scripts.Text("of(2)"));
        Assert.Equal("b330", scripts.Text("of(3)"));
        Assert.Equal("b147 o110", scripts.Text("of(4)"));
        Assert.Equal("b330 o370 o165", scripts.Text("of(5)")); // a second, and the octave
        Assert.Equal("b147", scripts.Text("of(6)"));
    }

    [Fact]
    public void The_first_commit_of_a_repository_is_an_arrival_and_coming_back_only_changes_the_bass()
    {
        var scripts = Create().Run("""
            var run = gmSound(gmLoaded([gmStory(gmQuiet(3, { 2: { at: 5000 } })), gmStory([{ sha: gmHex(3), at: 3000, files: ['A x'] }, { sha: gmHex(4), at: 9000, files: ['M x'] }], 2, 'web')]));
            var swells = gmKind(run, 'swell'), roots = [];
            run.beds.forEach(function (b) { if (roots[roots.length - 1] !== Math.round(b.root)) roots.push(Math.round(b.root)); });
            """);

        Assert.Equal([0, 0, 1, 0, 1], scripts.Get<int[]>("Array.from(run.playback.model.stepRepo)"));
        Assert.Equal([0, 2], scripts.Get<int[]>("swells.map(function (b) { return b.steps[0]; })"));
        Assert.Equal([110, 165], scripts.Get<int[]>("swells.map(function (b) { return Math.round(b.frequency); })")); // the fifths of D2 and A2
        Assert.Equal([73, 110, 73, 110], scripts.Get<int[]>("roots"));
    }

    [Fact]
    public void A_bell_is_where_its_repository_is_on_the_screen()
    {
        var scripts = Create().Run("""
            var model = gmLoaded([gmStory(gmQuiet(2)), gmStory(gmQuiet(2, null, 1100), 2, 'web'), gmStory(gmQuiet(2, null, 1200), 3, 'x')]), run = gmSound(model, { places: [0, 8000, 12000] });
            function pans(run) { return model.manifest.repositories.map(function (_, r) { return gmKind(run, 'bell').filter(function (n) { return model.stepRepo[n.steps[0]] === r; })[0].pan; }); }
            """);

        // The map is as wide as the screen: 0 is its left side and 12000 is half way to the right.
        Assert.Equal([-scripts.Number("T.mostPan"), 0, 0.5 * scripts.Number("T.widthFar")], scripts.Get<double[]>("pans(run)").Select(v => Math.Round(v, 6)));
        // Near, everything is narrower.
        scripts.Run("var near = A.notesFor(A.prepare(model, run.playback.schedule), { position: 1, steps: [0], settled: false }, { state: 'Playing', isPlaying: true, speed: 2 }, gmRoom(2.5), [8000 + 320], { now: 1e6, clock: 1200, isReplay: true }).notes;");
        Assert.Equal(scripts.Number("T.widthNear"), scripts.Number("near[near.length - 1].pan"), 6);
    }

    [Fact]
    public void There_is_a_quiet_moment_before_the_largest_commit()
    {
        var scripts = Create().Run("""
            var run = gmSound(gmLoaded([gmStory(gmQuiet(30, { 20: { files: gmFiles('A', 100, 400) } }, 60))], gmRange(0, 30).map(function () { return 0; })), { speed: 8 }), at = run.steps.filter(function (s) { return s[1] === 20; })[0][0];
            var quiet = run.beds.filter(function (b) { return b.level < 0; }), before = run.notes.filter(function (n) { return n.t < at && n.t > at - T.quietMs + 20 && n.kind !== 'swell'; });
            """);

        Assert.Equal(20, scripts.Number("run.score.peak"));
        Assert.InRange(scripts.Number("at - quiet[0].t - T.quietMs"), -20, 16);
        Assert.InRange(scripts.Number("at - quiet[quiet.length - 1].t"), 1, 16);
        Assert.Equal(0, scripts.Number("before.length"));
        Assert.True(scripts.Is("run.steps.some(function (s) { return s[0] < at && s[0] > at - T.quietMs + 20; })"), "No commit was in that moment, so the test shows nothing.");
    }

    // Blade.

    /** Every kind of commit in every weight, a merge of each degree, the largest commit and the end. */
    private const string BladeStory = """
        var tuning = A.tuningOf('Blade'), signs = 'AMD', model = gmFlags(gmLoaded([1, 2].map(function (id) { return gmStory(gmRange(0, 45).map(function (i) {
            var size = [1, 3, 12, 60, 400][i % 5];
            return { sha: gmHex(i + id), at: i * 3000 + id * 1000, files: i === 40 && id === 1 ? gmFiles('A', 9000, 15000) : gmFiles(i ? signs[(i >> 1) % 3] : 'A', i * 400, i * 400 + size) }; }), id, 'r' + id); })), { 11: 1, 14: 1, 23: 1, 26: 1, 28: 1, 37: 1, 46: 1, 49: 1, 58: 1, 32: 3, 38: 3, 40: 3, 42: 3, 44: 3 });
        var run = gmSound(model, { tuning: tuning, playback: { isExact: true } });
        function name(f) { return Math.round(12 * Math.log2(f / 440)) + 69; } // as MIDI: D4 is 62
        function degree(f) { return ['C', 'C#', 'D', 'D#', 'E', 'F', 'F#', 'G', 'G#', 'A', 'A#', 'B'][name(f) % 12]; }
        function ofCommits(r) { return r.notes.filter(function (n) { return ['bell', 'ornament', 'pad'].indexOf(n.kind) >= 0; }); }
        """;

    private static ActivityScripts Blade() => Create().Run(BladeStory);

    [Fact]
    public void Blade_plays_the_same_history_the_same_way_at_every_frame_rate()
    {
        var scripts = Blade().Run("""
            function told(frame, speed) { return JSON.stringify(gmSound(model, { tuning: tuning, frame: frame, speed: speed }).notes.map(function (n) { return [n.kind, n.wave, n.frequency, n.decay, n.bend, n.sag, n.cutoffTo, Math.round(n.level * 1e6) / 1e6]; })); }
            """);

        Assert.True(scripts.Is("told(16, 2) === told(16, 2) && told(16, 2) === told(50, 2) && told(16, 8) === told(100, 8)"));
        Assert.True(scripts.Number("gmKind(run, 'pad').length") > 10);
    }

    [Fact]
    public void Blade_has_the_notes_D_F_G_A_C_and_one_more_only_for_the_largest_commit_and_the_end()
    {
        var scripts = Blade().Run("""
            var other = run.notes.filter(function (n) { return n.kind !== 'drum'; }), E = other.filter(function (n) { return degree(n.frequency) === 'E'; }), F3 = gmTones({ notes: other }).filter(function (f) { return name(f) === 53; });
            var degrees = Array.from(new Set(gmTones({ notes: ofCommits(run) }).concat(gmKind(run, 'swell').map(function (n) { return n.frequency; }), run.beds.map(function (b) { return b.root; })).map(degree))).sort();
            """);

        Assert.Equal(["A", "C", "D", "F", "G"], scripts.Get<string[]>("degrees"));
        Assert.Equal(["peak 76", "bloom 64", "final 64"], scripts.Get<string[]>("E.map(function (n) { return n.kind + ' ' + name(n.frequency); })"));
        Assert.Equal(1, scripts.Number("F3.length"));
        Assert.Equal([38, 45, 50, 53, 64], scripts.Get<int[]>("gmKind(run, 'final').map(function (n) { return name(n.frequency); })"));
        Assert.Equal([50, 57, 60, 64], scripts.Get<int[]>("gmKind(run, 'bloom').map(function (n) { return name(n.frequency); })"));
    }

    /// <summary>The fifth below C4 is F3: a small commit that deletes files of before has C4 with that share.</summary>
    [Fact]
    public void In_Blade_no_part_of_a_small_commit_is_the_third_that_waits_for_the_end()
    {
        var scripts = Blade().Run("""
            var small = gmSound(gmLoaded([gmStory(gmRange(0, 60).map(function (i) { return { sha: gmHex(i), at: i * 3000, files: gmFiles(i % 2 ? 'D' : 'A', 1, 3) }; }))]), { tuning: tuning, playback: { isExact: true } });
            var C4 = ofCommits(small).filter(function (n) { return name(n.frequency) === 60 && n.fifth > 0; });
            """);

        Assert.True(scripts.Number("C4.length") > 0);
        Assert.True(scripts.Is("gmTones({ notes: ofCommits(small) }).every(function (f) { return name(f) !== 53; })"));
    }

    [Fact]
    public void In_Blade_the_notes_of_a_commit_begin_together_and_a_merge_is_two_of_them()
    {
        var scripts = Blade().Run("""
            var late = 0, merges = [];
            run.score.steps.forEach(function (s, i) {
                var mine = run.notes.filter(function (n) { return n.steps.length === 1 && n.steps[0] === i && n.kind !== 'final'; });
                if (mine.some(function (n) { return n.t !== mine[0].t; })) late++;
                if (s.kind === 'merge') merges.push(mine.filter(function (n) { return n.kind !== 'swell'; }).map(function (n) { return name(n.frequency); }).reduce(function (a, b) { return b - a; }));
                else if (i !== run.score.peak && ofCommits({ notes: mine }).length > 1) late++;
            });
            """);

        Assert.Equal(0, scripts.Number("late"));
        Assert.Equal(Enumerable.Repeat(2, 9), scripts.Get<int[]>("merges")); // half tones
        Assert.True(scripts.Is("gmKind(run, 'ornament').every(function (n) { return n.decay === tuning.mergeWithin; })"));
    }

    [Fact]
    public void In_Blade_a_small_commit_is_a_bell_and_a_larger_one_a_pad_that_bends_a_little()
    {
        var scripts = Blade().Run("""
            var bells = gmKind(run, 'bell'), pads = gmKind(run, 'pad');
            function of(n) { return run.score.steps[n.steps[0]]; }
            """);

        Assert.True(scripts.Is("bells.length > 10 && bells.some(function (n) { return of(n).weight < tuning.padFrom; })"));
        Assert.True(scripts.Is("bells.every(function (n) { return n.wave === 'sine' && n.bend === 0 && n.vibrato === 0 && n.sag === 0 && n.level <= -20; })"));
        Assert.True(scripts.Is("pads.every(function (n) { return n.wave === 'sawtooth' && of(n).weight >= tuning.padFrom && n.bend > 0 && n.bend <= 60 && n.vibrato > 0 && n.vibrato <= 10 && n.level <= -20; })"));
        Assert.True(scripts.Is("pads.every(function (n) { return n.sag === (of(n).kind === 'deleted' ? 40 : 0) && n.bend === (of(n).kind === 'added' ? 60 : 45); })"));
        Assert.True(scripts.Is("['added', 'deleted', 'modified', 'merge'].every(function (k) { return pads.some(function (n) { return of(n).kind === k; }); })"));
        Assert.True(scripts.Is("run.score.steps.some(function (s) { return s.kind === 'integration' && s.weight >= tuning.padFrom; }) && !pads.some(function (n) { return of(n).kind === 'integration'; })"));
        // The filter of new files opens further than that of files that were touched before.
        Assert.True(scripts.Is("pads.every(function (n) { return n.cutoffFrom === 250 && n.cutoffTo >= 700 && n.cutoffTo <= 2200; })"));
        // It is at its note after a quarter of a second, and the vibrato comes only when it stands.
        Assert.True(scripts.Is("tuning.bendAdded * Math.exp(-250 / tuning.bendMs) < 1 && tuning.vibratoAfter >= 600"));
    }

    [Fact]
    public void In_Blade_at_most_three_pads_ring_and_none_begins_soon_after_another()
    {
        var scripts = Create().Run("""
            var tuning = A.tuningOf('Blade'), run = gmSound(gmLoaded([gmStory(gmQuiet(200, null, 60).map(function (c, i) { return Object.assign(c, { files: gmFiles('M', 0, 100 + i) }); }))], gmRange(0, 200).map(function (s) { return Math.floor(s / 4); })), { speed: 4, tuning: tuning });
            var pads = gmKind(run, 'pad'), most = 0, nearest = Infinity;
            pads.forEach(function (n, i) { most = Math.max(most, pads.filter(function (o) { return o.t <= n.t && o.t + o.attack + o.decay > n.t + 16; }).length); if (i) nearest = Math.min(nearest, n.t - pads[i - 1].t); });
            """);

        Assert.True(scripts.Number("pads.length") > 5);
        Assert.Equal(3, scripts.Number("most"));
        Assert.InRange(scripts.Number("nearest"), 684, 60000); // a note begins with a frame
        Assert.True(scripts.Number("gmKind(run, 'bell').length") > 20); // the others are bells
    }

    /// <summary>Both notes of a merge are pads, so it needs room for two; without it the merge is a bell and its second.</summary>
    [Fact]
    public void In_Blade_the_second_note_of_a_merge_is_a_pad_too()
    {
        var scripts = Create().Run("""
            var tuning = A.tuningOf('Blade'), flags = {}; gmRange(0, 120).forEach(function (i) { if (i % 3) flags[i] = 1; });
            function mostOf(run) { var pads = run.notes.filter(function (n) { return n.wave === 'sawtooth' && (n.kind === 'pad' || n.kind === 'ornament'); }); return Math.max.apply(null, pads.map(function (n) { return pads.filter(function (o) { return o.t <= n.t && o.t + o.attack + o.decay > n.t + 16; }).length; })); }
            // Two merges after an integration, which is never a pad: the other one comes when the second note of the first still sounds.
            var two = gmFlags(gmLoaded([gmStory(gmQuiet(4, null, 60).map(function (c, i) { return Object.assign(c, { files: gmFiles('M', 0, i ? 1100 : 1) }); }))], [0, 1, 2, 3]), { 1: 3, 2: 1, 3: 1 }), alone = gmSound(two, { speed: 4, tuning: Object.assign({}, tuning, { mergeWithin: 800 }) });
            var run = gmSound(gmFlags(gmLoaded([gmStory(gmQuiet(120, null, 60).map(function (c, i) { return Object.assign(c, { files: gmFiles('M', 0, 1100) }); }))], gmRange(0, 120)), flags), { speed: 2, tuning: tuning });
            """);

        Assert.True(scripts.Number("run.notes.filter(function (n) { return n.kind === 'ornament' && n.wave === 'sawtooth'; }).length") > 3);
        Assert.Equal(3, scripts.Number("mostOf(run)"));
        Assert.Equal(2, scripts.Number("mostOf(alone)"));
        Assert.True(scripts.Is("run.notes.some(function (n) { return n.kind === 'bell' && run.score.steps[n.steps[0]].kind === 'merge'; })"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_drum_of_Blade_comes_once_with_the_largest_commit(bool hasPeak)
    {
        var scripts = Create().Run($$"""
            var run = gmSound(gmLoaded([gmStory(gmQuiet(12, {{{(hasPeak ? "7: { files: gmFiles('A', 1, 300) }" : "")}}}))]), { tuning: A.tuningOf('Blade') });
            """);

        Assert.Equal(hasPeak ? ["7"] : [], scripts.Get<string[]>("gmKind(run, 'drum').map(function (n) { return String(n.steps[0]); })"));
    }

    [Fact]
    public void In_Blade_the_hum_rises_a_little_when_the_camera_comes_nearer()
    {
        var scripts = Create().Run("""
            var tuning = A.tuningOf('Blade'), log = [];
            function fly(view) { var state = A.createFlight(tuning), log = []; for (var t = 0; t <= 6000; t += 16) log.push(Object.assign({ t: t }, A.flightFor(state, view(t), size, world, t))); return log; }
            function zoom(from, way) { return function (t) { return gmSight(8000, from * Math.exp(way * C.ZOOM_LIMIT * clampTo(t - 500, 0, 1500) / 1000)); }; }
            function clampTo(v, a, b) { return Math.max(a, Math.min(b, v)); }
            var near = fly(zoom(0.1, 1)), away = fly(zoom(2, -1)), still = fly(function () { return gmSight(8000, 0.1); }), side = fly(gmPan(1, 0, 4000)), high = function (l) { return Math.max.apply(null, l.map(function (f) { return f.doppler; })); }, low = function (l) { return Math.min.apply(null, l.map(function (f) { return f.doppler; })); };
            """);

        Assert.InRange(scripts.Number("high(near)"), 10, 15);
        Assert.InRange(scripts.Number("low(away)"), -15, -10);
        Assert.Equal(0, scripts.Number("Math.abs(high(still)) + Math.abs(low(still)) + Math.abs(high(side)) + Math.abs(low(side))"));
        Assert.InRange(scripts.Number("Math.abs(near[near.length - 1].doppler)"), 0, 0.01);
        Assert.Equal([1, 0], scripts.Get<int[]>("[Math.round(side[200].flutter), still[200].flutter]"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Glass")]
    [InlineData("Deep")]
    [InlineData("Sparse")]
    public void Outside_of_Blade_no_voice_changes_its_pitch(string preset)
    {
        var scripts = Blade().Run($"var plain = gmSound(model, {{ tuning: A.tuningOf('{preset}') }}), flight = A.flightFor(A.createFlight(A.tuningOf('{preset}')), gmSight(8000), size, world, 0);");

        Assert.True(scripts.Is("plain.notes.length > 90 && plain.notes.every(function (n) { return n.bend === 0 && n.vibrato === 0 && n.sag === 0 && n.detune === 0 && n.cutoffTo === 0 && ['sine', 'triangle'].indexOf(n.wave) >= 0; })"));
        Assert.True(scripts.Is("!plain.notes.some(function (n) { return n.kind === 'drum' || n.kind === 'pad'; }) && flight.doppler === 0"));
    }

    // The flight.

    [Fact]
    public void A_camera_at_rest_and_one_that_hardly_moves_give_the_floor()
    {
        var scripts = Create().Run("""
            function most(log) { return log.reduce(function (m, f) { return Math.max(m, f.level); }, -Infinity); }
            var rest = most(gmFlight(gmPan(0, 0, 5000), 5000)), hardly = most(gmFlight(gmPan(T.flightLeast - 0.001, 0, 5000), 5000)), heard = most(gmFlight(gmPan(T.flightLeast + 0.01, 0, 5000), 5000));
            """);

        Assert.Equal(scripts.Number("T.flightFloor"), scripts.Number("rest"));
        Assert.Equal(scripts.Number("T.flightFloor"), scripts.Number("hardly"));
        Assert.True(scripts.Is("heard > T.flightFloor + 0.5"));
    }

    [Fact]
    public void A_flight_at_full_speed_swells_to_the_top_and_leans_to_its_side()
    {
        var scripts = Create().Run("""
            var log = gmFlight(gmPan(1, 100, 3100), 9000), back = gmFlight(gmPan(-1, 100, 3100), 3000);
            function at(log, t) { return log.filter(function (f) { return f.t >= t; })[0]; }
            """);

        // The share of the way from the floor to the top.
        double Up(int at) => scripts.Number($"(at(log, {at}).level - T.flightFloor) / (T.flightTop - T.flightFloor)");
        double Risen(string ms) => scripts.Number($"1 - Math.exp(-({ms}) / T.flightRise)");
        Assert.InRange(Up(200), 0.1, Risen("120"));
        Assert.InRange(Up(350), Risen("230"), Risen("270"));
        Assert.InRange(Up(2500), 0.995, 1);
        Assert.InRange(scripts.Number("at(log, 2500).cutoff / T.flightBright"), 0.99, 1);
        Assert.InRange(scripts.Number("at(log, 2500).pan / T.flightPan"), 0.99, 1);
        Assert.InRange(scripts.Number("at(back, 2500).pan / T.flightPan"), -1, -0.99);
        // It falls slowly, and at first hardly at all.
        Assert.InRange(Up(3550), scripts.Number("Math.exp(-460 / T.flightFall / 3)") - 0.02, 0.9);
        Assert.InRange(Up(4500) / Up(3600), scripts.Number("Math.exp(-900 / T.flightFall)") - 0.02, scripts.Number("Math.exp(-900 / T.flightFall)") + 0.02);
        Assert.InRange(Up(8900), 0, 0.01);
        Assert.InRange(scripts.Number("Math.abs(at(log, 8900).pan)"), 0, 0.001);
    }

    [Fact]
    public void Ten_short_hops_are_one_swell()
    {
        // 300 ms on the way, as the camera eases, and 300 ms at rest.
        var scripts = Create().Run("""
            function hops(t) { var n = Math.min(10, Math.floor(t / 600)), into = n === 10 ? 0 : Math.min(1, (t - n * 600) / 300); return (n + into * into * (3 - 2 * into)) * 0.4 * 16000; }
            var log = gmFlight(function (t) { return gmSight(hops(t)); }, 12000), swells = 0, high = T.flightFloor, low = high, isUp = false;
            // A swell is a rise of 3 dB after a fall of 3 dB: less is not heard as another one.
            log.forEach(function (f) { if (isUp) { high = Math.max(high, f.level); if (f.level < high - 3) { isUp = false; low = f.level; } } else { low = Math.min(low, f.level); if (f.level > low + 3) { isUp = true; swells++; high = f.level; } } });
            var settled = log.filter(function (f) { return f.settle; }).map(function (f) { return f.t; });
            """);

        Assert.Equal(1, scripts.Number("swells"));
        Assert.True(scripts.Number("log.reduce(function (m, f) { return Math.max(m, f.level); }, -99) - T.flightFloor") > 10);
        // Each of them ends at rest, but the tone comes only now and then.
        Assert.True(scripts.Is("settled.every(function (t, i) { return i === 0 || t - settled[i - 1] >= T.settleEvery; })"));
    }

    [Fact]
    public void The_frame_rate_changes_nothing()
    {
        var scripts = Create().Run("""
            function view(t) { var s = Math.min(1, t / 1500), e = s * s * (3 - 2 * s); return gmSight(e * 20000, 0.1 * Math.exp(e * 2)); }
            var slow = gmFlight(view, 3000, 1000 / 15), fast = gmFlight(view, 3000, 1000 / 120), worst = 0;
            slow.forEach(function (f, i) { worst = Math.max(worst, Math.abs(f.level - fast[Math.min(i * 8, fast.length - 1)].level)); });
            """);

        Assert.InRange(scripts.Number("worst"), 0, 1);
        Assert.True(scripts.Is("fast[120].level > T.flightFloor + 10"));
    }

    [Fact]
    public void A_frame_that_comes_late_counts_as_a_quarter_of_a_second_and_a_clock_that_goes_back_as_nothing()
    {
        var scripts = Create().Run("""
            function late(ms) { var s = A.createFlight(); A.flightFor(s, gmSight(0), size, world, 0); return A.flightFor(s, gmSight(3000), size, world, ms).level; }
            var s = A.createFlight(); A.flightFor(s, gmSight(0), size, world, 1000); A.flightFor(s, gmSight(3000), size, world, 1100);
            var was = s.speed, back = A.flightFor(s, gmSight(6000), size, world, 500), same = s.speed;
            """);

        Assert.True(scripts.Is("late(250) > T.flightFloor + 4"));
        Assert.Equal(scripts.Number("late(250)"), scripts.Number("late(5000)"));
        Assert.Equal(scripts.Number("was"), scripts.Number("same"));
    }

    [Fact]
    public void A_camera_that_jumps_does_not_fly()
    {
        // With reduced motion it is at another place from one frame to the next, again and again.
        var scripts = Create().Run("""
            var log = gmFlight(function (t) { return Math.floor(t / 500) % 2 ? gmSight(9000, 0.3) : gmSight(0); }, 6000), most = log.reduce(function (m, f) { return Math.max(m, f.level); }, -99);
            """);

        Assert.Equal(scripts.Number("T.flightFloor"), scripts.Number("most"));
        Assert.False(scripts.Is("log.some(function (f) { return f.settle; })"));
    }

    [Theory]
    [InlineData(1, 2000, 1)]
    [InlineData(0.3, 2000, 0)] // it never passed `settleFrom`
    [InlineData(1, 60, 0)] // it was over before
    public void The_tone_of_arrival_comes_after_a_real_way(double share, int ms, int expected)
    {
        var scripts = Create().Run(FormattableString.Invariant($"var log = gmFlight(gmPan({share}, 100, {100 + ms}), 6000), settled = log.filter(function (f) {{ return f.settle; }});"));

        Assert.Equal(expected, scripts.Number("settled.length"));
        if (expected > 0)
            Assert.InRange(scripts.Number("settled[0].t - T.settleRest"), 100 + ms, 100 + ms + 40);
    }

    [Fact]
    public void Two_arrivals_within_a_second_and_a_half_have_one_tone()
    {
        var scripts = Create().Run("""
            function two(gap) { return gmFlight(function (t) { return gmSight(gmWay(t, 0, 900, 1) + gmWay(t, 900 + gap, 1700 + gap, 1)); }, 6000).filter(function (f) { return f.settle; }).length; }
            """);

        Assert.Equal(1, scripts.Number("two(300)"));
        Assert.Equal(2, scripts.Number("two(1000)"));
    }

    [Fact]
    public void The_height_of_the_camera_is_the_size_of_the_room()
    {
        var scripts = Create().Run("""
            var far = [T.wetFar, T.dryFar, T.toneFar, T.bedFar, T.widthFar], near = [T.wetNear, T.dryNear, T.toneNear, T.bedNear, T.widthNear];
            function told(room) { return [room.wet, room.dry, Math.round(room.tone), room.bed, room.width].map(function (v) { return Math.round(v * 1000) / 1000; }); }
            // It changes over some time, and a bell that rings is in none of these values.
            var state = A.createFlight(), score, answer, keys = Object.keys(gmRoom(0.1)).sort().join();
            A.flightFor(state, gmSight(8000, 0.1), size, world, 0);
            var soon = A.flightFor(state, gmSight(8000, 2.5), size, world, 100).room;
            for (var t = 200; t < 4000; t += 100) A.flightFor(state, gmSight(8000, 2.5), size, world, t);
            var late = A.flightFor(state, gmSight(8000, 2.5), size, world, 4100).room;
            """);

        Assert.Equal(scripts.Get<double[]>("far"), scripts.Get<double[]>("told(gmRoom(0.1))"));
        Assert.Equal(scripts.Get<double[]>("far"), scripts.Get<double[]>("told(gmRoom(0.05))"));
        Assert.Equal(scripts.Get<double[]>("near"), scripts.Get<double[]>("told(gmRoom(2.5))"));
        Assert.Equal(scripts.Get<double[]>("near"), scripts.Get<double[]>("told(gmRoom(8))"));
        Assert.Equal(scripts.Number("Math.exp(-100 / T.roomMs)"), scripts.Number("(soon.wet - T.wetNear) / (T.wetFar - T.wetNear)"), 6);
        Assert.InRange(scripts.Number("(late.wet - T.wetNear) / (T.wetFar - T.wetNear)"), 0, 0.002);
        Assert.Equal("bed,dry,middle,scale,tone,wet,width", scripts.Text("keys"));
    }

    [Fact]
    public void The_bed_gives_way_to_a_loud_flight()
    {
        var scripts = Create().Run("var log = gmFlight(gmPan(1, 0, 4000), 4000), end = log[log.length - 1].room.bed;");

        Assert.Equal(scripts.Number("T.bedFar - T.bedGives"), scripts.Number("end"), 0.05);
    }

    [Fact]
    public void Eight_notes_with_bed_and_flight_stay_under_the_cap()
    {
        // Large commits one after the other, each as loud as a bell can be, and the largest among them.
        var scripts = Create().Run("""
            var files = gmFiles('M', 0, 1200), others = {};
            gmRange(1, 24).forEach(function (i) { others[i] = { files: files }; });
            others[30] = { files: gmFiles('A', 2000, 6000) };
            var run = gmSound(gmLoaded([gmStory(gmQuiet(80, others, 60))], gmRange(0, 80).map(function () { return 0; })), { speed: 8 }), ringing = 0;
            run.notes.forEach(function (n) { ringing = Math.max(ringing, run.notes.filter(function (o) { return o.t <= n.t && o.t + o.attack + o.decay > n.t; }).length); });
            """);

        Assert.True(scripts.Number("ringing") >= 8);
        Assert.InRange(scripts.Number("gmLoudest(run.notes, T) - T.cap"), -3, Frame);
        Assert.True(scripts.Is("run.notes.every(function (n) { return Number.isFinite(n.level); })"));
    }

    // The player.

    internal const string Audio = """
        // An engine that writes down what it is asked for. gmRun(seconds) lets its clock run: sources end then.
        var contexts = [], isRefused = false, isSlow = false, sleepsLate = false;
        function gmContext() {
            var c = { state: 'suspended', currentTime: 0, sampleRate: 1000, destination: { name: 'out' }, live: [], made: 0, connected: 0, jumps: 0, all: [] };
            // A value that is set, and not led there, is a click once the node can be heard: when it is connected or runs.
            function param(value, owner) { var v = value; return { events: [], get value() { return v; }, set value(n) { if (c.isBuilt && (owner.outs > 0 || c.live.indexOf(owner) >= 0)) c.jumps++; v = n; }, setValueAtTime: function (n, t) { this.events.push(['set', n, t]); return this; },
                linearRampToValueAtTime: function (n, t) { this.events.push(['line', n, t]); return this; }, setTargetAtTime: function (n, t, s) { if (!(s > 0) || !Number.isFinite(n) || !Number.isFinite(t)) throw new Error('a value the browser refuses: ' + [n, t, s]); this.events.push(['to', n, t, s]); return this; },
                cancelScheduledValues: function (t) { this.events = this.events.filter(function (e) { return e[2] < t; }); return this; } }; }
            function node(names, isSource, kind) {
                var n = { kind: kind || '', to: [], outs: 0, connect: function (to) { if (!to) throw new Error('connected to nothing'); n.to.push(to); n.outs++; c.connected++; return to.events ? undefined : to; }, disconnect: function (from) { if (from) { if (n.to.indexOf(from) < 0) throw new Error('was not connected'); n.to.splice(n.to.indexOf(from), 1); c.connected--; n.outs--; return; } c.connected -= n.outs; n.outs = 0; } };
                names.split(' ').forEach(function (name) { if (name) n[name] = param(0, n); });
                if (isSource) { c.made++; n.stopAt = Infinity; n.onended = null; n.start = function () { c.live.push(n); }; n.stop = function (t) { n.stopAt = t === undefined ? c.currentTime : t; }; }
                c.all.push(n);
                return n;
            }
            c.createGain = function () { return node('gain', false, 'gain'); }; c.createBiquadFilter = function () { return node('frequency detune Q', false, 'filter'); }; c.createStereoPanner = function () { return node('pan'); };
            c.createConvolver = c.createChannelSplitter = c.createChannelMerger = function () { return node(''); }; c.createDelay = function () { return node('delayTime', false, 'delay'); };
            c.createDynamicsCompressor = function () { return node('threshold ratio knee attack release'); }; c.createOscillator = function () { return node('frequency detune', true); };
            c.createConstantSource = function () { return node('offset', true); }; c.createBufferSource = function () { return node('', true); };
            c.createBuffer = function (channels, length) { var d = Array.from({ length: channels }, function () { return new Float32Array(length); }); return { getChannelData: function (i) { return d[i]; } }; };
            c.resume = function () { c.isStopped = false; if (isSlow) return new Promise(function (done) { c.finish = function () { c.state = 'running'; done(); }; }); if (isRefused) return new Promise(function () { }); c.state = 'running'; return Promise.resolve(); };
            c.suspend = function () { c.isStopped = true; if (!sleepsLate) c.state = 'suspended'; return Promise.resolve(); };
            c.close = function () { if (c.state === 'closed') throw new Error('closed twice'); c.state = 'closed'; c.live = []; return Promise.resolve(); };
            contexts.push(c);
            return c;
        }
        function gmRun(seconds) {
            contexts.forEach(function (c) {
                var end = c.currentTime + seconds;
                while (c.state === 'running' && !c.isStopped) {
                    var next = c.live.reduce(function (a, b) { return !a || b.stopAt < a.stopAt ? b : a; }, null);
                    if (!next || next.stopAt > end) break;
                    c.currentTime = Math.max(c.currentTime, next.stopAt);
                    c.live.splice(c.live.indexOf(next), 1);
                    if (next.onended) next.onended();
                }
                if (c.state === 'running' && !c.isStopped) c.currentTime = end;
            });
        }
        // The page: a playback with sound. go(ms) shows frames for so long, as the page does; a view that stands has none.
        function gmPage(model, options) {
            var p = P.create({ speed: 2 }), sound = A.create(Object.assign({ context: gmContext, clock: function () { return page.now; } }, options)), page = { p: p, sound: sound, now: 0, x: 0 }, layout = L.create(model, null);
            page.camera = function () { return { view: gmSight(page.x), width: 1600, height: 900, world: page.isEmpty ? null : world }; };
            page.tick = function () { var r = P.advance(p, page.now); A.feed(sound, p, r, P.status(p), layout, page.camera(), page.now); return r; };
            page.go = function (ms) { for (var end = page.now + ms; page.now < end;) { page.now += 20; gmRun(0.02); if (P.isRunning(p)) { page.x += 100; page.tick(); A.move(sound, page.camera(), page.now); } } };
            P.open(p, model, { position: 0 });
            page.tick();
            return page;
        }
        // The value a parameter really has at a time, from its changes in the order of their times.
        function gmAt(param, time) { var v = param.value, from = 0, to = v, over = 1; param.events.concat([['to', 0, time, 1]]).sort(function (a, b) { return a[2] - b[2]; }).forEach(function (e) { if (e[2] > time) return; v = to + (v - to) * Math.exp(-(e[2] - from) / over); from = e[2]; to = e[1]; over = e[3]; }); return v; }
        function gmIsHeard() { return sound.isAllowed && !sound.isHidden && (sound.isReplay || page.now < sound.endsAt); }
        function gmLevel(param) { var last = param.events[param.events.length - 1]; return last ? last[1] : param.value; }
        """;

    private static ActivityScripts Playing(string options = "{}") =>
        Create().Run(Audio).Run($"var page = gmPage(gmLoaded([gmStory(gmQuiet(12, {{ 6: {{ files: gmFiles('A', 1, 200) }} }}))]), {options}), sound = page.sound;");

    [Fact]
    public void While_the_sound_is_off_there_is_no_engine()
    {
        var scripts = Playing().Run("A.unlock(sound); P.play(page.p); A.start(sound, page.p); page.go(30000); A.stop(sound); A.setVisible(sound, false); A.setVisible(sound, true); A.dispose(sound);");

        Assert.Equal("Live 12", scripts.Text("gmState(page.p)"));
        Assert.Equal(0, scripts.Number("contexts.length"));
    }

    [Fact]
    public void A_stored_choice_waits_for_the_person_and_a_story_that_runs_by_itself_stays_silent()
    {
        var scripts = Playing("{ isOn: true }").Run("P.play(page.p); page.go(500);");
        Assert.Equal(0, scripts.Number("contexts.length"));

        scripts.Run("A.unlock(sound);").Run("var still = contexts[0].made; page.go(30000);");
        Assert.Equal(1, scripts.Number("contexts.length"));
        Assert.Equal("Live 12", scripts.Text("gmState(page.p)"));
        Assert.Equal(scripts.Number("still"), scripts.Number("contexts[0].made"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.bedGate.gain) + gmLevel(sound.graph.flightGate.gain)"));
    }

    [Fact]
    public void A_replay_sounds_to_its_end_and_then_the_engine_sleeps_with_nothing_left_of_the_notes()
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("gmRun(1); contexts[0].isBuilt = true; var kept = contexts[0].connected, lasting = contexts[0].live.length, voices = 0; P.play(page.p); page.tick(); A.start(sound, page.p);")
            .Run("while (P.isRunning(page.p)) { page.go(20); voices = Math.max(voices, sound.graph.voices.filter(function (v) { return v.isBell && !v.isReleased; }).length); } var ended = page.now;");

        Assert.Equal("running", scripts.Text("contexts[0].state"));
        Assert.InRange(scripts.Number("voices"), 2, 8);
        Assert.True(scripts.Is("gmIsHeard()"), "The last flight is not heard.");
        scripts.Run("page.go(7000);");
        Assert.False(scripts.Is("gmIsHeard()"));
        scripts.Run("page.go(1000);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.gate.gain) + gmLevel(sound.graph.bedGate.gain) + gmLevel(sound.graph.flightGate.gain)"));
        Assert.Equal(0, scripts.Number("contexts[0].jumps"));
        Assert.Equal(0, scripts.Number("sound.graph.voices.length"));
        Assert.Equal(scripts.Number("kept"), scripts.Number("contexts[0].connected"));
        Assert.Equal(scripts.Number("lasting"), scripts.Number("contexts[0].live.length"));
    }

    [Fact]
    public void The_oldest_bell_makes_room_for_a_ninth()
    {
        var scripts = Create().Run(Audio).Run("""
            var others = {}; gmRange(1, 200).forEach(function (i) { others[i] = { files: gmFiles('M', 0, 40) }; });
            var page = gmPage(gmLoaded([gmStory(gmQuiet(200, others, 60))], gmRange(0, 200).map(function () { return 0; })), {}), sound = page.sound, most = 0, released = 0;
            P.setSpeed(page.p, 8); A.setOn(sound, true, page.p);
            """).Run("P.play(page.p); page.tick(); A.start(sound, page.p); while (P.isRunning(page.p)) { page.go(20); var bells = sound.graph.voices.filter(function (v) { return v.isBell; }), left = bells.filter(function (v) { return !v.isReleased; }).length; most = Math.max(most, left); released = Math.max(released, bells.length - left); }");

        Assert.Equal(8, scripts.Number("most"));
        Assert.True(scripts.Number("released") > 0);
    }

    [Theory]
    [InlineData("P.pause(page.p); page.tick();")] // whoever pauses it: the page needs no command of its own for it
    [InlineData("A.stop(sound);")]
    [InlineData("A.setVisible(sound, false);")]
    public void Stopped_or_hidden_the_engine_sleeps_within_eight_seconds(string act)
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("P.play(page.p); page.tick(); A.start(sound, page.p); page.go(4000);").Run(act);

        Assert.False(scripts.Is("gmIsHeard()"));
        scripts.Run("gmRun(8);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.gate.gain)"));
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("P.play(page.p); page.tick(); A.start(sound, page.p); A.setVisible(sound, false);", 8)] // hidden before the browser answered
    public void Switched_on_with_nothing_to_play_the_engine_sleeps(string act, int seconds)
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p); " + act).Run($"gmRun({seconds});");

        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.gate.gain) + gmLevel(sound.graph.bedGate.gain)"));
        // A new commit wakes it for one bell.
        scripts.Run("A.setVisible(sound, true); P.pause(page.p); page.tick(); P.next(page.p);").Run("var made = contexts[0].made; page.tick();");
        Assert.True(scripts.Number("contexts[0].made") > scripts.Number("made"));
        Assert.Equal("running", scripts.Text("contexts[0].state"));
        // What wakes it also says when it sleeps again: the one must not take the other back.
        Assert.InRange(scripts.Number("gmAt(sound.graph.gate.gain, contexts[0].currentTime + 0.2)"), 0.99, 1);
        Assert.InRange(scripts.Number("gmAt(sound.graph.gate.gain, contexts[0].currentTime + 7.8)"), 0, 0.001);
        scripts.Run("gmRun(8);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
    }

    [Fact]
    public void A_replay_that_runs_is_heard_again_when_the_view_is_back()
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("P.play(page.p); page.tick(); A.start(sound, page.p); page.go(3000); A.setVisible(sound, false); gmRun(2);").Run("A.setVisible(sound, true);");

        Assert.Equal("running", scripts.Text("contexts[0].state"));
        Assert.Equal(3, scripts.Number("gmLevel(sound.graph.gate.gain) + gmLevel(sound.graph.bedGate.gain) + gmLevel(sound.graph.flightGate.gain)"));
        Assert.True(scripts.Is("gmIsHeard()"));
    }

    [Theory]
    [InlineData("P.pause(page.p); page.tick();")]
    [InlineData("P.pause(page.p);")] // nobody asked the playback since
    [InlineData("while (P.isRunning(page.p)) { page.now += 200; page.tick(); }")]
    public void A_replay_that_ended_while_the_view_was_hidden_stays_silent(string act)
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("P.play(page.p); page.tick(); A.start(sound, page.p); page.go(3000); A.setVisible(sound, false); gmRun(2);").Run(act).Run("A.setVisible(sound, true);").Run("gmRun(9);");

        Assert.False(scripts.Is("sound.isReplay"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.bedGate.gain) + gmLevel(sound.graph.flightGate.gain)"));
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
    }

    [Theory]
    [InlineData("while (P.isRunning(page.p)) page.go(200);")]
    [InlineData("page.go(1000); P.pause(page.p); page.tick();")]
    [InlineData("page.go(1000); P.pause(page.p);")]
    public void A_replay_that_ended_before_the_browser_allowed_the_sound_stays_silent(string act)
    {
        var scripts = Playing().Run("isRefused = true; A.setOn(sound, true, page.p); P.play(page.p); page.tick(); A.start(sound, page.p);").Run(act).Run("isRefused = false; A.unlock(sound);").Run("gmRun(9);");

        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.bedGate.gain) + gmLevel(sound.graph.flightGate.gain)"));
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
    }

    [Fact]
    public void Where_nothing_runs_there_is_nothing_to_start()
    {
        // At the newest commit the status says that it plays, but nothing does.
        var scripts = Create().Run(Audio).Run("var page = gmPage(gmLoaded([gmStory(gmQuiet(3))]), {}), sound = page.sound; P.goLive(page.p); while (P.isRunning(page.p)) page.go(200); A.setOn(sound, true, page.p);")
            .Run("A.start(sound, page.p);").Run("gmRun(9);");

        Assert.True(scripts.Is("P.status(page.p).isPlaying && !P.isRunning(page.p)"));
        Assert.False(scripts.Is("sound.isReplay"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.bedGate.gain)"));
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
    }

    [Theory]
    [InlineData("A.setVisible(sound, false); P.pause(page.p); page.tick();")]
    [InlineData("A.setVisible(sound, false); while (P.isRunning(page.p)) { page.now += 200; page.tick(); }")]
    public void The_end_of_a_replay_is_noticed_while_nothing_is_heard(string act)
    {
        // What runs after it can be new commits, and those are no replay.
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("P.play(page.p); page.tick(); A.start(sound, page.p); page.go(1000);").Run(act);

        Assert.False(scripts.Is("sound.isReplay"));
    }

    [Fact]
    public void What_rang_when_the_view_was_hidden_is_not_heard_with_the_next_bell()
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("P.play(page.p); page.tick(); A.start(sound, page.p); page.go(3000); var rang = sound.graph.voices.length; A.setVisible(sound, false); var level = gmLevel(sound.graph.gate.gain); P.pause(page.p); page.tick(); gmRun(8);");

        Assert.True(scripts.Number("rang") > 1);
        Assert.Equal(0, scripts.Number("level"));
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        scripts.Run("A.setVisible(sound, true); P.next(page.p); page.tick();").Run("");
        Assert.Equal(1, scripts.Number("sound.graph.voices.length"));
        Assert.InRange(scripts.Number("gmAt(sound.graph.gate.gain, contexts[0].currentTime + 0.2)"), 0.99, 1);
    }

    [Fact]
    public void A_start_that_starts_nothing_leaves_the_bell_that_rings()
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("P.next(page.p); page.tick(); P.next(page.p); page.tick();").Run("A.start(sound, page.p);");

        Assert.Equal(2, scripts.Number("sound.graph.voices.filter(function (v) { return !v.isReleased; }).length"));
        Assert.False(scripts.Is("sound.isReplay"));
    }

    [Theory]
    [InlineData("A.setOn(sound, true, page.p);")]
    [InlineData("A.setOn(sound, true, page.p); gmRun(1); A.setVisible(sound, false); P.previous(page.p); page.tick(); A.setVisible(sound, true);")]
    public void The_first_commit_by_hand_is_heard(string act)
    {
        // Paused, and the playback answered before the sound was on or while it was hidden, but not since.
        var scripts = Playing().Run("P.next(page.p); page.tick(); P.next(page.p); page.tick();").Run(act).Run("P.next(page.p); page.tick();").Run("");

        Assert.Equal(1, scripts.Number("sound.graph.voices.length"));
    }

    [Fact]
    public void The_first_live_commit_is_heard()
    {
        var scripts = Create().Run(Audio).Run("""
            function story(n) { return gmLoaded([gmStory(gmQuiet(n))]); }
            var page = gmPage(story(3), {}), sound = page.sound; P.goLive(page.p); while (P.isRunning(page.p)) page.go(200);
            A.setOn(sound, true, page.p);
            """).Run("P.adopt(page.p, story(4)); while (page.p.position < 4) page.go(20);").Run("");

        Assert.Equal(1, scripts.Number("sound.graph.voices.filter(function (v) { return v.isBell; }).length"));
    }

    [Fact]
    public void A_resume_that_does_not_finish_keeps_one_note_and_not_all()
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("gmRun(1); isRefused = true; var made = contexts[0].made; for (var i = 0; i < 5; i++) { page.now += 3000; P.next(page.p); page.tick(); }");

        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
        Assert.Equal(scripts.Number("made"), scripts.Number("contexts[0].made"));
        Assert.Equal("The browser has not started the sound yet.", scripts.Text("A.problemOf(sound)"));
        scripts.Run("isRefused = false; A.unlock(sound);").Run("");
        Assert.Equal(1, scripts.Number("sound.graph.voices.length"));
        Assert.Equal("", scripts.Text("A.problemOf(sound)"));
        scripts.Run("gmRun(9);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
    }

    [Theory]
    [InlineData("P.next(page.p); page.tick();")]
    [InlineData("P.play(page.p); page.tick(); A.start(sound, page.p); while (P.isRunning(page.p)) { page.now += 200; page.tick(); }")] // the final chord
    public void What_waited_too_long_for_the_engine_is_not_heard_any_more(string act)
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("gmRun(1); isRefused = true; var made;").Run(act + " page.now += 2100; isRefused = false; made = contexts[0].made; A.unlock(sound);").Run("");

        Assert.Equal(0, scripts.Number("sound.graph.voices.length"));
        Assert.Equal(0, scripts.Number("gmLevel(sound.graph.bedGate.gain)"));
        scripts.Run("gmRun(1);");
        Assert.Equal("suspended", scripts.Text("contexts[0].state"));
    }

    [Fact]
    public void A_replay_that_goes_on_after_a_long_wait_is_heard_without_the_old_notes()
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("gmRun(1); isSlow = true; P.play(page.p); page.tick(); A.start(sound, page.p); page.go(1500); page.now += 2100; contexts[0].finish();").Run("");

        Assert.True(scripts.Is("sound.isReplay"));
        Assert.Equal(0, scripts.Number("sound.graph.voices.length"));
        Assert.Equal(1, scripts.Number("gmLevel(sound.graph.bedGate.gain)"));
    }

    [Fact]
    public void Without_a_map_nothing_is_heard_and_nothing_fails()
    {
        // The camera has no world while the map is empty. The state before the next commit and the end of the replay are still noticed.
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("P.play(page.p); page.tick(); A.start(sound, page.p); page.go(1000); page.isEmpty = true; var made = contexts[0].made; page.go(2000);");
        Assert.Equal(scripts.Number("made"), scripts.Number("contexts[0].made"));
        Assert.True(scripts.Is("sound.isReplay"));

        scripts.Run("while (P.isRunning(page.p)) page.go(200);");
        Assert.False(scripts.Is("sound.isReplay"));
        Assert.Equal("Paused", scripts.Run("P.previous(page.p); P.previous(page.p); page.tick();").Text("sound.state"));
        scripts.Run("gmRun(9);").Run("page.isEmpty = false; P.next(page.p); page.tick();").Run("");
        Assert.Equal(1, scripts.Number("sound.graph.voices.length"));
    }

    [Fact]
    public void A_replay_whose_engine_wakes_late_is_heard_from_there()
    {
        var scripts = Playing("{ changed: function () { told++; } }").Run("var told = 0; A.setOn(sound, true, page.p);").Run("gmRun(1); told = 0; isSlow = true; P.play(page.p); page.tick(); A.start(sound, page.p); page.go(4000); var before = sound.graph.voices.length;");
        Assert.Equal(0, scripts.Number("before"));

        scripts.Run("contexts[0].finish();").Run("");
        Assert.InRange(scripts.Number("sound.graph.voices.length"), 1, 3);
        Assert.Equal(1, scripts.Number("gmLevel(sound.graph.bedGate.gain)"));
        Assert.Equal(1, scripts.Number("told"));
        Assert.Equal("", scripts.Text("A.problemOf(sound)"));
        scripts.Run("page.go(2000);");
        Assert.True(scripts.Number("sound.graph.voices.length") > 0);
    }

    [Fact]
    public void An_engine_that_cannot_be_built_is_closed_and_not_tried_at_every_press()
    {
        var scripts = Playing("{ context: function () { var c = gmContext(); c.createConvolver = function () { throw new Error('no room'); }; return c; } }").Run("window.console = { warn: function () { } }; A.setOn(sound, true, page.p); A.unlock(sound); A.unlock(sound); P.play(page.p); A.start(sound, page.p);");

        Assert.Equal(["closed"], scripts.Get<string[]>("contexts.map(function (c) { return c.state; })"));
        Assert.Equal("This browser cannot play sound: no room", scripts.Text("A.problemOf(sound)"));
        scripts.Run("A.setOn(sound, false); A.setOn(sound, true, page.p);");
        Assert.Equal(["closed", "closed"], scripts.Get<string[]>("contexts.map(function (c) { return c.state; })"));
    }

    [Theory]
    [InlineData("gmRun(1);")] // asleep, and the browser has not said so yet
    [InlineData("isSlow = true; gmRun(1); P.next(page.p); page.tick();")] // on its way back
    [InlineData("")]
    public void It_is_closed_whatever_it_is_doing(string act)
    {
        var scripts = Playing().Run("sleepsLate = true; A.setOn(sound, true, page.p);").Run(act + " A.dispose(sound);").Run("gmRun(2);");

        Assert.Equal("closed", scripts.Text("contexts[0].state"));
    }

    [Fact]
    public void Opened_and_left_again_and_again_no_engine_stays()
    {
        var scripts = Create().Run(Audio).Run("var model = gmLoaded([gmStory(gmQuiet(12))]), i = 0, page;");
        for (var i = 0; i < 40; i++)
            scripts.Run("page = gmPage(model, {}); A.setOn(page.sound, true, page.p); P.play(page.p); page.tick(); A.start(page.sound, page.p);").Run("page.go(i % 4 * 400); if (i % 3 === 0) A.setVisible(page.sound, false); if (i % 5 === 0) gmRun(1); A.dispose(page.sound); i++;").Run("gmRun(1);");

        Assert.Equal(40, scripts.Number("contexts.length"));
        Assert.True(scripts.Is("contexts.every(function (c) { return c.state === 'closed' && c.live.length === 0; })"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Glass")]
    [InlineData("Deep")]
    [InlineData("Sparse")]
    [InlineData("Blade")]
    public void What_the_room_gives_back_to_itself_becomes_less(string preset)
    {
        // Every way from a delay back to one goes through a filter that adds nothing and a gain below 1. The other one mixes the four without adding to them.
        var scripts = Playing($"{{ tuning: A.tuningOf('{preset}') }}").Run("""
            A.setOn(sound, true, page.p);
            var all = contexts[0].all, lines = all.filter(function (n) { return n.kind === 'delay'; }), damps = lines.map(function (l) { return l.to[0]; }), gains = damps.map(function (d) { return d.to[0]; });
            var mix = gains[0].to.filter(function (n) { return n.kind === 'gain' && n.to.length === lines.length; })[0];
            """);

        Assert.Equal(4, scripts.Number("lines.length"));
        Assert.True(scripts.Is("damps.every(function (d) { return d.kind === 'filter' && d.Q.value <= -3; })"));
        Assert.True(scripts.Is("gains.every(function (g, i) { return g.gain.value > 0.5 && g.gain.value < 1 && g.to.indexOf(lines[i]) >= 0 && g.to.indexOf(mix) >= 0; })"));
        Assert.Equal(-0.5, scripts.Number("mix.gain.value")); // 1 - 2/n on the diagonal and -2/n beside it: the energy stays
    }

    [Fact]
    public void The_filters_have_the_width_the_tuning_says()
    {
        // A lowpass takes its Q in dB, and 0.7 is about -3 there.
        var scripts = Playing().Run("A.setOn(sound, true, page.p);");

        Assert.Equal(scripts.Number("20 * Math.log10(T.bedQ)"), scripts.Number("sound.graph.bedTone.Q.value"), 6);
        Assert.Equal(2, scripts.Number("contexts[0].all.filter(function (n) { return n.kind === 'filter' && n.Q.value === T.flightQ; }).length"));
    }

    /// <summary>The pads of Blade take the vibrato from one oscillator that stays: a voice that is over must leave it.</summary>
    [Fact]
    public void A_replay_in_Blade_leaves_nothing_of_its_notes()
    {
        var scripts = Playing("{ isOn: true, tuning: A.tuningOf('Blade') }").Run("""
            function lasting() { return contexts[0].live.filter(function (n) { return n.stopAt === Infinity; }).length; } // a sleeping engine lets go of the others when it wakes
            A.unlock(sound); var g = contexts[0], stays = g.connected, sources = lasting(); P.play(page.p); page.tick(); A.start(sound, page.p); g.isBuilt = true;
            var voices = 0; for (var i = 0; i < 200 && P.isRunning(page.p); i++) { page.go(200); voices = Math.max(voices, sound.graph.voices.length); }
            gmRun(30);
            """);

        Assert.True(scripts.Number("voices") >= 5);
        Assert.Equal(0, scripts.Number("g.jumps"));
        Assert.Equal(0, scripts.Number("sound.graph.voices.length"));
        Assert.Equal(scripts.Number("stays + (sound.graph.wide ? 5 : 0)"), scripts.Number("g.connected"));
        Assert.Equal(scripts.Number("sources + (sound.graph.wide ? 2 : 0)"), scripts.Number("lasting()"));
        Assert.Equal("suspended", scripts.Text("g.state"));
    }

    [Theory]
    [InlineData("A.setOn(sound, false);")]
    [InlineData("A.dispose(sound);")]
    public void Off_or_gone_it_fades_and_the_engine_is_closed(string act)
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("P.play(page.p); page.tick(); A.start(sound, page.p); page.go(3000);").Run(act);

        Assert.Equal("running", scripts.Text("contexts[0].state")); // it is not cut off
        scripts.Run("page.go(500);");
        Assert.Equal("closed", scripts.Text("contexts[0].state"));
        Assert.Equal(1, scripts.Number("contexts.length"));
    }

    [Fact]
    public void A_browser_that_refuses_gets_no_notes_for_later()
    {
        var scripts = Playing().Run("isRefused = true; A.setOn(sound, true, page.p);").Run("var made = contexts[0].made; P.play(page.p); page.tick(); A.start(sound, page.p); page.go(4000);");
        Assert.Equal(scripts.Number("made"), scripts.Number("contexts[0].made"));

        // The next time the person presses something it is allowed, and the replay is heard from there.
        scripts.Run("isRefused = false; A.unlock(sound);").Run("page.go(3000);");
        Assert.Equal(1, scripts.Number("contexts.length"));
        Assert.True(scripts.Number("contexts[0].made") > scripts.Number("made"));
        Assert.Equal(1, scripts.Number("gmLevel(sound.graph.bedGate.gain)"));
    }

    [Fact]
    public void A_browser_without_audio_says_so_and_nothing_else_happens()
    {
        var scripts = Playing("{ context: null }").Run("window.console = { warn: function () { } }; A.setOn(sound, true, page.p); P.play(page.p); page.tick(); A.start(sound, page.p); page.go(3000); A.stop(sound); A.dispose(sound);");

        Assert.StartsWith("This browser cannot play sound", scripts.Text("sound.problem"));
        Assert.True(scripts.Number("page.p.position") > 1);
    }

    [Fact]
    public void Nothing_that_stays_is_set_at_once_while_it_sounds()
    {
        // The nodes of a note get their values before it begins; every other value goes to the next one in some time.
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run("""
            var g = sound.graph, shared = [g.gate.gain, g.air.gain, g.dry.gain, g.send.gain, g.bellTone.frequency, g.bedGate.gain, g.bedRoom.gain, g.bedTone.frequency, g.flight.gain, g.flightGate.gain, g.flightTone.frequency, g.flightPan.pan].concat(g.low.map(function (o) { return o.frequency; }));
            var first = shared.map(function (s) { return s.value; }), kinds = new Set(), count = 0;
            shared.forEach(function (s) { var add = s.setTargetAtTime; s.setTargetAtTime = function () { count++; return add.apply(s, arguments); }; ['setValueAtTime', 'linearRampToValueAtTime'].forEach(function (n) { s[n] = function () { kinds.add(n); return s; }; }); });
            P.play(page.p); page.tick(); A.start(sound, page.p); page.go(12000);
            """);

        Assert.True(scripts.Number("count") > 100);
        Assert.Equal(0, scripts.Number("kinds.size"));
        Assert.True(scripts.Is("shared.every(function (s, i) { return s.value === first[i]; })"));
    }

    [Fact]
    public void The_real_way_of_the_camera_is_heard_and_not_only_its_goal()
    {
        // `snapshot` answers with the place the camera goes to: from one frame to the next it is there, and nothing would be heard.
        var scripts = Create().Run("""
            function fly(viewOf) {
                var c = C.create({}), state = A.createFlight(), most = -99;
                C.resize(c, 1600, 900, null, 0); C.setWorld(c, world, 0); C.setFollowing(c, true, 0); C.target(c, { left: 100, top: 100, right: 400, bottom: 300 }, 100, 9000);
                for (var t = 100; t < 5000; t += 16) { C.update(c, t); most = Math.max(most, A.flightFor(state, viewOf(c), size, world, t).level); }
                return most;
            }
            """);

        Assert.InRange(scripts.Number("fly(function (c) { return c.view; }) - T.flightFloor"), 10, scripts.Number("T.flightTop - T.flightFloor"));
        Assert.Equal(scripts.Number("T.flightFloor"), scripts.Number("fly(function (c) { return C.snapshot(c).view; })"));
    }

    /// <summary>A replay ends at Now. With Live off it stands still there at once, and has the chord of its end all the same.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("P.setLive(page.p, false);")]
    public void A_replay_ends_with_its_chord_with_live_on_and_off(string choice)
    {
        var scripts = Playing().Run("A.setOn(sound, true, page.p);").Run(choice + "P.play(page.p); page.tick(); A.start(sound, page.p); while (P.isRunning(page.p)) page.go(20);");
        Assert.Equal(choice.Length == 0 ? "Live 12" : "Paused 12", scripts.Text("gmState(page.p)"));
        Assert.True(scripts.Is("gmIsHeard()"));
        scripts.Run("page.go(8000);");
        Assert.False(scripts.Is("gmIsHeard()"));
    }

    /// <summary>Without commits the playback is Idle also with Live off: then a save is not heard.</summary>
    [Fact]
    public void A_save_on_a_branch_without_commits_is_heard_in_live_only()
    {
        foreach (var (choice, expected) in new[] { ("", "Idle"), ("P.pause(page.p);", "Paused") })
            Assert.Equal(expected, Playing().Run("P.adopt(page.p, gmLoaded([gmStory([])]));" + choice + "A.setOn(sound, true, page.p);").Text("sound.state"));
    }
}
