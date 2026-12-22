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

    /// <summary>What the client's permission allows, in full; a set of capabilities no preset has is "Custom".</summary>
    internal static string McpPermissionText(McpCapabilities capabilities) =>
        McpCapabilityPresets.All.FirstOrDefault(p => p.Capabilities == capabilities)?.Description
        ?? "Custom: a set of permissions none of the choices has.";

    /// <summary>
    /// What a person may let a client with these permissions ask for, in one Feature at a time. Only choices that add
    /// something; none when the client may already commit and push.
    /// </summary>
    internal static IReadOnlyList<(McpCapabilities Max, string Label)> McpCeilingChoices(McpCapabilities capabilities)
    {
        if ((McpCaller.Elevatable & ~capabilities) == McpCapabilities.None)
            return [];
        List<(McpCapabilities, string)> choices = [(McpCapabilities.None, "Nothing more")];
        if ((capabilities & McpCapabilities.Commit) == 0)
            choices.Add((McpCapabilities.Commit, "Commit"));
        if ((capabilities & McpCapabilities.RemotePush) == 0)
            choices.Add((McpCaller.Elevatable, "Commit and push"));
        return choices;
    }

    /// <summary>True when <paramref name="max"/> adds to the grant what its stored ceiling adds.</summary>
    internal static bool IsMcpCeiling(McpGrantSummary grant, McpCapabilities max) =>
        (max & ~grant.Capabilities) == ((grant.MaxCapabilities ?? McpCapabilities.None) & ~grant.Capabilities);

    internal static string McpCeilingText(McpGrantSummary grant) => (grant.MaxCapabilities & ~grant.Capabilities) switch
    {
        null or McpCapabilities.None => "It cannot ask for more than its permissions.",
        McpCapabilities.Commit => "It can ask to commit in one Feature for a limited time. Each request waits for your approval on the Agents page.",
        McpCapabilities.RemotePush => "It can ask to push and open pull requests in one Feature for a limited time. Each request waits for your approval on the Agents page.",
        _ => "It can ask to commit, push and open pull requests in one Feature for a limited time. Each request waits for your approval on the Agents page.",
    };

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
            var (grant, token) = await McpGrants.CreateAsync(
                client.Id, replaced?.Capabilities ?? McpCapabilities.Default, maxCapabilities: replaced?.MaxCapabilities);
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

    /// <summary>What the stored ceiling adds to the grant's permissions.</summary>
    private static McpCapabilities McpExtras(McpGrantSummary grant) => (grant.MaxCapabilities ?? McpCapabilities.None) & ~grant.Capabilities;

    /// <summary>Follows the result of changed permissions when the kept choice added nothing before and counts again now.</summary>
    private static string McpAgainText(McpGrantSummary before, McpGrantSummary? after)
    {
        if (after is null || McpExtras(before) != McpCapabilities.None)
            return string.Empty;
        var operations = McpExtras(after) switch
        {
            McpCapabilities.None => null,
            McpCapabilities.Commit => "commit",
            McpCapabilities.RemotePush => "push",
            _ => "commit and push",
        };
        return operations is null ? string.Empty : $" It can again ask to {operations} in one Feature, with your approval each time.";
    }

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
            mcpGrants = await McpGrants.ListActiveAsync();
            var again = McpAgainText(grant, mcpGrants.FirstOrDefault(g => g.GrantId == grant.GrantId));
            ShowMcp(changed.Changed
                    ? $"{client.DisplayName}: {preset.Label}. Restart {client.DisplayName} to see the new list of tools.{McpEndedText(changed)}{again}"
                    : $"{client.DisplayName}'s token was revoked; nothing changed.",
                changed.Changed ? MessageSeverity.Info : MessageSeverity.Warning);
        });
        mcpCapabilityAttempt++;
    }

    /// <summary>Changes what a client may ask for in one Feature at a time; its permissions and its token stay.</summary>
    private async Task OnMcpCeilingChanged(McpClientInfo client, McpGrantSummary grant, ChangeEventArgs e)
    {
        var choices = McpCeilingChoices(grant.Capabilities).Where(c => ((int)c.Max).ToString() == e.Value?.ToString()).ToList();
        if (choices.Count == 0)
        {
            mcpCapabilityAttempt++;
            return;
        }

        var (max, label) = choices[0];
        await RunMcpAsync(client, "Changing permissions…", async () =>
        {
            var changed = await McpGrants.SetCeilingAsync(grant.GrantId, max == McpCapabilities.None ? null : max);
            ShowMcp(changed.Changed
                    ? $"{client.DisplayName}, with your approval: {label}. Restart {client.DisplayName} to see the new list of tools.{McpEndedText(changed)}"
                    : $"{client.DisplayName}'s token was revoked; nothing changed.",
                changed.Changed ? MessageSeverity.Info : MessageSeverity.Warning);
            mcpGrants = await McpGrants.ListActiveAsync();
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
