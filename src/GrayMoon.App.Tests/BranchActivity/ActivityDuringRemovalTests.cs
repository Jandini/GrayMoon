using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>Activity of a Feature that is being removed: from the real removal over the stored histories to what the browser waits for.</summary>
public sealed class ActivityDuringRemovalTests
{
    private const string FolderGone = "The repository is not on this computer.";

    [Fact]
    public async Task A_Feature_whose_removal_stops_halfway_opens_in_Activity_while_it_runs_and_afterwards()
    {
        await using var server = await ActivityServer.StartAsync();
        var rig = server.Rig;
        var gone = rig.Ctx.RepositoryId;
        var there = await server.AddRepositoryAsync("web");
        var removed = await server.AddRepositoryAsync("removed");
        var feature = await rig.AddFeatureAsync("feat");
        await using (var db = await rig.OpenDbAsync())
        {
            foreach (var (name, id) in new[] { ("web", there), ("removed", removed) })
            {
                db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
                {
                    WorkspaceFeatureContextId = feature.Value,
                    WorkspaceRepositoryId = await db.WorkspaceRepositories.Where(l => l.RepositoryId == id).Select(l => l.WorkspaceRepositoryId).SingleAsync(),
                    WorktreePath = $@"C:\Users\test\.graymoon\test-ws\features\feat\{name}",
                    BaseCommitSha = "",
                    State = WorkspaceFeatureRepositoryState.Ready,
                });
            }

            await db.SaveChangesAsync();
        }

        rig.Checkout("feat").Coverage = GitHistoryCoverage.Unavailable;
        rig.Checkout("feat").Reason = FolderGone;
        rig.Checkout("feat", "web").Branch = "feat";
        rig.Checkout("feat", "web").Commits = [Rig.Commit("one", "base")];

        // "removed" goes. The two others are in use, which is known only when the test says so.
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, hasUpstream = true, branch = "feat", featureBranchHasUpstream = true });
        rig.Ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        rig.Ctx.WorkerBridge.RespondAsync(WorkerHubMethods.RemoveGitWorktree, async (args, cancellationToken) =>
        {
            if (System.Text.Json.JsonSerializer.Serialize(args).Contains("removed"))
                return new WorkerCommandResponse(true, new { success = true }, null);
            await stop.Task.WaitAsync(cancellationToken);
            return new WorkerCommandResponse(false, new { success = false, failureKind = "PathInUse", errorMessage = "The folder is in use." }, "The folder is in use.");
        });
        await using var scope = rig.Ctx.CreateScope();
        var removal = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RemoveFeatureAsync(
            feature, new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });
        await Wait.UntilAsync(() => States(rig, feature).GetValueOrDefault(removed) == WorkspaceFeatureRepositoryState.Removed);
        Assert.True(rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().IsPaused(feature.Value));

        // Opened for the first time while the removal runs: nothing may be read, and nothing is waited for.
        await rig.OpenAsync(feature);
        var during = await server.ManifestAsync(feature);
        Assert.Equal([(gone, "Stale", null, null), (there, "Stale", null, null)], Of(during));
        Assert.True(Begins(during));
        Assert.Empty(rig.Checkout("feat", "web").Requests);

        stop.SetResult();
        Assert.False((await removal).Success);
        await rig.SettleAsync();
        Assert.Equal(
            [WorkspaceFeatureRepositoryState.Removing, WorkspaceFeatureRepositoryState.Removing, WorkspaceFeatureRepositoryState.Removed],
            new[] { gone, there, removed }.Select(id => States(rig, feature)[id]));
        await AssertAfterwardsAsync();

        // The same for a person who opens it only now.
        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceGitContextBranchHistories.ExecuteDeleteAsync();
        await rig.OpenAsync(feature);
        await AssertAfterwardsAsync();

        async Task AssertAfterwardsAsync()
        {
            var after = await server.ManifestAsync(feature);
            Assert.Equal([(gone, "Stale", "Unavailable", FolderGone), (there, "Ready", "Complete", null)], Of(after));
            Assert.True(Begins(after));
            Assert.Equal(1, after.StepCount);

            using var bridge = ActivatorUtilities.CreateInstance<BranchActivityBridge>(rig.Ctx.Resolve<IServiceProvider>());
            BranchActivityStatus? status = null;
            using var subscription = bridge.Subscribe(work => work(), update =>
            {
                Volatile.Write(ref status, update.Status);
                return Task.CompletedTask;
            });
            bridge.Open(rig.Ctx.WorkspaceId, feature);
            await Wait.UntilAsync(() => Volatile.Read(ref status) is not null);
            Assert.Equal(Of(after), status!.Repositories.Select(r => (r.Id, r.State, r.Coverage, r.Reason)).OrderBy(r => r.Id));
        }
    }

    private static Dictionary<int, WorkspaceFeatureRepositoryState> States(Rig rig, WorkspaceFeatureContextId feature)
    {
        using var db = rig.Ctx.Resolve<IDbContextFactory<Data.AppDbContext>>().CreateDbContext();
        return db.WorkspaceFeatureRepositories.AsNoTracking().Where(r => r.WorkspaceFeatureContextId == feature.Value)
            .Join(db.WorkspaceRepositories, r => r.WorkspaceRepositoryId, l => l.WorkspaceRepositoryId, (r, l) => new { l.RepositoryId, r.State })
            .ToDictionary(r => r.RepositoryId, r => r.State);
    }

    private static IEnumerable<(int Id, string State, string? Coverage, string? Reason)> Of(ActivityManifest manifest) =>
        manifest.Repositories.Select(r => (r.Id, r.State, r.Coverage, r.Reason)).OrderBy(r => r.Id);

    /// <summary>Whether the browser opens the map with these states, or waits for a first history: the real <c>activity-state.js</c>.</summary>
    private static bool Begins(ActivityManifest manifest)
    {
        var states = System.Text.Json.JsonSerializer.Serialize(manifest.Repositories.Select(r => new { state = r.State, coverage = r.Coverage }));
        return PlaybackScripts.Create()
            .Run(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-state.js")))
            .Run($$"""
                var states = {{states}}, data = gmData('g', states.map(function (s, i) { return { id: i + 1, name: 'r' + i, commits: [] }; }));
                states.forEach(function (s, i) { data.manifest.repositories[i].state = s.state; data.manifest.repositories[i].coverage = s.coverage; });
                var start = window.grayMoonActivity.state.begin(window.grayMoonActivity.state.empty(), gmModel(data));
                """)
            .Is("start !== null");
    }
}
