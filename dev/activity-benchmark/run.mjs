// Branch Activity renderer benchmark (ba-t06). See README.md.
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { cpus, release, totalmem, version } from 'node:os';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';
import { SIZES, writeFixture } from './generate-fixtures.mjs';
import { ownTime, processes, startBrowser } from './lib/browser.mjs';
import { startServer } from './lib/server.mjs';
import { gitState, loadBetween, machineLoad, machineProblem, machineState, powershell, problemOf, processorTime, screenProblem } from './lib/state.mjs';
import { BUSY, judge, MOVING, readRun, shownFrames, toMarkdown } from './lib/summary.mjs';
import { trace } from './lib/trace.mjs';

const HERE = dirname(fileURLToPath(import.meta.url));
const REPOSITORY = resolve(HERE, '../..'), WWWROOT = join(REPOSITORY, 'src/GrayMoon.App/wwwroot');
const EDGE = 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const WEBVIEW = 'C:/Program Files (x86)/Microsoft/EdgeWebView/Application';
const RENDERERS = ['cytoscape', 'canvas', 'webgl'];
const PLANS = {
    // fixture, viewport, device pixel ratio, vsync or paced
    decision: ['M', 'L'].flatMap(f => [[f, '1920x1080', 1, 'paced'], [f, '1920x1080', 1.5, 'paced'], [f, '1920x1080', 1.5, 'vsync']]),
    full: ['S', 'M', 'L'].flatMap(f => ['1920x1080', '1366x768'].flatMap(v => [1, 1.5].flatMap(d => ['vsync', 'paced'].map(m => [f, v, d, m]))))
};
const percent = v => typeof v === 'number' ? Math.round(v * 100) + '%' : 'not known';
const sleep = ms => new Promise(r => setTimeout(r, ms));

const options = {};
for (let i = 2; i < process.argv.length; i++) {
    const name = process.argv[i].replace(/^--/, '');
    const next = process.argv[i + 1];
    if (next === undefined || next.startsWith('--')) options[name] = true; else { options[name] = next; i++; }
}
const known = ['out', 'plan', 'fixtures', 'renderers', 'viewports', 'dpr', 'modes', 'runs', 'playback', 'screenshots', 'summarize'];
const unknown = Object.keys(options).filter(o => !known.includes(o));
if (!options.out || options.out === true || unknown.length) {
    console.error((unknown.length ? 'Unknown option: ' + unknown.join(', ') + '\n' : '') +
        'Usage: node run.mjs --out <folder> [--plan decision|full] [--runs 3]\n' +
        '   or: node run.mjs --out <folder> --fixtures S,M,L --renderers cytoscape,canvas,webgl --viewports 1920x1080,1366x768 --dpr 1,1.5 --modes vsync,paced [--runs 1] [--playback 60] [--screenshots with vsync only]\n' +
        '   or: node run.mjs --out <folder> --summarize');
    process.exit(2);
}
const out = resolve(options.out);
const list = (name, fallback) => String(options[name] ?? fallback).split(',');
const cellsToRun = options.plan || !options.fixtures
    ? PLANS[options.plan ?? 'decision']
    : list('fixtures').flatMap(f => list('viewports', '1920x1080').flatMap(v => list('dpr', '1').flatMap(d => list('modes', 'paced').map(m => [f, v, Number(d), m]))));
if (!cellsToRun) { console.error('Unknown plan: ' + options.plan); process.exit(2); }
if (options.screenshots && cellsToRun.some(c => c[3] === 'paced')) { console.error('--screenshots needs --modes vsync: an Edge without a frame rate limit does not answer a screenshot request while the page is still.'); process.exit(2); }
const renderers = list('renderers', RENDERERS.join(','));
const runs = Number(options.runs ?? 3), playback = Number(options.playback ?? 60);

