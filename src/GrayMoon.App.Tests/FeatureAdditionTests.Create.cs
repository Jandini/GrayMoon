using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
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

namespace GrayMoon.App.Tests;

/// <summary><c>gm_feature_create</c> with <c>repositoryIds</c>, over the real facade, lock and journal.</summary>
public sealed partial class FeatureAdditionTests
{
    private const string ScopedRoot = StorageRoot + @"\scoped";

    [Fact]
    public async Task The_receipt_of_a_creation_with_chosen_repositories_lists_exactly_its_members()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.Ctx.MutateLinkAsync(l => l.Role = WorkspaceRepositoryRole.Workspace);
        // The one that is not chosen has the branch and cannot be read.
        await fx.RespondToHeadsAsync([Member, Other], collisions: []);
        var selected = await fx.SelectedAsync();

        var receipt = await fx.CallCreateAsync("scoped", [Other]);

        Assert.Equal(
            ("settled", "Succeeded", "none", "feature.create"),
            (receipt.Str("state"), receipt.Str("outcome"), receipt.Str("nextAction"), receipt.Str("intent")));
        var contextId = new WorkspaceFeatureContextId(receipt.GetProperty("contextId").GetInt32());
        Assert.Equal([Member, Other], await fx.RowNamesAsync(contextId));
        Assert.Equal(ScopedRoot, receipt.GetProperty("feature").Str("rootFolder"));
        Assert.Equal([Member, Other], receipt.GetProperty("targets").EnumerateArray().Select(t => t.Str("target")!).Order());
        var root = Target(receipt, Member).GetProperty("detail");
        Assert.True(root.GetProperty("addedAutomatically").GetBoolean());
        Assert.Equal(ScopedRoot, root.Str("folder"));
        var source = Target(receipt, Other);
        Assert.Equal("Succeeded", source.Str("status"));
        var detail = source.GetProperty("detail");
        Assert.Equal(
            ((await fx.LinkAsync(Other)).RepositoryId, ScopedRoot + @"\" + Other, "scoped", "main", Sha),
            (detail.GetProperty("repositoryId").GetInt32(), detail.Str("folder"), detail.Str("branch"), detail.Str("parentBranch"), detail.Str("baseCommit")));
        Assert.False(detail.TryGetProperty("addedAutomatically", out _));
        Assert.Equal(selected, await fx.SelectedAsync());

        // From the journal alone, as after a restart.
        var stored = await fx.Ctx.Resolve<OperationJournal>().GetAsync(new OperationId(receipt.Str("operationId")!));
        var later = JsonSerializer.SerializeToElement(McpReceipt.From(stored!), McpResult.JsonOptions);
        foreach (var part in new[] { "contextId", "targets", "feature", "nextAction", "summary", "outcome" })
            Assert.Equal(receipt.GetProperty(part).GetRawText(), later.GetProperty(part).GetRawText());
    }

    [Fact]
    public async Task A_Workspace_repository_that_the_request_names_is_not_marked_as_added()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.Ctx.MutateLinkAsync(l => l.Role = WorkspaceRepositoryRole.Workspace);
        await fx.RespondToHeadsAsync([Member], collisions: []);

        var receipt = await fx.CallCreateAsync("scoped", [Member]);

