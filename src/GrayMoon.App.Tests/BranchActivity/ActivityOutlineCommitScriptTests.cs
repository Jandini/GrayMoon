namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>With "This commit" the tree of the outline holds only what the shown commit changed (<c>ofCommit</c> in <c>activity-host.js</c>).</summary>
public sealed class ActivityOutlineCommitScriptTests
{
    private static HostScripts Host() => new HostScripts("""
        gmData('g1', [
            { id: 1, name: 'api', dependsOn: [], commits: [
                { sha: 'a1', at: 1000, subject: 'Begin', by: 'Ada', files: ['A src/core/reader.cs', 'A src/core/writer.cs', 'A docs/guide.md'] },
                { sha: 'a2', at: 2000, subject: 'Faster', by: 'Bob', files: ['M src/core/reader.cs', 'D docs/guide.md', 'A src/web/one.ts'] },
                { sha: 'a3', at: 3000, subject: 'Merge', by: 'Bob', files: [] }] },
            { id: 2, name: 'web', dependsOn: [], commits: [{ sha: 'w1', at: 4000, subject: 'Pages', by: 'Ada', files: ['A pages/reader.ts', 'A pages/view.ts'] }] }], 1000)
        """).Open(9000).Run("""
        host.goLive(); host.goLive(); gmList('files', 30);
        function rows() { return host.outline(0, 99).rows.map(function (r) { return r.depth + ' ' + r.name + ' ' + (r.kind === 'File' ? r.change : r.touchedCount + (r.canExpand ? r.isExpanded ? '-' : '+' : '')); }).join(', '); }
        """).Go(3000).Run("host.pause(); host.setFollowing(false);").Go();

    private const string Second = "0 api 3-, 1 docs 1-, 2 guide.md 3, 1 src 2-, 2 core 1-, 3 reader.cs 2, 2 web 1-, 3 one.ts 1";

    [Fact]
    public void The_tree_has_the_files_of_the_shown_commit_with_its_numbers_and_letters_and_all_is_open()
    {
        var host = Host().Run("host.goTo(1, 'a2');").Go(1000);
        var before = host.Text("gmRows()");
        host.Run("var version = last().outlineVersion; host.setShowsCommit(true);").Go(1000);
        Assert.Equal(Second, host.Text("rows()"));
        Assert.True(host.Is("last().outlineCommit !== '' && version !== last().outlineVersion"));
        // All of it is of the commit, so nothing is marked as that, and what is not committed is no part of it.
        Assert.True(host.Is("host.outline(0, 99).rows.every(function (r) { return !r.isCurrent && r.uncommitted === null; })"));
        host.Run("host.goTo(1, 'a1');").Go(1000);
        Assert.Equal("0 api 3-, 1 docs 1-, 2 guide.md 1, 1 src/core 2-, 2 reader.cs 1, 2 writer.cs 1", host.Text("rows()"));
        // A merge without files of its own, and before the first commit the tree of always.
        host.Run("host.goTo(1, 'a3');").Go(1000);
        Assert.Equal("0 true", host.Text("host.outline(0, 9).total + ' ' + (last().outlineCommit !== '')"));
        host.Run("host.first();").Go(3000);
        Assert.Equal("2 false", host.Text("host.outline(0, 9).total + ' ' + (last().outlineCommit !== '')"));

        host.Run("host.goTo(1, 'a2'); host.setShowsCommit(false);").Go(1000);
        Assert.Equal(before, host.Text("gmRows()"));
        Assert.False(host.Is("last().outlineCommit !== ''"));
    }

