using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>
/// Deletes a removed Feature's leftover folder, or marks it pending deletion (<c>GRAYMOON-PENDING-DELETE.md</c>) when
/// files are still in use. Sent once at the end of Remove Feature, and before Create Feature reuses the same name.
/// </summary>
public sealed class CleanupFeatureFolderRequest : IWorkspaceNamedRequest
{
    /// <summary>The Workspace's Feature storage root, ending in <c>&lt;Workspace&gt;\features</c>.</summary>
    [JsonPropertyName("featureStorageRoot")]
    public string? FeatureStorageRoot { get; set; }

    /// <summary>The Feature folder, a direct child of <see cref="FeatureStorageRoot"/>.</summary>
    [JsonPropertyName("featureRootPath")]
    public string? FeatureRootPath { get; set; }

    /// <summary>Workspace name written into the marker; optional.</summary>
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    /// <summary>Feature name written into the marker; optional.</summary>
    [JsonPropertyName("featureName")]
    public string? FeatureName { get; set; }

    /// <summary>When true, retries each delete briefly (a file closing a moment later); false tries each entry once.</summary>
    [JsonPropertyName("retry")]
    public bool Retry { get; set; }

    /// <summary>When true, only a folder carrying a matching pending-delete marker is touched (Create Feature reusing a name).</summary>
    [JsonPropertyName("onlyIfMarked")]
    public bool OnlyIfMarked { get; set; }

    /// <summary>
    /// When true, nothing is deleted or marked: the answer is <c>Present</c> when anything exists at the Feature folder path
    /// and <c>Removed</c> when nothing does (Create Feature refusing a name whose folder is already taken).
    /// </summary>
    [JsonPropertyName("checkOnly")]
    public bool CheckOnly { get; set; }

    /// <summary>
    /// The worktree folders of this Feature whose removal the Worker has confirmed (absolute paths), with the Feature folder
    /// itself when the Workspace repository had its worktree there. Files are deleted only in one of these, in a folder
    /// with a pending-delete marker, or when they are GrayMoon's own; anything else may be work and is refused.
    /// </summary>
    [JsonPropertyName("removedWorktreePaths")]
    public List<string>? RemovedWorktreePaths { get; set; }
}
