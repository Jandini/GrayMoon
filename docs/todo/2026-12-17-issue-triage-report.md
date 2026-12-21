# Issue triage report - 2026-12-17

The 17 issues reported on 2026-12-17 were analyzed by six parallel research passes over the code, the architecture documents and the Desktop logs. Nothing was changed. File references are relative to `GrayMoon/src/` unless they say otherwise. Line numbers are as of this date.

Status legend:

- **Confirmed**: the cause is in the code.
- **Confirmed + log**: also seen in `desktop-20261215.log`.
- **PLAUSIBLE**: must be shown by a failing test before it is fixed (workspace rule).
- **Design**: a product or design decision, not a defect.

## Implementation status (2026-12-17)

Phase 1 and Phase 2 are implemented and uncommitted: issues 1-10, 14, 15 and 16, and the five MCP defaults of Phase 1 item 7. Follow-ups found while building:

- **#3, done:** AI push, update-and-push, merge and PR create took the structural (Workspace-wide) lock, so a person's Fetch was refused in every context while one of them ran. **Decided 2026-12-17:** make them per-context, after checking what each writes that other contexts read (dependency levels, shared rows), with its own tests. **Built** (`gm_push_execute` and `gm_merge_execute` are `gm_push` and `gm_merge` since 2026-12-18): `gm_push_execute`, `gm_workspace_update_push`, `gm_pull_request_create` and a Feature's `gm_merge_execute` lock only their context. What they write that other contexts read (remote branch rows, package registry matches, generated package rows, the Workspace's last sync time) the lock-free hook sync and Fetch already write the same way. One shared write was moved: a Feature's project refresh wrote the repository type onto the special Workspace's link row, and now writes it only for the special Workspace. The merge run of the Workspace context stays structural: its Sync of the special Workspace links the repositories `graymoon.json` adds and writes the definition, and it returns repositories to the default branch. The Repositories page's own Update and Push and Push (page jobs) are unchanged and structural. Tests: `A_push_locks_only_its_context_so_a_person_s_Fetch_in_another_context_runs`, `Creating_pull_requests_locks_only_the_Feature_so_a_person_s_Fetch_in_the_Workspace_runs`, `Update_and_push_locks_only_its_Feature_so_a_person_s_Fetch_in_the_Workspace_runs`, `A_Feature_s_merge_run_locks_only_the_Feature_so_a_person_s_Fetch_in_the_Workspace_runs`, `The_Workspace_context_s_merge_run_still_locks_the_whole_Workspace`, `Refreshing_projects_in_a_Feature_leaves_the_Workspace_s_repository_type_alone`.
- **#16, per repository:** the commit with a generated message leaves out repositories that changed while it was written, but not single files inside a repository it was written for. Per-file commits would need a Worker commit-by-paths command. **Decided 2026-12-17:** keep it per repository.
- **Confirmed:** Create Feature, from the UI or MCP, stores the new Feature as the Workspace's selected context (a database row per Workspace). The next page opened without `?context=` shows it. **Decided 2026-12-17:** only a Feature created in the UI becomes the selection; one an AI agent creates through MCP does not change it. **Done:** `CreateFeatureAsync` takes `selectAsWorkspaceContext` (default true, the New Feature dialog) and `gm_feature_create` passes false (`Create_without_selecting_leaves_the_Workspace_selection_as_it_was`, `Create_feature_does_not_make_the_new_Feature_the_Workspace_selection`).
- **Remote branch deletes and the push permission:** an agent without RemotePush did the local part and reported the remote step as skipped. **Decided 2026-12-17:** the remote delete does not depend on the agent's push permission. A remote branch with nothing to lose (merged at its head, or no commits beyond what is kept) is deleted as the dialog does, with no approval. Where deleting it could lose work, the person's approval is required, and that approval covers the remote delete. **Done:** `gm_return_to_default` and `gm_feature_remove` no longer check RemotePush for the remote delete and no longer report a skipped remote step. Return to Default deletes a remote branch whose commits were all pulled without approval; one with commits not pulled, or an unknown count, makes the repository needs_review, and the approval summary names the remote deletes. `deleteRemoteBranches=false` still keeps them. Skill bundle 11.
- **Scoped CSS budget:** `ScopedCssBudgetTests` is about 50 bytes under its limit after this round. **Decided 2026-12-17:** run a cleanup pass now (dead and duplicated scoped rules, shared rules to global files), with no visual change. **Done 2026-12-17:** shared merge-dialog and branch-picker rules moved to `wwwroot/css/merge-pull-request.css` and `branch-picker.css`; the scoped total is 230,702 bytes (about 14 KB under the budget).
- **Merge CI progress:** no `Time left` for the CI wait yet. The readiness timeout applies per pull request, one after another, so a level has no single deadline. **Decided 2026-12-17:** wait for all pull requests of a level in parallel against one level deadline (the readiness timeout), and show Time left. Progress and card texts quote no strings (for example the AI conflict card names the operation and its step without quotation marks). **Done 2026-12-17:** `WorkspaceMergeOperations` reads every pull request of a level in each poll against one deadline (start plus `ReadinessTimeout`), its CI report carries that deadline (Time left), and `AiConflictText` writes plain sentences without quotation marks.

