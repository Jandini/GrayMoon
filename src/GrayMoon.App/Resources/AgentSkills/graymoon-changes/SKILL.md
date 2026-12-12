---
name: graymoon-changes
description: Review, stage and commit file changes across GrayMoon repositories in one call each. Use when summarizing what changed, staging files, or committing because the user asked.
metadata:
  graymoon-bundle: "2"
---
# Changes, staging and commits

One call covers many repositories; do not loop over them with git.

1. `gm_changes_summary` (add `refresh: true` after you edited files) shows which repositories have changes. `gm_changes_details` lists the files of some or all of them.
2. `gm_changes_stage` takes `repositories: [{repositoryId, paths}]`. Use the paths `gm_changes_details` returned. Pass `wholeRepository: true` only when the user wants everything in that repository staged. `gm_changes_unstage` is the reverse.
3. `gm_changes_commit` only when the user asked to commit: one shared `message`, or one per repository. It commits what is staged; `stageAll` only on request. It never pushes.

The whole batch is checked first: one bad entry changes nothing. The receipt lists each repository's result; on `Partial`, report what failed and do not repeat the ones that succeeded.
