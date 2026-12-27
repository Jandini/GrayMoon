using GrayMoon.Common.Ai;

namespace GrayMoon.App.Components.Features;

/// <summary>
/// One Open-in tool. <see cref="Id"/> is stored in the workspace database. <see cref="InstallId"/> is the key in
/// GrayMoon.Desktop's tool-availability message; it differs from the Id only for an agent, whose command line and
/// Windows app share one button (<see cref="OpenInAgent"/>). <see cref="DesktopCommand"/> is the WebView2
/// message GrayMoon.Desktop handles to launch it. <see cref="AgentScope"/> is set for an AI tool: the
/// <see cref="AiProviderIds"/> value whose environment variables (Worker page, Environment) the tool
/// starts with. Editors, Terminal and Explorer have none and start with an unchanged environment.
/// </summary>
internal sealed record OpenInTool(
    string Id,
    string Label,
    string DesktopCommand,
    bool RequiresInstall,
    string? IconImageSrc = null,
    string? IconClass = null,
    string? AgentScope = null,
    string? InstallKey = null)
{
    public string InstallId => InstallKey ?? Id;

    public string Title => "Open in " + Label;
}

/// <summary>
/// An AI agent with one button and two ways to open it. Settings (Open in...) chooses which one the button opens; both
/// tools have the same <see cref="OpenInTool.Id"/>, so a button on the bar stays when the choice changes.
/// </summary>
internal sealed record OpenInAgent(string ProviderId, string Name, OpenInTool Cli, OpenInTool App)
{
    /// <summary>
    /// The way the button opens: the preferred one, or the other one when only that is installed. Null when neither is.
    /// </summary>
    public OpenInTool? Choose(bool preferApp, IReadOnlySet<string> installed)
    {
        var (first, second) = preferApp ? (App, Cli) : (Cli, App);
        return FeatureOpenInTools.IsAvailable(first, installed) ? first
            : FeatureOpenInTools.IsAvailable(second, installed) ? second
            : null;
    }
}

/// <summary>
/// Open-in tools for the feature picker. A tool appears on the button row only when the user
/// adds it, and it stays in that slot until they remove it. Using a tool does not add it.
/// Terminal and Explorer are pinned the same way as the IDEs.
/// </summary>
/// <remarks>
/// To add a tool: add it to <see cref="All"/>, add its install check to
/// <c>InstalledOpenInTools</c>, add the icon under <c>wwwroot/icons</c>, and teach
/// GrayMoon.Desktop the same id and command (its <c>OpenInToolCatalog</c> and
/// <c>ToolAvailabilityService</c>).
/// </remarks>
internal static class FeatureOpenInTools
{
    public const string Cursor = "cursor";
    public const string ClaudeCli = "claudeCli";
    public const string CodexCli = "codexCli";
    public const string VsCode = "vsCode";
    public const string VisualStudio = "visualStudio";
    public const string Terminal = "terminal";
    public const string Explorer = "explorer";

    /// <summary>The AI agents, in Open in... menu order. They come before <see cref="Others"/>.</summary>
    public static readonly IReadOnlyList<OpenInAgent> Agents =
    [
        // The CLI is Grok Build now; its Windows app still installs and shows itself as Cursor.
        new(AiProviderIds.Cursor, "Grok Build",
            Cli: new(Cursor, "Grok Build CLI", "OpenInCursorCli", RequiresInstall: true, IconImageSrc: "icons/cursor.svg", AgentScope: AiProviderIds.Cursor, InstallKey: "cursorCli"),
            App: new(Cursor, "Cursor", "OpenInCursor", RequiresInstall: true, IconImageSrc: "icons/cursor.svg", AgentScope: AiProviderIds.Cursor)),
        // Windows starts the Claude and Codex apps from a link, so they cannot get the agent's environment variables: no AgentScope.
        new(AiProviderIds.Claude, "Claude",
            Cli: new(ClaudeCli, "Claude CLI", "OpenInClaudeCli", RequiresInstall: true, IconImageSrc: "icons/claude.svg", AgentScope: AiProviderIds.Claude),
            App: new(ClaudeCli, "Claude", "OpenInClaudeApp", RequiresInstall: true, IconImageSrc: "icons/claude.svg", InstallKey: "claudeApp")),
        new(AiProviderIds.Codex, "Codex",
            Cli: new(CodexCli, "Codex CLI", "OpenInCodexCli", RequiresInstall: true, IconImageSrc: "icons/codex.svg", AgentScope: AiProviderIds.Codex),
            App: new(CodexCli, "Codex", "OpenInCodexApp", RequiresInstall: true, IconImageSrc: "icons/codex.svg", InstallKey: "codexApp")),
    ];

