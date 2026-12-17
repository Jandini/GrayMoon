---
name: graymoon-changes
description: Review and commit file changes across GrayMoon repositories in one call each, with commit messages written from GrayMoon's evidence. Use when the user asks what changed or to commit, including "commit workspace" or "commit feature".
metadata:
  graymoon-bundle: "14"
---
# Changes and commits

One call covers many repositories; never loop over them with git status or git diff. Tell the user about uncommitted changes.

1. `gm_changes_summary` (`refresh: true` after you edited files) shows which repositories have changes; `detail: files` lists the files.
2. To write messages, one `gm_git_evidence` call with `purpose: commit` and the changed `repositoryIds`; `mode: all` when nothing is staged. Start with the default `detail: summary`; ask `detail: standard` only for the few repositories it leaves unclear.
3. In one repository you may commit with git, only after `gm_workspace_status` shows it is not `readOnly`; else warn the user.
4. `gm_changes_commit` only when the user asked to commit. Like the Changes page's Commit: every repository with changes (read only and tag ones left out); all changes when nothing is staged, else what is staged. One shared `message`, or `repositories` with a `message` each (also to commit only the ones the user named). It never pushes.
5. A refusal `DefaultBranchCommits` lists repositories on their default branch: ask the user before `allowDefaultBranch: true`.

One bad entry changes nothing. On `Partial`, report what failed and do not repeat what succeeded.
