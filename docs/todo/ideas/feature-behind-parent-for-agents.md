# An agent cannot bring a Feature up to date with its parent branch

Status: open question, written 2026-12-23. To check before the first unattended trial.

## The question

When the parent branch moves on while an agent works in a Feature, the agent should see it and be able to merge the parent into the Feature. It is unclear what `behindDefault` measures inside a Feature, and no `gm_` tool does the merge.

## What the code says, not tried live

- **Seeing it.** `gm_workspace_status` returns `behindDefault`. Despite the name, the Worker counts against `origin/<parent>` when it is given the Feature's parent branch, and against the default branch only when it is not (`divergenceRef`, for example in `SyncRepositoryCommand`). So in a Feature the number should mean "behind the parent". What it shows when the parent is not on the remote is not known.
- **Merging it.** The product can do it: "update from default" merges the Feature's parent into the Feature's branch (`WorkspaceBranchUpdateHandler.UpdateBranchFromDefaultAsync`). It is reached from the Repositories page and the HTTP endpoint `/api/branches/update-from-default`, not from a `gm_` tool.

## To check before the trial

1. In a Feature whose parent moved on GitHub, compare `behindDefault` after a refresh with `git rev-list --count HEAD..origin/<parent>` and with the same count against the default branch.
2. Repeat it with a parent that is not published.
3. Decide what an agent does when its Feature is behind: ask the person to update it, or get a tool for it.
