using System.Text.Json.Serialization;
using GrayMoon.Abstractions.Notifications;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class CommitSyncRepositoryResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("mergeConflict")]
    public bool MergeConflict { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("branch")]
    public string? Branch { get; set; }

    [JsonPropertyName("outgoingCommits")]
    public int? OutgoingCommits { get; set; }

    [JsonPropertyName("incomingCommits")]
    public int? IncomingCommits { get; set; }

    [JsonPropertyName("defaultBranchBehind")]
    public int? DefaultBranchBehind { get; set; }

    [JsonPropertyName("defaultBranchAhead")]
    public int? DefaultBranchAhead { get; set; }

    [JsonPropertyName("hasUpstream")]
    public bool? HasUpstream { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>Pull-only: git refused the fast-forward because local changes would be overwritten. Nothing was changed.</summary>
    [JsonPropertyName("localChangesBlockPull")]
    public bool LocalChangesBlockPull { get; set; }

    /// <summary>Pull-only: the branch has commits that are not on its remote branch, so nothing was pulled.</summary>
    [JsonPropertyName("hasLocalCommits")]
    public bool HasLocalCommits { get; set; }

    /// <summary>"merge", "rebase" or "cherry-pick" when the pull was refused because one is unfinished. Nothing was changed.</summary>
    [JsonPropertyName("operationInProgress")]
    public string? OperationInProgress { get; set; }

    /// <summary>The pull left a merge open and undoing it failed, so the checkout is not as it was before the pull.</summary>
    [JsonPropertyName("mergeAbortFailed")]
    public bool MergeAbortFailed { get; set; }

    /// <summary>Full sha of HEAD after the command. Null when it could not be read.</summary>
    [JsonPropertyName("commit")]
    public string? Commit { get; set; }

    /// <summary>Full post-pull state, so the app replaces every count the pull changed instead of only the two it used to report.</summary>
    [JsonPropertyName("state")]
    public RepositoryStateSnapshot? State { get; set; }
}
