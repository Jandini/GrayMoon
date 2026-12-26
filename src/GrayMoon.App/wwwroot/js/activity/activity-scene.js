// Branch Activity: what is drawn. Chooses the level of detail for the zoom, leaves out what is not in view, places labels where they cover
// nothing, and finds what is under a point. Pure: no DOM, no clock, and no colors. Its result, the DrawList, is all a renderer sees.
//
// DrawList (world coordinates unless noted; every column has `count` valid entries):
//   version      changes when nodes, edges, curves, rings or labels changed; a renderer may keep its buffers while it is the same
//   buildScale   the zoom the list was built for
//   nodes        count, id, x, y, r, style (NODE_STYLES), heat (0-4), alpha, node (number in the model), sign (SIGNS: how a file came to be what it
//                is; it has to be visible without color, as a letter does it, and 0 means the letter of the style). The order is the paint order.
//                The first `under` nodes (areas) are painted below the edges, the others above them.
//   edges        count, id, from, to, x1, y1, x2, y2, style (EDGE_STYLES), alpha. Straight lines: what is in what.
//   curves       count, id, from, to, x1, y1, cx, cy, x2, y2, style (EDGE_STYLES), alpha. Quadratic curves with an arrow head: dependencies, with the
//                tip at the end, and where a renamed or copied file came from, with the tip 14 units before it.
//   rings        count, id, x, y, r, style (RING_STYLES), alpha.
//   edits        count, node, x, y, r, kind (EDIT_KINDS), isUnknown. Something at this mark is not committed: a light dot at its upper right, cut out of it (`dotOf` says
//                where, by the size of the mark on the screen). `kind` is its letter, 0 for a mark that stands for more than one file. `isUnknown`: nobody
//                knows whether it is so now. It never steps back, and what it is at does not either. x, y and r are those of the mark.
//   labels       count, id, x, y, offset (screen pixels below the anchor, can be negative), text, style (LABEL_STYLES), align (0: centered at the anchor,
//                1: it begins BESIDE_PX right of it, -1: it ends that much left of it). Text has a fixed size on the screen and is untrusted: draw it,
//                never put it into markup.
//   isNew        of nodes: a file that no commit has and that is added or untracked; its ring is dashed. One that is changed for the first time is not new.
//   level, was   of nodes, edges, curves and labels: how far the mark steps back, now and before the last change (0: not at all, 1: another file of a repository of
//                the shown commit, 2: another repository; `was` can lie between them). `fade` of the list goes from 0 to 1 while `was` becomes `level`, without
//                another version. How weak a level is, the renderer knows.
//   unnamed      the numbers of the repositories that are on the screen without a name, because there is no room for it: a page can list them.
//   pulses       count, x, y, r, style (PULSE_STYLES: the net states of the model and 'renamed', as the color of the dot, or 'saved'), alpha, width (of the line, in pixels). Changes in every
//                frame, without a new version.
// Ids of nodes: a repository or a file has its number in the model; bubbles, areas and aggregates have negative ids.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    // The position of a name is its number in the DrawList. A theme has one entry for each.
    const NODE_STYLES = [
        'repository', 'repository-added', 'repository-modified', 'repository-deleted', 'repository-touched-unchanged', 'repository-transient',
        'folder', 'folder-added', 'folder-modified', 'folder-deleted', 'folder-touched-unchanged', 'folder-transient',
        'file', 'file-added', 'file-modified', 'file-deleted', 'file-touched-unchanged', 'file-transient',
        'aggregate', 'aggregate-added', 'aggregate-modified', 'aggregate-deleted', 'aggregate-touched-unchanged', 'aggregate-transient',
        'area', 'area-active', 'area-stale', 'area-unavailable', 'area-loading', 'folder-area',
        'repository-active' // the shown commit is one of it. The other looks of a repository are the same for every kind of change.
    ];
    const REPOSITORY = 0, FOLDER = 6, FILE = 12, AGGREGATE = 18, AREA = 24, AREA_ACTIVE = 25, AREA_STALE = 26, AREA_UNAVAILABLE = 27, AREA_LOADING = 28, FOLDER_AREA = 29, REPOSITORY_ACTIVE = 30;
    const EDGE_STYLES = ['folder', 'file', 'dependency', 'origin'];
    const RING_STYLES = ['match', 'selected'];
    const EDIT_KINDS = ['', 'A', 'M', 'D', 'R', 'C', 'T', '!']; // what would be committed; the last one is a conflict
    // The dot of uncommitted files. In parts of the radius of its mark: its own radius, that of one with a letter, and in parts of itself how far its middle is outside of the
    // mark. In device pixels: from which radius of the mark on it has a letter. In pixels: the least and the largest radius.
    const DOT = { share: 0.42, nearShare: 0.45, out: 0.25, near: 14, least: 1.5, most: 5 };
    const LABEL_STYLES = ['repository', 'path', 'highlighted'];
    const PULSE_STYLES = ['untouched', 'added', 'modified', 'deleted', 'same', 'transient', 'renamed', 'saved'];
    const LABEL_SIZE = [13, 11, 13]; // pixels

    const MARGIN = 0.18, SCALE_RATIO = 1.12; // how far the view can move, and how much it can zoom, before the list is built again
    const MIN_FILE_PX = 2, MIN_CROWDED_PX = 1, MAX_FILES = 6000, MAX_FILE_PX = 11, MIN_AREA_PX = 24, CELL_PX = 5, MAX_LABELS = 220;
    const MIN_GROUPS_PX = 40, GROUP_PX = 7, MAX_GROUPS = 600, FIRST_GROUP_ID = -2000000000; // sums of a large folder
    const MAX_ORIGINS = 40, MAX_PULSES = 96, MAX_NODE_PULSES = 24, PULSE_MS = 900, SECOND_MS = 180, SAVED_MS = 600, SAVED_AGAIN_MS = 2000, CIRCLES_MS = PULSE_MS + SECOND_MS, AWAY_MS = 600, GOLDEN = Math.PI * (3 - Math.sqrt(5)), HIT_PX = 7, SHORTEST_PX = 12, HOLD_PX = 4;
    // Names of repositories: how far one is beside its circle, how much nearer it is to its own circle than to any other (less when it is there), and up
    // to which radius on the screen a circle has a small name (more when it has one already).
    const BESIDE_PX = 5, NEARER_PX = 6, STILL_NEARER_PX = 4, SMALL_PX = 14, STILL_SMALL_PX = 17, INSIDE = 4; // the number of the place in the circle
    const REST_MS = 300, REPLAY_REST_MS = 2000, REPLAY_MS = 4000, PAUSE_MS = 250, FADE_MS = 200, GONE_MS = 150, LEAST_ZOOM = 0.0002; // when the view rests after a zoom, and what a zoom is

    function columns(fields, capacity) {
        const c = { count: 0, capacity: capacity }, names = Object.keys(fields);
        names.forEach(function (f) { c[f] = new fields[f](capacity); });
        c.add = function (values) {
            if (c.count === c.capacity) {
                c.capacity *= 2;
                names.forEach(function (f) { const bigger = new fields[f](c.capacity); bigger.set(c[f]); c[f] = bigger; });
            }
            for (let i = 0; i < names.length; i++) c[names[i]][c.count] = values[i];
            return c.count++;
        };
        return c;
    }

    function create(model, layout) {
        const F = Float32Array, I = Int32Array, B = Uint8Array;
        const list = {
            version: 0, buildScale: 1,
            nodes: columns({ id: I, x: F, y: F, r: F, style: B, heat: B, alpha: F, node: I, sign: B, isNew: B, level: B, was: F }, 2048),
            edges: columns({ id: I, from: I, to: I, x1: F, y1: F, x2: F, y2: F, style: B, alpha: F, level: B, was: F }, 1024),
            curves: columns({ id: I, from: I, to: I, x1: F, y1: F, cx: F, cy: F, x2: F, y2: F, style: B, alpha: F, level: B, was: F }, 128),
            rings: columns({ id: I, x: F, y: F, r: F, style: B, alpha: F }, 128),
            labels: columns({ id: I, x: F, y: F, offset: F, style: B, align: Int8Array, level: B, was: F }, MAX_LABELS),
            edits: columns({ node: I, x: F, y: F, r: F, kind: B, isUnknown: B }, 128),
            pulses: columns({ x: F, y: F, r: F, style: B, alpha: F, width: F }, MAX_PULSES)
        };
        list.labels.text = [];
        list.unnamed = [];
        list.nodes.under = 0;
        list.fade = 1;
        return {
            list: list, model: model, layout: layout, width: 0, height: 0, built: null, named: new Map(), left: new Map(), returns: Infinity, dirty: true, seen: { model: -1, layout: -1 }, live: [], leaving: [], saved: new Map(), summary: null, levels: null, forced: new Set(), small: new Set(), places: new Map(), shortNames: null, names: createNames(),
            state: { selected: -1, matches: [], step: -1, showAllDependencies: false, pending: new Map(), expanded: new Set(), reducedDetail: false, isPlaying: false, lit: [], hovered: -1, reducedMotion: false, edits: new Map(), statuses: new Map(), more: new Map() }
        };
    }

    /**
     * What the names of repositories remember. known: what decided about each of them the last time. unnamed: those that had none. heldAt, chosenAt: the zoom at
     * which the names that are there, and the others, were tested. zoom, at, zoomedAt: the last frame, and when the view last zoomed. isWaiting: until it rests.
     */
    function createNames() { return { known: new Map(), unnamed: new Set(), heldAt: 0, chosenAt: 0, zoom: 0, at: -Infinity, zoomedAt: -Infinity, step: -1, steppedAt: -Infinity, isWaiting: false }; }

    /**
     * New data of the same context. The state that names nodes has to be set again: the numbers of nodes changed. `state`: what makes something stand out in
     * the new data (`lit` and `edits`), as it is on the screen now. The next change goes on from there.
     */
    function replace(scene, model, layout, state) {
        scene.model = model;
        scene.layout = layout;
        scene.summary = null;
        scene.live = [];
        scene.leaving = [];
        scene.saved = new Map();
        scene.named = new Map();
        scene.left = new Map();
        scene.small = new Set();
        scene.places = new Map();
        scene.shortNames = null;
        scene.names = createNames();
        set(scene, Object.assign({ selected: -1, matches: [], step: -1, expanded: new Set(), hovered: -1, lit: [], edits: new Map() }, state));
        scene.levels = null;
        relevel(scene, 0);
        scene.dirty = true;
    }

    function resize(scene, width, height) {
        if (scene.width === width && scene.height === height) return;
        scene.width = width;
        scene.height = height;
        scene.dirty = true;
    }

    /**
     * Changes any of: selected (node or -1), matches (nodes), step (the step that is active, or -1), showAllDependencies, pending (Map from repository id
     * to the number of uncommitted changes), expanded (Set of folders whose untouched entries are shown), reducedDetail (for slow machines), isPlaying
     * (commits follow each other, so the camera goes on soon), lit ([first, last] of the steps that stand out, `last` excluded, while everything else steps
     * back; [] for none), hovered (the node under the pointer, or -1), reducedMotion (nothing fades), edits (Map from the file nodes with uncommitted changes to the number
     * of their kind in EDIT_KINDS), statuses (Map from repository id to 'Unknown' or 'TooMany', none for the other two states, when what is known of its uncommitted files is not all, or not of now),
     * more (Map from the folder nodes to the number of new files in them that have no place).
     * Only what is really another value makes the scene build again. Lists are copied, so a caller can go on with its own.
     */
    function set(scene, changes) {
        Object.keys(changes).forEach(function (name) {
            const old = scene.state[name], value = changes[name];
            if (isSame(old, value)) return;
            scene.state[name] = value instanceof Map ? new Map(value) : value instanceof Set ? new Set(value) : Array.isArray(value) ? value.slice() : value;
            scene.dirty = true;
            if (scene.levels && LIGHTS.has(name)) scene.levels.isOld = true;
        });
    }

    /** Files without a commit that were thrown away: the marks they have on the screen go softly. */
    function discard(scene, thrown) {
        const nodes = scene.list.nodes, gone = new Set(thrown);
        for (let i = nodes.under; i < nodes.count && gone.size > 0 && !scene.state.reducedMotion; i++) {
            if (gone.has(nodes.node[i]) && scene.leaving.length < MAX_PULSES) scene.leaving.push({ x: nodes.x[i], y: nodes.y[i], r: nodes.r[i], net: nodes.style[i] - FILE, start: null });
        }
    }

    // What stands out. While something is lit, everything else steps back a little.

    const LIGHTS = new Set(['lit', 'selected', 'matches', 'hovered', 'edits']); // the state it depends on

    /** For every node: 0 stands out, 1 is another one of a repository that has something lit, 2 one of another repository. */
    function levelsOf(scene) {
        const model = scene.model, state = scene.state, first = state.lit[0], last = Math.min(state.lit[1], model.stepCount), levels = new Uint8Array(model.nodeCount);
        if (!(first < last)) return levels;
        const repositories = new Uint8Array(model.repoCount).fill(2);
        for (let s = first; s < last; s++) repositories[model.stepRepo[s]] = 1;
        state.edits.forEach(function (_, node) { repositories[model.repoOf[node]] = 1; });
        for (let id = 0; id < levels.length; id++) levels[id] = repositories[model.repoOf[id]];
        /** The node and the way to it. */
        function light(node) { for (let id = node; id >= 0 && levels[id] > 0; id = model.parent[id]) levels[id] = 0; }
        for (let s = first; s < last; s++) {
            light(model.stepRepo[s]);
            for (let e = model.stepFirstEvent[s]; e < model.stepFirstEvent[s + 1]; e++) {
                light(model.eventNode[e]);
                if (model.eventKind[e] === activity.model.KIND.renamed) light(model.eventFrom[e]);
            }
        }
        state.matches.forEach(light);
        state.edits.forEach(function (_, node) { light(node); });
        if (state.hovered >= 0) levels[state.hovered] = 0; // the way to it is not under the pointer
        if (state.selected < 0) return levels;
        // What is selected, with everything in it, and the circles that its dependencies lead to.
        const inside = new Uint8Array(levels.length), own = model.repoOf[state.selected];
        light(state.selected);
        inside[state.selected] = 1;
        for (let id = Math.max(model.repoCount, state.selected + 1); id < levels.length; id++) if (inside[model.parent[id]]) { inside[id] = 1; levels[id] = 0; }
        model.manifest.repositories.forEach(function (repository, from) {
            repository.dependsOn.forEach(function (id) { const to = model.repoOfId.get(id); if (to !== undefined && (from === own || to === own)) levels[from] = levels[to] = 0; });
        });
        return levels;
    }

    /** How far the change is at this time, from 0 to 1. */
    function fadeAt(scene, now) {
        const t = scene.levels ? (now - scene.levels.start) / FADE_MS : 1;
        return t >= 0 && t < 1 ? t * t * (3 - 2 * t) : 1;
    }

    /** The levels after a change of the state. One that comes while another is on its way goes on from what is on the screen. */
    function relevel(scene, now) {
        const old = scene.levels, count = scene.model.nodeCount;
        if (old && !old.isOld && old.to.length === count) return;
        const to = levelsOf(scene);
        if (!old) { scene.levels = { to: to, from: new Float32Array(to), start: -Infinity, isOld: false }; return; }
        const known = old.to.length, both = Math.min(known, count), before = old.to, start = old.from;
        let isOther = false;
        for (let id = 0; id < both && !isOther; id++) isOther = to[id] !== before[id];
        if (!isOther && known === count) { old.isOld = false; return; }
        const t = fadeAt(scene, now), from = new Float32Array(to);
        for (let id = 0; id < both; id++) from[id] = t === 1 ? before[id] : start[id] + (before[id] - start[id]) * t;
        scene.levels = { to: to, from: from, start: scene.state.reducedMotion || !isOther && t === 1 ? -Infinity : now, isOld: false };
    }

    function isSame(a, b) {
        if (a instanceof Map && b instanceof Map) return a.size === b.size && Array.from(b).every(function (e) { return a.has(e[0]) && a.get(e[0]) === e[1]; });
        if (a instanceof Set && b instanceof Set) return a.size === b.size && Array.from(b).every(function (e) { return a.has(e); });
        if (Array.isArray(a) && Array.isArray(b)) return a.length === b.length && b.every(function (e, i) { return a[i] === e; });
        return a === b;
    }

    /** What a file without a commit looks like: as its change would after a commit, by the letter of that. { net, sign, isNew } */
    function lookOf(kind) {
        const letter = EDIT_KINDS[kind];
        return { net: letter === 'D' ? 3 : letter === 'M' || letter === 'T' || letter === '!' ? 2 : 1, sign: letter === 'R' ? 1 : letter === 'C' ? 2 : letter === 'T' ? 3 : 0, isNew: letter === 'A' || letter === 'R' || letter === 'C' ? 1 : 0 };
    }

    function partId(layout, number, part) { return -1 - (layout.bubbles[number].id * 3 + part); }
    const HUB = 0, WHOLE = 1, SUM = 2;
    function idOfBubble(scene, number) { const b = scene.layout.bubbles[number]; return b.first && b.folder < scene.model.repoCount ? b.folder : partId(scene.layout, number, HUB); }

    /** The files of each bubble by net state, and their events. After a step only the bubbles are touched whose files it changed. */
    function summarize(scene) {
        const model = scene.model, layout = scene.layout, bubbles = layout.bubbles, nets = activity.model.NETS, changes = model.changes, known = scene.summary;
        if (known && known.layout === layout && known.filled === layout.filled && known.changes === changes) {
            for (; known.read < changes.node.length; known.read++) {
                const i = known.read, n = layout.bubbleOf[changes.node[i]], before = changes.before[i], after = changes.after[i];
                if (n === undefined || n < 0) continue;
                if (before > 0) known.totals[n * nets + before]--;
                if (after > 0) known.totals[n * nets + after]++;
                known.touched[n] += (after > 0 ? 1 : 0) - (before > 0 ? 1 : 0);
                known.events[n] += changes.more[i];
            }
            return known;
        }
        const s = { layout: layout, filled: layout.filled, changes: changes, read: changes.node.length, totals: new Int32Array(bubbles.length * nets), touched: new Int32Array(bubbles.length), events: new Int32Array(bubbles.length) };
        for (let n = 0; n < bubbles.length; n++) {
            bubbles[n].files.forEach(function (node) {
                const net = model.net[node];
                if (net === 0) return;
                s.totals[n * nets + net]++;
                s.touched[n]++;
                s.events[n] += model.count[node];
            });
        }
        return scene.summary = s;
    }

    function mainOf(summary, number) {
        const nets = activity.model.NETS;
        let best = 0, most = 0;
        for (let n = 1; n < nets; n++) if (summary.totals[number * nets + n] > most) { most = summary.totals[number * nets + n]; best = n; }
        return best;
    }

    function areaStyle(scene, r, active) {
        const info = scene.model.manifest.repositories[r];
        if (info.state === 'Failed' || info.coverage === 'Unavailable') return AREA_UNAVAILABLE;
        if (info.state === 'Missing' || info.state === 'Loading') return AREA_LOADING;
        if (info.state === 'Stale' || info.state === 'Deferred') return AREA_STALE;
        return active.has(r) ? AREA_ACTIVE : AREA;
    }

    function build(scene, transform, now) {
        const model = scene.model, layout = scene.layout, list = scene.list, state = scene.state, k = transform.k, rules = activity.model, places = activity.layout;
        const view = {
            left: (-transform.x - scene.width * MARGIN) / k, right: (-transform.x + scene.width * (1 + MARGIN)) / k,
            top: (-transform.y - scene.height * MARGIN) / k, bottom: (-transform.y + scene.height * (1 + MARGIN)) / k, k: k
        };
        const nodes = list.nodes, edges = list.edges, summary = summarize(scene);
        relevel(scene, now);
        const level = scene.levels.to, was = scene.levels.from;
        nodes.count = edges.count = list.curves.count = list.rings.count = list.labels.count = list.edits.count = 0;
        list.labels.text.length = 0;
        list.unnamed = [];
        list.version++;
        list.buildScale = k;
        function visible(x, y, r) { return x + r >= view.left && x - r <= view.right && y + r >= view.top && y - r <= view.bottom; }

        // What a person looks at is shown even when no commit up to this moment touched it: the way to it has to be there too.
        const matches = new Set(state.matches), forced = scene.forced = new Set(), active = new Set();
        function force(node) { for (let id = node; id >= 0 && !forced.has(id); id = model.parent[id]) forced.add(id); }
        state.matches.forEach(force);
        const edited = new Set(); // the bubbles with uncommitted files
        state.edits.forEach(function (_, node) { force(node); edited.add(layout.bubbleOf[node]); });
        state.more.forEach(function (_, folder) { force(folder); if (layout.hub[folder] >= 0) edited.add(layout.hub[folder]); });
        /** The dot at a mark. */
        function dot(node, x, y, r, kind) { list.edits.add([node, x, y, r, kind, state.statuses.get(layout.repositories[model.repoOf[node]].id) === 'Unknown' ? 1 : 0]); }
        state.expanded.forEach(force);
        if (state.selected >= 0) { force(state.selected); active.add(model.repoOf[state.selected]); }
        if (state.step >= 0) active.add(model.stepRepo[state.step]);

        // First the areas, then which bubbles are in view, then what each of them shows.
        // Several marks on a few pixels are one mark, but one for every kind of change. The cells stand still in the world and halve when the zoom doubles, and
        // also what is not in view takes its cell: so moving changes nothing, and coming nearer only adds marks.
        const cell = CELL_PX / Math.pow(2, Math.floor(Math.log2(k)));
        const open = [], inView = [], hidden = new Set(), wanted = { repositories: [], folders: [], files: [] };
        for (let r = 0; r < model.repoCount; r++) {
            const area = layout.repositories[r], x = area.x + area.cx, y = area.y + area.cy;
            if (!visible(x, y, area.reach)) continue;
            open.push(r);
            nodes.add([partId(layout, layout.hub[r], WHOLE), x, y, area.r, areaStyle(scene, r, active), 0, 1, r, 0, 0, level[r], was[r]]);
        }
        open.forEach(function (r) {
            const area = layout.repositories[r];
            if (area.r * k < MIN_AREA_PX) return;
            const cells = new Set();
            area.bubbles.forEach(function (n) {
                const b = layout.bubbles[n], shown = b.first ? b.folder === r || rules.touchedIn(model, b.folder) > 0 || forced.has(b.folder) : summary.touched[n] > 0 || edited.has(n) || state.expanded.has(b.folder);
                if (!shown) return;
                if (b.folder >= model.repoCount && b.r * k <= CELL_PX) {
                    const key = (Math.floor(b.x / cell) * 2097152 + Math.floor(b.y / cell)) * rules.NETS + (summary.touched[n] > 0 ? mainOf(summary, n) : 0);
                    if (cells.has(key) && !edited.has(n)) hidden.add(n); else cells.add(key);
                }
                if (visible(b.x, b.y, b.reach)) inView.push(n);
            });
        });
        // Every file is a dot where that can be read. When it would be too many, the folders with the most files show sums instead.
        const withFiles = new Set(), space = (view.right - view.left) * (view.bottom - view.top);
        if (places.FILE_R * k >= (state.reducedDetail ? 1.5 : 1) * MIN_FILE_PX) {
            let left = state.reducedDetail ? MAX_FILES / 2 : MAX_FILES;
            inView.map(function (n) { const b = layout.bubbles[n]; return { bubble: b, dots: Math.min(b.files.length, b.files.length * space / (Math.PI * b.r * b.r)) }; })
                .sort(function (a, b) { return a.dots - b.dots; })
                .forEach(function (v) { left -= v.dots; if (left >= 0 && places.FILE_R * v.bubble.scale * k >= MIN_CROWDED_PX) withFiles.add(v.bubble); });
        }
        function showsFiles(b) { return withFiles.has(b); }

        inView.forEach(function (n) {
            const b = layout.bubbles[n];
            if (b.folder >= model.repoCount && b.r * k >= 7) nodes.add([partId(layout, n, WHOLE), b.x, b.y, b.r, FOLDER_AREA, 0, 1, b.folder, 0, 0, level[b.folder], was[b.folder]]);
        });
        nodes.under = nodes.count;

        const drawn = inView.filter(function (n) { return !hidden.has(n) || showsFiles(layout.bubbles[n]); });
        drawn.forEach(function (n) {
            const b = layout.bubbles[n];
            if (b.parent < 0 || layout.repositories[b.repository].r * k < 60) return;
            const from = layout.bubbles[b.parent];
            if (visible((from.x + b.x) / 2, (from.y + b.y) / 2, Math.abs(from.x - b.x) / 2 + Math.abs(from.y - b.y) / 2)) {
                // A long line says less than the short ones it crosses.
                const gap = Math.max(1, Math.hypot(from.x - b.x, from.y - b.y) - from.r - b.r);
                edges.add([partId(layout, n, HUB), idOfBubble(scene, b.parent), idOfBubble(scene, n), from.x, from.y, b.x, b.y, 0, Math.max(0.14, Math.min(0.9, 45 / gap)) * (rules.touchedIn(model, b.folder) > 0 ? 1 : 0.5), level[b.folder], was[b.folder]]);
            }
        });
        drawn.forEach(function (n) {
            const b = layout.bubbles[n], root = b.folder < model.repoCount && b.first;
            if (!showsFiles(b)) {
                const main = mainOf(summary, n);
                if (summary.touched[n] > 0 && b.r * k >= MIN_GROUPS_PX) groups(scene, n, visible, edited.has(n) ? dot : null);
                else if (summary.touched[n] > 0 || edited.has(n) && b.r * k < 5) {
                    const share = Math.sqrt(Math.min(1, (summary.touched[n] + 2) / (b.capacity + 2)));
                    const r = Math.max(b.r * (0.34 + 0.3 * share), 1.7 / k);
                    if (edited.has(n)) dot(b.folder, b.x, b.y, r, 0);
                    nodes.add([partId(layout, n, SUM), b.x, b.y, r, AGGREGATE + main, rules.groupIntensity(summary.events[n]), 0.85, b.folder, 0, 0, level[b.folder], was[b.folder]]);
                }
            } else {
                const r = Math.min(places.FILE_R * b.scale, MAX_FILE_PX / k), spokes = !state.reducedDetail && b.files.length <= 16 && k >= 0.9;
                b.files.forEach(function (node) {
                    const look = node >= model.rowEnd && state.edits.has(node) ? lookOf(state.edits.get(node)) : null, net = look ? look.net : model.net[node], x = layout.x[node], y = layout.y[node];
                    // One that no commit has is there only as long as it is uncommitted now.
                    if (node >= model.rowEnd && !look && !model.treeKind.has(node)) return;
                    if (net === 0 && !matches.has(node) && node !== state.selected && !state.edits.has(node) && !(node >= model.rowEnd && state.expanded.has(model.parent[node]))) return;
                    if (!visible(x, y, r * 2)) return;
                    if (net === 0 && layout.hub[node] >= 0 && forced.has(node)) return; // an opened folder is shown as its bubble
                    const id = layout.hub[node] >= 0 ? partId(layout, layout.hub[node], SUM) : node, gone = net === 3 || net === 5;
                    if (spokes) edges.add([node, idOfBubble(scene, n), id, b.x, b.y, x, y, 1, net === 0 ? 0.35 : 0.6, level[node], was[node]]);
                    nodes.add([id, x, y, r, (net === 0 && !model.isFile[node] ? FOLDER : FILE) + net, rules.intensity(model.count[node]), gone ? 0.7 : net === 0 ? 0.6 : 1, node, look ? look.sign : net === 0 ? 0 : model.sign[node], look ? look.isNew : 0, level[node], was[node]]);
                    if (state.edits.has(node)) dot(node, x, y, r, state.edits.get(node));
                    wanted.files.push({ node: node, id: id, x: x, y: y, r: r });
                });
            }
            if (!root && b.r * k >= 5) {
                const change = b.first ? rules.mainChange(model, b.folder) : mainOf(summary, n);
                const r = Math.min(b.first ? places.FOLDER_R : places.FOLDER_R * 0.6, MAX_FILE_PX / k);
                if (showsFiles(b) ? b.first && state.more.has(b.folder) : summary.touched[n] === 0 && edited.has(n)) dot(b.folder, b.x, b.y, r, 0);
                if (showsFiles(b) || summary.touched[n] === 0) nodes.add([partId(layout, n, HUB), b.x, b.y, r, FOLDER + change, 0, change ? 1 : 0.6, b.folder, 0, 0, level[b.folder], was[b.folder]]);
                if (b.first && b.r * k >= 16) wanted.folders.push(n);
            }
        });
        open.forEach(function (r) {
            const area = layout.repositories[r], root = layout.bubbles[layout.hub[r]], change = rules.mainChange(model, r), isSum = area.r * k < MIN_AREA_PX && change > 0;
            const isActive = state.step >= 0 && model.stepRepo[state.step] === r, x = isSum ? area.x + area.cx : root.x, y = isSum ? area.y + area.cy : root.y;
            const size = isSum ? Math.max(area.r * 0.62, 2 / k) : Math.max(Math.min(places.REPOSITORY_R, MAX_FILE_PX * 1.6 / k), Math.min(3.5 / k, area.r * 0.4));
            if (state.pending.get(area.id) > 0) dot(r, x, y, size, 0);
            if (isSum) nodes.add([partId(layout, layout.hub[r], SUM), x, y, size, AGGREGATE + change, rules.groupIntensity(model.events[r]), 0.9, r, 0, 0, level[r], was[r]]);
            else nodes.add([r, x, y, size, isActive ? REPOSITORY_ACTIVE : REPOSITORY + change, 0, 1, r, 0, 0, level[r], was[r]]);
            wanted.repositories.push(r);
        });

        dependencies(scene, active, view);
        origins(scene, visible);
        rings(scene, matches, showsFiles, visible);
        labels(scene, transform, now, wanted, matches, active, showsFiles);
        scene.built = view;
        scene.seen.model = model.revision;
        scene.seen.layout = layout.revision;
        scene.dirty = false;
    }

    /** A large folder that has no room for every file: some dots spread over it, each for the files that lie at that distance from the middle. `dot` marks one with uncommitted files. */
    function groups(scene, n, visible, dot) {
        const model = scene.model, b = scene.layout.bubbles[n], k = scene.list.buildScale, rules = activity.model, size = b.files.length;
        const count = Math.min(size, MAX_GROUPS, Math.floor(square(b.r * k / GROUP_PX))), inner = Math.sqrt(b.inner) / Math.sqrt(b.capacity + b.inner), reach = b.r * Math.sqrt(Math.min(1, size / b.capacity)) * 0.93;
        for (let g = 0; g < count; g++) {
            const nets = [0, 0, 0, 0, 0, 0], from = Math.floor(g * size / count), to = Math.floor((g + 1) * size / count);
            let events = 0, touched = 0, level = 2, was = 2, isEdited = false; // as bright as the brightest of its files
            for (let i = from; i < to; i++) {
                const node = b.files[i];
                if (node === undefined) continue;
                const kind = dot && scene.state.edits.get(node), net = kind !== undefined && kind !== null && node >= model.rowEnd ? lookOf(kind).net : model.net[node];
                if (dot && scene.state.edits.has(node)) isEdited = true;
                if (net === 0) continue;
                nets[net]++;
                events += model.count[node];
                touched++;
                level = Math.min(level, scene.levels.to[node]);
                was = Math.min(was, scene.levels.from[node]);
            }
            if (touched === 0) continue;
            const d = reach * Math.sqrt(inner * inner + (1 - inner * inner) * (g + 0.5) / count), x = b.x + Math.cos(g * GOLDEN) * d, y = b.y + Math.sin(g * GOLDEN) * d, r = reach * 0.62 / Math.sqrt(count);
            if (!visible(x, y, r)) continue;
            if (isEdited) dot(b.folder, x, y, r, 0);
            scene.list.nodes.add([FIRST_GROUP_ID + b.id * MAX_GROUPS + g, x, y, r, AGGREGATE + nets.indexOf(Math.max.apply(null, nets)), rules.intensity(Math.round(events / touched)), 0.9, b.folder, 0, 0, level, was]);
        }
    }

    /**
     * Dependencies of today: of the repositories a person or a commit is at, or all. Of all, those of the selection are strong and the others step back;
     * without one, or when it has none, those of the commit are strong, and the others stay easy to see. They end at the edge of the areas.
     */
    function dependencies(scene, active, view) {
        const model = scene.model, areas = scene.layout.repositories, list = scene.list.curves, count = model.repoCount;
        const showsAll = scene.state.showAllDependencies, selected = scene.state.selected >= 0 ? model.repoOf[scene.state.selected] : -1;
        function otherEnd(from, id) { const to = model.repoOfId.has(id) ? model.repoOfId.get(id) : -1; return to === from ? -1 : to; }
        const hasLines = selected >= 0 && model.manifest.repositories.some(function (r, from) { return r.dependsOn.some(function (id) { const to = otherEnd(from, id); return to >= 0 && (from === selected || to === selected); }); });
        const strong = showsAll && hasLines ? new Set([selected]) : active, others = hasLines ? 0.12 : 0.45;
        model.manifest.repositories.forEach(function (repository, from) {
            repository.dependsOn.forEach(function (id) {
                const to = otherEnd(from, id);
                if (to < 0 || !(showsAll || strong.has(from) || strong.has(to))) return;
                const a = areas[from], b = areas[to], ax = a.x + a.cx, ay = a.y + a.cy, bx = b.x + b.cx, by = b.y + b.cy;
                const cx = (ax + bx) / 2 - (by - ay) * 0.16, cy = (ay + by) / 2 + (bx - ax) * 0.16;
                if (Math.max(ax, bx, cx) < view.left || Math.min(ax, bx, cx) > view.right || Math.max(ay, by, cy) < view.top || Math.min(ay, by, cy) > view.bottom) return;
                // Those that are not strong have stepped back already.
                list.add([from * count + to, from, to].concat(between(ax, ay, a.r, cx, cy, bx, by, b.r, SHORTEST_PX / scene.list.buildScale), [2, strong.has(from) || strong.has(to) ? 0.8 : others, 0, 0]));
            });
        });
    }

    /**
     * The part of the curve a, c, b that lies between two circles, as x1, y1, cx, cy, x2, y2. It ends on the edge of the second one, whatever the sizes are,
     * and has the length `shortest` at least, so that there is a line and a direction for the head: it begins in the first circle then.
     */
    function between(ax, ay, ra, cx, cy, bx, by, rb, shortest) {
        const distance = Math.hypot(bx - ax, by - ay);
        if (distance < rb + shortest) {
            // The first one is in the second, or at its edge: straight from its middle over the edge that is next to it.
            const ux = distance > 0 ? (ax - bx) / distance : 0, uy = distance > 0 ? (ay - by) / distance : -1;
            const from = distance < rb ? Math.min(distance, rb - shortest) : rb + shortest;
            return [bx + ux * from, by + uy * from, bx + ux * (from + rb) / 2, by + uy * (from + rb) / 2, bx + ux * rb, by + uy * rb];
        }
        function on(t, a, c, b) { return (1 - t) * (1 - t) * a + 2 * t * (1 - t) * c + t * t * b; }
        /** Where the curve comes to the distance `r` of a point. On the way it only goes away from a, and only comes nearer to b. */
        function crossing(x, y, r, isAway) {
            let low = 0, high = 1;
            for (let i = 0; i < 24; i++) { const t = (low + high) / 2; if ((Math.hypot(on(t, ax, cx, bx) - x, on(t, ay, cy, by) - y) < r) === isAway) low = t; else high = t; }
            return low;
        }
        const end = crossing(bx, by, rb, false), x2 = on(end, ax, cx, bx), y2 = on(end, ay, cy, by);
        let start = crossing(ax, ay, ra, true);
        if (start >= end || Math.hypot(x2 - on(start, ax, cx, bx), y2 - on(start, ay, cy, by)) < shortest) start = 0;
        function bend(a, c, b) { return (1 - start) * (1 - end) * a + (start * (1 - end) + end * (1 - start)) * c + start * end * b; }
        return [on(start, ax, cx, bx), on(start, ay, cy, by), bend(ax, cx, bx), bend(ay, cy, by), x2, y2];
    }

    /** Where the renamed and copied files of the active step, and the selected file, came from. */
    function origins(scene, visible) {
        const model = scene.model, layout = scene.layout, list = scene.list.curves, state = scene.state, pairs = new Map();
        function add(event) { if (model.eventFrom[event] >= 0 && pairs.size < MAX_ORIGINS) pairs.set(event, event); }
        if (state.selected >= model.repoCount && model.isFile[state.selected]) activity.model.fileHistory(model, state.selected).forEach(function (h) { add(h.event); });
        if (state.step >= 0) for (let e = model.stepFirstEvent[state.step]; e < model.stepFirstEvent[state.step + 1]; e++) add(e);
        pairs.forEach(function (event) {
            const from = model.eventFrom[event], to = model.eventNode[event], ax = layout.x[from], ay = layout.y[from], bx = layout.x[to], by = layout.y[to], d = Math.hypot(bx - ax, by - ay);
            if (d < 1 || !visible((ax + bx) / 2, (ay + by) / 2, d)) return;
            const cx = (ax + bx) / 2 - (by - ay) * 0.2, cy = (ay + by) / 2 + (bx - ax) * 0.2;
            list.add([-1 - event, from, to, ax, ay, cx, cy, bx, by, 3, 0.8, 0, 0]);
        });
    }

    function rings(scene, matches, showsFiles, visible) {
        const model = scene.model, layout = scene.layout, list = scene.list.rings, k = scene.list.buildScale, state = scene.state, seen = new Set();
        /** The mark that stands for a node at this zoom. */
        function markOf(node) {
            const area = layout.repositories[model.repoOf[node]];
            if (area.r * k < MIN_AREA_PX) return { id: partId(layout, layout.hub[model.repoOf[node]], SUM), x: area.x + area.cx, y: area.y + area.cy, r: area.r };
            const at = activity.layout.placeOf(layout, node);
            if (!at) return null;
            if (node < model.repoCount) return { id: node, x: at.x, y: at.y, r: Math.max(activity.layout.REPOSITORY_R, 3.5 / k) };
            const bubble = layout.bubbles[at.bubble], isFile = layout.bubbleOf[node] === at.bubble && bubble.folder !== node;
            if (isFile && showsFiles(bubble)) return { id: node, x: at.x, y: at.y, r: Math.min(at.r, MAX_FILE_PX / k) };
            return { id: partId(layout, at.bubble, HUB), x: bubble.x, y: bubble.y, r: isFile || bubble.r * k < 14 ? bubble.r * 0.9 : Math.min(activity.layout.FOLDER_R, MAX_FILE_PX / k) };
        }
        function add(node, style, more) {
            if (activity.model.isSilent(model, node)) return; // selected, and not there at this moment
            const mark = markOf(node);
            if (!mark || seen.has(style + '/' + mark.id) || !visible(mark.x, mark.y, mark.r + 12 / k)) return;
            seen.add(style + '/' + mark.id);
            list.add([mark.id * RING_STYLES.length + style, mark.x, mark.y, Math.max(mark.r + more / k, 5 / k), style, 1]);
        }
        matches.forEach(function (node) { add(node, 0, 3); });
        if (state.selected >= 0) add(state.selected, 1, 5);
    }

    // Labels.

    // What nobody can see: marks for the direction, fillers, halves of characters.
    const UNSEEN = /^[\u00ad\u034f\u061c\u115f\u1160\u17b4\u17b5\u180b-\u180f\u200b\u200e\u200f\u2028-\u202e\u2060-\u206f\u2800\u3164\ud800-\udfff\ufeff\uffa0\ufff0-\ufffb]$/;
    const JOINER = /^[\u200c\u200d\ufe00-\ufe0f]$/, MARK = /^[\p{Mn}\p{Me}]$/u, PLAIN = /^[ -~]*$/, REPLACED = '\ufffd', MOST_MARKS = 3;
    // Spaces that look like the ordinary one, or nearly. An ideographic space is as wide as an ideograph: between two of them it is how people write.
    const ODD_SPACE = /[\u00a0\u2000-\u200a\u202f\u205f\u3000]/g, IDEOGRAPH = /^[\u2e80-\u2fff\u3001-\u9fff\uac00-\ud7ff\uf900-\ufaff\uff01-\uff9f\u{20000}-\u{3ffff}]$/u, SPACE_SIGN = '\u2423';

    function isLowHalf(text, at) { const code = text.charCodeAt(at); return code >= 0xdc00 && code <= 0xdfff; }
    function isIdeograph(text, at) { return at >= 0 && at < text.length && IDEOGRAPH.test(String.fromCodePoint(text.codePointAt(at))); }

    /**
     * Text from a repository as it can be drawn. A character that nobody can see is shown as a sign, several of them as one: without it two different names
     * would look the same, and it must not change the direction of the rest. An unusual space is shown as an open box. Only what a script or an emoji needs
     * stays: joiners after a character that is not ASCII, and a few marks on a letter.
     */
    function readable(text) {
        if (PLAIN.test(text)) return text;
        const signs = [];
        let base = '', marks = 0;
        text = text.replace(/[\u0000-\u001f\u007f-\u009f]/g, ' '); // control characters, line breaks among them
        text = text.replace(ODD_SPACE, function (space, at) { return space === '\u3000' && isIdeograph(text, isLowHalf(text, at - 1) ? at - 2 : at - 1) && isIdeograph(text, at + 1) ? space : SPACE_SIGN; });
        for (let i = 0, sign = ''; i < text.length; i += sign.length) {
            const code = text.codePointAt(i);
            sign = String.fromCodePoint(code);
            const joins = JOINER.test(sign);
            if (UNSEEN.test(sign) || (code >= 0xe0000 && code <= 0xe0fff) || (code >= 0x1d173 && code <= 0x1d17a) || (code >= 0x1bca0 && code <= 0x1bca3) || (joins && (base <= '\u007f' || base === REPLACED))) {
                if (signs[signs.length - 1] !== REPLACED) signs.push(REPLACED);
                base = REPLACED;
                marks = 0;
            } else if (joins || MARK.test(sign)) {
                if (marks++ < MOST_MARKS) signs.push(sign);
            } else {
                signs.push(base = sign);
                marks = 0;
            }
        }
        return signs.join('');
    }

    /** The same, not longer than `most`. */
    function displayText(text, most) {
        const clean = readable(text);
        if (clean.length <= most) return clean;
        const signs = Array.from(clean);
        if (signs.length <= most) return clean;
        const end = Math.floor((most - 3) * 0.4); // the end of a file name says what it is
        return signs.slice(0, most - 3 - end).join('') + '...' + signs.slice(signs.length - end).join('');
    }

    /**
     * What all names begin with is left out, up to a separator. A name that is only this part keeps it. Nothing is left out when a name would be empty,
     * without a letter, or the same as another one.
     */
    function shortNames(names) {
        const ends = [], one = names.reduce(function (a, b) { return b.length > a.length ? b : a; }, ''); // the longest: another one can be only the shared part
        for (let i = 0; names.length > 1 && i < one.length; i++) if ('.-_/'.includes(one[i])) ends.unshift(i);
        for (const end of ends) {
            const shared = one.slice(0, end + 1), whole = one.slice(0, end);
            if (!/\p{L}/u.test(whole) || !names.every(function (n) { return n.startsWith(shared) || n === whole; })) continue;
            const short = names.map(function (n) { return n === whole ? n : n.slice(end + 1); });
            if (short.every(function (n) { return /\p{L}/u.test(n); }) && new Set(short.map(function (n) { return n.toLowerCase(); })).size === names.length) return short;
        }
        return names;
    }

    function textWidth(text, style) {
        let units = 0;
        for (let i = 0; i < text.length; i++) { const c = text.charCodeAt(i); units += c > 0x1100 ? 1 : c === 0x20 || c === 0x2e || c === 0x69 || c === 0x6c ? 0.32 : c >= 0x41 && c <= 0x5a ? 0.68 : 0.56; }
        return units * LABEL_SIZE[style] * (style === 1 ? 1 : 1.06) + 8;
    }

    /** The names of a folder and of those above it that have no bubble of their own. */
    function titleOf(layout, number) {
        const model = layout.model, bubble = layout.bubbles[number], end = bubble.parent < 0 ? -1 : layout.bubbles[bubble.parent].folder, names = [];
        for (let id = bubble.folder; id !== end && id >= 0; id = model.parent[id]) names.push(model.name[id]);
        return names.reverse().join('/');
    }

    /**
     * Labels by importance. Each has some possible places and takes the first where it covers no other label and no node. Names must not blink while the view
     * moves: of the same importance, one that is there already comes first, at the place it has, and one that went stays away for AWAY_MS. The name of
     * what is active, selected or found does not wait. The names of repositories hold their places before any other is placed: one that is new goes around
     * them, and only what is active, selected or found takes the place of one when it has no other. The others get theirs when the view does not zoom.
     */
    function labels(scene, transform, now, wanted, matches, active, showsFiles) {
        const list = scene.list.labels, model = scene.model, layout = scene.layout, k = transform.k, nodes = scene.list.nodes, state = scene.state, most = state.reducedDetail ? MAX_LABELS / 2 : MAX_LABELS;
        const taken = new Map(), held = new Map(), before = scene.named, gone = scene.left, W = 64, H = 32;
        const there = new Set(), dots = new Map(); // what has a place, by key: the labels, and the nodes of each repository
        let inTheWay = null; // what made the last answer of `free` a no
        scene.named = new Map();
        scene.returns = Infinity;
        gone.forEach(function (since, id) { if (!(now - since < AWAY_MS)) gone.delete(id); });
        /** Those that are there first, the others in the order they have. */
        function thereFirst(list, idOf) { return list.sort(function (a, b) { return (before.has(idOf(b)) ? 1 : 0) - (before.has(idOf(a)) ? 1 : 0); }); }
        function each(x0, y0, x1, y1, visit) {
            for (let row = Math.floor(y0 / H); row <= Math.floor(y1 / H); row++) for (let col = Math.floor(x0 / W); col <= Math.floor(x1 / W); col++) if (visit(row * 65536 + col) === false) return false;
            return true;
        }
        function occupy(box) {
            there.add(box.key);
            each(box.x0, box.y0, box.x1, box.y1, function (cell) { if (taken.has(cell)) taken.get(cell).push(box); else taken.set(cell, [box]); });
        }
        /** `isHolding`: the name is there already and is let a little over the nodes. `isFirst`: it does not have to go around the held places. */
        function free(box, repository, isHolding, isFirst) {
            return each(box.x0, box.y0, box.x1, box.y1, function (cell) {
                const others = taken.get(cell);
                inTheWay = others ? others.find(function (o) {
                    const slack = isHolding && o.repository >= 0 ? HOLD_PX : 0;
                    return o.repository !== repository && !(isFirst && o.isHeld) && o.x0 + slack < box.x1 && o.x1 - slack > box.x0 && o.y0 + slack < box.y1 && o.y1 - slack > box.y0;
                }) || null : null;
                return inTheWay === null;
            });
        }
        /** Takes the held places away that a box covers. Their names go, or look for another place when they are looked for too. */
        function displace(box) {
            held.forEach(function (o, id) { if (o.x0 < box.x1 && o.x1 > box.x0 && o.y0 < box.y1 && o.y1 > box.y0) letGo(id); });
        }
        function letGo(id) {
            const box = held.get(id);
            if (!box) return;
            held.delete(id);
            lost.add(id);
            there.delete(box.key);
            each(box.x0, box.y0, box.x1, box.y1, function (cell) { const others = taken.get(cell); others.splice(others.indexOf(box), 1); });
        }
        for (let i = nodes.under; i < nodes.count; i++) { const r = model.repoOf[nodes.node[i]]; dots.set(r, (dots.get(r) || 0) + 1 + nodes.r[i] * 7 + nodes.x[i] * 13 + nodes.y[i] * 17); }
        for (let i = nodes.under; i < nodes.count; i++) {
            const r = nodes.r[i] * k * 0.85, x = nodes.x[i] * k + transform.x, y = nodes.y[i] * k + transform.y;
            if (r >= 1.2 && x > -100 && y > -50 && x < scene.width + 100 && y < scene.height + 50) occupy({ x0: x - r, y0: y - r, x1: x + r, y1: y + r, repository: model.repoOf[nodes.node[i]], key: 'nodes ' + model.repoOf[nodes.node[i]] + ' ' + dots.get(model.repoOf[nodes.node[i]]) });
        }
        const edits = scene.list.edits;
        for (let i = 0; i < edits.count; i++) {
            const d = dotOf(edits.r[i] * k), x = edits.x[i] * k + transform.x + d.away, y = edits.y[i] * k + transform.y - d.away;
            occupy({ x0: x - d.r, y0: y - d.r, x1: x + d.r, y1: y + d.r, repository: -1, key: 'dot ' + edits.node[i] });
        }

        /** Only for what belongs to repository `r`: that many pixels nearer to its circle than to that of any other one. */
        function isBesideItsOwn(box, r, nearer) {
            const most = distanceTo(box, layout.repositories[r]) + nearer;
            return layout.repositories.every(function (area, other) { return other === r || distanceTo(box, area) >= most; });
        }
        function distanceTo(box, area) {
            const x = (area.x + area.cx) * k + transform.x, y = (area.y + area.cy) * k + transform.y, dx = Math.max(box.x0 - x, 0, x - box.x1), dy = Math.max(box.y0 - y, 0, y - box.y1);
            return Math.max(0, Math.sqrt(dx * dx + dy * dy) - area.r * k);
        }

        /**
         * `places`: x and y in the world, the offset on the screen and the alignment; a negative offset is meant from the bottom of the text, and beside the
         * anchor from the middle of it. `near`: the repository whose circle has to be the nearest. `node`: what it is about.
         */
        function put(id, text, style, places, near, node) {
            if (list.count >= most || text === '') return false;
            if (style !== 2 && gone.has(id)) { scene.returns = Math.min(scene.returns, gone.get(id) + AWAY_MS); return false; }
            const had = before.get(id), order = places.map(function (_, p) { return p; });
            if (had < places.length) order.unshift(order.splice(had, 1)[0]);
            for (const isFirst of style === 2 && held.size ? [false, true] : [false]) for (const p of order) {
                const box = boxOf(text, style, places[p]);
                if (!box || !free(box, -2, false, isFirst) || near >= 0 && !isBesideItsOwn(box, near, NEARER_PX)) continue;
                if (isFirst) displace(box);
                box.key = keyOf(id, p, style, text);
                occupy(box);
                list.text.push(text);
                list.add([id, places[p][0], places[p][1], box.offset, style, places[p][3] || 0, scene.levels.to[node], scene.levels.from[node]]);
                scene.named.set(id, p);
                return true;
            }
            return false;
        }
        /** At the same zoom and layout this says where a label is. */
        function keyOf(id, p, style, text) { return id + ' ' + p + ' ' + style + ' ' + text; }
        /** Null when nothing of it is on the screen. */
        function boxOf(text, style, place) {
            const half = textWidth(text, style) / 2, height = LABEL_SIZE[style] + 4, align = place[3] || 0, offset = align !== 0 ? place[2] - height / 2 : place[2] < 0 ? place[2] - height : place[2];
            const x = place[0] * k + transform.x + align * (half + BESIDE_PX), y = place[1] * k + transform.y + offset;
            return x + half < 0 || y + height < 0 || x - half > scene.width || y > scene.height ? null : { x0: x - half, y0: y - 1, x1: x + half, y1: y + height, repository: -1, isHeld: false, offset: offset, key: '' };
        }

        // The names of repositories. One that is there keeps its place. While the view zooms it only has to be free of other names and not nearer to another
        // circle, and names that are not there wait until the view rests, or they would come and go with every movement of the camera. Only what can have
        // another result than the last time is tested.
        const names = scene.names, isZooming = names.chosenAt > 0 && now < restOf(scene), isSame = names.heldAt === k && scene.seen.layout === layout.revision;
        const isChosen = names.chosenAt === k && scene.seen.layout === layout.revision, unnamed = names.unnamed, known = names.known, lost = new Set();
        names.known = new Map();
        names.heldAt = isZooming ? 0 : k; // while it zooms they are not tested as at rest
        names.isWaiting = isZooming;
        if (!isZooming) names.chosenAt = k;
        wanted.repositories.sort(function (a, b) { return (active.has(b) ? 1 : 0) - (active.has(a) ? 1 : 0) || layout.repositories[b].r - layout.repositories[a].r || a - b; });
        if (!scene.shortNames) scene.shortNames = shortNames(model.manifest.repositories.map(function (r) { return r.name; })).map(function (n) { return displayText(n, 32); });
        function isBright(r) { return active.has(r) || matches.has(r); }
        wanted.repositories.forEach(function (r) { if (layout.repositories[r].r * k < (scene.small.has(r) ? STILL_SMALL_PX : SMALL_PX)) scene.small.add(r); else scene.small.delete(r); });
        function placesOf(r) {
            const area = layout.repositories[r], x = area.x + area.cx, y = area.y + area.cy, root = layout.bubbles[layout.hub[r]];
            return [[x, y + area.r, 3], [x, y - area.r, -3], [x + area.r, y, 0, 1], [x - area.r, y, 0, -1], [root.x, root.y, Math.min(activity.layout.REPOSITORY_R * k, MAX_FILE_PX * 1.6) + 3]];
        }
        /** What decides about the name of a repository, besides the zoom and the other names. */
        function describe(r) {
            const style = isBright(r) ? 2 : scene.small.has(r) ? 1 : 0, places = placesOf(r), boxes = places.map(function (p) { return boxOf(scene.shortNames[r], style, p); });
            boxes.forEach(function (b, p) { if (b) b.key = keyOf(r, p, style, scene.shortNames[r]); });
            const one = { style: style, places: places, boxes: boxes, seen: boxes.reduce(function (sum, b, p) { return sum + (b ? 1 << p : 0); }, 0), dots: dots.get(r) || 0, was: known.get(r), isTried: false, blockers: [] };
            if (one.was) one.was.was = null; // two times are enough
            one.isOther = !one.was || one.was.style !== style || one.was.seen !== one.seen || one.was.dots !== one.dots;
            names.known.set(r, one);
        }
        function hold(r) {
            if (!before.has(r)) return;
            const one = names.known.get(r), p = before.get(r), box = one.boxes[p], isInside = p === INSIDE;
            if (!box) return; // it left the screen
            const isTested = !isSame || !one.was || one.was.style !== one.style || (isInside && one.was.dots !== one.dots);
            if (isTested && !(free(box, isInside && (one.style === 2 || isZooming) ? r : -2, true, false) && isBesideItsOwn(box, r, isZooming ? 0 : STILL_NEARER_PX))) { lost.add(r); return; }
            box.isHeld = true;
            occupy(box);
            held.set(r, box);
        }
        function choose(r) {
            const one = names.known.get(r), had = scene.places.get(r), order = [0, 1, 2, 3, 4];
            if (had) order.unshift(order.splice(had, 1)[0]);
            one.isTried = true;
            for (const isFirst of one.style === 2 && held.size ? [false, true] : [false]) for (const p of order) {
                const box = one.boxes[p];
                if (!box) continue;
                if (!free(box, p === INSIDE && one.style === 2 ? r : -2, false, isFirst)) { one.blockers.push(inTheWay.key); continue; }
                if (!isBesideItsOwn(box, r, NEARER_PX)) continue; // at this zoom that stays so
                if (isFirst) displace(box);
                occupy(box);
                show(r, p, box);
                return true;
            }
            return false;
        }
        function show(r, p, box) {
            const one = names.known.get(r), place = one.places[p];
            list.text.push(scene.shortNames[r]);
            list.add([r, place[0], place[1], box.offset, one.style, place[3] || 0, scene.levels.to[r], scene.levels.from[r]]);
            scene.named.set(r, p);
            scene.places.set(r, p);
        }
        /** Something went that was in the way of the name the last time. */
        function hasRoom(one) { return one.was.blockers.some(function (key) { return !there.has(key); }); }
        wanted.repositories.forEach(describe);
        wanted.repositories.forEach(hold);
        function repository(r) {
            const area = layout.repositories[r], x = area.x + area.cx, y = area.y + area.cy, one = names.known.get(r), box = held.get(r);
            const left = (x - area.r) * k + transform.x, top = (y - area.r) * k + transform.y, size = 2 * area.r * k;
            const back = lost.has(r) ? now + AWAY_MS : gone.has(r) ? gone.get(r) + AWAY_MS : 0;
            let named = true;
            if (list.count >= most) named = false;
            else if (box) { held.delete(r); box.isHeld = false; show(r, before.get(r), box); }
            else if (one.style !== 2 && (isZooming || back)) named = false;
            else if (isChosen && !one.isOther && one.was.isTried && !hasRoom(one)) { one.isTried = true; one.blockers = one.was.blockers; named = false; } // it would find none again
            else named = choose(r);
            if (!named && left < scene.width && top < scene.height && left + size > 0 && top + size > 0) {
                // Whether one gets its name back is decided at rest and when its time is over. Until then it is not called unnamed.
                if (isZooming) { if (unnamed.has(r)) scene.list.unnamed.push(r); }
                else if (back) scene.returns = Math.min(scene.returns, back);
                else scene.list.unnamed.push(r);
            }
            const pending = state.pending.get(area.id) || 0, status = state.statuses.get(area.id);
            const about = status === 'Unknown' ? 'status unknown' : pending > 0 ? pending + (pending === 1 ? ' uncommitted change' : ' uncommitted changes') + (status === 'TooMany' ? ', too many to draw' : '') : '';
            if (about) put(partId(layout, layout.hub[r], WHOLE), about, 1, [[x, y + area.r, 21], [x, y + area.r, 3], [x, y - area.r, -21]], r, r);
        }
        function file(f) { put(f.id, displayText(model.name[f.node], 34), matches.has(f.node) || f.node === state.selected ? 2 : 1, [[f.x, f.y, f.r * k + 2], [f.x, f.y, -f.r * k - 2]], -1, f.node); }
        const special = new Set(matches);
        if (state.selected >= 0) special.add(state.selected);
        wanted.repositories.filter(function (r) { return active.has(r); }).forEach(repository);
        wanted.files.forEach(function (f) { if (special.has(f.node)) file(f); });
        thereFirst(wanted.repositories.filter(function (r) { return !active.has(r); }), function (r) { return r; }).forEach(repository);
        wanted.folders.sort(function (a, b) { return layout.bubbles[b].r - layout.bubbles[a].r || a - b; });
        thereFirst(wanted.folders, function (n) { return partId(layout, n, HUB); }).forEach(function (n) {
            const b = layout.bubbles[n], bright = special.has(b.folder) ? 2 : 1;
            const more = b.first ? state.more.get(b.folder) || 0 : 0;
            put(partId(layout, n, HUB), displayText(titleOf(layout, n), 36) + (more > 0 ? ', ' + more + (more === 1 ? ' more new file' : ' more new files') : '') + (showsFiles(b) || b.r * k < MIN_GROUPS_PX ? '' : ' (' + summarize(scene).touched[n] + ' files)'), bright, [[b.x, b.y + b.r, 1], [b.x, b.y - b.r, -1]], -1, b.folder);
        });
        scene.list.unnamed.sort(function (a, b) { return a - b; });
        names.unnamed = new Set(scene.list.unnamed);
        if (k >= 1.6) thereFirst(wanted.files, function (f) { return f.id; }).forEach(function (f) { if (!special.has(f.node)) file(f); });
        before.forEach(function (_, id) { if (!scene.named.has(id)) gone.set(id, now); });
    }

    /** The dot of uncommitted files at a mark with the radius `r` on the screen: its own radius, and how far its middle is to the right of that of the mark, and above it. */
    function dotOf(r) {
        const own = Math.min(DOT.most, Math.max(DOT.least, DOT.share * r));
        return { r: own, away: r * Math.SQRT1_2 + DOT.out * own };
    }

    function square(v) { return v * v; }

    // Frames.

    function needsBuild(scene, transform, now) {
        const b = scene.built;
        if (!b || scene.dirty || now >= scene.returns || scene.names.isWaiting && now >= restOf(scene) || scene.seen.model !== scene.model.revision || scene.seen.layout !== scene.layout.revision) return true;
        const ratio = transform.k / b.k;
        return ratio > SCALE_RATIO || ratio < 1 / SCALE_RATIO || -transform.x / transform.k < b.left || -transform.y / transform.k < b.top ||
            (scene.width - transform.x) / transform.k > b.right || (scene.height - transform.y) / transform.k > b.bottom;
    }

    /**
     * Shows what a step changes, once: a few files on their own, many as their folders. `now` in milliseconds, any clock that `update` uses too.
     * `waits`: the camera is on its way there, and the circles begin with `arrive`.
     */
    function pulse(scene, step, now, waits) {
        const start = waits ? null : now, model = scene.model, first = model.stepFirstEvent[step], end = model.stepFirstEvent[step + 1];
        if (end - first <= MAX_NODE_PULSES) {
            for (let e = first; e < end; e++) scene.live.push({ node: model.eventNode[e], bubble: -1, net: model.eventNet[e], start: start });
        } else {
            const groups = new Map();
            for (let e = first; e < end; e++) {
                const n = scene.layout.bubbleOf[model.eventNode[e]];
                if (!groups.has(n)) groups.set(n, { bubble: n, count: 0, nets: [0, 0, 0, 0, 0, 0] });
                groups.get(n).count++;
                groups.get(n).nets[model.eventNet[e]]++;
            }
            Array.from(groups.values()).sort(function (a, b) { return b.count - a.count || a.bubble - b.bubble; }).slice(0, MAX_NODE_PULSES).forEach(function (g) {
                scene.live.push({ node: -1, bubble: g.bubble, of: scene.layout.bubbles[g.bubble].id, net: g.nets.indexOf(Math.max.apply(null, g.nets)), start: start });
            });
        }
        if (scene.live.length > MAX_PULSES) scene.live.splice(0, scene.live.length - MAX_PULSES);
    }

    /**
     * Listed files were saved again: one calm ring at the light dot of each, or of their folders when they are many, at most every two seconds. `waits` as above.
     */
    function touch(scene, nodes, now, waits) {
        if (scene.state.reducedMotion) return;
        const parent = scene.model.parent;
        let marks = Array.from(new Set(nodes));
        if (marks.length > MAX_NODE_PULSES) marks = Array.from(new Set(marks.map(function (node) { return parent[node] >= 0 ? parent[node] : node; }))).slice(0, MAX_NODE_PULSES);
        scene.saved.forEach(function (at, node) { if (now - at >= SAVED_AGAIN_MS) scene.saved.delete(node); });
        marks.forEach(function (node) {
            if (scene.saved.has(node)) return;
            scene.saved.set(node, now);
            scene.live.push({ node: node, bubble: -1, isSaved: true, start: waits ? null : now });
        });
        if (scene.live.length > MAX_PULSES) scene.live.splice(0, scene.live.length - MAX_PULSES);
    }

    /** The rings of saved files, each at the dot of the nearest mark that is drawn: the file, a folder or the repository. */
    function addSaved(scene, transform, now) {
        const k = transform.k, saved = scene.live.filter(function (p) { return p.isSaved && p.start !== null && now >= p.start; }), edits = scene.list.edits, at = new Map();
        if (saved.length === 0) return;
        for (let i = 0; i < edits.count; i++) at.set(edits.node[i], i);
        const rings = new Map();
        saved.forEach(function (p) {
            let node = p.node;
            while (node >= 0 && !at.has(node)) node = scene.model.parent[node];
            const i = node >= 0 ? at.get(node) : -1;
            p.isOutside = i < 0 || !isInView(scene, transform, edits.x[i], edits.y[i], edits.r[i] * k + 20);
            if (!p.isOutside) rings.set(node, Math.max(rings.has(node) ? rings.get(node) : 0, p.start)); // several in one mark are one ring
        });
        rings.forEach(function (start, node) {
            const i = at.get(node), dot = dotOf(edits.r[i] * k), t = (now - start) / SAVED_MS;
            scene.list.pulses.add([edits.x[i] + dot.away / k, edits.y[i] - dot.away / k, (dot.r + 1 + 7 * t * (2 - t)) / k, PULSE_STYLES.indexOf('saved'), 0.7 * (1 - t * t), 1.5]);
        });
    }

    /** The camera is there. */
    function arrive(scene, now) { scene.live.forEach(function (p) { if (p.start === null) p.start = now; }); }

    /** Another commit is shown before the camera was there: nothing is left over from this one. */
    function dropWaiting(scene) { if (scene.live.length > 0) scene.live = scene.live.filter(function (p) { return p.start !== null; }); }

    function isOver(p, now) { return p.start !== null && now - p.start >= (p.isSaved ? SAVED_MS : CIRCLES_MS); }

    /** How long the circles of a commit still run that a person sees, or will see: those that wait for the camera. */
    function timeOfCircles(scene, now) { return scene.live.reduce(function (most, p) { return p.isSaved || p.isOutside && p.start !== null ? most : Math.max(most, p.start === null ? CIRCLES_MS : p.start + CIRCLES_MS - now); }, 0); }

    /** Whether a circle is in the view, also a part of it. */
    function isInView(scene, t, x, y, r) { return x * t.k + t.x > -r && x * t.k + t.x < scene.width + r && y * t.k + t.y > -r && y * t.k + t.y < scene.height + r; }

    /** The circles around a mark, one shortly after the other. They grow with the mark, never less than can be seen, and the line gets thinner. */
    function addCircles(scene, p, transform, now) {
        const k = transform.k, layout = scene.layout, isFolder = p.bubble >= 0, b = layout.bubbles[isFolder ? p.bubble : layout.bubbleOf[p.node]];
        if (isFolder && b.id !== p.of) { p.isOutside = true; return; } // it is gone, and another one has its number
        const x = isFolder ? b.x : layout.x[p.node], y = isFolder ? b.y : layout.y[p.node], r = Math.max(3, isFolder ? b.r * k : Math.min(activity.layout.FILE_R * b.scale * k, MAX_FILE_PX));
        const grows = isFolder ? Math.max(20, Math.min(56, r * 0.35)) : Math.max(22, r * 2), net = isFolder ? p.net : colorOf(scene.model, p.node);
        p.isOutside = !isInView(scene, transform, x, y, r + grows);
        for (let n = 0; n < 2 && !p.isOutside; n++) {
            const t = (now - p.start - n * SECOND_MS) / PULSE_MS;
            if (p.start === null || t < 0 || t >= 1) continue;
            scene.list.pulses.add([x, y, (r + grows * (1 - (1 - t) * (1 - t))) / k, net, (n === 0 ? 0.95 : 0.65) * (1 - t * t), n === 0 ? 4 - 3 * t : 3 - 2 * t]);
        }
    }

    /** True while a pulse in the view is running, or one waits, something steps back or comes forward, or a name waits to come back: another frame is needed even when nothing else changes. */
    function isAnimating(scene, now) { return fadeAt(scene, now) < 1 || scene.returns < Infinity || scene.names.isWaiting || scene.leaving.length > 0 || scene.live.some(function (p) { return !p.isOutside && !isOver(p, now); }); }

    /** When the view rests: after a zoom, and later while a replay goes from commit to commit, because the camera goes on with one of the next then. */
    function restOf(scene) { const names = scene.names; return names.zoomedAt + (scene.state.isPlaying && names.zoomedAt - names.steppedAt < REPLAY_MS ? REPLAY_REST_MS : REST_MS); }

    /** A zoom is a movement when the frames follow each other. After a pause it is another view. */
    function watchZoom(names, k, step, now) {
        if (step !== names.step) { names.step = step; names.steppedAt = now; }
        if (Math.abs(k / names.zoom - 1) > LEAST_ZOOM && now > names.at && now - names.at < PAUSE_MS) names.zoomedAt = now;
        names.zoom = k;
        names.at = now;
    }

    /** The color of the dot of a file, as the renderer has it: one that is there and not the same has that of how it came to be so. */
    function colorOf(model, node) {
        const net = model.net[node], sign = net === activity.model.NET.added || net === activity.model.NET.modified ? model.sign[node] : 0;
        return sign === 0 ? net : sign === 1 ? PULSE_STYLES.indexOf('renamed') : activity.model.NET.modified;
    }

    /** Brings the DrawList up to date for this frame. Returns true when it was built again. `transform`: screen = world * k + (x, y). */
    function update(scene, transform, now) {
        watchZoom(scene.names, transform.k, scene.state.step, now);
        const again = needsBuild(scene, transform, now), pulses = scene.list.pulses, k = transform.k;
        if (again) build(scene, transform, now);
        scene.list.fade = fadeAt(scene, now);
        pulses.count = 0;
        scene.live = scene.live.filter(function (p) { return !isOver(p, now); });
        scene.live.forEach(function (p) { if (!p.isSaved) addCircles(scene, p, transform, now); });
        addSaved(scene, transform, now);
        // What was thrown away goes at its place and in its size.
        scene.leaving = scene.leaving.filter(function (p) { if (p.start === null) p.start = now; return now - p.start < GONE_MS; });
        scene.leaving.forEach(function (p) { pulses.add([p.x, p.y, p.r, p.net, 0.8 * (1 - (now - p.start) / GONE_MS), 2]); });
        return again;
    }

    /**
     * What is under a point of the screen: { kind: 'repository' | 'folder' | 'file' | 'area', node, summary }. 'area' is the space of a repository.
     * `summary` is true for a mark that stands for more than it shows. Null for the empty background.
     */
    function hit(scene, transform, screenX, screenY) {
        const nodes = scene.list.nodes, model = scene.model, x = (screenX - transform.x) / transform.k, y = (screenY - transform.y) / transform.k;
        let best = -1, bestDistance = HIT_PX / transform.k;
        for (let i = nodes.count - 1; i >= nodes.under; i--) {
            const d = Math.max(0, Math.hypot(nodes.x[i] - x, nodes.y[i] - y) - nodes.r[i]);
            if (d < bestDistance) { best = i; bestDistance = d; if (d === 0) break; }
        }
        for (let i = nodes.under - 1; i >= 0 && best < 0; i--) if (Math.hypot(nodes.x[i] - x, nodes.y[i] - y) <= nodes.r[i]) best = i;
        if (best < 0) return null;
        const style = nodes.style[best], node = nodes.node[best], isSummary = style >= AGGREGATE && style < AREA;
        const kind = style >= AREA && style < FOLDER_AREA ? 'area' : node < model.repoCount ? 'repository' : style >= FILE && style < AGGREGATE ? 'file' : 'folder';
        return { kind: kind, node: node, summary: isSummary };
    }

    activity.scene = {
        create: create, replace: replace, resize: resize, set: set, discard: discard, update: update, pulse: pulse, touch: touch, timeOfCircles: timeOfCircles, arrive: arrive, dropWaiting: dropWaiting, isAnimating: isAnimating, hit: hit, dotOf: dotOf, displayText: displayText, shortNames: shortNames, titleOf: titleOf,
        NODE_STYLES: NODE_STYLES, EDGE_STYLES: EDGE_STYLES, RING_STYLES: RING_STYLES, LABEL_STYLES: LABEL_STYLES, PULSE_STYLES: PULSE_STYLES, EDIT_KINDS: EDIT_KINDS, DOT: DOT, SIGNS: activity.model.SIGNS, PULSE_MS: PULSE_MS, FADE_MS: FADE_MS, BESIDE_PX: BESIDE_PX
    };
})();
