namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>While something is searched, the lists of the outline hold only that (<c>activity-host.js</c>). The map marks the same.</summary>
[Trait("Category", "BranchActivityScript")]
public sealed class ActivityOutlineFilterScriptTests
{
    private static HostScripts Host(string kind = "files") => new HostScripts("""
        gmData('g1', [
            { id: 1, name: 'api', dependsOn: [], commits: [
                { sha: 'a1', at: 1000, subject: 'Begin', by: 'Ada', files: ['A src/core/reader.cs', 'A src/core/writer.cs', 'A docs/guide.md'] },
                { sha: 'a2', at: 2000, subject: 'Read faster', by: 'Bob', files: ['M src/core/reader.cs', 'A readers/one.txt', 'A readers/deep/two.txt'] },
                { sha: 'a3', at: 3000, subject: 'Words', by: 'Bob', files: ['M docs/guide.md'] }] },
            { id: 2, name: 'web', dependsOn: [], commits: [{ sha: 'w1', at: 4000, subject: 'Pages', by: 'Ada', files: gmRange(0, 130).map(function (i) { return 'A pages/view' + i + '.ts'; }).concat('A pages/reader.ts') }] },
            { id: 3, name: 'lib', dependsOn: [], commits: [{ sha: 'l1', at: 5000, subject: 'Library', by: 'Cyd', files: ['A x.c'] }] }], 1000)
        """).Open().Run("host.setSpeed(2);").Go(8600).Run($"host.goLive(); host.goLive(); gmList('{kind}', 30);").Go(3000);

    private const string Reader = "0 api, 1 readers, 1 src, 2 core, 3 reader.cs, 0 web, 1 pages, 2 reader.ts";

    [Fact]
    public void The_tree_holds_what_was_found_and_the_way_to_it_and_afterwards_it_is_as_before()
    {
        var host = Host().Run("host.setFollowing(false); host.toggleOutline(1, ''); host.toggleOutline(1, 'docs');").Go();
        var before = host.Text("gmRows()");
        Assert.DoesNotContain("reader.cs", before);

        host.Run("host.search('reader');").Go();
        Assert.Equal(Reader, host.Text("gmRows().replaceAll('*', '')"));
        Assert.True(host.Is("host.outline(0, 99).rows.filter(function (r) { return r.name === 'core'; })[0].isExpanded"));

        // What the person closes and opens meanwhile is about the search only.
        host.Run("host.toggleOutline(1, 'src/core');").Go();
        Assert.Contains("1 src, 2 core, 0 web", host.Text("gmRows().replaceAll('*', '')"));
        host.Run("host.toggleOutline(1, 'src/core');").Go();
        Assert.Equal(Reader, host.Text("gmRows().replaceAll('*', '')"));
        host.Run("host.toggleOutline(1, 'src/core'); host.search('reader.');").Go();
        Assert.Contains("1 src, 2 core, 0 web", host.Text("gmRows().replaceAll('*', '')"));

        host.Run("host.search('');").Go();
        Assert.Equal(before, host.Text("gmRows()"));
    }

    [Fact]
    public void A_folder_that_was_found_by_its_name_can_be_opened()
    {
        var host = Host().Run("host.search('readers');").Go();
        Assert.Equal("0 api, 1 readers", host.Text("gmRows()"));
        Assert.Equal("true false", host.Text("(function (r) { return r.canExpand + ' ' + r.isExpanded; })(host.outline(1, 1).rows[0])"));
        host.Run("host.toggleOutline(1, 'readers');").Go();
        Assert.Equal("0 api, 1 readers, 2 deep, 2 one.txt", host.Text("gmRows()"));
        host.Run("host.toggleOutline(1, 'readers/deep');").Go();
        Assert.Equal("0 api, 1 readers, 2 deep, 3 two.txt, 2 one.txt", host.Text("gmRows()"));
        // A file that is there now comes into view as well, although it was not found.
        host.Run("host.select(1, 'readers/one.txt');").Go();
        Assert.Equal("one.txt", host.Text("gmGoal()"));
    }

    /// <summary>The result list ends at a hundred; the tree and the map do not.</summary>
    [Fact]
    public void The_files_of_the_tree_are_those_that_the_map_marks()
    {
        var host = Host().Run("host.search('view');").Go();
        Assert.Equal(132, host.Number("host.outline(0, 1).total"));
        Assert.Equal("130 130", host.Text("last().search.files + ' ' + last().search.total"));
        host.Run("host.search('no such thing');").Go();
        Assert.Equal("0 0 0", host.Text("[host.outline(0, 1).total, last().search.files, last().search.commits].join(' ')"));
    }

    [Theory]
    [InlineData("read", "a2")] // the subject
    [InlineData("ada", "w1, a1")] // the author
    [InlineData("library", "l1")]
    public void The_list_of_commits_holds_the_commits_that_were_found(string text, string expected)
    {
        var host = Host("commits").Run($"host.search('{text}');").Go();
        Assert.Equal(expected, host.Text("host.commits(0, 99).rows.map(function (c) { return c.sha; }).join(', ')"));
        host.Run("host.search('');").Go();
        Assert.Equal(5, host.Number("host.commits(0, 99).total"));
    }

