using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Merging;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Versions;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static GrayMoon.App.Tests.Features.FeatureMembershipCallSiteTests;
using static GrayMoon.App.Tests.Features.FeatureMembershipPathTests;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// What a Feature shows and plans are its members (R13, R28). A repository without a row, and one that is still being
/// added, is not in a list, not on a level and not an end of a dependency. Both repositories have everything else a read
/// looks for (stored state, changes, projects that use each other, a pull request), so only the membership can leave one out.
/// </summary>
public sealed class FeatureMembershipReadTests
{
    private const int MemberLevel = 2;
    private const int OtherLevel = 1;

    private static IWorkspaceRepositoryLinkListQueryService Grid(Asked a) => new WorkspaceRepositoryLinkListQueryService(Factory(a));
    private static WorkspaceProjectRepository Projects(Asked a) => a.Get<WorkspaceProjectRepository>();
    private static WorkspaceGitChangesReadService Changes(Asked a) => new(Factory(a));
    private static IDbContextFactory<AppDbContext> Factory(Asked a) => a.Get<IDbContextFactory<AppDbContext>>();
    private static McpContextRef Mcp(Asked a) => new(new McpWorkspaceRef(a.Ctx.WorkspaceId, "ws", false, ""), a.Feature.Value, false, "partial", 0);

