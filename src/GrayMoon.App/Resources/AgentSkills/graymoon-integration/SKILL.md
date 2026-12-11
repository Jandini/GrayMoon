---
name: graymoon-integration
description: Merge pull requests of a GrayMoon Feature, one at a time or wave by wave in dependency order, under a person's approval. Use when the user wants a pull request merged or a Feature's pull requests integrated.
metadata:
  graymoon-bundle: "1"
---
# Merging and integration (needs a person)

## One pull request

1. `gm_pull_request_merge` with `workspaceId`, `repositoryId`, `pullRequestNumber`, the full `expectedHeadSha` and `method`, without `approvalId`. It requests an approval and returns its `approvalId`.
2. Tell the user what will be merged; they approve on GrayMoon's AI Operations page.
3. Call `gm_pull_request_merge` again with the same arguments and the `approvalId`. The merge happens once, only at that head.

## A Feature's pull requests

1. `gm_integration_plan` with `workspaceId`, the Feature's `contextId` and `method` lists the pull requests in dependency waves and requests one integration authorization.
2. The user approves it on AI Operations. It allows one run for a limited time and can be revoked.
3. `gm_integration_execute` with the `authorizationId` runs it: each wave is merged only when the head is the pushed head and the provider reports it ready, then GrayMoon refreshes, updates the dependents and pushes them before the next wave.
4. Follow it with `gm_operation_status`. A merge whose reply was lost is reported `Unknown` and is never sent again: check the provider and tell the user.

## Rules

- Integration works in a Feature only, never in the Workspace context.
- Never merge with the provider's CLI or web API, or with Git, instead.
- Cleanup after a merge (deleting branches or the Feature) is a separate request; see graymoon-feature.
