# gm_merge does not see a pull request that was just opened

Status: open, found 2026-12-23. The cause is not confirmed.

## What happened

1. `gm_pull_request_create` opened GrayMoon pull request 659.
2. `gm_merge`, called right after it, refused with `NeedsPullRequest`.
3. After a refresh of the repository, the next `gm_merge` was blocked with `ChangedSinceReview` ("pull request 659 -> none").
4. Planning again worked.

Nothing wrong was merged. An unattended agent, however, gets two different refusals for a pull request that is open.

## What the code does

- `gm_merge` plans from the stored pull request of the context (`MergeSteps.LoadAsync`), not from GitHub. `MergeTools.ProposeAsync` refuses with `NeedsPullRequest` when the plan has a repository in that state.
- After a person's approval the plan is made again and compared line by line with the approved one (`McpMerge.Differences`). "659 -> none" means that the first plan had the pull request and the second one did not.

## To find out

Why the stored pull request was missing after the create, and what removed it between the two plans. One place to look, not a conclusion: a refresh that finds no pull request for the branch clears the stored one, and `WorkspacePullRequestService.RefreshContextPullRequestsAsync` looks only by branch, without the known number. If GitHub's list by branch does not show a new pull request at once, such a refresh would remove it. Compare the App log of 2026-12-23 from 09:16 UTC, then write a failing test.
