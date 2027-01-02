// Branch Activity: what is remembered of one Workspace or Feature between visits. Pure: the storage and the time are arguments, there is no DOM and
// no timer. Nothing here throws because of what is stored, or because the storage is full, blocked or missing.
//
// The state is a plain object that nobody changes: every function that has a newer one returns it.
//   owner           '{workspaceId}.{contextId}' it belongs to, null for one from `empty` that saw no data yet. Not stored: it is the key. A model or a store of
//                   another one is refused, so a late answer after a switch cannot mix two of them
//   cursor          { repositoryId, sha, time } of the step that was applied last; START before the first step; null when nothing is known. Never a
//                   step number, because a new commit can land anywhere in the story
//   followLive      Live is on: new commits are followed
//   isNow           the person was at Now or on the way there: with isPlaying a first story, without followLive and isPlaying Now with Live off. False is an earlier
//                   moment or a replay
//   isPlaying       the story was playing when the person left, on its way from an earlier moment: the next visit goes on with it. Only what somebody stopped is
//                   a moment to come back to
//   followCamera, speed, camera ({ cx, cy, k } or null: the whole map), showAllEdges
//   showsCommit     what the shown commit did not touch is dark ("This commit"), and not the branch up to it
//   listsCommits    the panel lists the commits, and not the files
//   outlineOpen     the folders and repositories that a person opened in the outline, { repositoryId, path }, the one opened last at the end
//   outlineShut     those that a person closed in the outline of "This commit", where all are open
//   layout          the `snapshot` of activity.layout, unchanged, or null: arrange everything anew
//   looked          the ids of the repositories that a person looked at, the one looked at last at the end: what is too much to remember goes from the others first
//   selected        { repositoryId, path } or null
//   isHolding       the camera follows and stays at the selected file. Never without both
//   lastSeen        { repositoryId, sha, time } for each repository: its last commit when the person was live at the end with the map in view, or
//                   when the first visit opened: what is there then is not news. The SHA is '' when it had no commits then
//
// A record of an older version can have parts that there are no more (`intent`, `inspectorOpen`, `showsOutline`): they are not read, and the next save leaves them out.
//
// The stored form has a version. Version 1 had no isNow and no isHolding: who was live then was at Now, and no file was held. It is read without a loss and
// stored as version 2 with the next save. Every other version is damaged as a whole.
//
// What is kept when something is gone:
// - A repository that is no longer in the Workspace or Feature: everything about it is dropped with the next `capture`.
// - A repository that is there and was not read (first read, Worker away): everything about it is kept as it was. Its places and pins wait in the layout.
// - A path that is not in the data now: its pin and its row in the outline are kept, because it can come back (a commit that
//   left the branch). Only the limits below end that.
// - Pins: the newest 2000, as in the layout; their order says when they were moved, the one moved longest ago first. A pin that is gone is as if it had
//   never been: what it held goes back to its arranged place, and folders that made way for it can land elsewhere.
//
// Two tabs with the same context: `save` reads what is stored and writes only what changed in its own tab since its last save, so a camera moved here
// and a folder pinned there are both kept. Lists are compared entry by entry. For one setting or one entry that both tabs changed, the last save wins.
// A tab does not see what the other one saved until it is opened again. Browsers do not lock the storage: two tabs of different processes that save
// in the same moment can still lose the changes of one.
//
// Known limit: the numbers of Workspaces and contexts begin again with a new database. A browser that was at the same address before then finds the state of
// another Workspace. Ids, paths and commits that do not fit are treated as gone, so the worst is an old zoom, folder or place.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const VERSION = 2, FIRST_VERSION = 1, LAYOUT_VERSION = 1;
    const PREFIX = 'graymoon.activity.v1.', INDEX = PREFIX + 'index', SOUND = PREFIX + 'sound', SOUND_THEME = PREFIX + 'soundTheme', OWN_KEY = /^graymoon\.activity\.v1\.(\d{1,15}\.\d{1,15})$/;
    const THEATRE = PREFIX + 'sky'; // the old name on purpose: theatre mode took the place of the stars and their choice. Another key would lose it, or need a second path for the old one forever
    const MOST_CHARACTERS = 256 * 1024, MOST_CONTEXTS = 30;
    const MOST = { looked: 2000, outlineOpen: 2000, outlineShut: 2000, pins: 2000, places: 2000, lastSeen: 2000 };
    const MOST_PATH = 4096, MOST_SHA = 64, MOST_EARLIER = 200, MOST_KEPT = 400, FARTHEST = 1e9, FARTHEST_ON_MAP = 1e6; // the last four as in the modules that use them
    const START = Object.freeze({ repositoryId: 0, sha: '', time: null });

    function empty() {
        return {
            owner: null, cursor: null, followLive: true, isNow: true, isPlaying: false, followCamera: true, speed: 1, camera: null, layout: null, selected: null, isHolding: false,
            lastSeen: [], showAllEdges: false, listsCommits: false, showsCommit: false, looked: [], outlineOpen: [], outlineShut: []
        };
    }

    // The stored form: short lists in place of objects. Whatever is read from it is checked, and so is whatever is written.

    function encode(state) {
        const layout = state.layout || { repositories: [], pins: [] };
        return {
            schema: VERSION, cursor: state.cursor && commitRow(state.cursor), followLive: state.followLive, isNow: state.isNow, isPlaying: state.isPlaying, followCamera: state.followCamera, speed: state.speed,
            camera: state.camera && [state.camera.cx, state.camera.cy, state.camera.k],
            layoutVersion: LAYOUT_VERSION,
            places: layout.repositories.map(function (r) {
                const row = [r.id, r.x, r.y, r.commits, r.sha];
                const kept = r.kept || [], earlier = r.earlier || [];
                if (earlier.length + kept.length > 0 || r.whole) row.push(earlier.map(function (p) { return [p.path, p.x, p.y, p.since, p.until]; }));
                if (kept.length > 0 || r.whole) row.push(kept.map(keptRow));
                if (r.whole) row.push([r.whole.circles, r.whole.bubbles]);
                return row;
            }),
            pins: layout.pins.map(function (p) { return [p.repositoryId, p.path, p.x, p.y, p.since]; }),
            selected: state.selected && pathRow(state.selected), isHolding: state.isHolding, lastSeen: state.lastSeen.map(commitRow),
            showAllEdges: state.showAllEdges,
            listsCommits: state.listsCommits, showsCommit: state.showsCommit, looked: state.looked, outlineOpen: state.outlineOpen.map(pathRow), outlineShut: state.outlineShut.map(pathRow)
        };
    }

    /** Its length says what it is: a file in its bubble (6), a bubble that grew (7), or a bubble of its own (8). The last one is null while it is held. */
    function keptRow(k) {
        return (k.path !== undefined ? [k.path, k.folder, k.bubble, k.slot] : k.was !== undefined ? [null, k.folder, k.bubble, k.capacity, k.was] : [null, k.folder, k.bubble, k.x, k.y, k.capacity])
            .concat([k.since, k.until === undefined ? null : k.until]);
    }

    function commitRow(c) { return [c.repositoryId, c.sha, c.time]; }
    function pathRow(p) { return [p.repositoryId, p.path]; }

    function isId(v) { return Number.isSafeInteger(v) && v > 0; }
    function isPath(v) { return typeof v === 'string' && v.length <= MOST_PATH; }
    function isSha(v) { return typeof v === 'string' && v.length <= MOST_SHA; }
    function isPlace(v) { return Number.isFinite(v) && Math.abs(v) <= FARTHEST; }
    function isOnMap(v) { return Number.isFinite(v) && Math.abs(v) <= FARTHEST_ON_MAP; }
    function isCount(v) { return Number.isSafeInteger(v) && v >= 0; }
    function isTime(v) { return v === null || Number.isSafeInteger(v); }
    function isRow(v, length) { return Array.isArray(v) && v.length === length; }

    function readCommit(v) { return isRow(v, 3) && isId(v[0]) && isSha(v[1]) && isTime(v[2]) ? { repositoryId: v[0], sha: v[1], time: v[2] } : undefined; }
    function readPath(v) { return isRow(v, 2) && isId(v[0]) && isPath(v[1]) ? { repositoryId: v[0], path: v[1] } : undefined; }
    function readCursor(v) { return v === null ? null : isRow(v, 3) && v[0] === 0 ? START : isRow(v, 3) && v[1] === '' ? undefined : readCommit(v); }
    function readCamera(v) { return v === null ? null : isRow(v, 3) && isPlace(v[0]) && isPlace(v[1]) && isPlace(v[2]) && v[2] > 0 ? { cx: v[0], cy: v[1], k: v[2] } : undefined; }
    /** Without a usable `since` the pin stays: the layout takes it as one of today. */
    function readPin(v, noteDamage) {
        if (!Array.isArray(v) || !isId(v[0]) || !isPath(v[1]) || !isOnMap(v[2]) || !isOnMap(v[3])) return undefined;
        if (v.length !== 5 || !isCount(v[4])) noteDamage();
        return { repositoryId: v[0], path: v[1], x: v[2], y: v[3], since: isCount(v[4]) ? v[4] : null };
    }
    /** The basis (commits, sha, earlier pins, kept places, or the whole arrangement) is only good as a whole. Without it the repository keeps its place and is arranged anew there. */
    function readPlace(v, noteDamage) {
        if (!Array.isArray(v) || !isId(v[0]) || !isOnMap(v[1]) || !isOnMap(v[2])) return undefined;
        const place = { id: v[0], x: v[1], y: v[2], commits: null, sha: null }, earlier = v.length > 5 ? readEarlier(v[5]) : [], kept = v.length > 6 ? readKept(v[6]) : [];
        if (v[3] === null && v[4] === null && v.length === 5) return place; // it had none
        if (v.length > 8 || v.length === 8 && !isWhole(v[7]) || !earlier || !kept || !isCount(v[3]) || !(v[3] === 0 ? v[4] === null : isSha(v[4]) && v[4] !== '')) { noteDamage(); return place; }
        place.commits = v[3];
        place.sha = v[4];
        if (earlier.length > 0) place.earlier = earlier;
        if (kept.length > 0) place.kept = kept;
        if (v.length === 8) place.whole = { circles: v[7][0], bubbles: v[7][1] };
        return place;
    }
    /** The arrangement itself, in place of a basis to repeat. The layout knows its numbers. */
    function isWhole(v) { return isRow(v, 2) && activity.layout.isArrangement({ circles: v[0], bubbles: v[1] }) && v[1].every(function (b) { return isPath(b[0]); }); }
    function readEarlier(v) {
        const isWhole = Array.isArray(v) && v.length <= MOST_EARLIER &&
            v.every(function (p) { return isRow(p, 5) && isPath(p[0]) && isOnMap(p[1]) && isOnMap(p[2]) && isCount(p[3]) && isCount(p[4]); });
        return isWhole ? v.map(function (p) { return { path: p[0], x: p[1], y: p[2], since: p[3], until: p[4] }; }) : null;
    }

    /** What the numbers mean and whether they fit the history, the layout decides. */
    function readKept(v) {
        if (!Array.isArray(v) || v.length > MOST_KEPT) return null;
        const kept = v.map(function (k) {
            if (!Array.isArray(k) || k.length < 6 || k.length > 8 || !isPath(k[1]) || !isCount(k[2]) || !isCount(k[k.length - 2]) || !(k[k.length - 1] === null || isCount(k[k.length - 1]))) return null;
            const own = { folder: k[1], bubble: k[2] };
            let entry = null;
            if (k.length === 6) { if (isPath(k[0]) && isCount(k[3])) entry = Object.assign({ path: k[0] }, own, { slot: k[3] }); }
            else if (k.length === 7) { if (k[0] === null && isCount(k[3]) && isCount(k[4])) entry = Object.assign(own, { capacity: k[3], was: k[4] }); }
            else if (k[0] === null && isOnMap(k[3]) && isOnMap(k[4]) && isCount(k[5])) entry = Object.assign(own, { x: k[3], y: k[4], capacity: k[5] });
            if (!entry) return null;
            entry.since = k[k.length - 2];
            if (k[k.length - 1] !== null) entry.until = k[k.length - 1];
            return entry;
        });
        return kept.indexOf(null) < 0 ? kept : null;
    }

    function idOf(entry) { return String(entry.repositoryId); }
    function pathKeyOf(entry) { return entry.repositoryId + '/' + entry.path; }
    function placeKeyOf(entry) { return String(entry.id); }

    /** The state in a parsed value of any kind. `damaged` names the parts that were not usable, whole or in part; everything else is kept. */
    function decode(raw) {
        const state = empty(), damaged = [], version = typeof raw === 'object' && raw !== null && !Array.isArray(raw) ? own(raw, 'schema') : undefined;
        if (version !== VERSION && version !== FIRST_VERSION) return { state: null, damaged: ['everything'] };
        function take(name, read) {
            const value = read(own(raw, name));
            if (value === undefined) { damaged.push(name); return; }
            state[name] = value;
        }
        function list(name, read, keyOf) {
            const value = own(raw, name), entries = new Map();
            if (!Array.isArray(value)) { damaged.push(name); return []; }
            let bad = false;
            function noteDamage() { bad = true; }
            // From the end, so that the newest ones stay when there are too many.
            for (let i = value.length - 1; i >= 0 && entries.size < MOST[name]; i--) {
                const entry = read(value[i], noteDamage);
                if (entry === undefined || entries.has(keyOf(entry))) bad = true; else entries.set(keyOf(entry), entry);
            }
            if (bad) damaged.push(name);
            return Array.from(entries.values()).reverse();
        }
        function oneOf(values) { return function (v) { return values.indexOf(v) >= 0 ? v : undefined; }; }
        const flag = oneOf([true, false]);
        take('cursor', readCursor);
        take('followLive', flag);
        if (version === FIRST_VERSION) state.isNow = state.followLive; else take('isNow', flag);
        take('isPlaying', flag);
        take('followCamera', flag);
        take('speed', oneOf(activity.playback.SPEEDS));
        take('camera', readCamera);
        take('selected', function (v) { return v === null ? null : readPath(v); });
        if (version !== FIRST_VERSION) take('isHolding', flag);
        take('showAllEdges', flag);
        take('listsCommits', flag);
        take('showsCommit', flag);
        if (own(raw, 'looked') !== undefined) state.looked = list('looked', function (v) { return isId(v) ? v : undefined; }, String); // a record from before has none
        state.outlineOpen = list('outlineOpen', readPath, pathKeyOf);
        state.outlineShut = list('outlineShut', readPath, pathKeyOf);
        state.lastSeen = list('lastSeen', readCommit, idOf);
        // Places and pins of another version of the layout mean something else.
        const isKnown = own(raw, 'layoutVersion') === LAYOUT_VERSION;
        if (!isKnown) damaged.push('places', 'pins');
        state.layout = isKnown ? layoutOf(list('places', readPlace, placeKeyOf), list('pins', readPin, pathKeyOf)) : null;
        return { state: state, damaged: damaged };
    }

    function own(object, name) { return Object.prototype.hasOwnProperty.call(object, name) ? object[name] : undefined; }
    function layoutOf(places, pins) { return places.length + pins.length === 0 ? null : { version: LAYOUT_VERSION, repositories: places, pins: pins }; }

    // The storage.

    /**
     * Opens the memory of a context. `source`: the storage, or a function that returns it (in some browsers the access itself is refused). Returns the
     * store to `save` with:
     *   state     what was remembered, or the defaults
     *   damaged   the parts that could not be used, empty when all is well
     *   problem   null, 'unavailable' (no storage, or it is blocked) or 'full': what is changed now is not remembered. `save` sets it again
     */
    function open(source, workspaceId, contextId) {
        const name = workspaceId + '.' + contextId, fresh = Object.assign(empty(), { owner: name });
        const store = { storage: null, name: name, base: fresh, state: fresh, damaged: [], problem: null, listed: false };
        try {
            store.storage = typeof source === 'function' ? source() : source;
            if (!store.storage) throw new Error('There is no storage.');
            const found = read(store);
            store.damaged = found.damaged;
            if (found.state) store.base = store.state = Object.assign(found.state, { owner: name });
        } catch (e) {
            store.problem = 'unavailable';
        }
        return store;
    }

    /** What is stored now. Throws only when the storage does. */
    function read(store) {
        const text = store.storage.getItem(PREFIX + store.name);
        if (typeof text !== 'string') return { state: null, damaged: [], text: null };
        let raw = null;
        if (text.length <= MOST_CHARACTERS) { try { raw = JSON.parse(text); } catch (e) { raw = null; } } // a longer one is not from here
        return Object.assign(decode(raw), { text: text });
    }

    /**
     * Remembers a state. `now`: milliseconds since 1970. Call it a moment after a change, and when the page is hidden or left. Returns:
     *   saved     false when it is not remembered; `store.problem` says why. The next call tries again
     *   refused   true when the state belongs to another Workspace or context: nothing was written
     *   dropped   how many entries did not fit: { outlineOpen, outlineShut, earlier (with the kept places), pins, places, lastSeen }, of how many repositories the whole arrangement did not: whole, and how many other contexts had to go because the storage of
     *             the browser is full: contexts
     */
    function save(store, state, now) {
        let dropped = nothing();
        if (state.owner && state.owner !== store.name) return { saved: false, refused: true, dropped: dropped };
        const mine = decode(encode(state)).state;
        if (!store.storage) return { saved: false, refused: false, dropped: dropped };
        try {
            const stored = read(store), all = encode(stored.state ? merge(store.base, mine, stored) : mine);
            dropped = fit(all);
            dropped.outlineOpen += state.outlineOpen.length - mine.outlineOpen.length;
            dropped.outlineShut += state.outlineShut.length - mine.outlineShut.length;
            dropped.pins += count(state.layout, 'pins') - count(mine.layout, 'pins');
            const text = JSON.stringify(all);
            if (stored.text === null || stored.text.replace(/,"savedAt":[^,}]*\}$/, '}') !== text) {
                write(store, text.slice(0, -1) + ',"savedAt":' + (Number.isSafeInteger(now) ? now : 0) + '}', dropped);
            }
        } catch (e) {
            store.problem = isFull(e) ? 'full' : 'unavailable';
            return { saved: false, refused: false, dropped: dropped };
        }
        store.base = mine;
        store.problem = null;
        list(store);
        return { saved: true, refused: false, dropped: dropped };
    }

    function nothing() { return { outlineOpen: 0, outlineShut: 0, earlier: 0, pins: 0, places: 0, lastSeen: 0, whole: 0, contexts: 0 }; }

    /**
     * Writes the state. When the browser has no room, other contexts of GrayMoon make some, the one saved longest ago first; never this one, and nothing that
     * is not from here. When even all of them are not enough they are put back, the newest first, and it throws. `dropped.contexts` says how many are gone.
     */
    function write(store, text, dropped) {
        const storage = store.storage, gone = [];
        for (let others = null; ;) {
            try {
                storage.setItem(PREFIX + store.name, text);
                if (gone.length > 0) store.listed = false;
                dropped.contexts = gone.length;
                return;
            } catch (e) {
                if (others === null) others = isFull(e) ? names(store).slice(1) : [];
                if (others.length > 0) {
                    const key = PREFIX + others.pop();
                    gone.push([key, storage.getItem(key)]);
                    storage.removeItem(key);
                    continue;
                }
                gone.reverse().forEach(function (entry) {
                    // Another tab can have taken the room. One that does not fit now can be larger than the next.
                    try { if (entry[1] !== null) storage.setItem(entry[0], entry[1]); } catch (lost) { dropped.contexts++; store.listed = false; }
                });
                throw e;
            }
        }
    }

    function count(layout, name) { return layout ? layout[name].length : 0; }
    function isFull(e) { return !!e && (e.name === 'QuotaExceededError' || e.name === 'NS_ERROR_DOM_QUOTA_REACHED'); }

    /**
     * Takes entries out until the text fits, and says how many. First the whole arrangements, which are by far the largest: of the repositories that nobody looked at, then of the one looked at longest ago. Such a repository keeps its place and is
     * arranged anew there. Then the folders of the outline, those that were closed before those that were opened; then the earlier pins, which only keep some folders where they are,
     * all of one repository after the other. Without its kept places what was committed after them would land elsewhere, so there the whole basis goes. Then the pins of folders and files, then those of repositories, then the places, then the last seen commits; in
     * each list from its start, where the oldest are. The settings and the cursor always fit.
     */
    function fit(all) {
        const dropped = nothing();
        let over = JSON.stringify(all).length + 32 - MOST_CHARACTERS; // 32: for savedAt
        function drop(name, isLoose) {
            if (over <= 0) return;
            all[name] = all[name].filter(function (row) {
                if (over <= 0 || !isLoose(row)) return true;
                over -= JSON.stringify(row).length + 1;
                dropped[name] = (dropped[name] || 0) + 1;
                return false;
            });
        }
        function any() { return true; }
        function lookedAt(row) { return all.looked.indexOf(row[0]); }
        all.places.filter(function (row) { return row.length === 8; }).sort(function (a, b) { return lookedAt(a) - lookedAt(b); }).forEach(function (row) {
            if (over <= 0) return;
            const less = row.slice(0, 3).concat(null, null);
            over -= JSON.stringify(row).length - JSON.stringify(less).length;
            dropped.whole++;
            all.places[all.places.indexOf(row)] = less;
        });
        drop('outlineShut', any);
        drop('outlineOpen', any);
        all.places = all.places.map(function (row) {
            if (over <= 0 || row.length < 6) return row;
            const less = row.length > 6 ? row.slice(0, 3).concat(null, null) : row.slice(0, 5);
            over -= JSON.stringify(row).length - JSON.stringify(less).length;
            dropped.earlier += row[5].length + (row.length > 6 ? row[6].length : 0);
            return less;
        });
        drop('pins', function (row) { return row[1] !== ''; });
        drop('pins', any);
        drop('places', any);
        drop('lastSeen', any);
        drop('looked', any);
        delete dropped.looked; // it is no loss that a person can see
        return dropped;
    }

    /** `mine` with everything that another tab changed since `base` and this one did not. */
    function merge(base, mine, stored) {
        const theirs = stored.state, result = {};
        function isBad(name) { return stored.damaged.indexOf(name) >= 0; }
        function changed(a, b) { return JSON.stringify(a) !== JSON.stringify(b); }
        function setting(names) { // belong together
            const keep = names.some(function (n) { return isBad(n) || changed(base[n], mine[n]); });
            names.forEach(function (n) { result[n] = (keep ? mine : theirs)[n]; });
        }
        function entries(name, keyOf, of) {
            if (!isBad(name) && !changed(of(base), of(mine))) return of(theirs);
            if (!isBad(name) && !changed(of(base), of(theirs))) return of(mine);
            const before = new Map(of(base).map(function (e) { return [keyOf(e), e]; })), there = new Map(of(theirs).map(function (e) { return [keyOf(e), e]; }));
            const here = new Map(of(mine).map(function (e) { return [keyOf(e), e]; })), all = [];
            function isMine(e, key) { return !before.has(key) || changed(before.get(key), e) || isBad(name); }
            // The order says what is newest: the other tab saved first, and what this one changed comes after that.
            there.forEach(function (e, key) { if (here.has(key) ? !isMine(here.get(key), key) : !before.has(key)) all.push(e); });
            here.forEach(function (e, key) { if (isMine(e, key)) all.push(e); });
            return all;
        }
        setting(['cursor', 'followLive', 'isNow', 'isPlaying']);
        setting(['camera', 'followCamera']);
        setting(['selected', 'isHolding']);
        ['speed', 'showAllEdges', 'listsCommits', 'showsCommit'].forEach(function (name) { setting([name]); });
        result.looked = entries('looked', String, function (s) { return s.looked; });
        result.outlineOpen = entries('outlineOpen', pathKeyOf, function (s) { return s.outlineOpen; });
        result.outlineShut = entries('outlineShut', pathKeyOf, function (s) { return s.outlineShut; });
        result.lastSeen = entries('lastSeen', idOf, function (s) { return s.lastSeen; });
        result.layout = layoutOf(
            entries('places', placeKeyOf, function (s) { return s.layout ? s.layout.repositories : []; }), entries('pins', pathKeyOf, function (s) { return s.layout ? s.layout.pins : []; }));
        return result;
    }

    /**
     * Keeps the list of the contexts, the one saved last first, and removes what is stored of those after the thirtieth. The state is stored already:
     * when this fails, only the cleaning waits for the next save. The first save also finds keys that are missing in the list.
     */
    function list(store) {
        try {
            const storage = store.storage, text = storage.getItem(INDEX);
            if (store.listed && typeof text === 'string' && text.startsWith('["' + store.name + '"')) return;
            const all = names(store);
            all.slice(MOST_CONTEXTS).forEach(function (name) { storage.removeItem(PREFIX + name); });
            storage.setItem(INDEX, JSON.stringify(all.slice(0, MOST_CONTEXTS)));
            store.listed = true;
        } catch (e) {
            store.listed = false;
        }
    }

    /** Every context that has something stored: this one, then the others with the one saved last first. Those the list does not know are the oldest. */
    function names(store) {
        const storage = store.storage, stored = new Set(), all = new Set([store.name]);
        let listed = null;
        for (let i = 0; i < storage.length; i++) { const found = OWN_KEY.exec(storage.key(i)); if (found) stored.add(found[1]); }
        try { listed = JSON.parse(storage.getItem(INDEX)); } catch (e) { listed = null; }
        if (Array.isArray(listed)) listed.forEach(function (name) { if (stored.has(name)) all.add(name); });
        stored.forEach(function (name) { all.add(name); });
        return Array.from(all);
    }

    // Whether the map is heard, and how: one choice for the browser and not for a context. `source` is that of `open`.

    /** False until somebody switched it on, and where it cannot be read. */
    function hasSound(source) {
        try { return (typeof source === 'function' ? source() : source).getItem(SOUND) === '1'; } catch (e) { return false; }
    }

    /** Returns false when the next visit will not know it. */
    function keepSound(source, isOn) {
        try { (typeof source === 'function' ? source() : source).setItem(SOUND, isOn ? '1' : '0'); return true; } catch (e) { return false; }
    }

    /** The name that was chosen, '' when there is none, or null when the browser does not say. */
    function soundThemeOf(source) {
        try { return (typeof source === 'function' ? source() : source).getItem(SOUND_THEME) || ''; } catch (e) { return null; }
    }

    /** Returns false when the next map will not have it. */
    function keepSoundTheme(source, name) {
        try { (typeof source === 'function' ? source() : source).setItem(SOUND_THEME, name); return true; } catch (e) { return false; }
    }

    // Whether the map has the look of theatre mode: also one choice for the browser.

    /** True until somebody switched it off, and where it cannot be read. */
    function hasTheatre(source) {
        try { return (typeof source === 'function' ? source() : source).getItem(THEATRE) !== '0'; } catch (e) { return true; }
    }

    /** Returns false when the next visit will not know it. */
    function keepTheatre(source, isOn) {
        try { (typeof source === 'function' ? source() : source).setItem(THEATRE, isOn ? '1' : '0'); return true; } catch (e) { return false; }
    }

    // Between the state and the data.

    function ownerOf(model) { return model.manifest.workspaceId + '.' + model.manifest.contextId; }
    function isOf(state, model) { return !state.owner || state.owner === ownerOf(model); }

    /** Its history was read at least once: without commits it has none, and it is not only unknown. As in activity-playback.js. */
    function wasRead(repository) { return repository.state === 'Ready' || repository.spineCount > 0; }
    /** The first answer is on its way. When the Worker is away, the state is another one. */
    function isAwaited(repository) { return (repository.state === 'Missing' || repository.state === 'Loading') && !repository.coverage; }

    /**
     * Where to begin: what `activity.playback.open` takes, and the `how` of `activity.playback.adopt`. Null means not yet: the data is not complete or
     * of another context, or the first history of a repository is still being read. Returns { how, notice, state }.
     * Go on with that state and save it at once: at the first visit it says that everything which is there was seen, also when the replay is not watched to
     * its end. The notice is null or
     *   'earlier'   the commit the person was at is gone; it opens at the last one before it, by time, of that repository
     *   'end'       it is gone and nothing says what came before it; it opens at Now
     * Now is there whatever became of a commit, so who was there, or in a first story on the way there, gets no notice.
     */
    function begin(state, model) {
        if (!activity.model.isComplete(model) || !isOf(state, model) || model.manifest.repositories.some(isAwaited)) return null;
        if (state.cursor === null && state.lastSeen.length === 0) {
            return { how: { firstVisit: true }, notice: null, state: Object.assign({}, state, { owner: ownerOf(model), cursor: START, followLive: model.stepCount === 0, isNow: true, isPlaying: model.stepCount > 0, lastSeen: tipsOf(model, []) }) };
        }
        return Object.assign(resume(state, model), { state: state });
    }

    function resume(state, model) {
        const unseen = unseenSteps(state, model), cursor = state.cursor;
        if (state.isNow && !state.followLive && !state.isPlaying) return { how: { live: false, unseen: unseen }, notice: null };
        if (cursor === null) return { how: { unseen: unseen }, notice: null };
        const at = cursor.repositoryId === 0 ? { position: 0, isExact: true } : findStep(model, cursor);
        if (state.isNow && state.followLive) {
            // Everything new is animated. Without the commit the person was at, that begins at the first new one.
            const from = at && at.isExact ? at.position : unseen.length > 0 ? unseen[0] : model.stepCount;
            return { how: { position: from, live: true, unseen: unseen }, notice: null };
        }
        if (!at) return { how: { unseen: unseen }, notice: state.isNow ? null : 'end' };
        const how = { position: at.position, unseen: unseen };
        if (state.isPlaying) how.playing = true;
        if (state.isNow) how.isNow = true; // a first story, and not a replay
        return { how: how, notice: at.isExact || state.isNow ? null : 'earlier' };
    }

    function findStep(model, commit) {
        const r = model.repoOfId.get(commit.repositoryId);
        let before = null;
        for (let s = 0; r !== undefined && s < model.stepCount; s++) {
            if (model.stepRepo[s] !== r) continue;
            if (model.stepSha[s] === commit.sha) return { position: s + 1, isExact: true };
            if (commit.time !== null && model.stepTime[s] !== null && model.stepTime[s] <= commit.time) before = { position: s + 1, isExact: false };
        }
        return before;
    }

    /**
     * The steps after the last seen commit of their repository, in order. When that commit is gone after a rewrite: those with a later time; a step
     * without a time does not count then. A repository that was not seen before does not count: all of it is new, and nothing in it is news.
     * BranchActivityBridge.cs counts the same in the database, for a page that does not show the map.
     */
    function unseenSteps(state, model) {
        const seen = new Map(state.lastSeen.map(function (e) { return [e.repositoryId, e]; })), last = new Map(), unseen = [];
        function idOfStep(s) { return model.manifest.repositories[model.stepRepo[s]].id; }
        for (let s = 0; s < model.stepCount; s++) { const id = idOfStep(s), e = seen.get(id); if (e && e.sha === model.stepSha[s]) last.set(id, s); }
        for (let s = 0; s < model.stepCount; s++) {
            const id = idOfStep(s), e = seen.get(id);
            if (!e) continue;
            if (e.sha === '' || (last.has(id) ? s > last.get(id) : e.time !== null && model.stepTime[s] !== null && model.stepTime[s] > e.time)) unseen.push(s);
        }
        return unseen;
    }

    /**
     * The state with what is on the screen now; the same state when the model is one of another Workspace or context. `parts`, each of them optional; one that
     * is left out stays as it was:
     *   showAllEdges, listsCommits, showsCommit
     *   outlineOpen, outlineShut  { repositoryId, path } of each, the one opened or closed last at the end
     *   looked       the id of the repository that the person looks at
     *   model        complete. Needed for everything below
     *   layout, playback, camera   the objects of the modules. A layout or playback that still has another model is left out: while the layout for newer data is
     *                made in parts, the old one says nothing about this model
     *   selected     a node, or -1
     *   isHolding    the camera stays at the selected file. It is stored only with a camera that follows and with a selection
     *   visible      true when the map is in view. Only then, and only live at the end, the commits count as seen
     */
    function capture(state, parts) {
        const model = parts.model;
        if (model && !isOf(state, model)) return state;
        const next = Object.assign({}, state);
        if (model) next.owner = ownerOf(model);
        ['showAllEdges', 'listsCommits', 'showsCommit', 'outlineOpen', 'outlineShut'].forEach(function (name) { if (parts[name] !== undefined) next[name] = parts[name]; });
        if (!model || model.repoCount === 0 || !activity.model.isComplete(model)) return next;
        const byId = new Map(model.manifest.repositories.map(function (r) { return [r.id, r]; }));
        function isHere(entry) { return byId.has(entry.repositoryId); }

        if (parts.layout && parts.layout.model === model) next.layout = activity.layout.snapshot(parts.layout);
        if (next.layout) next.layout = layoutOf(next.layout.repositories.filter(function (r) { return byId.has(r.id); }), next.layout.pins.filter(isHere));
        next.looked = next.looked.filter(function (id) { return byId.has(id) && id !== parts.looked; });
        if (byId.has(parts.looked)) next.looked.push(parts.looked);
        next.outlineOpen = next.outlineOpen.filter(isHere);
        next.outlineShut = next.outlineShut.filter(isHere);
        if (parts.selected !== undefined) next.selected = parts.selected >= 0 ? entryOf(model, parts.selected) : null;
        if (next.selected && !isHere(next.selected)) next.selected = null;
        if (parts.camera) {
            const camera = activity.camera.snapshot(parts.camera);
            next.followCamera = camera.following;
            if (camera.view) next.camera = camera.view;
        }
        if (parts.isHolding !== undefined) next.isHolding = parts.isHolding && next.followCamera && next.selected !== null;
        next.lastSeen = state.lastSeen.filter(isHere);
        if (parts.playback && parts.playback.model === model) capturePlayback(next, model, parts);
        return next;
    }

    function capturePlayback(next, model, parts) {
        const p = parts.playback, status = activity.playback.status(p), repositories = model.manifest.repositories;
        next.speed = status.speed;
        if (model.stepCount === 0 && !repositories.every(wasRead)) return; // not empty, only unknown
        next.followLive = status.state === 'Live' || (status.state === 'Idle' && status.live); // without commits the state does not say it
        next.isNow = status.isNow;
        next.isPlaying = status.state === 'Playing';
        next.cursor = p.position === 0 ? START : commitOf(model, p.position - 1);
        if (parts.visible !== true || !next.followLive || p.position !== model.stepCount) return;
        next.lastSeen = tipsOf(model, next.lastSeen);
    }

    /** The last commit of every repository. One that was not read has what `seen` says about it, or nothing. */
    function tipsOf(model, seen) {
        const before = new Map(seen.map(function (e) { return [e.repositoryId, e]; })), tips = new Map(), result = [];
        for (let s = 0; s < model.stepCount; s++) tips.set(model.manifest.repositories[model.stepRepo[s]].id, s);
        model.manifest.repositories.forEach(function (r) {
            const tip = tips.has(r.id) ? commitOf(model, tips.get(r.id)) : wasRead(r) ? { repositoryId: r.id, sha: '', time: null } : before.get(r.id);
            if (tip) result.push(tip);
        });
        return result;
    }

    function commitOf(model, step) { return { repositoryId: model.manifest.repositories[model.stepRepo[step]].id, sha: model.stepSha[step], time: model.stepTime[step] }; }
    function entryOf(model, node) { return { repositoryId: model.manifest.repositories[model.repoOf[node]].id, path: activity.model.pathOf(model, node) }; }

    /** Pins and the camera are gone, and with the pins the places: a moved repository would stay where it is. The timeline does not notice. */
    function resetLayout(state) { return Object.assign({}, state, { layout: null, camera: null }); }

    // Uncommitted files. Not stored: they are about now. For each repository id: count, state and wanted (the version) are what the status said last; version,
    // headSha and files (entries by path, null without a list) are the newest list that arrived; asked is the version that was asked for last; isFailed: that
    // one did not come; isGap: nobody listened for a time, so the next list sums up what happened and is no news. A version is a text of digits: the Worker counts in ticks, and a number of JavaScript cannot hold those. A list is never older than the status that made us ask: both are read from the same column. A list is read after the status that names it, so what a status says and what is in `files` can be a moment apart.

    const NO_VERSION = BigInt(-1);
    function versionOf(value) { return typeof value === 'string' && /^\d{1,19}$/.test(value) ? BigInt(value) : null; }

    const NO_LIST = { version: NO_VERSION, headSha: null, files: null, wanted: NO_VERSION, asked: NO_VERSION };

    function noPending() { return new Map(); }

    /**
     * The status of all repositories: [{ repositoryId, count, state, version, gap }]. What is known about one that is not in it is forgotten. `gap` names the last time in
     * which the App could not listen, a text that is only compared, and is null until the repository was scanned after the last one: until then the version is an old one.
     */
    function pendingStatus(pending, statuses) {
        const next = new Map();
        statuses.forEach(function (s) {
            const was = pending.get(s.repositoryId) || NO_LIST;
            const version = s.state === 'Known' ? versionOf(s.version) : null, state = s.state === 'Known' && version === null ? 'Unknown' : s.state || null;
            const entry = Object.assign({}, was, { count: isCount(s.count) ? s.count : null, state: state, isFailed: false, isLate: false, isUnscanned: s.gap === null });
            if (was.isFailed || was.isLate) entry.asked = NO_VERSION;
            if (typeof s.gap === 'string') entry.gap = s.gap;
            if (was.isFailed || state !== 'Known' || entry.isUnscanned || isOtherGap(was, s)) entry.isGap = true;
            if (version !== null) entry.wanted = version;
            if (state === 'TooMany' || state === 'NoCheckout') Object.assign(entry, NO_LIST);
            // No changes: that is the whole list, and the first file after it is news. One that came has a commit and is asked for again, because that says when what was
            // committed is in the history.
            if (state === 'Known' && entry.count === 0 && entry.headSha === null) Object.assign(entry, { files: new Map(), version: version });
            if (state === 'Known' && entry.wanted === entry.version && !entry.isUnscanned) entry.isGap = false; // nothing happened
            next.set(s.repositoryId, entry);
        });
        return next;
    }

    function isOtherGap(before, after) { return typeof before.gap === 'string' && typeof after.gap === 'string' && before.gap !== after.gap; }

    /** The page was away: the lists that are outdated now sum up that time. */
    function pendingMissed(pending) {
        const next = new Map();
        pending.forEach(function (e, id) { next.set(id, e.wanted > e.version ? Object.assign({}, e, { isGap: true }) : e); });
        return next;
    }

    /** The lists to ask for now: [{ repositoryId, version }]. Without changes there is none, but one that is there has to learn that they are gone. */
    function wantedPending(pending) {
        const wanted = [];
        pending.forEach(function (e, id) {
            if (e.state === 'Known' && !e.isFailed && e.wanted > e.version && e.wanted > e.asked && (e.count > 0 || e.files !== null)) wanted.push({ repositoryId: id, version: e.wanted });
        });
        return wanted;
    }

    /** Something is uncommitted, and the list that says what is not here yet. */
    function isListMissing(pending) { return Array.from(pending.values()).some(function (e) { return e.state === 'Known' && e.count > 0 && !e.isFailed && e.wanted > e.version; }); }

    function askPending(pending, repositoryId, version) { return withPending(pending, repositoryId, { asked: version }); }

    /** The list of this version did not come. The status can have gone on since then: that version is not what failed. */
    function pendingFailed(pending, repositoryId, version) {
        const entry = pending.get(repositoryId);
        return entry && entry.wanted === version ? withPending(pending, repositoryId, { isFailed: true }) : pending;
    }

    /**
     * A list that arrived. One of another context, of a repository that has none now, or older than the one that is there, changes nothing. An answer without a
     * list says what is known now, unless the status has gone on since the question: then the next answer counts. The status can name a version that the
     * database does not have yet: a list before it is `isLate`, and the next status asks again, also when it names the same version. A list has the `gap` of its time:
     * it can come before the status that has it.
     */
    function takePending(pending, contextId, list) {
        const entry = pending.get(list.repositoryId), version = versionOf(list.version);
        if (list.state !== 'Known') {
            if (list.contextId !== contextId || !entry || entry.state !== 'Known' || entry.wanted !== entry.asked) return pending;
            return withPending(pending, list.repositoryId, list.state === 'TooMany' ? Object.assign({ state: 'TooMany', count: list.count }, NO_LIST) : { state: 'Unknown', count: null, asked: NO_VERSION, isGap: true });
        }
        if (version === null) throw new Error('The list of uncommitted files has no version.');
        if (list.contextId !== contextId || !entry || entry.state === 'TooMany' || entry.state === 'NoCheckout') return pending;
        const isLate = version < entry.wanted, own = list.gap === undefined ? {} : { isUnscanned: list.gap === null, gap: list.gap === null ? entry.gap : list.gap };
        if (version < entry.version) return entry.version < entry.wanted ? withPending(pending, list.repositoryId, { isLate: true }) : pending;
        const isUnscanned = Object.assign({}, entry, own).isUnscanned === true;
        return withPending(pending, list.repositoryId, Object.assign(own, { isLate: isLate, isGap: isUnscanned || isLate && entry.isGap === true, version: version, headSha: list.headSha || null, files: new Map(list.entries.map(function (f) { return [f.path, f]; })) }));
    }

    function withPending(pending, repositoryId, changes) {
        if (!pending.has(repositoryId)) return pending;
        const next = new Map(pending);
        return next.set(repositoryId, Object.assign({}, pending.get(repositoryId), changes));
    }

    /**
     * The paths that were saved between two states of the list of a repository: new in it, or with another kind or a newer stamp. A stamp counts only when both
     * are known. Staging alone writes nothing. The first list of a session says nothing, and neither does the first one after a time when nobody listened.
     */
    function changedFiles(before, after) {
        if (!isNews(before, after)) return [];
        const own = before.files, next = after.files;
        return Array.from(next.keys()).filter(function (path) {
            const a = own.get(path), b = next.get(path);
            return !a || a.kind !== b.kind || a.isConflicted !== b.isConflicted || (!!a.stamp && !!b.stamp && a.stamp !== b.stamp);
        });
    }

    function isNews(before, after) { return !!before && !!after && !!before.files && !!after.files && before.files !== after.files && !before.isGap && !after.isUnscanned && !isOtherGap(before, after); }

    /**
     * The paths that left the list between two states of it, each time with why: { path, isCommitted }. When the checkout is at the same commit, what was not committed was
     * thrown away. Not the old path of a file that is renamed now: that file is in the list. The same lists as above say nothing.
     */
    function goneFiles(before, after) {
        if (!isNews(before, after)) return [];
        const renamed = new Set(Array.from(after.files.values(), function (f) { return f.oldPath; })), isCommitted = before.headSha !== after.headSha;
        return Array.from(before.files.keys()).filter(function (path) { return !after.files.has(path) && !renamed.has(path); }).map(function (path) { return { path: path, isCommitted: isCommitted }; });
    }

    /** Known, TooMany, NoCheckout (nothing can be uncommitted there) or Unknown. A list that could not be renewed is not known to be right any more. */
    function pendingState(entry) { return !entry || !entry.state || entry.isFailed ? 'Unknown' : entry.state; }

    activity.state = {
        noPending: noPending, pendingStatus: pendingStatus, wantedPending: wantedPending, isListMissing: isListMissing, askPending: askPending, pendingFailed: pendingFailed, takePending: takePending, pendingMissed: pendingMissed, changedFiles: changedFiles, goneFiles: goneFiles, pendingState: pendingState,
        empty: empty, open: open, save: save, hasSound: hasSound, keepSound: keepSound, soundThemeOf: soundThemeOf, keepSoundTheme: keepSoundTheme, hasTheatre: hasTheatre, keepTheatre: keepTheatre, begin: begin, unseenSteps: unseenSteps, capture: capture, resetLayout: resetLayout,
        encode: encode, decode: decode, START: START, PREFIX: PREFIX, INDEX: INDEX, MOST: MOST, MOST_CHARACTERS: MOST_CHARACTERS, MOST_CONTEXTS: MOST_CONTEXTS
    };
})();
