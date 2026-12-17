---
name: graymoon-publish
description: Push GrayMoon repositories in dependency order, prepare a new branch across repositories, and open pull requests for many repositories at once. Use only when the user asks to push, publish, prepare a branch or open pull requests.
metadata:
  graymoon-bundle: "11"
---
# Push, prepare and pull requests

Do these only when the user asked.

- **Push:** `gm_push_plan` shows what would be pushed, in dependency order. Pass `repositoryIds` when the user named repositories, so other repositories that happen to be ahead stay out. Show the plan, then `gm_push_execute` with its `planId` and the same `repositoryIds`. A plan that changed is refused: plan again. GrayMoon never force-pushes; neither do you.
- **New branch:** `gm_workspace_prepare` once: it fetches, branches, updates dependencies and commits. Pass `updateDependencies: false` only when asked. Do not use `git checkout -b`.
- **Pull requests:** `gm_pull_request_create` once: GrayMoon picks the repositories and each base (the branch it was created from), and pushes first. Never pick them yourself; `repositoryIds` only for repositories the user named. One `title` and `body` for all. A repeat skips open ones. `ParentBranchNotPublished`: ask the user to push that branch.

Push and pull request tools need the push permission. When they are missing, ask the user; never use `git push` or gh instead. GrayMoon has no tool to deploy, start a workflow or undo a push: say so and ask the user, never do something else in its place.
