using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>Asks for one page of the documents catalog of a context root. Never scans.</summary>
public sealed class ReadDocumentCatalogRequest : WorkspaceCommandRequest, IWorkspaceNamedRequest
{
    /// <summary>Folder name of the context under <c>workspaceRoot</c>.</summary>
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    /// <summary>Relative path of the last row of the previous page; null for the first page.</summary>
    [JsonPropertyName("after")]
    public string? After { get; set; }

    /// <summary>Rows wanted; the Worker caps it.</summary>
    [JsonPropertyName("take")]
    public int Take { get; set; }
}

/// <summary>Asks for a scan of a context root that replaces its documents catalog.</summary>
public sealed class ReconcileDocumentCatalogRequest : WorkspaceCommandRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }
}

/// <summary>Asks for one file by its path relative to the context root.</summary>
public sealed class ReadDocumentFileRequest : WorkspaceCommandRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    /// <summary>Path relative to the context root, with <c>/</c> separators.</summary>
    [JsonPropertyName("relativePath")]
    public string? RelativePath { get; set; }

    /// <summary>True for an image: the bytes are returned as Base64 with a content type.</summary>
    [JsonPropertyName("asBase64")]
    public bool AsBase64 { get; set; }
}
