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
        "GrayMoon runs Git across the repositories of a Workspace and its Features; in one, \"workspace\" or \"feature\" means all of them, not only the Workspace repository (graymoon.json). "
        + "One gm_ call covers them all: never loop over them. "
        + "Start with gm_workspace_status, path=your working directory; never pick another Workspace. "
        + "In one repository git may read; never run git commit or git push yourself. "
        + "Commit, push, pull requests, CI results, merge and branches use gm_ tools. Tell the user of uncommitted changes; keep notes in .graymoon/. "
        + "Follow a receipt with gm_operation; never repeat an uncertain change. "
        + "On a refusal do its nextAction; on ask_user, a hold or missing tool, ask the user. In a Feature commit each finished step unasked if access allows; else commit, push or merge only when asked.";
}
