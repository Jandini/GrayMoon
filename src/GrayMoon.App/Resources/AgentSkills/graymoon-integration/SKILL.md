---
name: graymoon-integration
description: Merge the pull requests of a GrayMoon Feature or of the main checkouts, all dependency levels or only the next one, under a person's approval. Use when the user wants a pull request merged, says "merge workspace PRs" or "merge level 2", or wants everything on the default branch.
metadata:
  graymoon-bundle: "6"
---
# Merging and integration

A default branch may depend only on default-branch packages, so GrayMoon merges one dependency level per wave, lowest first. Each wave: Update and Push of that level only (pins move to the merged producers' default-branch versions; the push waits for those packages), wait for checks, merge each pull request, return the merged main checkouts to default. Never run these steps yourself.

- **"Merge workspace PRs":** `gm_integration_plan`, show the user its waves, then `gm_integration_execute` with the `authorizationId`: it waits for the decision. Follow it with `gm_operation_status`; waits take minutes.
- **One level ("merge level 2"):** the same with `maxWaves` 1. A wave is always the lowest level still open; merged levels are skipped.
- The run stops when a level cannot be updated, pushed or merged cleanly. Tell the user why.
- **One pull request:** `gm_pull_request_merge` asks, waits and merges at the approved head; still awaiting, call again with the `approvalId`. It updates and returns nothing.
- Each repository with branch commits needs an open pull request first (`gm_pull_request_create`), else the plan refuses.

Never merge with gh or the website; never ask again after a rejection.
