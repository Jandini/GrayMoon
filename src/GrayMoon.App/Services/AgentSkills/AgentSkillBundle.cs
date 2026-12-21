using System.Security.Cryptography;
using System.Text;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>One GrayMoon skill template: its name, the exact bytes of the package (LF line endings) and their hash.</summary>
public sealed record AgentSkillTemplate(string Name, string Content, string Sha256);

/// <summary>
/// A Workspace repository folder where older GrayMoon releases put the skills for one set of clients, and the
/// user-level folder GrayMoon Desktop installs that replaces it (<see cref="ReplacedBy"/>, a Desktop target id).
/// </summary>
public sealed record AgentSkillProjection(string Id, string Folder, string Clients, string ReplacedBy);

/// <summary>One file an older release put in the Workspace repository.</summary>
public sealed record AgentSkillFile(string Path, string Template, string Projection, string Content, string Sha256);

/// <summary>
/// The skills of the GrayMoon.Skills package this App ships (<c>Resources/AgentPlugin</c>, embedded, never fetched) and
/// the legacy Workspace repository folders older releases installed them in. GrayMoon no longer writes skills into a
/// Workspace repository: GrayMoon Desktop installs them once per user, and <see cref="WorkspaceAgentSkillsService"/>
/// only retires the legacy copies (migration). A template's bytes are normalized to LF before hashing, so the hash is
/// the same whatever line endings a checkout uses.
/// </summary>
public static class AgentSkillBundle
{
    /// <summary>
    /// The bundle number written into <c>.agents/graymoon-skills.json</c> when GrayMoon changes it. 18 is the first
    /// bundle that installs no Workspace copy: an older release finds a newer bundle there and leaves the folder alone,
    /// so it never puts back the skills a migration retired.
    /// </summary>
    public const int Version = 18;

    /// <summary>
    /// The folders older releases installed (one per client family) and the user-level folder that replaces each. Codex,
    /// Cursor, GitHub Copilot and Gemini CLI read <c>~/.agents/skills</c>; Claude Code reads <c>~/.claude/skills</c>.
    /// </summary>
    public static IReadOnlyList<AgentSkillProjection> Projections { get; } =
    [
        new("agents", ".agents/skills", "Codex", ReplacedBy: "agents"),
        new("claude", ".claude/skills", "Claude Code", ReplacedBy: "claude"),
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

    /// <summary>Every path a legacy Workspace copy of a current template can have, sorted by path.</summary>
    public static IReadOnlyList<AgentSkillFile> Files() =>
        Projections
            .SelectMany(p => Templates.Select(t => new AgentSkillFile($"{p.Folder}/{t.Name}/SKILL.md", t.Name, p.Id, t.Content, t.Sha256)))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();

    public static AgentSkillProjection? FindProjection(string id) =>
        Projections.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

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
