// Stand-in for activity-scene.js: level of detail, viewport culling, label declutter. Its output, the DrawList, is what every adapter draws.
//
// DrawList (world coordinates unless noted):
//   version      changes when nodes, edges, curves, rings or labels changed; an adapter may keep its buffers while it is the same
//   buildScale   the zoom the list was built for
//   nodes        count, id, x, y, r, style, heat (0-4), alpha, sign (SIGNS of the App), isNew (a dashed ring). The order is the paint order.
//                The first 'under' nodes (cluster areas) are painted below the edges, the others above them.
//   edges        count, id (= id of the child node), from, to, x1, y1, x2, y2, style, alpha. Straight containment lines.
//   curves       count, id, from, to, x1, y1, cx, cy, x2, y2, style, alpha. Dependencies: a quadratic curve with an arrow head at the end.
//   rings        count, id, x, y, r, style, alpha. Search matches and the selection.
//   labels       count, id, x, y, offset (screen pixels below the anchor), text, style. Text has a fixed size on the screen.
//   pulses       count, x, y, r, style, alpha, width (of the line, in pixels). Changes in every frame, without a new version.
//   edits        count, node, x, y, r, kind, isUnknown. Light dots of uncommitted files.
//   level, was, fade   how far a mark steps back while a commit is shown, as in the App.
// The App has more than this fixture can say, so some files get a sign, a dot or both by their number: the same ones for every candidate and run.
// Without use here: align, isUnknown and nodes.node.
(function () {
    'use strict';
    var activity = window.grayMoonActivity = window.grayMoonActivity || {};
    var TYPE = { repository: 0, folder: 1, file: 2, aggregate: 3, cluster: 4 };
    var CHANGES = 6;
    var MARGIN = 0.18, SCALE_RATIO = 1.12, MAX_LABELS = 260, MAX_PULSES = 96, PULSE_MS = 900, SECOND_MS = 180, SAVED_MS = 600, FADE_MS = 200, SAVED = 7, MOST_AT_ONCE = 24;
    var FILE_R = 4, FOLDER_R = 5, REPOSITORY_R = 11;
    var MIN_FILE_PX = 2.2, MIN_SUBTREE_PX = 6, FILE_EDGE_SCALE = 1.2, FILE_LABEL_SCALE = 2.6;

    function columns(fields, capacity) {
        var c = { count: 0, capacity: capacity };
        Object.keys(fields).forEach(function (f) { c[f] = new fields[f](capacity); });
        c.reserve = function () {
            if (c.count < c.capacity) return;
            c.capacity *= 2;
            Object.keys(fields).forEach(function (f) { var bigger = new fields[f](c.capacity); bigger.set(c[f]); c[f] = bigger; });
        };
        return c;
    }

    function createScene(model, layout) {
        var F = Float32Array, I = Int32Array, B = Uint8Array;
        var list = {
            version: 0, buildScale: 1,
            nodes: columns({ id: I, x: F, y: F, r: F, style: B, heat: B, alpha: F, sign: B, node: I, isNew: B, level: B, was: F }, 4096),
            edges: columns({ id: I, from: I, to: I, x1: F, y1: F, x2: F, y2: F, style: B, alpha: F, level: B, was: F }, 4096),
            curves: columns({ id: I, from: I, to: I, x1: F, y1: F, cx: F, cy: F, x2: F, y2: F, style: B, alpha: F, level: B, was: F }, 1024),
            rings: columns({ id: I, x: F, y: F, r: F, style: B, alpha: F }, 512),
            labels: columns({ id: I, x: F, y: F, offset: F, style: B, align: Int8Array, level: B, was: F }, MAX_LABELS),
            edits: columns({ node: I, x: F, y: F, r: F, kind: B, isUnknown: B }, 256),
            pulses: columns({ x: F, y: F, r: F, style: B, alpha: F, width: F }, MAX_PULSES)
        };
        list.labels.text = [];
        list.nodes.under = 0;
        list.fade = 1;
        var scene = {
            list: list, model: model, layout: layout, width: 0, height: 0, dirty: true, matches: [], showAllDependencies: false,
            activeRepositories: [], built: null, live: [], builds: 0,
            commit: null, before: null, // the shown commit and the one before it: { repo, nodes, at }
            holdsUncommitted: new Uint8Array(model.capacity || 0)
        };
        for (var id = model.repoCount; id < model.nodeCount; id++) if (model.isFile[id] && isUncommitted(id)) for (var p = model.parent[id]; p >= 0; p = model.parent[p]) scene.holdsUncommitted[p] = 1;
        return scene;
    }

    function isUncommitted(file) { return file % 16 === 1; }

    /** 0: not at all, 1: another file of the repository of the commit, 2: another repository. */
    function levelIn(commit, model, node) { return !commit ? 0 : model.repoOf[node] !== commit.repo ? 2 : model.isFile[node] && !commit.nodes.has(node) ? 1 : 0; }

    /** Every mark is of a node; those that stand for more have ids of their own. */
    function stepBack(scene, columns, node) {
        var i = columns.count - 1;
        columns.level[i] = levelIn(scene.commit, scene.model, node);
        columns.was[i] = levelIn(scene.before, scene.model, node);
    }

    /** The light dot at the mark that was added last. */
    function addEdit(scene, node, kind) {
        if (scene.commit) return; // the App has them only at the newest commit
        var e = scene.list.edits, n = scene.list.nodes, mark = n.count - 1;
        e.reserve();
        var i = e.count++;
        e.node[i] = node; e.x[i] = n.x[mark]; e.y[i] = n.y[mark]; e.r[i] = n.r[mark]; e.kind[i] = kind;
    }

    function addNode(list, id, x, y, r, style, heat, alpha) {
        var n = list.nodes; n.reserve();
        var i = n.count++;
        n.id[i] = id; n.x[i] = x; n.y[i] = y; n.r[i] = r; n.style[i] = style; n.heat[i] = heat; n.alpha[i] = alpha; n.sign[i] = n.isNew[i] = 0;
    }

    function addEdge(list, id, from, to, x1, y1, x2, y2, style, alpha) {
        var e = list.edges; e.reserve();
        var i = e.count++;
        e.id[i] = id; e.from[i] = from; e.to[i] = to; e.x1[i] = x1; e.y1[i] = y1; e.x2[i] = x2; e.y2[i] = y2; e.style[i] = style; e.alpha[i] = alpha;
    }

    function dominant(model, id) {
        var best = 0, most = 0;
        for (var c = 1; c < CHANGES; c++) { var v = model.totals[id * CHANGES + c]; if (v > most) { most = v; best = c; } }
        return best;
    }

    function heatOf(count) { return count >= 8 ? 4 : count >= 4 ? 3 : count >= 2 ? 2 : count >= 1 ? 1 : 0; }

    function aggregateHeat(model, id) {
        var files = 0;
        for (var c = 1; c < CHANGES; c++) files += model.totals[id * CHANGES + c];
        return files ? Math.min(4, heatOf(model.activityTotal[id] / files) + (files > 40 ? 1 : 0)) : 0;
    }

    function build(scene, transform) {
        var model = scene.model, layout = scene.layout, list = scene.list, k = transform.k;
        var left = (-transform.x - scene.width * MARGIN) / k, right = (-transform.x + scene.width * (1 + MARGIN)) / k;
        var top = (-transform.y - scene.height * MARGIN) / k, bottom = (-transform.y + scene.height * (1 + MARGIN)) / k;
        list.nodes.count = list.edges.count = list.curves.count = list.rings.count = list.labels.count = list.edits.count = 0;
        list.labels.text.length = 0;
        list.version++; list.buildScale = k; scene.builds++;
        var candidates = [[], [], [], []]; // labels by priority: active repositories and matches, repositories, folders, files
        var showFiles = FILE_R * k >= MIN_FILE_PX, active = {};
        scene.activeRepositories.forEach(function (r) { active[r] = true; });
        var matched = scene.matches.length ? new Set(scene.matches) : null;

        function visible(x, y, r) { return x + r >= left && x - r <= right && y + r >= top && y - r <= bottom; }

        function files(id) {
            var children = layout.files[id];
            if (!children.length || !visible(layout.x[id], layout.y[id], layout.fileR[id])) return;
            var change = dominant(model, id);
            if (!showFiles) {
                if (change !== 0) addNode(list, -2 - id, layout.x[id], layout.y[id], Math.max(layout.fileR[id] * 0.8, 2 / k), TYPE.aggregate * CHANGES + change, aggregateHeat(model, id), 0.8);
                if (change !== 0) { stepBack(scene, list.nodes, id); if (scene.holdsUncommitted[id]) addEdit(scene, id, 0); }
                return;
            }
            for (var i = 0; i < children.length; i++) {
                var file = children[i], net = model.net[file];
                if (net === 0 && model.count[file] === 0) continue;
                var x = layout.x[file], y = layout.y[file];
                if (!visible(x, y, FILE_R * 2)) continue;
                if (k >= FILE_EDGE_SCALE) addEdge(list, file, id, file, layout.x[id], layout.y[id], x, y, 1, 0.5), stepBack(scene, list.edges, file);
                addNode(list, file, x, y, FILE_R, TYPE.file * CHANGES + net, heatOf(model.count[file]), net === 3 || net === 5 ? 0.6 : 1);
                stepBack(scene, list.nodes, file);
                if ((net === 1 || net === 2) && file % 24 === 5) list.nodes.sign[list.nodes.count - 1] = 1 + (file / 24 | 0) % 3;
                if (isUncommitted(file)) {
                    if (net === 1 && !scene.commit) list.nodes.isNew[list.nodes.count - 1] = 1;
                    addEdit(scene, file, net === 1 ? 1 : 2);
                }
                if (k >= FILE_LABEL_SCALE) candidates[matched && matched.has(file) ? 0 : 3].push(file);
            }
        }

        function folder(id) {
            if (!visible(layout.discX[id], layout.discY[id], layout.discR[id])) return;
            var parent = model.parent[id], change = dominant(model, id);
            if (layout.discR[id] * k < MIN_SUBTREE_PX) {
                addNode(list, id, layout.discX[id], layout.discY[id], Math.max(layout.discR[id] * 0.7, 1.6 / k), TYPE.aggregate * CHANGES + change, aggregateHeat(model, id), change ? 0.8 : 0.35);
                stepBack(scene, list.nodes, id);
                if (scene.holdsUncommitted[id]) addEdit(scene, id, 0);
                addEdge(list, id, parent, id, layout.x[parent], layout.y[parent], layout.discX[id], layout.discY[id], 0, 0.5);
                stepBack(scene, list.edges, id);
                return;
            }
            var px = layout.x[parent], py = layout.y[parent], x = layout.x[id], y = layout.y[id];
            if (visible((px + x) / 2, (py + y) / 2, Math.max(Math.abs(px - x), Math.abs(py - y)) / 2)) {
                addEdge(list, id, parent, id, px, py, x, y, 0, change ? 0.9 : 0.4);
                stepBack(scene, list.edges, id);
            }
            files(id);
            for (var i = 0; i < layout.folders[id].length; i++) folder(layout.folders[id][i]);
            if (!visible(x, y, FILE_R * 2)) return;
            addNode(list, id, x, y, Math.max(FOLDER_R, 1.6 / k), TYPE.folder * CHANGES + change, 0, change ? 1 : 0.5);
            stepBack(scene, list.nodes, id);
            if (layout.discR[id] * k > 46) candidates[2].push(id);
        }

        var r;
        for (r = 0; r < model.repoCount; r++) {
            if (!visible(layout.discX[r], layout.discY[r], layout.discR[r])) continue;
            addNode(list, -2 - model.capacity - r, layout.discX[r], layout.discY[r], layout.discR[r] + 8, TYPE.cluster * CHANGES + (active[r] ? 1 : 0), 0, 1);
            stepBack(scene, list.nodes, r);
        }
        list.nodes.under = list.nodes.count;
        for (r = 0; r < model.repoCount; r++) {
            if (!visible(layout.discX[r], layout.discY[r], layout.discR[r])) continue;
            files(r);
            for (var i = 0; i < layout.folders[r].length; i++) folder(layout.folders[r][i]);
            if (!visible(layout.x[r], layout.y[r], REPOSITORY_R)) continue;
            addNode(list, r, layout.x[r], layout.y[r], Math.max(REPOSITORY_R, 3.5 / k), TYPE.repository * CHANGES + dominant(model, r), 0, 1);
            stepBack(scene, list.nodes, r);
            candidates[active[r] ? 0 : 1].push(r);
        }
        dependencies(scene, active, { left: left, right: right, top: top, bottom: bottom });
        rings(scene, showFiles, visible);
        labels(scene, candidates, active, transform);
        scene.built = { left: left, right: right, top: top, bottom: bottom, k: k };
        scene.dirty = false;
    }

    function dependencies(scene, active, b) {
        var layout = scene.layout, c = scene.list.curves, repositories = scene.model.manifest.repositories;
        repositories.forEach(function (repository, from) {
            repository.dependsOn.forEach(function (targetId) {
                var to = targetId - 1;
                if (!scene.showAllDependencies && !active[from] && !active[to]) return;
                var x1 = layout.x[from], y1 = layout.y[from], x2 = layout.x[to], y2 = layout.y[to];
                var cx = (x1 + x2) / 2 - (y2 - y1) * 0.18, cy = (y1 + y2) / 2 + (x2 - x1) * 0.18;
                if (Math.max(x1, x2, cx) < b.left || Math.min(x1, x2, cx) > b.right || Math.max(y1, y2, cy) < b.top || Math.min(y1, y2, cy) > b.bottom) return;
                c.reserve();
                var i = c.count++;
                c.id[i] = from * repositories.length + to; c.from[i] = from; c.to[i] = to; c.x1[i] = x1; c.y1[i] = y1; c.x2[i] = x2; c.y2[i] = y2;
                c.cx[i] = cx; c.cy[i] = cy;
                c.style[i] = 2; c.alpha[i] = active[from] || active[to] ? 0.75 : 0.3;
                c.level[i] = Math.min(levelIn(scene.commit, scene.model, from), levelIn(scene.commit, scene.model, to));
                c.was[i] = Math.min(levelIn(scene.before, scene.model, from), levelIn(scene.before, scene.model, to));
            });
        });
    }

    function rings(scene, showFiles, visible) {
        var list = scene.list.rings, k = scene.list.buildScale, model = scene.model, layout = scene.layout, seen = {};
        scene.matches.forEach(function (id) {
            var node = id;
            if (model.isFile[node] && !showFiles) node = model.parent[node];
            while (node >= model.repoCount && !model.isFile[node] && layout.discR[model.parent[node]] * k < MIN_SUBTREE_PX) node = model.parent[node];
            if (seen[node] || !visible(layout.x[node], layout.y[node], 12)) return;
            seen[node] = true;
            list.reserve();
            var i = list.count++;
            list.id[i] = node; list.x[i] = layout.x[node]; list.y[i] = layout.y[node]; list.r[i] = Math.max(FILE_R * 2, 6 / k); list.style[i] = 0; list.alpha[i] = 1;
        });
    }

    function labels(scene, candidates, active, transform) {
        var list = scene.list.labels, model = scene.model, layout = scene.layout, k = transform.k, cells = new Set();
        for (var priority = 0; priority < 4; priority++) {
            var ids = candidates[priority];
            if (priority < 3) ids.sort(function (a, b) { return layout.discR[b] - layout.discR[a] || a - b; });
            for (var i = 0; i < ids.length && list.count < MAX_LABELS; i++) {
                var id = ids[i], repository = id < model.repoCount;
                var text = model.name[id];
                if (text.length > 30) text = text.slice(0, 27) + '...';
                var r = (repository ? REPOSITORY_R : model.isFile[id] ? FILE_R : FOLDER_R) * k;
                var offset = Math.max(r, 3) + 5;
                var x = layout.x[id] * k + transform.x, y = layout.y[id] * k + transform.y + offset;
                var half = text.length * 3.6 + 6;
                var c0 = Math.floor((x - half) / 24), c1 = Math.floor((x + half) / 24), row0 = Math.floor(y / 18), row1 = Math.floor((y + 17) / 18), free = true, row, col;
                for (row = row0; free && row <= row1; row++) for (col = c0; col <= c1; col++) if (cells.has(row * 4096 + col)) { free = false; break; }
                if (!free) continue;
                for (row = row0; row <= row1; row++) for (col = c0; col <= c1; col++) cells.add(row * 4096 + col);
                var n = list.count++;
                list.id[n] = id; list.x[n] = layout.x[id]; list.y[n] = layout.y[id]; list.offset[n] = offset; list.style[n] = repository ? (active[id] ? 2 : 0) : 1; list.text.push(text);
                stepBack(scene, list, id);
            }
        }
    }

    function needsBuild(scene, transform) {
        var b = scene.built;
        if (scene.dirty || !b) return true;
        var ratio = transform.k / b.k;
        if (ratio > SCALE_RATIO || ratio < 1 / SCALE_RATIO) return true;
        return -transform.x / transform.k < b.left || -transform.y / transform.k < b.top ||
            (scene.width - transform.x) / transform.k > b.right || (scene.height - transform.y) / transform.k > b.bottom;
    }

    function pulse(scene, step, now) {
        scene.before = scene.commit; scene.commit = { repo: step.repo, nodes: new Set(step.nodes), at: now }; scene.dirty = true;
        var model = scene.model, layout = scene.layout, single = step.nodes.length <= MOST_AT_ONCE, seen = {}, added = 0;
        for (var i = 0; i < step.nodes.length && added < MOST_AT_ONCE; i++) {
            var node = single ? step.nodes[i] : model.parent[step.nodes[i]];
            if (seen[node]) continue;
            seen[node] = true; added++;
            scene.live.push({ x: layout.x[node], y: layout.y[node], r: single ? FILE_R : layout.fileR[node], style: step.nets[i], start: now });
        }
        if (scene.live.length > MAX_PULSES) scene.live.splice(0, scene.live.length - MAX_PULSES);
    }

    function addPulse(p, x, y, r, style, alpha, width) {
        p.reserve();
        var i = p.count++;
        p.x[i] = x; p.y[i] = y; p.r[i] = r; p.style[i] = style; p.alpha[i] = alpha; p.width[i] = width;
    }

    /** Uncommitted files were saved again: a calm ring at the light dot of the first ones of the view. */
    function touch(scene, now) {
        var e = scene.list.edits;
        for (var i = 0; i < e.count && i < MOST_AT_ONCE; i++) scene.live.push({ x: e.x[i], y: e.y[i], r: e.r[i], style: SAVED, start: now });
    }

    /** The list for this frame. Rebuilds only when the view or the state needs it. Time is an argument. */
    function update(scene, transform, now) {
        if (!scene.activeRepositories.length && scene.commit) { scene.commit = scene.before = null; scene.dirty = true; } // no commit is shown any more
        var rebuilt = needsBuild(scene, transform);
        if (rebuilt) build(scene, transform);
        var p = scene.list.pulses, k = transform.k;
        var since = scene.commit ? now - scene.commit.at : FADE_MS;
        scene.list.fade = since < 0 ? 1 : Math.min(1, since / FADE_MS);
        p.count = 0;
        scene.live = scene.live.filter(function (item) { return now - item.start < (item.style === SAVED ? SAVED_MS : PULSE_MS + SECOND_MS); });
        scene.live.forEach(function (item) {
            var t, r = item.r * k; // on the screen, with the sizes and the times of the App
            if (item.style === SAVED) {
                var dot = Math.min(5, Math.max(1.5, 0.42 * r)), away = (r * Math.SQRT1_2 + 0.25 * dot) / k;
                t = Math.max(0, (now - item.start) / SAVED_MS);
                addPulse(p, item.x + away, item.y - away, (dot + 1 + 7 * t * (2 - t)) / k, SAVED, 0.7 * (1 - t * t), 1.5);
                return;
            }
            r = Math.max(3, r);
            for (var n = 0; n < 2; n++) {
                t = (now - item.start - n * SECOND_MS) / PULSE_MS;
                if (t >= 1 || n === 1 && t < 0) continue;
                t = Math.max(0, t);
                addPulse(p, item.x, item.y, (r + Math.max(22, r * 2) * t * (2 - t)) / k, item.style, (n === 0 ? 0.95 : 0.65) * (1 - t * t), n === 0 ? 4 - 3 * t : 3 - 2 * t);
            }
        });
        return rebuilt;
    }

    activity.scene = {
        create: createScene, update: update, pulse: pulse, touch: touch, SAVED: SAVED, TYPE: TYPE, CHANGES: CHANGES,
        // Read by the renderer of the App; ActivityBenchmarkSceneTests holds them equal to those of activity-scene.js.
        EDIT_KINDS: ['', 'A', 'M', 'D', 'R', 'C', 'T', '!'], BESIDE_PX: 5, DOT: { share: 0.42, nearShare: 0.45, out: 0.25, near: 14, least: 1.5, most: 5 }
    };
})();
