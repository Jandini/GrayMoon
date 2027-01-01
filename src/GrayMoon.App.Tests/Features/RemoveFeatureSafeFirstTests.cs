using System.Collections.Concurrent;
using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// Remove Feature, safe first: every repository on its own, nothing forced without a reviewed consent for that
/// repository, each step with its own stored outcome, and a retry that runs only what is not resolved. The Worker
/// is a stand-in that answers per repository; what the real Worker and real git do is held by
/// <c>WorktreeRemovalSafetyTests</c> in the Worker tests.
/// </summary>
[Trait("Category", "Slow")]
public sealed class RemoveFeatureSafeFirstTests
{
    private const string FeatureName = "feat-safe";
    private const string Root = "workspace-root";

    [Fact]
    public async Task Forty_repositories_with_two_blocked_sources_report_37_removed_2_blocked_and_the_root_waiting()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 39, withRoot: true);
        s.Worktree["source-07"] = Scenario.Refused("UncommittedChanges", "fatal: contains modified or untracked files");
        s.Worktree["source-23"] = Scenario.Refused("WorktreeLocked", "The worktree is locked. Lock reason: build.");

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.False(result.Success);
        var outcome = result.Outcome!;
        Assert.Equal(OperationOutcomeStatus.Partial, outcome.Status);
        Assert.Equal(40, outcome.Targets.Count);
        var byStatus = outcome.CountByStatus();
        Assert.Equal(37, byStatus[OperationOutcomeStatus.Succeeded]);
        Assert.Equal(3, byStatus[OperationOutcomeStatus.Blocked]);
        Assert.Equal(OperationReasonCodes.UncommittedChanges, s.Step(outcome, "source-07", RemoveFeatureSteps.Worktree).ReasonCode);
        Assert.Equal(OperationAuthorizations.DiscardUncommittedChanges, s.Step(outcome, "source-07", RemoveFeatureSteps.Worktree).RequiredAuthorization);
        Assert.Equal(OperationReasonCodes.WorktreeLocked, s.Step(outcome, "source-23", RemoveFeatureSteps.Worktree).ReasonCode);
        Assert.Equal(OperationAuthorizations.UnlockWorktree, s.Step(outcome, "source-23", RemoveFeatureSteps.Worktree).RequiredAuthorization);
        Assert.Equal(OperationReasonCodes.WaitingForOtherTargets, s.Step(outcome, Root, RemoveFeatureSteps.Worktree).ReasonCode);

        // The 37 are reported by name, also in a result that is not a success.
        Assert.Equal(37, result.RemoveFeatureReport!.Count);
        Assert.Contains("37 of 40 repositories removed", result.Error, StringComparison.Ordinal);
        Assert.Contains("source-07", result.Error, StringComparison.Ordinal);
        Assert.Contains("source-23", result.Error, StringComparison.Ordinal);
        Assert.Contains(WorkspaceFeatureOperations.RootKeptMessage, result.Error, StringComparison.Ordinal);

        // No live preflight, no force, no unlock, and the root was never asked while repositories are inside it.
        var counts = WorkerCommandCounts.Of(s.Ctx.WorkerBridge);
        counts.AssertNone(WorkerHubMethods.InspectWorktree, WorkerHubMethods.CleanupFeatureFolder, "SyncRepository");
        counts.AssertCount(WorkerHubMethods.RemoveGitWorktree, 39);
        Assert.All(counts.ArgsOf(WorkerHubMethods.RemoveGitWorktree), args =>
        {
            var json = JsonSerializer.SerializeToElement(args);
            Assert.False(json.GetProperty("force").GetBoolean());
            Assert.False(json.GetProperty("unlock").GetBoolean());
            Assert.DoesNotContain(Root, json.GetProperty("worktreePath").GetString(), StringComparison.Ordinal);
        });

        // Durable: the Feature and its rows say the same after the run, from the database alone.
        var rows = await s.ReadRowsAsync();
        Assert.Equal(37, rows.Count(r => r.State == WorkspaceFeatureRepositoryState.Removed));
        Assert.Equal(3, rows.Count(r => r.State == WorkspaceFeatureRepositoryState.Ready));
        Assert.All(rows, r => Assert.False(string.IsNullOrWhiteSpace(r.RemovalOutcomeJson)));
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, await s.ReadFeatureStateAsync());
    }

    [Fact]
    public async Task A_retry_asks_the_Worker_only_for_what_is_not_removed_and_then_finishes_the_Feature()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 5, withRoot: true);
        s.Worktree["source-02"] = Scenario.Refused("UncommittedChanges", "fatal: contains modified or untracked files");
        var first = await s.RemoveAsync(new RemoveFeatureOptions());
        Assert.False(first.Success);
        var before = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).Total;

        // The user committed the work; the same safe request is sent again.
        s.Worktree.Remove("source-02", out _);
        var second = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(second.Success, second.Error);
        var retry = WorkerCommandCounts.Since(s.Ctx.WorkerBridge, before);
        // The source first, the root after it.
        Assert.Equal(
            new[] { s.WorktreePath("source-02"), s.WorktreePath(Root) },
            retry.ArgValues(WorkerHubMethods.RemoveGitWorktree, "worktreePath").ToArray());
        // The report still names all six, and the Feature is gone.
        Assert.Equal(6, second.RemoveFeatureReport!.Count);
        Assert.Equal(OperationOutcomeStatus.Succeeded, second.Outcome!.Status);
        Assert.Empty(await s.ReadRowsAsync());
    }

    [Fact]
    public async Task One_blocked_repository_does_not_stop_the_others_and_nothing_is_retried_with_force()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 4, withRoot: false);
        s.Worktree["source-01"] = Scenario.Refused("UnpreservedCommits", "The checked-out commit 1234567890 is not on any branch or tag.");
        s.Worktree["source-03"] = Scenario.Refused("NestedRepository", "The folder contains another Git repository at 'tmp/x'.");

        var result = await s.RemoveAsync(new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowUnlockWorktrees = true, AllowForceDeleteLocalBranches = true });

        Assert.False(result.Success);
        Assert.Equal(2, result.RemoveFeatureReport!.Count);
        // Consents without reviewed details authorize nothing: every removal is sent once, without force or unlock.
        var counts = WorkerCommandCounts.Of(s.Ctx.WorkerBridge);
        counts.AssertCount(WorkerHubMethods.RemoveGitWorktree, 4);
        Assert.All(counts.ArgsOf(WorkerHubMethods.RemoveGitWorktree), args =>
        {
            Assert.False(JsonSerializer.SerializeToElement(args).GetProperty("force").GetBoolean());
            Assert.False(JsonSerializer.SerializeToElement(args).GetProperty("unlock").GetBoolean());
        });
        Assert.All(counts.ArgsOf("DeleteBranch"), args => Assert.False(JsonSerializer.SerializeToElement(args).GetProperty("force").GetBoolean()));
        var unpreserved = s.Step(result.Outcome!, "source-01", RemoveFeatureSteps.Worktree);
        Assert.Equal(OperationReasonCodes.UnpreservedCommits, unpreserved.ReasonCode);
        Assert.Null(unpreserved.RequiredAuthorization);
        Assert.Equal(OperationReasonCodes.NestedRepository, s.Step(result.Outcome!, "source-03", RemoveFeatureSteps.Worktree).ReasonCode);
    }

    [Fact]
    public async Task A_discard_consent_reaches_only_the_repository_the_reviewed_details_showed_as_changed_and_is_bound_to_its_commit()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        var plan = s.Plan(
            ("source-00", r => r with { HasUncommittedChanges = true, HeadCommit = "aaaa000000000000000000000000000000000000", WorkingTreeFingerprint = "reviewed-changes", IsLocked = true }),
            ("source-01", r => r));

        var result = await s.RemoveAsync(new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowUnlockWorktrees = true, AnalyzedPlan = plan });

        Assert.True(result.Success, result.Error);
        var removals = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.RemoveGitWorktree)
            .Select(a => JsonSerializer.SerializeToElement(a))
            .ToDictionary(a => a.GetProperty("worktreePath").GetString()!);
        var reviewedDirty = removals[s.WorktreePath("source-00")];
        Assert.True(reviewedDirty.GetProperty("force").GetBoolean());
        Assert.True(reviewedDirty.GetProperty("unlock").GetBoolean());
        Assert.Equal("aaaa000000000000000000000000000000000000", reviewedDirty.GetProperty("expectedHeadSha").GetString());
        Assert.Equal("reviewed-changes", reviewedDirty.GetProperty("expectedWorkingTreeFingerprint").GetString());
        var reviewedClean = removals[s.WorktreePath("source-01")];
        Assert.False(reviewedClean.GetProperty("force").GetBoolean());
        Assert.False(reviewedClean.GetProperty("unlock").GetBoolean());
        Assert.Equal(JsonValueKind.Null, reviewedClean.GetProperty("expectedHeadSha").ValueKind);
        Assert.Equal(JsonValueKind.Null, reviewedClean.GetProperty("expectedWorkingTreeFingerprint").ValueKind);
    }

    [Fact]
    public async Task A_discard_consent_for_changes_the_review_could_not_read_forces_nothing()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.Worktree["source-00"] = Scenario.Refused("UncommittedChanges", "fatal: contains modified or untracked files");
        var plan = s.Plan(("source-00", r => r with { HasUncommittedChanges = true, DiscardUnavailableReason = "Its uncommitted changes could not be read. 'notes.txt' is in use." }));

        var result = await s.RemoveAsync(new RemoveFeatureOptions { AllowDiscardUncommitted = true, AnalyzedPlan = plan });

        Assert.False(result.Success);
        Assert.Contains("'notes.txt' is in use, so the folder was kept.", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(WorkspaceFeatureOperations.ChangedSinceCheckMessage, result.Error, StringComparison.Ordinal);
        var removal = JsonSerializer.SerializeToElement(Assert.Single(WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.RemoveGitWorktree)));
        Assert.False(removal.GetProperty("force").GetBoolean());
    }

    [Fact]
    public async Task A_review_that_did_not_read_the_commit_authorizes_no_discard()
    {
        // The plan falls back to the stored commit, which nobody reviewed.
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, isDirty = true, workingTreeFingerprint = "read" });

        await using var scope = s.Ctx.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var plan = await operations.AnalyzeRemoveFeatureAsync(s.FeatureContextId);
        await operations.RemoveFeatureAsync(s.FeatureContextId, new RemoveFeatureOptions { AllowDiscardUncommitted = true, AnalyzedPlan = plan });

        Assert.Contains("commit", Assert.Single(plan.Repositories).DiscardUnavailableReason, StringComparison.Ordinal);
        var removal = JsonSerializer.SerializeToElement(Assert.Single(WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.RemoveGitWorktree)));
        Assert.False(removal.GetProperty("force").GetBoolean());
    }

    /// <summary>The names come from the Worker with the fingerprint. An older one sends none, and that is not "nothing".</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_review_carries_the_changes_the_Worker_names(bool isNamed)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true, isRegistered = true, isDirty = true, headSha = "abc123", stagedCount = 0, unstagedCount = 0, untrackedCount = 1, conflictCount = 0, workingTreeFingerprint = "read",
            uncommitted = isNamed ? new { pathCount = 17, entries = new object[] { new { path = "web-old/", kind = "untrackedFolder", fileCount = 14, oldPath = (string?)null }, new { path = "b.cs", kind = "renamed", fileCount = 1, oldPath = "a.cs" } } } : null,
        });

        await using var scope = s.Ctx.CreateScope();
        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(s.FeatureContextId);

        var row = Assert.Single(plan.Repositories);
        Assert.True(row.HasUncommittedChanges);
        if (!isNamed)
        {
            Assert.Null(row.Changes);
            return;
        }

        Assert.Equal(17, row.Changes!.PathCount);
        Assert.Equal([new UncommittedChange("web-old/", "untrackedFolder", 14), new("b.cs", "renamed", 1, "a.cs")], row.Changes.Entries);
    }

    /// <summary>
    /// Regression (measured 2026-12-26): a repository folder that no .gitignore covers makes git report the live worktree of the
    /// Feature as a repository inside the root. A person was told to move it out, and a consent to discard it was always refused,
    /// because the folder is gone before the root is. The Worker leaves these folders out of the list and of the fingerprint, so
    /// the review and the removal have to name the same ones.
    /// </summary>
    [Fact]
    public async Task The_review_and_the_removal_of_the_root_name_the_same_folders_of_the_Feature()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 3, withRoot: true);
        await using var scope = s.Ctx.CreateScope();

        await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(s.FeatureContextId);
        var reviewed = Folders(WorkerHubMethods.InspectWorktree);
        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(result.Success, result.Error);
        string[] sources = [.. new[] { "source-00", "source-01", "source-02" }.Select(s.WorktreePath)];
        Assert.Equal(sources, reviewed[s.WorktreePath(Root)]!.Order());
        Assert.Equal(reviewed[s.WorktreePath(Root)], Folders(WorkerHubMethods.RemoveGitWorktree)[s.WorktreePath(Root)]);
        Assert.All(sources, path => Assert.Null(reviewed[path]));

        Dictionary<string, List<string>?> Folders(string command) => WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(command)
            .Select(a => JsonSerializer.SerializeToElement(a))
            .Where(a => command != WorkerHubMethods.InspectWorktree || a.TryGetProperty("includeWorkingTreeFingerprint", out _))
            .ToDictionary(
                a => a.GetProperty("worktreePath").GetString()!,
                a => a.TryGetProperty("repositoryFolderPaths", out var paths) && paths.ValueKind == JsonValueKind.Array
                    ? paths.EnumerateArray().Select(p => p.GetString()!).ToList() : null);
    }

    /// <summary>The way out when Repair fails every time: a folder that was not finished is removed with the consent to its changes.</summary>
    [Fact]
    public async Task A_folder_that_was_not_finished_is_removed_with_the_consent_although_its_branch_has_commits()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: true);
        s.Found["source-00"] = () => WorkerCommandCounts.Of(s.Ctx.WorkerBridge).Count(WorkerHubMethods.RemoveGitWorktree) > 0
            ? new { exists = false, isRegistered = false }
            : new
            {
                exists = true, isRegistered = true, isFinished = false, isDirty = true, headSha = "abc123", branch = FeatureName, aheadOfDefault = 2,
                stagedCount = 3, unstagedCount = 0, untrackedCount = 1, conflictCount = 0, workingTreeFingerprint = "read",
                featureBranchExists = true, featureBranchAheadOfDefault = 2, featureBranchSha = "abc123",
            };
        await using var scope = s.Ctx.CreateScope();
        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(s.FeatureContextId);
        Assert.True(plan.Repositories.Single(r => r.RepositoryName == "source-00") is { HasUncommittedChanges: true, CanDiscard: true });

        var result = await s.RemoveAsync(new RemoveFeatureOptions { AllowDiscardUncommitted = true, AnalyzedPlan = plan });

        Assert.True(result.Success, result.Error);
        var removal = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.RemoveGitWorktree).Select(a => JsonSerializer.SerializeToElement(a))
            .Single(a => a.GetProperty("worktreePath").GetString() == s.WorktreePath("source-00"));
        Assert.True(removal.GetProperty("force").GetBoolean());
        Assert.Equal("read", removal.GetProperty("expectedWorkingTreeFingerprint").GetString());
    }

    [Fact]
    public async Task The_review_names_a_folder_that_is_no_worktree_any_more_and_does_not_block_the_removal()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        // Git answers for the folder from whatever repository is around it, or not at all: neither is this repository's state.
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = false, exists = true, error = "fatal: not a git repository" });

        await using var scope = s.Ctx.CreateScope();
        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(s.FeatureContextId);

        var row = Assert.Single(plan.Repositories);
        Assert.Equal((true, true, false, WorkspaceFeatureOperations.UnregisteredFolderMessage), (row.IsUnregisteredFolder, row.WorktreeExists, row.WorktreeStatusUnknown, row.Warning));
        Assert.False(plan.IsAutomaticallySafe);
    }

    [Fact]
    public async Task The_review_says_that_the_rest_of_an_earlier_removal_is_deleted()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = false, exists = true, isRemovalLeftover = true });

        await using var scope = s.Ctx.CreateScope();
        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(s.FeatureContextId);

        var row = Assert.Single(plan.Repositories);
        Assert.Equal((true, true, "Its folder holds only the rest of an earlier removal. GrayMoon deletes it."), (row.IsUnregisteredFolder, row.IsRemovalLeftover, row.Warning));
    }

    [Fact]
    public async Task A_folder_the_Worker_keeps_for_a_reason_of_its_own_shows_that_reason_and_the_others_go_on()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        const string kept = "The folder is not a worktree of the repository any more. Check it, delete it, and run Remove again.";
        s.Worktree["source-00"] = Scenario.Refused("AKindThisAppDoesNotKnow", kept);

        var result = await s.RemoveAsync(new RemoveFeatureOptions { AnalyzedPlan = s.Plan(("source-00", r => r), ("source-01", r => r)) });

        Assert.False(result.Success);
        Assert.Contains(kept, result.Error, StringComparison.Ordinal);
        Assert.Equal(["source-01"], result.RemoveFeatureReport!.Select(r => r.RepositoryName));
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, await s.ReadFeatureStateAsync());
    }

    [Fact]
    public async Task A_folder_that_is_no_longer_connected_to_its_repository_is_kept_with_a_reason_of_its_own()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        const string kept = "This folder is no longer connected to its repository.";
        s.Worktree["source-00"] = Scenario.Refused("DisconnectedFolder", kept);

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.False(result.Success);
        var step = s.Step(result.Outcome!, "source-00", RemoveFeatureSteps.Worktree);
        Assert.Equal((OperationOutcomeStatus.Blocked, "DisconnectedFolder", kept + " Then remove the Feature again."), (step.Status, step.ReasonCode, step.Message));
        Assert.Equal(["source-01"], result.RemoveFeatureReport!.Select(r => r.RepositoryName));
    }

    /// <summary>The Worker says what to do with the folder. That Remove comes next is for the App to say; Roll back uses the same refusals.</summary>
    [Theory]
    [InlineData("NestedRepository", "The folder contains another Git repository at 'x'. Move it out.", "The folder contains another Git repository at 'x'. Move it out. Then remove the Feature again.")]
    [InlineData("OperationInProgress", "A bisect is not finished. Finish or abort it.", "A bisect is not finished. Finish or abort it. Then remove the Feature again.")]
    [InlineData("UnpreservedCommits", "The commit is on no branch. Create a branch for it (git branch <name> abc).", "The commit is on no branch. Create a branch for it (git branch <name> abc). Then remove the Feature again.")]
    [InlineData("DisconnectedFolder", "Api: This folder is not connected. Check it and delete it yourself.", "Api: This folder is not connected. Check it and delete it yourself. Then remove the Feature again.")]
    [InlineData("ChangedSinceReview", "These are other changes. Review the details.", "These are other changes. Review the details, then remove the Feature again.")]
    [InlineData("ChangedSinceReview", "The folder is on another commit.", "The folder is on another commit. Review the details, then remove the Feature again.")]
    [InlineData("WorktreeMoved", "The folder is now at 'web-old'. Move it back.", "The folder is now at 'web-old'. Move it back. Then remove the Feature again.")]
    [InlineData("DriveNotConnected", "The folder is on 'X:', which is not connected. Connect it.", "The folder is on 'X:', which is not connected. Connect it. Then remove the Feature again.")]
    [InlineData("WorktreeUnreadable", "Git cannot read the worktree. To connect it, run 'git worktree repair' in 'C:\\ws\\web'.", "Git cannot read the worktree. To connect it, run 'git worktree repair' in 'C:\\ws\\web'. Then remove the Feature again.")]
    [InlineData("OperationInProgress", "A revert is not finished. If it is only left over, run 'git cherry-pick --quit' in this folder.", "A revert is not finished. If it is only left over, run 'git cherry-pick --quit' in this folder. Then remove the Feature again.")]
    [InlineData("AKindThisAppDoesNotKnow", "Something new is in the way.", "Something new is in the way.")]
    public async Task A_refusal_of_the_Worker_ends_with_the_next_step(string kind, string reason, string said)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        // These come as a plain refusal with a code of their own.
        var isPlainRefusal = kind is "WorktreeMoved" or "DriveNotConnected" or "WorktreeUnreadable";
        s.Worktree["source-00"] = isPlainRefusal
            ? () => new WorkerCommandResponse(false, new { success = false, errorCode = kind, errorMessage = reason, failureKind = "GitRefusal" }, reason)
            : Scenario.Refused(kind, reason);

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        var step = s.Step(result.Outcome!, "source-00", RemoveFeatureSteps.Worktree);
        Assert.Equal(said, step.Message);
        if (isPlainRefusal)
        {
            Assert.Equal((OperationOutcomeStatus.Blocked, kind, null), (step.Status, step.ReasonCode, step.RequiredAuthorization));
            Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, await s.ReadFeatureStateAsync());
        }

        if (kind != "OperationInProgress")
            Assert.DoesNotContain("Discard", JsonSerializer.Serialize(step), StringComparison.Ordinal);
        Assert.Contains(said, result.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// The whole Feature is on a drive that never comes back. Its worktrees are kept until a person has git forget them
    /// ('git worktree remove' for each path, in its main repository); then the Worker finds neither an entry nor a folder, and Remove ends.
    /// </summary>
    [Fact]
    public async Task A_Feature_on_a_drive_that_never_comes_back_can_be_removed_once_git_has_forgotten_its_worktrees()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: true);
        await s.UseManagedStorageRootAsync();
        const string gone = "The worktree is on 'X:', which is not connected. Connect it, or run 'git worktree remove' for it in the main repository if it never comes back.";
        Func<WorkerCommandResponse> notConnected = () =>
            new WorkerCommandResponse(false, new { success = false, errorCode = "DriveNotConnected", errorMessage = gone, failureKind = "GitRefusal" }, gone);
        s.Worktree["source-00"] = s.Worktree["source-01"] = notConnected;

        var refused = await s.RemoveAsync(new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowUnlockWorktrees = true });

        Assert.False(refused.Success);
        Assert.Contains(gone + " Then remove the Feature again.", refused.Error, StringComparison.Ordinal);
        Assert.Equal(3, (await s.ReadRowsAsync()).Count(r => r.State != WorkspaceFeatureRepositoryState.Removed));
        var first = WorkerCommandCounts.Of(s.Ctx.WorkerBridge);
        first.AssertNone("DeleteBranch", WorkerHubMethods.CleanupFeatureFolder);

        // Git has forgotten one of them: only the other one is still in the way.
        Func<WorkerCommandResponse> forgotten = () => new WorkerCommandResponse(true, new { success = true, alreadyRemoved = true }, null);
        s.Worktree["source-00"] = forgotten;
        refused = await s.RemoveAsync(new RemoveFeatureOptions());
        Assert.False(refused.Success);
        Assert.Equal("source-00", Assert.Single(refused.RemoveFeatureReport!).RepositoryName);

        s.Worktree["source-01"] = s.Worktree[Root] = forgotten;
        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(result.Success, result.Error);
        Assert.Equal(3, result.RemoveFeatureReport!.Count);
        Assert.Empty(await s.ReadRowsAsync());
    }

    [Fact]
    public void A_missing_folder_says_that_staged_changes_go_with_the_entry_of_git_when_that_is_removed()
    {
        static string Describe(RemoveFeatureRepositoryPlan plan) => GrayMoon.App.Components.Features.RemoveFeatureModal.DescribeRepository(plan);

        Assert.Equal(
            "Folder is already missing on disk; if Git's entry for it is removed, changes that were staged in it, if there are any, go with the entry",
            Describe(new RemoveFeatureRepositoryPlan { WorktreeExists = false }));
        Assert.DoesNotContain("staged in it", Describe(new RemoveFeatureRepositoryPlan { WorktreeExists = true, LiveStatusEstablished = true }), StringComparison.Ordinal);
        Assert.DoesNotContain("staged in it", Describe(new RemoveFeatureRepositoryPlan { WorktreeStatusUnknown = true }), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unfinished_operation_is_not_called_a_conflict_alone()
    {
        var bisect = new RemoveFeatureRepositoryPlan { WorktreeExists = true, LiveStatusEstablished = true, HasConflicts = true };

        Assert.Contains(
            "Has conflicts or an unfinished merge, rebase, revert or bisect",
            GrayMoon.App.Components.Features.RemoveFeatureModal.DescribeRepository(bisect), StringComparison.Ordinal);
    }

    /// <summary>
    /// The Worker deletes a disconnected folder only when it is named here. A confirmation of an earlier run says nothing about
    /// files somebody wrote into the folder since; what that run left behind carries the Worker's own marker.
    /// </summary>
    [Fact]
    public async Task The_folder_cleanup_names_only_the_worktrees_the_Worker_confirmed_as_removed_in_this_run()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 3, withRoot: false);
        await s.UseManagedStorageRootAsync();
        s.Worktree["source-02"] = Scenario.Refused("UncommittedChanges", "changes");
        Assert.False((await s.RemoveAsync(new RemoveFeatureOptions())).Success);

        s.Worktree.TryRemove("source-02", out _);
        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(result.Success, result.Error);
        var cleanup = JsonSerializer.SerializeToElement(Assert.Single(WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.CleanupFeatureFolder)));
        Assert.Equal(
            [s.WorktreePath("source-02")],
            cleanup.GetProperty("removedWorktreePaths").EnumerateArray().Select(p => p.GetString()!));
    }

    /// <summary>git deletes ignored folders with the root, and the repository folders are ignored there.</summary>
    [Theory]
    [InlineData("unknown content")]
    [InlineData("a worktree again")]
    [InlineData("no answer")]
    public async Task Files_written_into_a_removed_folder_between_two_removals_keep_the_root_until_a_person_looked(string found)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: true);
        await s.UseManagedStorageRootAsync();
        s.Worktree["source-01"] = Scenario.Refused("UncommittedChanges", "changes");
        Assert.False((await s.RemoveAsync(new RemoveFeatureOptions())).Success);

        s.Worktree.Clear();
        s.Found["source-00"] = found switch
        {
            "unknown content" => () => new { isRegistered = false, exists = true, isRemovalLeftover = false },
            "a worktree again" => () => new { isRegistered = true, exists = true },
            _ => () => null,
        };
        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.False(result.Success);
        AssertRootKeptFor(s, result, "source-00", found switch
        {
            "unknown content" => OperationReasonCodes.DisconnectedFolder,
            "a worktree again" => OperationReasonCodes.PrerequisiteNotMet,
            _ => OperationReasonCodes.OutcomeUnknown,
        });
        if (found == "unknown content")
            Assert.Contains("source-00: " + WorkspaceFeatureOperations.UnregisteredFolderMessage, result.Error, StringComparison.Ordinal);
        if (found == "a worktree again")
            Assert.EndsWith("Check it for work you want to keep, then remove that worktree yourself and try again.", result.Error, StringComparison.Ordinal);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, await s.ReadFeatureStateAsync());

        // The person looked at the folder and deleted it.
        s.Found.Clear();
        result = await s.RemoveAsync(new RemoveFeatureOptions());
        Assert.True(result.Success, result.Error);
        var cleanup = JsonSerializer.SerializeToElement(Assert.Single(WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.CleanupFeatureFolder)));
        Assert.Equal([s.WorktreePath(Root)], cleanup.GetProperty("removedWorktreePaths").EnumerateArray().Select(p => p.GetString()!));
    }

    [Fact]
    public async Task Files_written_into_a_removed_folder_before_the_root_goes_keep_the_root_also_in_the_same_run()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: true);
        s.Found["source-01"] = () => new { isRegistered = false, exists = true, isRemovalLeftover = false };

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.False(result.Success);
        Assert.Equal(["source-00", "source-01"], result.RemoveFeatureReport!.Select(r => r.RepositoryName).Order());
        AssertRootKeptFor(s, result, "source-01", OperationReasonCodes.DisconnectedFolder);
    }

    /// <summary>What was in use when it was removed is deleted with the root: it is GrayMoon's own leftover.</summary>
    [Fact]
    public async Task A_leftover_of_an_own_removal_does_not_keep_the_root()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: true);
        s.Found["source-00"] = () => new { isRegistered = false, exists = true, isRemovalLeftover = true, error = "fatal: not a git repository" };

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(result.Success, result.Error);
    }

    /// <summary>The Worker looks at the folders once more directly before git deletes the root with them.</summary>
    [Fact]
    public async Task The_removal_of_the_root_names_the_repository_folders_that_have_to_be_gone()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: true);
        // Not in the root, so it does not go with it, and the Worker refuses such a path.
        await s.MutateRowAsync("source-01", r => r.WorktreePath = @"D:\elsewhere\source-01");
        s.Worktree[Root] = Scenario.Refused("DisconnectedFolder", "source-00: This folder is no longer connected to its repository.");

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.False(result.Success);
        var removals = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.RemoveGitWorktree).Select(a => JsonSerializer.SerializeToElement(a)).ToList();
        Assert.Equal([s.WorktreePath("source-00")], removals[^1].GetProperty("repositoryFolderPaths").EnumerateArray().Select(p => p.GetString()!));
        Assert.All(removals[..^1], r => Assert.Equal(JsonValueKind.Null, r.GetProperty("repositoryFolderPaths").ValueKind));
        var step = s.Step(result.Outcome!, Root, RemoveFeatureSteps.Worktree);
        Assert.Equal((OperationOutcomeStatus.Blocked, OperationReasonCodes.DisconnectedFolder), (step.Status, step.ReasonCode));
        Assert.Contains("source-00", result.Error, StringComparison.Ordinal);
    }

    /// <summary>The Worker answered, so the review says what it found and not that the Worker may be away. No branch is known then.</summary>
    [Fact]
    public async Task The_review_says_why_a_registered_folder_cannot_be_read()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.Found["source-00"] = () => new { isRegistered = true, exists = true, isFinished = false, error = "The folder is empty." };

        await using var scope = s.Ctx.CreateScope();
        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(s.FeatureContextId);

        var row = Assert.Single(plan.Repositories);
        Assert.True(row is { WorktreeStatusUnknown: true, IsOffFeatureBranch: false }, row.ToString());
        Assert.Equal("Its worktree could not be read. The folder is empty.", row.Warning);
        Assert.False(plan.IsAutomaticallySafe);
    }

    private static void AssertRootKeptFor(Scenario s, OperationResult result, string repositoryName, string reason)
    {
        var step = s.Step(result.Outcome!, Root, RemoveFeatureSteps.Worktree);
        Assert.Equal(reason, step.ReasonCode);
        Assert.Contains(repositoryName, step.Message, StringComparison.Ordinal);
        Assert.Contains(repositoryName, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(
            WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.RemoveGitWorktree),
            a => JsonSerializer.SerializeToElement(a).GetProperty("worktreePath").GetString() == s.WorktreePath(Root));
    }

    [Fact]
    public async Task Changes_that_are_not_the_reviewed_ones_keep_their_repository_and_the_others_go_on()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 3, withRoot: false);
        const string changed = "Its uncommitted changes are not the ones that were reviewed, so nothing was discarded.";
        s.Worktree["source-01"] = Scenario.Refused("ChangedSinceReview", changed);
        var dirty = (RemoveFeatureRepositoryPlanSeed r) => r with { HasUncommittedChanges = true, WorkingTreeFingerprint = "reviewed-changes" };

        var result = await s.RemoveAsync(new RemoveFeatureOptions
        {
            AllowDiscardUncommitted = true, AnalyzedPlan = s.Plan(("source-00", dirty), ("source-01", dirty), ("source-02", r => r)),
        });

        Assert.False(result.Success);
        Assert.Contains(changed, result.Error, StringComparison.Ordinal);
        Assert.Equal(["source-00", "source-02"], result.RemoveFeatureReport!.Select(r => r.RepositoryName).Order());
        Assert.Equal(OperationReasonCodes.ChangedSinceReview, s.Step(result.Outcome!, "source-01", RemoveFeatureSteps.Worktree).ReasonCode);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, await s.ReadFeatureStateAsync());
        // Nothing was tried again.
        WorkerCommandCounts.Of(s.Ctx.WorkerBridge).AssertCount(WorkerHubMethods.RemoveGitWorktree, 3);
    }

    [Fact]
    public async Task A_branch_that_was_pushed_after_the_review_keeps_its_remote_branch_and_the_result_says_so()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        s.LocalBranch["source-00"] = Scenario.BranchDeleted("pushed-tip", hasUpstream: true);

        // Nothing was pushed at the review, so the dialog offers no remote branch to delete.
        var options = await DiscardConsentDialogTests.OptionsTheDialogSendsAsync(s.Plan(("source-00", r => r), ("source-01", r => r)));
        Assert.False(options.DeleteRemoteBranches);
        var result = await s.RemoveAsync(options);

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain(WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf("DeleteBranch"), a => JsonSerializer.SerializeToElement(a).GetProperty("isRemote").GetBoolean());
        const string kept = "The branch was pushed after the details were reviewed, so its remote branch was kept. Delete it yourself if you no longer need it.";
        var step = s.Step(result.Outcome!, "source-00", RemoveFeatureSteps.RemoteBranch);
        Assert.Equal((OperationOutcomeStatus.Blocked, OperationReasonCodes.ChangedSinceReview, kept), (step.Status, step.ReasonCode, step.Message));
        Assert.True(RemoveFeatureModal.HasReportWarnings(result.RemoveFeatureReport));
        Assert.Equal([$"source-00: {kept}"], RemoveFeatureModal.BuildReportWarnings(result.RemoveFeatureReport));
        // Not pushed then and not pushed now: there is nothing to delete.
        Assert.Equal(OperationOutcomeStatus.Skipped, s.Step(result.Outcome!, "source-01", RemoveFeatureSteps.RemoteBranch).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_branch_that_is_kept_and_was_pushed_after_the_review_is_named_from_what_GrayMoon_recorded(bool pushed)
    {
        // The local branch is kept, so no Worker command reads it; a push records the upstream.
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        await s.RecordUpstreamAsync("source-00", pushed);

        var result = await s.RemoveAsync(new RemoveFeatureOptions { DeleteLocalBranches = false, AnalyzedPlan = s.Plan(("source-00", r => r)) });

        Assert.True(result.Success, result.Error);
        Assert.Equal(
            pushed ? RemoveFeatureRemoteBranchOutcome.PushedAfterReview : RemoveFeatureRemoteBranchOutcome.NotApplicable,
            Assert.Single(result.RemoveFeatureReport!).RemoteBranchOutcome);
    }

    [Fact]
    public async Task Without_a_fresh_answer_a_branch_reviewed_as_not_pushed_has_no_remote_branch_to_delete()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);

        var result = await s.RemoveAsync(new RemoveFeatureOptions { DeleteLocalBranches = false, DeleteRemoteBranches = true, AnalyzedPlan = s.Plan(("source-00", r => r)) });

        Assert.True(result.Success, result.Error);
        var step = s.Step(result.Outcome!, "source-00", RemoveFeatureSteps.RemoteBranch);
        Assert.Equal((OperationOutcomeStatus.Skipped, OperationReasonCodes.NotApplicable), (step.Status, step.ReasonCode));
    }

    [Theory]
    [InlineData("fingerprint-of-the-changes", null)]
    [InlineData(null, "'notes.txt' could not be read.")]
    [InlineData(null, null)]
    public async Task The_review_binds_a_discard_to_the_changes_it_saw_or_says_why_it_cannot(string? fingerprint, string? error)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true, isDirty = true, stagedCount = 0, unstagedCount = 1, untrackedCount = 2, conflictCount = 0, hasOperationInProgress = false,
            branch = FeatureName, headSha = "abc123", workingTreeFingerprint = fingerprint, error,
        });

        await using var scope = s.Ctx.CreateScope();
        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(s.FeatureContextId);

        var asked = JsonSerializer.SerializeToElement(Assert.Single(WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.InspectWorktree)));
        Assert.True(asked.GetProperty("includeWorkingTreeFingerprint").GetBoolean());
        var row = Assert.Single(plan.Repositories);
        Assert.True(row.HasUncommittedChanges);
        Assert.Equal(fingerprint, row.WorkingTreeFingerprint);
        Assert.Equal(fingerprint is not null, row.CanDiscard);
        if (fingerprint is not null)
            Assert.Null(row.DiscardUnavailableReason);
        else if (error is not null)
            Assert.Contains(error, row.DiscardUnavailableReason, StringComparison.Ordinal);
        else
            Assert.False(string.IsNullOrWhiteSpace(row.DiscardUnavailableReason));
    }

    [Fact]
    public async Task Work_saved_after_the_review_is_kept_and_the_message_says_it_changed_since_the_check()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        // Reviewed as clean; dirty when the removal runs.
        s.Worktree["source-00"] = Scenario.Refused("UncommittedChanges", "fatal: contains modified or untracked files");

        var result = await s.RemoveAsync(new RemoveFeatureOptions { AllowDiscardUncommitted = true, AnalyzedPlan = s.Plan(("source-00", r => r)) });

        Assert.False(result.Success);
        Assert.Contains(WorkspaceFeatureOperations.ChangedSinceCheckMessage, result.Error, StringComparison.Ordinal);
        var removal = JsonSerializer.SerializeToElement(Assert.Single(WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf(WorkerHubMethods.RemoveGitWorktree)));
        Assert.False(removal.GetProperty("force").GetBoolean());
    }

    [Fact]
    public async Task A_forced_branch_delete_is_leased_on_the_reviewed_tip_and_a_tip_that_moved_keeps_the_branch()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        var plan = s.Plan(("source-00", r => r with { FeatureBranchAheadOfDefault = 2, FeatureBranchSha = "reviewed-tip", FeatureBranchExists = true }));
        s.LocalBranch["source-00"] = Scenario.BranchKept("TipChanged", "The branch has new commits since it was checked, so it was kept.", "moved-tip");

        var result = await s.RemoveAsync(new RemoveFeatureOptions { AllowForceDeleteLocalBranches = true, AnalyzedPlan = plan });

        Assert.True(result.Success, result.Error);
        var delete = JsonSerializer.SerializeToElement(Assert.Single(WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf("DeleteBranch")));
        Assert.True(delete.GetProperty("force").GetBoolean());
        Assert.Equal("reviewed-tip", delete.GetProperty("expectedSha").GetString());
        var local = s.Step(result.Outcome!, "source-00", RemoveFeatureSteps.LocalBranch);
        Assert.Equal(OperationOutcomeStatus.Blocked, local.Status);
        Assert.Equal(OperationReasonCodes.ChangedSinceReview, local.ReasonCode);
        Assert.Equal(RemoveFeatureBranchOutcome.KeptUnmerged, Assert.Single(result.RemoveFeatureReport!).BranchOutcome);
    }

    [Fact]
    public async Task A_removal_in_part_lists_the_repositories_git_kept_something_of()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        s.LocalBranch["source-00"] = Scenario.BranchDeleted("tip-00", hasUpstream: true);
        s.LocalBranch["source-01"] = Scenario.BranchKept("NotFullyMerged", "error: The branch is not fully merged.", "tip-01", hasUpstream: true);
        var result = await s.RemoveAsync(new RemoveFeatureOptions { DeleteLocalBranches = true, DeleteRemoteBranches = true });
        Assert.True(result.Success, result.Error);

        var report = GrayMoon.App.Services.Mcp.Tools.FeatureRemoval.ToReport(result);

        Assert.Equal(OperationOutcomeStatus.Partial, report.Status);
        var kept = Assert.Single(report.Targets!);
        Assert.Equal("source-01", kept.Target);
        Assert.Contains("its remote branch was kept", kept.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_reviewed_details_a_remote_branch_goes_only_with_a_local_branch_that_was_deleted_as_merged()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        // source-00: merged, pushed. source-01: pushed, with commits git does not call merged.
        s.LocalBranch["source-00"] = Scenario.BranchDeleted("tip-00", hasUpstream: true);
        s.LocalBranch["source-01"] = Scenario.BranchKept("NotFullyMerged", "error: The branch is not fully merged.", "tip-01", hasUpstream: true);

        var result = await s.RemoveAsync(new RemoveFeatureOptions { DeleteLocalBranches = true, DeleteRemoteBranches = true });

        Assert.True(result.Success, result.Error);
        var remoteDeletes = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf("DeleteBranch")
            .Select(a => JsonSerializer.SerializeToElement(a))
            .Where(a => a.GetProperty("isRemote").GetBoolean())
            .ToList();
        var remote = Assert.Single(remoteDeletes);
        Assert.Equal("source-00", remote.GetProperty("repositoryName").GetString());
        // The lease is the tip the local delete read, not a guess.
        Assert.Equal("tip-00", remote.GetProperty("expectedSha").GetString());
        Assert.False(remote.GetProperty("force").GetBoolean());

        var kept = s.Step(result.Outcome!, "source-01", RemoveFeatureSteps.RemoteBranch);
        Assert.Equal(OperationOutcomeStatus.Blocked, kept.Status);
        Assert.Equal(OperationReasonCodes.UnmergedCommits, kept.ReasonCode);
        // The Feature is gone: there are no details left to review.
        Assert.Equal("The local branch was not deleted as merged, so its remote branch was kept. Delete it yourself if you no longer need it.", kept.Message);
        var report = result.RemoveFeatureReport!.Single(r => r.RepositoryName == "source-01");
        Assert.Equal(RemoveFeatureBranchOutcome.KeptUnmerged, report.BranchOutcome);
        Assert.Equal(RemoveFeatureRemoteBranchOutcome.Kept, report.RemoteBranchOutcome);
    }

    [Fact]
    public async Task A_branch_git_calls_unmerged_is_deleted_when_a_merged_pull_request_merged_exactly_its_tip()
    {
        // Squash and rebase merges are not ancestors of the default branch. Without reviewed details the pull request is
        // looked up only for the repositories whose branch git kept, and the forced delete is leased on the merged commit.
        var gitHub = new PullRequestsHandler();
        gitHub.Pulls("source-00", """[{"number":5,"state":"closed","merged_at":"2026-11-20T10:00:00Z","html_url":"https://github.com/acme/source-00/pull/5","head":{"ref":"feat-safe","sha":"squashed-tip"},"base":{"ref":"main"}}]""");
        gitHub.Pulls("source-01", """[{"number":6,"state":"closed","merged_at":"2026-11-20T10:00:00Z","html_url":"https://github.com/acme/source-01/pull/6","head":{"ref":"feat-safe","sha":"merged-head"},"base":{"ref":"main"}}]""");
        await using var s = await Scenario.CreateAsync(sourceCount: 3, withRoot: false, gitHub);
        var attempts = new ConcurrentDictionary<string, int>();
        Func<WorkerCommandResponse> KeptThenDeleted(string name, string tip) => () =>
            attempts.AddOrUpdate(name, 1, (_, n) => n + 1) == 1
                ? Scenario.BranchKept("NotFullyMerged", "error: The branch is not fully merged.", tip)()
                : Scenario.BranchDeleted(tip, hasUpstream: false)();
        s.LocalBranch["source-00"] = KeptThenDeleted("source-00", "squashed-tip");
        // The pull request of source-01 merged another commit than the local tip: commits were added after the merge.
        s.LocalBranch["source-01"] = KeptThenDeleted("source-01", "local-tip-with-more-commits");

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(result.Success, result.Error);
        var deletes = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgsOf("DeleteBranch").Select(a => JsonSerializer.SerializeToElement(a)).ToList();
        var forced = Assert.Single(deletes, d => d.GetProperty("force").GetBoolean());
        Assert.Equal("source-00", forced.GetProperty("repositoryName").GetString());
        Assert.Equal("squashed-tip", forced.GetProperty("expectedSha").GetString());
        Assert.Equal(RemoveFeatureBranchOutcome.Deleted, result.RemoveFeatureReport!.Single(r => r.RepositoryName == "source-00").BranchOutcome);
        Assert.Equal(RemoveFeatureBranchOutcome.KeptUnmerged, result.RemoveFeatureReport!.Single(r => r.RepositoryName == "source-01").BranchOutcome);
        // The clean repository never caused a pull request lookup.
        Assert.DoesNotContain(gitHub.Requests, r => r.Contains("source-02", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_lease_keeps_the_remote_branch_and_the_Feature_is_still_finished()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.LocalBranch["source-00"] = Scenario.BranchDeleted("tip-00", hasUpstream: true);
        s.RemoteBranch["source-00"] = Scenario.BranchKept("LeaseRefused", "Remote branch tip no longer matches this Feature.", null);

        var result = await s.RemoveAsync(new RemoveFeatureOptions { DeleteRemoteBranches = true });

        Assert.True(result.Success, result.Error);
        var report = Assert.Single(result.RemoveFeatureReport!);
        Assert.Equal(RemoveFeatureRemoteBranchOutcome.RefusedLease, report.RemoteBranchOutcome);
        Assert.Equal(OperationReasonCodes.LeaseRefused, s.Step(result.Outcome!, "source-00", RemoveFeatureSteps.RemoteBranch).ReasonCode);
        Assert.Empty(await s.ReadRowsAsync());
    }

    /// <summary>The answer to the local delete also says whether the branch was pushed.</summary>
    [Theory]
    [InlineData("the branch was still there")]
    [InlineData("git had deleted it")]
    public async Task Without_an_answer_about_the_local_branch_the_remote_one_stays_open(string retry)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.LocalBranch["source-00"] = Scenario.NoAnswer("timed out");

        var first = await s.RemoveAsync(new RemoveFeatureOptions { DeleteRemoteBranches = true });

        Assert.False(first.Success);
        Assert.Equal(OperationOutcomeStatus.Unknown, s.Step(first.Outcome!, "source-00", RemoveFeatureSteps.LocalBranch).Status);
        Assert.Throws<InvalidOperationException>(() => s.Step(first.Outcome!, "source-00", RemoveFeatureSteps.RemoteBranch));

        s.LocalBranch["source-00"] = retry == "the branch was still there"
            ? Scenario.BranchDeleted("tip-00", hasUpstream: true)
            : () => new WorkerCommandResponse(false, new { success = false, errorMessage = "not found", failureKind = "NotFound" }, "not found");
        var second = await s.RemoveAsync(new RemoveFeatureOptions { DeleteRemoteBranches = true });

        Assert.True(second.Success, second.Error);
        var remote = s.Step(second.Outcome!, "source-00", RemoveFeatureSteps.RemoteBranch);
        if (retry == "the branch was still there")
        {
            Assert.Equal(OperationOutcomeStatus.Succeeded, remote.Status);
            return;
        }

        Assert.Equal((OperationOutcomeStatus.Blocked, OperationReasonCodes.PrerequisiteNotMet), (remote.Status, remote.ReasonCode));
        Assert.Contains("delete it yourself", Assert.Single(second.RemoveFeatureReport!).RemoteBranchMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_remote_branch_delete_that_failed_keeps_the_Feature_and_the_retry_runs_only_that_step()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        s.LocalBranch["source-00"] = Scenario.BranchDeleted("tip-00", hasUpstream: true);
        s.RemoteBranch["source-00"] = Scenario.BranchKept("Failed", "fatal: unable to access the remote: could not resolve host", null);

        var first = await s.RemoveAsync(new RemoveFeatureOptions { DeleteRemoteBranches = true });

        // Both folders are gone, and the removal is not reported as complete: a branch that was asked to go is still there.
        Assert.False(first.Success);
        Assert.Equal(2, first.RemoveFeatureReport!.Count);
        Assert.Contains("Remote branch was not deleted", first.Error, StringComparison.Ordinal);
        Assert.Equal(RemoveFeatureRemoteBranchOutcome.Failed, first.RemoveFeatureReport!.Single(r => r.RepositoryName == "source-00").RemoteBranchOutcome);
        var rows = await s.ReadRowsAsync();
        Assert.All(rows, r => Assert.Equal(WorkspaceFeatureRepositoryState.Removed, r.State));
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, await s.ReadFeatureStateAsync());
        Assert.Contains("Remote branch was not deleted", rows.Single(r => r.WorktreePath == s.WorktreePath("source-00")).LastError, StringComparison.Ordinal);

        // The network is back. The retry does not touch a worktree and does not repeat the local delete.
        var before = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).Total;
        s.RemoteBranch.Remove("source-00", out _);
        var second = await s.RemoveAsync(new RemoveFeatureOptions { DeleteRemoteBranches = true });

        Assert.True(second.Success, second.Error);
        var retry = WorkerCommandCounts.Since(s.Ctx.WorkerBridge, before);
        retry.AssertNone(WorkerHubMethods.RemoveGitWorktree, WorkerHubMethods.InspectWorktree);
        var delete = JsonSerializer.SerializeToElement(Assert.Single(retry.ArgsOf("DeleteBranch")));
        Assert.True(delete.GetProperty("isRemote").GetBoolean());
        Assert.Equal("source-00", delete.GetProperty("repositoryName").GetString());
        // The identity of the step survived: the lease is the tip recorded the first time, although the local branch is gone.
        Assert.Equal("tip-00", delete.GetProperty("expectedSha").GetString());
        Assert.Empty(await s.ReadRowsAsync());
    }

    [Fact]
    public async Task A_branch_that_was_kept_on_purpose_is_recorded_as_kept_not_as_an_error()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);

        var result = await s.RemoveAsync(new RemoveFeatureOptions { DeleteLocalBranches = false });

        Assert.True(result.Success, result.Error);
        WorkerCommandCounts.Of(s.Ctx.WorkerBridge).AssertNone("DeleteBranch");
        var local = s.Step(result.Outcome!, "source-00", RemoveFeatureSteps.LocalBranch);
        Assert.Equal(OperationOutcomeStatus.Skipped, local.Status);
        Assert.Equal(OperationReasonCodes.NotRequested, local.ReasonCode);
        Assert.Equal(RemoveFeatureBranchOutcome.Kept, Assert.Single(result.RemoveFeatureReport!).BranchOutcome);
        Assert.False(result.Outcome!.NeedsAttention);
    }

    [Fact]
    public async Task A_lost_reply_is_settled_by_what_the_Worker_finds_and_the_removal_is_not_sent_again()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 4, withRoot: false);
        await s.UseManagedStorageRootAsync();
        foreach (var name in new[] { "source-00", "source-01", "source-02", "source-03" })
            s.Worktree[name] = Scenario.NoAnswer("Worker command timed out: no response or output for 120s.");
        s.Found["source-00"] = () => new { isRegistered = false, exists = false };
        s.Found["source-01"] = () => new { isRegistered = true, exists = true };
        // Its own removal, with files that were in use. Git answers nothing for such a folder, which says nothing here.
        s.Found["source-02"] = () => new { isRegistered = false, exists = true, isRemovalLeftover = true, error = "fatal: not a git repository" };
        s.Found["source-03"] = () => new { isRegistered = false, exists = false, error = "Failed to list worktrees." };

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.False(result.Success);
        var counts = WorkerCommandCounts.Of(s.Ctx.WorkerBridge);
        counts.AssertCount(WorkerHubMethods.RemoveGitWorktree, 4);
        counts.AssertCount(WorkerHubMethods.InspectWorktree, 4);

        // Removed after all: recorded as removed, and its branch step ran.
        Assert.Equal(["source-00", "source-02"], result.RemoveFeatureReport!.Select(r => r.RepositoryName).Order());
        // Verified as still there: a failure, with the cause.
        var notRemoved = s.Step(result.Outcome!, "source-01", RemoveFeatureSteps.Worktree);
        Assert.Equal(OperationOutcomeStatus.Failed, notRemoved.Status);
        Assert.Contains("timed out", notRemoved.Message, StringComparison.Ordinal);
        // Not known: neither done nor failed, and the whole run says so.
        var unknown = s.Step(result.Outcome!, "source-03", RemoveFeatureSteps.Worktree);
        Assert.Equal(OperationOutcomeStatus.Unknown, unknown.Status);
        Assert.Equal(OperationReasonCodes.OutcomeUnknown, unknown.ReasonCode);
        Assert.True(unknown.Invalidated.HasFlag(OperationFactGroups.WorktreeRegistration));
        Assert.Equal(OperationOutcomeStatus.Unknown, result.Outcome!.Status);

        var rows = await s.ReadRowsAsync();
        Assert.Equal(WorkspaceFeatureRepositoryState.Removed, rows.Single(r => r.WorktreePath == s.WorktreePath("source-00")).State);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, rows.Single(r => r.WorktreePath == s.WorktreePath("source-01")).State);
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, rows.Single(r => r.WorktreePath == s.WorktreePath("source-03")).State);

    }

    /// <summary>"Not listed" was also true before the command when the main repository was cloned again, and then the folder may hold work.</summary>
    [Theory]
    [InlineData("unknown content")]
    [InlineData("being removed")]
    [InlineData("no answer")]
    public async Task After_a_lost_reply_a_folder_that_is_still_there_is_kept_unless_the_Worker_knows_it_as_its_own_leftover(string found)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        await s.UseManagedStorageRootAsync();
        s.Worktree["source-00"] = Scenario.NoAnswer("The connection to the Worker was lost.");
        s.Found["source-00"] = () => found == "no answer" ? null : new
        {
            isRegistered = false, exists = true, isRemovalLeftover = found == "unknown content" ? false : (bool?)null,
            error = found == "unknown content" ? null : "The folder is being removed right now. Ask again when that has finished.",
        };
        var plan = s.Plan(("source-00", r => r with { HasUncommittedChanges = true, HeadCommit = "abc123", WorkingTreeFingerprint = "reviewed" }));

        var result = await s.RemoveAsync(new RemoveFeatureOptions { AllowDiscardUncommitted = true, AnalyzedPlan = plan });

        Assert.False(result.Success);
        var step = s.Step(result.Outcome!, "source-00", RemoveFeatureSteps.Worktree);
        Assert.Equal(
            found == "unknown content"
                ? (OperationOutcomeStatus.Blocked, OperationReasonCodes.DisconnectedFolder)
                : (OperationOutcomeStatus.Unknown, OperationReasonCodes.OutcomeUnknown),
            (step.Status, step.ReasonCode));
        if (found == "unknown content")
            Assert.Contains("source-00: " + WorkspaceFeatureOperations.UnregisteredFolderMessage, result.Error, StringComparison.Ordinal);
        Assert.NotEqual(WorkspaceFeatureRepositoryState.Removed, Assert.Single(await s.ReadRowsAsync()).State);
        var counts = WorkerCommandCounts.Of(s.Ctx.WorkerBridge);
        counts.AssertNone("DeleteBranch", WorkerHubMethods.CleanupFeatureFolder);
        counts.AssertCount(WorkerHubMethods.RemoveGitWorktree, 1);
    }

    [Fact]
    public async Task A_folder_that_is_being_removed_when_the_answer_was_lost_is_asked_about_again()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.Worktree["source-00"] = Scenario.NoAnswer("The connection to the Worker was lost.");
        var asked = 0;
        s.Found["source-00"] = () => Interlocked.Increment(ref asked) == 1
            ? new { isRegistered = false, exists = true, isRemovalLeftover = (bool?)null, error = "The folder is being removed right now." }
            : new { isRegistered = false, exists = false };

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, asked);
    }

    /// <summary>The Feature is gone then, so this is the last time the person hears about the folder.</summary>
    [Theory]
    [InlineData("Refused", "DisconnectedFolder", "source-00: This folder is no longer connected to its repository, so GrayMoon cannot tell whether it holds work. Check it and delete it yourself.",
        " was kept. source-00: This folder is no longer connected to its repository, so GrayMoon cannot tell whether it holds work. Check it and delete it yourself.")]
    [InlineData("Refused", "DisconnectedFolder", "This folder is no longer connected to its repository, so GrayMoon cannot tell whether it holds work. Check it and delete it yourself.",
        " was kept. This folder is no longer connected to its repository, so GrayMoon cannot tell whether it holds work. Check it and delete it yourself.")]
    [InlineData("Refused", "UnknownFiles", "'notes.txt' was not made by GrayMoon.", " was kept. 'notes.txt' was not made by GrayMoon.")]
    [InlineData(null, null, "disk problem", " was deleted could not be checked. disk problem. If it is still there, look at it and delete it yourself.")]
    // The message corner leaves out what only says that the Worker is away; this names a folder.
    [InlineData(null, null, "Worker not connected", " was deleted could not be checked. The Worker did not answer. If it is still there, look at it and delete it yourself.")]
    public async Task A_Feature_folder_that_was_kept_is_said_with_the_result(string? outcome, string? errorCode, string reason, string said)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        await s.UseManagedStorageRootAsync();
        s.Ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, _ => outcome is null
            ? new WorkerCommandResponse(false, null, reason)
            : new WorkerCommandResponse(true, new { outcome, message = reason, errorCode }, null));

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(result.Success, result.Error);
        const string folder = $@"C:\gm-test-root\.graymoon\test-ws\features\{FeatureName}";
        Assert.Equal(folder, result.RemoveFeatureKeptFolder?.Path);
        Assert.EndsWith($"he Feature folder {folder}{said}", result.RemoveFeatureKeptFolder?.Message, StringComparison.Ordinal);
        Assert.Equal([result.RemoveFeatureKeptFolder!.Message], result.Warnings!);
    }

    [Fact]
    public async Task A_removal_that_fails_halfway_puts_back_what_it_did_not_remove()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        s.Worktree["source-01"] = () => throw new InvalidOperationException("The database is locked.");

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.False(result.Success);
        Assert.Equal(WorkspaceFeatureRepositoryState.Removed, await StateAsync(s, "source-00"));
        // The command was sent and nobody heard its end, so nobody knows whether this worktree is still there.
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, await StateAsync(s, "source-01"));
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, await s.ReadFeatureStateAsync());
    }

    /// <summary>Nothing was sent for it, so it is what it was.</summary>
    [Fact]
    public async Task A_repository_whose_command_was_never_sent_goes_back_to_its_state()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        s.MaxParallel = 1;
        s.Worktree["source-00"] = () =>
        {
            s.Ctx.WorkerBridge.IsWorkerConnected = false;
            return Scenario.Refused("UncommittedChanges", "changes")();
        };

        Assert.False((await s.RemoveAsync(new RemoveFeatureOptions())).Success);

        WorkerCommandCounts.Of(s.Ctx.WorkerBridge).AssertCount(WorkerHubMethods.RemoveGitWorktree, 1);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, await StateAsync(s, "source-00"));
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, await StateAsync(s, "source-01"));
    }

    /// <summary>A removal of an older version that the App stop cut off, or a record nobody can read.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    public async Task A_refused_removal_makes_a_repository_NeedsRepair_when_nobody_knows_its_state_before(string? record)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        await s.MutateRowAsync("source-00", r => { r.State = WorkspaceFeatureRepositoryState.Removing; r.RemovalOutcomeJson = record; });
        s.Worktree["source-00"] = Scenario.Refused("UncommittedChanges", "changes");

        Assert.False((await s.RemoveAsync(new RemoveFeatureOptions())).Success);

        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, await StateAsync(s, "source-00"));
    }

    /// <summary>The App stopped in the first removal. The second one still knows what the repository was before the first.</summary>
    [Fact]
    public async Task An_interrupted_removal_leaves_Removing_and_a_refusal_of_the_next_one_puts_the_first_state_back()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        using var shutdown = new CancellationTokenSource();
        s.Worktree["source-00"] = () =>
        {
            shutdown.Cancel();
            throw new OperationCanceledException(shutdown.Token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.RemoveAsync(new RemoveFeatureOptions(), shutdown.Token));
        Assert.Equal(WorkspaceFeatureRepositoryState.Removing, await StateAsync(s, "source-00"));

        s.Worktree["source-00"] = Scenario.Refused("UncommittedChanges", "changes");
        Assert.False((await s.RemoveAsync(new RemoveFeatureOptions())).Success);

        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, await StateAsync(s, "source-00"));
    }

    /// <summary>Git does not know the folder any more, so no operation may work in it as in a repository of the Feature.</summary>
    [Theory]
    [InlineData("DisconnectedFolder")]
    [InlineData("NestedRepository")]
    public async Task A_folder_that_git_does_not_know_any_more_stays_as_the_removal_left_it(string errorCode)
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 1, withRoot: false);
        s.Worktree["source-00"] = () => new WorkerCommandResponse(
            false, new { success = false, errorCode, errorMessage = "Kept.", failureKind = errorCode, residueRemaining = true }, "Kept.");

        Assert.False((await s.RemoveAsync(new RemoveFeatureOptions())).Success);

        Assert.Equal(WorkspaceFeatureRepositoryState.Removing, await StateAsync(s, "source-00"));

        // A second removal that finds nothing out does not forget it.
        s.Worktree["source-00"] = Scenario.NoAnswer("The connection to the Worker was lost.");
        s.Found["source-00"] = () => null;
        Assert.False((await s.RemoveAsync(new RemoveFeatureOptions())).Success);
        Assert.Equal(WorkspaceFeatureRepositoryState.Removing, await StateAsync(s, "source-00"));
    }

    private static async Task<WorkspaceFeatureRepositoryState> StateAsync(Scenario s, string repositoryName) =>
        (await s.ReadRowsAsync()).Single(r => r.WorktreePath == s.WorktreePath(repositoryName)).State;

    [Fact]
    public async Task A_removal_cut_short_keeps_what_it_removed_and_the_next_one_continues_from_there()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 3, withRoot: false);
        using var shutdown = new CancellationTokenSource();
        // The App shuts down while source-01 is being removed.
        s.Worktree["source-01"] = () =>
        {
            shutdown.Cancel();
            throw new OperationCanceledException(shutdown.Token);
        };
        s.MaxParallel = 1;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.RemoveAsync(new RemoveFeatureOptions(), shutdown.Token));

        var rows = await s.ReadRowsAsync();
        Assert.Equal(WorkspaceFeatureRepositoryState.Removed, rows.Single(r => r.WorktreePath == s.WorktreePath("source-00")).State);
        Assert.Equal(WorkspaceFeatureLifecycleState.Removing, await s.ReadFeatureStateAsync());

        // After the restart nothing is removing: the Feature is released for another Remove.
        using var queue = new FeatureRemovalQueue(
            s.Ctx.Resolve<IServiceScopeFactory>(), new NoFolderCleanup(), s.Ctx.Resolve<IWorkspaceRemoteRefresh>(), s.Ctx.Resolve<IWorkspaceOperationLock>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FeatureRemovalQueue>.Instance);
        Assert.Equal(1, await queue.RecoverInterruptedRemovalsAsync(CancellationToken.None));
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, await s.ReadFeatureStateAsync());

        s.Worktree.Remove("source-01", out _);
        var before = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).Total;
        var second = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.True(second.Success, second.Error);
        var retry = WorkerCommandCounts.Since(s.Ctx.WorkerBridge, before);
        Assert.DoesNotContain(s.WorktreePath("source-00"), retry.ArgValues(WorkerHubMethods.RemoveGitWorktree, "worktreePath"));
        Assert.Equal(3, second.RemoveFeatureReport!.Count);
    }

    [Fact]
    public async Task A_tag_pinned_repository_and_a_read_only_snapshot_have_no_branch_step_to_run()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 3, withRoot: false);
        await s.MutateRowAsync("source-00", r => r.PinnedTag = "v1.2.0");
        await s.MutateRowAsync("source-01", r => r.IsReferenceSnapshot = true);

        var result = await s.RemoveAsync(new RemoveFeatureOptions { DeleteLocalBranches = true, DeleteRemoteBranches = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);
        Assert.Equal(["source-02"], WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgValues("DeleteBranch", "repositoryName").Distinct());
        foreach (var name in new[] { "source-00", "source-01" })
        {
            Assert.Equal(OperationReasonCodes.NotApplicable, s.Step(result.Outcome!, name, RemoveFeatureSteps.LocalBranch).ReasonCode);
            Assert.Equal(OperationOutcomeStatus.Skipped, s.Step(result.Outcome!, name, RemoveFeatureSteps.RemoteBranch).Status);
            Assert.Equal(RemoveFeatureBranchOutcome.NotApplicable, result.RemoveFeatureReport!.Single(r => r.RepositoryName == name).BranchOutcome);
        }
    }

    [Fact]
    public async Task The_root_is_removed_last_and_only_after_every_source_and_a_root_kept_for_its_own_reason_says_so()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 3, withRoot: true);
        s.Worktree[Root] = Scenario.Refused("UncommittedChanges", "fatal: contains modified or untracked files");

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        Assert.False(result.Success);
        var removals = WorkerCommandCounts.Of(s.Ctx.WorkerBridge).ArgValues(WorkerHubMethods.RemoveGitWorktree, "worktreePath");
        Assert.Equal(s.WorktreePath(Root), removals[^1]);
        Assert.Equal(4, removals.Count);
        // Dirty, not waiting: the message is the root's own, without the "kept until" line.
        Assert.Equal(OperationReasonCodes.UncommittedChanges, s.Step(result.Outcome!, Root, RemoveFeatureSteps.Worktree).ReasonCode);
        Assert.DoesNotContain(WorkspaceFeatureOperations.RootKeptMessage, result.Error, StringComparison.Ordinal);
        WorkerCommandCounts.Of(s.Ctx.WorkerBridge).AssertNone(WorkerHubMethods.CleanupFeatureFolder);
    }

    [Fact]
    public async Task The_typed_outcome_of_a_partial_removal_reads_the_same_as_JSON()
    {
        await using var s = await Scenario.CreateAsync(sourceCount: 3, withRoot: false);
        s.Worktree["source-01"] = Scenario.Refused("OperationInProgress", "A merge, rebase or cherry-pick is not finished in this folder.");

        var result = await s.RemoveAsync(new RemoveFeatureOptions());

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var outcome = json.RootElement.GetProperty("outcome");
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("RemoveFeature", outcome.GetProperty("operation").GetString());
        Assert.Equal("Partial", outcome.GetProperty("status").GetString());
        Assert.Equal(s.FeatureContextId.Value, outcome.GetProperty("contextId").GetInt32());
        Assert.Equal(FeatureName, outcome.GetProperty("contextName").GetString());
        var blocked = outcome.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("status").GetString() == "Blocked");
        Assert.Equal("source-01", blocked.GetProperty("target").GetProperty("name").GetString());
        Assert.Equal("OperationInProgress", blocked.GetProperty("steps")[0].GetProperty("reasonCode").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("removeFeatureReport").GetArrayLength());
    }

    [Fact]
    public async Task A_late_hook_from_a_removed_worktree_is_not_attributed_to_the_Feature()
    {
        // The removal is incomplete, so the rows are still there. An event that names the path of a worktree that is
        // gone must not write state for the Feature again.
        await using var s = await Scenario.CreateAsync(sourceCount: 2, withRoot: false);
        s.Worktree["source-01"] = Scenario.Refused("UncommittedChanges", "fatal: contains modified or untracked files");
        Assert.False((await s.RemoveAsync(new RemoveFeatureOptions())).Success);

        await using var scope = s.Ctx.CreateScope();
        var attributor = scope.ServiceProvider.GetRequiredService<IWorkspaceHookContextAttributor>();
        var removed = await attributor.ResolveAsync(s.Ctx.WorkspaceId, s.RepositoryId("source-00"), s.WorktreePath("source-00"), null);
        var kept = await attributor.ResolveAsync(s.Ctx.WorkspaceId, s.RepositoryId("source-01"), s.WorktreePath("source-01"), null);

        Assert.Null(removed);
        Assert.Equal(s.FeatureContextId, kept);
    }

    /// <summary>Answers GitHub's pull request list per repository; everything else is 404.</summary>
    private sealed class PullRequestsHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _bodyByPath = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        public void Pulls(string repositoryName, string json) => _bodyByPath[$"/repos/acme/{repositoryName}/pulls"] = json;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(_bodyByPath.TryGetValue(request.RequestUri.AbsolutePath, out var body)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") });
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

    /// <summary>A Feature with N source repositories (and optionally the Workspace repository as root) and a Worker that answers per repository.</summary>
    private sealed class Scenario : IAsyncDisposable
    {
        private readonly Dictionary<string, int> _repositoryIdByName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _linkIdByName = new(StringComparer.Ordinal);

        public required SyncStateTestContext Ctx { get; init; }
        public WorkspaceFeatureContextId FeatureContextId { get; private set; }
        public int MaxParallel { get; set; } = 4;

        /// <summary>Repository name -> the answer to RemoveGitWorktree. Not listed: removed.</summary>
        public ConcurrentDictionary<string, Func<WorkerCommandResponse>> Worktree { get; } = new();

        /// <summary>Repository name -> the answer to a local DeleteBranch. Not listed: deleted, never pushed.</summary>
        public ConcurrentDictionary<string, Func<WorkerCommandResponse>> LocalBranch { get; } = new();

        /// <summary>Repository name -> the answer to a remote DeleteBranch. Not listed: deleted.</summary>
        public ConcurrentDictionary<string, Func<WorkerCommandResponse>> RemoteBranch { get; } = new();

        /// <summary>Repository name -> what InspectWorktree finds; null: the Worker does not answer. Not listed: the folder is gone.</summary>
        public ConcurrentDictionary<string, Func<object?>> Found { get; } = new();

        public static Func<WorkerCommandResponse> Refused(string failureKind, string message)
            => () => new WorkerCommandResponse(false, new { success = false, errorCode = failureKind, errorMessage = message, failureKind }, message);

        public static Func<WorkerCommandResponse> NoAnswer(string error)
            => () => new WorkerCommandResponse(false, null, error);

        public static Func<WorkerCommandResponse> BranchDeleted(string branchSha, bool hasUpstream)
            => () => new WorkerCommandResponse(true, new { success = true, branchSha, hasUpstream }, null);

        public static Func<WorkerCommandResponse> BranchKept(string failureKind, string message, string? branchSha, bool hasUpstream = false)
            => () => new WorkerCommandResponse(false, new { success = false, errorMessage = message, failureKind, branchSha, hasUpstream }, message);

        public static async Task<Scenario> CreateAsync(int sourceCount, bool withRoot, HttpMessageHandler? gitHub = null)
        {
            Scenario? scenario = null;
            var ctx = await SyncStateTestContext.CreateAsync(
                userToken: gitHub is null ? null : "test-token",
                configureServices: services =>
                {
                    services.PostConfigure<GrayMoon.App.Models.WorkspaceOptions>(o => o.MaxParallelOperations = scenario?.MaxParallel ?? 4);
                    if (gitHub is not null)
                        services.AddSingleton(new HttpClient(gitHub));
                });
            scenario = new Scenario { Ctx = ctx };
            await scenario.SeedAsync(sourceCount, withRoot);
            scenario.WireWorker();
            return scenario;
        }

        public string WorktreePath(string repositoryName)
            => repositoryName == Root
                ? $@"C:\gm-test-root\.graymoon\test-ws\features\{FeatureName}"
                : $@"C:\gm-test-root\.graymoon\test-ws\features\{FeatureName}\{repositoryName}";

        public int RepositoryId(string repositoryName) => _repositoryIdByName[repositoryName];

        public async Task<OperationResult> RemoveAsync(RemoveFeatureOptions options, CancellationToken cancellationToken = default)
        {
            await using var scope = Ctx.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
                .RemoveFeatureAsync(FeatureContextId, options, cancellationToken: cancellationToken);
        }

        public OperationStepOutcome Step(OperationOutcome outcome, string repositoryName, string step)
            => outcome.ForWorkspaceRepository(_linkIdByName[repositoryName])!.Step(step)
               ?? throw new InvalidOperationException($"{repositoryName} has no {step} step.");

        /// <summary>Reviewed details: clean, on the Feature branch, never pushed, unless <paramref name="rows"/> say otherwise.</summary>
        public RemoveFeaturePlan Plan(params (string Name, Func<RemoveFeatureRepositoryPlanSeed, RemoveFeatureRepositoryPlanSeed> Change)[] rows) => new()
        {
            Success = true,
            Repositories = rows
                .Select(row => row.Change(new RemoveFeatureRepositoryPlanSeed()).ToPlan(_linkIdByName[row.Name], row.Name, WorktreePath(row.Name)))
                .ToList(),
        };

        public async Task<List<WorkspaceFeatureRepository>> ReadRowsAsync()
        {
            await using var scope = Ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.WorkspaceFeatureRepositories.AsNoTracking()
                .Where(r => r.WorkspaceFeatureContextId == FeatureContextId.Value)
                .ToListAsync();
        }

        public async Task<WorkspaceFeatureLifecycleState> ReadFeatureStateAsync()
        {
            await using var scope = Ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.WorkspaceFeatures.AsNoTracking().Where(f => f.Name == FeatureName).Select(f => f.LifecycleState).SingleAsync();
        }

        /// <summary>The Workspace manages the folder its Features are in, so their folders are cleaned up.</summary>
        public async Task UseManagedStorageRootAsync()
        {
            await using var scope = Ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Workspaces.SingleAsync(w => w.WorkspaceId == Ctx.WorkspaceId)).ManagedFeatureStorageRoot = @"C:\gm-test-root\.graymoon\test-ws\features";
            await db.SaveChangesAsync();
        }

        public async Task RecordUpstreamAsync(string repositoryName, bool hasUpstream)
        {
            await using var scope = Ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = FeatureContextId.Value,
                WorkspaceRepositoryId = _linkIdByName[repositoryName],
                BranchName = FeatureName,
                BranchHasUpstream = hasUpstream,
            });
            await db.SaveChangesAsync();
        }

        public async Task MutateRowAsync(string repositoryName, Action<WorkspaceFeatureRepository> mutate)
        {
            await using var scope = Ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var linkId = _linkIdByName[repositoryName];
            var row = await db.WorkspaceFeatureRepositories.SingleAsync(
                r => r.WorkspaceFeatureContextId == FeatureContextId.Value && r.WorkspaceRepositoryId == linkId);
            mutate(row);
            await db.SaveChangesAsync();
        }

        public ValueTask DisposeAsync() => Ctx.DisposeAsync();

        private async Task SeedAsync(int sourceCount, bool withRoot)
        {
            await using var scope = Ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // The fixture's own repository is not part of this Feature: every name is one this scenario made.
            db.WorkspaceRepositories.RemoveRange(await db.WorkspaceRepositories.ToListAsync());
            await db.SaveChangesAsync();
            var connectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync();

            var names = Enumerable.Range(0, sourceCount).Select(i => $"source-{i:00}").ToList();
            if (withRoot)
                names.Insert(0, Root);

            var feature = new WorkspaceFeature
            {
                WorkspaceId = Ctx.WorkspaceId,
                Name = FeatureName,
                LifecycleState = WorkspaceFeatureLifecycleState.Ready,
                BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            db.WorkspaceFeatures.Add(feature);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext
            {
                WorkspaceId = Ctx.WorkspaceId,
                Kind = WorkspaceFeatureContextKind.Feature,
                WorkspaceFeatureId = feature.WorkspaceFeatureId,
                CreatedAt = DateTime.UtcNow,
                IsInSync = true,
            };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            FeatureContextId = new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);

            foreach (var name in names)
            {
                var repository = new Repository
                {
                    ConnectorId = connectorId,
                    RepositoryName = name,
                    OrgName = "acme",
                    Visibility = "Public",
                    CloneUrl = $"https://github.com/acme/{name}.git",
                };
                db.Repositories.Add(repository);
                await db.SaveChangesAsync();
                var link = new WorkspaceRepositoryLink
                {
                    WorkspaceId = Ctx.WorkspaceId,
                    RepositoryId = repository.RepositoryId,
                    Role = name == Root ? WorkspaceRepositoryRole.Workspace : WorkspaceRepositoryRole.Source,
                    BranchName = "main",
                    DefaultBranchName = "main",
                    SyncStatus = RepoSyncStatus.InSync,
                };
                db.WorkspaceRepositories.Add(link);
                await db.SaveChangesAsync();
                db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
                {
                    WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
                    WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                    WorktreePath = WorktreePath(name),
                    State = WorkspaceFeatureRepositoryState.Ready,
                    BaseCommitSha = "abc123",
                    CreatedAt = DateTime.UtcNow,
                });
                _repositoryIdByName[name] = repository.RepositoryId;
                _linkIdByName[name] = link.WorkspaceRepositoryId;
            }

            await db.SaveChangesAsync();
        }

        private void WireWorker()
        {
            string NameOfPath(string? worktreePath)
                => _linkIdByName.Keys.Single(n => string.Equals(WorktreePath(n), worktreePath, StringComparison.OrdinalIgnoreCase) || worktreePath == @"D:\elsewhere\" + n);

            Ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, args =>
            {
                var name = NameOfPath(JsonSerializer.SerializeToElement(args).GetProperty("worktreePath").GetString());
                return Worktree.TryGetValue(name, out var answer)
                    ? answer()
                    : new WorkerCommandResponse(true, new { success = true, branch = name == Root ? FeatureName : FeatureName, headSha = "abc123" }, null);
            });
            Ctx.WorkerBridge.Respond("DeleteBranch", args =>
            {
                var json = JsonSerializer.SerializeToElement(args);
                var name = json.GetProperty("repositoryName").GetString()!;
                var answers = json.GetProperty("isRemote").GetBoolean() ? RemoteBranch : LocalBranch;
                return answers.TryGetValue(name, out var answer)
                    ? answer()
                    : new WorkerCommandResponse(true, new { success = true, branchSha = "tip-" + name, hasUpstream = false }, null);
            });
            Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args =>
            {
                var name = NameOfPath(JsonSerializer.SerializeToElement(args).GetProperty("worktreePath").GetString());
                return (Found.TryGetValue(name, out var found) ? found() : new { isRegistered = false, exists = false }) is { } data
                    ? new WorkerCommandResponse(true, data, null)
                    : new WorkerCommandResponse(false, null, "The Worker is not connected.");
            });
            Ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, new { outcome = "Removed", remainingFileCount = 0 });
        }
    }

    /// <summary>The fields of a reviewed repository a test changes; everything else is "clean, on the Feature branch, never pushed".</summary>
    private sealed record RemoveFeatureRepositoryPlanSeed
    {
        public bool HasUncommittedChanges { get; init; }
        public string? WorkingTreeFingerprint { get; init; }
        public string? DiscardUnavailableReason { get; init; }
        public bool IsLocked { get; init; }
        public string? HeadCommit { get; init; } = "abc123";
        public int? FeatureBranchAheadOfDefault { get; init; } = 0;
        public string? FeatureBranchSha { get; init; } = "abc123";
        public bool? FeatureBranchExists { get; init; } = true;
        public bool? FeatureBranchHasUpstream { get; init; } = false;

        public RemoveFeatureRepositoryPlan ToPlan(int workspaceRepositoryId, string name, string worktreePath) => new()
        {
            WorkspaceRepositoryId = workspaceRepositoryId,
            RepositoryName = name,
            WorktreePath = worktreePath,
            WorktreeExists = true,
            LiveStatusEstablished = true,
            BranchName = FeatureName,
            FeatureBranchName = FeatureName,
            CheckedOutBranch = FeatureName,
            HeadCommit = HeadCommit,
            HasUncommittedChanges = HasUncommittedChanges,
            WorkingTreeFingerprint = WorkingTreeFingerprint,
            DiscardUnavailableReason = DiscardUnavailableReason,
            IsLocked = IsLocked,
            FeatureBranchAheadOfDefault = FeatureBranchAheadOfDefault,
            FeatureBranchSha = FeatureBranchSha,
            FeatureBranchExists = FeatureBranchExists,
            FeatureBranchHasUpstream = FeatureBranchHasUpstream,
            AheadOfDefault = FeatureBranchAheadOfDefault,
        };
    }
}
