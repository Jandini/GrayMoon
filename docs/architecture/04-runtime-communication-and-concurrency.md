# 04 - Runtime Communication and Concurrency

## 1. App to Worker request flow

The App sends local-work commands to the Worker through SignalR.

Conceptually:

```mermaid
sequenceDiagram
  participant UI as Blazor / application operation
  participant Bridge as WorkerBridge
  participant Hub as WorkerHub
  participant Queue as Worker command queue
  participant Handler as typed command handler
  participant Delivery as WorkerResponseDelivery

  UI->>Bridge: SendCommandAsync
  Bridge->>Hub: RequestCommand(requestId, name, JSON, operationId?)
  Hub->>Queue: enqueue
  Queue->>Handler: execute
  Handler->>Hub: ResponseCommand(requestId, JSON)
  Hub->>Delivery: complete
  Delivery->>Bridge: unblock awaiter
  Bridge->>UI: result
```

A unique request ID correlates response and caller.

`WorkerResponseDelivery.WaitAsync` adds the pending entry before it registers the cancellation callback, so a token that is already cancelled removes the entry at once and the wait ends cancelled; nothing stays pending. Each entry records the Worker connection the command was sent to. When a Worker connection drops, `WorkerHub.OnDisconnectedAsync` fails only that connection's pending requests (`FailForConnection`); everything is failed (`FailAll`) only when no connection is left (section 18). The failure text is `WorkerHub.DisconnectedReason` ("Worker disconnected before responding; the command may have completed."): the Worker may have finished the work and only the answer was lost, and nothing is retried. On the Worker side an answer that cannot be delivered is never kept for a later connection (a reconnect has a new connection id and the old waiter is gone): a job result that cannot be sent is logged at error by `JobBackgroundService`, and a response the intake produced while the hub is not connected is logged at warning by `SignalRConnectionHostedService.SendIntakeResponseAsync` (test: `IntakeResponseSendTests`).

Command terminal output is streamed separately so long-running operations can show live progress.

`WorkerBridge.SendCommandAsync` refuses commands while the Worker runs a different product version (section 18).

App-initiated commands that need the Workspace profile carry `RepositoryOperationCapabilities` on `WorkspaceCommandRequest`. Hook-driven work has no App request, so the Worker resolves capabilities itself (section 7).

### 1A. AI generation commands

AI commit message and pull request text generation (`IWorkspaceAiGenerationOperations`, implemented by the scoped `WorkspaceAiGenerationOperations`) makes one provider call per click (a pull request too large for one packet: at most 8 map calls and one final call, see the AI section of `05-user-capability-reference.md`):

```text
resolve provider + model (graymoon.json ai.providers, else the provider default) and check availability
Worker CollectGitEvidence   one request for all repositories, fan-out bounded by GitChangesOptions.MaxParallelRepositoryOperations;
                            PR: phase Discovery, then phase Enrichment for the chosen files (GitEvidencePhase)
AiPromptBuilder (Common)    one prompt under a hard token budget
Worker GenerateAiText       one CLI process
AiGeneratedTextParser       strict JSON check; AiGenerationResult<T> is never partial
```

- The App never runs git or an AI CLI. The Worker runs both, because it runs as the signed-in user and in Docker mode it is the only process on the host. The Worker refreshes PATH from the user environment at start (`HostEnvironmentPath.RefreshProcessPath`).
- `CollectGitEvidence`, `GetAiProviders` and `GenerateAiText` (`WorkerHubMethods` constants) run on the dedicated Worker AI pool (`MaxConcurrentAiCommands`, default 4), not the main pool. The App reads CLI availability from `GetHostInfo` (main pool) and does not call `GetAiProviders`. The AI pool is untracked like the read and diff pools: it does not feed `ReportQueueStatus`; the Worker badge dot still pulses during a generation because `WorkerCommandActivity` counts every command the App waits on (the AI control and the commit overlay show their own progress).
- Both `GitEvidenceCollector` and `AiCliRunner` launch processes through `BoundedProcessRunner` (Common: argument list, stdout cap, logs only executable, timing and sizes), wrapped in the Worker by `RepositoryAccessBoundedProcessRunner` (section 2A).
- `AiCliRunner`: availability probe `<exe> --version` with a 15 s timeout, cached 5 min in the Worker; answer cap 256 KiB, stderr cap 16 KiB; each run gets its own empty folder `%TEMP%\graymoon-ai\<guid>`, deleted afterwards.
- App side: `HostInfoCache` (singleton) holds the startup host check, including which AI CLIs are installed. Menus read that snapshot and do not probe. Saving the Cursor choice (`AgentOpenInPreferences.SetAsync`) marks the snapshot as outdated (`HostInfoCache.CursorCliChanged`), so the next reader asks the Worker again; a check that is running at that moment asks once more before it answers. When that check fails, the outdated snapshot still answers for Git, CodeGraph and the other agents; the Cursor CLI counts as not installed, with the reason of the failure, until a check succeeds. Generation timeout `AiGeneration:TimeoutSeconds` (default 120, clamped 10..600).
- Click-to-write runs are not circuit work: `AiTextGenerationRuns<TText>` (singleton; `WorkspaceGitChangesCommitGeneration` for Changes, `WorkspacePullRequestTextGeneration` for New Pull Request) keeps at most one run per Workspace and Feature context, runs it in a fresh DI scope through `IScopedServiceExecutor`, and outlives the page, the dialog and the circuit (F5 / Ctrl+F5). Only Cancel for that context stops it. When it finishes, a page still showing that context does the live scope check and applies the text itself; otherwise the run decides against that context's memory (`WorkspaceGitChangesCommitMessageMemory`, `WorkspacePullRequestDraftMemory`) and stores the text, a suggestion or the error there. All of it is in memory and lost on App restart.
- Commit with "Generate commit message" and an empty box writes the message first, as a `WorkspaceGitChangesCommitGeneration` run with no lock (`WorkspaceCommitMessageFirst`), and starts the locked commit job only when the message is ready, with the context and page key captured at the click. The write is shown in the strip of the Changes page under that page key (`WorkspaceCommitMessageFirst.WithOverlayAsync`, `IBackgroundJobService.RunWithoutLockAsync`): it occupies only the key in this tab, never a Workspace or context lock, Abort cancels the write, and closing or reloading the tab does not. A failed write is told to that job with `ReportFailure` (section 4B). The job's terminal shows the message (step label "ai", never the prompt). It commits only the repositories the message was written for: a repository that got changes while the AI wrote is left for the next commit and reported in the terminal and a warning toast (`WorkspaceCommitTargetPlan.LeftForNextCommit`). The check is per repository; a file that changed in a repository the message was written for is committed with it. A cancelled or failed write commits nothing. Pull request generation runs without an overlay job.
- Generation takes no Workspace or context lock. The Git Changes AI control is disabled only while its own page's overlay job runs (`IsOwnPageJobRunning`), not by `IsJobRunning`, so Push Updated or another operation on the Workspace does not block it. Evidence is read with `git --no-optional-locks` and never waits for `GitProcessRunner.RepoLocks`, so it can overlap a write. A result produced while the Workspace was mutation-busy (at the click or when the run finished, carried by `Outcome.MutationOverlap`) is always offered as a suggestion with `AiTextApplyPolicy.MutationOverlapReason`, never applied silently. The New Pull Request dialog keeps its own busy gate.

### 1B. Log correlation (App ↔ Worker)

Two Serilog LogContext properties join App and Worker file logs for diagnosis. Names live in `GrayMoonLogProperties` (`GrayMoon.Abstractions`):

| Property | Meaning | Lifetime |
|---|---|---|
| `GrayMoonRequestId` | Hub `requestId` | One `SendCommandAsync` / one Worker command job |
| `GrayMoonOperationId` | Parent user/system mutation | One workspace overlay job (and Push/Update `RunId`) |

`WorkerBridge` pushes both into LogContext for the send/wait. The Worker pushes `GrayMoonRequestId` (and `GrayMoonOperationId` when the optional 4th `RequestCommand` argument is set) for the execute scope. File sinks under `%ProgramData%\GrayMoon\Logs\` append `req={GrayMoonRequestId} op={GrayMoonOperationId}` so nested lines stay greppable. Desktop native-bridge request ids are a separate channel and are not `GrayMoonRequestId`.

Typical support workflow:

```text
1. Grep graymoon-app-*.log for GrayMoonOperationId / [PushOrchestrator {RunId}]
2. Within that window, collect GrayMoonRequestId values from WorkerBridge lines
3. Grep graymoon-worker-*.log for those request ids (or the same operation id when on the wire)
```

Happy-path success stays at Debug on the App; failures, timeouts and Worker completion stay the loud signals. Do not invent a third hop Guid beside `requestId`.

---

## 2. Worker job pools

The Worker uses separate bounded queues for different command categories.

Current architecture:

```mermaid
flowchart LR
  In["Incoming commands"] --> Route{"route by name"}
  Route -->|"everything else"| Main["main pool"]
  Route -->|"GetGitChangeStatus, ListGitWorktrees, InspectWorktree, GetGitBranchHistory"| Read["read pool"]
  Route -->|"GetGitFileDiff, revision reads, version-file reads"| Diff["diff pool"]
  Route -->|"CollectGitEvidence, GenerateAiText, GetAiProviders"| Ai["AI pool"]
  Route -->|"QueryCodeSymbols"| Sym["code symbol pool"]
  Main -.-> Cap["bounded concurrency"]
  Read -.-> Cap
  Diff -.-> Cap
  Ai -.-> Cap
  Sym -.-> Cap
```

Routing is by command name in `WorkerCommandPoolRouter` (called from `SignalRConnectionHostedService`): `ReadOnlyCommands` = `GetGitChangeStatus`, `EnsureGitChangesWatchers`, `ListGitWorktrees`, `InspectWorktree`, `GetGitChangesMonitoring`, `ListWorkspaceRootFolders`, `InspectWorkspaceFolder`, `ReconcileDocumentCatalog`, `GetGitBranchHistory`; `DiffCommands` = `GetGitFileDiff`, `HoldWorktreeHookSyncs` (a flag in memory), `CheckFileVersions`, `ResolveGeneratedPackageReferences` (the last two only read files and take milliseconds, and the App waits for them each time it applies hook syncs, so they wait neither behind the GitVersion runs of the main pool nor behind the status scans and worktree inspections of the read pool), and the reads of Git objects that a page waits for (`CompareGitRevisions`, `GetGitRevisionFileDiff`, `GetGitRevisionTree`, `GetGitRevisionFile`); `AiCommands` = `CollectGitEvidence`, `GenerateAiText`, `GetAiProviders`; `QueryCodeSymbols` alone has the code symbol pool, because it runs several CodeGraph processes for up to a minute (one at a time, a queue of 8, no queue status reported to the App, `CodeSymbolJobBackgroundService`); everything else goes to the main pool. Each pool is a bounded `Channel<JobEnvelope>` drained by its own hosted service (`MainJobBackgroundService`, `ReadJobBackgroundService`, `DiffJobBackgroundService`, `AiJobBackgroundService`, all derived from `JobBackgroundService`).

The Documents commands stay out of the main pool too: `ReconcileDocumentCatalog` (a folder walk) runs in the read pool, `ReadDocumentCatalog` and `ReadDocumentFile` (short reads) in the diff pool.

A process that reads history can hold back the SQLite WAL checkpoint of the CodeGraph index while it reads, for example during a first build of the index.

Sizes (`WorkerOptions`):

```text
MaxConcurrentCommands       main pool   default Environment.ProcessorCount * 2
MaxConcurrentReadCommands   read pool   default 8
MaxConcurrentDiffCommands   diff pool   default 4
MaxConcurrentAiCommands     AI pool     default 4
(fixed)                     code symbol pool, 1
```

The main pool also carries Sync, push, restore, worktree create/remove (`CreateGitWorktree`, `RemoveGitWorktree`), Feature folder cleanup, the CodeGraph commands and every hook notify job. Its queue (`TrackedJobQueue`) holds commands and hook notify jobs apart and its workers always take a command first: the App waits for a command, nobody waits for a hook sync. A hook sync that is already running is not interrupted, so a command waits at most for one worker to finish its current job (`TrackedJobQueueTests`).

Intake and cancellation (`CommandRequestIntake`, in `SignalRConnectionHostedService.cs`):

- The .NET SignalR client runs one handler at a time, so the `RequestCommand` handler never waits. It registers the request in `CommandJobCancellationRegistry`, starts the queue write and returns. When the pool's queue is full the write waits for room in the background, in arrival order; nothing is rejected.
- `CancelCommand` is therefore delivered at once whatever the queues hold. It ends a wait for room (the caller gets `Command cancelled.`), makes a queued job skip, and cancels a running job through its linked token. A running command that ends with an answer although its job was cancelled is answered with it; one that ends cancelled gets `Command cancelled.` Stopping the Worker ends every wait for room the same way. A command that ends because its folder is being removed (`PathUnderRemovalException`) is answered `'<folder>' is being removed.` instead.
- A `CancelCommand` for a request that is not registered (it finished already, or its `RequestCommand` has not arrived yet) is remembered so a late `RequestCommand` is answered `Command cancelled.` without running. At most `MaxPendingCancellations` = 256 are remembered; the oldest is dropped first.
- Push and undo-push send their follow-up `SyncCommand` (commit counts, version, projects) before the command returns, with the job's cancellation token. The scan holds the job's pool slot and counts as pending work; cancelling the job ends the scan and the push or reset keeps its own result.
- A closed connection starts the reconnect loop only while the Worker is running; the loop observes the shutdown token that `StopAsync` cancels.
- `StartAsync` builds the connection and returns; the first connect loop (retry every 5 seconds) runs in the background and ends on the same shutdown token. The host starts hosted services one after another, so the hook listener and the job pools start whether or not the App is reachable.

This isolation matters.

A long push, restore, or repository sync should not force a user to wait behind the same queue for a diff or Git status scan.

Do not collapse these pools into one queue without a deliberate performance redesign.

---

## 2A. Repository access broker

`IRepositoryAccess` / `RepositoryAccess` (`GrayMoon.Worker/Abstractions/IRepositoryAccess.cs`, Worker singleton) is the single Worker owner of "who may touch this folder". It exists so the Worker's own handles (git processes, LibGit2Sharp repositories, file watchers, file walks) never block deleting a worktree or a Feature folder. It never touches programs the Worker did not start.

Shared leases:

- `TryAcquireShared(path, RepositoryAccessKind.ReadOnly | Mutating, forceTerminate, owner)` is taken for every git process, every LibGit2Sharp open and every long file walk. It returns null while the path equals or lies beneath an exclusive claim; callers then throw `PathUnderRemovalException`. `owner` lets the remover itself work inside its own claim.
- A lease exposes a `Yield` token. Holders must honour it; the process guard cancels the process when it fires and reports `PathUnderRemovalException`.

Exclusive claims (`AcquireExclusiveAsync(paths)`), used only by `GitWorktreeService.RemoveWorktreeAsync` and `FeatureFolderCleaner`:

```text
publish the claim (new leases beneath it are refused)
notify ancestor observers (ClaimBeneathStarted) and Release() registered IReleasable holders beneath it
cancel ReadOnly leases at once (Yield)
wait MutatingGrace 5 s for Mutating leases to finish, then cancel them
wait for zero leases up to Ceiling 15 s in total
force-terminate the processes the Worker started (forceTerminate), wait ForceSettle 1 s
else throw RepositoryAccessException (a defect; the claim is withdrawn)
```

Timings are `RepositoryAccessTimings.Default` (5 s, 15 s, 1 s).

Choke points (registered in `Cli/Handlers/RunCommandHandler.cs`):

- `RepositoryAccessCommandLineService` wraps `ICommandLineService` and `RepositoryAccessBoundedProcessRunner` wraps `IBoundedProcessRunner`; both use `RepositoryAccessGuard` on the process working directory (a process with no working directory takes no lease).
- `GitAccessClassifier` picks the lease kind from the git subcommand: known read-only subcommands (`status`, `diff`, `log`, `rev-parse`, `for-each-ref`, `ls-files`, `ls-remote`, `check-ignore`, ...; `branch`/`config`/`tag`/`remote`/`stash`/`worktree` only in their listing forms) are ReadOnly. Anything else, and every non-git executable, is Mutating.
- LibGit2Sharp openers take their own leases: `LibGit2SharpLocalGitSnapshotReader`, `LibGit2SharpGitIgnoreService` (the session holds its lease for its whole life), `LibGit2SharpConfigReader`, `GitVersionInputFingerprint` (all ReadOnly) and `RepositoryConfigurationInitializer` (Mutating, because it writes config).
- `GitRepositoryWatcher` implements `IReleasable` (Release disposes both `FileSystemWatcher`s; it cannot restart in `OnError`) and `IRepositoryAccessObserver` (an ancestor watcher pauses while a claim beneath it is active). `GitRepositoryWatcherManager.Acquire` refuses covered paths. Released watchers are not recreated automatically; the next `Acquire` (`GetGitChangeStatus`) or `Touch` recreates them (see "Watcher lifecycle").

App side:

- A `GetGitChangeStatus` result with `ErrorCode = "PathUnderRemoval"` is expected, not an error (`GitStatusRefreshCoordinator`, `WorkspaceFeatureOperations`).
- `IWorkspaceGitChangesMonitoringPause` (section 9A) keeps scans, audits and watcher renewal away from a context whose folders GrayMoon creates or removes; the scanner enforces it for every caller. It does not replace the claim: for what may touch a folder being removed, the Worker broker is authoritative.

---

## 3. App-side operation locking

`OperationCoordinator` (singleton, `Services/Jobs/OperationCoordinator.cs`, contract `IOperationCoordinator` in `GrayMoon.Application/Operations`) is the only way to start Workspace work. It admits an `OperationRequest` (an intent descriptor, a scope, and an actor: Ui, Rest, Mcp or System) over `WorkspaceOperationRunner`, the process-wide hierarchical lock, whose start methods are internal to it (`OperationStartConventionTests` fails on any other caller). The runner implements only the reads of `IWorkspaceOperationRunner`; the coordinator implements `IWorkspaceOperationLock`, the port the facades use.

The lock has two levels:

```text
structural (TryStartStructural)   whole Workspace; refused while any context mutation or another structural one runs
context    (TryStartContext)      one per WorkspaceFeatureContextId; refused while a structural one runs
```

Mutations in different contexts (the special Workspace and Feature A, or Feature A and Feature B) can run concurrently. A second mutation in the same context does not start: the caller gets a snapshot of the holder (`AdmissionResult.Holder`; in a page, a view handle whose Abort and Background do nothing), never something that can cancel it. There is no queue.

An operation has three separate parts: `ExecutionState` (Accepted, Running, Cancelling, Settled; AwaitingApproval and RecoveryRequired come with the journal), `Outcome` (`OperationOutcomeStatus`, set when it settles) and `CancelRequest` (who asked, when, why). Abort is a cancel request: the state becomes Cancelling, the token is cancelled once, and the lock is held until the work returns; the overlay says "Cancelling - waiting for the current step to stop..." and offers no second Abort. The outcome comes from the work: its `OperationOutcomeReport`, or for older work that returns nothing, Succeeded marked unclassified; a cancellation after a cancel request is Cancelled, or Partial when a target already changed; a cancellation nobody asked for, or any other exception, is Failed. The page's `BackgroundJobState` is a projection: Running until settled, then Completed (Succeeded, NoOp, Skipped, Partial), Aborted (Cancelled) or Faulted. Settling records the outcome, releases the lock, then publishes the settled state, so a listener can start the next operation at once. One `OperationId` (128 random bits) names the operation in the lock, the logs (`GrayMoonOperationContext`) and later the journal and MCP receipts.

Who may cancel: a person (Ui) or System may cancel any operation; Rest and Mcp only an operation started under the same actor. Closing a tab never cancels a Workspace operation; another tab sees it and can cancel it.

Join rule for the facades: while an admitted operation runs, `OperationAmbient` (an `AsyncLocal`) names it. A facade's `TryStartStructural` / `TryStartContext` inside it runs as a phase of that operation (same id, token and terminal, no new lock) when the operation's scope covers the request, and is refused and logged as an error when it does not. Outside any operation the facade's start is admitted for a person.

Structural operation kinds:

```text
create-feature               WorkspaceFeatureOperations.CreateFeatureAsync
repair-feature               WorkspaceFeatureOperations (Feature Status Repair, gm_feature_repair)
rollback-feature             WorkspaceFeatureOperations (Feature Status Roll back)
remove-external-worktree     WorkspaceExternalWorktreeOperations
enable-workspace-repository  WorkspaceRepositoryOperations
disable-workspace-repository, remove-workspace
                             WorkspaceRepositoryOperations (folders are detached first)
remove-workspace-repositories
                             WorkspaceRepositoryOperations (the shared files first, then the folders are detached)
codegraph-init               WorkspaceCodeGraphActivation (watching an index build from Workspace settings)
local-settings-reconcile     WorkspaceManifestService (reading graymoon.local.json again, skipped while busy)
reference-mode               WorkspaceReferenceOperations (read only on / off for one or all repositories, and the default)
legacy TryStart              treated as structural; also REST WorkspaceCommandHttp.RunExclusiveAsync
```

Remove Feature is not structural and takes no Workspace lock (section 3A).

**Lock order for the shared files.** `WorkspaceManifestService` has one gate per Workspace (`TagPinGates`) around each of its writes to `graymoon.json`, `.gitignore` and `codegraph.json`, together with the read before it, so a tag that is recorded during a settings save waits and then changes the new definition. The structural lock is taken first, the gate second. Code in the gate reads the database and does not write it, and it never calls a method that takes the gate, because the gate is not reentrant. What changes the file outside GrayMoon is found by the conditional write (03, section 4A).

**Order of a removal** (`WorkspaceRepositoryOperations.RemoveSourcesAsync`, `remove-workspace-repositories`):

```text
1  shared files     WriteSharedFilesAsync with RemovedRepositoryUrls. Not written: nothing is removed. Not known (the Worker's
                    answer was lost): the removal stops and compares again; no hook and no row has changed
