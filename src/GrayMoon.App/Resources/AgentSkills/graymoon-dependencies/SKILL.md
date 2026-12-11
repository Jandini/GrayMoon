---
name: graymoon-dependencies
description: Understand and update package dependencies between GrayMoon repositories in dependency order. Use for impact questions, version mismatches, or when the user asks to update dependencies.
metadata:
  graymoon-bundle: "1"
---
# Dependencies

Repositories are sorted into dependency levels: level 1 depends on nothing, a higher level depends on lower ones.

## Read first

- `gm_workspace_dependencies` with `workspaceId` and `contextId` gives levels, what a repository depends on, and what depends on it.
- `gm_workspace_status` shows repositories whose dependencies do not match.

## Update

`gm_workspace_update` updates the package versions consumers use, level by level, and commits each level. It needs commit access. It does not push. Package restore happens only when asked (`gm_workspace_restore`).

## Rules

- Do not edit version numbers in project files by hand when GrayMoon can update them.
- Do not publish or push just because a branch exists; publishing is a separate, explicit step (graymoon-publish).
- A read only or tag-pinned repository is never updated; it is reported as skipped.
