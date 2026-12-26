// Branch Activity: what is remembered of one Workspace or Feature between visits. Pure: the storage and the time are arguments, there is no DOM and
// no timer. Nothing here throws because of what is stored, or because the storage is full, blocked or missing.
//
// The state is a plain object that nobody changes: every function that has a newer one returns it.
//   owner           '{workspaceId}.{contextId}' it belongs to, null for one from `empty` that saw no data yet. Not stored: it is the key. A model or a store of
//                   another one is refused, so a late answer after a switch cannot mix two of them
//   intent          'Auto', 'ExplicitWorking' or 'ExplicitActivity' (ChangesPageMode.cs)
//   cursor          { repositoryId, sha, time } of the step that was applied last; START before the first step; null when nothing is known. Never a
//                   step number, because a new commit can land anywhere in the story
//   followLive      new commits are followed
//   isPlaying       the story was playing when the person left, on its way from an earlier moment: the next visit goes on with it. Only what somebody stopped is
//                   a moment to come back to
//   followCamera, speed, comparison ('commit' or 'branch'), camera ({ cx, cy, k } or null: the whole map), inspectorOpen, showAllEdges
//   layout          the `snapshot` of activity.layout, unchanged, or null: arrange everything anew
//   expanded        opened folders and repositories, { repositoryId, path }, the one opened last at the end
//   selected        { repositoryId, path } or null
//   lastSeen        { repositoryId, sha, time } for each repository: its last commit when the person was live at the end with the map in view, or
//                   when the first visit opened: what is there then is not news. The SHA is '' when it had no commits then
//
// What is kept when something is gone:
// - A repository that is no longer in the Workspace or Feature: everything about it is dropped with the next `capture`.
// - A repository that is there and was not read (first read, Worker away): everything about it is kept as it was. Its places and pins wait in the layout.
// - A path that is not in the data now: its pin and its expansion are kept, because it can come back (a folder whose tree is not loaded, a commit
//   that left the branch). Only the limits below end that.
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

    const VERSION = 1, LAYOUT_VERSION = 1;
    const PREFIX = 'graymoon.activity.v1.', INDEX = PREFIX + 'index', OWN_KEY = /^graymoon\.activity\.v1\.(\d{1,15}\.\d{1,15})$/;
    const MOST_CHARACTERS = 256 * 1024, MOST_CONTEXTS = 30;
    const MOST = { expanded: 2000, pins: 2000, places: 2000, lastSeen: 2000 };
    const MOST_PATH = 4096, MOST_SHA = 64, MOST_EARLIER = 200, FARTHEST = 1e9, FARTHEST_ON_MAP = 1e6; // the last three as in the modules that use them
    const INTENTS = ['Auto', 'ExplicitWorking', 'ExplicitActivity'], COMPARISONS = ['commit', 'branch'];
    const START = Object.freeze({ repositoryId: 0, sha: '', time: null });

    function empty() {
        return {
            owner: null, intent: 'Auto', cursor: null, followLive: true, isPlaying: false, followCamera: true, speed: 1, comparison: 'commit', camera: null, layout: null, expanded: [], selected: null,
            lastSeen: [], inspectorOpen: true, showAllEdges: false
        };
    }

    // The stored form: short lists in place of objects. Whatever is read from it is checked, and so is whatever is written.

    function encode(state) {
        const layout = state.layout || { repositories: [], pins: [] };
        return {
            schema: VERSION, intent: state.intent, cursor: state.cursor && commitRow(state.cursor), followLive: state.followLive, isPlaying: state.isPlaying, followCamera: state.followCamera, speed: state.speed,
            comparison: state.comparison, camera: state.camera && [state.camera.cx, state.camera.cy, state.camera.k],
            layoutVersion: LAYOUT_VERSION,
            places: layout.repositories.map(function (r) {
                const row = [r.id, r.x, r.y, r.commits, r.sha];
                if (r.earlier && r.earlier.length > 0) row.push(r.earlier.map(function (p) { return [p.path, p.x, p.y, p.since, p.until]; }));
                return row;
            }),
            pins: layout.pins.map(function (p) { return [p.repositoryId, p.path, p.x, p.y, p.since]; }),
            expanded: state.expanded.map(pathRow), selected: state.selected && pathRow(state.selected), lastSeen: state.lastSeen.map(commitRow),
            inspectorOpen: state.inspectorOpen, showAllEdges: state.showAllEdges
        };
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
    /** The basis (commits, sha, earlier pins) is only good as a whole. Without it the repository keeps its place and is arranged anew there. */
    function readPlace(v, noteDamage) {
        if (!Array.isArray(v) || !isId(v[0]) || !isOnMap(v[1]) || !isOnMap(v[2])) return undefined;
        const place = { id: v[0], x: v[1], y: v[2], commits: null, sha: null }, earlier = v.length > 5 ? readEarlier(v[5]) : [];
        if (v[3] === null && v[4] === null && v.length === 5) return place; // it had none
        if (v.length > 6 || !earlier || !isCount(v[3]) || !(v[3] === 0 ? v[4] === null : isSha(v[4]) && v[4] !== '')) { noteDamage(); return place; }
        place.commits = v[3];
        place.sha = v[4];
        if (earlier.length > 0) place.earlier = earlier;
        return place;
    }
    function readEarlier(v) {
        const isWhole = Array.isArray(v) && v.length <= MOST_EARLIER &&
            v.every(function (p) { return isRow(p, 5) && isPath(p[0]) && isOnMap(p[1]) && isOnMap(p[2]) && isCount(p[3]) && isCount(p[4]); });
        return isWhole ? v.map(function (p) { return { path: p[0], x: p[1], y: p[2], since: p[3], until: p[4] }; }) : null;
    }

    function idOf(entry) { return String(entry.repositoryId); }
    function pathKeyOf(entry) { return entry.repositoryId + '/' + entry.path; }
    function placeKeyOf(entry) { return String(entry.id); }

    /** The state in a parsed value of any kind. `damaged` names the parts that were not usable, whole or in part; everything else is kept. */
    function decode(raw) {
        const state = empty(), damaged = [];
        if (typeof raw !== 'object' || raw === null || Array.isArray(raw) || own(raw, 'schema') !== VERSION) return { state: null, damaged: ['everything'] };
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
        take('intent', oneOf(INTENTS));
        take('cursor', readCursor);
        take('followLive', flag);
        take('isPlaying', flag);
        take('followCamera', flag);
        take('speed', oneOf(activity.playback.SPEEDS));
        take('comparison', oneOf(COMPARISONS));
        take('camera', readCamera);
        take('selected', function (v) { return v === null ? null : readPath(v); });
        take('inspectorOpen', flag);
        take('showAllEdges', flag);
        state.expanded = list('expanded', readPath, pathKeyOf);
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
     *   dropped   how many entries did not fit: { expanded, earlier, pins, places, lastSeen }, and how many other contexts had to go because the storage of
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
            dropped.expanded += state.expanded.length - mine.expanded.length;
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

    function nothing() { return { expanded: 0, earlier: 0, pins: 0, places: 0, lastSeen: 0, contexts: 0 }; }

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
     * Takes entries out until the text fits, and says how many. First the expansions; then the earlier pins, which only keep some folders where they are,
     * all of one repository after the other; then the pins of folders and files, then those of repositories, then the places, then the last seen commits; in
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
                dropped[name]++;
                return false;
            });
        }
        function any() { return true; }
        drop('expanded', any);
        all.places = all.places.map(function (row) {
            if (over <= 0 || row.length < 6) return row;
            over -= JSON.stringify(row[5]).length + 1;
            dropped.earlier += row[5].length;
            return row.slice(0, 5);
        });
        drop('pins', function (row) { return row[1] !== ''; });
        drop('pins', any);
        drop('places', any);
        drop('lastSeen', any);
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
        setting(['intent']);
        setting(['cursor', 'followLive', 'isPlaying']);
        setting(['camera', 'followCamera']);
        ['speed', 'comparison', 'selected', 'inspectorOpen', 'showAllEdges'].forEach(function (name) { setting([name]); });
        result.expanded = entries('expanded', pathKeyOf, function (s) { return s.expanded; });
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

    // Between the state and the data.

    function ownerOf(model) { return model.manifest.workspaceId + '.' + model.manifest.contextId; }
    function isOf(state, model) { return !state.owner || state.owner === ownerOf(model); }

    /** Its history was read at least once: without commits it has none, and it is not only unknown. As in activity-playback.js. */
    function wasRead(repository) { return repository.state === 'Ready' || repository.spineCount > 0; }
    /** The first answer is on its way. When the Worker is away, the state is another one. */
    function isAwaited(repository) { return (repository.state === 'Missing' || repository.state === 'Loading') && !repository.coverage; }

    /**
     * Where to begin: what `activity.playback.open` takes, and the `how` of `activity.playback.adopt`. Null means not yet: the data is not complete or
     * of another context, or the first history of a repository is still being read. `{ noWait: true }` begins without those. Returns { how, notice, state }.
     * Go on with that state and save it at once: at the first visit it says that everything which is there was seen, also when the replay is not watched to
     * its end. The notice is null or
     *   'earlier'   the commit the person was at is gone; it opens at the last one before it, by time, of that repository
     *   'end'       it is gone and nothing says what came before it; it opens at the end
     */
    function begin(state, model, options) {
        if (!activity.model.isComplete(model) || !isOf(state, model) || (!(options && options.noWait) && model.manifest.repositories.some(isAwaited))) return null;
        if (state.cursor === null && state.lastSeen.length === 0) {
            return { how: { firstVisit: true }, notice: null, state: Object.assign({}, state, { owner: ownerOf(model), cursor: START, followLive: model.stepCount === 0, isPlaying: model.stepCount > 0, lastSeen: tipsOf(model, []) }) };
        }
        return Object.assign(resume(state, model), { state: state });
    }

    function resume(state, model) {
        const unseen = unseenSteps(state, model), cursor = state.cursor;
        if (cursor === null) return { how: { unseen: unseen }, notice: null };
        const at = cursor.repositoryId === 0 ? { position: 0, isExact: true } : findStep(model, cursor);
        if (state.followLive) {
            // Everything new is animated. Without the commit the person was at, that begins at the first new one.
            const from = at && at.isExact ? at.position : unseen.length > 0 ? unseen[0] : model.stepCount;
            return { how: { position: from, live: true, unseen: unseen }, notice: null };
        }
        if (!at) return { how: { unseen: unseen }, notice: 'end' };
        const how = state.isPlaying ? { position: at.position, playing: true, unseen: unseen } : { position: at.position, unseen: unseen };
        return { how: how, notice: at.isExact ? null : 'earlier' };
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
     *   intent, comparison, inspectorOpen, showAllEdges
     *   model        complete. Needed for everything below
     *   layout, playback, camera   the objects of the modules. A layout or playback that still has another model is left out: while the layout for newer data is
     *                made in parts, the old one says nothing about this model
     *   expanded     nodes, the one opened last at the end; selected: a node, or -1
     *   visible      true when the map is in view. Only then, and only live at the end, the commits count as seen
     */
    function capture(state, parts) {
        const model = parts.model;
        if (model && !isOf(state, model)) return state;
        const next = Object.assign({}, state);
        if (model) next.owner = ownerOf(model);
        ['intent', 'comparison', 'inspectorOpen', 'showAllEdges'].forEach(function (name) { if (parts[name] !== undefined) next[name] = parts[name]; });
        if (!model || model.repoCount === 0 || !activity.model.isComplete(model)) return next;
        const byId = new Map(model.manifest.repositories.map(function (r) { return [r.id, r]; }));
        function isHere(entry) { return byId.has(entry.repositoryId); }

        if (parts.layout && parts.layout.model === model) next.layout = activity.layout.snapshot(parts.layout);
        if (next.layout) next.layout = layoutOf(next.layout.repositories.filter(function (r) { return byId.has(r.id); }), next.layout.pins.filter(isHere));
        if (parts.expanded) {
            next.expanded = state.expanded.filter(function (e) { return activity.model.nodeAt(model, e.repositoryId, e.path) < 0; })
                .concat(Array.from(parts.expanded, function (node) { return entryOf(model, node); }));
        }
        next.expanded = next.expanded.filter(isHere);
        if (parts.selected !== undefined) next.selected = parts.selected >= 0 ? entryOf(model, parts.selected) : null;
        if (next.selected && !isHere(next.selected)) next.selected = null;
        if (parts.camera) {
            const camera = activity.camera.snapshot(parts.camera);
            next.followCamera = camera.following;
            if (camera.view) next.camera = camera.view;
        }
        next.lastSeen = state.lastSeen.filter(isHere);
        if (parts.playback && parts.playback.model === model) capturePlayback(next, model, parts);
        return next;
    }

    function capturePlayback(next, model, parts) {
        const p = parts.playback, status = activity.playback.status(p), repositories = model.manifest.repositories;
        next.speed = status.speed;
        if (model.stepCount === 0 && !repositories.every(wasRead)) return; // not empty, only unknown
        next.followLive = status.state === 'Live' || status.state === 'Idle';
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

    /**
     * The nodes of the stored expansions and of the selection (-1: none, or not in the data). `missing` are expansions without a node, for example a
     * folder that a person opened: load its tree page and ask again.
     */
    function resolve(state, model) {
        const result = { expanded: [], selected: -1, missing: [] };
        state.expanded.forEach(function (e) {
            const node = activity.model.nodeAt(model, e.repositoryId, e.path);
            if (node >= 0) result.expanded.push(node); else if (model.repoOfId.has(e.repositoryId)) result.missing.push(e);
        });
        if (state.selected) result.selected = activity.model.nodeAt(model, state.selected.repositoryId, state.selected.path);
        return result;
    }

    /** Pins, expansions and the camera are gone, and with the pins the places: a moved repository would stay where it is. The timeline does not notice. */
    function resetLayout(state) { return Object.assign({}, state, { layout: null, expanded: [], camera: null }); }

    activity.state = {
        empty: empty, open: open, save: save, begin: begin, unseenSteps: unseenSteps, capture: capture, resolve: resolve, resetLayout: resetLayout,
        encode: encode, decode: decode, START: START, PREFIX: PREFIX, INDEX: INDEX, MOST: MOST, MOST_CHARACTERS: MOST_CHARACTERS, MOST_CONTEXTS: MOST_CONTEXTS
    };
})();
