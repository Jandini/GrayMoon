using System.Text.Json.Serialization;
using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>A read of Git objects in one repository of a context. None of them reads or changes the checkout.</summary>
public abstract class GitRevisionRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; set; }
}

public sealed class GetGitBranchHistoryRequest : GitRevisionRequest
{
    [JsonPropertyName("range")]
    public GitBranchHistoryRequest? Range { get; set; }
}

public sealed class CompareGitRevisionsRequest : GitRevisionRequest
{
    /// <summary>Null compares with the empty tree (a root commit).</summary>
    [JsonPropertyName("fromSha")]
    public string? FromSha { get; set; }

    [JsonPropertyName("toSha")]
    public string? ToSha { get; set; }

    [JsonPropertyName("offset")]
    public int Offset { get; set; }
}

public sealed class GetGitRevisionFileDiffRequest : GitRevisionRequest
{
    [JsonPropertyName("fromSha")]
    public string? FromSha { get; set; }

    [JsonPropertyName("toSha")]
    public string? ToSha { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>Path on the old side of a rename or a copy.</summary>
    [JsonPropertyName("originalPath")]
    public string? OriginalPath { get; set; }
}

public sealed class GetGitRevisionTreeRequest : GitRevisionRequest
{
    [JsonPropertyName("sha")]
    public string? Sha { get; set; }

    /// <summary>Null or empty for the root of the repository.</summary>
    [JsonPropertyName("folderPath")]
    public string? FolderPath { get; set; }

    [JsonPropertyName("offset")]
    public int Offset { get; set; }
}

public sealed class GetGitRevisionFileRequest : GitRevisionRequest
{
    [JsonPropertyName("sha")]
    public string? Sha { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }
}

public sealed class QueryCodeSymbolsRequest : GitRevisionRequest
{
    [JsonPropertyName("kind")]
    public CodeSymbolQueryKind Kind { get; set; }

    /// <summary>The name to search for, or the symbol whose callers or callees are wanted.</summary>
    [JsonPropertyName("text")]
    public string? Text { get; set; }

    /// <summary>Path in the repository: the file whose symbols are wanted, or the one that defines the symbol. Not used by a search.</summary>
    [JsonPropertyName("filePath")]
    public string? FilePath { get; set; }

    /// <summary>The commit the page shows; null for the current code.</summary>
    [JsonPropertyName("sha")]
    public string? Sha { get; set; }
}