function machine() {
    const facts = JSON.parse(powershell(`$v = Get-CimInstance Win32_VideoController;
        [ordered]@{ gpu = @($v | ForEach-Object { "$($_.Name), driver $($_.DriverVersion), $($_.CurrentHorizontalResolution)x$($_.CurrentVerticalResolution) at $($_.CurrentRefreshRate) Hz" });
        powerScheme = (powercfg /getactivescheme) -join ' ' } | ConvertTo-Json`));
    return {
        cpu: cpus()[0].model, logicalProcessors: cpus().length, memoryBytes: totalmem(), os: version() + ' ' + release(), node: process.version, ...facts, ...machineState(),
        webView2: existsSync(WEBVIEW) ? readdirSync(WEBVIEW).filter(n => /^\d/.test(n)) : []
    };
}

/** The candidate that ships is the file of the App. */
const adapterOf = name => name === 'webgl' ? join(WWWROOT, 'js/activity/activity-renderer.js') : join(HERE, `adapters/activity-renderer-${name}.js`);

/** Everything a run uses besides the renderer. A library or a style sheet of the App counts too. */
const RENDERER = adapterOf('webgl'), HARNESS = [HERE, join(WWWROOT, 'app.css'), join(WWWROOT, 'js/cytoscape.min.js')];
const hashOf = files => files.reduce((h, f) => h.update(readFileSync(f)), createHash('sha256')).digest('hex');

function sources() {
    const own = ['run.mjs', 'generate-fixtures.mjs', ...['page', 'adapters', 'lib'].flatMap(d => readdirSync(join(HERE, d)).sort().map(f => d + '/' + f))].map(f => join(HERE, f));
    return { rendererSha256: hashOf([RENDERER]), harnessSha256: hashOf([...own, ...HARNESS.slice(1)]) };
}

/** Before and after every run. The page is asked too, after each step. */
function checkState(expected, raw, when) {
    const state = machineState(), now = sources();
    raw.screen[when] = { screens: state.screens, scaling: state.scaling };
    const problem = machineProblem(state) ?? screenProblem(state, computer);
    if (problem) throw new Error(problem);
    for (const name of Object.keys(now)) if (now[name] !== expected[name]) throw new Error('The files of the ' + name.replace('Sha256', '') + ' changed during the measurement.');
}

function codeSizes() {
    const size = file => { const b = readFileSync(file); return { bytes: b.length, gzip: gzipSync(b).length }; };
    const sizes = {};
    for (const name of RENDERERS) sizes[name] = { adapter: size(adapterOf(name)), libraryAlreadyInApp: name === 'cytoscape' ? size(join(WWWROOT, 'js/cytoscape.min.js')) : null };
    return sizes;
}

const keyOf = (cell, renderer) => [...cell, renderer].join('-');

/** One browser, one candidate, the whole trace. The file is written also when the run failed, with the reason. */
async function measure(cell, renderer, run, port, expected) {
    const [fixture, viewport, dpr, mode] = cell, [width, height] = viewport.split('x').map(Number);
    const key = keyOf(cell, renderer);
    const raw = { key, fixture, viewport, dpr, mode, renderer, run, playback, startedAt: new Date().toISOString(), screen: {}, steps: {}, presented: {}, cpu: {}, heap: { cycles: [] }, processMemory: {} };
    try {
        checkState(expected, raw, 'before');
        raw.machineLoadBefore = await machineLoad(2000);
        await runTrace(raw, port);
        checkState(expected, raw, 'after');
    } catch (error) { raw.failed = error.message; }
    raw.machineLoadAfter = await machineLoad(2000);
    mkdirSync(join(out, 'raw'), { recursive: true });
    writeFileSync(join(out, 'raw', `${key}-r${run}.json`), JSON.stringify(raw));
    return raw;
}

