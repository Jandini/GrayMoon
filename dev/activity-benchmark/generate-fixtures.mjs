// Fixture generator for the Branch Activity renderer benchmark (ba-t06).
// Fixed seed: the same command always writes the same bytes. The files have the payload format of design.md, section 3.
// Usage: node generate-fixtures.mjs --out <folder> [--sizes S,M,L]
import { createHash } from 'node:crypto';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

export const SIZES = {
    S: { repositories: 5, commits: 50, files: 500, bigCommit: 0 },
    M: { repositories: 30, commits: 500, files: 10000, bigCommit: 0 },
    L: { repositories: 200, commits: 2000, files: 50000, bigCommit: 8000 }
};
export const SEED = 20261225;
export const SEARCH_TOKEN = 'beacon';
export const SEARCH_MATCHES = 200;
export const KIND = { added: 1, modified: 2, deleted: 3, renamed: 4, copied: 5, typeChanged: 6 };
export const NET = { none: 0, added: 1, modified: 2, deleted: 3, touchedUnchanged: 4, transient: 5 };

const MAX_CHUNK_STEPS = 512;
const MAX_CHUNK_BYTES = 1024 * 1024;
const MAX_PATH_PAGE_BYTES = 1024 * 1024;
const MAX_DIRECTORY_DEPTH = 8; // a file path has 2 to 9 segments
const WORDS = ['Core', 'Api', 'Model', 'Store', 'Queue', 'Render', 'Sync', 'Token', 'Worker', 'Cache', 'Graph', 'Index',
    'Page', 'Panel', 'Reader', 'Writer', 'Parser', 'Client', 'Server', 'Policy', 'Event', 'State', 'View', 'Host', 'Build'];
const EXTENSIONS = ['.cs', '.cs', '.cs', '.razor', '.js', '.css', '.json', '.md'];
const AUTHORS = ['Author One', 'Author Two', 'Author Three', 'Author Four', 'Author Five', 'Author Six'];

