// node --test dev/activity-benchmark/benchmark.test.mjs
// Holds the parts a wrong number could come from: the fixtures, the shared stand-in modules and the summary. Needs no browser.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';
import { buildFixture, KIND, NET, SEARCH_MATCHES, SEARCH_TOKEN, SIZES } from './generate-fixtures.mjs';
import { loadBetween, machineProblem, problemOf, screenProblem } from './lib/state.mjs';
import { contextsOf, framesOfPage, gates, judge, medianRun, percentile, readRun, summarizeFrames, summarizeRun, toMarkdown } from './lib/summary.mjs';
import * as numbers from './lib/summary.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const fixtures = Object.fromEntries(Object.keys(SIZES).map(name => [name, buildFixture(name)]));

function modules() {
    const context = vm.createContext({ window: {}, performance });
    for (const file of ['model', 'layout', 'scene', 'camera']) vm.runInContext(readFileSync(join(here, 'page', file + '.js'), 'utf8'), context);
    return context.window.grayMoonActivity;
}
const load = (activity, name) => { const f = buildFixture(name), model = activity.model.create(f); return { fixture: f, model, layout: activity.layout.create(model) }; };
const state = model => createHash('sha1').update(Buffer.from(model.net.slice(0, model.nodeCount))).update(JSON.stringify([...model.count.slice(0, model.nodeCount)])).update(JSON.stringify([...model.totals.slice(0, model.nodeCount * 6)])).digest('hex');

test('the fixtures have the sizes of the protocol and are the same every time', () => {
    for (const [name, size] of Object.entries(SIZES)) {
        const f = fixtures[name];
        assert.equal(f.manifest.repositories.length, size.repositories);
        assert.equal(f.steps.length, size.commits);
        assert.equal(f.repositories.reduce((s, r) => s + r.files.length, 0), size.files);
        assert.equal(JSON.stringify(f.chunks), JSON.stringify(buildFixture(name).chunks));
        let matches = 0;
        const depths = new Set();
        f.repositories.forEach(r => r.tree.files.forEach(row => {
            if (r.tree.name[row].includes(SEARCH_TOKEN)) matches++;
            let depth = 1;
            for (let p = r.tree.parent[row]; p >= 0; p = r.tree.parent[p]) depth++;
            depths.add(depth);
        }));
        assert.equal(matches, SEARCH_MATCHES);
        assert.ok(Math.min(...depths) >= 2 && Math.max(...depths) <= 9, 'path depth 2 to 9');
    }
    assert.equal(Math.max(...fixtures.L.steps.map(s => s.events.length)), 8000);
});

test('the chunks keep their limits and lose no event', () => {
    for (const f of Object.values(fixtures)) {
        const events = f.chunks.flatMap(c => c.events.stepIndex.map((s, i) => [s, c.events.pathIndex[i]]));
        assert.deepEqual(events, f.steps.flatMap((s, i) => s.events.map(e => [i, e.path])));
        for (const c of f.chunks) assert.ok(c.steps.sha.length <= 512 && JSON.stringify(c).length <= 1024 * 1024);
    }
});

test('the net state follows from the kinds, and every file is touched', () => {
    for (const f of Object.values(fixtures)) for (const r of f.repositories) {
        assert.equal(r.queue.length, 0);
        const present = new Map();
        for (const s of f.steps.filter(s => s.repo === r.index)) for (const e of s.events) {
            assert.equal(e.kind === KIND.deleted, e.net === NET.deleted || e.net === NET.transient);
            if (e.kind === KIND.added) assert.notEqual(present.get(e.path), true, 'an added path was not there');
            if (e.kind === KIND.modified && present.has(e.path)) assert.equal(present.get(e.path), true, 'a modified path was there');
            present.set(e.path, e.kind !== KIND.deleted);
            if (e.kind === KIND.renamed) present.set(e.from, false);
        }
    }
});

