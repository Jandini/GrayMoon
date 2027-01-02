// Branch Activity: what the replay of a story sounds like. Three layers: the bed (the place), the bells (the commits) and the flight (the camera), in one room
// whose size is the height of the camera. The playback and the camera give the rhythm and the movement; the sound has none of its own.
//
// The first half is the score. It is pure: time is an argument (milliseconds, unless a name says something else), there is no audio, no timer and no
// Math.random, so the same history gives the same notes on every replay and machine. The second half is the player, the only code that touches Web Audio.
//
// Levels are in dBFS before the limiter: the peak of a note, the RMS of bed and flight. The sum of these levels stays at most at `cap`. What the peaks of bed and flight
// and the return of the room add to it is for the limiter.
//
// Tonality: D without a beat. Bells take the pentatonic scale D E F# A B. Two notes are held back: G#5 sounds once, for the largest commit, and the third
// of the bass, F#3, once in the last chord. A bell that would be F#3 because it is an octave lower takes the fifth below instead.
//
// The preset Blade is a dark analogue score: another scale (MODES), and larger commits are pads of two sawtooths behind a filter that opens. Only there does a voice
// change its pitch: it reaches its note from a little below, a pad gets a late vibrato, and a commit that mostly deletes sinks while it dies away. Nothing in it is taken
// from a film: which note a commit has comes from its SHA, and no place has two notes one after the other that somebody chose.
//
// In Live it is an atmosphere that comes with the work and goes with it: a small note for a file that is saved, when its ring begins on the map, the full voice for a commit, and a
// bed below them. When nothing was saved for a while there is silence, and the engine sleeps. It is quieter than a replay, and there are only so many notes in a minute.
//
// What it does not say with sound: the pointer, a selection, a search, loading, errors. Nothing here is information that is not on the screen.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    // Everything that was chosen by feeling. What an ear decides is changed here and nowhere else.
    const TUNING = {
        hasBed: true, hasBells: true, hasFlight: true, hasRoom: true, // each layer can be heard alone
        cap: -9,
        // The bed.
        bedLevel: -30, bedDark: 350, bedBright: 1400, bedQ: 0.7, bedThirdFrom: 0.6, bedIn: 2500, bedOut: 1500, bedGlide: 400, bedDetune: 4,
        lfoRate: 0.07, lfoLevel: 2, lfoFilter: 0.15, densityWindow: 20000, swellLevel: -34, swellMs: 1500,
        // The bells.
        bellQuiet: -20, bellLoud: -14, bellShort: 1200, bellLong: 2600, bellAttack: 5, bellOctave: 0, bellTone: 5000, bellWarmTone: 1600, warmth: 1,
        partial: -14, fifth: -16, octave: -10, largeFrom: 64, fullWeight: 1024, slowDecay: 1.3,
        notesPerSecond: 6, together: 160, crowdGain: 3, voices: 8, liveEvery: 2000,
        ornamentRoom: 500, ornamentStep: 70, graceLevel: -9, graceDecay: 350, manyAdded: 4, fallAfter: 220, fallLevel: -5, mergeWithin: 400,
        // The largest commit, and the end.
        peakTimes: 4, peakLevel: -14, quietMs: 400, quietLevel: -6, bloomLevel: -12, bloomAttack: 600, bloomDecay: 5000, finalLevel: -12, finalAttack: 1200, finalDecay: 6000,
        // The flight.
        flightFloor: -46, flightTop: -26, flightDark: 300, flightBright: 1600, flightQ: 6, flightRise: 250, flightFall: 900, flightHold: 450, flightLeast: 0.05, flightPan: 0.4, flightPanMs: 300,
        flightGivesFrom: -30, bedGives: 3, settleFrom: 0.35, settleEvery: 1500, settleRest: 150, settleLevel: -28, settleAttack: 150, settleDecay: 1200,
        // The room, far and near.
        roomMs: 400, wetFar: 0.6, wetNear: 0.15, dryFar: -6, dryNear: 0, toneFar: 1800, toneNear: 5000, bedFar: 3, bedNear: -4, widthFar: 1, widthNear: 0.4, mostPan: 0.6,
        reverbDecay: 4500, reverbTone: 3500, reverbLevel: -5,
        // The end of the chain. Web Audio makes everything behind a compressor louder; `master` takes that back, see `makeUp`.
        limitFrom: -9, limitRatio: 20, limitAttack: 3, limitRelease: 250, master: 0,

        // Live. A save: the same file again within `saveAgain` is softer by `saveFall`, down to `saveLeast`. More than `sweepFrom` at once are one sweep of as many notes. Then the bed
        // (levels as those above, not on top of them), when it goes, and how many saves in a minute open its filter up to the middle.
        saveLevel: -30, saveLeast: -42, saveFall: 4, saveAgain: 30000, saveAttack: 8, saveDecay: 500, savePartial: -14, saveDeletedTone: 1200, sweepFrom: 4, sweepStep: 90, sweepFall: 3,
        savesPerSecond: 2, savesPerMinute: 20, savesAtOnce: 6, saveEvery: 3000, liveBed: -36, liveIn: 4000, liveLongAfter: 180000, liveLongBed: -44, liveLongGlide: 60000,
        liveOut: 45000, liveFade: 8000, liveRest: 600000, liveBusy: 30,
        // What only Blade uses. These values change nothing; null: there is no such thing.
        mode: 'Major', hasOrnaments: true, bedWave: '', chordWave: 'triangle',
        // A commit from `padFrom` of the full weight on is a pad, as long as not too many ring.
        padFrom: 2, padQuiet: -25, padLoud: -20, padShort: 2500, padLong: 5000, padRiseShort: 300, padRiseLong: 700, padDetune: 7, padWarmDetune: 12, padQ: 1.4,
        padLow: 250, padLeast: 700, padHigh: 2200, padWarm: 900, padClose: 450, padSagClose: 300, mostPads: 3, padEvery: 700, chordHigh: 1600,
        bend: 0, bendAdded: 0, bendMs: 60, vibrato: 0, vibratoRate: 5.2, vibratoAfter: 600, vibratoIn: 800, sag: 0,
        drumLevel: null, drumFrom: 55, drumTo: 38, drumFall: 180, drumDecay: 900, drumThump: 120,
        humTop: null, humDetune: 11, doppler: 0, dopplerMs: 400, flutter: 0, flutterRate: 7
    };

    /** The themes, for the person to choose from: what each has other than TUNING. Settings shows the names in this order. */
    const PRESETS = {
        Glass: { bellQuiet: -17, flightTop: -32 },
        Deep: { flightTop: -24, bellOctave: -1, bellShort: 1800, bellLong: 3600, reverbDecay: 6000 },
        Sparse: { bellQuiet: -26, bellLoud: -26, crowdGain: 0 },
        Blade: {
            mode: 'Blade', hasOrnaments: false, bedWave: 'sawtooth', chordWave: 'sawtooth',
            bedLevel: -31, bedDark: 200, bedBright: 900, bedGlide: 900, bedDetune: 9, lfoRate: 0.05, swellMs: 2000,
            bellQuiet: -24, bellLoud: -20, quietMs: 600, quietLevel: -8, bloomAttack: 1500, bloomDecay: 7000, finalAttack: 2000, finalDecay: 8000,
            flightTop: -26, settleLevel: -34, flightDark: 180, flightBright: 1100, flightQ: 3, flightPan: 0.7,
            wetFar: 0.75, wetNear: 0.3, reverbDecay: 8000, reverbTone: 2800, reverbLevel: -6,
            padFrom: 0.35, bend: 45, bendAdded: 60, vibrato: 9, sag: 40, peakLevel: -22, drumLevel: -19, humTop: -29, doppler: 15, flutter: 1.5
        }
    };

    const STRUCTURAL = 3; // as in activity-playback.js
    const SLOW_SPEED = 1; // the lowest speed of a replay: there is time for a note to ring longer, by `slowDecay`. Live and a single step have no speed.
    const IS_MERGE = 1, IS_INTEGRATION = 2; // BranchHistoryCommitFlags
    /**
     * The notes of a preset: scale in half tones from D4. As indexes of the scale: opening, lowest and held, the one that no commit sounds. By degree: below, how many degrees a
     * fifth below is, or a fourth where that is not in the scale; second, the next degree with a major second above it in the scale. In Hertz: roots, the bass of the
     * repositories in turn; swells, what sounds when one arrives; peak and bloom, the largest commit; chord, the end, with the share of each voice; bed; resonators of the flight.
     */
    const MODES = {
        Major: {
            scale: [0, 2, 4, 7, 9], opening: 5, lowest: -5, held: -3, below: [2, 3, 3, 3, 3], second: [0, 1, 1, 3, 3], // D E F# A B; D5, D3, F#3
            roots: [-24, -17, -19, -27].map(halfTones), swells: [-17, -10, -12, -15].map(halfTones), // D2 A2 G2 B1, and their fifths; that of B1 is a third of D, so it gets its octave
            peak: halfTones(18), bloom: [-12, -5, 2].map(halfTones), // G#5; D3 A3 E4
            chord: [[halfTones(-24), 0.28], [halfTones(-17), 0.22], [halfTones(-12), 0.2], [halfTones(-8), 0.16], [halfTones(7), 0.14]], // D2 A2 D3 F#3 A4
            bed: [-24, -17, -12, -5].map(halfTones), resonators: [-12, -5].map(halfTones)
        },
        Blade: {
            scale: [0, 3, 5, 7, 10], opening: 5, lowest: -5, held: -4, below: [3, 2, 3, 3, 3], second: [1, 1, 2, 2, 4], // D F G A C; D5, D3, F3
            roots: [-24, -21, -26, -19].map(halfTones), swells: [-17, -14, -19, -12].map(halfTones), // D2 F2 C2 G2; A2 C3 G2 D3
            peak: halfTones(14), bloom: [-12, -5, -2, 2].map(halfTones), // E5; D3 A3 C4 E4. The E is in no scale and no commit
            chord: [[halfTones(-24), 0.28], [halfTones(-17), 0.22], [halfTones(-12), 0.2], [halfTones(-9), 0.16], [halfTones(2), 0.14]], // D2 A2 D3 F3 E4
            bed: [-24, -17, -12, -14].map(halfTones), resonators: [-12, -5].map(halfTones)
        }
    };
    const PARTIAL = 2.76; // of a bell, times its frequency
    const BELLS = ['bell', 'ornament', 'peak', 'pad', 'save']; // the notes of commits and files; the others belong to the place
    const TO_60_DB = Math.log(1000);
    const NEAREST_K = 2.5, FARTHEST_K = 1.5; // MAX_FRAME_K and MAX_OVERVIEW_K of the camera
    const MAX_TICK = 250; // as in the camera and the playback
    const CUT_PAN = 0.25, CUT_ZOOM = 0.35; // viewports and ln(k) in one frame, more than what the camera can do in it: that is a jump and not a flight
    const NOISE_SECONDS = 4, SEED = 20261226;
    const FIFTH = Math.pow(2, 7 / 12), THUMP = 0.6; // THUMP: the noise of the drum, as a part of its sine

    /** The frequency so many half tones from D4. */
    function halfTones(n) { return 440 * Math.pow(2, (n - 7) / 12); }
    /** The newest commits are what is awaited: Live, and Idle, where there are none yet. */
    function isLiveState(state) { return state === 'Live' || state === 'Idle'; }
    /** The state of the playback for the sound. Without commits it is Idle also with Live off, and then nothing may sound, as where somebody stopped. */
    function heardAs(status) { return status.state === 'Idle' && !status.live ? 'Paused' : status.state; }

    function degreeOf(index) { return (index % 5 + 5) % 5; }
    function pitch(mode, index) { return halfTones(mode.scale[degreeOf(index)] + 12 * Math.floor(index / 5)); }
    function below(mode, index) { const at = index - mode.below[degreeOf(index)]; return at === mode.held ? at + 1 : at; }
    function octaveBelow(mode, index) { return index - 5 === mode.held ? below(mode, index) : index - 5; }
    function amplitude(level) { return Math.pow(10, level / 20); }
    function decibel(value) { return 20 * Math.log10(value); }
    function clamp(v, least, most) { return Math.max(least, Math.min(most, v)); }
    function mix(a, b, share) { return a + (b - a) * share; }
    /** Between two frequencies, as an ear hears it. */
    function mixTone(a, b, share) { return a * Math.pow(b / a, share); }
    function random(seed) { return function () { seed = (seed * 48271) % 2147483647; return seed / 2147483647; }; }

    /** A theme that exists: `name`, or the one for somebody who never chose. */
    function themeOf(name) { return Object.keys(PRESETS).indexOf(name) >= 0 ? name : 'Blade'; }
    function tuningOf(preset) { return Object.assign({}, TUNING, PRESETS[preset]); }

    // The score.

    /**
     * What is known of a story before it sounds. `previous`: the score of older data or another schedule, whose notes can still ring.
     *   steps     per step: index (of the scale), kind, weight (0 to 1), warmth (0: new files only, 1: files an earlier commit touched), root (which of the roots its repository has), isFirst
     *   density   per step: how much happens around it, 0 to 1
     *   peak      the largest commit, or -1 when none stands out
     */
    function prepare(model, schedule, tuning, previous) {
        const t = tuning || TUNING, mode = MODES[t.mode], count = model.stepCount, size = new Float64Array(count), steps = [], touched = new Uint8Array(model.nodeCount), seen = new Set();
        for (let s = 0; s < count; s++) {
            const first = model.stepFirstEvent[s], end = model.stepFirstEvent[s + 1], kinds = { added: 0, modified: 0, deleted: 0 }, r = model.stepRepo[s], K = activity.model.KIND;
            let known = 0;
            for (let e = first; e < end; e++) {
                const kind = model.eventKind[e], from = model.eventFrom[e];
                size[s] += kind === K.modified ? 1 : STRUCTURAL;
                kinds[kind === K.added || kind === K.copied ? 'added' : kind === K.deleted ? 'deleted' : 'modified']++;
                if (touched[model.eventNode[e]] || (from >= 0 && touched[from])) known++;
            }
            for (let e = first; e < end; e++) touched[model.eventNode[e]] = 1;
            steps.push({
                index: s === 0 ? mode.opening : (parseInt(model.stepSha[s].slice(0, 8), 16) >>> 0) % 5 + 5 * (r % 2), kind: kindOf(model.stepFlags[s], kinds, end - first), added: kinds.added,
                weight: Math.min(1, Math.log2(1 + size[s]) / Math.log2(1 + t.fullWeight)), isLarge: size[s] >= t.largeFrom, warmth: end > first ? known / (end - first) : 0,
                root: r % mode.roots.length, repository: r, isFirst: !seen.has(r)
            });
            seen.add(r);
        }
        return {
            tuning: t, mode: mode, schedule: schedule, size: size, steps: steps, density: densityOf(size, schedule, t), peak: peakOf(size, t),
            // What sounded, in Live (`atRest`) and otherwise: times of the last notes; { at, end } of the pads; { at, attack, decay, level } of those that still ring; the last live commit. The times are those of the story: `shift` is
            // what lies between it at `speed` and the page, null when that is another one now. So a late frame changes neither which notes sound nor how loud they are.
            memory: previous ? Object.assign(previous.memory, { shift: null }) : { struck: [], pads: [], ringing: [], liveAt: -Infinity, shift: null, speed: 0, live: atRest() }
        };
    }

    function kindOf(flags, kinds, events) {
        if (flags & IS_MERGE) return flags & IS_INTEGRATION ? 'integration' : 'merge';
        return kinds.added * 2 > events ? 'added' : kinds.deleted * 2 > events ? 'deleted' : 'modified';
    }

    /** As a logarithm: one commit with thousands of files must not make the rest of the branch look empty. */
    function densityOf(size, schedule, t) {
        const density = new Float64Array(size.length), start = schedule.start, half = t.densityWindow / 2;
        let from = 0, to = 0, sum = 0, most = 0;
        for (let s = 0; s < size.length; s++) {
            for (; to < size.length && start[to] <= start[s] + half; to++) sum += Math.log2(1 + size[to]);
            for (; start[from] < start[s] - half; from++) sum -= Math.log2(1 + size[from]);
            density[s] = sum;
            most = Math.max(most, sum);
        }
        return density.map(function (v) { return most > 0 ? clamp(v / most, 0, 1) : 0; });
    }

    function peakOf(size, t) {
        const sorted = size.slice().sort(), median = sorted.length ? (sorted[(sorted.length - 1) >> 1] + sorted[sorted.length >> 1]) / 2 : 0;
        let peak = -1;
        for (let s = 0; s < size.length; s++) if (peak < 0 || size[s] >= size[peak]) peak = s;
        return peak >= 0 && size[peak] >= t.peakTimes * Math.max(1, median) ? peak : -1;
    }

    /**
     * What sounds after an `advance` of the playback. `result` and `status` are its answers, `room` is that of `flightFor`, `places` the world x of the repository
     * of each step in result.steps. `time`: { now, clock (of the playback), isReplay, before }, isReplay: a replay that the person started sounds; before: the state of the
     * playback at the last answer. Returns:
     *   notes   { after, kind, wave, frequency, level, attack, decay, pan, partial, fifth, below, octave, lower, tone, and what `still` has }. after, attack, decay in ms, decay to 60 dB less;
     *           partial, fifth and octave are shares of the fundamental, `below` and `lower` the frequencies of the last two. Kinds: bell, ornament, peak, pad, bloom, drum, swell, final
     *           In Live also save.
     *   bed     { root, cutoff, isWide (with the fifth above), level (of everything but the notes of the largest commit, in dB) }, null without a replay and where nothing happened in Live
     *   live    { level (of the bed), glide, isEntering, restAfter, fade }: something happened in Live. The bed goes to `level` in `glide` ms, from silence with isEntering. Without
     *           another one of these, everything fades `restAfter` ms later, in `fade` ms.
     * `result.isLive`: these are the first commits of a branch and just made, although the playback shows them as a story.
     * `result.saves`: the files whose ring began just now: { key (repository and path), kind (added, modified, deleted or reverted), x }.
     */
    function notesFor(score, result, status, room, places, time) {
        const t = score.tuning, m = score.memory, before = time.before, state = heardAs(status), answer = { notes: [], bed: null, live: null };
        if (time.isReplay) {
            const start = score.schedule.start, speed = status.speed, isJump = result.changed && result.steps.length === 0;
            if (m.shift === null || m.speed !== speed || isJump) { m.shift = time.now - time.clock / speed; m.speed = speed; }
            answer.bed = bedFor(score, result, status, time);
            result.steps.forEach(function (s, i) { replayed(score, s, answer.notes, { room: room, x: places[i], speed: speed, at: start[s] / speed + m.shift, after: (start[s] - start[result.steps[0]]) / speed }); });
            if (result.settled) add(score, answer.notes, time.clock / speed + m.shift, 0, score.mode.chord.map(function (c) { return chordOf(t, 'final', c[0], decibel(amplitude(t.finalLevel) * c[1]), t.finalAttack, t.finalDecay, t.chordHigh); }));
            return answer;
        }
        m.shift = null;
        // A story that goes on by itself is silent, also at its end. What is left is the next commit by hand, and a new one at the end.
        if (result.isLive || isLiveState(before) && isLiveState(state)) { happened(score, result, status, room, places, time.now, answer); return answer; }
        if (result.steps.length === 0 || (before !== 'Live' && before !== 'Paused') || (state !== 'Live' && state !== 'Paused')) return answer;
        if (t.hasBells && roomFor(score, time.now) > 0) add(score, answer.notes, time.now, 0, [voiceOf(score, result.steps[0], { room: room, x: places[0], isSlow: false, at: time.now })]);
        return answer;
    }

    // Live.

    /**
     * What Live knows: since when the atmosphere is there (null: it is not), when something happened last, the repositories that arrived since then; { at, count } of each file of
     * the last half minute; times of the saves and of their notes in the last minute; how many notes are left, and since when.
     */
    function atRest() { return { since: null, last: -Infinity, arrived: new Set(), files: new Map(), saves: [], sung: [], left: Infinity, leftAt: 0 }; }

    /** Files were saved or commits arrived while Live is on. */
    function happened(score, result, status, room, places, now, answer) {
        const t = score.tuning, live = score.memory.live, saves = (result.saves || []).filter(function (s) { return s.kind !== 'reverted'; });
        if (saves.length === 0 && result.steps.length === 0) return;
        const isEntering = live.since === null || now - live.last >= t.liveOut, root = score.steps.length === 0 ? 0 : score.steps[clamp(result.position - 1, 0, score.steps.length - 1)].root;
        if (isEntering) { live.since = now; live.arrived.clear(); }
        const isBack = isEntering && now - live.last >= t.liveRest && !result.steps.length;
        live.last = now;
        if (isBack && t.hasBed) arrive(score, answer.notes, now, root);
        if (result.steps.length > 0) committed(score, result.steps[0], { room: room, x: places[0], isSlow: false, at: now }, answer.notes);
        if (saves.length > 0) saved(score, saves, room, now, answer.notes);
        const isLong = now - live.since >= t.liveLongAfter;
        answer.bed = { root: score.mode.roots[root], cutoff: mixTone(t.bedDark, t.bedBright, Math.min(1, live.saves.length / t.liveBusy) / 2), isWide: false, level: 0 };
        answer.live = { level: isLong ? t.liveLongBed : t.liveBed, glide: isLong ? t.liveLongGlide : t.liveIn, isEntering: isEntering, restAfter: t.liveOut, fade: t.liveFade };
    }

    function arrive(score, notes, at, root) { const t = score.tuning; add(score, notes, at, 0, [chordOf(t, 'swell', score.mode.swells[root], t.swellLevel, t.swellMs / 2, t.swellMs, t.padWarm)]); }

    /** As in a replay where there is time for it. */
    function committed(score, step, how, notes) {
        const t = score.tuning, m = score.memory, root = score.steps[step].root, r = score.steps[step].repository;
        if (how.at - m.liveAt < t.liveEvery) return;
        m.liveAt = how.at;
        if (t.hasBed && !m.live.arrived.has(r)) arrive(score, notes, how.at, root);
        m.live.arrived.add(r);
        if (!t.hasBells) return;
        const all = ornamented(score, step, voiceOf(score, step, how)), room = roomFor(score, how.at);
        if (all.length <= room) add(score, notes, how.at, 0, all);
        else if (room > 0) add(score, notes, how.at, 0, [voiceOf(score, step, how)]);
    }

    /** A few are single notes, many are one sweep of the first by path. What is too much for the minute or the second is silent, and only opens the bed. */
    function saved(score, saves, room, now, notes) {
        const t = score.tuning, m = score.memory, live = m.live, isSweep = saves.length > t.sweepFrom;
        m.struck = m.struck.filter(function (at) { return at > now - 1000; }); // only commits ask for it (`roomFor`), and perhaps none comes
        live.files.forEach(function (f, key) { if (now - f.at >= t.saveAgain) live.files.delete(key); });
        live.saves = live.saves.filter(function (at) { return at > now - 60000; });
        live.sung = live.sung.filter(function (at) { return at > now - 60000; });
        const inSecond = live.sung.filter(function (at) { return at > now - 1000; }).length, ofSecond = isSweep ? (inSecond ? 0 : t.sweepFrom) : t.savesPerSecond - inSecond;
        live.left = Math.min(t.savesAtOnce, live.left + (now - live.leftAt) / t.saveEvery);
        live.leftAt = now;
        const most = Math.min(ofSecond, t.savesPerMinute - live.sung.length, Math.floor(live.left));
        saves.slice().sort(function (a, b) { return a.key < b.key ? -1 : a.key > b.key ? 1 : 0; }).forEach(function (s, i) {
            const known = live.files.get(s.key), count = known ? known.count + 1 : 0, after = i * t.sweepStep;
            live.files.set(s.key, { at: now, count: count });
            live.saves.push(now);
            if (i >= most || !t.hasBells) return;
            live.sung.push(now + after);
            live.left--;
            add(score, notes, now, after, [noteOf(score, s, Math.max(t.saveLeast, t.saveLevel - count * t.saveFall - (isSweep ? i * t.sweepFall : 0)), room)]);
        });
    }

    /** A file has the same note for as long as it has its name: one of the scale from D5 to D6. */
    function noteOf(score, save, level, room) {
        const t = score.tuning, mode = score.mode, isDeleted = save.kind === 'deleted', index = mode.opening + hashOf(save.key) % 6;
        return Object.assign({
            after: 0, kind: 'save', wave: 'sine', frequency: pitch(mode, isDeleted ? index - 5 : index), level: level, attack: t.saveAttack, decay: t.saveDecay, pan: panOf(t, room, save.x),
            partial: save.kind === 'added' ? amplitude(t.savePartial) : 0, fifth: 0, below: 0, octave: 0, lower: 0, tone: isDeleted ? t.saveDeletedTone : t.bellTone
        }, still());
    }

    /** FNV-1a, 32 bits, of the characters. */
    function hashOf(text) {
        let hash = 0x811c9dc5;
        for (let i = 0; i < text.length; i++) hash = Math.imul(hash ^ text.charCodeAt(i), 0x01000193);
        return hash >>> 0;
    }

    /** How many notes can begin at a time without being too many in the second before it. */
    function roomFor(score, at) {
        const m = score.memory;
        m.struck = m.struck.filter(function (s) { return s > at - 1000; });
        return score.tuning.notesPerSecond - m.struck.length;
    }

    function bedFor(score, result, status, time) {
        const t = score.tuning, steps = score.steps, start = score.schedule.start, at = clamp(result.position - 1, 0, steps.length - 1);
        const left = score.peak < 0 ? -1 : (start[score.peak] - time.clock) / status.speed, density = score.density[at];
        return {
            root: score.mode.roots[steps[at].root], cutoff: mixTone(t.bedDark, t.bedBright, density), isWide: density > t.bedThirdFrom,
            level: left > 0 && left <= t.quietMs ? t.quietLevel : 0
        };
    }

    /**
     * How many commits are too near to this one to be heard and are behind it, or -1 when it is one of those itself. The time is cut into equal parts and the most
     * significant commit of each is heard, so that it depends on schedule and speed only. Before the largest commit there is a moment without any.
     */
    function heardWith(score, step, speed) {
        const t = score.tuning, start = score.schedule.start, size = score.size, peak = score.peak, width = Math.max(t.together, 1000 / t.notesPerSecond) * speed, part = Math.floor(start[step] / width);
        let others = 0;
        if (peak >= 0 && step !== peak && start[step] < start[peak] && start[peak] - start[step] <= t.quietMs * speed) return -1;
        function isIn(s) { return s >= 0 && s < start.length && Math.floor(start[s] / width) === part; }
        for (let s = step - 1; isIn(s); s--, others++) if (step !== peak && (s === peak || size[s] >= size[step])) return -1;
        for (let s = step + 1; isIn(s); s++, others++) if (step !== peak && (s === peak || size[s] > size[step])) return -1;
        return others;
    }

    function replayed(score, step, notes, how) {
        const t = score.tuning, start = score.schedule.start, others = heardWith(score, step, how.speed), isPeak = step === score.peak, s = score.steps[step];
        how.isSlow = how.speed === SLOW_SPEED;
        if (s.isFirst && t.hasBed) add(score, notes, how.at, how.after, [chordOf(t, 'swell', score.mode.swells[s.root], t.swellLevel, t.swellMs / 2, t.swellMs, t.padWarm)]);
        if (others < 0 || (!isPeak && !t.hasBells)) return;
        if (isPeak) {
            const chord = score.mode.bloom.map(function (f, i, all) { return chordOf(t, 'bloom', f, decibel(amplitude(t.bloomLevel) / all.length), t.bloomAttack, t.bloomDecay, t.padHigh); });
            const top = Object.assign(bellOf(score, step, how), { kind: 'peak', frequency: score.mode.peak, level: t.peakLevel, fifth: 0, octave: 0 });
            add(score, notes, how.at, how.after, (t.drumLevel === null ? [] : [drumOf(t)]).concat(top, chord));
            return;
        }
        const bell = voiceOf(score, step, how);
        bell.level = Math.min(bell.kind === 'pad' ? t.padLoud : t.bellLoud, bell.level + t.crowdGain * (1 - 1 / (1 + others / 4)));
        const isCalm = (step === 0 || start[step] - start[step - 1] >= t.ornamentRoom * how.speed) && (step + 1 >= start.length || start[step + 1] - start[step] >= t.ornamentRoom * how.speed);
        const all = isCalm ? ornamented(score, step, bell) : [bell], room = roomFor(score, how.at);
        if (all.length <= room) add(score, notes, how.at, how.after, all);
        else if (room > 0) add(score, notes, how.at, how.after, [voiceOf(score, step, how)]);
    }

    /** `octave`: 0, or how many octaves lower. */
    function indexOf(score, step, octave) {
        const s = score.steps[step], mode = score.mode;
        if (s.kind === 'integration') return mode.lowest;
        let index = s.kind === 'merge' ? mode.second[s.index % 5] + 5 * Math.floor(s.index / 5) : s.index;
        for (let i = 0; i > octave; i--) index = octaveBelow(mode, index);
        if (s.kind === 'deleted') index = octaveBelow(mode, index);
        return index < mode.lowest ? index + 5 : index;
    }

    /** Where a world x is heard. */
    function panOf(t, room, x) { return clamp((x - room.middle) * room.scale * room.width, -t.mostPan, t.mostPan); }

    /** The bell of a commit, alone. */
    function bellOf(score, step, how) {
        const t = score.tuning, mode = score.mode, s = score.steps[step], index = indexOf(score, step, t.bellOctave), warm = clamp(s.warmth * t.warmth, 0, 1), room = how.room;
        const note = {
            after: 0, kind: 'bell', wave: 'sine', frequency: pitch(mode, index), level: s.kind === 'integration' ? t.bellQuiet : mix(t.bellQuiet, t.bellLoud, Math.min(1, s.weight / Math.min(1, t.padFrom))),
            attack: t.bellAttack, decay: mix(t.bellShort, t.bellLong, s.weight) * (how.isSlow ? t.slowDecay : 1),
            pan: panOf(t, room, how.x),
            partial: amplitude(t.partial) * (1 - warm), fifth: amplitude(t.fifth) * warm, below: pitch(mode, below(mode, index)), octave: s.isLarge ? amplitude(t.octave) : 0, lower: pitch(mode, octaveBelow(mode, index)),
            tone: mixTone(t.bellTone, t.bellWarmTone, warm)
        };
        Object.assign(note, still());
        // A voice has three oscillators.
        if (note.octave > 0) { if (note.partial > note.fifth) note.fifth = 0; else note.partial = 0; }
        return note;
    }

    /** What changes in a voice while it sounds: nothing. detune, bend, vibrato and sag are cents, see `play`. */
    function still() { return { detune: 0, bend: 0, vibrato: 0, sag: 0, cutoffFrom: 0, cutoffTo: 0 }; }

    /** A commit as a pad when it is large enough and there is room for one, or else as a bell. */
    function voiceOf(score, step, how) {
        const t = score.tuning, m = score.memory, s = score.steps[step], bell = bellOf(score, step, how);
        const count = s.kind === 'merge' && !t.hasOrnaments ? 2 : 1; // the second of a merge is a pad as well
        m.pads = m.pads.filter(function (p) { return p.end > how.at; });
        if (s.weight < t.padFrom || s.kind === 'integration' || m.pads.length + count > t.mostPads || m.pads.some(function (p) { return how.at - p.at < t.padEvery; })) return bell;
        const share = clamp((s.weight - t.padFrom) / (1 - t.padFrom), 0, 1), warm = clamp(s.warmth * t.warmth, 0, 1), index = indexOf(score, step, t.bellOctave - 1), isDeleted = s.kind === 'deleted';
        return Object.assign(bell, {
            kind: 'pad', wave: 'sawtooth', frequency: pitch(score.mode, index), level: mix(t.padQuiet, t.padLoud, share), attack: mix(t.padRiseShort, t.padRiseLong, share),
            decay: mix(t.padShort, t.padLong, share) * (how.isSlow ? t.slowDecay : 1), partial: 0, fifth: 0, lower: pitch(score.mode, octaveBelow(score.mode, index)),
            tone: isDeleted ? t.padSagClose : t.padClose, cutoffFrom: t.padLow, cutoffTo: mixTone(t.padLeast, mixTone(t.padHigh, t.padWarm, warm), share),
            detune: mix(t.padDetune, t.padWarmDetune, warm), bend: s.kind === 'added' ? t.bendAdded : t.bend, vibrato: t.vibrato, sag: isDeleted ? t.sag : 0
        });
    }

    /** With what tells the kind of the commit: added files rise to the bell, deleted ones fall from it, and a merge goes from a second to the octave. */
    function ornamented(score, step, bell) {
        const t = score.tuning, mode = score.mode, s = score.steps[step], index = indexOf(score, step, t.bellOctave - (bell.kind === 'pad' ? 1 : 0));
        function small(at, after, louder, decay) {
            return Object.assign({}, bell, { kind: 'ornament', frequency: pitch(mode, at === mode.held ? at - 1 : at), after: bell.after + after, level: bell.level + louder, decay: decay, partial: 0, fifth: 0, octave: 0 });
        }
        if (!t.hasOrnaments) return s.kind === 'merge' ? [bell, small(index + 1, 0, t.fallLevel, t.mergeWithin)] : [bell]; // a second, and nothing after it
        if (s.kind === 'deleted') return [bell, small(below(mode, index), t.fallAfter, t.fallLevel, bell.decay)];
        if (s.kind === 'merge') return [bell, small(index + 1, t.ornamentStep, t.fallLevel, t.mergeWithin), small(octaveBelow(mode, index), t.mergeWithin, t.fallLevel, bell.decay)];
        if (s.kind !== 'added') return [bell];
        const count = s.added >= t.manyAdded ? 2 : 1, graces = [];
        for (let i = count; i > 0; i--) graces.push(small(index - i, (count - i) * t.ornamentStep, t.graceLevel, t.graceDecay));
        bell.after += count * t.ornamentStep;
        return graces.concat(bell);
    }

    /** One voice of a chord, or the tone of an arrival. `high`: how far its filter opens, when it has one. */
    function chordOf(t, kind, frequency, level, attack, decay, high) {
        const note = Object.assign({ after: 0, kind: kind, wave: t.chordWave, frequency: frequency, level: level, attack: attack, decay: decay, pan: 0, partial: 0, fifth: 0, below: 0, octave: 0, lower: 0, tone: TUNING.bellTone }, still());
        return t.chordWave === 'sawtooth' ? Object.assign(note, { detune: t.padDetune, vibrato: t.vibrato, cutoffFrom: t.padLow, cutoffTo: high, tone: t.padClose }) : note;
    }

    /** Far away: a sine that falls, and a thump of noise that small speakers have too. */
    function drumOf(t) { return Object.assign(chordOf(TUNING, 'drum', t.drumTo, t.drumLevel, TUNING.bellAttack, t.drumDecay), { wave: 'sine' }); }

    /** Adds notes that belong together: they begin at `at` in the story, and `after` ms after this answer. When the sum would be over the cap, all of them are softer. */
    function add(score, notes, at, after, group) {
        const m = score.memory, t = score.tuning;
        m.ringing = m.ringing.filter(function (n) { return at < n.at + n.attack + n.decay; });
        const own = group.map(function (n) { return { at: at + n.after, attack: n.attack, decay: n.decay, level: amplitude(n.level) }; }), room = amplitude(t.cap) - reserved(t);
        // Rising is a line and falling is an exponential, so the sum of the notes is highest where one of them is.
        const share = own.concat(m.ringing).map(function (n) { return n.at + n.attack; }).filter(function (top) { return top >= at; })
            .reduce(function (least, top) { const mine = sumOf(own, top); return mine > 0 ? Math.min(least, (room - sumOf(m.ringing, top)) / mine) : least; }, 1);
        if (!(share > 0.001)) return;
        group.forEach(function (n, i) {
            n.level += decibel(share);
            n.after += after;
            own[i].level *= share;
            if (BELLS.indexOf(n.kind) >= 0) m.struck.push(own[i].at);
            if (n.kind === 'pad' || (n.kind === 'ornament' && n.wave === 'sawtooth')) m.pads.push({ at: own[i].at, end: own[i].at + n.attack + n.decay });
            notes.push(n);
        });
        m.ringing = m.ringing.concat(own);
    }

    /** The amplitude of what a preset may not have. */
    function loudness(level) { return level === null ? 0 : amplitude(level); }

    /** The most that bed, flight and the settling tone can be together. */
    function reserved(t) {
        return (t.hasBed ? amplitude(t.bedLevel + Math.max(t.bedFar, t.bedNear)) : 0) + (t.hasFlight ? amplitude(t.flightTop) + amplitude(t.settleLevel) + loudness(t.humTop) : 0);
    }

    function envelope(n, at) { const since = at - n.at; return since < 0 ? 0 : since < n.attack ? n.level * since / n.attack : n.level * Math.exp(-TO_60_DB * (since - n.attack) / n.decay); }
    function sumOf(ringing, at) { return ringing.reduce(function (sum, n) { return sum + envelope(n, at); }, 0); }

    // The camera is a ship, and its height is the room.

    function createFlight(tuning) { return { tuning: tuning || TUNING, view: null, at: null, speed: 0, slower: 0, pan: 0, lift: 0, height: 0, rested: 0, isArmed: false, settledAt: -Infinity }; }

    /**
     * What the view of a frame does to flight and room. `view`: { cx, cy, k }, where the camera is and not where it goes to. `size`: { width, height } of the map, for example the camera,
     * `world`: its bounds. The time step is limited, so the frame rate changes nothing. Changes `state` and returns:
     *   level, cutoff, pan   of the flight; the level is the floor while nothing moves
     *   settle               true once when the camera came to rest after a real way
     *   doppler, flutter     cents, up when it comes nearer; 0 to 1 in the upper half of the speed
     *   room                 { wet, dry, tone, bed, width, middle, scale }: the send and the dry level of the bells, their lowpass, the bed (dB), how wide they are, and
     *                        what a world x is on the screen: (x - middle) * scale is -1 at the left and 1 at the right side
     */
    function flightFor(state, view, size, world, now) {
        const t = state.tuning, isFirst = state.view === null, tick = isFirst || !Number.isFinite(now) ? 0 : clamp(now - state.at, 0, MAX_TICK);
        const far = Math.min(FARTHEST_K, size.width / Math.max(1e-6, world.right - world.left), size.height / Math.max(1e-6, world.bottom - world.top));
        const height = clamp(Math.log(view.k / far) / Math.log(NEAREST_K / far), 0, 1);
        let settle = false;
        if (isFirst) state.height = height;
        else if (tick > 0) {
            const v = speedOf(state.view, view, size, tick, t.flightLeast);
            // It falls slowly, and at first hardly at all: the next short hop finds the air still moving, and a row of them is one swell.
            state.slower = v.speed > state.speed ? 0 : state.slower + tick;
            state.speed += (v.speed - state.speed) * done(tick, state.slower === 0 ? t.flightRise : state.slower <= t.flightHold ? 3 * t.flightFall : t.flightFall);
            state.pan += (v.side * t.flightPan - state.pan) * done(tick, t.flightPanMs);
            state.lift += (v.lift * t.doppler - state.lift) * done(tick, t.dopplerMs);
            state.height += (height - state.height) * done(tick, t.roomMs);
            state.rested = v.speed > 0 ? 0 : state.rested + tick;
            if (v.speed > 0 && state.speed > t.settleFrom) state.isArmed = true;
            if (state.isArmed && state.rested >= t.settleRest) {
                state.isArmed = false;
                settle = now - state.settledAt >= t.settleEvery;
                if (settle) state.settledAt = now;
            }
        }
        // Frames at the same time are one movement.
        if (isFirst || tick > 0) state.view = { cx: view.cx, cy: view.cy, k: view.k };
        if (Number.isFinite(now)) state.at = now;
        const level = mix(t.flightFloor, t.flightTop, state.speed), h = state.height, gives = t.flightTop > t.flightGivesFrom ? clamp((level - t.flightGivesFrom) / (t.flightTop - t.flightGivesFrom), 0, 1) : 0;
        return {
            state: state, level: level, cutoff: mixTone(t.flightDark, t.flightBright, state.speed), pan: state.pan, settle: settle,
            doppler: state.lift, flutter: clamp(2 * state.speed - 1, 0, 1),
            room: {
                wet: mix(t.wetFar, t.wetNear, h), dry: mix(t.dryFar, t.dryNear, h), tone: mixTone(t.toneFar, t.toneNear, h), bed: mix(t.bedFar, t.bedNear, h) - t.bedGives * gives,
                width: mix(t.widthFar, t.widthNear, h), middle: view.cx, scale: 2 * view.k / size.width
            }
        };
    }

    /** The share of the way to a new value that is done after `tick`. */
    function done(tick, constant) { return 1 - Math.exp(-tick / constant); }

    /** The speed between two frames as a part of the limits of the camera, 0 to 1, and how much of it goes to the right (side) and nearer (lift), -1 to 1. */
    function speedOf(from, to, size, tick, least) {
        const t = tick / 1000, most = Math.max(size.width, size.height), dx = (to.cx - from.cx) * to.k / most, dy = (to.cy - from.cy) * to.k / most, nearer = Math.log(to.k / from.k), zoom = Math.abs(nearer), pan = Math.hypot(dx, dy);
        const limit = activity.camera.PAN_LIMIT, zoomLimit = activity.camera.ZOOM_LIMIT;
        if (pan > CUT_PAN + 1.5 * limit * t || zoom > CUT_ZOOM + 1.5 * zoomLimit * t) return { speed: 0, side: 0, lift: 0 };
        const speed = Math.min(1, Math.max(pan / t / limit, zoom / t / zoomLimit));
        return speed < least ? { speed: 0, side: 0, lift: 0 } : { speed: speed, side: clamp(dx / t / limit, -1, 1), lift: clamp(nearer / t / zoomLimit, -1, 1) };
    }

    // The player.
    //
    // Nothing is set at once while it sounds: every change goes to its value in some time, so that nothing clicks. There is no timer: a silent source that ends
    // puts the engine to sleep, by the clock of the audio. While the sound is off there is no engine at all.

    const ENGINE = { sampleRate: 24000, latencyHint: 'balanced' }; // nothing here is above 5 kHz, and half of the usual rate costs half
    const BURST = 0.25, LINES = [0.131, 0.151, 0.173, 0.197]; // seconds: the first echoes of the room as one buffer, and the four delays that go on with them
    const SOON = 0.01; // seconds; a note never begins in the past
    const HIDE_MS = 300, REST_MS = 7800, FADE_MS = 1500, STALE_MS = 500, FINAL_FLIGHT_MS = 6000;
    const LATE_MS = 2000; // a note that waited longer for the engine does not belong to the picture any more

    /**
     * `options`: { isOn (the stored choice), tuning, changed, context, clock }. changed: called when `problemOf` can be another one. context: makes the AudioContext, clock: milliseconds; both for tests.
     * With a stored choice the engine starts with the first `unlock`, which the host calls when the person presses something in the page, or at once when that was before: a browser allows no sound before that.
     */
    function create(options) {
        const o = options || {};
        return {
            isOn: !!o.isOn, tuning: o.tuning || TUNING, changed: o.changed || function () { }, makeContext: o.context || function () { return new window.AudioContext(ENGINE); }, clock: o.clock || function () { return window.performance.now(); },
            problem: '', isBroken: false, // what failed; an engine that could not be made is not tried again before the next `setOn`
            graph: null, isAllowed: false, isHidden: false, isOwed: false, // isOwed: it was allowed while it was hidden, and the engine is made when it is back
            playback: null, isReplay: false, endsAt: -Infinity, // the replay that sounds; until when its last flight does, or the atmosphere of Live
            state: '', score: null, flight: null, room: null // state: that of the playback, also while nothing is heard
        };
    }

    /** Why there is no sound although it is on, for the title of the button, or ''. */
    function problemOf(sound) { return sound.problem || (sound.graph && sound.graph.isWaking ? 'The browser has not started the sound yet.' : ''); }

    function fail(sound, text, e) {
        sound.problem = text + ': ' + e.message;
        window.console.warn('Branch Activity: ' + sound.problem);
        sound.changed();
    }

    /** Creates the engine, or wakes it. The browser allows it only after the person pressed something in the page. */
    function unlock(sound) {
        if (!sound.isOn || sound.isBroken) return;
        if (sound.isHidden) { sound.isOwed = !sound.graph; return; }
        if (!sound.graph) {
            let context = null;
            sound.isAllowed = false;
            try {
                context = sound.makeContext();
                sound.graph = build(context, sound.tuning);
            } catch (e) {
                sound.isBroken = true;
                if (context) context.close();
                fail(sound, 'This browser cannot play sound', e);
                return;
            }
        } else if (sound.isAllowed && !sound.graph.isWaking) return;
        wake(sound, sound.graph.next);
    }

    /** Sound on or off. Off: it fades and the engine is gone. On needs the playback: while it was off nobody called `feed`, and the next bell depends on what was before. */
    function setOn(sound, on, playback) {
        if (sound.isOn === !!on) return;
        sound.isOn = !!on;
        sound.isBroken = false;
        sound.problem = '';
        if (on) { sound.state = heardAs(activity.playback.status(playback)); unlock(sound); return; }
        sound.isReplay = false;
        close(sound, HIDE_MS);
    }

    /**
     * The engine runs from now on, until `rest`, and `act` plans what is heard. The browser can refuse it or take long. Until it runs, its clock stands and all that is
     * planned would sound at once later: so only the last `act` is kept.
     */
    function wake(sound, act) {
        const g = sound.graph;
        g.resting = null;
        g.next = act || null;
        if (g.context.state === 'running' && !g.isAsleep) { awake(sound); return; }
        g.isAsleep = false; // also while it is still going to sleep
        g.isWaking = true;
        g.context.resume().then(function () { if (sound.graph === g && g.isWaking) awake(sound); }, function (e) {
            if (sound.graph !== g) return;
            sound.isAllowed = g.isWaking = false;
            g.next = null;
            fail(sound, 'The browser does not allow the sound', e);
        });
    }

    function awake(sound) {
        const g = sound.graph, act = g.next, isFirst = !sound.isAllowed, isLate = g.isWaking;
        sound.isAllowed = true;
        g.isWaking = false;
        g.next = null;
        sound.problem = '';
        ramp(g, g.gate.gain, 1, 20, true);
        // The first time a replay is heard from here on, and without one the engine has nothing to do yet.
        if (isFirst) begin(sound);
        if (act) act();
        if (isLate) sound.changed();
    }

    /** A replay is to be heard now. Nobody may have said that it ended: while the view is hidden nobody asks. */
    function runs(sound) {
        if (sound.isReplay && !sound.playback.drag && !activity.playback.isRunning(sound.playback)) sound.isReplay = false;
        return sound.isReplay && !sound.isHidden;
    }

    function begin(sound) { if (runs(sound)) openAir(sound); else rest(sound, 2 * HIDE_MS, HIDE_MS); }

    /** Silence after `ms`, and then the engine sleeps. */
    function rest(sound, ms, fade) {
        const g = sound.graph;
        if (g.isAsleep) return;
        if (g.isWaking) { g.next = function () { rest(sound, ms, fade); }; return; }
        endWith(g, ms, fade, function () {
            if (sound.graph !== g) return;
            g.voices.splice(0).forEach(function (v) { v.end(); }); // a long chord is not over yet, and the next bell would bring the rest of it back
            g.isAsleep = true;
            g.isLive = false;
            g.context.suspend();
        });
    }

    function endWith(g, ms, fade, act) {
        const at = g.context.currentTime + ms / 1000, end = g.context.createConstantSource();
        fadeLater(g, g.gate.gain, at - fade / 1000, fade / 8000);
        g.fade = { from: at - fade / 1000, over: fade / 8000 };
        end.offset.value = 0;
        end.connect(g.gate);
        end.onended = function () { end.disconnect(); if (g.resting === end) { g.resting = null; act(); } };
        end.start();
        end.stop(at);
        g.resting = end;
    }

    function close(sound, ms) {
        const g = sound.graph;
        sound.graph = sound.score = sound.flight = sound.room = null;
        sound.isAllowed = sound.isOwed = false;
        if (!g) return;
        g.next = null;
        function shut() {
            g.voices.splice(0).forEach(function (v) { v.end(); });
            g.sources.forEach(function (s) { s.stop(); s.disconnect(); });
            g.context.close();
        }
        // One that sleeps, or is about to, has no clock that could say when the fade is over, and nothing is heard of it.
        if (g.context.state === 'running' && !g.isAsleep && !g.isWaking) endWith(g, ms, ms, shut); else shut();
    }

    /**
     * The person started the story, or switched the sound on while it runs. Nothing happens when it does not run. `isByItself`: it runs since the map opened, and nobody pressed anything for
     * it. Then no engine is made here: without one it is heard from the next press in the page on.
     */
    function start(sound, playback, isByItself) {
        if (!sound.isOn || !activity.playback.isRunning(playback)) return;
        sound.playback = playback;
        sound.isReplay = true;
        sound.endsAt = -Infinity;
        sound.flight = null;
        if (!isByItself) unlock(sound);
        if (!sound.graph) return;
        sound.graph.voices.forEach(function (v) { v.release(); });
        if (sound.score) Object.assign(sound.score.memory, { ringing: [], struck: [], pads: [], shift: null });
        if (sound.isAllowed && !sound.isHidden) wake(sound, function () { begin(sound); });
    }

    /** What rings, rings out. */
    function stop(sound) {
        const isHeard = sound.isReplay || sound.endsAt > -Infinity;
        leaveLive(sound);
        sound.isReplay = false;
        sound.endsAt = -Infinity;
        if (!isHeard || !sound.isAllowed || sound.isHidden) return;
        closeAir(sound, 0);
        rest(sound, REST_MS, FADE_MS);
    }

    /** Hidden, it is silent. A replay that still runs is heard again when the view is back. */
    function setVisible(sound, isVisible) {
        if (sound.isHidden === !isVisible) return;
        sound.isHidden = !isVisible;
        sound.endsAt = -Infinity;
        leaveLive(sound);
        if (isVisible && sound.isOwed) { sound.isOwed = false; unlock(sound); return; }
        if (!sound.isAllowed) return;
        if (sound.isHidden) { hush(sound); return; }
        if (!runs(sound)) return;
        sound.flight = null;
        wake(sound, function () { begin(sound); });
    }

    /** Silent at once, but what rings goes on unheard until it is over. An engine that sleeps keeps it, and a bell much later would bring it back.
     * Only a bell by hand before that, when the view is there again at once, lets the rest of it be heard too. */
    function hush(sound) {
        const g = sound.graph;
        if (g.isWaking) { rest(sound, 2 * HIDE_MS, HIDE_MS); return; } // nothing rings yet
        closeAir(sound, 0);
        if (g.isAsleep) return;
        rest(sound, REST_MS, FADE_MS);
        ramp(g, g.gate.gain, 0, HIDE_MS / 4, true);
    }

    /** The next save brings the bed in again. */
    function leaveLive(sound) { if (sound.score) sound.score.memory.live.since = null; }

    function dispose(sound) {
        sound.isOn = sound.isReplay = false;
        close(sound, HIDE_MS);
    }

    /** Commits can be heard now. */
    function isListening(sound) { return sound.isAllowed && !sound.isHidden; }
    /** The camera can be heard now. */
    function isSounding(sound, now) { return isListening(sound) && (sound.isReplay || now < sound.endsAt); }

    /**
     * After every `advance` while the sound is on, also when nothing can be heard: what the playback did before is needed for the next bell. `playback` is what it was called with, `result`
     * and `status` what came back. Of the camera only what it shows is read. In Live it is also called when the rings of saved files begin, with `result.saves` and no steps.
     */
    function feed(sound, playback, result, status, layout, camera, now) {
        const before = sound.state, canHear = isListening(sound) && !!playback.schedule && !!camera.world; // an empty map has no world, and no place for a sound
        sound.state = heardAs(status);
        // With Live off a story that reached its end stands still at once, and has its final chord all the same.
        if (sound.isReplay && (result.settled ? !canHear : !status.isPlaying) || !result.isLive && !isLiveState(sound.state) && sound.graph && (sound.graph.isLive || sound.graph.next && sound.graph.next.isLive)) stop(sound);
        if (!canHear) return;
        if (!sound.score || sound.score.schedule !== playback.schedule) sound.score = prepare(playback.model, playback.schedule, sound.tuning, sound.score);
        if (!isSounding(sound, now) || !sound.room) look(sound, camera, now);
        const places = result.steps.map(function (s) { const b = activity.layout.boundsOf(layout, [playback.model.stepRepo[s]]); return (b.left + b.right) / 2; });
        const answer = notesFor(sound.score, result, status, sound.room, places, { now: now, clock: playback.clock, isReplay: sound.isReplay, before: before }), g = sound.graph;
        if (answer.bed && !answer.live && !g.isWaking) setBed(g, answer.bed);
        if (answer.notes.length === 0 && !answer.live) return;
        const at = sound.clock();
        function isLate() { return sound.clock() - at > LATE_MS; }
        function sing() { answer.notes.forEach(function (n) { play(g, n, n.kind === 'bell' || n.kind === 'ornament' || n.kind === 'pad' || n.kind === 'save' ? g.bells : n.kind === 'swell' ? g.air : g.hall); }); }
        if (sound.isReplay && !result.settled) { if (g.isWaking) g.next = function () { begin(sound); if (!isLate()) sing(); }; else sing(); return; }
        if (answer.live) {
            const live = answer.live;
            sound.endsAt = now + live.restAfter;
            const act = function () {
                setBed(g, answer.bed);
                breathe(g, live);
                if (!isLate()) sing();
                rest(sound, live.restAfter + live.fade, live.fade);
            };
            act.isLive = true; // while the engine wakes, it only waits
            wake(sound, act);
            return;
        }
        wake(sound, function () {
            if (isLate()) { closeAir(sound, 0); rest(sound, 2 * HIDE_MS, HIDE_MS); return; }
            sing();
            if (result.settled) closeAir(sound, FINAL_FLIGHT_MS - g.tuning.bedOut);
            rest(sound, REST_MS, FADE_MS);
        });
        if (!result.settled) return;
        sound.isReplay = false;
        sound.endsAt = now + FINAL_FLIGHT_MS;
    }

    /** In every frame, after the camera moved. */
    function move(sound, camera, now) {
        if (!isSounding(sound, now) || !camera.world) return;
        const g = sound.graph, f = look(sound, camera, now), t = g.tuning, isHeard = f.level > t.flightFloor + 0.5;
        ramp(g, g.flight.gain, amplitude(f.level), 80, isHeard);
        // Without another frame the camera stands: then nothing says so, and the air must not stay as it was.
        if (isHeard) g.flight.gain.setTargetAtTime(amplitude(t.flightFloor), g.context.currentTime + STALE_MS / 1000, t.flightFall / 1000);
        ramp(g, g.flightTone.frequency, f.cutoff, 80);
        ramp(g, g.flightPan.pan, f.pan, 80);
        g.hum.forEach(function (o, i) { ramp(g, o.detune, f.doppler + (i ? -1 : 1) * t.humDetune, 80); });
        if (g.flutter) ramp(g, g.flutter.gain, f.flutter * (amplitude(t.flutter) - 1), 120);
        if (f.settle && sound.isReplay && t.hasFlight && !g.isWaking) play(g, chordOf(TUNING, 'settle', g.root, t.settleLevel, t.settleAttack, t.settleDecay), g.air);
    }

    function look(sound, camera, now) {
        const g = sound.graph;
        sound.flight = sound.flight && isSounding(sound, now) ? sound.flight : createFlight(sound.tuning);
        const f = flightFor(sound.flight, camera.view, camera, camera.world, now), room = sound.room = f.room;
        ramp(g, g.dry.gain, amplitude(room.dry), 80);
        ramp(g, g.send.gain, room.wet, 80);
        ramp(g, g.bellTone.frequency, room.tone, 80);
        ramp(g, g.bedRoom.gain, amplitude(room.bed), 120);
        return f;
    }

    /** The atmosphere of Live is there, or comes. Nobody has to say that it goes: `rest` was planned with it. */
    function breathe(g, live) {
        const share = amplitude(live.level - g.tuning.bedLevel), gain = g.bedGate.gain, now = g.context.currentTime;
        if (live.isEntering || !g.isLive) {
            // The last one can still be open behind the gate, which was closing or closed and opens now, faster than the bed goes. So first the bed and the flight get as soft as the gate had made them.
            const left = g.fade && g.known.get(gain) > 0 ? Math.exp(-Math.max(0, now - g.fade.from) / g.fade.over) : 1, isBehind = left < 1, after = isBehind ? now + 0.015 : now;
            gain.cancelScheduledValues(now);
            if (isBehind) gain.setTargetAtTime(left * g.known.get(gain), now, 0.002);
            gain.setTargetAtTime(0, after, 0.05);
            gain.setTargetAtTime(share, now + 0.25, live.glide / 3000);
            g.known.set(gain, share);
            if (isBehind) {
                ramp(g, g.flightGate.gain, left, 2, true);
                g.flightGate.gain.setTargetAtTime(1, after, 0.3);
            } else ramp(g, g.flightGate.gain, 1, 300, true); // the end of a replay can have planned that it goes
        } else ramp(g, gain, share, live.glide / 3);
        g.isLive = true;
    }

    function openAir(sound) {
        const g = sound.graph;
        g.isLive = false;
        g.fade = null;
        ramp(g, g.bedGate.gain, 1, g.tuning.bedIn / 3, true);
        ramp(g, g.flightGate.gain, 1, 300, true);
        ramp(g, g.air.gain, 1, 100, true);
    }

    /** The bed goes now, the flight after `ms`. */
    function closeAir(sound, ms) {
        const g = sound.graph, t = g.tuning;
        g.isLive = false;
        ramp(g, g.bedGate.gain, 0, t.bedOut / 5, true);
        ramp(g, g.air.gain, 1, t.bedOut / 5, true);
        fadeLater(g, g.flightGate.gain, g.context.currentTime + ms / 1000, t.bedOut / 5000);
    }

    function setBed(g, bed) {
        const t = g.tuning;
        g.root = bed.root;
        g.low.forEach(function (o) { ramp(g, o.frequency, bed.root, t.bedGlide / 3); });
        g.hum.forEach(function (o, i) { ramp(g, o.frequency, bed.root * (i ? FIFTH : 1), t.bedGlide / 3); });
        ramp(g, g.bedTone.frequency, bed.cutoff, 1000);
        if (t.hasBed) widen(g, bed.isWide);
        ramp(g, g.air.gain, amplitude(bed.level), 100);
    }

    /** The fifth above in a busy time. It is there only while it is heard. */
    function widen(g, isWide) {
        if ((g.wide !== null) === isWide) return;
        const now = g.context.currentTime, old = g.wide;
        if (old) {
            g.wide = null;
            old.level.gain.setTargetAtTime(0, now, 1);
            old.pair.forEach(function (o) { g.sources.splice(g.sources.indexOf(o), 1); o.stop(now + 8); });
            old.pair[0].onended = function () { old.pair.concat(old.level).forEach(function (n) { n.disconnect(); }); };
            return;
        }
        g.wide = pairOf(g, MODES[g.tuning.mode].bed[3], 0);
        g.wide.level.gain.setTargetAtTime(bedShare(g.tuning), now, 1);
    }

    /** Two waves beside each other, into the filter of the bed. */
    function pairOf(g, frequency, share) {
        const level = gainOf(g.context, share), wave = g.tuning.bedWave;
        const pair = [oscillator(g, wave || 'sine', frequency, g.tuning.bedDetune), oscillator(g, wave || 'triangle', frequency, -g.tuning.bedDetune)];
        pair.forEach(function (o) { o.connect(level); });
        level.connect(g.bedTone);
        return { pair: pair, level: level };
    }

    /** The amplitude of each voice of three such pairs. A sine and a triangle of the amplitude a have an RMS of a * sqrt(1/2 + 1/3), and two sawtooths one of a * sqrt(2/3). */
    function bedShare(t) { return amplitude(t.bedLevel) / Math.sqrt(3 * (t.bedWave ? 2 / 3 : 1 / 2 + 1 / 3)); }

    function source(g, node) { g.sources.push(node); node.start(); return node; }
    function oscillator(g, type, frequency, detune) { const o = g.context.createOscillator(); o.type = type; o.frequency.value = frequency; o.detune.value = detune; return source(g, o); }

    /** Takes a value to another one, two thirds of the way in `ms`. The same value again is nothing new, unless something else was planned (`isAnew`). */
    function ramp(g, param, value, ms, isAnew) {
        const known = g.known.get(param);
        if (!isAnew && known !== undefined && Math.abs(known - value) <= 0.002 * Math.abs(value)) return;
        g.known.set(param, value);
        param.cancelScheduledValues(g.context.currentTime);
        param.setTargetAtTime(value, g.context.currentTime, ms / 1000);
    }

    /** To silence from `at` on, in place of what was planned for later. What was asked for at this moment stays: a bell that wakes the engine says at once when it sleeps again. */
    function fadeLater(g, param, at, seconds) {
        param.cancelScheduledValues(g.context.currentTime + 0.001);
        param.setTargetAtTime(0, at, seconds);
    }

    /**
     * One voice: up to three sines that ring down, one triangle that swells, or a pad of two sawtooths and perhaps a triangle below them. Its place does not change any more, and its pitch
     * only by `bend` (so far below it begins), `vibrato` (which comes late) and `sag` (so far it sinks as it dies away). Its filter opens from cutoffFrom to cutoffTo and closes to tone.
     */
    function play(g, note, bus) {
        const ctx = g.context, at = ctx.currentTime + SOON + note.after / 1000, attack = note.attack / 1000, fall = note.decay / 1000 / TO_60_DB, end = at + attack + note.decay / 1000, isBell = BELLS.indexOf(note.kind) >= 0;
        const t = g.tuning, isPair = note.wave === 'sawtooth', isDrum = note.kind === 'drum', whole = (isPair ? 2 : 1) + note.partial + note.fifth + note.octave + (isDrum ? THUMP : 0), body = gainOf(ctx, 0), tone = filterOf(ctx, 'lowpass', note.tone, note.cutoffTo ? t.padQ : 0.5), place = ctx.createStereoPanner(), out = gainOf(ctx, 1), sources = [], nodes = [body, tone, place, out];
        body.gain.setValueAtTime(0, at);
        body.gain.linearRampToValueAtTime(amplitude(note.level) / whole / Math.sin((Math.abs(note.pan) + 1) * Math.PI / 4), at + attack); // the louder side has the level, wherever it is
        body.gain.setTargetAtTime(0, at + attack, fall);
        body.gain.setTargetAtTime(0, end, 0.01);
        if (note.cutoffTo) {
            tone.frequency.setValueAtTime(note.cutoffFrom, at);
            tone.frequency.linearRampToValueAtTime(note.cutoffTo, at + attack);
            tone.frequency.setTargetAtTime(note.tone, at + attack, note.decay / 3000);
        }
        place.pan.value = note.pan;
        body.connect(tone).connect(place).connect(out).connect(bus);
        const shaken = note.vibrato > 0 ? gainOf(ctx, 0) : null;
        if (shaken) {
            shaken.gain.setValueAtTime(0, at + t.vibratoAfter / 1000);
            shaken.gain.linearRampToValueAtTime(note.vibrato, at + (t.vibratoAfter + t.vibratoIn) / 1000);
            g.vibrato.connect(shaken);
            nodes.push(shaken);
        }
        function sing(frequency, share, isQuick, wave, detune) {
            const o = ctx.createOscillator();
            let to = body;
            o.type = wave || note.wave;
            o.frequency.value = frequency;
            if (detune) o.detune.value = detune;
            if (note.bend > 0) { o.detune.setValueAtTime((detune || 0) - note.bend, at); o.detune.setTargetAtTime(detune || 0, at, t.bendMs / 1000); }
            if (note.sag > 0) o.detune.setTargetAtTime((detune || 0) - note.sag, at + attack, note.decay / 3000);
            if (shaken) shaken.connect(o.detune);
            if (share !== 1) {
                to = gainOf(ctx, share);
                to.connect(body);
                nodes.push(to);
                if (isQuick) { to.gain.setValueAtTime(share, at); to.gain.setTargetAtTime(0, at, fall); } // the partial of a bell is gone first
            }
            o.connect(to);
            o.start(at);
            o.stop(end + 0.1);
            nodes.push(o);
            sources.push(o);
            return o;
        }
        const first = sing(note.frequency, 1, false, '', note.detune);
        if (isPair) sing(note.frequency, 1, false, '', -note.detune);
        if (isDrum) {
            const noise = ctx.createBufferSource(), low = filterOf(ctx, 'bandpass', t.drumThump, 1), thump = gainOf(ctx, 0), width = Math.PI / 2 * t.drumThump;
            first.frequency.setValueAtTime(t.drumFrom, at);
            first.frequency.setTargetAtTime(note.frequency, at, t.drumFall / 3000);
            noise.buffer = g.noise;
            thump.gain.setValueAtTime(THUMP / Math.SQRT2 / Math.sqrt(width / (ctx.sampleRate / 2) / 3), at);
            thump.gain.setTargetAtTime(0, at, t.drumFall / 3000);
            noise.connect(low).connect(thump).connect(body);
            noise.start(at);
            noise.stop(end);
            nodes.push(noise, low, thump);
            sources.push(noise);
        }
        if (note.partial > 0) sing(note.frequency * PARTIAL, note.partial, true);
        if (note.fifth > 0) sing(note.below, note.fifth);
        if (note.octave > 0) sing(note.lower, note.octave, false, isPair ? 'triangle' : '', 0);
        const voice = {
            isBell: isBell, isReleased: false,
            release: function () {
                if (voice.isReleased) return;
                voice.isReleased = true;
                out.gain.setTargetAtTime(0, ctx.currentTime, 0.04);
                sources.forEach(function (o) { o.stop(ctx.currentTime + 0.3); });
            },
            end: function () { sources.forEach(function (o) { o.onended = null; o.stop(); }); leave(); }
        };
        function leave() { nodes.forEach(function (n) { n.disconnect(); }); if (shaken) g.vibrato.disconnect(shaken); }
        sources[0].onended = function () { g.voices = g.voices.filter(function (v) { return v !== voice; }); leave(); };
        g.voices.push(voice);
        // The oldest bell makes room for a new one.
        const bells = g.voices.filter(function (v) { return v.isBell && !v.isReleased; });
        bells.slice(0, Math.max(0, bells.length - g.tuning.voices)).forEach(function (v) { v.release(); });
    }

    function gainOf(ctx, value) { const node = ctx.createGain(); node.gain.value = value; return node; }
    /** Web Audio takes the Q of a lowpass in dB, and that of a bandpass as it is. */
    function filterOf(ctx, type, frequency, q) { const node = ctx.createBiquadFilter(); node.type = type; node.frequency.value = frequency; node.Q.value = type === 'lowpass' ? decibel(q) : q; node.frequency.automationRate = node.detune.automationRate = 'k-rate'; return node; }

    /** What the compressor adds to everything below its threshold, in dB: the Web Audio standard gives it 0.6 of what it takes from the loudest signal. */
    function makeUp(t) { return -0.6 * t.limitFrom * (1 - 1 / t.limitRatio); }

    /** Everything that stays: buses, bed, flight and room. The notes come and go. */
    function build(ctx, t) {
        const mode = MODES[t.mode], g = {
            context: ctx, tuning: t, voices: [], sources: [], resting: null, fade: null, isAsleep: false, isWaking: false, isLive: false, next: null, wide: null, root: mode.roots[0], low: [], known: new Map(),
            hum: [], flutter: null, vibrato: null, noise: null, // only a preset that has them
            sum: gainOf(ctx, 1), gate: gainOf(ctx, 0), air: gainOf(ctx, 1), // air: everything but the notes of `hall`, for the moment before the largest commit
            bells: gainOf(ctx, 1), bellTone: filterOf(ctx, 'lowpass', t.toneNear, 0.5), dry: gainOf(ctx, 1), send: gainOf(ctx, 0), hall: gainOf(ctx, 1),
            bedGate: gainOf(ctx, 0), bedRoom: gainOf(ctx, 1), bedTone: filterOf(ctx, 'lowpass', t.bedDark, t.bedQ),
            flight: gainOf(ctx, amplitude(t.flightFloor)), flightGate: gainOf(ctx, 0), flightTone: filterOf(ctx, 'lowpass', t.flightDark, 0.5), flightPan: ctx.createStereoPanner()
        };
        const limiter = ctx.createDynamicsCompressor(), master = gainOf(ctx, amplitude(t.master - makeUp(t))), rate = ctx.sampleRate;
        limiter.threshold.value = t.limitFrom;
        limiter.ratio.value = t.limitRatio;
        limiter.knee.value = 0;
        limiter.attack.value = t.limitAttack / 1000;
        limiter.release.value = t.limitRelease / 1000;
        g.sum.connect(limiter).connect(master).connect(g.gate).connect(ctx.destination);
        g.bells.connect(g.bellTone).connect(g.dry).connect(g.air);
        g.hall.connect(g.sum); // the largest commit and the end have the whole room, whatever the height
        if (t.hasRoom) {
            const wide = gainOf(ctx, t.wetFar), hall = roomOf(ctx, t, g.air);
            g.bellTone.connect(g.send).connect(hall);
            g.hall.connect(wide).connect(hall);
        }
        g.air.connect(g.sum);

        if (t.hasFlight || t.drumLevel !== null) {
            const next = random(SEED);
            g.noise = ctx.createBuffer(1, NOISE_SECONDS * rate, rate);
            for (let i = 0, d = g.noise.getChannelData(0); i < d.length; i++) d[i] = 2 * next() - 1;
        }
        if (t.hasBed) {
            const slow = oscillator(g, 'sine', t.lfoRate, 0), deep = gainOf(ctx, amplitude(t.lfoLevel) - 1), open = gainOf(ctx, 1200 * Math.log2(1 + t.lfoFilter)), breath = gainOf(ctx, 1);
            g.low = mode.bed.slice(0, 3).map(function (f) { return pairOf(g, f, bedShare(t)); })[0].pair;
            slow.connect(deep).connect(breath.gain);
            slow.connect(open).connect(g.bedTone.detune);
            g.bedTone.connect(breath).connect(g.bedRoom).connect(g.bedGate).connect(g.air);
        }
        if (t.hasFlight) {
            const noise = ctx.createBufferSource();
            noise.buffer = g.noise;
            noise.loop = true;
            // What two narrow filters leave of white noise, so that the level is what the score says.
            const width = Math.PI / 2 * mode.resonators.reduce(function (sum, f) { return sum + f / t.flightQ; }, 0), sung = gainOf(ctx, Math.SQRT2 / Math.sqrt(width / (rate / 2) / 3)); // the place in the middle takes 3 dB
            mode.resonators.forEach(function (f) { noise.connect(filterOf(ctx, 'bandpass', f, t.flightQ)).connect(sung); });
            sung.connect(g.flightTone).connect(g.flight);
            if (t.flutter > 0) {
                const trembling = gainOf(ctx, 1);
                g.flutter = gainOf(ctx, 0);
                oscillator(g, 'sine', t.flutterRate, 0).connect(g.flutter).connect(trembling.gain);
                g.flight.connect(trembling).connect(g.flightPan);
            } else g.flight.connect(g.flightPan);
            g.flightPan.connect(g.flightGate).connect(g.air);
            source(g, noise);
            if (t.humTop !== null) {
                // The bass and its fifth, through the filter of the air and as loud as the speed, too. Two sawtooths of the amplitude a have an RMS of a * sqrt(2/3), and the place in the middle takes 3 dB.
                const deep = gainOf(ctx, amplitude(t.humTop - t.flightTop) * Math.sqrt(3));
                g.hum = [oscillator(g, 'sawtooth', g.root, t.humDetune), oscillator(g, 'sawtooth', g.root * FIFTH, -t.humDetune)];
                g.hum.forEach(function (o) { o.connect(deep); });
                deep.connect(g.flightTone);
            }
        }
        if (t.vibrato > 0) g.vibrato = oscillator(g, 'sine', t.vibratoRate, 0);
        return g;
    }

    /**
     * The room, from what goes into the returned node to `target`. A short burst of noise makes the first echoes; four delays that feed each other let them die away,
     * for a fifth of what one long buffer costs. It is the same every time, and never changes while something sounds.
     */
    function roomOf(ctx, t, target) {
        const input = ctx.createConvolver(), sides = ctx.createChannelSplitter(2), out = ctx.createChannelMerger(2), back = gainOf(ctx, -2 / LINES.length), seconds = t.reverbDecay / 1000;
        const mean = LINES.reduce(function (sum, v) { return sum + v; }, 0) / LINES.length, kept = Math.exp(-2 * TO_60_DB * mean / seconds);
        const level = amplitude(t.reverbLevel) * Math.sqrt(1 - kept), early = gainOf(ctx, level); // the energy of all echoes together is what `reverbLevel` says, for each decay
        input.normalize = false;
        input.buffer = burst(ctx, t);
        input.connect(sides);
        input.connect(early).connect(target);
        LINES.forEach(function (time, i) {
            const line = ctx.createDelay(1), damp = filterOf(ctx, 'lowpass', 2 * t.reverbTone, 0.5), again = gainOf(ctx, Math.exp(-TO_60_DB * time / seconds)), heard = gainOf(ctx, i < 2 ? level : -level);
            line.delayTime.value = time;
            sides.connect(line, i % 2);
            line.connect(damp).connect(again).connect(line);
            again.connect(back);
            back.connect(line);
            again.connect(heard).connect(out, 0, i % 2);
        });
        out.connect(target);
        return input;
    }

    /** Noise that swells and fades, darker than the bells, with the energy 1 on each side. */
    function burst(ctx, t) {
        const rate = ctx.sampleRate, length = Math.ceil(BURST * rate), buffer = ctx.createBuffer(2, length, rate), next = random(SEED + 1), share = 1 - Math.exp(-2 * Math.PI * t.reverbTone / rate);
        for (let c = 0; c < 2; c++) {
            const d = buffer.getChannelData(c);
            let one = 0, two = 0, energy = 0;
            for (let i = 0; i < length; i++) {
                one += share * (2 * next() - 1 - one);
                two += share * (one - two);
                d[i] = two * Math.sin(Math.PI * i / length);
                energy += d[i] * d[i];
            }
            for (let i = 0; i < length; i++) d[i] /= Math.sqrt(energy);
        }
        return buffer;
    }

    activity.sound = {
        prepare: prepare, notesFor: notesFor, createFlight: createFlight, flightFor: flightFor, tuningOf: tuningOf, themeOf: themeOf,
        create: create, setOn: setOn, unlock: unlock, start: start, stop: stop, setVisible: setVisible, feed: feed, move: move, dispose: dispose, problemOf: problemOf,
        TUNING: TUNING, PRESETS: PRESETS
    };
})();
