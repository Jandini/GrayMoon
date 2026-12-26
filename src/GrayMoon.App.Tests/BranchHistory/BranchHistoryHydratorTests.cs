using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using static GrayMoon.App.Tests.BranchHistory.Rig;

namespace GrayMoon.App.Tests.BranchHistory;

/// <summary>When a stored history is read again, and what an event, a late answer or a restart does to it.</summary>
public sealed class BranchHistoryHydratorTests
{
    private static async Task<Rig> OpenedAsync(params GitHistoryCommit[] commits)
    {
        var rig = await CreateAsync();
        rig.WorkspaceCheckout.Commits = commits.Length > 0 ? commits : [Commit("b", "a"), Commit("a", "base")];
        await rig.OpenAsync(rig.Workspace);
        return rig;
    }

    // ---------------------------------------------------------------- a status scan

    [Fact]
    public async Task An_edit_in_the_working_tree_asks_the_Worker_nothing_and_a_commit_does()
    {
        await using var rig = await OpenedAsync();
        Assert.Single(rig.WorkspaceCheckout.Requests);

        for (var edit = 1; edit <= 5; edit++)
            await rig.ScanAsync(rig.Workspace, Sha("b"), "feature/x", changedFiles: edit);
        await rig.SettleAsync();
        Assert.Single(rig.WorkspaceCheckout.Requests);

        rig.WorkspaceCheckout.Commits = [Commit("c", "b"), .. rig.WorkspaceCheckout.Commits];
        await rig.ScanAsync(rig.Workspace, Sha("c"), "feature/x");
        await rig.SettleAsync();

        Assert.Equal(2, rig.WorkspaceCheckout.Requests.Count);
        Assert.Equal(["a", "b", "c"], await rig.SubjectsAsync(rig.Workspace));
    }

    [Theory]
    [InlineData("other", false)]
    [InlineData("b", true)]
    public async Task Another_branch_or_a_detached_HEAD_at_the_same_commit_is_read_again(string branch, bool isDetached)
    {
        await using var rig = await OpenedAsync();

        rig.WorkspaceCheckout.Branch = isDetached ? null : branch;
        await rig.ScanAsync(rig.Workspace, Sha("b"), branch, isDetached);
        await rig.SettleAsync();

        Assert.Equal(isDetached ? null : branch, (await rig.RowAsync(rig.Workspace)).BranchName);
        // And once it is stored, the next scan of the same checkout finds nothing to do.
        var calls = rig.WorkspaceCheckout.Requests.Count;
        await rig.ScanAsync(rig.Workspace, Sha("b"), branch, isDetached);
        await rig.SettleAsync();
        Assert.Equal(calls, rig.WorkspaceCheckout.Requests.Count);
    }

