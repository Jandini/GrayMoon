# MCP session issues, 0.4.1-mcp.46 (2026-12-18)

Status: built (2026-12-18), uncommitted, with the recommended answers to Q1 to Q8; the current behavior is in `docs/architecture/02-system-architecture.md` (MCP tools, merge workflow). The four plan and execute pairs were collapsed at the same time, so the tool names below (`gm_merge_plan`, `gm_merge_execute`, `gm_push_plan`, ...) are the old ones: now `gm_merge`, `gm_push`, `gm_feature_remove` and `gm_return_to_default`. Not checked with a real agent session yet. Source: the session logs of 2026-12-18 (`GrayMoon.Logs/20261218`, private): one PR creation run, three wrap or merge runs, one single-repository merge, and UX notes on the Agents tile. The Workspace is a .NET Dependency Workspace with GitHub Actions, 41 repositories, 8 levels, 29 open pull requests on one branch. Repository names are left out here: "repository A" and so on.

Related proposals: `ideas/mcp-tool-surface-and-parameters.md` (the "MCP defaults match the UI" rule, issue #17) and `ideas/wrap-workspace-and-feature.md` (the wrap decisions).

## Summary

The final run worked: 22 pull requests squash-merged in 4 waves in 16.5 minutes, and every repository ended on its default branch. Getting there took 3 refusals and blocks, 1 partial run, 1 merge done by hand on GitHub, 1 merge out of dependency order, 4 extra Refreshes and 3 extra authorizations from the person. Each problem has a cause in GrayMoon:

| # | What the user saw | Cause | Severity |
|---|---|---|---|
| 1 | Wrap stopped half way: "Merge commits are not allowed on this repository." 1 pull request of level 2 was merged, the other 5 were not | `gm_merge_plan.method` is required, so the agent guessed `merge`. GrayMoon never checks the method against the repository, and GitHub branch rulesets are never read | High |
| 2 | Wrap refused: `WrapUnavailable`, the Workspace repository has uncommitted changes | The agent wrote its report into the Workspace repository, which is its working directory. Nothing tells it where scratch files can go | Medium |
| 3 | "GM just wrapped the Workspace repository without wrapping the others" | After refusal 2 the agent merged the Workspace repository's pull request alone (`gm_pull_request_merge`), out of dependency order. "Workspace" and "Workspace repository" are confused, and the single merge has no order guard | High |
| 4 | `ChangedSinceReview` twice in a row, then success with no change by anyone | The plan fingerprint covers all 41 repositories, so a change outside the plan's scope blocks the run too, and the message does not say what changed | High |
| 5 | Agents tile: fields cut off ("Packages 12 of 1"), font too small, "Waited" adds nothing | 4 fields in one row of a 26rem panel that does not wrap; the labels are 0.75rem | Low |
| 6 | Creating the pull requests cost about 80k-140k tokens | Overview plus expanded evidence, and the agent writes the text itself | Medium |
| 7 | Small text bugs | "repository.." (two periods), "Returned 1 repositories" | Low |

## 1. Merge method: guessed by the agent, checked by nobody

### What happened

1. `gm_merge_plan wrap:true method:merge`. The plan was accepted (29 pull requests, levels 2-8).
2. Level 2: Update and Push, CI green on all 6 pull requests.
3. Repository A (its ruleset allows merge, squash and rebase) was merged with a merge commit.
4. Repository B: GitHub answered 405 "Merge commits are not allowed on this repository." The run settled **Partial**. A stayed merged and on the feature branch, and B to F stayed open.
5. The person squash-merged B by hand on GitHub one minute later. The agent then read the rulesets of every repository through the GitHub API itself (outside GrayMoon) to choose `squash`.

B's repository settings allow all three methods (`allow_merge_commit: true`). An active **branch ruleset** on `main` narrows them: `pull_request.parameters.allowed_merge_methods: ["squash"]`. 25 of the 29 repositories had a squash-only ruleset, and 1 had squash only in its repository settings.

### Code

- `MergeTools.cs:86`: `method` is required with no default. `MergeTools.cs:103`: anything that is not `squash` or `rebase` becomes `Merge`.
- `PullRequestMergeTool.cs:39`: the same for the single merge.
- `GitHubPullRequestMergeService.GetAllowedMergeMethods` (line 381) reads only the repository toggles. Rulesets are not read anywhere (`grep allowed_merge_methods` finds nothing). The merge dialog therefore offers methods a ruleset forbids too: this is a UI bug as well, hidden because the UI defaults to squash (`DefaultMethodPriority`, line 40, and `BulkMergeMethodSelection.Squash`).
- `WorkspaceMergeOperations.RunAsync` (line 384) merges the pull requests of a level one at a time. A refusal from the provider only stops the run, after the earlier pull requests of the level are already merged. The comment at line 352 ("A level is merged whole or not at all as far as GrayMoon can tell") does not hold for anything GrayMoon could have known in advance.

### Proposed fix

1. **Allowed methods per repository.** Add `GitHubService.GetBranchRulesAsync(owner, repo, branch)` (`GET /repos/{owner}/{repo}/rules/branches/{branch}`, which returns the rules in effect for the branch from every active ruleset). The allowed set is the repository toggles intersected with `allowed_merge_methods` of every `pull_request` rule. When the rules endpoint is not available (404 on GitHub Enterprise without rulesets, or 403), the toggles alone count, and that fallback is reported in the plan (see question Q2). Use the same function in `GetMergeDetailsAsync`, so the merge dialog stops offering forbidden methods.
2. **`method` optional, default from the repository** (the rule in `mcp-tool-surface-and-parameters.md`). When it is left out, each repository uses its UI default: the first of squash, merge, rebase in its allowed set. When the agent passes a method, every repository in scope must allow it. Otherwise the plan is refused with `MergeMethodNotAllowed`, which names the repositories and their allowed sets. Nothing falls back to another method.
3. **Method resolved at plan time and shown.** `MergeTarget` gets `Method`. The plan output and the authorization summary show it per repository (or once, when all are the same), and the fingerprint includes it.
4. **A whole level is checked before its first merge.** Before the merges of a wave, the allowed methods of every pull request of the level are read again, together with the readiness poll. If one does not allow its method, nothing of the level is merged. Rulesets can change during a 30-minute CI wait.
5. **Provider refusal mapped.** A 405 whose message says the method is not allowed becomes reason code `MergeMethodNotAllowed`, so the agent and the skill can tell it from a conflict.
6. Store the method on `MergeAuthorizationRecord` per repository (JSON) or keep `Method` as the explicit one, with null meaning "per repository". This needs a nullable column and a migration step.

Tests: a plan with a squash-only ruleset and no method plans squash. With `method: merge` the plan is refused and names the repository. A level whose second repository forbids the method merges nothing (seed a first repository that would merge). The merge dialog details leave out a method the rules forbid.

## 2. Wrap refused by the agent's own report file

### What happened

The agent's working directory is the Workspace repository's checkout. It wrote its run log to `docs/proposals/...wrap...md` there. The next `gm_merge_plan wrap:true` was refused: "the Workspace repository (1) has uncommitted changes". That refusal is correct (decision 6). But the agent caused it, and in the end the agent itself had to ask the person to commit or delete its own file.

### Code and facts

- `WorkspaceMergeOperations.PlanWrapAsync` line 58 counts staged, changed and conflicted entries (an untracked file counts as changed).
- Every context root already has a self-ignored folder: `.graymoon/` with `.gitignore` containing `*` (`McpWorkspaceSetup.cs:53`). The agents are not told about it.

### Proposed fix

1. Server instructions (`McpServerInstructions.Text`, under 800 characters) and the `graymoon-workspace` skill: "Write notes, logs and reports under `.graymoon/` in the context root; it is ignored by Git. A file anywhere else is a change that blocks wraps and merges."
2. Clearer `WrapUnavailable` and `UncommittedChanges` refusals: list the paths (up to 5) and add "If you created these files, say so to the user; do not delete, move or commit them yourself." Today the refusal gives counts only, so the agent cannot tell its own file from the user's work.
3. No exception for untracked files and no auto-stash: decision 6 stays as it is.

## 3. "Workspace" versus the Workspace repository, and a merge out of order

### What happened

After refusal 2 the agent said: "I'll check that repo's pull request and whether GrayMoon can wrap just this one." It merged pull request 34 of the Workspace repository (`gm_pull_request_merge`) and returned it to the default branch (`gm_return_to_default`). At that time levels 3 to 8 (22 pull requests) were still open. The Workspace repository is always the top level (`IsEdgeIntoWorkspaceRole`), so it was merged before everything it depends on, and its `main` now records versions of feature branches that were not merged yet.

The user had asked for the workspace to be wrapped. The agent mixed up "the workspace" (all 41 repositories) and "the Workspace repository" (the one that holds `graymoon.json`). The server instructions say "a user's workspace means them", but they say nothing about the repository with the same name.

### Code

- `PullRequestMergeTool` checks policy, state and the head, but not order. The description says "a whole Feature or Workspace: gm_merge_plan", yet nothing stops a single merge from skipping levels.
- `gm_return_to_default` returned the repository without question, because its pull request was merged.

### Proposed fix

1. **Order guard on the single merge.** When the repository has a level and a lower-level repository of the same context has an open pull request from the same branch, `gm_pull_request_merge` does not request an approval. It is refused with `OutOfDependencyOrder` and `ask_user`, and the message names the open lower-level pull requests and says "a whole Workspace or Feature: gm_merge_plan". There is no override argument: a person who really wants this merges in the UI (see question Q4).
2. **Words.** Server instructions and skills: "The Workspace repository is the one repository that holds `graymoon.json`. 'Wrap the workspace' means every repository of the context, never only the Workspace repository." The `gm_workspace_get` result names the Workspace repository with `role: workspace`, so the agent can see the difference.
3. The `graymoon-merge` skill: "When a wrap is refused, stop and ask. Never wrap part of it with gm_pull_request_merge."

Tests: a single merge of a level-8 repository while a level-3 pull request on the same branch is open is refused, and no approval row is created. A single merge of the lowest open level is still allowed.

## 4. ChangedSinceReview with no change by anyone

### What happened

| Time | Call | Result |
|---|---|---|
| 5:27 | Refresh | 41 refreshed |
| 5:28 | plan, execute, the person authorizes after about 40 s | Blocked `ChangedSinceReview` |
| 5:30 | Refresh, plan, execute, authorized within about 10 s | Blocked `ChangedSinceReview` |
| 5:31 | Refresh, plan, execute | Succeeded, 22 pull requests |

Nothing in the scope changed: the same 22 pull requests at the same heads were merged. Each block cost a new plan, a new authorization from the person and a user prompt ("try again").

### Code

- `McpMerge.Fingerprint` (`MergeTools.cs:55`) hashes **every** target of the context: repository, level, pull request number, head commit, `State` and `ReturnsToDefault`, read-only and `NoWork` repositories included. `WrapFingerprint` adds the pull requests to open and the base checkouts.
- `MergeExecuteTool` (line 417) plans again after the authorization and compares hashes only. The message cannot say what differed, and only the hash is stored (`MergeAuthorizationRecord.PlanFingerprint`).
- What can change in the stored state after a Refresh without anyone acting: `DefaultBranchAheadCommits` going from null (unknown) to 0 flips `ReturnsToDefault` (`IsSafeToReturn` needs `AheadOfDefault == 0`); a pull request row the Repositories page poll updates (`PullRequestPollSchedule`, 15 s to 60 s per row) flips `NoWork` and `Merged`; a level recomputed after a Sync; and a hook sync or drift reconcile (`RepositoryStateDriftMonitor`, 30 s grace) moving `HeadCommit` of a repository outside the scope. The Workspace repository was also moved to a new branch during the session (seen in the third plan), and that is outside the merge scope too.

The exact field is **PLAUSIBLE**, not confirmed: the logs do not show it, because the hash hides it. Following the rule for PLAUSIBLE items, step 1 below gives the evidence first.

### Proposed fix

1. **Say what changed.** Store the fingerprint's lines (one per target, plus the wrap lines) on the authorization (a new nullable `PlanLines` text column and a migration step), and on a mismatch report the difference: "repository X: head a1b2 -> c3d4; repository Y: returnsToDefault false -> true". Also log it. This confirms the cause.
2. **Fingerprint only what the person approved.** That is the pull requests in scope (repository, level, number, head, method), the pull requests to open, and the set of repositories the run will return to the default branch, but not the heads or states of read-only, tag-pinned or no-work repositories that the run does not touch. The run plans again before every wave anyway (`RunAsync` lines 261 and 336), and every return checks safety again just before it switches. A change outside the scope therefore cannot make the run unsafe, and it no longer blocks.
3. **No automatic re-plan.** A real change in the scope still blocks, as today (no fallbacks).
4. The refusal text adds what to do: "Plan again; the person must authorize the new plan."

Tests: a `NoWork` repository outside the scope whose head moves between plan and execute does not block. An in-scope head that moves blocks, and the message names the repository with both heads. The stored lines survive a restart (database row).

## 5. Agents tile (UX notes)

### What the user saw

```
Waiting for packages
Level 4 of 8   Waited 0:27   Time left 1:19:32   Packages 12 of 1
```

"Packages 12 of 1" is cut off, not a wrong count: the value is "12 of 15 found", and `.progress-fields` has `overflow: hidden` in a 26rem panel. The labels are 0.75rem (`progress-fields.css:21-24`).

### Proposed change (the user's suggestion)

1. Remove the **Waited** field (`OperationProgressView.Fields`, line 40). The time since the operation started goes into the meta row after "started 5:32 AM", with the hourglass icon (`bi-hourglass-split`) and m:ss or h:mm:ss, ticking every second while the tile runs. Both the wait time and the whole elapsed time are shown in one place today; one is enough.
2. Package wait message: the tile's message line uses what the overlay already says (`OverlayPrimary`): "Waiting for 15 packages..." and then "Found 12 of 15 packages". The **Packages** field is dropped, since the message carries it.
3. The row keeps Level, Time left (label "Left") and CI, which fits 26rem at 0.8125rem for both labels and values (labels stay muted).
4. Tests: `OperationProgressView` field lists for a package wait and a CI wait, and a markup test that the tile's elapsed time shows only while running.

## 6. Token cost of PR creation

Measured from the session (estimate, no meter): overview 15k-30k tokens, expanded 10k-14k (42 KB), plus skills, schemas and drafting, about 80k-140k for one "create PRs" turn. In the expanded payload 109 of 134 items have no diff: they only repeat a path line. The wrap already writes the text with GrayMoon's pinned AI provider (decision 2 of the wrap proposal), at no agent tokens.

### Proposed change

1. `gm_pull_request_create`: when `title` and `body` are left out, GrayMoon writes them with the pinned provider, exactly as the wrap does (`IWorkspaceAiGenerationOperations.GeneratePullRequestTextAsync`). The agent no longer needs `gm_git_evidence` to open pull requests. Passing text stays possible. See question Q5.
2. `gm_git_evidence detail=expanded`: return only items that add a diff, unless they are asked for by id. The overview line of an item that has no diff is already in the overview.
3. Let the overview be fetched again for an open pull request (today it refuses with `NothingToCreate` once the PRs are open), so an agent can rewrite the text of an open pull request. Lower priority.

## 7. Small text bugs

- `WorkspaceMergeOperations.cs:413`: `{result.Message}. The merge run stopped.` gives "repository.." when GitHub's message ends with a period. Trim the trailing period.
- `ReturnToDefaultTools.cs:464`: "Returned 1 repositories". Use singular and plural.

## Implementation plan

In order, each step with its regression test. A step that changes behavior gets its bullet in `GrayMoon.Desktop/README.md`.

| Step | Change | Files | Size |
|---|---|---|---|
| 1 | Fingerprint lines stored, mismatch reported (confirms #4) | `MergeTools.cs`, `MergeAuthorizationStore.cs`, `MergeAuthorizationRecord.cs`, `Migrations.cs` | S |
| 2 | Fingerprint narrowed to the approved scope | `MergeTools.cs` (`Fingerprint`, `WrapFingerprint`) | S |
| 3 | Allowed merge methods from rulesets (UI and MCP) | `GitHubService.*`, `GitHubDtos.cs`, `GitHubPullRequestMergeService.cs` | M |
| 4 | `method` optional, per-repository default, refusal on an explicit method that is not allowed | `MergeTools.cs`, `PullRequestMergeTool.cs`, `IWorkspaceMergeOperations.cs` (`MergeTarget.Method`), `WorkspaceMergeOperations.cs`, `MergeAuthorizationRecord` + migration | M |
| 5 | Level pre-check of methods before the first merge; `MergeMethodNotAllowed` reason code | `WorkspaceMergeOperations.cs`, `MergeSteps.cs`, `OperationOutcome.cs` | S |
| 6 | Single-merge order guard | `PullRequestMergeTool.cs` | S |
| 7 | Server instructions, skills, refusal texts (scratch folder, Workspace repository, wrap refused means stop) | `McpServerInstructions.cs`, skill bundle, `WorkspaceMergeOperations.cs` | S |
| 8 | Agents tile: elapsed time in the meta row, Waited and Packages fields removed, font | `OperationProgressView.cs`, `AiOperations.razor`, `progress-fields.css` | S |
| 9 | GrayMoon writes the PR text when it is left out; leaner expanded evidence | `PullRequestCreateTool.cs`, `GitEvidenceTool.cs` | M |
| 10 | Text bugs (#7) | 2 lines | XS |

Architecture documents to update with the change: `05-user-capability-reference.md` (merge methods, the merge dialog, MCP merge) and `04-runtime-communication-and-concurrency.md` (GitHub rules read, poll budget: one more call per repository per plan and per wave, cached for the wave).

## Open questions, with recommended answers

**Q1. When `method` is left out, what does each repository use?**
Recommended: the UI's default, the first of squash, merge, rebase that the repository allows, rulesets included. That is the rule already decided for MCP ("defaults match the UI"). Mixed methods in one run are allowed and shown per repository in the plan.

**Q2. The rules endpoint cannot be read (403, or GitHub Enterprise without rulesets). Plan anyway?**
Recommended: yes, from the repository toggles only, and the plan says "rulesets could not be read for X; GitHub may still refuse the method". A 404 (no rulesets) is a normal answer. A 403 is shown, not hidden. The level pre-check (step 5) and the `MergeMethodNotAllowed` stop still protect the run.

**Q3. An explicit method that some repositories forbid: refuse, or use another method there?**
Recommended: refuse the whole plan and name the repositories. The agent passed an explicit method because the user asked for it, so switching to another method would go behind the user's back. Leaving `method` out is the way to get "whatever each repository allows".

**Q4. `gm_pull_request_merge` out of dependency order: refuse, or let the person approve with a warning?**
Recommended: refuse with `ask_user` and no override argument. An approval card with a warning is easy to click through, and a whole-context merge is `gm_merge_plan`. A person who really wants one repository merged early does it in the merge dialog.

**Q5. Should `gm_pull_request_create` write the text itself when `title` and `body` are left out?**
Recommended: yes. It saves most of the 80k-140k tokens per turn, matches the wrap, and is refused with the same reason when no provider is pinned (no fallback text). An agent that wants its own text still passes it. This changes the server instruction "pull request text from its overview" to "leave title and body out unless the user asks for your own text".

**Q6. Should the wrap ignore untracked files under `.graymoon/` or in the Workspace repository?**
Recommended: no change to the check. `.graymoon/` is already Git-ignored, so its files never count. Everything else keeps counting (decision 6). The fix is to tell agents where to write, and to list the paths in the refusal.

**Q7. ChangedSinceReview: re-plan by itself when the difference is outside the scope?**
Recommended: no automatic re-plan. Narrow the fingerprint instead (step 2), so an out-of-scope change is not a difference at all. A difference inside the scope still needs the person, and the message now says what it is.

**Q8. Agents tile: elapsed time since the operation started, or since the current wait began?**
Recommended: since the operation started, in the meta row next to "started". The wait's own progress is in "Left" (time left) and the message line. It also gives finished tiles a natural "took 16:33" in the same place, as the grid's Started column already shows (`AiOperations.razor:343`).
