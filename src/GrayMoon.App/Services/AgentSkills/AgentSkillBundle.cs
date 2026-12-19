using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>One GrayMoon skill template: its name, the exact bytes GrayMoon installs (LF line endings) and their hash.</summary>
public sealed record AgentSkillTemplate(string Name, string Content, string Sha256);

/// <summary>Where one client discovers project skills, verified against that client (compatibility matrix).</summary>
public sealed record AgentSkillProjection(string Id, string Folder, string Clients);

/// <summary>One file GrayMoon wants in the Workspace repository.</summary>
public sealed record AgentSkillFile(string Path, string Template, string Projection, string Content, string Sha256);

/// <summary>
/// The skill bundle shipped with this App: the templates under <c>Resources/AgentSkills</c> (embedded, never fetched)
/// and the client folders they are installed to. A template's bytes are normalized to LF before hashing, so the
/// hash is the same whatever line endings the build checkout used.
/// </summary>
public static class AgentSkillBundle
{
    /// <summary>Raised when any template changes; an installed bundle that is newer is never downgraded.</summary>
    public const int Version = 16;

    /// <summary>
    /// One folder per client, never two for the same client. Codex reads both <c>.agents/skills</c> and
    /// <c>.codex/skills</c>, so only <c>.agents/skills</c> is used; Claude Code reads only <c>.claude/skills</c>.
    /// Cursor reads both of these folders, so it gets no copy of its own.
    /// </summary>
    public static IReadOnlyList<AgentSkillProjection> Projections { get; } =
    [
        new("agents", ".agents/skills", "Codex"),
        new("claude", ".claude/skills", "Claude Code"),
    ];

    /// <summary>
    /// Templates an earlier bundle shipped and this one does not (renamed or retired). Their files are GrayMoon's to
    /// delete on an update, under the same rule as turning the skills off: only while they still have the recorded bytes.
    /// </summary>
    public static IReadOnlyList<string> RetiredTemplates { get; } = ["graymoon-integration", "graymoon-dependencies"];

    /// <summary>Every path a retired template was installed at, by projection.</summary>
    public static IReadOnlyList<AgentSkillFile> RetiredFiles() =>
        Projections
            .SelectMany(p => RetiredTemplates.Select(t => new AgentSkillFile($"{p.Folder}/{t}/SKILL.md", t, p.Id, "", "")))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();

    private const string ResourcePrefix = "AgentSkills/";
    private static readonly Lazy<IReadOnlyList<AgentSkillTemplate>> LoadedTemplates = new(Load);

    public static IReadOnlyList<AgentSkillTemplate> Templates => LoadedTemplates.Value;

    /// <summary>Every file of the bundle, sorted by path.</summary>
    public static IReadOnlyList<AgentSkillFile> Files() =>
        Projections
            .SelectMany(p => Templates.Select(t => new AgentSkillFile($"{p.Folder}/{t.Name}/SKILL.md", t.Name, p.Id, t.Content, t.Sha256)))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();

    public static string Hash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static IReadOnlyList<AgentSkillTemplate> Load()
    {
        var assembly = typeof(AgentSkillBundle).Assembly;
        var templates = new List<AgentSkillTemplate>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            var relative = resource[ResourcePrefix.Length..].Replace('\\', '/');
            var parts = relative.Split('/');
            if (parts.Length != 2 || parts[1] != "SKILL.md")
                continue;
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            var content = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
            templates.Add(new AgentSkillTemplate(parts[0], content, Hash(content)));
        }

        return templates.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }
}
