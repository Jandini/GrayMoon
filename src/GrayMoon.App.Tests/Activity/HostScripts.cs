using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// <c>activity-host.js</c> with all modules it uses, on a stand-in for the page: elements, timers, frames, requests, storage and a renderer that only
/// counts. Time goes on only with <see cref="Go"/>, so a test decides when an answer arrives.
/// </summary>
internal sealed class HostScripts
{
    public ActivityScripts Scripts { get; } = PlaybackScripts.Create();

    public HostScripts(string data = "gmThree('g1', 6)")
    {
        Scripts.Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-state.js")));
        Scripts.Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-sound.js")));
        Scripts.Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-fade.js")));
        Scripts.Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-sky.js")));
        Scripts.Run(Page);
        Scripts.Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-host.js")));
        Scripts.Run($"server.data = {data};");
    }

    /// <summary>Time in steps of a frame. What is waiting at each step runs in it.</summary>
    public HostScripts Go(int milliseconds = 200)
    {
        for (var passed = 0; passed < milliseconds; passed += 16)
            Scripts.Run("gmTurn(16);");
        return this;
    }

    public HostScripts Run(string script)
    {
        Scripts.Run(script);
        return this;
    }

    /// <summary>Mounts the view and loads.</summary>
    public HostScripts Open(int milliseconds = 400) => Run("gmMount();").Go(milliseconds);

    public T Get<T>(string expression) => Scripts.Get<T>(expression);
    public string Text(string expression) => Scripts.Text(expression);
    public double Number(string expression) => Scripts.Number(expression);
    public bool Is(string expression) => Scripts.Is(expression);

