---
name: graymoon-feature
description: Create, repair or remove a GrayMoon Feature (a set of worktrees on one branch). Use when the user wants a new Feature, a broken Feature fixed, or a finished Feature removed; in a GrayMoon Workspace "feature" or "workspace feature" means this.
metadata:
  graymoon-bundle: "14"
---
# Features

A Feature is a worktree of every repository on a branch named after it, in its own folder, with its own `contextId`.

- **Create:** `gm_feature_create` with `workspaceId` and a name. The receipt names the new `contextId`; use it for every later call. Work in the Feature's folder, not the main checkouts.
- **Repair:** when `gm_workspace_get` with `includeContexts` shows `needs_repair`, call `gm_feature_repair`. It only recreates missing worktrees; do not create the Feature again or prepare a branch instead.
- **Remove:** `gm_feature_remove_plan` shows what would be lost (uncommitted or unpushed work). Show it to the user. Tell them to approve it in GrayMoon, then call `gm_feature_remove` with the `approvalId`: it waits for the decision. On `ApprovalPending` call it again. An approval covers what was reviewed: when the Feature changed since, plan again. Pushed Feature branches are deleted on the remote too, as the Remove dialog does; the approval covers that.

Never use `git worktree` or delete Feature folders yourself: GrayMoon tracks them. A change without `contextId` is refused once a Workspace has Features, so always name the context.
