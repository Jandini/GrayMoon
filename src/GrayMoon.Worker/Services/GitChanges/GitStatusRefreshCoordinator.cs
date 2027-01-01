using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>Clean/Dirty/Refreshing/RefreshingAndDirty/Disposed per-repository refresh state.</summary>
public enum RepositoryRefreshState
{
    Clean,
    Dirty,
    Refreshing,
    RefreshingAndDirty,
    Disposed,
}

/// <summary>
/// Per-repository debounce coordinator, backed by a global bounded semaphore shared across all
/// repositories (<see cref="GitChangesOptions.MaxParallelRepositoryOperations"/>, default 8). A watcher
/// event marks a repository dirty; after a debounce window, exactly one authoritative git status scan
/// runs. Events that keep coming extend the window only up to
/// <see cref="GitChangesOptions.WatcherLongestWaitMilliseconds"/> after the first one no scan has seen. Events that
/// arrive while a scan is in flight get one more scan after it, in a window of their own - a repository never has more
/// than one active and one pending refresh. Events never start a scan sooner than one debounce window after the end of
/// the scan before. After scans that failed that distance grows, until one succeeds or <see cref="MarkRecovered"/> says
/// that the cause is gone.
/// </summary>
public sealed class GitStatusRefreshCoordinator : IDisposable, IGitChangesRefreshSuppressor
{
    private readonly IRepositoryGitChangesService _gitChangesService;
    private readonly GitChangesSnapshotCache _snapshotCache;
    private readonly GitChangesOptions _options;
    private readonly ILogger<GitStatusRefreshCoordinator> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _statusScanGate;
    private readonly ConcurrentDictionary<string, RepositoryRefreshTracker> _trackers = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public GitStatusRefreshCoordinator(
        IRepositoryGitChangesService gitChangesService,
        GitChangesSnapshotCache snapshotCache,
        IOptions<GitChangesOptions> options,
        ILogger<GitStatusRefreshCoordinator> logger,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _gitChangesService = gitChangesService;
        _snapshotCache = snapshotCache;
        _options = options.Value;
        _logger = logger;
        _statusScanGate = new SemaphoreSlim(Math.Max(1, _options.MaxParallelRepositoryOperations));
    }

    /// <summary>How many repositories have a state here. Used by tests.</summary>
    internal int TrackerCount => _trackers.Count;

    /// <summary>
    /// Scans that run without a caller of their own and that are not over, with their retry or report: those that a timer started, and those for callers
    /// that waited. Each is counted before what started it is over. Used by tests.
    /// </summary>
    internal int RunningBackgroundScans => Volatile.Read(ref _runningBackgroundScans);

    private int _runningBackgroundScans;

    /// <summary>Raised on the thread that completes a scan, with the repository path and the new snapshot.</summary>
    public event Action<string, GitChangeSnapshot>? SnapshotReady;

    /// <summary>
    /// Raised for a scan that failed: at once when somebody asked for it or when another try cannot change it. For one that the watcher started it is
    /// raised after the last retry, or when as many scans in a row failed while events kept coming, and once until a good scan. A refused scan of a folder under removal and a scan that its caller cancelled did not fail.
    /// </summary>
    public event Action<GitChangesScanFailure>? ScanFailed;

    /// <summary>Marks a repository dirty from a watcher event and schedules a debounced scan. Fire-and-forget. A watcher does so on the tracker it follows (<see cref="FollowFolder"/>); by path only tests do.</summary>
    internal void MarkDirty(string repoPath)
    {
        if (_disposed)
        {
            return;
        }

        GetOrAddTracker(repoPath).ScheduleDebouncedRefresh();
    }

    /// <summary>What can have made scans fail is gone: the folder is back, has another git folder or is watched again.
    /// Forgets the failures and schedules a debounced scan. By path only tests do so, as with <see cref="MarkDirty"/>.</summary>
    internal void MarkRecovered(string repoPath)
    {
        if (_disposed)
        {
            return;
        }

        GetOrAddTracker(repoPath).ScheduleAfterRecovery();
    }

    /// <summary>
    /// For somebody who watches the folder of a repository. The events go to the tracker that is returned and not through the path: a
    /// tracker that <see cref="RemoveTracker"/> has ended ignores them, so one that comes late does not bring the repository back.
    /// </summary>
    /// <param name="isAwaited">Whether the watcher waits for the folder and reports when it is back. Until then a scan that did not find it is not tried again.</param>
    internal RepositoryRefreshTracker FollowFolder(string repoPath, Func<bool> isAwaited)
    {
        var tracker = GetOrAddTracker(repoPath);
        tracker.IsFolderAwaited = isAwaited;
        return tracker;
    }

