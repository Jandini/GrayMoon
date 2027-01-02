using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Changes;

public sealed class GitChangesLineStatsRefreshTests
{
    private const int DebounceMilliseconds = 10;

    /// <summary>The time of the debounce. It only goes by when a test says so.</summary>
    private readonly ManualClock _clock = new();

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

    /// <summary>The second request was dropped until now. It gives a count after the one that runs, because that one can have passed what changed.</summary>
    [Fact]
    public async Task RequestWorkspace_coalesces_while_in_flight()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (refresh, scanner) = CreateRefresh(async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        using var lease = refresh.Subscribe(8);

        refresh.RequestWorkspace(8);
        await entered.Task;
        refresh.RequestWorkspace(8);
        refresh.RequestRepository(8, 3);

        Assert.Equal(1, scanner.Calls);

        release.SetResult();
        await EndOfCountsAsync(refresh, 4, 1);
        Assert.Equal(2, scanner.Calls);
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
        scanner.Release.SetResult();

        await EndOfCountsAsync(refresh, 3, 10, 11, 12);
        Assert.Equal([(10, null), (11, null), (12, null), (11, 3)], scanner.Scans);
    }

    /// <summary>
    /// A file changed after the running refresh had counted its context. This test expected until now that the request is dropped, because the
    /// refresh had been at that context. That left old numbers; now a change removes the numbers of before, and a dropped request would leave the
    /// repository without any until its next change.
    /// </summary>
    [Fact]
    public async Task A_request_after_the_running_refresh_scanned_its_context_is_made_again()
    {
        var scanner = new PerContextScanner { BlockedContextId = 12 };
        var refresh = CreateRefresh(scanner, new FakeContextCatalog().With(8, 10).With(8, 12));
        using var lease = refresh.Subscribe(8);

        refresh.RequestWorkspace(8);
        await scanner.Blocked.Task;
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(10));
        scanner.Release.SetResult();