    private const string Page = """
        var world = { now: 1000, timers: new Map(), frames: new Map(), next: 1, listeners: 0, observers: 0, warnings: [], down: new Set() }; // down: the pointers that are pressed
        var console = window.console = { warn: function (t) { world.warnings.push(String(t)); }, error: function (t, e) { world.warnings.push(t + ' ' + (e && e.message)); }, log: function () {} };
        window.performance = { now: function () { return world.now; } };
        window.devicePixelRatio = 1;
        window.navigator = { userActivation: { hasBeenActive: false } }; // whether the person pressed anything since the page was loaded
        window.setTimeout = function (act, ms) { var id = world.next++; world.timers.set(id, { act: act, at: world.now + (ms || 0) }); return id; };
        window.clearTimeout = function (id) { world.timers.delete(id); };
        window.requestAnimationFrame = function (act) { var id = world.next++; world.frames.set(id, act); return id; };
        window.cancelAnimationFrame = function (id) { world.frames.delete(id); };

        /** An event goes as in a browser: first down to its element through those that listen with capture, then up through the others. What stops it lets the same element hear it to the end. A scroll does not go up: above its element only those hear it that listen with capture. The key of an event that names none is empty. */
        function gmTarget(more) {
            var list = [];
            function isCapture(how) { return how === true || !!(how && how.capture); }
            return Object.assign({ fired: list,
                addEventListener: function (t, h, how) { list.push([t, h, isCapture(how)]); world.listeners++; },
                removeEventListener: function (t, h, how) { var i = list.findIndex(function (l) { return l[0] === t && l[1] === h && l[2] === isCapture(how); }); if (i < 0) throw new Error('not there: ' + t); list.splice(i, 1); world.listeners--; },
                fire: function (t, e) {
                    var event = Object.assign({ type: t, key: '', defaultPrevented: false, isStopped: false, preventDefault: function () { event.defaultPrevented = true; }, stopPropagation: function () { event.isStopped = true; } }, e || {});
                    if (t === 'pointerdown') world.down.add(event.pointerId); else if (t === 'pointerup' || t === 'pointercancel') world.down.delete(event.pointerId);
                    var way = [];
                    for (var at = this; at; at = at.up) way.push(at);
                    function hear(at, capture) { if (!event.isStopped) at.fired.slice().forEach(function (l) { if (l[0] === t && l[2] === capture) l[1](event); }); }
                    way.slice().reverse().forEach(function (one) { hear(one, true); });
                    way.slice(0, t === 'scroll' || t === 'scrollend' ? 1 : way.length).forEach(function (one) { hear(one, false); });
                    return event;
                }
            }, more || {});
        }
        /** Something the App lays over the page. A closed one can stay in the page: display and visibility of the style say so. */
        function gmOver(mark, display, visibility) {
            return { mark: mark, visibility: visibility || 'visible', getClientRects: function () { return display === 'none' ? [] : [{}]; } };
        }
        /** `looks`: the pseudo-classes that it matches, for example ':focus-visible'; null: the browser does not know such a selector. */
        function gmElement(tag) {
            var children = [], classes = new Set();
            return gmTarget({ classList: { contains: function (c) { return classes.has(c); }, toggle: function (c, on) { if (on) classes.add(c); else classes.delete(c); } }, tag: tag || 'div', attributes: {}, style: {}, textContent: '', isConnected: true, children: children, looks: [],
                matches: function (s) { if (!this.looks) throw new Error('no such selector'); return this.looks.indexOf(s) >= 0; },
                setAttribute: function (n, v) { this.attributes[n] = v; }, toggleAttribute: function (n, on) { if (on) this.attributes[n] = ''; else delete this.attributes[n]; },
                appendChild: function (one) { if (one.parent) one.remove(); one.parent = this; children.push(one); }, remove: function () { var at = this.parent ? this.parent.children.indexOf(this) : -1; if (at >= 0) this.parent.children.splice(at, 1); this.parent = null; },
                replaceChildren: function () { children.length = 0; children.push.apply(children, arguments); },
                closest: function (s) { return s.split(',').some(function (p) { return p.trim() === tag || p.trim() === '[' + tag + ']'; }) ? this : this.up && this.up.closest ? this.up.closest(s) : null; },
                contains: function (e) { return e !== page.body && !e.isOutside; }, getBoundingClientRect: function () { return { left: 10, top: 20 }; },
                setPointerCapture: function () {}, scrollIntoView: function () { world.revealed = this; } });
        }
        var page = gmTarget({ hidden: false, body: gmElement('body'), documentElement: gmElement('html'), over: [], createElementNS: function (_, tag) { return gmElement(tag); },
            querySelectorAll: function (s) { return page.over.filter(function (o) { return s.split(',').some(function (p) { return p.trim() === o.mark; }); }); }, querySelector: function (s) { return this.querySelectorAll(s)[0] || null; }, getElementById: function () { return null; } });
        page.activeElement = page.body;
        window.document = page;
        world.navigated = []; // who hears that Blazor went to another page
        window.Blazor = { addEventListener: function (name, act) { if (name === 'enhancedload') world.navigated.push(act); } };
        Object.assign(window, gmTarget());
        var motion = gmTarget({ matches: false });
        // A question about the ratio is answered for the ratio of that moment. `gmRatio` is another screen or another zoom of the browser.
        var ratios = [];
        window.matchMedia = function (query) {
            if (query.indexOf('resolution') < 0) return motion;
            var ratio = gmTarget({ query: query, matches: query === '(resolution: ' + window.devicePixelRatio + 'dppx)' });
            ratios.push(ratio);
            return ratio;
        };
        /** These elements are on the screen or scrolled away, as far as the host asked for them. */
        function gmSights(isThere, parts) { var heard = parts.filter(function (e) { return world.sights.seen.indexOf(e) >= 0; }); if (heard.length > 0) world.sights.act(heard.map(function (e) { return { target: e, isIntersecting: isThere }; })); }
        function gmRatio(value) { window.devicePixelRatio = value; ratios.slice().forEach(function (r) { var now = r.query === '(resolution: ' + value + 'dppx)'; if (now !== r.matches) { r.matches = now; r.fire('change'); } }); }
        function Observer(act) { this.act = act; world.observers++; world.last = world.last || {}; }
        Observer.prototype = { observe: function (e) { (this.seen = this.seen || []).push(e); }, disconnect: function () { world.observers--; } };
        var ResizeObserver = window.ResizeObserver = function (act) { Observer.call(this, act); world.sizes = this; }, IntersectionObserver = window.IntersectionObserver = function (act) { Observer.call(this, act); world.sights = this; };
        var MutationObserver = window.MutationObserver = function (act) { Observer.call(this, act); world.looks = this; };
        ResizeObserver.prototype = IntersectionObserver.prototype = MutationObserver.prototype = Observer.prototype;
        window.DOMPoint = function (x, y) { this.x = x; this.y = y; this.matrixTransform = function (m) { return m(this); }; };
        var DOMPoint = window.DOMPoint;
        window.getComputedStyle = function (e) { return { visibility: e && e.visibility, getPropertyValue: function (name) { return ' ' + name + ' '; } }; };
        var AbortController = window.AbortController = function () { var c = this; c.signal = { aborted: false, handlers: [] }; c.abort = function () { if (c.signal.aborted) return; c.signal.aborted = true; c.signal.handlers.forEach(function (h) { h(); }); }; };

        var stored = new Map();
        window.localStorage = { get length() { return stored.size; }, key: function (i) { return Array.from(stored.keys())[i]; }, getItem: function (k) { return stored.has(k) ? stored.get(k) : null; },
            setItem: function (k, v) { stored.set(k, String(v)); }, removeItem: function (k) { stored.delete(k); } };

        // The App. `answers`: what is asked now; an answer comes with the next turn. `change(url)` returns { status, body } in place of the data, 'never', or nothing.
        var server = { data: null, asked: [], open: [], most: 0, change: function () { return null; } };
        window.fetch = function (url, options) {
            server.asked.push(url);
            return new Promise(function (resolve, reject) {
                var request = { url: url, resolve: resolve };
                server.open.push(request);
                server.most = Math.max(server.most, server.open.length);
                options.signal.handlers.push(function () { var i = server.open.indexOf(request); if (i >= 0) { server.open.splice(i, 1); reject(new Error('aborted')); } });
            });
        };
        function gmAnswer(url) {
            var changed = server.change(url), rest = url.split('/activity/')[1], parts = rest.split('/'), data = server.data;
            if (changed) return changed;
            if (parts[0] === 'manifest') return { status: 200, body: data.manifest };
            if (parts[0] !== 'tree' && parts[1] !== encodeURIComponent(data.manifest.projectionGeneration)) return { status: 409, body: { detail: 'gone' } };
            if (parts[0] === 'paths') return { status: 200, body: data.pathPages[Number(parts[2])] };
            if (parts[0] === 'chunks') return { status: 200, body: data.chunks[Number(parts[2])] };
            return { status: 404, body: { detail: 'Not in this test.' } };
        }
        /** `stamp`: the time of the frame, when it is not that of the callback. */
        function gmTurn(ms, stamp) {
            world.now += ms;
            server.open.splice(0).forEach(function (request) {
                var answer = gmAnswer(request.url);
                if (answer === 'never') { server.open.push(request); return; }
                request.resolve({ ok: answer.status === 200, status: answer.status, json: function () { return Promise.resolve(gmCopy(answer.body)); } });
            });
            Array.from(world.timers).forEach(function (t) { if (t[1].at <= world.now && world.timers.has(t[0])) { world.timers.delete(t[0]); t[1].act(); } });
            var frames = Array.from(world.frames); world.frames.clear();
            frames.forEach(function (f) { f[1](stamp === undefined ? world.now : stamp); });
        }

        // look: whether the renderer has the look with stars, looks: each one that was asked for. stars: a copy of the sky in the last picture, area: what it got of the free area.
        // holder: the element that has the canvas now, places: how often it was moved. steps: what was done to it, one after the other.
        var drawing = { area: undefined, holder: null, places: 0, steps: [], made: 0, ended: 0, draws: 0, list: null, sizes: [], at: null, tokens: '', unready: 0, look: null, looks: [], changed: 0, stars: null, starsFail: false };
        window.grayMoonActivity.renderer = {
            theme: function (read, choice) { drawing.tokens = read('--bg-primary'); drawing.looks.push(choice.stars); return { stars: choice.stars, shade: choice.stars ? { light: 0.35, inside: 15, width: 48 } : null }; },
            create: function () {
                var own = gmElement('canvas');
                function putIn(container) { container.appendChild(own); drawing.holder = container; }
                drawing.made++;
                return {
                    init: function (c, theme, ask) { drawing.ask = ask; drawing.look = theme.stars; putIn(c); },
                    setLook: function (theme) { drawing.look = theme.stars; drawing.changed++; drawing.steps.push('look'); },
                    place: function (c) { if (drawing.placeFails) throw new Error('It cannot be moved.'); drawing.places++; drawing.steps.push('place'); putIn(c); },
                    resize: function (w, h, d) { drawing.sizes.push([w, h, d]); drawing.steps.push('resize'); },
                    draw: function (list, t, stars, area) {
                        if (drawing.fails || drawing.starsFail && stars) throw new Error('The GPU is gone.');
                        drawing.stars = stars && Object.assign({}, stars); drawing.area = area; drawing.draws++; drawing.list = list; drawing.at = t; drawing.steps.push('draw');
                        if (drawing.unready > 0) { drawing.unready--; return true; }
                    },
                    dispose: function () { drawing.ended++; own.remove(); }
                };
            }
        };

        // Three repositories with `count` commits each, one after the other in time.
        function gmThree(generation, count, more) {
            var names = ['api', 'web', 'lib'];
            return gmData(generation, names.map(function (name, i) {
                return Object.assign({ id: i + 1, name: name, dependsOn: i === 1 ? [1] : [], commits: gmRange(0, count).map(function (c) { return { sha: name + c, at: 1000 * c + 100 * i, by: i ? 'Bob' : 'Ada', files: [(c ? 'M' : 'A') + ' src/' + name + '.cs', 'A docs/' + name + c + '.md'] }; }) }, (more || {})[name] || {});
            }), 6);
        }

        var parts = {}, reports = [], calls = [], shown = [], host = null, timelineCalls = null, timelineEnds = 0;
        // Where things are on the screen: left, top, width and height. Without a place of its own the body is where the stage is, and the panel is closed. The space of the usual page is that of the body.
        // `lost` moves the page host away from where its style says. `missing`: the parts that this page does not have.
        var places = { stage: [10, 20], body: null, panel: [0, 0, 0, 0], main: [0, 0, 1200, 900], article: [0, 56, 1200, 844], lost: [0, 0] }, missing = [], article = gmElement('article'), main = gmElement('main'), pageSpace = gmElement();
        function gmBox(left, top, width, height) { return { left: left, top: top, width: width, height: height, right: left + width, bottom: top + height }; }
        function gmPlace(name) { var stage = parts.stage, at = places[name === 'space' && !places.space ? 'body' : name] || places.stage.concat(stage.clientWidth, stage.clientHeight); if (name === 'space') drawing.steps.push('boxes'); return gmBox.apply(null, at); }
        function gmPlaced(name) { return { getBoundingClientRect: function () { return gmPlace(name); } }; }
        Object.assign(main, gmPlaced('main'), { up: page });
        Object.assign(article, gmPlaced('article'), { up: main });
        pageSpace.getBoundingClientRect = function () { var s = this.style; return gmBox(parseFloat(s.left || 0) + places.lost[0], parseFloat(s.top || 0) + places.lost[1], parseFloat(s.width || 0), parseFloat(s.height || 0)); };
        /** The size of the stage goes with its place. The browser tells the host of it with `gmSized`, the way it does: with what has another size. */
        function gmStageAt(left, top, width, height) { places.stage = [left, top]; parts.stage.clientWidth = width; parts.stage.clientHeight = height; }
        function gmSized() { world.sizes.act(Array.from(arguments).map(function (one) { return { target: one }; })); }
        /** The panel beside the map, 22rem wide with its border, and the splitter of 6 px. */
        function gmPanelBeside() { places.body = [9, 19, 1360, 702]; places.panel = [10, 20, 352, 700]; gmStageAt(368, 20, 1000, 700); }
        /** The panel below the map, in a body that scrolls: the map is `gone` px above its upper edge. */
        function gmPanelBelow(gone) { places.body = [10, 20, 600, 500]; places.panel = [10, 320 - gone, 600, 400]; gmStageAt(10, 20 - gone, 600, 300); }
        /** The whole page belongs to the map, or not: the class of the section, which the browser tells the host of. */
        function gmExpand(on) { root.classList.toggle('branch-activity--expanded', on); if (world.looks) world.looks.act([]); }
        function isTheatre() { return 'data-activity-theatre' in root.attributes; }
        function isUsed() { return 'data-activity-panel-used' in root.attributes; }

        var root = Object.assign(gmElement('section'), { ownerDocument: page, up: article, querySelector: function (s) { var name = /"(\w+)"/.exec(s)[1]; if (missing.indexOf(name) >= 0) return null; if (parts[name]) return parts[name];
            parts[name] = Object.assign(gmElement(name === 'minimap' || name === 'tools' ? 'data-activity="' + name + '"' : undefined), { clientWidth: world.isNotShown ? 0 : 1000, clientHeight: world.isNotShown ? 0 : 700, parentNode: gmElement() });
            // The stage lies in the root, and the root in the page: what happens on the map is heard there too.
            if (name === 'stage') Object.assign(parts.stage, { up: root, parentElement: Object.assign(gmElement(), gmPlaced('body'), { up: root }), getBoundingClientRect: function () { return gmBox(places.stage[0], places.stage[1], this.clientWidth, this.clientHeight); } });
            if (name === 'space') Object.assign(parts.space, gmPlaced('space'), { up: root });
            if (name === 'panel') Object.assign(parts.panel, gmPlaced('panel'), { up: root, querySelector: function (s) { return s === '[data-activity-outline]' && world.outline || null; } });
            if (name === 'handle') parts.handle.up = root;
            // The buttons of the map and the minimap lie in the stage, and one pixel of the minimap is two units of the map.
            if (name === 'tools') parts.tools.up = parts.stage;
            if (name === 'minimap') Object.assign(parts.minimap, { up: parts.stage, getScreenCTM: function () { return { inverse: function () { return function (p) { return { x: 2 * p.x, y: 2 * p.y }; }; } }; } });
            return parts[name]; } });
        var isCut = false; // the calls to .NET fail
        function last() { return reports[reports.length - 1]; }
        /** `visit`: that of the page, which the map belongs to. */
        function gmMount(id, visit) {
            parts = {}; reports = []; calls = []; shown = []; world.down.clear();
            // The panel can be beside the map in the page: the element around both has the space and the splitter then.
            if (world.isPanelOutside) Object.assign(root.querySelector('[data-activity="panel"]'), { isOutside: true, up: article, parentElement: { querySelector: function (s) { world.around = true; return root.querySelector(s); } } });
            host = window.grayMoonActivity.host.mount(root, { isCovered: world.isCovered === true, workspaceId: 1, contextId: id || 1, visit: visit || 'a visit', timelineElement: world.timeline = gmElement(), panelElement: root.querySelector('[data-activity="panel"]'), viewButtonsElement: world.viewButtons || null, pageSpace: missing.indexOf('pageSpace') < 0 ? pageSpace : null,
                calls: { invokeMethodAsync: function (name, number, value) { if (isCut) { world.cut = (world.cut || 0) + 1; return Promise.reject(new Error('no circuit')); } if (name === 'OnReport') { reports.push(gmCopy(value)); world.reportedAt = world.now; } else calls.push([name, value === undefined ? null : gmCopy(value)]); return Promise.resolve(); } },
                timeline: { mount: function (_, handlers) { timelineCalls = handlers; return { setTrack: function (t) { shown.track = t; }, show: function (info, options) { shown.push([info.position, options.unseen, info.isNow]); }, cancel: function () { world.cutDrags = (world.cutDrags || 0) + 1; timelineCalls.cancel(); }, dispose: function () { timelineEnds++; } }; } } });
        }
        function gmScreen(repositoryId, path) {
            var nodes = drawing.list.nodes, name = path.split('/').pop();
            for (var i = nodes.count - 1; i >= nodes.under; i--) if (nodes.node[i] === gmNode(repositoryId, path)) return { x: nodes.x[i] * drawing.at.k + drawing.at.x, y: nodes.y[i] * drawing.at.k + drawing.at.y };
            throw new Error('not on the screen: ' + path);
        }
        var gmLookup = null;
        function gmNode(repositoryId, path) { gmLookup = gmLookup && gmLookup.generation === server.data.manifest.projectionGeneration ? gmLookup : gmModel(gmCopy(server.data)); return M.nodeAt(gmLookup, repositoryId, path); }
        /** An event of a pointer: `buttons` is 1 while that pointer is pressed, or what `more` says. */
        function gmPointer(event, more) { Object.assign(event, more || {}); if (event.buttons === undefined) event.buttons = world.down.has(event.pointerId) ? 1 : 0; return event; }
        function point(at, more) { return gmPointer({ pointerId: 1, button: 0, pointerType: 'mouse', clientX: at.x + 10, clientY: at.y + 20, target: parts.stage }, more); }
        function press(at, more) { parts.stage.fire('pointerdown', point(at, Object.assign({ buttons: 1 }, more || {}))); }
        function move(at, more) { parts.stage.fire('pointermove', point(at, more)); }
        function release(at, more) { parts.stage.fire('pointerup', point(at, Object.assign({ buttons: 0 }, more || {}))); }
        function key(k, target, more) { return page.fire('keydown', Object.assign({ key: k, target: target || page.body }, more || {})); }
        function mini(name, map, id, more) {
            var buttons = name === 'pointerdown' ? { buttons: 1 } : name === 'pointerup' ? { buttons: 0 } : {};
            parts.minimap.fire(name, gmPointer({ pointerId: id || 1, button: 0, pointerType: 'mouse', clientX: map.x / 2, clientY: map.y / 2, target: parts.minimap }, Object.assign(buttons, more || {})));
        }
        function middle() { return { x: (500 - drawing.at.x) / drawing.at.k, y: (350 - drawing.at.y) / drawing.at.k }; }
        /** The list of the outline is in the page: 'files' or 'commits', with room for so many rows. */
        function gmList(kind, rows) {
            // First stands the place of the rows that are scrolled away, as high as all of them.
            return world.outline = Object.assign(gmElement('data-activity-outline'), { getAttribute: function () { return kind; }, clientHeight: 20 * rows, firstElementChild: { offsetHeight: 50000 }, querySelector: function (s) { return s === '[role="treeitem"]' ? { offsetHeight: 20 } : null; } });
        }
        /** The rows of the outline, with their depth, and a star for what the shown commit changed. */
        function gmRows() { return host.outline(0, 200).rows.map(function (r) { return r.depth + ' ' + r.name + (r.isCurrent ? '*' : ''); }).join(', '); }
        /** The row that the outline goes to. */
        function gmGoal() { var f = last().outlineFollow; return f && host.outline(f.row, 1).rows[0].name; }
        function named(name) { return calls.filter(function (c) { return c[0] === name; }).map(function (c) { return c[1]; }); }
        """;
}