        Assert.Equal("Succeeded", receipt.Str("outcome"));
        Assert.False(Assert.Single(receipt.GetProperty("targets").EnumerateArray()).GetProperty("detail").TryGetProperty("addedAutomatically", out _));
    }

    /// <summary>Creating again would find the name taken, so the next action is the tool that adds to the Feature.</summary>
    [Fact]
    public async Task A_chosen_repository_that_fails_is_finished_with_the_add_tool()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.RespondToHeadsAsync([Member, Other], collisions: []);
        fx.Worktree = path =>
        {
            if (!path.EndsWith(Other, StringComparison.Ordinal))
                return null;
            OperationAmbient.Current!.MarkReplyLost();
            return "The disk is full.";
        };

        var receipt = await fx.CallCreateAsync("scoped", [Member, Other]);

        Assert.Equal(("settled", "Partial", "add_repositories"), (receipt.Str("state"), receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Contains("gm_feature_add_repositories", receipt.Str("summary"), StringComparison.Ordinal);
        Assert.Equal("Succeeded", Target(receipt, Member).Str("status"));
        var failed = Target(receipt, Other);
        Assert.Equal(("Failed", "The disk is full."), (failed.Str("status"), failed.Str("message")));
        Assert.Equal(("WorktreeFailed", "add_repositories"), (failed.GetProperty("detail").Str("reason"), failed.GetProperty("detail").Str("nextAction")));
        Assert.False(failed.GetProperty("detail").TryGetProperty("folder", out _));

        fx.Worktree = _ => null;
        var contextId = new WorkspaceFeatureContextId(receipt.GetProperty("contextId").GetInt32());
        Assert.Equal("Succeeded", (await fx.CallToolAsync([Other], contextId)).Str("outcome"));
    }

    /// <summary>Each repository that failed says itself what comes next, whatever stopped it.</summary>
    [Theory]
    [InlineData(null, "add_repositories")]
    [InlineData(CreateGitWorktreeErrorCodes.BranchNotAtBase, "ask_user")]
    public async Task Every_repository_that_failed_in_a_creation_has_a_next_action(string? errorCode, string nextAction)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.RespondToHeadsAsync([Member, Other, Absent], collisions: []);
        fx.WorktreeErrorCode = errorCode;
        fx.Worktree = path => path.EndsWith(Member, StringComparison.Ordinal) ? null : "It failed.";

        var receipt = await fx.CallCreateAsync("scoped", [Member, Other, Absent]);

        var failed = receipt.GetProperty("targets").EnumerateArray().Where(t => t.Str("status") != "Succeeded").ToList();
        Assert.Equal([Absent, Other], failed.Select(t => t.Str("target")).Order(StringComparer.Ordinal));
        Assert.All(failed, t => Assert.Equal(nextAction, t.GetProperty("detail").Str("nextAction")));
        Assert.Equal(nextAction, receipt.Str("nextAction"));
    }

    /// <summary>A reason that is added later cannot be left without one.</summary>
    [Fact]
    public void Every_reason_a_repository_can_fail_for_gives_the_receipt_of_a_creation_a_next_action()
    {
        var reasons = typeof(FeatureAdditionReasons).GetFields().Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.NotEmpty(reasons);

        Assert.All(reasons, reason =>
        {
            var (status, next) = FeatureAdditionAnswers.OfRepository(reason);
            var report = GrayMoon.App.Services.Mcp.Tools.FeatureCreateTool.ToScopedReport(new CreateFeatureResult
            {
                Success = true,
                ContextId = new WorkspaceFeatureContextId(1),
                Repositories = [new FeatureAdditionRepository(1, Member, FeatureAdditionStatus.Succeeded), new FeatureAdditionRepository(2, Other, status) { Reason = reason, NextAction = next }],
            });

            Assert.False(string.IsNullOrEmpty(report.Targets!.Single(t => t.Target == Other).Detail!.NextAction));
            Assert.NotEqual("none", report.Detail!.NextAction);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_creation_that_fails_names_no_context_and_asks_for_another_name(bool isReplyLost)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.Ctx.MutateLinkAsync(l => l.Role = WorkspaceRepositoryRole.Workspace);
        await fx.RespondToHeadsAsync([Member, Other], collisions: []);
        fx.Worktree = _ =>
        {
            if (isReplyLost)
                OperationAmbient.Current!.MarkReplyLost();
            return "The disk is full.";
        };

        var receipt = await fx.CallCreateAsync("scoped", [Other]);

        Assert.Equal(("settled", "Failed", "create_with_different_name"), (receipt.Str("state"), receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.StartsWith("The Feature was not created. Create it under a different name.", receipt.Str("summary"), StringComparison.Ordinal);
        Assert.Contains("The disk is full.", receipt.Str("summary"), StringComparison.Ordinal);
        foreach (var part in new[] { "contextId", "feature", "targets" })
            Assert.False(receipt.TryGetProperty(part, out _), part);

        fx.Worktree = _ => null;
        Assert.Equal("Succeeded", (await fx.CallCreateAsync("scoped-2", [Other])).Str("outcome"));
    }

    [Fact]
    public async Task An_empty_list_is_refused_and_is_not_a_creation_of_every_repository()
    {
        await using var fx = await Fixture.StartWithToolAsync();

        var refused = await fx.CallCreateIdsAsync("scoped", []);

        Assert.Equal(("EmptyScope", "fix_arguments"), (refused.Str("reason"), refused.Str("nextAction")));
        await fx.AssertNothingCreatedAsync();
        Assert.Empty(fx.Ctx.WorkerBridge.Calls);
        Assert.Empty((await fx.Ctx.Resolve<OperationJournal>().ListAsync(null, null, false, 10, null)).Items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_id_that_the_Workspace_does_not_have_is_refused_before_any_change(bool isOfAnotherWorkspace)
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.RespondToHeadsAsync([Member, Other, Absent], collisions: []);
        var callsBefore = fx.Ctx.WorkerBridge.Calls.Count;
        var wrong = isOfAnotherWorkspace ? await fx.AddRepositoryOfAnotherWorkspaceAsync() : 9999;

        var receipt = await fx.CallCreateIdsAsync("scoped", [fx.Ctx.RepositoryId, wrong]);

        Assert.Equal(("Blocked", "fix_arguments"), (receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Contains(wrong.ToString(System.Globalization.CultureInfo.InvariantCulture), receipt.Str("summary"), StringComparison.Ordinal);
        await fx.AssertNothingCreatedAsync();
        // Not even the folder that an earlier Feature of that name left.
        Assert.Equal(callsBefore, fx.Ctx.WorkerBridge.Calls.Count);
    }

    [Fact]
    public async Task A_branch_of_that_name_in_one_chosen_repository_refuses_the_whole_creation()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.RespondToHeadsAsync([Member, Other], collisions: [Other]);

        var receipt = await fx.CallCreateAsync("scoped", [Member, Other]);

        Assert.Equal(("Blocked", "create_with_different_name"), (receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Contains(Other, receipt.Str("summary"), StringComparison.Ordinal);
        Assert.False(receipt.TryGetProperty("contextId", out _));
        await fx.AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task A_chosen_repository_that_cannot_be_read_is_named()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.RespondToHeadsAsync([Member], collisions: []);

        var receipt = await fx.CallCreateAsync("scoped", [Member, Other]);

        Assert.Equal(("Failed", "ask_user"), (receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Contains(Other, receipt.Str("summary"), StringComparison.Ordinal);
        await fx.AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task A_parent_branch_that_the_creation_published_is_told_with_its_repository()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.RespondToHeadsAsync([Member, Other], collisions: [], notOnOrigin: Other);
        fx.Ctx.WorkerBridge.Respond(WorkerHubMethods.PublishBranchName, args => new WorkerCommandResponse(true, new
        {
            verdict = JsonSerializer.SerializeToElement(args).GetProperty("publish").GetBoolean() ? PublishBranchNameVerdicts.Published : PublishBranchNameVerdicts.NeedsPublication,
        }, null));

        var receipt = await fx.CallCreateAsync("scoped", [Member, Other]);

        Assert.Equal("Succeeded", receipt.Str("outcome"));
        Assert.Equal("main", Target(receipt, Other).GetProperty("detail").Str("publishedParent"));
        Assert.False(Target(receipt, Member).GetProperty("detail").TryGetProperty("publishedParent", out _));
    }

    /// <summary>R1: without the argument the tool creates every repository, with the receipt it always had.</summary>
    [Fact]
    public async Task A_creation_of_every_repository_keeps_its_receipt()
    {
        await using var fx = await Fixture.StartWithToolAsync();
        await fx.RespondToHeadsAsync([Member, Other, Absent], collisions: []);

        var receipt = await fx.CallCreateIdsAsync("scoped", null);

        Assert.Equal(("Succeeded", "none"), (receipt.Str("outcome"), receipt.Str("nextAction")));
        Assert.Matches(@"^Feature created\. Context \d+\.$", receipt.Str("summary"));
        foreach (var part in new[] { "contextId", "feature", "targets" })
            Assert.False(receipt.TryGetProperty(part, out _), part);
        await using var db = await fx.DbAsync();
        Assert.Equal(3, await db.WorkspaceFeatureRepositories.CountAsync(r => r.WorkspaceFeatureContext!.WorkspaceFeature!.Name == "scoped"));
    }

    [Theory]
    [InlineData("InvalidFeatureName", OperationOutcomeStatus.Blocked, "fix_arguments")]
    [InlineData("InvalidRepositories", OperationOutcomeStatus.Blocked, "fix_arguments")]
    [InlineData("DuplicateName", OperationOutcomeStatus.Blocked, "create_with_different_name")]
    [InlineData("NestedFeatureName", OperationOutcomeStatus.Blocked, "create_with_different_name")]
    [InlineData("FeatureFolderExists", OperationOutcomeStatus.Blocked, "create_with_different_name")]
    [InlineData("FeatureFolderPendingDeletion", OperationOutcomeStatus.Blocked, "create_with_different_name")]
    [InlineData(CreateFeatureResult.ParentHasUnpushedCommitsCondition, OperationOutcomeStatus.Blocked, "ask_user")]
    [InlineData(CreateFeatureResult.ParentPublicationFailedCondition, OperationOutcomeStatus.Failed, "retry_same_call")]
    [InlineData("WorkspaceStateNotCurrent", OperationOutcomeStatus.Failed, "retry_same_call")]
    [InlineData("WorkspaceBusy", OperationOutcomeStatus.Blocked, "retry_same_call")]
    [InlineData("HeadCommitsIncomplete", OperationOutcomeStatus.Failed, "ask_user")]
    [InlineData("Exception", OperationOutcomeStatus.Failed, "ask_user")]
    [InlineData(CreateFeatureResult.CancelledCondition, OperationOutcomeStatus.Cancelled, "none")]
    public void Each_reason_why_nothing_was_created_has_a_next_action(string condition, OperationOutcomeStatus status, string nextAction)
    {
        var report = FeatureCreateTool.ToScopedReport(new CreateFeatureResult { Condition = condition, Error = "Why." });

        Assert.Equal((status, nextAction), (report.Status, report.Detail!.NextAction));
        Assert.StartsWith("The Feature was not created. Why.", report.Message, StringComparison.Ordinal);
        Assert.Null(report.Detail.ContextId);
        Assert.Equal(nextAction == "retry_same_call", report.Message!.Contains("new idempotencyKey", StringComparison.Ordinal));
    }

    [Fact]
    public void A_step_after_the_creation_that_failed_is_a_warning_with_the_Feature()
    {
        var report = FeatureCreateTool.ToScopedReport(new CreateFeatureResult
        {
            Success = true, ContextId = new WorkspaceFeatureContextId(99), RootFolder = @"C:\f", Repositories = [Added()], Warning = "The index was not built.",
        });

        Assert.Equal((OperationOutcomeStatus.Partial, "none", 99, @"C:\f"), (report.Status, report.Detail!.NextAction, report.Detail.ContextId, report.Detail.Feature!.RootFolder));
        Assert.Contains("The index was not built.", report.Message, StringComparison.Ordinal);
    }

    private sealed partial class Fixture
    {
        public async Task<JsonElement> CallCreateAsync(string name, string[] repositories)
        {
            await using var db = await DbAsync();
            return await CallCreateIdsAsync(name, await db.Repositories.Where(r => repositories.Contains(r.RepositoryName)).Select(r => r.RepositoryId).ToArrayAsync());
        }

        /// <param name="ids">Null leaves the argument out.</param>
        public async Task<JsonElement> CallCreateIdsAsync(string name, int[]? ids)
        {
            await using (var db = await DbAsync())
                await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true));
            await using var scope = Ctx.CreateScope();
            var tool = ActivatorUtilities.CreateInstance<FeatureCreateTool>(scope.ServiceProvider);
            var values = new Dictionary<string, object> { ["workspaceId"] = Ctx.WorkspaceId, ["name"] = name, ["waitMs"] = 15000 };
            if (ids is not null)
                values["repositoryIds"] = ids;
            var arguments = values.ToDictionary(v => v.Key, v => JsonSerializer.SerializeToElement(v.Value));
            Assert.Null(tool.Definition.Input.Validate(arguments));
            var result = await tool.CallAsync(new McpToolCall(Agent, new McpArguments(arguments), null!, null, DateTimeOffset.UtcNow), CancellationToken.None);
            return McpResultReader.Read(result).Payload;
        }

        public async Task<int> AddRepositoryOfAnotherWorkspaceAsync()
        {
            await using var db = await DbAsync();
            var workspace = new Workspace { Name = "elsewhere" };
            var repository = new Repository
            {
                ConnectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync(),
                RepositoryName = "elsewhere-lib", OrgName = "acme", Visibility = "Public", CloneUrl = "https://github.com/acme/elsewhere-lib.git",
            };
            db.AddRange(workspace, repository);
            await db.SaveChangesAsync();
            db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { WorkspaceId = workspace.WorkspaceId, RepositoryId = repository.RepositoryId });
            await db.SaveChangesAsync();
            return repository.RepositoryId;
        }

        public async Task AssertNothingCreatedAsync()
        {
            await using var db = await DbAsync();
            Assert.Equal([Feature], await db.WorkspaceFeatures.Select(f => f.Name).ToListAsync());
            Assert.Empty(Sent(WorkerHubMethods.CreateGitWorktree));
        }
    }
}
