# Standing merge approval for a Workspace

Status: proposal, seventeen decisions taken with Matt on 2026-12-23, nothing built. No decision is open; the four differences from the merge run as built need a look at the code before a specification is written.

## Problem

Every merge run an AI client starts (`gm_merge`, also a wrap) waits for a person to approve it on the Agents page (`MergeAuthorizationStore`). That is right when the pull requests merge into a default branch. It is mostly a formality when the Workspace itself is on a working branch (a story), and each Feature is a subtask whose pull requests merge into that branch: the result is not released, can be reverted, and is reviewed again when the story branch goes to the default branch. For autonomous development the person should not have to see every such merge.

## Proposal

A person can give a Workspace a **standing merge approval**. While it applies, a merge run of a Feature in that Workspace starts without its own approval. A second switch lets the run also remove the Feature at its end.

The person's review moves to the pull request of the story branch into the default branch. That merge is never covered.

## Decisions

1. **Scope.** The approval is given per Workspace and per client (decision 11), explicitly, by a person.
2. **When it applies.** It is evaluated at each merge, not when it is given. A repository of a Feature qualifies when the Workspace's main checkout of that repository is on a branch that is not the repository's default branch, and the pull request merges into that branch. When the Workspace returns to default, the approval ends (decision 12).
3. **Excluded repositories.** A repository on a tag or read only is never a merge target. It neither qualifies nor blocks (`RepositoryOperationPolicy`, as today).
4. **Mixed Feature.** When some repositories of a Feature qualify and others do not, the qualifying ones merge automatically and the others wait for a person's approval, as today.
5. **Dependency order.** A repository merges automatically only after every repository of the same Feature that it depends on has merged. Repositories that are not part of the Feature are absent: they are not held and block nothing. The rule is per Feature and per dependency edge on purpose, so that it still holds when a Feature can be created with selected repositories only (planned, not in this scope).
6. **CI.** Passed checks on the head commit of the pull request are required. Pending checks are waited for. A failed check stops the repository and is reported.
7. **No CI configured.** The repository is held for a person. The person can choose "don't ask again" for that repository; this is remembered per repository inside the Workspace's approval. It applies only to a repository with no CI at all, never to pending or failed checks.
8. **Two switches.** "Merge automatically" and "Remove the Feature after an automatic merge" are separate. The second can be on only while the first is on.
9. **Automatic removal.** Only after an automatic merge of the whole Feature, and only when the Remove dialog's review shows no risk when read again just before the removal (`FeatureRemoval.Risks`, the check a merge run's last step uses today). A Feature a person merged by hand is not removed under this approval.
10. **Who sets it.** Only a person, in the GrayMoon interface: the approval, both switches and the per-repository "don't ask again" list. An AI client can read them and never set them. An agent that finds no approval asks the user, as for a single merge today.
11. **Per client.** The approval is given to one AI client (one `McpGrant`) in the Workspace, like the existing permissions. A client connected later has none until a person gives it one.
12. **Lifetime.** The approval has no end time. It is closed for good, not paused, when every writable repository of the Workspace is back on its default branch: the next working branch needs a new approval. A person can switch it off at any time, and it ends when the client's permissions are revoked or no longer allow a merge.
13. **Where it is given.** On the pending merge card on the Agents page, as a second action beside Approve ("Approve, and merge automatically into this branch from now on"), with the removal switch on the same card, unticked. The Agents page lists the active approvals (client, Workspace, branch, both switches, the "don't ask again" repositories) with Switch off. Nothing is added to Settings.
14. **Storage.** The App database on this computer only, never `graymoon.json` or `graymoon.local.json`: it is one person's consent.
15. **What the person sees afterwards.** The journal on the Agents page, with each automatic run marked as such and showing what it checked. No new summary page.
16. **Wrap.** A wrap of a Feature is covered whole: the pull requests it opens, its merges, and the Update and Push of the main checkouts on the working branch. Its last step, the removal of the Feature, runs only when the removal switch is on; otherwise the Feature is kept and the receipt says so.
17. **Paths that always wait for a person** (2026-12-23). A pull request that changes one of these is never merged under the standing approval; its repository is held for a person, as in decision 4: `.github/`, the check scripts, `.claude/settings.json`, `.cursor/hooks.json`, `.codex/`, the managed `.engineering/` policies and `.engineering/guard/`. `AGENTS.md` and `CLAUDE.md` are not on this list.

**Before it is switched on** (2026-12-23): either `ci-guard` is active on GitHub, or the path list of decision 17 is built into GrayMoon, whichever comes first (D33 in `docs/engineering/work-items/engineering-infrastructure/decisions.md` of the workspace repository).

Following from these, not decided separately:

- Any refusal (conflict, a merge the provider refuses, uncommitted changes, a risk at removal) stops that Feature and is reported. Nothing is retried or forced.
- A held or failed Feature does not stop the automatic merge of another Feature.
- The merge method, the Update and Push between levels and the pull of the base checkouts stay as the merge run does them today. The approval changes who approves, not how the merge runs.
- Every automatic merge and removal leaves a receipt that says it ran under the standing approval.

## How it meets the current rules

- **Work authorization specification** (`docs/engineering/work-items/work-authorization/spec.md` in the workspace repository). R15 says a merge needs no work authorization "because each run has its own person approval". This proposal adds a second way to get that approval; it would be an amendment to R15. R16 stays: a work authorization still never admits a merge. R20 stays and grows: setting the standing approval is a person-only decision, callable only from `GrayMoon.App.Components.*` and covered by `HumanOnlyDecisionConventionTests`.
- **Capabilities.** Assumed unchanged: the client still needs "ask to merge or remove" (`Destructive`) in its base and commit and push from its ceiling. The standing approval replaces the person's approval of a run, not a capability.
- **Engineering constitution, points 8 and 13.** "Destructive cleanup separately authorized" is the reason for the separate removal switch. Point 13 allows a scoped authorization to replace repeated approvals only with the user's actual consent, and keeps required checks and protections; decisions 1, 6 and 10 are that.

## Differences from the merge run as built

Found by reading `docs/architecture/02-system-architecture.md` (the merge workflow and wrap paragraphs), not by reading the code. Each needs a look at `Services/Merging` before a specification is written.

1. **Level or dependency edge.** The run merges one dependency level per wave and stops when a wave does not merge completely. Decision 5 is per dependency edge inside the Feature, and decision 4 lets a run finish with repositories left for a person. The engine needs a way to leave a held repository and its dependents out of the automatic part without calling the run failed.
2. **A commit without check runs.** Today such a commit "counts as without CI" and the run merges it, because a person approved the run. Under the standing approval it is held (decision 7). The run under a person's own approval is unchanged.
3. **The approved plan.** After a person's approval the plan is made again and compared line by line with the stored one (`ChangedSinceReview`). An automatic run has no reviewed plan. It plans under the lock and checks decisions 2 to 7 and 17 against that plan; what it checked is recorded on the receipt.
4. **Base of the pull request.** In a Feature a pull request merges into the Feature's recorded parent, else the default branch. Decision 2 names both the main checkout's branch and the pull request's base; the wrap already requires the main checkout to be on that base (`BaseCheckoutProblem`), a plain merge run does not.

## Not in scope

- Merges into a default branch, releases and tags.
- Features created with selected repositories.
- Any change to the checks of an independent review by another agent: GrayMoon cannot observe it, so it stays with the engineering workflow.
