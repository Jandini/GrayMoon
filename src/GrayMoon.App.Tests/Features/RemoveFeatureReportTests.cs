using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// D2: Remove Feature must report exactly what was removed and what was not, per repository, and
/// must never let a local branch delete failure only reach the log. Also covers the new `Removing`
/// / `Removed` row states and the Git Changes monitoring pause/resume around a Remove.
/// </summary>
public sealed class RemoveFeatureReportTests
{
    private static object CleanInspectWorktree() => new
    {
        exists = true,
        isDirty = false,
        hasUpstream = true,
        aheadOfUpstream = 0,
        aheadOfDefault = 0,
        branch = "feat-refresh",
        featureBranchExists = true,
        featureBranchAheadOfDefault = 0,
        featureBranchHasUpstream = true,
        featureBranchAheadOfUpstream = 0,
    };

    [Fact]
    public async Task Branch_delete_failure_without_force_is_reported_as_kept_not_only_logged()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        // The Worker says why it kept the branch (failureKind) and which commit it is on; the text is for people.
        ctx.WorkerBridge.Respond(
            "DeleteBranch",
            data: new { success = false, errorMessage = "error: The branch 'feat-refresh' is not fully merged.", failureKind = "NotFullyMerged", branchSha = "1111111111111111111111111111111111111111" },
            success: false,
            error: "error: The branch 'feat-refresh' is not fully merged.");

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true });

        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.RemoveFeatureReport);
        var repo = Assert.Single(result.RemoveFeatureReport!);
        Assert.True(repo.WorktreeRemoved);
        Assert.Equal(RemoveFeatureBranchOutcome.KeptUnmerged, repo.BranchOutcome);
        Assert.Contains("not in the default branch", repo.BranchMessage);

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == featureContextId.Value));
    }

    [Fact]
    public async Task Residue_reported_by_Worker_appears_in_the_report()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new
        {
            success = true,
            residueRemaining = true,
            residueFileCount = 2,
            residueSampleFiles = new[] { "build.log" },
            residueMessage = "Some files could not be deleted. They may still be open in another program.",
        });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        var repo = Assert.Single(result.RemoveFeatureReport!);
        Assert.Equal(RemoveFeatureBranchOutcome.Deleted, repo.BranchOutcome);
        Assert.True(repo.ResidueRemaining);
        Assert.Equal(2, repo.ResidueFileCount);
        Assert.Contains("build.log", repo.ResidueSampleFiles!);
        Assert.Contains("could not be deleted", repo.ResidueMessage);
    }

    [Fact]
    public async Task Drifted_repository_reports_the_checked_out_branch_as_kept_and_still_deletes_the_Feature_branch()
    {
        // 09 SB-2: the worktree was switched to "side" instead of its Feature branch. Remove still
        // deletes the Feature branch (same as before); the report must say "side" was kept, not just
        // "removed", so the owner is not left believing the worktree's actual branch was deleted too.
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true,
            isDirty = false,
            branch = "side",
            hasUpstream = true,
            aheadOfUpstream = 0,
            aheadOfDefault = 0,
            featureBranchExists = true,
            featureBranchAheadOfDefault = 1,
            featureBranchHasUpstream = false,
            featureBranchAheadOfUpstream = (int?)null,
        });
        // No details were reviewed: the branch the worktree was on comes from the inventory the Worker read to remove it.
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true, branch = "side", headSha = "2222222222222222222222222222222222222222" });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        var repo = Assert.Single(result.RemoveFeatureReport!);
        Assert.True(repo.WorktreeRemoved);
        Assert.Equal(RemoveFeatureBranchOutcome.Deleted, repo.BranchOutcome);
        Assert.Equal("side", repo.KeptBranchName);
        Assert.Contains(
            ctx.WorkerBridge.Calls,
            c => c.Command == "DeleteBranch" && c.Args.GetType().GetProperty("branchName")!.GetValue(c.Args) as string == "feat-refresh");
    }

    [Fact]
    public async Task One_of_three_repos_failing_leaves_the_other_two_Removed_and_the_Feature_NeedsRepair()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureWithThreeReposAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, args =>
        {
            var path = GetWorktreePath(args);
            if (path.EndsWith("graymoon-web", StringComparison.Ordinal))
                return new WorkerCommandResponse(false, new { success = false, failureKind = "AccessDenied", errorMessage = "Permission denied on graymoon-web" }, "Permission denied on graymoon-web");
            return new WorkerCommandResponse(true, new { success = true }, null);
        });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.False(result.Success);
        Assert.Contains("Permission denied", result.Error);

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == "feat-refresh" && f.WorkspaceId == ctx.WorkspaceId);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);

        var rows = await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(2, rows.Count(r => r.State == WorkspaceFeatureRepositoryState.Removed));
        var failedRow = Assert.Single(rows, r => r.State == WorkspaceFeatureRepositoryState.Ready);
        Assert.False(string.IsNullOrWhiteSpace(failedRow.LastError));
        Assert.Contains("Permission denied", failedRow.LastError);
    }

    [Fact]
    public async Task Second_Remove_skips_an_already_Removed_row_and_issues_zero_Worker_calls_for_it()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);

        string removedWorktreePath;
        await using (var scope = ctx.CreateScope())
        {
            var seedDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await seedDb.WorkspaceFeatureRepositories
                .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
                .OrderBy(r => r.WorkspaceFeatureRepositoryId)
                .ToListAsync();
            var alreadyRemoved = rows[0];
            alreadyRemoved.State = WorkspaceFeatureRepositoryState.Removed;
            removedWorktreePath = alreadyRemoved.WorktreePath;
            await seedDb.SaveChangesAsync();
        }

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope2 = ctx.CreateScope();
        var ops = scope2.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();

        var plan = await ops.AnalyzeRemoveFeatureAsync(featureContextId);
        Assert.True(plan.Success, plan.Error);
        Assert.Single(plan.Repositories);

        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        // The report names every repository of the Feature, also the one an earlier removal already removed.
        Assert.Equal(2, result.RemoveFeatureReport!.Count);
        Assert.All(result.RemoveFeatureReport!, r => Assert.True(r.WorktreeRemoved));
        Assert.DoesNotContain(
            ctx.WorkerBridge.Calls,
            c => c.Command == WorkerHubMethods.RemoveGitWorktree && GetWorktreePath(c.Args) == removedWorktreePath);
        Assert.Equal(1, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.RemoveGitWorktree));
        Assert.Equal(1, ctx.WorkerBridge.Calls.Count(c => c.Command == "DeleteBranch"));

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == featureContextId.Value));
        Assert.False(await db.WorkspaceFeatureRepositories.AnyAsync(r => r.WorkspaceFeatureContextId == featureContextId.Value));
    }

    [Fact]
    public async Task Workspace_monitoring_is_not_paused_while_a_Feature_is_removed()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        var specialContextId = await ctx.GetSpecialContextIdAsync();

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var pause = scope.ServiceProvider.GetRequiredService<IWorkspaceGitChangesMonitoringPause>();

        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        // The pause is released once Remove finishes; Remove never pauses the special Workspace context.
        Assert.False(pause.IsPaused(featureContextId.Value));
        Assert.False(pause.IsPaused(specialContextId.Value));
    }

    [Fact]
    public async Task Locked_worktree_reported_by_InspectWorktree_appears_in_the_plan()
    {
        // D5: a locked worktree (git worktree lock) is explained in the plan rather than only
        // surfacing as a raw Git error from a later remove attempt.
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true,
            isLocked = true,
            lockReason = "testing",
            isDirty = false,
            branch = "feat-refresh",
            hasUpstream = true,
            aheadOfUpstream = 0,
            aheadOfDefault = 0,
            featureBranchExists = true,
            featureBranchAheadOfDefault = 0,
            featureBranchHasUpstream = true,
            featureBranchAheadOfUpstream = 0,
        });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var plan = await ops.AnalyzeRemoveFeatureAsync(featureContextId);

        Assert.True(plan.Success, plan.Error);
        var repo = Assert.Single(plan.Repositories);
        Assert.True(repo.IsLocked);
        Assert.Equal("testing", repo.LockReason);
        Assert.False(plan.IsAutomaticallySafe);
    }

    [Fact]
    public async Task Old_worker_InspectWorktree_response_without_isLocked_field_is_not_locked()
    {
        // D5: an old Worker's response shape has no isLocked/lockReason fields at all; this must
        // deserialize to "not locked" rather than throwing or being treated as locked.
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var plan = await ops.AnalyzeRemoveFeatureAsync(featureContextId);

        Assert.True(plan.Success, plan.Error);
        var repo = Assert.Single(plan.Repositories);
        Assert.False(repo.IsLocked);
        Assert.Null(repo.LockReason);
    }

    [Fact]
    public async Task RemoveFeatureAsync_forwards_AllowUnlockWorktrees_as_unlock_on_the_RemoveGitWorktree_command()
    {
        // D5: the App never unlocks a worktree itself (it never touches the developer's disk); it
        // only forwards the user's consent to the Worker, which runs git worktree unlock.
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true,
            isLocked = true,
            lockReason = "testing",
            isDirty = false,
            branch = "feat-refresh",
            hasUpstream = true,
            aheadOfUpstream = 0,
            aheadOfDefault = 0,
            featureBranchExists = true,
            featureBranchAheadOfDefault = 0,
            featureBranchHasUpstream = true,
            featureBranchAheadOfUpstream = 0,
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        // Unlock is a consent for the lock the user saw: it is given with the reviewed details that showed it.
        var plan = await ops.AnalyzeRemoveFeatureAsync(featureContextId);
        Assert.True(Assert.Single(plan.Repositories).IsLocked);
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowUnlockWorktrees = true, AnalyzedPlan = plan });

        Assert.True(result.Success, result.Error);
        var call = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
        var unlockProp = call.Args.GetType().GetProperty("unlock");
        Assert.NotNull(unlockProp);
        Assert.Equal(true, unlockProp!.GetValue(call.Args));
    }

    [Fact]
    public async Task Failed_remove_restarts_the_Feature_context_monitoring()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(
            WorkerHubMethods.RemoveGitWorktree,
            data: null,
            success: false,
            error: "Permission denied");

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var pause = scope.ServiceProvider.GetRequiredService<IWorkspaceGitChangesMonitoringPause>();

        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.False(result.Success);
        // Even though Remove failed, the pause (held in a `using`) is released so the sweep resumes.
        Assert.False(pause.IsPaused(featureContextId.Value));
        Assert.Equal(
            [(ctx.WorkspaceId, featureContextId.Value, GitChangesAuditReason.PauseEnded)],
            ctx.Resolve<RecordingAuditScheduler>().Requests);
    }

    /// <summary>
    /// The end of the pause asks for the audit, so the pause has to last until the Feature's rows are gone: an audit
    /// in between read a context that was being deleted and logged a warning.
    /// </summary>
    [Fact]
    public async Task Successful_remove_asks_for_the_audit_only_after_the_context_is_gone()
    {
        var contextExistedAtRequest = new List<bool>();
        SyncStateTestContext? started = null;
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync(services =>
            services.AddSingleton<IGitChangesAuditScheduler>(new CallbackAuditScheduler(contextId =>
            {
                using var scope = started!.CreateScope();
                contextExistedAtRequest.Add(scope.ServiceProvider.GetRequiredService<AppDbContext>()
                    .WorkspaceFeatureContexts.Any(c => c.WorkspaceFeatureContextId == contextId));
            })));
        started = ctx;
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        Assert.Equal([false], contextExistedAtRequest);
    }

    private sealed class CallbackAuditScheduler(Action<int> onRequest) : IGitChangesAuditScheduler
    {
        public void Request(int workspaceId, WorkspaceFeatureContextId contextId, GitChangesAuditReason reason) => onRequest(contextId.Value);
    }

    // ---- Leftover folders: marked pending deletion, cleaned up later -----------------------------

    private const string ManagedStorageRoot = @"C:\Users\test\.graymoon\test-ws\features";

    private static object ResidueLeft() => new
    {
        success = true,
        residueRemaining = true,
        residueFileCount = 1,
        residueMessage = "Some files could not be deleted. They may still be open in another program.",
    };

    [Fact]
    public async Task Leftover_files_mark_the_Feature_folder_pending_deletion_and_the_remove_succeeds()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        await SetManagedStorageRootAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, ResidueLeft());
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, new { outcome = "PendingDeletion", remainingFileCount = 1 });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        Assert.Equal($@"{ManagedStorageRoot}\feat-refresh", result.RemoveFeaturePendingDeletionFolder);

        var call = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CleanupFeatureFolder);
        Assert.Equal(ManagedStorageRoot, GetArg(call.Args, "featureStorageRoot"));
        Assert.Equal($@"{ManagedStorageRoot}\feat-refresh", GetArg(call.Args, "featureRootPath"));
        Assert.Equal("feat-refresh", GetArg(call.Args, "featureName"));
        Assert.Equal(false, GetArg(call.Args, "onlyIfMarked"));

        // The Feature itself is gone; only its folder waits for the background cleanup.
        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.WorkspaceFeatures.AnyAsync(f => f.Name == "feat-refresh" && f.WorkspaceId == ctx.WorkspaceId));
    }

    [Fact]
    public async Task Leftover_files_the_Worker_could_delete_after_all_leave_no_pending_folder()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        await SetManagedStorageRootAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, ResidueLeft());
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, new { outcome = "Removed" });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        Assert.Null(result.RemoveFeaturePendingDeletionFolder);
    }

    [Fact]
    public async Task A_Worker_problem_during_folder_cleanup_never_fails_the_remove()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        await SetManagedStorageRootAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, ResidueLeft());
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, data: null, success: false, error: "boom");

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        Assert.Null(result.RemoveFeaturePendingDeletionFolder);
    }

    [Fact]
    public async Task Clean_remove_without_a_workspace_repository_row_still_asks_for_folder_cleanup()
    {
        // No Workspace repository row and no leftovers reported by any worktree: the Feature folder can still hold
        // files outside every worktree (codegraph.json, .codegraph). Without the cleanup the folder stayed and the
        // next Create of the same name failed with FeatureFolderExists.
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        await SetManagedStorageRootAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, new { outcome = "Removed" });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        Assert.Null(result.RemoveFeaturePendingDeletionFolder);

        var call = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CleanupFeatureFolder);
        Assert.Equal(ManagedStorageRoot, GetArg(call.Args, "featureStorageRoot"));
        Assert.Equal($@"{ManagedStorageRoot}\feat-refresh", GetArg(call.Args, "featureRootPath"));
        Assert.Equal(false, GetArg(call.Args, "onlyIfMarked"));

        // The cleanup runs only after every worktree is unregistered.
        var commands = ctx.WorkerBridge.Calls.Select(c => c.Command).ToList();
        Assert.True(commands.LastIndexOf(WorkerHubMethods.RemoveGitWorktree) < commands.IndexOf(WorkerHubMethods.CleanupFeatureFolder));
    }

    [Fact]
    public async Task Failed_remove_keeps_the_Feature_and_never_touches_its_folder()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        await SetManagedStorageRootAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, _ =>
            new WorkerCommandResponse(false, new { success = false, errorMessage = "fatal: validation failed" }, "fatal: validation failed"));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.False(result.Success);
        Assert.Equal("graymoon-api: fatal: validation failed", result.Error);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CleanupFeatureFolder);

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == "feat-refresh" && f.WorkspaceId == ctx.WorkspaceId);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
    }

    [Fact]
    public async Task Create_with_the_name_of_a_folder_still_pending_deletion_fails_with_a_clear_message()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, new { outcome = "PendingDeletion", remainingFileCount = 3 });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.CreateFeatureAsync(ctx.WorkspaceId, "old-feature", WorkspaceFeatureBaseKindApplication.CurrentWorkspace);

        Assert.False(result.Success);
        Assert.Equal("FeatureFolderPendingDeletion", result.Condition);
        Assert.Contains("still being cleaned up", result.Error);
        var call = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CleanupFeatureFolder);
        Assert.Equal(true, GetArg(call.Args, "onlyIfMarked"));
        Assert.Equal($@"{ManagedStorageRoot}\old-feature", GetArg(call.Args, "featureRootPath"));
    }

    [Fact]
    public async Task Create_with_the_name_of_a_folder_that_already_exists_is_refused_before_anything_is_written()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, new { outcome = "Present" });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.CreateFeatureAsync(ctx.WorkspaceId, "taken", WorkspaceFeatureBaseKindApplication.CurrentWorkspace);

        Assert.False(result.Success);
        Assert.Equal("FeatureFolderExists", result.Condition);
        Assert.Contains($@"{ManagedStorageRoot}\taken", result.Error);
        var check = ctx.WorkerBridge.Calls.Last(c => c.Command == WorkerHubMethods.CleanupFeatureFolder);
        Assert.Equal(true, GetArg(check.Args, "checkOnly"));
        Assert.Equal($@"{ManagedStorageRoot}\taken", GetArg(check.Args, "featureRootPath"));

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.WorkspaceFeatures.AnyAsync(f => f.Name == "taken"));
    }

    private static object DirtyInspectWorktree() => new
    {
        exists = true,
        isDirty = true,
        hasUpstream = true,
        aheadOfUpstream = 0,
        aheadOfDefault = 0,
        branch = "feat-refresh",
        featureBranchExists = true,
        featureBranchAheadOfDefault = 0,
        featureBranchHasUpstream = true,
        featureBranchAheadOfUpstream = 0,
    };

    /// <summary>
    /// Review 2026-11-10, finding 18. The user approved discarding what the Remove dialog listed (graymoon-api).
    /// graymoon-web was clean in that analysis and has uncommitted work when the queued removal runs: it must be
    /// skipped with a message, never force-removed. The repository that was shown dirty is still force-removed.
    /// </summary>
    [Fact]
    public async Task Repository_that_became_dirty_after_the_analysis_is_skipped_and_never_force_removed()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);

        int webWrId;
        await using (var seed = ctx.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            webWrId = await seedDb.WorkspaceFeatureRepositories
                .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value
                    && r.WorkspaceRepositoryId != ctx.WorkspaceRepositoryId)
                .Select(r => r.WorkspaceRepositoryId)
                .SingleAsync();
        }

        // What the dialog showed: graymoon-api has uncommitted work, graymoon-web is clean.
        var analyzed = new RemoveFeaturePlan
        {
            Success = true,
            Classification = RemoveFeatureClassification.Active,
            Repositories =
            [
                new RemoveFeatureRepositoryPlan
                {
                    WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
                    RepositoryName = "graymoon-api",
                    WorktreeExists = true,
                    LiveStatusEstablished = true,
                    HasUncommittedChanges = true,
                    WorkingTreeFingerprint = "what-was-shown",
                    HeadCommit = "abc123",
                    FeatureBranchName = "feat-refresh",
                    CheckedOutBranch = "feat-refresh",
                    FeatureBranchAheadOfDefault = 0,
                },
                new RemoveFeatureRepositoryPlan
                {
                    WorkspaceRepositoryId = webWrId,
                    RepositoryName = "graymoon-web",
                    WorktreeExists = true,
                    LiveStatusEstablished = true,
                    FeatureBranchName = "feat-refresh",
                    CheckedOutBranch = "feat-refresh",
                    FeatureBranchAheadOfDefault = 0,
                },
            ],
        };

        // By the time the queued removal runs, both worktrees are dirty. Git refuses the one removed without force.
        const string refusal = "fatal: 'graymoon-web' contains modified or untracked files, use --force to delete it";
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, DirtyInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, args => GetArg(args, "force") is true
            ? new WorkerCommandResponse(true, new { success = true }, null)
            : new WorkerCommandResponse(false, new { success = false, errorMessage = refusal, failureKind = "UncommittedChanges" }, refusal));
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions
            {
                AllowDiscardUncommitted = true,
                AllowForceDeleteLocalBranches = true,
                AnalyzedPlan = analyzed,
            });

        Assert.False(result.Success);
        Assert.Contains("graymoon-web", result.Error);
        Assert.Contains("changed since the check, run Remove again", result.Error);

        // Only the repository the user saw as dirty was removed with force; the other was left to git, which refused.
        var removes = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.RemoveGitWorktree).ToList();
        Assert.Equal(2, removes.Count);
        var forced = Assert.Single(removes, c => GetArg(c.Args, "force") is true);
        Assert.EndsWith("graymoon-api", GetWorktreePath(forced.Args), StringComparison.Ordinal);
        Assert.Equal("what-was-shown", GetArg(forced.Args, "expectedWorkingTreeFingerprint"));
        // The removal asks for no inspection of its own: that was about ten git processes per repository.
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.InspectWorktree);

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == "feat-refresh" && f.WorkspaceId == ctx.WorkspaceId);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        var rows = await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .ToListAsync();
        var webRow = Assert.Single(rows, r => r.WorkspaceRepositoryId == webWrId);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, webRow.State);
        Assert.Contains("changed since the check", webRow.LastError);
        Assert.Equal(
            WorkspaceFeatureRepositoryState.Removed,
            Assert.Single(rows, r => r.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId).State);
    }

    /// <summary>
    /// Finding 18, the race-free half: a repository the analysis showed clean is removed without force even when the
    /// user ticked "discard uncommitted", so git itself refuses if the worktree turns dirty after the re-check.
    /// </summary>
    [Fact]
    public async Task Repository_shown_clean_in_the_analysis_is_removed_without_force_even_when_discard_was_authorized()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            featureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        var remove = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
        Assert.Equal(false, GetArg(remove.Args, "force"));
    }

    private static object? GetArg(object args, string name) => args.GetType().GetProperty(name)?.GetValue(args);

    private static async Task SetManagedStorageRootAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == ctx.WorkspaceId);
        workspace.ManagedFeatureStorageRoot = ManagedStorageRoot;
        await db.SaveChangesAsync();
    }

    private static string GetWorktreePath(object args)
    {
        var prop = args.GetType().GetProperty("worktreePath");
        return (prop?.GetValue(args) as string) ?? "";
    }

    private static async Task<WorkspaceFeatureContextId> SeedRemovableFeatureAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
            Name = "feat-refresh",
            LifecycleState = WorkspaceFeatureLifecycleState.Ready,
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
            WorktreePath = @"C:\gm-test-root\.graymoon\test-ws\features\feat-refresh\graymoon-api",
            State = WorkspaceFeatureRepositoryState.Ready,
            BaseCommitSha = "abc123",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    private static async Task<WorkspaceFeatureContextId> SeedRemovableFeatureWithTwoReposAsync(SyncStateTestContext ctx)
    {
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        await AddExtraRepositoryAsync(ctx, featureContextId, "graymoon-web");
        return featureContextId;
    }

    private static async Task<WorkspaceFeatureContextId> SeedRemovableFeatureWithThreeReposAsync(SyncStateTestContext ctx)
    {
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        await AddExtraRepositoryAsync(ctx, featureContextId, "graymoon-web");
        await AddExtraRepositoryAsync(ctx, featureContextId, "graymoon-cli");
        return featureContextId;
    }

    private static async Task AddExtraRepositoryAsync(
        SyncStateTestContext ctx,
        WorkspaceFeatureContextId featureContextId,
        string repositoryName)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connectorId = await db.Repositories
            .Where(r => r.RepositoryId == ctx.RepositoryId)
            .Select(r => r.ConnectorId)
            .SingleAsync();

        var repo = new Repository
        {
            ConnectorId = connectorId,
            RepositoryName = repositoryName,
            OrgName = "acme",
            Visibility = "Public",
            CloneUrl = $"https://github.com/acme/{repositoryName}.git",
        };
        db.Repositories.Add(repo);
        await db.SaveChangesAsync();

        var link = new WorkspaceRepositoryLink
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = repo.RepositoryId,
            GitVersion = "1.0.0",
            BranchName = "main",
            DefaultBranchName = "main",
            OutgoingCommits = 0,
            IncomingCommits = 0,
            BranchHasUpstream = true,
            SyncStatus = RepoSyncStatus.InSync,
            RepositoryType = ProjectType.Library,
        };
        db.WorkspaceRepositories.Add(link);
        await db.SaveChangesAsync();

        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = featureContextId.Value,
            WorkspaceRepositoryId = link.WorkspaceRepositoryId,
            WorktreePath = $@"C:\gm-test-root\.graymoon\test-ws\features\feat-refresh\{repositoryName}",
            State = WorkspaceFeatureRepositoryState.Ready,
            BaseCommitSha = "def456",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }
}
