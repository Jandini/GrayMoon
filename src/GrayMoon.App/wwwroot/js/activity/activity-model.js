// Branch Activity: the data. Decodes the pieces of one projection generation, turns events into the state of every path at any position,
// adds it up for folders and repositories, and finds things by text. Pure: no DOM, no clock, no storage.
//
// The payload and its rules belong to the App: ActivityPayloads.cs has the format, BranchActivityReducer.cs the rules. The fixtures in
// GrayMoon.App.Tests/Fixtures/BranchActivity hold both sides to the same states.
//
// Everything is addressed by a node number: first the repositories in the order of the manifest, then the rows of all path tables, then
// entries of trees that were opened (addTreePage). A parent has a lower number than what is in it. Names are untrusted text: they are only
// ever compared, never used as the key of an object.
//
// A piece of another generation is refused and changes nothing. A piece that does not fit together is an error, and from then on the model cannot be
// used any more: `problem` says why. Load the data again then.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const SCHEMA_VERSION = 1;
    const KIND = { added: 1, modified: 2, deleted: 3, renamed: 4, copied: 5, typeChanged: 6 };
    const NET = { untouched: 0, added: 1, modified: 2, deleted: 3, touchedUnchanged: 4, transient: 5 };
    const NETS = 6;
    // How a file came to be what it is, besides its net state. It stays until the file is added again, deleted or renamed away.
    const SIGNS = ['none', 'renamed', 'copied', 'type-changed'];
    const CHECKPOINT_INTERVAL = 256;
    const CHECKPOINT_BYTES = 64 * 1024 * 1024;
    const ROW_BYTES = 10;
    const MOST_CHANGES = 4096;
    const NODES_IN_STEP = 2000;

    /** An empty model for the manifest. It takes the pieces in any order. */
    function create(manifest, options) {
        if (manifest.schemaVersion !== SCHEMA_VERSION) throw new Error('Unknown version of the activity data: ' + manifest.schemaVersion);
        const repositories = manifest.repositories, repoCount = repositories.length;
        const firstNode = new Int32Array(repoCount + 1);
        firstNode[0] = repoCount;
        for (let r = 0; r < repoCount; r++) firstNode[r + 1] = firstNode[r] + repositories[r].pathCount;
        const rowEnd = firstNode[repoCount], steps = manifest.stepCount, events = manifest.eventCount;
        if (rowEnd > repoCount && !(manifest.pathPageCount > 0)) broken('paths without a page');
        // Long histories with many paths get fewer checkpoints, so that they stay within a fixed amount of memory.
        const least = Math.ceil(steps * rowEnd * ROW_BYTES / CHECKPOINT_BYTES / CHECKPOINT_INTERVAL) * CHECKPOINT_INTERVAL;
        const model = {
            manifest: manifest, generation: manifest.projectionGeneration, repoCount: repoCount, firstNode: firstNode, rowEnd: rowEnd, nodeCount: rowEnd,
            repoOfId: new Map(repositories.map(function (r, i) { return [r.id, i]; })),
            // One entry for each node.
            parent: new Int32Array(rowEnd).fill(-1), repoOf: new Int32Array(rowEnd), name: new Array(rowEnd).fill(''),
            firstChild: new Int32Array(rowEnd).fill(-1), nextSibling: new Int32Array(rowEnd).fill(-1), lastChild: new Int32Array(rowEnd).fill(-1),
            isFile: new Uint8Array(rowEnd), // named by an event, or a file of an opened tree; a node can be a file and a folder
            net: new Uint8Array(rowEnd), count: new Int32Array(rowEnd), sign: new Uint8Array(rowEnd), lineage: new Int32Array(rowEnd).fill(-1),
            totals: new Int32Array(rowEnd * NETS), // files in the folder or repository, at any depth, by net state
            events: new Int32Array(rowEnd), // events in the folder or repository, at any depth
            // One entry for each step.
            stepCount: steps, stepRepo: new Int32Array(steps), stepSpine: new Int32Array(steps), stepSha: new Array(steps).fill(''),
            stepTime: new Array(steps).fill(null), stepCommittedAt: new Array(steps).fill(null), stepAuthor: new Int32Array(steps), stepFlags: new Uint8Array(steps),
            stepGroup: new Int32Array(steps), stepSubject: new Array(steps).fill(''), stepSideCount: new Int32Array(steps), stepEventCount: new Int32Array(steps),
            stepFirstEvent: new Int32Array(steps + 1),
            authors: [],
            commits: new Int32Array(repoCount), // steps of each repository so far
            // One entry for each event.
            eventCount: events, eventStep: new Int32Array(events), eventNode: new Int32Array(events), eventFrom: new Int32Array(events), eventKind: new Uint8Array(events),
            eventNet: new Uint8Array(events), eventLineage: new Int32Array(events).fill(-1),
            pages: new Uint8Array(manifest.pathPageCount), pagesLeft: manifest.pathPageCount, chunkList: new Array(manifest.chunkCount).fill(null), chunksReady: 0,
            decodedSteps: 0, decodedEvents: 0,
            loadedSteps: 0, // steps that can be shown: every event up to there has arrived
            position: 0, vector: new Int32Array(repoCount), revision: 0,
            interval: Math.max((options && options.checkpointInterval) || CHECKPOINT_INTERVAL, least), checkpoints: [],
            side: new Map(), treeKind: new Map(), listed: new Map(), isListShown: true, byPath: null, shas: null, search: null, lineageEvents: null, problem: null,
            changes: null // what seek changed, one entry after the other, for whoever adds up; a new object means that everything may have changed
        };
        forgetChanges(model);
        for (let r = 0; r < repoCount; r++) {
            model.repoOf[r] = r;
            model.name[r] = repositories[r].name;
            model.repoOf.fill(r, firstNode[r], firstNode[r + 1]);
        }
        return model;
    }

    function broken(what) { throw new Error('The activity data does not fit together: ' + what); }
    function within(value, from, end) { return Number.isInteger(value) && value >= from && value < end; }
    /** Seconds since 1970, or null for a commit without a date. */
    function isTime(value) { return value === null || Number.isSafeInteger(value); }
    function checkVersion(piece) { if (piece.schemaVersion !== SCHEMA_VERSION) throw new Error('Unknown version of the activity data: ' + piece.schemaVersion); }

    /** Lists of the same length, one for each column. Returns that length. */
    function checkColumns(what, columns, names) {
        if (!columns || !Array.isArray(columns[names[0]])) broken(what + ' without a list');
        const length = columns[names[0]].length;
        names.forEach(function (name) { if (!Array.isArray(columns[name]) || columns[name].length !== length) broken('the list ' + name + ' of ' + what); });
        return length;
    }

    /** 'taken', 'repeated', or 'refused' for a piece of another generation: the manifest is old then, or the piece is. */
    function take(model, piece, add) {
        usable(model);
        if (piece.projectionGeneration !== model.generation) return 'refused';
        try {
            checkVersion(piece);
            return add(model, piece);
        } catch (error) {
            model.problem = error.message; // a part of the piece may be in the model already
            throw error;
        }
    }

    function usable(model) { if (model.problem) throw new Error(model.problem); }

    /** Why the model cannot be used any more, or null. */
    function problem(model) { return model.problem; }

    function addPathPage(model, page) { return take(model, page, readPathPage); }
    function addChunk(model, chunk) { return take(model, chunk, readChunk); }

    function readPathPage(model, page) {
        if (!within(page.page, 0, model.pages.length) || !Array.isArray(page.sections)) broken('path page ' + page.page);
        if (model.pages[page.page]) return 'repeated';
        page.sections.forEach(function (section) {
            const count = checkColumns('path page ' + page.page, section, ['name', 'parentIndex']), r = section.repoIndex;
            if (!within(r, 0, model.repoCount) || !within(section.firstRow, 0, Infinity) || model.firstNode[r] + section.firstRow + count > model.firstNode[r + 1]) broken('rows of repository ' + r);
            const first = model.firstNode[r], start = first + section.firstRow;
            for (let i = 0; i < count; i++) {
                const row = section.parentIndex[i];
                if (!within(row, -1, section.firstRow + i) || typeof section.name[i] !== 'string') broken('row ' + (section.firstRow + i) + ' of repository ' + r);
                model.parent[start + i] = row < 0 ? r : first + row;
                model.name[start + i] = section.name[i];
            }
        });
        model.pages[page.page] = 1;
        if (--model.pagesLeft === 0) {
            for (let id = model.repoCount; id < model.rowEnd; id++) {
                if (model.parent[id] < 0) broken('row ' + id + ' has no name');
                link(model, id);
            }
            sumUp(model);
            forgetChanges(model);
            model.search = null; // it knew no names
            model.revision++;
        }
        return 'taken';
    }

    function link(model, id) {
        const parent = model.parent[id];
        if (model.lastChild[parent] < 0) model.firstChild[parent] = id; else model.nextSibling[model.lastChild[parent]] = id;
        model.lastChild[parent] = id;
    }

    function readChunk(model, chunk) {
        if (!within(chunk.chunk, 0, model.chunkList.length)) broken('chunk ' + chunk.chunk);
        if (chunk.chunk < model.chunksReady || model.chunkList[chunk.chunk]) return 'repeated';
        model.chunkList[chunk.chunk] = chunk;
        // An event needs its step, and that can be in the chunk before: whatever follows on is decoded in order.
        while (model.chunksReady < model.chunkList.length && model.chunkList[model.chunksReady]) {
            decode(model, model.chunkList[model.chunksReady]);
            model.chunkList[model.chunksReady++] = null;
        }
        return 'taken';
    }

    function decode(model, chunk) {
        const s = chunk.steps, e = chunk.events, last = model.decodedSteps;
        const count = checkColumns('the steps', s, ['sha', 'repoIndex', 'spineIndex', 'time', 'committedAt', 'authorIndex', 'flags', 'groupId', 'subject', 'eventCount', 'sideCount']);
        const events = checkColumns('the events', e, ['stepIndex', 'pathIndex', 'kind', 'fromPathIndex', 'netAfter']);
        if (!Array.isArray(chunk.authors)) broken('the authors of chunk ' + chunk.chunk);
        if (chunk.firstStep !== last || chunk.firstEvent !== model.decodedEvents || chunk.firstAuthor !== model.authors.length ||
            last + count > model.stepCount || chunk.firstEvent + events > model.eventCount) broken('chunk ' + chunk.chunk + ' does not follow the one before it');
        chunk.authors.forEach(function (name) {
            if (typeof name !== 'string') broken('author ' + model.authors.length);
            model.authors.push(name);
        });
        for (let i = 0; i < count; i++) {
            const step = last + i;
            if (!within(s.repoIndex[i], 0, model.repoCount) || !within(s.authorIndex[i], 0, model.authors.length) || !within(s.eventCount[i], 0, model.eventCount - model.stepFirstEvent[step] + 1) ||
                typeof s.sha[i] !== 'string' || typeof s.subject[i] !== 'string' || !isTime(s.time[i]) || !isTime(s.committedAt[i]) || !within(s.flags[i], 0, 256) ||
                !within(s.groupId[i], 0, Infinity) || !within(s.sideCount[i], 0, Infinity)) broken('step ' + step);
            // The commits of a repository are counted from 1, in their order and without gaps: the layout goes by that number.
            if (s.spineIndex[i] !== ++model.commits[s.repoIndex[i]]) broken('the number of the commit at step ' + step);
            model.stepRepo[step] = s.repoIndex[i];
            model.stepSpine[step] = s.spineIndex[i];
            model.stepSha[step] = s.sha[i];
            model.stepTime[step] = s.time[i];
            model.stepCommittedAt[step] = s.committedAt[i];
            model.stepAuthor[step] = s.authorIndex[i];
            model.stepFlags[step] = s.flags[i];
            model.stepGroup[step] = s.groupId[i];
            model.stepSubject[step] = s.subject[i];
            model.stepSideCount[step] = s.sideCount[i];
            model.stepEventCount[step] = s.eventCount[i];
            model.stepFirstEvent[step + 1] = model.stepFirstEvent[step] + s.eventCount[i];
        }
        model.decodedSteps = last + count;
        for (let i = 0; i < events; i++) {
            const number = chunk.firstEvent + i, step = e.stepIndex[i];
            if (!within(step, 0, model.decodedSteps) || number < model.stepFirstEvent[step] || number >= model.stepFirstEvent[step + 1]) broken('event ' + number);
            const r = model.stepRepo[step], first = model.firstNode[r], rows = model.firstNode[r + 1] - first;
            if (!within(e.pathIndex[i], 0, rows) || !within(e.fromPathIndex[i], -1, rows) || !within(e.kind[i], KIND.added, KIND.typeChanged + 1) ||
                (e.kind[i] === KIND.renamed && e.fromPathIndex[i] < 0) || !within(e.netAfter[i], NET.added, NETS)) broken('event ' + number);
            const node = first + e.pathIndex[i], from = e.fromPathIndex[i] < 0 ? -1 : first + e.fromPathIndex[i];
            model.eventStep[number] = step;
            model.eventNode[number] = node;
            model.eventFrom[number] = from;
            model.eventKind[number] = e.kind[i];
            model.eventNet[number] = e.netAfter[i];
            model.isFile[node] = 1;
            if (from >= 0) model.isFile[from] = 1;
        }
        model.decodedEvents = chunk.firstEvent + events;
        while (model.loadedSteps < model.decodedSteps && model.stepFirstEvent[model.loadedSteps + 1] <= model.decodedEvents) model.loadedSteps++;
        if (chunk.chunk === model.chunkList.length - 1 && (model.decodedSteps !== model.stepCount || model.decodedEvents !== model.eventCount || model.loadedSteps !== model.stepCount)) broken('steps or events are missing at the end');
    }

    /** Every path has its name and every step its events. */
    function isComplete(model) { return pathsReady(model) && model.loadedSteps === model.stepCount && model.chunksReady === model.chunkList.length; }
    function pathsReady(model) { return model.pagesLeft === 0 && !model.problem; }

    /** 0 to 4 for one file, from the number of its events: 1, 2 to 3, 4 to 7, 8 and more. It says nothing about their size or quality. */
    function intensity(count) { return count === 0 ? 0 : count === 1 ? 1 : count <= 3 ? 2 : count <= 7 ? 3 : 4; }
    /** 0 to 4 for a folder or a repository, from the number of events in it: 1 to 3, 4 to 15, 16 to 63, 64 and more. */
    function groupIntensity(count) { return count === 0 ? 0 : count <= 3 ? 1 : count <= 15 ? 2 : count <= 63 ? 3 : 4; }

    /** Shows the state after the first `target` steps: 0 is the start. Steps that have not arrived cannot be shown. Returns the position. */
    function seek(model, target) {
        usable(model);
        if (typeof target !== 'number' || target !== target) throw new Error('Not a position: ' + target);
        const wanted = Math.max(0, Math.min(model.loadedSteps, Math.floor(target)));
        if (wanted === model.position) return wanted;
        const nearest = Math.min(Math.floor(wanted / model.interval), model.checkpoints.length - 1);
        const jump = nearest >= 0 && (wanted < model.position || nearest * model.interval > model.position);
        if (jump) {
            const kept = model.checkpoints[nearest];
            model.net.set(kept.net);
            model.count.set(kept.count);
            model.sign.set(kept.sign);
            model.lineage.set(kept.lineage);
            model.vector.set(kept.vector);
            model.position = nearest * model.interval;
        }
        // Adding up again costs one pass over all nodes; carrying every event up to its repository is cheaper only for few events.
        const carry = !jump && model.stepFirstEvent[wanted] - model.stepFirstEvent[model.position] < model.nodeCount / 8;
        while (model.position < wanted) {
            if (model.position % model.interval === 0 && model.position / model.interval === model.checkpoints.length) keep(model);
            apply(model, model.position++, carry);
        }
        if (!carry) { sumUp(model); forgetChanges(model); }
        model.revision++;
        return wanted;
    }

    function forgetChanges(model) { model.changes = { node: [], before: [], after: [], more: [] }; }

    function keep(model) {
        model.checkpoints.push({
            net: model.net.slice(0, model.rowEnd), count: model.count.slice(0, model.rowEnd), sign: model.sign.slice(0, model.rowEnd), lineage: model.lineage.slice(0, model.rowEnd), vector: model.vector.slice()
        });
    }

    /** The rules of BranchActivityReducer.cs. */
    function apply(model, step, carry) {
        const net = model.net, count = model.count, lineage = model.lineage;
        model.vector[model.stepRepo[step]] = model.stepSpine[step];
        for (let e = model.stepFirstEvent[step], end = model.stepFirstEvent[step + 1]; e < end; e++) {
            const node = model.eventNode[e], from = model.eventFrom[e], kind = model.eventKind[e];
            let events = count[node], file = lineage[node];
            if (kind === KIND.renamed) {
                events = count[from];
                file = lineage[from];
                set(model, from, net[from] === NET.added || net[from] === NET.transient ? NET.transient : NET.deleted, 0, -1, carry);
            } else if (kind === KIND.copied) {
                events = 0;
                file = -1;
            }
            if (file < 0) file = e;
            if (kind === KIND.renamed) { model.sign[from] = 0; model.sign[node] = 1; } else if (kind !== KIND.modified) model.sign[node] = kind === KIND.copied ? 2 : kind === KIND.typeChanged ? 3 : 0;
            model.eventLineage[e] = file;
            set(model, node, model.eventNet[e], events + 1, file, carry);
        }
    }

    function set(model, node, net, count, lineage, carry) {
        const before = model.net[node], more = count - model.count[node];
        model.net[node] = net;
        model.count[node] = count;
        model.lineage[node] = lineage;
        if (!carry || model.pagesLeft > 0) return;
        if (model.changes.node.length >= MOST_CHANGES) forgetChanges(model);
        model.changes.node.push(node);
        model.changes.before.push(before);
        model.changes.after.push(net);
        model.changes.more.push(more);
        for (let p = model.parent[node]; p >= 0; p = model.parent[p]) {
            if (before !== net) {
                if (before !== NET.untouched) model.totals[p * NETS + before]--;
                if (net !== NET.untouched) model.totals[p * NETS + net]++;
            }
            model.events[p] += more;
        }
    }

    function sumUp(model) {
        if (model.pagesLeft > 0) return;
        const totals = model.totals, events = model.events;
        totals.fill(0);
        events.fill(0);
        for (let id = model.nodeCount - 1; id >= model.repoCount; id--) {
            const parent = model.parent[id], to = parent * NETS, own = id * NETS;
            for (let n = 1; n < NETS; n++) totals[to + n] += totals[own + n];
            if (model.net[id] !== NET.untouched) totals[to + model.net[id]]++;
            events[parent] += events[id] + model.count[id];
        }
    }

    /** Files of the folder or repository that a commit up to the position touched, at any depth. */
    function touchedIn(model, node) {
        const at = node * NETS, t = model.totals;
        return t[at + 1] + t[at + 2] + t[at + 3] + t[at + 4] + t[at + 5];
    }

    /** What most of the touched files of a folder or repository are now, as a net state; 0 when none was touched. */
    function mainChange(model, node) {
        let best = 0, most = 0;
        for (let n = 1; n < NETS; n++) if (model.totals[node * NETS + n] > most) { most = model.totals[node * NETS + n]; best = n; }
        return best;
    }

    function pathOf(model, node) {
        if (node < model.repoCount) return '';
        const names = [];
        for (let id = node; id >= model.repoCount; id = model.parent[id]) names.push(model.name[id]);
        return names.reverse().join('/');
    }

    function key(parent, name) { return parent + '/' + name; }

    /** The node of a path, for example of a stored selection. '' is the repository. -1 when it is not in this data. */
    function nodeAt(model, repositoryId, path) {
        let node = model.repoOfId.has(repositoryId) ? model.repoOfId.get(repositoryId) : -1;
        if (node < 0 || path === '') return node;
        const index = pathIndex(model), names = path.split('/');
        for (let i = 0; i < names.length && node >= 0; i++) node = index.has(key(node, names[i])) ? index.get(key(node, names[i])) : -1;
        return node;
    }

    function pathIndex(model) {
        if (model.pagesLeft > 0) return new Map();
        finish(indexPathsInSteps(model));
        return model.byPath;
    }

    /** Prepares `nodeAt`. No nodes can be added before it is done. */
    function* indexPathsInSteps(model) {
        if (model.byPath) return;
        const index = new Map();
        for (let id = model.repoCount; id < model.nodeCount; id++) {
            index.set(key(model.parent[id], model.name[id]), id);
            if (id % NODES_IN_STEP === 0) yield;
        }
        model.byPath = index;
    }

    /** For every node of `model` the node with the same path in `previous`, or -1. */
    function mapNodes(model, previous) { return finish(mapNodesInSteps(model, previous)); }

    function finish(steps) { for (; ;) { const next = steps.next(); if (next.done) return next.value; } }

    /** The same in small steps, for a caller that has other work in between. */
    function* mapNodesInSteps(model, previous) {
        const map = new Int32Array(model.nodeCount).fill(-1);
        for (let r = 0; r < model.repoCount; r++) {
            const id = model.manifest.repositories[r].id, r0 = map[r] = previous.repoOfId.has(id) ? previous.repoOfId.get(id) : -1;
            if (r0 < 0) continue;
            // Mostly the rows are the same up to where the new ones begin.
            const first = model.firstNode[r], first0 = previous.firstNode[r0], rows = Math.min(model.firstNode[r + 1] - first, previous.firstNode[r0 + 1] - first0);
            for (let i = 0; i < rows && model.name[first + i] === previous.name[first0 + i]; i++) {
                const parent = model.parent[first + i], parent0 = previous.parent[first0 + i];
                if (parent === r ? parent0 !== r0 : parent - first !== parent0 - first0) break;
                map[first + i] = first0 + i;
            }
            yield;
        }
        let index = null;
        for (let id = model.repoCount; id < model.nodeCount; id++) {
            if (id % NODES_IN_STEP === 0) yield;
            if (map[id] >= 0 || map[model.repoOf[id]] < 0) continue;
            if (!index) { yield* indexPathsInSteps(previous); index = pathIndex(previous); }
            const parent = map[model.parent[id]];
            const found = parent < 0 ? undefined : index.get(key(parent, model.name[id]));
            if (found !== undefined) map[id] = found;
        }
        return map;
    }

    /**
     * Where a position of an earlier generation is in this one, and which steps are new. A new commit can land anywhere in the story, and commits can be
     * gone, so a step is recognized by its repository and SHA and never by its number. The position is after the step the person was at or, when
     * that commit is gone, after the last one before it that is still there (`exact` is false then). While commits of this generation are still
     * missing the answer is not `ready`: ask again then. When the earlier one was never complete, nobody can say what is new: `added` is empty.
     */
    function mapPosition(model, previous, position) {
        const steps = new Map(), known = new Set(), result = { ready: true, position: 0, exact: true, added: [], removed: [] };
        if (model.problem || model.loadedSteps < model.stepCount) { result.ready = result.exact = false; return result; }
        function name(of, step) { return of.manifest.repositories[of.stepRepo[step]].id + '/' + of.stepSha[step]; }
        for (let s = 0; s < model.decodedSteps; s++) steps.set(name(model, s), s);
        for (let s = 0; s < previous.decodedSteps; s++) {
            const at = name(previous, s);
            known.add(at);
            if (!steps.has(at)) result.removed.push(s);
        }
        if (previous.decodedSteps === previous.stepCount) for (let s = 0; s < model.decodedSteps; s++) if (!known.has(name(model, s))) result.added.push(s);
        for (let s = Math.min(position, previous.decodedSteps) - 1; s >= 0; s--) {
            const at = steps.get(name(previous, s));
            if (at !== undefined) { result.position = at + 1; break; }
            result.exact = false;
        }
        return result;
    }

    /** The events of the file that is or was last at the node at the current position, oldest first, also those under its earlier names. */
    function fileHistory(model, node) {
        let file = node < model.rowEnd ? model.lineage[node] : -1;
        if (!model.lineageEvents || model.lineageEvents.steps !== model.position) {
            const index = new Map();
            for (let e = 0; e < model.stepFirstEvent[model.position]; e++) {
                const of = model.eventLineage[e];
                if (index.has(of)) index.get(of).push(e); else index.set(of, [e]);
            }
            model.lineageEvents = { steps: model.position, index: index };
        }
        if (file < 0) {
            // Renamed away: the file goes on at another path. Its history up to that rename belongs to this path too.
            for (let e = model.stepFirstEvent[model.position] - 1; e >= 0 && node < model.rowEnd; e--) {
                if (model.eventFrom[e] === node && model.eventKind[e] === KIND.renamed) { file = model.eventLineage[e]; break; }
            }
        }
        return (model.lineageEvents.index.get(file) || []).map(function (e) {
            return { event: e, step: model.eventStep[e], node: model.eventNode[e], from: model.eventFrom[e], kind: model.eventKind[e], net: model.eventNet[e] };
        });
    }

    /** One page of the commits that a merge brought in. `offset` is the one that was asked for: the page does not repeat it. */
    function addSideCommits(model, page, offset) {
        if (page.projectionGeneration !== model.generation) return 'refused';
        checkVersion(page);
        if (!model.repoOfId.has(page.repositoryId) || !Array.isArray(page.commits) || !within(offset, 0, Infinity)) broken('side commits of repository ' + page.repositoryId);
        const at = page.repositoryId + '/' + page.mergeSha;
        if (!model.side.has(at)) model.side.set(at, { commits: [], count: -1 });
        const kept = model.side.get(at);
        if (page.commits.length > 0 && kept.commits[offset]) return 'repeated';
        page.commits.forEach(function (commit, i) { kept.commits[offset + i] = commit; });
        if (page.nextOffset === null || page.nextOffset === undefined) kept.count = offset + page.commits.length;
        return 'taken';
    }

    /** The side commits that follow on from the first one, and the offset to ask for next; null when all are there. */
    function sideCommits(model, repositoryId, mergeSha) {
        const kept = model.side.get(repositoryId + '/' + mergeSha), commits = [];
        if (!kept) return { commits: commits, nextOffset: 0 };
        while (kept.commits[commits.length]) commits.push(kept.commits[commits.length]);
        return { commits: commits, nextOffset: commits.length === kept.count ? null : commits.length };
    }

    /**
     * Adds the untouched entries of a folder that a person opened. Returns the new nodes; entries that are there already are left alone. It needs the
     * paths of the commits first (`pathsReady`): without them nobody can say which entries are there already. A page of another generation, when it
     * names one, adds nothing.
     */
    function addTreePage(model, page) {
        checkVersion(page);
        if (!pathsReady(model)) throw new Error(model.problem || 'A folder can be opened only when all paths have arrived.');
        if (!Array.isArray(page.entries) || page.entries.some(function (entry) { return !entry || typeof entry.name !== 'string'; })) broken('the entries of a folder');
        if (page.projectionGeneration !== undefined && page.projectionGeneration !== null && page.projectionGeneration !== model.generation) return [];
        const folder = nodeAt(model, page.repositoryId, page.folder), added = [];
        if (folder < 0) return added;
        const index = pathIndex(model);
        page.entries.forEach(function (entry) {
            const at = key(folder, entry.name);
            if (index.has(at)) { if (index.get(at) >= model.rowEnd) model.treeKind.set(index.get(at), entry.kind); return; }
            const id = model.nodeCount;
            grow(model, id + 1);
            model.nodeCount++;
            model.parent[id] = folder;
            model.repoOf[id] = model.repoOf[folder];
            model.name.push(entry.name);
            model.isFile[id] = entry.kind === 'Folder' ? 0 : 1;
            model.treeKind.set(id, entry.kind);
            link(model, id);
            index.set(at, id);
            added.push(id);
        });
        if (added.length > 0) model.revision++;
        return added;
    }

    /**
     * Nodes for files that no commit names, with the folders above them: `files` and `folders` are paths. What is there already is left alone. It needs all paths
     * of the commits. Until `setListed` names it, such a node only holds a place: it is not found by a search (`isSilent`).
     */
    function addPaths(model, repositoryId, files, folders) {
        const index = pathIndex(model), before = model.nodeCount, root = model.repoOfId.get(repositoryId);
        function add(path, isFile) {
            const names = path === '' ? [] : path.split('/');
            let node = root;
            names.forEach(function (name) {
                const at = key(node, name);
                let id = index.get(at);
                if (id === undefined) {
                    id = model.nodeCount;
                    grow(model, id + 1);
                    model.nodeCount++;
                    model.parent[id] = node;
                    model.repoOf[id] = root;
                    model.name.push(name);
                    link(model, id);
                    index.set(at, id);
                }
                node = id;
            });
            if (isFile) model.isFile[node] = 1;
        }
        files.forEach(function (path) { add(path, true); });
        (folders || []).forEach(function (path) { add(path, false); });
        if (model.nodeCount > before) model.revision++;
    }

    /** The nodes of a repository that are uncommitted files: with the folders above them they are there for a person. */
    function setListed(model, repositoryId, nodes) {
        const listed = new Set();
        nodes.forEach(function (node) { for (let id = node; id >= model.rowEnd && !listed.has(id); id = model.parent[id]) listed.add(id); });
        model.listed.set(repositoryId, listed);
    }

    /** At an earlier moment the uncommitted files are not there. True when that changed what there is. */
    function showListed(model, isShown) {
        if (model.isListShown === isShown) return false;
        model.isListShown = isShown;
        return Array.from(model.listed.values()).some(function (listed) { return listed.size > 0; });
    }

    /** Not to be named: a place that is only kept, and at an earlier moment every file that no commit has. */
    function isSilent(model, node) { return isUnlisted(model, node) || (!model.isListShown && node >= model.rowEnd && !model.treeKind.has(node)); }

    /** Only a place: neither a commit nor the list of uncommitted files has it. */
    function isUnlisted(model, node) {
        if (node < model.rowEnd || model.treeKind.has(node)) return false;
        const listed = model.listed.get(model.manifest.repositories[model.repoOf[node]].id);
        return !listed || !listed.has(node);
    }

    /** The path that a file has after the steps before `end`, when it was renamed away: the node of its newest one. */
    function newestOf(model, node, end) {
        const last = end > 0 ? model.stepFirstEvent[end] : 0;
        for (let from = 0; ;) {
            let e = last - 1;
            while (e >= from && model.eventNode[e] !== node && !(model.eventKind[e] === KIND.renamed && model.eventFrom[e] === node)) e--;
            if (e < from || model.eventNode[e] === node) return node;
            node = model.eventNode[e];
            from = e + 1;
        }
    }

    // Uncommitted files. The list of them and the history arrive on their own, in either order.

    /** The commits of every repository, the oldest first. */
    function shasOf(model) {
        if (!model.shas) {
            model.shas = model.manifest.repositories.map(function () { return []; });
            for (let s = 0; s < model.stepCount; s++) model.shas[model.stepRepo[s]].push(model.stepSha[s]);
        }
        return model.shas;
    }

    /**
     * How many commits of the repository are not newer than the one a list is about. All of them when the history does not have that one yet. One that was
     * in the history before and is not any more was rewritten: then it is the commits that stayed.
     */
    function commitsBefore(model, r, headSha, previous) {
        const info = model.manifest.repositories[r], shas = shasOf(model)[r], at = headSha === null ? -1 : shas.lastIndexOf(headSha);
        if (at >= 0) return { count: at + 1, isKnown: true };
        if (headSha === (info.tipSha || null)) return { count: shas.length, isKnown: true };
        if (headSha !== null && headSha === info.anchorSha) return { count: 0, isKnown: true };
        if (!previous || !previous.isKnown || previous.headSha !== headSha) return { count: shas.length, isKnown: false };
        let same = 0;
        while (same < previous.commits && same < shas.length && previous.shas[same] === shas[same]) same++;
        return { count: same, isKnown: true };
    }

    /**
     * The uncommitted files of a repository as they are shown, by path: { path, kind (A, M, D, R, C or T), from, isStaged, isChanged, isConflicted,
     * node, isNew, isHeld }. `node` is that of the history, or -1 for a file that no commit here names: it needs a place of its own. `isNew`: it was never
     * committed. `entry`: what activity-state.js keeps. `previous`: the last result for the same repository, or null.
     * - A commit that is newer than the list has taken up what it touched: those files have no sign until the next list.
     * - A file without a node that left the list was committed or thrown away. Which one, the history says: until it has the commit of the list (or will not
     *   come), the file stays as it was (`isHeld`). Then it has a node, or it is in `gone`, once.
     * When nothing is different the result is `previous` itself: most updates are about one repository of many.
     */
    function pendingFiles(model, repositoryId, entry, previous) {
        const r = model.repoOfId.get(repositoryId), info = model.manifest.repositories[r], files = new Map(), gone = [], list = entry && entry.files, headSha = list ? entry.headSha : null;
        if (previous && previous.model === model && previous.info === info && previous.list === list && previous.headSha === headSha && previous.gone.length === 0) return previous;
        const before = commitsBefore(model, r, headSha, previous), touched = new Set();
        function add(path, f, kind, from) {
            const at = nodeAt(model, repositoryId, path), node = at < model.rowEnd ? at : -1;
            if (node >= 0 && touched.has(node)) return;
            files.set(path, {
                path: path, kind: kind, from: from, isStaged: f.isStaged, isChanged: f.isChanged, isConflicted: f.isConflicted, stamp: f.stamp || null,
                node: node, isNew: node < 0 && (kind === 'A' || kind === 'R' || kind === 'C'), isHeld: false
            });
        }
        if (list) {
            for (let s = model.stepCount - 1; s >= 0 && before.count < shasOf(model)[r].length; s--) {
                if (model.stepRepo[s] !== r) continue;
                if (model.stepSpine[s] <= before.count) break;
                for (let e = model.stepFirstEvent[s]; e < model.stepFirstEvent[s] + model.stepEventCount[s]; e++) {
                    touched.add(model.eventNode[e]);
                    if (model.eventKind[e] === KIND.renamed) touched.add(model.eventFrom[e]);
                }
            }
            list.forEach(function (f) {
                add(f.path, f, f.kind, f.oldPath || null);
                if (f.kind === 'R' && f.oldPath && !list.has(f.oldPath)) add(f.oldPath, { isStaged: true, isChanged: false, isConflicted: false }, 'D', null);
            });
        }
        const isSettled = !list || info.state === 'Failed' || info.state === 'Deferred' || (info.state === 'Ready' && headSha === (info.tipSha || null));
        if (previous) previous.files.forEach(function (f, path) {
            if (f.node >= 0 || files.has(path)) return;
            const at = nodeAt(model, repositoryId, path);
            if (at >= 0 && at < model.rowEnd) return;
            if (isSettled) gone.push(path); else files.set(path, Object.assign({}, f, { isHeld: true }));
        });
        return { model: model, info: info, list: list, files: files, gone: gone, headSha: headSha, isKnown: before.isKnown, commits: before.count, shas: shasOf(model)[r] };
    }

    // The walk from file to file.

    /** The order of siblings in a tree: folders before files, then by name. */
    function compareSiblings(model, a, b) { return model.isFile[a] - model.isFile[b] || (model.name[a] < model.name[b] ? -1 : model.name[a] > model.name[b] ? 1 : a - b); }

    /** The files that a commit changed, each once and a renamed one at its new path, in the order of the tree. */
    function stepFiles(model, step) {
        if (model.walk && model.walk.step === step && model.walk.steps === model.loadedSteps) return model.walk.files;
        const first = model.stepFirstEvent[step], changed = new Set(model.eventNode.slice(first, first + model.stepEventCount[step])), files = [], inside = new Map(), roots = [];
        changed.forEach(place);
        roots.forEach(list);
        function place(node) {
            if (inside.has(node)) return;
            const above = model.parent[node];
            inside.set(node, []);
            if (above < 0) { roots.push(node); return; }
            place(above);
            inside.get(above).push(node);
        }
        function list(node) {
            if (changed.has(node)) files.push(node);
            inside.get(node).sort(function (a, b) { return compareSiblings(model, a, b); }).forEach(list);
        }
        model.walk = { step: step, steps: model.loadedSteps, files: files };
        return files;
    }

    /**
     * Where Next (way 1) and Previous (way -1) lead: { step, node } for a file of a commit, { uncommitted: i } for one of those that are not committed, null at
     * an end. The commits come one after the other and those without files are left out; after the last one come the uncommitted files.
     *   uncommitted  { count, at, isIn }: isIn says that the walk is in their list and not at a commit. at: its place there, a half before the place of one that
     *                went away. It is kept while the walk goes through a commit, and null when it never was there.
     */
    function walk(model, position, selected, way, uncommitted) {
        if (uncommitted.isIn) {
            const next = Math.ceil(uncommitted.at) - 1;
            return way > 0 ? nextUncommitted(uncommitted) : next >= 0 ? { uncommitted: next } : fileOf(model.stepCount - 1);
        }
        const files = position > 0 ? stepFiles(model, position - 1) : [], at = files.indexOf(selected);
        if (files.length > 0 && at < 0) return { step: position - 1, node: files[way > 0 ? 0 : files.length - 1] };
        if (at + way >= 0 && at + way < files.length) return { step: position - 1, node: files[at + way] };
        return fileOf(position - 1 + way) || (way > 0 ? nextUncommitted(uncommitted) : null);

        /** The first file of the next commit that has files, or the last file of one before. */
        function fileOf(from) {
            for (let s = from; s >= 0 && s < model.stepCount; s += way) {
                if (model.stepEventCount[s] === 0) continue;
                const there = stepFiles(model, s);
                return { step: s, node: there[way > 0 ? 0 : there.length - 1] };
            }
            return null;
        }
    }

    /** The next one in the list of uncommitted files, the first one at the start of it, or null after the last one. */
    function nextUncommitted(uncommitted) {
        const next = uncommitted.at === null ? 0 : Math.floor(uncommitted.at) + 1;
        return next < uncommitted.count ? { uncommitted: next } : null;
    }

    /**
     * Whether walk leads anywhere, for the buttons: after each step of a replay too, so no commit is put in order unless it is about its first or last file.
     */
    function canWalk(model, position, selected, way, uncommitted) {
        if (way > 0 && nextUncommitted(uncommitted)) return true;
        if (uncommitted.isIn) return way < 0 && (Math.ceil(uncommitted.at) >= 1 || hasFiles(model.stepCount - 1));
        if (hasFiles(position - 1 + way)) return true;
        if (position === 0 || model.stepEventCount[position - 1] === 0) return false;
        if (!isInStep(model, position - 1, selected)) return true;
        const files = stepFiles(model, position - 1);
        return files[way > 0 ? files.length - 1 : 0] !== selected;

        function hasFiles(from) {
            for (let s = from; s >= 0 && s < model.stepCount; s += way) if (model.stepEventCount[s] > 0) return true;
            return false;
        }
    }

    /** The commit of the step changed the file. */
    function isInStep(model, step, node) {
        if (step < 0 || node < 0) return false;
        const first = model.stepFirstEvent[step];
        return model.eventNode.subarray(first, first + model.stepEventCount[step]).includes(node);
    }

    function grow(model, count) {
        if (count <= model.parent.length) return;
        const size = Math.max(count, Math.ceil(model.parent.length * 1.5) + 256);
        ['parent', 'repoOf', 'firstChild', 'nextSibling', 'lastChild', 'isFile', 'net', 'count', 'sign', 'lineage', 'events', 'totals'].forEach(function (field) {
            const old = model[field], bigger = new old.constructor(field === 'totals' ? size * NETS : size);
            if (field === 'firstChild' || field === 'nextSibling' || field === 'lastChild' || field === 'lineage' || field === 'parent') bigger.fill(-1);
            bigger.set(old);
            model[field] = bigger;
        });
    }

    // Search.

    /** The texts that are searched. New nodes are added to them; what a person can find of all that is asked by each search. */
    function searchIndex(model) {
        const index = model.search || (model.search = { paths: [], nameAt: [], authors: null, commits: null, steps: -1 }), paths = index.paths;
        for (let id = paths.length; id < model.nodeCount; id++) {
            const parent = model.parent[id], before = parent < 0 ? '' : paths[parent] + '/';
            index.nameAt.push(before.length);
            paths.push(before + model.name[id].toLowerCase());
        }
        if (index.steps === model.loadedSteps) return index;
        const authors = index.authors = model.authors.map(function (name) { return name.toLowerCase(); });
        index.commits = model.stepSubject.map(function (subject, step) {
            const own = subject.toLowerCase();
            return { own: own, all: own + '\n' + (authors[model.stepAuthor[step]] || '') + '\n' + paths[model.stepRepo[step]] };
        });
        index.steps = model.loadedSteps;
        return index;
    }

    /**
     * Finds repositories, folders, files, commits and authors. Words are separated by spaces and all of them have to occur, without regard to case.
     * A path is found by its own name; the folders above it can help to narrow it down ("api reader"). A commit is found by its subject or the
     * start of its SHA. Results come by kind and then best match first; `nodes` has every node that was found, `total` counts everything.
     */
    function search(model, text, limit) {
        const terms = text.toLowerCase().split(/\s+/).filter(function (t) { return t !== ''; });
        // steps: every commit that was found, by itself or by its author; items has only the first ones.
        const result = { total: 0, nodes: [], steps: [], items: [] };
        if (terms.length === 0) return result;
        const index = searchIndex(model), found = { repository: [], folder: [], file: [], commit: [], author: [] };
        for (let id = 0; id < model.nodeCount; id++) {
            const path = index.paths[id], start = index.nameAt[id];
            let own = false, all = true;
            for (let t = 0; t < terms.length && all; t++) {
                const last = path.lastIndexOf(terms[t]);
                all = last >= 0;
                own = own || last + terms[t].length > start;
            }
            if (!all || !own || isSilent(model, id)) continue;
            const name = path.slice(start), rank = name === terms[terms.length - 1] ? 0 : name.startsWith(terms[terms.length - 1]) ? 1 : 2;
            const kind = id < model.repoCount ? 'repository' : model.isFile[id] ? 'file' : 'folder';
            result.nodes.push(id);
            found[kind].push({ kind: kind, rank: rank, node: id, repository: model.repoOf[id], step: -1, author: -1 });
        }
        for (let s = 0; s < model.loadedSteps; s++) {
            const commit = index.commits[s];
            let own = false, all = true;
            for (let t = 0; t < terms.length && all; t++) {
                const inOwn = commit.own.indexOf(terms[t]) >= 0 || (terms[t].length >= 4 && model.stepSha[s].startsWith(terms[t]));
                own = own || inOwn;
                all = inOwn || commit.all.indexOf(terms[t]) >= 0;
            }
            if (!own || !all) continue;
            found.commit.push({ kind: 'commit', rank: commit.own.startsWith(terms[0]) ? 0 : 1, node: -1, repository: model.stepRepo[s], step: s, author: model.stepAuthor[s] });
        }
        index.authors.forEach(function (name, a) {
            if (terms.every(function (t) { return name.indexOf(t) >= 0; })) found.author.push({ kind: 'author', rank: name.startsWith(terms[0]) ? 0 : 1, node: -1, repository: -1, step: -1, author: a });
        });
        const byAuthor = new Set(found.author.map(function (item) { return item.author; })), own = new Set(found.commit.map(function (item) { return item.step; }));
        for (let s = 0; s < model.loadedSteps; s++) if (own.has(s) || byAuthor.has(model.stepAuthor[s])) result.steps.push(s);
        ['repository', 'folder', 'file', 'commit', 'author'].forEach(function (kind) {
            result.total += found[kind].length;
            [0, 1, 2].forEach(function (rank) {
                found[kind].forEach(function (item) { if (item.rank === rank && result.items.length < limit) result.items.push(item); });
            });
        });
        return result;
    }

    activity.model = {
        create: create, addPathPage: addPathPage, addChunk: addChunk, addSideCommits: addSideCommits, addTreePage: addTreePage, pendingFiles: pendingFiles, newestOf: newestOf, addPaths: addPaths, setListed: setListed, showListed: showListed, isUnlisted: isUnlisted, isSilent: isSilent,
        isComplete: isComplete, pathsReady: pathsReady, problem: problem, seek: seek, intensity: intensity, groupIntensity: groupIntensity, touchedIn: touchedIn, mainChange: mainChange,
        pathOf: pathOf, nodeAt: nodeAt, mapNodes: mapNodes, mapNodesInSteps: mapNodesInSteps, indexPathsInSteps: indexPathsInSteps, mapPosition: mapPosition, fileHistory: fileHistory, sideCommits: sideCommits, search: search, compareSiblings: compareSiblings, stepFiles: stepFiles, walk: walk, canWalk: canWalk, isInStep: isInStep,
        KIND: KIND, NET: NET, NETS: NETS, SIGNS: SIGNS
    };
})();
