---
name: graymoon-feature
description: Create a GrayMoon Feature (a set of worktrees on one branch) and work in it. Use when the user wants a new Feature, or asks to repair or remove one; in a GrayMoon Workspace "feature" or "workspace feature" means this.
metadata:
  graymoon-bundle: "18"
---
# Features

A Feature is a worktree of every repository on a branch named after it, in its own folder, with its own `contextId`.

- **Create:** `gm_feature_create` with `workspaceId` and a name. The receipt names the new `contextId`; use it for every later call. Work in the Feature's folder, not the main checkouts. `gm_workspace_status` with `view: contexts` lists the Features.
- **Finish:** when its work is to be merged, use the graymoon-merge skill: the approval of the merge or wrap also removes the Feature when nothing can be lost.
- **Repair or remove:** a person does this in GrayMoon (the Feature's menu). There is no tool for it: when the state is `needs_repair`, or the user wants a Feature removed without a merge, tell them.

Never use `git worktree` or delete Feature folders yourself: GrayMoon tracks them. A change without `contextId` is refused once a Workspace has Features, so always name the context.