export function random(seed) {
    let a = seed >>> 0;
    return function () {
        a = (a + 0x6D2B79F5) >>> 0;
        let t = a;
        t = Math.imul(t ^ (t >>> 15), t | 1);
        t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}

function zipfPicker(count, exponent, rnd) {
    const sums = new Float64Array(count);
    let total = 0;
    for (let i = 0; i < count; i++) { total += 1 / Math.pow(i + 1, exponent); sums[i] = total; }
    return function () {
        const target = rnd() * total;
        let low = 0, high = count - 1;
        while (low < high) { const mid = (low + high) >> 1; if (sums[mid] < target) low = mid + 1; else high = mid; }
        return low;
    };
}

function shuffle(items, rnd) {
    for (let i = items.length - 1; i > 0; i--) {
        const j = Math.floor(rnd() * (i + 1));
        const t = items[i]; items[i] = items[j]; items[j] = t;
    }
    return items;
}

/** Splits total over count entries with Zipf weights and a minimum per entry. */
function zipfShares(total, count, minimum, first) {
    const weights = [];
    let sum = 0;
    for (let i = 0; i < count; i++) { weights.push(1 / (i + 1)); sum += weights[i]; }
    const shares = weights.map(w => Math.max(minimum, Math.floor(w / sum * total)));
    if (first > shares[0]) shares[0] = first;
    let difference = total - shares.reduce((a, b) => a + b, 0);
    for (let i = first ? 1 : 0; difference !== 0; i = i + 1 < count ? i + 1 : (first ? 1 : 0)) {
        if (difference > 0) { shares[i]++; difference--; }
        else if (shares[i] > minimum) { shares[i]--; difference++; }
    }
    return shares;
}

function buildTree(fileCount, rnd) {
    const parent = [], name = [], files = [];
    const directories = [];
    const directoryTarget = Math.max(2, Math.round(fileCount / 7));
    for (let i = 0; i < directoryTarget; i++) {
        let from = -1;
        if (i > 0 && rnd() > 0.06) {
            // Half of the time continue near the newest folder: that gives deep branches as well as wide ones.
            const pick = rnd() < 0.5 ? directories.length - 1 - Math.floor(rnd() * Math.min(4, directories.length)) : Math.floor(rnd() * directories.length);
            const candidate = directories[pick];
            if (candidate.depth < MAX_DIRECTORY_DEPTH && candidate.children < 9) { from = candidate.row; candidate.children++; directories.push({ row: parent.length, depth: candidate.depth + 1, children: 0 }); }
        }
        if (from < 0) directories.push({ row: parent.length, depth: 1, children: 0 });
        parent.push(from);
        name.push(WORDS[Math.floor(rnd() * WORDS.length)] + (i % 97));
    }
    const pickDirectory = zipfPicker(directories.length, 0.55, rnd);
    const order = shuffle(directories.map((_, i) => i), rnd);
    for (let i = 0; i < fileCount; i++) {
        files.push(parent.length);
        parent.push(directories[order[pickDirectory()]].row);
        name.push(WORDS[Math.floor(rnd() * WORDS.length)] + WORDS[Math.floor(rnd() * WORDS.length)] + i + EXTENSIONS[Math.floor(rnd() * EXTENSIONS.length)]);
    }
    return { parent, name, files };
}

const sha = (...parts) => createHash('sha1').update(parts.join('|')).digest('hex');

/** The net state of a path against the anchor, from the presence and the blob, as the App's builder computes it. */
function net(file) {
    if (file.atAnchor) return !file.present ? NET.deleted : file.blob === 0 ? NET.touchedUnchanged : NET.modified;
    return file.present ? NET.added : NET.transient;
}

function emptyColumns() {
    return {
        steps: { repoIndex: [], spineIndex: [], sha: [], time: [], authorIndex: [], flags: [], groupId: [], subject: [] },
        events: { stepIndex: [], pathIndex: [], kind: [], fromPathIndex: [], netAfter: [] }
    };
}

function pushStep(columns, step, stepIndex) {
    const s = columns.steps;
    s.repoIndex.push(step.repo); s.spineIndex.push(step.spine); s.sha.push(step.sha); s.time.push(step.time);
    s.authorIndex.push(step.author); s.flags.push(step.flags); s.groupId.push(step.group); s.subject.push(step.subject);
    pushEvents(columns, step.events, stepIndex);
}

function pushEvents(columns, events, stepIndex) {
    const e = columns.events;
    for (const event of events) {
        e.stepIndex.push(stepIndex); e.pathIndex.push(event.path); e.kind.push(event.kind);
        e.fromPathIndex.push(event.from); e.netAfter.push(event.net);
    }
}

export function buildFixture(sizeName) {
    const size = SIZES[sizeName];
    const rnd = random(SEED + sizeName.charCodeAt(0));
    const shares = zipfShares(size.files, size.repositories, 3, size.bigCommit ? size.bigCommit + 400 : 0);
    const placeOf = shuffle(shares.map((_, i) => i), rnd); // rank -> repository index, so that the biggest is not always first
    const repositories = new Array(size.repositories);
    shares.forEach((count, rank) => {
        const index = placeOf[rank];
        const tree = buildTree(count, rnd);
        repositories[index] = {
            index, rank, tree, spine: 0, side: 0, level: 0, dependsOn: [],
            files: tree.files.map(row => ({ row, first: true, atAnchor: false, present: false, blob: 0, version: 0 })),
            queue: tree.files.map((_, i) => i).sort((a, b) => tree.parent[tree.files[a]] - tree.parent[tree.files[b]] || a - b),
            touched: []
        };
    });
    repositories.forEach(r => { r.level = Math.min(5, Math.floor(Math.pow(rnd(), 1.4) * 6)); });
    repositories.forEach(r => {
        const lower = repositories.filter(o => o.level < r.level);
        const wanted = lower.length ? 1 + Math.floor(rnd() * Math.min(4, lower.length)) : 0;
        r.dependsOn = shuffle(lower.slice(), rnd).slice(0, wanted).map(o => o.index + 1).sort((a, b) => a - b);
    });

    // Exactly SEARCH_MATCHES file names contain the search token.
    const all = [];
    repositories.forEach(r => r.tree.files.forEach(row => all.push([r, row])));
    shuffle(all, rnd).slice(0, SEARCH_MATCHES).forEach(([r, row]) => { r.tree.name[row] = SEARCH_TOKEN + '-' + r.tree.name[row]; });

    // Which repository each commit belongs to: one each, the rest by the same skew, in runs of one repository.
    const sequence = placeOf.slice();
    const pickRank = zipfPicker(size.repositories, 1, rnd);
    while (sequence.length < size.commits) sequence.push(placeOf[pickRank()]);
    shuffle(sequence, rnd);
    for (let i = 1; i < sequence.length; i++) {
        if (rnd() < 0.45) {
            const next = sequence.indexOf(sequence[i - 1], i);
            if (next > i) { const t = sequence[i]; sequence[i] = sequence[next]; sequence[next] = t; }
        }
    }
    const biggest = placeOf[0];
    let bigStep = -1;
    if (size.bigCommit) {
        bigStep = sequence.indexOf(biggest, Math.floor(size.commits * 0.6));
        if (bigStep < 0) bigStep = sequence.lastIndexOf(biggest);
    }
    const remaining = new Array(size.repositories).fill(0);
    sequence.forEach(r => remaining[r]++);

    let time = Date.UTC(2026, 8, 1, 8, 0, 0) / 1000;
    let group = 0;
    let previous = null;
    const steps = [];

    function touchFirst(repository, fileIndex) {
        const file = repository.files[fileIndex];
        const roll = rnd();
        file.first = false;
        repository.touched.push(fileIndex);
        if (roll < 0.45) { file.present = true; file.blob = ++file.version; return { path: file.row, kind: KIND.added, from: -1, net: net(file) }; }
        if (roll < 0.5 && repository.touched.length > 4) {
            const source = repository.files[repository.touched[Math.floor(rnd() * (repository.touched.length - 1))]];
            if (source.present) {
                const copy = roll < 0.465;
                file.present = true; file.blob = ++file.version;
                if (!copy) source.present = false;
                return { path: file.row, kind: copy ? KIND.copied : KIND.renamed, from: source.row, net: net(file) };
            }
        }
        file.atAnchor = true;
        if (roll > 0.95) { file.present = false; return { path: file.row, kind: KIND.deleted, from: -1, net: net(file) }; }
        file.present = true; file.blob = ++file.version;
        return { path: file.row, kind: roll > 0.945 ? KIND.typeChanged : KIND.modified, from: -1, net: net(file) };
    }

    function touchAgain(repository, fileIndex) {
        const file = repository.files[fileIndex];
        if (!file.present) { file.present = true; file.blob = ++file.version; return { path: file.row, kind: KIND.added, from: -1, net: net(file) }; }
        if (rnd() < 0.08) { file.present = false; return { path: file.row, kind: KIND.deleted, from: -1, net: net(file) }; }
        file.blob = file.atAnchor && rnd() < 0.1 ? 0 : ++file.version;
        return { path: file.row, kind: KIND.modified, from: -1, net: net(file) };
    }

    function commit(repository, stepIndex, forced) {
        const left = remaining[repository.index]--;
        const isBig = stepIndex === bigStep;
        const reserved = bigStep >= 0 && repository.index === biggest && stepIndex < bigStep ? size.bigCommit : 0;
        const waiting = repository.queue.length - reserved;
        let take = isBig ? size.bigCommit
            : left <= 1 ? waiting
                : Math.min(waiting, Math.max(1, Math.round(waiting / left * Math.pow(rnd(), 1.5) * 2.5)));
        if (forced) take = 0;
        const events = [];
        const used = new Set();
        for (const fileIndex of repository.queue.splice(0, take)) { used.add(fileIndex); events.push(touchFirst(repository, fileIndex)); }
        if (repository.touched.length > 0 && !isBig) {
            const again = events.length === 0 ? 1 + Math.floor(rnd() * 6) : Math.floor(rnd() * 6);
            const pick = zipfPicker(repository.touched.length, 1.1, rnd);
            for (let i = 0; i < again; i++) {
                const fileIndex = repository.touched[pick()];
                if (used.has(fileIndex)) continue;
                used.add(fileIndex);
                events.push(touchAgain(repository, fileIndex));
            }
        }
        const author = previous && previous.repo === repository.index && rnd() < 0.8 ? previous.author : Math.floor(rnd() * AUTHORS.length);
        const gap = rnd() < 0.7 ? 30 + Math.floor(rnd() * 500) : 700 + Math.floor(rnd() * 20000);
        time += gap;
        if (!(previous && previous.repo === repository.index && previous.author === author && gap < 600)) group++;
        const isMerge = rnd() < 0.06;
        if (isMerge) repository.side += 1 + Math.floor(rnd() * 4);
        const step = {
            repo: repository.index, spine: ++repository.spine, sha: sha(sizeName, repository.index, repository.spine), time, author,
            flags: isMerge ? 1 : 0, group, subject: 'Change ' + WORDS[Math.floor(rnd() * WORDS.length)].toLowerCase() + ' ' + stepIndex, events
        };
        previous = step;
        return step;
    }

    sequence.forEach((repo, i) => steps.push(commit(repositories[repo], i, false)));

    const generation = sha(sizeName, SEED, 'generation').slice(0, 16);
    const chunks = [];
    let columns = null, bytes = 0, stepsInChunk = 0;
    const open = () => { columns = { schemaVersion: 1, projectionGeneration: generation, chunk: chunks.length, ...emptyColumns() }; chunks.push(columns); bytes = 200; stepsInChunk = 0; };
    open();
    steps.forEach((step, index) => {
        if (stepsInChunk >= MAX_CHUNK_STEPS || (stepsInChunk > 0 && bytes + 150 + step.events.length * 28 > MAX_CHUNK_BYTES)) open();
        pushStep(columns, { ...step, events: [] }, index);
        stepsInChunk++; bytes += 150;
        for (let at = 0; at < step.events.length;) {
            const room = Math.floor((MAX_CHUNK_BYTES - bytes) / 28);
            if (room <= 0) { open(); continue; }
            const part = step.events.slice(at, at + room);
            pushEvents(columns, part, index);
            bytes += part.length * 28; at += part.length;
        }
    });

    // The second largest repository is the rewritten one: its last quarter becomes one squashed commit with new SHAs.
    const rewrittenIndex = placeOf[1];
    const own = steps.filter(s => s.repo === rewrittenIndex);
    const keep = Math.max(1, Math.floor(own.length * 0.75));
    const rewritten = { schemaVersion: 1, projectionGeneration: generation + '-r', repoIndex: rewrittenIndex, ...emptyColumns() };
    own.slice(0, keep).forEach((s, i) => pushStep(rewritten, { ...s, sha: sha(s.sha, 'rewritten') }, i));
    if (own.length > keep) {
        const last = new Map();
        own.slice(keep).forEach(s => s.events.forEach(e => last.set(e.path, e)));
        const tail = own[own.length - 1];
        pushStep(rewritten, { ...tail, spine: keep + 1, sha: sha(tail.sha, 'squashed'), subject: 'Squashed', events: [...last.values()] }, keep);
    }

    const stepsBefore = steps.length;
    const manifestRepositories = repositories.map(r => ({
        id: r.index + 1, name: WORDS[r.index % WORDS.length] + '.' + WORDS[(r.index * 7 + 3) % WORDS.length] + (r.index >= WORDS.length ? r.index : ''),
        isReference: false, coverage: 'Complete', policy: 'FeatureOrigin', reason: null, state: 'Ready', branch: 'feature/benchmark',
        tipShort: sha(sizeName, r.index, r.spine).slice(0, 7), spineCount: r.spine, sideCount: r.side, level: r.level, dependsOn: r.dependsOn
    }));

    // Twenty more commits, each with one or two new files in existing folders, never in the rewritten repository.
    const append = { schemaVersion: 1, projectionGeneration: generation + '-a', paths: [], ...emptyColumns() };
    const pickAppend = zipfPicker(size.repositories, 1, rnd);
    for (let i = 0; i < 20; i++) {
        let repo = placeOf[pickAppend()];
        if (repo === rewrittenIndex) repo = biggest;
        const repository = repositories[repo];
        const step = commit(repository, stepsBefore + i, true);
        const added = { repoIndex: repo, parentIndex: [], name: [] };
        for (let n = 0; n <= Math.floor(rnd() * 2); n++) {
            const row = repository.tree.parent.length;
            const near = repository.tree.parent[repository.tree.files[Math.floor(rnd() * repository.tree.files.length)]];
            repository.tree.parent.push(near); repository.tree.name.push('Appended' + i + '-' + n + '.cs');
            added.parentIndex.push(near); added.name.push('Appended' + i + '-' + n + '.cs');
            step.events.push({ path: row, kind: KIND.added, from: -1, net: NET.added });
        }
        append.paths.push(added);
        pushStep(append, step, stepsBefore + i);
    }
    const appendedRows = new Array(size.repositories).fill(0);
    append.paths.forEach(p => { appendedRows[p.repoIndex] += p.name.length; });

    const pathTables = repositories.map(r => {
        const count = r.tree.parent.length - appendedRows[r.index];
        const pages = [];
        let at = 0;
        while (at < count) {
            const start = at;
            let size1 = 0;
            while (at < count && size1 < MAX_PATH_PAGE_BYTES) { size1 += r.tree.name[at].length + 10; at++; }
            pages.push({ parent: r.tree.parent.slice(start, at), name: r.tree.name.slice(start, at), start });
        }
        return pages.map((p, i) => ({ schemaVersion: 1, projectionGeneration: generation, repositoryId: r.index + 1, page: i, pageCount: pages.length, firstRow: p.start, parentIndex: p.parent, name: p.name }));
    });

    const manifest = {
        schemaVersion: 1, workspaceId: 1, contextId: 1, projectionGeneration: generation,
        repositories: manifestRepositories.map((r, i) => ({ ...r, pathPageCount: pathTables[i].length })),
        authors: AUTHORS, stepCount: steps.length, chunkCount: chunks.length,
        limits: { chunkSteps: MAX_CHUNK_STEPS, chunkBytes: MAX_CHUNK_BYTES, pathPageBytes: MAX_PATH_PAGE_BYTES },
        benchmark: { fixture: sizeName, seed: SEED, bigStep, searchToken: SEARCH_TOKEN, files: size.files }
    };
    return { manifest, pathTables, chunks, append, reconcile: rewritten, repositories, steps };
}

export function writeFixture(sizeName, outFolder) {
    const fixture = buildFixture(sizeName);
    const folder = join(outFolder, sizeName);
    const hash = createHash('sha256');
    const bytes = { manifest: 0, paths: 0, chunks: 0, append: 0, reconcile: 0 };
    let requests = 0;
    function write(group, relative, value) {
        const text = JSON.stringify(value);
        const file = join(folder, relative);
        mkdirSync(dirname(file), { recursive: true });
        writeFileSync(file, text);
        hash.update(relative).update(text);
        bytes[group] += Buffer.byteLength(text);
        requests++;
    }
    write('manifest', 'manifest.json', fixture.manifest);
    fixture.pathTables.forEach((pages, repo) => pages.forEach((page, i) => write('paths', `paths/${repo + 1}/${i}.json`, page)));
    fixture.chunks.forEach((chunk, i) => write('chunks', `chunks/${fixture.manifest.projectionGeneration}/${i}.json`, chunk));
    write('append', 'append.json', fixture.append);
    write('reconcile', 'reconcile.json', fixture.reconcile);
    const eventCount = fixture.steps.reduce((sum, s) => sum + s.events.length, 0);
    const info = {
        fixture: sizeName, seed: SEED, sha256: hash.digest('hex'), repositories: fixture.manifest.repositories.length,
        commits: fixture.steps.length, files: fixture.manifest.benchmark.files,
        folders: fixture.repositories.reduce((sum, r) => sum + r.tree.parent.length - r.tree.files.length, 0) - fixture.append.paths.reduce((sum, p) => sum + p.name.length, 0),
        events: eventCount, largestCommit: Math.max(...fixture.steps.map(s => s.events.length)), requests, bytes
    };
    writeFileSync(join(folder, 'info.json'), JSON.stringify(info, null, 2));
    return info;
}

if (process.argv[1] && fileURLToPath(import.meta.url).toLowerCase() === process.argv[1].toLowerCase()) {
    const option = (name, fallback) => { const i = process.argv.indexOf('--' + name); return i < 0 ? fallback : process.argv[i + 1]; };
    const out = option('out');
    if (!out) { console.error('Usage: node generate-fixtures.mjs --out <folder> [--sizes S,M,L]'); process.exit(2); }
    for (const name of option('sizes', 'S,M,L').split(',')) console.log(JSON.stringify(writeFixture(name, out)));
}
