using System.Net;
using System.Text;
using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Merging;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// A repository a Feature holds detached (a read only snapshot, or one on a tag) has no Feature branch. The commit it
/// was created at can be far from the default branch; that history is not work of the Feature, so it is no removal
/// risk, in the removal that ends a merge run and in the Remove dialog. Work added there still is.
/// </summary>
public sealed class RemoveFeatureDetachedRepositoryRiskTests
{
    private const string FeatureName = "feat-detached";
    private const string BaseSha = "abc123";

    public static TheoryData<bool, string?> DetachedRepositories => new()
    {
        { true, "0.32.0-aot.3" }, // read only and on a tag, as observed live
        { true, null },
        { false, "0.32.0-aot.3" },
    };

    [Theory]
    [MemberData(nameof(DetachedRepositories))]
    public async Task Untouched_detached_repository_ahead_of_default_is_no_risk(bool readOnly, string? tag)
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly, tag);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect());

        var plan = await AnalyzeAsync(ctx, contextId);
        var repo = Assert.Single(plan.Repositories);

        Assert.Equal(3, repo.AheadOfDefault);
        Assert.Empty(FeatureRemoval.Risks(repo, plan.PullRequestStatusUnknown));

        // The Remove dialog reads the same plan and agrees.
        Assert.Equal(RemoveFeatureClassification.Completed, plan.Classification);
        Assert.True(plan.IsAutomaticallySafe);
        Assert.False(RemoveFeatureModal.HasUnmergedBranchAheadOfDefault(repo));
        Assert.False(RemoveFeatureModal.HasUnmergedBranchAheadOfDefault(repo, pullRequestStatusUnknown: true));
        Assert.True(RemoveFeatureModal.IsRepositoryNothingPending(repo));
        Assert.False(RemoveFeatureModal.HasCommitsWithoutPullRequest(plan));
    }

    [Theory]
    [MemberData(nameof(DetachedRepositories))]
    public async Task Merge_run_removes_a_Feature_with_an_untouched_detached_repository(bool readOnly, string? tag)
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly, tag);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect());

        var (removal, queued) = await RunMergeRemovalAsync(ctx, contextId);

        Assert.True(removal.Removed, removal.Message);
        Assert.Equal([contextId], queued);
    }

    [Theory]
    [MemberData(nameof(DetachedRepositories))]
    public async Task Commits_made_on_the_detached_HEAD_still_keep_the_Feature(bool readOnly, string? tag)
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly, tag);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect(headSha: "def456", aheadOfDefault: 4));

        var plan = await AnalyzeAsync(ctx, contextId);
        var (removal, queued) = await RunMergeRemovalAsync(ctx, contextId);

        Assert.False(plan.IsAutomaticallySafe);
        Assert.False(removal.Removed);
        Assert.Empty(queued);
        Assert.Equal("Kept: 4 commits not on the default branch.", Assert.Single(removal.Targets).Message);
    }

    [Theory]
    [MemberData(nameof(DetachedRepositories))]
    public async Task A_HEAD_the_Worker_did_not_report_is_not_taken_from_the_database(bool readOnly, string? tag)
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly, tag);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect(headSha: null));

        var plan = await AnalyzeAsync(ctx, contextId);

        Assert.Equal(["3 commits not on the default branch"], FeatureRemoval.Risks(Assert.Single(plan.Repositories), plan.PullRequestStatusUnknown));
        Assert.False(plan.IsAutomaticallySafe);
    }

    [Theory]
    [MemberData(nameof(DetachedRepositories))]
    public async Task An_unknown_count_on_a_changed_detached_repository_keeps_the_Feature(bool readOnly, string? tag)
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly, tag);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect(headSha: "def456", aheadOfDefault: null));

        var (removal, queued) = await RunMergeRemovalAsync(ctx, contextId);

        Assert.False(removal.Removed);
        Assert.Empty(queued);
        Assert.Equal("Kept: commits not on the default branch could not be counted.", Assert.Single(removal.Targets).Message);
    }

    /// <summary>Nothing to count in an unchanged checkout; a Feature branch whose commits nobody could count is kept (2026-12-23).</summary>
    [Theory]
    [InlineData(true, "0.32.0-aot.3", null, null)]
    [InlineData(false, null, FeatureName, "commits not on the default branch could not be counted")]
    public async Task An_unknown_count_is_a_risk_only_where_a_commit_could_have_been_added(bool readOnly, string? tag, string? branch, string? risk)
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly, tag);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect(branch: branch, aheadOfDefault: null));

        var plan = await AnalyzeAsync(ctx, contextId);
        Assert.Equal(risk is null ? [] : [risk], FeatureRemoval.Risks(Assert.Single(plan.Repositories), plan.PullRequestStatusUnknown));
    }

    /// <summary>
    /// Known limit, in the safe direction: checking out another tag in the Feature updates the pin but not the commit
    /// the repository was created at, so the other tag's history counts and a person removes the Feature.
    /// </summary>
    [Fact]
    public async Task Known_safe_limit_a_repository_moved_to_another_tag_in_the_Feature_still_keeps_it()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly: false, tag: "0.33.0");
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect(headSha: "def456"));

        var (removal, queued) = await RunMergeRemovalAsync(ctx, contextId);

        Assert.False(removal.Removed);
        Assert.Empty(queued);
        Assert.Equal("Kept: 3 commits not on the default branch.", Assert.Single(removal.Targets).Message);
    }

    [Theory]
    [InlineData("", "abc1230000000000000000000000000000000000", false)]
    [InlineData("abc1230", "abc1230000000000000000000000000000000000", false)]
    [InlineData("abc1230000000000000000000000000000000000", "abc1230", false)]
    [InlineData("ABC1230000000000000000000000000000000000", "abc1230000000000000000000000000000000000", true)]
    public async Task Only_the_same_full_commit_counts_as_unchanged(string baseSha, string headSha, bool unchanged)
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly: true, tag: "0.32.0-aot.3", baseSha);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect(headSha: headSha));

        var plan = await AnalyzeAsync(ctx, contextId);
        var repo = Assert.Single(plan.Repositories);

        Assert.Equal(unchanged, repo.IsUnchangedDetachedCheckout);
        Assert.Equal(unchanged ? [] : ["3 commits not on the default branch"], FeatureRemoval.Risks(repo, plan.PullRequestStatusUnknown));
    }

    [Fact]
    public async Task The_removal_a_merge_run_queues_for_an_unchanged_tag_pinned_repository_forces_nothing_and_deletes_no_branch()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly: false, tag: "0.32.0-aot.3");
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true, headSha = BaseSha });
        var queue = new RecordingQueue();
        await RunMergeRemovalAsync(ctx, contextId, queue);

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
            .RemoveFeatureAsync(contextId, Assert.Single(queue.Options));

        Assert.True(result.Success, result.Error);
        var sent = WorkerCommandCounts.Of(ctx.WorkerBridge);
        var request = JsonSerializer.SerializeToElement(Assert.Single(sent.ArgsOf(WorkerHubMethods.RemoveGitWorktree)));
        Assert.False(request.GetProperty("force").GetBoolean());
        Assert.False(request.GetProperty("unlock").GetBoolean());
        Assert.Equal(JsonValueKind.Null, request.GetProperty("expectedHeadSha").ValueKind);
        sent.AssertNone("DeleteBranch");
        var target = result.Outcome!.ForWorkspaceRepository(ctx.WorkspaceRepositoryId)!;
        foreach (var name in new[] { RemoveFeatureSteps.LocalBranch, RemoveFeatureSteps.RemoteBranch })
        {
            var step = target.Step(name)!;
            Assert.Equal(OperationOutcomeStatus.Skipped, step.Status);
            Assert.Equal(OperationReasonCodes.NotApplicable, step.ReasonCode);
        }
    }

    [Fact]
    public async Task Merge_run_removes_a_Feature_with_a_merged_repository_and_an_unchanged_read_only_one_on_a_tag()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync(
            userToken: "test-token",
            configureServices: services => services.AddSingleton(new HttpClient(new MergedPullRequestGitHub())));
        var contextId = await SeedAsync(ctx, readOnly: true, tag: "0.32.0-aot.3");
        var mergedPath = await AddMergedRepositoryAsync(ctx, contextId);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args =>
            new WorkerCommandResponse(
                true,
                JsonSerializer.SerializeToElement(args).GetProperty("worktreePath").GetString() == mergedPath
                    ? Inspect(headSha: "def456", aheadOfDefault: 2, branch: FeatureName, featureBranchSha: "def456")
                    : Inspect(),
                null));

        var plan = await AnalyzeAsync(ctx, contextId);
        var (removal, queued) = await RunMergeRemovalAsync(ctx, contextId);

        Assert.Equal(2, plan.Repositories.Count);
        Assert.Single(plan.Repositories, r => r.PullRequestMerged == true && r.AheadOfDefault == 2);
        Assert.Single(plan.Repositories, r => r.IsUnchangedDetachedCheckout && r.AheadOfDefault == 3);
        Assert.Empty(FeatureRemoval.Risks(plan));
        Assert.True(removal.Removed, removal.Message);
        Assert.Equal([contextId], queued);
    }

    /// <summary>
    /// A leftover Feature (gm_merge with nothing left to merge) by the real review: a squash-merged repository beside a read
    /// only one on a tag is removed; commits pushed after the merge would exist nowhere else once the remote branch is
    /// deleted, so they keep it.
    /// </summary>
    [Theory]
    [InlineData("def456", true)]
    [InlineData("fff999", false)]
    public async Task A_leftover_Feature_is_removed_only_while_its_branch_is_the_commit_that_was_merged(string tip, bool removed)
    {
        await using var real = await MergedFeatureAsync(tip);
        var (ctx, contextId) = (real.Context, real.ContextId);
        await using var scope = ctx.CreateScope();
        var queue = new RecordingQueue();
        var steps = new MergeWrapSteps(null!, null!, null!, null!, null!, null!,
            scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>(), queue, null!, new RunningHost(), new FakeMainCheckoutsPull());

        var review = await steps.ReviewLeftoverFeatureAsync(contextId, CancellationToken.None);
        var removal = await steps.RemoveLeftoverFeatureAsync(contextId, new GrayMoon.Application.Merging.LeftoverFeatureRemoval(true), CancellationToken.None);

        Assert.Equal(removed, review.CanRemove);
        Assert.Equal(removed ? "" : "graymoon-web: feat-detached is not at the commit its pull request merged", review.RiskText);
        Assert.Equal(removed, removal.Removed);
        Assert.Equal(removed ? 1 : 0, queue.Queued.Count);

        // The end of a merge run judges the same Feature the same way.
        var (atTheEnd, queued) = await RunMergeRemovalAsync(ctx, contextId);
        Assert.Equal(removed, atTheEnd.Removed);
        Assert.Equal(removed ? 1 : 0, queued.Count);
    }

    /// <summary>A Feature with a squash-merged repository whose branch is at <paramref name="tip"/> ("def456" was merged) and a read only one on a tag.</summary>
    internal static async Task<RealFeature> MergedFeatureAsync(string tip, HttpMessageHandler? gitHub = null)
    {
        var ctx = await SyncStateTestContext.CreateAsync(
            userToken: "test-token",
            configureServices: services => services.AddSingleton(new HttpClient(gitHub ?? new MergedPullRequestGitHub())));
        var contextId = await SeedAsync(ctx, readOnly: true, tag: "0.32.0-aot.3");
        var mergedPath = await AddMergedRepositoryAsync(ctx, contextId);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args =>
            new WorkerCommandResponse(
                true,
                JsonSerializer.SerializeToElement(args).GetProperty("worktreePath").GetString() == mergedPath
                    ? Inspect(headSha: tip, aheadOfDefault: 2, branch: FeatureName, aheadOfUpstream: 0, featureBranchSha: tip)
                    : Inspect(),
                null));
        return new RealFeature(ctx, contextId);
    }

    internal sealed record RealFeature(SyncStateTestContext Context, WorkspaceFeatureContextId ContextId) : IAsyncDisposable
    {
        public Task<RemoveFeaturePlan> AnalyzeAsync() => RemoveFeatureDetachedRepositoryRiskTests.AnalyzeAsync(Context, ContextId);

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    public static TheoryData<bool, string?, string, string> OtherRisks
    {
        get
        {
            var data = new TheoryData<bool, string?, string, string>();
            foreach (var (readOnly, tag) in new (bool, string?)[] { (true, "0.32.0-aot.3"), (true, null), (false, "0.32.0-aot.3") })
            {
                data.Add(readOnly, tag, "changed", "uncommitted changes [the review could not name the files]");
                data.Add(readOnly, tag, "conflict", "conflicts or an unfinished merge, rebase, revert or bisect");
                data.Add(readOnly, tag, "locked", "worktree locked");
                data.Add(readOnly, tag, "unpushed", "2 unpushed commits");
                data.Add(readOnly, tag, "unknown", "status unknown");
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OtherRisks))]
    public async Task Every_other_risk_of_a_detached_repository_still_keeps_the_Feature(bool readOnly, string? tag, string state, string expected)
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly, tag);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, state switch
        {
            "changed" => Inspect(unstagedCount: 1),
            "conflict" => Inspect(operationInProgress: true),
            "locked" => Inspect(isLocked: true),
            // Someone checked out a branch of their own there.
            "unpushed" => Inspect(branch: "mine", aheadOfUpstream: 2),
            _ => new { exists = true, error = "git status failed" },
        });

        var plan = await AnalyzeAsync(ctx, contextId);
        var (removal, queued) = await RunMergeRemovalAsync(ctx, contextId);

        Assert.Contains(expected, FeatureRemoval.Risks(Assert.Single(plan.Repositories), plan.PullRequestStatusUnknown));
        Assert.False(removal.Removed);
        Assert.Empty(queued);
    }

    [Fact]
    public async Task An_untouched_writable_repository_on_its_Feature_branch_is_no_risk_and_the_Feature_is_queued()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly: false, tag: null);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect(branch: FeatureName, aheadOfDefault: 0, featureBranchSha: BaseSha));

        var plan = await AnalyzeAsync(ctx, contextId);
        var (removal, queued) = await RunMergeRemovalAsync(ctx, contextId);

        Assert.Equal(0, Assert.Single(plan.Repositories).FeatureBranchAheadOfDefault);
        Assert.Empty(FeatureRemoval.Risks(plan));
        Assert.True(removal.Removed, removal.Message);
        Assert.Equal([contextId], queued);
    }

    [Fact]
    public async Task A_writable_repository_with_commits_not_on_default_still_keeps_the_Feature()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        var contextId = await SeedAsync(ctx, readOnly: false, tag: null);
        // Its HEAD is the commit it was created at: for a writable repository that changes nothing.
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, Inspect(branch: FeatureName));

        var plan = await AnalyzeAsync(ctx, contextId);
        var (removal, queued) = await RunMergeRemovalAsync(ctx, contextId);

        Assert.True(RemoveFeatureModal.HasUnmergedBranchAheadOfDefault(Assert.Single(plan.Repositories)));
        Assert.True(RemoveFeatureModal.HasCommitsWithoutPullRequest(plan));
        Assert.False(plan.IsAutomaticallySafe);
        Assert.Empty(queued);
        Assert.Equal("Kept: 3 commits not on the default branch.", Assert.Single(removal.Targets).Message);
    }

    /// <summary>A worktree at <see cref="BaseSha"/>, three commits beyond the default branch; detached without a branch.</summary>
    private static object Inspect(
        string? headSha = BaseSha,
        int? aheadOfDefault = 3,
        string? branch = null,
        int? aheadOfUpstream = null,
        int unstagedCount = 0,
        bool isLocked = false,
        bool operationInProgress = false,
        string? featureBranchSha = null) => new
    {
        exists = true,
        headSha,
        branch,
        isLocked,
        isDirty = unstagedCount > 0,
        stagedCount = 0,
        unstagedCount,
        untrackedCount = 0,
        conflictCount = 0,
        hasOperationInProgress = operationInProgress,
        hasUpstream = branch is null ? (bool?)null : aheadOfUpstream is not null,
        aheadOfUpstream,
        aheadOfDefault,
        featureBranchExists = branch == FeatureName ? true : (bool?)null,
        featureBranchSha,
        featureBranchAheadOfDefault = branch == FeatureName ? aheadOfDefault : null,
        featureBranchHasUpstream = branch == FeatureName ? false : (bool?)null,
    };

    private static async Task<RemoveFeaturePlan> AnalyzeAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId)
    {
        await using var scope = ctx.CreateScope();
        var plan = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(contextId);
        Assert.True(plan.Success, plan.Error);
        return plan;
    }

    private static async Task<(WrapRemoval Removal, IReadOnlyList<WorkspaceFeatureContextId> Queued)> RunMergeRemovalAsync(
        SyncStateTestContext ctx, WorkspaceFeatureContextId contextId, RecordingQueue? queue = null)
    {
        await using var scope = ctx.CreateScope();
        queue ??= new RecordingQueue();
        // The removal step reads only the Feature operations, the queue and the host lifetime.
        var steps = new MergeWrapSteps(null!, null!, null!, null!, null!, null!,
            scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>(), queue, null!, new RunningHost(), new FakeMainCheckoutsPull());
        return (await steps.RemoveFeatureAsync(ctx.WorkspaceId, contextId, CancellationToken.None), queue.Queued);
    }

    private static async Task<WorkspaceFeatureContextId> SeedAsync(SyncStateTestContext ctx, bool readOnly, string? tag, string baseSha = BaseSha)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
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
            WorkspaceId = ctx.WorkspaceId,
            Kind = WorkspaceFeatureContextKind.Feature,
            WorkspaceFeatureId = feature.WorkspaceFeatureId,
            CreatedAt = DateTime.UtcNow,
            IsInSync = true,
        };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();

        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            WorktreePath = $@"C:\gm-test-root\.graymoon\test-ws\features\{FeatureName}\graymoon-api",
            State = WorkspaceFeatureRepositoryState.Ready,
            BaseCommitSha = baseSha,
            PinnedTag = tag,
            IsReferenceSnapshot = readOnly,
            CreatedAt = DateTime.UtcNow,
        });
        // The recorded commit is the one the worktree was created at, whatever the folder holds now.
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            BranchName = readOnly || tag != null ? null : FeatureName,
            CheckedOutTag = tag,
            HeadCommit = baseSha,
        });
        await db.SaveChangesAsync();
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    /// <summary>A second repository of the Feature, on its Feature branch; <see cref="MergedPullRequestGitHub"/> has its merged pull request. Returns its worktree path.</summary>
    private static async Task<string> AddMergedRepositoryAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var link = new WorkspaceRepositoryLink
        {
            WorkspaceId = ctx.WorkspaceId,
            Repository = new Repository
            {
                ConnectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync(),
                RepositoryName = "graymoon-web",
                OrgName = "acme",
                Visibility = "Public",
                CloneUrl = "https://github.com/acme/graymoon-web.git",
            },
            BranchName = "main",
            DefaultBranchName = "main",
            SyncStatus = RepoSyncStatus.InSync,
        };
        db.WorkspaceRepositories.Add(link);
        await db.SaveChangesAsync();

        var path = $@"C:\gm-test-root\.graymoon\test-ws\features\{FeatureName}\graymoon-web";
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = contextId.Value,
            WorkspaceRepositoryId = link.WorkspaceRepositoryId,
            WorktreePath = path,
            State = WorkspaceFeatureRepositoryState.Ready,
            BaseCommitSha = BaseSha,
            CreatedAt = DateTime.UtcNow,
        });
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = contextId.Value,
            WorkspaceRepositoryId = link.WorkspaceRepositoryId,
            BranchName = FeatureName,
            HeadCommit = "def456",
        });
        await db.SaveChangesAsync();
        return path;
    }

    /// <summary>GitHub with one merged pull request, for the repository <see cref="AddMergedRepositoryAsync"/> adds.</summary>
    private sealed class MergedPullRequestGitHub : HttpMessageHandler
    {
        private const string Pulls =
            $$$"""[{"number":55,"state":"closed","merged_at":"2026-12-20T10:00:00Z","html_url":"https://github.com/acme/graymoon-web/pull/55","head":{"ref":"{{{FeatureName}}}","sha":"def456"},"base":{"ref":"main"}}]""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var found = request.RequestUri!.AbsolutePath == "/repos/acme/graymoon-web/pulls";
            return Task.FromResult(new HttpResponseMessage(found ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                Content = new StringContent(found ? Pulls : "{}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class RecordingQueue : IFeatureRemovalQueue
    {
        public List<WorkspaceFeatureContextId> Queued { get; } = [];

        public List<RemoveFeatureOptions> Options { get; } = [];

        public event Action<FeatureRemovalCompleted>? Completed;

        public Task<bool> TryEnqueueAsync(WorkspaceFeatureContextId featureContextId, RemoveFeatureOptions options, CancellationToken cancellationToken = default)
        {
            Queued.Add(featureContextId);
            Options.Add(options);
            Completed?.Invoke(new FeatureRemovalCompleted(1, featureContextId, FeatureName, new OperationResult(true)));
            return Task.FromResult(true);
        }

        public event Action? Waiting
        {
            add { }
            remove { }
        }

        public IReadOnlyList<FeatureRemovalWaiting> ListWaiting() => [];

        public bool IsPending(WorkspaceFeatureContextId featureContextId) => false;
    }

    private sealed class RunningHost : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
