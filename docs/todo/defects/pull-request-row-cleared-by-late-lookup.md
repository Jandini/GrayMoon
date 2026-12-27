# A lookup without a pull request can still clear one that is open

Status: open, found 2026-12-23 by reading the code. PLAUSIBLE: none of the cases was seen or reproduced. The confirmed one (a page poll wrote its remembered answer over a pull request opened since) is fixed.

All three are in `WorkspacePullRequestService.RefreshContextPullRequestsAsync`, which writes what GitHub just answered into the Feature's row:

1. **A lookup that was already running.** The Repositories page asks GitHub before a pull request is opened and gets "none" after the create stored it. The answer is written, because nothing compares when the lookup started with when the row was stored.
2. **A list that lags.** GitHub's list by branch may not have a pull request yet that was opened a moment ago. The forced refresh after the create, or the next poll, then clears the row or stores none.
3. **No known number.** The Feature path passes no stored number to `FindBranchPullRequestsAsync`; the Workspace path (`RefreshPullRequestsAsync`) does, so there an empty list is followed by a read by number. The missing number is what lets case 2 clear a row in a Feature. It also means that a merged pull request whose head branch GitHub deleted is not found again by number.

The effect is the one of the fixed defect: the badge goes, and a merge right after is refused with `NeedsPullRequest` or `ChangedSinceReview` until the next lookup, up to 60 seconds later. Nothing wrong is merged.

## Next step

A test per case with a provider that answers late or with an empty list. Then decide the rule for 1 (a lookup does not overwrite a row stored after it started), and pass the stored number for 2 and 3, as the Workspace path does. A stored number belongs to a branch: after a branch change it must not be used.
