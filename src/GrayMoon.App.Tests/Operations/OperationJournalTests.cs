using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// Coordinator contract step C: the journal of AI operations, the person's holds, one-time approvals, recovery after a
/// restart and the classification of a Worker reply that never came. Work is gated with TaskCompletionSource and time
/// is a ManualClock.
/// </summary>
public sealed class OperationJournalTests : IAsyncLifetime
{
    private const int WorkspaceId = 4;
    private static readonly WorkspaceFeatureContextId ContextA = new(11);
    private static readonly WorkspaceFeatureContextId ContextB = new(12);
    private static readonly OperationDescriptor Commit = new("changes.commit", OperationRisk.Local, Structural: false, "Committing...");
    private static readonly OperationDescriptor Sync = new("workspace.sync", OperationRisk.Local, Structural: true, "Syncing...");
    private static readonly OperationActor GrantOne = OperationActor.McpGrant(1, "Example agent");
    private static readonly OperationActor GrantTwo = OperationActor.McpGrant(2, "Other agent");

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"graymoon-journal-{Guid.NewGuid():N}.db");
    private readonly ManualClock _clock = new();
    private ServiceProvider _provider = null!;
    private IDbContextFactory<AppDbContext> _factory = null!;
    private OperationJournal _journal = null!;
    private OperationHoldStore _holds = null!;
    private OperationApprovalStore _approvals = null!;
    private WorkspaceOperationRunner _runner = null!;
    private OperationCoordinator _coordinator = null!;

    public async ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite($"Data Source={_path}"));
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.CreateSchemaAsync();

        _journal = new OperationJournal(_factory, _clock, NullLogger<OperationJournal>.Instance);
        _holds = new OperationHoldStore(_factory, _clock, NullLogger<OperationHoldStore>.Instance);
        _approvals = new OperationApprovalStore(_factory, _holds, _clock);
        _runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance, _clock);
        _coordinator = new OperationCoordinator(_runner, _clock, NullLogger<OperationCoordinator>.Instance, _journal, _holds);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(file))
                File.Delete(file);
        }
    }

    private static TaskCompletionSource Latch() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static OperationRequest Request(OperationDescriptor descriptor, OperationScope scope, OperationActor actor) => new(descriptor, scope, actor);

    private Task<OperationSnapshot?> SettledAsync(OperationId id) => _coordinator.WaitAsync(id, long.MaxValue, TimeSpan.FromHours(1), CancellationToken.None);

    private async Task<int> CountAsync<T>(Func<AppDbContext, IQueryable<T>> table)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await table(db).CountAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_results_are_read_back_as_they_were_reported(bool withDetail)
    {
        OperationTargetResult[] targets =
        [
            new("example-api", OperationOutcomeStatus.Succeeded) { Detail = withDetail ? new OperationTargetDetail(7) { Folder = "C:/features/example/api", LocalOnlyCommits = 2 } : null },
            new("example-web", OperationOutcomeStatus.Failed, "No worktree."),
        ];
        var detail = withDetail ? new OperationReportDetail("retry_same_call", new OperationFeature("C:/features/example", true)) : null;
        var admitted = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne),
            (_, _) => Task.FromResult(new OperationOutcomeReport(OperationOutcomeStatus.Partial, "One of two.", targets) { Detail = detail }));
        var settled = await SettledAsync(admitted.Id!.Value);

        var view = (await _journal.GetAsync(admitted.Id!.Value, CancellationToken.None))!;
        await using var db = await _factory.CreateDbContextAsync();
        var stored = (await db.OperationReceipts.SingleAsync()).TargetsJson!;

        Assert.Equal(detail, settled!.Detail);
        Assert.Equal(detail, view.Detail);
        Assert.Equal(targets, view.Targets);
        // A list is also what the rows of an earlier GrayMoon hold.
        Assert.StartsWith(withDetail ? "{" : "[", stored);
    }

    /// <summary>Every text of the detail, so a new one is bounded too.</summary>
    [Fact]
    public async Task The_texts_of_a_target_detail_are_bounded_like_its_message()
    {
        var texts = typeof(OperationTargetDetail).GetProperties().Where(p => p.PropertyType == typeof(string)).ToList();
        var detail = new OperationTargetDetail(7);
        foreach (var text in texts)
            text.SetValue(detail, new string('x', 5000));
        var admitted = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne),
            (_, _) => Task.FromResult(new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, null, [new("example-api", OperationOutcomeStatus.Succeeded, new string('m', 5000)) { Detail = detail }])));
        await SettledAsync(admitted.Id!.Value);

        var stored = Assert.Single((await _journal.GetAsync(admitted.Id!.Value, CancellationToken.None))!.Targets);

        Assert.NotEmpty(texts);
        Assert.Equal(OperationJournal.TargetMessageLimit, stored.Message!.Length);
        Assert.All(texts, t => Assert.Equal((t.Name, OperationJournal.TargetMessageLimit), (t.Name, ((string)t.GetValue(stored.Detail)!).Length)));
    }

    [Fact]
    public async Task An_AI_operation_is_journaled_before_its_work_runs_and_settled_before_its_lock_is_released()
    {
        var rowsSeenByWork = -1;
        var release = Latch();
        var admitted = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne),
            async (op, _) =>
            {
                rowsSeenByWork = await CountAsync(db => db.OperationReceipts.Where(r => r.OperationId == op.Id.Value && r.ExecutionState == (int)ExecutionState.Running));
                op.ReportTarget(new OperationTargetResult("example-api", OperationOutcomeStatus.Succeeded));
                await release.Task;
                return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, "Committed in 1 repository.");
            });
        // Completed by the first "not busy" the runner raises: the lock is gone, and by then the settled row must exist.
        // The lock is released after the operation settles, so the test waits for this signal and not only for the
        // settle (the event can run on another thread after SettledAsync has returned).
        var settledAtRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.Changed += () =>
        {
            if (!_runner.IsContextBusy(ContextA) && !settledAtRelease.Task.IsCompleted)
                settledAtRelease.TrySetResult(CountAsync(db => db.OperationReceipts.Where(r => r.ExecutionState == (int)ExecutionState.Settled)).GetAwaiter().GetResult() == 1);
        };

        release.SetResult();
        await SettledAsync(admitted.Id!.Value);

        Assert.Equal(1, rowsSeenByWork);
        Assert.True(await settledAtRelease.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        var receipt = await _journal.GetAsync(admitted.Id!.Value);
        Assert.NotNull(receipt);
        Assert.Equal(ExecutionState.Settled, receipt.State);
        Assert.Equal(OperationOutcomeStatus.Succeeded, receipt.Outcome);
        Assert.Equal(1, receipt.GrantId);
        Assert.Equal("Committed in 1 repository.", receipt.Summary);
        Assert.Equal("example-api", Assert.Single(receipt.Targets).Target);
        Assert.Equal(ContextA, receipt.Scope.ContextId);
    }

    [Fact]
    public async Task An_AI_operation_whose_journal_row_cannot_be_written_runs_nothing()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("DROP TABLE OperationReceipts;");
        var ran = false;

        var admitted = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne),
            (_, _) =>
            {
                ran = true;
                return Task.FromResult(OperationOutcomeReport.Succeeded());
            });
        var settled = await SettledAsync(admitted.Id!.Value);

        Assert.False(ran);
        Assert.Equal(OperationOutcomeStatus.Failed, settled!.Outcome);
        Assert.Equal(OperationCoordinator.JournalFailedText, settled.OutcomeMessage);
        Assert.False(_runner.IsContextBusy(ContextA));
    }

    [Fact]
    public async Task A_person_s_operation_is_not_journaled()
    {
        var admitted = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), OperationActor.Human),
            (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded()));
        await SettledAsync(admitted.Id!.Value);

        Assert.Equal(0, await CountAsync(db => db.OperationReceipts));
    }

    [Fact]
    public async Task A_person_s_cancel_of_AI_work_holds_that_context_for_every_grant_before_it_returns_and_only_a_person_releases_it()
    {
        var stopped = Latch();
        var entered = Latch();
        var id = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne),
            async (_, ct) =>
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    await stopped.Task;
                }

                return OperationOutcomeReport.Succeeded();
            }).Id!.Value;
        await entered.Task;

        Assert.Equal(CancelResult.Requested, _coordinator.RequestCancel(id, OperationActor.Human, "Not now"));

        // Durable before the cancel returned, while the work is still stopping.
        Assert.Equal(1, await CountAsync(db => db.OperationHolds.Where(h => h.ContextId == ContextA.Value && h.ReleasedAt == null)));
        Assert.Equal(ExecutionState.Cancelling, _coordinator.Get(id)!.State);
        stopped.SetResult();
        var settled = await SettledAsync(id);
        Assert.Equal(OperationOutcomeStatus.Cancelled, settled!.Outcome);
        var receipt = await _journal.GetAsync(id);
        Assert.Equal(OperationOrigin.Ui, receipt!.CancelOrigin);
        Assert.Equal("Not now", receipt.CancelReason);

        var sameGrant = _coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne), (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded()));
        var otherGrant = _coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantTwo), (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded()));
        var otherContext = _coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextB), GrantTwo), (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded()));
        Assert.Equal(AdmissionRefusal.Held, sameGrant.Refusal);
        Assert.Equal(AdmissionRefusal.Held, otherGrant.Refusal);
        Assert.Null(otherGrant.Holder);
        Assert.True(otherContext.Admitted);
        await SettledAsync(otherContext.Id!.Value);

        // A person is never held.
        var human = _coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA), OperationActor.Human), (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded()));
        Assert.True(human.Admitted);
        await SettledAsync(human.Id!.Value);

        // A structural AI start in the Workspace is held as well, since it would touch the held context.
        Assert.Equal(AdmissionRefusal.Held, _coordinator.TryAdmit(Request(Sync, OperationScope.Structural(WorkspaceId), GrantTwo), (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded())).Refusal);

        var hold = Assert.Single(_holds.ListActive(WorkspaceId));
        Assert.Equal(OperationHoldReason.UserAbort, hold.Reason);
        Assert.Equal(id, hold.OperationId);
        Assert.True(await _holds.ReleaseAsync(hold.HoldId));
        var resumed = _coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne), (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded()));
        Assert.True(resumed.Admitted);
        await SettledAsync(resumed.Id!.Value);
    }

    [Fact]
    public async Task A_hold_survives_a_restart()
    {
        _holds.Place(OperationScope.Context(WorkspaceId, ContextA), OperationHoldReason.UserAbort, OperationId.New(), "GrayMoon");

        var afterRestart = new OperationHoldStore(_factory, _clock, NullLogger<OperationHoldStore>.Instance);
        await afterRestart.LoadAsync();

        Assert.NotNull(afterRestart.FindHolding(OperationScope.Context(WorkspaceId, ContextA)));
        Assert.Null(afterRestart.FindHolding(OperationScope.Context(WorkspaceId, ContextB)));
        Assert.NotNull(afterRestart.FindHolding(OperationScope.Structural(WorkspaceId)));
        Assert.Null(afterRestart.FindHolding(OperationScope.Context(WorkspaceId + 1, ContextA)));
    }

    [Fact]
    public async Task A_person_s_cancel_of_structural_AI_work_holds_every_context_of_the_Workspace()
    {
        var entered = Latch();
        var id = _coordinator.TryAdmit(
            Request(Sync, OperationScope.Structural(WorkspaceId), GrantOne),
            async (_, ct) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return OperationOutcomeReport.Succeeded();
            }).Id!.Value;
        await entered.Task;

        _coordinator.RequestCancel(id, OperationActor.Human, null);
        await SettledAsync(id);

        Assert.Equal(AdmissionRefusal.Held, _coordinator.TryAdmit(Request(Commit, OperationScope.Context(WorkspaceId, ContextB), GrantTwo), (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded())).Refusal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancel_by_the_agent_itself_or_by_System_places_no_hold(bool byAgent)
    {
        var entered = Latch();
        var id = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne),
            async (_, ct) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return OperationOutcomeReport.Succeeded();
            }).Id!.Value;
        await entered.Task;

        Assert.Equal(CancelResult.Requested, _coordinator.RequestCancel(id, byAgent ? GrantOne : OperationActor.SystemActor("shutdown"), null));
        await SettledAsync(id);

        Assert.Empty(_holds.ListActive());
        Assert.Equal(0, await CountAsync(db => db.OperationHolds));
    }

    [Fact]
    public async Task Rows_left_running_by_a_stop_become_RecoveryRequired_and_are_never_pruned_while_old_settled_rows_are()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.OperationReceipts.Add(new Models.Operations.OperationReceipt
            {
                OperationId = "running-at-stop", Intent = "changes.commit", WorkspaceId = WorkspaceId, ContextId = ContextA.Value,
                Origin = (int)OperationOrigin.Mcp, McpGrantId = 1, ActorLabel = "Example agent",
                ExecutionState = (int)ExecutionState.Cancelling, AcceptedAt = _clock.GetUtcNow().UtcDateTime,
            });
            db.OperationReceipts.Add(new Models.Operations.OperationReceipt
            {
                OperationId = "settled-long-ago", Intent = "changes.commit", WorkspaceId = WorkspaceId,
                Origin = (int)OperationOrigin.Mcp, McpGrantId = 1, ActorLabel = "Example agent",
                ExecutionState = (int)ExecutionState.Settled, Outcome = (int)OperationOutcomeStatus.Succeeded,
                AcceptedAt = _clock.GetUtcNow().UtcDateTime, SettledAt = _clock.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await _journal.MarkUnfinishedForRecoveryAsync());
        var recovered = await _journal.GetAsync(new OperationId("running-at-stop"));
        Assert.Equal(ExecutionState.RecoveryRequired, recovered!.State);
        Assert.Equal(OperationOutcomeStatus.Unknown, recovered.Outcome);
        Assert.Equal(OperationJournal.RecoveryText, recovered.Summary);

        _clock.Advance(TimeSpan.FromDays(OperationJournal.RetentionDays + 1));
        Assert.Equal(1, await _journal.PruneAsync());
        Assert.Null(await _journal.GetAsync(new OperationId("settled-long-ago")));
        Assert.NotNull(await _journal.GetAsync(new OperationId("running-at-stop")));

        var (unresolved, next) = await _journal.ListAsync(WorkspaceId, grantId: 1, unresolvedOnly: true, limit: 10, beforeReceiptId: null);
        Assert.Equal("running-at-stop", Assert.Single(unresolved).Id.Value);
        Assert.Null(next);
    }

    [Fact]
    public async Task A_failure_after_a_Worker_command_was_sent_and_its_reply_lost_is_Unknown_and_needs_recovery()
    {
        var hub = new DroppingHub(HubBehaviour.DropConnection);
        var bridge = CreateBridge(hub);

        var id = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne),
            async (_, ct) =>
            {
                var response = await bridge.SendCommandAsync("CommitGitChanges", new { }, ct);
                return response.Success ? OperationOutcomeReport.Succeeded() : OperationOutcomeReport.Failed(response.Error ?? "failed");
            }).Id!.Value;
        var settled = await SettledAsync(id);

        Assert.Equal(OperationOutcomeStatus.Unknown, settled!.Outcome);
        Assert.Equal(ExecutionState.RecoveryRequired, settled.State);
        Assert.False(_runner.IsContextBusy(ContextA));
        Assert.Equal(ExecutionState.RecoveryRequired, (await _journal.GetAsync(id))!.State);
        Assert.Equal(BackgroundJobState.Faulted, _runner.Find(id)?.State ?? BackgroundJobState.Faulted);
    }

    [Theory]
    [InlineData(HubBehaviour.ThrowOnSend)]
    [InlineData(HubBehaviour.AnswerFailure)]
    public async Task A_failure_where_the_command_was_never_sent_or_was_answered_stays_Failed(HubBehaviour behaviour)
    {
        var bridge = CreateBridge(new DroppingHub(behaviour));

        var id = _coordinator.TryAdmit(
            Request(Commit, OperationScope.Context(WorkspaceId, ContextA), GrantOne),
            async (_, ct) =>
            {
                var response = await bridge.SendCommandAsync("CommitGitChanges", new { }, ct);
                return response.Success ? OperationOutcomeReport.Succeeded() : OperationOutcomeReport.Failed(response.Error ?? "failed");
            }).Id!.Value;
        var settled = await SettledAsync(id);

        Assert.Equal(OperationOutcomeStatus.Failed, settled!.Outcome);
        Assert.Equal(ExecutionState.Settled, settled.State);
    }

    private static readonly OperationId FirstUse = new("op-first");

    [Fact]
    public async Task An_approval_works_once_only_for_its_exact_operation_and_evidence_and_only_until_it_expires()
    {
        var scope = OperationScope.Context(WorkspaceId, ContextA);
        var approval = await _approvals.RequestAsync(1, "changes.discard", scope, "args-1", "evidence-1", "Undo 3 files in example-api");
        Assert.Equal(ApprovalUseResult.Pending, await _approvals.TryUseAsync(approval.ApprovalId, 1, "changes.discard", scope, "args-1", "evidence-1", FirstUse));
        Assert.Single(await _approvals.ListPendingAsync());

        Assert.True(await _approvals.ApproveAsync(approval.ApprovalId));
        Assert.False(await _approvals.ApproveAsync(approval.ApprovalId));
        Assert.Equal(ApprovalUseResult.NotFound, await _approvals.TryUseAsync(approval.ApprovalId, 2, "changes.discard", scope, "args-1", "evidence-1", FirstUse));
        Assert.Equal(ApprovalUseResult.NotFound, await _approvals.TryUseAsync(approval.ApprovalId, 1, "changes.discard", scope, "args-2", "evidence-1", FirstUse));
        Assert.Equal(ApprovalUseResult.NotFound, await _approvals.TryUseAsync(approval.ApprovalId, 1, "changes.commit", scope, "args-1", "evidence-1", FirstUse));
        Assert.Equal(ApprovalUseResult.NotFound, await _approvals.TryUseAsync(approval.ApprovalId, 1, "changes.discard", OperationScope.Context(WorkspaceId, ContextB), "args-1", "evidence-1", FirstUse));
        Assert.Equal(ApprovalUseResult.Stale, await _approvals.TryUseAsync(approval.ApprovalId, 1, "changes.discard", scope, "args-1", "evidence-2", FirstUse));

        Assert.Null((await _approvals.GetAsync(approval.ApprovalId))!.ConsumedByOperationId);
        Assert.Equal(ApprovalUseResult.Granted, await _approvals.TryUseAsync(approval.ApprovalId, 1, "changes.discard", scope, "args-1", "evidence-1", FirstUse));
        Assert.Equal(ApprovalUseResult.Consumed, await _approvals.TryUseAsync(approval.ApprovalId, 1, "changes.discard", scope, "args-1", "evidence-1", new OperationId("op-second")));
        Assert.Equal(FirstUse, (await _approvals.GetAsync(approval.ApprovalId))!.ConsumedByOperationId);

        var late = await _approvals.RequestAsync(1, "changes.discard", scope, "args-1", "evidence-1", "Undo again");
        Assert.True(await _approvals.ApproveAsync(late.ApprovalId));
        _clock.Advance(OperationApprovalStore.DefaultLifetime);
        Assert.Equal(ApprovalUseResult.Expired, await _approvals.TryUseAsync(late.ApprovalId, 1, "changes.discard", scope, "args-1", "evidence-1", FirstUse));
        Assert.Empty(_holds.ListActive());
    }

    [Fact]
    public async Task A_denied_approval_holds_AI_work_in_its_scope()
    {
        var scope = OperationScope.Context(WorkspaceId, ContextA);
        var approval = await _approvals.RequestAsync(1, "changes.discard", scope, "args-1", "evidence-1", "Undo 3 files");

        Assert.True(await _approvals.DenyAsync(approval.ApprovalId, "GrayMoon"));

        Assert.Equal(ApprovalUseResult.Denied, await _approvals.TryUseAsync(approval.ApprovalId, 1, "changes.discard", scope, "args-1", "evidence-1", FirstUse));
        Assert.Equal(OperationHoldReason.ApprovalDenied, Assert.Single(_holds.ListActive(WorkspaceId)).Reason);
        Assert.Equal(AdmissionRefusal.Held, _coordinator.TryAdmit(Request(Commit, scope, GrantTwo), (_, _) => Task.FromResult(OperationOutcomeReport.Succeeded())).Refusal);
    }

    [Fact]
    public async Task Migration_29_adds_the_three_tables_to_a_version_28_database_and_is_idempotent()
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE OperationReceipts; DROP TABLE OperationHolds; DROP TABLE OperationApprovals; PRAGMA user_version = 28;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, _clock, _ => Task.FromResult(true));
        await Migrations.MigrateOperationJournalAsync(db);

        Assert.Equal(Migrations.StrictSteps.Max(s => s.Version), await ScalarAsync(db, "PRAGMA user_version;"));
        foreach (var table in new[] { "OperationReceipts", "OperationHolds", "OperationApprovals" })
            Assert.Equal(1, await ScalarAsync(db, $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}'"));
    }

    private static async Task<int> ScalarAsync(AppDbContext db, string sql)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static WorkerBridge CreateBridge(DroppingHub hub)
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        tracker.OnWorkerConnected("worker-1");
        tracker.ReportWorkerSemVer("worker-1", "2.0.0");
        return new WorkerBridge(
            hub,
            tracker,
            new WorkerCommandCancelSender(hub, tracker, NullLogger<WorkerCommandCancelSender>.Instance),
            Options.Create(new WorkerBridgeOptions()),
            NullLogger<WorkerBridge>.Instance);
    }

    public enum HubBehaviour
    {
        DropConnection,
        ThrowOnSend,
        AnswerFailure,
    }

    /// <summary>A Worker hub that loses the connection after the send, fails the send itself, or answers with a failure.</summary>
    private sealed class DroppingHub(HubBehaviour behaviour) : IHubContext<WorkerHub>
    {
        public IHubClients Clients { get; } = new DroppingClients(behaviour);
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class DroppingClients(HubBehaviour behaviour) : IHubClients, IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (method != WorkerHubMethods.RequestCommand)
                return Task.CompletedTask;

            var requestId = (string)args[0]!;
            switch (behaviour)
            {
                case HubBehaviour.ThrowOnSend:
                    throw new IOException("The connection was closed before the message was written.");
                case HubBehaviour.AnswerFailure:
                    WorkerResponseDelivery.Complete(requestId, new WorkerCommandResponse(false, null, "git failed"));
                    break;
                default:
                    _ = Task.Run(() => WorkerResponseDelivery.FailForConnection("worker-1", "The Worker disconnected."));
                    break;
            }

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
