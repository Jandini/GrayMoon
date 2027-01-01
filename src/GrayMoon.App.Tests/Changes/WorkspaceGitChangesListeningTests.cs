using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// Which stored scan is from after the last time when nobody listened to its checkout. The scanner, the hub, the queue, the handler and the
/// reader are the real ones; only the answers of the Worker are canned.
/// </summary>
public sealed class WorkspaceGitChangesListeningTests
{
    [Theory]
    [InlineData("connection")]
    [InlineData("pause")]
    public async Task A_scan_that_was_asked_for_before_a_break_and_stored_after_it_is_from_before_it(string what)
    {
        await using var rig = await ListeningRig.CreateAsync();
        await rig.ScanAsync();
        var before = await rig.GapAsync();

        rig.WhileScanning = () =>
        {
            rig.Break(what);
            return Task.CompletedTask;
        };
        await rig.ScanAsync();
        Assert.Null(await rig.GapAsync());

        rig.WhileScanning = () => Task.CompletedTask;
        var published = rig.Published;
        await rig.ScanAsync();
        var after = await rig.GapAsync();
        Assert.True(after is not null && before is not null && after != before);
        Assert.Equal(published + 1, rig.Published);
    }

    [Fact]
    public async Task What_the_old_connection_still_sends_is_from_before_the_new_one()
    {
        await using var rig = await ListeningRig.CreateAsync();
        await rig.ScanAsync();
        var before = await rig.GapAsync();
        rig.Worker.OnWorkerConnected("new");

        await rig.PushAsync("old", ++rig.Version);
        Assert.Null(await rig.GapAsync());

        await rig.PushAsync("new", ++rig.Version);
        var after = await rig.GapAsync();
        Assert.True(after is not null && after != before);
    }

    /// <summary>The newest connection can be the first that ends. Commands then go to the older one again.</summary>
    [Fact]
    public async Task The_connection_that_is_left_is_heard_again_when_the_newer_one_ends_first()
    {
        await using var rig = await ListeningRig.CreateAsync();
        rig.Worker.OnWorkerConnected("new");
        await rig.ScanAsync();
        var before = await rig.GapAsync();
        rig.Worker.OnWorkerDisconnected("new");
        Assert.Null(await rig.GapAsync());

        await rig.PushAsync("old", ++rig.Version);

        var after = await rig.GapAsync();
        Assert.True(after is not null && after != before);
    }

    /// <summary>
    /// The Worker pushes what it scanned, and the same snapshot is the answer to who asked. The push says nothing about a pause; the answer
    /// is a duplicate, and is what tells it.
    /// </summary>
    [Fact]
    public async Task After_a_pause_the_answer_to_a_scan_counts_also_when_its_push_was_stored_first()
    {
        await using var rig = await ListeningRig.CreateAsync();
        await rig.ScanAsync();
        rig.Break("pause");

        await rig.PushAsync("old", ++rig.Version);
        Assert.Null(await rig.GapAsync());

        rig.Version++;
        rig.WhileScanning = () => rig.PushAsync("old", rig.Version);
        var published = rig.Published;
        await rig.ScanAsync(isNewVersion: false);
        Assert.NotNull(await rig.GapAsync());
        Assert.Equal(published + 2, rig.Published);
    }

    [Fact]
    public async Task A_newer_push_that_takes_the_place_of_a_waiting_answer_keeps_what_the_answer_proved()
    {
        await using var rig = await ListeningRig.CreateAsync(isStoring: false);
        rig.Break("pause");
        await rig.Scanner.ScanWorkspaceAsync(rig.Ctx.WorkspaceId, rig.Context, CancellationToken.None);
        rig.Send("old", ++rig.Version);

        await rig.StoreAsync();

        Assert.NotNull(await rig.GapAsync());
    }

    [Fact]
    public async Task A_status_that_was_read_before_a_newer_one_was_heard_is_not_taken_for_it()
    {
        await using var rig = await ListeningRig.CreateAsync();
        var listening = rig.Ctx.Resolve<WorkspaceGitChangesListening>();
        listening.Note(1, 2, version: 10, listening.Now(1));
        Assert.NotNull(listening.GapOf(1, 2, 10));

        rig.Break("connection");
        listening.Note(1, 2, version: 11, listening.Now(1));

        Assert.Null(listening.GapOf(1, 2, 10));
        Assert.NotNull(listening.GapOf(1, 2, 11));
        Assert.NotNull(listening.GapOf(1, 2, 12));
        Assert.Null(listening.GapOf(1, 2, null));
        Assert.Null(listening.GapOf(1, 3, 11));
        Assert.Null(listening.GapOf(4, 2, 11));
    }

