namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The server instructions GrayMoon sends in the <c>initialize</c> and <c>server/discover</c> results. They are the
/// MCP-first guidance: an agent that has no GrayMoon skill installed still learns from them when to use the tools,
/// how to find its context, that one call of the right tool covers many repositories, how to follow or recover an
/// operation, and what it must never work around. Kept short (the payload benchmark
/// holds them under 800 characters) because a client puts them in every session.
/// They are guidance for the model and no security boundary: clients show them differently or not at all, and
/// permissions, approvals and holds are enforced by the tools on every call.
/// </summary>
public static class McpServerInstructions
{
    public const string Text =
        "GrayMoon runs Git across the repositories of a Workspace and its Features. "
        + "Use gm_ tools, not git, gh or scripts, for status, changes, commits, branches, dependency updates, pushes, pull requests and integration. "
        + "Take workspaceId and contextId from .graymoon/context.json, else gm_workspace_list, then gm_workspace_get (includeContexts). "
        + "Call the one tool that does the whole job, once for all repositories: GrayMoon orders them by dependency and waits for packages. Never loop or chain steps. "
        + "A change returns a receipt: follow it with gm_operation_status, find a lost one with gm_operation_list, never repeat an uncertain change. "
        + "On a refusal, missing permission, hold, approval or missing tool, ask the user. "
        + "Commit, push or merge only when asked. "
        + "Edit, build and test with your own tools.";
}
