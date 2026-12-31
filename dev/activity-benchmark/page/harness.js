// The scripted trace. run.mjs calls bench.step(name) for each step and takes the raw samples away, so that they never count as page memory.
(function () {
    'use strict';
    var activity = window.grayMoonActivity, probe = window.benchProbe, params = new URLSearchParams(location.search);
    var fixture = params.get('fixture'), playbackSeconds = Number(params.get('playback') || 60), paced = params.get('mode') === 'paced';
    // The look: 'theatre' has the stars, and an area of the canvas beside a panel (summary.mjs, areaOf). The usual look has the whole canvas for the map.
    var hasStars = params.get('look') === 'theatre', area = JSON.parse(params.get('area') || 'null');
    var SPEED = 4, STEP_MS = 500, WINDOW_MS = 1500, TRAVEL_MS = 1000, SLOT_MS = 1000 / 60;
    var stage = document.getElementById('stage');
    var view = null;      // everything a mount creates; null after dispose
    var serial = 0, draws = 0, sceneMs = 0, drawMs = 0;
    var steps = {}, inputs = null;

    function random(seed) { // the same generator as in generate-fixtures.mjs
        var a = seed >>> 0;
        return function () { a = (a + 0x6D2B79F5) >>> 0; var t = a; t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
    }
    function get(path) {
        return fetch('/fixtures/' + fixture + '/' + path, { cache: 'no-store' }).then(function (r) { if (!r.ok) throw new Error(path + ': HTTP ' + r.status); return r.json(); });
    }
    function wait(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }
    function frame() { return new Promise(function (resolve) { requestAnimationFrame(resolve); }); }
    function round(v) { return Math.round(v * 1000) / 1000; }

    /** The free area: what the camera frames, as in the App. */
    function free() { return area || { x: 0, y: 0, width: innerWidth, height: innerHeight }; }

    // ---- mount and dispose

    async function mount() {
        var started = performance.now(), times = {};
        var manifest = await get('manifest.json');
        var requests = manifest.repositories.map(function (r) {
            return Promise.all(Array.from({ length: r.pathPageCount }, function (_, page) { return get('paths/' + r.id + '/' + page + '.json'); }));
        });
        var chunks = Array.from({ length: manifest.chunkCount }, function (_, n) { return get('chunks/' + manifest.projectionGeneration + '/' + n + '.json'); });
        var payload = { manifest: manifest, pathTables: await Promise.all(requests), chunks: await Promise.all(chunks) };
        times.fetched = performance.now() - started;
        var model = activity.model.create(payload);
        activity.model.seek(model, model.steps.length);
        times.modelled = performance.now() - started;
        var layout = activity.layout.create(model);
        times.laidOut = performance.now() - started;
        var style = getComputedStyle(document.documentElement);
        var scene = activity.scene.create(model, layout);
        scene.width = innerWidth; scene.height = innerHeight; // the whole canvas: in theatre mode the marks go on below the panel
        var readToken = function (name) { return style.getPropertyValue(name); };
        var renderer = shipped();
        renderer.init(stage, activity.renderer.theme(readToken, { stars: hasStars }), function () {}); // a lost graphics card is an error of the run and not drawn again
        renderer.resize(innerWidth, innerHeight, devicePixelRatio);
        view = { model: model, layout: layout, scene: scene, renderer: renderer, camera: null, manifest: manifest };
        view.camera = overview();
        await drawAndWait(); // painted by the renderer, and the next frame has begun: the first picture was handed to the compositor
        times.firstRender = performance.now() - started;
        times.firstRenderFromNavigation = performance.now();
        return times;
    }

    function dispose() { view.renderer.dispose(); view = null; }

    /** The renderer of the App with what the trace needs: when it painted, which graphics card it has, and whether its context was lost (probe.js counts that for the page). */
    function shipped() {
        var real = activity.renderer.create(), sky = activity.sky.create(), endWatch;
        var renderer = {
            name: 'webgl', painted: 0, info: {}, resize: real.resize,
            init: function (container, theme, askForFrame) {
                real.init(container, theme, askForFrame);
                var canvas = container.querySelector('canvas'), gl = canvas.getContext('webgl2');
                renderer.info = probe.contextOf(gl);
                endWatch = probe.watchContext(canvas, gl);
            },
            draw: function (list, transform, serial) {
                if (hasStars) activity.sky.step(sky, transform, free().width, free().height, performance.now(), false, innerWidth, innerHeight);
                renderer.wantsMore = real.draw(list, transform, hasStars ? sky : null, area) === true;
                if (!renderer.wantsMore) renderer.painted = serial;
            },
            dispose: function () { endWatch(); real.dispose(); } // before: the renderer gives its context back by losing it
        };
        return renderer;
    }

    // ---- drawing

    function overview() { return activity.camera.frame(view.layout.bounds, free().width, free().height, 40, 0.001, 1.5); }
    /** The folder with the most files of a repository in the middle: the middle of the repository itself can be an empty place. */
    function repositoryView(repository, k) {
        var best = repository, l = view.layout;
        for (var id = view.model.repoCount; id < view.model.nodeCount; id++) if (view.model.repoOf[id] === repository && l.files[id] && l.files[id].length > l.files[best].length) best = id;
        return { cx: l.x[best], cy: l.y[best], k: k };
    }

    function draw(now) {
        var start = performance.now();
        // The renderer gets the transform of the free area. The simple scene of this page knows one picture only, so it gets the same places counted from the corner of the canvas.
        var at = free(), transform = activity.camera.transformOf(view.camera, at.width, at.height);
        var rebuilt = activity.scene.update(view.scene, { k: transform.k, x: transform.x + at.x, y: transform.y + at.y }, now);
        var middle = performance.now();
        view.renderer.draw(view.scene.list, transform, ++serial);
        var end = performance.now();
        sceneMs = middle - start; drawMs = end - middle; draws++;
        return rebuilt;
    }

    /** One picture, then wait until the renderer painted it and the following frame began. Fails instead of waiting for ever. */
    async function drawAndWait() {
        await frame();
        draw(performance.now());
        var target = serial, limit = performance.now() + 15000;
        do {
            await frame();
            if (view.renderer.wantsMore) { draw(performance.now()); target = serial; }
            if (performance.now() > limit) throw new Error('The renderer did not paint within 15 s.');
        } while (view.renderer.painted < target);
    }

    /**
     * Calls tick(elapsed ms) for the duration and records one row per drawn frame: the time to the next drawn frame and all the script until then.
     * With vsync it draws in every frame of the screen. In paced mode it draws at 60 Hz whatever the screen can do: without a pace an uncapped Edge
     * queues frames faster than the GPU takes them, and then stands still for seconds.
     */
    function animate(duration, tick) {
        var rows = { interval: [], began: [], script: [], scene: [], draw: [], rebuilt: [], nodes: [], edges: [], labels: [], incomplete: [] };
        return new Promise(function (resolve, reject) {
            var start = 0, pending = null, script = 0, due = 0;
            probe.onFrame = function (previous, timestamp, spent) { script += spent; };
            function finishRow(timestamp, began) {
                if (pending) {
                    rows.interval.push(round(timestamp - pending.at)); rows.began.push(round(began - pending.began)); rows.script.push(round(script));
                    rows.scene.push(round(pending.scene)); rows.draw.push(round(pending.draw)); rows.rebuilt.push(pending.rebuilt ? 1 : 0);
                    rows.nodes.push(pending.nodes); rows.edges.push(pending.edges); rows.labels.push(pending.labels);
                    rows.incomplete.push(pending.incomplete ? 1 : 0); // names were left out: a cheaper picture than a whole one
                }
                pending = null; script = 0;
            }
            function next() {
                if (!paced) { requestAnimationFrame(callback); return; }
                due += SLOT_MS;
                var now = performance.now();
                while (due < now) due += SLOT_MS; // a late frame loses its slots, as on a real screen
                setTimeout(function () { requestAnimationFrame(callback); }, due - now);
            }
            function callback(timestamp) {
                var began = performance.now();
                try {
                    if (!start) { start = timestamp; due = timestamp; performance.mark('segment-start'); }
                    finishRow(timestamp, began);
                    var elapsed = timestamp - start;
                    if (elapsed >= duration) { probe.onFrame = null; performance.mark('segment-end'); performance.clearMarks(); resolve(rows); return; }
                    var before = performance.now();
                    tick(elapsed, timestamp);
                    var outside = performance.now() - before; // model work of a playback step belongs to the scene part
                    var rebuilt = draw(timestamp), list = view.scene.list;
                    pending = { at: timestamp, began: began, scene: sceneMs + outside, draw: drawMs, rebuilt: rebuilt, nodes: list.nodes.count, edges: list.edges.count + list.curves.count, labels: list.labels.count, incomplete: !!view.renderer.wantsMore };
                    next();
                } catch (error) { probe.onFrame = null; reject(error); }
            }
            requestAnimationFrame(callback);
        });
    }

    /** Files are saved while the view moves: every two seconds, as often as the App shows it. */
    function saves() {
        var last = -Infinity;
        return function (t, now) { if (t - last >= 2000) { last = t; activity.scene.touch(view.scene, now); } };
    }

    async function settle(ms) { await drawAndWait(); await wait(ms === undefined ? 500 : ms); }

    // ---- the steps of the trace

    /** The scale at which single files are drawn: the most marks in one view. */
    var DETAIL = 0.62;

    function largestRepository() {
        var best = 0;
        for (var r = 1; r < view.model.repoCount; r++) if (view.layout.discR[r] > view.layout.discR[best]) best = r;
        return best;
    }

    steps.pan = async function () {
        var b = view.layout.bounds, cx = (b.left + b.right) / 2, cy = (b.top + b.bottom) / 2;
        view.scene.showAllDependencies = true; view.scene.dirty = true;
        // A figure of eight through the graph; at most a third of its size, or two screens for a large graph. Of the whole window: it is the same way in both looks.
        var rx = Math.min((b.right - b.left) / 3, innerWidth * 2 / DETAIL), ry = Math.min((b.bottom - b.top) / 3, innerHeight * 2 / DETAIL);
        var at = function (t) { view.camera = { cx: cx + Math.sin(t * 2 * Math.PI) * rx, cy: cy + Math.sin(t * 4 * Math.PI) * ry, k: DETAIL }; };
        at(0); await settle();
        var save = saves();
        return { frames: await animate(5000, function (t, now) { at(t / 5000); save(t, now); }) };
    };

    steps.zoom = async function () {
        var target = repositoryView(largestRepository(), 3), wide = overview();
        wide.k *= 0.6;
        var at = function (t) {
            var s = t < 0.5 ? activity.camera.ease(t * 2) : 1 - activity.camera.ease(t * 2 - 1); // 0 = near, 1 = wide
            view.camera = { cx: target.cx + (wide.cx - target.cx) * s, cy: target.cy + (wide.cy - target.cy) * s, k: Math.exp(Math.log(target.k) + (Math.log(wide.k) - Math.log(target.k)) * s) };
        };
        at(0); await settle();
        var save = saves();
        return { frames: await animate(8000, function (t, now) { at(t / 8000); save(t, now); }) };
    };

    steps.travel = async function () {
        var l = view.layout, far = [0, 0], most = -1;
        for (var a = 0; a < view.model.repoCount; a++) for (var b = a + 1; b < view.model.repoCount; b++) {
            var d = Math.hypot(l.discX[a] - l.discX[b], l.discY[a] - l.discY[b]);
            if (d > most) { most = d; far = [a, b]; }
        }
        var from = repositoryView(far[0], 1.4), to = repositoryView(far[1], 1.4);
        view.camera = from; await settle();
        var save = saves();
        return {
            frames: await animate(5000, function (t, now) {
                save(t, now);
                view.camera = t < 2500 ? activity.camera.travel(from, to, t / 2200, free().width, free().height) : activity.camera.travel(to, from, (t - 2500) / 2200, free().width, free().height);
            })
        };
    };

    /** Follow mode as a function of the time only: the same flight in every run, whatever the frame rate is. */
    function flightPlan(first, seconds) {
        var plan = [], stepsPerWindow = WINDOW_MS / (STEP_MS / SPEED), count = view.model.steps.length, current = overview(), wide = current.k;
        for (var w = 0; w * WINDOW_MS < seconds * 1000; w++) {
            var ids = [];
            for (var i = 0; i < stepsPerWindow; i++) {
                var step = view.model.steps[(first + w * stepsPerWindow + i) % count];
                for (var n = 0; n < step.nodes.length; n += Math.max(1, Math.floor(step.nodes.length / 64))) ids.push(step.nodes[n]);
            }
            var next = activity.camera.frame(activity.layout.boundsOf(view.layout, ids), free().width, free().height, 120, wide, 1.6);
            var near = Math.abs(next.cx - current.cx) * current.k < free().width / 4 && Math.abs(next.cy - current.cy) * current.k < free().height / 4 && next.k > current.k * 0.8 && next.k < current.k * 1.6;
            if (near) next = current;
            plan.push({ from: current, to: next });
            current = next;
        }
        return plan;
    }

    steps.playback = async function () {
        var model = view.model, scene = view.scene, total = model.steps.length, seconds = playbackSeconds, big = view.manifest.benchmark.bigStep;
        var due = Math.floor(seconds * 1000 / (STEP_MS / SPEED)), first = big >= 0 ? Math.max(0, big - Math.floor(due / 2)) : 0;
        var plan = flightPlan(first, seconds), done = 0;
        scene.showAllDependencies = false;
        activity.model.seek(model, first); scene.dirty = true; scene.activeRepositories = [];
        view.camera = plan[0].from; await settle();
        var frames = await animate(seconds * 1000, function (t, now) {
            var wanted = Math.floor(t / (STEP_MS / SPEED)), recent = [];
            while (done < wanted) {
                var at = (first + done) % total;
                if (at === 0 && done > 0) activity.model.seek(model, 0); // a short history starts again
                activity.model.seek(model, at + 1);
                activity.scene.pulse(scene, model.steps[at], now);
                done++;
            }
            if (scene.shown !== done) {
                for (var i = Math.max(0, done - 6); i < done; i++) { var r = model.steps[(first + i) % total].repo; if (recent.indexOf(r) < 0) recent.push(r); }
                scene.activeRepositories = recent.slice(-3); scene.dirty = true; scene.shown = done;
            }
            var w = plan[Math.min(plan.length - 1, Math.floor(t / WINDOW_MS))];
            view.camera = activity.camera.travel(w.from, w.to, (t % WINDOW_MS) / TRAVEL_MS, free().width, free().height);
        });
        return { frames: frames, stepsPlayed: done, includesBigCommit: big >= 0 && first <= big && big < first + done };
    };

    steps.seek = async function () {
        var rnd = random(77), rows = { model: [], painted: [] };
        view.scene.live = []; view.scene.activeRepositories = []; view.scene.showAllDependencies = false;
        view.camera = repositoryView(largestRepository(), DETAIL); await settle();
        for (var i = 0; i < 50; i++) {
            var target = Math.floor(rnd() * (view.model.steps.length + 1)), start = performance.now();
            activity.model.seek(view.model, target);
            rows.model.push(round(performance.now() - start));
            view.scene.dirty = true;
            await drawAndWait();
            rows.painted.push(round(performance.now() - start));
            await wait(20);
        }
        activity.model.seek(view.model, view.model.steps.length); view.scene.dirty = true;
        return { samples: rows };
    };

    steps.search = async function () {
        view.camera = overview(); await settle();
        var start = performance.now();
        view.scene.matches = activity.model.search(view.model, view.manifest.benchmark.searchToken, 200);
        view.scene.dirty = true;
        await drawAndWait();
        var painted = performance.now() - start, wide = overview();
        var frames = await animate(2000, function (t) { view.camera = { cx: wide.cx, cy: wide.cy, k: wide.k * (1 + 0.6 * activity.camera.ease(t / 2000)) }; });
        var result = { matches: view.scene.matches.length, rings: view.scene.list.rings.count, painted: round(painted), frames: frames };
        view.scene.matches = []; view.scene.dirty = true;
        return result;
    };

    steps.append = async function () {
        var payload = await get('append.json');
        view.camera = overview(); await settle();
        var before = view.model.nodeCount, start = performance.now();
        activity.layout.insertFiles(view.model, view.layout, activity.model.append(view.model, payload));
        activity.model.seek(view.model, view.model.steps.length);
        for (var i = view.model.steps.length - 20; i < view.model.steps.length; i++) activity.scene.pulse(view.scene, view.model.steps[i], performance.now());
        view.scene.dirty = true;
        await drawAndWait();
        var painted = performance.now() - start;
        return { painted: round(painted), newNodes: view.model.nodeCount - before, steps: view.model.steps.length, frames: await animate(1000, function () { }) };
    };

    steps.reconcile = async function () {
        var payload = await get('reconcile.json');
        view.camera = repositoryView(payload.repoIndex, 0.8); view.scene.live = []; await settle();
        var before = view.model.steps.length, start = performance.now();
        activity.model.reconcile(view.model, payload);
        view.scene.dirty = true;
        await drawAndWait();
        return { painted: round(performance.now() - start), stepsBefore: before, stepsAfter: view.model.steps.length };
    };

    // Input: run.mjs sends real key and wheel events. Each one changes the zoom at once, without an animation.
    steps.inputBegin = async function () {
        view.camera = repositoryView(largestRepository(), DETAIL); await settle();
        inputs = { rows: [], waiting: [], direction: 1 };
        probe.events.length = 0;
        addEventListener('keydown', onInput); addEventListener('wheel', onInput, { passive: true });
        return {};
    };
    function onInput(event) {
        var factor = event.type === 'wheel' ? (event.deltaY < 0 ? 1.1 : 1 / 1.1) : event.key === '+' ? 1.1 : 1 / 1.1;
        view.camera = { cx: view.camera.cx, cy: view.camera.cy, k: view.camera.k * factor };
        inputs.waiting.push({ type: event.type, at: event.timeStamp });
        if (inputs.waiting.length === 1) requestAnimationFrame(function () {
            var mine = inputs.waiting, target, limit = performance.now() + 5000;
            inputs.waiting = [];
            draw(performance.now()); target = serial;
            (function check() {
                // The renderer paints inside a frame callback. The one after it starts when that frame was handed over.
                if (view.renderer.painted < target && performance.now() < limit) {
                    if (view.renderer.wantsMore) { draw(performance.now()); target = serial; }
                    requestAnimationFrame(check);
                    return;
                }
                requestAnimationFrame(function () { mine.forEach(function (m) { inputs.rows.push({ type: m.type, toNextFrame: round(performance.now() - m.at), painted: view.renderer.painted >= target }); }); });
            })();
        });
    }
    steps.inputEnd = async function () {
        await wait(400);
        removeEventListener('keydown', onInput); removeEventListener('wheel', onInput);
        var timing = probe.events.filter(function (e) { return e.name === 'keydown'; }).map(function (e) { return { duration: e.duration, handled: round(e.handled) }; });
        var result = { rows: inputs.rows, eventTiming: timing };
        inputs = null;
        return result;
    };

    steps.idleBegin = async function () {
        view.scene.live = []; view.scene.showAllDependencies = false; view.camera = overview();
        await settle(1500); // what the last change still asks for is over
        return {};
    };
    steps.idle = async function () {
        // A picture that the renderer paints without being asked counts through the 'painted' setter below.
        var callbacks = probe.callbacks, drawn = draws, paints = 0, renderer = view.renderer, value = renderer.painted;
        Object.defineProperty(renderer, 'painted', { configurable: true, get: function () { return value; }, set: function (v) { value = v; paints++; } });
        var start = performance.now();
        performance.mark('segment-start');
        await wait(10000);
        performance.mark('segment-end'); performance.clearMarks();
        var seconds = (performance.now() - start) / 1000;
        Object.defineProperty(renderer, 'painted', { configurable: true, writable: true, value: value });
        return { seconds: round(seconds), drawCalls: draws - drawn, adapterPaints: paints, animationCallbacks: probe.callbacks - callbacks };
    };

    steps.remount = async function () { dispose(); await frame(); var t = await mount(); return { mount: round(t.firstRender) }; };
    steps.overview = async function () {
        view.scene.matches = []; view.scene.live = []; view.scene.activeRepositories = []; view.scene.showAllDependencies = false; view.scene.dirty = true;
        activity.model.seek(view.model, view.model.steps.length); view.camera = overview(); await settle(); return {};
    };

    // Pictures for a person to compare; not part of the trace.
    steps.pictureNear = async function () { view.camera = repositoryView(largestRepository(), 3); await settle(1500); return {}; };
    steps.pictureDetail = async function () { view.scene.showAllDependencies = true; view.scene.dirty = true; view.camera = repositoryView(largestRepository(), DETAIL); await settle(1500); return {}; };
    steps.picturePulse = async function () {
        var model = view.model, last = Math.floor(model.steps.length / 2), id = model.steps[last].nodes[0];
        activity.model.seek(model, last + 1); view.scene.activeRepositories = [model.steps[last].repo]; view.scene.dirty = true;
        view.camera = { cx: view.layout.x[id], cy: view.layout.y[id], k: 1.6 };
        activity.scene.pulse(view.scene, model.steps[last], performance.now() + 1e9); // held at its first moment, with larger rings to see them
        view.scene.live.forEach(function (item) { item.r += 6; });
        await settle(1500); view.scene.live = []; return {};
    };
    steps.pictureSearch = async function () { view.scene.matches = activity.model.search(view.model, view.manifest.benchmark.searchToken, 200); view.scene.dirty = true; view.camera = overview(); await settle(1500); view.scene.matches = []; view.scene.dirty = true; return {}; };

    /** Refresh interval of the screen, from empty frames. */
    async function refresh() {
        var times = [];
        for (var i = 0; i < 40; i++) times.push(await frame());
        var gaps = times.slice(1).map(function (t, n) { return t - times[n]; }).sort(function (a, b) { return a - b; });
        return round(gaps[Math.floor(gaps.length / 2)]);
    }

    function webglRenderer() {
        var gl = document.createElement('canvas').getContext('webgl2');
        if (!gl) return 'WebGL2 is not available';
        var names = gl.getExtension('WEBGL_debug_renderer_info'), text = names ? gl.getParameter(names.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER);
        gl.getExtension('WEBGL_lose_context').loseContext();
        return text;
    }

    window.bench = {
        /** Interactive = the end of the last task over 50 ms in the second after the first picture, or the first picture itself. */
        load: async function () {
            var times = await mount();
            var first = times.firstRenderFromNavigation;
            await wait(1000);
            var last = probe.longTasks.filter(function (t) { return t[0] + t[1] > first; }).map(function (t) { return t[0] + t[1]; });
            times.interactiveFromNavigation = Math.max(first, last.length ? Math.max.apply(null, last) : 0);
            Object.keys(times).forEach(function (k) { times[k] = round(times[k]); });
            return times;
        },
        environment: async function () {
            var canvas = stage.querySelector('canvas');
            return { drawn: { canvas: { width: canvas.width, height: canvas.height }, stars: hasStars, area: area }, userAgent: navigator.userAgent, devicePixelRatio: devicePixelRatio, width: innerWidth, height: innerHeight, screen: [screen.width, screen.height], visibility: document.visibilityState, isolated: crossOriginIsolated, refreshInterval: await refresh(), webgl: webglRenderer() };
        },
        step: async function (name) {
            if (!steps[name]) throw new Error('Unknown step: ' + name);
            var longBefore = probe.longTasks.length, result = await steps[name]();
            await wait(0);
            result.longTasks = probe.longTasks.splice(longBefore).map(function (t) { return round(t[1]); });
            if (view) result.renderer = view.renderer.info;
            return result;
        }
    };
})();
