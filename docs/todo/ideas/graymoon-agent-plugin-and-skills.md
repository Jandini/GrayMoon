# GrayMoon agent plugin and skills (issues #11, #12, #13)

Status: #11 (the plugin) is superseded by what was built on 2026-12-21: GrayMoon Desktop installs the GrayMoon.Skills package for the user in `~/.claude/skills` and `~/.agents/skills` (GrayMoon.Desktop `docs/architecture/05-agent-skills-integration.md`, which also says why native plugins were not used), and the skills moved to `src/GrayMoon.App/Resources/AgentPlugin`. #12 and #13 are still proposals, not built. Since 2026-12-20 (bundle 16) the seven skills are changes, ci, feature, merge, operation-recovery, publish and workspace; graymoon-dependencies is retired, and the tools named below have changed. Raised in `../2026-12-17-issue-triage-report.md`. The tool surface it depends on is in `mcp-tool-surface-and-parameters.md`.

## Today

### The skills

There are 7 skills in `src/GrayMoon.App/Resources/AgentSkills/<name>/SKILL.md`. Each is 1.2-1.6 KB, with `metadata.graymoon-bundle: "9"`.

| Skill | Tools it names | Main rules |
|---|---|---|
| graymoon-workspace | workspace_get, workspace_status, workspace_refresh, changes_summary, return_to_default(_plan) | Ids from `gm_workspace_get path=cwd`; status is the first read; on a refusal or `ask_user`, stop and ask |
| graymoon-changes | changes_summary, changes_commit, workspace_status | No git loops; commit only when asked; a commit is not a push |
| graymoon-dependencies | workspace_dependencies, workspace_update, workspace_update_push | Never edit versions by hand; `allowDefaultBranch` only after asking |
| graymoon-feature | feature_create/repair/remove(_plan), workspace_get | Repair, never re-create; remove needs plan, approval, then execute |
| graymoon-merge | merge_plan/execute, operation_status, pull_request_create/merge | Waves lowest level first; authorize once; never merge with gh |
| graymoon-publish | push_plan/execute, workspace_prepare, pull_request_create | Only when asked; the AI lists the repositories for PRs (to change, see the tool document) |
| graymoon-operation-recovery | operation_status/list/cancel, workspace_refresh/status | Wait on receipts; retry only the problem items; same `idempotencyKey` |

### How they are installed

- **Embedding.** The skills are embedded resources (`GrayMoon.App.csproj:35`). `AgentSkillBundle` (`Services/AgentSkills/`) projects them to `.claude/skills` (Claude Code) and `.agents/skills` (Codex; Cursor reads both).
- **Install and update.**
  - `WorkspaceAgentSkillsService.InstallAsync` writes them into the **Workspace repository root checkout**, with a compare-and-swap write per file and the ownership manifest `.agents/graymoon-skills.json`.
  - A file a person changed is kept.
  - Nothing is committed.
  - `AgentSkillsUpdater` runs once per App process when the Worker connects, for Workspaces with `mcp` and `agentSkills` on in `graymoon.json`.
- **Removal.** `RemoveAsync` deletes the unchanged files when the switch is turned off.
- **Feature worktrees** get the skills only through their branch.
- **MCP configuration.** `McpClientConfigFiles.cs` writes `.mcp.json`, `.cursor/mcp.json` and `.codex/config.toml`: http `127.0.0.1:8384/mcp`, token from `GRAYMOON_MCP_TOKEN_CLAUDE` / `_CURSOR` / `_CODEX`. The token is set as a per-user environment variable by Desktop (`GrayMoon.Desktop/src/GrayMoon.Desktop/Services/McpTokenVariables.cs`).
- **Docker mode has no MCP and no skills** (`McpHosting.cs`), so it does not constrain the plugin.

### Problems

- A commit in every Workspace repository on each bundle change (bundles 7, 8 and 9 were separate commits).
- Features on older branches run stale skills.
- Skills and the running App's tools can drift apart.
- Every Workspace carries its own copy.

## #11 Plugin

### Claude Code plugin mechanics

Sources:

- https://code.claude.com/docs/en/plugins
- https://code.claude.com/docs/en/plugins-reference
- https://code.claude.com/docs/en/plugin-marketplaces

**Layout.**

- `.claude-plugin/plugin.json` is the manifest. Only `name` is required; `version` and `description` are optional.
- `skills/<name>/SKILL.md`.
- An optional `.mcp.json` at the plugin root. `${VAR}` is expanded in headers, so `Bearer ${GRAYMOON_MCP_TOKEN_CLAUDE}` works unchanged.
- `claude plugin validate <dir>` checks it.

**Namespacing.**

- Skills become `graymoon:<skill>`.
- MCP tools bundled in a plugin become `mcp__plugin_graymoon_graymoon__*` instead of today's `mcp__graymoon__gm_*`. That breaks existing permission allowlists.

**Marketplace.**

- `.claude-plugin/marketplace.json` lists the plugins.
- CLI:
  - `claude plugin marketplace add <github repo | git url | local path> [--scope user|project|local]`
  - `claude plugin install graymoon@<marketplace>`
  - `update`, `enable`, `disable`, `list --json`
