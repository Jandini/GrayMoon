using GrayMoon.Abstractions.Worker;
using GrayMoon.Worker.Hosted;
using GrayMoon.Worker.Hub;
using GrayMoon.Worker.Jobs;
using GrayMoon.Worker.Queue;
using GrayMoon.Worker.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Infra;

/// <summary>
/// The SignalR client runs one handler at a time, so a RequestCommand that waits for room in a full queue would hold
/// back the CancelCommand meant to end it. This runs the real Worker connection against a real hub over a socket:
/// a request is sent into a full pool and cancelled right after, and the answer must still arrive.
/// </summary>
public sealed class CancelCommandDispatchTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task A_cancel_is_dispatched_while_an_earlier_request_waits_for_room_in_a_full_pool()
    {
        var state = new HubState();
        await using var app = await StartHubAsync(state);

        var readQueue = new ReadJobQueue(Options.Create(new WorkerOptions { MaxConcurrentReadCommands = 1 }));
        var factory = new CommandJobFactory();
        const int capacity = 8; // ReadJobQueue: max(MaxConcurrentReadCommands * 2, 8); nothing reads it, as in a busy pool
        for (var i = 0; i < capacity; i++)
            await readQueue.EnqueueAsync(factory.CreateCommandJob($"filler-{i}", "GetGitChangeStatus", Json("{}")));

        var other = new NoQueue();
        var service = new SignalRConnectionHostedService(
            new HubConnectionProvider(),
            other,
            readQueue,
            other,
            other,
            other,
            factory,
            new CommandJobCancellationRegistry(),
            new FakeWorkerSecretProvider("secret"),
            Options.Create(new WorkerOptions { AppHubUrl = $"{app.Urls.First()}/hub/worker" }),
            NullLogger<SignalRConnectionHostedService>.Instance);
        await using var _ = service;
        await service.StartAsync(CancellationToken.None);
        try
        {
            var connectionId = await state.Connected.Task.WaitAsync(Wait);
            // The hub sees the connection before the client is Connected: the SignalR client starts its receive loop
            // first and changes its state after. A request sent in between is handled while the Worker is still
            // "Connecting", and the Worker drops a response it cannot send (failed on CI, 2026-11-25). The Worker
            // reports its version only after its start returned, so from then on it can answer.
            await state.VersionReported.Task.WaitAsync(Wait);
            var clients = app.Services.GetRequiredService<IHubContext<FakeWorkerHub>>().Clients.Client(connectionId);

            // The request that cannot be queued, then its cancel: the second only arrives if the first returned.
            await clients.SendAsync(WorkerHubMethods.RequestCommand, "blocked", "GetGitChangeStatus", Json("{}"), (string?)null);
            await clients.SendAsync(WorkerHubMethods.CancelCommand, "blocked");

            var response = await state.Responses.Task.WaitAsync(Wait);
            Assert.Equal("blocked", response.RequestId);
            Assert.False(response.Response.Success);
            Assert.Equal("Command cancelled.", response.Response.Error);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>"Command cancelled." would say that somebody cancelled it.</summary>
    [Fact]
    public async Task A_command_in_a_folder_that_is_being_removed_says_so()
    {
        var state = new HubState();
        await using var app = await StartHubAsync(state);
        var options = Options.Create(new WorkerOptions { AppHubUrl = $"{app.Urls.First()}/hub/worker", MaxConcurrentReadCommands = 1 });
        var readQueue = new ReadJobQueue(options);
        var other = new NoQueue();
        var provider = new HubConnectionProvider();
        var cancellations = new CommandJobCancellationRegistry();
        await using var connection = new SignalRConnectionHostedService(
            provider, other, readQueue, other, other, other, new CommandJobFactory(), cancellations,
            new FakeWorkerSecretProvider("secret"), options, NullLogger<SignalRConnectionHostedService>.Instance);
        using var jobs = new ReadJobBackgroundService(
            readQueue, readQueue, new RemovedFolder(), new NoNotifications(), provider, cancellations, options, NullLogger<ReadJobBackgroundService>.Instance);
        await connection.StartAsync(CancellationToken.None);
        await jobs.StartAsync(CancellationToken.None);
        try
        {
            var connectionId = await state.Connected.Task.WaitAsync(Wait);
            await state.VersionReported.Task.WaitAsync(Wait);
            await app.Services.GetRequiredService<IHubContext<FakeWorkerHub>>().Clients.Client(connectionId)
                .SendAsync(WorkerHubMethods.RequestCommand, "removed", "GetGitChangeStatus", Json("{}"), (string?)null);

            var response = await state.Responses.Task.WaitAsync(Wait);
            Assert.Equal(("removed", false, "'C:/ws/repo' is being removed."), (response.RequestId, response.Response.Success, response.Response.Error));
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
            await connection.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// The job was cancelled, but its command ended with an answer: a merge it could not undo. That answer is the only
    /// report of it, and "Command cancelled." would hide it.
    /// </summary>
    [Fact]
    public async Task A_cancelled_command_that_still_answers_is_not_replaced_by_command_cancelled()
    {
        var state = new HubState();
        await using var app = await StartHubAsync(state);
        var options = Options.Create(new WorkerOptions { AppHubUrl = $"{app.Urls.First()}/hub/worker", MaxConcurrentReadCommands = 1 });
        var readQueue = new ReadJobQueue(options);
        var other = new NoQueue();
        var provider = new HubConnectionProvider();
        var cancellations = new CommandJobCancellationRegistry();
        await using var connection = new SignalRConnectionHostedService(
            provider, other, readQueue, other, other, other, new CommandJobFactory(), cancellations,
            new FakeWorkerSecretProvider("secret"), options, NullLogger<SignalRConnectionHostedService>.Instance);
        var command = new AnswersAfterCancel();
        using var jobs = new ReadJobBackgroundService(
            readQueue, readQueue, command, new NoNotifications(), provider, cancellations, options, NullLogger<ReadJobBackgroundService>.Instance);
        await connection.StartAsync(CancellationToken.None);
        await jobs.StartAsync(CancellationToken.None);
        try
        {
            var connectionId = await state.Connected.Task.WaitAsync(Wait);
            await state.VersionReported.Task.WaitAsync(Wait);
            var client = app.Services.GetRequiredService<IHubContext<FakeWorkerHub>>().Clients.Client(connectionId);
            await client.SendAsync(WorkerHubMethods.RequestCommand, "pull", "GetGitChangeStatus", Json("{}"), (string?)null);
            await command.Started.Task.WaitAsync(Wait);
            await client.SendAsync(WorkerHubMethods.CancelCommand, "pull");

            var response = await state.Responses.Task.WaitAsync(Wait);
            Assert.Equal(("pull", false, "The merge could not be undone."), (response.RequestId, response.Response.Success, response.Response.Error));
            Assert.True(((System.Text.Json.JsonElement)response.Response.Data!).GetProperty("mergeAbortFailed").GetBoolean());
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
            await connection.StopAsync(CancellationToken.None);
        }
    }

    private sealed class AnswersAfterCancel : Abstractions.ICommandDispatcher
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<object?> ExecuteAsync(string commandName, object request, CancellationToken cancellationToken = default)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var _ = cancellationToken.Register(() => cancelled.TrySetResult());
            Started.TrySetResult();
            await cancelled.Task;
            return new Jobs.Response.CommitSyncRepositoryResponse { Success = false, MergeAbortFailed = true, ErrorMessage = "The merge could not be undone." };
        }
    }

    private sealed class RemovedFolder : Abstractions.ICommandDispatcher
    {
        public Task<object?> ExecuteAsync(string commandName, object request, CancellationToken cancellationToken = default) =>
            throw new Abstractions.PathUnderRemovalException("C:/ws/repo");
    }

    private sealed class NoNotifications : Abstractions.INotifySyncHandler
    {
        public Task ExecuteAsync(Abstractions.INotifyJob payload, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static System.Text.Json.JsonElement Json(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement;

    private static async Task<WebApplication> StartHubAsync(HubState state)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(state);
        var app = builder.Build();
        app.MapHub<FakeWorkerHub>("/hub/worker");
        await app.StartAsync();
        return app;
    }

    public sealed class HubState
    {
        public TaskCompletionSource<string> Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource VersionReported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<(string RequestId, WorkerCommandResponse Response)> Responses { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class FakeWorkerHub(HubState state) : Microsoft.AspNetCore.SignalR.Hub
    {
        public override Task OnConnectedAsync()
        {
            state.Connected.TrySetResult(Context.ConnectionId);
            return Task.CompletedTask;
        }

        public Task ReportSemVer(string semVer)
        {
            state.VersionReported.TrySetResult();
            return Task.CompletedTask;
        }

        public Task ResponseCommand(string requestId, WorkerCommandResponse response)
        {
            state.Responses.TrySetResult((requestId, response));
            return Task.CompletedTask;
        }
    }

    private sealed class NoQueue : Abstractions.IJobQueue, Abstractions.IReadJobQueue, Abstractions.IDiffJobQueue, Abstractions.IAiJobQueue, Abstractions.ICodeSymbolJobQueue
    {
        public ValueTask EnqueueAsync(JobEnvelope job, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public IAsyncEnumerable<JobEnvelope> ReadAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
