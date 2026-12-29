using System.Collections.Concurrent;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// Remove Feature, safe first. Every repository is removed on its own: a clean worktree goes, and one that is not
/// safe to remove (uncommitted work, a lock, an unfinished merge, a commit no branch holds, a nested repository) is
/// kept and reported with its reason, without stopping the others. Nothing is forced unless the user reviewed the
/// live details of that repository and authorized it there. Each step (worktree, local branch, remote branch) has
/// its own outcome, stored on the repository's row after it ran, so a retry continues with what is not resolved.
/// </summary>
public sealed partial class WorkspaceFeatureOperations
{
    /// <summary>Shown for a repository that was clean in the reviewed details and has uncommitted work when the removal runs.</summary>
    internal const string ChangedSinceCheckMessage = "changed since the check, run Remove again.";

    internal const string PushedAfterReviewMessage =
        "The branch was pushed after the details were reviewed, so its remote branch was kept. Delete it yourself if you no longer need it.";

    /// <summary>Says before a removal what the Worker does with such a folder: it keeps it.</summary>
    internal const string UnregisteredFolderMessage = UnregisteredFolderKept + CheckAndRunRemoveAgain;

    private const string UnregisteredFolderKept =
        "Its folder is no longer connected to its repository, so GrayMoon cannot tell whether it holds work. It is kept. ";
    private const string CheckAndRunRemoveAgain = "Check it, delete it yourself, and run Remove again.";
    private const string CheckAndRollBackAgain = "Check it, delete it yourself, and roll back again.";

    private const string ThenRemoveAgain = "Then remove the Feature again.";
    private const string ThenRollBackAgain = "Then roll back again.";

    /// <summary>For such a folder with nothing in it that GrayMoon did not account for.</summary>
    internal const string RemovalLeftoverMessage = "Its folder holds only the rest of an earlier removal. GrayMoon deletes it.";

    /// <summary>Appended to the result when the Workspace repository's worktree waits for the repositories inside it.</summary>
    internal const string RootKeptMessage = "Workspace repository worktree kept until all repository worktrees are removed.";

    /// <summary>
    /// True when the reviewed details showed uncommitted, staged or conflicted work in this repository, so the user's
    /// "discard uncommitted" choice covers it. A repository that was not reviewed is not covered.
    /// </summary>
    internal static bool RemovePlanShowedUncommittedWork(RemoveFeatureRepositoryPlan? planRow) =>
        planRow is not null && (planRow.HasUncommittedChanges || planRow.HasStagedChanges || planRow.HasConflicts);

