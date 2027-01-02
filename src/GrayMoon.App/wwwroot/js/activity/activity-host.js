// Branch Activity: runs the map in the page. It loads the data, owns the one frame loop, takes the input of the person, stores what is remembered, and tells
// .NET what the page has to show. Everything it decides is decided by the pure modules beside it, which have to be loaded before `mount` is called.
//
// The renderer is registered, not known here. One file sets
//   activity.renderer = { create(), theme(readToken, choice) }
//   create()                  a new { init(container, theme, askForFrame), place(container), resize(width, height, dpr), setLook(theme), draw(drawList, transform, stars, area), dispose() }
//   theme(readToken, choice)  whatever init and setLook take; readToken('--name') is the value of a CSS variable of the page. `choice` is { stars }: whether it is the look of the
//                             theatre mode, with stars behind the map. `shade` of that look, { inside, width }, is the soft edge beside the panel, and null in the usual look
// `draw` returns true when something is still missing in the picture and it wants to be called again in the next frame. When it
// has something to show or to report while the map is at rest, it calls `askForFrame()`. `stars` is the sky of activity-sky.js, or null for a picture without
// stars. The renderer does not know why: they are switched off, or there is less detail. After the camera the stars need some frames to get darker, and only the host asks for those.
// `container` is positioned. The renderer puts its canvas in it, `place` moves that canvas to another one, and `dispose` removes this canvas and nothing else: in the page host
// the canvas of the next map can be there already. Without a registered renderer, or when one fails, the map is not drawn and the report says why (`rendererError`); the outline and
// the details go on.
//
// The stage is always the free area: the camera, the names, the minimap and the author know no other size. In the usual look the canvas is in it, and `area` is null. In the theatre
// mode the canvas is as large as the panel and the map together, or on the full page as all below the top bar, and `resize` gets that size. `area` says where the stage is in it, in CSS pixels
// with y from the top: { x, y, width, height, clip: { left, top, right, bottom }, free }. The marks are drawn in `clip` only, and `free` is the left edge of the free area
// beside the panel; 0 when no panel is beside it.
//
// mount(root, options) returns what BranchActivityView.razor.cs calls. `options`:
//   workspaceId, contextId
//   visit             names the visit of the page: the next map of the same visit goes on with what this one learned about the machine
//   calls, number     the .NET object: OnReport(number, report), OnOpen(number, file), OnFocusSearch(number). The number
//                     names this map there, because a call can still be on its way when the map has ended
//   timeline          the module BranchActivityTimeline.razor.js, and timelineElement its element. It is outside of `root`, and its keys are those of the map
//   panelElement      the panel with the details and the outline, or nothing. It can be in `root`, or outside of it beside the map: then the element around both can have "space" and "handle"
//   viewButtonsElement  the buttons of the view, or nothing. They lie over the map and over what covers it, in an element around both. Their fade is that of the tools of the map, and while
//                     the map is covered a movement anywhere in that element shows them. They get the same marks as the stage and `root`, and only the theatre mode lets them fade, over the map only
//   isCovered         the map begins covered, see setCovered
//   pageSpace         the element that can hold the canvas on the full page, or nothing. It is not in `root`, and the next map uses it too: the host never empties it
// Elements of the view have data-activity="...": stage, canvas, author, minimap (with map and window in it), progress and progressText. What is in them is
// written here and never rendered by Blazor. A list with data-activity-keys handles the keys of LIST_KEYS itself. The element "tools" with the buttons of the
// map comes and goes with the page, so it is never kept. While these buttons are faded, the stage has the mark data-activity-tools-faded; without it they are visible.
// The minimap has the mark data-activity-preview-faded there in the same way, and "hidden" itself while nobody needs it.
// "space" can hold the canvas behind the panel and the map; without it there is no theatre look. "handle" is the splitter, and like the panel only listened to.
// `root` has the mark data-activity-theatre while the theatre mode is chosen and the map loads, and then while the picture has that look, also while the page hides the map. It has the mark data-activity-panel-used while the person scrolls or touches the panel or drags the
// splitter. It has the mark data-activity-opened from the mount on. Before it the document has the mark data-activity-sky when the theatre mode is chosen, so the place of the map
// is dark before there is a map. The class branch-activity--expanded of `root` says that the map has the full page.
//
// .NET hears of discrete events only. A report is the whole state and not a difference, one is under way at a time, and one that says nothing new is not
// sent. While the playback runs, the commit in it follows at most once in REPORT_MS; the timeline shows every step without .NET.
//
// Time: everything that moves gets `clock()`, never the time stamp of a frame, so that commands and frames count on one clock. Only watchFrames takes the
// time stamps: a callback can come late, and the next one in time again.
//
// remembered(workspaceId, contextId) is for the page around the view, also while no view is mounted.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const PARALLEL = 4, MOST_RESTARTS = 5; // requests at a time; how often a generation can be gone while its pieces are read
    const FIRST_SLICE_MS = 12, NEXT_SLICE_MS = 6; // of the layout, before there is a picture and behind one
    const REPORT_MS = 500, SAVE_MS = 800, AUTHOR_SIGNS = 60;
    const CLICK_PX = 4, DOUBLE_MS = 400, PAN_PX = 60, KEY_ZOOM = 1.25;
    const MOST_RESULTS = 100, MOST_NAME = 300, MOST_ROWS = 200;
    const WATCH_MS = 2000, SLOW_MS = 24, EMPTY_FRAMES = 4, EMPTY_EVERY = 6, ASK_AGAIN_MS = 60000; // see watchFrames
    const LOOK_MS = 700; // the camera is there so long before it goes on, when the way allows it: then the circles are seen
    const RECENT_MS = 20000, BETWEEN_MOVES_MS = 4000; // files that were saved so shortly ago are looked at together; the time between two moves for them
    const NARROW_MS = 8000; // so long after the last new place the camera comes nearer again
    const TIMELINE_KEYS = [' ', '[', ']', 'Home', 'End', 'l']; // those that work while the map is covered
    const FREE_KEYS = ['[', ']', 'l']; // those of them that nothing else in the page needs, except a text
    const FRESH_MS = 60000, FALL_STEP_MS = 5000; // so long a changed file has its ring and name in Live; then those of some seconds lose them together
    const HAND_MS = 3000, KEPT_TARGETS = 3, ROOM = 20; // see followOutline
    const LIST_MS = 3000; // so long the clean look waits for the list of the first uncommitted files
    const SHOW_MS = 3000; // so long the buttons of the map and the minimap stay after the last use, see activity-fade.js
    const CALM_MS = 30000, MOST_CALM_MS = 480000, AGAIN_MS = 10000; // see judge
    const STOP_MS = 250; // see isStop
    const USED_MS = 250; // so long after a scroll, a touch or a drag of the splitter the panel is still in use, see onPanelScroll
    const GONE = new Error('The generation is gone.');
    const PRESS_KEYS = ['Enter', ' '];
    const LIST_KEYS = ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End', 'PageUp', 'PageDown', 'Enter', ' '];
    // The dialogs of the App (.modal.show), its other ones (the image of a document, the error that needs a reload, the lost connection), the overlay of a job, menus.
    const OVER_THE_PAGE = '.modal.show, [aria-modal="true"], dialog[open], .loading-overlay.show, .dropdown-menu.show, [role="menu"]';
    const FIELDS = 'input, select, textarea, [contenteditable], [role="textbox"], .monaco-editor';
    const INTERACTIVE = FIELDS + ', button, a, summary';
    const TOOLS = '[data-activity="tools"]', TOOLS_FADED = 'data-activity-tools-faded';
    const PREVIEW = '[data-activity="minimap"]', PREVIEW_FADED = 'data-activity-preview-faded';
    const THEATRE = 'data-activity-theatre', PANEL_USED = 'data-activity-panel-used', EXPANDED = 'branch-activity--expanded';
    const SVG = 'http://www.w3.org/2000/svg';

    function clock() { return window.performance.now(); }
    function storage() { return window.localStorage; }
    /** Text from Git as it can be shown. */
    function clean(text, most) { return activity.scene.displayText(text || '', most || MOST_NAME); }
    /** Seconds since 1970 in the time zone of the person; '' when there is no such date. The App can run in another one. */
    function whenOf(seconds) {
        const date = new Date(seconds * 1000);
        return seconds === null || Number.isNaN(date.getTime()) ? '' : date.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
    }

    /** As BranchActivityText.Count. */

    let machine = null; // what the maps of this visit of the page know about its speed
    let unkeptTheatre = null; // whether the theatre mode is on, when the browser did not keep that choice; null when it did. Every map that opens in this page goes on with it

    /**
     * last: the time of the frame before. least, before: the shortest gap, now and when the last two seconds ended. frames, since: the gaps of these two
     * seconds and their sum. hasStopped: one long gap of them was left out. empty: while the screen is asked for its pace. isKnown: it was asked just before
     * these two seconds. sinceAsked: the movement since then, quickest: the shortest gap of the two seconds that led to it. isReduced: there is less detail.
     * calm: the movement since a slow time, by hand too, calmNeeded: how much brings the detail back. sinceBack: the movement since it came back.
     */
    function newMachine(visit) {
        return { visit: visit, last: null, least: Infinity, before: Infinity, frames: [], since: 0, hasStopped: false, empty: null, isKnown: false, sinceAsked: Infinity, quickest: 0, isReduced: false, calm: 0, calmNeeded: CALM_MS, sinceBack: Infinity };
    }

    function mount(root, options) {
        const M = activity.model, L = activity.layout, S = activity.scene, C = activity.camera, Mo = activity.moment, P = activity.playback, State = activity.state, Sound = activity.sound, Sky = activity.sky;
        if (!options.timelineElement) throw new Error('The map needs the element of its timeline (timelineElement): without it nothing can be played. Mount it when the timeline is in the page.');
        const page = root.ownerDocument, base = 'api/workspaces/' + options.workspaceId + '/contexts/' + options.contextId + '/activity/';
        const parts = {}, viewButtons = options.viewButtonsElement || null;
        ['stage', 'canvas', 'author', 'minimap', 'map', 'window', 'progress', 'progressText'].forEach(function (name) { parts[name] = root.querySelector('[data-activity="' + name + '"]'); });
        parts.panel = options.panelElement || null;
        const isPanelOutside = parts.panel !== null && !root.contains(parts.panel), around = isPanelOutside ? parts.panel.parentElement : root;
        ['space', 'handle'].forEach(function (name) { parts[name] = around.querySelector('[data-activity="' + name + '"]'); });
        /** The page draws the panel in the look of the map, wherever it is. */
        function mark(name, on) { [root, isPanelOutside ? parts.panel : null, viewButtons].forEach(function (part) { if (part) part.toggleAttribute(name, on); }); }
        const surfaces = [root, options.timelineElement, parts.panel].filter(Boolean); // all that belongs to this map in the page
        const stage = parts.stage, motion = window.matchMedia('(prefers-reduced-motion: reduce)');
        const main = root.closest('main'), article = root.closest('article'), pageSpace = main && options.pageSpace || null; // the full page is all of `main` from the top of `article` on
        const removals = [], timers = new Set(), requests = new Map(), waiters = [], readers = [];
        const store = State.open(storage, options.workspaceId, options.contextId);

        let disposed = false, shown = true, isMapCovered = options.isCovered === true, isStillDue = false, isAimLate = false; // isAimLate: the playback has shown something while the map was covered
        const inSight = new Set([root, options.timelineElement]); // of the map and its timeline, those that are on the screen. Both, until the browser says otherwise
        let state = store.state, isSaveDue = false, storageProblem = store.problem, droppedPins = 0, unsavedPins = 0, unsavedPlaces = 0, sideCommit = null; // { repositoryId, merge, sha }: see showSideCommit
        let model = null, layout = null, scene = null; // null until the first data is open
        let moment = null, placed = null; // placed: the places that are shown, those of `moment` at a commit and `layout` at Now. What is stored is always the layout
        let phase = 'loading', error = null, loadError = null, notice = null;
        let shareRead = 0; // of the first histories: the most that was shown
        let loading = null, needsLoad = false, isMakingUp = false; // the next new data is what came while the page was hidden
        let isBehind = false, away = 0; // the same for the sound, but also after a read that failed, until one does not; how often the page was hidden
        let renderer = null, rendererError = null, size = null, frameRequest = 0, mustDraw = true, drawn = null, hadPulses = false, isMovedByHand = false;
        let ticking = false, tickAgain = false, statusRevision = -1, showsPending = false, wasArrived = false, reportedAt = -Infinity;
        let selectedAt = null, selected = -1; // what was chosen, by path; and its node, -1 while it is not in the data
        let missing = null; // the file that was chosen and has no place, { repositoryId, path }: what is selected is its folder or its repository
        // commit: see ofCommit. shut: the folders that the person closed in that tree, where all are open.
        const outline = { open: new Set(), version: 0, rows: null, key: '', commit: null, shut: new Set() };
        // The outline goes with the camera, see followOutline. steps: what the camera was given last. current: see currentNodes. done, at: what was followed last, and
        // when. auto: the folders this opened, with the number of the last target that needed them; shut: the ones the person closed since following began.
        // handAt: when a hand was in the list. isChosen: it goes to what the person selected, see showInOutline.
        const trail = {
            isOn: false, isChosen: false, steps: null, current: null, done: '', at: -Infinity, number: 0, row: -1, isCommits: false, auto: new Map(), shut: new Set(),
            handAt: -Infinity, handX: NaN, handY: NaN, isOnBar: false, isWaiting: false
        };
        let query = newQuery();
        let isClean = false; // the page knows that nothing is uncommitted: a count of 0 alone does not say so
        let keptLook = null; // the timer of the clean look that stays until the first list is here, see keepLook
        let isCleanPlayed = false; // the newest data arrived in the clean look, so that its commits are played in it
        const pending = new Map();
        let uncommitted = State.noPending(); // the status and the list of every repository
        let isFindLate = false;
        // What was saved last, by repository id and path: { id, path, at, isNew, number }. The playback or a save moved the camera at `movedAt`.
        const saves = new Map();
        // A save waits until the camera went to it. What the person does drops all up to `dropped`. Nothing else says that one waits.
        let movedAt = -Infinity, isLooking = false, wentTo = 0, dropped = 0, newest = 0;
        // wantsFrame: the camera goes to all that is live next, whenever it was saved. saveFrame: where it went for a save, { bounds, layout, at }, at: when the last new place was added.
        let wantsFrame = false, saveFrame = null;
        // The files that were changed just now, by repository id and path: { id, path, at, isCommitted }. fallsAt: when the first ones lose their ring, wakesAt: when a ring of a save begins that waits.
        const fresh = new Map();
        let waitingNumber = 0; // of the large commits whose history is not here yet
        let fallsAt = Infinity, wakesAt = Infinity, isMeasured = false;
        let edits = { model: null, key: [], files: new Map(), counts: new Map(), states: new Map() }; // the uncommitted files by node, for the outline and the details
        // hold: the camera and the outline stay at the selected file, and neither the work of an agent nor a new commit moves them. Only with a camera that follows. missed: the
        // commits that came in Live meanwhile, { repositoryId, sha }. isWalking: the person goes from file to file, which holds each of them. walk: the uncommitted files of that
        // way, { list: [{ key, repositoryId, path }], at, isIn }, see M.walk, and start: the newest commit when it came there; null as long as it was only at the
        // commits. walkedAt: the commit of the last press, { repositoryId, sha }.
        let hold = false, missed = [], isWalking = false, walk = null, walkedAt = null;
        let described = null; // the selection of the last report, see describeSelection
        const uncommittedFiles = new Map(), listing = new Set(); // what of the lists is shown, by repository id; the repositories whose list is on its way
        let asked = null; // the file that the page waits for until the list of its repository is here: { id, path, answer }
        const pointers = new Map();
        let miniPointer = null, pointer = null, hovered = -1, drawnFade = 1, gesture = null, lastClick = null, unnamed = '', timeline = null, isSending = false, isNoted = false, isNoting = false, sent = '';
        const watch = machine = machine && machine.visit === options.visit ? machine : newMachine(options.visit);
        restWatch();
        const mini = { revision: -1, hidden: true }; // the revision of the places that are drawn, and not the places: hidden it would hold old ones with their model

        const playback = P.create({ speed: state.speed, reducedMotion: motion.matches });
        const camera = C.create({ reducedMotion: motion.matches });
        // Settings chooses the theme. This map keeps the one it begins with.
        const sound = Sound.create({ isOn: State.hasSound(storage), tuning: Sound.tuningOf(Sound.themeOf(State.soundThemeOf(storage))), changed: note });
        const sky = Sky.create();
        let isTheatreOn = unkeptTheatre ?? State.hasTheatre(storage), look = null, isTheatreLook = false; // the choice, and the look that the renderer has
        // holder: the element with the canvas. space: the size of the canvas, given: the one that the renderer has, with its pixel ratio. area: see above, null in the usual look.
        // reach: how far the map goes on below the panel, { left }, or nothing. isMarked: the page has the theatre look.
        let holder = null, space = null, given = null, area = null, reach, isSpaceOld = true, isExpanded = root.classList.contains(EXPANDED), isMarked = false;
        const heard = []; // what the playback answered and the sound does not know yet: { model, result, status, now, isSilent }. Empty while the sound is off
        let madeUp = null, stateBefore = ''; // the data that was made up for: what it brings in Live was not made just now. The state of the playback a tick ago
        let isFirstArriving = false; // the first commits of an empty map came while it was open, and are played: the person is at Now and works there
        let firstCommits = null; // the data with the first commits of a branch, made while the map was open: at the first visit they are played as a story, and are heard as what they are

        function listen(target, type, handler, how) {
            target.addEventListener(type, handler, how);
            removals.push(function () { target.removeEventListener(type, handler, how); });
        }
        function later(act, ms) {
            const timer = window.setTimeout(function () { timers.delete(timer); act(); }, ms);
            timers.add(timer);
            return timer;
        }
        function cancel(timer) { window.clearTimeout(timer); timers.delete(timer); }
        // The buttons of the map. What uses them holds them: 'hover', 'focus', and 'press' and 'touch' of each pointer.
        const tools = activity.fade.create({ showMs: SHOW_MS, clock: clock, later: later, cancel: cancel, write: markTools });
        function markTools(isShown) { [stage, viewButtons].forEach(function (part) { if (part) part.toggleAttribute(TOOLS_FADED, !isShown); }); }
        removals.push(function () { markTools(true); });
        // The minimap, for whom the person moves the map by hand. It is held by 'hover', by 'drag' in it, and by 'pan' while the map is dragged. It begins faded.
        const preview = activity.fade.create({ showMs: SHOW_MS, clock: clock, later: later, cancel: cancel, write: function (isShown) { stage.toggleAttribute(PREVIEW_FADED, !isShown); } });
        stage.toggleAttribute(PREVIEW_FADED, true);
        removals.push(function () { stage.toggleAttribute(PREVIEW_FADED, false); });
        // The panel is in use: the person scrolls or touches it, or drags the splitter, which holds it as 'drag' of the pointer. The page shows its scrollbar and the splitter then.
        const bars = activity.fade.create({ showMs: USED_MS, clock: clock, later: later, cancel: cancel, write: function (isShown) { mark(PANEL_USED, isShown); } });
        removals.push(function () { mark(PANEL_USED, false); });
        let handedAt = -Infinity, ownScroll = null; // the last input in the panel, or scroll of the person; the list that the host scrolls itself, until that ends
        let wasFollowing = false; // what the minimap knows of it, see showMinimap
        let cursor = null, seenAt = null; // where the cursor was last, on the map and in the element around it

        function pause() { return new Promise(function (resolve) { later(resolve, 0); }); }
        /** The map works: it loads, plays and reports. */
        function isVisible() { return shown && inSight.size > 0 && !page.hidden; }
        /** The person sees the map itself, and not only its timeline and the panel. */
        function isDrawn() { return isVisible() && !isMapCovered; }

        // To .NET.

        /** True when it arrived. Without a circuit there is nobody to tell; the browser keeps what it has, and the next occasion sends it again. */
        async function call(name, value) {
            try {
                await (value === undefined ? options.calls.invokeMethodAsync(name, options.number) : options.calls.invokeMethodAsync(name, options.number, value));
                return true;
            } catch (e) {
                if (!disposed) window.console.warn('Branch Activity could not reach the page: ' + e.message);
                return false;
            }
        }

        /** There is something new to show. Everything that happens in this turn is one report. */
        function note() {
            if (disposed) return;
            isNoted = true;
            if (!isSending) { isSending = true; Promise.resolve().then(send); }
        }

        async function send() {
            while (isNoted && !disposed) {
                isNoted = false;
                reportedAt = clock();
                followOutline();
                const report = describe(), text = JSON.stringify(report);
                if (text === sent) continue;
                if (await call('OnReport', report)) sent = text;
            }
            isSending = false;
        }

        function describe() {
            const isOpen = scene !== null, position = isOpen ? model.position : 0, stop = describeStop(); // that also ends a side commit
            // It is about the commit that the person was at. Now is there whatever became of the commits.
            if (isOpen && P.status(playback).isNow && !playback.drag) notice = null;
            return {
                phase: phase, error: error, loadError: loadError, rendererError: rendererError, notice: notice,
                storageProblem: storageProblem, forgottenPins: droppedPins + unsavedPins, forgottenPlaces: unsavedPlaces, isNow: stop.isNow, stop: stop,
                repositoryCount: isOpen ? model.repoCount : 0, stepCount: isOpen ? model.stepCount : 0, playback: P.status(playback),
                isFollowing: camera.following, isHolding: hold, showsAllDependencies: state.showAllEdges, showsCommit: state.showsCommit,
                moment: isOpen && position > 0 ? commitRow(position - 1) : null, sideCommit: sideCommit ? sideRow() : null,
                selection: isOpen ? describeSelection() : null,
                overview: isOpen ? describeAll() : null,
                search: describeSearch(),
                isSoundOn: sound.isOn, soundProblem: Sound.problemOf(sound),
                isTheatreOn: isTheatreOn, theatreProblem: problemOfTheatre(),
                outlineVersion: isOpen ? [model.generation, arrived() ? 'now' : position, model.nodeCount, outline.version, keyOfCommit()].join('/') : '', outlineCommit: isOpen ? keyOfCommit() : '',
                hasUncommitted: hasUncommitted(),
                canNextFile: isOpen && walked(M.canWalk, 1), canPreviousFile: isOpen && walked(M.canWalk, -1),
                outlineFollow: isOpen && (trail.isOn || trail.isChosen) && trail.row >= 0 && listOfOutline() ? { number: trail.number, row: trail.row, isCommits: trail.isCommits, isSelection: trail.isChosen } : null
            };
        }

        /**
         * Where the timeline is, for the page. isPlaying: it does not rest there. That is also the way to new commits, and a scrubber that is held, and not Live alone. moment:
         * the commit, as the page opens it, also while commits are played; null at Now, on the way to new commits, at the start and under a held scrubber. At a merge it can be one of the commits that it brought in, which is no step.
         */
        function describeStop() {
            if (!scene) return { isNow: false, arrived: false, isPlaying: false, moment: null };
            const status = P.status(playback), isPlaying = status.state === 'Playing' || isCatchingUp() || playback.drag !== null, s = model.position - 1;
            // A story that began with the map is read as a replay is. Commits that arrive take nothing from the one who works at Now.
            const isNow = status.isNow && (status.state !== 'Playing' || isFirstArriving), isAtCommit = !isNow && playback.drag === null && s >= 0;
            if (sideCommit && !(isAtCommit && !isPlaying && model.manifest.repositories[model.stepRepo[s]].id === sideCommit.repositoryId && model.stepSha[s] === sideCommit.merge)) sideCommit = null; // the person went on
            return {
                isNow: isNow, arrived: arrived(), isPlaying: isPlaying,
                moment: !isAtCommit ? null : {
                    generation: sideCommit ? null : model.generation, stepIndex: sideCommit ? null : s, repositoryId: model.manifest.repositories[model.stepRepo[s]].id, sha: sideCommit ? sideCommit.sha : model.stepSha[s],
                    path: null, comparison: state.showsCommit ? 'commit' : 'branch'
                }
            };
        }

        /** What the button cannot show by itself; '' when there is nothing. */
        function problemOfTheatre() {
            if (isTheatreOn && watch.isReduced) return 'No stars while the map draws less detail.';
            return unkeptTheatre === null ? '' : 'This browser does not keep the choice.';
        }

        function commitRow(step) {
            const repository = model.manifest.repositories[model.stepRepo[step]], flags = model.stepFlags[step];
            return {
                position: step + 1, repositoryId: repository.id, repository: clean(repository.name), sha: model.stepSha[step], subject: clean(model.stepSubject[step], 1000),
                author: clean(model.authors[model.stepAuthor[step]]), when: whenOf(model.stepCommittedAt[step]), isMerge: (flags & 1) !== 0, isIntegration: (flags & 2) !== 0,
                fileCount: model.stepEventCount[step], sideCount: model.stepSideCount[step], mergedBySha: null, isCurrent: step + 1 === model.position && !arrived(), isAhead: step >= model.position,
                isNew: playback.unseen.has(step)
            };
        }

        /** The merged commit that the page shows, at the position of its merge. */
        function sideRow() {
            const c = sideCommit.commit;
            return Object.assign(commitRow(model.position - 1), {
                sha: c.sha, subject: clean(c.subject, 1000), author: clean(c.author), when: whenOf(c.committedAt), isMerge: (c.flags & 1) !== 0, isIntegration: false, fileCount: c.fileCount,
                sideCount: 0, mergedBySha: sideCommit.merge, isNew: false
            });
        }

        function kindOf(node) { return node < model.repoCount ? 'Repository' : model.isFile[node] ? 'File' : 'Folder'; }
        function keyOf(repositoryId, path) { return repositoryId + '/' + path; }
        function placeOfKey(key) { const end = key.indexOf('/'); return { repositoryId: Number(key.slice(0, end)), path: key.slice(end + 1) }; }
        function placeOf(node) { return { repositoryId: model.manifest.repositories[model.repoOf[node]].id, path: M.pathOf(model, node) }; }
        function totalsOf(node) { return Array.from(model.totals.subarray(node * M.NETS, node * M.NETS + M.NETS)); }

        /** A file that was never committed is not on the map at an earlier moment. It stays the choice of the person, and is there again at the end. */
        function describeSelection() {
            if (selected < 0) return null;
            const isThere = !M.isSilent(model, selected), key = keyOfNode(selected);
            // Commits that arrived are played: it is there again in a moment, and what is said about it stays.
            if (!isThere && isCatchingUp() && described && described.key === key) return described.selection;
            described = { key: key, selection: Object.assign(describeNode(selected), { isThere: isThere, isShownAtNow: !isThere && model.position === model.stepCount }) };
            return described.selection;
        }

        function describeNode(node) {
            const r = model.repoOf[node], repository = model.manifest.repositories[r], at = placeOf(node), kind = kindOf(node);
            return {
                kind: kind, repositoryId: at.repositoryId, repository: clean(repository.name), path: at.path, title: clean(node < model.repoCount ? repository.name : at.path, 4096),
                net: model.net[node], sign: model.sign[node], changeCount: kind === 'File' ? model.count[node] : model.events[node], totals: totalsOf(node),
                uncommitted: kind === 'File' ? null : uncommittedAt(node), uncommittedFile: isUncommitted(node) && edits.files.has(node) ? uncommittedRow({ repository: r, file: edits.files.get(node) }) : null,
                isPinned: L.isPinned(layout, node), missing: node === selected ? describeMissing() : null,
                about: node < model.repoCount ? describeRepository(r) : null
            };
        }

        /** The file that led to this folder or repository, and why it has no place: TooMany (the App does not list so many), NoHistory (that says where the folders are), or NotHere. */
        function describeMissing() {
            if (!missing) return null;
            const status = State.pendingState(uncommitted.get(missing.repositoryId)), info = model.manifest.repositories[model.repoOfId.get(missing.repositoryId)];
            return { path: missing.path, title: clean(missing.path, 4096), reason: info.state === 'Missing' || info.state === 'Loading' ? 'NoHistory' : status === 'TooMany' ? 'TooMany' : 'NotHere' };
        }

        /** The map shows Now: nothing is on the way there, and the scrubber is not held over a commit. Only then uncommitted changes are about what is shown, with Live on and off. */
        function arrived() { return scene !== null && P.arrived(playback); }

        /** Live is on, at Now or on the way there: what happens now moves the map. Not while the scrubber is held over a commit. */
        function isLive() { return scene !== null && P.status(playback).live && (arrived() || isCatchingUp()); }

        /** Live, and commits that arrived are still played. */
        function isCatchingUp() { const status = P.status(playback); return status.state === 'Live' && !status.atEnd && playback.drag === null; }

        function describeRepository(r) {
            const info = model.manifest.repositories[r], isLive = arrived();
            return {
                repositoryId: info.id, name: clean(info.name), state: info.state, coverage: info.coverage || null, policy: info.policy || null, reason: clean(info.reason, 1000) || null, error: clean(info.error, 1000) || null,
                branch: clean(info.branch) || null, parentRef: clean((info.parentRef || '').replace(/^refs\/(remotes|heads)\//, '')) || null, isParentDetected: info.parentSource === 'DetectedDefault',
                isReference: !!info.isReference, level: info.level === undefined ? null : info.level,
                dependsOn: info.dependsOn.filter(function (id) { return model.repoOfId.has(id); }).map(function (id) { return clean(model.name[model.repoOfId.get(id)]); }),
                commitsShown: model.vector[r], commitCount: info.spineCount, sideCount: info.sideCount,
                // Uncommitted changes are about now, never about an earlier moment.
                isLive: isLive, pendingCount: isLive && pending.has(info.id) ? pending.get(info.id) : null
            };
        }

        /** The history is known, and this branch has no commit in it. */
        function hasNoCommits(info) { return info.state === 'Ready' && (info.coverage === 'InParent' || (info.coverage === 'Complete' && info.spineCount === 0)); }

        function nameOf(r) { return { repositoryId: model.manifest.repositories[r].id, name: clean(model.name[r]) }; }

        function describeAll() {
            const totals = new Array(M.NETS).fill(0), notes = [], withoutCommits = [], isLive = arrived();
            for (let r = 0; r < model.repoCount; r++) {
                totalsOf(r).forEach(function (n, i) { totals[i] += n; });
                const info = model.manifest.repositories[r];
                if (hasNoCommits(info)) withoutCommits.push(Object.assign(nameOf(r), { pendingCount: isLive && pending.has(info.id) ? pending.get(info.id) : null }));
                else if (info.state !== 'Ready' || info.coverage !== 'Complete') notes.push(describeRepository(r));
            }
            return {
                totals: totals, uncommitted: describeUncommitted(), notes: notes, withoutCommits: withoutCommits, failedCount: notes.filter(function (n) { return n.state === 'Failed'; }).length,
                overlaps: layout.lastSettle.overlaps.map(function (pair) { return pair.map(function (id) { return clean(model.name[model.repoOfId.get(id)]); }); }),
                unnamed: scene.list.unnamed.map(nameOf)
            };
        }

        /** All of them in short, and the repositories whose files cannot be listed. Null at an earlier moment. */
        function describeUncommitted() {
            if (!arrived() || edits.model !== model) return null;
            const all = { count: 0, tooMany: [], unknown: [] };
            for (let r = 0; r < model.repoCount; r++) {
                const at = uncommittedAt(r);
                if (!at) continue;
                all.count += at.count;
                if (at.state !== 'Known') all[at.state === 'TooMany' ? 'tooMany' : 'unknown'].push(Object.assign(nameOf(r), { pendingCount: at.count > 0 ? at.count : null }));
            }
            return all;
        }

        // The data.

        function isCurrent(job) { return !disposed && loading === job; }

        /** One piece of work with the data at a time. A new one ends the one before it, and what that one wanted to load is loaded after it. */
        async function run(act) {
            const before = loading, job = loading = { controller: new AbortController(), again: before !== null };
            if (before) before.controller.abort();
            try {
                await act(job);
            } catch (e) {
                if (!isCurrent(job)) return; // it was ended, and what it says is about nothing
                job.controller.abort(); // the other requests of a piece that failed
                failed(e);
                isMakingUp = false;
            }
            if (!isCurrent(job)) return;
            loading = null;
            if (job.again) load(); else note();
            if (!loading && !needsLoad) readers.splice(0).forEach(function (resolve) { resolve(); });
        }

        /** Reads what the App has now. While that is under way it is done once more afterwards: the answer can be older than the reason to ask. */
        function load() {
            if (disposed) return;
            if (loading) { loading.again = true; return; }
            if (!isVisible()) { needsLoad = true; return; }
            needsLoad = false;
            run(async function (job) {
                const since = away;
                job.isReading = true;
                await read(job);
                // One from before the view was hidden can be followed by another, for what came meanwhile.
                if (isCurrent(job) && (since === away || !job.again)) isMakingUp = isBehind = false;
            });
        }

        function failed(e) {
            const text = e && e.message ? e.message : 'Unknown error';
            if (scene) loadError = text; else { phase = 'failed'; error = text; }
        }

        function setPhase(next) {
            const opens = next === 'open' && phase !== 'open';
            phase = next;
            if (next !== 'failed') error = null;
            if (opens) { syncFocus(); tools.reveal(); } // the page brings the buttons now
            note();
        }

        async function ask(job, rest) {
            const signal = job.controller.signal; // the job gets another one when its generation is gone
            let response;
            try { response = await window.fetch(base + rest, { signal: signal, headers: { Accept: 'application/json' } }); } catch (e) {
                if (!signal.aborted) window.console.warn('Branch Activity: ' + e.message);
                throw new Error('GrayMoon did not answer.');
            }
            if (response.status === 409) throw GONE;
            if (response.ok) return response.json();
            let detail = '';
            try { detail = (await response.json()).detail || ''; } catch (e) { detail = ''; }
            const problem = new Error(detail || 'The App answered with status ' + response.status + '.');
            problem.status = response.status;
            throw problem;
        }

        /** As in activity-state.js: the first answer about its history is on its way. */
        function isAwaited(repository) { return (repository.state === 'Missing' || repository.state === 'Loading') && !repository.coverage; }

        async function read(job) {
            if (!scene && phase !== 'waiting') { setPhase('loading'); showProgress(0, 'Loading the history...'); }
            for (let restarts = 0; ; restarts++) {
                let manifest;
                try { manifest = await ask(job, 'manifest'); } catch (e) {
                    if (!isCurrent(job)) throw e;
                    if (e === GONE && restarts < MOST_RESTARTS) continue;
                    if (e === GONE) throw new Error('The histories change faster than they can be loaded.');
                    if (e.status !== 404) throw e;
                    setPhase('gone');
                    return;
                }
                if (!isCurrent(job)) return;
                loadError = null;
                if (scene && isSameData(manifest)) { describeAgain(manifest); return; }
                if (!scene && manifest.repositories.length === 0) { setPhase('empty'); return; }
                const isEarly = !scene && manifest.repositories.some(isAwaited);
                if (isEarly || phase === 'waiting' && manifest.repositories.length > 0) showReading(manifest); // also when it is over, until the first piece is here
                if (isEarly) { setPhase('waiting'); return; }
                if (!scene && phase !== 'loading') setPhase('loading');
                const next = await readPieces(job, manifest);
                if (!isCurrent(job)) return;
                if (next) { await arrange(job, next, scene ? null : state.layout, layout); return; }
                if (restarts >= MOST_RESTARTS) throw new Error('The histories change faster than they can be loaded.');
            }
        }

        /** The complete model, or null when its generation is gone. A damaged piece throws, and the model with it is dropped. */
        async function readPieces(job, manifest) {
            const next = M.create(manifest), wanted = [], generation = encodeURIComponent(manifest.projectionGeneration);
            for (let i = 0; i < manifest.pathPageCount; i++) wanted.push(['paths/' + generation + '/' + i, M.addPathPage]);
            for (let i = 0; i < manifest.chunkCount; i++) wanted.push(['chunks/' + generation + '/' + i, M.addChunk]);
            let at = 0, done = 0, isOver = false;
            async function lane() {
                while (at < wanted.length && !isOver) {
                    const item = wanted[at++];
                    try {
                        const piece = await ask(job, item[0]);
                        if (isOver || !isCurrent(job)) return;
                        if (item[1](next, piece) === 'refused') throw GONE;
                    } catch (e) { isOver = true; throw e; }
                    showProgress(0.7 * ++done / wanted.length, 'Loading the history...');
                }
            }
            const lanes = [];
            for (let i = 0; i < PARALLEL; i++) lanes.push(lane());
            try { await Promise.all(lanes); } catch (e) {
                if (!isCurrent(job)) throw e;
                job.controller.abort();
                job.controller = new AbortController();
                if (e === GONE) return null;
                throw e;
            }
            if (isCurrent(job) && !M.isComplete(next)) throw new Error('The activity data is not complete.');
            return next;
        }

        /** Makes the layout in slices, never while something is held, and shows it in the turn in which it is done. */
        async function arrange(job, next, snapshot, previous) {
            const work = previous ? L.begin(next, null, previous) : L.begin(next, snapshot), slice = scene ? NEXT_SLICE_MS : FIRST_SLICE_MS;
            for (; ;) {
                await whenFree();
                if (!isCurrent(job)) return;
                const until = clock() + slice;
                if (L.advance(work, function () { return clock() >= until; })) break;
                showProgress(0.7 + 0.3 * work.share, 'Arranging the map...');
                await pause();
            }
            if (scene) replace(next, work.layout); else open(next, work.layout);
        }

        function open(next, places) {
            const begun = State.begin(state, next);
            if (!begun) throw new Error('The map cannot begin with this data.');
            P.open(playback, next, begun.how);
            hearStory(true); // one that begins by itself, or that was left while it played
            state = begun.state;
            if (begun.notice) notice = begun.notice;
            model = next;
            layout = places;
            moment = Mo.create(layout);
            M.seek(model, playback.position);
            placed = findPlaced();
            scene = S.create(model, placed);
            S.set(scene, { reducedDetail: watch.isReduced, reducedMotion: motion.matches });
            if (size) S.resize(scene, size.width, size.height); // how far the marks go is measured with the first frame
            camera.following = state.followCamera;
            if (state.camera) C.restore(camera, state.camera, state.followCamera);
            state.outlineOpen.forEach(function (e) { outline.open.add(keyOf(e.repositoryId, e.path)); });
            state.outlineShut.forEach(function (e) { outline.shut.add(keyOf(e.repositoryId, e.path)); });
            selectedAt = state.selected;
            hold = isReopened = state.isHolding && camera.following && selectedAt !== null;
            if (hold) C.stay(camera);
            // New since the last visit, and played now.
            if (hold && begun.how.live && begun.how.position >= 0) for (let s = begun.how.position; s < model.stepCount; s++) missed.push(commitAt(s));
            setPhase('open');
            begin();
            saveNow(); // what is there at the first visit was seen, also when the page is left in the next moment
        }

        function replace(next, places) {
            const wasClean = isClean && hasCleanLook(), isNewData = next !== model, lit = litIn(next), wasAlone = isAlone(), wasLive = isLive(), known = new Map(uncommittedFiles), arrived = [], large = [];
            let news = []; // the commits that came while a file is held
            keepRings();
            hovered = -1;
            if (isNewData) {
                const wasEmpty = model.stepCount === 0, moved = P.adopt(playback, next);
                if (!moved) throw new Error('New data arrived while the position was held.'); // whenFree waits for the end of a drag
                // A map can open before the histories were read. Their story is the one of a first visit.
                if (wasEmpty) isFirstArriving = moved.arrived.length > 0;
                if (wasEmpty && !isFirstArriving) hearStory(true);
                if (!moved.exact) notice = 'rewritten';
                outline.version++;
                if (hold && wasLive) news = moved.shown;
                // What is made up for was not made just now.
                madeUp = isBehind ? next : null;
                firstCommits = wasLive && !isBehind && P.status(playback).state === 'Playing' && moved.arrived.length === next.stepCount ? next : null;
                if (wasLive && !isMakingUp) moved.shown.forEach(function (s) {
                    const id = next.manifest.repositories[next.stepRepo[s]].id, paths = [];
                    for (let e = next.stepFirstEvent[s]; e < next.stepFirstEvent[s + 1]; e++) paths.push(M.pathOf(next, next.eventNode[e]));
                    if (isLarge(paths)) large.push({ id: id, paths: paths, sha: next.stepSha[s] }); else paths.forEach(function (path) { arrived.push({ id: id, path: path }); });
                });
            }
            if (isNewData) isCleanPlayed = wasClean && isCatchingUp();
            model = next;
            layout = places;
            moment = Mo.create(layout);
            if (isNewData) query.nodes = []; // numbers of the data before; the search runs again
            if (isNewData) endTakenBack();
            news.forEach(function (s) { missed.push(commitAt(s)); });
            mini.revision = -1;
            findFiles();
            placeFiles();
            // What was bright stays so, and the other files of the commits that arrived in Live come out of the dark.
            const others = arrived.filter(function (f) { const had = known.get(f.id); if (!had || !had.files.has(f.path)) return true; addFresh(f.id, f.path, true); return false; });
            S.replace(scene, model, layout, Object.assign({ lit: lit, isAlone: wasAlone, edits: uncommittedNow().edits }, liveNow()));
            others.forEach(function (f) { addFresh(f.id, f.path, true); });
            large.forEach(function (c) { addLarge(c.id, c.paths, c.sha); });
            arrived.concat(large).forEach(function (c) { endWaiting(c.id, c.paths || [c.path]); });
            setPhase(model.repoCount === 0 ? 'empty' : 'open');
            begin();
        }

        /**
         * The steps that stand out while the camera follows: those that it shows together, so that nothing goes and comes back while they are played, or else the
         * one that is shown. None before the first commit, and none at Now: there it is what is not committed. Those that arrived in Live and are played stand out whether it follows or not.
         * With "This commit" it is the shown commit, whether it follows or not.
         */
        function litSteps() {
            const at = model.position, s = trail.steps;
            if (isAlone()) return P.stepsShown(playback, at);
            if (at === 0 || arrived() || !isCatchingUp() && !camera.following) return [];
            return s && s.generation === model.generation && s.first < at && s.last >= at ? [s.first, s.last] : [at - 1, at];
        }

        /** "This commit": it stands out alone. Now and the way there in Live have their own rules. */
        function isAlone() { return state.showsCommit && !arrived() && !isCatchingUp(); }

        /** The same steps in newer data, or none when one of them is gone. */
        function litIn(next) {
            const lit = litSteps();
            if (next === model || lit.length === 0) return lit;
            const ends = [lit[0], lit[1] - 1].map(function (s) {
                const r = next.repoOfId.get(model.manifest.repositories[model.stepRepo[s]].id);
                return next.stepSha.findIndex(function (sha, i) { return sha === model.stepSha[s] && next.stepRepo[i] === r; });
            });
            return ends[0] < 0 || ends[1] < ends[0] ? [] : [ends[0], ends[1] + 1];
        }

        /** What is the same for the first data and for every later one. */
        function begin() {
            M.seek(model, playback.position); // the circles have the size of this moment
            goToPlaces();
            findSelected();
            S.set(scene, { showAllDependencies: state.showAllEdges, step: -1 });
            markShown(true);
            query.isStale = true;
            findUncommitted();
            askLists();
            timeline.setTrack(P.track(model));
            tick();
            tightenWhenCalm();
            save();
            wake();
        }

        function isSameData(manifest) {
            const own = model.manifest.repositories;
            return manifest.projectionGeneration === model.generation && manifest.repositories.length === own.length && manifest.repositories.every(function (r, i) { return r.id === own[i].id; });
        }

        /** The same commits with another description: states, reasons and dependencies. */
        function describeAgain(manifest) {
            manifest.repositories.forEach(function (repository, r) { model.manifest.repositories[r] = repository; });
            scene.dirty = true;
            findUncommitted(); // a history that failed is not waited for
            setPhase(phase);
            wake();
        }

        /** The node of what is selected, after the numbers of the nodes changed or entries were added. */
        function findSelected() {
            // It has a place now.
            if (missing && hasPlace(nodeAt(missing.repositoryId, missing.path))) { selectedAt = missing; missing = null; }
            selected = selectedAt ? nodeAt(selectedAt.repositoryId, selectedAt.path) : -1;
            S.set(scene, { selected: selected });
        }

        /**
         * The first histories while they are read. A repository whose read ended without commits counts too, also a failed one: else the bar would never be full. The bar is that
         * of the repositories, and the text has no numbers: a history comes as a whole, so a count of its commits would stand still at 0 until then. A repository can join or leave; the bar never goes back.
         */
        function showReading(manifest) {
            const all = manifest.repositories, over = all.filter(function (r) { return !isAwaited(r); }).length;
            shareRead = Math.max(shareRead, over / all.length);
            showProgress(shareRead, 'Loading commits...');
        }

        function showProgress(share, text) {
            if (scene) return; // the picture before it stays, and nothing covers it
            const percent = String(Math.round(share * 100));
            parts.progress.style.width = percent + '%';
            parts.progress.parentNode.setAttribute('aria-valuenow', percent);
            if (parts.progressText.textContent !== text) parts.progressText.textContent = text;
        }

        /** A request that is not a part of loading. It ends with the view. While it is under way, who asks for the same gets the same answer. */
        function askAlone(rest) {
            const known = requests.get(rest);
            if (known) return known.answer;
            const request = { controller: new AbortController(), answer: null };
            requests.set(rest, request);
            return request.answer = ask(request, rest).finally(function () { requests.delete(rest); });
        }

        /** What a request of the person says when it fails: '' or a text. */
        async function answer(act) {
            try { await act(); return ''; } catch (e) {
                if (e === GONE) { load(); return 'The history has just changed. Try again.'; }
                return disposed ? '' : e.message;
            }
        }

        // Holding: while something is dragged, nothing under the hand is replaced.

        function isHeldNode() { return gesture !== null && gesture.kind === 'node'; }
        function isHeld() { return playback.drag !== null || isHeldNode(); }
        async function whenFree() { while (isHeld() && !disposed) await new Promise(function (resolve) { waiters.push(resolve); }); }
        function free() { if (!isHeld()) waiters.splice(0).forEach(function (resolve) { resolve(); }); }

        // The playback.

        /** A command, a frame or new data: carries out what the playback answers. It can be called again from inside, when the timeline finds itself gone. */
        function tick() {
            if (!scene) return;
            if (ticking) { tickAgain = true; return; }
            ticking = true;
            try { do { tickAgain = false; step(); } while (tickAgain && scene); } finally { ticking = false; }
        }

        /** The marks of the shown commit on the map: its repository, its dependencies and its author. Now is no commit and has none. */
        function markShown(isNewData) {
            const shown = arrived() ? -1 : model.position - 1;
            if (!isNewData && shown === scene.state.step) return;
            S.set(scene, { step: shown });
            const author = shown >= 0 ? 'Git author: ' + clean(model.authors[model.stepAuthor[shown]], AUTHOR_SIGNS) : '';
            if (parts.author.textContent !== author) { parts.author.textContent = author; isMeasured = false; }
        }

        /** At a commit the circles have the size for the files up to there. At Now and on the way to it in Live it is the layout: new commits change no circle and bring it back. */
        function isWhole() { return P.arrived(playback) || isCatchingUp(); }
        function findPlaced() {
            if (isWhole()) return layout;
            const node = selectedAt ? nodeAt(selectedAt.repositoryId, selectedAt.path) : -1;
            return Mo.fit(moment, node >= 0 ? query.nodes.concat(node) : query.nodes);
        }

        /** The moment, or what is drawn without being touched yet, is another one: the circles go to their places for it. True when something does. */
        function showPlaces() {
            if (!scene || isHeldNode()) return false; // nothing moves under the hand: afterwards
            const before = placed, revision = placed.revision;
            placed = findPlaced();
            if (placed === before && placed.revision === revision) return false;
            glide(-1, true);
            return true;
        }

        function step() {
            const now = clock(), r = P.advance(playback, now), status = P.status(playback);
            if (r.changed) {
                S.dropWaiting(scene);
                M.seek(model, r.position);
            }
            const isOther = (r.changed || isWhole() !== (placed === layout)) && showPlaces(); // first: the camera goes to where everything will be
            markShown(false);
            if (r.focus) trail.steps = r.focus === 'overview' ? null : { first: r.focus.first, last: r.focus.last, generation: model.generation };
            // While a file is held the camera stays there, and only knows where following goes on.
            if (r.focus && isMapCovered) isAimLate = true;
            if (r.focus && (hold || isMapCovered)) C.expect(camera, r.focus === 'overview' ? r.focus : C.boundsFor(placed, P.focusNodes(model, r.focus)));
            else if (r.focus === 'overview') moveCamera(now, function () { C.overview(camera, now); });
            else if (r.focus) { const bounds = C.boundsFor(placed, P.focusNodes(model, r.focus)); if (bounds) moveCamera(now, function () { C.target(camera, bounds, now, timeToArrive()); }); }
            // The camera shows several commits together, and what it shows has gone on with one of them.
            else if (isOther && !r.focus && trail.steps && trail.steps.generation === model.generation && !arrived()) {
                const bounds = C.boundsFor(placed, P.focusNodes(model, trail.steps));
                if (hold || isMapCovered) C.expect(camera, bounds); else C.keep(camera, bounds, now);
            }
            // What the camera is on its way to is seen when it is there.
            // Of several steps in one frame only the last one is shown.
            const passed = new Set(r.steps.slice(0, -1));
            if (!isMapCovered) r.pulses.forEach(function (s) { if (!passed.has(s)) S.pulse(scene, s, now, camera.following && C.isMoving(camera)); });
            if (statusRevision !== P.revision(playback)) { statusRevision = P.revision(playback); setPending(); note(); }
            // Only a held scrubber gets here. .NET hears that it is not now any more, or is again, and no more of the way.
            else if (arrived() !== showsPending || hasCleanLook() !== scene.state.isClean) { setPending(); noteSoon(); }
            // From Now to the newest commit the position is the same, and the outline goes to the commit all the same.
            if (!playback.drag) {
                if (wasArrived && !arrived() && !isCatchingUp()) trail.done = '';
                if (!arrived() && !isCatchingUp()) isCleanPlayed = false; // the person left the way to Now
                wasArrived = arrived();
            }
            if (r.changed && !playback.drag) { if (P.isRunning(playback)) noteSoon(); else note(); }
            if ((r.changed && !playback.drag) || r.settled) save();
            if (r.settled) { note(); lookAtSaves(); leaveEmptyPlace(); }
            if (r.show) timeline.show(P.describe(model, r.position, r.isNow), { playing: status.isPlaying, now: now, unseen: r.unseen });
            if (status.state === 'Paused') firstCommits = null;
            const answered = model === firstCommits ? Object.assign({ isLive: true }, r) : r;
            if (sound.isOn) heard.push({ model: model, result: answered, status: status, now: now, isSilent: model === madeUp && stateBefore === 'Live' && status.state === 'Live' }); // by Next it can become Live, too
            if (status.state !== 'Playing') { firstCommits = null; isFirstArriving = false; }
            stateBefore = status.state;
        }

        /**
         * Gives the sound what the playback answered. Only where nothing comes after it, and in a frame after the next one was asked for: a mistake in the sound is
         * reported, and the map goes on. The steps of data that was replaced meanwhile are other commits now.
         */
        function hear() {
            heard.splice(0).forEach(function (h) {
                Sound.feed(sound, playback, h.model === playback.model && !h.isSilent ? h.result : Object.assign({}, h.result, { steps: [] }), h.status, placed, camera, h.now);
            });
        }
        function hearFrame(now) {
            const begun = S.begun(scene, now); // also while it is off: what began then is not told later
            if (!sound.isOn) return;
            hear();
            hearSaves(begun, now);
            Sound.move(sound, camera, now);
        }

        /** The files whose ring begins in this frame, so that the ear hears what the eye sees. */
        function hearSaves(begun, now) {
            if (begun.length === 0) return;
            const list = begun.map(function (b) { const at = placeOf(b.node), place = L.placeOf(placed, b.node); return { key: keyOf(at.repositoryId, at.path), kind: b.kind, x: place ? place.x : L.placeOf(placed, model.repoOf[b.node]).x }; });
            Sound.feed(sound, playback, { steps: [], position: playback.position, changed: false, settled: false, saves: list }, P.status(playback), placed, camera, now);
        }

        /** The story is heard from here on. Commits that arrive in Live are no story. `isByItself`: nobody pressed anything for it. */
        function hearStory(isByItself) { if (P.status(playback).state === 'Playing') Sound.start(sound, playback, isByItself === true); }

        /** A browser begins with sound only after the person did something in the page. */
        function allowSound() {
            const before = Sound.problemOf(sound);
            Sound.unlock(sound);
            if (Sound.problemOf(sound) !== before) note();
        }

        /** The time for a journey: a part of what there is until the next one is for looking. */
        function timeToArrive() { const time = P.timeToNextFocus(playback); return Math.max(time - LOOK_MS, time / 2); }

        function noteSoon() {
            if (isNoting) return;
            isNoting = true;
            later(function () { isNoting = false; note(); }, Math.max(0, REPORT_MS - (clock() - reportedAt)));
        }

        /** The person goes to another moment, or on with the time: that lets the held file go, and ends the walk from file to file. `toLive`: the camera follows, and goes to what is live when there is something. At Now the end of a hold does the same, as Follow does there: never the newest commit. */
        function travel(act, toLive) {
            const wasHeld = hold || isWalking, from = playback.position, wasNow = arrived();
            letGo();
            missed = [];
            if (toLive && scene && !camera.following) followFromHere();
            if (scene && (toLive || wasHeld && wasNow)) wantsFrame = true;
            command(act);
            // At the same commit or the start the playback has nothing new to show, and the camera goes back to it.
            if (scene && wasHeld && !wasNow && !arrived() && playback.position === from) C.resume(camera, clock());
            lookAtSaves();
        }

        /** The camera follows and stays where it is until there is something to show. */
        function followFromHere() {
            trail.isOn = false;
            if (!playback.drag) expectCommit();
            camera.following = true;
        }

        /** Following goes to the shown commit next, where it is on the map now. */
        function expectCommit() {
            const at = playback.position;
            if (at > 0) C.expect(camera, C.boundsFor(placed, P.focusNodes(model, { first: at - 1, last: at })));
        }

        /** Runs a command of the playback. */
        function command(act) { if (!scene) return; act(); tick(); free(); note(); save(); wake(); hear(); }

        /** Uncommitted changes are about now, so they are shown at Now only. */
        function setPending() {
            const isNow = arrived();
            // What came while an earlier moment was shown gets its places now.
            if (isNow && !showsPending) { if (isHeld()) findLate(); else findPlaces(); }
            const isBack = isNow && !showsPending;
            showsPending = isNow;
            if (M.showListed(model, isNow)) {
                outline.version++;
                query.isStale = true;
            }
            const now = uncommittedNow();
            if (!isNow || !isLive()) S.dropSaved(scene);
            S.set(scene, Object.assign({}, now, liveNow()));
            listUncommitted(now);
            if (query.isStale && query.text !== '') find(query.text); // once, after all that changed
            checkHeld();
            if (isBack && !isHeld()) { showSaves(); leaveEmptyPlace(); }
        }

        /**
         * The same for the outline and the details, by the nodes of the model: the file, and for everything above it how many there are. A file without a place on
         * the map counts for the nearest folder that has one.
         */
        function listUncommitted(now) {
            const lists = [];
            if (showsPending) uncommittedFiles.forEach(function (found, id) { lists.push(id, found.files); });
            const key = [model, model.nodeCount].concat(lists, ...now.pending, ...now.statuses);
            if (key.length === edits.key.length && key.every(function (part, i) { return part === edits.key[i]; })) return;
            edits = { model: model, key: key, files: new Map(), counts: new Map(), states: now.statuses };
            if (showsPending) uncommittedFiles.forEach(function (found, id) {
                found.files.forEach(function (f) {
                    let at = f.path, node = f.node >= 0 ? f.node : nodeAt(id, at);
                    if (node >= 0) { edits.files.set(node, f); node = model.parent[node]; } else {
                        while (node < 0) { at = at.slice(0, Math.max(0, at.lastIndexOf('/'))); node = nodeAt(id, at); }
                    }
                    for (; node >= 0; node = model.parent[node]) edits.counts.set(node, (edits.counts.get(node) || 0) + 1);
                });
            });
            // The number of the status, which is there without a list too.
            now.pending.forEach(function (count, id) { const r = model.repoOfId.get(id); if (r !== undefined) edits.counts.set(r, count); });
            outline.version++;
            query.isStale = true; // new files are found too
        }

        /** The node is a file with changes that are not committed, or something in it is. */
        function isUncommitted(node) { return edits.model === model && (edits.files.has(node) || edits.counts.get(node) > 0); }

        /** Something is not committed, and the map is where that is shown. Then it is all that stands out. */
        function hasUncommitted() { return arrived() && edits.model === model && model.manifest.repositories.some(function (_, r) { return edits.counts.get(r) > 0; }); }

        /** { count, state } of a node, or null when there is nothing to say: the state is Known, TooMany or Unknown. */
        function uncommittedAt(node) {
            if (edits.model !== model) return null;
            const file = edits.files.get(node), state = edits.states.get(model.manifest.repositories[model.repoOf[node]].id) || 'Known';
            if (!isUncommitted(node) && !(node < model.repoCount && state !== 'Known')) return null;
            return { count: file ? 1 : edits.counts.get(node) || 0, state: state };
        }

        /** The letter of the Changes tree. */
        function signOf(file) { return file.isConflicted ? 'U' : file.kind; }

        /** A row of the details: { repository, file }. */
        function uncommittedRow(row) {
            const f = row.file, info = model.manifest.repositories[row.repository];
            return {
                repositoryId: info.id, repository: clean(info.name), path: f.path, title: clean(f.path, 4096), kind: f.kind, from: f.from ? clean(f.from, 4096) : null,
                isStaged: f.isStaged, isChanged: f.isChanged, isConflicted: f.isConflicted, isOnMap: f.node >= 0 || nodeAt(info.id, f.path) >= 0
            };
        }

        /** The uncommitted files of a repository, or of all with 0, in the order of the repositories and then by path; only those in a folder when there is one. */
        function uncommittedIn(repositoryId, folder) {
            const all = [];
            if (scene) model.manifest.repositories.forEach(function (info, r) {
                const found = repositoryId === 0 || info.id === repositoryId ? uncommittedFiles.get(info.id) : null, inside = folder ? folder + '/' : '';
                if (!found) return;
                Array.from(found.files.values()).filter(function (f) { return f.path.startsWith(inside); }).sort(function (a, b) { return a.path < b.path ? -1 : 1; })
                    .forEach(function (f) { all.push({ repository: r, file: f }); });
            });
            return all;
        }

        /** What the map shows of them at this moment. */
        function uncommittedNow() {
            const now = { pending: new Map(), edits: new Map(), statuses: new Map() };
            if (!arrived()) return now;
            pending.forEach(function (count, id) { now.pending.set(id, count); });
            uncommitted.forEach(function (entry, id) {
                const status = State.pendingState(entry), files = uncommittedFiles.get(id);
                if (entry.state && (status === 'Unknown' || status === 'TooMany')) now.statuses.set(id, status);
                if (!files) return;
                files.files.forEach(function (f) {
                    const node = f.node >= 0 ? f.node : nodeAt(id, f.path);
                    if (node >= 0 && L.placeOf(layout, node)) now.edits.set(node, S.EDIT_KINDS.indexOf(signOf(f)));
                });
                // Those of the last list are there until the next one says that they are gone, or nobody knows.
                if (files.files.size > 0 && !(now.pending.get(id) > 0)) now.pending.set(id, files.files.size);
            });
            return now;
        }

        // Now: where work is going on.

        /** The nodes with something that is not committed: the files, and a repository that has too many. Not where nobody knows whether it is so now. */
        function uncommittedNodes() {
            const nodes = new Set();
            uncommitted.forEach(function (entry, id) {
                const status = State.pendingState(entry), r = model.repoOfId.get(id), found = uncommittedFiles.get(id);
                if (r === undefined || status === 'Unknown') return;
                if (status === 'TooMany') nodes.add(r);
                if (found) found.files.forEach(function (f) { const node = f.node >= 0 ? f.node : nodeAt(id, f.path); if (node >= 0 && L.placeOf(layout, node)) nodes.add(node); });
            });
            return Array.from(nodes);
        }

        /**
         * What stands out at Now, for the scene: what is not committed, and nothing else while there is any. Without it, or while commits that arrived are played, also what was
         * committed just now: the newest commit does not stand out for being the last one, only as long as it is fresh. With Live off nothing is fresh.
         * isClean: all of the map has less light, see hasCleanLook.
         */
        function liveNow() {
            if (!isLive() && !arrived()) return { live: null, fresh: new Set(), freshSteps: [], isClean: false };
            const now = { live: new Set(uncommittedNodes()), fresh: new Set(), freshSteps: [], isClean: hasCleanLook() }, isOnly = arrived() && now.live.size > 0;
            if (!isLive()) return now;
            fresh.forEach(function (f) {
                const node = nodeAt(f.id, f.path);
                if (node < 0 || !L.placeOf(layout, node) || !f.isCommitted && State.pendingState(uncommitted.get(f.id)) === 'Unknown') return;
                if (isOnly && (f.isCommitted || !now.live.has(node))) return;
                now.live.add(node);
                now.fresh.add(node);
                if (f.waiting) nodesOfWaiting(f).forEach(function (file) { if (!M.isUnlisted(model, file) && L.placeOf(layout, file)) now.live.add(file); });
                const step = f.sha ? stepOf(f.id, f.sha) : -1;
                if (step >= 0) now.freshSteps.push(step);
            });
            return now;
        }

        /** At Now with nothing uncommitted, and while commits that arrived in this look are played: else the map would be dark, darker and dark again. */
        function hasCleanLook() { return arrived() ? isClean || keptLook !== null : isClean && isCleanPlayed && isCatchingUp(); }

        /**
         * The status says that something is uncommitted, and the list that says what comes after it. Until then the clean look stays, so that the map does not get bright
         * before it gets dark. It ends with the first list that says something or fails, and when none comes.
         */
        function keepLook(wasClean) {
            const isKept = !isClean && arrived() && State.isListMissing(uncommitted) && uncommittedNodes().length === 0;
            if (!isKept) { if (keptLook !== null) { cancel(keptLook); keptLook = null; } } else if (wasClean && keptLook === null) keptLook = later(function () { keptLook = null; setPending(); wake(); }, LIST_MS);
        }

        function liveNodes() {
            const now = liveNow(), nodes = new Set(now.live || []);
            now.freshSteps.forEach(function (s) { for (let e = model.stepFirstEvent[s]; e < model.stepFirstEvent[s + 1]; e++) if (L.placeOf(layout, model.eventNode[e])) nodes.add(model.eventNode[e]); });
            return Array.from(nodes);
        }

        /** A file was changed just now. Its time begins again with every change. */
        function addFresh(id, path, isCommitted) {
            fresh.set(keyOf(id, path), { id: id, path: path, at: clock(), isCommitted: isCommitted });
            fallLater();
        }

        function isLarge(paths) { return paths.length > S.MAX_NODE_PULSES; }

        /**
         * Many files were committed: one entry for all, with the ring at the repository, so that they fall back together. The commit says which files are bright.
         * Until it is here, without a `sha`, they are those that were listed (`waiting`); there can be several such commits.
         */
        function addLarge(id, paths, sha) {
            paths.forEach(function (path) { fresh.delete(keyOf(id, path)); });
            fresh.set(sha ? 'commit/' + id + '/' + sha : 'waiting/' + ++waitingNumber, { id: id, path: '', at: clock(), isCommitted: true, sha: sha, waiting: sha ? null : new Set(paths), found: null });
            fallLater();
        }

        /** Looked for once in each model: there can be thousands. */
        function nodesOfWaiting(f) {
            if (!f.found || f.found.model !== model) f.found = { model: model, nodes: Array.from(f.waiting, function (path) { return M.nodeAt(model, f.id, path); }).filter(function (node) { return node >= 0; }) };
            return f.found.nodes;
        }

        /** The commit of these files is here: it says what is bright, and nothing waits for it. */
        function endWaiting(id, paths) {
            fresh.forEach(function (f, key) {
                if (!f.waiting || f.id !== id) return;
                paths.forEach(function (path) { if (f.waiting.delete(path)) f.found = null; });
                if (f.waiting.size === 0) fresh.delete(key);
            });
        }

        /** Large commits that are not on the branch any more. Where the history itself is not here now, nobody knows that yet. */
        function endTakenBack() {
            fresh.forEach(function (f, key) {
                const r = f.sha ? model.repoOfId.get(f.id) : undefined;
                if (r !== undefined && model.manifest.repositories[r].coverage && stepOf(f.id, f.sha) < 0) fresh.delete(key);
            });
        }

        /** One timer for all, at whole steps of some seconds: so those of about the same time fall back in one fade, and nothing is drawn between. */
        function fallLater() {
            if (fallsAt < Infinity || fresh.size === 0) return;
            const first = Array.from(fresh.values()).reduce(function (least, f) { return Math.min(least, f.at); }, Infinity);
            fallsAt = Math.ceil((first + FRESH_MS) / FALL_STEP_MS) * FALL_STEP_MS;
            later(function () {
                fallsAt = Infinity;
                const now = clock(), before = fresh.size;
                fresh.forEach(function (f, key) { if (now - f.at >= FRESH_MS) fresh.delete(key); });
                fallLater();
                if (!scene || fresh.size === before) return;
                S.set(scene, liveNow());
                wake();
            }, fallsAt - clock());
        }

        /**
         * The uncommitted files again, after a status, a list or a history arrived. Under the hand nothing gets a place: afterwards then. `wasClean`: the clean look was
         * there before the status that brought this.
         */
        function findUncommitted(wasClean) {
            if (isHeld()) findLate(); else {
                const thrown = [];
                findFiles();
                uncommittedFiles.forEach(function (found, id) { found.gone.forEach(function (path) { const node = M.nodeAt(model, id, path); if (node >= 0) thrown.push(node); }); });
                S.discard(scene, thrown);
                findPlaces();
            }
            keepLook(wasClean);
            setPending();
            if (!isHeld()) showSaves();
            leaveEmptyPlace();
        }

        /** Files that were saved or thrown away: the camera that follows goes to those of the last seconds, and each has a ring when it is there. What is saved while an earlier moment is shown waits too, and has no ring. With Live off nothing has one. */
        function showSaves() {
            if (isCatchingUp()) return; // a commit arrived and is played first
            const now = clock(), rings = new Map();
            saves.forEach(function (s, key) {
                // One that was thrown away has its ring also when it has no place any more.
                if (s.isNew && arrived() && isLive()) { const node = s.isGone ? M.nodeAt(model, s.id, s.path) : savedNode(s); if (node >= 0) rings.set(node, S.together(rings.get(node), saveKind(s))); }
                s.isNew = false;
                s.isShown = true;
                if (now - s.at >= RECENT_MS && !(hold && s.number > dropped)) saves.delete(key); // what came while a file is held waits until that is let go
            });
            lookAtSaves();
            if (rings.size === 0) return;
            note();
            S.touch(scene, Array.from(rings.keys()), now, camera.following && (isLooking || C.isMoving(camera)), rings);
        }

        /** What happened to the file, for the sound. */
        function saveKind(s) {
            const found = uncommittedFiles.get(s.id), file = found && found.files.get(s.path);
            if (s.isGone || !file) return 'reverted';
            return file.kind === 'A' || file.kind === 'C' ? 'added' : file.kind === 'D' ? 'deleted' : 'modified';
        }

        /** New data is coming. A ring that waits, for its time or for the camera, comes again afterwards: what happens in one repository takes nothing from another. */
        function keepRings() {
            const waiting = S.takeWaiting(scene, clock());
            if (waiting.size === 0) return;
            saves.forEach(function (s) {
                const node = s.isGone ? M.nodeAt(model, s.id, s.path) : savedNode(s);
                if (node >= 0 && (waiting.has(node) || waiting.has(model.parent[node]))) s.isNew = true;
            });
        }

        /** The node of a listed file, or of the nearest folder on the map when it has no place. -1 when it is not listed any more: what was thrown away has a ring, and nothing goes there. */
        function savedNode(s) {
            const found = uncommittedFiles.get(s.id);
            if (!found || !found.files.has(s.path)) return -1;
            let path = s.path, node = nodeAt(s.id, path);
            while (node < 0 && path !== '') { path = path.slice(0, Math.max(0, path.lastIndexOf('/'))); node = nodeAt(s.id, path); }
            return node;
        }

        /** The playback or a save takes the camera on. What is in view already moves nothing. */
        function moveCamera(now, act) {
            const before = C.snapshot(camera).view;
            act();
            const after = C.snapshot(camera).view;
            if (before === null || ['cx', 'cy', 'k'].some(function (part) { return before[part] !== after[part]; })) movedAt = now;
        }

        /** Whether something was saved in the last seconds, is still listed and was not dropped, after the save with this number: the last one that the camera went to. */
        function areSavesWaiting(after) {
            const now = clock();
            return Array.from(saves.values()).some(function (s) { return !s.isNew && s.number > Math.max(after, dropped) && now - s.at < RECENT_MS && savedNode(s) >= 0; });
        }

        /** The number of the newest save that is shown, or was: one whose ring was kept is new for its ring only. */
        function newestShown() { return Array.from(saves.values()).reduce(function (most, s) { return s.isShown ? Math.max(most, s.number) : most; }, 0); }

        /** The person chose something, began the walk, switched Follow off or left the page: the camera does not go to what was saved before that. */
        function dropSaves() { dropped = newest; wantsFrame = false; missed = []; }

        /** What was saved in the last seconds, is still listed and was not dropped, the newest first. */
        function recentNodes(now) {
            const nodes = [];
            saves.forEach(function (s) { const node = s.number > dropped && now - s.at < RECENT_MS ? savedNode(s) : -1; if (node >= 0) nodes.unshift(node); });
            return nodes;
        }

        /**
         * The frame of everything that was saved in the last seconds, or once of all that is live. A commit goes first, with its circles. Two moves are
         * some seconds apart: what comes sooner waits, and is one with what comes after it. The frame gets larger at once for a new place, and smaller only some seconds after
         * the last new one. When it would be wider than the map, it is the whole map.
         */
        function lookAtSaves() {
            if (!camera.following) { wantsFrame = false; saveFrame = null; }
            if (scene && !arrived() && !isCatchingUp() && !playback.drag) wantsFrame = false; // the person left Now before the camera moved
            if (isLooking || disposed || !scene || !isDrawn() || !camera.following) return;
            // While a file is held, or the scrubber, the camera stays, and goes there afterwards.
            // The last commit has its time too: after it the playback shows the whole map, and that would take the camera away from the save.
            // With Live off only the person takes it there, with Follow.
            if (hold || playback.drag || !arrived() || !isLive() && !wantsFrame || P.isRunning(playback)) return;
            const all = wantsFrame ? liveNodes() : [], commits = [];
            wantsFrame = all.length > 0;
            missed.forEach(function (c) { const s = stepOf(c.repositoryId, c.sha); if (s >= 0) P.focusNodes(model, { first: s, last: s + 1 }).forEach(function (node) { commits.push(node); }); });
            if (!wantsFrame && commits.length === 0 && !areSavesWaiting(wentTo)) return;
            const now = clock(), wait = Math.max(wantsFrame ? 0 : movedAt + BETWEEN_MOVES_MS - now, S.timeOfCircles(scene, now));
            // The rings of what is out of view wait for this move, also when it does not come.
            if (wait > 0) { isLooking = true; later(function () { isLooking = false; lookAtSaves(); leaveEmptyPlace(); wake(); }, wait); return; }
            let bounds = C.boundsForSaves(placed, wantsFrame ? all : recentNodes(now).concat(commits));
            missed = [];
            if (!bounds) return;
            const last = !wantsFrame && saveFrame && saveFrame.layout === layout ? saveFrame : null, isNewPlace = !last || !C.isWithin(last.bounds, bounds), at = isNewPlace ? now : last.at;
            if (last && now - last.at < NARROW_MS) bounds = C.join(last.bounds, bounds);
            saveFrame = { bounds: bounds, layout: layout, at: at };
            wantsFrame = false;
            wentTo = newestShown();
            moveCamera(now, function () { if (C.isWholeMap(camera, bounds)) C.overview(camera, now); else C.target(camera, bounds, now); });
            wake();
        }

        function findLate() {
            if (isFindLate) return;
            isFindLate = true;
            whenFree().then(function () { isFindLate = false; if (!disposed && scene) { findUncommitted(); note(); wake(); } });
        }

        function findPlaces() {
            if (!placeFiles()) { if (selected < 0 && selectedAt) findSelected(); return; } // its place was kept, and only its list was missing
            scene.dirty = true;
            outline.version++;
            goToPlaces();
            findSelected();
            tightenWhenCalm();
            save();
        }

        /** After each change of the places: everything goes there, and the camera goes with the held file, or without Follow with what is selected when its middle is seen, or else with the repository in the middle of the picture. */
        function goToPlaces(still) {
            placed = findPlaced();
            glide(still === undefined ? -1 : still, false);
        }

        /** `still`: a repository that the hand has just let go, which stands still before all others, or -1. `isStep`: only the moment is another one. */
        function glide(still, isStep) {
            const now = clock(), view = camera.view, node = selectedAt ? nodeAt(selectedAt.repositoryId, selectedAt.path) : -1;
            const how = { held: hold ? node : -1, selected: camera.following ? -1 : node, transform: C.transformOf(camera), middle: { x: view.cx, y: view.cy }, isStill: !isDrawn(), target: placed, still: still, isStep: isStep };
            const by = isStep && S.glideSizes(scene, now, how) || S.glide(scene, now, how);
            if (by.x !== 0 || by.y !== 0) {
                C.carry(camera, by.x, by.y);
                if (saveFrame) saveFrame = Object.assign({}, saveFrame, { bounds: C.shifted(saveFrame.bounds, by.x, by.y) });
                if (near) near = Object.assign({}, near, { bounds: near.bounds && C.shifted(near.bounds, by.x, by.y), view: near.view && { cx: near.view.cx + by.x, cy: near.view.cy + by.y, k: near.view.k } });
            }
            C.setWorld(camera, L.boundsOf(placed), now);
        }

        let calmTimer = 0;
        /** The circles that became too large get smaller when there is calm, which the layout decides. */
        function tightenWhenCalm() {
            cancel(calmTimer);
            if (isHeld()) { whenFree().then(function () { if (!disposed && scene) tightenWhenCalm(); }); return; } // nothing settles under the hand
            const now = clock(), done = L.tighten(layout, now);
            if (done.next < Infinity) calmTimer = later(tightenWhenCalm, done.next - now);
            if (!done.changed) return;
            outline.version++;
            goToPlaces();
            checkHeld();
            leaveEmptyPlace();
            save();
            wake();
        }

        /** Places for the files that no commit has, and none for those that are not listed any more. True when that changed the map. At an earlier moment nothing does. */
        function placeFiles() {
            let isChanged = false;
            if (!arrived()) {
                // Newer data: those that have a place already are known in it too, so that a selection stays.
                uncommittedFiles.forEach(function (found, id) {
                    if (!model.listed.has(id)) M.setListed(model, id, Array.from(found.files.keys(), function (path) { return M.nodeAt(model, id, path); }));
                });
                return false;
            }
            uncommittedFiles.forEach(function (found, id) {
                const info = model.manifest.repositories[model.repoOfId.get(id)], status = State.pendingState(uncommitted.get(id)), paths = [];
                // Nothing while nobody knows what there is, and nothing before the history, which says where the folders are.
                if (!found.list && status !== 'TooMany' && status !== 'NoCheckout' || info.state === 'Missing' || info.state === 'Loading') return;
                found.files.forEach(function (f) { if (f.node < 0) paths.push(f.path); });
                isChanged = L.keep(layout, id, paths) || isChanged;
            });
            return isChanged;
        }

        /** The node of a path, when it is there for a person: a place that is only kept is not. A listed file has one at an earlier moment too, so that it stays selected. */
        function nodeAt(repositoryId, path) {
            const node = M.nodeAt(model, repositoryId, path);
            return node >= 0 && M.isUnlisted(model, node) ? -1 : node;
        }

        function findFiles() {
            const before = new Map(uncommittedFiles);
            uncommittedFiles.clear();
            uncommitted.forEach(function (entry, id) { if (model.repoOfId.has(id)) uncommittedFiles.set(id, M.pendingFiles(model, id, entry, before.get(id) || null)); });
        }

        /** Asks for the lists that the status names: one request for a repository at a time, and afterwards for what is the newest then. */
        function askLists() {
            if (disposed || !scene || !isVisible()) return;
            State.wantedPending(uncommitted).forEach(function (wanted) { if (!listing.has(wanted.repositoryId)) askList(wanted.repositoryId, wanted.version); });
        }

        async function askList(id, version) {
            listing.add(id);
            uncommitted = State.askPending(uncommitted, id, version);
            try {
                const list = await askAlone('pending/' + id);
                const before = uncommitted.get(id);
                uncommitted = State.takePending(uncommitted, options.contextId, list); // after the wait: a status can have come in between
                if (isDrawn()) {
                    const after = uncommitted.get(id);
                    State.changedFiles(before, after).forEach(function (path) { noteSave(id, path, false); addFresh(id, path, false); });
                    // What was committed is not saved again. It stays bright until its commit is here.
                    const gone = State.goneFiles(before, after), committed = gone.filter(function (f) { return f.isCommitted; }).map(function (f) { return f.path; });
                    gone.forEach(function (f) { if (!f.isCommitted) { noteSave(id, f.path, true); addFresh(id, f.path, false); } });
                    if (isLarge(committed)) addLarge(id, committed, null); else committed.forEach(function (path) { addFresh(id, path, true); });
                }
            } catch (e) {
                if (disposed) return;
                window.console.warn('Branch Activity could not read the uncommitted files: ' + e.message);
            }
            listing.delete(id);
            const entry = uncommitted.get(id);
            if (entry && entry.version < version && !entry.isLate) uncommitted = State.pendingFailed(uncommitted, id, version);
            if (disposed) return;
            findUncommitted();
            note();
            wake();
            askLists();
            answerAsked();
        }

        /** The status or a list that says whether a file of this repository is there is still to come. */
        function isListOnItsWay(id) {
            return !uncommitted.has(id) || listing.has(id) || State.wantedPending(uncommitted).some(function (w) { return w.repositoryId === id; });
        }

        /** The page hears of the file that it waits for, as soon as the newest list says whether it is there. */
        function answerAsked() {
            if (!asked || isListOnItsWay(asked.id)) return;
            const was = asked;
            asked = null;
            was.answer(showFile(was.id, was.path));
        }

        /** The page does not wait for the file any more. `isOnMap`: what it hears. */
        function endAsked(isOnMap) {
            const was = asked;
            asked = null;
            if (was) was.answer(isOnMap);
        }

        function hasPlace(node) { return node >= 0 && L.placeOf(layout, node) !== null; }

        /** The node itself, or what is nearest to one without a place: the folder above it that has one, or its repository. -1 without that. */
        function nearestOf(id, path) {
            let at = path, node = nodeAt(id, at);
            while (!hasPlace(node) && at !== '') { at = at.slice(0, Math.max(0, at.lastIndexOf('/'))); node = nodeAt(id, at); }
            return hasPlace(node) ? node : -1;
        }

        /** After the selection of the node that it led to. */
        function keepMissing(node, id, path) {
            if (node < 0 || M.pathOf(model, node) === path) return;
            missing = { repositoryId: id, path: path };
            note();
        }

        /** Selects a file and goes to it: the camera stays there. One without a place leads to its folder or its repository. False when that is not there either: then nothing is selected. */
        function showFile(id, path) {
            const node = nearestOf(id, path);
            if (node >= 0) goToNode(node); else selectNode(-1);
            keepMissing(node, id, path);
            return node >= 0;
        }
        /** At Now, with Live as it is. A promise while the list that says whether the file is there is on its way. */
        function showAtNow(id, path) {
            command(function () { P.toNow(playback); });
            if (nodeAt(id, path) >= 0 || !isListOnItsWay(id)) return showFile(id, path);
            return new Promise(function (resolve) { asked = { id: id, path: path, answer: resolve }; });
        }
        function goToNode(node) {
            selectNode(node);
            showInOutline(node);
            if (isFilePlaced(node)) lookAt(node); else focusNode(node);
        }

        function noteSave(id, path, isGone) {
            const key = keyOf(id, path);
            saves.delete(key);
            saves.set(key, { id: id, path: path, at: clock(), isNew: true, isShown: false, isGone: isGone, number: ++newest });
        }

        // Drawing.

        function wake() {
            mustDraw = true;
            requestNext();
        }
        function requestNext() { if (!frameRequest && !disposed && scene && size && isVisible()) frameRequest = window.requestAnimationFrame(frame); }

        function frame(stamp) {
            frameRequest = 0;
            if (disposed || !scene || !isVisible()) return;
            if (watch.empty && isLeftOut(stamp)) { requestNext(); return; }
            const now = clock();
            if (P.isRunning(playback)) { tick(); if (disposed) return; } // whatever a tick calls can end the view
            if (isMapCovered) { drawStill(); hear(); if (P.isRunning(playback) || isStillDue) requestNext(); return; } // the playback needs the time of the frames
            prepare(); // before the scene: it says how far the marks go
            setLights();
            if (!isMeasured && selected >= 0) measure();
            const c = C.update(camera, now), t = c.transform;
            if (!c.moving) S.arrive(scene, now, camera.following && isLooking ? t : null);
            const rebuilt = S.update(scene, t, now), pulses = scene.list.pulses.count > 0;
            if (mustDraw || rebuilt || pulses || hadPulses || scene.list.fade !== drawnFade || !drawn || drawn.k !== t.k || drawn.x !== t.x || drawn.y !== t.y) draw(t);
            hadPulses = pulses;
            // The hand moves between two frames. Another one is asked for after its movement, or nobody would know how long this one took.
            lookUnder();
            const isMoving = c.moving || isMovedByHand || P.isRunning(playback) || S.isAnimating(scene, now) || pulses;
            isMovedByHand = false;
            wakeAt(S.wakesAt(scene, now), now);
            const names = scene.list.unnamed.join();
            if (names !== unnamed) { unnamed = names; noteSoon(); }
            watchFrames(stamp);
            if (isMoving) { requestNext(); hearFrame(now); return; }
            restWatch();
            // Between two moves of a drag nothing moves either, but nothing appears under the hand.
            if (watch.isReduced && watch.calm >= watch.calmNeeded && pointers.size === 0 && miniPointer === null && !playback.drag) setReduced(false);
            if (mustDraw) requestNext(); // the renderer is not ready, or the detail is back
            hearFrame(now);
        }

        function setLights() { S.set(scene, { isPlaying: P.isRunning(playback), lit: litSteps(), isAlone: isAlone(), hovered: camera.following || arrived() || isLive() || isAlone() ? hovered : -1 }); }

        /**
         * In the theatre mode the space is seen below the panel also while something lies over the map. With another size, place or look, or when the renderer asks, it gets one picture
         * from where the camera was, with everything at its end. A map that begins covered gets its first one too, or the panel would look different after a reload.
         */
        function drawStill() {
            if (rendererError || !(isTheatreOn || isTheatreLook)) { isStillDue = false; return; }
            const isOther = prepare() || !drawn, now = clock(), t = drawn || C.update(camera, now).transform;
            if (!isOther && !isStillDue) return;
            // Only once for each change: a renderer that is not ready gets the same picture again, also while the playback goes on.
            if (isOther) { setLights(); S.still(scene, t, now); }
            draw(t);
            isStillDue = mustDraw; // the renderer is not ready
        }

        /** The ring of a save that waits for its time needs no frame until then. */
        function wakeAt(at, now) {
            if (at >= wakesAt) return;
            wakesAt = at;
            later(function () { wakesAt = Infinity; wake(); }, at - now);
        }

        /** What lies over the picture: the name of what is selected goes around it. */
        function measure() {
            isMeasured = true;
            const own = stage.getBoundingClientRect(), covered = [];
            [root.querySelector('[data-activity="tools"]'), mini.hidden ? null : parts.minimap, parts.author].forEach(function (part) {
                const at = part ? part.getBoundingClientRect() : null;
                if (at && at.width > 0 && at.height > 0) covered.push(at.left - own.left, at.top - own.top, at.right - own.left, at.bottom - own.top);
            });
            // The part of the soft edge that is in the free area: a name has its full light beside it.
            if (area && area.free > 0) covered.push(0, 0, look.shade.width - look.shade.inside, size.height);
            S.set(scene, { covered: covered });
        }

        /**
         * The renderer with the look of now, its canvas where that look has it, and the boxes. `draw` does the rest in the same frame, so the picture and the page change together.
         * A map that the page has just hidden, which the host hears a moment later, stays as it is: it has no boxes, and the full page ends with it only until it is shown again. Its
         * new size brings the next frame then. True when the picture has to be drawn again for it.
         */
        function prepare() {
            const isTheatre = isTheatreOn && parts.space !== null, container = !isTheatre ? parts.canvas : isExpanded && pageSpace ? pageSpace : parts.space;
            const isOther = !rendererError && (!renderer || isTheatreLook !== isTheatre || holder !== container);
            if (!(isOther || isSpaceOld) || !(stage.clientWidth > 0)) return false;
            if (isOther) {
                try {
                    if (!renderer) startRenderer(isTheatre, container);
                    if (isTheatreLook !== isTheatre) { renderer.setLook(lookOfMap(isTheatre)); isSpaceOld = true; }
                    if (holder !== container) { renderer.place(container); holder = container; isSpaceOld = true; }
                } catch (e) { fail(e); }
            }
            if (isSpaceOld) measureSpace();
            return !isSpaceOld;
        }

        /** Reads the boxes: how large the canvas is, and where the free area is in it. */
        function measureSpace() {
            let left = 0;
            if (renderer && isTheatreLook) {
                if (holder === pageSpace) fitPageSpace();
                const own = holder.getBoundingClientRect(), free = stage.getBoundingClientRect(), body = stage.parentElement.getBoundingClientRect(), panel = parts.panel ? parts.panel.getBoundingClientRect() : null;
                if (!(own.width > 0 && own.height > 0)) { space = null; return; } // hidden: once it is back it has a new size
                const isBeside = panel !== null && panel.width > 0 && panel.height > 0 && panel.right <= free.left, start = isBeside ? Math.min(body.left, panel.left) : body.left, x = free.left - own.left, y = free.top - own.top;
                // Beside the panel the map goes on below it. Else it is where the stage is seen: the body scrolls when the panel is below the map.
                const clip = isBeside ? { left: start, top: body.top, right: body.right, bottom: body.bottom } : { left: Math.max(free.left, body.left), top: Math.max(free.top, body.top), right: Math.min(free.right, body.right), bottom: Math.min(free.bottom, body.bottom) };
                const from = { left: clip.left - own.left, top: clip.top - own.top };
                if (isBeside) left = free.left - start;
                // Whole pixels, as the stage has them, or the browser stretches the picture. Up and not down: the holder cuts what is too much, and a gap would show the page behind it.
                space = { width: Math.ceil(own.width), height: Math.ceil(own.height) };
                area = {
                    x: x, y: y, width: size.width, height: size.height, free: isBeside ? x : 0,
                    clip: { left: from.left, top: from.top, right: Math.max(from.left, clip.right - own.left), bottom: Math.max(from.top, clip.bottom - own.top) }
                };
            } else {
                space = { width: size.width, height: size.height };
                area = null;
            }
            isSpaceOld = false;
            isMeasured = false;
            reach = left > 0 ? { left: left } : undefined;
            S.resize(scene, size.width, size.height, reach);
        }

        /** All of the page below the top bar and beside the menu of the App. Its real box can still be another one, so that one is read after it. */
        function fitPageSpace() {
            const box = main.getBoundingClientRect(), top = article ? article.getBoundingClientRect().top : box.top;
            Object.assign(pageSpace.style, { left: box.left + 'px', top: top + 'px', width: box.right - box.left + 'px', height: Math.max(0, box.bottom - top) + 'px' });
        }

        /** The space, the page or what scrolls it changed, and perhaps not the stage. In the usual look the canvas knows the stage only. */
        function onSpace() {
            if (!isTheatreOn || !parts.space) return;
            isSpaceOld = true;
            awaitLook();
            wake();
        }

        /** Before the first picture the page has the look that the map will have, with a sky without stars. From then on the page and the picture change together. */
        function awaitLook() {
            if (renderer || rendererError) return;
            const isTheatre = isTheatreOn && parts.space !== null;
            if (isTheatre && isExpanded && pageSpace) fitPageSpace();
            markTheatre(isTheatre);
        }

        function markTheatre(on) {
            if (isMarked === on) return;
            isMarked = on;
            mark(THEATRE, on);
        }

        function draw(t) {
            mustDraw = false;
            drawn = t;
            drawnFade = scene.list.fade;
            showMinimap(t);
            if (rendererError || !renderer || !space) return; // without a size: hidden, and a new size draws
            try {
                const ratio = window.devicePixelRatio;
                // It clears the canvas, so only a new size is given, and only here. Under the hand on the splitter the space keeps its size.
                if (!given || given.width !== space.width || given.height !== space.height || given.ratio !== ratio) {
                    renderer.resize(space.width, space.height, ratio);
                    given = { width: space.width, height: space.height, ratio: ratio };
                }
                const hasStars = isTheatreLook && !watch.isReduced;
                let isDimming = false;
                if (hasStars) isDimming = Sky.step(sky, t, size.width, size.height, clock(), motion.matches, space.width, space.height); else Sky.rest(sky);
                mustDraw = renderer.draw(scene.list, t, hasStars ? sky : null, area) === true || isDimming;
                markTheatre(isTheatreLook);
            } catch (e) { fail(e); }
        }

        function fail(e) {
            window.console.error('Branch Activity cannot draw the map.', e);
            rendererError = e.message || 'Unknown error';
            stopRenderer();
            note();
        }

        function startRenderer(isTheatre, container) {
            const kind = activity.renderer;
            if (!kind || typeof kind.create !== 'function' || typeof kind.theme !== 'function') throw new Error('No renderer is loaded.');
            renderer = kind.create();
            renderer.init(container, lookOfMap(isTheatre), function () { isStillDue = true; wake(); });
            holder = container;
            isSpaceOld = true;
        }

        /** From now on this is the look. */
        function lookOfMap(isTheatre) {
            const style = window.getComputedStyle(root);
            look = activity.renderer.theme(function (name) { return style.getPropertyValue(name).trim(); }, { stars: isTheatre });
            isTheatreLook = isTheatre;
            return look;
        }

        function stopRenderer() {
            const old = renderer;
            renderer = holder = given = null;
            isSpaceOld = true;
            markTheatre(false); // the page has its usual look without a map
            // One that failed can fail here too, and there is nothing left to do about it.
            if (old) { try { old.dispose(); } catch (e) { window.console.warn('The renderer of Branch Activity did not end cleanly: ' + e.message); } }
            // Not the page host: the canvas of the next map can be in it.
            parts.canvas.replaceChildren();
            if (parts.space) parts.space.replaceChildren();
        }

        /**
         * A machine that cannot keep up gets less detail. A slow screen is not a slow machine. The shortest time between two frames is the pace of the screen,
         * but the window can have come to a slower one since: before detail goes, the screen is asked with a few frames without work, and only the two seconds
         * right after that decide: a load of half a second is over by then. Two seconds with frames of both screens decide nothing. A gap counts when the
         * frame before asked for this one and the page was visible all the time; at rest and out of sight `last` is null.
         */
        function watchFrames(stamp) {
            const gap = watch.last === null ? 0 : stamp - watch.last;
            watch.last = stamp;
            if (gap <= 0 || watch.empty || isStop(gap)) return;
            watch.least = Math.min(watch.least, gap);
            watch.frames.push(gap);
            watch.since += Math.min(gap, WATCH_MS);
            if (watch.since < WATCH_MS) return;
            const sorted = watch.frames.sort(function (a, b) { return a - b; }), p95 = sorted[Math.floor(sorted.length * 0.95)];
            const isFaster = watch.before < Infinity && watch.before > watch.least * 1.25;
            watch.sinceAsked += watch.since;
            if (!isFaster) judge(p95, sorted[0]);
            watch.isKnown = false;
            watch.before = watch.least;
            watch.frames = [];
            watch.since = 0;
            watch.hasStopped = false;
        }

        /** The whole computer can stop once, asleep or in a debugger, and nobody says so. One long gap in two seconds is that; the next one is the machine. */
        function isStop(gap) {
            if (gap <= STOP_MS || watch.hasStopped) return false;
            return watch.hasStopped = true;
        }

        /**
         * Two more seconds of movement. The detail comes back at the next rest after a calm time without slow ones, because a load ends. When the machine
         * is slow again at once, it was the detail: the calm time doubles, so that a slow machine does not go back and forth.
         */
        function judge(p95, quickest) {
            const isSlow = p95 > SLOW_MS && p95 > watch.least * 1.5, was = watch.calm;
            if (!watch.isReduced) watch.sinceBack += watch.since;
            watch.calm = isSlow ? 0 : watch.calm + watch.since;
            if (!watch.isKnown) {
                const isBack = watch.isReduced && was < watch.calmNeeded && watch.calm >= watch.calmNeeded;
                if (p95 <= SLOW_MS || !canChange(isSlow, isBack, quickest)) return;
                watch.empty = { gaps: [], wait: 0, isOut: false, quickest: quickest };
                if (isBack) watch.calm = was; // the two seconds after the answer decide
            } else if (isSlow && !watch.isReduced) {
                watch.calmNeeded = watch.sinceBack <= AGAIN_MS ? Math.min(watch.calmNeeded * 2, MOST_CALM_MS) : CALM_MS;
                setReduced(true);
            }
        }

        /** The pace is asked for at first, before detail goes or comes back, when no frame comes at the pace of the screen any more, and else once in a minute. */
        function canChange(isSlow, isBack, quickest) {
            const isOther = quickest > watch.least * 1.25 && quickest > watch.quickest * 1.25;
            return watch.sinceAsked === Infinity || isBack || isOther || isSlow && (!watch.isReduced || watch.sinceAsked >= ASK_AGAIN_MS);
        }

        function setReduced(isReduced) {
            watch.isReduced = isReduced;
            watch.calm = watch.sinceBack = 0;
            S.set(scene, { reducedDetail: isReduced });
            mustDraw = true;
            note(); // the button of the stars says why there are none
        }

        /** True for a frame without work: the time to the next one shows how fast the screen is now. They are single ones between others, so nothing stops. */
        function isLeftOut(stamp) {
            const asked = watch.empty;
            if (asked.isOut && !isStop(stamp - watch.last)) asked.gaps.push(stamp - watch.last);
            watch.last = stamp;
            asked.isOut = !asked.isOut && ++asked.wait % EMPTY_EVERY === 0;
            if (asked.gaps.length < EMPTY_FRAMES) return asked.isOut;
            watch.least = watch.before = Math.min.apply(null, asked.gaps);
            watch.empty = null;
            watch.isKnown = true;
            watch.sinceAsked = 0;
            watch.quickest = asked.quickest;
            return false;
        }

        /** The next frame does not follow the last one. */
        function restWatch() { watch.last = watch.empty = null; }

        function showMinimap(t) {
            // Following goes on from many places. Whoever switches it on is done with moving the map.
            if (camera.following && !wasFollowing) preview.conceal();
            wasFollowing = camera.following;
            const world = camera.world, left = -t.x / t.k, top = -t.y / t.k, width = size.width / t.k, height = size.height / t.k;
            const hidden = model.repoCount === 0 || (left <= world.left && top <= world.top && left + width >= world.right && top + height >= world.bottom);
            if (hidden !== mini.hidden) {
                mini.hidden = hidden;
                parts.minimap.toggleAttribute('hidden', hidden);
                isMeasured = false;
                if (selected >= 0) requestNext(); // its name can be below it now
            }
            if (hidden) return;
            if (mini.revision !== placed.revision) {
                mini.revision = placed.revision;
                parts.minimap.setAttribute('viewBox', [world.left, world.top, world.right - world.left, world.bottom - world.top].join(' '));
                parts.map.replaceChildren.apply(parts.map, placed.repositories.map(function (area) {
                    const dot = page.createElementNS(SVG, 'circle');
                    dot.setAttribute('cx', area.x + area.cx);
                    dot.setAttribute('cy', area.y + area.cy);
                    dot.setAttribute('r', area.reach);
                    return dot;
                }));
            }
            [['x', left], ['y', top], ['width', width], ['height', height]].forEach(function (a) { parts.window.setAttribute(a[0], a[1]); });
        }

        // What the person does with the map.

        /** A file is held. The camera follows from then on, and does not move for it: who goes to the file says so. A folder, a repository or nothing lets the file go. */
        function selectNode(node) {
            endAsked(true); // the person chose something else meanwhile, which is no news for them
            const wasHeld = hold;
            endWalk();
            setHold(isFilePlaced(node));
            if (hold) C.stay(camera);
            if (wasHeld && node >= 0) trail.done = momentKey(); // the outline stays at the choice, and goes on with the next commit
            select(node);
            if (wasHeld && node < 0) lookAtSaves();
        }

        /** The person chose something on the map or in the outline: what was saved before it is not gone to any more. From a held file to the next one it goes on to wait. */
        function choose(node) {
            if (node >= 0 && !(hold && isFilePlaced(node))) dropSaves();
            selectNode(node);
        }

        function select(node) {
            selected = node;
            missing = null;
            isMeasured = false;
            selectedAt = node >= 0 ? placeOf(node) : null;
            S.set(scene, { selected: node });
            showPlaces(); // a folder is there for what is selected, also before something touched it
            outline.version++;
            save();
            note();
            wake();
        }

        function isFilePlaced(node) { return node >= 0 && kindOf(node) === 'File' && C.boundsFor(layout, [node]) !== null; }

        // Where the camera went last for one node: { key, bounds, view, isRestored }, view: the goal of that movement. isRestored: it was there when the page was opened again.
        let near = null, isReopened = false;

        /**
         * What the camera shows for a node. For a file it is as large as at Now, at every moment: with a held file the folder grows around it, and the camera stands still.
         */
        function boundsOfNode(node) {
            if (kindOf(node) !== 'File' || placed === layout) return C.boundsFor(placed, [node]);
            const bounds = C.boundsFor(layout, [node]), r = model.repoOf[node], from = layout.repositories[r], to = placed.repositories[r];
            return bounds && C.shifted(bounds, to.x - from.x, to.y - from.y);
        }

        function rememberNear(node, bounds) { near = { key: keyOfNode(node), bounds: bounds, view: C.snapshot(camera).view }; }

        /** The camera is at this node, or on its way there. Not after the person moved the map, the playback took it elsewhere, or the node has another place. */
        function isNear(node) {
            return isStillThere(node) && !near.isRestored && isSamePlace(boundsOfNode(node));
        }
        /** The camera went to this node last and was not moved since. The node can have another place. */
        function isStillThere(node) {
            const now = C.snapshot(camera).view;
            return !!near && !!near.view && !!now && near.key === keyOfNode(node) && Math.abs(now.k / near.view.k - 1) < 0.001 && Math.hypot(now.cx - near.view.cx, now.cy - near.view.cy) * now.k < 1;
        }
        function isSamePlace(bounds) { return !!bounds && ['left', 'top', 'right', 'bottom'].every(function (side) { return Math.abs(bounds[side] - near.bounds[side]) < 1e-6; }); }

        /** After a change of the map: a camera that is at the held file goes with it to another place. A file that has no mark any more is let go. */
        function checkHeld() {
            if (!hold || !selectedAt) return;
            if (selected < 0) {
                // After the page was opened again it can be a new one, which has its place when its list is here and the map is at Now.
                const found = uncommittedFiles.get(selectedAt.repositoryId);
                if (isListOnItsWay(selectedAt.repositoryId) || !arrived() && found && found.files.has(selectedAt.path)) return;
                setHold(false); // a walk goes on from the place of the file
                lookAtSaves();
                return;
            }
            if (!isFilePlaced(selected)) return;
            if (isReopened && isInFront(selected)) { rememberNear(selected, boundsOfNode(selected)); near.isRestored = true; }
            isReopened = false;
            if (isStillThere(selected) && !isSamePlace(boundsOfNode(selected))) lookAt(selected);
        }

        let lookedAt = null; // the places that the camera was last known to show some of: { layout, revision }

        /**
         * After a change of the places. What a camera that follows was at can be gone with all around it: a held file, what was saved, or a view that was stored
         * before. Then nothing is there to stay at, and it shows the whole map. What the person moved stays, and so does the camera while something is still to come.
         */
        function leaveEmptyPlace() {
            if (!scene || !camera.following || isHeld() || !isDrawn() || P.isRunning(playback) || isCatchingUp()) return;
            if (lookedAt && lookedAt.layout === placed && lookedAt.revision === placed.revision) return;
            // Before the first status nobody knows which lists there are. After it only those that were asked for, or will be, can still come. A move to what was saved goes first.
            if (isLooking || uncommitted.size === 0 || listing.size > 0 || State.wantedPending(uncommitted).length > 0) return;
            lookedAt = { layout: placed, revision: placed.revision };
            const places = [];
            for (let node = 0; node < model.nodeCount; node++) { const at = M.isUnlisted(model, node) ? null : L.placeOf(placed, node); if (at) places.push(at); }
            if (places.length === 0 || C.shows(camera, places)) return;
            C.lookAtWhole(camera, clock());
            save();
            wake();
        }

        /** The whole map, with the selection. When the camera follows, it goes on with the next commit or save. */
        function lookAtWhole() {
            if (camera.following && camera.world) { C.lookAtWhole(camera, clock()); wake(); note(); } else showWhole();
        }

        function focusNode(node) {
            const bounds = boundsOfNode(node);
            if (bounds) { C.focus(camera, bounds, clock()); rememberNear(node, bounds); }
            save();
            note();
            wake();
        }

        function setHold(on) {
            if (hold === on) return;
            hold = on;
            if (on) {
                dropSaves(); // what is saved from now on comes when it ends
                // The outline stays too: also at the row that it went to last.
                if (!camera.following) { followFromHere(); trail.isOn = true; trail.shut.clear(); }
                return;
            }
            const now = clock();
            saves.forEach(function (s) { if (s.number > dropped) s.at = now; }); // the person looked away all that time: it is new to them
            trail.done = ''; // the outline goes to what came meanwhile
        }

        /** Nothing is held and no walk goes on. */
        function letGo() { endWalk(); setHold(false); }

        // From file to file.

        function endWalk() { isWalking = false; walk = walkedAt = null; }

        /** What M.walk has to know of the uncommitted files. Their list is that of the walk: a file that is saved again keeps its place, a new one comes last. */
        function uncommittedOfWalk() {
            if (walk && !arrived()) return { count: walk.list.length, at: walk.at, isIn: walk.isIn }; // a new commit is on its way in
            if (!arrived()) return { count: Array.from(uncommittedFiles.values()).some(function (found) { return found.files.size > 0; }) ? 1 : 0, at: null, isIn: false };
            if (!walk) {
                // Now is the end of the list of commits, so it goes on in the list of these files: from the one that is selected, or from the start of the list. A file that only the
                // newest commit has is that of the commit. A walk that came here from a commit begins at the start of the list. Without a list only the way back is there.
                const isStart = !isWalking && edits.files.has(selected), isIn = isWalking || isStart || edits.files.size === 0 || !M.isInStep(model, positionOfWalk() - 1, selected);
                return { count: edits.files.size, at: isStart ? uncommittedByTime().findIndex(function (f) { return f.key === keyOfNode(selected); }) : isIn ? -0.5 : null, isIn: isIn };
            }
            if (walk.edits !== edits) {
                const there = new Map(uncommittedByTime().map(function (f) { return [f.key, f]; })), kept = walk.list.filter(function (f) { return there.has(f.key); });
                const before = walk.list.slice(0, Math.ceil(walk.at)).filter(function (f) { return there.has(f.key); }).length;
                walk.at = Number.isInteger(walk.at) && walk.at >= 0 && there.has(walk.list[walk.at].key) ? before : before - 0.5;
                kept.forEach(function (f) { there.delete(f.key); });
                walk.list = kept.concat(Array.from(there.values()));
                walk.edits = edits;
            }
            if (walk.isIn && !Number.isInteger(walk.at)) {
                // It is not in the list any more. A commit that has it since the walk came here is where it goes on, and nothing after that is left out.
                // When the commit of the start is gone, nobody knows which ones came since, and the walk stays in the list.
                const start = walk.start ? stepOf(walk.start.repositoryId, walk.start.sha) : -1;
                let s = walk.start && start < 0 ? -1 : model.stepCount - 1;
                while (s > start && !M.isInStep(model, s, selected)) s--;
                if (s > start) { walk.isIn = false; walkedAt = commitAt(s); }
            }
            return { count: walk.list.length, at: walk.at, isIn: walk.isIn };
        }

        /** The one that was saved first at the start. Those whose time is not known are at the end, by repository and path. */
        function uncommittedByTime() {
            if (edits.byTime) return edits.byTime;
            const all = Array.from(edits.files, function (e) { const at = placeOf(e[0]); return { key: keyOf(at.repositoryId, at.path), repositoryId: at.repositoryId, path: at.path, name: model.name[model.repoOf[e[0]]], time: e[1].stamp ? e[1].stamp.split('-')[0] : null }; });
            // The time is a text of digits, longer than a number can be.
            function compare(a, b) { return a < b ? -1 : a > b ? 1 : 0; }
            return edits.byTime = all.sort(function (a, b) {
                if (a.time === null || b.time === null) return (a.time === null) - (b.time === null) || compare(a.name, b.name) || compare(a.path, b.path);
                return a.time.length - b.time.length || compare(a.time, b.time) || compare(a.name, b.name) || compare(a.path, b.path);
            });
        }

        /** The commit where the walk is. That is the one of the last press: in Live another one can be shown since, and nothing between them is left out. */
        function positionOfWalk() {
            const step = walkedAt && !(walk && walk.isIn) ? stepOf(walkedAt.repositoryId, walkedAt.sha) : -1;
            return step >= 0 ? step + 1 : playback.position; // it can be gone after an amend or a reset
        }
        function commitAt(step) { return step < 0 ? null : { repositoryId: model.manifest.repositories[model.stepRepo[step]].id, sha: model.stepSha[step] }; }

        /** What M.walk or M.canWalk says about the next file. */
        function walked(ask, way) { const files = uncommittedOfWalk(); return ask(model, positionOfWalk(), selected, way, files); }

        /** Next and Previous file: it is selected, the camera goes there and follows, and the outline shows it. */
        function stepFile(way) {
            let to = scene ? walked(M.walk, way) : null;
            if (!to) return;
            if (!isWalking) walkedAt = commitAt(playback.position - 1);
            isWalking = true;
            setHold(true);
            if (to.uncommitted !== undefined && !arrived()) {
                // They are there only at Now, and what they are now can be another list than the one of before.
                command(function () { P.toNow(playback); });
                setHold(true); // the file of before can be gone there
                to = walked(M.walk, way);
                if (!to) { letGo(); note(); return; }
            }
            if (to.uncommitted === undefined) {
                if (walk && walk.isIn) { walk.at = -0.5; walk.isIn = false; } // back over the start of the list
                walkedAt = commitAt(to.step);
                select(to.node);
                lookAt(to.node); // before the commit is shown, so that its circles wait for the camera
                command(function () { P.stopAt(playback, to.step + 1); });
            } else {
                if (!walk) walk = { list: uncommittedByTime(), at: null, edits: edits, start: commitAt(model.stepCount - 1), isIn: true };
                walk.at = to.uncommitted;
                walk.isIn = true;
            }
            const node = to.uncommitted === undefined ? to.node : nodeAt(walk.list[walk.at].repositoryId, walk.list[walk.at].path);
            if (to.uncommitted !== undefined) { select(node); lookAt(node); }
            const list = listOfOutline();
            if (list && listsCommits(list)) {
                const row = rowOfStep(playback.position - 1);
                trail.done = momentKey();
                if (playback.position > 0 && row >= 0) goInOutline(row, true, true);
            } else showInOutline(node);
            note();
            wake();
        }

        /** The camera follows, and looks there meanwhile. */
        function lookAt(node) {
            const bounds = boundsOfNode(node);
            if (bounds) { C.look(camera, bounds, clock()); rememberNear(node, bounds); }
            save();
            note();
            wake();
        }

        /** A movement by hand. Following ends with it, and so does the hold, and the page has to know. A walk from file to file can go on from its commit. */
        function byHand(act) {
            const followed = camera.following;
            act();
            if (!camera.following) setHold(false);
            isMovedByHand = true;
            if (followed) note();
            save();
            wake();
        }

        /** A movement by hand for which the person wants to see where on the map it is. Only this shows the minimap. */
        function moveMap(act) {
            byHand(act);
            wasFollowing = camera.following; // it can be switched on again before the next frame
            preview.reveal();
        }

        /** The same with the fingers or the mouse on the map: until that ends, also when it rests. */
        function dragMap(act) {
            moveMap(act);
            preview.hold('pan');
        }

        /** With the whole map in view nobody needs the minimap, so it goes already on the way there. */
        function showWhole() {
            byHand(function () { C.fit(camera, clock()); });
            preview.conceal();
        }

        function pointOf(e) { const box = stage.getBoundingClientRect(); return { x: e.clientX - box.left, y: e.clientY - box.top }; }
        function worldOf(p) { const t = C.transformOf(camera); return { x: (p.x - t.x) / t.k, y: (p.y - t.y) / t.k }; }
        function isControl(target) { return !!(target && target.closest && target.closest(INTERACTIVE)); }

        function onPointerDown(e) {
            if (!scene || e.button !== 0 || isControl(e.target)) return;
            const p = pointOf(e);
            pointers.set(e.pointerId, p);
            try { stage.setPointerCapture(e.pointerId); } catch (gone) { pointers.delete(e.pointerId); return; } // it was lifted already
            if (pointers.size === 1) {
                gesture = { kind: 'press', start: p, at: p, hit: S.hit(scene, C.transformOf(camera), p.x, p.y) };
            } else {
                endGesture(true);
                gesture = pointers.size === 2 ? { kind: 'pinch', was: pinchOf() } : null;
            }
        }

        function pinchOf() {
            const two = Array.from(pointers.values());
            return { x: (two[0].x + two[1].x) / 2, y: (two[0].y + two[1].y) / 2, distance: Math.max(1, Math.hypot(two[0].x - two[1].x, two[0].y - two[1].y)) };
        }

        function hover(e) {
            if (!scene || e.pointerType !== 'mouse') return;
            pointer = e.type === 'pointermove' && pointers.size === 0 && !isControl(e.target) ? pointOf(e) : null;
            lookUnder();
        }

        /**
         * What is under the pointer stands out like what is lit, and a file that a double click would open says so. The map can move below a pointer
         * that rests, so each frame looks again.
         */
        function lookUnder() {
            const hit = pointer ? S.hit(scene, C.transformOf(camera), pointer.x, pointer.y) : null, node = hit ? hit.node : -1;
            const opens = node >= 0 && isInFront(node), title = opens ? 'Double-click to open' : '';
            if ((parts.stage.title || '') !== title) parts.stage.title = title;
            if (node === hovered) return;
            hovered = node;
            if (camera.following || arrived() || isLive()) wake();
        }

        function onPointerMove(e) {
            hover(e);
            if (!pointers.has(e.pointerId)) return;
            const p = pointOf(e);
            pointers.set(e.pointerId, p);
            if (!gesture) return;
            if (gesture.kind === 'pinch') {
                const was = gesture.was, is = gesture.was = pinchOf();
                dragMap(function () { C.panBy(camera, is.x - was.x, is.y - was.y); C.zoomAt(camera, is.x, is.y, is.distance / was.distance); });
                return;
            }
            if (gesture.kind === 'press') {
                if (Math.hypot(p.x - gesture.start.x, p.y - gesture.start.y) < CLICK_PX) return;
                beginDrag();
            }
            if (gesture.kind === 'pan') dragMap(function () { C.panBy(camera, p.x - gesture.at.x, p.y - gesture.at.y); });
            else {
                const w = worldOf(p);
                if (gesture.isAtMoment ? Mo.drag(moment, gesture.node, w.x + gesture.dx, w.y + gesture.dy) : L.move(layout, gesture.node, w.x + gesture.dx, w.y + gesture.dy)) droppedPins++;
                wake();
            }
            gesture.at = p;
        }

        function beginDrag() {
            const node = gesture.hit ? gesture.hit.node : -1;
            function placeIn(places) { return node < 0 ? null : node < model.repoCount ? places.repositories[node] : L.placeOf(places, node); }
            const place = placeIn(placed), own = placeIn(layout);
            if (!place) { gesture.kind = 'pan'; return; }
            C.setFollowing(camera, false); // the map stands still under the hand
            setHold(false);
            const w = worldOf(gesture.start);
            Object.assign(gesture, { kind: 'node', node: node, dx: place.x - w.x, dy: place.y - w.y, isAtMoment: placed !== layout, from: { x: own.x, y: own.y }, wasPinned: L.isPinned(layout, node) });
            note();
        }

        function onPointerUp(e) {
            if (!pointers.delete(e.pointerId)) return;
            const done = gesture;
            if (done && done.kind === 'press') { gesture = null; click(done.start, done.hit, e.pointerType === 'mouse'); return; }
            endGesture(true);
            // One finger of two is still there: it goes on with the map.
            if (pointers.size === 1) { const rest = Array.from(pointers.values())[0]; gesture = { kind: 'pan', start: rest, at: rest, hit: null }; }
            requestNext(); // at rest now, see frame
        }
        function onPointerLost(e) { if (pointers.delete(e.pointerId)) endGesture(false); }

        function endGesture(isKept) {
            const done = gesture;
            gesture = null;
            preview.release('pan');
            if (!done || done.kind !== 'node') return;
            const isArea = done.node < model.repoCount;
            if (isKept && done.isAtMoment && isArea && Mo.drop(moment, done.node)) droppedPins++;
            if (isKept) L.makeRoom(layout, done.node);
            else if (done.isAtMoment && isArea) Mo.forget(moment); // the layout knows nothing of it
            else { L.move(layout, done.node, done.from.x, done.from.y); if (!done.wasPinned) L.unpin(layout, done.node); }
            goToPlaces(isKept && done.isAtMoment ? model.repoOf[done.node] : -1);
            free();
            save();
            note();
            wake();
        }

        /** The camera has nothing to do for this file. */
        function isInFront(node) {
            const bounds = kindOf(node) === 'File' ? boundsOfNode(node) : null, at = bounds && L.placeOf(placed, node);
            return !!at && C.isClose(camera, bounds, { left: at.x - at.r, top: at.y - at.r, right: at.x + at.r, bottom: at.y + at.r });
        }

        /** The path of a file in the list of uncommitted changes, where a renamed one has its new path. Null when it is not there, or the list says nothing about now. */
        function listedPath(repositoryId, path) {
            const entry = uncommitted.get(repositoryId);
            if (!arrived() || State.pendingState(entry) !== 'Known' || !entry.files) return null;
            if (entry.files.has(path)) return path;
            const renamed = Array.from(entry.files.values()).find(function (f) { return f.kind === 'R' && f.oldPath === path; });
            return renamed ? renamed.path : null;
        }

        /** Asks the page to open a file as this moment has it. The playback waits there. False when it is no file. */
        function openFile(node) {
            if (node < 0 || kindOf(node) !== 'File') return false;
            if (P.status(playback).state === 'Playing') command(function () { P.pause(playback); });
            const id = placeOf(node).repositoryId, file = M.newestOf(model, node, playback.position), own = M.pathOf(model, node), newest = M.pathOf(model, file);
            saveNow();
            call('OnOpen', { repositoryId: id, path: listedPath(id, own) || listedPath(id, newest) || newest });
            return true;
        }

        function click(p, hit, isMouse) {
            const now = clock(), node = hit ? hit.node : -1, isDouble = lastClick !== null && now - lastClick.at < DOUBLE_MS && Math.hypot(p.x - lastClick.x, p.y - lastClick.y) < 2 * CLICK_PX;
            lastClick = isDouble ? null : { at: now, x: p.x, y: p.y };
            if (!isDouble) { choose(node); showInOutline(node); return; }
            if (isMouse && node >= 0 && isInFront(node) && openFile(node)) return;
            if (node < 0) showWhole(); else if (isFilePlaced(node)) lookAt(node); else focusNode(node);
        }

        function onWheel(e) {
            if (!scene) return;
            e.preventDefault();
            const p = pointOf(e), delta = e.deltaY * (e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? size.height : 1);
            // A pinch on a touch pad comes as a wheel with Ctrl and small numbers.
            moveMap(function () { C.zoomAt(camera, p.x, p.y, Math.exp(-Math.max(-300, Math.min(300, delta)) * (e.ctrlKey ? 0.01 : 0.0015))); });
        }

        // When the buttons of the map and the minimap are visible. These listeners hear an event before the one it is for, so nothing that stops it hides it from them.

        function isIn(target, part) { return !!(target && target.closest && target.closest(part)); }

        /** The cursor is on the map. The browser also says so when something else comes below a cursor at rest: only another place is a movement. */
        function onCursor(e) {
            if (e.pointerType === 'touch') return;
            const was = cursor;
            cursor = { x: e.clientX, y: e.clientY };
            const isMoved = !!was && (was.x !== cursor.x || was.y !== cursor.y);
            if (isMoved) tools.reveal();
            if (isIn(e.target, TOOLS)) tools.hold('hover'); else tools.release('hover');
            // The cursor never shows the minimap. One that is faded still hears the pointer of a drag in it, and then a movement goes on with that drag.
            if (!isIn(e.target, PREVIEW)) preview.release('hover');
            else if (preview.isShown() || isMoved && e.pointerId === miniPointer) preview.hold('hover');
        }
        function onCursorGone() { tools.release('hover'); preview.release('hover'); }

        /** The cursor is somewhere over the map, over what covers it, or on the buttons of the view. Those are not in the stage, so the stage does not hear of it. */
        function onCursorAround(e) {
            if (e.pointerType === 'touch') return;
            const was = seenAt;
            seenAt = { x: e.clientX, y: e.clientY };
            if (was && (was.x !== seenAt.x || was.y !== seenAt.y)) tools.reveal();
            if (viewButtons.contains(e.target)) tools.hold('view'); else tools.release('view');
        }

        function onPress(e) {
            tools.reveal();
            if (e.pointerType === 'touch') tools.hold('touch', e.pointerId);
            if (isIn(e.target, TOOLS)) tools.hold('press', e.pointerId);
        }
        /** Anywhere in the page: the pointer is lifted, or moves without a button because the browser did not say when it was lifted. */
        function onPressEnd(e) {
            if (e.type === 'pointermove' && (e.pointerType === 'touch' || e.buttons !== 0)) return;
            tools.release('press', e.pointerId);
            bars.release('drag', e.pointerId);
            if (e.type !== 'pointermove') tools.release('touch', e.pointerId);
        }
        /** The browser does not say any more how a press, a touch or a drag ends. */
        function onBlur() { tools.release('press'); tools.release('touch'); preview.release('pan'); endPreviewDrag(); bars.release('drag'); }

        // When the panel is in use. Nothing here asks for a frame.

        function onPanelHand() { handedAt = clock(); }
        function onPanelTouch() { bars.reveal(); }
        /**
         * One of the lists in the panel scrolled. Only the person counts: shortly after an input in the panel, or after a scroll that counted. What revealFollowed scrolls does not,
         * also not when the person did something just before.
         */
        function onPanelScroll(e) {
            if (e.target === ownScroll || clock() - handedAt > USED_MS) return;
            handedAt = clock();
            bars.reveal();
        }
        function onPanelScrollEnd(e) { if (e.target === ownScroll) ownScroll = null; }
        /** The host scrolls this list itself now, if it can move so far: without a movement the browser says no end. */
        function noteScroll(list, way) {
            const to = Math.max(0, Math.min(list.scrollHeight - list.clientHeight, list.scrollTop + way));
            if (!(Math.abs(to - list.scrollTop) >= 1)) return;
            ownScroll = list;
            handedAt = -Infinity;
        }

        /** Only a focus that the browser shows counts: a press leaves one too. */
        function syncFocus() {
            const at = page.activeElement;
            let isSeen = isIn(at, TOOLS) || viewButtons !== null && viewButtons.contains(at);
            if (isSeen) try { isSeen = at.matches(':focus-visible'); } catch (unknown) { isSeen = true; } // an old browser does not know it
            if (isSeen) tools.hold('focus'); else tools.release('focus');
        }

        // The minimap lies in the stage and has its pointer for itself: nothing of it reaches the map below.

        function onMinimapDown(e) {
            e.stopPropagation();
            if (!scene || e.button !== 0 || miniPointer !== null) return;
            try { parts.minimap.setPointerCapture(e.pointerId); } catch (gone) { return; } // it was lifted already
            miniPointer = e.pointerId;
            dragPreview(e);
        }
        function onMinimapMove(e) {
            e.stopPropagation();
            if (scene && e.pointerId === miniPointer) dragPreview(e);
        }
        /** Each movement holds it anew: it can have been faded meanwhile. */
        function dragPreview(e) { preview.hold('drag'); showAround(e); }
        function onMinimapEnd(e) {
            e.stopPropagation();
            if (e.pointerId === miniPointer) endPreviewDrag();
        }
        function endPreviewDrag() { miniPointer = null; preview.release('drag'); }
        function onMinimapWheel(e) { e.preventDefault(); e.stopPropagation(); }

        /** The place under the pointer comes to the middle of the map. */
        function showAround(e) {
            const matrix = parts.minimap.getScreenCTM();
            if (!matrix) return;
            const at = new DOMPoint(e.clientX, e.clientY).matrixTransform(matrix.inverse()), t = C.transformOf(camera);
            moveMap(function () { C.panBy(camera, size.width / 2 - (at.x * t.k + t.x), size.height / 2 - (at.y * t.k + t.y)); });
        }

        /** Something of the App is open over the page and has the keys. One that is closed can still be in the page, hidden by its style. */
        function isCovered() {
            return Array.from(page.querySelectorAll(OVER_THE_PAGE)).some(function (one) {
                return one.getClientRects().length > 0 && window.getComputedStyle(one).visibility === 'visible';
            });
        }

        /** Alt with the arrows goes from file to file, wherever the focus is except in a field. */
        function onFileKey(e) {
            const way = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0;
            if (!way || !e.altKey || e.ctrlKey || e.metaKey || e.shiftKey || !scene || !isDrawn() || e.defaultPrevented || isCovered()) return;
            if (e.target.closest && e.target.closest(FIELDS)) return;
            e.preventDefault();
            stepFile(way);
        }

        /** What the buttons of the map show as pressed. */
        function toolState() { return [camera.following, state.showsCommit, state.showAllEdges, sound.isOn].join(); }

        /** A key that changes one of the buttons shows them. */
        function onKeyDown(e) {
            syncFocus(); // a focus can become visible with a key
            const before = toolState();
            onFileKey(e);
            onMapKey(e);
            if (toolState() !== before) tools.reveal();
        }

        function onMapKey(e) {
            if (!scene || !isVisible() || e.defaultPrevented || e.ctrlKey || e.altKey || e.metaKey) return;
            const target = e.target, isOnPage = target === page.body || target === page.documentElement;
            const name = e.key.length === 1 ? e.key.toLowerCase() : e.key, isOfTimeline = TIMELINE_KEYS.indexOf(name) >= 0, isFree = FREE_KEYS.indexOf(name) >= 0;
            function isIn(part) { return part.contains(target); }
            if (!isFree && !isOnPage && !surfaces.some(isIn) || isCovered()) return;
            if (e.key === 'Escape' && gesture) { e.preventDefault(); endGesture(false); return; }
            // A button has the focus after a click on it. It needs Space and Enter only. In the panel the arrows, Home and End are for the list that it is in.
            if (isControl(target) && (target.closest(FIELDS) || PRESS_KEYS.indexOf(name) >= 0 || LIST_KEYS.indexOf(name) >= 0 && ![stage, options.timelineElement].some(isIn))) return;
            // A list moves its own mark, and .NET hears the key too; the page must not scroll with it.
            if (LIST_KEYS.indexOf(e.key) >= 0 && target.closest && target.closest('[data-activity-keys]')) { e.preventDefault(); return; }
            // The panel scrolls and presses with Space, Home and End, as the file beside it does. They are for the timeline where nothing else can need them.
            if (isOfTimeline && !isFree && !isOnPage && ![stage, options.timelineElement].some(isIn)) return;
            const act = isMapCovered && !isOfTimeline ? null : keys[name];
            if (!act) return;
            e.preventDefault();
            if (name !== 'Enter' || !e.repeat) act(); // one press opens one file
        }

        function pan(x, y) { return function () { moveMap(function () { C.panBy(camera, x * PAN_PX, y * PAN_PX); }); }; }
        const keys = {
            ArrowLeft: pan(1, 0), ArrowRight: pan(-1, 0), ArrowUp: pan(0, 1), ArrowDown: pan(0, -1),
            '+': function () { api.zoom(1); }, '=': function () { api.zoom(1); }, '-': function () { api.zoom(-1); }, '0': function () { api.fit(); },
            ' ': function () { const status = P.status(playback); if (status.isPlaying || status.state === 'Idle' && status.live) api.pause(); else api.play(); },
            '[': function () { api.previous(); }, ']': function () { api.next(); },
            Home: function () { api.first(); }, End: function () { api.last(); },
            f: function () { api.setFollowing(!camera.following); }, l: function () { api.goLive(); }, m: function () { api.setSound(!sound.isOn); },
            Enter: function () { openFile(selected); }, '/': function () { call('OnFocusSearch'); }
        };

        // Search.

        /**
         * before: where the person was when the search began. The lists show only what was found: tree is that of the files, see matching. open and shut are the
         * folders that the person opened and closed in it; those of the whole outline stay as they are and are there again afterwards.
         */
        function newQuery() { return { text: '', result: null, nodes: [], items: [], index: -1, before: null, isStale: false, tree: null, open: new Set(), shut: new Set() }; }

        function find(text) {
            const result = M.search(model, text, MOST_RESULTS), kept = query.result && query.index >= 0 ? nameOfResult(query.items[query.index]) : null;
            query.text = text;
            query.isStale = false;
            query.result = result;
            query.items = result.items.map(function (item) {
                const step = item.kind === 'author' ? lastStepOf(item.author) : item.step;
                return { kind: item.kind, node: item.node, step: step, label: labelOf(item), repository: item.repository >= 0 ? clean(model.name[item.repository]) : '', sha: step >= 0 ? model.stepSha[step] : null };
            });
            query.index = kept ? query.items.findIndex(function (item) { return nameOfResult(item) === kept; }) : -1;
            S.set(scene, { matches: result.nodes });
            query.nodes = result.nodes;
            showPlaces();
            outline.version++;
        }
        function nameOfResult(item) { return [item.kind, item.repository, item.label, item.sha].join('\n'); }
        function labelOf(item) {
            if (item.kind === 'commit') return clean(model.stepSubject[item.step]);
            if (item.kind === 'author') return clean(model.authors[item.author]);
            return clean(item.node < model.repoCount ? model.name[item.node] : M.pathOf(model, item.node), 4096);
        }
        function lastStepOf(author) { return model.stepAuthor.lastIndexOf(author); }

        function describeSearch() {
            if (query.text === '' || !query.result) return null;
            return {
                text: query.text, total: query.result.total, index: query.index, files: matching().files, commits: query.result.steps.length,
                items: query.items.map(function (item) { return { kind: item.kind, label: item.label, repository: item.repository, sha: item.sha }; })
            };
        }

        function showResult(index) {
            const item = query.items[index];
            if (!item) return;
            query.index = index;
            if (item.node >= 0) { goToNode(item.node); return; }
            travel(function () { P.seek(playback, item.step + 1); });
            const list = listOfOutline();
            if (!list || !listsCommits(list)) return;
            trail.done = momentKey(); // this is where following would go too, and then it would not be the person's choice
            goInOutline(rowOfStep(item.step), true, true);
        }

        function clearSearch() {
            const before = query.before;
            query = newQuery();
            outline.version++;
            if (!scene) return;
            S.set(scene, { matches: [] });
            showPlaces();
            if (!before) return;
            const node = before.selected ? nodeAt(before.selected.repositoryId, before.selected.path) : -1;
            endAsked(true);
            endWalk();
            setHold(before.isHolding && isFilePlaced(node));
            if (before.view) C.restore(camera, before.view, before.isFollowing);
            if (hold) { C.stay(camera); near = before.near; }
            select(node);
            const at = before.sha === '' ? 0 : stepOf(before.repositoryId, before.sha) + 1;
            const status = P.status(playback);
            if (before.isNow) {
                if (!status.isNow || status.live !== before.live || status.state === 'Playing') command(function () { P.setLive(playback, before.live); P.toNow(playback); });
            } else {
                // The commit can be gone, after an amend or a reset. Then it is Now, as after a reload.
                const isGone = at === 0 && before.sha !== '', moves = at !== playback.position || status.isNow && status.state !== 'Playing';
                if (isGone) command(function () { P.toNow(playback); P.setLive(playback, before.live); });
                else if (moves || status.live !== before.live) command(function () { if (moves) P.seek(playback, at); P.setLive(playback, before.live); });
            }
            lookAtSaves();
        }

        function whereNow() {
            const view = C.snapshot(camera), at = playback.position - 1, status = P.status(playback);
            return {
                view: view.view, isFollowing: view.following, isHolding: hold, near: near, selected: selectedAt, isNow: status.isNow && status.state !== 'Playing', live: status.live,
                repositoryId: at >= 0 ? model.manifest.repositories[model.stepRepo[at]].id : 0, sha: at >= 0 ? model.stepSha[at] : ''
            };
        }

        // Lists for the details and the outline. Each answer is one part of a list: { total, rows }.

        function part(all, offset, count, rowOf) {
            const from = Math.max(0, offset | 0), rows = all.slice(from, from + Math.max(0, Math.min(MOST_ROWS, count | 0)));
            return { total: all.length, rows: rows.map(rowOf) };
        }
        function nothing() { return { total: 0, rows: [] }; }

        function stepOf(repositoryId, sha) {
            const r = model.repoOfId.get(repositoryId);
            for (let s = 0; s < model.stepCount; s++) if (model.stepSha[s] === sha && model.stepRepo[s] === r) return s;
            return -1;
        }

        /** The commits up to this moment that changed a file or something in a folder or repository, the newest first. */
        function historyOf(node) {
            if (kindOf(node) === 'File') return M.fileHistory(model, node).reverse().map(function (h) { return { step: h.step, kind: h.kind, net: h.net, from: h.kind === M.KIND.renamed || h.kind === M.KIND.copied ? h.from : -1 }; });
            const steps = [], r = model.repoOf[node];
            for (let s = model.position - 1; s >= 0; s--) {
                if (model.stepRepo[s] !== r) continue;
                let isIn = node < model.repoCount;
                for (let e = model.stepFirstEvent[s]; e < model.stepFirstEvent[s + 1] && !isIn; e++) {
                    for (let id = model.eventNode[e]; id >= node && !isIn; id = model.parent[id]) isIn = id === node;
                }
                if (isIn) steps.push({ step: s, kind: 0, net: 0, from: -1 });
            }
            return steps;
        }

        function outlineNodes() {
            const key = [model.generation, model.position, model.nodeCount, outline.version, keyOfCommit()].join('/');
            if (outline.key === key) return outline.rows;
            const rows = [];
            // place, of: which one it is among the rows of the same folder, for a screen reader.
            function add(node, depth, place, of) {
                rows.push({ node: node, depth: depth, place: place, of: of });
                // Its path costs more than all the rest.
                if (model.isFile[node] || isSurelyClosed(node)) return;
                const key = keyOfNode(node), inside = [];
                if (!isListed(node, key)) return;
                for (let id = model.firstChild[node]; id >= 0; id = model.nextSibling[id]) if (isListedIn(id, node, key)) inside.push(id);
                inside.sort(function (a, b) { return M.compareSiblings(model, a, b); }).forEach(function (id, i) { add(id, depth + 1, i + 1, inside.length); });
            }
            const found = matching(), one = ofCommit(), repositories = [];
            // As in the other trees, a repository without changes has no row. One whose history is not here says so in its row. A search finds the files of later commits too, as on the map.
            for (let r = 0; r < model.repoCount; r++) if (found ? found.nodes.has(r) && (!one || one.above.has(r)) : one ? one.above.has(r) : isTouched(r) || model.manifest.repositories[r].state !== 'Ready') repositories.push(r);
            repositories.forEach(function (r, i) { add(r, 0, i + 1, repositories.length); });
            outline.key = key;
            return outline.rows = rows;
        }

        function isTouched(node) { return model.net[node] !== 0 || M.touchedIn(model, node) > 0; }

        /**
         * With "This commit" the tree is what the shown commit changed, or null: { key, name, nodes, above }. name: which commits it is about, the same when only the data
         * around them is newer; nodes: what it did to each file, an M.KIND; above: how many of them are in each folder and repository. Commits that stand out together on the map are together here too, each file with what the newest did.
         */
        function ofCommit() {
            const steps = isAlone() ? P.stepsShown(playback, model.position) : [];
            if (steps.length === 0) return null;
            const key = [model.generation, model.nodeCount, steps[0], steps[1]].join('/');
            if (outline.commit && outline.commit.key === key) return outline.commit;
            const name = [steps[0], steps[1] - 1].map(function (s) { return keyOf(model.manifest.repositories[model.stepRepo[s]].id, model.stepSha[s]); }).join('/');
            const one = outline.commit = { key: key, name: name, nodes: new Map(), above: new Map() };
            for (let e = model.stepFirstEvent[steps[0]]; e < model.stepFirstEvent[steps[1]]; e++) {
                const node = model.eventNode[e], isKnown = one.nodes.has(node);
                one.nodes.set(node, model.eventKind[e]);
                if (!isKnown) wayTo(node).forEach(function (id) { one.above.set(id, (one.above.get(id) || 0) + 1); });
            }
            return one;
        }
        function keyOfCommit() { const one = ofCommit(); return one ? one.name : ''; }

        /** It has a row when its folder is open: a commit changed it. What is not committed is in the tree of the working changes, which is there in place of this one. */
        function isInOutline(node) {
            const one = ofCommit();
            if (one) return one.nodes.has(node) || one.above.has(node);
            return isTouched(node);
        }

        /**
         * What the search leaves in the tree, or null without a text: { nodes, own, above, files }. own: what was found, as the map marks it; above: what is on
         * the way to that, which is open; nodes: both.
         */
        function matching() {
            if (query.text === '' || !query.result) return null;
            const one = ofCommit();
            if (query.tree && query.tree.result === query.result && query.tree.one === one) return query.tree;
            const own = new Set(one ? query.result.nodes.filter(function (node) { return one.nodes.has(node) || one.above.has(node); }) : query.result.nodes), above = new Set(), nodes = new Set(own);
            let files = 0;
            own.forEach(function (node) {
                if (model.isFile[node]) files++;
                for (let id = model.parent[node]; id >= 0 && !above.has(id); id = model.parent[id]) { above.add(id); nodes.add(id); }
            });
            return query.tree = { result: query.result, one: one, nodes: nodes, own: own, above: above, files: files };
        }

        function keyOfNode(node) { const at = placeOf(node); return keyOf(at.repositoryId, at.path); }

        /** No folder that could be this one is open, so its path does not matter. */
        function isSurelyClosed(node) {
            const found = matching();
            return found ? query.open.size === 0 && !found.above.has(node) : !ofCommit() && outline.open.size === 0 && trail.auto.size === 0;
        }

        /** The folder is open in the outline. */
        function isListed(node, key) {
            const found = matching();
            if (found) return !query.shut.has(key) && (query.open.has(key) || found.above.has(node));
            return isOpenInTree(ofCommit(), key);
        }
        /** The same without a search. `one`: the answer of ofCommit. */
        function isOpenInTree(one, key) { return one ? !outline.shut.has(key) : outline.open.has(key) || trail.auto.has(key); }
        /** The person opens or closes a folder there. */
        function setOpenInTree(one, key, isOpen) {
            if (one) { if (isOpen) outline.shut.delete(key); else outline.shut.add(key); return; }
            if (isOpen) { outline.open.add(key); trail.shut.delete(key); } else { outline.open.delete(key); trail.auto.delete(key); trail.shut.add(key); }
        }

        /** The node has a row below an open folder: while something is searched only when it leads to a match, or the person opened a folder that was found itself. */
        function isListedIn(node, folder, key) {
            const found = matching();
            if (ofCommit() && !isInOutline(node)) return false;
            return !found || (query.open.has(key) && (found.own.has(folder) || !found.nodes.has(folder))) ? isInOutline(node) || (!!found && found.nodes.has(node)) : found.nodes.has(node);
        }

        /** The rows of the list of commits, the newest first. */
        function outlineSteps() { return matching() ? query.result.steps.slice().reverse() : Array.from({ length: model.stepCount }, function (_, i) { return model.stepCount - 1 - i; }); }
        function rowOfStep(step) { return matching() ? outlineSteps().indexOf(step) : model.stepCount - 1 - step; }

        /** The list in the page, or null: then nothing follows. */
        function listOfOutline() { return isVisible() && parts.panel ? parts.panel.querySelector('[data-activity-outline]') : null; }

        /** The nodes above a node, the repository first. */
        function wayTo(node) {
            const way = [];
            for (let id = node; id >= model.repoCount;) { id = model.parent[id]; way.unshift(id); }
            return way;
        }

        /**
         * What the outline follows: what the shown commit changed, { list, nodes, above }. At a high speed the camera shows several commits at once, and these are
         * the ones; the newest is first in the list. above: the folders that something of it is in.
         */
        function currentNodes() {
            const at = model.position, s = trail.steps, first = s && s.generation === model.generation && s.first < at && s.last >= at ? s.first : at - 1;
            const key = [model.generation, model.nodeCount, first, at].join('/');
            if (trail.current && trail.current.key === key) return trail.current;
            const now = trail.current = { key: key, list: [], nodes: new Set(), above: new Set() };
            for (let step = at - 1; step >= Math.max(0, first); step--) {
                for (let e = model.stepFirstEvent[step]; e < model.stepFirstEvent[step + 1]; e++) {
                    const node = model.eventNode[e];
                    if (now.nodes.has(node)) continue;
                    now.nodes.add(node);
                    now.list.push(node);
                    for (let id = node; id >= model.repoCount;) { id = model.parent[id]; if (now.above.has(id)) break; now.above.add(id); }
                }
            }
            return now;
        }

        /** The shown commit changed it, or something in it while it is closed. */
        function isShownNow(node, isOpen) {
            const now = currentNodes();
            return now.nodes.has(node) || (now.above.has(node) && !isOpen);
        }

        /**
         * While the camera follows, the outline shows what the shown commit changed: it opens the folders on the way, as many as have room in the visible list,
         * and says which row comes into view. A folder that this opened closes when none of the last targets needed it, so two places in turn change nothing.
         * What the person opened or closed is left alone. Nothing moves under a hand that is in the list, and nothing of this reaches the map.
         */
        function followOutline() {
            if (!scene || !camera.following) { trail.isOn = false; dropSaves(); return; }
            if (hold) return;
            if (!trail.isOn) startTrail();
            const list = listOfOutline(), isCommits = !!list && listsCommits(list), key = momentKey(), now = clock();
            if (!list || model.position === 0 || key === trail.done || playback.drag) return;
            const wait = Math.max(trail.handAt + HAND_MS - now, P.isRunning(playback) ? trail.at + REPORT_MS - now : 0);
            if (wait > 0) { noteAfter(wait); return; }
            trail.done = key;
            // Everything in the tree of one commit is new: it begins at the top.
            const row = isCommits ? rowOfStep(model.position - 1) : ofCommit() ? outlineNodes().length > 0 ? 0 : -1 : openWay(list, currentNodes().list);
            if (row < 0) return; // a merge without files of its own, or nothing that was searched for
            trail.at = now;
            goInOutline(row, isCommits, false);
        }

        function noteAfter(ms) {
            if (trail.isWaiting) return;
            trail.isWaiting = true;
            later(function () { trail.isWaiting = false; note(); }, ms);
        }

        function momentKey() { return keyOfCommit() || [model.generation, model.position].join('/'); }
        function listsCommits(list) { return list.getAttribute('data-activity-outline') === 'commits'; }

        /** This row comes into view. */
        function goInOutline(row, isCommits, isChosen) {
            trail.number++;
            Object.assign(trail, { row: row, isCommits: isCommits, isChosen: isChosen });
        }

        /**
         * What the person selected elsewhere comes into view at once, whether the camera follows or not, also from below folders that the person closed. Following
         * goes on from there with the next commit. A row that was pressed in the outline is in view already.
         */
        function showInOutline(node) {
            const list = listOfOutline();
            if (node < 0 || !list || listsCommits(list)) return;
            const found = matching(), one = ofCommit(), shut = found ? query.shut : one ? outline.shut : trail.shut;
            trail.done = momentKey();
            if ((!found || found.nodes.has(node)) && (!one || isInOutline(node))) wayTo(node).forEach(function (id) { shut.delete(keyOfNode(id)); });
            if (found || one) outline.version++;
            if (one) save();
            const row = openWay(list, [node]);
            if (row < 0) return; // not what is searched for, or not of this commit: the list stays where it is
            goInOutline(row, false, true);
            note();
        }

        /** Switched on anew, the outline begins anew too, also when no report was made while it was off. */
        function setFollowing(on) {
            if (on !== camera.following) dropSaves();
            // At Now following is about what is not committed, and not about the newest commit. Without anything the camera stays.
            if (on && !camera.following && arrived()) { followFromHere(); wantsFrame = liveNodes().length > 0; return; }
            if (on && !camera.following) { trail.isOn = false; if (!playback.drag) expectCommit(); }
            C.setFollowing(camera, on, clock());
        }

        function startTrail() { trail.isOn = true; trail.shut.clear(); beginTrail(); }

        /** Following goes to the shown commit at once. */
        function beginTrail() { trail.done = ''; trail.row = -1; trail.isChosen = false; trail.at = trail.handAt = -Infinity; }

        /**
         * Opens the folders on the way to the nodes and closes others. Returns the row of the first node, or of the closed folder that it is in; -1 when there is
         * nothing. While something is searched, and with "This commit", the tree stays as it is, and it is the row of the first node that has one.
         */
        function openWay(list, nodes) {
            if (matching() || ofCommit()) {
                const rows = new Map(outlineNodes().map(function (row, i) { return [row.node, i]; })), there = nodes.find(function (node) { return rows.has(node); });
                return there === undefined ? -1 : rows.get(there);
            }
            const target = trail.number + 1, seen = new Set(), counted = new Set();
            if (nodes.length === 0) return -1;
            const one = list.querySelector('[role="treeitem"]'), height = one ? one.offsetHeight : 0; // not the first element: that keeps the place of the rows above
            let room = height > 0 ? Math.floor(list.clientHeight / height) : ROOM;
            for (const node of nodes) {
                if (seen.has(model.parent[node])) continue;
                seen.add(model.parent[node]);
                const way = [];
                for (const id of wayTo(node)) {
                    const at = placeOf(id), key = keyOf(at.repositoryId, at.path);
                    if (trail.shut.has(key)) break;
                    way.push({ id: id, key: key });
                }
                let rows = 0;
                way.forEach(function (folder) {
                    if (counted.has(folder.id)) return;
                    for (let id = model.firstChild[folder.id]; id >= 0; id = model.nextSibling[id]) if (isInOutline(id)) rows++;
                });
                if (counted.size > 0 && rows > room) break;
                room -= rows;
                way.forEach(function (folder) { counted.add(folder.id); if (!outline.open.has(folder.key)) trail.auto.set(folder.key, target); });
            }
            trail.auto.forEach(function (last, key) { if (last <= target - KEPT_TARGETS) trail.auto.delete(key); });
            outline.version++;
            // The rows go down the tree, so the last one on the way is the nearest.
            const way = new Set(wayTo(nodes[0]).concat(nodes[0]));
            return outlineNodes().reduce(function (found, row, i) { return way.has(row.node) ? i : found; }, -1);
        }

        /** A hand is in the list: it scrolls, presses, or moves over it. A list that moves below a pointer at rest is not that, and neither is its own scrolling. */
        function onHand(e) {
            const list = e.target && e.target.closest ? e.target.closest('[data-activity-outline]') : null;
            if (e.type === 'pointermove' || e.type === 'pointerdown') {
                const isSame = e.type === 'pointermove' && e.clientX === trail.handX && e.clientY === trail.handY;
                trail.handX = e.clientX;
                trail.handY = e.clientY;
                if (isSame) return;
            }
            // The scroll bar is dragged without any other event than that of the scrolling.
            if (e.type === 'scroll') { if (!trail.isOnBar) return; } else trail.isOnBar = e.type === 'pointerdown' && !!list && e.target === list;
            if (list) trail.handAt = clock();
            else if (e.type === 'pointerdown' || e.type === 'keydown') {
                trail.handAt = -Infinity; // it uses something else now
                if (trail.isWaiting) note();
            }
        }

        /** Opened, the folder would have this row; one that was found itself has all of its own then. */
        function canList(node, folder, key) { const found = matching(); return isListedIn(node, folder, key) || (!!found && (found.own.has(folder) || !found.nodes.has(folder)) && isInOutline(node)); }

        function outlineRow(row) {
            const node = row.node, at = placeOf(node), key = keyOf(at.repositoryId, at.path), kind = kindOf(node), isOpen = isListed(node, key), one = ofCommit(), open = one ? null : uncommittedAt(node);
            let hasRows = false;
            for (let id = model.firstChild[node]; id >= 0 && !hasRows; id = model.nextSibling[id]) hasRows = canList(id, node, key);
            return {
                repositoryId: at.repositoryId, path: at.path, name: clean(model.name[node]), kind: kind, depth: row.depth, place: row.place, siblings: row.of, net: model.net[node], sign: model.sign[node],
                change: one && one.nodes.has(node) ? one.nodes.get(node) : null, touchedCount: one ? one.above.get(node) || 0 : M.touchedIn(model, node), canExpand: hasRows, isExpanded: isOpen, isSelected: node === selected, isCurrent: !one && !arrived() && isShownNow(node, isOpen),
                state: kind === 'Repository' ? model.manifest.repositories[node].state : null, isUnknown: open !== null && open.count === 0
            };
        }

        // Storing.

        function save() {
            if (isSaveDue || !scene || disposed) return;
            isSaveDue = true;
            later(function () { isSaveDue = false; saveNow(); }, SAVE_MS);
        }

        /** The id of the repository that the person looks at: the one in the middle of the picture, when it is at least a third as high as that, or else the selected one. */
        function watchedRepository() {
            const view = camera.view, near = isDrawn() && size ? placed.repositories.findIndex(function (a) { return Math.hypot(a.x + a.cx - view.cx, a.y + a.cy - view.cy) < a.r && 2 * a.r * view.k >= size.height / 3; }) : -1;
            const r = near >= 0 || selected < 0 ? near : model.repoOf[selected];
            return r < 0 ? null : model.manifest.repositories[r].id;
        }

        function saveNow() {
            if (!scene) return;
            const now = { model: model, layout: layout, playback: playback, camera: camera, isHolding: hold, looked: watchedRepository(), outlineOpen: Array.from(outline.open, placeOfKey), outlineShut: Array.from(outline.shut, placeOfKey), visible: isDrawn() && phase === 'open' };
            if (selected >= 0 || !selectedAt) now.selected = selected; // one that is not in the data now can come back
            state = State.capture(state, now);
            const result = State.save(store, state, Date.now());
            // Every time the ones that do not fit are the same ones again.
            if (unsavedPins !== result.dropped.pins) { unsavedPins = result.dropped.pins; note(); }
            if (unsavedPlaces !== result.dropped.whole) { unsavedPlaces = result.dropped.whole; note(); }
            if (storageProblem !== store.problem) { storageProblem = store.problem; note(); }
        }

        // Around the view.

        function onVisibility() {
            if (!root.isConnected) { api.dispose(); return; } // the page is gone, and nobody could say so
            if (isVisible()) {
                if (needsLoad || loading && loading.again) isMakingUp = true;
                if (isMakingUp || loading && loading.isReading) isBehind = true; // what was being read already is news on the map, but it is not made just now
                if (needsLoad) load();
                uncommitted = State.pendingMissed(uncommitted);
                askLists();
                wake();
                // After the work of the map, as everywhere: a mistake in the sound must not stop it. What came while the view was hidden is told first, or it would ring now.
                try { hear(); } finally { Sound.setVisible(sound, true); }
                return;
            }
            away++;
            // The look stays: nothing of a hidden map is painted, and the page shows it again before the host hears of it.
            if (!shown) ownScroll = null; // a list that is not in the page any more says no end of its scroll
            dropSaves();
            timeline.cancel(); // nobody hears any more how a drag ends
            endGesture(false);
            pointers.clear();
            onBlur();
            onCursorGone(); // the browser does not say so for a map that is hidden
            if (frameRequest) window.cancelAnimationFrame(frameRequest);
            frameRequest = 0;
            restWatch();
            Sky.rest(sky); // nobody saw the movement, so nothing gets darker after it
            saveNow();
            Sound.setVisible(sound, false);
            hear(); // no frame does it now, and the end of a drag is a part of it
        }

        /** `changes`: what the browser says has another size. Without it, it is the stage. */
        function onSize(changes) {
            if (changes && !changes.some(function (one) { return one.target === stage; })) { onSpace(); return; } // the camera does not know it
            const width = stage.clientWidth, height = stage.clientHeight;
            if (!(width > 0 && height > 0)) return; // hidden
            size = { width: width, height: height };
            isSpaceOld = true;
            // The minimap lies over the right side; a narrow map has no room to leave it free.
            isMeasured = false;
            C.resize(camera, width, height, { right: width > 900 ? 190 : 0 }, clock());
            if (scene) S.resize(scene, width, height, reach);
            wake();
        }

        // What the page can do.

        const api = {
            /** There can be newer data. */
            load: function () { load(); },
            /** Everything that the App has now is read, or could not be. */
            newest: function () { return new Promise(function (resolve) { readers.push(resolve); load(); }); },
            tryAgain: function () { if (rendererError) { rendererError = null; awaitLook(); wake(); } if (phase === 'failed') setPhase('loading'); loadError = null; note(); load(); },
            /** False while something else is shown in place of the map. Nothing is loaded or drawn then. */
            setShown: function (on) { if (shown === on) return; shown = on; if (!on) endAsked(false); onVisibility(); if (on) onSize(); },
            /**
             * True while something lies over the map, and its timeline and the panel are still in use. The map is not drawn but for drawStill, its camera does not move, and no pointer and none of its own
             * keys reach it; no commit counts as seen. The playback, the data, the reports and the keys of the timeline go on. Afterwards it shows what the playback has reached.
             */
            setCovered: function (on) {
                if (isMapCovered === on) return;
                if (on) saveNow(); // what was seen up to here
                isMapCovered = on;
                stage.inert = on;
                restWatch();
                if (!on) {
                    if (isAimLate && !hold) C.resume(camera, clock());
                    isAimLate = false;
                    onSize();
                    lookAtSaves();
                    leaveEmptyPlace();
                    wake();
                    return;
                }
                dropSaves();
                endGesture(false);
                pointers.clear();
                onBlur();
                onCursorGone();
                Sky.rest(sky);
                wake(); // a playback that runs goes on
            },
            dismissNotice: function () { notice = null; note(); },

            play: function () { travel(function () { P.play(playback); }, arrived()); if (!sound.isReplay) hearStory(); },
            pause: function () { command(function () { P.pause(playback); }); },
            next: function () { travel(function () { P.next(playback); }); },
            previous: function () { travel(function () { P.previous(playback); }); },
            replay: function () { travel(function () { P.replay(playback); setFollowing(true); }); hearStory(); },
            /** The choice is that of the browser, for every context. */
            setSound: function (on) {
                State.keepSound(storage, on);
                heard.length = 0;
                Sound.setOn(sound, on, playback);
                if (on) hearStory();
                note(); // `changed` does not say that it waits for the browser
            },
            /** The theatre mode. Also a choice of the browser. After a failure of the map it is only the choice: "Try again" draws. */
            setTheatre: function (on) {
                unkeptTheatre = State.keepTheatre(storage, on) ? null : on;
                isTheatreOn = on;
                markSky();
                awaitLook();
                Sky.rest(sky);
                note();
                wake();
            },
            /** The start of the branch, and nothing plays. */
            first: function () { travel(function () { P.stopAt(playback, 0); }); },
            /** Now, with Live as it is. */
            last: function () { travel(function () { P.toNow(playback); }); },
            goLive: function () { travel(function () { P.goLive(playback); }, true); },
            /** "This commit" in place of "Branch to here". Nothing else changes by it. */
            setShowsCommit: function (on) { state = State.capture(state, { showsCommit: on }); note(); save(); wake(); },
            setSpeed: function (speed) { command(function () { P.setSpeed(playback, speed); }); },
            /** False when the commit is not on the timeline: then nothing happens. */
            goTo: function (repositoryId, sha) { const s = scene ? stepOf(repositoryId, sha) : -1; if (s >= 0) travel(function () { P.seek(playback, s + 1); }); return s >= 0; },

            zoom: function (way) { if (scene) moveMap(function () { C.zoomAt(camera, size.width / 2, size.height / 2, way > 0 ? KEY_ZOOM : 1 / KEY_ZOOM); }); },
            fit: function () { if (scene) showWhole(); },
            setFollowing: function (on) { if (!scene) return; letGo(); setFollowing(on); lookAtSaves(); note(); save(); wake(); },
            resetLayout: function () {
                if (!scene) return;
                state = State.resetLayout(state);
                outline.version++;
                run(function (job) {
                    return arrange(job, model, null, null).then(function () {
                        if (!isCurrent(job)) return;
                        if (arrived()) C.expect(camera, 'overview'); else if (camera.wanted !== 'overview') expectCommit(); // what it showed last was at another place
                        // A camera at the held file went with it. Elsewhere nothing is where it was, so it is the whole map.
                        if (hold) { if (selected < 0 || !isStillThere(selected)) C.lookAtWhole(camera, clock()); } else if (camera.following) C.follow(camera, clock()); else C.fit(camera, clock());
                        wake();
                    });
                });
            },
            unpin: function () { if (scene && selected >= 0 && L.unpin(layout, selected)) { goToPlaces(); checkHeld(); note(); save(); wake(); } },
            setAllDependencies: function (on) { state = State.capture(state, { showAllEdges: on }); if (scene) S.set(scene, { showAllDependencies: on }); note(); save(); wake(); },

            select: function (repositoryId, path) { const node = scene ? nodeAt(repositoryId, path) : -1; if (node >= 0) goToNode(node); },
            /** A file of another view of the page. An uncommitted one is shown at Now, with Live as it is, and no story plays on. False, or a promise of it, when not even its repository is on the map. */
            showFile: function (repositoryId, path, isUncommitted, isAsked) {
                endAsked(false);
                if (!scene) return false;
                // The page was left with the file that is selected here: the map stays where it was.
                if (!isAsked && selectedAt && selectedAt.repositoryId === repositoryId && selectedAt.path === path) { showInOutline(selected); return true; }
                if (!isUncommitted) return showFile(repositoryId, path);
                return showAtNow(repositoryId, path);
            },
            /** The next file (1) or the one before (-1): through the files of a commit, then through the commit beside it, and after the last one through what is not committed. */
            stepFile: function (way) { stepFile(way); },
            /**
             * A row of the outline or of the working changes: as select, but for a folder or a repository the camera goes on following when it does. A file without a place leads to its
             * folder or its repository, and the report says so. False, or a promise of it, when that is not there either; then nothing is selected.
             */
            visit: function (repositoryId, path) {
                if (!scene) return false;
                const node = nodeAt(repositoryId, path);
                // On the way to Now a new file has no place yet. It is not waited for: the map goes there at once.
                if ((node < 0 || M.isSilent(model, node)) && P.status(playback).isNow && !arrived() && !playback.drag) { endAsked(true); return showAtNow(repositoryId, path); }
                const at = nearestOf(repositoryId, path), isMissing = at !== node;
                if (at < 0) { choose(-1); return false; }
                // The second click on the same row shows where it is in the whole map, and the next one goes there again.
                const isBack = at === selected && (isMissing ? missing !== null && missing.path === path : missing === null) && isNear(at);
                choose(at);
                keepMissing(at, repositoryId, path);
                if (isBack) lookAtWhole(); else if (camera.following) lookAt(at); else focusNode(at);
                return true;
            },
            /** Selects a file by its path below the folder of the context. False when no commit here has it. */
            selectFile: function (path) {
                const r = scene ? model.manifest.repositories.findIndex(function (info) { return path.toLowerCase().startsWith(info.name.toLowerCase() + '/'); }) : -1;
                const node = r < 0 ? -1 : nodeAt(model.manifest.repositories[r].id, path.slice(model.name[r].length + 1));
                if (node < 0) return false;
                goToNode(node);
                return true;
            },
            clearSelection: function () { if (scene) selectNode(-1); },

            /** Marks what fits the text. '' ends the search and goes back to what was shown before it. */
            search: function (text) {
                if (text === '') { clearSearch(); note(); wake(); return; }
                if (!scene) { query.text = text; return; }
                if (!query.before) query.before = whereNow();
                find(text);
                note();
                wake();
            },
            showResult: function (index) { if (scene && query.result) { showResult(index); note(); } },
            stepResult: function (way) {
                const count = scene && query.result ? query.items.length : 0;
                if (count > 0) { showResult(query.index < 0 ? (way > 0 ? 0 : count - 1) : (query.index + way + count) % count); note(); }
            },

            /** Scrolls a row of a list into view. */
            reveal: function (id) { const row = page.getElementById(id); if (row) row.scrollIntoView({ block: 'nearest' }); },
            /** The row that the outline follows comes into view, away from the edges. The focus stays where it is. */
            revealFollowed: function (id) {
                const row = page.getElementById(id), list = row && row.closest('[data-activity-outline]');
                if (!list) return;
                const at = row.getBoundingClientRect(), top = at.top - list.getBoundingClientRect().top;
                if (top >= at.height && top + 2 * at.height <= list.clientHeight) return;
                const way = Math.round(top - list.clientHeight / 3);
                noteScroll(list, way);
                list.scrollBy({ top: way, behavior: motion.matches ? 'auto' : 'smooth' });
            },
            /** The outline is in the page with its rows, or lists something else now. */
            outlineShown: function () {
                beginTrail();
                const list = scene ? listOfOutline() : null;
                if (hold && list && listsCommits(list)) { if (playback.position > 0) goInOutline(rowOfStep(playback.position - 1), true, false); } // the file is not in this list, and the camera follows
                else if (scene && (hold || !camera.following)) showInOutline(selected);
                note();
            },
            outline: function (offset, count) { return scene ? part(outlineNodes(), offset, count, outlineRow) : nothing(); },
            /** The icon of a file in the outline: it is selected, and the page opens it as with a double click on the map. */
            openFile: function (repositoryId, path) {
                const node = scene ? nodeAt(repositoryId, path) : -1;
                if (node < 0) return;
                choose(node);
                openFile(node);
            },
            toggleOutline: function (repositoryId, path) {
                const key = keyOf(repositoryId, path), node = scene ? nodeAt(repositoryId, path) : -1;
                if (node < 0) return;
                const isOpen = isListed(node, key), found = matching();
                if (found) {
                    if (isOpen) { query.open.delete(key); query.shut.add(key); } else { query.open.add(key); query.shut.delete(key); }
                } else {
                    setOpenInTree(ofCommit(), key, !isOpen);
                    save();
                }
                outline.version++;
                note();
            },
            /** Whether the panel lists the commits. The page has it already; it is kept for the next visit. */
            keepPanel: function (listsCommits) { state = State.capture(state, { listsCommits: listsCommits }); save(); },
            commits: function (offset, count) { return scene ? part(outlineSteps(), offset, count, commitRow) : nothing(); },
            history: function (repositoryId, path, offset, count) {
                const node = scene ? nodeAt(repositoryId, path) : -1;
                if (node < 0) return nothing();
                return part(historyOf(node), offset, count, function (h) { return Object.assign(commitRow(h.step), { kind: h.kind, net: h.net, from: h.from >= 0 ? clean(M.pathOf(model, h.from), 4096) : null }); });
            },
            files: function (repositoryId, sha, offset, count) {
                const s = scene ? stepOf(repositoryId, sha) : -1;
                if (s < 0) return nothing();
                const events = Array.from({ length: model.stepEventCount[s] }, function (_, i) { return model.stepFirstEvent[s] + i; });
                return part(events, offset, count, function (e) {
                    const path = M.pathOf(model, model.eventNode[e]), from = model.eventKind[e] === M.KIND.renamed || model.eventKind[e] === M.KIND.copied ? model.eventFrom[e] : -1;
                    return { path: path, title: clean(path, 4096), kind: model.eventKind[e], net: model.eventNet[e], from: from >= 0 ? clean(M.pathOf(model, from), 4096) : null };
                });
            },
            /** The commits that a merge brought, from the first one to the end of the next page when `more`. */
            sideCommits: async function (repositoryId, sha, more) {
                if (!scene) return { problem: '', rows: [], hasMore: false };
                const own = model, known = M.sideCommits(own, repositoryId, sha);
                let problem = '';
                if (known.nextOffset !== null && (more || known.commits.length === 0)) {
                    problem = await answer(async function () {
                        const got = await askAlone('side/' + encodeURIComponent(own.generation) + '/' + repositoryId + '/' + sha + '?offset=' + known.nextOffset);
                        M.addSideCommits(own, got, known.nextOffset);
                    });
                }
                const now = M.sideCommits(own, repositoryId, sha);
                return {
                    problem: problem, hasMore: now.nextOffset !== null,
                    rows: now.commits.map(function (c) { return { sha: c.sha, subject: clean(c.subject, 1000), author: clean(c.author), when: whenOf(c.committedAt), fileCount: c.fileCount, isMerge: (c.flags & 1) !== 0, isCut: (c.flags & 4) !== 0 }; })
                };
            },

            /**
             * Edits that are not committed: [{ repositoryId, count, state, version }], count null when it is not known. `state` is Known, TooMany, NoCheckout or Unknown,
             * and `version` that of the list behind it, as text. `isNothing`: it is known of each checkout that nothing in it is uncommitted.
             */
            setPending: function (counts, isNothing) {
                const wasClean = scene !== null && arrived() && isClean;
                pending.clear();
                isClean = isNothing === true;
                counts.forEach(function (c) { if (c.count !== null && c.count !== undefined) pending.set(c.repositoryId, c.count); });
                uncommitted = State.pendingStatus(uncommitted, counts);
                if (scene) { findUncommitted(wasClean); askLists(); answerAsked(); note(); wake(); }
            },
            /** The uncommitted files of a repository, or of all with 0, in a folder when one is given; and whether that is known now for the repository: Known, TooMany, NoCheckout or Unknown. */
            uncommitted: function (repositoryId, offset, count, folder) {
                return Object.assign(part(uncommittedIn(repositoryId, folder || ''), offset, count, uncommittedRow), { state: State.pendingState(uncommitted.get(repositoryId)) });
            },
            /** The page lists the files of a commit that the merge at this moment brought in. The map stays at the merge. The same one again, and every movement of the playback, leads back to it. */
            showSideCommit: function (repositoryId, sha) {
                const at = scene ? describeStop().moment : null, s = model ? model.position - 1 : -1;
                const commit = at && at.repositoryId === repositoryId ? M.sideCommits(model, repositoryId, model.stepSha[s]).commits.find(function (c) { return c.sha === sha; }) : null;
                if (!commit) return;
                // With newer data the map does not know it any more, so its words are kept with it.
                sideCommit = at.sha === sha ? null : { repositoryId: repositoryId, merge: model.stepSha[s], sha: sha, commit: commit };
                note();
            },

            dispose: function () {
                if (disposed) return;
                timeline.dispose(); // ends a drag, and what it shows is stored then
                endGesture(false);
                saveNow();
                disposed = true;
                endAsked(false);
                if (loading) loading.controller.abort();
                loading = null;
                requests.forEach(function (r) { r.controller.abort(); });
                requests.clear();
                if (frameRequest) window.cancelAnimationFrame(frameRequest);
                frameRequest = 0;
                timers.forEach(function (t) { window.clearTimeout(t); });
                timers.clear();
                removals.splice(0).forEach(function (remove) { remove(); });
                waiters.concat(readers).forEach(function (resolve) { resolve(); });
                waiters.length = readers.length = 0;
                pointers.clear();
                stopRenderer();
                root.toggleAttribute('data-activity-opened', false);
                parts.map.replaceChildren();
                scene = layout = moment = placed = model = madeUp = firstCommits = null;
                heard.length = 0;
                Sound.dispose(sound);
            }
        };
        // After the end nothing answers any more: a call of the page can still be on its way.
        Object.keys(api).forEach(function (name) { const act = api[name]; api[name] = function () { return disposed ? null : act.apply(api, arguments); }; });

        stage.inert = isMapCovered;
        timeline = options.timeline.mount(options.timelineElement, {
            begin: function () { letGo(); const r = P.beginSeek(playback); tick(); return r; },
            preview: function (position) { const r = P.preview(playback, position); tick(); wake(); return r; },
            commit: function () { return endDrag(P.endSeek); },
            cancel: function () { return endDrag(P.cancelSeek); }
        });
        function endDrag(end) { const r = end(playback); tick(); free(); lookAtSaves(); save(); note(); wake(); return r; }

        ['pointermove', 'pointerdown', 'pointerup', 'wheel', 'touchmove', 'keydown', 'scroll'].forEach(function (type) {
            surfaces.forEach(function (part) { if (part === root || !root.contains(part)) listen(part, type, onHand, { capture: true, passive: true }); });
        });
        const first = { capture: true, passive: true };
        ['pointermove', 'pointerover'].forEach(function (type) { listen(stage, type, onCursor, first); });
        listen(stage, 'pointerdown', onPress, first);
        listen(stage, 'pointerleave', onCursorGone);
        if (viewButtons) {
            const both = viewButtons.parentElement;
            ['pointermove', 'pointerover'].forEach(function (type) { listen(both, type, onCursorAround, first); });
            listen(both, 'pointerdown', function () { tools.reveal(); }, first);
            listen(both, 'pointerleave', function () { tools.release('view'); });
            ['focusin', 'focusout'].forEach(function (type) { listen(viewButtons, type, syncFocus); });
        }
        ['pointermove', 'pointerup', 'pointercancel'].forEach(function (type) { listen(page, type, onPressEnd, first); });
        listen(window, 'blur', onBlur);
        if (parts.handle) listen(parts.handle, 'pointerdown', function (e) { bars.hold('drag', e.pointerId); }, first); // until onPressEnd or onBlur: the script of the splitter has the drag itself
        if (parts.panel) {
            ['wheel', 'touchmove', 'keydown', 'pointerdown'].forEach(function (type) { listen(parts.panel, type, onPanelHand, first); });
            ['touchstart', 'touchmove'].forEach(function (type) { listen(parts.panel, type, onPanelTouch, first); });
            // Only with capture: a scroll and its end do not go up from the list that scrolls.
            listen(parts.panel, 'scroll', onPanelScroll, first);
            listen(parts.panel, 'scrollend', onPanelScrollEnd, first);
        }
        // Their own scroll and not that of something in them: a list of the panel moves nothing of the map.
        if (parts.space) [stage.parentElement, main].forEach(function (part) { if (part) listen(part, 'scroll', onSpace, { passive: true }); });
        ['focusin', 'focusout'].forEach(function (type) { listen(stage, type, syncFocus); });
        listen(stage, 'pointerdown', onPointerDown);
        listen(stage, 'pointermove', onPointerMove);
        listen(stage, 'pointerup', onPointerUp);
        listen(stage, 'pointerleave', hover);
        listen(stage, 'pointercancel', onPointerLost);
        listen(stage, 'lostpointercapture', onPointerLost);
        listen(stage, 'wheel', onWheel, { passive: false });
        listen(parts.minimap, 'pointerdown', onMinimapDown);
        listen(parts.minimap, 'pointermove', onMinimapMove);
        ['pointerup', 'pointercancel', 'lostpointercapture'].forEach(function (type) { listen(parts.minimap, type, onMinimapEnd); });
        listen(parts.minimap, 'wheel', onMinimapWheel, { passive: false });
        listen(page, 'keydown', allowSound, { capture: true, passive: true });
        listen(page, 'pointerup', allowSound, { capture: true, passive: true }); // also beside the map: the browser asks for a press in the page
        listen(page, 'keydown', onKeyDown);
        listen(page, 'visibilitychange', onVisibility);
        listen(window, 'pagehide', saveNow);
        listen(motion, 'change', function () { P.setReducedMotion(playback, motion.matches); C.setReducedMotion(camera, motion.matches); if (scene) S.set(scene, { reducedMotion: motion.matches }); tick(); wake(); });
        // Another screen or another zoom can change the pixel ratio and not the size. A question to the browser knows one ratio only, so each change asks a new one.
        let ratio = null;
        function onRatio() {
            if (ratio) ratio.removeEventListener('change', onRatio);
            ratio = window.matchMedia('(resolution: ' + window.devicePixelRatio + 'dppx)');
            ratio.addEventListener('change', onRatio);
            wake();
        }
        onRatio();
        removals.push(function () { ratio.removeEventListener('change', onRatio); });
        const sizes = new ResizeObserver(onSize), sights = new IntersectionObserver(function (entries) {
            const was = inSight.size > 0;
            entries.forEach(function (one) { if (one.isIntersecting) inSight.add(one.target); else inSight.delete(one.target); }); // the last word about each is the newest
            if (was !== inSight.size > 0) onVisibility();
        });
        sizes.observe(stage);
        if (parts.space) [parts.space, main].forEach(function (part) { if (part) sizes.observe(part); });
        // The full page can come and go without another size of anything here.
        const looks = new MutationObserver(function () {
            const now = root.classList.contains(EXPANDED);
            if (now !== isExpanded) { isExpanded = now; onSpace(); }
        });
        looks.observe(root, { attributes: true, attributeFilter: ['class'] });
        [root, options.timelineElement].forEach(function (part) { sights.observe(part); }); // and not only the map: in a low window it can be scrolled away while the timeline is used
        removals.push(function () { sizes.disconnect(); sights.disconnect(); looks.disconnect(); });
        onSize();
        awaitLook();
        root.toggleAttribute('data-activity-opened', true);
        Sound.setVisible(sound, isVisible());
        // After a change of the page this is a new map in the same document. What the person pressed there before still counts for the browser, and in Live perhaps nobody presses anything more.
        const activation = window.navigator.userActivation;
        if (activation && activation.hasBeenActive) allowSound();
        note();
        load();
        return api;
    }

    // For the page, also without a view.

    /** The page can be on the screen for seconds before it has a map, so the choice has to be known before. */
    function markSky() { window.document.documentElement.toggleAttribute('data-activity-sky', unkeptTheatre ?? activity.state.hasTheatre(storage)); }

    function remembered(workspaceId, contextId) {
        markSky(); // another tab can have changed it
        const state = activity.state.open(storage, workspaceId, contextId).state;
        // The panel is drawn with the rest before the map is there.
        return { isNow: state.isNow, selected: state.selected, listsCommits: state.listsCommits };
    }

    /** For Settings: { names, chosen, canRead }. canRead: false when the browser does not say what was chosen, and every map has `chosen` then. */
    function soundThemes() {
        const kept = activity.state.soundThemeOf(storage);
        return { names: Object.keys(activity.sound.PRESETS), chosen: activity.sound.themeOf(kept), canRead: kept !== null };
    }

    /** For every map that opens from now on. False when the browser does not keep it. */
    function keepSoundTheme(name) { return activity.state.keepSoundTheme(storage, name); }

    markSky();
    window.Blazor?.addEventListener('enhancedload', markSky); // a navigation gives the document the attributes of the new page
    activity.host = { mount: mount, remembered: remembered, soundThemes: soundThemes, keepSoundTheme: keepSoundTheme };
})();
