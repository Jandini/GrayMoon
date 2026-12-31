namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>Each folder of the outline has its own row, as in Changes and in the review (<c>activity-host.js</c>).</summary>
[Trait("Category", "BranchActivityScript")]
public sealed class ActivityOutlineFolderScriptTests
{
    private static HostScripts Host(int rows = 30) => new HostScripts("""
        gmData('g1', [
            { id: 1, name: 'api', dependsOn: [], commits: [
                { sha: 'a1', at: 1000, files: ['A src/app/parts/one.cs', 'A src/app/parts/two.cs'] },
                { sha: 'a2', at: 2000, files: ['A docs/notes.md', 'A docs/deep/er/guide.md'] },
                { sha: 'a3', at: 3000, files: ['A src/app/services/three.cs'] },
                { sha: 'a4', at: 4000, files: ['A src/readme.md'] }] },
            { id: 2, name: 'web', dependsOn: [], commits: [{ sha: 'w1', at: 5000, files: gmRange(0, 150).map(function (i) { return 'A pages/all/f' + i + '/in/' + i + '.ts'; }) }] }], 1000)
        """).Open().Run("host.setSpeed(2);").Go(8600).Run($$"""
            host.pause(); host.setFollowing(false); gmList('files', {{rows}});
            function rowOf(name) { return host.outline(0, 200).rows.filter(function (r) { return r.name === name; })[0]; }
            function toggle(name) { var r = rowOf(name); host.toggleOutline(r.repositoryId, r.path); }
            """).Go();

    private static HostScripts At(string sha, int repository = 1) => Host().Run($"host.goTo({repository}, '{sha}'); toggle('api');").Go();

    /// <summary>No commit up to this moment changed the other repository, so it has no row yet.</summary>
    [Fact]
    public void A_folder_with_nothing_but_the_next_one_has_a_row_and_only_a_repository_with_changes_has_one()
    {
        var host = At("a1");
        Assert.Equal("0 api, 1 src*", host.Text("gmRows()"));
        Assert.Equal("src Folder 2 true false", host.Text("(function (r) { return [r.path, r.kind, r.touchedCount, r.canExpand, r.isExpanded].join(' '); })(rowOf('src'))"));

        host.Run("toggle('src'); toggle('app'); toggle('parts');").Go();
        Assert.Equal("0 api, 1 src, 2 app, 3 parts, 4 one.cs*, 4 two.cs*", host.Text("gmRows()"));
        Assert.Equal("src/app/parts", host.Text("rowOf('parts').path"));
        // What is in a closed folder stays open for later.
        host.Run("toggle('src');").Go();
        Assert.Equal("0 api, 1 src*", host.Text("gmRows()"));
        host.Run("toggle('src');").Go();
        Assert.Equal("0 api, 1 src, 2 app, 3 parts, 4 one.cs*, 4 two.cs*", host.Text("gmRows()"));

        host.Run("host.goTo(2, 'w1');").Go();
        Assert.EndsWith("0 web*", host.Text("gmRows()"));
    }

    /// <summary>Its row says why there is nothing in it.</summary>
    [Fact]
    public void A_repository_whose_history_could_not_be_read_keeps_its_row()
    {
        var host = new HostScripts("gmData('g1', [{ id: 1, name: 'api', commits: [{ sha: 'a1', at: 1000, files: ['A a.cs'] }] }, { id: 2, name: 'web', commits: [] }, { id: 3, name: 'lib', commits: [] }], 10)")
            .Run("server.data.manifest.repositories[2].state = 'Failed';").Open().Run("host.last();").Go(3000);
        Assert.Equal("api Ready, lib Failed", host.Text("host.outline(0, 9).rows.map(function (r) { return r.name + ' ' + r.state; }).join(', ')"));
    }

    [Fact]
    public void Later_commits_add_rows_and_what_was_open_stays_open()
    {
        var host = At("a2").Run("toggle('src'); toggle('app'); toggle('parts');").Go();
        Assert.Equal("0 api, 1 docs*, 1 src, 2 app, 3 parts, 4 one.cs, 4 two.cs", host.Text("gmRows()"));

        host.Run("host.goTo(1, 'a4');").Go();
        Assert.Equal("0 api, 1 docs, 1 src, 2 app, 3 parts, 4 one.cs, 4 two.cs, 3 services, 2 readme.md*", host.Text("gmRows()"));

        host.Run("toggle('app'); host.goTo(1, 'a2');").Go();
        Assert.Equal("0 api, 1 docs*, 1 src, 2 app", host.Text("gmRows()"));
    }