async function runTrace(raw, port) {
    const { key, fixture, viewport, dpr, mode, renderer, run } = raw, [width, height] = viewport.split('x').map(Number);
    const edge = await startBrowser({ executable: EDGE, profile: join(out, 'profiles', `${key}-${run}-${process.pid}`), startUrl: `http://127.0.0.1:${port}/page/blank.html`, scale: dpr, uncapped: mode === 'paced', width, height });
    const { page, browser } = edge;
    const problems = raw.problems = [];
    try {
        const info = await browser.send('SystemInfo.getInfo');
        raw.browser = (await browser.send('Browser.getVersion')).product;
        raw.gpu = { devices: info.gpu.devices, features: info.gpu.featureStatus };
        await page.send('Runtime.enable');
        page.on('Runtime.exceptionThrown', e => problems.push(e.exceptionDetails.exception?.description ?? e.exceptionDetails.text));
        page.on('Runtime.consoleAPICalled', e => { if (e.type === 'error' || e.type === 'warning') problems.push(e.type + ': ' + e.args.map(a => a.value ?? a.description).join(' ')); });
        await sleep(1500);

        const loaded = new Promise(r => { const off = page.on('Page.loadEventFired', () => { off(); r(); }); });
        await page.send('Page.navigate', { url: `http://127.0.0.1:${port}/page/index.html?renderer=${renderer}&fixture=${fixture}&playback=${playback}&mode=${mode}` });
        await loaded;
        await edge.size(); // it can have been moved since the empty page
        await page.evaluate('benchProbe.resized = 0');
        raw.load = await page.evaluate('bench.load()');
        raw.environment = await page.evaluate('bench.environment()');
        checkSize(raw.environment, width, height);
        await checkPage(edge, 'the load', width, height);
        if (Math.abs(raw.environment.devicePixelRatio - dpr) > 0.001) throw new Error('The device pixel ratio is ' + raw.environment.devicePixelRatio + '.');
        await page.evaluate("bench.step('overview')");
        raw.heap.afterLoad = await heap(page);
        // Edge has other renderer processes for its built-in extensions; the page's own one did the work until now.
        const pagePid = (await processes(browser)).filter(p => p.type === 'renderer').sort((a, b) => b.cpuTime - a.cpuTime)[0].id;
        raw.processMemory.afterLoad = await processMemory(browser, pagePid);

        const picture = async name => {
            if (!options.screenshots) return;
            const { data } = await page.send('Page.captureScreenshot', { format: 'png' });
            mkdirSync(join(out, 'screenshots'), { recursive: true });
            writeFileSync(join(out, 'screenshots', `${key}-${name}.png`), Buffer.from(data, 'base64'));
        };
        const step = async (name, traced) => {
            const before = await processTimes(browser, pagePid);
            const stopTrace = traced ? await trace(browser) : null;
            raw.steps[name] = await page.evaluate(`bench.step('${name}')`, 240000);
            if (stopTrace) raw.presented[name] = await stopTrace();
            if (MOVING.includes(name)) shownFrames(raw, name); // fails without a usable record
            const after = await processTimes(browser, pagePid);
            await checkPage(edge, name, width, height);
            if (after.gpuId !== before.gpuId) raw.gpuRestarted = name;
            raw.cpu[name] = { renderer: seconds(after.renderer - before.renderer), gpu: seconds(after.gpu - before.gpu), browser: seconds(after.browser - before.browser) };
        };

        const ownBefore = await ownTime(browser), began = processorTime();
        await picture('overview');
        if (options.screenshots) for (const name of ['pictureNear', 'pictureDetail', 'picturePulse', 'pictureSearch']) { await page.evaluate(`bench.step('${name}').then(() => 0)`); await picture(name); }
        await page.evaluate("bench.step('overview')");

        for (const name of ['pan', 'zoom', 'travel', 'playback']) await step(name, true);
        await picture('after-playback');
        await step('seek', false);
        await step('search', true);
        await step('append', false);
        await step('reconcile', false);

        raw.steps.inputBegin = await page.evaluate("bench.step('inputBegin')");
        for (let i = 0; i < 60; i++) {
            const plus = i % 4 < 2;
            if (i % 2) await page.send('Input.dispatchMouseEvent', { type: 'mouseWheel', x: width / 2, y: height / 2, deltaX: 0, deltaY: plus ? -100 : 100 });
            else {
                await page.send('Input.dispatchKeyEvent', { type: 'keyDown', key: plus ? '+' : '-', code: plus ? 'NumpadAdd' : 'NumpadSubtract', windowsVirtualKeyCode: plus ? 107 : 109 });
                await page.send('Input.dispatchKeyEvent', { type: 'keyUp', key: plus ? '+' : '-', code: plus ? 'NumpadAdd' : 'NumpadSubtract', windowsVirtualKeyCode: plus ? 107 : 109 });
            }
            await sleep(90 + (i * 37) % 53); // not in step with the refresh
        }
        raw.steps.inputEnd = await page.evaluate("bench.step('inputEnd')");

        await page.evaluate("bench.step('idleBegin')");
        await step('idle', true);

        const mounts = [];
        for (let i = 0; i < 10; i++) {
            mounts.push((await page.evaluate("bench.step('remount')")).mount);
            await page.evaluate("bench.step('overview')");
            raw.heap.cycles.push(await heap(page));
        }
        raw.steps.cycles = { mounts };
        raw.processMemory.afterCycles = await processMemory(browser, pagePid);
        await checkPage(edge, 'the ten mounts', width, height);
        raw.rendererInfo = await page.evaluate("bench.step('overview').then(r => r.renderer)");
        await picture('after-cycles');
        if (raw.gpuRestarted) throw new Error('The GPU process ended and was started again during the run.');
        // The work of others from the first step to here: two readings outside the measured parts.
        raw.otherLoad = loadBetween(began, processorTime(), await ownTime(browser) - ownBefore);
        await checkPage(edge, 'the run', width, height);
        if (problems.length) throw new Error('The page reported: ' + problems[0]);
    } finally { await edge.stop(); }
}

