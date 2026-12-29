using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using GrayMoon.Application.Ai;
using GrayMoon.Common.Ai;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// gm_pull_request_create works as the New Pull Request dialog with its defaults: every eligible repository, the base
/// GrayMoon resolves (the parent branch, never a name the caller picks), one title, and unpushed branches pushed first.
/// A parent branch that is not on the remote sends nothing and asks the user.
/// </summary>
public sealed class McpPullRequestToolTests
{
    private sealed class RecordingPullRequests : IWorkspacePullRequestOperations
    {
        public Task<IReadOnlyDictionary<int, MergeMethodOptions>> GetMergeMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken) =>
            Task.FromResult(Operations.TestMergeMethods.Answer(requests));

        public List<(CreatePullRequestRequest Request, WorkspaceFeatureContextId Context)> Created { get; } = [];

        /// <summary>When set, a create signals <see cref="Entered"/> and then waits for it, holding the operation's lock.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<CreatePullRequestResult>> CreateAsync(int workspaceId, IReadOnlyList<CreatePullRequestRequest> requests,
            IProgress<CreatePullRequestProgress>? progress, CancellationToken cancellationToken, WorkspaceFeatureContextId contextId)
        {
            Created.AddRange(requests.Select(r => (r, contextId)));
            Entered.TrySetResult();
            if (Gate is { } gate)
                await gate.Task;
            return requests.Select(r => new CreatePullRequestResult
            {
                RepositoryId = r.RepositoryId, RepositoryName = r.RepositoryName, Success = true, PullRequestNumber = 7,
                PullRequestUrl = $"https://github.com/example-org/{r.RepositoryName}/pull/7",
            }).ToList();
        }

        public Task<MergeResult> MergeAsync(int workspaceId, int repositoryId, int prNumber, MergeMethod method, string? expectedHeadSha, CancellationToken cancellationToken, WorkspaceFeatureContextId contextId) => throw new NotSupportedException();
        public Task<IReadOnlyList<MergePullRequestResult>> MergeManyAsync(int workspaceId, IReadOnlyList<MergePullRequestRequest> requests, IProgress<MergePullRequestProgress>? progress, CancellationToken cancellationToken, WorkspaceFeatureContextId contextId) => throw new NotSupportedException();
        public Task<MergeResult> UpdateTitleAsync(int workspaceId, int repositoryId, int prNumber, string title, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MergeResult> CloseAsync(int workspaceId, int repositoryId, int prNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingPush : IWorkspacePushOperations
    {
        public HashSet<int> NeedingPush { get; } = [];
        public List<(IReadOnlySet<int> Ids, bool Synchronized, int ContextId)> Pushes { get; } = [];

        public Task<WorkspacePushPlan> GetPlanAsync(int workspaceId, WorkspaceFeatureContextId contextId, int? maxLevel = null, CancellationToken cancellationToken = default, IProgress<OperationProgress>? progress = null) =>
            throw new NotSupportedException();

        public Task<IReadOnlySet<int>> GetRepositoryIdsNeedingPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlySet<int> repositoryIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<int>>(repositoryIds.Where(NeedingPush.Contains).ToHashSet());

        public Task<OperationResult> PushAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlySet<int> repositoryIds, bool synchronizedPush, IReadOnlySet<string> requiredPackageIds,
            IProgress<OperationProgress>? progress = null, IReadOnlySet<int>? syncedRepoIds = null, CancellationToken cancellationToken = default, string? runId = null, bool restorePackages = true)
        {
            Pushes.Add((repositoryIds, synchronizedPush, contextId.Value));
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> PushPendingAsync(int workspaceId, WorkspaceFeatureContextId contextId, bool synchronizedPush, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default, bool restorePackages = true) =>
            throw new NotSupportedException();

        public Task<OperationResult> PushSingleAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string? branchName, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed record Seeded(McpTestServer Server, RecordingPullRequests PullRequests, RecordingPush Push, int WorkspaceId, int ContextId, int[] RepositoryIds)
    {
        public List<AiPullRequestScope> Written { get; } = [];

        /// <summary>The provider menu: Claude is pinned and available unless a test says otherwise.</summary>
        public AiProviderMenu Providers { get; set; } = new([new AiProviderOption("claude", "Claude", "", true, null, null, true, null)], "claude", null);

        public AiGenerationResult<GeneratedPullRequestText> Text { get; set; } = new(new GeneratedPullRequestText("Add sign-in", "Adds the sign-in page."), null, "claude", null);
    }

    private const McpCapabilities Full = McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush;

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    /// <summary>
    /// A Workspace with a Feature of three repositories on <c>feature/login</c>, created from <paramref name="parentBranch"/>
    /// (recorded as <c>origin/...</c>, as Create Feature does): repo0 and repo1 have commits, repo2 is still at its branch point.
    /// Only <paramref name="remoteBranches"/> are on the remote.
    /// </summary>
    private static async Task<Seeded> FeatureAsync(string parentBranch, params string[] remoteBranches)
    {
        var pullRequests = new RecordingPullRequests();
        var push = new RecordingPush();
        Seeded? seeded = null;
        var (ai, _) = McpFake<IWorkspaceAiGenerationOperations>.Create(new()
        {
            ["GetProvidersAsync"] = _ => Task.FromResult(seeded!.Providers),
            ["GeneratePullRequestTextAsync"] = args =>
            {
                seeded!.Written.Add((AiPullRequestScope)args[0]!);
                return Task.FromResult(seeded.Text);
            },
        });
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton(ai);
            s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests);
            s.AddSingleton<IWorkspacePushOperations>(push);
        });
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 3);
        await using var db = await server.CreateDbAsync();
        var now = DateTime.UtcNow;
        var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "login", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();

        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        for (var i = 0; i < links.Count; i++)
        {
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                WorktreePath = $@"C:\wt\{i}", BaseCommitSha = $"base{i}", ParentBranchName = "origin/" + parentBranch,
                CreatedAt = now, State = WorkspaceFeatureRepositoryState.Ready,
            });
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                BranchName = "feature/login", HeadCommit = i == 2 ? "base2" : $"head{i}", BranchHasUpstream = true,
            });
            foreach (var remote in remoteBranches)
                db.RepositoryBranches.Add(new RepositoryBranch { WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, BranchName = "origin/" + remote, IsRemote = true, IsDefault = remote == "main" });
        }

        await db.SaveChangesAsync();
        return seeded = new Seeded(server, pullRequests, push, workspaceId, context.WorkspaceFeatureContextId, links.Select(l => l.RepositoryId).ToArray());
    }

    [Fact]
    public async Task A_Feature_opens_every_eligible_pull_request_to_its_parent_branch_and_pushes_an_unpushed_branch_first()
    {
        var f = await FeatureAsync("develop", "main", "develop");
        await using var owned = f.Server;
        await using (var db = await f.Server.CreateDbAsync())
        {
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == f.RepositoryIds[1]);
            await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == f.ContextId && s.WorkspaceRepositoryId == link.WorkspaceRepositoryId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.BranchHasUpstream, false));
        }
        f.Push.NeedingPush.Add(f.RepositoryIds[1]);
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));

        // No repository list, no text, no base: the dialog's defaults, and the pinned provider writes the text once for all.
        var receipt = McpResultReader.Read(await Call(client, "gm_pull_request_create",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal(
            [(f.RepositoryIds[0], "feature/login", "develop", "Add sign-in", "Adds the sign-in page."), (f.RepositoryIds[1], "feature/login", "develop", "Add sign-in", "Adds the sign-in page.")],
            f.PullRequests.Created.Select(c => (c.Request.RepositoryId, c.Request.HeadBranch, c.Request.BaseBranch, c.Request.Title, c.Request.Body)));
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[1]], Assert.Single(f.Written).Repositories.Select(r => r.RepositoryId));
        Assert.All(f.PullRequests.Created, c => Assert.Equal(f.ContextId, c.Context.Value));
        var (pushed, synchronized, pushContext) = Assert.Single(f.Push.Pushes);
        Assert.Equal(new HashSet<int> { f.RepositoryIds[1] }, pushed);
        Assert.False(synchronized);
        Assert.Equal(f.ContextId, pushContext);

        var targets = receipt.GetProperty("targets").EnumerateArray().ToList();
        Assert.Contains("into develop", targets[0].GetProperty("message").GetString());
        Assert.Contains("branch pushed first", targets[1].GetProperty("message").GetString());
        // repo2 is still at its branch point: reported, not opened.
        Assert.Equal("Skipped", targets[2].GetProperty("status").GetString());
        Assert.StartsWith("NothingToMerge", targets[2].GetProperty("message").GetString());
    }

    /// <summary>The text is never replaced by a title made from the branch name: no provider, or no text, opens and pushes nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_text_from_the_pinned_provider_nothing_is_pushed_or_opened(bool pinned)
    {
        var f = await FeatureAsync("develop", "main", "develop");
        await using var owned = f.Server;
        f.Push.NeedingPush.Add(f.RepositoryIds[1]);
        if (pinned)
            f.Text = AiGenerationResult<GeneratedPullRequestText>.Fail("claude", AiGenerationErrorKind.WorkerUnavailable, "The provider timed out.");
        else
            f.Providers = f.Providers with { PinnedProviderId = null };
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));

        var payload = McpResultReader.Read(await Call(client, "gm_pull_request_create",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, waitMs = 15000 })).Payload;

        if (pinned)
        {
            Assert.Equal("Failed", payload.GetProperty("outcome").GetString());
            Assert.Contains("The provider timed out. Nothing was pushed or sent.", payload.GetProperty("summary").GetString());
        }
        else
        {
            Assert.Equal("NoAiProvider", payload.GetProperty("reason").GetString());
            Assert.Contains("Pass a title and body", payload.GetProperty("message").GetString());
        }

        Assert.Empty(f.PullRequests.Created);
        Assert.Empty(f.Push.Pushes);
    }

    /// <summary>With the agent's own text no provider is asked; a body alone gets the dialog's title.</summary>
    [Fact]
    public async Task Text_the_agent_passes_is_used_without_a_provider()
    {
        var f = await FeatureAsync("develop", "main", "develop");
        await using var owned = f.Server;
        f.Providers = AiProviderMenu.Empty;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));

        await Call(client, "gm_pull_request_create", new { workspaceId = f.WorkspaceId, contextId = f.ContextId, body = "Why.", waitMs = 15000 });

        Assert.Empty(f.Written);
        Assert.Equal(2, f.PullRequests.Created.Count);
        Assert.All(f.PullRequests.Created, c => Assert.Equal((PullRequestTitleHelper.BuildDefaultTitle("feature/login"), "Why."), (c.Request.Title, c.Request.Body)));
    }

    /// <summary>
    /// Triage 2026-12-17, #3: creating pull requests took the whole-Workspace lock, so a person's Fetch was refused in
    /// every context while the agent pushed and opened them. It now locks only the Feature it works in.
    /// </summary>
    [Fact]
    public async Task Creating_pull_requests_locks_only_the_Feature_so_a_person_s_Fetch_in_the_Workspace_runs()
    {
        var f = await FeatureAsync("develop", "main", "develop");
        await using var owned = f.Server;
        f.PullRequests.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int workspaceContextId;
        await using (var db = await f.Server.CreateDbAsync())
        {
            workspaceContextId = await db.WorkspaceFeatureContexts
                .Where(c => c.WorkspaceId == f.WorkspaceId && c.Kind == WorkspaceFeatureContextKind.Workspace)
                .Select(c => c.WorkspaceFeatureContextId).SingleAsync();
        }

        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));
        await Call(client, "gm_pull_request_create", new { workspaceId = f.WorkspaceId, contextId = f.ContextId, waitMs = 0 });
        await f.PullRequests.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(f.ContextId, AgentContextLockProbe.Running(f.Server, f.WorkspaceId).Scope.ContextId?.Value);
        Assert.True(AgentContextLockProbe.PersonFetchStarts(f.Server, f.WorkspaceId, workspaceContextId, isFeatureContext: false));
        Assert.False(AgentContextLockProbe.PersonFetchStarts(f.Server, f.WorkspaceId, f.ContextId, isFeatureContext: true));
        Assert.False(AgentContextLockProbe.StructuralStarts(f.Server, f.WorkspaceId));

        f.PullRequests.Gate.SetResult();
        await AgentContextLockProbe.WaitIdleAsync(f.Server, f.WorkspaceId);
    }

    [Fact]
    public async Task A_parent_branch_that_was_never_pushed_pushes_and_sends_nothing_and_asks_the_user()
    {
        var f = await FeatureAsync("embedded-documents", "main");
        await using var owned = f.Server;
        f.Push.NeedingPush.Add(f.RepositoryIds[0]);
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));

        var refused = await Call(client, "gm_pull_request_create", new { workspaceId = f.WorkspaceId, contextId = f.ContextId, title = "Login" });

        Assert.True(refused.IsError);
        var payload = McpResultReader.Read(refused).Payload;
        Assert.Equal("ParentBranchNotPublished", payload.GetProperty("reason").GetString());
        Assert.Equal("ask_user", payload.GetProperty("nextAction").GetString());
        Assert.Contains("Push embedded-documents first", payload.GetProperty("message").GetString());
        Assert.Empty(f.PullRequests.Created);
        Assert.Empty(f.Push.Pushes);
    }

    [Fact]
    public async Task A_base_branch_cannot_be_named_and_a_repository_with_nothing_to_merge_is_refused()
    {
        var f = await FeatureAsync("develop", "main", "develop");
        await using var owned = f.Server;
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", Full));

        var named = await Assert.ThrowsAsync<McpProtocolException>(() => Call(client, "gm_pull_request_create",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, baseBranch = "main" }));
        Assert.Contains("baseBranch", named.Message);

        var nothing = await Call(client, "gm_pull_request_create",
            new { workspaceId = f.WorkspaceId, contextId = f.ContextId, repositoryIds = new[] { f.RepositoryIds[2] } });
        Assert.Equal("NothingToMerge", McpResultReader.Read(nothing).Payload.GetProperty("reason").GetString());
        Assert.Empty(f.PullRequests.Created);
    }

    [Fact]
    public async Task A_Workspace_branch_targets_the_branch_it_was_created_from()
    {
        var pullRequests = new RecordingPullRequests();
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton<IWorkspacePullRequestOperations>(pullRequests));
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        int[] ids;
        await using (var db = await server.CreateDbAsync())
        {
            var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
            foreach (var link in links)
            {
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                    BranchName = "topic", BranchHasUpstream = true, DefaultBranchAheadCommits = 2,
                });
                db.RepositoryBranches.AddRange(
                    new RepositoryBranch { WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "origin/main", IsRemote = true, IsDefault = true },
                    new RepositoryBranch { WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "origin/release/2.4", IsRemote = true });
            }

            // Only repo0's branch was created by GrayMoon (Prepare Workspace from release/2.4); repo1 has no baseline.
            db.WorkspaceRepositoryBranchBaselines.Add(new WorkspaceRepositoryBranchBaseline
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[0].WorkspaceRepositoryId, BranchName = "topic",
                ParentBranchName = "release/2.4", BaseCommitSha = "abc123", CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            ids = links.Select(l => l.RepositoryId).ToArray();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));
        var receipt = McpResultReader.Read(await Call(client, "gm_pull_request_create",
            new { workspaceId, title = "Add a", body = "Why.", draft = true, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal(
            [(ids[0], "release/2.4", "example-org", "Add a", "Why.", true), (ids[1], "main", "example-org", "Add a", "Why.", true)],
            pullRequests.Created.Select(c => (c.Request.RepositoryId, c.Request.BaseBranch, c.Request.Owner, c.Request.Title, c.Request.Body, c.Request.IsDraft)));
    }
}
