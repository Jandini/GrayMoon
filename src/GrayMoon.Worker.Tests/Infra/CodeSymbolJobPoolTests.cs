using GrayMoon.Worker.Hosted;
using GrayMoon.Worker.Hub;
using GrayMoon.Worker.Jobs;
using GrayMoon.Worker.Queue;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Infra;

public sealed class CodeSymbolJobPoolTests
{
    [Fact]
    public async Task Questions_run_one_at_a_time_in_their_order()
    {
        var queue = new CodeSymbolJobQueue();
        var jobs = new SlowJobs(expected: 3);
        using var service = new CodeSymbolJobBackgroundService(
            queue, queue, new NoCommands(), jobs, new HubConnectionProvider(), new CommandJobCancellationRegistry(), NullLogger<CodeSymbolJobBackgroundService>.Instance);
        for (var i = 1; i <= 3; i++)
            await queue.EnqueueAsync(JobEnvelope.Notify(new NotifySyncJob { RepositoryId = i, WorkspaceId = 1, RepositoryPath = "repo" }));

        await service.StartAsync(CancellationToken.None);
        await jobs.Done.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal([1, 2, 3], jobs.Order);
        Assert.Equal(1, jobs.MaxRunning);
    }

    private sealed class SlowJobs(int expected) : INotifySyncHandler
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;

        public Task Done => _done.Task;
        public List<int> Order { get; } = [];
        public int MaxRunning { get; private set; }

        public async Task ExecuteAsync(INotifyJob job, CancellationToken cancellationToken = default)
        {
            lock (Order)
            {
                Order.Add(job.RepositoryId);
                MaxRunning = Math.Max(MaxRunning, ++_running);
            }

            await Task.Delay(50, cancellationToken);
            lock (Order)
            {
                _running--;
                if (Order.Count == expected && _running == 0)
                    _done.TrySetResult();
            }
        }
    }

    private sealed class NoCommands : ICommandDispatcher
    {
        public Task<object?> ExecuteAsync(string commandName, object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
