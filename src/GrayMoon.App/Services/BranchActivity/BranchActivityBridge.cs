using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>Whether what is stored of the context can still change with its checkouts.</summary>
public enum BranchActivityMonitoring
{
    Active,

    /// <summary>GrayMoon creates or removes the folders of the context.</summary>
    Paused,

    /// <summary>No Worker that can be used is connected. The Worker card says so; nothing else has to.</summary>
    WorkerAway,

    /// <summary>The context is not in the Workspace any more. There are no repositories.</summary>
    ContextRemoved,
}

/// <summary>Why it is not known whether a repository has uncommitted files. The first one that is true.</summary>
public enum BranchActivityUnknownReason
{
    MonitoringPaused,
    WorkerAway,

    /// <summary>The last read failed. Also when it was the first one.</summary>
    ReadFailed,

    /// <summary>No read was stored since the last time when nobody listened, or none at all.</summary>
    NotRead,
}

/// <param name="Error">The text of the failed read; null for the other reasons.</param>
public sealed record BranchActivityUnknownRepository(int Id, string Name, BranchActivityUnknownReason Reason, string? Error);

/// <summary>What changes about a repository while the map is open. The names are those of the manifest (<c>ActivityRepository</c>).</summary>
/// <param name="State">Missing, Loading, Ready, Stale, Deferred or Failed.</param>
/// <param name="Coverage">Null before the first answer, as in the manifest.</param>
/// <param name="PendingCount">Paths with uncommitted changes; null when it is not known now: never scanned, or nobody can scan.</param>
public sealed record BranchActivityRepositoryStatus(int Id, string State, string? Coverage, string? Reason, string? Error, int? PendingCount)
{
    public string Name { get; init; } = "";

    /// <summary>Why the last read of the working tree failed; null when it was good, and when there is no checkout. <see cref="Error"/> is that of the history.</summary>
    public string? ReadError { get; init; }

    /// <summary>Whether <c>.../pending/{repositoryId}</c> has the list of them. Unknown or NoCheckout exactly when <see cref="PendingCount"/> is null.</summary>
    public BranchActivityPendingState PendingState { get; init; }

    /// <summary>It needs repair or is being removed. Its files count as uncommitted, and Changes does not list them.</summary>
    public bool IsNotListed { get; init; }

    /// <summary>It has no checkout here any more, and the files of its last good read are still stored. Changes lists them.</summary>
    public bool HasOldFiles { get; init; }

    /// <summary>
    /// <see cref="GrayMoon.Application.BranchActivity.ActivityPendingFiles.Version"/>, the same text of digits: load the list again when it is higher than
    /// the one of the list that is shown. Null when the repository was never scanned or has no checkout. It stays while nobody can scan.
    /// </summary>
    public string? PendingVersion { get; init; }

    /// <summary>
    /// A text to compare for equality only. Another one than before: nobody listened for a time since then (the Worker was away or replaced, or the monitoring paused), and
    /// what is new in the list can be from that time. Null when the repository was not scanned after it: the list of that time is still to come.
    /// It is told on its own because these updates are states: an absence that was over before one was read is in none of them.
    /// </summary>
    public string? Gap { get; init; }

    /// <summary>The last commit of the stored history; null when there is none.</summary>
    public string? TipSha { get; init; }

    /// <summary>Another value means other commits, or another description of them in the manifest.</summary>
    internal (int HistoryId, long Generation) Source { get; init; }
}

/// <summary>Everything the page shows of the context apart from the map itself.</summary>
public sealed record BranchActivityStatus
{
    public required int WorkspaceId { get; init; }
    public required int ContextId { get; init; }
    public required BranchActivityMonitoring Monitoring { get; init; }

    /// <summary>
    /// The last read of the database failed. The rest is from the read before it, or empty when there was none. The next
    /// event reads again, and so do Refresh and showing Activity.
    /// </summary>
    public bool IsReadFailed { get; init; }

    /// <summary>
    /// The sum of <see cref="BranchActivityRepositoryStatus.PendingCount"/>, also of those that are too many to draw. A repository without a
    /// checkout in this context has no working tree and is left out. Null when one of the others is not known now, and when there are no others.
    /// </summary>
    public int? UncommittedFiles { get; init; }

    /// <summary>At least one repository has a working tree in this context (<see cref="RepositoryCheckout"/>).</summary>
    public bool HasCheckout => Repositories.Any(r => r.PendingState != BranchActivityPendingState.NoCheckout);

