using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// A read that the App asked for and that brought no answer makes the stored result not known: an old "clean" must not look like a new one.
/// The scanner, the write queue, the handler and the attribution by path are the real ones; only the answers of the Worker are canned.
/// </summary>
public sealed class GitChangesFailedReadTests
{
    [Fact]
    public async Task A_read_without_an_answer_makes_the_last_good_result_not_known_and_keeps_its_files()
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));

        await rig.ScanAsync(NoAnswer);

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal("Worker command timed out.", row!.LastErrorMessage);
        Assert.NotNull(row.LastErrorCode);
        Assert.Equal((100L, 100L, 1, 1, "main"), (row.SnapshotVersion, row.ContentVersion, row.PathCount, row.ChangedCount, row.BranchName));
        Assert.Equal(["a.txt"], await rig.FilesAsync(rig.Workspace));
    }

    [Fact]
    public async Task A_read_that_throws_on_the_way_is_a_failed_read()
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));

        await rig.ScanAsync(() => throw new InvalidOperationException("The line broke."));

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal(("The line broke.", 100L), (row!.LastErrorMessage, row.SnapshotVersion));
    }

    /// <summary>The row has zeros and no version: whoever reads it must not take them for a result.</summary>
    [Fact]
    public async Task A_first_read_without_an_answer_is_stored_as_a_row_without_a_result_and_the_next_good_read_completes_it()
    {
        await using var rig = await ReadRig.CreateAsync();

        await rig.ScanAsync(NoAnswer);

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((false, 0L, (long?)null, (int?)null), (row!.HasResult, row.SnapshotVersion, row.ContentVersion, row.PathCount));
        Assert.NotNull(row.LastErrorCode);

        await rig.ScanAsync(Good(100, "a.txt"));
        row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((true, 100L, 1, null, null, null), (row!.HasResult, row.SnapshotVersion, row.PathCount, row.LastErrorCode, row.LastErrorMessage, row.LastErrorVersion));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_read_changes_only_the_context_of_its_folder(bool isFeature)
    {
        await using var rig = await ReadRig.CreateAsync();
        var feature = await rig.AddFeatureAsync("other");
        await rig.ScanAsync(Good(100, "main.txt"));
        await rig.ScanAsync(Good(200, "feature.txt"), feature);
        var (failed, other) = isFeature ? (feature, rig.Workspace) : (rig.Workspace, feature);
        var before = await rig.RowAsync(other);

        await rig.ScanAsync(NoAnswer, failed);

        Assert.NotNull((await rig.RowAsync(failed))!.LastErrorCode);
        Assert.Equivalent(before, await rig.RowAsync(other), strict: true);
        Assert.Equal(["main.txt"], await rig.FilesAsync(rig.Workspace));
        Assert.Equal(["feature.txt"], await rig.FilesAsync(feature));
    }

    /// <summary>The state is not known then for another reason, which the bridge tells, and the next good read ends it.</summary>
    [Theory]
    [InlineData("away")]
    [InlineData("replaced")]
    [InlineData("paused")]
    [InlineData("paused for a moment")]
    public async Task A_read_that_ended_with_the_connection_or_in_a_pause_is_not_a_failed_read(string what)
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));
        var pause = rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>();

        await rig.ScanAsync(() =>
        {
            if (what == "away")
                rig.Ctx.WorkerBridge.IsWorkerConnected = false;
            else if (what == "replaced")
                rig.Ctx.Resolve<WorkerConnectionTracker>().OnWorkerConnected("new");
            else if (pause.Pause(rig.Ctx.WorkspaceId, rig.Workspace.Value) is var lease && what != "paused")
                lease.Dispose();
            return Task.FromResult(NoAnswer);
        });

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((100L, null, null), (row!.SnapshotVersion, row.LastErrorCode, row.LastErrorVersion));
    }

    [Fact]
    public async Task A_read_that_its_caller_cancelled_is_not_a_failed_read()
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.ScanAsync(
            async () =>
            {
                await cancel.CancelAsync();
                cancel.Token.ThrowIfCancellationRequested();
                return NoAnswer;
            },
            cancellationToken: cancel.Token));

        Assert.Null((await rig.RowAsync(rig.Workspace))!.LastErrorCode);
    }

    /// <summary>The watcher of the Worker read the folder while the App waited in vain.</summary>
    [Fact]
    public async Task A_good_read_that_was_stored_while_the_App_waited_stays_known()
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));

        await rig.ScanAsync(async () =>
        {
            await rig.PushAsync(105, "b.txt");
            return NoAnswer;
        });

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((105L, null), (row!.SnapshotVersion, row.LastErrorCode));
    }

    [Fact]
    public async Task The_late_answer_of_the_same_read_makes_the_state_known_again()
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));
        await rig.ScanAsync(NoAnswer);

        await rig.PushAsync(105, "a.txt");

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((105L, null, null), (row!.SnapshotVersion, row.LastErrorCode, row.LastErrorVersion));
    }

    /// <summary>The Worker reports it with the version of its scan. Stored here too it would have a second version.</summary>
    [Fact]
    public async Task A_failure_that_the_Worker_answered_is_not_stored_by_the_scan()
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));

        await rig.ScanAsync(new WorkerCommandResponse(true, new { success = false, errorCode = "TooManyChanges", errorMessage = "Too many." }, null));

        Assert.Null((await rig.RowAsync(rig.Workspace))!.LastErrorCode);
    }

    [Fact]
    public async Task A_good_answer_that_could_not_be_stored_is_not_a_failed_read()
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));
        rig.Attribution.FailuresLeft = 1;

        await rig.ScanAsync(Good(110, "b.txt"));

        Assert.Equal(0, rig.Attribution.FailuresLeft);
        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((100L, null), (row!.SnapshotVersion, row.LastErrorCode));
    }

    [Fact]
    public async Task A_failure_that_the_Worker_reports_is_stored_through_the_hub()
    {
        await using var rig = await ReadRig.CreateAsync();
        await rig.ScanAsync(Good(100, "a.txt"));

        await rig.ReportFailureAsync(103, "TooManyChanges", "Too many changes.");

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((100L, "TooManyChanges", "Too many changes.", 103L), (row!.SnapshotVersion, row.LastErrorCode, row.LastErrorMessage, row.LastErrorVersion));
        Assert.Equal(["a.txt"], await rig.FilesAsync(rig.Workspace));
    }

    private static readonly WorkerCommandResponse NoAnswer = new(false, null, "Worker command timed out.");

    private static WorkerCommandResponse Good(long version, params string[] files) =>
        new(true, new { success = true, snapshot = Snapshot(version, files) }, null);

    private static GitChangeSnapshot Snapshot(long version, string[] files) => new()
    {
        Version = version, BranchName = "main", HeadCommit = "abc123", ScannedAt = DateTimeOffset.UnixEpoch,
        Changes = [.. files.Select(f => new GitChangeEntry { Path = f, WorktreeChange = GitChangeKind.Modified })],
    };

    /// <summary>The real attribution, which is the first step of storing. It fails when a test asks for it.</summary>
    private sealed class Attributor(WorkspaceHookContextAttributor inner, AttributionFailures failures) : IWorkspaceHookContextAttributor
    {
        public Task<WorkspaceFeatureContextId?> ResolveAsync(
            int workspaceId, int repositoryId, string? repositoryPath, int? claimedContextId = null, CancellationToken cancellationToken = default)
        {
            if (failures.FailuresLeft == 0)
                return inner.ResolveAsync(workspaceId, repositoryId, repositoryPath, claimedContextId, cancellationToken);
            failures.FailuresLeft--;
            throw new InvalidOperationException("Storing failed.");
        }
    }

    private sealed class AttributionFailures
    {
        public int FailuresLeft { get; set; }
    }

    private sealed class ReadRig : IAsyncDisposable
    {
        private WorkspaceGitChangesWriteQueue _queue = null!;

        public required SyncStateTestContext Ctx { get; init; }
        public WorkspaceFeatureContextId Workspace { get; private set; }
        public GitChangesWorkspaceScanner Scanner { get; private set; } = null!;
        public AttributionFailures Attribution => Ctx.Resolve<AttributionFailures>();

        public static async Task<ReadRig> CreateAsync()
        {
            var ctx = await SyncStateTestContext.CreateAsync(configureServices: services =>
            {
                services.AddScoped<IGitChangesWorkerClient, GitChangesWorkerClient>();
                services.AddSingleton<IGitChangesLineStatsRefresh, NoopGitChangesLineStatsRefresh>();
                services.AddScoped<GitChangesSnapshotPushHandler>();
                services.AddSingleton<WorkspaceGitChangesWriteQueue>();
                services.AddSingleton<AttributionFailures>();
                services.AddScoped<WorkspaceHookContextAttributor>();
                services.AddScoped<IWorkspaceHookContextAttributor, Attributor>();
            });
            var rig = new ReadRig { Ctx = ctx, Workspace = await ctx.GetSpecialContextIdAsync() };
            rig._queue = ctx.Resolve<WorkspaceGitChangesWriteQueue>();
            rig.Scanner = ActivatorUtilities.CreateInstance<GitChangesWorkspaceScanner>(ctx.Resolve<IServiceProvider>());
            await rig._queue.StartAsync(CancellationToken.None);
            return rig;
        }

        /// <summary>Returns after what came of the scan is stored.</summary>
        public Task ScanAsync(WorkerCommandResponse answer, WorkspaceFeatureContextId? context = null) => ScanAsync(() => Task.FromResult(answer), context);

        public Task ScanAsync(
            Func<Task<WorkerCommandResponse>> answer, WorkspaceFeatureContextId? context = null, CancellationToken cancellationToken = default)
        {
            Ctx.WorkerBridge.RespondAsync("GetGitChangeStatus", (_, _) => answer());
            return Scanner.ScanWorkspaceAsync(Ctx.WorkspaceId, context ?? Workspace, cancellationToken, persistImmediately: true);
        }

        /// <summary>A snapshot of the main checkout that nobody asked for.</summary>
        public async Task PushAsync(long version, params string[] files) =>
            await _queue.EnqueueAndWaitAsync(new GitChangesSnapshotNotification
            {
                WorkspaceId = Ctx.WorkspaceId, RepositoryId = Ctx.RepositoryId, RepositoryPath = await PathAsync(), Snapshot = Snapshot(version, files),
            });

        public async Task ReportFailureAsync(long version, string code, string message)
        {
            var path = await PathAsync();
            GitChangesScanFailedNotification Failure(long of) => new()
            {
                WorkspaceId = Ctx.WorkspaceId, RepositoryId = Ctx.RepositoryId, RepositoryPath = path, Version = of, ErrorCode = code, ErrorMessage = message,
            };
            // What this call does not use is not given.
            using var hub = new WorkerHub(
                Ctx.Resolve<WorkerConnectionTracker>(), null!, null!, _queue, Ctx.Resolve<WorkspaceGitChangesListening>(), null!, null!, null!, NullLogger<WorkerHub>.Instance);
            await hub.GitChangesScanFailed(Failure(version));
            // An older one is dropped, but it ends after the one before it.
            await _queue.EnqueueAndWaitAsync(Failure(version - 1));
        }

        private async Task<string> PathAsync()
        {
            await using var scope = Ctx.CreateScope();
            return Assert.Single(await GitChangesMonitorTargets.ResolveAsync(
                scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>(),
                Ctx.WorkspaceId, Workspace, repositoryIds: null, CancellationToken.None)).RepositoryPath;
        }

        public async Task<WorkspaceFeatureContextId> AddFeatureAsync(string name)
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var feature = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, Ctx.WorkspaceId, name);
            await WorkspaceRoleTestHelpers.AddFeatureRowAsync(db, feature, Ctx.WorkspaceRepositoryId, $@"C:\Users\test\.graymoon\test-ws\features\{name}\graymoon-api");
            return feature;
        }

        public async Task<WorkspaceGitContextRepositoryStatus?> RowAsync(WorkspaceFeatureContextId context)
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            return await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleOrDefaultAsync(s => s.WorkspaceFeatureContextId == context.Value);
        }

        public async Task<List<string>> FilesAsync(WorkspaceFeatureContextId context)
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            return await db.WorkspaceGitContextChangeEntries.Where(e => e.WorkspaceFeatureContextId == context.Value).Select(e => e.Path).ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _queue.StopAsync(CancellationToken.None);
            await Ctx.DisposeAsync();
        }
    }
}
