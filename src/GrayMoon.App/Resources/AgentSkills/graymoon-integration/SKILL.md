---
name: graymoon-integration
description: Merge the pull requests of a GrayMoon Feature or of the main checkouts, one at a time or all in dependency order, under a person's approval. Use when the user wants a pull request merged or everything integrated back to the default branch.
metadata:
  graymoon-bundle: "4"
---
# Merging and integration

Merging always needs a person's approval in GrayMoon, and the permission to ask for it. Calls wait for the decision; when one answers pending, call it again instead of stopping.

- **One pull request:** `gm_pull_request_merge` requests the approval, waits and merges. Still awaiting: tell the user and call again with the same arguments and the `approvalId`. It merges only at the head that was approved.
- **All of them:** `gm_integration_plan` sorts the pull requests into dependency waves and requests one authorization. Tell the user, then `gm_integration_execute` waits for it and merges each wave, then updates and pushes the dependents before the next. Follow it with `gm_operation_status`. In the main checkouts, merged repositories return to the default branch after their wave, and at the end so does the rest of the branch; a Feature is removed afterwards instead.
- Every repository with commits on the branch needs an open pull request first (`gm_pull_request_create`); otherwise the plan refuses with `NeedsPullRequest`, or the run stops.

Do not merge with gh or the provider's website, do not merge or return to default wave by wave yourself, and never ask again for an approval a person rejected.
