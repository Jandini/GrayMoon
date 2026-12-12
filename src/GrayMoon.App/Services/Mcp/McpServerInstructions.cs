namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The server instructions GrayMoon sends in the <c>initialize</c> and <c>server/discover</c> results. They are the
/// MCP-first guidance: an agent that has no GrayMoon skill installed still learns from them when to use the tools,
/// that one call covers many repositories, and what it must never work around. Kept short (the payload benchmark
/// holds them under 800 characters) because a client puts them in every session.
/// They are guidance for the model and no security boundary: clients show them differently or not at all, and
/// permissions, approvals and holds are enforced by the tools on every call.
/// </summary>
public static class McpServerInstructions
{
    public const string Text =
        "GrayMoon runs Git across the repositories of a Workspace and its Features. "
        + "Use gm_ tools, not git, gh or scripts, for managed repository status, changes, staging, commits, branches, dependency updates, pushes, pull requests and integration. "
        + "One call covers many repositories: GrayMoon orders them by dependency, propagates versions and waits for packages. "
        + "Take workspaceId and contextId from .graymoon/context.json, else gm_workspace_list and gm_feature_list. "
        + "A change returns an operation receipt; follow it with gm_operation_status and never repeat an uncertain one. "
        + "Never work around a refusal, missing permission, hold or approval: ask the user. "
        + "Commit, push or merge only when asked. "
        + "Read, edit, build and test source with your own tools.";
}
