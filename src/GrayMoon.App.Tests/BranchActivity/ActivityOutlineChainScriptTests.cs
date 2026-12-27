namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>Folders with nothing in them but one other folder are one row of the outline (<c>activity-host.js</c>).</summary>
public sealed class ActivityOutlineChainScriptTests
{
    private static HostScripts Host(int rows = 30) => new HostScripts("""
        gmData('g1', [
            { id: 1, name: 'api', dependsOn: [], commits: [
                { sha: 'a1', at: 1000, files: ['A src/app/parts/one.cs', 'A src/app/parts/two.cs'] },
                { sha: 'a2', at: 2000, files: ['A docs/notes.md', 'A docs/deep/er/guide.md'] },
                { sha: 'a3', at: 3000, files: ['A src/app/services/three.cs'] },
                { sha: 'a4', at: 4000, files: ['A src/readme.md'] }] },
            { id: 2, name: 'web', dependsOn: [], commits: [{ sha: 'w1', at: 5000, files: gmRange(0, 150).map(function (i) { return 'A pages/all/f' + i + '/in/' + i + '.ts'; }) }] }], 1000)
        """).Open(9000).Run($$"""
            host.pause(); host.setFollowing(false); gmList('files', {{rows}});
            function rowOf(name) { return host.outline(0, 200).rows.filter(function (r) { return r.name === name; })[0]; }
            function toggle(name) { var r = rowOf(name); host.toggleOutline(r.repositoryId, r.path); }
            """).Go();

    private static HostScripts At(string sha, int repository = 1) => Host().Run($"host.goTo({repository}, '{sha}'); toggle('api');").Go();

    [Fact]
    public void Folders_with_nothing_but_the_next_one_are_one_row_of_the_deepest()
    {
        var host = At("a1");
        Assert.Equal("0 api, 1 src/app/parts*, 0 web", host.Text("gmRows()"));
        Assert.Equal("src/app/parts Folder 2 true false", host.Text("(function (r) { return [r.path, r.kind, r.touchedCount, r.canExpand, r.isExpanded].join(' '); })(rowOf('src/app/parts'))"));

        host.Run("toggle('src/app/parts');").Go();
        Assert.Equal("0 api, 1 src/app/parts, 2 one.cs*, 2 two.cs*, 0 web", host.Text("gmRows()"));
        host.Run("toggle('src/app/parts');").Go();
        Assert.Equal("0 api, 1 src/app/parts*, 0 web", host.Text("gmRows()"));
    }

    [Fact]
    public void The_row_ends_at_a_folder_with_a_file()
    {
        var host = At("a2").Run("toggle('docs');").Go();
        Assert.Equal("0 api, 1 docs, 2 deep/er*, 2 notes.md*, 1 src/app/parts, 0 web", host.Text("gmRows()"));
    }

    /// <summary>The page finds the marked row by its path, which stays, and what was open stays open.</summary>
    [Fact]
    public void A_commit_divides_the_row_and_what_was_open_stays_open()
    {
        var host = At("a2").Run("toggle('src/app/parts');").Go();
        Assert.Contains("1 src/app/parts, 2 one.cs, 2 two.cs, 0 web", host.Text("gmRows()"));

        host.Run("host.goTo(1, 'a3');").Go();
        Assert.Contains("1 src/app, 2 parts, 3 one.cs, 3 two.cs, 2 services*, 0 web", host.Text("gmRows()"));
        Assert.Equal("src/app/parts", host.Text("rowOf('parts').path"));

        host.Run("host.goTo(1, 'a4');").Go();
        Assert.Contains("1 src, 2 app, 3 parts, 4 one.cs, 4 two.cs, 3 services, 2 readme.md*, 0 web", host.Text("gmRows()"));

        // And back.
        host.Run("host.goTo(1, 'a2');").Go();
        Assert.Contains("1 src/app/parts, 2 one.cs, 2 two.cs, 0 web", host.Text("gmRows()"));
    }

    /// <summary>What is in a closed folder stays open for later, and that does not open the row that both become.</summary>
    [Fact]
    public void A_folder_that_was_closed_stays_closed_when_an_open_one_joins_its_row()
    {
        var host = At("a4").Run("toggle('src'); toggle('app'); toggle('parts');").Go();
        Assert.Contains("1 src, 2 app, 3 parts, 4 one.cs", host.Text("gmRows()"));
        host.Run("toggle('app');").Go();

        host.Run("host.goTo(1, 'a2');").Go();
        Assert.Contains("1 src/app/parts, 0 web", host.Text("gmRows()"));
        Assert.False(host.Is("rowOf('src/app/parts').isExpanded"));

        // One click opens it, also after it was divided again.
        host.Run("toggle('src/app/parts');").Go();
        Assert.Contains("1 src/app/parts, 2 one.cs", host.Text("gmRows()"));
        host.Run("host.goTo(1, 'a4');").Go();
        Assert.Contains("1 src, 2 app, 3 parts, 4 one.cs", host.Text("gmRows()"));
    }

