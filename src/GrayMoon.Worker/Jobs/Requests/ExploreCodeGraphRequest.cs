using GrayMoon.Abstractions.Worker;

namespace GrayMoon.Worker.Jobs.Requests;

public sealed class ExploreCodeGraphRequest
{
    public string? Root { get; set; }
    public string? Scope { get; set; }
    public string? ProjectFile { get; set; }
    public string Operation { get; set; } = "status";
    public string? Search { get; set; }
    public CodeExplorerNode? Symbol { get; set; }
}