/** Someone moved, snapped or minimized the window, or the graphics card went away: the numbers of this run are of no use. */
async function checkPage(edge, step, width, height) {
    const now = await edge.page.evaluate('({ width: innerWidth, height: innerHeight, left: screenX, top: screenY, visibility: document.visibilityState, resized: benchProbe.resized, hidden: benchProbe.hidden, contextsLost: benchProbe.contextsLost })');
    const problem = problemOf({ ...now, windowState: await edge.windowState() }, step, width, height);
    if (problem) throw new Error(problem);
}

function checkSize(actual, width, height) {
    if (actual.width !== width || actual.height !== height) throw new Error(`The page area is ${actual.width} x ${actual.height}, not ${width} x ${height}.`);
}

const seconds = v => Math.round(v * 1000) / 1000;

/** Bytes of JavaScript objects and array buffers after a garbage collection. */
async function heap(page) {
    await page.send('HeapProfiler.collectGarbage');
    await page.send('HeapProfiler.collectGarbage');
    const usage = await page.send('Runtime.getHeapUsage');
    return usage.usedSize + usage.backingStorageSize; // typed arrays live outside the V8 heap and would hide a leak
}

/** The processes that count: the page's renderer, the GPU process and the browser process. */
const relevant = (list, pagePid) => list.filter(p => p.id === pagePid || p.type === 'gpu' || p.type === 'browser');

async function processTimes(browser, pagePid) {
    const list = relevant(await processes(browser), pagePid);
    return { ...Object.fromEntries(list.map(p => [p.type, p.cpuTime])), gpuId: list.find(p => p.type === 'gpu')?.id };
}

/** Private bytes. The GPU process holds the canvases and textures that the JS heap does not show. */
async function processMemory(browser, pagePid) {
    const list = relevant(await processes(browser), pagePid);
    const rows = JSON.parse(powershell(`ConvertTo-Json -InputObject @(Get-Process -Id ${list.map(p => p.id).join(',')} | Select-Object Id, PrivateMemorySize64)`));
    return Object.fromEntries(list.map(p => [p.type, rows.find(r => r.Id === p.id).PrivateMemorySize64]));
}