    /// <summary>Two contexts have the same repositories, and the script compares the texts without looking at the context.</summary>
    [Fact]
    public async Task The_text_differs_between_contexts_and_between_the_two_kinds_of_breaks()
    {
        await using var rig = await ListeningRig.CreateAsync();
        var listening = rig.Ctx.Resolve<WorkspaceGitChangesListening>();
        string Gap(int context)
        {
            listening.Note(context, 2, 10, listening.Now(context));
            return listening.GapOf(context, 2, 10)!;
        }

        var start = Gap(7);
        rig.Pause.Pause(rig.Ctx.WorkspaceId, 7).Dispose();
        rig.Worker.OnWorkerConnected("new");

        Assert.Equal(["7:1.0", "7:2.1", "8:2.0"], [start, Gap(7), Gap(8)]);
    }

    /// <summary>A Feature is removed while its own context is paused, a Workspace after its pauses ended.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_is_kept_for_a_context_that_is_gone(bool isPaused)
    {
        await using var rig = await ListeningRig.CreateAsync();
        var listening = rig.Ctx.Resolve<WorkspaceGitChangesListening>();
        var pause = (WorkspaceGitChangesMonitoringPause)rig.Pause;
        pause.Pause(rig.Ctx.WorkspaceId, 7).Dispose();
        listening.Note(7, 2, 10, listening.Now(7));
        Assert.Equal(1, pause.KeptContexts);

        var lease = isPaused ? pause.Pause(rig.Ctx.WorkspaceId, 7) : null;
        listening.ForgetContext(7);
        lease?.Dispose();

        Assert.Equal(0, pause.KeptContexts);
        Assert.False(pause.IsPaused(7));
        Assert.Null(listening.GapOf(7, 2, 10));
    }

