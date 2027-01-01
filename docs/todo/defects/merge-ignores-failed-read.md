# Merge, wrap and pull request reads ignore a failed read

Status: open, PLAUSIBLE: found by reading while building the stored failed reads of Git Changes, not reproduced. Written 2027-01-01. It existed before that work.

## What is wrong

When `git status` fails for a repository, the status row keeps its last good counts and gets an error (`LastErrorCode`). A first read that fails leaves a row with 0 files. These places read the counts and not the error:

- `MergeSteps.LoadAsync` (`Services/Merging/MergeSteps.cs:157-159`) adds the three counts. `WorkspaceMergeOperations` uses the sum in the wrap plan (line 71), for the main checkout (line 156) and for the return to the default branch (line 256).
- `WorkspacePullRequestService` (`Services/Workspaces/WorkspacePullRequestService.cs:567-572`) answers `IsKnown: true` with the counts, also when the read failed or no row exists.

So a repository that could not be read plans as "nothing uncommitted". A wrap then pushes and merges without the files that nobody read. Nothing is deleted by it: the files stay in the folder.

Before failed reads were stored, the same happened without a sign in the database. Now the fact is there and only these readers miss it.

## Fix

A row with an error is not known. Carry that fact beside the count, refuse the plan, and name the repository and the reason, as the plan does for uncommitted files. `LocalGitState` answers `IsKnown: false`. Decide what a repository without a row means: never read is not "nothing uncommitted" either. A repository without a checkout stays out (`RepositoryCheckout.IsMissing`).

## Tests

A wrap plan with a repository whose last read failed, with 0 files stored, is refused and names it. The same for a merge, for the return to the default branch and for the pull request read. The next good read lets the plan through.
