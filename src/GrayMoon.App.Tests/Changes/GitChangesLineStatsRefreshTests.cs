using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Changes;

public sealed class GitChangesLineStatsRefreshTests
{
    [Fact]
    public void RequestWorkspace_without_subscribe_does_not_scan()
    {
        var (refresh, scanner) = CreateRefresh();

        refresh.RequestWorkspace(8);

        Assert.Equal(0, scanner.Calls);
    }

    [Fact]
    public void RequestRepository_without_subscribe_does_not_scan()
    {
        var (refresh, scanner) = CreateRefresh();

        refresh.RequestRepository(8, 3);

        Assert.Equal(0, scanner.Calls);
    }

    [Fact]
    public async Task RequestWorkspace_while_subscribed_scans_with_line_stats()
    {
        var (refresh, scanner) = CreateRefresh();
        using var lease = refresh.Subscribe(8);

        refresh.RequestWorkspace(8);

        await scanner.WaitForCallAsync();
        Assert.Equal(8, scanner.LastWorkspaceId);
        Assert.True(scanner.LastIncludeLineStats);
        Assert.Null(scanner.LastRepositoryId);
    }

    [Fact]
    public async Task RequestWorkspace_coalesces_while_in_flight()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (refresh, scanner) = CreateRefresh(async () =>
        {
            entered.SetResult();
            await release.Task;
        });
        using var lease = refresh.Subscribe(8);

        refresh.RequestWorkspace(8);
        await entered.Task;
        refresh.RequestWorkspace(8);
        refresh.RequestRepository(8, 3);

        Assert.Equal(1, scanner.Calls);

