// Branch Activity: what is drawn. Chooses the level of detail for the zoom, leaves out what is not in view, places labels where they cover
// nothing, and finds what is under a point. Pure: no DOM, no clock, and no colors. Its result, the DrawList, is all a renderer sees.
//
// DrawList (world coordinates unless noted; every column has `count` valid entries):
//   version      changes when nodes, edges, curves, rings or labels changed; a renderer may keep its buffers while it is the same
//   buildScale   the zoom the list was built for
//   nodes        count, id, x, y, r, style (NODE_STYLES), heat (0-4), alpha, node (number in the model), sign (SIGNS: how a file came to be what it
//                is; it has to be visible without color, as a letter does it, and 0 means the letter of the style; 4 is a conflict). The order is the paint order.
//                The first `under` nodes (areas) are painted below the edges, the others above them.
//   edges        count, id, from, to, x1, y1, x2, y2, style (EDGE_STYLES), alpha. Straight lines: what is in what.
//   curves       count, id, from, to, x1, y1, cx, cy, x2, y2, style (EDGE_STYLES), alpha. Quadratic curves with an arrow head: dependencies, with the
//                tip at the end, and where a renamed or copied file came from, with the tip 14 units before it.
//   rings        count, id, x, y, r, style (RING_STYLES), alpha.
//   labels       count, id, x, y, offset (screen pixels below the anchor, can be negative), text, style (LABEL_STYLES), align (0: centered at the anchor,
//                1: it begins BESIDE_PX right of it, -1: it ends that much left of it). Text has a fixed size on the screen and is untrusted: draw it,
//                never put it into markup.
//   isNew        of nodes: a file that no commit has and that is added or untracked; its ring is dashed. One that is changed for the first time is not new.
//   level, was   of nodes, edges, curves and labels: how far the mark steps back, now and before the last change (0: not at all, 1: another file of a repository of
//                the shown commit, 2: another repository; in Live 1: the way to a live file, 2: a repository without one, 3: everything else; `was` can lie between
//                them). `fade` of the list goes from 0 to 1 while `was` becomes `level`, without another version. How strong a mark is at a level, STRENGTHS says, and between two
//                levels it is between their strengths: the clean look is there (CLEAN). How strong a name is, the renderer knows. A name of
//                level 3 is on its way out: it is not in the list any more when the fade is over.
//   unnamed      the numbers of the repositories that are on the screen without a name, because there is no room for it: a page can list them.
//   pulses       count, x, y, r, style (PULSE_STYLES: the net states of the model and 'renamed', as the color of the dot, or 'saved'), alpha, width (of the line, in pixels). Changes in every
//                frame, without a new version.
// A part of the map can go on at the left of the picture, below a panel: the reach (`resize`). The list has the marks there too. The picture, from 0 to the width, is
// what a person works with: the names, `unnamed`, the pulses of a save and of a commit are about it only. The rings that fade out,
// around a file that is not live any more or in place of one that is gone, are drawn in the reach too. The marks of the picture come first where there is a limit.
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
        'aggregate-live', 'aggregate-live-added', 'aggregate-live-modified', 'aggregate-live-deleted', 'aggregate-live-touched-unchanged', 'aggregate-live-transient', // stands for a file that shines in the dark
        'area', 'area-active', 'area-stale', 'area-unavailable', 'area-loading', 'folder-area',
        'area-selected', 'repository-active' // the shown commit is one of it. The other looks of a repository are the same for every kind of change.
    ];
    const REPOSITORY = 0, FOLDER = 6, FILE = 12, AGGREGATE = 18, AGGREGATE_LIVE = 24, AREA = 30, AREA_ACTIVE = 31, AREA_STALE = 32, AREA_UNAVAILABLE = 33, AREA_LOADING = 34, FOLDER_AREA = 35, AREA_SELECTED = 36, REPOSITORY_ACTIVE = 37;
    const EDGE_STYLES = ['folder', 'file', 'dependency', 'origin', 'dependency-selected', 'dependency-shown'];
    const RING_STYLES = ['match', 'selected', 'fresh'];
    const EDIT_KINDS = ['', 'A', 'M', 'D', 'R', 'C', 'T', 'U']; // what would be committed, by the letters of the Changes tree; the last one is a conflict
    const SIGNS = activity.model.SIGNS.concat('conflict'); // a conflict only while it is uncommitted
    const LABEL_STYLES = ['repository', 'path', 'highlighted', 'selected']; // the last two go first
    const PULSE_STYLES = ['untouched', 'added', 'modified', 'deleted', 'same', 'transient', 'renamed', 'saved'];
    const LABEL_SIZE = [13, 11, 13, 13], NAME_PX = 7, INNER_PX = 2; // pixels; how far the name of what is selected is from its mark, and from the edge of the picture and what covers it
    const FRESH_PX = 3, FRESH_OUT_PX = 8; // how far outside of its mark a fresh file has its ring, and when it has the ring of a selection or a search too

    const MARGIN = 0.18, SCALE_RATIO = 1.12; // how far the view can move, and how much it can zoom, before the list is built again
    const MIN_FILE_PX = 2, MIN_CROWDED_PX = 1, MAX_FILES = 6000, MAX_FILE_PX = 11, MIN_AREA_PX = 24, CELL_PX = 5, MAX_LABELS = 220;
    const MIN_GROUPS_PX = 40, GROUP_PX = 7, MAX_GROUPS = 600, FIRST_GROUP_ID = -2000000000; // sums of a large folder
    const MAX_ORIGINS = 40, MAX_PULSES = 96, MAX_NODE_PULSES = 24, PULSE_MS = 900, SECOND_MS = 180, SAVED_MS = 900, SAVED_AGAIN_MS = 2000, CIRCLES_MS = PULSE_MS + SECOND_MS, AWAY_MS = 600, GOLDEN = Math.PI * (3 - Math.sqrt(5)), HIT_PX = 7, SHORTEST_PX = 12, HOLD_PX = 4;
    // Names of repositories: how far one is beside its circle, how much nearer it is to its own circle than to any other (less when it is there), and up
    // to which radius on the screen a circle has a small name (more when it has one already).
    const BESIDE_PX = 5, NEARER_PX = 6, STILL_NEARER_PX = 4, SMALL_PX = 14, STILL_SMALL_PX = 17, INSIDE = 4; // the number of the place in the circle
    const REST_MS = 300, REPLAY_REST_MS = 2000, REPLAY_MS = 4000, PAUSE_MS = 250, FADE_MS = 200, LIVE_FADE_MS = 600, LIVE_OFF_MS = 300, GONE_MS = 150, LEAST_ZOOM = 0.0002, NAMES_ZOOM = 1.6; // when the view rests after a zoom, and what a zoom is

    const GLIDE_MS = 600, MOST_PAIRS = 200000, UNSEEN_PX = 0.25; // how long the way to another place takes; folders of one repository that are compared on it in each frame: with more they are there at once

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
            nodes: columns({ id: I, x: F, y: F, r: F, style: B, heat: B, alpha: F, node: I, sign: B, isNew: B, level: F, was: F }, 2048),
            edges: columns({ id: I, from: I, to: I, x1: F, y1: F, x2: F, y2: F, style: B, alpha: F, level: F, was: F }, 1024),
            curves: columns({ id: I, from: I, to: I, x1: F, y1: F, cx: F, cy: F, x2: F, y2: F, style: B, alpha: F, level: F, was: F }, 128),
            rings: columns({ id: I, x: F, y: F, r: F, style: B, alpha: F }, 128),
            labels: columns({ id: I, x: F, y: F, offset: F, style: B, align: Int8Array, level: F, was: F }, MAX_LABELS),
            pulses: columns({ x: F, y: F, r: F, style: B, alpha: F, width: F }, MAX_PULSES)
        };
        list.labels.text = [];
        list.unnamed = [];
        list.nodes.under = 0;
        list.fade = 1;
        return {
            list: list, model: model, layout: layout, width: 0, height: 0, reach: 0, built: null, named: new Map(), left: new Map(), returns: Infinity, fadedAt: Infinity, dirty: true, seen: { model: -1, layout: -1 }, target: layout, rest: null, glide: null, sized: null, live: [], told: [], leaving: [], saved: new Map(), summary: null, levels: null, looks: null, spots: new Map(), sums: new Map(), shows: new Set(), forced: new Set(), small: new Set(), places: new Map(), shortNames: null, names: createNames(), chosen: null,
            state: { selected: -1, matches: [], step: -1, showAllDependencies: false, pending: new Map(), reducedDetail: false, isPlaying: false, lit: [], isAlone: false, isClean: false, hovered: -1, reducedMotion: false, edits: new Map(), statuses: new Map(), live: null, fresh: new Set(), freshSteps: [], covered: [] }
        };
    }

    /**
     * What the names of repositories remember. known: what decided about each of them the last time. unnamed: those that had none. heldAt, chosenAt: the zoom at
     * which the names that are there, and the others, were tested. zoom, at, zoomedAt: the last frame, and when the view last zoomed. isWaiting: until it rests. givenAt: when those that were not
     * there could get a place the last time.
     */
    function createNames() { return { known: new Map(), unnamed: new Set(), heldAt: 0, chosenAt: 0, zoom: 0, at: -Infinity, zoomedAt: -Infinity, step: -1, steppedAt: -Infinity, givenAt: -Infinity, isWaiting: false }; }

    /**
     * New data of the same context. The state that names nodes has to be set again: the numbers of nodes changed. `state`: what makes something stand out in
     * the new data (`lit`, `isAlone`, `edits`, `live`, `fresh`, `freshSteps` and `isClean`), as it is on the screen now. The next change goes on from there. The rings go; when each file had its
     * last one stays known.
     */
    function replace(scene, model, layout, state) {
        const rules = activity.model, was = scene.model, saved = new Map();
        scene.saved.forEach(function (at, node) {
            const now = rules.nodeAt(model, was.manifest.repositories[was.repoOf[node]].id, rules.pathOf(was, node));
            if (now >= 0) saved.set(now, at);
        });
        if (scene.glide) scene.rest = record(scene.layout);
        scene.glide = null;
        scene.model = model;
        scene.layout = scene.target = layout;
        scene.sized = null;
        scene.summary = null;
        scene.looks = null;
        scene.live = [];
        scene.told = [];
        scene.leaving = [];
        scene.saved = saved;
        scene.named = new Map();
        scene.left = new Map();
        scene.small = new Set();
        scene.places = new Map();
        scene.shortNames = null;
        scene.names = createNames();
        scene.spots = new Map();
        scene.sums = new Map();
        set(scene, Object.assign({ selected: -1, matches: [], step: -1, hovered: -1, lit: [], isAlone: false, edits: new Map(), live: null, fresh: new Set(), freshSteps: [], isClean: false }, state));
        scene.levels = null;
        relevel(scene, 0);
        scene.dirty = true;
    }

    /** `reach`: { left }, how many pixels the map goes on at the left of the picture. Without it the map ends with the picture. */
    function resize(scene, width, height, reach) {
        const left = reach ? reach.left : 0;
        if (scene.width === width && scene.height === height && scene.reach === left) return;
        scene.width = width;
        scene.height = height;
        scene.reach = left;
        scene.dirty = true;
    }

    /**
     * Changes any of: selected (node or -1), matches (nodes), step (the step that is active, or -1), showAllDependencies, pending (Map from repository id
     * to the number of uncommitted changes), reducedDetail (for slow machines), isPlaying
     * (commits follow each other, so the camera goes on soon), lit ([first, last] of the steps that stand out, `last` excluded, while everything else steps
     * back; [] for none), isAlone (it steps far back then, as in Live), hovered (the node under the pointer, or -1), reducedMotion (nothing fades), edits (Map from the file nodes with uncommitted changes to the number
     * of their kind in EDIT_KINDS: they look like that change, see `looksOf`), statuses (Map from repository id to 'Unknown' or 'TooMany', none for the other two states, when what is known of its uncommitted files is not all, or not of now),
     * live (the nodes where work is going on: with one of them everything
     * else steps far back; an empty Set when there is none, null when the map is not in Live), fresh (those of them that were changed just now: they have a ring and
     * their name), freshSteps (steps that arrived just now with many files: these stand out too, without a ring and a name for each), isClean (the map is at Now
     * and it is known that nothing is uncommitted: the clean look), covered (what lies over the picture, in pixels: left, top, right and bottom of each, one after the other).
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

    // The way to new places. The layout has the places where everything ends (`target`), at once. What is drawn goes there from where it was drawn last: `scene.layout` is a copy on the
    // way then, and everything here reads only that, so a name, a ring and a click are where the circle is. What is on the way is kept as how far it still is from its end,
    // which gets less: when the end itself moves, under the hand of the person, nothing jumps.
    // Two circles that do not cover each other before and after could do so on the way. They get smaller then as much as it takes, with everything in them. A new folder grows at its
    // place as far as the circle around it and its neighbours have room, and a new file is there when the edge of its folder has come by.

    /** Where everything is in a layout: what is needed to go on from there. */
    function record(layout) {
        const repositories = new Map(), count = layout.model.nodeCount;
        layout.repositories.forEach(function (a) {
            const folders = new Map();
            a.bubbles.forEach(function (n) {
                const b = layout.bubbles[n];
                if (!folders.has(b.folder)) folders.set(b.folder, []);
                folders.get(b.folder).push({ id: b.id, x: b.x, y: b.y, r: b.r, scale: b.scale, isNew: b.isNew === true });
            });
            repositories.set(a.id, { x: a.x, y: a.y, cx: a.cx, cy: a.cy, r: a.r, folders: folders });
        });
        return { layout: layout, model: layout.model, revision: layout.revision, repositories: repositories, x: layout.x.slice(0, count), y: layout.y.slice(0, count), has: layout.bubbleOf.slice(0, count), part: layout.part ? layout.part.slice(0, count) : null };
    }

    /**
     * After a change of the layout: everything goes to its new place from where it is on the screen. Without this call it is there at once. `held` and `selected`: a node, or -1, and `middle`: a point of the map.
     * The held file, or else what is selected when its middle is seen with `transform`, or else the repository at that point, stands still for the person: the result { x, y } says how far the camera has to go with it, at once. `isStill`:
     * nobody sees it, so nothing moves. Also with reduced motion everything is there at once. `target`: the places that it goes to from now on, when these are another object: a layout, or those of a moment
     * (`activity-moment.js`). `still`: a repository that stands still before all others, because the hand has just let it go.
     * `isStep`: only the moment is another one, and the places of the layout are still on their way.
     */
    function glide(scene, now, options) {
        const model = scene.model, was = scene.glide, from = was || !scene.rest && options.target ? record(scene.layout) : scene.rest, target = scene.target = options.target || scene.target;
        scene.glide = null;
        scene.layout = target;
        scene.rest = record(target);
        if (!from) return { x: 0, y: 0 };
        const numbers = from.model === model ? null : activity.model.mapNodes(model, from.model);
        /** The number that a node had, or -1. */
        function before(node) { return numbers ? numbers[node] : node < from.has.length ? node : -1; }
        const by = shiftFor(scene, from, before, options);
        function shifted(p) { return Object.assign({}, p, { x: p.x + by.x, y: p.y + by.y }); }
        shiftMarks(scene, shifted);
        if (scene.state.reducedMotion || options.isStill) return by;

        const areas = [], bubbles = new Array(target.bubbles.length), files = [], late = [];
        let isOther = false;
        function far(v) { const is = Math.abs(v) > 1e-3; isOther = isOther || is; return is; }
        target.repositories.forEach(function (a, r) {
            const s = from.repositories.get(a.id), here = new Set(a.bubbles.map(function (n) { return target.bubbles[n].id; })), moving = [], added = [];
            const area = s ? { x: s.x + by.x - a.x, y: s.y + by.y - a.y, cx: s.cx - a.cx, cy: s.cy - a.cy, r: s.r - a.r, reach: 0, active: [], isAtOnce: false, isStill: false } : { x: 0, y: 0, cx: 0, cy: 0, r: -a.r, reach: 0, active: [], isAtOnce: false, isStill: false };
            let isLess = false, isStill = true;
            function differs(v) { const is = far(v); if (is) isStill = false; return is; }
            /** What the bubble was: in the same layout it has its number, and else it is the nearest one of its folder. */
            function bubbleBefore(b) {
                const folder = s ? before(b.folder) : -1, left = (folder >= 0 && s.folders.get(folder) || []).filter(function (w) { return !w.isFound; });
                const own = numbers ? [] : left.filter(function (w) { return w.id === b.id; }), all = own.length > 0 ? own : left.filter(function (w) { return numbers || !here.has(w.id); });
                function away(w) { return Math.hypot(w.x - s.x - b.x + a.x, w.y - s.y - b.y + a.y); }
                const was = all.reduce(function (best, w) { return best && away(best) <= away(w) ? best : w; }, undefined);
                if (was) was.isFound = true;
                return was;
            }
            [area.x, area.y, area.cx, area.cy, area.r].forEach(differs);
            a.bubbles.forEach(function (n) {
                const b = target.bubbles[n], was = bubbleBefore(b), way = bubbles[n] = was ? { x: was.x - s.x - b.x + a.x, y: was.y - s.y - b.y + a.y, r: was.r - b.r, scale: was.scale - b.scale, isNew: was.isNew || was.r === 0, files: 0 } : { x: 0, y: 0, r: -b.r, scale: 0, isNew: true, files: 0 };
                const isMoved = [way.x, way.y].map(differs).indexOf(true) >= 0;
                differs(way.r);
                if (way.isNew) added.push(n); else if (isMoved) moving.push(n); else if (way.r > 0) isLess = true;
            });
            area.active = moving.length > 0 || isLess ? moving.concat(added) : [];
            if (area.active.length * a.bubbles.length > MOST_PAIRS) {
                area.active = [];
                area.isAtOnce = true;
                a.bubbles.forEach(function (n) { bubbles[n] = { x: 0, y: 0, r: 0, scale: 0, isNew: false, files: 0 }; });
            }
            area.isStill = isStill;
            areas.push(area);
            // A folder that is not there any more goes softly.
            if (s) s.folders.forEach(function (all) { all.forEach(function (b) { if (!b.isFound && b.r > 0 && scene.leaving.length < MAX_PULSES) scene.leaving.push(shifted({ x: b.x, y: b.y, r: b.r, net: 0, start: null })); }); });
        });
        const way = scene.glide = { start: now, since: options.isStep && was && !was.isSizes ? was.since : now, areas: areas, bubbles: bubbles, files: [], late: [], filled: target.filled, revision: target.revision, shown: null };
        // The layout changes what it has in place: everything that `record` reads is a copy.
        way.shown = Object.assign({}, target, {
            bubbleOf: target.bubbleOf.slice(), x: new Float64Array(target.x.length), y: new Float64Array(target.y.length), part: null, revision: 0,
            repositories: target.repositories.map(function (a) { return Object.assign({}, a, { bubbles: a.bubbles.slice() }); }), bubbles: target.bubbles.map(function (b, n) { return Object.assign({}, b, { isNew: !!bubbles[n] && bubbles[n].isNew }); })
        });
        place(scene, 0);
        // The files: how far each is from where its folder takes it.
        target.repositories.forEach(function (a, r) {
            if (areas[r].isAtOnce) return;
            a.bubbles.forEach(function (n) {
                target.bubbles[n].files.forEach(function (node) {
                    const was = before(node), isThere = was >= 0 && from.has[was] >= 0;
                    if ((!isThere || from.part && from.part[was] < 1) && bubbles[n].r < 0) late.push(node);
                    if (!isThere || from.part && from.part[was] === 0) return; // one that nobody saw is at its place
                    const x = from.x[was] + by.x - way.shown.x[node], y = from.y[was] + by.y - way.shown.y[node];
                    if (!far(x) && !far(y)) return;
                    files.push({ node: node, x: x, y: y });
                    areas[r].isStill = false;
                    bubbles[n].files = Math.max(bubbles[n].files, Math.hypot(x, y));
                });
                areas[r].reach = Math.max(areas[r].reach, Math.hypot(bubbles[n].x, bubbles[n].y) + Math.abs(bubbles[n].r) + bubbles[n].files);
            });
        });
        if (!isOther) { scene.glide = null; return by; }
        way.files = files;
        way.late = late;
        if (late.length > 0) way.shown.part = new Float32Array(target.x.length).fill(1);
        place(scene, 0);
        scene.layout = way.shown;
        return by;
    }

    /** What is not a part of the places goes with the camera. */
    function shiftMarks(scene, shifted) {
        scene.leaving = scene.leaving.map(shifted);
        if (scene.levels) scene.levels.ended = new Map(Array.from(scene.levels.ended, function (e) { return [e[0], shifted(e[1])]; }));
        scene.live.forEach(function (p) { if (p.spot) p.spot = shifted(p.spot); });
    }

    /**
     * The same after a step through the history (`activity-moment.js`). The circles get another size and go nearer to each other or farther apart, and in a repository everything stays where it
     * is: that is much less to do, and a step can be shown for 30 ms only. Each one begins at what is on the screen, so they run into each other. `options`: those of `glide`, with
     * `target`. Null, and nothing is changed, when more than that is different: then it is the work of `glide`. So it is while the places of a layout
     * that changed are still on their way; but not for longer than that way takes, or steps that follow each other would keep it up.
     */
    function glideSizes(scene, now, options) {
        const was = scene.glide, from = scene.layout, target = options.target, rules = activity.layout, model = scene.model;
        if (was && !was.isSizes && now - was.since < GLIDE_MS || from.model !== model || from.filled !== target.filled || from.bubbles.length !== target.bubbles.length || from.repositories.length !== target.repositories.length) return null;
        function shiftOfArea(r) { const a = target.repositories[r], b = from.repositories[r]; return { x: a.x - b.x, y: a.y - b.y }; }
        function shift() {
            const own = options.selected >= 0 ? rules.placeOf(from, options.selected) : null, p = options.middle;
            if (options.held >= 0 && model.isFile[options.held] && from.bubbleOf[options.held] >= 0) return shiftOfArea(model.repoOf[options.held]);
            if (own && options.selected < model.repoCount) { const a = from.repositories[options.selected]; own.x = a.x + a.cx; own.y = a.y + a.cy; }
            if (own && isSeen(scene, options.transform, own.x, own.y)) return shiftOfArea(model.repoOf[options.selected]);
            const r = p ? from.repositories.findIndex(function (a) { return Math.hypot(p.x - a.x - a.cx, p.y - a.y - a.cy) <= a.r; }) : -1;
            return r >= 0 ? shiftOfArea(r) : { x: 0, y: 0 };
        }
        const by = shift(), known = scene.sized, late = [], isNew = new Uint8Array(target.bubbles.length), sizes = new Float64Array(target.bubbles.length);
        scene.target = target;
        scene.glide = null;
        scene.layout = target;
        shiftMarks(scene, function (p) { return Object.assign({}, p, { x: p.x + by.x, y: p.y + by.y }); });
        scene.rest = null;
        if (scene.state.reducedMotion || options.isStill) { scene.rest = record(target); return by; }
        let most = 0;
        const least = Math.max(1e-3, UNSEEN_PX / options.transform.k), areas = target.repositories.map(function (a, r) {
            const s = from.repositories[r], area = { x: s.x + by.x - a.x, y: s.y + by.y - a.y, cx: s.cx - a.cx, cy: s.cy - a.cy, r: s.r - a.r, reach: 0, isPlaced: false };
            let way = Math.hypot(area.x + area.cx, area.y + area.cy) + Math.hypot(area.x, area.y) + Math.abs(area.r);
            a.bubbles.forEach(function (n) {
                const b = target.bubbles[n], before = from.bubbles[n];
                sizes[n] = b.r > 0 ? before.r - b.r : 0; // what has no file any more is not drawn at once, as its files
                if (b.r > 0 && before.r === 0 || before.isNew && sizes[n] < 0) isNew[n] = 1;
                area.reach = Math.max(area.reach, Math.abs(sizes[n]));
                if (!(sizes[n] < 0) || !from.part) return;
                for (let slot = 0; slot < b.files.length; slot++) { const node = b.files[slot]; if (node >= 0 && from.part[node] < 1 && (!target.part || target.part[node] > 0)) late.push(node); }
            });
            way += area.reach;
            // So little that nobody can see it: it is there at once. On a large map most circles go that far only with one commit.
            area.isStill = way < least;
            if (!area.isStill) { most = Math.max(most, way); return area; }
            a.bubbles.forEach(function (n) { sizes[n] = 0; });
            return Object.assign(area, { x: 0, y: 0, cx: 0, cy: 0, r: 0, reach: 0 });
        });
        if (most === 0) { scene.rest = record(target); return by; }
        // The copy on the way is kept for the next step. The layout changes what it has in place: everything that `record` reads is its own.
        const shown = known && known.of === target.bubbleOf && known.places.filled === target.filled ? known.places : Object.assign({}, target, {
            bubbleOf: target.bubbleOf.slice(), x: new Float64Array(target.x.length), y: new Float64Array(target.y.length), part: new Float32Array(target.x.length), revision: 0,
            repositories: target.repositories.map(function (a) { return Object.assign({}, a, { bubbles: a.bubbles.slice() }); }), bubbles: target.bubbles.map(function (b) { return Object.assign({}, b); })
        });
        if (target.part) shown.part.set(target.part); else shown.part.fill(1);
        scene.sized = { of: target.bubbleOf, places: shown };
        scene.glide = { isSizes: true, start: now, areas: areas, sizes: sizes, isNew: isNew, late: late, most: most, filled: target.filled, revision: target.revision, shown: shown };
        placeSizes(scene, 0);
        scene.layout = shown;
        return by;
    }

    /** The places of such a movement: `s` as for `place`. */
    function placeSizes(scene, s) {
        const way = scene.glide, target = scene.target, shown = way.shown, u = 1 - s, RIM = activity.layout.RIM, circles = circlesAt(scene, s), isOther = way.revision !== target.revision; // the hand moves something
        const fromX = target.x, fromY = target.y, toX = shown.x, toY = shown.y;
        way.revision = target.revision;
        target.repositories.forEach(function (a, r) {
            const o = way.areas[r], c = circles[r], area = shown.repositories[r], isWhole = c.part === 1;
            if (o.isStill && o.isPlaced && !isOther && isWhole && !o.wasLess) return;
            o.isPlaced = true;
            o.wasLess = !isWhole;
            area.cx = c.cx;
            area.cy = c.cy;
            area.x = c.x - c.cx;
            area.y = c.y - c.cy;
            area.r = c.r * c.part;
            area.reach = a.reach + Math.abs(o.r) + Math.hypot(o.cx, o.cy) + o.reach * u;
            for (let i = 0; i < a.bubbles.length; i++) {
                const n = a.bubbles[i], b = target.bubbles[n], own = shown.bubbles[n], x = area.x + b.x - a.x, y = area.y + b.y - a.y;
                let size = Math.max(0, b.r + way.sizes[n] * u);
                own.isNew = way.isNew[n] === 1;
                // One that a person moved out of the circle does not wait for it.
                if (own.isNew && Math.hypot(b.x - a.x - a.cx, b.y - a.y - a.cy) + b.r <= a.r - RIM + 0.01) size = Math.max(0, Math.min(size, c.r - RIM - Math.hypot(x - c.x, y - c.y)));
                own.x = c.x + (x - c.x) * c.part;
                own.y = c.y + (y - c.y) * c.part;
                own.r = size * c.part;
                own.scale = b.scale * c.part;
                own.reach = b.reach + Math.abs(way.sizes[n]) * u;
                if (b.r === 0 && way.sizes[n] === 0) continue; // nothing in it is there, before and after: its files stand anywhere
                const files = b.files, part = c.part, dx = own.x - b.x * part, dy = own.y - b.y * part;
                for (let slot = 0; slot < files.length; slot++) {
                    const node = files[slot];
                    if (!(node >= 0)) continue;
                    toX[node] = fromX[node] * part + dx;
                    toY[node] = fromY[node] * part + dy;
                }
            }
        });
        showLate(scene);
        shown.revision = -1 - (-shown.revision + 1) % 1e9;
    }

    /** A file that is new on the map is there when the edge of its folder has come by. */
    function showLate(scene) {
        const way = scene.glide, shown = way.shown;
        way.late.forEach(function (node) {
            const b = shown.bubbles[shown.bubbleOf[node]], r = activity.layout.FILE_R * b.scale;
            shown.part[node] = r > 0 ? Math.max(0, Math.min(1, (b.r - Math.hypot(shown.x[node] - b.x, shown.y[node] - b.y)) / r)) : 0;
        });
    }

    /** Whether a point of the map is in the picture, where nothing covers it. */
    function isSeen(scene, t, x, y) {
        const px = x * t.k + t.x, py = y * t.k + t.y, covered = scene.state.covered;
        for (let i = 0; i < covered.length; i += 4) if (px >= covered[i] && px <= covered[i + 2] && py >= covered[i + 1] && py <= covered[i + 3]) return false;
        return px >= 0 && px <= scene.width && py >= 0 && py <= scene.height;
    }

    /** How far this node goes, or null when its middle was not seen, or it had no place. A folder is its bubble. */
    function shiftOf(scene, from, before, node, transform) {
        const model = scene.model, at = activity.layout.placeOf(scene.target, node), area = scene.target.repositories[model.repoOf[node]], had = from.repositories.get(area.id);
        function shift(was, x, y, is) { return isSeen(scene, transform, x, y) ? { x: is.x - was.x, y: is.y - was.y } : null; }
        if (!at || !had) return null;
        if (node < model.repoCount) return shift(had, had.x + had.cx, had.y + had.cy, area);
        if (model.isFile[node]) { const n = before(node); return n >= 0 && from.has[n] >= 0 ? shift({ x: from.x[n], y: from.y[n] }, from.x[n], from.y[n], at) : null; }
        const bubble = scene.target.bubbles[at.bubble], was = (had.folders.get(before(bubble.folder)) || []).find(function (b) { return b.id === bubble.id; });
        return was ? shift(was, was.x, was.y, at) : null;
    }

    /** How far what has to stand still goes. */
    function shiftFor(scene, from, before, options) {
        const still = options.still >= 0 ? from.repositories.get(scene.target.repositories[options.still].id) : null, to = still ? scene.target.repositories[options.still] : null;
        if (still) return { x: to.x - still.x, y: to.y - still.y };
        const held = options.held >= 0 ? before(options.held) : -1, at = held >= 0 && from.has[held] >= 0 ? activity.layout.placeOf(scene.target, options.held) : null, p = options.middle;
        if (at && scene.model.isFile[options.held]) return { x: at.x - from.x[held], y: at.y - from.y[held] };
        const own = options.selected >= 0 ? shiftOf(scene, from, before, options.selected, options.transform) : null;
        if (own) return own;
        for (const a of p ? scene.target.repositories : []) {
            const s = from.repositories.get(a.id);
            if (s && Math.hypot(p.x - s.x - s.cx, p.y - s.y - s.cy) <= s.r) return { x: a.x - s.x, y: a.y - s.y };
        }
        return { x: 0, y: 0 };
    }

    /**
     * How much of their size two circles can have. Those that cover each other before or after, because a person laid them so, do so on the way as well.
     * p, q: { x, y, r } now. a, b: how far these were from the end when it began. `s` as for `place`.
     */
    function share(p, q, a, b, s) {
        const both = p.r + q.r, d = Math.hypot(p.x - q.x, p.y - q.y), u = 1 - s;
        if (both <= d || both === 0) return 1;
        const end = Math.hypot(p.x - a.x * u - q.x + b.x * u, p.y - a.y * u - q.y + b.y * u), start = Math.hypot(p.x + a.x * s - q.x - b.x * s, p.y + a.y * s - q.y - b.y * s);
        const over = u * Math.max(0, both + (a.r + b.r) * s - start) + s * Math.max(0, both - (a.r + b.r) * u - end);
        return Math.min(1, (d + over) / both);
    }

    /** The circles of the repositories on the way, with the `part` of its size that each can have. */
    function circlesAt(scene, s) {
        const way = scene.glide, u = 1 - s;
        const circles = scene.target.repositories.map(function (a, r) { const o = way.areas[r], cx = a.cx + o.cx * u, cy = a.cy + o.cy * u; return { x: a.x + o.x * u + cx, y: a.y + o.y * u + cy, cx: cx, cy: cy, r: Math.max(0, a.r + o.r * u), part: 1, way: { x: o.x + o.cx, y: o.y + o.cy, r: o.r } }; });
        const all = new Float64Array(3 * circles.length);
        circles.forEach(function (p, i) { all.set([p.x, p.y, p.r], 3 * i); });
        circles.forEach(function (p, i) {
            for (let j = i + 1; j < circles.length; j++) {
                const both = p.r + all[3 * j + 2], dx = p.x - all[3 * j], dy = p.y - all[3 * j + 1];
                if (dx >= both || -dx >= both || dx * dx + dy * dy >= both * both) continue;
                const q = circles[j];
                const part = share(p, q, p.way, q.way, s);
                p.part = Math.min(p.part, part);
                q.part = Math.min(q.part, part);
            }
        });
        return circles;
    }

    /** The places at this moment: `s` from 0, where it began, to 1. */
    function place(scene, s) {
        const way = scene.glide, target = scene.target, shown = way.shown, u = 1 - s, RIM = activity.layout.RIM, circles = circlesAt(scene, s);
        target.repositories.forEach(function (a, r) {
            const o = way.areas[r], c = circles[r], area = shown.repositories[r], inside = new Map();
            if (o.isStill && s > 0 && c.part === 1 && way.revision === target.revision && !o.wasLess) return;
            o.wasLess = c.part < 1;
            area.cx = c.cx;
            area.cy = c.cy;
            area.x = c.x - c.cx;
            area.y = c.y - c.cy;
            area.r = c.r * c.part;
            area.reach = a.reach + Math.abs(o.r) + Math.hypot(o.cx, o.cy) + o.reach * u;
            a.bubbles.forEach(function (n) {
                const b = target.bubbles[n], w = way.bubbles[n], x = b.x - a.x + w.x * u, y = b.y - a.y + w.y * u, one = { x: x, y: y, r: Math.max(0, b.r + w.r * u), part: 1, way: w };
                // One that a person moved out of the circle does not wait for it.
                if (w.isNew && Math.hypot(b.x - a.x - a.cx, b.y - a.y - a.cy) + b.r <= a.r - RIM + 0.01) one.r = Math.max(0, Math.min(one.r, c.r - RIM - Math.hypot(x - c.cx, y - c.cy)));
                inside.set(n, one);
            });
            o.active.forEach(function (n) {
                const p = inside.get(n);
                if (!p.way.isNew) inside.forEach(function (q) { if (q === p || q.way.isNew) return; const part = share(p, q, p.way, q.way, s); p.part = Math.min(p.part, part); q.part = Math.min(q.part, part); });
            });
            o.active.forEach(function (n) {
                const p = inside.get(n);
                if (p.way.isNew) inside.forEach(function (q) { if (q !== p) p.r = Math.min(p.r, Math.max(0, share(p, q, p.way, q.way, s) < 1 ? Math.hypot(p.x - q.x, p.y - q.y) - q.r * q.part : p.r)); });
            });
            inside.forEach(function (p, n) {
                const b = target.bubbles[n], own = shown.bubbles[n], part = c.part * p.part;
                own.x = c.x + (p.x - c.cx) * c.part;
                own.y = c.y + (p.y - c.cy) * c.part;
                own.r = p.r * part;
                own.scale = (b.scale + p.way.scale * u) * part;
                own.reach = b.reach + Math.abs(p.way.r) + p.way.files * u;
                b.files.forEach(function (node) {
                    shown.x[node] = own.x + (target.x[node] - b.x) * part;
                    shown.y[node] = own.y + (target.y[node] - b.y) * part;
                });
            });
        });
        way.files.forEach(function (f) { shown.x[f.node] += f.x * u; shown.y[f.node] += f.y * u; });
        showLate(scene);
        shown.revision = -1 - (-shown.revision + 1) % 1e9; // no layout has such a number, so each picture is another one
    }

    /** What is on its way goes on, and ends. `k`: the zoom. The last bit of a way that nobody can see is left out: a picture is not built again for it. */
    function goOn(scene, now, k) {
        const way = scene.glide, target = scene.target;
        if (way) {
            const t = Math.max(0, now - way.start) / GLIDE_MS, u = Math.pow(1 - Math.min(1, t), 3);
            if (t >= 1 || scene.state.reducedMotion || way.filled !== target.filled || way.isSizes && way.most * u * k < UNSEEN_PX) { scene.glide = null; scene.layout = target; } else if (way.isSizes) placeSizes(scene, 1 - u); else place(scene, 1 - u);
            if (!way.isSizes) scene.names.zoomedAt = now; // as with a zoom, the names that are there stay and the others wait until it rests
        }
        if (!scene.glide && !(scene.rest && scene.rest.layout === target && scene.rest.revision === target.revision)) scene.rest = record(target);
    }

    /** Files without a commit that were thrown away: the marks they have on the screen go softly. */
    function discard(scene, thrown) {
        const nodes = scene.list.nodes, gone = new Set(thrown);
        for (let i = nodes.under; i < nodes.count && gone.size > 0 && !scene.state.reducedMotion; i++) {
            if (gone.has(nodes.node[i]) && scene.leaving.length < MAX_PULSES) scene.leaving.push({ x: nodes.x[i], y: nodes.y[i], r: nodes.r[i], net: nodes.style[i] - FILE, start: null });
        }
    }

    // What stands out. While something is lit, everything else steps back a little, and in Live, while something is worked on, far. At Now with nothing uncommitted the whole
    // map steps back (the clean look).

    /** How much of its own color a mark keeps at the levels 0 to 3; the rest is that of the background. */
    const STRENGTHS = [1, 0.7, 0.55, 0.25];
    /** The same in the clean look: for the circles of the repositories, and for everything else. These two values can be changed here alone, each to one from 0.25 to 1. */
    const CLEAN = { repository: 0.7, rest: 0.4 };
    /** The level at which a mark has this strength, which is from the last one of STRENGTHS to the first. */
    function levelOf(strength) {
        const i = STRENGTHS.findIndex(function (s) { return s <= strength; });
        return Math.fround(i < 0 ? STRENGTHS.length - 1 : i === 0 ? 0 : i - (strength - STRENGTHS[i]) / (STRENGTHS[i - 1] - STRENGTHS[i]));
    }

    const LIGHTS = new Set(['lit', 'isAlone', 'selected', 'matches', 'hovered', 'live', 'fresh', 'freshSteps', 'isClean']); // the state it depends on

    /**
     * to: for every node 0 when it stands out, 1 for another one of a repository that has something lit, 2 for one of another repository. In the dark (Live, and
     * something is worked on, or `isAlone` with a commit) 1 is the way to what stands out, 2 a repository without any of it and 3 everything else. The clean look is such a dark with
     * less of it: in place of 2 and 3 it has the levels of CLEAN. arrows: the same for the dependencies of each
     * repository, of which the brighter end counts. sums: the same for the one mark of a small repository, which is as dark as its files when nothing in it stands out. names: the same for the names, of which
     * none is weaker than at the level 2 in the clean look: there that of a repository can still be read. smallNames: for the small names of the repositories. In the dark these do not step
     * back: they are as quiet as a large one that does, and weaker nobody could read them. shining: in the dark, the nodes that stand out themselves: a mark that stands for one of them does so
     * too. working: those of them that look like work, in the clean look only what is fresh and a commit that is played, and not what a person looks for.
     */
    function levelsOf(scene) {
        const model = scene.model, state = scene.state, first = state.lit[0], last = Math.min(state.lit[1], model.stepCount), levels = new Float32Array(model.nodeCount), arrows = new Float32Array(model.repoCount), sums = new Float32Array(model.repoCount);
        const isLit = first < last, isAlone = state.live === null && state.isAlone && isLit, isDark = isAlone || state.isClean || state.live !== null && (isLit || state.live.size > 0), circle = state.isClean ? levelOf(CLEAN.repository) : 2, rest = state.isClean ? levelOf(CLEAN.rest) : 3, shining = new Set(), working = state.isClean ? new Set() : shining, touched = new Uint8Array(model.repoCount), way = isDark ? 1 : 0, found = { to: levels, arrows: arrows, sums: sums, names: levels, smallNames: levels.subarray(0, model.repoCount), shining: shining, working: working, isDark: isDark };
        if (!isLit && !isDark) return found;
        if (isDark) { levels.fill(rest); levels.fill(circle, 0, model.repoCount); arrows.fill(rest); } else {
            const repositories = new Uint8Array(model.repoCount).fill(2);
            for (let s = first; s < last; s++) repositories[model.stepRepo[s]] = 1;
            for (let id = 0; id < levels.length; id++) levels[id] = repositories[model.repoOf[id]];
        }
        /** The node and the way to it. */
        function light(node) {
            if (isDark) shining.add(node);
            touched[model.repoOf[node]] = 1;
            levels[node] = 0;
            for (let id = model.parent[node]; id >= 0 && levels[id] > way; id = model.parent[id]) levels[id] = way;
        }
        function work(node) { working.add(node); light(node); }
        function done() {
            for (let r = 0; r < sums.length; r++) sums[r] = isDark && touched[r] === 0 ? rest : levels[r];
            if (state.isClean) found.names = levels.map(function (level) { return Math.min(level, 2); });
            if (isDark) found.smallNames = new Float32Array(model.repoCount);
            return found;
        }
        function lightFilesOf(s) {
            for (let e = model.stepFirstEvent[s]; e < model.stepFirstEvent[s + 1]; e++) {
                work(model.eventNode[e]);
                if (model.eventKind[e] === activity.model.KIND.renamed) work(model.eventFrom[e]);
            }
        }
        for (let s = first; s < last; s++) {
            // Alone a commit has its files, and its repository is only the way to them.
            if (isAlone) { levels[model.stepRepo[s]] = way; touched[model.stepRepo[s]] = 1; } else { work(model.stepRepo[s]); arrows[model.stepRepo[s]] = 0; }
            lightFilesOf(s);
        }
        state.matches.forEach(light);
        if (isDark) { if (state.live) state.live.forEach(work); state.freshSteps.forEach(lightFilesOf); }
        if (state.hovered >= 0) { levels[state.hovered] = 0; if (state.hovered < model.repoCount) touched[state.hovered] = 1; } // the way to it is not under the pointer
        if (state.selected < 0) return done();
        // What is selected, with everything in it, and the circles that its dependencies lead to.
        const inside = new Uint8Array(levels.length), own = model.repoOf[state.selected];
        light(state.selected);
        arrows[own] = 0;
        inside[state.selected] = 1;
        for (let id = Math.max(model.repoCount, state.selected + 1); id < levels.length; id++) if (inside[model.parent[id]]) { inside[id] = 1; levels[id] = 0; }
        model.manifest.repositories.forEach(function (repository, from) {
            repository.dependsOn.forEach(function (id) { const to = model.repoOfId.get(id); if (to !== undefined && (from === own || to === own)) { levels[from] = levels[to] = 0; touched[from] = touched[to] = 1; } });
        });
        return done();
    }

    /** How far the change is at this time, from 0 to 1. */
    function fadeAt(scene, now) {
        const t = scene.levels ? (now - scene.levels.start) / scene.levels.duration : 1;
        return t >= 0 && t < 1 ? t * t * (3 - 2 * t) : 1;
    }

    /**
     * The levels after a change of the state. One that comes while another is on its way goes on from what is on the screen. from, fromArrows, fromSums, fromNames, fromSmallNames: the levels before it.
     * before: what shone then. ended: where the files were that are not fresh any more. Their rings and names go with the same fade.
     */
    function relevel(scene, now) {
        const old = scene.levels, count = scene.model.nodeCount, state = scene.state;
        if (old && !old.isOld && old.to.length === count) return;
        const next = Object.assign(levelsOf(scene), { live: state.live, fresh: state.fresh, freshSteps: state.freshSteps, isAlone: state.isAlone, isClean: state.isClean, isOld: false });
        if (!old) { scene.levels = Object.assign(next, { from: new Float32Array(next.to), fromArrows: new Float32Array(next.arrows), fromSums: new Float32Array(next.sums), fromNames: new Float32Array(next.names), fromSmallNames: next.smallNames, before: new Set(), ended: new Map(), start: -Infinity, duration: FADE_MS }); return; }
        const ended = old.fresh === next.fresh ? [] : Array.from(old.fresh).filter(function (node) { return !next.fresh.has(node); });
        const isSwitched = old.live !== next.live || old.isClean !== next.isClean || old.freshSteps !== next.freshSteps, isOther = ended.length > 0 || isOtherLevel(old.to, next.to) || isOtherLevel(old.arrows, next.arrows) || isOtherLevel(old.sums, next.sums);
        if (!isOther && old.to.length === count) { Object.assign(old, { live: next.live, fresh: next.fresh, freshSteps: next.freshSteps, isAlone: next.isAlone, isClean: next.isClean, names: next.names === next.to ? old.to : next.names, smallNames: next.smallNames, shining: next.shining, working: next.working, isDark: next.isDark, isOld: false }); return; }
        const t = fadeAt(scene, now);
        next.from = onScreen(old.from, old.to, next.to, t);
        next.fromArrows = onScreen(old.fromArrows, old.arrows, next.arrows, t);
        next.fromSums = onScreen(old.fromSums, old.sums, next.sums, t);
        // They have levels of their own only where these are others.
        next.fromNames = old.names === old.to && next.names === next.to && (t === 1 || old.fromNames === old.from) ? next.from : onScreen(old.fromNames, old.names, next.names, t);
        next.fromSmallNames = onScreen(old.fromSmallNames, old.smallNames, next.smallNames, t);
        next.before = t === 1 ? old.shining : new Set([...old.shining, ...old.before]);
        next.ended = new Map(ended.filter(function (node) { return scene.spots.has(node); }).map(function (node) { return [node, scene.spots.get(node)]; }));
        next.start = state.reducedMotion || !isOther && t === 1 ? -Infinity : now;
        next.duration = isSwitched && next.live === null ? LIVE_OFF_MS : isSwitched || ended.length > 0 ? LIVE_FADE_MS : old.isAlone !== next.isAlone ? LIVE_OFF_MS : FADE_MS;
        scene.levels = next;
    }

    function isOtherLevel(before, to) {
        const both = Math.min(before.length, to.length);
        for (let i = 0; i < both; i++) if (to[i] !== before[i]) return true;
        return false;
    }

    /** What is between two levels at the share `t` of the way. What was not there before begins with the new one. */
    function onScreen(from, before, to, t) {
        const now = new Float32Array(to), both = Math.min(before.length, to.length);
        for (let i = 0; i < both; i++) now[i] = t === 1 ? before[i] : from[i] + (before[i] - from[i]) * t;
        return now;
    }

    function isSame(a, b) {
        if (a instanceof Map && b instanceof Map) return a.size === b.size && Array.from(b).every(function (e) { return a.has(e[0]) && a.get(e[0]) === e[1]; });
        if (a instanceof Set && b instanceof Set) return a.size === b.size && Array.from(b).every(function (e) { return a.has(e); });
        if (Array.isArray(a) && Array.isArray(b)) return a.length === b.length && b.every(function (e, i) { return a[i] === e; });
        return a === b;
    }

    // The looks of a file by what was done to it: { net, sign }, as if that was all that ever happened to it.
    const LOOKS = { A: { net: 1, sign: 0 }, M: { net: 2, sign: 0 }, D: { net: 3, sign: 0 }, R: { net: 1, sign: 1 }, C: { net: 1, sign: 2 }, T: { net: 2, sign: 3 }, U: { net: 3, sign: 4 } };
    /** By the number of an M.KIND, which is that of an uncommitted change too (EDIT_KINDS). */
    function lookOf(kind) { return LOOKS[EDIT_KINDS[kind]]; }

    /**
     * What is shown in place of the state since the start of the branch: the uncommitted changes, or with `isAlone` what the shown commit did. Null when it is that state.
     * { files, above, bubbles }: files: the look of each of these files; above: for each folder and repository around them, and bubbles: for each bubble that holds them, how many there are of each net state.
     * Of commits that stand out together each file has what the newest did, as in the outline.
     */
    function looksOf(scene) {
        const model = scene.model, state = scene.state, rules = activity.model, files = new Map(), above = new Map(), bubbles = new Map();
        function count(all, key, net, more) { if (!all.has(key)) all.set(key, new Int32Array(rules.NETS)); all.get(key)[net] += more; }
        function countAbove(folder, net, more) { for (let id = folder; id >= 0; id = model.parent[id]) count(above, id, net, more); }
        if (state.edits.size > 0) state.edits.forEach(function (kind, node) { files.set(node, lookOf(kind)); });
        else if (state.isAlone && state.live === null) {
            for (let e = model.stepFirstEvent[state.lit[0]]; e < model.stepFirstEvent[Math.min(state.lit[1], model.stepCount)]; e++) {
                const node = model.eventNode[e], from = model.eventFrom[e];
                if (model.eventKind[e] === rules.KIND.renamed && model.net[from] !== 0) files.set(from, LOOKS.D);
                if (model.net[node] !== 0) files.set(node, lookOf(model.eventKind[e])); // else its commit is not shown yet
            }
        }
        if (files.size === 0) return null;
        files.forEach(function (look, node) { countAbove(model.parent[node], look.net, 1); count(bubbles, scene.layout.bubbleOf[node], look.net, 1); });
        return { files: files, above: above, bubbles: bubbles };
    }

    /** The net state that most of the files have, 0 when there are none. */
    function mostOf(nets) { return nets ? nets.indexOf(Math.max.apply(null, nets)) : 0; }

    function partId(layout, number, part) { return -1 - (layout.bubbles[number].id * 3 + part); }
    const HUB = 0, WHOLE = 1, SUM = 2;
    function idOfBubble(scene, number) { const b = scene.layout.bubbles[number]; return b.first && b.folder < scene.model.repoCount ? b.folder : partId(scene.layout, number, HUB); }

    /** The files of each bubble by net state, and their events. After a step only the bubbles are touched whose files it changed. */
    function summarize(scene) {
        const model = scene.model, layout = scene.layout, bubbles = layout.bubbles, nets = activity.model.NETS, changes = model.changes, known = scene.summary;
        if (known && known.bubbleOf === scene.target.bubbleOf && known.filled === layout.filled && known.changes === changes) {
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
        const s = { bubbleOf: scene.target.bubbleOf, filled: layout.filled, changes: changes, read: changes.node.length, totals: new Int32Array(bubbles.length * nets), touched: new Int32Array(bubbles.length), events: new Int32Array(bubbles.length) };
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

    /** `shown`: the repository of the shown commit, or -1. One circle has one line: that of the selection goes before the others. */
    function areaStyle(scene, r, shown) {
        if (r === scene.state.selected) return AREA_SELECTED;
        const info = scene.model.manifest.repositories[r];
        if (info.state === 'Failed' || info.coverage === 'Unavailable') return AREA_UNAVAILABLE;
        if (info.state === 'Missing' || info.state === 'Loading') return AREA_LOADING;
        if (info.state === 'Stale' || info.state === 'Deferred') return AREA_STALE;
        return r === shown ? AREA_ACTIVE : AREA;
    }

    function build(scene, transform, now) {
        const model = scene.model, layout = scene.layout, list = scene.list, state = scene.state, k = transform.k, rules = activity.model, places = activity.layout;
        const pictureLeft = (-transform.x - scene.width * MARGIN) / k; // where the view begins without the reach
        const view = {
            left: (-transform.x - scene.reach - scene.width * MARGIN) / k, right: (-transform.x + scene.width * (1 + MARGIN)) / k,
            top: (-transform.y - scene.height * MARGIN) / k, bottom: (-transform.y + scene.height * (1 + MARGIN)) / k, k: k
        };
        const nodes = list.nodes, edges = list.edges, summary = summarize(scene);
        relevel(scene, now);
        const looks = scene.looks = looksOf(scene);
        /** What kind of change a folder or a repository, and a bubble by its number, stands for. How many files a repository with too many changed, and how, nobody knows. */
        function changeOf(node) { return looks && mostOf(looks.above.get(node)) || (node < model.repoCount && state.statuses.get(layout.repositories[node].id) === 'TooMany' ? 0 : rules.mainChange(model, node)); }
        function changeIn(n) { return looks && mostOf(looks.bubbles.get(n)) || mainOf(summary, n); }
        const level = scene.levels.to, was = scene.levels.from;
        nodes.count = edges.count = list.curves.count = list.rings.count = list.labels.count = 0;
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
        const bright = brightMarks(scene), working = scene.levels.working === scene.levels.shining ? bright : brightMarks(scene, scene.levels.working), spots = scene.spots = new Map(), sums = scene.sums = new Map(), watched = new Set(state.edits.keys());
        if (state.live) state.live.forEach(function (node) { watched.add(node); });
        /** The levels of a mark that stands for what is in the bubble `n`, or in a repository with -1 - r: as bright as the brightest of that. */
        function levelsOfSum(n, node) {
            const own = bright.get(n), to = n < 0 ? scene.levels.sums[node] : level[node], from = n < 0 ? scene.levels.fromSums[node] : was[node];
            return own ? [Math.min(own[0], to), Math.min(own[1], from)] : [to, from];
        }
        /** Whether a mark for the bubble `n`, or for a repository with -1 - r, stands for a file that shines in the dark. At this zoom it is that file. */
        function isLive(n) { return scene.levels.isDark && working.has(n) && working.get(n)[0] === 0; }
        if (state.selected >= 0) { force(state.selected); active.add(model.repoOf[state.selected]); }
        const shownRepository = state.step >= 0 ? model.stepRepo[state.step] : -1;
        if (shownRepository >= 0) active.add(shownRepository);

        // First the areas, then which bubbles are in view, then what each of them shows.
        // Several marks on a few pixels are one mark, but one for every kind of change. The cells stand still in the world and halve when the zoom doubles, and
        // also what is not in view takes its cell: so moving changes nothing, and coming nearer only adds marks.
        const cell = CELL_PX / Math.pow(2, Math.floor(Math.log2(k)));
        const open = [], inView = [], hidden = new Set(), wanted = { repositories: [], folders: [], files: [] };
        for (let r = 0; r < model.repoCount; r++) {
            const area = layout.repositories[r], x = area.x + area.cx, y = area.y + area.cy;
            if (!visible(x, y, area.reach)) continue;
            open.push(r);
            nodes.add([partId(layout, layout.hub[r], WHOLE), x, y, area.r, areaStyle(scene, r, shownRepository), 0, 1, r, 0, 0, level[r], was[r]]);
        }
        open.forEach(function (r) {
            const area = layout.repositories[r];
            if (area.r * k < MIN_AREA_PX) return;
            const cells = new Set();
            area.bubbles.forEach(function (n) {
                const b = layout.bubbles[n], shown = b.first ? b.folder === r || rules.touchedIn(model, b.folder) > 0 || forced.has(b.folder) : summary.touched[n] > 0 || edited.has(n);
                if (!shown || b.r <= 0) return;
                if (b.folder >= model.repoCount && b.r * k <= CELL_PX) {
                    const key = (Math.floor(b.x / cell) * 2097152 + Math.floor(b.y / cell)) * rules.NETS + (summary.touched[n] > 0 ? changeIn(n) : 0);
                    if (cells.has(key) && !edited.has(n) && !isLive(n)) hidden.add(n); else cells.add(key);
                }
                if (visible(b.x, b.y, b.reach)) inView.push(n);
            });
        });
        // Every file is a dot where that can be read. When it would be too many, the folders with the most files show sums instead.
        const withFiles = new Set(), space = (view.right - pictureLeft) * (view.bottom - view.top);
        /** Bubbles with few dots in the view go first. Returns how many of the `most` dots nobody got. */
        function give(bubbles, most) {
            let left = most, rest = most;
            bubbles.map(function (n) { const b = layout.bubbles[n]; return { bubble: b, dots: Math.min(b.files.length, b.files.length * space / (Math.PI * b.r * b.r)) }; })
                .sort(function (a, b) { return a.dots - b.dots; })
                .forEach(function (v) { left -= v.dots; if (left >= 0 && places.FILE_R * v.bubble.scale * k >= MIN_CROWDED_PX) { withFiles.add(v.bubble.id); rest -= v.dots; } });
            return rest;
        }
        if (places.FILE_R * k >= (state.reducedDetail ? 1.5 : 1) * MIN_FILE_PX) {
            // The picture has the dots that it has without a reach. What only the reach shows gets some of the rest.
            const isInReach = function (n) { const b = layout.bubbles[n]; return b.x + b.reach < pictureLeft; };
            const rest = give(inView.filter(function (n) { return !isInReach(n); }), state.reducedDetail ? MAX_FILES / 2 : MAX_FILES);
            give(inView.filter(isInReach), rest);
        }
        function showsFiles(b) { return withFiles.has(b.id); }
        scene.shows = withFiles;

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
                const main = changeIn(n);
                if (summary.touched[n] > 0 && b.r * k >= MIN_GROUPS_PX) groups(scene, n, visible, watched);
                else if (summary.touched[n] > 0 || edited.has(n) && b.r * k < 5) {
                    const share = Math.sqrt(Math.min(1, (summary.touched[n] + 2) / (b.capacity + 2)));
                    const r = Math.max(b.r * (0.34 + 0.3 * share), 1.7 / k);
                    sums.set(n, { x: b.x, y: b.y, r: r });
                    nodes.add([partId(layout, n, SUM), b.x, b.y, r, (isLive(n) ? AGGREGATE_LIVE : AGGREGATE) + main, rules.groupIntensity(summary.events[n]), isLive(n) ? 1 : 0.85, b.folder, 0, 0].concat(levelsOfSum(n, b.folder)));
                }
            } else {
                const full = Math.min(places.FILE_R * b.scale, MAX_FILE_PX / k), spokes = !state.reducedDetail && b.files.length <= 16 && k >= 0.9;
                b.files.forEach(function (node) {
                    const look = looks && looks.files.get(node), net = look ? look.net : model.net[node], x = layout.x[node], y = layout.y[node], r = layout.part ? full * layout.part[node] : full;
                    // One that no commit has is there only as long as it is uncommitted now.
                    if (node >= model.rowEnd && !look) return;
                    if (net === 0 && !matches.has(node) && node !== state.selected) return;
                    if (r <= 0 || !visible(x, y, r * 2)) return;
                    if (net === 0 && layout.hub[node] >= 0 && forced.has(node)) return; // a file that is a folder too is shown as its bubble
                    const id = layout.hub[node] >= 0 ? partId(layout, layout.hub[node], SUM) : node, gone = net === 5 || net === 3 && !(look && look.sign);
                    if (spokes) edges.add([node, idOfBubble(scene, n), id, b.x, b.y, x, y, 1, net === 0 ? 0.35 : 0.6, level[node], was[node]]);
                    nodes.add([id, x, y, r, FILE + net, rules.intensity(model.count[node]), gone ? 0.7 : net === 0 ? 0.6 : 1, node, look ? look.sign : net === 0 ? 0 : model.sign[node], node >= model.rowEnd && net === 1 ? 1 : 0, level[node], was[node]]);
                    if (watched.has(node)) spots.set(node, { x: x, y: y, r: r });
                    wanted.files.push({ node: node, id: id, x: x, y: y, r: r });
                });
            }
            if (!root && b.r * k >= 5) {
                const change = b.first ? changeOf(b.folder) : changeIn(n);
                const r = Math.min(b.first ? places.FOLDER_R : places.FOLDER_R * 0.6, MAX_FILE_PX / k, b.r);
                const isSummary = !showsFiles(b) && summary.touched[n] === 0 && isLive(n);
                if (!showsFiles(b) && summary.touched[n] === 0) sums.set(n, { x: b.x, y: b.y, r: r });
                if (showsFiles(b) || summary.touched[n] === 0) nodes.add([partId(layout, n, HUB), b.x, b.y, r, isSummary ? AGGREGATE_LIVE + changeIn(n) : FOLDER + change, 0, change || isSummary ? 1 : 0.6, b.folder, 0, 0].concat(showsFiles(b) ? [level[b.folder], was[b.folder]] : levelsOfSum(n, b.folder)));
                if (b.first && b.r * k >= 16) wanted.folders.push(n);
            }
        });
        open.forEach(function (r) {
            const area = layout.repositories[r], root = layout.bubbles[layout.hub[r]], change = changeOf(r), isSum = area.r * k < MIN_AREA_PX && (change > 0 || isLive(-1 - r));
            const isActive = r === shownRepository, x = isSum ? area.x + area.cx : root.x, y = isSum ? area.y + area.cy : root.y;
            const size = isSum ? Math.max(area.r * 0.62, 2 / k) : Math.min(area.r, Math.max(Math.min(places.REPOSITORY_R, MAX_FILE_PX * 1.6 / k), Math.min(3.5 / k, area.r * 0.4)));
            if (isSum) sums.set(-1 - r, { x: x, y: y, r: size });
            if (isSum) nodes.add([partId(layout, layout.hub[r], SUM), x, y, size, (isLive(-1 - r) ? AGGREGATE_LIVE : AGGREGATE) + change, rules.groupIntensity(model.events[r]), isLive(-1 - r) ? 1 : 0.9, r, 0, 0].concat(levelsOfSum(-1 - r, r)));
            else nodes.add([r, x, y, size, isActive ? REPOSITORY_ACTIVE : REPOSITORY + change, 0, 1, r, 0, 0, level[r], was[r]]);
            wanted.repositories.push(r);
        });

        dependencies(scene, shownRepository, view);
        origins(scene, visible);
        rings(scene, matches, showsFiles, visible);
        labels(scene, transform, now, wanted, matches, active, showsFiles);
        scene.built = view;
        scene.seen.model = model.revision;
        scene.seen.layout = layout.revision;
        scene.dirty = false;
    }

    /** False for a file that has no dot: the commit that it came with is not shown yet, and it is not uncommitted. */
    function isThere(scene, node) { const model = scene.model; return !model.isFile[node] || model.net[node] !== 0 || scene.state.edits.has(node); }

    /** By bubble, and by -1 - r for a repository: the levels of the brightest file in it that shines, or did before the last change. A folder that is only on the way to it is weaker. */
    function brightMarks(scene, only) {
        const model = scene.model, levels = scene.levels, found = new Map();
        function add(key, node) {
            const own = found.get(key), isSum = node < model.repoCount, to = isSum ? levels.sums[node] : levels.to[node], was = isSum ? levels.fromSums[node] : levels.from[node];
            if (!own) { found.set(key, [to, was]); return; }
            own[0] = Math.min(own[0], to);
            own[1] = Math.min(own[1], was);
        }
        function look(node) { if (!isThere(scene, node)) return; const n = scene.layout.bubbleOf[node]; if (n >= 0) add(n, node); add(-1 - model.repoOf[node], node); }
        if (only) { only.forEach(look); return found; }
        levels.shining.forEach(look);
        levels.before.forEach(look);
        return found;
    }

    /** A large folder that has no room for every file: some dots spread over it, each for the files that lie at that distance from the middle. One with files that have a look of their own has that look. `watched`: the files whose place is remembered. */
    function groups(scene, n, visible, watched) {
        const model = scene.model, b = scene.layout.bubbles[n], k = scene.list.buildScale, rules = activity.model, size = b.files.length;
        const count = Math.min(size, MAX_GROUPS, Math.floor(square(b.r * k / GROUP_PX))), inner = Math.sqrt(b.inner) / Math.sqrt(b.capacity + b.inner), reach = b.r * Math.sqrt(Math.min(1, size / b.capacity)) * 0.93;
        for (let g = 0; g < count; g++) {
            const nets = [0, 0, 0, 0, 0, 0], looked = [0, 0, 0, 0, 0, 0], from = Math.floor(g * size / count), to = Math.floor((g + 1) * size / count);
            const own = [];
            let events = 0, touched = 0, level = 3, was = 3, isLive = false; // as bright as the brightest of its files
            for (let i = from; i < to; i++) {
                const node = b.files[i];
                if (node === undefined) continue;
                const look = scene.looks && scene.looks.files.get(node), net = look ? look.net : model.net[node];
                if (look) looked[net]++;
                if (watched.has(node)) own.push(node);
                if (net === 0) continue;
                nets[net]++;
                events += model.count[node];
                touched++;
                level = Math.min(level, scene.levels.to[node]);
                was = Math.min(was, scene.levels.from[node]);
                if (scene.levels.working.has(node)) isLive = true;
            }
            if (touched === 0) continue;
            const d = reach * Math.sqrt(inner * inner + (1 - inner * inner) * (g + 0.5) / count), x = b.x + Math.cos(g * GOLDEN) * d, y = b.y + Math.sin(g * GOLDEN) * d, r = reach * 0.62 / Math.sqrt(count);
            if (!visible(x, y, r)) continue;
            own.forEach(function (node) { scene.spots.set(node, { x: x, y: y, r: r }); });
            scene.list.nodes.add([FIRST_GROUP_ID + b.id * MAX_GROUPS + g, x, y, r, (isLive ? AGGREGATE_LIVE : AGGREGATE) + (mostOf(looked) || mostOf(nets)), rules.intensity(Math.round(events / touched)), isLive ? 1 : 0.9, b.folder, 0, 0, level, was]);
        }
    }

    /**
     * Dependencies of today: of the selection, of the repository of the shown commit, or all. Those of the selection and of the commit are strong and have
     * styles of their own; one that is both is of the selection. The others are quiet, and quieter when the selection has lines. The strong ones are drawn
     * over them, those of the selection last. They end at the edge of the areas. In the dark only those of the selection and of a commit that is played stand out.
     */
    function dependencies(scene, shown, view) {
        const model = scene.model, areas = scene.layout.repositories, list = scene.list.curves, count = model.repoCount, levels = scene.levels;
        const showsAll = scene.state.showAllDependencies, selected = scene.state.selected >= 0 ? model.repoOf[scene.state.selected] : -1;
        function otherEnd(from, id) { const to = model.repoOfId.has(id) ? model.repoOfId.get(id) : -1; return to === from ? -1 : to; }
        const hasLines = selected >= 0 && model.manifest.repositories.some(function (r, from) { return r.dependsOn.some(function (id) { const to = otherEnd(from, id); return to >= 0 && (from === selected || to === selected); }); });
        const others = hasLines ? 0.12 : 0.45, found = [[], [], []]; // the quiet ones, those of the commit and those of the selection
        model.manifest.repositories.forEach(function (repository, from) {
            repository.dependsOn.forEach(function (id) {
                const to = otherEnd(from, id);
                const rank = from === selected || to === selected ? 2 : from === shown || to === shown ? 1 : 0;
                if (to < 0 || !(showsAll || rank)) return;
                const a = areas[from], b = areas[to], ax = a.x + a.cx, ay = a.y + a.cy, bx = b.x + b.cx, by = b.y + b.cy;
                const cx = (ax + bx) / 2 - (by - ay) * 0.16, cy = (ay + by) / 2 + (bx - ax) * 0.16;
                if (Math.max(ax, bx, cx) < view.left || Math.min(ax, bx, cx) > view.right || Math.max(ay, by, cy) < view.top || Math.min(ay, by, cy) > view.bottom) return;
                found[rank].push([from * count + to, from, to].concat(between(ax, ay, a.r, cx, cy, bx, by, b.r, SHORTEST_PX / scene.list.buildScale), [[2, 5, 4][rank], rank ? 0.8 : others, Math.min(levels.arrows[from], levels.arrows[to]), Math.min(levels.fromArrows[from], levels.fromArrows[to])]));
            });
        });
        found.forEach(function (lines) { lines.forEach(list.add); });
    }

    /**
     * The part of the curve a, c, b that lies between two circles, as x1, y1, cx, cy, x2, y2. It ends on the edge of the second one, whatever the sizes are,
     * and has the length `shortest` at least, so that there is a line and a direction for the head: where the gap is shorter it begins in the first circle, only as far in as that needs.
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
        /** Where the curve comes to the distance `r` of a point, before `last`. On the way it only goes away from a, and only comes nearer to b and to its end. */
        function crossing(x, y, r, isAway, last) {
            let low = 0, high = last;
            for (let i = 0; i < 24; i++) { const t = (low + high) / 2; if ((Math.hypot(on(t, ax, cx, bx) - x, on(t, ay, cy, by) - y) < r) === isAway) low = t; else high = t; }
            return low;
        }
        const end = crossing(bx, by, rb, false, 1), x2 = on(end, ax, cx, bx), y2 = on(end, ay, cy, by);
        let start = crossing(ax, ay, ra, true, 1);
        if (start >= end || Math.hypot(x2 - on(start, ax, cx, bx), y2 - on(start, ay, cy, by)) < shortest) start = crossing(x2, y2, shortest, false, end);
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
            list.add([-1 - event, from, to, ax, ay, cx, cy, bx, by, 3, 0.8, scene.levels.to[to], scene.levels.from[to]]);
        });
    }

    function rings(scene, matches, showsFiles, visible) {
        const model = scene.model, layout = scene.layout, list = scene.list.rings, k = scene.list.buildScale, state = scene.state, seen = new Set();
        function add(node, style, more) {
            if (activity.model.isSilent(model, node)) return; // selected, and not there at this moment
            const mark = markOf(scene, node, showsFiles);
            if (!mark || seen.has(style + '/' + mark.id) || !visible(mark.x, mark.y, mark.r + 12 / k)) return;
            seen.add(style + '/' + mark.id);
            list.add([mark.id * RING_STYLES.length + style, mark.x, mark.y, Math.max(mark.r + more / k, 5 / k), style, 1]);
        }
        matches.forEach(function (node) { add(node, 0, 3); });
        if (state.selected >= model.repoCount) add(state.selected, 1, 5); // a repository has its own circle in gold
        // Several fresh files in one mark have one ring.
        state.fresh.forEach(function (node) {
            if (!isThere(scene, node)) return;
            const mark = spotOf(scene, node), key = mark ? 'fresh/' + mark.x + '/' + mark.y : '';
            if (!mark || seen.has(key) || !visible(mark.x, mark.y, mark.r + 12 / k)) return;
            seen.add(key);
            list.add([node * RING_STYLES.length + 2, mark.x, mark.y, mark.r + (matches.has(node) || node === state.selected ? FRESH_OUT_PX : FRESH_PX) / k, 2, 1]);
        });
    }

    /** The mark that is drawn for a file with changes, as the list was built last: its own, that of a part of its folder, of the folder or of the repository. Null when it has no place. */
    function spotOf(scene, node) {
        const n = scene.layout.bubbleOf[node];
        return scene.spots.get(node) || scene.sums.get(-1 - scene.model.repoOf[node]) || (n >= 0 ? scene.sums.get(n) : null) || (scene.built ? markOf(scene, node, function (b) { return scene.shows.has(b.id); }) : null);
    }

    /** The mark that stands for a node at this zoom. */
    function markOf(scene, node, showsFiles) {
        const model = scene.model, layout = scene.layout, k = scene.list.buildScale, area = layout.repositories[model.repoOf[node]];
        if (area.r * k < MIN_AREA_PX) return { id: partId(layout, layout.hub[model.repoOf[node]], SUM), x: area.x + area.cx, y: area.y + area.cy, r: area.r };
        const at = activity.layout.placeOf(layout, node);
        if (!at) return null;
        if (node < model.repoCount) return { id: node, x: at.x, y: at.y, r: Math.max(activity.layout.REPOSITORY_R, 3.5 / k) };
        const bubble = layout.bubbles[at.bubble], isFile = layout.bubbleOf[node] === at.bubble && bubble.folder !== node;
        if (isFile && showsFiles(bubble)) return { id: node, x: at.x, y: at.y, r: Math.min(at.r, MAX_FILE_PX / k) };
        return { id: partId(layout, at.bubble, HUB), x: bubble.x, y: bubble.y, r: isFile || bubble.r * k < 14 ? bubble.r * 0.9 : Math.min(activity.layout.FOLDER_R, MAX_FILE_PX / k) };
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
     * While circles get another size no name is new but those (`isResizing`).
     * Before all of them comes the selected file or folder (`chosenName`): as long as its mark is in the picture it has its name, whole and inside of it.
     * What lies in the reach has no names: the panel over it has text of its own. The renderer takes away what of a name comes below the panel while the view moves.
     */
    function labels(scene, transform, now, wanted, matches, active, showsFiles) {
        const list = scene.list.labels, model = scene.model, layout = scene.layout, k = transform.k, nodes = scene.list.nodes, state = scene.state, most = state.reducedDetail ? MAX_LABELS / 2 : MAX_LABELS;
        const taken = new Map(), held = new Map(), before = scene.named, gone = scene.left, W = 64, H = 32;
        const there = new Set(), dots = new Map(); // what has a place, by key: the labels, and the nodes of each repository
        let inTheWay = null; // what made the last answer of `free` a no
        scene.named = new Map();
        scene.returns = scene.fadedAt = Infinity;
        gone.forEach(function (since, id) { if (!(now - since < AWAY_MS)) gone.delete(id); });
        const levels = scene.levels, isFading = fadeAt(scene, now) < 1, isWaiting = isResizing(scene, now), areas = new Float64Array(3 * layout.repositories.length); // the circles of the repositories on the screen: x, y, r
        layout.repositories.forEach(function (area, r) { areas.set([(area.x + area.cx) * k + transform.x, (area.y + area.cy) * k + transform.y, area.r * k], 3 * r); });
        /**
         * The levels of a name: those of its node, except where `levelsOf` says another. The name of a file that is not fresh any more goes when it had it only for that. Null for one that is not drawn: it is at the last level.
         */
        function levelsOfName(node, style) {
            const isSmall = node < model.repoCount && style === 1, isEnded = k < NAMES_ZOOM && levels.ended.has(node) && style === 1;
            const own = isSmall ? [levels.smallNames[node], levels.fromSmallNames[node]] : isEnded ? [3, 0] : [levels.names[node], levels.fromNames[node]];
            if (own[0] < 3) return own;
            if (!isFading || own[1] === 3) return null;
            scene.fadedAt = levels.start + levels.duration;
            return own;
        }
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
        const keys = new Map(Array.from(dots, function (d) { return [d[0], 'nodes ' + d[0] + ' ' + d[1]]; }));
        for (let i = nodes.under; i < nodes.count; i++) {
            const r = nodes.r[i] * k * 0.85, x = nodes.x[i] * k + transform.x, y = nodes.y[i] * k + transform.y;
            if (r >= 1.2 && x > -100 && y > -50 && x < scene.width + 100 && y < scene.height + 50) occupy({ x0: x - r, y0: y - r, x1: x + r, y1: y + r, repository: model.repoOf[nodes.node[i]], key: keys.get(model.repoOf[nodes.node[i]]) });
        }

        /** Only for what belongs to repository `r`: that many pixels nearer to its circle than to that of any other one. */
        function isBesideItsOwn(box, r, nearer) {
            const most = distanceTo(box, r) + nearer;
            if (most === 0) return true; // none is nearer than that
            return layout.repositories.every(function (_, other) {
                const x = areas[3 * other], y = areas[3 * other + 1], dx = x < box.x0 ? box.x0 - x : x > box.x1 ? x - box.x1 : 0, dy = y < box.y0 ? box.y0 - y : y > box.y1 ? y - box.y1 : 0, far = most + areas[3 * other + 2];
                return other === r || dx >= far || dy >= far || dx * dx + dy * dy >= far * far;
            });
        }
        /** From a box to the circle of a repository. */
        function distanceTo(box, r) {
            const x = areas[3 * r], y = areas[3 * r + 1], dx = Math.max(box.x0 - x, 0, x - box.x1), dy = Math.max(box.y0 - y, 0, y - box.y1);
            return Math.max(0, Math.sqrt(dx * dx + dy * dy) - areas[3 * r + 2]);
        }

        /**
         * `places`: x and y in the world, the offset on the screen and the alignment; a negative offset is meant from the bottom of the text, and beside the
         * anchor from the middle of it. `near`: the repository whose circle has to be the nearest. `node`: what it is about.
         */
        function put(id, text, style, places, near, node) {
            const shade = list.count >= most || text === '' ? null : levelsOfName(node, style);
            if (!shade) return false;
            if (style < 2 && isWaiting && !before.has(id)) return false;
            if (style < 2 && gone.has(id)) { scene.returns = Math.min(scene.returns, gone.get(id) + AWAY_MS); return false; }
            const had = before.get(id), order = places.map(function (_, p) { return p; });
            if (had < places.length) order.unshift(order.splice(had, 1)[0]);
            for (const isFirst of style >= 2 && held.size ? [false, true] : [false]) for (const p of order) {
                const box = boxOf(text, style, places[p]);
                if (!box || !free(box, -2, false, isFirst) || near >= 0 && !isBesideItsOwn(box, near, NEARER_PX)) continue;
                if (isFirst) displace(box);
                box.key = keyOf(id, p, style, text);
                occupy(box);
                list.text.push(text);
                list.add([id, places[p][0], places[p][1], box.offset, style, places[p][3] || 0].concat(shade));
                scene.named.set(id, p);
                return true;
            }
            return false;
        }
        /** At the same zoom and layout this says where a label is. */
        function keyOf(id, p, style, text) { return id + ' ' + p + ' ' + style + ' ' + text; }
        /** Null when nothing of it is in the picture. */
        function boxOf(text, style, place) {
            const box = wholeBoxOf(text, style, place);
            return box.x1 < 0 || box.y1 < 0 || box.x0 > scene.width || box.y0 + 1 > scene.height ? null : box;
        }
        function wholeBoxOf(text, style, place) {
            const half = textWidth(text, style) / 2, height = LABEL_SIZE[style] + 4, align = place[3] || 0, offset = align !== 0 ? place[2] - height / 2 : place[2] < 0 ? place[2] - height : place[2];
            const x = place[0] * k + transform.x + align * (half + BESIDE_PX), y = place[1] * k + transform.y + offset;
            return { x0: x - half, y0: y - 1, x1: x + half, y1: y + height, repository: -1, isHeld: false, offset: offset, key: '' };
        }

        // The names of repositories. One that is there keeps its place. While the view zooms it only has to be free of other names and not nearer to another
        // circle, and names that are not there wait until the view rests, or they would come and go with every movement of the camera. Only what can have
        // another result than the last time is tested.
        const names = scene.names, isZooming = names.chosenAt > 0 && (now < restOf(scene) || isWaiting), isSame = names.heldAt === k && scene.seen.layout === layout.revision;
        const isChosen = names.chosenAt === k && scene.seen.layout === layout.revision, unnamed = names.unnamed, known = names.known, lost = new Set();
        names.known = new Map();
        names.heldAt = isZooming ? 0 : k; // while it zooms they are not tested as at rest
        names.isWaiting = isZooming;
        if (!isZooming) { names.chosenAt = k; names.givenAt = now; }
        wanted.repositories.sort(function (a, b) { return (active.has(b) ? 1 : 0) - (active.has(a) ? 1 : 0) || layout.repositories[b].r - layout.repositories[a].r || a - b; });
        if (!scene.shortNames) scene.shortNames = shortNames(model.manifest.repositories.map(function (r) { return r.name; })).map(function (n) { return displayText(n, 32); });
        // A selected file or folder has the gold name itself, and that of its repository stays as it is.
        const selectedRepository = state.selected >= 0 && state.selected < model.repoCount ? state.selected : -1, shownRepository = state.step >= 0 ? model.stepRepo[state.step] : -1;
        function isBright(r) { return r === shownRepository || matches.has(r); }
        wanted.repositories.forEach(function (r) { if (layout.repositories[r].r * k < (scene.small.has(r) ? STILL_SMALL_PX : SMALL_PX)) scene.small.add(r); else scene.small.delete(r); });
        function placesOf(r) {
            const area = layout.repositories[r], x = area.x + area.cx, y = area.y + area.cy, root = layout.bubbles[layout.hub[r]];
            return [[x, y + area.r, 3], [x, y - area.r, -3], [x + area.r, y, 0, 1], [x - area.r, y, 0, -1], [root.x, root.y, Math.min(activity.layout.REPOSITORY_R * k, MAX_FILE_PX * 1.6) + 3]];
        }
        /** What decides about the name of a repository, besides the zoom and the other names. */
        function describe(r) {
            const style = r === selectedRepository ? 3 : isBright(r) ? 2 : scene.small.has(r) ? 1 : 0, places = placesOf(r), boxes = places.map(function (p) { return boxOf(scene.shortNames[r], style, p); });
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
            if (isTested && !(free(box, isInside && (one.style >= 2 || isZooming) ? r : -2, true, false) && isBesideItsOwn(box, r, isZooming ? 0 : STILL_NEARER_PX))) { lost.add(r); return; }
            box.isHeld = true;
            occupy(box);
            held.set(r, box);
        }
        function choose(r) {
            const one = names.known.get(r), had = scene.places.get(r), order = [0, 1, 2, 3, 4];
            if (had) order.unshift(order.splice(had, 1)[0]);
            one.isTried = true;
            for (const isFirst of one.style >= 2 && held.size ? [false, true] : [false]) for (const p of order) {
                const box = one.boxes[p];
                if (!box) continue;
                if (!free(box, p === INSIDE && one.style >= 2 ? r : -2, false, isFirst)) { one.blockers.push(inTheWay.key); continue; }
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
            list.add([r, place[0], place[1], box.offset, one.style, place[3] || 0].concat(levelsOfName(r, one.style)));
            scene.named.set(r, p);
            scene.places.set(r, p);
        }
        /** Something went that was in the way of the name the last time. */
        function hasRoom(one) { return one.was.blockers.some(function (key) { return !there.has(key); }); }
        wanted.repositories.forEach(describe);
        wanted.repositories.forEach(hold);
        const chosen = chosenName();
        function repository(r) {
            const area = layout.repositories[r], x = area.x + area.cx, y = area.y + area.cy, one = names.known.get(r), box = held.get(r);
            const left = (x - area.r) * k + transform.x, top = (y - area.r) * k + transform.y, size = 2 * area.r * k;
            const back = lost.has(r) ? now + AWAY_MS : gone.has(r) ? gone.get(r) + AWAY_MS : 0;
            let named = true;
            if (list.count >= most) named = false;
            else if (box) { held.delete(r); box.isHeld = false; show(r, before.get(r), box); }
            else if (one.style < 2 && (isZooming || back)) named = false;
            else if (isChosen && !one.isOther && one.was.isTried && !hasRoom(one)) { one.isTried = true; one.blockers = one.was.blockers; named = false; } // it would find none again
            else named = choose(r);
            if (named) return;
            // Whether one gets its name back is decided at rest and when its time is over, also for a circle that is just outside and has room for its name in the picture. Until then it is not called unnamed.
            const isInPicture = left < scene.width && top < scene.height && left + size > 0 && top + size > 0;
            if (!isZooming && back) { if (isInPicture || one.boxes.some(Boolean)) scene.returns = Math.min(scene.returns, back); }
            else if (isInPicture && (!isZooming || unnamed.has(r))) scene.list.unnamed.push(r);
        }
        /** What is said about its uncommitted files. */
        function about(r) {
            const area = layout.repositories[r], x = area.x + area.cx, y = area.y + area.cy, pending = state.pending.get(area.id) || 0, status = state.statuses.get(area.id);
            const text = status === 'Unknown' ? 'status unknown' : pending > 0 ? pending + (pending === 1 ? ' uncommitted change' : ' uncommitted changes') + (status === 'TooMany' ? ', too many to draw' : '') : '';
            if (text) put(partId(layout, layout.hub[r], WHOLE), text, 1, [[x, y + area.r, 21], [x, y + area.r, 3], [x, y - area.r, -21]], r, r);
        }
        /** The number of the selected node when its name is placed here, or else -1. A repository has its name with the others. */
        function chosenName() {
            const node = state.selected, mark = node >= model.repoCount && !activity.model.isSilent(model, node) ? markOf(scene, node, showsFiles) : null;
            scene.chosen = mark && { x: mark.x, y: mark.y, r: mark.r, at: null };
            if (!mark || !isInView(scene, transform, mark.x, mark.y, mark.r * k)) return -1;
            const hub = model.isFile[node] ? -1 : layout.hub[node], id = hub >= 0 ? partId(layout, hub, HUB) : node, text = hub >= 0 ? folderText(hub) : displayText(model.name[node], 34);
            // At the edge of the mark in the world, as every name: so it goes with the edge while the mark grows between two builds.
            const r = mark.r * k, x = mark.x * k + transform.x, y = mark.y * k + transform.y, places = [[mark.x, mark.y + mark.r, NAME_PX], [mark.x, mark.y - mark.r, -NAME_PX], [mark.x + mark.r, mark.y, 0, 1], [mark.x - mark.r, mark.y, 0, -1]];
            const all = places.map(function (place, p) {
                const box = wholeBoxOf(text, 3, place), [dx, dy] = wayIn(scene, box);
                return Object.assign(box, { p: p, dx: dx, dy: dy, x0: box.x0 + dx, x1: box.x1 + dx, y0: box.y0 + dy, y1: box.y1 + dy, offset: box.offset + dy, key: keyOf(id, p, 3, text) });
            });
            if (before.get(id) < all.length) all.unshift(all.splice(before.get(id), 1)[0]);
            // Free and not moved, then in place of the name of a repository, then over other marks, but beside its own.
            function isBeside(box) { return box.x0 >= x + r || box.x1 <= x - r || box.y0 >= y + r || box.y1 <= y - r; }
            const box = all.find(function (b) { return b.dx === 0 && b.dy === 0 && free(b, -2, false, false); }) || all.find(function (b) { return isBeside(b) && free(b, -2, false, true); }) || all.find(isBeside) || all[0];
            displace(box);
            occupy(box);
            list.text.push(text);
            const at = places[box.p], ax = at[0] * k + transform.x, ay = at[1] * k + transform.y;
            list.add([id, at[0] + box.dx / k, at[1], box.offset, 3, at[3] || 0, levels.to[node], levels.from[node]]);
            scene.named.set(id, box.p);
            scene.chosen.at = { x: at[0], y: at[1], x0: box.x0 - ax, y0: box.y0 - ay, x1: box.x1 - ax, y1: box.y1 - ay, isMoved: box.dx !== 0 || box.dy !== 0, viewX: transform.x, viewY: transform.y, k: k };
            return node;
        }
        function folderText(n) {
            const b = layout.bubbles[n];
            return displayText(titleOf(layout, n), 36) + (showsFiles(b) || b.r * k < MIN_GROUPS_PX ? '' : ' (' + summarize(scene).touched[n] + ' files)');
        }
        /** Below or above the dot, and outside of the ring of a fresh one. */
        function file(f) { const away = f.r * k + 2 + (state.fresh.has(f.node) || levels.ended.has(f.node) ? FRESH_PX + 1 : 0); if (f.node !== chosen) put(f.id, displayText(model.name[f.node], 34), f.node === state.selected ? 3 : matches.has(f.node) ? 2 : 1, [[f.x, f.y, away], [f.x, f.y, -away]], -1, f.node); }
        const special = new Set(matches);
        if (state.selected >= 0) special.add(state.selected);
        const isShort = k < NAMES_ZOOM;
        wanted.folders.sort(function (a, b) { return layout.bubbles[b].r - layout.bubbles[a].r || a - b; });
        placeNames();
        scene.list.unnamed.sort(function (a, b) { return a - b; });
        names.unnamed = new Set(scene.list.unnamed);
        before.forEach(function (_, id) { if (!scene.named.has(id)) gone.set(id, now); });

        function placeNames() {
            const files = wanted.files;
            function both(r) { repository(r); about(r); }
            wanted.repositories.filter(function (r) { return active.has(r); }).forEach(both);
            files.forEach(function (f) { if (special.has(f.node)) file(f); });
            // What was changed just now has its name as soon as it is a dot, and a while longer: until the end of the fade.
            const news = files.filter(function (f) { return !special.has(f.node) && (state.fresh.has(f.node) || isShort && isFading && levels.ended.has(f.node)); });
            thereFirst(news, function (f) { return f.id; }).forEach(file);
            thereFirst(wanted.repositories.filter(function (r) { return !active.has(r); }), function (r) { return r; }).forEach(both);
            thereFirst(wanted.folders, function (n) { return partId(layout, n, HUB); }).forEach(function (n) {
                const b = layout.bubbles[n], bright = b.folder === state.selected ? 3 : special.has(b.folder) ? 2 : 1;
                if (b.folder !== chosen || !b.first) put(partId(layout, n, HUB), folderText(n), bright, [[b.x, b.y + b.r, 1], [b.x, b.y - b.r, -1]], -1, b.folder);
            });
            if (!isShort) thereFirst(files.slice(), function (f) { return f.id; }).forEach(function (f) { if (!special.has(f.node) && !state.fresh.has(f.node)) file(f); });
        }
    }

    function square(v) { return v * v; }

    // Frames.

    /** How far something on the screen has to go, right and down, to be in the picture and not below what covers it. What is larger than the picture begins at its edge. */
    function wayIn(scene, box) {
        const covered = scene.state.covered;
        function inwards(from, to, size) { return from < INNER_PX ? INNER_PX - from : to > size - INNER_PX ? Math.max(INNER_PX - from, size - INNER_PX - to) : 0; }
        let dx = inwards(box.x0, box.x1, scene.width), dy = inwards(box.y0, box.y1, scene.height);
        for (let i = 0; i < covered.length; i += 4) {
            const left = covered[i] - INNER_PX, top = covered[i + 1] - INNER_PX, right = covered[i + 2] + INNER_PX, bottom = covered[i + 3] + INNER_PX;
            if (box.x1 + dx <= left || box.x0 + dx >= right || box.y1 + dy <= top || box.y0 + dy >= bottom) continue;
            // The shortest way out of it that stays in the picture.
            const ways = [[left - box.x1, dy], [right - box.x0, dy], [dx, top - box.y1], [dx, bottom - box.y0]].filter(function (w) { return inwards(box.x0 + w[0], box.x1 + w[0], scene.width) === 0 && inwards(box.y0 + w[1], box.y1 + w[1], scene.height) === 0; });
            if (ways.length) [dx, dy] = ways.reduce(function (a, b) { return Math.abs(b[0] - dx) + Math.abs(b[1] - dy) < Math.abs(a[0] - dx) + Math.abs(a[1] - dy) ? b : a; });
        }
        return [dx, dy];
    }

    /** The name of the selected file or folder is not where it has to be in this view: it lies over the edge or below what covers the picture, its mark came into the picture, or it was moved inwards for another view. */
    function isNameOut(scene, t) {
        const c = scene.chosen, at = c && c.at;
        if (!c || !isInView(scene, t, c.x, c.y, c.r * t.k)) return false;
        if (!at) return true;
        if (at.isMoved) return at.viewX !== t.x || at.viewY !== t.y || at.k !== t.k;
        const x = at.x * t.k + t.x, y = at.y * t.k + t.y, covered = scene.state.covered;
        for (let i = 0; i < covered.length; i += 4) if (x + at.x0 < covered[i + 2] && x + at.x1 > covered[i] && y + at.y0 < covered[i + 3] && y + at.y1 > covered[i + 1]) return true;
        return x + at.x0 < 0 || y + at.y0 < 0 || x + at.x1 > scene.width || y + at.y1 > scene.height;
    }

    function needsBuild(scene, transform, now) {
        const b = scene.built;
        if (!b || scene.dirty || now >= scene.returns || now >= scene.fadedAt || scene.names.isWaiting && now >= restOf(scene) || scene.seen.model !== scene.model.revision || scene.seen.layout !== scene.layout.revision || isNameOut(scene, transform)) return true;
        const ratio = transform.k / b.k;
        return ratio > SCALE_RATIO || ratio < 1 / SCALE_RATIO || (-transform.x - scene.reach) / transform.k < b.left || -transform.y / transform.k < b.top ||
            (scene.width - transform.x) / transform.k > b.right || (scene.height - transform.y) / transform.k > b.bottom;
    }

    /**
     * Shows what a step changes, once: a few files on their own, many as their folders. `now` in milliseconds, any clock that `update` uses too.
     * `waits`: the camera is on its way there, and the circles begin with `arrive`.
     */
    function pulse(scene, step, now, waits) {
        const start = waits ? null : now, model = scene.model, first = model.stepFirstEvent[step], end = model.stepFirstEvent[step + 1];
        /** Alone, the commit shows what it did, and not what that made of the file. */
        function netOf(e) { return scene.state.isAlone ? lookOf(model.eventKind[e]).net : model.eventNet[e]; }
        if (end - first <= MAX_NODE_PULSES) {
            for (let e = first; e < end; e++) scene.live.push({ node: model.eventNode[e], bubble: -1, start: start });
        } else {
            const groups = new Map();
            for (let e = first; e < end; e++) {
                const n = scene.layout.bubbleOf[model.eventNode[e]];
                if (!groups.has(n)) groups.set(n, { bubble: n, count: 0, nets: [0, 0, 0, 0, 0, 0] });
                groups.get(n).count++;
                groups.get(n).nets[netOf(e)]++;
            }
            Array.from(groups.values()).sort(function (a, b) { return b.count - a.count || a.bubble - b.bubble; }).slice(0, MAX_NODE_PULSES).forEach(function (g) {
                scene.live.push({ node: -1, bubble: g.bubble, of: scene.layout.bubbles[g.bubble].id, net: mostOf(g.nets), start: start });
            });
        }
        if (scene.live.length > MAX_PULSES) scene.live.splice(0, scene.live.length - MAX_PULSES);
    }

    /**
     * Files were saved, or what was not committed of them was thrown away: one ring around each, or around their folders when they are many in one repository. A
     * commit has two, in the color of its kind. One of the same file inside two seconds waits until they are over, and another one while it waits is the same one.
     * `waits`: as above. A file that has no mark any more has its ring where that was. `kinds`: what happened to each, for `begun`. With reduced motion there is no ring, and `begun` tells at once.
     */
    function touch(scene, nodes, now, waits, kinds) {
        const model = scene.model, parent = model.parent, lists = new Map(), waiting = new Set();
        new Set(nodes).forEach(function (node) { const r = model.repoOf[node]; if (lists.has(r)) lists.get(r).push(node); else lists.set(r, [node]); });
        scene.saved.forEach(function (at, node) { if (now - at >= SAVED_AGAIN_MS) scene.saved.delete(node); });
        scene.live.forEach(function (p) { if (p.isSaved && !(p.start <= now && p.start !== null)) waiting.add(p.node); });
        lists.forEach(function (list) {
            const marks = new Map();
            list.forEach(function (node) { const at = list.length > MAX_NODE_PULSES && parent[node] >= 0 ? parent[node] : node; marks.set(at, together(marks.get(at), kinds && kinds.get(node) || 'modified')); });
            Array.from(marks).slice(0, MAX_NODE_PULSES).forEach(function (mark) {
                const node = mark[0], kind = mark[1];
                if (scene.state.reducedMotion) {
                    if (!scene.saved.has(node)) { scene.saved.set(node, now); scene.told.push({ node: node, kind: kind }); }
                    return;
                }
                if (waiting.has(node)) { scene.live.forEach(function (p) { if (p.isSaved && p.node === node && isLater(p, now)) p.kind = kind; }); return; }
                const ring = { node: node, bubble: -1, isSaved: true, isTold: false, kind: kind, spot: spotOf(scene, node), earliest: scene.saved.has(node) ? scene.saved.get(node) + SAVED_AGAIN_MS : now, start: null };
                if (!waits) beginSaved(scene, ring, now);
                scene.live.push(ring);
            });
        });
        if (scene.live.length > MAX_PULSES) scene.live.splice(0, scene.live.length - MAX_PULSES);
    }

    /** What happened to several files that have one ring. One that was thrown away says nothing about the others. */
    function together(a, b) { return a === undefined || a === 'reverted' ? b : b === 'reverted' || a === b ? a : 'modified'; }

    /** The rings of saves that began since the last call, each once: [{ node, kind }]. */
    function begun(scene, now) {
        const all = scene.told.splice(0);
        scene.live.forEach(function (p) {
            if (!p.isSaved || p.isTold || p.start === null || p.start > now) return;
            p.isTold = true;
            all.push({ node: p.node, kind: p.kind });
        });
        return all;
    }

    function beginSaved(scene, ring, now) { ring.start = Math.max(now, ring.earliest); scene.saved.set(ring.node, ring.start); }

    /** The rings of saved files, each around the mark that is drawn for the file: its dot, one for a part of its folder, the folder or the repository. */
    function addSaved(scene, transform, now) {
        const k = transform.k, rings = new Map();
        scene.live.forEach(function (p) {
            if (!p.isSaved || p.start === null || now < p.start) return;
            const mark = spotOf(scene, p.node) || p.spot;
            p.isOutside = !mark || !isInView(scene, transform, mark.x, mark.y, mark.r * k + growthOf(mark.r * k));
            if (p.isOutside) return;
            const key = mark.x + '/' + mark.y, other = rings.get(key); // several in one mark are one ring
            if (!other || p.start > other.start) rings.set(key, { mark: mark, start: p.start });
        });
        rings.forEach(function (ring) {
            const r = Math.max(3, ring.mark.r * k), t = (now - ring.start) / SAVED_MS;
            scene.list.pulses.add([ring.mark.x, ring.mark.y, (r + growthOf(r) * t * (2 - t)) / k, PULSE_STYLES.indexOf('saved'), 0.9 * (1 - t * t), 3 - 2 * t]);
        });
    }

    /** How far the ring of a save goes out from a mark with the radius `r` on the screen: twice a dot at least, and around a large mark less, for its size. */
    function growthOf(r) { return Math.max(22, Math.min(56, r * 0.35)); }

    /** The camera is there. With `goesOn`, the view, it moves again in a moment: the ring of a save that is not in the picture waits for that. */
    function arrive(scene, now, goesOn) {
        scene.live.forEach(function (p) {
            if (p.start !== null) return;
            if (!p.isSaved) { p.start = now; return; }
            const mark = goesOn ? spotOf(scene, p.node) || p.spot : null;
            if (!mark || isInView(scene, goesOn, mark.x, mark.y, 0)) beginSaved(scene, p, now);
        });
    }

    /** Another commit is shown before the camera was there: nothing is left over from this one. */
    function dropWaiting(scene) { if (scene.live.length > 0) scene.live = scene.live.filter(function (p) { return p.start !== null || p.isSaved; }); }

    /** Takes away the rings of saves that have not begun, and returns their nodes, for `touch` in the new data. */
    function takeWaiting(scene, now) {
        const taken = scene.live.filter(function (p) { return isLater(p, now); });
        scene.live = scene.live.filter(function (p) { return !isLater(p, now); });
        taken.forEach(function (p) { if (p.start !== null) scene.saved.set(p.node, p.start - SAVED_AGAIN_MS); }); // its time was taken already, and it had none
        return new Set(taken.map(function (p) { return p.node; }));
    }

    /** An earlier moment is shown: what is saved is not about it. */
    function dropSaved(scene) { if (scene.live.length > 0) scene.live = scene.live.filter(function (p) { return !p.isSaved; }); }

    /** When the next ring of a save begins that waits for the two seconds after the one before it; Infinity when there is none. Until then nothing has to be drawn for it. */
    function wakesAt(scene, now) { return scene.live.reduce(function (first, p) { return p.isSaved && p.start !== null && p.start > now ? Math.min(first, p.start) : first; }, Infinity); }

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
        const grows = isFolder ? Math.max(20, Math.min(56, r * 0.35)) : Math.max(22, r * 2), net = isFolder ? p.net : colorOf(scene, p.node);
        p.isOutside = !isInView(scene, transform, x, y, r + grows);
        for (let n = 0; n < 2 && !p.isOutside; n++) {
            const t = (now - p.start - n * SECOND_MS) / PULSE_MS;
            if (p.start === null || t < 0 || t >= 1) continue;
            scene.list.pulses.add([x, y, (r + grows * (1 - (1 - t) * (1 - t))) / k, net, (n === 0 ? 0.95 : 0.65) * (1 - t * t), n === 0 ? 4 - 3 * t : 3 - 2 * t]);
        }
    }

    /** The ring of a save is not on the screen yet: it waits for the camera, or for its time. Neither needs a frame. */
    function isLater(p, now) { return !!p.isSaved && (p.start === null || p.start > now); }

    /** True while a pulse in the view is running, or that of a commit waits, something steps back or comes forward, or a name waits to come back: another frame is needed even when nothing else changes. */
    function isAnimating(scene, now) { return scene.glide !== null || fadeAt(scene, now) < 1 || scene.returns < Infinity || scene.names.isWaiting || scene.leaving.length > 0 || scene.live.some(function (p) { return !p.isOutside && !isOver(p, now) && !isLater(p, now); }); }

    /** When the view rests: after a zoom, and later while a replay goes from commit to commit, because the camera goes on with one of the next then. */
    function restOf(scene) { const names = scene.names; return names.zoomedAt + (scene.state.isPlaying && names.zoomedAt - names.steppedAt < REPLAY_MS ? REPLAY_REST_MS : REST_MS); }

    /** While circles get another size new names wait too, but not longer than this: when commits are played, one such movement can follow the other for the whole way. */
    function isResizing(scene, now) { return scene.glide !== null && !!scene.glide.isSizes && now - scene.names.givenAt < REPLAY_REST_MS; }

    /** A zoom is a movement when the frames follow each other. After a pause it is another view. */
    function watchZoom(names, k, step, now) {
        if (step !== names.step) { names.step = step; names.steppedAt = now; }
        if (Math.abs(k / names.zoom - 1) > LEAST_ZOOM && now > names.at && now - names.at < PAUSE_MS) names.zoomedAt = now;
        names.zoom = k;
        names.at = now;
    }

    /** The color of the dot of a file, as the renderer has it: one that is there and not the same has that of how it came to be so. */
    function colorOf(scene, node) {
        const model = scene.model, look = scene.looks && scene.looks.files.get(node), net = look ? look.net : model.net[node], sign = net === activity.model.NET.added || net === activity.model.NET.modified ? look ? look.sign : model.sign[node] : 0;
        return sign === 0 ? net : sign === 1 ? PULSE_STYLES.indexOf('renamed') : activity.model.NET.modified;
    }

    /** Brings the DrawList up to date for this frame. Returns true when it was built again. `transform`: screen = world * k + (x, y). */
    function update(scene, transform, now) {
        watchZoom(scene.names, transform.k, scene.state.step, now);
        goOn(scene, now, transform.k);
        const again = needsBuild(scene, transform, now), pulses = scene.list.pulses, k = transform.k;
        if (again) build(scene, transform, now);
        scene.list.fade = fadeAt(scene, now);
        pulses.count = 0;
        scene.live = scene.live.filter(function (p) { return !isOver(p, now); });
        scene.live.forEach(function (p) { if (!p.isSaved) addCircles(scene, p, transform, now); });
        addSaved(scene, transform, now);
        if (scene.list.fade < 1) scene.levels.ended.forEach(function (at) { pulses.add([at.x, at.y, at.r + FRESH_PX / k, PULSE_STYLES.indexOf('saved'), 1 - scene.list.fade, 1]); });
        // What was thrown away goes at its place and in its size.
        scene.leaving = scene.leaving.filter(function (p) { if (p.start === null) p.start = now; return now - p.start < GONE_MS; });
        scene.leaving.forEach(function (p) { pulses.add([p.x, p.y, p.r, p.net, 0.8 * (1 - (now - p.start) / GONE_MS), 2]); });
        return again;
    }

    /** As `update`, for one picture of a map that does not move: every fade, circle and way to another place is at its end, and every name that has room is there. */
    function still(scene, transform, now) {
        const isReduced = scene.state.reducedMotion;
        if (scene.glide) { scene.glide = null; scene.layout = scene.target; }
        if (scene.levels) scene.levels.start = -Infinity;
        scene.leaving = [];
        scene.live = scene.live.filter(function (p) { return p.start === null || p.start > now; });
        scene.names.zoomedAt = -Infinity;
        scene.dirty = true;
        scene.state.reducedMotion = true; // what is another level now does not begin a fade
        update(scene, transform, now);
        scene.state.reducedMotion = isReduced;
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
        create: create, replace: replace, resize: resize, set: set, discard: discard, update: update, still: still, glide: glide, glideSizes: glideSizes, pulse: pulse, touch: touch, together: together, begun: begun, timeOfCircles: timeOfCircles, arrive: arrive, dropWaiting: dropWaiting, dropSaved: dropSaved, takeWaiting: takeWaiting, wakesAt: wakesAt, isAnimating: isAnimating, hit: hit, displayText: displayText, shortNames: shortNames, titleOf: titleOf,
        NODE_STYLES: NODE_STYLES, EDGE_STYLES: EDGE_STYLES, RING_STYLES: RING_STYLES, LABEL_STYLES: LABEL_STYLES, PULSE_STYLES: PULSE_STYLES, EDIT_KINDS: EDIT_KINDS, MAX_NODE_PULSES: MAX_NODE_PULSES, STRENGTHS: STRENGTHS, CLEAN: CLEAN, levelOf: levelOf, SIGNS: SIGNS, PULSE_MS: PULSE_MS, FADE_MS: FADE_MS, BESIDE_PX: BESIDE_PX
    };
})();
