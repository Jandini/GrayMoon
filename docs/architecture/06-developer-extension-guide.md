# 06 - Developer Extension Guide

Rules for changing GrayMoon without breaking its invariants. Every rule names the code that enforces it or the reference implementation to copy. Coding conventions (CRLF, ASCII hyphen, `sealed`, primary constructors, Worker DTO shape) live in `GrayMoon/AGENTS.md`, "Coding conventions"; DbContext and Feature-context rules also live in `GrayMoon/AGENTS.md` and `.cursor/rules/feature-context-scoping.mdc`. This document does not replace them.

## 1. Start by locating the ownership boundary

Before changing behavior, classify the feature.

### Local Git/filesystem behavior

Belongs in `GrayMoon.Worker`.

Examples:

```text
git command
filesystem read/write
project discovery
restore
Git Changes diff/status
hook processing
AI CLI execution and Git evidence collection
```

### Multi-repository orchestration

Belongs in `GrayMoon.App`.

Examples:

```text
dependency-ordered update
synchronized push
batch branch creation
batch PR flow
batch recomputation
```

### Reusable user/automation operation

Expose it through `GrayMoon.Application` where appropriate.

### Persisted read-heavy page

Prefer a dedicated query service.

---

## 2. Do not let pages become the domain layer

A page may own:

```text
modal visibility
button state
dialog wording
toast presentation
navigation
local selection
```

A page should not be the only place that knows:

```text
whether an operation is safe
how a multi-step operation works
how destructive eligibility is calculated
which repositories must be changed
```

Return to Default and Remove Feature (`AnalyzeRemoveFeatureAsync` -> plan -> dialog -> `RemoveFeatureAsync`) are the models to follow:

```text
headless analysis
structured plan
UI confirmation
headless execution
```

---

## 3. Preserve App-Worker separation

Never add code to GrayMoon.App that shells out to local Git, runs a CLI, or touches the developer's disk just because it is easier.

If App needs local state:

```text
define/reuse Worker command
send concrete request
Worker executes
return typed result
persist in App
```

This keeps Docker/web deployment valid: in Docker the App cannot see the developer's paths, so even `Directory.Exists` / `File.Exists` / `Path.Exists` answers must come from the Worker (for worktrees: `InspectWorktree`).

Enforcement: `GrayMoon.App.Tests/Conventions/FeaturesDiskAccessArchitectureTests` scans every `src/GrayMoon.App/Services/Features/*.cs` file (top directory only) and fails on `Directory.`, `File.` or `Path.Exists(`. `WorkspaceContextPathResolver.cs` is allow-listed because it only builds path strings. The test covers only that folder; elsewhere in the App the rule is enforced by review. The App's own files (database, `graymoon.key`, Worker secret, backups) are the only legitimate App disk access.

---

## 4. Use application contracts for reusable mutations

If a workflow is needed by:

```text
Blazor
REST
future automation
```

it should not have three implementations.

Preferred:

```text
IWorkspaceSomethingOperations
        |
        +- page calls
        +- endpoint calls
```

The endpoint should be thin. Pages and endpoints must not resolve `WorkspaceGitService`, orchestrators or `IGitChangesWorkerClient` directly (see `GrayMoon/AGENTS.md` "UI and API use application facades" for the allowed leftovers).

REST endpoints are registered in one place: `Program.cs` calls `ApiEndpointRegistration.MapApiEndpoints()` (`src/GrayMoon.App/Api`), which calls one static extension method per feature (`MapWorkspaceEndpoints()`, `MapConnectorEndpoints()`, ... in `Api/Endpoints`). Add a new group there; do not scatter `app.Map*` calls.

REST endpoints resolve the special Workspace context (`GetOrCreateSpecialWorkspaceContextIdAsync`); no endpoint maps `IWorkspaceFeatureOperations`. A new endpoint that should act on a Feature needs an explicit context parameter, not an implicit one.

### Progress reaches its target before `Report` returns

A mutation takes `IProgress<OperationProgress>?`. A service that wraps or forwards it (to the overlay operation, a job handle, a message action) builds the wrapper on `SynchronousOperationProgress` (`GrayMoon.Application`), which calls its handler on the reporting thread. Never build it on `Progress<T>`: that class posts each report to the synchronization context it was created on, and to the thread pool when there is none, as in a job body or a REST request. Reports then arrive out of order, or after the operation has returned its result (issue 577: Create Feature returned with no progress message delivered). `BackgroundJobHandle.ToOperationProgress`, `WorkspaceOperation.ToOperationProgress`, `OperationProgressExtensions.ToOperationProgress` and the overlay wrappers of `WorkspaceFeatureOperations` and `WorkspaceRepositoryOperations` are built this way; `OperationProgressDeliveryTests` fails on a `new Progress<OperationProgress>` under `GrayMoon.App/Services`, `GrayMoon.App/Api` or `GrayMoon.Application`. The handler runs on the operation's thread, so it must not touch page state. A page that wants its callback on the dispatcher creates a `Progress<T>` there (as `RemoveFeatureModal` does) or dispatches itself.

### The typed outcome (`OperationOutcome`)

`OperationResult.Outcome` (`src/GrayMoon.Application/OperationOutcome.cs`) is the typed form of what an operation did, for a caller that must not parse `Error` text, a toast or a log: a page, a REST client, a later MCP tool. It is additive: an operation that does not fill it returns the same JSON as before (the property is left out when null; `OperationResultContractTests` pins the old shapes).

```text
OperationOutcome        OperationId, Operation, WorkspaceId, ContextId, ContractVersion, DerivedState, Status
  Targets[]             OperationTarget (kind, name, RepositoryId, WorkspaceRepositoryId, path) + Status
    Steps[]             Step key, Status, ReasonCode, Message, Observed, Invalidated, RequiredAuthorization, CanRetry
```

- `OperationOutcomeStatus`: `Succeeded`, `NoOp`, `Skipped`, `Blocked`, `Failed`, `Cancelled`, `Unknown`, and `Partial` for an aggregate. `OperationOutcomeAggregate.Of` is the one rule for combining steps into a target and targets into a run: one part of unknown outcome makes the whole `Unknown`, a mixture of done and not done is `Partial`, skipped parts do not count next to parts that did something.
- `Unknown` means the command may have taken effect (a lost reply). It is never reported as `Failed`, and the facts named in `Invalidated` are read again before anything is retried.
- A step is independent: a removed worktree with a kept branch is a `Succeeded` step and a `Skipped` step, not one success or one failure.
- `ReasonCode` is one of `OperationReasonCodes`. A code is never renamed; add new ones there. `Message` is for people.
- `RequiredAuthorization` (one of `OperationAuthorizations`) names the consent a `Blocked` step needs. A consent is for the named target and the evidence the caller saw; an operation never widens it and never retries with force on its own.
- `Observed` / `Invalidated` (`OperationFactGroups`) say which groups of repository facts the step established or made stale.
- Enums of this contract are written as names in JSON. Raise `ContractVersion` only for a change an existing reader could misread.

A new operation that reports per repository builds its outcome from the same step results it persists, so the UI, REST and automation read one truth. Test a new producer the way `OperationOutcomeContractTests` does: serialize the result and read the JSON as a caller that knows nothing about the UI.

---

## 4A. Update and Push is one entry point

A start of Update and Push from a page, popup, Prepare Workspace, REST or a future automation calls `IWorkspaceUpdateAndPushOperations.ExecuteAsync` and nothing else. Do not call `IWorkspaceUpdateOperations` and `IWorkspacePushOperations` one after the other from UI code; `UpdateAndPushEntryPointArchitectureTests` fails when a member under `Components/**` does. To add a new caller:

- Capture the `WorkspaceFeatureContextId` once, when the user acts, and build an explicit `StartUpdateAndPush` (levels, commit message, restore, `Origin`).
- When the UI warns about the default branch, take the targets from `GetDefaultBranchReviewAsync` and pass `ReviewedDefaultBranchRepoIds`, so a stale confirmation is refused.
- Show the result with `UpdateAndPushResultPresenter`. On `ApprovalRequired`, ask the user and only then send `ApproveNormalPushContinuation`; never approve on the user's behalf.
- Run the call inside the surface's job or lock (`BackgroundJobService` or `RunExclusiveAsync`); the job body only calls `ExecuteAsync`.

Changing the engine: `UpdateAndPushOrchestrator` talks to `IDependencyUpdateLane` and `IPushLane`, so test ordering and failure handling with fake lanes (`UpdateAndPushOrchestratorPipelineTests`). A push lane that stops must end its task (return or throw) after reporting the level error: the engine reads that as the signal to stop the update at its next level boundary (`04-runtime-communication-and-concurrency.md` section 6). A warning that must not stop the run, such as a failed restore, is reported on the repository; when warnings are all a push reported, the result is `OperationResult` with `Success` true, `Warnings` and `WarningSummary` (`PushOperationResult.TryDoneWithRestoreWarnings`), and callers show the summary (`ShowRepoErrors` warning callback, `UpdateAndPushNoticeKind.Warning`) instead of a failure. A `Pipelined = false` result must stay free of side effects, because the coordinator then falls back to the sequential path. Policy (update failure gate, approval, default-branch refusal) belongs in the coordinator, not in the engine or the callers. See `02-system-architecture.md` section 8A.

## 5. Use query services for large pages

Do not load the full Workspace aggregate with every navigation property for grids that may contain many rows.

Follow existing query patterns:

```text
CountAsync
GetIndexAsync
GetPageAsync / GetByIdsAsync
GetSnapshotAsync
GetHeaderStateAsync
```

Design indexes together with the query (indexes for existing databases are a strict migration step, section 20). Avoid N+1: `IWorkspaceBranchOperations.GetBranchesForRepositoriesAsync` is the reference bulk read (one fresh DbContext, a fixed number of queries whatever the repository count, guarded by a query-count test).

---

## 6. Persist expensive observations

If obtaining state requires:

