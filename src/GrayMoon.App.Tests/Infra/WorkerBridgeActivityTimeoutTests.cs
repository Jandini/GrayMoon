using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Hubs;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Infra;

/// <summary>The bridge command timeout is an inactivity bound: streamed Worker output keeps a long command alive.</summary>
public sealed class WorkerBridgeActivityTimeoutTests
{
    [Fact]
    public async Task Streamed_output_keeps_a_command_alive_past_the_timeout()
    {
        var hub = new CapturingHub();
        var clock = new ManualClock();
        var bridge = CreateBridge(hub, timeoutSeconds: 1, clock);

        var run = bridge.SendCommandAsync("SyncRepository", new { });
        var requestId = await hub.RequestIdAsync();
        for (var i = 0; i < 6; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(400)); // 2.4 s in total, longer than the 1 s window
            Assert.False(run.IsCompleted);
            WorkerResponseDelivery.ReportStreamLine(requestId, new WorkerCommandStreamLine(null, WorkerCommandStreamKind.Stdout, "Receiving objects: 1%"));
        }

        WorkerResponseDelivery.Complete(requestId, new WorkerCommandResponse(true, null, null));

        var response = await run;
        Assert.True(response.Success, response.Error);
    }

    [Fact]
    public async Task A_silent_command_times_out()
    {
        var hub = new CapturingHub();
        var clock = new ManualClock();
        var bridge = CreateBridge(hub, timeoutSeconds: 1, clock);

        var run = bridge.SendCommandAsync("SyncRepository", new { });
        await hub.RequestIdAsync();
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(run.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var response = await run;

        Assert.False(response.Success);
        Assert.Contains("no response or output", response.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_silent_command_gives_its_place_to_the_next_comparison()
    {
        var hub = new CapturingHub();
        var clock = new ManualClock();
        var bridge = CreateBridge(hub, timeoutSeconds: 1, clock);
        var comparisons = new RevisionComparisonCache();
        async Task<HistoricalAnswer<List<GitRevisionFileChange>>> SilentAsync(CancellationToken ct) =>
            new(HistoricalOutcome.Failed, Error: (await bridge.SendCommandAsync(WorkerHubMethods.CompareGitRevisions, new { }, ct)).Error);
        Task<HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>> ReadAsync(int repository, Func<CancellationToken, Task<HistoricalAnswer<List<GitRevisionFileChange>>>> read) =>
            comparisons.GetAsync(new(1), new HistoricalRange(repository, "r", null, "x"), RevisionComparisonCache.TurnsOfOneView(), read, CancellationToken.None);

        // Every place of the App is taken by a read that gets no answer, and another view waits.
        var silent = Enumerable.Range(0, RevisionComparisonCache.MaxParallelReads).Select(i => ReadAsync(i, SilentAsync)).ToList();
        await hub.RequestIdAsync();
        var next = ReadAsync(99, _ => Task.FromResult(new HistoricalAnswer<List<GitRevisionFileChange>>(HistoricalOutcome.Ok, [])));
        Assert.False(next.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(HistoricalOutcome.Ok, (await next.WaitAsync(TimeSpan.FromSeconds(20))).Outcome);
        Assert.All(await Task.WhenAll(silent), a => Assert.Contains("no response or output", a.Error, StringComparison.Ordinal));
    }

    private static WorkerBridge CreateBridge(CapturingHub hub, int timeoutSeconds, TimeProvider clock)
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.OnWorkerConnected("worker-1");
        tracker.ReportWorkerSemVer("worker-1", "2.0.0");
        return new WorkerBridge(
            hub,
            tracker,
            new WorkerCommandCancelSender(hub, tracker, NullLogger<WorkerCommandCancelSender>.Instance),
            Options.Create(new WorkerBridgeOptions { CommandTimeoutSeconds = timeoutSeconds }),
            NullLogger<WorkerBridge>.Instance,
            clock);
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