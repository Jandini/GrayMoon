using System.Net;
using System.Text;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.GitProviders;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// The Repositories page showed a pull request opened or merged elsewhere (an MCP tool, a merge run, another tab) only at
/// its next poll, and one opened through MCP not even then until GitHub was asked again (2026-12-21). Every write that
/// changes what a badge shows now tells the browsers at once, for the context it belongs to, and opening a pull request
/// stores it in that context's rows, for the dialog and MCP alike.
/// </summary>
public sealed class PullRequestBadgeBroadcastTests
{
    private const string FeatureBranch = "feat-x";

    [Fact]
    public async Task A_refresh_that_finds_a_new_pull_request_tells_the_browsers_once_and_the_same_answer_again_tells_nothing()
    {
        var provider = new FakeGitProvider { Answer = Pr(10, "open") };
        await using var ctx = await CreateAsync(provider);
        var special = (await ctx.GetSpecialContextIdAsync()).Value;

        await RefreshWorkspaceAsync(ctx);
        await RefreshWorkspaceAsync(ctx);
        Assert.Equal([(ctx.WorkspaceId, special)], Changes(ctx));

        provider.Answer = Pr(10, "closed", merged: true);
        await RefreshWorkspaceAsync(ctx);
        Assert.Equal([(ctx.WorkspaceId, special), (ctx.WorkspaceId, special)], Changes(ctx));
    }

    /// <summary>
    /// Regression: <c>gm_pull_request_create</c> (and the wrap of a merge run) opened the pull request on GitHub but never
    /// stored it, so a Feature's grid showed no badge until its poll asked GitHub again. It is stored in the Feature's own
    /// rows, for the Feature's branch, never in the Workspace's row of the main checkouts.
    /// </summary>
    [Fact]
    public async Task A_pull_request_opened_in_a_feature_is_stored_in_the_feature_rows_at_once_and_the_browsers_are_told()
    {
        var provider = new FakeGitProvider { Answer = Pr(10, "open") };
        await using var ctx = await CreateAsync(provider);
        var feature = await SeedFeatureAsync(ctx);

        var created = await CreateAsync(ctx, feature);

        Assert.True(Assert.Single(created).Success);
        Assert.Equal([FeatureBranch], provider.Branches);
        Assert.Equal(10, (await ReadFeatureRowAsync(ctx, feature))?.PullRequestNumber);
        Assert.Null((await ctx.ReadPullRequestAsync())?.PullRequestNumber);
        Assert.Equal([(ctx.WorkspaceId, feature.Value)], Changes(ctx));
    }

    /// <summary>
    /// Regression: a merge in a Feature (a merge run, <c>gm_merge</c>) wrote "merged" into the Workspace's row of the main
    /// checkouts and refreshed that row, so the Feature's own badge kept showing the open pull request until its next
    /// refresh. The merge is stored in the Feature's rows, and the Workspace's row is not touched.
    /// </summary>
    [Fact]
    public async Task A_merge_in_a_feature_is_stored_in_the_feature_rows_and_never_in_the_main_checkouts_row()
    {
        var provider = new FakeGitProvider { Answer = Pr(10, "closed", merged: true) };
        await using var ctx = await SyncStateTestContext.CreateAsync(
            userToken: "token",
            configureServices: services =>
            {
                services.AddScoped<IGitProviderResolver>(_ => new FakeGitProviderResolver(provider));
                services.AddSingleton(new HttpClient(new MergingGitHub()));
            });
        var feature = await SeedFeatureAsync(ctx);

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>()
            .MergePullRequestAsync(ctx.WorkspaceId, ctx.RepositoryId, 10, MergeMethod.Squash, expectedHeadSha: null, CancellationToken.None, feature);

        Assert.True(result.Success, result.Message);
        var row = await ReadFeatureRowAsync(ctx, feature);
        Assert.Equal(10, row?.PullRequestNumber);
        Assert.NotNull(row?.MergedAt);
        Assert.Null(await ctx.ReadPullRequestAsync());
        Assert.Equal([FeatureBranch], provider.Branches);
        Assert.All(Changes(ctx), c => Assert.Equal((ctx.WorkspaceId, feature.Value), c));
        Assert.NotEmpty(Changes(ctx));
    }

