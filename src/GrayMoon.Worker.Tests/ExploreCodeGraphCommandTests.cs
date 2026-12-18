using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Worker.Commands;

namespace GrayMoon.Worker.Tests;

public sealed class ExploreCodeGraphCommandTests
{
    [Fact]
    public void Search_respects_directory_boundaries_and_symbol_identity()
    {
        using var json = JsonDocument.Parse("""
            [{"node":{"id":"1","name":"Service","kind":"class","filePath":"Repo/Service.cs","startLine":7}},
             {"node":{"id":"2","name":"Service","kind":"class","filePath":"RepoOther/Service.cs","startLine":9}},
             {"node":{"id":"3","name":"Bad","kind":"class","filePath":"../Secret.cs","startLine":1}}]
            """);
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "workspace"));
        var result = ExploreCodeGraphCommand.ParseSearch(json.RootElement, root, Path.Combine(root, "Repo"));
        var node = Assert.Single(result.Nodes);
        Assert.Equal("1", node.Id);
        Assert.Equal(7, node.StartLine);
    }

    [Fact]
    public void Calls_are_directional_and_ambiguous_overloads_are_not_attributed()
    {
        var symbol = new CodeExplorerNode("root", "Run", "method", "Repo/Service.cs", 4);
        using var json = JsonDocument.Parse("""
            {"definitions":[{"roots":["root"],"callers":[{"id":"caller","name":"Main","kind":"method","filePath":"App/Program.cs","startLine":10}]}]}
            """);
        var result = new ExploreCodeGraphResponse();
        Assert.True(ExploreCodeGraphCommand.AppendCalls(json.RootElement, symbol, "callers", result));
        Assert.Equal(new CodeExplorerEdge("caller", "root"), Assert.Single(result.Edges));
        using var ambiguous = JsonDocument.Parse("""{"definitions":[{"roots":["root","overload"],"callers":[]}]}""");
        Assert.False(ExploreCodeGraphCommand.AppendCalls(ambiguous.RootElement, symbol, "callers", result));
    }
}
