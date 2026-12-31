using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Merging;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Operations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// The merge workflow (step E, plan 4A.2): waves in dependency order under one authorization, every merge at the
/// pushed head with a clean state, no merge after the authorization ends, and a lost reply never sent again.
/// </summary>
public sealed class MergeEngineTests
{
    private const int WorkspaceId = 3;
    private static readonly WorkspaceFeatureContextId Feature = new(21);

    private const string Branch = "feature-one";

    /// <summary>A Feature with three repositories in a chain on <see cref="Branch"/>: 1 (level 1) - 2 (level 2) - 3 (level 3).</summary>
    private sealed class FakeSteps : IMergeSteps
    {
        public bool IsFeature { get; init; } = true;
        public bool UsesDependencyLevels { get; init; } = true;
        public Dictionary<int, MergeRepositoryFacts> Repos { get; } = new()
        {
            [1] = new(1, "example-core", 1, false, Sha('a'), true, 0, 11, "open", false, Branch, "main", 1),
            [2] = new(2, "example-api", 2, false, Sha('b'), true, 0, 12, "open", false, Branch, "main", 1),
            [3] = new(3, "example-web", 3, false, Sha('c'), true, 0, 13, "open", false, Branch, "main", 1),
        };
        public Dictionary<int, string> LiveHeads { get; } = new() { [1] = Sha('a'), [2] = Sha('b'), [3] = Sha('c') };
        public List<(int Repo, string Head)> Merges { get; } = [];
        public List<string> Log { get; } = [];
        public Func<int, Exception?> MergeThrows { get; set; } = _ => null;

        /// <summary>Repositories the return refuses as not safe (a person's review), with the reason.</summary>
        public Dictionary<int, string> NotSafeToReturn { get; } = [];

        public static string Sha(char c) => new(c, 40);

        /// <summary>A repository on <see cref="Branch"/> without a pull request and without commits of its own.</summary>
        public void AddUnchanged(int id, string name, int level)
        {
            Repos[id] = new(id, name, level, false, Sha((char)('k' + id)), true, 0, null, null, false, Branch, "main", 0);
            LiveHeads[id] = Repos[id].HeadCommit!;
        }

        /// <summary>When set, the real return step runs instead of the fake one.</summary>
        public MergeSteps? RealReturn { get; init; }

        /// <summary>The Workspace context's return: safe repositories check out main; the others stay as they are.</summary>
        public Task<MergeReturnResult> ReturnToDefaultAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add($"return {string.Join(",", repositoryIds.OrderBy(id => id))}");
            if (RealReturn is not null)
                return RealReturn.ReturnToDefaultAsync(workspaceId, contextId, repositoryIds, progress, cancellationToken);
            var outcomes = new List<MergeReturnOutcome>();
            foreach (var id in repositoryIds)
            {
                var r = Repos[id];
                if (NotSafeToReturn.TryGetValue(id, out var why))
                {
                    outcomes.Add(new(id, r.Name, false, "Not safe to return without a person: " + why + "."));
                    continue;
                }

                Repos[id] = r with { BranchName = "main", AheadOfDefault = 0 };
                outcomes.Add(new(id, r.Name, true, "On main; branch deleted locally."));
            }

            return Task.FromResult(new MergeReturnResult(null, outcomes));
        }

        public Task<MergeContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<MergeContextFacts?>(new(IsFeature, Repos.Values.ToList(), UsesDependencyLevels));

        /// <summary>GitHub's mergeable state per repository (default clean).</summary>
        public Dictionary<int, string> MergeableStates { get; } = [];

        /// <summary>The CI answers per repository, one per read, null when GitHub does not answer; the last one repeats (default Passed).</summary>
        public Dictionary<int, Queue<MergeChecksState?>> Checks { get; } = [];

        /// <summary>Repositories GitHub refuses to merge, with its message.</summary>
        public Dictionary<int, string> MergeRefusals { get; } = [];

