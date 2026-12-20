---
name: graymoon-merge
description: Merge or wrap up the pull requests of a GrayMoon Workspace or Feature under one person's approval. Use when the user wants a pull request merged, says "merge workspace PRs", "merge level 2", "wrap the workspace (up)" or "wrap the feature", or wants everything back on the default branch.
metadata:
  graymoon-bundle: "17"
---
# Merge and wrap up

GrayMoon merges one dependency level per wave, lowest first: Update and Push, green CI, merge, Return To Default. Basic Workspaces: one wave, no Update and Push. Never do these steps yourself.

- **"Wrap the workspace (up)" / "wrap the feature":** `gm_merge` with `wrap` true, for every repository, never only the Workspace repository. It opens the missing pull requests, merges all levels, ends on default and removes a finished Feature. Pass nothing else. When refused, stop and ask; never wrap part of it with single merges.
- **"Merge workspace PRs":** `gm_merge`; **one level:** `maxWaves` 1. Keep `returnToDefault` unless the user wants branches kept.
- **One pull request:** `gm_merge` with `repositoryId`; if awaiting, call again with the `approvalId`. `OutOfDependencyOrder`: ask the user.
- `method` only when the user named one. Show the receipt's plan and ask the user to authorize once in GrayMoon; the run waits. Follow it with `gm_operation`. `ChangedSinceReview`: call again, the person authorizes anew.
- A refusal or a stop (uncommitted changes, forbidden method, conflict): tell the user. Red CI: `gm_ci` says why.

Never merge with gh or the website; never ask again after a rejection.
