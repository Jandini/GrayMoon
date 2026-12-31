using GrayMoon.App.Components.AiOperations;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Data;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// Step F (plan 5): AI work never shows a page overlay or disables a page, a person's refused action names the AI
/// operation and offers an Abort of exactly that one, and the Agents controls show and decide what waits for a
/// person, re-reading only on real changes.
/// </summary>
public sealed class AiOperationsTests : IAsyncLifetime
{
    private const int WorkspaceId = 4;
    private const int OtherWorkspaceId = 5;
    private static readonly WorkspaceFeatureContextId ContextA = new(11);
    private static readonly WorkspaceFeatureContextId ContextB = new(12);
    private static readonly OperationDescriptor Pull = new("workspace.pull", OperationRisk.Local, Structural: false, "Pulling...");
    private static readonly OperationActor Agent = OperationActor.McpGrant(1, "Example agent");

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"graymoon-ai-ops-{Guid.NewGuid():N}.db");
    private readonly ManualClock _clock = new();
    private readonly SlowWorkspaceRead _slowRead = new();
    private McpCiWaits _ciWaits = null!;
    private ServiceProvider _provider = null!;
    private IDbContextFactory<AppDbContext> _factory = null!;
    private OperationJournal _journal = null!;
    private OperationHoldStore _holds = null!;
    private OperationApprovalStore _approvals = null!;
    private MergeAuthorizationStore _authorizations = null!;
    private WorkspaceOperationRunner _runner = null!;
    private OperationCoordinator _coordinator = null!;

    public async ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite($"Data Source={_path}").AddInterceptors(_slowRead));
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.CreateSchemaAsync();

        _ciWaits = new McpCiWaits(_clock);
        _journal = new OperationJournal(_factory, _clock, NullLogger<OperationJournal>.Instance);
        _holds = new OperationHoldStore(_factory, _clock, NullLogger<OperationHoldStore>.Instance);
        _approvals = new OperationApprovalStore(_factory, _holds, _clock);
        _authorizations = new MergeAuthorizationStore(_factory, _holds, _clock);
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

    private AiOperationsControls Controls() =>
        new(_coordinator, _approvals, _authorizations, _holds, _journal, new McpGrantStore(_factory, _clock), _ciWaits, _factory, timeProvider: _clock);

    private static readonly McpCaller Waiter = new(7, "Example agent", McpCapabilities.Read);

    private static OperationRepositoryProgress CiRow(string name, int passed = 0, int failed = 0, int running = 0) =>
        OperationRepositoryProgress.Checks(name, null, "aaa", passed, failed, running);

    /// <summary>Regression (2026-12-25): what ran, waited for CI or was held by a client said "claude", its requests "Claude Code on this computer".</summary>
    [Theory]
    [InlineData("claude", "Claude Code")]
    [InlineData("codex", "Codex")]
    [InlineData("cursor", "Grok Build (Cursor)")]
    public void A_client_has_its_display_name_in_operations_and_CI_waits(string clientId, string name)
    {
        var caller = new McpCaller(7, clientId, McpCapabilities.Read);
        using var call = _ciWaits.Begin(caller, WorkspaceId, ContextA.Value, [CiRow("web", running: 1)]);

        // The id decides who may cancel: it stays the grant's.
        Assert.Equal(
            (name, new OperationActor(OperationOrigin.Mcp, "grant:7", name)),
            (Assert.Single(_ciWaits.List()).ClientLabel, McpOperations.Actor(caller)));
    }

    /// <summary>Regression (2026-12-25): a grant made before the change has "... on this computer" stored, and is not migrated.</summary>
    [Fact]
    public async Task A_grant_has_the_display_name_of_its_client_also_when_an_older_name_is_stored()
    {
        var grants = new McpGrantStore(_factory, _clock);
        var (old, _) = await grants.CreateAsync("cursor", McpCapabilities.Default);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.McpGrants.ExecuteUpdateAsync(s => s.SetProperty(g => g.Name, "Cursor on this computer"));
        using var controls = Controls();

        var view = await controls.LoadAsync();
        Assert.Equal("Grok Build (Cursor)", view.ClientName(old.GrantId));

        Assert.True(await grants.RevokeAsync(old.GrantId));
        view = await controls.LoadAsync();
        Assert.Equal("a client whose access was revoked", view.ClientName(old.GrantId));
    }

    [Fact]
    public async Task A_new_grant_is_stored_with_the_display_name_of_its_client()
    {
        var (created, _) = await new McpGrantStore(_factory, _clock).CreateAsync("claude", McpCapabilities.Default);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(("Claude Code", "Claude Code"), (created.Name, (await db.McpGrants.SingleAsync()).Name));
    }

    /// <summary>
    /// Regression (2026-12-22): an agent waited minutes for CI through gm_ci while GrayMoon showed no activity. The wait
    /// is listed, lights the dot of its own Workspace as running, and is no operation.
    /// </summary>
    [Fact]
    public async Task An_agents_CI_wait_is_listed_and_counts_as_running_in_its_Workspace_only()
    {
        using var controls = Controls();
        var changes = 0;
        controls.Changed += () => changes++;

        var call = _ciWaits.Begin(Waiter, WorkspaceId, ContextA.Value, [CiRow("web", running: 1), CiRow("api", passed: 1)]);

        var view = await controls.LoadAsync();
        var wait = Assert.Single(view.CiWaits);
        Assert.Equal(("Example agent", WorkspaceId, ContextA.Value), (wait.ClientLabel, wait.WorkspaceId, wait.ContextId));
        Assert.Equal((1, 2), (wait.Progress.Wait!.Found, wait.Progress.Wait.Needed));
        Assert.Empty(view.Active);
        Assert.Empty(view.Recent);
        Assert.Equal((0, 1), (view.Attention(WorkspaceId).NeedsPerson, view.Attention(WorkspaceId).Running));
        Assert.Equal(0, view.Attention(OtherWorkspaceId).Running);
        Assert.Equal(1, changes);

        // A poll that found nothing new makes no page read again.
        call.Report([CiRow("web", running: 1)]);
        Assert.Equal(1, changes);
        call.Report([CiRow("web", passed: 1)]);
        Assert.Equal(2, changes);

        call.Dispose();
        Assert.Equal(3, changes);
        Assert.Empty((await controls.LoadAsync()).CiWaits);
    }

    [Fact]
    public void Repeated_and_parallel_CI_waits_of_one_agent_share_an_entry_until_it_stops_asking()
    {
        var started = _clock.GetUtcNow();
        var first = _ciWaits.Begin(Waiter, WorkspaceId, ContextA.Value, [CiRow("web", running: 1)]);
        var parallel = _ciWaits.Begin(Waiter, WorkspaceId, ContextA.Value, [CiRow("api", running: 1)]);
        Assert.Equal(2, Assert.Single(_ciWaits.List()).Progress.Repositories!.Count);
        using (_ciWaits.Begin(Waiter, WorkspaceId, ContextB.Value, [CiRow("web", running: 1)]))
        using (_ciWaits.Begin(Waiter with { GrantId = 8 }, WorkspaceId, ContextA.Value, [CiRow("web", running: 1)]))
            Assert.Equal(3, _ciWaits.List().Count);

        parallel.Dispose();
        Assert.Single(_ciWaits.List());
        first.ExpectNextCall();
        first.Dispose();
        first.Dispose();

        // The next call comes within the grace and carries the entry on; the old timer no longer ends it.
        _clock.Advance(McpCiWaits.NextCallGrace - TimeSpan.FromSeconds(1));
        var next = _ciWaits.Begin(Waiter, WorkspaceId, ContextA.Value, [CiRow("web", running: 1)]);
        _clock.Advance(McpCiWaits.NextCallGrace * 2);
        Assert.Equal(started, Assert.Single(_ciWaits.List()).StartedAt);

        next.ExpectNextCall();
        next.Dispose();
        Assert.Single(_ciWaits.List());
        _clock.Advance(McpCiWaits.NextCallGrace);
        Assert.Empty(_ciWaits.List());
    }

    private static TaskCompletionSource Latch() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Starts AI work in context A that runs until <paramref name="release"/>; the overlay key matches the Changes page of A.</summary>
    private async Task<WorkspaceOperation> StartAgentWorkAsync(TaskCompletionSource release, string? overlayKey = null)
    {
        var entered = Latch();
        var admitted = _coordinator.TryAdmit(
            new OperationRequest(Pull, OperationScope.Context(WorkspaceId, ContextA), Agent, OverlayKey: overlayKey),
            async (_, ct) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct).ContinueWith(_ => { }, TaskScheduler.Default);
                return OperationOutcomeReport.Succeeded();
            },
            out var operation,
            out _);
        Assert.True(admitted);
        await entered.Task;
        return operation!;
    }

    private static string ChangesKey(WorkspaceFeatureContextId context) =>
        WorkspaceJobKeys.ContextPageKey(new Uri($"http://127.0.0.1/workspaces/{WorkspaceId}/changes?context={context.Value}"));

    [Fact]
    public async Task AI_work_shows_no_page_overlay_and_does_not_make_the_page_busy()
    {
        var release = Latch();
        var key = ChangesKey(ContextA);
        var operation = await StartAgentWorkAsync(release, overlayKey: key);
        using var tab = new BackgroundJobService(_coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance, new MessageCornerService());

        Assert.Null(tab.GetJob(key));
        Assert.False(tab.IsRunning(key));
        Assert.False(tab.IsBusyFor(key, OperationScope.Context(WorkspaceId, ContextA)));
        Assert.False(tab.IsBusyFor(WorkspaceJobKeys.RepositoriesOverlayKey(WorkspaceId), OperationScope.Structural(WorkspaceId)));

        release.SetResult();
        await operation.WhenCompleted;
    }

    [Fact]
    public async Task A_person_refused_by_AI_work_gets_a_card_naming_it_and_Abort_stops_exactly_that_operation_and_holds_AI_work()
    {
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        var corner = new MessageCornerService();
        var toasts = new ToastService();
        using var tab = new BackgroundJobService(_coordinator, toasts, NullLogger<BackgroundJobService>.Instance, corner);
        var ran = false;

        var handle = tab.StartWorkspaceJob(ChangesKey(ContextA), "Committing...", OperationDescriptors.ChangesCommit,
            OperationScope.Context(WorkspaceId, ContextA), (_, _) => { ran = true; return Task.CompletedTask; });

        Assert.False(handle.WasStarted);
        Assert.False(ran);
        Assert.Null(tab.GetJob(ChangesKey(ContextA)));
        Assert.Empty(toasts.Toasts);
        var card = Assert.Single(corner.Results);
        Assert.Equal(BackgroundJobService.AiConflictKey, card.Key);
        Assert.Contains("Example agent", card.Text);
        Assert.Contains("is running Pulling.", card.Text);
        Assert.DoesNotContain("\"", card.Text);
        Assert.Null(_holds.FindHolding(OperationScope.Context(WorkspaceId, ContextA)));

        await card.Actions!.Single(a => a.Label == "Abort AI operation").OnClick!();

        await operation.WhenCompleted;
        Assert.Equal(OperationOrigin.Ui, _coordinator.Get(operation.Id)!.CancelRequest!.Actor.Origin);
        Assert.Equal(OperationHoldReason.UserAbort, _holds.FindHolding(OperationScope.Context(WorkspaceId, ContextA))?.Reason);
        Assert.False(ran);
    }

    [Fact]
    public async Task A_person_in_another_context_is_not_stopped_by_AI_work()
    {
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        var corner = new MessageCornerService();
        using var tab = new BackgroundJobService(_coordinator, new ToastService(), NullLogger<BackgroundJobService>.Instance, corner);
        var done = Latch();

        var handle = tab.StartWorkspaceJob(ChangesKey(ContextB), "Committing...", OperationDescriptors.ChangesCommit,
            OperationScope.Context(WorkspaceId, ContextB), (_, _) => { done.SetResult(); return Task.CompletedTask; });

        Assert.True(handle.WasStarted);
        await done.Task;
        Assert.Empty(corner.Results);
        release.SetResult();
        await operation.WhenCompleted;
    }

    [Fact]
    public async Task The_controls_list_running_AI_work_and_requests_and_count_what_needs_a_person()
    {
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        var approval = await _approvals.RequestAsync(1, "pull-request.merge", OperationScope.Context(WorkspaceId, ContextA), "args", "evidence", "Merge pull request 7");
        var authorization = await _authorizations.RequestAsync(1, WorkspaceId, ContextB, [3], null, TestMergeMethods.Methods([3], GrayMoon.App.Models.MergeMethod.Merge), 10, true, ["3|example-core|head|aaaa"], "Merge");
        using var controls = Controls();

        var view = await controls.LoadAsync();

        Assert.Equal(operation.Id, Assert.Single(view.Active).Id);
        Assert.Equal(approval.ApprovalId, Assert.Single(view.Approvals).ApprovalId);
        Assert.Equal(authorization.AuthorizationId, Assert.Single(view.Authorizations).AuthorizationId);
        AssertAttention(2, 1, ["Workspace 4"], view.Attention(WorkspaceId));

        Assert.True(await controls.ApproveAsync(approval.ApprovalId));
        Assert.True(await controls.DenyMergeAsync(authorization.AuthorizationId));
        Assert.Equal(CancelResult.Requested, await controls.AbortAsync(operation.Id));
        await operation.WhenCompleted;
        view = await controls.LoadAsync();
        Assert.Empty(view.Active);
        Assert.Empty(view.Approvals);
        Assert.Empty(view.Authorizations);
        Assert.Equal(2, view.Holds.Count);
        AssertAttention(2, 0, ["Workspace 4"], view.Attention(WorkspaceId));

        foreach (var hold in view.Holds)
            Assert.True(await controls.ResumeAsync(hold.HoldId));
        AssertAttention(0, 0, [], (await controls.LoadAsync()).Attention(WorkspaceId));
    }

    private static void AssertAttention(int needsPerson, int running, string[] workspaces, AiOperationsAttention actual)
    {
        Assert.Equal(needsPerson, actual.NeedsPerson);
        Assert.Equal(running, actual.Running);
        Assert.Equal(workspaces, actual.NeedsPersonWorkspaces);
    }

    private async Task AddWorkspaceAsync(int workspaceId, string name)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.Workspaces.Add(new GrayMoon.App.Models.Workspace { WorkspaceId = workspaceId, Name = name });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_Workspace_dot_counts_only_its_own_Workspace()
    {
        // Issue 1: the Agents dot counted AI work in every Workspace, so work in Workspace 2 lit the dot in Workspace 1.
        await _approvals.RequestAsync(1, "pull-request.merge", OperationScope.Context(OtherWorkspaceId, ContextB), "args", "evidence", "Merge pull request 7");
        var release = Latch();
        var entered = Latch();
        Assert.True(_coordinator.TryAdmit(
            new OperationRequest(Pull, OperationScope.Context(OtherWorkspaceId, ContextB), Agent),
            async (_, ct) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct).ContinueWith(_ => { }, TaskScheduler.Default);
                return OperationOutcomeReport.Succeeded();
            },
            out var operation,
            out _));
        await entered.Task;
        using var controls = Controls();

        var view = await controls.LoadAsync();

        AssertAttention(0, 0, [], view.Attention(WorkspaceId));
        Assert.Null(AiOperationsNotificationDot.Determine(view.Attention(WorkspaceId), WorkspaceId));
        AssertAttention(1, 1, ["Workspace 5"], view.Attention(OtherWorkspaceId));

        release.SetResult();
        await operation!.WhenCompleted;
    }

    [Fact]
    public async Task An_approval_in_this_Workspace_shows_the_solid_dot()
    {
        await _approvals.RequestAsync(1, "pull-request.merge", OperationScope.Context(WorkspaceId, ContextA), "args", "evidence", "Merge pull request 7");
        using var controls = Controls();

        var attention = (await controls.LoadAsync()).Attention(WorkspaceId);

        AssertAttention(1, 0, ["Workspace 4"], attention);
        var dot = AiOperationsNotificationDot.Determine(attention, WorkspaceId);
        Assert.Equal(AiOperationsNotificationDot.NeedsPersonClass, dot?.CssClass);
        Assert.Equal("1 AI item needs your attention", dot?.Title);
    }

    [Fact]
    public async Task Running_AI_work_shows_the_hollow_dot_and_needs_no_person()
    {
        // Issue 1: running work counted as "needs your attention", the same as an approval.
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        using var controls = Controls();

        var attention = (await controls.LoadAsync()).Attention(WorkspaceId);

        AssertAttention(0, 1, [], attention);
        var dot = AiOperationsNotificationDot.Determine(attention, WorkspaceId);
        Assert.Equal(AiOperationsNotificationDot.RunningClass, dot?.CssClass);
        Assert.Equal("1 AI operation is running", dot?.Title);
        // The main menu shows only what needs a person.
        Assert.Null(AiOperationsNotificationDot.Determine((await controls.LoadAsync()).Attention(null), null));

        release.SetResult();
        await operation.WhenCompleted;
    }

    [Fact]
    public async Task The_main_menu_dot_counts_every_Workspace_and_names_them()
    {
        await AddWorkspaceAsync(WorkspaceId, "Beta");
        await AddWorkspaceAsync(OtherWorkspaceId, "Alpha");
        await _approvals.RequestAsync(1, "pull-request.merge", OperationScope.Context(WorkspaceId, ContextA), "args", "evidence", "Merge pull request 7");
        await _authorizations.RequestAsync(1, OtherWorkspaceId, ContextB, [3], null, TestMergeMethods.Methods([3], GrayMoon.App.Models.MergeMethod.Merge), 10, true, ["3|example-core|head|aaaa"], "Merge");
        using var controls = Controls();

        var attention = (await controls.LoadAsync()).Attention(null);

        AssertAttention(2, 0, ["Alpha", "Beta"], attention);
        var dot = AiOperationsNotificationDot.Determine(attention, null);
        Assert.Equal(AiOperationsNotificationDot.NeedsPersonClass, dot?.CssClass);
        Assert.Equal("2 AI items need your attention in Alpha, Beta", dot?.Title);
    }

    [Fact]
    public void Both_menus_pass_the_right_scope_to_the_Agents_dot()
    {
        var markup = File.ReadAllText(Path.Combine(GrayMoon.App.Tests.Conventions.ConventionSource.AppDirectory, "Components", "Layout", "NavMenu.razor"));
        var dots = System.Text.RegularExpressions.Regex.Matches(markup, "<AiOperationsNotificationDot[^>]*/>").Select(m => m.Value).ToList();

        Assert.Equal(["<AiOperationsNotificationDot WorkspaceId=\"workspaceId.Value\" />", "<AiOperationsNotificationDot />"], dots);
    }

    [Fact]
    public async Task Revoking_a_client_stops_its_running_operations_and_revokes_its_merge_authorizations()
    {
        // Security review H-2: Revoke only refused the token, so an approved merge run and running work went on.
        var grants = new McpGrantStore(_factory, _clock);
        var (mine, _) = await grants.CreateAsync("claude", McpCapabilities.Default);
        var (other, _) = await grants.CreateAsync("codex", McpCapabilities.Default);
        Assert.Equal(1, mine.GrantId);
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        var otherEntered = Latch();
        Assert.True(_coordinator.TryAdmit(
            new OperationRequest(Pull, OperationScope.Context(WorkspaceId, ContextB), OperationActor.McpGrant(other.GrantId, "Other agent")),
            async (_, ct) =>
            {
                otherEntered.SetResult();
                await release.Task.WaitAsync(ct).ContinueWith(_ => { }, TaskScheduler.Default);
                return OperationOutcomeReport.Succeeded();
            },
            out var otherOperation,
            out _));
        await otherEntered.Task;
        var authorization = await _authorizations.RequestAsync(mine.GrantId, WorkspaceId, ContextB, [3], null, TestMergeMethods.Methods([3], GrayMoon.App.Models.MergeMethod.Merge), 10, true, ["3|example-core|head|aaaa"], "Merge");
        var otherAuthorization = await _authorizations.RequestAsync(other.GrantId, WorkspaceId, ContextA, [3], null, TestMergeMethods.Methods([3], GrayMoon.App.Models.MergeMethod.Merge), 10, true, ["3|example-core|head|aaaa"], "Merge");
        Assert.True(await _authorizations.ApproveAsync(authorization.AuthorizationId));
        Assert.True(await _authorizations.ApproveAsync(otherAuthorization.AuthorizationId));
        using var controls = Controls();

        Assert.Equal(1, await controls.RevokeGrantAsync(mine.GrantId));

        await operation.WhenCompleted;
        Assert.Null(await grants.GetActiveAsync(mine.GrantId));
        Assert.Equal(MergeAuthorizationState.Revoked, (await _authorizations.GetAsync(authorization.AuthorizationId))!.State);
        Assert.Equal(MergeAuthorizationState.Approved, (await _authorizations.GetAsync(otherAuthorization.AuthorizationId))!.State);
        Assert.Null(otherOperation!.ToSnapshot().CancelRequest);
        Assert.NotNull(await grants.GetActiveAsync(other.GrantId));
        release.SetResult();
        await otherOperation.WhenCompleted;
    }

    /// <summary>
    /// Changed makes every reader load from the database, so progress never raises it. Progress has its own event, which
    /// comes at most once per interval, and the snapshots are read again from memory.
    /// </summary>
    [Fact]
    public async Task The_controls_raise_Changed_on_state_changes_and_only_ProgressChanged_on_progress()
    {
        using var controls = Controls();
        var changes = 0;
        var progress = 0;
        controls.Changed += () => Interlocked.Increment(ref changes);
        controls.ProgressChanged += () => Interlocked.Increment(ref progress);
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        await controls.LoadAsync();
        var afterStart = Volatile.Read(ref changes);

        operation.ReportProgress("Half way");
        operation.ReportProgress("Nearly");
        _clock.Advance(AiOperationsControls.ProgressInterval);
        Assert.Equal(1, Volatile.Read(ref progress));
        Assert.Equal(afterStart, Volatile.Read(ref changes));

        release.SetResult();
        await operation.WhenCompleted;
        Assert.True(Volatile.Read(ref changes) > afterStart);

        var before = Volatile.Read(ref changes);
        await _approvals.RequestAsync(1, "feature.remove", OperationScope.Context(WorkspaceId, ContextA), "a", "e", "Remove");
        Assert.Equal(before + 1, Volatile.Read(ref changes));
    }

    /// <summary>
    /// Regression (2026-12-24): the tile of an authorized merge run said "Waiting for a person to authorize the merge run"
    /// until the run ended, because progress in the same execution state never reached the page.
    /// </summary>
    [Fact]
    public async Task New_progress_reaches_a_loaded_view_without_a_state_change()
    {
        using var controls = Controls();
        var progress = 0;
        controls.ProgressChanged += () => progress++;
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        operation.ReportProgress("Waiting for a person to authorize the merge run");
        var view = await controls.LoadAsync();
        Assert.Equal("Waiting for a person to authorize the merge run", Assert.Single(view.Active).Progress);
        _clock.Advance(AiOperationsControls.ProgressInterval);
        progress = 0;

        operation.ReportProgress("Wave 1: level 1, 2 pull requests");
        _clock.Advance(AiOperationsControls.ProgressInterval);

        Assert.Equal(1, progress);
        var current = controls.WithCurrentProgress(view);
        Assert.Equal("Wave 1: level 1, 2 pull requests", Assert.Single(current.Active).Progress);
        // Nothing new: the same view, so the page renders nothing.
        Assert.Same(current, controls.WithCurrentProgress(current));

        // One that settled stays as it was shown until Changed has the page read again.
        release.SetResult();
        await operation.WhenCompleted;
        Assert.Same(current, controls.WithCurrentProgress(current));
    }

    /// <summary>A load reads the operations first and the database after, so what it returns can already be old.</summary>
    [Fact]
    public async Task Progress_reported_during_a_load_is_not_lost_to_the_older_snapshot_of_that_load()
    {
        using var controls = Controls();
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        operation.ReportProgress("Waiting");
        var (reached, goOn) = _slowRead.HoldNext();
        var load = controls.LoadAsync();
        await reached;
        operation.ReportProgress("Wave 1");
        goOn();

        var view = await load;

        Assert.Equal("Waiting", Assert.Single(view.Active).Progress);
        Assert.Equal("Wave 1", Assert.Single(controls.WithCurrentProgress(view).Active).Progress);
        release.SetResult();
        await operation.WhenCompleted;
    }

    [Fact]
    public async Task A_burst_of_progress_is_announced_once_per_interval_and_never_after_dispose()
    {
        var controls = Controls();
        var progress = 0;
        controls.ProgressChanged += () => progress++;
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);

        // 50 reports, one every 100 ms: 5 seconds.
        for (var i = 0; i < 50; i++)
        {
            operation.ReportProgress($"Step {i}");
            _clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        Assert.InRange(progress, 4, 5);
        _clock.Advance(AiOperationsControls.ProgressInterval);
        var afterBurst = progress;
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(afterBurst, progress);

        operation.ReportProgress("Last");
        controls.Dispose();
        Assert.Null(_clock.NextTimerDelay);
        operation.ReportProgress("After dispose");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(afterBurst, progress);
        release.SetResult();
        await operation.WhenCompleted;
    }

    /// <summary>The Agents page only: the dot and the corner cards show no progress, so they never listen to it.</summary>
    [Fact]
    public void Only_the_Agents_page_listens_to_progress()
    {
        var root = GrayMoon.App.Tests.Conventions.ConventionSource.AppDirectory;
        var listeners = Directory.EnumerateFiles(Path.Combine(root, "Components"), "*.razor*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("ProgressChanged +=", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file));

        Assert.Equal(["AiOperations.razor"], listeners);
        Assert.Contains("Controls.ProgressChanged -= OnProgressChanged;", File.ReadAllText(Path.Combine(root, "Components", "Pages", "AiOperations.razor")));
    }

    [Fact]
    public async Task A_subscriber_that_throws_never_breaks_an_approval_use_an_abort_or_a_settle()
    {
        using var controls = Controls();
        controls.Changed += () => throw new ObjectDisposedException("closed tab");
        var scope = OperationScope.Context(WorkspaceId, ContextA);
        var approval = await _approvals.RequestAsync(1, "pull-request.merge", scope, "args", "evidence", "Merge");
        Assert.True(await controls.ApproveAsync(approval.ApprovalId));

        Assert.Equal(ApprovalUseResult.Granted, await _approvals.TryUseAsync(approval.ApprovalId, 1, "pull-request.merge", scope, "args", "evidence", OperationId.New()));

        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        Assert.Equal(CancelResult.Requested, await controls.AbortAsync(operation.Id));
        Assert.Equal(OperationHoldReason.UserAbort, _holds.FindHolding(scope)?.Reason);
        await operation.WhenCompleted;
        Assert.False(_runner.IsBusy(WorkspaceId));
        Assert.Equal(ExecutionState.Settled, _coordinator.Get(operation.Id)!.State);
    }

    [Fact]
    public async Task An_operation_found_unfinished_after_a_restart_is_reviewed_once_and_never_run_again()
    {
        var release = Latch();
        var operation = await StartAgentWorkAsync(release);
        Assert.Equal(1, await _journal.MarkUnfinishedForRecoveryAsync());
        using var controls = Controls();
        var view = await controls.LoadAsync();
        var receipt = Assert.Single(view.NeedsReview);

        Assert.True(await controls.MarkReviewedAsync(receipt.Id));
        Assert.False(await controls.MarkReviewedAsync(receipt.Id));

        view = await controls.LoadAsync();
        Assert.Empty(view.NeedsReview);
        Assert.Equal(OperationOutcomeStatus.Unknown, view.Recent.Single(r => r.Id == receipt.Id).Outcome);
        release.SetResult();
        await operation.WhenCompleted;
    }

    /// <summary>
    /// A request that lapses changes no row. Only work authorizations had a timer, so the dot kept counting a one-time
    /// approval or a merge request that nobody could decide any more, until something else changed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_one_time_approval_or_merge_request_that_lapses_raises_Changed(bool merge)
    {
        if (merge)
            await RequestMergeAsync(WorkspaceId, ContextA);
        else
            await _approvals.RequestAsync(1, "feature.remove", OperationScope.Context(WorkspaceId, ContextA), "a", "e", "Remove");
        using var controls = Controls();
        var changes = 0;
        controls.Changed += () => changes++;
        Assert.Equal(1, (await controls.LoadAsync()).Attention(null).NeedsPerson);

        _clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        Assert.Equal(0, changes);
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(1, changes);
        Assert.Equal(0, (await controls.LoadAsync()).Attention(null).NeedsPerson);
    }

    /// <summary>The dot, the cards and the page load at the same time: a load that began before a request must not take away its timer.</summary>
    [Fact]
    public async Task A_load_that_began_earlier_and_ends_later_keeps_the_timer_of_the_newer_one()
    {
        using var controls = Controls();
        var changes = 0;
        controls.Changed += () => changes++;
        var (reached, release) = _slowRead.HoldNext();
        var earlier = controls.LoadAsync();
        await reached;
        await _approvals.RequestAsync(1, "feature.remove", OperationScope.Context(WorkspaceId, ContextA), "a", "e", "Remove");
        Assert.Single((await controls.LoadAsync()).Approvals);
        release();
        Assert.Empty((await earlier).Approvals);
        Assert.Equal(1, changes);

        _clock.Advance(OperationApprovalStore.DefaultLifetime);

        Assert.Equal(2, changes);
    }

    /// <summary>The timer runs once: when the read it leads to fails, the lapsed request must still leave the page and the dot.</summary>
    [Fact]
    public async Task A_load_that_fails_after_a_request_lapsed_does_not_lose_the_timer()
    {
        await _approvals.RequestAsync(1, "feature.remove", OperationScope.Context(WorkspaceId, ContextA), "a", "e", "Remove");
        using var controls = Controls();
        var changes = 0;
        controls.Changed += () => changes++;
        await controls.LoadAsync();
        _clock.Advance(OperationApprovalStore.DefaultLifetime);
        Assert.Equal(1, changes);

        _slowRead.FailNext = true;
        await Assert.ThrowsAsync<IOException>(() => controls.LoadAsync());
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(2, changes);
        Assert.Empty((await controls.LoadAsync()).Approvals);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(2, changes);

        // A failed read while no end has passed keeps the timer it has and adds none.
        _slowRead.FailNext = true;
        await Assert.ThrowsAsync<IOException>(() => controls.LoadAsync());
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(2, changes);
    }

    /// <summary>Holds one read of the Workspaces table until the test lets it go on, or fails it.</summary>
    private sealed class SlowWorkspaceRead : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private TaskCompletionSource? _reached;
        private TaskCompletionSource? _release;

        public bool FailNext { get; set; }

        public (Task Reached, Action Release) HoldNext()
        {
            (_release, _reached) = (Latch(), Latch());
            return (_reached.Task, _release.SetResult);
        }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (FailNext && command.CommandText.Contains("FROM \"Workspaces\"", StringComparison.Ordinal))
            {
                FailNext = false;
                throw new IOException("The database could not be read");
            }

            if (command.CommandText.Contains("FROM \"Workspaces\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _reached, null) is { } reached)
            {
                reached.SetResult();
                await _release!.Task;
            }

            return result;
        }
    }

    private Task<MergeAuthorization> RequestMergeAsync(int workspaceId, WorkspaceFeatureContextId context) =>
        _authorizations.RequestAsync(1, workspaceId, context, [3], null, TestMergeMethods.Methods([3], GrayMoon.App.Models.MergeMethod.Merge), 10, true, ["3|example-core|head|aaaa"], "Merge");

    /// <summary>What waits for the person is red like the other dots; only running AI work keeps its own (blue, hollow) look.</summary>
    [Fact]
    public void The_dot_for_something_that_waits_is_the_plain_red_dot()
    {
        Assert.Equal("nav-notification-dot", AiOperationsNotificationDot.Determine(new AiOperationsAttention(1, 1, []), WorkspaceId)?.CssClass);
        Assert.Equal("nav-notification-dot nav-notification-dot--ai-running", AiOperationsNotificationDot.Determine(new AiOperationsAttention(0, 1, []), WorkspaceId)?.CssClass);
        var css = File.ReadAllText(Path.Combine(GrayMoon.App.Tests.Conventions.ConventionSource.AppDirectory, "Components", "Layout", "NavMenu.razor.css"));
        Assert.DoesNotContain("nav-notification-dot--ai {", css);
        Assert.Contains("nav-notification-dot--ai-running {", css);
    }
}
