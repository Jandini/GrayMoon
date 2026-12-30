using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.Features;

public sealed partial class WorkspaceFeatureOperations(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IServiceScopeFactory scopeFactory,
    IWorkspaceOperationLock operationLock,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceSelectedFeatureContextService selectedContextService,
    IWorkerBridge workerBridge,
    WorkspaceService workspaceService,
    WorkspacePullRequestService workspacePullRequestService,
    IWorkspaceGitChangesMonitoringPause gitChangesMonitoringPause,
    IWorkspaceCapabilitiesResolver capabilitiesResolver,
    IOptions<WorkspaceOptions> workspaceOptions,
    GrayMoon.App.Services.Operations.RemovedContextApprovals removedContextApprovals,
    FeatureAdmissionService admission,
    ILogger<WorkspaceFeatureOperations> logger,
    FeatureFinalizationCoordinator? finalizationCoordinator = null,
    FeatureCodeGraphService? codeGraph = null,
    RepositoryStateFreshness? stateFreshness = null,
    IRepositoryStateDriftMonitor? stateDriftMonitor = null,
    FeatureVersionStage? versionStage = null,
    SyncRecomputeCoalescer? recomputeCoalescer = null,
    WorkspaceGitChangesListening? gitChangesListening = null) : IWorkspaceFeatureOperations
{
    private int MaxParallel => Math.Max(1, workspaceOptions.Value.MaxParallelOperations);

    public Task<CreateFeatureResult> CreateFeatureAsync(
        int workspaceId,
        string featureName,
        WorkspaceFeatureBaseKindApplication baseKind,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool? createCodeGraphIndex = null,
        bool watchCodeGraphBuild = true,
        bool selectAsWorkspaceContext = true,
        ParentPublicationConsent? parentPublicationConsent = null) =>
        RunCreateFeatureAsync(
            workspaceId, featureName, baseKind, repositoryIds: null, progress, cancellationToken, createCodeGraphIndex,
            watchCodeGraphBuild, selectAsWorkspaceContext, parentPublicationConsent);

    public Task<FeatureAdditionResult?> AnswerAdditionWithoutLockAsync(
        int workspaceId, WorkspaceFeatureContextId featureContextId, IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken = default) =>
        admission.AnswerWithoutLockAsync(workspaceId, featureContextId, repositoryIds, cancellationToken);

    public Task<FeatureAdditionResult> AddRepositoriesAsync(
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IReadOnlyCollection<int> repositoryIds,
        bool publishParentBranches,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        admission.AddRepositoriesAsync(workspaceId, featureContextId, repositoryIds, publishParentBranches, progress, cancellationToken);

    public Task<CreateFeatureResult> CreateFeatureWithRepositoriesAsync(
        int workspaceId,
        string featureName,
        IReadOnlyCollection<int> repositoryIds,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool? createCodeGraphIndex = null,
        bool watchCodeGraphBuild = true,
        bool selectAsWorkspaceContext = true,
        ParentPublicationConsent? parentPublicationConsent = null) =>
        RunCreateFeatureAsync(
            workspaceId, featureName, WorkspaceFeatureBaseKindApplication.CurrentWorkspace, repositoryIds, progress, cancellationToken,
            createCodeGraphIndex, watchCodeGraphBuild, selectAsWorkspaceContext, parentPublicationConsent);

    /// <param name="repositoryIds">Null for every repository of the Workspace.</param>
    private async Task<CreateFeatureResult> RunCreateFeatureAsync(
        int workspaceId,
        string featureName,
        WorkspaceFeatureBaseKindApplication baseKind,
        IReadOnlyCollection<int>? repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken,
        bool? createCodeGraphIndex,
        bool watchCodeGraphBuild,
        bool selectAsWorkspaceContext,
        ParentPublicationConsent? parentPublicationConsent)
    {
        var name = (featureName ?? string.Empty).Trim();
        var validationError = FeatureNameValidator.Validate(name);
        if (validationError is not null)
            return FailCreate("InvalidFeatureName", validationError);

        if (baseKind != WorkspaceFeatureBaseKindApplication.CurrentWorkspace)
            return FailCreate("UnsupportedBaseKind", "Only Current Workspace base is supported.");

        var tcs = new TaskCompletionSource<CreateFeatureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationLog = new ParentPublicationLog();
        var overlayKey = WorkspaceJobKeys.RepositoriesOverlayKey(workspaceId);
        var started = operationLock.TryStartStructural(
            workspaceId,
            "create-feature",
            overlayKey,
            "Creating feature...",
            async (op, ct) =>
            {
                var startedAt = logger.FeatureOperationStarted("Create", workspaceId, null, null, name);
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                    var overlayProgress = BindOverlayProgress(op, progress);
                    var indexCodeGraph = createCodeGraphIndex ?? await ShouldIndexCodeGraphByDefaultAsync(workspaceId, linked.Token);
                    var result = await CreateFeatureCoreAsync(
                        workspaceId, name, repositoryIds, overlayProgress, linked.Token, indexCodeGraph, selectAsWorkspaceContext,
                        parentPublicationConsent, publicationLog);
                    result = publicationLog.Complete(result);
                    logger.FeatureOperationFinished(
                        "Create", workspaceId, result.WorkspaceFeatureId, result.ContextId?.Value, name, startedAt,
                        result.Success ? result.Warning is null ? "Succeeded" : "SucceededWithWarning" : result.Condition ?? "Failed",
                        result.Error ?? result.Warning);
                    tcs.TrySetResult(result);
                    // The watch only shows the build in the overlay terminal; without it the build goes on in the Worker.
                    if (result is { Success: true, Warning: null } && indexCodeGraph && watchCodeGraphBuild && result.ContextId is { } createdContextId)
                        await WatchCodeGraphAsync(
                            op, workspaceId, createdContextId, overlayProgress, linked.Token, honorDefinitionSwitch: false);
                }
                catch (OperationCanceledException)
                {
                    // Abort before the intent transaction committed: nothing was created, so this is not a failure.
                    // An Abort after the commit never gets here; CreateFeatureCoreAsync returns NeedsRepair for it.
                    logger.LogInformation("Feature Create was cancelled. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", workspaceId, name);
                    logger.FeatureOperationFinished("Create", workspaceId, null, null, name, startedAt, CreateFeatureResult.CancelledCondition, null);
                    tcs.TrySetResult(publicationLog.Complete(FailCreate(CreateFeatureResult.CancelledCondition, "New feature was cancelled.")));
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Feature Create threw. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", workspaceId, name);
                    logger.FeatureOperationFinished("Create", workspaceId, null, null, name, startedAt, "Exception", ex.Message);
                    tcs.TrySetResult(publicationLog.Complete(FailCreate("Exception", ex.Message)));
                    throw;
                }
            },
            out var operation);

        if (!started)
        {
            logger.LogInformation(
                "Feature Create refused because the Workspace is busy. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                workspaceId, name);
            return FailCreate("WorkspaceBusy", "A Workspace structural operation is already running.");
        }

        CreateFeatureResult created;
        try
        {
            created = await tcs.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (publicationLog.PushesStarted || repositoryIds is not null)
        {
            // The work stops on the same token. Its result names what is on the remote now, and a creation of chosen repositories
            // first takes itself back; an exception would lose both.
            created = await tcs.Task;
        }

        await operation.WhenCompleted;
        return created;
    }

    private async Task<CreateFeatureResult> CreateFeatureCoreAsync(
        int workspaceId,
        string name,
        IReadOnlyCollection<int>? repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken,
        bool createCodeGraphIndex,
        bool selectAsWorkspaceContext,
        ParentPublicationConsent? parentPublicationConsent,
        ParentPublicationLog publicationLog)
    {
        var stageStart = Stopwatch.GetTimestamp();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // First, because a wrong argument changes nothing: a step below removes what an earlier Feature of this name left.
        if (repositoryIds is not null)
        {
            var known = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).Select(l => l.RepositoryId).ToListAsync(cancellationToken);
            var unknown = repositoryIds.Except(known).Order().ToList();
            if (repositoryIds.Count == 0 || unknown.Count > 0)
            {
                return FailCreate("InvalidRepositories", unknown.Count == 0
                    ? "Name at least one repository."
                    : $"This Workspace has no repository with the ID {string.Join(", ", unknown)}.");
            }
        }

        var normalizedName = name.ToLowerInvariant();
        if (await db.WorkspaceFeatures.AnyAsync(f => f.WorkspaceId == workspaceId && f.Name.ToLower() == normalizedName, cancellationToken))
            return FailCreate("DuplicateName", $"A Feature named '{name}' already exists.");

        // A '/' in a name nests the folder (features\team\login) and the Git branch (team/login). A Feature whose name is the
        // folder-path prefix of another would contain the other Feature's worktrees, and Git cannot hold both branches.
        var existingNames = await db.WorkspaceFeatures.AsNoTracking()
            .Where(f => f.WorkspaceId == workspaceId)
            .Select(f => f.Name)
            .ToListAsync(cancellationToken);
        var nestedWith = existingNames.FirstOrDefault(existing => FeatureNamesNest(existing, name));
        if (nestedWith is not null)
        {
            return FailCreate(
                "NestedFeatureName",
                $"'{name}' cannot be used because the Feature '{nestedWith}' already exists and one name would sit inside the other "
                + "(folders and Git branches cannot be nested like that). Choose a name that does not start with the other name and a '/'.");
        }

        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException($"Workspace {workspaceId} was not found.");

        await EnsureManagedFeatureStorageRootAsync(workspace, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        // A Feature removed earlier under this name may have left its folder marked pending deletion; finish that first.
        // Only a marked folder is touched, so a folder the user made there by hand still fails below as before.
        var pendingFolder = await CleanupFeatureFolderForNameAsync(workspaceId, name, onlyIfMarked: true, cancellationToken);
        if (pendingFolder.LeftFolder is not null)
        {
            return FailCreate(
                "FeatureFolderPendingDeletion",
                $"A previous Feature named '{name}' is still being cleaned up because some of its files are in use. "
                + $"Close the programs using {pendingFolder.LeftFolder} or choose another name.");
        }

        // Never build a Feature on a folder that already exists, whoever made it: the new worktrees could overlap its files.
        var takenFolder = await CleanupFeatureFolderForNameAsync(
            workspaceId, name, onlyIfMarked: false, cancellationToken, checkOnly: true);
        if (takenFolder.LeftFolder is not null)
        {
            return FailCreate(
                "FeatureFolderExists",
                $"The folder {takenFolder.LeftFolder} already exists, so a Feature named '{name}' cannot be created. "
                + "Choose another name, or move or delete that folder first.");
        }

        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Include(l => l.Repository)
            .Where(l => l.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return FailCreate("NoRepositories", "Workspace has no repositories.");

        var isScoped = repositoryIds is not null;
        // The Workspace repository is always in: its worktree is the folder of the Feature.
        if (repositoryIds is not null)
            links = [.. links.Where(l => l.Role == WorkspaceRepositoryRole.Workspace || repositoryIds.Contains(l.RepositoryId))];

        var specialContextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        var repoNames = links
            .Select(l => l.Repository?.RepositoryName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .ToList();

        var workspaceRepositoryName = links
            .FirstOrDefault(l => l.Role == WorkspaceRepositoryRole.Workspace)?.Repository?.RepositoryName;
        stageStart = logger.FeatureStageFinished("Create", workspaceId, name, "PreFlight", stageStart, $"Repositories={repoNames.Count}");
        var snapshot = await GetHeadSnapshotAsync(workspace, repoNames, workspaceRepositoryName, name, cancellationToken);
        stageStart = logger.FeatureStageFinished(
            "Create", workspaceId, name, "HeadSnapshot", stageStart,
            $"Repositories={repoNames.Count} Resolved={snapshot.Commits.Count} Collisions={snapshot.BranchCollisions.Count}");
        if (snapshot.Commits.Count != repoNames.Count)
        {
            return FailCreate("HeadCommitsIncomplete", isScoped
                ? $"HEAD could not be read in: {string.Join(", ", repoNames.Where(n => !snapshot.Commits.ContainsKey(n)))}."
                : "Could not resolve HEAD for every Workspace repository.");
        }

        // Validate every repo HEAD before writing any Feature rows (C1).
        foreach (var link in links)
        {
            var repoName = link.Repository!.RepositoryName;
            if (!snapshot.Commits.TryGetValue(repoName, out var sha) || string.IsNullOrWhiteSpace(sha))
                return FailCreate("HeadCommitsIncomplete", $"Missing HEAD for repository '{repoName}'.");
        }

        if (snapshot.BranchCollisions.Count > 0)
        {
            var collisions = snapshot.BranchCollisions
                .OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
                .Select(c => new CreateFeatureBranchCollision
                {
                    RepositoryName = c.Key,
                    Refs = c.Value
                })
                .ToList();
            return new CreateFeatureResult
            {
                Success = false,
                Condition = "BranchExists",
                Error = $"Branch '{name}' already exists in {collisions.Count} of {repoNames.Count} repositories.",
                BranchCollisions = collisions,
                TotalRepositoryCount = repoNames.Count
            };
        }

        // The seed below copies the Workspace's stored state into the Feature. A repository whose checkout is not
        // where that state says it is (a commit, checkout or reset GrayMoon did not see) is synchronized first.
        var storedStateCheck = await SyncRepositoriesWithStaleStoredStateAsync(
            workspaceId, specialContextId, links, snapshot.Commits, snapshot.Branches, snapshot.Tags, progress, cancellationToken);
        stageStart = logger.FeatureStageFinished(
            "Create", workspaceId, name, "StoredStateCheck", stageStart, $"Synchronized={storedStateCheck.Synchronized}");
        if (storedStateCheck.Error is not null)
            return FailCreate("WorkspaceStateNotCurrent", storedStateCheck.Error);

        // Build worktree paths from the already-persisted storage root. Do not call pathResolver
        // inside the intent transaction: it opens a second AppDbContext, and a write through that one
        // would wait for the write lease this transaction holds.
        if (string.IsNullOrWhiteSpace(workspace.ManagedFeatureStorageRoot))
            throw new InvalidOperationException(
                "Feature storage root is not configured. Set it on the Settings page (or connect the Worker so the host user profile can be used as the default).");
        var featureRootPath = WorkerPath.Combine(workspace.ManagedFeatureStorageRoot, name);

        // The last step before the first row: every other refusal comes before anything is published on the remote.
        var parentPublication = await PublishParentBranchesAsync(
            workspaceId, specialContextId, links, snapshot, parentPublicationConsent, publicationLog, progress, cancellationToken);
        stageStart = logger.FeatureStageFinished(
            "Create", workspaceId, name, "ParentPublication", stageStart,
            $"Published={publicationLog.Published.Count} Condition={parentPublication?.Condition ?? "None"}");
        if (parentPublication is not null)
            return parentPublication;

        var now = DateTime.UtcNow;
        var feature = new WorkspaceFeature
        {
            WorkspaceId = workspaceId,
            Name = name,
            LifecycleState = isScoped ? WorkspaceFeatureLifecycleState.CreatingScoped : WorkspaceFeatureLifecycleState.Creating,
            BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace,
            CreatedAt = now,
            UpdatedAt = now
        };

        WorkspaceFeatureContext context;
        WorkspaceFeatureContextId contextId;
        var pendingRows = new List<WorkspaceFeatureRepository>();

        // Feature + context + Pending rows commit together or not at all (C1).
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                db.WorkspaceFeatures.Add(feature);
                await db.SaveChangesAsync(cancellationToken);

                context = new WorkspaceFeatureContext
                {
                    WorkspaceId = workspaceId,
                    Kind = WorkspaceFeatureContextKind.Feature,
                    WorkspaceFeatureId = feature.WorkspaceFeatureId,
                    CreatedAt = now,
                    IsInSync = false
                };
                db.WorkspaceFeatureContexts.Add(context);
                await db.SaveChangesAsync(cancellationToken);

                contextId = new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
                foreach (var link in links)
                {
                    var repoName = link.Repository!.RepositoryName;
                    var sha = snapshot.Commits[repoName];

                    // Parent branch from the same worker snapshot as BaseCommitSha. Detached HEAD -> null
                    // (do not invent a name from mutable Workspace link state).
                    snapshot.Branches.TryGetValue(repoName, out var parentBranch);
                    parentBranch = string.IsNullOrWhiteSpace(parentBranch) ? null : parentBranch.Trim();

                    // Repositories on a tag stay on that tag in the Feature: detached worktree, no Feature branch.
                    snapshot.Tags.TryGetValue(repoName, out var pinnedTag);
                    pinnedTag = string.IsNullOrWhiteSpace(pinnedTag) ? null : pinnedTag.Trim();

                    // A read-only Source joins the Feature as a snapshot: detached at the commit it had in the same
                    // worker snapshot, with no Feature branch. The branch it was on is kept for display only. The
                    // Workspace repository is never read-only: it always gets a Feature branch.
                    var isReferenceSnapshot = link.IsReference && link.Role != WorkspaceRepositoryRole.Workspace;

                    var row = new WorkspaceFeatureRepository
                    {
                        WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
                        WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                        // The Workspace-role repository's worktree is the Feature root itself (D10).
                        WorktreePath = link.Role == WorkspaceRepositoryRole.Workspace
                            ? featureRootPath
                            : WorkerPath.Combine(featureRootPath, repoName),
                        BaseCommitSha = sha,
                        ParentBranchName = pinnedTag == null && !isReferenceSnapshot ? parentBranch : null,
                        PinnedTag = pinnedTag,
                        IsReferenceSnapshot = isReferenceSnapshot,
                        SourceBranchName = isReferenceSnapshot && pinnedTag == null ? parentBranch : null,
                        CreatedAt = now,
                        State = WorkspaceFeatureRepositoryState.Pending
                    };
                    db.WorkspaceFeatureRepositories.Add(row);
                    pendingRows.Add(row);
                }

                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }

        stageStart = logger.FeatureStageFinished("Create", workspaceId, name, "IntentTransaction", stageStart);

        // From here on, the Feature + context + Pending rows already committed above are real DB state -
        // any exception (including the user pressing the overlay's Abort button, which cancels
        // cancellationToken) must not leave LifecycleState stuck at Creating forever with no way for the
        // Feature selector to open or remove it. Treat it exactly like a partial per-repo failure: mark
        // NeedsRepair and hand back a NeedsRepair result so CreateFeatureModal opens Status and repair
        // (Retry re-attempts the repos that are not Ready; Roll back/Remove clean up). A creation of chosen repositories
        // takes itself back instead (TakeBackCreationAsync), and its state CreatingScoped already says what a leftover is.
        //
        // The Worker releases its deferred checkout syncs shortly after the last worktree exists, before the seed
        // below has run. Armed from here to the end of the method (including the failure write), the barrier keeps
        // those syncs from racing the seed; it is in memory only, so it cannot outlive a crash.
        using var finalizationBarrier = finalizationCoordinator?.Arm(contextId.Value);

        // No file watcher and no status scan of this context while its worktrees are checked out. The context
        // exists from the transaction above, so the watcher keepalive and the audit reached it mid-checkout: the
        // watchers overflowed and git status read half-written trees whose result was thrown away (27,287 changed
        // paths in one repository, logs of 2026-11-25), on a machine where a git process costs over a second.
        // Released when the last worktree exists, and by the using on every other way out.
        using var monitoringPause = gitChangesMonitoringPause.Pause(workspaceId, contextId.Value);
        // What became of each repository, for the receipt of a creation of chosen repositories.
        var repositories = new ConcurrentBag<FeatureAdditionRepository>();
        CreateFeatureResult WithRepositories(CreateFeatureResult result) => isScoped && result.Success
            ? result with
            {
                Repositories = [.. repositories.OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase)],
                RootFolder = WorkerPath.Normalize(featureRootPath),
            }
            : result;
        // Set once the version stage has taken over: it then releases the hold on the Checkout syncs, not this method.
        var versionStageStarted = false;
        string? indexWarning = null;
        try
        {
            // The Worker keeps the Checkout sync of each new worktree back while worktrees are created and released
            // them 500 ms after the last one: 40 GitVersion runs beside the 40 of the version step below (53 to
            // 59 s, logs of 2026-11-25). Held until that step has ended; released in the finally on every way out.
            await SetWorktreeHookSyncHoldAsync(contextId, hold: true, cancellationToken);
            var anyFailure = 0;
            string? rootError = null;
            var createCompleted = 0;
            var createTotal = pendingRows.Count;
            var rowTarget = new FeatureAdmissionService.RowTarget(
                "Create", workspaceId, specialContextId, name,
                (await capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).ToRepositoryOperationCapabilities());
            using var gate = new SemaphoreSlim(MaxParallel);
            var rootRow = pendingRows.SingleOrDefault(r => links.First(l => l.WorkspaceRepositoryId == r.WorkspaceRepositoryId).Role == WorkspaceRepositoryRole.Workspace);
            var sourceRows = pendingRows.Where(r => r != rootRow).ToList();
            Func<WorkspaceFeatureRepository, Task> createRowAsync = async row =>
            {
                var queuedAt = Stopwatch.GetTimestamp();
                await gate.WaitAsync(cancellationToken);
                var gateWaitMs = FeatureOperationLog.ElapsedMs(queuedAt);
                try
                {
                    var link = links.First(l => l.WorkspaceRepositoryId == row.WorkspaceRepositoryId);
                    // One Source that fails does not fail a creation of chosen repositories: it stays in the state of an addition.
                    var staysAdmitting = isScoped && row != rootRow;
                    var outcome = await admission.CompleteRowAsync(
                        rowTarget, row, link,
                        staysAdmitting ? WorkspaceFeatureRepositoryState.Pending : WorkspaceFeatureRepositoryState.NeedsRepair,
                        isMemberWithWorktree: true,
                        cancellationToken);
                    if (outcome.Error is not null && !staysAdmitting)
                        Interlocked.Exchange(ref anyFailure, 1);
                    if (row == rootRow)
                        rootError = outcome.Error;
                    var described = FeatureAdmissionService.Describe(link, row, name, outcome);
                    repositories.Add(described with
                    {
                        // The name is taken now, so the same creation would be refused.
                        NextAction = described.NextAction == FeatureAdditionNextActions.RetrySameCall ? FeatureAdditionNextActions.AddRepositories : described.NextAction,
                        IsAddedAutomatically = repositoryIds?.Contains(link.RepositoryId) == false,
                    });
                    logger.FeatureRepositoryTiming(
                        "Create", workspaceId, name, link.Repository?.RepositoryName,
                        gateWaitMs, outcome.PathMs, outcome.WorkerMs, outcome.DbMs,
                        FeatureOperationLog.ElapsedMs(queuedAt),
                        outcome.Error is null ? "Ready" : "Failed");
                }
                finally
                {
                    var done = Interlocked.Increment(ref createCompleted);
                    progress.Report(
                        $"Created feature in {done} of {createTotal} repositories",
                        done,
                        createTotal);
                    gate.Release();
                }
            };

            // D10: the Workspace-role root worktree is created alone and first; Source worktrees live
            // inside it. A root failure skips the fan-out, and the exit below makes every Source row NeedsRepair.
            if (rootRow != null)
                await createRowAsync(rootRow);
            stageStart = logger.FeatureStageFinished("Create", workspaceId, name, "RootWorktree", stageStart, rootRow == null ? "NoRoot" : "Root");
            if (anyFailure == 0)
                await Task.WhenAll(sourceRows.Select(createRowAsync));
            stageStart = logger.FeatureStageFinished(
                "Create", workspaceId, name, "SourceWorktrees", stageStart,
                $"Sources={sourceRows.Count} MaxParallel={MaxParallel} Failed={anyFailure}");

            // The worktrees that could be created exist. The end of the pause asks for one scan, which starts their
            // watchers and reads their state now, instead of at the next keepalive up to
            // WatcherRenewalIntervalMinutes later.
            monitoringPause.Dispose();

            if (anyFailure != 0)
            {
                return isScoped
                    ? await TakeBackCreationAsync(contextId, feature.WorkspaceFeatureId, rootError ?? "The worktree of the Workspace repository failed to create.")
                    : await FailCreatedFeatureAsync(feature.WorkspaceFeatureId, contextId, "One or more worktrees failed to create.");
            }

            await using (var finalizeDb = await dbContextFactory.CreateDbContextAsync(cancellationToken))
            {
                var trackedFeature = await finalizeDb.WorkspaceFeatures
                    .FirstAsync(f => f.WorkspaceFeatureId == feature.WorkspaceFeatureId, cancellationToken);
                progress?.Report(new OperationProgress("Seeding Feature projections..."));
                await SeedInitialFeatureProjectionsAsync(finalizeDb, workspaceId, contextId, name, cancellationToken);
                stageStart = logger.FeatureStageFinished("Create", workspaceId, name, "SeedProjections", stageStart);

                trackedFeature.LifecycleState = WorkspaceFeatureLifecycleState.Ready;
                trackedFeature.LastError = null;
                trackedFeature.UpdatedAt = DateTime.UtcNow;
                await finalizeDb.SaveChangesAsync(cancellationToken);
            }

            // Every repository of a new Feature is on its branch point, the one case where the effective version needs
            // the Worker and the package registry. The Feature is usable without that answer, so the stage runs after
            // this operation has ended (FeatureVersionStage): it keeps the finalization barrier and the hold on the
            // Checkout syncs until it is done, and Update, Push and Prepare wait for it in their start check. A host
            // without the stage service decides the versions here, before the operation ends.
            if (versionStage is not null)
            {
                versionStage.Start(workspaceId, contextId, name);
                versionStageStarted = true;
                stageStart = logger.FeatureStageFinished("Create", workspaceId, name, "EffectiveVersions", stageStart, "Background");
            }
            else
            {
                progress?.Report(new OperationProgress("Verifying published packages..."));
                await ResolveInitialEffectiveVersionsAsync(workspaceId, contextId, name, progress, cancellationToken);
                stageStart = logger.FeatureStageFinished("Create", workspaceId, name, "EffectiveVersions", stageStart);
                await SetWorktreeHookSyncHoldAsync(contextId, hold: false, CancellationToken.None);
            }

            // Only the New Feature dialog selects the new Feature; an MCP create leaves the person's selection as it is.
            if (selectAsWorkspaceContext)
                await selectedContextService.SetSelectedAsync(workspaceId, contextId, cancellationToken);
            if (createCodeGraphIndex)
                indexWarning = await InitializeCodeGraphAsync(workspaceId, contextId, progress, cancellationToken, honorDefinitionSwitch: false);
            await WriteMcpContextFilesAsync(workspaceId, cancellationToken);
            progress?.Report(new OperationProgress($"Feature '{name}' is ready."));
            return WithRepositories(new CreateFeatureResult
            {
                Success = true,
                Warning = indexWarning,
                ContextId = contextId,
                WorkspaceFeatureId = feature.WorkspaceFeatureId
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Feature Create failed after the Feature was saved. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", workspaceId, name);
            var error = DescribeOperationFailure(ex, "Create feature");
            return isScoped
                ? WithRepositories(await TakeBackCreationAsync(contextId, feature.WorkspaceFeatureId, error, indexWarning))
                : await FailCreatedFeatureAsync(
                    feature.WorkspaceFeatureId, contextId, indexWarning is null ? error : $"{error.Trim().TrimEnd('.')}. {indexWarning}");
        }
        finally
        {
            if (!versionStageStarted)
                await SetWorktreeHookSyncHoldAsync(contextId, hold: false, CancellationToken.None);
        }
    }

    /// <summary>
    /// A creation of the whole Workspace that stops after its rows were saved: the Feature needs repair, and so does each
    /// repository that is not a member. A row that stayed Pending would say "being added", and Repair would call the Feature
    /// Ready without it. Both writes are one transaction. No token: an Abort is one of the reasons, and the Feature must
    /// not stay in Creating.
    /// </summary>
    private async Task<CreateFeatureResult> FailCreatedFeatureAsync(int featureId, WorkspaceFeatureContextId contextId, string error)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.State != WorkspaceFeatureRepositoryState.Ready)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, WorkspaceFeatureRepositoryState.NeedsRepair), CancellationToken.None);
        await db.WorkspaceFeatures
            .Where(f => f.WorkspaceFeatureId == featureId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(f => f.LifecycleState, WorkspaceFeatureLifecycleState.NeedsRepair)
                .SetProperty(f => f.LastError, error)
                .SetProperty(f => f.UpdatedAt, DateTime.UtcNow), CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return new CreateFeatureResult
        {
            Success = false,
            Condition = "NeedsRepair",
            Error = error,
            ContextId = contextId,
            WorkspaceFeatureId = featureId
        };
    }

    /// <summary>
    /// Sets or releases this Feature's hold on the Worker's deferred Checkout syncs. Never fails Create: the hold only
    /// decides when those syncs run. A release that does not reach the Worker is logged, and the Worker ends the hold
    /// by itself after ten minutes.
    /// </summary>
    private async Task SetWorktreeHookSyncHoldAsync(WorkspaceFeatureContextId contextId, bool hold, CancellationToken cancellationToken)
    {
        try
        {
            var response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.HoldWorktreeHookSyncs,
                new { key = FeatureVersionStage.HoldKey(contextId), hold },
                cancellationToken);
            if (!response.Success)
                logger.LogWarning(
                    "Worker did not {Action} the hold on Checkout syncs for context {ContextId}: {Error}",
                    hold ? "set" : "release", contextId.Value, response.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Could not {Action} the hold on Checkout syncs for context {ContextId}.", hold ? "set" : "release", contextId.Value);
        }
    }

    /// <summary>
    /// Resolves the effective versions of a Feature that was just seeded, in a scope of its own. The Feature is
    /// complete without them: when the Worker or a registry cannot answer, the failure is logged, Create still
    /// succeeds, and the recompute after the next state write resolves them as it does for every context.
    /// </summary>
    private async Task ResolveInitialEffectiveVersionsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string featureName,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var resolver = scope.ServiceProvider.GetRequiredService<GrayMoon.App.Services.Versions.EffectiveVersionResolver>();
            await resolver.ResolveAsync(workspaceId, contextId, repositoryIds: null, bypassCache: false, cancellationToken, progress);
            // As the version stage does: the seed left the dependency badges pending until the versions are known.
            if (scope.ServiceProvider.GetService<GrayMoon.App.Services.Workspaces.WorkspaceStateRecomputeScope>() is { } recompute)
                await recompute.RecomputeDependencyStatsAsync(workspaceId, contextId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Effective versions were not resolved at the end of Feature Create; the next recompute resolves them. WorkspaceId={WorkspaceId} ContextId={ContextId} FeatureName={FeatureName}",
                workspaceId, contextId.Value, featureName);
        }
    }

    public async Task<RemoveFeaturePlan> AnalyzeRemoveFeatureAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default,
        IProgress<OperationProgress>? progress = null)
    {
        var info = await contextResolver.GetRequiredAsync(featureContextId, cancellationToken: cancellationToken);
        if (info.IsSpecialWorkspace)
            return new RemoveFeaturePlan { Success = false, Error = "Cannot remove the special Workspace context." };

        var specialContextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(info.WorkspaceId, cancellationToken);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureRepositories
            .AsNoTracking()
            .Include(r => r.WorkspaceRepository)!.ThenInclude(l => l!.Repository)
            // A Removed row's worktree is already unregistered; never analysed as if still live (D2).
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value
                && r.State != WorkspaceFeatureRepositoryState.Removed)
            .ToListAsync(cancellationToken);

        var states = await db.WorkspaceRepositoryContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == featureContextId.Value)
            .ToListAsync(cancellationToken);

        // Refresh PR state live for this Feature's own repos (never the shared Workspace link or
        // legacy PR row - see §17) before classifying, so "Completed" reflects today's GitHub state
        // rather than a stale cached row. A failed refresh for any repo makes PR state Unknown for
        // the whole analysis; it is never silently treated as "no pull request".
        var branchByRepositoryId = rows
            .Where(r => r.WorkspaceRepository != null)
            .ToDictionary(
                r => r.WorkspaceRepository!.RepositoryId,
                r => states.FirstOrDefault(s => s.WorkspaceRepositoryId == r.WorkspaceRepositoryId)?.BranchName
                    ?? (r.IsDetached ? null : info.FeatureName));

        var (pullRequestStatusUnknown, mergedHeadShaByRepositoryId) = await RefreshPullRequestsForRemoveAnalysisAsync(
            info.WorkspaceId, featureContextId.Value, branchByRepositoryId, cancellationToken);

        var prs = await db.WorkspaceRepositoryContextPullRequests
            .AsNoTracking()
            .Where(p => p.WorkspaceFeatureContextId == featureContextId.Value)
            .ToListAsync(cancellationToken);

        var planSlots = new RemoveFeatureRepositoryPlan[rows.Count];
        var probeCompleted = 0;
        var probeTotal = rows.Count;
        using (var gate = new SemaphoreSlim(MaxParallel))
        {
            var probeTasks = rows.Select(async (row, index) =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var state = states.FirstOrDefault(s => s.WorkspaceRepositoryId == row.WorkspaceRepositoryId);
                    var pr = prs.FirstOrDefault(p => p.WorkspaceRepositoryId == row.WorkspaceRepositoryId);
                    var mainPath = await pathResolver.GetRepositoryPathAsync(
                        specialContextId, row.WorkspaceRepositoryId, cancellationToken);
                    // The Feature branch itself, not whatever happens to be checked out right now
                    // (09 SB-2): Remove always deletes this name, so the analysis must judge it, even
                    // when the worktree has drifted to another branch or a detached commit.
                    var featureBranchName = row.IsDetached ? null : info.FeatureName;
                    var disk = await InspectWorktreeDiskStatusAsync(
                        mainPath, row.WorktreePath, row.WorkspaceRepository?.DefaultBranchName, featureBranchName,
                        row.WorkspaceRepository?.Role == WorkspaceRepositoryRole.Workspace ? RepositoryFoldersIn(row, rows) : null, cancellationToken);
                    // The changes come from the same inspection. A separate GetGitChangeStatus per repository ran
                    // git status a second time, on a machine where a git process costs over a second.
                    var live = FeatureWorktreeLiveStatus.From(disk);

                    // The live current branch, from the Worker; null when detached or when disk status
                    // is itself Unknown (09 SB-2). Drift is judged against this, never against the
                    // cached database state, which can be stale.
                    var checkedOutBranch = disk.StatusUnknown ? null : disk.Branch;
                    // Without a folder that git can read there is no current branch to compare.
                    var isOffFeatureBranch = featureBranchName != null && !disk.StatusUnknown && disk.Exists && !disk.IsUnregisteredFolder
                        && !string.Equals(checkedOutBranch, featureBranchName, StringComparison.Ordinal);

                    var repositoryId = row.WorkspaceRepository?.RepositoryId;
                    string? mergedHeadSha = null;
                    if (pr?.MergedAt is not null
                        && repositoryId is int repoId
                        && mergedHeadShaByRepositoryId.TryGetValue(repoId, out var headSha))
                        mergedHeadSha = headSha;

                    planSlots[index] = new RemoveFeatureRepositoryPlan
                    {
                        WorkspaceRepositoryId = row.WorkspaceRepositoryId,
                        RepositoryName = row.WorkspaceRepository?.Repository?.RepositoryName ?? "",
                        WorktreePath = row.WorktreePath,
                        WorktreeExists = disk.Exists,
                        WorktreeStatusUnknown = disk.StatusUnknown,
                        BranchName = state?.BranchName ?? (row.IsDetached ? null : info.FeatureName),
                        // Without a Feature branch the live HEAD alone tells whether commits were added there
                        // (IsUnchangedDetachedCheckout); the recorded commit must not stand in for it.
                        HeadCommit = live.HeadCommit ?? (row.IsDetached ? null : state?.HeadCommit),
                        HasUncommittedChanges = live.HasUncommittedChanges,
                        HasStagedChanges = live.HasStagedChanges,
                        HasConflicts = live.HasConflicts,
                        WorkingTreeFingerprint = disk.WorkingTreeFingerprint,
                        Changes = disk.Changes,
                        DiscardUnavailableReason = disk.DiscardUnavailableReason,
                        IsUnregisteredFolder = disk.IsUnregisteredFolder,
                        IsRemovalLeftover = disk.IsRemovalLeftover,
                        LiveStatusEstablished = live.LiveStatusEstablished,
                        OutgoingCommits = disk.StatusUnknown ? null : disk.AheadOfUpstream,
                        HasUpstream = disk.HasUpstream == true,
                        AheadOfDefault = disk.StatusUnknown ? null : disk.AheadOfDefault,
                        PullRequestNumber = pr?.PullRequestNumber,
                        PullRequestState = pr?.State,
                        PullRequestMerged = pr?.MergedAt is not null,
                        IsLocked = disk.IsLocked,
                        LockReason = disk.LockReason,
                        Warning = ComposeRemoveWarning(row, live, disk),
                        IsReferenceSnapshot = row.IsReferenceSnapshot,
                        IsPinnedToTag = row.PinnedTag != null,
                        BaseCommitSha = row.BaseCommitSha,
                        FeatureBranchName = featureBranchName,
                        CheckedOutBranch = checkedOutBranch,
                        IsOffFeatureBranch = isOffFeatureBranch,
                        FeatureBranchExists = disk.StatusUnknown ? null : disk.FeatureBranchExists,
                        FeatureBranchAheadOfDefault = disk.StatusUnknown ? null : disk.FeatureBranchAheadOfDefault,
                        FeatureBranchHasUpstream = disk.StatusUnknown ? null : disk.FeatureBranchHasUpstream,
                        FeatureBranchAheadOfUpstream = disk.StatusUnknown ? null : disk.FeatureBranchAheadOfUpstream,
                        FeatureBranchSha = disk.StatusUnknown ? null : disk.FeatureBranchSha,
                        MergedPullRequestHeadSha = mergedHeadSha
                    };
                }
                finally
                {
                    var done = Interlocked.Increment(ref probeCompleted);
                    progress.Report($"Checked {done} of {probeTotal} repositories", done, probeTotal);
                    gate.Release();
                }
            });
            await Task.WhenAll(probeTasks);
        }

        var plans = planSlots.ToList();
        var classification = Classify(plans);
        var safe = IsAutomaticallySafe(classification, pullRequestStatusUnknown, plans);

        return new RemoveFeaturePlan
        {
            Success = true,
            Classification = classification,
            Repositories = plans,
            IsAutomaticallySafe = safe,
            PullRequestStatusUnknown = pullRequestStatusUnknown,
            Summary = $"{plans.Count} repositories; classification={classification}"
        };
    }

    private async Task<(bool Unknown, IReadOnlyDictionary<int, string?> HeadShaByRepositoryId)> RefreshPullRequestsForRemoveAnalysisAsync(
        int workspaceId,
        int featureContextId,
        IReadOnlyDictionary<int, string?> branchByRepositoryId,
        CancellationToken cancellationToken)
    {
        var mergedHeadShaByRepositoryId = new Dictionary<int, string?>();
        try
        {
            var outcomes = await workspacePullRequestService.RefreshContextPullRequestsAsync(
                workspaceId, featureContextId, branchByRepositoryId, force: false, cancellationToken,
                mergedHeadShaByRepositoryId);
            return (outcomes.Values.Any(o => o == PullRequestRefreshOutcome.Failed), mergedHeadShaByRepositoryId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Pull request refresh failed for Feature remove analysis.");
            return (true, mergedHeadShaByRepositoryId);
        }
    }

    /// <summary>
    /// Drops the Feature's rows after its worktrees are gone. Does not synchronize the Workspace and does not
    /// take the Workspace lock: the status refresh is a separate operation started when the user leaves.
    /// ParentBranchName / SourceBranchName is provenance only and must never drive a checkout here.
    /// </summary>
    private async Task<OperationResult> FinalizeFeatureRemovalAsync(
        WorkspaceFeatureContextId featureContextId,
        WorkspaceFeatureContextInfo info,
        RemovalRun run,
        CancellationToken cancellationToken)
    {
        var selected = await selectedContextService.GetSelectedAsync(info.WorkspaceId, cancellationToken);
        if (selected?.Value == featureContextId.Value)
            await selectedContextService.SetSelectedAsync(info.WorkspaceId, run.SpecialContextId, cancellationToken);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        await removedContextApprovals.DeleteFeatureAsync(db, info.WorkspaceId, featureContextId, async () =>
        {
            // Deletes every row for this context, including any already-Removed row from an earlier
            // partial remove - the whole Feature is gone now. Nothing is tracked by this DbContext, so removing
            // the context below cannot cascade-delete these rows a second time.
            await db.WorkspaceFeatureRepositories
                .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
                .ExecuteDeleteAsync(cancellationToken);

            var context = await db.WorkspaceFeatureContexts
                .FirstAsync(c => c.WorkspaceFeatureContextId == featureContextId.Value, cancellationToken);
            var feature = await db.WorkspaceFeatures
                .FirstAsync(f => f.WorkspaceFeatureId == info.WorkspaceFeatureId, cancellationToken);

            // Feature-context-scoped data (WorkspaceProjects, their dependencies, file-line statuses) is
            // owned solely by this context and must be dropped with it. Never run this for the special
            // Workspace context: those rows are shared and have no context id to isolate them.
            if (context.Kind == WorkspaceFeatureContextKind.Feature)
                await DeleteContextScopedProjectDataAsync(db, featureContextId.Value, cancellationToken);

            db.WorkspaceFeatureContexts.Remove(context);
            db.WorkspaceFeatures.Remove(feature);
            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);

        // The context is gone: what was remembered about the order of its reports goes with it.
        stateFreshness?.ForgetContext(featureContextId);
        stateDriftMonitor?.ForgetContext(featureContextId);
        recomputeCoalescer?.Forget($"{info.WorkspaceId}:{featureContextId.Value}");
        gitChangesListening?.ForgetContext(featureContextId.Value);

        return OperationResult.Ok() with
        {
            RemoveFeatureReport = run.Report,
            RemoveFeaturePendingDeletionFolder = run.PendingDeletionFolder,
            RemoveFeatureKeptFolder = run.KeptFolder,
            Warnings = run.KeptFolder is null ? null : [run.KeptFolder.Message],
            Outcome = run.Outcome,
        };
    }

    /// <summary>
    /// Drops the <c>RepositoryBranches</c> row of a branch git just deleted. Runs in its own DI scope
    /// (own DbContext), because the work per repository runs in parallel. A failed write is logged and left to the next branch refresh. Call only after git confirmed the delete: a kept or failed delete leaves the branch, so its row stays.
    /// </summary>
    private async Task RemovePersistedBranchAsync(int workspaceRepositoryId, string branchName, bool isRemote, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<RepositoryBranchWriter>();
            await writer.RemoveBranchAsync(workspaceRepositoryId, branchName, isRemote, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Could not remove deleted {Kind} branch {Branch} for WorkspaceRepository {WorkspaceRepositoryId}.",
                isRemote ? "remote" : "local", branchName, workspaceRepositoryId);
        }
    }

    /// <summary>
    /// Deletes the folder of a Feature that no longer has worktrees (<c>{ManagedFeatureStorageRoot}\{featureName}</c>), or
    /// has the Worker mark it pending deletion while something still holds it. With <paramref name="onlyIfMarked"/>, only a
    /// folder already marked pending deletion is touched. Returns the folder when it was left marked, and the folder with a
    /// text for the person when it was kept or nobody knows; neither when it is gone, was not ours to touch, or the Workspace
    /// has no managed storage root. With <paramref name="isFeatureGone"/> the text does not send the person back to it;
    /// <paramref name="nextStep"/> says what comes after the person looked at a folder nobody knows.
    /// <paramref name="removedWorktreePaths"/> are the worktrees whose removal the Worker confirmed in this run: it keeps any
    /// other folder that is no longer connected to its repository, because that one may hold work.
    /// </summary>
    private async Task<(string? LeftFolder, KeptFeatureFolder? Kept)> CleanupFeatureFolderForNameAsync(
        int workspaceId,
        string? featureName,
        bool onlyIfMarked,
        CancellationToken cancellationToken,
        bool checkOnly = false,
        IReadOnlyCollection<string>? removedWorktreePaths = null,
        bool isFeatureGone = false,
        string? nextStep = null)
    {
        if (string.IsNullOrWhiteSpace(featureName))
            return default;

        string? storageRoot;
        string workspaceName;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var workspace = await db.Workspaces.AsNoTracking()
                .Where(w => w.WorkspaceId == workspaceId)
                .Select(w => new { w.Name, w.ManagedFeatureStorageRoot })
                .FirstOrDefaultAsync(cancellationToken);
            storageRoot = workspace?.ManagedFeatureStorageRoot;
            workspaceName = workspace?.Name ?? "";
        }

        // Never touch the legacy drive-root location; GrayMoon only cleans folders under its managed storage root.
        if (string.IsNullOrWhiteSpace(storageRoot) || WorkerPath.IsLegacyWindowsDriveRootGraymoonPath(storageRoot))
            return default;

        var featureRootPath = WorkerPath.Combine(storageRoot, featureName);
        var (outcome, message, errorCode) = await CleanupFeatureFolderAsync(storageRoot, featureRootPath, workspaceName, featureName, onlyIfMarked, cancellationToken, checkOnly, removedWorktreePaths);
        if (nextStep is not null && message is not null && errorCode == OperationReasonCodes.DisconnectedFolder)
            message = WithNextStep(message, nextStep);
        var said = outcome switch
        {
            CleanupOutcomeRefused => $"The Feature folder {featureRootPath} was kept. {message}",
            null => $"Whether the Feature folder {featureRootPath} was deleted could not be checked. {WhyNoAnswer(message)}"
                + (isFeatureGone ? " If it is still there, look at it and delete it yourself." : ""),
            _ => null,
        };
        return (
            outcome == (checkOnly ? CleanupOutcomePresent : CleanupOutcomePendingDeletion) ? featureRootPath : null,
            said is null ? null : new KeptFeatureFolder(featureRootPath, said));
    }

    /// <summary>
    /// The reason in a text that also names something the person has to look at. The message corner leaves out a text that says
    /// the Worker is not connected, because the Worker card says it, and what is named here would go with it.
    /// </summary>
    private static string WhyNoAnswer(string? error) =>
        string.IsNullOrWhiteSpace(error) || MessageText.IsWorkerUnavailable(error) ? "The Worker did not answer." : $"{error.Trim().TrimEnd('.')}.";

    /// <summary>
    /// Asks the Worker to start a CodeGraph index for a Feature that just became Ready. Repair honors the definition
    /// switch. Create passes <paramref name="honorDefinitionSwitch"/> false when an index was asked for (the dialog's
    /// checkbox, or the default rule for a Create nobody chose for).
    /// Optional: never throws, never fails the operation; the Feature is already Ready, so not even an Abort here may
    /// turn it into a failure. Returns the warning for the person when the definition of the Feature cannot be read; any
    /// other failure is only logged.
    /// </summary>
    private async Task<string?> InitializeCodeGraphAsync(
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken,
        bool honorDefinitionSwitch = true)
    {
        if (codeGraph is null)
            return null;

        try
        {
            var start = await codeGraph.InitializeAsync(
                workspaceId, featureContextId, progress, cancellationToken, honorDefinitionSwitch);
            return start.Outcome == FeatureCodeGraphService.DefinitionUnreadable ? start.Message : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CodeGraph init failed. WorkspaceId={WorkspaceId} ContextId={ContextId}", workspaceId, featureContextId.Value);
            return null;
        }
    }

    /// <summary>
    /// The CodeGraph default of a Create nobody chose for (<c>gm_feature_create</c>): the rule the New Feature dialog
    /// ticks its checkbox by (<see cref="FeatureCodeGraphService.ShouldIndexByDefaultAsync"/>). CodeGraph is optional:
    /// a host check that throws is logged and the Feature is created without an index.
    /// </summary>
    private async Task<bool> ShouldIndexCodeGraphByDefaultAsync(int workspaceId, CancellationToken cancellationToken)
    {
        if (codeGraph is null)
            return false;

        try
        {
            var index = await codeGraph.ShouldIndexByDefaultAsync(workspaceId, cancellationToken);
            logger.LogInformation(
                "Feature Create CodeGraph default: {Index}. WorkspaceId={WorkspaceId}", index ? "index" : "no index", workspaceId);
            return index;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not tell whether to index CodeGraph; the Feature is created without an index. WorkspaceId={WorkspaceId}", workspaceId);
            return false;
        }
    }

    /// <summary>
    /// When the Workspace is open to AI agents, writes <c>.graymoon/context.json</c> into the new or repaired Feature
    /// root (and refreshes the others), so an agent started there knows its workspace and context ids. Optional like
    /// CodeGraph: never throws, since the Feature is already Ready; a failure is logged.
    /// </summary>
    private async Task WriteMcpContextFilesAsync(int workspaceId, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            if (!await db.Workspaces.AnyAsync(w => w.WorkspaceId == workspaceId && w.McpEnabled, cancellationToken))
                return;

            await using var scope = scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<GrayMoon.App.Services.Mcp.McpWorkspaceSetup>() is not { } setup)
                return;
            foreach (var problem in await setup.WriteContextFilesAsync(workspaceId, cancellationToken))
                logger.LogWarning("AI agent context file: {Problem}", problem);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Writing the AI agent context files failed. WorkspaceId={WorkspaceId}", workspaceId);
        }
    }

    /// <summary>
    /// Shows the Feature's CodeGraph index build in the overlay terminal until it ends. The overlay offers Background
    /// instead of Abort: it leaves the build running on the Worker and lets the operation finish. Optional like the
    /// rest of CodeGraph: never throws, since the Feature is already Ready.
    /// </summary>
    private async Task WatchCodeGraphAsync(
        IWorkspaceLockedOperation op,
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken,
        bool honorDefinitionSwitch = true)
    {
        if (codeGraph is null)
            return;

        try
        {
            await op.RunBackgroundableAsync(async background =>
            {
                using var watch = CancellationTokenSource.CreateLinkedTokenSource(background, cancellationToken);
                await codeGraph.WatchInitializeAsync(
                    workspaceId, featureContextId, progress, watch.Token, honorDefinitionSwitch);
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Watching the CodeGraph index build failed. WorkspaceId={WorkspaceId} ContextId={ContextId}", workspaceId, featureContextId.Value);
        }
    }

    /// <summary>
    /// Removes the Feature root's CodeGraph index before its worktrees are removed. A failure is logged only: the Feature
    /// folder goes anyway, and a file still held open leaves it pending deletion like any other.
    /// </summary>
    private async Task UninitializeCodeGraphAsync(
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (codeGraph is null)
            return;

        try
        {
            await codeGraph.UninitializeAsync(workspaceId, featureContextId, progress, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "CodeGraph uninit failed. WorkspaceId={WorkspaceId} ContextId={ContextId}", workspaceId, featureContextId.Value);
        }
    }

    /// <summary>App-side shape of the Worker's CleanupFeatureFolder response.</summary>
    private sealed class CleanupFeatureFolderResult
    {
        public string? Outcome { get; set; }
        public int RemainingFileCount { get; set; }
        public string? ErrorCode { get; set; }
        public string? Message { get; set; }
    }

    /// <summary>True when one Feature name is the other followed by '/' (case-insensitive), so one folder and branch would contain the other.</summary>
    internal static bool FeatureNamesNest(string first, string second)
    {
        var a = first.Trim().Trim('/');
        var b = second.Trim().Trim('/');
        return a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase)
            || b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);
    }

    private const string CleanupOutcomeRemoved = "Removed";
    private const string CleanupOutcomePendingDeletion = "PendingDeletion";
    private const string CleanupOutcomePresent = "Present";
    private const string CleanupOutcomeRefused = "Refused";

    /// <summary>
    /// Asks the Worker to delete a Feature's leftover folder, or mark it pending deletion when files are still in use.
    /// Returns the Worker's outcome name with its reason, or null with the error when the Worker could not be asked (logged;
    /// never thrown).
    /// </summary>
    private async Task<(string? Outcome, string? Message, string? ErrorCode)> CleanupFeatureFolderAsync(
        string featureStorageRoot,
        string featureRootPath,
        string workspaceName,
        string featureName,
        bool onlyIfMarked,
        CancellationToken cancellationToken,
        bool checkOnly = false,
        IReadOnlyCollection<string>? removedWorktreePaths = null)
    {
        try
        {
            var response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.CleanupFeatureFolder,
                new
                {
                    featureStorageRoot,
                    featureRootPath,
                    workspaceName,
                    featureName,
                    retry = true,
                    onlyIfMarked,
                    checkOnly,
                    removedWorktreePaths
                },
                cancellationToken);
            var result = response.Success
                ? WorkerResponseJson.DeserializeWorkerResponse<CleanupFeatureFolderResult>(response.Data)
                : null;
            if (result?.Outcome is null)
            {
                logger.LogWarning(
                    "CleanupFeatureFolder failed for {FeatureRootPath}: {Error}",
                    featureRootPath, FeatureOperationLog.Redact(response.Error));
                return (null, FeatureOperationLog.Redact(response.Error), null);
            }

            if (result.Outcome == CleanupOutcomeRefused)
            {
                logger.LogWarning(
                    "Feature folder {FeatureRootPath} was kept: {ErrorCode} {Message}", featureRootPath, result.ErrorCode, result.Message);
            }
            else if (!checkOnly && result.Outcome != CleanupOutcomeRemoved)
            {
                logger.LogInformation(
                    "Feature folder {FeatureRootPath} left behind: {Outcome} ({Count} file(s)). {Message}",
                    featureRootPath, result.Outcome, result.RemainingFileCount, result.Message);
            }

            return (result.Outcome, result.Message, result.ErrorCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "CleanupFeatureFolder failed for {FeatureRootPath}", featureRootPath);
            return (null, FeatureOperationLog.Redact(ex.Message), null);
        }
    }

    /// <summary>
    /// Deletes this Feature context's WorkspaceProjects, their ProjectDependencies, its
    /// WorkspaceFileLineStatuses and its branch histories. Caller guarantees <paramref name="featureContextId"/> is a Feature
    /// context, never the special Workspace context.
    /// </summary>
    private static async Task DeleteContextScopedProjectDataAsync(
        AppDbContext db,
        int featureContextId,
        CancellationToken cancellationToken)
    {
        var contextProjectIds = await db.WorkspaceProjects
            .Where(p => p.WorkspaceFeatureContextId == featureContextId)
            .Select(p => p.ProjectId)
            .ToListAsync(cancellationToken);

        if (contextProjectIds.Count > 0)
        {
            await db.ProjectDependencies
                .Where(d => contextProjectIds.Contains(d.DependentProjectId)
                    || contextProjectIds.Contains(d.ReferencedProjectId))
                .ExecuteDeleteAsync(cancellationToken);

            await db.WorkspaceProjects
                .Where(p => p.WorkspaceFeatureContextId == featureContextId)
                .ExecuteDeleteAsync(cancellationToken);
        }

        await db.WorkspaceFileLineStatuses
            .Where(s => s.WorkspaceFeatureContextId == featureContextId)
            .ExecuteDeleteAsync(cancellationToken);

        await BranchHistoryRows.DeleteAsync(db, h => h.WorkspaceFeatureContextId == featureContextId, cancellationToken);
    }

    private static string? ComposeRemoveWarning(WorkspaceFeatureRepository row, FeatureWorktreeLiveStatus live, WorktreeDiskStatus disk)
    {
        if (disk.IsUnregisteredFolder)
            return disk.IsRemovalLeftover ? RemovalLeftoverMessage : UnregisteredFolderMessage;
        if (row.State == WorkspaceFeatureRepositoryState.NeedsRepair && !string.IsNullOrWhiteSpace(row.LastError))
            return row.LastError;
        if (disk.StatusUnknown)
            return disk.UnknownReason ?? "Could not check this repository. Make sure the Worker is running, then try again.";
        if (!live.LiveStatusEstablished && disk.Exists)
            return "Live worktree status could not be established";
        return null;
    }

    private static bool IsAutomaticallySafe(
        RemoveFeatureClassification classification,
        bool pullRequestStatusUnknown,
        IReadOnlyList<RemoveFeatureRepositoryPlan> plans) =>
        classification is RemoveFeatureClassification.Completed
        && !pullRequestStatusUnknown
        && plans.All(p =>
            !p.WorktreeStatusUnknown
            && p.LiveStatusEstablished
            && HasNothingUnpushed(p)
            && !p.HasUncommittedChanges
            && !p.HasStagedChanges
            && !p.HasConflicts
            // A locked worktree (D5) must be explained and unlocked with consent, never removed silently.
            && !p.IsLocked);

    /// <summary>
    /// Nothing unpushed to lose. A zero ahead-of-upstream count is that.
    /// The branch Remove deletes is the Feature branch (09 SB-2). A null ahead count is unknown
    /// when an upstream exists or upstream itself is unknown (older Worker), and stays unsafe.
    /// A branch that was never pushed has no upstream: the Worker reports that as false with a
    /// null ahead count, which means there is no remote to lose. That is safe when the branch is
    /// also not ahead of the default branch.
    /// </summary>
    private static bool HasNothingUnpushed(RemoveFeatureRepositoryPlan plan)
    {
        // A read-only snapshot has no branch and no upstream. It has nothing to lose exactly when its HEAD is still
        // the commit it was created at; the distance of that commit from the default branch is not work.
        if (plan.IsReferenceSnapshot)
            return plan.IsUnchangedReferenceSnapshot;

        if (plan.EffectiveOutgoingCommits is > 0)
            return false;
        if (plan.EffectiveOutgoingCommits == 0)
            return true;

        var upstreamKnownAbsent = plan.FeatureBranchName is null
            ? !plan.HasUpstream
            : plan.FeatureBranchHasUpstream == false;
        return upstreamKnownAbsent && plan.EffectiveAheadOfDefault == 0;
    }

    /// <summary>
    /// Disk facts for one Feature worktree, from the Worker's InspectWorktree command. The App never
    /// reads repository or worktree paths from local disk directly (it can run in Docker, where those
    /// paths do not exist). Any failure to reach the Worker or parse its response is Unknown, never
    /// treated as Missing.
    /// </summary>
    private async Task<WorktreeDiskStatus> InspectWorktreeDiskStatusAsync(
        string? mainRepositoryPath,
        string? worktreePath,
        string? defaultBranch,
        string? featureBranch,
        IReadOnlyList<string>? repositoryFolderPaths,
        CancellationToken cancellationToken)
    {
        const string unknownReason = "Could not check this repository. Make sure the Worker is running, then try again.";

        if (string.IsNullOrWhiteSpace(mainRepositoryPath)
            || string.IsNullOrWhiteSpace(worktreePath)
            || !workerBridge.IsWorkerConnected)
        {
            return WorktreeDiskStatus.Unknown(unknownReason);
        }

        try
        {
            var response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.InspectWorktree,
                // The fingerprint binds a discard the person authorizes to the changes this review saw.
                new { mainRepositoryPath, worktreePath, defaultBranch, featureBranch, includeWorkingTreeFingerprint = true, repositoryFolderPaths },
                cancellationToken);
            if (!response.Success)
                return WorktreeDiskStatus.Unknown(unknownReason);

            var payload = WorkerResponseJson.DeserializeWorkerResponse<InspectWorktreeWorkerResponse>(response.Data);
            if (payload is { IsUnregisteredFolder: true })
                return WorktreeDiskStatus.UnregisteredFolder(payload.IsRemovalLeftover == true);
            // Registered, but its folder is empty, has lost its connection, or cannot be read: the Worker says which.
            if (payload is { HasStatus: false, Exists: true, IsRegistered: true })
                return WorktreeDiskStatus.Unknown($"Its worktree could not be read. {payload.Error!.Trim()}");
            if (payload is not { HasStatus: true })
                return WorktreeDiskStatus.Unknown(unknownReason);

            return WorktreeDiskStatus.Known(
                payload.Exists, payload.IsDirty, payload.HasUpstream, payload.AheadOfUpstream, payload.AheadOfDefault,
                payload.IsLocked, payload.LockReason, payload.Branch,
                payload.FeatureBranchExists, payload.FeatureBranchAheadOfDefault,
                payload.FeatureBranchHasUpstream, payload.FeatureBranchAheadOfUpstream,
                payload.FeatureBranchSha,
                payload.HeadSha, payload.StagedCount, payload.UnstagedCount, payload.UntrackedCount,
                payload.ConflictCount, payload.HasOperationInProgress,
                payload.WorkingTreeFingerprint, payload.Error, payload.Uncommitted, payload.IsFinished);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "InspectWorktree failed for {Path}", worktreePath);
            return WorktreeDiskStatus.Unknown(unknownReason);
        }
    }

    private readonly record struct FeatureWorktreeLiveStatus(
        bool LiveStatusEstablished,
        bool HasUncommittedChanges,
        bool HasStagedChanges,
        bool HasConflicts,
        string? HeadCommit)
    {
        public static FeatureWorktreeLiveStatus Unavailable { get; } = new(false, false, false, false, null);

        /// <summary>
        /// The changes of a worktree as its inspection read them. Established only when the Worker could read the
        /// status. A conflicted file counts as changed and as staged too, and an unfinished merge, rebase,
        /// cherry-pick, revert or bisect counts as a conflict even with a clean working tree. Without the counts (only "dirty" is
        /// known) the work is reported as uncommitted.
        /// </summary>
        public static FeatureWorktreeLiveStatus From(WorktreeDiskStatus disk)
        {
            if (disk.StatusUnknown || !disk.Exists || disk.IsDirty is not { } isDirty)
                return Unavailable;

            var conflicts = disk.ConflictCount ?? 0;
            var countsKnown = disk.StagedCount is not null && disk.UnstagedCount is not null && disk.UntrackedCount is not null;
            return new FeatureWorktreeLiveStatus(
                LiveStatusEstablished: true,
                HasUncommittedChanges: countsKnown
                    ? disk.UnstagedCount + disk.UntrackedCount + conflicts > 0
                    : isDirty,
                HasStagedChanges: (disk.StagedCount ?? 0) + conflicts > 0,
                HasConflicts: conflicts > 0 || disk.HasOperationInProgress == true,
                HeadCommit: disk.HeadSha);
        }
    }

    public async Task<IReadOnlyList<WorkspaceFeatureContextInfo>> ListFeaturesAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        var all = await contextResolver.ListForWorkspaceAsync(workspaceId, cancellationToken);
        return all.Where(c => !c.IsSpecialWorkspace).ToList();
    }

    public async Task<bool> IsRemoveIncompleteAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await FeatureMembership.IsRemovalIncompleteAsync(db, featureContextId, cancellationToken);
    }

    public async Task<FeatureStatusSnapshot?> GetFeatureStatusAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var context = await db.WorkspaceFeatureContexts
            .AsNoTracking()
            .Include(c => c.WorkspaceFeature)
            .FirstOrDefaultAsync(c => c.WorkspaceFeatureContextId == featureContextId.Value, cancellationToken);
        if (context?.WorkspaceFeature is null)
            return null;

        var rows = await db.WorkspaceFeatureRepositories
            .AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .Include(r => r.WorkspaceRepository)!.ThenInclude(l => l!.Repository)
            .OrderBy(r => r.WorkspaceFeatureRepositoryId)
            .ToListAsync(cancellationToken);

        var repositories = rows
            .Select(r => new FeatureStatusRepository(
                r.WorkspaceRepository?.Repository?.RepositoryName ?? $"repo-{r.WorkspaceRepositoryId}",
                r.State.ToString(),
                r.LastError))
            .ToList();
        var removeIncomplete = rows.Any(r =>
            r.RemovalOutcomeJson != null || r.State is WorkspaceFeatureRepositoryState.Removing or WorkspaceFeatureRepositoryState.Removed);

        return new FeatureStatusSnapshot(
            context.WorkspaceFeature.Name,
            context.WorkspaceFeature.LastError,
            removeIncomplete,
            repositories);
    }

    /// <summary>
    /// Friendlier text than the raw "A task was canceled."/"The operation was canceled." messages .NET's
    /// task cancellation produces, for when the user presses the overlay's Abort button mid Repair/Roll back.
    /// </summary>
    private static string DescribeOperationFailure(Exception ex, string actionVerb) =>
        ex is OperationCanceledException ? $"{actionVerb} was cancelled." : DescribeFailureMessage(ex);

    private static string DescribeRefusedStart(AdmissionRefusal? refusal) =>
        refusal == AdmissionRefusal.ContextRemoving
            ? AdmissionRefusals.ContextRemovingText
            : "A Workspace structural operation is already running.";

    /// <summary>
    /// EF wraps the useful cause ("UNIQUE constraint failed: ...") behind "An error occurred while saving the entity
    /// changes", so surface the innermost message of a save failure instead of the generic wrapper.
    /// </summary>
    internal static string DescribeFailureMessage(Exception ex)
    {
        if (ex is not DbUpdateException)
            return ex.Message;

        var inner = ex;
        while (inner.InnerException is not null)
            inner = inner.InnerException;

        return ReferenceEquals(inner, ex) || string.IsNullOrWhiteSpace(inner.Message)
            ? ex.Message
            : $"{ex.Message} {inner.Message}";
    }

    public async Task<RepairFeatureResult?> GetRepairRefusalAsync(
        WorkspaceFeatureContextId featureContextId, CancellationToken cancellationToken = default) =>
        (await ReadForRepairAsync(featureContextId, cancellationToken)).Refused;

    private async Task<(WorkspaceFeatureContextInfo Info, RepairFeatureResult? Refused)> ReadForRepairAsync(
        WorkspaceFeatureContextId featureContextId, CancellationToken cancellationToken)
    {
        var info = await contextResolver.GetRequiredAsync(featureContextId, cancellationToken: cancellationToken);
        var isCreationRunning = operationLock.IsWorkspaceStructurallyBusy(info.WorkspaceId);
        if (isCreationRunning || info.LifecycleState != nameof(WorkspaceFeatureLifecycleState.CreatingScoped))
            return (info, RefuseRepair(info, isCreationRunning));

        // It can have ended since the read, and then the Feature is there.
        info = await contextResolver.GetRequiredAsync(featureContextId, cancellationToken: cancellationToken);
        return (info, RefuseRepair(info, isCreationRunning: false));
    }

    public async Task<RepairFeatureResult> RepairFeatureAsync(
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool watchCodeGraphBuild = true)
    {
        var (info, refused) = await ReadForRepairAsync(featureContextId, cancellationToken);
        if (refused is not null)
            return refused;

        var tcs = new TaskCompletionSource<RepairFeatureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = operationLock.TryStartStructural(
            info.WorkspaceId,
            featureContextId,
            "repair-feature",
            WorkspaceJobKeys.RepositoriesOverlayKey(info.WorkspaceId),
            "Repairing feature...",
            async (op, ct) =>
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                    var overlayProgress = BindOverlayProgress(op, progress);
                    // Again under the lock: a removal or a creation can have ended or begun since.
                    var current = await contextResolver.GetRequiredAsync(featureContextId, cancellationToken: linked.Token);
                    // This operation has the lock that a creation needs, so none runs.
                    var result = RefuseRepair(current, isCreationRunning: false)
                        ?? await RepairFeatureCoreAsync(featureContextId, current, overlayProgress, linked.Token);
                    tcs.TrySetResult(result);
                    if (result is { Success: true, Warning: null } && watchCodeGraphBuild)
                        await WatchCodeGraphAsync(op, info.WorkspaceId, featureContextId, overlayProgress, linked.Token);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Feature Repair threw. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", info.WorkspaceId, info.FeatureName);
                    tcs.TrySetResult(new RepairFeatureResult(false, DescribeOperationFailure(ex, "Repair"), []));
                    throw;
                }
            },
            out var operation,
            out var refusal);

        if (!started)
        {
            logger.LogInformation(
                "Feature Repair refused: {Refusal}. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                refusal, info.WorkspaceId, info.FeatureName);
            return RepairFeatureResult.Refused(
                refusal == AdmissionRefusal.ContextRemoving ? FeatureAdditionRefusals.ContextRemoving : FeatureAdditionRefusals.OperationBusy,
                DescribeRefusedStart(refusal));
        }

        var startedAt = logger.FeatureOperationStarted(
            "Repair", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName);
        try
        {
            var repaired = await tcs.Task.WaitAsync(cancellationToken);
            await operation.WhenCompleted;
            logger.FeatureOperationFinished(
                "Repair", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName, startedAt,
                repaired.Success ? repaired.Warning is null ? "Succeeded" : "SucceededWithWarning" : "Failed",
                repaired.Error ?? repaired.Warning);
            return repaired;
        }
        catch (OperationCanceledException)
        {
            logger.FeatureOperationFinished(
                "Repair", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName, startedAt, "Cancelled");
            throw;
        }
    }

    public async Task<RollbackFeatureResult> RollbackFeatureAsync(
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var info = await contextResolver.GetRequiredAsync(featureContextId, cancellationToken: cancellationToken);
        if (info.IsSpecialWorkspace || info.WorkspaceFeatureId is null)
            return new RollbackFeatureResult(false, "Not a Feature context.", []);

        if (await IsRemoveIncompleteAsync(featureContextId, cancellationToken))
            return new RollbackFeatureResult(false, "This Feature was being removed. Use Continue removal.", []);

        // The dirty check (CollectDirtyReposForRollbackAsync) asks the Worker for live disk status per
        // repository, one at a time - for a Feature with many repositories this can take a few seconds
        // with nothing on screen if run before the structural lock starts (TryStartStructural raises the
        // page's BackgroundJobOverlay synchronously, before returning). Running it as the first step inside
        // the lock instead means "Rolling back feature..." is already showing by the time it runs.
        var tcs = new TaskCompletionSource<RollbackFeatureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = operationLock.TryStartStructural(
            info.WorkspaceId,
            featureContextId,
            "rollback-feature",
            WorkspaceJobKeys.RepositoriesOverlayKey(info.WorkspaceId),
            "Rolling back feature...",
            async (op, ct) =>
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                    var dirtyRefuse = await CollectDirtyReposForRollbackAsync(featureContextId, info, linked.Token);
                    if (dirtyRefuse is not null)
                    {
                        tcs.TrySetResult(dirtyRefuse);
                        return;
                    }

                    var result = await RollbackFeatureCoreAsync(featureContextId, info, BindOverlayProgress(op, progress), linked.Token);
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Feature Rollback threw. WorkspaceId={WorkspaceId} FeatureName={FeatureName}", info.WorkspaceId, info.FeatureName);
                    tcs.TrySetResult(new RollbackFeatureResult(false, DescribeOperationFailure(ex, "Roll back"), []));
                    throw;
                }
            },
            out var operation,
            out var refusal);

        if (!started)
        {
            logger.LogInformation(
                "Feature Rollback refused: {Refusal}. WorkspaceId={WorkspaceId} FeatureName={FeatureName}",
                refusal, info.WorkspaceId, info.FeatureName);
            return new RollbackFeatureResult(false, DescribeRefusedStart(refusal), []);
        }

        var startedAt = logger.FeatureOperationStarted(
            "Rollback", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName);
        try
        {
            var rolledBack = await tcs.Task.WaitAsync(cancellationToken);
            await operation.WhenCompleted;
            logger.FeatureOperationFinished(
                "Rollback", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName, startedAt,
                rolledBack.Success ? "Succeeded" : "Failed", rolledBack.Error);
            return rolledBack;
        }
        catch (OperationCanceledException)
        {
            logger.FeatureOperationFinished(
                "Rollback", info.WorkspaceId, info.WorkspaceFeatureId, featureContextId.Value, info.FeatureName, startedAt, "Cancelled");
            throw;
        }
    }

    /// <summary>
    /// A creation or a removal that runs is not repaired, and one that was cut off becomes NeedsRepair by itself when the Worker
    /// is there. A removal that did not finish is continued, because Repair would create again what it removed.
    /// </summary>
    private static RepairFeatureResult? RefuseRepair(WorkspaceFeatureContextInfo info, bool isCreationRunning)
    {
        const string stillCreated = "This Feature is still being created. Wait until that has ended.";
        if (info.IsSpecialWorkspace || info.WorkspaceFeatureId is null)
            return RepairFeatureResult.Refused(FeatureAdditionRefusals.NotAFeature, "Not a Feature context.");
        return info.LifecycleState switch
        {
            // Before the unfinished removal: one that runs has the same marks.
            nameof(WorkspaceFeatureLifecycleState.Removing) =>
                RepairFeatureResult.Refused(FeatureAdditionRefusals.FeatureBeingRemoved, "This Feature is being removed. Wait until that has ended."),
            _ when info.IsRemoveIncomplete =>
                RepairFeatureResult.Refused(FeatureAdditionRefusals.RemovalNotFinished, "This Feature was being removed. Use Continue removal."),
            nameof(WorkspaceFeatureLifecycleState.Creating) => RepairFeatureResult.Refused(FeatureAdditionRefusals.FeatureNotReady, stillCreated),
            nameof(WorkspaceFeatureLifecycleState.CreatingScoped) => isCreationRunning
                ? RepairFeatureResult.Refused(FeatureAdditionRefusals.FeatureNotReady, stillCreated)
                : RepairFeatureResult.Refused(FeatureAdditionRefusals.FeatureNotCreated, "This Feature was not created. Create it under a different name."),
            _ => null,
        };
    }

    private const string ReadinessNotKnownMessage =
        "Whether its worktree is complete could not be checked. Make sure the Worker is running, then use Repair again.";

    private async Task<RepairFeatureResult> RepairFeatureCoreAsync(
        WorkspaceFeatureContextId featureContextId,
        WorkspaceFeatureContextInfo info,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var featureName = info.FeatureName
            ?? throw new InvalidOperationException("Feature has no name.");
        var specialContextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(info.WorkspaceId, cancellationToken);

        // Same barrier as Create: syncs the Worker releases for retried worktrees wait for the seed below.
        using var finalizationBarrier = finalizationCoordinator?.Arm(featureContextId.Value);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .ToListAsync(cancellationToken);
        var wrIds = rows.Select(r => r.WorkspaceRepositoryId).ToList();
        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Include(l => l.Repository)
            .Where(l => wrIds.Contains(l.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);
        var linkByWrId = links.ToDictionary(l => l.WorkspaceRepositoryId);

        FeatureRepairRepositoryResult ResultOf(WorkspaceFeatureRepository row, FeatureRepositoryOperationOutcome outcome, string? message = null, string? reason = null)
        {
            var link = linkByWrId.GetValueOrDefault(row.WorkspaceRepositoryId);
            var hasWorktree = reason is not (FeatureAdditionReasons.WorktreeFailed or FeatureAdditionReasons.Collision);
            return new FeatureRepairRepositoryResult(link?.Repository?.RepositoryName ?? "", outcome, message)
            {
                RepositoryId = link?.RepositoryId ?? 0,
                Folder = hasWorktree ? WorkerPath.Normalize(row.WorktreePath) : null,
                Branch = row.PinnedTag ?? (row.IsDetached ? null : featureName),
                Reason = reason,
            };
        }

        var results = new ConcurrentBag<(int WrId, FeatureRepairRepositoryResult Result)>();
        var retryRows = rows
            .Where(r => r.State is WorkspaceFeatureRepositoryState.Pending or WorkspaceFeatureRepositoryState.NeedsRepair)
            .ToList();

        // A recorded Ready is no proof: the folder can have been deleted since. Only a finished worktree is skipped.
        var readyRows = rows.Where(r => r.State == WorkspaceFeatureRepositoryState.Ready).ToList();
        if (readyRows.Count > 0)
            progress?.Report(new OperationProgress("Checking repositories..."));
        using (var checkGate = new SemaphoreSlim(MaxParallel))
        {
            var checkedRows = await Task.WhenAll(readyRows.Select(async row =>
            {
                await checkGate.WaitAsync(cancellationToken);
                try
                {
                    var mainPath = await pathResolver.GetRepositoryPathAsync(specialContextId, row.WorkspaceRepositoryId, cancellationToken);
                    return (Row: row, Readiness: await WorktreeReadiness.AskAsync(workerBridge, logger, mainPath, row.WorktreePath, cancellationToken));
                }
                finally
                {
                    checkGate.Release();
                }
            }));
            foreach (var (row, readiness) in checkedRows)
            {
                if (readiness.State == WorktreeReadinessState.NotReady)
                    retryRows.Add(row);
                else if (readiness.State == WorktreeReadinessState.Ready)
                    results.Add((row.WorkspaceRepositoryId, ResultOf(row, FeatureRepositoryOperationOutcome.Skipped, "Already ready.")));
                else
                    results.Add((row.WorkspaceRepositoryId, ResultOf(row, FeatureRepositoryOperationOutcome.Failed, ReadinessNotKnownMessage, FeatureAdditionReasons.WorktreeNotChecked)));
            }
        }

        // Rows of repositories that were never members: what becomes of them says nothing about the Feature.
        var admitting = rows.Where(r => r.State == WorkspaceFeatureRepositoryState.Pending).Select(r => r.WorkspaceRepositoryId).ToHashSet();

        // The state of a repository that could not be checked is not a fact to record.
        var notChecked = results.Where(r => r.Result.Outcome == FeatureRepositoryOperationOutcome.Failed).Select(r => r.WrId).ToHashSet();

        // As in Create: no file watcher and no status scan of this context while worktrees are checked out into it, then one
        // scan when they exist and their rows say so. A Repair that has nothing to retry does not pause anything.
        using var monitoringPause = retryRows.Count > 0 ? gitChangesMonitoringPause.Pause(info.WorkspaceId, featureContextId.Value) : null;
        var rowTarget = new FeatureAdmissionService.RowTarget(
            "Repair", info.WorkspaceId, specialContextId, featureName,
            (await capabilitiesResolver.GetAsync(info.WorkspaceId, cancellationToken)).ToRepositoryOperationCapabilities());
        var created = new ConcurrentBag<FeatureAdmissionService.RowWithWorktree>();
        if (retryRows.Count > 0)
        {
            using var gate = new SemaphoreSlim(MaxParallel);
            var done = 0;
            Func<WorkspaceFeatureRepository, Task> retryRowAsync = async row =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var link = linkByWrId[row.WorkspaceRepositoryId];
                    // A repository that was never a member stays "being added". A member that has no worktree needs repair.
                    var outcome = await admission.CompleteRowAsync(
                        rowTarget, row, link,
                        row.State == WorkspaceFeatureRepositoryState.Pending ? WorkspaceFeatureRepositoryState.Pending : WorkspaceFeatureRepositoryState.NeedsRepair,
                        isMemberWithWorktree: false,
                        cancellationToken);
                    if (outcome.Error is null)
                    {
                        // The branch of a member can have commits of the Feature.
                        created.Add(new FeatureAdmissionService.RowWithWorktree(
                            row, link, IsAtBase: row.State == WorkspaceFeatureRepositoryState.Pending && !outcome.WasThere));
                    }
                    else
                        results.Add((row.WorkspaceRepositoryId, ResultOf(row, FeatureRepositoryOperationOutcome.Failed, outcome.Error, FeatureAdmissionService.ReasonOf(outcome))));
                }
                finally
                {
                    var n = Interlocked.Increment(ref done);
                    progress?.Report(new OperationProgress($"Repaired {n} of {retryRows.Count} repositories", n, retryRows.Count));
                    gate.Release();
                }
            };

            // D10: a Workspace-role root row is always retried alone, before any Source row; if it was a member and
            // still fails or could not be checked, the Source rows are left untouched.
            var rootRetryRow = retryRows.SingleOrDefault(r =>
                linkByWrId[r.WorkspaceRepositoryId].Role == WorkspaceRepositoryRole.Workspace);
            var sourceRetryRows = retryRows.Where(r => r != rootRetryRow).ToList();
            if (rootRetryRow != null)
                await retryRowAsync(rootRetryRow);
            if (!results.Any(r => r.Result.Outcome == FeatureRepositoryOperationOutcome.Failed
                    && !admitting.Contains(r.WrId)
                    && linkByWrId[r.WrId].Role == WorkspaceRepositoryRole.Workspace))
            {
                await Task.WhenAll(sourceRetryRows.Select(retryRowAsync));
            }
        }

        // The step of an addition. The members are read also without a row to finish when something of them can be missing: a
        // creation that failed after its worktrees left the Feature NeedsRepair, or a member without a state row.
        var refreshMembers = results.All(r => r.Result.Outcome != FeatureRepositoryOperationOutcome.Failed || admitting.Contains(r.WrId))
            && (info.LifecycleState == nameof(WorkspaceFeatureLifecycleState.NeedsRepair)
                || await FeatureMembership.Members(db, featureContextId).AnyAsync(
                    l => !db.WorkspaceRepositoryContextStates.Any(s => s.WorkspaceFeatureContextId == featureContextId.Value && s.WorkspaceRepositoryId == l.WorkspaceRepositoryId),
                    cancellationToken));
        string? projectionError = null;
        var isRecomputeOwed = false;
        if (!created.IsEmpty || refreshMembers)
        {
            progress?.Report(new OperationProgress("Reading projects..."));
            var projection = await admission.FinishRowsAsync(rowTarget, featureContextId, [.. created], refreshMembers, cancellationToken);
            isRecomputeOwed = projection.IsRecomputeOwed;
            foreach (var (row, _, _) in created)
            {
                var failure = projection.FailedRows.GetValueOrDefault(row.WorkspaceRepositoryId);
                results.Add((row.WorkspaceRepositoryId, ResultOf(
                    row,
                    failure is null ? FeatureRepositoryOperationOutcome.Succeeded : FeatureRepositoryOperationOutcome.Failed,
                    failure?.Message,
                    failure?.Reason)));
            }

            // Without a member to read, what failed is about repositories that are still being added.
            projectionError = refreshMembers ? projection.Error : null;
        }

        monitoringPause?.Dispose();

        var failedMembers = results
            .Where(r => r.Result.Outcome == FeatureRepositoryOperationOutcome.Failed && !admitting.Contains(r.WrId))
            .OrderBy(r => r.WrId).ToList();
        var stillAdmitting = results
            .Where(r => r.Result.Outcome == FeatureRepositoryOperationOutcome.Failed && admitting.Contains(r.WrId))
            .Select(r => r.Result.RepositoryName).Order(StringComparer.OrdinalIgnoreCase).ToList();

        var wasReady = info.LifecycleState == nameof(WorkspaceFeatureLifecycleState.Ready);
        RepairFeatureResult Finish(string? error, bool isReady) => new(
            error is null,
            error,
            [.. results.OrderBy(r => r.WrId).Select(r => r.Result with { NextAction = NextActionOf(r.WrId, r.Result.Reason, isReady) })])
        {
            StillAdmitting = stillAdmitting,
            IsFeatureRepaired = error is null && refreshMembers,
            IsRecomputeOwed = isRecomputeOwed,
        };

        // What failed again has its cause on the disk, so it is for a person. An addition to a Ready Feature is tried again, and
        // so is a check that got no answer.
        string? NextActionOf(int wrId, string? reason, bool isReady) =>
            reason is null ? null
            : reason == FeatureAdditionReasons.WorktreeNotChecked || (isReady && admitting.Contains(wrId)) ? FeatureAdditionAnswers.OfRepository(reason).NextAction
            : FeatureAdditionNextActions.AskUser;

        // Every member still has its row Ready and its worktree: the Feature did not get worse, so its lifecycle is not touched.
        if (failedMembers.Count == 0 && projectionError is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Finish(projectionError, wasReady);
        }

        // The lifecycle follows the rows, also when an abort is the reason that a member needs repair.
        await using var finalizeDb = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        var feature = await finalizeDb.WorkspaceFeatures
            .FirstAsync(f => f.WorkspaceFeatureId == info.WorkspaceFeatureId, CancellationToken.None);

        if (failedMembers.Count > 0)
        {
            var firstError = failedMembers[0].Result.Message ?? "One or more worktrees failed to create.";
            if (failedMembers.All(r => notChecked.Contains(r.WrId)))
                return Finish(firstError, wasReady);

            feature.LifecycleState = WorkspaceFeatureLifecycleState.NeedsRepair;
            feature.LastError = firstError;
            feature.UpdatedAt = DateTime.UtcNow;
            await finalizeDb.SaveChangesAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            return Finish(firstError, isReady: false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        feature.LifecycleState = WorkspaceFeatureLifecycleState.Ready;
        feature.LastError = null;
        feature.UpdatedAt = DateTime.UtcNow;
        await finalizeDb.SaveChangesAsync(cancellationToken);
        var warning = await InitializeCodeGraphAsync(info.WorkspaceId, featureContextId, progress, cancellationToken);
        await WriteMcpContextFilesAsync(info.WorkspaceId, cancellationToken);
        return Finish(null, isReady: true) with { Warning = warning };
    }

    private async Task<RollbackFeatureResult?> CollectDirtyReposForRollbackAsync(
        WorkspaceFeatureContextId featureContextId,
        WorkspaceFeatureContextInfo info,
        CancellationToken cancellationToken)
    {
        var specialContextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(info.WorkspaceId, cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureRepositories.AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .ToListAsync(cancellationToken);
        var wrIds = rows.Select(r => r.WorkspaceRepositoryId).ToList();
        var links = await db.WorkspaceRepositories.AsNoTracking()
            .Include(l => l.Repository)
            .Where(l => wrIds.Contains(l.WorkspaceRepositoryId))
            .ToDictionaryAsync(l => l.WorkspaceRepositoryId, cancellationToken);

        // One InspectWorktree Worker round trip per repository - run them concurrently (same
        // SemaphoreSlim(MaxParallel) pattern as RepairFeatureCoreAsync/RollbackFeatureCoreAsync) instead
        // of one at a time, so this pre-check does not itself become the slow part of Roll back for a
        // Feature with many repositories. Ordered by WrId afterwards (ConcurrentBag has no ordering of
        // its own) so the result list is deterministic regardless of which repository's Worker call
        // happens to finish first.
        var dirty = new ConcurrentBag<(int WrId, bool IsFinished, FeatureRepairRepositoryResult Result)>();
        using (var gate = new SemaphoreSlim(MaxParallel))
        {
            var tasks = rows.Select(async row =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var repoName = links.TryGetValue(row.WorkspaceRepositoryId, out var link)
                        ? link.Repository?.RepositoryName ?? ""
                        : "";
                    var mainPath = await pathResolver.GetRepositoryPathAsync(specialContextId, row.WorkspaceRepositoryId, cancellationToken);
                    var disk = await InspectWorktreeDiskStatusAsync(
                        mainPath, row.WorktreePath, null, null,
                        link?.Role == WorkspaceRepositoryRole.Workspace ? RepositoryFoldersIn(row, rows) : null, cancellationToken);
                    if (!disk.StatusUnknown && disk.IsDirty == true)
                    {
                        // Nothing in an unfinished folder can be committed or discarded, and its files cannot be told from a person's.
                        var isFinished = disk.IsFinished != false;
                        dirty.Add((row.WorkspaceRepositoryId, isFinished, new FeatureRepairRepositoryResult(
                            repoName, FeatureRepositoryOperationOutcome.Failed,
                            isFinished ? "Has uncommitted changes." : "Its folder was not finished. It can also hold changes of yours.")));
                    }
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        if (dirty.IsEmpty)
            return null;

        List<string> reasons = [];
        if (dirty.Any(d => d.IsFinished))
            reasons.Add("One or more repositories have uncommitted changes. Commit or discard them before roll back.");
        if (dirty.Any(d => !d.IsFinished))
            reasons.Add("One or more folders were not finished. Use Repair, then roll back. If Repair fails, copy files you changed there to another place and use Remove.");
        return new RollbackFeatureResult(
            false,
            string.Join(' ', reasons),
            dirty.OrderBy(d => d.WrId).Select(d => d.Result).ToList());
    }

    /// <summary>What the last read of the repository's branches recorded; Create records the branch it made.</summary>
    private async Task<bool> HasRecordedLocalBranchAsync(int workspaceRepositoryId, string branchName, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.RepositoryBranches.AnyAsync(
            b => b.WorkspaceRepositoryId == workspaceRepositoryId && b.BranchName == branchName && !b.IsRemote && !b.IsTag, cancellationToken);
    }

    /// <param name="isNeverReady">
    /// The Feature is what is left of a creation that did not finish. Its branch goes also when the worktree is already gone, only
    /// while it is at the commit it started at, and a branch that stays keeps the Feature: its record is all that knows the branch.
    /// </param>
    private async Task<RollbackFeatureResult> RollbackFeatureCoreAsync(
        WorkspaceFeatureContextId featureContextId,
        WorkspaceFeatureContextInfo info,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken,
        bool isNeverReady = false)
    {
        var featureName = info.FeatureName ?? "";
        var specialContextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(info.WorkspaceId, cancellationToken);
        using var monitoringPause = gitChangesMonitoringPause.Pause(info.WorkspaceId, featureContextId.Value);
        await UninitializeCodeGraphAsync(info.WorkspaceId, featureContextId, progress, cancellationToken);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .ToListAsync(cancellationToken);
        var wrIds = rows.Select(r => r.WorkspaceRepositoryId).ToList();
        var links = await db.WorkspaceRepositories.AsNoTracking()
            .Include(l => l.Repository)
            .Where(l => wrIds.Contains(l.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);
        var linkByWrId = links.ToDictionary(l => l.WorkspaceRepositoryId);

        string? workspaceRoot = null;
        string? workspaceFolderName = null;
        string? workspaceRepositoryName = null;
        try
        {
            (workspaceRoot, workspaceFolderName, workspaceRepositoryName) =
                await pathResolver.GetWorkerArgsAsync(specialContextId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not resolve Workspace worker paths for Feature roll back.");
        }

        string? featureRootPath = null;
        string? featureStorageRoot = null;
        try
        {
            featureRootPath = await pathResolver.GetContextRootAsync(featureContextId, cancellationToken);
            (featureStorageRoot, _, _) = await pathResolver.GetWorkerArgsAsync(featureContextId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not resolve Feature storage paths for roll back.");
        }

        var done = 0;
        var progressLock = new object();
        // D10: the Workspace-role root worktree is the Feature root and holds the Source worktrees, so
        // it is rolled back last and only when every Source row rolled back without a failure.
        var rootRow = rows.SingleOrDefault(r =>
            linkByWrId.TryGetValue(r.WorkspaceRepositoryId, out var rootLink)
            && rootLink.Role == WorkspaceRepositoryRole.Workspace);
        var sourceRows = rows.Where(r => r != rootRow).ToList();
        const string rootKeptMessage = "Workspace repository worktree kept until all repository worktrees are removed.";
        var rootKept = false;

        FeatureRepairRepositoryResult Finish(FeatureRepairRepositoryResult result)
        {
            lock (progressLock)
            {
                done++;
                progress?.Report(new OperationProgress($"Rolled back {done} of {rows.Count} repositories", done, rows.Count));
            }

            return result;
        }

        string RepositoryNameOf(WorkspaceFeatureRepository row) =>
            linkByWrId.TryGetValue(row.WorkspaceRepositoryId, out var link) ? link.Repository?.RepositoryName ?? "" : "";

        var branchKeptOutcome = isNeverReady ? FeatureRepositoryOperationOutcome.Failed : FeatureRepositoryOperationOutcome.Succeeded;
        var removedWorktreePaths = new ConcurrentBag<string>();
        async Task<FeatureRepairRepositoryResult> RollbackRowAsync(WorkspaceFeatureRepository row, bool isRootRow)
        {
            var repoName = linkByWrId.TryGetValue(row.WorkspaceRepositoryId, out var link)
                ? link.Repository?.RepositoryName ?? ""
                : "";
            var mainPath = await pathResolver.GetRepositoryPathAsync(specialContextId, row.WorkspaceRepositoryId, cancellationToken);

            var listResp = await workerBridge.SendCommandAsync(
                WorkerHubMethods.ListGitWorktrees,
                new { mainRepositoryPath = mainPath },
                cancellationToken);
            // Only a list that was read says that the worktree is not registered. Without one the Feature stays: its record is
            // the only thing that still knows the worktree and its branch.
            var worktrees = listResp.Success && listResp.Data != null
                ? WorkerResponseJson.DeserializeWorkerResponse<ListWorktreesWorkerResponse>(listResp.Data)?.Worktrees
                : null;
            if (worktrees is null)
            {
                var unread = $"Whether its worktree is still there could not be checked, so it was kept. {WhyNoAnswer(listResp.Error)}"
                    + (isNeverReady ? "" : " Roll back again.");
                logger.FeatureRepositoryFailed("Rollback", info.WorkspaceId, featureName, repoName, unread);
                return Finish(new FeatureRepairRepositoryResult(repoName, FeatureRepositoryOperationOutcome.Failed, unread));
            }

            var registered = worktrees.FirstOrDefault(wt =>
                WorkspaceFeatureReconciler.PathsEqualNormalized(wt.WorktreePath, row.WorktreePath));
            var primaryBranch = worktrees
                .FirstOrDefault(wt => WorkspaceFeatureReconciler.PathsEqualNormalized(wt.WorktreePath, mainPath))
                ?.BranchName;
            var branchName = FeatureBranchPolicy.ExpectedBranch(featureName, row.PinnedTag, row.IsReferenceSnapshot);
            var skipBranch =
                string.IsNullOrWhiteSpace(branchName)
                || (!string.IsNullOrWhiteSpace(link?.DefaultBranchName)
                    && branchName.Equals(link.DefaultBranchName.Trim(), StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(primaryBranch)
                    && branchName.Equals(primaryBranch.Trim(), StringComparison.OrdinalIgnoreCase));

            FeatureRepairRepositoryResult result;
            if (registered is null && !isNeverReady)
            {
                // An earlier roll back whose answer was lost removed the worktree and did not come to the branch.
                var isBranchLeft = !skipBranch && await HasRecordedLocalBranchAsync(row.WorkspaceRepositoryId, branchName!, cancellationToken);
                result = isBranchLeft
                    ? new FeatureRepairRepositoryResult(
                        repoName, FeatureRepositoryOperationOutcome.Skipped,
                        $"The worktree was already gone. Its local branch '{branchName}' was not deleted. Delete it yourself if you no longer need it.") { KeptBranch = branchName }
                    : new FeatureRepairRepositoryResult(repoName, FeatureRepositoryOperationOutcome.Skipped, "Worktree not registered.");
            }
            else
            {
                if (registered is not null)
                {
                    var removeResp = await workerBridge.SendCommandAsync(
                        WorkerHubMethods.RemoveGitWorktree,
                        new
                        {
                            mainRepositoryPath = mainPath,
                            worktreePath = row.WorktreePath,
                            force = false,
                            // A detached worktree has no branch whose commit is compared when it is deleted.
                            expectedHeadSha = isNeverReady && branchName is null ? row.BaseCommitSha : null,
                            featureRootPath,
                            featureStorageRoot,
                            unlock = false,
                            repositoryFolderPaths = isRootRow ? RepositoryFoldersIn(row, rows) : null
                        },
                        cancellationToken);
                    if (!removeResp.Success)
                    {
                        var refusal = removeResp.Data is null ? null : WorkerResponseJson.DeserializeWorkerResponse<RemoveGitWorktreeResult>(removeResp.Data);
                        var why = FirstNonBlank(refusal?.ErrorMessage, removeResp.Error) ?? "RemoveGitWorktree failed.";
                        if (!isNeverReady && NeedsWorkInTheFolder(refusal?.ErrorCode))
                            why = WithNextStep(why, ThenRollBackAgain);
                        logger.FeatureRepositoryFailed("Rollback", info.WorkspaceId, featureName, repoName, why);
                        return Finish(new FeatureRepairRepositoryResult(repoName, FeatureRepositoryOperationOutcome.Failed, why));
                    }

                    removedWorktreePaths.Add(row.WorktreePath);
                }

                if (!skipBranch
                    && (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(workspaceFolderName) || string.IsNullOrWhiteSpace(repoName)))
                {
                    var why = $"Its local branch '{branchName}' was not deleted, because the folder of the Workspace could not be determined. "
                        + "Delete it yourself if you no longer need it.";
                    logger.FeatureRepositoryFailed("Rollback", info.WorkspaceId, featureName, repoName, why);
                    return Finish(new FeatureRepairRepositoryResult(repoName, branchKeptOutcome, why) { KeptBranch = branchName });
                }

                if (!skipBranch)
                {
                    var deleteLocal = await workerBridge.SendCommandAsync(
                        "DeleteBranch",
                        new
                        {
                            workspaceName = workspaceFolderName,
                            repositoryName = repoName,
                            workspaceRepositoryName,
                            branchName,
                            isRemote = false,
                            force = false,
                            workspaceRoot,
                            skipHooks = true,
                            expectedSha = isNeverReady ? row.BaseCommitSha : null
                        },
                        cancellationToken);
                    var kept = deleteLocal.Data is null ? null : WorkerResponseJson.DeserializeWorkerResponse<DeleteBranchWorkerResult>(deleteLocal.Data);
                    if (!deleteLocal.Success && kept?.FailureKind != "NotFound")
                    {
                        var why = kept is null
                            ? $"Whether its local branch '{branchName}' was deleted could not be checked. {WhyNoAnswer(deleteLocal.Error)}"
                            : $"Its local branch '{branchName}' was kept. {FirstNonBlank(kept.ErrorMessage, deleteLocal.Error)}".TrimEnd();
                        logger.FeatureRepositoryFailed("Rollback", info.WorkspaceId, featureName, repoName, why);
                        return Finish(new FeatureRepairRepositoryResult(repoName, branchKeptOutcome, why) { KeptBranch = branchName });
                    }

                    await RemovePersistedBranchAsync(row.WorkspaceRepositoryId, branchName!, isRemote: false, cancellationToken);
                }

                result = skipBranch && !string.IsNullOrWhiteSpace(branchName)
                    ? new FeatureRepairRepositoryResult(repoName, FeatureRepositoryOperationOutcome.Skipped, "Branch delete refused (default or primary checkout).")
                    : new FeatureRepairRepositoryResult(repoName, FeatureRepositoryOperationOutcome.Succeeded, null);
            }

            logger.FeatureRepositoryDone("Rollback", info.WorkspaceId, featureName, repoName, result.Outcome.ToString());
            return Finish(result);
        }

        // Source rows are independent worktrees: fan out bounded by MaxParallel. Results are stored by
        // index so their order (and the first-failure message) stays deterministic.
        var sourceResults = new FeatureRepairRepositoryResult[sourceRows.Count];
        using (var gate = new SemaphoreSlim(MaxParallel))
        {
            var tasks = sourceRows.Select(async (row, index) =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    sourceResults[index] = await RollbackRowAsync(row, false);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        var results = sourceResults.ToList();
        if (rootRow != null)
        {
            if (results.Any(r => r.Outcome == FeatureRepositoryOperationOutcome.Failed))
            {
                rootKept = true;
                var rootRepoName = linkByWrId.TryGetValue(rootRow.WorkspaceRepositoryId, out var rootRowLink)
                    ? rootRowLink.Repository?.RepositoryName ?? ""
                    : "";
                results.Add(Finish(new FeatureRepairRepositoryResult(rootRepoName, FeatureRepositoryOperationOutcome.Skipped, rootKeptMessage)));
            }
            else if (await FindFolderThatKeepsTheRootAsync(sourceRows, RepositoryNameOf, CheckAndRollBackAgain, specialContextId, cancellationToken) is { } kept)
            {
                results.Add(Finish(new FeatureRepairRepositoryResult(RepositoryNameOf(rootRow), FeatureRepositoryOperationOutcome.Failed, kept.Message)));
            }
            else
            {
                results.Add(await RollbackRowAsync(rootRow, true));
            }
        }

        if (results.Any(r => r.Outcome == FeatureRepositoryOperationOutcome.Failed))
        {
            var first = results.First(r => r.Outcome == FeatureRepositoryOperationOutcome.Failed);
            return new RollbackFeatureResult(
                false,
                rootKept ? $"{first.Message} {rootKeptMessage}" : first.Message,
                results);
        }

        var special = specialContextId;
        var selected = await selectedContextService.GetSelectedAsync(info.WorkspaceId, cancellationToken);
        if (selected?.Value == featureContextId.Value)
            await selectedContextService.SetSelectedAsync(info.WorkspaceId, special, cancellationToken);

        await removedContextApprovals.DeleteFeatureAsync(db, info.WorkspaceId, featureContextId, async () =>
        {
            await db.WorkspaceFeatureRepositories
                .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
                .ExecuteDeleteAsync(cancellationToken);
            foreach (var row in rows)
                db.Entry(row).State = EntityState.Detached;

            await DeleteContextScopedProjectDataAsync(db, featureContextId.Value, cancellationToken);
            var contextRow = await db.WorkspaceFeatureContexts
                .FirstAsync(c => c.WorkspaceFeatureContextId == featureContextId.Value, cancellationToken);
            var featureRow = await db.WorkspaceFeatures
                .FirstAsync(f => f.WorkspaceFeatureId == info.WorkspaceFeatureId, cancellationToken);
            db.WorkspaceFeatureContexts.Remove(contextRow);
            db.WorkspaceFeatures.Remove(featureRow);
            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);
        gitChangesListening?.ForgetContext(featureContextId.Value);

        // Every worktree is unregistered and the Feature's rows are gone. The Worker deletes the Feature root only
        // when it is empty, so a file that is not part of any worktree (codegraph.json, .codegraph) would leave the
        // root behind and block the next Create of the same name with FeatureFolderExists. Ask for the same cleanup
        // Remove uses: delete the folder, or mark it pending deletion so Create can finish it later (review
        // 2026-11-10, finding 19). Never fails the roll back: the helper logs and returns null on any Worker problem.
        var (pendingDeletionFolder, keptFolder) = await CleanupFeatureFolderForNameAsync(
            info.WorkspaceId, info.FeatureName, onlyIfMarked: false, cancellationToken, removedWorktreePaths: removedWorktreePaths, isFeatureGone: true);
        if (pendingDeletionFolder is not null)
        {
            logger.LogInformation(
                "Feature roll back left its folder pending deletion. WorkspaceId={WorkspaceId} FeatureName={FeatureName} Folder={Folder}",
                info.WorkspaceId, featureName, pendingDeletionFolder);
        }

        return new RollbackFeatureResult(true, null, results) { KeptFolder = keptFolder };
    }

    /// <summary>Physical identity of a project row for seeding; a row with no usable path (legacy) keeps its own id as identity.</summary>
    private static string SeedProjectKey(WorkspaceProject p) =>
        p.ProjectIdentityKey ?? ProjectIdentity.PhysicalKey(p.ProjectFilePath) ?? $"#{p.ProjectId}";

    private sealed class ProjectKeyComparer : IEqualityComparer<(int RepositoryId, string Name)>
    {
        public bool Equals((int RepositoryId, string Name) x, (int RepositoryId, string Name) y) =>
            x.RepositoryId == y.RepositoryId && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((int RepositoryId, string Name) key) =>
            HashCode.Combine(key.RepositoryId, StringComparer.OrdinalIgnoreCase.GetHashCode(key.Name));
    }

    private sealed class ListWorktreesWorkerResponse
    {
        [JsonPropertyName("worktrees")]
        public List<GitWorktreeInfo>? Worktrees { get; set; }
    }

    /// <summary>
    /// The unmatched-dependency count a seeded Feature row starts with. A repository with dependencies starts pending
    /// (null, the gray "? of N" badge): the Workspace's count compares against the Workspace's versions, and the
    /// Feature's are decided by its version stage, which recomputes the count when it has written them. A repository
    /// without dependencies has nothing to compare and keeps the Workspace's count.
    /// </summary>
    private static int? SeededUnmatchedDeps(WorkspaceRepositoryContextState? workspaceState, WorkspaceRepositoryLink link)
        => (workspaceState?.Dependencies ?? link.Dependencies) is > 0
            ? null
            : workspaceState?.UnmatchedDeps ?? link.UnmatchedDeps;

    internal async Task SeedInitialFeatureProjectionsAsync(
        AppDbContext db,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string featureBranch,
        CancellationToken cancellationToken)
    {
        var specialId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        // Only what the Feature has: a repository that is absent, or whose worktree is not there yet, gets no row.
        var links = await FeatureMembership.Members(db, contextId).ToListAsync(cancellationToken);
        var memberIds = links.Select(l => l.RepositoryId).ToHashSet();

        var specialStates = await db.WorkspaceRepositoryContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == specialId.Value)
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId, cancellationToken);

        var featureRowsByLinkId = await db.WorkspaceFeatureRepositories
            .AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value)
            .ToDictionaryAsync(r => r.WorkspaceRepositoryId, r => new { r.BaseCommitSha, r.PinnedTag, r.IsReferenceSnapshot }, cancellationToken);

        // Worktree create can trigger SyncCommand attribution into this Feature context before seed runs,
        // so upsert against any rows Sync already wrote (UNIQUE on context+repo / context+repo+name).
        var existingStates = await db.WorkspaceRepositoryContextStates
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value)
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId, cancellationToken);

        // Workspace grid SyncStatus / GitVersion come from the link for the special context
        // (Project() reads wr.SyncStatus). Feature grids read context state instead, so seed from
        // the link as the source of truth - special-state SyncStatus can lag and left new Features all-red.
        foreach (var link in links)
        {
            specialStates.TryGetValue(link.WorkspaceRepositoryId, out var src);
            featureRowsByLinkId.TryGetValue(link.WorkspaceRepositoryId, out var featureRow);
            var baseSha = featureRow?.BaseCommitSha;
            // Tag-pinned repositories mirror the Workspace tag identity (detached, no branch, no counts).
            var pinnedTag = featureRow?.PinnedTag;
            // A reference snapshot is detached like a tag pin: no branch, no counts. One taken from a branch has no
            // tag either; its identity is the commit.
            var onTag = pinnedTag != null || featureRow?.IsReferenceSnapshot == true;
            if (existingStates.TryGetValue(link.WorkspaceRepositoryId, out var existing))
            {
                // The row already exists: a Sync or an earlier (interrupted) seed wrote it. Only structure is
                // reconciled here. GitVersion, SyncStatus and the commit counts belong to whoever probed them -
                // the Workspace's values describe another branch, and a retry must not undo a user's commits.
                existing.BranchName = onTag ? null : featureBranch;
                existing.CheckedOutTag = pinnedTag;
                existing.HeadCommit ??= baseSha ?? src?.HeadCommit;
                existing.HasNewerTag = onTag ? src?.HasNewerTag ?? link.HasNewerTag : null;
                existing.Projects = src?.Projects ?? link.Projects;
                existing.RepositoryType = src?.RepositoryType ?? link.RepositoryType;
                if (!onTag)
                {
                    existing.OutgoingCommits ??= 0;
                    existing.IncomingCommits ??= src?.IncomingCommits ?? link.IncomingCommits;
                    existing.DefaultBranchBehindCommits ??= 0;
                    existing.DefaultBranchAheadCommits ??= 0;
                    existing.BranchHasUpstream ??= false;
                }
                // A row that never got a probe result (null flag) still has no Feature version: mark it pending.
                if (existing.GitVersionPending is null && existing.GitVersion is null)
                    existing.GitVersionPending = true;
                existing.DependencyLevel = src?.DependencyLevel ?? link.DependencyLevel;
                existing.Dependencies = src?.Dependencies ?? link.Dependencies;
                existing.UnmatchedDeps = SeededUnmatchedDeps(src, link);
                existing.OutOfDateFileLines = src?.OutOfDateFileLines ?? link.OutOfDateFileLines;
                existing.OutOfDateFileRepos = src?.OutOfDateFileRepos ?? link.OutOfDateFileRepos;
                existing.TotalFileConfigRepos = src?.TotalFileConfigRepos ?? link.TotalFileConfigRepos;
                existing.HasSelfFileVersionToken = src?.HasSelfFileVersionToken ?? link.HasSelfFileVersionToken;
                existing.TotalFileLines = src?.TotalFileLines ?? link.TotalFileLines;
                continue;
            }

            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId.Value,
                WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                BranchName = onTag ? null : featureBranch,
                CheckedOutTag = pinnedTag,
                // Feature HEAD starts at the creation tip - Create PR uses HeadCommit != BaseCommitSha
                // (ahead of Feature parent), not DefaultBranchAhead vs main.
                HeadCommit = baseSha ?? src?.HeadCommit,
                HasNewerTag = onTag ? src?.HasNewerTag ?? link.HasNewerTag : null,
                // The Workspace's version describes its own branch, not this Feature's: leave it unset and pending
                // until the deferred fresh-worktree GitVersion arrives, so no comparison is ever shown as validated.
                GitVersion = null,
                GitVersionPending = true,
                Projects = src?.Projects ?? link.Projects,
                RepositoryType = src?.RepositoryType ?? link.RepositoryType,
                OutgoingCommits = onTag ? null : 0,
                IncomingCommits = onTag ? null : src?.IncomingCommits ?? link.IncomingCommits,
                // Feature divergence is vs ParentBranchName (PR base), not vs main. At create,
                // HEAD == BaseCommitSha so the Feature is neither ahead nor behind its parent tip.
                DefaultBranchBehindCommits = onTag ? null : 0,
                DefaultBranchAheadCommits = onTag ? null : 0,
                BranchHasUpstream = onTag ? null : false,
                SyncStatus = link.SyncStatus,
                DependencyLevel = src?.DependencyLevel ?? link.DependencyLevel,
                Dependencies = src?.Dependencies ?? link.Dependencies,
                UnmatchedDeps = SeededUnmatchedDeps(src, link),
                OutOfDateFileLines = src?.OutOfDateFileLines ?? link.OutOfDateFileLines,
                OutOfDateFileRepos = src?.OutOfDateFileRepos ?? link.OutOfDateFileRepos,
                TotalFileConfigRepos = src?.TotalFileConfigRepos ?? link.TotalFileConfigRepos,
                HasSelfFileVersionToken = src?.HasSelfFileVersionToken ?? link.HasSelfFileVersionToken,
                TotalFileLines = src?.TotalFileLines ?? link.TotalFileLines
            });
        }

        var specialProjects = await db.WorkspaceProjects
            .AsNoTracking()
            .Where(p => p.WorkspaceId == workspaceId && p.WorkspaceFeatureContextId == specialId.Value)
            .ToListAsync(cancellationToken);

        // Generated/virtual packages are workspace-global (special context only). Cloning them into
        // Feature contexts duplicates (RepositoryId, PackageId) and breaks SyncGeneratedPackageDependenciesAsync.
        var generatedSpecialIds = specialProjects.Where(p => p.IsGenerated).Select(p => p.ProjectId).ToHashSet();
        var realSpecialProjects = specialProjects.Where(p => !p.IsGenerated && memberIds.Contains(p.RepositoryId)).ToList();

        // Every other writer of this context's projects and edges (Sync merges) takes the same gate, so the
        // lookup-then-insert below cannot race them on the unique (context, repository, name) index.
        FeatureFinalizationCoordinator.RefuseInsideTransaction(db);
        using var projectionGate = finalizationCoordinator is null
            ? null
            : await finalizationCoordinator.AcquireProjectionAsync(contextId.Value, cancellationToken);

        // Drop any Feature-scoped generated copies Sync/legacy seed may have written. Saved on its own, before any
        // insert, because the unique index ignores IsGenerated: a stale generated row must be gone first.
        var featureScopedGenerated = await db.WorkspaceProjects
            .Where(p => p.WorkspaceId == workspaceId
                        && p.WorkspaceFeatureContextId == contextId.Value
                        && p.IsGenerated)
            .ToListAsync(cancellationToken);
        if (featureScopedGenerated.Count > 0)
        {
            var orphanIds = featureScopedGenerated.Select(p => p.ProjectId).ToHashSet();
            var orphanEdges = await db.ProjectDependencies
                .Where(d => orphanIds.Contains(d.DependentProjectId) || orphanIds.Contains(d.ReferencedProjectId))
                .ToListAsync(cancellationToken);
            if (orphanEdges.Count > 0)
                db.ProjectDependencies.RemoveRange(orphanEdges);
            db.WorkspaceProjects.RemoveRange(featureScopedGenerated);
            await db.SaveChangesAsync(cancellationToken);
        }

        // Same identity as WorkspaceProjectRepository's merge: the physical path key (never the project name). The database index
        // is exact on the same key, so two rows this key treats as one can never violate it.
        var existingFeatureProjects = await db.WorkspaceProjects
            .Where(p => p.WorkspaceId == workspaceId
                        && p.WorkspaceFeatureContextId == contextId.Value
                        && !p.IsGenerated)
            .OrderBy(p => p.ProjectId)
            .ToListAsync(cancellationToken);
        var projectKeyComparer = new ProjectKeyComparer();
        var featureProjectsByKey = new Dictionary<(int RepositoryId, string Name), WorkspaceProject>(projectKeyComparer);
        foreach (var p in existingFeatureProjects)
            featureProjectsByKey.TryAdd((p.RepositoryId, SeedProjectKey(p)), p);

        // projectIdMap: special real ProjectId -> Feature-context project (cloned or Sync-preexisting).
        // Sources are visited in a fixed order, so when two sources share one identity the first always wins and the
        // others map onto the same Feature project (their edges collapse into its edges).
        var projectIdMap = new Dictionary<int, WorkspaceProject>();
        var inserted = 0;
        var updated = 0;
        var collisions = 0;
        foreach (var src in realSpecialProjects
                     .OrderBy(p => p.RepositoryId)
                     .ThenBy(p => p.ProjectName.Trim(), StringComparer.OrdinalIgnoreCase)
                     .ThenBy(p => p.ProjectName, StringComparer.Ordinal)
                     .ThenBy(p => p.ProjectId))
        {
            var name = src.ProjectName.Trim();
            var key = (src.RepositoryId, SeedProjectKey(src));
            if (featureProjectsByKey.TryGetValue(key, out var existing))
            {
                var isNewThisRun = db.Entry(existing).State == EntityState.Added;
                if (isNewThisRun)
                {
                    collisions++;
                    logger.LogWarning(
                        "Feature {ContextId}: source projects '{First}' and '{Second}' in repository {RepositoryId} share one project identity; both map to one Feature project.",
                        contextId.Value, existing.ProjectName, src.ProjectName, src.RepositoryId);
                }
                else
                {
                    updated++;
                }

                existing.ProjectType = src.ProjectType;
                existing.ProjectFilePath = src.ProjectFilePath;
                existing.TargetFramework = src.TargetFramework;
                existing.PackageId = src.PackageId;
                existing.RefreshIdentityKey();
                projectIdMap[src.ProjectId] = existing;
                continue;
            }

            var clone = new WorkspaceProject
            {
                WorkspaceId = workspaceId,
                WorkspaceFeatureContextId = contextId.Value,
                RepositoryId = src.RepositoryId,
                ProjectName = name,
                ProjectType = src.ProjectType,
                ProjectFilePath = src.ProjectFilePath,
                TargetFramework = src.TargetFramework,
                PackageId = src.PackageId,
                IsGenerated = false
            };
            clone.RefreshIdentityKey();
            db.WorkspaceProjects.Add(clone);
            featureProjectsByKey[key] = clone;
            projectIdMap[src.ProjectId] = clone;
            inserted++;
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Feature {ContextId}: projection seed projects Workspace={WorkspaceId} Inserted={Inserted} Updated={Updated} Collisions={Collisions} Source=Seed",
            contextId.Value, workspaceId, inserted, updated, collisions);

        if (projectIdMap.Count > 0)
        {
            var srcIds = projectIdMap.Keys.Concat(generatedSpecialIds).ToList();
            var deps = await db.ProjectDependencies
                .AsNoTracking()
                .Where(d => srcIds.Contains(d.DependentProjectId) || srcIds.Contains(d.ReferencedProjectId))
                .ToListAsync(cancellationToken);

            var featureProjectIds = projectIdMap.Values.Select(p => p.ProjectId).ToList();
            var existingEdgeKeys = await db.ProjectDependencies
                .AsNoTracking()
                .Where(d => featureProjectIds.Contains(d.DependentProjectId))
                .Select(d => new { d.DependentProjectId, d.ReferencedProjectId })
                .ToListAsync(cancellationToken);
            var existingEdgeSet = existingEdgeKeys
                .Select(e => (e.DependentProjectId, e.ReferencedProjectId))
                .ToHashSet();

            foreach (var dep in deps)
            {
                if (!projectIdMap.TryGetValue(dep.DependentProjectId, out var depClone))
                    continue;

                int referencedId;
                if (projectIdMap.TryGetValue(dep.ReferencedProjectId, out var refClone))
                    referencedId = refClone.ProjectId;
                else if (generatedSpecialIds.Contains(dep.ReferencedProjectId))
                    referencedId = dep.ReferencedProjectId; // shared workspace-global generated row
                else
                    continue;

                var edgeKey = (depClone.ProjectId, referencedId);
                if (!existingEdgeSet.Add(edgeKey))
                    continue;

                db.ProjectDependencies.Add(new ProjectDependency
                {
                    DependentProjectId = depClone.ProjectId,
                    ReferencedProjectId = referencedId,
                    Version = dep.Version
                });
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        // Recompute levels from the cloned Feature graph so headers match projects/deps even when
        // special-Workspace context state was missing DependencyLevel.
        try
        {
            await using var statsScope = scopeFactory.CreateAsyncScope();
            var recomputeScope = statsScope.ServiceProvider.GetRequiredService<WorkspaceStateRecomputeScope>();
            await recomputeScope.RecomputeDependencyStatsAsync(workspaceId, contextId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Feature {ContextId}: dependency-level recompute after seed failed; copied levels may still apply.",
                contextId.Value);
        }

        var featureContext = await db.WorkspaceFeatureContexts
            .FirstAsync(c => c.WorkspaceFeatureContextId == contextId.Value, cancellationToken);
        featureContext.IsInSync = links.All(l => l.SyncStatus == RepoSyncStatus.InSync);
        if (featureContext.IsInSync)
            featureContext.LastSyncedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<int, string?>> GetParentBranchNamesByRepositoryIdAsync(
        WorkspaceFeatureContextId featureContextId,
        CancellationToken cancellationToken = default)
    {
        var info = await contextResolver.GetRequiredAsync(featureContextId, cancellationToken: cancellationToken);
        if (info.IsSpecialWorkspace)
            return new Dictionary<int, string?>();

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureRepositories
            .AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .Join(
                db.WorkspaceRepositories.AsNoTracking(),
                r => r.WorkspaceRepositoryId,
                l => l.WorkspaceRepositoryId,
                (r, l) => new { l.RepositoryId, r.ParentBranchName })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(x => x.RepositoryId, x => x.ParentBranchName);
    }

    private async Task<HeadSnapshot> GetHeadSnapshotAsync(
        Workspace workspace,
        IReadOnlyList<string> repositoryNames,
        string? workspaceRepositoryName,
        string collisionBranchName,
        CancellationToken cancellationToken)
    {
        var root = await workspaceService.GetRootPathForWorkspaceAsync(workspace, cancellationToken);
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.GetHeadCommits,
            new
            {
                workspaceId = workspace.WorkspaceId,
                workspaceName = workspace.Name,
                workspaceRoot = root,
                repositoryNames,
                workspaceRepositoryName,
                collisionBranchName
            },
            cancellationToken);

        // Without an answer there is no commit either, and the caller stops on that.
        var payload = response.Success
            ? WorkerResponseJson.DeserializeWorkerResponse<GetHeadCommitsWorkerResponse>(response.Data)
            : null;
        return new HeadSnapshot(
            payload?.Commits ?? [],
            payload?.Branches ?? [],
            payload?.Tags ?? [],
            payload?.BranchCollisions ?? [],
            payload?.HasOrigin ?? [],
            payload?.BranchTrackedOnOrigin ?? []);
    }

    private async Task EnsureManagedFeatureStorageRootAsync(Workspace workspace, CancellationToken cancellationToken)
    {
        // Keep any already-persisted root so reconfiguring Settings does not orphan existing Features.
        // Relocate only the legacy drive-root bug (C:\.graymoon\...).
        if (!string.IsNullOrWhiteSpace(workspace.ManagedFeatureStorageRoot)
            && !WorkerPath.IsLegacyWindowsDriveRootGraymoonPath(workspace.ManagedFeatureStorageRoot))
            return;

        var storageRoot = await workspaceService.ResolveFeatureStorageRootPathAsync(
            persistIfMissing: true,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(storageRoot))
            throw new InvalidOperationException(
                "Feature storage root is not configured. Set it on the Settings page (or connect the Worker so the host user profile can be used as the default).");

        // Keep the Worker-facing Feature storage root in whichever shape the Worker already
        // uses (Windows or POSIX) - never the App's own OS (it may run in a Linux Docker container).
        workspace.ManagedFeatureStorageRoot = WorkerPath.Combine(storageRoot, workspace.Name, "features");
    }

    private static RemoveFeatureClassification Classify(IReadOnlyList<RemoveFeatureRepositoryPlan> plans)
    {
        // A previous delete error (folder busy, permission denied) stays on the repository line as
        // Warning. It does not override pull-request classification: the retry is the same removal
        // once the folder is free. A missing worktree is different - GrayMoon cannot confirm the folder.
        if (plans.Any(p => !p.WorktreeExists))
            return RemoveFeatureClassification.NeedsRepair;
        // Merged PRs and never-created PRs (fresh Feature with no commits/PR) are Completed-equivalent
        // so Remove is automatically safe when the live worktree is clean.
        if (plans.All(IsPrMergedOrNeverCreated))
            return RemoveFeatureClassification.Completed;
        if (plans.Any(p => string.Equals(p.PullRequestState, "closed", StringComparison.OrdinalIgnoreCase)
                           && p.PullRequestMerged != true))
            return RemoveFeatureClassification.Abandoned;
        return RemoveFeatureClassification.Active;
    }

    /// <summary>
    /// True when the repo's PR is merged, or it has no commits beyond the default branch and no PR was
    /// ever opened (null/empty number and state). A repo with live commits ahead of default but no PR
    /// yet is not in this bucket - it still has work pending a pull request. EffectiveAheadOfDefault
    /// reads the Feature branch's own count for a non-pinned repo (09 SB-2), never the checked-out
    /// branch; a null count (unknown) is never treated as zero.
    /// </summary>
    private static bool IsPrMergedOrNeverCreated(RemoveFeatureRepositoryPlan p) =>
        // A read-only snapshot never has a pull request. It has no pending work while it is unchanged.
        p.IsReferenceSnapshot
            ? p.IsUnchangedReferenceSnapshot
            : p.PullRequestMerged == true
        || (p.EffectiveAheadOfDefault == 0 && p.PullRequestNumber is null or 0 && string.IsNullOrWhiteSpace(p.PullRequestState));

    /// <summary>
    /// Forwards progress to the structural overlay operation (so BackgroundJobOverlay updates)
    /// and to any caller-supplied progress sink. Both have the report before <c>Report</c> returns, in the order
    /// the operation reported: a caller reads its sink as soon as the operation has returned (issue 577).
    /// </summary>
    internal static IProgress<OperationProgress> BindOverlayProgress(
        IWorkspaceLockedOperation op,
        IProgress<OperationProgress>? progress)
        => new SynchronousOperationProgress(p =>
        {
            op.ReportProgress(p);
            progress?.Report(p);
        });

    private static CreateFeatureResult FailCreate(string condition, string error) => new()
    {
        Success = false,
        Condition = condition,
        Error = error
    };

    private sealed class GetHeadCommitsWorkerResponse
    {
        [JsonPropertyName("commits")]
        public Dictionary<string, string>? Commits { get; set; }

        [JsonPropertyName("branches")]
        public Dictionary<string, string>? Branches { get; set; }

        [JsonPropertyName("tags")]
        public Dictionary<string, string>? Tags { get; set; }

        [JsonPropertyName("branchCollisions")]
        public Dictionary<string, List<string>>? BranchCollisions { get; set; }

        [JsonPropertyName("hasOrigin")]
        public Dictionary<string, bool>? HasOrigin { get; set; }

        [JsonPropertyName("branchTrackedOnOrigin")]
        public Dictionary<string, bool>? BranchTrackedOnOrigin { get; set; }
    }
}
