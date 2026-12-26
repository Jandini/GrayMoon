// Stand-in for activity-layout.js: deterministic radial placement. Shared by all candidates.
// A folder is a point with its files in a sunflower around it and its sub folders packed around that; a subtree has one enclosing disc.
(function () {
    'use strict';
    var activity = window.grayMoonActivity = window.grayMoonActivity || {};
    var GOLDEN = Math.PI * (3 - Math.sqrt(5));
    var FILE_STEP = 5.5, FIRST_FILE = 2.5, GAP = 9;

    function fileRadius(index) { return FILE_STEP * Math.sqrt(index + FIRST_FILE); }

    function createLayout(model) {
        var capacity = model.capacity, n = model.nodeCount, i, id;
        var layout = {
            x: new Float32Array(capacity), y: new Float32Array(capacity),
            discX: new Float32Array(capacity), discY: new Float32Array(capacity), discR: new Float32Array(capacity),
            fileR: new Float32Array(capacity), folders: new Array(capacity), files: new Array(capacity), bounds: null
        };
        for (id = 0; id < n; id++) if (!model.isFile[id]) { layout.folders[id] = []; layout.files[id] = []; }
        for (id = model.repoCount; id < n; id++) (model.isFile[id] ? layout.files : layout.folders)[model.parent[id]].push(id);

        // Bottom up: the disc of each subtree in its own frame, where the parent is at the left.
        var ox = new Float32Array(n), oy = new Float32Array(n), angle = new Float32Array(n), distance = new Float32Array(n);
        for (id = n - 1; id >= 0; id--) if (!model.isFile[id]) placeSubtree(layout, id, ox, oy, angle, distance);

        placeRepositories(model, layout);
        var rotation = new Float32Array(n);
        for (id = 0; id < n; id++) {
            if (model.isFile[id]) continue;
            var turn = id < model.repoCount ? id * GOLDEN : rotation[id];
            var cos = Math.cos(turn), sin = Math.sin(turn);
            layout.x[id] = layout.discX[id] - (ox[id] * cos - oy[id] * sin);
            layout.y[id] = layout.discY[id] - (ox[id] * sin + oy[id] * cos);
            for (i = 0; i < layout.files[id].length; i++) placeFile(layout, id, layout.files[id][i], i);
            for (i = 0; i < layout.folders[id].length; i++) {
                var child = layout.folders[id][i];
                rotation[child] = turn + angle[child];
                layout.discX[child] = layout.x[id] + Math.cos(rotation[child]) * distance[child];
                layout.discY[child] = layout.y[id] + Math.sin(rotation[child]) * distance[child];
            }
        }
        layout.bounds = boundsOf(layout, range(model.repoCount));
        return layout;
    }

    function placeFile(layout, folder, id, index) {
        var r = fileRadius(index), a = index * GOLDEN + folder;
        layout.x[id] = layout.x[folder] + Math.cos(a) * r;
        layout.y[id] = layout.y[folder] + Math.sin(a) * r;
    }

    function placeSubtree(layout, id, ox, oy, angle, distance) {
        var children = layout.folders[id];
        var own = fileRadius(layout.files[id].length * 1.15 + 1) + 5; // 15 percent slack for files that arrive later
        layout.fileR[id] = own;
        var order = children.slice().sort(function (a, b) { return layout.discR[b] - layout.discR[a] || a - b; });
        var places = pack(order.map(function (child) { return layout.discR[child] + GAP / 2; }), [{ x: 0, y: 0, r: own + GAP / 2 }]);
        var xs = [0], ys = [0], rs = [own];
        order.forEach(function (child, i) {
            angle[child] = Math.atan2(places[i].y, places[i].x);
            distance[child] = Math.hypot(places[i].x, places[i].y);
            xs.push(places[i].x); ys.push(places[i].y); rs.push(layout.discR[child]);
        });
        var disc = enclose(xs, ys, rs);
        ox[id] = disc.x; oy[id] = disc.y; layout.discR[id] = disc.r;
    }

    function enclose(xs, ys, rs) {
        if (xs.length === 1) return { x: 0, y: 0, r: rs[0] };
        var x = 0, y = 0, best = null;
        for (var pass = 0; pass < 40; pass++) {
            var far = 0, farIndex = 0;
            for (var i = 0; i < xs.length; i++) {
                var d = Math.hypot(xs[i] - x, ys[i] - y) + rs[i];
                if (d > far) { far = d; farIndex = i; }
            }
            if (!best || far < best.r) best = { x: x, y: y, r: far };
            x += (xs[farIndex] - x) / (pass + 2); y += (ys[farIndex] - y) / (pass + 2);
        }
        return best;
    }

    function placeRepositories(model, layout) {
        var order = range(model.repoCount).sort(function (a, b) { return layout.discR[b] - layout.discR[a] || a - b; });
        pack(order.map(function (id) { return layout.discR[id] + 26; }), []).forEach(function (place, i) { layout.discX[order[i]] = place.x; layout.discY[order[i]] = place.y; });
    }

    /** Puts discs, largest first, on the first free place on rings around the middle. A taken place is skipped in one jump to where that disc ends on the ring. */
    function pack(sizes, taken) {
        var placed = taken.slice(), reached = 0;
        return sizes.map(function (r, index) {
            for (var ring = reached * 0.8; ; ring += Math.max(3, r * 0.1, ring * 0.01)) {
                var start = index * 2.4, turn = start, end = start + 2 * Math.PI, last = 0;
                do {
                    var x = Math.cos(turn) * ring, y = Math.sin(turn) * ring;
                    var hit = placed.length && overlaps(placed[last], x, y, r) ? last : -1;
                    for (var i = 0; hit < 0 && i < placed.length; i++) if (overlaps(placed[i], x, y, r)) hit = i;
                    if (hit < 0) { var place = { x: x, y: y, r: r }; placed.push(place); reached = ring; return place; }
                    last = hit;
                    var disc = placed[hit], far = Math.hypot(disc.x, disc.y), sum = disc.r + r;
                    if (ring < 1 || far + ring <= sum || far < 1) break; // the disc covers the whole ring
                    var half = Math.acos(Math.max(-1, Math.min(1, (ring * ring + far * far - sum * sum) / (2 * ring * far))));
                    var ahead = Math.atan2(disc.y, disc.x) + half - turn;
                    turn += (ahead - Math.floor(ahead / (2 * Math.PI)) * 2 * Math.PI) + 0.0005;
                } while (turn < end);
            }
        });
    }

    function overlaps(disc, x, y, r) { var dx = disc.x - x, dy = disc.y - y, d = disc.r + r; return dx * dx + dy * dy < d * d; }
    function range(n) { var a = []; for (var i = 0; i < n; i++) a.push(i); return a; }

    function boundsOf(layout, ids) {
        var b = { left: Infinity, top: Infinity, right: -Infinity, bottom: -Infinity };
        ids.forEach(function (id) {
            var disc = layout.discR[id] > 0, x = disc ? layout.discX[id] : layout.x[id], y = disc ? layout.discY[id] : layout.y[id], r = disc ? layout.discR[id] : 12;
            b.left = Math.min(b.left, x - r); b.right = Math.max(b.right, x + r); b.top = Math.min(b.top, y - r); b.bottom = Math.max(b.bottom, y + r);
        });
        return b;
    }

    /** New files take the next free place in their folder; nothing else moves. */
    function insertFiles(model, layout, ids) {
        ids.forEach(function (id) {
            var folder = model.parent[id];
            placeFile(layout, folder, id, layout.files[folder].length);
            layout.files[folder].push(id);
            layout.fileR[folder] = Math.max(layout.fileR[folder], fileRadius(layout.files[folder].length) + 5);
        });
    }

    activity.layout = { create: createLayout, insertFiles: insertFiles, boundsOf: boundsOf };
})();
