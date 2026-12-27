// The numbers and gates of live.mjs. The rules of a verdict are those of summary.mjs.
import { BUSY, contextsOf, judge, percentile, RUNS_NEEDED } from './summary.mjs';

const SLOT = 1000 / 60, round = v => v === null || v === undefined ? null : Math.round(v * 1000) / 1000;
const spread = values => ({ median: round(percentile(values, 50)), p95: round(percentile(values, 95)), max: round(percentile(values, 100)) });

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
        lists: step.lists, moves: step.moves, reduced: step.reduced, longTasks: step.longTasks.length
    };
}

export function summarizeLive(raw) {
    const s = { parts: Object.fromEntries(Object.entries(raw.steps).filter(([name]) => name !== 'idle').map(([name, step]) => [name, partOf(step, raw.presented[name])])) };
    if (raw.steps.idle) s.idle = { draws: raw.steps.idle.draws, callbacks: raw.steps.idle.callbacks, presented: raw.presented.idle.length };
    const growth = cycles => cycles?.length ? round(cycles.at(-1) / cycles[0] - 1) : null;
    s.heap = { growth: growth(raw.heap?.cycles), growthWithNewNames: growth(raw.heap?.newNames) };
    if (raw.heap?.newNames.length > 1) {
        const { newNames, nodes, anew } = raw.heap, last = newNames.length - 1, mb = v => round(v / 1e6);
        Object.assign(s.heap, { perThousandNames: mb((newNames[last] - newNames[0]) / (nodes[last] - nodes[0]) * 1000), before: mb(newNames[last]), afterNewData: mb(anew), nodes: nodes[last], nodesAfterNewData: nodes[last + 1] });
    }
    if (s.parts.live) s.moving = { shown: s.parts.live.shown };
    return s;
}

/** Design of the uncommitted files, section 7: the gates of M, 0 frames 2 s after the last change, heap growth under 5% over ten cycles of 1,500 files. */
export const gatesOf = s => ({ frameTime: s.parts.live.shown.p95 <= 25, idle: s.idle.draws === 0 && s.idle.callbacks === 0 && s.idle.presented === 0, heap: s.heap.growth < 0.05 });

export function readLive(name, text) {
    const [, key, number] = /^(.*)-r(\d+)\.json$/.exec(name) ?? [null, name, NaN], result = { key, run: Number(number), raw: {}, summary: null, gates: null, failed: null, busy: [] };
    try {
        result.raw = JSON.parse(text);
        if (result.raw.failed) result.failed = result.raw.failed;
        else { result.summary = summarizeLive(result.raw); if (result.summary.parts.live) result.gates = gatesOf(result.summary); }
    } catch (error) { result.summary = result.gates = null; result.failed = `${name} cannot be summarized: ${error.message}`; }
    if (!result.failed) for (const [when, load] of [['before', result.raw.machineLoadBefore], ['during', result.raw.otherLoad], ['after', result.raw.machineLoadAfter]]) if (!(typeof load === 'number' && load <= BUSY)) result.busy.push(when);
    return result;
}

export function liveMarkdown(runs, asked, notes) {
    const isLive = r => r.raw.cell !== 'pointer' && !r.key.endsWith('-pointer'), keys = [...new Set(runs.filter(isLive).map(r => r.key))].sort(), cells = keys.map(key => judge(key, runs.filter(r => r.key === key), asked, notes));
    const percent = v => typeof v === 'number' ? (v * 100).toFixed(1) + '%' : '-', ms = v => Number.isFinite(v) ? v : 'never', pass = v => v ? 'pass' : 'FAIL';
    const table = (heads, rows) => [heads, heads.map(() => '---'), ...rows].map(row => '| ' + row.map(c => String(c === '' ? '-' : c).replaceAll('|', '/').replaceAll('\n', ' ')).join(' | ') + ' |').join('\n');
    const load = r => [percent(r.raw.machineLoadBefore), percent(r.raw.otherLoad), percent(r.raw.machineLoadAfter), [r.failed ? 'FAILED: ' + r.failed : '', r.busy.length ? 'BUSY ' + r.busy.join(', ') : ''].filter(Boolean).join('; ')];
    const verdicts = table(['Cell', 'Verdict', 'Not decided because', 'Runs that miss a gate'], cells.map(c => [c.key, c.verdict, c.reasons.join('; '), c.misses.join('; ')]));
    const all = table(['Cell', 'Run', 'Frame gate', 'Idle gate', 'Heap gate', 'p50 / p95 / longest', 'Late / never shown', 'Pictures', 'Builds', 'Build p95 / longest', 'Script p95', 'Lists', 'Less detail', 'At rest: draws / callbacks / shown', 'Heap growth: same names / new names', 'MB per 1,000 new names', 'MB before / after new data', 'Processor before', 'Others during', 'After', 'Remarks'], runs.filter(isLive).map(r => {
        if (!r.summary) return [r.key, r.run, ...Array(15).fill('-'), ...load(r)];
        const p = r.summary.parts.live, i = r.summary.idle;
        return [r.key, r.run, pass(r.gates.frameTime), pass(r.gates.idle), pass(r.gates.heap), `${p.shown.median} / ${ms(p.shown.p95)} / ${p.shown.max}`, `${percent(p.shown.late)} / ${p.shown.neverShown}`, p.drawn, p.builds, `${p.buildMs.p95} / ${p.buildMs.max}`, p.script.p95, p.lists, p.reduced,
            `${i.draws} / ${i.callbacks} / ${i.presented}`, `${percent(r.summary.heap.growth)} / ${percent(r.summary.heap.growthWithNewNames)}`, r.summary.heap.perThousandNames ?? '-', `${r.summary.heap.before ?? '-'} / ${r.summary.heap.afterNewData ?? '-'}`, ...load(r)];
    }));
    const pointer = table(['Cell', 'Run', 'Part', 'Pointer events', 'Pictures', 'Builds', 'Build p50 / p95 / longest', 'Script p95', 'p50 / p95 / longest', 'Late / never shown', 'Processor before', 'Others during', 'After', 'Remarks'], runs.filter(r => !isLive(r)).flatMap(r => !r.summary ? [[r.key, r.run, ...Array(8).fill('-'), ...load(r)]] : Object.entries(r.summary.parts).map(([name, p]) =>
        [r.key, r.run, name, p.moves, p.drawn, p.builds, `${p.buildMs.median ?? '-'} / ${p.buildMs.p95 ?? '-'} / ${p.buildMs.max ?? '-'}`, p.script.p95 ?? '-', `${p.shown.median ?? '-'} / ${p.shown.p95 === null ? '-' : ms(p.shown.p95)} / ${p.shown.max}`, `${percent(p.shown.late)} / ${p.shown.neverShown}`, ...load(r)])));
    return [
        `**${cells.filter(c => c.verdict === 'pass').length} of ${cells.length} cells pass.** A cell has a verdict only with ${RUNS_NEEDED} complete runs, none of them BUSY; the verdict is that of the middle run.`, contextsOf(runs), verdicts, 'Uncommitted changes, all runs:', all,
        'The pointer on the map. No gate: these numbers answer a question of the review.', pointer,
        'Times are in ms. p50, p95 and the longest are the waits for a shown picture (DrawFrame), from the picture before or from the moment the map wanted this one. Gates: p95 at most 25 ms; nothing drawn from 2 s after the last change; heap growth from the first to the tenth cycle of 1,500 files under 5%.\n'
    ].join('\n\n');
}
