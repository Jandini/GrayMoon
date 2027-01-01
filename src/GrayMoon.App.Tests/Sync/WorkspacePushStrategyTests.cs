using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Connectors;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Sync;

/// <summary>
/// Unit D: push, update and restore pick their behaviour from the workspace's capabilities. A Basic
/// workspace pushes plain git (no dependency query, no registry wait, no level order, no restore) and never
/// rewrites project files; a .NET Dependency workspace keeps the synchronized, level-ordered push. Every
/// remaining push-adjacent worker command carries the workspace's capabilities.
/// </summary>
public sealed class WorkspacePushStrategyTests
{
    private const string ConsumerName = "graymoon-web";
    private const string PackageId = "Acme.Api";
    private const string NuGetIndexUrl = "https://nuget.test/v3/index.json";

    [Fact]
    public async Task Selector_maps_capabilities_to_the_push_strategy()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await using var scope = ctx.CreateScope();
        var selector = scope.ServiceProvider.GetRequiredService<WorkspacePushStrategySelector>();
        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceCapabilitiesResolver>();

        Assert.IsType<BasicGitPushStrategy>(selector.Select(await resolver.GetAsync(ctx.WorkspaceId)));

        await ctx.UseDotNetDependencyProfileAsync();
        Assert.IsType<DotNetDependencyPushStrategy>(selector.Select(await resolver.GetAsync(ctx.WorkspaceId)));
    }

    [Fact]
    public async Task Basic_plan_lists_every_unpushed_repository_without_required_packages()
    {
        var nuget = new RecordingNuGetHandler();
        await using var ctx = await CreateContextAsync(nuget);
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);

        var plan = await GetPlanAsync(ctx);

        Assert.True(plan.HasUnpushed);
        Assert.Equal(new HashSet<int> { graph.ProducerId, graph.ConsumerId }, plan.RepositoryIds.ToHashSet());
        Assert.Empty(plan.RequiredPackageIds);
        Assert.Empty(nuget.Requests);
    }

    [Fact]
    public async Task Basic_push_runs_plain_git_push_without_registry_wait_level_order_or_restore()
    {
        var nuget = new RecordingNuGetHandler();
        await using var ctx = await CreateContextAsync(nuget);
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);
        RespondPushCommands(ctx);

        // A .NET workspace would refuse this push: the consumer's required package has no registry match. The synced
        // consumer would also be restored there.
        var result = await PushAsync(
            ctx,
            new HashSet<int> { graph.ProducerId, graph.ConsumerId },
            synchronizedPush: true,
            requiredPackageIds: new HashSet<string> { PackageId },
            syncedRepoIds: new HashSet<int> { graph.ConsumerId });

        Assert.True(result.Success);
        var pushes = PushCalls(ctx);
        Assert.Equal(new HashSet<int> { graph.ProducerId, graph.ConsumerId }, pushes.Select(p => p.GetProperty("repositoryId").GetInt32()).ToHashSet());
        Assert.All(pushes, p =>
        {
            Assert.False(p.GetProperty("refreshVersionAfterPush").GetBoolean());
            AssertCapabilities(p, calculateVersion: false, discoverProjects: false);
        });
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == "DotnetRestore");
        Assert.Empty(nuget.Requests);
    }

    /// <summary>Who has to say what became of a push needs to know which repositories the Worker confirmed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_parallel_push_names_the_repositories_that_were_pushed(bool isDotNet)
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        if (isDotNet)
            await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);
        RespondPushCommands(ctx);
        ctx.WorkerBridge.Respond("PushRepository", args => new WorkerCommandResponse(true, new { success = Args(args).GetProperty("repositoryId").GetInt32() == graph.ProducerId, errorMessage = "rejected" }, null));

        var result = await PushAsync(ctx, new HashSet<int> { graph.ProducerId, graph.ConsumerId }, synchronizedPush: false, new HashSet<string>());

        Assert.False(result.Success);
        Assert.Equal([graph.ProducerId], result.PushedRepositoryIds!);
        Assert.Equal([graph.ConsumerId], result.RepoErrors!.Keys);
    }

    [Fact]
    public async Task DotNet_plan_requires_the_producer_package()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);

        var plan = await GetPlanAsync(ctx);

        Assert.Equal(new HashSet<int> { graph.ProducerId, graph.ConsumerId }, plan.RepositoryIds.ToHashSet());
        Assert.Equal(new[] { PackageId }, plan.RequiredPackageIds.ToList());
    }

    [Fact]
    public async Task DotNet_synchronized_push_orders_levels_waits_for_the_package_and_restores_the_consumer()
    {
        var nuget = new RecordingNuGetHandler { PublishedVersions = ["0.9.0"] };
        await using var ctx = await CreateContextAsync(nuget);
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);
        RespondPushCommands(ctx);
        var plan = await GetPlanAsync(ctx);

        var result = await PushAsync(ctx, plan.RepositoryIds, synchronizedPush: true, plan.RequiredPackageIds, syncedRepoIds: new HashSet<int> { graph.ConsumerId });

        Assert.True(result.Success, result.Error);
        var pushes = PushCalls(ctx);
        Assert.Equal(new[] { graph.ProducerId, graph.ConsumerId }, pushes.Select(p => p.GetProperty("repositoryId").GetInt32()).ToList());
        Assert.All(pushes, p =>
        {
            Assert.True(p.GetProperty("refreshVersionAfterPush").GetBoolean());
            AssertCapabilities(p, calculateVersion: true, discoverProjects: true);
        });
        Assert.Contains(nuget.Requests, url => url.Contains("/acme.api/index.json", StringComparison.Ordinal));
        var restore = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "DotnetRestore");
        Assert.Equal(ConsumerName, Args(restore.Args).GetProperty("repositoryName").GetString());
    }

    [Fact]
    public async Task DotNet_synchronized_push_is_refused_when_a_required_package_has_no_registry()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);
        RespondPushCommands(ctx);
        var plan = await GetPlanAsync(ctx);

        // The producer is not in this push, so the missing registry is not something this run will publish.
        await Assert.ThrowsAsync<SynchronizedPushNotPossibleException>(
            () => PushAsync(ctx, new HashSet<int> { graph.ConsumerId }, synchronizedPush: true, plan.RequiredPackageIds));
        Assert.Empty(PushCalls(ctx));
    }

    [Fact]
    public async Task DotNet_synchronized_push_never_pushes_a_read_only_producer_whose_package_has_no_registry()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);
        await using (var scope = ctx.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var producer = await db.WorkspaceRepositories.SingleAsync(wr => wr.WorkspaceId == ctx.WorkspaceId && wr.RepositoryId == graph.ProducerId);
            producer.IsReference = true;
            await db.SaveChangesAsync();
        }
        RespondPushCommands(ctx);
        var plan = await GetPlanAsync(ctx);

        // The read only producer is still part of the graph, but it is not a push target, so nothing in this run
        // publishes the package the consumer needs.
        Assert.DoesNotContain(graph.ProducerId, plan.RepositoryIds);
        await Assert.ThrowsAsync<SynchronizedPushNotPossibleException>(
            () => PushAsync(ctx, plan.RepositoryIds, synchronizedPush: true, plan.RequiredPackageIds));
        Assert.Empty(PushCalls(ctx));
    }

    [Fact]
    public async Task DotNet_synchronized_push_matches_a_package_after_the_level_that_publishes_it()
    {
        var nuget = new RecordingNuGetHandler { PublishedVersions = ["0.9.0"], UnavailablePackageLookups = 1 };
        await using var ctx = await CreateContextAsync(nuget);
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);
        RespondPushCommands(ctx);
        var plan = await GetPlanAsync(ctx);

        var result = await PushAsync(ctx, plan.RepositoryIds, synchronizedPush: true, plan.RequiredPackageIds, syncedRepoIds: new HashSet<int> { graph.ConsumerId });

        Assert.True(result.Success, result.Error);
        Assert.Equal(new[] { graph.ProducerId, graph.ConsumerId }, PushCalls(ctx).Select(p => p.GetProperty("repositoryId").GetInt32()).ToList());
        Assert.Contains(nuget.Requests, url => url.Contains("/acme.api/index.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Basic_update_rewrites_no_project_files()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await SeedDependencyGraphAsync(ctx, matchConnector: true);
        var special = await ctx.GetSpecialContextIdAsync();

        await using (var scope = ctx.CreateScope())
        {
            var git = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
            var (payload, _) = await git.GetUpdatePlanAsync(ctx.WorkspaceId, special);
            Assert.Empty(payload);
            Assert.Empty(await git.SyncDependenciesAsync(ctx.WorkspaceId, special));
        }

        DependencyUpdateRunResult result;
        await using (var scope = ctx.CreateScope())
        {
            var orchestrator = scope.ServiceProvider.GetRequiredService<DependencyUpdateOrchestrator>();
            result = await orchestrator.RunAsync(ctx.WorkspaceId, special, CancellationToken.None, progress: null, (_, _) => { }, (_, _) => { });
        }

        Assert.True(result.Success);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command is "SyncRepositoryDependencies" or "RefreshRepositoryProjects");
    }

    [Fact]
    public async Task DotNet_update_plan_still_lists_the_consumer_with_a_stale_reference()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        var special = await ctx.GetSpecialContextIdAsync();

        await using var scope = ctx.CreateScope();
        var (payload, _) = await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>().GetUpdatePlanAsync(ctx.WorkspaceId, special);

        var consumer = Assert.Single(payload);
        Assert.Equal(graph.ConsumerId, consumer.RepoId);
    }

    [Fact]
    public async Task Basic_restore_is_a_no_op()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await SeedDependencyGraphAsync(ctx, matchConnector: true);
        ctx.WorkerBridge.Respond("DotnetRestore", new { success = true });

        var (all, synced) = await RestoreAsync(ctx);

        Assert.Equal(0, all);
        Assert.Equal(0, synced);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == "DotnetRestore");
    }

    [Fact]
    public async Task DotNet_restore_still_restores_every_tracked_project()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        await SeedDependencyGraphAsync(ctx, matchConnector: true);
        ctx.WorkerBridge.Respond("DotnetRestore", new { success = true });

        var (all, synced) = await RestoreAsync(ctx);

        Assert.Equal(2, all);
        Assert.Equal(2, synced);
        Assert.Equal(4, ctx.WorkerBridge.Calls.Count(c => c.Command == "DotnetRestore"));
    }

    [Fact]
    public async Task Undo_push_carries_the_workspace_capabilities()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        ctx.WorkerBridge.Respond("UndoPush", new { success = true });
        var special = await ctx.GetSpecialContextIdAsync();
        var factory = ctx.Resolve<IDbContextFactory<AppDbContext>>();
        List<WorkspaceRepositoryLink> links;
        await using (var db = await factory.CreateDbContextAsync())
        {
            links = await db.WorkspaceRepositories.AsNoTracking()
                .Include(l => l.Repository).ThenInclude(r => r!.Connector)
                .Where(l => l.WorkspaceId == ctx.WorkspaceId)
                .ToListAsync();
        }

        await using var scope = ctx.CreateScope();
        var results = await scope.ServiceProvider.GetRequiredService<WorkspaceUndoPushHandler>()
            .RunUndoPushAsync(ctx.WorkspaceId, special, links, keepChanges: true, progress: null, CancellationToken.None);

        Assert.True(Assert.Single(results).Success);
        AssertCapabilities(Args(Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "UndoPush").Args), calculateVersion: false, discoverProjects: false);
    }

    [Fact]
    public async Task Fetch_commits_carries_the_workspace_capabilities()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        ctx.WorkerBridge.Respond("FetchCommits", new { success = true });
        var special = await ctx.GetSpecialContextIdAsync();

        await using var scope = ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>().QuickFetchAsync(ctx.WorkspaceId, special);

        AssertCapabilities(Args(Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "FetchCommits").Args), calculateVersion: true, discoverProjects: true);
    }

    [Fact]
    public async Task Return_to_default_carries_the_workspace_and_its_capabilities()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        ctx.WorkerBridge.Respond("ReturnToDefaultBranch", new ReturnToDefaultBranchResponse
        {
            Success = true,
            CurrentBranch = "main",
            DefaultBranch = "main",
            State = new RepositoryStateSnapshot { BranchName = "main", IdentityProbed = true },
        }.WithProbedState());
        var special = await ctx.GetSpecialContextIdAsync();

        await using var scope = ctx.CreateScope();
        var (success, error) = await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>()
            .ReturnToDefaultDirectAsync(ctx.WorkspaceId, special, ctx.RepositoryId, "feature/x", deleteRemoteBranch: false, allowForceDeleteLocalBranch: false, CancellationToken.None);

        Assert.True(success, error);
        var args = Args(Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "ReturnToDefaultBranch").Args);
        Assert.Equal(ctx.WorkspaceId, args.GetProperty("workspaceId").GetInt32());
        AssertCapabilities(args, calculateVersion: false, discoverProjects: false);
    }

    [Fact]
    public async Task Git_change_status_carries_the_workspace_capabilities_and_none_for_a_missing_workspace()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        ctx.WorkerBridge.Respond("GetGitChangeStatus", new { success = true });

        await using var scope = ctx.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IGitChangesWorkerClient>();
        await client.GetStatusAsync(@"C:\gm-test-root", "test-ws", "graymoon-api", null, ctx.WorkspaceId, ctx.RepositoryId, CancellationToken.None);
        await client.GetStatusAsync(@"C:\gm-test-root", "test-ws", "graymoon-api", null, workspaceId: 999_999, ctx.RepositoryId, CancellationToken.None);

        var calls = ctx.WorkerBridge.Calls.Where(c => c.Command == "GetGitChangeStatus").Select(c => Args(c.Args)).ToList();
        Assert.Equal(2, calls.Count);
        AssertCapabilities(calls[0], calculateVersion: false, discoverProjects: false);
        Assert.Equal(JsonValueKind.Null, calls[1].GetProperty("capabilities").ValueKind);
    }

    [Fact]
    public async Task Push_lane_pushes_level_one_as_soon_as_it_arrives_then_level_two_after_its_package()
    {
        var nuget = new RecordingNuGetHandler { PublishedVersions = ["0.9.0"] };
        await using var ctx = await CreateContextAsync(nuget);
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        var channel = Channel.CreateUnbounded<DependencyLevelCompletion>();

        var lane = RunPushLaneAsync(ctx, channel.Reader);

        // Level 1 had no update commit of its own (the push-pending commit predates the run) and is still pushed.
        channel.Writer.TryWrite(new DependencyLevelCompletion(1, Ids(graph.ProducerId), Ids(), Ids()));
        await WaitUntilAsync(() => PushCalls(ctx).Count == 1);
        Assert.Equal(graph.ProducerId, Assert.Single(PushCalls(ctx)).GetProperty("repositoryId").GetInt32());
        Assert.False(lane.IsCompleted);

        channel.Writer.TryWrite(new DependencyLevelCompletion(2, Ids(graph.ConsumerId), Ids(graph.ConsumerId), Ids(graph.ConsumerId)));
        channel.Writer.TryComplete();
        var pushed = await lane.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, pushed.Count);
        Assert.Equal(new[] { graph.ProducerId, graph.ConsumerId }, PushCalls(ctx).Select(c => c.GetProperty("repositoryId").GetInt32()).ToList());
        Assert.Empty(pushed.RepoErrors);
        Assert.Empty(pushed.LevelErrors);
        var restore = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "DotnetRestore");
        Assert.Equal(ConsumerName, Args(restore.Args).GetProperty("repositoryName").GetString());
    }

    [Fact]
    public async Task Push_lane_sees_what_the_update_wrote_after_the_previous_level_was_pushed()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler { PublishedVersions = ["0.9.0"] });
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        await SetOutgoingCommitsAsync(ctx, graph.ConsumerId, 0);
        var levels = new LevelHandOffs();

        var lane = RunPushLaneAsync(ctx, levels);
        levels.Writer.TryWrite(new DependencyLevelCompletion(1, Ids(graph.ProducerId), Ids(), Ids()));
        await levels.FirstLevelDone.WaitAsync(TimeSpan.FromSeconds(30));

        // The update commits level 2 while level 1 is out; after the push the Worker reports nothing outgoing again.
        await SetOutgoingCommitsAsync(ctx, graph.ConsumerId, 1);
        levels.Writer.TryWrite(new DependencyLevelCompletion(2, Ids(graph.ConsumerId), Ids(graph.ConsumerId), Ids(graph.ConsumerId)));
        levels.Writer.TryComplete();
        var pushed = await lane.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, pushed.Count);
        var special = await ctx.GetSpecialContextIdAsync();
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == graph.ConsumerId);
        var state = await db.WorkspaceRepositoryContextStates.SingleAsync(s =>
            s.WorkspaceRepositoryId == link.WorkspaceRepositoryId && s.WorkspaceFeatureContextId == special.Value);
        Assert.Equal(0, link.OutgoingCommits);
        Assert.Equal(0, state.OutgoingCommits);
    }

    [Fact]
    public async Task Push_lane_skips_a_level_with_nothing_to_push()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler { PublishedVersions = ["0.9.0"] });
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        var channel = Channel.CreateUnbounded<DependencyLevelCompletion>();

        // A level the update walked without committing anything, whose repositories have no outgoing commits.
        await using (var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == graph.ConsumerId);
            link.OutgoingCommits = 0;
            await db.SaveChangesAsync();
        }
        channel.Writer.TryWrite(new DependencyLevelCompletion(2, Ids(graph.ConsumerId), Ids(), Ids()));
        channel.Writer.TryComplete();

        var pushed = await RunPushLaneAsync(ctx, channel.Reader).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, pushed.Count);
        Assert.Empty(PushCalls(ctx));
    }

    [Fact]
    public async Task Push_lane_reports_a_level_error_and_stops_when_a_required_package_has_no_registry()
    {
        await using var ctx = await CreateContextAsync(
            new RecordingNuGetHandler(),
            options =>
            {
                // A short wait that polls often: the test needs the timeout to happen, not to watch real seconds pass.
                options.PushWaitDependencyTimeoutMinutesPerDependency = 0.005;
                options.PushWaitPollIntervalSeconds = 0.02;
                options.PushWaitTickMilliseconds = 10;
            });
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: false);
        RespondPushCommands(ctx);
        var channel = Channel.CreateUnbounded<DependencyLevelCompletion>();
        channel.Writer.TryWrite(new DependencyLevelCompletion(1, Ids(graph.ProducerId), Ids(), Ids()));
        channel.Writer.TryWrite(new DependencyLevelCompletion(2, Ids(graph.ConsumerId), Ids(graph.ConsumerId), Ids(graph.ConsumerId)));
        channel.Writer.TryComplete();

        var pushed = await RunPushLaneAsync(ctx, channel.Reader).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new[] { graph.ProducerId }, PushCalls(ctx).Select(c => c.GetProperty("repositoryId").GetInt32()).ToList());
        Assert.Equal(1, pushed.Count);
        Assert.Contains(2, pushed.LevelErrors.Keys);
        Assert.Contains("have no registry", pushed.LevelErrors[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Push_lane_is_possible_when_this_run_publishes_the_unmatched_package()
    {
        await using (var published = await CreateContextAsync(new RecordingNuGetHandler { PublishedVersions = ["0.9.0"] }))
        {
            await published.UseDotNetDependencyProfileAsync();
            await SeedDependencyGraphAsync(published, matchConnector: false);
            Assert.True(await CanRunPushLaneAsync(published));
        }

        await using (var unpublished = await CreateContextAsync(new RecordingNuGetHandler()))
        {
            await unpublished.UseDotNetDependencyProfileAsync();
            await SeedDependencyGraphAsync(unpublished, matchConnector: false);
            Assert.True(await CanRunPushLaneAsync(unpublished));
        }

        await using var pinnedProducer = await CreateContextAsync(new RecordingNuGetHandler());
        await pinnedProducer.UseDotNetDependencyProfileAsync();
        await SeedDependencyGraphAsync(pinnedProducer, matchConnector: false);
        await PinRepositoryAsync(pinnedProducer, pinnedProducer.RepositoryId);
        Assert.False(await CanRunPushLaneAsync(pinnedProducer));
    }

    [Fact]
    public async Task Update_and_push_falls_back_without_touching_anything_when_the_push_lane_is_not_possible()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        await SeedDependencyGraphAsync(ctx, matchConnector: false);
        await PinRepositoryAsync(ctx, ctx.RepositoryId);
        RespondPushCommands(ctx);
        var special = await ctx.GetSpecialContextIdAsync();
        var overlay = new ConcurrentQueue<string>();

        UpdateAndPushResult result;
        await using (var scope = ctx.CreateScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<UpdateAndPushOrchestrator>().RunAsync(
                ctx.WorkspaceId, special, CancellationToken.None, p => overlay.Enqueue(p.Message), (_, _) => { }, (_, _) => { });
        }

        Assert.False(result.Pipelined);
        Assert.Empty(overlay);
        Assert.Empty(PushCalls(ctx));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command is "SyncRepositoryDependencies" or "RefreshRepositoryProjects");
    }

    [Fact]
    public async Task Push_lane_keeps_waiting_when_one_registry_lookup_fails_in_transit()
    {
        // #10: a single failed probe says nothing about the package. The old code failed the level on it.
        var nuget = new RecordingNuGetHandler { PublishedVersions = ["0.9.0"], FailingPackageLookups = 1 };
        await using var ctx = await CreateContextAsync(nuget, FastPackageWait(timeoutMinutesPerDependency: 2));
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        var channel = Channel.CreateUnbounded<DependencyLevelCompletion>();
        channel.Writer.TryWrite(new DependencyLevelCompletion(1, Ids(graph.ProducerId), Ids(), Ids()));
        channel.Writer.TryWrite(new DependencyLevelCompletion(2, Ids(graph.ConsumerId), Ids(graph.ConsumerId), Ids(graph.ConsumerId)));
        channel.Writer.TryComplete();

        var pushed = await RunPushLaneAsync(ctx, channel.Reader).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(pushed.LevelErrors);
        Assert.Equal(2, pushed.Count);
        Assert.Equal(new[] { graph.ProducerId, graph.ConsumerId }, PushCalls(ctx).Select(c => c.GetProperty("repositoryId").GetInt32()).ToList());
        Assert.True(nuget.PackageLookups >= 2, "The failed lookup must be asked again.");
    }

    [Fact]
    public async Task Push_lane_timeout_names_the_last_registry_error_when_every_lookup_failed()
    {
        // #10: repeated transport failures end in the ordinary timeout, and its message says what the registry did.
        var nuget = new RecordingNuGetHandler { PublishedVersions = ["0.9.0"], FailingPackageLookups = int.MaxValue };
        await using var ctx = await CreateContextAsync(nuget, FastPackageWait(timeoutMinutesPerDependency: 0.005));
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        var channel = Channel.CreateUnbounded<DependencyLevelCompletion>();
        channel.Writer.TryWrite(new DependencyLevelCompletion(1, Ids(graph.ProducerId), Ids(), Ids()));
        channel.Writer.TryWrite(new DependencyLevelCompletion(2, Ids(graph.ConsumerId), Ids(graph.ConsumerId), Ids(graph.ConsumerId)));
        channel.Writer.TryComplete();

        var pushed = await RunPushLaneAsync(ctx, channel.Reader).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, pushed.Count);
        var error = pushed.LevelErrors[2];
        Assert.Contains("Timed out waiting for package dependencies", error, StringComparison.Ordinal);
        Assert.Contains("Last registry error: nuget-test: " + RecordingNuGetHandler.TransportError, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Push_lane_reports_a_failed_restore_as_a_warning_and_the_level_still_completes()
    {
        // #8: the Worker answered success=false. The old code discarded the answer and reported nothing.
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler { PublishedVersions = ["0.9.0"] });
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        ctx.WorkerBridge.Respond("DotnetRestore", new { success = false, errorMessage = "error NU1101: Unable to find package Acme.Api." });
        var channel = Channel.CreateUnbounded<DependencyLevelCompletion>();
        channel.Writer.TryWrite(new DependencyLevelCompletion(1, Ids(graph.ProducerId), Ids(), Ids()));
        channel.Writer.TryWrite(new DependencyLevelCompletion(2, Ids(graph.ConsumerId), Ids(graph.ConsumerId), Ids(graph.ConsumerId)));
        channel.Writer.TryComplete();

        var pushed = await RunPushLaneAsync(ctx, channel.Reader).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, pushed.Count);
        Assert.Empty(pushed.LevelErrors);
        Assert.Equal(
            $"Package restore failed for {ConsumerName}: error NU1101: Unable to find package Acme.Api.",
            pushed.RepoErrors[graph.ConsumerId]);
        Assert.True(PackageRestoreOutcome.IsWarning(pushed.RepoErrors[graph.ConsumerId]));
    }

    [Fact]
    public async Task DotNet_restore_returns_the_outcome_of_every_repository_and_reports_the_failed_ones()
    {
        // #8, Update path: the restore result used to be thrown away.
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        await SeedDependencyGraphAsync(ctx, matchConnector: true);
        ctx.WorkerBridge.Respond("DotnetRestore", args =>
            Args(args).GetProperty("repositoryName").GetString() == ConsumerName
                ? new WorkerCommandResponse(true, new { success = false, errorMessage = "error NU1101: Unable to find package Acme.Api." }, null)
                : new WorkerCommandResponse(true, new { success = true }, null));
        var special = await ctx.GetSpecialContextIdAsync();
        var progress = new ConcurrentQueue<string>();

        await using var scope = ctx.CreateScope();
        var git = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
        var outcomes = await git.RestoreDependenciesAsync(
            ctx.WorkspaceId,
            special,
            [("graymoon-api", ["src/Api/Acme.Api.csproj"]), (ConsumerName, ["src/Web/Acme.Web.csproj"])],
            CancellationToken.None);
        await git.RestoreAllWorkspacePackagesAsync(ctx.WorkspaceId, special, progress.Enqueue, CancellationToken.None);

        Assert.Equal(2, outcomes.Count);
        Assert.True(outcomes.Single(o => o.RepositoryName == "graymoon-api").Success);
        var failed = outcomes.Single(o => o.RepositoryName == ConsumerName);
        Assert.False(failed.Success);
        Assert.Equal("error NU1101: Unable to find package Acme.Api.", failed.Reason);
        Assert.Contains(progress, message => message == $"Package restore failed for {ConsumerName}: error NU1101: Unable to find package Acme.Api.");
    }

    [Fact]
    public async Task After_a_Feature_push_the_upstream_goes_on_the_Feature_state_and_the_shared_link_is_untouched()
    {
        // #2: the remote branch and the upstream flag used to be taken from, and written to, the shared link.
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        // The worker does not say whether the branch tracks a remote, so only the "it was just pushed" rule applies.
        ctx.WorkerBridge.Respond("GetCommitCounts", new { outgoingCommits = 0, incomingCommits = 0 });
        await ctx.MutateLinkAsync(link =>
        {
            link.BranchName = "main";
            link.BranchHasUpstream = false;
        });
        var feature = await SeedFeatureAsync(ctx, branchName: "feature/y");

        await using (var scope = ctx.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<WorkspacePushService>().UpdateCommitCountsAndUpstreamAfterPushAsync(
                ctx.WorkspaceId, feature, [new PushRepoPayload(graph.ProducerId, "graymoon-api", 1, [])], CancellationToken.None);
        }

        var link = await ctx.ReadLinkAsync();
        Assert.Equal("main", link.BranchName);
        Assert.False(link.BranchHasUpstream);
        Assert.Equal(3, link.OutgoingCommits);
        var remotes = (await ctx.ReadBranchesAsync()).Where(b => b.IsRemote).Select(b => b.BranchName).ToList();
        Assert.Contains("origin/feature/y", remotes);
        Assert.DoesNotContain("origin/main", remotes);
        var state = await ReadFeatureStateAsync(ctx, feature);
        Assert.True(state.BranchHasUpstream);
        Assert.Equal(0, state.OutgoingCommits);
    }

    [Fact]
    public async Task After_a_Feature_push_a_tag_pinned_Workspace_checkout_does_not_skip_the_Feature_commit_counts()
    {
        // #2: the tag pin was read from the shared link, so a Feature on a branch lost its count refresh.
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        await PinRepositoryAsync(ctx, graph.ProducerId);
        var feature = await SeedFeatureAsync(ctx, branchName: "feature/y");

        await using (var scope = ctx.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<WorkspacePushService>().UpdateCommitCountsAndUpstreamAfterPushAsync(
                ctx.WorkspaceId, feature, [new PushRepoPayload(graph.ProducerId, "graymoon-api", 1, [])], CancellationToken.None);
        }

        Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == "GetCommitCounts");
        var state = await ReadFeatureStateAsync(ctx, feature);
        Assert.Equal(0, state.OutgoingCommits);
        Assert.True(state.BranchHasUpstream);
    }

    [Fact]
    public async Task After_a_Workspace_push_the_upstream_is_still_mirrored_onto_the_link()
    {
        await using var ctx = await CreateContextAsync(new RecordingNuGetHandler());
        await ctx.UseDotNetDependencyProfileAsync();
        var graph = await SeedDependencyGraphAsync(ctx, matchConnector: true);
        RespondPushCommands(ctx);
        ctx.WorkerBridge.Respond("GetCommitCounts", new { outgoingCommits = 0, incomingCommits = 0 });
        await ctx.MutateLinkAsync(link => link.BranchHasUpstream = false);
        var special = await ctx.GetSpecialContextIdAsync();

        await using (var scope = ctx.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<WorkspacePushService>().UpdateCommitCountsAndUpstreamAfterPushAsync(
                ctx.WorkspaceId, special, [new PushRepoPayload(graph.ProducerId, "graymoon-api", 1, [])], CancellationToken.None);
        }

        var link = await ctx.ReadLinkAsync();
        Assert.True(link.BranchHasUpstream);
        Assert.Equal(0, link.OutgoingCommits);
        Assert.Contains(await ctx.ReadBranchesAsync(), b => b.IsRemote && b.BranchName == "origin/feature/x");
    }

    private static Action<WorkspaceOptions> FastPackageWait(double timeoutMinutesPerDependency)
        => options =>
        {
            options.PushWaitDependencyTimeoutMinutesPerDependency = timeoutMinutesPerDependency;
            options.PushWaitPollIntervalSeconds = 0.02;
            options.PushWaitTickMilliseconds = 10;
        };

    /// <summary>A Feature context on <paramref name="branchName"/> for the seeded (producer) repository, with its own state row.</summary>
    private static async Task<WorkspaceFeatureContextId> SeedFeatureAsync(SyncStateTestContext ctx, string branchName)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
            Name = "feature-y",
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
            WorktreePath = @"C:\Users\test\.graymoon\test-ws\features\feature-y\graymoon-api",
            State = WorkspaceFeatureRepositoryState.Ready,
            BaseCommitSha = "abc123",
            ParentBranchName = "main",
            CreatedAt = DateTime.UtcNow,
        });
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            BranchName = branchName,
            OutgoingCommits = 3,
            BranchHasUpstream = false,
            SyncStatus = RepoSyncStatus.InSync,
        });
        await db.SaveChangesAsync();
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    private static async Task<WorkspaceRepositoryContextState> ReadFeatureStateAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId feature)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.WorkspaceRepositoryContextStates.AsNoTracking().SingleAsync(s =>
            s.WorkspaceFeatureContextId == feature.Value && s.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
    }

    private sealed record LaneResult(int Count, IReadOnlyDictionary<int, string> RepoErrors, IReadOnlyDictionary<int, string> LevelErrors);

    private static HashSet<int> Ids(params int[] ids) => ids.ToHashSet();

    /// <summary>Hand-offs to the push lane that tell when the lane has finished its first level and asks for the next.</summary>
    private sealed class LevelHandOffs : ChannelReader<DependencyLevelCompletion>
    {
        private readonly Channel<DependencyLevelCompletion> _channel = Channel.CreateUnbounded<DependencyLevelCompletion>();
        private readonly TaskCompletionSource _firstLevelDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _taken;

        public ChannelWriter<DependencyLevelCompletion> Writer => _channel.Writer;

        public Task FirstLevelDone => _firstLevelDone.Task;

        public override bool TryRead(out DependencyLevelCompletion item)
        {
            if (_channel.Reader.TryRead(out item!))
            {
                _taken = true;
                return true;
            }

            if (_taken)
                _firstLevelDone.TrySetResult();
            return false;
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
            => _channel.Reader.WaitToReadAsync(cancellationToken);
    }

    /// <summary>Writes a repository's outgoing count the way another scope (the update lane) does.</summary>
    private static async Task SetOutgoingCommitsAsync(SyncStateTestContext ctx, int repositoryId, int outgoing)
    {
        var special = await ctx.GetSpecialContextIdAsync();
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == repositoryId);
        var state = await db.WorkspaceRepositoryContextStates.SingleOrDefaultAsync(s =>
            s.WorkspaceRepositoryId == link.WorkspaceRepositoryId && s.WorkspaceFeatureContextId == special.Value);
        if (state is null)
        {
            state = new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = special.Value,
                WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                SyncStatus = link.SyncStatus,
            };
            db.WorkspaceRepositoryContextStates.Add(state);
        }

        link.OutgoingCommits = outgoing;
        state.OutgoingCommits = outgoing;
        await db.SaveChangesAsync();
    }

    private static async Task<LaneResult> RunPushLaneAsync(SyncStateTestContext ctx, ChannelReader<DependencyLevelCompletion> levels)
    {
        var special = await ctx.GetSpecialContextIdAsync();
        var repoErrors = new ConcurrentDictionary<int, string>();
        var levelErrors = new ConcurrentDictionary<int, string>();
        await using var scope = ctx.CreateScope();
        var count = await scope.ServiceProvider.GetRequiredService<WorkspacePushService>().RunPushLaneAsync(
            ctx.WorkspaceId,
            special,
            levels,
            progress: null,
            onRepoError: (id, message) => repoErrors[id] = message,
            onLevelError: (level, message) => levelErrors[level] = message);
        return new LaneResult(count, repoErrors, levelErrors);
    }

    private static async Task<bool> CanRunPushLaneAsync(SyncStateTestContext ctx)
    {
        var special = await ctx.GetSpecialContextIdAsync();
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<WorkspacePushService>()
            .CanRunPushLaneAsync(ctx.WorkspaceId, special, maxLevel: null, CancellationToken.None);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(25);
        }
    }

    private static async Task PinRepositoryAsync(SyncStateTestContext ctx, int repositoryId)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == repositoryId);
        link.CheckedOutTag = "v1.0.0";
        await db.SaveChangesAsync();
    }

    private static Task<SyncStateTestContext> CreateContextAsync(
        RecordingNuGetHandler nuget,
        Action<WorkspaceOptions>? configureOptions = null)
        => SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            if (configureOptions != null)
                services.Configure(configureOptions);
            services.AddSingleton(new HttpClient(nuget));
            services.AddScoped<NuGetService>();
            services.AddScoped<PackageRegistrySyncService>();
            services.AddScoped<WorkspacePushService>();
            services.AddScoped<IPushLane>(sp => sp.GetRequiredService<WorkspacePushService>());
            services.AddScoped<PushOrchestrator>();
            services.AddScoped<WorkspacePushHandler>();
            services.AddScoped<BasicGitPushStrategy>();
            services.AddScoped<DotNetDependencyPushStrategy>();
            services.AddScoped<WorkspacePushStrategySelector>();
            services.AddScoped<IWorkspacePushOperations, WorkspacePushOperations>();
            services.AddSingleton<WorkspaceOperationOutcomeStore>();
            services.AddScoped<WorkspaceUndoPushHandler>();
            services.AddSingleton<AppBackgroundWorkStateService>();
            services.AddSingleton<WorkerSyncNotificationQueue>();
            services.AddSingleton<IWorkerSyncNotificationBarrier>(sp => sp.GetRequiredService<WorkerSyncNotificationQueue>());
            services.AddScoped<DependencyUpdateOrchestrator>();
            services.AddScoped<IDependencyUpdateLane>(sp => sp.GetRequiredService<DependencyUpdateOrchestrator>());
            services.AddScoped<UpdateAndPushOrchestrator>();
            services.AddScoped<IGitChangesWorkerClient, GitChangesWorkerClient>();
        });

    private sealed record DependencyGraph(int ProducerId, int ConsumerId);

    /// <summary>
    /// Producer (the seeded repository, level 1) publishes <see cref="PackageId"/>; a second repository (level 2)
    /// consumes it at a stale version. Both have unpushed commits. A NuGet connector exists; the producer project
    /// is matched to it only when <paramref name="matchConnector"/> is set.
    /// </summary>
    private static async Task<DependencyGraph> SeedDependencyGraphAsync(SyncStateTestContext ctx, bool matchConnector)
    {
        var special = await ctx.GetSpecialContextIdAsync();
        var factory = ctx.Resolve<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();

        var producerLink = await db.WorkspaceRepositories.Include(l => l.Repository).FirstAsync(l => l.RepositoryId == ctx.RepositoryId);
        var nugetConnector = new Connector
        {
            ConnectorName = "nuget-test",
            ConnectorType = ConnectorType.NuGet,
            ApiBaseUrl = NuGetIndexUrl,
            IsActive = true,
            IsHealthy = true,
        };
        db.Connectors.Add(nugetConnector);
        var consumer = new Repository
        {
            ConnectorId = producerLink.Repository!.ConnectorId,
            RepositoryName = ConsumerName,
            OrgName = "acme",
            Visibility = "Public",
            CloneUrl = $"https://github.com/acme/{ConsumerName}.git",
        };
        db.Repositories.Add(consumer);
        await db.SaveChangesAsync();

        producerLink.DependencyLevel = 1;
        db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = consumer.RepositoryId,
            GitVersion = "2.0.0",
            BranchName = "feature/x",
            DefaultBranchName = "main",
            OutgoingCommits = 1,
            BranchHasUpstream = true,
            DependencyLevel = 2,
            SyncStatus = RepoSyncStatus.InSync,
        });

        var producerProject = new WorkspaceProject
        {
            WorkspaceId = ctx.WorkspaceId,
            WorkspaceFeatureContextId = special.Value,
            RepositoryId = ctx.RepositoryId,
            ProjectName = "Acme.Api",
            PackageId = PackageId,
            ProjectType = ProjectType.Library,
            ProjectFilePath = "src/Api/Acme.Api.csproj",
            TargetFramework = "net10.0",
            MatchedConnectorId = matchConnector ? nugetConnector.ConnectorId : null,
        };
        var consumerProject = new WorkspaceProject
        {
            WorkspaceId = ctx.WorkspaceId,
            WorkspaceFeatureContextId = special.Value,
            RepositoryId = consumer.RepositoryId,
            ProjectName = "Acme.Web",
            ProjectType = ProjectType.Library,
            ProjectFilePath = "src/Web/Acme.Web.csproj",
            TargetFramework = "net10.0",
        };
        db.WorkspaceProjects.AddRange(producerProject, consumerProject);
        await db.SaveChangesAsync();

        db.ProjectDependencies.Add(new ProjectDependency
        {
            DependentProjectId = consumerProject.ProjectId,
            ReferencedProjectId = producerProject.ProjectId,
            Version = "0.9.0",
        });

        // Levels and counts live on the links; drop the context rows so the special Workspace falls back to them.
        db.WorkspaceRepositoryContextStates.RemoveRange(db.WorkspaceRepositoryContextStates);
        await db.SaveChangesAsync();
        return new DependencyGraph(ctx.RepositoryId, consumer.RepositoryId);
    }

    private static void RespondPushCommands(SyncStateTestContext ctx)
    {
        ctx.WorkerBridge.Respond("PushRepository", new { success = true });
        ctx.WorkerBridge.Respond("GetCommitCounts", new { outgoingCommits = 0, incomingCommits = 0, hasUpstream = true });
        ctx.WorkerBridge.Respond("DotnetRestore", new { success = true });
        ctx.WorkerBridge.Respond("EnsureWorkspace", new { success = true });
    }

    private static async Task<WorkspacePushPlan> GetPlanAsync(SyncStateTestContext ctx)
    {
        var special = await ctx.GetSpecialContextIdAsync();
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspacePushOperations>().GetPlanAsync(ctx.WorkspaceId, special);
    }

    private static async Task<OperationResult> PushAsync(
        SyncStateTestContext ctx,
        IReadOnlySet<int> repositoryIds,
        bool synchronizedPush,
        IReadOnlySet<string> requiredPackageIds,
        IReadOnlySet<int>? syncedRepoIds = null)
    {
        var special = await ctx.GetSpecialContextIdAsync();
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspacePushOperations>()
            .PushAsync(ctx.WorkspaceId, special, repositoryIds, synchronizedPush, requiredPackageIds, syncedRepoIds: syncedRepoIds);
    }

    private static async Task<(int All, int Synced)> RestoreAsync(SyncStateTestContext ctx)
    {
        var special = await ctx.GetSpecialContextIdAsync();
        var factory = ctx.Resolve<IDbContextFactory<AppDbContext>>();
        HashSet<int> repoIds;
        await using (var db = await factory.CreateDbContextAsync())
            repoIds = (await db.WorkspaceRepositories.Where(l => l.WorkspaceId == ctx.WorkspaceId).Select(l => l.RepositoryId).ToListAsync()).ToHashSet();

        await using var scope = ctx.CreateScope();
        var git = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
        var all = await git.RestoreAllWorkspacePackagesAsync(ctx.WorkspaceId, special, _ => { }, CancellationToken.None);
        var synced = await git.RestoreSyncedWorkspacePackagesAsync(ctx.WorkspaceId, special, repoIds, _ => { }, CancellationToken.None);
        return (all, synced);
    }

    private static List<JsonElement> PushCalls(SyncStateTestContext ctx)
        => ctx.WorkerBridge.Calls.Where(c => c.Command == "PushRepository").Select(c => Args(c.Args)).ToList();

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static void AssertCapabilities(JsonElement args, bool calculateVersion, bool discoverProjects)
    {
        var capabilities = args.GetProperty("capabilities");
        Assert.Equal(calculateVersion, capabilities.GetProperty("calculateRepositoryVersion").GetBoolean());
        Assert.Equal(discoverProjects, capabilities.GetProperty("discoverDotNetProjects").GetBoolean());
    }

    /// <summary>
    /// A NuGet v3 feed at <see cref="NuGetIndexUrl"/> that records every request. It lists
    /// <see cref="PublishedVersions"/> for every package; with none published, every package lookup is a 404.
    /// </summary>
    private sealed class RecordingNuGetHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _requests = new();

        public IReadOnlyList<string> PublishedVersions { get; init; } = [];

        /// <summary>The first this many package-index requests answer 404, so a package can appear after the opening sync.</summary>
        public int UnavailablePackageLookups { get; init; }

        public IReadOnlyList<string> Requests => _requests.ToList();

        /// <summary>The first this many package-index requests fail in transit (no HTTP answer at all).</summary>
        public int FailingPackageLookups { get; init; }

        public const string TransportError = "Connection reset by peer.";

        public int PackageLookups => Volatile.Read(ref _packageLookups);

        private int _packageLookups;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            _requests.Enqueue(url);
            if (url.Equals(NuGetIndexUrl, StringComparison.OrdinalIgnoreCase))
                return Json("""{"resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"https://nuget.test/flat/"}]}""");
            if (url.StartsWith("https://nuget.test/flat/", StringComparison.OrdinalIgnoreCase))
            {
                var lookup = Interlocked.Increment(ref _packageLookups);
                if (lookup <= FailingPackageLookups)
                    throw new HttpRequestException(TransportError);
                if (lookup > UnavailablePackageLookups && PublishedVersions.Count > 0)
                    return Json(JsonSerializer.Serialize(new { versions = PublishedVersions }));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(string body)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
