using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Ai;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.Application.Operations;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Commit with "Generate commit message" and an empty box: the message is written first, as a run of
/// <see cref="WorkspaceGitChangesCommitGeneration"/> that takes no Workspace or context lock (the AI CLI can take
/// minutes, and holding the lock that long blocked the Repositories page). Only when the message is ready does the
/// commit start, and it is the commit that takes the context lock. A cancelled or failed write commits nothing.
/// The page shows the loading overlay with its terminal during the write too (<see cref="WithOverlayAsync"/>).
/// </summary>
public static class WorkspaceCommitMessageFirst
{
    /// <summary>
    /// Runs <paramref name="write"/> behind the overlay of <paramref name="jobKey"/>, with no lock. Each progress step is
    /// the overlay's message and a terminal line labelled <paramref name="terminalLabel"/>; the Worker adds the CLI call.
    /// The key is free again when this returns, so the commit job can start under it. Abort is a cancelled write. A failed
    /// write is reported at the job, so a page that shows it in place keeps its lines.
    /// </summary>
    /// <param name="isShownInPlace">See <see cref="BackgroundJobHandle.IsShownInPlace"/>.</param>
    public static async Task<WorkspaceGitChangesCommitGeneration.Outcome> WithOverlayAsync(
        IBackgroundJobService jobs,
        string jobKey,
        string displayMessage,
        string terminalLabel,
        Func<IProgress<OperationProgress>, CancellationToken, Task<WorkspaceGitChangesCommitGeneration.Outcome>> write,
        CancellationToken cancellationToken,
        bool isShownInPlace = false)
    {
        var outcome = WorkspaceGitChangesCommitGeneration.Outcome.CancelledResult;
        await jobs.RunWithoutLockAsync(
            jobKey,
            displayMessage,
            async (job, ct) =>
            {
                var progress = new SynchronousProgress(message =>
                {
                    job.ReportProgress(message);
                    job.Terminal.Append(terminalLabel, WorkerCommandStreamKind.Stdout, message);
                });
                outcome = await write(progress, ct);
                if (outcome.Error is { } error)
                    job.ReportFailure(error);
            },
            cancellationToken,
            isShownInPlace);
        return outcome;
    }

    /// <summary>
    /// Starts the write for <paramref name="key"/>; false when a write already runs there (nothing starts).
    /// <paramref name="startCommit"/> runs once, with the message, after a successful write. It owns the message from
    /// then on (memory, the box), so the run neither stores it again nor offers it as a suggestion.
    /// </summary>
    public static bool TryStart(
        WorkspaceGitChangesCommitGeneration runs,
        WorkspaceGitChangesCommitGeneration.Key key,
        Func<CancellationToken, Task<WorkspaceGitChangesCommitGeneration.Outcome>> write,
        Func<string, Task> startCommit,
        ILogger logger) =>
        runs.TryStart(
            key,
            write,
            async outcome =>
            {
                try
                {
                    await startCommit(outcome.Text!);
                }
                catch (Exception ex)
                {
                    // The message is already in that context's memory; the person commits it again.
                    logger.LogError(ex, "Starting the commit after the AI wrote its message failed. WorkspaceId={WorkspaceId} ContextId={ContextId}",
                        key.WorkspaceId, key.ContextId);
                }

                return new AiApplyDecision(ApplyDirectly: true, Reason: null);
            });
}
