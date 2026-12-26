// A fixture with files that are not committed, served in the form of the App (BranchActivityEndpoints.cs). The same numbers always give the same lists.
import { buildFixture, random } from '../generate-fixtures.mjs';
import { payload } from './payload.mjs';

export const BASE = '/api/workspaces/1/contexts/1/activity/', LIVE = 10, HEAP_FILES = 1500;
const STAMP = 638_000_000_000_000_000n;

/** The answers to the requests of activity-host.js, and `targets`: the repositories whose lists change. */
export function liveFixture(size) {
    const fixture = buildFixture(size), { manifest, pages, chunks } = payload(fixture);
    manifest.repositories.forEach((r, i) => { r.tipSha = fixture.steps.findLast(s => s.repo === i)?.sha ?? null; });
    const pathOf = (tree, row) => tree.parent[row] < 0 ? tree.name[row] : pathOf(tree, tree.parent[row]) + '/' + tree.name[row];
    // The ten with the most files, as they are the dense places of the map.
    const targets = fixture.repositories.map((r, i) => ({ id: i + 1, tree: r.tree, touched: r.touched.filter(f => f < r.tree.files.length) })).sort((a, b) => b.tree.files.length - a.tree.files.length || a.id - b.id).slice(0, LIVE);
    const each = Math.floor(HEAP_FILES / targets.length); // of the many new files
    const entry = (path, kind, stamp) => ({ path, oldPath: null, kind, isStaged: false, isChanged: true, isConflicted: false, stamp: `${STAMP + BigInt(stamp)}-100` });

    /** One to three files, a new list each time: mostly files with a history, one in five is a file that no commit has. */
    function save(target, number) {
        const rnd = random(target.id * 100003 + number), files = new Map();
        for (let i = Math.floor(rnd() * 3); i >= 0; i--) {
            const row = target.touched.length ? target.tree.files[target.touched[Math.floor(rnd() * target.touched.length)]] : target.tree.files[0], path = pathOf(target.tree, row);
            const isNew = rnd() < 0.2, at = isNew ? path.slice(0, path.lastIndexOf('/') + 1) + `Pending${number}${i}.cs` : path;
            files.set(at, entry(at, isNew ? 'A' : 'M', number * 10 + i));
        }
        return [...files.values()];
    }

    /** Many new files at once. `names`: the same number gives the same names. */
    function many(target, names) {
        const folders = [...new Set(target.tree.files.map(row => target.tree.parent[row]))].map(row => pathOf(target.tree, row));
        return Array.from({ length: each }, (_, i) => entry(`${folders[i % Math.min(folders.length, 10)]}/Many${names}x${i}.cs`, 'A', i));
    }

    /** `state`: what the page says with its request, "save-<number>", "many-<names>" or "none". */
    function listOf(target, state) {
        const [way, number] = state.split('-');
        return way === 'save' ? save(target, Number(number)) : way === 'many' ? many(target, number) : [];
    }

    return {
        manifest, each, targets: targets.map(t => t.id),
        /** The number of entries of the first lists, so that the page knows what the status has to say: [number][target]. */
        counts: length => Array.from({ length }, (_, n) => targets.map(t => save(t, n).length)),
        answer(url) {
            if (!url.pathname.startsWith(BASE)) return undefined;
            const [what, first, second] = url.pathname.slice(BASE.length).split('/');
            // The same history under another name: "again" is a number that the page adds.
            const own = manifest.projectionGeneration, as = generation => value => value && { ...value, projectionGeneration: generation };
            if (what === 'manifest') return as(`${own}-${url.searchParams.get('again')}`)(manifest);
            if (what === 'paths' && first.startsWith(own)) return as(first)(pages[second]);
            if (what === 'chunks' && first.startsWith(own)) return as(first)(chunks[second]);
            const target = what === 'pending' && targets.find(t => t.id === Number(first)), state = url.searchParams.get('state');
            if (!target || !state) return undefined;
            const entries = listOf(target, state);
            return { contextId: 1, repositoryId: target.id, state: 'Known', version: url.searchParams.get('version'), headSha: manifest.repositories[target.id - 1].tipSha, count: entries.length, entries };
        }
    };
}
