namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The data of Branch Activity in the browser (<c>activity-model.js</c>), held to the rules of the App by the golden fixtures.</summary>
public sealed class ActivityModelScriptTests
{
    public static TheoryData<string, string> FixturesAndOrders
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var name in GoldenFixtureTests.Names)
            {
                foreach (var order in new[] { "paths first", "chunks first", "backwards", "mixed and twice" })
                    data.Add(name, order);
            }

            return data;
        }
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "BranchActivity", $"{name}.json"));

    [Theory]
    [MemberData(nameof(FixturesAndOrders))]
    public void Every_state_and_every_jump_of_the_fixtures_is_the_one_of_the_App(string name, string order)
    {
        var scripts = new ActivityScripts().With("file", Fixture(name)).Run($$"""
            var pieces = file.pathPages.map(function (p) { return [M.addPathPage, p]; }).concat(file.chunks.map(function (c) { return [M.addChunk, c]; }));
            var order = '{{order}}';
            if (order === 'chunks first') pieces = file.chunks.map(function (c) { return [M.addChunk, c]; }).concat(file.pathPages.map(function (p) { return [M.addPathPage, p]; }));
            if (order === 'backwards') pieces.reverse();
            if (order === 'mixed and twice') pieces = pieces.filter(function (_, i) { return i % 2 === 1; }).concat(pieces);
            function stateAt(model, step) {
                var paths = [];
                for (var id = model.repoCount; id < model.rowEnd; id++) {
                    if (model.net[id] === 0) continue;
                    var repo = model.repoOf[id];
                    paths.push({ repo: repo, row: id - model.firstNode[repo], path: M.pathOf(model, id), net: model.net[id], count: model.count[id], intensity: M.intensity(model.count[id]), lineage: model.lineage[id] });
                }
                return { step: step, vector: Array.from(model.vector), paths: paths };
            }
            function differences(interval) {
                var model = M.create(file.manifest, { checkpointInterval: interval }), wrong = [];
                pieces.forEach(function (p) { p[0](model, p[1]); });
                if (!M.isComplete(model)) return ['not complete'];
                file.states.map(function (s) { return s.step; }).concat(file.seeks).forEach(function (step) {
                    M.seek(model, step);
                    if (JSON.stringify(stateAt(model, step)) !== JSON.stringify(file.states[step])) wrong.push(interval + ': ' + step);
                });
                return wrong;
            }
            """);

        Assert.Empty(scripts.Get<string[]>("differences(1).concat(differences(4), differences(256))"));
        Assert.True(scripts.Number("file.seeks.length") > scripts.Number("file.states.length"));
    }

    [Fact]
    public void A_piece_of_another_generation_is_refused_and_changes_nothing()
    {
        var scripts = new ActivityScripts().Run("""
            var data = gmData('new', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A src/a.txt'] }] }]);
            var old = gmData('old', [{ id: 1, name: 'api', commits: [{ sha: 'b', at: 1, files: ['A lib/b.txt'] }] }]);
            var model = M.create(data.manifest);
            var side = { schemaVersion: 1, projectionGeneration: 'old', repositoryId: 1, mergeSha: 'a', commits: [{ sha: 's' }], nextOffset: null };
            var answers = [M.addPathPage(model, old.pathPages[0]), M.addChunk(model, old.chunks[0]), M.addSideCommits(model, side, 0)];
            """);

        Assert.Equal(["refused", "refused", "refused"], scripts.Get<string[]>("answers"));
        Assert.False(scripts.Is("M.pathsReady(model)"));
        Assert.Equal(0, scripts.Number("model.loadedSteps + M.sideCommits(model, 1, 'a').commits.length"));
        Assert.Equal(["taken", "taken", "repeated"], scripts.Get<string[]>("[M.addPathPage(model, data.pathPages[0]), M.addChunk(model, data.chunks[0]), M.addChunk(model, data.chunks[0])]"));
        Assert.Equal("src/a.txt", scripts.Text("M.pathOf(model, 2)"));
    }

    [Theory]
    [InlineData("data.manifest.schemaVersion = 2")]
    [InlineData("data.chunks[0].events.pathIndex[0] = 99")]
    [InlineData("data.chunks[0].events.netAfter[0] = 6")]
    [InlineData("data.pathPages[0].sections[0].parentIndex[0] = 5")]
    [InlineData("data.pathPages[0].schemaVersion = 2")]
    public void Data_that_does_not_fit_together_is_an_error_and_not_a_wrong_picture(string damage)
    {
        var scripts = new ActivityScripts().Run($"var data = gmData('g', [{{ id: 1, name: 'api', commits: [{{ sha: 'a', at: 1, files: ['A src/a.txt'] }}] }}]); {damage};");

        Assert.ThrowsAny<Exception>(() => scripts.Run("gmModel(data)"));
    }

    [Fact]
    public void A_step_is_shown_only_when_all_its_events_have_arrived()
    {
        var scripts = new ActivityScripts().Run("""
            var data = gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A 1', 'A 2', 'A 3', 'A 4', 'A 5'] }, { sha: 'b', at: 2, files: ['M 1'] }] }], 2);
            var model = M.create(data.manifest), seen = [];
            M.addPathPage(model, data.pathPages[0]);
            [2, 0, 1, 3].filter(function (c) { return c < data.chunks.length; }).forEach(function (c) { M.addChunk(model, data.chunks[c]); seen.push([model.loadedSteps, M.seek(model, 2), model.net.filter(function (n) { return n > 0; }).length]); });
            """);

        Assert.Equal(3, scripts.Number("data.chunks.length"));
        Assert.Equal([[0, 0, 0], [0, 0, 0], [2, 2, 5]], scripts.Get<int[][]>("seen"));
    }

    [Fact]
    public void Folders_and_repositories_have_the_sums_of_their_files_at_every_position()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', gmWorkspace(4, 12, 9)), { checkpointInterval: 8 });
            function wrong() {
                var totals = new Int32Array(model.nodeCount * M.NETS), events = new Int32Array(model.nodeCount), bad = 0;
                for (var id = model.repoCount; id < model.nodeCount; id++) for (var p = model.parent[id]; p >= 0; p = model.parent[p]) { if (model.net[id]) totals[p * M.NETS + model.net[id]]++; events[p] += model.count[id]; }
                totals.forEach(function (v, i) { if (v !== model.totals[i]) bad++; });
                events.forEach(function (v, i) { if (v !== model.events[i]) bad++; });
                return bad;
            }
            var random = gmRandom(3), found = 0, checked = 0;
            for (var i = 0; i <= model.stepCount; i++) { M.seek(model, i); found += wrong(); checked++; }
            for (i = 0; i < 40; i++) { M.seek(model, Math.floor(random() * (model.stepCount + 1))); found += wrong(); checked++; }
            """);

        Assert.Equal(0, scripts.Number("found"));
        Assert.Equal(89, scripts.Number("checked"));
        Assert.True(scripts.Number("(M.seek(model, model.stepCount), M.touchedIn(model, 0))") > 20);
    }

    [Fact]
    public void A_position_is_found_again_by_repository_and_commit()
    {
        // The new commit of web has an older time than what the person looked at, so it lands before it.
        var scripts = new ActivityScripts().Run("""
            function api(shas) { return { id: 1, name: 'api', commits: shas.map(function (s, i) { return { sha: s, at: 10 * (i + 1), files: ['M a.txt'] }; }) }; }
            function web(commits) { return { id: 2, name: 'web', commits: commits.map(function (c) { return { sha: c[0], at: c[1], files: ['M w.txt'] }; }) }; }
            var before = gmModel(gmData('1', [api(['a1', 'a2', 'a3']), web([['w1', 5]])]));
            function at(repositories, position) {
                var model = gmModel(gmData('2', repositories)), m = M.mapPosition(model, before, position);
                return { position: m.position, exact: m.exact, last: m.position ? model.stepSha[m.position - 1] : null, added: m.added.map(function (s) { return model.stepSha[s]; }), removed: m.removed.map(function (s) { return before.stepSha[s]; }) };
            }
            """);

        Assert.Equal(["w1", "a1", "a2", "a3"], scripts.Get<string[]>("before.stepSha"));
        void Expect(string repositories, int position, int mapped, bool exact, string? last, string[] added, string[] removed)
        {
            var found = scripts.Get<Mapped>($"at({repositories}, {position})");
            Assert.Equal((mapped, exact, last), (found.Position, found.Exact, found.Last));
            Assert.Equal(added, found.Added);
            Assert.Equal(removed, found.Removed);
        }

        Expect("[api(['a1', 'a2', 'a3']), web([['w1', 5], ['w2', 15]])]", 3, 4, true, "a2", ["w2"], []);
        Expect("[api(['a1', 'a2', 'a3']), web([['w1', 5], ['w2', 15]])]", 2, 2, true, "a1", ["w2"], []);
        Expect("[api(['a1', 'a2', 'a3', 'a4']), web([['w1', 5]])]", 4, 4, true, "a3", ["a4"], []);
        Expect("[api(['a1', 'b2', 'b3']), web([['w1', 5]])]", 4, 2, false, "a1", ["b2", "b3"], ["a2", "a3"]);
        Expect("[web([['w1', 5]])]", 3, 1, false, "w1", [], ["a1", "a2", "a3"]);
        Expect("[api(['x1'])]", 4, 0, false, null, ["x1"], ["w1", "a1", "a2", "a3"]);
        Expect("[api(['a1', 'a2', 'a3']), web([['w1', 5]])]", 0, 0, true, null, [], []);
        // The same SHA in another repository is another step.
        Expect("[api(['a1', 'a2', 'a3']), { id: 3, name: 'web', commits: [{ sha: 'w1', at: 5, files: ['M w.txt'] }] }]", 1, 0, false, null, ["w1"], ["w1"]);
    }

    private sealed record Mapped(int Position, bool Exact, string? Last, string[] Added, string[] Removed);

    [Fact]
    public void A_file_keeps_its_history_across_renames_and_leaves_a_tombstone()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [
                { sha: '1', at: 1, files: ['A a.txt'] }, { sha: '2', at: 2, files: ['R a.txt > b.txt'] }, { sha: '3', at: 3, files: ['R b.txt > dir/c.txt'] },
                { sha: '4', at: 4, files: ['C dir/c.txt > copy.txt'] }, { sha: '5', at: 5, files: ['M dir/c.txt', 'A a.txt'] }] }]));
            function history(path) { return M.fileHistory(model, M.nodeAt(model, 1, path)).map(function (h) { return model.stepSha[h.step] + ' ' + M.pathOf(model, h.node); }).join(', '); }
            function net(path) { return model.net[M.nodeAt(model, 1, path)]; }
            """);

        scripts.Run("M.seek(model, 4);");
        Assert.Equal("1 a.txt, 2 b.txt, 3 dir/c.txt", scripts.Text("history('dir/c.txt')"));
        Assert.Equal("1 a.txt, 2 b.txt, 3 dir/c.txt", scripts.Text("history('a.txt')"));
        Assert.Equal("4 copy.txt", scripts.Text("history('copy.txt')"));
        Assert.Equal([5, 5, 1, 1], scripts.Get<int[]>("['a.txt', 'b.txt', 'dir/c.txt', 'copy.txt'].map(net)"));
        scripts.Run("M.seek(model, 5);");
        Assert.Equal("5 a.txt", scripts.Text("history('a.txt')"));
        Assert.Equal("1 a.txt, 2 b.txt, 3 dir/c.txt, 5 dir/c.txt", scripts.Text("history('dir/c.txt')"));
    }

    [Fact]
    public void Hostile_names_are_only_names()
    {
        var scripts = new ActivityScripts().Run("""
            var names = ['__proto__', 'constructor', 'toString', 'hasOwnProperty/__proto__', 'README.md', 'readme.md', 'Src/a.txt', 'src/a.txt',
                '<img src=x onerror=alert(1)>', '\u202Egnp.exe', 'line\nbreak', 'x'.repeat(5000), '\u05D0\u05D1.txt', '-1'];
            var model = gmModel(gmData('g', [{ id: 1, name: '__proto__', commits: [{ sha: 'constructor', at: 1, by: '__proto__', files: names.map(function (n) { return 'A ' + n; }) }] }, { id: 2, name: 'constructor' }]));
            M.seek(model, 1);
            var nodes = names.map(function (n) { return M.nodeAt(model, 1, n); });
            """);

        Assert.Equal(14, scripts.Number("new Set(nodes).size"));
        Assert.True(scripts.Is("names.every(function (n, i) { return nodes[i] > 1 && M.pathOf(model, nodes[i]) === n && model.net[nodes[i]] === 1; })"));
        Assert.Equal(-1, scripts.Number("M.nodeAt(model, 1, 'valueOf')"));
        Assert.Equal(-1, scripts.Number("M.nodeAt(model, 2, '__proto__')"));
        Assert.Equal(["repository", "file", "file", "author"], scripts.Get<string[]>("M.search(model, '__PROTO__', 10).items.map(function (i) { return i.kind; })"));
        Assert.True(scripts.Is("({}).polluted === undefined && Object.keys(Object.prototype).length === 0"));
    }

    [Fact]
    public void Search_finds_repositories_folders_files_commits_and_authors()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [
                { id: 1, name: 'Api', commits: [{ sha: 'abcdef12', at: 1, by: 'Ada Reader', subject: 'Teach the reader to wait', files: ['A src/Reader/Reader.cs', 'A src/Reader/Other.cs', 'A docs/reader.md'] }] },
                { id: 2, name: 'Web.Reader', commits: [{ sha: 'ff001122', at: 2, by: 'Grace', subject: 'Something else', files: ['A src/page.js'] }] }]));
            function find(text, limit) {
                return M.search(model, text, limit || 50).items.map(function (i) {
                    return i.kind + ' ' + (i.kind === 'commit' ? model.stepSha[i.step] : i.kind === 'author' ? model.authors[i.author] : (model.name[i.repository] + '/' + M.pathOf(model, i.node)));
                });
            }
            """);

        Assert.Equal(["repository Web.Reader/", "folder Api/src/Reader", "file Api/src/Reader/Reader.cs", "file Api/docs/reader.md", "commit abcdef12", "author Ada Reader"], scripts.Get<string[]>("find('READER')"));
        Assert.Equal(["file Web.Reader/src/page.js"], scripts.Get<string[]>("find('web page')"));
        Assert.Equal(["file Api/src/Reader/Other.cs"], scripts.Get<string[]>("find('reader/oth')"));
        Assert.Equal(["commit ff001122"], scripts.Get<string[]>("find('ff0011')"));
        Assert.Equal(["commit abcdef12"], scripts.Get<string[]>("find('teach ada')"));
        Assert.Empty(scripts.Get<string[]>("find('  ')"));
        Assert.Empty(scripts.Get<string[]>("find('reader nothing')"));
        Assert.Equal([2, 6, 4], scripts.Get<int[]>("(function (r) { return [r.items.length, r.total, r.nodes.length]; })(M.search(model, 'reader', 2))"));
    }

    [Fact]
    public void Pages_of_side_commits_can_come_in_any_order()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 7, name: 'api', commits: [{ sha: 'm', at: 1, files: ['M a'] }] }]));
            function page(shas, next) { return { schemaVersion: 1, projectionGeneration: 'g', repositoryId: 7, mergeSha: 'm', nextOffset: next, commits: shas.map(function (s) { return { sha: s }; }) }; }
            function known() { var s = M.sideCommits(model, 7, 'm'); return s.commits.map(function (c) { return c.sha; }).join('') + ' ' + s.nextOffset; }
            var seen = [known()];
            M.addSideCommits(model, page(['c'], null), 2); seen.push(known());
            M.addSideCommits(model, page(['a', 'b'], 2), 0); seen.push(known());
            seen.push(M.addSideCommits(model, page(['a', 'b'], 2), 0));
            """);

        Assert.Equal([" 0", " 0", "abc null", "repeated"], scripts.Get<string[]>("seen"));
    }

    [Fact]
    public void An_opened_folder_adds_its_untouched_entries_once()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['M src/a.txt'] }] }, { id: 2, name: 'empty' }]));
            M.seek(model, 1);
            function tree(repository, folder, entries) { return { schemaVersion: 1, repositoryId: repository, sha: 'a', folder: folder, nextOffset: null, entries: entries.map(function (e) { return { name: e[0], kind: e[1] }; }) }; }
            var first = M.addTreePage(model, tree(1, 'src', [['a.txt', 'File'], ['b.txt', 'File'], ['lib', 'Folder']]));
            var again = M.addTreePage(model, tree(1, 'src', [['b.txt', 'File']])), deeper = M.addTreePage(model, tree(1, 'src/lib', [['c.txt', 'File']]));
            var other = M.addTreePage(model, tree(2, '', [['readme.md', 'File']])), unknown = M.addTreePage(model, tree(9, '', [['x', 'File']]));
            """);

        Assert.Equal([2, 0, 1, 1, 0], scripts.Get<int[]>("[first, again, deeper, other, unknown].map(function (a) { return a.length; })"));
        Assert.Equal("src/lib/c.txt", scripts.Text("M.pathOf(model, deeper[0])"));
        Assert.Equal(1, scripts.Number("M.touchedIn(model, 0)"));
        Assert.Equal(0, scripts.Number("(M.seek(model, 0), M.touchedIn(model, 0))"));
        Assert.Equal(1, scripts.Number("(M.seek(model, 1), M.touchedIn(model, 0) + M.touchedIn(model, 1))"));
        Assert.Equal(1, scripts.Number("M.search(model, 'c.txt', 5).total"));
    }

    [Fact]
    public void Heat_has_five_steps_from_the_number_of_events()
    {
        var scripts = new ActivityScripts();

        Assert.Equal([0, 1, 2, 2, 3, 3, 4, 4], scripts.Get<int[]>("[0, 1, 2, 3, 4, 7, 8, 500].map(M.intensity)"));
        Assert.Equal([0, 1, 1, 2, 2, 3, 3, 4], scripts.Get<int[]>("[0, 1, 3, 4, 15, 16, 63, 64].map(M.groupIntensity)"));
    }

    [Fact]
    public void A_folder_cannot_be_opened_before_the_paths_are_there()
    {
        var scripts = new ActivityScripts().Run("""
            var data = gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['M src/a.txt'] }] }]), model = M.create(data.manifest), said = '';
            var page = { schemaVersion: 1, repositoryId: 1, sha: 'a', folder: '', nextOffset: null, entries: [{ name: 'src', kind: 'Folder' }, { name: 'b.txt', kind: 'File' }] };
            try { M.addTreePage(model, page); } catch (error) { said = error.message; }
            var nodes = model.nodeCount;
            M.addPathPage(model, data.pathPages[0]); M.addChunk(model, data.chunks[0]);
            var added = M.addTreePage(model, page);
            """);

        Assert.Contains("paths", scripts.Text("said"));
        Assert.Equal(3, scripts.Number("nodes"));
        Assert.Equal(["b.txt"], scripts.Get<string[]>("added.map(function (n) { return M.pathOf(model, n); })"));
        Assert.True(scripts.Is("M.isComplete(model) && M.problem(model) === null"));
    }

    [Fact]
    public void A_search_before_the_paths_arrive_does_not_hide_them_later()
    {
        var scripts = new ActivityScripts().Run("""
            var data = gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['M src/a.txt'] }] }]), model = M.create(data.manifest);
            M.addChunk(model, data.chunks[0]);
            var before = M.search(model, 'a.txt', 5).total;
            M.addPathPage(model, data.pathPages[0]);
            """);

        Assert.Equal([0, 1], scripts.Get<int[]>("[before, M.search(model, 'a.txt', 5).total]"));
    }

    [Fact]
    public void A_position_is_mapped_only_when_all_commits_are_known()
    {
        var scripts = new ActivityScripts().Run("""
            function made(g, shas) { return gmData(g, [{ id: 1, name: 'api', commits: shas.map(function (s, i) { return { sha: s, at: i, files: ['M a', 'M b'] }; }) }], 2); }
            var before = gmModel(made('1', ['a', 'b', 'c'])), data = made('2', ['a', 'b', 'c', 'd']), model = M.create(data.manifest);
            M.addChunk(model, data.chunks[0]);
            var early = M.mapPosition(model, before, 3), last = made('1', ['a', 'b', 'c']), part = M.create(last.manifest);
            data.chunks.forEach(function (c) { M.addChunk(model, c); });
            M.addChunk(part, last.chunks[0]);
            var late = M.mapPosition(model, before, 3), fromPart = M.mapPosition(model, part, 1);
            """);

        Assert.Equal("{\"ready\":false,\"position\":0,\"exact\":false,\"added\":[],\"removed\":[]}", scripts.Text("JSON.stringify(early)"));
        Assert.Equal("{\"ready\":true,\"position\":3,\"exact\":true,\"added\":[3],\"removed\":[]}", scripts.Text("JSON.stringify(late)"));
        // Nobody knows which commits are new for a person who never saw all of the old ones.
        Assert.Equal("{\"ready\":true,\"position\":1,\"exact\":true,\"added\":[],\"removed\":[]}", scripts.Text("JSON.stringify(fromPart)"));
    }

    [Theory]
    [InlineData("chunk.steps.subject.pop()")]
    [InlineData("chunk.steps.time.push(1)")]
    [InlineData("chunk.events.kind.pop()")]
    [InlineData("chunk.events.fromPathIndex.push(-1)")]
    [InlineData("delete chunk.steps.flags")]
    [InlineData("chunk.events = null")]
    [InlineData("chunk.events.kind[0] = 7")]
    [InlineData("chunk.events.kind[0] = 0")]
    [InlineData("chunk.events.kind[0] = 1.5")]
    [InlineData("chunk.events.pathIndex[0] = 0.5")]
    [InlineData("chunk.events.fromPathIndex[0] = 40")]
    [InlineData("chunk.steps.authorIndex[1] = 1")]
    [InlineData("chunk.steps.authorIndex[1] = -1")]
    [InlineData("chunk.steps.eventCount[1] = 5")]
    [InlineData("chunk.steps.eventCount[0] = -1")]
    [InlineData("page.sections[0].name.pop()")]
    [InlineData("page.sections[0].parentIndex.push(-1)")]
    [InlineData("page.sections[0].name[0] = null")]
    [InlineData("page.sections[0].repoIndex = 3")]
    [InlineData("page.sections = {}")]
    public void After_a_damaged_piece_the_model_says_that_it_cannot_be_used(string damage)
    {
        var scripts = new ActivityScripts().Run($$"""
            var data = gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A src/a.txt'] }, { sha: 'b', at: 2, files: ['M src/a.txt'] }] }]), other = gmData('old', []);
            var page = data.pathPages[0], chunk = data.chunks[0], model = M.create(data.manifest), good = gmCopy(data), said = [];
            function tell(action) { try { action(); said.push('nothing'); } catch (error) { said.push(error.message); } }
            {{damage}};
            tell(function () { M.addPathPage(model, page); M.addChunk(model, chunk); });
            tell(function () { M.addPathPage(model, good.pathPages[0]); });
            tell(function () { M.addChunk(model, good.chunks[0]); });
            tell(function () { M.seek(model, 1); });
            """);

        var said = scripts.Get<string[]>("said");
        Assert.StartsWith("The activity data does not fit together", said[0]);
        Assert.All(said, message => Assert.Equal(said[0], message));
        Assert.Equal(said[0], scripts.Text("M.problem(model)"));
        Assert.Equal([false, false], scripts.Get<bool[]>("[M.isComplete(model), M.pathsReady(model)]"));
        Assert.True(scripts.Is("M.isComplete(gmModel(good)) && M.problem(gmModel(good)) === null"));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("undefined")]
    [InlineData("null")]
    [InlineData("'2'")]
    public void A_position_that_is_not_a_number_is_refused(string target)
    {
        var scripts = new ActivityScripts().Run("var model = gmModel(gmData('g', gmWorkspace(1, 4, 3))); M.seek(model, 3);");

        Assert.ThrowsAny<Exception>(() => scripts.Run($"M.seek(model, {target})"));
        Assert.Equal(3, scripts.Number("model.position"));
        Assert.Equal([4, 0], scripts.Get<int[]>("[M.seek(model, Infinity), M.seek(model, -Infinity)]"));
    }

    [Fact]
    public void A_file_remembers_that_it_was_renamed_copied_or_got_another_type()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [
                { sha: '1', at: 1, files: ['A a', 'M t', 'M plain'] }, { sha: '2', at: 2, files: ['R a > b', 'T t', 'C plain > c'] }, { sha: '3', at: 3, files: ['M b', 'M t', 'M c'] },
                { sha: '4', at: 4, files: ['R b > d', 'D c', 'A a'] }] }]), { checkpointInterval: 2 });
            function signs(step) { M.seek(model, step); return ['a', 'b', 'c', 'd', 't', 'plain'].map(function (p) { return M.SIGNS[model.sign[M.nodeAt(model, 1, p)]]; }).join(); }
            """);

        Assert.Equal(["none,none,none,none,none,none", "none,renamed,copied,none,type-changed,none", "none,renamed,copied,none,type-changed,none", "none,none,none,renamed,type-changed,none"], scripts.Get<string[]>("[1, 2, 3, 4].map(signs)"));
        Assert.Equal("none,renamed,copied,none,type-changed,none", scripts.Text("signs(3)"));
        Assert.Equal("none,none,none,none,none,none", scripts.Text("signs(0)"));
    }

    [Theory]
    [InlineData("chunk.steps.time[0] = 'yesterday'")]
    [InlineData("chunk.steps.time[0] = 1.5")]
    [InlineData("chunk.steps.committedAt[1] = {}")]
    [InlineData("chunk.steps.committedAt[1] = NaN")]
    [InlineData("chunk.steps.flags[0] = 'x'")]
    [InlineData("chunk.steps.flags[0] = 256")]
    [InlineData("chunk.steps.groupId[1] = null")]
    [InlineData("chunk.steps.groupId[1] = -1")]
    [InlineData("chunk.steps.sideCount[0] = 0.5")]
    [InlineData("chunk.steps.sideCount[0] = -1")]
    [InlineData("chunk.authors[0] = null")]
    [InlineData("chunk.authors[0] = 5")]
    [InlineData("chunk.steps.spineIndex[1] = 3")]
    [InlineData("chunk.steps.spineIndex[1] = 1")]
    [InlineData("chunk.steps.spineIndex[0] = 2; chunk.steps.spineIndex[1] = 1")]
    public void Every_column_of_a_step_has_to_be_what_it_is_for(string damage)
    {
        var scripts = new ActivityScripts().Run($$"""
            var data = gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A src/a.txt'] }, { sha: 'b', at: 2, files: ['M src/a.txt'] }] }]), chunk = data.chunks[0], model = M.create(data.manifest), said = '';
            chunk.steps.committedAt[0] = null; chunk.steps.time[0] = null; // a commit without a date is right
            M.isComplete(gmModel(data)) || said.fail();
            {{damage}};
            M.addPathPage(model, data.pathPages[0]);
            try { M.addChunk(model, chunk); } catch (error) { said = error.message; }
            """);

        Assert.StartsWith("The activity data does not fit together", scripts.Text("said"));
        Assert.Equal(scripts.Text("said"), scripts.Text("M.problem(model)"));
    }

    [Fact]
    public void A_tree_page_of_another_generation_changes_nothing()
    {
        var scripts = new ActivityScripts().Run("""
            var model = gmModel(gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A src/a.txt'] }] }])), revision = model.revision;
            function page(more) { return Object.assign({ schemaVersion: 1, repositoryId: 1, sha: 'a', folder: '', nextOffset: null, entries: [{ name: 'b.txt', kind: 'File' }] }, more); }
            var old = M.addTreePage(model, page({ projectionGeneration: 'old' })), same = model.revision === revision, nodes = model.nodeCount, now = M.addTreePage(model, page({ projectionGeneration: 'g' })), none = M.addTreePage(model, page({}));
            """);

        Assert.Equal([0, 1, 0], scripts.Get<int[]>("[old.length, now.length, none.length]"));
        Assert.True(scripts.Is("same && nodes === 3 && M.problem(model) === null"));
    }

    [Theory]
    [InlineData("data.pathPages[0].sections[0] = null")]
    [InlineData("data.pathPages[0].sections = [undefined]")]
    [InlineData("data.pathPages[0].sections[0] = 5")]
    public void Paths_that_are_missing_are_data_that_does_not_fit_together(string damage)
    {
        var scripts = new ActivityScripts().Run($$"""
            var data = gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A src/a.txt'] }] }]), said = '';
            {{damage}};
            try { M.addPathPage(M.create(data.manifest), data.pathPages[0]); } catch (error) { said = error.message; }
            """);

        Assert.StartsWith("The activity data does not fit together", scripts.Text("said"));
    }

    [Fact]
    public void A_manifest_with_paths_and_no_page_for_them_is_refused()
    {
        var scripts = new ActivityScripts().Run("""
            var data = gmData('g', [{ id: 1, name: 'api', commits: [{ sha: 'a', at: 1, files: ['A src/a.txt'] }] }]), said = '';
            data.manifest.pathPageCount = 0;
            try { M.create(data.manifest); } catch (error) { said = error.message; }
            """);

        Assert.StartsWith("The activity data does not fit together", scripts.Text("said"));
    }

    [Fact]
    public void Data_without_any_path_needs_no_page()
    {
        Assert.True(new ActivityScripts().Is("(function () { var data = gmData('g', [{ id: 1, name: 'api', commits: [] }]); data.manifest.pathPageCount = 0; return M.pathsReady(M.create(data.manifest)); })()"));
    }
}
