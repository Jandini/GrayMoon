---
name: graymoon-publish
description: Push GrayMoon repositories in dependency order, update package dependencies between them, prepare a new branch, and open pull requests for many repositories at once. Use when the user asks to push, publish, update dependencies, update and push, prepare a branch or open pull requests, including "push workspace" or "push feature".
metadata:
  graymoon-bundle: "18"
---
# Publish, branches and pull requests

- **Push, update and push:** `gm_publish` once, without `mode`. Where repositories use each other's packages it updates versions, commits, pushes and waits for packages per level; elsewhere it pushes in order. Never chain these steps, edit versions by hand or force-push. `repositoryIds` only for repositories the user named; `mode: update` only for dependency commits without a push. Then check `gm_ci`.
- **New branch:** `gm_workspace_prepare` once: it fetches, branches, updates dependencies and commits. Do not use `git checkout -b`.
- **Pull requests:** `gm_pull_request_create` once: GrayMoon picks the repositories and each base, and pushes first. Leave `title` and `body` out: GrayMoon's AI provider writes them. Pass your own only when the user wants that, or on `NoAiProvider`. A repeat skips open ones. `ParentBranchNotPublished`: ask the user to push that branch.
- `DefaultBranchCommits`: ask the user before `allowDefaultBranch: true`. `Blocked` because a person must continue: tell the user.

A missing permission: ask the user; never use `git push` or gh instead. GrayMoon cannot deploy or undo a push.
