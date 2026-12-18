using GrayMoon.App.Services.GitHub;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>The outcome of opening a batch of pull requests: one result per repository and the batch's status.</summary>
/// <param name="Single">One pull request was asked for and opened: <paramref name="Summary"/> is the whole sentence.</param>
public sealed record McpPullRequestOpening(OperationOutcomeStatus Status, string Summary, IReadOnlyList<OperationTargetResult> Targets, bool Single);

/// <summary>
/// Push &amp; Create for planned pull requests, shared by <c>gm_pull_request_create</c> and the wrap of a merge run.
/// Inside the caller's admitted operation the stored state is read again: a repository that already has an open pull
/// request is skipped, one whose branch moved is not sent, branches that are not pushed (or have commits to push) are
/// pushed first, then every pull request is created in one batch. A retry after a partial success never opens a second one.
/// </summary>
public sealed class McpPullRequestOpener(McpContextReads reads, IServiceScopeFactory scopeFactory)
{
    public async Task<McpPullRequestOpening> OpenAsync(
        McpContextRef context,
        IReadOnlyList<McpPlannedPullRequest> planned,
        string title,
        string? body,
        bool draft,
        Action<string> reportProgress,
        CancellationToken cancellationToken)
    {
        var requests = planned.Select(p => (p.Repository, Request: new CreatePullRequestRequest
        {
            RepositoryId = p.Repository.RepositoryId,
            Owner = p.Owner,
            RepositoryName = p.Name,
            HeadBranch = p.HeadBranch,
            BaseBranch = p.BaseBranch,
            Title = title,
            Body = body,
            IsDraft = draft,
        })).ToList();

        // Read again under the lock: what was checked may have moved, and a pull request may exist by now.
        var current = (await reads.LoadAsync(context, requests.Select(p => p.Repository.RepositoryId).ToList(), cancellationToken)).ToDictionary(r => r.RepositoryId);
        var targets = new List<OperationTargetResult>();
        var send = new List<(McpRepositoryRow Repository, CreatePullRequestRequest Request)>();
        foreach (var plan in requests)
        {
            current.TryGetValue(plan.Repository.RepositoryId, out var now);
            if (now?.PullRequest is { Number: { } number } existing && string.Equals(existing.State, "open", StringComparison.OrdinalIgnoreCase))
                targets.Add(new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Skipped, $"Pull request #{number} is already open: {existing.Url}"));
            else if (now?.State?.BranchName != plan.Request.HeadBranch)
                targets.Add(new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Failed, "The branch changed since the request was checked. Nothing was sent for this repository."));
            else
                send.Add(plan);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        var pushed = new HashSet<int>();
        if (send.Any(p => NeedsPush(current[p.Repository.RepositoryId])))
        {
            // Push & Create: the branches that are not pushed, or have commits to push, go first, as the dialog does.
            var push = scope.ServiceProvider.GetRequiredService<IWorkspacePushOperations>();
            var toPush = await push.GetRepositoryIdsNeedingPushAsync(
                context.Workspace.WorkspaceId, contextId, send.Select(p => p.Repository.RepositoryId).ToHashSet(), cancellationToken);
            if (toPush.Count > 0)
            {
                reportProgress(toPush.Count == 1 ? "Pushing 1 repository..." : $"Pushing {toPush.Count} repositories...");
                var progress = new SynchronousOperationProgress(p => reportProgress(p.Message));
                var result = await push.PushAsync(context.Workspace.WorkspaceId, contextId, toPush, synchronizedPush: false,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase), progress, cancellationToken: cancellationToken);
                var errors = result.RepoErrors ?? new Dictionary<int, string>();
                foreach (var plan in send.Where(p => toPush.Contains(p.Repository.RepositoryId)).ToList())
                {
                    var id = plan.Repository.RepositoryId;
                    // A push-wide failure that names no repository cannot tell which branches reached the remote.
                    var error = errors.GetValueOrDefault(id) ?? (!result.Success && errors.Count == 0 ? result.Error ?? "The push failed." : null);
                    if (error is null)
                    {
                        pushed.Add(id);
                        continue;
                    }

                    targets.Add(new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Failed, $"The push failed, so no pull request was opened: {error}"));
                    send.Remove(plan);
                }
            }
        }

        if (send.Count > 0)
        {
            reportProgress(send.Count == 1 ? "Creating 1 pull request..." : $"Creating {send.Count} pull requests...");
            var pullRequests = scope.ServiceProvider.GetRequiredService<IWorkspacePullRequestOperations>();
            var results = await pullRequests.CreateAsync(context.Workspace.WorkspaceId, send.Select(p => p.Request).ToList(), null, cancellationToken, contextId);
            foreach (var plan in send)
            {
                var result = results.FirstOrDefault(r => r.RepositoryId == plan.Repository.RepositoryId);
                var into = $"into {plan.Request.BaseBranch}" + (pushed.Contains(plan.Repository.RepositoryId) ? ", branch pushed first" : string.Empty);
                targets.Add(result is null
                    ? new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Unknown, $"No result came back for this repository ({into}); check the provider before trying again.")
                    : result.Success
                        ? new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Succeeded, $"#{result.PullRequestNumber} {result.PullRequestUrl} ({into})")
                        : new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Failed, $"{result.ErrorMessage ?? "The pull request was not created."} ({into})"));
            }
        }

        var attempted = targets.Count;
        var opened = targets.Count(t => t.Status == OperationOutcomeStatus.Succeeded);
        var alreadyOpen = targets.Count(t => t.Status == OperationOutcomeStatus.Skipped);
        var status = opened + alreadyOpen == attempted ? OperationOutcomeStatus.Succeeded
            : targets.Any(t => t.Status == OperationOutcomeStatus.Unknown) ? OperationOutcomeStatus.Unknown
            : opened + alreadyOpen == 0 ? OperationOutcomeStatus.Failed
            : OperationOutcomeStatus.Partial;
        var summary = attempted == 1 && opened == 1
            ? $"Pull request opened: {targets[0].Message}"
            : $"Opened {opened} of {attempted} pull requests" + (alreadyOpen > 0 ? $"; {alreadyOpen} already open" : string.Empty);
        return new McpPullRequestOpening(status, summary, targets, attempted == 1 && opened == 1);
    }

    internal static bool NeedsPush(McpRepositoryRow row) =>
        row.State is { } state && (state.BranchHasUpstream != true || state.OutgoingCommits > 0);
}
