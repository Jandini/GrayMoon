// The numbers and gates of live.mjs. The rules of a verdict are those of summary.mjs.
import { BUSY, contextsOf, judge, lookOf, percentile, RUNS_NEEDED } from './summary.mjs';

const SLOT = 1000 / 60, round = v => v === null || v === undefined ? null : Math.round(v * 1000) / 1000;
const RESTS = ['untouched', 'panel scroll', 'panel cursor']; // the map is at rest beside the open panel: nobody does anything, a person scrolls in the panel, the cursor is over it
const spread = values => ({ median: round(percentile(values, 50)), p95: round(percentile(values, 95)), max: round(percentile(values, 100)) });

/** The name of a cell. The runs from before 2026-12-31 have no look in it. */
export const liveKey = (size, viewport, dpr, mode, look, cell) => [size, viewport, dpr, mode, look, cell].join('-');

/** What is wrong with the look of the page, or null. In theatre mode the canvas is as large as the window, which the view fills here; else as large as the stage beside the panel. */
export function pictureProblem(look, { isMarked, canvas, stage, panel }, width, height) {
    const isSame = (a, b) => Math.abs(a.width - b.width) <= 1 && Math.abs(a.height - b.height) <= 1, size = v => `${v.width} x ${v.height}`;
    if (isMarked !== (look === 'theatre')) return `The page does not have the look ${look}.`;
    if (Math.abs(panel.width - 352) > 1) return `The panel is ${panel.width} pixels wide and not 22rem.`;
    const wanted = look === 'theatre' ? { width, height } : stage;
    return isSame(canvas, wanted) ? null : `The canvas is ${size(canvas)} and not ${size(wanted)}.`;
}

/** Why a rest step of the panel measured nothing, or null. `used`: how many scrolls found the panel in use, `isUsed`: it still is, long after the last input. */
export function restProblem(name, { scrolled, used, moved, isUsed }) {
    if (name === 'panel scroll' && !(scrolled > 0)) return 'The panel did not scroll.';
    if (name === 'panel scroll' && !(used > 0)) return 'The panel was not in use while it scrolled.';
    if (name === 'panel cursor' && !(moved > 0)) return 'The cursor was not on the panel.';
    return isUsed ? 'The panel is still in use after the last input.' : null;
}

/**
 * How long the person waited for each picture. The map draws only when something changed, so the time from the last picture until it wanted the next one is no
 * delay: an interval begins at the later of the two. A picture that was drawn and never shown counts as one that never came.
 * `frames`: columns of page/live.js, in ms from the start mark, as `shown`, the browser's own record.
 */
export function waits(frames, shown) {
    const drawn = frames.began.map((began, i) => ({ began, asked: frames.asked[i] })).filter((_, i) => frames.drew[i] > 0), intervals = [];
    let at = 0;
    for (let i = 1; i < shown.length; i++) {
        while (at < drawn.length && drawn[at].began <= shown[i - 1]) at++;
        if (at >= drawn.length || drawn[at].began > shown[i]) continue; // a picture of the page around the map
        intervals.push(shown[i] - Math.max(shown[i - 1], drawn[at].asked));
    }
    return { intervals, never: Math.max(0, drawn.length - shown.length) };
}

function partOf(step, shown) {
    const { intervals, never } = waits(step.frames, shown), judged = intervals.concat(Array(never).fill(Infinity)), f = step.frames;
    const built = f.scene.filter((_, i) => f.built[i] > 0), drawn = f.drew.reduce((a, b) => a + b, 0);
    return {
        seconds: step.seconds, frames: f.began.length, drawn, shown: { ...spread(judged), max: round(Math.max(0, ...intervals)), late: judged.length ? round(judged.filter(v => v > SLOT * 1.5).length / judged.length) : null, neverShown: never },
        builds: built.length, buildMs: spread(built), script: spread(f.script), draw: spread(f.draw), incomplete: drawn ? round(f.incomplete.reduce((a, b) => a + b, 0) / drawn) : null,
        lists: step.lists, moves: step.moves, reduced: step.reduced, withoutStars: step.withoutStars ?? 0, longTasks: step.longTasks.length
    };
}

