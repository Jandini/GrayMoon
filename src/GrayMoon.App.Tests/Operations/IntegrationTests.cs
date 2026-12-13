using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Integration;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Integration;
using GrayMoon.Application.Operations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Operations;

/// <summary>
/// The integration workflow (step E, plan 4A.2): waves in dependency order under one authorization, every merge at the
/// pushed head with a clean state, no merge after the authorization ends, and a lost reply never sent again.
/// </summary>
public sealed class IntegrationEngineTests
{
    private const int WorkspaceId = 3;
    private static readonly WorkspaceFeatureContextId Feature = new(21);

    private const string Branch = "feature-one";

    /// <summary>A Feature with three repositories in a chain on <see cref="Branch"/>: 1 (level 1) - 2 (level 2) - 3 (level 3).</summary>
    private sealed class FakeSteps : IIntegrationSteps
    {
        public bool IsFeature { get; init; } = true;
        public Dictionary<int, IntegrationRepositoryFacts> Repos { get; } = new()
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

        /// <summary>The Workspace context's return: safe repositories check out main; the others stay as they are.</summary>
        public Task<IntegrationReturnResult> ReturnToDefaultAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add($"return {string.Join(",", repositoryIds.OrderBy(id => id))}");
            var outcomes = new List<IntegrationReturnOutcome>();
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

            return Task.FromResult(new IntegrationReturnResult(null, outcomes));
        }

        public Task<IntegrationContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<IntegrationContextFacts?>(new(IsFeature, Repos.Values.ToList()));

