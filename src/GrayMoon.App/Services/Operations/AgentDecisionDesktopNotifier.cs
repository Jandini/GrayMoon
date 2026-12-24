using System.Collections.Concurrent;
using System.Threading.Channels;
using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Hubs;
using GrayMoon.App.Services.Mcp;
using Microsoft.AspNetCore.SignalR;

namespace GrayMoon.App.Services.Operations;

/// <summary>
/// Sends one Windows notification for every request of an agent that starts to wait for a person: a one-time approval, a
/// merge authorization or a work authorization (<see cref="AgentDecisionCard.Project"/>, the same as the corner cards).
/// Clicking it brings GrayMoon to the front and opens no page: the request card is there on every page. The decision is made in GrayMoon, never in the notification.
/// Desktop shows it only while GrayMoon is in the tray, and drops it otherwise: the corner card is there then.
/// <para>
/// The stores raise <c>Changed</c> inside a write, so a change only signals the one loop here, which reads what waits and
/// announces the ids it has not announced. Nothing is read or counted as announced while no GrayMoon.Desktop is connected
/// (<see cref="OnDesktopConnected"/>, called by <see cref="DesktopNotificationHub"/>): a request that already waited when
/// the App started is announced once Desktop is there. A send to a connection that just went succeeds and reaches nobody, so an
/// id counts as announced only when a connection from before the send is still there after it. In Docker the hub is not mapped, so nobody connects and nothing is sent.
/// </para>
/// </summary>
public sealed class AgentDecisionDesktopNotifier(
    OperationApprovalStore approvals,
    MergeAuthorizationStore merges,
    WorkAuthorizationStore work,
    McpAccessState mcpAccess,
    IHubContext<DesktopNotificationHub> desktopHub,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<AgentDecisionDesktopNotifier> logger) : BackgroundService
{
    // One pending signal is enough: the read it leads to sees every change before it.
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>The ids announced that still wait. Used by the loop only.</summary>
    private readonly HashSet<string> _announced = new(StringComparer.Ordinal);

    /// <summary>The ids of the Desktop connections to the hub.</summary>
    private readonly ConcurrentDictionary<string, bool> _desktops = new(StringComparer.Ordinal);
    private bool _subscribed;

    internal int AnnouncedCount => _announced.Count;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        approvals.Changed += Signal;
        merges.Changed += Signal;
        work.Changed += Signal;
        mcpAccess.Changed += Signal;
        _subscribed = true;
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        Unsubscribe();
        base.Dispose();
    }

    public void OnDesktopConnected(string connectionId)
    {
        _desktops[connectionId] = true;
        Signal();
    }

    public void OnDesktopDisconnected(string connectionId) => _desktops.TryRemove(connectionId, out _);

    private void Signal() => _signals.Writer.TryWrite(true);

    private void Unsubscribe()
    {
        if (!_subscribed)
            return;
        _subscribed = false;
        approvals.Changed -= Signal;
        merges.Changed -= Signal;
        work.Changed -= Signal;
        mcpAccess.Changed -= Signal;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var _ in _signals.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await AnnounceNewAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // What was not announced is tried again at the next change.
                logger.LogWarning(ex, "The agent requests that wait for a person could not be announced in Windows");
            }
        }
    }

    private async Task AnnounceNewAsync(CancellationToken cancellationToken)
    {
        if (_desktops.IsEmpty || !mcpAccess.Enabled)
            return;

        IReadOnlyList<AgentDecisionCard> waiting;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var view = await scope.ServiceProvider.GetRequiredService<AiOperationsControls>().LoadAsync(cancellationToken);
            waiting = AgentDecisionCard.Project(view, timeProvider.GetUtcNow());
        }

        _announced.IntersectWith(waiting.Select(card => card.Id));
        foreach (var card in waiting)
        {
            if (_announced.Contains(card.Id))
                continue;
            var connected = _desktops.Keys;
            await desktopHub.Clients.All.SendAsync("Notify", ToNotification(card), cancellationToken);
            // Nobody left who can have received it: the next connection signals this loop again.
            if (!connected.Any(_desktops.ContainsKey))
                return;
            _announced.Add(card.Id);
        }
    }

    private DesktopNotification ToNotification(AgentDecisionCard card) => new(
        card.Id,
        card.Title,
        $"{card.Place}\n{card.Client}",
        DesktopNotificationSeverity.Warning,
        NavigationPath: null,
        CreatedAt: timeProvider.GetUtcNow());
}
