using System.Collections.Concurrent;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// What becomes of a creation of chosen repositories that did not finish (<see cref="WorkspaceFeatureLifecycleState.CreatingScoped"/>).
/// It takes itself back; what it could not take back is removed later (<see cref="FeatureLeftoverCleanupService"/>). Both delete
/// only what holds no work and never use force.
/// </summary>
public sealed partial class WorkspaceFeatureOperations
{
    /// <summary>The kind of the operation that removes a leftover. Its own end is no reason to look again.</summary>
    internal const string RemoveLeftoverOperationKind = "remove-feature-leftover";

    /// <summary>Between why a creation failed and why something of it stays, in <c>LastError</c>. The first part is never replaced.</summary>
    private const string KeptText = "This Feature was not created. What is left of it was kept: ";

    private enum TakeBackOutcome
    {
        /// <summary>No Feature, no row, no worktree and no branch of it is left.</summary>
        Removed,

        /// <summary>It is not a creation that did not finish: it became Ready, or somebody removes it.</summary>
        NotALeftover,

        /// <summary>It stays, with the reason in <c>LastError</c>.</summary>
        Kept,
    }

    /// <summary>
    /// The result of a creation of chosen repositories that stopped, after it was taken back under the lock it still holds. No
    /// token: an Abort is one of the reasons. It is the same result when something had to stay, because that blocks nothing but
    /// its own name. <paramref name="indexWarning"/> is why no CodeGraph index was started; a Feature that stays says that too.
    /// </summary>
    private async Task<CreateFeatureResult> TakeBackCreationAsync(
        WorkspaceFeatureContextId contextId, int featureId, string error, string? indexWarning = null)
    {
        var failure = error.TrimEnd().EndsWith('.') ? error.TrimEnd() : error.TrimEnd() + ".";
        try
        {
            if (await TakeBackAsync(contextId, failure, CancellationToken.None) == TakeBackOutcome.NotALeftover
                && await IsReadyAsync(featureId))
            {
                // Ready is the last step of a creation, so the Feature stays and the rest is a warning.
                return new CreateFeatureResult
                {
                    Success = true,
                    Warning = $"The Feature is ready, but a step after its creation (its selection, CodeGraph index or context files) did not finish: {failure}{(indexWarning is null ? "" : " " + indexWarning)}",
                    ContextId = contextId,
                    WorkspaceFeatureId = featureId,
                };
            }
        }
        catch (Exception ex)
        {
            // Its state already says that it was not created, so the next clean-up finds it.
            logger.LogError(ex, "The creation of a Feature could not be taken back. FeatureId={FeatureId} ContextId={ContextId}", featureId, contextId.Value);
        }

        return FailCreate(
            CreateFeatureResult.FeatureNotCreatedCondition,
            $"The Feature was not created. Create it under a different name. Reason: {failure}");
    }