    /// <summary>What the person opens and closes in one of the two is not about the other.</summary>
    [Fact]
    public void Folders_keep_what_the_person_did_with_them_in_each_of_the_two()
    {
        var host = Host().Run("host.goTo(1, 'a2'); host.toggleOutline(1, ''); host.toggleOutline(1, 'src');").Go(1000);
        var branch = host.Text("gmRows()");
        host.Run("host.setShowsCommit(true);").Go();
        host.Run("host.toggleOutline(1, 'src/core'); host.toggleOutline(1, 'docs');").Go();
        const string Closed = "0 api 3-, 1 docs 1+, 1 src 2-, 2 core 1+, 2 web 1-, 3 one.ts 1";
        Assert.Equal(Closed, host.Text("rows()"));

        host.Run("host.setShowsCommit(false);").Go();
        Assert.Equal(branch, host.Text("gmRows()"));
        host.Run("host.setShowsCommit(true); host.toggleOutline(1, 'docs');").Go();
        Assert.Equal(Closed.Replace("1 docs 1+", "1 docs 1-, 2 guide.md 3"), host.Text("rows()"));
        // A selection on the map comes into view also from below a closed folder; one of another commit changes nothing.
        host.Run("host.select(1, 'src/core/reader.cs');").Go();
        Assert.Equal(Second, host.Text("rows()"));
        Assert.Equal("reader.cs", host.Text("gmGoal()"));
        host.Run("var was = last().outlineFollow.number; host.select(1, 'src/core/writer.cs');").Go();
        Assert.Equal(Second, host.Text("rows()"));
        Assert.True(host.Is("last().outlineFollow === null || last().outlineFollow.number === was"));
    }

    [Fact]
    public void The_search_finds_in_the_files_of_the_commit()
    {
        var host = Host().Run("host.setShowsCommit(true); host.goTo(1, 'a2'); host.search('reader');").Go(1000);
        Assert.Equal("0 api 3-, 1 src/core 1-, 2 reader.cs 2", host.Text("rows()"));
        Assert.Equal("1 2", host.Text("last().search.files + ' ' + last().search.total"));
        host.Run("host.goTo(2, 'w1'); host.pause();").Go(1000);
        Assert.Equal("0 web 2-, 1 pages 2-, 2 reader.ts 1", host.Text("rows()"));
        host.Run("host.goTo(1, 'a3');").Go(1000);
        Assert.Equal("0 0", host.Text("last().search.files + ' ' + host.outline(0, 1).total"));
        host.Run("host.goTo(1, 'a2'); host.search('');").Go(1000);
        Assert.Equal(Second, host.Text("rows()"));
    }

    [Fact]
    public void Live_has_the_tree_of_always()
    {
        var host = Host().Run("host.setShowsCommit(true); host.goTo(2, 'w1'); host.pause();").Go(1000);
        Assert.Equal(4, host.Number("host.outline(0, 99).total"));
        host.Run("host.goLive();").Go(3000);
        Assert.True(host.Is("last().playback.state === 'Live' && last().showsCommit && last().outlineCommit === ''"));
        Assert.Contains("0 api", host.Text("gmRows()"));
        host.Run("host.pause();").Go(1000);
        Assert.Equal("0 web 2-, 1 pages 2-, 2 reader.ts 1, 2 view.ts 1", host.Text("rows()"));
    }

    /// <summary>The next visit has what the person closed in each of the two.</summary>
    [Fact]
    public void What_was_closed_in_a_commit_is_closed_after_coming_back()
    {
        var host = Host().Run("host.setShowsCommit(true); host.goTo(1, 'a2'); host.toggleOutline(1, 'src/core'); host.toggleOutline(1, 'docs'); host.toggleOutline(1, 'docs');").Go(1000);
        const string Closed = "0 api 3-, 1 docs 1-, 2 guide.md 3, 1 src 2-, 2 core 1+, 2 web 1-, 3 one.ts 1";
        Assert.Equal(Closed, host.Text("rows()"));
        host.Run("host.dispose(); gmMount();").Go(3000);
        Assert.Equal("a2 true", host.Text("last().moment.sha + ' ' + last().showsCommit"));
        Assert.Equal(Closed, host.Text("rows()"));
        // One that opened again for a selection is open the next time too.
        host.Run("host.select(1, 'src/core/reader.cs');").Go(1000).Run("host.dispose(); gmMount();").Go(3000);
        Assert.Equal(Second, host.Text("rows()"));
    }

