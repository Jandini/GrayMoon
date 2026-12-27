// The rules of live.mjs that need no browser: node --test live.test.mjs
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { BASE, HEAP_FILES, liveFixture } from './lib/live-fixture.mjs';
import { gatesOf, summarizeLive, waits } from './lib/live-summary.mjs';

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
    assert.deepEqual(gatesOf(good), { frameTime: true, idle: true, heap: true });
    assert.equal(good.heap.perThousandNames, 0.2);
    assert.equal(good.heap.afterNewData, 9);
    assert.deepEqual(gatesOf(summarizeLive(raw(30, [10, 10.6], [3]))), { frameTime: false, idle: false, heap: false });
});
