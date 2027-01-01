using System.Diagnostics;
using System.Text.Json.Serialization;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// Makes a repository a member of a Feature. <see cref="CompleteRowAsync"/> is the one step that turns a stored row into a
/// worktree; creation, Repair and <see cref="AddRepositoriesAsync"/> share it. A creation seeds all its members afterwards.
/// The other two store what the Feature knows of the repository first (<see cref="FinishRowsAsync"/>), and then it is a member.
/// <para>
/// A row in state <see cref="WorkspaceFeatureRepositoryState.Pending"/> is the stored intent of an addition. The repository is
/// not a member, and the same call or a Repair tries it again from the values of the row.
/// </para>
/// </summary>
public sealed partial class FeatureAdmissionService(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IServiceScopeFactory scopeFactory,
    IWorkspaceOperationLock operationLock,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkspaceContextPathResolver pathResolver,
    IWorkerBridge workerBridge,
    IWorkspaceGitChangesMonitoringPause gitChangesMonitoringPause,
    IWorkspaceCapabilitiesResolver capabilitiesResolver,
    FeatureFinalizationCoordinator finalizationCoordinator,
    SyncRecomputeCoalescer recomputeCoalescer,
    IRepositoryStateReconciler stateReconciler,
    IOptions<WorkspaceOptions> workspaceOptions,
    ILogger<FeatureAdmissionService> logger)
{
    private const string VersionStageMessage = "The versions of this new Feature are still being read. Call again when that is done.";

    /// <summary>What is the same for every row that one operation completes.</summary>
    internal sealed record RowTarget(
        string Operation,
        int WorkspaceId,
        WorkspaceFeatureContextId SpecialContextId,
        string FeatureName,
        RepositoryOperationCapabilities Capabilities);

    /// <param name="Error">Null when the worktree is there and complete.</param>
    /// <param name="ErrorCode">The Worker's code of the error, when it gave one.</param>
    /// <param name="WasThere">The worktree was there before this call.</param>
    internal sealed record RowOutcome(string? Error, string? ErrorCode, bool WasThere, long PathMs, long WorkerMs, long DbMs);

    /// <summary>
    /// Creates the worktree of <paramref name="row"/> from the values the row has, or takes the one that is there and complete.
    /// A failure writes <paramref name="stateAfterFailure"/> with the reason. An exception writes nothing.
    /// </summary>
    /// <param name="isMemberWithWorktree">
    /// Whether the worktree alone makes the repository a member, as in a creation, which seeds afterwards and before the Feature
    /// can be used. Otherwise a success leaves the state as it is for <see cref="FinishRowsAsync"/>.
    /// </param>
    internal async Task<RowOutcome> CompleteRowAsync(
        RowTarget target,
        WorkspaceFeatureRepository row,
        WorkspaceRepositoryLink link,
        WorkspaceFeatureRepositoryState stateAfterFailure,
        bool isMemberWithWorktree,
        CancellationToken cancellationToken)
    {
        var repositoryName = link.Repository?.RepositoryName;
        var startedAt = Stopwatch.GetTimestamp();
        var mainPath = await pathResolver.GetRepositoryPathAsync(target.SpecialContextId, row.WorkspaceRepositoryId, cancellationToken);
        var pathMs = FeatureOperationLog.ElapsedMs(startedAt);
        var workerStartedAt = Stopwatch.GetTimestamp();
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.CreateGitWorktree,
            new
            {
                mainRepositoryPath = mainPath,
                worktreePath = row.WorktreePath,
                branchName = FeatureBranchPolicy.ExpectedBranch(target.FeatureName, row.PinnedTag, row.IsReferenceSnapshot),
                detach = row.IsDetached,
                baseCommitSha = row.BaseCommitSha,
                divergenceBaseBranch = row.ParentBranchName,
                // The branch of a member can have commits of the Feature. The branch of one that never was a member cannot.
                requireBranchAtBase = stateAfterFailure == WorkspaceFeatureRepositoryState.Pending,
                workspaceId = target.WorkspaceId,
                repositoryId = link.RepositoryId,
                capabilities = target.Capabilities
            },
            cancellationToken);
        var workerMs = FeatureOperationLog.ElapsedMs(workerStartedAt);
        var dbStartedAt = Stopwatch.GetTimestamp();

        // Read after a failure too: its ErrorCode says why.
        var payload = WorkerResponseJson.DeserializeWorkerResponse<CreateGitWorktreeWorkerResponse>(response.Data);
        var error = !response.Success ? response.Error ?? "CreateGitWorktree failed."
            : payload is null ? "CreateGitWorktree returned no payload."
            : !payload.Success ? payload.ErrorMessage ?? "CreateGitWorktree returned no payload."
            : null;
        if (error is null && !row.IsDetached)
            await PersistLocalBranchAsync(row.WorkspaceRepositoryId, target.FeatureName, cancellationToken);

        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var tracked = await db.WorkspaceFeatureRepositories
                .FirstAsync(r => r.WorkspaceFeatureRepositoryId == row.WorkspaceFeatureRepositoryId, cancellationToken);
            if (error is null && !string.IsNullOrWhiteSpace(payload!.WorktreePath))
                tracked.WorktreePath = payload.WorktreePath;
            if (error is not null || isMemberWithWorktree)
            {
                tracked.State = error is null ? WorkspaceFeatureRepositoryState.Ready : stateAfterFailure;
                tracked.LastError = error;
            }
            await db.SaveChangesAsync(cancellationToken);
        }

        if (error is null)
            logger.FeatureRepositoryDone(target.Operation, target.WorkspaceId, target.FeatureName, repositoryName, isMemberWithWorktree ? "Ready" : "WorktreeCreated");
        else
            logger.FeatureRepositoryFailed(target.Operation, target.WorkspaceId, target.FeatureName, repositoryName, error);
        return new RowOutcome(error, payload?.ErrorCode, payload?.AlreadyExisted == true, pathMs, workerMs, FeatureOperationLog.ElapsedMs(dbStartedAt));
    }

    /// <summary>
    /// Records a branch git just created, so UI that reads branches from the database (Branches dialog, branch pickers) shows it
    /// without a branch fetch. Best effort: a failure is logged, and the next sync or fetch records the branch.
    /// </summary>
    private async Task PersistLocalBranchAsync(int workspaceRepositoryId, string branchName, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<RepositoryBranchWriter>();
            await writer.AddLocalBranchesAsync([(workspaceRepositoryId, branchName)], cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Could not record created branch {Branch} for WorkspaceRepository {WorkspaceRepositoryId}.",
                branchName, workspaceRepositoryId);
        }
    }

    /// <summary>
    /// The answer that needs no lock, or null when the addition has to start: every repository is a member, the call is
    /// refused, or the version stage of a Feature that was just created still runs. Nothing is changed and nothing is held, so
    /// a commit in the Feature is not refused because of a caller that waits.
    /// </summary>
    public async Task<FeatureAdditionResult?> AnswerWithoutLockAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken = default)
    {
        var plan = await PlanAsync(workspaceId, contextId, repositoryIds, cancellationToken);
        if (plan.Answer is not null)
            return plan.Answer;

        // Another operation holds the barrier too. That one refuses the start as busy, and names itself.
        return finalizationCoordinator.IsFinalizing(contextId.Value)
            && !operationLock.IsContextBusy(contextId) && !operationLock.IsWorkspaceStructurallyBusy(workspaceId)
            ? FeatureAdditionResult.Refused(FeatureAdditionRefusals.VersionsNotReady, VersionStageMessage)
            : null;
    }

    /// <summary>
    /// Adds repositories to a Feature that is Ready, under the lock of that Feature alone. Each repository is on its own: one
    /// that fails or is refused does not stop the others, and the Feature stays Ready.
    /// </summary>
    /// <param name="publishParentBranches">
    /// Whether the name of a parent branch that is only on this computer may be published. No commit is uploaded.
    /// </param>
    public async Task<FeatureAdditionResult> AddRepositoriesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> repositoryIds,
        bool publishParentBranches,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (await AnswerWithoutLockAsync(workspaceId, contextId, repositoryIds, cancellationToken) is { } answer)
            return answer;

        var completion = new TaskCompletionSource<FeatureAdditionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = operationLock.TryStartContext(
            contextId,
            workspaceId,
            "add-feature-repositories",
            WorkspaceJobKeys.RepositoriesOverlayKey(workspaceId),
            "Adding repositories to feature...",
            async (op, ct) =>
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                    var result = await AddUnderLockAsync(
                        workspaceId, contextId, repositoryIds, publishParentBranches,
                        WorkspaceFeatureOperations.BindOverlayProgress(op, progress), linked.Token);
                    completion.TrySetResult(result);
                    // The operation ends as cancelled; the caller still reads what became of each repository.
                    linked.Token.ThrowIfCancellationRequested();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                    throw;
                }
            },
            out var operation);
        if (!started)
        {
            return operationLock.IsContextClosing(contextId)
                ? FeatureAdditionResult.Refused(FeatureAdditionRefusals.ContextRemoving, AdmissionRefusals.ContextRemovingText)
                : FeatureAdditionResult.Refused(
                    FeatureAdditionRefusals.OperationBusy, "Another operation is running in this Feature or its Workspace. Nothing was changed.");
        }

        // Not on the caller's token: the work stops on it too, and its result names what was stored until then.
        var added = await completion.Task;
        await operation.WhenCompleted;
        return added;
    }

    private async Task<FeatureAdditionResult> AddUnderLockAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> repositoryIds,
        bool publishParentBranches,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Again, now that nothing else can change the Feature.
        var plan = await PlanAsync(workspaceId, contextId, repositoryIds, cancellationToken);
        if (plan.Answer is not null)
            return plan.Answer;
        if (finalizationCoordinator.IsFinalizing(contextId.Value))
            return FeatureAdditionResult.Refused(FeatureAdditionRefusals.VersionsNotReady, VersionStageMessage);

        var featureName = plan.FeatureName;
        var startedAt = logger.FeatureOperationStarted("Add", workspaceId, plan.FeatureId, contextId.Value, featureName);

        // The Worker syncs a new worktree by itself shortly after it exists. The barrier keeps that sync, and each hook sync of
        // the Feature, until the rows are final. No watcher and no status scan reads a tree that is being written.
        using var finalizationBarrier = finalizationCoordinator.Arm(contextId.Value);
        using var monitoringPause = gitChangesMonitoringPause.Pause(workspaceId, contextId.Value);

        var specialContextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        var (candidateParent, noCandidateReason) = await ReadCandidateParentAsync(contextId, cancellationToken);
        var addition = new Addition(
            new RowTarget(
                "Add", workspaceId, specialContextId, featureName,
                (await capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).ToRepositoryOperationCapabilities()),
            contextId,
            // Read before any transaction: the resolver opens a context of its own.
            await pathResolver.GetContextRootAsync(contextId, cancellationToken),
            await pathResolver.GetWorkerArgsAsync(specialContextId, cancellationToken),
            candidateParent,
            noCandidateReason,
            publishParentBranches);

        using var gate = new SemaphoreSlim(Math.Max(1, workspaceOptions.Value.MaxParallelOperations));
        var done = 0;
        async Task<(FeatureAdditionRepository Repository, RowWithWorktree? Created)> AddAsync(WorkspaceRepositoryLink link)
        {
            var outcome = await AddOneAsync(addition, link, plan.Rows.GetValueOrDefault(link.WorkspaceRepositoryId), gate, cancellationToken);
            var n = Interlocked.Increment(ref done);
            progress?.Report(new OperationProgress($"Created {n} of {plan.Links.Count} worktrees", n, plan.Links.Count));
            return outcome;
        }

        // The worktree of the Workspace repository is the folder the others are in, so it is made alone and first.
        var outcomes = new List<(FeatureAdditionRepository Repository, RowWithWorktree? Created)>();
        foreach (var root in plan.Links.Where(l => l.Role == WorkspaceRepositoryRole.Workspace))
            outcomes.Add(await AddAsync(root));
        outcomes.AddRange(await Task.WhenAll(plan.Links.Where(l => l.Role != WorkspaceRepositoryRole.Workspace).Select(AddAsync)));

        var created = outcomes.Select(o => o.Created).OfType<RowWithWorktree>().ToList();
        var projection = new ProjectionOutcome(null, new Dictionary<int, RowFailure>(), false);
        if (created.Count > 0)
        {
            progress?.Report(new OperationProgress("Reading projects..."));
            projection = await FinishRowsAsync(addition.Target, contextId, created, refreshMembers: false, cancellationToken);
        }

        var result = new FeatureAdditionResult([.. outcomes
            .Select(o => o.Created is { } c && projection.FailedRows.TryGetValue(c.Link.WorkspaceRepositoryId, out var failure)
                ? o.Repository with
                {
                    Status = FeatureAdditionStatus.Failed,
                    Reason = failure.Reason,
                    NextAction = FeatureAdditionAnswers.OfRepository(failure.Reason).NextAction,
                    Message = failure.Message,
                }
                : o.Repository)
            .OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase)]) 
        {
            IsRecomputeOwed = projection.IsRecomputeOwed,
            RootFolder = WorkerPath.Normalize(addition.FeatureRoot),
        };
        logger.FeatureOperationFinished(
            "Add", workspaceId, plan.FeatureId, contextId.Value, featureName, startedAt,
            result.Success ? "Succeeded" : cancellationToken.IsCancellationRequested ? "Cancelled" : "PartlyFailed");
        return result;
    }

    private sealed record Plan(
        FeatureAdditionResult? Answer,
        string FeatureName,
        int? FeatureId,
        IReadOnlyList<WorkspaceRepositoryLink> Links,
        IReadOnlyDictionary<int, WorkspaceFeatureRepository> Rows);

    /// <summary>What the call is about, or the answer when nothing has to be done or may be done. Reads only the database.</summary>
    private async Task<Plan> PlanAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken)
    {
        static Plan Answered(FeatureAdditionResult answer) => new(answer, "", null, [], new Dictionary<int, WorkspaceFeatureRepository>());

        var info = await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken);
        if (info.IsSpecialWorkspace || info.FeatureName is not { } featureName)
            return Answered(FeatureAdditionResult.Refused(FeatureAdditionRefusals.NotAFeature, "Repositories can be added to a Feature only."));

        var ids = repositoryIds.Distinct().ToList();
        if (ids.Count == 0)
            return Answered(FeatureAdditionResult.Refused(FeatureAdditionRefusals.EmptyScope, "Name at least one repository."));

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var links = await db.WorkspaceRepositories.AsNoTracking()
            .Include(l => l.Repository)
            .Where(l => l.WorkspaceId == workspaceId && ids.Contains(l.RepositoryId))
            .ToListAsync(cancellationToken);
        var linkIds = links.Select(l => l.WorkspaceRepositoryId).ToList();
        var rows = await db.WorkspaceFeatureRepositories.AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value && linkIds.Contains(r.WorkspaceRepositoryId))
            .ToDictionaryAsync(r => r.WorkspaceRepositoryId, cancellationToken);

        if (links.Count == ids.Count
            && links.All(l => FeatureMembership.Classify(rows.GetValueOrDefault(l.WorkspaceRepositoryId)?.State) == FeatureRepositoryMembership.Member))
        {
            return Answered(new FeatureAdditionResult([.. links
                .Select(l => Member(l, rows[l.WorkspaceRepositoryId], featureName, FeatureAdditionStatus.NoOp))
                .OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase)])
            {
                RootFolder = WorkerPath.Normalize(await pathResolver.GetContextRootAsync(contextId, cancellationToken)),
            });
        }

        if (RefuseLifecycle(info, featureName) is { } refused)
            return Answered(refused);

        var unknown = ids.Except(links.Select(l => l.RepositoryId)).Order().ToList();
        if (unknown.Count > 0)
        {
            return Answered(FeatureAdditionResult.Refused(
                FeatureAdditionRefusals.UnknownRepositories, $"This Workspace has no repository with the ID {string.Join(", ", unknown)}. Nothing was changed."));
        }

        return workerBridge.GetUnavailableReason() is { } unavailable
            ? Answered(FeatureAdditionResult.Refused(FeatureAdditionRefusals.WorkerUnavailable, unavailable))
            : new Plan(null, featureName, info.WorkspaceFeatureId, links, rows);
    }

    private FeatureAdditionResult? RefuseLifecycle(WorkspaceFeatureContextInfo info, string featureName) => info.LifecycleState switch
    {
        nameof(WorkspaceFeatureLifecycleState.Ready) => null,
        _ when info.IsRemoveIncomplete => FeatureAdditionResult.Refused(
            FeatureAdditionRefusals.RemovalNotFinished, $"The removal of Feature '{featureName}' did not finish. Use Continue removal."),
        nameof(WorkspaceFeatureLifecycleState.NeedsRepair) => FeatureAdditionResult.Refused(
            FeatureAdditionRefusals.FeatureNeedsRepair, $"Feature '{featureName}' needs repair."),
        nameof(WorkspaceFeatureLifecycleState.Creating) => FeatureAdditionResult.Refused(
            FeatureAdditionRefusals.FeatureNotReady, $"Feature '{featureName}' is still being created."),
        nameof(WorkspaceFeatureLifecycleState.CreatingScoped) => operationLock.IsWorkspaceStructurallyBusy(info.WorkspaceId)
            ? FeatureAdditionResult.Refused(FeatureAdditionRefusals.FeatureNotReady, $"Feature '{featureName}' is still being created.")
            : FeatureAdditionResult.Refused(
                FeatureAdditionRefusals.FeatureNotCreated, $"Feature '{featureName}' was not created. Create it under a different name."),
        _ => FeatureAdditionResult.Refused(FeatureAdditionRefusals.FeatureBeingRemoved, $"Feature '{featureName}' is being removed."),
    };

    /// <summary>What is the same for every repository of one addition.</summary>
    private sealed record Addition(
        RowTarget Target,
        WorkspaceFeatureContextId ContextId,
        string FeatureRoot,
        WorkerWorkspaceArgs MainCheckout,
        string? CandidateParent,
        string? NoCandidateReason,
        bool PublishParentBranches);

    /// <summary>The one parent branch of all members that have one, or null with the reason why there is none.</summary>
    private async Task<(string? Branch, string? NoCandidateReason)> ReadCandidateParentAsync(
        WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var parents = await FeatureMembership.MemberRows(db, contextId)
            .Where(r => r.ParentBranchName != null)
            .Select(r => r.ParentBranchName!)
            .Distinct()
            .Take(2)
            .ToListAsync(cancellationToken);
        return parents.Count switch
        {
            0 => (null, FeatureDefaultBranchReasons.NoParentRecorded),
            1 => (parents[0], null),
            _ => (null, FeatureDefaultBranchReasons.MembersDiffer),
        };
    }

    /// <summary>
    /// The row and the worktree of one repository of an addition. <c>Created</c> is set when the worktree is there and the
    /// repository is not a member yet. It never throws: what went wrong is its outcome, so the others go on.
    /// </summary>
    private async Task<(FeatureAdditionRepository Repository, RowWithWorktree? Created)> AddOneAsync(
        Addition addition, WorkspaceRepositoryLink link, WorkspaceFeatureRepository? row, SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        var entered = false;
        ResolveFeatureBaseWorkerResponse? parent = null;
        try
        {
            await gate.WaitAsync(cancellationToken);
            entered = true;

            if (row is null)
            {
                (parent, var refusal) = await ReadParentAsync(addition, link, cancellationToken);
                if (parent is null)
                    return (refusal!, null);

                // Before the row: a try that ends here starts over with the parent read, and records the branch then.
                if (parent is { ParentOnOrigin: true, ParentBranch: { } branch })
                    await StoreRemoteBranchAsync(link.WorkspaceRepositoryId, branch, cancellationToken);
                row = await StoreIntentAsync(addition, link, parent, cancellationToken);
            }

            switch (FeatureMembership.Classify(row.State))
            {
                case FeatureRepositoryMembership.Member:
                    return (Member(link, row, addition.Target.FeatureName, FeatureAdditionStatus.NoOp), null);
                case FeatureRepositoryMembership.NeedsRepair:
                    return (NotAdded(link, FeatureAdditionReasons.NeedsRepair, row.LastError ?? "The repository needs repair."), null);
                case FeatureRepositoryMembership.Leaving:
                    return (NotAdded(link, FeatureAdditionReasons.FeatureRemoving, "The repository is being removed from the Feature."), null);
            }

            var outcome = await CompleteRowAsync(addition.Target, row, link, WorkspaceFeatureRepositoryState.Pending, isMemberWithWorktree: false, cancellationToken);
            return (WithParent(Describe(link, row, addition.Target.FeatureName, outcome), addition, parent),
                outcome.Error is null ? new RowWithWorktree(row, link, IsAtBase: !outcome.WasThere) : null);
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "The addition was stopped before this repository was finished."
                : WorkspaceFeatureOperations.DescribeFailureMessage(ex);
            logger.LogWarning(ex,
                "Feature Add did not finish a repository. WorkspaceId={WorkspaceId} FeatureName={FeatureName} Repository={Repository}",
                addition.Target.WorkspaceId, addition.Target.FeatureName, link.Repository?.RepositoryName);
            if (row is not null)
                await StoreReasonAsync(row, message);
            return (WithParent(NotAdded(link, row is null ? FeatureAdditionReasons.ParentNotRead : FeatureAdditionReasons.WorktreeFailed, message), addition, parent), null);
        }
        finally
        {
            if (entered)
                gate.Release();
        }
    }

    /// <summary>The parent branch and the base commit of a repository the Feature does not have, or the refusal of it.</summary>
    private async Task<(ResolveFeatureBaseWorkerResponse? Parent, FeatureAdditionRepository? Refusal)> ReadParentAsync(
        Addition addition, WorkspaceRepositoryLink link, CancellationToken cancellationToken)
    {
        var cannotBePushed = addition.CandidateParent is { } candidate && !MayPublish(link, candidate);
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.ResolveFeatureBase,
            new
            {
                workspaceName = addition.MainCheckout.WorkspaceFolderName,
                workspaceRoot = addition.MainCheckout.WorkspaceRoot,
                workspaceRepositoryName = addition.MainCheckout.WorkspaceRepositoryName,
                repositoryName = link.Repository!.RepositoryName,
                repositoryId = link.RepositoryId,
                candidateParentBranch = addition.CandidateParent,
                featureBranch = addition.Target.FeatureName,
                readOnly = IsSnapshot(link),
                publishParentBranch = addition.PublishParentBranches && !cannotBePushed,
                cannotBePushed
            },
            cancellationToken);
        var parent = WorkerResponseJson.DeserializeWorkerResponse<ResolveFeatureBaseWorkerResponse>(response.Data);
        if (response.Success && parent is { Success: true } && !string.IsNullOrWhiteSpace(parent.BaseCommit))
            return (parent, null);

        var reason = parent?.Refusal switch
        {
            ResolveFeatureBaseRefusals.Collision => FeatureAdditionReasons.Collision,
            ResolveFeatureBaseRefusals.FetchFailed => FeatureAdditionReasons.FetchFailed,
            ResolveFeatureBaseRefusals.NoToken => FeatureAdditionReasons.NoConnectorToken,
            ResolveFeatureBaseRefusals.UnpushedCommits => FeatureAdditionReasons.UnpushedCommits,
            ResolveFeatureBaseRefusals.PublicationRequired => FeatureAdditionReasons.PublicationRequired,
            _ => FeatureAdditionReasons.ParentNotRead,
        };
        var message = parent?.ErrorMessage ?? response.Error ?? "The Worker gave no answer.";
        logger.FeatureRepositoryFailed("Add", addition.Target.WorkspaceId, addition.Target.FeatureName, link.Repository.RepositoryName, message);
        return (null, NotAdded(link, reason, message));
    }

    /// <summary>A read only Source joins as a snapshot at the commit it has. The Workspace repository is never read only.</summary>
    private static bool IsSnapshot(WorkspaceRepositoryLink link) => link.IsReference && link.Role != WorkspaceRepositoryRole.Workspace;

    /// <summary>A repository that is never pushed is not published either.</summary>
    private static bool MayPublish(WorkspaceRepositoryLink link, string branch) =>
        RepositoryOperationPolicy.IsAllowed(RepositoryOperation.Push, RepositoryPolicySubject.ForCheckout(
            branch,
            checkedOutTag: null,
            isWorkspaceRepository: link.Role == WorkspaceRepositoryRole.Workspace,
            isReference: link.IsReference,
            isArchived: link.Repository!.Archived));

    /// <summary>Remote branch rows are what a new pull request looks for its base in.</summary>
    private async Task StoreRemoteBranchAsync(int workspaceRepositoryId, string branchName, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>()
            .EnsureRemoteBranchRowPersistedAsync(workspaceRepositoryId, branchName, cancellationToken);
    }

    /// <summary>
    /// Stores that the Feature is to have this repository, with everything a later try needs. When the Feature has a row for it
    /// already, that row is the answer and nothing is changed.
    /// </summary>
    private Task<WorkspaceFeatureRepository> StoreIntentAsync(
        Addition addition, WorkspaceRepositoryLink link, ResolveFeatureBaseWorkerResponse parent, CancellationToken cancellationToken) =>
        DbWriteConflict.RetryAsync(async () =>
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var stored = await db.WorkspaceFeatureRepositories.AsNoTracking().FirstOrDefaultAsync(
                r => r.WorkspaceFeatureContextId == addition.ContextId.Value && r.WorkspaceRepositoryId == link.WorkspaceRepositoryId, cancellationToken);
            if (stored is not null)
                return stored;

            var isSnapshot = IsSnapshot(link);
            var row = new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = addition.ContextId.Value,
                WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                WorktreePath = link.Role == WorkspaceRepositoryRole.Workspace
                    ? addition.FeatureRoot
                    : WorkerPath.Combine(addition.FeatureRoot, link.Repository!.RepositoryName),
                BaseCommitSha = parent.BaseCommit!,
                ParentBranchName = parent.Detached ? null : parent.ParentBranch,
                PinnedTag = parent.Tag,
                IsReferenceSnapshot = isSnapshot,
                SourceBranchName = isSnapshot && parent.Tag is null ? parent.SourceBranch : null,
                CreatedAt = DateTime.UtcNow,
                State = WorkspaceFeatureRepositoryState.Pending,
            };
            db.WorkspaceFeatureRepositories.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            return row;
        }, cancellationToken);

    /// <summary>
    /// Why <paramref name="row"/> is not a member. A repository that never was one stays "being added"; one that was needs repair.
    /// Not on the caller's token: an abort is one of the reasons. A failure to store it is logged, because the caller gets the
    /// reason in the outcome.
    /// </summary>
    private async Task StoreReasonAsync(WorkspaceFeatureRepository row, string reason)
    {
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
            await db.WorkspaceFeatureRepositories
                .Where(r => r.WorkspaceFeatureRepositoryId == row.WorkspaceFeatureRepositoryId)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(r => r.LastError, reason)
                        .SetProperty(r => r.State, r => r.State == WorkspaceFeatureRepositoryState.Pending
                            ? WorkspaceFeatureRepositoryState.Pending : WorkspaceFeatureRepositoryState.NeedsRepair),
                    CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not store why a repository was not added. WorkspaceRepositoryId={WorkspaceRepositoryId}", row.WorkspaceRepositoryId);
        }
    }

    /// <summary>What a caller reads about the row that <see cref="CompleteRowAsync"/> worked on.</summary>
    internal static FeatureAdditionRepository Describe(
        WorkspaceRepositoryLink link, WorkspaceFeatureRepository row, string featureName, RowOutcome outcome)
    {
        if (outcome.Error is null)
            return Member(link, row, featureName, FeatureAdditionStatus.Succeeded);

        return NotAdded(link, ReasonOf(outcome), outcome.Error) with { Status = FeatureAdditionStatus.Failed };
    }

    /// <summary>One of <see cref="FeatureAdditionReasons"/> for a worktree that failed. A branch that has moved is refused again until a person has moved it back.</summary>
    internal static string ReasonOf(RowOutcome outcome) =>
        outcome.ErrorCode == CreateGitWorktreeErrorCodes.BranchNotAtBase ? FeatureAdditionReasons.Collision : FeatureAdditionReasons.WorktreeFailed;

    private static FeatureAdditionRepository Member(
        WorkspaceRepositoryLink link, WorkspaceFeatureRepository row, string featureName, FeatureAdditionStatus status) =>
        new(link.RepositoryId, link.Repository?.RepositoryName ?? "", status)
        {
            Folder = WorkerPath.Normalize(row.WorktreePath),
            Branch = row.PinnedTag ?? (row.IsDetached ? null : featureName),
            ParentBranch = row.ParentBranchName,
            BaseCommit = row.BaseCommitSha,
        };

    private static FeatureAdditionRepository NotAdded(WorkspaceRepositoryLink link, string reason, string message)
    {
        var (status, nextAction) = FeatureAdditionAnswers.OfRepository(reason);
        return new(link.RepositoryId, link.Repository?.RepositoryName ?? "", status) { Reason = reason, NextAction = nextAction, Message = message };
    }

    /// <summary>What the parent read found and did. Null when this call did not read it: the row had the values.</summary>
    private static FeatureAdditionRepository WithParent(
        FeatureAdditionRepository repository, Addition addition, ResolveFeatureBaseWorkerResponse? parent) =>
        parent is null ? repository : repository with
        {
            UsedDefaultBranch = parent.UsedCheckedOutBranch ? FeatureDefaultBranchReasons.CheckedOutBranch
                : parent.UsedDefaultBranch ? addition.NoCandidateReason ?? FeatureDefaultBranchReasons.NoSuchBranch
                : null,
            LocalOnlyCommits = parent.LocalOnlyCommits,
            PublishedParent = parent.Published ? parent.ParentBranch : null,
            UnpublishedParent = parent.ParentNotPublished ? parent.ParentBranch : null,
        };

    private sealed class CreateGitWorktreeWorkerResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("worktreePath")]
        public string? WorktreePath { get; set; }

        [JsonPropertyName("alreadyExisted")]
        public bool AlreadyExisted { get; set; }
    }

    private sealed class ResolveFeatureBaseWorkerResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("refusal")]
        public string? Refusal { get; set; }

        [JsonPropertyName("baseCommit")]
        public string? BaseCommit { get; set; }

        [JsonPropertyName("parentBranch")]
        public string? ParentBranch { get; set; }

        [JsonPropertyName("sourceBranch")]
        public string? SourceBranch { get; set; }

        [JsonPropertyName("detached")]
        public bool Detached { get; set; }

        [JsonPropertyName("tag")]
        public string? Tag { get; set; }

        [JsonPropertyName("usedDefaultBranch")]
        public bool UsedDefaultBranch { get; set; }

        [JsonPropertyName("parentOnOrigin")]
        public bool ParentOnOrigin { get; set; }

        [JsonPropertyName("published")]
        public bool Published { get; set; }

        [JsonPropertyName("parentNotPublished")]
        public bool ParentNotPublished { get; set; }

        [JsonPropertyName("usedCheckedOutBranch")]
        public bool UsedCheckedOutBranch { get; set; }

        [JsonPropertyName("localOnlyCommits")]
        public int? LocalOnlyCommits { get; set; }
    }
}
