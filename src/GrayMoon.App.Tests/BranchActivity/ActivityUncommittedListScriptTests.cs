namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>What the outline and the details get about files that are not committed (<c>activity-host.js</c>).</summary>
public sealed class ActivityUncommittedListScriptTests
{
    private static HostScripts Host()
    {
        var host = new HostScripts();
        host.Run("""
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; });
            var lists = {};
            server.change = function (url) { var id = /activity\/pending\/(\d+)$/.exec(url); return !id ? null : lists[id[1]] ? { status: 200, body: lists[id[1]] } : { status: 404, body: {} }; };
            /** The status of a repository, and the list that belongs to it: 'M+ a' is staged, 'R+ old > new' renamed. */
            function list(id, version, files) {
                lists[id] = { contextId: 1, repositoryId: id, state: 'Known', version: String(version), headSha: ['api', 'web', 'lib'][id - 1] + 5, count: files.length, entries: files.map(function (f) {
                    var mark = f.slice(1, f.indexOf(' ')), names = f.slice(f.indexOf(' ') + 1).split(' > ');
                    return { path: names[names.length - 1], oldPath: names.length > 1 ? names[0] : null, kind: f[0], isStaged: mark === '+', isChanged: mark !== '+', isConflicted: f[0] === '!' }; }) };
                return { repositoryId: id, count: files.length, state: 'Known', version: String(version) };
            }
            /** Opens these folders of a repository, whatever was open. */
            function openAll(id, paths) { paths.forEach(function (p) { var row = host.outline(0, 500).rows.filter(function (r) { return r.repositoryId === id && r.path === p; })[0]; if (row && !row.isExpanded) host.toggleOutline(id, p); }); }
            /** The rows of the outline with what is not committed: a letter at a file, a number at a folder. */
            function rows() {
                return host.outline(0, 500).rows.map(function (r) { var u = r.uncommitted; return r.depth + ' ' + r.name + (u ? ' [' + (u.kind || u.count) + (u.notListed ? ' -' + u.notListed : '') + (u.state === 'Known' ? '' : ' ' + u.state) + ']' : ''); }).join(', ');
            }
            """).Open().Run("host.goLive(); host.goLive();").Go(6000);
        return host;
    }

