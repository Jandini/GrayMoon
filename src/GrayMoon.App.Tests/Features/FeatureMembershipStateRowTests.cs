using System.Text.Json;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static GrayMoon.App.Tests.Features.FeatureMembershipPathTests;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// A context has a state row only for the repositories it has (R17). Six places create such a row; each is asked here for a
/// repository the Feature does not have. One that is still being added keeps what a sync of its own worktree reports, and
/// nothing counts it.
/// </summary>
public sealed class FeatureMembershipStateRowTests
{
    private const string Commit = "2222222222222222222222222222222222222222";
    private const string AdmittingPath = @"C:\wt\stored";

    private static readonly RepositoryStateSnapshot Snapshot = new() { BranchName = "partial", HeadCommit = Commit, IdentityProbed = true };

    /// <summary>The three writes of the state writer that create a row, with whether the write says it was applied.</summary>
    private static readonly Dictionary<string, Func<WorkspaceRepositoryStateWriter, WorkspaceFeatureContextId, int, int, int, Task<bool>>> Writes = new()
    {
        ["one repository"] = async (writer, feature, workspaceId, repositoryId, _) => (await writer.ApplyAsync(feature, workspaceId, repositoryId, Snapshot)).Applied,
        ["batch"] = async (writer, feature, workspaceId, repositoryId, _) =>
            (await writer.ApplyBatchAsync(feature, workspaceId, [(repositoryId, Snapshot)])).TryGetValue(repositoryId, out var result) && result.Applied,
        ["tags"] = (writer, feature, _, _, linkId) => writer.ApplyTagRefreshAsync(feature, linkId, ["v1.0.0"], "v1.0.0"),
    };

    public static TheoryData<string, WorkspaceFeatureRepositoryState?, bool> WritesByState()
    {
        var data = new TheoryData<string, WorkspaceFeatureRepositoryState?, bool>();
        foreach (var write in Writes.Keys)
        {
            data.Add(write, null, false);
            data.Add(write, WorkspaceFeatureRepositoryState.Removed, false);
            data.Add(write, WorkspaceFeatureRepositoryState.Pending, true);
            data.Add(write, WorkspaceFeatureRepositoryState.Ready, true);
            data.Add(write, WorkspaceFeatureRepositoryState.NeedsRepair, true);
            data.Add(write, WorkspaceFeatureRepositoryState.Removing, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(WritesByState))]
    public async Task A_state_write_stores_a_row_only_for_a_repository_the_Feature_has(string write, WorkspaceFeatureRepositoryState? state, bool isStored)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, repositoryId, linkId) = await SeedPartialFeatureAsync(ctx, scope);
        if (state is { } stored)
            await SetRowAsync(ctx, feature, linkId, stored);

        var applied = await Writes[write](scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>(), feature, ctx.WorkspaceId, repositoryId, linkId);

