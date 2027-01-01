using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Services;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Security;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.SignalR;

namespace GrayMoon.App.Hubs;

public sealed class WorkerHub(
    WorkerConnectionTracker connectionTracker,
    WorkerQueueStateService workerQueueStateService,
    WorkerSyncNotificationQueue syncNotificationQueue,
    WorkspaceGitChangesWriteQueue gitChangesWriteQueue,
    WorkspaceGitChangesListening gitChangesListening,
    WorkerSecretService workerSecret,
    IServiceScopeFactory scopeFactory,
    LateMergeFailures lateMergeFailures,
    ILogger<WorkerHub> logger) : Hub
{
    /// <summary>
    /// Why a request in flight failed when its Worker connection dropped. The Worker may have finished the work
    /// (a commit, a push) and only the answer was lost, so the text does not say the command failed.
    /// </summary>
    internal const string DisconnectedReason = "Worker disconnected before responding; the command may have completed.";

    public override async Task OnConnectedAsync()
    {
        connectionTracker.OnWorkerConnected(Context.ConnectionId);
        // Refresh workspace root from settings when worker connects.
        // Use a new scope so the DbContext isn't disposed before the delay completes.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None);
                await using var scope = scopeFactory.CreateAsyncScope();
                var workspaceService = scope.ServiceProvider.GetRequiredService<WorkspaceService>();
                await workspaceService.RefreshRootPathAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Nothing waits for this refresh; the next read of the root path asks the Worker again.
                logger.LogWarning(ex, "Could not refresh the workspace root path after the Worker connected.");
            }
        });
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connectionTracker.OnWorkerDisconnected(Context.ConnectionId);
        workerSecret.NoteWorkerDisconnected();
        workerQueueStateService.Clear();
        // Fail the requests still in flight on this connection immediately rather than letting them wait
        // out their full WorkerBridge command timeout. A restarted Worker can connect before its old
        // connection closes; requests already sent to the new connection must keep waiting. Only when no
        // connection is left is everything failed.
        const string disconnectedReason = DisconnectedReason;
        if (connectionTracker.HasWorkerConnection)
            WorkerResponseDelivery.FailForConnection(Context.ConnectionId, disconnectedReason);
        else
            WorkerResponseDelivery.FailAll(disconnectedReason);
        // Clear cached workspace root when worker disconnects.
        // WorkspaceService is scoped, so resolve it from a fresh scope.
        await using var scope = scopeFactory.CreateAsyncScope();
        var workspaceService = scope.ServiceProvider.GetRequiredService<WorkspaceService>();
        workspaceService.ClearCachedRootPath();
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>Invoked by the worker for streaming command / stdout / stderr while a request is pending.</summary>
    public Task CommandOutput(string requestId, string? streamLabel, int kind, string text)
    {
        if (!Enum.IsDefined(typeof(WorkerCommandStreamKind), kind))
            return Task.CompletedTask;

        try
        {
            WorkerResponseDelivery.ReportStreamLine(
                requestId,
                new WorkerCommandStreamLine(streamLabel, (WorkerCommandStreamKind)kind, text));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "CommandOutput failed for request {RequestId}", requestId);
            throw;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Invoked by the worker when it completes a command. Delivers the response to the waiting caller. A caller that
    /// cancelled or timed out waits no more; a merge its command left open is still shown.
    /// </summary>
    public Task ResponseCommand(string requestId, WorkerCommandResponse response)
    {
        try
        {
            if (!WorkerResponseDelivery.Complete(requestId, response))
                lateMergeFailures.Look(requestId, response);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ResponseCommand failed while completing request {RequestId}", requestId);
            throw;
        }

        return Task.CompletedTask;
    }

    /// <summary>Invoked by the worker when a hook fires: worker ran GitVersion (and fetch/commit counts) and pushes result for app to persist.</summary>
    public Task SyncCommand(RepositorySyncNotification notification)
    {
        syncNotificationQueue.Enqueue(notification);
        return Task.CompletedTask;
    }

    /// <summary>Invoked by the worker when it connects to report its SemVer version.</summary>
    public Task ReportSemVer(string semVer)
    {
        connectionTracker.ReportWorkerSemVer(Context.ConnectionId, semVer);
        return Task.CompletedTask;
    }

    /// <summary>Invoked by the worker when its install is damaged (a native library failed to load). The App then refuses normal commands.</summary>
    public Task ReportInstallDamage(string reason)
    {
        connectionTracker.ReportInstallDamage(Context.ConnectionId, reason);
        return Task.CompletedTask;
    }

    /// <summary>Invoked by the worker with an unsolicited Git Changes status snapshot for one repository
    /// (watcher-driven or post-mutation refresh). Enqueues immediately; persistence and broadcast happen
    /// on <see cref="WorkspaceGitChangesWriteQueue"/>'s background worker.</summary>
    public Task GitChangesSnapshotUpdated(GitChangesSnapshotNotification notification)
    {
        gitChangesWriteQueue.Enqueue(notification, gitChangesListening.Over(Context.ConnectionId));
        return Task.CompletedTask;
    }

    /// <summary>Invoked by the worker when it could not read the Git status of one repository and no retry is left. Enqueues as
    /// <see cref="GitChangesSnapshotUpdated"/> does.</summary>
    public Task GitChangesScanFailed(GitChangesScanFailedNotification notification)
    {
        gitChangesWriteQueue.Enqueue(notification);
        return Task.CompletedTask;
    }

    /// <summary>Invoked by the worker when its job queue status changes (total pending, per-workspace counts). JSON keys are strings.</summary>
    public Task ReportQueueStatus(int total, IReadOnlyDictionary<string, int>? byWorkspace)
    {
        IReadOnlyDictionary<int, int>? byWorkspaceInt = null;
        if (byWorkspace != null && byWorkspace.Count > 0)
        {
            var dict = new Dictionary<int, int>();
            foreach (var kv in byWorkspace)
                if (int.TryParse(kv.Key, out var wid) && kv.Value > 0)
                    dict[wid] = kv.Value;
            byWorkspaceInt = dict;
        }
        workerQueueStateService.ReportQueueStatus(total, byWorkspaceInt);
        return Task.CompletedTask;
    }
}
