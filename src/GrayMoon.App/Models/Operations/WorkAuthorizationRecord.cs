namespace GrayMoon.App.Models.Operations;

/// <summary>
/// A person's permission for one MCP grant to commit, or to commit and push, in one Feature until an expiry. Requested by
/// the agent; approved, denied and revoked only in GrayMoon's UI. At most one row per grant and context is pending or
/// approved. Rows are kept as a record; nothing prunes them.
/// </summary>
public sealed class WorkAuthorizationRecord
{
    /// <summary><c>wa_</c> and 32 hex characters (128 random bits).</summary>
    public string AuthorizationId { get; set; } = string.Empty;

    public int McpGrantId { get; set; }

    public int WorkspaceId { get; set; }

    /// <summary>A Feature context. Context ids are never reused, so a row left by a removed Feature applies nowhere.</summary>
    public int ContextId { get; set; }

    /// <summary><c>McpCapabilities</c>: Commit, or Commit and RemotePush.</summary>
    public int Capabilities { get; set; }

    /// <summary>What the agent wrote for the person, bounded and without control characters. Null when it wrote nothing.</summary>
    public string? Note { get; set; }

    /// <summary>The lifetime in hours the agent asked for. It only shortens the default the person is shown.</summary>
    public int? RequestedHours { get; set; }

    /// <summary><c>WorkAuthorizationState</c>.</summary>
    public int State { get; set; }

    public DateTime RequestedAt { get; set; }

    public DateTime? DecidedAt { get; set; }

    /// <summary>Pending: when the request lapses. Approved: when the authorization ends.</summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>The last operation that was admitted because of it.</summary>
    public DateTime? LastUsedAt { get; set; }
}
