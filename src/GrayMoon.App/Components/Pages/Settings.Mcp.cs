
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Ui;
using Microsoft.AspNetCore.Components;


namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The "AI agents" section of Settings (Desktop only): the endpoint switch of this installation and one token per AI
/// client, which GrayMoon Desktop keeps in that client's per-user environment variable, with what the client may do.
/// A token is never shown on the page. Which Workspaces agents may use is set per Workspace, in its Edit dialog
/// (<see cref="Modals.WorkspaceAiAgentsSection"/>).
/// </summary>
public sealed partial class Settings
{
    private IReadOnlyList<McpGrantSummary> mcpGrants = [];
    private bool mcpBusy;

    /// <summary>The client whose card shows the busy overlay and its text; null while nothing runs or for the endpoint switch.</summary>
    private string? mcpBusyClientId;
    private string? mcpBusyText;
    private int mcpEndpointAttempt;
    private string? mcpMessage;
    private MessageSeverity mcpMessageSeverity = MessageSeverity.Info;

    private async Task LoadMcpAsync()
    {
        mcpGrants = await McpGrants.ListActiveAsync();
        StateHasChanged();
    }

    [Inject]
    private ILogger<Settings> Logger { get; set; } = null!;

    /// <summary>What the client's permission allows, in full; a set of capabilities no preset has is "Custom".</summary>
    internal static string McpPermissionText(McpCapabilities capabilities) =>
        McpCapabilityPresets.All.FirstOrDefault(p => p.Capabilities == capabilities)?.Description
        ?? "Custom: a set of permissions none of the choices has.";

    /// <summary>The short status beside a client's name; <c>Kind</c> picks its color in Settings.razor.css.</summary>
    internal static (string Kind, string Text) McpClientStatus(McpGrantSummary? grant) => grant switch
    {
        null => ("none", "No token"),
        { LastSeenAt: null } => ("waiting", "Not connected yet"),
        _ => ("connected", "Connected"),
    };

    internal static string McpClientHelp(McpClientInfo client, McpGrantSummary? grant) => grant switch
    {
        null => $"No token. Create one to let {client.DisplayName} connect.",
        { LastSeenAt: null } => $"Token in {client.TokenVariable}. Not connected yet: restart terminals and editors opened before the token was created."
            + (client.SetupNote is null ? "" : " " + client.SetupNote),
        _ => $"Token in {client.TokenVariable}. Last connected {grant.LastSeenAt:yyyy-MM-dd HH:mm} UTC"
             + (grant.LastClientName is null ? "." : $" by {grant.LastClientName} {grant.LastClientVersion}."),
    };

    private async Task OnMcpEndpointChanged(ChangeEventArgs e)
    {
        var enabled = e.Value is true;
        await RunMcpAsync(async () =>
        {
            await McpAccess.SetEnabledAsync(enabled);
            ShowMcp(enabled ? "AI agents can connect." : "AI agents are refused.", MessageSeverity.Info);
        });
        mcpEndpointAttempt++;
    }


    private async Task CreateMcpTokenAsync(McpClientInfo client)
    {
        var replacing = mcpGrants.Any(g => g.ClientId == client.Id);
        await RunMcpAsync(client, replacing ? "Replacing token…" : "Creating token…", async () =>
        {
            // A replaced token keeps what the client was allowed to do.
            var capabilities = mcpGrants.FirstOrDefault(g => g.ClientId == client.Id)?.Capabilities ?? McpCapabilities.Default;
            var (grant, token) = await McpGrants.CreateAsync(client.Id, capabilities);
            var error = await McpTokens.SetAsync(client.TokenVariable, token);
            if (error is not null)
            {
                // The token was never stored anywhere the client can read it, so the grant is of no use.
                await McpGrants.RevokeAsync(grant.GrantId);
                ShowMcp(error, MessageSeverity.Error);
            }
            else
            {
                ShowMcp($"{client.DisplayName} has a new token in {client.TokenVariable}. Restart open terminals and editors to pick it up.", MessageSeverity.Info);
            }

            mcpGrants = await McpGrants.ListActiveAsync();
        });
    }

    private int mcpCapabilityAttempt;

    private string McpCapabilityKey(McpGrantSummary grant) => $"{grant.GrantId}-{mcpCapabilityAttempt}";

    /// <summary>Changes what a client may do; the token stays. A replaced token keeps the choice.</summary>
    private async Task OnMcpCapabilitiesChanged(McpClientInfo client, McpGrantSummary grant, ChangeEventArgs e)
    {
        if (!int.TryParse(e.Value?.ToString(), out var value)
            || GrayMoon.App.Services.Mcp.McpCapabilityPresets.All.FirstOrDefault(p => (int)p.Capabilities == value) is not { } preset)
        {
            mcpCapabilityAttempt++;
            return;
        }

        await RunMcpAsync(client, "Changing permissions…", async () =>
        {
            var changed = await McpGrants.SetCapabilitiesAsync(grant.GrantId, preset.Capabilities);
            ShowMcp(changed
                    ? $"{client.DisplayName}: {preset.Label}. Restart {client.DisplayName} to see the new list of tools."
                    : $"{client.DisplayName}'s token was revoked; nothing changed.",
                changed ? MessageSeverity.Info : MessageSeverity.Warning);
            mcpGrants = await McpGrants.ListActiveAsync();
        });
        mcpCapabilityAttempt++;
    }

    private async Task RevokeMcpTokenAsync(McpClientInfo client, McpGrantSummary grant)
    {
        await RunMcpAsync(client, "Revoking token…", async () =>
        {
            var stopped = await AiOperationsControls.RevokeGrantAsync(grant.GrantId);
            var error = await McpTokens.SetAsync(client.TokenVariable, string.Empty);
            var stoppedText = stopped == 0 ? string.Empty : $" {stopped} running operation(s) of it were asked to stop.";
            ShowMcp(error is null
                    ? $"{client.DisplayName}'s token is revoked and removed.{stoppedText}"
                    : $"{client.DisplayName}'s token is revoked; GrayMoon refuses it.{stoppedText} {error}",
                error is null ? MessageSeverity.Info : MessageSeverity.Warning);
            mcpGrants = await McpGrants.ListActiveAsync();
        });
    }

    /// <summary>Runs a change to one client with an overlay on its card, so the wait for GrayMoon Desktop is visible.</summary>
    private Task RunMcpAsync(McpClientInfo client, string busyText, Func<Task> action) => RunMcpAsync(action, client.Id, busyText);

    private async Task RunMcpAsync(Func<Task> action, string? busyClientId = null, string? busyText = null)
    {
        if (mcpBusy)
            return;
        mcpBusy = true;
        mcpBusyClientId = busyClientId;
        mcpBusyText = busyText;
        mcpMessage = null;
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "AI agent setting failed");
            ShowMcp(ex.Message, MessageSeverity.Error);
        }
        finally
        {
            mcpBusy = false;
            mcpBusyClientId = null;
            mcpBusyText = null;
        }
    }

    private void ShowMcp(string message, MessageSeverity severity)
    {
        mcpMessage = message;
        mcpMessageSeverity = severity;
    }
}
