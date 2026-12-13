using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_pull_request_create</c>: opens the pull requests of one or many repositories of a context in one operation,
/// through the batch <see cref="IWorkspacePullRequestOperations.CreateAsync"/> New Pull Request uses. Each head is the
/// context's stored branch, never a name the caller picks, and must already be pushed. The whole batch is checked
/// before anything is sent. Inside the admitted operation the stored state is read again: a repository that already
/// has an open pull request is skipped, so a retry after a partial success never opens a second one.
/// </summary>
public sealed class PullRequestCreateTool(
    McpWorkspaceAccess access,
    McpContextReads reads,
    McpOperations operations,
    IServiceScopeFactory scopeFactory) : IMcpTool
{
    public const int MaxPullRequests = 50;

    public static OperationDescriptor Intent { get; } = new("pull-request.create", OperationRisk.Remote, Structural: true, "Creating pull requests...");

    private static readonly McpProperty Title = McpProperty.String("title", "Pull request title.", maxLength: 256);
    private static readonly McpProperty Body = McpProperty.String("body", "Pull request description (Markdown).", maxLength: 20000);
    private static readonly McpProperty BaseBranch = McpProperty.String("baseBranch", "Target branch; default: the default branch.", maxLength: 250);
    private static readonly McpProperty Draft = McpProperty.Boolean("draft", "Open as a draft.");

    public McpToolDefinition Definition { get; } = new(
        "gm_pull_request_create",
        "Create pull requests",
        "Open pull requests for one or many repositories of a context in one operation, instead of gh pr create each, each with its own title, body and base, from the pushed branch the context has checked out. A repository with an open pull request is skipped, so a retry is safe. Merges nothing.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.ObjectArray("pullRequests", "One per repository.", MaxPullRequests, McpSchema.Object(
                McpProperty.Integer("repositoryId", "Repository id.", required: true),
                McpProperty.String("title", "Pull request title.", required: true, maxLength: 256),
                Body, BaseBranch, Draft)),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs)
            .AcceptingLegacy(McpChangesMutation.LegacyRepositoryId, Title, Body, BaseBranch, Draft),
        McpCapabilities.RemotePush,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    private sealed record Planned(McpRepositoryRow Repository, CreatePullRequestRequest Request);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var items = call.Arguments.ObjectListOrNull("pullRequests");
        if (items is { Count: > 0 } == call.Arguments.Has("repositoryId"))
            return McpResult.Refused("ScopeRequired", McpNextAction.FixArguments, "Name the pull requests in the pullRequests array, at least one.");
        items ??= [call.Arguments];
        if (items.GroupBy(i => i.Int("repositoryId")).FirstOrDefault(g => g.Count() > 1) is { } repeated)
            return McpResult.Refused("RepositoryRepeated", McpNextAction.FixArguments, $"Repository {repeated.Key} is named more than once.");

        var (rows, missing) = await McpChangesMutation.RowsAsync(reads, context!, items.Select(i => i.Int("repositoryId")).ToList(), cancellationToken);
        if (missing is not null)
            return missing;

        // The whole batch is checked first: one request that cannot be made refuses the call, and nothing is sent.
        var planned = new List<Planned>();
        var problems = new List<(int RepositoryId, string Reason, string Message)>();
        foreach (var item in items)
        {
            var row = rows![item.Int("repositoryId")];
            var title = item.StringOrNull("title")?.Trim() ?? string.Empty;
            var branch = row.State?.BranchName;
            var baseBranch = item.StringOrNull("baseBranch")?.Trim() is { Length: > 0 } b ? b : row.DefaultBranch;
            if (title.Length == 0)
                problems.Add((row.RepositoryId, "TitleRequired", "The title is empty."));
            // Only "is there a branch to open it from"; whether the repository may get a pull request is the facade's policy.
            else if (string.IsNullOrWhiteSpace(branch) || McpContextReads.Project(row).Tag is not null)
                problems.Add((row.RepositoryId, "NotOnBranch", "The repository is not on a branch in this context."));
            else if (row.State!.BranchHasUpstream != true)
                problems.Add((row.RepositoryId, "BranchNotPushed", $"Branch {branch} is not pushed. Push it first (gm_push_plan, gm_push_execute)."));
            else if (string.IsNullOrWhiteSpace(baseBranch) || string.Equals(baseBranch, branch, StringComparison.Ordinal))
                problems.Add((row.RepositoryId, "BaseBranchInvalid", "The base branch is missing or is the branch itself."));
            else
            {
                planned.Add(new Planned(row, new CreatePullRequestRequest
                {
                    RepositoryId = row.RepositoryId,
                    Owner = row.Owner ?? string.Empty,
                    RepositoryName = row.Name,
                    HeadBranch = branch,
                    BaseBranch = baseBranch,
                    Title = title,
                    Body = item.StringOrNull("body"),
                    IsDraft = item.BoolOrNull("draft") == true,
                }));
            }
        }

        if (problems.Count > 0)
        {
            var first = problems[0];
            return McpResult.Refused(first.Reason, first.Reason == "NotOnBranch" ? McpNextAction.AskUser : McpNextAction.FixArguments,
                problems.Count == 1 ? first.Message : $"{problems.Count} of {items.Count} pull requests cannot be opened. Nothing was sent.",
                new { problems = problems.Select(p => new { repositoryId = p.RepositoryId, reason = p.Reason, message = p.Message }) });
        }

        var start = McpMutationStarts.Start(call, Intent, OperationScope.Structural(context!.Workspace.WorkspaceId));
        return await operations.StartAsync(start, async (op, ct) =>
        {
            // Read again under the lock: what was validated may have moved, and a pull request may exist by now.
            var current = (await reads.LoadAsync(context, planned.Select(p => p.Repository.RepositoryId).ToList(), ct)).ToDictionary(r => r.RepositoryId);
            var targets = new List<OperationTargetResult>();
            var send = new List<Planned>();
            foreach (var plan in planned)
            {
                current.TryGetValue(plan.Repository.RepositoryId, out var now);
                if (now?.PullRequest is { Number: { } number } existing && string.Equals(existing.State, "open", StringComparison.OrdinalIgnoreCase))
                    targets.Add(new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Skipped, $"Pull request #{number} is already open: {existing.Url}"));
                else if (now?.State?.BranchName != plan.Request.HeadBranch || now.State.BranchHasUpstream != true)
                    targets.Add(new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Failed, "The branch changed since the request was checked. Nothing was sent for this repository."));
                else
                    send.Add(plan);
            }

            if (send.Count > 0)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var pullRequests = scope.ServiceProvider.GetRequiredService<IWorkspacePullRequestOperations>();
                var results = await pullRequests.CreateAsync(
                    context.Workspace.WorkspaceId, send.Select(p => p.Request).ToList(), null, ct, new WorkspaceFeatureContextId(context.ContextId));
                foreach (var plan in send)
                {
                    var result = results.FirstOrDefault(r => r.RepositoryId == plan.Repository.RepositoryId);
                    targets.Add(result is null
                        ? new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Unknown, "No result came back for this repository; check the provider before trying again.")
                        : result.Success
                            ? new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Succeeded, $"#{result.PullRequestNumber} {result.PullRequestUrl}")
                            : new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Failed, result.ErrorMessage ?? "The pull request was not created."));
                }
            }

            var opened = targets.Count(t => t.Status == OperationOutcomeStatus.Succeeded);
            var skipped = targets.Count(t => t.Status == OperationOutcomeStatus.Skipped);
            var status = opened + skipped == targets.Count ? OperationOutcomeStatus.Succeeded
                : targets.Any(t => t.Status == OperationOutcomeStatus.Unknown) ? OperationOutcomeStatus.Unknown
                : opened + skipped == 0 ? OperationOutcomeStatus.Failed
                : OperationOutcomeStatus.Partial;
            var summary = targets.Count == 1
                ? (opened == 1 ? $"Pull request opened: {targets[0].Message}" : targets[0].Message ?? "The pull request was not created.")
                : $"Opened {opened} of {targets.Count} pull requests" + (skipped > 0 ? $"; {skipped} already open." : ".");
            return new OperationOutcomeReport(status, summary, targets);
        }, cancellationToken);
    }
}
