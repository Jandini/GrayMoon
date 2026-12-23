using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class PublishBranchNameResponse : ICommandOutcome
{
    /// <summary>False for every verdict that stands in the way: unpushed commits, moved, changed on the remote, failed.</summary>
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>One of <see cref="GrayMoon.Abstractions.Worker.PublishBranchNameVerdicts"/>.</summary>
    [JsonPropertyName("verdict")]
    public string? Verdict { get; set; }

    /// <summary>With the verdict <c>UnpushedCommits</c>, how many commits of the branch are on no <c>origin</c> branch.</summary>
    [JsonPropertyName("unpushedCommits")]
    public int? UnpushedCommits { get; set; }
}
