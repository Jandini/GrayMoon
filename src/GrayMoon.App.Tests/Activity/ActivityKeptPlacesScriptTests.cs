namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// The places of files that no commit has yet (<c>keep</c> in <c>activity-layout.js</c>). A file that is committed later stays where a person saw it,
/// and what was committed in between is where it was, in the session and after a reload.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ActivityKeptPlacesScriptTests
{
    // 'c3' and later are the commits that a test adds. `all` has the paths of everything that is seen, relative to its repository: another one can make room.
    private const string Map = """
        var first = [{ sha: 'c1', at: 10, files: ['A src/core/a.cs', 'A src/core/b.cs', 'A docs/read.md'] }, { sha: 'c2', at: 20, files: ['A src/ui/page.razor', 'M docs/read.md', 'A tools/run.ps1'] }];
        var others = gmWorkspace(4, 4, 6).map(function (r) { return Object.assign(r, { id: r.id + 1, dependsOn: [] }); }), number = 0;
        function map(more, start) { return gmModel(gmData('g' + number++, [{ id: 1, name: 'api', commits: (start || first).concat((more || []).map(function (files, i) { return { sha: 'n' + files.join() + i, at: 5000 + i, files: files }; })) }].concat(others))); }
        var T = window.grayMoonActivity.state, storage = gmStorage();
        /** The arrangement as the browser gives it back: saved for this Workspace and opened again. */
        function stored(layout) {
            var store = T.open(storage, 1, 1), result = T.save(store, T.capture(store.state, { model: layout.model, layout: layout }), 1), again = T.open(storage, 1, 1);
            if (!result.saved || store.problem || again.damaged.length > 0) steps.push('stored: ' + JSON.stringify([result, store.problem, again.damaged]));
            return again.state.layout;
        }
        function reload(layout, more, start) { return L.create(map(more, start), stored(layout)); }
        /** Files, and folders with a bubble of their own: another one is shown where the only bubble in it is. */
        function spots(layout, only) {
            var root = L.placeOf(layout, 0), model = layout.model, found = {};
            for (var id = model.repoCount; id < model.nodeCount; id++) {
                var at = L.placeOf(layout, id), path = M.pathOf(model, id);
                if (model.repoOf[id] === 0 && at && (model.isFile[id] || layout.hub[id] >= 0) && (!only || only.indexOf(path) >= 0)) found[path] = [at.x - root.x, at.y - root.y];
            }
            return found;
        }
        /** How far what is in `before` is away from there; what is gone is far away. */
        function moved(before, after) { return Object.keys(before).reduce(function (most, path) { return Math.max(most, after[path] ? Math.hypot(before[path][0] - after[path][0], before[path][1] - after[path][1]) : 1e9); }, 0); }
        function kept(layout) { return JSON.stringify(L.snapshot(layout).repositories[0].kept || []); }
        function files(layout) { return JSON.parse(kept(layout)).filter(function (k) { return k.path !== undefined; }); }
        var steps = [];
        /** Nothing that was there moved, and a reload gives the same. */
        function same(before, layout, more, what, start) {
            var far = moved(before, spots(layout)), again = reload(layout, more, start), away = moved(spots(layout), spots(again));
            if (far > 1e-6) steps.push(what + ': moved ' + far);
            if (away > 1e-6) steps.push(what + ': after a reload ' + away);
            if (gmOverlaps(layout) || gmOverlaps(again)) steps.push(what + ': covered');
            if (kept(layout) !== kept(again)) steps.push(what + ': ' + kept(layout) + ' is ' + kept(again));
            return again;
        }
        """;

    /// <summary>With the state, because a reload goes through what the browser keeps.</summary>
    private static ActivityScripts Scripts() => ActivityStateScriptTests.Scripts().Run(Map);

    private static ActivityScripts Run(string script)
    {
        var scripts = Scripts().Run(script);
        Assert.Equal([], scripts.Get<string[]>("steps"));
        return scripts;
    }

    private static void IsNear(ActivityScripts scripts, string distance) => Assert.InRange(scripts.Number(distance), 0, 1e-6);

    // 1
    [Theory]
    [InlineData("src/core/new.cs", "'A src/core/x.cs', 'A src/core/y.cs'")]
    [InlineData("src/brand/new.cs", "'A src/brand/x.cs', 'A src/brand/y.cs', 'A src/other/z.cs'")] // a folder of its own
    [InlineData("root.txt", "'A x.txt', 'A y.txt', 'A more/z.txt'")] // in the repository itself
    [InlineData("deep/one/two/new.cs", "'A deep/three/x.cs', 'A deep/one/y.cs'")]
    public void A_new_file_and_what_is_committed_beside_it_are_there_again_after_a_reload(string path, string commit)
    {
        var scripts = Run($$"""
            var layout = L.create(map()), before = spots(layout);
            L.keep(layout, 1, ['{{path}}']);
            var file = spots(layout, ['{{path}}']);
            same(before, layout, [], 'new'); before = spots(layout);
            layout = L.update(layout, map([[{{commit}}]]));
            same(before, layout, [[{{commit}}]], 'commit');
            """);
        Assert.Equal(1, scripts.Number("Object.keys(file).length"));
    }

    // 2
    [Theory]
    [InlineData("src/core/new.cs")]
    [InlineData("src/brand/new.cs")]
    [InlineData("new.txt")]
    public void A_new_file_that_is_committed_stays_to_the_pixel(string path) => Run($$"""
        var layout = L.create(map());
        L.keep(layout, 1, ['{{path}}']);
        var before = spots(layout), commit = ['A src/core/more.cs', 'A {{path}}', 'A src/brand/more.cs'];
        layout = L.update(layout, map([commit]));
        L.keep(layout, 1, []);
        same(before, layout, [commit], 'commit');
        // Also from a reload before the commit.
        var other = L.create(map()); L.keep(other, 1, ['{{path}}']); other = L.update(reload(other), map([commit])); L.keep(other, 1, []);
        if (moved(spots(layout), spots(other)) > 1e-6) steps.push('a reload before the commit');
        """);

    // 3
    [Fact]
    public void Files_that_are_committed_in_another_order_stay()
    {
        var scripts = Run("""
            var layout = L.create(map()), more = [];
            L.keep(layout, 1, ['src/new/a.cs', 'src/new/b.cs', 'src/new/c.cs']);
            var before = spots(layout); same(before, layout, more, 'new');
            more.push(['A src/new/c.cs']);
            layout = L.update(layout, map(more)); L.keep(layout, 1, ['src/new/a.cs', 'src/new/b.cs']); same(before, layout, more, 'c');
            layout = reload(layout, more); L.keep(layout, 1, ['src/new/a.cs', 'src/new/b.cs']);
            more.push(['A src/new/d.cs', 'A src/new/a.cs']);
            layout = L.update(layout, map(more)); L.keep(layout, 1, ['src/new/b.cs']); same(before, layout, more, 'a');
            more.push(['A src/new/b.cs']);
            layout = L.update(layout, map(more)); L.keep(layout, 1, []); same(before, layout, more, 'b');
            """);
        Assert.Equal(["src/new/a.cs", "src/new/b.cs", "src/new/c.cs"], scripts.Get<string[]>("files(layout).map(function (k) { return k.path; })"));
        Assert.True(scripts.Is("files(layout).every(function (k) { return k.until === undefined; })"));
    }

    /// <summary>
    /// Damaged numbers cannot make the repository so large that the arrangement takes long: more files than the repository can have are no size. The entry is
    /// left out, and its file gets a new place.
    /// </summary>
    [Theory]
    [InlineData("row.kept[0].capacity = 900000")]
    [InlineData("row.kept[1].slot = 900000")]
    [InlineData("row.kept.push({ folder: 'src/core', bubble: 0, capacity: 900000, was: 4, since: 2 })")]
    public void A_size_that_no_folder_can_have_is_left_out(string damage) => Run($$"""
        var layout = L.create(map()); L.keep(layout, 1, ['src/brand/new.cs']);
        var found = stored(layout), row = found.repositories[0]; {{damage}};
        var again = L.create(map(), found); L.keep(again, 1, ['src/brand/new.cs']);
        if (again.repositories[0].r > layout.repositories[0].r * 1.5) steps.push('large: ' + again.repositories[0].r);
        if (!spots(again)['src/brand/new.cs']) steps.push('no place');
        """);

    /// <summary>What holds is the place in its repository. An area that grows makes its neighbours go aside, as for a commit; one that a person moved stays.</summary>
    [Fact]
    public void Neighbours_go_aside_when_the_area_has_to_grow_and_a_pinned_one_stays()
    {
        var scripts = Run("""
            var layout = L.create(map()), own = layout.repositories[0], pinned = layout.repositories[1], many = Array.from({ length: 160 }, function (_, i) { return 'brand' + (i % 20) + '/n' + i + '.cs'; });
            L.move(layout, 1, own.x - own.r - pinned.r - 30, own.y);
            var pin = JSON.stringify(L.placeOf(layout, 1)), before = spots(layout), around = gmPlaces(layout), size = own.r;
            L.keep(layout, 1, many);
            var far = gmMoved(around, gmPlaces(layout), function (p) { return p.indexOf('1/') === 0; });
            if (JSON.stringify(L.placeOf(layout, 1)) !== pin) steps.push('the pinned one moved');
            if (moved(before, spots(layout)) > 1e-6 || far.inside > 1e-6) steps.push('something moved in its repository');
            if (gmOverlaps(layout)) steps.push('covered');
            """);
        Assert.True(scripts.Is("layout.repositories[0].r > size && far.most > 1"), scripts.Text("JSON.stringify([size, layout.repositories[0].r, far])"));
    }

    // 4
    [Fact]
    public void A_new_file_moves_nothing()
    {
        var scripts = Run("""
            var layout = L.create(map()), all = gmPlaces(layout), pin = M.nodeAt(layout.model, 1, 'src/core/a.cs'), folder = M.nodeAt(layout.model, 1, 'docs');
            L.move(layout, pin, 90, 40); L.move(layout, folder, -160, 70);
            var world = [L.placeOf(layout, pin), L.placeOf(layout, folder)], before = spots(layout), around = gmPlaces(layout);
            // More than the free places of its folder, a new folder, and one in a folder that was moved.
            L.keep(layout, 1, ['src/core/1.cs', 'src/core/2.cs', 'src/core/3.cs', 'src/core/4.cs', 'src/core/5.cs', 'src/core/6.cs', 'src/brand/new.cs', 'docs/new.md']);
            if (moved(before, spots(layout)) > 1e-6) steps.push('moved');
            var after = [L.placeOf(layout, pin), L.placeOf(layout, folder)], a = JSON.stringify(world), b = JSON.stringify(after);
            """);
        Assert.Equal(scripts.Text("a"), scripts.Text("b"));
        Assert.Equal(8, scripts.Number("files(layout).length"));
        Assert.InRange(scripts.Number("gmMoved(around, gmPlaces(layout), function (p) { return p.indexOf('1/') === 0; }).most"), 0, 20);
        // New places are in the area, like those of a commit.
        Assert.True(scripts.Is("layout.repositories[0].bubbles.every(function (n) { var b = layout.bubbles[n], a = layout.repositories[0]; return Math.hypot(b.rx - a.cx, b.ry - a.cy) + b.r <= a.r; })"));
        scripts.Run("var again = reload(layout);");
        IsNear(scripts, "moved(spots(layout), spots(again))");
    }

    // 5
    [Theory]
    [InlineData("src/core/n.cs", "src/core/z.cs")]
    [InlineData("src/brand/n.cs", "src/brand/z.cs")]
    public void The_place_of_a_file_that_was_thrown_away_is_free_for_the_next_one(string path, string next) => Run($$"""
        var layout = L.create(map()), more = [['A {{path[..path.LastIndexOf('/')]}}/between.cs', 'A src/later/x.cs']];
        L.keep(layout, 1, ['{{path}}']);
        var place = spots(layout, ['{{path}}'])['{{path}}'];
        layout = L.update(layout, map(more));
        var before = spots(layout, ['src/core/a.cs', 'src/later/x.cs', '{{path[..path.LastIndexOf('/')]}}/between.cs']);
        L.keep(layout, 1, []);
        if (spots(layout)['{{path}}']) steps.push('it is still there');
        if (files(layout)[0].until !== 3) steps.push('not given back: ' + kept(layout));
        layout = same(before, layout, more, 'gone');
        L.keep(layout, 1, ['{{next}}']);
        if (moved({ '{{next}}': place }, spots(layout)) > 1e-6) steps.push('another place');
        layout = same(before, layout, more, 'next');
        more.push(['A {{path}}', 'A src/even/later.cs']);
        before = spots(layout);
        same(before, L.update(layout, map(more)), more, 'later');
        """);

    [Fact]
    public void A_folder_whose_files_were_all_thrown_away_leaves_its_room_and_what_came_beside_it_stays() => Run("""
        var layout = L.create(map()), more = [['A src/later/x.cs', 'A src/gone/deeper/y.cs'], ['A src/later/z.cs']];
        L.keep(layout, 1, ['src/gone/1.cs', 'src/gone/2.cs', 'src/empty/3.cs']);
        layout = L.update(layout, map(more.slice(0, 1)));
        var count = layout.repositories[0].bubbles.length, before = spots(layout, ['src/later/x.cs', 'src/gone/deeper/y.cs', 'docs/read.md']);
        L.keep(layout, 1, []); L.tighten(layout, Infinity);
        if (layout.repositories[0].bubbles.length !== count - 2) steps.push('the room is not free');
        same(before, layout, more.slice(0, 1), 'gone');
        var other = L.update(reload(layout, more.slice(0, 1)), map(more));
        layout = L.update(layout, map(more));
        same(before, layout, more, 'later');
        if (moved(spots(layout), spots(other)) > 1e-6) steps.push('a reload before the last commit');
        """);

    // 6
    [Fact]
    public void What_was_there_only_between_two_commits_leaves_nothing() => Run("""
        var layout = L.create(map()), more = [['A src/core/x.cs', 'A src/brand/x.cs', 'A src/other/y.cs']], plain = L.update(L.create(map()), map(more));
        var before = kept(layout), shape = gmShape(layout), all = spots(layout);
        for (var round = 0; round < 3; round++) {
            L.keep(layout, 1, ['src/core/1.cs', 'src/core/2.cs', 'src/core/3.cs', 'src/core/4.cs', 'src/core/5.cs', 'src/core/6.cs', 'src/core/7.cs', 'src/brand/1.cs', 'src/other/2.cs', 'q/w/e.cs', 'q/r/t.cs']);
            L.keep(layout, 1, ['src/core/6.cs', 'q/r/t.cs']);
            if (round === 1) layout = reload(layout);
            L.keep(layout, 1, []); L.tighten(layout, Infinity);
            if (kept(layout) !== before) steps.push(round + ' the list is ' + kept(layout));
            if (moved(all, spots(layout)) > 1e-6 || Object.keys(spots(layout)).some(function (p) { return !all[p]; })) steps.push(round + ' something is left');
        }
        layout = L.update(layout, map(more));
        if (moved(spots(plain), spots(layout)) > 1e-6) steps.push('a commit goes somewhere else ' + moved(spots(plain), spots(layout)));
        """);

    /// <summary>Agents make and delete files all day while the same map is shown.</summary>
    [Fact]
    public void Files_that_come_and_go_leave_nothing_behind() => Run("""
        function names(start, count) { return Array.from({ length: count }, function (_, i) { return start + i + '.cs'; }); }
        var layout = L.create(map()), counts = [], shapes = [];
        for (var round = 0; round < 12; round++) {
            var listed = names('src/core/new', 40).concat(names('src/brand/new', 30), names('q' + round % 2 + '/w/new', 5), names('docs/new', 3));
            L.keep(layout, 1, listed);
            shapes.push(JSON.stringify(spots(layout, listed)));
            L.keep(layout, 1, listed.slice(0, 50));
            L.keep(layout, 1, []); L.tighten(layout, Infinity);
            counts.push(layout.bubbles.length);
        }
        if (counts[11] !== counts[1]) steps.push('bubbles ' + counts);
        if (shapes[11] !== shapes[1] || shapes[10] !== shapes[0]) steps.push('other places');
        // Each number is of one bubble, and what is not in use has nothing in it.
        var used = layout.repositories.flatMap(function (a) { return a.bubbles; });
        if (new Set(used).size !== used.length) steps.push('used twice');
        layout.bubbles.forEach(function (b, n) { if (used.indexOf(n) < 0 && b.files.length) steps.push('a file in ' + n); });
        """);

    /// <summary>What is kept names a bubble by its folder and its place among those of the folder. That the numbers were used again must not show in it.</summary>
    [Fact]
    public void What_is_kept_names_the_right_bubble_after_numbers_were_used_again() => Run("""
        function names(start, count) { return Array.from({ length: count }, function (_, i) { return start + i + '.cs'; }); }
        // The same files in the end, once in a fresh map, and once where others came and went before, so that the numbers go another way.
        var files1 = names('src/core/k', 45), files2 = names('b/x', 4).concat(names('docs/k', 12)), more = [['A b/later.cs', 'A src/core/later.cs', 'A c/d.cs']];
        var plain = L.create(map()), layout = L.create(map());
        L.keep(layout, 1, names('v/w/1', 3).concat(names('src/core/old', 40), names('t/2', 30), names('src/ui/3', 40)));
        L.keep(layout, 1, names('v/w/1', 3)); L.tighten(layout, Infinity); L.keep(layout, 1, []); L.tighten(layout, Infinity);
        [plain, layout].forEach(function (l) { L.keep(l, 1, files1); L.keep(l, 1, files1.concat(files2)); });
        function numbers(l) { return JSON.stringify(l.repositories[0].bubbles); }
        if (numbers(plain) === numbers(layout)) steps.push('the numbers are the same: this shows nothing');
        if (kept(plain) !== kept(layout)) steps.push(kept(layout));
        if (moved(spots(plain), spots(layout)) > 1e-6) steps.push('other places');
        var before = spots(layout), again = same(before, layout, [], 'used again');
        L.keep(again, 1, files1.concat(files2));
        if (kept(again) !== kept(layout)) steps.push('after a reload ' + kept(again));
        layout = L.update(layout, map(more));
        same(before, layout, more, 'after a commit');
        var one = L.snapshot(layout).repositories, two = L.snapshot(L.update(plain, map(more))).repositories;
        // Not where the repositories are: they went aside for the files that were there meanwhile.
        one.concat(two).forEach(function (r) { delete r.x; delete r.y; });
        one.forEach(function (r, i) { if (JSON.stringify(r) !== JSON.stringify(two[i])) steps.push(JSON.stringify(r).slice(0, 300) + ' is ' + JSON.stringify(two[i]).slice(0, 300)); });
        """);

    /// <summary>A name or a circle that is still fading would go on at the other one.</summary>
    [Fact]
    public void Another_folder_is_never_drawn_as_one_that_is_gone() => Run("""
        var layout = L.create(map()), scene = S.create(layout.model, layout), seen = new Map();
        S.resize(scene, 1000, 800);
        for (var round = 0; round < 4; round++) {
            L.keep(layout, 1, []); L.tighten(layout, Infinity); L.keep(layout, 1, ['f' + round + '/1.cs', 'f' + round + '/2.cs']);
            S.set(scene, { edits: new Map([[M.nodeAt(layout.model, 1, 'f' + round + '/1.cs'), 1]]) });
            var at = L.placeOf(layout, M.nodeAt(layout.model, 1, 'f' + round));
            S.update(scene, { k: 2, x: 500 - at.x * 2, y: 400 - at.y * 2 }, round * 5000);
            var n = scene.list.nodes, here = 0;
            for (var i = 0; i < n.count; i++) {
                var path = M.pathOf(layout.model, n.node[i]);
                if (n.id[i] < 0 && seen.has(n.id[i]) && seen.get(n.id[i]) !== path) steps.push(path + ' is drawn as ' + seen.get(n.id[i]));
                seen.set(n.id[i], path);
                if (path === 'f' + round) here++;
            }
            if (!here) steps.push('f' + round + ' is not drawn');
        }
        // A circle of a folder that is gone does not go on at the next one in its place.
        var node = M.nodeAt(layout.model, 1, 'f3/1.cs'), number = layout.bubbleOf[node];
        scene.live.push({ node: -1, bubble: number, of: layout.bubbles[number].id, net: 1, start: 20000 });
        var view = { k: 2, x: 500 - layout.bubbles[number].x * 2, y: 400 - layout.bubbles[number].y * 2 };
        S.update(scene, view, 20100);
        if (scene.list.pulses.count !== 1) steps.push('no circle');
        L.keep(layout, 1, []); L.tighten(layout, Infinity); L.keep(layout, 1, ['g/1.cs']);
        if (layout.bubbleOf[M.nodeAt(layout.model, 1, 'g/1.cs')] !== number) steps.push('the number is not used again');
        S.update(scene, view, 20200);
        if (scene.list.pulses.count !== 0) steps.push('the circle goes on');
        if (S.isAnimating(scene, 25000)) steps.push('it does not end');
        """);

    // 7 is the same as a new file here: what a change is, only the drawing knows.
    [Fact]
    public void A_place_does_not_ask_what_the_change_is()
    {
        // The layout gets paths. A changed file that no commit names is one of them.
        Assert.Equal(3, new ActivityScripts().Number("L.keep.length"));
    }

    // 8
    [Fact]
    public void A_stored_arrangement_without_kept_places_is_read_as_before() => Run("""
        var more = [['A src/core/x.cs', 'A src/brand/y.cs']], layout = L.update(L.create(map()), map(more)), found = stored(layout);
        if ('kept' in found.repositories[0] || found.version !== 1) steps.push('stored ' + JSON.stringify(found.repositories[0]));
        if (moved(spots(layout), spots(L.create(map(more), found))) > 1e-6) steps.push('moved');
        """);

    [Theory]
    [InlineData("row.kept = 'x'")]
    [InlineData("row.kept = [null]")]
    [InlineData("delete row.kept[0].since")]
    [InlineData("row.kept[row.kept.length - 1].slot = -1")]
    [InlineData("row.kept[row.kept.length - 1].slot = 1e12")]
    [InlineData("row.kept[0].x = 1e12")]
    [InlineData("row.kept[0].capacity = 1e12")]
    [InlineData("row.kept[row.kept.length - 1].path = 5")]
    [InlineData("row.kept[row.kept.length - 1].until = 0")]
    [InlineData("while (row.kept.length <= 400) row.kept.push(row.kept[row.kept.length - 1])")]
    public void Kept_places_that_cannot_be_read_cost_the_arrangement_of_that_repository(string damage) => Run($$"""
        var layout = L.create(map()), more = [['A src/core/x.cs']];
        L.keep(layout, 1, ['src/brand/new.cs']);
        layout = L.update(layout, map(more));
        L.move(layout, 0, 700, -300);
        var stored = JSON.parse(JSON.stringify(L.snapshot(layout))), row = stored.repositories[0];
        {{damage}};
        var again = L.create(map(more), stored), fresh = L.create(map(more)), at = L.placeOf(again, 0);
        if (at.x !== 700 || at.y !== -300) steps.push('the repository moved');
        if (moved(spots(fresh), spots(again)) > 1e-6) steps.push('not arranged anew');
        if (kept(again) !== '[]') steps.push(kept(again));
        L.keep(again, 1, ['src/brand/new.cs']);
        if (!spots(again)['src/brand/new.cs']) steps.push('no new place');
        """);

    /// <summary>What was stored can be about another history: commits were amended while the page was closed. Nobody promised that place.</summary>
    [Fact]
    public void Kept_places_that_do_not_fit_the_history_any_more_are_left_out() => Run("""
        var layout = L.create(map()), more = [['A src/brand/x.cs', 'A src/core/y.cs']];
        layout = L.update(layout, map(more));
        L.keep(layout, 1, ['src/brand/new.cs', 'src/core/new.cs']);
        var again = reload(layout, [['A q.cs', 'A src/core/1.cs', 'A src/core/2.cs', 'A src/core/3.cs']]);
        L.keep(again, 1, ['src/brand/new.cs', 'src/core/new.cs']);
        if (gmOverlaps(again)) steps.push('covered');
        ['src/brand/new.cs', 'src/core/new.cs'].forEach(function (p) { if (!spots(again)[p]) steps.push(p + ' has no place'); });
        var places = Object.values(spots(again)).map(String);
        same(spots(again), again, [['A q.cs', 'A src/core/1.cs', 'A src/core/2.cs', 'A src/core/3.cs']], 'later');
        """);

    [Fact]
    public void An_amended_commit_leaves_new_files_where_they_are() => Run("""
        var layout = L.update(L.create(map()), map([['A src/brand/x.cs', 'A src/core/y.cs']]));
        L.keep(layout, 1, ['src/brand/new.cs', 'src/core/new.cs', 'other/new.cs']);
        var before = spots(layout, ['src/brand/new.cs', 'src/core/new.cs', 'other/new.cs', 'src/core/a.cs']), more = [['A src/brand/x.cs', 'A src/core/y.cs', 'A src/core/z.cs']];
        layout = L.update(layout, map(more));
        L.keep(layout, 1, ['src/brand/new.cs', 'src/core/new.cs', 'other/new.cs']);
        same(before, layout, more, 'amended');
        // And when the first commits were rewritten, which costs the arrangement.
        var start = [{ sha: 'r1', at: 10, files: first[0].files }];
        layout = L.update(layout, map(more, start));
        L.keep(layout, 1, ['src/brand/new.cs', 'src/core/new.cs', 'other/new.cs']);
        if (moved(before, spots(layout)) > 1e-6) steps.push('rewritten');
        if (L.snapshot(layout).repositories[0].commits !== null || kept(layout) !== '[]') steps.push('there is a basis');
        L.keep(layout, 1, ['src/core/new.cs']);
        if (spots(layout)['src/brand/new.cs'] || !spots(layout)['src/core/new.cs']) steps.push('not given back');
        """);

    // 9
    [Fact]
    public void Too_many_kept_places_are_stored_as_the_arrangement_itself_and_nothing_moves() => Run(Whole + """
        var layout = L.create(map()), paths = [], more = [];
        for (var i = 0; i < 402; i++) paths.push('many/f' + i % 5 + '/n' + i + '.cs');
        L.keep(layout, 1, paths.slice(0, 300));
        var before = spots(layout);
        if (files(layout).length !== 300 || L.snapshot(layout).repositories[0].whole) steps.push('300 are not too many');
        L.keep(layout, 1, paths);
        if (moved(before, spots(layout)) > 1e-6) steps.push('moved');
        if (files(layout).length !== 400 || !L.snapshot(layout).repositories[0].whole) steps.push('not the arrangement itself');
        before = spots(layout); more.push(['A ' + paths[0], 'A src/core/x.cs']);
        layout = L.update(layout, map(more)); L.keep(layout, 1, paths.slice(1));
        if (moved(before, spots(layout)) > 1e-6) steps.push('moved by a commit');
        if (moved(spots(layout), spots(listed(reload(layout, more), paths.slice(1)))) > unseen) steps.push('moved by a reload');
        """);

    private const string Whole = """
        var unseen = 0.002; // what is stored is rounded: at the nearest zoom this is a sixtieth of a pixel
        function many(count, folder) { return Array.from({ length: count }, function (_, i) { return folder + '/n' + String(i).padStart(4, '0') + '.cs'; }); }
        function listed(layout, paths, other) { L.keep(layout, 1, paths); if (other) L.keep(layout, 3, other); return layout; }
        /** Everything on the map, with the circles: [x, y] or [x, y, r] by repository and path. */
        function everything(layout) {
            var model = layout.model, found = {};
            layout.repositories.forEach(function (a) { found[a.id] = [a.x + a.cx, a.y + a.cy, a.r]; });
            for (var id = model.repoCount; id < model.nodeCount; id++) if (layout.bubbleOf[id] >= 0) { var at = L.placeOf(layout, id); found[model.repoOf[id] + '/' + M.pathOf(model, id)] = [at.x, at.y, 0]; }
            return found;
        }
        function farthest(before, after) { return Object.keys(before).reduce(function (most, name) { var a = before[name], b = after[name]; return Math.max(most, b ? Math.hypot(a[0] - b[0], a[1] - b[1]) + Math.abs(a[2] - b[2]) : 1e9); }, 0); }
        """;

    /// <summary>A person sees the same map after a reload: also the files of the commits before the list of the uncommitted ones is there, and all files with it.</summary>
    [Theory]
    [InlineData(401, "many")]
    [InlineData(401, "src/core")]
    [InlineData(1500, "many")]
    [InlineData(1500, "src/core")]
    public void After_a_reload_the_map_is_the_same_however_many_files_are_uncommitted(int count, string folder) => Run(Whole + $$"""
        var paths = many({{count}}, '{{folder}}'), other = many(450, 'deep/er'), more = [['A src/core/later.cs', 'A plain.txt']];
        var layout = listed(L.create(map()), paths.slice(0, 200), other);
        layout = L.update(layout, map(more)); listed(layout, paths, other);
        var committed = {}, before = everything(layout), again = reload(layout, more), early = everything(again);
        Object.keys(before).forEach(function (name) { if (!/\/(many|deep)\/|\/n\d{4}/.test(name)) committed[name] = before[name]; });
        if (Object.keys(committed).length < 20 || Object.keys(before).length < {{count}} + 450) steps.push('too little to compare');
        if (farthest(committed, early) > unseen) steps.push('without the list ' + farthest(committed, early));
        if (L.tighten(again, 1e6).changed || L.tighten(again, 1e7).changed || farthest(committed, everything(again)) > unseen) steps.push('a circle got smaller before the list was there');
        listed(again, paths, other);
        if (farthest(before, everything(again)) > unseen) steps.push('with the list ' + farthest(before, everything(again)));
        if (gmOverlaps(again)) steps.push('covered');
        // And once more, from what the reload made.
        var third = listed(reload(again, more), paths, other);
        if (farthest(before, everything(third)) > unseen) steps.push('the second time ' + farthest(before, everything(third)));
        if (/\.\d{6}/.test(JSON.stringify(L.snapshot(layout).repositories[0].whole))) steps.push('longer numbers than anybody sees');
        if (JSON.stringify(L.snapshot(layout)).length > 128 * 1024) steps.push('it needs ' + JSON.stringify(L.snapshot(layout)).length);
        listed(again, [], []); L.tighten(again, 2e7); L.tighten(again, 3e7);
        if (!(again.repositories[0].r < before[1][2] * 0.95)) steps.push('it never gets smaller');
        """);

    /// <summary>Nobody knows before the list whether the free places are needed, also when a commit was undone. With the list they are given back.</summary>
    [Fact]
    public void After_a_reload_a_circle_gets_smaller_only_with_the_list() => Run(Whole + """
        var paths = many(1500, 'many'), more = [many(150, 'later').map(function (p) { return 'A ' + p; })], layout = listed(L.create(map()), paths);
        layout = L.create(map(more), L.snapshot(L.update(layout, map(more))));
        var r = layout.repositories[0].r;
        layout = L.update(layout, map());
        if (!layout.repositories[0].isLoose) steps.push('nothing is gone: this shows nothing');
        if (L.tighten(layout, 1000).changed || L.tighten(layout, 1e6).changed || layout.repositories[0].r !== r) steps.push('smaller without the list');
        // Exactly those that have a place already: nothing came and nothing went.
        layout = reload(listed(L.create(map()), paths), []); r = layout.repositories[0].r;
        if (!L.keep(layout, 1, paths.slice(0, 400))) steps.push('the map does not hear of it');
        L.tighten(layout, 1000);
        if (!L.tighten(layout, 11000).changed || !(layout.repositories[0].r < r * 0.9)) steps.push('it stays too large');
        """);

    /// <summary>Most people do not change one file between two visits, they go on working.</summary>
    [Fact]
    public void What_was_committed_while_the_page_was_closed_moves_nothing_of_a_large_list() => Run(Whole + """
        var paths = many(900, 'many'), layout = listed(L.create(map()), paths), before = spots(layout);
        var more = [['A many/n0003.cs', 'A many/n0850.cs', 'A src/core/other.cs', 'D docs/read.md']], again = listed(reload(layout, more), paths.filter(function (p) { return !/n0003|n0850/.test(p); }));
        delete before['many/n0850.cs']; // it is none of those that the snapshot names
        var kept = {}; Object.keys(before).forEach(function (p) { if (!/^many\//.test(p) || p <= 'many/n0399.cs') kept[p] = before[p]; });
        if (Object.keys(kept).length < 400) steps.push('too little to compare');
        if (moved(kept, spots(again)) > unseen) steps.push('moved ' + moved(kept, spots(again)));
        if (gmOverlaps(again) || !spots(again)['src/core/other.cs'] || !spots(again)['many/n0850.cs']) steps.push('not all is there');
        """);

    /// <summary>The commit of the snapshot is gone: each folder whose files are the same ones stays, the others get new places.</summary>
    [Fact]
    public void An_amended_commit_keeps_the_folders_of_a_large_list_that_are_the_same() => Run(Whole + """
        var paths = many(500, 'many'), layout = listed(L.create(map()), paths), before = spots(layout);
        var amended = [first[0], { sha: 'c2b', at: 21, files: first[1].files.concat(['A src/ui/second.razor']) }], again = listed(reload(layout, [], amended), paths), after = spots(again);
        ['src/core/a.cs', 'src/core/b.cs', 'docs/read.md', 'tools/run.ps1', 'many/n0001.cs'].forEach(function (p) { if (Math.hypot(before[p][0] - after[p][0], before[p][1] - after[p][1]) > unseen) steps.push(p + ' moved'); });
        if (gmOverlaps(again) || !after['src/ui/page.razor'] || !after['src/ui/second.razor']) steps.push('not all is there');
        """);

    [Theory]
    [InlineData("row.whole = 'x'")]
    [InlineData("row.whole = null")]
    [InlineData("row.whole.circles.pop()")]
    [InlineData("row.whole.circles[2] = -1")]
    [InlineData("row.whole.bubbles[0] = null")]
    [InlineData("row.whole.bubbles[0][1] = 1e12")]
    [InlineData("row.whole.bubbles[0][3] = 1e12")]
    [InlineData("row.whole.bubbles[0][4] = 0")]
    [InlineData("row.whole.bubbles[0][6][0] = -1")]
    public void An_arrangement_that_cannot_be_read_is_made_anew(string damage) => Run(Whole + $$"""
        var paths = many(401, 'many'), layout = listed(L.create(map()), paths);
        L.move(layout, 0, 700, -300);
        var stored = JSON.parse(JSON.stringify(L.snapshot(layout))), row = stored.repositories[0];
        row.whole.bubbles.sort(function (a, b) { return b.length - a.length; }); // one with files of a commit
        {{damage}};
        var again = L.create(map(), stored), at = L.placeOf(again, 0);
        if (at.x !== 700 || at.y !== -300) steps.push('the repository moved');
        if (moved(spots(L.create(map())), spots(again)) > 1e-6) steps.push('not arranged anew');
        if (!spots(listed(again, paths))['many/n0400.cs']) steps.push('no new place');
        """);

    /// <summary>Numbers that can be read and that do not fit each other: nothing is at two places, nothing is missing, nothing is in a folder that is gone.</summary>
    [Theory]
    [InlineData("b[6] = [0, 1, 0, 1]")]
    [InlineData("b[6] = [5000, 2]")]
    [InlineData("b[6] = [0, 1e15]")]
    [InlineData("b[6] = []")]
    [InlineData("b[0] = 'not/there'")]
    [InlineData("b[3] = 1")]
    [InlineData("row.whole.bubbles = []")]
    [InlineData("row.kept[1].slot = row.kept[0].slot")]
    [InlineData("row.kept[1].bubble = 99")]
    public void An_arrangement_that_does_not_fit_gives_every_file_one_place(string damage) => Run(Whole + $$"""
        var paths = many(401, 'many'), layout = listed(L.create(map()), paths), stored = JSON.parse(JSON.stringify(L.snapshot(layout))), row = stored.repositories[0];
        row.whole.bubbles.filter(function (b) { return b[0] === 'src/core'; }).forEach(function (b) { {{damage}}; });
        var again = listed(L.create(map(), stored), paths), seen = new Set(), wanted = Object.keys(spots(layout)), there = spots(again);
        wanted.forEach(function (path) { if (!there[path] && /\.\w+$/.test(path)) steps.push(path + ' has no place'); });
        for (var id = 0; id < again.model.nodeCount; id++) if (again.model.isFile[id] && again.bubbleOf[id] >= 0) {
            var place = again.bubbleOf[id] + '/' + again.slot[id];
            if (seen.has(place)) steps.push('two files at ' + place);
            if (again.bubbles[again.bubbleOf[id]].files[again.slot[id]] !== id) steps.push('not in its bubble');
            seen.add(place);
        }
        """);

    /// <summary>Commits alone make no circle smaller, also not ten seconds later. Only files that are gone do.</summary>
    [Fact]
    public void A_commit_makes_no_circle_smaller() => Run(Whole + """
        var paths = many(200, 'many'), layout = listed(L.create(map()), paths);
        listed(layout, paths.slice(0, 20)); // much less, and nobody waited for it yet
        layout.repositories[0].isLoose = false;
        var r = layout.repositories[0].r;
        layout = L.update(layout, map([['A src/core/x.cs']]));
        if (layout.repositories[0].isLoose || L.tighten(layout, Infinity).changed || layout.repositories[0].r < r) steps.push('a commit made it smaller');
        layout = L.update(layout, map([['A src/core/x.cs'], ['A ' + paths[0]]]));
        if (layout.repositories[0].isLoose) steps.push('a file that was committed is not gone');
        layout = L.update(layout, map());
        if (!layout.repositories[0].isLoose || !L.tighten(layout, Infinity).changed) steps.push('a commit that is undone does');
        """);

    // 10
    [Fact]
    public void Every_listed_file_of_a_folder_has_a_place() => Run("""
        var layout = L.create(map()), paths = [];
        for (var i = 0; i < 1500; i++) paths.push('many/n' + String(i).padStart(4, '0') + '.cs'); // as many as a list can have
        L.keep(layout, 1, paths);
        var there = spots(layout);
        if (paths.some(function (p) { return !there[p]; })) steps.push('one has no place');
        if (gmOverlaps(layout)) steps.push('covered');
        """);

    // The size of a circle follows the number of the files.

    [Fact]
    public void A_circle_grows_at_once_and_gets_smaller_with_the_files()
    {
        var scripts = Run("""
            function many(count) { return Array.from({ length: count }, function (_, i) { return 'many/n' + String(i).padStart(4, '0') + '.cs'; }); }
            var layout = L.create(map()), sizes = [layout.repositories[0].r], keptAt = [];
            [300, 40, 5, 0].forEach(function (count) {
                var before = spots(layout, ['src/core/a.cs', 'docs/read.md', 'tools/run.ps1']);
                L.keep(layout, 1, many(count));
                L.tighten(layout, Infinity);
                sizes.push(layout.repositories[0].r);
                same(before, layout, [], 'with ' + count);
            });
            """);
        var sizes = scripts.Get<double[]>("sizes");
        Assert.True(sizes[1] > sizes[2] * 1.15 && sizes[2] > sizes[3] * 1.15 && sizes[3] > sizes[4], string.Join(" ", sizes));
        Assert.Equal(sizes[0], sizes[4], 6);
    }

    /// <summary>What was there before makes hardly a difference (the order in which files come does): a new folder that stood behind a large one goes further in.</summary>
    [Fact]
    public void The_size_is_that_of_the_files_that_are_there() => Run("""
        function many(folder, count) { return Array.from({ length: count }, function (_, i) { return folder + '/n' + i + '.cs'; }); }
        var plain = L.create(map()), layout = L.create(map()), few = many('few', 3).concat(many('src/core', 2));
        L.keep(plain, 1, few);
        L.keep(layout, 1, many('large', 300)); L.keep(layout, 1, many('large', 300).concat(few));
        var r = layout.repositories[0].r;
        L.keep(layout, 1, few); L.tighten(layout, Infinity);
        if (!(r > plain.repositories[0].r * 1.3) || Math.abs(layout.repositories[0].r / plain.repositories[0].r - 1) > 0.03) steps.push([r, layout.repositories[0].r, plain.repositories[0].r].join());
        same(spots(layout), layout, [], 'afterwards');
        """);

    /// <summary>Also where too many files were there to keep their places.</summary>
    [Fact]
    public void A_circle_gets_smaller_after_more_files_than_are_kept() => Run("""
        function many(count) { return Array.from({ length: count }, function (_, i) { return 'src/core/n' + i + '.cs'; }); }
        var layout = L.create(map()), r = layout.repositories[0].r, before = spots(layout);
        L.keep(layout, 1, many(900));
        if (layout.repositories[0].r < r * 1.5) steps.push('it did not grow');
        L.keep(layout, 1, many(4)); L.tighten(layout, Infinity);
        if (layout.repositories[0].r > r * 1.25) steps.push('with 4 files it is ' + layout.repositories[0].r + ' and was ' + r);
        // An empty folder that waits is known in newer data too.
        L.keep(layout, 1, many(4).concat(Array.from({ length: 500 }, function (_, i) { return 'brand/n' + i; }))); L.keep(layout, 1, many(4));
        layout = L.update(layout, map([['A src/ui/other.cs']]));
        if (layout.repositories[0].bubbles.some(function (n) { return layout.bubbles[n].folder < 0; })) steps.push('a folder that nobody knows');
        L.keep(layout, 1, []); L.tighten(layout, Infinity);
        if (moved(before, spots(layout)) > 1e-6) steps.push('a file of a commit moved');
        """);

    [Fact]
    public void A_circle_gets_smaller_when_a_commit_is_undone() => Run("""
        var layout = L.create(map()), r = layout.repositories[0].r, before = spots(layout), large = [Array.from({ length: 300 }, function (_, i) { return 'A deep/n' + i + '.cs'; })];
        layout = L.update(layout, map(large));
        var grown = layout.repositories[0].r;
        layout = L.update(layout, map());
        if (!(grown > r * 1.2) || layout.repositories[0].r !== grown) steps.push('at once: ' + [r, grown, layout.repositories[0].r]);
        if (!L.tighten(layout, Infinity).changed || Math.abs(layout.repositories[0].r - r) > 1e-6) steps.push('afterwards ' + layout.repositories[0].r);
        same(before, layout, [], 'undone');
        """);

    /// <summary>An agent that writes and deletes files all the time does not make the map go in and out.</summary>
    [Fact]
    public void A_circle_gets_smaller_after_ten_seconds_without_a_new_file_and_after_a_minute_in_any_case() => Run("""
        function many(from, count) { return Array.from({ length: count }, function (_, i) { return 'many/n' + (from + i) + '.cs'; }); }
        var layout = L.create(map()), small = layout.repositories[0].r, next;
        L.keep(layout, 1, many(0, 200)); L.tighten(layout, 1000);
        var large = layout.repositories[0].r, others = JSON.stringify(layout.repositories.slice(1).map(function (a) { return [a.x, a.y]; }));
        L.tighten(layout, 20000); // it has the size that it needs: nothing waits
        function size() { return layout.repositories[0].r; }
        L.keep(layout, 1, []); next = L.tighten(layout, 30000);
        if (next.changed || next.next !== 40000) steps.push('it waits until ' + next.next);
        if (L.tighten(layout, 39999).changed || size() !== large) steps.push('too early');
        // A new file: it waits again.
        L.keep(layout, 1, many(0, 1)); next = L.tighten(layout, 39999);
        if (next.next !== 49999) steps.push('then until ' + next.next);
        for (var now = 45000, round = 0; now < 90000; now += 5000) { L.keep(layout, 1, many(++round, 1)); if (L.tighten(layout, now).changed) steps.push('unrest at ' + now); }
        L.keep(layout, 1, many(500, 1));
        if (L.tighten(layout, 89999).changed || !L.tighten(layout, 90000).changed || !(size() < large)) steps.push('not after a minute');
        L.keep(layout, 1, []); L.tighten(layout, 100000); next = L.tighten(layout, 110000);
        if (!next.changed || next.next !== Infinity || Math.abs(size() - small) > 1e-6) steps.push('at the end ' + size());
        if (JSON.stringify(layout.repositories.slice(1).map(function (a) { return [a.x, a.y]; })) !== others) steps.push('a neighbour moved for a smaller circle');
        """);

    [Fact]
    public void A_few_files_less_change_nothing() => Run("""
        function many(count) { return Array.from({ length: count }, function (_, i) { return 'many/n' + i + '.cs'; }); }
        var layout = L.create(map());
        L.keep(layout, 1, many(100));
        var r = layout.repositories[0].r, revision;
        L.keep(layout, 1, many(80)); revision = layout.revision;
        if (L.tighten(layout, Infinity).changed || layout.repositories[0].r !== r || layout.revision !== revision) steps.push('it changed');
        """);

    // 11
    [Fact]
    public void Places_whose_files_are_gone_are_given_back_after_a_reload_however_the_work_is_divided() => Run("""
        var layout = L.create(map()), more = [['A src/brand/x.cs']], shapes = [];
        L.keep(layout, 1, ['src/brand/1.cs', 'src/brand/2.cs', 'src/lost/3.cs', 'src/core/4.cs']);
        layout = L.update(layout, map(more));
        [1, 7, 1000].forEach(function (every) {
            var work = L.begin(map(more), stored(layout)), n = 0;
            while (!L.advance(work, function () { return ++n % every === 0; }));
            L.keep(work.layout, 1, ['src/brand/2.cs']);
            if (files(work.layout).filter(function (k) { return k.until === 3; }).length !== 3) steps.push(kept(work.layout));
            if (spots(work.layout)['src/lost/3.cs']) steps.push('still there');
            shapes.push(gmShape(work.layout) + kept(work.layout));
        });
        if (shapes[0] !== shapes[1] || shapes[1] !== shapes[2]) steps.push('not the same');
        // The same in a session.
        L.keep(layout, 1, ['src/brand/2.cs']);
        if (kept(layout) !== kept(work = L.create(map(more), L.snapshot(layout))) || moved(spots(layout), spots(work)) > 1e-6) steps.push('not as in the session');
        """);

    // 12
    [Fact]
    public void The_same_input_gives_the_same_places()
    {
        const string Make = """
            var layout = L.create(map());
            L.keep(layout, 1, ['src/brand/1.cs', 'src/core/2.cs']); layout = L.update(layout, map([['A src/core/x.cs']])); L.keep(layout, 1, ['src/core/2.cs', 'z/z.cs']);
            var text = JSON.stringify(L.snapshot(layout)) + JSON.stringify(Array.from(gmPlaces(layout)));
            """;
        Assert.Equal(Run(Make).Text("text"), Run("Math.random = Date.now = function () { throw new Error('not allowed'); };" + Make).Text("text"));
        // Whatever order the list has.
        Assert.Equal(Run(Make).Text("text"), Run(Make.Replace("['src/brand/1.cs', 'src/core/2.cs']", "['src/core/2.cs', 'src/brand/1.cs']")).Text("text"));
    }

    // What else can happen at the same time.

    [Fact]
    public void Many_saves_commits_and_reloads_never_move_anything()
    {
        var scripts = Run("""
            var random = gmRandom(11), layout = L.create(map()), more = [], open = [], reloads = 0, tightened = 0;
            function pick(n) { return Math.floor(random() * n); }
            for (var round = 0; round < 60; round++) {
                var before = spots(layout), kind = pick(4), gone = [];
                if (kind === 0) { for (var i = 0; i < 1 + pick(5); i++) { var p = 'src/' + ['core', 'ui', 'p' + pick(5), 'p' + pick(5) + '/q' + pick(3)][pick(4)] + '/n' + round + '-' + i + '.cs'; open.push(p); } }
                if (kind === 1 && open.length) gone = open.splice(pick(open.length), 1 + pick(3));
                if (kind === 2) { var taken = open.splice(pick(open.length + 1), pick(4)); more.push(taken.map(function (p) { return 'A ' + p; }).concat(['A src/p' + pick(6) + '/c' + round + '.cs', 'A src/core/c' + round + '.cs'])); layout = L.update(layout, map(more)); }
                if (kind === 3) { layout = reload(layout, more); reloads++; }
                L.keep(layout, 1, open);
                gone.forEach(function (p) { delete before[p]; for (var f = p; (f = f.slice(0, Math.max(0, f.lastIndexOf('/')))) !== '';) delete before[f]; });
                if (round % 3 === 0 && moved(before, spots(layout)) < 1e-6 && L.tighten(layout, Infinity).changed) {
                    // That can move what no commit has.
                    tightened++;
                    Object.keys(before).forEach(function (p) { var node = M.nodeAt(layout.model, 1, p); if (node < 0 || node >= layout.model.rowEnd || !layout.model.isFile[node]) delete before[p]; });
                }
                same(before, layout, more, round + ' ' + kind);
                if (steps.length) break;
            }
            """);
        Assert.True(scripts.Is("more.length > 5 && reloads > 5 && tightened > 2 && files(layout).length > 15"));
    }

    [Fact]
    public void A_repository_without_commits_keeps_the_places_of_its_first_files() => Run("""
        var layout = L.create(map([], [])), more = [['A src/a.cs', 'A src/c.cs']];
        if (L.snapshot(layout).repositories[0].commits !== null) steps.push('a basis without anything');
        L.keep(layout, 1, ['src/a.cs', 'src/b.cs', 'read.md']);
        var before = spots(layout);
        layout = same(before, layout, [], 'new', []);
        layout = L.update(layout, map(more, [])); L.keep(layout, 1, ['src/b.cs', 'read.md']);
        same(before, layout, more, 'first commit', []);
        """);

    /// <summary>What was stored waits for the history. Nothing gets a place before it: it would be another one.</summary>
    [Fact]
    public void Kept_places_wait_for_the_history_of_their_repository() => Run("""
        var layout = L.create(map());
        L.keep(layout, 1, ['src/brand/new.cs']);
        var before = spots(layout), late = reload(layout, [], []);
        L.keep(late, 1, ['src/brand/new.cs']);
        if (spots(late)['src/brand/new.cs']) steps.push('too early');
        if (kept(late) !== kept(layout)) steps.push('lost: ' + kept(late));
        late = L.update(late, map());
        L.keep(late, 1, ['src/brand/new.cs']);
        same(before, late, [], 'arrived');
        """);

    [Fact]
    public void A_new_file_that_a_person_moved_stays_there() => Run("""
        var layout = L.create(map()), more = [['A src/brand/new.cs', 'A src/brand/x.cs']];
        L.keep(layout, 1, ['src/brand/new.cs', 'src/core/new.cs']);
        L.move(layout, M.nodeAt(layout.model, 1, 'src/brand/new.cs'), 200, 210); L.move(layout, M.nodeAt(layout.model, 1, 'src/core/new.cs'), -200, 210);
        var before = spots(layout);
        same(before, layout, [], 'moved');
        layout = L.update(layout, map(more)); L.keep(layout, 1, ['src/core/new.cs']);
        same(before, layout, more, 'committed');
        """);

    [Fact]
    public void A_file_that_is_saved_while_newer_data_is_arranged_is_in_the_result() => Run("""
        var layout = L.create(map()), more = [['A src/core/x.cs']];
        L.keep(layout, 1, ['src/core/1.cs']);
        var work = L.begin(map(more), null, layout); L.advance(work, function () { return true; });
        L.keep(layout, 1, ['src/core/1.cs', 'src/brand/2.cs']);
        var before = spots(layout);
        while (!L.advance(work, function () { return true; }));
        same(before, work.layout, more, 'later');
        """);

    /// <summary>A save is a small thing also in a large repository.</summary>
    [Fact]
    public void The_same_list_again_changes_nothing()
    {
        var scripts = Run("var layout = L.create(map()); L.keep(layout, 1, ['src/core/1.cs']); var revision = layout.revision, filled = layout.filled, again = L.keep(layout, 1, ['src/core/1.cs']);");
        Assert.True(scripts.Is("revision === layout.revision && filled === layout.filled && again === false"));
    }
}
