---
name: graymoon-integration
description: Merge the pull requests of a GrayMoon Feature or of the main checkouts, one at a time or all in dependency order, under a person's approval. Use when the user wants a pull request merged or everything integrated back to the default branch.
metadata:
  graymoon-bundle: "3"
---
# Merging and integration

Merging always needs a person's approval in GrayMoon, and the permission to ask for it.

- **One pull request:** `gm_pull_request_merge` without `approvalId` requests approval and changes nothing. Tell the user to approve it in GrayMoon, then call again with the same arguments and the `approvalId`. It merges only at the head that was approved.
- **All of them:** `gm_integration_plan` sorts the pull requests into dependency waves and requests one authorization. After the user authorized it, `gm_integration_execute` merges each wave, then updates and pushes the dependents before the next. Follow the receipt with `gm_operation_status`. In the main checkouts, merged repositories return to the default branch after their wave, and at the end so does the rest of the branch; a Feature is removed afterwards instead.
- Every repository with commits on the branch needs an open pull request first (`gm_pull_request_create`); otherwise the plan refuses with `NeedsPullRequest`, or the run stops.

Do not merge with gh or the provider's website on the user's behalf, do not merge or return to default wave by wave yourself, and never ask again for an approval a person rejected.