```text
Git
GitVersion
GitHub API
package registry
filesystem scan
project parse
```

consider whether the UI should render a persisted projection first.

GrayMoon favors fast persisted reads plus background refresh. Keep network calls off the page-open path.

---

## 7. Define state authority

For every new persisted field answer:

```text
Who is authoritative?
When is it refreshed?
When is it invalid?
Can another operation know only part of it?
What is the correct uniqueness key (does it need the context id)?
Is it per machine (DB only) or shared (graymoon.json)?
```

Do not store values that cannot be reliably refreshed or invalidated.

---

## 8. Respect partial repository snapshots

`WorkspaceRepositoryStateWriter` intentionally writes only probed groups.

When adding new repository state:

- add a clear snapshot group;
- mark it probed only when the operation truly obtained authoritative data; a step skipped by profile or failure reports `*Probed = false`, never `true` with null;
- test that unrelated partial operations preserve existing values.

A new Worker path that reads state for a notification goes through `IRepositoryStateProbe`, which stamps the capture (`CaptureSession`, `CaptureStart`, `CaptureEnd`); one that builds a snapshot itself takes `RepositoryStateCaptureClock.Next()` before its first read and after its last. Never copy stamps from one snapshot to another and never invent them on the App side: a snapshot without stamps is ordered by arrival, which is correct, while wrong stamps make the App drop a newer report. An App operation that writes state it read through a Worker command passes `RepositoryStateWriteOptions.OperationStartedAt` (read before the command was sent). A caller that needs to know whether its write changed anything reads `RepositoryStateWriteResult.Changed` instead of comparing rows itself. When stored state cannot be trusted (two reports of unknown order, evidence that was lost), ask `IRepositoryStateReconciler.Request` for one read of that repository; do not start a Sync of the Workspace.

A hook can be lost, so no feature may depend on a hook as its only source of a stored fact. Commit and branch are covered by the drift check (`RepositoryStateDriftMonitor`, fed by every Git Changes status snapshot). A new stored fact that only a hook reports needs its own recovery: a value the periodic audit already reads, or a read at the start of the operation that depends on it.

Hook paths send partial snapshots too (`RepositoryStateSnapshot.IsBranchRefsOnly` from the `reference-transaction` hook carries branch lists only). A new hook-driven field must be null-when-unknown so `SyncCommandHandler`'s "persist only non-null fields" semantics hold.

---

## 9. Batch recomputation

An operation that decides from stored state what to change (which repositories to push, which versions to write) first waits for the Git events that are not applied yet (`PendingSyncNotificationWait.WaitAsync` on `IWorkerSyncNotificationBarrier`) and then runs the start check that makes the facts it needs authoritative (`EffectiveVersionStartCheck` for versions). Update, Update and Push, Prepare Workspace and bulk Push do both. When a new input can change an effective version decision without changing the commit, add it to `EffectiveVersionResolver.EvidenceKeyOf`; a decision is reused only while that key is unchanged.

A hook batch runs the context recompute only when a state write changed one of `WorkspaceStateRecomputeScope.RecomputeInputs`. When you add a stored field that the effective-version resolver, the file-version check or the dependency stats read, add it to the comparison in `WorkspaceRepositoryStateWriter` (`TrackedValues`) under a group that is a recompute input, and add a case to `ScopedRecomputeTests`; otherwise a hook that changes only that field leaves the derived state behind. A field none of the three reads belongs to a group that is not an input.

When one user action updates several repositories:

Bad:

```text
repo A write
recompute whole Workspace
repo B write
recompute whole Workspace concurrently
repo C write
recompute whole Workspace concurrently
```

Good:

```text
repo A write
repo B write
repo C write
all complete
recompute once
broadcast once
```

Use the existing recompute-scope pattern: `WorkspaceStateRecomputeScope.RecomputeDependencyStatsAsync` is the only sanctioned recompute entry, and a hook burst is recomputed once per batch by `WorkerSyncNotificationQueue` (04, "Hook sync batches"). That recompute and a pull's go through `SyncRecomputeCoalescer` (keyed `"{workspaceId}:{contextId}"`, at most one run per key at a time, every caller's write included in a run that started after it), so they never overlap. A new step of the hook flow goes in `SyncCommandHandler.ApplyAsync` when it is per repository and in `CompleteAsync` when it is per context; never add a per-notification recompute or a Worker call for data the context state already stores. `ReturnToDefaultUnattendedBatchAsync` is the reference bulk flow (parallel per-repo work, one recompute and broadcast at the end, only if something changed).

---

## 9A. Parallelizing multi-repository work

Guiding principle: do less work and launch fewer processes before adding parallelism.

Recipe:

1. Fan out only Worker calls, HTTP calls, or work that has its own DI scope or `IDbContextFactory` context.
2. Bound with `SemaphoreSlim(Math.Max(1, WorkspaceOptions.MaxParallelOperations))` (default 16), or `GitChangesOptions.MaxParallelRepositoryOperations` (default 8) for Git Changes. No hard-coded constants.
3. Collect results per item and merge them in input order.
4. Use per-item try/catch so one repository's failure is attributed to it; let `OperationCanceledException` through.
5. Persist once at the end through one context (or each item through its own factory context).
6. Test with `FakeWorkerBridge` + `ConcurrencyProbe(limit)` (`WorkspaceGitServiceParallelismTests`; the limit makes the calls wait for each other), including a limit of 1.

Must stay sequential:

| Work | Why |
|---|---|
| Dependency-level loops (`DependencyUpdateOrchestrator`, `WorkspacePushService`) | Level N+1 consumes level N's versions/packages. Overlap is only the two-lane Update and Push (`UpdateAndPushOrchestrator`). |
| Writes through the shared scoped `AppDbContext` | Not thread-safe (section 20E). |
| `WorkspaceFeatureReconciler` apply | Single-flight by design. |
| Git Changes monitoring and line-stats sweeps | Each scan is already bounded. |
| Single-reader channel queues (`FeatureRemovalQueue` dispatcher, `WorkspaceGitChangesWriteQueue`, `WorkerSyncNotificationQueue`, `SyncBackgroundService`) | Ordering and SQLite writer serialization. |
| Worker `DotnetRestoreCommand` | Shared `obj/` and NuGet cache. |
| The sync snapshot itself (`LibGit2SharpLocalGitSnapshotReader`) | Do not parallelize it internally. |

Process counts are a contract: refactoring Git code must not add `git` launches (`GitServiceFewerProcessesTests`, `GitHooksLocationCacheTests`).

---

## 10. Dependency graph changes

If a feature affects dependency semantics, inspect all dependency sources:

```text
physical project PackageReferences
configured file tokens
generated packages
custom dependencies
the Workspace-role repository (always top level, edges into it dropped)
```

Also inspect all consumers:

```text
Repositories grouping
Update
Push Updated
synchronized push
package wait
Dependencies page
badges
notifications
restore planning
```

Changing only the graph page is not enough. Dependency state exists only when the profile `UsesDependencyGraph` (section 20C), and Feature edges into a repository whose context `GitVersionPending` is true are pending, never matched or mismatched, unless its stored inheritance is valid for its HEAD (`EffectiveVersionRules.IsInherited`).

---

## 11. Branch/tag changes

Remember that GrayMoon persists both:

```text
ref inventory
current checkout state
```

Keep synthetic detached-HEAD descriptions out of persisted real branches.

Rules:

- Branch row changes go through `RepositoryBranchWriter` (`PersistAsync` for a full refresh; `AddLocalBranchesAsync`, `AddRemoteBranchAsync`, `RemoveBranchAsync`, `PruneRemoteBranchesAsync` for single changes). Remote rows are `origin/<name>`, normalized only there (`ToRemoteBranchName`). These methods never touch tags. Remove a row only after git confirmed the delete. Test: `FeatureBranchPersistenceTests`. The writer never sets a checkout's tag, branch or upstream flag: pass the context to `WorkspaceGitService.PersistBranchesAsync(contextId, ...)` or call `WorkspaceRepositoryStateWriter.ApplyTagRefreshAsync` / `ApplyAsync`. Test: `FeatureContextBranchRefreshScopingTests`.
- Any new branch or tag mutation that can run in a Feature context must call `IFeatureBranchGuard.CheckAsync` (rules and messages in `FeatureBranchPolicy`). A Feature keeps every repository on its Feature branch (or detached at its pinned tag); the guard is enforced service-side for dialog, REST and bulk paths, so a new entry point is not protected by the dialog alone.
- **Eligibility is asked of the policy, never read from the tag or the read only flag.** The parts and how they fit are in 02, section 7B. Whether an operation may run on a repository (on a tag, read only, a read only snapshot in a Feature, archived on the provider) is decided by `RepositoryOperationPolicy` (`GrayMoon.Application/Repositories/Policy`). Code that holds rows uses the `Allows(operation)` extensions; a service that loads its own rows uses `IWorkspaceRepositoryOperationPolicy` (`PartitionAsync` for a set, `EvaluateAsync` for one repository); a database query uses `RepositoryOperationPolicyExpressions`. Do not write `!wr.IsOnTag`, `!wr.IsReference` or compare `CheckedOutTag` for a decision: `RepositoryPolicyConventionTests` fails. Service paths leave a repository that is not allowed untouched: a bulk action skips it and returns it in `Skipped` (never a failure, never silent), an action on one named repository is refused with the policy message. Switching onto a tag (which records the pin) and leaving a tag through GrayMoon are intentional. The rule table is in 05.
- **Checklist for a new operation.** (1) Add a value to `RepositoryOperation` and a row to the rule table: on a tag, read only, snapshot, and `AllowedWhenArchived` when the provider would reject it. (2) Add it to the expected sets of `RepositoryOperationPolicyMatrixTests`; the test fails until it has an answer. (3) Enforce it in the service, not only in the page, with the scope that fits (`Bulk` skips, `Individual` refuses). (4) Report skips through the existing `Skipped` list and `RepositorySkipSummary`. (5) If the operation changes the branch or commit of a read only repository in the special context, record it with `SetRepositoryReferenceRevisionsAsync`; recording must never fail the operation. (6) A read only state change itself goes through `IWorkspaceReferenceOperations` only: it is a structural operation and runs the activation check.
- Never drop, cap or delay tags to speed up a sync.

