using System.Text.RegularExpressions;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.App.Services.Merging;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Operations;
using GrayMoon.App.Models;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The single merge of <c>gm_merge</c> (<c>repositoryId</c>): one open pull request, an irreversible remote action, so it
/// needs a person's one-time approval of that exact merge (pull request, head and method). GrayMoon reads the pull request
/// and its head itself: the head is the commit of the pushed, up to date checkout, which is what the agent and the person
/// looked at. The first call, without <c>approvalId</c>, requests the approval and waits a bounded time for the
/// decision (<see cref="McpApprovalWait"/>): approved in time, it merges in that call; otherwise a call with the
/// <c>approvalId</c> waits again and merges. The merge goes through the existing facade, which hands the expected head to
/// the provider: a head that moved is refused there. No merge is retried by GrayMoon.
/// <para>
/// It never skips dependency levels: while a repository of a lower level has an open pull request from the same branch,
/// the merge is refused (<c>OutOfDependencyOrder</c>) before anything is requested, because the merged default branch would
/// name versions that are not merged. There is no override; a person who wants it merges in GrayMoon.
/// </para>
/// </summary>
public sealed partial class McpSinglePullRequestMerge(
    McpWorkspaceAccess access,
    McpContextReads reads,
    McpOperations operations,
    OperationApprovalStore approvals,
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    McpApprovalWait approvalWait)
{
    public static OperationDescriptor Intent { get; } = new("pull-request.merge", OperationRisk.Destructive, Structural: false, "Merging pull request...");

    [GeneratedRegex("^[0-9a-f]{40}([0-9a-f]{24})?$")]
    private static partial Regex FullSha();

    public async Task<CallToolResult> RunAsync(McpToolCall call, McpContextRef context, int repositoryId, CancellationToken cancellationToken)
    {
        var requested = McpMerge.RequestedMethod(call.Arguments);
        if (await access.RefuseWhileNeedsRepairAsync(context, cancellationToken) is { } needsRepair)
            return needsRepair;

        var rows = await reads.LoadAsync(context, null, cancellationToken);
        var row = rows.SingleOrDefault(r => r.RepositoryId == repositoryId);
        if (row is null)
            return await reads.RefuseMissingAsync(context, [repositoryId], " Nothing was requested.", cancellationToken);
        if (row.PullRequest?.Number is not { } number)
            return McpResult.Refused("PullRequestNotFound", McpNextAction.RefreshWorkspace,
                $"GrayMoon knows no pull request of {row.Name} in this context. Run gm_workspace_refresh, then check gm_workspace_status.");
        if (!string.Equals(row.PullRequest.State, "open", StringComparison.OrdinalIgnoreCase) || row.PullRequest.MergedAt is not null)
            return McpResult.Refused("PullRequestNotOpen", McpNextAction.None, $"Pull request {number} of {row.Name} is not open.");

        var sha = row.State?.HeadCommit?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!FullSha().IsMatch(sha) || row.State!.BranchHasUpstream == false || row.State.OutgoingCommits > 0 || row.State.IncomingCommits > 0)
        {
            return McpResult.Refused("HeadNotCurrent", McpNextAction.RefreshWorkspace,
                $"The checkout of {row.Name} is not at the pushed head of pull request {number}. Push or pull it first (gm_publish, gm_workspace_refresh with pull). Nothing was requested.");
        }

        var earlier = OpenBelow(rows, row);
        if (earlier.Count > 0)
        {
            return McpResult.Refused("OutOfDependencyOrder", McpNextAction.AskUser,
                $"{row.Name} is on dependency level {row.State!.DependencyLevel}, and pull requests it depends on are still open on {row.State.BranchName}: "
                + $"{string.Join(", ", earlier.Take(10).Select(r => $"{r.Name} #{r.PullRequest!.Number} (level {r.State!.DependencyLevel})"))}{(earlier.Count > 10 ? $" and {earlier.Count - 10} more" : "")}. "
                + "Nothing was requested. A whole Workspace or Feature is merged in order by gm_merge without repositoryId; ask the user, who can still merge this one alone in GrayMoon.");
        }

        MergeMethodPlan methods;
        await using (var services = scopeFactory.CreateAsyncScope())
        {
            methods = await services.ServiceProvider.GetRequiredService<IWorkspaceMergeOperations>().PlanMethodsAsync(
                context.Workspace.WorkspaceId, [new MergeMethodTarget(repositoryId, row.Name, number)], requested, cancellationToken);
        }

        if (McpMerge.RefuseMethods(methods, requested) is { } noMethod)
            return noMethod;
        var method = methods.Methods[repositoryId];

        var scope = OperationScope.Context(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId));
        var arguments = McpApprovalGate.Hash(Intent.Intent, context.Workspace.WorkspaceId, context.ContextId, repositoryId, number, sha, method);
        var evidence = McpApprovalGate.Hash(repositoryId, number, sha);
        var approvalId = call.Arguments.StringOrNull("approvalId");
        if (approvalId is null)
        {
            var note = McpMerge.RulesNote(methods);
            var summary = $"Merge pull request {number} of {row.Name} ({method.ToGitHubValue()}) at {sha[..12]}.{(note is null ? "" : $" {note}")}";
            var approval = await approvals.RequestAsync(call.Caller.GrantId, Intent.Intent, scope, arguments, evidence, summary, cancellationToken);

            // The person's approval reaches no agent by itself, so the request waits for it and then merges in this call.
            var decided = await approvals.WaitForDecisionAsync(approval.ApprovalId, approvalWait.Wait, cancellationToken) ?? approval;
            if (decided.State == ApprovalState.Denied)
                return McpResult.Refused("ApprovalDenied", McpNextAction.AskUser, "A person denied this in GrayMoon. Do not retry; ask the user.");
            if (decided.State != ApprovalState.Approved)
            {
                return McpResult.ApprovalRequested(approval.ApprovalId, new
                {
                    approval.ApprovalId,
                    approval.ExpiresAt,
                    Repository = row.Name,
                    PullRequest = number,
                    ExpectedHead = sha,
                    Method = method.ToGitHubValue(),
                    MethodNote = note,
                    row.PullRequest.Mergeable,
                    row.PullRequest.MergeableState,
                    Message = "Tell the user to approve this merge in GrayMoon, on the Agents page, then call again with the same arguments and the approvalId: that call waits for the decision and merges.",
                });
            }

            approvalId = approval.ApprovalId;
        }
        else if (await McpApprovalGate.RefuseUnlessApprovedAsync(approvals, clock, approvalId, call.Caller, Intent.Intent, approvalWait.Wait, cancellationToken) is { } notApproved)
        {
            return notApproved;
        }

        var workspaceId = context.Workspace.WorkspaceId;
        return await operations.StartAsync(McpMutationStarts.Start(call, Intent, scope, context, McpCapabilities.Destructive, ownApproval: true), async (op, ct) =>
        {
            var use = await approvals.TryUseAsync(approvalId, call.Caller.GrantId, Intent.Intent, scope, arguments, evidence, ct);
            if (McpApprovalGate.BlockedUnlessGranted(use) is { } blocked)
                return blocked;

            await using var services = scopeFactory.CreateAsyncScope();
            var merged = await services.ServiceProvider.GetRequiredService<IWorkspacePullRequestOperations>()
                .MergeAsync(workspaceId, repositoryId, number, method, sha, ct, new WorkspaceFeatureContextId(context.ContextId));
            var failure = (merged.MethodNotAllowed ? $"{WorkspaceMergeOperations.MethodNotAllowedCode}: " : "") + (merged.Message ?? "The provider did not merge the pull request.");
            var target = new OperationTargetResult(row.Name, merged.Success ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Failed, merged.Success ? merged.Message : failure);
            return merged.Success
                ? new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, $"Pull request {number} of {row.Name} was merged at {sha[..12]}.", [target])
                : new OperationOutcomeReport(OperationOutcomeStatus.Failed, failure, [target]);
        }, cancellationToken);
    }

    /// <summary>The open pull requests from the same branch of the repositories on a lower level, lowest first. A level that is not known orders nothing.</summary>
    internal static IReadOnlyList<McpRepositoryRow> OpenBelow(IReadOnlyList<McpRepositoryRow> rows, McpRepositoryRow row) =>
        row.State is not { DependencyLevel: { } level, BranchName: { Length: > 0 } branch }
            ? []
            : [.. rows.Where(r => !r.IsReadOnly && r.State?.DependencyLevel < level
                    && string.Equals(r.State.BranchName, branch, StringComparison.Ordinal)
                    && r.PullRequest is { Number: not null, MergedAt: null } pr
                    && string.Equals(pr.State, "open", StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.State!.DependencyLevel).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)];
}