test('a seek gives the same state as a full replay', () => {
    const activity = modules(), a = load(activity, 'M').model, b = load(activity, 'M').model;
    activity.model.seek(b, 0);
    const expected = [state(b)];
    for (let i = 1; i <= b.steps.length; i++) { activity.model.seek(b, i); expected.push(state(b)); }
    for (const target of [500, 0, 257, 256, 255, 499, 1, 300, 12]) { activity.model.seek(a, target); assert.equal(state(a), expected[target], 'step ' + target); }
});

test('append and reconcile change only what they should', () => {
    const activity = modules(), { fixture, model, layout } = load(activity, 'S');
    activity.model.seek(model, model.steps.length);
    const x = layout.x.slice(0, model.nodeCount), before = model.nodeCount;
    const added = activity.model.append(model, fixture.append);
    activity.layout.insertFiles(model, layout, added);
    activity.model.seek(model, model.steps.length);
    assert.equal(model.steps.length, 70);
    assert.ok(added.length >= 20 && model.nodeCount === before + added.length);
    assert.deepEqual(layout.x.slice(0, before), x, 'no other node moved');
    assert.ok(added.every(id => model.net[id] === NET.added && (layout.x[id] !== 0 || layout.y[id] !== 0)));
    const others = model.steps.filter(s => s.repo !== fixture.reconcile.repoIndex);
    activity.model.reconcile(model, fixture.reconcile);
    assert.deepEqual(model.steps.filter(s => s.repo !== fixture.reconcile.repoIndex), others);
    assert.deepEqual([...model.steps.filter(s => s.repo === fixture.reconcile.repoIndex)].map(s => s.sha), fixture.reconcile.steps.sha);
    assert.equal(model.cursor, model.steps.length);
});

test('repositories do not overlap and the draw list stays inside the view', () => {
    const activity = modules(), { model, layout } = load(activity, 'L');
    activity.model.seek(model, model.steps.length);
    for (let a = 0; a < model.repoCount; a++) for (let b = a + 1; b < model.repoCount; b++)
        assert.ok(Math.hypot(layout.discX[a] - layout.discX[b], layout.discY[a] - layout.discY[b]) >= layout.discR[a] + layout.discR[b] - 0.01);
    const scene = activity.scene.create(model, layout);
    scene.width = 1920; scene.height = 1080;
    for (const k of [0.05, 0.2, 0.62, 3]) {
        const view = { cx: layout.discX[7], cy: layout.discY[7], k }, t = activity.camera.transformOf(view, 1920, 1080), n = scene.list.nodes;
        activity.scene.update(scene, t, 0);
        for (let i = 0; i < n.count; i++) {
            const sx = n.x[i] * k + t.x, sy = n.y[i] * k + t.y, r = Math.max(n.r[i] * 1.5, 11) * k + 1;
            assert.ok(sx > -1920 * 0.18 - r && sx < 1920 * 1.18 + r && sy > -1080 * 0.18 - r && sy < 1080 * 1.18 + r);
        }
        assert.ok(n.count > 0 && scene.list.labels.count <= 260);
        const ids = new Set(n.id.slice(0, n.count));
        assert.equal(ids.size, n.count, 'node ids are unique');
        const version = scene.list.version;
        activity.scene.update(scene, { ...t, x: t.x + 5 }, 16);
        assert.equal(scene.list.version, version, 'a small pan keeps the list');
    }
});