    /// <summary>The repositories with a checkout whose state is not known now, each with its reason.</summary>
    public IReadOnlyList<BranchActivityUnknownRepository> UnknownRepositories =>
    [
        .. from r in Repositories
           where r.PendingState != BranchActivityPendingState.NoCheckout
           let reason = ReasonOf(r)
           where reason is not null
           select new BranchActivityUnknownRepository(
               r.Id, r.Name, reason.Value, reason == BranchActivityUnknownReason.ReadFailed ? r.ReadError : null),
    ];

    /// <summary>
    /// Proven to have no uncommitted file: there is a checkout, the state of each one is known, and no file is in one. False says nothing: it can also be that
    /// something is not known.
    /// </summary>
    public bool IsClean => WasRead && !IsReadFailed && HasCheckout && UncommittedFiles == 0 && UnknownRepositories.Count == 0;

    private BranchActivityUnknownReason? ReasonOf(BranchActivityRepositoryStatus repository) =>
        Monitoring == BranchActivityMonitoring.Paused ? BranchActivityUnknownReason.MonitoringPaused
        : Monitoring == BranchActivityMonitoring.WorkerAway ? BranchActivityUnknownReason.WorkerAway
        : repository.ReadError is not null ? BranchActivityUnknownReason.ReadFailed
        : repository.Gap is null || repository.PendingCount is null ? BranchActivityUnknownReason.NotRead
        : null;

    /// <summary>
    /// Commits on the main lines after the last seen ones (<see cref="BranchActivityBridge.SetLastSeen"/>); 0 until those are
    /// set. For a page that does not show the map. The map counts its own.
    /// </summary>
    public required int UnseenCommits { get; init; }

    /// <summary>The stored histories have at least one step for the map, seen or not. False as long as none was read.</summary>
    public bool HasCommits { get; init; }

    /// <summary>By <see cref="BranchActivityRepositoryStatus.Id"/>.</summary>
    public required IReadOnlyList<BranchActivityRepositoryStatus> Repositories { get; init; }

    /// <summary>
    /// The repositories of the context could not be asked for, so those without a history are not being read. A later check that works ends it.
    /// </summary>
    public bool HasCheckFailed { get; init; }

    /// <summary>False until the context was read once.</summary>
    internal bool WasRead { get; init; } = true;

    /// <summary>One for each time a context was opened: away and back begins from the start.</summary>
    internal object? Opening { get; init; }
}

/// <summary>One change for one subscriber, with everything that happened since the one before it.</summary>
/// <param name="HistoryChanged">
/// Load the manifest again: something that it says of a repository is another one, the state of a read that ended without commits among it. True in the
/// first update of a context, unless its read failed.
/// </param>
/// <param name="Changed">The repositories that are new or different. All of them in the first update.</param>
/// <param name="IsFirst">
/// Everything about this context: forget what was shown before. The first update for this subscriber, and after a failed first
/// read also the one that has the state.
/// </param>
public sealed record BranchActivityUpdate(
    BranchActivityStatus Status, bool HistoryChanged, IReadOnlyList<BranchActivityRepositoryStatus> Changed, bool IsFirst);

/// <summary>The last commit of a repository the person saw, as <c>activity-state.js</c> keeps it. Comes from the browser and is not trusted.</summary>
/// <param name="Sha">Empty when the repository had no commits.</param>
/// <param name="Time">Seconds since 1970; null when it is not known.</param>
public sealed record BranchActivityLastSeen(int RepositoryId, string? Sha, long? Time);

