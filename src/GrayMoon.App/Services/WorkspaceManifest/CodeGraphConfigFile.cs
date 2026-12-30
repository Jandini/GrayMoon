using System.Text.Json;
using System.Text.Json.Nodes;

namespace GrayMoon.App.Services.WorkspaceManifest;

/// <summary>
/// Maintains <c>codegraph.json</c> in the Workspace repository. The source repositories are git-ignored there (see
/// <see cref="ManagedGitIgnoreSection"/>) and CodeGraph skips git-ignored folders, so <c>include</c> lists each of them
/// (<c>Name/</c>). GrayMoon owns <c>include</c>; every other property is kept as it is. Output is 2-space indented
/// with a trailing newline; LF line endings, unless the existing file already uses CRLF, which is kept.
/// <para>
/// <c>include</c> also overrides the <c>.gitignore</c> of each listed repository, so build output would be indexed. For a
/// .NET repository GrayMoon therefore adds <c>Name/**/bin/</c> and <c>Name/**/obj/</c> to <c>exclude</c>, once: the name
/// is recorded under <c>graymoon.buildOutputExcluded</c>, and an entry removed by hand afterwards stays removed.
/// </para>
/// </summary>
public static class CodeGraphConfigFile
{
    public const string FilePath = "codegraph.json";
    public const string IncludePropertyName = "include";

    public const string ExcludePropertyName = "exclude";
    private const string OwnPropertyName = "graymoon";
    private const string HandledPropertyName = "buildOutputExcluded";
    private static readonly string[] BuildOutputFolders = ["bin", "obj"];

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>
    /// The new file content, or null when <paramref name="existingContent"/> is there but is not a JSON object
    /// (a hand-edited file is never overwritten just to fix it).
    /// </summary>
    public static string? Apply(
        string? existingContent,
        IEnumerable<string> sourceRepositoryNames,
        IEnumerable<string>? dotNetRepositoryNames = null)
    {
        ArgumentNullException.ThrowIfNull(sourceRepositoryNames);

        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingContent))
            root = new JsonObject();
        else if (TryParseObject(existingContent) is { } parsed)
            root = parsed;
        else
            return null;

        var include = new JsonArray();
        foreach (var name in Folders(sourceRepositoryNames))
            include.Add(name + "/");

        // Replace in place, whatever its casing, so the property keeps its position in a hand-edited file.
        root[KeyOf(root, IncludePropertyName) ?? IncludePropertyName] = include;
        ExcludeBuildOutput(root, Folders(dotNetRepositoryNames ?? []));

        var json = root.ToJsonString(WriteOptions).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        // An existing file that uses CRLF keeps it, so a rewrite with the same content is byte-identical and git
        // sees no change. New files and LF files get LF.
        return existingContent is not null && existingContent.Contains("\r\n", StringComparison.Ordinal)
            ? json.Replace("\n", "\r\n", StringComparison.Ordinal)
            : json;
    }

    /// <summary>The names for which build output was not excluded yet: only these need to be told apart as .NET or not.</summary>
    public static IReadOnlyList<string> NamesWithoutBuildOutputDecision(
        string? existingContent, IEnumerable<string> sourceRepositoryNames)
    {
        var root = string.IsNullOrWhiteSpace(existingContent) ? null : TryParseObject(existingContent);
        var handled = root is null ? [] : Strings(Handled(root));
        return Folders(sourceRepositoryNames).Where(n => !handled.Contains(n)).ToList();
    }

    private static void ExcludeBuildOutput(JsonObject root, IReadOnlyList<string> dotNetNames)
    {
        var handled = Strings(Handled(root));
        var pending = dotNetNames.Where(n => !handled.Contains(n)).ToList();
        if (pending.Count == 0)
            return;

        // A property of another shape was written by hand: it is left alone, and nothing is recorded as done.
        var excludeKey = KeyOf(root, ExcludePropertyName) ?? ExcludePropertyName;
        if (root[excludeKey] is not (null or JsonArray) || root[OwnPropertyName] is not (null or JsonObject))
            return;
        if (root[OwnPropertyName]?[HandledPropertyName] is not (null or JsonArray))
            return;

        var exclude = root[excludeKey] as JsonArray;
        if (exclude is null)
            root[excludeKey] = exclude = new JsonArray();
        var present = Strings(exclude);
        foreach (var name in pending)
        {
            foreach (var folder in BuildOutputFolders)
            {
                // A pattern for every folder already covers the repository.
                if (!present.Contains($"**/{folder}/") && present.Add($"{name}/**/{folder}/"))
                    exclude.Add($"{name}/**/{folder}/");
            }
        }

        var own = root[OwnPropertyName] as JsonObject;
        if (own is null)
            root[OwnPropertyName] = own = new JsonObject();
        var record = own[HandledPropertyName] as JsonArray;
        if (record is null)
            own[HandledPropertyName] = record = new JsonArray();
        foreach (var name in pending)
            record.Add(name);
    }

    private static JsonArray? Handled(JsonObject root) =>
        root[OwnPropertyName] is JsonObject own ? own[HandledPropertyName] as JsonArray : null;

    private static HashSet<string> Strings(JsonArray? array) =>
        new(
            (array ?? []).OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var text) ? text : null)
                .OfType<string>(),
            StringComparer.OrdinalIgnoreCase);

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
