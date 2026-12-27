using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Models;
using GrayMoon.App.Services;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    /// <summary>Pull button click (when any repo has incoming commits): run commit sync (Pull) only for repos with incoming commits. Uses same overlay and merge/error handling as CommitSyncAsync/CommitSyncLevelAsync.</summary>
    private async Task OnPullClickAsync()
    {
        if (workspace == null || !HasRepositories || IsJobRunning)
            return;

        var clicked = ShownContext;
        var allLinks = await GetAllLinksForOperationAsync(clicked);
        if (!IsStillShown(clicked))
            return;
        var repoIdsWithIncoming = allLinks
            .Where(wr =>
                Allows(wr, RepositoryOperation.Pull)
                && (wr.IncomingCommits ?? 0) > 0)
            .Select(wr => wr.RepositoryId)
            .ToList();
        if (repoIdsWithIncoming.Count == 0)
        {
            ToastService.Show("No repositories with incoming commits to pull.");
            return;
        }
        if (repoIdsWithIncoming.Count == 1)
            _ = CommitSyncAsync(repoIdsWithIncoming[0]);
        else
            _ = CommitSyncLevelAsync(repoIdsWithIncoming);
    }

    /// <summary>When user clicks the Commits badge and there are incoming commits: run Pull (commit sync) only, with same merge/error handling as CommitSyncAsync.</summary>
    private void OnPullBadgeClickAsync(int repositoryId)
    {
        if (workspace == null || IsJobRunning)
            return;
        if (!IsRepoAllowed(repositoryId, RepositoryOperation.Pull))
        {
            ToastService.Show(TagBlockedActionMessage);
            return;
        }
        _ = CommitSyncAsync(repositoryId);
    }

    private void ShowConfirmSyncCommits(int repositoryId)
    {
        ShowConfirm("Do you want to sync commits for this repository?", () => CommitSyncAsync(repositoryId));
    }

    /// <summary>True when at least one repository in the group has incoming or outgoing commits - "Sync Commits" is highlighted. The no-upstream badge is excluded because commit sync does not set upstream.</summary>
    private bool GroupHasSyncCommits(IEnumerable<WorkspaceRepositoryLink> group)
    {
        foreach (var wr in group)
        {
            if (CommitsBadge.HasIncomingOrOutgoingCommits(wr.IsOnTag, wr.BranchHasUpstream, wr.OutgoingCommits, wr.IncomingCommits))
                return true;
        }
        return false;
    }

    private Task SyncCommitsForLevelAsync(int? levelKey) => ForLevelAsync(levelKey, ids =>
    {
        SyncCommitsForIds(ids);
        return Task.CompletedTask;
    });

    private Task ReturnToDefaultForLevelAsync(int? levelKey) => ForLevelAsync(levelKey, ReturnToDefaultForIdsAsync);

    private Task SyncLevelForLevelAsync(int? levelKey) => ForLevelAsync(levelKey, ids =>
    {
        SyncRepositoriesForIds(ids);
        return Task.CompletedTask;
    });

    /// <summary>Header-menu "Sync Commits" over an explicit repository id set (Workspace / Repositories headers of a flat grid).</summary>
    private void SyncCommitsForIds(IReadOnlyList<int> repositoryIds) => ShowConfirmSyncCommitsLevel(repositoryIds.ToList());

    /// <summary>Header-menu "Return to Default" over an explicit repository id set.</summary>
    private Task ReturnToDefaultForIdsAsync(IReadOnlyList<int> repositoryIds) => ShowConfirmReturnToDefaultLevel(repositoryIds.ToList());

    /// <summary>Header-menu "Sync Repositories" over an explicit repository id set.</summary>
    private void SyncRepositoriesForIds(IReadOnlyList<int> repositoryIds) => ShowConfirmSyncLevel(repositoryIds.ToList());

    private void ShowConfirmSyncCommitsLevel(List<int> repositoryIds)
    {
        var filtered = repositoryIds.Where(id => IsRepoAllowed(id, RepositoryOperation.Pull)).ToList();
        if (filtered.Count == 0)
        {
            ToastService.Show("All repositories in this level are on tags; checkout a branch first.");
            return;
        }
        if (filtered.Count <= 1)
            _ = CommitSyncLevelAsync(filtered);
        else
            ShowConfirm($"Do you want to sync commits for {filtered.Count} repositories?", () => CommitSyncLevelAsync(filtered));
    }

    private Task CommitSyncAsync(int repositoryId)
    {
        if (workspace == null || IsJobRunning)
            return Task.CompletedTask;
        if (!IsRepoAllowed(repositoryId, RepositoryOperation.Pull))
        {
            ToastService.Show(TagBlockedActionMessage);
            return Task.CompletedTask;
        }

        var jobContextId = RequireSelectedContextId();
        var confirmed = ConfirmedPull([repositoryId]);
        StartPageJob("Synchronizing commits...", jobContextId, async (job, ct) =>
        {
            var result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(svc =>
                svc.PullAsync(WorkspaceId, jobContextId, repositoryId, job.ToOperationProgress(), ct));
            ApplyPullResult(confirmed, result);
            if (result.Success)
                SafeInvoke(() => ClearRepositoryError(jobContextId, repositoryId));
        }, PullOptions(confirmed));

        return Task.CompletedTask;
    }

    private Task CommitSyncLevelAsync(List<int> repositoryIds)
    {
        if (workspace == null || IsJobRunning || repositoryIds == null || repositoryIds.Count == 0)
            return Task.CompletedTask;

        repositoryIds = repositoryIds.Where(id => IsRepoAllowed(id, RepositoryOperation.Pull)).ToList();
        if (repositoryIds.Count == 0)
        {
            ToastService.Show("All repositories are on tags; checkout a branch first.");
            return Task.CompletedTask;
        }

        var jobContextId = RequireSelectedContextId();
        var confirmed = ConfirmedPull(repositoryIds);
        StartPageJob("Synchronizing commits...", jobContextId, async (job, ct) =>
        {
            var result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(svc =>
                svc.PullLevelAsync(WorkspaceId, jobContextId, repositoryIds, job.ToOperationProgress(), ct));
            ApplyPullResult(confirmed, result);
            SafeInvoke(() =>
            {
                foreach (var id in repositoryIds)
                {
                    if (result.RepoErrors is null || !result.RepoErrors.ContainsKey(id))
                        ClearRepositoryError(jobContextId, id);
                }
            });
        }, PullOptions(confirmed));

        return Task.CompletedTask;
    }

    private ConfirmedWork ConfirmedPull(IReadOnlyCollection<int> repositoryIds)
    {
        var contextId = RequireSelectedContextId();
        return ConfirmedIn((contextId, ShownContextName), "pull", "Commits were not synchronized", branch: null,
            repositoryIds.Select(id => (id, TryGetLink(id)?.Repository?.RepositoryName)));
    }

    private PageJobOptions PullOptions(ConfirmedWork confirmed) => new()
    {
        RefreshOnCancel = true,
        OnError = ex =>
        {
            Logger.LogError(ex, "Synchronizing commits failed for workspace {WorkspaceId}", WorkspaceId);
            SayFailed(confirmed, "An error occurred while synchronizing commits.");
        }
    };

    private void ApplyPullResult(ConfirmedWork confirmed, OperationResult result)
    {
        // A pull of the Workspace repository may have added repositories from its definition, or left some out.
        SafeInvoke(InvalidateManifestDriftDetails);
        if (result.HasWarnings)
            SayWarnings(confirmed, "Commits were synchronized with warnings", result.Warnings!, result.WarningSummary);

        if (result.RepoErrors is { Count: > 0 })
        {
            SayFailed(confirmed, result.RepoErrors);
            return;
        }

        if (!result.Success && !string.IsNullOrWhiteSpace(result.Error))
            SayFailed(confirmed, result.Error);
    }
}
