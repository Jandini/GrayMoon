using System.Text.Json;
using GrayMoon.Common.Git;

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

    /// <summary>
    /// The map for everything that was not written here. A commit id that is none is left out, because nobody checks it later, and the file opens without it.
    /// A path goes on as it is: the Worker checks every one that it gets.
    /// </summary>
    public static ChangesStoredView Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Map;
        try
        {
            return JsonSerializer.Deserialize<ChangesStoredView>(raw, Json) is { File: { RepositoryId: > 0, Path.Length: > 0 } file } view
                ? view with { File = file with { Sha = IsCommit(file.Sha) ? file.Sha : null }, ReadAt = view.ReadAt is "" || IsCommit(view.ReadAt) ? view.ReadAt : null }
                : Map;
        }
        catch (JsonException)
        {
            return Map;
        }
    }

    private static bool IsCommit(string? id) => WorkspaceDefinitionTagPin.IsFullCommitHash(id) && id == id!.Trim();
}
