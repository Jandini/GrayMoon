using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

public sealed class GetBranchActivityRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    public string? WorkspaceName { get; set; }
    public string? RepositoryName { get; set; }
    public string? Id { get; set; }
    public string? Origin { get; set; }
    public string? ParentBranch { get; set; }
    public string? ExpectedTip { get; set; }
    public bool Neutral { get; set; }
}

public sealed class GetBranchActivityDiffRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    public string? WorkspaceName { get; set; }
    public string? RepositoryName { get; set; }
    // Only immutable object identities cross the Worker boundary. Display paths remain in the App.
    public string? BeforeOid { get; set; }
    public string? AfterOid { get; set; }
    public string? BeforeMode { get; set; }
    public string? AfterMode { get; set; }
}