        await EndOfCountsAsync(refresh, 3, 10, 12);
        Assert.Equal([(10, null), (12, null), (10, 3)], scanner.Scans);
    }

    /// <summary>The refresh has not reached the context yet: its scan sees what the request is about.</summary>
    [Fact]
    public async Task A_request_before_the_running_refresh_scans_its_context_is_covered_by_it()
    {
        var scanner = new PerContextScanner { BlockedContextId = 10 };
        var refresh = CreateRefresh(scanner, new FakeContextCatalog().With(8, 10).With(8, 12));
        using var lease = refresh.Subscribe(8);

        refresh.RequestWorkspace(8);
        await scanner.Blocked.Task;
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(12));
        scanner.Release.SetResult();

        await EndOfCountsAsync(refresh, 3, 10, 12);
        Assert.Equal([(10, null), (12, null)], scanner.Scans);
    }

    /// <summary>The scan that would have covered the request could not be done. It was paused, or it failed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_that_the_scan_did_not_cover_after_all_is_made_again(bool hasFailed)
    {
        var scanner = new PerContextScanner { BlockedContextId = 10 };
        if (hasFailed)
            scanner.FailingContextId = 12;
        else
            scanner.PausedContextId = 12;
        var refresh = CreateRefresh(scanner, new FakeContextCatalog().With(8, 10).With(8, 12));
        using var lease = refresh.Subscribe(8);

        refresh.RequestWorkspace(8);
        await scanner.Blocked.Task;
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(12));
        scanner.Release.SetResult();

        await EndOfCountsAsync(refresh, 3, 10, 12);
        Assert.Equal([(10, null), (12, null), (12, 3)], scanner.Scans);
    }

    /// <summary>
    /// A person left Changes while a later context was counted, a file changed in one that the count had passed, and the person came back. The
    /// request of the new visit was dropped because a count ran, and the repository stayed without numbers until its next change.
    /// </summary>
    [Fact]
    public async Task Requests_for_the_workspace_during_its_count_give_one_more_count()
    {
        var scanner = new PerContextScanner { BlockedContextId = 12 };
        var refresh = CreateRefresh(scanner, new FakeContextCatalog().With(8, 10).With(8, 12));
        var lease = refresh.Subscribe(8);
        refresh.RequestWorkspace(8);
        await scanner.Blocked.Task;
        lease.Dispose();
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(10)); // nobody is there
        using var next = refresh.Subscribe(8);
        var answers = new List<bool>();
        refresh.CountingChanged += _ => answers.Add(refresh.IsCounting(8, 3, new WorkspaceFeatureContextId(12)));

        refresh.RequestWorkspace(8);
        refresh.RequestWorkspace(8);
        refresh.RequestWorkspace(8);
        Assert.True(refresh.IsCounting(8, 3, new WorkspaceFeatureContextId(10)));
        scanner.Release.SetResult();

        await EndOfCountsAsync(refresh, 3, 10, 12);
        Assert.Equal([(10, null), (12, null), (10, null), (12, null)], scanner.Scans);
        // No end is told between the two counts, and in the second one the context is counting until its turn is over.
        Assert.DoesNotContain(true, answers.SkipWhile(a => a));
        Assert.Equal(2, answers.Count(a => !a)); // the end of its turn, and that of the whole count
    }

    /// <summary>Nobody looks any more when the first count ends.</summary>
    [Fact]
    public async Task One_more_count_is_not_made_for_nobody()
    {
        var scanner = new PerContextScanner { BlockedContextId = 12 };
        var refresh = CreateRefresh(scanner, new FakeContextCatalog().With(8, 10).With(8, 12));
        var lease = refresh.Subscribe(8);
        refresh.RequestWorkspace(8);
        await scanner.Blocked.Task;
        refresh.RequestWorkspace(8);
        lease.Dispose();
        scanner.Release.SetResult();

        await EndOfCountsAsync(refresh, 3, 10, 12);
        Assert.Equal([(10, null), (12, null)], scanner.Scans);
    }

    /// <summary>The service lives as long as the App: a page that fails must not end the counts of all others.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_listener_that_fails_stops_no_count_and_no_other_listener(bool isWorkspace)
    {
        var log = new Warnings();
        var (refresh, scanner) = CreateRefresh(log: log);
        using var lease = refresh.Subscribe(8);
        var heard = 0;
        refresh.CountingChanged += _ => throw new InvalidOperationException("no");
        refresh.CountingChanged += _ => Interlocked.Increment(ref heard);

        for (var count = 1; count <= 2; count++)
        {
            if (isWorkspace)
                refresh.RequestWorkspace(8);
            else
                refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(1));
            PassDebounce();
            await EndOfCountsAsync(refresh, 3, 1);
            Assert.Equal(count, scanner.Calls);
        }

        Assert.True(heard >= 4);
        Assert.NotEmpty(log.Texts);
    }

    /// <summary>The count of the repository has ended, and its reason is stored. What the count does in other contexts is no news for it.</summary>
    [Fact]
    public async Task A_context_that_the_count_has_passed_is_not_counting()
    {
        var scanner = new PerContextScanner { BlockedContextId = 12 };
        var refresh = CreateRefresh(scanner, new FakeContextCatalog().With(8, 10).With(8, 12));
        using var lease = refresh.Subscribe(8);
        var news = new List<GitChangesCountingChange>();
        refresh.CountingChanged += news.Add;

        refresh.RequestWorkspace(8);
        await scanner.Blocked.Task;

        Assert.False(refresh.IsCounting(8, 3, new WorkspaceFeatureContextId(10)));
        Assert.True(refresh.IsCounting(8, 3, new WorkspaceFeatureContextId(12)));
        Assert.Contains(new GitChangesCountingChange(8, null, 10), news);

        // It changed again: the request is kept, so it is counting, and somebody hears of it.
        news.Clear();
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(10));
        Assert.True(refresh.IsCounting(8, 3, new WorkspaceFeatureContextId(10)));
        Assert.False(refresh.IsCounting(8, 4, new WorkspaceFeatureContextId(10)));
        Assert.Equal([new GitChangesCountingChange(8, 3, 10)], news);
        scanner.Release.SetResult();
        await EndOfCountsAsync(refresh, 3, 10, 12);
    }

    [Fact]
    public async Task A_repository_is_counting_from_the_request_until_the_count_has_ended()
    {
        var (entered, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        var (refresh, _) = CreateRefresh(() =>
        {
            entered.SetResult();
            return release.Task;
        });
        using var lease = refresh.Subscribe(8);
        var news = new List<(GitChangesCountingChange Change, bool IsCounting)>();
        refresh.CountingChanged += change => news.Add((change, IsCounting(refresh, 3)));
        Assert.False(IsCounting(refresh, 3));

        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(1));
        Assert.True(IsCounting(refresh, 3)); // it waits
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(1));
        Assert.False(IsCounting(refresh, 4));
        Assert.False(refresh.IsCounting(8, 3, new WorkspaceFeatureContextId(2)));
        Assert.False(refresh.IsCounting(9, 3, new WorkspaceFeatureContextId(1)));
        PassDebounce();
        await entered.Task;
        Assert.True(IsCounting(refresh, 3)); // it runs

        release.SetResult();
        await EndOfCountsAsync(refresh, 3, 1);
        var change = new GitChangesCountingChange(8, 3, 1);
        Assert.Equal([(change, true), (change, false)], news);
    }

    [Fact]
    public async Task Each_repository_is_counting_while_the_workspace_is_counted()
    {
        var (entered, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        var (refresh, _) = CreateRefresh(() =>
        {
            entered.SetResult();
            return release.Task;
        });
        using var lease = refresh.Subscribe(8);
        var news = new List<(GitChangesCountingChange Change, bool IsCounting)>();
        refresh.CountingChanged += change => news.Add((change, IsCounting(refresh, 3)));

        refresh.RequestWorkspace(8);
        await entered.Task;
        Assert.True(IsCounting(refresh, 3));
        Assert.True(IsCounting(refresh, 4));
        Assert.False(refresh.IsCounting(9, 3, new WorkspaceFeatureContextId(1)));

        release.SetResult();
        await EndOfCountsAsync(refresh, 3, 1);
        Assert.Equal((new GitChangesCountingChange(8), true), news[0]);
        Assert.Equal((new GitChangesCountingChange(8), false), news[^1]);
    }

    /// <summary>Otherwise "counting lines" would stay for good. Nothing counts again by itself, and the log says it once.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_count_that_fails_has_ended_and_is_one_warning(bool isWorkspace)
    {
        var log = new Warnings();
        var (refresh, scanner) = CreateRefresh(() => throw new InvalidOperationException("no"), log: log);
        using var lease = refresh.Subscribe(8);

        if (isWorkspace)
            refresh.RequestWorkspace(8);
        else
            refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(1));
        PassDebounce();

        await EndOfCountsAsync(refresh, 3, 1);
        Assert.Equal(1, scanner.Calls);
        Assert.Equal(0, _clock.ArmedTimers);
        Assert.Contains(isWorkspace ? "workspace 8" : "repository 3 in workspace 8", Assert.Single(log.Texts));
    }

    [Fact]
    public void A_request_that_is_cancelled_has_ended()
    {
        var (refresh, _) = CreateRefresh();
        var lease = refresh.Subscribe(8);
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(1));
        var news = new List<GitChangesCountingChange>();
        refresh.CountingChanged += news.Add;

        lease.Dispose();

        Assert.False(IsCounting(refresh, 3));
        Assert.Equal([new GitChangesCountingChange(8)], news);
    }

    /// <summary>The request waits for its turn behind the running refresh: between the two the header must not say that nobody counts.</summary>
    [Fact]
    public async Task A_request_that_is_made_again_is_counting_without_a_break()
    {
        var scanner = new PerContextScanner { BlockedContextId = 12 };
        var refresh = CreateRefresh(scanner, new FakeContextCatalog().With(8, 10).With(8, 12), DebounceMilliseconds);
        using var lease = refresh.Subscribe(8);
        refresh.RequestWorkspace(8);
        await scanner.Blocked.Task;
        refresh.RequestRepository(8, 5, new WorkspaceFeatureContextId(10)); // this one is made again first, while the other still waits for it
        refresh.RequestRepository(8, 3, new WorkspaceFeatureContextId(10));
        var answers = new List<bool>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        refresh.CountingChanged += change =>
        {
            answers.Add(refresh.IsCounting(8, 3, new WorkspaceFeatureContextId(10)));
            if (change == new GitChangesCountingChange(8))
                ended.SetResult();
        };

        scanner.Release.SetResult();
        await ended.Task.WaitAsync(TimeSpan.FromMinutes(2)); // that of the workspace
        PassDebounce();
        await EndOfCountsAsync(refresh, 3, 10);

        Assert.DoesNotContain(true, answers.SkipWhile(a => a));
        Assert.True(answers.Count(a => a) >= 4);
    }

    [Fact]
    public async Task RequestRepository_while_subscribed_scans_that_repository()
    {
        var (refresh, scanner) = CreateRefresh();
        using var lease = refresh.Subscribe(8);

        refresh.RequestRepository(8, 3);
        PassDebounce();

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
        Assert.Equal(1, _clock.ArmedTimers);
        Assert.Equal(0, scanner.Calls);
        PassDebounce();

        await EndOfCountsAsync(refresh, 3, 1);
        Assert.Equal(1, scanner.Calls);
        Assert.Equal(3, scanner.LastRepositoryId);
    }

    [Fact]
    public async Task Concurrent_requests_for_one_repository_still_run_one_scan()
    {
        // The debounce does not end before all requests of the burst are made.
        var (refresh, scanner) = CreateRefresh();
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

        // A source that was overwritten without being cancelled still waits, and runs its own numstat.
        Assert.Equal(repositories, _clock.ArmedTimers);
        PassDebounce();
        for (var repositoryId = 1; repositoryId <= repositories; repositoryId++)
            await EndOfCountsAsync(refresh, repositoryId, 1);
        Assert.Equal(repositories, scanner.Calls);
    }

    [Fact]
    public void Dispose_unsubscribes_and_cancels_pending_repository_fill()
    {
        var (refresh, scanner) = CreateRefresh();
        var lease = refresh.Subscribe(8);

        refresh.RequestRepository(8, 3);
        Assert.Equal(1, _clock.ArmedTimers);
        lease.Dispose();

        // Nothing waits any more, so no time that goes by can start the scan.
        Assert.Equal(0, _clock.ArmedTimers);
        PassDebounce();
        Assert.Equal(0, scanner.Calls);
    }

    private void PassDebounce() => _clock.Advance(TimeSpan.FromMilliseconds(DebounceMilliseconds));

    private static bool IsCounting(GitChangesLineStatsRefresh refresh, int repositoryId) => refresh.IsCounting(8, repositoryId, new WorkspaceFeatureContextId(1));

    /// <summary>Waits until no count of the repository waits or runs in these contexts. What was scanned for it is all there then.</summary>
    private static async Task EndOfCountsAsync(GitChangesLineStatsRefresh refresh, int repositoryId, params int[] contextIds)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look(GitChangesCountingChange _)
        {
            if (!contextIds.Any(id => refresh.IsCounting(8, repositoryId, new WorkspaceFeatureContextId(id))))
                ended.TrySetResult();
        }

        refresh.CountingChanged += Look;
        Look(default);
        await ended.Task.WaitAsync(TimeSpan.FromMinutes(2));
        refresh.CountingChanged -= Look;
    }

    private GitChangesLineStatsRefresh CreateRefresh(
        IGitChangesWorkspaceScanner scanner, Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopeFactory, int debounceMilliseconds = 0) => new(
        scanner,
        scopeFactory,
        Options.Create(new GitChangesOptions { WatcherDebounceMilliseconds = debounceMilliseconds }),
        NullLogger<GitChangesLineStatsRefresh>.Instance,
        _clock);

    private (GitChangesLineStatsRefresh Refresh, RecordingScanner Scanner) CreateRefresh(
        Func<Task>? onScan = null,
        ILogger<GitChangesLineStatsRefresh>? log = null)
    {
        var scanner = new RecordingScanner(onScan);
        var refresh = new GitChangesLineStatsRefresh(
            scanner,
            new FakeFeatureContextScopeFactory(new WorkspaceFeatureContextId(1)),
            Options.Create(new GitChangesOptions { WatcherDebounceMilliseconds = DebounceMilliseconds }),
            log ?? NullLogger<GitChangesLineStatsRefresh>.Instance,
            _clock);
        return (refresh, scanner);
    }

    private sealed class Warnings : ILogger<GitChangesLineStatsRefresh>
    {
        public List<string> Texts { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Texts.Add(formatter(state, exception));
        }
    }

    private sealed class PerContextScanner : IGitChangesWorkspaceScanner
    {
        private readonly List<(int ContextId, int? RepositoryId)> _scans = [];

        public int? PausedContextId { get; set; }
        public int? FailingContextId { get; set; }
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

            if (FailingContextId == contextId.Value && repositoryId is null)
                throw new InvalidOperationException("no");

            return paused ? GitChangesScanOutcome.Paused : GitChangesScanOutcome.Scanned;
        }
    }

    private sealed class RecordingScanner(Func<Task>? onScan) : IGitChangesWorkspaceScanner
    {
        private readonly SemaphoreSlim _called = new(0);

        public int Calls;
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

            return GitChangesScanOutcome.Scanned;
        }
    }
}

internal sealed class NoopGitChangesLineStatsRefresh : IGitChangesLineStatsRefresh
{
    public bool IsCounting(int workspaceId, int repositoryId, WorkspaceFeatureContextId contextId) => false;

    public event Action<GitChangesCountingChange>? CountingChanged
    {
        add { }
        remove { }
    }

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