    /// <summary>
    /// Regression: a bulk merge (Merge PRs...) in a Feature wrote "merged" into the Workspace's rows of the main
    /// checkouts, so the Feature's badges kept showing open pull requests until the page's next poll. GitHub does not
    /// answer the read after the merge here: the merge itself stores "merged".
    /// </summary>
    [Fact]
    public async Task A_bulk_merge_in_a_feature_is_stored_in_the_feature_rows_and_never_in_the_main_checkouts_row()
    {
        var provider = new FakeGitProvider { Down = true };
        await using var ctx = await SyncStateTestContext.CreateAsync(
            userToken: "token",
            configureServices: services =>
            {
                services.AddScoped<IGitProviderResolver>(_ => new FakeGitProviderResolver(provider));
                services.AddSingleton(new HttpClient(new MergingGitHub()));
            });
        var feature = await SeedFeatureAsync(ctx);

        await using var scope = ctx.CreateScope();
        var operations = new WorkspacePullRequestOperations(
            new OpeningPullRequestService(),
            scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>(),
            scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryOperationPolicy>(),
            NullLogger<WorkspacePullRequestOperations>.Instance);
        var results = await operations.MergeManyAsync(
            ctx.WorkspaceId,
            [new MergePullRequestRequest { RepositoryId = ctx.RepositoryId, PrNumber = 10, Method = MergeMethod.Squash }],
            progress: null,
            CancellationToken.None,
            feature);

        Assert.True(Assert.Single(results).Success);
        var row = await ReadFeatureRowAsync(ctx, feature);
        Assert.Equal(10, row?.PullRequestNumber);
        Assert.NotNull(row?.MergedAt);
        Assert.Null(await ctx.ReadPullRequestAsync());
        Assert.Equal([(ctx.WorkspaceId, feature.Value)], Changes(ctx));
    }

    /// <summary>
    /// Regression (2026-12-23, pull request 659): the open Repositories page had asked GitHub before the pull request
    /// existed. Its next poll ticks reused that answer and wrote it over the row the create had stored, so
    /// <c>gm_merge</c> found no pull request ("NeedsPullRequest", then "659 -> none").
    /// </summary>
    [Fact]
    public async Task A_page_poll_that_reuses_its_earlier_answer_keeps_the_pull_request_opened_since()
    {
        var provider = new FakeGitProvider { Answer = null };
        await using var ctx = await CreateAsync(provider);
        var feature = await SeedFeatureAsync(ctx);
        // The page's own service (one per browser tab), which outlives the create that runs in another scope.
        await using var page = ctx.CreateScope();
        var service = page.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();
        async Task<PullRequestRefreshOutcome> PollAsync() => (await service.RefreshContextPullRequestsAsync(
            ctx.WorkspaceId, feature.Value, new Dictionary<int, string?> { [ctx.RepositoryId] = FeatureBranch }, backgroundPoll: true))[ctx.RepositoryId];
        Assert.Equal(PullRequestRefreshOutcome.Refreshed, await PollAsync());

        provider.Answer = Pr(10, "open");
        await CreateAsync(ctx, feature);
        Assert.Equal(PullRequestRefreshOutcome.CacheHit, await PollAsync());

        Assert.Equal(10, (await ReadFeatureRowAsync(ctx, feature))?.PullRequestNumber);
        Assert.Equal([(ctx.WorkspaceId, feature.Value)], Changes(ctx));
    }

    /// <summary>A reused answer writes nothing, so an answer read for one context is not taken for a row of another.</summary>
    [Fact]
    public async Task A_context_asks_GitHub_itself_the_first_time_although_another_context_just_asked_for_the_same_branch()
    {
        var provider = new FakeGitProvider { Answer = Pr(10, "open") };
        await using var ctx = await CreateAsync(provider);
        var first = await SeedFeatureAsync(ctx);
        var second = await SeedFeatureAsync(ctx, "feat-y");
        await using var scope = ctx.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();

        foreach (var feature in new[] { first, second })
        {
            await service.RefreshContextPullRequestsAsync(
                ctx.WorkspaceId, feature.Value, new Dictionary<int, string?> { [ctx.RepositoryId] = FeatureBranch }, backgroundPoll: true);
            Assert.Equal(10, (await ReadFeatureRowAsync(ctx, feature))?.PullRequestNumber);
        }
    }

    [Fact]
    public async Task A_pull_request_opened_in_the_main_checkouts_is_stored_in_the_workspace_row_at_once()
    {
        var provider = new FakeGitProvider { Answer = Pr(10, "open") };
        await using var ctx = await CreateAsync(provider);
        var special = (await ctx.GetSpecialContextIdAsync()).Value;

        await CreateAsync(ctx, new WorkspaceFeatureContextId(special));

        Assert.Equal(10, (await ctx.ReadPullRequestAsync())?.PullRequestNumber);
        Assert.Equal([(ctx.WorkspaceId, special)], Changes(ctx));
    }

    private static PullRequestInfo Pr(int number, string state, bool merged = false) =>
        new() { Number = number, State = state, MergedAt = merged ? DateTimeOffset.UtcNow : null };

    private static List<(int WorkspaceId, int ContextId)> Changes(SyncStateTestContext ctx) =>
        [.. ctx.Broadcasts.Where(b => b.Method == WorkspacePullRequestService.PullRequestsChangedEvent).Select(b => ((int)b.Args[0]!, (int)b.Args[1]!))];

