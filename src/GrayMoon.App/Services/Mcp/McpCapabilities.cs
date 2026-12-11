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

/// <summary>One choice of the Settings list of what an AI client may do. <paramref name="Description"/> says it in full.</summary>
public sealed record McpCapabilityPreset(string Label, McpCapabilities Capabilities, string Description);

/// <summary>The fixed steps a person picks from in Settings; each includes the one before.</summary>
public static class McpCapabilityPresets
{
    public static IReadOnlyList<McpCapabilityPreset> All { get; } =
    [
        new("Read only", McpCapabilities.Read,
            "Reads Workspaces, repositories, changes, documents and pull requests; changes nothing."),
        new("Change local files", McpCapabilities.Default,
            "Reads, and changes files on this computer: refresh, pull, stage, Features, dependency updates. Never commits or pushes."),
        new("Change and commit", McpCapabilities.Default | McpCapabilities.Commit,
            "Reads, changes files on this computer and commits. Never pushes."),
        new("Commit and push", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush,
            "Reads, changes files, commits, pushes and opens pull requests."),
        new("Commit, push and ask to merge", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive,
            "Everything above, and asks to merge pull requests or remove Features; each waits for your approval on AI Operations."),
    ];
}
