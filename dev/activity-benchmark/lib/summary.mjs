// From raw samples to the numbers of design.md, section 8.
export function percentile(values, p) {
    if (values.length === 0) return null;
    const sorted = Float64Array.from(values).sort();
    return sorted[Math.min(sorted.length - 1, Math.max(0, Math.ceil(p / 100 * sorted.length) - 1))]; // nearest rank
}

export const median = values => percentile(values, 50);
const share = (values, limit) => values.length ? values.filter(v => v > limit).length / values.length : null;
const round = v => v === null || v === undefined ? null : Math.round(v * 1000) / 1000;
const spread = values => ({ median: round(median(values)), p95: round(percentile(values, 95)), p99: round(percentile(values, 99)), max: round(percentile(values, 100)) });

/** Intervals against the slots of the screen. `late`: longer than one and a half slots, so a refresh came in between. */
const paceOf = (intervals, slot) => ({ ...spread(intervals), late: round(share(intervals, slot * 1.5)), over16_7: round(share(intervals, 16.7)), over33: round(share(intervals, 33)) });

/**
 * When the page showed a frame, in ms from its start mark, from the events of a trace. The other windows and parts of the browser have compositors of their
 * own in other processes; the process of the page is the one that set the marks.
 */
export function framesOfPage(events) {
    const mark = name => events.findLast(e => e.name === name), from = mark('segment-start'), to = mark('segment-end');
    if (!from || !to || !(from.ts < to.ts)) throw new Error('The trace has no marks of the measured part.');
    const frames = events.filter(e => e.name === 'DrawFrame' && e.pid === from.pid && e.ts >= from.ts && e.ts <= to.ts);
    if (new Set(frames.map(e => e.args?.layerTreeId)).size > 1) throw new Error('The process of the page has more than one compositor.');
    return frames.map(e => Math.round(e.ts - from.ts) / 1000).sort((a, b) => a - b);
}

/**
 * What a person saw: the browser's own record of the frames it gave to the screen. This decides the gates. A frame that was drawn and never shown has no
 * interval, so it counts as one that never ended.
 */
export function shownFrames(raw, name) {
    const at = raw.presented[name], drawn = raw.steps[name].frames.interval.length;
    if (!Array.isArray(at) || at.length < 2) throw new Error('There is no usable record of the shown frames of ' + name + '.');
    const intervals = at.slice(1).map((t, i) => t - at[i]), never = Math.max(0, drawn - at.length);
    return { intervals, never, judged: intervals.concat(Array(never).fill(Infinity)) };
}

function shownPace(parts, slot) {
    const judged = parts.flatMap(p => p.judged);
    return { ...paceOf(judged, slot), max: round(Math.max(...parts.flatMap(p => p.intervals))), frames: judged.length, neverShown: parts.reduce((s, p) => s + p.never, 0) };
}

/** The share of frames in which the renderer left out names that were not ready yet. null: the run did not record it. */
function shareMissing(parts) {
    const all = parts.flatMap(p => p.incomplete ?? []);
    return all.length ? round(all.reduce((a, b) => a + b, 0) / all.length) : null;
}

export function summarizeFrames(frames, slot) {
    return {
        frames: frames.interval.length,
        // Two clocks of the page, for comparison only. The time stamp of requestAnimationFrame is when the browser opened the frame, which without a frame
        // limit can be a whole slot before the page is called: then 33 ms and 1 ms stand for two frames that were 17 ms apart.
        timestamp: paceOf(frames.interval, slot), callback: frames.began ? paceOf(frames.began, slot) : null,
        script: spread(frames.script), scene: spread(frames.scene), draw: spread(frames.draw),
        incomplete: shareMissing([frames]),
        rebuilds: frames.rebuilt.reduce((a, b) => a + b, 0),
        nodes: { median: median(frames.nodes), max: percentile(frames.nodes, 100) }, edges: { median: median(frames.edges), max: percentile(frames.edges, 100) }, labels: { median: median(frames.labels), max: percentile(frames.labels, 100) }
    };
}

/** The two looks of the map. 'usual': the map alone. 'theatre': theatre mode, with stars, a canvas that goes on below the panel, and less light there. */
export const LOOKS = ['usual', 'theatre'], FREE_FROM = 0.22; // of the width: there the free area begins

/** The looks that were asked for, separated by commas. */
export function looksOf(asked) {
    const looks = String(asked).split(',');
    for (const look of looks) if (!LOOKS.includes(look)) throw new Error(`Unknown look: ${look}. It is ${LOOKS.join(' or ')}.`);
    if (new Set(looks).size < looks.length) throw new Error('A look was asked for twice.');
    return looks;
}