    /// <summary>Immediate scan for manual refresh / on-demand status requests. Bypasses any pending debounce
    /// timer. While a scan is in flight for the same repository, the caller gets the next one, which it shares with the others that
    /// wait, apart by whether they want lines to be counted: a count can take half a minute. Nobody waits for the scan of a later caller.</summary>
    public async Task<GitChangeStatusResult> RefreshNowAsync(string repoPath, CancellationToken cancellationToken, bool includeLineStats = false)
    {
        while (true)
        {
            var tracker = GetOrAddTracker(repoPath);
            tracker.NoteManualRefresh();
            if (tracker.TryBeginRefresh(includeLineStats, out var coalescedTask))
            {
                var end = await ScanAsync(repoPath, tracker, cancellationToken, includeLineStats, ScanFor.Caller, hasWatcherScan: false);
                if (end.Error is { } error)
                {
                    ExceptionDispatchInfo.Throw(error);
                }

                return end.Result;
            }

            if (coalescedTask != null)
            {
                // Observe the caller's token so CancelCommand frees this worker without aborting the owning scan.
                return await coalescedTask.WaitAsync(cancellationToken);
            }

            if (_disposed)
            {
                return new GitChangeStatusResult { Success = false, ErrorCode = "RepositoryDisposed", ErrorMessage = "Repository is no longer being monitored." };
            }

            ForgetEnded(repoPath, tracker);
        }
    }

    internal const string TooManyChangesErrorCode = "TooManyChanges";

    /// <summary>The scan ended without a result of its own, for example because git could not be started.</summary>
    private const string ScanErrorCode = "ScanError";

    private const string PathUnderRemovalErrorCode = "PathUnderRemoval";

    private static GitChangeStatusResult PathUnderRemovalResult() => new()
    {
        Success = false,
        ErrorCode = PathUnderRemovalErrorCode,
        ErrorMessage = "Repository folder is being removed.",
    };

    /// <summary>A scan of a folder that is being removed is refused or evicted by the access broker; that is an expected
    /// outcome, not a git failure, so it becomes a typed result instead of an exception.</summary>
    private async Task<GitChangeStatusResult> GetStatusGuardedAsync(string repoPath, long version, CancellationToken cancellationToken, bool includeLineStats)
    {
        try
        {
            var result = await _gitChangesService.GetStatusAsync(repoPath, version, cancellationToken, includeLineStats);
            if (result.Success && result.Snapshot is { } snapshot && _options.IsAboveSnapshotLimit(snapshot.Changes.Count))
            {
                var limit = _options.MaxChangesPerSnapshot;
                _logger.LogWarning(
                    "[GCDiag] Git status for {RepoPath} reported {Count} changed paths, above the limit of {Limit}; not cached or sent to the App (a clone still checking out looks like this)",
                    repoPath, snapshot.Changes.Count, limit);
                return new GitChangeStatusResult
                {
                    Success = false,
                    ErrorCode = TooManyChangesErrorCode,
                    ErrorMessage = $"Too many changed paths to track ({snapshot.Changes.Count:N0}; limit {limit:N0}). The repository may still be cloning or checking out.",
                };
            }

            return result;
        }
        catch (PathUnderRemovalException)
        {
            return PathUnderRemovalResult();
        }
    }

    /// <summary>A scan that threw, as a result. The only cancellation that gets here as a failure is the time limit of the watcher's scan.</summary>
    private GitChangeStatusResult ResultOf(Exception ex) => new()
    {
        Success = false,
        ErrorCode = ex is OperationCanceledException ? GitChangesScanErrorCodes.ScanTimedOut : ScanErrorCode,
        ErrorMessage = ex is OperationCanceledException
            ? $"Reading the Git status took longer than the limit of {Math.Max(1, _options.WatcherScanTimeoutSeconds)} s."
            : ex.Message,
    };

    public RepositoryRefreshState GetState(string repoPath) => GetOrAddTracker(repoPath).State;

    /// <inheritdoc />
    public IDisposable BeginExternalRepositoryMutation(string repoPath)
    {
        // The scope holds the tracker instance rather than looking it up again, so a RemoveTracker while the
        // operation runs cannot strand the suppression count on a tracker nobody will release.
        var tracker = GetOrAddTracker(repoPath);
        while (!tracker.TryBeginSuppression())
        {
            ForgetEnded(repoPath, tracker);
            tracker = GetOrAddTracker(repoPath);
        }

        _logger.LogDebug("Git Changes refresh suppression entered for {RepoPath}", repoPath);
        return new SuppressionScope(this, repoPath, tracker);
    }

    private void EndSuppression(string repoPath, RepositoryRefreshTracker tracker)
    {
        var end = tracker.EndSuppression();
        if (!end.Released)
        {
            return;
        }

        // One debounced scan, through the same path a watcher event takes, so a watcher event that lands just
        // after the last git process exits is absorbed into it instead of starting another.
        // What the operation did can have removed the cause of scans that failed before.
        var scheduled = end.NeedsScan && !_disposed;
        if (scheduled)
        {
            tracker.ScheduleAfterRecovery();
        }

        _logger.LogDebug(
            "Git Changes refresh suppression released for {RepoPath}: duration={DurationMs}ms, watcherRefreshesCoalesced={Coalesced}, manualRefreshBypasses={Bypasses}, authoritativeRefreshScheduled={Scheduled}",
            repoPath, (long)Stopwatch.GetElapsedTime(end.StartedAt).TotalMilliseconds, end.Coalesced, end.ManualBypasses, scheduled);
    }