## Rule: MCP works like the UI by default

Decided on 2026-12-17: a GrayMoon MCP tool, called with no optional arguments, must do what the same action does in the UI with its default choices. When the UI runs a step by default, MCP runs it too. For example, Create Feature indexes CodeGraph when the CLI is installed and the Workspace switch is not `false`, so `gm_feature_create` does the same. When the UI computes a value (the PR base branch, the eligible repositories, the order by level), MCP computes it the same way, and the AI does not pass it. A parameter is kept only when the UI gives the user that same choice. Issues 6, 14 and 15 apply this rule.

The full audit of the MCP parameters, and the tool-surface redesign (#17), are in `ideas/mcp-tool-surface-and-parameters.md`. The plugin and the skill changes (#11, #12, #13) are in `ideas/graymoon-agent-plugin-and-skills.md`. Neither is part of this round of fixes.

## Summary

| # | Issue | Status | Root cause in one line | Size |
|---|---|---|---|---|
| 1 | Blue dot on the Agents nav item shows activity from another Workspace | Confirmed (documented as intended; the document and the code also disagree) | `AiOperationsNotificationDot` has no Workspace parameter. It counts every active operation in every Workspace, including running work that needs no person. | S |
| 2 | Orchestrator should return lowest-level branches to default when they have no PR | Confirmed | The merge plan considers only repositories with open PRs. With no PRs it returns `NoMatch` and nothing returns. Branch-only lower levels return only at the very end. | M |
| 3 | Fetch branches can't run while AI works | Confirmed | Repositories page jobs use a path key without context, so they take a **structural** (Workspace-wide) lock that any context lock blocks. | M |
| 4 | CI wait lines are hard to read | Confirmed | Progress is a single string. The merge waits for each PR one at a time, so each line replaces the previous one. The SHA is shown instead of PR or repository details. | M |
| 5 | Show the level and the wait time separately from the message | Confirmed | Level and countdown are encoded as `\n`-separated text. The Agents tile collapses the newlines ("... 04:32 Level 5"). | M (same work as 4) |
| 6 | CodeGraph not initialized for a Feature created via MCP | Confirmed + log | `gm_feature_create` passes `createCodeGraphIndex = false` (the default). The "index by default" decision lives only in the UI dialog. | S |
| 7 | All dependency badges red after creating a Feature | Confirmed + log (exact reason code still to be read from the database) | Version resolution **did** run. The parent branch (`embedded-documents`) is not on the remote, so every repository got an *Own* version and every reference mismatched. Secondary: the seed copies the Workspace counts, and nothing recomputes after the effective-version write. | M |
| 8 | Badge should be gray for a branch with no commits | Design + Confirmed | Gray "? of N" already means *pending*. A repository with no own commits should **inherit the parent's result**, not turn gray. | (fixed by 7) |
| 9 | Push Updated card: Feature name in smaller font | Confirmed | `WorkspaceNotification` drops the context. The title shows only the Workspace name, and the link drops `?context=`. | S |
| 10 | Dependency card reappears on every page change | Confirmed | Every navigation and sync recomputes and re-adds the card. `Dismiss` is not remembered. | S |
| 11 | Make GrayMoon skills a plugin | Design | Skills are embedded resources written into every Workspace repository (`.claude/skills`). That causes commit churn, stale copies in Features, and drift between skills and tools. | M |
| 12 | Skills: push lower levels as soon as they are ready | Design | Nothing in the skills or tools supports "publish levels ≤ N now and keep coding above N". | S (skills) + M (tool) |
| 13 | Skills: always ask open questions first | Design | No such rule exists in the skills or server instructions. | S |
| 14 | MCP only handles the affected repositories | Confirmed (partly intended) | Each tool picks its own scope. PR create covers only the repositories the AI lists, and merge covers only repositories with PRs. The skill tells the AI to choose. | M |
| 15 | MCP PR create targets `main`, not the parent | Confirmed | `PullRequestCreateTool.cs:80`: `baseBranch ?? row.DefaultBranch`. The UI's `ResolveInitialBase` (the parent branch) is not used. The AI may pass any base. | S |
| 16 | Repositories page (selector, Sync and others) blocked while the AI writes a commit message | Confirmed | (a) The Changes commit job holds its lock while the AI CLI writes the message. (b) Repositories uses the Workspace-wide `IsRunning` flag to disable the selector and all actions. | M |
| 17 | MCP has too many tools and needs too many skills | Design | 28 tools with 4 plan/execute pairs and an evidence-then-create step. Choosing and ordering tools is left to the AI. | L |

---

## 1. Agents nav dot shows activity from another Workspace

- `Components/Layout/NavMenu.razor:59` (Workspace menu) and `:162` (catalog menu) render `<AiOperationsNotificationDot />` without a Workspace.
- `Components/Shared/AiOperationsNotificationDot.razor:44-53` uses `AttentionCount` from `AiOperationsControls.LoadAsync()`.
- `Components/AiOperations/AiOperationsControls.cs:110-118` loads without any filter:
  - `ListAllActive()`
  - every approval and authorization
  - `_holds.ListActive()` with no Workspace
- `AttentionCount` (`:37-42`) also adds `Active.Count`, so plain running work lights the dot.
- Documentation: `docs/architecture/05-user-capability-reference.md:2008` says the dot "counts every Workspace" (intended). It also says the dot means "something needs a person", but the code counts running work too, so the document and the code disagree.

**Fix**
- Pass `workspaceId` from the Workspace menu and filter on `Scope.WorkspaceId`. `OperationHold.WorkspaceId` and `ListActive(workspaceId)` already exist. Still to check: whether approvals and authorizations carry a Workspace id.
- Split the two meanings: **needs a person** (approval, authorization, hold, recovery) is the solid dot; **running** is a hollow or pulsing dot.
- The catalog menu may keep a global count, with a tooltip that names the Workspace.
- Update document 05.

**Test:** an operation in Workspace 2 gives count 0 for Workspace 1; an approval in Workspace 1 gives 1.

**Related (confirmed, fixed):** `WorkspaceFeatureOperations.cs:514` called `SetSelectedAsync` during an MCP Feature create, so the next page opened without `?context=` showed the agent's Feature. Only a UI create selects now (see Implementation status).

## 2. Return to default at the lowest level when there are no PRs

- `Services/Merging/WorkspaceMergeOperations.cs`:
  - `Classify` (:58-74): no open PR means `NoWork`.
  - `MergedBranches` (:77-80) is built only from repositories that have PRs.
  - The wave level (:148) is the lowest level with an **open PR**.
  - `levelRest` (:250-258) returns only the level just merged.
  - `ReturnTheRestAsync` (:296-330) runs only at the end.
- With no open PRs, `MergePlan.CanRun` is false (`GrayMoon.Application/Merging/IWorkspaceMergeOperations.cs:75-78`) and `gm_merge_plan` answers "nothing to merge" (`Services/Mcp/Tools/MergeTools.cs:110-111`). Branches are left behind.
- **PLAUSIBLE:** a lower-level repository still on the branch can feed branch versions into a higher level's Update and Push. Confirm with a test.

**Fix (proposed rule)**
- In the Workspace context, before each wave's Update and Push, return every repository at or below the wave level that is:
  - off its default branch, and
  - `NoWork` or `Merged`, and
  - safe: no PR and 0 commits ahead, or PR merged at its head.
- With no open PRs at all, the plan becomes a **return-to-default plan**, lowest level first, instead of `NoMatch`.
- Repositories with commits but no PR still block as `NeedsPullRequest`.
- Take the branch set from the context's working branch, not only from repositories with PRs.

**Tests:**
- Level 1 has a branch with no PR, and level 2 has a PR. Level 1 returns **before** `UpdateAndPushAsync(level 2)`.
- No PRs at all gives a runnable return plan.
- A repository with commits and no PR gives `NeedsPullRequest`.

## 3 and 16. Repositories page blocked by AI work (one shared root cause)

**Shared cause: the Repositories page treats the Workspace as one unit.**

1. **Lock scope.** `Components/Pages/WorkspaceRepositories.State.cs:108`: `PageJobKey` is the path only (`/workspaces/{id}`). `BackgroundJobService.cs:180-182` finds no `/ctx/` in it, so it uses `OperationScope.Structural`. A structural lock is refused while any context lock exists. This affects Fetch branches (`WorkspaceRepositories.Branches.cs:143-181`) and the other page jobs.
   - If an MCP operation holds the lock, the button looks enabled (AI work is excluded from `HasHumanWork`). The click is then refused with the "An AI agent is working here" card.
   - MCP operations hold the lock for one operation only, not the whole session. But push, merge and update wait for CI and packages, so one operation can last minutes.
2. **Busy flag.** `State.cs:110`: `IsJobRunning => JobService.IsRunning(PageJobKey)` resolves to `HasHumanWork(workspaceId, scope: null)`, which is true for a human job in **any** context.
   - `WorkspaceRepositories.razor:41-47` and `Shared/WorkspaceRepositoriesHeader.razor:56, 505-537` use it to disable the context selector, Sync, Update, Push, the branch actions and the modals.
   - The Changes page explicitly avoids this (`WorkspaceGitChanges.JobHelper.cs:31-57`, `IsOwnPageJobRunning`), which is why only Repositories locks up.
3. **AI commit message inside the lock.** `WorkspaceGitChanges.MultiRepo.cs:211-215` starts the commit page job, and its first step is `GenerateCommitMessageInJobAsync` (`WorkspaceGitChanges.Ai.cs:102-141`). The context lock is held for the whole AI CLI run.
   - The separate "generate" button already runs through `CommitGeneration.TryStart` with **no** lock (`Ai.cs:56-61, 276`).

**Fix**
- **3a.** Start the Repositories per-context jobs (Fetch branches, quick fetch, sync, pull) with `StartWorkspaceJob(..., OperationScope.Context(ws, contextIdCapturedAtClick))`, as Changes does (`WorkspaceGitChanges.JobHelper.cs:90-102`).
  - Keep refusing in the **same** context: fetch and push both write `refs/remotes/*`.
  - Update the overlay and `RepositoriesNotificationDot` lookup, which use the path key (doc `01-product-model-and-user-workflows.md:231`).
- **16a.** Bind the selector to "this page's own job is running". Bind the actions to `IsBusyFor(PageJobKey, Context(selected))`. Jobs already capture the context at queue time, so switching mid-job is safe.
- **16b.** Generate the commit message first through `CommitGeneration` (no lock), then start the locked commit job. `PlanCommitTargetsAsync` already re-reads targets and reports `AddedSinceClick`, so files that change in between are handled.

**Tests:**
- An MCP operation in context A does not stop Fetch branches in context B; the same context is refused with the card and nothing starts.
- While a fake commit-message generation is blocked, `ListActive(ws)` is empty.
- A human job in context A does not make the Repositories selector predicate or `IsBusyFor(B)` true.

## 4 and 5. Progress: CI wait lines, level and wait time

**Where the strings come from**

| Text | Code |
|---|---|
| `waiting for CI on <sha12> (...)` | `Services/Merging/WorkspaceMergeOperations.cs:368` (wrapped as `Repo: ...` at :376). Counts come from `MergeSteps.cs:181`. |
| `Pushing 1 repository...\nLevel 5` | `Services/Workspaces/WorkspacePushService.cs:1141-1142`; also `:333` and `DependencyUpdateOrchestrator.cs:223` |
| `Waiting for N packages...\nmm:ss\nLevel N` | `WorkspacePushService.cs:494-500`. It is rewritten on every tick (:620), and `mm:ss` is the time *remaining*. |

**Model**
- `OperationProgress(string Message, int? Completed, int? Total)` (`GrayMoon.Application/OperationModels.cs:6`).
- All three adapters forward only `p.Message`: `WorkspaceOperation.cs:45`, `BackgroundJobHandle.cs:112`, `OperationModels.cs:217`.

**Consumers**

| Consumer | What it does with the string |
|---|---|
| The loading overlay | Parses the `\n` lines (and renders them correctly) |
| The Agents tile (`AiOperations.razor:267-274`) | Collapses the newlines: no `pre-line`, clamped to 3 lines |
| The nav tooltip | Shows the raw string |
| `gm_operation_status` (`McpOperations.cs:271-275`) | Returns the raw string to the AI |

**Fix: structured progress**
- Extend `OperationProgress` with:
  - `Stage`: Level n of m, or Wave w.
  - `Wait`: reason, `Since`, `Deadline`, found/needed.
  - `Repositories[]`: name, phase, PR number, full SHA, and passed/failed/running counts.
- Store it on `WorkspaceOperation` and the snapshot, and fix the 3 adapters.
- **Send times as timestamps.** The UI draws the countdown and elapsed time, so producers stop ticking every second. `Sequence` then changes only when real state changes, which also stops wasted wakes for MCP callers.
- Merge seeds one row per PR in the level, and each row updates in place instead of replacing the others.
- **UI:**
  - Level caption.
  - A separate wait chip, e.g. `Waiting for packages 3/5 · 4:12 left`.
  - The message.
  - A compact list of repositories with CI counts and PR number; the SHA goes only in the tooltip.
  - The Agents tile gets a meta row (level, elapsed time) and a determinate bar where possible.
- **MCP:** the receipt gets a `progress` object with `stage`, `wait` and `repositories`. The AI reads state instead of parsing prose.
- **Design check:** see `message-design-decided.md` (flat, no icons).

**Tests:**
- The adapters keep the structured fields.
- 2 PRs waiting for CI give 2 rows.
- A package wait does not raise `Sequence` on every tick.
- The tile renders the level and elapsed time apart from the message.
- The MCP receipt contains `progress.stage`.

## 6, 7 and 8. Feature creation via MCP: CodeGraph, versions, badges

UI and MCP already share one pipeline: `WorkspaceFeatureOperations.CreateFeatureCoreAsync` (:121-553).

**6 - CodeGraph** (confirmed in the log)
- `Services/Mcp/Tools/WorkspaceMutationTools.cs:241` never passes `createCodeGraphIndex`, so it is `false` (`WorkspaceFeatureOperations.cs:55, 515-516`).
- The UI's default comes from the dialog (`Components/Features/CreateFeatureModal.razor:163-176, 213`).
- In the 2026-12-15 log, the MCP create of `tape-readers` has no "CodeGraph init" line; the UI creates do.
- `GrayMoon/CLAUDE.md` says CodeGraph runs when `"codegraph": true`, so the document disagrees with the code.

**Fix for 6** (applies the rule above)
- Move the dialog's default rule into `FeatureCodeGraphService.ShouldIndexByDefaultAsync`: on when the CLI is installed and the Workspace switch is not `false`.
- The dialog uses that rule for its checkbox default.
- MCP always uses it and exposes no CodeGraph argument, because the user gets the same result as clicking Create with the defaults.

**7 - All badges red.** This is not MCP-specific, and version resolution did run.
- The log for context 108 shows "21 checked, 0 inherited", outcome `Resolved`.
- The parent branch `embedded-documents` has no `origin/` branch. The resolver decides *Own* (`EffectiveVersionResolver.cs:275-282`: `ParentBranchNotOnRemote` / `BaselineNotOnRemoteParent`), so expected versions are `0.1.0-tape-readers.N`.
- The csproj files reference `0.1.0-main.N`, so every edge is a mismatch.
- A UI create would look the same.
- **To confirm:** read `EffectiveVersionReasonCode` for context 108.

Secondary defects:
- (a) `SeedInitialFeatureProjectionsAsync` copies the Workspace's `UnmatchedDeps` (`WorkspaceFeatureOperations.cs:2028, 2063`) instead of `null` (pending).
- (b) Nothing recomputes the badge after `WriteEffectiveVersionAsync` (`WorkspaceRepositoryStateWriter.cs:1090-1134`; `RecomputeInputs` at `WorkspaceStateRecomputeScope.cs:57`). It works only because GitVersion syncs happen to land later.
- (c) *Own* decisions are not logged (`EffectiveVersionResolver.cs:213`).

**Fix for 7**
1. When a Feature repository has `HEAD == BaseCommitSha`, and the Workspace context has an inherited version for that commit, inherit it under a new reason, `ParentContext`. This is a database read, not a Worker call.
2. Recompute after `FeatureVersionStage.RunAsync`.
3. Seed `UnmatchedDeps = null`.
4. Log every *Own* reason.

**8 - Gray badge.** Gray "? of N" already exists and means *pending* (`WorkspaceRepositoriesRow.razor:24-25, 233-365`; `DependencyStats.cs:61-77`). A branch with no own commits is easy to detect: `HeadCommit == BaseCommitSha`.
- The right answer is to **show the parent's result**, which may be green or red. Fix 7.1 does that.
- Keep gray for the "not yet known" states: GitVersion pending, the stage still running, `Unresolved`, `ParentVersionProbeFailed`.
- Optional: gray with the tooltip "parent branch not published" for an edge into a repository at its branch point whose parent branch is not on the remote.

**Structure:** put the post-create steps (stage, recompute, CodeGraph default, context files) into one `FeatureReadyPipeline` that Repair also calls, so UI, MCP and Repair cannot drift apart.

**Tests:**
- A `null` flag with the switch on sends `InitCodeGraph`.
- At the branch point with the parent not on the remote, the Feature inherits, and its `UnmatchedDeps` equals the Workspace's.
- Writing an effective version updates `UnmatchedDeps`.
- A seeded row has `null`.

## 9 and 10. Dependency action card (Push Updated)

The card is `Components/Shared/WorkspaceActionNotificationPanel.razor` (hosted in `MainLayout.razor:19`). Its state is in `Services/Ui/WorkspacePendingActionsService.cs` (scoped).

**9 - Feature name**
- `WorkspaceNotification` (:17-25) has no context.
- The title is `@n.WorkspaceName` (`.razor:38`), and the link drops `?context=`.
- **Fix:**
  - Add `ContextId` and `FeatureName` (null for the Workspace).
  - Render the Workspace name as it is now, then the Feature name in a smaller, muted span (scoped CSS).
  - Link to `?context={ContextId}`.
- **Test:** `ComputeNotification` sets `FeatureName` for a Feature and leaves it null for the Workspace.

**10 - Reappears on every page change.** Triggers:
- every navigation (`OnLocationChanged` at `.razor:600-636`)
- every `WorkspaceSynced` and `ContextSynced` (`:542-556`)
- the end of an agent operation (`:527-530`)

`Dismiss` (`Service.cs:46-50`) only removes the card from memory. It is hidden only on the exact `/workspaces/{id}` path.

| Option | Rule |
|---|---|
| **A (recommended)** | Dismiss holds until the state changes. A fingerprint per (Workspace, context): repositories with their unmatched counts, out-of-date files and ahead/behind. The card stays hidden while the fingerprint matches, and the entry clears when the card goes away. |
| **C (combine with A)** | Navigation never *adds* a card; only a state change or a finished operation does. |
| B (not recommended) | Never pop up; show a nav badge instead. It hides real pending work. |

**Tests:**
- Dismiss, then the same state: stays hidden.
- A changed count: shown.
- A navigation refresh never adds a card.

## 14 and 15. MCP pull requests and scope

**15 - PR base**
- `Services/Mcp/Tools/PullRequestCreateTool.cs:31` exposes `baseBranch`, and `:80` falls back to `row.DefaultBranch`.
- The UI: `Components/Pages/WorkspaceRepositories.PullRequests.cs:46-94` gets the parent branch, and `Components/Modals/NewPullRequestTargetBranch.cs:31-73` resolves it: parent if it is on the remote, else default.
- **UI gap:** in the Workspace context, `GetParentBranchNamesByRepositoryIdAsync` returns empty (`WorkspaceFeatureOperations.cs:2257`). A Workspace branch created from `release/x` also targets `main`.
- **Fix:**
  - Add one `PullRequestBaseResolver`, used by both the modal and the tool. It reads the Feature parent, or `WorkspaceRepositoryBranchBaseline` in the Workspace context.
  - **Remove `baseBranch` from the tool.**
  - Refuse with `ParentBranchMissing` instead of falling back to `main`, and refuse `NothingToMerge`.
  - Report the chosen base in each target's message.
- **Tests:**
  - A Feature parent `develop` gives a base of `develop`. The existing assertion in `McpPullRequestToolTests.cs:67` expects `main` and must change.
  - A `baseBranch` argument is refused.
  - A missing parent sends nothing.

**14 - Scope per tool**

| Tool | Scope today | Verdict |
|---|---|---|
| `gm_pull_request_create` | The repositories the AI lists (`PullRequestCreateTool.cs:61-68`) | Gap |
| `gm_push_*` | Repositories with outgoing commits or no upstream (`PushTools.cs:50-62`) | Intended |
| `gm_merge_*` | Repositories with open PRs only (`MergeTools.cs:113`) | Gap (issue 2) |
| `gm_return_to_default*` | Every repository off its default branch | Fine |

`Resources/AgentSkills/graymoon-publish/SKILL.md:11,13` tells the AI to pick the repositories itself.

**Fix:**
- No array means every eligible repository, using the UI eligibility rules from `WorkspaceRepositories.PullRequests.cs:59-84` moved into a shared helper.
- One title and body for all PRs, as the UI dialog does (`NewPrFormResult`, `Components/Modals/NewPullRequestModels.cs:19-27`).
- Push the repositories that need it first, as the dialog does (`RepositoryIdsToPush`).
- Report the skipped repositories with reasons.

## 17, 11, 12 and 13. MCP tool surface, skills, plugin

These are not fixed in this round. They are covered in separate documents:

- `ideas/mcp-tool-surface-and-parameters.md`: #17, the tool surface and the per-parameter audit against the UI defaults.
- `ideas/graymoon-agent-plugin-and-skills.md`: #11 the plugin, #12 publishing a level early, #13 open questions first.

---

## Recommended course of action

Order: fix wrong behavior first (small, contained, testable), then the shared models, then the MCP redesign. The MCP redesign should **absorb** the fixes, not be blocked by them. Each fix ships with a regression test that fails on the old code, an architecture-document update, and a `Recent GrayMoon changes` bullet in `GrayMoon.Desktop/HISTORY.md`.

### Phase 1 - Correctness fixes (small, independent, about 1-2 days each)

1. **#15 PR base**: `PullRequestBaseResolver`, remove `baseBranch` from MCP, refuse when the parent is missing. This also fixes the Workspace-context UI gap. *Highest value: today it silently opens wrong PRs.*
2. **#6 CodeGraph default**: `bool?` plus a shared default rule. Also fix the `GrayMoon/CLAUDE.md` mismatch.
3. **#16b AI commit message outside the lock**, and **#16a selector and actions bound to the context**.
4. **#3 Repositories jobs context-scoped** (with the overlay and dot lookups).
5. **#1 Nav dot per Workspace**, with "needs a person" split from "running"; update doc 05. Confirm the related PLAUSIBLE `SetSelectedAsync` issue with a test.
6. **#9 Feature name on the card**, and **#10 fingerprint dismiss plus "navigation never adds"**.
7. **MCP parity with the UI defaults**, found by the parameter audit in `ideas/mcp-tool-surface-and-parameters.md`. Each one applies the rule at the top of this report:
   - `gm_return_to_default`: `deleteRemoteBranches` defaults to `true`, as the dialog does (`Components/Pages/WorkspaceRepositories.Modals.cs:73,80`). Today it is `false` (`Services/Mcp/Tools/ReturnToDefaultTools.cs:46`).
   - `gm_feature_remove`: delete the remote Feature branches when they exist, as the Remove dialog ticks by default (`Components/Features/RemoveFeatureModal.razor:889-896`). Today it never does (`FeatureRemoveTools.cs:180`).
   - `gm_changes_commit`: use the UI's offered mode, All when nothing is staged (`Services/GitChanges/WorkspaceCommitMode.cs:26-29`), instead of `stageAll = false`, which commits nothing for unstaged edits.
   - `gm_changes_commit`: return `ask_user` for repositories on their default branch, as the Changes page warns (`Components/Pages/WorkspaceGitChanges.MultiRepo.cs:159-167`).
   - `gm_workspace_update`: return `ask_user` before committing on a default branch, as the UI warns (`Components/Pages/WorkspaceRepositories.Update.cs:36-53`) and `gm_workspace_update_push` already does (`WorkspaceUpdateAndPushTool.cs:148-153`).

   Each comes with a test that fails on the current code, an update of the tool description and of the skill text that mentions the old default, and the MCP tool docs in `docs/architecture`.

### Phase 2 - Version and orchestration semantics

7. **#7 / #8**:
   - inherit from the parent context at the branch point (`ParentContext` reason)
   - recompute after the version stage
   - seed as pending
   - log *Own* reasons
   First read `EffectiveVersionReasonCode` for context 108 to confirm.
8. **#2 Merge returns branch-only repositories per level**, and gives a return plan when there are no PRs. First confirm the PLAUSIBLE "branch versions feed the next level" case with a test.
9. **#4 / #5 Structured progress**: model, adapters, timestamps instead of ticks, overlay, Agents tile, MCP `progress` object.

### Later - MCP and skills

#17, #11, #12 and #13 follow the two separate documents. #14 is fixed now only as far as the UI parity rule requires: `gm_pull_request_create` with no repository list covers every eligible repository, as the UI does.

### Open questions (excluding #11, #12, #13, #17)

Asked one at a time. All eight were answered on 2026-12-17; each answer is recorded under its question.

1. **#1 Agents dot**:
   - Count only the current Workspace, or also keep a global count in the catalog menu?
   - Should work that is only running, with nothing needing a person, light the dot at all?
   - **Decided 2026-12-17:** count only this Workspace, with two dot styles: a solid dot when something needs a person (approval, hold, authorization, recovery), and a hollow or pulsing dot while AI work is only running.
2. **#15 Parent branch missing on the remote**: the UI dialog falls back to the default branch, and the user sees it before clicking. With MCP no one sees it.
   - Refuse and ask (recommended), or fall back like the UI and report the base it used?
   - **Decided 2026-12-17:** refuse in both MCP and the UI. If the Feature's parent branch was never pushed (no upstream), GrayMoon never opens the PR to the default branch: it asks the user to push the parent branch first. MCP returns `ask_user` with `ParentBranchNotPublished`. The New Pull Request dialog stops preselecting the default branch for those repositories and shows the same request.
3. **#2 Branch-only repositories in a merge**:
   - Should GrayMoon return the safe ones (no PR, 0 ahead) to default automatically, before each level and when there are no PRs at all?
   - Or list them in the plan and wait for approval?
   - In a Feature, return to default does not apply. Do the branch-only repositories just stay until Remove Feature?
   - **Decided 2026-12-17:** return them automatically, level by level. In the main checkouts, before each level's Update and Push, GrayMoon returns that level's safe branch-only repositories (no PR, 0 commits ahead) to default. With no PRs at all, the merge becomes a return-to-default run, lowest level first. Risky repositories still need approval, and a repository with commits but no PR still blocks as `NeedsPullRequest`. In a Feature nothing returns: the worktrees stay until Remove Feature, as today.
4. **#7 / #8 Feature at its branch point, parent branch not published**:
   - Inherit the Workspace's versions, so the badges equal the Workspace's (recommended)?
   - Or show gray "? of N" with the tooltip "parent branch not published"?
   - **Decided 2026-12-17:** inherit the Workspace's result. This extends the existing inheritance in `EffectiveVersionResolver`: today a repository at its branch point inherits only when the parent branch is on the remote (`InheritedVerified`); otherwise it decides `Own` with `ParentBranchNotOnRemote`. The new step: when the parent branch is not on the remote, and the parent context (the Workspace) has a valid inherited effective version for the same commit, use that version (new reason `ParentContext`). It is a database read, with no new Worker call. Gray `? of N` stays for the not-yet-known states only.
5. **#3 Fetch while an AI operation runs in the same context**:
   - Keep refusing it with the "AI agent is working here" card?
   - Or queue it to run when the operation ends?
   - **Decided 2026-12-17:** keep refusing it with the "An AI agent is working here" card, which now names the operation and its level or wait. Fetch and push both write remote refs. A Fetch in another context runs.
6. **#16 Commit message written outside the lock**: if files change between writing the message and committing:
   - Commit only the files the message was written for, and leave the new ones?
   - Or put the message in the box as a suggestion and not commit?
   - **Decided 2026-12-17:** commit only the files the message was written for. Files changed or added in the meantime stay uncommitted and are reported (for example "2 files changed while writing - left for the next commit"), using the existing `AddedSinceClick` handling.
7. **#4 / #5 Wait display**:
   - Show the time left until the timeout, the time waited, or both?
   - Should the per-repository CI rows show counts (2 passed / 1 running) or one state word per repository?
   - **Decided 2026-12-17:** every value is its own labeled field, never joined into one sentence: `Level` 5 of 7, `Waited` 1:05, `Time left` 4:12, `CI` 3 of 10 done (with ", 1 failed" in red when something fails). The tile has a fixed height and never grows with the number of repositories: no per-repository rows and no SHAs on the tile. Repository names and per-repository CI state are only in the tooltip, the expandable details, and the Agents page detail view. No "label: value" colons in the text; the label is styled apart from its value.
8. **#10 Dependency card**:
   - Dismiss holds until the state changes, and navigation never adds a card (A+C, recommended)?
   - Or only a nav badge (B)?
   - Should a dismissal survive a page reload?
   - **Decided 2026-12-17:** A+C. A dismissal holds for that Workspace or Feature until the dependency state changes (fingerprint). Navigation never brings a card back or adds a new one; only a real change or a finished operation does. It is remembered per browser tab (circuit), not across a reload.
