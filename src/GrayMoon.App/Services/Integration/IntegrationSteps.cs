using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Integration;

/// <summary>One repository of the context as the integration reads it from stored state.</summary>
public sealed record IntegrationRepositoryFacts(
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
    int? AheadOfDefault = null);

public sealed record IntegrationContextFacts(bool IsFeature, IReadOnlyList<IntegrationRepositoryFacts> Repositories);

/// <summary>The provider's current view of one pull request, read just before its merge.</summary>
public sealed record IntegrationPullRequestLive(string? HeadSha, bool? Mergeable, string? MergeableState);

/// <summary>What the CI of a pull request's head commit says before its merge.</summary>
public enum IntegrationChecksState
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

public sealed record IntegrationChecks(IntegrationChecksState State, string Detail);

/// <summary>
/// One repository the integration asked to return to the default branch. <paramref name="Settled"/> is true when it is
/// on the default branch now (or was), or the policy leaves it out (read only, on a tag); false when it was not safe to
/// return without a person or the return failed, and <paramref name="Message"/> says why.
/// </summary>
public sealed record IntegrationReturnOutcome(int RepositoryId, string Name, bool Settled, string Message);

/// <param name="Error">Set when the repositories could not be read at all; then nothing was returned.</param>
public sealed record IntegrationReturnResult(string? Error, IReadOnlyList<IntegrationReturnOutcome> Repositories);

/// <summary>The existing services the integration composes; a seam so the engine is tested without GitHub or a Worker.</summary>
public interface IIntegrationSteps
{
    Task<IntegrationContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    Task<IntegrationPullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken);

    /// <summary>
    /// The CI of <paramref name="headSha"/> (check runs of the commit) in a Workspace that uses GitHub Actions. A commit
    /// without check runs is <see cref="IntegrationChecksState.NotStarted"/> while any workflow has run on
    /// <paramref name="branch"/>, else <see cref="IntegrationChecksState.NoChecks"/>. Null when GitHub did not answer.
    /// </summary>
    Task<IntegrationChecks?> ReadChecksAsync(int workspaceId, int repositoryId, int number, string headSha, string? branch, CancellationToken cancellationToken);

    Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken);

    /// <summary>After a wave: the context's pull requests and a Sync, so merged producers use the default tip version. Null or an error.</summary>
    Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken);

    /// <summary>
    /// Before a wave: Update and Push of the levels up to <paramref name="maxLevel"/> (the wave's level), which waits for
    /// the producers' packages before it pushes. Refused (<see cref="UpdateAndPushStatus.Rejected"/>, nothing changed)
    /// when it would commit on a repository's default branch: the integration's authorization does not cover that.
    /// </summary>
    Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, int maxLevel, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Workspace context only: reads the repositories again (fetch and pull request refresh) and returns to the default
    /// branch those that Return to Default for AI agents rates safe (no commit can be lost). A risky one is never forced
    /// and no remote branch is deleted; the outcome names each repository.
    /// </summary>
    Task<IntegrationReturnResult> ReturnToDefaultAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
}

