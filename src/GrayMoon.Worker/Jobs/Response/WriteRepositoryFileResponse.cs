using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class WriteRepositoryFileResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>False when the content was already identical and nothing was written.</summary>
    [JsonPropertyName("written")]
    public bool Written { get; set; }

    /// <summary>True when an expected hash or absence did not hold: nothing was written.</summary>
    [JsonPropertyName("conflict")]
    public bool Conflict { get; set; }

    /// <summary>With a conflict: the SHA-256 (lowercase hex) of the file's current bytes, or null when it does not exist.</summary>
    [JsonPropertyName("currentSha256")]
    public string? CurrentSha256 { get; set; }
}
