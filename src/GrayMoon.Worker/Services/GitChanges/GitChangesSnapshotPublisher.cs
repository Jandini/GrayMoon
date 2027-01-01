using GrayMoon.Abstractions.Worker;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Pushes an unsolicited <see cref="WorkerHubMethods.GitChangesSnapshotUpdated"/> event to the App whenever
/// the refresh coordinator produces a new snapshot for a repository the App has previously asked about
/// (i.e. one with a <see cref="GitChangesRepositoryRegistry"/> entry). Mirrors the existing hook-driven
/// <c>SyncCommand</c> push pattern used elsewhere in the Worker. A scan that failed for good is pushed in the same way, as
/// <see cref="WorkerHubMethods.GitChangesScanFailed"/>. Registered as an <see cref="IHostedService"/>
/// purely so the host constructs it eagerly at startup - all the actual work happens via the constructor's
/// event subscription, there is no async start/stop behavior.
/// </summary>
public sealed class GitChangesSnapshotPublisher : IHostedService, IDisposable
{
    private readonly GitStatusRefreshCoordinator _coordinator;
    private readonly GitChangesRepositoryRegistry _registry;
    private readonly IHubConnectionProvider _hubProvider;
    private readonly ILogger<GitChangesSnapshotPublisher> _logger;
    private long _droppedWhileOffline;

    public GitChangesSnapshotPublisher(
        GitStatusRefreshCoordinator coordinator,
        GitChangesRepositoryRegistry registry,
        IHubConnectionProvider hubProvider,
        ILogger<GitChangesSnapshotPublisher> logger)
    {
        _coordinator = coordinator;
        _registry = registry;
        _hubProvider = hubProvider;
        _logger = logger;
        _coordinator.SnapshotReady += OnSnapshotReady;
        _coordinator.ScanFailed += OnScanFailed;
    }

    private void OnSnapshotReady(string repoPath, GitChangeSnapshot snapshot)
    {
        if (!_registry.TryGet(repoPath, out var workspaceId, out var repositoryId))
        {
            _logger.LogDebug("[GCDiag] snapshot not published (path not registered with the App): {RepoPath} version={Version}", repoPath, snapshot.Version);
            return;
        }

        _ = PublishAsync(WorkerHubMethods.GitChangesSnapshotUpdated, workspaceId, repositoryId, snapshot.Version, new GitChangesSnapshotNotification
        {
            WorkspaceId = workspaceId,
            RepositoryId = repositoryId,
            RepositoryPath = repoPath,
            Snapshot = snapshot,
        });
    }

    private void OnScanFailed(GitChangesScanFailure failure)
    {
        if (!_registry.TryGet(failure.RepositoryPath, out var workspaceId, out var repositoryId))
        {
            _logger.LogDebug("[GCDiag] failed scan not published (path not registered with the App): {RepoPath} version={Version}", failure.RepositoryPath, failure.Version);
            return;
        }

        _ = PublishAsync(WorkerHubMethods.GitChangesScanFailed, workspaceId, repositoryId, failure.Version, new GitChangesScanFailedNotification
        {
            WorkspaceId = workspaceId,
            RepositoryId = repositoryId,
            RepositoryPath = failure.RepositoryPath,
            Version = failure.Version,
            ErrorCode = failure.ErrorCode,
            ErrorMessage = failure.ErrorMessage,
        });
    }

    private async Task PublishAsync(string method, int workspaceId, int repositoryId, long version, object notification)
    {
        var connection = _hubProvider.Connection;
        if (connection?.State != HubConnectionState.Connected)
        {
            var dropped = Interlocked.Increment(ref _droppedWhileOffline);
            if (dropped == 1 || dropped % 25 == 0)
            {
                _logger.LogWarning(
                    "[GCDiag] {Method} dropped because the App connection is not connected (totalDropped={Dropped}): workspace={WorkspaceId} repo={RepositoryId} version={Version}. Nothing is buffered; the view is stale until a later scan",
                    method, dropped, workspaceId, repositoryId, version);
            }

            return;
        }

        try
        {
            await connection.InvokeAsync(method, notification);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to publish {Method} for workspace {WorkspaceId} repository {RepositoryId}",
                method,
                workspaceId,
                repositoryId);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _coordinator.SnapshotReady -= OnSnapshotReady;
        _coordinator.ScanFailed -= OnScanFailed;
    }
}
