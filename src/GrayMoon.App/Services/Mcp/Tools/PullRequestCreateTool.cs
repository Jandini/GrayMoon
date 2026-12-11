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
/// <c>gm_pull_request_create</c>: opens one pull request from the branch a context has checked out, with the caller's
/// title and description, as New Pull Request does. The head is the context's stored branch, never a name the caller
/// picks; the branch must already be pushed. The context's read-only state decides (the contract's context parameter).
/// </summary>
public sealed class PullRequestCreateTool(
    McpWorkspaceAccess access,
    McpOperations operations,
    IServiceScopeFactory scopeFactory,
    IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    public static OperationDescriptor Intent { get; } = new("pull-request.create", OperationRisk.Remote, Structural: true, "Creating pull request...");

    public McpToolDefinition Definition { get; } = new(
        "gm_pull_request_create",
        "Create pull request",
        "Open a pull request from the branch the context has checked out in one repository (it must be pushed), with your title and description. Base defaults to the repository's default branch.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Integer("repositoryId", "Repository id.", required: true),
            McpProperty.String("title", "Pull request title.", required: true, maxLength: 256),
            McpProperty.String("body", "Pull request description (Markdown).", maxLength: 20000),
            McpProperty.String("baseBranch", "Target branch. Omit for the default branch of the repository.", maxLength: 250),
            McpProperty.Boolean("draft", "Open as a draft."),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.RemotePush,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var title = call.Arguments.StringOrNull("title")!.Trim();
        if (title.Length == 0)
            return McpResult.Refused("TitleRequired", McpNextAction.FixArguments, "The title is empty.");

        var repositoryId = call.Arguments.Int("repositoryId");
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == context!.ContextId && s.WorkspaceRepository!.RepositoryId == repositoryId)
            .Select(s => new
            {
                s.BranchName,
                s.CheckedOutTag,
                s.BranchHasUpstream,
                s.WorkspaceRepository!.DefaultBranchName,
                s.WorkspaceRepository.Repository!.OrgName,
                s.WorkspaceRepository.Repository.RepositoryName,
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null)
            return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments, $"Repository {repositoryId} is not in this context.");
        if (string.IsNullOrWhiteSpace(row.BranchName) || row.CheckedOutTag is not null)
            return McpResult.Refused("NotOnBranch", McpNextAction.AskUser, "The repository is not on a branch in this context.");
        if (row.BranchHasUpstream != true)
            return McpResult.Refused("BranchNotPushed", McpNextAction.None, $"Branch {row.BranchName} is not pushed. Push it first (gm_push_plan, gm_push_execute).");
        var baseBranch = call.Arguments.StringOrNull("baseBranch")?.Trim() is { Length: > 0 } b ? b : row.DefaultBranchName;
        if (string.IsNullOrWhiteSpace(baseBranch) || string.Equals(baseBranch, row.BranchName, StringComparison.Ordinal))
            return McpResult.Refused("BaseBranchInvalid", McpNextAction.FixArguments, "The base branch is missing or is the branch itself.");

        var request = new CreatePullRequestRequest
        {
            RepositoryId = repositoryId,
            Owner = row.OrgName ?? string.Empty,
            RepositoryName = row.RepositoryName,
            HeadBranch = row.BranchName,
            BaseBranch = baseBranch,
            Title = title,
            Body = call.Arguments.StringOrNull("body"),
            IsDraft = call.Arguments.BoolOrNull("draft") == true,
        };
        var start = McpMutationStarts.Start(call, Intent, OperationScope.Structural(context!.Workspace.WorkspaceId));
        return await operations.StartAsync(start, async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var pullRequests = scope.ServiceProvider.GetRequiredService<IWorkspacePullRequestOperations>();
            var result = (await pullRequests.CreateAsync(
                context.Workspace.WorkspaceId, [request], null, ct, new WorkspaceFeatureContextId(context.ContextId))).Single();
            return result.Success
                ? new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, $"Pull request #{result.PullRequestNumber} opened: {result.PullRequestUrl}",
                    [new OperationTargetResult(row.RepositoryName, OperationOutcomeStatus.Succeeded, result.PullRequestUrl)])
                : new OperationOutcomeReport(OperationOutcomeStatus.Failed, result.ErrorMessage ?? "The pull request was not created.",
                    [new OperationTargetResult(row.RepositoryName, OperationOutcomeStatus.Failed, result.ErrorMessage)]);
        }, cancellationToken);
    }
}
