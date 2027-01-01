# MCP tool surface and parameters (issue #17)

Status: superseded (2026-12-20). The catalog is 11 tools, described in `docs/architecture/02-system-architecture.md` (section "Tools and results"). They differ from the 8 proposed here: CI results have a tool (`gm_ci`), restore, Feature repair and Feature removal have none, and the commit evidence is a view of `gm_workspace_status`. The rest of this note is the record of the audit and uses the old names.

Earlier status (2026-12-18): partly built. Built: the plan/execute pairs are one tool each (28 to 24 tools: `gm_push`, `gm_merge`, `gm_feature_remove`, `gm_return_to_default`), and `method`, `title` and `body` default to what the UI does. Open: the 8-tool surface and the other parameters to remove. Raised in `../2026-12-17-issue-triage-report.md`. It extends `mcp-workspace-level-tools.md`; its changes #1-6 are covered here.

## The question

GrayMoon's MCP server has 28 tools (`src/GrayMoon.App/Services/Mcp/McpHosting.cs:38-65`) and 7 skills that teach an AI how to combine them. Does every parameter earn its place? MCP must deliver benefits, not complexity.

## Rule

**An MCP tool called with no optional arguments does exactly what the same action does in the UI with its default choices** (decided 2026-12-17). Applied to each parameter:

| Case | Action |
|---|---|
| The UI computes the value (repositories, base branch, level, merge method, head commit, staging mode, context) | Remove the parameter. GrayMoon computes it the same way. |
| The UI shows a choice with a default | Keep it optional, with **the UI's default**. |
| The UI runs a step by default (CodeGraph index, push before PR, delete remote branches) | MCP runs it by default. |
| The UI asks the person (default-branch warning, branch exists, risky return) | MCP returns `ask_user` or an approval, never proceeds silently. |
| Protocol plumbing (`idempotencyKey`, `waitMs`, `cursor`, `limit`, `afterSequence`) | Hidden/advanced: documented, never needed. |

The answer to "does having all the parameters make sense" is **no**. About half of the parameters either let the AI choose something GrayMoon already knows, or default differently from the UI.

## Audit results

File references are under `src/GrayMoon.App/`. Tools are in `Services/Mcp/Tools/`.

### Parameters to remove (GrayMoon decides, as in the UI)

| Tool.parameter | Today | UI behavior |
|---|---|---|
| all: `workspaceId`, `contextId` | Required; the AI looks them up | Resolved from the working directory (`gm_workspace_get path`, `.graymoon/context.json`). Make `path` the identity and the ids optional. |
| `gm_pull_request_create.pullRequests[]` (repository list) | The AI lists the repositories | The UI computes the eligible ones (`Components/Pages/WorkspaceRepositories.PullRequests.cs:59-84`) |
| `gm_pull_request_create.baseBranch` | Default branch (`PullRequestCreateTool.cs:31,80`) | Parent branch (`Components/Modals/NewPullRequestTargetBranch.cs:31-51`); refuse when the parent is not published (decision 2 in the triage report) |
| `gm_git_evidence.baseBranch` | Default branch (`GitEvidenceTool.cs:68`) | Parent branch, as above |
| `gm_git_evidence.repositoryIds` (required) | The AI picks | UI commit targets (`Services/GitChanges/WorkspaceCommitMode.cs:42-52`) |
| `gm_git_evidence.mode`, `detail`, `maxFiles` | The AI picks | The UI picks the mode and sizes the budget (`WorkspaceCommitMode.cs:26-27`, `Services/Ai/WorkspaceAiGenerationOperations.cs:293-301`) |
| `gm_changes_commit.repositories[]` (required) | The AI lists | The UI commits every target repository (`WorkspaceCommitMode.cs:51-52`) |
| `gm_changes_commit.stageAll` | `false`, so an unstaged AI edit commits nothing | The UI uses the offered mode: All when nothing is staged (`WorkspaceCommitMode.cs:26-29`) |
| `gm_workspace_pull.repositoryIds` (required) | The AI picks | The UI picks repositories with incoming commits that policy allows (`Components/Pages/WorkspaceRepositories.CommitSync.cs:16-22`) |
| `gm_workspace_prepare.repositoryIds`, `commitMessage` | Exposed | No UI counterpart (`Components/Modals/PrepareWorkspaceModal.razor:156-160`) |
| `gm_workspace_update_push.maxLevel`, `gm_merge_plan.maxWaves` | The AI types a number | The UI's "Level Only" uses GrayMoon's `lowestLevelNeedingWork` (`WorkspaceRepositories.Update.cs:213`). Replace with `scope: all \| nextLevel`. |
| `gm_pull_request_merge.expectedHeadSha` (required) | The AI supplies a 40-character SHA | The UI uses the stored head (`WorkspaceRepositories.Merge.cs:482`). Make it optional, as an extra guard only. |
| `gm_pull_request_merge.method`, `gm_merge_plan.method` (required) | The AI picks | The repository's default merge method (`Components/Modals/MergePullRequestModal.razor:482`) |
| `gm_return_to_default*.contextId`, `branch` | Exposed; `contextId` exists only to be left out | No UI counterpart |
| `gm_operation_cancel.reason` | Optional | Nothing for the user |

