namespace GrayMoon.App.Models.Mcp;

/// <summary>
/// One agent client's permission to use GrayMoon over MCP on this machine. The
/// bearer token is shown once when the grant is made; only its SHA-256 hash is stored. A grant covers the Workspaces
/// whose MCP switch is on (<see cref="Workspace.McpEnabled"/>) and only the capabilities it was given.
/// </summary>
public sealed class McpGrant
{
    public int McpGrantId { get; set; }

    /// <summary>The client this grant is for: <c>claude</c>, <c>codex</c> or <c>cursor</c> (<see cref="Services.Mcp.McpClients"/>); a grant of any other client is refused.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>The client's display name when the grant was made, for example "Claude Code". Older rows have " on this computer" after it; the UI shows the name of <see cref="ClientId"/>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Lower-case hex SHA-256 of the token. Unique.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary><see cref="GrayMoon.App.Services.Mcp.McpCapabilities"/> flags.</summary>
    public int Capabilities { get; set; }

    /// <summary>
    /// What a person may add to <see cref="Capabilities"/> for one Feature at a time with a work authorization: Commit, or
    /// Commit and RemotePush. Null when nothing (the default). It is the person's choice as made: a change of
    /// <see cref="Capabilities"/> never changes it, also when they include it.
    /// </summary>
    public int? MaxCapabilities { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Set when the grant was revoked or replaced; a revoked grant authenticates nothing.</summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary>Last request that authenticated with this grant.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>The client name the last session reported (<c>clientInfo.name</c>), bounded.</summary>
    public string? LastClientName { get; set; }

    /// <summary>The client version the last session reported (<c>clientInfo.version</c>), bounded.</summary>
    public string? LastClientVersion { get; set; }
}