    private sealed class SuppressionScope(GitStatusRefreshCoordinator owner, string repoPath, RepositoryRefreshTracker tracker) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndSuppression(repoPath, tracker);
            }
        }
    }

    /// <summary>
    /// Drops the refresh tracker for a repository that is no longer being watched (its
    /// <see cref="GitRepositoryWatcherManager"/> lease has expired), so this dictionary does not grow
    /// unbounded for the lifetime of the process as repositories/workspaces are added and removed. Safe to
    /// call while a scan for this repository is in flight: the running <see cref="ScanAsync"/>
    /// holds its own reference to the tracker instance (not a dictionary lookup) and runs to
    /// completion normally; a later <see cref="MarkDirty"/>/<see cref="RefreshNowAsync"/> for the same path
    /// simply starts a fresh tracker.
    /// </summary>
    public void RemoveTracker(string repoPath)
    {
        if (_trackers.TryRemove(GitChangesSnapshotCache.NormalizeKey(repoPath), out var tracker))
        {
            tracker.Dispose();
        }

        _gitChangesService.Forget(repoPath);
    }

    /// <summary>
    /// Takes out a tracker that has ended, so that the next one of its path is new. Who ends a tracker takes it out as well, but a caller can have got it
    /// just before: one that wants to use it asks it in the same step whether it has ended.
    /// </summary>
    private void ForgetEnded(string repoPath, RepositoryRefreshTracker tracker) =>
        _trackers.TryRemove(new KeyValuePair<string, RepositoryRefreshTracker>(GitChangesSnapshotCache.NormalizeKey(repoPath), tracker));

    /// <summary>
    /// The same for a repository that nobody watches, after a read of it. Returns false, and keeps the tracker, when something uses it: a scan that runs or is
    /// scheduled, or an operation that holds the scans back.
    /// </summary>
    internal bool TryRemoveIdleTracker(string repoPath)
    {
        if (!_trackers.TryGetValue(GitChangesSnapshotCache.NormalizeKey(repoPath), out var tracker))
        {
            return true;
        }

        if (!tracker.TryDisposeIdle())
        {
            return false;
        }

        ForgetEnded(repoPath, tracker);
        _gitChangesService.Forget(repoPath);
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var tracker in _trackers.Values)
        {
            tracker.Dispose();
        }

        _statusScanGate.Dispose();
    }

    private RepositoryRefreshTracker GetOrAddTracker(string repoPath) =>
        _trackers.GetOrAdd(
            GitChangesSnapshotCache.NormalizeKey(repoPath),
            key => new RepositoryRefreshTracker(
                _time,
                TimeSpan.FromMilliseconds(_options.WatcherDebounceMilliseconds),
                TimeSpan.FromMilliseconds(Math.Max(_options.WatcherDebounceMilliseconds, _options.WatcherLongestWaitMilliseconds)),
                owner => _ = RunWatcherScanAsync(repoPath, owner)));

    /// <summary>Success, or an expected outcome that another try cannot change, is no failure.</summary>
    private static ScanOutcome OutcomeOf(GitChangeStatusResult result) =>
        result.Success || result.ErrorCode is PathUnderRemovalErrorCode or TooManyChangesErrorCode ? ScanOutcome.Answered : ScanOutcome.Failed;

    private async Task RunWatcherScanAsync(string repoPath, RepositoryRefreshTracker tracker)
    {
        Interlocked.Increment(ref _runningBackgroundScans);
        try
        {
            await ScanForWatcherAsync(repoPath, tracker);
        }
        finally
        {
            Interlocked.Decrement(ref _runningBackgroundScans);
        }
    }

    private CancellationTokenSource NewBackgroundLimit() => new(TimeSpan.FromSeconds(Math.Max(1, _options.WatcherScanTimeoutSeconds)));

    /// <summary>
    /// Starts the scan for the callers that waited. It belongs to none of them, so none waits for more than its own scan, and the cancel of one is not
    /// that of the others. The tracker is in the Refreshing state already.
    /// </summary>
    /// <param name="hasWatcherScan">Whether the scans before it began with one of the watcher: then the retry and the report of that one come after the last scan.</param>
    private void StartScanForWaitingCallers(string repoPath, RepositoryRefreshTracker tracker, bool includeLineStats, bool hasWatcherScan)
    {
        Interlocked.Increment(ref _runningBackgroundScans);
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = NewBackgroundLimit();
                // A failure is the answer of the callers, and it is logged and reported there.
                var end = await ScanAsync(repoPath, tracker, cts.Token, includeLineStats, ScanFor.WaitingCallers, hasWatcherScan);
                if (hasWatcherScan && !end.IsFollowed)
                {
                    FollowWatcherScan(repoPath, tracker, end);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _runningBackgroundScans);
            }
        });
    }

    private async Task ScanForWatcherAsync(string repoPath, RepositoryRefreshTracker tracker)
    {
        using var cts = NewBackgroundLimit();
        // The tracker is in the Refreshing state already: its timer put it there.
        var end = await ScanAsync(repoPath, tracker, cts.Token, includeLineStats: false, ScanFor.Watcher, hasWatcherScan: true);
        if (!end.IsFollowed)
        {
            FollowWatcherScan(repoPath, tracker, end);
        }
    }

    /// <summary>The retry or the report of a scan of the watcher that failed.</summary>
    private void FollowWatcherScan(string repoPath, RepositoryRefreshTracker tracker, ScanEnd end)
    {
        if (end.Error is { } error and not OperationCanceledException)
        {
            _logger.LogWarning(error, "[GCDiag] Watcher-driven git status scan failed for {RepoPath}", repoPath);
        }

        // An answer that another try cannot change is reported already.
        if (OutcomeOf(end.Result) != ScanOutcome.Failed)
        {
            return;
        }

        if (end.Result.ErrorCode == GitChangesScanErrorCodes.RepositoryNotFound && tracker.IsFolderAwaited?.Invoke() == true)
        {
            _logger.LogInformation("[GCDiag] {RepoPath} is gone; it is scanned again when it is back", repoPath);
        }
        else
        {
            var next = ScheduleScanRetry(repoPath, tracker, $"{end.Result.ErrorCode} {end.Result.ErrorMessage}");
            // With events that keep coming another scan always follows, and a failure that stays must not wait for their end.
            if (next != AfterFailure.GiveUp && !tracker.HasFailedMoreOftenThan(_options.WatcherScanRetryDelaysSeconds?.Length ?? 0))
            {
                return;
            }

            if (tracker.IsReported(ErrorCodeOf(end), _snapshotCache.GetLatest(repoPath)?.Version ?? 0))
            {
                return;
            }
        }

        if (!end.IsReported)
        {
            ReportFailure(repoPath, tracker, end);
        }
    }

    private static string ErrorCodeOf(ScanEnd end) => end.Result.ErrorCode ?? ScanErrorCode;

    private void ReportFailure(string repoPath, RepositoryRefreshTracker tracker, ScanEnd end)
    {
        tracker.NoteReported(ErrorCodeOf(end), end.Version);
        ScanFailed?.Invoke(new GitChangesScanFailure(repoPath, end.Version, ErrorCodeOf(end), end.Result.ErrorMessage));
    }

    /// <summary>How a scan ended. <see cref="Error"/> is what it threw, when it has no result of its own.</summary>
    /// <param name="IsFollowed">The scan for callers that waited has begun.</param>
    private readonly record struct ScanEnd(GitChangeStatusResult Result, long Version, bool IsReported, Exception? Error, bool IsFollowed = false);

    private enum ScanFor
    {
        /// <summary>One caller, whose token ends it.</summary>
        Caller,

        Watcher,

        WaitingCallers,
    }

    // A failed watcher-driven scan would otherwise leave the persisted view stale until the next event or App scan.
    // The retry goes through the tracker's timer, so new events, suppression and disposal behave as for any scan.
    private AfterFailure ScheduleScanRetry(string repoPath, RepositoryRefreshTracker tracker, string? failure)
    {
        var delays = _options.WatcherScanRetryDelaysSeconds ?? [];
        var (next, retry) = tracker.ScheduleRetry(delays);
        switch (next)
        {
            case AfterFailure.Retry:
                _logger.LogWarning(
                    "[GCDiag] Watcher-driven git status scan for {RepoPath} failed ({Failure}); retry {Attempt}/{Max} in {DelaySeconds}s",
                    repoPath, failure, retry, delays.Length, Math.Max(1, delays[retry - 1]));
                break;
            case AfterFailure.GiveUp:
                _logger.LogWarning(
                    "[GCDiag] Watcher-driven git status scan for {RepoPath} failed ({Failure}) after {Attempts} retries; giving up until the next event or App scan",
                    repoPath, failure, retry);
                break;
            default:
                _logger.LogWarning(
                    "[GCDiag] Watcher-driven git status scan for {RepoPath} failed ({Failure}); another scan is on its way", repoPath, failure);
                break;
        }

        return next;
    }

    /// <summary>
    /// Runs one scan; the tracker is in the Refreshing state. When callers arrived during it, <see cref="RepositoryRefreshTracker.EndRefresh"/> keeps that
    /// state and the scan for them starts at once (<see cref="StartScanForWaitingCallers"/>), also when this one was cancelled. Events that arrived get a
    /// scheduled one instead: with something writing all the time, an immediate one would follow every scan.
    /// A failure is reported here when a caller asked for the scan or when another try cannot change it.
    /// Nothing is thrown: what ended the scan without a result is in <see cref="ScanEnd.Error"/>, and only the caller of an own scan gets it as it is.
    /// </summary>
    private async Task<ScanEnd> ScanAsync(
        string repoPath, RepositoryRefreshTracker tracker, CancellationToken cancellationToken, bool includeLineStats, ScanFor scanFor, bool hasWatcherScan)
    {
        var isAskedFor = scanFor != ScanFor.Watcher;
        ScanEnd end;
        try
        {
            await _statusScanGate.WaitAsync(cancellationToken);
            try
            {
                tracker.NoteScanStarted();
                var version = _snapshotCache.NextVersion(repoPath);
                var result = await GetStatusGuardedAsync(repoPath, version, cancellationToken, includeLineStats);
                end = new ScanEnd(result, version, IsReported: false, Error: null);
                if (result.ErrorCode == PathUnderRemovalErrorCode)
                {
                    _logger.LogDebug("Git status scan skipped for {RepoPath}: folder is being removed", repoPath);
                }
                else if (result.Success && result.Snapshot != null)
                {
                    _snapshotCache.SetLatest(repoPath, result.Snapshot);
                    SnapshotReady?.Invoke(repoPath, result.Snapshot);
                }
                else
                {
                    // A folder that is not there is usual: the App also asks for repositories that are not cloned.
                    _logger.Log(result.ErrorCode == GitChangesScanErrorCodes.RepositoryNotFound ? LogLevel.Information : LogLevel.Warning,
                        "[GCDiag] Git status scan failed for {RepoPath}: {ErrorCode} {ErrorMessage}", repoPath, result.ErrorCode, result.ErrorMessage);
                    if (isAskedFor || OutcomeOf(result) == ScanOutcome.Answered)
                    {
                        end = end with { IsReported = true };
                        ReportFailure(repoPath, tracker, end);
                    }
                }
            }
            finally
            {
                _statusScanGate.Release();
            }

            return end with { IsFollowed = EndScan(repoPath, tracker, OutcomeOf(end.Result), end.Result, hasWatcherScan) };
        }
        catch (Exception ex)
        {
            // Without an end the tracker would be stuck in Refreshing forever, and those who wait until the process restarts.
            // A caller that no longer wants the answer says nothing about the repository; the time limit of an own scan does.
            var outcome = scanFor == ScanFor.Caller && ex is OperationCanceledException ? ScanOutcome.Abandoned : ScanOutcome.Failed;
            // Before the next scan can begin, so that this one is below it.
            end = new ScanEnd(ResultOf(ex), _snapshotCache.NextVersion(repoPath), IsReported: isAskedFor && outcome == ScanOutcome.Failed, ex);
            end = end with { IsFollowed = EndScan(repoPath, tracker, outcome, end.Result, hasWatcherScan) };
            if (end.IsReported)
            {
                if (scanFor != ScanFor.Caller)
                {
                    _logger.LogWarning(ex, "[GCDiag] Git status scan failed for {RepoPath}", repoPath);
                }

                ReportFailure(repoPath, tracker, end);
            }

            return end;
        }
    }

    /// <returns>Whether the scan for callers that waited has begun.</returns>
    private bool EndScan(string repoPath, RepositoryRefreshTracker tracker, ScanOutcome outcome, GitChangeStatusResult result, bool hasWatcherScan)
    {
        var areCallersWaiting = tracker.EndRefresh(outcome, out var wantLineStats, out var completionToSignal);
        completionToSignal?.TrySetResult(result);
        if (areCallersWaiting)
        {
            StartScanForWaitingCallers(repoPath, tracker, wantLineStats, hasWatcherScan);
        }

        return areCallersWaiting;
    }
}