/** The name of a cell. Runs from before 2026-12-31 have no look in it. */
export const keyOf = ([fixture, viewport, dpr, mode, look], renderer) => [fixture, viewport, dpr, mode, renderer, ...(look ? [look] : [])].join('-');

/** What the renderer gets as `area` (activity-renderer.js): in theatre mode the part of the canvas beside the panel, with the marks drawn on both sides. */
export function areaOf(look, width, height) {
    if (look !== 'theatre') return null;
    const x = Math.round(width * FREE_FROM);
    return { x, y: 0, width: width - x, height, clip: { left: 0, top: 0, right: width, bottom: height }, free: x };
}

/** The time between two chances to show a frame. */
export const slotOf = raw => raw.mode === 'paced' ? 1000 / 60 : raw.environment.refreshInterval;

export const MOVING = ['pan', 'zoom', 'travel', 'playback'];

export function summarizeRun(raw) {
    const slot = slotOf(raw), result = { look: raw.look ?? null, segments: {} };
    for (const [name, step] of Object.entries(raw.steps)) {
        if (!step.frames) continue;
        result.segments[name] = summarizeFrames(step.frames, slot);
        if (MOVING.includes(name)) result.segments[name].shown = shownPace([shownFrames(raw, name)], slot);
    }
    const began = MOVING.flatMap(name => raw.steps[name].frames.began ?? []);
    result.moving = {
        shown: shownPace(MOVING.map(name => shownFrames(raw, name)), slot),
        callback: began.length ? paceOf(began, slot) : null, timestamp: paceOf(MOVING.flatMap(name => raw.steps[name].frames.interval), slot),
        incomplete: shareMissing(MOVING.map(name => raw.steps[name].frames))
    };
    const byType = type => spread(raw.steps.inputEnd.rows.filter(r => r.type === type).map(r => r.toNextFrame));
    result.input = {
        events: raw.steps.inputEnd.rows.length, notPainted: raw.steps.inputEnd.rows.filter(r => !r.painted).length, key: byType('keydown'), wheel: byType('wheel'),
        nextPresentedAfterKey: spread(raw.steps.inputEnd.eventTiming.map(e => e.duration)), keysReported: raw.steps.inputEnd.eventTiming.length
    };
    result.load = raw.load;
    result.seek = { model: spread(raw.steps.seek.samples.model), painted: spread(raw.steps.seek.samples.painted) };
    result.search = raw.steps.search.painted; result.append = raw.steps.append.painted; result.reconcile = raw.steps.reconcile.painted;
    result.idle = { ...raw.steps.idle, frames: undefined, presentedFrames: raw.presented.idle.length };
    const heap = raw.heap;
    result.heap = { afterLoad: heap.afterLoad, cycles: heap.cycles, afterCycles: heap.cycles.at(-1), growth: round(heap.cycles.at(-1) / heap.cycles[0] - 1), growthSinceLoad: round(heap.cycles.at(-1) / heap.afterLoad - 1) };
    result.processMemory = raw.processMemory;
    result.cpu = raw.cpu;
    return result;
}

/** The run whose p95 over all moving frames is the middle one, of two the worse one. Every number of a cell comes from that one run. */
export function medianRun(runs) {
    const sorted = [...runs].sort((a, b) => a.summary.moving.shown.p95 - b.summary.moving.shown.p95);
    return sorted[Math.floor(sorted.length / 2)];
}

/**
 * The gates of section 8. null = this fixture has no such gate, or the screen is too slow to tell.
 * M: 25 ms is one and a half slots at 60 Hz, so it means "fewer than 5 percent of the frames came a refresh too late". L has 33 ms and gets no tolerance.
 * heap is the growth from the first to the tenth time the map was opened: the first load leaves things that are made once.
 * `former` has the two gates as they were until 2026-12-25: 16.7 ms at M, and the growth since the load. They are reported and decide nothing (README, "The
 * way of measuring and two gates changed after a result").
 * `clock` is 'shown'. The others give the value by a clock of the page, for comparison.
 */