test('the summary takes the middle run and applies the limits exactly', () => {
    assert.equal(percentile([4, 1, 3, 2], 50), 2);
    assert.equal(percentile(Array.from({ length: 100 }, (_, i) => i + 1), 95), 95);
    assert.equal(percentile([], 95), null);
    const run = p95 => ({ summary: { moving: { shown: { p95 } } } });
    assert.equal(medianRun([run(30), run(10), run(20)]).summary.moving.shown.p95, 20);
    assert.equal(medianRun([run(30), run(10)]).summary.moving.shown.p95, 30, 'never the better one of two');
    const none = [0, 0, 0, 0];
    const frames = summarizeFrames({ interval: [10, 16.7, 16.8, 40], began: [16, 17, 17, 33], script: none, scene: none, draw: none, rebuilt: [1, 0, 0, 1], nodes: none, edges: none, labels: none }, 16.67);
    assert.equal(frames.timestamp.over16_7, 0.5); assert.equal(frames.timestamp.over33, 0.25); assert.equal(frames.timestamp.late, 0.25); assert.equal(frames.callback.max, 33); assert.equal(frames.rebuilds, 2);
    const summary = (p95, max, idle, growth) => ({ segments: Object.fromEntries(['pan', 'zoom', 'travel', 'playback'].map(n => [n, { shown: { p95, max } }])), idle: { drawCalls: idle, adapterPaints: 0, presentedFrames: 0 }, heap: { growth, growthSinceLoad: 2 * growth } });
    const run60 = fixture => ({ fixture, mode: 'paced' });
    assert.deepEqual(gates(run60('M'), summary(16.7, 500, 0, 0.024)), { frameTime: true, idle: true, heap: true, former: { frameTime: true, heap: true } });
    assert.deepEqual(gates(run60('M'), summary(25, 500, 0, 0.049)), { frameTime: true, idle: true, heap: true, former: { frameTime: false, heap: false } });
    assert.deepEqual(gates(run60('M'), summary(25.001, 26, 1, 0.05)), { frameTime: false, idle: false, heap: false, former: { frameTime: false, heap: false } });
    assert.equal(gates(run60('M'), summary(33.3, 34, 0, 0)).frameTime, false, 'every frame a slot late');
    assert.equal(gates(run60('L'), summary(33, 101, 0, 0)).frameTime, false);
    assert.equal(gates(run60('L'), summary(33, 100, 0, 0)).frameTime, true);
    assert.equal(gates(run60('L'), summary(33.1, 34, 0, 0)).frameTime, false, 'L has no tolerance');
    assert.equal(gates(run60('S'), summary(99, 999, 0, 0)).frameTime, null);
    assert.equal(gates({ fixture: 'M', mode: 'vsync', environment: { refreshInterval: 33.3 } }, summary(33.3, 34, 0, 0)).frameTime, null, 'a 30 Hz screen cannot tell');
});

// A run whose four segments are the same frames. interval: time stamps of the page; shown: the browser's record of the same frames.
function runOf(fixture, interval, shown, cycles = [100, 100]) {
    const none = interval.map(() => 0), frames = { interval, script: none, scene: none, draw: none, rebuilt: none, nodes: none, edges: none, labels: none };
    const moving = names => Object.fromEntries(names.map(n => [n, { frames }]));
    return {
        fixture, mode: 'paced', load: {}, machineLoadBefore: 0.02, machineLoadAfter: 0.03, otherLoad: 0.04, heap: { afterLoad: 50, cycles }, presented: { pan: shown, zoom: shown, travel: shown, playback: shown, idle: [] },
        steps: { ...moving(['pan', 'zoom', 'travel', 'playback']), inputEnd: { rows: [], eventTiming: [] }, seek: { samples: { model: [], painted: [] } }, search: {}, append: {}, reconcile: {}, idle: { drawCalls: 0, adapterPaints: 0 } }
    };
}
const evaluate = raw => { const summary = summarizeRun(raw); return { gates: gates(raw, summary), old: gates(raw, summary, 'timestamp'), pan: summary.segments.pan }; };

test('two frames that share a time stamp are not a late frame', () => {
    // Recorded: WebGL2, M, second run of 2026-12-25, playback, twelve frames. The page got 33 ms and 1 ms, the screen got a frame every 17 ms.
    const interval = [17.885, 15.51, 17.82, 16.53, 17.37, 14.635, 34.025, 0.505, 16.275, 20.16, 13.065, 18.485];
    const shown = [1867.907, 1883.422, 1901.247, 1917.776, 1935.145, 1949.79, 1966, 1984.313, 2000.588, 2020.714, 2033.818, 2052.28];
    const { gates: now, old, pan } = evaluate(runOf('M', interval, shown));
    assert.equal(old.frameTime, false);
    assert.equal(now.frameTime, true);
    assert.equal(pan.shown.late, 0); assert.equal(pan.shown.neverShown, 0); assert.ok(pan.timestamp.late > 0.05);
});

