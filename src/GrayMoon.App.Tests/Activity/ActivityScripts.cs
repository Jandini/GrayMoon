using System.Text.Json;
using Jint;

namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// Runs the browser modules of Branch Activity (<c>wwwroot/js/activity</c>) without a browser. The functions with the prefix <c>gm</c> below are
/// for the tests only: <c>gmData</c> writes the pieces the App would send for a few readable commits.
/// </summary>
internal sealed class ActivityScripts
{
    private readonly Engine _engine;

    /// <param name="maxStatements">The most statements one call may run: a limit for the work that is the same on every machine. 0 is no limit.</param>
    public ActivityScripts(int maxStatements = 0)
    {
        _engine = new Engine(options =>
        {
            if (maxStatements > 0)
                options.MaxStatements(maxStatements);
        });
        _engine.Execute("var window = globalThis;");
        foreach (var name in new[] { "model", "layout", "moment", "scene" })
            _engine.Execute(File.ReadAllText(Path.Combine(Conventions.ConventionSource.AppDirectory, "wwwroot", "js", "activity", $"activity-{name}.js")), $"activity-{name}.js");
        _engine.Execute(Helpers);
    }

    public ActivityScripts Run(string script)
    {
        _engine.Execute(script);
        return this;
    }

    public ActivityScripts With(string name, string json)
    {
        _engine.SetValue("gmJson", json);
        _engine.Execute($"var {name} = JSON.parse(gmJson);");
        return this;
    }

    /// <summary>The value of an expression, through JSON.</summary>
    public T Get<T>(string expression) => JsonSerializer.Deserialize<T>(_engine.Evaluate($"JSON.stringify({expression})").AsString(), JsonSerializerOptions.Web)!;

    public double Number(string expression) => _engine.Evaluate(expression).AsNumber();

    public string Text(string expression) => _engine.Evaluate(expression).AsString();

    public bool Is(string expression) => _engine.Evaluate(expression).AsBoolean();

