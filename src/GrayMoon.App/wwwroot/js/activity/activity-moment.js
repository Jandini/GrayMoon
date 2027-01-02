// Branch Activity: the places at a moment of the history. Pure, and a layer between the layout and the scene.
//
// The layout has the places for the whole branch. At an earlier moment a folder and a repository get the size that the files need which the branch touched up to there,
// and the repositories are nearer to each other as far as these sizes let them. Two rules keep the picture calm:
// - Within its repository everything stays where the layout has it. A circle gets smaller around what is there, and nothing goes to another place for that.
// - Between the repositories there is one scale for the whole map, the smallest one at which no two circles are nearer to each other than the two nearest ones of the
//   layout. So nobody changes sides, and while the circles grow, each only goes outwards.
// Both follow from the moment alone and not from the way there: the same moment gives the same places. With every file of the layout they are those of the layout.
//
// A repository that a person dragged stays where it is, and the others keep away from it. With one of them it is the middle of the scale.
//
// `fit` returns an object with the fields of a layout that the scene and the camera read. When something is at another place it is another object, and the one before it stays as it is
// until the next time: the movement begins there. A folder without a touched file has no size there, and such a file has the `part` 0. The layout itself is never changed here, except
// by `drag` and `drop`: those are the hand of a person.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const NEAR = 1e-6, MOST_ROUNDS = 200;

    function create(layout) { return { layout: layout, revision: -1, count: 0, bubbles: [], repositories: [], middle: { x: 0, y: 0 }, pairs: [], pinnedPairs: [], gap: 0, scale: 1, number: 0, places: null, spare: null, part: null }; }

    /** What does not depend on the moment. */
    function read(m) {
        const layout = m.layout, rules = activity.layout;
        m.revision = layout.revision;
        // By the number of the bubble: how large it is without a file, how far its outermost file is, and how many it has.
        m.bubbles = [];
        m.repositories = layout.repositories.map(function (area) {
            area.bubbles.forEach(function (n) {
                const b = layout.bubbles[n], own = { r: 0, reach: 0, least: Math.min(b.r, rules.emptyRadiusOf(b)), far: 0, files: 0 };
                for (let slot = 0; slot < b.files.length; slot++) if (b.files[slot] >= 0) { own.files++; own.far = rules.slotDistance(b, slot); }
                m.bubbles[n] = own;
            });
            return { key: null, commits: 0, also: [], version: 0, isWhole: false, circle: { x: area.cx, y: area.cy, r: area.r }, x: area.x + area.cx, y: area.y + area.cy, isPinned: layout.pins.has(area.id + '/') };
        });
        measureMap(m);
        m.part = new Float32Array(layout.x.length);
        m.spare = null;
    }

    function createPlaces(layout) {
        return Object.assign({}, layout, {
            revision: 0, x: new Float64Array(layout.x.length), y: new Float64Array(layout.y.length), part: new Float32Array(layout.x.length),
            repositories: layout.repositories.map(function (a) { return Object.assign({}, a, { version: -1 }); }), bubbles: layout.bubbles.map(function (b) { return Object.assign({}, b); })
        });
    }

    /** The middle of the scale, and how near to each other two circles of the layout are at the nearest. Two that a person laid over each other do not count. */
    function measureMap(m) {
        const all = m.repositories, areas = m.layout.repositories, fixed = all.filter(function (a) { return a.isPinned; }), heavy = { x: 0, y: 0, weight: 0 };
        all.forEach(function (a, r) {
            const weight = fixed.length === 0 ? areas[r].r * areas[r].r : a.isPinned ? 1 : 0;
            a.fullX = middleX(areas[r]);
            a.fullY = middleY(areas[r]);
            heavy.x += a.fullX * weight;
            heavy.y += a.fullY * weight;
            heavy.weight += weight;
        });
        m.middle = heavy.weight > 0 ? { x: heavy.x / heavy.weight, y: heavy.y / heavy.weight } : { x: 0, y: 0 };
        m.gap = Infinity;
        m.pairs = [];
        m.pinnedPairs = [];
        for (let i = 0; i < all.length; i++) for (let j = i + 1; j < all.length; j++) {
            if (all[i].isPinned && all[j].isPinned) continue;
            const distance = Math.hypot(all[i].fullX - all[j].fullX, all[i].fullY - all[j].fullY);
            m.gap = Math.min(m.gap, Math.max(0, distance - areas[i].r - areas[j].r));
            (all[i].isPinned || all[j].isPinned ? m.pinnedPairs : m.pairs).push({ a: all[i], b: all[j], distance: distance });
        }
    }

    function middleX(area) { return area.x + area.cx; }
    function middleY(area) { return area.y + area.cy; }

    /**
     * The places for the moment that the model is at. `also`: nodes that are drawn though nothing touched them yet, as what is selected. Only the repositories are measured again that have
     * other files than the last time.
     */
    function fit(m, also) {
        const layout = m.layout, model = layout.model, more = new Map();
        let isOther = m.revision !== layout.revision;
        if (isOther) read(m);
        (also || []).forEach(function (node) { const r = model.repoOf[node]; if (node < model.repoCount) return; if (more.has(r)) more.get(r).push(node); else more.set(r, [node]); });
        m.repositories.forEach(function (a, r) {
            const own = more.get(r) || [], key = model.vector[r] + ' ' + own.join(' ');
            if (a.key === key) return;
            a.key = key;
            isOther = true;
            a.commits = model.vector[r];
            a.also = own;
            measure(m, r);
        });
        if (isOther) settle(m);
        return m.places;
    }

    /** The sizes in a repository after so many of its commits: of its bubbles, and the circle around them. */
    function measure(m, r) {
        const layout = m.layout, model = layout.model, area = layout.repositories[r], a = m.repositories[r], commits = a.commits, also = a.also, shown = new Set([layout.hub[r]]), drawn = new Set(also);
        let isWhole = true;
        /** The ways to a folder are there too. */
        function showAbove(folder) { for (let id = folder; id >= 0; id = model.parent[id]) if (layout.hub[id] >= 0) shown.add(layout.hub[id]); }
        also.forEach(function (node) { const at = activity.layout.placeOf(layout, node); if (at) shown.add(at.bubble); showAbove(node); });
        area.bubbles.forEach(function (n) {
            const b = layout.bubbles[n], own = m.bubbles[n];
            let count = 0, far = 0;
            own.reach = 0;
            for (let slot = 0; slot < b.files.length; slot++) {
                const node = b.files[slot], isThere = node >= 0 && (layout.commitOf[node] > 0 && layout.commitOf[node] <= commits || drawn.has(node));
                if (!(node >= 0)) continue;
                m.part[node] = isThere ? 1 : 0;
                if (!isThere) continue;
                count++;
                far = activity.layout.slotDistance(b, slot);
                if (b.reach > b.r) own.reach = Math.max(own.reach, Math.hypot(layout.x[node] - b.x, layout.y[node] - b.y) + activity.layout.FILE_R); // one that a person moved can be far out
            }
            if (count > 0) { shown.add(n); showAbove(b.folder); }
            if (count < own.files) isWhole = false;
            // The room around the outermost file stays what it is.
            own.r = count === own.files ? b.r : Math.max(own.least, b.r - own.far + far);
        });
        area.bubbles.forEach(function (n) {
            const own = m.bubbles[n];
            if (!shown.has(n)) { own.r = 0; isWhole = false; }
            own.reach = own.r > 0 ? Math.max(own.r, own.reach) : 0;
        });
        a.version++;
        a.isWhole = isWhole;
        a.circle = { x: area.cx, y: area.cy, r: area.r };
        if (isWhole) return;
        const least = enclose(area.bubbles.filter(function (n) { return shown.has(n); }).map(function (n) { return { x: layout.bubbles[n].rx, y: layout.bubbles[n].ry, r: m.bubbles[n].r }; })), size = Math.max(activity.layout.EMPTY_R, least.r + activity.layout.RIM);
        if (size < area.r) a.circle = { x: least.x, y: least.y, r: size };
    }

    /** Where the circles are, with everything in them, in the object that is not in use. */
    function settle(m) {
        const places = m.spare || createPlaces(m.layout);
        m.spare = m.places && m.places.bubbleOf === m.layout.bubbleOf && m.places.filled === m.layout.filled ? m.places : null;
        m.places = places;
        m.scale = scaleOf(m);
        m.repositories.forEach(function (a, r) {
            const isFull = a.isPinned || m.scale === 1;
            a.x = isFull ? a.fullX : m.middle.x + (a.fullX - m.middle.x) * m.scale;
            a.y = isFull ? a.fullY : m.middle.y + (a.fullY - m.middle.y) * m.scale;
            put(m, r);
        });
        renew(m);
    }

    /** No layout has such a number, and no two places have the same one. */
    function renew(m) { m.places.revision = ++m.number + 0.5; }

    /** The smallest scale from which on no pair is too near. It is 1 at the most: there the layout has room for all. */
    function scaleOf(m) {
        if (m.repositories.length < 2 || m.repositories.every(function (a) { return a.isWhole; })) return 1;
        let scale = 0;
        m.pairs.forEach(function (p) { const least = (p.a.circle.r + p.b.circle.r + m.gap) / p.distance; if (least > scale) scale = least; });
        m.pinnedPairs.forEach(function (p) {
            const a = p.a, b = p.b, least = a.circle.r + b.circle.r + m.gap;
            // One that stays, and one on the straight way from the middle of the scale to its place: where it comes out of the other's reach for the last time.
            const still = a.isPinned ? a : b, goes = a.isPinned ? b : a, x = m.middle.x - still.fullX, y = m.middle.y - still.fullY, dx = goes.fullX - m.middle.x, dy = goes.fullY - m.middle.y;
            const way = dx * dx + dy * dy, along = x * dx + y * dy, under = along * along - way * (x * x + y * y - least * least);
            if (way > 0 && under > 0) scale = Math.max(scale, (Math.sqrt(under) - along) / way);
        });
        return scale > 0 ? Math.min(1, scale) : 1;
    }

    /** From the middle of a repository to the place of everything in it. */
    function put(m, r) {
        const layout = m.layout, area = layout.repositories[r], a = m.repositories[r], places = m.places, is = places.repositories[r], c = a.circle;
        if (is.version === a.version && is.middleX === a.x && is.middleY === a.y) return;
        Object.assign(is, { version: a.version, middleX: a.x, middleY: a.y, x: a.x - c.x, y: a.y - c.y, cx: c.x, cy: c.y, r: c.r, reach: c.r });
        const dx = is.x - area.x, dy = is.y - area.y;
        area.bubbles.forEach(function (n) {
            const b = layout.bubbles[n], to = places.bubbles[n];
            to.x = b.x + dx;
            to.y = b.y + dy;
            to.r = m.bubbles[n].r;
            to.reach = m.bubbles[n].reach;
            if (to.r > 0) is.reach = Math.max(is.reach, Math.hypot(to.x - a.x, to.y - a.y) + to.reach);
            for (let slot = 0; slot < b.files.length; slot++) {
                const node = b.files[slot];
                if (!(node >= 0)) continue;
                places.x[node] = layout.x[node] + dx;
                places.y[node] = layout.y[node] + dy;
                places.part[node] = m.part[node];
            }
        });
    }

    // The hand of a person. While something is dragged nothing else moves, and `fit` is not called.

    /** A node is at another point of the map: { x, y } as the places have it, which for a repository is its origin. Returns the pin that was too much, as `move` of the layout does. */
    function drag(m, node, x, y) {
        const layout = m.layout, r = layout.model.repoOf[node], a = m.repositories[r];
        let dropped = null;
        if (node < layout.model.repoCount) { a.x = x + a.circle.x; a.y = y + a.circle.y; } else {
            const is = m.places.repositories[r], area = layout.repositories[r];
            dropped = activity.layout.move(layout, node, x - is.x + area.x, y - is.y + area.y);
            m.revision = layout.revision; // nothing else changes with it
            // The circle can have another size around it then, and what stays in it is not moved for that.
            measure(m, r);
            a.x = is.x + a.circle.x;
            a.y = is.y + a.circle.y;
        }
        put(m, r);
        renew(m);
        return dropped;
    }

    /** The hand let go without meaning it: everything is measured again the next time. */
    function forget(m) { m.revision = -1; }

    /**
     * A repository was let go: the layout gets the place. Where nothing else is pinned it is the one that has the others around it as they are drawn now, so the picture is the same
     * afterwards but for a shift. Else the pinned ones stand still, and it is where the hand left it. Returns the pin that was too much.
     */
    function drop(m, node) {
        const layout = m.layout, area = layout.repositories[node], a = m.repositories[node], isAlone = m.repositories.every(function (o) { return o === a || !o.isPinned; }), scale = isAlone ? m.scale : 1;
        const from = isAlone ? m.middle : { x: a.x, y: a.y };
        return activity.layout.move(layout, node, from.x + (a.x - from.x) / scale - area.cx, from.y + (a.y - from.y) / scale - area.cy);
    }

    // The smallest circle around circles.

    /** The one that is farthest out comes to those that the circle touches, until none is outside. At most three decide it. */
    function enclose(all) {
        let circle = all[0], own = [all[0]];
        function reach(c, p) { return Math.hypot(p.x - c.x, p.y - c.y) + p.r; }
        for (let round = 0; round < MOST_ROUNDS; round++) {
            const out = all.reduce(function (best, p) { return reach(circle, p) > reach(circle, best) ? p : best; }, all[0]);
            if (reach(circle, out) <= circle.r + NEAR) break;
            const next = around(own.concat(out));
            if (!next) break;
            own = own.concat(out).filter(function (p) { return reach(next, p) > next.r - NEAR; });
            circle = next;
        }
        return { x: circle.x, y: circle.y, r: all.reduce(function (most, p) { return Math.max(most, reach(circle, p)); }, 0) };
    }

    /** The same for a few, from every one, two and three of them. */
    function around(few) {
        let best = null;
        function offer(c) { if (c && (!best || c.r < best.r) && few.every(function (p) { return Math.hypot(p.x - c.x, p.y - c.y) + p.r <= c.r + NEAR; })) best = c; }
        few.forEach(function (a, i) {
            offer(a);
            few.slice(i + 1).forEach(function (b, j) {
                offer(aroundTwo(a, b));
                few.slice(i + j + 2).forEach(function (c) { offer(aroundThree(a, b, c)); });
            });
        });
        return best;
    }

    function aroundTwo(a, b) {
        const d = Math.hypot(b.x - a.x, b.y - a.y), r = (d + a.r + b.r) / 2;
        return d > 0 ? { x: a.x + (b.x - a.x) * (r - a.r) / d, y: a.y + (b.y - a.y) * (r - a.r) / d, r: r } : null; // at one point the larger one is the circle
    }

    /** The circle that touches all three from outside. Its middle is a line in its radius, and its distance from the first one gives the radius. */
    function aroundThree(a, b, c) {
        const bx = b.x - a.x, by = b.y - a.y, cx = c.x - a.x, cy = c.y - a.y, d = bx * cy - cx * by;
        if (Math.abs(d) < 1e-9) return null;
        const kb = (bx * bx + by * by + a.r * a.r - b.r * b.r) / 2, kc = (cx * cx + cy * cy + a.r * a.r - c.r * c.r) / 2, eb = b.r - a.r, ec = c.r - a.r;
        const x0 = (kb * cy - kc * by) / d, x1 = (eb * cy - ec * by) / d, y0 = (kc * bx - kb * cx) / d, y1 = (ec * bx - eb * cx) / d;
        const two = x1 * x1 + y1 * y1 - 1, one = x0 * x1 + y0 * y1 + a.r, none = x0 * x0 + y0 * y0 - a.r * a.r, under = one * one - two * none;
        if (under < 0) return null;
        const least = Math.max(a.r, b.r, c.r), radii = (Math.abs(two) < 1e-12 ? [-none / (2 * one)] : [(-one - Math.sqrt(under)) / two, (-one + Math.sqrt(under)) / two]).filter(function (r) { return r >= least; }), r = Math.min.apply(null, radii);
        return radii.length > 0 ? { x: a.x + x0 + x1 * r, y: a.y + y0 + y1 * r, r: r } : null;
    }

    activity.moment = { create: create, fit: fit, drag: drag, drop: drop, forget: forget, enclose: enclose };
})();