/// <summary>
/// Tells the Changes page of one circuit what happens to the context it shows. It listens to what the App reports anyway
/// (stored histories, stored status scans, the monitoring pause, the Worker connection), reads the stored rows once for all
/// events of a moment, and passes on what is different. It never scans and never asks on its own; a scan that found
/// nothing new ends here.
/// </summary>
/// <remarks>
/// <para>
/// Call <see cref="Open"/>, <see cref="Close"/> and <see cref="Subscribe"/> on the dispatcher of the circuit. Updates run
/// there too, and each one looks again whether its context is still the open one. So nothing about a context arrives after
/// the call that left it. A handler that awaits compares <see cref="BranchActivityStatus.ContextId"/> after it.
/// </para>
/// <para>
/// Every subscriber has its own turn: while its handler runs, news is collected for it, and then it gets the latest state in
/// one update. A slow browser gets fewer updates, not a queue of them, and a handler that never returns only stops its own.
/// What a handler failed on is not lost: the next update has it too.
/// </para>
/// <para>
/// Nothing is read while nobody subscribes.
/// </para>
/// <para>
/// When the person selects another context, the page calls <see cref="HideActivity"/>, then <see cref="Open"/>, and
/// <see cref="ShowActivityAsync"/> when it knows that it shows Activity there. A context is watched for days, so only one
/// whose Activity somebody looked at should be.
/// </para>
/// </remarks>
public sealed class BranchActivityBridge(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IBranchHistoryCache cache,
    IBranchHistoryNotifier history,
    IWorkspaceGitChangesNotifier gitChanges,
    IWorkspaceGitChangesMonitoringPause pause,
    WorkerConnectionTracker workerConnection,
    WorkspaceGitChangesListening listening,
    IWorkerBridge worker,
    IOptions<BranchHistoryOptions> options,
    TimeProvider timeProvider,
    ILogger<BranchActivityBridge> logger) : IDisposable
{
    /// <summary>Events that come within this time of the first one are one read.</summary>
    internal static readonly TimeSpan CollectTime = TimeSpan.FromMilliseconds(250);

    // Also held while listening begins and ends, so that the two cannot overlap. None of the sources holds a lock
    // while it calls a handler.
    private readonly object _gate = new();
    private readonly List<Subscriber> _subscribers = [];
    private Session? _session;
    private bool _isActivityShown;
    private bool _isDisposed;

    /// <summary>
    /// The page shows this context from now on. The first update follows at once, from the database. Calling it again for the
    /// same context does nothing. Not during prerendering. While Activity is shown, the histories of the new context are
    /// checked and watched in place of those of the old one: call <see cref="HideActivity"/> first when the view there is not known.
    /// </summary>
    public void Open(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        Session? before;
        Session session;
        bool isActivityShown;
        lock (_gate)
        {
            if (_isDisposed || (_session is { } open && open.WorkspaceId == workspaceId && open.ContextId == contextId))
                return;
            before = _session;
            _session = session = new Session(workspaceId, contextId);
            if (before is null)
                Listen();
            isActivityShown = _isActivityShown;
            if (isActivityShown)
                StartRenewal(session);
        }

        before?.Dispose();
        Signal(session);
        if (isActivityShown)
            _ = Task.Run(() => RenewAsync(session));
    }

    /// <summary>The page shows no context and no Activity. <see cref="Open"/> starts again.</summary>
    public void Close()
    {
        Session? before;
        lock (_gate)
        {
            before = _session;
            _session = null;
            _isActivityShown = false;
            if (before is not null)
                StopListening();
        }

        before?.Dispose();
    }

    /// <summary>
    /// <paramref name="onUpdate"/> gets everything about the open context, and later about every other one that is opened,
    /// until the returned object is disposed.
    /// </summary>
    /// <param name="invokeAsync"><c>InvokeAsync</c> of the component.</param>
    public IDisposable Subscribe(Func<Func<Task>, Task> invokeAsync, Func<BranchActivityUpdate, Task> onUpdate)
    {
        var subscriber = new Subscriber(this, invokeAsync, onUpdate);
        lock (_gate)
        {
            if (_isDisposed)
                return subscriber;
            _subscribers.Add(subscriber);
            if (_session is not { } session)
                return subscriber;
            if (session.HasNews || session.Status is not { IsReadFailed: false })
            {
                session.HasNews = true;
                StartReading(session);
            }
            else
            {
                StartDelivery(subscriber);
            }
        }

        return subscriber;
    }

    /// <summary>
    /// Activity is in view: the histories of the open context are checked now, and are kept current for as long as the page
    /// stays open, however long that is. It stays so for every context that is opened, until <see cref="HideActivity"/>.
    /// </summary>
    /// <param name="firstRepositoryIds">Repositories to read before the others (selected and visible).</param>
    public async Task ShowActivityAsync(IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default)
    {
        Session? session;
        int check;
        lock (_gate)
        {
            if (_isDisposed)
                return;
            _isActivityShown = true;
            session = _session;
            if (session is null)
                return;
            StartRenewal(session);
            check = session.BeginCheck();
        }

        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Ended);
        try
        {
            await cache.EnsureWatchedAsync(session.ContextId, firstRepositoryIds, end.Token);
        }
        catch (OperationCanceledException) when (session.Ended.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return; // The page left the context.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EndCheck(session, check, hasFailed: true);
            throw;
        }

        EndCheck(session, check, hasFailed: false);
    }

    private int BeginCheck(Session session)
    {
        lock (_gate)
            return session.BeginCheck();
    }

    /// <summary>Checks can run together. One that began before another that ended already says nothing new.</summary>
    private void EndCheck(Session session, int check, bool hasFailed)
    {
        lock (_gate)
        {
            if (check < session.LastEndedCheck)
                return;
            (session.LastEndedCheck, session.HasCheckFailed) = (check, hasFailed);
        }

        Signal(session);
    }

    /// <summary>Activity is not in view any more. The histories are still watched for <see cref="BranchHistoryOptions.WatchedDays"/>.</summary>
    public void HideActivity()
    {
        lock (_gate)
        {
            _isActivityShown = false;
            _session?.StopRenewal();
        }
    }

    /// <summary>Must run while holding the lock.</summary>
    private void StartRenewal(Session session)
    {
        // Well before the histories stop being watched. This is no poll: it renews once in days.
        var period = TimeSpan.FromDays(Math.Clamp(options.Value.WatchedDays / 2.0, 0.5, 7));
        session.Renewal ??= timeProvider.CreateTimer(_ => _ = RenewAsync(session), null, period, period);
    }

    /// <summary>
    /// Refresh: checks the histories of the open context, or of some of its repositories, against their checkouts, and reads
    /// the stored state again. After a check that failed it does that one, for all of them: only then the context counts as viewed, and its
    /// histories are kept and read again with later events.
    /// </summary>
    public async Task RefreshAsync(IReadOnlyCollection<int>? repositoryIds = null, CancellationToken cancellationToken = default)
    {
        Session? session;
        int? repeated;
        lock (_gate)
        {
            session = _session;
            if (session is null)
                return;
            repeated = session.HasCheckFailed ? session.BeginCheck() : null;
        }

        Signal(session);
        if (repeated is not { } check)
        {
            // Not a check: that this works says nothing about one that is under way.
            await cache.RequestRefreshAsync(session.ContextId, repositoryIds, cancellationToken);
            return;
        }

        await cache.EnsureWatchedAsync(session.ContextId, repositoryIds, cancellationToken);
        EndCheck(session, check, hasFailed: false);
    }

    /// <summary>
    /// For a page that shows no Activity and wants to know <see cref="BranchActivityStatus.HasCommits"/>: repositories whose history was never read are
    /// read as when Activity opens. Each one is asked for once while the context is open, whatever comes of it, and only when its checkout can be read now.
    /// Nothing is asked while a stored history has commits already. The answer comes as an update.
    /// </summary>
    public void ReadMissingHistories(WorkspaceFeatureContextId contextId)
    {
        lock (_gate)
        {
            if (_isActivityShown || _session is not { Status: { HasCommits: false } status } session || session.ContextId != contextId
                || PendingFiles.MonitoringOf(contextId.Value, pause, worker) != BranchActivityMonitoring.Active)
                return;
            // A number of changed files: the last scan found the checkout.
            var missing = status.Repositories
                .Where(r => r is { State: nameof(BranchHistoryState.Missing), PendingCount: not null } && session.AskedFor.Add(r.Id)).Select(r => r.Id).ToList();
            if (missing.Count > 0)
                _ = Task.Run(() => ReadFirstAsync(session, missing));
        }
    }

    /// <summary>
    /// Repositories without a history, also those that joined the context while Activity is shown. Nothing else asks for it before the first Sync, and the map would wait for it.
    /// </summary>
    private async Task ReadFirstAsync(Session session, IReadOnlyCollection<int> repositoryIds)
    {
        var check = BeginCheck(session);
        try
        {
            await cache.RequestRefreshAsync(session.ContextId, repositoryIds, session.Ended);
        }
        catch (OperationCanceledException) when (session.Ended.IsCancellationRequested)
        {
            // The page left the context.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The branch histories of new repositories could not be asked for. ContextId={ContextId}", session.ContextId);
            EndCheck(session, check, hasFailed: true);
        }
    }

    /// <summary>
    /// What <c>activity.state</c> has in <c>lastSeen</c>, for <see cref="BranchActivityStatus.UnseenCommits"/>: after the stored
    /// state was read, and again when Activity is left. Ignored when another context is open by now.
    /// </summary>
    public void SetLastSeen(WorkspaceFeatureContextId contextId, IReadOnlyCollection<BranchActivityLastSeen> lastSeen)
    {
        Session? session;
        lock (_gate)
        {
            session = _session;
            if (session is null || session.ContextId != contextId)
                return;
            session.LastSeen = lastSeen.DistinctBy(s => s.RepositoryId).ToDictionary(s => s.RepositoryId);
        }

        Signal(session);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _isDisposed = true;
            _subscribers.Clear();
        }

        Close();
    }

    /// <summary>Something happened to the open context, and it is read now or in a moment.</summary>
    internal bool IsReading
    {
        get
        {
            lock (_gate)
                return _session is { IsReading: true };
        }
    }

    /// <summary>As <see cref="IsReading"/>, or an update is on its way to a subscriber.</summary>
    internal bool IsBusy
    {
        get
        {
            lock (_gate)
                return _session is { IsReading: true } || _subscribers.Exists(s => s.IsDelivering);
        }
    }

    // ---------------------------------------------------------------- events

    private void Listen()
    {
        history.Changed += OnHistoryChanged;
        cache.UnstoredReadsChanged += OnUnstoredReadsChanged;
        gitChanges.Changed += OnGitChanges;
        pause.Changed += OnPauseChanged;
        workerConnection.OnStateChanged(OnWorkerStateChanged);
        workerConnection.ConnectionReplaced += OnWorkerReplaced;
    }

    private void StopListening()
    {
        history.Changed -= OnHistoryChanged;
        cache.UnstoredReadsChanged -= OnUnstoredReadsChanged;
        gitChanges.Changed -= OnGitChanges;
        pause.Changed -= OnPauseChanged;
        workerConnection.RemoveStateChanged(OnWorkerStateChanged);
        workerConnection.ConnectionReplaced -= OnWorkerReplaced;
    }

    private void OnHistoryChanged(BranchHistoryChange change) => SignalWhen(s => s.WorkspaceId == change.WorkspaceId && s.ContextId.Value == change.ContextId);

    private void OnGitChanges(int workspaceId, int contextId) =>
        SignalWhen(s => s.WorkspaceId == workspaceId && (contextId == IWorkspaceGitChangesNotifier.AllContexts || s.ContextId.Value == contextId));

    private void OnPauseChanged(int contextId) => SignalWhen(s => s.ContextId.Value == contextId);

    private void OnUnstoredReadsChanged(int contextId) => SignalWhen(s => s.ContextId.Value == contextId);

    private void OnWorkerStateChanged(WorkerConnectionState state) => SignalWhen(_ => true);

    private void OnWorkerReplaced() => SignalWhen(_ => true);

    private void SignalWhen(Predicate<Session> isAffected)
    {
        Session? session;
        lock (_gate)
            session = _session;
        if (session is not null && isAffected(session))
            Signal(session);
    }

    private void Signal(Session session)
    {
        lock (_gate)
        {
            if (session != _session)
                return;
            session.HasNews = true;
            StartReading(session);
        }
    }

    /// <summary>Must run while holding the lock. Without subscribers the news waits for the first one.</summary>
    private void StartReading(Session session)
    {
        if (session.IsReading || _subscribers.Count == 0)
            return;
        session.IsReading = true;
        _ = Task.Run(() => ReadWhileNewsAsync(session));
    }

    private async Task ReadWhileNewsAsync(Session session)
    {
        while (true)
        {
            BranchActivityStatus? status = null;
            try
            {
                if (session.Status is not null)
                    await Task.Delay(CollectTime, timeProvider, session.Ended);
                IReadOnlyDictionary<int, BranchActivityLastSeen> lastSeen;
                bool hasCheckFailed;
                lock (_gate)
                {
                    session.HasNews = false;
                    (lastSeen, hasCheckFailed) = (session.LastSeen, session.HasCheckFailed);
                }

                status = await LoadAsync(session, lastSeen, session.Ended) with { HasCheckFailed = hasCheckFailed };
            }
            catch (OperationCanceledException) when (session.Ended.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The page is told. The next event reads again; a failure is not a reason to ask by itself.
                logger.LogWarning(ex, "The state of Branch Activity could not be read. ContextId={ContextId}", session.ContextId);
            }

            lock (_gate)
            {
                if (session != _session)
                    return;
                if (_isActivityShown && status is not null && session.Status is { WasRead: true } before
                    && status.Repositories.Where(r => r.Source == default && !before.Repositories.Any(b => b.Id == r.Id)).Select(r => r.Id).ToList() is { Count: > 0 } joined)
                    _ = Task.Run(() => ReadFirstAsync(session, joined));
                session.Status = status ?? (session.Status ?? Empty(session, BranchActivityMonitoring.Active) with { WasRead = false }) with { IsReadFailed = true };
                foreach (var subscriber in _subscribers)
                    StartDelivery(subscriber);
                if (session.HasNews && _subscribers.Count > 0)
                    continue;
                session.IsReading = false;
                return;
            }
        }
    }

    /// <summary>Must run while holding the lock. A subscriber that is busy looks again when it is done.</summary>
    private void StartDelivery(Subscriber subscriber)
    {
        subscriber.HasNews = true;
        if (subscriber.IsDelivering)
            return;
        subscriber.IsDelivering = true;
        _ = Task.Run(() => DeliverWhileNewsAsync(subscriber));
    }

    private async Task DeliverWhileNewsAsync(Subscriber subscriber)
    {
        while (true)
        {
            lock (_gate)
            {
                if (!subscriber.HasNews || !_subscribers.Contains(subscriber))
                {
                    subscriber.IsDelivering = false;
                    return;
                }

                subscriber.HasNews = false;
            }

            try
            {
                await subscriber.InvokeAsync(() => DeliverAsync(subscriber));
            }
            catch (Exception ex)
            {
                // It counts as not delivered: the next update has the same news again.
                logger.LogWarning(ex, "A subscriber to Branch Activity failed.");
            }
        }
    }

    /// <summary>Runs on the dispatcher of the subscriber.</summary>
    private async Task DeliverAsync(Subscriber subscriber)
    {
        BranchActivityStatus status;
        BranchActivityUpdate? update;
        lock (_gate)
        {
            // Asked here and not before: the page can have switched while this waited for its turn.
            if (_session?.Status is not { } latest || !_subscribers.Contains(subscriber))
                return;
            status = latest;
            update = subscriber.Compare(status);
            subscriber.IsUnsure = true;
        }

        if (update is not null)
            await subscriber.OnUpdate(update);
        lock (_gate)
        {
            subscriber.Seen = status;
            subscriber.IsUnsure = false;
        }
    }

    private async Task RenewAsync(Session session)
    {
        var check = BeginCheck(session);
        try
        {
            await cache.EnsureWatchedAsync(session.ContextId, null, session.Ended);
            EndCheck(session, check, hasFailed: false);
        }
        catch (OperationCanceledException) when (session.Ended.IsCancellationRequested)
        {
            // The page left the context.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The branch histories of an open page could not be kept watched. ContextId={ContextId}", session.ContextId);
            EndCheck(session, check, hasFailed: true);
        }
    }

    // ---------------------------------------------------------------- read

    private async Task<BranchActivityStatus> LoadAsync(
        Session session, IReadOnlyDictionary<int, BranchActivityLastSeen> lastSeen, CancellationToken cancellationToken)
    {
        var contextId = session.ContextId.Value;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == contextId && c.WorkspaceId == session.WorkspaceId, cancellationToken))
            return Empty(session, BranchActivityMonitoring.ContextRemoved);

        // The repositories of the manifest.
        var rows = await (
            from link in FeatureMembership.WithHistory(db, new WorkspaceFeatureContextId(contextId))
            join status in db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == contextId)
                on link.WorkspaceRepositoryId equals status.WorkspaceRepositoryId into statuses
            from scan in statuses.DefaultIfEmpty()
            join stored in db.WorkspaceGitContextBranchHistories.AsNoTracking().Where(h => h.WorkspaceFeatureContextId == contextId)
                on link.WorkspaceRepositoryId equals stored.WorkspaceRepositoryId into histories
            from history in histories.DefaultIfEmpty()
            orderby link.RepositoryId
            select new
            {
                link.RepositoryId,
                link.WorkspaceRepositoryId,
                link.Repository!.RepositoryName,
                IsListed = FeatureMembership.Members(db, new WorkspaceFeatureContextId(contextId)).Any(m => m.WorkspaceRepositoryId == link.WorkspaceRepositoryId),
                // Written from the answer of the Worker to a sync, for each context on its own.
                IsNotCloned = db.WorkspaceRepositoryContextStates.Any(s => s.WorkspaceFeatureContextId == contextId
                    && s.WorkspaceRepositoryId == link.WorkspaceRepositoryId
                    && s.SyncStatus == RepoSyncStatus.NotCloned),
                Scan = scan == null ? null : new { scan.ContentVersion, scan.LastErrorCode, scan.LastErrorMessage, scan.PathCount, scan.SnapshotVersion },
                History = history == null ? null : new { history.Id, history.Generation, history.State, history.Coverage, history.Reason, history.LastError, history.TipSha, history.SpineCount },
            })
            .ToListAsync(cancellationToken);

        var monitoring = PendingFiles.MonitoringOf(contextId, pause, worker);
        var pendingCounts = rows.ToDictionary(
            r => r.RepositoryId, r => monitoring == BranchActivityMonitoring.Active && r.Scan is { LastErrorCode: null } ? r.Scan.PathCount : null);
        var pendingStates = PendingFiles.StatesOf(pendingCounts.Select(c => (c.Key, c.Value)));
        var withCheckout = rows.Where(r => !RepositoryCheckout.IsMissing(r.IsNotCloned, r.Scan is not null, r.Scan?.LastErrorCode)).ToList();
        return new BranchActivityStatus
        {
            WorkspaceId = session.WorkspaceId,
            ContextId = contextId,
            Opening = session.Opening,
            Monitoring = monitoring,
            UncommittedFiles = withCheckout.Count == 0 || withCheckout.Exists(r => pendingCounts[r.RepositoryId] is null)
                ? null
                : withCheckout.Sum(r => pendingCounts[r.RepositoryId]),
            UnseenCommits = await CountUnseenAsync(
                db, rows.Where(r => r.History is { SpineCount: > 0 }).Select(r => new StoredTip(r.RepositoryId, r.History!.Id, r.History.TipSha, r.History.SpineCount)),
                lastSeen, cancellationToken),
            HasCommits = rows.Exists(r => r.History is { SpineCount: > 0 }),
            Repositories = rows.ConvertAll(r =>
            {
                var hasCheckout = withCheckout.Contains(r);
                var history = r.History;
                // As in the manifest: before the first answer the default of the coverage would say "complete".
                var isAnswered = history is not null && (history.Generation > 0 || history.Coverage != GitHistoryCoverage.Complete);
                var condition = BranchHistoryCondition.Of(
                    history?.State, history?.LastError, history is not null && cache.HasUnstoredRead(new BranchHistoryKey(contextId, r.WorkspaceRepositoryId)));
                return new BranchActivityRepositoryStatus(
                    r.RepositoryId,
                    condition.State.ToString(),
                    isAnswered ? history!.Coverage.ToString() : null,
                    history?.Reason,
                    condition.State == BranchHistoryState.Failed ? condition.Error : null,
                    pendingCounts[r.RepositoryId])
                {
                    Name = r.RepositoryName,
                    ReadError = hasCheckout && r.Scan is { LastErrorCode: { } code } ? r.Scan.LastErrorMessage ?? code : null,
                    PendingState = hasCheckout ? pendingStates[r.RepositoryId] : BranchActivityPendingState.NoCheckout,
                    IsNotListed = !r.IsListed,
                    HasOldFiles = !hasCheckout && r.Scan is { PathCount: > 0 },
                    PendingVersion = hasCheckout ? PendingFiles.ToBrowserVersion(r.Scan?.ContentVersion) : null,
                    Gap = hasCheckout ? listening.GapOf(contextId, r.RepositoryId, r.Scan?.SnapshotVersion) : null,
                    TipSha = history?.TipSha,
                    Source = history is null ? default : (history.Id, history.Generation),
                };
            }),
        };
    }

    private static BranchActivityStatus Empty(Session session, BranchActivityMonitoring monitoring) => new()
    {
        WorkspaceId = session.WorkspaceId,
        ContextId = session.ContextId.Value,
        Opening = session.Opening,
        Monitoring = monitoring,
        UnseenCommits = 0,
        Repositories = [],
    };

    private sealed record StoredTip(int RepositoryId, int HistoryId, string? TipSha, int SpineCount);

    /// <summary>
    /// The rules of <c>unseenSteps</c> in <c>activity-state.js</c>, answered by the database: the commits after the last seen
    /// one, or, when that one is gone, those from the first later commit time on. A repository that was never seen counts
    /// nothing. The tips alone cannot tell this: after a reset the tip is another one and nothing is new.
    /// </summary>
    private static async Task<int> CountUnseenAsync(
        AppDbContext db, IEnumerable<StoredTip> tips, IReadOnlyDictionary<int, BranchActivityLastSeen> lastSeen, CancellationToken cancellationToken)
    {
        var count = 0;
        var moved = new List<(StoredTip Tip, string Sha, long? Time)>();
        foreach (var tip in tips)
        {
            // Usually every tip is the one that was seen, and nothing is asked.
            if (!lastSeen.TryGetValue(tip.RepositoryId, out var seen) || seen.Sha is null || seen.Sha == tip.TipSha)
                continue;
            if (seen.Sha.Length == 0)
                count += tip.SpineCount;
            else
                moved.Add((tip, seen.Sha, seen.Time));
        }

        if (moved.Count == 0)
            return count;

        var historyIds = moved.ConvertAll(m => m.Tip.HistoryId);
        var shas = moved.Select(m => m.Sha).Distinct().ToList();
        var found = (await db.WorkspaceGitContextCommits
                .Where(c => historyIds.Contains(c.HistoryId) && shas.Contains(c.Sha) && c.SpineIndex > 0)
                .Select(c => new { c.HistoryId, c.Sha, SpineIndex = c.SpineIndex!.Value })
                .ToListAsync(cancellationToken))
            .ToDictionary(c => (c.HistoryId, c.Sha), c => c.SpineIndex);
        foreach (var (tip, sha, time) in moved)
        {
            if (found.TryGetValue((tip.HistoryId, sha), out var last))
            {
                count += tip.SpineCount - last;
            }
            else if (time is >= 0 and < 253_402_300_799)
            {
                // Rewritten. Each repository has its own time to compare with, so it gets its own query.
                var later = DateTimeOffset.FromUnixTimeSeconds(time.Value + 1).UtcDateTime;
                var first = await db.WorkspaceGitContextCommits
                    .Where(c => c.HistoryId == tip.HistoryId && c.SpineIndex > 0 && c.CommittedAtUtc >= later)
                    .MinAsync(c => c.SpineIndex, cancellationToken);
                count += tip.SpineCount - (first - 1 ?? tip.SpineCount);
            }
        }

        return count;
    }

    /// <summary>One context that is or was open. The fields are used under the lock.</summary>
    private sealed class Session(int workspaceId, WorkspaceFeatureContextId contextId) : IDisposable
    {
        private readonly CancellationTokenSource _end = new();

        public int WorkspaceId => workspaceId;
        public WorkspaceFeatureContextId ContextId => contextId;
        public CancellationToken Ended => _end.Token;

        /// <summary>Stands for this session in its states, which a handler can keep for as long as it likes.</summary>
        public object Opening { get; } = new();
        public BranchActivityStatus? Status { get; set; }
        public IReadOnlyDictionary<int, BranchActivityLastSeen> LastSeen { get; set; } = new Dictionary<int, BranchActivityLastSeen>();
        public ITimer? Renewal { get; set; }

        /// <summary>The repositories that <see cref="ReadMissingHistories"/> had read.</summary>
        public HashSet<int> AskedFor { get; } = [];

        public bool HasCheckFailed { get; set; }

        /// <summary>The number of the check that <see cref="HasCheckFailed"/> is from.</summary>
        public int LastEndedCheck { get; set; }
        private int _checks;

        /// <summary>The number of a check that begins now. Must run while holding the lock.</summary>
        public int BeginCheck() => ++_checks;

        /// <summary>Something happened since the last read began, or since there was a subscriber to read for.</summary>
        public bool HasNews { get; set; }
        public bool IsReading { get; set; }

        public void StopRenewal()
        {
            Renewal?.Dispose();
            Renewal = null;
        }

        public void Dispose()
        {
            StopRenewal();
            // Not disposed: a read can still register with it, and without a timer it holds nothing.
            _end.Cancel();
        }
    }

    private sealed class Subscriber(BranchActivityBridge owner, Func<Func<Task>, Task> invokeAsync, Func<BranchActivityUpdate, Task> onUpdate) : IDisposable
    {
        public Func<Func<Task>, Task> InvokeAsync => invokeAsync;
        public Func<BranchActivityUpdate, Task> OnUpdate => onUpdate;

        /// <summary>Something was read since its last update was made.</summary>
        public bool HasNews { get; set; }
        public bool IsDelivering { get; set; }

        /// <summary>What its handler finished with last.</summary>
        public BranchActivityStatus? Seen { get; set; }

        /// <summary>Its handler failed on the last update, and can have shown a part of it: every repository is news again.</summary>
        public bool IsUnsure { get; set; }

        /// <summary>What is new for this subscriber, or null.</summary>
        public BranchActivityUpdate? Compare(BranchActivityStatus status)
        {
            var before = Seen is { } seen && seen.Opening == status.Opening ? seen : null;
            if (before is null || (!before.WasRead && status.WasRead))
                return new BranchActivityUpdate(status, HistoryChanged: status.WasRead, status.Repositories, IsFirst: true);

            var known = before.Repositories.ToDictionary(r => r.Id);
            var changed = status.Repositories.Where(r => IsUnsure || !known.TryGetValue(r.Id, out var old) || old != r).ToList();
            var isSameSet = before.Repositories.Select(r => r.Id).SequenceEqual(status.Repositories.Select(r => r.Id));
            if (!IsUnsure && changed.Count == 0 && isSameSet && before with { Repositories = status.Repositories } == status)
                return null;
            return new BranchActivityUpdate(
                status, !isSameSet || changed.Any(r => InManifest(known[r.Id]) != InManifest(r)), changed, IsFirst: false);
        }

        /// <summary>What the manifest says of a repository. The first read can end without commits (it failed, or the Worker went away): then only this changes.</summary>
        private static ((int, long) Source, string State, string? Coverage, string? Reason, string? Error) InManifest(BranchActivityRepositoryStatus r) => (r.Source, r.State, r.Coverage, r.Reason, r.Error);

        public void Dispose()
        {
            lock (owner._gate)
                owner._subscribers.Remove(this);
        }
    }
}