    /// <summary>Which commit it is does not depend on what else came into the data: nothing begins at the top again.</summary>
    [Fact]
    public void Entries_that_no_commit_changed_and_newer_data_are_not_another_commit()
    {
        var host = Host().Run("""
            server.data.manifest.repositories.forEach(function (r, i) { r.tipSha = ['a3', 'w1'][i]; r.anchorSha = 'start'; }); host.load();
            server.change = function (url) { return /\/tree\//.test(url) ? { status: 200, body: { schemaVersion: 1, repositoryId: 1, sha: 'a3', folder: 'src/core', entries: [{ name: 'quiet.cs', kind: 'File' }], nextOffset: null } } : null; };
            host.setShowsCommit(true); host.goTo(1, 'a2'); host.setFollowing(true);
            """).Go(3000);
        Assert.Equal("0", host.Text("String(last().outlineFollow.row)"));
        host.Run("var was = last(), problem = null; host.openFolder(1, 'src/core').then(function (p) { problem = p; });").Go(3000);
        Assert.Equal(" true", host.Text("problem + ' ' + (was.outlineVersion !== last().outlineVersion)"));
        Assert.Equal("true true", host.Text("(was.outlineCommit === last().outlineCommit) + ' ' + (was.outlineFollow.number === last().outlineFollow.number)"));
        host.Run("server.data = JSON.parse(JSON.stringify(server.data).replaceAll('g1', 'g2')); host.load();").Go(3000);
        Assert.Equal("true true", host.Text("(was.outlineCommit === last().outlineCommit) + ' ' + (was.outlineFollow.number === last().outlineFollow.number)"));
        host.Run("host.goTo(1, 'a1');").Go(3000);
        Assert.Equal("false false", host.Text("(was.outlineCommit === last().outlineCommit) + ' ' + (was.outlineFollow.number === last().outlineFollow.number)"));
    }

    /// <summary>In a replay every commit begins at the top of its list, and those that are too quick to be seen are one list, as they are one light on the map.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void The_tree_goes_with_the_commits_of_a_replay(int speed)
    {
        var host = new HostScripts("gmData('g1', [{ id: 1, name: 'api', dependsOn: [], commits: gmRange(0, 40).map(function (i) { return { sha: 'a' + i, at: 1000 * (i + 1), subject: 'S', by: 'Ada', files: ['A src/f' + i + '.cs', 'A docs/g' + i + '.md'] }; }) }], 1000)")
            .Open(60000).Run($"host.goLive(); host.goLive(); gmList('files', 30); host.setShowsCommit(true); host.setSpeed({speed}); host.setFollowing(true);").Go(3000).Run("host.replay();");
        var lists = new List<string>();
        var goals = new HashSet<double>();
        for (var i = 0; i < 1200 && (i < 5 || host.Is("last().playback.state === 'Playing'")); i++)
        {
            host.Go(50);
            if (!host.Is("last().outlineCommit !== ''"))
                continue;
            var files = host.Text("host.outline(0, 200).rows.filter(function (r) { return r.name.startsWith('f'); }).map(function (r) { return r.name.slice(1, -3); }).join()");
            Assert.NotEqual("", files);
            if (lists.Count == 0 || lists[^1] != files)
                lists.Add(files);
            if (host.Is("last().outlineFollow === null"))
                continue;
            Assert.Equal(0, host.Number("last().outlineFollow.row"));
            goals.Add(host.Number("last().outlineFollow.number"));
        }

        Assert.True(goals.Count > 1, $"It went to {goals.Count} commits.");

        // Each file once, and in order: no list comes back.
        Assert.Equal(Enumerable.Range(0, 40), lists.SelectMany(l => l.Split(',').Select(int.Parse).Order()));
        Assert.Equal(speed == 1, lists.All(l => !l.Contains(',')));
    }
}
