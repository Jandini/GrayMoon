using GrayMoon.App.Data;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// No status scan reaches a context whose Git Changes monitoring is paused, whoever asks for it. Opening Git Changes
/// while a Feature was created scanned its unfinished worktrees; the snapshots that followed locked the database and
/// the creation failed (docs/critical-fixes/2026-12-24-feature-create-database-table-locked.md in the Workspace).
/// The scanner, the pause and the Worker client are the real ones; only the Worker's answers are canned.
/// </summary>
public sealed class GitChangesPausedContextScanTests
{
    // Contexts are listed by Feature name after the special Workspace, so when the second Feature was asked for, the
    // paused one has had its turn.
    private const string PausedFeature = "a-paused";
    private const string OpenFeature = "b-open";
    private const string SpecialWorkspace = "test-ws";

    [Fact]
    public async Task Workspace_line_count_refresh_leaves_a_paused_context_out_and_scans_the_others()
    {
        await using var rig = await ScanRig.CreateAsync();
        var refresh = rig.CreateLineStatsRefresh();
        using var lease = refresh.Subscribe(rig.WorkspaceId);
        using var pause = rig.Pause.Pause(rig.WorkspaceId, rig.PausedContextId.Value);

        refresh.RequestWorkspace(rig.WorkspaceId);
        await Wait.UntilAsync(() => rig.ScannedContexts().Contains(OpenFeature));

        Assert.Equal([SpecialWorkspace, OpenFeature], rig.ScannedContexts());
    }

    [Fact]
    public async Task Repository_line_count_refresh_leaves_a_paused_context_out_and_scans_the_others()
    {
        await using var rig = await ScanRig.CreateAsync();
        var refresh = rig.CreateLineStatsRefresh();
        using var lease = refresh.Subscribe(rig.WorkspaceId);
        using var pause = rig.Pause.Pause(rig.WorkspaceId, rig.PausedContextId.Value);

        refresh.RequestRepository(rig.WorkspaceId, rig.RepositoryId);
        await Wait.UntilAsync(() => rig.ScannedContexts().Contains(OpenFeature));

        Assert.Equal([SpecialWorkspace, OpenFeature], rig.ScannedContexts());
    }

    /// <summary>The request a stored snapshot makes: it names the context the snapshot belongs to.</summary>
    [Fact]
    public async Task Repository_line_count_refresh_of_a_paused_context_sends_nothing()
    {
        await using var rig = await ScanRig.CreateAsync();
        var refresh = rig.CreateLineStatsRefresh();
        using var lease = refresh.Subscribe(rig.WorkspaceId);
        using var pause = rig.Pause.Pause(rig.WorkspaceId, rig.PausedContextId.Value);

        refresh.RequestRepository(rig.WorkspaceId, rig.RepositoryId, rig.PausedContextId);
        await Wait.UntilAsync(() => rig.Scanner.Completed == 1);
        Assert.Empty(rig.ScannedContexts());

        refresh.RequestRepository(rig.WorkspaceId, rig.RepositoryId, rig.OpenContextId);
        await Wait.UntilAsync(() => rig.Scanner.Completed == 2);
        Assert.Equal([OpenFeature], rig.ScannedContexts());
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("one repository")]
    [InlineData("repository list")]
    public async Task Direct_scan_of_a_paused_context_sends_nothing_until_the_pause_ends(string scope)
    {
        await using var rig = await ScanRig.CreateAsync();

        using (rig.Pause.Pause(rig.WorkspaceId, rig.PausedContextId.Value))
        {
            await ScanAsync(rig, rig.PausedContextId, scope);
            await ScanAsync(rig, rig.OpenContextId, scope);
            Assert.Equal([OpenFeature], rig.ScannedContexts());
        }

        await ScanAsync(rig, rig.PausedContextId, scope);
        Assert.Equal([OpenFeature, PausedFeature], rig.ScannedContexts());
    }

