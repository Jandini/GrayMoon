---
name: graymoon-workspace
description: Find your GrayMoon Workspace and context and read all its repositories in one call. Use when a task touches repositories GrayMoon manages or .graymoon/context.json exists; there "workspace", "feature" and "workspace feature" mean GrayMoon's.
metadata:
  graymoon-bundle: "15"
---
# Working in a GrayMoon Workspace

The main checkouts of a Workspace are one context; each Feature (a set of worktrees) is another. "The workspace" means all its repositories, not only `workspaceRepository` (the one with `graymoon.json`). Keep notes in the context folder's `.graymoon/`, never in a repository: uncommitted files stop a merge.

- Get `workspaceId` and `contextId` from `gm_workspace_get` with `path` = your working directory. If it refuses, ask the user; never use another Workspace.
- `gm_workspace_status` is the first read; repeat it with `sinceRevision`. It is stored state: `gm_workspace_refresh` fetches, `gm_changes_summary` with `refresh` re-reads files. "unknown" is never clean.
- A request about a workspace or feature (status, commit, push, pull requests) is one `gm_` call for the context, not git per repository. In one repository git may read, and commit when not `readOnly`.
- After a merge, return the main checkouts with `gm_return_to_default`, never git checkout and branch -D. Where commits could be lost it asks a person and names an `approvalId`: call again with it and the same selection. A Feature is removed instead.
- A refusal, a missing permission, a hold or `nextAction: ask_user`: a person decides. Stop and ask; no workaround.
