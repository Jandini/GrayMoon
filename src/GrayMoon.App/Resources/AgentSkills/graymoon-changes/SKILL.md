---
name: graymoon-changes
description: Review and commit file changes across GrayMoon repositories in one call each. Use when summarizing what changed, or committing because the user asked.
metadata:
  graymoon-bundle: "12"
---
# Changes and commits

One call covers many repositories; do not loop over them with git. Tell the user about uncommitted changes.

1. `gm_changes_summary` (add `refresh: true` after you edited files) shows which repositories have changes. With `detail` set to files it lists the files instead, staged and unstaged, in the same call.
2. In one repository you may stage and commit with git, only after `gm_workspace_status` with `repositoryIds` shows it is not `readOnly`. If it is read only, do not commit; warn the user.
3. `gm_changes_commit` only when the user asked to commit. It does what the Changes page's Commit does: without `repositories` it commits every repository with changes (read only and tag ones are left out); it commits all changes when nothing is staged, else only what is staged. Pass `repositories` only when the user named some, and `stageAll` only to override the mode. One shared `message`, or one per repository. It never pushes, and a request to commit is not a request to push.
4. A refusal `DefaultBranchCommits` lists repositories on their default branch: ask the user before passing `allowDefaultBranch: true`.

The whole batch is checked first: one bad entry changes nothing. The receipt lists each repository's result; on `Partial`, report what failed and do not repeat the ones that succeeded.