    /// <summary>The <c>RepositoryId</c> of each repository a read answers with. It is asked about both (<c>ids</c>, <c>links</c>).</summary>
    private static readonly Dictionary<string, Func<Asked, int[], int[], Task<IEnumerable<int>>>> Reads = new()
    {
        ["grid page"] = async (a, _, _) => (await Grid(a).GetPageAsync(new WorkspaceRepositoryLinkListRequest(a.Ctx.WorkspaceId, null, 50, null), a.Feature, false)).Items.Select(i => i.RepositoryId),
        ["grid index"] = async (a, _, _) => (await Grid(a).GetIndexAsync(new WorkspaceRepositoryLinkListFilter(a.Ctx.WorkspaceId, null), a.Feature, false)).Select(i => i.RepositoryId),
        ["grid rows by id"] = async (a, _, links) => (await Grid(a).GetByIdsAsync(a.Ctx.WorkspaceId, links, a.Feature, false)).Select(i => i.RepositoryId),
        ["repositories of a level"] = async (a, _, _) =>
        [
            .. await Grid(a).GetRepositoryIdsAtLevelAsync(a.Ctx.WorkspaceId, OtherLevel, null, a.Feature, false),
            .. await Grid(a).GetRepositoryIdsAtLevelAsync(a.Ctx.WorkspaceId, MemberLevel, null, a.Feature, false),
        ],
        ["all snapshots"] = async (a, _, _) => (await Grid(a).GetAllSnapshotsAsync(a.Ctx.WorkspaceId, a.Feature, false)).Select(i => i.RepositoryId),
        ["snapshots by id"] = async (a, ids, _) => (await Grid(a).GetSnapshotsAsync(a.Ctx.WorkspaceId, ids, a.Feature, false)).Keys,
        ["one snapshot"] = async (a, ids, _) =>
        {
            var found = new List<int>();
            foreach (var id in ids)
            {
                if (await Grid(a).GetSnapshotAsync(a.Ctx.WorkspaceId, id, a.Feature, false) is { } row)
                    found.Add(row.RepositoryId);
            }

            return found;
        },
        ["dependency graph"] = async (a, _, _) => (await Projects(a).GetRepositoryDependencyGraphAsync(a.Ctx.WorkspaceId, (WorkspaceFeatureContextId?)a.Feature)).Nodes.Select(n => n.RepositoryId),
        ["projects"] = async (a, _, _) => (await Projects(a).GetByWorkspaceIdAsync(a.Ctx.WorkspaceId, a.Feature.Value)).Select(p => p.RepositoryId).Distinct(),
        ["packages"] = async (a, _, _) => (await Projects(a).GetPackagesByWorkspaceIdAsync(a.Ctx.WorkspaceId, a.Feature.Value)).Select(p => p.RepositoryId).Distinct(),
        ["levels and versions"] = async (a, _, _) => (await Projects(a).GetContextVersionAndLevelByRepoAsync(a.Ctx.WorkspaceId, a.Feature.Value, default)).LevelByRepo.Keys,
        ["push plan"] = async (a, _, _) => (await Projects(a).GetPushPlanPayloadAsync(a.Ctx.WorkspaceId, a.Feature.Value)).Select(p => p.RepoId),
        ["push plan without dependencies"] = async (a, _, _) => (await Projects(a).GetPushPayloadWithoutDependenciesAsync(a.Ctx.WorkspaceId, a.Feature.Value)).Select(p => p.RepoId),
        ["version consumers"] = async (a, _, _) =>
        {
            await using var db = await Factory(a).CreateDbContextAsync();
            return (await VersionConsumerReader.LoadAsync(db, a.Ctx.WorkspaceId, a.Feature.Value, false, default)).Keys;
        },
        ["changes of the context"] = async (a, _, _) => (await Changes(a).GetContextAsync(a.Ctx.WorkspaceId, a.Feature, default)).Repositories.Select(r => r.RepositoryId),
        ["change counts of the context"] = async (a, _, _) => (await Changes(a).GetContextSummariesAsync(a.Ctx.WorkspaceId, a.Feature, default)).Repositories.Select(r => r.RepositoryId),
        ["changes of one repository"] = (a, ids, _) => WhereAsync(ids, ids, async id => await Changes(a).GetRepositoryAsync(a.Ctx.WorkspaceId, a.Feature, id, default) is not null),
        ["change counts of one repository"] = (a, ids, _) => WhereAsync(ids, ids, async id => await Changes(a).GetRepositorySummaryAsync(a.Ctx.WorkspaceId, a.Feature, id, default) is not null),
        ["changed paths"] = (a, ids, links) => WhereAsync(ids, links, async link => (await Changes(a).GetEntryPathsAsync(a.Ctx.WorkspaceId, a.Feature, link, false, "", default)).Count > 0),
        ["one changed path"] = (a, ids, links) => WhereAsync(ids, links, link => Changes(a).EntryExistsAsync(a.Ctx.WorkspaceId, a.Feature, link, false, "changed.txt", default)),
        ["a page of changes"] = (a, ids, links) => WhereAsync(ids, links, async link =>
            (await Changes(a).GetEntryPageAsync(a.Ctx.WorkspaceId, a.Feature, link, false, "", null, 50, null, default)).Children.Count > 0),
        ["a filtered page of changes"] = (a, ids, links) => WhereAsync(ids, links, async link =>
            (await Changes(a).GetEntryPageAsync(a.Ctx.WorkspaceId, a.Feature, link, false, "", null, 50, "changed", default)).Children.Count > 0),
        ["branches of several repositories"] = async (a, ids, _) => (await a.Get<IWorkspaceBranchOperations>().GetBranchesForRepositoriesAsync(a.Ctx.WorkspaceId, a.Feature, ids)).Keys,
        ["branches of one repository"] = (a, ids, _) => WhereAsync(ids, ids, async id => (await a.Get<IWorkspaceBranchOperations>().GetBranchesAsync(a.Ctx.WorkspaceId, a.Feature, id)).IsSuccessStatus),
        // No branch is asked for, so the refresh clears the rows and GitHub is not called.
        ["pull request refresh"] = async (a, ids, _) =>
            (await a.Get<WorkspacePullRequestService>().RefreshContextPullRequestsAsync(a.Ctx.WorkspaceId, a.Feature.Value, ids.ToDictionary(id => id, _ => (string?)null))).Keys,
        ["policy subjects"] = async (a, _, _) => (await a.Get<IWorkspaceRepositoryOperationPolicy>().GetSubjectsAsync(a.Ctx.WorkspaceId, a.Feature)).Keys,
        ["eligible for a push"] = async (a, _, _) => (await a.Get<IWorkspaceRepositoryOperationPolicy>().PartitionAsync(a.Ctx.WorkspaceId, a.Feature, RepositoryOperation.Push)).Eligible,
        ["MCP rows"] = async (a, _, _) => (await new McpContextReads(Factory(a)).LoadAsync(Mcp(a), null, default)).Select(r => r.RepositoryId),
        ["merge members"] = async (a, _, _) => (await Merge(a).LoadAsync(a.Ctx.WorkspaceId, a.Feature, default))!.Repositories.Select(r => r.RepositoryId),
        ["base branches of a merge"] = async (a, _, _) =>
            (await new MergeWrapSteps(Factory(a), null!, null!, null!, null!, null!, null!, null!, null!, null!, null!).BaseBranchesAsync(a.Ctx.WorkspaceId, a.Feature, default)).Keys,
        ["rows of the Actions page"] = async (a, _, _) =>
        {
            var workspace = await a.Get<WorkspaceRepository>().GetByIdAsync(a.Ctx.WorkspaceId);
            var snapshots = (await Grid(a).GetAllSnapshotsAsync(a.Ctx.WorkspaceId, a.Feature, false)).ToDictionary(s => s.RepositoryId);
            return WorkspaceActions.LinksOfContext(workspace!.Repositories, snapshots, isFeatureContext: true).Select(l => l.RepositoryId);
        },
    };

