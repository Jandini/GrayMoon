using GrayMoon.App.Models;
using GrayMoon.App.Services.Merging;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Operations;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// "Wrap the Workspace up" (docs/todo/ideas/wrap-workspace-and-feature.md): the merge run with the wrap opens the
/// missing pull requests first, in a Feature pulls the main checkouts on the merged base after each wave (so the next
/// level gets the merged versions), updates and pushes the main checkouts when the base is not the default branch, and
/// removes the Feature last, only when nothing can be lost. The plan refuses before anything runs.
/// </summary>
public sealed class MergeWrapEngineTests
{
    private const int WorkspaceId = 3;
    private static readonly WorkspaceFeatureContextId FeatureContext = new(21);
    private static readonly WorkspaceFeatureContextId MainContext = new(1);
    private const string Branch = "feature-one";
    private const string Parent = "release/2.0";

    private static string Sha(char c) => new(c, 40);

    /// <summary>
    /// A Feature made from <see cref="Parent"/>: example-core (level 1) has an open pull request, example-api (level 2)
    /// has pushed commits and none yet. The main checkouts are on <see cref="Parent"/>, clean and pushed.
    /// </summary>
    private sealed class Fakes : IMergeSteps, IMergeWrapSteps
    {
        public bool IsFeature { get; init; } = true;
        public string BaseBranch { get; init; } = Parent;
        public bool UsesDependencyLevels { get; init; } = true;

        public Dictionary<int, MergeRepositoryFacts> Repos { get; } = [];
        public Dictionary<int, MergeRepositoryFacts> Main { get; } = [];
        public List<string> Log { get; } = [];
        public string? PinnedProvider { get; set; } = "claude";
        public WrapOpenResult? OpenAnswer { get; set; }
        public PullBehindResult PullAnswer { get; set; } = PullBehindResult.Nothing;
        public WrapRemoval RemovalAnswer { get; set; } = new(true, "The Feature was removed.", []);

        public Fakes()
        {
            Repos[1] = new(1, "example-core", 1, false, Sha('a'), true, 0, 11, "open", false, Branch, "main", 1);
            Repos[2] = new(2, "example-api", 2, false, Sha('b'), true, 0, null, null, false, Branch, "main", 2);
        }

        public void SeedMain()
        {
            foreach (var r in Repos.Values)
                Main[r.RepositoryId] = r with { BranchName = BaseBranch, PullRequestNumber = null, PullRequestState = null, AheadOfDefault = 0 };
        }

        // IMergeSteps
        public Task<MergeContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<MergeContextFacts?>(contextId == MainContext && IsFeature
                ? new(false, Main.Values.ToList(), UsesDependencyLevels)
                : new(IsFeature, Repos.Values.ToList(), UsesDependencyLevels));

        public Task<MergePullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken) =>
            Task.FromResult<MergePullRequestLive?>(new(Repos[repositoryId].HeadCommit, true, "clean"));

        public Task<MergeChecks?> ReadChecksAsync(int workspaceId, int repositoryId, int number, string headSha, string? branch, CancellationToken cancellationToken) =>
            Task.FromResult<MergeChecks?>(new(MergeChecksState.Passed, "1 passed", 1));

