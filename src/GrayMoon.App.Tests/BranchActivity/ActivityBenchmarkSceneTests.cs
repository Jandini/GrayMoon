using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// The benchmark in <c>dev/activity-benchmark</c> draws with the renderer of the App and a scene of its own (<c>page/scene.js</c>). A renderer that reads something the
/// stand-in does not have cannot draw there, and nobody would see it before the next measurement.
/// </summary>
public sealed class ActivityBenchmarkSceneTests
{
    private static readonly string StandIn = Path.Combine(ConventionSource.RepositoryRoot(), "dev", "activity-benchmark", "page", "scene.js");
    private static readonly string Renderer = Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-renderer.js");

    private static ActivityScripts Scripts() => new ActivityScripts().Run("var product = window.grayMoonActivity.scene;").Run(File.ReadAllText(StandIn)).Run("var own = window.grayMoonActivity.scene;");

    [Fact]
    public void The_scene_of_the_benchmark_gives_the_renderer_the_same_columns_as_that_of_the_App()
    {
        // The name of each list with its columns and their types. `unnamed` is for the lists beside the map and not for a renderer.
        var scripts = Scripts().Run("""
            function shapeOf(list) {
                return Object.keys(list).filter(function (part) { return part !== 'unnamed'; }).sort().flatMap(function (part) {
                    if (typeof list[part] !== 'object') return [part + ' ' + typeof list[part]];
                    return Object.keys(list[part]).filter(function (c) { return typeof list[part][c] === 'object'; }).sort().map(function (c) { return part + '.' + c + ' ' + list[part][c].constructor.name; });
                });
            }
            """);
        var ofTheApp = scripts.Get<string[]>("shapeOf(product.create({ repoCount: 0 }, {}).list)");
        Assert.Contains("nodes.x Float32Array", ofTheApp);
        Assert.Equal(ofTheApp, scripts.Get<string[]>("shapeOf(own.create({ repoCount: 0 }, {}).list)"));
    }

    [Fact]
    public void The_scene_of_the_benchmark_has_the_constants_that_the_renderer_reads_and_counts_with_the_styles_of_the_App()
    {
        var scripts = Scripts();
        var names = Regex.Matches(File.ReadAllText(Renderer), @"activity\.scene\.(\w+)").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Contains("BESIDE_PX", names);
        foreach (var name in names)
            Assert.Equal($"{name} {scripts.Text($"JSON.stringify(product.{name})")}", $"{name} {scripts.Text($"String(JSON.stringify(own.{name}))")}");

        string[] types = ["repository", "folder", "file", "aggregate", "aggregate-live"], changes = ["", "-added", "-modified", "-deleted", "-touched-unchanged", "-transient"];
        Assert.Equal([0, 1, 2, 3, 5, 6], scripts.Get<int[]>("[own.TYPE.repository, own.TYPE.folder, own.TYPE.file, own.TYPE.aggregate, own.TYPE.cluster, own.CHANGES]"));
        Assert.Equal([.. types.SelectMany(type => changes.Select(change => type + change)), "area", "area-active"], scripts.Get<string[]>("product.NODE_STYLES.slice(0, 32)"));
        Assert.Equal(["folder", "file", "dependency"], scripts.Get<string[]>("product.EDGE_STYLES.slice(0, 3)"));
        Assert.Equal("match", scripts.Text("product.RING_STYLES[0]"));
        Assert.Equal(["repository", "path", "highlighted"], scripts.Get<string[]>("product.LABEL_STYLES.slice(0, 3)"));
        Assert.Equal(["none", "renamed", "copied", "type-changed", "conflict"], scripts.Get<string[]>("product.SIGNS"));
        Assert.Equal("saved", scripts.Text("product.PULSE_STYLES[own.SAVED]"));
    }
}