        public Task<IntegrationPullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken) =>
            Task.FromResult<IntegrationPullRequestLive?>(new(LiveHeads[repositoryId], true, "clean"));

        public Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken)
        {
            Merges.Add((repositoryId, expectedHead));
            Log.Add($"merge {repositoryId}");
            if (MergeThrows(repositoryId) is { } ex)
                throw ex;
            if (expectedHead != LiveHeads[repositoryId])
                return Task.FromResult(new MergeResult(false, "Head branch was modified."));
            Repos[repositoryId] = Repos[repositoryId] with { PullRequestMerged = true };
            return Task.FromResult(new MergeResult(true, null));
        }

        public Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken)
        {
            Log.Add("refresh");
            return Task.FromResult<string?>(null);
        }

        /// <summary>The dependents get a dependency commit and are pushed: their pushed head and the provider's head move together.</summary>
        public Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
        {
            Log.Add("update-and-push");
            var mergedLevel = Repos.Values.Where(r => r.PullRequestMerged).Max(r => r.Level ?? 0);
            foreach (var r in Repos.Values.Where(r => !r.PullRequestMerged && r.BranchName != "main" && r.Level > mergedLevel).ToList())
            {
                var moved = Sha((char)(r.HeadCommit![0] + 3));
                Repos[r.RepositoryId] = r with { HeadCommit = moved, AheadOfDefault = (r.AheadOfDefault ?? 0) + 1 };
                LiveHeads[r.RepositoryId] = moved;
            }

            return Task.FromResult(new UpdateAndPushExecutionResult("run", workspaceId, contextId, UpdateAndPushStatus.Completed, "Pushed."));
        }
    }

    private static WorkspaceIntegrationOperations Engine(FakeSteps steps, ManualClock? clock = null) =>
        new(steps, clock ?? new ManualClock(), NullLogger<WorkspaceIntegrationOperations>.Instance, new IntegrationTiming(TimeSpan.FromSeconds(1), TimeSpan.Zero));

    private static IntegrationRun Run(Func<CancellationToken, Task<string?>>? check = null, int maxWaves = 10) =>
        new(WorkspaceId, Feature, new HashSet<int> { 1, 2, 3 }, MergeMethod.Squash, maxWaves, check ?? (_ => Task.FromResult<string?>(null)));

    [Fact]
    public async Task One_authorization_merges_three_waves_in_order_at_each_new_pushed_head()
    {
        var steps = new FakeSteps();
        var checks = 0;

        var result = await Engine(steps).RunAsync(Run(_ => { checks++; return Task.FromResult<string?>(null); }), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal(3, result.Waves);
        Assert.Equal([1, 2, 3], steps.Merges.Select(m => m.Repo));
        // 2 and 3 merged at the heads the Update and Push after the earlier waves produced, never at the reviewed heads.
        Assert.Equal(FakeSteps.Sha('e'), steps.Merges[1].Head);
        Assert.Equal(FakeSteps.Sha('i'), steps.Merges[2].Head);
        Assert.Equal(["merge 1", "refresh", "update-and-push", "merge 2", "refresh", "update-and-push", "merge 3", "refresh"], steps.Log);
        Assert.Equal(3, checks);
    }

    [Fact]
    public async Task No_merge_starts_once_the_authorization_is_no_longer_active()
    {
        var steps = new FakeSteps();
        var active = true;

        var result = await Engine(steps).RunAsync(Run(_ =>
        {
            var answer = active ? null : "A person revoked the integration authorization; nothing more is merged.";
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
    public async Task A_plan_with_commits_that_have_no_pull_request_on_the_integrated_branch_cannot_run()
    {
        var steps = new FakeSteps();
        steps.AddUnchanged(4, "example-client", 2);
        steps.Repos[4] = steps.Repos[4] with { AheadOfDefault = 2 };
        // Commits on another branch, or a branch with nothing beyond main, are not this integration's business.
        steps.Repos[5] = new(5, "example-tools", 1, false, FakeSteps.Sha('t'), true, 0, null, null, false, "spike", "main", 3);
        steps.AddUnchanged(6, "example-docs", 1);

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);

        Assert.False(plan.CanRun);
        var client = plan.Targets.Single(t => t.RepositoryId == 4);
        Assert.Equal(IntegrationTargetState.NeedsPullRequest, client.State);
        Assert.Contains("2 commits", client.Reason);
        Assert.Equal(IntegrationTargetState.NoWork, plan.Targets.Single(t => t.RepositoryId == 5).State);
        Assert.Equal(IntegrationTargetState.NoWork, plan.Targets.Single(t => t.RepositoryId == 6).State);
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
    public async Task In_the_Workspace_context_each_wave_returns_to_default_before_its_dependents_update_and_the_rest_return_at_the_end()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.AddUnchanged(4, "example-docs", 1);

        var plan = await Engine(steps).PlanAsync(WorkspaceId, Feature, CancellationToken.None);
        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.True(plan.IsWorkspaceContext);
        Assert.True(plan.CanRun);
        Assert.Equal(OperationOutcomeStatus.Succeeded, result.Status);
        Assert.Equal([1, 2, 3], steps.Merges.Select(m => m.Repo));
        Assert.Equal(
            ["merge 1", "return 1", "refresh", "update-and-push", "merge 2", "return 2", "refresh", "update-and-push", "merge 3", "return 3", "refresh", "return 4"],
            steps.Log);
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
        Assert.DoesNotContain("update-and-push", steps.Log);
        var core = result.Targets.Single(t => t.Target == "example-core");
        Assert.Equal(OperationOutcomeStatus.Blocked, core.Status);
        Assert.Contains("uncommitted changes", core.Message);
        Assert.Equal("feature-one", steps.Repos[1].BranchName);
    }

    [Fact]
    public async Task In_the_Workspace_context_a_repository_that_is_not_safe_to_return_at_the_end_stays_and_is_reported()
    {
        var steps = new FakeSteps { IsFeature = false };
        steps.AddUnchanged(4, "example-docs", 1);
        steps.NotSafeToReturn[4] = "the branch has no upstream, so its commits may exist only here";

        var result = await Engine(steps).RunAsync(Run(), null, CancellationToken.None);

        Assert.Equal(OperationOutcomeStatus.Partial, result.Status);
        Assert.Equal([1, 2, 3], steps.Merges.Select(m => m.Repo));
        Assert.Equal(OperationOutcomeStatus.Blocked, result.Targets.Single(t => t.Target == "example-docs").Status);
        Assert.Equal(Branch, steps.Repos[4].BranchName);
        Assert.Contains("example-docs", result.Summary);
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

    [Fact]
    public async Task A_pending_state_is_waited_for_on_the_clock_and_then_merged()
    {
        var steps = new PendingThenCleanSteps();
        var clock = new ManualClock();
        var engine = new WorkspaceIntegrationOperations(steps, clock, NullLogger<WorkspaceIntegrationOperations>.Instance,
            new IntegrationTiming(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30)));

        var run = engine.RunAsync(new IntegrationRun(WorkspaceId, Feature, new HashSet<int> { 1 }, MergeMethod.Merge, 10, _ => Task.FromResult<string?>(null)), null, CancellationToken.None);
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

    private sealed class PendingThenCleanSteps : IIntegrationSteps
    {
        private readonly FakeSteps _inner = new();
        public TaskCompletionSource FirstRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Clean;
        public List<(int Repo, string Head)> Merges => _inner.Merges;

        public Task<IntegrationContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            _inner.LoadAsync(workspaceId, contextId, cancellationToken);

        public Task<IntegrationPullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken)
        {
            FirstRead.TrySetResult();
            return Task.FromResult<IntegrationPullRequestLive?>(new(_inner.LiveHeads[repositoryId], Clean ? true : null, Clean ? "clean" : "blocked"));
        }

        public Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken) =>
            _inner.MergeAsync(workspaceId, contextId, repositoryId, number, method, expectedHead, cancellationToken);

        public Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken) =>
            _inner.RefreshAfterMergeAsync(workspaceId, contextId, mergedRepositoryIds, cancellationToken);

        public Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken) =>
            _inner.UpdateAndPushAsync(workspaceId, contextId, progress, cancellationToken);

        public Task<IntegrationReturnResult> ReturnToDefaultAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken) =>
            _inner.ReturnToDefaultAsync(workspaceId, contextId, repositoryIds, progress, cancellationToken);
    }
}

