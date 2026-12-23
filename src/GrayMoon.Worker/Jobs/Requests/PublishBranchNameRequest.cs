using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>
/// Publishes the name of a local branch on <c>origin</c> at a commit <c>origin</c> already has. With
/// <see cref="Publish"/> false it only answers whether that is needed and possible.
/// </summary>
public sealed class PublishBranchNameRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; set; }

    /// <summary>The App's repository id; the Worker asks for the connector token with it.</summary>
    [JsonPropertyName("repositoryId")]
    public int RepositoryId { get; set; }

    [JsonPropertyName("branchName")]
    public string? BranchName { get; set; }

    /// <summary>The full commit id the local branch must be at. Only this commit is ever published.</summary>
    [JsonPropertyName("expectedSha")]
    public string? ExpectedSha { get; set; }

    /// <summary>False inspects and pushes nothing; true publishes what was inspected.</summary>
    [JsonPropertyName("publish")]
    public bool Publish { get; set; }
}
