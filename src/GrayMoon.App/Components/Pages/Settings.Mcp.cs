using GrayMoon.App.Components.AiOperations;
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

    /// <summary>What was found for each client on this computer; null until GrayMoon Desktop has answered.</summary>
    private IReadOnlyList<McpClientConnection>? mcpConnections;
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
        mcpConnections = await McpConnector.GetAsync();
        StateHasChanged();
    }

    [Inject]
    private McpClientConnector McpConnector { get; set; } = null!;

    [Inject]
    private ILogger<Settings> Logger { get; set; } = null!;

    /// <summary>The choice a client has; null when its permissions were set in an earlier version and match none.</summary>
    internal static McpCapabilityPreset? McpPreset(McpGrantSummary grant) => McpCapabilityPresets.Find(grant.Capabilities, grant.MaxCapabilities);

    internal static string McpPresetText(McpCapabilityPreset preset) =>
        preset == McpCapabilityPresets.Recommended ? preset.Label + " (recommended)" : preset.Label;

    /// <summary>
    /// What the client may do, in full. Permissions of an earlier version stay as they are until a person picks a choice,
    /// so each part of them is named.
    /// </summary>
    internal static string McpPermissionText(McpGrantSummary grant)
    {
        if (McpPreset(grant) is { } preset)
            return preset.Description;

        var caller = new McpCaller(grant.GrantId, grant.ClientId, grant.Capabilities, grant.MaxCapabilities);
        bool May(McpCapabilities capability) => (grant.Capabilities & capability) != 0;
        List<string> parts = ["Set in an earlier version and kept until you choose another. It reads the state of Workspaces."];
        if (May(McpCapabilities.LocalMutation))
            parts.Add("It pulls and creates Features and branches.");
        if (May(McpCapabilities.Commit))
            parts.Add("It commits everywhere without asking.");
        else if (May(McpCapabilities.CommitInFeatures))
            parts.Add("It commits in Features without asking.");
        if (May(McpCapabilities.RemotePush))
            parts.Add("It pushes and opens pull requests everywhere without asking.");
        if (May(McpCapabilities.Destructive))
            parts.Add("It asks you before every merge or removal that could lose commits.");
        if (caller.Extras != McpCapabilities.None)
        {
            var asks = (caller.Extras & McpCapabilities.RemotePush) == 0 ? "commit"
                : (caller.Extras & McpCapabilities.Commit) == 0 ? "push and open pull requests"
                : "commit, push and open pull requests";
            parts.Add($"It asks you once per Feature before it may {asks} there.");
        }

        return string.Join(' ', parts);
    }

    /// <summary>The short status beside a client's name; <c>Kind</c> picks its color in Settings.razor.css.</summary>
    internal static (string Kind, string Text) McpClientStatus(McpClientConnection? connection) => connection switch
    {
        null => ("none", "Checking..."),
        { Problem: not null } => ("failed", "Not checked"),
        { Ready: true } => ("connected", "Ready"),
        { Detected: false } => ("none", "Not installed"),
        { Grant: not null } => ("waiting", "Not connected"),
        _ => ("none", "Not connected"),
    };

    internal static string McpClientHelp(McpClientInfo client, McpClientConnection? connection) => connection switch
    {
        null => string.Empty,
        { Problem: { } problem } => problem,
        { Ready: false } => $"Connect lets {client.DisplayName} see GrayMoon in every folder. It works in the Workspaces you turn on.",
        { Grant: { LastSeenAt: { } seen } grant } => $"Last used {seen:yyyy-MM-dd HH:mm} UTC"
            + (grant.LastClientName is null ? "." : $" by {grant.LastClientName} {grant.LastClientVersion}."),
        _ => $"Start a new {client.DisplayName} session to use GrayMoon." + (client.SetupNote is null ? "" : " " + client.SetupNote),
    };

    private McpClientConnection? McpConnection(McpClientInfo client) => mcpConnections?.FirstOrDefault(c => c.Client.Id == client.Id);

    private Task ConnectMcpAsync(McpClientInfo client) => RunMcpAsync(client, $"Connecting {client.DisplayName}…", async () =>
    {
        var result = await McpConnector.ConnectAsync(client);
        await RefreshMcpAsync();
        ShowMcp(result.Problem ?? $"{client.DisplayName}: {Modals.WorkspaceAiAgentsSection.ClientText(result, connectedNow: true)}",
            result.Ready ? MessageSeverity.Info : MessageSeverity.Error);
    });

    private async Task RefreshMcpAsync()
    {
        mcpGrants = await McpGrants.ListActiveAsync();
        mcpConnections = await McpConnector.GetAsync();
    }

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
            // A replaced token keeps what the client was allowed to do, and what it may ask for.
            var replaced = mcpGrants.FirstOrDefault(g => g.ClientId == client.Id);
            var preset = McpCapabilityPresets.Recommended;
            var (grant, token) = await McpGrants.CreateAsync(
                client.Id, replaced?.Capabilities ?? preset.Capabilities, maxCapabilities: replaced is null ? preset.MaxCapabilities : replaced.MaxCapabilities);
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

            await RefreshMcpAsync();
        });
    }

    private int mcpCapabilityAttempt;

    private string McpCapabilityKey(McpGrantSummary grant) => $"{grant.GrantId}-{mcpCapabilityAttempt}";

    /// <summary>Follows the result of a changed permission or choice when open work authorizations ended with it.</summary>
    private static string McpEndedText(McpAccessChange change) =>
        change.RevokedAuthorizations > 0 ? " Requests you had approved for it in a Feature were ended." : string.Empty;

    /// <summary>Changes what a client may do and ask for; the token stays. A replaced token keeps the choice.</summary>
    private async Task OnMcpAccessChanged(McpClientInfo client, McpGrantSummary grant, ChangeEventArgs e)
    {
        if (McpCapabilityPresets.All.FirstOrDefault(p => p.Label == e.Value?.ToString()) is not { } preset)
        {
            mcpCapabilityAttempt++;
            return;
        }

        await RunMcpAsync(client, "Changing permissions…", async () =>
        {
            var changed = await McpGrants.SetAccessAsync(grant.GrantId, preset.Capabilities, preset.MaxCapabilities);
            mcpGrants = await McpGrants.ListActiveAsync();
            ShowMcp(changed.Changed
                    ? $"{client.DisplayName}: {preset.Label}. Restart {client.DisplayName} to see the new list of tools.{McpEndedText(changed)}"
                    : $"{client.DisplayName}'s token was revoked; nothing changed.",
                changed.Changed ? MessageSeverity.Info : MessageSeverity.Warning);
        });
        mcpCapabilityAttempt++;
    }

    private async Task RevokeMcpTokenAsync(McpClientInfo client, McpGrantSummary grant)
    {
        await RunMcpAsync(client, $"Disconnecting {client.DisplayName}…", async () =>
        {
            var stopped = await AiOperationsControls.RevokeGrantAsync(grant.GrantId);
            var error = await McpConnector.RemoveAsync(client);
            var tokenError = await McpTokens.SetAsync(client.TokenVariable, string.Empty);
            error = error is null ? tokenError : tokenError is null ? error : $"{error} {tokenError}";
            var stoppedText = stopped == 0 ? string.Empty : $" {stopped} running operation(s) of it were asked to stop.";
            ShowMcp(error is null
                    ? $"{client.DisplayName} is disconnected.{stoppedText}"
                    : $"GrayMoon refuses {client.DisplayName} now.{stoppedText} {error}",
                error is null ? MessageSeverity.Info : MessageSeverity.Warning);
            await RefreshMcpAsync();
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
