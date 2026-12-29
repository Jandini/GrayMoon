using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Merging;

/// <summary>One repository of the context as the merge run reads it from stored state.</summary>
public sealed record MergeRepositoryFacts(
    int RepositoryId,
    string Name,
    int? Level,
    bool IsReadOnly,
    string? HeadCommit,
    bool? HasUpstream,
    int? OutgoingCommits,
    int? PullRequestNumber,
    string? PullRequestState,
    bool PullRequestMerged,
    string? BranchName = null,
    string? DefaultBranchName = null,
    int? AheadOfDefault = null,
    int UncommittedChanges = 0)
{
    /// <summary>The first of the uncommitted paths (at most <see cref="MergeSteps.PathsShown"/>), so a person can tell whose they are.</summary>
    public IReadOnlyList<string> UncommittedPaths { get; init; } = [];
}

/// <param name="UsesDependencyLevels">
/// The Workspace has a dependency graph (<see cref="WorkspaceCapabilities.UsesDependencyGraph"/>), so every repository
/// gets a level. False for the Basic profile: no level is ever stored, and the merge run merges in one wave.
/// </param>
public sealed record MergeContextFacts(bool IsFeature, IReadOnlyList<MergeRepositoryFacts> Repositories, bool UsesDependencyLevels = true)
{
    /// <summary>Why nothing of the Feature is merged now: a member lost its worktree and is not in <see cref="Repositories"/>. It names each one. Null when there is none.</summary>
    public string? NeedsRepair { get; init; }
}

/// <summary>The provider's current view of one pull request, read just before its merge.</summary>
public sealed record MergePullRequestLive(string? HeadSha, bool? Mergeable, string? MergeableState);

/// <summary>What the CI of a pull request's head commit says before its merge.</summary>
public enum MergeChecksState
{
    /// <summary>The Workspace has no GitHub Actions: CI does not gate the merge.</summary>
    NotGated,

    /// <summary>No check runs on the head, and no workflow has ever run on the branch: the branch has no CI.</summary>
    NoChecks,

    /// <summary>No check runs on the head yet, but workflows run on the branch: its CI has not started.</summary>
    NotStarted,

    Pending,
    Passed,
    Failed,
}

public sealed record MergeChecks(MergeChecksState State, string Detail, int Passed = 0, int Failed = 0, int Running = 0);

/// <summary>
/// One repository the merge run asked to return to the default branch. <paramref name="Settled"/> is true when it is
/// on the default branch now (or was), or the policy leaves it out (read only, on a tag); false when it was not safe to
/// return without a person or the return failed, and <paramref name="Message"/> says why.
/// </summary>
public sealed record MergeReturnOutcome(int RepositoryId, string Name, bool Settled, string Message);

/// <param name="Error">Set when the repositories could not be read at all; then nothing was returned.</param>
public sealed record MergeReturnResult(string? Error, IReadOnlyList<MergeReturnOutcome> Repositories);

/// <summary>The existing services the merge run composes; a seam so the engine is tested without GitHub or a Worker.</summary>
public interface IMergeSteps
{
    Task<MergeContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    Task<MergePullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken);

    /// <summary>
    /// The CI of <paramref name="headSha"/> (check runs of the commit) in a Workspace that uses GitHub Actions. A commit
    /// without check runs is <see cref="MergeChecksState.NotStarted"/> while a push or pull request has started a workflow on
    /// <paramref name="branch"/>, else <see cref="MergeChecksState.NoChecks"/>. Null when GitHub did not answer.
    /// </summary>
    Task<MergeChecks?> ReadChecksAsync(int workspaceId, int repositoryId, int number, string headSha, string? branch, CancellationToken cancellationToken);

    /// <summary>The merge methods GitHub permits now, rulesets of the base branch included. A repository it did not answer for is missing.</summary>
    Task<IReadOnlyDictionary<int, MergeMethodOptions>> ReadMergeMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken);

    Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken);

    /// <summary>After a wave: the context's pull requests and a Sync, so merged producers use the default tip version. Null or an error.</summary>
    Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken);

    /// <summary>
    /// Before a wave: Update and Push of the levels up to <paramref name="maxLevel"/> (the wave's level), which waits for
    /// the producers' packages before it pushes. Refused (<see cref="UpdateAndPushStatus.Rejected"/>, nothing changed)
    /// when it would commit on a repository's default branch: the merge run's authorization does not cover that.
    /// </summary>
    Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, int maxLevel, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Workspace context only: the merge dialog's Return To Default (<c>ReturnToDefaultBatchAsync</c>). It fetches and
    /// refreshes the pull requests, returns every repository whose return cannot lose commits, deletes its local branch
    /// and, after a merged pull request, its remote branch. A repository it refuses is named with the reason.
    /// </summary>
    Task<MergeReturnResult> ReturnToDefaultAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
}

