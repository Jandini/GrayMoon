using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Features;

public sealed class WorkspaceExternalWorktreeOperations(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceOperationLock operationLock,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkerBridge workerBridge,
    ILogger<WorkspaceExternalWorktreeOperations> logger) : IWorkspaceExternalWorktreeOperations
{
    internal const string FeatureOwnedError = "This worktree belongs to a GrayMoon Feature. Use Remove Feature instead.";

    /// <summary>What a person can do where GrayMoon cannot go on.</summary>
    internal const string LookAndDeleteYourself = "Look at the folder and delete it yourself if you no longer need it.";

    internal const string DisconnectedFolderError =
        "This folder is no longer connected to its repository, so GrayMoon cannot tell whether it holds work. " + LookAndDeleteYourself;

    internal static string InspectFailedError(string? reason)
    {
        var why = string.IsNullOrWhiteSpace(reason) ? "" : $"{FeatureOperationLog.Redact(reason.Trim().TrimEnd('.'))}. ";
        return $"This folder could not be inspected, so GrayMoon cannot tell whether it holds work. {why}{LookAndDeleteYourself}";
    }

    public async Task<ExternalWorktreeCleanupPlan> AnalyzeExternalWorktreeCleanupAsync(
        int workspaceId,
        int workspaceRepositoryId,
        string worktreePath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var link = await db.WorkspaceRepositories
                .AsNoTracking()
                .Include(l => l.Repository)
                .FirstOrDefaultAsync(
                    l => l.WorkspaceId == workspaceId && l.WorkspaceRepositoryId == workspaceRepositoryId,
                    cancellationToken);
            if (link?.Repository is null)
            {
                return new ExternalWorktreeCleanupPlan
                {
                    Success = false,
                    Error = "Repository not found.",
                    WorktreePath = worktreePath
                };
            }

            // Refuse GrayMoon-owned Feature paths - those use RemoveFeature.
            // Path normalize/compare must be client-side: EF cannot translate Equals(StringComparison).
            var featurePaths = await db.WorkspaceFeatureRepositories.AsNoTracking()
                .Where(r => r.WorkspaceRepositoryId == workspaceRepositoryId && r.WorktreePath != null)
                .Select(r => r.WorktreePath!)
                .ToListAsync(cancellationToken);
            var owned = featurePaths.Any(p => GitWorktreeOccupancy.PathsEqual(p, worktreePath));
            if (owned)
            {
                return new ExternalWorktreeCleanupPlan
                {
                    Success = false,
                    Error = FeatureOwnedError,
                    WorktreePath = worktreePath
                };
            }

            var special = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
            var mainPath = await pathResolver.GetRepositoryPathAsync(special, workspaceRepositoryId, cancellationToken);
            var listResp = await workerBridge.SendCommandAsync(
                WorkerHubMethods.ListGitWorktrees,
                new { mainRepositoryPath = mainPath },
                cancellationToken);

            GitWorktreeInfo? match = null;
            if (listResp.Success && listResp.Data != null)
            {
                var payload = WorkerResponseJson.DeserializeWorkerResponse<ListWorktreesWorkerResponse>(listResp.Data);
                match = GitWorktreeOccupancy.FindByPath(payload?.Worktrees, worktreePath);
            }

            var disk = await InspectWorktreeDiskStatusAsync(mainPath, worktreePath, cancellationToken);
            if (disk is { IsUnregisteredFolder: true, IsRemovalLeftover: false })
            {
                return new ExternalWorktreeCleanupPlan
                {
                    Success = false,
                    Error = DisconnectedFolderError,
                    WorktreePath = worktreePath
                };
            }

            // Unknown disk state keeps today's non-forced behaviour (Git itself refuses a dirty
            // removal without --force); only an explicit force request is blocked for Unknown.
            // Git can list a worktree whose folder is gone; then only its entry is left to remove.
            var exists = disk.StatusUnknown ? match is { IsPrunable: false } : disk.Exists;
            var dirty = !disk.StatusUnknown && disk.IsDirty == true;
            var hasOperation = disk is { StatusUnknown: false, Exists: true, HasOperationInProgress: true };
            return new ExternalWorktreeCleanupPlan
            {
                Success = true,
                RepositoryName = link.Repository.RepositoryName,
                BranchName = match?.BranchName,
                WorktreePath = worktreePath,
                // The commit goes with the fingerprint: both from the inspection the person sees.
                HeadCommit = disk.StatusUnknown ? match?.HeadSha : disk.HeadSha,
                WorktreeExists = exists,
                IsFolderGone = !exists && match != null,
                IsDirty = dirty,
                HasOperationInProgress = hasOperation,
                WorktreeStatusUnknown = disk.StatusUnknown,
                CanRemoveNormally = (exists || match != null) && !dirty && !hasOperation,
                RequiresForce = dirty || hasOperation,
                WorkingTreeFingerprint = disk.WorkingTreeFingerprint,
                Changes = disk.Changes,
                DiscardUnavailableReason = disk.DiscardUnavailableReason,
                Summary = exists
                    ? $"External worktree at {worktreePath}"
                    : "Worktree path not found on disk"
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "AnalyzeExternalWorktreeCleanup failed for {WorktreePath}", worktreePath);
            return new ExternalWorktreeCleanupPlan
            {
                Success = false,
                Error = InspectFailedError(ex.Message),
                WorktreePath = worktreePath
            };
        }
    }

    public async Task<OperationResult> RemoveExternalWorktreeAsync(
        int workspaceId,
        int workspaceRepositoryId,
        string worktreePath,
        ExternalWorktreeCleanupOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var plan = await AnalyzeExternalWorktreeCleanupAsync(workspaceId, workspaceRepositoryId, worktreePath, cancellationToken);
        if (!plan.Success)
        {
            // Feature-owned, or not inspected: nobody knows what a removal would discard.
            return OperationResult.Fail(plan.Error ?? "Analyze failed.");
        }

        if (plan.WorktreeStatusUnknown && options.AllowForceRemoveDirty)
        {
            // Cannot confirm this worktree is actually dirty, so an explicit force request is
            // refused rather than blindly discarding work. Non-forced removal below is unaffected.
            return OperationResult.Fail("The worktree could not be checked, so nothing was removed.");
        }

        // The review did not show them: the worktree was clean then, or could not be checked.
        if (plan.RequiresForce && !options.AllowForceRemoveDirty)
            return OperationResult.Fail($"The worktree has {(plan.IsDirty ? "uncommitted changes" : "an unfinished merge, rebase, revert or bisect")} now, so nothing was removed. Open the question again to see what a removal would delete.");
        // Bound to the commit and the changes the person saw, not to the ones read just now; the Worker compares them again.
        if (plan.RequiresForce
            && (string.IsNullOrWhiteSpace(options.ReviewedWorkingTreeFingerprint) || string.IsNullOrWhiteSpace(options.ReviewedHeadCommit)))
            return OperationResult.Fail(plan.DiscardUnavailableReason ?? "The uncommitted changes were not reviewed, so nothing was discarded.");

        var tcs = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = operationLock.TryStartStructural(
            workspaceId,
            "remove-external-worktree",
            WorkspaceJobKeys.RepositoriesOverlayKey(workspaceId),
            "Removing external worktree...",
            async (op, ct) =>
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                    progress?.Report(new OperationProgress(op.DisplayMessage));
                    var special = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, linked.Token);
                    var mainPath = await pathResolver.GetRepositoryPathAsync(special, workspaceRepositoryId, linked.Token);
                    var resp = await workerBridge.SendCommandAsync(
                        WorkerHubMethods.RemoveGitWorktree,
                        new
                        {
                            mainRepositoryPath = mainPath,
                            worktreePath,
                            force = plan.RequiresForce,
                            expectedHeadSha = plan.RequiresForce ? options.ReviewedHeadCommit : null,
                            expectedWorkingTreeFingerprint = plan.RequiresForce ? options.ReviewedWorkingTreeFingerprint : null,
                        },
                        linked.Token);
                    if (!resp.Success)
                    {
                        tcs.TrySetResult(OperationResult.Fail(resp.Error ?? "RemoveGitWorktree failed."));
                        return;
                    }

                    tcs.TrySetResult(OperationResult.Ok());
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "RemoveExternalWorktree failed");
                    tcs.TrySetResult(OperationResult.Fail(ex.Message));
                    throw;
                }
            },
            out var operation);

        if (!started)
            return OperationResult.Fail("A Workspace structural operation is already running.");

        var removed = await tcs.Task.WaitAsync(cancellationToken);
        await operation.WhenCompleted;
        return removed;
    }

    /// <summary>
    /// Disk facts for one external worktree, from the Worker's InspectWorktree command. The App never
    /// reads repository or worktree paths from local disk directly (it can run in Docker, where those
    /// paths do not exist). Any failure to reach the Worker, an old Worker, or a parse failure is
    /// Unknown, never treated as Missing or clean.
    /// </summary>
    private async Task<WorktreeDiskStatus> InspectWorktreeDiskStatusAsync(
        string? mainRepositoryPath,
        string? worktreePath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mainRepositoryPath)
            || string.IsNullOrWhiteSpace(worktreePath)
            || !workerBridge.IsWorkerConnected)
        {
            return WorktreeDiskStatus.Unknown("Could not check this repository. Make sure the Worker is running, then try again.");
        }

        try
        {
            var response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.InspectWorktree,
                new { mainRepositoryPath, worktreePath, includeWorkingTreeFingerprint = true },
                cancellationToken);
            if (!response.Success)
            {
                var reason = IsUnknownCommandError(response.Error)
                    ? "Update the Worker to use this."
                    : "Could not check this repository. Make sure the Worker is running, then try again.";
                return WorktreeDiskStatus.Unknown(reason);
            }

            var payload = WorkerResponseJson.DeserializeWorkerResponse<InspectWorktreeWorkerResponse>(response.Data);
            if (payload is { IsUnregisteredFolder: true })
                return WorktreeDiskStatus.UnregisteredFolder(payload.IsRemovalLeftover == true);
            if (payload is not { HasStatus: true })
                return WorktreeDiskStatus.Unknown("Could not check this repository. Make sure the Worker is running, then try again.");

            return WorktreeDiskStatus.Known(payload.Exists, payload.IsDirty, payload.HasUpstream, payload.AheadOfUpstream, payload.AheadOfDefault,
                headSha: payload.HeadSha, hasOperationInProgress: payload.HasOperationInProgress, workingTreeFingerprint: payload.WorkingTreeFingerprint, fingerprintError: payload.Error, changes: payload.Uncommitted);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "InspectWorktree failed for {Path}", worktreePath);
            return WorktreeDiskStatus.Unknown("Could not check this repository. Make sure the Worker is running, then try again.");
        }
    }

    private static bool IsUnknownCommandError(string? error) =>
        !string.IsNullOrWhiteSpace(error) && error.Contains("Unknown command", StringComparison.OrdinalIgnoreCase);

    private sealed class ListWorktreesWorkerResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("worktrees")]
        public List<GitWorktreeInfo>? Worktrees { get; set; }
    }
}
