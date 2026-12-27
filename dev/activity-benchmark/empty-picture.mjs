// How even can shown frames be at 60 Hz when nothing is drawn but one color? node empty-picture.mjs [--runs 3] [--seconds 20] [--out <file.json>]
// Without a window, at 1920x1080 and pixel ratio 1.5. See README.md, "Why 16.7 ms cannot be reached".
// --window: one run of WebGL at the pace of the harness in a window, as the measurement has it, with what other programs use meanwhile. It flickers.
// It decides whether a measuring run can start on this screen: its p95 has to be within the gate of M, and the others within the limit of BUSY.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { ownTime, startBrowser } from './lib/browser.mjs';
import { startServer } from './lib/server.mjs';
import { loadBetween, machineProblem, machineState, processorTime } from './lib/state.mjs';
import { BUSY, percentile } from './lib/summary.mjs';
import { trace } from './lib/trace.mjs';

const option = (name, fallback) => { const i = process.argv.indexOf('--' + name); return i < 0 ? fallback : process.argv[i + 1]; };
const inWindow = process.argv.includes('--window'), runs = Number(option('runs', inWindow ? 1 : 3)), seconds = Number(option('seconds', 20)), out = option('out', null), rows = [];
const round = v => Math.round(v * 10) / 10, folder = mkdtempSync(join(tmpdir(), 'activity-empty-'));
const state = inWindow ? machineState() : null, problem = state && machineProblem(state);
if (problem) { console.error(problem); process.exit(2); }
const server = await startServer({ '/page/': join(dirname(fileURLToPath(import.meta.url)), 'page') });
let about = {};
try {
    for (let run = 1; run <= runs; run++) {
        const edge = await startBrowser({
            executable: 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', profile: join(folder, 'run' + run), startUrl: `http://127.0.0.1:${server.port}/page/empty.html`,
            scale: 1.5, uncapped: true, width: 1920, height: 1080, headless: !inWindow
        });
        try {
            for (const pace of inWindow ? ['timer'] : ['timer', 'exact']) for (const picture of inWindow ? ['webgl2'] : run % 2 ? ['2d', 'webgl2'] : ['webgl2', '2d']) {
                const stop = await trace(edge.browser), from = processorTime(), own = await ownTime(edge.browser);
                await edge.page.evaluate(`run('${picture}', '${pace}', ${seconds * 1000})`);
                const to = processorTime(), processor = loadBetween(from, to), others = loadBetween(from, to, await ownTime(edge.browser) - own), at = await stop(), gaps = at.slice(1).map((t, i) => t - at[i]);
                rows.push({ run, picture, pace, frames: at.length, p50: round(percentile(gaps, 50)), p95: round(percentile(gaps, 95)), longest: round(Math.max(...gaps)), over16_7: round(gaps.filter(g => g > 16.7).length / gaps.length * 100), processor, others });
                console.log(JSON.stringify(rows.at(-1)));
            }
            about = { browser: (await edge.browser.send('Browser.getVersion')).product, gpu: await edge.page.evaluate('gpu') };
        } finally { await edge.stop(); }
    }
} finally {
    server.close();
    // Edge can hold its folder for a while after its end. The numbers do not depend on it.
    try { rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 250 }); } catch (e) { console.warn('This folder was left: ' + folder + ' (' + e.code + ')'); }
}
if (inWindow) {
    const bad = rows.filter(r => r.p95 > 25 || !(r.others !== null && r.others <= BUSY));
    console.log(`Screen: ${state.screens.join(', ')}, scaling ${state.scaling * 100}%. ${bad.length ? 'NOT READY: a measuring run would fail or be BUSY by itself on this machine.' : 'Ready: the empty picture is within the gate of M, and the others are within the limit.'}`);
    process.exitCode = bad.length ? 1 : 0;
}
if (out) writeFileSync(out, JSON.stringify({ measured: new Date().toISOString().slice(0, 10), seconds, ...about, ...(state && { screens: state.screens, scaling: state.scaling }), rows }, null, 2) + '\n');
