using System.Collections.Concurrent;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// The way of a snapshot of the Worker to an open Activity page: the real handler, the real hydrator and the real bridge
/// on a clock that stands still. No audit, no Refresh.
/// </summary>
public sealed class LiveSnapshotTests(ITestOutputHelper output)
{
    [Fact]
    public async Task A_snapshot_that_differs_only_in_HEAD_is_one_read_of_the_history_and_one_update()
    {
        await using var live = await Live.CreateAsync();
        await live.StoreAsync(100, "one");
        await live.SettleAsync();
        live.Take();
        var reads = live.Rig.WorkspaceCheckout.Requests.Count;
        var signals = live.Signals;

        live.Rig.WorkspaceCheckout.Commits = [Rig.Commit("two", "one"), Rig.Commit("one")];
        await live.StoreAsync(101, "two");
        await live.SettleAsync();

        Assert.Equal(1, live.Signals - signals);
        Assert.Equal(1, live.Rig.WorkspaceCheckout.Requests.Count - reads);
        Assert.Equal(["one", "two"], await live.Rig.SubjectsAsync(live.Rig.Workspace));
        Assert.True(Assert.Single(live.Take()).HistoryChanged);
    }

    [Fact]
    public async Task A_snapshot_that_differs_only_in_the_list_is_one_update_and_no_read_of_the_history()
    {
        await using var live = await Live.CreateAsync();
        await live.StoreAsync(100, "one");
        await live.SettleAsync();
        live.Take();
        var reads = live.Rig.WorkspaceCheckout.Requests.Count;

        await live.StoreAsync(101, "one", "a.cs");
        await live.SettleAsync();

        Assert.Equal(reads, live.Rig.WorkspaceCheckout.Requests.Count);
        var update = Assert.Single(live.Take());
        Assert.False(update.HistoryChanged);
        Assert.Equal(1, Assert.Single(update.Changed).PendingCount);
    }

    [Fact]
    public async Task The_stored_version_rises_with_every_stored_scan_and_an_older_one_changes_nothing()
    {
        await using var live = await Live.CreateAsync();
        var versions = new List<long>();
        foreach (var (version, files) in new (long, string[])[] { (100, ["a.cs"]), (101, ["a.cs"]), (102, ["b.cs"]), (102, ["c.cs"]), (99, ["d.cs"]), (103, []) })
        {
            live.Take();
            await live.StoreAsync(version, "one", files);
            await live.SettleAsync();
            versions.Add(await live.VersionAsync());
            output.WriteLine($"version {version} with [{string.Join(",", files)}]: stored {versions[^1]}, updates {live.Take().Count}");
        }

        Assert.Equal([100, 101, 102, 102, 102, 103], versions);
    }

    private sealed class Live : IAsyncDisposable
    {
        private readonly ConcurrentQueue<BranchActivityUpdate> _updates = new();
        private int _signals;

        public required Rig Rig { get; init; }
        public required BranchActivityBridge Bridge { get; init; }
        public int Signals => Volatile.Read(ref _signals);

        public static async Task<Live> CreateAsync()
        {
            var rig = await Rig.CreateAsync();
            rig.WorkspaceCheckout.Commits = [Rig.Commit("one")];
            await rig.OpenAsync(rig.Workspace);
            var live = new Live { Rig = rig, Bridge = ActivatorUtilities.CreateInstance<BranchActivityBridge>(rig.Ctx.Resolve<IServiceProvider>()) };
            rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Changed += (_, _) => Interlocked.Increment(ref live._signals);
            live.Bridge.Subscribe(work => work(), update =>
            {
                live._updates.Enqueue(update);
                return Task.CompletedTask;
            });
            live.Bridge.Open(rig.Ctx.WorkspaceId, rig.Workspace);
            await live.SettleAsync();
            return live;
        }

        /// <summary>What the write queue does with a snapshot that the Worker sent.</summary>
        public async Task StoreAsync(long version, string head, params string[] changed)
        {
            await using var scope = Rig.Ctx.Resolve<IServiceProvider>().CreateAsyncScope();
            var handler = ActivatorUtilities.CreateInstance<GitChangesSnapshotPushHandler>(
                scope.ServiceProvider, new NoopGitChangesLineStatsRefresh(), Options.Create(new GitChangesOptions()));
            await handler.HandleAsync(new GitChangesSnapshotNotification
            {
                WorkspaceId = Rig.Ctx.WorkspaceId,
                RepositoryId = Rig.Ctx.RepositoryId,
                Snapshot = new GitChangeSnapshot
                {
                    Version = version,
                    BranchName = "feature/x",
                    HeadCommit = Rig.Sha(head),
                    Changes = [.. changed.Select(path => new GitChangeEntry { Path = path, WorktreeChange = GitChangeKind.Modified })],
                    ScannedAt = Rig.Clock.GetUtcNow(),
                },
            }, CancellationToken.None);
        }

        public async Task<long> VersionAsync()
        {
            await using var db = await Rig.OpenDbAsync();
            return await db.WorkspaceGitContextRepositoryStatuses.Where(s => s.WorkspaceFeatureContextId == Rig.Workspace.Value).Select(s => s.SnapshotVersion).SingleAsync();
        }

        public List<BranchActivityUpdate> Take()
        {
            var taken = new List<BranchActivityUpdate>();
            while (_updates.TryDequeue(out var update))
                taken.Add(update);
            return taken;
        }

        /// <summary>First everything that the event led to, then the time in which the bridge collects.</summary>
        public async Task SettleAsync()
        {
            await Rig.SettleAsync();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (Bridge.IsBusy)
            {
                Assert.True(DateTime.UtcNow < deadline, "It did not happen.");
                if (Bridge.IsReading && Rig.Clock.NextTimerDelay <= BranchActivityBridge.CollectTime)
                    Rig.Clock.Advance(BranchActivityBridge.CollectTime);
                await Task.Delay(1);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Bridge.Dispose();
            await Rig.DisposeAsync();
        }
    }
}