    public async Task<RemoveFeatureSummary> GetRemoveFeatureSummaryAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default)
    {
        var info = await contextResolver.GetRequiredAsync(featureContextId, cancellationToken: cancellationToken);
        if (info.IsSpecialWorkspace)
            return new RemoveFeatureSummary { Success = false, Error = "Cannot remove the special Workspace context." };

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureRepositories
            .AsNoTracking()
            .Include(r => r.WorkspaceRepository)!.ThenInclude(l => l!.Repository)
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .OrderBy(r => r.WorkspaceFeatureRepositoryId)
            .ToListAsync(cancellationToken);
        var pushedWrIds = (await db.WorkspaceRepositoryContextStates
                .AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == featureContextId.Value && s.BranchHasUpstream == true)
                .Select(s => s.WorkspaceRepositoryId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var changedWrIds = (await db.WorkspaceGitContextRepositoryStatuses
                .AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == featureContextId.Value
                    && (s.StagedCount > 0 || s.ChangedCount > 0 || s.ConflictCount > 0))
                .Select(s => s.WorkspaceRepositoryId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        // Also of the repositories an earlier removal already removed: what they merged is on the remote all the same.
        var pullRequestsMerged = await db.WorkspaceRepositoryContextPullRequests
            .AsNoTracking()
            .Where(p => p.WorkspaceFeatureContextId == featureContextId.Value && p.PullRequestNumber > 0)
            .Select(p => p.MergedAt != null)
            .ToListAsync(cancellationToken);

        var live = rows.Where(r => r.State != WorkspaceFeatureRepositoryState.Removed).ToList();
        var pending = new List<RemoveFeaturePendingRepository>();
        foreach (var row in rows)
        {
            var record = FeatureRepositoryRemovalRecord.Parse(row.RemovalOutcomeJson);
            var removed = row.State == WorkspaceFeatureRepositoryState.Removed;
            var step = removed
                ? record.Steps.FirstOrDefault(s => s.Step is RemoveFeatureSteps.LocalBranch or RemoveFeatureSteps.RemoteBranch
                    && s.Status is OperationOutcomeStatus.Failed or OperationOutcomeStatus.Unknown or OperationOutcomeStatus.Cancelled)
                : record.Step(RemoveFeatureSteps.Worktree);
            // A row an older version left in Removing has only its error text.
            var message = removed ? DescribeBranchProblem(record) : step?.Message ?? row.LastError;
            if (step is null && string.IsNullOrWhiteSpace(message))
                continue;
            if (removed && step is null)
                continue;

            pending.Add(new RemoveFeaturePendingRepository(
                row.WorkspaceRepositoryId,
                row.WorkspaceRepository?.Repository?.RepositoryName ?? $"repo-{row.WorkspaceRepositoryId}",
                removed,
                step?.ReasonCode,
                message,
                step?.RequiredAuthorization));
        }

        return new RemoveFeatureSummary
        {
            Success = true,
            FeatureName = info.FeatureName ?? "",
            RepositoryCount = live.Count,
            AlreadyRemovedCount = rows.Count - live.Count,
            FeatureBranchCount = rows.Count(r => !r.IsDetached),
            RecordedPushedBranchCount = rows.Count(r => !r.IsDetached && pushedWrIds.Contains(r.WorkspaceRepositoryId)),
            RecordedChangedRepositoryCount = live.Count(r => changedWrIds.Contains(r.WorkspaceRepositoryId)),
            RecordedPullRequestCount = pullRequestsMerged.Count,
            RecordedMergedPullRequestCount = pullRequestsMerged.Count(merged => merged),
            Pending = pending,
        };
    }

    public async Task<OperationResult> RemoveFeatureAsync(
        WorkspaceFeatureContextId featureContextId,
        RemoveFeatureOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var info = await contextResolver.GetRequiredAsync(featureContextId, cancellationToken: cancellationToken);
        if (info.IsSpecialWorkspace)
            return OperationResult.Fail("Cannot remove the special Workspace context.");

        var startedAt = logger.FeatureOperationStarted(
            "Remove", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName);
        try
        {
            // Nothing may scan or watch this context's worktrees while they are deleted. The pause lasts until the
            // Feature's rows are gone too, because its end asks for an audit of the context. It ends in every case
            // (success, failure, cancellation), so monitoring always resumes. Remove pauses only this context.
            using var monitoringPause = gitChangesMonitoringPause.Pause(info.WorkspaceId, featureContextId.Value);

            // The whole removal, including dropping the Feature's rows, takes no Workspace lock and does not
            // synchronize the Workspace. FeatureRemovalQueue has reserved this context, waited for the work that ran in
            // it and for a free slot; the reservation keeps every new start out until this returns.
            var run = await RunRemovalAsync(featureContextId, info, options, progress, cancellationToken);
            var outcome = run.Incomplete
                ?? await FinalizeFeatureRemovalAsync(featureContextId, info, run, cancellationToken);
            logger.FeatureOperationFinished(
                "Remove", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName, startedAt,
                outcome.Success ? "Succeeded" : outcome.Outcome?.Status.ToString() ?? "Failed", outcome.Error);
            return outcome;
        }
        catch (OperationCanceledException)
        {
            logger.FeatureOperationFinished(
                "Remove", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName, startedAt, "Cancelled");
            throw;
        }
    }

    /// <summary>
    /// Removes the worktrees and branches. Deliberately takes no Workspace operation lock: a removal running in the
    /// background must never stop Sync or any other operation of the rest of the Workspace from starting. Work in this
    /// Feature is kept out by the queue's reservation (<see cref="IWorkspaceOperationLock.TryBeginClosing"/>). It does not analyze the Feature first:
    /// reviewed details (<see cref="RemoveFeatureOptions.AnalyzedPlan"/>) are only the evidence a discard, an unlock
    /// or a forced branch delete was authorized for, repository by repository.
    /// </summary>
    private async Task<RemovalRun> RunRemovalAsync(
        WorkspaceFeatureContextId featureContextId,
        WorkspaceFeatureContextInfo info,
        RemoveFeatureOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var operationId = OperationOutcome.NewOperationId();
        try
        {
            var plan = options.AnalyzedPlan is { Success: true } reviewed ? reviewed : null;
            return await RemoveFeatureCoreAsync(featureContextId, info, options, plan, operationId, progress, cancellationToken);
        }
        // The token is the stop of the App: then the rows stay Removing, and the next start asks for another Remove.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Feature Remove threw. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", info.WorkspaceId, info.FeatureName);
            await StoreStoppedRemovalAsync(featureContextId, ex.Message);
            return RemovalRun.Failed(OperationResult.Fail(ex.Message) with
            {
                Outcome = new OperationOutcome(operationId, RemoveFeatureSteps.OperationName, info.WorkspaceId, featureContextId.Value, [])
                {
                    ContextName = info.FeatureName,
                    OverallStatus = OperationOutcomeStatus.Unknown,
                    OverallReasonCode = OperationReasonCodes.Error,
                    Message = ex.Message,
                },
            });
        }
    }

    private async Task<RemovalRun> RemoveFeatureCoreAsync(
        WorkspaceFeatureContextId featureContextId,
        WorkspaceFeatureContextInfo info,
        RemoveFeatureOptions options,
        RemoveFeaturePlan? plan,
        string operationId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var planByWrId = plan?.Repositories.ToDictionary(r => r.WorkspaceRepositoryId) ?? [];

        var specialContextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(info.WorkspaceId, cancellationToken);

        List<WorkspaceFeatureRepository> rows;
        Dictionary<int, WorkspaceRepositoryLink> linkByWrId;
        Dictionary<int, bool?> recordedUpstreamByWrId;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var feature = await db.WorkspaceFeatures
                .FirstAsync(f => f.WorkspaceFeatureId == info.WorkspaceFeatureId, cancellationToken);
            var tracked = await db.WorkspaceFeatureRepositories
                .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
                .OrderBy(r => r.WorkspaceFeatureRepositoryId)
                .ToListAsync(cancellationToken);

            // Rows an earlier removal already removed stay Removed: their worktree is never asked for again. Only
            // the rows that are still there move to Removing.
            feature.LifecycleState = WorkspaceFeatureLifecycleState.Removing;
            feature.UpdatedAt = DateTime.UtcNow;
            foreach (var row in tracked.Where(r => r.State != WorkspaceFeatureRepositoryState.Removed))
            {
                // Stored with the state, so a removal after an App stop still knows it.
                row.RemovalOutcomeJson = FeatureRepositoryRemovalRecord.Parse(row.RemovalOutcomeJson).Begin(row.State).ToJson();
                row.State = WorkspaceFeatureRepositoryState.Removing;
            }

            await db.SaveChangesAsync(cancellationToken);

            var wrIds = tracked.Select(r => r.WorkspaceRepositoryId).ToList();
            linkByWrId = await db.WorkspaceRepositories
                .AsNoTracking()
                .Include(l => l.Repository)!.ThenInclude(r => r!.Connector)
                .Where(l => wrIds.Contains(l.WorkspaceRepositoryId))
                .ToDictionaryAsync(l => l.WorkspaceRepositoryId, cancellationToken);
            recordedUpstreamByWrId = await db.WorkspaceRepositoryContextStates
                .AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == featureContextId.Value)
                .ToDictionaryAsync(s => s.WorkspaceRepositoryId, s => s.BranchHasUpstream, cancellationToken);
            rows = tracked;
        }

        var records = new ConcurrentDictionary<int, FeatureRepositoryRemovalRecord>(
            rows.ToDictionary(r => r.WorkspaceRepositoryId, r => FeatureRepositoryRemovalRecord.Parse(r.RemovalOutcomeJson)));
        var removedWrIds = new ConcurrentDictionary<int, byte>(
            rows.Where(r => r.State == WorkspaceFeatureRepositoryState.Removed).ToDictionary(r => r.WorkspaceRepositoryId, _ => (byte)0));
        var worktreeRows = rows.Where(r => !removedWrIds.ContainsKey(r.WorkspaceRepositoryId)).ToList();
        // Removed earlier, with a branch step that did not come to an end: only that step runs again.
        var branchOnlyRows = rows
            .Where(r => removedWrIds.ContainsKey(r.WorkspaceRepositoryId) && HasUnresolvedBranchStep(r, records[r.WorkspaceRepositoryId]))
            .ToList();

        // Before any worktree goes: CodeGraph's index (and a build still running) must not hold the Feature root.
        if (worktreeRows.Count > 0)
            await UninitializeCodeGraphAsync(info.WorkspaceId, featureContextId, progress, cancellationToken);

        var paths = await ResolveRemovalPathsAsync(featureContextId, specialContextId, cancellationToken);
        var context = new RemovalContext(
            featureContextId, specialContextId, info, options, plan, planByWrId, linkByWrId, recordedUpstreamByWrId, paths, records, removedWrIds, rows);

        // The Workspace-role root worktree is removed last, alone, and only when every Source worktree is gone
        // (git worktree remove on a root that still holds Source worktrees would fail or need --force).
        var rootRow = rows.SingleOrDefault(r =>
            linkByWrId.TryGetValue(r.WorkspaceRepositoryId, out var rootLink) && rootLink.Role == WorkspaceRepositoryRole.Workspace);
        var sourceWorktreeRows = worktreeRows.Where(r => r != rootRow).ToList();

        var completed = 0;
        var total = worktreeRows.Count;
        using (var gate = new SemaphoreSlim(MaxParallel))
        {
            async Task RunRowAsync(WorkspaceFeatureRepository row, bool removeWorktree)
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    if (removeWorktree && !await RemoveWorktreeStepAsync(context, row, ReferenceEquals(row, rootRow), cancellationToken))
                        return;
                    await RunBranchStepsAsync(context, row, cancellationToken);
                }
                finally
                {
                    if (removeWorktree)
                    {
                        var done = Interlocked.Increment(ref completed);
                        progress.Report($"Removed feature from {done} of {total} repositories", done, total);
                    }

                    gate.Release();
                }
            }

            // Independent repositories run side by side; one that is blocked does not hold back the others.
            await Task.WhenAll(
                sourceWorktreeRows.Select(r => RunRowAsync(r, removeWorktree: true))
                    .Concat(branchOnlyRows.Select(r => RunRowAsync(r, removeWorktree: false))));

            if (rootRow != null && worktreeRows.Contains(rootRow))
            {
                var sourcesLeft = rows.Count(r => r != rootRow && !removedWrIds.ContainsKey(r.WorkspaceRepositoryId));
                if (sourcesLeft == 0)
                {
                    if (await FindFolderThatKeepsTheRootAsync(
                            rows.Where(r => r != rootRow).ToList(), context.RepositoryName, CheckAndRunRemoveAgain, specialContextId, cancellationToken) is { } kept)
                    {
                        logger.FeatureRepositoryFailed("Remove", info.WorkspaceId, info.FeatureName, context.RepositoryName(rootRow), kept.Message ?? kept.ReasonCode);
                        await StoreStepAsync(context, rootRow, kept, lastError: kept.Message, cancellationToken);
                        progress.Report($"Removed feature from {Interlocked.Increment(ref completed)} of {total} repositories", completed, total);
                    }
                    else
                    {
                        await RunRowAsync(rootRow, removeWorktree: true);
                    }
                }
                else
                {
                    await StoreStepAsync(
                        context, rootRow,
                        OperationStepOutcome.Blocked(
                            RemoveFeatureSteps.Worktree, OperationReasonCodes.WaitingForOtherTargets,
                            sourcesLeft == 1
                                ? "Kept until the 1 repository inside it is removed."
                                : $"Kept until the {sourcesLeft} repositories inside it are removed."),
                        lastError: RootKeptMessage, cancellationToken);
                    progress.Report($"Removed feature from {Interlocked.Increment(ref completed)} of {total} repositories", completed, total);
                }
            }
        }

        // A branch git kept as "not merged" may still be the commit a merged pull request merged (squash and rebase
        // merges are not ancestors of the default branch). Looked up now, and only for the repositories that need it.
        await DeleteBranchesCoveredByMergedPullRequestsAsync(context, rows, cancellationToken);

        var allWorktreesRemoved = rows.All(r => removedWrIds.ContainsKey(r.WorkspaceRepositoryId));
        var unresolvedBranches = rows
            .Where(r => removedWrIds.ContainsKey(r.WorkspaceRepositoryId) && HasUnresolvedBranchStep(r, records[r.WorkspaceRepositoryId]))
            .ToList();

        // Every worktree is unregistered. Anything still on disk (a file or folder some program has open) is deleted
        // here if it has let go, or marked pending deletion for the background cleanup; Remove itself never waits on
        // it. Always asked, also without reported leftovers: the Worker deletes the Feature root only when it is
        // empty, so a file outside every worktree (codegraph.json, .codegraph) would leave the folder behind and
        // block the next Create of the same name. The Worker's cleaner re-checks the folder and refuses anything
        // that is not this Feature's folder under the managed root.
        // It is told only which removals it confirmed in this run: files can have been written since an earlier one, and
        // what that one left behind carries the Worker's own marker.
        string? pendingDeletionFolder = null;
        KeptFeatureFolder? keptFolder = null;
        if (allWorktreesRemoved)
        {
            (pendingDeletionFolder, keptFolder) = await CleanupFeatureFolderForNameAsync(
                info.WorkspaceId, info.FeatureName, onlyIfMarked: false, cancellationToken,
                removedWorktreePaths: worktreeRows.Where(r => removedWrIds.ContainsKey(r.WorkspaceRepositoryId)).Select(r => r.WorktreePath).ToList(),
                isFeatureGone: unresolvedBranches.Count == 0,
                nextStep: unresolvedBranches.Count == 0 ? null : ThenRemoveAgain);
        }

        var report = rows
            .Where(r => removedWrIds.ContainsKey(r.WorkspaceRepositoryId))
            .Select(r => BuildReport(r, linkByWrId, records[r.WorkspaceRepositoryId]))
            .ToList();
        var outcome = BuildOutcome(operationId, info, featureContextId, rows, linkByWrId, records);

        if (allWorktreesRemoved && unresolvedBranches.Count == 0)
            return new RemovalRun(null, report, pendingDeletionFolder, specialContextId, outcome) { KeptFolder = keptFolder };

        var summary = DescribeIncompleteRemoval(rows, linkByWrId, records, removedWrIds.Count, rootRow);
        if (keptFolder is not null)
            summary = $"{summary} {keptFolder.Message}";
        // The Feature still owns worktrees or branches that were asked to go: keep everything for a retry.
        await StoreStoppedRemovalAsync(featureContextId, summary);

        return RemovalRun.Failed(OperationResult.Fail(summary) with
        {
            RemoveFeatureReport = report,
            RemoveFeaturePendingDeletionFolder = pendingDeletionFolder,
            Outcome = outcome,
        });
    }

    /// <summary>
    /// A removal that came to a stop: the Feature can be used again, and each repository whose worktree is still there is
    /// what it was before the removal. One whose folder is no worktree any more stays as the removal left it, and one that
    /// nobody knows about needs repair (<see cref="FeatureRepositoryRemovalRecord.StateAfterStop"/>). Nothing is stored when the
    /// removal had not begun, or when its Feature is gone. Not cancelled: the removal is over.
    /// </summary>
    private async Task StoreStoppedRemovalAsync(WorkspaceFeatureContextId featureContextId, string reason)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        var feature = await db.WorkspaceFeatureContexts
            .Where(c => c.WorkspaceFeatureContextId == featureContextId.Value)
            .Select(c => c.WorkspaceFeature)
            .FirstOrDefaultAsync(CancellationToken.None);
        if (feature is not { LifecycleState: WorkspaceFeatureLifecycleState.Removing })
            return;

        feature.LifecycleState = WorkspaceFeatureLifecycleState.NeedsRepair;
        feature.LastError = reason;
        feature.UpdatedAt = DateTime.UtcNow;
        var rows = await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value && r.State == WorkspaceFeatureRepositoryState.Removing)
            .ToListAsync(CancellationToken.None);
        foreach (var row in rows)
            row.State = FeatureRepositoryRemovalRecord.Parse(row.RemovalOutcomeJson).StateAfterStop();

        await db.SaveChangesAsync(CancellationToken.None);
    }

    // ---------------------------------------------------------------- the worktree step

    /// <summary>
    /// Removes one worktree without force, unless the reviewed details showed this repository as changed and the
    /// user authorized the discard. Returns true when the worktree is gone. The outcome is stored on the row.
    /// </summary>
    private async Task<bool> RemoveWorktreeStepAsync(
        RemovalContext context,
        WorkspaceFeatureRepository row,
        bool isRootRow,
        CancellationToken cancellationToken)
    {
        var repoName = context.RepositoryName(row);
        var planRow = context.PlanByWrId.GetValueOrDefault(row.WorkspaceRepositoryId);

        // Force and unlock are consents for what the user saw: only a repository the reviewed details listed as
        // changed (or locked) gets them, and a forced removal is bound to the commit (review 2026-11-10, finding 18) and to
        // the uncommitted changes that were reviewed: work this removal waited for, or another program, can have added
        // some. Changes the review could not read are never discarded. AllowForceDeleteLocalBranches does not imply
        // discard permission.
        var force = context.Options.AllowDiscardUncommitted
            && RemovePlanShowedUncommittedWork(planRow)
            && planRow!.CanDiscard;
        var unlock = context.Options.AllowUnlockWorktrees && planRow?.IsLocked == true;

        if (workerBridge.GetUnavailableReason() is { } unavailable)
        {
            await StoreStepAsync(
                context, row,
                OperationStepOutcome.Blocked(RemoveFeatureSteps.Worktree, OperationReasonCodes.WorkerUnavailable, unavailable),
                lastError: unavailable, cancellationToken);
            return false;
        }

        var mainPath = await pathResolver.GetRepositoryPathAsync(context.SpecialContextId, row.WorkspaceRepositoryId, cancellationToken);
        // Before the command: when its end is never heard, the row says so.
        context.Records[row.WorkspaceRepositoryId] = context.Records[row.WorkspaceRepositoryId] with { IsWorktreeInDoubt = true };
        await PersistRowAsync(row, context.Records[row.WorkspaceRepositoryId], state: null, row.LastError, cancellationToken);
        // Force needs both values: a consent is for one commit with one set of changes.
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.RemoveGitWorktree,
            new
            {
                mainRepositoryPath = mainPath,
                worktreePath = row.WorktreePath,
                force,
                expectedHeadSha = force ? planRow?.HeadCommit : null,
                expectedWorkingTreeFingerprint = force ? planRow?.WorkingTreeFingerprint : null,
                featureRootPath = context.Paths.FeatureRootPath,
                featureStorageRoot = context.Paths.FeatureStorageRoot,
                unlock,
                repositoryFolderPaths = isRootRow ? RepositoryFoldersIn(row, context.Rows) : null,
            },
            cancellationToken);
        var result = response.Data is null ? null : WorkerResponseJson.DeserializeWorkerResponse<RemoveGitWorktreeResult>(response.Data);

        if (!response.Success && result is null)
        {
            // No answer from the command (a timeout, a dropped connection): git may or may not have run. Ask what is
            // true now instead of assuming either, and never run the removal a second time to find out. "Not listed" may
            // have been true before the command, and then the folder can hold work: only the Worker can tell.
            var left = await FindWhatIsLeftAsync(mainPath, row.WorktreePath, cancellationToken);
            logger.LogWarning(
                "RemoveGitWorktree gave no answer for {Path}: {Error}. Found={Left} Repository={Repository} FeatureName={FeatureName}",
                row.WorktreePath, FeatureOperationLog.Redact(response.Error), left, repoName, context.Info.FeatureName);
            if (left != WorktreeLeft.Nothing)
            {
                var cause = string.IsNullOrWhiteSpace(response.Error) ? "The Worker did not answer." : response.Error.Trim();
                var facts = OperationFactGroups.WorktreeRegistration | OperationFactGroups.WorkingTree;
                var step = left switch
                {
                    WorktreeLeft.Worktree => OperationStepOutcome.Failed(RemoveFeatureSteps.Worktree, cause),
                    WorktreeLeft.UnknownContent => OperationStepOutcome.Blocked(
                        RemoveFeatureSteps.Worktree, OperationReasonCodes.DisconnectedFolder, UnregisteredFolderMessage) with { Observed = facts },
                    _ => OperationStepOutcome.Unknown(
                        RemoveFeatureSteps.Worktree, $"{cause} Whether the folder was removed could not be checked.", facts),
                };
                await StoreStepAsync(context, row, step, lastError: step.Message, cancellationToken,
                    isWorktreeGone: left switch { WorktreeLeft.UnknownContent => true, WorktreeLeft.Worktree => false, _ => null });
                return false;
            }

            response = new WorkerCommandResponse(true, null, null);
        }

        if (!response.Success)
        {
            var refusal = MapWorktreeRefusal(result, response.Error, repoName, row.WorktreePath, planRow);
            logger.FeatureRepositoryFailed("Remove", context.Info.WorkspaceId, context.Info.FeatureName, repoName, refusal.Message ?? refusal.ReasonCode);
            await StoreStepAsync(
                context, row, refusal, lastError: refusal.Message, cancellationToken,
                // Files that are left after a refusal: the folder is not a worktree any more, whatever is in it.
                isWorktreeGone: result?.ResidueRemaining == true || refusal.ReasonCode == OperationReasonCodes.DisconnectedFolder);
            return false;
        }

        // The worktree is unregistered now, whatever happens to its branch or leftover files below. Stored at once
        // with the row's own short-lived context, so a crash before the Feature is finished keeps it removed.
        // When the worktree was not on its Feature branch, the report names the branch that is still there (or a
        // detached commit), so it never only says "removed". From the reviewed details, else from the inventory the
        // Worker read right before it removed the worktree.
        var keptBranchName = planRow is { IsOffFeatureBranch: true }
            ? planRow.CheckedOutBranch ?? "(detached commit)"
            : planRow is null && !row.IsDetached && result is { HeadSha.Length: > 0 }
                && !string.Equals(result.Branch, context.Info.FeatureName, StringComparison.Ordinal)
                ? result.Branch ?? "(detached commit)"
                : null;
        var record = context.Records[row.WorkspaceRepositoryId] with
        {
            IsWorktreeGone = false,
            IsWorktreeInDoubt = false,
            KeptBranchName = keptBranchName,
            ResidueRemaining = result?.ResidueRemaining ?? false,
            ResidueFileCount = result?.ResidueFileCount ?? 0,
            ResidueSampleFiles = result?.ResidueSampleFiles,
            ResidueMessage = result?.ResidueMessage,
        };
        record = record.With(result is { AlreadyRemoved: true }
            ? OperationStepOutcome.NoOp(RemoveFeatureSteps.Worktree, "The folder was already removed.", OperationFactGroups.WorktreeRegistration)
            : OperationStepOutcome.Succeeded(RemoveFeatureSteps.Worktree, observed: OperationFactGroups.WorktreeRegistration));
        if (record.ResidueRemaining)
        {
            // Not a failure: the folder is marked for deletion and cleaned up later.
            record = record.With(new OperationStepOutcome(
                RemoveFeatureSteps.Residue, OperationOutcomeStatus.Skipped, OperationReasonCodes.PathInUse, record.ResidueMessage));
        }

        context.Records[row.WorkspaceRepositoryId] = record;
        context.RemovedWrIds[row.WorkspaceRepositoryId] = 0;
        await PersistRowAsync(row, record, WorkspaceFeatureRepositoryState.Removed, lastError: null, cancellationToken);
        logger.FeatureRepositoryDone("Remove", context.Info.WorkspaceId, context.Info.FeatureName, repoName, "WorktreeRemoved");
        return true;
    }

    /// <summary>
    /// Turns the Worker's refusal into a step outcome. The kinds that say work is at stake come from the Worker's
    /// evidence (its error code), never from message text; each of them keeps the worktree.
    /// </summary>
    private static OperationStepOutcome MapWorktreeRefusal(
        RemoveGitWorktreeResult? refusal, string? responseError, string repoName, string? worktreePath, RemoveFeatureRepositoryPlan? reviewed)
    {
        var detail = FirstNonBlank(refusal?.ErrorMessage, responseError) ?? $"Failed to remove worktree {worktreePath}.";
        const string step = RemoveFeatureSteps.Worktree;
        var observed = OperationFactGroups.WorktreeRegistration | OperationFactGroups.WorkingTree;
        // The Worker classifies these as a plain refusal; only the code tells them apart. The folder is not lost, only out of
        // reach, so git's entry stays for it and no consent is asked.
        if (refusal?.ErrorCode is OperationReasonCodes.WorktreeMoved or OperationReasonCodes.DriveNotConnected or OperationReasonCodes.WorktreeUnreadable)
            return OperationStepOutcome.Blocked(step, refusal.ErrorCode, WithNextStep(detail, ThenRemoveAgain)) with { Observed = OperationFactGroups.WorktreeRegistration };

        return refusal?.FailureKind switch
        {
            "UncommittedChanges" => OperationStepOutcome.Blocked(
                step, OperationReasonCodes.UncommittedChanges,
                // Reviewed and shown clean: the changes are newer than the review. Reviewed and not readable: never discarded.
                reviewed is { DiscardUnavailableReason: { } unreadable } ? $"{unreadable.TrimEnd('.')}, so the folder was kept."
                    : reviewed is not null ? string.IsNullOrWhiteSpace(repoName) ? ChangedSinceCheckMessage : $"{repoName}: {ChangedSinceCheckMessage}"
                    : "It has uncommitted changes, so the folder was kept. Commit them, or review the details to discard them.",
                OperationAuthorizations.DiscardUncommittedChanges) with { Observed = observed },
            "WorktreeLocked" => OperationStepOutcome.Blocked(
                step, OperationReasonCodes.WorktreeLocked, $"{detail.TrimEnd('.')}. Unlock it, or review the details to unlock it here.",
                OperationAuthorizations.UnlockWorktree) with { Observed = OperationFactGroups.WorktreeRegistration },
            "OperationInProgress" => OperationStepOutcome.Blocked(
                step, OperationReasonCodes.OperationInProgress, WithNextStep(detail, ThenRemoveAgain), OperationAuthorizations.DiscardUncommittedChanges) with { Observed = observed },
            "UnpreservedCommits" => OperationStepOutcome.Blocked(step, OperationReasonCodes.UnpreservedCommits, WithNextStep(detail, ThenRemoveAgain)) with { Observed = observed },
            "NestedRepository" => OperationStepOutcome.Blocked(step, OperationReasonCodes.NestedRepository, WithNextStep(detail, ThenRemoveAgain)) with { Observed = observed },
            "DisconnectedFolder" => OperationStepOutcome.Blocked(step, OperationReasonCodes.DisconnectedFolder, WithNextStep(detail, ThenRemoveAgain)) with { Observed = observed },
            "ChangedSinceReview" => OperationStepOutcome.Blocked(step, OperationReasonCodes.ChangedSinceReview, ReviewThenRemoveAgain(detail)) with { Observed = observed },
            "PathInUse" => OperationStepOutcome.Failed(step, detail, OperationReasonCodes.PathInUse),
            "AccessDenied" => OperationStepOutcome.Failed(step, detail, OperationReasonCodes.AccessDenied),
            _ => OperationStepOutcome.Failed(step, detail),
        };
    }

    /// <summary>
    /// The refusals after which a person has to do something in the folder. The Worker says what; it does not know whether
    /// Remove or Roll back asked, so the step after it comes from here.
    /// </summary>
    private static bool NeedsWorkInTheFolder(string? errorCode) => errorCode is
        OperationReasonCodes.NestedRepository or OperationReasonCodes.OperationInProgress or OperationReasonCodes.UnpreservedCommits
        or OperationReasonCodes.ChangedSinceReview or OperationReasonCodes.DisconnectedFolder
        or OperationReasonCodes.WorktreeMoved or OperationReasonCodes.DriveNotConnected or OperationReasonCodes.WorktreeUnreadable;

    private static string WithNextStep(string workerMessage, string nextStep) => $"{workerMessage.Trim().TrimEnd('.')}. {nextStep}";

    /// <summary>The Worker's text for changes can end with the first half of the step already.</summary>
    private static string ReviewThenRemoveAgain(string workerMessage)
    {
        const string review = "Review the details.";
        var reason = workerMessage.Trim();
        return WithNextStep(reason.EndsWith(review, StringComparison.Ordinal) ? reason[..^review.Length] : reason, "Review the details, then remove the Feature again.");
    }

    /// <summary>What there is at the path of a worktree that was, or may have been, removed.</summary>
    private enum WorktreeLeft
    {
        /// <summary>No folder, or one that may be deleted: a leftover of GrayMoon's own removal, or without files.</summary>
        Nothing,
        Worktree,
        /// <summary>A folder git does not know, with files nobody can account for.</summary>
        UnknownContent,
        NotKnown,
    }

    /// <summary>
    /// The Worker says "being removed right now" while its own removal of the folder still runs, which ends soon and cannot be
    /// waited for from here. Asked again after these pauses; then it counts as not known, and the next Remove asks again.
    /// </summary>
    private static readonly TimeSpan[] BeingRemovedPauses =
        [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    /// <summary>One read of one path; it changes nothing.</summary>
    private async Task<WorktreeLeft> FindWhatIsLeftAsync(string? mainRepositoryPath, string worktreePath, CancellationToken cancellationToken)
    {
        for (var asked = 0; ; asked++)
        {
            InspectWorktreeWorkerResponse? found;
            try
            {
                var response = await workerBridge.SendCommandAsync(
                    WorkerHubMethods.InspectWorktree, new { mainRepositoryPath, worktreePath }, cancellationToken);
                found = response.Success && response.Data is not null
                    ? WorkerResponseJson.DeserializeWorkerResponse<InspectWorktreeWorkerResponse>(response.Data)
                    : null;
                if (found is null)
                    logger.LogWarning("InspectWorktree gave no answer for {Path}: {Error}", worktreePath, FeatureOperationLog.Redact(response.Error));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "InspectWorktree failed for {Path}", worktreePath);
                return WorktreeLeft.NotKnown;
            }

            switch (found)
            {
                case { IsRegistered: true }:
                    return WorktreeLeft.Worktree;
                // Without a folder an error says that git could not be asked, not that the worktree is gone.
                case { IsRegistered: false, Exists: false, Error: null or "" }:
                case { IsUnregisteredFolder: true, IsRemovalLeftover: true }:
                    return WorktreeLeft.Nothing;
                case { IsUnregisteredFolder: true, IsRemovalLeftover: false }:
                    return WorktreeLeft.UnknownContent;
                case { IsUnregisteredFolder: true } when asked < BeingRemovedPauses.Length:
                    await Task.Delay(BeingRemovedPauses[asked], cancellationToken);
                    continue;
                default:
                    return WorktreeLeft.NotKnown;
            }
        }
    }

    /// <summary>
    /// Asked directly before the worktree of the Workspace repository goes, about every repository folder in it. Those worktrees
    /// were removed, in this run or an earlier one, and a person or a program can have written files there since. git deletes
    /// ignored folders together with a worktree, and the repository folders are ignored there, so such a folder keeps the
    /// root. Null when none does; otherwise why, naming the repositories. <paramref name="whatToDo"/> ends the text for files
    /// nobody knows.
    /// </summary>
    private async Task<OperationStepOutcome?> FindFolderThatKeepsTheRootAsync(
        IReadOnlyList<WorkspaceFeatureRepository> removed,
        Func<WorkspaceFeatureRepository, string> nameOf,
        string whatToDo,
        WorkspaceFeatureContextId specialContextId,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(MaxParallel);
        var found = await Task.WhenAll(removed.Select(async row =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var mainPath = await pathResolver.GetRepositoryPathAsync(specialContextId, row.WorkspaceRepositoryId, cancellationToken);
                return (Name: nameOf(row), Left: await FindWhatIsLeftAsync(mainPath, row.WorktreePath, cancellationToken));
            }
            finally
            {
                gate.Release();
            }
        }));

        string? Names(WorktreeLeft left) =>
            string.Join(", ", found.Where(f => f.Left == left).Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase)) is { Length: > 0 } names ? names : null;

        const string step = RemoveFeatureSteps.Worktree;
        if (Names(WorktreeLeft.UnknownContent) is { } unknown)
            return OperationStepOutcome.Blocked(step, OperationReasonCodes.DisconnectedFolder, $"Kept because of {unknown}: {UnregisteredFolderKept}{whatToDo}");
        if (Names(WorktreeLeft.Worktree) is { } again)
        {
            return OperationStepOutcome.Blocked(
                step, OperationReasonCodes.PrerequisiteNotMet,
                $"Kept because of {again}: Its folder is a worktree again. Check it for work you want to keep, then remove that worktree yourself and try again.");
        }

        return Names(WorktreeLeft.NotKnown) is { } notKnown
            ? OperationStepOutcome.Unknown(
                step, $"Kept because of {notKnown}: Whether its folder holds files could not be checked. Try again.", OperationFactGroups.WorkingTree)
            : null;
    }

    /// <summary>
    /// The folders of the other repositories inside the worktree of the Workspace repository. The Worker looks at them once more
    /// directly before git deletes that worktree, because files can be written after <see cref="FindFolderThatKeepsTheRootAsync"/>
    /// asked. A worktree somewhere else does not go with the root, and the Worker refuses its path.
    /// Without a .gitignore for them git reports these folders as repositories in the root. They are removed before it, so they are
    /// no change of it: every inspection names them too, and the Worker leaves them out of its list and its fingerprint.
    /// </summary>
    private static List<string> RepositoryFoldersIn(WorkspaceFeatureRepository root, IReadOnlyList<WorkspaceFeatureRepository> rows)
    {
        var comparison = WorkerPath.IsPosix(root.WorktreePath) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var parent = WorkerPath.Normalize(root.WorktreePath);
        return rows
            .Where(r => r != root && WorkerPath.Normalize(r.WorktreePath) is var path
                && path.StartsWith(parent, comparison) && path.Length > parent.Length && path[parent.Length] is '\\' or '/')
            .Select(r => r.WorktreePath)
            .ToList();
    }

    // ---------------------------------------------------------------- the branch steps

    /// <summary>A row whose worktree is gone and whose branch work was asked for and did not come to an end.</summary>
    private static bool HasUnresolvedBranchStep(WorkspaceFeatureRepository row, FeatureRepositoryRemovalRecord record)
    {
        if (row.IsDetached)
            return false;
        return record.Steps.Any(s =>
            s.Step is RemoveFeatureSteps.LocalBranch or RemoveFeatureSteps.RemoteBranch
            && s.Status is OperationOutcomeStatus.Failed or OperationOutcomeStatus.Unknown or OperationOutcomeStatus.Cancelled);
    }

    /// <summary>
    /// After the worktree is gone: the local Feature branch, then the remote one. Branch deletion is its own
    /// decision, independent of the worktree: a kept branch never brings the worktree back, and a branch that could
    /// not be deleted is retried without touching anything else. A step that already came to an end is not run again.
    /// </summary>
    private async Task RunBranchStepsAsync(RemovalContext context, WorkspaceFeatureRepository row, CancellationToken cancellationToken)
    {
        var record = context.Records[row.WorkspaceRepositoryId];
        var repoName = context.RepositoryName(row);

        // Tag-pinned repositories and read only snapshots never got a Feature branch; a same-named branch is not ours.
        var branchName = row.IsDetached ? null : context.Info.FeatureName;
        if (string.IsNullOrWhiteSpace(branchName))
        {
            if (record.Step(RemoveFeatureSteps.LocalBranch) is null)
            {
                record = record
                    .With(OperationStepOutcome.Skipped(RemoveFeatureSteps.LocalBranch, OperationReasonCodes.NotApplicable))
                    .With(OperationStepOutcome.Skipped(RemoveFeatureSteps.RemoteBranch, OperationReasonCodes.NotApplicable));
                await StoreRecordAsync(context, row, record, cancellationToken);
            }

            return;
        }

        var canAddress = context.LinkByWrId.TryGetValue(row.WorkspaceRepositoryId, out var link)
            && !string.IsNullOrWhiteSpace(link.Repository?.RepositoryName)
            && !string.IsNullOrWhiteSpace(context.Paths.WorkspaceRoot)
            && !string.IsNullOrWhiteSpace(context.Paths.WorkspaceFolderName);
        var planRow = context.PlanByWrId.GetValueOrDefault(row.WorkspaceRepositoryId);

        bool? hasUpstreamNow = null;
        if (record.IsUnresolved(RemoveFeatureSteps.LocalBranch))
        {
            (record, hasUpstreamNow) = await RunLocalBranchStepAsync(context, row, record, branchName, repoName, canAddress, planRow, cancellationToken);
            await StoreRecordAsync(context, row, record, cancellationToken);
        }

        // A branch the person keeps is not read again; what the last push or scan recorded says whether it was pushed.
        if (!context.Options.DeleteLocalBranches && planRow?.FeatureBranchExists != false)
            hasUpstreamNow = context.RecordedUpstreamByWrId.GetValueOrDefault(row.WorkspaceRepositoryId);

        if (record.IsUnresolved(RemoveFeatureSteps.RemoteBranch))
        {
            record = await RunRemoteBranchStepAsync(context, row, record, branchName, repoName, canAddress ? link : null, planRow, hasUpstreamNow, cancellationToken);
            await StoreRecordAsync(context, row, record, cancellationToken);
        }
    }

    /// <summary>The local branch step, and whether the branch has an upstream as this step just read it; null when it did not.</summary>
    private async Task<(FeatureRepositoryRemovalRecord Record, bool? HasUpstreamNow)> RunLocalBranchStepAsync(
        RemovalContext context,
        WorkspaceFeatureRepository row,
        FeatureRepositoryRemovalRecord record,
        string branchName,
        string repoName,
        bool canAddress,
        RemoveFeatureRepositoryPlan? planRow,
        CancellationToken cancellationToken)
    {
        const string step = RemoveFeatureSteps.LocalBranch;
        if (!context.Options.DeleteLocalBranches)
            return (record.With(OperationStepOutcome.Skipped(step, OperationReasonCodes.NotRequested, "Local Feature branch kept (delete not selected).")), null);

        if (!canAddress)
        {
            // Never silently skipped: the repository's local branch may still exist.
            logger.LogWarning(
                "Could not resolve repository details to delete local Feature branch {Branch} for WorkspaceRepository {WorkspaceRepositoryId}.",
                branchName, row.WorkspaceRepositoryId);
            return (record.With(OperationStepOutcome.Failed(step, "Could not resolve repository details to delete the local branch.")), null);
        }

        // A forced delete needs evidence for this branch at this commit: the user authorized it for a repository the
        // reviewed details listed as having commits that are not merged, or a merged pull request merged exactly this
        // tip (squash and rebase merges are not ancestors of the default branch). It is leased on the reviewed tip.
        var authorized = context.Options.AllowForceDeleteLocalBranches
            && planRow is not null
            && planRow.NeedsForceDeleteAuthorization(context.Plan!.PullRequestStatusUnknown);
        var covered = planRow?.LocalBranchCoveredByMergedPullRequest == true && !context.Plan!.PullRequestStatusUnknown;
        var force = (authorized || covered) && !string.IsNullOrWhiteSpace(planRow?.FeatureBranchSha);

        var delete = await DeleteBranchAsync(
            context, repoName, branchName, isRemote: false, force, expectedSha: force ? planRow!.FeatureBranchSha : null, bearerToken: null, cancellationToken);
        record = record with
        {
            BranchSha = delete.Payload?.BranchSha ?? record.BranchSha ?? planRow?.FeatureBranchSha,
            BranchHasUpstream = delete.Payload?.HasUpstream ?? record.BranchHasUpstream ?? planRow?.FeatureBranchHasUpstream,
        };

        if (delete.Success)
        {
            await RemovePersistedBranchAsync(row.WorkspaceRepositoryId, branchName, isRemote: false, cancellationToken);
            return (record.With(OperationStepOutcome.Succeeded(step, observed: OperationFactGroups.LocalBranches)), delete.Payload?.HasUpstream);
        }

        logger.LogWarning(
            "Delete local Feature branch {Branch} was not done for {Repo}: {Kind} {Error}",
            branchName, repoName, delete.Payload?.FailureKind, FeatureOperationLog.Redact(delete.Error));
        record = record.With(delete.Payload?.FailureKind switch
        {
            "NotFound" => OperationStepOutcome.NoOp(step, "The local Feature branch was already gone.", OperationFactGroups.LocalBranches),
            "NotFullyMerged" => OperationStepOutcome.Blocked(
                step, OperationReasonCodes.UnmergedCommits,
                "The local branch has commits that are not in the default branch, so it was kept.",
                OperationAuthorizations.ForceDeleteLocalBranch, canRetry: false) with { Observed = OperationFactGroups.LocalBranches },
            "TipChanged" => OperationStepOutcome.Blocked(
                step, OperationReasonCodes.ChangedSinceReview, delete.Error, canRetry: false) with { Observed = OperationFactGroups.LocalBranches },
            "CheckedOut" => OperationStepOutcome.Blocked(step, OperationReasonCodes.PolicyExcluded, delete.Error, canRetry: false),
            // No answer from the command: the branch may or may not be gone. The retry asks git again, which is safe
            // for a non-force delete and leased for a forced one.
            null when delete.Payload is null => OperationStepOutcome.Unknown(
                step, delete.Error ?? "The Worker did not answer.", OperationFactGroups.LocalBranches),
            _ => OperationStepOutcome.Failed(step, delete.Error ?? "Local branch delete failed."),
        });
        return (record, delete.Payload?.HasUpstream);
    }

    private async Task<FeatureRepositoryRemovalRecord> RunRemoteBranchStepAsync(
        RemovalContext context,
        WorkspaceFeatureRepository row,
        FeatureRepositoryRemovalRecord record,
        string branchName,
        string repoName,
        WorkspaceRepositoryLink? link,
        RemoveFeatureRepositoryPlan? planRow,
        bool? hasUpstreamNow,
        CancellationToken cancellationToken)
    {
        const string step = RemoveFeatureSteps.RemoteBranch;

        // This remote branch was not there when the person looked, so they could neither keep nor delete it.
        if (planRow?.FeatureBranchHasUpstream == false && hasUpstreamNow == true)
        {
            return record.With(OperationStepOutcome.Blocked(
                step, OperationReasonCodes.ChangedSinceReview, PushedAfterReviewMessage, canRetry: false) with { Observed = OperationFactGroups.LocalBranches });
        }

        // Whether the branch was ever pushed: the reviewed details, else what the local delete read, else what
        // GrayMoon last recorded for this Feature. Not pushed means there is nothing to delete.
        var hasUpstream = planRow?.FeatureBranchHasUpstream
            ?? record.BranchHasUpstream
            ?? context.RecordedUpstreamByWrId.GetValueOrDefault(row.WorkspaceRepositoryId);
        var local = record.Step(RemoveFeatureSteps.LocalBranch);
        // The local delete also says whether the branch was pushed. Without its answer this step stays open for the retry.
        if (context.Options.DeleteRemoteBranches && planRow?.FeatureBranchHasUpstream is null && local is { Status: OperationOutcomeStatus.Unknown })
            return record;
        if (context.Options.DeleteRemoteBranches && hasUpstream is null && local is { Status: OperationOutcomeStatus.NoOp })
        {
            return record.With(OperationStepOutcome.Blocked(
                step, OperationReasonCodes.PrerequisiteNotMet,
                "The local branch was already gone, so whether it was pushed is not known. If there is a remote branch you no longer need, delete it yourself.",
                canRetry: false));
        }

        if (hasUpstream != true)
            return record.With(OperationStepOutcome.Skipped(step, OperationReasonCodes.NotApplicable));

        if (!context.Options.DeleteRemoteBranches)
            return record.With(OperationStepOutcome.Skipped(step, OperationReasonCodes.NotRequested, "Remote Feature branch kept (delete not selected)."));

        if (link is null)
        {
            logger.FeatureRepositoryFailed(
                "Remove", context.Info.WorkspaceId, context.Info.FeatureName, repoName, "Could not resolve repository details to delete the remote branch.");
            return record.With(OperationStepOutcome.Failed(step, "Could not resolve repository details to delete the remote branch."));
        }

        var defaultBranch = link.DefaultBranchName;
        if (!string.IsNullOrWhiteSpace(defaultBranch) && branchName.Equals(defaultBranch.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return record.With(OperationStepOutcome.Blocked(
                step, OperationReasonCodes.PolicyExcluded, "Refused to delete the repository default branch.", canRetry: false));
        }

        // Without reviewed details nobody saw what this branch holds. Its remote copy goes only when the local
        // branch was deleted as merged (git, or a merged pull request, vouched for the commits); a branch that was
        // kept keeps its remote copy too.
        if (planRow is null && local is not { Status: OperationOutcomeStatus.Succeeded })
        {
            return record.With(OperationStepOutcome.Blocked(
                step, OperationReasonCodes.UnmergedCommits,
                "The local branch was not deleted as merged, so its remote branch was kept. Delete it yourself if you no longer need it.",
                OperationAuthorizations.DeleteRemoteBranch, canRetry: false));
        }

        // The lease: the remote tip must be the commit this Feature's branch had.
        var expectedSha = FirstNonBlank(planRow?.FeatureBranchSha, record.BranchSha);
        if (string.IsNullOrWhiteSpace(expectedSha))
        {
            logger.FeatureRepositoryFailed(
                "Remove", context.Info.WorkspaceId, context.Info.FeatureName, repoName, "Could not confirm the Feature branch tip for a safe remote delete.");
            return record.With(OperationStepOutcome.Blocked(
                step, OperationReasonCodes.PrerequisiteNotMet,
                "Could not confirm the Feature branch tip for a safe remote delete.", canRetry: false));
        }

        var bearerToken = ConnectorHelpers.UnprotectToken(link.Repository?.Connector?.UserToken);
        var delete = await DeleteBranchAsync(context, repoName, branchName, isRemote: true, force: false, expectedSha, bearerToken, cancellationToken);
        if (delete.Success)
        {
            await RemovePersistedBranchAsync(row.WorkspaceRepositoryId, branchName, isRemote: true, cancellationToken);
            return record.With(delete.Payload?.AlreadyAbsent == true
                ? OperationStepOutcome.NoOp(step, "The remote branch was already gone.", OperationFactGroups.RemoteRefs)
                : OperationStepOutcome.Succeeded(step, observed: OperationFactGroups.RemoteRefs));
        }

        var error = string.IsNullOrWhiteSpace(delete.Error) ? "Remote branch delete failed." : delete.Error;
        logger.LogWarning(
            "Delete remote Feature branch {Branch} was not done for {Repo}: {Kind} {Error}",
            branchName, repoName, delete.Payload?.FailureKind, FeatureOperationLog.Redact(delete.Error));
        return record.With(delete.Payload?.FailureKind switch
        {
            "LeaseRefused" => OperationStepOutcome.Blocked(step, OperationReasonCodes.LeaseRefused, error, canRetry: false) with { Observed = OperationFactGroups.RemoteRefs },
            "Protected" => OperationStepOutcome.Blocked(step, OperationReasonCodes.PolicyExcluded, error, canRetry: false),
            null when delete.Payload is null => OperationStepOutcome.Unknown(step, error, OperationFactGroups.RemoteRefs),
            _ => OperationStepOutcome.Failed(step, error, OperationReasonCodes.RemoteUnavailable),
        });
    }

    /// <summary>
    /// For repositories whose local branch git kept as not merged, without reviewed details: one pull request
    /// refresh for exactly those repositories. A branch whose tip is the head of a merged pull request is deleted
    /// (leased on that tip), and then its remote copy. Everything else stays kept.
    /// </summary>
    private async Task DeleteBranchesCoveredByMergedPullRequestsAsync(
        RemovalContext context,
        IReadOnlyList<WorkspaceFeatureRepository> rows,
        CancellationToken cancellationToken)
    {
        if (!context.Options.DeleteLocalBranches)
            return;

        var candidates = rows
            .Where(r => !r.IsDetached
                && context.RemovedWrIds.ContainsKey(r.WorkspaceRepositoryId)
                && !context.PlanByWrId.ContainsKey(r.WorkspaceRepositoryId)
                && context.Records[r.WorkspaceRepositoryId] is { BranchSha: { Length: > 0 } } record
                && record.Step(RemoveFeatureSteps.LocalBranch) is { Status: OperationOutcomeStatus.Blocked, ReasonCode: OperationReasonCodes.UnmergedCommits }
                && context.LinkByWrId.ContainsKey(r.WorkspaceRepositoryId))
            .ToList();
        if (candidates.Count == 0)
            return;

        var branchByRepositoryId = candidates.ToDictionary(
            r => context.LinkByWrId[r.WorkspaceRepositoryId].RepositoryId, _ => context.Info.FeatureName);
        var mergedHeadShaByRepositoryId = new Dictionary<int, string?>();
        IReadOnlyDictionary<int, PullRequestRefreshOutcome> refreshed;
        try
        {
            refreshed = await workspacePullRequestService.RefreshContextPullRequestsAsync(
                context.Info.WorkspaceId, context.FeatureContextId.Value, branchByRepositoryId, force: false, cancellationToken,
                mergedHeadShaByRepositoryId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unknown is not merged: the branches stay kept, as git left them.
            logger.LogWarning(ex, "Pull request refresh failed while removing Feature {FeatureName}; branches that are not merged stay kept.", context.Info.FeatureName);
            return;
        }

        HashSet<int> mergedWrIds;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var wrIds = candidates.Select(r => r.WorkspaceRepositoryId).ToList();
            mergedWrIds = (await db.WorkspaceRepositoryContextPullRequests
                    .AsNoTracking()
                    .Where(p => p.WorkspaceFeatureContextId == context.FeatureContextId.Value
                        && wrIds.Contains(p.WorkspaceRepositoryId)
                        && p.MergedAt != null)
                    .Select(p => p.WorkspaceRepositoryId)
                    .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        using var gate = new SemaphoreSlim(MaxParallel);
        await Task.WhenAll(candidates.Select(async row =>
        {
            var repositoryId = context.LinkByWrId[row.WorkspaceRepositoryId].RepositoryId;
            var record = context.Records[row.WorkspaceRepositoryId];
            if (!mergedWrIds.Contains(row.WorkspaceRepositoryId)
                || refreshed.GetValueOrDefault(repositoryId) == PullRequestRefreshOutcome.Failed
                || !mergedHeadShaByRepositoryId.TryGetValue(repositoryId, out var mergedHead)
                || !string.Equals(mergedHead, record.BranchSha, StringComparison.OrdinalIgnoreCase))
                return;

            await gate.WaitAsync(cancellationToken);
            try
            {
                var repoName = context.RepositoryName(row);
                var delete = await DeleteBranchAsync(
                    context, repoName, context.Info.FeatureName!, isRemote: false, force: true, expectedSha: record.BranchSha, bearerToken: null, cancellationToken);
                if (!delete.Success)
                {
                    logger.LogWarning(
                        "Delete of local Feature branch {Branch} covered by a merged pull request was not done for {Repo}: {Error}",
                        context.Info.FeatureName, repoName, FeatureOperationLog.Redact(delete.Error));
                    return;
                }

                await RemovePersistedBranchAsync(row.WorkspaceRepositoryId, context.Info.FeatureName!, isRemote: false, cancellationToken);
                record = record
                    .With(OperationStepOutcome.Succeeded(
                        RemoveFeatureSteps.LocalBranch, "Deleted: a merged pull request merged this commit.", OperationFactGroups.LocalBranches | OperationFactGroups.PullRequest));
                // The remote copy was kept only because the local branch was; decide it again.
                record = record with { Steps = record.Steps.Where(s => s.Step != RemoveFeatureSteps.RemoteBranch).ToList() };
                context.Records[row.WorkspaceRepositoryId] = record;
                await StoreRecordAsync(context, row, record, cancellationToken);
                await RunBranchStepsAsync(context, row, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private async Task<(bool Success, string? Error, DeleteBranchWorkerResult? Payload)> DeleteBranchAsync(
        RemovalContext context,
        string repoName,
        string branchName,
        bool isRemote,
        bool force,
        string? expectedSha,
        string? bearerToken,
        CancellationToken cancellationToken)
    {
        var response = await workerBridge.SendCommandAsync(
            "DeleteBranch",
            new
            {
                workspaceName = context.Paths.WorkspaceFolderName,
                repositoryName = repoName,
                workspaceRepositoryName = context.Paths.WorkspaceRepositoryName,
                branchName,
                isRemote,
                force,
                bearerToken,
                expectedSha,
                workspaceRoot = context.Paths.WorkspaceRoot,
                // The branch row is removed by this removal. A hook here would queue a sync of the main checkout
                // for every repository, for state this removal did not change.
                skipHooks = true,
            },
            cancellationToken);
        var payload = response.Data is null
            ? null
            : WorkerResponseJson.DeserializeWorkerResponse<DeleteBranchWorkerResult>(response.Data);
        return (response.Success, FirstNonBlank(payload?.ErrorMessage, response.Error), payload);
    }

    // ---------------------------------------------------------------- storing and reporting

    private Task StoreRecordAsync(
        RemovalContext context, WorkspaceFeatureRepository row, FeatureRepositoryRemovalRecord record, CancellationToken cancellationToken)
    {
        context.Records[row.WorkspaceRepositoryId] = record;
        return PersistRowAsync(row, record, state: null, lastError: DescribeBranchProblem(record), cancellationToken);
    }

    /// <summary>Stores the outcome of a step that left the worktree in place: the row keeps its state and gets the reason.</summary>
    /// <param name="isWorktreeGone">Null when this step did not find out: what an earlier one found stays.</param>
    private Task StoreStepAsync(
        RemovalContext context, WorkspaceFeatureRepository row, OperationStepOutcome step, string? lastError, CancellationToken cancellationToken,
        bool? isWorktreeGone = null)
    {
        var record = context.Records[row.WorkspaceRepositoryId].With(step);
        if (isWorktreeGone is { } gone)
            record = record with { IsWorktreeGone = gone, IsWorktreeInDoubt = false };
        context.Records[row.WorkspaceRepositoryId] = record;
        return PersistRowAsync(row, record, state: null, lastError, cancellationToken);
    }

    /// <summary>
    /// Writes one row with its own short-lived context (rows are processed side by side, and a DbContext is not
    /// thread-safe). Uses no cancellation for the write itself once the step ran: what git did must be recorded.
    /// </summary>
    private async Task PersistRowAsync(
        WorkspaceFeatureRepository row,
        FeatureRepositoryRemovalRecord record,
        WorkspaceFeatureRepositoryState? state,
        string? lastError,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        await using var rowDb = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        var tracked = await rowDb.WorkspaceFeatureRepositories.FirstOrDefaultAsync(
            r => r.WorkspaceFeatureRepositoryId == row.WorkspaceFeatureRepositoryId, CancellationToken.None);
        if (tracked is null)
            return;

        if (state is { } newState)
            tracked.State = newState;
        tracked.LastError = string.IsNullOrWhiteSpace(lastError) ? null : Truncate(lastError.Trim(), 2000);
        tracked.RemovalOutcomeJson = record.ToJson();
        if (state != WorkspaceFeatureRepositoryState.Removed)
        {
            await rowDb.SaveChangesAsync(CancellationToken.None);
            return;
        }

        // The Feature can stay with its other repositories, so the history of this checkout does not wait for its end.
        await using var transaction = await rowDb.Database.BeginTransactionAsync(CancellationToken.None);
        await rowDb.SaveChangesAsync(CancellationToken.None);
        await BranchHistoryRows.DeleteAsync(
            rowDb,
            h => h.WorkspaceFeatureContextId == row.WorkspaceFeatureContextId && h.WorkspaceRepositoryId == row.WorkspaceRepositoryId,
            CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
    }

    /// <summary>The text a removed row shows while a branch step is not resolved; null when its branches are settled.</summary>
    private static string? DescribeBranchProblem(FeatureRepositoryRemovalRecord record)
    {
        if (!record.WorktreeRemoved)
            return record.Step(RemoveFeatureSteps.Worktree)?.Message;

        var problems = record.Steps
            .Where(s => s.Step is RemoveFeatureSteps.LocalBranch or RemoveFeatureSteps.RemoteBranch
                && s.Status is OperationOutcomeStatus.Failed or OperationOutcomeStatus.Unknown or OperationOutcomeStatus.Cancelled)
            .Select(s => $"{(s.Step == RemoveFeatureSteps.LocalBranch ? "Local" : "Remote")} branch was not deleted: {s.Message}".TrimEnd(':', ' '))
            .ToList();
        return problems.Count == 0 ? null : "Folder removed. " + string.Join(" ", problems);
    }

    private static RemoveFeatureRepositoryReport BuildReport(
        WorkspaceFeatureRepository row,
        IReadOnlyDictionary<int, WorkspaceRepositoryLink> linkByWrId,
        FeatureRepositoryRemovalRecord record)
    {
        var local = record.Step(RemoveFeatureSteps.LocalBranch);
        var remote = record.Step(RemoveFeatureSteps.RemoteBranch);
        var branchOutcome = local switch
        {
            null => RemoveFeatureBranchOutcome.NotApplicable,
            { Status: OperationOutcomeStatus.Succeeded } => RemoveFeatureBranchOutcome.Deleted,
            { Status: OperationOutcomeStatus.NoOp } => RemoveFeatureBranchOutcome.NotApplicable,
            { Status: OperationOutcomeStatus.Skipped, ReasonCode: OperationReasonCodes.NotRequested } => RemoveFeatureBranchOutcome.Kept,
            { Status: OperationOutcomeStatus.Skipped } => RemoveFeatureBranchOutcome.NotApplicable,
            { Status: OperationOutcomeStatus.Blocked, ReasonCode: OperationReasonCodes.UnmergedCommits or OperationReasonCodes.ChangedSinceReview }
                => RemoveFeatureBranchOutcome.KeptUnmerged,
            _ => RemoveFeatureBranchOutcome.Failed,
        };
        var remoteOutcome = remote switch
        {
            null => RemoveFeatureRemoteBranchOutcome.NotApplicable,
            { Status: OperationOutcomeStatus.Succeeded or OperationOutcomeStatus.NoOp } => RemoveFeatureRemoteBranchOutcome.Deleted,
            { Status: OperationOutcomeStatus.Skipped, ReasonCode: OperationReasonCodes.NotRequested } => RemoveFeatureRemoteBranchOutcome.Kept,
            { Status: OperationOutcomeStatus.Skipped } => RemoveFeatureRemoteBranchOutcome.NotApplicable,
            { Status: OperationOutcomeStatus.Blocked, ReasonCode: OperationReasonCodes.ChangedSinceReview } => RemoveFeatureRemoteBranchOutcome.PushedAfterReview,
            { Status: OperationOutcomeStatus.Blocked, ReasonCode: OperationReasonCodes.LeaseRefused } => RemoveFeatureRemoteBranchOutcome.RefusedLease,
            { Status: OperationOutcomeStatus.Blocked, ReasonCode: OperationReasonCodes.UnmergedCommits } => RemoveFeatureRemoteBranchOutcome.Kept,
            _ => RemoveFeatureRemoteBranchOutcome.Failed,
        };
        return new RemoveFeatureRepositoryReport(
            row.WorkspaceRepositoryId,
            linkByWrId.TryGetValue(row.WorkspaceRepositoryId, out var link) ? link.Repository?.RepositoryName ?? "" : "",
            WorktreeRemoved: true,
            branchOutcome,
            branchOutcome is RemoveFeatureBranchOutcome.Deleted or RemoveFeatureBranchOutcome.NotApplicable ? null : local?.Message,
            record.ResidueRemaining,
            record.ResidueFileCount,
            record.ResidueSampleFiles,
            record.ResidueMessage,
            record.KeptBranchName,
            remoteOutcome,
            remoteOutcome is RemoveFeatureRemoteBranchOutcome.Deleted or RemoveFeatureRemoteBranchOutcome.NotApplicable ? null : remote?.Message);
    }

    private static OperationOutcome BuildOutcome(
        string operationId,
        WorkspaceFeatureContextInfo info,
        WorkspaceFeatureContextId featureContextId,
        IReadOnlyList<WorkspaceFeatureRepository> rows,
        IReadOnlyDictionary<int, WorkspaceRepositoryLink> linkByWrId,
        IReadOnlyDictionary<int, FeatureRepositoryRemovalRecord> records)
    {
        var targets = rows
            .Select(row =>
            {
                linkByWrId.TryGetValue(row.WorkspaceRepositoryId, out var link);
                var steps = records[row.WorkspaceRepositoryId].Steps;
                return new OperationTargetOutcome(
                    new OperationTarget(
                        OperationTargetKind.Repository,
                        link?.Repository?.RepositoryName ?? $"repo-{row.WorkspaceRepositoryId}",
                        link?.RepositoryId,
                        row.WorkspaceRepositoryId,
                        row.WorktreePath),
                    steps.Count > 0
                        ? steps
                        : [OperationStepOutcome.Cancelled(RemoveFeatureSteps.Worktree, "The removal stopped before it reached this repository.")]);
            })
            .ToList();
        return new OperationOutcome(operationId, RemoveFeatureSteps.OperationName, info.WorkspaceId, featureContextId.Value, targets)
        {
            ContextName = info.FeatureName,
            // Removing worktrees and Feature branches changes nothing the Workspace's derived state is computed from.
            DerivedState = DerivedStateReadiness.NotAffected,
        };
    }

    /// <summary>
    /// One text for the toast, the Feature's error and the result: how many repositories were removed, why the
    /// first ones were not (up to three, by name), and that the Workspace repository waits when it does.
    /// </summary>
    private static string DescribeIncompleteRemoval(
        IReadOnlyList<WorkspaceFeatureRepository> rows,
        IReadOnlyDictionary<int, WorkspaceRepositoryLink> linkByWrId,
        IReadOnlyDictionary<int, FeatureRepositoryRemovalRecord> records,
        int removedCount,
        WorkspaceFeatureRepository? rootRow)
    {
        string Name(WorkspaceFeatureRepository row) =>
            linkByWrId.TryGetValue(row.WorkspaceRepositoryId, out var link) ? link.Repository?.RepositoryName ?? "" : "";

        var kept = rows
            .Where(r => !records[r.WorkspaceRepositoryId].WorktreeRemoved && r != rootRow)
            .ToList();
        var rootWaits = rootRow is not null
            && records[rootRow.WorkspaceRepositoryId].Step(RemoveFeatureSteps.Worktree)
                is { ReasonCode: OperationReasonCodes.WaitingForOtherTargets };
        var rootKeptForItsOwnReason = rootRow is not null && !records[rootRow.WorkspaceRepositoryId].WorktreeRemoved && !rootWaits;
        if (rootKeptForItsOwnReason)
            kept.Add(rootRow!);

        var parts = new List<string>();
        foreach (var row in kept.Take(3))
        {
            var message = records[row.WorkspaceRepositoryId].Step(RemoveFeatureSteps.Worktree)?.Message ?? "The folder was kept.";
            var name = Name(row);
            // Some messages already start with the repository name.
            parts.Add(string.IsNullOrWhiteSpace(name) || message.StartsWith(name + ":", StringComparison.Ordinal) ? message : $"{name}: {message}");
        }

        if (kept.Count > 3)
            parts.Add(kept.Count - 3 == 1 ? "1 more repository was kept." : $"{kept.Count - 3} more repositories were kept.");

        var branchProblems = rows
            .Where(r => records[r.WorkspaceRepositoryId].WorktreeRemoved && HasUnresolvedBranchStep(r, records[r.WorkspaceRepositoryId]))
            .ToList();
        foreach (var row in branchProblems.Take(3))
            parts.Add($"{Name(row)}: {DescribeBranchProblem(records[row.WorkspaceRepositoryId])}".TrimStart(':', ' '));
        if (branchProblems.Count > 3)
            parts.Add($"{branchProblems.Count - 3} more repositories have a branch that was not deleted.");

        if (rootWaits)
            parts.Add(RootKeptMessage);

        var headline = removedCount > 0
            ? $"Feature removal is incomplete: {removedCount} of {rows.Count} repositories removed."
            : null;
        return string.Join(" ", new[] { headline }.Concat(parts).Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private async Task<RemovalPaths> ResolveRemovalPathsAsync(
        WorkspaceFeatureContextId featureContextId, WorkspaceFeatureContextId specialContextId, CancellationToken cancellationToken)
    {
        string? workspaceRoot = null;
        string? workspaceFolderName = null;
        string? workspaceRepositoryName = null;
        try
        {
            (workspaceRoot, workspaceFolderName, workspaceRepositoryName) =
                await pathResolver.GetWorkerArgsAsync(specialContextId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not resolve Workspace worker paths for Feature branch delete.");
        }

        // The Worker's residue cleanup only deletes files when both of these are set; a resolution failure here
        // leaves them null and the leftovers are only reported.
        string? featureRootPath = null;
        string? featureStorageRoot = null;
        try
        {
            featureRootPath = await pathResolver.GetContextRootAsync(featureContextId, cancellationToken);
            (featureStorageRoot, _, _) = await pathResolver.GetWorkerArgsAsync(featureContextId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not resolve Feature storage paths for worktree residue cleanup.");
        }

        return new RemovalPaths(workspaceRoot, workspaceFolderName, workspaceRepositoryName, featureRootPath, featureStorageRoot);
    }

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private sealed record RemovalPaths(
        string? WorkspaceRoot,
        string? WorkspaceFolderName,
        string? WorkspaceRepositoryName,
        string? FeatureRootPath,
        string? FeatureStorageRoot);

    /// <summary>Everything the steps of one removal run share. The dictionaries are written from several rows at once.</summary>
    private sealed record RemovalContext(
        WorkspaceFeatureContextId FeatureContextId,
        WorkspaceFeatureContextId SpecialContextId,
        WorkspaceFeatureContextInfo Info,
        RemoveFeatureOptions Options,
        RemoveFeaturePlan? Plan,
        IReadOnlyDictionary<int, RemoveFeatureRepositoryPlan> PlanByWrId,
        IReadOnlyDictionary<int, WorkspaceRepositoryLink> LinkByWrId,
        IReadOnlyDictionary<int, bool?> RecordedUpstreamByWrId,
        RemovalPaths Paths,
        ConcurrentDictionary<int, FeatureRepositoryRemovalRecord> Records,
        ConcurrentDictionary<int, byte> RemovedWrIds,
        IReadOnlyList<WorkspaceFeatureRepository> Rows)
    {
        public string RepositoryName(WorkspaceFeatureRepository row)
            => LinkByWrId.TryGetValue(row.WorkspaceRepositoryId, out var link) ? link.Repository?.RepositoryName ?? "" : "";
    }

    /// <summary>What the removal leaves for <see cref="FinalizeFeatureRemovalAsync"/>, or the result of a removal that is not complete.</summary>
    private sealed record RemovalRun(
        OperationResult? Incomplete,
        IReadOnlyList<RemoveFeatureRepositoryReport> Report,
        string? PendingDeletionFolder,
        WorkspaceFeatureContextId SpecialContextId,
        OperationOutcome? Outcome)
    {
        /// <summary>The Feature folder when it was kept; null when it is gone or waits for its deletion.</summary>
        public KeptFeatureFolder? KeptFolder { get; init; }

        public static RemovalRun Failed(OperationResult result) => new(result, [], null, default, result.Outcome);
    }

    /// <summary>App-side shape of the Worker's RemoveGitWorktree response (GrayMoon.Worker.Jobs.Response is not referenced here).</summary>
    private sealed class RemoveGitWorktreeResult
    {
        public bool Success { get; set; }
        public bool AlreadyRemoved { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public bool ResidueRemaining { get; set; }
        public int ResidueFileCount { get; set; }
        public List<string>? ResidueSampleFiles { get; set; }
        public string? ResidueMessage { get; set; }
        public string? FailureKind { get; set; }
        public string? Branch { get; set; }
        public string? HeadSha { get; set; }
    }

    /// <summary>App-side shape of the Worker's DeleteBranch response.</summary>
    private sealed class DeleteBranchWorkerResult
    {
        public bool Success { get; set; }
        public string? ErrorMessage { get; set; }
        public string? FailureKind { get; set; }
        public string? BranchSha { get; set; }
        public bool? HasUpstream { get; set; }
        public bool AlreadyAbsent { get; set; }
    }
}
