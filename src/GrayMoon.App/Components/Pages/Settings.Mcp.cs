using GrayMoon.App.Data;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The "AI agents" section of Settings (Desktop only): the endpoint switch of this installation, "Use GrayMoon" per
/// Workspace (the <c>mcp</c> switch of its graymoon.json and the client project files), and one token per AI client,
/// which GrayMoon Desktop keeps in that client's per-user environment variable. A token is never shown on the page.
/// </summary>
public sealed partial class Settings
{
    private sealed class McpWorkspaceRow
    {
        public required int WorkspaceId { get; init; }
        public required string Name { get; init; }
        public bool Enabled { get; set; }
        public McpWorkspaceStatus? Status { get; set; }
    }

    [Inject]
    private IDbContextFactory<AppDbContext> DbContextFactory { get; set; } = null!;

    private List<McpWorkspaceRow> mcpWorkspaces = [];
    private IReadOnlyList<McpGrantSummary> mcpGrants = [];
    private bool mcpBusy;
    private int mcpEndpointAttempt;
    private int mcpWorkspaceAttempt;
    private string? mcpMessage;
    private MessageSeverity mcpMessageSeverity = MessageSeverity.Info;

    private string McpSwitchKey(McpWorkspaceRow row) => $"{row.WorkspaceId}-{mcpWorkspaceAttempt}";

    private static string McpSwitchId(McpWorkspaceRow row) => $"mcpWorkspace{row.WorkspaceId}";

    private async Task LoadMcpAsync()
    {
        mcpGrants = await McpGrants.ListActiveAsync();
        await using var db = await DbContextFactory.CreateDbContextAsync();
        mcpWorkspaces = await db.Workspaces.AsNoTracking()
            .OrderBy(w => w.Name)
            .Select(w => new McpWorkspaceRow { WorkspaceId = w.WorkspaceId, Name = w.Name, Enabled = w.McpEnabled })
            .ToListAsync();
        StateHasChanged();

        // The file is the switch: read it (which also refreshes this computer's copy) and the client files.
        foreach (var row in mcpWorkspaces)
        {
            try
            {
                row.Status = await McpSetup.GetStatusAsync(row.WorkspaceId);
                row.Enabled = row.Status.Switch == true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogWarning(ex, "Could not read the AI agent setup of Workspace {WorkspaceId}", row.WorkspaceId);
            }
        }
    }

    [Inject]
    private ILogger<Settings> Logger { get; set; } = null!;

    private static string McpWorkspaceHelp(McpWorkspaceRow row) => row.Status switch
    {
        null => "Reading graymoon.json...",
        { HasWorkspaceRepository: false } => "Needs a Workspace repository: the setting lives in its graymoon.json.",
        { Switch: not true } => "Off. On adds GrayMoon to the project files of every AI client (no token is written).",
        var status => "On. " + string.Join(", ", status.Files.Select(f => $"{f.Path}: {FileState(f.State)}")),
    };

    private static string FileState(McpClientFileState state) => state switch
    {
        McpClientFileState.Current => "set",
        McpClientFileState.Missing => "missing",
        McpClientFileState.Outdated => "out of date",
        _ => "left alone (edit by hand)",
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

    private async Task OnMcpWorkspaceChanged(McpWorkspaceRow row, ChangeEventArgs e)
    {
        var enabled = e.Value is true;
        await RunMcpAsync(async () =>
        {
            var problems = await McpSetup.SetEnabledAsync(row.WorkspaceId, enabled);
            row.Status = await McpSetup.GetStatusAsync(row.WorkspaceId);
            row.Enabled = row.Status.Switch == true;
            if (problems.Count == 0)
                ShowMcp(enabled ? $"{row.Name} is open to AI agents. The files are in the Workspace repository's Git Changes." : $"{row.Name} is closed to AI agents.", MessageSeverity.Info);
            else
                ShowMcp(string.Join(" ", problems), MessageSeverity.Warning);
        });
        mcpWorkspaceAttempt++;
    }

    private async Task CreateMcpTokenAsync(McpClientInfo client)
    {
        await RunMcpAsync(async () =>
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

        await RunMcpAsync(async () =>
        {
            var changed = await McpGrants.SetCapabilitiesAsync(grant.GrantId, preset.Capabilities);
            ShowMcp(changed
                    ? $"{client.DisplayName} may now: {preset.Label.ToLowerInvariant()}. Restart {client.DisplayName} to see the new list of tools."
                    : $"{client.DisplayName}'s token was revoked; nothing changed.",
                changed ? MessageSeverity.Info : MessageSeverity.Warning);
            mcpGrants = await McpGrants.ListActiveAsync();
        });
        mcpCapabilityAttempt++;
    }

    private async Task RevokeMcpTokenAsync(McpClientInfo client, McpGrantSummary grant)
    {
        await RunMcpAsync(async () =>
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

    private async Task RunMcpAsync(Func<Task> action)
    {
        if (mcpBusy)
            return;
        mcpBusy = true;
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
        }
    }

    private void ShowMcp(string message, MessageSeverity severity)
    {
        mcpMessage = message;
        mcpMessageSeverity = severity;
    }
}