When branch state changes, consider:

```text
PR invalidation
Actions branch cache
GitVersion
commit counts
default divergence
upstream
tags
dependency/version state
hooks
tag pins in graymoon.json (special Workspace, Source repos)
branch occupancy (Feature / Workspace / external worktree)
```

---

## 12. Git Changes changes

Do not bypass the snapshot pipeline.

A new mutation should converge to:

```text
Worker mutation
authoritative status snapshot
versioned cache
App write queue
SQLite
browser invalidation
```

Preserve:

```text
path validation (GitRepositoryPathValidator)
large pathset handling (GitPathspecStdinWriter)
watcher debounce and sync suppression (IGitChangesRefreshSuppressor)
separate read/diff Worker pools
```

Ignore rules have a single predicate: `IGitIgnoreSession.IsExcluded(path, GitPathKind)` (LibGit2Sharp; tracked paths are never excluded). No `git check-ignore`, no fail-open, no swallow-to-empty, no CLI fallback; a discovery failure means "not probed", never `[]`. Staging never uses `git add -f`.

### Git Changes and Monaco rules

- **Change detection is driven by the Worker's watchers, never polled from the browser.** Opening or reloading the page reads the stored projection and never triggers a scan. (The scan that can run when a Workspace is opened after nobody had it open belongs to the layout, `WorkspaceGitChangesActivation`, not to the page.)
- **The browser never receives a snapshot payload.** The App stores the snapshot and broadcasts a small signal; the page reads the projection again through `WorkspaceGitChangesReadService`.
- **Every Git Changes write to SQLite goes through `WorkspaceGitChangesWriteQueue`**, the snapshot of a stage, unstage or commit too. There is no separate optimistic UI state.
- **Monaco's CSS must survive enhanced navigation.** Keep the restore of the injected `<head>` nodes in `GitDiffViewer.razor.js` (`trackHeadInjections`, `restoreHeadInjectionsIfMissing`, `ensureEnhancedLoadListenerAttached`), both the call in `init()` and the `enhancedload` listener. `data-permanent` does not replace it, and turning enhanced navigation off for a link is not a fix. Why is in 05, "Monaco diff viewer".

---

## 12A. Documents changes

- The Documents page gets everything through `IWorkspaceDocumentsOperations`. It does not run Git, start a watcher or write the App database; Git status comes from the stored Git Changes projection.
- The catalog (`<context-root>/.graymoon/documents.db`) is a cache the Worker owns. Do not store anything there that cannot be rebuilt by a scan, and do not read it from the App.
- A schema change of the catalog raises `DocumentCatalogStore.SchemaVersion`; a database with another version is replaced by the next scan. There is no migration.
- One list of markdown extensions: `MarkdownFileExtensions` (Common). The Changes preview, the link resolver, the Worker's walk and the overlay query all use it; the SQL filter in `GetGitOverlayAsync` lists the same extensions and is followed by the exact check.
- One place for status letters, texts and colors: `GitChangeStatusPresentation`, used by the Changes tree and the Documents grid.
- Heavy in-memory work of the page (merge, filter, sort, tree) runs in `Task.Run` on captured values and is assigned on the dispatcher after a version and generation check. Keep it that way: the catalog can hold 200,000 rows.
- The Worker opens SQLite connections with pooling off and closes them before a command returns. A connection kept open would block Remove Feature.
- The Worker is Native AOT: SQL goes through `Microsoft.Data.Sqlite` commands with parameters; no ORM, no reflection-based mapping.

### Documents page rules

- **Never reload the open document through `ShowAsync` / `setHtml`.** They flash and lose the reader's place. New content of the open document goes through `updateHtml` of `MarkdownDiffViewer.razor.js` (`UpdateHtmlAsync`), which replaces only the changed blocks.
- **Every Documents command of the Worker takes a shared `IRepositoryAccess` lease and keeps no connection open**, so a removal is never blocked.
- **The App database stores nothing about documents.**
- **The page calls only `IWorkspaceDocumentsOperations`** for data.

---

## 13. SignalR changes

Use browser hub events as invalidation signals.

Avoid sending giant domain objects to every circuit.

Handlers should:

```text
filter identity (workspace and context id)
debounce where needed
reload persisted state
```

Context-aware events (`ContextRepositorySynced`, `ContextSynced`, `ContextGitChangesUpdated`) carry the context id; legacy events are for the special Workspace. If a new event can fire very frequently, plan backpressure/debounce.

---

## 13A. GitHub polling rules

- **The rate-limit pause lives in `IGitHubRateLimitTracker` (singleton, keyed by connector name), never in a field of a service.** Push resolves its own `GhaWorkflowLiveFeedService` from another DI scope, so a field would not be shared with the terminals on the page. Through the tracker a 429 hit by one poller pauses every poller of that connector.
- **`GitHubService.GetWorkflowRunsForBranchAsync` (the run status) is never cached.** Only what does not change from tick to tick is: the workflow list, `workflow_dispatch` support and the length of a finished run.
- **Never read the `?branch=` or the `?head_sha=` run list alone for current state.** GitHub adds a new run to a filtered list only minutes later (issue 560). Merge it with the repository's latest runs of every branch.
- **Pick the newest run with `GitHubWorkflowRunRecency.NewestFirst` (`created_at`), never by `updated_at`**, which GitHub rewrites on old runs.
- **The end time of a finished run is never `updated_at`.** It is `run_started_at` plus the run's length from the timing endpoint. Only a run that is still going uses `updated_at`.
- **A new GitHub poll follows the poll-schedule rule** (issue 567): it does not ask about every row on every tick, its rate depends on what can change soon, and it is bounded for a large Workspace. A 304 is free against the hourly quota but counts toward the secondary limit. Examples: `PullRequestPollSchedule`, `WorkspaceActionsPollSchedule`. See "GitHub polling and the call rate" in `04-runtime-communication-and-concurrency.md`.
- **An empty run list of a repository with active workflows is read again, up to 2 more times, before it counts as "none"** (`GetBranchRunsConfirmingEmptyAsync`): GitHub sometimes answers 200 with zero runs for a branch that has runs.

---

## 14. Background operation changes

Every long-running mutation must define:

```text
operation lock scope (structural Workspace, one Feature context, or none)
progress
cancellation
page disposal behavior
error aggregation
final persistence
final broadcast
```

Lock scopes (`IWorkspaceOperationLock`, implemented by `OperationCoordinator` over `WorkspaceOperationRunner`; inside an admitted operation whose scope covers the request, a facade start joins it instead of locking again):

- `TryStartStructural` locks the whole Workspace and is refused while any context mutation runs. Current structural kinds: `create-feature`, `repair-feature`, `rollback-feature`, `remove-external-worktree`, `enable-workspace-repository`, plus legacy `TryStart` and REST `WorkspaceCommandHttp.RunExclusiveAsync`.
- `TryStartContext` locks one context and is refused while the Workspace is structurally busy. A page job takes a context lock through `BackgroundJobService.StartWorkspaceJob` with a descriptor from `OperationDescriptors` and the context captured at queue time (Git Changes), or through a `WorkspaceJobKeys.ContextOverlayKey` job key. Never call the runner's start methods: `OperationStartConventionTests` fails.
- Remove Feature takes no Workspace lock: it runs in `FeatureRemovalQueue` (at most `IFeatureRemovalQueue.MaxConcurrentRemovals` = 4 at once) so Sync and every other operation keep working. It reserves the context of its Feature, which takes no new work. Code that must not run during a removal cannot rely on `IsWorkspaceStructurallyBusy`.

Do not depend on page-owned scoped services after the component is gone unless the work creates its own scope. A job body that calls back into the page after its Worker work must guard on `_disposed` (see `GrayMoon/AGENTS.md` "Blazor page jobs: page state only on the dispatcher", rule 4). The same holds for an event handler that is still awaiting when the user leaves the page: a page that cancels its work in `Dispose` (Repositories cancels Fetch) returns from the cancel path without reloading, and every `ResetAndLoadFromTopAsync` returns before `DebouncedQueryLoader.BeginQueryCycle` when the component is disposed, because the loader throws `ObjectDisposedException` once disposed and that exception would end the circuit. A component that releases a script object in `DisposeAsync` treats `JSDisconnectedException` and `TaskCanceledException` as "the circuit is gone" (`FilterSearchInput.ReleaseClientAsync`).

Service lifetime rules:

- No singleton or hosted service holds per-circuit state. UI notification state lives in scoped services: `IToastService` is scoped (one per browser tab), so a toast shows only in the tab that raised it. A singleton that has something to tell the user raises an event, and a per-circuit component shows it (`FeatureRemovalQueue.Completed` to `MessageCorner.razor`). The other message services of the corner, `MessageCornerService` and `WorkerNoticeService`, are scoped too.
- Do not inject a scoped service into a singleton. In Development the container is built with `ValidateScopes` and `ValidateOnBuild` (`Program.cs`), so that mistake stops startup, and `ServiceContainerConventionTests` builds the same container (`GrayMoonServiceRegistration.cs`) with both flags in every test run; `ToastServiceLifetimeTests` checks the toast consumers.
- A component or scoped service that subscribes to a singleton (`WorkerConnectionTracker.OnStateChanged`, `WorkerQueueStateService`, `IFeatureRemovalQueue.Completed`) keeps the delegate in a field and removes it in `Dispose`. Do not subscribe during prerender (`RendererInfo.IsInteractive`) or from the statically rendered `MainLayout`.
- `BackgroundJobService.StartJob` may refuse a start; it then shows the tab a warning toast itself. Check `BackgroundJobHandle.WasStarted` (or `IsRunning` beforehand) before reporting your own work as running or completed, and do not add a second "already running" message.

