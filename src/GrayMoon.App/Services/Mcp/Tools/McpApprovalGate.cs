using System.Security.Cryptography;
using System.Text;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The one-time human approval of a destructive MCP action (design "Ordinary versus destructive operations"). A call
/// without an approval id requests an approval bound to the grant, intent, scope, arguments and the facts shown (step C
/// store); only a person decides it in GrayMoon. A call with the id checks the approval before admission, so a pending or denied one
/// starts nothing, and uses it inside the admitted work against facts read again, so it is consumed only by work
/// that runs and a change since the review answers Stale. A call that arrives while the approval is pending waits for the
/// decision (<see cref="McpCallWait"/>), because nothing else tells the agent a person decided. An approval works once, so a
/// call that finds it used answers with the receipt of the operation that used it: the first answer can have been lost.
/// </summary>
internal static class McpApprovalGate
{
    public static McpProperty ApprovalId(bool required) =>
        McpProperty.String("approvalId", "The approval id the first call returned. Waits for the person's decision.", required, maxLength: 64);

    public const string PendingMessage =
        "A person has not decided yet. Tell the user it waits in GrayMoon, on the Agents page, then call again with the same arguments and the id: the call waits for the decision.";

    public const string AskAnew = "Call again without approvalId to review and ask anew.";

    public static string Hash(params object?[] parts)
    {
        var text = string.Join("\n", parts.Select(p => p?.ToString() ?? "-"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>
    /// The check before admission: null when the approval is approved and made for this grant and intent. A pending
    /// approval of this grant is waited for as long as the call may take, so a call made before the person decided
    /// runs as soon as they approve. What the caller read before this is out of date after it.
    /// </summary>
    public static async Task<CallToolResult?> RefuseUnlessApprovedAsync(
        OperationApprovalStore approvals, McpCallWait callWait, McpOperations operations, McpWorkspaceAccess access,
        McpToolCall call, string approvalId, string intent, CancellationToken cancellationToken)
    {
        var approval = await approvals.GetAsync(approvalId, cancellationToken);
        if (approval is null || approval.GrantId != call.Caller.GrantId || !string.Equals(approval.Intent, intent, StringComparison.Ordinal))
            return McpResult.Refused("ApprovalNotFound", McpNextAction.FixArguments, "No approval with this id was made for this action. " + AskAnew);
        if (approval.State == ApprovalState.Pending)
        {
            var waited = await callWait.RunAsync(
                call, asked: null, approval.ExpiresAt, (wait, token) => approvals.WaitForDecisionAsync(approvalId, wait, token), cancellationToken);
            if (waited.Refusal is not null)
                return waited.Refusal;
            approval = waited.Value ?? approval;
        }

        return approval.State switch
        {
            ApprovalState.Approved => null,
            ApprovalState.Pending => McpResult.Refused("ApprovalPending", McpNextAction.Wait, PendingMessage),
            ApprovalState.Denied => McpResult.Refused("ApprovalDenied", McpNextAction.AskUser,
                "A person denied this in GrayMoon. Do not retry; ask the user."),
            ApprovalState.Expired => McpResult.Refused("ApprovalExpired", McpNextAction.FixArguments, "The approval expired. " + AskAnew),
            _ => await ReceiptOfUseAsync(callWait, operations, access, call, approval, cancellationToken)
                ?? McpResult.Refused("ApprovalUsed", McpNextAction.FixArguments, "This approval was already used. An approval works once."),
        };
    }

    /// <summary>
    /// The receipt of another operation that used the approval after <see cref="RefuseUnlessApprovedAsync"/> let this call pass;
    /// null when none did, and the call keeps its own answer. Two calls can wait for one decision: the one that comes second
    /// finds a merged pull request, a busy scope or a used approval, and what happened is in the receipt of the first.
    /// </summary>
    /// <param name="own">The operation this call started, if any; asked after the approval was read, because the work can start late.</param>
    public static async Task<CallToolResult?> UsedByAnotherAsync(
        OperationApprovalStore approvals, McpCallWait callWait, McpOperations operations, McpWorkspaceAccess access,
        McpToolCall call, string approvalId, Func<OperationId?> own, CancellationToken cancellationToken) =>
        await approvals.GetAsync(approvalId, cancellationToken) is { State: ApprovalState.Consumed } approval && approval.ConsumedByOperationId != own()
            ? await ReceiptOfUseAsync(callWait, operations, access, call, approval, cancellationToken)
            : null;

    /// <summary>Null when the journal does not know the operation (any more).</summary>
    private static async Task<CallToolResult?> ReceiptOfUseAsync(
        McpCallWait callWait, McpOperations operations, McpWorkspaceAccess access, McpToolCall call, OperationApproval approval, CancellationToken cancellationToken)
    {
        if (approval.ConsumedByOperationId is not { } id)
            return null;
        var waited = await callWait.RunAsync(call, McpOperations.WaitOf(call.Arguments), expiresAt: null,
            (wait, token) => operations.ReceiptAsync(call.Caller, id, afterSequence: null, wait, replayed: true, token, access), cancellationToken);
        return waited.Refusal ?? waited.Value;
    }

    /// <summary>The use inside the admitted work: null when granted, else the Blocked report that ran nothing.</summary>
    public static OperationOutcomeReport? BlockedUnlessGranted(ApprovalUseResult use) => use switch
    {
        ApprovalUseResult.Granted => null,
        ApprovalUseResult.Stale => new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
            "ChangedSinceReview: the facts the person approved have changed. Nothing was done. " + AskAnew),
        ApprovalUseResult.Denied => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "A person denied this. Nothing was done."),
        ApprovalUseResult.Expired => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "The approval expired. Nothing was done. " + AskAnew),
        ApprovalUseResult.Consumed => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "The approval was already used. Nothing was done."),
        ApprovalUseResult.Pending => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "The approval is still pending. Nothing was done."),
        _ => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "The approval does not match this action. Nothing was done."),
    };
}
