namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// One agent client GrayMoon writes project configuration for. <paramref name="SetupNote"/> is the step the client
/// itself needs before it connects, shown on Settings until it has connected once.
/// </summary>
public sealed record McpClientInfo(string Id, string DisplayName, string TokenVariable, bool Verified, string? SetupNote = null);

/// <summary>
/// The agent clients GrayMoon knows (design, "Client setup"). Each gets its own grant and its own per-user token
/// environment variable, so one can be revoked without touching the others. Gemini ships unverified.
/// </summary>
public static class McpClients
{
    public const string ServerName = "graymoon";

    public static readonly McpClientInfo Claude = new("claude", "Claude Code", "GRAYMOON_MCP_TOKEN_CLAUDE", Verified: true);
    public static readonly McpClientInfo Codex = new("codex", "Codex", "GRAYMOON_MCP_TOKEN_CODEX", Verified: true);
    public static readonly McpClientInfo Cursor = new("cursor", "Cursor", "GRAYMOON_MCP_TOKEN_CURSOR", Verified: true,
        SetupNote: "Cursor loads the server only after you approve it: accept the prompt in the editor, or run agent mcp enable graymoon. The command-line agent also asks before each tool call unless its permissions allow Mcp(graymoon:*).");
    public static readonly McpClientInfo Gemini = new("gemini", "Gemini CLI", "GRAYMOON_MCP_TOKEN_GEMINI", Verified: false);

    public static IReadOnlyList<McpClientInfo> All { get; } = [Claude, Codex, Cursor, Gemini];

    public static McpClientInfo? Find(string? id) =>
        All.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
}
