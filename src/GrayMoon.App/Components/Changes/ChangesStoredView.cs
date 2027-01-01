using System.Text.Json;

namespace GrayMoon.App.Components.Changes;

/// <summary>
/// What the browser keeps of the right side of the page for one context, so that a reload shows it again. The stop is not in it: the map keeps that, and
/// the file follows it.
/// </summary>
/// <param name="File">The file that is open, or was last.</param>
/// <param name="ReadAt"><see cref="ViewerDocument.ReadAt"/> of its text, to find the commit that took the changes meanwhile.</param>
/// <param name="IsFileShown">Else the map.</param>
public sealed record ChangesStoredView(ViewerFile? File, string? ReadAt, bool IsFileShown)
{
    public static ChangesStoredView Map { get; } = new(null, null, IsFileShown: false);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <summary>The map for everything that was not written here.</summary>
    public static ChangesStoredView Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Map;
        try
        {
            return JsonSerializer.Deserialize<ChangesStoredView>(raw, Json) is { File: { RepositoryId: > 0, Path.Length: > 0 } } view ? view : Map;
        }
        catch (JsonException)
        {
            return Map;
        }
    }
}
