using System.Text.RegularExpressions;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.App.Models;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_pull_request_merge</c>: a standalone merge of one open pull request, an irreversible remote action, so it
/// needs the destructive capability and a person's one-time approval of that exact merge (pull request, expected head
/// and method). The first call, without <c>approvalId</c>, requests the approval; the second, with it, merges through
/// the existing facade, which hands the expected head to the provider: a head that moved is refused there. No merge
/// is retried by GrayMoon. Policy is the page's: a read-only repository is refused.
/// </summary>
public sealed partial class PullRequestMergeTool(
    McpWorkspaceAccess access,
    McpContextReads reads,
    McpOperations operations,
    OperationApprovalStore approvals,
    IServiceScopeFactory scopeFactory,
    TimeProvider clock) : IMcpTool
{
    public static OperationDescriptor Intent { get; } = new("pull-request.merge", OperationRisk.Destructive, Structural: false, "Merging pull request...");

    public McpToolDefinition Definition { get; } = new(
        "gm_pull_request_merge",
        "Merge pull request",
        "Merge one named pull request at an exact head (a whole Feature or Workspace: gm_integration_plan). Without approvalId: requests approval from a person in GrayMoon and changes nothing. With the approved approvalId and the same arguments: merges; a head that moved is refused by the provider.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Integer("repositoryId", "The repository of the pull request.", required: true),
            McpProperty.Integer("pullRequestNumber", "The pull request number.", required: true),
            McpProperty.String("expectedHeadSha", "The full head commit the merge is for.", required: true, maxLength: 64),
            McpProperty.Enum("method", "How to merge.", ["merge", "squash", "rebase"], required: true),
            McpApprovalGate.ApprovalId(required: false),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.Destructive,
        ReadOnly: false,
        Destructive: true,
        Idempotent: false,
        OpenWorld: true);

    [GeneratedRegex("^[0-9a-f]{40}([0-9a-f]{24})?$")]
    private static partial Regex FullSha();

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var repositoryId = call.Arguments.Int("repositoryId");
        var number = call.Arguments.Int("pullRequestNumber");
        var sha = call.Arguments.StringOrNull("expectedHeadSha")!.Trim().ToLowerInvariant();
        if (!FullSha().IsMatch(sha))
            return McpResult.Refused("ExpectedHeadInvalid", McpNextAction.FixArguments, "expectedHeadSha must be the full commit id (40 or 64 hex characters).");
        var method = call.Arguments.StringOrNull("method") switch
        {
            "squash" => MergeMethod.Squash,
            "rebase" => MergeMethod.Rebase,
            _ => MergeMethod.Merge,
        };

        var row = (await reads.LoadAsync(context!, [repositoryId], cancellationToken)).SingleOrDefault();
        if (row is null)
            return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments, $"Repository {repositoryId} is not in this context.");
        if (row.PullRequest?.Number != number)
            return McpResult.Refused("PullRequestNotFound", McpNextAction.RefreshWorkspace,
                $"GrayMoon has no pull request {number} stored for {row.Name} in this context. Refresh, then check gm_pull_request_list.");
        if (!string.Equals(row.PullRequest.State, "open", StringComparison.OrdinalIgnoreCase) || row.PullRequest.MergedAt is not null)
            return McpResult.Refused("PullRequestNotOpen", McpNextAction.None, $"Pull request {number} of {row.Name} is not open.");

        var scope = OperationScope.Context(context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId));
        var arguments = McpApprovalGate.Hash(Intent.Intent, context.Workspace.WorkspaceId, context.ContextId, repositoryId, number, sha, method);
        var evidence = McpApprovalGate.Hash(repositoryId, number, sha);
        var approvalId = call.Arguments.StringOrNull("approvalId");
        if (approvalId is null)
        {
            var summary = $"Merge pull request {number} of {row.Name} ({method.ToString().ToLowerInvariant()}) at {sha[..12]}.";
            var approval = await approvals.RequestAsync(call.Caller.GrantId, Intent.Intent, scope, arguments, evidence, summary, cancellationToken);
            return McpResult.ApprovalRequested(approval.ApprovalId, new
            {
                approval.ApprovalId,
                approval.ExpiresAt,
                Repository = row.Name,
                PullRequest = number,
                ExpectedHead = sha,
                Method = method.ToString().ToLowerInvariant(),
                row.PullRequest.Mergeable,
                row.PullRequest.MergeableState,
                Message = "Ask the user to approve this merge in GrayMoon, then call again with the same arguments and the approvalId.",
            });
        }

        if (await McpApprovalGate.RefuseUnlessApprovedAsync(approvals, clock, approvalId, call.Caller, Intent.Intent, cancellationToken) is { } notApproved)
            return notApproved;

        var workspaceId = context.Workspace.WorkspaceId;
        return await operations.StartAsync(McpMutationStarts.Start(call, Intent, scope), async (op, ct) =>
        {
            var use = await approvals.TryUseAsync(approvalId, call.Caller.GrantId, Intent.Intent, scope, arguments, evidence, ct);
            if (McpApprovalGate.BlockedUnlessGranted(use) is { } blocked)
                return blocked;

            await using var services = scopeFactory.CreateAsyncScope();
            var merged = await services.ServiceProvider.GetRequiredService<IWorkspacePullRequestOperations>()
                .MergeAsync(workspaceId, repositoryId, number, method, sha, ct, new GrayMoon.Application.Features.WorkspaceFeatureContextId(context.ContextId));
            var target = new OperationTargetResult(row.Name, merged.Success ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Failed, merged.Message);
            return merged.Success
                ? new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, $"Pull request {number} of {row.Name} was merged at {sha[..12]}.", [target])
                : new OperationOutcomeReport(OperationOutcomeStatus.Failed, merged.Message ?? "The provider did not merge the pull request.", [target]);
        }, cancellationToken);
    }
}