    private static MergeSteps Merge(Asked a) => new(Factory(a), null!, null!, null!, null!, a.Get<IWorkspaceCapabilitiesResolver>(), null!);

    private static async Task<IEnumerable<int>> WhereAsync(int[] ids, int[] keys, Func<int, Task<bool>> isFound)
    {
        var found = new List<int>();
        for (var i = 0; i < ids.Length; i++)
        {
            if (await isFound(keys[i]))
                found.Add(ids[i]);
        }

        return found;
    }

    public static TheoryData<string, WorkspaceFeatureRepositoryState?> ReadNames
    {
        get
        {
            var data = new TheoryData<string, WorkspaceFeatureRepositoryState?>();
            foreach (var name in Reads.Keys)
            {
                data.Add(name, null);
                data.Add(name, WorkspaceFeatureRepositoryState.Pending);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ReadNames))]
    public async Task A_read_of_a_Feature_answers_with_its_members_only(string read, WorkspaceFeatureRepositoryState? otherRow)
    {
        await using var s = await Scenario.CreateAsync(otherRow);

        Assert.Equal([s.Ctx.RepositoryId], await Reads[read](s.Asked, s.RepositoryIds, s.LinkIds));

        // Both are asked for and both are ready: nothing but the membership left the other one out.
        await SetRowAsync(s.Ctx, s.Asked.Feature, s.Asked.LinkId, WorkspaceFeatureRepositoryState.Ready);
        Assert.Equal(s.RepositoryIds.Order(), (await Reads[read](s.Asked, s.RepositoryIds, s.LinkIds)).Order());
    }