2  hooks, watchers  WorkspaceRepositoryDetacher
3  rows             profile, removed and added links; from here on an abort does not stop it
4  added Sources    this computer's read only default, then WriteSharedFilesAsync with AddedRepositoryIds; a failure is a warning
```

The definition is first because it owns the list: once it is changed, no write and no Sync brings the repository back. A failure in step 2 or 3 names the step, and the repository is then a Source that the definition does not list. The definition is compared again after such a failure, so the banner names it. Without a Workspace repository step 1 does nothing and the messages are those of the detach.

Adding repositories to a Feature (`add-feature-repositories`, `FeatureAdmissionService.AddRepositoriesAsync`, section 5C) takes the context lock of that Feature only.

`BackgroundJobService.StartWorkspaceJob(key, message, descriptor, scope, work)` admits a page job with the scope the page captured when it queued the job. The Git Changes page does that: stage, unstage, commit and undo lock only the selected context (commit with "Push committed" stays structural, because the push writes rows all contexts share), and its key is the path plus the URL's `?context=` (`WorkspaceJobKeys.ContextPageKey`). `BackgroundJobOverlay` looks up that key first and then the bare path, so a tab on another Feature neither shows nor can abort the job. The Repositories page does the same for its Fetch jobs: Fetch (all, a level or chosen repositories, `OperationDescriptors.RepositoriesFetch`) and Fetch branches (one repository or all, `RepositoriesFetchBranches`) lock only the context captured when the job is queued, under `WorkspaceJobKeys.RepositoriesContextKey` (`/workspaces/{id}?context={contextId}` for a Feature, the bare path for the special Workspace). A fetch writes only what a fetch changes for that context, like the lock-free remote refresh of section 3A. Other page jobs still go through `StartJob`, which picks the level from the key: `/workspaces/{id}/ctx/{contextId}/...` takes a context lock, any other `/workspaces/{id}...` key the structural lock. Sync, Pull, restore, dependency update, push, prepare, branch checkout and create, Return to Default and pull requests are still structural (Sync and Pull write the dependency levels and rows every context reads, as their MCP intents say).

The Repositories page asks for its selected context: `RepositoriesPageJobs.IsBusy` (the actions and dialogs) is `IsBusyFor(context key, Context(selected))`, so a person's job in another context does not disable them, and the context selector is disabled only while the job the page overlay shows runs (`RepositoriesPageJobs.IsContextSelectorLocked`: this context's own job or a structural one). Every job keeps the context it was queued with, so switching context while one runs is safe.

In the same context as an AI operation the coordinator still refuses a person's Fetch (fetch and push both write `refs/remotes/*`): nothing starts and the conflict card names the operation by its intent's label and, when it reported one, where it is now (its progress text, for example the level or what it waits for). A Fetch in another context runs. An AI operation that is itself structural still refuses every person's start in the Workspace.

The MCP intents that publish lock only their context (triage 2026-12-17, #3): push (`gm_publish` in push mode, `workspace.push`), commit with push (`gm_changes_commit` with `push`, `changes.commit-push`), Update and Push (`gm_publish`, `workspace.update-push`), pull request create (`gm_pull_request_create`, `pull-request.create`) and the merge run of a Feature (`gm_merge`, `merge.run`). Each changes only its context's checkouts and writes that context's own rows (commit counts, upstream, projects and levels, pull requests, its recompute); for the special Workspace those are the shared link rows, which are its own state. The rows they touch that every context shares are written the same way by the lock-free hook sync (`SyncBackgroundService`, `WorkspaceCommitSyncHandler`) and by a context's Fetch: remote branch rows, package registry matches (`SetPackagesMatchedConnectorsAsync`, a set-based update that tolerates a concurrent project merge), the generated package rows only the special Workspace writes, and the Workspace's last sync time. A merge run that leaves no pull request of the Feature open also pulls the main checkouts and removes the Feature at its end: the removal through `IFeatureRemovalQueue` like the Remove dialog, which takes no Workspace lock, and the pull as an operation of its own that locks the context of the main checkouts (`workspace.pull-behind`, below). A Feature's project refresh does not write the shared link (`RefreshWorkspaceProjectsAsync` sets `RepositoryType` there only for the special Workspace). The merge run of the Workspace context stays structural: after each wave its Sync of the special Workspace links the repositories the Workspace definition adds, imports the definition's version files and records tag pins in `graymoon.json`, and its Return to Default runs; all of that is Workspace-wide. Return to Default, Sync, Pull, dependency update (`gm_publish` in update mode), prepare and Create/Repair Feature stay structural too. Two operations in the same context still exclude each other, and a structural operation excludes them all. Worktrees of one repository share its `refs/remotes/*`, and the Worker serializes git per checkout path, so a push in one context and a Fetch in another can meet on a remote ref; git's ref lock then fails one of them, which reports the error, as two Fetches in two contexts already could. The Repositories page's own Update and Push and Push (page jobs) are unchanged and structural (section 3B).

This protects multi-step orchestration from overlapping writes and Git operations.

`BackgroundJobService` is not the lock itself. It attaches UI/circuit job handles and overlays to process-wide operations. It never attaches an AI operation (actor Mcp): `GetJob` skips them, so no page shows an overlay for AI work, and `IsRunning` / `IsBusyFor` count only work that is not an agent's, so AI work never disables a page. The coordinator's admission stays the authority: when a person's page job is refused because an AI operation holds the lock, `BackgroundJobService` posts the conflict card (`AiConflictKey`, a `CornerResult` with `CornerAction`s: View Agents, Abort of that operation id) instead of `StartRefusedMessage`, and attaches nothing. The card text (`AiConflictText`) names the agent, the operation's label and its current progress as plain sentences without quotation marks ("Example agent is running Updating and pushing. Now Waiting for CI on level 2. Wait for it to finish and try again, or abort it.").

AI operations (actor Mcp) get three more rules at the coordinator. A person's hold (`OperationHoldStore`) on a context, or on the whole Workspace, refuses every AI start it covers with `Held`, for every grant; it never refuses a person or a read. A person's cancel of AI work places that hold (on the context, or the Workspace for structural work) and writes it to the database before the cancel returns; a cancel by the agent itself or by System places none. `OperationCoordinator.RequestCancel` and `OperationHoldStore.Place` block their thread until the hold is stored, which includes the wait for the write lease; pages, and the two stores that place the hold of a denied approval, call `RequestCancelAsync` and `PlaceAsync`, which run them on another thread. Blocked on the circuit thread, the wait could be for a transaction of that same circuit, which then could not go on (`HoldOnThePageThreadTests`; `HumanOnlyDecisionConventionTests` lists who may call the blocking forms). The hold store has two locks: a storing lock, held while a hold is checked and written, and a lock of the in-memory list, never held across I/O. `FindHolding`, the admission of AI work, takes both and so waits for a hold that is being stored; `ListActive`, which pages read, does not wait. The same cancel ends the agent's approved work authorization in the context the work was for, so releasing the hold alone does not let it commit or push there again. A denied approval places one too. Only a person releases a hold, in GrayMoon (`HumanOnlyDecisionConventionTests` fails on any other caller of `ReleaseAsync`, `ApproveAsync` or `DenyAsync`). Each AI operation is journaled (`OperationJournal`): the row is written as the first step of its work, and a write that fails settles the operation Failed without running anything; the settled row is written before the lock is released.

Worker delivery: `WorkerBridge.SendCommandAsync` tells the operation on its flow when a command was sent and its reply never came (the Worker connection dropped, the command timed out, or it was cancelled after the send). "Sent" means SignalR's `SendAsync` returned; without a Worker change the App cannot see the Worker receive it, so this errs toward "may have run". An operation that then fails settles with outcome Unknown and execution state RecoveryRequired (its lock is released; the page shows it as Faulted). A command refused or failed before the send, or answered, keeps its normal outcome, and so does an intent whose descriptor says `IsSafeToRepeat` (`feature.add-repositories`, `feature.repair` and `feature.create` with chosen repositories): it settles as Failed or Partial, and a new call goes on from what the lost one did. A cancel after the send keeps Cancelled or Partial.

`IWorkspaceLockedOperation.RunBackgroundableAsync(work)` marks a phase of a locked operation as backgroundable: while it runs the overlay shows Background instead of Abort, and Background cancels only that phase's token (section 5F).

### Read only mode changes

A change of the read only state is structural, so it and any other operation of the Workspace exclude each other: the change is refused while an operation holds the lock of any context, and no operation starts while the change runs. An operation that is already running keeps the eligibility it loaded; it is not retargeted.

`WorkspaceReferenceOperations.ChangeAsync` runs: the activation check (`ReferenceActivationChecker`: the Workspace checkout and every Feature worktree of each repository, repositories in parallel up to `WorkspaceOptions.MaxParallelOperations`, the checkouts of one repository one after the other), then the database write, then the definition file, then the recorded branch and commit. A blocked repository refuses the whole change before anything is written. Without a Worker, turning read only on is refused. The Worker's git output of the check reaches the operation's terminal like any other operation's.

A pull of a read only repository is sent with `pullOnly` (`CommitSyncRepositoryRequest`): the Worker runs `git pull --ff-only`, refuses a branch with local commits before pulling, reports `localChangesBlockPull` when local changes are in the way, never pushes, and returns the commit it arrived at.

Every pull of the Worker (`GitService.PullAsync` and `PullFastForwardOnlyAsync`) follows the same safety rules:

- It does not start while a merge, rebase or cherry-pick is unfinished in the checkout. It looks before it queues for the repository's write lock and again in every attempt, with the lock held. `GitOperationInProgress` reads that from the marker files of the worktree's own git directory. The refusal names the operation (`operationInProgress` in the `CommitSyncRepository` response) and changes no file, index entry or HEAD; the fetch before it has already run. With nothing incoming there is nothing to pull and the unfinished operation is not reported.
- It runs with `--no-rebase` and `merge.autoStash=false`, whatever the user's Git configuration says: a rebase rewrites local commits, and an autostash does not put staged changes back as staged.
- The answer names what stood in the way: the files of a conflict (`conflictedPaths`), local changes the pull would overwrite (`localChangesBlockPull`, for every pull), a checkout that is on no branch (`notOnBranch`), and a fetch that failed (`fetchFailed`).
- When it fails, `MERGE_HEAD` says whether it left a merge open and the unmerged entries of the index say whether that is a conflict (`mergeConflict`); git's text decides neither. `GitRemoteIntegrateService` (pull, and the pull before a push) aborts a merge left open, with or without a conflict, and checks that it is gone. An abort that failed is reported with its own message and `mergeAbortFailed`. Return to Default does not abort: a conflict in its pull stays open in the checkout, unless the return is cancelled.
- A pull cancelled while git runs undoes the merge it opened (`GitService.PullAsync`, for pull, push and Return to Default), and stays cancelled. The check, git and the undo of one attempt run under one hold of the repository's write lock, so no other Worker command comes between them. The lock is free between two attempts: a merge that an attempt left open is recognized later by the time its `MERGE_HEAD` was written, and any other merge is never aborted. The lock is also free once the pull has returned, so `GitPullResult.OpenMerge` carries that time and `AbortMergeAsync` (`GitRemoteIntegrateService` and a cancelled Return to Default) compares it under the lock: another merge is left as it is and reported with `mergeAbortFailed` and a message of its own (the pull's merge is gone, another one is open and was not aborted), and when no merge is open any more there is nothing to abort. A pull cancelled between two attempts leaves another merge alone too, but it ends as a plain cancellation: the answer does not name the other merge that is open. In a folder that is being removed nothing is undone: every process started there ends or is refused with `PathUnderRemovalException`, also when its job was cancelled at the same time. Known limit: when that removal is then refused, the merge stays open, and the next pull there that has something to pull names it. When the abort fails, the command answers with that failure instead of the cancellation: `mergeAbortFailed`, its message, and the folder in `mergeLeftOpenIn`.
- Accepted limits of telling the pull's merge from another one. Git that runs outside the Worker (a terminal, an IDE) does not take the write lock, so these limits stay:
  - A process outside GrayMoon can open a merge between the comparison and `git merge --abort`. That merge can then be aborted, although it is not the pull's.
  - A process outside GrayMoon can open a merge while the pull runs. That merge can be taken as the pull's merge and aborted after the pull fails or is cancelled. This can happen in two windows:
    - From the check for an unfinished operation until git reaches its merge step. This includes the whole fetch inside `git pull`. The fetch depends on the network and can take seconds or longer.
    - Between the exit of git and the moment the Worker reads `MERGE_HEAD`.
  - The comparison of write times does not cover these two windows, because the time it compares with is already that of the other merge.
  - This contradicts the rule that a merge that was open when git started is never aborted, and the rule that any other merge is never aborted. The owner accepted this limit on 2026-12-28. The rules stay as they are.
- The App waits no more for a command it cancelled or that timed out, so that answer comes to nobody. `WorkerHub.ResponseCommand` gives an answer without a waiting caller to `LateMergeFailures` (singleton), which logs a failed abort and shows it in the message corner of every open tab as "A merge is still open", with the folder, until it is closed. Every other late answer is dropped. With no tab open, or when the Worker stops or loses its connection first, only the log has it; the next pull there that has something to pull is refused and names the open merge.

A pull runs with hooks off, so no merge hook reports what it brought in. `CommitSyncRepository` therefore carries the Workspace capabilities and, after a successful pull in a Workspace that discovers projects, returns the scanned projects in its state snapshot (a refused or failed pull scans none, except when only the push after a pull that took commits failed; a failed scan is "not probed", never an empty list). `WorkspaceCommitSyncHandler` ends a pull job with one `CompletePullAsync` when a pull succeeded or its answer has a state: the single pull stores its projects with the state write; the bulk pull, whose repositories run at the same time, writes each row with `RepositoryStateWriteOptions.DeferProjects` and then stores all the projects as one projection (`WorkspaceRepositoryStateWriter.ApplyProjectsAsync`). After that it runs one recompute of the context (version-file check and dependency stats, shared with hook syncs through `SyncRecomputeCoalescer`) and broadcasts `ContextSynced`. A failure in that step does not fail the pull: it is logged and shown as a page error, and the next Sync recomputes the same state. A cancelled bulk pull skips the step.

`ArchivedRepositoryVerifier` is not an operation and takes no lock: for repositories marked archived it asks the provider once per opened Repositories page and before a push plan or a push, and clears the mark when the provider says the repository is no longer archived.

### 3A. Lock-free Feature background work

These run without any Workspace or context lock, so Sync and every other operation keep working:

- **Pull of what is behind.** `IWorkspaceSyncOperations.PullBehindAsync` is the one pull for the removal of a Feature, the end of a merge run and `gm_workspace_refresh`. The caller has fetched and passes the repositories whose fetch failed; those are reported and not pulled. The others with incoming commits are pulled one after another in dependency order, where the policy allows it, never pushed, with one recompute at the end. Each repository gets one outcome (`PullBehindOutcome`), and one that fails does not stop the next. When the Worker is lost during a pull, that repository is reported as not known and is not tried again. When the pull brought a new `graymoon.json`, `gm_workspace_refresh` adds the repositories it lists, as Sync does; the other two callers only say that Sync would add them.
- **Pull of the main checkouts before a removal.** `MainCheckoutsPull` (singleton) serves the removal queue, when the person ticked it, and the merge run. It fetches with `IWorkspaceRemoteRefresh`, without joining a refresh that already runs, because that one can have begun before the last merge. Then it pulls as an operation on the context of the main checkouts, or as a step of the operation it runs in when that one holds this lock already (a wrap). It never waits for other work there, which can wait for a person: when something runs, or a person put the work of AI agents on hold, nothing is pulled and the result says why. Two removals of one Workspace take turns. Only a cancellation before the pull is thrown; everything else is in the result, and the removal goes on. When the App stops, what was pulled stays and the Feature is unchanged.
- **Remove Feature.** The dialog opens from stored facts (no Worker command); the live inspection of every repository runs only on "Review details". Confirming the dialog enqueues into `FeatureRemovalQueue` (hosted `BackgroundService`, unbounded channel, `IFeatureRemovalQueue.MaxConcurrentRemovals` = 4 concurrent removals, the rest FIFO, one pending entry per context). `RemoveFeatureAsync` takes no Workspace lock and does not refresh the Workspace. Enqueueing reserves the Feature context (`IWorkspaceOperationLock.TryBeginClosing`), and a removal gets its place in the queue only when the work it then waits for has ended: the structural operation of the Workspace (whichever context started it), the operation of the Feature context, and the open uses of the context (a change made on the Changes page, discard included, and a Documents scan), with the uses those operations open meanwhile. A new use, and an operation that names the context as its scope or working context, is refused. A waiting removal takes none of the 4 places, has no deadline and shows what it waits for. The `FeatureVersionStage` of the context is stopped before the removal and started again when the Feature was not removed. The queue runs `IWorkspaceRemoteRefresh.RunAsync` to its end before it calls `RemoveFeatureAsync`, so the Workspace shows that it is behind when the user creates the next Feature, and the refresh does not run beside the removal it belongs to; the departing page does not start it. The refresh is a remote-only observation, not a Sync: `WorkspaceGitService.QuickFetchAsync` sends one `FetchCommits` per Workspace repository (git fetch with pruning and tags, then one in-process read of the local refs, so the fetch is its only git process) and stores, through `WorkspaceRepositoryStateWriter`, only what a fetch can change: incoming and outgoing commit counts, default-branch behind and ahead counts, the upstream flag, the tag rows and the local and remote branch rows (pruned branches go). It sends no `SyncRepository`, runs no GitVersion, project discovery, file-version check or dependency recompute, does not read HEAD or the working tree again, and takes no Workspace lock, because nothing it writes says what is checked out (Create Feature is not blocked by it). A repository whose fetch fails keeps its stored values and is logged. Removals of one Workspace that arrive while a refresh is running share that refresh. A refresh that fails is logged and the removal goes on. With `RemoveFeatureOptions.PullWorkspace` the queue runs `MainCheckoutsPull` in place of this refresh, and `OperationResult.WorkspacePull` carries its result to the outcome message, also when the removal fails after it. What the full Sync used to repair here, a checkout that moved without GrayMoon seeing it, is now repaired by Create Feature itself (the `StoredStateCheck` stage of section 5C); a checkout whose files changed without a commit and without a watcher event waits for the periodic audit or an explicit Sync. A Sync of every Workspace repository beside the removal of every worktree made the removal take 160 to 225 s against 93 s alone (logs of 2026-11-25). The outcome is raised through `IFeatureRemovalQueue.Completed`; `MessageCorner.razor` in every open tab turns it into a toast (the queue is a singleton and cannot hold the per-circuit `IToastService`).
- **Feature reconciliation** (`WorkspaceFeatureReconciler`, section 5E). Skips every Workspace that `IsWorkspaceStructurallyBusy`.
- **Pending-delete sweep** (`FeatureFolderCleanupService`, section 5D). Skips while `IsWorkspaceStructurallyBusy`; a background removal does not stop it, because the sweep excludes Features that still exist.

### 3B. Update and Push: locks, approvals and outcomes

- **Lock key per surface.** The notification popup and the Repositories page start Update and Push under the whole-Workspace key `/workspaces/{id}` (structural lock), in every context; only the page's Fetch jobs use the context key (section 3). The runner refuses a structural start while any context is held, and a context start while a structural one runs. A REST call runs inside `WorkspaceCommandHttp.RunExclusiveAsync` on the special Workspace context and returns 409 "A workspace operation is already running." when the lock is busy.
- **`StartJob` can start nothing.** When the lock is already held, `BackgroundJobService.StartJob` does not run the new body and returns a handle for the other job with `WasStarted == false` (section 4). The "Continue with normal push?" callbacks therefore wait in memory, up to 10 seconds, for no job to be running before they start the continuation.
- **Pending approvals** (`UpdateAndPushApprovalStore`) live in memory in a singleton: single use, 30 minutes, bound to the Workspace and context, never persisted. The continuation re-plans and pushes only repositories that are still pending and were approved.
- **One outcome per run.** The combined run gets one `RunId`; `WorkspaceOperationOutcomeStore.Begin(workspace, context, operation, runId)` joins the existing entry when the RunId matches, so the nested update and push facades do not replace it. An update failure therefore stays visible after the push phase.
- **Cost of the default-branch re-check.** One read of the stored repository snapshots when the run starts; no Worker call and nothing per level.

---

## 4. Page jobs and cancellation

A long operation may continue after the user navigates away from the page that started it.

Therefore:

- page code must not capture disposable page state inside long-running background callbacks unless safely marshaled;
- cancellation must flow through application/Worker boundaries;
- the operation result is persisted independently from the initiating page;
- a later page can re-read the resulting persisted state.

`BackgroundJobService.StartJob` can refuse to start: a job for the key is already running, or the Workspace or context lock is held by another operation. The new work is then dropped, the refusal is logged, the tab that asked gets a warning toast ("Another operation is still running, so this one was not started. Try again when it finishes."), and the returned `BackgroundJobHandle` has `WasStarted == false`: it only shows the job that is running (state, message, terminal, Abort) and ignores `ReportProgress` from the refused caller. A caller that reports an outcome for its own work checks `IsRunning` first or `WasStarted` afterwards.

A job body runs on the thread pool while the dispatcher may be rendering the page, so the Repositories, Actions and Git Changes pages follow three rules:

- **Load off-thread, apply on the dispatcher.** The Repositories grid reload (`RefreshFromSync`, also reached through `ReloadWorkspaceDataFromFreshScopeAsync`) is a load step (`LoadWorkspaceReloadSnapshotAsync`: header, index and header state into a `WorkspaceReloadSnapshot`, no page field assigned) followed by an apply step (`ApplyWorkspaceReloadSnapshotAsync`) that always runs inside `InvokeAsync`. The apply step first asks `PageStateApplyGuard.ShouldApply` and drops the snapshot when the page is disposed or the Feature context changed since the load started. Per-repository callbacks from a running job (sync status, repository errors) go through `SafeInvoke` for the same reason. The reload can be awaited from any thread. The Repositories page keeps the errors of each context apart (`ContextErrors`), so a job writes to the context it ran in whichever one the page shows when it ends.
- **A job uses the context it was queued with.** Each action reads `RequireSelectedContextId()` once into a local before `StartJob` / `StartPageJob` and passes that value into the job, including the helper methods the job calls (push, restore, Return to Default). Changing `?context=` while a job runs does not retarget it; the commit-then-push job on Git Changes pushes in the context it committed in. The same holds for an event handler that awaits without a job: the custom-dependency save, the push badge's dependency lookup and the dependency tooltip load read the context before their first `await`, and the tooltip load drops its result when the context changed while it ran.
- **A context page follows its `?context=` value while it stays open.** Browser back and forward change the URL without the selector. Every page that takes the value compares it in `OnParametersSetAsync` with what it is bound to and switches when it differs. Actions, Dependencies, Files and Packages do this with `PageContextBinding` (`PageJobGuards.cs`): `Bind` when the context is resolved or switched (the bound value is the Feature id, and null for the special Workspace, whose URL has no `?context=`), `QueryChanged` in `OnParametersSetAsync`, `WorkspaceContextNavigationService.ResolveQueryChangeAsync` for the new value (a Feature of this Workspace, otherwise the Workspace; never the remembered selection, and the URL is not rewritten), one `SelectContextAsync` for every switch, loads through `RunLatestAsync` (never two at once, and the last one begins after the latest switch), and the generation captured before the first await so a load that was overtaken assigns nothing and leaves the loading indicator alone. Repositories, Git Changes and Projects follow the value with their own, older fields. `ContextPageBindingDisciplineTests` reads the page sources and fails for a context page without the rule.
- **The sync hub attaches after the load, not on the first render.** The first render can happen while the page is still loading, so the Repositories and Actions pages check `PageRealtimeGate.ShouldAttachHub` on every render until the connection exists. The Actions on-open background refresh starts the same way, once, when the rows are loaded.

### 4A. Operation progress

Progress is a record, `OperationProgress` (`GrayMoon.Application/OperationModels.cs`), not a string with newlines. `Message` is one short line every reader can show. The optional parts are what a reader shows apart from it:

- `Stage`: `OperationStage(Kind, Number, Of)`, a dependency level ("Level 5 of 7") or a merge wave. `Of` is the highest level of the run when known.
- `Wait`: `OperationWait(Reason, Since, Deadline, Found, Needed)`, what the operation waits for (`Packages` or `Checks`), since when, until when it gives up, and how many of the awaited things are there.
- `Repositories`: one `OperationRepositoryProgress` row per repository of the current step: name, phase, pull request number, full SHA, and the passed, failed and running CI check counts.

Each report replaces the previous one as a whole. Times are timestamps, never a countdown: the reader draws the time left from `Deadline`, so a producer reports again only when the state really changes. `WorkspaceOperation.ReportProgress` also drops a report that equals the current one (`OperationProgress.SameAs` compares the repository rows too), so `Sequence` moves, and a `gm_operation` wait with `afterSequence` wakes, only for a real change.

The record travels whole through every adapter: `WorkspaceOperation.ToOperationProgress`, `BackgroundJobHandle.ToOperationProgress` (a circuit job keeps it as `Progress`; a handle bound to an operation reads the operation's), `IOperationContext.ToOperationProgress()` for MCP work (`OperationContextExtensions`), and `IWorkspaceLockedOperation.ReportProgress(OperationProgress)` (the joined phase forwards it). `OperationSnapshot.ProgressDetail` carries the whole latest report next to the `Progress` message. `ToOperationProgress(Action<string>)` and `SynchronousProgress` remain as message-only adapters for callers that only have a string sink.

Producers:

- The synchronized push (`WorkspacePushService.PushLevelAsync`) stamps every report of a level with its stage (`IProgress<OperationProgress>.WithStage`), so its steps report plain messages ("Pushing 2 repositories...", "Restoring packages..."). The package wait reports "Waiting for packages" with a `Packages` wait through `PackageWaitProgress`, once at the start and again only when a package is found or the deadline moves; the polling loop calls it on every tick. The level-order push (`RunPushReposInLevelOrderAsync`) stamps its levels the same way.
- The dependency update (`DependencyUpdateOrchestrator`) reports each level's steps with the level as the stage.
- Update and Push: `TwoLaneProgress` keeps each lane's latest record and forwards the one that reported last, whole (`UpdateLane`, `PushLane`). `UpdateAndPushObserver.Report` receives the record; `ReportProgress` (message only) is called only when `Report` is not set. The MCP tool's `LaneProgress.DescribeProgress` puts its lane summary into the message and keeps the rest of the record.
- A CI wait over several repositories uses `ChecksWaitProgress`: `Seed` adds one waiting row per repository (name, pull request, SHA), `Update` sets one repository's check counts in place (the other rows stay), and a report goes out only when a row changed. It reports `OperationProgress.WaitingForChecks`: message "Waiting for CI", a `Checks` wait whose found and needed are the repositories whose checks finished and all that have CI, and whose deadline is the one the caller gave. `SetNoChecks` marks a repository without CI (phase `NoChecks`): its row stays, but it is not counted. The merge run (`WorkspaceMergeOperations`) waits for all pull requests of a level in one polling loop against one level deadline and passes it, so readers show the time left for the CI wait. In a Workspace without dependency levels that report has no stage.

Readers:

- The Agents tile follows its operation within about a second (`AiOperationsControls.ProgressChanged`, from memory; `02-system-architecture.md`). It shows the message (`OperationProgressView.Message`; a package wait says "Waiting for 8 packages..." or "Found 3 of 8 packages", a CI wait says how many repositories it still waits for, "Waiting for CI in 2 repositories") and the labeled fields of `ProgressFields` (`OperationProgressView.Fields`): Level, Left, then CI "n passed, k failed" (the failed part in the error color), which is left out until a repository has a result. How long the operation runs is in the meta row next to its start time (`ElapsedTime`, its own one-second timer). Each value is its own field with the label styled apart; nothing is joined into a sentence or written as "label: value". While the report has a wait, `ProgressFields` re-renders every second from a `TimeProvider` timer. Repository names, CI state and SHAs are only in tooltips.
- The loading overlay (`LoadingOverlay.Progress`, given by `BackgroundJobOverlay` from the job handle) does not show those fields. It turns a structured report into its own text (`OperationProgressView.OverlayMessage`): the message line (a package wait says "Waiting for 3 packages..." or "Found 1 of 3 packages", a CI wait "Waiting for CI in 2 repositories"), the time left as mm:ss while the wait has a deadline, and "Level n" for a level stage. It splits that text, or a plain message, with `LoadingOverlay.ParseOverlayMessage`, and while the wait has a deadline it re-renders every second from a `TimeProvider` timer.
- The Repositories navigation dot's tooltip is one line (`OperationProgressView.OneLine`): the same message, level and CI results, without the clocks.
- `gm_operation` and every receipt carry a `progress` object (`McpReceiptProgress`): `message` (one line), `stage {kind, number, of}`, `wait {reason, since, deadline, found, needed}` and `repositories[] {name, phase, pullRequestNumber, sha, passed, failed, running}`. Absent parts are left out; a settled operation has no `progress`.

### 4B. Job terminal, queue state and the overlay

- **State.** A `BackgroundJobHandle` is `Running`, then `Completed`, `Faulted` or `Aborted`. `BackgroundJobService` belongs to the circuit; closing the tab ends its jobs, navigation does not.
- **Terminal.** Each job owns a `JobTerminalBuffer` with the last 800 lines. `TerminalSinkContext` is an `AsyncLocal` that names the buffer of the running work: `WorkerBridge.SendCommandAsync` reads `TerminalSinkContext.Current` and appends every `CommandOutput` line of the command to it, so no service passes the buffer along. `BackgroundJobService` and `WorkspaceOperationRunner` set it with `TerminalSinkContext.Use(...)` around the `Task.Run` body. `TerminalSinkContext.Suppress()` keeps file or diff content out of the log.
- **Queue state.** `WorkerQueueStateService` (singleton) holds what the Worker reports with `ReportQueueStatus`: the total and the count per Workspace, cleared on disconnect. `GetTotalPendingCount()` feeds the Worker badge and `LoadingOverlay`; `HasWorkspaceJobsPending(workspaceId)` answers for one Workspace (no page calls it today).
- **Which overlay shows.** `BackgroundJobOverlay` looks up the job on every navigation and job change (`FindOverlayJob`): first the key of the path plus `?context=`, then the bare path. The key is the exact URL path, so a job started on Repositories is visible only on the Repositories URL and not on Changes, and the other way round. That is intentional.
- **Shown in place.** The one who starts a job can say that the page of its key shows the job itself (`isShownInPlace` of `StartWorkspaceJob`, `RunWithoutLockAsync` and `WorkspaceCommitMessageFirst.WithOverlayAsync`; `BackgroundJobHandle.IsShownInPlace`, for a Workspace operation kept at the operation, so a second tab reads the same). `BackgroundJobOverlay` leaves such a job out and the page shows it with `JobLogStrip`. The jobs of the Changes page say it, and the write of the AI message before a commit: `StartPageJobFor` and `CommitWorkspaceCoreAsync` of `WorkspaceGitChanges`. That page has one strip, last in `.changes-stage`, which ends above the playback. A repository that refuses is told to the job in `SayFailureAsync`, with the text of the Worker. The person reads it once: in the strip while this page shows that context at the end of the job, else in a toast, and then the strip does not say it at the next visit (`SayWhereNoStripIsAsync`). A job that the person aborted leaves no strip, so what failed before that is a toast too, and so is the failure of a single file or folder, which has no job. Nothing covers the page then, so `StartMutation` starts nothing while work runs in the context, and what the person writes in the commit box meanwhile stays there as the next message.
- **`JobLogStrip`** finds the job of the page's URL on its own (`FindJobShownInPlace`) and lies inside its nearest positioned parent, so it never covers anything beside the map or the viewer. It stands at the bottom and takes at most 40 % of that parent, with the same place and height over both. It is a light tint over both: the map or the file is seen through it and stays usable, and clicks go through except on its buttons and on the lines of a failure. The view buttons of the page stay over it, and the message corner above it (`--job-log-strip`). One line has the message, the time left and Abort, which is gray text. The log is always there, without a control that hides it; `CommandLog` is the same component as in `LoadingOverlay`. It shows after 400 ms (`ShowAfter`), so short work shows nothing, and takes the next job at once while it is still there. It fades for 300 ms at the end, and not with reduced motion. It has no spinner and no Matrix rain, and it does not carry `.loading-overlay.show`, the class that tells the scripts that the page is covered: what must not be pressed during the work is disabled by the page.
- **A failure in place** stays until the person closes it, in this tab, also when it came quickly. That is a `Faulted` job ("Failed: " and its last message) or a job that ended normally after `BackgroundJobHandle.ReportFailure(text)`, because one repository of several that refuses a commit does not fail the job. `ReportFailure` changes neither the state nor the outcome. Work that a person aborted has no failure. A failure shows only under the key it was started with.
- **Stacking.** `LoadingOverlay` covers the page region only, below the top bar and right of the sidebar. `--z-loading-overlay` (1200, `app.css`) is above dialogs (`--z-modal` 1055, stacked ones 1074 to 1085) and below toasts and the message corner. Dialogs that are not centered open below the top bar; `--modal-vh` is the height such a dialog may use.
- **Git Changes.** The page starts its jobs with its own `PageJobKey` (`WorkspaceGitChanges.JobHelper.cs`) and its scans with `ScanJobKey`, which no overlay matches. The first load of the page (`StartInitialLoadJob`) is not a job despite its name: it reads the stored projection inline, so no overlay shows.

**A job that outlives its page.** `Dispose()` of a page runs when the user navigates away; the job goes on. If its body then calls a page method that touches something `Dispose` released, that method throws `ObjectDisposedException`, the job body rethrows, and `StartJob` marks the job `Faulted`: everything that was still to do is lost, for example the push of an Update and Push. Page methods that a job calls therefore check `_disposed` first and tolerate that exception (`ReloadWorkspaceDataAfterCancelAsync`). `DebouncedQueryLoader` throws once disposed; `_reloadGate` of the Repositories page is not disposed on purpose, so a reload in flight can still release it.

**Enhanced navigation stays on.** `data-enhance-nav="false"` on a link makes it a full page load, which ends the circuit with every job in it. The Changes link had it once, to hide the Monaco CSS problem (05, "Monaco diff viewer"), and opening Changes silently ended running Repositories jobs. No link has it now.

---

## 5. Workspace parallelism

Many batch operations use `Workspace:MaxParallelOperations` (`WorkspaceOptions.MaxParallelOperations`, default 16).

This controls bounded fanout such as:

```text
repository sync
branch fetch
return-to-default batches
push batches
project refresh
Feature worktree create / remove / rollback Source rows
```

Parallelism is deliberate and bounded.

Sync must always run in parallel, including when repositories are cloned for the first time (a new Workspace, or repositories just added to one). The clone happens inside the same per-repository `SyncRepository` command, so first-time clones fan out like fetches do. A clone must never take the per-repository git write lock (`GitProcessRunner.RepoLocks`): its working directory is the Workspace folder shared by every clone, so locking on it would serialize them one after another. `GitProcessRunner.RunRemoteAsync` therefore runs `GitRemoteOperation.Clone` with `GitLockIntent.Read`. Do not add any other Workspace-wide or process-wide gate around clone.

A cancelled job never gets the per-repository write lock, also when the lock is released in the same moment as the cancellation: `GitProcessRunner` gives it back and the job ends as cancelled, so none of its work runs.

Do not replace it with unrestricted `Task.WhenAll` across arbitrarily large Workspaces.

`WorkspaceGitService.SyncAsync` fans out `SyncRepository` with `SemaphoreSlim(MaxParallelOperations)`, then persists sequentially through one DbContext. It logs the Information line `SyncRepository fan-out settled ... MaxActive ... Stage=fan-out` (Debug lines for dispatch/response and `Sync persist settled`). After the sync, Git Changes is rescanned once: a full sync calls `ScanWorkspaceAsync`, a subset sync calls `ScanRepositoriesAsync` with all ids (`WorkspaceSyncHandler`).

Bulk merge then return uses `ReturnToDefaultUnattendedBatchAsync`: dedupe ids in first-seen order; refresh branches in parallel (a fetch failure is attributed to its repository); one PR refresh; classify each repository from a fresh snapshot; return eligible repositories in parallel on new DI scopes; run `RecomputeAndBroadcastWorkspaceSyncedAsync` once, only if at least one returned (a recompute failure is reported separately and does not undo returns). Unattended policy: delete the remote branch only when there is an upstream, force-delete the local branch, never close PRs. Single-repository callers keep `ReturnToDefaultUnattendedAsync` (abort-all).

### 5A. Sync repository pipeline

`SyncRepositoryCommand.ExecuteAsync` (Worker) per repository:

```text
1 clone            only when the path has no Git metadata and is not the Workspace root
2 suppress         using IGitChangesRefreshSuppressor.BeginExternalRepositoryMutation(repoPath) (section 9A), up to the response
                   AddSafeDirectoryAsync, then EnsureWindowsLongPaths (section 16A)
3 fetch            git fetch origin --prune --tags (skipHooks); failure returns at once: no GitVersion, reads or scan
4 tag pin          checkout of the pinned tag if clonedNow && ApplyRepositoryTagPin
5 overlap          Task.WhenAll of
                     GitVersion (/nofetch; holds the repository write lock)
                     read lane: write the divergence-base file, then the LibGit2Sharp snapshot in Task.Run (no lock)
                     project scan, only if ShouldDiscoverProjects, else null (never [])
6 branch           the GitVersion branch wins, else snapshot.CurrentBranch; a tag checkout reports "-"
7 origin/HEAD      if unresolved: RepairOriginHeadAsync (ls-remote --symref origin HEAD, then git remote set-head origin <branch>), then a fresh snapshot
8 tail             WriteSyncHooksAsync (on a branch or tag) plus commit counts
```

Clone rules: Windows clones run `git clone -c core.longpaths=true` (`GitService.CloneLongPathsOption`), which writes the setting into the new repository's own config before the checkout, so a fresh clone keeps long paths without waiting for `RepositoryConfigurationInitializer`. A failure, or a success without `.git`, returns `NotCloned = true, Success = false` with `FailureKind` and the SSO fields; a folder that holds only `.git` (or nothing) created by the clone is deleted, any other content is left and the message tells the user to move it aside. A missing clone URL returns a NotCloned message. There is never a fabricated success.

Snapshot fallback rules (read lane):

- no `.git` of its own at the path: refs left unread with a Warning, no fallback (never answer for an enclosing repository);
- `LocalGitReadException`: Warning, then the CLI read lane (`IGitRepositoryReader`).

Counts: snapshot counts are used when the final branch equals `CountsBranch`; any other branch uses CLI `ProbeCommitCountsAsync`. The Debug `SyncRepository timings` line names the lane source `[Snapshot|GitCli|None]` and the counts source.

origin/HEAD repair is throttled per repository in memory (`GitService.OriginHeadRepairRetryMs` = 15 min); the attempt is recorded before the remote call and a repair never fails the sync. A remote default switched to an already existing branch is not detected.

Snapshot parity with the CLI reader: branch names are the full names below `refs/heads/` and `refs/remotes/origin/` (the CLI uses `%(refname:strip=2|3)`, never `:short`); comparison refs resolve by full ref name; a branch without an upstream counts the commits on neither `refs/heads/<parent>` nor `refs/remotes/origin/<parent>` (`ParentBranchRefs`, shared with the CLI reader and `InspectWorktree`), and against the default ref only when neither exists; tags are ordered `-creatordate` with ties in ordinal name order; the default ref uses `OriginDefaultRef.Pick` (origin/HEAD, then origin/main, then origin/master); the divergence-base file is `<gitdir>/graymoon-divergence-base` (`GitDirectoryLocator`). Do not parallelize the snapshot internally.

Process budget of a quiet sync: fetch, plus the hooks `rev-parse` (0 once cached, section 16C), plus GitVersion (0 on a cache hit). `GitServiceFewerProcessesTests` pins it; refactors must not add `git.exe` launches.

Only `SyncRepositoryCommand` uses `ILocalGitSnapshotReader`; hook-sync commands, `GetCommitCounts`, branch refresh and Git Changes status still read through the CLI.

### 5B. Bounded parallel per-repository work and what stays sequential

Recipe for fanning out per-repository work:

1. fan out only Worker calls, HTTP calls, or work with its own scope or `IDbContextFactory` context;
2. bound with `SemaphoreSlim(Math.Max(1, MaxParallelOperations))` (Git Changes: `GitChangesOptions.MaxParallelRepositoryOperations`), never a constant;
3. collect results per item and merge them in input order;
4. per-item try/catch, letting `OperationCanceledException` through;
5. persist once afterwards (never `SaveChanges` in a loop, never share an `AppDbContext` across tasks).

Bounded fan-out already in place (besides Sync and the batches above): GitHub Actions latest runs and workflow metadata, `GitHubActionsPushRunWatch` discovery and feed polling, `WorkspaceFileVersionService` (groups per file concurrently, items in a group sequentially), connector repository fetch, Feature rollback Source rows, batch `GetSnapshotsAsync` / `GetRepositoryPathsAsync`, `FetchAfterRejectionsAsync`, `TokenHealthBackgroundService` connector checks.

Must stay sequential:

```text
dependency-level loops                       DependencyUpdateOrchestrator, WorkspacePushService (section 6)
writes through a shared scoped AppDbContext
WorkspaceFeatureReconciler apply phase
Git Changes audits and line-stats passes (each scan is already bounded)
single-reader queues                         WorkspaceGitChangesWriteQueue, WorkerSyncNotificationQueue
sync barrier                                 IWorkerSyncNotificationBarrier (implemented by WorkerSyncNotificationQueue): DependencyUpdateOrchestrator.RunAsync awaits it before reading stored state, so hook syncs already received are applied before a run plans or selects push levels
pending hook syncs shown in the UI           AppBackgroundWorkStateService (singleton, in memory): WorkerSyncNotificationQueue counts an item from Enqueue until the recompute that covers it returned (also on failure), per Workspace and in total. Display only: WorkerStatusBadge (pulsing dot, tooltip), the Repositories header line "Applying N repository updates" (the Worker's line wins; no button is disabled by it), and the remaining count in the barrier wait message (PendingSyncNotificationWait). An item that waited plus applied for more than 2 s is logged as a warning
Worker commands in flight in the UI          WorkerCommandActivity (singleton, in memory): WorkerBridge.SendCommandAsync counts each command from before it is sent until it returns (reply, failure, timeout or cancel), whatever its Worker pool. IsBusy stays true for 1.2 s after the last one ends (HoldTime), and handlers are raised only when IsBusy changes, so a burst of short commands re-renders the badge twice. Display only: the WorkerStatusBadge dot pulses while it is busy
agent requests in Windows                    AgentDecisionDesktopNotifier (hosted singleton): the approval and authorization stores raise Changed inside a write, so a handler only signals a channel of capacity 1; one loop reads what waits and sends one Notify per id not announced. Changes during a read lead to one more read
agent requests that lapse                    AiOperationsControls (per circuit): one TimeProvider timer to the first ExpiresAt of the loaded approvals, merge authorizations and work authorizations raises Changed. Loads can overlap (page, dot, corner cards): only the newest load sets or clears the timer
progress of agent operations on the page     AiOperationsControls (per circuit): one TimeProvider timer, started by the first progress report of an interval, raises ProgressChanged after ProgressInterval (1 s) for all reports of that interval. A rate limit, not a retry; it runs only while an Agents page listens, reads no database and is disposed with the circuit
stale hook snapshot guard                    RepositoryStateFreshness (singleton, in memory): operation and capture evidence, see "Stale hook snapshots" under the hook flow
FeatureRemovalQueue                          fixed at MaxConcurrentRemovals = 4 workers, FIFO
Worker DotnetRestoreCommand                  shared obj/ and NuGet cache
```

`SyncBackgroundService` (the REST per-repository sync request queue behind `SyncEndpoints`, deduplicated per repository and Workspace) runs at most `DefaultMaxConcurrency` = 4 requests at once (`Sync:MaxConcurrency` overrides it) to bound SQLite writers. `SyncRecomputeCoalescer` (singleton, key `"{workspaceId}:{contextId}"`) lets a burst of hook syncs share the recompute that follows their state writes: at most one `WorkspaceStateRecomputeScope.RecomputeAsync` runs per key, a caller that arrives during a run waits for the next run (which starts after its own write), so a burst of N costs two runs and nothing written is left out. `WorkspaceFileVersionService.CheckAndPersistFileVersionStatusAsync` gates the file-version check the same way with a private instance (the recompute above runs that check under the same key, so sharing the singleton would deadlock): checks of one context never overlap, and no caller goes on with a check that read the files or versions before its own writes. Two-lane Update and Push depends on this, because the push lane's and the post-push syncs' checks run while the update is still rewriting and committing the next level.

### 5C. Feature create pipeline

`CreateFeatureAsync` runs entirely inside `TryStartStructural(workspaceId, "create-feature")` on the Repositories overlay:

```text
PreFlight         name validation, duplicate name (case-insensitive), EnsureManagedFeatureStorageRootAsync,
                  CleanupFeatureFolder onlyIfMarked (a still-marked folder fails with FeatureFolderPendingDeletion)
HeadSnapshot      one GetHeadCommits command for all repositories; every HEAD validated and branch collisions
                  checked before any row is written
StoredStateCheck  the snapshot (commit, branch, tag) is compared with the special Workspace's stored state; only the
                  repositories that differ are synchronized (WorkspaceGitService.SyncAsync with their ids), before
                  anything is copied. A failed or overtaken Sync ends Create with WorkspaceStateNotCurrent
ParentPublication a parent branch that is not on origin is published by name (PublishBranchName); the last step before
                  the first row, so every other refusal comes before anything changes on the remote
IntentTransaction Feature Creating + context + one Pending WorkspaceFeatureRepository per repository, one transaction (C1)
RootWorktree      the Workspace-role repository alone and first (D10); its worktree path is the Feature root
SourceWorktrees   only when the root succeeded; SemaphoreSlim(MaxParallelOperations); each row Ready/NeedsRepair
                  saved in its own AppDbContext (FeatureAdmissionService.CompleteRowAsync); Sources live inside the root
SeedProjections   SeedInitialFeatureProjectionsAsync (idempotent), then Feature Ready
EffectiveVersions started, not awaited: FeatureVersionStage.Start arms the finalization barrier again and returns. The
                  stage resolves the effective versions of the new context (EffectiveVersionResolver, own scope): every
                  repository is on its branch point, so this is where the Worker and the registry are asked
CodeGraph         when Create asked for an index: InitializeCodeGraphAsync (the definition switch is not required), then the watch (section 5F).
                  A definition of the Feature that cannot be read is a warning of the result; there is no index and no watch
```

- Worktree paths are built from the persisted `ManagedFeatureStorageRoot` with `WorkerPath.Combine`. Do not call the path resolver inside the intent transaction: it opens a second `AppDbContext`, and a write through that one would wait for the write lease this transaction holds (section 20, "SQLite writer rules").
- Any failure after the intent commit lands in `NeedsRepair`; the failure write uses `CancellationToken.None`, so Abort still persists it. The same transaction makes every row that is not `Ready` `NeedsRepair` (`FailCreatedFeatureAsync`).
- `CreateFeatureWithRepositoriesAsync` (`gm_feature_create` with `repositoryIds`; no page calls it) creates a Feature with chosen repositories and the Workspace-role one. An ID the Workspace does not have is refused before every other step. Every check above reads the chosen repositories only. The result names what became of each repository and the folder of the Feature (`CreateFeatureResult.Repositories`, `RootFolder`). A Source whose worktree fails keeps its row `Pending` with the reason, and the Feature becomes Ready; `gm_feature_add_repositories` tries it again. Its Feature is `CreatingScoped` until the last step. When this creation stops, it takes itself back under its own lock and without a token (`TakeBackCreationAsync`, `WorkspaceFeatureOperations.TakeBack.cs`) and returns `FeatureNotCreated` without a context: "The Feature was not created. Create it under a different name." and the reason. A failure or an Abort after `Ready` was stored keeps the Feature: the result is a success with a `Warning`, and the receipt says `Partial` with the same text.
- Taking back deletes only what holds no work, never with force: no worktree is dirty, unfinished, unreadable or in a merge, and each worktree and each Feature branch is at `BaseCommitSha` (the branch is deleted with that commit as the expected one, also when its worktree is already gone; a detached worktree is removed with it as `expectedHeadSha`). A published parent branch stays on the remote. Otherwise the Feature stays `CreatingScoped` with the reason in `LastError`. It is not selectable and not repairable, blocks only its own name, and can be removed with Remove Feature.
- `FeatureLeftoverCleanupService` (hosted) tries such a leftover again after each pass of the reconciler and at the end of each structural operation of its Workspace, except its own. It reads without a lock and takes the structural lock only when there is something to remove; everything is checked again inside it. The overlay key is empty, so no page shows it. A busy Workspace, an unavailable Worker or a pending removal of the Feature means not now. A later pass keeps the text of the first failure in `LastError`. Every outcome is logged.
- `StoredStateCheck` (`SyncRepositoriesWithStaleStoredStateAsync`) exists because the seed copies stored Workspace state (projects, dependency levels, file statistics, incoming commits) into the Feature. A repository counts as changed when it has no stored commit, another commit, another branch, or another tag than the snapshot; a detached checkout that is not on a tag is compared by commit only. Repositories that agree cost nothing. The Sync of the changed ones never persists dependency levels from its partial graph (it recomputes from the stored edges). After it, the stored commit must equal the snapshot's; otherwise the checkout moved again and Create stops before any row is written.
- `ParentPublication` (`PublishParentBranchesAsync`, `WorkspaceFeatureOperations.ParentPublication.cs`) exists because a pull request of the Feature goes to the parent branch, which must be on the remote (`PullRequestBaseResolver`). Candidates are the repositories with an `origin` whose current branch has no `refs/remotes/origin/<branch>`, and that `RepositoryOperationPolicy` lets be pushed (not on a tag, not read only, not archived). Without a candidate the stage sends no command. A remote-tracking ref counts as published without asking the remote (known limit: `docs/todo/defects/stale-parent-ref-counts-as-published.md`).
  - Phase A sends `PublishBranchName` with `publish: false` to every candidate (`MaxParallelOperations` at once). One `UnpushedCommits` answer stops Create with `ParentHasUnpushedCommits`; one `Failed` or `Moved` answer, or none, with `ParentPublicationFailed`. Nothing is published anywhere then. `AlreadyOnRemote` only stores the missing remote row, so a parent that is on the remote and ahead locally is not refused.
  - Consent (`ParentPublicationConsent`): null stops with `ParentPublicationRequired` and the list; `Reviewed(list)` covers exactly those repositories, branches and commits; `All` covers everything (`gm_feature_create`).
  - Phase B sends `publish: true`. After the first failure no further push starts. The result is `ParentPublicationFailed` and names what was published, what was not, and a push whose answer never came. A push that finds the branch there at that commit (its first attempt may have made it, or somebody else) is reported as "published or already there" (`ParentBranchesFoundOnRemote`). Nothing is taken back on the remote, and the rows of what was published are stored (`CancellationToken.None`), also after an Abort. Every later failure or Abort of the same Create names the published branches too (`ParentPublicationLog.Complete`).
- `PublishBranchName` (Worker) answers with one verdict of `PublishBranchNameVerdicts`. It refuses a branch whose commit is not the expected one (`Moved`). The check fetches with prune; a branch that then has no `refs/remotes/origin/<branch>` is asked for by name (`git ls-remote --heads -- origin refs/heads/<branch>`), because a clone with a narrow fetch refspec never gets that ref. A name that is on the remote at any commit is `AlreadyOnRemote`. Then it counts `rev-list <sha> --not --remotes=origin`; the count runs again before the push, against the local refs and without another fetch. The push is `git push --porcelain --force-with-lease=refs/heads/<branch>: -- origin <sha>:refs/heads/<branch>`: it names the checked commit, and the empty lease lets it only create the branch, so a branch that appeared since is `RemoteChanged` and is not moved. It sets no upstream.
- `GetHeadCommits` (Worker) runs with an internal `SemaphoreSlim` of `DefaultMaxConcurrent` = 8 (a constant, not `MaxParallelOperations`). Per repository it starts one git process for HEAD (`IGitRepositoryReader.GetHeadStateAsync`: commit and branch from one `rev-parse`), a second one (`describe`) only when HEAD is detached, and one `for-each-ref` for the refs: the branch collisions and whether the current branch has a remote-tracking ref (`ReadFeatureStartRefsAsync`). The answer also carries `hasOrigin`, read from the git configuration without a process in the normal case. A git process costs over a second on some machines, so the count per repository is what the stage costs.
- Per worktree (`GitWorktreeService.CreateWorktreeAsync`): `git worktree list --porcelain` pre-check; a path that already hosts another branch is `WorktreePathConflict`, and `BranchOccupied` / `PathExists` (an existing empty folder is allowed) refuse the others. When the path already has an entry on the expected branch (or detached at the base SHA), the state on disk decides (below). Then `EnsureWindowsLongPaths`; `git worktree add --no-checkout -b <name> -- <path> <sha>` or `--no-checkout --detach -- <path> <sha>`, never `--force` for a new path; then `git checkout --progress --force` in the new worktree writes the files; verify list, `VerifyFailed` if not listed.
- Worktree checkout and its heartbeat: `git worktree add` writes the files without any output when it is not on a terminal, so it ran silently under the 60 s default tier and was killed for repositories whose checkout takes longer. The add now only registers the worktree, and the separate `checkout --progress` reports `Updating files: n% (x/y)` throughout. `GitProcessRunner` gives `checkout --progress` the clone tier (`CloneTimeoutSeconds`, no total bound by default, and `CloneIdleTimeoutSeconds` = 180 s without any output), and every progress line streamed to the App restarts `WorkerBridge`'s own inactivity window (`CommandTimeoutSeconds` = 240 s) for the `CreateGitWorktree` command, the same way clone progress does.
- State of an existing entry (`ReadCreateStateAsync`):

  ```text
  finished       it has an index                       idempotent success; a pending-delete marker over the folder is withdrawn
  no folder      missing, or only empty folders        created again, unless it is locked by a person (WorktreeLocked), on a drive that is not
                                                       connected (DriveNotConnected) or a folder nearby still uses the entry (WorktreeMoved)
  unfinished     no index, and git's "initializing"    removed and created again
                 lock, GrayMoon's create record, or
                 no file except .git
  unknown        no index, files, no such trace        WorktreeUnfinished; nothing is deleted, the message says how to keep or drop the files
  disconnected   files without the .git file           DisconnectedFolder
  unreadable     git cannot follow the .git file       WorktreeUnreadable
  ```

  Git writes a worktree's index only when its checkout completes, and leaves no lock while the separate checkout runs, so the Worker keeps a record file (`graymoon-create-unfinished`) in the worktree's git directory for that time. An unfinished worktree is removed only when nobody locked it and every file in it is one the checkout of its commit writes, whole or cut off. A checkout that fails or is cancelled removes its new worktree and the branch the add created (only while it still points at the base commit), and reports `CheckoutFailed`; a branch that was there before the create is checked out as it is and never moved or deleted. A branch that exists without a worktree refuses a new create, and the message advises a rename that keeps it. From the on-disk checks until git returns, create holds a Mutating lease on the worktree path: while a removal or a leftover-folder sweep (`FeatureFolderCleaner`) claims that folder or the Feature root above it the create fails with `PathUnderRemoval`, and a claim that starts during the add waits for it.
- `CreateGitWorktreeCommand` first rewrites the main checkout's hooks (so the new worktree's `post-checkout` is attributed by path), then wraps `git worktree add` in `IWorktreeCreateHookDeferral.BeginCreate(worktreePath)` and `BeginExternalRepositoryMutation(mainPath)`.
- Hook deferral (`WorktreeCreateHookDeferral`): a `Checkout` notify job for a worktree being created is held (one per path, re-created with `FreshWorktree = true`) and re-enqueued once no create has been active for `QuietPeriod` = 500 ms, so held syncs do not occupy main-pool slots the remaining creates need. `HoldWorktreeHookSyncs` (diff pool) sets or releases a named hold that keeps them back past the last create: Create Feature holds from before its first worktree until its version step has ended, so the GitVersion runs of the syncs do not compete with that step. A hold that is never released ends by itself after `MaxHold` = 10 minutes. A fresh-worktree `CheckoutHookSyncCommand` skips the token lookup and network fetch, projects, commit counts and remote branches, but still runs GitVersion; `SyncCommandHandler` skips PR reconciliation for it.
- Finalization barrier (`FeatureFinalizationCoordinator`, App singleton): `Arm(contextId)` before the first worktree of Create, Repair or an addition, disposed when its core returns, which in Create is after the seed, the lifecycle change and the CodeGraph start; the version stage arms it again before Create returns and holds it until the versions are resolved, so the barrier lasts as long as it did when Create waited. A sync notification of a finalizing Feature context is not applied until then (bounded by `MaxBarrierWait` = 15 min, then applied anyway), so the deferred GitVersion lands after the seed and is never overwritten by it. The sync queue sets such notifications aside instead of waiting in its reader ("Hook sync batches"); `SyncCommandHandler.HandleAsync` waits in place. In memory only: a restart drops it, and Repair adds what is missing. `AcquireProjectionAsync(contextId)` serializes every writer of a context's `WorkspaceProjects` / `ProjectDependencies` (the seed of a creation and the project merges), so the unique (context, repository, name) index is never raced.
- Telemetry (Information): App `Feature Create timing` per stage, `Feature Create repository timing` (`GateWaitMs`, `PathMs`, `WorkerRoundTripMs`, `DbMs`, `TotalMs`); Worker `GetHeadCommits timing` (with `SumHeadMs` and `SumCollisionMs`), `CreateGitWorktree timing`, `Git worktree created ... PreListMs LongPathsMs AddMs CheckoutMs VerifyListMs`, `NotifySync completed ... hook=...`. See section 19 for `FeatureOperationLog`.

**The version stage runs after Create.** A Feature is usable when its worktrees exist and its projections are seeded, so Create ends there (the overlay closes, the context is selected) and `FeatureVersionStage` (App singleton) finishes the version work in the background, at most 10 minutes. Three things keep what the wait used to guarantee:

```text
finalization barrier   held by the stage until it has ended: hook syncs of the context stay set aside in the sync
                       queue, so no recompute resolves the same versions beside it
Checkout sync hold     released by the stage, not by Create (HoldWorktreeHookSyncs, key create-feature-{contextId}),
                       so the GitVersion runs of the held syncs still start after the version stage
start check            EffectiveVersionStartCheck waits for the barrier ("Verifying published packages...") and
                       then decides with fresh registry answers: Update, Update and Push, Prepare Workspace and
                       bulk Push never act on a version that is still being calculated
```

After the versions are written, still inside the barrier, the stage recomputes the context's dependency stats (`WorkspaceStateRecomputeScope.RecomputeDependencyStatsAsync`), so the badges compare against the new effective versions without waiting for the held GitVersion syncs. When the stage has ended, in this order: the hold is released, the barrier is disposed, `ContextSynced` is sent once. A Worker or registry that cannot answer is logged and nothing fails; the next recompute or operation start resolves the versions. Until then the version column of the new Feature is empty, as it already is for a repository whose own GitVersion is still pending. A Create that fails before the stage releases the hold itself. A host without the `FeatureVersionStage` service (unit tests of the synchronous order) resolves the versions inside Create as before.

**Adding repositories** (`FeatureAdmissionService.AddRepositoriesAsync`, through `IWorkspaceFeatureOperations` from `gm_feature_add_repositories`; no page calls it yet). `AnswerWithoutLockAsync` first answers what needs no lock: all repositories are members, the Feature is not Ready, an ID is wrong, the Worker is not usable, or the version stage of a new Feature still runs (`Wait`; nothing is held). Then, under the context lock, the same checks run again, the finalization barrier is armed and Git Changes monitoring is paused. Each repository is on its own (`MaxParallelOperations` at once, the Workspace-role one alone and first):

```text
ResolveFeatureBase   only without a row. The candidate parent is the one ParentBranchName of the Ready rows. A refusal
                     stores nothing
Pending row          the intent: base commit, parent branch, destination. The remote branch row of the parent is stored before it
CreateGitWorktree    from the values of the row (CompleteRowAsync, the step that Create and Repair use too). A branch that is no
                     longer at the base commit of the row is refused (BranchNotAtBase, AskUser). The Worker runs one create at a
                     time for each worktree path, so a repeat after a lost reply waits for the first and takes its worktree. While it waits
                     it sends a line every 30 s, so the inactivity window of the command (240 s) does not end
```

When every worktree was tried, `FinishRowsAsync` runs once for those that are there. Repair uses it too:

```text
Project scan         RefreshRepositoryProjects for each new repository and each member, also one on a tag; nothing is stored yet.
                     Repositories at once times files at once stays within MaxParallelOperations
State row            AddMissingStatesAsync, for members and for new repositories whose scan succeeded. With a worktree that this call
                     created for a new repository: branch or tag and commit from the row, counts 0, the version pending, and
                     nothing from the main checkout except HasNewerTag of a pinned tag. With any other worktree every value is
                     unknown and IRepositoryStateReconciler is asked to read it. A row that exists is kept as it is
Store                ApplyProjectsAsync, all scans in one transaction. The members are part of it, because a reference to a package that
                     no repository of the Feature publishes is not stored: the edge from a member to the new repository begins here
Ready                last. The IsInSync flag of the context is written again from its members
Dependency stats     levels and counts, from the database only
```

A failure or an Abort before `Ready` keeps the row `Pending` with the reason, and the same call or Repair tries it again without a parent read. A new repository whose own projects cannot be read stays out alone; a failed store keeps every new repository of the call out (both `ProjectionFailed`, `RetrySameCall`). A member that cannot be read keeps them out too, with `MemberNotReadable`, `AskUser` and a message that names it. In each case no project and no edge of the call is stored. A failure of the dependency stats keeps the members: the recompute is marked as owed (`SyncRecomputeCoalescer.MarkOwed`), the next hook sync batch of the context runs it, and `FeatureAdditionResult.IsRecomputeOwed` says so. A Workspace that does not discover projects skips the scan and the store.

An addition never changes the lifecycle of the Feature, the selected context or the main checkout's stored state. Of a member it changes the projects, the edges and what is computed from them, and nothing of Git.

`ResolveFeatureBase` (Worker) finds the parent branch and the base commit. It creates no local branch and changes no checkout. A repository on a tag or read only is answered with the HEAD of the main checkout, without a fetch. Otherwise it refuses when the Feature branch exists (`Collision`), fetches the one candidate branch, and answers with its tip on `origin` and the count of commits that only the local branch has. A candidate that is only local is published by name with the rules of `PublishBranchName` (`UnpushedCommits`, `PublicationRequired`); in an archived repository, which nobody can push to, the base is its local tip and the answer says that it is not published. One that is nowhere gives the default branch. A failed fetch is `FetchFailed`, and a missing connector token is `NoToken` (next action AskUser). Without an `origin` the base is the tip of the local candidate, `main`, `master` or the checked-out branch; the last one is reported as `CheckedOutBranch`, not as a default branch. The unpushed check trusts the other `refs/remotes/origin/*` refs of the clone, because only one branch is fetched.

Repair (`repair-feature`, from the page and from `gm_feature_repair`) is refused while the Feature is `Creating` or `Removing` or its removal is incomplete, and asks again under the lock. It asks `InspectWorktree` about every `Ready` row, because a folder can have been deleted since, and re-runs worktree create for the `Pending` / `NeedsRepair` rows and the `Ready` rows that are not finished. A finished one is skipped, one that could not be checked is reported as failed and keeps its state. A `Pending` row that fails stays `Pending`, is named in `RepairFeatureResult.StillAdmitting` and does not count: the Feature is Ready when no member failed. The worktrees it made go through `FinishRowsAsync` as in an addition. That step also runs without one when the Feature was `NeedsRepair` or a member has no state row; otherwise Repair reads no projects and writes no state. When it fails, a member that Repair retried becomes `NeedsRepair` and so does the Feature. When only a member that is `Ready` cannot be read, Repair reports it and leaves the lifecycle as it was. From the first retried worktree until the rows are final it pauses Git Changes monitoring of the context, as Create does, and the end of the pause requests the audit (section 9A); a Repair with nothing to retry pauses nothing. Rollback (`rollback-feature`) refuses up front what is not a Feature context, a Feature whose removal is incomplete, a start while another operation holds the lock, and a Feature with a folder that has uncommitted changes or was not finished. A folder whose status cannot be read is not refused there; the Worker's removal guards apply to it. It then removes Sources first and the root last, non-force. A repository whose worktree list cannot be read or whose removal is refused fails, the Feature is kept, and the root is kept when a Source failed or a folder inside it holds work. A branch that could not be deleted is reported and does not fail the roll back. After the rows are deleted it sends `CleanupFeatureFolder` (`onlyIfMarked: false`) for the Feature root, so a folder that still holds non-worktree files (`codegraph.json`, `.codegraph`) is deleted or marked pending deletion and a later Create with the same name is not refused with "folder exists". A cleanup that cannot run does not fail the rollback.

### 5D. Feature removal internals and pending-delete cleanup

App side (`RemoveFeatureAsync`, from `FeatureRemovalQueue`, no lock): pauses the context's Git Changes renewal and audits (section 9A), marks the Feature and live rows `Removing` and saves, then runs `UninitCodeGraph`, removes Source worktrees concurrently (bounded by `MaxParallelOperations`), then the root worktree alone and only when every Source succeeded (D10). Each repository row becomes `Removed` in its own short-lived context right after its worktree is unregistered, so a crash can resume. A removal that stops marks the Feature `NeedsRepair` and puts the rows it did not remove back to their earlier state, or to `NeedsRepair` when that state or the end of the Worker command is not known (`StoreStoppedRemovalAsync`); an App stop leaves them `Removing`. Local branches are deleted afterwards (`-D` only when authorized) and, when requested, remote branches with a lease (`expectedSha`).

Re-check when the queued removal runs: "discard uncommitted" applies only to a repository the analyzed plan showed with uncommitted, staged or conflicted work (`RemovePlanShowedUncommittedWork`) and could discard. That consent is bound to what was reviewed: the App sends the reviewed HEAD and the working tree fingerprint, and the Worker refuses with `ChangedSinceReview` when either differs. The fingerprint is a SHA-256 over `git status` plus the length and write time of the files that differ; it reads no content and no ignored file, so a change that keeps both, a file marked assume-unchanged or skip-worktree and an unreadable folder are not seen. Every other repository is removed without `--force`, and git itself is the re-check: `git worktree remove` refuses a worktree with modified or untracked files, and the Worker reports that as `failureKind` = `UncommittedChanges`. Such a repository is skipped with "changed since the check, run Remove again."; its row stays `Removing` with that error, the other repositories proceed, the root worktree is kept and the Feature becomes `NeedsRepair`. The removal sends no `InspectWorktree` of its own (it was about ten git processes per repository to read one flag).

Before the root worktree is removed the App looks at the folders of the other repositories inside it (`FindFolderThatKeepsTheRootAsync`), because deleting the root deletes what is in it: a folder with content of unknown origin, a folder that is a worktree again, and a folder that cannot be checked each keep the root. When the answer to a removal is lost, the App asks what is left (nothing, a worktree, unknown content, not known) before it records anything.

Shutdown and restart: the queue is in memory. A removal cut short by shutdown marks its Feature `NeedsRepair` ("Interrupted while removing") before the worker exits (own 5 s token), and removals still waiting are dropped with a Warning (their Features are unchanged). At startup, before the workers run, `RecoverInterruptedRemovalsAsync` marks every Feature still in `Removing` the same way, so recovery does not wait for a Worker connect. Repository rows keep their state, so Remove can be run again and continues.

Worker side (`RemoveGitWorktree` -> `GitWorktreeService.RemoveWorktreeAsync`):

```text
AcquireExclusiveAsync([worktree path])           section 2A; the Worker's own handles never block the delete
guards (below)                                   refuse before anything changes
git worktree unlock                              only when unlock was authorized; locked again when the worktree stays
reviewed commit and fingerprint                  forced removal only, directly before git's delete
git worktree remove [--force]                    --force only when discard was authorized; without it, -c status.showUntrackedFiles=normal
worktree list re-check                           only after a non-zero exit (git can fail after it unregistered the worktree);
                                                 GitFailed when still registered. Exit 0 is trusted and not listed again
residue delete                                   only when ValidateResidueRemovalGuards passes (featureStorageRoot and featureRootPath
                                                 set, beneath the root, never a .git); clears read-only, deletes reparse points
                                                 without following; every entry once, then what is left together
                                                 after 200/400/800/1600/3200 ms, within a 15 s budget
report residueRemaining / residueFileCount / residueSampleFiles; remove an empty Feature root
```

The guards cover what `git worktree remove` does not protect: a detached HEAD whose commit is on no branch or tag (`UnpreservedCommits`), an unfinished merge, rebase, cherry-pick, revert or bisect without `--force` (`OperationInProgress`), another repository inside the folder (`NestedRepository`), a folder that lost its `.git` file (`DisconnectedFolder`), a `.git` file that does not lead to the repository (`WorktreeUnreadable`), a missing folder on a drive that is not connected (`DriveNotConnected`) or moved nearby (`WorktreeMoved`), and, for the root worktree, the repository folders inside it that hold work. The messages name the step to take (`git worktree repair`, `git worktree remove`, `git cherry-pick --quit`), never `git worktree prune`.

Limits of a worktree whose folder is gone:

- What was staged in it is in git's entry for the worktree and goes when the entry is removed or written again (Remove Feature, Roll back, Repair, Create).
- The missing drive check looks at the root of the path only. On Linux that is `/`, so a drive or share that is not mounted looks like a deleted folder.
- This is git's behavior: `fetch`, `pull`, `merge` and `commit`, which the Worker runs, can start git's automatic cleanup, and the cleanup prunes entries of missing worktrees that are older than `gc.worktreePruneExpire` (3 months by default), unless they are locked. The Worker does not turn it off.

Pending-delete cleanup (`FeatureFolderCleaner.CleanupAsync`, Worker commands `CleanupFeatureFolder` and `SweepPendingFeatureFolders`):

- The unit is the whole Feature root `{ManagedFeatureStorageRoot}\<Feature>`.
- Path guards: both paths absolute, the storage root a GrayMoon `features` folder (not a drive root), the Feature folder beneath it. Tree guards: no reparse point at the storage root or Feature folder, no `.git` directory, no `.git` file that Git still knows. Never enters a reparse point. A folder or file is deleted only when it is in a worktree this removal unregistered (`removedWorktreePaths`), under a pending-delete marker, or one of GrayMoon's own entries at the top (`.codegraph`, `codegraph.json`, `.graymoon` and the marker). Anything else keeps the Feature folder: `UnknownFiles` for a file at the top, `DisconnectedFolder` for a folder.
- Outcomes `Removed | PendingDeletion | Refused | NotMarked` (`checkOnly` answers `Removed` or `Present` and changes nothing). The marker `GRAYMOON-PENDING-DELETE.md` (`PendingDeleteMarker`) is written before the first file is deleted and deleted last, so a cancel or a crash leaves the rest recorded; when files remain in use copies go into the leftover repository folders and the answer is `PendingDeletion`. No marker is written without an exclusive claim on the folder. Create withdraws a marker over a folder that is a finished worktree again.
- The sweep walks grouping folders at most `MaxFeatureNameDepth` = 8 levels (Feature names may contain `/`), deletes only folders whose marker names that same folder, and excludes Features still in the database. Empty parents are removed up to, never including, the storage root.
- Legacy drive-root storage paths (`WorkerPath.IsLegacyWindowsDriveRootGraymoonPath`) are never marked or swept.

- The sweep also requires the marker's `workspace` (when recorded) to equal the sweeping Workspace and its `feature` (when recorded) to equal the folder's path below the root, and re-runs the tree guards after the Worker releases its own handles, immediately before deleting.

App `FeatureFolderCleanupService`: sweeps on Worker `Online` and on Workspace open (`RequestSweep`), at most once per Workspace per `MinInterval` = 15 min, skipped while `IsWorkspaceStructurallyBusy` or while `IWorkerBridge.GetUnavailableReason()` is set. Never throws.

Retry timer: there is no always-on timer. `ArmRetry(workspaceId)` starts a per-Workspace loop (one at most) that sweeps every `RetryInterval` = 30 min, ignoring the 15 min throttle. It is armed by `FeatureRemovalQueue` when a removal finishes with `RemoveFeaturePendingDeletionFolder` set, and by any sweep (Worker connect, Workspace open) that reports `StillPending > 0`, which also re-arms it after a restart. Each sweep returns a `SweepState`: `Clean` (ran, nothing pending) and `NotApplicable` (no storage root) stop the loop; `StillPending`, `Failed` and `Skipped` (busy, Worker unavailable, throttled) keep it running. `StopAsync` cancels every loop. The loops are in memory only.

### 5E. Feature reconciliation

`WorkspaceFeatureReconciler` (hosted) runs on every Worker `Online` transition, at most once per 60 s, single-flight, with at most 4 concurrent Worker calls. It never deletes worktrees and takes no lock; Workspaces that are structurally busy are skipped. A Feature whose removal is still held by `FeatureRemovalQueue` (`IFeatureRemovalQueue.IsPending`) is skipped too, both for the stuck-state check and for row reconciliation, because a queued removal takes no structural lock.

```text
Feature stuck Creating / Removing                          -> NeedsRepair ("Interrupted while creating" / "Interrupted while removing")
Ready row not registered, or marked prunable or locked,
  and InspectWorktree says it is not ready                 -> row and Feature NeedsRepair, with the reason
NeedsRepair row registered at its path and
  InspectWorktree says it is finished                      -> row Ready
Pending row                                                -> left alone, except in a Feature stuck in Creating: NeedsRepair
Feature in CreatingScoped                                  -> left alone; FeatureLeftoverCleanupService removes it (section 5C)
untracked worktree under the managed storage root          -> owning Feature NeedsRepair, else a Warning log (never adopted)
```

A `NeedsRepair` row without a state row is left to Repair, which reads the repository before it is a member. Only a finished worktree is ready (`WorktreeReadiness`): git keeps the entry of one whose create was cut off and of one whose folder was deleted. With git older than 2.31, which does not mark missing folders, every `Ready` row is inspected. An error recorded by an operation is not replaced, a row whose state changed meanwhile is left alone, the Feature is saved only if it did not change, and a Workspace that fails does not stop the others. It does not check the branch, so a drifted branch stays Ready. Any Worker failure (`ListGitWorktrees`, `InspectWorktree`) leaves the rows alone. It logs `Feature Reconcile finished` with the counts.

### 5F. CodeGraph background build

Optional (`FeatureCodeGraphService`). `"codegraph": true` in the Workspace definition is the workspace-wide switch for maintaining `codegraph.json`, and for Repair. The managed `.gitignore` section lists `/.codegraph/` whatever the switch says. Create follows the New Feature checkbox instead.

- At the end of Create Feature, only when the dialog asked for an index, `InitCodeGraph` makes the Worker's `CodeGraphCli` start `codegraph init -v` in the Feature root in the background (its own full build; up to 1 h). The build outlives the App's command timeout. The same init runs at the end of Repair Feature only when the switch is on. Before it, `codegraph.json` is written in the Feature root, and only there.
- The operation then watches it with repeated `WatchCodeGraphInit` calls, each following the build for at most 60 s (`CodeGraphCli.WatchWait`) and replaying the buffered output from a line offset into the overlay terminal. The watch runs inside `IWorkspaceLockedOperation.RunBackgroundableAsync`, so the overlay shows Background instead of Abort; Background stops only the watch, the build continues and the operation (and its structural lock) completes. Create watches only when it asked for the index, and that watch does not require the switch. `gm_feature_create` passes `watchCodeGraphBuild: false`, so its operation ends when the Feature is ready.
- At the start of Remove / Roll back Feature, before any worktree goes, `UninitCodeGraph` always runs: it stops a running build and the CodeGraph processes named in the `.codegraph` pid files `daemon.pid`, `writer.pid`, `rebuild.pid` and `codegraph.lock` (only while still a `node` process started before its pid file), runs `codegraph uninit`, and deletes `.codegraph` when that fails. Both delete the whole folder, so afterwards the Worker puts back the files of `.codegraph` that Git tracks there (`CodeGraphCli.RestoreTrackedIndexFilesAsync`: `git ls-files -- .codegraph`, then `git checkout -- .codegraph`; a Workspace repository can have `.codegraph/.gitignore` committed). The checkout is then as Git has it, and the re-check before the root worktree is removed does not find a repository that "changed since the check". When the files cannot be put back the outcome is still `Removed`, with a message the App logs as a warning. A Feature with no index returns `NotInitialized`.
- Every CodeGraph failure is logged and never fails the Feature operation. When `graymoon.json` of the Feature is there and cannot be read, `InitializeAsync` answers `DefinitionUnreadable`: neither `InitCodeGraph` nor the watch is sent, the Feature stays Ready, and the reason is `CreateFeatureResult.Warning` or `RepairFeatureResult.Warning`. When a later step of Create fails, its text has this reason too.

---

## 6. Dependency-ordered operations

Some operations cannot simply fan out across all repositories.

Synchronized push and dependency update work by dependency level.

Pattern:

```mermaid
flowchart TB
  L1["Level 1 in parallel"]
  W1["Wait for completion / package publication"]
  L2["Level 2 in parallel"]
  W2["Wait"]
  Ln["Level N ..."]
  L1 --> W1 --> L2 --> W2 --> Ln
```

Dependency ordering is a business rule, not a performance detail.

**Two-lane Update and Push: when the push lane stops.** `UpdateAndPushOrchestrator` runs the update lane on the caller's scope and the push lane on a task of its own, joined by a channel of finished levels. The push lane stops on a failed repository push, a level error (package-wait timeout, no registry, restore exception) or an exception. The update lane checks this at every level hand-off: once the lane task has ended or a level error was reported, the level just committed is not handed over and the update stops there, at a level boundary, instead of committing the remaining levels. Nothing is rolled back. The push result (`BuildPushResult`) then carries one message on the failed level: the reason, the levels that are committed locally but not pushed, and the level the update stopped after. A push-lane exception becomes that failed result (level = the last level the lane took) and is no longer rethrown after the update; cancellation still propagates. The update result of a deliberately stopped run is successful with no synced repositories, so the closing message is the push failure.

**Package wait: a failed probe is "not yet".** In `WorkspacePushService.PushLevelAsync` a registry lookup (or registry matching) that fails in transit - `HttpRequestException`, `IOException`, `SocketException`, `TimeoutException`, or a request cancelled while the wait's own token is still live - is recorded as an observation and asked again on the next poll. It does not fail the level. Only the deadline does, and then the timeout message ends with "Last registry error: <connector>: <message>". Cancellation by the user and non-transport exceptions behave as before.

**Restore after a pushed level reports its outcome.** The App reads the `DotnetRestore` response (`PackageRestoreOutcome`). `success: false`, or a command that failed in transit, is a warning "Package restore failed for <repo>: <reason>": it is logged, written to the job terminal and reported on the repository, and the level still completes so the next level starts. An exception thrown by the restore call still fails the level. `WorkspaceGitService.RestoreDependenciesAsync` (Update path and the manual restore actions) returns the outcome per repository and shows failures as progress text. `OperationResult` has no warning channel, so a run whose only problem is a failed restore ends as "Push finished, but package restore failed in N repositories." rather than as a clean success.

---

## 7. Hook-driven synchronization

GrayMoon installs Git hooks into managed repositories.

Hooks report local Git events even when changes were initiated outside GrayMoon.

End-to-end:

```mermaid
sequenceDiagram
  participant Dev as IDE / CLI
  participant Hook as Git hook
  participant Listen as HookListenerHostedService
  participant Worker as Worker notify job
  participant App as SyncCommandHandler
  participant Writer as WorkspaceRepositoryStateWriter
  participant Hub as WorkspaceSyncHub
  participant Browser as Browser circuit

  Dev->>Hook: commit / checkout / merge / push / ref change
  Hook->>Listen: HTTP POST loopback
  Listen->>Worker: notify job
  Worker->>App: SignalR SyncCommand
  App->>Writer: partial persist
  Writer->>Hub: broadcast
  Hub->>Browser: reload persisted state
```

Hook notification failure must not break the Git operation that triggered the hook: the script posts with `curl -s --connect-timeout 1 --max-time 2 ... || true`. The payload is `repositoryId`, `workspaceId`, `repositoryPath`.

On the Worker such a post becomes an `INotifyJob` (repository, Workspace, path and `NotifyHookKind`; no request id). `HookSyncDispatcher` routes it by hook kind, and the result goes to the App as `SyncCommand`.

Hook scripts are context-agnostic and never embed capabilities. Hook-driven Worker commands resolve the Workspace profile through `IWorkspaceCapabilityProvider`: a per-Workspace cache warmed by inbound App commands, then `GET /workspaces/{workspaceId}/capabilities` with the Worker secret, else full enrichment (that fallback is never cached and hook sync never fails for it). A profile save does not invalidate the cache; the next App command re-warms it.

GrayMoon's own commits and pulls run with `skipHooks` (`-c core.hooksPath=` empty), so they bypass team pre-commit hooks deliberately.

Remove Feature and Feature rollback send `skipHooks` on `DeleteBranch` (local `git branch -d` / `-D` and the remote lease push). Those deletes run in the main checkouts and the App removes the persisted branch rows itself; with hooks on, every delete queued a sync notification for a checkout it had not changed. A branch delete from Switch Branch still runs with hooks. The fetch that precedes a lease delete is not covered by `skipHooks`.

### Hook removal and detaching repositories

`GitSyncHooks` (Worker) is the single owner of the sync hooks: marker text, the five hook names, the scripts, install (`InstallAsync`) and removal. `HookRepositoryPathPolicy` reads the marker and names from it. Install and removal of one hooks folder take the same per-folder gate.

Removal for one repository (`ResolveRemovalTargetAsync`, then `Remove`):

```text
1  folder missing -> NotFound; no .git -> NotARepository            (both successes)
2  git rev-parse --git-common-dir --git-path hooks, never cached     failure -> Failed (GitFailed)
3  candidate folders: <common>/hooks, plus the resolved hooks folder when it is inside the common directory
   (hooks written before core.hooksPath was set are still in the first); never a folder outside the common directory
4  per hook name: not GrayMoon's (no marker) -> left alone; GrayMoon's -> deleted, then the newest
   <name>.replaced-by-graymoon[-yyyyMMddHHmmss] is renamed back and older ones are reported
5  verify no GrayMoon hook is left; drop the hooks location cache entry
```

The App never asks for hook removal alone. `WorkspaceRepositoryDetacher` (App) sends one `DetachRepositories` (main pool) for the repositories that leave a Workspace, and every path that deletes a Workspace link row calls it first (05, "Deleting a Workspace"). The Worker does it in one command so nothing can start watching a folder again in between:

```text
1  resolve each repository path (WorkerRepositoryPaths.Resolve) and ask git where its hooks are   (before the claim)
2  paths = those folders, plus, when workspaceRemoved, every folder IGitChangesMonitoring reports for the Workspace
3  IRepositoryAccess.AcquireExclusiveAsync(paths): file watchers on or under them are released (and the status
   tracker, snapshot cache and registry pruned), the Worker's own readers are cancelled, writers get the grace period;
   while the claim is held Acquire and Touch answer UnderRemoval
4  inside the claim: a folder still watched -> Failed (WorkerBusy); otherwise remove the hooks (file work only)
5  lift the claim; when workspaceRemoved and nothing failed, drop the Workspace's capability cache entry
```

The claim is the mechanism Remove Feature uses; here it deletes nothing. A repository that fails does not stop the others, so a retry finishes the job. `IGitChangesMonitoring.GetMonitored(workspaceId)` (implemented by `GitRepositoryWatcherManager` with `GitChangesRepositoryRegistry`) is the answer to "which folders does the Worker watch, for which Workspace"; the read-only command `GetGitChangesMonitoring` exposes it. On the App side the detacher pauses Git Changes monitoring for every context of the Workspace (`IWorkspaceGitChangesMonitoringPause`) from before the command until the caller's row delete has run, so `GitChangesWatcherKeeper` cannot renew a watcher that was just released; on failure the pause is lifted and the next tick puts the watchers back. A Workspace repository's watcher is recursive from the Workspace folder and stays when one Source leaves; it does not keep that Source's folder locked (`DetachRepositoriesCommandTests`).

A hook of a Workspace that no longer exists is dropped before any work: `IWorkspaceCapabilityProvider.IsWorkspaceGoneAsync` is true only for an HTTP 404 from `GET /workspaces/{id}/capabilities` (never for an unreachable App, a 401 or a 5xx, and never cached), and `HookSyncDispatcher` then logs one Information line and runs no git, GitVersion or project scan. The hook file stays: the Worker deletes a hook only as part of an operation the user started.

### Hook sync batches

`WorkerSyncNotificationQueue` has one reader and applies notifications in arrival order. A notification is handled in two steps (`ISyncNotificationHandler`, implemented by `SyncCommandHandler`):

```text
ApplyAsync      per notification, in a scope of its own: attribute the path to a context, ask the observer
                whether to go on (a Feature that is still being created is not ready), drop the groups a later
                operation superseded, write the repository's state, tags and remote branch prune, the context
                "in sync" flag, RepositoryError, the definition drift check
CompleteAsync   once per batch: WorkspaceStateRecomputeScope.RecomputeAsync (effective versions, the file-version
                check, dependency stats) when a state write of the batch changed something it reads, then
                ContextRepositorySynced per repository and ContextSynced once (plus RepositorySynced /
                WorkspaceSynced for the special Workspace)
```

**When the recompute runs.** Each state write reports the groups it changed (`RepositoryStateWriteResult.Changed`, carried as `AppliedSync.Changed`). The recompute reads the checked-out identity (branch, tag, commit, sync status), the GitVersion result and the projects with their edges (`WorkspaceStateRecomputeScope.RecomputeInputs`); it reads neither commit counts, nor the upstream flag, nor branch and tag lists. `CompleteAsync` therefore runs it when a notification of the batch changed one of the three inputs, when a write did not say what it changed, when a recompute of that context is owed (`SyncRecomputeCoalescer.MarkOwed`: the previous one threw, or one of its parts failed and `RecomputeAsync` returned false), or when the Workspace profile is another one than at the last completion of that context (`SyncRecomputeCoalescer.ObserveProfile`: type, versioning mode and CI provider decide what is derived, and a profile change writes no repository state). What the coalescer, `RepositoryStateFreshness` and `RepositoryStateDriftMonitor` remember per context is dropped when a Feature is finished and when a Workspace is removed. A notification that confirmed the stored state, or changed counts, upstream or branch lists only, is stored and announced without a recompute. A project scan is compared with the stored rows and edges (`WorkspaceProjectRepository.ReadProjectFingerprintAsync`), so a scan that found the same projects is not a change. The broadcasts are sent in every case. When it runs, the recompute is the full one for the context; it is also the reference: after any sequence of notifications, running it changes nothing (`ScopedRecomputeTests`). One consequence: a recompute no longer happens to re-ask the package registry on every Git event; an effective version that waits for a publication is resolved by the next change of its inputs and at every operation start, as before.

A batch is the run of consecutive notifications of one (Workspace, context) whose state is stored. It is completed when the channel is empty, when a notification of another context is about to be stored, at `MaxBatchSize` = 64 notifications, and it is released without a recompute on stop. There is no timer. The recompute is a full rebuild from the stored rows, so one run after N state writes gives the same result as N runs.

Rules the queue keeps:

- A notification stays pending for `IWorkerSyncNotificationBarrier` and the UI count until the completion that covers it has returned or thrown. A notification that wrote nothing (unknown repository or path, superseded, failed before its state write) is released at once.
- The reader never waits for a Feature. While a Feature is being created or repaired (`FeatureFinalizationCoordinator`), `ApplyAsync` hands the wait to its observer (`ISyncApplyObserver.ContextResolvedAsync`, parameter `finalization`). The queue sets the notification aside and goes on with the other contexts; it stays pending. Every later notification of that context is set aside behind it, also when the Feature has finished meanwhile, so arrival order is kept. When the Feature has finished, an entry in the channel makes the reader apply them in order; a Feature that is being repaired again by then takes them back. When the wait ran out (15 minutes) they are applied anyway. On stop they are released. `HandleAsync` (one notification on its own) waits in place. The time a notification was set aside does not count for the `Slow sync notification` warning.
- Each notification is released exactly once. One failing notification does not cancel the batch, and one whose state write succeeded before it failed is still recomputed.
- Refs-only notifications (branch lists only) never cause a recompute; a batch of only those still broadcasts.
- The broadcasts are sent also when the recompute throws: the state rows changed and the grid has no other trigger.
- Only shutdown ends the reader. Any other `OperationCanceledException` (the hook's file check joined a check a user job started, and that job was aborted) is a failed item or a failed completion, logged, and the reader goes on.

`SyncCommandHandler.HandleAsync` is "apply, then complete" for one notification; tests and direct callers use it.

### Stale hook snapshots

`WorkerSyncNotificationQueue` is serial, so a burst of hooks can hold a snapshot while earlier notifications are applied and recomputed. `RepositoryStateFreshness` (singleton, in memory) decides from two kinds of evidence what of a waiting snapshot may still be applied (`Evaluate`, which returns a verdict: the snapshot to apply, the superseded groups, the ambiguous groups, or "duplicate").

**Operations.** The App compares two readings of its own monotonic clock (`RepositoryStateFreshness.Now`):

- the queue stamps each notification when it arrives (`Enqueue`);
- Pull (`WorkspaceCommitSyncHandler`), Sync (`WorkspaceGitService.SyncAsync`, the fan-out start), the single-repository version refresh, Return to Default (`ReturnToDefaultDirectAsync`, also the batch after Merge), Switch branch and tag checkout, New Branch and Create Branches pass the time read before their Worker command was sent as `RepositoryStateWriteOptions.OperationStartedAt`. After the write, `WorkspaceRepositoryStateWriter` records that time per context, repository and probed group.

A notification that arrived before such an operation began was captured before the operation read the checkout, so `SyncCommandHandler` removes the groups the operation wrote. A superseded identity takes version, commit counts, upstream and projects with it, because they describe the checkout; branch lists are judged on their own. When nothing is left the notification is dropped: no write, no recompute, no broadcast, one Information log line. A notification that arrived after the operation began is not superseded by it.

**Captures.** Arrival order is not capture order: a snapshot read first can be delivered last. The Worker therefore stamps every snapshot its state probe returns (`RepositoryStateProbe.CaptureAsync`) and every branch-lists snapshot of the `reference-transaction` hook with its process id (`CaptureSession`, a new one per Worker start) and a counter read before the first and after the last read (`CaptureStart`, `CaptureEnd`; `RepositoryStateCaptureClock`). After a write, `WorkspaceRepositoryStateWriter` records the capture of the applied snapshot per group (`RecordApplied`). For the next snapshot of the same session:

```text
its capture ended before the stored capture began   older: the group is left out (dropped whole when nothing is left)
the same capture                                     duplicate: nothing is applied again, nothing is announced
its capture began after the stored capture ended     newer: applied
the two captures overlap                             the order is not known: applied, and the repository is read again
another session, or no capture stamps                not comparable: ordered by arrival, as an operation result is
```

Post-operation snapshots the Worker builds without the probe (after a push or an undo) carry no stamps and are ordered by arrival.

**Shared refs.** Branch lists and tags belong to the repository: the main checkout and every Feature worktree of a Workspace write the same `RepositoryBranches` rows. Their evidence is therefore kept per Workspace and repository, not per context, so a list read through one worktree is not replaced by an older list read through another. What a worktree has checked out stays per context.

**Reading again.** `IRepositoryStateReconciler` (`RepositoryStateReconciler`, a hosted service with a bounded, keyed queue) runs one single-repository refresh (`WorkspaceGitService.SyncSingleRepositoryAsync`) per requested context and repository, one at a time, each in its own scope. It is asked when two captures overlapped, and for a repository of a Feature that got a state row with unknown values (`FinishRowsAsync`). A read whose turn comes while the context is being changed (a structural operation, an operation of the context, a removal, or a Feature that is being finished) is set aside, because the refresh takes no lock, and is made when that has ended: the periodic audit compares the commit and the branch only and would not find a stale version or commit count. Nothing polls; the end is told by `IWorkspaceOperationRunner.Changed` (operations, and the reservation of a removal) and `FeatureFinalizationCoordinator.Finalized`. A repository that already waits is not queued again; a failed read is logged and left to the next event and the periodic audit.

**Deleted contexts.** A notification whose path belongs to no context (the Feature was removed while it waited) is skipped by the attributor; the writer returns "not applied" for a context or link that no longer exists and creates no row; a Feature that is finished forgets its evidence (`ForgetContext`).

**What a write changed.** `WorkspaceRepositoryStateWriter.ApplyAsync` and `ApplyBatchAsync` return, per repository, the groups the snapshot probed and the groups whose stored values changed (`RepositoryStateWriteResult`; a probed project scan always counts as changed). A notification that only confirmed the stored state reports no change; `AppliedSync.Changed` carries that to the completion of the context.

Limits: the record is in memory (the queue does not survive a restart either); operations that do not pass `OperationStartedAt` are not protected; a snapshot the Worker captured before a pull but delivered after the pull began is still applied.

### A lost hook: the drift check

A Git hook is not a journal. The Worker sends a hook sync only while it is connected (`Hub not connected, cannot send ...` is logged and the notification is gone), the App does not keep notifications across a restart, and a hook script can fail. Before the drift check, the stored commit and branch of that checkout then stayed behind until the next Sync.

`RepositoryStateDriftMonitor` (singleton) closes that without a new scan. Every Git Changes status snapshot already carries the commit and the branch that are checked out. `GitChangesSnapshotPushHandler` reports each snapshot that is not older than the stored one to the monitor, also a duplicate version, which is what the periodic audit of an unchanged repository returns. The monitor then:

```text
same checkout as last verified (within 10 min)        nothing: the common case, every file edit sends a snapshot
otherwise                                             remember the latest observation, compare after Grace (30 s)
after Grace, Workspace or context under an operation  wait another Grace: the operation reports its own result
after Grace, stored commit and branch agree           verified
after Grace, a known stored value differs             IRepositoryStateReconciler.Request: one RefreshRepositoryVersion
                                                      of that repository in that context; the same observation asks
                                                      again only after RetryAfter (10 min)
```

A value that is not known on either side (an unborn branch, a commit that was never stored, the branch placeholder of a detached HEAD) is not a difference. The grace period exists because a status scan is normally faster than the hook that reports the same change. The monitor writes nothing; the read it asks for is the single-repository refresh, whose result is ordered like any operation's.

Recovery window for a missed commit, checkout, merge or reset in a Workspace somebody has open: the audit interval (`WatcherAuditIntervalMinutes`, 5 minutes) plus the audit's run time plus 30 seconds, with no further event needed; less when the change also raised a watcher event, which it normally does. A Workspace nobody has open is audited when it is opened. After a Worker reconnect or restart the audit runs at once (`WorkerOnline`, `WorkerRestarted`), so events lost while it was away are found then. Not covered: a branch or tag created or deleted without a HEAD move whose `reference-transaction` hook was lost, and remote state; the next ref event, a fetch or a Sync repairs those.

### Context attribution

Feature worktrees share the hooks directory of the main checkout, so the hook script also sends `repositoryPath` (`git rev-parse --show-toplevel`). `WorkspaceHookContextAttributor` matches that path against the special Workspace checkout and the Feature worktree paths:

```text
matches the Workspace checkout   -> special Workspace context
matches one Feature worktree     -> that Feature context
unknown or ambiguous path        -> notification skipped (never defaulted to the Workspace)
no path                          -> special Workspace context
```

`CreateGitWorktree` rewrites the hooks of the main checkout before `git worktree add`, so the `post-checkout` hook fired by the new worktree is attributed correctly.

### 7A. Hook install policy

`GitService.WriteSyncHooksAsync` (Sync tail, `CreateGitWorktree`) never throws; failures are Warnings.

- The folder is resolved with one `git rev-parse --git-common-dir --git-path hooks` (honours `core.hooksPath`; for a linked worktree it is the common Git directory's `hooks`), cached by `GitHooksLocationCache` (section 16C).
- If `core.hooksPath` resolves outside the common Git directory (husky, lefthook, a shared folder), nothing is written and one Warning is logged per Sync. Only the read of the setting's text for that Warning is in-process (`LibGit2SharpConfigReader`).
- A GrayMoon hook is recognised by its first comment line after the shebang (`# Created by GrayMoon.Agent`). It is rewritten only when the content other than that marker line differs.
- A foreign hook is renamed to `<hook>.replaced-by-graymoon` (a UTC-timestamped suffix when that name is taken) and a Warning is logged; the renamed hook no longer runs. If the rename fails, the foreign hook is left and that hook is skipped. A directory at the hook path is skipped.
- Hooks are never removed when a repository leaves a Workspace.

---

## 8. Hook types

Installed hooks and their listener routes:

```text
post-commit            /hook/commit
post-checkout          /hook/checkout   branch checkouts only ($3 = 1)
post-merge             /hook/merge
pre-push               /hook/push
reference-transaction  /hook/refs       git 2.28+; filtered in the script to created or deleted refs/heads/* and refs/remotes/* (not */HEAD)
```

Different hooks may gather different state.

For example, pre-push is intentionally not a general-purpose fetch operation.

`reference-transaction` reports a branch made or deleted outside GrayMoon: `RefsHookSyncCommand` debounces per repository (`RepositoryPassCoalescer`, 250 ms) and sends a branch-lists-only snapshot (`RepositoryStateSnapshot.IsBranchRefsOnly`). `SyncCommandHandler` applies it without deriving sync status, reconciling pull requests or recomputing dependencies, and without touching tags or the checked-out state.

The listener queues a job only for a request that passes its checks (JSON content type, 64 KB body cap, a `repositoryPath` GrayMoon manages; 02 section 11). A rejected request gets 400 or 413 and no job; the hook scripts ignore the status, so the Git command is never affected.

Notify jobs (`NotifySyncJob`) run on the Worker main pool, after any command that is queued there. `Checkout` jobs for worktrees being created are deferred (section 5C).

The state writer's partial/probed-group semantics are therefore essential.

---

## 9. Git Changes watcher architecture

Git Changes uses filesystem watchers on the Worker.

Important components include:

```mermaid
flowchart LR
  Watch["GitRepositoryWatcher"] --> Mgr["GitRepositoryWatcherManager"]
  Mgr --> Reg["GitChangesRepositoryRegistry"]
  Watch -->|"dirty"| Coord["GitStatusRefreshCoordinator"]
  Coord --> Cache["GitChangesSnapshotCache"]
  Cache --> Pub["GitChangesSnapshotPublisher"]
  Pub -->|"SignalR"| Queue["WorkspaceGitChangesWriteQueue"]
  Queue --> Handler["GitChangesSnapshotPushHandler"]
