using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>Reported once per repository as a workspace scan progresses.</summary>
public sealed record GitChangesWorkspaceScanProgress(string RepositoryName, bool Success, int Completed, int Total)
{
    public int RepositoryId { get; init; }

    /// <summary>Why the Worker could not read it, when it said so (for example RepositoryNotFound).</summary>
    public string? ErrorCode { get; init; }
}

/// <summary>What became of a scan that was asked for. One repository that failed is still a scan.</summary>
public enum GitChangesScanOutcome
{
    /// <summary>Every repository was asked for its status.</summary>
    Scanned,

    /// <summary>
    /// Monitoring of the context is paused, or a pause began while the scan ran: at least one repository was not asked.
    /// What is stored stays; the end of the pause asks for a scan.
    /// </summary>
    Paused,

    /// <summary>The Worker is not connected or takes no commands; nothing was asked.</summary>
    WorkerUnavailable,
}

/// <summary>
/// The single Git Changes status-scan routine for one workspace, shared by the periodic background
/// sweep, the on-open warm-up scan, the manual Refresh button, and silent +/- fill-in. Calls
/// <c>GetGitChangeStatus</c> for every repository in the workspace (or one repository) with bounded
/// parallelism, and pushes each successful result through the single-reader write queue.
/// Line-stats and immediate persists wait on that queue so the caller still observes the write.
/// It sends no command for a context whose monitoring is paused, whoever asks.
/// </summary>
public interface IGitChangesWorkspaceScanner
{
    Task<GitChangesScanOutcome> ScanWorkspaceAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        Action<GitChangesWorkspaceScanProgress>? onProgress = null,
        bool includeLineStats = false,
        int? repositoryId = null,
        bool persistImmediately = false);

    /// <summary>
    /// Scans the given repositories (by Repository id) in one call, bounded by the scanner's own
    /// parallelism limit. The default implementation falls back to one sequential call per id and
    /// answers with the first outcome that is not <see cref="GitChangesScanOutcome.Scanned"/>.
    /// </summary>
    async Task<GitChangesScanOutcome> ScanRepositoriesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> repositoryIds,
        CancellationToken cancellationToken,
        bool persistImmediately = false,
        Action<GitChangesWorkspaceScanProgress>? onProgress = null)
    {
        var outcome = GitChangesScanOutcome.Scanned;
        foreach (var repositoryId in repositoryIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var one = await ScanWorkspaceAsync(
                workspaceId,
                contextId,
                cancellationToken,
                onProgress,
                repositoryId: repositoryId,
                persistImmediately: persistImmediately);
            if (outcome == GitChangesScanOutcome.Scanned)
                outcome = one;
        }

        return outcome;
    }
}