---

## 15. Worker command changes

Worker DTO conventions:

```text
typed request/response classes
explicit JSON property names ([JsonPropertyName("camelCase")])
null validation in handlers
sealed classes
```

Command handlers should remain narrow.

Adding a Worker command touches (the `.claude/skills/add-worker-command` skill walks through the same steps):

```text
GrayMoon.Worker/Jobs/Requests + Jobs/Response      sealed DTOs; derive from WorkspaceCommandRequest when the command works on Workspace paths
GrayMoon.Worker/Commands                           ICommandHandler<TRequest, TResponse>
Cli/Handlers/RunCommandHandler.cs                  AddSingleton<ICommandHandler<...>, ...>()
Services/CommandDispatcher.cs                      constructor parameter + _executors entry
Services/CommandJobFactory.cs                      DeserializeRequest case (without it the payload is not deserialized)
Services/WorkerJsonContext.cs                      [JsonSerializable] for the request and the response type (Native AOT: a type missing here fails at run time)
Jobs/CommandContracts.cs                           implement ICommandOutcome on a response with Success; the request interfaces for WorkspaceId, RepositoryName, WorkspaceName
GrayMoon.Abstractions/Worker/WorkerHubMethods.cs   name constant (preferred; older commands use literals)
Services/WorkerCommandPoolRouter.cs               pool selection, called from Hosted/SignalRConnectionHostedService.cs, see below
App call site                                      IWorkerBridge.SendCommandAsync(name, args, ct), deserialize WorkerCommandResponse.Data, see below
GrayMoon.Worker.Tests                              handler test
```

A command that fails sends its payload too. The Worker sets `WorkerCommandResponse.Success` to false and `Error` to the text of the payload when an `ICommandOutcome` reports a failure (`JobBackgroundService.GetCommandSuccessAndError`), and it leaves the payload in `Data`. The App reads `Data` first whenever the payload of a failure holds more than its text (a failure kind, the state that is left, one result per repository). Only a response without a readable payload means that there was no answer. In App tests the scripted bridges send every answer in this form (`Support/WorkerAnswers.cs`).

Pool selection is by command name in `Services/WorkerCommandPoolRouter.cs` (called from `Hosted/SignalRConnectionHostedService.cs`):

| Pool | Commands | Option (default) |
|---|---|---|
| Read (`ReadOnlyCommands`) | `GetGitChangeStatus`, `EnsureGitChangesWatchers`, `ListGitWorktrees`, `InspectWorktree`, `GetGitChangesMonitoring`, `ListWorkspaceRootFolders`, `InspectWorkspaceFolder`, `ReconcileDocumentCatalog`, `GetGitBranchHistory` | `MaxConcurrentReadCommands` (8) |
| Diff (`DiffCommands`) | `GetGitFileDiff`, `CheckFileVersions`, `ResolveGeneratedPackageReferences`, `HoldWorktreeHookSyncs`, `ReadDocumentCatalog`, `ReadDocumentFile`, `CompareGitRevisions`, `GetGitRevisionFileDiff`, `GetGitRevisionTree`, `GetGitRevisionFile` | `MaxConcurrentDiffCommands` (4) |
| Code symbol | `QueryCodeSymbols` | fixed: 1 (queue of 8) |
| AI (`AiCommands`) | `CollectGitEvidence`, `GenerateAiText`, `GetAiProviders` | `MaxConcurrentAiCommands` (4) |
| Main | everything else, including worktree create/remove and CodeGraph | `MaxConcurrentCommands` (`ProcessorCount * 2`) |

Add a command to a fast pool only when it is a quick read that must not queue behind long writes.

Rules:

- **Path contract.** A command that resolves repositories under a Workspace root must take `WorkspaceRoot` and `WorkspaceRepositoryName` (from `WorkspaceCommandRequest`) and resolve paths with `WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, workspaceRepositoryName)`, so the Workspace-role repository maps to the root itself. App side, build arguments from `WorkerWorkspaceArgs(WorkspaceRoot, WorkspaceFolderName, WorkspaceRepositoryName)`. `WorkerSendSiteGuardTests` fails any App anonymous payload that has `workspaceRoot` and `repositoryName(s)` but no `workspaceRepositoryName`.
- **Capabilities.** A command that does profile-dependent enrichment reads `request.EffectiveCapabilities` (null = legacy full enrichment). If its request carries `WorkspaceId` + `Capabilities`, add it to the explicit list in `CommandDispatcher.WarmWorkspaceCapabilities` so hook syncs can reuse the cached profile.
- **Version lock.** App and Worker ship together (`WorkerVersionPolicy`; on `VersionMismatch` `WorkerBridge` refuses everything but `SelfUpdate` and `GetHostInfo`). Do not add per-feature Worker capability flags or old-Worker fallbacks. Never change the `SelfUpdate` payload (`installUrl`). An operation that must not start without a usable Worker checks `IWorkerBridge.GetUnavailableReason()` before it mutates.
- **Processes.** Launch processes only through `ICommandLineService` or `IBoundedProcessRunner` (both wrapped by the repository-access broker, section 15A); never `Process.Start` ad hoc. Use `IBoundedProcessRunner` (argument list, output caps, no argument logging) for anything that can produce unbounded output or carries user content.
- **Remote auth.** Remote Git operations get credentials from the existing remote-auth path (`GitRemoteAuth`); see section 16.
- **File writes into a repository** use `WriteRepositoryFile` semantics: a unique temp file + move, reject absolute, `..` and `.git` paths and a folder target, optional `onlyIfChanged`, and an optional compare and swap (`expectedSha256`: replace only while the file has that SHA-256; `mustNotExist`: create only). A failed expectation writes nothing and answers `conflict` with the current hash (null: no file), or success when the file already holds the wanted bytes; writes to one path are serialized inside the Worker.
- **GitVersion.** Ask for a version only through `IRepositoryVersionProvider` (`RepositoryVersionOptions`: `NonNormalize`, `CommitSha`, `BranchName`). GitVersion takes one argument string, so a SHA or branch name that goes into it passes `GitVersionArguments` first. A version for another branch than the checked-out one needs `BranchName` (which adds `/b` and `/nocache`) and must be checked with `GitVersionBranchPoint.DescribeOtherBranch`, because GitVersion answers for another branch without failing; `GitService` refuses an answer for another commit (`04-runtime-communication-and-concurrency.md`, sections 16C and 16D). `GetGitVersionAtBranchPoint` (effective versions) and `GetGitVersionAtDefaultTip` are the examples.
- **Effective versions.** Code that compares a producer's version with what its consumers reference reads `WorkspaceProjectRepository.GetContextVersionAndLevelByRepoAsync` (the effective version), never `GitVersion` directly; code that needs the calculated version reads `GitVersion`. A new bulk operation that changes repositories and depends on package versions runs `EffectiveVersionStartCheck` before its first change, and a new bulk push path selects through `GetRepositoryIdsNeedingPushAsync` (`05-user-capability-reference.md`, Push).

---

## 15A. Repository access broker (Worker)

`IRepositoryAccess` (`GrayMoon.Worker/Abstractions/IRepositoryAccess.cs`, singleton) is the single Worker owner of "who may touch this folder now". Removal (`GitWorktreeService.RemoveWorktreeAsync`, `FeatureFolderCleaner`) takes an exclusive claim; everything else takes a shared lease. The claim releases watchers, cancels `ReadOnly` holders at once, gives `Mutating` holders 5 s, waits up to 15 s, then kills only processes the Worker itself started.

Rules for new Worker code:

- A process launch through `ICommandLineService` / `IBoundedProcessRunner` is leased automatically (`RepositoryAccessCommandLineService`, `RepositoryAccessBoundedProcessRunner`). The access kind comes from `GitAccessClassifier`: known read-only git subcommands are `ReadOnly`, anything unknown is `Mutating`. Add a new read-only git subcommand to the classifier only if it truly never writes.
- A new LibGit2Sharp `Repository` open, file walk or other direct folder use must take `TryAcquireShared(path, kind)` for exactly its lifetime and dispose it. A null lease means the path is being removed: throw `PathUnderRemovalException` (an `OperationCanceledException`). Honour `lease.Yield`: stop and dispose when it fires.
- A long-lived handle holder (like `GitRepositoryWatcher`) must register through `RegisterReleasable` and implement `IReleasable.Release()` idempotently, never restarting itself; ancestor watchers register `IRepositoryAccessObserver`.
- App side, `ErrorCode = "PathUnderRemoval"` from `GetGitChangeStatus` is an expected outcome, not an error. Code that creates or removes a context's folders pauses `IWorkspaceGitChangesMonitoringPause` for it with `using`; the scanner enforces the pause and its end requests the audit, so callers neither check it nor request a scan (04 section 9A). The pause does not replace the claim: for what may touch a folder, the Worker is authoritative.
- A `RepositoryAccessException` means the Worker could not release its own handles. Treat it as a defect, not an outcome to handle.

Git configuration rules: `core.longpaths=true` only on Windows, only in the repository's common local config (`RepositoryConfigurationInitializer`, and `git clone -c` for a new clone); `git config --global --add safe.directory` only after `CheckRepoSafeAsync` reports dubious ownership; no other global or system config writes.

---

## 15B. Adding an AI CLI provider

AI generation runs on the Worker: `CollectGitEvidence` -> `AiPromptBuilder` (Common) -> `GenerateAiText` (one CLI process per click, run by `AiCliRunner` through `IBoundedProcessRunner`). A provider is an `IAiCliAdapter` (`GrayMoon.Worker/Services/Ai/AiCliAdapters.cs`).

To add one:

