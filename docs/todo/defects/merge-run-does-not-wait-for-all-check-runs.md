# A merge run can merge while a check of the pull request is still running

Status: open, found 2026-12-23. What happened is confirmed; the cause is PLAUSIBLE, read in the code only. It is confirmed with a failing test before it is fixed.

## What happened

GrayMoon pull request 659 was merged at 09:19:58 UTC on 2026-12-23 while its `test` job was still running. Each job of `test.yml` runs twice for a commit of a pull request, once for the push and once for the pull request. Only the pull request's `test` job runs the tests marked `Long`.

| `test` job of commit `69cead5f` | Started (UTC) | Finished (UTC) | Result |
|---|---|---|---|
| Push | 09:16:04 | 09:19:03 | passed |
| Pull request | 09:16:25 | 09:20:39 | passed |

The job passed 41 seconds after the merge, so nothing broke. Had it failed, the merge would have been done already.

## Plausible cause

GrayMoon took the finished push job as the answer for `test`.

`GitHubPullRequestMergeService.SummarizeChecks` (lines 387-431) keeps one check run per name, the last one ordered by `CompletedAt ?? StartedAt`. A running job has no completion time, so its start time is compared with the completion time of the other one. The push job (finished 09:19:03) comes after the pull request job (started 09:16:25), so the running job is dropped and the name counts as passed. The times above fit this reading. No test has shown it yet.

## Also to check

- The summary does not read which checks the branch protection requires.
- `WorkspaceMergeOperations.PollAsync` (lines 820-822) treats `NoChecks` and `NotGated` as ready to merge.
- `MergeSteps.WithoutCheckRun` decides what a commit without any check run means. It answers `NoChecks` when no push or pull request has started a workflow on the branch. On a new branch whose workflows GitHub has not reported yet, that could be read as "this branch has no CI". This is a second, separate race and is only plausible too.

## Next step

A test with two check runs of the same name, one finished and one that started before that finish and is still running: the summary must be pending. A second test for a new branch whose checks are not reported yet.
