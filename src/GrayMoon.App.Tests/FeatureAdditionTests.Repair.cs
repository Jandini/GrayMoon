using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Tests.Mcp;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests;

/// <summary><c>gm_feature_repair</c> over the real Repair, lock and journal (R39).</summary>
public sealed partial class FeatureAdditionTests
{
    [Fact]
    public async Task An_agent_repairs_a_member_that_lost_its_worktree_and_reads_the_same_receipt_later()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair);
        await fx.SetPathAsync(Other, StorageRoot + @"\partial\" + Other);
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);

        var receipt = await fx.CallRepairAsync(key: "one");

        Assert.Equal(
            ("settled", "Succeeded", "none", fx.ContextId.Value, "feature.repair"),
            (receipt.Str("state"), receipt.Str("outcome"), receipt.Str("nextAction"), receipt.GetProperty("contextId").GetInt32(), receipt.Str("intent")));
        Assert.Equal(StorageRoot + @"\partial", receipt.GetProperty("feature").Str("rootFolder"));
        // The member that was fine is not a target.
        var target = Assert.Single(receipt.GetProperty("targets").EnumerateArray());
        var detail = target.GetProperty("detail");
        Assert.Equal(
            (Other, "Succeeded", (await fx.LinkAsync(Other)).RepositoryId, StorageRoot + @"\partial\" + Other, Feature),
            (target.Str("target"), target.Str("status"), detail.GetProperty("repositoryId").GetInt32(), detail.Str("folder"), detail.Str("branch")));
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Other));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);
        Assert.Empty(fx.Sent(WorkerHubMethods.RemoveGitWorktree));

        var stored = await fx.Ctx.Resolve<OperationJournal>().GetAsync(new OperationId(receipt.Str("operationId")!));
        var later = JsonSerializer.SerializeToElement(McpReceipt.From(stored!), McpResult.JsonOptions);
        foreach (var part in new[] { "targets", "feature", "nextAction", "summary", "outcome", "counts", "contextId" })
            Assert.Equal(receipt.GetProperty(part).GetRawText(), later.GetProperty(part).GetRawText());

        var again = await fx.CallRepairAsync();
        Assert.Equal(("NoOp", "none", false), (again.Str("outcome"), again.Str("nextAction"), again.TryGetProperty("targets", out _)));
        // Whatever became of the Feature since, the key has its first answer.
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.Removing);
        Assert.Equal("Succeeded", (await fx.CallRepairAsync(key: "one")).Str("outcome"));
    }

    [Fact]
    public async Task A_Ready_Feature_with_a_deleted_worktree_is_repaired()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        fx.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = true, exists = false, isFinished = false });

        var receipt = await fx.CallRepairAsync();

        Assert.Equal(("Succeeded", "Succeeded"), (receipt.Str("outcome"), Target(receipt, Member).Str("status")));
        Assert.Single(fx.Sent(WorkerHubMethods.CreateGitWorktree));
    }

    /// <summary>The members are fine, and only the Feature says that it needs repair.</summary>
    [Fact]
    public async Task A_Feature_that_needs_repair_without_such_a_repository_is_repaired_too()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);

        Assert.Equal("Succeeded", (await fx.CallRepairAsync()).Str("outcome"));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);
    }

    [Theory]
    [InlineData(false, "Failed")]
    [InlineData(true, "Partial")]
    public async Task A_repository_that_fails_again_is_for_the_user(bool isOtherRepaired, string outcome)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair);
        await fx.SetPathAsync(Other, StorageRoot + @"\partial\" + Other);
        if (isOtherRepaired)
            await fx.SetRowAsync(Member, WorkspaceFeatureRepositoryState.NeedsRepair);
        // Pending in a Feature that is not Ready: the addition is refused there, so this one is for the user too.
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.Pending);
        await fx.SetPathAsync(Absent, StorageRoot + @"\partial\" + Absent);
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);
        fx.Worktree = path => path.EndsWith(Other, StringComparison.Ordinal) || path.EndsWith(Absent, StringComparison.Ordinal) ? "The folder is in use." : null;

        var receipt = await fx.CallRepairAsync();

        Assert.Equal((outcome, "ask_user"), (receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Contains("ask the user", receipt.Str("summary"), StringComparison.Ordinal);
        foreach (var name in new[] { Other, Absent })
        {
            var failed = Target(receipt, name);
            Assert.Equal(("Failed", "The folder is in use."), (failed.Str("status"), failed.Str("message")));
            Assert.Equal(("WorktreeFailed", "ask_user"), (failed.GetProperty("detail").Str("reason"), failed.GetProperty("detail").Str("nextAction")));
        }
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, (await fx.FeatureAsync()).LifecycleState);
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, (await fx.RowAsync(Other))!.Value.State);
    }

    /// <summary>It was never a member, so the Feature is Ready without it, and the same call tries it again.</summary>
    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.Ready, null, "Failed", "retry_same_call")]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, null, "Partial", "retry_same_call")]
    [InlineData(WorkspaceFeatureLifecycleState.Ready, CreateGitWorktreeErrorCodes.BranchNotAtBase, "Failed", "ask_user")]
    public async Task A_repository_that_is_still_being_added_and_fails_is_tried_again(
        WorkspaceFeatureLifecycleState lifecycle, string? errorCode, string outcome, string nextAction)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        // The fixture has no state row for its member. After this one nothing else is left to repair.
        await fx.CallRepairAsync();
        await fx.SetRowAsync(Absent, WorkspaceFeatureRepositoryState.Pending);
        await fx.SetPathAsync(Absent, StorageRoot + @"\partial\" + Absent);
        await fx.SetLifecycleAsync(lifecycle);
        fx.WorktreeErrorCode = errorCode;
        fx.Worktree = _ => "The disk is full.";

        var receipt = await fx.CallRepairAsync();

        Assert.Equal((outcome, nextAction), (receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Equal(nextAction, Target(receipt, Absent).GetProperty("detail").Str("nextAction"));
        Assert.Equal(nextAction == "retry_same_call", receipt.Str("summary")!.Contains("new idempotencyKey", StringComparison.Ordinal));
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync()).LifecycleState);
        Assert.Equal(WorkspaceFeatureRepositoryState.Pending, (await fx.RowAsync(Absent))!.Value.State);
    }

    [Fact]
    public async Task A_worktree_that_could_not_be_checked_is_checked_again_by_the_same_call()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        fx.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, _ => new WorkerCommandResponse(false, null, "Busy."));

        var receipt = await fx.CallRepairAsync();

        Assert.Equal(("Failed", "retry_same_call"), (receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Equal("WorktreeNotChecked", Target(receipt, Member).GetProperty("detail").Str("reason"));
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Member));
    }

    /// <summary>A repeat waits in the Worker for the first command, so nobody has to look at the operation itself.</summary>
    [Fact]
    public async Task After_a_lost_Worker_answer_a_repair_is_settled_and_the_user_is_asked()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair);
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);
        fx.Worktree = _ =>
        {
            OperationAmbient.Current!.MarkReplyLost();
            return "The Worker disconnected.";
        };

        var receipt = await fx.CallRepairAsync();

        Assert.Equal(("settled", "Failed", "ask_user"), (receipt.Str("state"), receipt.Str("outcome"), receipt.Str("nextAction")));
    }

    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.Creating, false, "FeatureNotReady", "wait")]
    [InlineData(WorkspaceFeatureLifecycleState.Removing, false, "FeatureBeingRemoved", "wait")]
    [InlineData(WorkspaceFeatureLifecycleState.CreatingScoped, false, "FeatureNotCreated", "create_with_different_name")]
    [InlineData(WorkspaceFeatureLifecycleState.CreatingScoped, true, "FeatureNotReady", "wait")]
    public async Task A_Feature_that_is_created_or_removed_is_not_repaired(
        WorkspaceFeatureLifecycleState lifecycle, bool isCreationRunning, string reason, string nextAction)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetLifecycleAsync(lifecycle);
        var end = new TaskCompletionSource();
        if (isCreationRunning)
            Assert.True(fx.Ctx.Resolve<IWorkspaceOperationLock>().TryStartStructural(fx.Ctx.WorkspaceId, "create-feature", "test", "Creating...", (_, _) => end.Task, out _));

        var refused = await fx.CallRepairAsync();
        end.SetResult();

        Assert.Equal((reason, nextAction), (refused.Str("reason"), refused.Str("nextAction")));
        await AssertNothingStartedAsync(fx);
        Assert.Equal(lifecycle, (await fx.FeatureAsync()).LifecycleState);
    }

    [Fact]
    public async Task What_Repair_cannot_do_is_refused_before_an_operation()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);

        var special = await fx.CallRepairAsync(await fx.SpecialContextAsync());
        var unknown = await fx.CallRepairAsync(new WorkspaceFeatureContextId(9999));
        fx.Ctx.WorkerBridge.IsWorkerConnected = false;
        var noWorker = await fx.CallRepairAsync();
        fx.Ctx.WorkerBridge.IsWorkerConnected = true;
        await using (var db = await fx.DbAsync())
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.RemovalOutcomeJson, "{}"));
        var unfinishedRemoval = await fx.CallRepairAsync();

        Assert.Equal(("NotAFeature", "fix_arguments"), (special.Str("reason"), special.Str("nextAction")));
        Assert.Equal(("ContextNotFound", "list_contexts"), (unknown.Str("reason"), unknown.Str("nextAction")));
        Assert.Equal(("WorkerUnavailable", "start_worker"), (noWorker.Str("reason"), noWorker.Str("nextAction")));
        Assert.Equal(("RemovalNotFinished", "ask_user"), (unfinishedRemoval.Str("reason"), unfinishedRemoval.Str("nextAction")));
        await AssertNothingStartedAsync(fx);
    }

    /// <summary>It takes the Workspace, as Create Feature does, so it does not run beside a commit in a Feature.</summary>
    [Fact]
    public async Task A_repair_does_not_start_while_the_Feature_is_in_use()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await using var commit = Held.Start(fx);

        var refused = await fx.CallRepairAsync();

        Assert.Equal(("OperationBusy", "wait"), (refused.Str("reason"), refused.Str("nextAction")));
        await AssertNothingStartedAsync(fx);
    }

    /// <summary>A Repair locks the whole Workspace, so a hold on any of its contexts stops it too. Only a person releases one.</summary>
    [Theory]
    [InlineData("feature", OperationHoldReason.UserAbort, "UserAbortPending")]
    [InlineData("workspace", OperationHoldReason.UserAbort, "UserAbortPending")]
    [InlineData("other feature", OperationHoldReason.UserAbort, "UserAbortPending")]
    [InlineData("feature", OperationHoldReason.ApprovalDenied, "ApprovalDenied")]
    public async Task While_a_person_holds_AI_work_an_agent_does_not_repair_and_the_person_can(string held, OperationHoldReason why, string reason)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetLostMemberAsync();
        var scope = held switch
        {
            "feature" => OperationScope.Context(fx.Ctx.WorkspaceId, fx.ContextId),
            "workspace" => OperationScope.Structural(fx.Ctx.WorkspaceId),
            _ => OperationScope.Context(fx.Ctx.WorkspaceId, await fx.AddFeatureAsync("second")),
        };
        fx.Ctx.Resolve<OperationHoldStore>().Place(scope, why, null, "GrayMoon");

        var refused = await fx.CallRepairAsync();

        Assert.Equal((reason, "ask_user"), (refused.Str("reason"), refused.Str("nextAction")));
        await AssertNothingStartedAsync(fx);
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, (await fx.RowAsync(Other))!.Value.State);
        Assert.True((await fx.RepairAsync()).Success);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, (await fx.RowAsync(Other))!.Value.State);
    }

    /// <summary>
    /// The looks at the Feature: of the tool, for its folder, of the operation, and under the lock. A removal that begins after
    /// the first is seen by the third, and one that begins after the third is seen under the lock only.
    /// </summary>
    [Theory]
    [InlineData(1, 3)]
    [InlineData(3, 4)]
    public async Task A_removal_that_begins_after_the_check_blocks_the_repair_that_has_started(int changeAfter, int seenAt)
    {
        await using var fx = await Fixture.StartWithToolAsync(ResolverWithChange.Register);
        await fx.SetLostMemberAsync();
        var looks = 0;
        ResolverWithChange.AfterLook.Value = async () =>
        {
            if (Interlocked.Increment(ref looks) == changeAfter)
                await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.Removing);
        };

        var receipt = await fx.CallRepairAsync();

        Assert.Equal(("settled", "Blocked", "wait"), (receipt.Str("state"), receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Contains("being removed", receipt.Str("summary"), StringComparison.Ordinal);
        Assert.Equal(seenAt, looks);
        await AssertLostMemberUntouchedAsync(fx, WorkspaceFeatureLifecycleState.Removing);
    }

    /// <summary>A removal that reserves the Feature waits for the repair that runs, and no other repair starts.</summary>
    [Fact]
    public async Task A_removal_waits_for_the_repair_and_the_next_repair_is_sent_to_the_contexts()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetLostMemberAsync();
        IContextClosing? closing = null;
        var wasQuiet = true;
        fx.Worktree = _ =>
        {
            closing = fx.BeginRemoval();
            wasQuiet = closing.WhenQuiet.IsCompleted;
            return null;
        };

        var receipt = await fx.CallRepairAsync();
        await closing!.WhenQuiet.WaitAsync(TimeSpan.FromSeconds(30));
        await fx.SetLostMemberAsync();
        fx.Ctx.WorkerBridge.Calls.Clear();
        var refused = await fx.CallRepairAsync();
        closing.Dispose();

        Assert.False(wasQuiet);
        Assert.Equal("Succeeded", receipt.Str("outcome"));
        Assert.Equal(("ContextRemoving", "list_contexts"), (refused.Str("reason"), refused.Str("nextAction")));
        await AssertLostMemberUntouchedAsync(fx, WorkspaceFeatureLifecycleState.NeedsRepair);
    }

    /// <summary>What the page gets when the lock is not given.</summary>
    [Theory]
    [InlineData(true, FeatureAdditionRefusals.ContextRemoving, FeatureAdditionNextActions.ListContexts)]
    [InlineData(false, FeatureAdditionRefusals.OperationBusy, FeatureAdditionNextActions.RetrySameCall)]
    public async Task A_repair_that_does_not_get_the_lock_says_why(bool isRemoval, string refusal, string nextAction)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetLostMemberAsync();
        RepairFeatureResult refused;
        if (isRemoval)
        {
            using var closing = fx.BeginRemoval();
            refused = await fx.RepairAsync();
        }
        else
        {
            await using var commit = Held.Start(fx);
            refused = await fx.RepairAsync();
        }

        Assert.Equal((false, refusal), (refused.Success, refused.Refusal));
        Assert.Equal(nextAction, FeatureAdditionAnswers.OfCall(refused.Refusal!));
        Assert.False(string.IsNullOrWhiteSpace(refused.Error));
        await AssertLostMemberUntouchedAsync(fx, WorkspaceFeatureLifecycleState.NeedsRepair);
        Assert.True((await fx.RepairAsync()).Success);
    }

    /// <summary>A cancel leaves what needs repair as it was. Only the cancel of a person stops the agent afterwards.</summary>
    [Theory]
    [InlineData(false, "agent_client")]
    [InlineData(true, "user_ui")]
    public async Task A_cancelled_repair_can_be_done_again_by_whoever_may(bool isByPerson, string requestedBy)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetLostMemberAsync();
        var isCancelling = true;
        fx.Ctx.WorkerBridge.RespondAsync(WorkerHubMethods.CreateGitWorktree, (args, commandToken) =>
        {
            if (isCancelling)
            {
                Assert.Equal(CancelResult.Requested, fx.Ctx.Resolve<OperationCoordinator>()
                    .RequestCancel(OperationAmbient.Current!.Id, isByPerson ? OperationActor.Human : McpOperations.Actor(Agent), null));
                // The Worker hears of it by the token of its command.
                commandToken.ThrowIfCancellationRequested();
            }

            return Task.FromResult(new WorkerCommandResponse(true, new { success = true, worktreePath = Text(JsonSerializer.SerializeToElement(args), "worktreePath") }, null));
        });

        var receipt = await fx.CallRepairAsync(key: "one");

        Assert.Equal(("settled", "Cancelled"), (receipt.Str("state"), receipt.Str("outcome")));
        Assert.Equal(requestedBy, receipt.GetProperty("cancel").Str("requestedBy"));
        Assert.Equal((WorkspaceFeatureRepositoryState.NeedsRepair, null), await fx.RowAsync(Other));
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, (await fx.FeatureAsync()).LifecycleState);

        isCancelling = false;
        var again = await fx.CallRepairAsync(key: "two");
        var holds = fx.Ctx.Resolve<OperationHoldStore>().ListActive();
        if (isByPerson)
        {
            Assert.Equal(("UserAbortPending", "ask_user"), (again.Str("reason"), again.Str("nextAction")));
            Assert.Equal((OperationHoldReason.UserAbort, receipt.Str("operationId")), (Assert.Single(holds).Reason, holds[0].OperationId?.Value));
            Assert.Single(fx.Sent(WorkerHubMethods.CreateGitWorktree));
            Assert.True((await fx.RepairAsync()).Success);
        }
        else
        {
            Assert.Empty(holds);
            Assert.Equal("Succeeded", again.Str("outcome"));
        }
        Assert.Equal((WorkspaceFeatureRepositoryState.Ready, null), await fx.RowAsync(Other));
    }

    /// <summary>The state changed between the check and the lock: the answer is a receipt, and it still says what follows.</summary>
    [Fact]
    public void A_refusal_inside_the_operation_is_a_blocked_receipt()
    {
        var report = FeatureRepairTool.ToReport(RepairFeatureResult.Refused(FeatureAdditionRefusals.FeatureBeingRemoved, "Why."), 7, @"C:\f", isCancelled: false);

        Assert.Equal((OperationOutcomeStatus.Blocked, "wait", 7), (report.Status, report.Detail!.NextAction, report.Detail.ContextId));
        Assert.StartsWith("Why.", report.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void When_the_levels_are_owed_after_a_repair_the_receipt_says_partial_and_asks_for_nothing()
    {
        var report = FeatureRepairTool.ToReport(
            new RepairFeatureResult(true, null, [new FeatureRepairRepositoryResult("Core", FeatureRepositoryOperationOutcome.Succeeded, null)]) { IsRecomputeOwed = true },
            7, @"C:\f", isCancelled: false);

        Assert.Equal((OperationOutcomeStatus.Partial, true, "none"), (report.Status, report.Detail!.Feature!.Partial, report.Detail.NextAction));
        Assert.Contains("next sync", report.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "Repaired 1 repositories. The Feature is ready. Warning: No index.")]
    [InlineData(false, "Nothing needed repair. Warning: No index.")]
    public void A_repair_with_a_warning_is_a_partial_receipt_that_asks_for_nothing(bool isRepaired, string message)
    {
        var report = FeatureRepairTool.ToReport(
            new RepairFeatureResult(true, null, [new FeatureRepairRepositoryResult("Core", isRepaired ? FeatureRepositoryOperationOutcome.Succeeded : FeatureRepositoryOperationOutcome.Skipped, null)]) { Warning = "No index." },
            7, @"C:\f", isCancelled: false);

        Assert.Equal((OperationOutcomeStatus.Partial, "none"), (report.Status, report.Detail!.NextAction));
        Assert.Equal(message, report.Message.Trim());
    }

    /// <summary>The warning is told beside what else is not done, and it takes nothing from the next action.</summary>
    [Theory]
    [InlineData(true, false, "ask_user")]
    [InlineData(false, true, "none")]
    [InlineData(true, true, "ask_user")]
    public void A_warning_stays_in_the_receipt_beside_a_failed_repository_and_owed_levels(bool isOneFailed, bool isRecomputeOwed, string nextAction)
    {
        List<FeatureRepairRepositoryResult> repositories = [new("Core", FeatureRepositoryOperationOutcome.Succeeded, null)];
        if (isOneFailed)
            repositories.Add(new("Web", FeatureRepositoryOperationOutcome.Failed, "Why.") { NextAction = FeatureAdditionNextActions.AskUser });

        var report = FeatureRepairTool.ToReport(
            new RepairFeatureResult(true, null, repositories) { Warning = "No index.", IsRecomputeOwed = isRecomputeOwed }, 7, @"C:\f", isCancelled: false);

        Assert.Equal((OperationOutcomeStatus.Partial, nextAction), (report.Status, report.Detail!.NextAction));
        Assert.Contains("Warning: No index.", report.Message, StringComparison.Ordinal);
        Assert.Equal(isOneFailed, report.Message.Contains("1 failed.", StringComparison.Ordinal));
        Assert.Equal(isRecomputeOwed, report.Message.Contains("next sync", StringComparison.Ordinal));
    }

    /// <summary>Every text that sends an agent to Repair names the tool, because nothing else on its side is called Repair.</summary>
    [Fact]
    public async Task An_addition_that_needs_Repair_first_names_the_tool()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair);
        var one = await fx.CallToolAsync([Other]);
        await fx.SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);
        var all = await fx.CallToolAsync([Absent]);

        Assert.Equal(("repair", "repair"), (one.Str("nextAction"), all.Str("nextAction")));
        Assert.Contains("gm_feature_repair", one.Str("summary"), StringComparison.Ordinal);
        Assert.Contains("gm_feature_repair", Target(one, Other).Str("message"), StringComparison.Ordinal);
        Assert.Contains("gm_feature_repair", all.Str("message"), StringComparison.Ordinal);
    }

    private static async Task AssertNothingStartedAsync(Fixture fx)
    {
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
        Assert.Empty((await fx.Ctx.Resolve<OperationJournal>().ListAsync(null, null, false, 10, null)).Items);
    }

    /// <summary>Neither the Worker nor the rows heard of the repair that was refused.</summary>
    private static async Task AssertLostMemberUntouchedAsync(Fixture fx, WorkspaceFeatureLifecycleState lifecycle)
    {
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, (await fx.RowAsync(Other))!.Value.State);
        Assert.Equal(lifecycle, (await fx.FeatureAsync()).LifecycleState);
    }

    private sealed partial class Fixture
    {
        /// <summary>graymoon-ui is a member whose worktree is gone, so the Feature needs repair.</summary>
        public async Task SetLostMemberAsync()
        {
            await SetRowAsync(Other, WorkspaceFeatureRepositoryState.NeedsRepair);
            await SetPathAsync(Other, StorageRoot + @"\partial\" + Other);
            await SetLifecycleAsync(WorkspaceFeatureLifecycleState.NeedsRepair);
        }

        /// <summary>
        /// The reservation of a removal. Not on the flow of the caller: one that an operation asks for itself does not refuse it.
        /// </summary>
        public IContextClosing BeginRemoval()
        {
            IContextClosing? closing = null;
            var removal = new Thread(() => Ctx.Resolve<OperationCoordinator>().TryBeginClosing(ContextId, Ctx.WorkspaceId, out closing));
            removal.UnsafeStart();
            removal.Join();
            return closing!;
        }

        public async Task<JsonElement> CallRepairAsync(WorkspaceFeatureContextId? context = null, string? key = null)
        {
            await using (var db = await DbAsync())
                await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true));
            await using var scope = Ctx.CreateScope();
            var tool = ActivatorUtilities.CreateInstance<FeatureRepairTool>(scope.ServiceProvider);
            var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(new
            {
                workspaceId = Ctx.WorkspaceId, contextId = (context ?? ContextId).Value, idempotencyKey = key, waitMs = 15000,
            }))!;
            Assert.Null(tool.Definition.Input.Validate(arguments));
            return McpResultReader.Read(await tool.CallAsync(new McpToolCall(Agent, new McpArguments(arguments), null!, null, DateTimeOffset.UtcNow), CancellationToken.None)).Payload;
        }
    }
}