    [Fact]
    public void A_result_and_the_shown_commit_have_their_row_in_the_shorter_list()
    {
        var host = Host("commits").Run("host.search('bob');").Go().Run("host.goTo(1, 'a2'); host.setFollowing(true);").Go(3000);
        Assert.Equal("a2", host.Text("host.commits(last().outlineFollow.row, 1).rows[0].sha"));
        host.Run("var was = last().outlineFollow.number; host.goTo(1, 'a1');").Go(3000);
        Assert.True(host.Is("last().outlineFollow.number === was")); // not in the list
        host.Run("host.search('words'); host.stepResult(1);").Go(1000);
        Assert.Equal("a3 0", host.Text("host.commits(last().outlineFollow.row, 1).rows[0].sha + ' ' + last().outlineFollow.row"));
    }

    [Fact]
    public void Following_opens_nothing_for_a_file_that_was_not_searched_for()
    {
        var host = Host().Run("host.goTo(1, 'a1'); host.setFollowing(true); host.search('reader');").Go(3000);
        var rows = host.Text("gmRows().replaceAll('*', '')");
        host.Run("var was = last().outlineFollow ? last().outlineFollow.number : 0; host.goTo(1, 'a3');").Go(3000);
        Assert.Equal(rows, host.Text("gmRows().replaceAll('*', '')"));
        Assert.True(host.Is("(last().outlineFollow ? last().outlineFollow.number : 0) === was"));

        host.Run("host.goTo(1, 'a2');").Go(3000);
        Assert.Equal("reader.cs", host.Text("gmGoal()"));
        Assert.Contains("reader.cs*", host.Text("gmRows()"));

        // A selection on the map: the same.
        host.Run("was = last().outlineFollow.number; host.select(1, 'docs/guide.md');").Go();
        Assert.True(host.Is("last().outlineFollow === null || last().outlineFollow.number === was"));
        host.Run("host.toggleOutline(2, ''); host.select(2, 'pages/reader.ts');").Go();
        Assert.Equal("reader.ts", host.Text("gmGoal()"));
    }

    [Fact]
    public void The_rows_are_worked_out_once_for_a_text()
    {
        var host = Host().Run("host.search('reader');").Go().Run("""
            host.outline(0, 99);
            var M = window.grayMoonActivity.model, compared = 0, compare = M.compareSiblings;
            M.compareSiblings = function () { compared++; return compare.apply(this, arguments); };
            host.outline(0, 99); host.outline(0, 99);
            """);
        Assert.Equal(0, host.Number("compared"));
        host.Run("host.search('r'); host.outline(0, 99);");
        Assert.True(host.Is("compared > 0"));
    }

    /// <summary>With 100,000 paths a search takes some hundredths of a second, and a commit leads through several states of the page.</summary>
    [Fact]
    public void New_data_searches_once()
    {
        var host = Host().Run("host.search('reader');").Go().Run("""
            var M = window.grayMoonActivity.model, searched = 0, search = M.search;
            M.search = function () { searched++; return search.apply(this, arguments); };
            server.data.manifest.projectionGeneration = 'g2'; server.data = gmData('g2', [
                { id: 1, name: 'api', dependsOn: [], commits: [{ sha: 'a1', at: 1000, files: ['A src/core/reader.cs'] }, { sha: 'a9', at: 9000, files: ['A reader2.cs'] }] }], 1000);
            host.load();
            """).Go(9000);
        Assert.Equal(1, host.Number("searched"));
        Assert.Contains("reader2.cs", host.Text("gmRows()"));
    }

    /// <summary>A new file that is not committed is found as soon as it is there, and not at an earlier moment.</summary>
    [Fact]
    public void Uncommitted_files_are_found_too()
    {
        var host = Host().Run("""
            server.data.manifest.repositories.forEach(function (r, i) { r.tipSha = ['a3', 'w1', 'l1'][i]; });
            server.change = function (url) { return !/activity\/pending\/3$/.exec(url) ? null : { status: 200, body: { contextId: 1, repositoryId: 3, state: 'Known', version: '3', headSha: 'l1', count: 1, entries: [{ path: 'new/reader.h', oldPath: null, kind: 'A', isStaged: false, isChanged: true, isConflicted: false }] } }; };
            host.load();
            """).Go(3000).Run("host.search('reader'); host.setPending([{ repositoryId: 3, count: 1, state: 'Known', version: '3' }]);").Go(1000);
        Assert.EndsWith("0 lib, 1 new, 2 reader.h", host.Text("gmRows()"));
        Assert.Equal(3, host.Number("last().search.files"));
        host.Run("host.goTo(1, 'a2');").Go(3000);
        Assert.DoesNotContain("reader.h", host.Text("gmRows()"));
    }
}