    /// <summary>The tools that open in one way. Terminal and Explorer are always there on Desktop.</summary>
    public static readonly IReadOnlyList<OpenInTool> Others =
    [
        new(VsCode, "VS Code", "OpenInVsCode", RequiresInstall: true, IconImageSrc: "icons/visualstudiocode.svg"),
        new(VisualStudio, "Visual Studio", "OpenInVisualStudio", RequiresInstall: true, IconImageSrc: "icons/visualstudio.svg"),
        new(Terminal, "Terminal", "OpenInTerminal", RequiresInstall: false, IconClass: "bi-terminal"),
        new(Explorer, "Explorer", "ShowInExplorer", RequiresInstall: false, IconClass: "bi-folder2-open"),
    ];

    /// <summary>Everything Desktop can be asked to open: both ways of every agent, then the others.</summary>
    public static readonly IReadOnlyList<OpenInTool> All = [.. Agents.SelectMany(a => new[] { a.Cli, a.App }), .. Others];

    private static readonly HashSet<string> Ids = All.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);

    public static bool IsRemembered(string? toolId) => toolId is not null && Ids.Contains(toolId);

    /// <summary>
    /// The tools that can be launched, in menu order and one per button.
    /// </summary>
    /// <param name="installed">Install ids found on this machine.</param>
    /// <param name="agentsInApp">Provider ids of the agents the user wants opened in their Windows app.</param>
    public static IReadOnlyList<OpenInTool> Available(IReadOnlySet<string> installed, IReadOnlySet<string> agentsInApp) =>
    [
        .. Agents.Select(a => a.Choose(agentsInApp.Contains(a.ProviderId), installed)).OfType<OpenInTool>(),
        .. Others.Where(t => IsAvailable(t, installed)),
    ];

    /// <summary>
    /// Whether the tool can be launched: it needs no install, or it is in <paramref name="installed"/>.
    /// </summary>
    public static bool IsAvailable(OpenInTool tool, IReadOnlySet<string> installed) =>
        !tool.RequiresInstall || installed.Contains(tool.InstallId);

    /// <summary>
    /// Feedback toast for an Open-in click. Showing it does not start the tool.
    /// The button enables again when this toast closes.
    /// </summary>
    public static string StartToastMessage(OpenInTool tool) => $"Starting {tool.Label}...";

    /// <summary>
    /// Adds a tool after the ones already on the row. A tool that is already there stays where it is.
    /// </summary>
    public static IReadOnlyList<string> RecordUse(IReadOnlyList<string> recent, string toolId)
    {
        if (!IsRemembered(toolId))
            return recent;

        foreach (var existing in recent)
        {
            if (string.Equals(existing, toolId, StringComparison.Ordinal))
                return recent;
        }

        var next = new List<string>(recent.Count + 1);
        foreach (var existing in recent)
        {
            if (IsRemembered(existing))
                next.Add(existing);
        }

        next.Add(toolId);
        return next;
    }

    /// <summary>
    /// Drops one remembered tool. The others stay in order. An unknown id leaves the list unchanged.
    /// </summary>
    public static IReadOnlyList<string> Remove(IReadOnlyList<string> recent, string toolId)
    {
        if (!IsRemembered(toolId))
            return recent;

        var next = new List<string>(recent.Count);
        var removed = false;
        foreach (var existing in recent)
        {
            if (!removed && string.Equals(existing, toolId, StringComparison.Ordinal))
            {
                removed = true;
                continue;
            }

            if (IsRemembered(existing))
                next.Add(existing);
        }

        return removed ? next : recent;
    }

    /// <summary>
    /// Tools from <paramref name="recent"/> that can be launched, in that order. Being listed is not enough: a tool
    /// that is not in <paramref name="available"/> (<see cref="Available"/>) is omitted.
    /// </summary>
    public static IReadOnlyList<OpenInTool> VisibleButtons(IReadOnlyList<string> recent, IReadOnlyList<OpenInTool> available)
    {
        var buttons = new List<OpenInTool>();
        foreach (var toolId in recent)
        {
            if (available.FirstOrDefault(t => string.Equals(t.Id, toolId, StringComparison.Ordinal)) is { } tool && !buttons.Contains(tool))
                buttons.Add(tool);
        }

        return buttons;
    }
}
