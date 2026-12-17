---
name: graymoon-dependencies
description: Understand and update package dependencies between GrayMoon repositories in dependency order. Use for impact questions, version mismatches, or when the user asks to update dependencies or to update and push.
metadata:
  graymoon-bundle: "11"
---
# Dependencies

GrayMoon knows the dependency order of the repositories; do not work it out from project files.

- `gm_workspace_dependencies` gives the levels. With `repositoryId` it gives what that repository depends on and everything that depends on it.
- `gm_workspace_update` updates package references and version files level by level and commits each level. It never pushes. Never edit versions by hand to match another repository.
- When the user asks to update and push, call `gm_workspace_update_push` once. GrayMoon updates, commits, pushes and waits for packages per level. Do not chain update, commit and push yourself.
- When the user wants pull requests merged, use the graymoon-merge skill: its run updates and pushes each level right before merging it.
- A refusal `DefaultBranchCommits` from either tool lists repositories on their default branch: ask the user before passing `allowDefaultBranch: true`.
- A `Blocked` result that says a person must continue with a normal push is final for you: tell the user.

Both tools exist only in .NET Dependency workspaces and need the commit permission.