1. `GrayMoon.Common/Ai/AiProviderConfiguration.cs`: add the id to `AiProviderIds` (constant, `All`, `DisplayName`) and, if needed, a `DefaultModel` entry. Models are validated by `AiProviderConfiguration.IsValidModel`.
2. Implement a `sealed` `IAiCliAdapter`: `ProviderId`, `ExecutableNames` (preferred first), `HasNoTools` (true only if the CLI can run with no tools at all; shown to the user), `Prepare` (argument list for the per-run empty work folder) and `Interpret` (parse the answer, classify failures into `AiGenerationErrorKind`). Also `KnownEnvironmentVariables` (variables the CLI reads that a user may want to set; shown as name suggestions on the Worker page Environment tab while the CLI is installed; an empty list is fine) and `SuggestEnvironmentFix` (the `AgentEnvironmentFix` for one exact failure text, else null).
3. Register it in `Cli/Handlers/RunCommandHandler.cs` (`AddSingleton<IAiCliAdapter, ...>`); `AiCliRunner` discovers adapters by `ProviderId`.
4. App: add the icon mapping in `WorkspaceAiGenerationOperations.IconFor` and the SVG under `wwwroot/icons/`.
5. Tests in `GrayMoon.Worker.Tests/Agents/AiCliRunnerTests.cs`.
6. Optional host prerequisite (as Claude, id `claudeCli`, or Codex, id `codexCli`; CodeGraph, id `codeGraph`, is the same kind of entry): a `HostPrerequisiteIds` entry that is never required, listed on the Worker Host tab, and installed by Desktop from the same allowlist.

Adapter rules:

- No argument may span lines (Windows `.cmd` shims); put prompts in files in the work folder or on stdin.
- Disable tools, MCP servers, hooks, sessions and user config wherever the CLI allows; if a no-tools option is rejected, fail as `UnsupportedCli` and never retry with tools.
- Never pass credentials; the CLI must already be signed in for the Worker's user.
- `SuggestEnvironmentFix` matches one exact failure and names a variable that keeps the CLI safe (the Grok Build fix adds trust in the system certificate store; it does not switch certificate checking off). A match makes GrayMoon store the variable and run once more, so a loose pattern changes the user's Environment list for the wrong failure. Set `AppendToExisting` for a list-like variable such as `NODE_OPTIONS`. Verify the variable against the runtime the CLI bundles: Cursor Agent's Node 24.5 ignores `NODE_USE_SYSTEM_CA=1` (read from Node 24.6 on) and honors `NODE_OPTIONS=--use-system-ca`; Grok Build 2.x is not yet verified behind such a proxy.
- Never log arguments or prompts (`BoundedProcessRunner` logs only the executable, timing and sizes).
- The answer is strict JSON parsed by `AiGeneratedTextParser`; one provider call per click, never partial results.
- Grok Build (`CursorCliAdapter`) only: a nonzero process exit may return `success` with optional `AiGenerationWarning` (`ProviderExitedAfterResult`) when stdout has a verified `type=result` / `subtype=success` / `is_error=false` envelope and extractable JSON. The App still validates the commit/PR shape before accepting the warning. Do not recover timeout, cancel, start failure, truncation, Claude or Codex this way. Correlated Worker logs use `OperationId` and `CompletionClassification`; anomaly-only Cursor launcher file snapshots must never fail the generation.

### AI text generation rules

- **Each adapter switches the CLI's tools off and runs in an empty temp folder.** Grok Build cannot switch them off (`--tools ""` still leaves the read tool), so it runs in its read-only ask mode.
- **Use only CLI options verified against the installed CLI.**
- **A run never writes into `graymoon.json`.** The provider and model it used are recorded in `graymoon.local.json` only (`RecordAiProviderInUseAsync`), only when neither file names a model, and an entry that names a model is never changed.
- **The pinned provider is never written to `graymoon.json`.** It is `Workspaces.PinnedAiProviderId`, for this machine only.

---

## 15C. CodeGraph rules

- **`SyncDefinitionToDiskAsync` maintains `codegraph.json` only for the shared switch in `graymoon.json`, never for this computer's override** (`"codegraph"` in `graymoon.local.json`). The managed `.gitignore` section does not depend on either switch: it always lists `/.codegraph/`.
- **An index build for a Feature does write `codegraph.json`, in the Feature root only, before the index starts and without looking at the shared switch** (`FeatureCodeGraphService.InitializeAsync`): Create Feature when an index was asked for, whatever the switch; Repair Feature when the effective switch is on, which this computer's override can do. The main checkout is never written: a Feature does not change it.
- **Every CodeGraph failure is logged only and never fails the Feature operation.** This is a deliberate exception to "Failures, cancellation and waiting" rule 1 in `AGENTS.md` (an outcome is always reported): the index is an optional tool, and a Feature must be created, repaired and removed the same way without it. The log entry is still required. One failure is also told to the person: when `graymoon.json` of the Feature is there and cannot be read, nothing says which repositories belong into the index, so none is started. The Feature stays Ready, and the reason is `CreateFeatureResult.Warning` or `RepairFeatureResult.Warning` (the message corner after Create, the Feature Status dialog after Repair, a `partial` receipt of `gm_feature_create` and `gm_feature_repair`).
- **A process id from a `.codegraph` pid file is killed only while it is still a `node` process that started before the pid file was written.** Otherwise the id was reused by another program.
- **`HostPrerequisiteIds.CodeGraph` is never required by a Workspace profile.**

---

## 16. Remote credentials

Never write connector tokens into:

```text
git config
repository files
graymoon.json
logs
terminal output
```

Remote Git authentication is supplied dynamically by `GitRemoteAuth` (environment-based `GIT_CONFIG_*` on newer git, `-c http.extraHeader` otherwise).

Logging must redact secrets (including GitHub SSO `authorization_request` URLs).

---

## 17. Retry behavior

Do not blindly retry deterministic Git failures such as:

```text
protected branch rejection
invalid ref
known auth failure
GitHub SSO authorization required
non-fast-forward requiring user action
```

Retry only when the failure class is plausibly transient and the existing product behavior expects it (`GitRetryClassifier`).

---

## 18. UI consistency

GrayMoon has a strong visual language.

When adding UI:

- reuse existing buttons;
- reuse existing modal layout;
- reuse callouts;
- reuse disabled/busy styling;
- reuse keyboard behavior;
- avoid one-off icons or decorative patterns;
- prefer shared CSS/classes over page-specific hacks;
- buttons never word-wrap (`text-nowrap`).

---

## 19. Search/filter consistency

Use the shared filter-expression implementation.

Do not create page-specific mini query languages unless the page truly needs an additional field predicate.

### Filter box rules

- **One matcher per kind of row.** A page passes its rows and the query to a static class `<Name>SearchMatcher` in `GrayMoon.App/Services/Ui` (for example `WorkspacePackageSearchMatcher`), which decides what a word and a field such as `registry:` match. The query itself is evaluated by the shared `FilterSearchMatcher` or `FilterSearchExpression` in `GrayMoon.Common/Search`. There is no common matcher interface.
- **Change the script and the parser together.** `wwwroot/js/filterSearchInput.js` has its own copy of the grammar of `FilterSearchExpression`; `FilterSearchInputScriptTests` holds the two to each other.
- **The box commits its text on Enter, Escape, Clear, after a pause in typing and when it loses the focus.** So a text typed just before the user leaves is not lost.
- **Never render the input's value or the colored text from the component.** The browser owns the box while the user types, and a late render would overwrite what was typed. See "The filter box" in `05-user-capability-reference.md`.
- **Never set a padding on the left or a font size on `.filter-search-input` or `.filter-search-backdrop` from a page.** The caret belongs to the input and the visible letters to the colored copy behind it, so both must read the same values. A page sets `--filter-search-padding-left` and `--filter-search-font-size` on its own element around the box, as `.documents-tree-head` does.

---

## 20. Database change checklist

`Program.cs` runs `EnsureCreated()` (builds a brand-new database from the model; never alters an existing one) and then `Migrations.RunAllAsync`. `RunAllAsync` is versioned by `PRAGMA user_version`:

- version 1 is the frozen legacy baseline (all pre-versioning patches, tolerant mode: an error is logged and startup continues);
- versions 2 and later are `Migrations.StrictSteps`, an ordered list of `(Version, Name, Action)`; each pending step runs in its own transaction together with the `user_version` bump, and a failure rolls back and throws `DatabaseMigrationException`, which stops startup;
- before any pending step, a `VACUUM INTO` backup `graymoon.db.bak-yyyyMMdd-HHmmss` is written next to the database (3 newest kept).

A brand-new database starts at `user_version` 0, so every step also runs on a schema `EnsureCreated()` just built: steps must be no-ops when the change is already there.

For a schema change:

1. update the entity and its `modelBuilder.Entity<T>` block (`Data/AppDbContext.cs`, Feature tables `Data/AppDbContext.Features.cs`) - this is what fresh databases get;
2. write an idempotent `MigrateXxxAsync(AppDbContext)` in `src/GrayMoon.App/Migrations.cs` (Feature context tables: `Migrations.Features.cs`), guarded by `pragma_table_info` / `sqlite_master` checks (helpers such as `AddNullableTextColumnIfMissingAsync`), with no try/catch inside so a failure reaches `RunStrictStepAsync` and rolls back;
3. append it to `StrictSteps` with the next free version number; never edit, reorder or remove a shipped step, and never add to the legacy baseline;
4. ensure a new column is nullable or has a default; backfill existing rows only on the branch that just created the column (as `MigrateWorkspaceProfileColumnsAsync` does);
5. add indexes in the same step (or a new step);
6. test the migration from the existing shape (`MigrationsTests`, `MigrationsRunnerTests`, golden upgrade `UpgradeFrom010Tests` with `Fixtures/graymoon-0.1.0.db`);
7. test a fresh database;
8. ensure no duplicate source of truth remains;
9. if the data is observed from a checkout, key it by `WorkspaceFeatureContextId` and backfill the special Workspace context for existing rows;
10. decide whether the data is per machine (DB only) or belongs in `graymoon.json` (section 20D).

---

## 20A. Feature context scoping

