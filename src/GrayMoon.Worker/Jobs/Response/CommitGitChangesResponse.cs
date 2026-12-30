using System.Text.Json.Serialization;
using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class CommitGitChangesResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("commitSha")]
    public string? CommitSha { get; set; }

    /// <summary>The one parent of the new commit; null for a first commit, a merge commit, or when it could not be read.</summary>
    [JsonPropertyName("parentSha")]
    public string? ParentSha { get; set; }

    [JsonPropertyName("snapshot")]
    public GitChangeSnapshot? Snapshot { get; set; }
}
