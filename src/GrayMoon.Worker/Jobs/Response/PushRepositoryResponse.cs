using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class PushRepositoryResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>The pull left a merge open that could not be undone, or another merge has taken its place. A merge is open in the checkout.</summary>
    [JsonPropertyName("mergeAbortFailed")]
    public bool MergeAbortFailed { get; set; }

    /// <summary>With <see cref="MergeAbortFailed"/>: the folder of the checkout. The App can get this answer when nobody waits for it any more.</summary>
    [JsonPropertyName("mergeLeftOpenIn")]
    public string? MergeLeftOpenIn { get; set; }
}