public sealed class GitChangesWorkspaceScanner(
    IServiceScopeFactory scopeFactory,
    IWorkspaceGitChangesMonitoringPause monitoringPause,
    WorkspaceGitChangesListening listening,
    IOptions<GitChangesOptions> gitChangesOptions,
    ILogger<GitChangesWorkspaceScanner> logger) : IGitChangesWorkspaceScanner
{
    private const string NoAnswerText = "GrayMoon got no answer from the Worker when it read the Git status.";

    public Task<GitChangesScanOutcome> ScanWorkspaceAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        Action<GitChangesWorkspaceScanProgress>? onProgress = null,
        bool includeLineStats = false,
        int? repositoryId = null,
        bool persistImmediately = false)
        => ScanCoreAsync(
            workspaceId,
            contextId,
            repositoryId.HasValue ? [repositoryId.Value] : null,
            cancellationToken,
            onProgress,
            includeLineStats,
            persistImmediately);

    public Task<GitChangesScanOutcome> ScanRepositoriesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> repositoryIds,
        CancellationToken cancellationToken,
        bool persistImmediately = false,
        Action<GitChangesWorkspaceScanProgress>? onProgress = null)
        => ScanCoreAsync(
            workspaceId,
            contextId,
            repositoryIds,
            cancellationToken,
            onProgress,
            includeLineStats: false,
            persistImmediately);

    private async Task<GitChangesScanOutcome> ScanCoreAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int>? repositoryIds,
        CancellationToken cancellationToken,
        Action<GitChangesWorkspaceScanProgress>? onProgress,
        bool includeLineStats,
        bool persistImmediately)
    {
        if (monitoringPause.IsPaused(contextId.Value))
        {
            logger.LogInformation(
                "[GCDiag] Git Changes scan skipped for workspace {WorkspaceId} context {ContextId}: the context is paused",
                workspaceId, contextId.Value);
            return GitChangesScanOutcome.Paused;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var workerBridge = scope.ServiceProvider.GetRequiredService<IWorkerBridge>();
        if (!workerBridge.IsWorkerConnected)
        {
            return GitChangesScanOutcome.WorkerUnavailable;
        }

        // A Worker that cannot take commands (another version, still updating) refuses each one: one line for the
        // scan instead of a warning per repository (40 warnings in 75 ms in the App log of 2026-11-25).
        if (workerBridge.GetUnavailableReason() is { } unavailable)
        {
            logger.LogInformation(
                "[GCDiag] Git Changes scan skipped for workspace {WorkspaceId} context {ContextId}: {Reason}",
                workspaceId, contextId.Value, unavailable);
            return GitChangesScanOutcome.WorkerUnavailable;
        }

        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pathResolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
        var workerClient = scope.ServiceProvider.GetRequiredService<IGitChangesWorkerClient>();
        var writeQueue = scope.ServiceProvider.GetRequiredService<WorkspaceGitChangesWriteQueue>();

        var targets = await GitChangesMonitorTargets.ResolveAsync(
            dbContext, pathResolver, workspaceId, contextId, repositoryIds, cancellationToken);

        if (targets.Count == 0)
        {
            return GitChangesScanOutcome.Scanned;
        }

        var completed = 0;
        var total = targets.Count;
        var scanStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var failed = 0;
        var notAsked = 0;
        using var semaphore = new SemaphoreSlim(Math.Max(1, Math.Min(gitChangesOptions.Value.MaxParallelRepositoryOperations, total)));

        // False when the Worker went away or was replaced, or the context was paused, since the read was asked for. The state is not known then
        // for that reason, and the scan after the break reads it again.
        bool IsStillListening(ListeningPoint askedAt) =>
            listening.Now(contextId.Value) == askedAt && !monitoringPause.IsPaused(contextId.Value) && workerBridge.GetUnavailableReason() is null;

        async Task StoreNoAnswerAsync(MonitorTarget target, long before)
        {
            var failure = new GitChangesScanFailedNotification
            {
                WorkspaceId = target.WorkspaceId,
                RepositoryId = target.RepositoryId,
                RepositoryPath = target.RepositoryPath,
                // Above what was stored or waited for it when the read was asked for, and below everything that was read since: a good read that ended meanwhile
                // stays, and the late answer of this one removes the error.
                Version = before + 1,
                ErrorCode = GitChangesScanErrorCodes.NoAnswer,
                // The log has what happened. Another text at each read would be another failure each time.
                ErrorMessage = NoAnswerText,
            };
            try
            {
                if (includeLineStats || persistImmediately)
                    await writeQueue.EnqueueAndWaitAsync(failure, cancellationToken);
                else
                    writeQueue.Enqueue(failure);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The failed Git Changes scan of {WorkspaceName}/{RepositoryName} could not be stored", target.WorkspaceName, target.RepositoryName);
            }
        }

        var tasks = targets.Select(async target =>
        {
            await semaphore.WaitAsync(cancellationToken);
            var success = false;
            string? errorCode = null;
            var isAnswered = false;
            var askedAt = default(ListeningPoint);
            long? storedVersion = null;
            try
            {
                // Before the question: a break while the scan is on its way makes it one from before the break.
                askedAt = listening.Now(contextId.Value);
                // Asked again for each repository: it waited for a free slot, and a pause can have begun meanwhile.
                if (monitoringPause.IsPaused(contextId.Value))
                {
                    Interlocked.Increment(ref notAsked);
                    return;
                }

                // Also of a good read that waits to be stored: it was before this one.
                storedVersion = Math.Max(
                    writeQueue.UnstoredSnapshotVersion(target.WorkspaceId, target.RepositoryId, target.RepositoryPath),
                    await ReadStoredVersionAsync(contextId, target, cancellationToken));
                var result = await workerClient.GetStatusAsync(
                    target.Root, target.WorkspaceName, target.RepositoryName, target.WorkspaceRepositoryName,
                    target.WorkspaceId, target.RepositoryId, cancellationToken,
                    includeLineStats);
                isAnswered = !result.IsWithoutAnswer;

                if (result.Success && result.Snapshot != null)
                {
                    success = true;
                    var notification = new GitChangesSnapshotNotification
                    {
                        WorkspaceId = target.WorkspaceId,
                        RepositoryId = target.RepositoryId,
                        RepositoryPath = target.RepositoryPath,
                        Snapshot = result.Snapshot,
                    };

                    // Every snapshot persist goes through the single-reader queue. Immediate and
                    // line-stats scans wait so the caller still sees the write when this method returns.
                    if (includeLineStats || persistImmediately)
                        await writeQueue.EnqueueAndWaitAsync(notification, cancellationToken, askedAt);
                    else
                        writeQueue.Enqueue(notification, askedAt);
                }
                else if (!result.Success)
                {
                    errorCode = result.ErrorCode;
                    logger.Log(
                        result.ErrorCode is "PathUnderRemoval" or "RepositoryNotFound" ? LogLevel.Information : LogLevel.Warning,
                        "[GCDiag] Git Changes scan failed for {WorkspaceName}/{RepositoryName}: {ErrorCode} {ErrorMessage}",
                        target.WorkspaceName, target.RepositoryName, result.ErrorCode, result.ErrorMessage);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex, "Git Changes scan threw for {WorkspaceName}/{RepositoryName}",
                    target.WorkspaceName, target.RepositoryName);
            }
            finally
            {
                semaphore.Release();
            }

            // A failure that the Worker answered is for the Worker to report, with its version. Of a read without an answer only this scan knows.
            if (!isAnswered && storedVersion is { } before && IsStillListening(askedAt))
                await StoreNoAnswerAsync(target, before);

            if (!success)
            {
                Interlocked.Increment(ref failed);
            }

            var completedCount = Interlocked.Increment(ref completed);
            onProgress?.Invoke(new GitChangesWorkspaceScanProgress(target.RepositoryName, success, completedCount, total)
            {
                RepositoryId = target.RepositoryId,
                ErrorCode = errorCode,
            });
        });

        await Task.WhenAll(tasks);
        if (notAsked > 0)
        {
            logger.LogInformation(
                "[GCDiag] scan stopped, the context was paused meanwhile: workspace={WorkspaceId} context={ContextId} repos={Total} notAsked={NotAsked} failedOrEmpty={Failed}",
                workspaceId, contextId.Value, total, notAsked, failed);
            return GitChangesScanOutcome.Paused;
        }

        logger.LogInformation(
            "[GCDiag] scan done: workspace={WorkspaceId} context={ContextId} repos={Total} failedOrEmpty={Failed} elapsedMs={ElapsedMs} lineStats={LineStats} immediate={Immediate}",
            workspaceId, contextId.Value, total, failed, (long)System.Diagnostics.Stopwatch.GetElapsedTime(scanStarted).TotalMilliseconds, includeLineStats, persistImmediately);
        return GitChangesScanOutcome.Scanned;
    }

    /// <summary>The highest version that is stored of a checkout, of a good read or a failed one; 0 when there is none.</summary>
    private async Task<long> ReadStoredVersionAsync(WorkspaceFeatureContextId contextId, MonitorTarget target, CancellationToken cancellationToken)
    {
        // Its own scope: the repositories are scanned in parallel, and a database context does one thing at a time.
        await using var scope = scopeFactory.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceGitContextRepositoryStatuses.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value
                && s.WorkspaceRepository!.WorkspaceId == target.WorkspaceId && s.WorkspaceRepository.RepositoryId == target.RepositoryId)
            .Select(s => new { s.SnapshotVersion, s.LastErrorVersion })
            .FirstOrDefaultAsync(cancellationToken);
        return stored is null ? 0 : Math.Max(stored.SnapshotVersion, stored.LastErrorVersion ?? 0);
    }
}
