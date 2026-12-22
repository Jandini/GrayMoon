---
name: graymoon-changes
description: Review and commit file changes across GrayMoon repositories in one call each, and push them in the same call when asked. Use when the user asks what changed, to commit, or to commit and push, including "commit workspace" or "commit feature".
metadata:
  graymoon-bundle: "18"
---
# Changes and commits

One call covers many repositories; never loop over them with git status. Tell the user about uncommitted changes.

1. `gm_workspace_status` with `refresh: true` shows which repositories have changes; `view: files` lists the files.
2. Writing the message for changes you did not make: `view: evidence` (files with line counts); read single diffs only where needed.
3. `gm_changes_commit` only when the user asked to commit: every repository with changes; all changes when nothing is staged, else what is staged. One shared `message`, or `repositories` with a `message` each (also to commit only the named ones).
4. Commit **and push**:
   - one repository, or several that do not use each other's packages: `push: true` on the commit. That is the whole job: no refresh, no second push.
   - several that use each other's packages: commit, then `gm_publish` once.
5. In one repository you may commit with git, when `gm_workspace_status` does not show it as `readOnly`.
6. `DefaultBranchCommits` lists repositories on their default branch: ask the user before `allowDefaultBranch: true`.

One bad entry changes nothing. On `Partial`, report what failed and do not repeat what succeeded: a commit whose push failed is made, so push it with `gm_publish`.
