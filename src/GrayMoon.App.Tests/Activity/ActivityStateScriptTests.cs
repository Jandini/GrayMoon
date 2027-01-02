using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Activity;

/// <summary><c>activity-state.js</c>: what is remembered between visits, and what becomes of it when it is damaged or the history changed.</summary>
[Trait("Category", "Slow")]
public sealed class ActivityStateScriptTests
{
    internal static ActivityScripts Scripts() => PlaybackScripts.Create()
        .Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-state.js")))
        .Run(Helpers);

    private const string Helpers = """
        var T = window.grayMoonActivity.state, KEY = T.PREFIX + '1.1';

        // A storage as in the browser; room: the most characters of all values together.
        function gmStorage(room) {
            var values = new Map(), storage = {
                writes: 0, values: values,
                getItem: function (k) { return values.has(k) ? values.get(k) : null; },
                setItem: function (k, v) {
                    var sum = v.length; values.forEach(function (old, name) { if (name !== k) sum += old.length; });
                    if (room !== undefined && sum > room) { var e = new Error('full'); e.name = 'QuotaExceededError'; throw e; }
                    storage.writes++; values.set(k, String(v));
                },
                removeItem: function (k) { values.delete(k); },
                key: function (i) { return Array.from(values.keys())[i]; }
            };
            Object.defineProperty(storage, 'length', { get: function () { return values.size; } });
            return storage;
        }
        function gmCommits(shas, at) { return shas.map(function (sha, i) { return { sha: sha, at: at ? at[i] : 100 * (i + 1), files: [(i ? 'M' : 'A') + ' src/' + sha[0] + '.cs', 'A lib/' + sha + '.cs'] }; }); }
        function gmTwo(api, web) { return [{ id: 1, name: 'api', commits: gmCommits(api) }, { id: 2, name: 'web', commits: gmCommits(web) }]; }
        function gmOf(repositories) { return gmModel(gmData('g', repositories)); }
        // The state of a person who saw everything of the model, live at the end with the map in view, or at `position`, Paused.
        function gmSeen(state, model, position) {
            var p = P.create({}); P.open(p, model, position === undefined ? {} : { position: position });
            return T.capture(state, { model: model, playback: p, visible: true });
        }
        // Everything set to something that is not the default.
        function gmFull() {
            return { cursor: { repositoryId: 2, sha: 'b1', time: 200 }, followLive: false, isNow: false, isPlaying: true, followCamera: false, speed: 4, camera: { cx: 1.5, cy: -2, k: 0.75 },
                layout: { version: 1, repositories: [{ id: 1, x: 1 / 3, y: -7, commits: 2, sha: 'a1', earlier: [{ path: 'src', x: 1 / 7, y: 2, since: 1, until: 2 }] }, { id: 2, x: 5, y: 6, commits: 0, sha: null },
                    { id: 3, x: 7, y: 8, commits: null, sha: null }],
                    pins: [{ repositoryId: 1, path: '', x: 1 / 3, y: -7, since: 2 }, { repositoryId: 1, path: '__proto__/constructor', x: 3, y: 4, since: 0 }] },
                selected: { repositoryId: 1, path: 'src/a.cs' }, isHolding: true,
                lastSeen: [{ repositoryId: 1, sha: 'a1', time: 200 }, { repositoryId: 2, sha: '', time: null }], showAllEdges: true,
                listsCommits: true, showsCommit: true, looked: [], outlineOpen: [{ repositoryId: 2, path: 'lib' }, { repositoryId: 1, path: '' }], outlineShut: [{ repositoryId: 1, path: 'docs' }] };
        }
        function gmReopen(storage) { return T.open(storage, 1, 1); }
        // gmFull as version 1 stored it, without isNow and isHolding.
        function gmFirstVersion(followLive) {
            return '{"schema":1,"intent":"ExplicitActivity","cursor":[2,"b1",200],"followLive":' + followLive + ',"isPlaying":true,"followCamera":false,"speed":4,"camera":[1.5,-2,0.75],"layoutVersion":1,' +
                '"places":[[1,' + 1 / 3 + ',-7,2,"a1",[["src",' + 1 / 7 + ',2,1,2]]],[2,5,6,0,null],[3,7,8,null,null]],"pins":[[1,"",' + 1 / 3 + ',-7,2],[1,"__proto__/constructor",3,4,0]],' +
                '"selected":[1,"src/a.cs"],"lastSeen":[[1,"a1",200],[2,"",null]],"inspectorOpen":false,"showAllEdges":true,"showsOutline":true,"listsCommits":true,"showsCommit":true,' +
                '"outlineOpen":[[2,"lib"],[1,""]],"outlineShut":[[1,"docs"]],"savedAt":1}';
        }
        // Without whose state it is, and of `begin` only what it says about the start.
        function gmJson(v) { return JSON.stringify(v, function (key, value) { return key === 'owner' || key === 'state' ? undefined : value; }); }
        """;

