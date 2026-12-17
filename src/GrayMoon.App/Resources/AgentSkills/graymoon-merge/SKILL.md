---
name: graymoon-merge
description: Merge or wrap up the pull requests of a GrayMoon Workspace or Feature under one person's approval. Use when the user wants a pull request merged, says "merge workspace PRs", "merge level 2", "wrap the workspace (up)" or "wrap the feature", or wants everything back on the default branch.
metadata:
  graymoon-bundle: "14"
---
# Merge and wrap up

GrayMoon merges one dependency level per wave, lowest first: Update and Push of that level (waits for the merged packages), green CI, merge, then in the Workspace Return To Default (merged remote branches deleted). Never do these steps yourself.

- **"Wrap the workspace (up)" / "wrap the feature":** `gm_merge_plan` with `wrap` true and `method`. GrayMoon opens the missing pull requests (text by its pinned AI provider), merges every level, and ends on default; a Feature's main checkouts are pulled and updated, then the Feature is removed when safe. Pass nothing else.
- **"Merge workspace PRs":** `gm_merge_plan`; **one level:** `maxWaves` 1. Keep `returnToDefault` (true) unless the user wants branches kept.
- Show the steps, ask the user to authorize once in GrayMoon, and call `gm_merge_execute` with the `authorizationId` at once: the run waits for the decision. Follow with `gm_operation_status`.
- A refusal (uncommitted changes, no AI provider, a main checkout off its base) or a stop (red CI, conflict, refused merge): tell the user.
- **One pull request:** `gm_pull_request_merge`; if awaiting, call again with the `approvalId`.

Never merge with gh or the website; never ask again after a rejection.