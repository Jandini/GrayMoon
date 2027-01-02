// Branch Activity: what part of the map is in view. Pure: time is an argument (milliseconds), there is no timer and no DOM. It never changes the map.
//
// A view is the world point in the middle of the viewport and the zoom: { cx, cy, k }. A transform is what the scene and the renderer take:
// screen = world * k + (x, y). Bounds are { left, top, right, bottom } in world coordinates. Insets are the pixels at each side of the viewport that
// something covers (inspector, minimap); what the camera frames is always inside them, with room for labels. Bounds need four finite numbers in order;
// others are refused: the function returns false and changes nothing.
//
// The map comes with the first `setWorld`. What was asked for before it (target, overview, fit, focus, a stored view) is kept, and the last of these is shown
// at once then; a hand cannot move what is not there. So the order of the first calls loses nothing.
//
// Follow and free: `target` and `overview` come from the playback and move the camera only while it follows. Whatever a person does (pan, zoom, fit,
// focus) ends following and nothing else, and only `look` does not; `follow` takes it up again at the last target. When following is switched off, a movement that it began comes to
// a stop, and one the person asked for goes on.
//
// The camera goes to where the change is, but it does not move for every target:
// - A target that is in view and large enough to be read changes nothing. Large enough: at most READABLE times smaller than when it is framed alone.
// - A target is framed together with the ones of the last JOIN_MS, one after the other, as long as it and the one that is added stay large enough. The next
//   change there is then in view already. One that was added before can end a little smaller than that.
// - A target at the place of the one before the last, with another place between them, is framed together with both, also when that makes it smaller: the camera
//   does not swing to and fro, at any speed of the playback. Two targets are at the same place when they meet and both are
//   large enough in one frame, so a whole repository and one file in it are two places. The second target in a row at a place is gone to again.
// - A target that it would not reach before the next one is shown less near, as near as the time allows, at the farthest so that the last one is in view as well.
//   Who gives the target says how long it is shown. The second target in a row at a place is gone to.
// How wide a target is, the playback decides: it gives several steps at once, and more of them at a higher speed.
// A movement is a function of the time it had, so the frame rate changes nothing down to four frames a second; a longer frame, after a hidden tab or a clock
// that was set, counts as a quarter of a second, and one that goes back as nothing. Position and speed go on without a jump when a new target or a new size
// comes on the way; a new size changes only the end of the way and not its pace in viewports, so many of them do not slow it down. To a far target it zooms out, pans
// and zooms in. It takes as long as the limits of speed ask for: PAN_LIMIT viewports and a factor of e^ZOOM_LIMIT for each second. So the scale needs 0.3 s to
// double or to halve: faster than that it looks like a cut. An interrupted movement can be faster for a moment, never more than half as much again (0.2 s),
// except that it keeps the speed it has when the viewport becomes smaller, and slows down from there.
// None takes longer than MOST_MS after its last turn, however small the viewport is or becomes. A way that would need more is faster than the limits.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const PAN_LIMIT = 2, ZOOM_LIMIT = 2.25, LEAST_MS = 450, MOST_MS = 6000, CARRY_MS = 300, MOST_AGAIN = 1.5, MAX_TICK = 250;
    const MOST_COVERED = 0.75; // of a side; insets that cover more are taken as if they shared this much, so that there is always a place to show things
    const FARTHEST = 1e9; // a world coordinate beyond this is a mistake
    const LABEL_X = 56, LABEL_Y = 36; // pixels around a framed target for the labels at its rim
    const MAX_K = 8, MAX_FRAME_K = 2.5, MAX_OVERVIEW_K = 1.5;
    const READABLE = 1.5; // MAX_FRAME_K divided by this is still a zoom at which the scene writes the names of files
    const JOIN_MS = 3500, RECENT = 8;
    const RETURN_MS = 12500; // two targets of the playback at its lowest speed, each with the longest time a step can have
    const CLOSE = 0.8; // the zoom at which a file is near enough, as a share of the one it is framed with
    const CONTEXT_R = 90; // world units around a file that count as its context

    function create(options) {
        const o = options || {};
        return {
            width: o.width > 0 && Number.isFinite(o.width) ? o.width : 1, height: o.height > 0 && Number.isFinite(o.height) ? o.height : 1, insets: insetsOf(o.insets),
            world: null, // the bounds of the map; null: there is none yet
            first: null, // what the map is shown with when it comes
            placed: false, // true when `view` is one that somebody chose, or that shows the map
            view: { cx: 0, cy: 0, k: 1 }, travel: null, following: true,
            wanted: null, // what the playback shows: bounds or 'overview'; null: it said nothing yet
            looked: null, // what the person looks at in place of it, until the playback shows something else: bounds, 'overview' or HERE
            recent: [], reducedMotion: !!o.reducedMotion
        };
    }

    function insetsOf(insets) {
        const i = insets || {};
        function side(v) { return Number.isFinite(v) && v > 0 ? v : 0; }
        return { left: side(i.left), top: side(i.top), right: side(i.right), bottom: side(i.bottom) };
    }

    function areBounds(b) {
        return !!b && [b.left, b.top, b.right, b.bottom].every(function (v) { return Number.isFinite(v) && Math.abs(v) <= FARTHEST; }) && b.left <= b.right && b.top <= b.bottom;
    }

    // Framing.

    /** The part of the viewport that nothing covers. */
    function safeArea(c) {
        const i = c.insets, x = Math.min(1, MOST_COVERED * c.width / Math.max(1e-6, i.left + i.right)), y = Math.min(1, MOST_COVERED * c.height / Math.max(1e-6, i.top + i.bottom));
        return { left: i.left * x, top: i.top * y, right: c.width - i.right * x, bottom: c.height - i.bottom * y };
    }

    function margins(safe) { return { x: Math.min(LABEL_X, (safe.right - safe.left) * 0.15), y: Math.min(LABEL_Y, (safe.bottom - safe.top) * 0.15) }; }

    function scaleFor(c, bounds) {
        const safe = safeArea(c), m = margins(safe);
        return Math.min((safe.right - safe.left - 2 * m.x) / Math.max(1e-6, bounds.right - bounds.left), (safe.bottom - safe.top - 2 * m.y) / Math.max(1e-6, bounds.bottom - bounds.top));
    }

    /** The zoom a person can reach: from half of what shows the whole map to eight times. */
    function limits(c) { return { min: c.world ? Math.min(1, scaleFor(c, c.world)) / 2 : 1e-6, max: MAX_K }; }
    function limited(c, k) { const l = limits(c); return Math.max(l.min, Math.min(l.max, k)); }

    function viewOf(c, bounds, most) {
        const k = limited(c, Math.min(most, scaleFor(c, bounds))), safe = safeArea(c);
        return { cx: (bounds.left + bounds.right) / 2 - ((safe.left + safe.right - c.width) / 2) / k, cy: (bounds.top + bounds.bottom) / 2 - ((safe.top + safe.bottom - c.height) / 2) / k, k: k };
    }

    function frame(c, bounds) { return areBounds(bounds) ? viewOf(c, bounds, MAX_FRAME_K) : null; }

    // What a movement is for: { bounds, most }, most: the largest zoom. Bounds that are null are the whole map, also when it changes on the way.
    const WHOLE = { bounds: null, most: MAX_OVERVIEW_K };
    const HERE = 'here'; // where the camera is, see stay
    function near(bounds) { return { bounds: bounds, most: MAX_FRAME_K }; }
    function viewFor(c, aim) { return viewOf(c, aim.bounds || c.world, aim.most); }

    /**
     * A view at a zoom, with the middle of what nothing covers on the map: a hand cannot lose it. When that was outside before, because the map became smaller,
     * it stays where it is, but goes no farther away.
     */
    function onMap(c, view, before) {
        const safe = safeArea(c), x = (safe.left + safe.right - c.width) / 2, y = (safe.top + safe.bottom - c.height) / 2, w = c.world;
        function inside(least, most, was, v) { return Math.max(Math.min(least, was), Math.min(Math.max(most, was), v)); }
        const wasX = before ? before.cx + x / before.k : w.left, wasY = before ? before.cy + y / before.k : w.top;
        return { cx: inside(w.left, w.right, wasX, view.cx + x / view.k) - x / view.k, cy: inside(w.top, w.bottom, wasY, view.cy + y / view.k) - y / view.k, k: view.k };
    }

    /** Everything of the bounds is inside the insets, with half the room for labels. */
    function contains(c, view, bounds) {
        const safe = safeArea(c), m = margins(safe), x = c.width / 2 - view.cx * view.k, y = c.height / 2 - view.cy * view.k;
        return bounds.left * view.k + x >= safe.left + m.x / 2 && bounds.right * view.k + x <= safe.right - m.x / 2 &&
            bounds.top * view.k + y >= safe.top + m.y / 2 && bounds.bottom * view.k + y <= safe.bottom - m.y / 2;
    }

    /**
     * The camera has nothing to do for `target` (a file), whose frame is `bounds`: it is at rest, all of the target is where nothing covers it, and it is
     * at least nearly as large as `focus` and `look` show it. Those bring every target there, so after one of them this is always true.
     */
    function isClose(c, bounds, target) {
        if (!c.world || c.travel || !areBounds(bounds) || !areBounds(target)) return false;
        const safe = safeArea(c), t = transformOf(c), room = 1e-6 * c.width;
        return c.view.k >= CLOSE * viewFor(c, near(bounds)).k &&
            target.left * t.k + t.x >= safe.left - room && target.right * t.k + t.x <= safe.right + room && target.top * t.k + t.y >= safe.top - room && target.bottom * t.k + t.y <= safe.bottom + room;
    }

    function join(a, b) { return { left: Math.min(a.left, b.left), top: Math.min(a.top, b.top), right: Math.max(a.right, b.right), bottom: Math.max(a.bottom, b.bottom) }; }
    /** All of `b` is in `a`. */
    function isWithin(a, b) { return a.left <= b.left && a.top <= b.top && a.right >= b.right && a.bottom >= b.bottom; }
    /** Framed, these bounds are as far away as the whole map. */
    function isWholeMap(c, bounds) { return !!c.world && viewOf(c, bounds, MAX_FRAME_K).k <= Math.min(1, scaleFor(c, c.world)); }
    function meet(a, b) { return a.left <= b.right && b.left <= a.right && a.top <= b.bottom && b.top <= a.bottom; }

    /**
     * The bounds of some nodes with their context: a file with the bubble it lies in, or its surroundings in a large bubble. Null when no node has a place.
     */
    function boundsFor(layout, nodes) {
        const placed = nodes.filter(function (node) { return activity.layout.placeOf(layout, node) !== null; });
        if (placed.length === 0) return null;
        let bounds = activity.layout.boundsOf(layout, placed);
        placed.forEach(function (node) {
            if (node < layout.model.repoCount) return;
            const at = activity.layout.placeOf(layout, node), b = layout.bubbles[at.bubble];
            const c = b.r <= CONTEXT_R ? b : { x: at.x, y: at.y, r: CONTEXT_R };
            bounds = join(bounds, { left: c.x - c.r, top: c.y - c.r, right: c.x + c.r, bottom: c.y + c.r });
        });
        return bounds;
    }

    /** The same for files that are saved again and again: never so near that the folder fills more than two fifths of the view. */
    function boundsForSaves(layout, nodes) {
        return nodes.reduce(function (bounds, node) {
            const at = activity.layout.placeOf(layout, node), b = at && at.bubble >= 0 ? layout.bubbles[at.bubble] : null, r = b ? 2.5 * b.r : 0;
            return b ? join(bounds, { left: b.x - r, top: b.y - r, right: b.x + r, bottom: b.y + r }) : bounds;
        }, boundsFor(layout, nodes));
    }

    // Movement.

    function ease(t) { return t * t * (3 - 2 * t); }
    function easeSpeed(t) { return 6 * t * (1 - t); }

    function plan(c, from, speed, to, aim, now) {
        const safe = safeArea(c), dx = Math.abs(to.cx - from.cx), dy = Math.abs(to.cy - from.cy);
        // The zoom at which both ends are in view. When neither end is that wide, the way goes over it.
        const both = Math.max(limits(c).min, Math.min((safe.right - safe.left) / (1.3 * dx + 1e-6), (safe.bottom - safe.top) / (1.3 * dy + 1e-6)));
        const dip = Math.min(from.k, to.k) <= both ? 0 : Math.log(Math.sqrt(from.k * to.k) / both);
        const t = {
            from: from, to: to, aim: aim, follows: c.following, duration: 1, dip: dip, wait: 0.25 * Math.min(1, dip / 1.5), passed: 0, last: Number.isFinite(now) ? now : null,
            // What the camera is off this way and how much faster it is, since a time of the movement. It runs out in `carry` ms.
            off: { x: 0, y: 0, z: 0 }, speed: speed, since: 0, carry: CARRY_MS, side: Math.max(c.width, c.height), planned: 0
        };
        // Speeds are inversely proportional to the duration, so one look at the way gives it.
        let pan = 0, zoom = 0;
        for (let i = 1; i < 40; i++) {
            const at = along(t, i / 40);
            pan = Math.max(pan, Math.hypot(at.vx, at.vy) * at.k);
            zoom = Math.max(zoom, Math.abs(at.vz));
        }
        t.duration = Math.min(MOST_MS, Math.max(LEAST_MS, 1000 * pan / (PAN_LIMIT * Math.max(c.width, c.height)), 1000 * zoom / ZOOM_LIMIT));
        t.planned = t.duration;
        return t;
    }

    /** The planned way at s from 0 to 1, without the speed it began with. Speeds are for each s. */
    function along(t, s) {
        const p = Math.max(0, Math.min(1, (s - t.wait) / (1 - 2 * t.wait))), pan = ease(p), panSpeed = easeSpeed(p) / (1 - 2 * t.wait);
        const z0 = Math.log(t.from.k), dz = Math.log(t.to.k) - z0, z = z0 + dz * ease(s) - t.dip * 16 * s * s * (1 - s) * (1 - s);
        return {
            cx: t.from.cx + (t.to.cx - t.from.cx) * pan, cy: t.from.cy + (t.to.cy - t.from.cy) * pan, k: Math.exp(z), z: z,
            vx: (t.to.cx - t.from.cx) * panSpeed, vy: (t.to.cy - t.from.cy) * panSpeed, vz: dz * easeSpeed(s) - t.dip * 32 * s * (1 - s) * (1 - 2 * s)
        };
    }

    /** The time a movement had at `now`. A time that is no number ends it: it would never end by itself. */
    function passedAt(t, now) { return !Number.isFinite(now) ? Infinity : t.last === null ? t.passed : t.passed + Math.max(0, Math.min(MAX_TICK, now - t.last)); }

    /** View and speed (world units and ln(k) for each millisecond) at a time. */
    function at(c, now) {
        const t = c.travel, passed = t ? passedAt(t, now) : 0;
        if (!t) return { view: c.view, speed: { x: 0, y: 0, z: 0 }, moving: false };
        if (passed >= Math.max(t.duration, t.since + t.carry)) return { view: t.to, speed: { x: 0, y: 0, z: 0 }, moving: false };
        return onTheWay(t, passed);
    }

    function onTheWay(t, passed) {
        const p = along(t, Math.min(1, passed / t.duration)), u = Math.min(1, (passed - t.since) / t.carry);
        const left = (1 - u) * (1 - u) * (1 + 2 * u), leftSpeed = -6 * u * (1 - u) / t.carry, carry = t.carry * u * (1 - u) * (1 - u), carrySpeed = (1 - u) * (1 - 3 * u);
        function place(v, axis) { return v + t.off[axis] * left + t.speed[axis] * carry; }
        function speed(v, axis) { return v / t.duration + t.off[axis] * leftSpeed + t.speed[axis] * carrySpeed; }
        return { view: { cx: place(p.cx, 'x'), cy: place(p.cy, 'y'), k: Math.exp(place(p.z, 'z')) }, speed: { x: speed(p.vx, 'x'), y: speed(p.vy, 'y'), z: speed(p.vz, 'z') }, moving: true };
    }

    /** The same movement at the same pace to another end. `state`: where it is at `now`; from there it changes over to the new way. */
    function turn(c, state, to, now) {
        const t = c.travel, side = Math.max(c.width, c.height), done = passedAt(t, now) / t.duration;
        t.to = to;
        t.duration = Math.min(MOST_MS, t.planned * Math.max(1, t.side / side)); // in a smaller viewport the same pixels are more of it
        const passed = done * t.duration;
        const p = along(t, Math.min(1, passed / t.duration));
        t.off = { x: state.view.cx - p.cx, y: state.view.cy - p.cy, z: Math.log(state.view.k) - p.z };
        t.speed = { x: state.speed.x - p.vx / t.duration, y: state.speed.y - p.vy / t.duration, z: state.speed.z - p.vz / t.duration };
        t.since = t.passed = passed;
        t.last = now;
        t.carry = carryFor(t, side);
        c.view = state.view;
    }

    /** The shortest time in which a movement can change over to its new way without being too fast, or the one with the least excess. */
    function carryFor(t, side) {
        function excess(passed) {
            const s = onTheWay(t, passed);
            return Math.max(Math.hypot(s.speed.x, s.speed.y) * s.view.k * 1000 / (PAN_LIMIT * side), Math.abs(s.speed.z) * 1000 / ZOOM_LIMIT) / MOST_AGAIN;
        }
        const now = Math.max(1, excess(t.since));
        let best = CARRY_MS, least = Infinity;
        for (t.carry = CARRY_MS; t.carry < MOST_MS; t.carry *= 1.25) {
            let most = 0;
            for (let i = 1; i < 60; i++) most = Math.max(most, excess(t.since + t.carry * i / 60));
            if (most < least) { least = most; best = t.carry; }
            if (most <= now) break;
        }
        return best;
    }

    /** Lets the speed run out. The end is where that is without turning back. */
    function stop(c, now) {
        const state = at(c, now), way = CARRY_MS / 3, v = state.view, s = state.speed;
        c.view = v;
        c.travel = null;
        if (!state.moving) return;
        const to = onMap(c, { cx: v.cx + s.x * way, cy: v.cy + s.y * way, k: limited(c, v.k * Math.exp(s.z * way)) }, v);
        c.travel = plan(c, to, s, to, null, now);
        c.travel.duration = CARRY_MS;
        c.travel.off = { x: v.cx - to.cx, y: v.cy - to.cy, z: Math.log(v.k / to.k) };
    }

    function goal(c) { return c.travel ? c.travel.to : c.view; }

    function same(c, a, b) { return Math.abs(a.cx - b.cx) * b.k < 0.5 && Math.abs(a.cy - b.cy) * b.k < 0.5 && Math.abs(a.k / b.k - 1) < 0.001; }

    function moveTo(c, aim, now) {
        if (!c.world) { c.first = aim; return; }
        const view = viewFor(c, aim);
        if (c.reducedMotion) { c.view = view; c.travel = null; return; }
        if (same(c, goal(c), view)) { if (c.travel) { c.travel.aim = aim; c.travel.follows = c.following; } return; }
        const state = at(c, now);
        c.view = state.view;
        c.travel = plan(c, state.view, state.speed, view, aim, now);
    }

    /** Moves the camera to its place at `now`. `moving` is false when it is at rest: no further frame is needed for it. */
    function update(c, now) {
        const state = at(c, now);
        c.view = state.view;
        if (!state.moving) c.travel = null;
        else { c.travel.passed = passedAt(c.travel, now); c.travel.last = now; }
        return { transform: transformOf(c), moving: state.moving };
    }

    function isMoving(c) { return c.travel !== null; }
    function transformOf(c) { return { k: c.view.k, x: c.width / 2 - c.view.cx * c.view.k, y: c.height / 2 - c.view.cy * c.view.k }; }

    // Following.

    /** What the playback shows now. `time`: the milliseconds until it shows something else; without it there is all the time. */
    function target(c, bounds, now, time) {
        if (!areBounds(bounds)) return false;
        c.wanted = bounds;
        c.looked = null;
        if (c.following) aim(c, bounds, now, time);
        return true;
    }

    /**
     * What the last target was for is at another place or has another size, and nothing else is shown. Where that is in view nothing moves; else the camera goes there, never nearer than it
     * is. This is no target of its own: it is not one of the last ones.
     */
    function keep(c, bounds, now) {
        if (!areBounds(bounds)) return false;
        c.wanted = bounds;
        if (c.recent.length > 0) c.recent[0] = { bounds: bounds, at: c.recent[0].at };
        if (c.following && !c.looked && c.world && !contains(c, goal(c), bounds)) moveTo(c, { bounds: bounds, most: goal(c).k }, now);
        return true;
    }

    /** Both can be read when they are framed as a part of `wide`. */
    function areReadable(c, wide, a, b) { return Math.max(frame(c, a).k, frame(c, b).k) / frame(c, wide).k <= READABLE; }

    /** The bounds, as near as the camera can come in `time`. At the farthest it is the zoom at which the last target, or else the whole map, is seen as well. */
    function inTime(c, bounds, now, time) {
        const wish = near(bounds), state = at(c, now), wide = near(join(bounds, c.recent.length ? c.recent[0].bounds : c.world));
        if (!(time < MOST_MS) || c.reducedMotion) return wish;
        for (let k = frame(c, bounds).k, widest = frame(c, wide.bounds).k; k > widest; k /= 1.1) {
            wish.most = k;
            if (plan(c, state.view, state.speed, viewFor(c, wish), wish, now).duration <= time) return wish;
        }
        return wide;
    }

    function aim(c, bounds, now, time) {
        if (!c.world) { moveTo(c, near(bounds), now); return; }
        const own = frame(c, bounds).k;
        c.recent = c.recent.filter(function (r) { return now >= r.at && now - r.at < RETURN_MS; });
        function isAt(r) { return meet(r.bounds, bounds) && areReadable(c, join(r.bounds, bounds), r.bounds, bounds); }
        const back = c.recent.length > 1 && !isAt(c.recent[0]) && isAt(c.recent[1]) ? 1 : -1;
        if (!(contains(c, goal(c), bounds) && (back >= 0 || own / goal(c).k <= READABLE))) {
            let all = bounds;
            for (let i = 0; i < c.recent.length; i++) {
                const wider = join(all, c.recent[i].bounds);
                if (i > back && (now - c.recent[i].at >= JOIN_MS || !areReadable(c, wider, bounds, c.recent[i].bounds))) break;
                all = wider;
            }
            moveTo(c, inTime(c, all, now, time), now);
        }
        if (Number.isFinite(now)) c.recent.unshift({ bounds: bounds, at: now });
        if (c.recent.length > RECENT) c.recent.pop();
    }

    /** The whole map, when the playback has nothing in particular to show: at the start and at the end. */
    function overview(c, now) {
        c.wanted = 'overview';
        c.looked = null;
        c.recent = [];
        if (c.following) moveTo(c, WHOLE, now);
    }

    function follow(c, now) {
        c.following = true;
        c.looked = null;
        c.recent = [];
        if (areBounds(c.wanted)) aim(c, c.wanted, now); else overview(c, now);
    }

    function setFollowing(c, on, now) {
        if (on) { if (!c.following) follow(c, now); return; }
        c.following = false;
        if (!c.travel || !c.travel.follows) return;
        if (Number.isFinite(now)) stop(c, now); else c.travel = null;
    }

    /** What `restore` takes: the view the camera has or goes to, null when it never had one, and whether it follows. */
    function snapshot(c) {
        const view = goal(c);
        return { view: c.placed ? { cx: view.cx, cy: view.cy, k: view.k } : null, following: c.following };
    }

    // What a person does. It starts from what is on the screen.

    function take(c) { c.following = false; c.travel = null; }

    /** Moves the map by pixels, as far as it goes. */
    function panBy(c, dx, dy) {
        if (!c.world || !Number.isFinite(dx) || !Number.isFinite(dy)) return;
        take(c);
        c.view = onMap(c, { cx: c.view.cx - dx / c.view.k, cy: c.view.cy - dy / c.view.k, k: c.view.k }, c.view);
    }

    /** Zooms by a factor; what is at the point of the screen stays there, unless that would lose the map. */
    function zoomAt(c, x, y, factor) {
        if (!c.world || !Number.isFinite(x) || !Number.isFinite(y) || !Number.isFinite(factor) || !(factor > 0)) return;
        take(c);
        const old = c.view, k = limited(c, old.k * factor), away = 1 / old.k - 1 / k;
        c.view = onMap(c, { cx: old.cx + (x - c.width / 2) * away, cy: old.cy + (y - c.height / 2) * away, k: k }, old);
    }

    /** The whole map, asked for by the person. */
    function fit(c, now) { c.following = false; moveTo(c, WHOLE, now); }
    /** A node or a search result, asked for by the person. */
    function focus(c, bounds, now) {
        if (!areBounds(bounds)) return false;
        c.following = false;
        moveTo(c, near(bounds), now);
        return true;
    }

    /** The target of the playback while the person looks at files one after the other: the camera stays, and following goes there when it goes on. */
    function expect(c, bounds) { if (bounds === 'overview' || areBounds(bounds)) c.wanted = bounds; }

    /** Goes to the last target again, away from what the person looked at. */
    function resume(c, now) { if (!c.following || c.wanted === null) return; if (c.wanted === 'overview') overview(c, now); else target(c, c.wanted, now, Infinity); }

    /** Something the person looks at while the camera follows. Following goes on, and the next target of the playback takes the camera on from there. It arrives also when following ends meanwhile. */
    function look(c, bounds, now) {
        if (!areBounds(bounds)) return false;
        moveTo(c, near(bounds), now);
        c.looked = bounds;
        if (c.travel) c.travel.follows = false;
        return true;
    }

    /** The same for the whole map, which stays in view when it gets larger. */
    function lookAtWhole(c, now) {
        moveTo(c, WHOLE, now);
        c.looked = 'overview';
        if (c.travel) c.travel.follows = false;
    }

    /** The camera follows and stays where it is, until the person or a target takes it on: neither a larger map nor another size moves it. */
    function stay(c) { c.looked = HERE; }

    // Surroundings.

    /** After a change of the map or the viewport: what the movement is for is at another place. One that only comes to a stop is for nothing. */
    function aimAgain(c, state, now) {
        if (state.moving) turn(c, state, c.travel.aim ? viewFor(c, c.travel.aim) : c.travel.to, now);
        else { c.view = state.view; c.travel = null; }
    }

    /** The bounds of the whole map: of the first data, and again when the layout changed. */
    function setWorld(c, bounds, now) {
        if (!areBounds(bounds)) return false;
        const isFirst = c.world === null;
        c.world = bounds;
        if (!isFirst) {
            if (!c.travel) { if (c.following && (c.looked || c.wanted) === 'overview') moveTo(c, WHOLE, now); } else if (c.travel.aim === WHOLE) aimAgain(c, at(c, now), now);
            return true;
        }
        if (c.first) c.view = viewFor(c, c.first);
        else if (c.placed) c.view = onMap(c, { cx: c.view.cx, cy: c.view.cy, k: limited(c, c.view.k) }, null);
        else { c.view = viewFor(c, WHOLE); c.wanted = c.wanted || 'overview'; }
        c.first = null;
        c.placed = true;
        return true;
    }

    function shifted(bounds, dx, dy) { return { left: bounds.left + dx, top: bounds.top + dy, right: bounds.right + dx, bottom: bounds.bottom + dy }; }

    /** What the camera shows has gone so far in the world. It goes with it at once, with everything it was told about places, and the person sees no difference. */
    function carry(c, dx, dy) {
        function view(v) { return { cx: v.cx + dx, cy: v.cy + dy, k: v.k }; }
        function bounds(b) { return areBounds(b) ? shifted(b, dx, dy) : b; }
        c.view = view(c.view);
        if (c.travel) {
            c.travel.from = view(c.travel.from);
            c.travel.to = view(c.travel.to);
            if (c.travel.aim && c.travel.aim.bounds) c.travel.aim = { bounds: bounds(c.travel.aim.bounds), most: c.travel.aim.most };
        }
        c.wanted = bounds(c.wanted);
        c.looked = bounds(c.looked);
        c.recent = c.recent.map(function (r) { return { bounds: bounds(r.bounds), at: r.at }; });
    }

    /**
     * A new size or new insets. The point in the middle and the zoom stay. A movement goes on to what it was for, as it looks in the new size; a camera at
     * rest that follows makes sure that its target is in view.
     */
    function resize(c, width, height, insets, now) {
        if (!(width > 0 && height > 0) || !Number.isFinite(width) || !Number.isFinite(height)) return; // hidden
        const state = at(c, now);
        c.width = width;
        c.height = height;
        c.insets = insetsOf(insets);
        if (c.travel) aimAgain(c, state, now);
        if (c.travel || !c.world || !c.following) return;
        // At rest, or just arrived.
        const shown = c.looked || c.wanted;
        if (shown === HERE) return;
        if (shown === 'overview') moveTo(c, WHOLE, now);
        else if (shown && !contains(c, c.view, shown)) moveTo(c, near(shown), now);
    }

    /** A stored view, shown at once. Returns false and changes nothing when it is not one. */
    function restore(c, view, following) {
        if (!view || !Number.isFinite(view.cx) || !Number.isFinite(view.cy) || !(view.k > 0) || !Number.isFinite(view.k)) return false;
        const stored = { cx: view.cx, cy: view.cy, k: limited(c, view.k) };
        c.travel = c.first = null;
        c.placed = true;
        c.view = c.world ? onMap(c, stored, null) : stored;
        c.following = !!following;
        return true;
    }

    /** One of these places is where nothing covers it, now or at the end of the way. */
    function shows(c, places) {
        const view = goal(c), safe = safeArea(c), x = c.width / 2 - view.cx * view.k, y = c.height / 2 - view.cy * view.k;
        return places.some(function (p) { const px = p.x * view.k + x, py = p.y * view.k + y; return px >= safe.left && px <= safe.right && py >= safe.top && py <= safe.bottom; });
    }

    function setReducedMotion(c, on) {
        c.reducedMotion = on;
        if (on && c.travel) { c.view = c.travel.to; c.travel = null; }
    }

    activity.camera = {
        create: create, setWorld: setWorld, carry: carry, shifted: shifted, resize: resize, restore: restore, setReducedMotion: setReducedMotion, target: target, overview: overview, follow: follow, setFollowing: setFollowing, keep: keep,
        panBy: panBy, zoomAt: zoomAt, fit: fit, focus: focus, look: look, lookAtWhole: lookAtWhole, stay: stay, expect: expect, resume: resume, update: update, isMoving: isMoving, snapshot: snapshot, transformOf: transformOf, frame: frame, contains: contains, isClose: isClose, shows: shows, boundsFor: boundsFor, boundsForSaves: boundsForSaves, join: join, isWithin: isWithin, isWholeMap: isWholeMap, limits: limits,
        PAN_LIMIT: PAN_LIMIT, ZOOM_LIMIT: ZOOM_LIMIT
    };
})();
