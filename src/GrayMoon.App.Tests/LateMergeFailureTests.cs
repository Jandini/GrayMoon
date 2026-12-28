using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Hubs;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests;

/// <summary>
/// The bridge stops waiting for a command at once when its job is cancelled, and the Worker answers after that. A merge
/// that the cancelled command could not undo is only in that answer, so it must reach the person.
/// </summary>
public sealed class LateMergeFailureTests
{
    private const string Folder = @"C:\features\login\api";
    private const string Message = "The pull stopped in the middle of a merge and could not be undone. index.lock exists.";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merge_left_open_by_a_command_nobody_waits_for_any_more_is_a_card_that_stays(bool cancelled)
    {
        await using var tab = await Tab.OpenAsync();
        var requestId = await tab.SendAndStopWaitingAsync(cancelled);

        await tab.AnswerAsync(requestId, new { success = false, mergeAbortFailed = true, mergeLeftOpenIn = Folder });

        var card = Assert.Single(tab.Corner.Results);
        Assert.Equal((MessageSeverity.Error, "A merge is still open", Message), (card.Severity, card.Title, card.Text));
        Assert.Equal(Folder, Assert.Single(card.Lines).Name);
        var html = await tab.Page.HtmlAsync();
        Assert.Contains("could not be undone", html, StringComparison.Ordinal);
        Assert.Contains(Folder, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Any_other_late_answer_stays_silent()
    {
        await using var tab = await Tab.OpenAsync();
        var requestId = await tab.SendAndStopWaitingAsync(cancelled: true);

        await tab.AnswerAsync(requestId, new { success = false, mergeAbortFailed = false });
        await tab.AnswerAsync(requestId, null);
        await tab.AnswerAsync(requestId, new[] { "a list" });

        Assert.Empty(tab.Corner.Results);
    }

    [Fact]
    public async Task An_answer_somebody_waits_for_goes_to_the_caller_only()
    {
        await using var tab = await Tab.OpenAsync();
        var run = tab.Bridge.SendCommandAsync("CommitSyncRepository", new { });
        var requestId = await tab.Hub.RequestId.Task;

        await tab.AnswerAsync(requestId, new { success = false, mergeAbortFailed = true, mergeLeftOpenIn = Folder });

        Assert.Equal(Message, (await run).Error);
        Assert.Empty(tab.Corner.Results);
    }

    private sealed class Tab(ServiceProvider services, ComponentTestRenderer page) : IAsyncDisposable
    {
        private readonly WorkerConnectionTracker _tracker = Connected();
        private readonly ManualClock _clock = new();
        private WorkerBridge? _bridge;

        public ComponentTestRenderer Page => page;
        public SentCommands Hub { get; } = new();
        public MessageCornerService Corner => services.GetRequiredService<MessageCornerService>();

        public WorkerBridge Bridge => _bridge ??= new WorkerBridge(
            Hub, _tracker, new WorkerCommandCancelSender(Hub, _tracker, NullLogger<WorkerCommandCancelSender>.Instance),
            Options.Create(new WorkerBridgeOptions { CommandTimeoutSeconds = 1 }), NullLogger<WorkerBridge>.Instance, _clock);

        public static async Task<Tab> OpenAsync()
        {
            var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton<IFeatureRemovalQueue, NoRemovals>()
                .AddSingleton<IToastService, ToastService>()
                .AddSingleton<MessageCornerService>()
                .AddSingleton<LateMergeFailures>()
                .BuildServiceProvider();
            var page = new ComponentTestRenderer(services);
            await page.RenderAsync<MessageCorner>();
            return new Tab(services, page);
        }

        public async Task<string> SendAndStopWaitingAsync(bool cancelled)
        {
            using var job = new CancellationTokenSource();
            var run = Bridge.SendCommandAsync("CommitSyncRepository", new { }, job.Token);
            var requestId = await Hub.RequestId.Task;
            if (cancelled)
            {
                await job.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            }
            else
            {
                _clock.Advance(TimeSpan.FromSeconds(1));
                Assert.Contains("timed out", (await run).Error, StringComparison.Ordinal);
            }

            return requestId;
        }

        /// <summary>The answer as the hub gets it from the Worker.</summary>
        public Task AnswerAsync(string requestId, object? data)
        {
            // What this call does not use is not given.
            using var hub = new WorkerHub(
                _tracker, null!, null!, null!, null!, null!, null!, services.GetRequiredService<LateMergeFailures>(), NullLogger<WorkerHub>.Instance);
            return hub.ResponseCommand(requestId, new WorkerCommandResponse(false, data is null ? null : JsonSerializer.SerializeToElement(data), Message));
        }

        public async ValueTask DisposeAsync()
        {
            await page.DisposeAsync();
            await services.DisposeAsync();
        }

        private static WorkerConnectionTracker Connected()
        {
            var tracker = new WorkerConnectionTracker("2.0.0");
            tracker.OnWorkerConnected("worker-1");
            tracker.ReportWorkerSemVer("worker-1", "2.0.0");
            return tracker;
        }
    }

    private sealed class SentCommands : IHubContext<WorkerHub>, IHubClients, IClientProxy
    {
        public TaskCompletionSource<string> RequestId { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (method == WorkerHubMethods.RequestCommand && args is [string id, ..])
                RequestId.TrySetResult(id);
            return Task.CompletedTask;
        }

        IHubClients IHubContext<WorkerHub>.Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => this;
        public IClientProxy All => this;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;
        public IClientProxy Group(string groupName) => this;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => this;
        public IClientProxy User(string userId) => this;
        public IClientProxy Users(IReadOnlyList<string> userIds) => this;
    }

    private sealed class NoRemovals : IFeatureRemovalQueue
    {
        public event Action? Waiting { add { } remove { } }
        public event Action<FeatureRemovalCompleted>? Completed { add { } remove { } }

        public Task<bool> TryEnqueueAsync(WorkspaceFeatureContextId featureContextId, RemoveFeatureOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public bool IsPending(WorkspaceFeatureContextId featureContextId) => false;

        public IReadOnlyList<FeatureRemovalWaiting> ListWaiting() => [];
    }
}