    private static async Task<SyncStateTestContext> CreateAsync(FakeGitProvider provider) =>
        await SyncStateTestContext.CreateAsync(
            userToken: "token",
            configureServices: services => services.AddScoped<IGitProviderResolver>(_ => new FakeGitProviderResolver(provider)));

    private static async Task RefreshWorkspaceAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>()
            .RefreshPullRequestsAsync(ctx.WorkspaceId, [ctx.RepositoryId], force: true);
    }

    private static async Task<IReadOnlyList<CreatePullRequestResult>> CreateAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId)
    {
        await using var scope = ctx.CreateScope();
        var operations = new WorkspacePullRequestOperations(
            new OpeningPullRequestService(),
            scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>(),
            scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryOperationPolicy>(),
            NullLogger<WorkspacePullRequestOperations>.Instance);
        return await operations.CreateAsync(
            ctx.WorkspaceId,
            [new CreatePullRequestRequest { RepositoryId = ctx.RepositoryId, Owner = "acme", RepositoryName = "api", HeadBranch = FeatureBranch, BaseBranch = "main", Title = "title" }],
            progress: null,
            CancellationToken.None,
            contextId);
    }

    /// <summary>A Feature with the test repository checked out on <see cref="FeatureBranch"/>.</summary>
    private static async Task<WorkspaceFeatureContextId> SeedFeatureAsync(SyncStateTestContext ctx, string name = FeatureBranch)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
            Name = name,
            LifecycleState = WorkspaceFeatureLifecycleState.Ready,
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
        };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();

        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            WorktreePath = @"C:\gm-features\feat-x\api",
            BaseCommitSha = "abc123",
            CreatedAt = DateTime.UtcNow,
            State = WorkspaceFeatureRepositoryState.Ready,
        });
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            BranchName = FeatureBranch,
        });
        await db.SaveChangesAsync();
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    private static async Task<WorkspaceRepositoryContextPullRequest?> ReadFeatureRowAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId feature)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.WorkspaceRepositoryContextPullRequests.AsNoTracking()
            .SingleOrDefaultAsync(r => r.WorkspaceFeatureContextId == feature.Value && r.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
    }

    /// <summary>GitHub's create: every request succeeds as pull request 10.</summary>
    private sealed class OpeningPullRequestService : IPullRequestService
    {
        public Task<CreatePullRequestResult> CreatePullRequestAsync(CreatePullRequestRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(Opened(request));

        public Task<IReadOnlyList<CreatePullRequestResult>> CreatePullRequestsAsync(
            IReadOnlyList<CreatePullRequestRequest> requests, IProgress<CreatePullRequestProgress>? progress, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CreatePullRequestResult>>([.. requests.Select(Opened)]);

        private static CreatePullRequestResult Opened(CreatePullRequestRequest request) => new()
        {
            RepositoryId = request.RepositoryId,
            RepositoryName = request.RepositoryName,
            Success = true,
            PullRequestNumber = 10,
            PullRequestUrl = "https://github.com/acme/api/pull/10",
        };

        public Task<IReadOnlyList<string>> GetCollaboratorLoginsAsync(int repositoryId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetTeamSlugsAsync(int repositoryId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PullRequestReviewerCandidates> GetReviewerCandidatesAsync(IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>GitHub answering only the merge of a pull request (PUT .../pulls/{n}/merge): merged.</summary>
    private sealed class MergingGitHub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/merge", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"merged":true,"sha":"abc","message":"Pull Request successfully merged"}""", Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
    }

    private sealed class FakeGitProviderResolver(IGitProvider provider) : IGitProviderResolver
    {
        public IGitProvider Get(ConnectorType connectorType) => provider;
    }

    /// <summary>Answers every branch lookup with <see cref="Answer"/> and records the branches asked for.</summary>
    private sealed class FakeGitProvider : IGitProvider
    {
        private readonly object _lock = new();
        private readonly List<string> _branches = [];

        public PullRequestInfo? Answer { get; set; }
        public bool Down { get; set; }
        public ConnectorType ConnectorType => ConnectorType.GitHub;

        public IReadOnlyList<string> Branches
        {
            get
            {
                lock (_lock)
                    return _branches.ToList();
            }
        }

        public Task<PullRequestInfo?> FindPullRequestForBranchAsync(
            Connector connector, string targetCloneUrl, string headCloneUrl, string branch, CancellationToken cancellationToken = default)
        {
            lock (_lock)
                _branches.Add(branch);
            if (Down)
                return Task.FromException<PullRequestInfo?>(new HttpRequestException("GitHub is down."));
            return Task.FromResult(Answer is { } pr ? new PullRequestInfo { Number = pr.Number, State = pr.State, MergedAt = pr.MergedAt } : null);
        }

        public Task<PullRequestInfo?> GetPullRequestByNumberAsync(
            Connector connector, string targetCloneUrl, int number, string? headBranch, CancellationToken cancellationToken = default) =>
            Task.FromResult<PullRequestInfo?>(null);
    }
}
