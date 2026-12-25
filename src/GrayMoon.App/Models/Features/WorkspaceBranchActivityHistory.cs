namespace GrayMoon.App.Models;

/// <summary>One replaceable immutable range cache per context and repository. No source contents.</summary>
public sealed class WorkspaceBranchActivityHistory
{
    public int WorkspaceFeatureContextId { get; set; }
    public WorkspaceFeatureContext? WorkspaceFeatureContext { get; set; }
    public int WorkspaceRepositoryId { get; set; }
    public WorkspaceRepositoryLink? WorkspaceRepository { get; set; }
    public string? Tip { get; set; }
    public long ReadStartedUtcTicks { get; set; }
    public string Payload { get; set; } = "";
}
