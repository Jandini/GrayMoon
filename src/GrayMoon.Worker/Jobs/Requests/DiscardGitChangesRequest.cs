using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

public sealed class DiscardGitChangesRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; set; }

    /// <summary><see cref="GrayMoon.Common.Git.GitChangeOperationScope"/> as an int.</summary>
    [JsonPropertyName("scope")]
    public int Scope { get; set; }

    [JsonPropertyName("paths")]
    public IReadOnlyList<string>? Paths { get; set; }

    /// <summary>For a folder or a repository: the only files that may be discarded. Null is no list, and an empty one discards nothing.</summary>
    [JsonPropertyName("confirmedPaths")]
    public IReadOnlyList<string>? ConfirmedPaths { get; set; }
}
