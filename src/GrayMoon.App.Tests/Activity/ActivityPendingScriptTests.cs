using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// Uncommitted files: what is kept of the status and the lists (<c>activity-state.js</c>), what of it is shown with a history that can be older or newer
/// (<c>activity-model.js</c>), and how the lists are asked for (<c>activity-host.js</c>).
/// </summary>
public sealed class ActivityPendingScriptTests
{
    private static ActivityScripts Scripts() => PlaybackScripts.Create()
        .Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-state.js")))
        .Run("var T = window.grayMoonActivity.state;")
        .Run(Lists)
        .Run(Helpers);

    /// <summary>A list as the App sends it: 'M+ src/a.txt' is staged, 'M! a' in conflict, 'R+ old > new' a staged rename.</summary>
    private const string Lists = """
        function gmPending(repositoryId, version, headSha, files, contextId) {
            return { contextId: contextId || 1, repositoryId: repositoryId, state: 'Known', version: String(version), headSha: headSha, count: files.length, entries: files.map(function (f) {
                var mark = f.slice(1, f.indexOf(' ')), names = f.slice(f.indexOf(' ') + 1).split(' > ');
                return { path: names[names.length - 1], oldPath: names.length > 1 ? names[0] : null, kind: f[0], isStaged: mark === '+', isChanged: mark !== '+', isConflicted: mark === '!' };
            }) };
        }
        /** The answer without a list. */
        function gmNoList(repositoryId, version, state, count) { return { contextId: 1, repositoryId: repositoryId, state: state, version: version === null ? null : String(version), headSha: null, count: count, entries: null }; }
        """;

    private const string Helpers = """
        function gmKnown(version, count) { return { repositoryId: 1, count: count === undefined ? 1 : count, state: 'Known', version: String(version) }; }
        // The history of repository 1 after the start `base`: 'c1: A src/a.txt, M b.txt'. `more` goes over its row in the manifest.
        function gmHistory(commits, more) {
            var data = gmData('g' + commits.length + Math.random(), [{ id: 1, name: 'api', commits: commits.map(function (c, i) { var cut = c.indexOf(': '); return { sha: c.slice(0, cut), at: 100 * i, files: c.slice(cut + 2).split(', ') }; }) }]);
            Object.assign(data.manifest.repositories[0], { anchorSha: 'base', tipSha: commits.length ? commits[commits.length - 1].split(':')[0] : 'base' }, more || {});
            return gmModel(data);
        }
        // One view: `status`, `list` and `history` can come in any order, and `show()` is what is drawn: kind, path, and the marks new, held.
        var kept, shown, history;
        function gmStart(commits) { kept = T.noPending(); shown = null; history = gmHistory(commits); }
        function look() { shown = M.pendingFiles(history, 1, kept.get(1), shown); return show(); }
        function show() {
            return Array.from(shown.files.values()).map(function (f) { return f.kind + ' ' + f.path + (f.node < 0 ? ' added' : '') + (f.isNew ? ' new' : '') + (f.isHeld ? ' held' : ''); }).join(', ') + ' | ' + shown.gone.join(', ');
        }
        function status(version, count, more) { kept = T.pendingStatus(kept, [Object.assign(gmKnown(version, count), more || {})]); return look(); }
        function list(version, head, files) { kept = T.takePending(kept, 1, gmPending(1, version, head, files)); return look(); }
        function commits(all, more) { history = gmHistory(all, more); return look(); }
        """;

    // What is kept.

    /// <summary>The list was on its way when the repository lost its checkout: it is about files that are not there any more.</summary>
    [Theory]
    [InlineData("TooMany")]
    [InlineData("NoCheckout")]
    public void A_list_that_comes_after_there_is_none_changes_nothing(string state)
    {
        var scripts = Scripts().Run($$"""
            kept = T.pendingStatus(T.noPending(), [gmKnown(5, 2)]); kept = T.askPending(kept, 1, BigInt(5));
            kept = T.pendingStatus(kept, [{ repositoryId: 1, count: null, state: '{{state}}', version: null }]);
            var before = kept; kept = T.takePending(kept, 1, gmPending(1, 5, 'c1', ['M one.txt', 'M two.txt']));
            """);
        Assert.True(scripts.Is("kept === before && kept.get(1).files === null"));
        Assert.Equal(state, scripts.Text("T.pendingState(kept.get(1))"));
    }

