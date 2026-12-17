---
name: graymoon-workspace
description: Find your GrayMoon Workspace and context and read all its repositories in one call. Use when a task touches repositories GrayMoon manages or .graymoon/context.json exists; there "workspace", "feature" and "workspace feature" mean GrayMoon's.
metadata:
  graymoon-bundle: "14"
---
# Working in a GrayMoon Workspace

The main checkouts of a Workspace are one context; each Feature (a set of worktrees) is another.

- Get `workspaceId` and `contextId` from `gm_workspace_get` with `path` = your working directory. If it refuses, ask the user; never use another Workspace. Pass `contextId` on every change.
- `gm_workspace_status` is the first read: attention, branch, sync, changes, pull request, permissions. Repeat it with `sinceRevision`, not per repository. It is stored state: `gm_workspace_refresh` fetches, `gm_changes_summary` with `refresh` re-reads files. "unknown" is never clean.
- A "workspace" or "feature" request (status, commit, push, pull requests) is one `gm_` call for the context, not git per repository. In one repository git may read, and commit when not `readOnly`.
- After a merge, return the main checkouts to default with `gm_return_to_default` (named repositories, `branch`, or all), never git checkout and branch -D; it deletes the old branch, also on the remote. Where commits could be lost get a person's approval with `gm_return_to_default_plan` and pass its `approvalId`. A Feature is removed instead.
- A refusal, a missing permission, a hold or `nextAction: ask_user` means a person decides. Stop and ask; no workaround.
