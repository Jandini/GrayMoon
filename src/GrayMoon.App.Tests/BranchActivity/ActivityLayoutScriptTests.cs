namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// Where the browser puts things (<c>activity-layout.js</c>). What a person already knows has to stay where it is. The numbers here are the promise:
/// a commit moves nothing inside a repository, and other repositories only when an area needs more than the gap around it.
/// </summary>
public sealed class ActivityLayoutScriptTests
{
    [Fact]
    public void The_same_data_always_gives_the_same_picture()
    {
        const string Make = "var layout = L.create(gmModel(gmData('g', gmWorkspace(9, 8, 14))), null); var places = JSON.stringify(Array.from(gmPlaces(layout)));";
        var one = new ActivityScripts().Run(Make);
        var two = new ActivityScripts().Run("Math.random = Date.now = function () { throw new Error('not allowed'); };" + Make);

        Assert.Equal(one.Text("places"), two.Text("places"));
        Assert.True(one.Number("gmPlaces(layout).size") > 400);
    }

    [Fact]
    public void Nothing_covers_anything_else_and_every_node_has_a_place()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', gmWorkspace(14, 10, 16))), layout = L.create(model, null), missing = 0, outside = 0;
            for (var n = 0; n < model.nodeCount; n++) {
                var at = L.placeOf(layout, n), area = layout.repositories[model.repoOf[n]];
                if (!at || !isFinite(at.x) || !isFinite(at.y)) { missing++; continue; }
                if (Math.hypot(at.x - area.x - area.cx, at.y - area.y - area.cy) > area.r) outside++;
            }
            var used = 0, space = 0;
            layout.repositories.forEach(function (a) { space += a.r * a.r; a.bubbles.forEach(function (b) { used += layout.bubbles[b].r * layout.bubbles[b].r; }); });
            """);

        Assert.Equal([0, 0, 0], scripts.Get<int[]>("[gmOverlaps(layout), missing, outside]"));
        // Compact: the stand-in of the renderer benchmark filled less than a tenth of its areas.
        Assert.InRange(scripts.Number("used / space"), 0.33, 1);
    }

    [Fact]
    public void New_commits_move_nothing_in_their_repository_and_the_others_only_a_little()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(12, 14, 9);
            function upTo(commits) { return gmModel(gmData('g' + commits, all.map(function (r) { return Object.assign({}, r, { commits: r.commits.slice(0, commits) }); }))); }
            var layout = L.create(upTo(4), null), inside = 0, others = 0, checked = 0;
            for (var c = 5; c <= 14; c++) {
                var before = gmPlaces(layout), radius = layout.repositories.map(function (a) { return a.r; });
                layout = L.update(layout, upTo(c));
                var moved = gmMoved(before, gmPlaces(layout)), grew = Math.max.apply(null, layout.repositories.map(function (a, i) { return a.r - radius[i]; }));
                inside = Math.max(inside, moved.inside);
                others = Math.max(others, moved.most);
                checked += moved.count;
            }
            var again = L.create(upTo(14), L.snapshot(layout));
            var small = L.update(L.create(upTo(4), null), gmModel(gmData('s', all.map(function (r, i) {
                return Object.assign({}, r, { commits: r.commits.slice(0, 4).concat(i === 3 ? [{ sha: 'new', at: 9000, files: ['A src/Part1/New.cs', 'M ' + r.commits[0].files[0].slice(2)] }] : []) }); }))));
            var one = gmMoved(gmPlaces(L.create(upTo(4), null)), gmPlaces(small));
            """);

        Assert.True(scripts.Number("checked") > 3000);
        Assert.InRange(scripts.Number("inside"), 0, 1e-6);
        // Twelve repositories get a commit with nine files at once, ten times. The areas are 300 to 500 wide, and the whole map is about 2000.
        Assert.InRange(scripts.Number("others"), 0, 70);
        Assert.InRange(scripts.Number("one.most"), 0, 1e-6);
        Assert.Equal(0, scripts.Number("gmOverlaps(layout)"));
        // What was stored brings back the picture that grew, and not a new one.
        Assert.InRange(scripts.Number("gmMoved(gmPlaces(layout), gmPlaces(again)).most"), 0, 1e-6);
    }

    [Fact]
    public void One_commit_in_one_repository_moves_the_others_by_less_than_the_gap_between_them()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(12, 9, 9), worst = 0, pushed = 0, cases = 0;
            function upTo(commits, one) { return gmModel(gmData('g' + commits + '-' + one, all.map(function (r, i) { return Object.assign({}, r, { commits: r.commits.slice(0, commits + (i === one ? 1 : 0)) }); }))); }
            [4, 6, 8].forEach(function (c) {
                var base = L.create(upTo(c, -1), null), before = gmPlaces(base);
                for (var one = 0; one < 12; one += 2) { var next = L.update(base, upTo(c, one)); worst = Math.max(worst, gmMoved(before, gmPlaces(next)).most); pushed += next.lastSettle.moved; cases++; }
            });
            """);

        Assert.Equal(18, scripts.Number("cases"));
        Assert.InRange(scripts.Number("worst"), 0, 20);
        Assert.InRange(scripts.Number("pushed / cases"), 0, 1);
    }

    [Fact]
    public void What_a_person_moved_stays_there_and_the_neighbours_make_room()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(10, 12, 9);
            function upTo(commits) { return gmModel(gmData('g' + commits, all.map(function (r) { return Object.assign({}, r, { commits: r.commits.slice(0, commits) }); }))); }
            var model = upTo(6), layout = L.create(model, null), folder = M.nodeAt(model, 3, 'src/Part1'), file = model.firstChild[folder];
            while (!model.isFile[file]) file = model.nextSibling[file];
            var filePath = M.pathOf(model, file), other = L.placeOf(layout, 5), start = L.placeOf(layout, folder), fileStart = L.placeOf(layout, file);
            L.move(layout, folder, start.x + 300, start.y - 40);
            var carried = L.placeOf(layout, file);
            L.move(layout, file, carried.x + 5, carried.y + 6);
            L.move(layout, 1, other.x, other.y);
            var room = L.makeRoom(layout, 1);
            var pins = { repository: L.placeOf(layout, 1), folder: L.placeOf(layout, folder), file: L.placeOf(layout, file) };
            var grown = L.update(layout, upTo(12)), later = gmPlaces(grown), reloaded = gmPlaces(L.create(upTo(12), JSON.parse(JSON.stringify(L.snapshot(layout)))));
            function far(places) { return Math.max(Math.hypot(places.get('2/').x - pins.repository.x, places.get('2/').y - pins.repository.y),
                offset(places, '3/src/Part1', pins.folder), offset(places, '3/' + filePath, pins.file)); }
            var home = layout.repositories[2];
            function offset(places, path, pin) { var hub = places.get('3/'); return Math.hypot(places.get(path).x - hub.x - (pin.x - home.x), places.get(path).y - hub.y - (pin.y - home.y)); }
            """);

        Assert.Equal([300, -40], scripts.Get<double[]>("[carried.x - fileStart.x, carried.y - fileStart.y].map(Math.round)"));
        Assert.True(scripts.Number("room.moved") >= 1);
        Assert.Equal(scripts.Get<double[]>("[other.x, other.y]"), scripts.Get<double[]>("[pins.repository.x, pins.repository.y]"));
        Assert.InRange(scripts.Number("far(later)"), 0, 1e-6);
        Assert.InRange(scripts.Number("far(reloaded)"), 0, 1e-6);
        Assert.InRange(scripts.Number("(L.unpin(grown, M.nodeAt(grown.model, 3, 'src/Part1')), gmMoved(gmPlaces(grown), later, function (p) { return !p.startsWith('3/src/Part1/'); }).inside)"), 290, 320);
    }

    [Fact]
    public void Two_pinned_repositories_may_cover_each_other_and_neither_moves()
    {
        var scripts = new ActivityScripts().Run("""
            var layout = L.create(gmModel(gmData('g', gmWorkspace(6, 5, 8))), null);
            L.move(layout, 0, 10, 20); L.makeRoom(layout, 0);
            L.move(layout, 1, 15, 25); L.makeRoom(layout, 1);
            """);

        Assert.Equal([10, 20, 15, 25], scripts.Get<double[]>("[0, 1].map(function (r) { return [layout.repositories[r].x, layout.repositories[r].y]; }).flat()"));
        Assert.Equal(1, scripts.Number("gmOverlaps(layout)"));
    }

    [Fact]
    public void After_a_rewrite_every_path_that_is_left_keeps_its_place()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(6, 8, 9), layout = L.create(gmModel(gmData('1', all)), null), before = gmPlaces(layout);
            // Repository 3 is squashed: other SHAs, some files gone, some new, and the rows in another order.
            var files = Array.from(new Set(all[2].commits.map(function (c) { return c.files; }).flat().map(function (f) { return f.slice(2); }))).reverse();
            var kept = files.filter(function (_, i) { return i % 4 !== 0; });
            var changed = all.slice();
            changed[2] = Object.assign({}, all[2], { commits: [{ sha: 'squashed', at: 9000, files: kept.concat(['src/Part0/Brand/New.cs', 'other/new.txt']).map(function (f) { return 'A ' + f; }) }] });
            var after = L.update(layout, gmModel(gmData('2', changed))), places = gmPlaces(after), moved = gmMoved(before, places);
            """);

        Assert.Equal([true, false], scripts.Get<bool[]>("[after.repositories[2].rewritten, after.repositories[1].rewritten]"));
        Assert.True(scripts.Is("kept.every(function (f) { return places.has('3/' + f); }) && !places.has('3/' + files[0]) && places.has('3/other/new.txt')"));
        Assert.InRange(scripts.Number("moved.inside"), 0, 1e-6);
        Assert.Equal(0, scripts.Number("gmOverlaps(after)"));
    }

    [Fact]
    public void Repositories_that_come_and_go_leave_the_others_alone()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(9, 5, 8), layout = L.create(gmModel(gmData('1', all.slice(0, 7))), null), before = gmPlaces(layout);
            var after = L.update(layout, gmModel(gmData('2', all.filter(function (_, i) { return i !== 2; }))));
            """);

        Assert.InRange(scripts.Number("gmMoved(before, gmPlaces(after)).most"), 0, 1e-6);
        Assert.True(scripts.Is("gmPlaces(after).has('9/') && !gmPlaces(after).has('3/')"));
        Assert.Equal(0, scripts.Number("gmOverlaps(after)"));
    }

    [Fact]
    public void Repositories_that_depend_on_each_other_are_near()
    {
        var scripts = new ActivityScripts().Run("""
            var layout = L.create(gmModel(gmData('g', gmWorkspace(40, 3, 6))), null), linked = 0, links = 0, any = 0, pairs = 0;
            layout.repositories.forEach(function (a, r) {
                layout.repositories.forEach(function (b, o) {
                    if (o === r) return;
                    var d = Math.hypot(a.x + a.cx - b.x - b.cx, a.y + a.cy - b.y - b.cy);
                    any += d; pairs++;
                    if (layout.model.manifest.repositories[r].dependsOn.indexOf(b.id) >= 0) { linked += d; links++; }
                });
            });
            """);

        Assert.InRange(scripts.Number("linked / links / (any / pairs)"), 0, 0.6);
    }

    [Fact]
    public void A_workspace_without_commits_has_a_place_for_every_repository()
    {
        var scripts = new ActivityScripts().Run("""
            var layout = L.create(gmModel(gmData('g', [{ id: 1, name: 'api', dependsOn: [2] }, { id: 2, name: 'lib' }, { id: 3, name: 'broken', state: 'Failed', coverage: 'Unavailable' }, { id: 4, name: 'new', state: 'Missing', coverage: null }])), null);
            var nothing = L.create(gmModel(gmData('g', [])), null);
            """);

        Assert.Equal(0, scripts.Number("gmOverlaps(layout)"));
        Assert.True(scripts.Is("layout.repositories.every(function (a) { return a.r >= 20 && isFinite(a.x) && isFinite(a.y); })"));
        Assert.True(scripts.Is("L.boundsOf(nothing).right > L.boundsOf(nothing).left"));
    }

    [Fact]
    public void Thousands_of_files_in_one_folder_do_not_push_everything_else_aside()
    {
        var scripts = new ActivityScripts().Run("""
            function many(count) { var files = []; for (var i = 0; i < count; i++) files.push('A data/record-' + i + '.json'); return files; }
            function made(first, then) { return gmModel(gmData('g' + then, [{ id: 1, name: 'data', commits: [{ sha: '1', at: 1, files: many(first) }].concat(then ? [{ sha: '2', at: 2, files: many(first + then).slice(first) }] : []) }])); }
            var small = L.create(made(60, 0), null), large = L.create(made(8000, 0), null), grown = L.update(small, made(60, 5000));
            var places = new Set(Array.from(gmPlaces(large).values()).map(function (p) { return Math.round(p.x * 10) + ' ' + Math.round(p.y * 10); }));
            """);

        Assert.InRange(scripts.Number("large.repositories[0].r / small.repositories[0].r"), 1, 6);
        Assert.Equal(8002, scripts.Number("places.size"));
        Assert.InRange(scripts.Number("gmMoved(gmPlaces(small), gmPlaces(grown)).most"), 0, 1e-6);
        Assert.Equal(0, scripts.Number("gmOverlaps(grown)"));
    }

    [Fact]
    public void A_folder_that_only_leads_to_another_has_no_place_of_its_own_until_something_is_in_it()
    {
        var scripts = new ActivityScripts().Run("""
            function made(files) { return gmModel(gmData('g' + files.length, [{ id: 1, name: 'api', commits: files.map(function (f, i) { return { sha: '' + i, at: i, files: ['A ' + f] }; }) }])); }
            var one = L.create(made(['src/lib/deep/a.txt']), null), two = L.update(one, made(['src/lib/deep/a.txt', 'src/lib/b.txt'])), three = L.update(two, made(['src/lib/deep/a.txt', 'src/lib/b.txt', 'src/web/c.txt']));
            function hub(layout, path) { return L.placeOf(layout, M.nodeAt(layout.model, 1, path)); }
            function same(a, b) { return a.x === b.x && a.y === b.y; }
            """);

        Assert.True(scripts.Is("same(hub(one, 'src'), hub(one, 'src/lib/deep')) && same(hub(one, 'src/lib'), hub(one, 'src/lib/deep'))"));
        Assert.True(scripts.Is("same(hub(two, 'src/lib/deep'), hub(one, 'src/lib/deep')) && !same(hub(two, 'src/lib'), hub(two, 'src/lib/deep')) && same(hub(two, 'src'), hub(two, 'src/lib'))"));
        Assert.True(scripts.Is("!same(hub(three, 'src'), hub(three, 'src/lib')) && same(hub(three, 'src/lib'), hub(two, 'src/lib'))"));
        Assert.Equal(["src", "lib", "deep", "web"], scripts.Get<string[]>("['src', 'src/lib', 'src/lib/deep', 'src/web'].map(function (p) { return S.titleOf(three, L.bubbleFor(three, M.nodeAt(three.model, 1, p))); })"));
        Assert.Equal("src/lib/deep", scripts.Text("S.titleOf(one, L.bubbleFor(one, M.nodeAt(one.model, 1, 'src')))"));
    }

    [Fact]
    public void A_path_can_be_a_file_and_a_folder()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: '1', at: 1, files: ['D a', 'M b/c/d'] }, { sha: '2', at: 2, files: ['A a/b.txt', 'A b/c/e/f'] }] }]));
            var layout = L.create(model, null), a = M.nodeAt(model, 1, 'a'), bubble = L.placeOf(layout, a);
            """);

        Assert.True(scripts.Is("layout.bubbleOf[a] === layout.hub[0] && layout.hub[a] >= 0 && Math.hypot(layout.x[a] - bubble.x, layout.y[a] - bubble.y) > 10"));
        Assert.Equal(0, scripts.Number("gmOverlaps(layout)"));
    }

    [Fact]
    public void After_a_rewrite_the_places_stay_through_every_later_update()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(4, 8, 9), first = L.update(L.create(gmCut(all, 3), null), gmCut(all, 8)), before = gmPlaces(first);
            var files = Array.from(new Set(all[2].commits.map(function (c) { return c.files; }).flat().map(function (f) { return f.slice(2); }))).reverse();
            function branch(shas) { var changed = all.slice(); changed[2] = Object.assign({}, all[2], { commits: shas.map(function (s, i) { return { sha: s, at: 9000 + i, files: i === 0 ? files.map(function (f) { return 'A ' + f; }) : ['A src/Part' + i + '/New' + s + '.cs', 'M ' + files[i]] }; }) }); return gmModel(gmData(shas.join(), changed)); }
            var layout = first, moved = [], small = [];
            [['squashed'], ['squashed', 'x1'], ['squashed', 'x1', 'x2'], ['again', 'x1', 'x2'], ['again', 'x1', 'x2', 'x3']].forEach(function (shas) {
                var last = gmPlaces(layout);
                layout = L.update(layout, branch(shas));
                moved.push(gmMoved(before, gmPlaces(layout)).inside);
                small.push(gmMoved(last, gmPlaces(layout)).inside);
            });
            var stored = gmCopy(L.snapshot(layout)), entry = stored.repositories[2], again = L.create(layout.model, stored);
            """);

        Assert.All(scripts.Get<double[]>("moved.concat(small)"), way => Assert.InRange(way, 0, 1e-6));
        Assert.Equal(0, scripts.Number("gmOverlaps(layout)"));
        // The stored text says that there is nothing to make the same arrangement from. The other repositories come back as they were.
        Assert.True(scripts.Is("entry.commits === null && entry.sha === null && stored.repositories[1].commits === 3"));
        Assert.InRange(scripts.Number("gmMoved(gmPlaces(layout), gmPlaces(again), function (p) { return p.indexOf('3/') === 0; }).most"), 0, 1e-6);
        Assert.InRange(scripts.Number("(function (l) { return gmMoved(gmPlaces(again), gmPlaces(l)).most; })(L.create(layout.model, gmCopy(L.snapshot(again))))"), 0, 1e-6);
    }

    [Fact]
    public void An_amended_commit_after_the_basis_leaves_the_rest_in_place_also_after_a_reload()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(3, 9, 9), base = L.create(gmCut(all, 5), null), grown = L.update(base, gmCut(all, 8)), before = gmPlaces(grown);
            var amended = gmCut(all, 7, 1, [{ sha: 'amended', at: 9000, files: all[1].commits[7].files.slice(1).concat(['A src/Part9/Amended.cs']) }]);
            var later = gmCut(all, 7, 1, [{ sha: 'amended', at: 9000, files: all[1].commits[7].files.slice(1).concat(['A src/Part9/Amended.cs']) }, { sha: 'next', at: 9001, files: ['A src/Part9/Next.cs'] }]);
            var one = L.update(grown, amended), two = L.update(one, later), kept = new Set(gmPlaces(L.update(base, gmCut(all, 7))).keys());
            function others(path) { return !kept.has(path); }
            """);

        Assert.Equal([5, 5], scripts.Get<int[]>("[one, two].map(function (l) { return l.repositories[1].commits; })"));
        Assert.InRange(scripts.Number("Math.max(gmMoved(before, gmPlaces(one), others).inside, gmMoved(before, gmPlaces(two), others).inside, gmMoved(gmPlaces(one), gmPlaces(two)).inside)"), 0, 1e-6);
        Assert.Equal(scripts.Text("gmShape(two)"), scripts.Text("gmShape(L.create(later, gmCopy(L.snapshot(one))))"));
    }

    [Fact]
    public void Updates_one_by_one_give_what_a_full_replay_gives()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(5, 12, 11), layout = L.create(gmCut(all, 3), null), stored = gmCopy(L.snapshot(layout)), different = [];
            for (var c = 4; c <= 12; c++) {
                var one = c % 5;
                layout = L.update(layout, gmCut(all, c - 1, one, [all[one].commits[c - 1]]));
                layout = L.update(layout, gmCut(all, c));
                if (gmShape(layout) !== gmShape(L.create(gmCut(all, c), stored))) different.push(c);
                if (JSON.stringify(Array.from(gmPlaces(layout))) !== JSON.stringify(Array.from(gmPlaces(L.create(gmCut(all, c), gmCopy(L.snapshot(layout))))))) different.push(-c);
            }
            """);

        Assert.Empty(scripts.Get<int[]>("different"));
    }

    [Fact]
    public void An_update_costs_what_changed_and_not_the_whole_map()
    {
        // Arranging all of it takes more than ten times as many statements.
        var scripts = new ActivityScripts(maxStatements: 700_000).Run("var all = gmWorkspace(30, 5, 12), next = gmCut(all, 4, 7, [all[7].commits[4]]);");
        Assert.ThrowsAny<Exception>(() => scripts.Run("L.create(gmCut(all, 4), null)"));
        scripts.Run("var work = L.begin(gmCut(all, 4), null);");
        while (!scripts.Is("L.advance(work, (function () { var n = 0; return function () { return ++n >= 10; }; })())"))
        {
        }

        scripts.Run("var before = gmPlaces(work.layout);").Run("var after = L.update(work.layout, next);");

        Assert.Equal(0, scripts.Number("gmMoved(before, gmPlaces(after)).inside < 1e-6 ? 0 : 1"));
        Assert.Equal(5, scripts.Number("next.stepRepo.filter(function (r) { return r === 7; }).length"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(100000)]
    public void The_first_layout_in_slices_is_the_same_as_in_one_go(int steps)
    {
        var scripts = new ActivityScripts().Run($$"""
            var all = gmWorkspace(8, 9, 10), model = gmCut(all, 9), whole = L.create(model, null), stored = gmCopy(L.snapshot(L.create(gmCut(all, 5), null))), slices = 0, share = [];
            function sliced(snapshot) {
                var work = L.begin(model, snapshot), n = 0;
                while (!L.advance(work, function () { return ++n % {{steps}} === 0; })) { slices++; share.push(work.share); if (work.layout) throw new Error('not ready'); }
                return work.layout;
            }
            var same = gmShape(sliced(null)) === gmShape(whole) && JSON.stringify(Array.from(gmPlaces(sliced(null)))) === JSON.stringify(Array.from(gmPlaces(whole)));
            var sameStored = JSON.stringify(Array.from(gmPlaces(sliced(stored)))) === JSON.stringify(Array.from(gmPlaces(L.create(model, stored))));
            var one = gmCut(all, 9), only = gmModel(gmData('one', [all[0]])), parts = 0, work = L.begin(only, null);
            while (!L.advance(work, function () { return true; })) parts++;
            """);

        Assert.True(scripts.Is("same && sameStored"));
        Assert.True(scripts.Is("share.every(function (s, i) { return s >= 0 && s <= 1; })"));
        if (steps == 1)
            Assert.True(scripts.Number("slices") > 100);
        // One repository is not one slice.
        Assert.True(scripts.Number("parts") > 10);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("'text'")]
    [InlineData("{}")]
    [InlineData("{ version: 1 }")]
    [InlineData("{ version: 1, repositories: 5, pins: {} }")]
    [InlineData("{ version: 1, repositories: [null, 4, 'x', {}], pins: [null, 4, {}] }")]
    [InlineData("{ version: 7, repositories: good.repositories, pins: good.pins }")]
    public void A_snapshot_that_is_none_is_no_snapshot(string stored)
    {
        var scripts = new ActivityScripts().Run($"var model = gmCut(gmWorkspace(4, 5, 7), 5), plain = L.create(model, null), good = L.snapshot(plain); var layout = L.create(model, {stored});");

        Assert.Equal(scripts.Text("JSON.stringify(Array.from(gmPlaces(plain)))"), scripts.Text("JSON.stringify(Array.from(gmPlaces(layout)))"));
    }

    [Theory]
    [InlineData("r.x = null")]
    [InlineData("r.y = NaN")]
    [InlineData("r.x = Infinity")]
    [InlineData("r.x = '12'")]
    [InlineData("r.y = 1e300")]
    [InlineData("r.commits = -3")]
    [InlineData("r.commits = 2.5")]
    [InlineData("r.commits = 'two'; r.sha = {}")]
    [InlineData("r.sha = 7")]
    [InlineData("r.earlier = [{ path: 'src', x: NaN, y: 0, since: 0, until: 9 }]")]
    [InlineData("r.earlier = 'x'")]
    [InlineData("s.repositories.push({ id: 2, x: 5, y: 5, commits: 0, sha: null })")]
    [InlineData("s.pins.push({ repositoryId: 2, path: 'src/Part0', x: NaN, y: 3 })")]
    [InlineData("s.pins.push({ repositoryId: 2, path: 7, x: 1, y: 3 })")]
    [InlineData("s.pins.push({ repositoryId: 2, path: 'src/Part0', x: 1e12, y: 3 })")]
    [InlineData("s.pins.push({ repositoryId: 2, path: '', x: 1, y: Infinity })")]
    [InlineData("s.pins.push({ repositoryId: 2, path: '__proto__', x: 1, y: 2 })")]
    public void What_is_damaged_in_a_snapshot_costs_only_that(string damage)
    {
        var scripts = new ActivityScripts().Run($$"""
            var all = gmWorkspace(4, 6, 7), model = gmCut(all, 6), layout = L.create(gmCut(all, 4), null), folder = M.nodeAt(layout.model, 4, 'src/Part1'), at = L.placeOf(layout, folder);
            L.move(layout, folder, at.x + 900, at.y);
            L.move(layout, 2, 4000, 100);
            var good = L.create(model, gmCopy(L.snapshot(layout))), s = gmCopy(L.snapshot(layout)), r = s.repositories[1];
            {{damage}};
            var again = L.create(model, s), wrong = [];
            gmPlaces(again).forEach(function (p, path) { if (!isFinite(p.x) || !isFinite(p.y) || Math.abs(p.x) > 1e5) wrong.push(path); });
            function others(path) { return path.indexOf('2/') === 0; }
            """);

        Assert.Empty(scripts.Get<string[]>("wrong"));
        // The pinned repository and the pinned folder are where they were, and so is the inside of every other repository.
        Assert.Equal([4000, 100], scripts.Get<double[]>("[again.repositories[2].x, again.repositories[2].y]"));
        Assert.InRange(scripts.Number("gmMoved(gmPlaces(good), gmPlaces(again), others).inside"), 0, 1e-6);
        Assert.Equal(0, scripts.Number("gmOverlaps(again)"));
    }

    [Fact]
    public void A_snapshot_with_far_too_many_entries_is_cut()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmCut(gmWorkspace(2, 4, 5), 4), s = gmCopy(L.snapshot(L.create(model, null)));
            for (var i = 0; i < 9000; i++) s.pins.push({ repositoryId: 1, path: 'gone/' + i, x: 1, y: 2 });
            s.repositories[1].earlier = Array.from({ length: 900 }, function (_, i) { return { path: 'gone/' + i, x: 1, y: 2, since: 0, until: 1 }; });
            var layout = L.create(model, s), again = L.snapshot(layout);
            """);

        Assert.Equal(2000, scripts.Number("again.pins.length"));
        Assert.True(scripts.Is("again.repositories[1].earlier === undefined && again.repositories[1].x === s.repositories[1].x"));
    }

    [Fact]
    public void Pinned_repositories_that_grow_into_each_other_stay_and_the_result_says_so()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(3, 12, 12), layout = L.create(gmCut(all, 3), null), a = layout.repositories[0], b = layout.repositories[1];
            L.move(layout, 0, 0, 0);
            L.move(layout, 1, a.cx - b.cx + a.r + b.r + 12, a.cy - b.cy);
            var apart = L.makeRoom(layout, 1).overlaps, places = [a.x, a.y, b.x, b.y], grown = L.update(layout, gmCut(all, 12)), again = L.create(gmCut(all, 12), gmCopy(L.snapshot(grown)));
            """);

        Assert.Equal("[]", scripts.Text("JSON.stringify(apart)"));
        Assert.Equal("[[1,2]]", scripts.Text("JSON.stringify(grown.lastSettle.overlaps)"));
        Assert.Equal("[[1,2]]", scripts.Text("JSON.stringify(again.lastSettle.overlaps)"));
        Assert.Equal(scripts.Get<double[]>("places"), scripts.Get<double[]>("[0, 1].map(function (r) { return [grown.repositories[r].x, grown.repositories[r].y]; }).flat()"));
        Assert.Equal(1, scripts.Number("gmOverlaps(grown)"));
    }

    [Fact]
    public void A_folder_that_is_shown_by_another_one_can_be_unpinned()
    {
        var scripts = new ActivityScripts().Run("""
            var layout = L.create(gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: '1', at: 1, files: ['A src/lib/deep/a.txt', 'A b.txt'] }] }])), null), before = gmPlaces(layout), src = M.nodeAt(layout.model, 1, 'src');
            var pinned = [L.isPinned(layout, src)];
            L.move(layout, src, 500, 40); pinned.push(L.isPinned(layout, src));
            var there = L.placeOf(layout, src), taken = L.unpin(layout, src); pinned.push(L.isPinned(layout, src));
            """);

        Assert.Equal([500, 40], scripts.Get<double[]>("[there.x, there.y].map(Math.round)"));
        Assert.True(scripts.Is("taken"));
        Assert.Equal([false, true, false], scripts.Get<bool[]>("pinned"));
        Assert.InRange(scripts.Number("gmMoved(before, gmPlaces(layout)).most"), 0, 1e-6);
        Assert.Equal(0, scripts.Number("layout.pins.size"));
        Assert.False(scripts.Is("L.unpin(layout, src)"));
    }

    [Fact]
    public void New_folders_keep_clear_of_what_a_person_moved()
    {
        // The person puts a folder exactly where the next new folder would go, and later moves it again.
        var scripts = new ActivityScripts().Run("""
            function made(count) { var commits = [{ sha: '0', at: 0, files: ['A src/One/a.cs', 'A src/One/b.cs', 'A src/Two/c.cs', 'A src/Two/d.cs', 'A src/c.cs'] }];
                for (var i = 1; i <= count; i++) commits.push({ sha: '' + i, at: i, files: ['A src/New' + i + '/a.cs', 'A src/New' + i + '/b.cs', 'A src/One/more' + i + '.cs'] });
                return gmModel(gmData('g' + count, [{ id: 1, name: 'api', commits: commits }])); }
            function at(layout, path) { return L.placeOf(layout, M.nodeAt(layout.model, 1, path)); }
            function covered(layout) {
                var found = [];
                layout.bubbles.forEach(function (a, i) { layout.bubbles.slice(i + 1).forEach(function (b) { if (Math.hypot(a.x - b.x, a.y - b.y) < a.r + b.r) found.push(M.pathOf(layout.model, a.folder) + ' ' + M.pathOf(layout.model, b.folder)); }); });
                return found;
            }
            var base = L.create(made(0), null), next = at(L.update(base, made(1)), 'src/New1');
            L.move(base, M.nodeAt(base.model, 1, 'src/One'), next.x, next.y);
            var layout = L.update(L.update(base, made(1)), made(3)), four = at(L.update(layout, made(4)), 'src/New4'), found = covered(layout);
            L.move(layout, M.nodeAt(layout.model, 1, 'src/One'), four.x, four.y);
            var places = gmPlaces(layout), grown = L.update(layout, made(6)), reloaded = L.create(made(6), gmCopy(L.snapshot(grown)));
            found = found.concat(covered(grown).filter(function (pair) { return /New[456]/.test(pair); }));
            """);

        Assert.Empty(scripts.Get<string[]>("found"));
        Assert.InRange(scripts.Number("gmMoved(places, gmPlaces(grown)).most"), 0, 1e-6);
        // The places depend on where the pin was at that time, and the snapshot knows that.
        Assert.InRange(scripts.Number("gmMoved(gmPlaces(grown), gmPlaces(reloaded)).most"), 0, 1e-6);
    }

    [Fact]
    public void Opened_folders_do_not_change_where_later_commits_go()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(2, 8, 9), plain = L.create(gmCut(all, 5), null), opened = L.create(gmCut(all, 5), null);
            L.addNodes(opened, M.addTreePage(opened.model, { schemaVersion: 1, repositoryId: 1, sha: 'x', folder: 'src', nextOffset: null, entries: [{ name: 'quiet.txt', kind: 'File' }, { name: 'Part9', kind: 'Folder' }] }));
            """);

        Assert.Equal(scripts.Text("gmShape(L.update(plain, gmCut(all, 8)))"), scripts.Text("gmShape(L.update(opened, gmCut(all, 8)))"));
    }

    private const string Covered = """
        // Pairs of bubbles that cover each other where they are shown.
        function covered(layout) {
            var found = [];
            layout.bubbles.forEach(function (a, i) { layout.bubbles.slice(i + 1).forEach(function (b) { if (Math.hypot(a.x - b.x, a.y - b.y) < a.r + b.r - 0.001) found.push(M.pathOf(layout.model, a.folder) + ' ' + M.pathOf(layout.model, b.folder)); }); });
            return found;
        }
        function text(layout) { return JSON.stringify(Array.from(gmPlaces(layout)).map(function (e) { return [e[0], Math.round(e[1].x * 1e6), Math.round(e[1].y * 1e6)]; })); }
        function sliced(work, each) { for (var n = 0; !L.advance(work, function () { return true; }); n++) if (each) each(n); return work.layout; }
        """;

    [Fact]
    public void An_update_in_slices_is_the_same_as_in_one_go()
    {
        var scripts = new ActivityScripts().Run(Covered + """
            var all = gmWorkspace(6, 9, 9), layout = L.create(gmCut(all, 4), null);
            L.move(layout, M.nodeAt(layout.model, 2, 'src/Part1'), 700, 30); L.move(layout, 3, 2000, 10);
            var changed = all.slice(); changed[4] = Object.assign({}, all[4], { commits: [{ sha: 'squash', at: 9000, files: all[4].commits[0].files }] });
            var next = gmCut(changed, 9), whole = L.update(layout, next), last = 0, steps = 0, parts = sliced(L.begin(next, null, layout), function () { steps++; });
            """);

        Assert.True(scripts.Is("text(whole) === text(parts) && JSON.stringify(L.snapshot(whole)) === JSON.stringify(L.snapshot(parts))"));
        Assert.True(scripts.Number("steps") > 50);
    }

    [Theory]
    [InlineData("L.move(layout, M.nodeAt(layout.model, 1, 'src/Part1'), 640, -20)")]
    [InlineData("L.move(layout, 0, 900, 900); L.makeRoom(layout, 0)")]
    [InlineData("L.move(layout, 3, 900, 900)")]
    [InlineData("L.unpin(layout, M.nodeAt(layout.model, 2, 'src'))")]
    [InlineData("L.addNodes(layout, M.addTreePage(layout.model, tree))")]
    [InlineData("M.addTreePage(next, tree)")]
    public void What_a_person_does_during_an_update_in_slices_is_in_the_result(string action)
    {
        var scripts = new ActivityScripts().Run(Covered + $$"""
            var all = gmWorkspace(4, 7, 8), tree = { schemaVersion: 1, repositoryId: 1, sha: 'x', folder: 'src', nextOffset: null, entries: [{ name: 'quiet.txt', kind: 'File' }, { name: 'Part9', kind: 'Folder' }] }, different = [], steps = 0;
            function start() { var layout = L.create(gmCut(all, 4), null), src = M.nodeAt(layout.model, 2, 'src'); L.move(layout, src, 500, 5); return layout; }
            sliced(L.begin(gmCut(all, 7), null, start()), function () { steps++; });
            for (var at = 0; at < steps; at += Math.ceil(steps / 9)) {
                var layout = start(), next = gmCut(all, 7), work = L.begin(next, null, layout);
                var parts = sliced(work, function (n) { if (n === at) { {{action}}; } });
                if (text(parts) !== text(L.update(layout, next)) || JSON.stringify(L.snapshot(parts)) !== JSON.stringify(L.snapshot(L.update(layout, next)))) different.push(at);
            }
            """);

        Assert.True(scripts.Number("steps") > 30);
        Assert.Empty(scripts.Get<int[]>("different"));
    }

    [Theory]
    [InlineData("next")]
    [InlineData("layout.model")]
    public void Nodes_that_are_added_during_an_update_in_slices_start_it_again(string model)
    {
        var scripts = new ActivityScripts().Run(Covered + $$"""
            var all = gmWorkspace(3, 6, 8), layout = L.create(gmCut(all, 3), null), next = gmCut(all, 6), quiet = 0, after = 0;
            sliced(L.begin(next, null, layout), function () { quiet++; });
            sliced(L.begin(next, null, layout), function (n) {
                if (n === quiet - 5) M.addTreePage({{model}}, { schemaVersion: 1, repositoryId: 1, sha: 'x', folder: 'src', nextOffset: null, entries: [{ name: 'quiet.txt', kind: 'File' }] });
                else if (n > quiet - 5) after++;
            });
            """);

        Assert.True(scripts.Number("quiet") > 20);
        Assert.InRange(scripts.Number("Math.abs(after - quiet)"), 0, 2);
    }

    [Fact]
    public void An_update_that_is_disturbed_again_and_again_ends_when_the_person_stops()
    {
        var scripts = new ActivityScripts().Run(Covered + """
            var all = gmWorkspace(3, 6, 8), layout = L.create(gmCut(all, 3), null), next = gmCut(all, 6), folder = M.nodeAt(layout.model, 1, 'src/Part1'), quiet = 0, after = 0, moves = 0;
            sliced(L.begin(next, null, layout), function () { quiet++; });
            var parts = sliced(L.begin(next, null, layout), function () { if (moves < 300) { moves++; L.move(layout, folder, 500 + moves, 40); } else after++; });
            """);

        Assert.Equal(300, scripts.Number("moves"));
        // From the last move on it needs as many steps as an update that nobody disturbed.
        Assert.InRange(scripts.Number("Math.abs(after - quiet)"), 0, 2);
        Assert.Equal([800, 40], scripts.Get<double[]>("(function (p, a) { return [p.x - a.x + layout.repositories[0].x, p.y - a.y + layout.repositories[0].y].map(Math.round); })(L.placeOf(parts, M.nodeAt(next, 1, 'src/Part1')), parts.repositories[0])"));
    }

    [Fact]
    public void A_repository_that_is_arranged_anew_keeps_clear_of_what_a_person_moved()
    {
        var scripts = new ActivityScripts().Run(Covered + """
            var files = []; for (var i = 0; i < 40; i++) files.push('A src/Part' + i + '/a.cs', 'A src/Part' + i + '/b.cs', 'A src/Part' + i + '/Deep/c.cs', 'A src/Part' + i + '/Deep/d.cs');
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: '1', at: 1, files: files }] }])), plain = L.create(model, null), found = [], moved = [];
            [5, 11, 23, 37].forEach(function (i) {
                var at = L.placeOf(plain, M.nodeAt(model, 1, 'src/Part' + (39 - i))), area = plain.repositories[0];
                // The basis is gone: a rewrite and a reload.
                var stored = { version: 1, repositories: [{ id: 1, x: 7, y: 9, commits: null, sha: null }], pins: [{ repositoryId: 1, path: 'src/Part' + i, x: at.x - area.x, y: at.y - area.y, since: 1 }, { repositoryId: 1, path: 'src/Part3/a.cs', x: 60, y: 60, since: 0 }] };
                var layout = L.create(model, stored), pin = L.placeOf(layout, M.nodeAt(model, 1, 'src/Part' + i)), again = L.create(model, gmCopy(L.snapshot(layout)));
                found = found.concat(covered(layout));
                moved.push(gmMoved(gmPlaces(layout), gmPlaces(again)).most, Math.hypot(pin.x - 7 - at.x + area.x, pin.y - 9 - at.y + area.y));
            });
            """);

        Assert.Empty(scripts.Get<string[]>("found"));
        Assert.All(scripts.Get<double[]>("moved"), way => Assert.InRange(way, 0, 1e-6));
    }

    [Fact]
    public void A_pinned_folder_does_not_have_to_keep_clear_of_its_own_pin()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmCut(gmWorkspace(1, 9, 9), 9), plain = L.create(model, null), area = plain.repositories[0], most = 0;
            plain.bubbles.slice(-1).forEach(function (b) { // the last one that got a place
                var at = L.placeOf(plain, b.folder), layout = L.create(model, { version: 1, repositories: [{ id: 1, x: area.x, y: area.y, commits: null, sha: null }], pins: [{ repositoryId: 1, path: M.pathOf(model, b.folder), x: at.x - area.x, y: at.y - area.y, since: 4 }] });
                most = Math.max(most, gmMoved(gmPlaces(plain), gmPlaces(layout)).most);
                L.unpin(layout, b.folder);
                most = Math.max(most, gmMoved(gmPlaces(plain), gmPlaces(layout)).most);
            });
            """);

        Assert.InRange(scripts.Number("most"), 0, 1e-6);
    }

    [Fact]
    public void A_pin_made_after_the_arrangement_does_not_change_it_after_a_reload()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(2, 8, 9), layout = L.create(gmCut(all, 5), null), other = L.placeOf(layout, M.nodeAt(layout.model, 1, 'src/Part2'));
            L.move(layout, M.nodeAt(layout.model, 1, 'src/Part1'), other.x, other.y);
            var same = gmMoved(gmPlaces(layout), gmPlaces(L.create(gmCut(all, 5), gmCopy(L.snapshot(layout))))).most;
            """);

        Assert.InRange(scripts.Number("same"), 0, 1e-6);
    }

    [Fact]
    public void Only_a_pin_that_made_a_difference_is_remembered()
    {
        var scripts = new ActivityScripts().Run("""
            // Every commit but each hundredth only touches files that are there.
            var commits = [{ sha: '0', at: 0, files: [0, 1, 2, 3, 4, 5, 6, 7, 8, 9].map(function (i) { return ['A src/Part' + i + '/a.cs', 'A src/Part' + i + '/b.cs']; }).flat() }];
            for (var c = 1; c <= 400; c++) commits.push({ sha: '' + c, at: c, files: c % 100 === 0 ? ['A src/New' + c + '/a.cs', 'A src/New' + c + '/b.cs'] : ['M src/Part' + c % 10 + '/a.cs'] });
            function made(count) { return gmModel(gmData('g' + count, [{ id: 1, name: 'api', commits: commits.slice(0, count + 1) }])); }
            var layout = L.create(made(0), null);
            for (var n = 1; n <= 400; n++) {
                if (n % 2 === 0) continue;
                layout = L.update(layout, made(n));
                L.move(layout, M.nodeAt(layout.model, 1, 'src/Part' + n % 7), 300 + n, 200 + n % 90);
            }
            var stored = gmCopy(L.snapshot(layout)), entry = stored.repositories[0], again = L.create(layout.model, stored);
            """);

        Assert.Equal(1, scripts.Number("entry.commits"));
        // Seven pins, and at most four commits that needed room: the last one has no update after it.
        Assert.InRange(scripts.Number("entry.earlier.length"), 1, 28);
        Assert.InRange(scripts.Number("gmMoved(gmPlaces(layout), gmPlaces(again)).most"), 0, 1e-6);
    }

    [Fact]
    public void Pins_that_were_taken_away_between_commits_are_replayed()
    {
        var scripts = new ActivityScripts().Run(Covered + """
            var all = gmWorkspace(2, 12, 9), layout = L.create(gmCut(all, 3), null), different = [];
            for (var c = 4; c <= 12; c++) {
                layout = L.update(layout, gmCut(all, c));
                var one = M.nodeAt(layout.model, 1, 'src/Part' + c % 4), other = M.nodeAt(layout.model, 1, 'src/Part' + (c + 1) % 4), at = L.placeOf(layout, other);
                if (c % 3 === 0) L.unpin(layout, one); else L.move(layout, one, at.x + 30, at.y);
                if (gmMoved(gmPlaces(layout), gmPlaces(L.create(layout.model, gmCopy(L.snapshot(layout))))).most > 1e-6) different.push(c);
            }
            """);

        Assert.Empty(scripts.Get<int[]>("different"));
        Assert.True(scripts.Is("(layout.repositories[0].earlier || []).length > 0"));
    }

    [Fact]
    public void A_reset_to_before_the_basis_keeps_the_places_in_the_session_and_says_that_there_is_no_basis()
    {
        var scripts = new ActivityScripts().Run("""
            var all = gmWorkspace(3, 9, 9), layout = L.update(L.create(gmCut(all, 6), null), gmCut(all, 9)), before = gmPlaces(layout);
            var changed = all.slice(); changed[1] = Object.assign({}, all[1], { commits: all[1].commits.slice(0, 4) });
            var reset = L.update(layout, gmModel(gmData('reset', changed))), places = gmPlaces(reset), forward = L.update(reset, gmCut(all, 9)), stored = gmCopy(L.snapshot(reset));
            var again = L.create(reset.model, stored), emptied = all.slice(); emptied[1] = Object.assign({}, all[1], { commits: [] });
            var empty = L.update(reset, gmModel(gmData('empty', emptied)));
            """);

        Assert.True(scripts.Is("reset.repositories[1].rewritten && stored.repositories[1].commits === null && stored.repositories[0].commits === 6"));
        Assert.InRange(scripts.Number("Math.max(gmMoved(before, places).inside, gmMoved(places, gmPlaces(forward)).inside)"), 0, 1e-6);
        Assert.InRange(scripts.Number("gmMoved(places, gmPlaces(again), function (p) { return p.indexOf('2/') === 0; }).most"), 0, 1e-6);
        Assert.Equal(0, scripts.Number("gmOverlaps(forward) + gmOverlaps(again) + gmOverlaps(empty)"));
        Assert.Equal(1, scripts.Number("empty.repositories[1].bubbles.length"));
    }

    [Fact]
    public void An_empty_repository_that_gets_its_first_commits_keeps_its_place()
    {
        var scripts = new ActivityScripts().Run(Covered + """
            var all = gmWorkspace(5, 4, 9), none = all.map(function (r, i) { return Object.assign({}, r, i === 3 ? { commits: [], state: 'Missing', coverage: null } : { commits: r.commits.slice(0, 1) }); });
            var layout = L.create(gmModel(gmData('none', none)), null), before = gmPlaces(layout), first = L.update(layout, gmCut(all, 1)), more = L.update(first, gmCut(all, 4));
            var again = L.create(more.model, gmCopy(L.snapshot(more)));
            """);

        Assert.InRange(scripts.Number("gmMoved(before, gmPlaces(first)).inside"), 0, 1e-6);
        Assert.InRange(scripts.Number("Math.max(gmMoved(gmPlaces(first), gmPlaces(more), function (p) { return !p.endsWith('.cs'); }).inside, gmMoved(gmPlaces(more), gmPlaces(again)).most)"), 0, 1e-6);
        Assert.Equal(0, scripts.Number("gmOverlaps(first) + gmOverlaps(more) + covered(more).length"));
        Assert.True(scripts.Is("more.repositories[3].bubbles.length > 3"));
    }

    [Fact]
    public void An_opened_folder_does_not_make_the_next_update_repeat_everything()
    {
        // Repeating the later commits of this repository takes many times as many statements.
        var scripts = new ActivityScripts(maxStatements: 400_000).Run("var all = gmWorkspace(1, 40, 9), work = L.begin(gmCut(all, 39), { version: 1, repositories: [{ id: 1, x: 0, y: 0, commits: 1, sha: 'sha-0-0' }], pins: [] });");
        while (!scripts.Is("L.advance(work, (function () { var n = 0; return function () { return ++n >= 10; }; })())"))
        {
        }

        scripts.Run("var next = gmCut(all, 40);").Run("""
            var layout = work.layout, plain = gmPlaces(layout);
            L.addNodes(layout, M.addTreePage(layout.model, { schemaVersion: 1, repositoryId: 1, sha: 'x', folder: 'src', nextOffset: null, entries: [{ name: 'quiet.txt', kind: 'File' }, { name: 'Part9', kind: 'Folder' }] }));
            """).Run("var after = L.update(layout, next);");

        Assert.InRange(scripts.Number("gmMoved(plain, gmPlaces(after)).most"), 0, 1e-6);
        Assert.Equal(1, scripts.Number("L.snapshot(after).repositories[0].commits"));
    }

    [Fact]
    public void There_are_at_most_two_thousand_pins_and_the_one_moved_longest_ago_goes()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'data', commits: [{ sha: '1', at: 1, files: Array.from({ length: 2010 }, function (_, i) { return 'A data/f' + i + '.txt'; }) }] }, { id: 2, name: 'web', commits: [{ sha: '2', at: 2, files: ['A src/a/x', 'A src/b/y', 'A z'] }] }]));
            var stored = L.snapshot(L.create(model, null)), start = L.create(model, null);
            stored.pins = Array.from({ length: 2000 }, function (_, i) { return { repositoryId: 1, path: 'data/f' + i + '.txt', x: i, y: 500, since: 1 }; });
            var layout = L.create(model, stored), gone = [], first = M.nodeAt(model, 1, 'data/f0.txt'), second = M.nodeAt(model, 1, 'data/f1.txt');
            gone.push(L.move(layout, first, 1000, 1000)); // it is there already, and now it is the newest one
            gone.push(L.move(layout, M.nodeAt(model, 2, 'src/a'), 3000, 50));
            var a = L.placeOf(layout, M.nodeAt(model, 2, 'src/a')), home = L.placeOf(start, second), back = L.placeOf(layout, second);
            """);

        Assert.Equal(2000, scripts.Number("layout.pins.size"));
        Assert.Equal("[null,{\"repositoryId\":1,\"path\":\"data/f1.txt\"}]", scripts.Text("JSON.stringify(gone)"));
        Assert.Equal([3000, 50], scripts.Get<double[]>("[a.x, a.y].map(Math.round)"));
        Assert.Equal([true, false], scripts.Get<bool[]>("[L.isPinned(layout, first), L.isPinned(layout, second)]"));
        Assert.InRange(scripts.Number("Math.hypot(back.x - layout.repositories[0].x - home.x + start.repositories[0].x, back.y - layout.repositories[0].y - home.y + start.repositories[0].y)"), 0, 1e-6);
        // Of too many stored ones the newest are taken: they are at the end.
        Assert.Equal("data/f9.txt", scripts.Text("(function () { var s = gmCopy(stored); for (var i = 0; i < 9; i++) s.pins.push({ repositoryId: 1, path: 'data/f' + (2000 + i) + '.txt', x: 1, y: 1, since: 1 }); return L.snapshot(L.create(model, s)).pins[0].path; })()"));
    }

    [Fact]
    public void One_unpin_is_enough_for_a_folder_that_lost_its_bubble()
    {
        var scripts = new ActivityScripts().Run("""
            function made(g, files) { return gmModel(gmData(g, [{ id: 1, name: 'api', commits: [{ sha: g, at: 1, files: files }] }])); }
            var layout = L.create(made('1', ['A src/a.txt', 'A src/lib/b.txt', 'A src/lib/c.txt', 'A z']), null);
            L.move(layout, M.nodeAt(layout.model, 1, 'src'), 400, 0);
            var next = L.create(made('2', ['A src/lib/b.txt', 'A src/lib/c.txt', 'A z']), gmCopy(L.snapshot(layout))), src = M.nodeAt(next.model, 1, 'src'), lib = M.nodeAt(next.model, 1, 'src/lib');
            var other = L.create(next.model, gmCopy(L.snapshot(next))), home = gmPlaces(next);
            L.move(next, src, 700, 0); L.unpin(next, src);
            var one = [L.isPinned(next, src), L.isPinned(next, lib), next.pins.size, gmMoved(home, gmPlaces(next)).most < 1e-6];
            L.move(other, lib, 700, 0); L.unpin(other, lib);
            var two = [L.isPinned(other, src), L.isPinned(other, lib), other.pins.size, gmMoved(home, gmPlaces(other)).most < 1e-6];
            """);

        Assert.Equal("[false,false,0,true] [false,false,0,true]", scripts.Text("JSON.stringify(one) + ' ' + JSON.stringify(two)"));
    }

    [Fact]
    public void A_second_bubble_of_the_repository_itself_has_the_room_it_needs()
    {
        var scripts = new ActivityScripts().Run(Covered + """
            // A lot of folders around the repository, so that its own bubble cannot grow, and then files in the repository itself.
            var files = []; for (var i = 0; i < 30; i++) files.push('A p' + i + '/a', 'A p' + i + '/b');
            function made(count) { var commits = [{ sha: '0', at: 0, files: files.concat(['A x']) }]; for (var c = 1; c <= count; c++) commits.push({ sha: '' + c, at: c, files: [1, 2, 3, 4, 5].map(function (f) { return 'A root-' + c + '-' + f; }) }); return gmModel(gmData('g' + count, [{ id: 1, name: 'api', commits: commits }])); }
            var layout = L.create(made(0), null), least = Infinity, placed = 0;
            for (var c = 1; c <= 14; c++) {
                var count = layout.bubbles.length;
                layout = L.update(layout, made(c));
                layout.bubbles.slice(count).forEach(function (a) { placed++; layout.bubbles.forEach(function (b) { if (a !== b) least = Math.min(least, Math.hypot(a.rx - b.rx, a.ry - b.ry) - a.r - b.r); }); });
            }
            """);

        Assert.True(scripts.Number("placed") >= 3);
        Assert.InRange(scripts.Number("least"), 12 - 1e-6, 1000);
    }

    [Fact]
    public void No_step_of_an_update_is_long()
    {
        // The limit is for one call, so for one step. All nodes at once, or the whole way that the repositories push each other, take more.
        var scripts = new ActivityScripts(maxStatements: 200_000).Run("""
            var data = Array.from({ length: 100 }, function (_, r) { return { id: r + 1, name: 'repo-' + r, commits: [1, 2].map(function (c) { return { sha: r + '-' + c, at: c, files: Array.from({ length: c === 1 ? 2 : 14 }, function (_, i) { return 'A src/P' + c + i % 5 + '/f' + i; }) }; }) }; }), whole = [];
            function begin(g, count) { whole.push(gmData(g, data.map(function (r) { return Object.assign({}, r, { commits: r.commits.slice(0, count) }); }))); }
            begin('a', 1);
            """).Run("begin('b', 2)").Run("var a = gmModel(whole[0]);").Run("var b = gmModel(whole[1]), work = L.begin(a, null);");
        var steps = 0;
        void Finish()
        {
            for (steps = 0; !scripts.Is("L.advance(work, function () { return true; })"); steps++)
            {
                Assert.InRange(scripts.Number("work.share"), 0, 1);
            }
        }

        Finish();
        scripts.Run("var first = work.layout; work = L.begin(b, null, first);");
        Finish();

        Assert.True(steps > 100);
        Assert.Equal(0, scripts.Number("work.layout.lastSettle.overlaps.length"));
    }

    [Fact]
    public void The_nodes_of_a_large_repository_are_found_again_in_steps()
    {
        var scripts = new ActivityScripts().Run("""
            function made(g, first) { return gmModel(gmData(g, [{ id: 1, name: 'data', commits: [{ sha: g, at: 1, files: [first].concat(Array.from({ length: 9000 }, function (_, i) { return 'A data/f' + i; })) }] }])); }
            // Another first row: no node can be found by its number.
            var layout = L.create(made('1', 'A aa/x'), null), work = L.begin(made('2', 'A b'), null, layout), steps = 0;
            while (!L.advance(work, function () { return true; })) { if (work.share === 0 && work.steps) steps++; }
            """);

        // Ten thousand nodes of the old data and of the new, 2000 in a step.
        Assert.True(scripts.Number("steps") >= 10, scripts.Text("String(steps)"));
        Assert.True(scripts.Is("(function () { var a = L.placeOf(work.layout, M.nodeAt(work.layout.model, 1, 'data/f77')), b = L.placeOf(layout, M.nodeAt(layout.model, 1, 'data/f77')); return Math.hypot(a.x - work.layout.repositories[0].x - b.x + layout.repositories[0].x, a.y - work.layout.repositories[0].y - b.y + layout.repositories[0].y) < 1e-6; })()"));
    }

    [Fact]
    public void A_folder_that_had_a_bubble_only_for_opened_entries_leaves_nothing_behind()
    {
        var scripts = new ActivityScripts().Run("""
            function made(g) { return gmModel(gmData(g, [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A src/lib/b.txt', 'A src/lib/c.txt', 'A z'] }] }])); }
            var layout = L.create(made('g'), null), count = layout.bubbles.length;
            L.addNodes(layout, M.addTreePage(layout.model, { schemaVersion: 1, repositoryId: 1, sha: 'x', folder: 'src', nextOffset: null, entries: [{ name: 'quiet', kind: 'File' }] }));
            var opened = layout.bubbles.length - count;
            L.move(layout, M.nodeAt(layout.model, 1, 'src'), 400, 90);
            var after = L.update(layout, made('h')), again = L.create(made('h'), gmCopy(L.snapshot(layout)));
            """);

        Assert.Equal(1, scripts.Number("opened"));
        Assert.InRange(scripts.Number("gmMoved(gmPlaces(after), gmPlaces(again)).most"), 0, 1e-6);
    }

    [Fact]
    public void Folders_that_share_a_bubble_share_their_pins()
    {
        var scripts = new ActivityScripts().Run("""
            // Both had a bubble when they were pinned; now 'src' only leads to 'src/lib'.
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A src/lib/b.txt', 'A src/lib/c.txt', 'A z'] }] }]));
            function made() { return L.create(model, { version: 1, repositories: [{ id: 1, x: 0, y: 0, commits: 1, sha: 'a' }], pins: [{ repositoryId: 1, path: 'src', x: 300, y: 0, since: 1 }, { repositoryId: 1, path: 'src/lib', x: 0, y: 300, since: 1 }] }); }
            var results = ['src', 'src/lib'].map(function (path) {
                var layout = made(), other = made(), node = M.nodeAt(model, 1, path);
                L.unpin(layout, node); L.move(other, node, 500, 500);
                return [layout.pins.size, L.isPinned(layout, node), other.pins.size, Math.round(L.placeOf(other, node).x)];
            });
            """);

        Assert.Equal("[[0,false,1,500],[0,false,1,500]]", scripts.Text("JSON.stringify(results)"));
    }

    [Fact]
    public void Pins_of_other_repositories_cost_nothing_for_a_commit()
    {
        // 1500 pins looked at for each of 600 commits would be 900,000 of them.
        var scripts = new ActivityScripts(maxStatements: 1_800_000).Run("""
            var model = null, data = gmData('g', [{ id: 1, name: 'data', commits: [{ sha: '1', at: 1, files: ['A a'] }] }, { id: 2, name: 'web', commits: Array.from({ length: 600 }, function (_, c) { return { sha: 's' + c, at: c, files: ['A src/x' + c] }; }) }]);
            """).Run("model = gmModel(data);").Run("""
            var layout = L.create(model, { version: 1, repositories: [{ id: 1, x: 0, y: 0, commits: 1, sha: '1' }, { id: 2, x: 900, y: 0, commits: 1, sha: 's0' }],
                pins: Array.from({ length: 1500 }, function (_, i) { return { repositoryId: 1, path: 'gone/' + i, x: 5, y: 5, since: 1 }; }) });
            """);

        Assert.Equal(1, scripts.Number("L.snapshot(layout).repositories[1].commits"));
        Assert.Equal(1500, scripts.Number("layout.pins.size"));
    }

    // `stored` is a session that added commits to a basis of 4, with pins of all ages. `late(ids)` has these repositories without their history.
    private const string Stored = Covered + """
        var all = gmWorkspace(5, 9, 9), session = L.create(gmCut(all, 4), null);
        for (var c = 5; c <= 7; c++) {
            [1, 2, 3].forEach(function (id) { var a = L.placeOf(session, M.nodeAt(session.model, id, 'src/Part' + c % 3)); L.move(session, M.nodeAt(session.model, id, 'src/Part' + c % 2), a.x + 25, a.y); });
            session = L.update(session, gmCut(all, c));
        }
        L.move(session, 4, 3000, 500);
        L.makeRoom(session, 4);
        var stored = gmCopy(L.snapshot(session));
        function late(ids, commits) {
            return gmModel(gmData('late' + ids + commits, all.map(function (r) { return Object.assign({}, r, ids.indexOf(r.id) >= 0 ? { commits: [], state: 'Missing', coverage: null } : { commits: r.commits.slice(0, commits) }); })));
        }
        function entry(snapshot, id) { return JSON.stringify([snapshot.repositories.filter(function (r) { return r.id === id; }), snapshot.pins.filter(function (p) { return p.repositoryId === id; })]); }
        // The same everywhere. When areas grew since the visit (`grew`) they push each other, and those that are there first have done that already when
        // another one arrives: then it is the same in every repository, and the areas are a short way from where they would be.
        function same(a, b, grew) {
            if (grew) { var d = gmMoved(gmPlaces(a), gmPlaces(b)); return d.inside < 1e-6 && d.most < 20 && gmOverlaps(a) === 0; }
            return text(a) === text(b) && JSON.stringify(L.snapshot(a)) === JSON.stringify(L.snapshot(b));
        }
        """;

    [Fact]
    public void A_repository_whose_history_arrives_later_is_arranged_as_at_the_last_visit()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            var different = [];
            [7, 9].forEach(function (commits) {
                var together = L.create(gmCut(all, commits), stored);
                [1, 2, 3, 5].forEach(function (id) {
                    var first = L.create(late([id], commits), stored), after = L.update(first, gmCut(all, commits));
                    if (entry(L.snapshot(first), id) !== entry(stored, id)) different.push(id + ' is not kept');
                    if (!same(after, together, commits > 7)) different.push(id + ' is another');
                    if (!same(sliced(L.begin(gmCut(all, commits), null, first)), after)) different.push(id + ' is another in slices');
                });
            });
            """);

        Assert.True(scripts.Is("stored.repositories[0].commits === 4 && stored.repositories[0].earlier.length > 0 && stored.pins.length > 5"));
        Assert.Empty(scripts.Get<string[]>("different"));
    }

    [Fact]
    public void Repositories_whose_histories_arrive_one_after_the_other_are_arranged_as_at_the_last_visit()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            var different = [];
            [7, 9].forEach(function (commits) {
                var missing = [1, 2, 3, 4, 5], layout = L.create(late(missing, commits), stored);
                [3, 1, 5, 4, 2].forEach(function (id) {
                    missing = missing.filter(function (m) { return m !== id; });
                    layout = L.update(layout, late(missing, commits));
                    missing.forEach(function (m) { if (entry(L.snapshot(layout), m) !== entry(stored, m)) different.push(m + ' after ' + id); });
                });
                if (!same(layout, L.create(gmCut(all, commits), stored), commits > 7)) different.push('all with ' + commits);
            });
            """);

        Assert.Empty(scripts.Get<string[]>("different"));
    }

    [Fact]
    public void What_is_stored_of_a_repository_that_never_arrives_stays_as_it_is()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            // Not even the push of a neighbour that needs its place changes it, nor another visit.
            var layout = L.create(late([2], 7), stored), at = layout.repositories[1];
            layout = L.update(layout, late([2], 8));
            L.move(layout, 0, at.x, at.y); L.makeRoom(layout, 0);
            layout = L.update(layout, late([2], 9));
            var kept = L.snapshot(layout), again = L.create(late([2], 9), gmCopy(kept));
            var arrived = L.update(again, gmCut(all, 9)), whole = L.create(gmCut(all, 9), gmCopy(kept));
            """);

        Assert.Equal(scripts.Text("entry(stored, 2)"), scripts.Text("entry(kept, 2)"));
        Assert.Equal(scripts.Text("entry(stored, 2)"), scripts.Text("entry(L.snapshot(again), 2)"));
        Assert.True(scripts.Is("layout.repositories[1].x !== at.x || layout.repositories[1].y !== at.y"));
        Assert.InRange(scripts.Number("gmMoved(gmPlaces(arrived), gmPlaces(whole)).inside"), 0, 1e-6);
        Assert.Equal(0, scripts.Number("gmOverlaps(arrived)"));
    }

    [Fact]
    public void A_repository_that_was_pushed_aside_before_its_history_arrived_goes_to_its_stored_place()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            var layout = L.create(late([2], 7), stored), at = Object.assign({}, layout.repositories[1]);
            L.move(layout, 0, at.x, at.y); L.makeRoom(layout, 0);
            var pushed = Object.assign({}, layout.repositories[1]);
            L.move(layout, 0, -9000, 0); L.makeRoom(layout, 0);
            var after = L.update(layout, gmCut(all, 7)).repositories[1];
            """);

        Assert.True(scripts.Is("Math.hypot(pushed.x - at.x, pushed.y - at.y) > 20"));
        Assert.Equal(scripts.Text("JSON.stringify([stored.repositories[1].x, stored.repositories[1].y])"), scripts.Text("JSON.stringify([after.x, after.y])"));
    }

    [Fact]
    public void A_repository_that_arrives_with_a_rewritten_history_is_arranged_anew_at_its_place()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            all[1] = Object.assign({}, all[1], { commits: [{ sha: 'squash', at: 9000, files: all[1].commits[0].files.concat(all[1].commits[5].files) }] });
            var layout = L.update(L.create(late([2], 9), stored), gmCut(all, 9)), together = L.create(gmCut(all, 9), stored);
            """);

        Assert.True(scripts.Is("same(layout, together) && layout.repositories[1].commits === 1 && L.snapshot(layout).repositories[1].sha === 'squash'"));
    }

    [Fact]
    public void A_repository_that_is_moved_before_its_history_arrives_stays_there()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            function moved(layout) { L.move(layout, 1, -4000, 700); L.makeRoom(layout, 1); return layout; }
            var layout = moved(L.create(late([2], 7), stored)), kept = L.snapshot(layout), after = L.update(layout, gmCut(all, 7)), together = moved(L.create(gmCut(all, 7), stored));
            """);

        Assert.Equal(scripts.Text("JSON.stringify(stored.repositories[1])"), scripts.Text("JSON.stringify(kept.repositories[1])"));
        Assert.True(scripts.Is("same(after, together)"));
        Assert.Equal([-4000, 700], scripts.Get<double[]>("[after.repositories[1].x, after.repositories[1].y]"));
    }

    [Fact]
    public void A_repository_that_was_never_stored_gets_a_basis_when_its_history_arrives()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            var first = L.create(late([2], 9), null), layout = L.update(first, gmCut(all, 9)), together = L.create(gmCut(all, 9), null);
            // The visit ended before it arrived.
            var next = L.create(gmCut(all, 9), gmCopy(L.snapshot(first)));
            """);

        Assert.Equal([9, 9], scripts.Get<double[]>("[layout.repositories[1].commits, next.repositories[1].commits]"));
        Assert.InRange(scripts.Number("Math.max(gmMoved(gmPlaces(layout), gmPlaces(together)).inside, gmMoved(gmPlaces(next), gmPlaces(together)).inside)"), 0, 1e-6);
    }

    [Fact]
    public void A_pin_of_a_repository_that_is_not_there_yet_keeps_its_age_when_the_limit_takes_it_away()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            // The pins of repository 2 are the oldest, and there are as many as there can be.
            var many = gmCopy(stored), mine = many.pins.filter(function (p) { return p.repositoryId === 2; });
            many.pins = mine.concat(Array.from({ length: 2000 - mine.length }, function (_, i) { return { repositoryId: 1, path: 'gone/' + i, x: 1, y: 1, since: 1 }; }));
            var layout = L.create(late([2], 9), many), whole = L.create(gmCut(all, 9), many), gone = [L.move(layout, 4, 5000, 0), L.move(whole, 4, 5000, 0)];
            var after = L.update(layout, gmCut(all, 9)), again = L.create(gmCut(all, 9), gmCopy(L.snapshot(layout)));
            """);

        Assert.True(scripts.Is("gone[0].repositoryId === 2 && JSON.stringify(gone[0]) === JSON.stringify(gone[1])"));
        Assert.InRange(scripts.Number("Math.max(gmMoved(gmPlaces(after), gmPlaces(whole)).inside, gmMoved(gmPlaces(again), gmPlaces(whole)).inside)"), 0, 1e-6);
    }

    [Fact]
    public void A_repository_that_is_let_go_before_its_history_arrives_stays_where_it_is()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            var layout = L.create(late([2], 7), stored);
            L.move(layout, 1, -4000, 700); L.makeRoom(layout, 1);
            L.unpin(layout, 1);
            var kept = L.snapshot(layout), after = L.update(layout, gmCut(all, 7)), again = L.create(gmCut(all, 7), gmCopy(kept));
            // The rest of what is stored is as it was.
            var row = Object.assign({}, kept.repositories[1], { x: stored.repositories[1].x, y: stored.repositories[1].y });
            """);

        Assert.Equal("[[-4000,700],[-4000,700],[-4000,700]]", scripts.Text("JSON.stringify([kept.repositories[1], after.repositories[1], again.repositories[1]].map(function (a) { return [a.x, a.y]; }))"));
        Assert.Equal(scripts.Text("JSON.stringify(stored.repositories[1])"), scripts.Text("JSON.stringify(row)"));
        Assert.True(scripts.Is("same(after, again) && !L.isPinned(after, 1)"));
    }

    [Fact]
    public void Letting_a_repository_go_that_covers_another_one_locates_both()
    {
        var scripts = new ActivityScripts().Run(Covered + """
            var layout = L.create(gmCut(gmWorkspace(4, 6, 9), 6), null), other = layout.repositories[2];
            L.move(layout, 0, other.x + 40, other.y); L.unpin(layout, 0);
            // Every bubble is where its repository is now.
            var wrong = layout.bubbles.filter(function (b) { var a = layout.repositories[b.repository]; return Math.hypot(b.x - a.x - b.rx, b.y - a.y - b.ry) > 1e-6; }).length;
            """);

        Assert.Equal([0, 0], scripts.Get<int[]>("[wrong, gmOverlaps(layout)]"));
    }

    [Fact]
    public void A_repository_that_lost_all_commits_in_a_session_is_arranged_anew_when_they_come_back()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            var layout = L.create(gmCut(all, 7), stored), none = L.update(layout, late([2], 7)), kept = L.snapshot(none), back = L.update(none, gmCut(all, 7));
            var anew = L.create(gmCut(all, 7), gmCopy(kept));
            """);

        Assert.True(scripts.Is("layout.repositories[1].commits === 4 && kept.repositories[1].commits === null && kept.repositories[1].sha === null && !kept.repositories[1].earlier"));
        Assert.Equal([7, 7], scripts.Get<double[]>("[back.repositories[1].commits, anew.repositories[1].commits]"));
        Assert.True(scripts.Is("same(back, anew)"));
        Assert.Equal(scripts.Text("JSON.stringify([none.repositories[1].x, none.repositories[1].y])"), scripts.Text("JSON.stringify([kept.repositories[1].x, kept.repositories[1].y])"));
    }

    [Fact]
    public void Only_what_belongs_to_a_snapshot_is_taken_from_a_stored_one()
    {
        var scripts = new ActivityScripts().Run(Stored + """
            var clean = JSON.stringify(L.snapshot(L.create(late([2], 7), stored))), dirty = gmCopy(stored);
            dirty.repositories.forEach(function (r) { r.more = 'x'; (r.earlier || []).forEach(function (p) { p.more = { a: 1 }; }); });
            dirty.pins.forEach(function (p) { p.more = 1; });
            var taken = JSON.stringify(L.snapshot(L.create(late([2], 7), dirty)));
            var none = L.snapshot(L.create(late([2], 7), { version: 1, repositories: [{ id: 2, x: 1, y: 2, commits: 0, sha: 'left over' }], pins: [] })).repositories[1];
            """);

        Assert.True(scripts.Is("stored.repositories[1].earlier.length > 0"));
        Assert.Equal(scripts.Text("clean"), scripts.Text("taken"));
        Assert.Equal("{\"id\":2,\"x\":1,\"y\":2,\"commits\":0,\"sha\":null}", scripts.Text("JSON.stringify(none)"));
    }

    [Fact]
    public void A_large_repository_is_taken_over_in_steps_and_its_paths_can_be_looked_up_at_once()
    {
        var scripts = new ActivityScripts().Run("""
            function made(g) { return gmModel(gmData(g, [{ id: 1, name: 'data', commits: [{ sha: 'a', at: 1, files: Array.from({ length: 1200 }, function (_, i) { return 'A f' + i + '/x'; }) }] }])); }
            var layout = L.create(made('1'), null), next = made('2'), work = L.begin(next, null, layout), steps = 0;
            while (!L.advance(work, function () { return true; })) steps++;
            """);

        // 1200 bubbles are copied, 200 in a step, and there are the 2400 nodes to look at, 2000 in a step.
        Assert.True(scripts.Number("steps") >= 13, scripts.Text("String(steps)"));
        Assert.True(scripts.Is("layout.model.byPath !== null && next.byPath !== null"));
        Assert.Equal(1201, scripts.Number("work.layout.bubbles.length"));
    }
}