/// <summary>The real steps over the existing facades and the pull request service.</summary>
public sealed class IntegrationSteps(
    IDbContextFactory<AppDbContext> dbContextFactory,
    WorkspacePullRequestService pullRequests,
    IWorkspacePullRequestOperations pullRequestOperations,
    IWorkspaceSyncOperations sync,
    IWorkspaceUpdateAndPushOperations updateAndPush,
    IWorkspaceCapabilitiesResolver capabilities,
    GitHubActionsService actions) : IIntegrationSteps
{
    public async Task<IntegrationContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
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
            members = await db.WorkspaceFeatureRepositories.AsNoTracking()
                .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.State != WorkspaceFeatureRepositoryState.Removed)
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

        return new IntegrationContextFacts(isFeature, links.Select(l =>
        {
            var state = states.GetValueOrDefault(l.WorkspaceRepositoryId);
            var pr = prs.TryGetValue(l.WorkspaceRepositoryId, out var row) ? row : default;
            return new IntegrationRepositoryFacts(
                l.RepositoryId, l.RepositoryName, state?.DependencyLevel, members[l.WorkspaceRepositoryId],
                state?.HeadCommit, state?.BranchHasUpstream, state?.OutgoingCommits,
                pr.Number, pr.State, pr.Merged,
                state?.BranchName, l.DefaultBranchName, state?.DefaultBranchAheadCommits);
        }).ToList());
    }

    public async Task<IntegrationPullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken)
    {
        var snapshot = await pullRequests.GetMergeSnapshotAsync(workspaceId, repositoryId, number, cancellationToken);
        return snapshot is null ? null : new IntegrationPullRequestLive(snapshot.HeadSha, snapshot.Mergeable, snapshot.MergeableState);
    }

    public async Task<IntegrationChecks?> ReadChecksAsync(int workspaceId, int repositoryId, int number, string headSha, string? branch, CancellationToken cancellationToken)
    {
        if (!(await capabilities.GetAsync(workspaceId, cancellationToken)).UsesGitHubActions)
            return new IntegrationChecks(IntegrationChecksState.NotGated, "the Workspace does not use GitHub Actions");

        var review = await pullRequests.GetMergeReviewDetailsAsync(workspaceId, repositoryId, number, headSha, cancellationToken);
        if (review is null)
            return null;
        var c = review.Checks;
        var counts = $"{c.Passed} passed, {c.Failed} failed, {c.Pending} running";
        switch (c.State)
        {
            case ChecksState.Failed:
                return new IntegrationChecks(IntegrationChecksState.Failed, counts);
            case ChecksState.Pending:
                return new IntegrationChecks(IntegrationChecksState.Pending, counts);
            case ChecksState.Passed:
                return new IntegrationChecks(IntegrationChecksState.Passed, counts);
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
        if (statuses is null)
            return null;
        return statuses.Any(s => !string.Equals(s.Status, "none", StringComparison.OrdinalIgnoreCase))
            ? new IntegrationChecks(IntegrationChecksState.NotStarted, $"no check run on the commit yet; workflows run on {branch}")
            : new IntegrationChecks(IntegrationChecksState.NoChecks, $"no workflow runs on {branch}");
    }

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
        // The same rule as gm_workspace_update_push: dependency commits on a default branch are a person's decision.
        var review = await updateAndPush.GetDefaultBranchReviewAsync(workspaceId, contextId, maxLevel, cancellationToken);
        if (review.Targets.Count > 0)
        {
            return new UpdateAndPushExecutionResult("", workspaceId, contextId, UpdateAndPushStatus.Rejected,
                $"it would commit dependency updates on the default branch of {string.Join(", ", review.Targets.Select(t => $"{t.RepositoryName} ({t.DefaultBranchName})"))}. "
                + "Nothing was changed; a person decides (Update and Push in GrayMoon, or open a pull request for it) and plans again.");
        }

        return await updateAndPush.ExecuteAsync(
            new StartUpdateAndPush(workspaceId, contextId, maxLevel, CommitMessage: null, IncludeDepsInCommitMessage: true, RestorePackages: false,
                Origin: "integration", ReviewedDefaultBranchRepoIds: review.OnDefaultBranchRepoIds),
            new UpdateAndPushObserver(ReportProgress: m => progress?.Report(new OperationProgress(m))),
            cancellationToken);
    }

    public async Task<IntegrationReturnResult> ReturnToDefaultAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var plan = await sync.AnalyzeReturnToDefaultAsync(workspaceId, contextId, repositoryIds.ToList(), progress, cancellationToken);
        if (plan.AnalysisFailed)
            return new IntegrationReturnResult(plan.AnalysisError ?? "The repositories could not be read.", []);

        // The same safety rules as gm_return_to_default: the integration's authorization covers safe returns only.
        var entries = McpReturnToDefault.Classify(plan, deleteRemoteBranches: false);
        var outcomes = new List<IntegrationReturnOutcome>();
        foreach (var e in entries)
        {
            var name = e.Repository.RepositoryName;
            switch (e.Kind)
            {
                case McpReturnToDefault.Kind.AlreadyOnDefault:
                    outcomes.Add(new(e.Repository.RepositoryId, name, true, "Already on the default branch."));
                    break;
                case McpReturnToDefault.Kind.Skipped:
                    outcomes.Add(new(e.Repository.RepositoryId, name, true, e.Repository.IsReference ? "Read only; left untouched." : "On a tag; left untouched."));
                    break;
                case McpReturnToDefault.Kind.NeedsReview:
                    outcomes.Add(new(e.Repository.RepositoryId, name, false, "Not safe to return without a person: " + string.Join(", ", e.Risks) + "."));
                    break;
            }
        }

        var safe = entries.Where(e => e.Kind == McpReturnToDefault.Kind.Safe).ToList();
        if (safe.Count > 0)
        {
            foreach (var (repositoryId, result) in await McpReturnToDefault.ExecuteAsync(sync, workspaceId, contextId, safe, progress, cancellationToken))
                outcomes.Add(new(repositoryId, result.Target, result.Status is OperationOutcomeStatus.Succeeded or OperationOutcomeStatus.Skipped, result.Message ?? ""));
        }

        // A repository the analysis did not answer for was not returned; it is never read as settled.
        foreach (var id in repositoryIds.Where(id => outcomes.All(o => o.RepositoryId != id)))
            outcomes.Add(new(id, $"repository {id}", false, "Its state could not be read, so it was not returned."));
        return new IntegrationReturnResult(null, outcomes);
    }
}