        public Task<MergePullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken) =>
            Task.FromResult<MergePullRequestLive?>(new(LiveHeads[repositoryId], true, MergeableStates.GetValueOrDefault(repositoryId, "clean")));

        public Task<MergeChecks?> ReadChecksAsync(int workspaceId, int repositoryId, int number, string headSha, string? branch, CancellationToken cancellationToken)
        {
            MergeChecksState? answer = MergeChecksState.Passed;
            if (Checks.TryGetValue(repositoryId, out var answers))
                answer = answers.Count > 1 ? answers.Dequeue() : answers.Peek();
            Log.Add($"checks {repositoryId} {answer?.ToString() ?? "unknown"}");
            if (answer is not { } state)
                return Task.FromResult<MergeChecks?>(null);
            var (passed, failed, running) = state switch { MergeChecksState.Pending => (0, 0, 1), MergeChecksState.Failed => (0, 1, 0), MergeChecksState.Passed => (1, 0, 0), _ => (0, 0, 0) };
            return Task.FromResult<MergeChecks?>(new(state, $"{passed} passed, {failed} failed, {running} running", passed, failed, running));
        }

        /// <summary>What GitHub permits per repository now (default everything).</summary>
        public Dictionary<int, MergeMethodOptions> AllowedMethods { get; } = [];
        public List<(int Repo, MergeMethod Method)> MergedWith { get; } = [];

        /// <summary>How many method reads GitHub does not answer before it does.</summary>
        public int NoMethodAnswer { get; set; }

        public Task<IReadOnlyDictionary<int, MergeMethodOptions>> ReadMergeMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken)
        {
            if (NoMethodAnswer == 0)
                return Task.FromResult(TestMergeMethods.Answer(requests, AllowedMethods));
            NoMethodAnswer--;
            return Task.FromResult<IReadOnlyDictionary<int, MergeMethodOptions>>(new Dictionary<int, MergeMethodOptions>());
        }

        public Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken)
        {
            Merges.Add((repositoryId, expectedHead));
            MergedWith.Add((repositoryId, method));
            Log.Add($"merge {repositoryId}");
            if (MergeThrows(repositoryId) is { } ex)
                throw ex;
            if (expectedHead != LiveHeads[repositoryId])
                return Task.FromResult(new MergeResult(false, "Head branch was modified."));
            if (MergeRefusals.TryGetValue(repositoryId, out var refusal))
                return Task.FromResult(new MergeResult(false, refusal));
            Repos[repositoryId] = Repos[repositoryId] with { PullRequestMerged = true };
            return Task.FromResult(new MergeResult(true, null));
        }

        public Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken)
        {
            Log.Add("refresh");
            return Task.FromResult<string?>(null);
        }

        /// <summary>What the next Update and Push answers instead of running (a refusal or a failure).</summary>
        public UpdateAndPushExecutionResult? UpdateAnswer { get; set; }

        /// <summary>
        /// Update and Push up to <paramref name="maxLevel"/>: every repository of those levels above a merged one that is
        /// still on the branch gets a dependency commit and is pushed (its pushed head and the provider's head move
        /// together). Nothing merged yet: nothing to update.
        /// </summary>
        /// <summary>Per Update and Push (by its level): the repositories below that level still off the default branch when it ran.</summary>
        public Dictionary<int, List<int>> BelowStillOnBranch { get; } = [];

        public Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, int maxLevel, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add($"update-and-push {maxLevel}");
            BelowStillOnBranch[maxLevel] = [.. Repos.Values.Where(r => r.Level < maxLevel && r.BranchName != "main").Select(r => r.RepositoryId).Order()];
            if (UpdateAnswer is { } answer)
                return Task.FromResult(answer);
            var merged = Repos.Values.Where(r => r.PullRequestMerged).ToList();
            if (merged.Count == 0)
                return Task.FromResult(new UpdateAndPushExecutionResult("run", workspaceId, contextId, UpdateAndPushStatus.NothingToPush, "Nothing to push."));
            var mergedLevel = merged.Max(r => r.Level ?? 0);
            foreach (var r in Repos.Values.Where(r => !r.PullRequestMerged && r.BranchName != "main" && r.Level > mergedLevel && r.Level <= maxLevel).ToList())
            {
                var moved = Sha((char)(r.HeadCommit![0] + 3));
                Repos[r.RepositoryId] = r with { HeadCommit = moved, AheadOfDefault = (r.AheadOfDefault ?? 0) + 1 };
                LiveHeads[r.RepositoryId] = moved;
            }

            return Task.FromResult(new UpdateAndPushExecutionResult("run", workspaceId, contextId, UpdateAndPushStatus.Completed, "Pushed."));
        }
    }

    private static WorkspaceMergeOperations Engine(FakeSteps steps, ManualClock? clock = null) =>
        new(steps, clock ?? new ManualClock(), NullLogger<WorkspaceMergeOperations>.Instance, new MergeTiming(TimeSpan.FromSeconds(1), TimeSpan.Zero));

    private static MergeRun Run(Func<CancellationToken, Task<string?>>? check = null, int maxWaves = 10, int[]? repositoryIds = null, bool returnToDefault = true) =>
        new(WorkspaceId, Feature, (repositoryIds ?? [1, 2, 3]).ToHashSet(), TestMergeMethods.Methods(repositoryIds ?? [1, 2, 3], MergeMethod.Squash), maxWaves, returnToDefault, check ?? (_ => Task.FromResult<string?>(null)));

    [Fact]
    public async Task One_authorization_merges_three_waves_in_order_at_each_new_pushed_head()
    {
        var steps = new FakeSteps();
        var checks = 0;

        var result = await Engine(steps).RunAsync(Run(_ => { checks++; return Task.FromResult<string?>(null); }), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal(3, result.Waves);
        Assert.Equal([1, 2, 3], steps.Merges.Select(m => m.Repo));
        // 2 and 3 merged at the heads their own level's Update and Push produced, never at the reviewed heads.
        Assert.Equal(FakeSteps.Sha('e'), steps.Merges[1].Head);
        Assert.Equal(FakeSteps.Sha('f'), steps.Merges[2].Head);
        Assert.Equal(["update-and-push 1", "merge 1", "refresh", "update-and-push 2", "merge 2", "refresh", "update-and-push 3", "merge 3", "refresh"], steps.Log.Where(l => !l.StartsWith("checks", StringComparison.Ordinal)));
        Assert.Equal(3, checks);
    }

    /// <summary>
    /// Regression (Edx1, 2026-12-15): Update and Push ran for every level after each wave, so a level above the next one
    /// was committed and pushed again for every merged level below it (and waited for those packages each time). Each
    /// level is now updated and pushed once, right before its own merge.
    /// </summary>
    /// <summary>
    /// Regression (Edx1, 2026-12-15): the run was asked to merge with Edx1.Workspace's graymoon.json changed and not
    /// committed. Changes on a merged branch are a person's decision before anything starts, and a run that meets
    /// them stops before it updates, pushes or merges anything.
    /// </summary>
    [Fact]
    public async Task Uncommitted_changes_on_the_merged_branch_stop_the_plan_and_the_run_before_anything_changes()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.AddUnchanged(4, "example-workspace", 4);
        steps.Repos[4] = steps.Repos[4] with { UncommittedChanges = 2, UncommittedPaths = ["notes.md"] };
        steps.Repos[5] = new(5, "example-elsewhere", 1, false, FakeSteps.Sha('t'), true, 0, null, null, false, "spike", "main", 0, UncommittedChanges: 7);

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);
        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.False(plan.CanRun);
        // Only the merged branch counts: a repository on another branch is not touched by the run.
        Assert.Equal(["example-workspace"], plan.Uncommitted.Select(t => t.RepositoryName));
        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Contains("example-workspace (2) has uncommitted changes", result.Summary);
        Assert.Contains("Files: example-workspace: \"notes.md\" and 1 more.", result.Summary);
        Assert.Empty(steps.Merges);
        Assert.Empty(steps.Log);
    }

    /// <summary>
    /// Regression (Edx1, 2026-12-15): a branch whose only workflow runs were started by hand made the run wait 30
    /// minutes for CI that a push never starts. Only a run a push or pull request started means the commit gets CI.
    /// </summary>
    [Fact]
    public void A_commit_without_check_runs_waits_only_where_pushes_start_workflows()
    {
        static ActionStatusInfo Run(string status, string? trigger) => new() { Status = status, Event = trigger };

        Assert.Equal(MergeChecksState.NoChecks, MergeSteps.WithoutCheckRun([Run("success", "workflow_dispatch")], "meta-text").State);
        Assert.Equal(MergeChecksState.NoChecks, MergeSteps.WithoutCheckRun([Run("none", null), Run("success", "schedule")], "meta-text").State);
        Assert.Equal(MergeChecksState.NotStarted, MergeSteps.WithoutCheckRun([Run("success", "workflow_dispatch"), Run("success", "push")], "meta-text").State);
        Assert.Equal(MergeChecksState.NotStarted, MergeSteps.WithoutCheckRun([Run("failed", "pull_request")], "meta-text").State);
    }

    /// <summary>
    /// Regression (GrayMoon Workspace, 2026-12-21): in a Workspace without a dependency graph no level is stored, and the
    /// run stopped at its first wave ("dependency level unknown") without merging anything. Every pull request now merges
    /// in one wave, with no Update and Push before it.
    /// </summary>
    [Fact]
    public async Task Without_dependency_levels_every_pull_request_merges_in_one_wave_without_update_and_push()
    {
        var steps = new FakeSteps { UsesDependencyLevels = false };
        foreach (var id in steps.Repos.Keys.ToList())
            steps.Repos[id] = steps.Repos[id] with { Level = null };

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);
        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Null(plan.Refusal);
        Assert.All(plan.Targets, t => Assert.Equal(MergeTargetState.Pending, t.State));
        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal(1, result.Waves);
        Assert.Equal([1, 2, 3], steps.Merges.Select(m => m.Repo).Order());
        // Merged at the reviewed heads: nothing was updated or pushed.
        Assert.Equal([FakeSteps.Sha('a'), FakeSteps.Sha('b'), FakeSteps.Sha('c')], steps.Merges.OrderBy(m => m.Repo).Select(m => m.Head));
        // No level orders them, so the plan's name order does: example-api, example-core, example-web. One refresh after the wave.
        Assert.Equal(["merge 2", "merge 1", "merge 3", "refresh"], steps.Log.Where(l => !l.StartsWith("checks", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Without dependency levels, the one wave is still merged whole or not at all: one pull request that is not ready
    /// keeps the others unmerged.
    /// </summary>
    [Fact]
    public async Task Without_dependency_levels_one_pull_request_that_cannot_merge_keeps_the_whole_wave_unmerged()
    {
        var steps = new FakeSteps { UsesDependencyLevels = false };
        foreach (var id in steps.Repos.Keys.ToList())
            steps.Repos[id] = steps.Repos[id] with { Level = null };
        steps.MergeableStates[3] = "dirty";

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Merges);
        Assert.StartsWith("Wave 1: example-web pull request 13 cannot be merged", result.Summary);
        Assert.Contains("Nothing of the wave was merged", result.Summary);
    }

    /// <summary>
    /// A Workspace with dependency levels where one repository's level was never computed: the plan is refused, so no
    /// person is asked to authorize a run that would stop at its first wave.
    /// </summary>
    [Fact]
    public async Task With_dependency_levels_a_pull_request_without_a_level_refuses_the_plan()
    {
        var steps = new FakeSteps();
        steps.Repos[2] = steps.Repos[2] with { Level = null };

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);

        Assert.Equal("example-api has no dependency level yet, so the order of the merge is not known. Nothing was planned; ask the user to refresh the context in GrayMoon, then plan again.", plan.Refusal);
        Assert.False(plan.CanRun);
    }

    [Fact]
    public async Task Each_level_is_updated_and_pushed_once_right_before_its_merge()
    {
        var steps = new FakeSteps();

        await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        // Repository 3 was pushed once (c to f): the old run pushed it after wave 1 and again after wave 2 (c to f to i).
        Assert.Equal(FakeSteps.Sha('f'), steps.Merges.Single(m => m.Repo == 3).Head);
        Assert.Equal(["update-and-push 1", "update-and-push 2", "update-and-push 3"], steps.Log.Where(l => l.StartsWith("update", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Regression (Edx1, 2026-12-15): with level 1 merged before the run, the run merged level 2 at once, with the pins
    /// of the merged branch. Level 2 is now updated and pushed to the merged versions first and merged at that head.
    /// </summary>
    [Fact]
    public async Task A_level_whose_producers_merged_before_the_run_is_updated_and_pushed_before_it_merges()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.Repos[1] = steps.Repos[1] with { PullRequestMerged = true, BranchName = "main", AheadOfDefault = 0 };

        var result = await Engine(steps).RunAsync(Run(maxWaves: 1), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([(2, FakeSteps.Sha('e'))], steps.Merges);
        Assert.Equal(["update-and-push 2", "merge 2", "return 2", "refresh"], steps.Log.Where(l => !l.StartsWith("checks", StringComparison.Ordinal)));
        Assert.Contains("wave limit", result.Summary);
    }

    [Fact]
    public async Task A_level_whose_Update_and_Push_is_refused_is_not_merged_and_the_merged_levels_stay()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.Repos[1] = steps.Repos[1] with { PullRequestMerged = true, BranchName = "main", AheadOfDefault = 0 };
        steps.UpdateAnswer = new("", WorkspaceId, Feature, UpdateAndPushStatus.Rejected,
            "it would commit dependency updates on the default branch of example-tools (main).");

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Merges);
        Assert.Contains("level 2", result.Summary);
        Assert.Contains("example-tools", result.Summary);
        Assert.Equal(["update-and-push 2"], steps.Log.Where(l => !l.StartsWith("checks", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task No_merge_starts_once_the_authorization_is_no_longer_active()
    {
        var steps = new FakeSteps();
        var active = true;

        var result = await Engine(steps).RunAsync(Run(_ =>
        {
            var answer = active ? null : "A person revoked the merge authorization; nothing more is merged.";
            active = false;
            return Task.FromResult(answer);
        }), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        Assert.Contains("revoked", result.Summary);
    }

    [Fact]
    public async Task A_head_that_is_not_the_pushed_head_merges_nothing_and_stops_its_dependents()
    {
        var steps = new FakeSteps();
        steps.LiveHeads[1] = FakeSteps.Sha('f');

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Merges);
        Assert.Contains("not the pushed head", Assert.Single(result.Targets).Message);
    }

    [Fact]
    public async Task A_lost_merge_reply_is_Unknown_and_never_sent_again()
    {
        var steps = new FakeSteps { MergeThrows = repo => repo == 2 ? new HttpRequestException("connection reset") : null };

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Unknown, result.Status);
        Assert.Equal([1, 2], steps.Merges.Select(m => m.Repo));
        Assert.Equal(OperationOutcomeStatus.Unknown, result.Targets.Single(t => t.Target == "example-api").Status);
    }

    [Fact]
    public async Task An_unpushed_branch_blocks_its_wave_after_the_earlier_waves_merged()
    {
        var steps = new FakeSteps();
        steps.Repos[3] = steps.Repos[3] with { OutgoingCommits = 1 };

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([1, 2], steps.Merges.Select(m => m.Repo));
        Assert.Equal(OperationOutcomeStatus.Blocked, result.Targets.Single(t => t.Target == "example-web").Status);
    }

    /// <summary>
    /// Regression (gap 3): a repository without a pull request that depends on a merged one gets a dependency commit from
    /// the Update and Push after the wave. The run used to merge on and report Succeeded, leaving that repository's
    /// default branch on the old versions; it now stops before the next wave and names the repository.
    /// </summary>
    [Fact]
    public async Task A_repository_that_gains_commits_without_a_pull_request_stops_the_run_before_the_next_wave()
    {
        var steps = new FakeSteps();
        steps.AddUnchanged(4, "example-client", 2);

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        var client = result.Targets.Single(t => t.Target == "example-client");
        Assert.Equal(OperationOutcomeStatus.Blocked, client.Status);
        Assert.Contains("no open pull request", client.Message);
        Assert.Contains("example-client", result.Summary);
    }

    [Fact]
    public async Task A_plan_with_commits_that_have_no_pull_request_on_the_merged_branch_cannot_run()
    {
        var steps = new FakeSteps();
        steps.AddUnchanged(4, "example-client", 2);
        steps.Repos[4] = steps.Repos[4] with { AheadOfDefault = 2 };
        // Commits on another branch, or a branch with nothing beyond main, are not this merge run's business.
        steps.Repos[5] = new(5, "example-tools", 1, false, FakeSteps.Sha('t'), true, 0, null, null, false, "spike", "main", 3);
        steps.AddUnchanged(6, "example-docs", 1);

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);

        Assert.False(plan.CanRun);
        var client = plan.Targets.Single(t => t.RepositoryId == 4);
        Assert.Equal(MergeTargetState.NeedsPullRequest, client.State);
        Assert.Contains("2 commits", client.Reason);
        Assert.Equal(MergeTargetState.NoWork, plan.Targets.Single(t => t.RepositoryId == 5).State);
        Assert.Equal(MergeTargetState.NoWork, plan.Targets.Single(t => t.RepositoryId == 6).State);
    }

    [Fact]
    public async Task The_wave_limit_stops_the_run()
    {
        var steps = new FakeSteps();

        var result = await Engine(steps).RunAsync(Run(maxWaves: 1), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
    }

    [Fact]
    public async Task In_the_Workspace_context_each_wave_returns_its_whole_level_to_default_before_its_dependents_update_and_the_rest_return_at_the_end()
    {
        // example-docs has no pull request and no commits but sits on the branch at level 1, so it returns before the
        // Update and Push of level 1; example-core returns after its merge; example-site (level 4, no wave) at the end.
        var steps = new FakeSteps { IsFeature = false };
        steps.AddUnchanged(4, "example-docs", 1);
        steps.AddUnchanged(5, "example-site", 4);

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);
        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.True(plan.IsWorkspaceContext);
        Assert.True(plan.CanRun);
        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal([1, 2, 3], steps.Merges.Select(m => m.Repo));
        Assert.Equal(
            ["return 4", "update-and-push 1", "merge 1", "return 1", "refresh", "update-and-push 2", "merge 2", "return 2", "refresh", "update-and-push 3", "merge 3", "return 3", "refresh", "return 5"],
            steps.Log.Where(l => !l.StartsWith("checks", StringComparison.Ordinal)));
        Assert.All(steps.Repos.Values, r => Assert.Equal("main", r.BranchName));
        Assert.Contains("Every repository is back on its default branch", result.Summary);
        Assert.Contains("Back on the default branch", result.Targets.Single(t => t.Target == "example-core").Message);
    }

    [Fact]
    public async Task In_the_Workspace_context_a_merged_repository_that_is_not_safe_to_return_stops_its_dependents()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.NotSafeToReturn[1] = "2 files with uncommitted changes";

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        Assert.DoesNotContain("update-and-push 2", steps.Log.Where(l => !l.StartsWith("checks", StringComparison.Ordinal)));
        var core = result.Targets.Single(t => t.Target == "example-core");
        Assert.Equal(OperationOutcomeStatus.Blocked, core.Status);
        Assert.Contains("uncommitted changes", core.Message);
        Assert.Equal("feature-one", steps.Repos[1].BranchName);
    }

    [Fact]
    public async Task A_return_after_a_wave_that_GitHub_did_not_answer_for_stops_the_run_and_is_not_tried_again()
    {
        const string noAnswer = "Could not refresh pull request state. Return to default was aborted.";
        var (sync, returns) = GrayMoon.App.Tests.Mcp.McpFake<IWorkspaceSyncOperations>.Create(new()
        {
            ["ReturnToDefaultBatchAsync"] = args => Task.FromResult(new UnattendedReturnToDefaultBatchResult(
                [.. ((IReadOnlyList<int>)args[2]!).Select(id => new UnattendedReturnToDefaultRepositoryResult(
                    id, false, noAnswer, UnattendedReturnFailureStage.PullRequestRefresh, false, false))], false, true, null)),
        });
        var steps = new FakeSteps { IsFeature = false, RealReturn = new MergeSteps(null!, null!, null!, sync, null!, null!, null!) };

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        Assert.Equal(["ReturnToDefaultBatchAsync"], returns.Calls);
        var core = result.Targets.Single(t => t.Target == "example-core");
        Assert.Equal(OperationOutcomeStatus.Blocked, core.Status);
        Assert.Contains(noAnswer, core.Message);
        Assert.Contains("Nothing more is merged", result.Summary);
    }

    [Fact]
    public async Task In_the_Workspace_context_a_repository_that_is_not_safe_to_return_at_the_end_stays_and_is_reported()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.AddUnchanged(4, "example-docs", 4);
        steps.NotSafeToReturn[4] = "the branch has no upstream, so its commits may exist only here";

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([1, 2, 3], steps.Merges.Select(m => m.Repo));
        Assert.Equal(OperationOutcomeStatus.Blocked, result.Targets.Single(t => t.Target == "example-docs").Status);
        Assert.Equal(Branch, steps.Repos[4].BranchName);
        Assert.Contains("example-docs", result.Summary);
    }

    [Fact]
    public async Task In_the_Workspace_context_a_repository_of_the_level_without_a_pull_request_that_cannot_return_stops_the_run_before_its_level_updates()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.AddUnchanged(4, "example-docs", 1);
        steps.NotSafeToReturn[4] = "the branch has no upstream, so its commits may exist only here";

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Merges);
        Assert.Equal(["return 4"], steps.Log);
        Assert.Equal(Branch, steps.Repos[4].BranchName);
        Assert.Equal(OperationOutcomeStatus.Blocked, result.Targets.Single(t => t.Target == "example-docs").Status);
        Assert.Contains("example-docs", result.Summary);
    }

    [Fact]
    public async Task Without_Return_to_Default_one_level_merges_and_nothing_returns()
    {
        var steps = new FakeSteps { IsFeature = false };

        var result = await Engine(steps).RunAsync(Run(maxWaves: 1, returnToDefault: false), null, CancellationToken.None);

        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        Assert.DoesNotContain(steps.Log, l => l.StartsWith("return", StringComparison.Ordinal));
        Assert.Equal(Branch, steps.Repos[1].BranchName);
    }

    [Fact]
    public async Task Without_Return_to_Default_a_run_of_more_than_one_level_merges_nothing()
    {
        var steps = new FakeSteps { IsFeature = false };

        var result = await Engine(steps).RunAsync(Run(returnToDefault: false), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Merges);
        Assert.Contains("only one level", result.Summary);
    }

    [Fact]
    public async Task In_a_Feature_nothing_returns_to_default()
    {
        var steps = new FakeSteps();
        steps.AddUnchanged(4, "example-docs", 1);

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.DoesNotContain(steps.Log, l => l.StartsWith("return", StringComparison.Ordinal));
    }

    /// <summary>
    /// Regression (issue 2, 2026-12-17): a level 1 repository still on the branch with no pull request and no commits
    /// of its own stayed there while level 2's Update and Push ran, so level 2 could pin its branch version; it
    /// returned only at the very end. In the main checkouts it now returns before the Update and Push of level 2.
    /// </summary>
    [Fact]
    public async Task In_the_Workspace_context_a_lower_level_without_a_pull_request_returns_before_the_next_levels_Update_and_Push()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.AddUnchanged(1, "example-core", 1);

        var result = await Engine(steps).RunAsync(Run(repositoryIds: [2, 3]), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Empty(steps.BelowStillOnBranch[2]);
        var log = steps.Log.Where(l => !l.StartsWith("checks", StringComparison.Ordinal)).ToList();
        Assert.True(log.IndexOf("return 1") >= 0 && log.IndexOf("return 1") < log.IndexOf("update-and-push 2"), string.Join(" | ", log));
        Assert.Equal("main", steps.Repos[1].BranchName);
        Assert.Equal([2, 3], steps.Merges.Select(m => m.Repo));
    }

    /// <summary>
    /// Regression (issue 2, 2026-12-17): with no open pull request at all the plan said "nothing to merge" and the
    /// branch-only repositories were left behind. The plan now returns them, lowest level first.
    /// </summary>
    [Fact]
    public async Task In_the_Workspace_context_without_pull_requests_the_plan_returns_the_branch_lowest_level_first()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.Repos.Clear();
        steps.AddUnchanged(2, "example-api", 2);
        steps.AddUnchanged(1, "example-core", 1);

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);
        var result = await Engine(steps).RunAsync(Run(repositoryIds: []), null, CancellationToken.None);

        Assert.True(plan.CanRun);
        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal(["return 1", "return 2"], steps.Log);
        Assert.All(steps.Repos.Values, r => Assert.Equal("main", r.BranchName));
        Assert.Empty(steps.Merges);
    }

    [Fact]
    public async Task In_the_Workspace_context_without_pull_requests_commits_on_the_branch_still_need_a_pull_request()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.Repos.Clear();
        steps.AddUnchanged(1, "example-core", 1);
        steps.AddUnchanged(2, "example-api", 2);
        steps.Repos[2] = steps.Repos[2] with { AheadOfDefault = 3 };

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);
        var result = await Engine(steps).RunAsync(Run(repositoryIds: []), null, CancellationToken.None);

        Assert.False(plan.CanRun);
        Assert.Equal(MergeTargetState.NeedsPullRequest, plan.Targets.Single(t => t.RepositoryId == 2).State);
        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Log);
    }

    [Fact]
    public async Task In_a_Feature_a_lower_level_without_a_pull_request_stays_on_the_branch()
    {
        var steps = new FakeSteps();
        steps.AddUnchanged(1, "example-core", 1);

        var result = await Engine(steps).RunAsync(Run(repositoryIds: [2, 3]), null, CancellationToken.None);
        var withoutPullRequests = new FakeSteps();
        withoutPullRequests.Repos.Clear();
        withoutPullRequests.AddUnchanged(1, "example-core", 1);
        var plan = await Engine(withoutPullRequests).PlanAsync(WorkspaceId, Feature, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.DoesNotContain(steps.Log, l => l.StartsWith("return", StringComparison.Ordinal));
        Assert.Equal(Branch, steps.Repos[1].BranchName);
        Assert.False(plan.CanRun);
    }

    /// <summary>
    /// Regression (Edx1, 2026-12-15): the run merged as soon as GitHub said "clean", which a pull request without
    /// required checks is while its CI still runs, and waited out a red CI. Every pull request of a level now needs its
    /// CI green before any of the level merges; a red one stops the merge run with nothing of the level merged.
    /// </summary>
    [Fact]
    public async Task A_failed_CI_stops_the_merge_before_anything_of_its_level_merges()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.Repos[4] = new(4, "example-cli", 2, false, FakeSteps.Sha('d'), true, 0, 14, "open", false, Branch, "main", 1);
        steps.LiveHeads[4] = FakeSteps.Sha('d');
        steps.Checks[4] = new([MergeChecksState.Failed]);

        var result = await Engine(steps).RunAsync(Run(repositoryIds: [1, 2, 3, 4]), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        Assert.Contains("CI failed", result.Targets.Single(t => t.Target == "example-cli").Message);
        Assert.Contains("Nothing of the level was merged", result.Summary);
    }

    [Fact]
    public async Task Running_CI_is_waited_for_and_the_level_merges_when_it_is_green()
    {
        var steps = new FakeSteps();
        steps.Checks[1] = new([MergeChecksState.NotStarted, MergeChecksState.Pending, MergeChecksState.Passed]);
        var clock = new ManualClock();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance,
            new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30)));

        var run = engine.RunAsync(Run(maxWaves: 1), null, CancellationToken.None);
        while (!run.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            await Task.WhenAny(run, Task.Delay(10));
        }

        await run;
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        Assert.Equal(["checks 1 NotStarted", "checks 1 Pending", "checks 1 Passed", "merge 1"], steps.Log.Where(l => l.StartsWith("checks", StringComparison.Ordinal) || l.StartsWith("merge", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Regression (issue 4, 2026-12-17): each pull request's CI wait replaced the previous one's progress line
    /// ("Repo: waiting for CI on 349476359197 (0 passed, 0 failed, 1 running)"). The level now reports one structured
    /// record: its stage, a checks wait, and a row per pull request updated in place, with no commit id in the text.
    /// </summary>
    [Fact]
    public async Task A_level_waiting_for_CI_reports_one_row_per_pull_request_and_no_commit_id_in_the_message()
    {
        var steps = new FakeSteps();
        steps.Repos[4] = new(4, "example-cli", 1, false, FakeSteps.Sha('d'), true, 0, 14, "open", false, Branch, "main", 1);
        steps.LiveHeads[4] = FakeSteps.Sha('d');
        steps.Checks[1] = new([MergeChecksState.Pending, MergeChecksState.Passed]);
        var reports = new List<OperationProgress>();
        var clock = new ManualClock();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance,
            new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30)));

        var run = engine.RunAsync(Run(maxWaves: 1, repositoryIds: [1, 2, 3, 4]), new SynchronousOperationProgress(reports.Add), CancellationToken.None);
        while (!run.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            await Task.WhenAny(run, Task.Delay(10));
        }

        await run;
        Assert.Equal([1, 4], steps.Merges.Select(m => m.Repo).Order());
        var checkReports = reports.Where(r => r.Wait is not null).ToList();
        Assert.NotEmpty(checkReports);
        Assert.All(checkReports, r =>
        {
            Assert.Equal(OperationStage.Level(1, 3), r.Stage);
            Assert.Equal(2, r.Repositories!.Count);
        });
        var waiting = checkReports.First(r => r.Repositories!.Any(row => row.Running > 0));
        Assert.Equal(["example-cli", "example-core"], waiting.Repositories!.Select(row => row.Name).Order());
        Assert.Contains(checkReports, r => r.Repositories!.All(row => row.Phase == OperationRepositoryPhase.Merged));
        Assert.DoesNotContain(reports, r => r.Message.Contains(FakeSteps.Sha('a')[..12], StringComparison.Ordinal));
    }

    /// <summary>
    /// Regression (GrayMoon Workspace, 2026-12-22): the Agents tile said "CI 0 of 2 done" for two pull requests of which
    /// only one had CI. The one without check runs was ready, but its row stayed "waiting for CI" and was counted, so the
    /// count could never be complete. It also said "Level 1 of 1" in a Workspace that has no dependency levels.
    /// </summary>
    [Theory]
    [InlineData(MergeChecksState.NoChecks)]
    [InlineData(MergeChecksState.NotGated)]
    public async Task A_CI_wait_counts_only_pull_requests_with_CI_and_names_no_level_without_dependency_levels(MergeChecksState withoutCi)
    {
        var steps = new FakeSteps { UsesDependencyLevels = false };
        foreach (var id in steps.Repos.Keys.ToList())
            steps.Repos[id] = steps.Repos[id] with { Level = null };
        steps.Checks[1] = new([MergeChecksState.Pending, MergeChecksState.Pending, MergeChecksState.Passed]);
        steps.Checks[2] = new([withoutCi]);
        steps.Checks[3] = new([withoutCi]);
        var reports = new List<OperationProgress>();
        var clock = new ManualClock();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance,
            new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30)));

        var result = await DriveAsync(engine.RunAsync(Run(), new SynchronousOperationProgress(reports.Add), CancellationToken.None), clock);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal([1, 2, 3], steps.Merges.Select(m => m.Repo).Order());
        var waits = reports.Where(r => r.Wait is not null).ToList();
        Assert.NotEmpty(waits);
        Assert.All(waits, r => Assert.Null(r.Stage));
        // Every pull request keeps its row; only the one with CI is counted.
        Assert.All(waits, r => Assert.Equal(3, r.Repositories!.Count));
        Assert.Contains(waits, r => r.Wait is { Found: 0, Needed: 1 } && r.Repositories!.Any(row => row.Running > 0));
        Assert.Contains(waits, r => r.Wait is { Found: 1, Needed: 1 });
    }

    /// <summary>Moves the clock exactly to each next armed timer until the run ends, so no poll is skipped or late.</summary>
    private static async Task<T> DriveAsync<T>(Task<T> run, ManualClock clock)
    {
        var limit = DateTime.UtcNow.AddSeconds(30);
        while (!run.IsCompleted && DateTime.UtcNow < limit)
        {
            if (clock.NextTimerDelay is { } next)
                clock.Advance(next < TimeSpan.Zero ? TimeSpan.Zero : next);
            await Task.WhenAny(run, Task.Delay(5));
        }

        return await run;
    }

    /// <summary>
    /// Regression (merge CI progress, 2026-12-17): the run waited for a level's pull requests one after another, so a
    /// second pull request was not read until the first was green. Every pull request of the level is now read in each
    /// poll, and the CI report carries the level's one deadline so a reader shows the time left.
    /// </summary>
    [Fact]
    public async Task The_pull_requests_of_a_level_are_polled_together_and_the_report_carries_the_level_deadline()
    {
        var steps = new FakeSteps();
        steps.Repos[4] = new(4, "example-cli", 1, false, FakeSteps.Sha('d'), true, 0, 14, "open", false, Branch, "main", 1);
        steps.LiveHeads[4] = FakeSteps.Sha('d');
        steps.Checks[1] = new([MergeChecksState.Pending, MergeChecksState.Pending, MergeChecksState.Passed]);
        steps.Checks[4] = new([MergeChecksState.Pending, MergeChecksState.Pending, MergeChecksState.Passed]);
        var reports = new List<OperationProgress>();
        var clock = new ManualClock();
        var start = clock.GetUtcNow();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance,
            new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30)));

        var result = await DriveAsync(engine.RunAsync(Run(maxWaves: 1, repositoryIds: [1, 2, 3, 4]), new SynchronousOperationProgress(reports.Add), CancellationToken.None), clock);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Targets.Single(t => t.Target == "example-cli").Status);
        var checks = steps.Log.Where(l => l.StartsWith("checks", StringComparison.Ordinal)).ToList();
        Assert.Equal(6, checks.Count);
        // Each poll reads both pull requests before it sleeps.
        for (var poll = 0; poll < 3; poll++)
            Assert.Equal(["checks 1", "checks 4"], checks.Skip(poll * 2).Take(2).Select(l => l[..8]).Order());
        Assert.Equal(start + TimeSpan.FromSeconds(30), clock.GetUtcNow());
        var waits = reports.Where(r => r.Wait is not null).ToList();
        Assert.NotEmpty(waits);
        Assert.All(waits, r => Assert.Equal(start + TimeSpan.FromMinutes(30), r.Wait!.Deadline));
    }

    /// <summary>
    /// Regression (merge CI progress, 2026-12-17): each pull request had its own readiness timeout, started when the one
    /// before it was ready, so a level of two could wait almost twice the timeout. The level now has one deadline.
    /// </summary>
    [Fact]
    public async Task A_level_times_out_at_one_deadline_not_one_per_pull_request()
    {
        var steps = new FakeSteps();
        steps.Repos[4] = new(4, "example-cli", 1, false, FakeSteps.Sha('d'), true, 0, 14, "open", false, Branch, "main", 1);
        steps.LiveHeads[4] = FakeSteps.Sha('d');
        // example-cli is read first and turns green just before the deadline; example-core never does.
        steps.Checks[4] = new([MergeChecksState.Pending, MergeChecksState.Pending, MergeChecksState.Pending, MergeChecksState.Passed]);
        steps.Checks[1] = new([MergeChecksState.Pending]);
        var clock = new ManualClock();
        var start = clock.GetUtcNow();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance,
            new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1)));

        var result = await DriveAsync(engine.RunAsync(Run(maxWaves: 1, repositoryIds: [1, 2, 3, 4]), null, CancellationToken.None), clock);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Merges);
        Assert.Equal(start + TimeSpan.FromMinutes(1), clock.GetUtcNow());
        // The reason is what the checks said last, which names a workflow run that never finishes.
        Assert.Contains("not ready after 1 minutes: waiting for CI (0 passed, 0 failed, 1 running)", result.Targets.Single(t => t.Target == "example-core").Message);
        Assert.Contains("Nothing of the level was merged", result.Summary);
    }

    [Fact]
    public async Task Checks_GitHub_did_not_answer_for_are_read_again_and_the_level_merges_when_they_passed()
    {
        var steps = new FakeSteps();
        steps.Checks[1] = new([null, MergeChecksState.Passed]);
        var clock = new ManualClock();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance,
            new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1)));

        await DriveAsync(engine.RunAsync(Run(maxWaves: 1), null, CancellationToken.None), clock);

        Assert.Equal(["checks 1 unknown", "checks 1 Passed", "merge 1"], steps.Log.Where(l => l.StartsWith("checks", StringComparison.Ordinal) || l.StartsWith("merge", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Checks_GitHub_never_answers_for_block_the_level_at_its_deadline()
    {
        var steps = new FakeSteps();
        steps.Checks[1] = new([(MergeChecksState?)null]);
        var clock = new ManualClock();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance,
            new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1)));

        var result = await DriveAsync(engine.RunAsync(Run(maxWaves: 1), null, CancellationToken.None), clock);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Merges);
        Assert.Contains("GitHub did not answer for the checks", result.Targets.Single(t => t.Target == "example-core").Message);
    }

    /// <summary>A required review makes GitHub report "blocked", but the person's token may override it: the merge is tried.</summary>
    [Fact]
    public async Task A_pull_request_blocked_by_a_review_is_tried_and_merges_when_GitHub_allows_it()
    {
        var steps = new FakeSteps();
        steps.MergeableStates[1] = "blocked";

        var result = await Engine(steps).RunAsync(Run(maxWaves: 1), null, CancellationToken.None);

        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Targets.Single().Status);
    }

    [Fact]
    public async Task A_merge_GitHub_refuses_stops_the_whole_merge_at_once()
    {
        var steps = new FakeSteps();
        steps.Repos[4] = new(4, "example-tools", 1, false, FakeSteps.Sha('d'), true, 0, 14, "open", false, Branch, "main", 1);
        steps.LiveHeads[4] = FakeSteps.Sha('d');
        steps.MergeableStates[1] = "blocked";
        steps.MergeRefusals[1] = "At least 1 approving review is required by reviewers with write access.";

        var result = await Engine(steps).RunAsync(Run(repositoryIds: [1, 2, 3, 4]), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
        Assert.Contains("approving review is required", result.Summary);
        // Regression: GitHub's own full stop was followed by another one.
        Assert.DoesNotContain("..", result.Summary);
        Assert.DoesNotContain(steps.Log, l => l is "merge 4" or "update-and-push 2");
        Assert.Equal(OperationOutcomeStatus.Failed, result.Targets.Single(t => t.Target == "example-core").Status);
    }

    /// <summary>
    /// Regression (session report 2026-12-18, section 2): a repository that forbids the method was found only by its own
    /// merge, after others of the level had merged. The methods are read again before the level's first merge.
    /// </summary>
    [Fact]
    public async Task A_method_forbidden_since_the_plan_merges_nothing_of_the_level()
    {
        var steps = new FakeSteps();
        steps.Repos[4] = new(4, "example-tools", 1, false, FakeSteps.Sha('d'), true, 0, 14, "open", false, Branch, "main", 1);
        steps.LiveHeads[4] = FakeSteps.Sha('d');
        steps.AllowedMethods[4] = TestMergeMethods.Only(MergeMethod.Merge);

        var result = await Engine(steps).RunAsync(Run(repositoryIds: [1, 2, 3, 4]), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Empty(steps.Merges);
        Assert.Contains("example-tools: MergeMethodNotAllowed: squash is not allowed; allowed: merge.", result.Summary);
        Assert.Contains("Nothing of the level was merged", result.Summary);
    }

    [Fact]
    public async Task Methods_GitHub_never_answers_for_merge_nothing_at_the_deadline()
    {
        var steps = new FakeSteps { NoMethodAnswer = int.MaxValue };

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Blocked, result.Status);
        Assert.Contains("did not answer which merge methods", result.Summary);
        Assert.Empty(steps.Merges);
    }

    /// <summary>One read GitHub did not answer is "not yet", never a refusal of the level.</summary>
    [Fact]
    public async Task A_method_read_without_an_answer_is_asked_again()
    {
        var steps = new FakeSteps { NoMethodAnswer = 2 };
        var clock = new ManualClock();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance, new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30)));

        var run = engine.RunAsync(Run(maxWaves: 1), null, CancellationToken.None);
        while (!run.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            await Task.WhenAny(run, Task.Delay(10));
        }

        await run;
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
    }

    [Fact]
    public async Task Each_repository_merges_with_its_own_method()
    {
        var steps = new FakeSteps();
        steps.AllowedMethods[2] = TestMergeMethods.Only(MergeMethod.Merge);
        var methods = new Dictionary<int, MergeMethod> { [1] = MergeMethod.Squash, [2] = MergeMethod.Merge, [3] = MergeMethod.Squash };

        var result = await Engine(steps).RunAsync(Run() with { Methods = methods }, null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal([(1, MergeMethod.Squash), (2, MergeMethod.Merge), (3, MergeMethod.Squash)], steps.MergedWith);
    }

    [Fact]
    public async Task A_method_plan_takes_each_default_and_names_what_is_forbidden_unanswered_or_unread()
    {
        var steps = new FakeSteps();
        steps.AllowedMethods[2] = new([MergeMethod.Merge], MergeMethod.Merge, RulesRead: false);
        MergeMethodTarget[] targets = [new(1, "example-core", 11, null), new(2, "example-api", 12, null)];

        var defaults = await Engine(steps).PlanMethodsAsync(WorkspaceId, targets, null, CancellationToken.None);
        var squash = await Engine(steps).PlanMethodsAsync(WorkspaceId, targets, MergeMethod.Squash, CancellationToken.None);
        steps.NoMethodAnswer = 1;
        var unanswered = await Engine(steps).PlanMethodsAsync(WorkspaceId, targets, null, CancellationToken.None);

        Assert.Equal((MergeMethod.Squash, MergeMethod.Merge), (defaults.Methods[1], defaults.Methods[2]));
        Assert.Equal(["example-api"], defaults.RulesUnread);
        Assert.Empty(defaults.NotAllowed);
        Assert.Equal("example-api", Assert.Single(squash.NotAllowed).RepositoryName);
        Assert.Equal(["example-core", "example-api"], unanswered.Unknown);
        Assert.Empty(unanswered.Methods);
    }

    [Fact]
    public async Task A_pending_state_is_waited_for_on_the_clock_and_then_merged()
    {
        var steps = new PendingThenCleanSteps();
        var clock = new ManualClock();
        var engine = new WorkspaceMergeOperations(steps, clock, NullLogger<WorkspaceMergeOperations>.Instance,
            new MergeTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30)));

        var run = engine.RunAsync(new MergeRun(WorkspaceId, Feature, new HashSet<int> { 1 }, TestMergeMethods.Methods([1], MergeMethod.Merge), 10, true, _ => Task.FromResult<string?>(null)), null, CancellationToken.None);
        await steps.FirstRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(steps.Merges);
        steps.Clean = true;
        while (!run.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            await Task.WhenAny(run, Task.Delay(10));
        }

        Assert.Equal(OperationOutcomeStatus.Succeeded, (await run).Status);
        Assert.Equal([1], steps.Merges.Select(m => m.Repo));
    }

    private sealed class PendingThenCleanSteps : IMergeSteps
    {
        private readonly FakeSteps _inner = new();
        public TaskCompletionSource FirstRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Clean;
        public List<(int Repo, string Head)> Merges => _inner.Merges;

        public Task<MergeContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            _inner.LoadAsync(workspaceId, contextId, cancellationToken);

        public Task<MergePullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken)
        {
            FirstRead.TrySetResult();
            return Task.FromResult<MergePullRequestLive?>(new(_inner.LiveHeads[repositoryId], Clean ? true : null, Clean ? "clean" : "blocked"));
        }

        public Task<MergeChecks?> ReadChecksAsync(int workspaceId, int repositoryId, int number, string headSha, string? branch, CancellationToken cancellationToken) =>
            _inner.ReadChecksAsync(workspaceId, repositoryId, number, headSha, branch, cancellationToken);

        public Task<IReadOnlyDictionary<int, MergeMethodOptions>> ReadMergeMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken) =>
            _inner.ReadMergeMethodsAsync(workspaceId, requests, cancellationToken);

        public Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken) =>
            _inner.MergeAsync(workspaceId, contextId, repositoryId, number, method, expectedHead, cancellationToken);

        public Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken) =>
            _inner.RefreshAfterMergeAsync(workspaceId, contextId, mergedRepositoryIds, cancellationToken);

        public Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, int maxLevel, IProgress<OperationProgress>? progress, CancellationToken cancellationToken) =>
            _inner.UpdateAndPushAsync(workspaceId, contextId, maxLevel, progress, cancellationToken);

        public Task<MergeReturnResult> ReturnToDefaultAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken) =>
            _inner.ReturnToDefaultAsync(workspaceId, contextId, repositoryIds, progress, cancellationToken);
    }
}

