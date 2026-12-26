// What does it cost that names wait before they come back (activity-scene.js, AWAY_MS)? node names-cost.mjs [--fixture L] [--rounds 5]
// The modules of the App in Node, without a browser and without a graphics card, with a test clock of 60 frames a second. Each way runs with the scene as it is
// and with the same file without the waiting. The number of builds is the same on every machine; the times count only on a quiet one.
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';
import { buildFixture } from './generate-fixtures.mjs';
import { machineLoad } from './lib/state.mjs';
import { percentile } from './lib/summary.mjs';

const option = (name, fallback) => { const i = process.argv.indexOf('--' + name); return i < 0 ? fallback : process.argv[i + 1]; };
const HERE = dirname(fileURLToPath(import.meta.url)), SCRIPTS = join(HERE, '../../src/GrayMoon.App/wwwroot/js/activity');
const fixture = payload(buildFixture(option('fixture', 'L'))), rounds = Number(option('rounds', 5)), FRAME = 1000 / 60, WIDTH = 1920, HEIGHT = 1080;
const read = name => readFileSync(join(SCRIPTS, `activity-${name}.js`), 'utf8');

/** The fixture has the first form of the payload; the App reads all repositories from common path pages and has the number of events beside each step. */
function payload({ manifest, pathTables, chunks, steps }) {
    const common = { schemaVersion: 1, projectionGeneration: manifest.projectionGeneration }, authors = manifest.authors;
    const pages = pathTables.flatMap((own, repoIndex) => own.map(({ firstRow, parentIndex, name }) => ({ repoIndex, firstRow, parentIndex, name }))).map((section, page) => ({ ...common, page, sections: [section] }));
    let firstStep = 0, firstEvent = 0;
    const converted = chunks.map((chunk, i) => {
        const count = chunk.steps.sha.length, own = steps.slice(firstStep, firstStep + count);
        const result = { ...common, chunk: i, firstStep, firstEvent, firstAuthor: i ? authors.length : 0, authors: i ? [] : authors, events: chunk.events,
            steps: { ...chunk.steps, committedAt: chunk.steps.time, eventCount: own.map(s => s.events.length), sideCount: own.map(() => 0) } };
        firstStep += count; firstEvent += chunk.events.kind.length;
        return result;
    });
    const repositories = manifest.repositories.map((r, i) => ({ ...r, pathCount: pathTables[i].reduce((sum, page) => sum + page.name.length, 0) }));
    return { manifest: { ...manifest, repositories, eventCount: firstEvent, pathPageCount: pages.length }, pages, chunks: converted };
}

function without(source) {
    // Nothing waits, and nothing is built because a wait is over.
    for (const [from, to] of [['AWAY_MS = 600', 'AWAY_MS = 0'], ['now >= scene.returns || ', ''], ['scene.returns < Infinity || ', '']]) {
        if (source.split(from).length !== 2) throw new Error('activity-scene.js has changed: ' + from);
        source = source.replace(from, to);
    }
    return source;
}

function load(scene) {
    const context = vm.createContext({ console });
    vm.runInContext('var window = globalThis;', context);
    for (const source of [read('model'), read('layout'), scene]) vm.runInContext(source, context);
    const { model: M, layout: L, scene: S } = context.grayMoonActivity, model = M.create(fixture.manifest);
    fixture.pages.forEach(page => M.addPathPage(model, page));
    fixture.chunks.forEach(chunk => M.addChunk(model, chunk));
    return { M, L, S, model, layout: L.create(model, null) };
}

/** A way through the map: calls frame(zoom against the overview, position or null) for each frame. */
const WAYS = {
    'zoom in and out, 8 s': frame => { for (let i = 0; i < 480; i++) frame(Math.pow(24, i < 240 ? i / 240 : 2 - i / 240), null); },
    'replay at the overview, 60 steps a second': (frame, steps) => { for (let i = 1; i <= Math.min(steps, 1200); i++) frame(1, i); },
    'replay while the view zooms': (frame, steps) => { for (let i = 1; i <= Math.min(steps, 1200); i++) frame(Math.pow(12, (1 - Math.cos(i / 60)) / 2), i); }
};

function run({ M, L, S, model, layout }, way) {
    M.seek(model, model.stepCount);
    const box = L.boundsOf(layout), x = (box.left + box.right) / 2, y = (box.top + box.bottom) / 2, overview = Math.min((WIDTH - 80) / (box.right - box.left), (HEIGHT - 80) / (box.bottom - box.top));
    const scene = S.create(model, layout), times = [];
    let now = 0, builds = 0, frames = 0, last = overview;
    S.resize(scene, WIDTH, HEIGHT);
    function update(k) {
        const from = performance.now();
        if (S.update(scene, { k, x: WIDTH / 2 - x * k, y: HEIGHT / 2 - y * k }, now)) builds++;
        times.push(performance.now() - from);
        now += FRAME; frames++;
    }
    WAYS[way]((zoom, position) => {
        if (position !== null) { M.seek(model, position); S.set(scene, { step: position - 1 }); S.pulse(scene, position - 1, now); }
        update(last = overview * zoom);
    }, model.stepCount);
    const moving = { frames, builds };
    while (S.isAnimating(scene, now) && frames < moving.frames + 600) update(last);
    return { ...moving, buildsAtRest: builds - moving.builds, restMs: Math.round(now - moving.frames * FRAME), times: times.slice(0, moving.frames) };
}

const sides = { 'as it is': load(read('scene')), 'without waiting': load(without(read('scene'))) }, before = await machineLoad(1000), rows = [];
for (const way of Object.keys(WAYS)) {
    const all = Object.fromEntries(Object.keys(sides).map(side => [side, []]));
    for (let round = 0; round <= rounds; round++) for (const side of round % 2 ? Object.keys(sides) : Object.keys(sides).reverse()) {
        const result = run(sides[side], way);
        if (round || !rounds) all[side].push(result); // the first round warms up
    }
    for (const [side, results] of Object.entries(all)) {
        const middle = p => percentile(results.map(r => percentile(r.times, p)), 50).toFixed(2);
        rows.push({ way, side, frames: results[0].frames, builds: results[0].builds, 'builds at rest': results[0].buildsAtRest, 'within ms': results[0].restMs, 'p95 ms': middle(95), 'longest ms': middle(100) });
    }
}
console.table(rows);
console.log(`Processor in use before ${Math.round(before * 100)}%, after ${Math.round(await machineLoad(1000) * 100)}%. Above 10% the times say nothing. They are the median of ${rounds} rounds.`);