    /// <summary>For a screen reader: which one it is in its folder, and not in the whole list.</summary>
    [Fact]
    public void A_row_has_its_place_among_those_of_the_same_folder()
    {
        var host = At("a4").Run("toggle('src'); toggle('app');").Go();
        Assert.Equal("api 1/2, docs 1/2, src 2/2, app 1/2, parts 1/2, services 2/2, readme.md 2/2, web 2/2",
            host.Text("host.outline(0, 99).rows.map(function (r) { return r.name + ' ' + r.place + '/' + r.siblings; }).join(', ')"));
        // Also when the answer begins in the middle.
        Assert.Equal("services 2/2", host.Text("host.outline(5, 1).rows.map(function (r) { return r.name + ' ' + r.place + '/' + r.siblings; }).join(', ')"));
    }

    /// <summary>Remembered from a time when only the deepest folder was opened, or opened on the map: the same.</summary>
    [Fact]
    public void A_folder_that_was_opened_on_the_map_is_there_after_the_row_was_divided()
    {
        var host = At("a1").Run("""
            server.data.manifest.repositories.forEach(function (r) { r.tipSha = r.name + 5; r.anchorSha = 'start'; }); host.load();
            server.change = function (url) { return /tree/.test(url) ? { status: 200, body: { schemaVersion: 1, repositoryId: 1, sha: 'a4', folder: 'src/app/parts', entries: [{ name: 'one.cs', kind: 'File' }], nextOffset: null } } : null; };
            """).Go().Run("host.openFolder(1, 'src/app/parts');").Go();
        Assert.Contains("1 src/app/parts, 2 one.cs", host.Text("gmRows()"));
        host.Run("host.goTo(1, 'a4');").Go();
        Assert.Contains("1 src, 2 app, 3 parts, 4 one.cs", host.Text("gmRows()"));
    }

    [Fact]
    public void While_something_is_searched_the_rows_are_made_of_what_is_shown()
    {
        var host = At("a4").Run("host.search('three');").Go();
        Assert.Equal("0 api, 1 src/app/services, 2 three.cs", host.Text("gmRows().replaceAll('*', '')"));
        host.Run("toggle('src/app/services');").Go();
        Assert.Equal("0 api, 1 src/app/services", host.Text("gmRows().replaceAll('*', '')"));
        host.Run("toggle('src/app/services'); host.select(1, 'src/app/services/three.cs');").Go();
        Assert.Equal("three.cs", host.Text("gmGoal()"));

        host.Run("host.search('');").Go();
        Assert.Equal("0 api, 1 docs, 1 src, 0 web", host.Text("gmRows().replaceAll('*', '')"));
    }

    /// <summary>The folder in the middle was found itself, and what it has is a part of the row only when that is one folder.</summary>
    [Theory]
    [InlineData("a1", "0 api, 1 src/app/parts")]
    [InlineData("a3", "0 api, 1 src/app")]
    public void A_folder_that_was_found_by_its_name_is_in_the_row_that_it_would_have(string sha, string expected)
    {
        var host = At(sha).Run("host.search('app');").Go();
        Assert.Equal(expected, host.Text("gmRows().replaceAll('*', '')"));
    }

    [Theory]
    [InlineData("src", "src/app/parts")]
    [InlineData("src/app", "src/app/parts")]
    [InlineData("src/app/parts", "src/app/parts")]
    [InlineData("src/app/parts/two.cs", "two.cs")]
    public void What_is_selected_on_the_map_goes_to_its_row(string path, string row)
    {
        var host = Host().Run($"host.goTo(1, 'a1'); host.select(1, '{path}');").Go();
        Assert.Equal(row, host.Text("gmGoal()"));
        Assert.Equal(row, host.Text("host.outline(0, 99).rows.filter(function (r) { return r.isSelected; }).map(function (r) { return r.name; }).join()"));
    }

    [Fact]
    public void Following_opens_the_row_and_closes_nothing_that_the_person_closed()
    {
        var host = Host().Run("host.goTo(1, 'a1'); host.setFollowing(true);").Go();
        Assert.Equal("0 api, 1 src/app/parts, 2 one.cs*, 2 two.cs*, 0 web", host.Text("gmRows()"));
        Assert.Equal("one.cs", host.Text("gmGoal()"));

        host.Run("toggle('src/app/parts'); host.goTo(1, 'a2');").Go().Run("host.goTo(1, 'a1');").Go(3000);
        Assert.Contains("1 src/app/parts*, 0 web", host.Text("gmRows()"));
        Assert.Equal("src/app/parts", host.Text("gmGoal()"));
    }

    /// <summary>The rows are cut off after two hundred in one answer; the number of the goal is that of the whole list.</summary>
    [Fact]
    public void A_file_far_down_has_its_number_among_all_rows()
    {
        var host = Host().Run("host.goTo(2, 'w1'); toggle('web'); toggle('pages/all'); host.select(2, 'pages/all/f77/in/77.ts');").Go();
        Assert.Equal("77.ts", host.Text("gmGoal()"));
        Assert.Equal(154, host.Number("host.outline(0, 1).total")); // api, web, pages/all, 150 rows for 300 folders, and the file
        Assert.Equal("f77/in", host.Text("host.outline(last().outlineFollow.row - 1, 1).rows[0].name"));
    }
}