        Assert.Equal(isStored, applied);
        Assert.Equal(isStored, (await ReadStatesAsync(ctx, feature)).ContainsKey(linkId));
    }

    /// <summary>A batch goes on with the members, and says nothing about the others.</summary>
    [Fact]
    public async Task A_batch_stores_the_members_and_leaves_an_absent_repository_out()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, absentId, _) = await SeedPartialFeatureAsync(ctx, scope);

        var results = await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>()
            .ApplyBatchAsync(feature, ctx.WorkspaceId, [(absentId, Snapshot), (ctx.RepositoryId, Snapshot)]);

        Assert.Equal([ctx.RepositoryId], results.Keys);
        Assert.Equal([ctx.WorkspaceRepositoryId], (await ReadStatesAsync(ctx, feature)).Keys);
    }

    /// <summary>The version of the branch a pull request was merged into: stored on the row of a member, and never the reason for a row.</summary>
    [Fact]
    public async Task WriteMergedVersionsAsync_changes_the_row_of_a_member_and_creates_none()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, admittingId, admittingLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        await SetRowAsync(ctx, feature, admittingLinkId, WorkspaceFeatureRepositoryState.Pending);
        var writer = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>();
        var versions = new Dictionary<int, string> { [ctx.WorkspaceRepositoryId] = "9.9.9", [admittingLinkId] = "9.9.9" };

        Assert.Empty(await writer.WriteMergedVersionsAsync(feature, versions));
        Assert.Empty(await ReadStatesAsync(ctx, feature));

        await writer.ApplyBatchAsync(feature, ctx.WorkspaceId, [(ctx.RepositoryId, Snapshot), (admittingId, Snapshot)]);
        Assert.Equal([ctx.WorkspaceRepositoryId], await writer.WriteMergedVersionsAsync(feature, versions));
        Assert.Empty(await writer.WriteMergedVersionsAsync(feature, versions));

        var states = await ReadStatesAsync(ctx, feature);
        Assert.Equal(("9.9.9", null), (states[ctx.WorkspaceRepositoryId].GitVersion, states[admittingLinkId].GitVersion));
    }

    [Fact]
    public async Task A_recompute_stores_no_row_for_an_absent_repository_and_counts_no_dependency_on_it()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.UseDotNetDependencyProfileAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, absentLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        await AddCustomDependencyAsync(ctx, ctx.WorkspaceRepositoryId, absentLinkId);

        await scope.ServiceProvider.GetRequiredService<WorkspaceProjectRepository>().RecomputeAndPersistRepositoryDependencyStatsAsync(ctx.WorkspaceId, feature.Value);

        var member = Assert.Single(await ReadStatesAsync(ctx, feature));
        Assert.Equal(ctx.WorkspaceRepositoryId, member.Key);
        Assert.Equal((1, 0, 0), (member.Value.DependencyLevel, member.Value.Dependencies, member.Value.UnmatchedDeps));
    }

    /// <summary>The special Workspace has every repository, so the same dependency counts there.</summary>
    [Fact]
    public async Task A_recompute_of_the_Workspace_still_covers_every_repository()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.UseDotNetDependencyProfileAsync();
        await using var scope = ctx.CreateScope();
        var (_, _, otherLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        await AddCustomDependencyAsync(ctx, ctx.WorkspaceRepositoryId, otherLinkId);
        var special = await ctx.GetSpecialContextIdAsync();

        await scope.ServiceProvider.GetRequiredService<WorkspaceProjectRepository>().RecomputeAndPersistRepositoryDependencyStatsAsync(ctx.WorkspaceId, special.Value);

        var states = await ReadStatesAsync(ctx, special);
        Assert.Equal((2, 1), (states[ctx.WorkspaceRepositoryId].DependencyLevel, states[ctx.WorkspaceRepositoryId].Dependencies));
        Assert.Equal((1, 0), (states[otherLinkId].DependencyLevel, states[otherLinkId].Dependencies));
        Assert.Equal((2, 1), ((await ctx.ReadLinkAsync()).DependencyLevel, (await ctx.ReadLinkAsync()).Dependencies));
    }

    /// <summary>
    /// The addition of a repository failed after its worktree was there, and a hook of that worktree reports. What it says is
    /// kept for the next try. The member references its package in an old version, and still nothing asks for an update.
    /// </summary>
    [Fact]
    public async Task A_sync_from_the_worktree_of_a_repository_that_is_being_added_is_stored_and_counted_nowhere()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await ctx.UseDotNetDependencyProfileAsync();
        ctx.WorkerBridge.Respond("CheckFileVersions", new { files = Array.Empty<object>() });
        await using var scope = ctx.CreateScope();
        var (feature, admittingId, admittingLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        await SetRowAsync(ctx, feature, admittingLinkId, WorkspaceFeatureRepositoryState.Pending);
        await AddCustomDependencyAsync(ctx, ctx.WorkspaceRepositoryId, admittingLinkId);
        var writer = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>();
        await writer.ApplyAsync(feature, ctx.WorkspaceId, ctx.RepositoryId, WithProject("App", ("Lib", "1.0.0")), new RepositoryStateWriteOptions { SyncStatus = SyncStatusWrite.InSync });

        await using (var hook = ctx.CreateScope())
        {
            await hook.ServiceProvider.GetRequiredService<SyncCommandHandler>().HandleAsync(new RepositorySyncNotification
            {
                WorkspaceId = ctx.WorkspaceId,
                RepositoryId = admittingId,
                RepositoryPath = AdmittingPath,
                Version = "2.0.0",
                Branch = "partial",
                FreshWorktree = true,
                // The sync failed after it had read the checkout: a member in this state makes the Feature out of sync.
                State = WithProject("Lib", null, version: "2.0.0", isFailed: true),
            });
        }

        // The projects of the member are read again: its reference now finds the package.
        await writer.ApplyAsync(feature, ctx.WorkspaceId, ctx.RepositoryId, WithProject("App", ("Lib", "1.0.0")));
        var projects = scope.ServiceProvider.GetRequiredService<WorkspaceProjectRepository>();
        await projects.RecomputeAndPersistRepositoryDependencyStatsAsync(ctx.WorkspaceId, feature.Value);

        var states = await ReadStatesAsync(ctx, feature);
        Assert.Equal((Commit, "2.0.0", RepoSyncStatus.Error), (states[admittingLinkId].HeadCommit, states[admittingLinkId].GitVersion, states[admittingLinkId].SyncStatus));
        Assert.Equal(1, states[admittingLinkId].Projects);
        Assert.Null(states[admittingLinkId].DependencyLevel);
        var member = states[ctx.WorkspaceRepositoryId];
        Assert.Equal((1, 0, 0), (member.DependencyLevel, member.Dependencies, member.UnmatchedDeps));

        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.True(await db.ProjectDependencies.AnyAsync(d => d.ReferencedProject!.RepositoryId == admittingId), "Without the edge this test proves nothing.");
        Assert.True(await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == feature.Value).Select(c => c.IsInSync).SingleAsync());
        Assert.Equal([ctx.RepositoryId], (await projects.GetPushPlanPayloadAsync(ctx.WorkspaceId, feature.Value)).Select(p => p.RepoId));
        Assert.Empty((await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>().GetUpdatePlanAsync(ctx.WorkspaceId, feature)).Payload);
    }

    /// <summary>The producer that the version file names is not in the Feature: the line is neither compared nor out of date.</summary>
    [Theory]
    [InlineData("commit", null)]
    [InlineData("", null)]
    [InlineData("branch", null)]
    [InlineData("commit", "The path leaves the repository through a link.")]
    public async Task A_line_that_names_an_absent_repository_is_not_applicable(string selector, string? workerError)
    {
        await using var s = await EffectiveVersionScenario.CreateAsync();
        var token = selector.Length == 0 ? EffectiveVersionScenario.ProducerName : $"{EffectiveVersionScenario.ProducerName}:{selector}";
        var feature = await AddFeatureWithoutProducerAsync(s, $"API={{@{token}}}\nWEB={{@{EffectiveVersionScenario.ConsumerName}:commit}}");
        s.Ctx.WorkerBridge.Respond("CheckFileVersions", new
        {
            files = workerError is null
                ? Array.Empty<object>()
                : [new { repositoryName = EffectiveVersionScenario.ConsumerName, filePath = "version.props", fileName = "version.props", errorMessage = workerError }],
        });

        await using (var scope = s.Ctx.CreateScope())
            await scope.ServiceProvider.GetRequiredService<WorkspaceFileVersionService>().CheckAndPersistFileVersionStatusAsync(s.Ctx.WorkspaceId, feature);

        var sent = JsonSerializer.Serialize(Assert.Single(s.Ctx.WorkerBridge.Calls, c => c.Command == "CheckFileVersions").Args);
        Assert.Contains($"\"expectedValues\":{{\"@{EffectiveVersionScenario.ConsumerName}:commit\":\"{EffectiveVersionScenario.ConsumerSha}\"}}", sent);
        await using var db = await s.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var lines = await db.WorkspaceFileLineStatuses.AsNoTracking().Where(l => l.WorkspaceFeatureContextId == feature.Value).ToListAsync();
        // A file that the Worker did not read is reported for the token that applies.
        Assert.Equal(workerError is null ? [] : [$"@{EffectiveVersionScenario.ConsumerName}:commit"], lines.Select(l => l.TokenName));
        var member = Assert.Single(await ReadStatesAsync(s.Ctx, feature));
        Assert.Equal(s.ConsumerLinkId, member.Key);
        Assert.Equal((workerError is null ? null : 1, null, true), (member.Value.OutOfDateFileRepos, member.Value.TotalFileConfigRepos, member.Value.HasSelfFileVersionToken));
    }

    [Fact]
    public async Task An_update_changes_no_line_that_names_a_repository_the_Feature_does_not_have()
    {
        await using var s = await EffectiveVersionScenario.CreateAsync();
        var feature = await AddFeatureWithoutProducerAsync(s, $"API={{@{EffectiveVersionScenario.ProducerName}:branch}}\nWEB={{@{EffectiveVersionScenario.ConsumerName}:branch}}");
        // A row that an earlier try to add the repository left: it knows a branch, and is still no source of a value.
        await SetRowAsync(s.Ctx, feature, s.ProducerLinkId, WorkspaceFeatureRepositoryState.Pending);
        await s.WithDbAsync(db =>
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = feature.Value, WorkspaceRepositoryId = s.ProducerLinkId, BranchName = "feature/feat-a", HeadCommit = Commit,
            });
            return Task.CompletedTask;
        });
        s.Ctx.WorkerBridge.Respond("UpdateFileVersions", new { updatedCount = 1 });

        await using (var scope = s.Ctx.CreateScope())
            await scope.ServiceProvider.GetRequiredService<WorkspaceFileVersionService>().UpdateAllVersionsAsync(s.Ctx.WorkspaceId, feature);

        var sent = JsonSerializer.Serialize(Assert.Single(s.Ctx.WorkerBridge.Calls, c => c.Command == "UpdateFileVersions").Args);
        Assert.Contains($"\"tokenValues\":{{\"@{EffectiveVersionScenario.ConsumerName}:branch\":\"feature/feat-a\"}}", sent);
    }

    /// <summary>A Feature that has the consumer only. Its version file holds <paramref name="pattern"/>.</summary>
    private static async Task<WorkspaceFeatureContextId> AddFeatureWithoutProducerAsync(EffectiveVersionScenario s, string pattern)
    {
        var feature = await s.AddFeatureAsync();
        await s.WithDbAsync(async db =>
        {
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == feature.Value && r.WorkspaceRepositoryId == s.ProducerLinkId).ExecuteDeleteAsync();
            await db.WorkspaceRepositoryContextStates.Where(r => r.WorkspaceFeatureContextId == feature.Value && r.WorkspaceRepositoryId == s.ProducerLinkId).ExecuteDeleteAsync();
            var file = new WorkspaceFile { WorkspaceId = s.Ctx.WorkspaceId, RepositoryId = s.ConsumerId, FilePath = "version.props", FileName = "version.props" };
            db.WorkspaceFiles.Add(file);
            await db.SaveChangesAsync();
            db.WorkspaceFileVersionConfigs.Add(new WorkspaceFileVersionConfig { FileId = file.FileId, VersionPattern = pattern });
        });
        return feature;
    }

    // ---------------------------------------------------------------- reading again

    /// <summary>
    /// An addition that stores the state of a repository, and a read of the same one asked for before it, must not run side by
    /// side. The read is made when the context is free: only it finds a version or a commit count that is stale while the
    /// commit and the branch are right.
    /// </summary>
    [Theory]
    [InlineData("operation of the context")]
    [InlineData("structural operation")]
    [InlineData("removal")]
    [InlineData("finalization")]
    public async Task A_read_asked_for_while_the_context_is_being_changed_is_made_once_when_that_has_ended(string running)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, _) = await SeedPartialFeatureAsync(ctx, scope);
        await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>().ApplyAsync(feature, ctx.WorkspaceId, ctx.RepositoryId, new RepositoryStateSnapshot
        {
            BranchName = "partial", HeadCommit = Commit, IdentityProbed = true, GitVersion = "1.0.0", GitVersionProbed = true, OutgoingCommits = 0, IncomingCommits = 0, CommitCountsProbed = true,
        });
        ctx.WorkerBridge.Respond("RefreshRepositoryVersion", new
        {
            version = "1.1.0", branch = "partial", commit = Commit, outgoingCommits = 3, incomingCommits = 0, hasUpstream = true, defaultBranchBehind = 0, defaultBranchAhead = 0,
        });
        using var reconciler = NewReconciler(ctx);
        await reconciler.StartAsync(CancellationToken.None);
        var end = Begin(ctx, feature, running);

        await reconciler.RunAsync(new RepositoryStateReconciler.ReadRequest(ctx.WorkspaceId, feature, ctx.RepositoryId, "test"), CancellationToken.None);

        Assert.Equal(0, Reads(ctx));
        Assert.False(reconciler.Request(ctx.WorkspaceId, feature, ctx.RepositoryId, "again"), "One read waits per repository and context.");
        end();
        await Wait.UntilAsync(() => Reads(ctx) > 0);
        WorkspaceRepositoryContextState? stored = null;
        for (var i = 0; i < 400 && stored?.OutgoingCommits != 3; i++)
        {
            await Task.Delay(5);
            stored = (await ReadStatesAsync(ctx, feature))[ctx.WorkspaceRepositoryId];
        }

        Assert.Equal((Commit, "1.1.0", 3), (stored!.HeadCommit, stored.GitVersion, stored.OutgoingCommits));
        await reconciler.StopAsync(CancellationToken.None);
        Assert.Equal(1, Reads(ctx));
    }

    /// <summary>The end of one thing does not free a context that something else still changes.</summary>
    [Fact]
    public async Task A_waiting_read_stays_until_nothing_changes_the_context_any_more()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, _) = await SeedPartialFeatureAsync(ctx, scope);
        using var reconciler = NewReconciler(ctx);
        await reconciler.StartAsync(CancellationToken.None);
        var endOperation = Begin(ctx, feature, "operation of the context");
        var endFinalization = Begin(ctx, feature, "finalization");
        await reconciler.RunAsync(new RepositoryStateReconciler.ReadRequest(ctx.WorkspaceId, feature, ctx.RepositoryId, "test"), CancellationToken.None);

        endOperation();
        await Wait.UntilAsync(() => !ctx.Resolve<IWorkspaceOperationLock>().IsContextBusy(feature));
        Assert.False(reconciler.Request(ctx.WorkspaceId, feature, ctx.RepositoryId, "again"));
        Assert.Equal(0, Reads(ctx));

        endFinalization();
        await Wait.UntilAsync(() => Reads(ctx) == 1);
        await reconciler.StopAsync(CancellationToken.None);
    }

    /// <summary>The end was told before the queue listened.</summary>
    [Fact]
    public async Task A_read_whose_context_became_free_before_the_queue_started_is_made()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, _) = await SeedPartialFeatureAsync(ctx, scope);
        using var reconciler = NewReconciler(ctx);
        var end = Begin(ctx, feature, "removal");
        await reconciler.RunAsync(new RepositoryStateReconciler.ReadRequest(ctx.WorkspaceId, feature, ctx.RepositoryId, "test"), CancellationToken.None);
        end();

        await reconciler.StartAsync(CancellationToken.None);

        await Wait.UntilAsync(() => Reads(ctx) == 1);
        await reconciler.StopAsync(CancellationToken.None);
    }

    /// <summary>The end of a finalization is part of creating a Feature: a listener that fails must not fail it.</summary>
    [Fact]
    public void A_listener_that_fails_does_not_stop_the_end_of_a_finalization()
    {
        var coordinator = new FeatureFinalizationCoordinator(NullLogger<FeatureFinalizationCoordinator>.Instance);
        var isTold = false;
        coordinator.Finalized += () => throw new InvalidOperationException("listener");
        coordinator.Finalized += () => isTold = true;

        coordinator.Arm(1).Dispose();

        Assert.True(isTold);
        Assert.False(coordinator.IsFinalizing(1));
    }

    private static int Reads(SyncStateTestContext ctx) => ctx.WorkerBridge.Calls.ToArray().Count(c => c.Command == "RefreshRepositoryVersion");

    private static RepositoryStateReconciler NewReconciler(SyncStateTestContext ctx) => new(
        ctx.Resolve<IServiceScopeFactory>(), ctx.Resolve<IWorkspaceOperationLock>(), ctx.Resolve<FeatureFinalizationCoordinator>(),
        ctx.Resolve<IWorkspaceOperationRunner>(), NullLogger<RepositoryStateReconciler>.Instance);

    /// <summary>Starts what changes the context and returns what ends it.</summary>
    private static Action Begin(SyncStateTestContext ctx, WorkspaceFeatureContextId feature, string running)
    {
        var operationLock = ctx.Resolve<IWorkspaceOperationLock>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        switch (running)
        {
            case "operation of the context":
                Assert.True(operationLock.TryStartContext(feature, ctx.WorkspaceId, "Test", "/test", "Testing", (_, _) => release.Task, out _));
                return release.SetResult;
            case "structural operation":
                Assert.True(operationLock.TryStartStructural(ctx.WorkspaceId, "Test", "/test", "Testing", (_, _) => release.Task, out _));
                return release.SetResult;
            case "removal":
                Assert.True(operationLock.TryBeginClosing(feature, ctx.WorkspaceId, out var closing));
                return closing.Dispose;
            default:
                return ctx.Resolve<FeatureFinalizationCoordinator>().Arm(feature.Value).Dispose;
        }
    }

    private static RepositoryStateSnapshot WithProject(string name, (string Name, string Version)? reference, string? version = null, bool isFailed = false) => new()
    {
        BranchName = "partial",
        HeadCommit = Commit,
        IdentityProbed = true,
        GitVersion = version,
        GitVersionProbed = version is not null,
        FatalSyncFailure = isFailed,
        ProjectsProbed = true,
        Projects =
        [
            new RepositorySyncProjectNotification
            {
                Name = name,
                ProjectType = (int)ProjectType.Library,
                ProjectPath = $"{name}/{name}.csproj",
                TargetFramework = "net10.0",
                PackageId = name,
                PackageReferences = reference is { } used ? [new RepositorySyncPackageReferenceNotification { Name = used.Name, Version = used.Version }] : [],
            },
        ],
    };

    private static async Task AddCustomDependencyAsync(SyncStateTestContext ctx, int dependentLinkId, int referencedLinkId)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        db.WorkspaceRepositoryCustomDependencies.Add(new WorkspaceRepositoryCustomDependency
        {
            DependentWorkspaceRepositoryId = dependentLinkId, ReferencedWorkspaceRepositoryId = referencedLinkId,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Dictionary<int, WorkspaceRepositoryContextState>> ReadStatesAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value)
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId);
    }
}
