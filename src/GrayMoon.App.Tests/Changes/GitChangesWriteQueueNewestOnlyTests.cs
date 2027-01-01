using GrayMoon.App.Hubs;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// Of the snapshots waiting to be stored only the newest of each checkout is stored, and everybody who waits for one
/// of them is answered: when it is stored, when storing it fails, and when the App stops.
/// </summary>
public sealed class GitChangesWriteQueueNewestOnlyTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Only_the_newest_waiting_snapshot_is_stored_and_all_callers_complete()
    {
        await using var rig = await Rig.StartBlockedAsync();
        var callers = new[] { rig.WaitForAsync("a", 2), rig.WaitForAsync("a", 5), rig.WaitForAsync("a", 3) };
        rig.Queue.Enqueue(rig.Notification("a", 4));

        rig.Release();
        await Task.WhenAll(callers).WaitAsync(Soon);

        Assert.Equal(["blocker", "a"], rig.Stored);
        Assert.Equal(5, await rig.StoredVersionAsync());
    }

    [Fact]
    public async Task A_newer_snapshot_keeps_the_turn_of_the_one_it_replaces()
    {
        await using var rig = await Rig.StartBlockedAsync();
        var callers = new[] { rig.WaitForAsync("a", 2), rig.WaitForAsync("b", 3), rig.WaitForAsync("a", 4), rig.WaitForAsync("b", 5) };

        rig.Release();
        await Task.WhenAll(callers).WaitAsync(Soon);

        Assert.Equal(["blocker", "a", "b"], rig.Stored);
    }

    [Fact]
    public async Task A_snapshot_that_arrives_while_an_older_one_is_being_stored_is_stored_too()
    {
        await using var rig = await Rig.StartBlockedAsync("a");
        var next = rig.WaitForAsync("a", 2);

        rig.Release();
        await next.WaitAsync(Soon);

        Assert.Equal(["a", "a"], rig.Stored);
        Assert.Equal(2, await rig.StoredVersionAsync());
    }

    [Fact]
    public async Task Every_caller_fails_when_storing_the_newest_one_fails()
    {
        await using var rig = await Rig.StartBlockedAsync();
        var callers = new[] { rig.WaitForAsync("a", 2), rig.WaitForAsync("a", 3) };
        rig.FailFor = "a";

        rig.Release();

        foreach (var caller in callers)
            Assert.Equal("storing failed", (await Assert.ThrowsAsync<InvalidOperationException>(() => caller.WaitAsync(Soon))).Message);
        rig.FailFor = null;
        await rig.WaitForAsync("a", 4).WaitAsync(Soon);
        Assert.Equal(4, await rig.StoredVersionAsync());
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_take_the_snapshot_or_the_others_with_it()
    {
        await using var rig = await Rig.StartBlockedAsync();
        using var cancel = new CancellationTokenSource();
        var impatient = rig.WaitForAsync("a", 3, cancel.Token);
        var patient = rig.WaitForAsync("a", 2);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);
        rig.Release();
        await patient.WaitAsync(Soon);

        Assert.Equal(3, await rig.StoredVersionAsync());
    }

    [Fact]
    public async Task Line_counts_that_a_newer_snapshot_replaced_are_asked_for_again()
    {
        await using var rig = await Rig.StartBlockedAsync();
        var withCounts = rig.WaitForAsync("a", 2, insertions: 7);
        var without = rig.WaitForAsync("a", 3);

        rig.Release();
        await Task.WhenAll(withCounts, without).WaitAsync(Soon);

        // The counts were never stored: the snapshot that had them was replaced while it waited.
        Assert.Equal(["blocker", "a"], rig.Stored);
        Assert.Equal(1, rig.LineStatsRequests);
    }

    /// <summary>A newer failure does not drop the files of the snapshot, and a newer snapshot does not drop the failure of another one.</summary>
    [Theory]
    [InlineData(3, 4, 4L)]
    [InlineData(5, 4, null)]
    public async Task A_snapshot_and_a_failed_read_that_wait_do_not_replace_each_other(long snapshot, long failure, long? storedError)
    {
        await using var rig = await Rig.StartBlockedAsync();
        var callers = new[] { rig.WaitForFailureAsync("a", failure - 2), rig.WaitForAsync("a", snapshot), rig.WaitForFailureAsync("a", failure), rig.WaitForFailureAsync("a", failure - 1) };

        rig.Release();
        await Task.WhenAll(callers).WaitAsync(Soon);

        Assert.Equal(["blocker", "a", "a"], rig.Stored);
        Assert.Equal((snapshot, storedError), (await rig.StoredVersionAsync(), await rig.StoredErrorVersionAsync()));
    }

    /// <summary>The Worker and the App each build the path of a checkout, and either of them can be the one that is asked with.</summary>
    [Theory]
    [InlineData(@"C:\Work\ws\api", @"c:\work\WS\Api")]
    [InlineData(@"C:\Work\ws\api", "C:/Work/ws/api/")]
    [InlineData("/home/a/ws/api", "/home/a/ws/api/")]
    public async Task A_checkout_is_found_by_each_spelling_of_its_path(string stored, string asked)
    {
        await using var rig = await Rig.StartBlockedAsync(stored);
        Assert.Equal(1, rig.UnstoredVersion(asked));

        var waiting = new[] { rig.WaitForAsync(stored, 7), rig.WaitForAsync(asked, 8) };
        Assert.Equal((8, 8), (rig.UnstoredVersion(stored), rig.UnstoredVersion(asked)));
        Assert.Equal(0, rig.UnstoredVersion(asked + "-2"));

        rig.Release();
        await Task.WhenAll(waiting).WaitAsync(Soon);
        Assert.Equal(2, rig.Stored.Count);
        Assert.Equal(0, rig.UnstoredVersion(asked));
    }

    [Fact]
    public async Task No_caller_waits_forever_when_the_queue_stops()
    {
        await using var rig = await Rig.StartBlockedAsync();
        var waiting = new[] { rig.WaitForAsync("a", 2), rig.WaitForAsync("a", 3), rig.WaitForAsync("b", 2) };

        await rig.Queue.StopAsync(CancellationToken.None);

        foreach (var caller in waiting.Prepend(rig.Blocker))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller.WaitAsync(Soon));
        Assert.False(rig.Queue.Enqueue(rig.Notification("a", 9)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.WaitForAsync("a", 9));
    }

    /// <summary>The real queue and snapshot handler. Attribution is the first step of storing, so it is where a test sees and stops one.</summary>
    private sealed class Rig : IAsyncDisposable, IWorkspaceHookContextAttributor, IGitChangesLineStatsRefresh
    {
        private readonly GitChangesTestDbContext _ctx;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly WorkspaceFeatureContextId _contextId;
        private readonly ServiceProvider _provider;
        private int _lineStatsRequests;

        private Rig(GitChangesTestDbContext ctx, WorkspaceFeatureContextId contextId)
        {
            _ctx = ctx;
            _contextId = contextId;
            var services = new ServiceCollection();
            services.AddScoped(_ => GitChangesPushHandlerTestFactory.Create(ctx, new FakeHubContext<WorkspaceSyncHub>(), refresh: this, attributor: this));
            _provider = services.BuildServiceProvider();
            Queue = new WorkspaceGitChangesWriteQueue(_provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkspaceGitChangesWriteQueue>.Instance);
        }

        public WorkspaceGitChangesWriteQueue Queue { get; }
        public List<string> Stored { get; } = [];
        public string? FailFor { get; set; }
        public Task Blocker { get; private set; } = Task.CompletedTask;
        public int LineStatsRequests => Volatile.Read(ref _lineStatsRequests);

        /// <summary>The queue is storing one snapshot and cannot go on until <see cref="Release"/>; everything after it waits.</summary>
        public static async Task<Rig> StartBlockedAsync(string blocker = "blocker")
        {
            var ctx = await GitChangesTestDbContext.CreateAsync();
            var contextId = await ctx.DbContext.WorkspaceFeatureContexts.Select(c => c.WorkspaceFeatureContextId).SingleAsync();
            var rig = new Rig(ctx, new WorkspaceFeatureContextId(contextId));
            await rig.Queue.StartAsync(CancellationToken.None);
            rig.Blocker = rig.WaitForAsync(blocker, 1);
            await rig._blocked.Task.WaitAsync(Soon);
            return rig;
        }

        public void Release() => _release.TrySetResult();

        public long UnstoredVersion(string path) => Queue.UnstoredSnapshotVersion(_ctx.WorkspaceId, _ctx.RepositoryId, path);

        public Task WaitForAsync(string path, long version, CancellationToken cancellationToken = default, int? insertions = null) =>
            Queue.EnqueueAndWaitAsync(Notification(path, version, insertions), cancellationToken);

        public GitChangesSnapshotNotification Notification(string path, long version, int? insertions = null) => new()
        {
            WorkspaceId = _ctx.WorkspaceId,
            RepositoryId = _ctx.RepositoryId,
            RepositoryPath = path,
            Snapshot = new GitChangeSnapshot
            {
                Version = version,
                BranchName = "main",
                Changes = path == "blocker" ? [] : [new GitChangeEntry { Path = "file.txt", WorktreeChange = GitChangeKind.Modified }],
                Insertions = insertions,
                Deletions = insertions,
                ScannedAt = DateTimeOffset.UnixEpoch,
            },
        };

        public Task WaitForFailureAsync(string path, long version) => Queue.EnqueueAndWaitAsync(new GitChangesScanFailedNotification
        {
            WorkspaceId = _ctx.WorkspaceId, RepositoryId = _ctx.RepositoryId, RepositoryPath = path, Version = version, ErrorCode = "GitError",
        });

        public Task<long?> StoredErrorVersionAsync() =>
            _ctx.DbContext.WorkspaceGitContextRepositoryStatuses.AsNoTracking().Select(s => s.LastErrorVersion).SingleAsync();

        public Task<long> StoredVersionAsync() =>
            _ctx.DbContext.WorkspaceGitContextRepositoryStatuses.AsNoTracking().Select(s => s.SnapshotVersion).SingleAsync();

        async Task<WorkspaceFeatureContextId?> IWorkspaceHookContextAttributor.ResolveAsync(
            int workspaceId, int repositoryId, string? repositoryPath, int? claimedContextId, CancellationToken cancellationToken)
        {
            Stored.Add(repositoryPath!);
            _blocked.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return repositoryPath == FailFor ? throw new InvalidOperationException("storing failed") : _contextId;
        }

        public IDisposable Subscribe(int workspaceId) => new NoopGitChangesLineStatsRefresh().Subscribe(workspaceId);

        public bool IsCounting(int workspaceId, int repositoryId, WorkspaceFeatureContextId contextId) => false;

        public event Action<GitChangesCountingChange>? CountingChanged
        {
            add { }
            remove { }
        }

        public void RequestWorkspace(int workspaceId)
        {
        }

        public void RequestRepository(int workspaceId, int repositoryId, WorkspaceFeatureContextId? contextId = null) =>
            Interlocked.Increment(ref _lineStatsRequests);

        public async ValueTask DisposeAsync()
        {
            Release();
            await Queue.StopAsync(CancellationToken.None);
            await _provider.DisposeAsync();
            await _ctx.DisposeAsync();
        }
    }
}