export function gates(raw, s, clock = 'shown') {
    const pace = names => names.map(n => s.segments[n][clock]), worst = names => Math.max(...pace(names).map(p => p.p95));
    const longest = Math.max(...pace(MOVING).map(p => p.max)), usable = slotOf(raw) < 17.5;
    const frame = most => !usable ? null : raw.fixture === 'M' ? worst(['pan', 'zoom', 'playback']) <= most : raw.fixture === 'L' ? worst(MOVING) <= 33 && longest <= 100 : null;
    return {
        frameTime: frame(25),
        idle: s.idle.drawCalls === 0 && s.idle.adapterPaints === 0 && s.idle.presentedFrames === 0,
        heap: s.heap.growth < 0.05,
        former: { frameTime: frame(16.7), heap: s.heap.growthSinceLoad < 0.05 }
    };
}

// The rules of the verdict, decided before the measuring run they are for (README, "When a cell has a verdict").
export const RUNS_NEEDED = 3, BUSY = 0.1; // the share of the processor in use before or after a run, and by other programs during it

/** One raw file. A run that failed, or whose file cannot be used, stays in the list with its reason. */
export function readRun(name, text) {
    const [, key, number] = /^(.*)-r(\d+)\.json$/.exec(name) ?? [null, name, NaN], result = { key, run: Number(number), raw: {}, summary: null, gates: null, failed: null, busy: [] };
    try {
        result.raw = JSON.parse(text);
        if (result.raw.failed) result.failed = result.raw.failed;
        else { result.summary = summarizeRun(result.raw); result.gates = gates(result.raw, result.summary); }
    } catch (error) { result.summary = result.gates = null; result.failed = `${name} cannot be summarized: ${error.message}`; }
    // A load that is not known is not a quiet machine.
    if (!result.failed) for (const [when, load] of [['before', result.raw.machineLoadBefore], ['during', result.raw.otherLoad], ['after', result.raw.machineLoadAfter]]) if (!(typeof load === 'number' && load <= BUSY)) result.busy.push(when);
    return result;
}

/** `asked`: how many runs were planned. `notes`: reasons that hold for the whole measurement. */
export function judge(key, runs, asked, notes = []) {
    runs = [...runs].sort((a, b) => a.run - b.run);
    const complete = runs.filter(r => r.summary), chosen = complete.length ? medianRun(complete) : null, reasons = [...notes], misses = [];
    if (asked < RUNS_NEEDED) reasons.push(`${asked} of ${RUNS_NEEDED} runs were asked for`);
    for (let n = 1; n <= asked; n++) if (!runs.some(r => r.run === n)) reasons.push(`run ${n} has no file`);
    for (const r of runs) {
        if (r.failed) reasons.push(`run ${r.run} failed: ${r.failed}`);
        if (r.busy.length) reasons.push(`run ${r.run} was BUSY ${r.busy.join(', ')}`);
    }
    for (const r of complete) if (r.notes?.length) reasons.push(`run ${r.run}: ${r.notes.join(', ')}`);
    if (new Set(complete.map(r => r.raw.look)).size > 1) reasons.push('the runs have more than one look');
    if (chosen && chosen.gates.frameTime === null) reasons.push('there is no frame time gate here');
    // Only live.mjs has this gate, and its runs from before 2026-12-31 did not measure it.
    if (chosen && chosen.gates.rest === null) reasons.push('the rest with the open panel was not measured');
    for (const r of complete) {
        const missed = [['frame time', r.gates.frameTime], ['heap', r.gates.heap], ['idle', r.gates.idle], ['rest', r.gates.rest]].filter(([, passes]) => passes === false).map(([name]) => name);
        if (missed.length) misses.push(`run ${r.run}: ${missed.join(', ')}`);
    }
    const passes = chosen && chosen.gates.frameTime && chosen.gates.heap && chosen.gates.idle && chosen.gates.rest !== false;
    return { key, runs, chosen, reasons, misses, verdict: reasons.length || !chosen ? 'not decided' : passes ? 'pass' : 'FAIL' };
}

/** The graphics contexts that the runs drew with, as the page of each run recorded its own. */
export function contextsOf(runs) {
    const named = runs.map(r => r.raw.rendererInfo?.version ? `${r.raw.rendererInfo.version} on ${r.raw.rendererInfo.gpu}` : 'a context whose version was not recorded');
    return `Drawn with ${[...new Set(named)].join('; ')}.`;
}

/** The look of the runs of a cell, as each run recorded it. */
export const lookOf = runs => [...new Set(runs.filter(r => r.raw.look).map(r => r.raw.look))].join(', ') || 'not recorded';

