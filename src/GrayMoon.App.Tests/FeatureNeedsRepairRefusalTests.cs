using System.Net;
using System.Text;
using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Merging;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.App.Tests.Mcp;
using GrayMoon.App.Tests.Policy.Characterization;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static GrayMoon.App.Tests.FeatureMembershipCallSiteTests;
using static GrayMoon.App.Tests.FeatureMembershipPathTests;
using static GrayMoon.App.Tests.FeatureMembershipReadTests;

namespace GrayMoon.App.Tests;

/// <summary>
/// R38: a member that lost its worktree can hold work, so merge, publish and Update of the Feature are refused and name it.
/// They are not narrowed to the others. A repository that is still being added holds no work and refuses nothing.
/// </summary>
public sealed class FeatureNeedsRepairRefusalTests
{
    private const string Refusal = "Repository 'absent-lib' of Feature 'partial' needs repair. Run Repair for the Feature first.";

    /// <summary>What each operation says for the member that is fine: its refusal or error, or null when it did its work.</summary>
    private static readonly Dictionary<string, Func<Asked, Task<string?>>> Operations = new()
    {
        ["merge run"] = async a => (await Engine(a).PlanAsync(a.Ctx.WorkspaceId, a.Feature, default)).Refusal,
        ["merge of one pull request"] = async a => (await PullRequests(a, new RecordingPullRequests())
            .MergeAsync(a.Ctx.WorkspaceId, a.Ctx.RepositoryId, 1, MergeMethod.Squash, null, default, a.Feature)).Message,
        ["merge of several pull requests"] = async a => Assert.Single(await PullRequests(a, new RecordingPullRequests())
            .MergeManyAsync(a.Ctx.WorkspaceId, [new MergePullRequestRequest { RepositoryId = a.Ctx.RepositoryId, PrNumber = 1 }], null, default, a.Feature)).ErrorMessage,
        ["create pull requests"] = async a => Assert.Single(await PullRequests(a, new RecordingPullRequests())
            .CreateAsync(a.Ctx.WorkspaceId, [Request(a.Ctx.RepositoryId)], null, default, a.Feature)).ErrorMessage,
        ["push plan"] = async a =>
        {
            var steps = new Steps();
            var plan = await a.Get<IWorkspacePushOperations>().GetPlanAsync(a.Ctx.WorkspaceId, a.Feature, progress: steps);
            // Refused before anything else: no provider and no registry is asked first.
            Assert.Equal(plan.StopMessage is null, steps.Count > 0);
            return plan.StopMessage;
        },
        ["push plan of given repositories"] = async a => (await PlanForLinksAsync(a)).StopMessage,
        ["push"] = async a => (await a.Get<IWorkspacePushOperations>().PushAsync(
            a.Ctx.WorkspaceId, a.Feature, new HashSet<int> { a.Ctx.RepositoryId }, false, new HashSet<string>(), restorePackages: false)).Error,
        ["push one repository"] = async a => (await a.Get<IWorkspacePushOperations>().PushSingleAsync(a.Ctx.WorkspaceId, a.Feature, a.Ctx.RepositoryId, "partial")).Error,
        ["update"] = async a =>
        {
            string? said = null;
            var result = await a.Get<IWorkspaceUpdateOperations>().UpdateAsync(a.Ctx.WorkspaceId, a.Feature, default, null, (_, e) => said ??= e, (_, e) => said ??= e);
            Assert.Equal(said is null, result.Success);
            return said;
        },
        ["update one repository"] = async a =>
        {
            string? said = null;
            await a.Get<IWorkspaceUpdateOperations>().UpdateSingleRepositoryAsync(a.Ctx.WorkspaceId, a.Feature, a.Ctx.RepositoryId, null, (_, e) => said ??= e);
            return said;
        },
        ["update version files"] = async a => (await new WorkspaceFileOperations(
                a.Get<WorkspaceRepository>(), null!, a.Get<IWorkerBridge>(), a.Get<WorkspaceFileVersionService>(), a.Get<WorkspaceGitService>(),
                a.Get<IWorkspaceContextPathResolver>(), a.Get<IDbContextFactory<AppDbContext>>())
            .UpdateVersionsAsync(a.Ctx.WorkspaceId, a.Feature, default)).Error,
        ["update and push lanes"] = async a =>
        {
            string? said = null;
            await a.Get<IWorkspaceUpdateOperations>().UpdateAndPushAsync(a.Ctx.WorkspaceId, a.Feature, default, _ => { }, (_, e) => said ??= e, (_, e) => said ??= e, restorePackages: false);
            return said;
        },
        ["update and push"] = async a =>
        {
            var result = await a.Get<IWorkspaceUpdateAndPushOperations>().ExecuteAsync(new StartUpdateAndPush(a.Ctx.WorkspaceId, a.Feature, null, null, true, false), null, default);
            return result.Status == UpdateAndPushStatus.Rejected ? result.Summary : null;
        },
    };

