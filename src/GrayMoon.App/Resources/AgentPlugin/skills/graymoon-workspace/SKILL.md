---
name: graymoon-workspace
description: Find your GrayMoon Workspace and context and read all its repositories and their dependency levels in one call. Use when a task touches repositories GrayMoon manages or .graymoon/context.json exists; there "workspace", "feature" and "workspace feature" mean GrayMoon's.
metadata:
  graymoon-bundle: "18"
---
# Working in a GrayMoon Workspace

The main checkouts are one context; each Feature (a set of worktrees) is another. "The workspace" means all its repositories, not only `workspaceRepository` (the one with `graymoon.json`). Keep notes in the context folder's `.graymoon/`, never in a repository: uncommitted files stop a merge.

- Start: `gm_workspace_status` with `path` = your working directory gives the ids and what needs attention. If it refuses, ask the user; never use another Workspace.
- Later: the ids and `sinceRevision`. It is stored state: `refresh: true` re-reads local files, `gm_workspace_refresh` fetches (`pull: true` also pulls). "unknown" is never clean.
- `view: dependencies` gives the levels, and with `repositoryIds` what each affects.
- A request about a workspace or feature is one `gm_` call for the context, not git per repository. In one repository git may read, and commit when not `readOnly`.
- After a merge, `gm_return_to_default`, never git checkout and branch -D. When it names an `approvalId`, call again with it and the same selection.
- A refusal, a missing permission, a hold or `nextAction: ask_user`: stop and ask; no workaround.
