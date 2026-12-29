using System.Collections.Concurrent;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitProviders;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.Workspaces;

/// <summary>What happened when a repository's pull request state was refreshed.</summary>
public enum PullRequestRefreshOutcome
{
    /// <summary>GitHub answered and the row was rewritten.</summary>
    Refreshed,

    /// <summary>A recent lookup for the same branch was reused; the row is unchanged and still current.</summary>
    CacheHit,

    /// <summary>The repository cannot have a pull request (no branch checked out) and the row was cleared.</summary>
    Cleared,

    /// <summary>
    /// GitHub did not answer (an error status, a timeout, an unreadable body, a rate-limit pause) or could not be asked (no
    /// connector or token, a clone URL that is not GitHub's). The persisted row is kept
    /// as it was, so it may be out of date: the caller must treat the pull request state as unknown.
    /// </summary>
    Failed,
}

/// <summary>Review-details phase result (<see cref="GitHubPullRequestMergeService.GetMergeReviewDetailsAsync"/>) plus the workspace's own persisted Git Changes projection (uncommitted changes / unpushed / incoming commits) - a GrayMoon-local, informational-only signal that never blocks the merge itself.</summary>
/// <summary>
/// Local-only git state for one repository in one context - see <see cref="WorkspacePullRequestService.GetLocalGitStateAsync"/>.
/// The default says that nothing is known, which is not the same as nothing to warn about.
/// </summary>
public readonly record struct LocalGitState(bool IsKnown, int UncommittedChangesCount, int UnpushedCommitsCount, int IncomingCommitsCount)
{
    public bool HasLocalWarning => UncommittedChangesCount > 0 || UnpushedCommitsCount > 0 || IncomingCommitsCount > 0;
}

public sealed record PullRequestMergeReviewDetails(
    int ApprovedCount,
    int ChangesRequestedCount,
    IReadOnlyList<string> OutstandingReviewers,
    IReadOnlyList<string> ApprovedByUsers,
    bool HasReviewerComments,
    ChecksSummary Checks,
    IReadOnlyList<MergeMethod> AllowedMergeMethods,
    MergeMethod? DefaultMergeMethod,
    LocalGitState Local);