test('a frame that came late is late, whatever the page says', () => {
    const even = Array(100).fill(17), at = [];
    for (let i = 0, t = 0; i < 100; i++) { at.push(t); t += i % 16 === 15 ? 34 : 17; }
    const { gates: now, old, pan } = evaluate(runOf('M', even, at));
    assert.equal(old.frameTime, true); assert.equal(now.frameTime, false);
    assert.equal(pan.shown.late, 0.061); assert.equal(pan.shown.max, 34);
    const one = evaluate(runOf('M', even, at.map((t, i) => i * 17 + (i > 50 ? 17 : 0))));
    assert.equal(one.gates.frameTime, true, 'one of a hundred is within the limit');
    assert.equal(evaluate(runOf('L', even, at.map((t, i) => i * 17 + (i > 50 ? 100 : 0)))).gates.frameTime, false, 'but not when it takes more than 100 ms at L');
});

test('a frame that was drawn and never shown is late', () => {
    // 100 drawn, 94 shown, and the ones that were shown came evenly.
    const { gates: now, pan } = evaluate(runOf('M', Array(100).fill(17), Array.from({ length: 94 }, (_, i) => i * 17)));
    assert.equal(pan.shown.neverShown, 6); assert.equal(pan.shown.late, 0.061); assert.equal(pan.shown.max, 17);
    assert.equal(now.frameTime, false);
    assert.equal(evaluate(runOf('M', Array(100).fill(17), Array.from({ length: 97 }, (_, i) => i * 17))).gates.frameTime, true);
});

test('frames without all names are counted beside the gates', () => {
    const at = Array.from({ length: 5 }, (_, i) => i * 17), raw = runOf('M', [17, 17, 17, 17], at);
    assert.equal(summarizeRun(raw).moving.incomplete, null, 'runs that did not record it say nothing');
    for (const name of ['pan', 'zoom', 'travel', 'playback']) raw.steps[name] = { frames: { ...raw.steps[name].frames, incomplete: name === 'zoom' ? [1, 1, 0, 0] : [0, 0, 0, 0] } };
    const s = summarizeRun(raw);
    assert.equal(s.moving.incomplete, 0.125); assert.equal(s.segments.zoom.incomplete, 0.5); assert.equal(s.segments.pan.incomplete, 0);
    assert.equal(gates(raw, s).frameTime, true);
});

test('the table names the gates that decide and the former text', () => {
    // 19 ms at M, 5% growth since the load of 50 and 2% from the first to the tenth time.
    const text = toMarkdown([cellOf([1, 2, 3].map(n => file(n, 19, { heap: { afterLoad: 50, cycles: [51.5, 52.5] } })))]);
    for (const table of tables(text)) assert.ok(table.every(row => row.length === table[0].length), 'every row has all columns');
    const cell = (part, table = tables(text)[2]) => table[2][table[0].findIndex(t => t.includes(part))];
    assert.equal(cell('Frame gate / former text'), 'pass / FAIL'); assert.equal(cell('Heap gate / former text'), 'pass / FAIL');
    assert.match(text, /1 of 1 cells pass/);
});

// The raw file of a run at M whose frames are all `ms` apart. With the text of the file as the harness reads it.
const file = (run, ms = 17, more = {}) => ({ name: `M-webgl-r${run}.json`, text: JSON.stringify({ ...runOf('M', Array(100).fill(ms), Array.from({ length: 101 }, (_, i) => i * ms)), key: 'M-webgl', run, ...more }) });
const cellOf = (files, asked = 3, notes = []) => judge('M-webgl', files.map(f => readRun(f.name, f.text)), asked, notes);
const tables = text => text.split('\n\n').filter(t => t.startsWith('| ')).map(t => t.split('\n').map(row => row.slice(2, -2).split(' | ')));

