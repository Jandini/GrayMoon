---
name: graymoon-publish
description: Push GrayMoon repositories in dependency order, prepare a new branch across repositories, and open pull requests for many repositories at once. Use only when the user asks to push, publish, prepare a branch or open pull requests, including "push workspace" or "push feature".
metadata:
  graymoon-bundle: "15"
---
# Push, prepare and pull requests

- **Push:** `gm_push` once for the context, in dependency order; pass `repositoryIds` only when the user named repositories. `dryRun` true lists what would be pushed. Never force-push.
- **New branch:** `gm_workspace_prepare` once: it fetches, branches, updates dependencies and commits. Pass `updateDependencies: false` only when asked. Do not use `git checkout -b`.
- **Pull requests:** `gm_pull_request_create` once: GrayMoon picks the repositories and each base, and pushes first. `repositoryIds` only for repositories the user named. Leave `title` and `body` out: GrayMoon's pinned AI provider writes them. Only when the user wants your text, or on `NoAiProvider`: `gm_git_evidence` with `detail` overview describes the same pull requests; expand ids with `detail` expanded, follow its writing rules, then pass its `evidenceId` with one `title` and `body`. `EvidenceStale`: get a new overview. A repeat skips open ones. `ParentBranchNotPublished`: ask the user to push that branch.

Push and pull request tools need the push permission. When it is missing, ask the user; never use `git push` or gh instead. GrayMoon has no tool to deploy, start a workflow or undo a push: say so and ask the user.
