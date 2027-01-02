using System.Diagnostics;
using System.Threading.Channels;
using GrayMoon.App.Services.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Decouples incoming Worker Git Changes snapshot pushes from the SignalR hub invocation slot and stores them one
/// after the other through one background worker. Of the snapshots waiting for one checkout only the newest is stored:
/// it takes the place in the line of the one it replaces, and the callers waiting for a replaced one are answered
/// when it is stored. The failed reads of a checkout wait in the same way, but apart from its snapshots: neither replaces
/// the other. The handler goes by their versions, so the stored row is the same in whichever order they come.
/// </summary>
public class WorkspaceGitChangesWriteQueue(
    IServiceScopeFactory scopeFactory,
    ILogger<WorkspaceGitChangesWriteQueue> logger) : BackgroundService
{
    private static readonly TimeSpan SlowQueueLag = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly Dictionary<WriteKey, WaitingWrite> _waiting = [];
    private (WriteKey Key, PendingWrite Write)? _storing;
    private bool _stopped;

    /// <summary>The order of what waits; each key is in it once.</summary>
    private readonly Channel<WriteKey> _line =
        Channel.CreateUnbounded<WriteKey>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

    /// <summary>Enqueues a notification for background processing. Always returns before any DB work begins.</summary>
    /// <param name="heardAt">From <see cref="WorkspaceGitChangesListening"/>; nothing is known without it.</param>
    public virtual bool Enqueue(GitChangesSnapshotNotification notification, ListeningPoint heardAt = default) =>
        TryAdd(KeyOf(notification), WriteOf(notification), heardAt, completed: null);

    /// <summary>Enqueues a failed read. Always returns before any DB work begins.</summary>
    public virtual bool Enqueue(GitChangesScanFailedNotification failure) =>
        TryAdd(KeyOf(failure), WriteOf(failure), heardAt: default, completed: null);

    /// <summary>
    /// Enqueues a notification and waits until it, or a newer one of the same checkout that replaced it, is stored.
    /// Callers that must reload from SQLite afterwards await this instead of calling the handler themselves.
    /// </summary>
    public virtual Task EnqueueAndWaitAsync(
        GitChangesSnapshotNotification notification,
        CancellationToken cancellationToken = default,
        ListeningPoint heardAt = default) =>
        AddAndWaitAsync(KeyOf(notification), WriteOf(notification), heardAt, cancellationToken);

    /// <summary>Enqueues a failed read and waits until it, or a newer one of the same checkout, is handled.</summary>
    public virtual Task EnqueueAndWaitAsync(GitChangesScanFailedNotification failure, CancellationToken cancellationToken = default) =>
        AddAndWaitAsync(KeyOf(failure), WriteOf(failure), heardAt: default, cancellationToken);

    /// <summary>
    /// The version of the snapshot of a checkout that is here but not stored yet; 0 when there is none. Ask for it before the stored version:
    /// a snapshot that is stored between the two is then in the second one.
    /// </summary>
    public long UnstoredSnapshotVersion(int workspaceId, int repositoryId, string? repositoryPath)
    {
        var key = KeyOf(WriteKind.Snapshot, workspaceId, repositoryId, repositoryPath);
        lock (_gate)
        {
            var waiting = _waiting.TryGetValue(key, out var item) ? item.Write.Version() : 0;
            return _storing is { } storing && storing.Key == key ? Math.Max(waiting, storing.Write.Version()) : waiting;
        }
    }

    private async Task AddAndWaitAsync(WriteKey key, PendingWrite write, ListeningPoint heardAt, CancellationToken cancellationToken)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryAdd(key, write, heardAt, completed))
            throw new InvalidOperationException("Git Changes write queue is stopped.");

        await using var registration = cancellationToken.Register(() => completed.TrySetCanceled(cancellationToken));
        await completed.Task;
    }

    private bool TryAdd(WriteKey key, PendingWrite write, ListeningPoint heardAt, TaskCompletionSource? completed)
    {
        lock (_gate)
        {
            if (_stopped)
                return false;

            if (!_waiting.TryGetValue(key, out var waiting))
            {
                waiting = new WaitingWrite(write);
                _waiting[key] = waiting;
                _line.Writer.TryWrite(key);
            }
            else if (write.Version() > waiting.Write.Version())
            {
                waiting.Write = write;
            }

            // The newest one is stored, and it has what the others prove too.
            waiting.HeardAt = waiting.HeardAt.And(heardAt);
            if (completed is not null)
                waiting.Callers.Add(completed);
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("WorkspaceGitChangesWriteQueue starting");

        await foreach (var key in _line.Reader.ReadAllAsync(stoppingToken))
        {
            WaitingWrite? item;
            lock (_gate)
            {
                // Taken by the stop, which answered its callers.
                if (!_waiting.Remove(key, out item))
                    continue;
                _storing = (key, item.Write);
            }

            var queueLag = Stopwatch.GetElapsedTime(item.EnqueuedAt);
            if (queueLag > SlowQueueLag)
            {
                logger.LogWarning(
                    "[GCDiag] Git Changes write queue lag {LagMs} ms before persisting workspace={WorkspaceId} repo={RepositoryId}",
                    (long)queueLag.TotalMilliseconds, key.WorkspaceId, key.RepositoryId);
            }

            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var handler = scope.ServiceProvider.GetRequiredService<GitChangesSnapshotPushHandler>();
                await item.Write.StoreAsync(handler, item.HeardAt, stoppingToken);
                item.Callers.ForEach(caller => caller.TrySetResult());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                item.Callers.ForEach(caller => caller.TrySetCanceled(stoppingToken));
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // Not shutdown: a timeout or cancellation inside this one snapshot. Ending the single reader
                // here would silently drop every later snapshot and hang its waiters, so only this item is
                // cancelled and the reader goes on.
                item.Callers.ForEach(caller => caller.TrySetCanceled(ex.CancellationToken));
                logger.LogWarning(
                    ex,
                    "Git Changes {Kind} processing was cancelled for workspace {WorkspaceId} repository {RepositoryId}; the queue continues",
                    key.Kind,
                    key.WorkspaceId,
                    key.RepositoryId);
            }
            catch (Exception ex)
            {
                item.Callers.ForEach(caller => caller.TrySetException(ex));
                logger.LogError(
                    ex,
                    "Git Changes {Kind} processing failed for workspace {WorkspaceId} repository {RepositoryId}",
                    key.Kind,
                    key.WorkspaceId,
                    key.RepositoryId);
            }
            finally
            {
                lock (_gate)
                    _storing = null;
            }
        }

        logger.LogInformation("WorkspaceGitChangesWriteQueue stopped");
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        List<WaitingWrite> unanswered;
        lock (_gate)
        {
            _stopped = true;
            unanswered = [.. _waiting.Values];
            _waiting.Clear();
        }

        _line.Writer.TryComplete();
        // These are not stored any more; the scan after the next start brings the current state.
        foreach (var caller in unanswered.SelectMany(item => item.Callers))
            caller.TrySetCanceled(CancellationToken.None);
        await base.StopAsync(cancellationToken);
    }

    /// <summary>
    /// The Worker and the App each build the path of a checkout, so it is compared as in <see cref="WorkspaceHookContextAttributor"/>, which finds the
    /// context of what is stored: without the case, and with either separator.
    /// </summary>
    private static WriteKey KeyOf(WriteKind kind, int workspaceId, int repositoryId, string? repositoryPath) =>
        new(kind, workspaceId, repositoryId, WorkerPath.Normalize(repositoryPath).ToUpperInvariant());

    private static WriteKey KeyOf(GitChangesSnapshotNotification n) => KeyOf(WriteKind.Snapshot, n.WorkspaceId, n.RepositoryId, n.RepositoryPath);

    private static WriteKey KeyOf(GitChangesScanFailedNotification f) => KeyOf(WriteKind.Failure, f.WorkspaceId, f.RepositoryId, f.RepositoryPath);

    private static PendingWrite WriteOf(GitChangesSnapshotNotification n) =>
        new(() => n.Snapshot.Version, (handler, heardAt, cancellationToken) => handler.HandleAsync(n, cancellationToken, heardAt));

    private static PendingWrite WriteOf(GitChangesScanFailedNotification f) =>
        new(() => f.Version, (handler, _, cancellationToken) => handler.HandleFailureAsync(f, cancellationToken));

    private enum WriteKind
    {
        Snapshot,
        Failure,
    }

    /// <summary>One checkout (a repository has one in the Workspace and one in each Feature), and what is to be stored of it.</summary>
    private readonly record struct WriteKey(WriteKind Kind, int WorkspaceId, int RepositoryId, string PathKey);

    private sealed record PendingWrite(Func<long> Version, Func<GitChangesSnapshotPushHandler, ListeningPoint, CancellationToken, Task> StoreAsync);

    /// <summary>Changed only under <see cref="_gate"/>, until the reader takes it out of <see cref="_waiting"/>.</summary>
    private sealed class WaitingWrite(PendingWrite write)
    {
        public PendingWrite Write { get; set; } = write;
        public ListeningPoint HeardAt { get; set; }
        public List<TaskCompletionSource> Callers { get; } = [];
        public long EnqueuedAt { get; } = Stopwatch.GetTimestamp();
    }
}