    /// <summary>The status was stored just before the context went, and is noted after everything about the context was forgotten.</summary>
    [Fact]
    public async Task A_status_that_is_noted_after_its_context_went_leaves_nothing()
    {
        await using var rig = await ListeningRig.CreateAsync();
        var listening = rig.Ctx.Resolve<WorkspaceGitChangesListening>();
        rig.Committed.Action = async () =>
        {
            rig.Committed.Action = null;
            await using var scope = rig.Ctx.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == rig.Context.Value).ExecuteDeleteAsync());
            listening.ForgetContext(rig.Context.Value);
        };

        await rig.ScanAsync();

        Assert.Null(rig.Committed.Action);
        Assert.Null(listening.GapOf(rig.Context.Value, rig.Ctx.RepositoryId, rig.Version));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_status_is_told_also_when_the_look_for_its_context_fails(bool isDuplicate)
    {
        await using var rig = await ListeningRig.CreateAsync();
        if (isDuplicate)
        {
            // Stored without a pair, so that the scan brings the same version with something new about it.
            rig.Version++;
            await rig.PushAsync("closed", rig.Version);
        }

        rig.Look.IsFailing = true;
        var published = rig.Published;
        await rig.ScanAsync(isNewVersion: !isDuplicate);

        Assert.Equal(1, rig.Look.Failed);
        Assert.Equal(published + 1, rig.Published);
        rig.Look.IsFailing = false;
        Assert.NotNull(await rig.GapAsync());
    }

    private sealed class ListeningRig : IAsyncDisposable
    {
        private FollowedQueue _queue = null!;
        private string _path = null!;

        public required SyncStateTestContext Ctx { get; init; }
        public required AtCommit Committed { get; init; }
        public required ContextLook Look { get; init; }
        public WorkspaceFeatureContextId Context { get; private set; }
        public GitChangesWorkspaceScanner Scanner { get; private set; } = null!;
        public Func<Task> WhileScanning { get; set; } = () => Task.CompletedTask;
        public long Version { get; set; } = 100;
        public int Published { get; private set; }
        public WorkerConnectionTracker Worker => Ctx.Resolve<WorkerConnectionTracker>();
        public IWorkspaceGitChangesMonitoringPause Pause => Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>();

        public static async Task<ListeningRig> CreateAsync(bool isStoring = true)
        {
            var committed = new AtCommit();
            var look = new ContextLook();
            var ctx = await SyncStateTestContext.CreateAsync(configureDb: o => o.AddInterceptors(committed, look), configureServices: services =>
            {
                services.AddScoped<IGitChangesWorkerClient, GitChangesWorkerClient>();
                services.AddSingleton<IGitChangesLineStatsRefresh, NoopGitChangesLineStatsRefresh>();
                services.AddScoped<GitChangesSnapshotPushHandler>();
                services.AddSingleton<FollowedQueue>();
                services.AddSingleton<WorkspaceGitChangesWriteQueue>(provider => provider.GetRequiredService<FollowedQueue>());
            });
            var rig = new ListeningRig { Ctx = ctx, Committed = committed, Look = look, Context = await ctx.GetSpecialContextIdAsync() };
            rig._queue = ctx.Resolve<FollowedQueue>();
            rig.Scanner = ActivatorUtilities.CreateInstance<GitChangesWorkspaceScanner>(ctx.Resolve<IServiceProvider>());
            ctx.WorkerBridge.RespondAsync("GetGitChangeStatus", async (_, _) =>
            {
                await rig.WhileScanning();
                return new WorkerCommandResponse(
                    true, System.Text.Json.JsonSerializer.SerializeToElement(new { success = true, snapshot = Snapshot(rig.Version) }), null);
            });
            ctx.Resolve<IWorkspaceGitChangesNotifier>().Changed += (_, _) => rig.Published++;
            rig.Worker.OnWorkerConnected("old");
            await using var scope = ctx.CreateScope();
            rig._path = Assert.Single(await GitChangesMonitorTargets.ResolveAsync(
                scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>(),
                ctx.WorkspaceId, rig.Context, repositoryIds: null, CancellationToken.None)).RepositoryPath;
            if (isStoring)
                await rig._queue.StartAsync(CancellationToken.None);
            return rig;
        }

        public void Break(string what)
        {
            if (what == "pause")
            {
                Pause.Pause(Ctx.WorkspaceId, Context.Value).Dispose();
                return;
            }

            Worker.OnWorkerConnected("new");
            Worker.OnWorkerDisconnected("old");
        }

        /// <summary>The checkout is always the same: the scan finds nothing new.</summary>
        public Task ScanAsync(bool isNewVersion = true)
        {
            if (isNewVersion)
                Version++;
            return Scanner.ScanWorkspaceAsync(Ctx.WorkspaceId, Context, CancellationToken.None, persistImmediately: true);
        }

        public void Send(string connectionId, long version)
        {
            // What this call does not use is not given.
            using var hub = new WorkerHub(
                Worker, null!, null!, _queue, Ctx.Resolve<WorkspaceGitChangesListening>(), null!, null!, null!, NullLogger<WorkerHub>.Instance)
            {
                Context = new Caller(connectionId),
            };
            hub.GitChangesSnapshotUpdated(new GitChangesSnapshotNotification
            {
                WorkspaceId = Ctx.WorkspaceId, RepositoryId = Ctx.RepositoryId, RepositoryPath = _path, Snapshot = Snapshot(version),
            }).GetAwaiter().GetResult();
        }

        /// <summary>Waits for the end of the handler, not for what it publishes: it still asks the database after that.</summary>
        public async Task PushAsync(string connectionId, long version)
        {
            var published = Published;
            Send(connectionId, version);
            await _queue.LastPush.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(Published > published, "The snapshot was handled, but nothing was published.");
        }

        public async Task StoreAsync()
        {
            var published = Published;
            await _queue.StartAsync(CancellationToken.None);
            await Wait.UntilAsync(() => Published > published);
        }

        /// <summary>As the browser gets it with the list.</summary>
        public async Task<string?> GapAsync() =>
            (await ActivatorUtilities.CreateInstance<PendingFilesReader>(Ctx.Resolve<IServiceProvider>())
                .ReadAsync(Ctx.WorkspaceId, Context.Value, Ctx.RepositoryId, CancellationToken.None))!.Gap;

        private static GitChangeSnapshot Snapshot(long version) =>
            new() { Version = version, BranchName = "main", HeadCommit = Rig.Sha("head"), Changes = [], ScannedAt = DateTimeOffset.UnixEpoch };

        public async ValueTask DisposeAsync()
        {
            await _queue.StopAsync(CancellationToken.None);
            await Ctx.DisposeAsync();
        }
    }

    /// <summary>The real queue, which also keeps when the last snapshot that the hub gave it is done.</summary>
    private sealed class FollowedQueue(IServiceScopeFactory scopeFactory, ILogger<WorkspaceGitChangesWriteQueue> logger)
        : WorkspaceGitChangesWriteQueue(scopeFactory, logger)
    {
        public Task LastPush { get; private set; } = Task.CompletedTask;

        public override bool Enqueue(GitChangesSnapshotNotification notification, ListeningPoint heardAt = default)
        {
            LastPush = EnqueueAndWaitAsync(notification, CancellationToken.None, heardAt);
            // Failed at once: the queue is stopped.
            return !LastPush.IsFaulted;
        }
    }

    private sealed class AtCommit : DbTransactionInterceptor
    {
        public Func<Task>? Action { get; set; }

        public override async Task TransactionCommittedAsync(
            System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Action is { } action)
                await action();
        }
    }

    /// <summary>Lets only the question fail whether a context exists.</summary>
    private sealed class ContextLook : DbCommandInterceptor
    {
        public bool IsFailing { get; set; }
        public int Failed { get; private set; }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (IsFailing && command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal)
                && command.CommandText.Contains("\"WorkspaceFeatureContexts\"", StringComparison.Ordinal))
            {
                Failed++;
                throw new InvalidOperationException("The look failed.");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class Caller(string connectionId) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => null;
        public override System.Security.Claims.ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }
}