/** `cells`: results of judge. */
export function toMarkdown(cells) {
    const pass = v => v === null ? '-' : v ? 'pass' : 'FAIL', percent = v => typeof v === 'number' ? (v * 100).toFixed(1) + '%' : '-', ms = v => Number.isFinite(v) ? v : 'never';
    const table = (heads, rows) => [heads, heads.map(() => '---'), ...rows].map(row => '| ' + row.map(c => String(c === '' ? '-' : c).replaceAll('|', '/').replaceAll('\n', ' ')).join(' | ') + ' |').join('\n');
    const missing = r => r?.summary ? percent(r.summary.moving.incomplete) : '-', worst = r => Math.max(...MOVING.map(n => r.summary.segments[n].shown.p95));
    const verdicts = table(['Cell', 'Verdict', 'Names missing', 'Look', 'Not decided because', 'Runs that miss a gate'], cells.map(c => [c.key, c.verdict, missing(c.chosen), lookOf(c.runs), c.reasons.join('; '), c.misses.join('; ')]));
    const all = table(['Cell', 'Run', 'Frame gate', 'Heap gate', 'Idle gate', 'Worst p95', 'Longest', 'Heap growth', 'Names missing', 'Processor before', 'Others during', 'After', 'Remarks'], cells.flatMap(c => c.runs.map(r => [
        c.key, r.run, ...(r.summary ? [pass(r.gates.frameTime), pass(r.gates.heap), pass(r.gates.idle), ms(worst(r)), r.summary.moving.shown.max, percent(r.summary.heap.growth), missing(r)] : Array(7).fill('-')),
        percent(r.raw.machineLoadBefore), percent(r.raw.otherLoad), percent(r.raw.machineLoadAfter),
        [r.failed ? 'FAILED: ' + r.failed : '', r.busy.length ? 'BUSY ' + r.busy.join(', ') : '', r === c.chosen ? 'the middle one' : ''].filter(Boolean).join('; ')
    ])));
    const numbers = table(['Cell', 'Pan p50 / p95 / p99', 'Zoom p95', 'Travel p95', 'Playback p95', 'Longest', 'Late / never shown', 'Late by callback / by time stamp', 'Script p95 (pan, playback)', 'Key to painted p50', 'First / interactive', 'Seek p95', 'Idle draws / presented', 'Heap growth cycle 1 to 10 / since load', 'Frame gate / former text', 'Heap gate / former text'], cells.filter(c => c.chosen).map(c => {
        const s = c.chosen.summary, g = s.segments, m = s.moving, gate = c.chosen.gates;
        return [
            c.key, `${g.pan.shown.median} / ${ms(g.pan.shown.p95)} / ${ms(g.pan.shown.p99)}`, ms(g.zoom.shown.p95), ms(g.travel.shown.p95), ms(g.playback.shown.p95), m.shown.max,
            `${percent(m.shown.late)} / ${m.shown.neverShown} of ${m.shown.frames}`, `${percent(m.callback?.late)} / ${percent(m.timestamp.late)}`, `${g.pan.script.p95}, ${g.playback.script.p95}`, s.input.key.median,
            `${Math.round(s.load.firstRenderFromNavigation)} / ${Math.round(s.load.interactiveFromNavigation)}`, s.seek.painted.p95, `${s.idle.drawCalls + s.idle.adapterPaints} / ${s.idle.presentedFrames}`,
            `${percent(s.heap.growth)} / ${percent(s.heap.growthSinceLoad)}`, `${pass(gate.frameTime)} / ${pass(gate.former.frameTime)}`, `${pass(gate.heap)} / ${pass(gate.former.heap)}`
        ];
    }));
    return [
        `**${cells.filter(c => c.verdict === 'pass').length} of ${cells.length} cells pass.** A cell has a verdict only with ${RUNS_NEEDED} complete runs, none of them BUSY; the verdict is that of the middle run.`,
        contextsOf(cells.flatMap(c => c.runs)), verdicts, 'All runs:', all, 'The numbers of the middle run:', numbers,
        'Frame times are the intervals between shown frames (DrawFrame), unless a column says otherwise.\n' +
        'Gates (design section 8): p95 at most 25 ms at M, 33 ms and no frame over 100 ms at L; heap growth from the first to the tenth cycle under 5%; nothing drawn at rest. ' +
        'Former text, until 2026-12-25, decides nothing: 16.7 ms at M; heap growth since the load under 5%.\n' +
        `BUSY: more than ${percent(BUSY)} of the processor in use in the two seconds before or after a run, or by other programs during it ("Others during"), or not known.\n`
    ].join('\n\n');
}
