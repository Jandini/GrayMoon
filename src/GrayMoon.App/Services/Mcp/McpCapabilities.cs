namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// What an MCP grant may do. A tool is listed for a grant only when the grant has the capability the tool needs, or a
/// person may add it for one Feature at a time (<see cref="McpCaller.Ceiling"/>); each call checks again what the grant
/// may do there and now (<see cref="McpEffectiveAccess"/>). Stored as an integer on <see cref="Models.Mcp.McpGrant"/>.
/// </summary>
[Flags]
public enum McpCapabilities
{
    None = 0,

    /// <summary>Read tools: workspace, repository, changes, documents, pull request and operation state.</summary>
    Read = 1,

    /// <summary>
    /// Local changes that commit nothing and push no commits: refresh, pull, feature create, add repositories to a
    /// Feature, prepare a branch. Creating a Feature and adding a repository to one can publish the name of the parent
    /// branch on the remote, at a commit the remote already has.
    /// </summary>
    LocalMutation = 2,

    /// <summary>Commit: staged changes, and the commits a dependency update makes.</summary>
    Commit = 4,

    /// <summary>Push and pull request creation.</summary>
    RemotePush = 8,

    /// <summary>Request destructive operations; each still needs exact human confirmation in the GrayMoon UI.</summary>
    Destructive = 16,

    /// <summary>
    /// Commit without asking, only in a Feature, never in the main checkouts: a commit there stays on this computer, on the
    /// Feature's own branch, and can be undone. It gives <see cref="Commit"/> inside a Feature (<see cref="McpCaller.InFeature"/>).
    /// </summary>
    CommitInFeatures = 32,

    /// <summary>Read plus local mutation: the smallest set that can prepare work. A new client gets <see cref="McpCapabilityPresets.Recommended"/>.</summary>
    Default = Read | LocalMutation,
}

/// <summary>One choice of the Settings list of what an AI client may do. <paramref name="Description"/> says it in full.</summary>
/// <param name="MaxCapabilities">What the client may ask for in one Feature at a time; null for nothing.</param>
public sealed record McpCapabilityPreset(string Label, McpCapabilities Capabilities, McpCapabilities? MaxCapabilities, string Description)
{
    /// <summary>True when a grant may do, and ask for, exactly what this choice says. A stored ceiling the base already includes adds nothing.</summary>
    public bool Matches(McpCapabilities capabilities, McpCapabilities? maxCapabilities) =>
        capabilities == Capabilities
        && new McpCaller(0, string.Empty, capabilities, maxCapabilities).Extras == new McpCaller(0, string.Empty, Capabilities, MaxCapabilities).Extras;
}

/// <summary>The fixed choices a person picks from in Settings.</summary>
public static class McpCapabilityPresets
{
    /// <summary>Where a person changes what a client may do. Every refusal for a missing permission names it.</summary>
    public const string SettingsPlace = "GrayMoon, Settings, AI agents";

    /// <summary>What a new client gets: it works and commits in Features by itself, and a person decides what leaves the computer.</summary>
    public static McpCapabilityPreset Recommended { get; } = new(
        "Work in Features",
        McpCapabilities.Default | McpCapabilities.CommitInFeatures | McpCapabilities.Destructive,
        McpCaller.Elevatable,
        "Pulls, creates Features and branches, and commits in Features without asking. Asks you once per Feature before it pushes or opens pull requests, and before every merge or removal that could lose commits. Never commits in the main checkouts. Returning to the default branch can delete a branch on GitHub that holds nothing to lose. Creating a Feature can publish the name of its parent branch on GitHub.");

    /// <summary>Each choice includes the one before.</summary>
    public static IReadOnlyList<McpCapabilityPreset> All { get; } =
    [
        new("Look only", McpCapabilities.Read, null,
            "Reads the state of Workspaces, changes, pull requests and CI. GrayMoon changes nothing for it."),
        Recommended,
        new("Work everywhere on its own",
            McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive, null,
            "Commits, pushes and opens pull requests in Features and in the main checkouts, without asking you. Asks you before every merge or removal that could lose commits."),
    ];

    /// <summary>The choice a grant has, or null for a set that no choice of Settings gives.</summary>
    public static McpCapabilityPreset? Find(McpCapabilities capabilities, McpCapabilities? maxCapabilities) =>
        All.FirstOrDefault(p => p.Matches(capabilities, maxCapabilities));

    private static readonly (McpCapabilities Capability, string Name)[] Names =
    [
        (McpCapabilities.Read, "read"),
        (McpCapabilities.LocalMutation, "local_changes"),
        (McpCapabilities.Commit, "commit"),
        (McpCapabilities.CommitInFeatures, "commit_in_features"),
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
    /// The one text of a refusal for a tool that is not listed: what is missing and where a person changes it. It never
    /// suggests another way to do the work. A tool that is listed and lacks a permission for this call answers
    /// <see cref="MissingMessageOfListedTool"/>. An opted-in client, which is listed tools for what it may ask for, gets the
    /// refusal of <see cref="McpEffectiveAccess.RefuseAsync"/> for a commit or push instead.
    /// </summary>
    public static string MissingMessage(string what, IReadOnlyList<string> missing) =>
        $"{what} needs the permission {string.Join(", ", missing)}, which this client does not have. Ask the user to change it in {SettingsPlace}; "
        + "the tool list shows it after the client reconnects. Do not do this work another way.";

    /// <summary>
    /// The refusal of a listed tool whose call needs a permission the client lacks: what is missing and which choice in
    /// Settings gives it. A reconnect would change nothing, so it says nothing of one.
    /// </summary>
    public static string MissingMessageOfListedTool(string what, IReadOnlyList<string> missing)
    {
        var elevatable = missing.Intersect(NamesOf(McpCaller.Elevatable)).Any();
        return $"{what} needs the permission {string.Join(", ", missing)}, which this client does not have. Ask the user to change it in {SettingsPlace}"
            + (elevatable ? $" (\"{Recommended.Label}\" lets it commit in a Feature, and push there with their approval)" : string.Empty)
            + ". Do not do this work another way.";
    }
}
