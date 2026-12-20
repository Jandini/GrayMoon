namespace GrayMoon.App.Models.Operations;

/// <summary>
/// A person's one authorization of a merge run workflow (design 12.3.1): bound to the grant, the Feature, the
/// frozen repository set, the merge method, a wave limit and a lifetime. Separate from grants and from one-time
/// approvals. Approved, denied and revoked only in GrayMoon's UI; it starts one run and is closed when that run ends.
/// </summary>
public sealed class MergeAuthorizationRecord
{
    /// <summary>128 random bits, URL-safe text.</summary>
    public string AuthorizationId { get; set; } = string.Empty;

    public int McpGrantId { get; set; }

    public int WorkspaceId { get; set; }

    public int ContextId { get; set; }

    /// <summary>The frozen repository ids, comma separated, ascending.</summary>
    public string RepositoryIds { get; set; } = string.Empty;

    /// <summary>The <c>MergeMethod</c> the caller asked for, or -1 when each repository uses its own default.</summary>
    public int Method { get; set; }

    /// <summary>The merge method of each repository the person saw: <c>id=method</c>, comma separated. Null on rows older than the column.</summary>
    public string? Methods { get; set; }

    public int MaxWaves { get; set; }

    /// <summary>Workspace context: each merged level returns to the default branch (the merge dialog's Return To Default).</summary>
    public bool ReturnToDefault { get; set; } = true;

    /// <summary>The whole wrap of the context (<c>WrapPlan</c>): open the missing pull requests, merge, and the follow-up.</summary>
    public bool Wrap { get; set; }

    /// <summary>The hash of <see cref="PlanLines"/>.</summary>
    public string PlanFingerprint { get; set; } = string.Empty;

    /// <summary>What the person approved, one fact per line, so a refused run says what changed. Null on rows older than the column.</summary>
    public string? PlanLines { get; set; }

    public string Summary { get; set; } = string.Empty;

    /// <summary><c>MergeAuthorizationState</c>.</summary>
    public int State { get; set; }

    public DateTime RequestedAt { get; set; }

    /// <summary>Pending: when the request lapses. Approved or running: when the authorization ends.</summary>
    public DateTime ExpiresAt { get; set; }

    public DateTime? DecidedAt { get; set; }

    public DateTime? ClosedAt { get; set; }
}