function summarize() {
    const folder = join(out, 'raw'), file = join(out, 'environment.json'), plan = existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')) : {}, source = plan.source;
    const all = (existsSync(folder) ? readdirSync(folder) : []).filter(f => f.endsWith('.json')).map(f => readRun(f, readFileSync(join(folder, f), 'utf8')));
    const planned = plan.renderers ? plan.cells.flatMap(c => plan.renderers.map(r => keyOf(c, r))) : [];
    const notes = !source ? ['the revision was not recorded'] : [source.rendererChanges.length ? 'the renderer was not committed' : '', source.harnessChanges.length ? 'the harness was not committed' : ''].filter(Boolean);
    const cells = [...new Set([...planned, ...all.map(r => r.key)])].sort().map(key => judge(key, all.filter(r => r.key === key), plan.runs ?? runs, notes));
    const text = toMarkdown(cells);
    writeFileSync(join(out, 'summary.json'), JSON.stringify({
        source, codeSizes: codeSizes(), cells: cells.map(({ key, verdict, reasons, misses, chosen, runs }) => ({
            key, verdict, reasons, misses, medianRun: chosen?.run ?? null, environment: chosen?.raw.environment, browser: chosen?.raw.browser, rendererInfo: chosen?.raw.rendererInfo, summary: chosen?.summary,
            runs: runs.map(r => ({ run: r.run, failed: r.failed, busy: r.busy, gates: r.gates, movingP95: r.summary?.moving.shown.p95, machineLoadBefore: r.raw.machineLoadBefore, otherLoad: r.raw.otherLoad, machineLoadAfter: r.raw.machineLoadAfter }))
        }))
    }, null, 2));
    writeFileSync(join(out, 'summary.md'), text);
    console.log(text + '\nWritten: ' + join(out, 'summary.json') + ', summary.md, raw/');
}

if (options.summarize) { summarize(); process.exit(0); }

if (existsSync(join(out, 'raw'))) { console.error('The folder has the runs of an earlier measurement: ' + out); process.exit(2); }
const computer = machine();
const problem = machineProblem(computer);
if (problem) { console.error(problem + ' Change that and start again.'); process.exit(2); }
mkdirSync(out, { recursive: true });
const fixtures = join(out, 'fixtures'), infos = [...new Set(cellsToRun.map(c => c[0]))].map(name => { if (!SIZES[name]) throw new Error('Unknown fixture: ' + name); return writeFixture(name, fixtures); });
const path = f => relative(REPOSITORY, f), expected = sources(), source = { ...gitState(REPOSITORY, path(RENDERER), HARNESS.map(path)), ...expected };
writeFileSync(join(out, 'environment.json'), JSON.stringify({ machine: computer, source, fixtures: infos, cells: cellsToRun, renderers, runs, playback }, null, 2));
if (source.rendererChanges.length || source.harnessChanges.length) console.log('This is no run that counts: these files differ from the revision ' + source.revision + ':\n' + [...source.rendererChanges, ...source.harnessChanges].join('\n'));
const server = await startServer({ '/page/': join(HERE, 'page'), '/adapters/': join(HERE, 'adapters'), '/app/': WWWROOT, '/fixtures/': fixtures });
const failed = [], busy = load => typeof load === 'number' && load <= BUSY ? '' : ' BUSY';
const total = cellsToRun.length * runs * renderers.length, began = Date.now();
let done = 0;
try {
    for (let run = 1; run <= runs; run++) {
        for (const cell of cellsToRun) {
            for (let i = 0; i < renderers.length; i++) {
                const renderer = renderers[(i + run - 1) % renderers.length]; // another order in each run: a warm machine is not always the same candidate's
                const name = `${cell.join(' ')} ${renderer} run ${run}`;
                const { failed: reason, machineLoadBefore: before, otherLoad, machineLoadAfter: after } = await measure(cell, renderer, run, server.port, expected);
                if (reason) failed.push(`${name}: ${reason}`);
                const said = reason ? 'FAILED: ' + reason : `done, processor in use before ${percent(before)}${busy(before)}, by others during ${percent(otherLoad)}${busy(otherLoad)}, after ${percent(after)}${busy(after)}`;
                done++;
                console.log(`${done}/${total} ${name}, ${Math.round((Date.now() - began) / 1000)} s: ${said}`);
            }
        }
    }
} finally { server.close(); }
summarize();
if (failed.length) console.error(`${failed.length} of ${total} runs FAILED:\n` + failed.join('\n'));
process.exit(failed.length ? 1 : 0);
