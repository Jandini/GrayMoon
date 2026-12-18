using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>
/// Checks, before a personal settings file is written, that Git will not pick it up: whether the file is tracked and
/// whether it is ignored. With <see cref="AddExclude"/> a file that is neither gets an entry in the repository's local
/// Git exclude (<c>info/exclude</c> of the common Git folder), which changes no tracked file.
/// </summary>
public sealed class PrepareLocalSettingsFileRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; set; }

    /// <summary>A file name in the repository root, validated by <c>GitRepositoryPathValidator</c>.</summary>
    [JsonPropertyName("filePath")]
    public string? FilePath { get; set; }

    [JsonPropertyName("addExclude")]
    public bool AddExclude { get; set; }
}