    private static async Task<WorkspacePushPlan> PlanForLinksAsync(Asked a) => await ((WorkspacePushOperations)a.Get<IWorkspacePushOperations>()).GetPlanForLinksAsync(
        a.Ctx.WorkspaceId, a.Feature, (await a.Get<WorkspaceRepository>().GetByIdAsync(a.Ctx.WorkspaceId))!.Repositories.ToList());

    private static WorkspaceMergeOperations Engine(Asked a) => new(
        new MergeSteps(a.Get<IDbContextFactory<AppDbContext>>(), null!, null!, null!, null!, a.Get<IWorkspaceCapabilitiesResolver>(), null!),
        TimeProvider.System, NullLogger<WorkspaceMergeOperations>.Instance);

    public static TheoryData<string> OperationNames => [.. Operations.Keys];

    [Theory]
    [MemberData(nameof(OperationNames))]
    public async Task A_member_that_lost_its_worktree_refuses_the_operation_and_is_named(string operation)
    {
        await using var s = await CreateAsync(WorkspaceFeatureRepositoryState.NeedsRepair);
        s.Ctx.WorkerBridge.Calls.Clear();

        Assert.Equal(Refusal, await Operations[operation](s.Asked));
        Assert.Empty(s.Ctx.WorkerBridge.Calls);
        Assert.Equal(0, _merges);
    }

