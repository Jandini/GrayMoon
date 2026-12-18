using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

public sealed class WriteRepositoryFileRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; set; }

    /// <summary>Repository-relative path, validated by <c>GitRepositoryPathValidator</c>.</summary>
    [JsonPropertyName("filePath")]
    public string? FilePath { get; set; }

    /// <summary>Full file content, written as UTF-8 without a byte order mark.</summary>
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    /// <summary>When true (default) the existing bytes are compared first and the write is skipped when equal.</summary>
    [JsonPropertyName("onlyIfChanged")]
    public bool OnlyIfChanged { get; set; } = true;

    /// <summary>
    /// Compare and swap: when set, the file is written only while its current bytes have this SHA-256 (lowercase
    /// hex). Otherwise nothing is written and the response is a conflict with the current hash.
    /// </summary>
    [JsonPropertyName("expectedSha256")]
    public string? ExpectedSha256 { get; set; }

    /// <summary>Compare and swap: the file is created only when it does not exist; otherwise the response is a conflict.</summary>
    [JsonPropertyName("mustNotExist")]
    public bool MustNotExist { get; set; }

    /// <summary>
    /// Compare and delete: the file is deleted, instead of written, only while its bytes still have
    /// <see cref="ExpectedSha256"/> (required); <see cref="Content"/> is not used. A missing file is a success with
    /// nothing written; other bytes are a conflict. Folders left empty below the repository root are removed.
    /// </summary>
    [JsonPropertyName("delete")]
    public bool Delete { get; set; }
}
