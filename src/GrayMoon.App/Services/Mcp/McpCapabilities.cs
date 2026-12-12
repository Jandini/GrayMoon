namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// What an MCP grant may do. A tool is listed for a grant only when the grant has every capability the tool needs,
/// and each call checks again. Stored as an integer on <see cref="Models.Mcp.McpGrant"/>.
/// </summary>
[Flags]
public enum McpCapabilities
{
    None = 0,

    /// <summary>Read tools: workspace, repository, changes, documents, pull request and operation state.</summary>
    Read = 1,

    /// <summary>Local changes that commit nothing and reach no remote: refresh, pull, stage, feature create, prepare a branch, restore.</summary>
    LocalMutation = 2,

    /// <summary>Commit: staged changes, and the commits a dependency update makes.</summary>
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
    /// <summary>Where a person changes what a client may do. Every refusal for a missing permission names it.</summary>
    public const string SettingsPlace = "GrayMoon, Settings, AI agents";

    public static IReadOnlyList<McpCapabilityPreset> All { get; } =
    [
        new("Read only", McpCapabilities.Read,
            "Reads Workspaces, repositories, changes, documents and pull requests; changes nothing."),
        new("Change local files", McpCapabilities.Default,
            "Reads, and changes files on this computer: refresh, pull, stage, Features, new branches. Never commits or pushes."),
        new("Change and commit", McpCapabilities.Default | McpCapabilities.Commit,
            "Reads, changes files on this computer and commits, including dependency updates. Never pushes."),
        new("Commit and push", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush,
            "Reads, changes files, commits, pushes, runs Update and Push and opens pull requests."),
        new("Commit, push and ask to merge", McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive,
            "Everything above, and asks to merge pull requests or remove Features; each waits for your approval on AI Operations."),
    ];

    private static readonly (McpCapabilities Capability, string Name)[] Names =
    [
        (McpCapabilities.Read, "read"),
        (McpCapabilities.LocalMutation, "local_changes"),
        (McpCapabilities.Commit, "commit"),
        (McpCapabilities.RemotePush, "push"),
        (McpCapabilities.Destructive, "ask_to_merge_or_remove"),
    ];

    /// <summary>The wire names of the single capabilities in <paramref name="capabilities"/>, in their fixed order.</summary>
    public static IReadOnlyList<string> NamesOf(McpCapabilities capabilities) =>
        Names.Where(n => (capabilities & n.Capability) != 0).Select(n => n.Name).ToList();

    /// <summary>The capabilities <paramref name="needed"/> names that <paramref name="caller"/> lacks.</summary>
    public static IReadOnlyList<string> MissingFor(McpCaller caller, McpCapabilities needed) =>
        NamesOf(needed & ~caller.Capabilities);

    /// <summary>
    /// The one text of a refusal for a missing permission: what is missing and where a person changes it. It never
    /// suggests another way to do the work.
    /// </summary>
    public static string MissingMessage(string what, IReadOnlyList<string> missing) =>
        $"{what} needs the permission {string.Join(", ", missing)}, which this client does not have. Ask the user to change it in {SettingsPlace}; "
        + "the tool list shows it after the client reconnects. Do not do this work another way.";
}
