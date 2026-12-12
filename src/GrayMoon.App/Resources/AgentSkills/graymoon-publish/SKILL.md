---
name: graymoon-publish
description: Push GrayMoon repositories in dependency order, prepare a new branch across repositories, and open pull requests for many repositories at once. Use only when the user asks to push, publish, prepare a branch or open pull requests.
metadata:
  graymoon-bundle: "2"
---
# Push, prepare and pull requests

Do these only when the user asked.

- **Push:** `gm_push_plan` shows what would be pushed, in dependency order. Show it to the user, then `gm_push_execute` with its `planId`. A plan that changed is refused: plan again. GrayMoon never force-pushes; neither do you.
- **New branch:** `gm_workspace_prepare` fetches and creates the branch in all or selected repositories. Do not use `git checkout -b`.
- **Pull requests:** `gm_pull_request_create` with `pullRequests: [{repositoryId, title, body}]` opens them all in one operation, from each repository's pushed branch. A repository that already has an open pull request is skipped, so the same call is safe to repeat. `gm_pull_request_list` shows the stored ones.

Push and pull request tools need the push permission. When they are missing, ask the user; never use `git push` or gh instead.
