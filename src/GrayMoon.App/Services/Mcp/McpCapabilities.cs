namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// What an MCP grant may do. A tool is listed for, and callable by, a grant only when the grant has the tool's
/// capability; the service layer checks again on every call. Stored as an integer on <see cref="Models.Mcp.McpGrant"/>.
/// </summary>
[Flags]
public enum McpCapabilities
{
    None = 0,

    /// <summary>Read tools: workspace, repository, changes, documents, pull request and operation state.</summary>
    Read = 1,

    /// <summary>Local mutations that change no remote: refresh, pull, stage, feature create, update, restore.</summary>
    LocalMutation = 2,

    /// <summary>Commit staged changes.</summary>
    Commit = 4,

    /// <summary>Push and pull request creation.</summary>
    RemotePush = 8,

    /// <summary>Request destructive operations; each still needs exact human confirmation in the GrayMoon UI.</summary>
    Destructive = 16,

    /// <summary>The default for a new client grant: read plus local mutation (design, "Client setup").</summary>
    Default = Read | LocalMutation,
}

/// <summary>One choice of the Settings list of what an AI client may do.</summary>
public sealed record McpCapabilityPreset(string Label, McpCapabilities Capabilities);

/// <summary>The fixed steps a person picks from in Settings; each includes the one before.</summary>
public static class McpCapabilityPresets
{
    public static IReadOnlyList<McpCapabilityPreset> All { get; } =
    [
        new("Read only", McpCapabilities.Read),
        new("Local changes", McpCapabilities.Default),
        new("Local changes and commit", McpCapabilities.Default | McpCapabilities.Commit),
        new("Commit and push", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush),
        new("Also ask to remove or merge", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive),
    ];
}
