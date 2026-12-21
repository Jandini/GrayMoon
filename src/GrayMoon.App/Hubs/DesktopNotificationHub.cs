using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Worker;
using Microsoft.AspNetCore.SignalR;

namespace GrayMoon.App.Hubs;

/// <summary>
/// Desktop notification hub - exists for IHubContext&lt;DesktopNotificationHub&gt;.
/// Only registered when GrayMoon.App is running in desktop mode (--desktop flag).
///
/// Push notifications to GrayMoon.Desktop by injecting IHubContext&lt;DesktopNotificationHub&gt;
/// and calling Clients.All.SendAsync("Notify", notification).
///
/// Wire contract: see GrayMoon.Desktop/Models/DesktopNotification.cs
/// Notification method name: "Notify"
///
/// Push the currently selected workspace by calling
/// Clients.All.SendAsync("WorkspaceChanged", context) with a <see cref="WorkspaceContext"/>.
/// Wire contract: see GrayMoon.Desktop/Models/WorkspaceContext.cs
/// Notification method name: "WorkspaceChanged"
///
/// Top bar visibility is a bool pushed as "TopBarVisibleChanged" (see DesktopTopBarState). It is
/// also caught up on every (re)connect, and GrayMoon.Desktop calls the "SetTopBarVisible" hub
/// method (below) when the user toggles it from the tray menu - the App's database is the single
/// source of truth, not a file on the Desktop side.
///
/// A startup Worker version mismatch is pushed once as "WorkerUpgradeRequired"
/// (<see cref="WorkerUpgradePrompt"/>). GrayMoon.Desktop calls "UpgradeWorker" when the user
/// accepts that dialog, or straight away when the prompt says AutoUpdate. The "always update"
/// choice is stored by the "SetWorkerAutoUpdate" hub method (below).
/// </summary>
public sealed class DesktopNotificationHub(
    DesktopWorkspaceContextTracker workspaceContextTracker,
    DesktopTopBarState topBarState,
    AppSettingRepository appSettingRepository,
    WorkerUpgradeStartupPrompt workerUpgradeStartupPrompt,
    WorkerConnectionTracker workerConnectionTracker,
    IWorkerBridge workerBridge,
    GrayMoon.App.Services.AgentSkills.AgentIntegrationStateStore agentIntegration) : Hub
{
    public override async Task OnConnectedAsync()
    {
        await base.OnConnectedAsync();

        // Catch up a newly-connected (or reconnected) client with the last known workspace
        // selection, so the window title is never left stale after a connection gap.
        var current = workspaceContextTracker.Current;
        if (current is not null)
        {
            await Clients.Caller.SendAsync("WorkspaceChanged", current);
        }

        // Same idea for the top bar: the tray context menu label must always match reality,
        // even right after (re)connecting.
        await Clients.Caller.SendAsync("TopBarVisibleChanged", topBarState.IsVisible);

        var workerUpgrade = workerUpgradeStartupPrompt.OnDesktopConnected();
        if (workerUpgrade is not null)
        {
            var autoUpdate = await appSettingRepository.GetBoolAsync(AppSettingRepository.WorkerAutoUpdateKey);
            await Clients.Caller.SendAsync(WorkerUpgradePrompt.ClientEventName, workerUpgrade with { AutoUpdate = autoUpdate });
        }

        // The MCP tool contract this App serves: Desktop brings the user-level skills it installed up to its own
        // package for it (never installs new ones) and answers with ReportAgentIntegration.
        await Clients.Caller.SendAsync(GrayMoon.App.Services.AgentSkills.AgentIntegrationHub.ContractEvent, GrayMoon.App.Services.Mcp.McpToolContract.Version);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        workerUpgradeStartupPrompt.OnDesktopDisconnected();
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Called by GrayMoon.Desktop when the user toggles "Show/Hide Top Bar" from the tray menu.
    /// Persists the change to the App's database, updates the in-memory state every already-open
    /// Blazor circuit reads live, and broadcasts the confirmed value back to every connected
    /// client (including the caller) so the tray label only ever shows what was actually applied.
    /// </summary>
    public async Task SetTopBarVisible(bool visible)
    {
        await appSettingRepository.SetBoolAsync(AppSettingRepository.TopBarShowKey, visible);
        topBarState.SetVisible(visible);
        await Clients.All.SendAsync("TopBarVisibleChanged", visible);
    }

    /// <summary>
    /// Called by GrayMoon.Desktop after it looked at the user-level skill folders (start, reconcile, an action). Only
    /// which known folders are installed and current is kept; it starts the retirement of the legacy Workspace copies.
    /// </summary>
    public Task ReportAgentIntegration(GrayMoon.App.Services.AgentSkills.AgentIntegrationWireState state) =>
        agentIntegration.ReportAsync(state, Context.ConnectionAborted);

    /// <summary>
    /// Called by GrayMoon.Desktop when the user ticks "Always update the Worker" in the startup
    /// upgrade dialog. This is the same stored setting as the checkbox on the Worker page.
    /// </summary>
    public Task SetWorkerAutoUpdate(bool enabled) =>
        appSettingRepository.SetBoolAsync(AppSettingRepository.WorkerAutoUpdateKey, enabled);

    /// <summary>
    /// Called by GrayMoon.Desktop when the user accepts the startup Worker upgrade dialog.
    /// Starts the same Worker self-update the Worker page runs. The dialog does not stay open
    /// for this call: the install continues after the Worker process is replaced.
    /// </summary>
    public async Task UpgradeWorker()
    {
        var http = Context.GetHttpContext();
        if (http is null)
            throw new HubException("GrayMoon could not determine its address for the Worker install.");

        var installUrl = $"{http.Request.Scheme}://{http.Request.Host}/api/worker/install";
        var response = await workerBridge.SendCommandAsync(WorkerHubMethods.SelfUpdate, new { installUrl });
        if (response.Success)
            return;

        // The install script stops the Worker before ResponseCommand can be sent. That failed
        // round-trip is the update running, and the in-progress flag is left set so the tray
        // reports installing instead of an unexpected offline.
        if (workerConnectionTracker.IsSelfUpdateInProgress)
            return;

        throw new HubException(string.IsNullOrWhiteSpace(response.Error) ? "Worker update failed." : response.Error);
    }
}
