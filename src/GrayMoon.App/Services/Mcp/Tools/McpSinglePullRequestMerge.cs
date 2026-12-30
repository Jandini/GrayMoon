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
/// looked at. The first call, without <c>approvalId</c>, requests the approval and answers at once: the agent tells the
/// person, and a dropped call cannot lose the id. A call with the <c>approvalId</c> waits for the decision
/// (<see cref="McpCallWait"/>), then reads everything and merges. The merge goes through the existing facade, which hands the
/// expected head to the provider: a head that moved is refused there. No merge is retried by GrayMoon.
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
    McpCallWait callWait)
{
    public static OperationDescriptor Intent { get; } = new("pull-request.merge", OperationRisk.Destructive, Structural: false, "Merging pull request...");

    [GeneratedRegex("^[0-9a-f]{40}([0-9a-f]{24})?$")]
    private static partial Regex FullSha();

    /// <summary>The one merge the facts allow, and what an approval of it is bound to.</summary>
    private sealed record Merge(
        McpContextRef Context, McpRepositoryRow Row, int Number, string Sha, MergeMethod Method, string? MethodNote,
        OperationScope Scope, string Arguments, string Evidence);

    public async Task<CallToolResult> RunAsync(McpToolCall call, McpContextRef context, int repositoryId, CancellationToken cancellationToken)
    {
        if (call.Arguments.StringOrNull("approvalId") is not { } approvalId)
        {
            var (asked, notMergeable) = await ReadAsync(call, context, repositoryId, cancellationToken);
            return notMergeable ?? await RequestAsync(call, asked!, cancellationToken);
        }

        if (await McpApprovalGate.RefuseUnlessApprovedAsync(approvals, callWait, operations, access, call, approvalId, Intent.Intent, cancellationToken) is { } notApproved)
            return notApproved;

        // Read only now: the person can have taken half an hour, and closed the Workspace to agents meanwhile.
        var (current, closed) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (closed is not null)
            return closed;
        OperationId? own = null;
        var (merge, refusal) = await ReadAsync(call, current!, repositoryId, cancellationToken);
        var result = refusal ?? await StartAsync(call, merge!, approvalId, id => own = id, cancellationToken);
        return await McpApprovalGate.UsedByAnotherAsync(approvals, callWait, operations, access, call, approvalId, () => own, cancellationToken) ?? result;
    }

    /// <summary>The merge as the stored state and the provider's rules allow it now, or why there is none.</summary>
    private async Task<(Merge? Merge, CallToolResult? Refusal)> ReadAsync(McpToolCall call, McpContextRef context, int repositoryId, CancellationToken cancellationToken)
    {
        var requested = McpMerge.RequestedMethod(call.Arguments);
        if (await access.RefuseWhileNeedsRepairAsync(context, cancellationToken) is { } needsRepair)
            return (null, needsRepair);

        var rows = await reads.LoadAsync(context, null, cancellationToken);
        var row = rows.SingleOrDefault(r => r.RepositoryId == repositoryId);
        if (row is null)
            return (null, await reads.RefuseMissingAsync(context, [repositoryId], " Nothing was requested.", cancellationToken));
        if (row.PullRequest?.Number is not { } number)
            return (null, McpResult.Refused("PullRequestNotFound", McpNextAction.RefreshWorkspace,
                $"GrayMoon knows no pull request of {row.Name} in this context. Run gm_workspace_refresh, then check gm_workspace_status."));
        if (!string.Equals(row.PullRequest.State, "open", StringComparison.OrdinalIgnoreCase) || row.PullRequest.MergedAt is not null)
            return (null, McpResult.Refused("PullRequestNotOpen", McpNextAction.None, $"Pull request {number} of {row.Name} is not open."));

        var sha = row.State?.HeadCommit?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!FullSha().IsMatch(sha) || row.State!.BranchHasUpstream == false || row.State.OutgoingCommits > 0 || row.State.IncomingCommits > 0)
        {
            return (null, McpResult.Refused("HeadNotCurrent", McpNextAction.RefreshWorkspace,
                $"The checkout of {row.Name} is not at the pushed head of pull request {number}. Push or pull it first (gm_publish, gm_workspace_refresh with pull). Nothing was requested."));
        }

        var earlier = OpenBelow(rows, row);
        if (earlier.Count > 0)
        {
            return (null, McpResult.Refused("OutOfDependencyOrder", McpNextAction.AskUser,
                $"{row.Name} is on dependency level {row.State!.DependencyLevel}, and pull requests it depends on are still open on {row.State.BranchName}: "
                + $"{string.Join(", ", earlier.Take(10).Select(r => $"{r.Name} #{r.PullRequest!.Number} (level {r.State!.DependencyLevel})"))}{(earlier.Count > 10 ? $" and {earlier.Count - 10} more" : "")}. "
                + "Nothing was requested. A whole Workspace or Feature is merged in order by gm_merge without repositoryId; ask the user, who can still merge this one alone in GrayMoon."));
        }

        MergeMethodPlan methods;
        await using (var services = scopeFactory.CreateAsyncScope())
        {
            methods = await services.ServiceProvider.GetRequiredService<IWorkspaceMergeOperations>().PlanMethodsAsync(
                context.Workspace.WorkspaceId, [new MergeMethodTarget(repositoryId, row.Name, number)], requested, cancellationToken);
        }

        if (McpMerge.RefuseMethods(methods, requested) is { } noMethod)
            return (null, noMethod);
        var method = methods.Methods[repositoryId];

        return (new Merge(context, row, number, sha, method, McpMerge.RulesNote(methods),
            OperationScope.Context(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId)),
            Arguments: McpApprovalGate.Hash(Intent.Intent, context.Workspace.WorkspaceId, context.ContextId, repositoryId, number, sha, method),
            Evidence: McpApprovalGate.Hash(repositoryId, number, sha)), null);
    }

    private async Task<CallToolResult> RequestAsync(McpToolCall call, Merge merge, CancellationToken cancellationToken)
    {
        var method = merge.Method.ToGitHubValue();
        var summary = $"Merge pull request {merge.Number} of {merge.Row.Name} ({method}) at {merge.Sha[..12]}.{(merge.MethodNote is null ? "" : $" {merge.MethodNote}")}";
        var approval = await approvals.RequestAsync(call.Caller.GrantId, Intent.Intent, merge.Scope, merge.Arguments, merge.Evidence, summary, cancellationToken);
        return McpResult.ApprovalRequested(approval.ApprovalId, new
        {
            approval.ApprovalId,
            approval.ExpiresAt,
            Repository = merge.Row.Name,
            PullRequest = merge.Number,
            ExpectedHead = merge.Sha,
            Method = method,
            merge.MethodNote,
            merge.Row.PullRequest!.Mergeable,
            merge.Row.PullRequest.MergeableState,
            Message = "Tell the user to approve this merge in GrayMoon, on the Agents page. Do other work, then call again with the same arguments and the approvalId: that call waits for the decision and merges.",
        });
    }

    /// <param name="started">Gets the id of the operation before it uses the approval.</param>
    private Task<CallToolResult> StartAsync(McpToolCall call, Merge merge, string approvalId, Action<OperationId> started, CancellationToken cancellationToken)
    {
        var (context, row, number, sha, method, _, scope, arguments, evidence) = merge;
        return operations.StartAsync(McpMutationStarts.Start(call, Intent, scope, context, McpCapabilities.Destructive, ownApproval: true), async (op, ct) =>
        {
            started(op.Id);
            var use = await approvals.TryUseAsync(approvalId, call.Caller.GrantId, Intent.Intent, scope, arguments, evidence, op.Id, ct);
            if (McpApprovalGate.BlockedUnlessGranted(use) is { } blocked)
                return blocked;

            await using var services = scopeFactory.CreateAsyncScope();
            var merged = await services.ServiceProvider.GetRequiredService<IWorkspacePullRequestOperations>()
                .MergeAsync(context.Workspace.WorkspaceId, row.RepositoryId, number, method, sha, ct, new WorkspaceFeatureContextId(context.ContextId));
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