    [Fact]
    public void The_outline_has_files_that_no_commit_has_and_says_what_is_not_committed()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['M src/api.cs', 'A src/new.cs', 'A brand/deep/x.cs'])]);").Go(1000).Run("openAll(1, ['', 'src', 'brand', 'brand/deep']);").Go(100);
        Assert.StartsWith("0 api [3], 1 brand [1], 2 deep [1], 3 x.cs [A], 1 docs, ", host.Text("rows()"));
        Assert.Contains("1 src [2], 2 api.cs [M], 2 new.cs [A], 0 web, 0 lib", host.Text("rows()"));

        // A press goes there as to every other row.
        host.Run("host.visit(1, 'brand/deep/x.cs');").Go(100);
        Assert.Equal("brand/deep/x.cs", host.Text("last().selection.path"));

        host.Run("host.setPending([list(1, 4, ['M src/api.cs'])]);").Go(1000);
        Assert.StartsWith("0 api [1], 1 docs, ", host.Text("rows()"));
    }

    /// <summary>A folder with nothing but new files can be opened, although no commit touched it.</summary>
    [Fact]
    public void A_folder_of_new_files_can_be_opened()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['A brand/x.cs'])]);").Go(1000).Run("openAll(1, ['']);");
        Assert.True(host.Is("host.outline(0, 99).rows.filter(function (r) { return r.path === 'brand'; })[0].canExpand"));
    }

    [Fact]
    public void At_an_earlier_moment_nothing_of_it_is_there()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['M src/api.cs', 'A brand/x.cs'])]); host.select(1, '');").Go(1000).Run("openAll(1, ['']);").Go(100);
        Assert.Contains("[2]", host.Text("rows()"));
        Assert.Equal(2, host.Number("last().selection.uncommitted.count"));
        Assert.Equal(2, host.Number("last().overview.uncommitted.count"));
        host.Run("host.goTo(1, 'api2');").Go(3000);
        Assert.DoesNotContain("[", host.Text("rows()"));
        Assert.DoesNotContain("brand", host.Text("rows()"));
        Assert.True(host.Is("last().selection.uncommitted === null && last().overview.uncommitted === null"));
    }

    /// <summary>An opened folder shows its untouched files. One that was never committed is not one of them at an earlier moment.</summary>
    [Fact]
    public void A_file_that_was_never_committed_is_not_there_at_an_earlier_moment()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['A src/new.cs'])]);").Go(1000).Run("host.select(1, 'src/new.cs'); openAll(1, ['', 'src']);").Go(100);
        Assert.Equal("src/new.cs true", host.Text("last().selection.path + ' ' + last().selection.isThere"));
        host.Run("host.goTo(1, 'api2');").Go(3000);
        Assert.Equal("src/new.cs false false", host.Text("last().selection.path + ' ' + last().selection.isThere + ' ' + last().selection.isShownInLive"));
        Assert.DoesNotContain("new.cs", host.Text("gmRows()"));
        host.Run("host.goLive(); host.goLive();").Go(3000);
        Assert.Equal("src/new.cs true", host.Text("last().selection.path + ' ' + last().selection.isThere"));
        Assert.Contains("new.cs", host.Text("gmRows()"));

        // Paused at the newest commit, and with the scrubber held over an earlier one.
        host.Run("host.pause();").Go(1000);
        Assert.Equal("false true", host.Text("last().selection.isThere + ' ' + last().selection.isShownInLive"));
        host.Run("timelineCalls.begin(); timelineCalls.preview(2); host.setInspectorOpen(true);").Go(1000);
        Assert.Equal("false false", host.Text("last().selection.isThere + ' ' + last().selection.isShownInLive"));
    }

    [Fact]
    public void While_a_commit_that_arrived_is_played_the_details_stay()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['A src/new.cs'])]);").Go(1000).Run("host.select(1, 'src/new.cs');").Go(1000);
        host.Run("var from = reports.length; server.data = gmThree('g2', 7); server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 6; }); host.load();").Go(9000);
        Assert.Equal("true true", host.Text("reports.slice(from).some(function (r) { return !r.isAtNow; }) + ' ' + reports.slice(from).every(function (r) { return r.selection && r.selection.isThere && r.selection.uncommittedFile; })"));
    }

    /// <summary>The lists are read again when the version of the report is another one, and only then.</summary>
    [Fact]
    public void Another_list_is_another_version_and_the_same_one_is_not()
    {
        var host = Host().Run("var one = list(1, 3, ['M src/api.cs']); host.setPending([one]);").Go(1000).Run("var v = last().outlineVersion; host.setPending([one]);").Go(1000);
        Assert.True(host.Is("last().outlineVersion === v"));
        host.Run("host.setPending([list(1, 4, ['D src/api.cs'])]);").Go(1000);
        Assert.False(host.Is("last().outlineVersion === v"));
    }

    /// <summary>A folder shows at most two hundred new files on the map. The others are counted and said, and the details list them.</summary>
    [Fact]
    public void Files_without_a_place_are_counted_and_listed()
    {
        var host = Host().Run("host.setPending([list(1, 3, Array.from({ length: 230 }, function (_, i) { return 'A brand/n' + (1000 + i) + '.cs'; }))]);").Go(2000).Run("openAll(1, ['']);");
        Assert.StartsWith("0 api [230], 1 brand [230 -30], ", host.Text("rows()"));
        Assert.Equal(230, host.Number("host.uncommitted(1, 0, 9, 'brand').total"));
        Assert.Equal("200 30", host.Text("(function (r) { var there = r.filter(function (f) { return f.isOnMap; }).length; return there + ' ' + (r.length - there); })(host.uncommitted(1, 0, 200).rows.concat(host.uncommitted(1, 200, 200).rows))"));
    }

    [Fact]
    public void What_is_unknown_or_too_much_is_said()
    {
        var host = Host().Run("host.setPending([list(1, 3, ['M src/api.cs']), { repositoryId: 2, count: 2000, state: 'TooMany', version: '1' }, { repositoryId: 3, count: 0, state: 'Known', version: '1' }]);").Go(1000);
        Assert.Matches("0 api \\[1\\].*0 web \\[2000 TooMany\\], 0 lib$", host.Text("rows()"));
        Assert.Equal("""{"count":2001,"tooMany":[{"repositoryId":2,"name":"web","pendingCount":2000}],"unknown":[]}""", host.Text("JSON.stringify(last().overview.uncommitted)"));

        host.Run("host.setPending([{ repositoryId: 1, count: null, state: 'Unknown', version: '3' }, { repositoryId: 2, count: null, state: 'NoCheckout', version: null }, { repositoryId: 3, count: null, state: 'Unknown', version: null }]);").Go(1000);
        Assert.Matches("0 api \\[1 Unknown\\].*0 web, 0 lib \\[0 Unknown\\]$", host.Text("rows()"));
        Assert.Equal("""{"count":1,"tooMany":[],"unknown":[{"repositoryId":1,"name":"api","pendingCount":1},{"repositoryId":3,"name":"lib","pendingCount":null}]}""", host.Text("JSON.stringify(last().overview.uncommitted)"));
    }

    [Fact]
    public void The_details_get_the_files_of_a_folder_of_a_repository_and_of_all()
    {
        var host = Host().Run("""
            host.setPending([list(2, 2, ['D src/web.cs']), list(1, 3, ['M+ src/api.cs', 'A srcs/no.cs', 'R+ docs/api1.md > src/moved.md'])]);
            function names(r) { return r.total + ': ' + r.rows.map(function (f) { return f.repository + ' ' + f.kind + ' ' + f.path; }).join(', '); }
            """).Go(1000);
        Assert.Equal("4: api D docs/api1.md, api M src/api.cs, api R src/moved.md, api A srcs/no.cs", host.Text("names(host.uncommitted(1, 0, 9, ''))"));
        Assert.Equal("2: api M src/api.cs, api R src/moved.md", host.Text("names(host.uncommitted(1, 0, 9, 'src'))"));
        Assert.Equal("5: api D docs/api1.md, api M src/api.cs, api R src/moved.md, api A srcs/no.cs, web D src/web.cs", host.Text("names(host.uncommitted(0, 0, 9, ''))"));

        host.Run("host.select(1, 'src/moved.md');").Go(100);
        Assert.Equal("R docs/api1.md true", host.Text("(function (f) { return f.kind + ' ' + f.from + ' ' + f.isStaged; })(last().selection.uncommittedFile)"));
        host.Run("host.select(1, 'src');").Go(100);
        Assert.Equal("2 null", host.Text("last().selection.uncommitted.count + ' ' + last().selection.uncommittedFile"));
        host.Run("host.select(1, 'docs/api2.md');").Go(100);
        Assert.Equal("null null", host.Text("last().selection.uncommitted + ' ' + last().selection.uncommittedFile"));
    }
}