export function summarizeLive(raw) {
    const s = { parts: Object.fromEntries(Object.entries(raw.steps).filter(([name]) => name !== 'idle' && !RESTS.includes(name)).map(([name, step]) => [name, partOf(step, raw.presented[name])])) };
    if (raw.steps.idle) s.idle = { draws: raw.steps.idle.draws, callbacks: raw.steps.idle.callbacks, presented: raw.presented.idle.length };
    // The page shows pictures of its own there: a list that scrolls, a line that appears. Only what the map did is judged.
    if (RESTS.every(name => raw.steps[name])) s.rest = Object.fromEntries(RESTS.map(name => [name, { draws: raw.steps[name].draws, callbacks: raw.steps[name].callbacks, timers: raw.steps[name].timers, presented: raw.presented[name].length }]));
    const growth = cycles => cycles?.length ? round(cycles.at(-1) / cycles[0] - 1) : null;
    s.heap = { growth: growth(raw.heap?.cycles), growthWithNewNames: growth(raw.heap?.newNames) };
    if (raw.heap?.newNames.length > 1) {
        const { newNames, nodes, anew } = raw.heap, last = newNames.length - 1, mb = v => round(v / 1e6);
        Object.assign(s.heap, { perThousandNames: mb((newNames[last] - newNames[0]) / (nodes[last] - nodes[0]) * 1000), before: mb(newNames[last]), afterNewData: mb(anew), nodes: nodes[last], nodesAfterNewData: nodes[last + 1] });
    }
    if (s.parts.live) s.moving = { shown: s.parts.live.shown };
    return s;
}

/**
 * Design of the uncommitted files, section 7: the gates of M, 0 frames 2 s after the last change, heap growth under 5% over ten cycles of 1,500 files.
 * rest (THR-8.2 and THR-8.3 of branch-activity-theatre-mode): once the map has come to rest, nothing draws a frame of it, also no scroll and no cursor in the panel, and no timer
 * is left that began then. null: not measured. `idle` is another limit: it asks for that 2 s after the last change, also while Follow still goes to what was saved.
 */
export const gatesOf = s => ({
    frameTime: s.parts.live.shown.p95 <= 25,
    idle: s.idle.draws === 0 && s.idle.callbacks === 0 && s.idle.presented === 0,
    heap: s.heap.growth < 0.05,
    rest: s.rest ? Object.values(s.rest).every(p => p.draws === 0 && p.callbacks === 0 && p.timers === 0) : null
});

export function readLive(name, text) {
    const [, key, number] = /^(.*)-r(\d+)\.json$/.exec(name) ?? [null, name, NaN], result = { key, run: Number(number), raw: {}, summary: null, gates: null, failed: null, busy: [], notes: [] };
    try {
        result.raw = JSON.parse(text);
        if (result.raw.failed) result.failed = result.raw.failed;
        else { result.summary = summarizeLive(result.raw); if (result.summary.parts.live) result.gates = gatesOf(result.summary); }
    } catch (error) { result.summary = result.gates = null; result.failed = `${name} cannot be summarized: ${error.message}`; }
    // The host takes the stars away together with other detail when the map is slow. What is left is not the picture that was asked for.
    const poor = result.summary && result.raw.look === 'theatre' ? Object.values(result.summary.parts).reduce((sum, p) => sum + p.withoutStars, 0) : 0;
    if (poor) result.notes.push(`${poor} pictures without stars`);
    if (!result.failed) for (const [when, load] of [['before', result.raw.machineLoadBefore], ['during', result.raw.otherLoad], ['after', result.raw.machineLoadAfter]]) if (!(typeof load === 'number' && load <= BUSY)) result.busy.push(when);
    return result;
}

