// Stand-in for activity-model.js: decodes the payload, applies steps, seeks through checkpoints. Shared by all candidates.
(function () {
    'use strict';
    var activity = window.grayMoonActivity = window.grayMoonActivity || {};
    var CHECKPOINT = 256;
    var CHANGES = 6;
    var NET_NONE = 0, NET_DELETED = 3, NET_TRANSIENT = 5;
    var KIND_RENAMED = 4;

    /** Global node ids: repositories first, then the rows of each path table, then rows that arrive later. */
    function createModel(payload) {
        var manifest = payload.manifest;
        var repoCount = manifest.repositories.length;
        var total = repoCount, r, i;
        payload.pathTables.forEach(function (pages) { pages.forEach(function (p) { total += p.name.length; }); });
        var capacity = total + 1024;
        var model = {
            manifest: manifest, repoCount: repoCount, nodeCount: total, capacity: capacity,
            parent: new Int32Array(capacity), repoOf: new Int32Array(capacity), isFile: new Uint8Array(capacity),
            name: new Array(total), ids: [],
            net: new Uint8Array(capacity), count: new Uint16Array(capacity),
            totals: new Int32Array(capacity * CHANGES), // per folder and repository: files by net state
            activityTotal: new Int32Array(capacity),
            steps: [], cursor: 0, checkpoints: []
        };
        var next = repoCount;
        for (r = 0; r < repoCount; r++) {
            model.parent[r] = -1; model.repoOf[r] = r; model.name[r] = manifest.repositories[r].name;
            var ids = [];
            payload.pathTables[r].forEach(function (page) {
                for (var n = 0; n < page.name.length; n++) {
                    var id = next++;
                    ids.push(id);
                    model.repoOf[id] = r;
                    model.parent[id] = page.parentIndex[n] < 0 ? r : ids[page.parentIndex[n]];
                    model.name[id] = page.name[n];
                    model.isFile[id] = 1;
                }
            });
            model.ids.push(ids);
        }
        for (i = repoCount; i < total; i++) if (model.parent[i] >= repoCount) model.isFile[model.parent[i]] = 0;
        payload.chunks.forEach(function (chunk) { addSteps(model, chunk, null); });
        buildCheckpoints(model);
        seek(model, 0);
        return model;
    }

    function addSteps(model, chunk, target) {
        var s = chunk.steps, e = chunk.events, list = target || model.steps;
        for (var i = 0; i < s.repoIndex.length; i++) {
            list.push({ repo: s.repoIndex[i], spine: s.spineIndex[i], sha: s.sha[i], time: s.time[i], author: s.authorIndex[i], group: s.groupId[i], subject: s.subject[i], nodes: [], kinds: [], from: [], nets: [] });
        }
        for (i = 0; i < e.stepIndex.length; i++) {
            var step = list[e.stepIndex[i]];
            var ids = model.ids[step.repo];
            step.nodes.push(ids[e.pathIndex[i]]); step.kinds.push(e.kind[i]);
            step.from.push(e.fromPathIndex[i] < 0 ? -1 : ids[e.fromPathIndex[i]]); step.nets.push(e.netAfter[i]);
        }
    }

    function setNet(model, id, net, events) {
        var old = model.net[id];
        model.net[id] = net;
        if (events) model.count[id] += events;
        for (var p = model.parent[id]; p >= 0; p = model.parent[p]) {
            if (old !== net) {
                if (old !== NET_NONE) model.totals[p * CHANGES + old]--;
                if (net !== NET_NONE) model.totals[p * CHANGES + net]++;
            }
            model.activityTotal[p] += events;
        }
    }

    function apply(model, step) {
        for (var i = 0; i < step.nodes.length; i++) {
            if (step.kinds[i] === KIND_RENAMED && step.from[i] >= 0) {
                var source = step.from[i];
                setNet(model, source, model.net[source] === 1 || model.net[source] === NET_TRANSIENT ? NET_TRANSIENT : NET_DELETED, 0);
            }
            setNet(model, step.nodes[i], step.nets[i], 1);
        }
    }

    function clear(model) {
        model.net.fill(0); model.count.fill(0); model.totals.fill(0); model.activityTotal.fill(0);
    }

    function buildCheckpoints(model) {
        clear(model);
        model.checkpoints = [];
        for (var i = 0; i < model.steps.length; i++) {
            if (i % CHECKPOINT === 0) model.checkpoints.push({ net: model.net.slice(0, model.nodeCount), count: model.count.slice(0, model.nodeCount) });
            apply(model, model.steps[i]);
        }
        model.cursor = model.steps.length;
    }

    /** cursor = number of applied steps. */
    function seek(model, cursor) {
        var target = Math.max(0, Math.min(model.steps.length, cursor));
        if (target === model.cursor) return;
        if (target < model.cursor || target - model.cursor > CHECKPOINT) {
            var index = Math.min(model.checkpoints.length - 1, Math.floor(target / CHECKPOINT));
            var checkpoint = model.checkpoints[index];
            clear(model);
            model.net.set(checkpoint.net); model.count.set(checkpoint.count);
            for (var id = model.repoCount; id < model.nodeCount; id++) {
                if (model.net[id] === 0 && model.count[id] === 0) continue;
                for (var p = model.parent[id]; p >= 0; p = model.parent[p]) {
                    if (model.net[id] !== 0) model.totals[p * CHANGES + model.net[id]]++;
                    model.activityTotal[p] += model.count[id];
                }
            }
            model.cursor = index * CHECKPOINT;
        }
        while (model.cursor < target) apply(model, model.steps[model.cursor++]);
    }

    /** Adds rows and steps at the end. Returns the ids of the new nodes. */
    function append(model, payload) {
        var added = [];
        payload.paths.forEach(function (p) {
            for (var i = 0; i < p.name.length; i++) {
                if (model.nodeCount >= model.capacity) throw new Error('The model has no room for more nodes.');
                var id = model.nodeCount++;
                var ids = model.ids[p.repoIndex];
                model.repoOf[id] = p.repoIndex; model.isFile[id] = 1; model.name.push(p.name[i]);
                model.parent[id] = ids[p.parentIndex[i]];
                ids.push(id); added.push(id);
            }
        });
        var first = model.steps.length;
        var steps = [];
        var shifted = { steps: payload.steps, events: Object.assign({}, payload.events, { stepIndex: payload.events.stepIndex.map(function (s) { return s - first; }) }) };
        addSteps(model, shifted, steps);
        steps.forEach(function (s) { model.steps.push(s); });
        return added;
    }

    /** Replaces the steps of one repository and keeps the order of all others. */
    function reconcile(model, payload) {
        var fresh = [];
        addSteps(model, payload, fresh);
        var at = 0, cursor = model.cursor, result = [], newCursor = 0;
        model.steps.forEach(function (step, index) {
            if (step.repo === payload.repoIndex) { if (at < fresh.length) result.push(fresh[at++]); } else result.push(step);
            if (index + 1 === cursor) newCursor = result.length;
        });
        model.steps = result;
        buildCheckpoints(model);
        seek(model, newCursor);
    }

    function search(model, text, limit) {
        var found = [], lower = text.toLowerCase();
        for (var id = 0; id < model.nodeCount && found.length < limit; id++) if (model.name[id].toLowerCase().indexOf(lower) >= 0) found.push(id);
        return found;
    }

    activity.model = { create: createModel, seek: seek, append: append, reconcile: reconcile, search: search, CHANGES: CHANGES };
})();
