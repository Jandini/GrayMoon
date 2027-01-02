using System.Threading.Channels;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.BranchHistory;

/// <summary>
/// Keeps the stored branch histories in step with the checkouts. It never looks on its own: a read starts because a
/// status scan showed another HEAD, a command may have moved a branch, a page asked, or the Worker is back.
/// </summary>
/// <remarks>
/// <para>
/// Events are collected first and looked up in the database by one loop, so any number of them that arrive during a
/// lookup cost one more lookup. A checkout is read by one job at a time. An event for a checkout that is being read
/// makes it be read once more afterwards, so the last answer stored is always from after the last event. An event whose
/// lookup fails because the database was busy or full is kept until the next event comes; nothing is repeated by itself. After
/// any other failure it is dropped: it was a hint, and opening Activity or Refresh reads every history again. A read follows
/// the same rule, but another failure is stored as Failed, so that no page waits for it. What could not be stored at all is
/// known here (<see cref="HasUnstoredRead"/>), because the row still says that the read is on its way.
/// </para>
/// <para>
/// The queue holds each checkout once, so it cannot grow beyond the number of stored rows. No database transaction
/// and no lock is held while the Worker reads.
/// </para>
/// <para>
/// A status scan comes with every edit, so it starts a read only when it shows something the last read of that checkout did
/// not see (<see cref="HasNews"/>). What a read saw is kept in memory: after a start of the App every history without
/// an answer is read once more anyway, when the Worker connects.
/// </para>
/// </remarks>
public sealed class BranchHistoryHydrator(
    IServiceScopeFactory scopeFactory,
    BranchHistoryStore store,
    IWorkspaceGitChangesNotifier gitChanges,
    IWorkspaceGitChangesMonitoringPause pause,
    WorkerConnectionTracker workerConnection,
    IBranchHistoryNotifier notifier,
    IOptions<BranchHistoryOptions> options,
    ILogger<BranchHistoryHydrator> logger) : BackgroundService, IBranchHistoryRefreshSignal
{
    private readonly object _gate = new();
    private readonly Dictionary<BranchHistoryKey, Job> _jobs = [];
    private readonly Dictionary<BranchHistoryKey, LastRead> _lastReads = [];
    private readonly HashSet<BranchHistoryKey> _unstored = [];
    private readonly Channel<BranchHistoryKey> _queue = Channel.CreateUnbounded<BranchHistoryKey>();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private Events _events = new();
    private bool _isLookingUp;
    private TaskCompletionSource? _idle;

    public void RefsMayHaveMoved(params IEnumerable<int> workspaceRepositoryIds) => Collect(e => e.Repositories.UnionWith(workspaceRepositoryIds));

    /// <summary>
    /// Forgets the last reads of deleted rows. Only a checkout with a row is read. A context gets its first rows when
    /// it is opened or refreshed, and a signal adds only repositories that joined it since, so doing this whenever Activity
    /// is opened keeps the memory close to the size of the table.
    /// </summary>
    public void ForgetDeleted() => Collect(e => e.RowsMayBeGone = true);

    /// <summary>Reads these checkouts in this order. One that waits already keeps its place; one that is being read is read again.</summary>
    public void Enqueue(IEnumerable<BranchHistoryKey> keys)
    {
        lock (_gate)
        {
            foreach (var key in keys)
            {
                if (_jobs.TryGetValue(key, out var job))
                {
                    job.RunAgain = job.IsRunning;
                    continue;
                }

                _jobs[key] = new Job();
                _queue.Writer.TryWrite(key);
            }
        }
    }

    /// <summary>The context of a checkout for which <see cref="HasUnstoredRead"/> changed. Raised on a background thread.</summary>
    public event Action<int>? UnstoredReadsChanged;

    /// <summary>The last read of this checkout ended, and the database took neither its answer nor its failure. Nobody reads it now, whatever its row says.</summary>
    public bool HasUnstoredRead(BranchHistoryKey key)
    {
        lock (_gate)
            return _unstored.Contains(key);
    }

    private void SetUnstored(BranchHistoryKey key, bool isUnstored)
    {
        bool isChanged;
        lock (_gate)
            isChanged = isUnstored ? _unstored.Add(key) : _unstored.Remove(key);
        if (isChanged)
            UnstoredReadsChanged?.Invoke(key.ContextId);
    }

    /// <summary>Completes when no event waits and nothing is queued or being read. Used by tests.</summary>
    internal Task WhenIdleAsync()
    {
        lock (_gate)
        {
            if (IsIdle)
                return Task.CompletedTask;
            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    /// <summary>True while an event was not looked up yet. Used by tests.</summary>
    internal bool HasWaitingEvents
    {
        get
        {
            lock (_gate)
                return _isLookingUp || !_events.IsEmpty;
        }
    }

    /// <summary>How many checkouts have a remembered last read. Used by tests.</summary>
    internal int RememberedReads
    {
        get
        {
            lock (_gate)
                return _lastReads.Count;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The host runs this method on a thread of its own, so it does not hold up the start of the App.
        gitChanges.Changed += OnGitChanges;
        pause.Changed += OnPauseChanged;
        workerConnection.OnStateChanged(OnWorkerStateChanged);
        workerConnection.ConnectionReplaced += OnWorkerReplaced;
        try
        {
            await CleanUpAsync(async () =>
            {
                if (await store.MarkInterruptedAsync(stoppingToken) is > 0 and var interrupted)
                    logger.LogInformation("{Interrupted} branch histories were being read when the App stopped.", interrupted);
            }, stoppingToken);

            var readers = Enumerable.Range(0, Math.Max(1, options.Value.MaxParallelReads)).Select(_ => RunJobsAsync(stoppingToken));
            await Task.WhenAll(readers.Append(LookUpEventsAsync(stoppingToken)).Append(CleanUpAsync(async () =>
            {
                var (orphaned, expired) = await store.DeleteUnusedAsync(stoppingToken);
                if (orphaned + expired > 0)
                    logger.LogInformation("Deleted branch histories: {Orphaned} without a checkout, {Expired} unused.", orphaned, expired);
            }, stoppingToken)));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down. A row that is being read stays Loading; the next start finds it.
        }
        finally
        {
            gitChanges.Changed -= OnGitChanges;
            pause.Changed -= OnPauseChanged;
            workerConnection.RemoveStateChanged(OnWorkerStateChanged);
            workerConnection.ConnectionReplaced -= OnWorkerReplaced;
        }
    }

    // ---------------------------------------------------------------- events

    private void OnGitChanges(int workspaceId, int contextId) => Collect(e => e.Scanned.Add((workspaceId, contextId)));

    private void OnPauseChanged(int contextId)
    {
        // Reads that came during the pause left their rows stale.
        if (!pause.IsPaused(contextId))
            Collect(e => e.Resumed.Add(contextId));
    }

    private void OnWorkerReplaced() => OnWorkerStateChanged(workerConnection.State);

    private void OnWorkerStateChanged(WorkerConnectionState state)
    {
        if (state == WorkerConnectionState.Online)
            Collect(e => e.WorkerIsBack = true);
    }

    private void Collect(Action<Events> add)
    {
        lock (_gate)
            add(_events);
        _wake.Writer.TryWrite(true);
    }

    private async Task LookUpEventsAsync(CancellationToken stoppingToken)
    {
        await foreach (var _ in _wake.Reader.ReadAllAsync(stoppingToken))
        {
            Events events;
            lock (_gate)
            {
                events = _events;
                _events = new Events();
                _isLookingUp = true;
            }

            var kept = await LookUpAsync(events, stoppingToken);
            lock (_gate)
            {
                // Without a wake: they go with the next event that comes anyway.
                _events.Add(kept);
                _isLookingUp = false;
                ReportIdle();
            }
        }
    }

    /// <summary>Queues the reads these events ask for. Returns the events to keep for the next time. A lookup that fails holds up no other.</summary>
    private async Task<Events> LookUpAsync(Events events, CancellationToken cancellationToken)
    {
        var kept = new Events();
        Enqueue(events.Reads);

        foreach (var scanned in events.Scanned)
        {
            await TryAsync(
                async () => Enqueue((await store.FindMovedAsync(scanned.WorkspaceId, scanned.ContextId, cancellationToken)).Where(HasNews).Select(c => c.Key)),
                () => kept.Scanned.Add(scanned));
        }

        if (events.Repositories.Count > 0)
            await TryAsync(async () => Enqueue(await store.FindByRepositoryAsync(events.Repositories, cancellationToken)), () => kept.Repositories.UnionWith(events.Repositories));
        if (events.WorkerIsBack)
            await TryAsync(async () => Enqueue(await store.FindUnansweredAsync(null, cancellationToken)), () => kept.WorkerIsBack = true);
        else
        {
            foreach (var contextId in events.Resumed)
                await TryAsync(async () => Enqueue(await store.FindUnansweredAsync(contextId, cancellationToken)), () => kept.Resumed.Add(contextId));
        }

        if (events.RowsMayBeGone)
            await TryAsync(() => ForgetDeletedAsync(cancellationToken), () => kept.RowsMayBeGone = true);

        return kept;

        async Task TryAsync(Func<Task> lookUp, Action keep)
        {
            try
            {
                await lookUp();
            }
            catch (Exception ex) when (DbWriteConflict.IsDatabaseUnavailable(ex))
            {
                keep();
                logger.LogWarning(ex, "The database was busy or full, so the branch histories an event may have changed were not looked up. The next event does it.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The branch histories an event may have changed could not be looked up. Opening Activity or Refresh reads them.");
            }
        }
    }

    private async Task ForgetDeletedAsync(CancellationToken cancellationToken)
    {
        // Taken before the rows are listed: a checkout that is read for the first time meanwhile stays.
        List<BranchHistoryKey> remembered;
        lock (_gate)
            remembered = [.. _lastReads.Keys.Union(_unstored)];
        if (remembered.Count == 0)
            return;

        var stored = (await store.ListKeysAsync(cancellationToken)).ToHashSet();
        foreach (var key in remembered.Where(k => !stored.Contains(k)))
        {
            lock (_gate)
                _lastReads.Remove(key);
            SetUnstored(key, false);
        }
    }

    /// <summary>Whether the scans show anything that the last read of the checkout did not see.</summary>
    private bool HasNews(BranchHistoryCandidate candidate)
    {
        // Not every operation in progress is in a scan, and none of them says when it ended. Only the Worker knows.
        if (candidate.State == BranchHistoryState.Deferred)
            return true;

        lock (_gate)
        {
            if (!_lastReads.TryGetValue(candidate.Key, out var last))
                return true;

            // Only a checkout that is there can be scanned, so another scan than the last one known at the answer that it
            // cannot be reached may mean that it is back. When the read that follows says the same again, the cause is
            // another one (an old Git). No times are compared: the Worker can run on another computer.
            var mayBeBack = last.IsUnreachable && !last.WasReachedAgain && candidate.Checkout.Version != last.ScanWhenUnreachable;
            last.WasReachedAgain |= mayBeBack;
            if (mayBeBack || last.Checkout is not { } seen)
                return true;
            if (candidate.State == BranchHistoryState.Ready)
                return seen.Version != candidate.Checkout.Version;

            // That the scan fails now does not help a read, and a read beside it can make the next scan of a large
            // repository too slow as well. It is noted, so that the next scan that works is news.
            if (candidate.Checkout.View == seen.View with { CannotBeScanned = true })
            {
                last.Checkout = seen with { View = candidate.Checkout.View };
                return false;
            }

            return seen.View != candidate.Checkout.View;
        }
    }

    // ---------------------------------------------------------------- reads

    private async Task RunJobsAsync(CancellationToken stoppingToken)
    {
        await foreach (var key in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            lock (_gate)
            {
                _jobs[key].IsRunning = true;
                _events.Reads.Remove(key); // this is the read that was kept
            }

            SetUnstored(key, false);
            await ReadAsync(key, stoppingToken);

            lock (_gate)
            {
                if (_jobs[key].RunAgain)
                {
                    _jobs[key] = new Job();
                    _queue.Writer.TryWrite(key);
                }
                else
                {
                    _jobs.Remove(key);
                }

                ReportIdle();
            }
        }
    }

    /// <summary>One read of one checkout. Whatever goes wrong concerns this checkout only.</summary>
    private async Task ReadAsync(BranchHistoryKey key, CancellationToken stoppingToken)
    {
        BranchHistoryTarget? target = null;
        try
        {
            target = await store.LoadTargetAsync(key, stoppingToken);
            if (target is null)
            {
                lock (_gate)
                    _lastReads.Remove(key);
                return;
            }

            LastRead read;
            lock (_gate)
            {
                read = _lastReads.TryGetValue(key, out var before) ? before : _lastReads[key] = new LastRead();
                read.Checkout = target.Checkout;
                read.IsUnreachable = false;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var worker = scope.ServiceProvider.GetRequiredService<BranchHistoryWorkerClient>();
            if (!CanRead())
            {
                // The event that ends this finds the row by its state. It may have come before the state was stored. A row
                // that already says why it has no answer keeps that.
                if (target.Row.State is BranchHistoryState.Ready or BranchHistoryState.Missing or BranchHistoryState.Loading)
                    await SetStateAsync(target, BranchHistoryState.Stale, null, stoppingToken);
                if (CanRead())
                    Enqueue([key]);
                return;
            }

            // A history that was good a moment ago stays Ready while it is checked: most checks find nothing new.
            if (target.Row.State is BranchHistoryState.Missing or BranchHistoryState.Stale or BranchHistoryState.Failed)
                await SetStateAsync(target, BranchHistoryState.Loading, null, stoppingToken);

            var workspace = await scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>()
                .GetWorkerArgsAsync(new WorkspaceFeatureContextId(key.ContextId), stoppingToken);
            var answer = await worker.ReadAsync(workspace, target.RepositoryName, target.LikelyBranch, target.RequestFor, stoppingToken);

            if (answer.History.Coverage is GitHistoryCoverage.Deferred or GitHistoryCoverage.Unavailable)
            {
                if (answer.History.Coverage == GitHistoryCoverage.Unavailable)
                {
                    var lastScan = await store.FindScanVersionAsync(key, stoppingToken);
                    lock (_gate)
                        (read.IsUnreachable, read.ScanWhenUnreachable) = (true, lastScan);
                }

                if (await store.KeepAsync(target, answer.History, stoppingToken))
                    Publish(target, target.Row.Generation);
                return;
            }

            var generation = await store.PublishAsync(target, answer, stoppingToken);
            if (generation is null)
            {
                // The row was deleted, or the cleanup is deleting it. Who opens it meanwhile asks for another read, which begins after this one.
                logger.LogDebug("Dropped a branch history whose row is gone. ContextId={ContextId}, WorkspaceRepositoryId={WorkspaceRepositoryId}", key.ContextId, key.WorkspaceRepositoryId);
                return;
            }

            lock (_gate)
                read.WasReachedAgain = false;
            if (generation != target.Row.Generation || target.Row.State != BranchHistoryState.Ready)
                Publish(target, generation.Value);

            bool CanRead() => worker.IsAvailable && !pause.IsPaused(key.ContextId);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BranchHistoryReadException ex)
        {
            logger.LogInformation(
                "Branch history was not read. ContextId={ContextId}, WorkspaceRepositoryId={WorkspaceRepositoryId}, Reason={Reason}",
                key.ContextId, key.WorkspaceRepositoryId, ex.Message);
            await StoreFailureAsync(key, target, ex.Message, stoppingToken);
        }
        catch (Exception ex) when (DbWriteConflict.IsDatabaseUnavailable(ex))
        {
            KeepRead(key, ex);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Branch history read failed. ContextId={ContextId}, WorkspaceRepositoryId={WorkspaceRepositoryId}", key.ContextId, key.WorkspaceRepositoryId);
            await StoreFailureAsync(key, target, "The history could not be read. The log has the details.", stoppingToken);
        }
    }

    /// <summary>Without a wake: the read is done with the next event that comes anyway. Until then the row stays as it is.</summary>
    private void KeepRead(BranchHistoryKey key, Exception cause)
    {
        lock (_gate)
            _events.Reads.Add(key);
        SetUnstored(key, true);
        logger.LogWarning(
            cause, "The database was busy or full, so a branch history was not read. The next event does it. ContextId={ContextId}, WorkspaceRepositoryId={WorkspaceRepositoryId}",
            key.ContextId, key.WorkspaceRepositoryId);
    }

    private async Task StoreFailureAsync(BranchHistoryKey key, BranchHistoryTarget? target, string message, CancellationToken stoppingToken)
    {
        try
        {
            if (target is not null)
                await SetStateAsync(target, BranchHistoryState.Failed, message, stoppingToken);
            else if (await store.SetFailedAsync(key, message, stoppingToken) is { } change)
                notifier.Publish(change);
        }
        catch (Exception ex) when (DbWriteConflict.IsDatabaseUnavailable(ex))
        {
            KeepRead(key, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            SetUnstored(key, true);
            logger.LogError(ex, "The failed branch history read could not be stored. ContextId={ContextId}, WorkspaceRepositoryId={WorkspaceRepositoryId}", key.ContextId, key.WorkspaceRepositoryId);
        }
    }

    private async Task SetStateAsync(BranchHistoryTarget target, BranchHistoryState state, string? error, CancellationToken cancellationToken)
    {
        if (await store.SetStateAsync(target.HistoryId, state, error, cancellationToken))
            Publish(target, target.Row.Generation);
    }

    private void Publish(BranchHistoryTarget target, long generation) =>
        notifier.Publish(new BranchHistoryChange(target.WorkspaceId, target.Key.ContextId, target.RepositoryId, generation));

    /// <summary>A step of the start. A failure is logged and ends that step only.</summary>
    private async Task CleanUpAsync(Func<Task> step, CancellationToken stoppingToken)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The stored branch histories could not be checked after the start.");
        }
    }

    private bool IsIdle => _jobs.Count == 0 && !_isLookingUp && _events.IsEmpty;

    /// <summary>Must run while holding the lock.</summary>
    private void ReportIdle()
    {
        if (!IsIdle || _idle is null)
            return;
        _idle.TrySetResult();
        _idle = null;
    }

    private sealed class Job
    {
        public bool IsRunning { get; set; }
        public bool RunAgain { get; set; }
    }

    /// <summary>What the last read of a checkout started from and how it ended. Used under the lock.</summary>
    private sealed class LastRead
    {
        public ScannedCheckout? Checkout { get; set; }

        /// <summary>The Worker answered that the checkout cannot be read.</summary>
        public bool IsUnreachable { get; set; }

        /// <summary>The version of the last scan that was stored at that answer; null when there was none.</summary>
        public long? ScanWhenUnreachable { get; set; }

        /// <summary>A scan after <see cref="ScanWhenUnreachable"/> led to another read already.</summary>
        public bool WasReachedAgain { get; set; }
    }

    private sealed class Events
    {
        public HashSet<(int WorkspaceId, int ContextId)> Scanned { get; } = [];
        public HashSet<int> Repositories { get; } = [];
        public HashSet<int> Resumed { get; } = [];

        /// <summary>Reads that the database had no room for.</summary>
        public HashSet<BranchHistoryKey> Reads { get; } = [];
        public bool WorkerIsBack { get; set; }
        public bool RowsMayBeGone { get; set; }
        public bool IsEmpty => Scanned.Count == 0 && Repositories.Count == 0 && Resumed.Count == 0 && Reads.Count == 0 && !WorkerIsBack && !RowsMayBeGone;

        public void Add(Events other)
        {
            Scanned.UnionWith(other.Scanned);
            Repositories.UnionWith(other.Repositories);
            Resumed.UnionWith(other.Resumed);
            Reads.UnionWith(other.Reads);
            WorkerIsBack |= other.WorkerIsBack;
            RowsMayBeGone |= other.RowsMayBeGone;
        }
    }
}
