// The page of live.mjs: the map of the App with all its own modules (activity-host.js mounts it), measured from outside. No module is changed; what is
// wrapped is the frame callback, for the pace of 60 Hz, and three calls of the host, to time them.
import * as timeline from '/timeline/BranchActivityTimeline.razor.js';

const activity = window.grayMoonActivity, probe = window.benchProbe, params = new URLSearchParams(location.search), SLOT_MS = 1000 / 60;
const plan = JSON.parse(params.get('targets')), isPaced = params.get('mode') === 'paced', round = v => Math.round(v * 1000) / 1000;
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
let api = null, report = null, rows = null, started = 0, draws = 0, frame = null, reduced = 0, statuses = new Map(), lists = 0, moves = 0, model = null, again = 0, drawnWith = null;

// The pace: as in harness.js. `asked` is when the host wanted the frame. At rest it asks for none, and that time is nobody's delay.

const native = window.requestAnimationFrame.bind(window), nativeCancel = window.cancelAnimationFrame.bind(window), waiting = new Map();
let next = 0, due = 0;
window.requestAnimationFrame = callback => {
    const id = ++next, asked = performance.now(), run = stamp => {
        waiting.delete(id);
        frame = { asked, began: performance.now(), scene: 0, draw: 0, built: 0, drew: 0, incomplete: 0 };
        // Without a frame limit the time stamp of Edge can be a slot old (README): the host watches the speed by it and would take away detail.
        try { callback(isPaced ? frame.began : stamp); } finally {
            frame.script = performance.now() - frame.began;
            if (rows) rows.push(frame);
            frame = null;
        }
    };
    if (!isPaced) { waiting.set(id, { native: native(run) }); return id; }
    due += SLOT_MS;
    while (due < asked) due += SLOT_MS; // a late frame loses its slots, as on a real screen
    const entry = {};
    entry.timer = setTimeout(() => { entry.native = native(run); }, due - asked);
    waiting.set(id, entry);
    return id;
};
window.cancelAnimationFrame = id => {
    const entry = waiting.get(id);
    if (!entry) return;
    waiting.delete(id);
    clearTimeout(entry.timer);
    if (entry.native) nativeCancel(entry.native);
};

// What is timed.

const { update, set } = activity.scene, create = activity.renderer.create, createModel = activity.model.create;
activity.model.create = function () { return model = createModel.apply(this, arguments); };
activity.scene.update = function () {
    const from = performance.now(), isBuilt = update.apply(this, arguments);
    if (frame) { frame.scene += performance.now() - from; frame.built += isBuilt ? 1 : 0; }
    return isBuilt;
};
activity.scene.set = function (_, changes) { if (changes.reducedDetail) reduced++; return set.apply(this, arguments); };
activity.renderer.create = function () {
    const real = create(), { init, draw, dispose } = real;
    let endWatch = () => { };
    return Object.assign({}, real, {
        init(container) { init.apply(real, arguments); const canvas = container.querySelector('canvas'), gl = canvas.getContext('webgl2'); drawnWith = probe.contextOf(gl); endWatch = probe.watchContext(canvas, gl); },
        draw() {
            const from = performance.now(), wantsMore = draw.apply(real, arguments);
            draws++;
            if (frame) { frame.draw += performance.now() - from; frame.drew++; if (wantsMore) frame.incomplete = 1; }
            return wantsMore;
        },
        dispose() { endWatch(); dispose.apply(real, arguments); }
    });
};

/** The server keeps nothing: each request says which list it is about. */
const fetched = window.fetch.bind(window);
window.fetch = (address, options) => {
    if (/activity\/manifest$/.test(address)) return fetched(`${address}?again=${again}`, options);
    const id = /\/pending\/(\d+)$/.exec(address)?.[1], status = id && statuses.get(Number(id));
    if (!status) return fetched(address, options);
    lists++;
    return fetched(`${address}?version=${status.version}&state=${status.is}`, options);
};

let version = 0;
/** What the App would say: the status of all repositories, with a new list for some. `changes`: [[target, which list, how many entries]]. */
function say(changes) {
    for (const [id, is, count] of changes) statuses.set(id, { is, count, version: String(++version) });
    api.setPending(Array.from(statuses, ([repositoryId, s]) => ({ repositoryId, count: s.count, state: 'Known', version: s.version })));
}

const calls = {
    async invokeMethodAsync(name, number, value) {
        if (name !== 'OnReport') return;
        const isNew = !report || report.outlineVersion !== value.outlineVersion;
        report = value;
        // .NET answers after a trip to the server with the rows that it shows.
        if (isNew && value.outlineVersion) { await wait(5); api?.outline(0, 60); }
    }
};

