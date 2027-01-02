namespace GrayMoon.App.Tests.Activity;

/// <summary><c>goTo</c> of the map says whether the commit is on the timeline: who asked for it waits for the map to arrive there.</summary>
[Trait("Category", "Slow")]
public sealed class ActivityGoToCommitScriptTests
{
    [Fact]
    public void A_commit_that_is_not_on_the_timeline_is_said_and_the_map_stays()
    {
        var host = new HostScripts("""
            gmData('g1', [{ id: 1, name: 'api', dependsOn: [], commits: [{ sha: 'c1', at: 1000, files: ['A a.cs'] }, { sha: 'c2', at: 2000, files: ['M a.cs'] }] }], 1000)
            """);
        host.Open().Go(8600);

        host.Run("var found = host.goTo(1, 'c1');").Go(3000);
        Assert.True(host.Is("found === true && last().moment.sha === 'c1'"));

        host.Run("var unknown = host.goTo(1, 'c9'), elsewhere = host.goTo(2, 'c2');").Go(3000);
        Assert.True(host.Is("unknown === false && elsewhere === false && last().moment.sha === 'c1'"));
    }

    private const string Ahead = """
        function gmApi(generation, count) {
            return gmData(generation, [{ id: 1, name: 'api', dependsOn: [], commits: [1, 2].slice(0, count).map(function (n) { return { sha: 'c' + n, at: n * 1000, files: ['M a.cs'] }; }) }], 1000);
        }
        """;

    /// <summary>The page hears of a commit before the map. Who asks for the newest data is told when the map has it.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("host.load();")] // it is being read, and that answer can be older than the question
    public void With_the_newest_data_a_commit_is_there_that_was_not_before(string before)
    {
        var host = new HostScripts().Run(Ahead + "server.data = gmApi('g1', 1);").Open().Go(8600);
        host.Run(before + "server.data = gmApi('g2', 2); var was = host.goTo(1, 'c2'), is = null; host.newest().then(function () { is = host.goTo(1, 'c2'); });");
        Assert.True(host.Is("was === false && is === null"));

        host.Go(3000);

        Assert.True(host.Is("is === true && last().moment.sha === 'c2'"));
    }

    /// <summary>Nobody waits for ever: not when the App does not answer, and not when the map ends.</summary>
    [Theory]
    [InlineData("server.change = function () { return { status: 500, body: {} }; };", "")]
    [InlineData("server.change = function () { return 'never'; };", "host.dispose();")]
    public void The_wait_for_the_newest_data_ends_also_without_any(string answer, string then)
    {
        var host = new HostScripts().Run(Ahead + "server.data = gmApi('g1', 1);").Open().Go(8600);

        host.Run(answer + "var isOver = false; host.newest().then(function () { isOver = true; });").Go(200).Run(then).Go(200);

        Assert.True(host.Is("isOver"));
        if (then.Length > 0)
            Assert.True(host.Is("host.newest() === null")); // a map that has ended answers nothing, and nobody waits
    }
}
