using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Hubs;
using GrayMoon.App.Services.Worker;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Infra;

/// <summary>
/// The Worker badge pulses while the App waits for a Worker command, not only while the Worker has queued sync jobs:
/// the bridge reports every command to <see cref="WorkerCommandActivity"/>.
/// </summary>
public sealed class WorkerCommandActivityTests
{
    [Fact]
    public async Task A_command_in_flight_makes_the_activity_busy_until_the_hold_after_its_reply()
    {
        var clock = new ManualClock();
        var activity = new WorkerCommandActivity(clock);
        var changes = 0;
        activity.OnChanged((_, _) => changes++);
        var hub = new CapturingHub();
        var bridge = CreateBridge(hub, clock, activity);

        Assert.False(activity.IsBusy);
        var run = bridge.SendCommandAsync("GetGitChangeStatus", new { });
        var requestId = await hub.RequestIdAsync();

        Assert.True(activity.IsBusy);
        Assert.Equal(1, activity.InFlightCount);
        Assert.Equal(1, changes);

        WorkerResponseDelivery.Complete(requestId, new WorkerCommandResponse(true, null, null));
        await run;

        Assert.Equal(0, activity.InFlightCount);
        Assert.True(activity.IsBusy); // held, so a run of short commands does not flicker
        clock.Advance(WorkerCommandActivity.HoldTime - TimeSpan.FromMilliseconds(1));
        Assert.True(activity.IsBusy);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(activity.IsBusy);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void A_command_that_starts_during_the_hold_keeps_the_activity_busy_without_a_change()
    {
        var clock = new ManualClock();
        var activity = new WorkerCommandActivity(clock);
        var changes = 0;
        activity.OnChanged((_, _) => changes++);

        activity.Begin().Dispose();
        clock.Advance(WorkerCommandActivity.HoldTime / 2);
        var second = activity.Begin();
        clock.Advance(WorkerCommandActivity.HoldTime);

        Assert.True(activity.IsBusy);
        Assert.Equal(1, changes);

        second.Dispose();
        second.Dispose(); // a second dispose changes nothing
        Assert.Equal(0, activity.InFlightCount);
        clock.Advance(WorkerCommandActivity.HoldTime);
        Assert.False(activity.IsBusy);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void A_removed_handler_is_not_called()
    {
        var activity = new WorkerCommandActivity(new ManualClock());
        var changes = 0;
        EventHandler handler = (_, _) => changes++;
        activity.OnChanged(handler);
        activity.RemoveChanged(handler);

        activity.Begin();

        Assert.Equal(0, changes);
    }

    private static WorkerBridge CreateBridge(CapturingHub hub, TimeProvider clock, WorkerCommandActivity activity)
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.OnWorkerConnected("worker-1");
        tracker.ReportWorkerSemVer("worker-1", "2.0.0");
        return new WorkerBridge(
            hub,
            tracker,
            new WorkerCommandCancelSender(hub, tracker, NullLogger<WorkerCommandCancelSender>.Instance),
            Options.Create(new WorkerBridgeOptions { CommandTimeoutSeconds = 60 }),
            NullLogger<WorkerBridge>.Instance,
            clock,
            activity);
    }

    private sealed class CapturingHub : IHubContext<WorkerHub>
    {
        private readonly CapturingClients _clients = new();

        public Task<string> RequestIdAsync() => _clients.RequestId.Task;

        public IHubClients Clients => _clients;
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class CapturingClients : IHubClients, IClientProxy
    {
        public TaskCompletionSource<string> RequestId { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (method == WorkerHubMethods.RequestCommand && args.Length > 0 && args[0] is string id)
                RequestId.TrySetResult(id);
            return Task.CompletedTask;
        }

        public IClientProxy Client(string connectionId) => this;
        public IClientProxy All => this;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;
        public IClientProxy Group(string groupName) => this;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => this;
        public IClientProxy User(string userId) => this;
        public IClientProxy Users(IReadOnlyList<string> userIds) => this;
    }
}