/// <summary>The merge authorization: one run, for one grant and Feature, bounded in time, decided only by a person.</summary>
public sealed class MergeAuthorizationStoreTests : IAsyncLifetime
{
    private static readonly WorkspaceFeatureContextId Feature = new(21);
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"graymoon-merge-{Guid.NewGuid():N}.db");
    private readonly ManualClock _clock = new();
    private ServiceProvider _provider = null!;
    private IDbContextFactory<AppDbContext> _factory = null!;
    private OperationHoldStore _holds = null!;
    private MergeAuthorizationStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite($"Data Source={_path}"));
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.CreateSchemaAsync();
        _holds = new OperationHoldStore(_factory, _clock, NullLogger<OperationHoldStore>.Instance);
        _store = new MergeAuthorizationStore(_factory, _holds, _clock);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(file))
                File.Delete(file);
        }
    }

    private Task<MergeAuthorization> RequestAsync(int grant = 1) =>
        _store.RequestAsync(grant, 3, Feature, [5, 4], null, new Dictionary<int, MergeMethod> { [4] = MergeMethod.Squash, [5] = MergeMethod.Merge }, 10, true,
            ["4|example-core|head|aaaa", "5|example-web|head|bbbb"], "Merge feature-one");

    [Fact]
    public async Task An_approved_authorization_starts_one_run_for_its_own_grant_and_Feature_only()
    {
        var authorization = await RequestAsync();
        Assert.Equal(MergeStartResult.Pending, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
        Assert.True(await _store.ApproveAsync(authorization.AuthorizationId));

        Assert.Equal(MergeStartResult.NotFound, await _store.TryStartAsync(authorization.AuthorizationId, 2, 3, Feature.Value));
        Assert.Equal(MergeStartResult.NotFound, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, 22));
        Assert.Equal(MergeStartResult.Started, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
        Assert.Equal(MergeStartResult.Used, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
        Assert.Null(await _store.CheckActiveAsync(authorization.AuthorizationId));

        await _store.CloseAsync(authorization.AuthorizationId);
        Assert.NotNull(await _store.CheckActiveAsync(authorization.AuthorizationId));
        Assert.Equal(MergeStartResult.Used, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
        Assert.Equal(new HashSet<int> { 4, 5 }, (await _store.GetAsync(authorization.AuthorizationId))!.RepositoryIds);
    }

    [Fact]
    public async Task A_revoked_or_expired_authorization_stops_further_merges()
    {
        var revoked = await RequestAsync();
        await _store.ApproveAsync(revoked.AuthorizationId);
        await _store.TryStartAsync(revoked.AuthorizationId, 1, 3, Feature.Value);
        Assert.True(await _store.RevokeAsync(revoked.AuthorizationId));
        Assert.Contains("revoked", await _store.CheckActiveAsync(revoked.AuthorizationId));

        var lapsed = await RequestAsync();
        _clock.Advance(MergeAuthorizationStore.RequestLifetime);
        Assert.False(await _store.ApproveAsync(lapsed.AuthorizationId));

        var running = await RequestAsync();
        await _store.ApproveAsync(running.AuthorizationId);
        await _store.TryStartAsync(running.AuthorizationId, 1, 3, Feature.Value);
        _clock.Advance(MergeAuthorizationStore.RunLifetime);
        Assert.Contains("expired", await _store.CheckActiveAsync(running.AuthorizationId));
    }

    [Fact]
    public async Task A_denial_holds_AI_work_in_the_Feature()
    {
        var authorization = await RequestAsync();

        Assert.True(await _store.DenyAsync(authorization.AuthorizationId, "user_ui"));

        Assert.Equal(OperationHoldReason.ApprovalDenied, _holds.FindHolding(OperationScope.Context(3, Feature))?.Reason);
        Assert.False(await _store.ApproveAsync(authorization.AuthorizationId));
        Assert.Equal(MergeStartResult.Denied, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
    }

    [Fact]
    public async Task The_plan_and_the_methods_the_person_approved_are_stored()
    {
        var stored = await _store.GetAsync((await RequestAsync()).AuthorizationId);

        Assert.Equal(["4|example-core|head|aaaa", "5|example-web|head|bbbb"], stored!.PlanLines);
        Assert.Equal((MergeMethod.Squash, MergeMethod.Merge), (stored.Methods[4], stored.Methods[5]));
    }

    /// <summary>A request made before the update stays as it is; the two new columns are null on it.</summary>
    [Fact]
    public async Task Migration_35_adds_the_plan_columns_keeps_the_rows_and_is_idempotent()
    {
        var before = await RequestAsync();
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE MergeAuthorizations DROP COLUMN PlanLines; ALTER TABLE MergeAuthorizations DROP COLUMN Methods; PRAGMA user_version = 34;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, _clock, _ => Task.FromResult(true));
        await Migrations.MigrateMergeAuthorizationPlanAsync(db);

        var kept = await db.MergeAuthorizations.AsNoTracking().SingleAsync();
        Assert.Equal(before.AuthorizationId, kept.AuthorizationId);
        Assert.Null(kept.PlanLines);
        Assert.Null(kept.Methods);
        Assert.Contains(Migrations.StrictSteps, s => s.Version == 35);
    }

    [Fact]
    public async Task Migration_30_adds_the_table_to_a_version_29_database_and_is_idempotent()
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE MergeAuthorizations; PRAGMA user_version = 29;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, _clock, _ => Task.FromResult(true));
        await Migrations.MigrateMergeAuthorizationsAsync(db);

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'MergeAuthorizations'";
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        Assert.Contains(Migrations.StrictSteps, s => s.Version == 30);
    }
}

