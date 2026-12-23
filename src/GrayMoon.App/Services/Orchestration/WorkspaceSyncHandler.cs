using GrayMoon.App.Services.Policy;
using GrayMoon.Application.Repositories.Policy;
using System.Collections.Concurrent;
using System.Diagnostics;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Queries;
using GrayMoon.Application.Features;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.Orchestration;

/// <summary>
/// Handles sync operations (git status, version, branch, commit counts) for workspace repositories.
/// Stateless; all state is provided via callbacks.
/// </summary>
public sealed partial class WorkspaceSyncHandler(
    ILogger<WorkspaceSyncHandler> logger,
    IServiceScopeFactory serviceScopeFactory,
    IOptions<WorkspaceOptions> workspaceOptions)
{
    private readonly int _maxConcurrent = Math.Max(1, workspaceOptions?.Value?.MaxParallelOperations ?? 16);


    public async Task<IReadOnlyDictionary<int, RepoGitVersionInfo>> RunSyncAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int>? repositoryIds,
        bool skipDependencyLevelPersistence,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress,
        Action<int, RepoGitVersionInfo> updateRepoGitInfo,
        Action<int, RepoSyncStatus> setRepoSyncStatus,
        Action? onAppSideComplete = null)
    {
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        var workspaceGitService = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();

        try
        {
            var results = await workspaceGitService.SyncAsync(
                workspaceId,
                contextId,
                onProgress: (completed, total, repoId, info) =>
                {
                    progress.Report($"Synchronized {completed} of {total}", completed, total);
                    var status = info.ToProgressStatus();
                    setRepoSyncStatus(repoId, status);
                    updateRepoGitInfo(repoId, info);
                },
                onAppSideComplete: onAppSideComplete,
                repositoryIds: repositoryIds,
                skipDependencyLevelPersistence: skipDependencyLevelPersistence,
                cancellationToken: cancellationToken);

            await RefreshGitChangesAfterSyncAsync(workspaceId, contextId, repositoryIds, cancellationToken);
            return results;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error running workspace sync for WorkspaceId={WorkspaceId}", workspaceId);
            throw;
        }
    }

    /// <summary>
    /// A sync can clone a repository that no watcher is leasing yet (a new Workspace repository) and
    /// then write files into it. The layout warm-up may already have run before that clone, and it
    /// does not run again until Changes is opened. Refresh here and persist before returning.
    /// A cancelled follow-up scan does not fail the sync that already completed.
    /// </summary>
    private async Task RefreshGitChangesAfterSyncAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int>? repositoryIds,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var scanner = scope.ServiceProvider.GetRequiredService<IGitChangesWorkspaceScanner>();
            if (repositoryIds is { Count: > 0 })
            {
                // One scanner call for the whole id set; the scanner bounds its own fan-out
                // (GitChangesOptions.MaxParallelRepositoryOperations).
                await scanner.ScanRepositoriesAsync(
                    workspaceId,
                    contextId,
                    repositoryIds.Distinct().ToList(),
                    cancellationToken,
                    persistImmediately: true);
            }
            else
            {
                await scanner.ScanWorkspaceAsync(
                    workspaceId,
                    contextId,
                    cancellationToken,
                    persistImmediately: true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Git Changes refresh after sync was cancelled for workspace {WorkspaceId}", workspaceId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Git Changes refresh after sync failed for workspace {WorkspaceId}", workspaceId);
        }
        finally
        {
            logger.LogDebug(
                "Git Changes refresh after sync finished WorkspaceId={WorkspaceId} ContextId={ContextId} RepositoryCount={RepositoryCount} Stage={Stage} ElapsedMs={ElapsedMs}",
                workspaceId,
                contextId.Value,
                repositoryIds?.Count ?? 0,
                "git-changes",
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>
    /// Freshness + safety analysis for Return to Default. Shared by UX, REST, and bulk callers.
    /// </summary>
    public async Task<ReturnToDefaultPlan> AnalyzeReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositoryIds);

        var ids = repositoryIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new ReturnToDefaultPlan(
                workspaceId,
                Array.Empty<ReturnToDefaultRepositoryPlan>(),
                CanProceedAutomatically: true,
                RequiresConfirmation: false,
                HasBlockingRepositories: false,
                BlockingReasons: Array.Empty<string>(),
                PullRequestRefreshFailed: false,
                AnalysisFailed: false,
                AnalysisError: null);
        }

        await using var scope = serviceScopeFactory.CreateAsyncScope();
        var git = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
        var prService = scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();
        var query = scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryLinkListQueryService>();
        var contextResolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();
        var isSpecialWorkspace = (await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace;
        if (!isSpecialWorkspace)
        {
            return ReturnToDefaultPlan.Failed(
                workspaceId,
                "Return to Default is Workspace-only. Stay on the Feature and update dependencies from default-branch versions after merges, or Remove Feature when finished.");
        }

        progress.Report(ids.Count == 1
            ? "Fetching latest branch state..."
            : $"Fetching latest branch state for {ids.Count} repositories...");

        var fetchDone = 0;
        var fetchFailed = false;
        using (var fetchSemaphore = new SemaphoreSlim(_maxConcurrent))
        {
            var fetchTasks = ids.Select(async repoId =>
            {
                await fetchSemaphore.WaitAsync(cancellationToken);
                try
                {
                    // Each concurrent fetch needs its own DbContext, so resolve a fresh WorkspaceGitService
                    // per repo rather than sharing the outer scope's instance across parallel tasks.
                    await using var repoScope = serviceScopeFactory.CreateAsyncScope();
                    var repoGit = repoScope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
                    return await repoGit.RefreshBranchesForRepositoryAsync(repoId, workspaceId, contextId, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Fetch failed during return-to-default analysis. WorkspaceId={WorkspaceId}, RepositoryId={RepositoryId}", workspaceId, repoId);
                    return false;
                }
                finally
                {
                    fetchSemaphore.Release();
                    var done = Interlocked.Increment(ref fetchDone);
                    if (ids.Count > 1)
                        progress.Report($"Fetched {done} of {ids.Count}...", done, ids.Count);
                }
            });

            var fetchResults = await Task.WhenAll(fetchTasks);
            fetchFailed = fetchResults.Any(success => !success);
        }

        if (fetchFailed)
            return ReturnToDefaultPlan.Failed(workspaceId, "Fetch failed. Return to default was aborted.");

        IReadOnlyDictionary<int, PullRequestRefreshOutcome>? prOutcomes = null;
        var mergedHeadShaByRepositoryId = new Dictionary<int, string?>();
        try
        {
            prOutcomes = await prService.RefreshPullRequestsAsync(workspaceId, ids, force: true, cancellationToken, mergedHeadShaByRepositoryId: mergedHeadShaByRepositoryId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "PR refresh failed during return-to-default analysis. WorkspaceId={WorkspaceId}", workspaceId);
        }

        var snapshots = await query.GetSnapshotsAsync(workspaceId, ids, contextId, isSpecialWorkspace, cancellationToken);
        var repoPlans = new List<ReturnToDefaultRepositoryPlan>(ids.Count);
        foreach (var repoId in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!snapshots.TryGetValue(repoId, out var dto))
                return ReturnToDefaultPlan.Failed(workspaceId, "Repository state could not be read. Return to default was aborted.");

            var pullRequestStateUnknown = prOutcomes is null || prOutcomes.GetValueOrDefault(repoId) == PullRequestRefreshOutcome.Failed;
            repoPlans.Add(ClassifyRepository(dto, pullRequestStateUnknown) with { MergedPullRequestHeadSha = mergedHeadShaByRepositoryId.GetValueOrDefault(repoId) });
        }

        return BuildPlan(workspaceId, repoPlans, repoPlans.Any(NeedsPullRequestAnswer));
    }

    /// <summary>
    /// Executes Return to Default with explicit options. Continues after per-repository failures.
    /// </summary>
    public async Task<OperationResult> ExecuteReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        ReturnToDefaultOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositoryIds);
        ArgumentNullException.ThrowIfNull(options);

        var ids = repositoryIds.Distinct().ToList();
        if (ids.Count == 0)
            return OperationResult.Ok();

        await using var scope = serviceScopeFactory.CreateAsyncScope();
        var git = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
        var query = scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryLinkListQueryService>();
        var contextResolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();
        var isSpecialWorkspace = (await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace;
        if (!isSpecialWorkspace)
            return OperationResult.Fail(
                "Return to Default is Workspace-only. Stay on the Feature and update dependencies from default-branch versions after merges, or Remove Feature when finished.");

        progress.Report(ids.Count == 1
            ? "Returning to default branch..."
            : $"Returning {ids.Count} repositories to default branch...");

        // Snapshot reads stay sequential on one DbContext; worker work runs in parallel with per-repo scopes.
        var workItems = new List<(int RepoId, string BranchName, bool DeleteRemote, bool ClosePr, int? PrNumber)>(ids.Count);
        var repoErrors = new ConcurrentDictionary<int, string>();
        var repoWarnings = new ConcurrentDictionary<int, string>();
        var skippedAlreadyOnDefault = 0;
        var skippedByPolicy = new List<RepositorySkip>();

        var snapshots = await query.GetSnapshotsAsync(workspaceId, ids, contextId, isSpecialWorkspace, cancellationToken);
        foreach (var repoId in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!snapshots.TryGetValue(repoId, out var dto))
            {
                repoErrors[repoId] = "Repository state could not be read.";
                continue;
            }

            // Tag checkouts and read-only repositories are never part of a bulk Return to Default - leave them untouched.
            var decision = RepositoryOperationPolicy.Evaluate(
                RepositoryOperation.ReturnToDefault, RepositoryOperationScope.Bulk, dto.ToPolicySubject(isFeatureContext: false));
            if (!decision.IsAllowed)
            {
                skippedByPolicy.Add(new RepositorySkip(repoId, dto.RepositoryName ?? string.Empty, decision.Reason, decision.Message ?? string.Empty));
                continue;
            }

            var needsSync = !string.IsNullOrWhiteSpace(dto.BranchName)
                && !string.Equals(dto.BranchName, dto.DefaultBranchName, StringComparison.Ordinal);
            if (!needsSync)
            {
                skippedAlreadyOnDefault++;
                continue;
            }

            workItems.Add((
                repoId,
                dto.BranchName!,
                options.DeleteRemoteBranch && dto.BranchHasUpstream == true,
                options.CloseOpenPullRequest && dto.PullRequestNumber is > 0 && IsOpenPullRequest(dto),
                dto.PullRequestNumber));
        }

        var completed = skippedAlreadyOnDefault;
        using (var semaphore = new SemaphoreSlim(_maxConcurrent, _maxConcurrent))
        {
            await Task.WhenAll(workItems.Select(async item =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    await using var repoScope = serviceScopeFactory.CreateAsyncScope();
                    var repoGit = repoScope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
                    var prService = repoScope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();

                    if (item.ClosePr && item.PrNumber is > 0)
                    {
                        try
                        {
                            await prService.ClosePullRequestAsync(workspaceId, item.RepoId, item.PrNumber.Value, cancellationToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            logger.LogWarning(ex, "Failed to close PR {PrNumber} for repository {RepositoryId} before return to default", item.PrNumber, item.RepoId);
                        }
                    }

                    var outcome = await repoGit.ReturnToDefaultDirectAsync(
                        workspaceId,
                        contextId,
                        item.RepoId,
                        item.BranchName,
                        deleteRemoteBranch: item.DeleteRemote,
                        allowForceDeleteLocalBranch: options.AllowForceDeleteLocalBranch,
                        cancellationToken);

                    if (!outcome.Success)
                        repoErrors[item.RepoId] = outcome.ErrorMessage ?? "Return to default failed.";
                    else if (outcome.Warning is { } warning)
                        repoWarnings[item.RepoId] = warning;
                }
                finally
                {
                    semaphore.Release();
                    var done = Interlocked.Increment(ref completed);
                    if (ids.Count > 1)
                        progress.Report($"Returned {done} of {ids.Count} to default branch", done, ids.Count);
                }
            }));
        }

        // One workspace-wide recompute after the whole batch (avoids N concurrent recompute races).
        await git.RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);

        if (repoErrors.Count > 0)
        {
            // Warnings are only for a run that succeeded, so a branch that was not deleted in a repository that did
            // return is written to the log here; the result names the repositories that failed.
            foreach (var warning in repoWarnings.Values)
                logger.LogWarning("Return to default: {Warning}", warning);

            return OperationResult.Fail("Return to default failed for one or more repositories.", repoErrors) with
            {
                Skipped = skippedByPolicy,
            };
        }

        // In the order the repositories were asked for, so the summary is the same on every run.
        var warnings = ids.Where(repoWarnings.ContainsKey).Select(id => repoWarnings[id]).ToList();
        return OperationResult.Ok() with
        {
            Skipped = skippedByPolicy,
            Warnings = warnings.Count > 0 ? warnings : null,
            WarningSummary = ReturnToDefaultWarnings.Summarize(warnings),
        };
    }

    /// <summary>
    /// Unattended Return to Default: analyze, require automatic eligibility, then execute with
    /// documented unattended options. Aborts the whole batch on the first blocker or failure.
    /// Bulk merge uses <see cref="ReturnToDefaultUnattendedBatchAsync"/>, which keeps per-repository outcomes.
    /// </summary>
    public async Task<UnattendedReturnToDefaultResult> ReturnToDefaultUnattendedAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyList<int> repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositoryIds);

        var ids = repositoryIds.Distinct().ToList();
        if (ids.Count == 0)
            return new UnattendedReturnToDefaultResult(false, "No repositories to return to default.");

        try
        {
            var plan = await AnalyzeReturnToDefaultAsync(workspaceId, contextId, ids, progress, cancellationToken);

            if (plan.AnalysisFailed)
                return new UnattendedReturnToDefaultResult(false, plan.AnalysisError ?? "Return to default was aborted.");

            if (plan.PullRequestRefreshFailed)
                return new UnattendedReturnToDefaultResult(false, "Could not refresh pull request state. Return to default was aborted.");

            if (!plan.CanProceedAutomatically)
            {
                var reason = plan.BlockingReasons.FirstOrDefault()
                    ?? "Return to default is not safe. Return to default was aborted.";
                return new UnattendedReturnToDefaultResult(false, reason);
            }

            var actionable = plan.Repositories
                .Where(r => !r.IsAlreadyOnDefault && !r.IsOnTag)
                .ToList();

            // Repositories the policy left out (on a tag, read only) are named in the result, not dropped silently.
            var skipped = plan.Repositories
                .Where(r => r.IsOnTag)
                .Select(r => r.IsReference
                    ? new RepositorySkip(r.RepositoryId, r.RepositoryName, RepositoryOperationReason.Reference, RepositoryOperationPolicy.ReferenceMessage)
                    : new RepositorySkip(r.RepositoryId, r.RepositoryName, RepositoryOperationReason.OnTag, RepositoryOperationPolicy.OnTagMessage))
                .ToList();

            if (actionable.Count == 0)
                return new UnattendedReturnToDefaultResult(true, null) { Skipped = skipped };

            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var git = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();

            progress.Report(actionable.Count == 1
                ? "Returning to default branch..."
                : $"Returning {actionable.Count} repositories to default branch...");

            // Bounded parallel fan-out (each task on its own DI scope/DbContext), matching Execute/Analyze.
            // The "abort the whole batch on first failure" contract is preserved: every task still runs
            // (an in-flight worker operation cannot be safely aborted mid-flight), but the first failure found
            // once the batch completes is what gets reported, same as the sequential version reported the
            // first failure it hit.
            var returnDone = 0;
            string? firstError = null;
            var warnings = new List<string>();
            using (var semaphore = new SemaphoreSlim(_maxConcurrent))
            {
                var tasks = actionable.Select(async repo =>
                {
                    await semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        await using var repoScope = serviceScopeFactory.CreateAsyncScope();
                        var repoGit = repoScope.ServiceProvider.GetRequiredService<WorkspaceGitService>();

                        // Unattended policy: delete remote when upstream exists; force-delete local when GitHub answered; never close PRs.
                        return await repoGit.ReturnToDefaultDirectAsync(
                            workspaceId,
                            contextId,
                            repo.RepositoryId,
                            repo.CurrentBranch!,
                            deleteRemoteBranch: repo.HasUpstream,
                            allowForceDeleteLocalBranch: !repo.PullRequestStateUnknown,
                            cancellationToken);
                    }
                    finally
                    {
                        semaphore.Release();
                        var done = Interlocked.Increment(ref returnDone);
                        if (actionable.Count > 1)
                            progress.Report($"Returned {done} of {actionable.Count} to default branch", done, actionable.Count);
                    }
                });

                var results = await Task.WhenAll(tasks);
                foreach (var outcome in results)
                {
                    if (!outcome.Success)
                        firstError ??= outcome.ErrorMessage ?? "Return to default failed. Return to default was aborted.";
                    else if (outcome.Warning is { } warning)
                        warnings.Add(warning);
                }
            }

            await git.RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);

            if (firstError != null)
            {
                foreach (var warning in warnings)
                    logger.LogWarning("Return to default: {Warning}", warning);
                return new UnattendedReturnToDefaultResult(false, firstError);
            }

            return new UnattendedReturnToDefaultResult(true, null) { Warnings = warnings, Skipped = skipped };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unattended return-to-default failed. WorkspaceId={WorkspaceId}", workspaceId);
            return new UnattendedReturnToDefaultResult(false, "Return to default failed. Return to default was aborted.");
        }
    }

    /// <summary>
    /// GitHub did not answer for this repository and its return could lose commits. With a stored count of zero commits beyond
    /// the default branch (<see cref="ReturnToDefaultRepositoryPlan.AheadOfDefaultIfKnown"/>) and nothing on the remote branch
    /// that was not pulled there is nothing to lose, so the answer is not needed; the return then runs without force.
    /// The agent's <c>McpReturnToDefault.Classify</c> reads the same facts the same way.
    /// </summary>
    private static bool NeedsPullRequestAnswer(ReturnToDefaultRepositoryPlan repo) =>
        repo is { PullRequestStateUnknown: true, IsAlreadyOnDefault: false, IsOnTag: false }
        && (repo.AheadOfDefaultIfKnown != 0 || (repo.HasUpstream && repo.IncomingCommits != 0));

    internal static ReturnToDefaultRepositoryPlan ClassifyRepository(WorkspaceRepositoryLinkListItemDto dto, bool pullRequestStateUnknown = false) =>
        ClassifyRepositoryCore(dto, pullRequestStateUnknown) with
        {
            PullRequestStateUnknown = pullRequestStateUnknown,
            OutgoingCommits = dto.OutgoingCommits,
            IncomingCommits = dto.IncomingCommits,
            UncommittedChangedFileCount = dto.UncommittedChangedFileCount,
            // The special Workspace's projection carries its HEAD as VersionHeadCommit (HeadCommit is the Feature's).
            HeadCommit = dto.HeadCommit ?? dto.VersionHeadCommit,
            AheadOfDefaultIfKnown = dto.DefaultBranchAheadCommits,
            HasUpstreamIfKnown = dto.BranchHasUpstream,
        };

    private static ReturnToDefaultRepositoryPlan ClassifyRepositoryCore(WorkspaceRepositoryLinkListItemDto dto, bool pullRequestStateUnknown)
    {
        // The plan's IsOnTag is the policy's answer: the repository is left out of Return to Default.
        var decision = RepositoryOperationPolicy.Evaluate(
            RepositoryOperation.ReturnToDefault, RepositoryOperationScope.Bulk, dto.ToPolicySubject(isFeatureContext: false));
        var isOnTag = !decision.IsAllowed;
        var isAlreadyOnDefault = !isOnTag
            && (string.IsNullOrWhiteSpace(dto.BranchName)
                || string.Equals(dto.BranchName, dto.DefaultBranchName, StringComparison.Ordinal));

        var ahead = dto.DefaultBranchAheadCommits ?? 0;
        // A stored state GitHub did not confirm does not make commits safe to discard.
        var prMergedOrClosed = !pullRequestStateUnknown
            && (dto.PullRequestMergedAt.HasValue
                || string.Equals(dto.PullRequestState, "closed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(dto.PullRequestState, "merged", StringComparison.OrdinalIgnoreCase));

        var prState = NormalizePullRequestState(dto);
        var hasUpstream = dto.BranchHasUpstream == true;

        if (isAlreadyOnDefault)
        {
            return new ReturnToDefaultRepositoryPlan(
                dto.RepositoryId,
                dto.RepositoryName,
                dto.BranchName,
                dto.DefaultBranchName,
                IsAlreadyOnDefault: true,
                IsOnTag: false,
                CommitsAheadOfDefault: ahead,
                HasUpstream: hasUpstream,
                PullRequestState: prState,
                PullRequestNumber: dto.PullRequestNumber,
                CanDiscardLocalBranchSafely: true,
                RemoteBranchCanBeDeleted: false,
                RequiresExplicitDiscardConfirmation: false,
                BlockingReason: null);
        }

        if (isOnTag)
        {
            // Tag checkouts are never part of Return to Default (or other mutating ops): leave them untouched.
            return new ReturnToDefaultRepositoryPlan(
                dto.RepositoryId,
                dto.RepositoryName,
                dto.BranchName,
                dto.DefaultBranchName,
                IsAlreadyOnDefault: false,
                IsOnTag: true,
                CommitsAheadOfDefault: ahead,
                HasUpstream: hasUpstream,
                PullRequestState: prState,
                PullRequestNumber: dto.PullRequestNumber,
                CanDiscardLocalBranchSafely: false,
                RemoteBranchCanBeDeleted: false,
                RequiresExplicitDiscardConfirmation: false,
                BlockingReason: null,
                IsReference: decision.Reason == RepositoryOperationReason.Reference);
        }

        // Without GitHub's answer a count that is not known is not read as zero.
        var mayLoseCommits = ahead > 0 || (pullRequestStateUnknown && dto.DefaultBranchAheadCommits is null);
        var requiresExplicitDiscard = mayLoseCommits && !prMergedOrClosed;
        var canDiscardSafely = !requiresExplicitDiscard;

        return new ReturnToDefaultRepositoryPlan(
            dto.RepositoryId,
            dto.RepositoryName,
            dto.BranchName,
            dto.DefaultBranchName,
            IsAlreadyOnDefault: false,
            IsOnTag: false,
            CommitsAheadOfDefault: ahead,
            HasUpstream: hasUpstream,
            PullRequestState: prState,
            PullRequestNumber: dto.PullRequestNumber,
            CanDiscardLocalBranchSafely: canDiscardSafely,
            RemoteBranchCanBeDeleted: hasUpstream,
            RequiresExplicitDiscardConfirmation: requiresExplicitDiscard,
            BlockingReason: requiresExplicitDiscard
                ? "Return to default is not safe. Return to default was aborted."
                : null);
    }

    private static ReturnToDefaultPlan BuildPlan(
        int workspaceId,
        IReadOnlyList<ReturnToDefaultRepositoryPlan> repoPlans,
        bool prRefreshFailed)
    {
        var blockingReasons = new List<string>();
        var hasBlocking = false;
        var requiresConfirmation = false;
        var canProceedAutomatically = !prRefreshFailed;

        foreach (var repo in repoPlans)
        {
            if (repo.IsAlreadyOnDefault || repo.IsOnTag)
                continue;

            if (repo.RequiresExplicitDiscardConfirmation)
            {
                hasBlocking = true;
                canProceedAutomatically = false;
                requiresConfirmation = true;
                if (repo.BlockingReason != null)
                    blockingReasons.Add(repo.BlockingReason);
                continue;
            }

            if (repo.RemoteBranchCanBeDeleted || repo.CommitsAheadOfDefault > 0)
                requiresConfirmation = true;
        }

        if (prRefreshFailed)
        {
            hasBlocking = true;
            blockingReasons.Insert(0, "Could not refresh pull request state. Return to default was aborted.");
        }

        return new ReturnToDefaultPlan(
            workspaceId,
            repoPlans,
            CanProceedAutomatically: canProceedAutomatically,
            RequiresConfirmation: requiresConfirmation,
            HasBlockingRepositories: hasBlocking,
            BlockingReasons: blockingReasons,
            PullRequestRefreshFailed: prRefreshFailed,
            AnalysisFailed: false,
            AnalysisError: null);
    }

    private static string? NormalizePullRequestState(WorkspaceRepositoryLinkListItemDto dto)
    {
        if (dto.PullRequestMergedAt.HasValue)
            return "merged";
        if (string.Equals(dto.PullRequestState, "closed", StringComparison.OrdinalIgnoreCase))
            return "closed";
        if (string.Equals(dto.PullRequestState, "merged", StringComparison.OrdinalIgnoreCase))
            return "merged";
        if (string.Equals(dto.PullRequestState, "open", StringComparison.OrdinalIgnoreCase)
            || dto.PullRequestNumber is > 0)
            return "open";
        return string.IsNullOrWhiteSpace(dto.PullRequestState) ? null : dto.PullRequestState;
    }

    private static bool IsOpenPullRequest(WorkspaceRepositoryLinkListItemDto dto)
        => string.Equals(NormalizePullRequestState(dto), "open", StringComparison.OrdinalIgnoreCase);
}