        public Task<IReadOnlyDictionary<int, MergeMethodOptions>> ReadMergeMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken) =>
            Task.FromResult(TestMergeMethods.Answer(requests));

        public Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken)
        {
            Log.Add($"merge {repositoryId}");
            Repos[repositoryId] = Repos[repositoryId] with { PullRequestMerged = true };
            return Task.FromResult(new MergeResult(true, null));
        }

        public Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken)
        {
            Log.Add("refresh");
            return Task.FromResult<string?>(null);
        }

        public Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, int maxLevel, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add(contextId == MainContext && IsFeature ? "update-and-push main" : $"update-and-push {maxLevel}");
            return Task.FromResult(new UpdateAndPushExecutionResult("run", workspaceId, contextId, UpdateAndPushStatus.NothingToPush, "Nothing to push."));
        }

        public Task<MergeReturnResult> ReturnToDefaultAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add($"return {string.Join(",", repositoryIds.Order())}");
            foreach (var id in repositoryIds)
                Repos[id] = Repos[id] with { BranchName = "main", AheadOfDefault = 0 };
            return Task.FromResult(new MergeReturnResult(null, [.. repositoryIds.Select(id => new MergeReturnOutcome(id, Repos[id].Name, true, "On main."))]));
        }

        // IMergeWrapSteps
        public Task<(IReadOnlyList<WrapPullRequest> PullRequests, string? Refusal)> PlanPullRequestsAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<(IReadOnlyList<WrapPullRequest>, string?)>(([.. Repos.Values
                .Where(r => !r.IsReadOnly && r.PullRequestNumber is null && r.AheadOfDefault > 0 && r.BranchName == Branch)
                .Select(r => new WrapPullRequest(r.RepositoryId, r.Name, r.Level, Branch, IsFeature ? BaseBranch : "main"))], null));

        public Task<(string? ProviderId, string? Refusal)> PinnedProviderAsync(int workspaceId, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, string?)>(PinnedProvider is null ? (null, "No AI provider is pinned for this Workspace.") : (PinnedProvider, null));

        public Task<IReadOnlyDictionary<int, string>> BaseBranchesAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<int, string>>(Repos.Keys.ToDictionary(id => id, _ => BaseBranch));

        public Task<WorkspaceFeatureContextId> WorkspaceContextIdAsync(int workspaceId, CancellationToken cancellationToken) => Task.FromResult(MainContext);

        public Task<WrapOpenResult> OpenPullRequestsAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyList<WrapPullRequest> pullRequests, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add($"open {string.Join(",", pullRequests.Select(p => p.RepositoryId).Order())}");
            if (OpenAnswer is { } answer)
                return Task.FromResult(answer);
            foreach (var p in pullRequests)
                Repos[p.RepositoryId] = Repos[p.RepositoryId] with { PullRequestNumber = 100 + p.RepositoryId, PullRequestState = "open" };
            return Task.FromResult(new WrapOpenResult(OperationOutcomeStatus.Succeeded, "Opened", [.. pullRequests.Select(p => new OperationTargetResult(p.RepositoryName, OperationOutcomeStatus.Succeeded, "opened"))]));
        }

        public Task<string?> PullAsync(int workspaceId, WorkspaceFeatureContextId workspaceContextId, int repositoryId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add($"pull {repositoryId}");
            return Task.FromResult<string?>(null);
        }

        public Task<PullBehindResult> PullMainCheckoutsAsync(int workspaceId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add("pull main");
            return Task.FromResult(PullAnswer);
        }

        public Task<WrapRemoval> RemoveFeatureAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
        {
            Log.Add("remove");
            return Task.FromResult(RemovalAnswer);
        }

        public Task<LeftoverFeaturePlan> ReviewLeftoverFeatureAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult(new LeftoverFeaturePlan(null, [], false));

        public Task<WrapRemoval> RemoveLeftoverFeatureAsync(WorkspaceFeatureContextId contextId, LeftoverFeatureRemoval authorized, CancellationToken cancellationToken)
        {
            Log.Add($"remove leftover {authorized.DeleteRemoteBranches}");
            return Task.FromResult(RemovalAnswer);
        }
    }

    private static WorkspaceMergeOperations Engine(Fakes fakes) =>
        new(fakes, new ManualClock(), NullLogger<WorkspaceMergeOperations>.Instance, new MergeTiming(TimeSpan.FromSeconds(1), TimeSpan.Zero), fakes);

    private static async Task<(WrapPlan Plan, MergeRunResult? Result)> WrapAsync(Fakes fakes, WorkspaceFeatureContextId? context = null)
    {
        var contextId = context ?? FeatureContext;
        var plan = await Engine(fakes).PlanWrapAsync(WorkspaceId, contextId, CancellationToken.None);
        if (plan.Refusal is not null)
            return (plan, null);
        var run = new MergeRun(WorkspaceId, contextId, plan.Scope.ToHashSet(), TestMergeMethods.Methods(plan.Scope, MergeMethod.Squash), 20, plan.Merge.IsWorkspaceContext,
            _ => Task.FromResult<string?>(null), Wrap: true);
        return (plan, await Engine(fakes).RunAsync(run, null, CancellationToken.None));
    }

    /// <summary>
    /// Decision 7 (the gap found while building): the merged producer's version is read from the base tip only after
    /// the main checkout on that base was pulled, so each pull runs before the wave's refresh, and the next level's
    /// Update and Push comes after both.
    /// </summary>
    [Fact]
    public async Task A_feature_from_a_parent_branch_is_wrapped_end_to_end_and_each_base_is_pulled_before_the_refresh()
    {
        var fakes = new Fakes();
        fakes.SeedMain();

        var (plan, result) = await WrapAsync(fakes);

        Assert.Null(plan.Refusal);
        Assert.Equal(["example-api"], plan.PullRequestsToOpen.Select(p => p.RepositoryName));
        Assert.True(plan.UpdatesWorkspace);
        Assert.True(plan.RemovesFeature);
        Assert.Equal(OperationOutcomeStatus.Succeeded, result!.Status);
        Assert.Equal(
            ["open 2", "update-and-push 1", "merge 1", "pull 1", "refresh", "update-and-push 2", "merge 2", "pull 2", "refresh", "update-and-push main", "pull main", "remove"],
            fakes.Log);
        Assert.Contains("The Feature was removed.", result.Summary);
    }

    /// <summary>
    /// Regression (GrayMoon Workspace, Feature versions, 2026-12-21): a Basic Workspace stores no dependency level, so
    /// the approved wrap opened both pull requests and then stopped with "the dependency level of the remaining pull
    /// requests is unknown". Without levels every pull request merges in one wave, with no Update and Push.
    /// </summary>
    [Fact]
    public async Task A_feature_of_a_workspace_without_dependency_levels_is_wrapped_in_one_wave_without_update_and_push()
    {
        var fakes = new Fakes { UsesDependencyLevels = false };
        fakes.Repos[1] = fakes.Repos[1] with { Level = null };
        fakes.Repos[2] = fakes.Repos[2] with { Level = null };
        fakes.SeedMain();

        var (plan, result) = await WrapAsync(fakes);

        Assert.Null(plan.Refusal);
        Assert.False(plan.Merge.UsesDependencyLevels);
        // The base is not the default branch, but nothing uses another repository's package: nothing to update.
        Assert.False(plan.UpdatesWorkspace);
        Assert.Equal(OperationOutcomeStatus.Succeeded, result!.Status);
        Assert.Equal(1, result.Waves);
        // No level orders them, so the name order does: example-api (2), then example-core (1).
        Assert.Equal(["open 2", "merge 2", "merge 1", "pull 2", "pull 1", "refresh", "pull main", "remove"], fakes.Log);
    }

    /// <summary>
    /// A Workspace with dependency levels where a repository's level was never computed: the wrap is refused at the plan,
    /// before a person authorizes it and before any pull request is opened.
    /// </summary>
    [Fact]
    public async Task A_wrap_with_a_pull_request_to_open_without_its_dependency_level_is_refused_before_anything_runs()
    {
        var fakes = new Fakes();
        fakes.Repos[2] = fakes.Repos[2] with { Level = null };
        fakes.SeedMain();

        var (plan, result) = await WrapAsync(fakes);

        Assert.Contains("example-api has no dependency level yet", plan.Refusal);
        Assert.Null(result);
        Assert.Empty(fakes.Log);
    }

    [Fact]
    public async Task A_feature_from_the_default_branch_pulls_the_default_checkouts_and_does_not_update_the_main_checkouts()
    {
        var fakes = new Fakes { BaseBranch = "main" };
        fakes.SeedMain();

        var (plan, result) = await WrapAsync(fakes);

        Assert.False(plan.UpdatesWorkspace);
        Assert.Equal(OperationOutcomeStatus.Succeeded, result!.Status);
        Assert.DoesNotContain("update-and-push main", fakes.Log);
        Assert.Equal(["pull 1", "pull 2", "pull main", "remove"], fakes.Log.Where(l => l.StartsWith("pull", StringComparison.Ordinal) || l == "remove"));
    }

    [Fact]
    public async Task The_wrap_is_refused_before_anything_runs_while_a_main_checkout_is_not_on_the_base()
    {
        var fakes = new Fakes();
        fakes.SeedMain();
        fakes.Main[2] = fakes.Main[2] with { BranchName = "main" };

        var (plan, result) = await WrapAsync(fakes);

        Assert.Contains("example-api: the main checkout is on main, not release/2.0", plan.Refusal);
        Assert.Null(result);
        Assert.Empty(fakes.Log);
    }

    [Fact]
    public async Task The_wrap_is_refused_while_any_repository_of_the_context_has_uncommitted_changes()
    {
        var fakes = new Fakes();
        fakes.SeedMain();
        // Not on the merged branch: a plain merge run would leave it alone, a wrap does not start.
        fakes.Repos[3] = new(3, "example-tools", 1, false, Sha('t'), true, 0, null, null, false, "spike", "main", 0, UncommittedChanges: 4);

        var (plan, result) = await WrapAsync(fakes);

        Assert.Contains("example-tools (4) has uncommitted changes", plan.Refusal);
        Assert.Null(result);
        Assert.Empty(fakes.Log);
    }

    [Fact]
    public async Task Pull_requests_to_open_need_an_available_pinned_ai_provider_and_there_is_no_fallback_text()
    {
        var fakes = new Fakes { PinnedProvider = null };
        fakes.SeedMain();

        var (plan, result) = await WrapAsync(fakes);

        Assert.Contains("No AI provider is pinned", plan.Refusal);
        Assert.Null(result);
    }

    [Fact]
    public async Task A_pull_request_that_was_not_opened_stops_the_wrap_before_any_merge()
    {
        var fakes = new Fakes
        {
            OpenAnswer = new(OperationOutcomeStatus.Failed, "Opened 0 of 1 pull requests",
                [new OperationTargetResult("example-api", OperationOutcomeStatus.Failed, "The push failed, so no pull request was opened: rejected")]),
        };
        fakes.SeedMain();

        var (_, result) = await WrapAsync(fakes);

        Assert.Equal(OperationOutcomeStatus.Blocked, result!.Status);
        Assert.Equal(["open 2"], fakes.Log);
        Assert.Contains(result.Targets, t => t.Target == "example-api" && t.Message!.Contains("push failed"));
    }

    [Fact]
    public async Task A_main_checkout_that_changed_after_the_plan_stops_the_run_before_anything_runs()
    {
        var fakes = new Fakes();
        fakes.SeedMain();
        var plan = await Engine(fakes).PlanWrapAsync(WorkspaceId, FeatureContext, CancellationToken.None);
        // A person starts editing in the main checkout after the plan.
        fakes.Main[1] = fakes.Main[1] with { UncommittedChanges = 1 };
        var run = new MergeRun(WorkspaceId, FeatureContext, plan.Scope.ToHashSet(), TestMergeMethods.Methods(plan.Scope, MergeMethod.Squash), 20, false, _ => Task.FromResult<string?>(null), Wrap: true);

        var result = await Engine(fakes).RunAsync(run, null, CancellationToken.None);

        // The run plans the wrap again under the lock, so it stops before it opens or merges anything.
        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Contains("uncommitted changes", result.Summary);
        Assert.Empty(fakes.Log);
    }

    [Fact]
    public async Task A_feature_whose_removal_could_lose_work_is_kept_and_named()
    {
        var fakes = new Fakes
        {
            RemovalAnswer = new(false, "The Feature was kept, because removing it could lose work; a person removes it in GrayMoon.",
                [new OperationTargetResult("example-core", OperationOutcomeStatus.Skipped, "Kept: worktree locked.")]),
        };
        fakes.SeedMain();

        var (_, result) = await WrapAsync(fakes);

        Assert.Equal(OperationOutcomeStatus.Partial, result!.Status);
        Assert.Contains("The Feature was kept", result.Summary);
        Assert.Contains(result.Targets, t => t.Message == "Kept: worktree locked.");
    }

    private static async Task<MergeRunResult> MergeFeatureAsync(Fakes fakes, int maxWaves = 10, Func<string?>? authorization = null)
    {
        fakes.Repos[2] = fakes.Repos[2] with { PullRequestNumber = 12, PullRequestState = "open" };
        var run = new MergeRun(WorkspaceId, FeatureContext, new HashSet<int> { 1, 2 }, TestMergeMethods.Methods([1, 2], MergeMethod.Squash), maxWaves, false,
            _ => Task.FromResult(authorization?.Invoke()), RemoveFeature: true);
        return await Engine(fakes).RunAsync(run, null, CancellationToken.None);
    }

    /// <summary>
    /// Regression (2026-12-22): a plain merge run of a Feature left the finished Feature for a person to remove. The main
    /// checkouts are pulled before the removal: without it the Workspace stayed behind what the run had just merged.
    /// </summary>
    [Fact]
    public async Task A_complete_merge_of_a_feature_pulls_the_main_checkouts_and_removes_the_feature_last()
    {
        var fakes = new Fakes { PullAnswer = new([new(1, "example-core", PullBehindOutcome.Pulled, "Pulled 1 commit.")]) };

        var result = await MergeFeatureAsync(fakes);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal(["update-and-push 1", "merge 1", "refresh", "update-and-push 2", "merge 2", "refresh", "pull main", "remove"], fakes.Log);
        Assert.Contains("2 pull requests were merged in 2 waves. Pulled 1 main checkout. The Feature was removed.", result.Summary);
        Assert.Contains(new OperationTargetResult("example-core", OperationOutcomeStatus.Succeeded, "Pulled 1 commit."), result.Targets);
        // The pull has a result of its own and does not take the place of the merge's.
        Assert.Equal(2, result.Targets.Count(t => t.Target == "example-core"));
    }

    private static readonly PullBehindResult NotAllPulled = new(
    [
        new(1, "example-core", PullBehindOutcome.Conflict, "Merge conflict in a.cs."),
        new(2, "example-api", PullBehindOutcome.Skipped, "Not pulled: it is on a tag."),
        new(3, "example-tools", PullBehindOutcome.Failed, "It is not known whether this repository was pulled.") { NotKnown = true },
    ]);

    /// <summary>A pull that failed never stops the removal, and the run never says that everything worked.</summary>
    [Fact]
    public async Task A_main_checkout_that_could_not_be_pulled_makes_the_run_partial_and_the_feature_is_still_removed()
    {
        var fakes = new Fakes { PullAnswer = NotAllPulled };

        var result = await MergeFeatureAsync(fakes);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal(["pull main", "remove"], fakes.Log[^2..]);
        Assert.Contains("example-core: Merge conflict in a.cs.", result.Summary);
        Assert.Contains("The Feature was removed.", result.Summary);
        Assert.Contains(new OperationTargetResult("example-core", OperationOutcomeStatus.Failed, "Merge conflict in a.cs."), result.Targets);
        Assert.Contains(result.Targets, t => t is { Target: "example-api", Status: OperationOutcomeStatus.Skipped });
        Assert.Contains(result.Targets, t => t is { Target: "example-tools", Status: OperationOutcomeStatus.Unknown });
    }

    /// <summary>Other work runs in the main checkouts: nothing was pulled there, and the summary names it.</summary>
    [Fact]
    public async Task A_wrap_whose_last_pull_could_not_run_is_partial_and_says_why()
    {
        var fakes = new Fakes { PullAnswer = PullBehindResult.Nothing with { NotRunReason = "Committing is running there." } };
        fakes.SeedMain();

        var (_, result) = await WrapAsync(fakes);

        Assert.Equal(OperationOutcomeStatus.Partial, result!.Status);
        Assert.Contains("The Workspace was not pulled: Committing is running there.", result.Summary);
        Assert.Contains("The Feature was removed.", result.Summary);
    }

    [Fact]
    public async Task A_feature_merge_that_stops_with_a_pull_request_open_keeps_the_feature()
    {
        var fakes = new Fakes();

        var result = await MergeFeatureAsync(fakes, maxWaves: 1);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.DoesNotContain("pull main", fakes.Log);
        Assert.DoesNotContain("remove", fakes.Log);
    }

    /// <summary>The pull takes time: a person who revokes the run meanwhile keeps the Feature.</summary>
    [Fact]
    public async Task An_authorization_that_ends_during_the_pull_keeps_the_feature_and_reports_the_pull()
    {
        var fakes = new Fakes { PullAnswer = NotAllPulled };

        var result = await MergeFeatureAsync(fakes, authorization: () => fakes.Log.Contains("pull main") ? "A person revoked it." : null);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Contains("A person revoked it. The Feature was kept", result.Summary);
        Assert.Contains("example-core: Merge conflict in a.cs.", result.Summary);
        Assert.DoesNotContain("remove", fakes.Log);
    }

    [Fact]
    public async Task A_feature_merge_whose_authorization_was_revoked_after_the_last_merge_keeps_the_feature()
    {
        var fakes = new Fakes();

        var result = await MergeFeatureAsync(fakes, authorization: () => fakes.Log.Contains("merge 2") ? "A person revoked it." : null);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Contains("The Feature was kept", result.Summary);
        Assert.DoesNotContain("pull main", fakes.Log);
        Assert.DoesNotContain("remove", fakes.Log);
    }

    [Fact]
    public async Task A_merged_feature_whose_removal_could_lose_work_is_kept_and_named()
    {
        var fakes = new Fakes
        {
            RemovalAnswer = new(false, "The Feature was kept, because removing it could lose work; a person removes it in GrayMoon.",
                [new OperationTargetResult("example-core", OperationOutcomeStatus.Skipped, "Kept: uncommitted changes.")]),
        };

        var result = await MergeFeatureAsync(fakes);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Contains("2 pull requests were merged", result.Summary);
        Assert.Contains(result.Targets, t => t.Message == "Kept: uncommitted changes.");
    }

    /// <summary>The run of a leftover Feature is only its removal, and it still needs the authorization at that moment.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("A person revoked it.")]
    public async Task A_leftover_feature_run_only_pulls_and_removes_and_never_after_the_authorization_ended(string? ended)
    {
        var fakes = new Fakes();
        var run = new MergeRun(WorkspaceId, FeatureContext, new HashSet<int>(), new Dictionary<int, MergeMethod>(), 10, false,
            _ => Task.FromResult(ended), RemoveFeature: true, Leftover: new LeftoverFeatureRemoval(true));

        var result = await Engine(fakes).RunAsync(run, null, CancellationToken.None);

        Assert.Equal(ended is null ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Blocked, result.Status);
        Assert.Equal(ended is null ? ["pull main", "remove leftover True"] : [], fakes.Log);
        Assert.Contains(ended ?? "The Feature was removed.", result.Summary);
    }

    /// <summary>Nothing was merged, but the Feature is gone: partial, not blocked. A kept Feature stays blocked.</summary>
    [Theory]
    [InlineData(true, OperationOutcomeStatus.Partial)]
    [InlineData(false, OperationOutcomeStatus.Blocked)]
    public async Task A_leftover_feature_run_whose_pull_had_a_problem_reports_it_with_the_outcome_of_the_removal(bool removed, OperationOutcomeStatus expected)
    {
        var fakes = new Fakes { PullAnswer = NotAllPulled, RemovalAnswer = new(removed, removed ? "The Feature was removed." : "The Feature was kept.", []) };
        var run = new MergeRun(WorkspaceId, FeatureContext, new HashSet<int>(), new Dictionary<int, MergeMethod>(), 10, false,
            _ => Task.FromResult<string?>(null), RemoveFeature: true, Leftover: new LeftoverFeatureRemoval(true));

        var result = await Engine(fakes).RunAsync(run, null, CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Contains("example-core: Merge conflict in a.cs.", result.Summary);
        Assert.Equal(3, result.Targets.Count);
    }

    [Fact]
    public async Task The_main_checkouts_open_merge_and_return_to_default_without_pulling_or_removing_anything()
    {
        var fakes = new Fakes { IsFeature = false };

        var (plan, result) = await WrapAsync(fakes, MainContext);

        Assert.Null(plan.Refusal);
        Assert.False(plan.RemovesFeature);
        Assert.Equal(OperationOutcomeStatus.Succeeded, result!.Status);
        Assert.Equal(["open 2", "update-and-push 1", "merge 1", "return 1", "refresh", "update-and-push 2", "merge 2", "return 2", "refresh"], fakes.Log);
    }

    /// <summary>A base the New Pull Request dialog cannot resolve reaches the agent as its own sentence, not the raw payload.</summary>
    [Fact]
    public void A_pull_request_planning_refusal_is_reported_by_its_message()
    {
        var refusal = GrayMoon.App.Services.Mcp.McpResult.Refused("BaseBranchUnknown", GrayMoon.App.Services.Mcp.McpNextAction.AskUser,
            "example-api: There is no branch to open the pull request to. Nothing was pushed or sent.");

        Assert.Equal("example-api: There is no branch to open the pull request to. Nothing was pushed or sent.", MergeWrapSteps.RefusalText(refusal));
    }

    [Fact]
    public async Task Main_checkouts_with_nothing_to_wrap_are_refused()
    {
        var fakes = new Fakes { IsFeature = false };
        foreach (var id in fakes.Repos.Keys.ToList())
            fakes.Repos[id] = fakes.Repos[id] with { BranchName = "main", PullRequestNumber = null, PullRequestState = null, AheadOfDefault = 0 };

        var (plan, _) = await WrapAsync(fakes, MainContext);

        Assert.Contains("nothing to wrap up", plan.Refusal);
    }
}
