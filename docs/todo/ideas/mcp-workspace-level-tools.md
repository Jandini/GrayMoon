# MCP: workspace-level tools

Status: superseded (2026-12-20) by the 11 tools in `docs/architecture/02-system-architecture.md`; the rule below still holds, except that an agent no longer commits with `git` itself (2026-12-23, `McpServerInstructions.Text`); the tool names are the old ones.

Earlier status: partly built. Built: seven tools are removed (see "Review of the other tools"), and the server instructions and skills state the rule below. `gm_pull_request_create` selects the repositories and, without a title and body, the pinned AI provider writes the text (2026-12-18), so "GrayMoon calls no AI CLI for an MCP client" below no longer holds. Not built: the rest of "Changes needed" 1 to 6 and the other changes proposed in the tool review.

## Rule

The MCP server is for GrayMoon's batch operations: when GrayMoon can do a job with one call, or far fewer, than the agent would need repository by repository, the agent calls GrayMoon.

| The user names | Who does the work |
|---|---|
| A workspace, a Feature, "all repositories", "workspace PR" | GrayMoon. One orchestrator call for the whole context. The agent does not pick repositories, order them or loop. |
| One repository, or a question `git` answers there (status, log, diff, show, blame) | The agent may use `git` in that folder to read. It never runs `git commit` or `git push` itself. |

The agent writes text (titles, descriptions, commit messages). GrayMoon collects the data for it, selects the repositories, and does the operation. GrayMoon calls no AI CLI for an MCP client.

"Workspace PR" means pull requests for the **entire workspace context**. It does not mean the pull request of the *workspace repository* (the root repository that holds `graymoon.json`). That one is meant only when the user says "workspace repository".

## Commit in a single repository

The agent commits through `gm_changes_commit`, in one repository too; it refuses a read only repository. GrayMoon cannot stop a plain `git commit`, so not running one is an instruction to the agent, not protection. Until 2026-12-23 the agent was allowed to run it after checking `readOnly`.

## Uncommitted changes

The agent informs the user; it does not commit, stage or stop because of them. The calls that collect data for a commit message or a PR text already look at the repositories, so they return this and no extra call is needed.

## Create workspace PR

"Create workspace PR" and "Create PR for entire workspace" are two calls:

1. `gm_git_evidence` with `purpose: pull_request` and **no** `repositoryIds`.
2. `gm_pull_request_create` with **one** `title` and `body`, the `planId` from step 1, and **no** repository list.

No status call, no repository list and no per-repository texts. This matches New Pull Request in the UI, which uses one title and description for every repository.

### Step 1: GrayMoon returns a plan and the evidence

GrayMoon selects the repositories with the same rules as the UI (`OpenPullRequestDialogCoreAsync`):

- The repository policy allows a pull request.
- It is on a branch that is not the default branch.
- It has commits ahead of the base.
- It has no open pull request, here or in the fork's parent.
- Its remote is GitHub.

The answer holds:

- `planId`: identifies the selected repositories, their heads and their bases.
- `repositories`: name, head, base, commit subjects, changed files.
- `excluded`: name and reason (nothing ahead, already open, read only, on a tag, on the default branch).
- `unpushed`: selected repositories whose branch is not on the remote or has outgoing commits.
- `uncommitted`: repositories with staged, changed or conflicted files, with counts. These changes are not part of the pull request; the agent says so.
- `suggestedTitle`: from the branch name (`PullRequestTitleHelper.BuildDefaultTitle`).

The size budget is for the **whole answer**, shared across repositories. Today's budget is per repository: three repositories at `detail: standard` produced 49 KB, too large for the client to take inline.

### Step 2: GrayMoon creates them all

- GrayMoon creates one pull request per selected repository, all with the given title and body.
- It refuses when the plan changed since step 1; the agent runs step 1 again.
- A repository that already has an open pull request is skipped, so a retry is safe.
- The receipt lists every repository with its URL or error.

### Unpushed branches

