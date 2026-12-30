namespace GrayMoon.App.Models.Operations;

/// <summary>
/// The journal row of one AI (MCP) operation: written when the work starts, before any effect, and again when it
/// settles. Holds no prompt, no secret, no diff and no command output; the summary and the per-target results are
/// bounded. An unsettled row found at App start becomes RecoveryRequired with outcome Unknown; it is never replayed.
/// </summary>
public sealed class OperationReceipt
{
    public int OperationReceiptId { get; set; }

    /// <summary><c>OperationId</c> text, unique.</summary>
    public string OperationId { get; set; } = string.Empty;

    public string Intent { get; set; } = string.Empty;

    public int WorkspaceId { get; set; }

    /// <summary>Null for a structural (whole Workspace) operation.</summary>
    public int? ContextId { get; set; }

    /// <summary><c>OperationOrigin</c>.</summary>
    public int Origin { get; set; }

    /// <summary>The MCP grant that started it; null for other origins.</summary>
    public int? McpGrantId { get; set; }

    public string ActorLabel { get; set; } = string.Empty;

    /// <summary>The MCP caller's retry key; unique per grant and intent.</summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>SHA-256 of the intent and the normalized arguments; a retry with the same key must match it.</summary>
    public string? ArgumentsFingerprint { get; set; }

    /// <summary>The work authorization the operation was admitted by; null when the grant's own permissions covered it.</summary>
    public string? AuthorizationId { get; set; }

    /// <summary><c>ExecutionState</c>.</summary>
    public int ExecutionState { get; set; }

    /// <summary><c>OperationOutcomeStatus</c>; null until settled.</summary>
    public int? Outcome { get; set; }

    public bool Unclassified { get; set; }

    /// <summary>Bounded outcome message.</summary>
    public string? Summary { get; set; }

    /// <summary>Bounded JSON array of per-target results.</summary>
    public string? TargetsJson { get; set; }

    /// <summary><c>OperationOrigin</c> of the cancel request; null when none.</summary>
    public int? CancelOrigin { get; set; }

    public string? CancelActorLabel { get; set; }

    public string? CancelReason { get; set; }

    public DateTime? CancelRequestedAt { get; set; }

    public DateTime AcceptedAt { get; set; }

    public DateTime? SettledAt { get; set; }
}

/// <summary>
/// A person's stop on AI mutations in one context, or in the whole Workspace when <see cref="ContextId"/> is null.
/// Active while <see cref="ReleasedAt"/> is null. Released only by a person in GrayMoon.
/// </summary>
public sealed class OperationHoldRecord
{
    public int OperationHoldRecordId { get; set; }

    public int WorkspaceId { get; set; }

    public int? ContextId { get; set; }

    /// <summary><c>OperationHoldReason</c>.</summary>
    public int Reason { get; set; }

    /// <summary>The operation whose abort or denied approval placed the hold.</summary>
    public string? OperationId { get; set; }

    public string PlacedBy { get; set; } = string.Empty;

    public DateTime PlacedAt { get; set; }

    public DateTime? ReleasedAt { get; set; }
}

/// <summary>
/// A one-time approval of exactly one AI operation (grant, intent, scope, arguments and evidence fingerprints),
/// requested by the agent and decided by a person in GrayMoon.
/// </summary>
public sealed class OperationApprovalRecord
{
    /// <summary>128 random bits, URL-safe text.</summary>
    public string ApprovalId { get; set; } = string.Empty;

    public int McpGrantId { get; set; }

    public string Intent { get; set; } = string.Empty;

    public int WorkspaceId { get; set; }

    public int? ContextId { get; set; }

    public string ArgumentsFingerprint { get; set; } = string.Empty;

    public string EvidenceFingerprint { get; set; } = string.Empty;

    /// <summary>What the person is asked to approve, bounded.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary><c>ApprovalState</c>.</summary>
    public int State { get; set; }

    public DateTime RequestedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime? DecidedAt { get; set; }

    public DateTime? ConsumedAt { get; set; }

    /// <summary>The operation that used it: a repeated call gets that operation's receipt. Null on rows used before the column existed.</summary>
    public string? ConsumedByOperationId { get; set; }
}
