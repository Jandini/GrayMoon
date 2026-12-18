namespace GrayMoon.Abstractions.Worker;

/// <summary>Provider-neutral, bounded code graph slice. File paths are relative to the active context root.</summary>
public sealed class ExploreCodeGraphResponse
{
    public string Outcome { get; set; } = "Unavailable";
    public string? Message { get; set; }
    public bool Truncated { get; set; }
    public bool Stale { get; set; }
    public List<CodeExplorerNode> Nodes { get; set; } = [];
    public List<CodeExplorerEdge> Edges { get; set; } = [];
}

public sealed record CodeExplorerNode(string Id, string Name, string Kind, string FilePath, int StartLine);

public sealed record CodeExplorerEdge(string Source, string Target);