export function liveMarkdown(runs, asked, notes) {
    const isLive = r => r.raw.cell !== 'pointer' && !r.key.endsWith('-pointer'), keys = [...new Set(runs.filter(isLive).map(r => r.key))].sort(), cells = keys.map(key => judge(key, runs.filter(r => r.key === key), asked, notes));
    const percent = v => typeof v === 'number' ? (v * 100).toFixed(1) + '%' : '-', ms = v => Number.isFinite(v) ? v : 'never', pass = v => v === null ? '-' : v ? 'pass' : 'FAIL';
    const table = (heads, rows) => [heads, heads.map(() => '---'), ...rows].map(row => '| ' + row.map(c => String(c === '' ? '-' : c).replaceAll('|', '/').replaceAll('\n', ' ')).join(' | ') + ' |').join('\n');
    const load = r => [percent(r.raw.machineLoadBefore), percent(r.raw.otherLoad), percent(r.raw.machineLoadAfter), [r.failed ? 'FAILED: ' + r.failed : '', r.busy.length ? 'BUSY ' + r.busy.join(', ') : ''].filter(Boolean).join('; ')];
    const verdicts = table(['Cell', 'Verdict', 'Look', 'Not decided because', 'Runs that miss a gate'], cells.map(c => [c.key, c.verdict, lookOf(c.runs), c.reasons.join('; '), c.misses.join('; ')]));
    const all = table(['Cell', 'Run', 'Frame gate', 'Idle gate', 'Heap gate', 'Rest gate', 'p50 / p95 / longest', 'Late / never shown', 'Pictures', 'Builds', 'Build p95 / longest', 'Script p95', 'Lists', 'Less detail', '2 s after the last change: draws / callbacks / shown', 'At rest: draws / callbacks / new timers', 'With a scroll in the panel', 'With the cursor on the panel', 'Build in ms without / with the part below the panel', 'Heap growth: same names / new names', 'MB per 1,000 new names', 'MB before / after new data', 'Processor before', 'Others during', 'After', 'Remarks'], runs.filter(isLive).map(r => {
        if (!r.summary) return [r.key, r.run, ...Array(20).fill('-'), ...load(r)];
        const p = r.summary.parts.live, i = r.summary.idle, rest = name => r.summary.rest ? ['draws', 'callbacks', 'timers'].map(n => r.summary.rest[name][n]).join(' / ') : '-';
        const below = r.raw.below?.map(b => `${b.zoom}: ${b.without} / ${b.with}`).join('; ') ?? '-';
        return [r.key, r.run, pass(r.gates.frameTime), pass(r.gates.idle), pass(r.gates.heap), pass(r.gates.rest), `${p.shown.median} / ${ms(p.shown.p95)} / ${p.shown.max}`, `${percent(p.shown.late)} / ${p.shown.neverShown}`, p.drawn, p.builds, `${p.buildMs.p95} / ${p.buildMs.max}`, p.script.p95, p.lists, p.reduced,
            `${i.draws} / ${i.callbacks} / ${i.presented}`, ...RESTS.map(rest), below, `${percent(r.summary.heap.growth)} / ${percent(r.summary.heap.growthWithNewNames)}`, r.summary.heap.perThousandNames ?? '-', `${r.summary.heap.before ?? '-'} / ${r.summary.heap.afterNewData ?? '-'}`, ...load(r)];
    }));
    const pointer = table(['Cell', 'Run', 'Part', 'Pointer events', 'Pictures', 'Builds', 'Build p50 / p95 / longest', 'Script p95', 'p50 / p95 / longest', 'Late / never shown', 'Processor before', 'Others during', 'After', 'Remarks'], runs.filter(r => !isLive(r)).flatMap(r => !r.summary ? [[r.key, r.run, ...Array(8).fill('-'), ...load(r)]] : Object.entries(r.summary.parts).map(([name, p]) =>
        [r.key, r.run, name, p.moves, p.drawn, p.builds, `${p.buildMs.median ?? '-'} / ${p.buildMs.p95 ?? '-'} / ${p.buildMs.max ?? '-'}`, p.script.p95 ?? '-', `${p.shown.median ?? '-'} / ${p.shown.p95 === null ? '-' : ms(p.shown.p95)} / ${p.shown.max}`, `${percent(p.shown.late)} / ${p.shown.neverShown}`, ...load(r)])));
    return [
        `**${cells.filter(c => c.verdict === 'pass').length} of ${cells.length} cells pass.** A cell has a verdict only with ${RUNS_NEEDED} complete runs, none of them BUSY; the verdict is that of the middle run.`, contextsOf(runs), verdicts, 'Uncommitted changes, all runs:', all,
        'The pointer on the map. No gate: these numbers answer a question of the review.', pointer,
        'Times are in ms. p50, p95 and the longest are the waits for a shown picture (DrawFrame), from the picture before or from the moment the map wanted this one. Gates: p95 at most 25 ms; nothing drawn from 2 s after the last change; heap growth from the first to the tenth cycle of 1,500 files under 5%; at rest with the open panel no drawing, no frame callback and no new timer, also with a scroll and the cursor in the panel.\n'
    ].join('\n\n');
}
