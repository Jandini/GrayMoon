using Xunit.Abstractions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// The largest size the design was made for, in the browser modules: 200 repositories, 2,000 commits, 50,000 paths, 8,000 of them in one commit. The limit for
/// the work is a number of statements and not a time, so it is the same on a slow machine. The interpreter of these tests is about a hundred times slower than
/// a browser, so the layout is measured in its two parts: one repository of that Workspace, and 200 small repositories.
/// </summary>
[Trait("Category", "BranchActivityScript")]
public sealed class ActivityLimitScriptTests(ITestOutputHelper output)
{
    private const string Workspace = """
        function gmLargest(repositoryCount, commitCount) {
            var repositories = [], number = 0;
            for (var r = 0; r < repositoryCount; r++) {
                var commits = [];
                for (var c = 0; c < commitCount; c++, number++) {
                    var count = number === 777 ? 8000 : number % 1999 < 21 ? 22 : 21, files = [];
                    for (var f = 0; f < count; f++) files.push('A src/Company.Service/Area' + f % 12 + '/Feature' + c + '/SomeTypicalClassName' + f + '.cs');
                    commits.push({ sha: 'sha-' + r + '-' + c, at: number * 37 % 100000, files: files });
                }
                repositories.push({ id: r + 1, name: 'company-service-' + r, level: r % 6, dependsOn: [1, 2, 3].map(function (d) { return r + 1 - d * 7; }).filter(function (d) { return d > 0; }), commits: commits });
            }
            return repositories;
        }
        """;

    /// <summary>Each limit has some room above what the script needs today.</summary>
    private static ActivityScripts Within(int statements, string prepare) => new ActivityScripts(statements).Run(Workspace).Run(prepare);

    [Fact]
    public void The_data_of_the_largest_workspace_is_read_within_its_limits()
    {
        var scripts = Within(5_000_000, "var data = gmData('g', gmLargest(200, 10));");
        scripts.Run("var model = gmModel(data);").Run("M.seek(model, model.stepCount);").Run("var found = M.search(model, 'name20 area8', 50);");

        Assert.Equal(2000, scripts.Number("model.stepCount"));
        Assert.InRange(scripts.Number("model.isFile.reduce(function (n, f) { return n + f; }, 0)"), 45_000, 55_000);
        Assert.Equal(50, scripts.Number("found.items.length"));
        // A jump adds up at most one checkpoint interval, and the checkpoints stay below their limit of memory.
        Assert.True(scripts.Is("M.seek(model, 700) === 700 && M.seek(model, 1999) === 1999"));
        Assert.InRange(scripts.Number("model.checkpoints.length"), 2, 9);
    }

    [Fact]
    public void One_repository_of_the_largest_workspace_is_arranged_within_its_limits()
    {
        var scripts = Within(3_000_000, "var model = gmModel(gmData('g', gmLargest(1, 10)));");
        scripts.Run("var layout = L.create(model, null);");

        Assert.InRange(scripts.Number("layout.bubbles.length"), 120, 140);
        output.WriteLine($"bubbles {scripts.Number("layout.bubbles.length")}");
    }

    [Fact]
    [Trait("Category", "Long")]
    public void Two_hundred_repositories_are_arranged_and_drawn_within_their_limits()
    {
        var scripts = Within(80_000_000, "var model = gmModel(gmData('g', gmLargest(200, 1))); M.seek(model, model.stepCount);");
        scripts.Run("var layout = L.create(model, null);");
        scripts.Run("var scene = gmScene(model, layout), most = 0, labels = 0;");
        foreach (var zoom in new[] { 1, 3, 9, 30, 90 })
            scripts.Run($"S.update(scene, gmView(layout, null, {zoom}), 0); most = Math.max(most, scene.list.nodes.count); labels = Math.max(labels, scene.list.labels.count);");
        output.WriteLine($"most nodes {scripts.Number("most")}, most labels {scripts.Number("labels")}");

        Assert.Equal(0, scripts.Number("gmOverlaps(layout)"));
        Assert.Equal(200, scripts.Number("(S.update(scene, gmView(layout), 0), gmNodes(scene)).filter(function (n) { return n.style.startsWith('area'); }).length"));
        Assert.InRange(scripts.Number("most"), 200, 15_000);
        Assert.InRange(scripts.Number("labels"), 20, 220);
        // Stored for every Workspace and Feature.
        Assert.InRange(scripts.Number("JSON.stringify(L.snapshot(layout)).length"), 1, 32 * 1024);
    }
}
