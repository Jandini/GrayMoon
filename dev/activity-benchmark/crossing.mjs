// Does the dot of a file become a ring with its letter as it should? node crossing.mjs [--scale 1.5] [--software] [--picture <file.png>]
// Without a window. Looks at the pixels of the renderer of the App, not at the text of its shader. --software: without the graphics card.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { startBrowser } from './lib/browser.mjs';
import { startServer } from './lib/server.mjs';

const option = (name, fallback) => { const i = process.argv.indexOf('--' + name); return i < 0 ? fallback : process.argv[i + 1]; };
const here = dirname(fileURLToPath(import.meta.url)), folder = mkdtempSync(join(tmpdir(), 'activity-crossing-')), wrong = [];
const server = await startServer({ '/page/': join(here, 'page'), '/www/': join(here, '../../src/GrayMoon.App/wwwroot') });
let edge = null;
try {
    edge = await startBrowser({
        executable: 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', profile: join(folder, 'profile'), startUrl: `http://127.0.0.1:${server.port}/page/crossing.html`,
        scale: Number(option('scale', 1.5)), width: 1300, height: 900, headless: true, software: process.argv.includes('--software')
    });
    // The page can still be on its way.
    await edge.page.evaluate("new Promise(resolve => document.readyState === 'complete' ? resolve() : addEventListener('load', resolve))");
    const { from, rows, error, picture } = await edge.page.evaluate('run()'), of = (name, radius) => rows.find(r => r.name === name && r.radius === radius);
    if (error) wrong.push('WebGL error ' + error);
    for (const name of new Set(rows.map(r => r.name))) {
        const [dot, last, half, letter, large] = [-3, -1, -0.5, 0, 3].map(d => of(name, from + d)), isNew = name.startsWith('new '), say = (text, ...at) => wrong.push(`${name}: ${text} (${JSON.stringify(at)})`);
        // A deleted file is hollow at every size: it has no filled dot.
        if (name !== 'D') {
            if (dot.inside > 20 || last.inside > 20) say('the dot is not filled up to the size of the letter', dot, last);
            if (!(half.inside > last.inside + 10 && half.inside < letter.inside - 10)) say('half way it is not between the dot and the ring', last, half, letter);
        }
        if (letter.inside < 60 || large.inside < 60) say('the ring is not hollow', letter, large);
        if (!(large.ink > 0.1 && large.ink < 0.9)) say('there is no letter', large);
        if (dot.gaps > 0 || last.gaps > 0) say('the edge of the dot has gaps', dot, last);
        if (isNew ? !(large.gaps > 0.2 && large.gaps < 0.5) : large.gaps > 0) say(isNew ? 'the ring is not dashed' : 'the ring has gaps', large);
    }
    if (option('picture', null)) writeFileSync(option('picture', null), Buffer.from(picture.split(',')[1], 'base64'));
    console.log(wrong.length ? wrong.join('\n') : `Right at pixel ratio ${option('scale', 1.5)}: ${rows.length} marks.`);
    process.exitCode = wrong.length ? 1 : 0;
} finally {
    if (edge) await edge.stop();
    server.close();
    try { rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 250 }); } catch (e) { console.warn('This folder was left: ' + folder + ' (' + e.code + ')'); }
}