    [Fact]
    public async Task A_deferred_history_is_kept_and_read_again_on_the_next_scan_although_HEAD_is_the_same()
    {
        await using var rig = await OpenedAsync();
        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Deferred;
        rig.WorkspaceCheckout.Reason = "A merge is in progress.";
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();

        var deferred = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Deferred, GitHistoryCoverage.Deferred, "A merge is in progress.", 1L), (deferred.State, deferred.Coverage, deferred.Reason, deferred.Generation));
        Assert.Equal((Sha("b"), "feature/x"), (deferred.TipSha, deferred.BranchName));
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));

        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Complete;
        rig.WorkspaceCheckout.Reason = null;
        await rig.ScanAsync(rig.Workspace, Sha("b"), "feature/x");
        await rig.SettleAsync();

        var ready = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Ready, GitHistoryCoverage.Complete, null), (ready.State, ready.Coverage, ready.Reason));
        Assert.Equal(3, rig.WorkspaceCheckout.Requests.Count);
    }

    // ---------------------------------------------------------------- a moved branch

    [Fact]
    public async Task A_parent_that_moved_refreshes_the_watched_rows_of_every_context_and_only_marks_the_others()
    {
        await using var rig = await CreateAsync();
        var watched = await rig.AddFeatureAsync("watched");
        var forgotten = await rig.AddFeatureAsync("forgotten");
        foreach (var name in new[] { "watched", "forgotten" })
        {
            var checkout = rig.Checkout(name);
            checkout.Branch = name;
            checkout.Commits = [Commit("own", "shared"), Commit("shared", "base")];
        }

        rig.WorkspaceCheckout.Commits = [Commit("b", "a")];
        await rig.OpenAsync(forgotten);
        rig.Clock.Advance(TimeSpan.FromDays(15));
        await rig.OpenAsync(watched);
        await rig.OpenAsync(rig.Workspace);

        // The parent now has "shared": in both Features it is no longer their own commit.
        foreach (var name in new[] { "watched", "forgotten" })
        {
            rig.Checkout(name).Commits = [Commit("own", "shared")];
            rig.Checkout(name).Excluded = [Sha("shared")];
        }

        rig.Hydrator.RefsMayHaveMoved(rig.Ctx.WorkspaceRepositoryId);
        await rig.SettleAsync();

        Assert.Equal(["own"], await rig.SubjectsAsync(watched));
        Assert.Equal(2, rig.WorkspaceCheckout.Requests.Count);
        Assert.Equal((BranchHistoryState.Ready, 1L), ((await rig.RowAsync(rig.Workspace)).State, (await rig.RowAsync(rig.Workspace)).Generation));
        Assert.Single(rig.Checkout("forgotten").Requests);
        Assert.Equal(BranchHistoryState.Stale, (await rig.RowAsync(forgotten)).State);
        Assert.Equal(["shared", "own"], await rig.SubjectsAsync(forgotten));

        await rig.OpenAsync(forgotten);
        Assert.Equal(["own"], await rig.SubjectsAsync(forgotten));
    }

    [Fact]
    public async Task Signals_during_a_read_cost_one_more_read_and_its_answer_is_the_one_that_stays()
    {
        await using var rig = await CreateAsync();
        var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.WorkspaceCheckout.Commits = [Commit("a", "base")];
        rig.WorkspaceCheckout.Override = (request, call) =>
        {
            if (call > 1)
                return Task.FromResult<object>(rig.WorkspaceCheckout.Answer(request));
            // The answer of the first read is from before HEAD moved, and comes after it.
            var old = rig.WorkspaceCheckout.Answer(request);
            reading.SetResult();
            return release.Task.ContinueWith(_ => (object)old, TaskScheduler.Default);
        };
        await rig.Cache.EnsureWatchedAsync(rig.Workspace);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));

        rig.WorkspaceCheckout.Commits = [Commit("a2", "base")];
        for (var i = 0; i < 20; i++)
        {
            await rig.ScanAsync(rig.Workspace, Sha("a2"), "feature/x");
            rig.Hydrator.RefsMayHaveMoved(rig.Ctx.WorkspaceRepositoryId);
            await rig.Cache.RequestRefreshAsync(rig.Workspace);
        }

        await Wait.UntilAsync(() => !rig.Hydrator.HasWaitingEvents);
        release.SetResult(new object());
        await rig.SettleAsync();

        Assert.Equal(["a2"], await rig.SubjectsAsync(rig.Workspace));
        Assert.Equal(Sha("a2"), (await rig.RowAsync(rig.Workspace)).TipSha);
        Assert.Equal(2, rig.WorkspaceCheckout.Requests.Count);
        Assert.Equal(2, (await rig.RowAsync(rig.Workspace)).Generation);
    }

    // ---------------------------------------------------------------- a late answer

    [Fact]
    public async Task An_answer_that_comes_after_the_context_was_removed_is_dropped()
    {
        await using var rig = await CreateAsync();
        var feature = await rig.AddFeatureAsync("gone");
        rig.WorkspaceCheckout.Commits = [Commit("kept", "base")];
        await rig.OpenAsync(rig.Workspace);
        var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Checkout("gone").Commits = [Commit("late", "base")];
        rig.Checkout("gone").Branch = "gone";
        rig.Checkout("gone").Override = (request, _) =>
        {
            reading.TrySetResult();
            return release.Task.ContinueWith(_ => (object)rig.Checkout("gone").Answer(request), TaskScheduler.Default);
        };
        await rig.Cache.EnsureWatchedAsync(feature);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using (var db = await rig.OpenDbAsync())
        {
            await BranchHistoryRows.DeleteAsync(db, h => h.WorkspaceFeatureContextId == feature.Value, CancellationToken.None);
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == feature.Value).ExecuteDeleteAsync();
        }

        lock (rig.Changes)
            rig.Changes.Clear();
        release.SetResult(new object());
        await rig.SettleAsync();

        await using var read = await rig.OpenDbAsync();
        Assert.Equal(rig.Workspace.Value, (await read.WorkspaceGitContextBranchHistories.AsNoTracking().SingleAsync()).WorkspaceFeatureContextId);
        Assert.Equal(["kept"], await read.WorkspaceGitContextCommits.Select(c => c.Subject).ToListAsync());
        Assert.Empty(rig.Changes);
    }

    [Fact]
    public async Task An_answer_for_a_row_that_was_deleted_and_created_again_is_dropped()
    {
        await using var rig = await OpenedAsync();
        var target = await rig.Store.LoadTargetAsync(new BranchHistoryKey(rig.Workspace.Value, rig.Ctx.WorkspaceRepositoryId), CancellationToken.None);
        await using (var db = await rig.OpenDbAsync())
            await BranchHistoryRows.DeleteAsync(db, h => h.Id == target!.HistoryId, CancellationToken.None);
        await rig.OpenAsync(rig.Workspace);

        rig.WorkspaceCheckout.Commits = [Commit("late", "base")];
        var request = target!.RequestFor("feature/x");
        var late = rig.WorkspaceCheckout.Answer(request);
        Assert.Null(await rig.Store.PublishAsync(target, new BranchHistoryAnswer(request, late, late.Commits), CancellationToken.None));

        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));
    }

    // ---------------------------------------------------------------- Worker, pause, restart

    [Fact]
    public async Task Without_a_Worker_the_history_is_stale_and_comes_back_when_the_Worker_does()
    {
        await using var rig = await OpenedAsync();
        rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        rig.WorkspaceCheckout.Commits = [Commit("c", "b"), .. rig.WorkspaceCheckout.Commits];
        await rig.OpenAsync(rig.Workspace);

        Assert.Single(rig.WorkspaceCheckout.Requests);
        Assert.Equal((BranchHistoryState.Stale, 1L), ((await rig.RowAsync(rig.Workspace)).State, (await rig.RowAsync(rig.Workspace)).Generation));
        Assert.Equal(["a", "b"], await rig.SubjectsAsync(rig.Workspace));

        rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        rig.Ctx.Resolve<WorkerConnectionTracker>().OnWorkerConnected("worker-1");
        await rig.SettleAsync();

        Assert.Equal(["a", "b", "c"], await rig.SubjectsAsync(rig.Workspace));
        Assert.Equal(BranchHistoryState.Ready, (await rig.RowAsync(rig.Workspace)).State);
    }

    [Fact]
    public async Task A_history_the_old_Worker_did_not_answer_is_read_when_another_one_takes_over()
    {
        await using var rig = await OpenedAsync();
        var connection = rig.Ctx.Resolve<WorkerConnectionTracker>();
        connection.OnWorkerConnected("old");
        await rig.SettleAsync();
        rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        rig.WorkspaceCheckout.Commits = [Commit("c", "b"), .. rig.WorkspaceCheckout.Commits];
        await rig.OpenAsync(rig.Workspace);
        Assert.Equal(BranchHistoryState.Stale, (await rig.RowAsync(rig.Workspace)).State);

        rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        connection.OnWorkerConnected("new");
        connection.OnWorkerDisconnected("old");
        await rig.SettleAsync();

        Assert.Equal(BranchHistoryState.Ready, (await rig.RowAsync(rig.Workspace)).State);
        Assert.Equal(["a", "b", "c"], await rig.SubjectsAsync(rig.Workspace));
    }

    [Fact]
    public async Task While_GrayMoon_creates_or_removes_the_folders_nothing_is_read_and_afterwards_it_is()
    {
        await using var rig = await OpenedAsync();
        rig.WorkspaceCheckout.Commits = [Commit("c", "b"), .. rig.WorkspaceCheckout.Commits];
        using (rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(rig.Ctx.WorkspaceId, rig.Workspace.Value))
        {
            rig.Hydrator.RefsMayHaveMoved(rig.Ctx.WorkspaceRepositoryId);
            await rig.SettleAsync();
            Assert.Single(rig.WorkspaceCheckout.Requests);
        }

        await rig.SettleAsync();
        Assert.Equal(["a", "b", "c"], await rig.SubjectsAsync(rig.Workspace));
    }

    [Fact]
    public async Task A_row_left_loading_by_a_stopped_App_is_stale_after_the_start_and_is_read_when_the_Worker_connects()
    {
        await using var rig = await CreateAsync(start: false);
        rig.WorkspaceCheckout.Commits = [Commit("a", "base")];
        await rig.Store.EnsureViewedAsync(rig.Workspace.Value, CancellationToken.None);
        await rig.SetRowAsync(rig.Workspace, row => row.State = BranchHistoryState.Loading);

        await rig.Hydrator.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => rig.RowAsync(rig.Workspace).GetAwaiter().GetResult().State != BranchHistoryState.Loading);
        Assert.Equal(BranchHistoryState.Stale, (await rig.RowAsync(rig.Workspace)).State);
        Assert.Empty(rig.WorkspaceCheckout.Requests);

        rig.Ctx.Resolve<WorkerConnectionTracker>().OnWorkerConnected("worker-1");
        await Wait.UntilAsync(() => rig.RowAsync(rig.Workspace).GetAwaiter().GetResult().State == BranchHistoryState.Ready);
        Assert.Equal(["a"], await rig.SubjectsAsync(rig.Workspace));
    }

    [Fact]
    public async Task At_the_start_histories_nobody_looks_at_and_those_without_an_owner_go_and_the_others_stay()
    {
        await using var rig = await CreateAsync(start: false);
        var expired = await rig.AddFeatureAsync("expired");
        var orphan = await rig.AddFeatureAsync("orphan");
        var kept = await rig.AddFeatureAsync("kept");
        await using (var db = await rig.OpenDbAsync())
        {
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            var now = rig.Clock.GetUtcNow().UtcDateTime;
            foreach (var (context, viewed) in new[] { (expired, now.AddDays(-91)), (orphan, now), (kept, now.AddDays(-89)) })
            {
                db.WorkspaceGitContextCommits.Add(new WorkspaceGitContextCommit
                {
                    Sha = Sha("a"),
                    History = new WorkspaceGitContextBranchHistory { WorkspaceFeatureContextId = context.Value, WorkspaceRepositoryId = rig.Ctx.WorkspaceRepositoryId, LastViewedAtUtc = viewed },
                    Files = [new WorkspaceGitContextCommitFile { Path = "a.cs" }],
                });
            }

            await db.SaveChangesAsync();
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == orphan.Value).ExecuteDeleteAsync();
        }

        Assert.Equal((1, 1), await rig.Store.DeleteUnusedAsync(CancellationToken.None));

        await using var read = await rig.OpenDbAsync();
        Assert.Equal([kept.Value], await read.WorkspaceGitContextBranchHistories.Select(h => h.WorkspaceFeatureContextId).ToListAsync());
        Assert.Equal(1, await read.WorkspaceGitContextCommits.CountAsync());
        Assert.Equal(1, await read.WorkspaceGitContextCommitFiles.CountAsync());
    }

    [Fact]
    public async Task A_stopped_hydrator_leaves_no_handler_behind()
    {
        await using var rig = await OpenedAsync();
        var tracker = rig.Ctx.Resolve<WorkerConnectionTracker>();
        Assert.Equal(1, tracker.StateChangedHandlerCount);

        await rig.Hydrator.StopAsync(CancellationToken.None);
        Assert.Equal(0, tracker.StateChangedHandlerCount);
        await rig.ScanAsync(rig.Workspace, Sha("other"), "feature/x");
        Assert.True(rig.Hydrator.WhenIdleAsync().IsCompleted);
    }
}
