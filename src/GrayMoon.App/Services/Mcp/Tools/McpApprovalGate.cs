using System.Security.Cryptography;
using System.Text;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The one-time human approval of a destructive MCP action (design "Ordinary versus destructive operations"). The plan
/// call requests an approval bound to the grant, intent, scope, arguments and the facts shown (step C store); only a
/// person decides it in GrayMoon. The execute call checks the approval before admission, so a pending or denied one
/// starts nothing, and uses it inside the admitted work against facts read again, so it is consumed only by work
/// that runs and a change since the review answers Stale.
/// </summary>
internal static class McpApprovalGate
{
    public static McpProperty ApprovalId(bool required) =>
        McpProperty.String("approvalId", "The approval id the plan call returned, once a person approved it in GrayMoon.", required, maxLength: 64);

    public static string Hash(params object?[] parts)
    {
        var text = string.Join("\n", parts.Select(p => p?.ToString() ?? "-"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>The check before admission: null when the approval is approved and made for this grant and intent.</summary>
    public static async Task<CallToolResult?> RefuseUnlessApprovedAsync(
        OperationApprovalStore approvals, TimeProvider clock, string approvalId, McpCaller caller, string intent, CancellationToken cancellationToken)
    {
        var approval = await approvals.GetAsync(approvalId, cancellationToken);
        if (approval is null || approval.GrantId != caller.GrantId || !string.Equals(approval.Intent, intent, StringComparison.Ordinal))
            return McpResult.Refused("ApprovalNotFound", McpNextAction.FixArguments, "No approval with this id was made for this action. Plan again.");
        if (approval.State == ApprovalState.Pending && approval.ExpiresAt <= clock.GetUtcNow())
            return McpResult.Refused("ApprovalExpired", McpNextAction.FixArguments, "The approval expired before a person decided. Plan again.");
        return approval.State switch
        {
            ApprovalState.Approved => null,
            ApprovalState.Pending => McpResult.Refused("ApprovalPending", McpNextAction.AskUser,
                "A person has not approved this yet. Ask the user to approve it in GrayMoon, AI Operations."),
            ApprovalState.Denied => McpResult.Refused("ApprovalDenied", McpNextAction.AskUser,
                "A person denied this in GrayMoon. Do not retry; ask the user."),
            ApprovalState.Expired => McpResult.Refused("ApprovalExpired", McpNextAction.FixArguments, "The approval expired. Plan again."),
            _ => McpResult.Refused("ApprovalUsed", McpNextAction.FixArguments, "This approval was already used. An approval works once."),
        };
    }

    /// <summary>The use inside the admitted work: null when granted, else the Blocked report that ran nothing.</summary>
    public static OperationOutcomeReport? BlockedUnlessGranted(ApprovalUseResult use) => use switch
    {
        ApprovalUseResult.Granted => null,
        ApprovalUseResult.Stale => new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
            "ChangedSinceReview: the facts the person approved have changed. Nothing was done; plan again."),
        ApprovalUseResult.Denied => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "A person denied this. Nothing was done."),
        ApprovalUseResult.Expired => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "The approval expired. Nothing was done; plan again."),
        ApprovalUseResult.Consumed => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "The approval was already used. Nothing was done."),
        ApprovalUseResult.Pending => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "The approval is still pending. Nothing was done."),
        _ => new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "The approval does not match this action. Nothing was done."),
    };
}