/// <summary>A scan that failed.</summary>
/// <param name="Version">The version of the scan, or the next one when it ended without a result: above each scan before it and below each one after it.</param>
public sealed record GitChangesScanFailure(string RepositoryPath, long Version, string ErrorCode, string? ErrorMessage);

/// <summary>What the end of a scan says about the next one.</summary>
internal enum ScanOutcome
{
    /// <summary>The repository answered, and failures before it are over.</summary>
    Answered,

    Failed,

    /// <summary>Nobody waited for the answer; what was known before still holds.</summary>
    Abandoned,
}

/// <summary>What follows a scan that failed.</summary>
internal enum AfterFailure
{
    Retry,

    /// <summary>Events or a caller have a scan scheduled or running already.</summary>
    AnotherScan,

    GiveUp,
}

/// <summary>Per-repository refresh state machine with a single debounce timer and at-most-one-pending coalescing.</summary>
/// <param name="startScan">Runs the scheduled scan; called on a timer thread, outside the lock, in the Refreshing state.
/// It must end with <see cref="EndRefresh"/>.</param>
internal sealed class RepositoryRefreshTracker(
    TimeProvider time, TimeSpan debounce, TimeSpan longestWait, Action<RepositoryRefreshTracker> startScan) : IDisposable
{
    private readonly object _gate = new();
    private RepositoryRefreshState _state = RepositoryRefreshState.Clean;
    private ITimer? _debounceTimer;

    // Events start no scan before this time: the distance to the end of the last one.
    private long? _earliestScanAt;

    private static readonly TimeSpan LongestDistanceAfterFailures = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LongestDistanceAfterSlowFailure = TimeSpan.FromSeconds(30);

    // Failures in a row, how long the last of them took, and the retries since the last scan that an event started.
    private int _failures;
    private TimeSpan _failedScanTook;
    private int _retries;
    private long? _scanStartedAt;

    // Scans in a row without a good one, whatever started them or was said to have gone in between; and the last failure that the App was told.
    private int _failedInRow;
    private (string ErrorCode, long Version)? _reported;

    // The cause of failures went while a scan was running: that scan can still have met it.
    private bool _hasRecoveredDuringScan;

    // The scan that runs took the place of a scheduled one. Until a scan answers, that change or retry still waits.
    private bool _hasTakenOver;

    // When the first event came that no scan has seen; null when there is none.
    private long? _firstUnseenEventAt;

    // The callers that the running scan is for, and those that wait for the next one, which counts lines or does not.
    private TaskCompletionSource<GitChangeStatusResult>? _runningCompletion;
    private TaskCompletionSource<GitChangeStatusResult>? _pendingCompletion;
    private TaskCompletionSource<GitChangeStatusResult>? _pendingCountCompletion;

    // A scan without a count went before those that wait for one. The next scan is theirs.
    private bool _isCountDue;

    // Sync suppression: open scopes, whether a watcher event was swallowed while any were open, and per-episode
    // counters for the release log line. An episode runs from the first scope opening to the last one closing.
    private int _suppressionCount;
    private bool _dirtiedWhileSuppressed;
    private int _coalescedEvents;
    private int _manualBypasses;
    private long _suppressionStartedAt;

    /// <summary>Whether somebody waits for the folder and reports its return; null when nobody does.</summary>
    public Func<bool>? IsFolderAwaited { get; set; }

    /// <summary>What closing a suppression scope left behind. Counters are meaningful only when <see cref="Released"/>.</summary>
    public readonly record struct SuppressionEnd(bool Released, bool NeedsScan, int Coalesced, int ManualBypasses, long StartedAt);

    /// <summary>The scan has its place among the parallel ones and begins. The wait for it is no slowness of the repository.</summary>
    public void NoteScanStarted()
    {
        lock (_gate)
        {
            _scanStartedAt = time.GetTimestamp();
        }
    }

    /// <summary>Holds the scans of events back. False, and nothing is held back, when the tracker has ended.</summary>
    public bool TryBeginSuppression()
    {
        lock (_gate)
        {
            if (_state == RepositoryRefreshState.Disposed)
            {
                return false;
            }

            if (_suppressionCount++ == 0)
            {
                _dirtiedWhileSuppressed = false;
                _coalescedEvents = 0;
                _manualBypasses = 0;
                _suppressionStartedAt = Stopwatch.GetTimestamp();
            }

            return true;
        }
    }

    public SuppressionEnd EndSuppression()
    {
        lock (_gate)
        {
            if (_suppressionCount == 0 || --_suppressionCount > 0)
            {
                return default;
            }

            var end = new SuppressionEnd(true, _dirtiedWhileSuppressed || _failures > 0, _coalescedEvents, _manualBypasses, _suppressionStartedAt);
            _dirtiedWhileSuppressed = false;
            // The window starts now: what the scope wrote until its end belongs to one scan.
            _firstUnseenEventAt = null;
            return end;
        }
    }

    /// <summary>Counts a manual refresh that ran while a suppression scope was open (it is never suppressed).</summary>
    public void NoteManualRefresh()
    {
        lock (_gate)
        {
            if (_suppressionCount > 0)
            {
                _manualBypasses++;
            }
        }
    }

    public RepositoryRefreshState State
    {
        get { lock (_gate) { return _state; } }
    }

    /// <summary>Records an event and schedules the scan for it.</summary>
    public void ScheduleDebouncedRefresh()
    {
        lock (_gate)
        {
            ScheduleDebouncedRefresh_NoLock();
        }
    }

    /// <summary>Forgets the failures: their cause is gone. The scan comes one window from now.</summary>
    public void ScheduleAfterRecovery()
    {
        lock (_gate)
        {
            _retries = 0;
            _earliestScanAt = null;
            // The window starts now, except when nothing had failed: then the events before are due at their longest wait.
            if (_failures > 0)
            {
                _firstUnseenEventAt = null;
            }

            _failures = 0;
            _hasRecoveredDuringScan = true;
            ScheduleDebouncedRefresh_NoLock();
        }
    }

    /// <summary>
    /// Schedules another try of a failed scan when no event has scheduled one. Events that come before it replace it.
    /// Returns what follows, and which retry it is.
    /// </summary>
    public (AfterFailure Next, int Retry) ScheduleRetry(int[] delaysSeconds)
    {
        lock (_gate)
        {
            if (_state is RepositoryRefreshState.Refreshing or RepositoryRefreshState.RefreshingAndDirty)
            {
                // A caller's scan began since the failed one ended, and takes the place of the retry.
                _hasTakenOver = true;
                return (AfterFailure.AnotherScan, _retries);
            }

            if (_state != RepositoryRefreshState.Clean)
            {
                return (AfterFailure.AnotherScan, _retries);
            }

            if (_retries >= delaysSeconds.Length)
            {
                return (AfterFailure.GiveUp, _retries);
            }

            if (_suppressionCount > 0)
            {
                _dirtiedWhileSuppressed = true;
                _coalescedEvents++;
                return (AfterFailure.AnotherScan, _retries);
            }

            _state = RepositoryRefreshState.Dirty;
            SetTimer_NoLock(TimeSpan.FromSeconds(Math.Max(1, delaysSeconds[_retries])));
            return (AfterFailure.Retry, ++_retries);
        }
    }

    /// <summary>Whether the last scans failed, more of them than the retries. False when the folder is no longer watched.</summary>
    public bool HasFailedMoreOftenThan(int retries)
    {
        lock (_gate)
        {
            return _state != RepositoryRefreshState.Disposed && _failedInRow > retries;
        }
    }

    /// <summary>Whether the App was told of this failure since the last good read of the repository.</summary>
    public bool IsReported(string errorCode, long lastGoodVersion)
    {
        lock (_gate)
        {
            return _reported is { } reported && reported.ErrorCode == errorCode && reported.Version > lastGoodVersion;
        }
    }

    public void NoteReported(string errorCode, long version)
    {
        lock (_gate)
        {
            _reported = (errorCode, version);
        }
    }

    private void Count_NoLock(ScanOutcome outcome) =>
        _failedInRow = outcome switch
        {
            ScanOutcome.Answered => 0,
            ScanOutcome.Failed => _failedInRow + 1,
            _ => _failedInRow,
        };

    /// <summary>Caller holds <see cref="_gate"/>.</summary>
    private void ScheduleDebouncedRefresh_NoLock()
    {
        // A Sync is rewriting this repository's .git metadata: remember that something changed and let the
        // end of the scope schedule the one refresh, rather than scanning (or queueing a follow-up) per event.
        if (_suppressionCount > 0 && _state != RepositoryRefreshState.Disposed)
        {
            _dirtiedWhileSuppressed = true;
            _coalescedEvents++;
            return;
        }

        if (_state == RepositoryRefreshState.Disposed)
        {
            return;
        }

        _firstUnseenEventAt ??= time.GetTimestamp();
        if (_state is RepositoryRefreshState.Refreshing or RepositoryRefreshState.RefreshingAndDirty)
        {
            // The end of the scan schedules the next one.
            _state = RepositoryRefreshState.RefreshingAndDirty;
            return;
        }

        // Dirty already: reset the same timer so the scan runs after the last event, not the first, but not later than
        // the longest wait. Disposing and replacing the timer drops the callback on a busy thread pool
        // (CI never observes a scan) and can also let a slow burst start a second scan.
        _state = RepositoryRefreshState.Dirty;
        var left = longestWait - time.GetElapsedTime(_firstUnseenEventAt.Value);
        Arm_NoLock(left < debounce ? left : debounce);
    }

    /// <summary>The time that is <paramref name="delay"/> from now, as a timestamp.</summary>
    private long After_NoLock(TimeSpan delay) => time.GetTimestamp() + (long)(delay.TotalSeconds * time.TimestampFrequency);

    /// <summary>How long events have to wait at least; zero when they need not. Caller holds <see cref="_gate"/>.</summary>
    private TimeSpan UntilEarliestScan_NoLock()
    {
        var wait = _earliestScanAt is { } earliest ? time.GetElapsedTime(time.GetTimestamp(), earliest) : TimeSpan.Zero;
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    /// <summary>The distance from the end of a scan to the next one that an event starts. Caller holds <see cref="_gate"/>.</summary>
    private TimeSpan DistanceToNextScan_NoLock()
    {
        if (_failures == 0)
        {
            return debounce;
        }

        var growing = TimeSpan.FromSeconds(1 << Math.Min(_failures - 1, 4));
        growing = growing < LongestDistanceAfterFailures ? growing : LongestDistanceAfterFailures;
        var took = _failedScanTook < LongestDistanceAfterSlowFailure ? _failedScanTook : LongestDistanceAfterSlowFailure;
        var distance = growing > took ? growing : took;
        return distance > debounce ? distance : debounce;
    }

    /// <summary>Sets the timer for events, not earlier than <see cref="_earliestScanAt"/>. Caller holds <see cref="_gate"/>.</summary>
    private void Arm_NoLock(TimeSpan delay)
    {
        var wait = UntilEarliestScan_NoLock();
        if (wait > delay)
        {
            delay = wait;
        }

        SetTimer_NoLock(delay);
    }

    /// <summary>Caller holds <see cref="_gate"/>.</summary>
    private void SetTimer_NoLock(TimeSpan delay)
    {
        // Created disarmed so it cannot fire before this field assignment, then armed with Change.
        _debounceTimer ??= time.CreateTimer(
            static state => ((RepositoryRefreshTracker)state!).OnDebounceTimer(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        // A timer counts whole milliseconds and drops the rest: rounded up, it does not come too early.
        _debounceTimer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
    }

    private void OnDebounceTimer()
    {
        lock (_gate)
        {
            // Also the second callback of a timer that was set again while its first one was on the way.
            if (_state != RepositoryRefreshState.Dirty)
            {
                return;
            }

            // A timer armed before the scope opened: keep the repository Dirty without a timer; the scope's end
            // re-arms it.
            if (_suppressionCount > 0)
            {
                _dirtiedWhileSuppressed = true;
                _coalescedEvents++;
                return;
            }

            // Without an event this is a retry, which has a delay of its own.
            if (_firstUnseenEventAt is not null)
            {
                // A callback that was on the way when the timer was set again comes too early.
                if (UntilEarliestScan_NoLock() > TimeSpan.Zero)
                {
                    Arm_NoLock(TimeSpan.Zero);
                    return;
                }

                // When this scan fails, the change is as unseen as the first one: it gets all retries.
                _retries = 0;
            }

            // In the same lock as the check, so nothing gets between the decision and the scan.
            BeginRefresh_NoLock();
        }

        startScan(this);
    }

    /// <summary>Caller holds <see cref="_gate"/>.</summary>
    private void BeginRefresh_NoLock()
    {
        _debounceTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _firstUnseenEventAt = null;
        _earliestScanAt = null;
        _scanStartedAt = null;
        _hasRecoveredDuringScan = false;
        _hasTakenOver = false;
        _state = RepositoryRefreshState.Refreshing;
    }

    /// <summary>Attempts to move into Refreshing. Returns false when a scan is already in flight; in that case
    /// <paramref name="coalescedTask"/> resolves to the result of a scan after it. Null there: the tracker has ended.</summary>
    /// <param name="includeLineStats">Whether the caller wants lines to be counted, for the case that it waits for a later scan.</param>
    public bool TryBeginRefresh(bool includeLineStats, out Task<GitChangeStatusResult>? coalescedTask)
    {
        lock (_gate)
        {
            if (_state is RepositoryRefreshState.Refreshing or RepositoryRefreshState.RefreshingAndDirty)
            {
                _state = RepositoryRefreshState.RefreshingAndDirty;
                ref var pending = ref includeLineStats ? ref _pendingCountCompletion : ref _pendingCompletion;
                pending ??= new TaskCompletionSource<GitChangeStatusResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                coalescedTask = pending.Task;
                return false;
            }

            if (_state == RepositoryRefreshState.Disposed)
            {
                coalescedTask = null;
                return false;
            }

            var isScheduled = _state == RepositoryRefreshState.Dirty;
            BeginRefresh_NoLock();
            _hasTakenOver = isScheduled;
            coalescedTask = null;
            return true;
        }
    }

    /// <summary>
    /// Ends the current scan, also one that was cancelled. Returns true when another one must run immediately because callers arrived while it was in
    /// flight; the state stays Refreshing then. Their answer is never that of the scan before, so it always reflects state at or after the moment they
    /// started waiting. Who wants no count comes first, because that scan is short and a count can take half a minute, but only once: then the count is due,
    /// whoever else came. Events that arrived are seen by the next scan, or get one scheduled here.
    /// </summary>
    /// <param name="wantsLineStats">Whether the callers of the next scan want its lines counted.</param>
    /// <param name="completionToSignal">The callers that the ended scan was for; null when it was for none that waited.</param>
    public bool EndRefresh(ScanOutcome outcome, out bool wantsLineStats, out TaskCompletionSource<GitChangeStatusResult>? completionToSignal)
    {
        lock (_gate)
        {
            Count_NoLock(outcome);
            completionToSignal = _runningCompletion;
            _runningCompletion = null;
            wantsLineStats = _pendingCountCompletion is not null && (_isCountDue || _pendingCompletion is null);
            _isCountDue = _pendingCountCompletion is not null && !wantsLineStats;
            ref var next = ref wantsLineStats ? ref _pendingCountCompletion : ref _pendingCompletion;
            if (_state == RepositoryRefreshState.Disposed || next is null)
            {
                FinishRefresh_NoLock(outcome);
                return false;
            }

            // It takes over what came during this scan, and what this one did not answer.
            _hasTakenOver = _firstUnseenEventAt is not null || (_hasTakenOver && outcome != ScanOutcome.Answered);
            _firstUnseenEventAt = null;
            _hasRecoveredDuringScan = false;
            _state = RepositoryRefreshState.Refreshing;
            (_runningCompletion, next) = (next, null);
            return true;
        }
    }

    /// <summary>The scan is over. Events that arrived during it get theirs, at the distance that its outcome asks for. Caller holds <see cref="_gate"/>.</summary>
    private void FinishRefresh_NoLock(ScanOutcome outcome)
    {
        if (_state == RepositoryRefreshState.Disposed)
        {
            return;
        }

        if (outcome == ScanOutcome.Answered)
        {
            _failures = 0;
            _retries = 0;
        }
        else if (outcome == ScanOutcome.Failed && !_hasRecoveredDuringScan)
        {
            _failures++;
            _failedScanTook = _scanStartedAt is { } start ? time.GetElapsedTime(start) : TimeSpan.Zero;
        }

        var isDirty = _state == RepositoryRefreshState.RefreshingAndDirty || (_hasTakenOver && outcome != ScanOutcome.Answered);
        _hasTakenOver = false;
        _state = RepositoryRefreshState.Clean;
        _earliestScanAt = After_NoLock(DistanceToNextScan_NoLock());
        if (isDirty)
        {
            ScheduleDebouncedRefresh_NoLock();
        }
    }

    /// <summary>Ends it, unless a scan runs or is scheduled or an operation holds the scans back.</summary>
    public bool TryDisposeIdle()
    {
        lock (_gate)
        {
            if (_state == RepositoryRefreshState.Clean && _suppressionCount == 0)
            {
                Dispose();
            }

            return _state == RepositoryRefreshState.Disposed;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _runningCompletion?.TrySetCanceled();
            _pendingCompletion?.TrySetCanceled();
            _pendingCountCompletion?.TrySetCanceled();
            _state = RepositoryRefreshState.Disposed;
        }
    }
}
