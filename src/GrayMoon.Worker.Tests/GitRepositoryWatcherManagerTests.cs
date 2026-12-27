using GrayMoon.Worker.Services.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

[Trait("Category", "PullRequest")]
public sealed class GitRepositoryWatcherManagerTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("graymoon-watcher-test-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static GitStatusRefreshCoordinator CreateCoordinator(FakeRepositoryGitChangesService fake, GitChangesOptions options) =>
        new(fake, new GitChangesSnapshotCache(), Options.Create(options), NullLogger<GitStatusRefreshCoordinator>.Instance);

    private static GitRepositoryWatcherManager CreateManager(GitStatusRefreshCoordinator coordinator, GitChangesOptions options) =>
        new(coordinator, new GitChangesSnapshotCache(), new GitChangesRepositoryRegistry(), Options.Create(options), NullLoggerFactory.Instance, NullLogger<GitRepositoryWatcherManager>.Instance, new GrayMoon.Worker.Services.RepositoryAccess(NullLogger<GrayMoon.Worker.Services.RepositoryAccess>.Instance));

    [Fact]
    public void Acquiring_sets_coverage_started_at()
    {
        var fake = new FakeRepositoryGitChangesService();
        var options = new GitChangesOptions();
        using var coordinator = CreateCoordinator(fake, options);
        using var manager = CreateManager(coordinator, options);

        using var lease = manager.Acquire(_tempDir);

        Assert.True(manager.TryGetCoverage(_tempDir, out var coverage));
        Assert.NotNull(coverage);
        Assert.Null(coverage!.EndedAt);
        Assert.True(coverage.StartedAt <= DateTimeOffset.UtcNow);
        Assert.True(coverage.StartedAt > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public void Renewing_a_lease_after_release_keeps_the_watcher_alive()
    {
        var fake = new FakeRepositoryGitChangesService();
        var options = new GitChangesOptions();
        using var coordinator = CreateCoordinator(fake, options);
        using var manager = CreateManager(coordinator, options);

        var lease1 = manager.Acquire(_tempDir);
        lease1.Dispose();
        Assert.Equal(1, manager.ActiveWatcherCount);

        using var lease2 = manager.Acquire(_tempDir);
        Assert.Equal(1, manager.ActiveWatcherCount);
        Assert.True(manager.TryGetCoverage(_tempDir, out var coverage));
        Assert.Null(coverage!.EndedAt);
    }

    /// <summary>
    /// Stopping an OS watcher does not wait for an event that is being delivered. One that arrives after the end belongs to nothing:
    /// a tracker for it would scan a folder that nobody asks for, and stay for the life of the process.
    /// </summary>
    [Theory]
    [InlineData("expired", "Changed")]
    [InlineData("expired", "Overflowed")]
    [InlineData("expired", "Recovered")]
    [InlineData("removed", "Changed")]
    [InlineData("removed", "Overflowed")]
    [InlineData("removed", "Recovered")]
    public async Task An_event_that_arrives_after_the_end_of_its_watcher_leaves_nothing_behind(string end, string name)
    {
        var access = new CapturingAccess();
        var options = new GitChangesOptions();
        using var coordinator = CreateCoordinator(new FakeRepositoryGitChangesService(), options);
        using var manager = new GitRepositoryWatcherManager(
            coordinator, new GitChangesSnapshotCache(), new GitChangesRepositoryRegistry(), Options.Create(options), NullLoggerFactory.Instance,
            NullLogger<GitRepositoryWatcherManager>.Instance, access);
        manager.Acquire(_tempDir).Dispose();
        var late = (Action)typeof(GitRepositoryWatcher).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(access.Watcher)!;
        Assert.Equal(1, coordinator.TrackerCount);

        if (end == "expired")
            Assert.Equal(1, manager.SweepExpired(DateTimeOffset.UtcNow.AddDays(1)));
        else
            (await access.AcquireExclusiveAsync([_tempDir], CancellationToken.None)).Dispose();
        late();

        Assert.Equal((0, 0), (manager.ActiveWatcherCount, coordinator.TrackerCount));
    }

    /// <summary>A removal claims the folder while its entry is being stored: the release does not find the entry yet.</summary>
    [Fact]
    public void An_entry_that_is_released_while_it_is_stored_does_not_stay()
    {
        var access = new CapturingAccess();
        var options = new GitChangesOptions();
        using var coordinator = CreateCoordinator(new FakeRepositoryGitChangesService(), options);
        using var manager = new GitRepositoryWatcherManager(
            coordinator, new GitChangesSnapshotCache(), new GitChangesRepositoryRegistry(), Options.Create(options), NullLoggerFactory.Instance,
            NullLogger<GitRepositoryWatcherManager>.Instance, access);
        var keys = new ReleasingComparer(() => access.Entry);
        var entries = typeof(GitRepositoryWatcherManager).GetField("_entries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        entries.SetValue(manager, Activator.CreateInstance(entries.FieldType, keys));

        var result = manager.Touch(_tempDir);

        Assert.True(keys.HasReleased);
        Assert.Equal((WatcherTouchResult.UnderRemoval, 0, 0), (result, manager.ActiveWatcherCount, coordinator.TrackerCount));
        Assert.Equal(WatcherTouchResult.Created, manager.Touch(_tempDir));
    }

    /// <summary>Releases the entry, once, at the first lookup after it was registered: that of storing it.</summary>
    private sealed class ReleasingComparer(Func<GrayMoon.Worker.Abstractions.IReleasable?> entry) : IEqualityComparer<string>
    {
        public bool HasReleased { get; private set; }

        public bool Equals(string? x, string? y) => StringComparer.OrdinalIgnoreCase.Equals(x, y);

        public int GetHashCode(string key)
        {
            if (!HasReleased && entry() is { } registered)
            {
                HasReleased = true;
                registered.Release();
            }

            return StringComparer.OrdinalIgnoreCase.GetHashCode(key);
        }
    }

    /// <summary>Keeps the watcher and the entry that the manager registers.</summary>
    private sealed class CapturingAccess : GrayMoon.Worker.Abstractions.IRepositoryAccess
    {
        private readonly GrayMoon.Worker.Services.RepositoryAccess _inner = new(NullLogger<GrayMoon.Worker.Services.RepositoryAccess>.Instance);

        public GrayMoon.Worker.Abstractions.IRepositoryAccessObserver? Watcher { get; private set; }

        public GrayMoon.Worker.Abstractions.IReleasable? Entry { get; private set; }

        public IDisposable RegisterAncestorObserver(string path, GrayMoon.Worker.Abstractions.IRepositoryAccessObserver observer)
        {
            Watcher = observer;
            return _inner.RegisterAncestorObserver(path, observer);
        }

        public GrayMoon.Worker.Abstractions.IRepositoryAccessLease? TryAcquireShared(
            string path, GrayMoon.Worker.Abstractions.RepositoryAccessKind kind, Action? forceTerminate = null, GrayMoon.Worker.Abstractions.IRepositoryExclusiveScope? owner = null) =>
            _inner.TryAcquireShared(path, kind, forceTerminate, owner);

        public Task<GrayMoon.Worker.Abstractions.IRepositoryExclusiveScope> AcquireExclusiveAsync(
            IReadOnlyCollection<string> paths, CancellationToken cancellationToken, GrayMoon.Worker.Abstractions.RepositoryAccessTimings? timings = null) =>
            _inner.AcquireExclusiveAsync(paths, cancellationToken, timings);

        public IDisposable RegisterReleasable(string path, GrayMoon.Worker.Abstractions.IReleasable releasable)
        {
            Entry = releasable;
            return _inner.RegisterReleasable(path, releasable);
        }

        public bool IsUnderRemoval(string path) => _inner.IsUnderRemoval(path);
    }

    [Fact]
    public void Acquiring_the_same_repository_twice_creates_only_one_watcher()
    {
        var fake = new FakeRepositoryGitChangesService();
        var options = new GitChangesOptions();
        using var coordinator = CreateCoordinator(fake, options);
        using var manager = CreateManager(coordinator, options);

        using var lease1 = manager.Acquire(_tempDir);
        using var lease2 = manager.Acquire(_tempDir);

        Assert.Equal(1, manager.ActiveWatcherCount);
    }

    [Fact]
    public void Acquiring_different_repositories_creates_a_watcher_each()
    {
        var otherDir = Directory.CreateTempSubdirectory("graymoon-watcher-test-2-").FullName;
        try
        {
            var fake = new FakeRepositoryGitChangesService();
            var options = new GitChangesOptions();
            using var coordinator = CreateCoordinator(fake, options);
            using var manager = CreateManager(coordinator, options);

            using var lease1 = manager.Acquire(_tempDir);
            using var lease2 = manager.Acquire(otherDir);

            Assert.Equal(2, manager.ActiveWatcherCount);
        }
        finally
        {
            TestDirectory.Delete(otherDir);
        }
    }

    [Fact]
    public void Releasing_all_leases_does_not_immediately_remove_the_watcher()
    {
        var fake = new FakeRepositoryGitChangesService();
        var options = new GitChangesOptions();
        using var coordinator = CreateCoordinator(fake, options);
        using var manager = CreateManager(coordinator, options);

        var lease = manager.Acquire(_tempDir);
        lease.Dispose();

        // Still alive for the idle grace period rather than torn down the instant the last lease releases.
        Assert.Equal(1, manager.ActiveWatcherCount);
    }

    [Fact]
    public void Dispose_removes_all_watchers_immediately_regardless_of_grace_period()
    {
        var fake = new FakeRepositoryGitChangesService();
        var options = new GitChangesOptions();
        using var coordinator = CreateCoordinator(fake, options);
        var manager = CreateManager(coordinator, options);

        using var lease = manager.Acquire(_tempDir);
        manager.Dispose();

        Assert.Equal(0, manager.ActiveWatcherCount);
    }

    [Fact]
    public async Task File_change_in_a_leased_repository_triggers_a_status_scan()
    {
        var fake = new FakeRepositoryGitChangesService { Delay = TimeSpan.Zero };
        var options = new GitChangesOptions { WatcherDebounceMilliseconds = 50 };
        using var coordinator = CreateCoordinator(fake, options);
        using var manager = CreateManager(coordinator, options);

        using var lease = manager.Acquire(_tempDir);

        await File.WriteAllTextAsync(Path.Combine(_tempDir, "file.txt"), "hello");

        var sawScan = await WaitForAsync(() => fake.CallCount > 0, TimeSpan.FromSeconds(60));

        Assert.True(sawScan, "Expected a file change to trigger a debounced status scan.");
    }

    [Fact]
    public async Task File_change_after_the_last_lease_releases_is_still_observed_during_the_grace_period()
    {
        var fake = new FakeRepositoryGitChangesService { Delay = TimeSpan.Zero };
        var options = new GitChangesOptions { WatcherDebounceMilliseconds = 50 };
        using var coordinator = CreateCoordinator(fake, options);
        using var manager = CreateManager(coordinator, options);

        var lease = manager.Acquire(_tempDir);
        lease.Dispose(); // released, but watcher stays alive during the (>= 1 minute) idle grace period

        await File.WriteAllTextAsync(Path.Combine(_tempDir, "file.txt"), "hello");

        var sawScan = await WaitForAsync(() => fake.CallCount > 0, TimeSpan.FromSeconds(60));

        Assert.True(sawScan, "Expected the watcher to remain active during the idle grace period after release.");
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < timeout)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return condition();
    }
}
