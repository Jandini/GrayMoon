---
name: graymoon-feature
description: Create, repair or remove a GrayMoon Feature (a set of worktrees for one branch) safely. Use when the user wants a new Feature, a broken Feature fixed, or a finished Feature removed.
metadata:
  graymoon-bundle: "1"
---
# GrayMoon Features

A Feature is a branch checked out as worktrees of the Workspace's repositories, in its own folder, with its own context id.

## Create

Call `gm_feature_create` with `workspaceId`, the Feature `name` and the repositories it needs. Read only repositories are added as snapshots and are never changed. When the operation settles, read the new context id from the receipt or `gm_feature_list`. To work in it, the user opens that folder; you cannot move a client's working folder yourself.

## Repair

`gm_feature_repair` with `workspaceId` and `contextId` restores missing worktrees. Check `gm_feature_list` first; repair only what it reports as needing it.

## Remove (needs a person)

1. `gm_feature_remove_plan` with `workspaceId` and `contextId`. It shows per repository what would be lost: uncommitted changes, unpushed commits, locked worktrees.
2. Show the user the risks in plain words. The plan is a request for approval: the person approves it on GrayMoon's AI Operations page.
3. When the user says it is approved, call `gm_feature_remove` with the same `approvalId`. If anything changed since the review, nothing is removed and you get `ChangedSinceReview`: make a new plan.

GrayMoon never discards changes, force deletes branches or unlocks worktrees for an agent. A repository that is not safe to remove is kept with its reason. Never delete Feature folders or branches with Git or the shell instead.

## Rules

- Never remove the Workspace context.
- One request per Feature at a time; check `gm_operation_status` before starting another.
