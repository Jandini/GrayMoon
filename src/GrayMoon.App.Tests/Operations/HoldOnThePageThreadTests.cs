using System.Collections.Concurrent;
using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// A page's circuit runs one piece of code at a time. When a person's stop waits there for its turn to write, a
/// transaction of the same circuit can never go on, and the stop waits for exactly that transaction: every write of
/// the App stands still and the hold is lost when the wait gives up. The clock of the write line stands still here, so
/// a stop that blocks the page's thread never gets out by itself.
/// </summary>
public sealed class HoldOnThePageThreadTests : IAsyncLifetime
{
    private const int WorkspaceId = 4;
    private static readonly OperationScope Scope = OperationScope.Context(WorkspaceId, new WorkspaceFeatureContextId(11));

    /// <summary>Only for a failure: how long a stop may take before the test says that it hangs.</summary>
    private static readonly TimeSpan Hangs = TimeSpan.FromSeconds(10);

    private readonly ManualClock _clock = new();
    private readonly PageThread _page = new();
    private DatabaseFile _file = null!;
    private AsyncServiceScope _tab;

    private AiOperationsControls Controls => _tab.ServiceProvider.GetRequiredService<AiOperationsControls>();
    private OperationHoldStore Holds => _file.Services.GetRequiredService<OperationHoldStore>();

    public async ValueTask InitializeAsync()
    {
        _file = await DatabaseFile.CreateAsync(configure: services => services
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton<McpGrantStore>()
            .AddSingleton<McpCiWaits>()
            .AddScoped<AiOperationsControls>());
        await Holds.LoadAsync();
        _tab = _file.Services.CreateAsyncScope();
    }

    public async ValueTask DisposeAsync()
    {
        // After a failure: lets a stop that blocks the page's thread give up, so the thread can end.
        _clock.Advance(DatabaseWriteGate.WaitLimit);
        _page.Dispose();
        await _tab.DisposeAsync();
        await _file.DisposeAsync();
    }

    [Fact]
    public async Task An_abort_lets_a_transaction_of_the_same_page_finish()
    {
        var operation = await StartAgentWorkAsync();
        var transaction = new OpenTransaction(_file, _page);
        await transaction.Holding;

        var abort = _page.RunAsync(async () => Assert.Equal(CancelResult.Requested, await Controls.AbortAsync(operation.Id)));
        await Wait.UntilAsync(() => _file.Gate.WaitingCount == 1 || abort.IsCompleted);
        transaction.Finish();

        await transaction.Done.WaitAsync(Hangs);
        await abort.WaitAsync(Hangs);
        Assert.Equal(OperationHoldReason.UserAbort, Holds.FindHolding(Scope)?.Reason);
        await operation.WhenCompleted.WaitAsync(Hangs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_denied_request_lets_a_transaction_of_the_same_page_finish(bool merge)
    {
        var id = merge
            ? (await _file.Services.GetRequiredService<MergeAuthorizationStore>().RequestAsync(
                1, WorkspaceId, Scope.ContextId!.Value, [3], null, TestMergeMethods.Methods([3], GrayMoon.App.Models.MergeMethod.Merge), 10, true, ["plan"], "Merge")).AuthorizationId
            : (await _file.Services.GetRequiredService<OperationApprovalStore>().RequestAsync(1, "pull-request.merge", Scope, "args", "evidence", "Merge")).ApprovalId;

        // The denial is stored between two transactions of the page, so its hold has to wait for the second one.
        var first = new OpenTransaction(_file, _page);
        await first.Holding;
        var deny = _page.RunAsync(async () => Assert.True(await (merge ? Controls.DenyMergeAsync(id) : Controls.DenyAsync(id))));
        await Wait.UntilAsync(() => _file.Gate.WaitingCount == 1 || deny.IsCompleted);
        var second = new OpenTransaction(_file, _page);
        await Wait.UntilAsync(() => _file.Gate.WaitingCount == 2);
        first.Finish();
        await second.Holding.WaitAsync(Hangs);
        await Wait.UntilAsync(() => _file.Gate.WaitingCount == 1 || deny.IsCompleted);
        second.Finish();

        await second.Done.WaitAsync(Hangs);
        await deny.WaitAsync(Hangs);
        Assert.Equal(OperationHoldReason.ApprovalDenied, Holds.FindHolding(Scope)?.Reason);
    }

    /// <summary>The page that is stopped from going on can also be another one than the one that placed the hold.</summary>
    [Fact]
    public async Task A_page_lists_and_releases_holds_while_another_hold_waits_to_be_stored()
    {
        var other = Holds.Place(OperationScope.Structural(WorkspaceId + 1), OperationHoldReason.UserAbort, null, "GrayMoon");
        var transaction = new OpenTransaction(_file, _page);
        await transaction.Holding;
        var place = Task.Factory.StartNew(
            () => Holds.Place(Scope, OperationHoldReason.UserAbort, null, "GrayMoon"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await Wait.UntilAsync(() => _file.Gate.WaitingCount == 1);

        var page = _page.RunAsync(async () =>
        {
            // The hold that waits is not in force yet, so it is not shown.
            Assert.Equal(other.HoldId, Assert.Single(Holds.ListActive()).HoldId);
            await Task.Yield();
        });
        transaction.Finish();

        await transaction.Done.WaitAsync(Hangs);
        await page.WaitAsync(Hangs);
        await place.WaitAsync(Hangs);
        await _page.RunAsync(async () => Assert.True(await Holds.ReleaseAsync(other.HoldId))).WaitAsync(Hangs);
        Assert.Equal(Scope.ContextId, Assert.Single(Holds.ListActive()).ContextId);
    }

    private async Task<WorkspaceOperation> StartAgentWorkAsync()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = _file.Services.GetRequiredService<OperationCoordinator>().TryAdmit(
            new OperationRequest(
                new OperationDescriptor("changes.commit", OperationRisk.Local, Structural: false, "Committing..."), Scope, OperationActor.McpGrant(1, "Example agent")),
            async (_, cancellationToken) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return null;
            },
            out var operation,
            out _);
        Assert.True(admitted);
        await started.Task;
        return operation!;
    }

    /// <summary>A transaction a component runs from an event handler, held open until <see cref="Finish"/>.</summary>
    private sealed class OpenTransaction
    {
        private readonly TaskCompletionSource _holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public OpenTransaction(DatabaseFile file, PageThread page) => Done = page.RunAsync(async () =>
        {
            await using var db = file.Open();
            await using var transaction = await db.Database.BeginTransactionAsync();
            _holding.SetResult();
            await _finish.Task;
            await transaction.CommitAsync();
        });

        public Task Holding => _holding.Task;
        public Task Done { get; }
        public void Finish() => _finish.SetResult();
    }

    /// <summary>Runs what is posted to it one after another on one thread, as the dispatcher of a circuit does.</summary>
    private sealed class PageThread : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _work = [];
        private readonly Thread _thread;
        private bool _ended;

        public PageThread()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                while (!_ended)
                {
                    var (callback, state) = _work.Take();
                    callback(state);
                }
            })
            { IsBackground = true, Name = "page" };
            _thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state) => _work.Add((d, state));

        public Task RunAsync(Func<Task> work)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try
                {
                    await work();
                    done.SetResult();
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            }, null);
            return done.Task;
        }

        public void Dispose()
        {
            // Not CompleteAdding: after a failure late continuations still arrive here, and nobody runs them.
            Post(_ => _ended = true, null);
            _thread.Join(TimeSpan.FromSeconds(10));
        }
    }
}
