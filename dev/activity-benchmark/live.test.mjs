// The rules of live.mjs that need no browser: node --test live.test.mjs
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { BASE, HEAP_FILES, liveFixture } from './lib/live-fixture.mjs';
import { gatesOf, summarizeLive, waits } from './lib/live-summary.mjs';
import * as live from './lib/live-summary.mjs';

const at = (path, base = 'http://x' + BASE) => new URL(base + path), M = liveFixture('M'), own = M.manifest.projectionGeneration;
const list = (id, state) => M.answer(at(`pending/${id}?version=7&state=${state}`));
const frames = rows => ({ asked: rows.map(r => r[0]), began: rows.map(r => r[1]), drew: rows.map(r => r[2] ?? 1), script: rows.map(() => 1), scene: rows.map(() => 1), draw: rows.map(() => 1), built: rows.map(() => 1), incomplete: rows.map(() => 0) });

test('ten repositories get one to three files each time, each one different from the time before', () => {
    assert.equal(M.targets.length, 10);
    const counts = M.counts(121);
    assert.ok(counts.flat().every(n => n >= 1 && n <= 3));
    for (const [i, id] of M.targets.entries()) for (let n = 1; n < 121; n++) {
        const before = list(id, `save-${n - 1}`), now = list(id, `save-${n}`);
        assert.equal(now.count, counts[n][i]);
        const stamps = new Set(before.entries.map(e => e.stamp));
        assert.ok(now.entries.every(e => !stamps.has(e.stamp)), 'a save has a new stamp');
    }
});

test('a list is the same each time and says which version and commit it is about', () => {
    const id = M.targets[3], answer = list(id, 'save-5');
    assert.deepEqual(answer, list(id, 'save-5'));
    assert.equal(answer.version, '7');
    assert.equal(answer.headSha, M.manifest.repositories[id - 1].tipSha);
    assert.equal(answer.count, answer.entries.length);
});

test('the heap cycles have all their files, whatever the number of repositories, and the names say which', () => {
    for (const fixture of [M, liveFixture('S')]) {
        const paths = names => fixture.targets.flatMap(id => fixture.answer(at(`pending/${id}?version=1&state=many-${names}`)).entries.map(e => id + e.path));
        assert.equal(new Set(paths('a')).size, fixture.each * fixture.targets.length);
        assert.ok(HEAP_FILES - fixture.each * fixture.targets.length < fixture.targets.length);
        assert.deepEqual(paths('a'), paths('a'));
        assert.ok(!paths('b').some(p => paths('a').includes(p)));
    }
});

test('the same history comes under another generation, all its parts alike', () => {
    const manifest = M.answer(at('manifest?again=2')), generation = manifest.projectionGeneration;
    assert.notEqual(generation, M.answer(at('manifest?again=1')).projectionGeneration);
    assert.equal(M.answer(at(`paths/${generation}/0`)).projectionGeneration, generation);
    assert.equal(M.answer(at(`chunks/${generation}/0`)).projectionGeneration, generation);
    assert.deepEqual(M.answer(at(`chunks/${generation}/0`)).steps, M.answer(at(`chunks/${own}/0`)).steps);
    assert.equal(M.answer(at('paths/other/0')), undefined);
    assert.equal(M.answer(new URL('http://x/app/app.css')), undefined);
});

test('the time in which the map wanted no picture is no wait', () => {
    // Pictures at 10 and 26, rest, wanted again at 500 and shown at 520.
    assert.deepEqual(waits(frames([[0, 5], [16, 20], [500, 505]]), [10, 26, 520]).intervals, [10, 20]);
    // Wanted all the time: from picture to picture.
    assert.deepEqual(waits(frames([[0, 5], [6, 20], [21, 60]]), [10, 26, 66]).intervals, [16, 40]);
});

test('a frame without a drawing and a picture of something else are not judged; a drawing that was never shown is', () => {
    assert.deepEqual(waits(frames([[0, 5], [6, 20, 0], [21, 60]]), [10, 66]).intervals, [45]);
    assert.deepEqual(waits(frames([[0, 5]]), [10, 30]).intervals, []);
    assert.equal(waits(frames([[0, 5], [6, 20], [21, 40]]), [10, 26]).never, 1);
});

test('the gates: 25 ms, nothing at rest, and the heap with the same names', () => {
    const step = (seconds, rows) => ({ seconds, frames: frames(rows), lists: 0, moves: 0, reduced: 0, longTasks: [], draws: 0, callbacks: 0 });
    const raw = (length, cycles, presented = []) => ({
        steps: { live: step(1, Array.from({ length: 50 }, (_, i) => [Math.max(0, (i - 1) * length + 2), i * length + 1])), idle: step(10, []) },
        presented: { live: Array.from({ length: 50 }, (_, i) => i * length + 5), idle: presented }, heap: { cycles, newNames: [10e6, 14e6], nodes: [1000, 21000, 900], anew: 9e6 }
    });
    const good = summarizeLive(raw(16, [10, 10.4]));
    assert.deepEqual(gatesOf(good), { frameTime: true, idle: true, heap: true, rest: null });
    assert.equal(good.heap.perThousandNames, 0.2);
    assert.equal(good.heap.afterNewData, 9);
    assert.deepEqual(gatesOf(summarizeLive(raw(30, [10, 10.6], [3]))), { frameTime: false, idle: false, heap: false, rest: null });
});

