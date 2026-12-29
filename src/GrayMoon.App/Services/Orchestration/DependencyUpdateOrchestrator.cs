using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.Application.Features;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Workspaces;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.Orchestration;

/// <summary>
/// Runs the dependency-update workflow: refresh projects, build plan, then per level (or single-level):
/// sync .csproj files, commit changes, refresh repo version. Commits are required before moving to the next level.
/// A workspace without dependency-aware update gets only the version-file part of that workflow.
/// Stateless; no UI types. Caller provides progress and error callbacks.
/// </summary>
public sealed class DependencyUpdateOrchestrator(
    WorkspaceGitService workspaceGitService,
    WorkspaceFileVersionService fileVersionService,
    WorkspaceRepository workspaceRepository,
    WorkspaceProjectRepository workspaceProjectRepository,
    IOptions<WorkspaceOptions> workspaceOptions,
    IServiceScopeFactory scopeFactory,
    IWorkspaceCapabilitiesResolver capabilitiesResolver,
    IWorkerSyncNotificationBarrier syncNotificationBarrier,
    AppBackgroundWorkStateService appBackgroundWork,
    ILogger<DependencyUpdateOrchestrator> logger) : IDependencyUpdateLane
{
    private readonly int _maxConcurrent = Math.Max(1, workspaceOptions?.Value?.MaxParallelOperations ?? 8);

    /// <summary>
    /// Runs the full update flow per dependency level:
    /// refresh projects, update+commit version files, sync+commit csproj deps, refresh repo versions.
    /// Walks all dependency levels (up to <paramref name="maxLevel"/>) so version-file work that appears
    /// after a lower-level commit is not skipped. Csproj sync is scoped to <paramref name="repoIdsToUpdate"/>.
    /// Stops after collecting every commit error at a level (files must not be left dirty as a successful update).
/// Reports repository failures via <paramref name="onRepoError"/> and failures without a repository id via <paramref name="onLevelError"/>.
    /// </summary>
    /// <param name="repoIdsToUpdate">Optional. When set, only these repositories are considered for the update plan and all steps.</param>
    /// <param name="commitMessage">Optional user-supplied commit subject line. When provided, replaces the default subject in all commits created during this update.</param>
    /// <param name="includeDepsInCommitMessage">When true, the list of updated packages is appended to the commit message body.</param>
    /// <param name="maxLevel">Optional. When set, only repositories at or below this dependency level are processed; higher levels are skipped.</param>
    /// <param name="runId">Optional caller-supplied correlation id included in every log line for this run so it can be filtered from application logs.</param>
    /// <param name="onLevelCompleted">
    /// Optional. Raised once after each dependency level has been fully updated and committed - including levels with
    /// nothing to update, whose repositories may still hold unpushed commits - and never for a level that failed. A
    /// push running alongside the update uses it to start pushing the lowest levels while higher ones are still updating.
    /// </param>
    /// <param name="onlyRepositoryIds">
    /// Optional. The only repositories this run may write to or commit in, version files included.
    /// <paramref name="repoIdsToUpdate"/> limits the project files only: it still commits version files elsewhere.
    /// </param>
    public async Task<DependencyUpdateRunResult> RunAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress,
        Action<int, string> onRepoError,
        Action<int, string> onLevelError,
        Action? onAppSideComplete = null,
        IReadOnlySet<int>? repoIdsToUpdate = null,
        string? commitMessage = null,
        bool includeDepsInCommitMessage = true,
        int? maxLevel = null,
        string? runId = null,
        Func<DependencyLevelCompletion, Task>? onLevelCompleted = null,
        IReadOnlySet<int>? onlyRepositoryIds = null)
    {
        runId = GrayMoon.Abstractions.Logging.GrayMoonOperationContext.EnsureId(runId);

        // Non-null empty set means the caller determined no repos need work.
        if (repoIdsToUpdate is { Count: 0 })
        {
            logger.LogInformation("[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: caller passed an empty repoIdsToUpdate set; nothing to do.", runId, workspaceId);
            return DependencyUpdateRunResult.Ok();
        }

        logger.LogInformation(
            "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: starting update run. Scope={Scope}, MaxLevel={MaxLevel}",
            runId, workspaceId,
            repoIdsToUpdate == null ? "all repos (live, per level)" : $"{repoIdsToUpdate.Count} repo(s): [{string.Join(",", repoIdsToUpdate)}]",
            maxLevel?.ToString() ?? "none");

        var setProgress = progress.ToMessageAction();

        // Everything below decides from stored repository state (versions, unpushed commits, upstream). Hook syncs the
        // App has already received but not yet applied would otherwise land mid-run: late enough to hide a repository's
        // unpushed commit from the push plan, or to overwrite the state this run has just refreshed.
        await PendingSyncNotificationWait.WaitAsync(syncNotificationBarrier, appBackgroundWork, workspaceId, setProgress, cancellationToken);

        var hadError = false;
        var allSyncedRepoIds = new HashSet<int>();
        var sink = new OperationErrorSink(workspaceId, logger, onRepoError, onLevelError);
        void OnRepoError(int repoId, string msg)
        {
            hadError = true;
            sink.Repository(repoId, msg);
        }
        void OnLevelError(int level, string msg)
        {
            hadError = true;
            sink.Level(level, msg);
        }

        // The file-version check reads the stored HEAD commit. A HEAD moved without a hook GrayMoon hears (git reset, a
        // rebase, a foreign core.hooksPath) would leave it old, so the commits version files use are read once here.
        if (await RefreshCommitTokenHeadsAsync(workspaceId, contextId, setProgress, cancellationToken) is { } commitError)
        {
            OnLevelError(0, commitError);
            return await FailedAsync();
        }

        if (!(await capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).UsesDependencyAwareUpdate)
        {
            var versionFilesOk = await RunVersionFileUpdateAsync(
                workspaceId, contextId, cancellationToken, setProgress, onAppSideComplete, OnRepoError, OnLevelError, commitMessage, runId, onlyRepositoryIds);
            return await WithLeftOutAsync(
                versionFilesOk && !hadError ? DependencyUpdateRunResult.Ok() : DependencyUpdateRunResult.Failed(),
                workspaceId, contextId, repoIdsToUpdate, onlyRepositoryIds, maxLevel, runId, cancellationToken);
        }

        // Step 1: Refresh project data from .csproj files on disk.
        setProgress("Reading project files...");
        await workspaceGitService.RefreshWorkspaceProjectsAsync(
            workspaceId,
            contextId,
            onProgress: (c, t, _) => setProgress($"Read {c} of {t} project files"),
            onRepoError: OnRepoError,
            repositoryIds: repoIdsToUpdate,
            cancellationToken);
        if (hadError)
        {
            logger.LogWarning("[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: aborting after RefreshWorkspaceProjectsAsync error.", runId, workspaceId);
            return await FailedAsync();
        }

        // Start check (effective versions, D3): with fresh registry answers, decide which repositories reuse their parent's
        // published packages. A repository whose packages cannot be verified stops the run here, before any change.
        setProgress("Verifying published packages...");
        var startCheck = await ResolveEffectiveVersionsAsync(workspaceId, contextId, repositoryIds: null, startCheck: true, cancellationToken, progress);
        if (startCheck.StopMessage is { } stopMessage)
        {
            OnLevelError(0, stopMessage);
            return await FailedAsync();
        }

        foreach (var notice in startCheck.Decisions.Where(d => d.ReasonCode == EffectiveVersionReasonCodes.PackageNotPublished && d.Message != null))
            setProgress(notice.Message!);

        // Step 2+: Walk every dependency level (up to maxLevel). Do not limit the level walk to the
        // initial reposNeedingWork set - a lower-level csproj commit refreshes GitVersion and can mark
        // higher-level version files out of date; those repos must still be visited for file updates.
        var levelRepoIds = await GetRepositoryIdsByDependencyLevelAsync(workspaceId, contextId, onlyRepositoryIds, OnLevelError, cancellationToken);
        if (maxLevel.HasValue)
            levelRepoIds = levelRepoIds.Where(x => x.Level <= maxLevel.Value).ToList();
        if (levelRepoIds.Count == 0)
            hadError = true;
        if (hadError)
            return await FailedAsync();

        logger.LogInformation(
            "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: {LevelCount} level(s) to walk: {Levels}",
            runId, workspaceId, levelRepoIds.Count,
            string.Join(", ", levelRepoIds.Select(l => $"L{l.Level}={l.RepoIds.Count} repo(s)")));

        // What the level being walked committed or synced, so the hand-off below can describe it. Reset per level.
        var levelCommittedRepoIds = new HashSet<int>();
        var levelSyncedRepoIds = new HashSet<int>();

        // Walks one level. Every early exit is a plain return: the caller tells success from failure by hadError.
        async Task WalkLevelAsync(int level, IReadOnlySet<int> repoIds)
        {
            // Re-fetch per level: RefreshRepositoryVersionsAsync updates OutOfDateFileRepos in the DB
            // after each level commits, so re-reading here ensures newly out-of-date files at higher
            // levels are not skipped.
            // One check that starts after the whole previous level was persisted, so a repo whose only pending work is
            // version files (e.g. a high level with no csproj work) is not skipped here on a stale OutOfDateFileRepos flag.
            if (level > levelRepoIds[0].Level)
                await fileVersionService.CheckAndPersistFileVersionStatusAsync(workspaceId, contextId, cancellationToken);

            // Context-scoped: a Feature persists the out-of-date count only on its context state, not on the shared link.
            var outOfDateFileRepoIds = await workspaceRepository.GetRepositoryIdsWithOutOfDateFilesAsync(workspaceId, contextId.Value, cancellationToken);

            // Csproj sync stays scoped to the caller's selection (or all repos at this level when null).
            var csprojScope = repoIdsToUpdate != null
                ? (IReadOnlySet<int>)repoIds.Where(repoIdsToUpdate.Contains).ToHashSet()
                : repoIds;

            var hasFileWork = repoIds.Any(outOfDateFileRepoIds.Contains);

            if (repoIdsToUpdate != null)
            {
                var excludedByScope = repoIds.Where(id => !repoIdsToUpdate.Contains(id)).ToList();
                if (excludedByScope.Count > 0)
                {
                    logger.LogInformation(
                        "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: {ExcludedCount} repo(s) excluded from csproj scope by caller's repoIdsToUpdate: [{ExcludedIds}]",
                        runId, workspaceId, level, excludedByScope.Count, string.Join(",", excludedByScope));
                }
            }

            logger.LogInformation(
                "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: starting. TotalRepos={TotalRepos}, CsprojScope={CsprojScope}, HasFileWork={HasFileWork}",
                runId, workspaceId, level, repoIds.Count, csprojScope.Count, hasFileWork);
            var outOfDateIds = repoIds.Where(outOfDateFileRepoIds.Contains).OrderBy(id => id).ToList();
            var currentFileIds = repoIds.Where(id => !outOfDateFileRepoIds.Contains(id)).OrderBy(id => id).ToList();
            logger.LogInformation(
                "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: update invocation state. OutOfDateVersionFiles=[{OutOfDateVersionFiles}] NoOutOfDateVersionFiles=[{NoOutOfDateVersionFiles}] CsprojScope=[{CsprojScopeIds}]",
                runId,
                workspaceId,
                level,
                outOfDateIds.Count == 0 ? "none" : string.Join(",", outOfDateIds),
                currentFileIds.Count == 0 ? "none" : string.Join(",", currentFileIds),
                csprojScope.Count == 0 ? "none" : string.Join(",", csprojScope.OrderBy(id => id)));

            if (!hasFileWork && csprojScope.Count == 0)
            {
                logger.LogInformation("[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: skipped (no file work, empty csproj scope).", runId, workspaceId, level);
                return;
            }

            // The level is the report's stage, shown apart from the one-line message.
            var levelStage = OperationStage.Level(level, levelRepoIds[^1].Level);
            Action<string> levelProgress = msg => progress?.Report(new OperationProgress(msg) { Stage = levelStage });

            // Version files must be committed first because those commits can change
            // versions consumed by dependency updates at this and higher levels.
            (bool vfOk, IReadOnlyList<int> vfCommittedRepoIds) = await UpdateAndCommitVersionFilesAsync(
                workspaceId,
                contextId,
                repoIds,
                outOfDateFileRepoIds,
                level,
                cancellationToken,
                levelProgress,
                onAppSideComplete,
                OnRepoError,
                OnLevelError,
                commitMessage,
                runId);
            if (!vfOk)
            {
                hadError = true;
                return;
            }

            levelCommittedRepoIds.UnionWith(vfCommittedRepoIds);
            logger.LogInformation(
                "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: version-file commit result: {CommittedCount} repo(s) committed: [{CommittedIds}]",
                runId, workspaceId, level, vfCommittedRepoIds.Count, string.Join(",", vfCommittedRepoIds));

            // Version-file commits can change GitVersion consumed by this level's csproj plan.
            // Refresh before GetUpdatePlanAsync / SyncDependenciesAsync, not only when csprojScope is empty.
            if (vfCommittedRepoIds.Count > 0
                && !await RefreshRepositoryVersionsAsync(vfCommittedRepoIds, workspaceId, contextId, cancellationToken, levelProgress, onAppSideComplete, OnRepoError))
            {
                hadError = true;
                return;
            }

            if (csprojScope.Count == 0)
                return;

            var (payload, _) = await workspaceGitService.GetUpdatePlanAsync(workspaceId, contextId, csprojScope, cancellationToken);
            var reposAtLevel = payload
                .Where(p => csprojScope.Contains(p.RepoId))
                .ToList();

            logger.LogInformation(
                "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: GetUpdatePlanAsync found {PendingCount} of {ScopeCount} scoped repo(s) with pending csproj changes: [{PendingIds}]",
                runId, workspaceId, level, reposAtLevel.Count, csprojScope.Count, string.Join(",", reposAtLevel.Select(r => r.RepoId)));

            if (reposAtLevel.Count == 0)
                return;

            levelProgress($"Updating {reposAtLevel.Count} {(reposAtLevel.Count == 1 ? "repository" : "repositories")}...");
            var syncedRepoIds = await workspaceGitService.SyncDependenciesAsync(
                workspaceId,
                contextId,
                onProgress: (c, t, _) => levelProgress($"Syncing {c} of {t}"),
                onRepoError: OnRepoError,
                repoIdsToSync: csprojScope,
                cancellationToken);
            allSyncedRepoIds.UnionWith(syncedRepoIds);
            levelSyncedRepoIds.UnionWith(syncedRepoIds);

            logger.LogInformation(
                "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: SyncDependenciesAsync synced {SyncedCount} of {AttemptedCount} repo(s): [{SyncedIds}]",
                runId, workspaceId, level, syncedRepoIds.Count, reposAtLevel.Count, string.Join(",", syncedRepoIds));

            if (hadError)
                return;

            var reposToCommit = reposAtLevel.Where(r => syncedRepoIds.Contains(r.RepoId)).ToList();
            if (reposToCommit.Count == 0)
                return;

            levelProgress("Committing...");
            var commitResults = await workspaceGitService.CommitDependencyUpdatesAsync(
                workspaceId,
                contextId,
                reposToCommit,
                onProgress: (c, t, _) =>
                {
                    levelProgress($"Committed {c} of {t}");
                    if (c == t)
                        onAppSideComplete?.Invoke();
                },
                cancellationToken,
                commitMessageOverride: commitMessage,
                includeDepsInCommitMessage: includeDepsInCommitMessage,
                skipHooks: true);

            var classified = DependencyCommitResults.Classify(
                commitResults,
                reposToCommit.Select(r => r.RepoId).ToHashSet());
            foreach (var (repoId, errMsg) in classified.Errors)
                OnRepoError(repoId, errMsg);
            var csprojCommittedRepoIds = classified.CommittedRepoIds;
            levelCommittedRepoIds.UnionWith(csprojCommittedRepoIds);

            logger.LogInformation(
                "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: committed csproj changes for {CommittedCount} repo(s): [{CommittedIds}]",
                runId, workspaceId, level, csprojCommittedRepoIds.Count, string.Join(",", csprojCommittedRepoIds));

            if (hadError)
                return;

            if (csprojCommittedRepoIds.Count > 0
                && !await RefreshRepositoryVersionsAsync(csprojCommittedRepoIds, workspaceId, contextId, cancellationToken, levelProgress, onAppSideComplete, OnRepoError))
            {
                hadError = true;
                return;
            }

            logger.LogInformation("[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: completed.", runId, workspaceId, level);
        }

        foreach (var (level, repoIds) in levelRepoIds)
        {
            if (hadError)
                break;

            if (repoIds.Count == 0)
                continue;

            levelCommittedRepoIds.Clear();
            levelSyncedRepoIds.Clear();
            await WalkLevelAsync(level, repoIds);
            if (hadError)
                break;

            if (onLevelCompleted != null)
                await onLevelCompleted(new DependencyLevelCompletion(
                    level,
                    repoIds,
                    levelCommittedRepoIds.ToHashSet(),
                    levelSyncedRepoIds.ToHashSet()));
        }

        // Finalize: one recompute for the whole update (effective versions, the file-version check, dependency stats),
        // then the broadcast so the grid refreshes.
        if (!hadError)
        {
            onAppSideComplete?.Invoke();
            await workspaceGitService.RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);
        }

        logger.LogInformation(
            "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: run finished. HadError={HadError}, TotalSyncedRepos={SyncedCount}",
            runId, workspaceId, hadError, hadError ? 0 : allSyncedRepoIds.Count);

        return await WithLeftOutAsync(
            hadError ? DependencyUpdateRunResult.Failed() : DependencyUpdateRunResult.Ok(allSyncedRepoIds),
            workspaceId, contextId, repoIdsToUpdate, onlyRepositoryIds, maxLevel, runId, cancellationToken);

        // Every end of a run names what it left out, also one that stopped at a check.
        Task<DependencyUpdateRunResult> FailedAsync() => WithLeftOutAsync(
            DependencyUpdateRunResult.Failed(), workspaceId, contextId, repoIdsToUpdate, onlyRepositoryIds, maxLevel, runId, cancellationToken);
    }

    public Task<DependencyUpdateRunResult> DescribeStoppedRunAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int? maxLevel, string? runId, CancellationToken cancellationToken)
        => WithLeftOutAsync(
            DependencyUpdateRunResult.Ok(), workspaceId, contextId, repoIdsToUpdate: null, onlyRepositoryIds: null, maxLevel, runId, cancellationToken);

    /// <summary>
    /// Adds to the result of a run what it left out: the repositories of the policy, and the repositories the Feature does
    /// not have that a repository in the scope of the run depends on. The scope is what the run was asked to do, also when it
    /// stopped before it got there.
    /// </summary>
    private async Task<DependencyUpdateRunResult> WithLeftOutAsync(
        DependencyUpdateRunResult result,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? repoIdsToUpdate,
        IReadOnlySet<int>? onlyRepositoryIds,
        int? maxLevel,
        string? runId,
        CancellationToken cancellationToken)
    {
        var updatesProjects = (await capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).UsesDependencyAwareUpdate;
        var skipped = await workspaceGitService.GetSkippedRepositoriesAsync(
            workspaceId, contextId, updatesProjects ? RepositoryOperation.UpdateDependencies : RepositoryOperation.UpdateVersionFiles,
            RepositorySubjectSource.Context, cancellationToken);
        var skippedIds = skipped.Select(s => s.RepositoryId).ToHashSet();
        var outside = await workspaceProjectRepository.GetOutsideDependenciesAsync(workspaceId, contextId, cancellationToken);
        // An update of version files only has no levels.
        var levelOf = updatesProjects && maxLevel is not null && outside.Repositories.Count > 0
            ? (await workspaceProjectRepository.GetContextVersionAndLevelByRepoAsync(workspaceId, contextId.Value, cancellationToken)).Item2
            : null;
        var absent = AbsentDependenciesOf(
            outside,
            (dependentId, kind) => !skippedIds.Contains(dependentId)
                && (onlyRepositoryIds == null || onlyRepositoryIds.Contains(dependentId))
                && (levelOf == null || (levelOf.GetValueOrDefault(dependentId) ?? 0) <= maxLevel)
                && (kind == RepositoryDependencyCauseKind.VersionFile
                    || (updatesProjects && (repoIdsToUpdate == null || repoIdsToUpdate.Contains(dependentId)))));
        result = result with { AbsentDependencies = absent.Count == 0 ? null : absent };
        if (skipped.Count == 0)
            return result;

        logger.LogInformation(
            "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: {Count} repositories left out of the update: {Repositories}",
            runId, workspaceId, skipped.Count, string.Join(", ", skipped.Select(skip => $"{skip.RepositoryName} ({skip.Reason})")));
        return result with { Skipped = skipped };
    }

    /// <summary>
    /// The absent repositories that a member in the run depends on. One that is being added or needs repair is not absent: the
    /// policy names it already.
    /// </summary>
    private static List<AbsentDependency> AbsentDependenciesOf(OutsideDependencies outside, Func<int, RepositoryDependencyCauseKind, bool> isInRun)
    {
        var outsideIds = outside.Repositories.Select(r => r.RepositoryId).ToHashSet();
        var edgesTo = outside.Edges
            .Where(e => !outsideIds.Contains(e.DependentRepositoryId))
            .Select(e => e with { Kinds = [.. e.Kinds.Where(kind => isInRun(e.DependentRepositoryId, kind))] })
            .Where(e => e.Kinds.Count > 0)
            .ToLookup(e => e.ReferencedRepositoryId);
        return
        [
            .. outside.Repositories
                .Where(r => r.Reason.Membership == FeatureRepositoryMembership.Absent && edgesTo.Contains(r.RepositoryId))
                .Select(r => new AbsentDependency(
                    r.RepositoryId,
                    r.Reason.RepositoryName,
                    [.. edgesTo[r.RepositoryId].SelectMany(e => e.Kinds).Distinct().Order().Select(DescribeKind)],
                    [.. edgesTo[r.RepositoryId].Select(e => e.DependentName).Order(StringComparer.OrdinalIgnoreCase)])),
        ];
    }

    private static string DescribeKind(RepositoryDependencyCauseKind kind) => kind switch
    {
        RepositoryDependencyCauseKind.Project => "package reference",
        RepositoryDependencyCauseKind.GeneratedPackage => "generated package",
        RepositoryDependencyCauseKind.VersionFile => "version file",
        RepositoryDependencyCauseKind.Custom => "custom dependency",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The kind has no name."),
    };

    /// <summary>
    /// Update for a workspace without dependency-aware update: no project refresh, no dependency levels and no
    /// project-file rewrites. Out-of-date version files across every non-tag-pinned repository are updated and
    /// committed as one group, then the committed repositories' versions are refreshed.
    /// </summary>
    private async Task<bool> RunVersionFileUpdateAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        Action<string> setProgress,
        Action? onAppSideComplete,
        Action<int, string> onRepoError,
        Action<int, string> onLevelError,
        string? commitMessage,
        string? runId,
        IReadOnlySet<int>? onlyRepositoryIds)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
        {
            onLevelError(0, $"Workspace {workspaceId} not found.");
            return false;
        }

        var skippedIds = await workspaceGitService.GetSkippedRepositoryIdsAsync(
            workspaceId, contextId, RepositoryOperation.UpdateVersionFiles, RepositorySubjectSource.Context, cancellationToken);
        var repoIds = workspace.Repositories
            .Where(link => link.Repository != null && !skippedIds.Contains(link.RepositoryId))
            .Where(link => onlyRepositoryIds == null || onlyRepositoryIds.Contains(link.RepositoryId))
            .Select(link => link.RepositoryId)
            .ToHashSet();
        var outOfDateFileRepoIds = await workspaceRepository.GetRepositoryIdsWithOutOfDateFilesAsync(workspaceId, contextId.Value, cancellationToken);

        logger.LogInformation(
            "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: version-file update only. Repos={RepoCount}, WithOutOfDateFiles={FileRepoCount}",
            runId, workspaceId, repoIds.Count, repoIds.Count(outOfDateFileRepoIds.Contains));

        var (vfOk, vfCommittedRepoIds) = await UpdateAndCommitVersionFilesAsync(
            workspaceId,
            contextId,
            repoIds,
            outOfDateFileRepoIds,
            level: 0,
            cancellationToken,
            setProgress,
            onAppSideComplete,
            onRepoError,
            onLevelError,
            commitMessage,
            runId);
        if (!vfOk)
            return false;

        if (vfCommittedRepoIds.Count > 0
            && !await RefreshRepositoryVersionsAsync(vfCommittedRepoIds, workspaceId, contextId, cancellationToken, setProgress, onAppSideComplete, onRepoError))
            return false;

        onAppSideComplete?.Invoke();
        // The recompute runs the file-version check itself.
        await workspaceGitService.RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);
        return true;
    }

    /// <summary>
    /// Reads the HEAD commit of every repository a version file's <c>:commit</c> token names from the Worker and stores
    /// it, in a scope of its own. When a stored commit changed, the file-version check runs once so this run decides
    /// from the new commits. Returns the message to stop with when a commit could not be read; nothing was changed then.
    /// </summary>
    private async Task<string?> RefreshCommitTokenHeadsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        Action<string> setProgress,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var scopedFileVersions = scope.ServiceProvider.GetRequiredService<WorkspaceFileVersionService>();
        var (commits, error) = await scopedFileVersions.ReadLiveCommitTokenHeadsAsync(workspaceId, contextId, cancellationToken);
        if (error is not null)
            return error;
        if (commits.Count == 0)
            return null;

        setProgress("Reading current commits...");
        var changed = await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>()
            .WriteHeadCommitsAsync(contextId, commits, cancellationToken);
        if (changed > 0)
        {
            logger.LogInformation(
                "Update start: {Count} stored HEAD commit(s) differed from the checkout in workspace {WorkspaceId} context {ContextId}; version files are checked again.",
                changed, workspaceId, contextId.Value);
            await scopedFileVersions.CheckAndPersistFileVersionStatusAsync(workspaceId, contextId, cancellationToken);
        }

        return null;
    }

    private async Task<IReadOnlyList<(int Level, IReadOnlySet<int> RepoIds)>> GetRepositoryIdsByDependencyLevelAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? selectedRepositoryIds,
        Action<int, string> onLevelError,
        CancellationToken cancellationToken)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
        {
            onLevelError(0, $"Workspace {workspaceId} not found.");
            return [];
        }

        // Repositories pinned to a tag (detached HEAD) must never participate in update: sync/commit/version refresh corrupts persisted branch/tag state and can yield "(no branch)".
        var skippedIds = await workspaceGitService.GetSkippedRepositoryIdsAsync(
            workspaceId, contextId, RepositoryOperation.UpdateDependencies, RepositorySubjectSource.Context, cancellationToken);

        // Dependency level is per-context (a Feature's own graph can differ from the Workspace's), so read
        // it via WorkspaceRepositoryContextState when a row exists for that context, falling back to the
        // shared WorkspaceRepositoryLink.DependencyLevel only for the special Workspace - same rule as
        // WorkspaceProjectRepository.GetSyncDependenciesPayloadAsync/GetPushPlanPayloadAsync use for GitVersion.
        // Only a repository of the context is in the answer: a Feature updates its members.
        var (_, levelByRepo) = await workspaceProjectRepository.GetContextVersionAndLevelByRepoAsync(workspaceId, contextId.Value, cancellationToken);
        bool IsLeftOut(WorkspaceRepositoryLink link) => skippedIds.Contains(link.RepositoryId) || !levelByRepo.ContainsKey(link.RepositoryId);

        var levelRepoIds = workspace.Repositories
            .Where(link => link.Repository != null)
            .Where(link => !IsLeftOut(link))
            .Where(link => selectedRepositoryIds == null || selectedRepositoryIds.Contains(link.RepositoryId))
            .GroupBy(link => levelByRepo.TryGetValue(link.RepositoryId, out var level) ? level ?? 0 : 0)
            .OrderBy(g => g.Key)
            .Select(g => (Level: g.Key, RepoIds: (IReadOnlySet<int>)g.Select(x => x.RepositoryId).ToHashSet()))
            .ToList();

        if (levelRepoIds.Count > 0)
            return levelRepoIds;

        // Do not fall back to raw selectedRepositoryIds: tag-pinned IDs would incorrectly be scheduled here after the filter yields no groups.
        if (selectedRepositoryIds is { Count: > 0 })
        {
            var nonTaggedFromSelection = workspace.Repositories
                .Where(link => link.Repository != null && selectedRepositoryIds.Contains(link.RepositoryId))
                .Where(link => !IsLeftOut(link))
                .Select(link => link.RepositoryId)
                .ToHashSet();
            if (nonTaggedFromSelection.Count > 0)
                return [(0, nonTaggedFromSelection)];
        }

        onLevelError(0, "No repositories found for update.");
        return [];
    }

    /// <summary>
    /// The error shown on a repository that Update committed and could not refresh afterwards: the commit exists, and
    /// the row still shows the commit and version from before it.
    /// </summary>
    internal static string StateNotRefreshedMessage(string cause) =>
        $"{cause.TrimEnd().TrimEnd('.')}. The commit was made, but the repository's commit and version were not refreshed. Sync the repository.";

    private async Task<bool> RefreshRepositoryVersionsAsync(
        IReadOnlyList<int> repositoryIds,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        Action<string> setProgress,
        Action? onAppSideComplete,
        Action<int, string> onRepoError)
    {
        if (repositoryIds.Count == 0)
            return true;

        var totalRefresh = repositoryIds.Count;
        var completedRefresh = 0;
        var refreshed = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
        using var refreshSemaphore = new SemaphoreSlim(_maxConcurrent);
        var refreshTasks = repositoryIds.Select(async repoId =>
        {
            await refreshSemaphore.WaitAsync(cancellationToken);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var svc = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
                // No file-version check per repository: these run side by side, and one check follows below.
                var (refreshSuccess, refreshError) = await svc.SyncSingleRepositoryAsync(
                    repoId, workspaceId, contextId, cancellationToken, checkFileVersions: false);
                if (refreshSuccess)
                    refreshed[repoId] = true;
                var c = Interlocked.Increment(ref completedRefresh);
                setProgress($"Updating version {c} of {totalRefresh}...");
                return (RepoId: repoId, Success: refreshSuccess, Error: refreshError);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Refresh after commit failed for repository {RepositoryId} in workspace {WorkspaceId}", repoId, workspaceId);
                return (RepoId: repoId, Success: false, Error: (string?)ex.Message);
            }
            finally
            {
                refreshSemaphore.Release();
            }
        }).ToList();

        // These repositories were committed with hooks off, so this refresh is the only thing that stores their new
        // commit and version. One that is not refreshed keeps the old ones, and that is reported on the repository.
        (int RepoId, bool Success, string? Error)[] refreshResults;
        try
        {
            refreshResults = await Task.WhenAll(refreshTasks);
        }
        catch (OperationCanceledException)
        {
            foreach (var repoId in repositoryIds.Where(id => !refreshed.ContainsKey(id)))
                onRepoError(repoId, StateNotRefreshedMessage("Update was stopped"));
            throw;
        }

        var allRefreshed = true;
        foreach (var (repoId, success, err) in refreshResults)
        {
            if (success)
                continue;

            allRefreshed = false;
            onRepoError(repoId, StateNotRefreshedMessage(err ?? "Refresh version failed."));
        }

        if (!allRefreshed)
            return false;

        // These repositories committed, so they left their branch point: their effective version is their own from now on
        // (no Worker or registry call is made for them).
        await ResolveEffectiveVersionsAsync(workspaceId, contextId, repositoryIds.ToHashSet(), startCheck: false, cancellationToken);

        // One check for the whole batch, after every new version, HEAD commit and effective version is stored: the
        // version files of higher levels are now out of date, and a run that stops here must leave that visible.
        await fileVersionService.CheckAndPersistFileVersionStatusAsync(workspaceId, contextId, cancellationToken);

        onAppSideComplete?.Invoke();
        return true;
    }

    /// <summary>Resolves effective versions in a scope of its own, so the resolver's reads and writes never share this run's context.</summary>
    private async Task<GrayMoon.App.Services.Versions.EffectiveVersionResolution> ResolveEffectiveVersionsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? repositoryIds,
        bool startCheck,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        if (startCheck)
        {
            return await scope.ServiceProvider.GetRequiredService<GrayMoon.App.Services.Versions.EffectiveVersionStartCheck>()
                .RunAsync(workspaceId, contextId, repositoryIds, "Update", cancellationToken, progress);
        }

        return await scope.ServiceProvider.GetRequiredService<GrayMoon.App.Services.Versions.EffectiveVersionResolver>()
            .ResolveAsync(workspaceId, contextId, repositoryIds, bypassCache: false, cancellationToken);
    }

    /// <summary>
    /// Returns (success, committedRepoIds). committedRepoIds contains repo IDs where a version-file commit was actually created.
    /// </summary>
    private async Task<(bool Success, IReadOnlyList<int> CommittedRepoIds)> UpdateAndCommitVersionFilesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int> selectedRepositoryIds,
        IReadOnlySet<int> outOfDateFileRepoIds,
        int level,
        CancellationToken cancellationToken,
        Action<string> setProgress,
        Action? onAppSideComplete,
        Action<int, string> onRepoError,
        Action<int, string> onLevelError,
        string? commitMessageOverride = null,
        string? runId = null)
    {
        // Only call worker for repos that actually have out-of-date version files.
        var fileRepoIds = outOfDateFileRepoIds.Count > 0
            ? (IReadOnlySet<int>)selectedRepositoryIds.Intersect(outOfDateFileRepoIds).ToHashSet()
            : (IReadOnlySet<int>)new HashSet<int>();

        if (fileRepoIds.Count == 0)
            return (true, []);

        logger.LogInformation(
            "[UpdateOrchestrator {RunId}] Workspace {WorkspaceId}: Level {Level}: {FileRepoCount} repo(s) have out-of-date version files: [{FileRepoIds}]",
            runId, workspaceId, level, fileRepoIds.Count, string.Join(",", fileRepoIds));

        setProgress("Updating version files...");
        var (_, _, fileError, updatedFiles) = await fileVersionService.UpdateAllVersionsAsync(
            workspaceId,
            contextId,
            selectedRepositoryIds: fileRepoIds,
            filterPatternTokensToSelectedRepositories: false,
            onFileUpdated: null,
            cancellationToken: cancellationToken);

        if (fileError != null && !fileError.Contains("No version configurations", StringComparison.OrdinalIgnoreCase))
        {
            onLevelError(level, fileError);
            return (false, []);
        }

        if (updatedFiles is not { Count: > 0 })
            return (true, []);

        var byRepo = updatedFiles
            .GroupBy(x => (x.RepositoryId, x.RepoName))
            .Select(g => (g.Key.RepositoryId, g.Key.RepoName, (IReadOnlyList<string>)g.Select(x => x.FilePath).Distinct().ToList()))
            .ToList();

        // Never commit version-file changes for repos pinned to a tag.
        var skippedIds = await workspaceGitService.GetSkippedRepositoryIdsAsync(
            workspaceId, contextId, RepositoryOperation.Commit, RepositorySubjectSource.Context, cancellationToken);
        if (skippedIds.Count > 0)
            byRepo = byRepo.Where(r => !skippedIds.Contains(r.RepositoryId)).ToList();
        if (byRepo.Count == 0)
            return (true, []);

        setProgress("Committing updated versions...");
        var vfCommitResults = await workspaceGitService.CommitFilePathsAsync(
            workspaceId,
            contextId,
            byRepo,
            onProgress: (c, t, _) => setProgress($"Committed version files {c} of {t}"),
            cancellationToken: cancellationToken,
            commitMessageOverride: commitMessageOverride,
            skipHooks: true);

        var classified = DependencyCommitResults.Classify(vfCommitResults);
        foreach (var (repoId, errMsg) in classified.Errors)
            onRepoError(repoId, errMsg);
        if (classified.Errors.Count > 0)
            return (false, []);

        return (true, classified.CommittedRepoIds);
    }

}