- The CLI is non-interactive, so Desktop can run it.

**Versions.**

- The version comes from `plugin.json`, then the marketplace entry, then the git commit.
- Auto-update is **off** for third-party marketplaces.
- A plugin from a marketplace added by **local path loads in place**: no cache copy, so it always matches the files on disk.

**Scopes.**

- `enabledPlugins` in user, project or local settings.
- A project can recommend a marketplace with `extraKnownMarketplaces`, but each person still has to install, and the folder must be trusted.

### Codex and Cursor

Codex reads `.agents/skills`, which GrayMoon already writes. Codex seems to have its own plugin format (its docs moved to `learn.chatgpt.com/docs/plugins`), but it was not verified. For Cursor it is unknown. **A Claude plugin does not replace the `.agents/skills` files for Codex and Cursor.**

### Distribution options

| Option | How | For | Against |
|---|---|---|---|
| **A. User-scoped, local marketplace, installed by Desktop (recommended)** | Desktop writes the plugin from the App's embedded resources to `%LOCALAPPDATA%\GrayMoon\agent-plugin\`, then runs `claude plugin marketplace add <dir>` and `claude plugin install graymoon@graymoon-local --scope user`. It rewrites the folder on each App upgrade. | Loads in place, so the skills always match the running App's tools (no drift); nothing in any repository; every Workspace and Feature on the machine gets it; Desktop already owns per-user state (token variables) | Needs the `claude` CLI on PATH; active in every project (see below); teammates without Desktop get nothing |
| B. Project-scoped settings | GrayMoon writes `extraKnownMarketplaces` and `enabledPlugins` into each Workspace repository's `.claude/settings.json` | Travels with the repository | Needs a machine-independent marketplace (GitHub); each person still installs; trust prompt; the commit churn moves to another file |
| C. Public marketplace in `Jandini/GrayMoon.Release` | `claude plugin marketplace add Jandini/GrayMoon.Release` | Standard, discoverable | Version drift (auto-update off for third parties); every release must also publish there; needs an App-version compatibility check |

**Recommendation: A, with skills only.**

- Keep the MCP server in the project `.mcp.json`. It stays the "this is a GrayMoon Workspace" gate, the tool names stay `mcp__graymoon__*`, and the server is not enabled in every project on the machine.
- Each skill's first step checks for `.graymoon/context.json`, and does nothing outside a GrayMoon Workspace.
- C can come later for people without Desktop.

### Migration

- Drop the `claude` projection from `AgentSkillBundle.Projections` and bump the bundle. The existing hash-guarded removal then deletes the unchanged `.claude/skills/graymoon-*` files on the next updater pass. Without this, Claude Code would load each skill twice: the plugin copy (`graymoon:workspace`) and the leftover copy.
- Keep the `.agents/skills` projection for Codex and Cursor.
- Feature branches created earlier keep their committed copies until they are merged.

### To verify before building

- That "loads in place" holds for a local-path marketplace on Windows.
- How `claude plugin install` behaves when the plugin is already installed (an idempotent update).
- The Codex plugin format.

## #12 Publish lower levels as soon as they are ready

**Goal.** When the code of the lower levels is finished, it is reviewed and pushed without waiting for the higher levels. Their packages build while the AI keeps coding above.

**Skill rule.** Add to the workspace skill (or the merged publish skill):

> Work bottom-up by dependency level. When every repository at level N and below is code-complete and its build and tests pass, and the user agreed up front to publish as you go, publish levels up to N. Keep working on the levels above N while GrayMoon waits for the packages. Before you finish a higher level, update its dependencies to the published packages.

**Server support needed.** This ties into the tool document:

- `gm_publish` with `scope: nextLevel` (or "levels that are ready") returns an operation id right away, without blocking on the package wait.
- `gm_status` reports, per level, "pushed" and "package available", so the AI knows when a higher level can take the new versions.
- Until then, `gm_workspace_update_push` with `maxLevel` and `gm_push_*` with `repositoryIds` can approximate it.

**Guardrail.** Pushing still needs the user's permission. Publishing level by level is asked once, up front, through #13.

## #13 Ask open questions before autonomous work

Add a mandatory first section to the workspace skill. Add one sentence to the server instructions too, within the 800-character budget of `Services/Mcp/McpServerInstructions.cs`.

> Before autonomous work with GrayMoon, list the open questions in one message and wait for the answers. Cover:
> - the scope, and the repositories and levels affected
> - a Feature, or a branch in place
> - the parent branch
> - permission to commit, push and open PRs, including publishing level by level (#12)
> - the PR title
> - draft or ready
> - who merges
> - anything unclear in the request
>
> Record the answers in your plan. Then work without asking again, unless GrayMoon returns `ask_user` or a refusal.

This needs no code and can ship in the next skill bundle, before the plugin.

## Open decisions

1. Distribution: A (recommended), B, C, or A now and C later?
2. MCP inside the plugin or kept in the project `.mcp.json` (recommended: kept in the project)?
3. Ship #13 now in bundle 10, ahead of the plugin?
4. #12: wait for `gm_publish`, or write the skill rule now on top of today's `maxLevel` / `repositoryIds`?
