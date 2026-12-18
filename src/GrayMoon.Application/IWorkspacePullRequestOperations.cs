using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;

namespace GrayMoon.Application;

public interface IWorkspacePullRequestOperations
{
    /// <summary>
    /// Creates the pull requests. A request for a read-only repository of the Workspace is not sent; it comes back
    /// as a failed result with the reason.
    /// </summary>
    /// <param name="contextId">
    /// The context whose checkouts the requests come from; its read-only state decides. Null means the special
    /// Workspace context (the page's pull requests).
    /// </param>
    Task<IReadOnlyList<CreatePullRequestResult>> CreateAsync(
        int workspaceId,
        IReadOnlyList<CreatePullRequestRequest> requests,
        IProgress<CreatePullRequestProgress>? progress,
        CancellationToken cancellationToken,
        GrayMoon.Application.Features.WorkspaceFeatureContextId? contextId = null);

    /// <summary>
    /// Merges one pull request. <paramref name="contextId"/> is the context the request came from (a Feature's
    /// read only snapshot refuses it there); null means the special Workspace.
    /// </summary>
    Task<MergeResult> MergeAsync(
        int workspaceId,
        int repositoryId,
        int prNumber,
        MergeMethod method,
        string? expectedHeadSha,
        CancellationToken cancellationToken,
        GrayMoon.Application.Features.WorkspaceFeatureContextId? contextId = null);

    /// <summary>
    /// The merge methods GitHub permits for each pull request, rulesets of its base branch included. A repository GitHub
    /// did not answer for is missing from the result.
    /// </summary>
    Task<IReadOnlyDictionary<int, MergeMethodOptions>> GetMergeMethodsAsync(
        int workspaceId,
        IReadOnlyList<MergeMethodRequest> requests,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MergePullRequestResult>> MergeManyAsync(
        int workspaceId,
        IReadOnlyList<MergePullRequestRequest> requests,
        IProgress<MergePullRequestProgress>? progress,
        CancellationToken cancellationToken);

    Task<MergeResult> UpdateTitleAsync(
        int workspaceId,
        int repositoryId,
        int prNumber,
        string title,
        CancellationToken cancellationToken);

    Task<MergeResult> CloseAsync(
        int workspaceId,
        int repositoryId,
        int prNumber,
        CancellationToken cancellationToken);
}