/// <summary>The integration authorization: one run, for one grant and Feature, bounded in time, decided only by a person.</summary>
public sealed class IntegrationAuthorizationStoreTests : IAsyncLifetime
{
    private static readonly WorkspaceFeatureContextId Feature = new(21);
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"graymoon-integration-{Guid.NewGuid():N}.db");
    private readonly ManualClock _clock = new();
    private ServiceProvider _provider = null!;
    private IDbContextFactory<AppDbContext> _factory = null!;
    private OperationHoldStore _holds = null!;
    private IntegrationAuthorizationStore _store = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite($"Data Source={_path}"));
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.CreateSchemaAsync();
        _holds = new OperationHoldStore(_factory, _clock, NullLogger<OperationHoldStore>.Instance);
        _store = new IntegrationAuthorizationStore(_factory, _holds, _clock);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(file))
                File.Delete(file);
        }
    }

    private Task<IntegrationAuthorization> RequestAsync(int grant = 1) =>
        _store.RequestAsync(grant, 3, Feature, [5, 4], MergeMethod.Squash, 10, "plan", "Integrate feature-one");

    [Fact]
    public async Task An_approved_authorization_starts_one_run_for_its_own_grant_and_Feature_only()
    {
        var authorization = await RequestAsync();
        Assert.Equal(IntegrationStartResult.Pending, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
        Assert.True(await _store.ApproveAsync(authorization.AuthorizationId));

        Assert.Equal(IntegrationStartResult.NotFound, await _store.TryStartAsync(authorization.AuthorizationId, 2, 3, Feature.Value));
        Assert.Equal(IntegrationStartResult.NotFound, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, 22));
        Assert.Equal(IntegrationStartResult.Started, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
        Assert.Equal(IntegrationStartResult.Used, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
        Assert.Null(await _store.CheckActiveAsync(authorization.AuthorizationId));

        await _store.CloseAsync(authorization.AuthorizationId);
        Assert.NotNull(await _store.CheckActiveAsync(authorization.AuthorizationId));
        Assert.Equal(IntegrationStartResult.Used, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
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
        _clock.Advance(IntegrationAuthorizationStore.RequestLifetime);
        Assert.False(await _store.ApproveAsync(lapsed.AuthorizationId));

        var running = await RequestAsync();
        await _store.ApproveAsync(running.AuthorizationId);
        await _store.TryStartAsync(running.AuthorizationId, 1, 3, Feature.Value);
        _clock.Advance(IntegrationAuthorizationStore.RunLifetime);
        Assert.Contains("expired", await _store.CheckActiveAsync(running.AuthorizationId));
    }

    [Fact]
    public async Task A_denial_holds_AI_work_in_the_Feature()
    {
        var authorization = await RequestAsync();

        Assert.True(await _store.DenyAsync(authorization.AuthorizationId, "user_ui"));

        Assert.Equal(OperationHoldReason.ApprovalDenied, _holds.FindHolding(OperationScope.Context(3, Feature))?.Reason);
        Assert.False(await _store.ApproveAsync(authorization.AuthorizationId));
        Assert.Equal(IntegrationStartResult.Denied, await _store.TryStartAsync(authorization.AuthorizationId, 1, 3, Feature.Value));
    }

    [Fact]
    public async Task Migration_30_adds_the_table_to_a_version_29_database_and_is_idempotent()
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE IntegrationAuthorizations; PRAGMA user_version = 29;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, _clock, _ => Task.FromResult(true));
        await Migrations.MigrateIntegrationAuthorizationsAsync(db);

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'IntegrationAuthorizations'";
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        Assert.Contains(Migrations.StrictSteps, s => s.Version == 30);
    }
}
