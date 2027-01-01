using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services.GitChanges;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Runs (or coalesces into an already-running) authoritative git status scan for one repository, then
/// keeps a watcher lease alive for a while so background monitoring continues to track this repository
/// even after this specific request completes - a subsequent status request renews the lease.
/// </summary>
public sealed class GetGitChangeStatusCommand(
    GitStatusRefreshCoordinator coordinator,
    GitChangesRepositoryRegistry registry,
    GitRepositoryWatcherManager watcherManager,
    ILogger<GetGitChangeStatusCommand> logger) : ICommandHandler<GetGitChangeStatusRequest, GetGitChangeStatusResponse>
{
    public async Task<GetGitChangeStatusResponse> ExecuteAsync(GetGitChangeStatusRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(request.WorkspaceRoot!, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        using var use = watcherManager.BeginUse(repoPath);
        registry.Register(repoPath, request.WorkspaceId, request.RepositoryId);

        // A folder that is not there is not watched, as in EnsureGitChangesWatchers. It is scanned all the same: that reports the failed read
        // with a version, in the order of the other scans of the folder.
        using var lease = Directory.Exists(repoPath) ? watcherManager.Acquire(repoPath) : null;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await coordinator.RefreshNowAsync(repoPath, cancellationToken, request.IncludeLineStats);
        logger.LogDebug(
            "[GCDiag] GetGitChangeStatus done: {RepoPath} success={Success} elapsedMs={ElapsedMs} watcherEntries={Entries}",
            repoPath, result.Success, (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, watcherManager.ActiveWatcherCount);

        return new GetGitChangeStatusResponse
        {
            Success = result.Success,
            ErrorCode = result.ErrorCode,
            ErrorMessage = result.ErrorMessage,
            Snapshot = result.Snapshot,
        };
    }
}