```

### Watcher lifecycle

A `GetGitChangeStatus` request acquires a lease on a repository path; `GitRepositoryWatcherManager.Touch` renews the watcher without a lease or a git scan. Both create the entry when it is missing. An entry has a deadline (`ExpiresAt`, idle grace `WatcherIdleGraceMinutes`, default 10) that every `Acquire`, `Touch` and release of the last lease pushes out. One sweeper (every 30 s) removes entries that hold no lease and are past their deadline, and prunes the matching tracker, snapshot cache and registry entries. Create, renew, release and expiry run under one lock, so an expiry and a renewal are ordered; watchers are disposed outside it. A lease captures its entry: releasing a lease whose entry was removed or replaced is a no-op and cannot decrement a newer entry.

`Touch` returns `Renewed`, `Created`, `Recovered`, `Degraded` or `UnderRemoval`. After `Created` and `Recovered` the refresh tracker of the entry schedules a scan and forgets earlier failures (`ScheduleAfterRecovery`), because changes made while nothing watched the folder are otherwise unseen.

Health is real: `GitRepositoryWatcher.IsHealthy` is true only while the work-tree watcher and, when the repository has them, the git metadata watcher and the shared git folder subscription are running. `ActiveWatcherCount` counts entries; `HealthyWatcherCount` counts healthy ones. A start that fails (an error raised while starting, a Linux watch limit) disposes what it started, so an entry is never half-started; it is `Degraded`, and a later `Acquire` or `Touch` restarts it, at most once per 30 s. A successful recovery raises `Recovered`.

After lost events the watchers restart and the snapshot is marked stale. A buffer overflow restarts them; another loss within 1 s leaves them running, and only the list of nested repositories and the git folder are looked at again. Any other watcher failure restarts them, and a second one within 10 s leaves the entry off until the next renewal. When the folder is gone, a watcher on the parent folder waits for it and restarts when it returns. An overflow of the parent watcher does not end the waiting: the folder is looked at instead, and its watchers restart when it is there. A watched folder without a git folder is also watched from its parent, because Linux does not report the deletion of a watched folder. A loss can be handled only after the folder is back, for example when a worktree is removed and added again on a busy machine. The restart reports `Recovered` then, not lost events, when it finds another git folder than before, or after the Windows error of a deleted folder. Another git folder also starts the 10 s count of failures over. A `.git` that was deleted and is there again restarts the watchers too, because it can be in a new folder. Any other error with the same folder reports lost events. Windows gives the error of a deleted folder also for a folder that refuses access; that reports `Recovered` too, and it does not start the count over. Events while a removal claims a folder below are ignored and reported as lost once when the claim ends.

A linked worktree (every Feature checkout) has a `.git` file instead of a directory. The watcher reads its `gitdir:` line and watches that per-worktree directory (index, HEAD, merge and rebase markers) with the same relevance filter, so `git add` and `git commit` inside a Feature invalidate its status. What all worktrees share (`packed-refs`, `refs/`, `reftable/tables.list` in the common git folder) has one watcher per common folder (`GitCommonFolderWatchers`), which ends with its last subscriber. Under `refs/` only the checked-out branch counts; `worktrees/` and `logs/refs/` are ignored. When the `.git` file or `commondir` changes, the watchers are started again on the new folders. The watchers use a 64 KB buffer.

Scan scheduling (`GitStatusRefreshCoordinator`):

- Events are debounced by `WatcherDebounceMilliseconds` (400), but a scan is due at the latest `WatcherLongestWaitMilliseconds` (2000) after the first event no scan has seen.
- Events during a scan cause one more scan in a window of its own. Events never start a scan sooner than one debounce window after the last one ended. A caller that asks during a scan gets one right after it, shared with the others that wait: first one for those who want no line counts, then one that counts for the rest, because a count can take half a minute. That scan belongs to no caller: nobody waits for more than the scan for itself, the cancel of one caller does not end that of another, and its limit is the one of the watcher scans. Its failure is the answer of its callers and is reported like that of any scan somebody asked for.
- A failed or timed-out watcher scan (limit 120 s) is retried after 5, 30 and 120 s (`WatcherScanRetryDelaysSeconds`), then stops until the next event or App scan. A new event replaces a pending retry.
- While scans fail and events keep coming, scans are at least 1, 2, 4, 8, then 10 s apart, or as long as the failed scan took if that is longer (at most 30 s), until a scan answers or the watcher reports `Recovered`.
- `PathUnderRemoval` and `TooManyChanges` count as answers and are not retried. A scan the caller cancelled is not a failure.
- A scan that failed and that nothing tries again is reported to the App (`ScanFailed`, pushed as `GitChangesScanFailed`): at once when a caller asked for it, for `TooManyChanges`, and for a folder that is gone and awaited; for other scans of the watcher after the last retry. While events keep coming another scan always follows, so the failure is also reported when one scan more than the number of retries failed in a row (4 by default). A good scan sets this count to 0. Scans of the watcher report the same error once until the next good read, also when the retries are over later; another error code is reported again. An event starts the retries again but not this count, so one event now and then does not hide a failure that stays. `PathUnderRemoval`, a cancelled scan and a folder that is no longer watched are not reported.
- A `GetGitChangeStatus` for a folder that is not there is a scan too, so it is reported with a version; no watcher is created for it. The registration, the versions and the refresh tracker of a path without a watcher are dropped at the end of its last call (`GitRepositoryWatcherManager.BeginUse`), unless a scan is scheduled or an operation holds the scans back: then the next read of the path tries again.
- A scan a caller asked for that takes the place of a scheduled one and brings no answer leaves the change waiting, so it is scanned later.
- A repository whose folder is gone and awaited is not retried; it is scanned when the folder returns.

Manual refresh semantics and suppression are unchanged.

Removals are logged with a reason (`IdleExpired`, `ExplicitRemoval` for a removal claim, `WorkerShutdown`). A removal claim (section 2A) releases watchers beneath it; they come back with the next `Acquire` or `Touch`.

`EnsureGitChangesWatchers` (read pool, no git) is the Git-free renewal: one batch per workspace context, with paths resolved from workspace root, folder name and repository names exactly as `GetGitChangeStatus` does (names that are rooted or contain a separator are `Invalid`). It returns the Worker process id, the idle grace and one status per repository (`Renewed`, `Created`, `Recovered`, `Degraded`, `UnderRemoval`, `Missing`, `Invalid`); a folder listed twice is renewed once and a batch is capped at 500. The App resolves targets through `GitChangesMonitorTargets` (shared with the scanner); a Feature repository whose worktree a removal has already deleted (state `Removed`, left behind by a Remove Feature that failed part-way) is not a target. The keeper sends it (below) and logs each outcome with `[GCDiag] ensure watchers`.

The App keeps the watchers alive and verified with two independent loops. Neither waits for the other, and neither depends on a page being rendered.

**Presence.** A workspace is active while a circuit holds a lease (`WorkspaceGitChangesActivityBinder`, an interactive island in `MainLayout`, so the lease lives as long as the circuit) plus `WorkspaceActivityGraceMinutes` (default 8) after the last circuit leaves. `MainLayout` is rendered statically; a binder that was not an island gained and released its lease within one HTTP request and an open page never held it. Nothing is renewed or audited for an inactive workspace, so its Worker watchers idle out after `WatcherIdleGraceMinutes`.

**Keeper (`GitChangesWatcherKeeper`, no git).** Ticks every `WatcherRenewalIntervalMinutes` (default 3, clamped below the idle grace) and sends one `EnsureGitChangesWatchers` batch per context for every context of every active workspace. It runs at most `WatcherKeeperMaxParallelContexts` contexts at once, gives each call its own timeout (`WatcherEnsureTimeoutSeconds`, never more than half the interval), isolates failures per context, skips a context paused for removal, and warns once when the cadence would leave fewer than two attempts inside the Worker idle grace. Lateness is measured per tick against a re-anchored schedule, so one long suspend (sleep and resume) is reported once. Skipped quietly: `Missing` and `UnderRemoval` repositories. `Created` and `Recovered` need nothing from the App because the Worker queues its own refresh; `Degraded` is logged at Information. The tick does nothing while the Worker is not `Online`.

**Audit (`GitChangesAuditScheduler`, a real status scan).** One scan per context through the existing scanner and write queue, single-flight and coalesced per context (a request while an audit that started within 5 s is running, or right after one started, is answered by it; a later request queues exactly one more run; an audit that the monitoring pause stopped answers nothing, so it clears its start time and a request collapsed into it runs once more; the request for the end of a pause is never answered by an audit that started before it, so it starts one, or queues one more run while one is running; an audit that asked over another Worker connection answers no request either; an audit that did not ask every repository, whether skipped, stopped by a pause, failed or timed out, answers none, so a request collapsed into it runs after it and the next one starts a new audit), at most `WatcherAuditMaxParallelContexts` (default 2) at a time across the App, each under `WatcherAuditTimeoutSeconds` (default 900). It runs:

- every `WatcherAuditIntervalMinutes` (default 5), contexts staggered by 2 s, for active workspaces and unpaused contexts only;
- after a Worker reconnect, also a replaced connection (section 18): the keeper renews first, then requests the audit. Another `Online` for the same connection (an `Online` after an `Online`, or one while the run for it is under way or within 5 s of its start) starts nothing. Another connection always gets a run that starts after it, at least 5 s after the start of the run before; of several connections that come until then only the last one is asked;
- when an Ensure response carries a different Worker instance id than the last one seen for that context (a Worker restart that raised no `Online` event);
- on cold activation of a workspace, for its Feature contexts. The special Workspace context is scanned by the page warm-up (`WorkspaceGitChangesActivation`, with line stats and the overlay), so it is not scanned twice;
- when the last monitoring pause of a context ends (section 9A).

Audits skip a context that is paused, a workspace that is no longer active, a Worker that is not `Online`, and a context that no longer exists. A change a watcher missed is therefore repaired within the audit interval (about 5 minutes), not within the old 3 minute polling.

Logs (`[GCDiag]`): `ensure watchers` (per context, Information when something was created, recovered or degraded, otherwise Debug), `keeper tick late`, `audit start` / `audit end` / `audit timed out`, `Worker instance changed`, `Worker connection state changed`.

### Known gaps

- **Repair time is the audit interval.** A silently missed change (a watcher that was dead, overflowed or evicted) is repaired within about 5 minutes. The same audit now also repairs a missed Git hook: see "A lost hook: the drift check" in section 7. A faster cadence would hide lifecycle defects, so it was not chosen. The interval is configurable.
- **No audit on return from Idle or Hidden.** The activity-state signal (`AppActivityTracker`) is mounted in the static `MainLayout`, so its `OnAfterRenderAsync` never runs and `idleActivity.js` never starts. Enabling it would also turn on the idle tiers of Actions and PR polling, a user-visible change that needs its own decision. The periodic audit covers the gap.
- **Presence follows the circuit.** A crashed or undisposed circuit keeps a workspace active for `WorkspaceActivityGraceMinutes`. A workspace nobody has open is neither renewed nor audited, and its watchers are evicted; the first view then audits its Feature contexts and the page warm-up scans the special Workspace context.
- **Ensure is capped at 500 repositories per batch.** The rest are answered with partial results and a warning, and are renewed by the audit scans only.
- **An audit is a full scan.** On a large workspace (for example 39 repositories) it costs one status scan per repository every 5 minutes per active context, bounded by `WatcherAuditMaxParallelContexts` and `MaxParallelRepositoryOperations`. Before and after load measurements were not collected.
- **Worker restart detection relies on the instance id returned by Ensure** (or the `Online` event). A restart that happens and completes between two keeper ticks without an `Online` report is detected at the next tick, not immediately.
- **Watcher scan retries stop after the last delay** (5, 30, 120 s); after that only the next event, a manual refresh or an audit repairs the view.
- **Linked-worktree metadata** is watched only when the `gitdir:` target resolves to a readable directory; otherwise only the work tree is watched (the entry still reports healthy) and `git add` / `commit` in that Feature are seen by the audit only.
- **A folder that is moved away with its `.git`** is not reported on Linux. Only the renewal finds it.

### Status scan, file stamps and lists of uncommitted files

The status scan is `git --no-optional-locks status --porcelain=v2 -z --branch --untracked-files=all`, run with a read intent so it does not take the index lock. After it `GitFileStamps` adds the last write time and length of each changed file: one metadata query per file, no file opened, under a read lease that yields to a removal. It does so only for lists of at most 1,500 paths (`GitChangePaths.MostListed`), and not for submodules, deleted files and folders; a symbolic link is stamped itself. A file that cannot be read gets no stamp, and neither does one below a folder link that leads out of the repository (Git for Windows lists the files below a junction). The scan asks the file system about each folder once (`RepositoryPathContainment`).

The App stores the stamps and a `ContentVersion` with the snapshot (`03-data-model-and-persistence.md`, section 13). Branch Activity reads the uncommitted files from the database only (`GET .../activity/pending/{repositoryId}`, section 9C): one entry per path, the version as the digits of `ContentVersion`, the stamp as `ticks-length`, and a `gap` (below). A repository has at most 1,500 listed paths and a context 6,000 (the shortest lists are given first). A repository is `Known`, `TooMany`, `NoCheckout` or `Unknown`; it is `Unknown` without a status, after a failed read, while monitoring is paused and while the Worker is away.

A repository has no checkout when the last sync found none and no read says otherwise: there was none, or the last one ended with `RepositoryNotFound` (`RepositoryCheckout.IsMissing`). A cloned repository whose folder is gone is `Unknown`. The `gm_` tools use the same rule: a repository without a checkout has no status there (`unknown`), and a failed read of one with a checkout is `error` with its text, without counts when there never was a good read.

`BranchActivityStatus` also says whether the context is proven to have no uncommitted file. `IsClean` needs a checkout (`HasCheckout`), no uncommitted file, and no repository in `UnknownRepositories`. That list has each repository with a checkout whose state is not known, with the first reason that is true: monitoring paused, Worker away, read failed (with its text), or not read since the App listens without a break (no `gap`, below). It does not say that a read is on its way, because the bridge cannot prove it.

### When the App did not listen

A file that differs between two lists was saved between them only when the App listened all along. `WorkspaceGitChangesListening` (singleton, in memory) knows whether the stored status of a checkout is from after the last interruption: the Worker away or its connection replaced (`WorkerConnectionTracker.ConnectionNumber`), or a monitoring pause of the context that ended (`EndedPauses`). It compares no times. The pair of the two numbers is kept by context and repository, and is noted when a status is stored, also when the stored one is as new already:

- A scan takes the pair before it asks for a repository, so a scan that is on its way during an interruption proves nothing about it.
- A status the Worker pushes by itself proves the connection it came over, if commands still go to it, and nothing about pauses. The end of a pause always asks for an audit, and that scan proves it.
- Snapshots of one checkout that wait in the write queue together prove what each of them proves.

The status of the Activity page and `GET .../activity/pending/{repositoryId}` carry a `gap` for each repository: a text for the present stretch of listening, or null when the stored status is not known to be from it (nothing has shown it since the last interruption, or since the App started). The page compares it for equality only. While it is null, and for the first list after it changed, the map marks no file as just saved for what differs. The entries of a context are dropped when its Feature or Workspace is removed.

### Watcher event

Filesystem activity does not immediately run unlimited Git status processes.

It marks the repository dirty.

`GitStatusRefreshCoordinator` debounces and coalesces events (scheduling above), then performs a bounded scan. Each repository is `Clean`, `Dirty`, `Refreshing` or `RefreshingAndDirty` (an event arrived during the scan), so at most one scan and one follow-up run per repository. Callers that come during a scan (`RefreshNowAsync`) share the next one, apart by whether they want lines counted. The scan without a count goes first, because a count can take half a minute, but only once while a caller waits for a count: the scan after it is the one that counts. At most `GitChangesOptions.MaxParallelRepositoryOperations` (8) scans run at a time. While a refresh suppression scope is open for the repository, it only records the event (section 9A).

### Snapshot push

The Worker can push a fresh snapshot without waiting for an explicit page request.

The App validates version ordering and persists through the single write queue.

Of the snapshots waiting in the queue for one checkout (Workspace, repository and path) only the one with the highest version is stored. Its failed reads wait in the same way, but apart from the snapshots: neither replaces the other (`07-git-changes-projection-and-tree.md`, section 3). It keeps the place in the line of the one it replaces, the `EnqueueAndWaitAsync` callers of the replaced ones complete when it is stored (and fail when storing it fails), and at shutdown the callers of everything still waiting are cancelled.

The queue's reader (`WorkspaceGitChangesWriteQueue.ExecuteAsync`) ends only when the host stopping token is cancelled. An `OperationCanceledException` from anything else while one snapshot is handled (a timeout inside the handler, for example) cancels that snapshot's `EnqueueAndWaitAsync` caller, is logged as a warning, and the reader goes on with the next snapshot.

After a snapshot commits, `GitChangesSnapshotPushHandler` publishes to `IWorkspaceGitChangesNotifier`, the in-process singleton fan-out for persisted snapshot changes, next to the `ContextGitChangesUpdated` SignalR broadcast. Unlinking repositories from a Workspace publishes too, with the all-contexts sentinel. Circuit-side consumers (the Changes page, its Branch Activity bridge and the Changes nav dot) subscribe to it instead of opening their own hub connection.

### 9A. Refresh suppression and monitoring pause

Worker: `IGitChangesRefreshSuppressor.BeginExternalRepositoryMutation(repoPath)` returns an `IDisposable` scope. It is implemented by `GitStatusRefreshCoordinator` (same singleton) and opened by `SyncRepositoryCommand` (fetch to response) and `CreateGitWorktreeCommand` (on the main checkout).

- The open-scope count is per repository (`RepositoryRefreshTracker`). While it is above zero a watcher event only sets a flag, and debounce timers armed earlier are neutralized.
- Closing the last scope schedules exactly one debounced refresh, and only if a watcher event was seen.
- A scope can open while the end of the last read of the path ends its tracker (section 9): it then takes a new tracker, so no scope holds back one that nobody uses.
- Not suppressed: manual `RefreshNowAsync`, stage, unstage and commit.

App: `IWorkspaceGitChangesMonitoringPause` holds the contexts whose folders GrayMoon is creating or removing. A watcher that starts during a checkout overflows, and its status scan reads a half-written tree whose result is thrown away. The holders:

| Holder | Paused | For |
|---|---|---|
| Create Feature | The new context | From the moment it is stored until the last worktree exists |
| Repair Feature, when it has checkouts to retry | That context | While they run |
| Adding repositories to a Feature | That context | While they are added |
| Remove Feature | That context | The whole removal, until the Feature's rows are gone |
| Roll back | That context | The whole rollback |
| Removing repositories from a Workspace, or the Workspace (`WorkspaceRepositoryDetacher`) | Every context of it, the Workspace context included | From the detach until the rows are deleted (section 5E) |

Pauses are ref-counted per context id. While a context is paused:

- `GitChangesWorkspaceScanner` sends no `GetGitChangeStatus` for it, whoever asks. It checks before it resolves the repositories and again for each repository directly before its command; commands already sent finish. It answers `GitChangesScanOutcome.Paused` (the other outcomes are `Scanned` and `WorkerUnavailable`) and writes one Information line.
- The keeper renews no watcher and the audit scheduler runs no audit for it.
- A line-count request that arrives while a Workspace line-count refresh runs is remembered, and made again when the refresh ends if the refresh could not scan that context.
- `McpLocalScan` answers that local Git was not read, so `gm_workspace_status` with `refresh` says that it shows the stored state.
- Git Changes and Documents show the note "GrayMoon is creating or removing these folders; status appears when it is done" for a paused Feature (`Components/GitChanges/PausedContextNote.razor`, never for the Workspace context). The Git Changes Refresh button then does nothing; the Documents Refresh still refreshes the list of documents.

When the last pause of a context ends, for whatever reason, the pause itself requests its audit (`GitChangesAuditReason.PauseEnded`), which starts the watchers and reads the state at once instead of at the next keeper tick. No holder requests it. That audit always starts after the pause ended. The pause resolves its audit scheduler when a pause begins, not in its constructor (the scheduler needs the pause) and not at the end (an operation the App stops can end its pause after the services are disposed). `Changed` is raised when a context becomes paused or stops being paused.

---

## 9B. Documents catalog

The Documents page lists markdown files from a catalog the Worker keeps per context root:

```text
<context-root>/.graymoon/documents.db     the catalog (SQLite, rollback journal)
<context-root>/.graymoon/.gitignore       "*": the folder ignores itself, so Git never lists it
```

It is a cache. Deleting the folder loses nothing: the next scan builds it again. It holds one row per markdown file (path relative to the root, last-write time) and three meta values (`generation`, `last_full_scan_utc_ticks`, `last_scan_was_partial`). The App database stores nothing about documents.

Three commands, all on a context root (`workspaceRoot` + `workspaceName`, as every workspace command):

| Command | Pool | Does |
|---|---|---|
| `ReadDocumentCatalog` | diff | One page of rows in path order (`after`, `take` up to 5,000) with the meta values. Never scans. States: `ready`, `missing`, `conflict`, `rootMissing`, `busy`, `removalInProgress`. |
| `ReconcileDocumentCatalog` | read | Walks the root once and replaces the catalog in one transaction. Outcomes: `success`, `partial`, `cancelled`, `limitExceeded`, `conflict`, `rootMissing`, `busy`, `removalInProgress`, `failed`. |
| `ReadDocumentFile` | diff | Reads one file by its path relative to the root, as text or (for an image) base64 up to 2 MB, and stores or deletes the file's catalog row to match what it found. |

Rules:

- **The walk** (`DocumentDiscoveryService`) lists files by extension (`MarkdownFileExtensions` in Common, the same list the Changes preview uses). It opens no file, does not ask Git, skips `.git` at any depth and the cache folder at the root, does not follow links to folders, and lists a linked file only when it stays inside the root. A folder that cannot be read is recorded and the walk goes on: the scan is then `partial`, and rows under that folder are kept as they were. More than 200,000 documents ends the scan with `limitExceeded` and changes nothing.
- **One scan per root** (`DocumentCatalogCoordinator`): a call that arrives while a scan of the same root runs gets that scan's result. A progress line every two seconds keeps the App's inactivity timeout from ending a long scan.
- **A read during a scan wins**: a row `ReadDocumentFile` writes after a scan started is newer than what the scan saw, and the publish step keeps it.
- **The catalog is read in pages**; the App (`WorkspaceDocumentsOperations.ReadCatalogAsync`) starts over when `generation` changes between two pages, and gives up as `busy` after three attempts.
- **Ownership**: the cache writes or deletes only its own three names in `.graymoon` (`.gitignore` when it is missing, `documents.db` and its journal), and other files there, such as the agent `context.json`, are never read or touched, so they do not stop it (`DocumentCatalogStore.GetConflict`). A `conflict` (nothing is written, nothing is deleted) is only what the cache cannot safely write: a file or a link at the `.graymoon` path, a folder at one of the three names, or a `documents.db` that is another program's SQLite database (the file header says SQLite with an application id other than the catalog's). A `documents.db` that is not SQLite at all, too short, or the catalog with another schema is damaged and replaced by the next scan.
- **Removal is never blocked**: every command takes a shared `IRepositoryAccess` lease on the root and answers `removalInProgress` while a removal claims it; no SQLite connection is kept open between commands (pooling is off), so the Worker holds no handle on the folder when it is idle. `GitRepositoryWatcher` ignores the cache folder directly under the repository it watches, so a scan does not look like a change of the repository. Only that folder: `.graymoon` is also the name of the Feature storage folder, so every file of a Feature has a folder of that name above it and must still be reported.
- **Paths from the App are untrusted**: `DocumentCatalogPaths.GetRejection` refuses empty, rooted, drive and UNC paths, `.` and `..`, control characters, `.git` and the cache folder; `GitRepositoryPathValidator` and `RepositoryPathContainment` then check the resolved path, links included.
- **Native AOT**: the Worker uses `Microsoft.Data.Sqlite.Core` with `SQLitePCLRaw.bundle_e_sqlite3`; the native `e_sqlite3` library ships next to the exe like `git2-*`, and `WorkerInstallProbe` reports an install without it as damaged. `dev/Test-LibGit2SharpAot.ps1` runs the catalog checks of `GrayMoon.Worker.AotProbe` on the normal runtime and as Native AOT.

Git status is not part of the catalog. The page reads the stored Git Changes projection of the context (`WorkspaceDocumentsOperations.GetGitOverlayAsync`: context tables only, the markdown extension filter in SQL), maps each repository to its folder under the context root (`IWorkspaceContextPathResolver` and `WorkerPath`; the longest containing folder owns a file) and re-reads it on `ContextGitChangesUpdated`.

---

## 9C. Branch history cache and Branch Activity reads

Branch Activity shows the commits of the checked-out branch of every repository of a context. The App keeps them (`03-data-model-and-persistence.md`, section 13A) and reads them from the Worker in the background. The special Workspace context holds every repository. A Feature holds the repositories with a row in `Ready`, `NeedsRepair` or `Removing` (`FeatureMembership.WithHistory`), so a removal that stops halfway shows the same repositories as before; one that is still being added (`Pending`) and one the Feature does not have get no history row and are not shown.

### When a history is read

`BranchHistoryHydrator` (hosted, singleton) starts reads from events only; there is no timer. Settings are in section `BranchHistory`: `MaxParallelReads` 4, `WatchedDays` 14, `RetentionDays` 90.

- Opening Activity (`EnsureWatchedAsync`) gives every repository a row, notes the view and queues all of them, the requested ones first. Refresh does the same for all or the named ones.
- A stored Git Changes snapshot queues a repository whose history is not `Ready` or whose HEAD or branch differs, and only when it shows something the last read did not see (kept in memory). A scan that works after a stored failed scan counts as new, so a history that could not be read is read once more then, also with the same commit; a scan that begins to fail is only noted and starts no read. A repair without a stored failed scan before it is not noticed, for example when HEAD of the main repository of a worktree was missing, because the scans of the worktree work meanwhile: that history is read again after a commit, "Refresh" or opening Activity. A `Deferred` history is read again on every such snapshot.
- A ref move GrayMoon made or saw (`RefsMayHaveMoved`: branch operations, state writes, branch updates) queues it. This signal also creates the row of a repository that is new in a watched context.
- The end of a monitoring pause and the Worker coming back, also over a replaced connection (section 18), queue the watched rows that are neither `Ready` nor `Loading`.

Only contexts viewed in the last `WatchedDays` are read in the background; an older history is only marked `Stale`. There is one job per checkout, events during a read cause one more, and no transaction or lock is held while the Worker reads. A read or lookup that fails because the database is busy or full is kept until the next event; nothing retries on a timer. A lookup that fails otherwise is dropped and logged, and a read that fails otherwise, a refusal of the Worker included, is stored as `Failed`. A paused context or an unavailable Worker leaves the row `Stale`. A `Ready` history stays `Ready` while it is checked. At App start rows left `Loading` become `Stale`, then the cleanup runs beside the reads; a step of the start that fails is logged and not repeated until the next start. The cleanup leaves a history that is opened while it runs.

`BranchHistoryStore` is the only reader and writer. A write names the row and its generation, so a late answer is dropped. An unchanged answer writes nothing; commits that stay in the range keep their rows and files. An incomplete answer of the Worker is refused. An answer is stored in one transaction, so a history is always whole, and a range has no upper limit. All other writes of the App wait for that transaction, so the values of the new commits and files are ready before it begins, and it inserts them with one prepared command per table (`PreparedInsert`, columns and conversions from the EF model) instead of `SaveChanges`. Measured on 2026-12-26 in a debug build: 100,000 files hold the write lease for about 2 s, the first store after a start for up to about 4 s; 300,000 for about 3 s.

### What the Worker reads

- `GetGitBranchHistory` (read pool). `BranchRangeResolver` works in process (LibGit2Sharp) and takes the commits reachable from HEAD and not from the excluded refs; the upstream is not read. The range policy is the parent branch, a recorded base, a pinned base, a recent window (on a default branch: 200 first-parent commits, growing to 400 before the anchor moves) or merged into the parent. The log itself is `git log` with `--no-optional-locks --no-replace-objects` and `GIT_NO_LAZY_FETCH=1`, so nothing is fetched. It needs Git 2.31 or newer. With the range key the App already has, the Worker answers "not modified" without reading commits. Answers are paged.
- `CompareGitRevisions` and `GetGitRevisionTree` (the App does not use these two), `GetGitRevisionFileDiff`, `GetGitRevisionFile` (diff pool) take full commit ids and read Git objects only; a file is never taken from disk instead (`GetGitRevisionFile` answers with an error for a file over 2 MiB and for anything that is not a regular file). A commit that is not there is `CommitMissing`, and a file that the commit does not have is `FileMissing` (`GitRevisionErrorCodes`, in `errorCode`); every other failure has only its message. A commit compared with itself gives a file as that commit has it. `GetGitFileDiff` also has a working tree comparison: the last commit against the file in the folder, without the index and without following links; a file that neither has is an error with `FileMissing` in the `errorCode` of the document.
- `QueryCodeSymbols` (code symbol pool) finds symbols of the current code by name in an existing CodeGraph index, for the search of the map. It reads the JSON output of the CodeGraph command line; it never opens the database and never builds or updates it. Only recorded versions are accepted, at most 200 symbols, 60 s for all processes of a question. The App asks one question at a time and waits at most 120 s. CodeGraph runs with git hidden from it (`GIT_DIR`) and with downloads and telemetry off (see `docs/todo/defects/codegraph-cli-runs-programs-of-the-workspace.md`).

### What the page reads from the App

`/api/workspaces/{workspaceId}/contexts/{contextId}/activity`: `manifest`, `paths/{generation}/{page}`, `chunks/{generation}/{chunk}`, `side/{generation}/{repositoryId}/{mergeSha}`, `pending/{repositoryId}`. Answers carry an `ETag` of the body and `Cache-Control: private, no-cache`; a generation that is gone is 409. `BranchActivityProjectionStore` builds these answers in memory from the stored histories: at most 16 held, 128 MiB, dropped after 10 minutes idle, one build at a time per context. The file lists of commits come from the same stored histories, without the Worker.

### Known gaps

- Git 2.31 to 2.44 does not honor `GIT_NO_LAZY_FETCH`, so a history read in a partial clone of the user can fetch missing objects.
- A path that is not UTF-8 and a path with a colon as its second character cannot be reviewed.
- A new setup branch of the Workspace repository, and a pull or fetch that failed and reported no state, show in other contexts only after Activity is opened or refreshed. So can an update from the default branch that was cancelled before its last ref moved.
- Activity open on a Workspace without any repository shows the first one only after Refresh or reopening.

---

## 10. Git Changes activity tracking

The App tracks whether a Workspace has recently needed Git Changes monitoring.

Opening relevant pages activates monitoring.

The keeper and the audit scheduler only serve active or recently active Workspaces instead of every repository forever.

This is a deliberate scalability choice.

---

## 11. Git Changes refresh

"Refresh" is not merely re-reading SQLite.

An explicit refresh ultimately requests a new Worker status scan (`GitChangesWorkspaceScanner` → `GetGitChangeStatus` per repository, bounded by `GitChangesOptions.MaxParallelRepositoryOperations`).

When the snapshot returns:

```mermaid
flowchart LR
  A["Worker snapshot"] --> B["App write queue"]
  B --> C["SQLite"]
  C --> D["IWorkspaceGitChangesNotifier"]
  D --> E["Changes reads what differs"]
  C --> F["ContextGitChangesUpdated broadcast"]
