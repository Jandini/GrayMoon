using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// External-worktree cleanup disk facts (exists / dirty) come from the Worker's InspectWorktree
/// command, never from App-side disk access, so behaviour is identical whether the App runs next
/// to the developer's disk or in a Docker container (A2).
/// </summary>
public sealed class ExternalWorktreeCleanupTests
{
    private static object CleanInspectWorktree(bool exists = true, bool? isDirty = false) => new
    {
        exists,
        isDirty,
    };

    [Fact]
    public async Task Analyze_reports_dirty_from_Worker_InspectWorktree_response()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree(exists: true, isDirty: true));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();
        var plan = await ops.AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath);

        Assert.True(plan.Success, plan.Error);
        Assert.True(plan.WorktreeExists);
        Assert.True(plan.IsDirty);
        Assert.False(plan.WorktreeStatusUnknown);
        Assert.True(plan.RequiresForce);
        Assert.False(plan.CanRemoveNormally);
    }

    [Fact]
    public async Task Analyze_marks_disk_state_Unknown_when_Worker_is_disconnected()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.IsWorkerConnected = false;

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();
        var plan = await ops.AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath);

        Assert.True(plan.Success, plan.Error);
        Assert.True(plan.WorktreeStatusUnknown);
    }

    [Fact]
    public async Task Remove_non_forced_still_works_when_old_Worker_does_not_support_InspectWorktree()
    {
        // Regression guard R-A2a/R-A2b: an old Worker answers "Unknown command" for InspectWorktree.
        // Non-forced external-worktree cleanup must keep working exactly as before (Git itself
        // refuses to remove a dirty worktree without --force).
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.Respond(
            WorkerHubMethods.InspectWorktree,
            data: null,
            success: false,
            error: "Unknown command: InspectWorktree");
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();
        var result = await ops.RemoveExternalWorktreeAsync(
            ctx.WorkspaceId,
            ctx.WorkspaceRepositoryId,
            worktreePath,
            new ExternalWorktreeCleanupOptions { AllowForceRemoveDirty = false });

        Assert.True(result.Success, result.Error);
        Assert.Contains(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
    }

    [Fact]
    public async Task A_forced_removal_discards_only_the_changes_the_person_saw()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, isDirty = true, headSha = "seen-commit", workingTreeFingerprint = "seen" });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();

        var plan = await ops.AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath);
        Assert.Equal(("seen", "seen-commit"), (plan.WorkingTreeFingerprint, plan.HeadCommit));
        Assert.True(Json(ctx, WorkerHubMethods.InspectWorktree).GetProperty("includeWorkingTreeFingerprint").GetBoolean());

        // A file was added after the person looked. What the removal reads itself is not what the person agreed to.
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, isDirty = true, headSha = "newer-commit", workingTreeFingerprint = "with one more file" });
        await ops.RemoveExternalWorktreeAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath,
            new ExternalWorktreeCleanupOptions { AllowForceRemoveDirty = true, ReviewedWorkingTreeFingerprint = plan.WorkingTreeFingerprint, ReviewedHeadCommit = plan.HeadCommit });

        var removal = Json(ctx, WorkerHubMethods.RemoveGitWorktree);
        Assert.True(removal.GetProperty("force").GetBoolean());
        Assert.Equal("seen", removal.GetProperty("expectedWorkingTreeFingerprint").GetString());
        Assert.Equal("seen-commit", removal.GetProperty("expectedHeadSha").GetString());
    }

    /// <summary>The plan has the changes of the same inspection as the fingerprint, and "not known" (null) from a Worker that does not name them.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_plan_names_the_changes_that_its_fingerprint_stands_for(bool isNamed)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var uncommitted = isNamed ? new { pathCount = 3, entries = new object[] { new { path = "old/", kind = "untrackedFolder", fileCount = 2 }, new { path = "a.cs", kind = "renamed", fileCount = 1, oldPath = "b.cs" } } } : null;
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, isDirty = true, headSha = "seen-commit", workingTreeFingerprint = "seen", uncommitted });
        await using var scope = ctx.CreateScope();

        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>()
            .AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, @"C:\gm-test-root\external\stray-worktree");

        Assert.Equal("seen", plan.WorkingTreeFingerprint);
        Assert.Equal(isNamed ? 3 : null, plan.Changes?.PathCount);
        Assert.Equal(isNamed ? [new("old/", "untrackedFolder", 2), new("a.cs", "renamed", 1, "b.cs")] : null, plan.Changes?.Entries);
    }

    /// <summary>As in Remove Feature: without a changed file there is still something to lose, and only the consent for it removes the folder.</summary>
    [Fact]
    public async Task An_unfinished_merge_or_rebase_without_a_changed_file_needs_the_consent()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            isRegistered = true, exists = true, isDirty = false, hasOperationInProgress = true, headSha = "seen-commit", workingTreeFingerprint = "seen", uncommitted = new { pathCount = 0, entries = Array.Empty<object>() },
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();

        var plan = await ops.AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath);
        Assert.Equal((false, true, true, false, null, 0), (plan.IsDirty, plan.HasOperationInProgress, plan.RequiresForce, plan.CanRemoveNormally, plan.DiscardUnavailableReason, plan.Changes?.PathCount));

        Assert.False((await ops.RemoveExternalWorktreeAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath, new ExternalWorktreeCleanupOptions())).Success);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
        var result = await ops.RemoveExternalWorktreeAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath,
            new ExternalWorktreeCleanupOptions { AllowForceRemoveDirty = true, ReviewedWorkingTreeFingerprint = plan.WorkingTreeFingerprint, ReviewedHeadCommit = plan.HeadCommit });

        Assert.True(result.Success, result.Error);
        var removal = Json(ctx, WorkerHubMethods.RemoveGitWorktree);
        Assert.Equal((true, "seen", "seen-commit"), (removal.GetProperty("force").GetBoolean(), removal.GetProperty("expectedWorkingTreeFingerprint").GetString(), removal.GetProperty("expectedHeadSha").GetString()));
    }

    /// <summary>The review could not read it. When the removal can, and finds changes nobody saw, it does not remove either.</summary>
    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, "uncommitted changes")]
    [InlineData(false, true, "an unfinished merge, rebase, revert or bisect")]
    public async Task A_worktree_that_could_not_be_checked_is_never_removed_with_force(bool isDirtyByNow, bool isMergingByNow, string? found)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new { success = true, worktrees = new[] { new { worktreePath, branchName = "old", headSha = "a-commit" } } });
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, data: null, success: false, error: "timed out");
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, data: null, success: false, error: "contains modified or untracked files");
        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();

        var plan = await ops.AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath);
        Assert.Equal((true, true, false, false), (plan.WorktreeStatusUnknown, plan.WorktreeExists, plan.IsDirty, plan.RequiresForce));
        if (found is not null)
            ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = true, exists = true, isDirty = isDirtyByNow, hasOperationInProgress = isMergingByNow, headSha = "a-commit", workingTreeFingerprint = "unseen" });
        var result = await ops.RemoveExternalWorktreeAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath,
            new ExternalWorktreeCleanupOptions { ReviewedWorkingTreeFingerprint = plan.WorkingTreeFingerprint, ReviewedHeadCommit = plan.HeadCommit });

        Assert.False(result.Success);
        if (found is not null)
        {
            Assert.Equal($"The worktree has {found} now, so nothing was removed. Open the question again to see what a removal would delete.", result.Error);
            Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
        }
        else
            Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree).Args).GetProperty("force").GetBoolean());
    }

    /// <summary>Git lists the worktree and its folder is gone (this is what the Worker answers then). Only the entry is removed, so nothing speaks of a folder.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_worktree_whose_folder_is_gone_can_be_removed_and_is_not_said_to_exist(bool isInspected)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new { success = true, worktrees = new[] { new { worktreePath, branchName = "old", isPrunable = true } } });
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, isInspected ? new { isRegistered = true, exists = false, isFinished = false } : null, success: isInspected, error: isInspected ? null : "timed out");
        await using var scope = ctx.CreateScope();

        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>()
            .AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath);

        Assert.Equal(("old", false, true, true, false), (plan.BranchName, plan.WorktreeExists, plan.IsFolderGone, plan.CanRemoveNormally, plan.RequiresForce));
    }

    [Fact]
    public async Task The_rest_of_an_earlier_removal_is_removed_without_force()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = false, exists = true, isRemovalLeftover = true });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();

        var result = await ops.RemoveExternalWorktreeAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath, new ExternalWorktreeCleanupOptions());

        Assert.True(result.Success, result.Error);
        Assert.False(Json(ctx, WorkerHubMethods.RemoveGitWorktree).GetProperty("force").GetBoolean());
    }

    private const string LookAndDelete = "Look at the folder and delete it yourself if you no longer need it.";

    [Theory]
    [InlineData("the changes could not be read")]
    [InlineData("the person never saw them")]
    [InlineData("the person never saw the commit")]
    [InlineData("the folder is no worktree any more")]
    [InlineData("the folder could not be inspected")]
    public async Task Without_changes_a_person_saw_nothing_is_forced(string why)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        const string unreadable = "'notes.txt' could not be read.";
        if (why == "the changes could not be read")
            ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, isDirty = true, error = unreadable });
        else if (why.StartsWith("the person never saw", StringComparison.Ordinal))
            ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, isDirty = true, headSha = "a-commit", workingTreeFingerprint = "unseen" });
        else if (why == "the folder is no worktree any more")
            ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = false, exists = true, isDirty = true, headSha = "a-commit", workingTreeFingerprint = "of-another-repository" });
        else
            ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, _ => throw new InvalidOperationException("no list"));
        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();

        var plan = await ops.AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath);
        if (why == "the changes could not be read")
            Assert.Contains(unreadable, plan.DiscardUnavailableReason);
        if (why == "the folder is no worktree any more")
            Assert.Equal((false, "This folder is no longer connected to its repository, so GrayMoon cannot tell whether it holds work. " + LookAndDelete), (plan.Success, plan.Error));
        if (why == "the folder could not be inspected")
            Assert.Equal((false, "This folder could not be inspected, so GrayMoon cannot tell whether it holds work. no list. " + LookAndDelete), (plan.Success, plan.Error));
        var result = await ops.RemoveExternalWorktreeAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath,
            new ExternalWorktreeCleanupOptions { AllowForceRemoveDirty = true, ReviewedWorkingTreeFingerprint = why == "the person never saw the commit" ? "unseen" : null });

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
    }

    private static System.Text.Json.JsonElement Json(SyncStateTestContext ctx, string command) =>
        System.Text.Json.JsonSerializer.SerializeToElement(ctx.WorkerBridge.Calls.Last(c => c.Command == command).Args);

    [Theory]
    [InlineData("The operation timed out.")]
    [InlineData("Unknown command: InspectWorktree")]
    public async Task A_reviewed_consent_removes_nothing_when_the_worktree_cannot_be_checked_any_more(string error)
    {
        // Regression guard R-A2a/R-A2b: an explicit force/discard request cannot be honored when the
        // Worker cannot confirm the worktree is actually dirty, so it is refused instead of blindly force-removing.
        await using var ctx = await SyncStateTestContext.CreateAsync();
        const string worktreePath = @"C:\gm-test-root\external\stray-worktree";
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, isDirty = true, headSha = "seen-commit", workingTreeFingerprint = "seen" });
        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceExternalWorktreeOperations>();
        var plan = await ops.AnalyzeExternalWorktreeCleanupAsync(ctx.WorkspaceId, ctx.WorkspaceRepositoryId, worktreePath);
        Assert.Equal((true, "seen", "seen-commit"), (plan.RequiresForce, plan.WorkingTreeFingerprint, plan.HeadCommit));

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, data: null, success: false, error: error);
        var result = await ops.RemoveExternalWorktreeAsync(
            ctx.WorkspaceId,
            ctx.WorkspaceRepositoryId,
            worktreePath,
            new ExternalWorktreeCleanupOptions { AllowForceRemoveDirty = true, ReviewedWorkingTreeFingerprint = plan.WorkingTreeFingerprint, ReviewedHeadCommit = plan.HeadCommit });

        Assert.Equal((false, "The worktree could not be checked, so nothing was removed."), (result.Success, result.Error));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
    }
}
