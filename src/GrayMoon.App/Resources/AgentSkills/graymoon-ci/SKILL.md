---
name: graymoon-ci
description: Check CI for the repositories of a GrayMoon Workspace or Feature in one call and find out why a build failed. Use after a push, or when the user asks whether CI, the build or the pipeline is green, or why it is red.
metadata:
  graymoon-bundle: "17"
---
# CI results

`gm_ci` reads CI for every repository of the context in one call. It works with whatever CI system the Workspace uses; never poll with gh or open the CI website.

1. Call `gm_ci` after a push, for the whole context; `repositoryIds` only for repositories the user named.
2. `wait: true` waits for running CI for a short time and returns at the first failure. While something is still pending, call it again. Not needed inside a merge: `gm_merge` waits for CI itself.
3. A failure names its job, step and the log lines that say why. Fix the lowest dependency level first: its failure often causes the ones above it. Commit and publish the fix, then check again.
4. Only `passed` is green. `not_pushed` means CI never saw the commit, `unknown` means nobody answered, `none` means there is no CI for it. Say so; never report them as green.

GrayMoon cannot start, rerun or cancel CI: ask the user.
