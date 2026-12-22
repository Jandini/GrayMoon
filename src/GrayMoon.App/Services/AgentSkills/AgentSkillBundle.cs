using System.Security.Cryptography;
using System.Text;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>One GrayMoon skill template: its name, the exact bytes of the package (LF line endings) and their hash.</summary>
public sealed record AgentSkillTemplate(string Name, string Content, string Sha256);

/// <summary>
/// The skills of the GrayMoon.Skills package this App ships (<c>Resources/AgentPlugin</c>, embedded, never fetched).
/// GrayMoon Desktop installs the same files per user from the App's <c>agent-plugin</c> folder; GrayMoon never writes a
/// skill into a Workspace repository. A template's bytes are normalized to LF before hashing, so the hash is the same
/// whatever line endings a checkout uses.
/// </summary>
public static class AgentSkillBundle
{
    private const string ResourcePrefix = "AgentSkills/";
    private static readonly Lazy<IReadOnlyList<AgentSkillTemplate>> LoadedTemplates = new(Load);

    public static IReadOnlyList<AgentSkillTemplate> Templates => LoadedTemplates.Value;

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