A Workspace repository can be checked out in several contexts at once (the special Workspace plus each Feature). The rule (`AGENTS.md`, `.cursor/rules/feature-context-scoping.mdc`):

1. any query or write of projects, dependency stats, GitVersion, PR, Actions, or Git Changes data takes a `WorkspaceFeatureContextId`, not just a `workspaceId`;
2. for a Feature, read and write the context tables (`WorkspaceRepositoryContextState` and siblings); never fall back to the shared link row when the context row is missing - the answer is unknown;
3. mirror writes onto the shared `WorkspaceRepositoryLink` / legacy tables only for the special Workspace context;
4. include the context id in any lookup key that is not globally unique across contexts;
5. resolve repository paths through `IWorkspaceContextPathResolver`, and attribute Worker notifications through `IWorkspaceHookContextAttributor`; never derive a context from the UI selection inside an operation;
6. structural changes (membership, Feature create/repair/rollback, external worktree removal, Workspace refresh) use `TryStartStructural`; per-context mutations use `TryStartContext` with a context job key (`WorkspaceJobKeys.ContextOverlayKey`); Remove Feature is lockless and queued (section 14);
7. Feature-scoped writers of `WorkspaceProjects` / `ProjectDependencies` take `FeatureFinalizationCoordinator.AcquireProjectionAsync(contextId)`, so the unique (context, repository, name) index is never raced. Gates are taken in one order only: the special context's first, then Feature contexts by ascending id. A Feature writer that also reads special-Workspace rows takes the special gate and then its own; the special Workspace's generated-package sync, which writes to every Feature's rows, takes all of them (`SyncGeneratedPackageDependenciesAsync`). Never take the special gate while holding a Feature's; the gate is not reentrant, so nothing called under it may take it again.

When adding a context-aware overload, update every call site that already has a context in scope.

**Which repositories a context has.** A Feature can lack repositories of its Workspace, so a list by `WorkspaceId` is not the list of a Feature. `FeatureMembership` answers (02, "Repositories of a context"). For a new operation:

1. for many repositories, take them from `FeatureMembership.Members`, or partition them with the operation policy, which skips the others with `NotInFeature`;
2. for one named repository, ask `FeatureMembership.RefusalAsync` (or `EvaluateAsync` of the policy) before a command is sent. `IWorkspaceContextPathResolver` throws `RepositoryNotInFeatureException` for its path; do not catch it to use another folder;
3. a method that calls `GetWorkerArgsAsync` gets the folder of the context without a repository, so it is listed in `FeatureMembershipConventionTests` with what keeps an absent repository out;
4. work that merges, publishes or updates the whole Feature asks `GetPublishingRefusalAsync` first;
5. an MCP answer names a repository that is not a member with `McpNonMember`, so it carries a code and a next action.

**One writer.** `WorkspaceRepositoryStateWriter` is the only code that writes per-context checkout state (branch, tag, counts, upstream, sync status), and the only code that mirrors it onto the shared link. Operation code never assigns those columns on a `WorkspaceRepositoryLink` itself, not even "just the error flag": build a `RepositoryStateSnapshot` with the probed group set (an empty snapshot plus `SyncStatusWrite.Error` marks a failure) and call `ApplyAsync` / `ApplyBatchAsync` with the context id. Reading follows the same split: `WorkspacePushService.LoadContextCheckoutsAsync` is the push-side example (link for the special Workspace, context state for a Feature, unknown when the Feature has no row). Reference tests: `WorkspacePushStrategyTests.After_a_Feature_push_the_upstream_goes_on_the_Feature_state_and_the_shared_link_is_untouched`, `CommitSyncPullStateTests.Pull_failure_in_a_Feature_marks_the_Feature_state_and_leaves_the_shared_link_alone`.

Reference test: `WorkspaceRepositoryLinkListQueryServiceTests.Feature_context_sort_keyset_and_level_grouping_use_context_state_not_shared_link`.

---

## 20B. Worktree safety rules

- HEAD is per worktree; `refs/heads/*`, remote refs and hooks are shared through the common git dir. Never copy `.git`, edit `.git/worktrees/*`, move a worktree with a filesystem move, or bypass `git worktree`.
- Never `git worktree add --force`. `git worktree remove --force` only when the user authorized discarding changes; unlock only when authorized. No global `git worktree prune`. One exception, inside `GitWorktreeService.CreateWorktreeAsync` only: a worktree that create itself left unfinished (no index, so no staged work and no commit) is force-removed and unlocked without asking, together with its Feature branch while that still points at the base commit, so Create and Repair never report a half-written worktree as existing. A second one, also in create: an entry whose folder is missing or empty is replaced with `git worktree add --force`, after the checks for a lock, a drive that is not connected, a moved folder and the branch being in use.
- Never auto-adopt external worktrees, and never default an ambiguous hook path to the Workspace (`WorkspaceHookContextAttributor` skips unknown paths).
- Persist intent before the Git mutation (Create: Feature `Creating` + context + `Pending` rows in one transaction); on failure persist the lifecycle and per-repository error and allow retry (Repair). Never "catch, delete rows, hope". Git is authoritative for worktree existence, SQLite for ownership and intent.
- Do not call `IWorkspaceContextPathResolver` (or anything that opens a second `AppDbContext`) inside the intent transaction: SQLite deadlock.
- Worktree create is idempotent per repository (an existing matching, finished worktree is success; an unfinished one is created again, see above; finished means git has written its index, and a registration alone proves nothing); keep that when changing retry or ordering. The Workspace-role (root) worktree is created first and removed last.
- Deletes below the Feature storage root go through the Worker's guarded cleaners (`FeatureFolderCleaner`, residue removal): never a folder holding a `.git` directory, a registered worktree, an existing Feature, or a path outside a managed `...\features` root. Without a record (a worktree this removal unregistered, a pending-delete marker) only GrayMoon's own entries are deleted. Reparse points are deleted, never followed.
- Never advise or run `git worktree prune` for a missing folder: it also drops the entry of a moved one, with what is staged there.
- A file the Worker rewrites in a repository is replaced in one step (`TextFileRewrite`), keeping encoding, BOM, line ends and attributes.
- Repair, reconcile and rollback never delete worktrees the user still needs; the reconciler only changes lifecycle state.

---

### Removing a worktree

`git worktree remove` without `--force` refuses modified and untracked files and submodules, and nothing else. It deletes, with exit code 0, a clean worktree in the middle of a merge, rebase or cherry-pick, a worktree on a detached commit that no ref holds, ignored files, and a repository nested in an ignored folder (git 2.55; `WorktreeRemovalSafetyTests` states this against real git, so a change in git shows there). `GitWorktreeService.RemoveWorktreeAsync` therefore adds, under the exclusive claim and right before the command:

```text
lock                 from the inventory it lists anyway; refused before git runs unless unlock was authorized
nested repository    a .git folder or file below the worktree (a folder walk, no process); refused with or without force
unpreserved commits  detached HEAD on a commit no branch, remote-tracking branch or tag contains (one for-each-ref,
                     only when the inventory says detached); refused with or without force
unfinished operation MERGE_HEAD, CHERRY_PICK_HEAD, rebase-merge, rebase-apply in the worktree's git directory;
                     refused without force
changed since review HEAD is another commit than expectedHeadSha (with and without force), or with force the working tree fingerprint
                     is not expectedWorkingTreeFingerprint; refused
folder               no .git file, a link, an unreadable .git file, moved nearby, on a missing drive; refused
```

Rules when changing this code:

- A refusal that says work is at stake is an error code set from evidence (`WorktreeRemovalErrorCodes`), never a match on git's message. `UncommittedChanges` is established by reading the worktree's status after git refused and the worktree is still registered. Message text only tells an open file from a denied access, which changes wording only.
- Exit code 0 is trusted (no second inventory read). A caller that got no answer does not send the removal again: it lists the worktrees. A second removal of an unregistered path answers `alreadyRemoved` without running git.
- Force is never implied and never retried. Ignored files go with the worktree by decision; a new guard that keeps more must not make the removal of an ordinary built .NET worktree fail.
- Do not add a git process to the removal of a clean worktree on its branch: it costs two (inventory, remove; a forced one reads the status as well), held by `The_guards_add_no_git_process_to_the_removal_of_a_clean_worktree_on_its_branch`.
- A branch delete reports `failureKind`, the tip and the upstream from the listing it already runs (`BranchDeleteResult`); pass `expectedSha` for a forced local delete so a branch that moved is kept.

On the App side `WorkspaceFeatureOperations.Removal.cs` owns the removal: per repository a Worktree, LocalBranch, RemoteBranch and Residue step, each stored on the row (`FeatureRepositoryRemovalRecord` in `RemovalOutcomeJson`) right after it ran. A new step gets a key in `RemoveFeatureSteps`, an `OperationStepOutcome`, and a place in "is this step unresolved"; a step that kept something on purpose is `Skipped` or `Blocked`, never `Failed`.

---

## 20C. Workspace profile capabilities

A Workspace has three persisted settings (`Type`, `VersioningMode`, `CiProvider`); behavior is derived from them by `WorkspaceCapabilities` (`GrayMoon.Application/Workspaces/WorkspaceCapabilities.cs`), never persisted.

