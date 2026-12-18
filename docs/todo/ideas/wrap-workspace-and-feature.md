# Wrap the Workspace, wrap a Feature

Status: built (2026-12-18), uncommitted. The current behavior is described in `docs/architecture/02-system-architecture.md` (the wrap paragraph after the merge workflow) and `05-user-capability-reference.md` ("Versions from default"); this note keeps the decisions. `gm_merge_plan` and `gm_merge_execute` below are one tool since 2026-12-18, `gm_merge`.

## What the user says and wants

"Wrap the workspace" / "wrap workspace" / "wrap the feature": take the work of the context all the way home. GrayMoon (not the agent) works out what is left, shows one plan, a person approves it once in GrayMoon, and the rest runs without more questions: pull requests where missing, merges from the lowest dependency level up, Update and Push of the next level between waves, and the clean-up at the end.

It is the user's hand-over: they say "wrap the workspace up" to an AI agent and leave. When they come back, the Workspace and every repository are ready for the next development:

- every writable repository is on its default branch, up to date with the remote, with no local or remote branch of the finished work left behind (Return To Default already deletes both after a merged pull request: `MergeTools` `returnToDefault` defaults to true, `ReturnToDefaultBatchAsync` passes `deleteRemoteBranch` when the branch has an upstream);
- dependencies match (no red badges), so the next branch starts from default-branch packages;
- a wrapped Feature is gone.

If the run cannot reach that state safely, it stops at the first problem and the receipt says exactly what is left for the person; it never forces.

Rule for every decision below: the agent relies on GrayMoon's orchestrators. Its arguments say what the user asked for (the context, and at most the user's own choices); they never carry steps, orders, repository lists or versions that GrayMoon works out itself.

## What exists today

- `gm_merge_plan` / `gm_merge_execute` (`WorkspaceMergeOperations`): per wave the lowest level with work; Update and Push of that level (waits for the merged producers' packages), wait for CI, merge, then in the Workspace context Return To Default of that level; `RefreshAfterMergeAsync` syncs so merged producers use the version at the default tip. One `MergeAuthorizationStore` authorization covers the run.
- The run refuses a repository with branch commits and no pull request (`NeedsPullRequest`); the agent must call `gm_pull_request_create` first, a separate step outside the authorization.
- In a Feature the run merges into the pull requests' base (the parent branch) and does not return anything; the Feature is removed separately (`gm_feature_remove_plan`, its own approval).

So "wrap" is mostly the merge run plus two missing ends: pull requests at the start, and the follow-up at the end.

## Proposed shape

One plan and one authorization, no agent-side chaining:

- `gm_merge_plan` with `wrap`: the steps in order, per repository: pull request to open (base from `PullRequestBaseResolver`), waves, and the follow-up for the kind of context below. Changes nothing.
- The person authorizes the whole plan once on the Agents page.
- `gm_merge_execute` with the authorization runs it: open the missing pull requests, the merge run, then the follow-up (for a Feature, its removal last). It stops (never improvises) on red CI, a conflict, a refused merge, an unsafe return, or a plan that changed.

### Three cases

1. **Workspace (main checkouts) on a branch.** Pull requests to the default branch where missing, then today's merge run with Return To Default. Ends with every repository on the default branch.
2. **Feature created from a non-default parent branch.** Pull requests into the parent, the merge run in the Feature, then in the Workspace context (on the parent branch): pull, Update and Push, so the parent branch uses the merged packages.
3. **Feature created from the default branch.** No new branch (decision 3). The merge run already does this per wave: after level n merges, `RefreshAfterMergeAsync` makes the merged producers resolve to the version at the default tip, and the Update and Push of level n+1 on the Feature branch moves the consumers onto those default-branch packages before their own merge. Each level merges already pointing at default-branch packages; a test proves it first.

## Decisions (2026-12-18)

1. **Tool shape:** a `wrap` option on `gm_merge_plan` / `gm_merge_execute`, no new tools. The agent passes only the context and `wrap`; GrayMoon builds every step.
2. **Pull request text:** GrayMoon writes it with its own AI generation (as New Pull Request does) during the run. The agent passes no text. When no AI provider is available the plan is refused with that reason; there is no fallback text.
3. **Feature from the default branch:** no new branch. The merge run's per-wave re-sync and Update and Push already move each next level onto the merged default-branch packages. A regression test must prove it before wrap relies on it; if it shows a gap, the merge run is fixed, not worked around.
4. **Feature from a non-default parent:** a merged repository resolves to the version at the parent branch tip after its merge, and the next level (and the Workspace's final Update and Push on the parent) waits for that package from the parent's CI. `RefreshAfterMergeAsync` and the merged-PR version (`GetGitVersionAtDefaultTip`) must learn a non-default base.
5. **End of a Feature wrap:** the Feature removal is the plan's last step, covered by the same single approval, which is given before anything runs. It runs only when safe: Remove Feature's own checks at that moment (nothing uncommitted, unpushed or unmerged is lost). When a check fails, the Feature is kept, the reason is reported, and the wrap ends without forcing anything.
6. **Uncommitted changes:** the plan is refused while a repository of the context has uncommitted changes, and names them. Nothing the person did not see is committed; they commit or discard, then ask again.
7. **Wrap updates the Workspace (the gap below):** a Feature's wrap locks the whole Workspace. After each wave the main checkout of every merged repository, which must be on the pull request's base with nothing of its own (checked when planning and again before each pull), is pulled, so the version is read at that base's tip. The version probe asks for the base branch (the Feature's parent), not always the default branch.

## Gap found while building (2026-12-18)

After a Feature's pull request merges, `ApplyDefaultTipVersionsForMergedFeatureReposAsync` (`WorkspaceGitService.Sync.cs`) asks the Worker for the version at the tip of `origin/<default>` (`GetGitVersionAtDefaultTip`). GitVersion versions the local branch of that name (`/b <branch> /c <sha>`), and the Worker refuses the answer when the local branch does not contain the remote tip (`GitVersionParityTests.Default_tip_version_is_refused_when_the_local_default_branch_is_behind_origin`). The Feature's worktrees share refs with the main checkouts, and nothing in the Feature merge run moves the local default branch forward: Sync of a Feature fetches but does not pull. So right after a merge the local default branch is behind, the probe is refused (logged only), the merged producer keeps its Feature version, and the next level's Update and Push pins the Feature packages again. This is the user's original worry about Features made from the default branch, and it applies the same way to a non-default parent. It also means the probe always uses the default branch, never the pull request's real base.

Fixed by decision 7. `WorkspaceProfileVersionStateTests.A_feature_made_from_a_parent_branch_takes_the_merged_version_from_the_parent_tip` (the probe asks for the parent) and `GitVersionParityTests.A_named_branch_tip_version_matches_a_fresh_checkout_of_that_branch` (the Worker versions it) fail on the old code; `MergeWrapEngineTests.A_feature_from_a_parent_branch_is_wrapped_end_to_end_and_each_base_is_pulled_before_the_refresh` holds the order of pull and refresh. Decision 3 holds once the base checkout is pulled; a plain merge run of a Feature (no wrap) still does not pull it, so its next level can still pin the Feature packages.

## Not in scope

Deploy, releases, tags, and anything after the default branch is reached.