    private static Task ScanAsync(ScanRig rig, WorkspaceFeatureContextId contextId, string scope) => scope switch
    {
        "workspace" => rig.RealScanner.ScanWorkspaceAsync(rig.WorkspaceId, contextId, CancellationToken.None),
        "one repository" => rig.RealScanner.ScanWorkspaceAsync(
            rig.WorkspaceId, contextId, CancellationToken.None, repositoryId: rig.RepositoryId),
        "repository list" => rig.RealScanner.ScanRepositoriesAsync(
            rig.WorkspaceId, contextId, [rig.RepositoryId], CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    private sealed class ScanRig : IAsyncDisposable
    {
        private readonly SyncStateTestContext _ctx;

        private ScanRig(SyncStateTestContext ctx, WorkspaceFeatureContextId paused, WorkspaceFeatureContextId open)
        {
            _ctx = ctx;
            PausedContextId = paused;
            OpenContextId = open;
            Pause = ctx.Resolve<IWorkspaceGitChangesMonitoringPause>();
            // Built by the container, so it gets the same pause the tests hold as soon as it asks for one.
            RealScanner = ActivatorUtilities.CreateInstance<GitChangesWorkspaceScanner>(ctx.Resolve<IServiceProvider>());
            Scanner = new CountingScanner(RealScanner);
        }

        public int WorkspaceId => _ctx.WorkspaceId;
        public int RepositoryId => _ctx.RepositoryId;
        public WorkspaceFeatureContextId PausedContextId { get; }
        public WorkspaceFeatureContextId OpenContextId { get; }
        public IWorkspaceGitChangesMonitoringPause Pause { get; }
        public IGitChangesWorkspaceScanner RealScanner { get; }
        public CountingScanner Scanner { get; }

        public static async Task<ScanRig> CreateAsync()
        {
            var ctx = await SyncStateTestContext.CreateAsync(configureServices: services =>
            {
                services.AddScoped<IGitChangesWorkerClient, GitChangesWorkerClient>();
                services.AddSingleton<WorkspaceGitChangesWriteQueue, DiscardingWriteQueue>();
            });
            ctx.WorkerBridge.Respond("GetGitChangeStatus", new
            {
                success = true,
                snapshot = new GitChangeSnapshot
                {
                    Version = 1,
                    BranchName = "main",
                    Changes = [],
                    ScannedAt = DateTimeOffset.UnixEpoch,
                },
            });

            await ctx.GetSpecialContextIdAsync();
            await using var scope = ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var paused = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, PausedFeature);
            var open = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, OpenFeature);
            foreach (var (context, name) in new[] { (paused, PausedFeature), (open, OpenFeature) })
                await WorkspaceRoleTestHelpers.AddFeatureRowAsync(db, context, ctx.WorkspaceRepositoryId, $@"C:\Users\test\.graymoon\test-ws\features\{name}\graymoon-api");
            return new ScanRig(ctx, paused, open);
        }

        public GitChangesLineStatsRefresh CreateLineStatsRefresh() => new(
            Scanner,
            _ctx.Resolve<IServiceScopeFactory>(),
            Options.Create(new GitChangesOptions { WatcherDebounceMilliseconds = 0 }),
            NullLogger<GitChangesLineStatsRefresh>.Instance,
            TimeProvider.System);

        /// <summary>The context folder of every status command the Worker got, in order.</summary>
        public IReadOnlyList<string> ScannedContexts() =>
            [.. WorkerCommandCounts.Of(_ctx.WorkerBridge).ArgValues("GetGitChangeStatus", "workspaceName").Select(name => name!)];

        public ValueTask DisposeAsync() => _ctx.DisposeAsync();
    }

    /// <summary>Counts finished scans, so a test can wait for one that sends nothing.</summary>
    private sealed class CountingScanner(IGitChangesWorkspaceScanner inner) : IGitChangesWorkspaceScanner
    {
        private int _completed;

        public int Completed => Volatile.Read(ref _completed);

        public async Task<GitChangesScanOutcome> ScanWorkspaceAsync(
            int workspaceId,
            WorkspaceFeatureContextId contextId,
            CancellationToken cancellationToken,
            Action<GitChangesWorkspaceScanProgress>? onProgress = null,
            bool includeLineStats = false,
            int? repositoryId = null,
            bool persistImmediately = false)
        {
            var outcome = await inner.ScanWorkspaceAsync(
                workspaceId, contextId, cancellationToken, onProgress, includeLineStats, repositoryId, persistImmediately);
            Interlocked.Increment(ref _completed);
            return outcome;
        }
    }

    private sealed class DiscardingWriteQueue(IServiceScopeFactory scopeFactory)
        : WorkspaceGitChangesWriteQueue(scopeFactory, NullLogger<WorkspaceGitChangesWriteQueue>.Instance)
    {
        public override bool Enqueue(GitChangesSnapshotNotification notification, ListeningPoint heardAt = default) => true;

        public override Task EnqueueAndWaitAsync(
            GitChangesSnapshotNotification notification, CancellationToken cancellationToken = default, ListeningPoint heardAt = default)
            => Task.CompletedTask;
    }
}
