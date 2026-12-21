namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// What GrayMoon Desktop found for one AI client on this computer (the <c>ManageMcpClients</c> reply; duplicated from
/// GrayMoon.Desktop by design). <paramref name="TokenHash"/> is the hash of the token in the client's variable.
/// </summary>
public sealed record McpClientWireState(string Id, bool Detected, bool Registered, string? TokenHash, string? Problem);

/// <summary>The answer of GrayMoon Desktop: an error, null when it worked, and the state when Desktop could read it.</summary>
public sealed record McpClientsReply(string? Error, IReadOnlyList<McpClientWireState>? Clients);

/// <summary>What the AI agents tab and Settings needs from GrayMoon Desktop, which acts for the signed-in user.</summary>
public interface IMcpDesktop
{
    /// <summary>Stores a token in a client's variable; an empty token removes it. Returns why it failed, or null.</summary>
    Task<string?> SetAsync(string variable, string token);

    /// <summary><c>get</c>, or <c>register</c> / <c>remove</c> with a client id.</summary>
    Task<McpClientsReply> ManageClientsAsync(string action, string? clientId = null);
}
