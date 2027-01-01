using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Versions;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// Create Feature waited for the version stage (GitVersion at every branch point and the registry lookups, about
/// 21 s for 40 repositories) although the Feature was already Ready. The stage now runs after the operation has
/// ended. What the wait guaranteed is kept: the finalization barrier and the hold on the Checkout syncs last until
/// the stage has ended, and an operation that depends on versions waits for it in its start check.
/// </summary>
public sealed class CreateFeatureVersionStageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Create_ends_with_a_Ready_Feature_while_the_version_stage_still_holds_the_barrier_and_the_Checkout_syncs()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ctx = await NewContextAsync(release);

        var result = await CreateAsync(ctx, "feature/usable");

        Assert.True(result.Success, result.Error);
        var contextId = result.ContextId!.Value;
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, await ReadLifecycleAsync(ctx, contextId));
        var coordinator = ctx.Resolve<FeatureFinalizationCoordinator>();
        // The stage is at the release of the hold, which the Worker has not answered yet.
        await Wait.UntilAsync(() => HoldCalls(ctx).Count(h => !h) == 1);
        Assert.True(coordinator.IsFinalizing(contextId.Value));

        release.SetResult();
        await ctx.Resolve<FeatureVersionStage>().WhenIdleAsync();

        Assert.False(coordinator.IsFinalizing(contextId.Value));
        // Held before the first worktree, released once, after the last one.
        var calls = ctx.WorkerBridge.Calls
            .Where(c => c.Command is WorkerHubMethods.HoldWorktreeHookSyncs or WorkerHubMethods.CreateGitWorktree)
            .Select(c => c.Command == WorkerHubMethods.CreateGitWorktree ? "create" : Arg(c.Args, "hold") is true ? "hold" : "release")
            .ToList();
        Assert.Equal(["hold", "create", "release"], calls);
        Assert.All(
            ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.HoldWorktreeHookSyncs),
            c => Assert.Equal($"create-feature-{contextId.Value}", Arg(c.Args, "key")));
        // Open pages are told once that the versions are there.
        Assert.Contains(ctx.Broadcasts, b => b.Method == "ContextSynced" && Equals(b.Args[1], contextId.Value));
    }

    [Fact]
    public async Task An_operation_that_depends_on_versions_waits_for_the_version_stage_in_its_start_check()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ctx = await NewContextAsync(release);
        var result = await CreateAsync(ctx, "feature/gated");
        var contextId = result.ContextId!.Value;
        await Wait.UntilAsync(() => HoldCalls(ctx).Count(h => !h) == 1);

        // What Update, Update and Push, Prepare Workspace and bulk Push run first.
        await using var scope = ctx.CreateScope();
        var steps = new RecordingProgress();
        var startCheck = scope.ServiceProvider.GetRequiredService<EffectiveVersionStartCheck>()
            .RunAsync(ctx.WorkspaceId, contextId, repositoryIds: null, "Push", CancellationToken.None, steps);
        await Wait.UntilAsync(() => steps.Messages.Contains(EffectiveVersionStartCheck.WaitingForVersionsMessage));
        Assert.False(startCheck.IsCompleted);

        release.SetResult();
        var resolution = await startCheck.WaitAsync(Timeout);

        Assert.Null(resolution.StopMessage);
        Assert.False(ctx.Resolve<FeatureFinalizationCoordinator>().IsFinalizing(contextId.Value));
    }

    [Fact]
    public async Task A_start_check_of_a_context_that_is_not_finalizing_does_not_wait_or_announce_a_wait()
    {
        await using var ctx = await NewContextAsync(release: null);
        var special = await ctx.GetSpecialContextIdAsync();
        await using var scope = ctx.CreateScope();
        var steps = new RecordingProgress();

        await scope.ServiceProvider.GetRequiredService<EffectiveVersionStartCheck>()
            .RunAsync(ctx.WorkspaceId, special, repositoryIds: null, "Push", CancellationToken.None, steps)
            .WaitAsync(Timeout);

        Assert.DoesNotContain(EffectiveVersionStartCheck.WaitingForVersionsMessage, steps.Messages);
    }

    [Fact]
    public async Task A_Create_that_fails_before_the_version_stage_releases_the_hold_itself_and_leaves_no_barrier()
    {
        await using var ctx = await NewContextAsync(release: null, failCreate: true);

        var result = await CreateAsync(ctx, "feature/failed");

        Assert.False(result.Success);
        await ctx.Resolve<FeatureVersionStage>().WhenIdleAsync();
        Assert.Equal([true, false], HoldCalls(ctx));
        Assert.False(ctx.Resolve<FeatureFinalizationCoordinator>().IsFinalizing(result.ContextId!.Value.Value));
    }

    [Fact]
    public async Task A_version_stage_that_cannot_resolve_still_releases_the_hold_and_the_barrier()
    {
        // No resolver in this host: the stage fails at its first step, as it would with a broken database.
        var bridge = new FakeWorkerBridge();
        bridge.Respond(WorkerHubMethods.HoldWorktreeHookSyncs, new { success = true });
        var hub = new FakeHubContext<WorkspaceSyncHub>();
        var services = new ServiceCollection();
        services.AddSingleton<IWorkerBridge>(bridge);
        await using var provider = services.BuildServiceProvider();
        var coordinator = new FeatureFinalizationCoordinator(NullLogger<FeatureFinalizationCoordinator>.Instance);
        using var stage = new FeatureVersionStage(
            provider.GetRequiredService<IServiceScopeFactory>(), coordinator, hub, NullLogger<FeatureVersionStage>.Instance);
        var contextId = new WorkspaceFeatureContextId(41);

        stage.Start(workspaceId: 7, contextId, "feature/broken");
        await stage.WhenIdleAsync().WaitAsync(Timeout);

        Assert.False(coordinator.IsFinalizing(contextId.Value));
        var call = Assert.Single(bridge.Calls);
        Assert.Equal((WorkerHubMethods.HoldWorktreeHookSyncs, "create-feature-41", (object)false), (call.Command, Arg(call.Args, "key"), Arg(call.Args, "hold")));
        Assert.Contains(hub.ClientsImpl.AllProxy.Sent, b => b.Method == "ContextSynced");
    }

    [Fact]
    public void The_barrier_is_armed_before_Start_returns()
    {
        // Between Create and the stage there must be no moment in which a hook sync of the context could be applied.
        var services = new ServiceCollection();
        services.AddSingleton<IWorkerBridge>(new GatedBridge());
        using var provider = services.BuildServiceProvider();
        var coordinator = new FeatureFinalizationCoordinator(NullLogger<FeatureFinalizationCoordinator>.Instance);
        using var stage = new FeatureVersionStage(
            provider.GetRequiredService<IServiceScopeFactory>(), coordinator, new FakeHubContext<WorkspaceSyncHub>(), NullLogger<FeatureVersionStage>.Instance);

        stage.Start(workspaceId: 7, new WorkspaceFeatureContextId(42), "feature/armed");

        Assert.True(coordinator.IsFinalizing(42));
    }

    [Fact]
    public async Task A_new_Feature_starts_with_pending_badges_and_the_version_stage_gives_it_the_Workspace_s_when_the_parent_branch_is_not_published()
    {
        // Issues 7 and 8. The stage decided an own version for every repository of a Feature whose parent branch was
        // never pushed, and nothing recomputed the badges after it: they stayed gray until the GitVersion syncs turned
        // them all red. Now the repository at its branch point uses the Workspace's version for that commit, and the
        // stage recomputes the badges before it announces them, so they equal the Workspace's.
        var branchPoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var s = await EffectiveVersionScenario.CreateAsync(configureServices: services => services.AddSingleton<FeatureVersionStage>());
        await s.ResolveAsync();
        await using (var scope = s.Ctx.CreateScope())
            await scope.ServiceProvider.GetRequiredService<GrayMoon.App.Services.Workspaces.WorkspaceStateRecomputeScope>()
                .RecomputeDependencyStatsAsync(s.Ctx.WorkspaceId, s.Special);
        var workspaceConsumer = await s.ReadStateAsync(s.ConsumerLinkId);
        Assert.Equal((1, 0), (workspaceConsumer.Dependencies, workspaceConsumer.UnmatchedDeps));

        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.GetHeadCommits, new
        {
            commits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [EffectiveVersionScenario.ProducerName] = EffectiveVersionScenario.BaseSha,
                [EffectiveVersionScenario.ConsumerName] = EffectiveVersionScenario.ConsumerSha,
            },
            branches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [EffectiveVersionScenario.ProducerName] = "feature/x",
                [EffectiveVersionScenario.ConsumerName] = "feature/x",
            },
        });
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, new { success = true, worktreePath = @"C:wt" });
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.HoldWorktreeHookSyncs, new { success = true });
        // feature/x was never pushed. The Worker's answer waits, so the seeded rows can be read before the stage decides.
        s.Ctx.WorkerBridge.RespondAsync(WorkerHubMethods.GetGitVersionAtBranchPoint, async (_, _) =>
        {
            await branchPoint.Task;
            return new WorkerCommandResponse(true, new { success = true, version = (string?)null, baselineOnRemoteParent = false, parentOnRemote = false }, null);
        });

        var result = await CreateAsync(s.Ctx, "tape-readers");
        Assert.True(result.Success, result.Error);
        var contextId = result.ContextId!.Value;

        await Wait.UntilAsync(() => s.Ctx.WorkerBridge.Calls.ToArray().Any(c => c.Command == WorkerHubMethods.GetGitVersionAtBranchPoint));
        var seeded = await s.ReadStateAsync(s.ConsumerLinkId, contextId);
        Assert.Equal(1, seeded.Dependencies);
        Assert.Null(seeded.UnmatchedDeps);

        branchPoint.SetResult();
        await s.Ctx.Resolve<FeatureVersionStage>().WhenIdleAsync().WaitAsync(Timeout);

        var producer = await s.ReadStateAsync(s.ProducerLinkId, contextId);
        Assert.Equal(EffectiveVersionReasonCodes.ParentContext, producer.EffectiveVersionReasonCode);
        Assert.Equal(EffectiveVersionScenario.ParentVersion, producer.EffectiveVersion);
        Assert.Equal(workspaceConsumer.UnmatchedDeps, (await s.ReadStateAsync(s.ConsumerLinkId, contextId)).UnmatchedDeps);
        Assert.Contains(s.Ctx.Broadcasts, b => b.Method == "ContextSynced" && Equals(b.Args[1], contextId.Value));
    }

    [Fact]
    public async Task The_version_calculation_of_a_Feature_has_ended_before_its_removal_begins()
    {
        // The calculation can take minutes, holds no lock, and works in the folders the removal deletes.
        await using var s = await EffectiveVersionScenario.CreateAsync(configureServices: services => services.AddSingleton<FeatureVersionStage>());
        await s.ResolveAsync();
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.GetHeadCommits, new
        {
            commits = new Dictionary<string, string>
            {
                [EffectiveVersionScenario.ProducerName] = EffectiveVersionScenario.BaseSha,
                [EffectiveVersionScenario.ConsumerName] = EffectiveVersionScenario.ConsumerSha,
            },
            branches = new Dictionary<string, string> { [EffectiveVersionScenario.ProducerName] = "feature/x", [EffectiveVersionScenario.ConsumerName] = "feature/x" },
        });
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, new { success = true, worktreePath = @"C:wt" });
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.HoldWorktreeHookSyncs, args =>
        {
            order.Enqueue(System.Text.Json.JsonSerializer.SerializeToElement(args).GetProperty("hold").GetBoolean() ? "created" : "calculation ended");
            return new WorkerCommandResponse(true, new { success = true }, null);
        });
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, _ =>
        {
            order.Enqueue("removed");
            return new WorkerCommandResponse(true, new { success = true }, null);
        });
        s.Ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        s.Ctx.WorkerBridge.RespondAsync(WorkerHubMethods.GetGitVersionAtBranchPoint, async (_, ct) =>
        {
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return new WorkerCommandResponse(false, null, "never");
        });
        var created = await CreateAsync(s.Ctx, "tape-readers");
        Assert.True(created.Success, created.Error);
        await Wait.UntilAsync(() => s.Ctx.WorkerBridge.Calls.ToArray().Any(c => c.Command == WorkerHubMethods.GetGitVersionAtBranchPoint));

        using var queue = ActivatorUtilities.CreateInstance<FeatureRemovalQueue>(s.Ctx.Resolve<IServiceProvider>(), new NoFolderCleanup(), new NoRefresh());
        var completed = new TaskCompletionSource<FeatureRemovalCompleted>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Completed += c => completed.TrySetResult(c);
        await queue.StartAsync(CancellationToken.None);
        Assert.True(await queue.TryEnqueueAsync(created.ContextId!.Value, new RemoveFeatureOptions()));
        var removed = await completed.Task.WaitAsync(Timeout);
        await queue.StopAsync(CancellationToken.None);

        Assert.True(removed.Result.Success, removed.Result.Error);
        Assert.Equal(["created", "calculation ended", "removed"], order.Distinct());
    }

    /// <summary>The calculation was stopped for a removal that then kept a repository, so the Feature still needs its versions.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_calculation_stopped_for_a_removal_that_did_not_finish_starts_again(bool removalFinishes)
    {
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var s = await EffectiveVersionScenario.CreateAsync(configureServices: services =>
        {
            services.AddSingleton<FeatureVersionStage>();
            services.AddSingleton<ILogger<FeatureVersionStage>>(new ListLogger<FeatureVersionStage>(log));
            services.AddSingleton<ILogger<FeatureRemovalQueue>>(new ListLogger<FeatureRemovalQueue>(log));
        });
        await s.ResolveAsync();
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.HoldWorktreeHookSyncs, new { success = true });
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, _ => removalFinishes
            ? new WorkerCommandResponse(true, new { success = true }, null)
            : new WorkerCommandResponse(false, new { success = false, failureKind = "UncommittedChanges", errorMessage = "changes" }, "changes"));
        s.Ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        var calculations = 0;
        s.Ctx.WorkerBridge.RespondAsync(WorkerHubMethods.GetGitVersionAtBranchPoint, async (_, ct) =>
        {
            Interlocked.Increment(ref calculations);
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return new WorkerCommandResponse(false, null, "never");
        });
        var feature = await s.AddFeatureAsync("tape-readers");
        s.Ctx.Resolve<FeatureVersionStage>().Start(s.Ctx.WorkspaceId, feature, "tape-readers");
        await Wait.UntilAsync(() => Volatile.Read(ref calculations) > 0);
        var before = Volatile.Read(ref calculations);

        using var queue = ActivatorUtilities.CreateInstance<FeatureRemovalQueue>(s.Ctx.Resolve<IServiceProvider>(), new NoFolderCleanup(), new NoRefresh());
        var completed = new TaskCompletionSource<FeatureRemovalCompleted>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Completed += c => completed.TrySetResult(c);
        await queue.StartAsync(CancellationToken.None);
        Assert.True(await queue.TryEnqueueAsync(feature, new RemoveFeatureOptions()));
        var removed = await completed.Task.WaitAsync(Timeout);
        await queue.StopAsync(CancellationToken.None);

        Assert.Equal(removalFinishes, removed.Result.Success);
        if (!removalFinishes)
            await Wait.UntilAsync(() => Volatile.Read(ref calculations) > before);
        else
            Assert.Equal(before, Volatile.Read(ref calculations));
        Assert.Contains(log, l => l.Contains("Outcome=StoppedForRemoval", StringComparison.Ordinal));
        Assert.Equal(!removalFinishes, log.Any(l => l.Contains("version calculation starts again", StringComparison.Ordinal)));
    }

    private sealed class ListLogger<T>(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue(formatter(state, exception));
    }

    private sealed class NoFolderCleanup : IFeatureFolderCleanupService
    {
        public void RequestSweep(int workspaceId) { }
        public Task SweepAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void ArmRetry(int workspaceId) { }
    }

    private sealed class NoRefresh : IWorkspaceRemoteRefresh
    {
        public Task<IReadOnlyDictionary<int, string>> RunAsync(
            int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default, bool startedAfterThisCall = false) =>
            Task.FromResult<IReadOnlyDictionary<int, string>>(new Dictionary<int, string>());
    }

    [Fact]
    public async Task Create_stores_the_new_Feature_as_the_Workspace_selection_that_pages_open()
    {
        // Create from the New Feature dialog (the facade default) stores the new Feature as the Workspace's selected
        // context. That selection is per Workspace, not per browser tab, so the next page a person opens in that Workspace
        // without ?context= opens the new Feature. A page that is already open keeps its own context.
        await using var ctx = await NewContextAsync(release: null);
        await using (var scope = ctx.CreateScope())
        {
            var special = await ctx.GetSpecialContextIdAsync();
            await scope.ServiceProvider.GetRequiredService<IWorkspaceSelectedFeatureContextService>().SetSelectedAsync(ctx.WorkspaceId, special);
        }

        var result = await CreateAsync(ctx, "feature/selected");
        await ctx.Resolve<FeatureVersionStage>().WhenIdleAsync().WaitAsync(Timeout);

        Assert.True(result.Success, result.Error);
        await using var read = ctx.CreateScope();
        Assert.Equal(result.ContextId, await read.ServiceProvider.GetRequiredService<IWorkspaceSelectedFeatureContextService>().GetSelectedAsync(ctx.WorkspaceId));
    }

    [Fact]
    public async Task Create_without_selecting_leaves_the_Workspace_selection_as_it_was()
    {
        // Decided 2026-12-17: a Feature an AI agent creates (gm_feature_create passes selectAsWorkspaceContext false)
        // does not change the context the person has selected. The old code always stored the new Feature.
        await using var ctx = await NewContextAsync(release: null);
        WorkspaceFeatureContextId special;
        await using (var scope = ctx.CreateScope())
        {
            special = await ctx.GetSpecialContextIdAsync();
            await scope.ServiceProvider.GetRequiredService<IWorkspaceSelectedFeatureContextService>().SetSelectedAsync(ctx.WorkspaceId, special);
        }

        CreateFeatureResult result;
        await using (var scope = ctx.CreateScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
                .CreateFeatureAsync(ctx.WorkspaceId, "feature/agent", WorkspaceFeatureBaseKindApplication.CurrentWorkspace, selectAsWorkspaceContext: false)
                .WaitAsync(Timeout);
        }
        await ctx.Resolve<FeatureVersionStage>().WhenIdleAsync().WaitAsync(Timeout);

        Assert.True(result.Success, result.Error);
        await using var read = ctx.CreateScope();
        Assert.Equal((WorkspaceFeatureContextId?)special, await read.ServiceProvider.GetRequiredService<IWorkspaceSelectedFeatureContextService>().GetSelectedAsync(ctx.WorkspaceId));
    }

    /// <summary>Never answers, so the stage it serves stays where the test left it until the stage is disposed.</summary>
    private sealed class GatedBridge : IWorkerBridge
    {
        public bool IsWorkerConnected => true;

        public string? GetUnavailableReason() => null;

        public Task<WorkerCommandResponse> SendCommandAsync(string command, object args, CancellationToken cancellationToken = default)
            => new TaskCompletionSource<WorkerCommandResponse>().Task;
    }

    private sealed class RecordingProgress : IProgress<OperationProgress>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                    return [.. _messages];
            }
        }

        public void Report(OperationProgress value)
        {
            lock (_messages)
                _messages.Add(value.Message);
        }
    }

    private static object? Arg(object args, string name) => args.GetType().GetProperty(name)?.GetValue(args);

    private static List<bool> HoldCalls(SyncStateTestContext ctx)
    {
        // The stage adds to the list from another thread: a snapshot taken during an add is taken again.
        while (true)
        {
            try
            {
                return ctx.WorkerBridge.Calls.ToArray()
                    .Where(c => c.Command == WorkerHubMethods.HoldWorktreeHookSyncs)
                    .Select(c => Arg(c.Args, "hold") is true)
                    .ToList();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
            }
        }
    }

    /// <summary>A Workspace of one repository whose host runs the version stage in the background, as production does.</summary>
    /// <param name="release">When given, the Worker answers the release of the hold only once this completes.</param>
    private static async Task<SyncStateTestContext> NewContextAsync(TaskCompletionSource? release, bool failCreate = false)
    {
        var ctx = await SyncStateTestContext.CreateAsync(configureServices: services => services.AddSingleton<FeatureVersionStage>());
        ctx.WorkerBridge.Respond(WorkerHubMethods.GetHeadCommits, new
        {
            commits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["graymoon-api"] = "abc123def456abc123def456abc123def456abc1" },
            branches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["graymoon-api"] = "develop" },
        });
        await ctx.StoreHeadSnapshotAsCurrentStateAsync();
        if (failCreate)
            ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, _ => throw new InvalidOperationException("worker gone"));
        else
            ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, new { success = true, worktreePath = @"C:wt" });
        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.HoldWorktreeHookSyncs, async (args, _) =>
        {
            if (release is not null && Arg(args, "hold") is false)
                await release.Task;
            return new WorkerCommandResponse(true, new { success = true }, null);
        });
        return ctx;
    }

    private static async Task<CreateFeatureResult> CreateAsync(SyncStateTestContext ctx, string name)
    {
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
            .CreateFeatureAsync(ctx.WorkspaceId, name, WorkspaceFeatureBaseKindApplication.CurrentWorkspace)
            .WaitAsync(Timeout);
    }

    private static async Task<WorkspaceFeatureLifecycleState> ReadLifecycleAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == contextId.Value)
            .Select(c => c.WorkspaceFeature!.LifecycleState)
            .SingleAsync();
    }
}
