using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

public sealed class GetHostInfoRequest
{
    /// <summary>
    /// The only CLI to check for the <c>cursor</c> AI provider: <c>cursor-agent</c> or <c>grok</c>, as the person chose
    /// it. Null checks the provider's names in their own order and uses the first one found.
    /// </summary>
    [JsonPropertyName("cursorCliName")]
    public string? CursorCliName { get; set; }
}
