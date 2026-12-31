// Uncommitted changes on the map (ba-u11): ten repositories with a new list each every 500 ms, with the modules of the App. See README.md.
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { SIZES } from './generate-fixtures.mjs';
import { ownTime, startBrowser } from './lib/browser.mjs';
import { liveFixture } from './lib/live-fixture.mjs';
import { liveKey, liveMarkdown, pictureProblem, readLive, restProblem } from './lib/live-summary.mjs';
import { startServer } from './lib/server.mjs';
import { gitState, loadBetween, machineLoad, machineProblem, machineState, problemOf, processorTime, screenProblem } from './lib/state.mjs';
import { looksOf } from './lib/summary.mjs';
import { trace } from './lib/trace.mjs';

const HERE = dirname(fileURLToPath(import.meta.url)), REPOSITORY = resolve(HERE, '../..'), APP = join(REPOSITORY, 'src/GrayMoon.App'), WWWROOT = join(APP, 'wwwroot');
const EDGE = 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', CELLS = ['follow', 'free', 'pointer'], POINTER_MS = 15000, PANEL_MS = 5000, CALM_MS = 4500; // of the panel: so long it is used, and so long nothing happens after it
const options = {};
for (let i = 2; i < process.argv.length; i++) {
    const name = process.argv[i].replace(/^--/, ''), next = process.argv[i + 1];
    if (next === undefined || next.startsWith('--')) options[name] = true; else { options[name] = next; i++; }
}
const unknown = Object.keys(options).filter(o => !['out', 'fixture', 'cells', 'viewport', 'dpr', 'mode', 'look', 'runs', 'seconds', 'cycles', 'headless', 'software', 'summarize'].includes(o));
const cells = String(options.cells ?? CELLS.join(',')).split(','), size = options.fixture ?? 'M', mode = options.mode ?? 'paced', runs = Number(options.runs ?? 3), seconds = Number(options.seconds ?? 60), CYCLES = Number(options.cycles ?? 10), dpr = Number(options.dpr ?? 1.5), viewport = options.viewport ?? '1920x1080';
let looks = null;
try { looks = looksOf(options.look ?? 'theatre'); } catch (error) { console.error(error.message); }
if (!looks || !options.out || options.out === true || unknown.length || cells.some(c => !CELLS.includes(c)) || !SIZES[size] || !['paced', 'vsync'].includes(mode)) {
    console.error('Usage: node live.mjs --out <folder> [--cells follow,free,pointer] [--fixture M] [--viewport 1920x1080] [--dpr 1.5] [--mode paced|vsync] [--look theatre|usual|usual,theatre] [--runs 3] [--seconds 60] [--cycles 10] [--headless] [--software]\n   or: node live.mjs --out <folder> --summarize');
    process.exit(2);
}
const out = resolve(options.out), [width, height] = viewport.split('x').map(Number), sleep = ms => new Promise(r => setTimeout(r, ms));

// The map is all modules of the App, so all of them count as the renderer here.
const MAP = [join(WWWROOT, 'js/activity'), join(APP, 'Components/BranchActivity/BranchActivityTimeline.razor.js')], HARNESS = [HERE, join(WWWROOT, 'app.css'), ...['ai-generation', 'git-changes', 'branch-activity'].map(name => join(WWWROOT, 'css', name + '.css'))];
const filesOf = path => /\.\w+$/.test(path) ? [path] : readdirSync(path).sort().map(f => join(path, f)).filter(f => /\.(m?js|html)$/.test(f));
const hashOf = paths => paths.flatMap(filesOf).reduce((h, f) => h.update(readFileSync(f)), createHash('sha256')).digest('hex');
const sources = () => ({ rendererSha256: hashOf(MAP), harnessSha256: hashOf([...HARNESS, join(HERE, 'lib'), join(HERE, 'page')]) });

function checkState(expected, screen, raw, when) {
    const state = machineState(), now = sources(), problem = machineProblem(state) ?? screenProblem(state, screen);
    raw.screen[when] = { screens: state.screens, scaling: state.scaling };
    if (problem) throw new Error(problem);
    for (const name of Object.keys(now)) if (now[name] !== expected[name]) throw new Error('The files of the ' + (name === 'rendererSha256' ? 'map' : 'harness') + ' changed during the measurement.');
}

async function checkPage(edge, step) {
    const now = await edge.page.evaluate('({ width: innerWidth, height: innerHeight, left: screenX, top: screenY, visibility: document.visibilityState, resized: benchProbe.resized, hidden: benchProbe.hidden, contextsLost: benchProbe.contextsLost })');
    const problem = problemOf({ ...now, windowState: await edge.windowState() }, step, width, height);
    if (problem) throw new Error(problem);
}

async function heap(page) {
    await page.send('HeapProfiler.collectGarbage');
    await page.send('HeapProfiler.collectGarbage');
    const usage = await page.send('Runtime.getHeapUsage');
    return usage.usedSize + usage.backingStorageSize;
}