    private const string Helpers = """
        var M = window.grayMoonActivity.model, L = window.grayMoonActivity.layout, S = window.grayMoonActivity.scene;

        // { repositories: [{ id, name, level, dependsOn, state, coverage, commits: [{ sha, at, by, subject, files: ['A src/a.txt', 'R old.txt > new.txt'] }] }] }
        // A: added, M: modified, D: deleted, R: renamed, C: copied, T: another type, U: modified back to what it was at the start.
        function gmData(generation, repositories, eventsInChunk) {
            var steps = [], tables = repositories.map(function (r, index) {
                var table = { parent: [], name: [], rows: new Map(), state: new Map() };
                function row(path) {
                    if (table.rows.has(path)) return table.rows.get(path);
                    var cut = path.lastIndexOf('/'), parent = cut < 0 ? -1 : row(path.slice(0, cut));
                    table.parent.push(parent); table.name.push(path.slice(cut + 1)); table.rows.set(path, table.name.length - 1);
                    return table.name.length - 1;
                }
                function touch(at, isNew) { if (!table.state.has(at)) table.state.set(at, { before: !isNew }); return table.state.get(at); }
                var time = 0;
                (r.commits || []).forEach(function (c, i) {
                    time = Math.max(time, c.at);
                    steps.push({ repo: index, id: r.id, name: r.name, spine: i + 1, sha: c.sha, time: time, by: c.by || 'Ada', subject: c.subject || 'Commit ' + c.sha, events: c.files.map(function (f) {
                        var kind = f[0], names = f.slice(2).split(' > '), from = names.length > 1 ? row(names[0]) : -1, at = row(names[names.length - 1]);
                        if (from >= 0) touch(from, false);
                        var was = touch(at, kind === 'A' || kind === 'R' || kind === 'C').before;
                        return [at, { A: 1, M: 2, D: 3, R: 4, C: 5, T: 6, U: 2 }[kind], from, kind === 'D' ? (was ? 3 : 5) : kind === 'U' ? 4 : was ? 2 : 1];
                    }) });
                });
                return table;
            });
            steps.sort(function (a, b) { return a.time - b.time || (a.name < b.name ? -1 : a.name > b.name ? 1 : 0) || a.id - b.id || a.spine - b.spine; });
            var authors = [], chunks = [], room = eventsInChunk || 1000000;
            function open(step, event) {
                chunks.push({ schemaVersion: 1, projectionGeneration: generation, chunk: chunks.length, firstStep: step, firstEvent: event, firstAuthor: authors.length, authors: [],
                    steps: { repoIndex: [], spineIndex: [], sha: [], time: [], committedAt: [], authorIndex: [], flags: [], groupId: [], subject: [], eventCount: [], sideCount: [] },
                    events: { stepIndex: [], pathIndex: [], kind: [], fromPathIndex: [], netAfter: [] } });
                return chunks[chunks.length - 1];
            }
            var chunk = open(0, 0), events = 0;
            steps.forEach(function (s, i) {
                if (chunk.events.kind.length >= room) chunk = open(i, events);
                if (authors.indexOf(s.by) < 0) { authors.push(s.by); chunk.authors.push(s.by); }
                var c = chunk.steps;
                c.repoIndex.push(s.repo); c.spineIndex.push(s.spine); c.sha.push(s.sha); c.time.push(s.time); c.committedAt.push(s.time); c.authorIndex.push(authors.indexOf(s.by));
                c.flags.push(0); c.groupId.push(i); c.subject.push(s.subject); c.eventCount.push(s.events.length); c.sideCount.push(0);
                s.events.forEach(function (e) {
                    if (chunk.events.kind.length >= room) chunk = open(i + 1, events);
                    chunk.events.stepIndex.push(i); chunk.events.pathIndex.push(e[0]); chunk.events.kind.push(e[1]); chunk.events.fromPathIndex.push(e[2]); chunk.events.netAfter.push(e[3]);
                    events++;
                });
            });
            chunks.forEach(function (c) { c.chunkCount = chunks.length; });
            return {
                manifest: { schemaVersion: 1, workspaceId: 1, contextId: 1, projectionGeneration: generation, stepCount: steps.length, eventCount: events, chunkCount: chunks.length, pathPageCount: 1,
                    repositories: repositories.map(function (r, i) {
                        return { id: r.id, name: r.name, isReference: false, state: r.state || 'Ready', coverage: r.coverage || 'Complete', spineCount: (r.commits || []).length, sideCount: 0,
                            pathCount: tables[i].name.length, pathPage: tables[i].name.length ? 0 : null, level: r.level === undefined ? null : r.level, dependsOn: r.dependsOn || [] };
                    }) },
                pathPages: [{ schemaVersion: 1, projectionGeneration: generation, page: 0, pageCount: 1,
                    sections: tables.map(function (t, i) { return { repoIndex: i, firstRow: 0, parentIndex: t.parent, name: t.name }; }).filter(function (s) { return s.name.length > 0; }) }],
                chunks: chunks
            };
        }
        function gmModel(data, options) {
            var model = M.create(data.manifest, options);
            data.pathPages.forEach(function (p) { M.addPathPage(model, p); });
            data.chunks.forEach(function (c) { M.addChunk(model, c); });
            return model;
        }

        // A Workspace of any size that is the same every time.
        function gmRandom(seed) { return function () { seed = (seed * 48271) % 2147483647; return seed / 2147483647; }; }
        function gmWorkspace(repositories, commits, files) {
            var random = gmRandom(7), result = [];
            for (var r = 0; r < repositories; r++) {
                var paths = [], own = [];
                for (var c = 0; c < commits; c++) {
                    var changed = [];
                    for (var f = 0; f < files; f++) {
                        if (paths.length > 3 && random() < 0.3) { var known = paths[Math.floor(random() * paths.length)]; if (changed.indexOf('M ' + known) < 0 && changed.indexOf('A ' + known) < 0) changed.push('M ' + known); continue; }
                        var path = 'src/Part' + Math.floor(random() * 4) + (random() < 0.5 ? '/Area' + Math.floor(random() * 6) : '') + '/File' + r + '-' + c + '-' + f + '.cs';
                        paths.push(path); changed.push('A ' + path);
                    }
                    own.push({ sha: 'sha-' + r + '-' + c, at: 1000 * c + r, files: changed });
                }
                result.push({ id: r + 1, name: 'repository-' + r, level: r % 4, dependsOn: r % 4 === 0 ? [] : [r, Math.max(1, r - 4)].filter(function (d, i, a) { return a.indexOf(d) === i; }), commits: own });
            }
            return result;
        }

        // Where every path is, by repository id and path.
        function gmPlaces(layout) {
            var places = new Map(), model = layout.model;
            for (var n = 0; n < model.nodeCount; n++) { var at = L.placeOf(layout, n); if (at) places.set(model.manifest.repositories[model.repoOf[n]].id + '/' + M.pathOf(model, n), at); }
            return places;
        }
        // The longest way any path went that is in both, and the longest within its repository. except: a function that leaves paths out.
        function gmMoved(before, after, except) {
            var most = 0, inside = 0, count = 0;
            before.forEach(function (a, path) {
                if (!after.has(path) || (except && except(path))) return;
                var b = after.get(path), repository = path.slice(0, path.indexOf('/') + 1), a0 = before.get(repository), b0 = after.get(repository);
                most = Math.max(most, Math.hypot(a.x - b.x, a.y - b.y));
                inside = Math.max(inside, Math.hypot(a.x - a0.x - b.x + b0.x, a.y - a0.y - b.y + b0.y));
                count++;
            });
            return { most: most, inside: inside, count: count };
        }
        // Everything the arrangement of the repositories decides, without node numbers: two layouts with the same text are the same.
        function gmShape(layout) {
            var model = layout.model;
            return JSON.stringify(layout.repositories.map(function (a) {
                return [a.id, a.cx, a.cy, a.r, a.bubbles.map(function (n) {
                    var b = layout.bubbles[n], files = [];
                    for (var i = 0; i < b.used; i++) files.push(b.files[i] === undefined ? null : model.name[b.files[i]]);
                    return [M.pathOf(model, b.folder), b.first, b.rx, b.ry, b.r, b.capacity, files, Math.round((b.x - a.x) * 1e6), Math.round((b.y - a.y) * 1e6), b.parent < 0 ? '' : M.pathOf(model, layout.bubbles[b.parent].folder)];
                })];
            }));
        }
        function gmCopy(value) { return JSON.parse(JSON.stringify(value)); }
        // The first `commits` commits of every repository, and `more` for the one with the number `index`.
        function gmCut(all, commits, index, more) {
            return gmModel(gmData('g' + commits + '-' + index + '-' + (more ? more.map(function (c) { return c.sha; }).join() : ''), all.map(function (r, i) { return Object.assign({}, r, { commits: r.commits.slice(0, commits).concat(i === index ? more : []) }); })));
        }
        // Bubbles that cover each other in a repository, and repositories that do.
        function gmOverlaps(layout) {
            var found = 0;
            layout.repositories.forEach(function (a, r) {
                a.bubbles.forEach(function (n, i) { a.bubbles.slice(i + 1).forEach(function (m) { var p = layout.bubbles[n], q = layout.bubbles[m]; if (Math.hypot(p.rx - q.rx, p.ry - q.ry) < p.r + q.r - 0.01) found++; }); });
                layout.repositories.slice(r + 1).forEach(function (b) { if (Math.hypot(a.x + a.cx - b.x - b.cx, a.y + a.cy - b.y - b.cy) < a.r + b.r) found++; });
            });
            return found;
        }

        // A scene with the whole map in view, or `zoom` times nearer at the middle of some nodes.
        function gmScene(model, layout, state) { var scene = S.create(model, layout); S.resize(scene, 1600, 900); S.set(scene, state || {}); return scene; }
        function gmView(layout, nodes, zoom) {
            var b = L.boundsOf(layout, nodes || null), k = Math.min(1500 / (b.right - b.left), 800 / (b.bottom - b.top)) * (zoom || 1);
            return { k: k, x: 800 - (b.left + b.right) / 2 * k, y: 450 - (b.top + b.bottom) / 2 * k };
        }
        function gmNodes(scene) {
            var n = scene.list.nodes, result = [];
            for (var i = 0; i < n.count; i++) result.push({ id: n.id[i], x: n.x[i], y: n.y[i], r: n.r[i], style: S.NODE_STYLES[n.style[i]], heat: n.heat[i], alpha: n.alpha[i], node: n.node[i], under: i < n.under });
            return result;
        }
        function gmStyle(scene, path, repository) { var node = M.nodeAt(scene.model, repository || 1, path), found = gmNodes(scene).filter(function (n) { return n.id === node; }); return found.length === 1 ? found[0].style : found.length + ' nodes'; }
        """;
}