    private async Task<bool> IsReadyAsync(int featureId)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        return await db.WorkspaceFeatures.AnyAsync(
            f => f.WorkspaceFeatureId == featureId && f.LifecycleState == WorkspaceFeatureLifecycleState.Ready, CancellationToken.None);
    }

    /// <summary>
    /// Removes what an earlier creation left, when nothing else runs in the Workspace and it holds no work. It reads first
    /// without a lock, because nobody waits for it, and takes the structural lock only when there is something to remove; there
    /// everything is checked again. No page overlay: no person started it.
    /// </summary>
    internal async Task RemoveLeftoverAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
        {
            logger.LogInformation(
                "The leftover of a creation was not looked at now: {Reason} WorkspaceId={WorkspaceId} ContextId={ContextId}",
                unavailable, workspaceId, contextId.Value);
            return;
        }

        // First the state, then the lock: a creation that is saved in between is one that runs.
        if (await FindLeftoverAsync(contextId, cancellationToken) is not { } leftover)
            return;
        // The removal that a person asked for decides about it, also while it waits for its turn.
        var isRemovalPending = operationLock.IsContextClosing(contextId);
        if (isRemovalPending || operationLock.IsWorkspaceStructurallyBusy(workspaceId))
        {
            logger.LogInformation(
                "The leftover of a creation was not looked at now: {Reason} WorkspaceId={WorkspaceId} ContextId={ContextId}",
                isRemovalPending ? "Its removal is pending." : "The Workspace is busy.", workspaceId, contextId.Value);
            return;
        }

        string? work;
        try
        {
            work = await FindWorkInLeftoverAsync(contextId, await contextResolver.GetRequiredAsync(contextId, cancellationToken: cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The leftover of a creation could not be read. WorkspaceId={WorkspaceId} ContextId={ContextId}", workspaceId, contextId.Value);
            work = DescribeFailureMessage(ex);
        }

        if (work is not null)
        {
            logger.LogInformation(
                "The leftover of a creation was kept: {Reason} WorkspaceId={WorkspaceId} ContextId={ContextId}", work, workspaceId, contextId.Value);
            await StoreWhyKeptAsync(leftover, failure: null, work, cancellationToken);
            return;
        }

        var started = operationLock.TryStartStructural(
            workspaceId,
            contextId,
            RemoveLeftoverOperationKind,
            overlayKey: "",
            // Not on a page, but an operation that is refused meanwhile names this one.
            "Removing a feature that was not created...",
            async (_, ct) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                await TakeBackAsync(contextId, failure: null, linked.Token);
            },
            out var operation,
            out var refusal);
        if (!started)
        {
            logger.LogInformation(
                "The leftover of a creation was not looked at now: {Refusal}. WorkspaceId={WorkspaceId} ContextId={ContextId}",
                refusal, workspaceId, contextId.Value);
            return;
        }

        await operation!.WhenCompleted;
    }

    /// <summary>The caller holds the structural lock: what is checked here is still true when it is deleted.</summary>
    /// <param name="failure">Why the creation stopped, when it stops now. It is stored with the reason a leftover stays.</param>
    private async Task<TakeBackOutcome> TakeBackAsync(WorkspaceFeatureContextId contextId, string? failure, CancellationToken cancellationToken)
    {
        if (await FindLeftoverAsync(contextId, cancellationToken) is not { } feature)
            return TakeBackOutcome.NotALeftover;

        var startedAt = logger.FeatureOperationStarted("TakeBack", feature.WorkspaceId, feature.WorkspaceFeatureId, contextId.Value, feature.Name);
        string? kept;
        try
        {
            var info = await contextResolver.GetRequiredAsync(contextId, cancellationToken: cancellationToken);
            kept = await FindWorkInLeftoverAsync(contextId, info, cancellationToken);
            if (kept is null)
            {
                var result = await RollbackFeatureCoreAsync(contextId, info, progress: null, cancellationToken, isNeverReady: true);
                kept = result.Success ? null : result.Error ?? "It could not be removed.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.FeatureOperationFinished(
                "TakeBack", feature.WorkspaceId, feature.WorkspaceFeatureId, contextId.Value, feature.Name, startedAt, "Cancelled");
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Feature TakeBack threw. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", feature.WorkspaceId, feature.Name);
            kept = DescribeFailureMessage(ex);
        }

        logger.FeatureOperationFinished(
            "TakeBack", feature.WorkspaceId, feature.WorkspaceFeatureId, contextId.Value, feature.Name, startedAt, kept is null ? "Removed" : "Kept", kept);
        if (kept is null)
            return TakeBackOutcome.Removed;

        await StoreWhyKeptAsync(feature, failure, kept, cancellationToken);
        return TakeBackOutcome.Kept;
    }

    /// <summary>The Feature of the context while it is <c>CreatingScoped</c>, otherwise null.</summary>
    private async Task<WorkspaceFeature?> FindLeftoverAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == contextId.Value
                && c.WorkspaceFeature!.LifecycleState == WorkspaceFeatureLifecycleState.CreatingScoped)
            .Select(c => c.WorkspaceFeature)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <param name="failure">Why the creation failed, when it fails now; a later pass passes null and keeps what is stored.</param>
    private async Task StoreWhyKeptAsync(WorkspaceFeature feature, string? failure, string kept, CancellationToken cancellationToken)
    {
        if (failure is null && feature.LastError is { } stored)
        {
            var end = stored.IndexOf(KeptText, StringComparison.Ordinal);
            failure = (end < 0 ? stored : stored[..end]).Trim();
        }

        var reason = $"{failure} {KeptText}{kept}".TrimStart();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await db.WorkspaceFeatures
            .Where(f => f.WorkspaceFeatureId == feature.WorkspaceFeatureId && f.LifecycleState == WorkspaceFeatureLifecycleState.CreatingScoped)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.LastError, reason).SetProperty(f => f.UpdatedAt, DateTime.UtcNow), cancellationToken);
    }

    /// <summary>
    /// Why nothing of the leftover may be deleted, or null when it holds no work: no uncommitted change, and no commit in a
    /// worktree or on a branch of it. What could not be read counts as work.
    /// </summary>
    private async Task<string?> FindWorkInLeftoverAsync(WorkspaceFeatureContextId contextId, WorkspaceFeatureContextInfo info, CancellationToken cancellationToken)
    {
        var specialContextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(info.WorkspaceId, cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureRepositories.AsNoTracking()
            .Include(r => r.WorkspaceRepository!.Repository)
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value)
            .OrderBy(r => r.WorkspaceRepositoryId)
            .ToListAsync(cancellationToken);

        var found = new ConcurrentDictionary<int, string>();
        await Parallel.ForEachAsync(
            rows,
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = cancellationToken },
            async (row, ct) =>
            {
                var branch = FeatureBranchPolicy.ExpectedBranch(info.FeatureName ?? "", row.PinnedTag, row.IsReferenceSnapshot);
                var mainPath = await pathResolver.GetRepositoryPathAsync(specialContextId, row.WorkspaceRepositoryId, ct);
                var folders = row.WorkspaceRepository?.Role == WorkspaceRepositoryRole.Workspace ? RepositoryFoldersIn(row, rows) : null;
                var disk = await InspectWorktreeDiskStatusAsync(mainPath, row.WorktreePath, null, branch, folders, ct);
                var work = DescribeWorkInWorktree(disk, row);
                // Without a worktree there is no answer about the branch, so the main checkout is asked for it.
                if (work is null && branch is not null && (!disk.Exists || disk.IsUnregisteredFolder))
                    disk = await InspectWorktreeDiskStatusAsync(mainPath, mainPath, null, branch, null, ct);
                work ??= branch is null ? null : DescribeWorkOnBranch(disk, row, branch);
                if (work is not null)
                    found[row.WorkspaceRepositoryId] = $"{row.WorkspaceRepository?.Repository?.RepositoryName}: {work}";
            });
        return found.IsEmpty ? null : string.Join(' ', found.OrderBy(f => f.Key).Select(f => f.Value));
    }

    private static string? DescribeWorkInWorktree(WorktreeDiskStatus disk, WorkspaceFeatureRepository row) => disk switch
    {
        { StatusUnknown: true } => disk.UnknownReason ?? "It could not be read.",
        { IsUnregisteredFolder: true } => disk.IsRemovalLeftover ? null : $"The folder {row.WorktreePath} is not connected to its repository and can hold work.",
        { Exists: false } => null,
        { IsFinished: false } => "Its folder was not finished. It can also hold changes of yours.",
        { IsDirty: true } => "It has uncommitted changes.",
        { HasOperationInProgress: true } => "A merge, rebase or similar is unfinished in it.",
        { IsDirty: null } => "Its uncommitted changes could not be read.",
        _ when !IsAtBase(disk.HeadSha, row) => "It has commits.",
        _ => null,
    };

    private static string? DescribeWorkOnBranch(WorktreeDiskStatus disk, WorkspaceFeatureRepository row, string branch) => disk switch
    {
        { StatusUnknown: true } or { FeatureBranchExists: null } => $"Its branch '{branch}' could not be read.",
        { FeatureBranchExists: true } when !IsAtBase(disk.FeatureBranchSha, row) => $"Its branch '{branch}' has commits.",
        _ => null,
    };

    private static bool IsAtBase(string? commit, WorkspaceFeatureRepository row) =>
        string.Equals(commit, row.BaseCommitSha, StringComparison.OrdinalIgnoreCase);
}
