using System.Reflection;
using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.Mcp;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests;

/// <summary><c>gm_feature_add_repositories</c> over the real admission service, lock and journal.</summary>
public sealed partial class FeatureAdditionTests
{
    private static readonly McpCaller Agent = new(1, "claude", McpCapabilities.Default);

    [Fact]
    public async Task The_receipt_has_what_an_agent_needs_to_start_work_and_reads_the_same_later()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetParentsAsync("develop");
        fx.Parent = name => name == Absent
            ? new { success = true, baseCommit = Sha, parentBranch = "develop", parentOnOrigin = true, published = true, localOnlyCommits = 2 }
            : new { success = true, baseCommit = Sha, parentBranch = "main", parentOnOrigin = true, usedDefaultBranch = true };
        var selected = await fx.SelectedAsync();

        var receipt = await fx.CallToolAsync([Absent, Other, Member]);

        Assert.Equal(
            ("settled", "Succeeded", "none", fx.ContextId.Value, "feature.add-repositories"),
            (receipt.Str("state"), receipt.Str("outcome"), receipt.Str("nextAction"), receipt.GetProperty("contextId").GetInt32(), receipt.Str("intent")));
        Assert.Equal(StorageRoot + @"\partial", receipt.GetProperty("feature").Str("rootFolder"));
        Assert.False(receipt.GetProperty("feature").TryGetProperty("partial", out _));
        var added = Target(receipt, Absent);
        Assert.Equal("Succeeded", added.Str("status"));
        var detail = added.GetProperty("detail");
        Assert.Equal(
            ((await fx.LinkAsync(Absent)).RepositoryId, StorageRoot + @"\partial\" + Absent, Feature, "develop", Sha, "develop", 2),
            (detail.GetProperty("repositoryId").GetInt32(), detail.Str("folder"), detail.Str("branch"), detail.Str("parentBranch"), detail.Str("baseCommit"),
                detail.Str("publishedParent"), detail.GetProperty("localOnlyCommits").GetInt32()));
        Assert.False(detail.TryGetProperty("reason", out _));
        Assert.False(detail.TryGetProperty("nextAction", out _));
        Assert.Equal("NoSuchBranch", Target(receipt, Other).GetProperty("detail").Str("usedDefaultBranch"));
        Assert.Equal("NoOp", Target(receipt, Member).Str("status"));
        Assert.NotNull(Target(receipt, Member).GetProperty("detail").Str("folder"));
        // A person's selection stays.
        Assert.Equal(selected, await fx.SelectedAsync());

        // From the journal alone, as after a restart.
        var stored = await fx.Ctx.Resolve<OperationJournal>().GetAsync(new OperationId(receipt.Str("operationId")!));
        var later = JsonSerializer.SerializeToElement(McpReceipt.From(stored!), McpResult.JsonOptions);
        foreach (var part in new[] { "targets", "feature", "nextAction", "summary", "outcome", "counts" })
            Assert.Equal(receipt.GetProperty(part).GetRawText(), later.GetProperty(part).GetRawText());
    }

    [Fact]
    public async Task Members_are_answered_without_an_operation_also_while_another_one_holds_the_Feature()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await using var commit = Held.Start(fx);
        fx.Ctx.WorkerBridge.IsWorkerConnected = false;

        var answer = await fx.CallToolAsync([Member]);

