---
name: graymoon-merge
description: Merge the pull requests of a GrayMoon Workspace or Feature, all dependency levels or the next one, under one person's approval. Use when the user wants a pull request merged, says "merge workspace PRs" or "merge level 2", or wants everything on the default branch.
metadata:
  graymoon-bundle: "10"
---
# Merge Workspace and Merge Feature

GrayMoon merges one dependency level per wave, lowest first: Update and Push of that level only (it waits for the merged producers' packages), wait until CI is green, try each merge, then in the Workspace return the level to default (Return To Default, remote branches of merged pull requests deleted). Never do these steps yourself.

- **"Merge workspace PRs":** `gm_merge_plan`, show the user its waves and ask them to authorize once in GrayMoon. Call `gm_merge_execute` with the `authorizationId` right away, without waiting for the user: the run waits for the decision, then asks nothing more. Follow it with `gm_operation_status` until it settles.
- **One level ("merge level 2"):** the same with `maxWaves` 1.
- Leave `returnToDefault` out (true) unless the user wants branches kept; then `maxWaves` 1.
- The run stops on red CI, a conflict, a merge GitHub refuses (such as a review that cannot be overridden) or an unsafe return. Tell the user.
- **One pull request:** `gm_pull_request_merge`; if awaiting, call again with the `approvalId`.
- Each repository with branch commits needs an open pull request first (`gm_pull_request_create`).

Never merge with gh or the website; never ask again after a rejection.
