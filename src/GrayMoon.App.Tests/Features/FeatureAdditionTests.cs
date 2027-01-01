using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>Adding repositories to a Feature that exists, creating one with chosen repositories, and what Repair does with a repository that is still being added.</summary>
[Trait("Category", "Slow")]
public sealed partial class FeatureAdditionTests
{
    private const string Feature = "partial";
    private const string Member = "graymoon-api";
    private const string Absent = FeatureMembershipPathTests.AbsentName;
    private const string Other = "graymoon-ui";
    private const string StorageRoot = @"C:\Users\test\.graymoon\test-ws\features";
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task An_added_repository_starts_at_the_parent_of_the_members_and_the_Feature_stays_as_it_is()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetParentsAsync("develop");
        fx.Parent = _ => new { success = true, baseCommit = Sha, parentBranch = "develop", parentOnOrigin = true };
        var before = await fx.FeatureAsync();
        var selectedBefore = await fx.SelectedAsync();
        var linkBefore = await fx.LinkAsync(Absent);

        var result = await fx.AddAsync([Absent]);

        Assert.True(result.Success, result.Error);
        var added = Assert.Single(result.Repositories);
        Assert.Equal(
            (FeatureAdditionStatus.Succeeded, StorageRoot + @"\partial\" + Absent, Feature, "develop", Sha, (string?)null),
            (added.Status, added.Folder, added.Branch, added.ParentBranch, added.BaseCommit, added.UsedDefaultBranch));
        var asked = Assert.Single(fx.Sent(WorkerHubMethods.ResolveFeatureBase));
        Assert.Equal(
            ("test-ws", Absent, "develop", Feature, false, true),
            (Text(asked, "workspaceName"), Text(asked, "repositoryName"), Text(asked, "candidateParentBranch"), Text(asked, "featureBranch"),
                asked.GetProperty("readOnly").GetBoolean(), asked.GetProperty("publishParentBranch").GetBoolean()));
        var created = Assert.Single(fx.Sent(WorkerHubMethods.CreateGitWorktree));
        Assert.Equal(
            (added.Folder, Feature, Sha, "develop", false),
            (Text(created, "worktreePath"), Text(created, "branchName"), Text(created, "baseCommitSha"), Text(created, "divergenceBaseBranch"), created.GetProperty("detach").GetBoolean()));
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Absent));

        Assert.Equal((before.LifecycleState, before.UpdatedAt, before.LastError), ((await fx.FeatureAsync()).LifecycleState, (await fx.FeatureAsync()).UpdatedAt, (await fx.FeatureAsync()).LastError));
        Assert.Equal(selectedBefore, await fx.SelectedAsync());
        // The main checkout is neither synchronized nor written.
        Assert.Equal([WorkerHubMethods.CreateGitWorktree, WorkerHubMethods.ResolveFeatureBase], fx.Ctx.WorkerBridge.Calls.Select(c => c.Command).Distinct().Order());
        Assert.Equal(JsonSerializer.Serialize(linkBefore), JsonSerializer.Serialize(await fx.LinkAsync(Absent)));
        // What a new pull request looks for its base in.
        Assert.Contains("origin/develop", await fx.BranchNamesAsync(Absent, isRemote: true));
    }

    [Theory]
    [InlineData(new[] { "develop", "develop" }, "develop", null)]
    [InlineData(new[] { "develop", null }, "develop", null)]
    [InlineData(new[] { "develop", "main" }, null, "MembersDiffer")]
    [InlineData(new string?[] { null, null }, null, "NoParentRecorded")]
    public async Task Without_one_parent_of_the_members_the_default_branch_is_used_and_the_reason_is_told(string?[] parents, string? candidate, string? reason)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.Ready);
        await fx.SetParentsAsync(parents);
        fx.Parent = _ => new { success = true, baseCommit = Sha, parentBranch = candidate ?? "main", parentOnOrigin = true, usedDefaultBranch = candidate is null };

        var result = await fx.AddAsync([Absent]);

        Assert.Equal(candidate, Text(Assert.Single(fx.Sent(WorkerHubMethods.ResolveFeatureBase)), "candidateParentBranch"));
        Assert.Equal(reason, Assert.Single(result.Repositories).UsedDefaultBranch);
    }

    /// <summary>A repository that is being added or needs repair is no member: its parent says nothing.</summary>
    [Fact]
    public async Task What_the_parent_read_did_is_in_the_answer_and_only_members_give_the_candidate()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetParentsAsync("develop");
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair, parent: "other");
        fx.Parent = _ => new { success = true, baseCommit = Sha, parentBranch = "main", parentOnOrigin = true, usedDefaultBranch = true, localOnlyCommits = 2, published = true };

        var added = Assert.Single((await fx.AddAsync([Absent])).Repositories);

        Assert.Equal("develop", Text(Assert.Single(fx.Sent(WorkerHubMethods.ResolveFeatureBase)), "candidateParentBranch"));
        Assert.Equal(("NoSuchBranch", 2, "main"), (added.UsedDefaultBranch, added.LocalOnlyCommits, added.PublishedParent));
    }

    [Theory]
    [InlineData("v1", false)]
    [InlineData(null, true)]
    public async Task A_repository_on_a_tag_or_read_only_joins_detached(string? tag, bool readOnly)
    {
        await using var fx = await Fixture.StartAsync();
        await using (var db = await fx.DbAsync())
            await db.WorkspaceRepositories.Where(l => l.Repository!.RepositoryName == Absent).ExecuteUpdateAsync(s => s.SetProperty(l => l.IsReference, readOnly));
        fx.Parent = _ => new { success = true, baseCommit = Sha, detached = true, tag, sourceBranch = tag is null ? "main" : null };

        var added = Assert.Single((await fx.AddAsync([Absent])).Repositories);

        Assert.Equal((FeatureAdditionStatus.Succeeded, tag, (string?)null), (added.Status, added.Branch, added.ParentBranch));
        Assert.Equal(readOnly, Assert.Single(fx.Sent(WorkerHubMethods.ResolveFeatureBase)).GetProperty("readOnly").GetBoolean());
        Assert.True(Assert.Single(fx.Sent(WorkerHubMethods.CreateGitWorktree)).GetProperty("detach").GetBoolean());
        await using var read = await fx.DbAsync();
        var row = await read.WorkspaceFeatureRepositories.SingleAsync(r => r.WorkspaceRepository!.Repository!.RepositoryName == Absent);
        Assert.Equal((tag, readOnly, readOnly ? "main" : null, null), (row.PinnedTag, row.IsReferenceSnapshot, row.SourceBranchName, row.ParentBranchName));
        Assert.DoesNotContain(Feature, await fx.BranchNamesAsync(Absent, isRemote: false));
    }

    [Theory]
    [InlineData(ResolveFeatureBaseRefusals.Collision, FeatureAdditionStatus.Blocked, "Collision", "AskUser")]
    [InlineData(ResolveFeatureBaseRefusals.FetchFailed, FeatureAdditionStatus.Blocked, "FetchFailed", "RetrySameCall")]
    [InlineData(ResolveFeatureBaseRefusals.NoToken, FeatureAdditionStatus.Blocked, "NoConnectorToken", "AskUser")]
    [InlineData(ResolveFeatureBaseRefusals.UnpushedCommits, FeatureAdditionStatus.Blocked, "UnpushedCommits", "PushParentBranch")]
    [InlineData(ResolveFeatureBaseRefusals.PublicationRequired, FeatureAdditionStatus.Blocked, "PublicationRequired", "PushParentBranch")]
    [InlineData(ResolveFeatureBaseRefusals.Failed, FeatureAdditionStatus.Failed, "ParentNotRead", "RetrySameCall")]
    public async Task A_repository_whose_parent_is_refused_gets_no_row_and_the_others_go_on(
        string refusal, FeatureAdditionStatus status, string reason, string nextAction)
    {
        await using var fx = await Fixture.StartAsync();
        fx.Parent = name => name == Absent
            ? new { success = false, refusal, errorMessage = "Why it was refused." }
            : new { success = true, baseCommit = Sha, parentBranch = "main", parentOnOrigin = true };

        var result = await fx.AddAsync([Absent, Other]);

        Assert.False(result.Success);
        var refused = result.Repositories.Single(r => r.RepositoryName == Absent);
        Assert.Equal((status, reason, nextAction, "Why it was refused."), (refused.Status, refused.Reason, refused.NextAction, refused.Message));
        Assert.Null(await fx.RowAsync(Absent));
        Assert.Equal(FeatureAdditionStatus.Succeeded, result.Repositories.Single(r => r.RepositoryName == Other).Status);
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Other));
    }

    /// <summary>A full creation takes an archived repository as it is too: nobody can push its parent branch.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_archived_repository_joins_with_a_parent_that_is_not_published(bool isArchived)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetParentsAsync("develop");
        await using (var db = await fx.DbAsync())
            await db.Repositories.Where(r => r.RepositoryName == Absent).ExecuteUpdateAsync(s => s.SetProperty(r => r.Archived, isArchived));
        fx.Parent = _ => new { success = true, baseCommit = Sha, parentBranch = "develop", parentNotPublished = isArchived, parentOnOrigin = !isArchived };

        var added = Assert.Single((await fx.AddAsync([Absent])).Repositories);

        var asked = Assert.Single(fx.Sent(WorkerHubMethods.ResolveFeatureBase));
        Assert.Equal((isArchived, !isArchived), (asked.GetProperty("cannotBePushed").GetBoolean(), asked.GetProperty("publishParentBranch").GetBoolean()));
        Assert.Equal(
            (FeatureAdditionStatus.Succeeded, "develop", isArchived ? "develop" : null, (string?)null),
            (added.Status, added.ParentBranch, added.UnpublishedParent, added.PublishedParent));
        Assert.Equal(!isArchived, (await fx.BranchNamesAsync(Absent, isRemote: true)).Contains("origin/develop"));
    }

    [Theory]
    [InlineData("develop")]
    [InlineData(null)]
    public async Task A_parent_that_is_only_the_checked_out_branch_is_not_called_the_default_branch(string? memberParent)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetParentsAsync(memberParent);
        fx.Parent = _ => new { success = true, baseCommit = Sha, parentBranch = "work", usedCheckedOutBranch = true };

        Assert.Equal("CheckedOutBranch", Assert.Single((await fx.AddAsync([Absent])).Repositories).UsedDefaultBranch);
    }

    /// <summary>Somebody committed on the branch that an earlier try left. The same call can never succeed.</summary>
    [Fact]
    public async Task A_retry_whose_branch_has_moved_asks_the_person()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.Pending);
        fx.Worktree = _ => "The branch has moved.";
        fx.WorktreeErrorCode = CreateGitWorktreeErrorCodes.BranchNotAtBase;

        var refused = Assert.Single((await fx.AddAsync([Absent])).Repositories);

        Assert.Equal((FeatureAdditionStatus.Failed, "Collision", "AskUser", "The branch has moved."), (refused.Status, refused.Reason, refused.NextAction, refused.Message));
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, "The branch has moved."), await fx.RowAsync(Absent));
    }

    /// <summary>A member can have commits of its own, so Repair takes its branch as it is. One that never was a member cannot.</summary>
    [Fact]
    public async Task Only_a_repository_that_was_never_a_member_must_start_at_its_base()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.Pending);
        await fx.AddAsync([Absent]);
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.Pending);
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair);
        await fx.SetPathAsync(Other, @"C:\wt\other");
        await fx.RepairAsync();

        Assert.Equal(
            [(false, true), (false, true), (true, false)],
            fx.Sent(WorkerHubMethods.CreateGitWorktree)
                .Select(a => (IsMember: Text(a, "worktreePath") == @"C:\wt\other", AtBase: a.GetProperty("requireBranchAtBase").GetBoolean())).Order());
    }

    [Fact]
    public async Task One_that_fails_stays_out_with_its_reason_and_the_same_call_finishes_it_from_the_stored_values()
    {
        await using var fx = await Fixture.StartAsync();
        fx.Worktree = path => path.EndsWith(Absent, StringComparison.Ordinal) ? "The disk is full." : null;

        var first = await fx.AddAsync([Absent, Other]);

        var failed = first.Repositories.Single(r => r.RepositoryName == Absent);
        Assert.Equal((FeatureAdditionStatus.Failed, "WorktreeFailed", "RetrySameCall", "The disk is full.", null), (failed.Status, failed.Reason, failed.NextAction, failed.Message, failed.Folder));
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, "The disk is full."), await fx.RowAsync(Absent));
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Other));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);

        // Origin moved on, and the Worker is not asked again: the row says where the repository starts.
        fx.Worktree = _ => null;
        fx.Parent = _ => new { success = true, baseCommit = new string('b', 40), parentBranch = "newer", parentOnOrigin = true };
        fx.Ctx.WorkerBridge.Calls.Clear();
        var second = await fx.AddAsync([Absent, Other]);

        Assert.True(second.Success, second.Error);
        Assert.Equal([FeatureAdditionStatus.Succeeded, FeatureAdditionStatus.NoOp], second.Repositories.Select(r => r.Status));
        var created = Assert.Single(fx.Sent(WorkerHubMethods.CreateGitWorktree));
        Assert.Equal((Sha, "main"), (Text(created, "baseCommitSha"), Text(created, "divergenceBaseBranch")));
        Assert.Empty(fx.Sent(WorkerHubMethods.ResolveFeatureBase));
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Absent));
    }

    [Theory]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair, "NeedsRepair", "Repair")]
    [InlineData(WorkspaceFeatureRepositoryState.Removing, "FeatureRemoving", "AskUser")]
    [InlineData(WorkspaceFeatureRepositoryState.Removed, "FeatureRemoving", "AskUser")]
    public async Task A_repository_that_was_a_member_is_not_added_again(WorkspaceFeatureRepositoryState state, string reason, string nextAction)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetRowAsync(Absent, state);

        var refused = Assert.Single((await fx.AddAsync([Absent])).Repositories);

        Assert.Equal((FeatureAdditionStatus.Blocked, reason, nextAction), (refused.Status, refused.Reason, refused.NextAction));
        Assert.Equal(state, (await fx.RowAsync(Absent))!.Value.State);
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
    }

    [Fact]
    public async Task Members_are_answered_while_another_operation_holds_the_Feature_and_a_new_repository_is_refused()
    {
        await using var fx = await Fixture.StartAsync();
        await using var commit = Held.Start(fx);

        var members = await fx.AddAsync([Member]);
        var refused = await fx.AddAsync([Member, Absent]);

        Assert.True(members.Success);
        Assert.Equal(FeatureAdditionStatus.NoOp, Assert.Single(members.Repositories).Status);
        Assert.Equal(("RetrySameCall", 0), (refused.NextAction, refused.Repositories.Count));
        Assert.Null(await fx.RowAsync(Absent));
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
    }

    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, "Repair")]
    [InlineData(WorkspaceFeatureLifecycleState.Creating, "Wait")]
    [InlineData(WorkspaceFeatureLifecycleState.CreatingScoped, "CreateWithDifferentName")]
    [InlineData(WorkspaceFeatureLifecycleState.Removing, "Wait")]
    public async Task A_Feature_that_is_not_ready_takes_no_repository_and_retries_none(WorkspaceFeatureLifecycleState lifecycle, string nextAction)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.Pending);
        await fx.SetLifecycleAsync(lifecycle);

        var refused = await fx.AddAsync([Absent, Other]);

        Assert.False(refused.Success);
        Assert.Equal((nextAction, 0), (refused.NextAction, refused.Repositories.Count));
        Assert.Null(await fx.RowAsync(Absent));
        Assert.Equal(WorkspaceFeatureRepositoryState.Pending, (await fx.RowAsync(Other))!.Value.State);
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wrong_id_or_no_id_changes_nothing(bool isWrong)
    {
        await using var fx = await Fixture.StartAsync();

        var refused = await fx.AddIdsAsync(isWrong ? [(await fx.LinkAsync(Absent)).RepositoryId, 9999] : []);

        Assert.Equal("FixArguments", refused.NextAction);
        Assert.Equal(isWrong, refused.Error!.Contains("9999", StringComparison.Ordinal));
        Assert.Null(await fx.RowAsync(Absent));
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
    }

    [Fact]
    public async Task Without_a_Worker_nothing_is_changed()
    {
        await using var fx = await Fixture.StartAsync();
        fx.Ctx.WorkerBridge.IsWorkerConnected = false;

        var refused = await fx.AddAsync([Absent]);

        Assert.NotNull(refused.Error);
        Assert.Null(await fx.RowAsync(Absent));
    }

    /// <summary>The version stage of a new Feature holds the barrier for minutes. A caller that waits holds nothing.</summary>
    [Fact]
    public async Task During_the_version_stage_the_answer_is_Wait_and_a_commit_can_start()
    {
        await using var fx = await Fixture.StartAsync();
        FeatureAdditionResult waiting;
        using (fx.Ctx.Resolve<FeatureFinalizationCoordinator>().Arm(fx.ContextId.Value))
        {
            // Answered without the lock: a start would refuse a commit for a moment.
            await using (var scope = fx.Ctx.CreateScope())
            {
                var answer = await scope.ServiceProvider.GetRequiredService<FeatureAdmissionService>()
                    .AnswerWithoutLockAsync(fx.Ctx.WorkspaceId, fx.ContextId, [(await fx.LinkAsync(Absent)).RepositoryId]);
                Assert.Equal("Wait", answer?.NextAction);
            }
            waiting = await fx.AddAsync([Absent]);
            Assert.False(fx.Ctx.Resolve<IWorkspaceOperationLock>().IsContextBusy(fx.ContextId));
            await using var commit = Held.Start(fx);
        }

        Assert.Equal(("Wait", 0), (waiting.NextAction, waiting.Repositories.Count));
        Assert.Null(await fx.RowAsync(Absent));
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
        Assert.True((await fx.AddAsync([Absent])).Success);
    }

    /// <summary>The Worker syncs a new worktree by itself, and a person can commit in a member meanwhile. Both are applied after the addition.</summary>
    [Fact]
    public async Task A_hook_sync_that_arrives_during_the_addition_waits_for_the_final_state()
    {
        await using var fx = await Fixture.StartAsync();
        var barrier = fx.Ctx.Resolve<FeatureFinalizationCoordinator>();
        var pause = fx.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>();
        Task<WorkspaceFeatureRepositoryState>? hook = null;
        var hookRanEarly = true;
        var paused = false;
        fx.Worktree = _ =>
        {
            hook = AfterBarrierAsync();
            hookRanEarly = hook.IsCompleted;
            paused = pause.IsPaused(fx.ContextId.Value);
            return null;
        };

        await fx.AddAsync([Absent]);

        Assert.False(hookRanEarly);
        Assert.True(paused);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, await hook!.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(barrier.IsFinalizing(fx.ContextId.Value));
        Assert.False(pause.IsPaused(fx.ContextId.Value));

        async Task<WorkspaceFeatureRepositoryState> AfterBarrierAsync()
        {
            await barrier.WaitForFinalizationAsync(fx.ContextId.Value);
            return (await fx.RowAsync(Absent))!.Value.State;
        }
    }

    [Fact]
    public async Task An_aborted_addition_keeps_the_intent_with_the_reason_and_gives_the_lock_back()
    {
        await using var fx = await Fixture.StartAsync();
        using var abort = new CancellationTokenSource();
        fx.Worktree = _ =>
        {
            abort.Cancel();
            abort.Token.ThrowIfCancellationRequested();
            return null;
        };

        var stopped = Assert.Single((await fx.AddAsync([Absent], abort.Token)).Repositories);

        Assert.Equal((FeatureAdditionStatus.Failed, "RetrySameCall"), (stopped.Status, stopped.NextAction));
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, stopped.Message), await fx.RowAsync(Absent));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);
        fx.Worktree = _ => null;
        Assert.True((await fx.AddAsync([Absent])).Success);
    }

    [Fact]
    public async Task Repair_of_a_repository_that_was_never_a_member_does_not_change_the_Feature()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.Pending);
        fx.Worktree = _ => "The disk is full.";

        var repaired = await fx.RepairAsync();

        Assert.True(repaired.Success, repaired.Error);
        Assert.Equal([Absent], repaired.StillAdmitting);
        Assert.Equal("The disk is full.", repaired.Repositories.Single(r => r.RepositoryName == Absent).Message);
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, "The disk is full."), await fx.RowAsync(Absent));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);

        fx.Worktree = _ => null;
        Assert.Empty((await fx.RepairAsync()).StillAdmitting);
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Absent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repair_follows_the_members_only(bool memberFails)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.Pending);
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair);
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);
        // SetRowAsync gives the rows one path, and the member needs its own.
        await fx.SetPathAsync(Other, @"C:\wt\other");
        fx.Worktree = path => path == @"C:\wt\other" ? memberFails ? "The member failed." : null : "The addition failed.";

        var repaired = await fx.RepairAsync();

        Assert.Equal((!memberFails, memberFails ? "The member failed." : null), (repaired.Success, repaired.Error));
        Assert.Equal([Absent], repaired.StillAdmitting);
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, "The addition failed."), await fx.RowAsync(Absent));
        Assert.Equal(memberFails ? WorkspaceFeatureRepositoryState.NeedsRepair : WorkspaceFeatureRepositoryState.Ready, (await fx.RowAsync(Other))!.Value.State);
        Assert.Equal(memberFails ? WorkspaceFeatureLifecycleState.NeedsRepair : WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);
    }

    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.Creating)]
    [InlineData(WorkspaceFeatureLifecycleState.Removing)]
    public async Task Repair_waits_for_a_creation_and_a_removal(WorkspaceFeatureLifecycleState lifecycle)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.NeedsRepair);
        await fx.SetLifecycleAsync(lifecycle);

        var refused = await fx.RepairAsync();

        Assert.False(refused.Success);
        Assert.Contains("Wait", refused.Error, StringComparison.Ordinal);
        Assert.Equal(lifecycle, (await fx.FeatureAsync()).LifecycleState);
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
    }

    /// <summary>One stored state is a creation that runs, or what a failed one left; the lock of the Workspace tells them apart.</summary>
    [Theory]
    [InlineData(true, "Wait", "still being created")]
    [InlineData(false, "CreateWithDifferentName", "different name")]
    public async Task A_creation_of_chosen_repositories_is_waited_for_and_what_it_left_is_not_repaired(bool isRunning, string nextAction, string text)
    {
        await using var fx = await Fixture.StartAsync();
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.CreatingScoped);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IWorkspaceLockedOperation? creation = null;
        if (isRunning)
            Assert.True(fx.Ctx.Resolve<IWorkspaceOperationLock>().TryStartStructural(fx.Ctx.WorkspaceId, "create-feature", "test", "Creating...", (_, _) => release.Task, out creation));

        var addition = await fx.AddAsync([Absent]);
        var repair = await fx.RepairAsync();
        release.SetResult();
        if (creation is not null)
            await creation.WhenCompleted;

        Assert.Equal((nextAction, false), (addition.NextAction, repair.Success));
        Assert.Contains(text, addition.Error, StringComparison.Ordinal);
        Assert.Contains(text, repair.Error, StringComparison.Ordinal);
        Assert.Equal(WorkspaceFeatureLifecycleState.CreatingScoped, (await fx.FeatureAsync()).LifecycleState);
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
    }

    /// <summary>A removal that began after the first look, and before the lock was taken.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_changed_before_the_lock_was_taken_is_seen_under_the_lock(bool isRepair)
    {
        await using var fx = await Fixture.StartAsync(ResolverWithChange.Register);
        await fx.SetRowAsync(Other, isRepair ? WorkspaceFeatureRepositoryState.NeedsRepair : WorkspaceFeatureRepositoryState.Pending);
        var looks = 0;
        ResolverWithChange.AfterLook.Value = async () =>
        {
            if (Interlocked.Increment(ref looks) == 1)
                await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.Removing);
        };

        var error = isRepair ? (await fx.RepairAsync()).Error : (await fx.AddAsync([Other])).Error;

        Assert.Contains("being removed", error, StringComparison.Ordinal);
        Assert.Equal(2, looks);
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
        Assert.Equal(WorkspaceFeatureLifecycleState.Removing, (await fx.FeatureAsync()).LifecycleState);
    }

    /// <summary>The real resolver; after each look at the context it runs <see cref="AfterLook"/>.</summary>
    public class ResolverWithChange : System.Reflection.DispatchProxy
    {
        public static readonly AsyncLocal<Func<Task>?> AfterLook = new();
        private IWorkspaceFeatureContextResolver _resolver = null!;

        public static void Register(IServiceCollection services) => services.AddScoped<IWorkspaceFeatureContextResolver>(sp =>
            Around(ActivatorUtilities.CreateInstance<WorkspaceFeatureContextResolver>(sp)));

        private static IWorkspaceFeatureContextResolver Around(IWorkspaceFeatureContextResolver resolver)
        {
            var proxy = Create<IWorkspaceFeatureContextResolver, ResolverWithChange>();
            ((ResolverWithChange)(object)proxy)._resolver = resolver;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            var result = method!.Invoke(_resolver, args);
            return method.Name == nameof(IWorkspaceFeatureContextResolver.GetRequiredAsync) && AfterLook.Value is { } change
                ? ThenAsync((Task<WorkspaceFeatureContextInfo>)result!, change)
                : result;
        }

        private static async Task<WorkspaceFeatureContextInfo> ThenAsync(Task<WorkspaceFeatureContextInfo> look, Func<Task> change)
        {
            var info = await look;
            await change();
            return info;
        }
    }

    [Fact]
    public async Task A_creation_with_chosen_repositories_looks_at_no_other_and_adds_the_Workspace_repository()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.Ctx.MutateLinkAsync(l => l.Role = WorkspaceRepositoryRole.Workspace);
        // The one that is not chosen cannot be read and would fail every check.
        await fx.RespondToHeadsAsync([Member, Other], collisions: []);

        var result = await fx.CreateAsync("scoped", [Other]);

        Assert.True(result.Success, result.Error);
        Assert.Equal([Member, Other], await fx.RowNamesAsync(result.ContextId!.Value));
        Assert.All(fx.Sent(WorkerHubMethods.GetHeadCommits), a => Assert.DoesNotContain(Absent, a.GetRawText(), StringComparison.Ordinal));
        Assert.Equal([StorageRoot + @"\scoped", StorageRoot + @"\scoped\" + Other], fx.Sent(WorkerHubMethods.CreateGitWorktree).Select(a => Text(a, "worktreePath")));
    }

    [Fact]
    public async Task A_creation_is_refused_when_one_chosen_repository_has_the_branch()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.RespondToHeadsAsync([Member, Other], collisions: [Other]);

        var result = await fx.CreateAsync("scoped", [Member, Other]);

        Assert.Equal((false, "BranchExists", null), (result.Success, result.Condition, result.ContextId));
        await using var db = await fx.DbAsync();
        Assert.False(await db.WorkspaceFeatures.AnyAsync(f => f.Name == "scoped"));
        Assert.Empty(fx.Sent(WorkerHubMethods.CreateGitWorktree));
    }

    [Fact]
    public async Task A_chosen_repository_that_fails_stays_out_and_the_new_Feature_is_ready()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.RespondToHeadsAsync([Member, Other], collisions: []);
        fx.Worktree = path => path.EndsWith(Other, StringComparison.Ordinal) ? "The disk is full." : null;

        var result = await fx.CreateAsync("scoped", [Member, Other]);

        Assert.True(result.Success, result.Error);
        await using var db = await fx.DbAsync();
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await db.WorkspaceFeatures.SingleAsync(f => f.Name == "scoped")).LifecycleState);
        var rows = await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == result.ContextId!.Value.Value)
            .OrderBy(r => r.WorkspaceRepositoryId).Select(r => new { r.State, r.LastError }).ToListAsync();
        Assert.Equal([(WorkspaceFeatureRepositoryState.Ready, null), (WorkspaceFeatureRepositoryState.Pending, "The disk is full.")], rows.Select(r => (r.State, r.LastError)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_creation_with_a_wrong_id_or_none_creates_nothing(bool isWrong)
    {
        await using var fx = await Fixture.StartAsync();
        await using var scope = fx.Ctx.CreateScope();
        var operations = (WorkspaceFeatureOperations)scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();

        var result = await operations.CreateFeatureWithRepositoriesAsync(fx.Ctx.WorkspaceId, "scoped", isWrong ? [fx.Ctx.RepositoryId, 9999] : []);

        Assert.Equal((false, "InvalidRepositories"), (result.Success, result.Condition));
        await using var db = await fx.DbAsync();
        Assert.False(await db.WorkspaceFeatures.AnyAsync(f => f.Name == "scoped"));
    }

    private static string? Text(JsonElement args, string name) =>
        args.GetProperty(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    /// <summary>An operation that runs until it is disposed.</summary>
    private sealed class Held : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IWorkspaceLockedOperation _operation = null!;

        public static Held Start(Fixture fx, WorkspaceFeatureContextId? context = null)
        {
            var held = new Held();
            Assert.True(fx.Ctx.Resolve<IWorkspaceOperationLock>().TryStartContext(
                context ?? fx.ContextId, fx.Ctx.WorkspaceId, "commit", "test", "Committing...", (_, _) => held._release.Task, out held._operation));
            return held;
        }

        public async ValueTask DisposeAsync()
        {
            _release.SetResult();
            await _operation.WhenCompleted;
        }
    }

    /// <summary>A Ready Feature with graymoon-api. The Workspace has absent-lib and graymoon-ui too.</summary>
    private sealed partial class Fixture : IAsyncDisposable
    {
        public required SyncStateTestContext Ctx { get; init; }

        public required WorkspaceFeatureContextId ContextId { get; init; }

        /// <summary>The answer of ResolveFeatureBase per repository name.</summary>
        public Func<string, object> Parent { get; set; } = _ => new { success = true, baseCommit = Sha, parentBranch = "main", parentOnOrigin = true };

        /// <summary>The error of CreateGitWorktree per folder, or null for a worktree.</summary>
        public Func<string, string?> Worktree { get; set; } = _ => null;

        public string? WorktreeErrorCode { get; set; }

        /// <summary>The worktree was there already, so nobody knows what was done in it.</summary>
        public bool WorktreeExisted { get; set; }

        /// <summary>The answer of the project scan per repository name. A Workspace without project discovery never asks.</summary>
        public Func<string, WorkerCommandResponse> Scan { get; set; } = _ => new WorkerCommandResponse(true, new { projects = Array.Empty<object>() }, null);

        public static async Task<Fixture> StartAsync(Action<IServiceCollection>? configureServices = null)
        {
            var ctx = await SyncStateTestContext.CreateAsync(configureServices: configureServices);
            await using var scope = ctx.CreateScope();
            var (contextId, _, _) = await FeatureMembershipPathTests.SeedPartialFeatureAsync(ctx, scope);
            var fixture = new Fixture { Ctx = ctx, ContextId = contextId };
            await using var db = await fixture.DbAsync();
            var other = new Repository
            {
                ConnectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync(),
                RepositoryName = Other,
                OrgName = "acme",
                Visibility = "Public",
                CloneUrl = "https://github.com/acme/graymoon-ui.git",
            };
            db.Repositories.Add(other);
            await db.SaveChangesAsync();
            db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { WorkspaceId = ctx.WorkspaceId, RepositoryId = other.RepositoryId, BranchName = "main", DefaultBranchName = "main" });
            await db.SaveChangesAsync();
            await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.ManagedFeatureStorageRoot, StorageRoot));

            ctx.WorkerBridge.Respond(WorkerHubMethods.ResolveFeatureBase, args =>
                new WorkerCommandResponse(true, fixture.Parent(Text(JsonSerializer.SerializeToElement(args), "repositoryName")!), null));
            ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args =>
            {
                var path = Text(JsonSerializer.SerializeToElement(args), "worktreePath")!;
                var error = fixture.Worktree(path);
                return new WorkerCommandResponse(true, new { success = error is null, errorMessage = error, errorCode = error is null ? null : fixture.WorktreeErrorCode, worktreePath = error is null ? path : null, alreadyExisted = fixture.WorktreeExisted }, null);
            });
            ctx.WorkerBridge.Respond(ProjectScan, args => fixture.Scan(Text(JsonSerializer.SerializeToElement(args), "repositoryName")!));
            ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = true, exists = true, isFinished = true });
            return fixture;
        }

        public Task<AppDbContext> DbAsync() => Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

        public IReadOnlyList<JsonElement> Sent(string command) =>
            [.. Ctx.WorkerBridge.Calls.Where(c => c.Command == command).Select(c => JsonSerializer.SerializeToElement(c.Args))];

        public async Task<FeatureAdditionResult> AddAsync(string[] names, CancellationToken cancellationToken = default)
        {
            await using var db = await DbAsync();
            return await AddIdsAsync(
                await db.Repositories.Where(r => names.Contains(r.RepositoryName)).Select(r => r.RepositoryId).ToArrayAsync(CancellationToken.None), cancellationToken);
        }

        public async Task<FeatureAdditionResult> AddIdsAsync(int[] ids, CancellationToken cancellationToken = default)
        {
            await using var scope = Ctx.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<FeatureAdmissionService>()
                .AddRepositoriesAsync(Ctx.WorkspaceId, ContextId, ids, publishParentBranches: true, cancellationToken: cancellationToken);
        }

        public async Task<RepairFeatureResult> RepairAsync()
        {
            await using var scope = Ctx.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RepairFeatureAsync(ContextId);
        }

        public async Task<CreateFeatureResult> CreateAsync(string name, string[] repositories)
        {
            await using var db = await DbAsync();
            var ids = await db.Repositories.Where(r => repositories.Contains(r.RepositoryName)).Select(r => r.RepositoryId).ToListAsync();
            await using var scope = Ctx.CreateScope();
            return await ((WorkspaceFeatureOperations)scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>())
                .CreateFeatureWithRepositoriesAsync(Ctx.WorkspaceId, name, ids);
        }

        public async Task RespondToHeadsAsync(string[] readable, string[] collisions, string? notOnOrigin = null)
        {
            Ctx.WorkerBridge.Respond(WorkerHubMethods.GetHeadCommits, new
            {
                commits = readable.ToDictionary(r => r, _ => Sha),
                branches = readable.ToDictionary(r => r, _ => "main"),
                branchCollisions = collisions.ToDictionary(r => r, _ => new[] { "scoped" }),
                hasOrigin = readable.ToDictionary(r => r, _ => true),
                branchTrackedOnOrigin = readable.ToDictionary(r => r, r => r != notOnOrigin),
            });
            await Ctx.StoreHeadSnapshotAsCurrentStateAsync();
        }

        public async Task<(WorkspaceFeatureRepositoryState State, string? LastError)?> RowAsync(string name)
        {
            await using var db = await DbAsync();
            var row = await db.WorkspaceFeatureRepositories.AsNoTracking().SingleOrDefaultAsync(
                r => r.WorkspaceFeatureContextId == ContextId.Value && r.WorkspaceRepository!.Repository!.RepositoryName == name);
            return row is null ? null : (row.State, row.LastError);
        }

        public async Task<List<string>> RowNamesAsync(WorkspaceFeatureContextId contextId)
        {
            await using var db = await DbAsync();
            return await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == contextId.Value)
                .Select(r => r.WorkspaceRepository!.Repository!.RepositoryName).OrderBy(n => n).ToListAsync();
        }

        public async Task<WorkspaceRepositoryLink> LinkAsync(string name)
        {
            await using var db = await DbAsync();
            return await db.WorkspaceRepositories.AsNoTracking().SingleAsync(l => l.Repository!.RepositoryName == name);
        }

        public async Task<List<string>> BranchNamesAsync(string name, bool isRemote)
        {
            await using var db = await DbAsync();
            return await db.RepositoryBranches.Where(b => b.WorkspaceRepository!.Repository!.RepositoryName == name && b.IsRemote == isRemote)
                .Select(b => b.BranchName).ToListAsync();
        }

        public async Task<WorkspaceFeature> FeatureAsync()
        {
            await using var db = await DbAsync();
            return await db.WorkspaceFeatures.AsNoTracking().SingleAsync(f => f.Name == Feature);
        }

        public async Task<int?> SelectedAsync()
        {
            await using var scope = Ctx.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<IWorkspaceSelectedFeatureContextService>().GetSelectedAsync(Ctx.WorkspaceId))?.Value;
        }

        public async Task SetLifecycleAsync(WorkspaceFeatureLifecycleState lifecycle)
        {
            await using var db = await DbAsync();
            await db.WorkspaceFeatures.ExecuteUpdateAsync(s => s.SetProperty(f => f.LifecycleState, lifecycle));
        }

        public async Task SetRowAsync(string name, WorkspaceFeatureRepositoryState state, string? parent = null)
        {
            var link = await LinkAsync(name);
            await FeatureMembershipPathTests.SetRowAsync(Ctx, ContextId, link.WorkspaceRepositoryId, state);
            await using var db = await DbAsync();
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceRepositoryId == link.WorkspaceRepositoryId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ParentBranchName, parent));
        }

        public async Task SetPathAsync(string name, string path)
        {
            var link = await LinkAsync(name);
            await using var db = await DbAsync();
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceRepositoryId == link.WorkspaceRepositoryId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.WorktreePath, path));
        }

        /// <summary>The recorded parent branch of the members, in the order of their rows.</summary>
        public async Task SetParentsAsync(params string?[] parents)
        {
            await using var db = await DbAsync();
            var ids = await db.WorkspaceFeatureRepositories.Where(r => r.State == WorkspaceFeatureRepositoryState.Ready)
                .OrderBy(r => r.WorkspaceFeatureRepositoryId).Select(r => r.WorkspaceFeatureRepositoryId).ToListAsync();
            Assert.Equal(parents.Length, ids.Count);
            foreach (var (id, parent) in ids.Zip(parents))
                await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureRepositoryId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.ParentBranchName, parent));
        }

        public ValueTask DisposeAsync() => Ctx.DisposeAsync();
    }
}
