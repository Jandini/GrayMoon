---
name: graymoon-workspace
description: Find the GrayMoon Workspace and context you are in and read the state of all its repositories in one call. Use when a task touches repositories GrayMoon manages or when .graymoon/context.json exists.
metadata:
  graymoon-bundle: "2"
---
# Working in a GrayMoon Workspace

GrayMoon runs Git across the repositories of a Workspace. The main checkouts are one context; each Feature (a set of worktrees) is another. You decide what is needed; GrayMoon executes it.

- Take `workspaceId` and `contextId` from `.graymoon/context.json` in the folder you work in. Without it: `gm_workspace_list`, then `gm_feature_list`. Pass `contextId` on every change.
- `gm_workspace_status` is the first read: every repository's branch, sync, changes and pull request, plus your permissions. It is stored state: `gm_workspace_refresh` fetches, `gm_changes_summary` with `refresh` re-reads local files. "unknown" is never clean.
- Use `gm_` tools, not git or gh, for status, staging, commits, branches, pushes and pull requests. Edit, build and test with your own tools.
- After a merge, return the main checkouts to the default branch with `gm_return_to_default` (named repositories, `branch`, or all), never git checkout and branch -D: it deletes the old local branch. Where commits could be lost it returns nothing until `gm_return_to_default_plan` got a person's approval; pass that `approvalId`. A Feature is removed instead.
- A refusal, a missing permission, a hold or `nextAction: ask_user` means a person decides. Stop and ask; never do the work another way.
