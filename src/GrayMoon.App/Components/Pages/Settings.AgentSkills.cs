using GrayMoon.App.Services.AgentSkills;
using GrayMoon.App.Services.Ui;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The "GrayMoon skills" section of Settings (Desktop only): GrayMoon Desktop's report of the user-level skill folders
/// (<c>~/.claude/skills</c>, <c>~/.agents/skills</c>) and the actions on them. Desktop does every change; the page
/// asks it over the bridge (<see cref="DesktopAgentIntegrationClient"/>) and shows its answer. Nothing is installed
/// until the person clicks: opening the page only reads.
/// </summary>
public sealed partial class Settings
{
    internal const string AgentSkillsInstall = "install";
    internal const string AgentSkillsRepair = "repair";
    internal const string AgentSkillsRemove = "remove";

    private AgentIntegrationWireState? agentSkills;
    private string? agentSkillsError;
    private string? agentSkillsMessage;
    private MessageSeverity agentSkillsMessageSeverity = MessageSeverity.Info;

    private string AgentSkillsNote => agentSkills switch
    {
        { PackageVersion: { } version } => $"Version {version}, for GrayMoon's MCP tools version {agentSkills.McpContract}",
        { PackageError: { } } => "The skills package of this GrayMoon cannot be used",
        _ => "Claude Code, Codex, Grok Build (Cursor), GitHub Copilot and Gemini CLI",
    };

    /// <summary>True when an AI client was found for a folder that is not installed or not up to date.</summary>
    private bool CanInstallAllSkills =>
        agentSkills is { PackageVersion: not null } state
        && state.Targets.Any(t => t.Clients.Any(c => c.Detected && c.Supported)
                                  && t.Status is AgentIntegrationStatus.NotInstalled or AgentIntegrationStatus.UpdateAvailable);

    private static string SkillsBusyId(AgentIntegrationWireTarget target) => "skills:" + target.Id;

    private async Task LoadAgentSkillsAsync()
    {
        var reply = await AgentIntegration.GetAsync(refresh: false);
        ApplyAgentSkillsReply(reply, showSuccess: false);
    }

    /// <summary>The status beside a folder; <c>Kind</c> picks the color as for the AI clients above.</summary>
    internal static (string Kind, string Text) AgentSkillsStatus(AgentIntegrationWireTarget target) => target.Status switch
    {
        AgentIntegrationStatus.Current when target.RestartRequired => ("waiting", $"Version {target.InstalledVersion} installed, restart the AI client"),
        AgentIntegrationStatus.Current => ("connected", $"Version {target.InstalledVersion} installed"),
        AgentIntegrationStatus.UpdateAvailable => ("waiting", "Update available"),
        AgentIntegrationStatus.Modified => ("waiting", "Changed outside GrayMoon"),
        AgentIntegrationStatus.Incompatible => ("failed", "Not compatible"),
        AgentIntegrationStatus.Failed => ("failed", "Failed"),
        _ => ("none", "Not installed"),
    };

    /// <summary>The one action a folder offers next to Remove: install, update, or repair.</summary>
    internal static (string Action, string Label)? AgentSkillsPrimaryAction(AgentIntegrationWireTarget target) => target.Status switch
    {
        AgentIntegrationStatus.NotInstalled => (AgentSkillsInstall, "Install"),
        AgentIntegrationStatus.UpdateAvailable => (AgentSkillsInstall, "Update"),
        AgentIntegrationStatus.Incompatible => null,
        _ => (AgentSkillsRepair, "Repair"),
    };

    internal static string AgentSkillsClientsText(AgentIntegrationWireTarget target)
    {
        var names = target.Clients.Select(c => c.Detected ? $"{c.Name} (found)" : c.Name);
        return string.Join(", ", names) + ". " + target.Path;
    }

    private Task InstallAllSkillsAsync() =>
        RunMcpAsync(async () =>
        {
            var reply = await AgentIntegration.ManageAsync(AgentSkillsInstall, []);
            ApplyAgentSkillsReply(reply, showSuccess: true);
        });

    private Task RunAgentSkillsAsync(AgentIntegrationWireTarget target, string action)
    {
        var busy = action switch
        {
            AgentSkillsRemove => "Removing skills…",
            AgentSkillsRepair => "Repairing skills…",
            _ => "Installing skills…",
        };
        return RunMcpAsync(async () =>
        {
            var reply = await AgentIntegration.ManageAsync(action, [target.Id]);
            ApplyAgentSkillsReply(reply, showSuccess: true);
        }, SkillsBusyId(target), busy);
    }

    /// <summary>A failed reply keeps the last state unless Desktop sent the state it was left in.</summary>
    private void ApplyAgentSkillsReply(DesktopAgentIntegrationReply reply, bool showSuccess)
    {
        if (reply.State is { } state)
        {
            agentSkills = state;
            agentSkillsError = null;
        }
        else if (agentSkills is null)
        {
            agentSkillsError = reply.Message ?? "GrayMoon Desktop did not report the skill folders.";
        }

        if (!reply.Success)
        {
            agentSkillsMessage = reply.Message ?? "The skills could not be changed.";
            agentSkillsMessageSeverity = MessageSeverity.Error;
        }
        else if (showSuccess)
        {
            agentSkillsMessage = reply.Message;
            agentSkillsMessageSeverity = MessageSeverity.Info;
        }
    }
}
