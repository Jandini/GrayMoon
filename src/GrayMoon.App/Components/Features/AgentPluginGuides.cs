namespace GrayMoon.App.Components.Features;

/// <summary>One step of a guide: what to do, and the command to run for it when there is one.</summary>
internal sealed record AgentPluginStep(string Text, string? Command = null);

/// <summary>How one AI tool gets the GrayMoon plugin through its own plugin mechanism.</summary>
/// <param name="GuideUrl">The tool's own documentation about plugins.</param>
internal sealed record AgentPluginGuide(
    string Id,
    string Name,
    string IconSrc,
    IReadOnlyList<AgentPluginStep> Install,
    IReadOnlyList<AgentPluginStep> Update,
    string GuideUrl);

/// <summary>
/// The guides on the Home page, one per AI tool that GrayMoon connects (<see cref="GrayMoon.App.Services.Mcp.McpClients"/>;
/// Grok Build and the Cursor app share a connection but not their plugins). Text only: GrayMoon runs none of these
/// commands, looks for no plugin and works the same without one. How each command was checked is in
/// docs/architecture/02-system-architecture.md, "GrayMoon plugin for AI tools".
/// </summary>
internal static class AgentPluginGuides
{
    public const string SourceUrl = "https://github.com/Jandini/GrayMoon.Skills";

    public static readonly IReadOnlyList<AgentPluginGuide> All =
    [
        new("claude", "Claude Code", "icons/claude.svg",
            Install:
            [
                new("Add the GrayMoon marketplace.", "claude plugin marketplace add Jandini/GrayMoon.Skills"),
                new("Install the plugin.", "claude plugin install graymoon@graymoon-skills"),
                new("Start a new session, or run /reload-plugins in an open one."),
            ],
            Update:
            [
                new("Refresh the marketplace.", "claude plugin marketplace update graymoon-skills"),
                new("Update the plugin.", "claude plugin update graymoon@graymoon-skills"),
                new("Start a new session, or run /reload-plugins. To skip these steps next time, turn on auto-update for graymoon-skills in /plugin, Marketplaces."),
            ],
            "https://code.claude.com/docs/en/discover-plugins"),
        new("codex", "Codex", "icons/codex.svg",
            Install:
            [
                new("Add the GrayMoon marketplace.", "codex plugin marketplace add Jandini/GrayMoon.Skills"),
                new("Install the plugin.", "codex plugin add graymoon@graymoon-skills"),
                new("Start a new session."),
            ],
            Update:
            [
                new("Refresh the marketplace. This updates the installed plugin too.", "codex plugin marketplace upgrade graymoon-skills"),
            ],
            "https://learn.chatgpt.com/docs/plugins"),
        new("grok", "Grok Build", "icons/cursor.svg",
            Install:
            [
                new("Grok Build also reads the plugins of Claude Code. If you installed the GrayMoon plugin there, you are done."),
                new("Otherwise install it from GitHub. --trust confirms that you accept this source.", "grok plugin install Jandini/GrayMoon.Skills --trust"),
                new("Start a new session."),
            ],
            Update:
            [
                new("Update the plugin.", "grok plugin update graymoon"),
            ],
            "https://docs.grok.com/build/features/skills-plugins-marketplaces"),
        new("cursor", "Cursor", "icons/cursor.svg",
            Install:
            [
                new("Clone the plugin into Cursor's folder for local plugins. Use PowerShell or Git Bash.", "git clone https://github.com/Jandini/GrayMoon.Skills \"$HOME/.cursor/plugins/local/graymoon\""),
                new("Restart Cursor, or run Developer: Reload Window."),
            ],
            Update:
            [
                new("Pull the latest version, then reload Cursor.", "git -C \"$HOME/.cursor/plugins/local/graymoon\" pull"),
            ],
            "https://docs.grok.com/build/agents-window/plugins"),
    ];
}