/** The pointer goes over the middle of `box` in a figure that crosses itself, 60 times a second, for as long as `isOver` says no. */
async function movePointer(page, box, isOver) {
    for (let n = 0, from = performance.now(); !isOver(); n++) {
        const t = n / 60;
        await page.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: Math.round(box.left + box.width * (0.5 + 0.35 * Math.sin(t * 1.3))), y: Math.round(box.top + box.height * (0.5 + 0.35 * Math.sin(t * 2.1))) });
        await sleep(Math.max(0, from + (n + 1) * 1000 / 60 - performance.now()));
    }
}

/** A person turns the wheel over the panel: ten times a second, half of the time down and then up again. */
async function scrollPanel(page, box) {
    const count = PANEL_MS / 100, x = Math.round(box.left + box.width / 2), y = Math.round(box.top + box.height / 2);
    for (let n = 0; n < count; n++) { await page.send('Input.dispatchMouseEvent', { type: 'mouseWheel', x, y, deltaX: 0, deltaY: n < count / 2 ? 100 : -100 }); await sleep(100); }
}

async function runCell(raw, port, fixture) {
    const edge = await startBrowser({ executable: EDGE, profile: join(out, 'profiles', `${raw.key}-${raw.run}-${process.pid}`), startUrl: `http://127.0.0.1:${port}/page/blank.html`, scale: dpr, uncapped: mode === 'paced', width, height, headless: !!options.headless, software: !!options.software });
    const { page, browser } = edge, problems = raw.problems = [];
    try {
        raw.browser = (await browser.send('Browser.getVersion')).product;
        await page.send('Runtime.enable');
        page.on('Runtime.exceptionThrown', e => problems.push(e.exceptionDetails.exception?.description ?? e.exceptionDetails.text));
        page.on('Runtime.consoleAPICalled', e => { if (e.type === 'error' || e.type === 'warning') problems.push(e.type + ': ' + e.args.map(a => a.value ?? a.description).join(' ')); });
        await sleep(1500);
        const loaded = new Promise(r => { const off = page.on('Page.loadEventFired', () => { off(); r(); }); });
        await page.send('Page.navigate', { url: `http://127.0.0.1:${port}/page/live.html?mode=${mode}&look=${raw.look}&repositories=${fixture.manifest.repositories.length}&targets=${encodeURIComponent(JSON.stringify(fixture.targets))}` });
        await loaded;
        await edge.size();
        if (!await page.evaluate('window.liveReady === true')) throw new Error('The page did not start: ' + (problems[0] ?? 'no reason was given'));
        await page.evaluate('benchProbe.resized = 0');
        raw.load = await page.evaluate('live.load()');
        raw.environment = await page.evaluate('live.environment()');
        raw.rendererInfo = await page.evaluate('live.rendererInfo()');
        if (Math.abs(raw.environment.devicePixelRatio - dpr) > 0.001) throw new Error('The device pixel ratio is ' + raw.environment.devicePixelRatio + '.');
        const picture = raw.picture = await page.evaluate('live.picture()'), wrong = pictureProblem(raw.look, picture, width, height);
        if (wrong) throw new Error(wrong);
        if (!(picture.hidden > 0)) throw new Error('The outline has nothing to scroll.');
        await checkPage(edge, 'the load');

        const ownBefore = await ownTime(browser), began = processorTime();
        const step = async (name, expression, meanwhile) => {
            const stop = await trace(browser);
            let isOver = false;
            const answer = page.evaluate(expression, seconds * 1000 + 180000).finally(() => { isOver = true; });
            if (meanwhile) await meanwhile(() => isOver);
            raw.steps[name] = await answer;
            raw.presented[name] = await stop();
            await checkPage(edge, name);
        };
        const following = async on => { if (await page.evaluate(`live.following(${on})`) !== on) throw new Error('Follow could not be switched.'); };
        if (raw.cell === 'pointer') {
            // The same view in all parts: the place that Follow has gone to, and closer, so that single files are drawn.
            await following(true);
            await step('follow on, pointer still', `live.pointer(${POINTER_MS})`);
            await step('follow on, pointer moving', `live.pointer(${POINTER_MS})`, isOver => movePointer(page, picture.stage, isOver));
            await following(false);
            await step('follow off, pointer moving', `live.pointer(${POINTER_MS})`, isOver => movePointer(page, picture.stage, isOver));
        } else {
            await following(raw.cell === 'follow');
            await step('live', `live.changes(${seconds}, ${JSON.stringify(fixture.counts(seconds * 2 + 2))})`);
            await step('idle', 'live.idle()');
            raw.heap = { cycles: [], newNames: [], nodes: [], anew: null };
            for (let i = 0; i < CYCLES; i++) { await page.evaluate(`live.appearAndGo('same', ${fixture.each})`); raw.heap.cycles.push(await heap(page)); }
            for (let i = 0; i < CYCLES; i++) { await page.evaluate(`live.appearAndGo('new${i}', ${fixture.each})`); raw.heap.newNames.push(await heap(page)); raw.heap.nodes.push(await page.evaluate('live.nodes()')); }
            await page.evaluate('live.anew()');
            raw.heap.anew = await heap(page);
            raw.heap.nodes.push(await page.evaluate('live.nodes()'));
            // Last, so that the numbers above are those of a map whose panel nobody used.
            const inPanel = async (name, act) => {
                await page.evaluate('live.calm()');
                await step(name, `live.inPanel(${PANEL_MS + CALM_MS})`, act);
                const nothing = restProblem(name, raw.steps[name]);
                if (nothing) throw new Error(nothing);
            };
            await inPanel('untouched');
            await inPanel('panel scroll', () => scrollPanel(page, picture.panel));
            await inPanel('panel cursor', () => { const end = performance.now() + PANEL_MS; return movePointer(page, picture.panel, () => performance.now() >= end); });
            raw.below = await page.evaluate('live.below()');
            const last = pictureProblem(raw.look, await page.evaluate('live.picture()'), width, height);
            if (last) throw new Error(last);
        }
        raw.otherLoad = loadBetween(began, processorTime(), await ownTime(browser) - ownBefore);
        await checkPage(edge, 'the run');
        if (problems.length) throw new Error('The page reported: ' + problems[0]);
    } finally { await edge.stop(); }
}