test('three undisturbed runs decide by the one in the middle, and a run that misses a gate is named', () => {
    assert.equal(cellOf([file(1), file(2), file(3)]).verdict, 'pass');
    const one = cellOf([file(1), file(2, 40), file(3)]);
    assert.equal(one.verdict, 'pass'); assert.deepEqual(one.misses, ['run 2: frame time']);
    assert.match(toMarkdown([one]), /\| M-webgl \| pass \|.*run 2: frame time/);
    const two = cellOf([file(1, 40), file(2, 40), file(3)]);
    assert.equal(two.verdict, 'FAIL'); assert.equal(two.misses.length, 2);
    assert.match(toMarkdown([two, cellOf([file(1), file(2), file(3)])]), /1 of 2 cells pass/);
    assert.deepEqual(cellOf([1, 2, 3].map(n => file(n, 17, { heap: { afterLoad: 50, cycles: [100, 106] } }))).misses, [1, 2, 3].map(n => `run ${n}: heap`));
});

test('a look is a part of the key, so two looks are never one result', () => {
    const cell = ['M', '1920x1080', 1.5, 'paced'];
    assert.equal(numbers.keyOf([...cell, 'theatre'], 'webgl'), 'M-1920x1080-1.5-paced-webgl-theatre');
    assert.equal(numbers.keyOf([...cell, 'usual'], 'webgl'), 'M-1920x1080-1.5-paced-webgl-usual');
    assert.equal(numbers.keyOf(cell, 'webgl'), 'M-1920x1080-1.5-paced-webgl', 'the runs of before keep their name');
    assert.deepEqual(numbers.looksOf('usual,theatre'), ['usual', 'theatre']);
    assert.deepEqual(numbers.looksOf('theatre'), ['theatre']);
    for (const wrong of ['dark', '', 'usual,dark', 'usual,usual', true]) assert.throws(() => numbers.looksOf(wrong), /look/, String(wrong));
});

test('the summary says which look a run had, and nothing about a run that did not record it', () => {
    const lookOf = cell => { const [verdicts] = tables(toMarkdown([cell])); return verdicts[2][verdicts[0].indexOf('Look')]; };
    for (const look of ['usual', 'theatre']) {
        const cell = cellOf([1, 2, 3].map(n => file(n, 17, { look })));
        assert.equal(cell.verdict, 'pass'); assert.equal(cell.chosen.summary.look, look); assert.equal(lookOf(cell), look);
    }
    const before = cellOf([1, 2, 3].map(n => file(n)));
    assert.equal(before.verdict, 'pass'); assert.equal(before.chosen.summary.look, null); assert.equal(lookOf(before), 'not recorded');
    const mixed = cellOf([file(1, 17, { look: 'usual' }), file(2, 17, { look: 'theatre' }), file(3, 17, { look: 'theatre' })]);
    assert.equal(mixed.verdict, 'not decided'); assert.match(mixed.reasons.join(), /more than one look/);
});

test('the theatre look has a free area beside a panel, the usual look has the whole canvas', () => {
    assert.equal(numbers.areaOf('usual', 1920, 1080), null);
    assert.deepEqual(numbers.areaOf('theatre', 1920, 1080), { x: 422, y: 0, width: 1498, height: 1080, clip: { left: 0, top: 0, right: 1920, bottom: 1080 }, free: 422 });
    const small = numbers.areaOf('theatre', 1366, 768);
    assert.equal(small.x + small.width, 1366); assert.equal(small.free, 301);
});

test('fewer than three complete runs decide nothing', () => {
    for (const files of [[], [file(1)], [file(1), file(3)]]) {
        const cell = cellOf(files);
        assert.equal(cell.verdict, 'not decided'); assert.match(cell.reasons.join(), /run 2 has no file/);
        assert.match(toMarkdown([cell]), /0 of 1 cells pass/);
    }
    assert.equal(cellOf([file(1)], 1).verdict, 'not decided', 'also when only one was asked for');
    // One that failed, or was written in part, is named with its reason and stays in the list of runs.
    const failed = cellOf([file(1), { name: 'M-webgl-r2.json', text: JSON.stringify({ key: 'M-webgl', run: 2, failed: 'The window was moved.', machineLoadBefore: 0.02 }) }, file(3)]);
    assert.equal(failed.verdict, 'not decided'); assert.match(toMarkdown([failed]), /run 2 failed: The window was moved\./);
    for (const text of ['{"key":', JSON.stringify({ key: 'M-webgl', run: 2, steps: {} })]) {
        const broken = cellOf([file(1), { name: 'M-webgl-r2.json', text }, file(3)]);
        assert.equal(broken.verdict, 'not decided'); assert.match(toMarkdown([broken]), /run 2 failed: M-webgl-r2\.json cannot be summarized/);
        assert.equal(broken.runs.length, 3);
    }
});

