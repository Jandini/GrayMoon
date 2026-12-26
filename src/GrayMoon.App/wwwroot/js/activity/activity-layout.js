// Branch Activity: where everything is. Pure: the same data and the same snapshot always give the same places. It needs a complete model.
//
// A folder is a bubble: its files lie around a middle point like the seeds of a sunflower. A folder that only leads to one other folder has no
// bubble of its own. Bubbles are packed close to the bubble of the folder above, and all bubbles of a repository lie in one round area around
// the repository. Areas are packed so that repositories that depend on each other are near, those that others build on in the middle.
//
// Nothing moves without a reason. Two rules give that:
// - The arrangement of a repository is made once, for the commits it has at that moment (its basis). Each later commit is added on its
//   own, in order: files take free places in their bubble, a full bubble grows into free space or continues in another one, a new folder takes
//   the nearest free place. A snapshot holds the basis and the place of every repository, so the same picture comes back after a reload.
// - An area that has to grow uses the gap around it first. Then the areas push each other apart, only as far as needed.
// When the commits of the basis themselves were rewritten there is nothing left to repeat: every path keeps its place as long as the page is open
// (`rewritten`), and the snapshot says that this repository has no basis. After a reload it is arranged anew, at the same place.
//
// What a person moved is pinned: it is where the person put it, relative to its repository, whatever else happens. New bubbles keep clear of it. A pin
// knows since which commit it is there (`since` is the number of commits at that moment, and 0 when the basis was arranged around it), and a repository
// knows its `earlier` pins, because where a commit went depends on them. There are at most 2000 pins: then the one moved longest ago goes.
//
// A repository can be there before its history: without commits, and so without anything in it. What was stored about it waits then (`waiting`), is in every
// snapshot as it was, and is applied by the `update` that brings the commits, as `create` would have done.
//
// `update` works on the repositories whose commits changed and adds the new ones. The first layout of a large Workspace takes long, so it can be made in
// parts: `begin`, then `advance` until it says true. The result is the same for all ways to divide it.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const GOLDEN = Math.PI * (3 - Math.sqrt(5)), FULL = 2 * Math.PI;
    const FILE_R = 4, FOLDER_R = 5, REPOSITORY_R = 11;
    const FILE_STEP = 7.2; // files are about twice this far apart
    const PAD = 5, BUBBLE_GAP = 12, REPOSITORY_GAP = 44, MOST_REPOSITORY_GAP = 110, LEAST_GAP = 10, EMPTY_R = 30;
    const GOAL_WEIGHT = 0.2; // how much a place near the middle of everything counts against one near the folder above
    const CROWDED = 64; // a bubble with more files than this packs them closer and draws them smaller
    const WIDE = 1.45; // screens are wider than high, and so is the map
    const NO_SHIFT = { x: 0, y: 0 };
    const BUBBLES_IN_STEP = 200, SNAPSHOT_VERSION = 1, MOST_DISTANCE = 1e6, MOST_EARLIER = 200, MOST_PINS = 2000, LATER = Number.MAX_SAFE_INTEGER;
    const RIM = 8; // from the outermost bubble to the edge of the area

    function innerSlots(isRepository) { const r = (isRepository ? REPOSITORY_R : FOLDER_R) + FILE_R + PAD; return r * r / (FILE_STEP * FILE_STEP); }
    function scaleFor(capacity) { return capacity <= CROWDED ? 1 : Math.pow(CROWDED / capacity, 0.18); }

    /** Places in a bubble for so many files, with room for about a fifth more. Few different sizes, so that a small difference changes nothing. */
    function capacityFor(files) {
        let capacity = 3;
        while (capacity < files * 1.2) capacity = Math.ceil(capacity * 1.3);
        return capacity;
    }

    function radiusFor(capacity, scale, inner) { return capacity === 0 ? Math.sqrt(inner) * FILE_STEP - FILE_R : FILE_STEP * scale * Math.sqrt(capacity - 1 + inner / (scale * scale)) + FILE_R * scale + PAD; }

    function hash(text) {
        let h = 2166136261;
        for (let i = 0; i < text.length; i++) h = Math.imul(h ^ text.charCodeAt(i), 16777619);
        return h >>> 0;
    }

    function order(a, b) { return a < b ? -1 : a > b ? 1 : 0; }

    /** `snapshot`: what `snapshot()` returned for this Workspace or Feature earlier, or null for a new arrangement of everything. */
    function create(model, snapshot) { return finish(begin(model, snapshot)); }

    /** The layout for newer data of the same context. Everything that is in both stays where it is. */
    function update(layout, model) { return finish(begin(model, null, layout)); }

    /**
     * The same in parts: with `snapshot` like `create`, with `previous` like `update`. Call `advance` until it returns true, then the result is in
     * `work.layout`; until then it is null. `work.share` goes from 0 to 1.
     *
     * Meanwhile the person can go on with `previous`. When something was moved, let go, unpinned or opened there, or when nodes were added to one of the two
     * models, the next `advance` starts again from what is there now (`work.share` goes back), so the result has it. That ends when the person stops.
     * Do not call `advance` while something is dragged: every move would start it again. Show the result in the same turn in which `advance` returns true.
     * Entries that were opened are not in the result, as in every layout for newer data: open them there again.
     */
    function begin(model, snapshot, previous) {
        if (!activity.model.isComplete(model)) throw new Error('The layout needs the complete data.');
        const work = { layout: null, share: 0, steps: null, seen: '', model: model, snapshot: readSnapshot(snapshot), previous: previous || null };
        start(work);
        return work;
    }

    function start(work) {
        work.share = 0;
        work.seen = sourcesOf(work);
        work.steps = arrange(work.model, work.snapshot, work.previous);
    }

    /** Changes with everything that a layout in the making has read or will read. */
    function sourcesOf(work) { return [work.model.nodeCount].concat(work.previous ? [work.previous.revision, work.previous.model.nodeCount] : []).join(); }

    /** Goes on until the work is done (true) or `isOutOfTime` returns true (false). It is asked after every small step, so a call can take a little longer. */
    function advance(work, isOutOfTime) {
        if (!work.layout && work.seen !== sourcesOf(work)) start(work);
        while (!work.layout) {
            const next = work.steps.next();
            if (next.done && !next.value) throw new Error('This layout failed before.');
            if (next.done) { work.layout = next.value; work.share = 1; work.steps = work.previous = null; } else {
                work.share = next.value;
                if (isOutOfTime && isOutOfTime()) return false;
            }
        }
        return true;
    }

    function finish(work) { advance(work, null); return work.layout; }

    function isPlace(value) { return !!value && Number.isFinite(value.x) && Number.isFinite(value.y) && Math.abs(value.x) <= MOST_DISTANCE && Math.abs(value.y) <= MOST_DISTANCE; }
    function isCount(value) { return Number.isInteger(value) && value >= 0; }

    /**
     * What is usable of a stored snapshot. It comes from a storage that others can write to and that can be cut off, so an entry that is damaged is left
     * out on its own: a repository without a place gets a new one, one without a basis is arranged anew at its place, a pin is gone.
     */
    function readSnapshot(stored) {
        const result = { repositories: new Map(), pins: [] };
        if (!stored || stored.version !== SNAPSHOT_VERSION) return result;
        (Array.isArray(stored.repositories) ? stored.repositories : []).forEach(function (r) {
            if (!isPlace(r) || !Number.isInteger(r.id) || result.repositories.has(r.id)) return;
            const earlier = r.earlier === undefined ? [] : r.earlier;
            const whole = isCount(r.commits) && (r.commits === 0 || typeof r.sha === 'string') && Array.isArray(earlier) &&
                earlier.length <= MOST_EARLIER && earlier.every(function (p) { return isPlace(p) && typeof p.path === 'string' && isCount(p.since) && isCount(p.until); });
            result.repositories.set(r.id, {
                x: r.x, y: r.y, commits: whole ? r.commits : null, sha: whole && r.commits > 0 ? r.sha : null,
                earlier: whole ? earlier.map(function (p) { return { path: p.path, x: p.x, y: p.y, since: p.since, until: p.until }; }) : []
            });
        });
        // The newest are at the end.
        const pins = Array.isArray(stored.pins) ? stored.pins : [];
        for (let i = pins.length - 1; i >= 0 && result.pins.length < MOST_PINS; i--) {
            const p = pins[i];
            if (isPlace(p) && Number.isInteger(p.repositoryId) && typeof p.path === 'string') {
                result.pins.push({ repositoryId: p.repositoryId, path: p.path, x: p.x, y: p.y, since: isCount(p.since) ? p.since : Infinity });
            }
        }
        result.pins.reverse();
        return result;
    }

    function* arrange(model, snapshot, previous) {
        const size = model.parent.length, count = model.repoCount;
        const layout = {
            model: model, revision: 1,
            x: new Float64Array(size), y: new Float64Array(size), // of files; a folder is at its bubble
            bubbles: [], hub: new Int32Array(size).fill(-1), filling: new Int32Array(size).fill(-1), bubbleOf: new Int32Array(size).fill(-1), slot: new Int32Array(size),
            bubblesIn: new Int32Array(size), // folders with a bubble, at any depth, itself included
            filled: 0, // changes when files were added to bubbles
            repositories: [],
            pins: new Map(), // by repository id and path, the one moved longest ago first
            pinsOf: new Map(), // the same for each repository id
            lastSettle: { moved: 0, distance: 0, overlaps: [] },
            commitOf: commitOfFiles(model), shas: shasOfRepositories(model)
        };
        yield 0;
        (previous ? Array.from(previous.pins.values()) : snapshot.pins).forEach(function (p) { addPin(layout, Object.assign({}, p)); });
        yield* part(activity.model.indexPathsInSteps(model), 0); // also without a pin: the first drag needs it, and has no time for it
        const mapped = previous ? yield* part(activity.model.mapNodesInSteps(model, previous.model), 0) : null, now = previous ? new Int32Array(previous.model.parent.length).fill(-1) : null;
        if (previous) for (let id = 0; id < mapped.length; id++) if (mapped[id] >= 0) now[mapped[id]] = id;
        yield 0;
        const grown = [], added = [], still = new Set();
        for (let r = 0; r < count; r++) {
            const id = model.manifest.repositories[r].id, shas = layout.shas[r], files = filesByCommit(layout, r), r0 = previous ? mapped[r] : -1;
            const before = r0 >= 0 ? previous.repositories[r0] : null, stored = (before && before.waiting) || snapshot.repositories.get(id) || null;
            const arrives = before !== null && previous.shas[r0].length === 0 && shas.length > 0; // there was nothing in it that could stay where it is
            const area = {
                id: id, x: 0, y: 0, cx: 0, cy: 0, r: EMPTY_R, reach: EMPTY_R, bubbles: [], commits: shas.length, sha: null, earlier: [], rewritten: false,
                placed: 0, // the last commit that needed room: a new bubble or a larger one
                waiting: null, // what was stored, until there are commits for it
                closed: null // the arrangement before folders were opened: only that goes into newer data
            };
            layout.repositories.push(area);
            yield r / count;
            const share = function (steps) { return part(steps, r / count); };
            if (before && !arrives) {
                const old = previous.shas[r0];
                let same = 0;
                while (same < old.length && same < shas.length && old[same] === shas[same]) same++;
                if (same === old.length && sameFiles(layout, r, previous, r0, mapped, same)) {
                    yield r / count;
                    yield* share(copyRepository(layout, r, previous, r0, now));
                    if (same === shas.length) still.add(r);
                    yield* share(addCommits(layout, r, files, same, null));
                } else if (before.commits !== null && same >= before.commits && sameFiles(layout, r, previous, r0, mapped, before.commits)) {
                    area.commits = before.commits;
                    area.earlier = before.earlier.map(function (p) { return Object.assign({}, p); });
                    trimPins(layout, r, same);
                    yield* share(repeat(layout, r, files));
                } else {
                    // The basis itself was rewritten while the person looks at it: every path that is still there keeps its place. That is also so when all
                    // commits are gone, as after a reset to the parent: the basis is gone afterwards, and commits that come back are arranged anew.
                    newBubble(layout, r, r, 0, 0, 0);
                    area.commits = null;
                    area.rewritten = true;
                    yield r / count;
                    yield* share(carry(layout, r, previous, r0, now));
                    trimPins(layout, r, shas.length);
                    yield* share(addCommit(layout, r, files.flat().filter(function (node) { return layout.bubbleOf[node] < 0; }), null, createSpace(layout, r)));
                }
            } else {
                const known = stored && stored.commits !== null && stored.commits <= shas.length && (stored.commits === 0 || shas[stored.commits - 1] === stored.sha);
                if (known) { area.commits = stored.commits; area.earlier = copyEntry(stored).earlier; }
                if (stored && shas.length === 0) area.waiting = copyEntry(stored);
                else trimPins(layout, r, known ? shas.length : 0); // 0: a new basis is arranged around the pins that are there
                yield* share(repeat(layout, r, files));
            }
            area.sha = area.commits ? shas[area.commits - 1] : null;
            const pin = layout.pins.get(id + '/'), place = pin || (arrives && stored) || before || stored;
            if (place) { area.x = place.x; area.y = place.y; } else added.push(r);
            // Those that grow under the eyes of a person push harder. One that arrives does not: the others are what the person looks at.
            if (place && !arrives && (!before || before.r < area.r)) grown.push(r);
            yield r / count;
        }
        yield* part(placeRepositories(layout, added), 1);
        const gone = previous && previous.repositories.length !== still.size;
        if (!previous || gone || grown.length > 0 || added.length > 0) yield* part(settleInSteps(layout, grown), 1); else layout.lastSettle.overlaps = overlaps(layout);
        for (let r = 0; r < count; r++) {
            const before = still.has(r) ? previous.repositories[mapped[r]] : null;
            if (before && !before.closed && before.x === layout.repositories[r].x && before.y === layout.repositories[r].y) copyPlaces(layout, r, previous, mapped); else yield* part(locateInSteps(layout, r), 1);
            yield 1;
        }
        return layout;
    }

    /** Passes the steps of a part on, with the share of the whole. */
    function* part(steps, share) {
        for (; ;) {
            const next = steps.next();
            if (next.done) return next.value;
            yield share;
        }
    }

    /** Arranges the basis and adds every later commit. */
    function* repeat(layout, r, files) {
        const area = layout.repositories[r], space = createSpace(layout, r);
        area.placed = area.commits;
        newBubble(layout, r, r, 0, 0, 0);
        yield* arrangeRepository(layout, r, files.slice(0, area.commits + 1).flat(), space);
        enclose(layout, area);
        yield* addCommits(layout, r, files, area.commits, space);
    }

    function* addCommits(layout, r, files, from, space) {
        for (let commit = from + 1; commit < files.length; commit++) {
            if (!files[commit]) continue;
            space = space || createSpace(layout, r);
            yield* addCommit(layout, r, files[commit], commit, space);
        }
    }

    /** For every file the number of the commit, in its repository, that names it first. 0 for everything else. */
    function commitOfFiles(model) {
        const spine = new Int32Array(model.nodeCount);
        for (let e = 0; e < model.eventCount; e++) {
            const at = model.stepSpine[model.eventStep[e]], node = model.eventNode[e], from = model.eventFrom[e];
            if (spine[node] === 0) spine[node] = at;
            if (from >= 0 && spine[from] === 0) spine[from] = at;
        }
        return spine;
    }

    /** The files of a repository by the number of the commit that names them first. */
    function filesByCommit(layout, r) {
        const files = [], model = layout.model;
        for (let id = model.firstNode[r]; id < model.firstNode[r + 1]; id++) {
            const commit = layout.commitOf[id];
            if (commit === 0) continue;
            if (files[commit]) files[commit].push(id); else files[commit] = [id];
        }
        return files;
    }

    /** Whether the first `commits` commits of a repository name the same files in both layouts. The same SHA can come with fewer files than before. */
    function sameFiles(layout, r, previous, r0, mapped, commits) {
        const model = layout.model, old = previous.model;
        let left = 0;
        for (let id = old.firstNode[r0]; id < old.firstNode[r0 + 1]; id++) if (previous.commitOf[id] > 0 && previous.commitOf[id] <= commits) left++;
        for (let id = model.firstNode[r]; id < model.firstNode[r + 1]; id++) {
            const commit = layout.commitOf[id];
            if (commit === 0 || commit > commits) continue;
            if (mapped[id] < 0 || previous.commitOf[mapped[id]] !== commit) return false;
            left--;
        }
        return left === 0;
    }

    function shasOfRepositories(model) {
        const result = [];
        for (let r = 0; r < model.repoCount; r++) result.push([]);
        for (let s = 0; s < model.stepCount; s++) result[model.stepRepo[s]].push(model.stepSha[s]);
        return result;
    }

    // Bubbles. Their places are relative to the repository.

    function newBubble(layout, r, folder, capacity, x, y) {
        const inner = innerSlots(folder < layout.model.repoCount), number = layout.bubbles.length, first = layout.hub[folder] < 0;
        const bubble = { repository: r, folder: folder, first: first, parent: -1, rx: x, ry: y, r: 0, capacity: 0, scale: 1, inner: inner, turn: hash(layout.model.name[folder]) % 628 / 100, used: 0, files: [], x: 0, y: 0, reach: 0 };
        sizeBubble(bubble, capacity);
        layout.bubbles.push(bubble);
        layout.repositories[r].bubbles.push(number);
        layout.filling[folder] = number;
        if (first) countBubble(layout, folder, number);
        return bubble;
    }

    function countBubble(layout, folder, number) {
        layout.hub[folder] = number;
        for (let id = folder; id >= 0; id = layout.model.parent[id]) layout.bubblesIn[id]++;
    }

    /** The size of a bubble that is still empty. */
    function sizeBubble(bubble, capacity) {
        bubble.capacity = capacity;
        bubble.scale = scaleFor(capacity);
        bubble.r = radiusFor(capacity, bubble.scale, bubble.inner);
    }

    function fill(layout, number, node) {
        const bubble = layout.bubbles[number];
        layout.bubbleOf[node] = number;
        layout.slot[node] = bubble.used;
        bubble.files[bubble.used++] = node;
    }

    /** The place of a file, relative to the repository. */
    function slotIn(bubble, slot) {
        const angle = slot * GOLDEN + bubble.turn, d = FILE_STEP * bubble.scale * Math.sqrt(slot + bubble.inner / (bubble.scale * bubble.scale));
        return { x: bubble.rx + Math.cos(angle) * d, y: bubble.ry + Math.sin(angle) * d };
    }

    /** The bubble of the nearest folder above that has one. */
    function bubbleAbove(layout, folder) {
        let id = layout.model.parent[folder];
        while (id >= 0 && layout.hub[id] < 0) id = layout.model.parent[id];
        return id < 0 ? -1 : layout.hub[id];
    }

    /** The bubble that stands for a folder: its own, or that of the only folder it leads to. -1 when there is none. */
    function bubbleFor(layout, node) {
        let id = node;
        while (id >= 0 && layout.hub[id] < 0) {
            let next = -1;
            for (let c = layout.model.firstChild[id]; c >= 0 && next < 0; c = layout.model.nextSibling[c]) if (layout.bubblesIn[c] > 0) next = c;
            id = next;
        }
        return id < 0 ? -1 : layout.hub[id];
    }

    function groupByFolder(model, nodes) {
        const groups = new Map();
        nodes.forEach(function (node) { const f = model.parent[node]; if (groups.has(f)) groups.get(f).push(node); else groups.set(f, [node]); });
        return groups;
    }

    // An index of circles, to ask what covers a point without looking at all of them. Circles of about the same size share a grid whose cells are at least
    // twice as wide as their radius (64 for the common ones), so a point has few of them around it whatever the sizes are.

    function createField() { return { grids: new Map(), of: new Map() }; }
    function sizeOf(r) { return Math.max(6, Math.ceil(Math.log2(r)) + 1); }
    /** A small whole number, which is quick to look up. Cells very far from each other can have the same one: that costs a look and is no error. */
    function keyOf(cx, cy) { return (cx & 32767) << 15 | cy & 32767; }

    function addTo(field, x, y, r, bubble) {
        const item = { x: x, y: y, r: r, bubble: bubble }, size = sizeOf(r);
        if (bubble) field.of.set(bubble, item);
        let grid = field.grids.get(size);
        if (!grid) field.grids.set(size, grid = { cell: Math.pow(2, size), cells: new Map() });
        const key = keyOf(Math.floor(x / grid.cell), Math.floor(y / grid.cell));
        if (grid.cells.has(key)) grid.cells.get(key).push(item); else grid.cells.set(key, [item]);
    }

    function resize(field, bubble) {
        const item = field.of.get(bubble), grid = field.grids.get(sizeOf(item.r)), list = grid.cells.get(keyOf(Math.floor(item.x / grid.cell), Math.floor(item.y / grid.cell)));
        list.splice(list.indexOf(item), 1);
        addTo(field, item.x, item.y, bubble.r, bubble);
    }

    /** Calls `visit` for every circle that is nearer to the point than `reach`, measured from its edge. */
    function near(field, x, y, reach, visit) {
        function look(cell) { for (let i = 0; i < cell.length; i++) if (square(cell[i].x - x) + square(cell[i].y - y) < square(cell[i].r + reach)) visit(cell[i]); }
        field.grids.forEach(function (grid) {
            const far = reach + grid.cell / 2, x1 = Math.floor((x + far) / grid.cell), y0 = Math.floor((y - far) / grid.cell), y1 = Math.floor((y + far) / grid.cell);
            let cx = Math.floor((x - far) / grid.cell);
            if ((x1 - cx + 1) * (y1 - y0 + 1) > grid.cells.size) { grid.cells.forEach(look); return; }
            for (; cx <= x1; cx++) {
                for (let cy = y0; cy <= y1; cy++) {
                    const cell = grid.cells.get(keyOf(cx, cy));
                    if (cell) look(cell);
                }
            }
        });
    }

    // The space of a repository while bubbles are added: the arranged bubbles, and what is shown somewhere else because a person moved it.

    function createSpace(layout, r) {
        const space = { arranged: createField(), shown: null, shifts: new Map(), full: [], pins: pinsIn(layout, r) };
        layout.repositories[r].bubbles.forEach(function (n) { addBubble(layout, space, layout.bubbles[n]); });
        return space;
    }

    function addBubble(layout, space, bubble) {
        addTo(space.arranged, bubble.rx, bubble.ry, bubble.r, bubble);
        if (!space.shown) return;
        const shift = shiftOf(layout, space.shifts, bubble.folder);
        addTo(space.shown, bubble.rx + shift.x, bubble.ry + shift.y, bubble.r, bubble);
    }

    /** From here on the space has the pins that were there when `commit` was added; null for those of today. */
    function usePins(layout, r, space, commit) {
        const pins = pinsAt(layout, r, space.pins, commit);
        if (pins.length === 0 && !space.shown) return;
        const shifts = shiftsOf(layout, r, pins);
        if (space.shown && shifts.size === space.shifts.size && Array.from(shifts).every(function (e) { const s = space.shifts.get(e[0]); return s && s.x === e[1].x && s.y === e[1].y; })) return;
        space.shifts = shifts;
        space.shown = null;
        if (space.shifts.size === 0) return;
        space.shown = createField();
        layout.repositories[r].bubbles.forEach(function (n) {
            const bubble = layout.bubbles[n], shift = shiftOf(layout, space.shifts, bubble.folder);
            addTo(space.shown, bubble.rx + shift.x, bubble.ry + shift.y, bubble.r, bubble);
        });
        space.shifts.forEach(function (shift, node) {
            if (layout.hub[node] >= 0) return;
            const at = slotIn(layout.bubbles[layout.bubbleOf[node]], layout.slot[node]);
            addTo(space.shown, at.x + shift.x, at.y + shift.y, FILE_R, null);
        });
    }

    /** The pins of folders and files in a repository. */
    function pinsIn(layout, r) {
        const own = layout.pinsOf.get(layout.repositories[r].id);
        return own ? Array.from(own.values()).filter(function (pin) { return pin.path !== ''; }) : [];
    }

    /** Those of them that were there when `commit` was added, with the earlier ones; all of today for null. */
    function pinsAt(layout, r, pins, commit) {
        if (commit === null) return pins;
        return pins.filter(function (pin) { return pin.since < commit; }).concat(layout.repositories[r].earlier.filter(function (pin) { return pin.since < commit && commit <= pin.until; }));
    }

    /** How far each pinned node is from its arranged place. */
    function shiftsOf(layout, r, pins) {
        const shifts = new Map();
        pins.forEach(function (pin) {
            const node = activity.model.nodeAt(layout.model, layout.repositories[r].id, pin.path); // -1 when the path is not in this data; it can come back
            if (node < 0 || node >= layout.hub.length || (layout.hub[node] < 0 && layout.bubbleOf[node] < 0)) return;
            const own = layout.hub[node] >= 0 ? layout.bubbles[layout.hub[node]] : null, at = own ? { x: own.rx, y: own.ry } : slotIn(layout.bubbles[layout.bubbleOf[node]], layout.slot[node]);
            shifts.set(node, { x: pin.x - at.x, y: pin.y - at.y });
        });
        return shifts;
    }

    function shiftOf(layout, shifts, node) {
        if (shifts.size > 0) for (let id = node; id >= layout.model.repoCount; id = layout.model.parent[id]) if (shifts.has(id)) return shifts.get(id);
        return NO_SHIFT;
    }

    /**
     * What a new bubble of this size in `folder` must not cover, for `findSpot`: arranged bubbles, and at the place where it is shown the shown ones.
     * `isPinned`: it is shown where a person put it, wherever it is arranged.
     */
    function blockedBy(layout, space, folder, radius, except, isPinned) {
        const shift = shiftOf(layout, space.shifts, folder), extra = radius + BUBBLE_GAP;
        const full = fullRing(space, radius);
        const together = except !== null && shiftOf(layout, space.shifts, except.folder) === shift; // it is shown with the new one, at the same distance
        const blocked = function (x, y, visit) {
            if (full > 0) visit(0, 0, full);
            near(space.arranged, x, y, extra, function (o) { if (o.bubble !== except) visit(o.x, o.y, o.r + extra); });
            if (space.shown && !isPinned) near(space.shown, x + shift.x, y + shift.y, extra, function (o) { if (!together || o.bubble !== except) visit(o.x - shift.x, o.y - shift.y, o.r + extra); });
        };
        blocked.full = full;
        return blocked;
    }

    /**
     * All bubbles of a repository at once, for the files of its basis. The result depends on the paths and not on the order of the commits. Pins that were
     * there before have their places already, and everything that is not in them goes around them.
     */
    function* arrangeRepository(layout, r, files, space) {
        const model = layout.model, area = layout.repositories[r], own = groupByFolder(model, files), folders = new Map([[r, []]]), needs = new Map();
        own.forEach(function (_, folder) {
            for (let id = folder, below = -1; ; below = id, id = model.parent[id]) {
                const known = folders.has(id);
                if (!known) folders.set(id, []);
                if (below >= 0) folders.get(id).push(below);
                if (known) break;
            }
        });
        yield;
        // From the leaves up: how much space a folder needs with everything in it.
        const upwards = Array.from(folders.keys()).sort(function (a, b) { return b - a; });
        for (let at = 0; at < upwards.length; at++) {
            const id = upwards[at], below = folders.get(id), count = own.has(id) ? own.get(id).length : 0, has = id === r || count > 0 || below.length > 1, capacity = count ? capacityFor(count) : 0;
            const radius = has ? radiusFor(capacity, scaleFor(capacity), innerSlots(id === r)) : 0, children = [];
            let area = has ? square(radius + BUBBLE_GAP / 2) : 0;
            // The rows of a path table can be in another order next time, and sums depend on the order.
            below.sort(function (a, b) { return order(model.name[a], model.name[b]); }).forEach(function (c) {
                const s = needs.get(c);
                area += s.area;
                if (s.has) children.push(c); else s.children.forEach(function (d) { children.push(d); });
            });
            const paths = new Map(children.map(function (c) { return [c, activity.model.pathOf(model, c)]; }));
            children.sort(function (a, b) { return needs.get(b).area - needs.get(a).area || order(paths.get(a), paths.get(b)); });
            needs.set(id, { has: has, radius: radius, area: area, children: children, capacity: capacity });
            if (at % 200 === 199) yield;
        }

        // From the repository outwards, the largest first. Every bubble goes next to the one above it, on the side where the others are:
        // that way a long branch curls up instead of leaving the area.
        const pinned = new Map(), pins = pinsAt(layout, r, space.pins, area.commits);
        if (pins.length > 0) {
            const known = new Set(files);
            space.shown = createField();
            pins.forEach(function (pin) {
                const node = activity.model.nodeAt(model, area.id, pin.path), s = needs.get(node);
                if (s && s.has) pinned.set(node, pin);
                if ((s && s.has) || known.has(node)) addTo(space.shown, pin.x, pin.y, s && s.has ? s.radius : FILE_R, null);
            });
        }
        const waiting = [r], turn = hash(model.name[r]) % 628 / 100, middle = { x: Math.cos(turn), y: Math.sin(turn), weight: 1 };
        sizeBubble(layout.bubbles[layout.hub[r]], needs.get(r).capacity);
        for (let at = 0; at < waiting.length; at++) {
            const id = waiting[at], s = needs.get(id);
            if (id !== r) {
                const from = layout.bubbles[bubbleAbove(layout, id)], blocked = blockedBy(layout, space, id, s.radius, null, pinned.has(id));
                const spot = findSpot(from.rx, from.ry, from.r + BUBBLE_GAP + s.radius, { x: middle.x / middle.weight, y: middle.y / middle.weight }, blocked);
                newBubble(layout, r, id, s.capacity, spot.x, spot.y);
                if (pinned.has(id)) space.shifts.set(id, { x: pinned.get(id).x - spot.x, y: pinned.get(id).y - spot.y });
            }
            const bubble = layout.bubbles[layout.hub[id]], weight = square(bubble.r);
            addBubble(layout, space, bubble);
            middle.x += bubble.rx * weight;
            middle.y += bubble.ry * weight;
            middle.weight += weight;
            byName(model, own.get(id) || []).forEach(function (node) { fill(layout, layout.hub[id], node); });
            s.children.forEach(function (c) { waiting.push(c); });
            yield;
        }
        space.shown = null; // the next commit can have other pins
        space.shifts = new Map();
    }

    function byName(model, nodes) { return nodes.sort(function (a, b) { return order(model.name[a], model.name[b]); }); }

    /**
     * How far around the middle of the repository there is no space for a bubble of this size. The search for a place skips that. Space only gets less,
     * so the space keeps what was found for the next one. What a person moved only takes more of it.
     */
    function fullRing(space, radius) {
        const full = space.full, extra = radius + BUBBLE_GAP;
        const blocked = function (x, y, visit) { near(space.arranged, x, y, extra, function (o) { visit(o.x, o.y, o.r + extra); }); };
        let known = full.find(function (f) { return f.radius === radius; });
        if (!known) full.push(known = { radius: radius, ring: 1, angle: 0 });
        full.forEach(function (f) { if (f.radius < radius) known.ring = Math.max(known.ring, f.ring); });
        for (; ;) {
            const next = known.ring * 1.03 + 1, turned = freeAngle(blocked, 0, 0, known.angle, next, FULL);
            if (turned !== null) { known.angle += turned; return known.ring; } // most likely it is free there the next time, too
            known.ring = next;
        }
    }

    /**
     * Adds the new files of one commit (or, with null, the entries of an opened folder). No bubble that is there already moves. The files are taken by
     * their paths, so that the same commit gives the same places in any data.
     */
    function* addCommit(layout, r, nodes, commit, space) {
        const model = layout.model, area = layout.repositories[r], groups = [];
        if (nodes.length === 0) return;
        groupByFolder(model, nodes).forEach(function (files, folder) { groups.push({ folder: folder, path: activity.model.pathOf(model, folder), files: byName(model, files) }); });
        groups.sort(function (a, b) { return order(a.path, b.path); });
        usePins(layout, r, space, commit);
        for (let g = 0; g < groups.length; g++) {
            const folder = groups[g].folder, files = groups[g].files, count = area.bubbles.length, isFull = layout.hub[folder] < 0 || needsRoom(layout, folder, files.length);
            if (isFull && commit !== null) area.placed = commit;
            if (layout.hub[folder] < 0) open(layout, r, folder, capacityFor(files.length), space);
            const bubble = layout.bubbles[layout.filling[folder]];
            if (bubble.used + files.length > bubble.capacity) enlarge(layout, space, bubble, bubble.used + files.length);
            include(layout, area, bubble);
            let next = 0;
            while (next < files.length && bubble.used < bubble.capacity) fill(layout, layout.filling[folder], files[next++]);
            if (next < files.length) {
                // The rest goes on next to it, with at least half as much room as was needed so far.
                const capacity = capacityFor(Math.max(files.length - next, Math.min(bubble.used, CROWDED) / 2));
                addNear(layout, r, folder, capacity, layout.bubbles[layout.hub[folder]], null, space);
                while (next < files.length) fill(layout, layout.filling[folder], files[next++]);
            }
            for (let n = count; n < area.bubbles.length; n++) include(layout, area, layout.bubbles[area.bubbles[n]]);
            yield;
        }
        if (area.wide) enclose(layout, area);
    }

    function needsRoom(layout, folder, files) { const bubble = layout.bubbles[layout.filling[folder]]; return bubble.used + files > bubble.capacity; }

    /** A bubble for a folder that had none, and before it one for the folder where its path leaves the path of another bubble. */
    function open(layout, r, folder, capacity, space) {
        const model = layout.model;
        for (let id = model.parent[folder]; layout.hub[id] < 0; id = model.parent[id]) if (layout.bubblesIn[id] > layout.bubblesIn[folder]) { open(layout, r, id, 0, space); break; }
        const inside = bubbleFor(layout, folder);
        addNear(layout, r, folder, capacity, layout.bubbles[bubbleAbove(layout, folder)], inside < 0 ? null : layout.bubbles[inside], space);
    }

    /** A new bubble at a free place next to another one, preferably towards `target`, else towards the middle of the area. */
    function addNear(layout, r, folder, capacity, from, target, space) {
        const area = layout.repositories[r], radius = radiusFor(capacity, scaleFor(capacity), innerSlots(folder < layout.model.repoCount)), blocked = blockedBy(layout, space, folder, radius, from, false);
        const spot = findSpot(from.rx, from.ry, from.r + BUBBLE_GAP + radius, target ? { x: target.rx, y: target.ry } : { x: area.cx, y: area.cy }, blocked);
        addBubble(layout, space, newBubble(layout, r, folder, capacity, spot.x, spot.y));
    }

    /** More places in a bubble, as far as the space around it is free. The files that are in it stay. */
    function enlarge(layout, space, bubble, files) {
        const most = radiusFor(capacityFor(files), bubble.scale, bubble.inner);
        let free = Infinity;
        function look(field, x, y) {
            if (field) near(field, x, y, most + BUBBLE_GAP, function (o) { if (o.bubble !== bubble) free = Math.min(free, distance(o.x, o.y, x, y) - o.r - BUBBLE_GAP / 2); });
        }
        const shift = shiftOf(layout, space.shifts, bubble.folder);
        look(space.arranged, bubble.rx, bubble.ry);
        look(space.shown, bubble.rx + shift.x, bubble.ry + shift.y);
        const fits = Math.floor(square(Math.max(0, free - FILE_R * bubble.scale - PAD) / (FILE_STEP * bubble.scale)) - bubble.inner / square(bubble.scale) + 1);
        const capacity = Math.min(capacityFor(files), fits);
        if (capacity <= bubble.capacity) return;
        bubble.capacity = capacity;
        bubble.r = radiusFor(capacity, bubble.scale, bubble.inner);
        [space.arranged, space.shown].forEach(function (field) {
            if (field) resize(field, bubble);
        });
    }

    /** Takes over everything of a repository from an earlier layout with the same files. `now`: for every node there the one here, or -1. */
    function* copyRepository(layout, r, previous, r0, now) {
        const area = layout.repositories[r], old = previous.repositories[r0], first = layout.bubbles.length, from = old.closed || old, bubbles = old.closed ? old.closed.bubbles : bubblesOf(previous, old);
        const numbers = new Map(old.bubbles.map(function (n, i) { return [n, first + i]; }));
        for (let i = 0; i < bubbles.length; i++) {
            const was = bubbles[i], number = layout.bubbles.length, files = [];
            const bubble = Object.assign({}, was, { repository: r, folder: now[was.folder], parent: numbers.has(was.parent) ? numbers.get(was.parent) : -1, files: files });
            layout.bubbles.push(bubble);
            area.bubbles.push(number);
            layout.filling[bubble.folder] = number;
            if (bubble.first) countBubble(layout, bubble.folder, number);
            was.files.forEach(function (node, slot) {
                files[slot] = now[node];
                layout.bubbleOf[now[node]] = number;
                layout.slot[now[node]] = slot;
            });
            if (i % BUBBLES_IN_STEP === BUBBLES_IN_STEP - 1) yield;
        }
        ['cx', 'cy', 'r', 'reach'].forEach(function (field) { area[field] = from[field]; });
        ['commits', 'rewritten', 'placed'].forEach(function (field) { area[field] = old[field]; });
        if (old.waiting) area.waiting = copyEntry(old.waiting);
        area.earlier = old.earlier.map(function (p) { return Object.assign({}, p); });
    }

    function copyEntry(entry) { return Object.assign({}, entry, { earlier: entry.earlier.map(function (p) { return Object.assign({}, p); }) }); }

    function bubblesOf(layout, area) { return area.bubbles.map(function (n) { return layout.bubbles[n]; }); }

    /** The world coordinates of a copied repository that did not move. */
    function copyPlaces(layout, r, previous, mapped) {
        const model = layout.model;
        for (let id = model.firstNode[r]; id < model.firstNode[r + 1]; id++) if (layout.bubbleOf[id] >= 0) { layout.x[id] = previous.x[mapped[id]]; layout.y[id] = previous.y[mapped[id]]; }
        layout.repositories[r].bubbles.forEach(function (n, i) { const at = previous.bubbles[previous.repositories[mapped[r]].bubbles[i]]; layout.bubbles[n].x = at.x; layout.bubbles[n].y = at.y; });
    }

    /** Takes over the bubbles and the places of an earlier layout for every path that is still there. */
    function* carry(layout, r, previous, r0, now) {
        const model = layout.model, area = layout.repositories[r], hasFiles = new Uint8Array(model.nodeCount);
        hasFiles[r] = 1;
        for (let id = model.firstNode[r + 1] - 1; id >= model.firstNode[r]; id--) if (model.isFile[id] || hasFiles[id]) hasFiles[model.parent[id]] = 1;
        const numbers = previous.repositories[r0].bubbles;
        for (let i = 0; i < numbers.length; i++) {
            if (i % BUBBLES_IN_STEP === 0) yield;
            const was = previous.bubbles[numbers[i]], folder = now[was.folder];
            const files = was.files.map(function (f) { return now[f] >= 0 && model.isFile[now[f]] ? now[f] : -1; });
            if (folder < 0 || !hasFiles[folder] || (!was.first && files.every(function (f) { return f < 0; }))) continue;
            const number = folder === r && was.first ? layout.hub[r] : layout.bubbles.length;
            const bubble = number < layout.bubbles.length ? layout.bubbles[number] : newBubble(layout, r, folder, was.capacity, was.rx, was.ry);
            ['r', 'capacity', 'scale', 'inner', 'used'].forEach(function (field) { bubble[field] = was[field]; });
            files.forEach(function (node, slot) {
                if (node < 0) return;
                bubble.files[slot] = node; // a file that is gone leaves its place empty
                layout.bubbleOf[node] = number;
                layout.slot[node] = slot;
            });
        }
        enclose(layout, area);
    }

    /** Notes when a new or larger bubble does not fit into the area any more. */
    function include(layout, area, bubble) { if (distance(bubble.rx, bubble.ry, area.cx, area.cy) + bubble.r > area.r - RIM) area.wide = true; }

    /** The smallest circle around all bubbles, found by going to the farthest one in smaller and smaller steps. */
    function enclose(layout, area) {
        const x0 = area.cx, y0 = area.cy;
        // The farthest first: after a way of `gone` from the start, only those can be the farthest that were within twice that way of the first.
        const all = area.bubbles.map(function (n) { const b = layout.bubbles[n]; return { x: b.rx, y: b.ry, r: b.r, far: distance(b.rx, b.ry, x0, y0) + b.r }; }).sort(function (a, b) { return b.far - a.far; });
        let x = x0, y = y0, best = null;
        for (let pass = 0; pass < 60; pass++) {
            const gone = distance(x, y, x0, y0);
            let far = 0, at = null;
            for (let i = 0; i < all.length && all[i].far + 2 * gone + 0.001 >= all[0].far; i++) {
                const d = distance(all[i].x, all[i].y, x, y) + all[i].r;
                if (d > far) { far = d; at = all[i]; }
            }
            if (!best || far < best.r) best = { x: x, y: y, r: far };
            x += (at.x - x) / (pass + 2);
            y += (at.y - y) / (pass + 2);
        }
        area.cx = best.x;
        area.cy = best.y;
        area.r = Math.max(EMPTY_R, best.r + RIM);
        area.wide = false;
    }

    /**
     * The best free point around a middle: not nearer than `first`, near to it, and near to `goal`. `blocked(x, y, visit)` calls `visit(x, y, r)` for
     * every circle to keep out of that has the point (x, y) in it; for others it can. Rings around the middle are tried from the inside out; on a ring
     * the free point nearest to the goal is computed.
     */
    function findSpot(mx, my, first, goal, blocked) {
        const angle = Math.atan2(goal.y - my, goal.x - mx), away = distance(mx, my, goal.x, goal.y), step = Math.max(2, first * 0.04);
        // Around the middle everything is full up to there: no free point is nearer to the goal than `apart`, or nearer to this middle than `start`.
        const full = blocked.full || 0, apart = full - distance(goal.x, goal.y, 0, 0), start = Math.max(first, full - distance(mx, my, 0, 0));
        let best = null, bestCost = Infinity, ring = start, fine = false;
        for (let d = start; d - first + Math.max(0, away - d, apart) * GOAL_WEIGHT < bestCost;) {
            // The farther the turn, the farther from the goal: from `most` on, a point is no better than the best one so far.
            const near = (bestCost - d + first) / GOAL_WEIGHT, most = best === null || away === 0 ? FULL : Math.acos(Math.max(-1, Math.min(1, (d * d + away * away - near * near) / (2 * d * away))));
            const turned = freeAngle(blocked, mx, my, angle, d, most), wide = Math.max(step, d * 0.06);
            if (turned !== null && !fine && d > start) { fine = true; d = Math.max(ring, d - wide) + wide / 4; continue; } // the first free ring is a little nearer
            if (turned === null) {
                if (!fine) ring = d;
            } else {
                const x = mx + Math.cos(angle + turned) * d, y = my + Math.sin(angle + turned) * d, cost = d - first + distance(x, y, goal.x, goal.y) * GOAL_WEIGHT;
                if (cost < bestCost) { bestCost = cost; best = { x: x, y: y }; }
                fine = true;
            }
            d += fine ? Math.max(step, d * 0.02) : wide;
        }
        return best;
    }

    /**
     * The smallest turn from the wanted direction to a free point on the ring around (mx, my); null when there is none before `most`.
     * It goes along the ring in both directions, always on in the one that is behind, and from a covered point to the end of what covers it.
     */
    function freeAngle(blocked, mx, my, angle, d, most) {
        let ahead = 0, back = 0, whole = false, forward = 0, backward = 0;
        /** How far the circles over the point at this turn reach along the ring, in both directions; 0 when it is free. */
        function look(turn) {
            const direction = angle + turn;
            forward = backward = 0;
            blocked(mx + Math.cos(direction) * d, my + Math.sin(direction) * d, function (x, y, keep) {
                const dx = x - mx, dy = y - my, far = Math.sqrt(dx * dx + dy * dy);
                if (Math.abs(far - d) >= keep) return;
                if (far + d <= keep) { whole = true; return; }
                const half = Math.acos(Math.max(-1, Math.min(1, (d * d + far * far - keep * keep) / (2 * d * far)))), off = Math.atan2(dy, dx) - direction;
                const at = off - Math.round(off / FULL) * FULL;
                if (Math.abs(at) >= half) return;
                forward = Math.max(forward, half + at + 1e-9);
                backward = Math.max(backward, half - at + 1e-9);
            });
        }
        look(0);
        if (forward === 0 && !whole) return 0;
        ahead = forward;
        back = backward;
        while (!whole && ahead + back < FULL && Math.min(ahead, back) < most) {
            if (ahead <= back) {
                look(ahead);
                if (forward === 0 && !whole) return ahead;
                ahead += forward;
            } else {
                look(-back);
                if (backward === 0 && !whole) return -back;
                back += backward;
            }
        }
        return null;
    }

    // Repositories.

    /** Places repositories that have no place yet next to those they are connected with. The others stay. */
    function* placeRepositories(layout, added) {
        if (added.length === 0) return;
        const areas = layout.repositories, info = layout.model.manifest.repositories, links = areas.map(function () { return []; });
        info.forEach(function (repository, r) {
            repository.dependsOn.forEach(function (id) {
                const to = layout.model.repoOfId.get(id);
                if (to === undefined || to === r || links[r].indexOf(to) >= 0) return;
                links[r].push(to);
                links[to].push(r);
            });
        });
        const highest = info.reduce(function (most, r) { return Math.max(most, r.level || 0); }, 1), missing = new Set(added);
        const placed = areas.map(function (_, r) { return r; }).filter(function (r) { return !missing.has(r); });
        // Repositories that others build on belong in the middle.
        function pull(r) { return typeof info[r].level === 'number' ? 0.75 - 0.4 * info[r].level / highest : 0.5; }
        const gap = gapFor(areas), widest = added.reduce(function (most, r) { return Math.max(most, areas[r].r); }, 0) + gap, close = new Map();
        // Which placed areas are so close to each other that one more cannot always go between them.
        function note(r) {
            close.set(r, [r]);
            close.forEach(function (own, o) {
                if (o === r || distance(middleX(areas[r]), middleY(areas[r]), middleX(areas[o]), middleY(areas[o])) >= areas[r].r + areas[o].r + 2 * widest) return;
                own.push(r);
                close.get(r).push(o);
            });
        }
        placed.forEach(note);
        while (missing.size > 0) {
            let next = -1, rank = null;
            missing.forEach(function (r) {
                const near = links[r].some(function (o) { return !missing.has(o); });
                const mine = [near ? 1 : 0, areas[r].commits > 0 ? 1 : 0, links[r].length, areas[r].r], by = next < 0 ? 1 : compare(mine, rank);
                if (by > 0 || (by === 0 && order(info[r].name, info[next].name) < 0)) { next = r; rank = mine; }
            });
            const near = links[next].filter(function (o) { return !missing.has(o); }), weight = pull(next);
            const spot = bestTouching(areas, placed, close, areas[next].r + gap, function (x, y) {
                let sum = 0;
                near.forEach(function (o) { sum += apart(x, y, middleX(areas[o]), middleY(areas[o])) - areas[o].r; });
                return (near.length ? sum / Math.sqrt(near.length) : 0) + weight * apart(x, y, 0, 0);
            });
            moveMiddle(areas[next], spot.x, spot.y);
            missing.delete(next);
            placed.push(next);
            note(next);
            yield;
        }
        if (added.length === areas.length) yield* exchange(areas, links, pull, gap);
    }

    /** Between two areas is room for a name when the whole map is on an ordinary screen, and for growth. */
    function gapFor(areas) {
        const space = areas.reduce(function (sum, a) { return sum + square(a.r); }, 0) * Math.PI / 0.6;
        return Math.min(MOST_REPOSITORY_GAP, Math.max(REPOSITORY_GAP, 22 * Math.sqrt(space / (1600 * 850))));
    }

    /** Distance where height counts more than width. */
    function apart(ax, ay, bx, by) { return Math.sqrt(square(ax - bx) + square((ay - by) * WIDE)); }
    function compare(a, b) { for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return a[i] - b[i]; return 0; }

    /** The cheapest free place among those that touch one or two areas. `close`: for every placed area those that can matter next to it. */
    function bestTouching(areas, placed, close, keep, cost) {
        let best = { x: 0, y: 0 }, bestCost = Infinity;
        placed.forEach(function (i) {
            const near = close.get(i).map(function (o) { return { number: o, x: middleX(areas[o]), y: middleY(areas[o]), r: areas[o].r + keep }; }), a = near[0];
            function offer(x, y) {
                const c = cost(x, y);
                if (c >= bestCost || near.some(function (o) { return square(o.x - x) + square(o.y - y) < square(o.r - 0.001); })) return;
                best = { x: x, y: y };
                bestCost = c;
            }
            for (let turn = 0; turn < 8; turn++) offer(a.x + Math.cos(turn * Math.PI / 4) * a.r, a.y + Math.sin(turn * Math.PI / 4) * a.r);
            near.forEach(function (b) {
                const dx = b.x - a.x, dy = b.y - a.y, d2 = dx * dx + dy * dy;
                if (b.number <= i || d2 >= square(a.r + b.r) || d2 <= square(a.r - b.r)) return;
                const along = (d2 + a.r * a.r - b.r * b.r) / (2 * d2), across = Math.sqrt(Math.max(0, a.r * a.r / d2 - along * along));
                offer(a.x + dx * along - dy * across, a.y + dy * along + dx * across);
                offer(a.x + dx * along + dy * across, a.y + dy * along - dx * across);
            });
        });
        return best;
    }

    /** Lets two areas change places when both fit and the connected ones come nearer to each other. */
    function* exchange(areas, links, pull, wanted) {
        const n = areas.length, gap = wanted * 0.8;
        function sum(r, x, y, other, ox, oy) {
            let total = pull(r) * apart(x, y, 0, 0);
            links[r].forEach(function (o) { total += o === other ? apart(x, y, ox, oy) : apart(x, y, middleX(areas[o]), middleY(areas[o])); });
            return total;
        }
        function fits(r, x, y, other) {
            for (let o = 0; o < n; o++) if (o !== r && o !== other && distance(x, y, middleX(areas[o]), middleY(areas[o])) < areas[r].r + areas[o].r + gap) return false;
            return true;
        }
        function costs() { return areas.map(function (area, r) { return sum(r, middleX(area), middleY(area), -1, 0, 0); }); }
        for (let pass = 0, better = true, own = costs(); pass < 4 && better; pass++) {
            better = false;
            for (let a = 0; a < n; a++) {
                for (let b = a + 1; b < n; b++) {
                    if (Math.abs(areas[a].r - areas[b].r) > REPOSITORY_GAP) continue; // they would not fit
                    const ax = middleX(areas[a]), ay = middleY(areas[a]), bx = middleX(areas[b]), by = middleY(areas[b]);
                    const now = own[a] + own[b], then = sum(a, bx, by, b, ax, ay) + sum(b, ax, ay, a, bx, by);
                    if (then >= now - 1 || !fits(a, bx, by, b) || !fits(b, ax, ay, a)) continue;
                    moveMiddle(areas[a], bx, by);
                    moveMiddle(areas[b], ax, ay);
                    own = costs();
                    better = true;
                }
                yield;
            }
        }
    }

    function middleX(area) { return area.x + area.cx; }
    function middleY(area) { return area.y + area.cy; }
    function moveMiddle(area, x, y) { area.x = x - area.cx; area.y = y - area.cy; }
    function overlap(a, b) { return distance(middleX(a), middleY(a), middleX(b), middleY(b)) < a.r + b.r + LEAST_GAP - 0.001; }

    /**
     * Makes room around areas that grew or were moved. What is between pinned ones and cannot get out by being pushed goes to the nearest free place.
     * A pinned repository never moves, also when it grows into another pinned one: a pin that gives way a little with every commit is none. `overlaps`
     * in the result has the repository ids of such pairs, so that the page can say it.
     */
    function settle(layout, from) {
        for (const steps = settleInSteps(layout, from); !steps.next().done;);
        return layout.lastSettle;
    }

    function* settleInSteps(layout, from) {
        const areas = layout.repositories, result = { moved: 0, distance: 0, overlaps: [] }, was = areas.map(function (a) { return { x: a.x, y: a.y }; });
        yield* push(layout, new Set(from));
        function crowded(r) { return areas.some(function (o, n) { return n !== r && overlap(areas[r], o); }); }
        const stuck = areas.map(function (_, r) { return r; }).filter(function (r) { return !layout.pins.has(areas[r].id + '/') && crowded(r); }).sort(function (a, b) { return areas[b].r - areas[a].r || a - b; });
        yield;
        for (let i = 0; i < stuck.length; i++) {
            const r = stuck[i], area = areas[r];
            if (!crowded(r)) continue;
            const blocked = function (x, y, visit) { areas.forEach(function (o, n) { if (n !== r) visit(middleX(o), middleY(o), area.r + o.r + LEAST_GAP); }); };
            const spot = findSpot(middleX(area), middleY(area), 0.5, { x: middleX(area), y: middleY(area) }, blocked);
            moveMiddle(area, spot.x, spot.y);
            yield;
        }
        areas.forEach(function (area, r) {
            const d = distance(area.x, area.y, was[r].x, was[r].y);
            if (d === 0) return;
            result.moved++;
            result.distance = Math.max(result.distance, d);
        });
        result.overlaps = overlaps(layout);
        layout.lastSettle = result;
    }

    /** The pairs of repositories that cover each other. */
    function overlaps(layout) {
        const areas = layout.repositories, pairs = [];
        areas.forEach(function (a, i) {
            for (let j = i + 1; j < areas.length; j++) if (distance(middleX(a), middleY(a), middleX(areas[j]), middleY(areas[j])) < a.r + areas[j].r) pairs.push([a.id, areas[j].id]);
        });
        return pairs;
    }

    /** Areas push each other apart, the large ones and those in `heavy` less than the others, so many go a short way and none a long one. */
    function* push(layout, heavy) {
        const areas = layout.repositories, n = areas.length;
        const gives = areas.map(function (a, r) { return layout.pins.has(a.id + '/') ? 0 : 1 / (square(a.r) * (heavy.has(r) ? 8 : 1)); });
        for (let pass = 0, again = true; again && pass < 400; pass++) {
            again = false;
            for (let i = 0; i < n; i++) {
                for (let j = i + 1; j < n; j++) {
                    const a = areas[i], b = areas[j], dx = middleX(b) - middleX(a), dy = middleY(b) - middleY(a), keep = a.r + b.r + LEAST_GAP, both = gives[i] + gives[j];
                    if (both === 0 || dx > keep || -dx > keep || dx * dx + dy * dy >= square(keep - 0.001)) continue;
                    const d = Math.sqrt(dx * dx + dy * dy), way = (keep + 1 - d) / both, ux = d > 0 ? dx / d : 1, uy = d > 0 ? dy / d : 0;
                    a.x -= ux * way * gives[i];
                    a.y -= uy * way * gives[i];
                    b.x += ux * way * gives[j];
                    b.y += uy * way * gives[j];
                    again = true;
                }
            }
            yield;
        }
    }

    // Places in the world.

    function locateAll(layout) { for (let r = 0; r < layout.repositories.length; r++) locate(layout, r); }

    /** From the arrangement of a repository, its place and the pins in it to the place of every node. */
    function locate(layout, r) { for (const steps = locateInSteps(layout, r); !steps.next().done;); }

    function* locateInSteps(layout, r) {
        const area = layout.repositories[r], shifts = shiftsOf(layout, r, pinsIn(layout, r));
        area.reach = area.r; // everything of the repository is within this distance of its middle, also what a person moved out of the area
        for (let i = 0; i < area.bubbles.length; i++) {
            if (i % BUBBLES_IN_STEP === BUBBLES_IN_STEP - 1) yield;
            const bubble = layout.bubbles[area.bubbles[i]], moved = shiftOf(layout, shifts, bubble.folder);
            bubble.parent = bubble.first ? bubbleAbove(layout, bubble.folder) : layout.hub[bubble.folder];
            bubble.x = area.x + bubble.rx + moved.x;
            bubble.y = area.y + bubble.ry + moved.y;
            area.reach = Math.max(area.reach, distance(bubble.x, bubble.y, middleX(area), middleY(area)) + bubble.r);
            bubble.reach = bubble.r; // the same for a bubble
            bubble.files.forEach(function (node, slot) {
                // A pin of a node that is a file and a folder is about the folder.
                const at = slotIn(bubble, slot), own = layout.hub[node] < 0 && shifts.has(node) ? shifts.get(node) : moved;
                layout.x[node] = area.x + at.x + own.x;
                layout.y[node] = area.y + at.y + own.y;
                if (own !== moved) {
                    bubble.reach = Math.max(bubble.reach, distance(layout.x[node], layout.y[node], bubble.x, bubble.y) + FILE_R);
                    area.reach = Math.max(area.reach, distance(layout.x[node], layout.y[node], middleX(area), middleY(area)) + FILE_R);
                }
            });
        }
    }

    /** Where a node is. A folder is where its bubble is, or that of the only folder it leads to. Null when it has no place yet. */
    function placeOf(layout, node) {
        if (node >= layout.hub.length) return null; // an entry of an opened folder that addNodes did not get yet
        const number = layout.bubbleOf[node] >= 0 && layout.hub[node] < 0 ? -1 : bubbleFor(layout, node);
        if (number >= 0) { const b = layout.bubbles[number]; return { x: b.x, y: b.y, r: b.r, bubble: number }; }
        if (layout.bubbleOf[node] < 0) return null;
        return { x: layout.x[node], y: layout.y[node], r: FILE_R * layout.bubbles[layout.bubbleOf[node]].scale, bubble: layout.bubbleOf[node] };
    }

    /**
     * The paths whose pins are about this node, the one that a new pin gets first. A folder without a bubble of its own is moved, and let go, with the
     * bubble that stands for it, so they share their pins: one of them can have had a bubble when it was pinned.
     */
    function pinPaths(layout, node) {
        const model = layout.model, number = node >= layout.hub.length || (layout.hub[node] < 0 && layout.bubbleOf[node] >= 0) ? -1 : bubbleFor(layout, node);
        if (node < model.repoCount || number < 0) return [activity.model.pathOf(model, node)];
        const paths = [];
        for (let id = layout.bubbles[number].folder; id >= model.repoCount && (paths.length === 0 || layout.hub[id] < 0); id = model.parent[id]) paths.push(activity.model.pathOf(model, id));
        return paths;
    }

    /** Which of these paths have a pin. */
    function pinned(layout, node) {
        const own = layout.pinsOf.get(layout.repositories[layout.model.repoOf[node]].id);
        return own ? pinPaths(layout, node).filter(function (path) { return own.has(path); }) : [];
    }

    function isPinned(layout, node) { return pinned(layout, node).length > 0; }

    /** Puts a pin at the end: it is the newest one now. */
    function addPin(layout, pin) {
        removePin(layout, pin.repositoryId, pin.path);
        layout.pins.set(pin.repositoryId + '/' + pin.path, pin);
        if (!layout.pinsOf.has(pin.repositoryId)) layout.pinsOf.set(pin.repositoryId, new Map());
        layout.pinsOf.get(pin.repositoryId).set(pin.path, pin);
    }

    function removePin(layout, repositoryId, path) {
        if (layout.pins.delete(repositoryId + '/' + path)) layout.pinsOf.get(repositoryId).delete(path);
    }

    /** Sets a pin, or removes it when `place` is null. The one before is kept when a commit needed room while it was there: the place it got depends on it. */
    function setPin(layout, r, path, place) {
        const area = layout.repositories[r], old = layout.pins.get(area.id + '/' + path), entry = area.waiting || area;
        // For a history that is not there yet: after its last commit, whichever that is. Whether the pin made a difference is not known then either.
        const commits = area.waiting ? LATER : layout.shas[r].length, placed = area.waiting ? LATER : area.placed;
        if (old && path !== '' && old.since < placed && entry.commits !== null) {
            entry.earlier.push({ path: path, x: old.x, y: old.y, since: old.since, until: commits });
            // Too many to keep: the snapshot says then that this repository has to be arranged anew.
            if (entry.earlier.length > MOST_EARLIER) { entry.earlier = []; entry.commits = entry.sha = null; }
        }
        if (place) addPin(layout, { repositoryId: area.id, path: path, x: place.x, y: place.y, since: commits }); else removePin(layout, area.id, path);
    }

    /** Takes the pin away that was moved longest ago, when there are too many. Returns it, or null. */
    function dropOldestPin(layout) {
        if (layout.pins.size <= MOST_PINS) return null;
        const oldest = layout.pins.values().next().value, r = layout.model.repoOfId.get(oldest.repositoryId);
        if (r === undefined) removePin(layout, oldest.repositoryId, oldest.path); else { setPin(layout, r, oldest.path, null); locate(layout, r); }
        return { repositoryId: oldest.repositoryId, path: oldest.path };
    }

    /** The commits after `commits` are other ones than those the pins of the repository knew. */
    function trimPins(layout, r, commits) {
        const area = layout.repositories[r], own = layout.pinsOf.get(area.id);
        if (own) own.forEach(function (pin) { pin.since = Math.min(pin.since, commits); });
        area.earlier = area.earlier.map(function (p) { return Object.assign(p, { until: Math.min(p.until, commits) }); }).filter(function (p) { return p.since < p.until; });
    }

    /**
     * A person moved a node to a point: it is pinned there, and everything in it moves along. For dragging; call `makeRoom` when it is let go. There can be
     * 2000 pins. With one more the one goes that was moved longest ago, and what it held goes back to its place. Returns that pin, { repositoryId, path },
     * or null.
     */
    function move(layout, node, x, y) {
        const r = layout.model.repoOf[node], area = layout.repositories[r], at = placeOf(layout, node);
        if (!at || !isPlace({ x: x, y: y })) return null;
        if (node < layout.model.repoCount) {
            area.x = x;
            area.y = y;
            setPin(layout, r, '', { x: x, y: y });
        } else {
            const paths = pinPaths(layout, node), path = paths[0];
            pinsIn(layout, r).forEach(function (pin) { if (pin.path.startsWith(path + '/')) setPin(layout, r, pin.path, { x: pin.x + x - at.x, y: pin.y + y - at.y }); });
            paths.slice(1).forEach(function (other) { if (layout.pins.has(area.id + '/' + other)) setPin(layout, r, other, null); });
            setPin(layout, r, path, { x: x - area.x, y: y - area.y });
        }
        const dropped = dropOldestPin(layout);
        locate(layout, r);
        layout.revision++;
        return dropped;
    }

    /** After a repository was let go: neighbours that it covers make room. */
    function makeRoom(layout, node) {
        const result = settle(layout, node < layout.model.repoCount ? [node] : []);
        if (result.moved > 0) { locateAll(layout); layout.revision++; }
        return result;
    }

    /** Takes the pin away. A repository stays where it is, also one whose history is not there yet; anything else goes back to its place. */
    function unpin(layout, node) {
        const r = layout.model.repoOf[node], paths = pinned(layout, node);
        if (paths.length === 0) return false;
        paths.forEach(function (path) { setPin(layout, r, path, null); });
        const area = layout.repositories[r], others = node < layout.model.repoCount && settle(layout, []).moved > 0;
        if (area.waiting && node < layout.model.repoCount) { area.waiting.x = area.x; area.waiting.y = area.y; }
        if (others) locateAll(layout); else locate(layout, r);
        layout.revision++;
        return true;
    }

    /** Places for entries of a folder that a person opened: the result of `activity.model.addTreePage`. */
    function addNodes(layout, nodes) {
        const model = layout.model, groups = new Map();
        ['x', 'y', 'hub', 'filling', 'bubbleOf', 'slot', 'bubblesIn'].forEach(function (field) {
            const old = layout[field];
            if (old.length >= model.parent.length) return;
            const bigger = new old.constructor(model.parent.length);
            if (field === 'hub' || field === 'filling' || field === 'bubbleOf') bigger.fill(-1);
            bigger.set(old);
            layout[field] = bigger;
        });
        nodes.forEach(function (node) { const r = model.repoOf[node]; if (groups.has(r)) groups.get(r).push(node); else groups.set(r, [node]); });
        groups.forEach(function (own, r) {
            const area = layout.repositories[r];
            if (!area.closed) area.closed = { cx: area.cx, cy: area.cy, r: area.r, reach: area.reach, bubbles: bubblesOf(layout, area).map(function (b) { return Object.assign({}, b, { files: b.files.slice() }); }) };
            for (const steps = addCommit(layout, r, own, null, createSpace(layout, r)); !steps.next().done;);
        });
        layout.filled++;
        const result = settle(layout, Array.from(groups.keys()));
        locateAll(layout);
        layout.revision++;
        return result;
    }

    /** What has to be stored to see the same picture again: a few numbers for each repository, and the pins. `commits` is null for one without a basis. */
    function snapshotOf(layout) {
        return {
            version: SNAPSHOT_VERSION,
            repositories: layout.repositories.map(function (a, r) {
                const from = a.waiting || a, earlier = copyEntry(from).earlier;
                // Without commits there is no basis yet. The first ones are arranged together.
                const row = { id: a.id, x: from.x, y: from.y, commits: a.waiting || layout.shas[r].length > 0 ? from.commits : null, sha: from.sha };
                return earlier.length > 0 ? Object.assign(row, { earlier: earlier }) : row;
            }),
            pins: Array.from(layout.pins.values()).map(function (p) { return { repositoryId: p.repositoryId, path: p.path, x: p.x, y: p.y, since: Math.min(p.since, LATER) }; })
        };
    }

    /** The rectangle around some nodes with everything in them, or around the whole map without `nodes`. */
    function boundsOf(layout, nodes) {
        const b = { left: Infinity, top: Infinity, right: -Infinity, bottom: -Infinity }, model = layout.model;
        function add(x, y, r) { b.left = Math.min(b.left, x - r); b.right = Math.max(b.right, x + r); b.top = Math.min(b.top, y - r); b.bottom = Math.max(b.bottom, y + r); }
        function inside(node, folder) { for (let id = node; id >= folder; id = model.parent[id]) if (id === folder) return true; return false; }
        function addArea(a) { add(middleX(a), middleY(a), a.reach); }
        if (!nodes) layout.repositories.forEach(addArea);
        else nodes.forEach(function (node) {
            if (node < model.repoCount) { addArea(layout.repositories[node]); return; }
            const at = placeOf(layout, node);
            if (!at) return;
            add(at.x, at.y, at.r);
            if (layout.bubblesIn[node] > 0) layout.repositories[model.repoOf[node]].bubbles.forEach(function (n) { const o = layout.bubbles[n]; if (inside(o.folder, node)) add(o.x, o.y, o.r); });
        });
        return b.left === Infinity ? { left: -1, top: -1, right: 1, bottom: 1 } : b;
    }

    function square(v) { return v * v; }
    function distance(ax, ay, bx, by) { return Math.sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by)); }

    activity.layout = {
        create: create, update: update, begin: begin, advance: advance, isPinned: isPinned, move: move, makeRoom: makeRoom, unpin: unpin, addNodes: addNodes, snapshot: snapshotOf, placeOf: placeOf, bubbleFor: bubbleFor, boundsOf: boundsOf,
        FILE_R: FILE_R, FOLDER_R: FOLDER_R, REPOSITORY_R: REPOSITORY_R
    };
})();
