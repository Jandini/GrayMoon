---
name: graymoon-publish
description: Push GrayMoon repositories in dependency order, prepare a new branch across repositories, and open pull requests for many repositories at once. Use only when the user asks to push, publish, prepare a branch or open pull requests.
metadata:
  graymoon-bundle: "9"
---
# Push, prepare and pull requests

Do these only when the user asked.

- **Push:** `gm_push_plan` shows what would be pushed, in dependency order. Pass `repositoryIds` when the user named repositories, so other repositories that happen to be ahead stay out. Show the plan, then `gm_push_execute` with its `planId` and the same `repositoryIds`. A plan that changed is refused: plan again. GrayMoon never force-pushes; neither do you.
- **New branch:** `gm_workspace_prepare` once: it fetches, branches, updates dependencies and commits. Pass `updateDependencies: false` only when asked. Do not use `git checkout -b`.
- **Pull requests:** `gm_pull_request_create` with `pullRequests: [{repositoryId, title, body}]` opens them all in one operation, from each repository's pushed branch. A repository that already has an open pull request is skipped, so the same call is safe to repeat. A workspace pull request means every repository with commits ahead of its base, not only the workspace repository: one title and body for all.

Push and pull request tools need the push permission. When they are missing, ask the user; never use `git push` or gh instead. GrayMoon has no tool to deploy, start a workflow or undo a push: say so and ask the user, never do something else in its place.