/// <summary>The real steps over the existing facades and the pull request service.</summary>
public sealed class MergeSteps(
    IDbContextFactory<AppDbContext> dbContextFactory,
    WorkspacePullRequestService pullRequests,
    IWorkspacePullRequestOperations pullRequestOperations,
    IWorkspaceSyncOperations sync,
    IWorkspaceUpdateAndPushOperations updateAndPush,
    IWorkspaceCapabilitiesResolver capabilities,
    GitHubActionsService actions) : IMergeSteps
{
    /// <summary>Uncommitted paths named per repository in a refusal.</summary>
    public const int PathsShown = 5;

    public async Task<MergeContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var context = await db.WorkspaceFeatureContexts.AsNoTracking()
            .SingleOrDefaultAsync(c => c.WorkspaceFeatureContextId == contextId.Value && c.WorkspaceId == workspaceId, cancellationToken);
        if (context is null)
            return null;
        var isFeature = context.Kind == WorkspaceFeatureContextKind.Feature;

        // A Feature reads its members (read only = a detached snapshot) and its own pull request table; the Workspace
        // context reads every linked repository and the Workspace pull request rows, as the rest of the MCP reads do.
        Dictionary<int, bool> members;
        if (isFeature)
        {
            members = await FeatureMembership.MemberRows(db, contextId)
                .ToDictionaryAsync(r => r.WorkspaceRepositoryId, r => r.IsReferenceSnapshot, cancellationToken);
        }
        else
        {
            members = await db.WorkspaceRepositories.AsNoTracking()
                .Where(l => l.WorkspaceId == workspaceId)
                .ToDictionaryAsync(l => l.WorkspaceRepositoryId, l => l.IsReference, cancellationToken);
        }

        var memberIds = members.Keys.ToList();
        var links = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && memberIds.Contains(l.WorkspaceRepositoryId))
            .Select(l => new { l.WorkspaceRepositoryId, l.RepositoryId, l.Repository!.RepositoryName, l.DefaultBranchName })
            .ToListAsync(cancellationToken);
        var changes = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value && memberIds.Contains(s.WorkspaceRepositoryId))
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId, s => s.StagedCount + s.ChangedCount + s.ConflictCount, cancellationToken);
        var paths = new Dictionary<int, IReadOnlyList<string>>();
        foreach (var dirty in changes.Where(c => c.Value > 0).Select(c => c.Key))
        {
            paths[dirty] = await db.WorkspaceGitContextChangeEntries.AsNoTracking()
                .Where(e => e.WorkspaceFeatureContextId == contextId.Value && e.WorkspaceRepositoryId == dirty)
                .Select(e => e.Path).Distinct().OrderBy(p => p).Take(PathsShown)
                .ToListAsync(cancellationToken);
        }

        var states = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value && memberIds.Contains(s.WorkspaceRepositoryId))
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId, cancellationToken);
        Dictionary<int, (int? Number, string? State, bool Merged)> prs = isFeature
            ? await db.WorkspaceRepositoryContextPullRequests.AsNoTracking()
                .Where(p => p.WorkspaceFeatureContextId == contextId.Value && memberIds.Contains(p.WorkspaceRepositoryId))
                .ToDictionaryAsync(p => p.WorkspaceRepositoryId, p => (p.PullRequestNumber, p.State, p.MergedAt != null), cancellationToken)
            : await db.WorkspaceRepositoryPullRequests.AsNoTracking()
                .Where(p => memberIds.Contains(p.WorkspaceRepositoryId))
                .ToDictionaryAsync(p => p.WorkspaceRepositoryId, p => (p.PullRequestNumber, p.State, p.MergedAt != null), cancellationToken);

        var usesDependencyLevels = (await capabilities.GetAsync(workspaceId, cancellationToken)).UsesDependencyGraph;
        return new MergeContextFacts(isFeature, links.Select(l =>
        {
            var state = states.GetValueOrDefault(l.WorkspaceRepositoryId);
            var pr = prs.TryGetValue(l.WorkspaceRepositoryId, out var row) ? row : default;
            return new MergeRepositoryFacts(
                l.RepositoryId, l.RepositoryName, state?.DependencyLevel, members[l.WorkspaceRepositoryId],
                state?.HeadCommit, state?.BranchHasUpstream, state?.OutgoingCommits,
                pr.Number, pr.State, pr.Merged,
                state?.BranchName, l.DefaultBranchName, state?.DefaultBranchAheadCommits,
                changes.GetValueOrDefault(l.WorkspaceRepositoryId))
            {
                UncommittedPaths = paths.GetValueOrDefault(l.WorkspaceRepositoryId) ?? [],
            };
        }).ToList(), usesDependencyLevels)
        {
            NeedsRepair = await FeatureMembership.PublishingRefusalAsync(db, contextId, cancellationToken),
        };
    }

    public async Task<MergePullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken)
    {
        var snapshot = await pullRequests.GetMergeSnapshotAsync(workspaceId, repositoryId, number, cancellationToken);
        return snapshot is null ? null : new MergePullRequestLive(snapshot.HeadSha, snapshot.Mergeable, snapshot.MergeableState);
    }

    public async Task<MergeChecks?> ReadChecksAsync(int workspaceId, int repositoryId, int number, string headSha, string? branch, CancellationToken cancellationToken)
    {
        if (!(await capabilities.GetAsync(workspaceId, cancellationToken)).UsesGitHubActions)
            return new MergeChecks(MergeChecksState.NotGated, "the Workspace does not use GitHub Actions");

        var review = await pullRequests.GetMergeReviewAsync(workspaceId, repositoryId, number, headSha, cancellationToken);
        if (review is null)
            return null;
        var c = review.Checks;
        var counts = $"{c.Passed} passed, {c.Failed} failed, {c.Pending} running"
            + string.Concat(c.WaitingRuns.Select(r => $"; workflow run {r.Name} is not finished: {r.Url}"));
        switch (c.State)
        {
            case ChecksState.Failed:
                return new MergeChecks(MergeChecksState.Failed, counts, c.Passed, c.Failed, c.Pending);
            case ChecksState.Pending:
                return new MergeChecks(MergeChecksState.Pending, counts, c.Passed, c.Failed, c.Pending);
            case ChecksState.Passed:
                return new MergeChecks(MergeChecksState.Passed, counts, c.Passed, c.Failed, c.Pending);
            case ChecksState.Unknown:
                return null;
        }

        // No check run on the commit: either its CI has not started yet, or the branch has no CI at all.
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var repository = await db.Repositories.AsNoTracking().Include(r => r.Connector)
            .SingleOrDefaultAsync(r => r.RepositoryId == repositoryId, cancellationToken);
        if (repository?.Connector is null || string.IsNullOrWhiteSpace(branch))
            return null;
        var statuses = await actions.GetWorkflowStatusesForBranchAsync(new GitHubRepositoryEntry
        {
            RepositoryId = repository.RepositoryId,
            ConnectorName = repository.Connector.ConnectorName,
            OrgName = repository.OrgName,
            RepositoryName = repository.RepositoryName,
            CloneUrl = repository.CloneUrl,
            Visibility = repository.Visibility,
            Archived = repository.Archived,
        }, branch, cancellationToken);
        return statuses is null ? null : WithoutCheckRun(statuses, branch);
    }

    /// <summary>
    /// What a head commit without any check run waits for. Only a run a commit started (a push or a pull request) says
    /// that the new commit gets CI too; a branch whose runs were all started by hand or on a schedule (Edx1.Workspace,
    /// 2026-12-15: only workflow_dispatch runs on meta-text) gets none, and waiting for one only ran into the timeout.
    /// </summary>
    internal static MergeChecks WithoutCheckRun(IEnumerable<ActionStatusInfo> statuses, string branch) =>
        statuses.Any(s => !string.Equals(s.Status, "none", StringComparison.OrdinalIgnoreCase) && StartedByCommit(s.Event))
            ? new MergeChecks(MergeChecksState.NotStarted, $"no check run on the commit yet; pushes to {branch} start workflows")
            : new MergeChecks(MergeChecksState.NoChecks, $"no workflow starts on a push to {branch}");

    private static bool StartedByCommit(string? trigger) =>
        trigger is not null && (trigger.Equals("push", StringComparison.OrdinalIgnoreCase)
            || trigger.StartsWith("pull_request", StringComparison.OrdinalIgnoreCase));

    public Task<IReadOnlyDictionary<int, MergeMethodOptions>> ReadMergeMethodsAsync(int workspaceId, IReadOnlyList<MergeMethodRequest> requests, CancellationToken cancellationToken) =>
        pullRequestOperations.GetMergeMethodsAsync(workspaceId, requests, cancellationToken);

    public Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken) =>
        pullRequestOperations.MergeAsync(workspaceId, repositoryId, number, method, expectedHead, cancellationToken, contextId);

    public async Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken)
    {
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var isFeature = await db.WorkspaceFeatureContexts.AsNoTracking()
                .AnyAsync(c => c.WorkspaceFeatureContextId == contextId.Value && c.Kind == WorkspaceFeatureContextKind.Feature, cancellationToken);
            if (isFeature)
            {
                var branches = await db.WorkspaceRepositoryContextStates.AsNoTracking()
                    .Where(s => s.WorkspaceFeatureContextId == contextId.Value && mergedRepositoryIds.Contains(s.WorkspaceRepository!.RepositoryId))
                    .Select(s => new { s.WorkspaceRepository!.RepositoryId, s.BranchName })
                    .ToDictionaryAsync(s => s.RepositoryId, s => s.BranchName, cancellationToken);
                await pullRequests.RefreshContextPullRequestsAsync(workspaceId, contextId.Value, branches, force: true, cancellationToken);
            }
            else
            {
                // The Workspace context keeps its pull requests on the Workspace rows, read for the branch now checked out.
                await pullRequests.RefreshPullRequestsAsync(workspaceId, mergedRepositoryIds.ToList(), force: true, cancellationToken);
            }
        }

        var errors = new Dictionary<int, string>();
        await sync.SyncAsync(workspaceId, contextId, repositoryIds: null, skipDependencyLevelPersistence: false, cancellationToken,
            progress: null, updateRepoGitInfo: (id, info) => { if (info.FatalSyncFailure) errors[id] = info.ErrorMessage ?? "Sync failed."; },
            setRepoSyncStatus: (_, _) => { });
        return errors.Count == 0 ? null : $"The refresh after the merge failed for {errors.Count} repositories: {errors.First().Value}";
    }

    public async Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, int maxLevel, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        // The same rule as gm_publish: dependency commits on a default branch are a person's decision.
        var review = await updateAndPush.GetDefaultBranchReviewAsync(workspaceId, contextId, maxLevel, cancellationToken);
        if (review.Targets.Count > 0)
        {
            return new UpdateAndPushExecutionResult("", workspaceId, contextId, UpdateAndPushStatus.Rejected,
                $"it would commit dependency updates on the default branch of {string.Join(", ", review.Targets.Select(t => $"{t.RepositoryName} ({t.DefaultBranchName})"))}. "
                + "Nothing was changed; a person decides (Update and Push in GrayMoon, or open a pull request for it) and plans again.");
        }

        return await updateAndPush.ExecuteAsync(
            new StartUpdateAndPush(workspaceId, contextId, maxLevel, CommitMessage: null, IncludeDepsInCommitMessage: true, RestorePackages: false,
                Origin: "merge run", ReviewedDefaultBranchRepoIds: review.OnDefaultBranchRepoIds),
            new UpdateAndPushObserver(ReportProgress: m => progress?.Report(new OperationProgress(m)), Report: p => progress?.Report(p)),
            cancellationToken);
    }

    public async Task<MergeReturnResult> ReturnToDefaultAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        // The merge dialog's own Return To Default: fetch, refresh the pull requests, then return each eligible repository,
        // deleting its local branch and, after a merged pull request, its remote branch (where GitHub did not).
        var batch = await sync.ReturnToDefaultBatchAsync(workspaceId, contextId, [.. repositoryIds], progress, cancellationToken);
        var skipped = batch.Skipped.ToDictionary(s => s.RepositoryId);
        var outcomes = batch.Results.Select(r => r.Completed
            ? new MergeReturnOutcome(r.RepositoryId, $"repository {r.RepositoryId}", true,
                skipped.TryGetValue(r.RepositoryId, out var skip) ? $"Left untouched: {skip.Message}" : r.Warning ?? "")
            : new MergeReturnOutcome(r.RepositoryId, $"repository {r.RepositoryId}", false, r.AbortReason ?? "Return to default failed.")).ToList();

        // A repository the batch did not answer for was not returned; it is never read as settled.
        foreach (var id in repositoryIds.Where(id => outcomes.All(o => o.RepositoryId != id)))
            outcomes.Add(new(id, $"repository {id}", false, "Its state could not be read, so it was not returned."));
        if (!batch.ReconciliationSucceeded)
            return new MergeReturnResult($"the repositories were returned, but the Workspace state was not refreshed: {batch.ReconciliationError}", outcomes);
        return new MergeReturnResult(null, outcomes);
    }
}