    [Fact]
    public void Everything_comes_back_as_it_was_and_each_context_has_its_own()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), store = T.open(storage, 1, 1), result = T.save(store, gmFull(), 1000), again = gmReopen(storage), other = T.open(storage, 1, 3), elsewhere = T.open(storage, 11, 1);
            """);

        Assert.True(scripts.Is("result.saved && store.problem === null && again.problem === null && again.damaged.length === 0"));
        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("gmJson(again.state)"));
        Assert.Equal(scripts.Text("gmJson(T.empty())"), scripts.Text("gmJson(other.state)"));
        Assert.Equal(scripts.Text("gmJson(T.empty())"), scripts.Text("gmJson(elsewhere.state)"));
        Assert.Equal(["graymoon.activity.v1.1.1", "graymoon.activity.v1.index"], scripts.Get<string[]>("Array.from(storage.values.keys()).sort()"));
        Assert.Equal(1000, scripts.Number("JSON.parse(storage.getItem(KEY)).savedAt"));
    }

    [Fact]
    public void The_same_map_comes_back_with_what_a_person_moved()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), data = gmWorkspace(12, 6, 5), model = gmOf(data), layout = L.create(model, null);
            L.move(layout, 3, 900, -400); L.makeRoom(layout, 3);
            L.move(layout, M.nodeAt(model, 2, 'src'), 50, 60);
            var before = gmPlaces(layout);
            T.save(gmReopen(storage), T.capture(T.empty(), { model: model, layout: layout }), 1);
            var moved = gmMoved(before, gmPlaces(L.create(model, gmReopen(storage).state.layout)));
            """);

        Assert.Equal(0, scripts.Number("moved.most"));
        Assert.True(scripts.Number("moved.count") > 100);
    }

    /// <summary>
    /// The real layout, reloaded after every kind of thing that happens to it. Later folders made way for where a pin was then, so the reload is right
    /// only when the age of the pins and the earlier pins come back too.
    /// </summary>
    [Fact]
    public void The_same_map_comes_back_after_pins_were_moved_between_commits_and_a_history_was_rewritten()
    {
        var scripts = Scripts().Run("""
            function grow(commits) {
                return gmOf([1, 2, 3].map(function (r) {
                    return { id: r, name: 'r' + r, commits: Array.from({ length: commits }, function (_, c) {
                        return { sha: 's' + r + '-' + c, at: 100 * c + r, files: Array.from({ length: 6 }, function (_, f) { return 'A area' + c + '/file' + f + '.cs'; }) };
                    }) };
                }));
            }
            function reload(state) { var storage = gmStorage(); T.save(gmReopen(storage), state, 1); var found = gmReopen(storage); if (found.damaged.length) throw new Error(found.damaged.join()); return found.state; }
            function atNewFolder(layout, model, c) { return L.placeOf(layout, M.nodeAt(model, 1, 'area' + c)); }

            var m4 = grow(4), m7 = grow(7), m10 = grow(10), layout = L.create(m4, null), pinned = M.nodeAt(m4, 1, 'area1');
            var free7 = L.update(layout, m7), p7 = atNewFolder(free7, m7, 5), free10 = L.update(free7, m10), p10 = atNewFolder(free10, m10, 9);
            L.move(layout, pinned, p7.x, p7.y);                                   // where a later folder would have gone
            layout = L.update(layout, m7);
            L.move(layout, M.nodeAt(m7, 1, 'area1'), p10.x, p10.y);               // moved on, and again into the way
            layout = L.update(layout, m10);
            L.move(layout, 1, 2000, 300); L.makeRoom(layout, 1);
            var snapshot = L.snapshot(layout), state = T.capture(T.empty(), { model: m10, layout: layout }), stored = reload(state);
            var moved = gmMoved(gmPlaces(layout), gmPlaces(L.create(m10, stored.layout)));
            function without(change) { var s = JSON.parse(gmJson(snapshot)); change(s); return gmMoved(gmPlaces(layout), gmPlaces(L.create(m10, s))).most; }
            var noSince = without(function (s) { s.pins.forEach(function (p) { delete p.since; }); }), noEarlier = without(function (s) { s.repositories.forEach(function (r) { delete r.earlier; }); });

            // The basis of the third repository is rewritten while the page is open.
            var data = gmData('h', [1, 2, 3].map(function (r) { return { id: r, name: 'r' + r, commits: Array.from({ length: 10 }, function (_, c) {
                return { sha: (r === 3 ? 'x' : 's') + r + '-' + c, at: 100 * c + r, files: Array.from({ length: 6 }, function (_, f) { return 'A area' + c + '/file' + f + '.cs'; }) }; }) }; }));
            var rewritten = gmModel(data), after = L.update(layout, rewritten), again = L.create(rewritten, reload(T.capture(stored, { model: rewritten, layout: after })).layout);
            var others = gmMoved(gmPlaces(after), gmPlaces(again), function (path) { return path.startsWith('3/'); });
            """);

        Assert.Equal(scripts.Text("gmJson(snapshot)"), scripts.Text("gmJson(stored.layout)"));
        Assert.True(scripts.Is("snapshot.repositories[0].earlier.length > 0 && snapshot.pins.length === 2"));
        Assert.Equal(0, scripts.Number("moved.most"));
        Assert.True(scripts.Number("moved.count") > 180);
        // The two things matter in this story: without either of them something lands elsewhere.
        Assert.True(scripts.Number("noSince") > 1, scripts.Text("'since ' + noSince"));
        Assert.True(scripts.Number("noEarlier") > 1, scripts.Text("'earlier ' + noEarlier"));
        Assert.True(scripts.Is("after.repositories[2].rewritten && L.snapshot(after).repositories[2].commits === null"));
        Assert.Equal(0, scripts.Number("others.most"));
        Assert.True(scripts.Is("again.repositories[2].x === after.repositories[2].x && again.repositories[2].y === after.repositories[2].y"));
    }

    [Fact]
    public void The_sound_is_off_until_it_is_switched_on_and_is_the_choice_of_the_browser()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), told = [T.hasSound(storage)];
            told.push(T.keepSound(storage, true), T.hasSound(function () { return storage; }));
            for (var c = 1; c <= 31; c++) T.save(T.open(storage, 1, c), gmFull(), c); // the oldest context goes, the choice stays
            told.push(T.hasSound(storage), T.open(storage, 1, 31).problem === null);
            told.push(T.keepSound(storage, false), T.hasSound(storage));
            storage.setItem(T.PREFIX + 'sound', 'true'); told.push(T.hasSound(storage));
            """);

        Assert.Equal([false, true, true, true, true, true, false, false], scripts.Get<bool[]>("told"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("undefined")]
    [InlineData("function () { throw new Error('blocked'); }")]
    [InlineData("{ getItem: function () { throw new Error('blocked'); }, setItem: function () { throw new Error('blocked'); } }")]
    [InlineData("gmStorage(0)")]
    public void Without_a_storage_the_sound_is_off_and_it_says_that_it_does_not_remember(string source)
    {
        var scripts = Scripts().Run($"var source = {source}, kept = T.keepSound(source, true);");

        Assert.False(scripts.Is("kept"));
        Assert.False(scripts.Is("T.hasSound(source)"));
    }

    [Fact]
    public void Theatre_mode_is_on_until_it_was_switched_off_for_the_whole_browser()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), told = [T.hasTheatre(storage)];
            told.push(T.keepTheatre(storage, false), T.hasTheatre(function () { return storage; }));
            for (var c = 1; c <= 31; c++) T.save(T.open(storage, 1, c), gmFull(), c); // the oldest context goes, the choice stays
            told.push(T.hasTheatre(storage), T.open(storage, 1, 31).problem === null);
            told.push(T.keepTheatre(storage, true), T.hasTheatre(storage));
            storage.setItem(T.PREFIX + 'sky', 'false'); told.push(T.hasTheatre(storage)); // only '0' is off
            """);

        Assert.Equal([true, true, false, false, true, true, true, true], scripts.Get<bool[]>("told"));
        Assert.DoesNotContain("sky", scripts.Text("storage.getItem(T.PREFIX + 'index')"), StringComparison.Ordinal);
    }

    // The key is that of the stars, which this mode replaced: who switched those off has the usual look, and nobody loses a choice.
    [Theory]
    [InlineData("'0'", false)]
    [InlineData("'1'", true)]
    [InlineData("null", true)]
    public void The_choice_that_was_stored_for_the_stars_is_the_one_of_theatre_mode(string stored, bool expected)
    {
        var scripts = Scripts().Run($"var storage = gmStorage(), stored = {stored}; if (stored) storage.setItem('graymoon.activity.v1.sky', stored);");

        Assert.Equal(expected, scripts.Is("T.hasTheatre(storage)"));
        Assert.True(scripts.Is("T.keepTheatre(storage, false) && storage.getItem('graymoon.activity.v1.sky') === '0' && T.keepTheatre(storage, true) && storage.getItem('graymoon.activity.v1.sky') === '1'"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("undefined")]
    [InlineData("function () { throw new Error('blocked'); }")]
    [InlineData("{ getItem: function () { throw new Error('blocked'); }, setItem: function () { throw new Error('blocked'); } }")]
    [InlineData("gmStorage(0)")]
    public void Without_a_storage_theatre_mode_is_on_and_it_says_that_it_does_not_remember(string source)
    {
        var scripts = Scripts().Run($"var source = {source}, kept = T.keepTheatre(source, false);");

        Assert.False(scripts.Is("kept"));
        Assert.True(scripts.Is("T.hasTheatre(source)"));
    }

    [Fact]
    public void A_state_that_did_not_change_is_not_written_again()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), store = gmReopen(storage); T.save(store, gmFull(), 1); var writes = storage.writes, second = T.save(store, gmFull(), 2);
            """);

        Assert.Equal(0, scripts.Number("storage.writes - writes"));
        Assert.True(scripts.Is("second.saved"));
    }

    /// <summary>The versions before the page had one view stored which view was chosen and whether the panel was open. Nobody asks for it any more, and nothing else is lost.</summary>
    [Fact]
    public void A_record_with_parts_that_there_are_no_more_is_read_without_a_loss_and_the_next_save_leaves_them_out()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), old = Object.assign(JSON.parse(JSON.stringify(T.encode(gmFull()))), { intent: 'ExplicitWorking', inspectorOpen: false, showsOutline: true }); storage.setItem(KEY, JSON.stringify(old));
            var store = gmReopen(storage), state = store.state;
            """);

        Assert.Equal(0, scripts.Number("store.damaged.length"));
        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("gmJson(state)"));
        // Places, moment and camera, each of them there and not a default.
        Assert.Equal("3 2 b1 0.75", scripts.Text("[state.layout.repositories.length, state.layout.pins.length, state.cursor.sha, state.camera.k].join(' ')"));

        scripts.Run("var saved = T.save(store, T.capture(state, { showAllEdges: false }), 5).saved, raw = JSON.parse(storage.getItem(KEY)), again = gmReopen(storage).state;");
        Assert.True(scripts.Is("saved && !('intent' in raw) && !('inspectorOpen' in raw) && !('showsOutline' in raw) && !again.showAllEdges"));
        Assert.Equal(scripts.Text("gmJson(Object.assign(gmFull(), { showAllEdges: false }))"), scripts.Text("gmJson(again)"));
    }

    /// <summary>Each change damages one part. Only that part is lost.</summary>
    [Theory]
    [InlineData("raw.speed = '__proto__'", "speed")]
    [InlineData("raw.cursor = 7", "cursor")]
    [InlineData("raw.cursor = [2, 'b1', 'yesterday']", "cursor")]
    [InlineData("raw.cursor = [-1, 'b1', 5]", "cursor")]
    [InlineData("raw.followLive = 1", "followLive")]
    [InlineData("raw.isNow = 1", "isNow")]
    [InlineData("delete raw.isNow", "isNow")]
    [InlineData("raw.isHolding = null", "isHolding")]
    [InlineData("delete raw.isHolding", "isHolding")]
    [InlineData("raw.speed = 1e9", "speed")]
    [InlineData("raw.speed = null", "speed")]
    [InlineData("raw.camera = [null, 0, 1]", "camera")]
    [InlineData("raw.camera = [0, 0, 0]", "camera")]
    [InlineData("raw.camera = [1e300, 0, 1]", "camera")]
    [InlineData("raw.selected = { repositoryId: 1 }", "selected")]
    [InlineData("raw.selected = [1, 'x'.repeat(5000)]", "selected")]
    [InlineData("raw.outlineOpen = { length: 1e9 }", "outlineOpen")]
    [InlineData("raw.lastSeen = 'a1'", "lastSeen")]
    [InlineData("raw.showAllEdges = 'yes'", "showAllEdges")]
    [InlineData("raw.listsCommits = 1", "listsCommits")]
    [InlineData("delete raw.listsCommits", "listsCommits")]
    [InlineData("raw.showsCommit = 'yes'", "showsCommit")]
    [InlineData("raw.outlineOpen = 'src'", "outlineOpen")]
    [InlineData("raw.outlineShut = 'src'", "outlineShut")]
    [InlineData("raw.places = [[1, null, 0, 0, null]], raw.pins = []", "places", "layout")]
    [InlineData("raw.layoutVersion = 2", "places,pins", "layout")]
    public void A_damaged_part_falls_back_to_its_default_and_the_rest_stays(string damage, string parts, string? field = null)
    {
        var scripts = Scripts().Run($$"""
            var storage = gmStorage(); T.save(gmReopen(storage), gmFull(), 1);
            var raw = JSON.parse(storage.getItem(KEY)); {{damage}}; storage.setItem(KEY, JSON.stringify(raw));
            var found = gmReopen(storage), expected = gmFull(); expected['{{field ?? parts}}'] = T.empty()['{{field ?? parts}}'];
            """);

        Assert.Equal(parts, scripts.Text("found.damaged.join()"));
        Assert.Equal(scripts.Text("gmJson(expected)"), scripts.Text("gmJson(found.state)"));
        Assert.True(scripts.Is("found.problem === null"));
    }

    /// <summary>What a person chose before the speeds changed (CTL-2). 0.5 is not one of them any more: the map opens at 1x, says nothing about it, and stores 1 with the next change.</summary>
    [Theory]
    [InlineData("0.5", 1)]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("4", 4)]
    [InlineData("8", 8)]
    public void A_stored_speed_opens_with_its_number_and_half_the_speed_with_one(string stored, int speed)
    {
        var scripts = Scripts().Run($$"""
            var storage = gmStorage(); T.save(gmReopen(storage), gmFull(), 1);
            var raw = JSON.parse(storage.getItem(KEY)); raw.speed = {{stored}}; storage.setItem(KEY, JSON.stringify(raw));
            var expected = Object.assign(gmFull(), { speed: {{speed}} }), store = gmReopen(storage), opened = gmJson(store.state), before = store.problem, plays = P.create({ speed: store.state.speed }).speed;
            var result = T.save(store, Object.assign({}, store.state, { showAllEdges: false }), 2), next = gmReopen(storage);
            """);

        Assert.Equal(scripts.Text("gmJson(expected)"), scripts.Text("opened"));
        Assert.Equal(speed, scripts.Number("plays"));
        Assert.True(scripts.Is("before === null && result.saved && store.problem === null && next.problem === null && next.damaged.length === 0"));
        Assert.Equal(speed, scripts.Number("JSON.parse(storage.getItem(KEY)).speed"));
        Assert.Equal(scripts.Text("gmJson(Object.assign(expected, { showAllEdges: false }))"), scripts.Text("gmJson(next.state)"));
    }

    /// <summary>A record from before version 2 loses nothing: layout, pins, camera and choices stay, and nothing counts as damaged. The next save stores version 2.</summary>
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void A_record_of_version_1_opens_whole_and_is_at_now_when_it_was_live(string followLive)
    {
        var scripts = Scripts().Run($$"""
            var storage = gmStorage(); storage.setItem(KEY, gmFirstVersion({{followLive}}));
            var store = gmReopen(storage), opened = gmJson(store.state), damaged = store.damaged.join(), expected = Object.assign(gmFull(), { followLive: {{followLive}}, isNow: {{followLive}}, isHolding: false });
            var saved = T.save(store, store.state, 2).saved, raw = JSON.parse(storage.getItem(KEY)), again = gmReopen(storage);
            """);

        Assert.Equal("", scripts.Text("damaged"));
        Assert.Equal(scripts.Text("gmJson(expected)"), scripts.Text("opened"));
        Assert.True(scripts.Is($"saved && raw.schema === 2 && raw.isNow === {followLive} && raw.isHolding === false"));
        Assert.True(scripts.Is("again.damaged.length === 0 && gmJson(again.state) === gmJson(expected)"));
    }

    [Fact]
    public void A_record_of_version_1_with_a_damaged_live_loses_only_that()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(); storage.setItem(KEY, gmFirstVersion('"yes"')); var found = gmReopen(storage);
            """);

        Assert.Equal("followLive", scripts.Text("found.damaged.join()"));
        Assert.Equal(scripts.Text("gmJson(Object.assign(gmFull(), { followLive: true, isNow: true, isHolding: false }))"), scripts.Text("gmJson(found.state)"));
    }

    [Fact]
    public void Of_a_list_only_the_damaged_entries_are_lost()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(); T.save(gmReopen(storage), gmFull(), 1);
            var raw = JSON.parse(storage.getItem(KEY));
            raw.pins.push([1, 'far', 1e12, 0], [1, 'text', '3', 0], ['1', 'id', 0, 0], [1, 'short', 0], null, [1, '__proto__/constructor', 9, 9, 1], [2, 'undated', 1, 1, 'x']);
            raw.outlineOpen.unshift([1.5, 'src'], [1, null]);
            raw.places.push([4, 0, 0, 5, null], [5, 0, 0, 0, 'a1'], [6, 0, 0, -1, 'a1'], [7, 0, 0, 5, 'a1', [['src', 0, 1e7, 0, 1]]], [8, 0, 0, 5, 'a1', 'x'], [9, 0, 0, 5, 'a1', Array(201).fill(['src', 0, 0, 0, 1])], [10, 2e6, 0, 0, null], [11, 0]);
            raw.lastSeen.push([3, 'x'.repeat(65), 1], [4, 'c1', 1.5]);
            storage.setItem(KEY, JSON.stringify(raw));
            var found = gmReopen(storage);
            """);

        Assert.Equal("outlineOpen,lastSeen,places,pins", scripts.Text("found.damaged.join()"));
        // Of two entries for the same thing the newer one counts.
        Assert.Equal(scripts.Text("gmJson([gmFull().layout.pins[0], { repositoryId: 1, path: '__proto__/constructor', x: 9, y: 9, since: 1 }, { repositoryId: 2, path: 'undated', x: 1, y: 1, since: null }])"), scripts.Text("gmJson(found.state.layout.pins)"));
        Assert.Equal(scripts.Text("gmJson(gmFull().layout.repositories.concat([4, 5, 6, 7, 8, 9].map(function (id) { return { id: id, x: 0, y: 0, commits: null, sha: null }; })))"), scripts.Text("gmJson(found.state.layout.repositories)")); // a place without a usable basis is still a place
        Assert.Equal(scripts.Text("gmJson(gmFull().outlineOpen)"), scripts.Text("gmJson(found.state.outlineOpen)"));
        Assert.Equal(scripts.Text("gmJson(gmFull().lastSeen)"), scripts.Text("gmJson(found.state.lastSeen)"));
    }

    [Theory]
    [InlineData("'{\"schema\":1,'")]
    [InlineData("''")]
    [InlineData("'null'")]
    [InlineData("'[]'")]
    [InlineData("'12'")]
    [InlineData("'\"text\"'")]
    [InlineData("'{\"schema\":3,\"speed\":4}'")]
    [InlineData("'{\"schema\":\"1\",\"speed\":4}'")]
    [InlineData("'{\"__proto__\":{\"schema\":1}}'")]
    [InlineData("'{\"schema\":1,\"intent\":\"' + 'x'.repeat(300000) + '\"}'")]
    public void What_is_not_a_state_of_this_version_is_a_first_visit_and_is_replaced(string text)
    {
        var scripts = Scripts().Run($$"""
            var storage = gmStorage(); storage.setItem(KEY, {{text}});
            var store = gmReopen(storage), saved = T.save(store, gmFull(), 1).saved;
            """);

        Assert.Equal("everything", scripts.Text("store.damaged.join()"));
        Assert.Equal(scripts.Text("gmJson(T.empty())"), scripts.Text("gmJson(store.state)"));
        Assert.True(scripts.Is("saved && gmJson(gmReopen(storage).state) === gmJson(gmFull()) && ({}).schema === undefined"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("undefined")]
    [InlineData("function () { throw new Error('blocked'); }")]
    [InlineData("{ getItem: function () { throw new Error('blocked'); } }")]
    [InlineData("{}")]
    public void Without_a_storage_it_works_and_says_that_it_does_not_remember(string source)
    {
        var scripts = Scripts().Run($"var store = T.open({source}, 1, 1), result = T.save(store, gmFull(), 1);");

        Assert.True(scripts.Is("store.problem === 'unavailable' && result.saved === false && gmJson(store.state) === gmJson(T.empty())"));
    }

    [Fact]
    public void A_full_storage_keeps_what_was_there_and_is_tried_again()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(4000), store = gmReopen(storage); storage.setItem('foreign', 'f'.repeat(3950));
            var first = T.save(store, gmFull(), 1), problem = store.problem, kept = storage.getItem('foreign').length;
            storage.removeItem('foreign');
            var second = T.save(store, gmFull(), 2);
            """);

        Assert.True(scripts.Is("!first.saved && problem === 'full' && kept === 3950 && second.saved && store.problem === null"));
        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("gmJson(gmReopen(storage).state)"));
    }

    /// <summary>The oldest pins go first when there are too many, so the order has to say when a pin was moved, whichever tab did it.</summary>
    [Fact]
    public void A_pin_moved_in_another_tab_is_as_new_as_that()
    {
        var scripts = Scripts().Run("""
            function pin(path, x) { return { repositoryId: 1, path: path, x: x, y: 0, since: 0 }; }
            function withPins(pins) { return Object.assign(T.empty(), { layout: { version: 1, repositories: [], pins: pins } }); }
            function pins() { return gmReopen(storage).state.layout.pins.map(function (p) { return p.path + p.x; }).join(' '); }
            var storage = gmStorage(); T.save(gmReopen(storage), withPins([pin('a', 1), pin('b', 1), pin('c', 1), pin('d', 1)]), 1);
            var one = gmReopen(storage), two = gmReopen(storage);
            T.save(one, withPins([pin('b', 1), pin('c', 1), pin('d', 1), pin('a', 2)]), 2);
            T.save(two, withPins([pin('a', 1), pin('c', 1), pin('d', 1), pin('b', 3)]), 3);
            var both = pins();
            // In one tab alone the order is the one it has, also when nothing else changed.
            storage = gmStorage(); var alone = gmReopen(storage); T.save(alone, withPins([pin('a', 1), pin('b', 1)]), 1); T.save(alone, withPins([pin('b', 1), pin('a', 1)]), 2);
            """);

        Assert.Equal("c1 d1 a2 b3", scripts.Text("both"));
        Assert.Equal("b1 a1", scripts.Text("pins()"));
    }

    /// <summary>The browser has one storage for everything at this address. GrayMoon's own old contexts go before anything is forgotten that is in use.</summary>
    [Fact]
    public void In_a_full_storage_the_oldest_other_contexts_make_room()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(6000); for (var c = 2; c <= 5; c++) T.save(T.open(storage, 1, c), gmFull(), c);
            storage.setItem('foreign', 'f'.repeat(6000 - storage.getItem(T.INDEX).length - 4 * storage.getItem(T.PREFIX + '1.2').length - 100));
            var store = gmReopen(storage), result = T.save(store, gmFull(), 6);
            function has(c) { return storage.getItem(T.PREFIX + '1.' + c) !== null; }
            """);

        Assert.True(scripts.Is("result.saved && store.problem === null && result.dropped.contexts === 1"), scripts.Text("JSON.stringify(result) + store.problem"));
        Assert.Equal([true, false, true, true, true], scripts.Get<bool[]>("[1, 2, 3, 4, 5].map(has)"));
        Assert.Equal("1.1,1.5,1.4,1.3", scripts.Text("JSON.parse(storage.getItem(T.INDEX)).join()"));
        Assert.True(scripts.Is("storage.getItem('foreign') !== null"));
    }

    /// <summary>Also later, when this context is at the front of the list already.</summary>
    [Fact]
    public void A_context_that_made_room_leaves_the_list()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(6000), store = gmReopen(storage); for (var c = 2; c <= 3; c++) T.save(T.open(storage, 1, c), gmFull(), c);
            T.save(store, T.empty(), 4);
            var used = 0; storage.values.forEach(function (value) { used += value.length; }); storage.setItem('foreign', 'f'.repeat(6000 - used - 200));
            var before = storage.getItem(T.INDEX), result = T.save(store, gmFull(), 5);
            """);

        Assert.True(scripts.Is("result.saved && result.dropped.contexts === 1"), scripts.Text("JSON.stringify(result) + store.problem"));
        Assert.Equal("1.1,1.3,1.2 1.1,1.3", scripts.Text("JSON.parse(before).join() + ' ' + JSON.parse(storage.getItem(T.INDEX)).join()"));
    }

    [Fact]
    public void When_even_that_is_not_enough_nothing_is_lost()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(20000); T.save(T.open(storage, 1, 2), gmFull(), 2); T.save(gmReopen(storage), gmFull(), 3); storage.setItem('foreign', 'f'.repeat(17000));
            var before = gmJson(Array.from(storage.values).sort()), big = gmFull(); big.outlineOpen = Array.from({ length: 500 }, function (_, i) { return { repositoryId: 1, path: 'folder' + i }; });
            var store = gmReopen(storage), result = T.save(store, big, 4);
            """);

        Assert.True(scripts.Is("!result.saved && store.problem === 'full' && result.dropped.contexts === 0"));
        Assert.True(scripts.Is("gmJson(Array.from(storage.values).sort()) === before"));
    }

    /// <summary>Another tab can take the room meanwhile. Then the newest come back first, and one that does not fit stops none of the others.</summary>
    [Fact]
    public void What_cannot_be_put_back_is_reported_and_stops_nothing_else()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(20000), store = gmReopen(storage); T.save(T.open(storage, 1, 2), T.empty(), 2);
            for (var c = 3; c <= 4; c++) T.save(T.open(storage, 1, c), gmFull(), c);
            T.save(store, T.empty(), 5); storage.setItem('foreign', 'f'.repeat(16000));
            function has(c) { return storage.values.has(T.PREFIX + '1.' + c); }
            var used = 0; storage.values.forEach(function (value) { used += value.length; });
            var size = storage.getItem(T.PREFIX + '1.3').length, own = storage.getItem(KEY), remove = storage.removeItem;
            storage.removeItem = function (key) { remove(key); if (key === T.PREFIX + '1.4') storage.values.set('tab', 't'.repeat(20000 - used + size - 20)); };
            var big = gmFull(); big.outlineOpen = Array.from({ length: 500 }, function (_, i) { return { repositoryId: 1, path: 'folder' + i }; });
            var result = T.save(store, big, 6);
            """);

        Assert.Equal([true, false, true], scripts.Get<bool[]>("[2, 3, 4].map(has)"));
        Assert.True(scripts.Is("!result.saved && store.problem === 'full' && result.dropped.contexts === 1 && storage.getItem(KEY) === own"), scripts.Text("JSON.stringify(result) + store.problem"));
    }

    [Fact]
    public void Of_too_many_pins_and_opened_rows_the_oldest_go()
    {
        var scripts = Scripts().Run("""
            function many(count, make) { return Array.from({ length: count }, function (_, i) { return make(i); }); }
            var storage = gmStorage(), state = gmFull();
            state.outlineOpen = many(2003, function (i) { return { repositoryId: 1, path: 'e' + i }; });
            state.outlineShut = many(2001, function (i) { return { repositoryId: 1, path: 's' + i }; });
            state.layout.pins = many(2002, function (i) { return { repositoryId: 1, path: 'p' + i, x: i, y: 0, since: 0 }; });
            var result = T.save(gmReopen(storage), state, 1), found = gmReopen(storage).state;
            """);

        Assert.Equal("""{"outlineOpen":3,"outlineShut":1,"earlier":0,"pins":2,"places":0,"lastSeen":0,"whole":0,"contexts":0}""", scripts.Text("gmJson(result.dropped)"));
        Assert.Equal("2000 e3 e2002 2000 p2 p2001", scripts.Text(
            "[found.outlineOpen.length, found.outlineOpen[0].path, found.outlineOpen[1999].path, found.layout.pins.length, found.layout.pins[0].path, found.layout.pins[1999].path].join(' ')"));
    }

    // The places of files that no commit has.

    private const string Kept = """
        var file = { path: 'src/new.cs', folder: 'src', bubble: 0, slot: 3, since: 2 }, gone = { path: 'x.cs', folder: '', bubble: 1, slot: 0, since: 1, until: 2 }, circle = { folder: 'brand', bubble: 0, x: 1 / 3, y: -2, capacity: 4, since: 2 },
            closed = { folder: 'old', bubble: 0, x: 1, y: 2, capacity: 3, since: 0, until: 1 }, growth = { folder: 'src', bubble: 0, capacity: 9, was: 4, since: 2 }, before = { folder: 'src', bubble: 0, capacity: 4, was: 3, since: 0, until: 2 };
        var early = [{ path: 'src', x: 1, y: 2, since: 1, until: 2 }];
        function gmWith(rows) { var s = gmFull(); s.layout.repositories = rows; return s; }
        function gmRow(id, kept, earlier) { var row = { id: id, x: 5, y: 6, commits: 2, sha: 'a1' }; if (earlier) row.earlier = earlier; if (kept) row.kept = kept; return row; }
        function rows(storage) { return JSON.stringify(gmReopen(storage).state.layout.repositories); }
        """;

    [Fact]
    public void Kept_places_come_back_as_they_were()
    {
        var scripts = Scripts().Run(Kept).Run("""
            var storage = gmStorage(), all = [gmRow(1, [closed, file, gone, circle, growth, before]), gmRow(2, [file], early), gmRow(3, null, early), { id: 4, x: 1, y: 1, commits: 0, sha: null, kept: [Object.assign({}, file, { since: 0 })] }];
            var result = T.save(gmReopen(storage), gmWith(all), 1), found = gmReopen(storage);
            """);
        Assert.Equal(scripts.Text("JSON.stringify(all)"), scripts.Text("rows(storage)"));
        Assert.Empty(scripts.Get<string[]>("found.damaged"));
        // Where there are none, the row is what the version before wrote.
        Assert.Equal(6, scripts.Number("JSON.parse(storage.getItem(KEY)).places[2].length"));
    }

    /// <summary>The arrangement itself, of a repository with too many uncommitted files to repeat each step.</summary>
    [Theory]
    [InlineData("0", "")]
    [InlineData("raw.places[0][7] = 'x'", "places")]
    [InlineData("raw.places[0][7].pop()", "places")]
    [InlineData("raw.places[0][7][1][0][0] = 5", "places")]
    [InlineData("raw.places[0].push(1)", "places")]
    [InlineData("raw.places[0][7][0][2] = -1", "places")] // what only the layout knows
    [InlineData("raw.places[0][7][1][0][4] = 0", "places")]
    [InlineData("raw.places[0][7][1][1].pop()", "places")]
    public void A_whole_arrangement_comes_back_as_it_was_or_not_at_all(string damage, string damaged)
    {
        var scripts = Scripts().Run(Kept).Run($$"""
            var whole = Object.assign(gmRow(1, [file]), { whole: { circles: [0, 1, 2, 3, 4, 5], bubbles: [['', 0, 0, 4, 1, 0, [0, 2]], ['src', 1.5, -2, 9, 0.5, 3]] } }), bare = Object.assign(gmRow(2), { whole: whole.whole });
            var storage = gmStorage(); T.save(gmReopen(storage), gmWith([whole, bare]), 1);
            var raw = JSON.parse(storage.getItem(KEY)); {{damage}}; storage.setItem(KEY, JSON.stringify(raw)); var found = gmReopen(storage);
            """);
        Assert.Equal(damaged, scripts.Text("found.damaged.join()"));
        Assert.Equal(scripts.Text($"JSON.stringify([{(damaged == "" ? "whole" : "{ id: 1, x: 5, y: 6, commits: null, sha: null }")}, bare])"), scripts.Text("rows(storage)"));
    }

    /// <summary>A part of them would put what was committed in between at other places: the arrangement is good as a whole or not at all.</summary>
    [Theory]
    [InlineData("row[6] = 'x'")]
    [InlineData("row[6].push(null)")]
    [InlineData("row[6][0][3] = -1")]
    [InlineData("row[6][0][0] = 5")]
    [InlineData("row[6][0].pop()")]
    [InlineData("row[6][1][3] = 1e300")]
    [InlineData("while (row[6].length <= 400) row[6].push(row[6][0])")]
    [InlineData("row.push(1)")]
    public void Damaged_kept_places_cost_the_arrangement_of_that_repository(string damage)
    {
        var scripts = Scripts().Run(Kept).Run($$"""
            var storage = gmStorage(); T.save(gmReopen(storage), gmWith([gmRow(1, [file, circle], early), gmRow(2, [file])]), 1);
            var raw = JSON.parse(storage.getItem(KEY)), row = raw.places[0]; {{damage}}; storage.setItem(KEY, JSON.stringify(raw)); var found = gmReopen(storage);
            """);
        Assert.Equal("places", scripts.Text("found.damaged.join()"));
        Assert.Equal(scripts.Text("JSON.stringify([{ id: 1, x: 5, y: 6, commits: null, sha: null }, gmRow(2, [file])])"), scripts.Text("rows(storage)"));
    }

    [Fact]
    public void Over_the_size_limit_a_repository_loses_its_whole_arrangement_and_not_a_part_of_it()
    {
        var scripts = Scripts().Run(Kept).Run("""
            var storage = gmStorage(), long = 'x'.repeat(300), all = Array.from({ length: 5 }, function (_, r) { return gmRow(r + 1, Array.from({ length: 200 }, function (_, i) { return Object.assign({}, file, { path: long + i, slot: i }); }), early); });
            var result = T.save(gmReopen(storage), gmWith(all), 1), found = gmReopen(storage), kept = found.state.layout.repositories.filter(function (r) { return r.commits !== null; });
            """);
        Assert.True(scripts.Is("result.saved && storage.getItem(KEY).length <= 256 * 1024 && found.damaged.length === 0"));
        Assert.InRange(scripts.Number("kept.length"), 1, 4);
        Assert.True(scripts.Is("kept.every(function (r) { return JSON.stringify(r) === JSON.stringify(all[r.id - 1]); })"));
        Assert.True(scripts.Is("found.state.layout.repositories.length === 5 && found.state.layout.repositories.every(function (r) { return r.x === 5 && (r.commits !== null || !r.kept && !r.earlier && r.sha === null); })"));
        Assert.Equal(201 * (5 - scripts.Number("kept.length")), scripts.Number("result.dropped.earlier"));
    }

    /// <summary>The whole arrangements are by far the largest. What a person opened in the outline stays, and the repositories they looked at stay longest as they were.</summary>
    [Fact]
    public void Over_the_size_limit_whole_arrangements_go_first_from_the_repository_that_nobody_looked_at_for_longest()
    {
        var scripts = Scripts().Run(Kept).Run("""
            var storage = gmStorage(), long = 'x'.repeat(80), bubbles = Array.from({ length: 900 }, function (_, i) { return [long + i, 1.125, -2, 1, 1, 0]; });
            var all = [1, 2, 3, 4, 5].map(function (id) { return Object.assign(gmRow(id, [file]), { whole: { circles: [0, 1, 2, 3, 4, 5], bubbles: bubbles } }); }), state = gmWith(all);
            state.looked = [5, 2, 1];
            state.outlineOpen = Array.from({ length: 50 }, function (_, i) { return { repositoryId: 1, path: 'open' + i }; });
            var result = T.save(gmReopen(storage), state, 1), found = gmReopen(storage), rest = found.state.layout.repositories, pins = state.layout.pins.length;
            """);
        Assert.True(scripts.Is("result.saved && found.damaged.length === 0"));
        Assert.Equal("1,2", scripts.Text("rest.filter(function (r) { return r.whole; }).map(function (r) { return r.id; }).join()"));
        Assert.Equal("""{"outlineOpen":0,"outlineShut":0,"earlier":0,"pins":0,"places":0,"lastSeen":0,"whole":3,"contexts":0}""", scripts.Text("JSON.stringify(result.dropped)"));
        Assert.Equal([50, 1, 5, scripts.Number("pins")], scripts.Get<double[]>("[found.state.outlineOpen.length, found.state.outlineShut.length, rest.filter(function (r) { return r.x === 5 && r.y === 6; }).length, found.state.layout.pins.length]"));
        Assert.Equal("5,2,1", scripts.Text("found.state.looked.join()"));
    }

    [Fact]
    public void Of_two_tabs_the_kept_places_go_with_the_arrangement_they_belong_to()
    {
        var scripts = Scripts().Run(Kept).Run("""
            var storage = gmStorage(); T.save(gmReopen(storage), gmWith([gmRow(1, [file]), gmRow(2, [file])]), 1);
            var one = gmReopen(storage), two = gmReopen(storage), other = Object.assign({}, file, { path: 'src/other.cs', slot: 4 });
            function changed(state, id, kept) { return Object.assign({}, state, { layout: { version: 1, pins: state.layout.pins, repositories: state.layout.repositories.map(function (r) { return r.id === id ? gmRow(id, kept) : r; }) } }); }
            // Each has another repository; then both the same one.
            T.save(one, changed(one.state, 1, [file, other]), 2); T.save(two, changed(two.state, 2, [file, circle]), 3); var apart = JSON.parse(rows(storage)).sort(function (a, b) { return a.id - b.id; });
            one = gmReopen(storage); two = gmReopen(storage);
            T.save(one, changed(one.state, 1, [other]), 4); T.save(two, changed(two.state, 1, [growth]), 5); var same = JSON.parse(rows(storage)).filter(function (r) { return r.id === 1; });
            """);
        Assert.Equal(scripts.Text("JSON.stringify([gmRow(1, [file, other]), gmRow(2, [file, circle])])"), scripts.Text("JSON.stringify(apart)"));
        Assert.Equal(scripts.Text("JSON.stringify([gmRow(1, [growth])])"), scripts.Text("JSON.stringify(same)"));
    }

    /// <summary>Longer and longer paths: each row needs more to go than the one before it. 0: all stay, 1: some, 2: none.</summary>
    [Theory]
    [InlineData(35, 0, 0, 0)]
    [InlineData(80, 1, 0, 0)]
    [InlineData(135, 2, 1, 0)]
    [InlineData(200, 2, 2, 1)]
    public void Over_the_size_limit_opened_rows_go_first_then_earlier_pins_then_pins_of_paths(int length, int expanded, int earlier, int paths)
    {
        var scripts = Scripts().Run($$"""
            function many(count, make) { return Array.from({ length: count }, function (_, i) { return make(i); }); }
            var storage = gmStorage(), state = gmFull(), long = 'x'.repeat({{length}});
            state.outlineOpen = many(1500, function (i) { return { repositoryId: 1, path: long + i }; });
            state.layout.pins = many(100, function (i) { return { repositoryId: i + 1, path: '', x: i, y: i, since: 0 }; }).concat(many(1500, function (i) { return { repositoryId: 1, path: long + i, x: i, y: i, since: 0 }; }));
            state.layout.repositories = many(4, function (r) { return { id: r + 1, x: 0, y: 0, commits: 9, sha: 'a1', earlier: many(100, function (i) { return { path: long + i, x: i, y: 0, since: 0, until: 1 }; }) }; });
            var result = T.save(gmReopen(storage), state, 1), found = gmReopen(storage), text = storage.getItem(KEY), pins = found.state.layout.pins;
            function left(list, all) { return list.length === all ? 0 : list.length === 0 ? 2 : 1; }
            var early = found.state.layout.repositories.reduce(function (n, r) { return n + (r.earlier || []).length; }, 0), basis = found.state.layout.repositories.every(function (r) { return r.commits === 9; });
            var own = pins.filter(function (p) { return p.path !== ''; });
            """);

        Assert.True(scripts.Number("text.length") <= 256 * 1024, scripts.Text("String(text.length)"));
        Assert.Empty(scripts.Get<string[]>("found.damaged"));
        Assert.Equal([expanded, earlier, paths, 0], scripts.Get<int[]>("[left(found.state.outlineOpen, 1500), left(Array(early), 400), left(own, 1500), left(pins.filter(function (p) { return p.path === ''; }), 100)]"));
        Assert.True(scripts.Is("basis && result.dropped.earlier === 400 - early"));
        Assert.True(scripts.Is("result.dropped.outlineOpen === 1500 - found.state.outlineOpen.length && result.dropped.pins === 1600 - pins.length"));
        // The newest stay, and as many of them as fit.
        Assert.True(scripts.Is("own.length === 0 || own[own.length - 1].path === long + 1499"));
        Assert.True(length == 35 || earlier == 1 || scripts.Number("text.length") > 256 * 1024 - 500);
        Assert.Equal(scripts.Text("gmJson([gmFull().cursor, gmFull().lastSeen, gmFull().camera])"),
            scripts.Text("gmJson([found.state.cursor, found.state.lastSeen, found.state.camera])"));
    }

    [Fact]
    public void Two_hundred_repositories_are_far_from_the_limit()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), data = gmWorkspace(200, 2, 2);
            data.forEach(function (r) { r.commits.forEach(function (c) { c.sha = (c.sha + 'x'.repeat(40)).slice(0, 40); }); });
            var model = gmOf(data), state = T.capture(gmSeen(T.empty(), model), { model: model, layout: L.create(model, null) });
            T.save(gmReopen(storage), state, 1);
            """);

        Assert.InRange(scripts.Number("storage.getItem(KEY).length"), 20_000, 60_000);
    }

    [Fact]
    public void The_thirty_contexts_saved_last_are_kept_and_nothing_else_is_touched()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(); storage.setItem('graymoon.gitChanges.selection.1.1', 'other'); storage.setItem(T.PREFIX + 'x.1', 'not ours');
            for (var c = 1; c <= 31; c++) T.save(T.open(storage, 1, c), gmFull(), c);
            T.save(T.open(storage, 1, 2), T.empty(), 40); // the oldest one that is left is used again
            T.save(T.open(storage, 1, 32), gmFull(), 41);
            var left = Array.from(storage.values.keys()).filter(function (k) { return /^graymoon\.activity\.v1\.\d+\.\d+$/.test(k); }).map(function (k) { return Number(k.split('.').pop()); }).sort(function (a, b) { return a - b; });
            """);

        Assert.Equal([2, .. Enumerable.Range(4, 29)], scripts.Get<int[]>("left"));
        Assert.Equal("1.32,1.2,1.31", scripts.Text("JSON.parse(storage.getItem(T.INDEX)).slice(0, 3).join()"));
        Assert.True(scripts.Is("storage.getItem('graymoon.gitChanges.selection.1.1') === 'other' && storage.getItem(T.PREFIX + 'x.1') === 'not ours'"));
    }

    [Theory]
    [InlineData("'{'")]
    [InlineData("'[\"__proto__\",7,null,\"1.2.3\"]'")]
    [InlineData("null")]
    public void A_damaged_list_of_contexts_is_made_again_from_the_keys(string index)
    {
        var scripts = Scripts().Run($$"""
            var storage = gmStorage(); for (var c = 1; c <= 30; c++) T.save(T.open(storage, 1, c), gmFull(), c);
            if ({{index}} === null) storage.removeItem(T.INDEX); else storage.setItem(T.INDEX, {{index}});
            T.save(T.open(storage, 1, 99), gmFull(), 50);
            """);

        Assert.Equal(31, scripts.Number("storage.length")); // thirty contexts and the list
        Assert.Equal(30, scripts.Number("JSON.parse(storage.getItem(T.INDEX)).length"));
    }

    [Fact]
    public void Two_tabs_keep_what_the_other_one_changed()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(); T.save(gmReopen(storage), gmFull(), 1);
            var a = gmReopen(storage), b = gmReopen(storage), one = gmFull(), two = gmFull();
            one.camera = { cx: 9, cy: 9, k: 2 }; one.layout.pins.push({ repositoryId: 2, path: 'a', x: 1, y: 1, since: 0 }); one.outlineOpen.shift(); one.speed = 2;
            two.showsCommit = false; two.layout.pins = two.layout.pins.slice(1).concat({ repositoryId: 2, path: 'b', x: 2, y: 2, since: 0 }); two.speed = 8;
            two.outlineOpen.push({ repositoryId: 2, path: 'opened' }); // the first tab closed 2/lib meanwhile, and it stays closed
            two.lastSeen[1] = { repositoryId: 2, sha: 'b5', time: 500 };
            T.save(a, one, 2); T.save(b, two, 3);
            var both = gmReopen(storage).state;
            T.save(a, one, 4); // nothing new in the first tab: it does not take back what the second one did
            var after = gmReopen(storage).state;
            """);

        Assert.Equal("false 9 8", scripts.Text("[both.showsCommit, both.camera.cx, both.speed].join(' ')")); // both changed the speed: the last one wins
        Assert.Equal(["1/__proto__/constructor", "2/a", "2/b"], scripts.Get<string[]>("both.layout.pins.map(function (p) { return p.repositoryId + '/' + p.path; })"));
        Assert.Equal(["", "opened"], scripts.Get<string[]>("both.outlineOpen.map(function (e) { return e.path; })"));
        Assert.Equal("b5", scripts.Text("both.lastSeen[1].sha"));
        Assert.Equal(scripts.Text("gmJson(both)"), scripts.Text("gmJson(after)"));
    }

    /// <summary>Now, the commit, Live and playing say one thing together: a mix of two tabs would be a moment that nobody was at.</summary>
    [Fact]
    public void Of_two_tabs_now_goes_with_the_moment_it_belongs_to()
    {
        var scripts = Scripts().Run("""
            function moment(state) { return [state.cursor.sha, state.followLive, state.isNow, state.isPlaying].join(' '); }
            function gmAt(sha, live, isNow) { return Object.assign(gmFull(), { cursor: { repositoryId: 2, sha: sha, time: 200 }, followLive: live, isNow: isNow, isPlaying: false }); }
            function gmBoth(one, two) {
                var storage = gmStorage(); T.save(gmReopen(storage), gmAt('b1', true, true), 1);
                var a = gmReopen(storage), b = gmReopen(storage);
                T.save(a, one, 2); T.save(b, two, 3);
                return gmReopen(storage).state;
            }
            // The first tab goes back, the second one only moves the camera.
            var back = gmBoth(gmAt('b0', false, false), Object.assign(gmAt('b1', true, true), { camera: { cx: 9, cy: 9, k: 2 } }));
            // The first tab goes back, the second one leaves Now at the same commit: the last one wins with all of it.
            var left = gmBoth(gmAt('b0', false, false), gmAt('b1', true, false));
            """);

        Assert.Equal("b0 false false false 9", scripts.Text("moment(back) + ' ' + back.camera.cx"));
        Assert.Equal("b1 true false false", scripts.Text("moment(left)"));
    }

    [Fact]
    public void A_tab_does_not_lose_its_state_when_the_stored_one_vanished_or_was_damaged()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), store = gmReopen(storage); T.save(store, gmFull(), 1);
            storage.removeItem(KEY); T.save(store, gmFull(), 2); var gone = gmReopen(storage).state;
            var raw = JSON.parse(storage.getItem(KEY)); raw.pins = 5; raw.speed = 5; storage.setItem(KEY, JSON.stringify(raw));
            T.save(store, gmFull(), 3); var damaged = gmReopen(storage).state;
            """);

        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("gmJson(gone)"));
        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("gmJson(damaged)"));
    }

    // Where to begin.

    [Fact]
    public void A_first_visit_plays_from_the_start_once_every_history_was_read()
    {
        var scripts = Scripts().Run("""
            var data = gmTwo(['a1'], []); data[1].state = 'Loading'; data[1].coverage = null;
            var loading = gmData('g', data);
            loading.manifest.repositories[1].coverage = null;
            var waiting = gmModel(loading), state = T.empty(), incomplete = M.create(gmData('g', gmTwo(['a1'], ['b1'])).manifest);
            loading.manifest.repositories[1].state = 'Stale'; // the Worker is away: nothing more comes
            """);

        Assert.True(scripts.Is("T.begin(state, incomplete) === null"));
        Assert.Equal("""{"how":{"firstVisit":true},"notice":null}""", scripts.Text("gmJson(T.begin(state, waiting))"));
        scripts.Run("loading.manifest.repositories[1].state = 'Loading';");
        Assert.True(scripts.Is("T.begin(state, waiting) === null"));
        // A choice that was stored before the first story is no visit.
        scripts.Run("loading.manifest.repositories[1].state = 'Ready'; state = T.capture(state, { listsCommits: true });");
        Assert.True(scripts.Is("T.begin(state, waiting).how.firstVisit === true"));
    }

    [Fact]
    public void A_person_who_was_live_gets_the_new_commits_animated()
    {
        var scripts = Scripts().Run("""
            var state = gmSeen(T.empty(), gmOf(gmTwo(['a1', 'a2'], ['b1'])));
            var next = gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1', 'b2', 'b3', 'b4'])), start = T.begin(state, next), p = P.create({});
            P.open(p, next, start.how);
            """);

        // a1 b1 a2 b2 a3 b3 b4: the person was at a2, the third step.
        Assert.Equal("""{"how":{"position":3,"live":true,"unseen":[3,4,5,6]},"notice":null}""", scripts.Text("gmJson(start)"));
        Assert.Equal("Live 3", scripts.Text("gmState(p)"));
    }

    [Fact]
    public void A_replay_that_was_left_goes_on_from_its_place_and_a_pause_stays()
    {
        var scripts = Scripts().Run("""
            var model = gmOf(gmTwo(['a1', 'a2'], ['b1'])), next = gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1'])), first = T.begin(T.empty(), model), p = P.create({}); P.open(p, model, first.how);
            function left() { return T.decode(T.encode(T.capture(first.state, { model: model, playback: p, visible: true }))).state; }
            function again(options) { var start = T.begin(left(), next), q = P.create(options); P.open(q, next, start.how); return gmJson(start.how) + ' ' + gmState(q); }
            var atOnce = again({}), stored = left();
            P.advance(p, 0); while (p.position < 2) P.advance(p, p.t = (p.t || 0) + 16);
            var later = again({}), still = again({ reducedMotion: true });
            P.pause(p); var paused = again({});
            """);

        Assert.Equal("""{"position":0,"unseen":[3],"playing":true,"isNow":true} Playing 0""", scripts.Text("atOnce"));
        Assert.Equal("""{"position":2,"unseen":[3],"playing":true,"isNow":true} Playing 2""", scripts.Text("later"));
        Assert.Equal("""{"position":2,"unseen":[3],"playing":true,"isNow":true} Live 4""", scripts.Text("still")); // as at a first visit: nothing moves by itself
        Assert.Equal("""{"position":2,"unseen":[3]} Paused 2""", scripts.Text("paused"));
        // Also when the page went before anything was captured, and one stored before this was known.
        Assert.True(scripts.Is("T.begin(first.state, model).how.playing === true && T.decode(Object.assign(T.encode(stored), { isPlaying: 1 })).state.isPlaying === false"));
    }

    [Fact]
    public void A_moment_is_found_by_its_commit_and_not_by_its_number()
    {
        var scripts = Scripts().Run("""
            var state = gmSeen(gmSeen(T.empty(), gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1']))), gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1'])), 3);
            var data = gmTwo(['a1', 'a2', 'a3'], ['b1', 'b2']); data.push({ id: 3, name: 'old', commits: gmCommits(['c1', 'c2'], [1, 2]) });
            var start = T.begin(state, gmOf(data)), p = P.create({}); P.open(p, gmOf(data), start.how);
            """);

        // c1 c2 a1 b1 a2 b2 a3; the third repository is new, and what is new as a whole is not news.
        Assert.Equal("""{"how":{"position":5,"unseen":[5]},"notice":null}""", scripts.Text("gmJson(start)"));
        Assert.Equal("Paused 5", scripts.Text("gmState(p)"));
        Assert.Equal(1, scripts.Number("P.advance(p, 0).unseen"));
    }

    [Fact]
    public void The_moment_before_the_first_commit_is_one_too()
    {
        var scripts = Scripts().Run("var model = gmOf(gmTwo(['a1'], ['b1'])), state = gmSeen(T.empty(), model, 0);");

        Assert.Equal("""{"how":{"position":0,"unseen":[]},"notice":null}""", scripts.Text("gmJson(T.begin(T.decode(T.encode(state)).state, model))"));
    }

    [Fact]
    public void After_a_rewrite_unseen_is_what_is_later_than_the_last_seen_commit()
    {
        var scripts = Scripts().Run("""
            var before = gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1'])), live = gmSeen(T.empty(), before);
            function api(shas, at) { return gmOf([{ id: 1, name: 'api', commits: gmCommits(shas, at) }, { id: 2, name: 'web', commits: gmCommits(['b1']) }]); }
            var amended = api(['a1', 'a2', 'x3'], [100, 200, 350]), rebased = api(['x1', 'x2', 'x3'], [900, 901, 902]), reset = api(['a1', 'a2'], [100, 200]), cherry = api(['x1', 'a2'], [50, 200]);
            function shas(state, model) { return T.unseenSteps(state, model).map(function (s) { return model.stepSha[s]; }).join(); }
            """);

        Assert.Equal("x3", scripts.Text("shas(live, amended)"));
        Assert.Equal("x1,x2,x3", scripts.Text("shas(live, rebased)"));
        Assert.Equal("", scripts.Text("shas(live, reset)"));
        Assert.Equal("", scripts.Text("shas(live, cherry)"));
        // Live goes on with the first commit that is new.
        Assert.Equal("""{"position":3,"live":true,"unseen":[3]}""", scripts.Text("gmJson(T.begin(live, amended).how)"));
        Assert.Equal("""{"position":3,"live":true,"unseen":[]}""", scripts.Text("gmJson(T.begin(live, reset).how)"));
    }

    [Fact]
    public void A_moment_whose_commit_is_gone_opens_at_the_last_one_before_it_or_at_the_end_and_says_so()
    {
        var scripts = Scripts().Run("""
            var before = gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1'])), at = gmSeen(gmSeen(T.empty(), before), before, 3); // a2, 200
            function begin(commits, state) { return T.begin(state || at, gmOf([{ id: 1, name: 'api', commits: commits }, { id: 2, name: 'web', commits: gmCommits(['b1']) }])); }
            var undated = JSON.parse(gmJson(at)); undated.cursor.time = null;
            var amended = begin(gmCommits(['a1', 'x2', 'x3'], [100, 250, 300])), rebased = begin(gmCommits(['x1', 'x2'], [900, 901])), blind = begin(gmCommits(['a1', 'x2'], [100, 250]), undated);
            var removed = T.begin(at, gmOf([{ id: 2, name: 'web', commits: gmCommits(['b1']) }]));
            """);

        Assert.Equal("""{"how":{"position":1,"unseen":[]},"notice":"earlier"}""", scripts.Text("gmJson(amended)"));
        Assert.Equal("""{"how":{"unseen":[1,2]},"notice":"end"}""", scripts.Text("gmJson(rebased)"));
        Assert.Equal("end", scripts.Text("blind.notice"));
        Assert.Equal("end", scripts.Text("removed.notice"));
    }

    [Fact]
    public void A_damaged_cursor_opens_at_the_end_and_keeps_what_is_new()
    {
        var scripts = Scripts().Run("""
            var state = gmSeen(T.empty(), gmOf(gmTwo(['a1'], ['b1']))); state.cursor = null;
            var start = T.begin(state, gmOf(gmTwo(['a1', 'a2'], ['b1'])));
            """);

        Assert.Equal("""{"how":{"unseen":[2]},"notice":null}""", scripts.Text("gmJson(start)"));
    }

    /// <summary>What is there when a person opens Activity for the first time is not news, and what comes later is, whether or not the replay was watched.</summary>
    [Theory]
    [InlineData("start.state")]
    [InlineData("(P.open(p, model, start.how), P.advance(p, 0), P.seek(p, 1), T.capture(start.state, { model: model, playback: p, visible: true }))")]
    public void An_interrupted_first_visit_does_not_switch_off_the_count(string left)
    {
        var scripts = Scripts().Run($$"""
            var storage = gmStorage(), store = gmReopen(storage), model = gmOf(gmTwo(['a1', 'a2'], [])), start = T.begin(store.state, model), p = P.create({});
            T.save(store, {{left}}, 1);
            var state = gmReopen(storage).state, again = T.begin(state, model), later = T.begin(state, gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1'])));
            """);

        Assert.True(scripts.Is("start.how.firstVisit && !again.how.firstVisit"));
        Assert.Equal("1:a2 2:", scripts.Text("state.lastSeen.map(function (e) { return e.repositoryId + ':' + e.sha; }).join(' ')"));
        Assert.Equal(0, scripts.Number("again.how.unseen.length"));
        Assert.Equal("[1,3]", scripts.Text("gmJson(later.how.unseen)")); // a1 b1 a2 a3
    }

    /// <summary>A first story is on its way to Now, unlike a replay from an earlier moment.</summary>
    [Theory]
    [InlineData("['a1']", false)]
    [InlineData("[]", true)]
    public void A_first_visit_is_at_now(string commits, bool isLive)
    {
        var scripts = Scripts().Run($$"""
            var storage = gmStorage(), store = gmReopen(storage); T.save(store, T.begin(Object.assign(store.state, { isNow: false }), gmOf(gmTwo({{commits}}, []))).state, 1);
            var state = gmReopen(storage).state;
            """);

        Assert.True(scripts.Is("state.isNow"));
        Assert.Equal(isLive, scripts.Is("state.followLive"));
        Assert.Equal(!isLive, scripts.Is("state.isPlaying"));
    }

    [Fact]
    public void What_is_remembered_of_now_is_what_the_playback_says()
    {
        var scripts = Scripts().Run("""
            var model = gmOf(gmTwo(['a1', 'a2'], ['b1'])), p = P.create({}), told = [];
            function tell(m) { var s = T.capture(T.empty(), { model: m, playback: p }); told.push(s.isNow === P.status(p).isNow ? s.isNow + ' ' + s.isHolding : 'differs'); }
            P.open(p, model, {}); tell(model); P.seek(p, 1); tell(model);
            var none = gmOf(gmTwo([], [])); P.open(p, none, {}); tell(none);
            """);

        Assert.Equal(["true false", "false false", "true false"], scripts.Get<string[]>("told"));
    }

    /// <summary>A file is held only by a camera that follows, and only while one is selected.</summary>
    [Theory]
    [InlineData("isHolding: true, selected: file, camera: camera(true)", "true")]
    [InlineData("isHolding: true, selected: file, camera: camera(false)", "false")]
    [InlineData("isHolding: true, selected: -1, camera: camera(true)", "false")]
    [InlineData("isHolding: false, selected: file, camera: camera(true)", "false")]
    public void A_held_file_is_remembered_with_its_selection_and_the_camera(string parts, string expected)
    {
        var scripts = Scripts().Run($$"""
            var model = gmOf(gmTwo(['a1', 'a2'], ['b1'])), file = Array.from(model.isFile).lastIndexOf(1);
            function camera(isOn) { var c = window.grayMoonActivity.camera.create(); c.following = isOn; return c; }
            var state = T.capture(T.empty(), { model: model, {{parts}} });
            """);
        Assert.Equal(expected, scripts.Text("String(state.isHolding)"));
    }

    /// <summary>The file and whether it is held are one setting: of two tabs the last one says both.</summary>
    [Fact]
    public void Two_tabs_do_not_mix_a_file_with_the_hold_of_another()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), one = gmReopen(storage);
            T.save(one, Object.assign(gmFull(), { followCamera: true, isHolding: false }), 1);
            var a = gmReopen(storage), b = gmReopen(storage);
            T.save(a, Object.assign({}, a.state, { selected: { repositoryId: 1, path: 'src/b.cs' }, isHolding: true }), 2);
            T.save(b, Object.assign({}, b.state, { speed: 4 }), 3);
            var after = gmReopen(storage).state;
            """);
        Assert.Equal("src/b.cs true 4", scripts.Text("after.selected.path + ' ' + after.isHolding + ' ' + after.speed"));
    }

    /// <summary>Without commits the state is Idle whatever was chosen for Live, so the choice itself is stored.</summary>
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void Of_a_branch_without_commits_the_choice_for_live_is_remembered(string live)
    {
        var scripts = Scripts().Run($$"""
            var storage = gmStorage(), store = gmReopen(storage), model = gmOf(gmTwo([], [])), p = P.create({}), status = P.status; P.open(p, model, {});
            P.status = function (playback) { return Object.assign(status(playback), { live: {{live}} }); };
            T.save(store, T.capture(store.state, { model: model, playback: p }), 1); P.status = status;
            var s = gmReopen(storage).state;
            """);

        Assert.Equal($"Idle true {live} false", scripts.Text("[p.state, s.isNow, s.followLive, s.isPlaying].join(' ')"));
    }

    [Fact]
    public void The_first_visit_of_a_context_without_commits_follows_what_comes()
    {
        var scripts = Scripts().Run("var start = T.begin(T.empty(), gmOf(gmTwo([], []))), next = T.begin(start.state, gmOf(gmTwo(['a1'], [])));");

        Assert.Equal("""{"how":{"position":0,"live":true,"unseen":[0]},"notice":null}""", scripts.Text("gmJson(next)"));
    }

    [Fact]
    public void Nothing_of_another_context_gets_in()
    {
        var scripts = Scripts().Run("""
            function of(context, workspace) { var data = gmData('g', gmTwo(['a1', 'a2'], ['b1'])); data.manifest.contextId = context; data.manifest.workspaceId = workspace || 1; return gmModel(data); }
            var storage = gmStorage(), store = gmReopen(storage), p = P.create({}), own = of(1); P.open(p, own, {});
            T.save(store, gmFull(), 1);
            var state = gmReopen(storage).state, before = storage.getItem(KEY), refused = [of(2), of(1, 2)].map(function (model) {
                var q = P.create({}); P.open(q, model, {});
                var after = T.capture(state, { model: model, playback: q, layout: L.create(model, null), listsCommits: false, visible: true });
                return after === state && T.begin(state, model) === null;
            });
            // A state that belongs to the other context, and one that began empty and saw its data.
            var foreign = T.capture(T.empty(), { model: of(2), listsCommits: false }), result = T.save(store, foreign, 2), other = T.save(T.open(storage, 1, 2), state, 2);
            """);

        Assert.Equal([true, true], scripts.Get<bool[]>("refused"));
        Assert.True(scripts.Is("result.refused && !result.saved && other.refused && store.problem === null && storage.getItem(KEY) === before && storage.getItem(T.PREFIX + '1.2') === null"));
        Assert.True(scripts.Is("T.save(gmReopen(storage), T.capture(state, { model: own, playback: p }), 3).saved"));
    }

    [Fact]
    public void A_state_of_an_older_database_with_the_same_numbers_does_no_harm()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), old = gmOf(gmTwo(['o1', 'o2'], ['q1'])), layout = L.create(old, null); L.move(layout, M.nodeAt(old, 1, 'src'), 500, 500);
            T.save(gmReopen(storage), T.capture(gmSeen(T.empty(), old), { model: old, layout: layout, selected: 2 }), 1);
            var state = gmReopen(storage).state, model = gmOf([{ id: 1, name: 'other', commits: gmCommits(['n1', 'n2'], [5000, 6000]) }, { id: 7, name: 'more', commits: gmCommits(['m1'], [5500]) }]);
            var start = T.begin(state, model), p = P.create({}), map = L.create(model, state.layout), c = C.create({ width: 800, height: 600 });
            C.setWorld(c, L.boundsOf(map), 0); P.open(p, model, start.how); for (var i = 0; i < 100; i++) P.advance(p, 250 * i);
            var saved = T.save(gmReopen(storage), T.capture(start.state, { model: model, layout: map, playback: p, camera: c, visible: true }), 2), after = gmReopen(storage);
            """);

        Assert.True(scripts.Is("saved.saved && after.damaged.length === 0"));
        Assert.Equal("Live 3", scripts.Text("gmState(p)"));
        Assert.Equal("1:n2 7:m1", scripts.Text("after.state.lastSeen.map(function (e) { return e.repositoryId + ':' + e.sha; }).join(' ')"));
        Assert.Equal([1, 7], scripts.Get<int[]>("after.state.layout.repositories.map(function (r) { return r.id; })"));
        // The next visit is one like any other.
        Assert.Equal(0, scripts.Number("T.begin(after.state, model).how.unseen.length"));
    }

    // What is captured.

    [Fact]
    public void While_the_layout_of_newer_data_is_made_in_parts_the_stored_one_stays()
    {
        var scripts = Scripts().Run("""
            var old = gmOf(gmTwo(['a1', 'a2'], ['b1'])), layout = L.create(old, null); L.move(layout, 1, 700, 0);
            var state = T.capture(T.empty(), { model: old, layout: layout }), next = gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1'])), work = L.begin(next, null, layout);
            L.advance(work, function () { return true; });
            L.move(layout, 1, 100, 0); // of the old layout, which is still on the screen
            var during = [layout, work.layout].map(function (l) { return T.capture(state, { model: next, layout: l }); });
            L.advance(work, null); var after = T.capture(state, { model: next, layout: work.layout });
            """);

        Assert.Equal([true, true], scripts.Get<bool[]>("during.map(function (s) { return gmJson(s.layout) === gmJson(state.layout); })"));
        Assert.True(scripts.Is("after.layout.repositories.length === 2 && gmJson(after.layout) === gmJson(L.snapshot(work.layout))"));
    }

    [Fact]
    public void Commits_count_as_seen_only_live_at_the_end_with_the_map_in_view()
    {
        var scripts = Scripts().Run("""
            var model = gmOf(gmTwo(['a1', 'a2'], ['b1'])), p = P.create({}); P.open(p, model, {});
            var hidden = T.capture(T.empty(), { model: model, playback: p }), visible = T.capture(T.empty(), { model: model, playback: p, visible: true });
            var next = gmOf(gmTwo(['a1', 'a2', 'a3', 'a4'], ['b1'])); P.adopt(p, next);
            var onTheWay = T.capture(visible, { model: next, playback: p, visible: true });
            P.seek(p, 1); var back = T.capture(visible, { model: next, playback: p, visible: true });
            P.pause(p); P.open(p, next, { position: 5 }); var pausedAtEnd = T.capture(visible, { model: next, playback: p, visible: true });
            """);

        Assert.Equal(0, scripts.Number("hidden.lastSeen.length"));
        Assert.Equal("a2,b1", scripts.Text("visible.lastSeen.map(function (e) { return e.sha; }).join()"));
        foreach (var name in new[] { "onTheWay", "back", "pausedAtEnd" })
            Assert.Equal("a2,b1", scripts.Text($"{name}.lastSeen.map(function (e) {{ return e.sha; }}).join()"));
        Assert.True(scripts.Is("onTheWay.followLive && !back.followLive && back.cursor.sha === 'a1'"));
    }

    [Fact]
    public void The_first_commit_of_an_empty_branch_is_news()
    {
        var scripts = Scripts().Run("""
            var state = gmSeen(T.empty(), gmOf(gmTwo([], []))), start = T.begin(state, gmOf(gmTwo(['a1'], [])));
            """);

        Assert.Equal("""{"how":{"position":0,"live":true,"unseen":[0]},"notice":null}""", scripts.Text("gmJson(start)"));
    }

    [Fact]
    public void A_drag_that_is_not_over_is_not_a_moment()
    {
        var scripts = Scripts().Run("""
            var model = gmOf(gmTwo(['a1', 'a2', 'a3'], ['b1'])), p = P.create({}); P.open(p, model, { position: 3 });
            var before = T.capture(T.empty(), { model: model, playback: p }); P.beginSeek(p); P.preview(p, 1);
            var during = T.capture(before, { model: model, playback: p });
            """);

        Assert.Equal("a2 a2", scripts.Text("before.cursor.sha + ' ' + during.cursor.sha"));
    }

    // The way of a history that arrives later, with the real layout: `stored` is the layout of a visit with commits after the basis and pins of all ages.
    // `late(ids, commits)` has these repositories without their history. `reload(layout)` saves what is on the screen and opens the page again.
    private const string Later = """
        var all = gmWorkspace(5, 9, 9), session = L.create(gmCut(all, 4), null);
        for (var c = 5; c <= 7; c++) {
            [1, 2, 3].forEach(function (id) { var a = L.placeOf(session, M.nodeAt(session.model, id, 'src/Part' + c % 3)); L.move(session, M.nodeAt(session.model, id, 'src/Part' + c % 2), a.x + 25, a.y); });
            session = L.update(session, gmCut(all, c));
        }
        L.move(session, 4, 3000, 500); L.makeRoom(session, 4);
        var storage = gmStorage(), now = 1, stored = reload(session);
        function reload(layout) {
            var store = gmReopen(storage), result = T.save(store, T.capture(store.state, { model: layout.model, layout: layout }), now++), again = gmReopen(storage);
            if (!result.saved || again.damaged.length > 0) throw new Error(JSON.stringify(result) + again.damaged);
            return again.state.layout;
        }
        function late(ids, commits) {
            return gmOf(all.map(function (r) { return Object.assign({}, r, ids.indexOf(r.id) >= 0 ? { commits: [], state: 'Missing', coverage: null } : { commits: r.commits.slice(0, commits) }); }));
        }
        function entry(layout, id) { return gmJson([layout.repositories.filter(function (r) { return r.id === id; }), layout.pins.filter(function (p) { return p.repositoryId === id; })]); }
        function apart(a, b) { return gmMoved(gmPlaces(a), gmPlaces(b)).inside; }
        """;

    [Theory]
    [InlineData(7)]
    [InlineData(9)] // with commits that came since the visit
    public void A_repository_that_arrives_later_is_as_at_the_last_visit_also_after_reloads(int commits)
    {
        var scripts = Scripts().Run(Later + $$"""
            var different = [], whole = L.create(gmCut(all, {{commits}}), stored);
            [1, 2, 3, 5].forEach(function (id) {
                var kept = reload(L.create(late([id], {{commits}}), stored));
                kept = reload(L.create(late([id], {{commits}}), kept));
                if (entry(kept, id) !== entry(stored, id)) different.push(id + ' is not kept');
                var waiting = L.create(late([id], {{commits}}), kept);
                if (apart(L.update(waiting, gmCut(all, {{commits}})), whole) > 1e-6) different.push(id + ' in the same visit');
                if (apart(L.create(gmCut(all, {{commits}}), reload(waiting)), whole) > 1e-6) different.push(id + ' in the next visit');
                reload(L.create(gmCut(all, 7), stored)); // for the next one
            });
            """);

        Assert.True(scripts.Is("stored.repositories[0].commits === 4 && stored.repositories[0].earlier.length > 0 && stored.pins.length > 5"));
        Assert.Empty(scripts.Get<string[]>("different"));
    }

    [Fact]
    public void Repositories_that_arrive_one_after_the_other_with_reloads_between_are_as_at_the_last_visit()
    {
        var scripts = Scripts().Run(Later + """
            var different = [], missing = [1, 2, 3, 4, 5], kept = stored;
            [3, 1, 5, 4, 2].forEach(function (id) {
                var layout = L.create(late(missing, 9), kept);
                missing = missing.filter(function (m) { return m !== id; });
                kept = reload(L.update(layout, late(missing, 9)));
                missing.forEach(function (m) { if (entry(kept, m) !== entry(stored, m)) different.push(m + ' after ' + id); });
            });
            var last = L.create(gmCut(all, 9), kept);
            """);

        Assert.Empty(scripts.Get<string[]>("different"));
        Assert.InRange(scripts.Number("apart(last, L.create(gmCut(all, 9), stored))"), 0, 1e-6);
    }

    [Fact]
    public void What_is_remembered_of_a_repository_that_never_arrives_stays_through_every_visit()
    {
        var scripts = Scripts().Run(Later + """
            var kept = stored;
            [7, 8, 9].forEach(function (commits) {
                var layout = L.create(late([2], commits), kept), at = layout.repositories[1];
                L.move(layout, 0, at.x, at.y); L.makeRoom(layout, 0); // a neighbour pushes it away
                kept = reload(layout);
            });
            """);

        Assert.Equal(scripts.Text("entry(stored, 2)"), scripts.Text("entry(kept, 2)"));
        Assert.NotEqual(scripts.Text("entry(stored, 1)"), scripts.Text("entry(kept, 1)"));
    }

    /// <summary>A pin goes that is one too many, and the history of its repository is not there yet. It belongs to the time until then, however many commits there will be.</summary>
    [Fact]
    public void A_pin_that_goes_before_the_history_arrives_keeps_its_age()
    {
        var scripts = Scripts().Run(Later + """
            var own = stored.pins.filter(function (p) { return p.repositoryId === 2 && p.path !== ''; }), others = stored.pins.filter(function (p) { return own.indexOf(p) < 0; });
            stored.pins = own.concat(others, Array.from({ length: 2000 - own.length - others.length }, function (_, i) { return { repositoryId: 1, path: 'none/' + i, x: i, y: 0, since: 0 }; }));
            var layout = L.create(late([2], 9), stored), gone = L.move(layout, M.nodeAt(layout.model, 3, 'src/Part2'), 300, 4000);
            var snapshot = L.snapshot(layout), kept = reload(layout), again = reload(L.create(late([2], 9), kept));
            var unbroken = L.update(layout, gmCut(all, 9)), arrived = L.create(gmCut(all, 9), again), earlier = again.repositories[1].earlier;
            """);

        Assert.Equal(scripts.Text("gmJson(snapshot)"), scripts.Text("gmJson(kept)"));
        Assert.Equal(scripts.Text("entry(snapshot, 2)"), scripts.Text("entry(again, 2)"));
        Assert.True(scripts.Is("gone.repositoryId === 2 && gone.path === own[0].path && earlier.some(function (p) { return p.path === gone.path && p.until === 9007199254740991; })"), scripts.Text("gmJson([gone, own, earlier])"));
        Assert.InRange(scripts.Number("apart(arrived, unbroken)"), 0, 1e-6);
    }

    [Fact]
    public void A_repository_that_is_moved_before_its_history_arrives_is_there_at_the_next_visit()
    {
        var scripts = Scripts().Run(Later + """
            var layout = L.create(late([2], 7), stored); L.move(layout, 1, -4000, 700); L.makeRoom(layout, 1);
            var kept = reload(layout), arrived = L.create(gmCut(all, 7), kept).repositories[1];
            """);

        Assert.Equal(scripts.Text("gmJson(L.snapshot(layout))"), scripts.Text("gmJson(kept)"));
        Assert.Equal([-4000, 700], scripts.Get<double[]>("[arrived.x, arrived.y]"));
        Assert.Equal(4, scripts.Number("arrived.commits"));
    }

    [Fact]
    public void A_repository_without_commits_and_a_pin_from_before_the_basis_come_back()
    {
        var scripts = Scripts().Run(Later + """
            storage = gmStorage();
            var fresh = L.create(late([2], 9), null), kept = reload(fresh), arrived = L.create(gmCut(all, 9), kept);
            // Repository 1 comes back with another history: its pins were there before the new basis.
            var other = all.map(function (r) { return r.id === 1 ? Object.assign({}, r, { commits: [{ sha: 'squash', at: 9000, files: r.commits[0].files }] }) : r; });
            var rewritten = L.create(gmOf(other), stored), pinned = reload(rewritten);
            """);

        Assert.Equal(scripts.Text("gmJson(L.snapshot(fresh))"), scripts.Text("gmJson(kept)"));
        Assert.True(scripts.Is("kept.repositories[1].commits === null && kept.repositories[1].sha === null && arrived.repositories[1].commits === 9"));
        Assert.Equal(scripts.Text("gmJson(L.snapshot(rewritten))"), scripts.Text("gmJson(pinned)"));
        Assert.True(scripts.Is("pinned.pins.some(function (p) { return p.repositoryId === 1 && p.since === 0; })"));
    }

    [Fact]
    public void What_belongs_to_a_removed_repository_goes_and_what_is_only_not_read_or_not_loaded_stays()
    {
        var scripts = Scripts().Run("""
            var model = gmOf(gmTwo(['a1', 'a2'], ['b1'])), layout = L.create(model, null), src = M.nodeAt(model, 1, 'src');
            L.move(layout, 1, 700, 0); L.move(layout, src, 5, 5);
            var state = T.capture(gmSeen(T.empty(), model), { model: model, layout: layout, outlineOpen: [{ repositoryId: 1, path: 'docs/gone' }, { repositoryId: 1, path: 'src' }, { repositoryId: 2, path: '' }], selected: 1 });

            var data = gmData('h', [{ id: 1, name: 'api', commits: [], state: 'Loading' }, { id: 3, name: 'new', commits: gmCommits(['c1']) }]), later = gmModel(data);
            var p = P.create({}); P.open(p, later, {});
            var after = T.capture(state, { model: later, layout: L.create(later, state.layout), playback: p, visible: true });
            function ids(list) { return list.map(function (e) { return e.repositoryId + ':' + (e.path === undefined ? e.sha : e.path); }).join(' '); }
            """);

        // 1 is being read again: its arrangement, pins, opened rows and last seen commit wait for it. 2 is gone.
        Assert.Equal("1:src", scripts.Text("ids(after.layout.pins)"));
        Assert.Equal(2, scripts.Number("after.layout.pins[0].since"));
        Assert.Equal("""[{"id":1,"commits":2,"sha":"a2"},{"id":3,"commits":1,"sha":"c1"}]""",
            scripts.Text("gmJson(after.layout.repositories.map(function (r) { return { id: r.id, commits: r.commits, sha: r.sha }; }))"));
        Assert.Equal("1:docs/gone 1:src", scripts.Text("ids(after.outlineOpen)"));
        Assert.Equal("1:a2 3:c1", scripts.Text("ids(after.lastSeen)"));
        Assert.Equal("1:a2", scripts.Text("ids(T.capture(state, { model: later }).lastSeen)"));
        Assert.True(scripts.Is("after.selected === null"));
    }

    [Fact]
    public void Data_that_says_nothing_yet_changes_nothing()
    {
        var scripts = Scripts().Run("""
            var state = gmFull(), unread = gmOf([{ id: 1, name: 'api', commits: [], state: 'Missing' }, { id: 2, name: 'web', commits: [], state: 'Stale' }, { id: 3, name: 'old', commits: [], state: 'Stale' }]);
            var p = P.create({ speed: 4 }); P.open(p, unread, {});
            var after = T.capture(state, { model: unread, playback: p, visible: true }), none = T.capture(state, { model: gmOf([]), layout: L.create(gmOf([]), null) });
            """);

        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("gmJson(after)"));
        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("gmJson(none)"));
        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("gmJson(state)"));
    }

    /// <summary>Until 2026-12-27 a folder of the map could show files that no commit touched, and those folders were stored.</summary>
    [Fact]
    public void A_state_with_folders_that_were_opened_on_the_map_is_read_and_written_without_them()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(); T.save(gmReopen(storage), gmFull(), 1);
            var raw = JSON.parse(storage.getItem(KEY)); raw.expanded = [[1, 'src'], [2, '']]; storage.setItem(KEY, JSON.stringify(raw));
            var store = gmReopen(storage), damaged = store.damaged.length, before = gmJson(store.state), saved = T.save(store, store.state, 2).saved, after = gmReopen(storage);
            """);

        Assert.True(scripts.Is("damaged === 0 && saved && after.damaged.length === 0 && !('expanded' in JSON.parse(storage.getItem(KEY)))"));
        Assert.Equal(scripts.Text("gmJson(gmFull())"), scripts.Text("before"));
        Assert.Equal(scripts.Text("before"), scripts.Text("gmJson(after.state)"));
    }

    [Fact]
    public void Reset_layout_clears_pins_and_camera_and_nothing_of_the_timeline()
    {
        var scripts = Scripts().Run("""
            var storage = gmStorage(), store = gmReopen(storage); T.save(store, gmFull(), 1); T.save(store, T.resetLayout(gmFull()), 2);
            var expected = gmFull(); expected.layout = null; expected.camera = null;
            var found = gmReopen(storage).state;
            """);

        Assert.Equal(scripts.Text("gmJson(expected)"), scripts.Text("gmJson(found)"));
    }

    [Fact]
    public void The_view_is_the_one_the_camera_goes_to()
    {
        var scripts = Scripts().Run("""
            var model = gmOf(gmTwo(['a1'], ['b1'])), layout = L.create(model, null), c = C.create({ width: 800, height: 600 }), none = T.capture(T.empty(), { model: model, camera: c });
            C.setWorld(c, L.boundsOf(layout), 0); C.focus(c, { left: 10, top: 10, right: 20, bottom: 20 }, 0); C.update(c, 1);
            var state = T.capture(T.empty(), { model: model, camera: c }); for (var i = 1; C.isMoving(c); i++) C.update(c, 100 * i);
            """);

        Assert.True(scripts.Is("none.camera === null && !state.followCamera && gmJson(state.camera) === gmJson({ cx: c.view.cx, cy: c.view.cy, k: c.view.k })"));
    }

    /// <summary>Now is there whatever became of the commits, so it opens without a notice, and with the choice for Live.</summary>
    [Theory]
    [InlineData("P.pause(p);", "gmTwo(['a1', 'a2', 'a3'], ['b1'])", "{\"live\":false,\"unseen\":[3]} null Paused 4 true")]
    [InlineData("P.pause(p);", "gmTwo(['x1'], ['y1'])", "{\"live\":false,\"unseen\":[]} null Paused 2 true")]
    [InlineData("P.previous(p);", "gmTwo(['a1', 'a2', 'a3'], ['b1'])", "{\"position\":3,\"unseen\":[3]} null Paused 3 false")]
    [InlineData("P.pause(p); P.previous(p);", "gmTwo(['a1', 'a2', 'a3'], ['b1'])", "{\"position\":3,\"unseen\":[3]} null Paused 3 false")] // the choice is kept at Now only
    public void The_stop_is_the_same_after_a_reload(string act, string next, string expected)
    {
        var scripts = Scripts().Run($$"""
            var model = gmOf(gmTwo(['a1', 'a2'], ['b1'])), next = gmOf({{next}}), first = T.begin(T.empty(), model), p = P.create({}); P.open(p, model, {}); {{act}}
            var left = T.decode(T.encode(T.capture(first.state, { model: model, playback: p, visible: true }))).state, start = T.begin(left, next), q = P.create({}); P.open(q, next, start.how);
            """);
        Assert.Equal(expected, scripts.Text("gmJson(start.how) + ' ' + start.notice + ' ' + gmState(q) + ' ' + P.arrived(q)"));
        Assert.Equal(act == "P.pause(p);" ? "false" : "true", scripts.Text("String(P.status(q).live)"));
    }
}