test('a busy machine before, during or after a run decides nothing', () => {
    for (const [more, when] of [[{ machineLoadBefore: 0.11 }, 'before'], [{ machineLoadAfter: 0.5 }, 'after'], [{ machineLoadAfter: null }, 'after'], [{ otherLoad: 0.101 }, 'during'], [{ otherLoad: null }, 'during'], [{ otherLoad: undefined }, 'during']]) {
        const cell = cellOf([file(1), file(2, 17, more), file(3)]);
        assert.equal(cell.verdict, 'not decided'); assert.match(cell.reasons.join(), new RegExp('run 2 was BUSY.*' + when));
        assert.match(toMarkdown([cell]), /BUSY/);
    }
    assert.equal(cellOf([file(1), file(2, 17, { machineLoadBefore: 0.1, otherLoad: 0.1 }), file(3)]).verdict, 'pass', 'the limit itself is quiet');
});

test('another screen, size, scaling or refresh rate makes a run useless', () => {
    const screen = { screens: ['3840x2160 at 29 Hz'], scaling: 1.5 };
    assert.equal(screenProblem({ ...screen, onMains: true }, screen), null);
    for (const now of [{ ...screen, screens: ['3840x2160 at 59 Hz'] }, { ...screen, screens: ['1920x1200 at 29 Hz'] }, { ...screen, screens: [...screen.screens, '1920x1200 at 60 Hz'] }, { ...screen, scaling: 1 }, { ...screen, scaling: null }])
        assert.match(screenProblem(now, screen), /screen changed.*3840x2160 at 29 Hz, scaling 150%/);
});

test('the load of the others is the machine without this browser, and unknown when the readings do not fit', () => {
    const from = { busy: 100, all: 1000 };
    assert.equal(loadBetween(from, { busy: 130, all: 1200 }, 20), 0.05); assert.equal(loadBetween(from, { busy: 130, all: 1200 }), 0.15);
    assert.equal(loadBetween(from, { busy: 130, all: 1200 }, 31), 0, 'two clocks can differ a little');
    for (const [to, own] of [[{ busy: 130, all: 1200 }, 60], [{ busy: 130, all: 1200 }, NaN], [from, 0]]) assert.equal(loadBetween(from, to, own), null);
});

test('a tree with changes decides nothing', () => {
    const cell = cellOf([file(1), file(2), file(3)], 3, ['the renderer was not committed']);
    assert.equal(cell.verdict, 'not decided'); assert.match(toMarkdown([cell]), /the renderer was not committed/);
});

test('missing names stand beside the verdict', () => {
    const raw = JSON.parse(file(1).text);
    for (const name of ['pan', 'zoom', 'travel', 'playback']) raw.steps[name].frames.incomplete = Array.from({ length: 100 }, (_, i) => i < 25 ? 1 : 0);
    const [verdicts] = tables(toMarkdown([cellOf([1, 2, 3].map(run => ({ name: `M-webgl-r${run}.json`, text: JSON.stringify({ ...raw, run }) })))]));
    assert.deepEqual(verdicts[2].slice(0, 3), ['M-webgl', 'pass', '25.0%']);
});

test('a lost graphics context counts for the page, also after the next mount', () => {
    const native = { requestAnimationFrame() { }, addEventListener() { } }, context = vm.createContext({ window: native, performance, PerformanceObserver: class { observe() { } }, addEventListener() { }, document: { addEventListener() { } } });
    vm.runInContext(readFileSync(join(here, 'page', 'probe.js'), 'utf8'), context);
    const probe = native.benchProbe, mount = () => {
        const heard = new Set(), canvas = { addEventListener: (_, h) => heard.add(h), removeEventListener: (_, h) => heard.delete(h) }, gl = { lost: false, isContextLost: () => gl.lost };
        return { gl, heard, end: probe.watchContext(canvas, gl), lose() { gl.lost = true; heard.forEach(h => h()); } };
    };
    const first = mount(); first.lose(); first.end();
    const second = mount(); second.end();
    assert.equal(probe.contextsLost, 1); assert.equal(first.heard.size + second.heard.size, 0);
    // Given back and lost again; and one whose event had not come yet when the map was closed.
    const third = mount(); third.lose(); third.gl.lost = false; third.lose(); third.end();
    const fourth = mount(); fourth.gl.lost = true; fourth.end();
    assert.equal(probe.contextsLost, 4);
});

