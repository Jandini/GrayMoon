using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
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
    bool PullRequestMerged);

public sealed record IntegrationContextFacts(bool IsFeature, IReadOnlyList<IntegrationRepositoryFacts> Repositories);

/// <summary>The provider's current view of one pull request, read just before its merge.</summary>
public sealed record IntegrationPullRequestLive(string? HeadSha, bool? Mergeable, string? MergeableState);

/// <summary>The existing services the integration composes; a seam so the engine is tested without GitHub or a Worker.</summary>
public interface IIntegrationSteps
{
    Task<IntegrationContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    Task<IntegrationPullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken);

    Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken);

    /// <summary>After a wave: the context's pull requests and a Sync, so merged producers use the default tip version. Null or an error.</summary>
    Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken);

    Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
}

/// <summary>The real steps over the existing facades and the pull request service.</summary>
public sealed class IntegrationSteps(
    IDbContextFactory<AppDbContext> dbContextFactory,
    WorkspacePullRequestService pullRequests,
    IWorkspacePullRequestOperations pullRequestOperations,
    IWorkspaceSyncOperations sync,
    IWorkspaceUpdateAndPushOperations updateAndPush) : IIntegrationSteps
{
    public async Task<IntegrationContextFacts?> LoadAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var context = await db.WorkspaceFeatureContexts.AsNoTracking()
            .SingleOrDefaultAsync(c => c.WorkspaceFeatureContextId == contextId.Value && c.WorkspaceId == workspaceId, cancellationToken);
        if (context is null)
            return null;
        if (context.Kind != WorkspaceFeatureContextKind.Feature)
            return new IntegrationContextFacts(false, []);

        var members = await db.WorkspaceFeatureRepositories.AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.State != WorkspaceFeatureRepositoryState.Removed)
            .ToDictionaryAsync(r => r.WorkspaceRepositoryId, r => r.IsReferenceSnapshot, cancellationToken);
        var memberIds = members.Keys.ToList();
        var links = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && memberIds.Contains(l.WorkspaceRepositoryId))
            .Select(l => new { l.WorkspaceRepositoryId, l.RepositoryId, l.Repository!.RepositoryName })
            .ToListAsync(cancellationToken);
        var states = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value && memberIds.Contains(s.WorkspaceRepositoryId))
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId, cancellationToken);
        var prs = await db.WorkspaceRepositoryContextPullRequests.AsNoTracking()
            .Where(p => p.WorkspaceFeatureContextId == contextId.Value && memberIds.Contains(p.WorkspaceRepositoryId))
            .ToDictionaryAsync(p => p.WorkspaceRepositoryId, cancellationToken);

        return new IntegrationContextFacts(true, links.Select(l =>
        {
            var state = states.GetValueOrDefault(l.WorkspaceRepositoryId);
            var pr = prs.GetValueOrDefault(l.WorkspaceRepositoryId);
            return new IntegrationRepositoryFacts(
                l.RepositoryId, l.RepositoryName, state?.DependencyLevel, members[l.WorkspaceRepositoryId],
                state?.HeadCommit, state?.BranchHasUpstream, state?.OutgoingCommits,
                pr?.PullRequestNumber, pr?.State, pr?.MergedAt is not null);
        }).ToList());
    }

    public async Task<IntegrationPullRequestLive?> ReadPullRequestAsync(int workspaceId, int repositoryId, int number, CancellationToken cancellationToken)
    {
        var snapshot = await pullRequests.GetMergeSnapshotAsync(workspaceId, repositoryId, number, cancellationToken);
        return snapshot is null ? null : new IntegrationPullRequestLive(snapshot.HeadSha, snapshot.Mergeable, snapshot.MergeableState);
    }

    public Task<MergeResult> MergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, int number, MergeMethod method, string expectedHead, CancellationToken cancellationToken) =>
        pullRequestOperations.MergeAsync(workspaceId, repositoryId, number, method, expectedHead, cancellationToken, contextId);

    public async Task<string?> RefreshAfterMergeAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> mergedRepositoryIds, CancellationToken cancellationToken)
    {
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var branches = await db.WorkspaceRepositoryContextStates.AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == contextId.Value && mergedRepositoryIds.Contains(s.WorkspaceRepository!.RepositoryId))
                .Select(s => new { s.WorkspaceRepository!.RepositoryId, s.BranchName })
                .ToDictionaryAsync(s => s.RepositoryId, s => s.BranchName, cancellationToken);
            await pullRequests.RefreshContextPullRequestsAsync(workspaceId, contextId.Value, branches, force: true, cancellationToken);
        }

        var errors = new Dictionary<int, string>();
        await sync.SyncAsync(workspaceId, contextId, repositoryIds: null, skipDependencyLevelPersistence: false, cancellationToken,
            progress: null, updateRepoGitInfo: (id, info) => { if (info.FatalSyncFailure) errors[id] = info.ErrorMessage ?? "Sync failed."; },
            setRepoSyncStatus: (_, _) => { });
        return errors.Count == 0 ? null : $"The refresh after the merge failed for {errors.Count} repositories: {errors.First().Value}";
    }

    public Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(int workspaceId, WorkspaceFeatureContextId contextId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken) =>
        updateAndPush.ExecuteAsync(
            new StartUpdateAndPush(workspaceId, contextId, MaxLevel: null, CommitMessage: null, IncludeDepsInCommitMessage: true, RestorePackages: false, Origin: "integration"),
            new UpdateAndPushObserver(ReportProgress: m => progress?.Report(new OperationProgress(m))),
            cancellationToken);
}
