using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.App.Models;
using GrayMoon.App.Tests.Policy.Characterization;
using GrayMoon.Application;
using GrayMoon.Application.WorkspaceManifest;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Policy.Characterization.PolicyHarness;

namespace GrayMoon.App.Tests;

/// <summary>
/// Issue 590, the wiring: Sync and Pull through <see cref="IWorkspaceSyncOperations"/> run the incoming-repository
/// step for the repositories they handled, only in the special Workspace, and sync what the step added.
/// </summary>
public sealed class SyncIncomingRepositoriesTests
{
    [Fact]
    public async Task A_pull_in_the_special_Workspace_runs_the_step_for_the_pulled_repository()
    {
        await using var ctx = await PolicyHarness.CreateAsync();
        ctx.WorkerBridge.Respond("CommitSyncRepository", Pulled());
        var special = await ctx.GetSpecialContextIdAsync();

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>()
            .PullAsync(ctx.WorkspaceId, special, ctx.RepositoryId, null, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        var call = Assert.Single(ctx.Resolve<RecordingIncomingRepositories>().Calls);
        Assert.Equal(ctx.WorkspaceId, call.WorkspaceId);
        Assert.Equal([ctx.RepositoryId], call.Handled);
    }

    [Fact]
    public async Task A_pull_that_failed_does_not_run_the_step()
    {
        await using var ctx = await PolicyHarness.CreateAsync();
        ctx.WorkerBridge.Respond("CommitSyncRepository", data: null, success: false, error: "pull failed");
        var special = await ctx.GetSpecialContextIdAsync();

        await using var scope = ctx.CreateScope();
        var sync = scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>();
        var single = await sync.PullAsync(ctx.WorkspaceId, special, ctx.RepositoryId, null, CancellationToken.None);
        var level = await sync.PullLevelAsync(ctx.WorkspaceId, special, [ctx.RepositoryId], null, CancellationToken.None);

        Assert.False(single.Success);
        Assert.False(level.Success);
        Assert.Empty(ctx.Resolve<RecordingIncomingRepositories>().Calls);
    }

    [Fact]
    public async Task A_pull_in_a_Feature_does_not_run_the_step()
    {
        await using var ctx = await PolicyHarness.CreateAsync();
        ctx.WorkerBridge.Respond("CommitSyncRepository", Pulled());
        var feature = await SeedFeatureAsync(ctx, [new FeatureRepo(ctx.RepositoryId)]);

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>()
            .PullAsync(ctx.WorkspaceId, feature, ctx.RepositoryId, null, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.NotEmpty(Calls(ctx, "CommitSyncRepository"));
        Assert.Empty(ctx.Resolve<RecordingIncomingRepositories>().Calls);
    }

    [Fact]
    public async Task A_repository_the_step_added_is_synced_inside_the_same_pull()
    {
        await using var ctx = await PolicyHarness.CreateAsync();
        var graph = await SeedGraphAsync(ctx);
        ctx.WorkerBridge.Respond("CommitSyncRepository", Pulled());
        ctx.Resolve<RecordingIncomingRepositories>().Result = new IncomingRepositoriesResult
        {
            AddedRepositoryIds = [graph.ConsumerId],
            AddedNames = [ConsumerName],
        };
        var special = await ctx.GetSpecialContextIdAsync();

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>()
            .PullLevelAsync(ctx.WorkspaceId, special, [graph.ProducerId], null, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal([ConsumerName], RepositoryNames(ctx, "SyncRepository"));
        // No canned SyncRepository answer: the clone failed, and the pull says so on that repository's row.
        Assert.True(result.RepoErrors!.ContainsKey(graph.ConsumerId));
        Assert.False(result.RepoErrors.ContainsKey(graph.ProducerId));
    }

    [Fact]
    public async Task A_sync_runs_the_step_for_the_synced_repositories_and_syncs_what_it_added()
    {
        await using var ctx = await PolicyHarness.CreateAsync();
        var graph = await SeedGraphAsync(ctx);
        var recorder = ctx.Resolve<RecordingIncomingRepositories>();
        recorder.Result = new IncomingRepositoriesResult { AddedRepositoryIds = [graph.ConsumerId], AddedNames = [ConsumerName] };
        var special = await ctx.GetSpecialContextIdAsync();

        await using var scope = ctx.CreateScope();
        var infos = await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>().SyncAsync(
            ctx.WorkspaceId, special, [graph.ProducerId], skipDependencyLevelPersistence: true, CancellationToken.None,
            progress: null, (_, _) => { }, (_, _) => { });

        Assert.Equal([graph.ProducerId], Assert.Single(recorder.Calls).Handled);
        Assert.Equal([ProducerName, ConsumerName], RepositoryNames(ctx, "SyncRepository"));
        Assert.Equal([graph.ProducerId, graph.ConsumerId], infos.Keys.Order());
    }

    /// <summary>
    /// Issue 603: while the added repositories are cloned the overlay says "Added x of y repositories...", not the
    /// sync's own "Synchronized x of y" and never a repository name.
    /// </summary>
    [Fact]
    public async Task The_first_sync_of_the_added_repositories_reports_how_many_were_added()
    {
        await using var ctx = await PolicyHarness.CreateAsync();
        var graph = await SeedGraphAsync(ctx);
        var recorder = ctx.Resolve<RecordingIncomingRepositories>();
        recorder.Result = new IncomingRepositoriesResult { AddedRepositoryIds = [graph.ConsumerId], AddedNames = [ConsumerName] };
        var special = await ctx.GetSpecialContextIdAsync();
        var progress = new RecordingOperationProgress();

        await using var scope = ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>().SyncAsync(
            ctx.WorkspaceId, special, [graph.ProducerId], skipDependencyLevelPersistence: true, CancellationToken.None,
            progress, (_, _) => { }, (_, _) => { });

        Assert.Equal(["Synchronized 1 of 1", "Added 1 of 1 repository..."], progress.Messages);
        Assert.DoesNotContain(progress.Messages, m => m.Contains(ConsumerName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_added_count_is_worded_for_one_and_for_many_and_other_reports_pass_through()
    {
        var progress = new RecordingOperationProgress();
        var added = WorkspaceIncomingRepositories.AddedProgress(progress)!;

        added.Report(new OperationProgress("Synchronized 2 of 5", 2, 5));
        added.Report(new OperationProgress("Synchronized 1 of 1", 1, 1));
        added.Report(new OperationProgress("Recomputing"));

        Assert.Equal(["Added 2 of 5 repositories...", "Added 1 of 1 repository...", "Recomputing"], progress.Messages);
        Assert.Null(WorkspaceIncomingRepositories.AddedProgress(null));
    }

    private sealed class RecordingOperationProgress : IProgress<OperationProgress>
    {
        public List<string> Messages { get; } = [];

        public void Report(OperationProgress value)
        {
            lock (Messages)
                Messages.Add(value.Message);
        }
    }

    private static object Pulled() => new
    {
        success = true,
        mergeConflict = false,
        version = "2.0.0",
        branch = "main",
        outgoingCommits = 0,
        incomingCommits = 0,
    };
}

/// <summary>Stands in for the incoming-repository step: records each call and answers with <see cref="Result"/>.</summary>
internal sealed class RecordingIncomingRepositories : IWorkspaceIncomingRepositories
{
    public List<(int WorkspaceId, IReadOnlyCollection<int>? Handled)> Calls { get; } = [];

    public IncomingRepositoriesResult Result { get; set; } = IncomingRepositoriesResult.None;

    public Task<IncomingRepositoriesResult> AddAsync(
        int workspaceId,
        IReadOnlyCollection<int>? handledRepositoryIds = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        lock (Calls)
            Calls.Add((workspaceId, handledRepositoryIds));
        return Task.FromResult(Result);
    }

    public Task<string?> DescribeAsync(int workspaceId, WorkspaceManifestDrift drift, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    /// <summary>The sentence for a caller that adds nothing; null answers as if the definition lists nothing new.</summary>
    public string? Missing { get; set; }

    public Task<string?> DescribeMissingAsync(int workspaceId, IReadOnlyCollection<int> handledRepositoryIds, CancellationToken cancellationToken = default) =>
        Task.FromResult(Missing);
}
