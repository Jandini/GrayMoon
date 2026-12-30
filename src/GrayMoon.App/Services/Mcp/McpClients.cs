namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// One agent client GrayMoon connects. <paramref name="SetupNote"/> is the step the client
/// itself needs before it connects, shown on Settings until it has connected once.
/// </summary>
/// <param name="WaitLimit">
/// How long one tool call of this client may stay open with progress messages (measured 2026-12-30, work item
/// agent-wake-on-decision). Codex ends every call after 300 seconds, whatever it is sent.
/// </param>
public sealed record McpClientInfo(string Id, string DisplayName, string TokenVariable, TimeSpan WaitLimit, string? SetupNote = null);

/// <summary>
/// The agent clients GrayMoon knows (design, "Client setup"). Each gets its own grant and its own per-user token
/// environment variable, so one can be revoked without touching the others. Each was verified with a real headless run.
/// </summary>
public static class McpClients
{
    public const string ServerName = "graymoon";

    public static readonly McpClientInfo Claude = new("claude", "Claude Code", "GRAYMOON_MCP_TOKEN_CLAUDE", TimeSpan.FromMilliseconds(McpCallWait.MaxWaitMs));
    public static readonly McpClientInfo Codex = new("codex", "Codex", "GRAYMOON_MCP_TOKEN_CODEX", TimeSpan.FromSeconds(280));
    /// <summary>The Cursor app and the Grok Build CLI, which share one token. The id and the variable keep the earlier name.</summary>
    public static readonly McpClientInfo Cursor = new("cursor", "Grok Build (Cursor)", "GRAYMOON_MCP_TOKEN_CURSOR", TimeSpan.FromMilliseconds(McpCallWait.MaxWaitMs),
        SetupNote: "The command-line agent asks before each tool call unless its permissions allow MCPTool(graymoon__*), or Mcp(graymoon:*) in the older Cursor CLI.");

    public static IReadOnlyList<McpClientInfo> All { get; } = [Claude, Codex, Cursor];

    public static McpClientInfo? Find(string? id) =>
        All.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));

    /// <summary>The one name a person reads for a client, everywhere; the id itself for a client GrayMoon does not know.</summary>
    public static string NameOf(string id) => Find(id)?.DisplayName ?? id;
}