/// <summary>Single service for PR persistence and refresh. Fetches via GitHub API and persists via WorkspacePullRequestRepository.</summary>
public sealed class WorkspacePullRequestService(
    WorkspacePullRequestRepository pullRequestRepository,
    IGitProviderResolver gitProviderResolver,
    GitHubPullRequestMergeService gitHubPullRequestMergeService,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceFeatureContextResolver featureContextResolver,
    IOptions<WorkspaceOptions> workspaceOptions,
    IGitHubRateLimitTracker rateLimitTracker,
    IHubContext<WorkspaceSyncHub> hubContext,
    ILogger<WorkspacePullRequestService> logger)
{
    /// <summary>
    /// Sent to the browsers with (workspaceId, contextId) after a write changed what a pull request badge of that context
    /// shows (a pull request opened, merged, closed or cleared, a new mergeable state), whoever wrote it: a dialog, a
    /// merge run, an MCP tool, a sync or the page poll. The Repositories page reloads its rows at once instead of at its
    /// next poll. A write that stored the same answer again sends nothing.
    /// </summary>
    public const string PullRequestsChangedEvent = "ContextPullRequestsChanged";

    // Absorbs near-simultaneous duplicate calls (a sync racing a forced action) within a short window. The
    // background poll of the Repositories page does not use this window: it asks GitHub again only when the
    // row's PullRequestPollSchedule interval has passed (IsFresh).
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(3);
    // The last answer per branch, with the context whose row it was stored in (null for the Workspace's own rows). A reused
    // answer is never written: this service lives as long as a browser tab, so another scope (an MCP tool, a merge run, a
    // sync) can have stored something newer since.
    private readonly ConcurrentDictionary<(int RepoId, string Branch), (BranchPullRequests? Result, int? ContextId, DateTime FetchedAt)> _cache = new();

    private int MaxConcurrency => Math.Max(1, workspaceOptions.Value.MaxParallelOperations);

    /// <summary>
    /// True when the last answer for a branch is still used instead of asking GitHub again. A failed lookup is remembered as
    /// a null result, so the poll does not ask a GitHub that is down again on every tick. That holds for every context; an
    /// answer holds only for the context it was stored in, because a reused one is not written to another context's row.
    /// </summary>
    private static bool IsFresh((BranchPullRequests? Result, int? ContextId, DateTime FetchedAt) cached, int? contextId, bool backgroundPoll)
    {
        if (cached.Result is not null && cached.ContextId != contextId)
            return false;
        var age = DateTime.UtcNow - cached.FetchedAt;
        return backgroundPoll ? !PullRequestPollSchedule.IsDue(cached.Result ?? BranchPullRequests.None, age) : age < CacheTtl;
    }

    /// <summary>Returns persisted PR state for the workspace keyed by RepositoryId. Used when building grid from cache.</summary>
    public async Task<IReadOnlyDictionary<int, PullRequestInfo?>> GetPersistedPullRequestsForWorkspaceAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        return await pullRequestRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken);
    }

    /// <summary>
    /// Context-aware counterpart of <see cref="GetPersistedPullRequestsForWorkspaceAsync"/> for a Feature context —
    /// reads <see cref="Models.WorkspaceRepositoryContextPullRequest"/> instead of the legacy workspace-link table.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, PullRequestInfo?>> GetPersistedPullRequestsForWorkspaceContextAsync(
        int workspaceId, int contextId, CancellationToken cancellationToken = default)
    {
        return await pullRequestRepository.GetByWorkspaceIdContextAsync(workspaceId, contextId, cancellationToken);
    }

    /// <summary>
    /// Fetches PR state from the API for the given repos and persists it. Call after sync, refresh, push, or hooks.
    /// Returns the outcome per repository so callers can tell "there is no PR" apart from "we could not find out".
    /// With <paramref name="backgroundPoll"/> (the Repositories page timer) a repository is asked only when its
    /// <see cref="PullRequestPollSchedule"/> interval has passed since the last answer.
    /// <paramref name="branchChanged"/> names the repositories that just moved to another branch: what is stored for them is
    /// the other branch's pull request, so a lookup that failed does not keep it.
    /// <paramref name="upstreamUnknown"/>, when supplied, receives the repositories (forks) whose outcome is not
    /// <see cref="PullRequestRefreshOutcome.Failed"/> although their upstream did not answer: the stored upstream pull request is not confirmed.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, PullRequestRefreshOutcome>> RefreshPullRequestsAsync(
        int workspaceId,
        IReadOnlyList<int> repositoryIds,
        bool force = false,
        CancellationToken cancellationToken = default,
        bool backgroundPoll = false,
        IDictionary<int, string?>? mergedHeadShaByRepositoryId = null,
        IReadOnlySet<int>? branchChanged = null,
        ISet<int>? upstreamUnknown = null)
    {
        var outcomes = new Dictionary<int, PullRequestRefreshOutcome>();
        if (repositoryIds.Count == 0) return outcomes;

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var links = await dbContext.WorkspaceRepositories
            .AsNoTracking()
            .Include(wr => wr.Repository)
            .ThenInclude(r => r!.Connector)
            .Include(wr => wr.PullRequest)
            .Where(wr => wr.WorkspaceId == workspaceId && repositoryIds.Contains(wr.RepositoryId))
            .ToListAsync(cancellationToken);

        // A repository with no branch checked out (or pinned to a tag) cannot have a pull request, so
        // clear the row rather than skipping it and leaving the previous branch's badge on screen.
        var toClear = links.Where(wr => wr.Repository == null || string.IsNullOrWhiteSpace(wr.BranchName)).ToList();
        foreach (var wr in toClear)
            outcomes[wr.RepositoryId] = PullRequestRefreshOutcome.Cleared;

        var toRefresh = links.Where(wr => wr.Repository != null && !string.IsNullOrWhiteSpace(wr.BranchName)).ToList();
        var mutations = toClear.Select(wr => (wr.WorkspaceRepositoryId, BranchPullRequests.None)).ToList();
        if (toRefresh.Count == 0)
        {
            if (await pullRequestRepository.UpsertBranchPullRequestsManyAsync(mutations, cancellationToken))
                await NotifyWorkspaceContextAsync(workspaceId, cancellationToken);
            return outcomes;
        }

        using var semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var fetchTasks = toRefresh.Select(async wr =>
        {
            await semaphore.WaitAsync(cancellationToken);
            var branch = wr.BranchName!;
            var cacheKey = (wr.RepositoryId, branch);
            try
            {
                if (!force && _cache.TryGetValue(cacheKey, out var cached) && IsFresh(cached, contextId: null, backgroundPoll))
                {
                    logger.LogTrace("PR cache hit for repo {RepositoryId}, branch {Branch}", wr.RepositoryId, branch);
                    return (Wr: wr, Prs: BranchPullRequests.None, Outcome: cached.Result is null ? PullRequestRefreshOutcome.Failed : PullRequestRefreshOutcome.CacheHit);
                }

                // Skip the call entirely while the connector is paused for rate-limit backoff (shared across
                // every poller for that connector via IGitHubRateLimitTracker), so background polling and
                // bursts of forced refreshes cannot pile on top of an already-exhausted connector.
                var connectorName = wr.Repository!.Connector?.ConnectorName;
                if (!string.IsNullOrWhiteSpace(connectorName) && rateLimitTracker.GetPausedUntil(connectorName) is { } pausedUntil)
                {
                    logger.LogTrace("PR refresh skipped (rate-limited until {PausedUntil}) for repo {RepositoryId}", pausedUntil, wr.RepositoryId);
                    return (Wr: wr, Prs: BranchPullRequests.None, Outcome: PullRequestRefreshOutcome.Failed);
                }

                // After GitHub auto-deletes the head branch on merge, the list-by-head lookup is empty even
                // though GET /pulls/{number} still returns the merged PR. The persisted numbers let the lookup
                // fall back so post-merge return-to-default still sees MergedAt and does not abort as "not safe".
                var prs = await FindBranchPullRequestsAsync(
                    wr.Repository!, branch, wr.PullRequest?.PullRequestNumber, wr.PullRequest?.ParentPullRequestNumber, cancellationToken);
                _cache[cacheKey] = (prs, null, DateTime.UtcNow);
                return (Wr: wr, Prs: prs, Outcome: PullRequestRefreshOutcome.Refreshed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _cache[cacheKey] = (null, null, DateTime.UtcNow);
                logger.LogWarning(ex, "RefreshPullRequest failed. WorkspaceId={WorkspaceId}, RepositoryId={RepositoryId}", workspaceId, wr.RepositoryId);
                return (Wr: wr, Prs: BranchPullRequests.None, Outcome: PullRequestRefreshOutcome.Failed);
            }
            finally
            {
                semaphore.Release();
            }
        });
        var fetched = await Task.WhenAll(fetchTasks);

        foreach (var result in fetched)
        {
            outcomes[result.Wr.RepositoryId] = result.Outcome;
            var moved = branchChanged?.Contains(result.Wr.RepositoryId) == true;
            if (result.Outcome == PullRequestRefreshOutcome.Failed && moved)
                mutations.Add((result.Wr.WorkspaceRepositoryId, BranchPullRequests.None));
            if (result.Outcome == PullRequestRefreshOutcome.Refreshed)
            {
                mutations.Add((result.Wr.WorkspaceRepositoryId, moved ? result.Prs with { ParentUnknown = false } : result.Prs));
                if (result.Prs.ParentUnknown)
                    upstreamUnknown?.Add(result.Wr.RepositoryId);
                // As for a Feature context: the commit the cloned repository's own merged pull request merged.
                if (mergedHeadShaByRepositoryId != null
                    && result.Prs.Own?.IsMerged == true
                    && !string.IsNullOrWhiteSpace(result.Prs.Own.HeadSha))
                    mergedHeadShaByRepositoryId[result.Wr.RepositoryId] = result.Prs.Own.HeadSha;
            }
        }

        if (await pullRequestRepository.UpsertBranchPullRequestsManyAsync(mutations, cancellationToken))
            await NotifyWorkspaceContextAsync(workspaceId, cancellationToken);

        logger.LogTrace("Refreshed PR for {Count} repo(s) in workspace {WorkspaceId}", toRefresh.Count, workspaceId);
        return outcomes;
    }

    /// <summary>Clears the persisted pull request for a repository without contacting GitHub. Used when the checked-out branch cannot have one (default branch, tag, or no branch at all).</summary>
    public async Task ClearPullRequestAsync(int workspaceId, int repositoryId, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspaceRepositoryId = await dbContext.WorkspaceRepositories
            .AsNoTracking()
            .Where(wr => wr.WorkspaceId == workspaceId && wr.RepositoryId == repositoryId)
            .Select(wr => wr.WorkspaceRepositoryId)
            .FirstOrDefaultAsync(cancellationToken);
        if (workspaceRepositoryId == 0)
            return;

        if (await pullRequestRepository.UpsertBranchPullRequestsManyAsync([(workspaceRepositoryId, BranchPullRequests.None)], cancellationToken))
            await NotifyWorkspaceContextAsync(workspaceId, cancellationToken);
    }

    /// <summary>
    /// Clears a Feature context's own PR projection (<see cref="WorkspaceRepositoryContextPullRequest"/>) without
    /// contacting GitHub. Counterpart to <see cref="ClearPullRequestAsync"/> for non-special contexts - see §17.
    /// </summary>
    public async Task ClearContextPullRequestAsync(int workspaceId, int contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default)
    {
        if (await pullRequestRepository.UpsertContextAsync(contextId, workspaceRepositoryId, null, cancellationToken))
            await NotifyAsync(workspaceId, contextId);
    }

    /// <summary>
    /// Fetches PR state from the API for the given repos' checked-out branch <paramref name="branchByRepositoryId"/>
    /// under a Feature context, and persists it into that context's own <see cref="WorkspaceRepositoryContextPullRequest"/>
    /// projection (never mutating the shared link or legacy PR row - see §17 and the data-corruption note in
    /// <see cref="Workspaces.WorkspaceRepositoryStateWriter"/>). Repositories missing from
    /// <paramref name="branchByRepositoryId"/> or with a blank branch have their context PR row cleared.
    /// Returns the outcome per repository (keyed by RepositoryId) so callers can tell "there is no PR"
    /// apart from "we could not find out" (<see cref="PullRequestRefreshOutcome.Failed"/>).
    /// When <paramref name="mergedHeadShaByRepositoryId"/> is supplied, it receives the merged pull request's
    /// head commit for each repository whose refresh returned one (keyed by RepositoryId). That commit is the
    /// feature tip GitHub merged, including after a squash or rebase.
    /// <paramref name="branchChanged"/>: as for <see cref="RefreshPullRequestsAsync"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, PullRequestRefreshOutcome>> RefreshContextPullRequestsAsync(
        int workspaceId,
        int contextId,
        IReadOnlyDictionary<int, string?> branchByRepositoryId,
        bool force = false,
        CancellationToken cancellationToken = default,
        IDictionary<int, string?>? mergedHeadShaByRepositoryId = null,
        bool backgroundPoll = false,
        IReadOnlySet<int>? branchChanged = null)
    {
        var outcomes = new Dictionary<int, PullRequestRefreshOutcome>();
        if (branchByRepositoryId.Count == 0) return outcomes;

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var repositoryIds = branchByRepositoryId.Keys.ToList();
        // A repository a Feature does not have has no branch there, so it has no pull request to look for or to clear.
        var links = await FeatureMembership.WithBranch(dbContext, new WorkspaceFeatureContextId(contextId))
            .Include(wr => wr.Repository)
            .ThenInclude(r => r!.Connector)
            .Where(wr => wr.WorkspaceId == workspaceId && repositoryIds.Contains(wr.RepositoryId))
            .ToListAsync(cancellationToken);

        var toClear = links.Where(wr => wr.Repository == null || string.IsNullOrWhiteSpace(branchByRepositoryId.GetValueOrDefault(wr.RepositoryId))).ToList();
        foreach (var wr in toClear)
            outcomes[wr.RepositoryId] = PullRequestRefreshOutcome.Cleared;

        var toRefresh = links.Where(wr => wr.Repository != null && !string.IsNullOrWhiteSpace(branchByRepositoryId.GetValueOrDefault(wr.RepositoryId))).ToList();
        var mutations = toClear.Select(wr => (wr.WorkspaceRepositoryId, BranchPullRequests.None)).ToList();
        if (toRefresh.Count == 0)
        {
            if (await pullRequestRepository.UpsertContextBranchPullRequestsManyAsync(contextId, mutations, cancellationToken))
                await NotifyAsync(workspaceId, contextId);
            return outcomes;
        }

        using var semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var fetchTasks = toRefresh.Select(async wr =>
        {
            await semaphore.WaitAsync(cancellationToken);
            var branch = branchByRepositoryId[wr.RepositoryId]!;
            var cacheKey = (wr.RepositoryId, branch);
            try
            {
                if (!force && _cache.TryGetValue(cacheKey, out var cached) && IsFresh(cached, contextId, backgroundPoll))
                    return (Wr: wr, Prs: cached.Result ?? BranchPullRequests.None, Outcome: cached.Result is null ? PullRequestRefreshOutcome.Failed : PullRequestRefreshOutcome.CacheHit);

                var connectorName = wr.Repository!.Connector?.ConnectorName;
                if (!string.IsNullOrWhiteSpace(connectorName) && rateLimitTracker.GetPausedUntil(connectorName) is { } pausedUntil)
                {
                    logger.LogTrace("Context PR refresh skipped (rate-limited until {PausedUntil}) for repo {RepositoryId}", pausedUntil, wr.RepositoryId);
                    return (Wr: wr, Prs: BranchPullRequests.None, Outcome: PullRequestRefreshOutcome.Failed);
                }

                var prs = await FindBranchPullRequestsAsync(wr.Repository!, branch, null, null, cancellationToken);
                _cache[cacheKey] = (prs, contextId, DateTime.UtcNow);
                return (Wr: wr, Prs: prs, Outcome: PullRequestRefreshOutcome.Refreshed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _cache[cacheKey] = (null, contextId, DateTime.UtcNow);
                logger.LogWarning(ex, "RefreshContextPullRequest failed. WorkspaceId={WorkspaceId}, ContextId={ContextId}, RepositoryId={RepositoryId}", workspaceId, contextId, wr.RepositoryId);
                return (Wr: wr, Prs: BranchPullRequests.None, Outcome: PullRequestRefreshOutcome.Failed);
            }
            finally
            {
                semaphore.Release();
            }
        });
        var fetched = await Task.WhenAll(fetchTasks);

        foreach (var result in fetched)
        {
            outcomes[result.Wr.RepositoryId] = result.Outcome;
            var moved = branchChanged?.Contains(result.Wr.RepositoryId) == true;
            if (result.Outcome == PullRequestRefreshOutcome.Failed && moved)
                mutations.Add((result.Wr.WorkspaceRepositoryId, BranchPullRequests.None));
            // A reused answer is not written: the row was stored with it, or holds something newer (a pull request opened since).
            if (result.Outcome == PullRequestRefreshOutcome.Refreshed)
                mutations.Add((result.Wr.WorkspaceRepositoryId, moved ? result.Prs with { ParentUnknown = false } : result.Prs));
            if (result.Outcome is PullRequestRefreshOutcome.Refreshed or PullRequestRefreshOutcome.CacheHit)
            {
                // The merged head commit comes from the pull request GrayMoon can act on: the cloned repository's own one.
                if (mergedHeadShaByRepositoryId != null
                    && result.Prs.Own?.IsMerged == true
                    && !string.IsNullOrWhiteSpace(result.Prs.Own.HeadSha))
                    mergedHeadShaByRepositoryId[result.Wr.RepositoryId] = result.Prs.Own.HeadSha;
            }
        }

        if (await pullRequestRepository.UpsertContextBranchPullRequestsManyAsync(contextId, mutations, cancellationToken))
            await NotifyAsync(workspaceId, contextId);

        return outcomes;
    }

    /// <summary>
    /// Looks up the pull request for <paramref name="branch"/> in the cloned repository and, for a fork with a known parent, in the parent
    /// (upstream) repository, concurrently. Throws when the cloned repository's own lookup failed: every decision (merged, removable, needs a pull request)
    /// is made on that one. An upstream that did not answer (for example a private one) cannot hide the own pull request: it comes
    /// back as <see cref="BranchPullRequests.ParentUnknown"/>, which keeps the stored upstream pull request.
    /// <paramref name="persistedOwnNumber"/> / <paramref name="persistedParentNumber"/> enable the by-number fallback used after a merge
    /// deleted the head branch (the list-by-head lookup is then empty although GET by number still returns the merged pull request).
    /// </summary>
    private async Task<BranchPullRequests> FindBranchPullRequestsAsync(
        Repository repository,
        string branch,
        int? persistedOwnNumber,
        int? persistedParentNumber,
        CancellationToken cancellationToken)
    {
        if (repository.Connector is not { } connector)
            throw new InvalidOperationException("The repository has no connector, so its pull requests cannot be looked up.");

        var provider = gitProviderResolver.Get(connector.ConnectorType);
        var ownTask = FindOneAsync(repository.CloneUrl, persistedOwnNumber);
        var parentTask = repository.IsFork && !string.IsNullOrWhiteSpace(repository.ParentCloneUrl)
            ? FindParentAsync(repository.ParentCloneUrl)
            : Task.FromResult<(PullRequestInfo?, bool)>((null, false));

        await Task.WhenAll(ownTask, parentTask);
        var (parent, parentUnknown) = await parentTask;
        return new BranchPullRequests(await ownTask, parent) { ParentUnknown = parentUnknown };

        async Task<(PullRequestInfo? Pr, bool Unknown)> FindParentAsync(string parentCloneUrl)
        {
            try
            {
                return (await FindOneAsync(parentCloneUrl, persistedParentNumber), false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The upstream pull request lookup failed; the stored one is kept. RepositoryId={RepositoryId}", repository.RepositoryId);
                return (null, true);
            }
        }

        async Task<PullRequestInfo?> FindOneAsync(string targetCloneUrl, int? persistedNumber)
        {
            var pr = await provider.FindPullRequestForBranchAsync(connector, targetCloneUrl, repository.CloneUrl, branch, cancellationToken);
            if (pr == null && persistedNumber is > 0)
                pr = await provider.GetPullRequestByNumberAsync(connector, targetCloneUrl, persistedNumber.Value, branch, cancellationToken);
            return pr;
        }
    }

    /// <summary>Drops every cached PR lookup for a repository. Call on branch change so the old branch's entry cannot be served after a later checkout back onto it.</summary>
    public void EvictCacheForRepository(int repositoryId)
    {
        foreach (var key in _cache.Keys.Where(k => k.RepoId == repositoryId).ToList())
            _cache.TryRemove(key, out _);
    }

    /// <summary>Closes an open pull request via GitHub without merging and, on success, forces an immediate PR refresh so the grid badge drops the open-PR chip without waiting for the next poll.</summary>
    public async Task<MergeResult> ClosePullRequestAsync(int workspaceId, int repositoryId, int prNumber, CancellationToken cancellationToken = default)
    {
        if (prNumber <= 0)
            return new MergeResult(false, "Invalid pull request.");

        var link = await GetLinkWithConnectorAsync(workspaceId, repositoryId, cancellationToken);
        if (link?.Repository == null)
            return new MergeResult(false, "Repository not found in this workspace.");

        var result = await gitHubPullRequestMergeService.ClosePullRequestAsync(
            link.Repository,
            link.Repository.Connector,
            prNumber,
            cancellationToken);
        if (result.Success)
        {
            _cache.TryRemove((repositoryId, link.BranchName ?? string.Empty), out _);
            await RefreshPullRequestsAsync(workspaceId, [repositoryId], force: true, cancellationToken: cancellationToken);
        }
        return result;
    }

    /// <summary>Refreshes PR for all repositories in the workspace.</summary>
    public async Task RefreshPullRequestsForWorkspaceAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        List<int> repoIds;
        await using (var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            repoIds = await dbContext.WorkspaceRepositories
                .Where(wr => wr.WorkspaceId == workspaceId)
                .Select(wr => wr.RepositoryId)
                .ToListAsync(cancellationToken);
        }
        await RefreshPullRequestsAsync(workspaceId, repoIds, cancellationToken: cancellationToken);
    }

    /// <summary>Fetches a fresh, on-demand mergeability snapshot (PR, reviews, checks, repo merge settings) for the merge confirmation dialog's periodic silent refresh (no spinner to split around, so one combined call is simplest). Always hits GitHub live (ETag-conditional) - never served from the polled PR cache. Also folds in the workspace's own persisted Git Changes projection (uncommitted changes / unpushed commits), a GrayMoon-local, informational-only signal that never blocks the merge itself.</summary>
    public async Task<PullRequestMergeDetails?> GetMergeDetailsAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int prNumber, CancellationToken cancellationToken = default)
    {
        var link = await GetLinkWithConnectorAsync(workspaceId, repositoryId, cancellationToken);
        if (link?.Repository == null)
            return null;

        var local = await ReadLocalGitStateAsync(workspaceId, contextId, link, cancellationToken);
        var details = await gitHubPullRequestMergeService.GetMergeDetailsAsync(
            link.Repository,
            link.Repository.Connector,
            prNumber,
            hasUncommittedChanges: local.UncommittedChangesCount > 0,
            uncommittedChangesCount: local.UncommittedChangesCount,
            unpushedCommitsCount: local.UnpushedCommitsCount,
            incomingCommitsCount: local.IncomingCommitsCount,
            cancellationToken: cancellationToken);
        return details is null ? null : details with { IsLocalStateKnown = local.IsKnown };
    }

    /// <summary>
    /// Local-only git state (uncommitted changes / unpushed / incoming commits) of one repository in the checkout of
    /// <paramref name="contextId"/> - reads the already-persisted Git Changes projection, no GitHub call. Used by the bulk-merge row list alongside
    /// <see cref="GetMergeSnapshotAsync"/> so a row never shows "ready to merge" green while the local clone still
    /// has uncommitted work, without paying for the heavier per-PR review-details GitHub round trip.
    /// </summary>
    public async Task<LocalGitState> GetLocalGitStateAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default)
    {
        var link = await GetLinkWithConnectorAsync(workspaceId, repositoryId, cancellationToken);
        return link is null ? default : await ReadLocalGitStateAsync(workspaceId, contextId, link, cancellationToken);
    }

    /// <summary>
    /// Fast phase for opening the merge dialog: just the (ETag-conditional) PR-by-number call, returning title/
    /// branches/conflicts so the dialog can render its header and Conflicts row before the heavier review-details
    /// phase below even starts.
    /// </summary>
    public async Task<PullRequestMergeSnapshot?> GetMergeSnapshotAsync(int workspaceId, int repositoryId, int prNumber, CancellationToken cancellationToken = default)
    {
        var link = await GetLinkWithConnectorAsync(workspaceId, repositoryId, cancellationToken);
        if (link?.Repository == null)
            return null;

        return await gitHubPullRequestMergeService.GetPullRequestSnapshotAsync(link.Repository, link.Repository.Connector, prNumber, cancellationToken);
    }

    /// <summary>
    /// Background phase for opening the merge dialog: reviews/checks/allowed-methods (all now ETag-conditional),
    /// plus the persisted local git state of <paramref name="contextId"/> for the local-state row. Runs after
    /// <see cref="GetMergeSnapshotAsync"/> has already let the dialog render its title/branches/conflicts.
    /// </summary>
    public async Task<PullRequestMergeReviewDetails?> GetMergeReviewDetailsAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int prNumber, string? headSha, CancellationToken cancellationToken = default)
    {
        var link = await GetLinkWithConnectorAsync(workspaceId, repositoryId, cancellationToken);
        if (link?.Repository == null)
            return null;

        var review = await gitHubPullRequestMergeService.GetMergeReviewDetailsAsync(link.Repository, link.Repository.Connector, prNumber, headSha, cancellationToken);
        if (review == null)
            return null;

        return new PullRequestMergeReviewDetails(
            review.ApprovedCount,
            review.ChangesRequestedCount,
            review.OutstandingReviewers,
            review.ApprovedByUsers,
            review.HasReviewerComments,
            review.Checks,
            review.AllowedMergeMethods,
            review.DefaultMergeMethod,
            await ReadLocalGitStateAsync(workspaceId, contextId, link, cancellationToken));
    }

    /// <summary>What GitHub says of a pull request's reviews and checks, for a caller that no checkout concerns.</summary>
    public async Task<PullRequestMergeReviewData?> GetMergeReviewAsync(int workspaceId, int repositoryId, int prNumber, string? headSha, CancellationToken cancellationToken = default)
    {
        var link = await GetLinkWithConnectorAsync(workspaceId, repositoryId, cancellationToken);
        return link?.Repository == null
            ? null
            : await gitHubPullRequestMergeService.GetMergeReviewDetailsAsync(link.Repository, link.Repository.Connector, prNumber, headSha, cancellationToken);
    }

    /// <summary>
    /// The state of the checkout of one context. The link describes the main checkout only; a Feature has its commits in
    /// its own row, and without that row nothing is known. The uncommitted count is the Git Changes status of the context
    /// (staged + changed), the same projection the Changes page reads. No status row means nothing was scanned: 0.
    /// </summary>
    private async Task<LocalGitState> ReadLocalGitStateAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, WorkspaceRepositoryLink link, CancellationToken cancellationToken)
    {
        var specialContextId = await featureContextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var (outgoing, incoming, hasUpstream) = (link.OutgoingCommits, link.IncomingCommits, link.BranchHasUpstream);
        if (contextId != specialContextId)
        {
            var state = await dbContext.WorkspaceRepositoryContextStates
                .AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == contextId.Value && s.WorkspaceRepositoryId == link.WorkspaceRepositoryId)
                .Select(s => new { s.OutgoingCommits, s.IncomingCommits, s.BranchHasUpstream })
                .FirstOrDefaultAsync(cancellationToken);
            if (state is null)
                return default;
            (outgoing, incoming, hasUpstream) = (state.OutgoingCommits, state.IncomingCommits, state.BranchHasUpstream);
        }

        var uncommitted = await dbContext.WorkspaceGitContextRepositoryStatuses
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value && s.WorkspaceRepositoryId == link.WorkspaceRepositoryId)
            .Select(s => s.StagedCount + s.ChangedCount)
            .FirstOrDefaultAsync(cancellationToken);
        return new LocalGitState(IsKnown: true, uncommitted, outgoing ?? 0, hasUpstream == false ? 0 : incoming ?? 0);
    }

    /// <summary>Updates only the pull request title on GitHub. Leaves body, state, and base branch unchanged.</summary>
    public async Task<MergeResult> UpdatePullRequestTitleAsync(int workspaceId, int repositoryId, int prNumber, string title, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
            return new MergeResult(false, "Title is required.");

        var link = await GetLinkWithConnectorAsync(workspaceId, repositoryId, cancellationToken);
        if (link?.Repository == null)
            return new MergeResult(false, "Repository not found in this workspace.");

        return await gitHubPullRequestMergeService.UpdatePullRequestTitleAsync(
            link.Repository,
            link.Repository.Connector,
            prNumber,
            title.Trim(),
            cancellationToken);
    }

    /// <summary>
    /// Merges the pull request via GitHub and, on success, forces an immediate PR refresh so the grid badge flips to
    /// "merged" without waiting for the next poll. The merge is stored in the pull request rows of
    /// <paramref name="contextId"/>: a Feature's own projection for a Feature, never the Workspace's row of the main
    /// checkouts (which shows the main checkout's branch). Null or the special Workspace context: the Workspace's row.
    /// </summary>
    public async Task<MergeResult> MergePullRequestAsync(
        int workspaceId, int repositoryId, int prNumber, MergeMethod method, string? expectedHeadSha, CancellationToken cancellationToken = default,
        WorkspaceFeatureContextId? contextId = null)
    {
        var link = await GetLinkWithConnectorAsync(workspaceId, repositoryId, cancellationToken);
        if (link?.Repository == null)
            return new MergeResult(false, "Repository not found in this workspace.");
        var feature = await FeatureContextOrNullAsync(workspaceId, contextId, cancellationToken);

        var result = await gitHubPullRequestMergeService.MergePullRequestAsync(link.Repository, link.Repository.Connector, prNumber, method, expectedHeadSha, cancellationToken);
        if (!result.Success)
            return result;

        if (feature is { } featureId)
        {
            if (await pullRequestRepository.UpsertContextAsync(featureId.Value, link.WorkspaceRepositoryId, MergedNow(prNumber), cancellationToken))
                await NotifyAsync(workspaceId, featureId.Value);
            await RefreshForContextAsync(workspaceId, featureId, [repositoryId], force: true, cancellationToken);
            return result;
        }

        await PersistMergedAsync(workspaceId, link.WorkspaceRepositoryId, prNumber, cancellationToken);
        _cache.TryRemove((repositoryId, link.BranchName ?? string.Empty), out _);
        await RefreshPullRequestsAsync(workspaceId, [repositoryId], force: true, cancellationToken: cancellationToken);
        return result;
    }

    /// <summary>
    /// Asks GitHub again (with <paramref name="force"/>, past the short cache) for the pull requests of
    /// <paramref name="repositoryIds"/> in <paramref name="contextId"/> and stores them in that context's rows: the
    /// Workspace's rows for null or the special Workspace context, else the Feature's own, for the branch the Feature has
    /// checked out. Used after a pull request was opened or merged, so its badge changes at once (dialog and MCP alike).
    /// </summary>
    public async Task<IReadOnlyDictionary<int, PullRequestRefreshOutcome>> RefreshForContextAsync(
        int workspaceId, WorkspaceFeatureContextId? contextId, IReadOnlyList<int> repositoryIds, bool force, CancellationToken cancellationToken = default)
    {
        if (repositoryIds.Count == 0)
            return new Dictionary<int, PullRequestRefreshOutcome>();
        if (await FeatureContextOrNullAsync(workspaceId, contextId, cancellationToken) is not { } feature)
            return await RefreshPullRequestsAsync(workspaceId, repositoryIds, force, cancellationToken);

        Dictionary<int, string?> branches;
        await using (var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            branches = await dbContext.WorkspaceRepositoryContextStates.AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == feature.Value && repositoryIds.Contains(s.WorkspaceRepository!.RepositoryId))
                .Select(s => new { s.WorkspaceRepository!.RepositoryId, s.BranchName })
                .ToDictionaryAsync(s => s.RepositoryId, s => s.BranchName, cancellationToken);
        }

        return await RefreshContextPullRequestsAsync(workspaceId, feature.Value, branches, force, cancellationToken);
    }

    /// <summary><paramref name="contextId"/> when it is a Feature of the Workspace; null for none or the special Workspace context.</summary>
    private async Task<WorkspaceFeatureContextId?> FeatureContextOrNullAsync(int workspaceId, WorkspaceFeatureContextId? contextId, CancellationToken cancellationToken) =>
        contextId is { } id && !(await featureContextResolver.GetRequiredAsync(id, workspaceId, cancellationToken)).IsSpecialWorkspace ? id : null;

    private async Task NotifyWorkspaceContextAsync(int workspaceId, CancellationToken cancellationToken) =>
        await NotifyAsync(workspaceId, (await featureContextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken)).Value);

    /// <summary>
    /// Tells the browsers that the badges of a context changed (<see cref="PullRequestsChangedEvent"/>). The rows are
    /// stored before; a send that fails is logged, and the page then shows the change at its next poll.
    /// </summary>
    private async Task NotifyAsync(int workspaceId, int contextId)
    {
        try
        {
            await hubContext.Clients.All.SendAsync(PullRequestsChangedEvent, workspaceId, contextId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The pull request change could not be sent to the browsers; the Repositories page shows it at its next poll. WorkspaceId={WorkspaceId} ContextId={ContextId}", workspaceId, contextId);
        }
    }

    /// <summary>
    /// The merge methods GitHub permits for each pull request (open, or not opened yet with its base branch). A repository
    /// GitHub did not answer for is left out of the result; it is never read as "everything is allowed".
    /// </summary>
    public async Task<IReadOnlyDictionary<int, MergeMethodOptions>> GetMergeMethodsAsync(
        int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken = default)
    {
        if (requests.Count == 0)
            return new Dictionary<int, MergeMethodOptions>();

        var repositoryIds = requests.Select(r => r.RepositoryId).Distinct().ToList();
        Dictionary<int, WorkspaceRepositoryLink> links;
        await using (var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            links = await dbContext.WorkspaceRepositories
                .AsNoTracking()
                .Include(wr => wr.Repository)
                .ThenInclude(r => r!.Connector)
                .Where(wr => wr.WorkspaceId == workspaceId && repositoryIds.Contains(wr.RepositoryId))
                .ToDictionaryAsync(wr => wr.RepositoryId, cancellationToken);
        }

        using var semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var answers = await Task.WhenAll(requests.DistinctBy(r => r.RepositoryId).Select(async request =>
        {
            if (!links.TryGetValue(request.RepositoryId, out var link) || link.Repository is null)
                return (request.RepositoryId, Options: (MergeMethodOptions?)null);
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                return (request.RepositoryId, Options: await gitHubPullRequestMergeService.GetMergeMethodsAsync(
                    link.Repository, link.Repository.Connector, request.PullRequestNumber, request.BaseBranch, cancellationToken));
            }
            finally
            {
                semaphore.Release();
            }
        }));
        return answers.Where(a => a.Options is not null).ToDictionary(a => a.RepositoryId, a => a.Options!);
    }

    private async Task<WorkspaceRepositoryLink?> GetLinkWithConnectorAsync(int workspaceId, int repositoryId, CancellationToken cancellationToken)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await dbContext.WorkspaceRepositories
            .AsNoTracking()
            .Include(wr => wr.Repository)
            .ThenInclude(r => r!.Connector)
            .FirstOrDefaultAsync(wr => wr.WorkspaceId == workspaceId && wr.RepositoryId == repositoryId, cancellationToken);
    }

    /// <summary>
    /// Merges many pull requests across a workspace in one bounded-concurrency batch (the plural counterpart to
    /// <see cref="MergePullRequestAsync"/>). A null <see cref="MergePullRequestRequest.Method"/> resolves the
    /// repository's own GitHub-reported default merge method lazily, per request, rather than up front for every
    /// candidate. On success, refreshes PR state once for the whole successfully-merged set.
    /// </summary>
    public async Task<IReadOnlyList<MergePullRequestResult>> MergePullRequestsAsync(
        int workspaceId,
        IReadOnlyList<MergePullRequestRequest> requests,
        IProgress<MergePullRequestProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        if (requests.Count == 0) return Array.Empty<MergePullRequestResult>();

        var repositoryIds = requests.Select(r => r.RepositoryId).Distinct().ToList();
        List<WorkspaceRepositoryLink> links;
        await using (var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            links = await dbContext.WorkspaceRepositories
                .AsNoTracking()
                .Include(wr => wr.Repository)
                .ThenInclude(r => r!.Connector)
                .Where(wr => wr.WorkspaceId == workspaceId && repositoryIds.Contains(wr.RepositoryId))
                .ToListAsync(cancellationToken);
        }
        var linkByRepoId = links.ToDictionary(wr => wr.RepositoryId);

        var total = requests.Count;
        var completed = 0;
        var failed = 0;

        using var semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var tasks = requests.Select(async request =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var result = await MergeOneAsync(request, linkByRepoId, cancellationToken);

                var completedCount = Interlocked.Increment(ref completed);
                var failedCount = result.Success ? Volatile.Read(ref failed) : Interlocked.Increment(ref failed);
                progress?.Report(new MergePullRequestProgress
                {
                    Completed = completedCount,
                    Failed = failedCount,
                    Total = total,
                    CurrentRepositoryId = result.RepositoryId,
                    CurrentSuccess = result.Success,
                    CurrentErrorMessage = result.ErrorMessage
                });

                return result;
            }
            finally
            {
                semaphore.Release();
            }
        });

        var results = await Task.WhenAll(tasks);

        var successfulRepoIds = results.Where(r => r.Success).Select(r => r.RepositoryId).Distinct().ToList();
        foreach (var repoId in successfulRepoIds)
        {
            if (linkByRepoId.TryGetValue(repoId, out var link))
                _cache.TryRemove((repoId, link.BranchName ?? string.Empty), out _);
        }

        if (successfulRepoIds.Count > 0)
            await RefreshPullRequestsAsync(workspaceId, successfulRepoIds, force: true, cancellationToken: cancellationToken);

        return results;
    }

    private async Task<MergePullRequestResult> MergeOneAsync(
        MergePullRequestRequest request,
        IReadOnlyDictionary<int, WorkspaceRepositoryLink> linkByRepoId,
        CancellationToken cancellationToken)
    {
        if (!linkByRepoId.TryGetValue(request.RepositoryId, out var link) || link.Repository == null)
            return FailedMerge(request, "Repository not found in this workspace.");

        var connectorName = link.Repository.Connector?.ConnectorName;
        if (!string.IsNullOrWhiteSpace(connectorName) && rateLimitTracker.GetPausedUntil(connectorName) is { } pausedUntil)
            return FailedMerge(request, $"GitHub rate limit - paused until {pausedUntil.UtcDateTime:HH:mm} UTC.");

        var method = request.Method
            ?? await ResolveDefaultMergeMethodAsync(link.Repository, link.Repository.Connector, request, cancellationToken);

        var result = await gitHubPullRequestMergeService.MergePullRequestAsync(
            link.Repository, link.Repository.Connector, request.PrNumber, method, request.ExpectedHeadSha, cancellationToken);

        if (result.Success)
            await PersistMergedAsync(link.WorkspaceId, link.WorkspaceRepositoryId, request.PrNumber, cancellationToken);

        return new MergePullRequestResult
        {
            RepositoryId = request.RepositoryId,
            PrNumber = request.PrNumber,
            Success = result.Success,
            ErrorMessage = result.Success ? null : result.Message
        };
    }

    private async Task<MergeMethod> ResolveDefaultMergeMethodAsync(
        Repository repository,
        Connector? connector,
        MergePullRequestRequest request,
        CancellationToken cancellationToken)
    {
        var review = await gitHubPullRequestMergeService.GetMergeReviewDetailsAsync(
            repository, connector, request.PrNumber, request.ExpectedHeadSha, cancellationToken);
        return review?.DefaultMergeMethod ?? review?.AllowedMergeMethods.FirstOrDefault() ?? MergeMethod.Merge;
    }

    private static MergePullRequestResult FailedMerge(MergePullRequestRequest request, string message) => new()
    {
        RepositoryId = request.RepositoryId,
        PrNumber = request.PrNumber,
        Success = false,
        ErrorMessage = message
    };

    /// <summary>
    /// Writes merged/closed locally before the post-merge GitHub refresh so a list-by-head miss (GitHub already
    /// deleted the branch) still has a PR number to fall back on.
    /// </summary>
    private async Task PersistMergedAsync(int workspaceId, int workspaceRepositoryId, int prNumber, CancellationToken cancellationToken)
    {
        if (await pullRequestRepository.UpsertAsync(workspaceRepositoryId, MergedNow(prNumber), cancellationToken))
            await NotifyWorkspaceContextAsync(workspaceId, cancellationToken);
    }

    private static PullRequestInfo MergedNow(int prNumber) => new()
    {
        Number = prNumber,
        State = "closed",
        MergedAt = DateTimeOffset.UtcNow
    };
}
