namespace GrayMoon.App.Services.Worker;

/// <summary>
/// Allowlisted Host prerequisite identifiers shared with GrayMoon.Desktop's InstallHostPrerequisites contract.
/// Duplicated intentionally - no production project reference between the repositories.
/// </summary>
public static class HostPrerequisiteIds
{
    public const string DotnetSdk = "dotnetSdk";
    public const string Git = "git";
    public const string GitVersion = "gitVersion";
    public const string CodeGraph = "codeGraph";
    public const string Claude = "claudeCli";
    public const string Codex = "codexCli";
    /// <summary>The Grok Build CLI. The id is from its earlier name and is a contract with GrayMoon.Desktop.</summary>
    public const string CursorAgent = "cursorAgent";
}

/// <summary>User-visible install commands shown in the Host tab (and copied to the clipboard).</summary>
public static class HostPrerequisiteInstallCommands
{
    public const string DotnetSdk = "winget install Microsoft.DotNet.SDK.10 --source winget";
    public const string Git = "winget install -e --id Git.Git --source winget";
    public const string GitVersion = "dotnet tool install --global GitVersion.Tool --version 5.*";
    public const string Claude = "irm 'https://claude.ai/install.ps1' | iex";
    public const string Codex = "irm 'https://chatgpt.com/codex/install.ps1' | iex";

    /// <summary>Grok Build 2.x, the CLI that replaced Cursor Agent. Cursor's own script installs the old one again.</summary>
    public const string CursorAgent = "irm 'https://x.ai/cli/unified/install.ps1' | iex";

    /// <summary>CodeGraph's Windows installer. The bundle carries its own Node.js runtime.</summary>
    public const string CodeGraphInstaller = "irm https://raw.githubusercontent.com/colbymchenry/codegraph/main/install.ps1 | iex";

    /// <summary>CodeGraph from npm, for a host that already has Node.js.</summary>
    public const string CodeGraphNpm = "npm i -g @colbymchenry/codegraph";

    /// <summary>npm when the Worker found Node.js on the host, else the installer that needs none.</summary>
    public static string CodeGraph(bool nodeInstalled) => nodeInstalled ? CodeGraphNpm : CodeGraphInstaller;
}

/// <summary>
/// Detected Host prerequisite versions from GetHostInfo. <see cref="NodeVersion"/> is not a host tool of its own:
/// it only picks the CodeGraph install command.
/// </summary>
public sealed record HostPrerequisiteVersions(
    string? DotnetSdkVersion,
    string? GitVersion,
    string? GitVersionToolVersion,
    string? CursorAgentVersion = null,
    string? ClaudeVersion = null,
    string? CodexVersion = null,
    string? CodeGraphVersion = null,
    string? NodeVersion = null)
{
    /// <summary>
    /// The only CLI the check looked at for <see cref="CursorAgentVersion"/> (<see cref="Ai.CursorCliChoice"/>), or null
    /// when the Worker took the first one it found.
    /// </summary>
    public string? CursorCliName { get; init; }

    /// <summary>Cursor Agent is chosen in Settings, so a missing <see cref="CursorAgentVersion"/> is about it and not about Grok Build.</summary>
    public bool IsCursorAgentChosen => CursorCliName == Ai.CursorCliChoice.CursorAgent;

    public bool IsNodeInstalled => !HostPrerequisiteState.IsMissing(NodeVersion);
}

/// <summary>
/// Pure helpers for Host tab missing-state, notes, and Install All payload. <see cref="AnyMissing"/> and
/// <see cref="GetMissingIds"/> describe what was probed; attention decisions use
/// <see cref="AnyRequiredMissing"/> against the workspaces' <see cref="HostPrerequisiteRequirements"/>.
/// </summary>
public static class HostPrerequisiteState
{
    public static bool IsMissing(string? version) => string.IsNullOrWhiteSpace(version);

    public static bool AnyMissing(HostPrerequisiteVersions versions) =>
        IsMissing(versions.DotnetSdkVersion)
        || IsMissing(versions.GitVersion)
        || IsMissing(versions.GitVersionToolVersion)
        || IsMissing(versions.CodeGraphVersion)
        || IsMissing(versions.ClaudeVersion)
        || IsMissing(versions.CodexVersion)
        || IsMissing(versions.CursorAgentVersion);

    public static IReadOnlyList<string> GetMissingIds(HostPrerequisiteVersions versions)
    {
        var ids = new List<string>(7);
        if (IsMissing(versions.DotnetSdkVersion))
            ids.Add(HostPrerequisiteIds.DotnetSdk);
        if (IsMissing(versions.GitVersion))
            ids.Add(HostPrerequisiteIds.Git);
        if (IsMissing(versions.GitVersionToolVersion))
            ids.Add(HostPrerequisiteIds.GitVersion);
        if (IsMissing(versions.CodeGraphVersion))
            ids.Add(HostPrerequisiteIds.CodeGraph);
        if (IsMissing(versions.ClaudeVersion))
            ids.Add(HostPrerequisiteIds.Claude);
        if (IsMissing(versions.CodexVersion))
            ids.Add(HostPrerequisiteIds.Codex);
        if (IsMissing(versions.CursorAgentVersion))
            ids.Add(HostPrerequisiteIds.CursorAgent);
        return ids;
    }

