using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>
/// Computes GitVersion for the tip of <c>origin/{branch}</c> without checking out that branch
/// (<c>dotnet-gitversion /b &lt;branch&gt; /c &lt;sha&gt; /nofetch</c>). Caller must have fetched recently, and the
/// local branch of that name must contain the remote tip.
/// </summary>
public sealed class GetGitVersionAtDefaultTipRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; set; }

    /// <summary>
    /// The branch whose remote tip is versioned: the base a Feature's pull request merged into. Null for the
    /// repository's default branch.
    /// </summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; set; }
}
