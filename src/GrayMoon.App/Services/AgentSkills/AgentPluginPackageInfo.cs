using System.Text.Json;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>
/// The skills package this App ships (<c>Resources/AgentPlugin/graymoon-package.json</c>, embedded): the
/// GrayMoon.Skills version and the MCP contract it is written for. GrayMoon Desktop installs the same files from the
/// App's <c>agent-plugin</c> folder; this is the App's own read of them, for Settings and for a future skill
/// source over MCP (the SEP-2640 skills extension; see docs/architecture "Agent skills").
/// </summary>
public static class AgentPluginPackageInfo
{
    private static readonly Lazy<(string Version, int McpContract)> Manifest = new(Load);

    public static string Version => Manifest.Value.Version;

    public static int McpContract => Manifest.Value.McpContract;

    private static (string, int) Load()
    {
        using var stream = typeof(AgentPluginPackageInfo).Assembly.GetManifestResourceStream("AgentPlugin/graymoon-package.json")
                           ?? throw new InvalidOperationException("The skills package is missing from this build of GrayMoon.");
        using var json = JsonDocument.Parse(stream);
        return (json.RootElement.GetProperty("version").GetString()!, json.RootElement.GetProperty("mcpContract").GetInt32());
    }
}
