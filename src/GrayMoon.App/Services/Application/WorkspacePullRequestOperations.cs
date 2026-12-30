using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.App.Services.Application;

public sealed class WorkspacePullRequestOperations(
    IPullRequestService pullRequestService,
    WorkspacePullRequestService workspacePullRequestService,
    IWorkspaceRepositoryOperationPolicy operationPolicy,
    ILogger<WorkspacePullRequestOperations> logger) : IWorkspacePullRequestOperations
{
    public async Task<IReadOnlyList<CreatePullRequestResult>> CreateAsync(
        int workspaceId,
        IReadOnlyList<CreatePullRequestRequest> requests,
        IProgress<CreatePullRequestProgress>? progress,
        CancellationToken cancellationToken,
        WorkspaceFeatureContextId contextId)
    {
        var refusals = await GetRefusalsAsync(
            workspaceId, RepositoryOperation.CreatePullRequest, requests.Select(request => request.RepositoryId), cancellationToken, contextId);
        if (refusals.Count == 0)
            return await RefreshCreatedAsync(workspaceId, contextId, await pullRequestService.CreatePullRequestsAsync(requests, progress, cancellationToken), cancellationToken);

        var allowed = requests.Where(request => !refusals.ContainsKey(request.RepositoryId)).ToList();
        var created = allowed.Count == 0
            ? []
            : await RefreshCreatedAsync(workspaceId, contextId, await pullRequestService.CreatePullRequestsAsync(allowed, progress, cancellationToken), cancellationToken);

        var refused = requests
            .Where(request => refusals.ContainsKey(request.RepositoryId))
            .Select(request => new CreatePullRequestResult
            {
                RepositoryId = request.RepositoryId,
                RepositoryName = request.RepositoryName,
                Success = false,
                ErrorMessage = refusals[request.RepositoryId],
            });
        return [.. created, .. refused];
    }

    /// <summary>
    /// The pull requests just opened are read back from GitHub and stored in the context's rows, so their badges show at
    /// once for the dialog and for MCP alike (the store broadcasts the change). The pull requests exist either way: a
    /// refresh that fails is logged, the results stay as they are, and the page poll picks the rows up later.
    /// </summary>
    private async Task<IReadOnlyList<CreatePullRequestResult>> RefreshCreatedAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyList<CreatePullRequestResult> created, CancellationToken cancellationToken)
    {
        var opened = created.Where(r => r.Success).Select(r => r.RepositoryId).Distinct().ToList();
        if (opened.Count == 0)
            return created;
        try
        {
            await workspacePullRequestService.RefreshForContextAsync(workspaceId, contextId, opened, force: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The pull requests were opened, but their rows could not be refreshed; the Repositories page shows them at its next poll. WorkspaceId={WorkspaceId}", workspaceId);
        }

        return created;
    }

    public async Task<MergeResult> MergeAsync(
        int workspaceId,
        int repositoryId,
        int prNumber,
        MergeMethod method,
        string? expectedHeadSha,
        CancellationToken cancellationToken,
        WorkspaceFeatureContextId contextId)
    {
        var refusals = await GetRefusalsAsync(
            workspaceId, RepositoryOperation.MergePullRequest, [repositoryId], cancellationToken, contextId);
        if (refusals.TryGetValue(repositoryId, out var refusal))
            return new MergeResult(false, refusal);

        return await workspacePullRequestService.MergePullRequestAsync(
            workspaceId,
            repositoryId,
            prNumber,
            method,
            expectedHeadSha,
            cancellationToken,
            contextId);
    }

    public Task<IReadOnlyDictionary<int, MergeMethodOptions>> GetMergeMethodsAsync(
        int workspaceId,
        IReadOnlyList<MergeMethodRequest> requests,
        CancellationToken cancellationToken)
        => workspacePullRequestService.GetMergeMethodsAsync(workspaceId, requests, cancellationToken);

    public async Task<IReadOnlyList<MergePullRequestResult>> MergeManyAsync(
        int workspaceId,
        IReadOnlyList<MergePullRequestRequest> requests,
        IProgress<MergePullRequestProgress>? progress,
        CancellationToken cancellationToken,
        WorkspaceFeatureContextId contextId)
    {
        var refusals = await GetRefusalsAsync(
            workspaceId, RepositoryOperation.MergePullRequest, requests.Select(request => request.RepositoryId), cancellationToken, contextId);
        if (refusals.Count == 0)
            return await workspacePullRequestService.MergePullRequestsAsync(workspaceId, requests, progress, cancellationToken, contextId);

        var allowed = requests.Where(request => !refusals.ContainsKey(request.RepositoryId)).ToList();
        var merged = allowed.Count == 0
            ? []
            : await workspacePullRequestService.MergePullRequestsAsync(workspaceId, allowed, progress, cancellationToken, contextId);

        var refused = requests
            .Where(request => refusals.ContainsKey(request.RepositoryId))
            .Select(request => new MergePullRequestResult
            {
                RepositoryId = request.RepositoryId,
                PrNumber = request.PrNumber,
                Success = false,
                ErrorMessage = refusals[request.RepositoryId],
            });
        return [.. merged, .. refused];
    }

    public Task<MergeResult> UpdateTitleAsync(
        int workspaceId,
        int repositoryId,
        int prNumber,
        string title,
        CancellationToken cancellationToken)
        => workspacePullRequestService.UpdatePullRequestTitleAsync(
            workspaceId,
            repositoryId,
            prNumber,
            title,
            cancellationToken);

    public Task<MergeResult> CloseAsync(
        int workspaceId,
        int repositoryId,
        int prNumber,
        CancellationToken cancellationToken)
        => workspacePullRequestService.ClosePullRequestAsync(
            workspaceId,
            repositoryId,
            prNumber,
            cancellationToken);

    /// <summary>
    /// The repositories that take no part in <paramref name="operation"/>, with the message to report: those that are
    /// read-only, those the Feature does not have, and all of them while a member of the Feature has lost its worktree.
    /// Of the main checkouts only read-only is judged. What a context has checked out stays the caller's check.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, string>> GetRefusalsAsync(
        int workspaceId,
        RepositoryOperation operation,
        IEnumerable<int> repositoryIds,
        CancellationToken cancellationToken,
        WorkspaceFeatureContextId contextId)
    {
        var asked = repositoryIds.Distinct().ToList();
        if (await operationPolicy.GetPublishingRefusalAsync(contextId, cancellationToken) is { } needsRepair)
            return asked.ToDictionary(id => id, _ => needsRepair);

        var refusals = (await operationPolicy.PartitionAsync(workspaceId, contextId, operation, asked, cancellationToken: cancellationToken)).Skipped
            .Where(skip => skip.Reason == RepositoryOperationReason.NotInFeature)
            .ToDictionary(skip => skip.RepositoryId, skip => skip.Message);
        var subjects = await operationPolicy.GetSubjectsAsync(workspaceId, contextId, cancellationToken: cancellationToken);
        foreach (var repositoryId in asked)
        {
            if (!subjects.TryGetValue(repositoryId, out var subject))
                continue;

            var decision = RepositoryOperationPolicy.Evaluate(
                operation,
                RepositoryOperationScope.Individual,
                subject with { BranchName = null, CheckedOutTag = null });
            if (!decision.IsAllowed)
                refusals[repositoryId] = decision.Message ?? "The operation is not possible for this repository.";
        }

        return refusals;
    }
}