    /// <summary>A detached repository (on a tag, or a read only snapshot) has nothing to publish.</summary>
    [Theory]
    [InlineData("v1.0.0", false)]
    [InlineData(null, true)]
    public async Task A_detached_repository_that_needs_repair_refuses_nothing(string? tag, bool isSnapshot)
    {
        await using var s = await CreateAsync(WorkspaceFeatureRepositoryState.NeedsRepair);
        await using (var db = await s.Asked.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceRepositoryId == s.Asked.LinkId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.PinnedTag, tag).SetProperty(r => r.IsReferenceSnapshot, isSnapshot));
        }

        Assert.Null(await Operations["push plan"](s.Asked));
        Assert.Null(await Operations["merge run"](s.Asked));
        Assert.Null(await Operations["merge of one pull request"](s.Asked));
    }

    [Fact]
    public async Task Each_repository_that_needs_repair_is_named_and_a_stopped_removal_has_another_next_action()
    {
        await using var s = await CreateAsync(WorkspaceFeatureRepositoryState.NeedsRepair);
        await SetRowAsync(s.Ctx, s.Asked.Feature, s.Ctx.WorkspaceRepositoryId, WorkspaceFeatureRepositoryState.NeedsRepair);

        Assert.Equal("Repositories 'absent-lib', 'graymoon-api' of Feature 'partial' need repair. Run Repair for the Feature first.", await Operations["push plan"](s.Asked));

        // Repair refuses a Feature whose removal is not finished.
        await using (var db = await s.Asked.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(u => u.SetProperty(r => r.RemovalOutcomeJson, "{}"));
        var said = await Operations["push plan"](s.Asked);
        Assert.DoesNotContain("Run Repair", said);
        Assert.Contains("remove the Feature again", said);
    }

    [Theory]
    [MemberData(nameof(OperationNames))]
    public async Task With_a_repository_that_is_still_being_added_the_operation_runs_on_the_members(string operation)
    {
        await using var s = await CreateAsync(WorkspaceFeatureRepositoryState.Pending);
        PolicyHarness.RespondPushCommands(s.Ctx);
        s.Ctx.WorkerBridge.Respond("SyncRepositoryDependencies", new { success = true, updatedCount = 0 });
        s.Ctx.WorkerBridge.Calls.Clear();

        var said = await Operations[operation](s.Asked);

        Assert.DoesNotContain("needs repair", said ?? "");
        Assert.DoesNotContain(AbsentName, said ?? "");
        // The version file of the member names the other repository in its pattern, so the addressee is what counts.
        Assert.All(s.Ctx.WorkerBridge.Calls, c => Assert.DoesNotContain($"\"repositoryName\":\"{AbsentName}\"", JsonSerializer.Serialize(c.Args)));
        switch (operation)
        {
            case "merge run":
                Assert.Null(said);
                Assert.Equal([s.Ctx.RepositoryId], (await Engine(s.Asked).PlanAsync(s.Ctx.WorkspaceId, s.Asked.Feature, default)).Targets.Select(t => t.RepositoryId));
                break;
            case "merge of one pull request" or "merge of several pull requests":
                Assert.Null(said);
                Assert.Equal(1, _merges);
                break;
            case "push plan":
                Assert.Null(said);
                Assert.Equal([s.Ctx.RepositoryId], (await s.Asked.Get<IWorkspacePushOperations>().GetPlanAsync(s.Ctx.WorkspaceId, s.Asked.Feature)).RepositoryIds);
                break;
            case "push plan of given repositories":
                Assert.Null(said);
                Assert.Equal([s.Ctx.RepositoryId], (await PlanForLinksAsync(s.Asked)).RepositoryIds);
                break;
            case "push" or "push one repository":
                Assert.Null(said);
                Assert.Equal(["graymoon-api"], PolicyHarness.RepositoryNames(s.Ctx, "PushRepository"));
                break;
            case "create pull requests":
                Assert.Null(said);
                break;
            default:
                Assert.NotEmpty(s.Ctx.WorkerBridge.Calls);
                break;
        }
    }

    // ---------------------------------------------------------------- agents

    /// <summary>An agent gets the code and the next action as data, before anything starts.</summary>
    [Theory]
    [InlineData("gm_merge", "")]
    [InlineData("gm_merge", ""","wrap":true""")]
    [InlineData("gm_merge", ""","repositoryId":{0}""")]
    [InlineData("gm_publish", "")]
    [InlineData("gm_publish", ""","mode":"push" """)]
    [InlineData("gm_publish", ""","mode":"update" """)]
    [InlineData("gm_pull_request_create", ""","title":"t" """)]
    public async Task An_agent_is_told_that_the_Feature_needs_repair(string tool, string more)
    {
        await using var server = await McpTestServer.StartAsync(services => services.AddScoped<IWorkspaceMergeOperations>(sp => new WorkspaceMergeOperations(
            new MergeSteps(sp.GetRequiredService<IDbContextFactory<AppDbContext>>(), null!, null!, null!, null!, sp.GetRequiredService<IWorkspaceCapabilitiesResolver>(), null!),
            TimeProvider.System, NullLogger<WorkspaceMergeOperations>.Instance)));
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        WorkspaceFeatureContextId feature;
        List<WorkspaceRepositoryLink> links;
        await using (var db = await server.CreateDbAsync())
        {
            await db.Workspaces.ExecuteUpdateAsync(u => u.SetProperty(w => w.Type, WorkspaceType.DotNetDependency));
            links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
            feature = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, workspaceId, "partial");
            foreach (var link in links)
                await WorkspaceRoleTestHelpers.AddFeatureRowAsync(db, feature, link.WorkspaceRepositoryId, @"C:\wt");
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceRepositoryId == links[1].WorkspaceRepositoryId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, WorkspaceFeatureRepositoryState.NeedsRepair));
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync(
            capabilities: McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive));
        var arguments = "{\"workspaceId\":" + workspaceId + ",\"contextId\":" + feature.Value + more.Replace("{0}", links[0].RepositoryId.ToString()) + "}";

        var result = await client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments));

        var payload = McpResultReader.Read(result).Payload;
        Assert.True(result.IsError);
        Assert.Equal(("FeatureRepositoryNeedsRepair", "repair"), (payload.GetProperty("reason").GetString(), payload.GetProperty("nextAction").GetString()));
        Assert.Contains("'alpha-repo1' of Feature 'partial' needs repair", payload.GetProperty("message").GetString());
        Assert.Contains("gm_feature_repair", payload.GetProperty("message").GetString());

        // Repair refuses a Feature whose removal did not finish, so that one is for the user.
        await using (var db = await server.CreateDbAsync())
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(u => u.SetProperty(r => r.RemovalOutcomeJson, "{}"));
        payload = McpResultReader.Read(await client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments))).Payload;
        Assert.Equal(("FeatureRepositoryNeedsRepair", "ask_user"), (payload.GetProperty("reason").GetString(), payload.GetProperty("nextAction").GetString()));
        Assert.DoesNotContain("gm_feature_repair", payload.GetProperty("message").GetString());

        // Only the Feature says it: Update and Push does not run then either.
        if (tool != "gm_publish" || more.Length > 0)
        {
            Assert.Empty(server.Worker.Calls);
            return;
        }
        await using (var db = await server.CreateDbAsync())
        {
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(u => u.SetProperty(r => r.RemovalOutcomeJson, (string?)null).SetProperty(r => r.State, WorkspaceFeatureRepositoryState.Ready));
            await db.WorkspaceFeatures.ExecuteUpdateAsync(u => u.SetProperty(f => f.LifecycleState, WorkspaceFeatureLifecycleState.NeedsRepair));
        }
        payload = McpResultReader.Read(await client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments))).Payload;
        Assert.Equal("repair", payload.GetProperty("nextAction").GetString());
        Assert.Contains("gm_feature_repair", payload.GetProperty("message").GetString());
        Assert.Empty(server.Worker.Calls);
    }

    private sealed class Steps : IProgress<OperationProgress>
    {
        public int Count { get; private set; }

        public void Report(OperationProgress value) => Count++;
    }

    private int _merges;

    /// <summary>GitHub answers only the merge of a pull request: merged.</summary>
    private sealed class MergingGitHub(Action merged) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Put || !request.RequestUri!.AbsolutePath.EndsWith("/merge", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            merged();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"merged":true,"sha":"abc"}""", Encoding.UTF8, "application/json") });
        }
    }

    /// <summary>The scenario of the reads, with commits to push in both repositories and a GitHub that merges.</summary>
    private async Task<Scenario> CreateAsync(WorkspaceFeatureRepositoryState otherRow)
    {
        var ctx = await SyncStateTestContext.CreateAsync(userToken: "token", configureServices: services =>
        {
            services.AddSingleton(new HttpClient(new MergingGitHub(() => Interlocked.Increment(ref _merges))));
            PolicyHarness.AddFacades(services);
        });
        await ctx.UseDotNetDependencyProfileAsync();
        var s = await Scenario.CreateAsync(otherRow, ctx);
        await using var db = await s.Asked.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.WorkspaceRepositoryContextStates.Where(x => x.WorkspaceFeatureContextId == s.Asked.Feature.Value)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.OutgoingCommits, 1).SetProperty(x => x.BranchHasUpstream, true));
        return s;
    }
}