/// <summary>The merge run's Update and Push step: one level, and never a dependency commit on a default branch.</summary>
public sealed class MergeStepsUpdateAndPushTests
{
    private static readonly WorkspaceFeatureContextId Workspace = new(85);

    private sealed class FakeUpdateAndPush(IReadOnlyList<UpdateAndPushDefaultBranchTarget> targets) : IWorkspaceUpdateAndPushOperations
    {
        public List<StartUpdateAndPush> Started { get; } = [];
        public int? ReviewedLevel { get; private set; }

        public Task<UpdateAndPushExecutionResult> ExecuteAsync(UpdateAndPushCommand command, UpdateAndPushObserver? observer, CancellationToken cancellationToken)
        {
            Started.Add((StartUpdateAndPush)command);
            return Task.FromResult(new UpdateAndPushExecutionResult("run", command.WorkspaceId, command.ContextId, UpdateAndPushStatus.Completed, "Pushed."));
        }

        public Task<IReadOnlyList<UpdateAndPushDefaultBranchTarget>> GetDefaultBranchTargetsAsync(int workspaceId, WorkspaceFeatureContextId contextId, int? maxLevel, CancellationToken cancellationToken) =>
            Task.FromResult(targets);

        public Task<UpdateAndPushDefaultBranchReview> GetDefaultBranchReviewAsync(int workspaceId, WorkspaceFeatureContextId contextId, int? maxLevel, CancellationToken cancellationToken)
        {
            ReviewedLevel = maxLevel;
            return Task.FromResult(new UpdateAndPushDefaultBranchReview(targets, new HashSet<int> { 7 }));
        }
    }