### Defaults that differ from the UI

| Tool | MCP default | UI default | Impact |
|---|---|---|---|
| `gm_feature_create` (CodeGraph) | Not indexed (`WorkspaceMutationTools.cs:241`) | Indexed when the CLI is installed and the switch is not `false` (`Components/Features/CreateFeatureModal.razor:163-176,213`) | Every MCP Feature has no index (triage #6) |
| `gm_pull_request_create` push | Refuses `BranchNotPushed` (`PullRequestCreateTool.cs:86-87`) | "Push & Create" pushes first (`WorkspaceRepositories.PullRequests.cs:223-290`) | Two extra tool calls |
| `gm_pull_request_create` title and body | One per repository, required | One shared title, defaulting to `PullRequestTitleHelper.BuildDefaultTitle` (`Components/Modals/NewPullRequestModal.razor:446,767-771`) | The AI writes N titles |
| `gm_return_to_default.deleteRemoteBranches` | `false` (`ReturnToDefaultTools.cs:46`) | `true` (`Components/Pages/WorkspaceRepositories.Modals.cs:73,80`) | Remote branches pile up |
| `gm_feature_remove` (delete remote branches) | Never (`FeatureRemoveTools.cs:180`) | Ticked when remote Feature branches exist (`Components/Features/RemoveFeatureModal.razor:889-896`) | Remote branches left behind |
| `gm_changes_summary.refresh` | `false` (`ChangesSummaryTool.cs:75-78`) | The page reads live state | Stale counts right after the AI edits files |
| `gm_workspace_prepare` (push) | Never pushes (`WorkspacePrepareTool.cs:393`) | "Push changes" on (`PrepareWorkspaceModal.razor:159`) | Needs a decision: push only when the user asked (MCP rule) vs UI default |
| `gm_workspace_pull` (push after merge) | Never pushes | The UI's Pull pushes (`Services/Application/WorkspaceSyncOperations.cs:174-180`) | Same decision as Prepare |

Five of these are fixed now, in Phase 1 of the triage report (item 7): `deleteRemoteBranches` on Return to Default, remote branches on Feature remove, `stageAll`, and the default-branch warnings on commit and on Update.

### UI confirmations MCP skips

| Missing confirmation | UI | MCP today |
|---|---|---|
| Default-branch warning before a commit | `WorkspaceGitChanges.MultiRepo.cs:159-167` | `gm_changes_commit` commits to the default branch |
| Default-branch warning before Update | `WorkspaceRepositories.Update.cs:36-53` | `gm_workspace_update` commits silently (`gm_workspace_update_push` does check, `WorkspaceUpdateAndPushTool.cs:148-153`) |
| "Branch already exists" in Prepare | `PrepareWorkspaceModal.razor:256-268` | Checks it out silently and reports Succeeded (`WorkspacePrepareTool.cs:416`) |

Each should become `ask_user`.

### To confirm with a test before changing (PLAUSIBLE)

- `gm_push_*` builds its own repository set (`PushTools.cs:51,201`) instead of `GetPlanAsync`. It may push empty new branches the UI treats as "no work".
- A subset `gm_workspace_refresh` rewrites dependency levels (`WorkspaceMutationTools.cs:94`); the UI's subset sync does not (`WorkspaceRepositories.Sync.cs:21,27`).
- Whether `gm_changes_commit` refuses read-only and tag-pinned repositories, and whether `gm_workspace_pull` applies the Pull policy.

## Plan/execute pairs

The UI does each of these in one click. The pairs add a call and give the user nothing.

| Pair | Proposal |
|---|---|
| `gm_push_plan` / `gm_push_execute` | One `gm_push`. GrayMoon rechecks under the lock anyway (`PushTools.cs:198-200`). Optional `dryRun`. |
| `gm_return_to_default_plan` / `gm_return_to_default` | One call: return the safe repositories, then request approval for the risky ones and wait in the same call, as `gm_pull_request_merge` already does (`PullRequestMergeTool.cs:244-270`). |
| `gm_merge_plan` / `gm_merge_execute` | Execute already waits for the person (`MergeTools.cs:255-260`). The plan starts the run and returns its operation id. |
| `gm_feature_remove_plan` / `gm_feature_remove` | Same: one call, with the approval inside. |
| `gm_git_evidence` then commit or PR create | Keep the evidence read (the AI writes the text), but with no parameters to choose. |

## Proposed intent-level surface: 8 tools

The AI says what to do and writes the text. GrayMoon chooses the repositories, the order, the bases and the levels, and runs plan, approval and execute inside one operation.

| Tool | Replaces | Arguments the AI still gives |
|---|---|---|
| `gm_context` | workspace_list, workspace_get | `path` |
| `gm_status` | workspace_status, changes_summary, workspace_dependencies, git_evidence | `detail`: summary, changes, deps or evidence (`purpose`: commit or pr) |
| `gm_sync` | refresh, pull, restore | `action` |
| `gm_commit` | changes_commit | `message` |
| `gm_publish` | push_plan/execute, update, update_push, pull_request_create | `scope` (all or nextLevel), `pr` (bool), `title`, `body`, `draft` |
| `gm_merge` | merge_plan/execute, pull_request_merge | `scope` (all, nextLevel or one PR) |
| `gm_feature` | feature_create/repair/remove(_plan), return_to_default(_plan), workspace_prepare | `action`, `name` |
| `gm_operation` | operation_status/list/cancel | `operationId`, `action` |

`gm_publish` is one pipeline per level:

1. Update dependencies.
2. Commit.
3. Push.
4. Wait for packages.
5. Open or refresh the PR to the parent branch.

With `scope: nextLevel` it returns without waiting for the higher levels (see skill item #12 in `graymoon-agent-plugin-and-skills.md`).

Effects:

- About 28 tools become 8.
- The required arguments become text the AI writes, plus an intent.
- Most skill rules (order, bases, which repositories, approvals) become server code.
- The 7 skills can shrink to about 3.

## Open decisions

1. Push after Prepare and after Pull: follow the UI default (push), or keep the MCP rule "push only when the user asked"?
2. Migration: replace the 28 tools in one release, or ship the 8 next to the old ones for one release?
3. Keep a hidden `repositoryIds` filter on the intent tools for "just this repository", or drop it entirely?

## Tests to update

- `GrayMoon.App.Tests/Agents/Mcp*`: for example, the `McpPullRequestToolTests.cs:67` assertion that expects `main` as the base.
- The payload benchmark fixtures `Fixtures/Mcp/variant-a.json` and `variant-b.json`.
- The server instructions budget (`Services/Mcp/McpServerInstructions.cs`, under 800 characters).