A request for a PR is not a request to push. When `unpushed` is not empty, the agent asks, and on yes passes `pushFirst: true`. GrayMoon then pushes in dependency order and creates the pull requests in the same operation, as "Push & Create" does in the UI.

### Explicit repositories

"Create a PR for GrayMoon and GrayMoon.Desktop" passes `repositoryIds` in step 1. Per-repository `pullRequests[]` stays for the case where the user wants different texts.

## Changes needed

| # | Change | Today |
|---|---|---|
| 1 | `gm_git_evidence`: `repositoryIds` optional for `pull_request`; return `planId`, `excluded`, `unpushed`, `uncommitted`, `suggestedTitle` | Required, at most 20 |
| 2 | Evidence skips repositories with nothing to describe and lists them | One repository without commits refuses the whole call |
| 3 | Evidence size budget for the whole answer | Per repository |
| 4 | `gm_pull_request_create`: accept `planId` + one `title`/`body` + `draft`, `reviewers`, `pushFirst` | Needs one item with a title per repository; no reviewers, no push |
| 5 | Move the eligibility rules out of the Razor page into one application service that the UI and MCP both call | Rules live in `WorkspaceRepositories.PullRequests.cs`; the MCP tool checks only branch, upstream and base |
| 6 | Base branch in a Feature: the Feature's parent branch, else the default (`NewPullRequestTargetBranch.ResolveInitialBase`) | MCP always uses the default branch, so it can differ from the UI |
| 7 | Done: server instructions and skills state the rule. | Built |

Each change needs a test. The one for this flow: a context with three repositories ahead, one with nothing ahead and one read-only; one evidence call and one create call open exactly three pull requests with the same title.

## Review of the other tools

There were 35 tools; 28 remain. "Whole context" means the call works without naming repositories.

| Tools | Today | Proposal |
|---|---|---|
| `gm_workspace_update`, `_update_push`, `_prepare`, `_refresh`, `_restore`; `gm_return_to_default(_plan)`; `gm_push_plan`/`_execute`; `gm_merge_plan`/`_execute`; `gm_feature_create`/`_repair`/`_remove(_plan)` | Whole context already | Keep |
| `gm_workspace_pull` | `repositoryIds` required | Make optional: omit = every repository that is behind |
| `gm_changes_commit` | One item per repository | Accept one `message` and no list = every repository with staged changes (`stageAll` only on request) |
| `gm_changes_stage`, `_unstage` | One item per repository | Removed: not batch work. One repository: `git add`. Workspace: commit with `stageAll` |
| `gm_git_evidence` | `repositoryIds` required | Optional for both purposes |
| `gm_pull_request_create` | One item per repository | As above |
| `gm_pull_request_merge` | One pull request | Not batch work, but keep: it holds the person's approval. "Merge the workspace PRs" uses `gm_merge_plan` |
| `gm_pull_request_list` | Stored pull requests | Removed: `gm_workspace_status` returns number and state, and the URL in the detail read |
| `gm_workspace_status` | Commits ahead of the default branch appear only in the detail read (`repositoryIds`) | Add `aheadDefault` to the summary, so "what needs a PR" is one call |
| `gm_workspace_get` | Contexts and profile | Keep for now; could merge into `gm_workspace_status` |
| `gm_changes_summary` | Whole context | Keep |
| `gm_workspace_list`, `gm_workspace_dependencies` | GrayMoon knowledge `git` does not have | Keep |
| `gm_repository_search`, `_add` | Adding repositories to a workspace | Removed |
| `gm_operation_status`/`_list`/`_cancel` | Follow and recover operations | Keep |
| `gm_documents_search`, `_read` | Markdown catalog | Removed: not batch work |

Removed: documents (2), stage, unstage, pull request list, repository search and add.

## Decided

- An agent never runs `git commit` itself, in a single repository either (2026-12-23; before, it was allowed outside read only repositories).
- Uncommitted changes are reported to the user, nothing more.
- The tools that are not needed are removed, not switched off.

## Open decisions

- **Unpushed branches.** Ask first (proposed), or treat "create PR" as permission to push.