```

`GitChangesSnapshotPushHandler` resolves the context from the reported repository path, writes the context tables, tells it in the process through `IWorkspaceGitChangesNotifier`, and broadcasts `ContextGitChangesUpdated(workspaceId, contextId, repositoryId)`, which Documents listens to. When `GitChangesOptions.WriteLegacyGitChangesTables` is enabled (default off; the Merge dialog does not depend on it), the handler also writes the legacy tables and broadcasts `GitChangesUpdated(workspaceId, repositoryId)` for the special Workspace.

Each snapshot carries the **full** `GitChangeEntry` list for that repository over Worker↔App SignalR (`GitChangesSnapshotNotification`). The App's hub `MaximumReceiveMessageSize` is 10 MiB. The Changes page hears of it from the notifier, not from the broadcast. It compares what it shows with what is stored (`GetContextStampsAsync`) and reads only the repositories that differ. The whole context is read (`LoadAsync`) when the page opens, when the context changes, and when that comparison fails.

The UI remains projection-driven. Tree construction and circuit inventory details are in `07-git-changes-projection-and-tree.md`.

---

## 12. Git Changes mutation consistency

Stage, unstage, commit, and discard flows must converge back into the same authoritative snapshot model.

Do not maintain a permanent optimistic browser-only Git state after mutation.

Every change from the Changes page, discard included, goes through `IWorkspaceGitChangesOperations`, which opens a use of its context and is refused while the Feature is being removed.

`DiscardGitChanges` has the files that the person confirmed in `confirmedPaths`, for every scope. The Worker reads the status under the write lock, keeps only the entries whose path is one of them (`ConfirmedFiles`), and gives git exactly these files. An empty list discards nothing; a list of which nothing is left is a failure with the current snapshot. What Git would delete to write a file must be one of the files to delete, else the whole discard is refused (`GitLinkGuard.GetLossRefusal`). A conflict refuses the discard before anything is changed, and the message names the file (`GitLinkGuard.GetConflictRefusal`): for a whole repository also a conflict that is not on the list, for a folder or files one that is among them. A Worker that does not know the field would discard the whole scope; the version lock (section 18) keeps the App from using a Worker of another version.

Two cases are answered with success although nothing was undone:

- Named files that are all in conflict: each is skipped.
- A nested repository that Git does not track: `git clean -f -d` leaves it.

Mutation result:

```text
perform Git command
obtain/refresh authoritative status
persist snapshot
notify page
```

On the Worker, `StageGitChanges`, `UnstageGitChanges` and `CommitGitChanges` validate every path with `GitRepositoryPathValidator` and then run `git add`, `git restore --staged` and `git commit -F -` (`GitCliRepositoryGitChangesService`). A long path list goes through stdin (`--pathspec-from-file=-`, `GitPathspecStdinWriter`) on git 2.25 or newer, else in batches of arguments, because of the Windows command-line limit. The resulting snapshot takes the same write queue as a watcher's.

---

## 13. Snapshot versioning

Worker snapshots carry versions.

This protects the App from persisting an older result after a newer result has already arrived.

Any new Git Changes path must preserve the monotonic/latest-wins semantics.

`ContentVersion` is a second number on the context status: the snapshot version of the last change of the uncommitted files or of HEAD (`03-data-model-and-persistence.md`, section 13).

---

## 14. Browser activity and polling

Some pages adapt polling to browser activity.

`AppActivityTracker` (wires `idleActivity.js` to the per-circuit `AppActivityStateService`) is mounted in `MainLayout` with an interactive render mode. The layout itself is rendered statically, so a tracker without that render mode would never run its JS interop and the state would stay Active.

Actions, for example, uses faster polling when actively viewed and slower polling when idle/hidden.

### GitHub polling and the call rate

Two page timers call GitHub: the pull request poll of the Repositories page and the running-rows poll of the Actions page. Both tick by activity (2 s Active, 5 s Idle, 30 s Hidden, and at once when the user becomes active). Nearly every answer is a 304 (`GetETaggedAsync`), which is free against the hourly quota, so `X-RateLimit-Remaining` does not show the volume, but each call still counts toward GitHub's secondary limit (about 900 requests a minute). A tick therefore does not ask GitHub about every row:

- **Pull requests** (`PullRequestPollSchedule`, applied by `WorkspacePullRequestService` when the caller passes `backgroundPoll: true`): a visible row is asked again only when its interval since the last answer has passed. An open pull request whose mergeability GitHub is still working out: every tick. Any other open pull request: 15 s. No pull request, or a merged or closed one: 60 s. A row seen for the first time is asked at once. So a pull request opened, merged or closed on GitHub itself shows after up to 60 s or 15 s. A tick that reuses the last answer writes nothing: the row may hold something newer that another scope stored since, such as a pull request an MCP tool just opened. An answer is reused only for the context it was stored in; a failed lookup is reused for every context.
- **No answer is not "no pull request"** (2026-12-23): only a pull request list GitHub really returned, without one for the branch in it, clears a stored row. Every other result of the lookup throws in `GitHubService` and becomes `PullRequestRefreshOutcome.Failed`, as during a rate-limit pause: any error status (404 too, because a token that lost access to the repository gets one), a timeout or network error, and a body that is empty or not a list. A GitHub repository that cannot be asked about is the same, because nobody answered: a connector without a token (a removed one too), no connector, or a clone URL that is not GitHub's. Only a connector of another type has no pull requests (`NoGitProvider`) and reads as none. The row then stays as it was and callers treat the state as unknown: Feature removal sets `PullRequestStatusUnknown`, Return to Default marks the repository `PullRequestStateUnknown` and does not take a stored merge as a reason to discard commits. Unattended (`ReturnToDefaultUnattendedBatchAsync`, `ReturnToDefaultUnattendedAsync`) such a repository returns only when nothing can be lost, as `McpReturnToDefault.Classify` decides too: the stored count of commits beyond the default branch (`DefaultBranchAheadCommits`) is known and zero, and the remote branch, if there is one, holds no commits that were not pulled. The local branch is then deleted without force, so git keeps it when the stored count was out of date. Any other count, an unknown one included, fails with `UnattendedReturnFailureStage.PullRequestRefresh`. In the page a level or single return skips a repository with commits (or an unknown count) with a message; Return all to default lists it with the commit-loss warning, the countdown and "GitHub did not answer about its PR", so a person can still return it. A connector that is removed, inactive or marked unhealthy refuses every return, as before (`ConnectorHealthService.EnsureConnectorHealthyForRepositoryAsync`). The read by number that follows an empty list is the one place where 404 means none, because the list of the same repository was just answered. The caller's cancellation propagates. A failed lookup is remembered like an answer without a pull request, so the poll asks again after 60 s, not on every tick. After a branch change `WorkspaceRepositoryStateWriter` clears the row even when the lookup failed, because it belongs to the other branch. For a fork the outcome follows the cloned repository's own lookup; an upstream that did not answer (`BranchPullRequests.ParentUnknown`) keeps the stored upstream pull request, which then is no reason to force the delete of the local branch.
- **A refresh that is not a poll always asks GitHub**: after a sync or hook (`WorkspaceRepositoryStateWriter`, only a 3 s duplicate window) and after a user action (`force: true`: push, create, merge, close, Return to Default). What GrayMoon itself changes shows at once.
- **A changed badge is sent, not polled** (`WorkspacePullRequestService.PullRequestsChangedEvent`, `ContextPullRequestsChanged(workspaceId, contextId)`, added 2026-12-21): every write of a pull request row that changes what its badge shows (a pull request found, merged, closed or cleared, a new mergeable state; `WorkspacePullRequestRepository` upserts return whether anything but `LastCheckedAt` changed) is broadcast for the context the row belongs to (the special Workspace for the Workspace's rows), whoever wrote it: the merge dialog, a merge run, an MCP tool, a sync or the poll of another tab. A write that stores the same answer again sends nothing, so the poll adds no traffic. The Repositories page showing that context reads its visible rows again on the dispatcher at once (`RefreshPullRequestBadgesAsync`), also while a job runs. A send that fails is logged; the page then shows the change at its next poll.
- **Actions** (`WorkspaceActionsPollSchedule`): only rows with a running workflow are polled, two run lists per row. The delay is the activity one for up to 4 rows and grows with the number of running rows so the poll makes at most 4 calls a second (10 rows: 5 s, 60 rows: 30 s).

- **Merge methods** (`GetBranchRulesAsync`, GET /repos/{owner}/{repo}/rules/branches/{branch}, ETag-conditional): read with the repository's merge switches by the merge dialog's review details, by a merge plan (once per repository) and once more before a level's first merge. A merge run or an open dialog reads the review details on every poll, so rulesets that could not be read (403 on a plan without rulesets, which no ETag makes free) are not asked for again for 10 minutes there. A 404 means no rulesets. Only a merge run's method read that got no answer is repeated, every 15 s until the level's deadline.
- **Checks of a pull request**: every such poll makes three ETag-conditional requests per pull request: the check runs of the head commit, its workflow runs (`actions/runs?head_sha=`), and the newest 100 runs of the repository, taken for this commit only. The first two take one more request per further 100 entries. The third is there because a filtered runs list gets a new run minutes late (issue 560); `GetWorkflowRunsForBranchAsync` reads the same URL, so both share its ETag entry. That list changes often in a busy repository, so fewer of its answers are a free 304. A run in both lists is taken from the newest runs, and either list unknown makes the checks unknown. A page that is not full ends a list. A failed page, a list that changed between two pages, or fewer entries than `total_count` names makes the checks unknown until the next poll. This relies on `total_count` counting what the request lists and not every attempt of a re-run job (measured on GitHub on 2026-12-23: 55 of 55 on three commits with a re-run). The workflow runs need the permission to read Actions, which the Actions page and every other CI read already need (`actions/runs`), so a connector token needs nothing new. A token without it gets "unknown", and a merge run waits and then stops with "GitHub did not answer for the checks". GitHub can leave a workflow run in progress for good: the merge then waits until the deadline of its level, and the reason names the run with its link (`ChecksSummary.WaitingRuns`), so that a person can cancel it or run it again; the merge dialog names the run too, and its "Open GitHub Actions jobs" button opens the run.

A new page timer that calls GitHub follows the same rule: its rate depends on what can change soon and is bounded for a large Workspace, never rows times ticks. The App logs the real numbers every 30 minutes ("GitHub API usage (last 30 min)", `GitHubApiUsageLoggerBackgroundService`).

Git Changes watcher lifetime is a separate concept from browser active/idle/hidden state.

Do not conflate:

```text
browser tab activity
Git watcher lease activity
Worker connection status
background job activity
```

They are independent mechanisms.

---

## 15. GitHub Actions refresh

The Actions page:

```text
loads persisted state
starts background refresh
polls the running rows at an activity-dependent cadence, slower the more rows are running (section 14)
reacts to Workspace/Repository sync broadcasts
refreshes targeted repositories
```

Dispatch/rerun operations account for GitHub eventual consistency by retrying until the new run becomes visible or the attempt budget is exhausted.

### Live feed of a running workflow

`GhaWorkflowLiveFeedService` (scoped) reads the jobs and steps of one run (`GetWorkflowRunJobsAsync`), compares each step's status with the last poll and hands the changes to the step board of `GhaWorkflowLiveTerminal` or, during a push, to the overlay terminal (`GitHubActionsPushRunWatch`). Each answer names the delay to the next poll:

```text
4 s    a job or step is running, queued or waiting
8 s    GitHub has not assigned jobs yet, or the poll failed
15 s   nothing is active
```

Pollers of the same run within 2 s share one GitHub call (`IGhaLiveFeedJobsCache`, singleton).

The rate-limit pause is in `IGitHubRateLimitTracker`, a singleton keyed by connector name. The service cannot keep it in a field: it is scoped, and a push resolves its own instance from a separate DI scope for each poll. Through the tracker, a 429 hit by any poller pauses all of them for that connector.

### What a status read caches

`GitHubActionsService.GetWorkflowStatusesForBranchAsync` keeps in `IMemoryCache` only what does not change from tick to tick: the workflow list (5 minutes), whether a workflow file supports `workflow_dispatch` (12 hours, per connector, owner, repository, workflow id and path) and the length of a finished run attempt (12 hours). The runs themselves (`GetWorkflowRunsForBranchAsync`) are read on every call: the repository's latest 100 runs of every branch, merged by run id with the branch's own list, because the filtered list gets a new run minutes late (issue 560).

GitHub sometimes answers with HTTP 200 and no runs for a branch that has runs. When the repository has active workflows, `GetBranchRunsConfirmingEmptyAsync` reads an empty list up to 2 more times (after 400 ms and 800 ms) before it accepts "none". Issue 567 is the reason for the poll schedules in section 14.

---

## 16. Connector health and remote operations

Remote operations should verify connector health when appropriate.

Git operations that contact a remote receive authentication dynamically.

Failure categories such as protected branch, unauthorized, non-fast-forward, or unavailable remote should be handled as operation outcomes, not blindly retried forever.

### Git CLI versus in-process LibGit2Sharp

The Worker runs Git two ways. LibGit2Sharp (pinned exact version, referenced only by the Worker) is used in process; it is not read-only, because the config initializer writes.

```text
LibGit2Sharp (in process, one Repository per logical operation; these are the only new Repository(...) sites)
  sync's local repository snapshot  LibGit2SharpLocalGitSnapshotReader (ILocalGitSnapshotReader: refs, HEAD, tags, default branch, upstream, ahead/behind)
  ignore evaluation                 LibGit2SharpGitIgnoreService (IGitIgnoreService / IGitIgnoreSession, section 16B)
  raw config reads                  LibGit2SharpConfigReader (remote.origin.url, core.hooksPath; native fallback rules in 16A)
  core.longpaths write              RepositoryConfigurationInitializer (writes the repository-local config)
  GitVersion cache fingerprint      GitVersionInputFingerprint