const still = { seconds: 9, frames: frames([]), lists: 0, moves: 0, reduced: 0, longTasks: [], draws: 0, callbacks: 0, timers: 0 };
/** The raw file of a good run. The page around the map shows pictures while a person scrolls in the panel: those are not the map's. */
const rawOf = (more = {}, steps = {}) => ({
    cell: 'follow', look: 'theatre', machineLoadBefore: 0.02, otherLoad: 0.02, machineLoadAfter: 0.02,
    steps: { live: { ...still, frames: frames(Array.from({ length: 50 }, (_, i) => [Math.max(0, (i - 1) * 16 + 2), i * 16 + 1])) }, idle: still, untouched: still, 'panel scroll': still, 'panel cursor': still, ...steps },
    presented: { live: Array.from({ length: 50 }, (_, i) => i * 16 + 5), idle: [], untouched: [], 'panel scroll': [3, 20, 40], 'panel cursor': [5] }, heap: { cycles: [10, 10.1], newNames: [10e6, 14e6], nodes: [1000, 21000, 900], anew: 9e6 }, ...more
});
const KEY = 'M-1920x1080-1.5-paced-theatre-follow', summaryOf = raws => live.liveMarkdown(raws.map((raw, i) => live.readLive(`${KEY}-r${i + 1}.json`, JSON.stringify(raw))), raws.length, []);

test('at rest, also with a scroll and the cursor in the panel, nothing of the map is drawn and the panel leaves no timer', () => {
    const gate = steps => gatesOf(summarizeLive(rawOf({}, steps))).rest;
    assert.equal(gate({}), true, 'the pictures of the page are not judged');
    for (const name of ['untouched', 'panel scroll', 'panel cursor']) for (const one of ['draws', 'callbacks', 'timers']) assert.equal(gate({ [name]: { ...still, [one]: 1 } }), false, `${name}: ${one}`);
    assert.deepEqual(Object.keys(summarizeLive(rawOf()).parts), ['live'], 'they are at rest and have no frame time');
});

test('a run without the rest in the panel decides nothing, and one that misses it fails', () => {
    assert.match(summaryOf([rawOf(), rawOf(), rawOf()]), new RegExp(`\\| ${KEY} \\| pass \\|`));
    const { 'panel scroll': _, ...without } = rawOf().steps, before = { ...rawOf(), steps: without };
    assert.equal(gatesOf(summarizeLive(before)).rest, null);
    assert.match(summaryOf([before, before, before]), /not decided \| .*the rest with the open panel was not measured/);
    const drawn = rawOf({}, { 'panel scroll': { ...still, draws: 2 } });
    assert.match(summaryOf([drawn, drawn, drawn]), new RegExp(`\\| ${KEY} \\| FAIL \\|.*run 1: rest`));
});

test('a run in theatre mode that lost its stars decides nothing: the map had less detail', () => {
    const poor = rawOf({}, { live: { ...rawOf().steps.live, withoutStars: 3 } });
    assert.match(summaryOf([poor, poor, poor]), /not decided \| .*3 pictures without stars/);
    assert.doesNotMatch(summaryOf([{ ...poor, look: 'usual' }, { ...poor, look: 'usual' }, { ...poor, look: 'usual' }]), /without stars/);
});

test('the look is a part of the key, and the page has to have the look that was asked for', () => {
    assert.equal(live.liveKey('M', '1920x1080', 1.5, 'paced', 'theatre', 'follow'), KEY);
    assert.notEqual(live.liveKey('M', '1920x1080', 1.5, 'paced', 'usual', 'follow'), KEY);
    const problem = (look, more) => live.pictureProblem(look, { isMarked: look === 'theatre', canvas: look === 'theatre' ? { width: 1920, height: 1080 } : { width: 1560, height: 1078 }, stage: { width: 1560, height: 1078 }, panel: { width: 352 }, ...more }, 1920, 1080);
    assert.equal(problem('theatre'), null); assert.equal(problem('usual'), null);
    assert.match(problem('theatre', { isMarked: false }), /look/); assert.match(problem('usual', { isMarked: true }), /look/);
    assert.match(problem('theatre', { canvas: { width: 1560, height: 1078 } }), /canvas/); assert.match(problem('usual', { canvas: { width: 1920, height: 1080 } }), /canvas/);
    assert.match(problem('theatre', { panel: { width: 0 } }), /panel/);
});

test('a scroll that moved nothing and a cursor that was not on the panel are no measurement', () => {
    const good = { scrolled: 1200, used: 9, moved: 200, isUsed: false };
    assert.equal(live.restProblem('panel scroll', good), null); assert.equal(live.restProblem('panel cursor', { ...good, scrolled: 0, used: 0 }), null);
    assert.match(live.restProblem('panel scroll', { ...good, scrolled: 0 }), /did not scroll/);
    assert.match(live.restProblem('panel scroll', { ...good, used: 0 }), /in use/);
    assert.match(live.restProblem('panel cursor', { ...good, moved: 0 }), /cursor/);
    for (const name of ['panel scroll', 'panel cursor']) assert.match(live.restProblem(name, { ...good, isUsed: true }), /still/);
});

test('every row of the table has all columns, also that of a failed run and one from before the looks', () => {
    const { look, ...before } = rawOf(), text = summaryOf([rawOf(), { ...before, steps: { live: before.steps.live, idle: still } }, { cell: 'follow', failed: 'no page' }]);
    const tables = text.split('\n\n').filter(t => t.startsWith('| ')).map(t => t.split('\n').map(row => row.slice(2, -2).split(' | ')));
    assert.equal(tables[1].length, 5);
    for (const table of tables) assert.ok(table.every(row => row.length === table[0].length));
});
