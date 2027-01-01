using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>C2: reconcile stuck Features and worktree inventory on Worker connect.</summary>
public sealed class WorkspaceFeatureReconcilerTests
{
    private const string StorageRoot = @"C:\Users\test\.graymoon\test-ws\features";
    private const string FeatureName = "feat-reconcile";
    private const string WorktreePath = @"C:\Users\test\.graymoon\test-ws\features\feat-reconcile\graymoon-api";

    [Fact]
    public async Task Stuck_Creating_becomes_NeedsRepair()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Creating, WorkspaceFeatureRepositoryState.Pending);
        StubHealthyList(ctx);

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        Assert.Equal(WorkspaceFeatureReconciler.InterruptedCreating, feature.LastError);
    }

    [Fact]
    public async Task Stuck_Removing_becomes_NeedsRepair()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Removing, WorkspaceFeatureRepositoryState.Removing);
        StubHealthyList(ctx);

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        Assert.Equal(WorkspaceFeatureReconciler.InterruptedRemoving, feature.LastError);
    }

    /// <summary>
    /// Review 2026-11-10 (P3). A queued removal takes no Workspace lock, so the reconciler has to ask the queue:
    /// a Worker reconnect in the middle of a removal must not flip the Feature to NeedsRepair or re-inspect its rows.
    /// </summary>
    [Fact]
    public async Task Removal_still_pending_in_the_queue_is_left_alone()
    {
        var queue = new PendingQueue();
        await using var ctx = await SyncStateTestContext.CreateAsync(
            configureServices: s => s.AddSingleton<IFeatureRemovalQueue>(queue));
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Removing, WorkspaceFeatureRepositoryState.Removing);
        StubHealthyList(ctx);
        queue.Pending = true;

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.Removing, feature.LifecycleState);
        Assert.Null(feature.LastError);
        Assert.Equal(WorkspaceFeatureRepositoryState.Removing, (await ReadRepoRowAsync(ctx)).State);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.InspectWorktree);

        // Once the queue no longer holds it, a Feature still in Removing really was interrupted.
        queue.Pending = false;
        await ReconcileAsync(ctx);

        feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        Assert.Equal(WorkspaceFeatureReconciler.InterruptedRemoving, feature.LastError);
    }

    /// <summary>
    /// Review 2026-11-10 (P3). The removal queue lives in memory, so a Feature still marked Removing when the App
    /// starts was cut short by the previous shutdown. The queue releases it at startup, without waiting for a Worker.
    /// </summary>
    [Fact]
    public async Task Queue_startup_releases_a_Feature_left_in_Removing()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Removing, WorkspaceFeatureRepositoryState.Removing);
        ctx.WorkerBridge.IsWorkerConnected = false;

        using var queue = new FeatureRemovalQueue(
            ctx.Resolve<IServiceScopeFactory>(),
            new NoFolderCleanup(),
            new RecordingRefresh(),
            ctx.Resolve<IWorkspaceOperationLock>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FeatureRemovalQueue>.Instance);
        await queue.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((await ReadFeatureAsync(ctx)).LifecycleState == WorkspaceFeatureLifecycleState.Removing
                && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
        }

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        Assert.Equal(WorkspaceFeatureReconciler.InterruptedRemoving, feature.LastError);
        // The repository row keeps its state, so Remove can be run again and continue.
        Assert.Equal(WorkspaceFeatureRepositoryState.Removing, (await ReadRepoRowAsync(ctx)).State);
        Assert.Empty(ctx.WorkerBridge.Calls);
    }

    [Fact]
    public async Task Queue_startup_leaves_other_lifecycle_states_alone()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);

        using var queue = new FeatureRemovalQueue(
            ctx.Resolve<IServiceScopeFactory>(),
            new NoFolderCleanup(),
            new RecordingRefresh(),
            ctx.Resolve<IWorkspaceOperationLock>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FeatureRemovalQueue>.Instance);

        Assert.Equal(0, await queue.RecoverInterruptedRemovalsAsync(CancellationToken.None));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await ReadFeatureAsync(ctx)).LifecycleState);
    }

    /// <summary>
    /// Shutdown while a removal is in the middle of a Worker call: the Feature must not stay in Removing, where nothing
    /// would pick it up until the next Worker connect.
    /// </summary>
    [Fact]
    public async Task Removal_cut_short_by_shutdown_is_marked_NeedsRepair_right_away()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        int featureContextId;
        await using (var scope = ctx.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            featureContextId = await db.WorkspaceFeatureContexts
                .Where(c => c.Kind == WorkspaceFeatureContextKind.Feature)
                .Select(c => c.WorkspaceFeatureContextId)
                .SingleAsync();
        }

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true,
            isDirty = false,
            hasUpstream = true,
            aheadOfUpstream = 0,
            aheadOfDefault = 0,
            branch = FeatureName,
            featureBranchExists = true,
            featureBranchAheadOfDefault = 0,
            featureBranchHasUpstream = true,
            featureBranchAheadOfUpstream = 0,
        });
        var removeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.RemoveGitWorktree, async (_, token) =>
        {
            removeStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new WorkerCommandResponse(true, new { success = true }, null);
        });

        using var queue = new FeatureRemovalQueue(
            ctx.Resolve<IServiceScopeFactory>(),
            new NoFolderCleanup(),
            new RecordingRefresh(),
            ctx.Resolve<IWorkspaceOperationLock>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FeatureRemovalQueue>.Instance);
        await queue.StartAsync(CancellationToken.None);
        Assert.True(await queue.TryEnqueueAsync(
            new WorkspaceFeatureContextId(featureContextId),
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true }));
        await removeStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(WorkspaceFeatureLifecycleState.Removing, (await ReadFeatureAsync(ctx)).LifecycleState);

        await queue.StopAsync(CancellationToken.None);

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        Assert.Equal(WorkspaceFeatureReconciler.InterruptedRemoving, feature.LastError);
        Assert.False(queue.IsPending(new WorkspaceFeatureContextId(featureContextId)));
    }

    /// <summary>
    /// The Workspace status refresh used to start when the user confirmed Remove, and ran beside the removal: both
    /// start git processes for every repository, and the removal took 160 to 225 s against 93 s alone (logs of
    /// 2026-11-25). The queue runs the refresh first, so the Workspace is current when the user creates the next
    /// Feature, and removes nothing until the refresh has ended.
    /// </summary>
    [Fact]
    public async Task Queue_refreshes_the_Workspace_first_and_removes_nothing_until_the_refresh_has_ended()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        int featureContextId;
        int specialContextId;
        await using (var scope = ctx.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            featureContextId = await db.WorkspaceFeatureContexts
                .Where(c => c.Kind == WorkspaceFeatureContextKind.Feature)
                .Select(c => c.WorkspaceFeatureContextId)
                .SingleAsync();
            specialContextId = (await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>()
                .GetOrCreateSpecialWorkspaceContextIdAsync(ctx.WorkspaceId)).Value;
        }

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true,
            isDirty = false,
            hasUpstream = true,
            aheadOfUpstream = 0,
            aheadOfDefault = 0,
            branch = FeatureName,
            featureBranchExists = true,
            featureBranchAheadOfDefault = 0,
            featureBranchHasUpstream = true,
            featureBranchAheadOfUpstream = 0,
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        var refresh = new RecordingRefresh { LetRunFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var queue = new FeatureRemovalQueue(
            ctx.Resolve<IServiceScopeFactory>(),
            new NoFolderCleanup(),
            refresh,
            ctx.Resolve<IWorkspaceOperationLock>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FeatureRemovalQueue>.Instance);
        var completed = new TaskCompletionSource<FeatureRemovalCompleted>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Completed += c => completed.TrySetResult(c);
        await queue.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await queue.TryEnqueueAsync(
                new WorkspaceFeatureContextId(featureContextId),
                new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true }));
            await refresh.RunStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Empty(ctx.WorkerBridge.Calls);
            Assert.False(completed.Task.IsCompleted);

            refresh.LetRunFinish.SetResult();
            var outcome = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(outcome.Result.Success, outcome.Result.Error);
            Assert.Contains(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
            Assert.Equal([(ctx.WorkspaceId, specialContextId)], refresh.Ran);
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
        }
    }

    private sealed class RecordingRefresh : IWorkspaceRemoteRefresh
    {
        public List<(int WorkspaceId, int ContextId)> Ran { get; } = [];

        public TaskCompletionSource RunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, RunAsync ends only when this does.</summary>
        public TaskCompletionSource? LetRunFinish { get; init; }

        public async Task<IReadOnlyDictionary<int, string>> RunAsync(
            int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default, bool startedAfterThisCall = false)
        {
            lock (Ran)
                Ran.Add((workspaceId, contextId.Value));
            RunStarted.TrySetResult();
            if (LetRunFinish != null)
                await LetRunFinish.Task.WaitAsync(cancellationToken);
            return new Dictionary<int, string>();
        }
    }

    private sealed class NoFolderCleanup : IFeatureFolderCleanupService
    {
        public void RequestSweep(int workspaceId)
        {
        }

        public Task SweepAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void ArmRetry(int workspaceId)
        {
        }
    }

    private sealed class PendingQueue : IFeatureRemovalQueue
    {
        public bool Pending { get; set; }

        public Action? Asked { get; set; }

        public event Action<FeatureRemovalCompleted>? Completed
        {
            add { }
            remove { }
        }

        public event Action? Waiting
        {
            add { }
            remove { }
        }

        public IReadOnlyList<FeatureRemovalWaiting> ListWaiting() => [];

        public bool IsPending(WorkspaceFeatureContextId featureContextId)
        {
            Asked?.Invoke();
            return Pending;
        }

        public Task<bool> TryEnqueueAsync(
            WorkspaceFeatureContextId featureContextId,
            RemoveFeatureOptions options,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    [Fact]
    public async Task Running_structural_operation_leaves_Creating_alone()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Creating, WorkspaceFeatureRepositoryState.Pending);

        var runner = ctx.Resolve<IWorkspaceOperationLock>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(runner.TryStartStructural(
            ctx.WorkspaceId,
            "create-feature",
            "overlay",
            "Creating...",
            async (_, _) => await release.Task,
            out _));

        StubHealthyList(ctx);
        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.Creating, feature.LifecycleState);
        Assert.Null(feature.LastError);

        release.SetResult();
    }

    [Fact]
    public async Task Ready_repo_with_unregistered_missing_worktree_becomes_NeedsRepair()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new
        {
            worktrees = new[]
            {
                new { worktreePath = @"C:\gm-test-root\test-ws\graymoon-api", branchName = "main", isBare = false },
            },
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = false,
            isDirty = (bool?)null,
            hasUpstream = (bool?)null,
            aheadOfUpstream = (int?)null,
            aheadOfDefault = (int?)null,
        });

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        Assert.Equal(WorktreeReadiness.MissingFolder, feature.LastError);
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, row.State);
        Assert.Equal(WorktreeReadiness.MissingFolder, row.LastError);
    }

    [Fact]
    public async Task Removed_row_with_unregistered_worktree_stays_Removed()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removed);
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new
        {
            worktrees = new[]
            {
                new { worktreePath = @"C:\gm-test-root\test-ws\graymoon-api", branchName = "main", isBare = false },
            },
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = false });

        await ReconcileAsync(ctx);

        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal(WorkspaceFeatureRepositoryState.Removed, row.State);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.InspectWorktree);
    }

    [Fact]
    public async Task Untracked_worktree_under_Feature_root_sets_NeedsRepair_and_is_not_removed()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        const string orphan = @"C:\Users\test\.graymoon\test-ws\features\feat-reconcile\orphan-repo";
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new
        {
            worktrees = new object[]
            {
                new { worktreePath = @"C:\gm-test-root\test-ws\graymoon-api", branchName = "main", isBare = false },
                new { worktreePath = WorktreePath, branchName = FeatureName, isBare = false },
                new { worktreePath = orphan, branchName = "orphan", isBare = false },
            },
        });

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        Assert.Equal(WorkspaceFeatureReconciler.UntrackedWorktreeError(orphan), feature.LastError);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
    }

    [Fact]
    public async Task Untracked_worktree_elsewhere_under_storage_root_does_not_change_Feature()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        const string stray = @"C:\Users\test\.graymoon\test-ws\features\stray-folder\repo";
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new
        {
            worktrees = new object[]
            {
                new { worktreePath = @"C:\gm-test-root\test-ws\graymoon-api", branchName = "main", isBare = false },
                new { worktreePath = WorktreePath, branchName = FeatureName, isBare = false },
                new { worktreePath = stray, branchName = "stray", isBare = false },
            },
        });

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, feature.LifecycleState);
        Assert.Null(feature.LastError);
        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, row.State);
    }

    [Fact]
    public async Task Ready_repo_registered_at_path_but_on_another_branch_stays_Ready()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new
        {
            worktrees = new[]
            {
                new { worktreePath = WorktreePath, branchName = "some-other-branch", isBare = false },
            },
        });

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, feature.LifecycleState);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, row.State);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.InspectWorktree);
    }

    /// <summary>What the Worker finds at a registered path, as InspectWorktree answers it.</summary>
    private static object Found(string what) => what switch
    {
        "finished" => new { isRegistered = true, exists = true, isFinished = true },
        "missing" => new { isRegistered = true, exists = false, isFinished = false },
        "locked" => new { isRegistered = true, exists = false, isFinished = false, isLocked = true, lockReason = "on the USB drive" },
        "cut off" => new { isRegistered = true, exists = true, isFinished = false, isDirty = true },
        "empty" => new { isRegistered = true, exists = true, isFinished = false, error = "The folder is empty." },
        "unreadable" => new { isRegistered = true, exists = true, isFinished = (bool?)null, error = "fatal: not a git repository" },
        "forgotten" => new { isRegistered = false, exists = false },
        "unregistered" => new { isRegistered = false, exists = true, isRemovalLeftover = false, error = "The folder has files." },
        "being removed" => new { isRegistered = false, exists = true, error = "The folder is being removed right now." },
        "git did not answer" => new { isRegistered = false, exists = false, error = "Failed to list worktrees." },
        "older Worker" => new { isRegistered = true, exists = true, isDirty = false },
        _ => throw new ArgumentOutOfRangeException(nameof(what), what, null),
    };

    /// <summary>Git keeps the entry of a worktree whose create was cut off, and of one whose folder was deleted.</summary>
    [Theory]
    [InlineData("missing", "Its folder is missing. If it is on a drive that is not connected, connect the drive, then use Repair.")]
    [InlineData("locked", "Its folder is missing. If it is on a drive that is not connected, connect the drive, then use Repair. The worktree is locked. Lock reason: on the USB drive.")]
    [InlineData("cut off", "Its worktree was not finished. Use Repair.")]
    [InlineData("empty", "The folder is empty.")]
    [InlineData("unreadable", "Git cannot read its worktree. fatal: not a git repository")]
    [InlineData("unregistered", "Git no longer knows its folder as a worktree, and Repair cannot change that. Remove the Feature or roll it back. Both say what happens to the folder and to its branch.")]
    [InlineData("forgotten", "Its folder is missing and Git no longer knows its worktree. Remove the Feature or roll it back. Both say what happens to its branch.")]
    public async Task A_registered_worktree_that_is_not_finished_needs_Repair(string found, string reason)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubList(ctx, isPrunable: true);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found(found));

        await ReconcileAsync(ctx);

        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal((WorkspaceFeatureRepositoryState.NeedsRepair, reason), (row.State, row.LastError));
        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal((WorkspaceFeatureLifecycleState.NeedsRepair, reason), (feature.LifecycleState, feature.LastError));
        Assert.All(ctx.WorkerBridge.Calls, c => Assert.Contains(c.Command, new[] { WorkerHubMethods.GetHostInfo, WorkerHubMethods.ListGitWorktrees, WorkerHubMethods.InspectWorktree }));
    }

    [Theory]
    [InlineData("no answer")]
    [InlineData("being removed")]
    [InlineData("git did not answer")]
    [InlineData("older Worker")]
    public async Task Without_an_answer_every_row_stays_as_it_is(string found)
    {
        foreach (var state in new[] { WorkspaceFeatureRepositoryState.NeedsRepair, WorkspaceFeatureRepositoryState.Ready })
        {
            await using var ctx = await SyncStateTestContext.CreateAsync();
            await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, state);
            StubList(ctx, isPrunable: true);
            if (found == "no answer")
                ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, null, success: false, error: "timed out");
            else
                ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found(found));

            await ReconcileAsync(ctx);

            var row = await ReadRepoRowAsync(ctx);
            Assert.Equal((state, null), (row.State, row.LastError));
            Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await ReadFeatureAsync(ctx)).LifecycleState);
            Assert.Contains(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.InspectWorktree);
        }
    }

    /// <summary>Git marks an entry whose folder is gone, except when it is locked. The others are not asked about one by one.</summary>
    [Fact]
    public async Task A_healthy_Feature_is_neither_asked_about_nor_written()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubHealthyList(ctx);
        var before = await ReadFeatureAsync(ctx);

        await ReconcileAsync(ctx);

        var after = await ReadFeatureAsync(ctx);
        Assert.Equal((before.LifecycleState, before.UpdatedAt, before.LastError), (after.LifecycleState, after.UpdatedAt, after.LastError));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.InspectWorktree);
    }

    /// <summary>Git marks an entry whose folder is gone since 2.31. The list of an older one, or of an unknown one, says nothing about it.</summary>
    [Theory]
    [InlineData("2.30.2.windows.1", true)]
    [InlineData(null, true)]
    [InlineData("2.31.0", false)]
    [InlineData("3.0.1", false)]
    public async Task A_git_that_does_not_mark_missing_folders_is_not_trusted(string? gitVersion, bool isAsked)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubHealthyList(ctx);
        ctx.WorkerBridge.Respond(WorkerHubMethods.GetHostInfo, new { gitVersion });
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found("missing"));

        await ReconcileAsync(ctx);
        await ReconcileAsync(ctx);

        Assert.Equal(isAsked ? WorkspaceFeatureRepositoryState.NeedsRepair : WorkspaceFeatureRepositoryState.Ready, (await ReadRepoRowAsync(ctx)).State);
        Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.GetHostInfo);
    }

    /// <summary>A Repair that ran from start to end meanwhile leaves the same states behind, and a folder that is there again.</summary>
    [Fact]
    public async Task A_Repair_that_ended_while_the_Worker_was_asked_is_not_undone()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubList(ctx, isPrunable: true);
        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.InspectWorktree, async (_, _) =>
        {
            await using var scope = ctx.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatures
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.UpdatedAt, DateTime.UtcNow.AddSeconds(1)));
            return new WorkerCommandResponse(true, Found("missing"), null);
        });

        await ReconcileAsync(ctx);

        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, (await ReadRepoRowAsync(ctx)).State);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await ReadFeatureAsync(ctx)).LifecycleState);
    }

    /// <summary>On the App's own database file: nobody can start a removal between the last look at the Feature and the save.</summary>
    [Fact]
    public async Task The_write_lock_holds_from_the_last_look_at_the_Feature_to_the_save()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubList(ctx, isPrunable: true);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found("missing"));
        var folder = Directory.CreateTempSubdirectory("graymoon-lock-");
        var seed = Path.Combine(folder.FullName, "seed.db");
        await using (var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlAsync($"VACUUM INTO {seed}");

        var queue = new PendingQueue();
        await using var database = await DatabaseFile.CreateAsync(seed, services =>
        {
            services.AddSingleton<GrayMoon.App.Services.Worker.IWorkerBridge>(ctx.WorkerBridge);
            services.AddSingleton<IFeatureRemovalQueue>(queue);
        });
        await using var other = await database.OpenForeignAsync();
        Assert.Equal("wal", await FileVersionStoreLockTests.RunAsync(other, "PRAGMA journal_mode=WAL"));
        var couldOthersWrite = new List<bool>();
        queue.Asked = () => couldOthersWrite.Add(FileVersionStoreLockTests.CanWriteAsync(other).GetAwaiter().GetResult());

        await database.Services.GetRequiredService<IWorkspaceFeatureReconciler>().ReconcileAsync();

        Assert.False(couldOthersWrite[^1]);
        Assert.True(await FileVersionStoreLockTests.CanWriteAsync(other));
        Assert.Equal("1", await FileVersionStoreLockTests.RunAsync(other, "SELECT COUNT(*) FROM WorkspaceFeatures WHERE LastError LIKE 'Its folder is missing%'"));
        folder.Delete(recursive: true);
    }

    /// <summary>The lists take time as well, and what they say about untracked worktrees is stored after them.</summary>
    [Theory]
    [InlineData("deleted")]
    [InlineData("being removed")]
    [InlineData("changed")]
    public async Task An_untracked_worktree_is_not_stored_on_a_Feature_that_is_no_longer_the_same(string meanwhile)
    {
        var queue = new PendingQueue();
        await using var ctx = await SyncStateTestContext.CreateAsync(configureServices: s => s.AddSingleton<IFeatureRemovalQueue>(queue));
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.ListGitWorktrees, async (_, _) =>
        {
            await using var scope = ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (meanwhile == "being removed")
                queue.Pending = true;
            else if (meanwhile == "changed")
                await db.WorkspaceFeatures.ExecuteUpdateAsync(s => s.SetProperty(f => f.UpdatedAt, DateTime.UtcNow.AddSeconds(1)));
            else
                await DeleteFeatureAsync(db);
            return new WorkerCommandResponse(true, new
            {
                worktrees = new[]
                {
                    new { worktreePath = WorktreePath, branchName = FeatureName },
                    new { worktreePath = StorageRoot + @"\" + FeatureName + @"\orphan-repo", branchName = "orphan" },
                },
            }, null);
        });

        await ReconcileAsync(ctx);

        await using var read = ctx.CreateScope();
        var states = await read.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatures.AsNoTracking().Select(f => f.LifecycleState).ToListAsync();
        Assert.Equal(meanwhile == "deleted" ? [] : [WorkspaceFeatureLifecycleState.Ready], states);
    }

    /// <summary>One Workspace that cannot be finished ends neither the pass nor the chance of the next connect.</summary>
    [Fact]
    public async Task A_Workspace_that_failed_does_not_end_the_pass_and_is_tried_again()
    {
        var queue = new PendingQueue { Asked = () => throw new InvalidOperationException("The Workspace was deleted.") };
        await using var ctx = await SyncStateTestContext.CreateAsync(configureServices: s => s.AddSingleton<IFeatureRemovalQueue>(queue));
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubList(ctx, isPrunable: true);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found("missing"));
        var reconciler = ctx.Resolve<IWorkspaceFeatureReconciler>();

        await reconciler.ReconcileAsync();
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, (await ReadRepoRowAsync(ctx)).State);

        queue.Asked = null;
        await reconciler.ReconcileAsync();
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, (await ReadRepoRowAsync(ctx)).State);
    }

    private static async Task DeleteFeatureAsync(AppDbContext db)
    {
        await db.WorkspaceFeatureRepositories.ExecuteDeleteAsync();
        await db.WorkspaceFeatureContexts.Where(c => c.Kind == WorkspaceFeatureContextKind.Feature).ExecuteDeleteAsync();
        await db.WorkspaceFeatures.ExecuteDeleteAsync();
    }

    [Fact]
    public async Task An_operation_that_starts_while_the_Worker_is_asked_keeps_its_rows()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubList(ctx, isPrunable: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args =>
        {
            Assert.True(ctx.Resolve<IWorkspaceOperationLock>().TryStartStructural(
                ctx.WorkspaceId, "repair-feature", "overlay", "Repairing...", async (_, _) => await release.Task, out _));
            return new WorkerCommandResponse(true, Found("missing"), null);
        });

        await ReconcileAsync(ctx);

        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, (await ReadRepoRowAsync(ctx)).State);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await ReadFeatureAsync(ctx)).LifecycleState);
        release.SetResult();
    }

    /// <summary>The answers take time, and an operation can start and end meanwhile.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_an_operation_stored_while_the_Worker_was_asked_is_kept(bool featureIsGone)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubList(ctx, isPrunable: true);
        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.InspectWorktree, async (_, _) =>
        {
            await using var scope = ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (featureIsGone)
            {
                await DeleteFeatureAsync(db);
            }
            else
            {
                await db.WorkspaceFeatures.ExecuteUpdateAsync(s => s
                    .SetProperty(f => f.LifecycleState, WorkspaceFeatureLifecycleState.NeedsRepair)
                    .SetProperty(f => f.LastError, "What the operation said."));
            }

            return new WorkerCommandResponse(true, Found("missing"), null);
        });

        await ReconcileAsync(ctx);

        await using var read = ctx.CreateScope();
        var features = await read.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatures.AsNoTracking().Select(f => f.LastError).ToListAsync();
        Assert.Equal(featureIsGone ? [] : ["What the operation said."], features);
    }

    /// <summary>GrayMoon stopped in the middle of a create: nothing is Ready after the restart until Repair finished the worktree. The row is left to Repair.</summary>
    [Fact]
    public async Task A_create_that_was_cut_off_is_finished_by_one_Repair()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Creating, WorkspaceFeatureRepositoryState.Pending);
        StubHealthyList(ctx);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found("cut off"));
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, new { success = true, worktreePath = WorktreePath });

        await ReconcileAsync(ctx);

        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, (await ReadRepoRowAsync(ctx)).State);
        Assert.Equal(WorkspaceFeatureReconciler.InterruptedCreating, (await ReadFeatureAsync(ctx)).LastError);

        await RepairAsync(ctx);

        Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CreateGitWorktree);
    }

    /// <summary>A drive that was away is no loss: the row comes back by itself at the next Worker start, the Feature with one Repair.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_drive_that_is_back_needs_one_Repair_and_no_more(bool workerStartedAgain)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubList(ctx, isPrunable: true);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found("missing"));
        await ReconcileAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, (await ReadFeatureAsync(ctx)).LifecycleState);

        StubHealthyList(ctx);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found("finished"));
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, new { success = true, alreadyExisted = true, worktreePath = WorktreePath });
        if (workerStartedAgain)
        {
            await ReconcileAsync(ctx);
            Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), ((await ReadRepoRowAsync(ctx)).State, (await ReadRepoRowAsync(ctx)).LastError));
        }

        await RepairAsync(ctx);
    }

    private static async Task RepairAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        var contextId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatureContexts
            .Where(c => c.Kind == WorkspaceFeatureContextKind.Feature).Select(c => c.WorkspaceFeatureContextId).SingleAsync();

        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RepairFeatureAsync(new WorkspaceFeatureContextId(contextId));

        Assert.True(result.Success, result.Error);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await ReadFeatureAsync(ctx)).LifecycleState);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, (await ReadRepoRowAsync(ctx)).State);
    }

    /// <summary>Its worktree is complete, but nothing of it is stored: only Repair reads it before it is a member.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_finished_worktree_becomes_Ready_only_when_its_state_is_stored(bool hasState)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.NeedsRepair);
        await using (var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(u => u.SetProperty(r => r.LastError, "The scan failed."));
            if (!hasState)
                await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContext!.Kind == WorkspaceFeatureContextKind.Feature).ExecuteDeleteAsync();
        }
        StubHealthyList(ctx);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found("finished"));

        await ReconcileAsync(ctx);

        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal(
            hasState ? (WorkspaceFeatureRepositoryState.Ready, null) : (WorkspaceFeatureRepositoryState.NeedsRepair, "The scan failed."),
            (row.State, row.LastError));
    }

    /// <summary>
    /// Repair refuses a Feature with a removal record, so the reconciler is what brings such a repository back after strict step 41.
    /// </summary>
    [Fact]
    public async Task A_repository_that_a_stopped_removal_of_an_older_version_left_behind_becomes_Ready()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removing);
        await using (var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(u => u
                .SetProperty(r => r.RemovalOutcomeJson, """{"steps":[{"step":"worktree","status":3}]}""")
                .SetProperty(r => r.LastError, "The folder is in use."));
            await Migrations.StrictSteps.Single(s => s.Version == 41).Action(db);
        }

        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, (await ReadRepoRowAsync(ctx)).State);
        StubHealthyList(ctx);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found("finished"));

        await ReconcileAsync(ctx);

        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), (row.State, row.LastError));
        Assert.NotNull(row.RemovalOutcomeJson);
    }

    /// <summary>
    /// The repository is being added, or its addition failed. Only that step has the scan and the reason that belong to the row,
    /// and the Feature stays usable meanwhile (R37).
    /// </summary>
    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.Ready, "finished")]
    [InlineData(WorkspaceFeatureLifecycleState.Ready, "cut off")]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, "finished")]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, "cut off")]
    public async Task A_Pending_row_and_its_Feature_are_left_as_they_are(WorkspaceFeatureLifecycleState lifecycle, string found)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, lifecycle, WorkspaceFeatureRepositoryState.Pending);
        await using (var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(u => u.SetProperty(r => r.LastError, "The disk is full."));
        StubList(ctx, isPrunable: true);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Found(found));
        var before = await ReadFeatureAsync(ctx);

        await ReconcileAsync(ctx);

        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, "The disk is full."), (row.State, row.LastError));
        var after = await ReadFeatureAsync(ctx);
        Assert.Equal((before.LifecycleState, before.LastError, before.UpdatedAt), (after.LifecycleState, after.LastError, after.UpdatedAt));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.InspectWorktree);
    }

    [Fact]
    public async Task Worker_not_connected_makes_no_changes()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Creating, WorkspaceFeatureRepositoryState.Pending);
        ctx.WorkerBridge.IsWorkerConnected = false;

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.Creating, feature.LifecycleState);
        Assert.Empty(ctx.WorkerBridge.Calls);
    }

    /// <summary>Only a list that was read says which worktrees are not registered.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListGitWorktrees_failure_makes_no_row_changes(bool answersWithoutAList)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        if (answersWithoutAList)
            ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new { success = true });
        else
            ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, null, success: false, error: "git failed");

        await ReconcileAsync(ctx);

        var feature = await ReadFeatureAsync(ctx);
        var row = await ReadRepoRowAsync(ctx);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, feature.LifecycleState);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, row.State);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.InspectWorktree);
    }

    [Fact]
    public async Task Two_reconciles_within_60s_run_once()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubHealthyList(ctx);

        var reconciler = (WorkspaceFeatureReconciler)ctx.Resolve<IWorkspaceFeatureReconciler>();
        await reconciler.ReconcileAsync();
        await reconciler.ReconcileAsync();

        Assert.Equal(1, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.ListGitWorktrees));
    }

    [Fact]
    public async Task Special_Workspace_context_rows_are_unchanged_after_reconcile()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var special = await ctx.GetSpecialContextIdAsync();
        await using (var scope = ctx.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var state = await db.WorkspaceRepositoryContextStates.SingleAsync(s =>
                s.WorkspaceFeatureContextId == special.Value
                && s.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
            state.BranchName = "main";
            state.GitVersion = "1.2.3";
            state.OutgoingCommits = 1;
            state.IncomingCommits = 2;
            state.SyncStatus = RepoSyncStatus.InSync;
            await db.SaveChangesAsync();
        }

        await SeedFeatureAsync(ctx, WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Ready);
        StubHealthyList(ctx);

        var before = await SnapshotSpecialAsync(ctx, special);
        await ReconcileAsync(ctx);
        var after = await SnapshotSpecialAsync(ctx, special);

        Assert.Equal(before, after);
    }

    [Theory]
    [InlineData(@"C:\a\b\c", @"C:\a\b", true)]
    [InlineData(@"C:/a/b/c/", @"C:\a\b", true)]
    [InlineData(@"C:\a\b", @"C:\a\b", true)]
    [InlineData(@"C:\a\be", @"C:\a\b", false)]
    [InlineData(@"C:\other", @"C:\a\b", false)]
    public void IsPathUnder_normalizes_slashes_and_trailing_separators(string path, string root, bool expected)
    {
        Assert.Equal(expected, WorkspaceFeatureReconciler.IsPathUnder(path, root));
    }

    private static async Task ReconcileAsync(SyncStateTestContext ctx)
    {
        var reconciler = (WorkspaceFeatureReconciler)ctx.Resolve<IWorkspaceFeatureReconciler>();
        reconciler.ReconcileMinInterval = TimeSpan.Zero;
        await reconciler.ReconcileAsync();
    }

    private static void StubHealthyList(SyncStateTestContext ctx) => StubList(ctx, isPrunable: false);

    private static void StubList(SyncStateTestContext ctx, bool isPrunable)
    {
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new
        {
            worktrees = new[]
            {
                new { worktreePath = WorktreePath, branchName = FeatureName, isBare = false, isPrunable },
            },
        });
    }

    private static async Task SeedFeatureAsync(
        SyncStateTestContext ctx,
        WorkspaceFeatureLifecycleState lifecycle,
        WorkspaceFeatureRepositoryState repoState)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var workspace = await db.Workspaces.FirstAsync(w => w.WorkspaceId == ctx.WorkspaceId);
        workspace.ManagedFeatureStorageRoot = StorageRoot;
        ctx.WorkerBridge.Respond(WorkerHubMethods.GetHostInfo, new { gitVersion = "2.49.0.windows.1" });

        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
            Name = FeatureName,
            LifecycleState = lifecycle,
            BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();

        var context = new WorkspaceFeatureContext
        {
            WorkspaceId = ctx.WorkspaceId,
            Kind = WorkspaceFeatureContextKind.Feature,
            WorkspaceFeatureId = feature.WorkspaceFeatureId,
            CreatedAt = DateTime.UtcNow,
            IsInSync = true,
        };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();

        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            WorktreePath = WorktreePath,
            State = repoState,
            BaseCommitSha = "abc123",
            CreatedAt = DateTime.UtcNow,
        });
        // A repository that was a member has a state.
        if (repoState != WorkspaceFeatureRepositoryState.Pending)
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
                WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
                BranchName = FeatureName,
            });
        }
        await db.SaveChangesAsync();
    }

    private static async Task<WorkspaceFeature> ReadFeatureAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.WorkspaceFeatures.AsNoTracking()
            .SingleAsync(f => f.WorkspaceId == ctx.WorkspaceId && f.Name == FeatureName);
    }

    private static async Task<WorkspaceFeatureRepository> ReadRepoRowAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.WorkspaceFeatureRepositories.AsNoTracking()
            .SingleAsync(r => r.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
    }

    private static async Task<string> SnapshotSpecialAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId special)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var context = await db.WorkspaceFeatureContexts.AsNoTracking()
            .SingleAsync(c => c.WorkspaceFeatureContextId == special.Value);
        var states = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == special.Value)
            .OrderBy(s => s.WorkspaceRepositoryId)
            .Select(s => $"{s.WorkspaceRepositoryId}|{s.BranchName}|{s.GitVersion}|{s.OutgoingCommits}|{s.IncomingCommits}|{(int)s.SyncStatus}")
            .ToListAsync();
        return $"{context.WorkspaceFeatureContextId}|{(int)context.Kind}|{context.IsInSync}|{string.Join(";", states)}";
    }
}
