using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class ResolveFeatureBaseResponse : ICommandOutcome
{
    /// <summary>False for every refusal; <see cref="BaseCommit"/> is then null.</summary>
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>One of <see cref="GrayMoon.Abstractions.Worker.ResolveFeatureBaseRefusals"/>, or null.</summary>
    [JsonPropertyName("refusal")]
    public string? Refusal { get; set; }

    [JsonPropertyName("baseCommit")]
    public string? BaseCommit { get; set; }

    /// <summary>Null when <see cref="Detached"/>.</summary>
    [JsonPropertyName("parentBranch")]
    public string? ParentBranch { get; set; }

    /// <summary>The branch the main checkout is on, when <see cref="Detached"/>. For display only. Null on a tag.</summary>
    [JsonPropertyName("sourceBranch")]
    public string? SourceBranch { get; set; }

    /// <summary>The worktree gets no branch: the repository is on a tag or read only.</summary>
    [JsonPropertyName("detached")]
    public bool Detached { get; set; }

    /// <summary>The tag the main checkout is on, or null.</summary>
    [JsonPropertyName("tag")]
    public string? Tag { get; set; }

    /// <summary>There was no candidate, or the repository does not have it, so the parent is the default branch.</summary>
    [JsonPropertyName("usedDefaultBranch")]
    public bool UsedDefaultBranch { get; set; }

    /// <summary><c>origin</c> has the parent branch now.</summary>
    [JsonPropertyName("parentOnOrigin")]
    public bool ParentOnOrigin { get; set; }

    /// <summary>This call published the name of the parent branch.</summary>
    [JsonPropertyName("published")]
    public bool Published { get; set; }

    /// <summary>The parent branch is only local and stays so, because nobody can push to the repository.</summary>
    [JsonPropertyName("parentNotPublished")]
    public bool ParentNotPublished { get; set; }

    /// <summary>
    /// The repository has no <c>origin</c> and none of the usual default branches, so the parent is the branch that the main
    /// checkout is on. <see cref="UsedDefaultBranch"/> is false then.
    /// </summary>
    [JsonPropertyName("usedCheckedOutBranch")]
    public bool UsedCheckedOutBranch { get; set; }

    /// <summary>How many commits the local parent branch has that <c>origin</c>'s does not; null when there are none.</summary>
    [JsonPropertyName("localOnlyCommits")]
    public int? LocalOnlyCommits { get; set; }
}