        Assert.Equal(("NoOp", "none", false), (answer.Str("outcome"), answer.Str("nextAction"), answer.TryGetProperty("operationId", out _)));
        Assert.Equal(StorageRoot + @"\partial", answer.GetProperty("feature").Str("rootFolder"));
        Assert.Equal("NoOp", Target(answer, Member).Str("status"));
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
        Assert.Empty((await fx.Ctx.Resolve<OperationJournal>().ListAsync(null, null, false, 10, null)).Items);
    }

    /// <summary>R7 and R12: the lock of one Feature, and of no other.</summary>
    [Fact]
    public async Task While_one_addition_runs_the_Feature_is_busy_and_names_it_and_another_Feature_is_not()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        var second = await fx.AddFeatureAsync("second");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fx.Worktree = path =>
        {
            if (path.StartsWith(StorageRoot + @"\partial\", StringComparison.Ordinal))
            {
                running.TrySetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(60)));
            }
            return null;
        };

        var first = fx.CallToolAsync([Absent]);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(30));
        JsonElement busy, other;
        bool commitStarted, structuralStarted;
        try
        {
            busy = await fx.CallToolAsync([Absent]);
            other = await fx.CallToolAsync([Absent], second);
            var operations = fx.Ctx.Resolve<IWorkspaceOperationLock>();
            commitStarted = operations.TryStartContext(fx.ContextId, fx.Ctx.WorkspaceId, "commit", "test", "Committing...", (_, _) => Task.CompletedTask, out _);
            structuralStarted = operations.TryStartStructural(fx.Ctx.WorkspaceId, "create-feature", "test", "Creating...", (_, _) => Task.CompletedTask, out _);
            await using var commit = Held.Start(fx, second);
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(("OperationBusy", "wait", "feature.add-repositories"), (busy.Str("reason"), busy.Str("nextAction"), busy.GetProperty("details").Str("intent")));
        Assert.Equal((false, false), (commitStarted, structuralStarted));
        Assert.Equal("Succeeded", other.Str("outcome"));
        Assert.Equal("Succeeded", (await first).Str("outcome"));
        Assert.Equal("NoOp", (await fx.CallToolAsync([Absent])).Str("outcome"));
        await using var db = await fx.DbAsync();
        Assert.Equal(1, await db.WorkspaceFeatureRepositories.CountAsync(r => r.WorkspaceFeatureContextId == fx.ContextId.Value && r.WorkspaceRepository!.Repository!.RepositoryName == Absent));
        Assert.Single(fx.Sent(WorkerHubMethods.CreateGitWorktree), a => Text(a, "worktreePath") == StorageRoot + @"\partial\" + Absent);
    }

    /// <summary>The removal of the Feature reserves it and waits for the addition, and an addition does not start any more.</summary>
    [Fact]
    public async Task A_removal_waits_for_the_addition_and_no_other_addition_starts()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        IContextClosing? closing = null;
        var wasQuiet = true;
        fx.Worktree = _ =>
        {
            // Not on the flow of the addition: a reservation that it asks for itself does not wait for it.
            var removal = new Thread(() => fx.Ctx.Resolve<OperationCoordinator>().TryBeginClosing(fx.ContextId, fx.Ctx.WorkspaceId, out closing));
            removal.UnsafeStart();
            removal.Join();
            wasQuiet = closing!.WhenQuiet.IsCompleted;
            return null;
        };

        var receipt = await fx.CallToolAsync([Absent]);
        await closing!.WhenQuiet.WaitAsync(TimeSpan.FromSeconds(30));
        var refused = await fx.CallToolAsync([Other]);
        closing.Dispose();

        Assert.False(wasQuiet);
        Assert.Equal("Succeeded", receipt.Str("outcome"));
        Assert.Equal("ContextRemoving", refused.Str("reason"));
        Assert.Null(await fx.RowAsync(Other));
    }

    [Fact]
    public async Task One_that_fails_does_not_stop_the_others_and_a_new_call_finishes_it()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        fx.Worktree = path => path.EndsWith(Absent, StringComparison.Ordinal) ? "The disk is full." : null;

        var receipt = await fx.CallToolAsync([Absent, Other], key: "one");

        Assert.Equal(("Partial", "retry_same_call"), (receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Contains("new idempotencyKey", receipt.Str("summary"), StringComparison.Ordinal);
        Assert.Contains("can be used now", receipt.Str("summary"), StringComparison.Ordinal);
        var failed = Target(receipt, Absent);
        Assert.Equal(("Failed", "The disk is full."), (failed.Str("status"), failed.Str("message")));
        Assert.Equal(("WorktreeFailed", "retry_same_call"), (failed.GetProperty("detail").Str("reason"), failed.GetProperty("detail").Str("nextAction")));
        Assert.False(failed.GetProperty("detail").TryGetProperty("folder", out _));

        // The same key is the same request, whatever has changed since.
        fx.Worktree = _ => null;
        Assert.True((await fx.CallToolAsync([Absent, Other], key: "one")).GetProperty("replayed").GetBoolean());
        Assert.Equal("Succeeded", (await fx.CallToolAsync([Absent, Other], key: "two")).Str("outcome"));
        // And stays so when a new call would find nothing to do.
        Assert.Equal("Partial", (await fx.CallToolAsync([Absent, Other], key: "one")).Str("outcome"));
    }

    [Fact]
    public void When_the_levels_are_owed_the_receipt_says_partial_and_asks_for_nothing()
    {
        var report = FeatureAddRepositoriesTool.ToReport(new FeatureAdditionResult([Added()]) { IsRecomputeOwed = true, RootFolder = @"C:\f" }, isCancelled: false);

        Assert.Equal(OperationOutcomeStatus.Partial, report.Status);
        Assert.Equal((true, "none"), (report.Detail!.Feature!.Partial, report.Detail.NextAction));
        Assert.Contains("next sync", report.Message, StringComparison.Ordinal);
        Assert.Contains("can be used now", report.Message, StringComparison.Ordinal);
    }

    /// <summary>The same answer as the refusal at admission: the Feature is going away, so a person has nothing to decide.</summary>
    [Fact]
    public void A_removal_that_begins_inside_the_operation_sends_the_agent_to_the_contexts()
    {
        var report = FeatureAddRepositoriesTool.ToReport(FeatureAdditionResult.Refused(FeatureAdditionRefusals.ContextRemoving, "Why."), isCancelled: false);

        Assert.Equal("list_contexts", report.Detail!.NextAction);
        Assert.Contains("Do not repeat the call", report.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> Reasons => [.. Constants(typeof(FeatureAdditionReasons))];
    public static TheoryData<string> Refusals => [.. Constants(typeof(FeatureAdditionRefusals))];

    /// <summary>A new reason fails here until somebody decides what an agent does about it.</summary>
    [Theory]
    [MemberData(nameof(Reasons))]
    public void Every_reason_a_repository_is_not_added_has_a_status_and_a_next_action(string reason)
    {
        var (status, nextAction) = FeatureAdditionAnswers.OfRepository(reason);
        var report = FeatureAddRepositoriesTool.ToReport(new FeatureAdditionResult(
            [new FeatureAdditionRepository(7, "Core", status) { Reason = reason, NextAction = nextAction, Message = "Why." }]) { RootFolder = @"C:\f" }, isCancelled: false);

        Assert.Contains(status, new[] { FeatureAdditionStatus.Failed, FeatureAdditionStatus.Blocked });
        var target = Assert.Single(report.Targets!);
        Assert.Equal((status.ToString(), report.Status, reason), (target.Status.ToString(), target.Status, target.Detail!.Reason));
        Assert.StartsWith("Why.", target.Message, StringComparison.Ordinal);
        Assert.Contains(target.Detail.NextAction, new[] { "retry_same_call", "push_parent_branch", "repair", "ask_user" });
        Assert.Equal(target.Detail.NextAction == "push_parent_branch" ? "ask_user" : target.Detail.NextAction, report.Detail!.NextAction);
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Every_refusal_of_a_whole_call_has_a_next_action(string reason)
    {
        var refused = FeatureAdditionResult.Refused(reason, "Why.");
        var report = FeatureAddRepositoriesTool.ToReport(refused, isCancelled: false);

        Assert.Equal((OperationOutcomeStatus.Blocked, FeatureAddRepositoriesTool.WireName(refused.NextAction!)), (report.Status, report.Detail!.NextAction));
        Assert.StartsWith("Why.", report.Message, StringComparison.Ordinal);
        Assert.NotEqual("none", report.Detail.NextAction);
    }

    [Fact]
    public void Every_next_action_is_one_an_agent_reads_elsewhere_too()
    {
        Assert.All(Constants(typeof(FeatureAdditionNextActions)), a => Assert.True(Enum.IsDefined(Enum.Parse<McpNextAction>(a))));
        Assert.Throws<ArgumentOutOfRangeException>(() => FeatureAdditionAnswers.OfRepository("Unmapped"));
        Assert.Throws<ArgumentOutOfRangeException>(() => FeatureAdditionAnswers.OfCall("Unmapped"));
    }

    public static TheoryData<string> DefaultBranchReasons => [.. Constants(typeof(FeatureDefaultBranchReasons))];

    /// <summary>The repository is a member, so there is nothing to do, but the agent has to know where the work starts.</summary>
    [Theory]
    [MemberData(nameof(DefaultBranchReasons))]
    public void Every_other_parent_branch_is_explained_and_needs_no_action(string reason)
    {
        var report = FeatureAddRepositoriesTool.ToReport(new FeatureAdditionResult([Added() with { UsedDefaultBranch = reason }]) { RootFolder = @"C:\f" }, isCancelled: false);

        var target = Assert.Single(report.Targets!);
        Assert.Equal((OperationOutcomeStatus.Succeeded, reason, (string?)null, "none"), (report.Status, target.Detail!.UsedDefaultBranch, target.Detail.NextAction, report.Detail!.NextAction));
        Assert.Contains("work", target.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_parent_that_is_not_published_is_told_with_the_member()
    {
        var target = Assert.Single(FeatureAddRepositoriesTool.ToReport(
            new FeatureAdditionResult([Added() with { UnpublishedParent = "work" }]) { RootFolder = @"C:\f" }, isCancelled: false).Targets!);

        Assert.Equal((OperationOutcomeStatus.Succeeded, "work"), (target.Status, target.Detail!.UnpublishedParent));
        Assert.Contains("archived", target.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "WorktreeFailed", "WorktreeFailed" }, true, "Partial", "retry_same_call")]
    [InlineData(new[] { "WorktreeFailed", "NeedsRepair" }, false, "Failed", "repair")]
    [InlineData(new[] { "WorktreeFailed", "UnpushedCommits" }, true, "Partial", "ask_user")]
    [InlineData(new[] { "NeedsRepair", "FetchFailed" }, false, "Blocked", "repair")]
    public void The_receipt_names_what_has_to_come_first(string[] reasons, bool isOneAdded, string outcome, string nextAction)
    {
        var repositories = reasons.Select((r, i) => new FeatureAdditionRepository(i, $"r{i}", FeatureAdditionAnswers.OfRepository(r).Status)
        {
            Reason = r, NextAction = FeatureAdditionAnswers.OfRepository(r).NextAction, Message = "Why.",
        });

        var report = FeatureAddRepositoriesTool.ToReport(new FeatureAdditionResult([.. repositories, Added() with { Status = isOneAdded ? FeatureAdditionStatus.Succeeded : FeatureAdditionStatus.NoOp }]), isCancelled: false);

        Assert.Equal((outcome, nextAction), (report.Status.ToString(), report.Detail!.NextAction));
    }

    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, "FeatureNeedsRepair", "repair")]
    [InlineData(WorkspaceFeatureLifecycleState.Creating, "FeatureNotReady", "wait")]
    [InlineData(WorkspaceFeatureLifecycleState.CreatingScoped, "FeatureNotCreated", "create_with_different_name")]
    [InlineData(WorkspaceFeatureLifecycleState.Removing, "FeatureBeingRemoved", "wait")]
    public async Task A_Feature_that_is_not_ready_refuses_the_call_before_an_operation(WorkspaceFeatureLifecycleState lifecycle, string reason, string nextAction)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.SetLifecycleAsync(lifecycle);

        var refused = await fx.CallToolAsync([Absent]);

        Assert.Equal((reason, nextAction), (refused.Str("reason"), refused.Str("nextAction")));
        Assert.Null(await fx.RowAsync(Absent));
        Assert.Empty((await fx.Ctx.Resolve<OperationJournal>().ListAsync(null, null, false, 10, null)).Items);
    }

    [Fact]
    public async Task What_cannot_be_done_is_refused_before_an_operation()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        var special = await fx.SpecialContextAsync();
        async Task<(string?, string?)> RefusedAsync(int[] ids, WorkspaceFeatureContextId? context = null)
        {
            var answer = await fx.CallToolIdsAsync(ids, context, null);
            return (answer.Str("reason"), answer.Str("nextAction"));
        }
        var absent = (await fx.LinkAsync(Absent)).RepositoryId;

        Assert.Equal(("NotAFeature", "fix_arguments"), await RefusedAsync([absent], special));
        Assert.Equal(("EmptyScope", "fix_arguments"), await RefusedAsync([]));
        Assert.Equal(("UnknownRepositories", "fix_arguments"), await RefusedAsync([absent, 9999]));
        using (fx.Ctx.Resolve<FeatureFinalizationCoordinator>().Arm(fx.ContextId.Value))
            Assert.Equal(("VersionsNotReady", "wait"), await RefusedAsync([absent]));
        fx.Ctx.WorkerBridge.IsWorkerConnected = false;
        Assert.Equal(("WorkerUnavailable", "start_worker"), await RefusedAsync([absent]));

        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
        Assert.Null(await fx.RowAsync(Absent));
        Assert.Empty((await fx.Ctx.Resolve<OperationJournal>().ListAsync(null, null, false, 10, null)).Items);
    }

    /// <summary>
    /// The row keeps the intent and the Worker takes a worktree that is there, or waits for a create that still runs. So the
    /// same call is safe after an answer that was lost, and nobody has to look at the operation.
    /// </summary>
    [Theory]
    [InlineData(false, "Failed")]
    [InlineData(true, "Partial")]
    public async Task After_a_lost_Worker_answer_the_operation_is_settled_and_the_same_call_finishes_it(bool isOtherAdded, string outcome)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        fx.Worktree = path =>
        {
            if (!path.EndsWith(Absent, StringComparison.Ordinal))
                return null;
            OperationAmbient.Current!.MarkReplyLost();
            return "The Worker disconnected.";
        };

        var receipt = await fx.CallToolAsync(isOtherAdded ? [Absent, Other] : [Absent]);

        Assert.Equal(("settled", outcome, "retry_same_call"), (receipt.Str("state"), receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Equal((WorkspaceFeatureRepositoryState.Pending, "The Worker disconnected."), await fx.RowAsync(Absent));
        fx.Worktree = _ => null;
        Assert.Equal("Succeeded", (await fx.CallToolAsync([Absent])).Str("outcome"));
    }

    private static FeatureAdditionRepository Added() =>
        new(7, "Core", FeatureAdditionStatus.Succeeded) { Folder = @"C:\f\Core", Branch = Feature, ParentBranch = "work", BaseCommit = Sha };

    private static string[] Constants(Type type) =>
        [.. type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!)];

    private static JsonElement Target(JsonElement receipt, string repository) =>
        receipt.GetProperty("targets").EnumerateArray().Single(t => t.Str("target") == repository);

    private sealed partial class Fixture
    {
        public static async Task<Fixture> StartWithToolAsync(Action<IServiceCollection>? configureServices = null)
        {
            var fixture = await StartAsync(services =>
            {
                services.AddOptions();
                services.AddSignalR();
                services.AddSingleton<OperationJournal>();
                services.AddGrayMoonMcpCore();
                configureServices?.Invoke(services);
            });
            // Every start reads the grant of its caller again, so the agent needs a real one.
            var (grant, _) = await fixture.Ctx.Resolve<McpGrantStore>().CreateAsync(Agent.ClientId, Agent.Capabilities);
            Assert.Equal(Agent.GrantId, grant.GrantId);
            return fixture;
        }

        public async Task<JsonElement> CallToolAsync(string[] names, WorkspaceFeatureContextId? context = null, string? key = null)
        {
            await using var db = await DbAsync();
            return await CallToolIdsAsync(await db.Repositories.Where(r => names.Contains(r.RepositoryName)).OrderBy(r => r.RepositoryId).Select(r => r.RepositoryId).ToArrayAsync(), context, key);
        }

        public async Task<JsonElement> CallToolIdsAsync(int[] ids, WorkspaceFeatureContextId? context, string? key)
        {
            await using (var db = await DbAsync())
                await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true));
            await using var scope = Ctx.CreateScope();
            var tool = ActivatorUtilities.CreateInstance<FeatureAddRepositoriesTool>(scope.ServiceProvider);
            var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(new
            {
                workspaceId = Ctx.WorkspaceId, contextId = (context ?? ContextId).Value, repositoryIds = ids, idempotencyKey = key, waitMs = 15000,
            }))!;
            Assert.Null(tool.Definition.Input.Validate(arguments));
            CallToolResult result = await tool.CallAsync(new McpToolCall(Agent, new McpArguments(arguments), null!, null, DateTimeOffset.UtcNow), CancellationToken.None);
            return McpResultReader.Read(result).Payload;
        }

        public async Task<WorkspaceFeatureContextId> SpecialContextAsync()
        {
            await using var scope = Ctx.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>().GetOrCreateSpecialWorkspaceContextIdAsync(Ctx.WorkspaceId);
        }

        /// <summary>A second Ready Feature with graymoon-api.</summary>
        public async Task<WorkspaceFeatureContextId> AddFeatureAsync(string name)
        {
            await using var db = await DbAsync();
            var feature = new WorkspaceFeature { WorkspaceId = Ctx.WorkspaceId, Name = name, LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.WorkspaceFeatures.Add(feature);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext { WorkspaceId = Ctx.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = DateTime.UtcNow };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = Ctx.WorkspaceRepositoryId,
                WorktreePath = $@"{StorageRoot}\{name}\{Member}", BaseCommitSha = Sha, ParentBranchName = "main", CreatedAt = DateTime.UtcNow, State = WorkspaceFeatureRepositoryState.Ready,
            });
            await db.SaveChangesAsync();
            return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
        }
    }
}

internal static class JsonElementText
{
    /// <summary>The text of a property, or null when it is absent.</summary>
    public static string? Str(this JsonElement element, string name) => element.TryGetProperty(name, out var value) ? value.GetString() : null;
}
