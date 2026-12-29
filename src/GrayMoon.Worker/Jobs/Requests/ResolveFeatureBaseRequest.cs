using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>Asks for the parent branch and the base commit of a repository that joins an existing Feature.</summary>
public sealed class ResolveFeatureBaseRequest : WorkspaceCommandRequest, IRepositoryNamedRequest, IWorkspaceNamedRequest
{
    [JsonPropertyName("workspaceName")]
    public string? WorkspaceName { get; set; }

    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; set; }

    /// <summary>The App's repository id; the Worker asks for the connector token with it.</summary>
    [JsonPropertyName("repositoryId")]
    public int RepositoryId { get; set; }

    /// <summary>The parent branch the members of the Feature agree on, or null when there is none.</summary>
    [JsonPropertyName("candidateParentBranch")]
    public string? CandidateParentBranch { get; set; }

    /// <summary>The branch the new worktree gets.</summary>
    [JsonPropertyName("featureBranch")]
    public string? FeatureBranch { get; set; }

    /// <summary>The repository is read only in the Workspace: its worktree stays at the HEAD of the main checkout.</summary>
    [JsonPropertyName("readOnly")]
    public bool ReadOnly { get; set; }

    /// <summary>Consent to publish the name of a parent branch that is only local.</summary>
    [JsonPropertyName("publishParentBranch")]
    public bool PublishParentBranch { get; set; }

    /// <summary>
    /// Nobody can push to this repository (it is archived). A parent branch that is only local is then no reason to refuse:
    /// the worktree starts at its tip, and nothing is published.
    /// </summary>
    [JsonPropertyName("cannotBePushed")]
    public bool CannotBePushed { get; set; }
}