    private static MergeSteps Steps(IWorkspaceUpdateAndPushOperations updateAndPush) => new(null!, null!, null!, null!, updateAndPush, null!, null!);

    /// <summary>
    /// Regression (2026-12-15): the AI merge returned repositories with its own rules: it never deleted the remote branch
    /// (left behind where GitHub does not delete head branches) and refused a repository whose merge the stored pull
    /// request state did not show yet. It now runs the merge dialog's Return To Default batch, which fetches, refreshes
    /// the pull requests and deletes the remote branch of a merged pull request.
    /// </summary>
    [Fact]
    public async Task The_return_is_the_merge_dialogs_Return_To_Default_batch()
    {
        IReadOnlyList<int>? returned = null;
        var (sync, fake) = GrayMoon.App.Tests.Mcp.McpFake<IWorkspaceSyncOperations>.Create(new()
        {
            ["ReturnToDefaultBatchAsync"] = args =>
            {
                returned = (IReadOnlyList<int>)args[2]!;
                return Task.FromResult(new UnattendedReturnToDefaultBatchResult(
                [
                    new(4, true, null, UnattendedReturnFailureStage.None, true, true),
                    new(5, false, "2 files with uncommitted changes.", UnattendedReturnFailureStage.Eligibility, false, false),
                ], true, true, null));
            },
        });
        var steps = new MergeSteps(null!, null!, null!, sync, null!, null!, null!);

        var result = await steps.ReturnToDefaultAsync(3, new WorkspaceFeatureContextId(9), [4, 5, 6], null, CancellationToken.None);

        Assert.Equal(["ReturnToDefaultBatchAsync"], fake.Calls);
        Assert.Equal([4, 5, 6], returned);
        Assert.Null(result.Error);
        Assert.True(result.Repositories.Single(r => r.RepositoryId == 4).Settled);
        Assert.Contains("uncommitted", result.Repositories.Single(r => r.RepositoryId == 5).Message);
        Assert.False(result.Repositories.Single(r => r.RepositoryId == 6).Settled);
    }

