# A merge run could take a new branch for one without CI

Status: open, found 2026-12-23. PLAUSIBLE: the code path is confirmed, that GitHub ever answers this way is not.

## What could happen

A merge run waits for the checks of a pull request's head commit. A workflow run that GitHub lists for the commit counts even before its jobs are listed (`GitHubPullRequestMergeService.CountedRuns`), so the case that is left is the one where GitHub lists **neither a check run nor a workflow run** for the commit.

Then `MergeSteps.WithoutCheckRun` decides between "its CI has not started" (wait) and "this branch has no CI" (merge now, `MergeChecksState.NoChecks`; `WorkspaceMergeOperations.PollAsync` treats it as ready). It decides from the workflow runs GitHub lists for the branch (`GitHubActionsService.GetWorkflowStatusesForBranchAsync`). Only a run started by a push or a pull request means that CI is coming, and a new branch has none until GitHub lists the first one. The pull request would then merge without waiting. When the repository has active workflows, an empty answer is read again twice, 0.4 s and 0.8 s later. That is the only protection.

`MergeTests` holds the answer for a workflow without a run (`NoChecks`), which is right for a branch that really has no CI.

## Known limit

Which pull request a check run belongs to is not read. Two pull requests from the same branch into different bases have the same head commit, workflow, event and branch, so only the newest of their runs counts, for both of them. Nothing is planned for it.

## What is not known

- Whether GitHub leaves that gap once the pull request exists and its mergeability is computed. The run waits for both before it reads the checks.
- What should tell "no CI" from "not listed yet". The repository's active workflows are known, but not which of them start on a push or a pull request; `GitHubActionsService` reads the workflow files only for `workflow_dispatch`.

## Next step

Record what GitHub lists in the first seconds after the push of a new branch and the opening of its pull request. If the gap is real, decide what a merge run waits for in a repository that has active workflows and no run on the branch.
