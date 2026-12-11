---
name: graymoon-publish
description: Push GrayMoon repositories in dependency order, prepare a Workspace for a new branch, and open pull requests. Use only when the user asks to push, publish, prepare a branch or open a pull request.
metadata:
  graymoon-bundle: "1"
---
# Push, prepare and pull requests

## Push exactly a reviewed plan

1. `gm_push_plan` with `workspaceId` and `contextId` lists what would be pushed, in which level order, and the plan's id.
2. Show it to the user.
3. `gm_push_execute` with that plan. If anything changed since the plan, nothing is pushed: make a new plan.

GrayMoon pushes level by level and waits for packages between levels. If it cannot verify packages, it does not push; a person can run Push in GrayMoon. Never push these repositories with `git push`.

## Prepare a Workspace

`gm_workspace_prepare` fetches, then creates one branch across the chosen repositories and can update dependencies. It never pushes.

## Pull requests

- `gm_pull_request_list` shows open pull requests of the context.
- `gm_pull_request_create` opens one from a pushed branch. Write the title and description from `gm_git_evidence`.
- Merging needs a person (see graymoon-integration).

## Long operations

A mutation returns a receipt with an `operationId`. Follow it with `gm_operation_status`; do not start the same work again while it runs.