test('the record names the context that the page really drew with', () => {
    const native = { requestAnimationFrame() { }, addEventListener() { } }, context = vm.createContext({ window: native, performance, PerformanceObserver: class { observe() { } }, document: { addEventListener() { } } });
    vm.runInContext(readFileSync(join(here, 'page', 'probe.js'), 'utf8'), context);
    const gl = { VERSION: 1, RENDERER: 2, getParameter: what => ({ 1: 'WebGL 2.0 (test)', 2: 'hidden', 3: 'A card' })[what], getExtension: () => ({ UNMASKED_RENDERER_WEBGL: 3 }) };
    assert.deepEqual({ ...native.benchProbe.contextOf(gl) }, { version: 'WebGL 2.0 (test)', gpu: 'A card' });
    assert.equal(native.benchProbe.contextOf({ ...gl, getExtension: () => null }).gpu, 'hidden');

    const drawn = version => ({ raw: { rendererInfo: { version, gpu: 'A card' } } });
    assert.equal(contextsOf([drawn('WebGL 2.0 (test)'), drawn('WebGL 2.0 (test)')]), 'Drawn with WebGL 2.0 (test) on A card.');
    assert.equal(contextsOf([drawn('WebGL 2.0 (test)'), drawn('WebGL 1.0')]), 'Drawn with WebGL 2.0 (test) on A card; WebGL 1.0 on A card.', 'each one, when they differ');
    assert.equal(contextsOf([{ raw: { rendererInfo: { gpu: 'A card' } } }]), 'Drawn with a context whose version was not recorded.', 'a run from before this was recorded');
    assert.equal(contextsOf([{ raw: {}, failed: 'no page' }]), 'Drawn with a context whose version was not recorded.');

    const raw = JSON.parse(file(1).text);
    assert.match(toMarkdown([cellOf([1, 2, 3].map(run => ({ name: `M-webgl-r${run}.json`, text: JSON.stringify({ ...raw, run, rendererInfo: { version: 'WebGL 2.0 (test)', gpu: 'A card' } }) })))]), /Drawn with WebGL 2\.0 \(test\) on A card\./);
});

test('what ends a run is named', () => {
    const good = { width: 1920, height: 1080, resized: 0, hidden: 0, contextsLost: 0, visibility: 'visible', windowState: 'normal', left: 0, top: 0 };
    const say = more => problemOf({ ...good, ...more }, 'pan', 1920, 1080);
    assert.equal(say({}), null);
    assert.match(say({ contextsLost: 1 }), /graphics context was lost.*pan/); assert.match(say({ width: 1900 }), /moved or resized/); assert.match(say({ resized: 1 }), /moved or resized/);
    for (const more of [{ visibility: 'hidden' }, { hidden: 1 }, { windowState: 'minimized' }]) assert.match(say(more), /not visible/);
    assert.equal(machineProblem({ onMains: true, locked: false }), null);
    assert.match(machineProblem({ onMains: false, locked: false }), /battery/); assert.match(machineProblem({ onMains: true, locked: true }), /locked/);
});

test('only the frames of the page itself count', () => {
    const frame = (ts, pid, layerTreeId) => ({ name: 'DrawFrame', ts, pid, args: { layerTreeId } }), marks = [{ name: 'segment-start', ts: 1000, pid: 7 }, { name: 'segment-end', ts: 60000, pid: 7 }];
    // Before the start, in order of arrival, another process of the browser, after the end.
    assert.deepEqual(framesOfPage([frame(500, 7, 2), marks[0], frame(34000, 7, 2), frame(17000, 7, 2), frame(20000, 9, 1), marks[1], frame(61000, 7, 2)]), [16, 33]);
    assert.throws(() => framesOfPage([...marks, frame(17000, 7, 2), frame(18000, 7, 3)]), /more than one/);
    assert.throws(() => framesOfPage([marks[0]]), /no marks/);
});

