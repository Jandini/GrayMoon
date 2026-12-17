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
        "GrayMoon runs Git across the repositories of a Workspace and its Features; in one, a user's \"workspace\" or \"feature\" means them. "
        + "One gm_ call covers a whole Workspace or Feature: never loop over repositories yourself. "
        + "In one repository git may read, and commit after gm_workspace_status shows it is not readOnly; else warn the user. "
        + "Push, pull requests, merge and branches use gm_ tools. Write commit text from gm_git_evidence, pull request text from its overview. Tell the user about uncommitted changes. "
        + "Ids: gm_workspace_get with path=your working directory (or .graymoon/context.json); never pick another Workspace. "
        + "Follow a receipt with gm_operation_status; never repeat an uncertain change. "
        + "On a refusal, hold, approval or missing tool, ask the user. Commit, push or merge only when asked.";
}