Git CLI
  network and authentication        clone, fetch, pull, push, ls-remote
  mutations                         checkout, branch, merge, commit, reset, tag, ...
  worktree changes                  git worktree add/remove/unlock (IGitWorktreeService)
  repair operations                 origin/HEAD repair (remote set-head)
  hooks location (cached, 16C), safe.directory, GitVersion
  every other local read            IGitRepositoryReader / GitCliRepositoryReader (read lane, --no-optional-locks; also sync's snapshot fallback)
```

Rules:

- A LibGit2Sharp `Repository` is never cached, pooled or shared across threads, and is disposed before the operation returns (the ignore session holds its repository and lease for the session's life).
- Every open takes an `IRepositoryAccess` lease (ReadOnly, or Mutating for the config write), so a removal claim can evict it (section 2A).
- A native-library failure (`DllNotFoundException` / `TypeInitializationException`) becomes a CLI fallback in the snapshot reader and the fingerprint. The ignore session has no fallback, so project discovery fails. A failed type initializer poisons LibGit2Sharp for the rest of the Worker process; recovery needs a Worker restart. This is why the Worker install script verifies every archive entry before installing.
- Never expose LibGit2Sharp types outside the Worker services.

### 16A. Git configuration rules

- `core.longpaths=true` is applied on Windows only, by `RepositoryConfigurationInitializer.EnsureWindowsLongPaths`. It reads only the repository-local level and writes there when not true. For a linked worktree it opens the common Git directory (through `commondir`), because libgit2 gives a worktree its own empty repository-level config. Never global, system or `config.worktree`. A success is remembered per path together with the config file's last write time and counts only while that file is unchanged, so a repository deleted and cloned again at the same path (or a config edited since) is checked again in the same Worker process. The setting matters beyond git.exe: GitVersion uses libgit2, which refuses any path over 260 characters ("path too long", for example while counting uncommitted changes) unless the repository config has `core.longpaths=true`; a `\\?\` path does not help (GitVersion then cannot find the `.git` directory). A Feature worktree reads it from the main repository's common config.
- Call sites: `SyncRepositoryCommand`, `AttachWorkspaceRepositoryCommand` (after `git init`, before checkout), and `GitWorktreeService` create/remove. There is no "once ever" guarantee: successes are remembered per Worker process only (section 16C). GitVersion itself ignores the setting, so paths over 260 characters show an unresolved version.
- `LibGit2SharpConfigReader.TryGetString` returns the raw effective value (`insteadOf` is not expanded). It declines (native `git config --get` runs) for `GIT_CONFIG*` environment variables, linked worktrees (`commondir`), `config.worktree`, any `includeIf.*`, or a repository it cannot open.
- `AddSafeDirectoryAsync` runs `git config --global --add safe.directory` only when `CheckRepoSafeAsync` reports dubious ownership (exit 128 plus "dubious ownership" / "safe.directory"). Other failures log a Warning, change nothing and are probed again later. Successes are cached per process.

### 16B. Git ignore session

- One predicate, `IGitIgnoreSession.IsExcluded(path, GitPathKind)`: a file is excluded when untracked and `IsPathIgnored`; a directory when it has no tracked entries and `IsPathIgnored(path + "/")`. The tracked set comes from `repo.Index`, because libgit2 reports tracked paths as ignored, unlike `check-ignore`.
- Callers validate paths with `GitRepositoryPathValidator` (repository-relative, `/`); the session rejects anything else with `ArgumentException`.
- Consumers: `CsProjFileService` (sequential walk that skips `.git` and nested repositories, prunes excluded directories, sorts ordinally), `GitService.StageAndCommitAsync` and `GitCliRepositoryGitChangesService.StageAsync` (`SelectStageable`, then exactly one `git --literal-pathspecs add --pathspec-from-file`, never `-f`, no retry), and `WorkspaceFileSearchService`.
- No fallbacks: no `check-ignore` in production, no fail-open, no swallow-to-empty. A discovery failure throws `ProjectDiscoveryException`; Sync, `RepositoryStateProbe` and the post-push notification report projects as not probed, explicit refresh propagates the error, and persisted projects are never replaced with `[]`.

### 16C. Worker-side caches

All in memory, per Worker process; failures are never cached.

- `GitHooksLocationCache` (a field of `GitService`) replays the `rev-parse --git-common-dir --git-path hooks` answer under a SHA-256 fingerprint of the repository / git dir / commondir, the local, worktree, global, XDG and system config files, and the relevant environment (`HOME`, `USERPROFILE`, `XDG_CONFIG_HOME`, `PATH`, `GIT_CONFIG*`). Always native for an unknown layout, an unreadable config, or any `[include` / `[includeIf`.
- `GitVersionResultCache` (singleton, `maxEntries` = 256, LRU) wraps `GitVersionRepositoryVersionProvider`, keyed by repository + NonNormalize + commit SHA + branch (`/b`), validated by `GitVersionInputFingerprint` (HEAD, HEAD identity, refs except `refs/stash` plus `shallow`, GitVersion config files at the root, the tool from `dotnet-tools.json` or PATH, invocation flags and `GITVERSION*` environment). Only successes are stored, the fingerprint is re-checked after the run, concurrent identical requests share one run (a cancelled leader does not fail waiters). Bypassed for an unborn HEAD, a bare or unreadable repository, the tool not on PATH, or a config containing `UncommittedChanges`. Working-tree edits are not an input.
- `GetGitVersionAtBranchPoint` first lists `refs/remotes/origin/<parent>` (`git for-each-ref`, exact name). When it does not exist the command answers `success` with `parentOnRemote: false` and runs neither `git merge-base --is-ancestor` nor GitVersion: a missing remote branch is an answer, and `merge-base` against a missing ref would print a git fatal into the operation terminal.
- `GetGitVersionAtDefaultTip` versions the tip of `origin/<branch>` for the `branch` in its request (a Feature's parent, checked with `GitRefArgument.IsSafe` before git runs), else of the default branch.
- GitVersion with a branch (`RepositoryVersionOptions.BranchName`, used by `GetGitVersionAtBranchPoint` and `GetGitVersionAtDefaultTip`) runs `/b <branch> /c <sha> /nocache`: GitVersion's own disk cache ignores `/b` and `/c` and answers with the result for HEAD otherwise, and `/c` alone never changes the branch it versions (measured with GitVersion 5.12, `GitVersionAtBranchPointTests`). GitVersion does not fail when it cannot honor `/b`: without a local branch of that name it versions `origin/<branch>`, and when the commit is not in the local branch it versions the branch tip. `GitService` therefore refuses an answer for another commit (section 16D), and both commands refuse one for another branch (`GitVersionBranchPoint`). The values go into GitVersion's argument string, so they are checked first (`GitVersionArguments`: a full hex SHA, a branch name of letters, digits and `/ . _ - +`).
- `RepositoryConfigurationInitializer`: a bounded success set (`MaxRemembered` = 1024, cleared on overflow) and 32 stripe locks. Lock order: access lease first, then the stripe.
- `AddSafeDirectoryAsync` successes and the origin/HEAD repair attempts (section 5A) are also remembered per process.

---

### 16D. Every process stays in its repository

Each repository of a Workspace can lie inside the Workspace repository, and git started in a folder without a usable `.git` searches upwards and answers for the repository above it, or changes that one. `RepositoryBoundary` decides about every process the Worker starts, for `ICommandLineService` and `IBoundedProcessRunner` alike. Both decorators call it (`RepositoryAccessCommandLineService`, `RepositoryAccessBoundedProcessRunner`), so no caller can leave it out. It changes the environment of that one process, or refuses to start it.

- **The boundary.** A process with a working directory gets `GIT_CEILING_DIRECTORIES` with the parent of that folder in front of the value the Worker inherited. Git itself applies it, so there is no gap between a check and the action, and a git that another program starts (a target of `dotnet restore`, CodeGraph) is held too. When the folder is a link, the parent of its target stands there as well. An empty entry and the parent once more, unresolved, follow at the end, for a mapped drive that git resolves to its server path. A folder that is the root of a drive has nothing above it and gets no value.
- **The start folder** must be the root of a working tree: in a folder below it git finds nothing. For git with an argument list each `-C <folder>` in front of the subcommand moves it. A `-C` after the subcommand is copy detection, and the `-C` of another program is its own.
- **Inherited variables.** `GIT_DIR`, `GIT_WORK_TREE`, `GIT_COMMON_DIR`, `GIT_INDEX_FILE`, `GIT_OBJECT_DIRECTORY` and `GIT_ALTERNATE_OBJECT_DIRECTORIES` in the environment of the Worker reach no process. A value set for one call arrives, in `BoundedProcessRequest.Environment` or, for git, in `GitProcessEnvironmentAmbient`.
- **Refused**, as the result of a process that did not start (exit code -1, or `StartFailure`), with a message that says why: a folder whose parent path contains the list separator of the variable (`;` on Windows, `:` elsewhere; the name of the repository itself may have it), a link that cannot be followed, and a git command line in the string form with a `-C`.
- **LibGit2Sharp** needs none of this: `new Repository(path)` opens the given folder or fails.

GitVersion knows no boundary: without a usable `.git` in the folder it answers for the repository above and writes its cache there. So `GitService.GetVersionAsync` reads the commit first, with git: the one for `/c`, else the tip of the local branch for `/b`, else HEAD. Without a commit, or when it cannot be read, GitVersion is not started, and what git said is the answer. After the run the `Sha` in the output must be that commit. When it differs and no commit was asked for by id, the commit is read once more, because it can have moved; any other difference is a failure and not a version. What stays open: when `.git` goes away between the read and the start, GitVersion can still write its cache into the repository above; the answer is refused.

The boundary does not stop a program that goes to another folder on purpose. The self-update starts the installer past the runners, without a folder.

---

## 17. SignalR browser broadcasts

WorkspaceSyncHub events are invalidation signals.

A page connects to the hub through `WorkspaceSyncHubConnectionHelper`. `TryStartAsync` never throws and is not awaited by the Repositories and Actions pages. The Git Changes page does not use the hub. A failed first start is retried after 0.5 s, 2 s and 5 s (`StartRetryDelays`; automatic reconnect only covers a connection that was up once); the retries end when the page disposes the connection or cancels the token. One debug line records the outcome (`started`, `cancelled by dispose` or `failed`) with the attempt count and elapsed time. After the last failed attempt the page works without live updates until it is reloaded. Test anchor: `WorkspaceSyncHubStartTests`.

A browser handler generally:

```text
receives workspace/repository id
debounces
opens a fresh scope/query
reloads the persisted row(s)
updates UI
```

This avoids sending large domain graphs through browser broadcast events.

Current `WorkspaceSyncHub` events:

```text
ContextRepositorySynced(workspaceId, contextId, repositoryId)
ContextSynced(workspaceId, contextId)
ContextGitChangesUpdated(workspaceId, contextId, repositoryId)
RepositorySynced(workspaceId, repositoryId)       legacy
WorkspaceSynced(workspaceId)                      legacy
GitChangesUpdated(workspaceId, repositoryId)      legacy, special Workspace only
RepositoryError(workspaceId, contextId, repositoryId, message)   an empty message = the hook sync went well
```

The hook path (`SyncCommandHandler.CompleteAsync`) sends `ContextRepositorySynced` once per repository of a batch and then `ContextSynced` once, after the recompute. It sends the legacy `RepositorySynced` / `WorkspaceSynced` only for the special Workspace context. The file-version check does not broadcast when it runs inside a recompute (`deferDependencyRecompute`); the caller broadcasts once the recompute is whole. The Repositories page reloads a Feature grid on `ContextSynced` of its own context (debounced) and the special Workspace grid on `WorkspaceSynced`. The notification panel refreshes on `ContextSynced` and `WorkspaceSynced` only, one refresh per Workspace at a time. The Actions page listens to `ContextSynced` and `ContextRepositorySynced` of its own Feature context (the legacy pair for the special Workspace), and runs one GitHub polling loop per repository at a time: a sync that arrives during a loop asks for one more loop after it (`KeyedRerunGuard`). Many mutation paths (for example `WorkspaceStateRecomputeScope.CompleteAsync` and branch operations) still send `WorkspaceSynced` regardless of context, so context-aware listeners must filter by the selected context and treat `WorkspaceSynced` as a coarse invalidation.

---

## 18. Worker connection state

The App tracks Worker connectivity in `WorkerConnectionTracker`: `Connecting`, `Online`, `Offline`, `VersionMismatch`.

Operations that require local filesystem/Git access must fail clearly when no Worker is connected.

Read-only persisted UI may remain available even when the Worker is offline.

The tracker is a singleton. A component that calls `OnStateChanged` keeps the delegate in a field, subscribes only when it is interactive (not during prerender) and calls `RemoveStateChanged` in `Dispose`; the statically rendered `MainLayout` does not subscribe at all.

Commands go to the connection that connected last (`GetWorkerConnectionId`). When a restarted Worker connects before its old connection has closed, new commands therefore reach the new Worker, and the old connection's disconnect fails only the requests that were sent to it.

Such a change of connection leaves the state as it was, so the handlers of `OnStateChanged` are not called; the tracker raises `ConnectionReplaced` instead, and only then, so a subscriber of both hears every change once. A handler of either one that fails is logged and keeps no other one from being told. Whoever asks the Worker for something that lasts, or listens to it, subscribes to it: the Branch Activity bridge (sends the page a new status), the keeper of the watchers (renews and audits, section 9), `BranchHistoryHydrator` (section 9C) and the Changes page (loads the diff of the selected file if none is shown).

App and Worker are version-locked:

- The comparison lives only in `WorkerVersionPolicy`: trim, drop a leading `v`, drop build metadata after `+`, compare ignoring case. The pre-release label counts.
- While the state is `VersionMismatch`, `WorkerBridge.SendCommandAsync` refuses every command except `SelfUpdate` and `GetHostInfo`. The `SelfUpdate` payload (`installUrl`) is frozen so the update keeps working against any Worker version.
- Damaged install: at connect the Worker runs `WorkerInstallProbe` (loads the LibGit2Sharp native library once). On failure it sends `ReportInstallDamage` after `ReportSemVer`. `WorkerConnectionTracker.InstallDamage` then holds the reason for that connection, and `WorkerBridge` refuses every command except `SelfUpdate` and `GetHostInfo` with one reinstall message (the state stays `Online`; there is no capability flag). It clears when that connection closes. A torn extract otherwise leaves a failed type initializer cached in the Worker process, so each repository call would fail on its own.
- `IWorkerBridge.GetUnavailableReason()` lets an operation refuse before it mutates anything (Restore, Enable Workspace repository, the AI provider probe, `FeatureFolderCleanupService`).
- The self-update ends only when a Worker reports the same product version.
- A Worker counts as `Online` until it reports its version, which happens a moment after it connects.
- There are no per-feature Worker capability flags; a new Worker command ships with the matching App.

`Online` transitions trigger `WorkspaceFeatureReconciler` (section 5E), the pending-delete sweep (section 5D), and the Git Changes keeper's watcher renewal pass followed by an audit scan of every active context (section 9A).

---

## 19. Error handling model

Multi-repository operations frequently produce partial failures.

GrayMoon therefore preserves:

```text
page-level error
repository-level error
dependency-level error
operation result
```

A single repository failure should not erase successful state from other repositories.

Application `OperationResult` can carry repository and level error dictionaries, and a typed `OperationOutcome` (per target and per step, with reason codes; `06-developer-extension-guide.md` section 4).

Feature operations (Create, Remove, Repair, Rollback, Reconcile) log through `FeatureOperationLog`: one Information started line and one finished line with `WorkspaceId FeatureId ContextId FeatureName DurationMs Outcome Error`, stage lines (`FeatureStageFinished`), per-repository timing, and a Warning per failed repository.

---

## 20. Concurrency rules for contributors

When adding a new operation:

1. determine whether it is read-only or mutating;
2. decide whether Workspace mutation exclusivity is required (structural, context, or lock-free like section 3A);
3. define bounded concurrency (section 5B);
4. define dependency ordering if needed;
5. define cancellation propagation;
6. define persisted result/state;
7. define one batch recomputation boundary;
8. define browser invalidation;
9. avoid duplicate polling if hooks/watchers already provide a trigger.

SQLite writer rules:

- Every connection has `busy_timeout=5000`, `foreign_keys=ON` and `synchronous=NORMAL` (`SqliteConnectionPragmasInterceptor`); the connection string sets `Default Timeout=5` and `Foreign Keys=True` and no shared cache; startup sets WAL and `synchronous=NORMAL`.
- Writers wait for each other in one first-in-first-out line (`DatabaseWriteGate`); every write of an `AppDbContext` takes its lease by itself, and after startup SQLite refuses a write without it. A wait ends after 30 seconds with an error that names the holder. The rules are in 03, "Write discipline (one write lease)".
- Take other locks before the write, never write through a second context inside a transaction, and keep transactions short: no Worker, git, network or hub call while one is open.
- Keep Worker, git and HTTP work parallel, and give each parallel task its own factory context, or collect results and persist once. Never share an `AppDbContext` across tasks and never capture a circuit `AppDbContext` in `Task.Run`, `WorkspaceOperationRunner` or `BackgroundJobService` closures.
- Mutate, then one `SaveChanges`; never `SaveChanges` in a loop.

Worker rules:

- Any new Worker code that launches a process goes through `ICommandLineService` / `IBoundedProcessRunner` (already wrapped by the access broker). Any new LibGit2Sharp open or long-lived handle takes an `IRepositoryAccess` lease or registers an `IReleasable`, and honours `Yield`.
- Process-count tests (`GitServiceFewerProcessesTests`, `GitHooksLocationCacheTests`) are a contract.

---

## 21. Known gaps

- No dedicated Worker lane for worktree create/remove: they share the main pool with hook notify jobs, which are taken after them. `GetHeadCommits` concurrency is the constant 8, independent of `MaxParallelOperations`.
- Only `SyncRepositoryCommand` uses the LibGit2Sharp snapshot; hook syncs, commit counts, branch refresh and Git Changes status use the CLI. Linked-worktree config reads always go native.
- `FetchAsync` is always `fetch origin --prune --tags`; there is no narrower fetch policy for Sync.
- A fetch (`FetchAsync` and `FetchMinimalAsync`) that fails with "cannot lock ref" / "unable to update local ref" runs once more (`GitService.RunFetchRetryingRefLockRaceAsync`). Another git process, typically a `git pull` outside GrayMoon whose checkout fired the hook, updated the same ref at the same time; the second run finds the ref up to date. A second failure is reported.
- A replaced Worker connection (section 18) reaches only the subscribers of `ConnectionReplaced`. It starts no Feature reconciliation and no pending-delete sweep; they run at the next `Online`, a sweep also when a Workspace is opened or a retry is armed. The AI menus of the Changes page and of the pull request dialog are not read again, so a read that failed with the old connection leaves the menu empty until a later read.
- The watcher does not filter ignored build output; it drops only `.git` and nested repositories.
- The App has no single-flight for Worker install / `SelfUpdate`; the `Global\GrayMoonWorkerInstall` mutex in the install script is the guard.
- Update and Push does not re-check default-branch state per level (see `02-system-architecture.md` section 17); a connector token that goes bad between runs is only noticed when a call fails (plan: `docs/todo/ideas/connector-token-failure-handling.md`).
- A remote default branch switched to an already existing branch is not detected by origin/HEAD repair.
- Git Changes snapshots are full-list end-to-end on the Worker-to-App side: full porcelain status, full snapshot SignalR payloads (a 50K-path repository is about 8.9 MiB against the 10 MiB receive cap) and full SQLite replace. The circuit side is paged and virtualized. Details in `07-git-changes-projection-and-tree.md` section 9; follow-ups in `docs/todo/ideas/git-changes-large-changeset-scale.md`.