    /// <summary>
    /// The missing prerequisites that Install Now installs. A chosen Cursor Agent is not one of them: the installer behind
    /// its id installs Grok Build, which that choice does not use.
    /// </summary>
    public static IReadOnlyList<string> GetInstallableMissingIds(HostPrerequisiteVersions versions) =>
        GetMissingIds(versions).Where(id => id != HostPrerequisiteIds.CursorAgent || !versions.IsCursorAgentChosen).ToList();

    /// <summary>
    /// True only when a prerequisite some workspace actually needs is missing. This, not
    /// <see cref="AnyMissing"/>, decides whether the host needs attention.
    /// </summary>
    public static bool AnyRequiredMissing(HostPrerequisiteVersions versions, HostPrerequisiteRequirements requirements) =>
        GetMissingIds(versions).Any(requirements.IsRequired);

    /// <summary>Missing prerequisites that no workspace needs: shown, but informational.</summary>
    public static IReadOnlyList<string> GetMissingOptionalIds(
        HostPrerequisiteVersions versions,
        HostPrerequisiteRequirements requirements) =>
        GetMissingIds(versions).Where(id => !requirements.IsRequired(id)).ToList();

    public static string Note(HostPrerequisiteVersions versions) => Note(versions, HostPrerequisiteRequirements.All);

    public static string Note(HostPrerequisiteVersions versions, HostPrerequisiteRequirements requirements)
    {
        if (AnyRequiredMissing(versions, requirements))
            return "Install the missing prerequisites above.";

        var optional = GetMissingOptionalIds(versions, requirements);
        if (optional.Count == 0)
            return "All prerequisites are installed.";

        var sentences = new List<string> { "All required prerequisites are installed." };
        var unusedTools = optional.Where(id => !IsAiCli(id) && id != HostPrerequisiteIds.CodeGraph).ToList();
        if (unusedTools.Count > 0)
        {
            var names = string.Join(" and ", unusedTools.Select(DisplayName));
            var verb = unusedTools.Count == 1 ? "is" : "are";
            sentences.Add($"{names} {verb} optional: no workspace uses {(unusedTools.Count == 1 ? "it" : "them")}.");
        }

        if (optional.Contains(HostPrerequisiteIds.CodeGraph))
            sentences.Add(CodeGraphNote);

        foreach (var id in optional.Where(IsAiCli))
            sentences.Add(id == HostPrerequisiteIds.CursorAgent && versions.IsCursorAgentChosen ? ChosenCursorAgentNote : AiCliNote(id));

        return string.Join(' ', sentences);
    }

    /// <summary>Claude, Codex and Grok Build are for writing AI text. They are never required by a Workspace profile.</summary>
    private static bool IsAiCli(string id) =>
        id is HostPrerequisiteIds.Claude or HostPrerequisiteIds.Codex or HostPrerequisiteIds.CursorAgent;

    /// <summary>CodeGraph is never required by a Workspace profile; a Workspace or a Feature can still ask for an index.</summary>
    private const string CodeGraphNote = "CodeGraph is optional: it is only needed to build a CodeGraph index for a Workspace or a Feature.";

    private const string ChosenCursorAgentNote = "Cursor Agent is optional: it is only needed to write AI text with Cursor Agent. GrayMoon does not install it.";

    private static string AiCliNote(string id) => id switch
    {
        HostPrerequisiteIds.Claude => "Claude is optional: it is only needed to write AI text with Claude.",
        HostPrerequisiteIds.Codex => "Codex is optional: it is only needed to write AI text with Codex.",
        HostPrerequisiteIds.CursorAgent => "Grok Build is optional: it is only needed to write AI text with Grok Build.",
        _ => $"{DisplayName(id)} is optional: it is only needed to write AI text.",
    };

    /// <summary>The install command shown for <paramref name="id"/>. Only CodeGraph's depends on the host (Node.js or not).</summary>
    public static string CommandFor(string id, bool nodeInstalled = false) => id switch
    {
        HostPrerequisiteIds.DotnetSdk => HostPrerequisiteInstallCommands.DotnetSdk,
        HostPrerequisiteIds.Git => HostPrerequisiteInstallCommands.Git,
        HostPrerequisiteIds.GitVersion => HostPrerequisiteInstallCommands.GitVersion,
        HostPrerequisiteIds.CodeGraph => HostPrerequisiteInstallCommands.CodeGraph(nodeInstalled),
        HostPrerequisiteIds.Claude => HostPrerequisiteInstallCommands.Claude,
        HostPrerequisiteIds.Codex => HostPrerequisiteInstallCommands.Codex,
        HostPrerequisiteIds.CursorAgent => HostPrerequisiteInstallCommands.CursorAgent,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown Host prerequisite id.")
    };

    /// <summary>The name of the tool that <paramref name="versions"/> is about: for the Cursor CLI it follows the choice in Settings.</summary>
    public static string DisplayName(string id, HostPrerequisiteVersions versions) =>
        id == HostPrerequisiteIds.CursorAgent && versions.IsCursorAgentChosen ? "Cursor Agent" : DisplayName(id);

    /// <summary>The name of what GrayMoon installs for <paramref name="id"/>.</summary>
    public static string DisplayName(string id) => id switch
    {
        HostPrerequisiteIds.DotnetSdk => ".NET SDK",
        HostPrerequisiteIds.Git => "Git",
        HostPrerequisiteIds.GitVersion => "GitVersion",
        HostPrerequisiteIds.CodeGraph => "CodeGraph",
        HostPrerequisiteIds.Claude => "Claude",
        HostPrerequisiteIds.Codex => "Codex",
        HostPrerequisiteIds.CursorAgent => "Grok Build",
        _ => id
    };
}
