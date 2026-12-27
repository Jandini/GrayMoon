using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Features;

internal enum WorktreeReadinessState
{
    /// <summary>No answer, or one that does not say it. Nothing may be concluded from that.</summary>
    NotKnown,
    Ready,
    NotReady,
}

/// <summary>
/// Whether the worktree of a Feature repository can be used, from the Worker's InspectWorktree. Only a finished worktree is
/// ready: Git keeps the entry of one whose create was cut off, and of one whose folder was deleted.
/// </summary>
/// <param name="Reason">Why it is not ready, for the person; null otherwise.</param>
internal readonly record struct WorktreeReadiness(WorktreeReadinessState State, string? Reason = null)
{
    internal const string MissingFolder =
        "Its folder is missing. If it is on a drive that is not connected, connect the drive, then use Repair.";

    internal static WorktreeReadiness From(InspectWorktreeWorkerResponse? found)
    {
        var error = found?.Error?.Trim();
        var hasError = !string.IsNullOrEmpty(error);
        return found switch
        {
            null => default,
            { IsFinished: true } => new(WorktreeReadinessState.Ready),
            // Without a folder an error says that git could not be asked, not that the folder is gone.
            { Exists: false } when hasError => default,
            // Create refuses a branch that exists without a worktree, so Repair does not help.
            { Exists: false, IsRegistered: false } => NotReady(
                "Its folder is missing and Git no longer knows its worktree. Remove the Feature or roll it back. Both say what happens to its branch."),
            { Exists: false } => NotReady(MissingFolder + LockText(found)),
            // Neither a leftover nor unknown content: it is being removed right now.
            { IsRegistered: false } => found.IsRemovalLeftover is null ? default : NotReady(
                "Git no longer knows its folder as a worktree, and Repair cannot change that. Remove the Feature or roll it back. Both say what happens to the folder and to its branch."),
            { IsFinished: false } => NotReady(hasError ? error! : "Its worktree was not finished. Use Repair."),
            { IsRegistered: true, IsDirty: null } when hasError => NotReady($"Git cannot read its worktree. {error}"),
            _ => default,
        };
    }

    /// <summary>One read; it changes nothing.</summary>
    internal static async Task<WorktreeReadiness> AskAsync(
        IWorkerBridge workerBridge, ILogger logger, string? mainRepositoryPath, string? worktreePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mainRepositoryPath) || string.IsNullOrWhiteSpace(worktreePath))
            return default;

        try
        {
            var response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.InspectWorktree, new { mainRepositoryPath, worktreePath }, cancellationToken);
            if (response is { Success: true, Data: not null })
                return From(WorkerResponseJson.DeserializeWorkerResponse<InspectWorktreeWorkerResponse>(response.Data));

            logger.LogWarning("InspectWorktree gave no answer for {Path}: {Error}", worktreePath, FeatureOperationLog.Redact(response.Error));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "InspectWorktree failed for {Path}", worktreePath);
        }

        return default;
    }

    private static WorktreeReadiness NotReady(string reason) => new(WorktreeReadinessState.NotReady, reason);

    private static string LockText(InspectWorktreeWorkerResponse found)
        => !found.IsLocked ? ""
            : string.IsNullOrWhiteSpace(found.LockReason) ? " The worktree is locked."
            : $" The worktree is locked. Lock reason: {found.LockReason.Trim()}.";
}