    /// <summary>The totals above the grid, and the marks in the header (section 8.2, B6).</summary>
    [Fact]
    public async Task The_header_and_the_count_of_the_grid_are_about_the_members()
    {
        await using var s = await Scenario.CreateAsync(null);
        await using (var db = await Factory(s.Asked).CreateDbContextAsync())
        {
            await db.WorkspaceRepositoryContextStates.Where(x => x.WorkspaceRepositoryId == s.Asked.LinkId).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.OutgoingCommits, 1).SetProperty(x => x.IncomingCommits, 1).SetProperty(x => x.SyncStatus, RepoSyncStatus.NeedsSync));
            await db.WorkspaceRepositoryContextStates.Where(x => x.WorkspaceRepositoryId == s.Ctx.WorkspaceRepositoryId).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.SyncStatus, RepoSyncStatus.InSync));
        }

        var filter = new WorkspaceRepositoryLinkListFilter(s.Ctx.WorkspaceId, null);
        var header = await Grid(s.Asked).GetHeaderStateAsync(s.Ctx.WorkspaceId, s.Asked.Feature, false);
        Assert.Equal((1, false, false, false), (header.TotalCount, header.IsOutOfSync, header.IsPushRecommended, header.HasIncomingCommits));
        Assert.Equal(1, await Grid(s.Asked).CountAsync(filter, s.Asked.Feature, false));
        Assert.DoesNotContain(AbsentName, (await Grid(s.Asked).GetGitVersionNameMapAsync(s.Ctx.WorkspaceId, s.Asked.Feature, false)).Keys);

        // The Workspace has every repository.
        Assert.Equal(2, await Grid(s.Asked).CountAsync(filter));
        Assert.Equal(2, (await Grid(s.Asked).GetHeaderStateAsync(s.Ctx.WorkspaceId)).TotalCount);
    }

    /// <summary>
    /// A dependency has two ends, and both must be members: a package, a version file that names the other repository, and an
    /// order a person set (section 8.2, B8).
    /// </summary>
    [Fact]
    public async Task No_dependency_of_a_Feature_leads_to_a_repository_it_does_not_have()
    {
        await using var s = await Scenario.CreateAsync(null);
        var (member, absent) = (s.RepositoryIds[0], s.RepositoryIds[1]);
        var projects = Projects(s.Asked);

        Assert.Empty((await projects.GetRepositoryDependencyGraphAsync(s.Ctx.WorkspaceId, (WorkspaceFeatureContextId?)s.Asked.Feature)).Edges);
        Assert.Empty(await projects.GetRepositoryDependencyCausesAsync(s.Ctx.WorkspaceId, s.Asked.Feature, member, absent));
        Assert.Empty(await projects.GetRepositoryDependencyCausesAsync(s.Ctx.WorkspaceId, s.Asked.Feature, absent, member));

        // The push does not wait for a package that this Feature does not make.
        Assert.Empty(Assert.Single(await projects.GetPushPlanPayloadAsync(s.Ctx.WorkspaceId, s.Asked.Feature.Value)).RequiredPackages);
        Assert.Empty((await projects.GetPushDependencyInfoForRepoAsync(s.Ctx.WorkspaceId, s.Asked.Feature.Value, member))!.DependencyRepoIds);
        await using var db = await Factory(s.Asked).CreateDbContextAsync();
        Assert.False((await VersionConsumerReader.LoadAsync(db, s.Ctx.WorkspaceId, s.Asked.Feature.Value, false, default))[member].HasVersionConsumer);
        Assert.Empty(await PackageWaitDiagnostics.LoadProducersAsync(
            db, s.Ctx.WorkspaceId, s.Asked.Feature.Value, s.RepositoryIds.ToHashSet(), new Dictionary<int, int?>(), default));

        // The stored counts of the member are computed from the same edges.
        await projects.RecomputeAndPersistRepositoryDependencyStatsAsync(s.Ctx.WorkspaceId, s.Asked.Feature.Value);
        var state = await db.WorkspaceRepositoryContextStates.AsNoTracking().SingleAsync(x => x.WorkspaceFeatureContextId == s.Asked.Feature.Value && x.WorkspaceRepositoryId == s.Ctx.WorkspaceRepositoryId);
        Assert.Equal((0, 0), (state.Dependencies ?? 0, state.UnmatchedDeps ?? 0));

        await SetRowAsync(s.Ctx, s.Asked.Feature, s.Asked.LinkId, WorkspaceFeatureRepositoryState.Ready);
        Assert.NotEmpty((await projects.GetRepositoryDependencyGraphAsync(s.Ctx.WorkspaceId, (WorkspaceFeatureContextId?)s.Asked.Feature)).Edges);
        Assert.Contains((await projects.GetRepositoryDependencyCausesAsync(s.Ctx.WorkspaceId, s.Asked.Feature, member, absent)), c => c.Kind == RepositoryDependencyCauseKind.Custom);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(WorkspaceFeatureRepositoryState.Pending)]
    public async Task Changes_of_a_repository_the_Feature_does_not_have_are_not_changes_of_the_Feature(WorkspaceFeatureRepositoryState? otherRow)
    {
        await using var s = await Scenario.CreateAsync(otherRow);
        await using (var db = await Factory(s.Asked).CreateDbContextAsync())
        {
            await db.WorkspaceGitContextRepositoryStatuses.Where(x => x.WorkspaceRepositoryId == s.Ctx.WorkspaceRepositoryId).ExecuteUpdateAsync(u => u.SetProperty(x => x.ChangedCount, 0));
            await db.WorkspaceGitContextChangeEntries.Where(x => x.WorkspaceRepositoryId == s.Ctx.WorkspaceRepositoryId).ExecuteDeleteAsync();
        }

        Assert.False(await Changes(s.Asked).HasAnyChangesAsync(s.Ctx.WorkspaceId, s.Asked.Feature, default));
        Assert.Equal(0, (await Changes(s.Asked).SearchEntriesAsync(s.Ctx.WorkspaceId, s.Asked.Feature, null, null, 50, default)).TotalMatchCount);
    }

    // ---------------------------------------------------------------- the policy

    [Fact]
    public async Task The_policy_refuses_an_operation_on_a_repository_the_Feature_does_not_have()
    {
        await using var s = await Scenario.CreateAsync(null);
        var policy = s.Asked.Get<IWorkspaceRepositoryOperationPolicy>();

        var refused = await policy.EvaluateAsync(s.Ctx.WorkspaceId, s.Asked.Feature, RepositoryOperation.Commit, s.Asked.RepositoryId);
        var allowed = await policy.EvaluateAsync(s.Ctx.WorkspaceId, s.Asked.Feature, RepositoryOperation.Commit, s.Ctx.RepositoryId);

        Assert.Equal((RepositoryOperationOutcome.Refused, RepositoryOperationReason.NotInFeature, AbsentMessage), (refused.Outcome, refused.Reason, refused.Message));
        Assert.True(allowed.IsAllowed);
        Assert.True((await policy.EvaluateAsync(s.Ctx.WorkspaceId, await s.Ctx.GetSpecialContextIdAsync(), RepositoryOperation.Commit, s.Asked.RepositoryId)).IsAllowed);
    }

    /// <summary>
    /// A bulk operation does not name the repositories the Feature does not have. It names one the caller asked for, and one
    /// that has a row and no usable worktree.
    /// </summary>
    [Theory]
    [InlineData(null, false, 0)]
    [InlineData(null, true, 1)]
    [InlineData(WorkspaceFeatureRepositoryState.Pending, false, 1)]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair, false, 1)]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair, true, 1)]
    public async Task The_policy_leaves_a_repository_out_of_a_bulk_operation(WorkspaceFeatureRepositoryState? otherRow, bool isAskedFor, int skips)
    {
        await using var s = await Scenario.CreateAsync(otherRow);

        var parts = await s.Asked.Get<IWorkspaceRepositoryOperationPolicy>().PartitionAsync(
            s.Ctx.WorkspaceId, s.Asked.Feature, RepositoryOperation.Pull, isAskedFor ? s.RepositoryIds : null);

        Assert.Equal([s.Ctx.RepositoryId], parts.Eligible);
        Assert.Equal(skips, parts.Skipped.Count);
        Assert.All(parts.Skipped, skip =>
        {
            Assert.Equal((s.Asked.RepositoryId, AbsentName, RepositoryOperationReason.NotInFeature), (skip.RepositoryId, skip.RepositoryName, skip.Reason));
            Assert.Contains($"'{AbsentName}'", skip.Message);
        });
        if (skips == 1)
            Assert.Equal("Skipped 1 repo without a worktree in the Feature.", RepositorySkipSummary.Describe(parts.Skipped));
    }

    // ---------------------------------------------------------------- single paths

    /// <summary>
    /// B1: the stored state of the main checkout says that the other repository has a commit to undo. It must neither be sent
    /// nor be read into the answer.
    /// </summary>
    [Fact]
    public async Task Undo_push_of_a_Feature_leaves_out_a_repository_it_does_not_have()
    {
        await using var s = await Scenario.CreateAsync(null);
        await using (var db = await Factory(s.Asked).CreateDbContextAsync())
            await db.WorkspaceRepositoryContextStates.Where(x => x.WorkspaceFeatureContextId == s.Asked.Feature.Value).ExecuteUpdateAsync(u => u.SetProperty(x => x.OutgoingCommits, 1));
        s.Ctx.WorkerBridge.Calls.Clear();

        var result = await s.Asked.Get<IWorkspaceSyncOperations>().UndoPushAsync(s.Ctx.WorkspaceId, s.Asked.Feature, true, null, default);

        Assert.Equal(["graymoon-api"], CommandRepositories(s.Ctx, "UndoPush"));
        Assert.DoesNotContain(s.Asked.RepositoryId, result.RepoErrors?.Keys ?? []);
    }

    /// <summary>The Repair button of the page opens Feature Status: it lists what the grid leaves out.</summary>
    [Theory]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair)]
    [InlineData(WorkspaceFeatureRepositoryState.Removing)]
    public async Task Feature_Status_lists_a_repository_that_the_grid_leaves_out(WorkspaceFeatureRepositoryState otherRow)
    {
        await using var s = await Scenario.CreateAsync(otherRow);

        var status = await s.Asked.Get<IWorkspaceFeatureOperations>().GetFeatureStatusAsync(s.Asked.Feature);

        Assert.Equal(otherRow.ToString(), Assert.Single(status!.Repositories, r => r.RepositoryName == AbsentName).State);
    }

    /// <summary>
    /// The answer of a bulk undo names what it left out, by the rule of every bulk operation: a repository with a row and no
    /// usable worktree, and not one the Feature never had.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(WorkspaceFeatureRepositoryState.Pending)]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair)]
    [InlineData(WorkspaceFeatureRepositoryState.Removing)]
    public async Task Undo_push_of_a_Feature_returns_the_repository_it_left_out_with_the_reason(WorkspaceFeatureRepositoryState? otherRow)
    {
        await using var s = await Scenario.CreateAsync(otherRow);

        var result = await s.Asked.Get<IWorkspaceSyncOperations>().UndoPushAsync(s.Ctx.WorkspaceId, s.Asked.Feature, true, null, default);

        if (otherRow is null)
        {
            Assert.Empty(result.Skipped);
            return;
        }

        var skip = Assert.Single(result.Skipped);
        Assert.Equal((s.Asked.RepositoryId, AbsentName, RepositoryOperationReason.NotInFeature), (skip.RepositoryId, skip.RepositoryName, skip.Reason));
        Assert.Contains($"'{AbsentName}'", skip.Message);
    }

    [Fact]
    public async Task Pull_requests_are_not_created_or_merged_in_a_repository_the_Feature_does_not_have()
    {
        await using var s = await Scenario.CreateAsync(null);
        var github = new RecordingPullRequests();
        var operations = PullRequests(s.Asked, github);

        var created = await operations.CreateAsync(s.Ctx.WorkspaceId, [Request(s.Ctx.RepositoryId), Request(s.Asked.RepositoryId)], null, default, s.Asked.Feature);
        var merged = await operations.MergeAsync(s.Ctx.WorkspaceId, s.Asked.RepositoryId, 1, MergeMethod.Squash, null, default, s.Asked.Feature);
        var many = await operations.MergeManyAsync(s.Ctx.WorkspaceId, [new MergePullRequestRequest { RepositoryId = s.Asked.RepositoryId, PrNumber = 1 }], null, default, s.Asked.Feature);

        Assert.Equal([s.Ctx.RepositoryId], github.Created);
        Assert.Equal((false, AbsentMessage), (created.Single(r => r.RepositoryId == s.Asked.RepositoryId).Success, created.Single(r => r.RepositoryId == s.Asked.RepositoryId).ErrorMessage));
        Assert.True(created.Single(r => r.RepositoryId == s.Ctx.RepositoryId).Success);
        Assert.Equal((false, AbsentMessage), (merged.Success, merged.Message));
        Assert.Equal((false, AbsentMessage), (Assert.Single(many).Success, many[0].ErrorMessage));
    }

    internal static WorkspacePullRequestOperations PullRequests(Asked a, IPullRequestService github) => new(
        github, a.Get<WorkspacePullRequestService>(), a.Get<IWorkspaceRepositoryOperationPolicy>(),
        NullLogger<WorkspacePullRequestOperations>.Instance);

    internal static CreatePullRequestRequest Request(int repositoryId) =>
        new() { RepositoryId = repositoryId, Owner = "acme", RepositoryName = $"#{repositoryId}", HeadBranch = "partial", BaseBranch = "main", Title = "title" };

    /// <summary>GitHub's create: each request succeeds.</summary>
    internal sealed class RecordingPullRequests : IPullRequestService
    {
        public List<int> Created { get; } = [];

        public Task<CreatePullRequestResult> CreatePullRequestAsync(CreatePullRequestRequest request, CancellationToken cancellationToken)
        {
            Created.Add(request.RepositoryId);
            return Task.FromResult(new CreatePullRequestResult { RepositoryId = request.RepositoryId, RepositoryName = request.RepositoryName, Success = true, PullRequestNumber = 10 });
        }

        public async Task<IReadOnlyList<CreatePullRequestResult>> CreatePullRequestsAsync(
            IReadOnlyList<CreatePullRequestRequest> requests, IProgress<CreatePullRequestProgress>? progress, CancellationToken cancellationToken)
        {
            var results = new List<CreatePullRequestResult>();
            foreach (var request in requests)
                results.Add(await CreatePullRequestAsync(request, cancellationToken));
            return results;
        }

        public Task<IReadOnlyList<string>> GetCollaboratorLoginsAsync(int repositoryId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetTeamSlugsAsync(int repositoryId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PullRequestReviewerCandidates> GetReviewerCandidatesAsync(IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>The Feature 'partial' with the member (level 2) and the other repository (level 1), each with everything a read looks for.</summary>
    internal sealed class Scenario : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope;

        private Scenario(SyncStateTestContext ctx, AsyncServiceScope scope, Asked asked)
        {
            (Ctx, _scope, Asked) = (ctx, scope, asked);
            (RepositoryIds, LinkIds) = ([ctx.RepositoryId, asked.RepositoryId], [ctx.WorkspaceRepositoryId, asked.LinkId]);
        }

        public SyncStateTestContext Ctx { get; }
        public Asked Asked { get; }
        public int[] RepositoryIds { get; }
        public int[] LinkIds { get; }

        public static async Task<Scenario> CreateAsync(WorkspaceFeatureRepositoryState? otherRow, SyncStateTestContext? with = null)
        {
            var ctx = with ?? await FeatureMembershipCallSiteTests.CreateAsync();
            var scope = ctx.CreateScope();
            var (feature, repositoryId, linkId) = await SeedPartialFeatureAsync(ctx, scope);
            var s = new Scenario(ctx, scope, new Asked(ctx, scope.ServiceProvider, feature, repositoryId, linkId, AbsentName));
            await SeedWorkAsync(s.Asked, s.RepositoryIds, s.LinkIds);
            await using (var db = await Factory(s.Asked).CreateDbContextAsync())
            {
                await db.WorkspaceRepositoryContextStates.Where(x => x.WorkspaceFeatureContextId == feature.Value)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.DependencyLevel, x => x.WorkspaceRepositoryId == linkId ? OtherLevel : MemberLevel));
                foreach (var link in s.LinkIds)
                {
                    db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus { WorkspaceFeatureContextId = feature.Value, WorkspaceRepositoryId = link, ChangedCount = 1, PathCount = 1 });
                    db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
                    {
                        WorkspaceFeatureContextId = feature.Value, WorkspaceRepositoryId = link, Path = "changed.txt", WorktreeChange = GitChangeKind.Modified, IsTracked = true,
                    });
                }

                db.WorkspaceRepositoryCustomDependencies.Add(new WorkspaceRepositoryCustomDependency { DependentWorkspaceRepositoryId = s.LinkIds[0], ReferencedWorkspaceRepositoryId = linkId });
                await db.SaveChangesAsync();
            }

            if (otherRow is { } state)
                await SetRowAsync(ctx, feature, linkId, state);
            return s;
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await Ctx.DisposeAsync();
        }
    }
}
