---
name: graymoon-merge
description: Merge or wrap up the pull requests of a GrayMoon Workspace or Feature under one person's approval. Use when the user wants a pull request merged, says "merge workspace PRs", "merge the feature", "merge level 2", "wrap the workspace (up)" or "wrap the feature", or wants everything back on the default branch.
metadata:
  graymoon-bundle: "18"
---
# Merge and wrap up

GrayMoon merges one dependency level per wave, lowest first: Update and Push, green CI, merge, Return To Default. Basic Workspaces: one wave, no Update and Push.

- **"Wrap the workspace (up)" / "wrap the feature":** `gm_merge` with `wrap` true, for every repository, never only the Workspace repository. It opens missing pull requests and merges all. Pass nothing else. When refused, stop and ask; never wrap part of it with single merges.
- **"Merge workspace PRs" / "merge the feature":** `gm_merge`; **one level:** `maxWaves` 1. `returnToDefault` false only to keep branches.
- **A fully merged Feature** is removed under the same approval if nothing can be lost. Say so when you ask; then work in the main checkouts.
- **One named pull request:** `gm_merge` with `repositoryId`; if awaiting, call again with the `approvalId`. `OutOfDependencyOrder`: ask the user.
- `method` only when the user named one. Show the plan; the user authorizes once in GrayMoon. Follow with `gm_operation`. `ChangedSinceReview`: call again.
- A refusal or a stop: tell the user. Red CI: `gm_ci` says why.

Never do these steps yourself, with gh or on the website; never ask again after a rejection.