- Ask a capability (`UsesRepositoryVersioning`, `UsesGitVersion`, `DiscoversDotNetProjects`, `UsesDependencyGraph`, `UsesNuGetPackages`, `UsesDependencyAwareUpdate`, `UsesDependencyAwarePush`, `UsesPackageRestore`, `UsesGeneratedPackagesFromVersionFiles`, `UsesCiIntegration`, `UsesGitHubActions`); never test `workspace.Type ==` in feature code. If type checks start accumulating, add a capability or a strategy seam (as `WorkspacePushStrategySelector`, `IWorkspaceCiProviderResolver`, Worker `IRepositoryVersionProvider`).
- A new CI system is one `IWorkspaceCiProvider`, a `WorkspaceCiProvider` value and a case in `WorkspaceCiProviderResolver`. Map its states to `CiState` (unknown words to `Unknown`), give runs opaque string ids, and remove its own log markup in the provider; `gm_ci`, its skill and `CiLogExcerpt` need no change.
- Resolve with `IWorkspaceCapabilitiesResolver` by `workspaceId` only. Features inherit the Workspace profile; do not add a context overload.
- Gate producers, not readers: decide at orchestration and UI boundaries (and in `WorkspaceRepositoryStateWriter` / `WorkspaceStateRecomputeScope`), never inside low-level Git code or `WorkspaceProjectRepository`.
- Send the Worker subset with `ToRepositoryOperationCapabilities()` on `WorkspaceCommandRequest.Capabilities` (section 15).
- A new Workspace page: add it to `WorkspacePage` and `WorkspacePageAccess.IsAvailable`, and render `WorkspacePageGate` for direct navigation; the left navigation uses the same policy.
- A new host tool requirement goes through `HostPrerequisiteRequirements.For(capabilities)`.
- Tests that need .NET behavior call `SyncStateTestContext.UseDotNetDependencyProfileAsync()`; the harness default is Basic.

---

## 20D. graymoon.json ownership

`graymoon.json` (Workspace definition in the Workspace-role repository) is parsed and serialized only by `IWorkspaceManifestFile` (`GrayMoon.Common/Manifest`), written only by `WorkspaceManifestService` through the Worker, and authoritative only in the special Workspace context.

| Section | Owner | Meaning for new code |
|---|---|---|
| The list of `repositories`, and the entries and connectors of pending repositories (listed here, not in this Workspace) | File | Changes only by a `WorkspaceDefinitionEdit`. A pending entry is never rebuilt; the one value a write can add is its old read only state when the default changes. |
| `workspace.profile`, `workspace.reference`, the values of a Source (name, connector, read only state), `versionFiles` | DB | Taken from the database (`BuildFromDatabaseAsync`) on every write, except `versionFiles`: an existing file keeps them, and only the Versions page writes them (`WriteVersionFilesAsync`, after `CheckVersionFilesAsync`). Drift compares repositories, connectors, profile and read only state only. The Workspace name is the local folder and is never written; a leftover `workspace.name` is ignored and omitted on the next rewrite. |
| `codegraph`, `ai`, repository `tag`/`commit` pins | File | No DB copy; `WorkspaceDefinitionMerge.Merge` keeps them from the existing file; drift ignores them. |

Rules:

- A new DB-owned section must be produced by `BuildFromDatabaseAsync`, imported on Restore / Sync, and decide whether it takes part in drift.
- A new file-owned section must be copied forward in `WorkspaceDefinitionMerge.Merge`, or the next write deletes it.
- Write the three shared files together with `WriteSharedFilesAsync`. Pass `WorkspaceDefinitionEdit.None` unless a person added or removed a repository; `AddAllUnlisted` belongs to write-back and Enable only, `KeepCodeGraphExclude` to Enable and a Workspace dialog saved with Use CodeGraph off. The names in `.gitignore` and `codegraph.json` come from the definition of the same checkout, never from the database when that definition exists.
- A definition that is there and cannot be read stops the write of all three files. Never use the database in its place.
- Never write anything local: the Workspace name, database ids, paths, credentials, the pinned AI provider (`Workspaces.PinnedAiProviderId` is per machine).
- Keep the schema at `version` 1 for optional additive sections; a reader rejects a newer version. Strict parse errors are user-visible, so keep new sections lenient where safe (unknown AI providers are kept and reported, not rejected).
- GrayMoon never commits the definition; written files appear in Git Changes.

---

## 20E. DbContext rules

From `GrayMoon/AGENTS.md` (the authoritative text):

1. Never inject `AppDbContext` into a Blazor page/component; inject `IDbContextFactory<AppDbContext>` and create a short-lived context per operation (reference: `WorkspaceGitChangesReadService`, `WorkspaceGitChangesWriteQueue`).
2. Any method that calls `SaveChangesAsync`, or can run concurrently (`Task.WhenAll`, a semaphore fan-out), creates its own factory context.
3. Work that can outlive the page (`Task.Run`, polling, `BackgroundJobService` / `WorkspaceOperationRunner` closures) resolves its own DI scope; never capture the circuit `AppDbContext`.
4. A plain scoped context used only for one-at-a-time reads in a never-fanned-out service is fine.

Also: batch mutations and call `SaveChanges` once (never in a loop); keep `WorkspaceGitChangesWriteQueue` and `WorkerSyncNotificationQueue` single-reader. Per-connection `busy_timeout`, `foreign_keys` and `synchronous` come from `SqliteConnectionPragmasInterceptor`; do not add per-call pragmas. Every write of an `AppDbContext` takes the write lease of `DatabaseWriteGate` by itself (03, "Write discipline (one write lease)"): do not add another lock or a retry for it, do not write over raw ADO.NET (SQLite refuses it), do not write through a second context inside a transaction, and keep transactions short. Page code never calls the blocking `OperationCoordinator.RequestCancel` or `OperationHoldStore.Place`; it awaits `RequestCancelAsync` or `PlaceAsync`.

---

## 20F. Git provider seam

Provider-specific hosting behavior (fork parent, pull request lookup across fork and upstream) sits behind `IGitProvider`, resolved per connector with `IGitProviderResolver` (same pattern as `WorkspaceCiProviderResolver`; `NoGitProvider` for unsupported connectors). A provider returns null only when the host answered that there is no pull request, and throws when it did not answer: null clears the stored pull request. Add GitLab or Azure DevOps by implementing `IGitProvider`, registering it in the resolver and DI, and extending repository sync to fill `IsFork` / `ParentCloneUrl`. Persistence, composition (`PullRequestInfo.Compose`) and UI stay provider-neutral. Own-repository-only actions (merge, close, edit, review) must guard on `IsInParentRepository`.

## 20G. Ending GrayMoon's management of a folder

A code path that deletes a Workspace or a Workspace link row first calls `WorkspaceRepositoryDetacher` (App, `Services/Workspaces`) under the Workspace's structural lock, and deletes only when the summary succeeded. Pass the row delete as `whileDetached` so it runs before Git Changes monitoring resumes. Turn a failure into text with `DetachFailureText.ToFailure`; do not write a second set of messages. Pages do not call the detacher: they call `IWorkspaceRepositoryOperations` (`RemoveWorkspaceAsync`, `SaveWorkspaceAsync`, `DisableWorkspaceRepositoryAsync`). A new file that deletes these rows has to be added to `WorkspaceLinkDeletionConventionTests` with the reason. On the Worker, hook files are written and deleted only by `GitSyncHooks`.

## 21. Test expectations

Every architectural change should include tests at the narrowest appropriate layer.

Examples:

```text
repository writer tests
query-service tests
dependency graph tests
Worker command tests
operation-runner / lock tests
hook sync tests
Git Changes activation/snapshot tests
migration tests (incl. UpgradeFrom010Tests)
Feature-context tests (context row deliberately different from the link)
parallelism tests (ConcurrencyProbe, limit 1)
process-count tests (GitServiceFewerProcessesTests)
architecture tests (FeaturesDiskAccessArchitectureTests, WorkerSendSiteGuardTests)
```

### Convention tests (how the rules are enforced)

The defect-prevention rules in `AGENTS.md` are checked by tests in `GrayMoon.App.Tests/Conventions/` and `GrayMoon.Worker.Tests/Conventions/`. Each test scans the source text or the compiled assembly, and each has a second test that feeds the scan a synthetic violation, so a scan that stops matching fails too.

| Rule | Test | What it checks |
|---|---|---|
| Remove every event subscription | `EventSubscriptionConventionTests` | Every `X.Event += Handler` and `.OnStateChanged(h)` in `Components/**` (a component is its `.razor` file plus its partial `.cs` files) has a matching `-=` / `.RemoveStateChanged(h)`. A lambda subscription always fails. |
| Capture the context before the job is queued | `JobLambdaConventionTests` | No lambda passed to `StartJob`, `StartWorkspaceJob`, `StartPushJob` or `ExecuteAsync` in `Components/**` calls `RequireSelectedContextId()`. |
| Change page state on the dispatcher | `JobLambdaConventionTests` | The same lambdas write `_slots`, `_linkByRepoId`, `prByRepositoryId` and `repoSyncStatus` only inside `InvokeAsync` / `SafeInvoke`. |
| No scoped service in a singleton | `ServiceContainerConventionTests` | Builds the real container (`GrayMoonServiceRegistration.AddGrayMoonServices`) with `ValidateScopes` and `ValidateOnBuild`. |
| Per-context state goes through the state writer | `SharedLinkWriteConventionTests` | Reads the IL of `GrayMoon.App` and lists every type that calls the `BranchName`, `CheckedOutTag`, `BranchHasUpstream`, `SyncStatus`, `OutgoingCommits`, `IncomingCommits` or `GitVersion` setter of `WorkspaceRepositoryLink`; each type and property must be in the allowed list. |
| A Feature has only its members | `FeatureMembershipConventionTests` | Every method that calls `GetWorkerArgsAsync` is listed with the number of its calls and with what keeps a repository out that the Feature does not have. |
| State rows only for repositories the context has | `ContextStateWriteConventionTests` | Every method that creates a `WorkspaceRepositoryContextState` row and every type that sets a checkout fact is listed. |
| Validate every path from the App | `RequestPathValidationConventionTests` (Worker) | Every string path property of a request DTO (found by reflection) is read by a command that calls `GitRepositoryPathValidator`. Repository names need no test of their own: every command resolves the name through `WorkerRepositoryPaths.Resolve`, which throws `ArgumentException` for anything that is not one folder name. |
| A best-effort step always reports | `BestEffortCatchConventionTests` | Every `catch` / `catch (Exception)` in the App's `Services/Workspaces`, `Services/Git`, `Services/Connectors`, `Services/Features` and `Hubs`, and in the whole Worker, logs, rethrows, or uses the exception. A filter that only lists exception types (`when (ex is IOException or ...)`) is a typed catch and is not checked. The rest of the App is not scanned. |
| Tests do not change process-wide state | `TestProcessStateConventionTests` (Worker) | No file in a `*.Tests` project sets an environment variable or the current directory. The tests of one assembly run in parallel in one process, in App and Worker also the tests of one class, and a `GIT_CONFIG_*` variable set by one test fails every git process another test starts. |
| Every test is in an area | `TestAreaConventionTests` (Worker) | Every `.cs` file of the App and Worker tests is in an area folder with the namespace of that area, or in `Support` without a test. `[Trait("Category", "Slow")]` on a class is the only trait, also in the Common tests. The App and Worker tests have the runner file that runs the tests of one class in parallel. |
| Scoped stylesheet size | `ScopedCssBudgetTests` | Each `*.razor.css` is at most 36,000 bytes and 240 selectors, and all of them together are at most 245,000 bytes. A rule used by more than one component belongs in `wwwroot/css`. The measurements behind the numbers are in `docs/todo/css-optimization-report.md`; moving the duplicated rules is still a proposal. |