    /// <summary>For a screen reader: which one it is in its folder, and not in the whole list.</summary>
    [Fact]
    public void A_row_has_its_place_among_those_of_the_same_folder()
    {
        var host = At("a4").Run("toggle('src'); toggle('app');").Go();
        Assert.Equal("api 1/1, docs 1/2, src 2/2, app 1/2, parts 1/2, services 2/2, readme.md 2/2",
            host.Text("host.outline(0, 99).rows.map(function (r) { return r.name + ' ' + r.place + '/' + r.siblings; }).join(', ')"));
        // Also when the answer begins in the middle.
        Assert.Equal("services 2/2", host.Text("host.outline(5, 1).rows.map(function (r) { return r.name + ' ' + r.place + '/' + r.siblings; }).join(', ')"));
    }

    [Fact]
    public void While_something_is_searched_the_folders_on_the_way_have_their_rows()
    {
        var host = At("a4").Run("host.search('three');").Go();
        Assert.Equal("0 api, 1 src, 2 app, 3 services, 4 three.cs", host.Text("gmRows().replaceAll('*', '')"));
        host.Run("toggle('app');").Go();
        Assert.Equal("0 api, 1 src, 2 app", host.Text("gmRows().replaceAll('*', '')"));
        host.Run("host.select(1, 'src/app/services/three.cs');").Go();
        Assert.Equal("three.cs", host.Text("gmGoal()"));

        host.Run("host.search('');").Go();
        Assert.Equal("0 api, 1 docs, 1 src", host.Text("gmRows().replaceAll('*', '')"));
    }

    /// <summary>A folder that was found itself is closed, and has all of its own when it is opened.</summary>
    [Theory]
    [InlineData("a1", "0 api, 1 src, 2 app, 3 parts")]
    [InlineData("a3", "0 api, 1 src, 2 app, 3 parts, 3 services")]
    public void A_folder_that_was_found_by_its_name_can_be_opened(string sha, string opened)
    {
        var host = At(sha).Run("host.search('app');").Go();
        Assert.Equal("0 api, 1 src, 2 app", host.Text("gmRows().replaceAll('*', '')"));
        host.Run("toggle('app');").Go();
        Assert.Equal(opened, host.Text("gmRows().replaceAll('*', '')"));
    }

    [Theory]
    [InlineData("src", "src")]
    [InlineData("src/app", "app")]
    [InlineData("src/app/parts", "parts")]
    [InlineData("src/app/parts/two.cs", "two.cs")]
    public void What_is_selected_on_the_map_goes_to_its_row(string path, string row)
    {
        var host = Host().Run($"host.goTo(1, 'a1'); host.select(1, '{path}');").Go();
        Assert.Equal(row, host.Text("gmGoal()"));
        Assert.Equal(row, host.Text("host.outline(0, 99).rows.filter(function (r) { return r.isSelected; }).map(function (r) { return r.name; }).join()"));
    }

    [Fact]
    public void Following_opens_the_way_and_nothing_that_the_person_closed()
    {
        var host = Host().Run("host.goTo(1, 'a1'); host.setFollowing(true);").Go();
        Assert.Equal("0 api, 1 src, 2 app, 3 parts, 4 one.cs*, 4 two.cs*", host.Text("gmRows()"));
        Assert.Equal("one.cs", host.Text("gmGoal()"));

        host.Run("toggle('app'); host.goTo(1, 'a2');").Go().Run("host.goTo(1, 'a1');").Go(3000);
        Assert.Equal("0 api, 1 src, 2 app*", host.Text("gmRows()"));
        Assert.Equal("app", host.Text("gmGoal()"));
    }

    /// <summary>The rows are cut off after two hundred in one answer; the number of the goal is that of the whole list.</summary>
    [Fact]
    public void A_file_far_down_has_its_number_among_all_rows()
    {
        var host = Host().Run("host.goTo(2, 'w1'); toggle('web'); toggle('pages'); toggle('all'); host.select(2, 'pages/all/f77/in/77.ts');").Go();
        Assert.Equal("77.ts", host.Text("gmGoal()"));
        Assert.Equal(156, host.Number("host.outline(0, 1).total")); // api, web, pages, all, its 150 folders, and one of them with a folder and the file
        Assert.Equal("in", host.Text("host.outline(last().outlineFollow.row - 1, 1).rows[0].name"));
    }
}
