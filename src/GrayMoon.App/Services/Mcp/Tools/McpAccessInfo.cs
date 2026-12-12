using GrayMoon.Application.Workspaces;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// What the calling client may do, as the discovery tools report it: an agent learns its permissions from a read
/// instead of by trying a change that is refused. <see cref="NotGranted"/> names what a person could still allow.
/// </summary>
public sealed record McpAccessInfo(IReadOnlyList<string> Granted, IReadOnlyList<string>? NotGranted, string? Change)
{
    public static McpAccessInfo Of(McpCaller caller)
    {
        var all = McpCapabilities.Read | McpCapabilities.LocalMutation | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive;
        var missing = McpCapabilityPresets.NamesOf(all & ~caller.Capabilities);
        return new McpAccessInfo(
            McpCapabilityPresets.NamesOf(caller.Capabilities),
            missing.Count == 0 ? null : missing,
            missing.Count == 0 ? null : $"A person changes this in {McpCapabilityPresets.SettingsPlace}.");
    }

    /// <summary>What GrayMoon does for a Workspace of this profile, as short names.</summary>
    public static IReadOnlyList<string> Uses(WorkspaceCapabilities c)
    {
        var uses = new List<string>();
        if (c.DiscoversDotNetProjects) uses.Add("dotnet_projects");
        if (c.UsesDependencyGraph) uses.Add("dependency_graph");
        if (c.UsesNuGetPackages) uses.Add("nuget_packages");
        if (c.UsesGitVersion) uses.Add("gitversion");
        else if (c.UsesRepositoryVersioning) uses.Add("repository_versioning");
        if (c.UsesGitHubActions) uses.Add("github_actions");
        return uses;
    }
}
