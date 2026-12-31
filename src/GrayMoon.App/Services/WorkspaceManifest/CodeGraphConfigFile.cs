using System.Text.Json;
using System.Text.Json.Nodes;

namespace GrayMoon.App.Services.WorkspaceManifest;

/// <summary>The new text of <c>codegraph.json</c>, or why there is none.</summary>
public readonly record struct CodeGraphConfigEdit(string? Content, string? Problem = null);

/// <summary>
/// Maintains <c>codegraph.json</c> in the Workspace repository. The source repositories are git-ignored there (see
/// <see cref="ManagedGitIgnoreSection"/>) and CodeGraph skips git-ignored folders, so <c>include</c> lists each of them
/// (<c>Name/</c>). GrayMoon owns <c>include</c>. The file belongs to CodeGraph: GrayMoon keeps every other property as it
/// is and stores nothing of its own there. Output is 2-space indented with a trailing newline; LF line endings, unless
/// the existing file already uses CRLF, which is kept.
/// <para>
/// <c>include</c> also overrides the <c>.gitignore</c> of each listed repository, so build output would be indexed. The
/// setting <c>codegraphExcludeBuildOutput</c> of GrayMoon's own files decides about <see cref="BuildOutputPatterns"/> in
/// <c>exclude</c>: true adds them, false removes them, no value leaves <c>exclude</c> alone.
/// </para>
/// </summary>
public static class CodeGraphConfigFile
{
    public const string FilePath = "codegraph.json";
    public const string IncludePropertyName = "include";
    public const string ExcludePropertyName = "exclude";

    /// <summary>The entries of <c>exclude</c> that the setting controls: build output folders at every depth.</summary>
    public static IReadOnlyList<string> BuildOutputPatterns { get; } = ["**/bin/", "**/obj/"];

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>
    /// The file with <c>include</c> for these repositories and <c>exclude</c> as <paramref name="excludeBuildOutput"/> says.
    /// A hand-edited file that cannot be changed safely gives a problem and no content; it is never overwritten just to fix it.
    /// </summary>
    public static CodeGraphConfigEdit Apply(
        string? existingContent, IEnumerable<string> sourceRepositoryNames, bool? excludeBuildOutput = null)
    {
        ArgumentNullException.ThrowIfNull(sourceRepositoryNames);

        return Edit(existingContent, excludeBuildOutput, root =>
        {
            var include = new JsonArray();
            foreach (var name in Folders(sourceRepositoryNames))
                include.Add(name + "/");

            // Replace in place, whatever its casing, so the property keeps its position in a hand-edited file.
            root[KeyOf(root, IncludePropertyName) ?? IncludePropertyName] = include;
        });
    }

    /// <summary>
    /// The file with only the build output entries of <c>exclude</c> changed, or the same text, byte for byte, when the
    /// entries are already right: a save that changes nothing does not reformat a file that people edit.
    /// </summary>
    public static CodeGraphConfigEdit ApplyBuildOutput(string existingContent, bool? excludeBuildOutput) =>
        excludeBuildOutput is null ? new(existingContent) : Edit(existingContent, excludeBuildOutput, change: null);

    private static CodeGraphConfigEdit Edit(string? existingContent, bool? excludeBuildOutput, Action<JsonObject>? change)
    {
        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingContent))
            root = new JsonObject();
        else if (TryParseObject(existingContent) is { } parsed)
            root = parsed;
        else
            return new(null, $"{FilePath} is not a valid JSON object; fix it by hand.");

        change?.Invoke(root);
        var patternsChanged = false;
        if (excludeBuildOutput is { } exclude && !TrySetBuildOutput(root, exclude, out patternsChanged))
            return new(null, $"\"{ExcludePropertyName}\" in {FilePath} is not a list; fix it by hand.");
        if (change is null && !patternsChanged)
            return new(existingContent);

        var json = root.ToJsonString(WriteOptions).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        // An existing file that uses CRLF keeps it, so a rewrite with the same content is byte-identical and git
        // sees no change. New files and LF files get LF.
        return new(existingContent is not null && existingContent.Contains("\r\n", StringComparison.Ordinal)
            ? json.Replace("\n", "\r\n", StringComparison.Ordinal)
            : json);
    }

    /// <summary>False when <c>exclude</c> is there and is not a list.</summary>
    private static bool TrySetBuildOutput(JsonObject root, bool excluded, out bool changed)
    {
        changed = false;
        var key = KeyOf(root, ExcludePropertyName) ?? ExcludePropertyName;
        if (root[key] is not (null or JsonArray))
            return false;

        var exclude = root[key] as JsonArray;
        if (exclude is null)
        {
            if (!excluded)
                return true;
            root[key] = exclude = new JsonArray();
        }

        foreach (var pattern in BuildOutputPatterns)
        {
            var entries = exclude.Where(entry => IsText(entry, pattern)).ToList();
            foreach (var entry in entries.Skip(excluded ? 1 : 0))
                changed |= exclude.Remove(entry);
            if (excluded && entries.Count == 0)
            {
                exclude.Add(pattern);
                changed = true;
            }
        }

        // An empty list that was there before is the person's; one that this removal emptied is not kept.
        if (!excluded && changed && exclude.Count == 0)
            root.Remove(key);
        return true;
    }

    private static bool IsText(JsonNode? node, string text) =>
        node is JsonValue value && value.TryGetValue<string>(out var found) && string.Equals(found, text, StringComparison.Ordinal);

    private static string? KeyOf(JsonObject root, string name) =>
        root.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

    private static List<string> Folders(IEnumerable<string> names) =>
        names.Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim().TrimEnd('/', '\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static JsonObject? TryParseObject(string content)
    {
        try
        {
            return JsonNode.Parse(content) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
