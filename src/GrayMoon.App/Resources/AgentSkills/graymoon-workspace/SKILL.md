---
name: graymoon-workspace
description: Find the GrayMoon Workspace and context you are in and read the state of all its repositories in one call. Use when a task touches repositories GrayMoon manages or when .graymoon/context.json exists.
metadata:
  graymoon-bundle: "10"
---
# Working in a GrayMoon Workspace

The main checkouts of a Workspace are one context; each Feature (a set of worktrees) is another. You decide what is needed; GrayMoon executes it.

- Get `workspaceId` and `contextId` from `gm_workspace_get` with `path` = your working directory. If it refuses, ask the user; never use another Workspace. Pass `contextId` on every change.
- `gm_workspace_status` is the first read: what needs attention, with branch, sync, changes and pull request, plus your permissions. Repeat it with `sinceRevision`, not per repository. It is stored state: `gm_workspace_refresh` fetches, `gm_changes_summary` with `refresh` re-reads local files. "unknown" is never clean.
- Across repositories use `gm_` tools. In one repository you may use git to read, and to commit when it is not `readOnly`.
- After a merge, return the main checkouts to default with `gm_return_to_default` (named repositories, `branch`, or all), never git checkout and branch -D: it deletes the old branch, also on the remote as the dialog does. Where commits could be lost get a person's approval with `gm_return_to_default_plan` and pass its `approvalId`. A Feature is removed instead.
- A refusal, a missing permission, a hold or `nextAction: ask_user` means a person decides. Stop and ask; never do the work another way.