        release.SetResult();
        await WaitUntilAsync(() => scanner.Completed == 1);
    }

    /// <summary>
    /// The audit after a pause stores its snapshot while the Workspace refresh that passed the paused context is still
    /// at another one. The counts of that snapshot were dropped, and nothing asked for them again.
    /// </summary>
    [Fact]
    public async Task A_request_of_a_context_the_running_refresh_could_not_scan_is_made_again()
    {
        var scanner = new PerContextScanner { PausedContextId = 11, BlockedContextId = 12 };
        var refresh = CreateRefresh(scanner, new FakeContextCatalog().With(8, 10).With(8, 11).With(8, 12));
        using var lease = refresh.Subscribe(8);

        refresh.RequestWorkspace(8);
        await scanner.Blocked.Task;
        scanner.PausedContextId = null;
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(11));
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(11));
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(10));
        scanner.Release.SetResult();

        await WaitUntilAsync(() => scanner.Scans.Count >= 4);
        await Task.Delay(50);
        // Context 10 was covered by the refresh, so its request is dropped as before.
        Assert.Equal([(10, null), (11, null), (12, null), (11, 3)], scanner.Scans);
    }

    [Fact]
    public async Task RequestRepository_while_subscribed_scans_that_repository()
    {
        var (refresh, scanner) = CreateRefresh();
        using var lease = refresh.Subscribe(8);

        refresh.RequestRepository(8, 3);

        await scanner.WaitForCallAsync();
        Assert.Equal(8, scanner.LastWorkspaceId);
        Assert.Equal(3, scanner.LastRepositoryId);
        Assert.True(scanner.LastIncludeLineStats);
    }

    [Fact]
    public async Task RequestRepository_debounces_a_burst_into_one_scan()
    {
        var (refresh, scanner) = CreateRefresh();
        using var lease = refresh.Subscribe(8);

        refresh.RequestRepository(8, 3);
        refresh.RequestRepository(8, 3);
        refresh.RequestRepository(8, 3);

        await scanner.WaitForCallAsync();
        await Task.Delay(30);
        Assert.Equal(1, scanner.Calls);
        Assert.Equal(3, scanner.LastRepositoryId);
    }

    [Fact]
    public async Task Concurrent_requests_for_one_repository_still_run_one_scan()
    {
        // A long debounce keeps every request of a burst inside one window even on a slow machine.
        var (refresh, scanner) = CreateRefresh(debounceMilliseconds: 1500);
        using var lease = refresh.Subscribe(8);
        const int repositories = 40;

        for (var repositoryId = 1; repositoryId <= repositories; repositoryId++)
        {
            var id = repositoryId;
            using var barrier = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            {
                barrier.SignalAndWait();
                refresh.RequestRepository(8, id);
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
        }

        await WaitUntilAsync(() => scanner.Calls >= repositories);
        await Task.Delay(300);
        // A source that was overwritten without being cancelled runs its own numstat: more scans than repositories.
        Assert.Equal(repositories, scanner.Calls);
    }

    [Fact]
    public async Task Dispose_unsubscribes_and_cancels_pending_repository_fill()
    {
        var (refresh, scanner) = CreateRefresh();
        var lease = refresh.Subscribe(8);

        refresh.RequestRepository(8, 3);
        lease.Dispose();

        await Task.Delay(30);
        Assert.Equal(0, scanner.Calls);
    }

    private static GitChangesLineStatsRefresh CreateRefresh(
        IGitChangesWorkspaceScanner scanner, Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopeFactory) => new(
        scanner,
        scopeFactory,
        Options.Create(new GitChangesOptions { WatcherDebounceMilliseconds = 0 }),
        NullLogger<GitChangesLineStatsRefresh>.Instance);

    private static (GitChangesLineStatsRefresh Refresh, RecordingScanner Scanner) CreateRefresh(
        Func<Task>? onScan = null,
        int debounceMilliseconds = 10)
    {
        var scanner = new RecordingScanner(onScan);
        var refresh = new GitChangesLineStatsRefresh(
            scanner,
            new FakeFeatureContextScopeFactory(new WorkspaceFeatureContextId(1)),
            Options.Create(new GitChangesOptions { WatcherDebounceMilliseconds = debounceMilliseconds }),
            NullLogger<GitChangesLineStatsRefresh>.Instance);
        return (refresh, scanner);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for background +/- fill.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class PerContextScanner : IGitChangesWorkspaceScanner
    {
        private readonly List<(int ContextId, int? RepositoryId)> _scans = [];

        public int? PausedContextId { get; set; }
        public int BlockedContextId { get; init; }
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<(int ContextId, int? RepositoryId)> Scans
        {
            get
            {
                lock (_scans)
                    return [.. _scans];
            }
        }

        public async Task<GitChangesScanOutcome> ScanWorkspaceAsync(
            int workspaceId,
            WorkspaceFeatureContextId contextId,
            CancellationToken cancellationToken,
            Action<GitChangesWorkspaceScanProgress>? onProgress = null,
            bool includeLineStats = false,
            int? repositoryId = null,
            bool persistImmediately = false)
        {
            var paused = PausedContextId == contextId.Value;
            lock (_scans)
                _scans.Add((contextId.Value, repositoryId));
            if (contextId.Value == BlockedContextId)
            {
                Blocked.TrySetResult();
                await Release.Task;
            }

            return paused ? GitChangesScanOutcome.Paused : GitChangesScanOutcome.Scanned;
        }
    }

    private sealed class RecordingScanner(Func<Task>? onScan) : IGitChangesWorkspaceScanner
    {
        private readonly SemaphoreSlim _called = new(0);

        public int Calls;
        public int Completed;
        public int? LastWorkspaceId;
        public int? LastRepositoryId;
        public bool LastIncludeLineStats;

        /// <summary>Completes when a scan starts; event-driven so a slow CI machine cannot time out a poll.</summary>
        public async Task WaitForCallAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await _called.WaitAsync(cts.Token);
        }

        public async Task<GitChangesScanOutcome> ScanWorkspaceAsync(
            int workspaceId,
            WorkspaceFeatureContextId contextId,
            CancellationToken cancellationToken,
            Action<GitChangesWorkspaceScanProgress>? onProgress = null,
            bool includeLineStats = false,
            int? repositoryId = null,
            bool persistImmediately = false)
        {
            LastWorkspaceId = workspaceId;
            LastRepositoryId = repositoryId;
            LastIncludeLineStats = includeLineStats;
            Interlocked.Increment(ref Calls);
            _called.Release();
            if (onScan != null)
            {
                await onScan();
            }

            Interlocked.Increment(ref Completed);
            return GitChangesScanOutcome.Scanned;
        }
    }
}

internal sealed class NoopGitChangesLineStatsRefresh : IGitChangesLineStatsRefresh
{
    public IDisposable Subscribe(int workspaceId) => new NoopLease();

    public void RequestWorkspace(int workspaceId)
    {
    }

    public void RequestRepository(int workspaceId, int repositoryId, GrayMoon.Application.Features.WorkspaceFeatureContextId? contextId = null)
    {
    }

    private sealed class NoopLease : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
