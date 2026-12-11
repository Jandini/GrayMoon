---
name: graymoon-changes
description: Review and commit file changes in GrayMoon-managed repositories. Use when summarizing what changed, staging files, or committing because the user asked.
metadata:
  graymoon-bundle: "1"
---
# Changes and commits

## Review

- `gm_changes_summary` with `workspaceId` and `contextId` lists changed files per repository from GrayMoon's stored state, staged and unstaged.
- `gm_changes_details` for one repository or file when you need more.
- `gm_git_evidence` gives a bounded, redacted view of a diff for writing a commit message or pull request text.

## Commit only when asked

1. Stage exactly the files the user wants: `gm_changes_stage` with the repository and the paths GrayMoon reported. `gm_changes_unstage` takes them back.
2. `gm_changes_commit` with the repository and your message commits what is staged.
3. Report the receipt: what was committed where.

Never stage or commit on your own initiative, and never use `git add` or `git commit` for these repositories while GrayMoon is available. A commit does not push; publishing is a separate step (see graymoon-publish).

## Read only and pinned repositories

A read only repository or one checked out on a tag is never committed. GrayMoon refuses it and says why; tell the user instead of working around it.
