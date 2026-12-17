using GrayMoon.App.Services.Ai;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Commit with "Generate commit message" and an empty box: the message is written first, as a run of
/// <see cref="WorkspaceGitChangesCommitGeneration"/> that takes no Workspace or context lock (the AI CLI can take
/// minutes, and holding the lock that long blocked the Repositories page). Only when the message is ready does the
/// commit start, and it is the commit that takes the context lock. A cancelled or failed write commits nothing.
/// </summary>
public static class WorkspaceCommitMessageFirst
{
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