Each test has an exception list with a reason per entry. An entry that starts with `OPEN` is a known violation (section 24); the test fails when an entry no longer applies, so remove the entry in the change that fixes the code. Do not add an entry to make a new violation pass. The narrower scans from the same review stay: `WorkspacePageJobDisciplineTests`, `ServiceLifetimeAndConnectionPlumbingTests`, `ModalAndSharedUiGuardTests`.

The scans read text, so they have limits: a job helper with a new name is not seen until it is added to `JobLambdaScanner`, and the path scan accepts a command that calls the validator for one path and not for another.

Before changing shared Workspace code, add a characterization test that pins the special Workspace behavior first. Old-Worker compatibility tests are not needed (version lock).

After broad Workspace changes, run all three test projects. Manual smoke list for wide changes: App starts and the Worker connects within 30 s; Sync all; a terminal commit updates the grid (hooks); switch all to a new branch and Return to Default; Git Changes stage and commit; Update Dependencies + Push with levels; create and close a PR; Dependencies page and Restore list each project once; Create and Remove a Feature; Open in VS Code / Terminal; one REST script.

---

## 22. Code conventions

Repository coding conventions are defined in `GrayMoon/AGENTS.md`, "Coding conventions".

Important examples include:

```text
CRLF line endings
ASCII hyphen only
sealed concrete services/handlers by default
C# primary constructors where appropriate
sealed record modal state
typed sealed Worker DTO classes
```

Architecture docs do not replace those coding rules.

---

## 23. Documentation rule

`GrayMoon/docs/architecture/` is the current-state reference. Update it in the same change as the behavior it describes; a change that alters current behavior without updating these documents is incomplete.

Proposals and design notes for work not yet built live in `GrayMoon/docs/todo/`. When the work ships, its behavior is folded into these documents and the proposal is removed or updated. Design tags that remain in code comments (for example root-first worktree creation or the intent transaction) refer to concepts described here, not to separate documents.

The architecture folder should answer "how GrayMoon works now".

---

## 24. Known gaps and open review findings

Verified against the code; each item is still true. Fix the code and remove the item in the same change.

Security (open review findings):

- **Self-update URL trust.** The App builds `installUrl` from `NavigationManager.BaseUri` (`Worker.razor`) and from the request scheme and Host (`DesktopNotificationHub.UpgradeWorker`). The Worker's `SelfUpdateCommand` rejects non-http(s) URLs and shell-special characters, but checks neither host nor path before running `irm '<url>' | iex`.
- **Origin check.** `RequestSecurityMiddleware` accepts any loopback host on any port (and `0.0.0.0`) and compares hosts only (no scheme or port). GET requests carry no Origin on a same-origin page, so the same middleware also checks the request's `Host` on every path and method (loopback or listed; `/health` and the Worker paths exempt); see 05 section 33. A new endpoint that a non-browser client on another machine must reach by an unlisted name needs its own authentication before it is added to that exemption.
- **Hook listener.** `127.0.0.1:9191/hook/*` has no secret. It requires `application/json`, caps the body at 64 KB and accepts only a `repositoryPath` GrayMoon manages (02 section 11), so a web page or a stray local POST cannot start a scan; a local process that can write a hook file into a repository can still trigger a scan of that repository.
- **Links inside a repository.** A command that opens, measures or writes a file of a repository by a path it was given asks `RepositoryPathContainment` first whether a junction or symlink leads out of it, the file itself or a folder above it. A refused path answers "The path leaves the repository through a link."; a link that stays inside and a repository that is itself reached through a link are accepted. A target in another repository below the root (a `.git` folder or file on the way) is outside, because a Workspace repository has the others in its folder; the Documents page asks with `hasOtherRepositories`, as its root is a Workspace folder and not one repository. This covers the file read (`GetFileContentsCommand`, which has no switch for it), the diffs, the stamps and the counted lines, the version files (`CheckFileVersionsCommand`, `ResolveGeneratedPackageReferencesCommand`, `UpdateFileVersionsCommand`), the evidence for AI texts, `graymoon.json` when a folder is added (`InspectWorkspaceFolderCommand`), `WriteRepositoryFileCommand`, and the dependency update with its `Directory.Packages.props` (`CsProjFileService.UpdatePackageVersionsAsync`). **Git for Windows treats a junction as a plain folder**, so `GitLinkGuard` asks the same before the first git command that discards, stages or resets with `--hard` (an undo of commits that drops the changes), under the write lock of the repository, and one path refuses the whole action; a discard of everything removes an untracked junction itself, because `git clean` empties the folder behind it when an ignored file is there, and restores the listed files by name and not `:/`, because that writes every file again whose time differs, also behind a junction that nothing is listed for. A junction in the place of a tracked file is refused too, wherever it leads: Git lists only the file, and to write it again it deletes the folder through the junction, `.git` included; so is a folder there that cannot be read. `git reset --hard` also writes files that no list shows, deletes an ignored folder in the place of a file that only the target commit has, and deletes the files that only the index has. So `GetUndoRefusalAsync` looks at the folder of every file of the index and of the target commit, each folder once, and refuses a junction in the place of a submodule too; a reset that keeps the changes (`--mixed`) touches no file and is not asked. The other places with a forced write have no old files: `checkout --force` runs only in a worktree that was just made, and `git checkout -- .codegraph` after that folder is deleted. Every git command that gets a path of a person has `--literal-pathspecs`: `[a].txt` as a pattern is also `a.txt`. **Not covered:** `graymoon.json` as `WorkspaceManifestFile` reads it from the disk (`ReadFromDirectoryAsync` for the pins of a sync, `ReadRepositoryFolderNamesFromDirectory` for project discovery), `DotnetRestoreCommand`, project discovery (`CsProjFileService`) and the file search, which follow folder links and answer with names, package ids and versions; and every other git command: on Windows pull, merge and a switch of the branch write and delete behind a junction whose files equal the commit or do not clash with it (git refuses when they differ, and when a junction is in the place of a file that it has to change), and `git checkout-index` (attach to a folder that has files) writes the missing files there, but overwrites and deletes none. This is open. With `submodule.recurse=true` in the git configuration a discard and a reset also restore the files inside each submodule, and there Git writes and deletes behind a junction; `GitLinkGuard` does not look into submodules. It takes any folder with the reparse mark for a link, also a folder that a cloud drive (OneDrive) keeps online only: one in the place of a committed file refuses the discard or undo although it leads nowhere. A link that another program makes between the check and git or the read is not caught; Git has no option for it. A link inside whose target is written in another way than the path of the repository (an 8.3 name, a UNC path or another drive letter for the same folder) is refused although it stays inside.
- **Data layer.** The write lease lives in one App process; a second process on the same database file is covered only by `busy_timeout`. Schema uses `EnsureCreated()` (synchronous call) plus hand-written migrations, not EF Core migrations.

Behavior:

- **REST and Features.** REST acts only on the special Workspace; there are no Feature endpoints and no endpoint uses `IWorkspaceFeatureOperations`.
- **Foreign hooks do not run while GrayMoon manages a repository.** They are renamed to `<hook>.replaced-by-graymoon` and renamed back when the folder leaves GrayMoon (section 20G).
- **Large tag lists.** The branch inventory's unique index `(WorkspaceRepositoryId, BranchName, IsRemote)` has no `IsTag`, so a tag and a local branch with the same name collide; `SwitchBranchModal` renders every tag without virtualization.
- **Bulk branch dialog.** `BranchModal` shows no branch occupancy; `WorkspaceBranchHandler.CheckoutBranchForWorkspaceAsync` skips held repositories but fails open (`OccupancyCheckDegraded`) when occupancy cannot be read.
- **Git lock scope.** `GitProcessRunner` serializes git per working-tree path, so a Workspace checkout and its Feature worktrees do not share a lock; ref updates in the shared common git dir rely on git's own `*.lock` files.
- **Copy absolute path** in Git Changes (`WorkspaceGitChanges.CopyPath.cs`) always joins with `\`, wrong for a Linux Worker.
- **Git Changes large inventories.** The circuit side scales (summary-first open, paged expand, virtualization, server-side search), but Worker snapshots and SQLite replaces are still full-list and a 50K-path snapshot nears the 10 MiB hub cap. Current path: `07-git-changes-projection-and-tree.md` section 9. Unscheduled follow-ups: `docs/todo/ideas/git-changes-large-changeset-scale.md`.
- **Dual-write.** The special Workspace still writes both the legacy link/status tables and the context tables.
- **Profile cache.** Saving a Workspace profile does not invalidate the Worker's capability cache; hook syncs may use the old profile until the next App command re-warms it.
- **Create Feature throughput.** `GetHeadCommits` uses a hard-coded parallelism of 8; worktree create/remove share the main Worker pool with hook notify jobs.