test('without a record of the shown frames there is no result', () => {
    for (const shown of [undefined, [], [5]]) assert.throws(() => evaluate(runOf('M', [17, 17], shown)), /no usable record/);
});

test('the memory gate goes from the first to the tenth mount', () => {
    const at = [0, 17, 34], run = cycles => { const raw = runOf('M', [17, 17], at, cycles), s = summarizeRun(raw); return [gates(raw, s).heap, s.heap.growth, s.heap.growthSinceLoad]; };
    assert.deepEqual(run([100, 90, 104]), [true, 0.04, 1.08]);
    assert.deepEqual(run([100, 105]), [false, 0.05, 1.1]);
});

test('the measured picture has what the App draws: letters, dashed rings, circles, rings of saved files and what steps back', () => {
    const activity = modules(), { model, layout } = load(activity, 'S'), scene = activity.scene.create(model, layout), list = scene.list;
    const count = column => [...column].filter(v => v !== 0).length, part = (columns, name) => columns[name].slice(0, columns.count);
    scene.width = 1920; scene.height = 1080;
    activity.model.seek(model, model.steps.length);
    const busiest = [...layout.files.keys()].reduce((a, b) => (layout.files[b] ?? []).length > (layout.files[a] ?? []).length ? b : a, 0);
    const near = activity.camera.transformOf({ cx: layout.x[busiest], cy: layout.y[busiest], k: 0.62 }, 1920, 1080);

    activity.scene.update(scene, near, 1000);
    assert.deepEqual([...new Set(part(list.nodes, 'sign'))].sort(), [0, 1, 2, 3], 'letters of every kind');
    assert.ok(scene.uncommitted.length > 0 && count(part(list.nodes, 'isNew')) > 0, 'uncommitted files, and dashed rings');
    assert.equal(count(part(list.nodes, 'level')) + list.pulses.count, 0, 'at rest nothing steps back and nothing runs');
    activity.scene.touch(scene, 1000);
    activity.scene.update(scene, near, 1100);
    assert.ok(list.pulses.count > 0 && part(list.pulses, 'style').every(s => s === activity.scene.SAVED));
    activity.scene.update(scene, near, 2000);
    assert.equal(list.pulses.count, 0);

    const at = model.steps.findIndex((s, i) => i > 0 && s.repo !== model.steps[i - 1].repo && s.nodes.length <= 24);
    for (const i of [at - 1, at]) {
        activity.model.seek(model, i + 1);
        activity.scene.pulse(scene, model.steps[i], 3000 + 2000 * (i - at));
        scene.activeRepositories = [model.steps[i].repo]; scene.dirty = true;
        activity.scene.update(scene, near, 3000 + 2000 * (i - at));
    }
    const wide = activity.camera.transformOf(activity.camera.frame(layout.bounds, 1920, 1080, 40, 0.001, 1.5), 1920, 1080);
    activity.scene.update(scene, wide, 3300);
    assert.equal(list.pulses.count, 2 * model.steps[at].nodes.length, 'two circles for each file, as in the App');
    assert.ok(new Set(part(list.pulses, 'width')).size > 1);
    assert.ok(part(list.nodes, 'level').includes(2) && part(list.nodes, 'level').includes(0) && part(list.edges, 'level').includes(2) && part(list.labels, 'level').includes(2));
    assert.ok(part(list.nodes, 'was').some((v, i) => v !== list.nodes.level[i]), 'another repository than before');
    assert.equal(list.fade, 1);
    assert.equal(scene.uncommitted.length, 0, 'a replay has no uncommitted files');
    const version = list.version;
    activity.scene.pulse(scene, model.steps[at], 4000);
    activity.scene.update(scene, wide, 4000);
    const built = list.version;
    activity.scene.update(scene, wide, 4100);
    assert.ok(built > version && list.version === built && list.fade === 0.5, 'it steps back over some frames without another list');
});