async function until(isTrue, what, ms = 60000) {
    for (const end = performance.now() + ms; !isTrue();) {
        if (performance.now() > end) throw new Error(what + ' did not come within ' + ms / 1000 + ' s. ' + (report ? report.error || report.loadError || report.rendererError || 'Phase ' + report.phase : 'There is no report'));
        await wait(20);
    }
}
/** Nothing was asked for a while: the map is at rest. */
async function rest(ms = 700) { for (let calm = performance.now(); performance.now() - calm < ms;) { if (waiting.size) calm = performance.now(); await wait(20); } }

async function measured(act) {
    const before = { draws, callbacks: probe.callbacks, lists, moves, reduced }, tasks = probe.longTasks.length;
    rows = [];
    performance.mark('segment-start');
    started = performance.now();
    await act();
    performance.mark('segment-end');
    const taken = rows, seconds = (performance.now() - started) / 1000;
    rows = null;
    performance.clearMarks();
    await wait(0);
    const columns = Object.fromEntries(['asked', 'began', 'script', 'scene', 'draw', 'built', 'drew', 'incomplete'].map(n => [n, taken.map(r => round(n === 'asked' || n === 'began' ? r[n] - started : r[n]))]));
    return { seconds: round(seconds), frames: columns, draws: draws - before.draws, callbacks: probe.callbacks - before.callbacks, lists: lists - before.lists, moves: moves - before.moves, reduced: reduced - before.reduced, longTasks: probe.longTasks.splice(tasks).map(t => round(t[1])) };
}

window.live = {
    async load() {
        const began = performance.now(), root = document.getElementById('view');
        root.addEventListener('pointermove', () => moves++, { capture: true, passive: true });
        api = activity.host.mount(root, { workspaceId: 1, contextId: 1, visit: 'benchmark', calls, number: 1, timeline, timelineElement: document.getElementById('timeline') });
        await until(() => report?.phase === 'open' && draws > 0, 'The map');
        if (report.rendererError) throw new Error(report.rendererError);
        api.setInspectorOpen(true);
        api.outlineShown();
        api.goLive();
        const loaded = round(performance.now() - began);
        for (let id = 1; id <= Number(params.get('repositories')); id++) statuses.set(id, { is: 'none', count: 0, version: '0' });
        await rest();
        return { loaded, repositories: report.repositoryCount, steps: report.stepCount };
    },
    rendererInfo: () => drawnWith,
    environment: () => ({ userAgent: navigator.userAgent, devicePixelRatio, width: innerWidth, height: innerHeight, visibility: document.visibilityState }),
    async following(on) { api.setFollowing(on); await rest(); return report.isFollowing; },
    /** One repository after the other gets a new list, each one every 500 ms. The first lists of a visit are no change and come before the measured part. */
    async changes(seconds, counts) {
        say(plan.map((id, i) => [id, 'save-0', counts[0][i]]));
        await until(() => plan.every(id => api.uncommitted(id, 0, 1).total > 0), 'The first lists');
        await rest();
        const every = 500 / plan.length, last = seconds * 1000 / every;
        const result = await measured(async () => {
            for (let n = 0, from = performance.now(); n < last; n++) {
                await wait(Math.max(0, from + n * every - performance.now()));
                const number = 1 + Math.floor(n / plan.length), i = n % plan.length;
                say([[plan[i], 'save-' + number, counts[number][i]]]);
            }
        });
        return Object.assign(result, { said: last, isFollowing: report.isFollowing });
    },
    /** Two seconds after the last change nothing may be drawn. */
    async idle() { await wait(2000); return measured(() => wait(10000)); },
    /** Real pointer events come from live.mjs meanwhile. */
    pointer: ms => measured(() => wait(ms)),
    /** 1,500 new files appear, get their places, and go. */
    async appearAndGo(names, count) {
        say(plan.map(id => [id, 'many-' + names, count]));
        await until(() => plan.every(id => api.uncommitted(id, 0, 1).total === count), 'The new files');
        await rest();
        say(plan.map(id => [id, 'none', 0]));
        await until(() => plan.every(id => api.uncommitted(id, 0, 1).total === 0), 'The end of the new files');
        await rest();
    },
    /** Folders and files that the map has a number for. */
    nodes: () => model.nodeCount,
    /** The same history comes as new data, as after a rewritten commit. */
    async anew() { const before = model; again++; api.load(); await until(() => model !== before, 'The new data'); await rest(1500); },
    zoom: async way => { api.zoom(way); await rest(200); }
};
window.liveReady = true;
