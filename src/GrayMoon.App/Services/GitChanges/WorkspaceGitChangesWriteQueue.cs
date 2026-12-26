using System.Diagnostics;
using System.Threading.Channels;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Decouples incoming Worker Git Changes snapshot pushes from the SignalR hub invocation slot and stores them one
/// after the other through one background worker. Of the snapshots waiting for one checkout only the newest is stored:
/// it takes the place in the line of the one it replaces, and the callers waiting for a replaced one are answered
/// when it is stored.
/// </summary>
public class WorkspaceGitChangesWriteQueue(
    IServiceScopeFactory scopeFactory,
    ILogger<WorkspaceGitChangesWriteQueue> logger) : BackgroundService
{
    private static readonly TimeSpan SlowQueueLag = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly Dictionary<CheckoutKey, WaitingSnapshot> _waiting = [];
    private bool _stopped;

    /// <summary>The order of the checkouts that have a waiting snapshot; each is in it once.</summary>
    private readonly Channel<CheckoutKey> _line =
        Channel.CreateUnbounded<CheckoutKey>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

    /// <summary>Enqueues a notification for background processing. Always returns before any DB work begins.</summary>
    /// <param name="heardAt">From <see cref="WorkspaceGitChangesListening"/>; nothing is known without it.</param>
    public virtual bool Enqueue(GitChangesSnapshotNotification notification, ListeningPoint heardAt = default) =>
        TryAdd(notification, heardAt, completed: null);

    /// <summary>
    /// Enqueues a notification and waits until it, or a newer one of the same checkout that replaced it, is stored.
    /// Callers that must reload from SQLite afterwards await this instead of calling the handler themselves.
    /// </summary>
    public virtual async Task EnqueueAndWaitAsync(
        GitChangesSnapshotNotification notification,
        CancellationToken cancellationToken = default,
        ListeningPoint heardAt = default)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryAdd(notification, heardAt, completed))
            throw new InvalidOperationException("Git Changes write queue is stopped.");

        await using var registration = cancellationToken.Register(() => completed.TrySetCanceled(cancellationToken));
        await completed.Task;
    }

    private bool TryAdd(GitChangesSnapshotNotification notification, ListeningPoint heardAt, TaskCompletionSource? completed)
    {
        var key = new CheckoutKey(notification.WorkspaceId, notification.RepositoryId, notification.RepositoryPath);
        lock (_gate)
        {
            if (_stopped)
                return false;

            if (!_waiting.TryGetValue(key, out var waiting))
            {
                waiting = new WaitingSnapshot(notification);
                _waiting[key] = waiting;
                _line.Writer.TryWrite(key);
            }
            else if (notification.Snapshot.Version > waiting.Notification.Snapshot.Version)
            {
                waiting.Notification = notification;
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
            WaitingSnapshot? item;
            lock (_gate)
            {
                // Taken by the stop, which answered its callers.
                if (!_waiting.Remove(key, out item))
                    continue;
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
                await handler.HandleAsync(item.Notification, stoppingToken, item.HeardAt);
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
                    "Git Changes snapshot processing was cancelled for workspace {WorkspaceId} repository {RepositoryId}; the queue continues",
                    key.WorkspaceId,
                    key.RepositoryId);
            }
            catch (Exception ex)
            {
                item.Callers.ForEach(caller => caller.TrySetException(ex));
                logger.LogError(
                    ex,
                    "Git Changes snapshot processing failed for workspace {WorkspaceId} repository {RepositoryId}",
                    key.WorkspaceId,
                    key.RepositoryId);
            }
        }

        logger.LogInformation("WorkspaceGitChangesWriteQueue stopped");
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        List<WaitingSnapshot> unanswered;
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

    /// <summary>One checkout: a repository has one in the Workspace and one in each Feature.</summary>
    private readonly record struct CheckoutKey(int WorkspaceId, int RepositoryId, string? RepositoryPath);

    /// <summary>Changed only under <see cref="_gate"/>, until the reader takes it out of <see cref="_waiting"/>.</summary>
    private sealed class WaitingSnapshot(GitChangesSnapshotNotification notification)
    {
        public GitChangesSnapshotNotification Notification { get; set; } = notification;
        public ListeningPoint HeardAt { get; set; }
        public List<TaskCompletionSource> Callers { get; } = [];
        public long EnqueuedAt { get; } = Stopwatch.GetTimestamp();
    }
}
