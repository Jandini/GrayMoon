using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class PrepareLocalSettingsFileResponse : ICommandOutcome
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>Git tracks the file: it is not personal any more and must not be written until it is untracked.</summary>
    [JsonPropertyName("tracked")]
    public bool Tracked { get; set; }

    /// <summary>A Git ignore rule (a .gitignore or the local exclude) covers the file.</summary>
    [JsonPropertyName("ignored")]
    public bool Ignored { get; set; }

    /// <summary>This call added the file to the local Git exclude.</summary>
    [JsonPropertyName("excludeAdded")]
    public bool ExcludeAdded { get; set; }
}