    /// <summary>Regression: the merge run ran Update and Push for every level and without the default-branch review.</summary>
    [Fact]
    public async Task It_updates_and_pushes_only_up_to_the_wave_level_with_the_reviewed_default_branches()
    {
        var updateAndPush = new FakeUpdateAndPush([]);

        var result = await Steps(updateAndPush).UpdateAndPushAsync(14, Workspace, 3, null, CancellationToken.None);

        Assert.Equal(UpdateAndPushStatus.Completed, result.Status);
        Assert.Equal(3, updateAndPush.ReviewedLevel);
        var start = Assert.Single(updateAndPush.Started);
        Assert.Equal(3, start.MaxLevel);
        Assert.Equal(new HashSet<int> { 7 }, start.ReviewedDefaultBranchRepoIds);
    }

    [Fact]
    public async Task A_dependency_commit_on_a_default_branch_is_refused_and_nothing_runs()
    {
        var updateAndPush = new FakeUpdateAndPush([new UpdateAndPushDefaultBranchTarget(7, "Edx1.Tools", "main")]);

        var result = await Steps(updateAndPush).UpdateAndPushAsync(14, Workspace, 2, null, CancellationToken.None);

        Assert.Equal(UpdateAndPushStatus.Rejected, result.Status);
        Assert.Contains("Edx1.Tools (main)", result.Summary);
        Assert.Empty(updateAndPush.Started);
    }
}