    [Fact]
    public void The_newest_list_counts_and_an_older_one_or_one_of_another_context_does_not()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(5);
            function paths() { return Array.from(kept.get(1).files.keys()).join() + ' ' + kept.get(1).version; }
            var log = [], before;
            kept = T.takePending(kept, 1, gmPending(1, 5, 'c1', ['M five.txt'])); log.push(paths());
            before = kept; kept = T.takePending(kept, 1, gmPending(1, 4, 'c1', ['M four.txt'])); log.push(paths() + ' ' + (kept === before));
            before = kept; kept = T.takePending(kept, 1, gmPending(1, 9, 'c1', ['M other.txt'], 2)); log.push(paths() + ' ' + (kept === before));
            before = kept; kept = T.takePending(kept, 1, gmPending(7, 9, 'c1', ['M gone.txt'])); log.push(paths() + ' ' + (kept === before));
            kept = T.takePending(kept, 1, gmPending(1, 6, 'c1', ['M six.txt', 'M seven.txt'])); log.push(paths());
            """);
        Assert.Equal(["five.txt 5", "five.txt 5 true", "five.txt 5 true", "five.txt 5 true", "six.txt,seven.txt 6"], scripts.Get<string[]>("log"));
    }

    [Fact]
    public void A_list_is_wanted_once_for_each_version_and_not_for_a_repository_without_changes()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']);
            var log = [], wants = function () { return T.wantedPending(kept).map(function (w) { return w.repositoryId + ':' + w.version; }).join(); };
            status(5, 0); log.push(wants());
            status(6, 2); log.push(wants());
            kept = T.askPending(kept, 1, BigInt(6)); log.push(wants());
            status(6, 2); log.push(wants());
            status(7, 2); log.push(wants());
            list(7, 'c1', ['M a.txt']); log.push(wants());
            // The last change is gone: the list says so, and which commit it is about.
            status(8, 0); log.push(wants());
            kept = T.pendingStatus(kept, [{ repositoryId: 1, count: null, state: 'Unknown', version: 9 }]); log.push(wants());
            // A status without a version has no list.
            kept = T.pendingStatus(kept, [{ repositoryId: 1, count: 3 }]); log.push(wants());
            """);
        Assert.Equal(["", "1:6", "", "", "1:7", "", "1:8", "", ""], scripts.Get<string[]>("log"));
    }

    [Fact]
    public void A_list_that_did_not_come_is_asked_for_again_with_the_next_status()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(5); list(5, 'c1', ['M a.txt']); status(6);
            var log = [], wants = function () { return T.wantedPending(kept).length + ' ' + T.pendingState(kept.get(1)); };
            kept = T.askPending(kept, 1, BigInt(6)); kept = T.pendingFailed(kept, 1, BigInt(6)); log.push(wants() + ' ' + look());
            status(6); log.push(wants());
            // The status went on in the meantime: the next request can already have what this one did not get.
            kept = T.askPending(kept, 1, BigInt(6)); status(7); kept = T.pendingFailed(kept, 1, BigInt(6)); log.push(wants());
            """);
        Assert.Equal(["0 Unknown M a.txt | ", "1 Known", "1 Known"], scripts.Get<string[]>("log"));
    }

    [Fact]
    public void Too_many_files_have_no_list_and_a_late_one_is_not_taken()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(5); list(5, 'c1', ['M a.txt', 'A new.txt']);
            var log = [];
            status(6, 2000, { state: 'TooMany' }); log.push(show() + ' ' + T.pendingState(kept.get(1)) + ' ' + kept.get(1).count + ' ' + T.wantedPending(kept).length);
            list(6, 'c1', ['M a.txt']); log.push(show());
            // The same version can be small enough when another repository became smaller.
            status(6, 1); log.push(T.wantedPending(kept).length + ' ' + list(6, 'c1', ['M a.txt']));
            """);
        Assert.Equal([" | new.txt TooMany 2000 0", " | ", "1 M a.txt | "], scripts.Get<string[]>("log"));
    }

    /// <summary>The number of files, or whether somebody can count them, can be another one when the App answers than it was in the status.</summary>
    [Fact]
    public void An_answer_without_a_list_says_what_is_known_now()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(5); list(5, 'c1', ['M a.txt']);
            var log = [];
            function answer(asked, version, state, count) { kept = T.askPending(kept, 1, BigInt(asked)); kept = T.takePending(kept, 1, gmNoList(1, version, state, count)); log.push(look() + ' ' + T.pendingState(kept.get(1)) + ' ' + kept.get(1).count + ' ' + T.wantedPending(kept).length); }
            status(6, 3); answer(6, 6, 'Unknown', null);
            status(6, 3); log.push(String(T.wantedPending(kept).length)); // the next status asks again, also for the same version
            answer(6, null, 'Unknown', null);
            status(7, 3); answer(7, 7, 'TooMany', 2000);
            // An answer to the last question, when the status has gone on.
            status(8, 1); kept = T.askPending(kept, 1, BigInt(8)); status(9, 1); answer(8, 8, 'Unknown', null);
            """);
        Assert.Equal(["M a.txt |  Unknown null 0", "1", "M a.txt |  Unknown null 0", " |  TooMany 2000 0", " |  Known 1 1"], scripts.Get<string[]>("log"));
    }

    /// <summary>The status can name a version before the database has it. Versions are numbers: 9 is before 10.</summary>
    [Fact]
    public void A_list_older_than_the_status_said_is_shown_and_asked_for_once_more_with_the_next_status()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']);
            var log = [], wants = function () { return T.wantedPending(kept).length + ' ' + T.pendingState(kept.get(1)); };
            status(10); kept = T.askPending(kept, 1, BigInt(10)); log.push(list(9, 'c1', ['M a.txt']) + wants());
            status(10); log.push(wants());
            kept = T.askPending(kept, 1, BigInt(10)); log.push(list(8, 'c1', ['M old.txt']) + wants()); // older than the one that is there
            status(10); kept = T.askPending(kept, 1, BigInt(10)); log.push(list(10, 'c1', ['M ten.txt']) + wants());
            status(10); log.push(wants());
            // Only the state changed: what is there is of this version.
            status(10, null, { state: 'Unknown' }); status(10); log.push(show() + wants());
            """);
        Assert.Equal(["M a.txt | 0 Known", "1 Known", "M a.txt | 0 Known", "M ten.txt added | 0 Known", "0 Known", "M ten.txt added | 0 Known"], scripts.Get<string[]>("log"));
    }

    [Theory]
    [InlineData("TooMany")]
    [InlineData("Unknown")]
    public void A_list_is_wanted_when_only_the_state_became_known(string state)
    {
        var scripts = Scripts().With("before", $"\"{state}\"").Run("gmStart(['c1: A a.txt']); status(5, 1, { state: before }); var log = [T.wantedPending(kept).length]; status(5, 1); log.push(T.wantedPending(kept).length);");
        Assert.Equal([0, 1], scripts.Get<double[]>("log"));
    }

    [Fact]
    public void An_unknown_status_keeps_the_last_list_until_the_next_one()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(5); list(5, 'c1', ['M a.txt']);
            var log = [];
            status(5, null, { state: 'Unknown' }); log.push(show() + T.pendingState(kept.get(1)));
            status(5, 1); log.push(show() + T.pendingState(kept.get(1)));
            kept = T.pendingStatus(kept, []); log.push(String(kept.size));
            """);
        Assert.Equal(["M a.txt | Unknown", "M a.txt | Known", "0"], scripts.Get<string[]>("log"));
    }

    /// <summary>The Worker takes its versions from the clock, in ticks: more than a number of JavaScript can tell apart.</summary>
    [Fact]
    public void Versions_are_told_apart_to_the_last_digit()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status('639000000000000001'); list('639000000000000001', 'c1', ['M a.txt']);
            var log = [];
            status('639000000000000002'); log.push(T.wantedPending(kept).map(function (w) { return String(w.version); }).join());
            log.push(list('639000000000000000', 'c1', ['M old.txt']));
            log.push(list('639000000000000002', 'c1', ['M a.txt', 'M b.txt']));
            // As a number it is another one already.
            kept = T.pendingStatus(kept, [{ repositoryId: 1, count: 1, state: 'Known', version: 639000000000000003 }]); log.push(T.pendingState(kept.get(1)));
            """);
        Assert.Equal(["639000000000000002", "M a.txt | ", "M a.txt, M b.txt added | ", "Unknown"], scripts.Get<string[]>("log"));
    }

    // What is shown.

    [Fact]
    public void Files_are_found_in_the_history_or_get_a_place()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A src/a.txt, D old.txt']); status(1);
            list(1, 'c1', ['M src/a.txt', 'A old.txt', 'M from-the-start.txt', 'A src/new.txt', 'M! src/both.txt', 'R+ src/a2.txt > src/b2.txt', 'D gone.txt', 'A gone2.txt', 'R+ gone2.txt > c2.txt', 'C+ src/a.txt > copy.txt']);
            var both = shown.files.get('src/both.txt'), renamed = shown.files.get('src/b2.txt');
            """);
        // A file that is deleted in the history was committed once, and one that the branch did not touch too.
        Assert.Equal(
            "M src/a.txt, A old.txt, M from-the-start.txt added, A src/new.txt added new, M src/both.txt added, R src/b2.txt added new, D src/a2.txt added, D gone.txt added, A gone2.txt added new, R c2.txt added new, C copy.txt added new | ",
            scripts.Text("show()"));
        Assert.True(scripts.Is("both.isConflicted && !both.isStaged && renamed.isStaged && !renamed.isChanged && renamed.from === 'src/a2.txt'"));
        Assert.True(scripts.Is("shown.files.get('src/a.txt').node === M.nodeAt(history, 1, 'src/a.txt')"));
    }

    [Fact]
    public void A_commit_that_arrives_before_its_status_takes_the_sign_away_at_once()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt, A b.txt']); status(1); list(1, 'c1', ['M a.txt', 'M b.txt', 'A new.txt', 'A other.txt']);
            var log = [show()];
            log.push(commits(['c1: A a.txt, A b.txt', 'c2: M a.txt, A new.txt']));
            status(2); log.push(list(2, 'c2', ['M b.txt', 'M new.txt', 'A other.txt']));
            """);
        Assert.Equal(
            ["M a.txt, M b.txt, A new.txt added new, A other.txt added new | ", "M b.txt, A other.txt added new | ", "M b.txt, M new.txt, A other.txt added new | "],
            scripts.Get<string[]>("log"));
    }

    [Fact]
    public void A_status_that_arrives_before_its_commit_keeps_the_new_file_until_the_history_has_it()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(1); list(1, 'c1', ['M a.txt', 'A new.txt', 'A discarded.txt', 'M from-the-start.txt']);
            var log = [];
            status(2, 0); log.push(list(2, 'c2', []));
            // Something else changed in between: the same files wait.
            log.push(look());
            log.push(commits(['c1: A a.txt', 'c2: M a.txt, A new.txt, M from-the-start.txt']));
            log.push(look());
            """);
        Assert.Equal(
        [
            "A new.txt added new held, A discarded.txt added new held, M from-the-start.txt added held | ",
            "A new.txt added new held, A discarded.txt added new held, M from-the-start.txt added held | ",
            " | discarded.txt",
            " | ",
        ], scripts.Get<string[]>("log"));
    }

    [Fact]
    public void Two_commits_while_the_history_is_behind_end_the_wait_with_the_last_one()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(1); list(1, 'c1', ['A one.txt', 'A two.txt']);
            var log = [];
            status(2, 1); log.push(list(2, 'c2', ['A two.txt']));
            status(3, 0); log.push(list(3, 'c3', []));
            log.push(commits(['c1: A a.txt', 'c2: A one.txt']));
            log.push(commits(['c1: A a.txt', 'c2: A one.txt', 'c3: A two.txt']));
            """);
        Assert.Equal(["A two.txt added new, A one.txt added new held | ", "A two.txt added new held, A one.txt added new held | ", "A two.txt added new held | ", " | "], scripts.Get<string[]>("log"));
    }

    [Fact]
    public void Nothing_is_worked_out_again_for_a_status_about_something_else()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(1); list(1, 'c1', ['A new.txt', 'M a.txt']); status(2); list(2, 'c1', ['M a.txt']); look();
            var before = shown, log = [];
            status(3); log.push(shown === before);
            list(3, 'c1', ['M a.txt']); log.push(shown === before);
            before = shown; commits(['c1: A a.txt', 'c2: M a.txt']); log.push(shown === before);
            before = shown; history.manifest.repositories[0] = Object.assign({}, history.manifest.repositories[0], { state: 'Failed' }); look(); log.push(shown === before);
            """);
        Assert.Equal([true, false, false, false], scripts.Get<bool[]>("log"));
    }

    [Fact]
    public void A_discarded_file_goes_at_once_when_the_history_is_up_to_date()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt']); status(1); list(1, 'c1', ['M a.txt', 'A new.txt', 'A stays.txt']); status(2);
            """);
        Assert.Equal("A stays.txt added new | new.txt", scripts.Text("list(2, 'c1', ['A stays.txt'])"));
    }

    [Theory]
    [InlineData("Failed", " | new.txt")]
    [InlineData("Deferred", " | new.txt")]
    [InlineData("Loading", "A new.txt added new held | ")]
    [InlineData("Stale", "A new.txt added new held | ")]
    public void Nothing_waits_for_a_history_that_does_not_come(string state, string expected)
    {
        var scripts = Scripts().Run("gmStart(['c1: A a.txt']); status(1); list(1, 'c1', ['A new.txt']); status(2, 0); list(2, 'c2', []);");
        Assert.Equal(expected, scripts.Text($"commits(['c1: A a.txt'], {{ state: '{state}' }})"));
    }

    [Fact]
    public void An_amended_commit_takes_the_sign_away_although_the_old_one_is_gone()
    {
        var scripts = Scripts().Run("""
            gmStart(['c1: A a.txt', 'c2: A b.txt']); status(1); list(1, 'c2', ['M a.txt', 'M b.txt', 'A new.txt']);
            var log = [commits(['c1: A a.txt', 'c2b: A b.txt, A new.txt'])];
            // Once more, still without a new list.
            log.push(commits(['c1: A a.txt', 'c2c: A b.txt, A new.txt', 'c3: M a.txt']));
            """);
        Assert.Equal(["M a.txt | ", " | "], scripts.Get<string[]>("log"));
    }

    [Theory]
    [InlineData("base", " | ")] // before the first commit of the branch
    [InlineData("c9", "M a.txt | ")] // the history does not have it yet
    public void A_list_about_a_commit_outside_the_branch_is_older_or_newer(string head, string expected)
    {
        var scripts = Scripts().Run("gmStart(['c1: M a.txt']); status(1);");
        Assert.Equal(expected, scripts.Text($"list(1, '{head}', ['M a.txt'])"));
    }

    [Fact]
    public void A_rename_that_is_newer_than_the_list_counts_for_both_paths()
    {
        var scripts = Scripts().Run("gmStart(['c1: A a.txt']); status(1); list(1, 'c1', ['M a.txt', 'A b.txt']);");
        Assert.Equal(" | ", scripts.Text("commits(['c1: A a.txt', 'c2: R a.txt > b.txt'])"));
    }

    // How the lists are asked for.

    private static HostScripts Host()
    {
        var host = new HostScripts();
        host.Run(Lists).Run("""
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; });
            var lists = {}, slow = false;
            server.change = function (url) {
                var id = /activity\/pending\/(\d+)$/.exec(url);
                return !id ? null : slow ? 'never' : lists[id[1]] ? { status: 200, body: lists[id[1]] } : { status: 404, body: {} };
            };
            function asked() { return server.asked.filter(function (u) { return u.indexOf('/pending/') > 0; }).map(function (u) { return u.slice(u.lastIndexOf('/') + 1); }).join(); }
            function files(id) { var p = host.uncommitted(id, 0, 99); return p.state + ' ' + p.total + ': ' + p.rows.map(function (r) { return r.kind + ' ' + r.path; }).join(', '); }
            function known(id, version, count) { return { repositoryId: id, count: count, state: 'Known', version: String(version), tipSha: null }; }
            """).Open().Run("host.setSpeed(2); host.goLive(); host.goLive();").Go(6000);
        Assert.Equal("Live", host.Text("last().playback.state"));
        return host;
    }

    [Fact]
    public void Each_repository_with_changes_gets_its_list_and_the_others_are_not_asked()
    {
        var host = Host().Run("lists[1] = gmPending(1, 3, 'api5', ['M src/api.cs', 'A+ new.txt']); host.setPending([known(1, 3, 2), known(2, 8, 0), { repositoryId: 3, count: null, state: 'Unknown', version: null }]);").Go(100);
        Assert.Equal("1", host.Text("asked()"));
        Assert.Equal("Known 2: A new.txt, M src/api.cs", host.Text("files(1)"));
        Assert.Equal("Known 0: ", host.Text("files(2)"));
        Assert.Equal("Unknown 0: ", host.Text("files(3)"));
        Assert.True(host.Is("server.asked.indexOf('api/workspaces/1/contexts/1/activity/pending/1') >= 0"));
        Assert.Equal("""{"repositoryId":1,"repository":"api","path":"new.txt","title":"new.txt","kind":"A","from":null,"isStaged":true,"isChanged":false,"isConflicted":false,"isOnMap":true}""", host.Text("JSON.stringify(host.uncommitted(1, 0, 1).rows[0])"));

        // The same status again asks for nothing.
        host.Run("host.setPending([known(1, 3, 2), known(2, 8, 0)]);").Go(100);
        Assert.Equal("1", host.Text("asked()"));
    }

    [Fact]
    public void One_request_for_a_repository_at_a_time_and_then_the_newest_version()
    {
        var host = Host().Run("slow = true; host.setPending([known(1, 3, 1), known(2, 1, 1)]);").Go(100)
            .Run("host.setPending([known(1, 4, 1), known(2, 1, 1)]); host.setPending([known(1, 5, 1), known(2, 1, 1)]);").Go(100);
        Assert.Equal("1,2", host.Text("asked()"));

        host.Run("slow = false; lists[1] = gmPending(1, 3, 'api5', ['M three.txt']); lists[2] = gmPending(2, 1, 'web5', []);").Go(16).Run("lists[1] = gmPending(1, 5, 'api5', ['M five.txt']);").Go(100);
        Assert.Equal("1,2,1", host.Text("asked()"));
        Assert.Equal("Known 1: M five.txt", host.Text("files(1)"));
    }

    [Fact]
    public void A_list_that_fails_leaves_the_last_one_as_unknown_until_the_next_status()
    {
        var host = Host().Run("lists[1] = gmPending(1, 3, 'api5', ['M a.txt']); host.setPending([known(1, 3, 1)]);").Go(100)
            .Run("delete lists[1]; host.setPending([known(1, 4, 1)]);").Go(5000);
        Assert.Equal("1,1", host.Text("asked()"));
        Assert.Equal("Unknown 1: M a.txt", host.Text("files(1)"));
        Assert.Equal("Open", host.Text("last().phase[0].toUpperCase() + last().phase.slice(1)"));

        host.Run("lists[1] = gmPending(1, 5, 'api5', ['M b.txt']); host.setPending([known(1, 5, 1)]);").Go(100);
        Assert.Equal("Known 1: M b.txt", host.Text("files(1)"));
    }

    [Fact]
    public void A_list_older_than_the_status_said_is_not_asked_for_in_a_loop()
    {
        var host = Host().Run("lists[1] = gmPending(1, 2, 'api5', ['M a.txt']); host.setPending([known(1, 3, 1)]);").Go(5000);
        Assert.Equal("1", host.Text("asked()"));
        Assert.Equal("Known 1: M a.txt", host.Text("files(1)"));

        host.Run("lists[1] = gmPending(1, 3, 'api5', ['M b.txt']); host.setPending([known(1, 3, 1)]);").Go(100);
        Assert.Equal("1,1", host.Text("asked()"));
        Assert.Equal("Known 1: M b.txt", host.Text("files(1)"));
    }

    /// <summary>A repository without a checkout: Unknown in the status, and nothing to ask for.</summary>
    [Fact]
    public void A_repository_whose_status_is_unknown_is_not_asked_about()
    {
        var host = Host().Run("var none = { repositoryId: 1, count: null, state: 'Unknown', version: null }; host.setPending([none]);").Go(1000).Run("host.setPending([none]);").Go(1000);
        Assert.Equal("", host.Text("asked()"));
    }

    [Fact]
    public void An_answer_without_a_list_is_no_failure()
    {
        var host = Host().Run("lists[1] = gmNoList(1, 3, 'TooMany', 2000); lists[2] = gmNoList(2, null, 'Unknown', null); var before = world.warnings.length; host.setPending([known(1, 3, 1), known(2, 8, 1)]);").Go(5000);
        Assert.Equal("1,2", host.Text("asked()"));
        Assert.Equal("TooMany 0: ", host.Text("files(1)"));
        Assert.Equal("Unknown 0: ", host.Text("files(2)"));
        Assert.True(host.Is("world.warnings.length === before"));
    }

    [Fact]
    public void An_answer_for_another_context_or_after_the_end_changes_nothing()
    {
        var host = Host().Run("lists[1] = gmPending(1, 3, 'api5', ['M a.txt'], 2); host.setPending([known(1, 3, 1)]);").Go(2000);
        Assert.Equal("Unknown 0: ", host.Text("files(1)"));
        Assert.Equal("1", host.Text("asked()"));

        host.Run("slow = true; host.setPending([known(1, 4, 1)]);").Go(50).Run("var warned = world.warnings.length; host.dispose(); slow = false;").Go(500);
        Assert.Equal(0, host.Number("server.open.length"));
        Assert.True(host.Is("world.warnings.length === warned"));
    }

    [Fact]
    public void Out_of_sight_no_list_is_asked_for_and_afterwards_only_the_newest()
    {
        var host = Host().Run("lists[1] = gmPending(1, 5, 'api5', ['M a.txt']); page.hidden = true; page.fire('visibilitychange'); host.setPending([known(1, 4, 1)]); host.setPending([known(1, 5, 1)]);").Go(500);
        Assert.Equal("", host.Text("asked()"));
        host.Run("page.hidden = false; page.fire('visibilitychange');").Go(100);
        Assert.Equal("1", host.Text("asked()"));
        Assert.Equal("Known 1: M a.txt", host.Text("files(1)"));
    }

    [Fact]
    public void A_status_from_before_the_map_is_open_is_used_when_it_is()
    {
        var host = new HostScripts();
        host.Run(Lists).Run("""
            server.change = function (url) { return url.indexOf('/pending/') > 0 ? { status: 200, body: gmPending(1, 3, 'api5', ['M a.txt']) } : null; };
            gmMount(); host.setPending([{ repositoryId: 1, count: 1, state: 'Known', version: '3' }]);
            """).Go(400);
        Assert.Equal(1, host.Number("host.uncommitted(1, 0, 9).total"));
    }

    [Fact]
    public void Uncommitted_files_change_neither_the_timeline_nor_the_unseen_commits_nor_the_camera()
    {
        var host = Host().Run("""
            var scene = null, update = S.update, picture = null, most = 0;
            // What the person sees: the repository in the middle stays where it is on the screen, also while its neighbours make room.
            function middle() {
                var n = scene.list.nodes, v = drawing.at, best = null;
                for (var i = 0; i < n.under; i++) if (n.node[i] < scene.model.repoCount) {
                    var x = n.x[i] * v.k + v.x, y = n.y[i] * v.k + v.y;
                    if (picture ? n.node[i] === picture.node : !best || Math.hypot(x - 500, y - 350) < Math.hypot(best.x - 500, best.y - 350)) best = { node: n.node[i], x: x, y: y };
                }
                return best;
            }
            S.update = function (s) { scene = s; return update.apply(this, arguments); };
            function where() { return JSON.stringify([last().playback, drawing.at.k]); }
            function look() { var m = middle(); most = Math.max(most, Math.hypot(m.x - picture.x, m.y - picture.y)); }
            host.zoom(1);
            """).Go(3000).Run("var before = where(); picture = middle(); shown.length = 0; lists[1] = gmPending(1, 3, 'api5', ['M src/api.cs', 'A new.txt']); host.setPending([known(1, 3, 2)]);");
        for (var i = 0; i < 100; i++) host.Go(50).Run("look();");
        Assert.Equal("Known 2: A new.txt, M src/api.cs", host.Text("files(1)"));
        Assert.True(host.Is("where() === before && shown.length === 0"));
        Assert.True(host.Is("most < 0.01"), host.Text("String(most)"));
        Assert.Equal(0, host.Number("world.frames.size"));
    }

    [Fact]
    public void The_list_and_the_history_can_arrive_in_either_order()
    {
        var host = Host().Run("""
            function gmNext() { var data = gmThree('g2', 7); data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 6; }); return data; }
            lists[1] = gmPending(1, 3, 'api5', ['M src/api.cs', 'A new.txt']); host.setPending([known(1, 3, 2)]);
            """).Go(1000);
        // The status first: the new file is still shown.
        host.Run("lists[1] = gmPending(1, 4, 'api6', []); host.setPending([known(1, 4, 0)]);").Go(500);
        Assert.Equal("Known 1: A new.txt", host.Text("files(1)"));
        // This commit does not have it, so it was thrown away.
        host.Run("server.data = gmNext(); host.load();").Go(10_000);
        Assert.Equal("Known 0: ", host.Text("files(1)"));
    }
}