function summarize() {
    const folder = join(out, 'raw'), plan = JSON.parse(readFileSync(join(out, 'environment.json'), 'utf8')), notes = [];
    if (plan.source.rendererChanges.length) notes.push('the map was not committed');
    if (plan.source.harnessChanges.length) notes.push('the harness was not committed');
    if (plan.headless || plan.software) notes.push('there was no window' + (plan.software ? ' and no graphics card' : ''));
    if (plan.seconds < 60) notes.push(`the changes took ${plan.seconds} s and not 60 s`);
    if (plan.cycles !== 10) notes.push(`the heap had ${plan.cycles} cycles and not 10`);
    const all = readdirSync(folder).filter(f => f.endsWith('.json')).sort().map(f => readLive(f, readFileSync(join(folder, f), 'utf8'))), text = liveMarkdown(all, plan.runs, notes);
    writeFileSync(join(out, 'summary.json'), JSON.stringify({ source: plan.source, notes, runs: all.map(({ key, run, failed, busy, gates, summary, raw }) => ({ key, run, failed, busy, gates, summary, rendererInfo: raw.rendererInfo, machineLoadBefore: raw.machineLoadBefore, otherLoad: raw.otherLoad, machineLoadAfter: raw.machineLoadAfter })) }, null, 2));
    writeFileSync(join(out, 'summary.md'), text);
    console.log(text + '\nWritten: ' + join(out, 'summary.json') + ', summary.md, raw/');
}

if (options.summarize) { summarize(); process.exit(0); }
if (existsSync(join(out, 'raw'))) { console.error('The folder has the runs of an earlier measurement: ' + out); process.exit(2); }
const screen = machineState(), problem = machineProblem(screen);
if (problem) { console.error(problem + ' Change that and start again.'); process.exit(2); }
mkdirSync(join(out, 'raw'), { recursive: true });
const path = f => relative(REPOSITORY, f), expected = sources(), changes = gitState(REPOSITORY, path(MAP[0]), HARNESS.map(path)), more = gitState(REPOSITORY, path(MAP[1]), []);
const source = { ...changes, rendererChanges: [...new Set([...changes.rendererChanges, ...more.rendererChanges])], ...expected };
writeFileSync(join(out, 'environment.json'), JSON.stringify({ machine: screen, source, fixture: size, cells, viewport, dpr, mode, looks, runs, seconds, cycles: CYCLES, headless: !!options.headless, software: !!options.software }, null, 2));
const fixture = liveFixture(size), server = await startServer({ '/page/': join(HERE, 'page'), '/app/': WWWROOT, '/timeline/': join(APP, 'Components/BranchActivity') }, url => fixture.answer(url)), failed = [];
try {
    for (let run = 1; run <= runs; run++) for (const cell of cells) for (const look of looks) {
        const raw = { key: liveKey(size, viewport, dpr, mode, look, cell), cell, look, run, startedAt: new Date().toISOString(), screen: {}, steps: {}, presented: {} };
        try {
            checkState(expected, screen, raw, 'before');
            raw.machineLoadBefore = await machineLoad(2000);
            await runCell(raw, server.port, fixture);
            checkState(expected, screen, raw, 'after');
        } catch (error) { raw.failed = error.message; }
        raw.machineLoadAfter = await machineLoad(2000);
        writeFileSync(join(out, 'raw', `${raw.key}-r${run}.json`), JSON.stringify(raw));
        if (raw.failed) failed.push(`${raw.key} run ${run}: ${raw.failed}`);
        console.log(`${raw.key} run ${run}: ${raw.failed ? 'FAILED: ' + raw.failed : 'done'}`);
    }
} finally { server.close(); }
summarize();
process.exit(failed.length ? 1 : 0);
