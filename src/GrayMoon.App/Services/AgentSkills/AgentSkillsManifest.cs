using System.Text.Json;
using System.Text.Json.Nodes;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>One managed file the manifest records: the bytes GrayMoon last wrote there.</summary>
public sealed record AgentSkillsManifestEntry(string Path, string Template, string Projection, string Sha256);

/// <summary>
/// The tracked ownership manifest <c>.agents/graymoon-skills.json</c>: which files GrayMoon installed and their
/// hashes, with no time or machine data, so it changes only when a file GrayMoon owns changes. The file is
/// repository content and therefore untrusted: an entry is used only when its path is one this App's bundle can
/// produce, and other properties and entries are kept as they are.
/// </summary>
public sealed class AgentSkillsManifest
{
    public const string FilePath = ".agents/graymoon-skills.json";
    private const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly JsonObject _root;

    private AgentSkillsManifest(JsonObject root, int? bundle, IReadOnlyList<AgentSkillsManifestEntry> entries, IReadOnlyList<JsonNode> foreign)
    {
        _root = root;
        Bundle = bundle;
        Entries = entries;
        Foreign = foreign;
    }

    /// <summary>The bundle version last installed, or null for a new manifest.</summary>
    public int? Bundle { get; }

    /// <summary>The entries for paths this App's bundle knows, retired templates included.</summary>
    public IReadOnlyList<AgentSkillsManifestEntry> Entries { get; }

    /// <summary>Entries this App does not know (another release's or hand-made): kept, never acted on.</summary>
    private IReadOnlyList<JsonNode> Foreign { get; }

    /// <summary>True when the manifest holds entries this App does not know; such a manifest is never deleted.</summary>
    public bool HasForeignEntries => Foreign.Count > 0;

    public static AgentSkillsManifest Empty() => new(new JsonObject(), null, [], []);

    /// <summary>Parses the manifest, or returns why it cannot be used (then GrayMoon writes nothing).</summary>
    public static (AgentSkillsManifest? Manifest, string? Error) Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return (Empty(), null);
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(content) as JsonObject;
        }
        catch (JsonException)
        {
            root = null;
        }

        if (root is null)
            return (null, $"{FilePath} is not a JSON object; GrayMoon changed no skill file. Fix or delete it.");

        // The file is in the repository and anyone can edit it. A schema this App does not know is never rewritten:
        // a newer GrayMoon wrote it, or it was changed by hand, and either way its entries cannot be trusted here.
        if (root["version"] is { } version && !(version is JsonValue v && v.TryGetValue<int>(out var schema) && schema == SchemaVersion))
            return (null, $"{FilePath} has a version this GrayMoon does not know; GrayMoon changed no skill file. Update GrayMoon, or delete the file.");

        int? bundle = root["bundle"] is JsonValue b && b.TryGetValue<int>(out var number) ? number : null;
        // A retired template's paths are GrayMoon's too: an update removes them (a fixed list, never the file's word).
        var known = AgentSkillBundle.Files().Concat(AgentSkillBundle.RetiredFiles()).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var entries = new List<AgentSkillsManifestEntry>();
        var foreign = new List<JsonNode>();
        if (root["files"] is JsonArray files)
        {
            foreach (var node in files)
            {
                if (node is null)
                    continue;
                var path = (node["path"] as JsonValue)?.TryGetValue<string>(out var p) == true ? p : null;
                var sha = (node["sha256"] as JsonValue)?.TryGetValue<string>(out var s) == true ? s : null;
                if (path is not null && sha is not null && known.TryGetValue(path, out var file)
                    && sha.Length == 64 && sha.All(char.IsAsciiHexDigit)
                    && entries.All(e => e.Path != path))
                {
                    entries.Add(new AgentSkillsManifestEntry(path, file.Template, file.Projection, sha.ToLowerInvariant()));
                }
                else
                {
                    foreign.Add(node.DeepClone());
                }
            }
        }

        return (new AgentSkillsManifest(root, bundle, entries, foreign), null);
    }

    /// <summary>The manifest text with <paramref name="entries"/> and <paramref name="bundle"/>: sorted, LF, no time.</summary>
    public string Serialize(int bundle, IEnumerable<AgentSkillsManifestEntry> entries)
    {
        var root = (JsonObject)_root.DeepClone();
        root["version"] = SchemaVersion;
        root["bundle"] = bundle;
        var files = new JsonArray();
        foreach (var entry in entries.OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            files.Add(new JsonObject
            {
                ["path"] = entry.Path,
                ["template"] = entry.Template,
                ["projection"] = entry.Projection,
                ["sha256"] = entry.Sha256,
            });
        }

        foreach (var node in Foreign)
            files.Add(node.DeepClone());
        root["files"] = files;
        return root.ToJsonString(WriteOptions).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }
}
