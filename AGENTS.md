# AGENTS.md

Rules for AI coding agents working in this repository. How the code works today is described in `docs/architecture/`.

## Start here

- **Never run `git commit` or `git push` (or stage, tag, amend, or open a pull request) unless the user explicitly asks for that exact action in the current message.** Requests like "update the README", "fix it" or "let me build it" are not requests to commit or push. Leave the working tree's changes uncommitted.
- A work authorization the person approved on the Agents page is that request for commit, push and pull requests, through `gm_` tools, in that Feature, until it ends. In a Feature a commit needs no request when `access` in `gm_workspace_status` holds `commit_in_features` or `commit`: commit after each finished step whose tests pass, with one `gm_changes_commit` call for all repositories and one concise message. When several agents work under a lead, only the lead commits, and it leaves out repositories another agent is still writing to. In a Feature a push and its pull requests need no request either when `access` holds `push` and the person asked for the work to be delivered. In the main checkouts every commit, push and pull request still needs the explicit request. Merge keeps its own approval. Raw `git commit`, `git push` and `gh` merges are never used. An explicit request, a work authorization and, in a Feature, that permission decide whether an agent may commit or push; the `gm_` tools are how it is done, in a Feature and in the main checkouts. An explicit request does not allow raw `git commit`, `git push` or a `gh` merge. When no `gm_` tool can do the requested action, stop and say so.
- No AI attribution: no `Co-Authored-By` line and no "Generated with" line in commits, pull request bodies or squash messages.
- **No Python.** Do not use Python: never run `python`, `python3`, `py` or `pip`. Use PowerShell 7 (`pwsh`) or Node.js for scripting.
- GrayMoon ships, installs and checks no agent skills or plugins. They live in GrayMoon.Skills, and each AI tool installs them with its own plugin manager. The one link is `McpToolContract.Version`.
- Workspace rules (delivery, PLAUSIBLE, layout) are in `../AGENTS.md`; read it when the session started in this folder.

Each section named here holds rules that exist because of a real defect. Read the matching section before touching that area:

| Working on | Section in this file |
|---|---|
| Anything that reads or writes the database | "DbContext handling", "Database schema changes", "Migrations" |
| Feature / worktree data, per-repository state | "Feature-context scoping" (`WorkspaceRepositoryStateWriter` is the only writer of per-context state) |
| Which repositories a Feature has, an operation on its repositories | "Feature membership" |
| Blazor pages, modals, job bodies, hubs in components | "Blazor page jobs: page state only on the dispatcher" |
| DI registrations, events, singletons | "Service lifetimes and event subscriptions" |
| Sync, merge, unlink, remove, rollback, backup | "Destructive and merge operations" |
| Orchestrators, wait loops, cancellation, queues | "Failures, cancellation and waiting" |
| Worker commands, hook listener, process launch, git | "Worker: input, processes and git" |
| Middleware, endpoints, secrets, AI prompts, downloads | "Trust boundaries (App)" |
| Any `.razor.css`, `wwwroot/app.css` or `wwwroot/css/*.css` | "CSS: scoped and global stylesheets" |
| Where code runs, Docker and Desktop mode, a new Worker command | "Processes and deployment modes", "App and Worker are version-locked" |
| Workspace type, versioning mode, CI provider | "Workspace profiles and capabilities" |
| Update, push and Prepare Workspace order | "Orchestrators" |
| Callouts, toasts, the message corner, a missing Worker | "Messages and the Worker card" |
| CodeGraph, GitHub polling, Git Changes, AI text, the filter box, Documents | "Rules of single features" |

## Processes and deployment modes

Two processes, GrayMoon.App and GrayMoon.Worker: `docs/architecture/02-system-architecture.md`.

1. **Never combine the two processes.**
2. **The App never touches the local filesystem and never runs git
   directly.** It sends a command to the Worker. In Docker the App cannot see
   the developer's folders. Its own files (database, key file, Worker secret,
   backups) are the only exception.
3. **The App never runs git or an AI CLI for AI text either.** The Worker
   finds the CLIs, collects the diff evidence and runs the CLI
   (`GetAiProviders`, `CollectGitEvidence`, `GenerateAiText`).
4. **There are exactly two ways to deploy the App, and they never mix.**
   Docker: the App alone in a container, used from a browser; Desktop is not
   part of it and never connects to a container. Desktop: GrayMoon.Desktop
   always starts its own App child process. Desktop never attaches to an App
   it did not start, local or remote.
5. **Code reachable in Docker mode must not assume that the App and the user
   share one machine, one user or a loopback address, and must not depend on
   Desktop being present.** Only Desktop-only code may assume that the App and
   Desktop share one machine, one user and a loopback address:
   `/hubs/desktop`, `DesktopNotificationHub`, what `Program.cs` does under
   `isDesktopMode`, native launch and "Open in". In Docker mode a send through `IHubContext<DesktopNotificationHub>` reaches no
   one, by design.

## App and Worker are version-locked

While the versions differ, `WorkerBridge` refuses every command except
`SelfUpdate` and `GetHostInfo` (`WorkerVersionPolicy`).

1. **Never change the `SelfUpdate` payload (`installUrl`).** It is what lets
   the App update a Worker of any older version.
2. **Do not add per-feature Worker capability flags.** A new Worker command
   ships with the matching App.
3. An operation that must not start without a usable Worker checks
   `IWorkerBridge.GetUnavailableReason()` and refuses before it changes
   anything.

## DbContext handling (do not skip this)

This has caused real production-visible bugs twice: a bulk PR merge threw
`System.InvalidOperationException: A second operation was started on this context
instance before a previous operation completed`, and the failure left the shared
`AppDbContext` unusable for the rest of the browser tab - including the unrelated
Git Changes page, which then failed to load with
`System.ObjectDisposedException: Cannot access a disposed object. Object name:
'SQLitePCL.sqlite3'`.

### Why this happens

`AppDbContext` is registered as **scoped** (`GrayMoonServiceRegistration.cs`, built from
`IDbContextFactory<AppDbContext>`, because `AddDbContext` and
`AddDbContextFactory` together fail on EF Core 10). In
GrayMoon.App, a Blazor Server **circuit is one browser tab**, and a circuit is one
DI scope. That means:

- Every component in that tab that does `[Inject] private AppDbContext DbContext`
  gets the **same instance**.
- `AppDbContext`, like any EF Core `DbContext`, is **not thread-safe** and does not
  support two operations running on it at once, even two different `await`ed calls
  from two different places in the same tab.
- If anything throws while the shared instance has an operation in flight, that
  instance can be left in a broken/disposed state for the **rest of the tab's
  lifetime**, not just for the caller that broke it.

### The rule

1. **Never inject `AppDbContext` directly into a Blazor page/component
   (`[Inject] private AppDbContext DbContext`).** Inject
   `IDbContextFactory<AppDbContext>` instead and create a short-lived context per
   operation:
   ```csharp
   [Inject] private IDbContextFactory<AppDbContext> DbContextFactory { get; set; } = default!;

   await using var db = await DbContextFactory.CreateDbContextAsync(cancellationToken);
   var thing = await db.SomeTable.AsNoTracking().FirstOrDefaultAsync(...);
   ```
   `WorkspaceGitChangesReadService` and `WorkspaceGitChangesWriteQueue` are the
   in-repo reference examples of this pattern.

2. **Any repository/service method that calls `SaveChangesAsync`, or that is ever
   invoked concurrently (from `Task.WhenAll`, a `SemaphoreSlim`-bounded fan-out, or
   similar), must use `IDbContextFactory<AppDbContext>` and create its own context
   for that call.** Do not accept an injected scoped `AppDbContext` in a class whose
   methods can run in parallel with themselves or with each other. This is what
   broke bulk PR merge: `WorkspacePullRequestService.MergePullRequestsAsync` fans
   out merges with a bounded semaphore, and each parallel branch persisted through
   the same scoped `AppDbContext` via `WorkspacePullRequestRepository`.

3. **Background/fire-and-forget work that can outlive the page (auto-poll loops,
   `Task.Run` bodies) must resolve its own DI scope**
   (`IServiceScopeFactory.CreateAsyncScope()`), not reuse the circuit-scoped
   instance injected into the page. A multi-step background operation whose
   earlier steps rewrite rows takes a fresh scope and context per step (the
   Update and Push push lane does this per level). `WorkspaceActions.AutoRefresh.cs`'s
   `RefreshRowAsync` is the in-repo reference example - see its comment for why.

4. A plain scoped `AppDbContext` field used only for simple, one-at-a-time reads in
   a service that is never fanned out is fine and does not need to change - do not
   rewrite working call sites that do not match rule 2 or 3 just to be thorough.

### One writer at a time

Every write of an `AppDbContext` waits for one write lease
(`Data/DatabaseWriteGate.cs`, taken by `DatabaseWriteInterceptor`); a
transaction holds it until it ends, and every other write of the App waits
meanwhile. Callers do not take it. Do not add a retry or a longer timeout for a
failed write.

- **Short transactions.** Load, compute and call others (Worker, git, network,
  hub) outside the transaction; inside it only read what the decision needs, and
  write. Do not save on a context while a query on it is still being read:
  SQLite refuses that when another writer committed in between, and no lease
  helps. Open every explicit transaction with `using`.
- **Lock order.** Take any other lock first, the lease second, and never open a
  second context to write while holding the lease: that write waits for itself
  and fails after 30 seconds. The projection gate comes before the transaction
  and is refused inside one.
- **No write around the lease.** After startup SQLite refuses it
  (`query_only`), so raw ADO.NET writes do not work.
- **Page code never calls the blocking store forms.**
  `OperationCoordinator.RequestCancel` and `OperationHoldStore.Place` block
  their thread until the hold is written. Pages and code a circuit waits on
  await `RequestCancelAsync` and `PlaceAsync`: blocked on the circuit thread,
  the wait can be for a transaction of that circuit, which then cannot go on.
  `HumanOnlyDecisionConventionTests` lists who may call the blocking forms.
- A test of the lease or of writers waiting uses a WAL database file with the
  App's options; in-memory test databases have no lease.

Details: `docs/architecture/03-data-model-and-persistence.md`, "Write
discipline (one write lease)".

### Read, decide, save: another writer may be first

A second defect of the same family (2026-11-26, Return to Default failed with
`DbUpdateConcurrencyException`): a method reads a row, decides from it (add,
update, remove) and saves, while another scope does the same to the same row.
The hook sync queue, operations and the polling of every open tab all write at
once, and each has its own context.

- A new "read, then add if missing / update / remove" on a table that more
  than one path writes handles the lost race: wrap the whole read-decide-save
  in `DbWriteConflict.RetryAsync` with a factory context created inside the
  delegate.
- On the scope's `AppDbContext` never clear the tracker to retry: settle only
  the row that collided (detach it, read the stored row, apply your values).
  See `AppSettingRepository.SetValueAsync` and `ContextStateRowSave`.
- Never catch `DbUpdateException` without checking `DbWriteConflict.IsLostRace`
  and never swallow it without repeating the write.
- A failing test stages the race with a second context that writes between the
  read and the save (a `SaveChangesInterceptor`), without sleeps.

The table of writers and how each is covered is in
`docs/architecture/03-data-model-and-persistence.md`, "Two writers of one row".

### Before merging a change that touches `AppDbContext` usage

- Grep the class for every `Task.WhenAll`, `SemaphoreSlim`, or
  `IServiceScopeFactory.CreateAsyncScope()` call and check whether a
  DbContext-touching method sits inside that fan-out.
- If a Blazor page injects `AppDbContext` directly, treat that as a defect to fix
  as part of the same change, not a followup - it is a silent hazard for every
  other feature sharing that circuit, not just the one you are working on.

## Database schema changes

Every schema change needs the `AppDbContext` model update **and** a new guarded,
idempotent `Migrate*Async` method appended to `Migrations.StrictSteps` with the
next free version number (tracked in SQLite `PRAGMA user_version`; each step runs
in its own transaction). Never edit, renumber or delete a shipped step, and never
add to the legacy baseline (`RunLegacyBaselineAsync`). Pre-release is not an exception: everyone's existing
`graymoon.db` needs it. `EnsureCreated()` only builds a brand-new file and never
alters an existing one, so a change without a step throws `no such table` or
`no such column` for everyone who already has a database.

- **A new column is nullable or has a default value.**
- **EF Core generated migrations are not used.** `Data/Migrations/` holds only
  a README.
- **Where it goes:** the model in `Data/AppDbContext.cs`, the step in
  `Migrations.cs`. Feature context tables go in `Data/AppDbContext.Features.cs`
  and `Migrations.Features.cs`. A larger step may have its own partial file
  `Migrations.<Name>.cs`.
- **Signature:** `public static async Task MigrateXxxAsync(AppDbContext
  dbContext, ILogger? logger = null)`. **Entry:** for example
  `(11, "Short name", dbContext => MigrateXxxAsync(dbContext))`, with the next
  free number.
- **Guard every statement** with `pragma_table_info` / `sqlite_master` checks or
  the helpers `AddNullableTextColumnIfMissingAsync` and
  `AddNullableIntegerColumnIfMissingAsync`. A new database starts at
  `user_version` 0, so every step also runs on a schema that already has the
  change.
- **No try/catch inside a `Migrate*Async`.** The failure must reach
  `RunStrictStepAsync`, which rolls the step back and stops startup.

The runner, the backup and the list of steps are in
`docs/architecture/03-data-model-and-persistence.md`, "Database creation and
migrations".

## Feature-context scoping (worktree Features)

This has caused a real cross-context data-corruption bug: a Feature's dependency
sync recomputed `DependencyLevel`/`Dependencies`/`UnmatchedDeps` from a project
graph that silently mixed every context's rows together, then wrote the single
result onto the special Workspace's own `WorkspaceRepositoryLink` row - so simply
running Update inside a Feature visibly changed the Workspace's own Dependencies
grid.

### Why this happens

A `WorkspaceRepositoryLink` row is shared by the whole workspace (one row per
repo, no context column). A Feature's *own* view of that repo's git/dependency
state lives in a separate `WorkspaceRepositoryContextState` row (one per
`(WorkspaceFeatureContextId, WorkspaceRepositoryId)`), plus context-scoped
sibling tables for PRs, Actions, and Git Changes. `WorkspaceProject` rows also
carry a `WorkspaceFeatureContextId` column. Any query or write that touches one
of these tables **filtered only by `WorkspaceId`** (no context filter) either
mixes every context's data into one answer, or persists onto the wrong row.

### The rule

1. **Any new or edited query/command that reads or writes
   `WorkspaceProject`/dependency stats/`GitVersion`/PR/Actions/Git-Changes data
   for a repository must take a `WorkspaceFeatureContextId?`/`bool
   isSpecialWorkspace` pair** (or an equivalent contextId), not just
   `workspaceId`. Follow the existing convention: omitting the context (or
   passing `isSpecialWorkspace: true`) must reproduce the pre-Feature legacy
   behavior exactly - read straight off the shared `WorkspaceRepositoryLink`/
   `WorkspaceProject` rows.
2. **For a Feature context, read/write the context-scoped table
   (`WorkspaceRepositoryContextState` et al.), never the shared link/row.**
   Never fall back to the Workspace's own value when a Feature has no context
   row yet - the correct answer is "unknown"/`null`, not "borrow the
   Workspace's". `WorkspaceRepositoryLinkListQueryService.Project(...)` and its
   `ApplySort`/`ApplyKeyset`/`GetIndexAsync`/`GetRepositoryIdsAtLevelAsync`/
   `GetGitVersionNameMapAsync` siblings are the in-repo reference examples of
   this "special Workspace reads the link, Feature reads-or-nulls the context
   state" branch.
3. **Only mirror a write onto the shared `WorkspaceRepositoryLink`/
   `WorkspaceProject` row when the context actually is the special Workspace.**
   A Feature's recompute/sync must never touch those shared rows -
   `RecomputeAndPersistRepositoryDependencyStatsAsync` is the in-repo reference
   example (get-or-create the context state row, mirror onto the link only for
   `isSpecialWorkspace`).
4. **Any dictionary/lookup keyed by something that isn't globally unique across
   contexts (e.g. `(RepositoryId, ProjectFilePath)`) must include the context id
   in the key**, or two contexts' rows for "the same" project path silently
   collide and one overwrites the other.
5. When adding a context-aware overload to an existing method, **grep every
   existing call site and update the ones that already have a `contextId` in
   scope** (e.g. a Blazor page's `_selectedContextId`/`_isFeatureContext`
   fields) - a half-migrated method (data layer accepts a context but no caller
   passes one) is a silent no-op fix, not a real one.

6. **`WorkspaceRepositoryStateWriter` is the only writer of per-context
   repository state.** Do not set `BranchName`, `CheckedOutTag`,
   `BranchHasUpstream`, sync status or sync error on a
   `WorkspaceRepositoryLink` directly from a push, commit-sync, bookkeeping or
   UI path. Post-operation bookkeeping (upstream probe, remote-branch rows,
   commit counts, the tag-pinned check) reads branch and tag from the context
   the operation ran in, not from the shared link. This is what
   `WorkspacePushService` post-push bookkeeping and
   `WorkspaceCommitSyncHandler.SetSyncStatusErrorAsync` got wrong (review
   2026-11-10, finding 2).
7. **UI that summarises repositories for a context (notification panels,
   warnings, counters) queries by workspace and context.** Do not compute it
   from a capped display list (for example the 100-capped `n.Repos`) or from
   special-Workspace link columns when the context is a Feature.

8. **A state write that says it read the checkout reports the commit it read.**
   A snapshot with `IdentityProbed` carries `HeadCommit` (blank only for a
   repository with no commits, which clears the stored one). The file-version
   check and the effective version decide from
   `WorkspaceRepositoryContextState.HeadCommit`, so a write that moved the
   branch and kept the old commit makes both wrong without any error. A Worker
   command that moves HEAD with hooks off returns the state it left behind,
   also when it fails after the move; the App stores it. Never build a
   snapshot from the readable fields of a response and mark groups as probed by
   guessing: App and Worker are version-locked, and a response without `State`
   read nothing. The file-version check never calls `GetHeadCommits`: a commit
   that is not stored becomes a "not checked" row, which counts as out of
   date. Only the update reads the commit from the checkout
   (`UpdateAllVersionsAsync`; `DependencyUpdateOrchestrator` reads the commits
   its tokens name once at its start, stores them through
   `WorkspaceRepositoryStateWriter.WriteHeadCommitsAsync` and stops when one
   cannot be read).
9. **Order two reports by evidence, never by arrival.** A snapshot the Worker
   captured first can reach the App last. `RepositoryStateFreshness.Evaluate`
   decides what of a waiting snapshot may be applied (operation start times,
   and the Worker's capture stamps); use it, do not compare timestamps of
   your own. Branch lists and tags belong to the repository and are shared by
   every context of a Workspace; what is checked out belongs to one context.
   When the order of two reports is not known, ask `IRepositoryStateReconciler`
   for one read of that repository.
10. **A hook is a hint, not a journal.** Hook syncs are dropped while the
    Worker is disconnected and do not survive an App restart. Stored commit
    and branch are repaired by `RepositoryStateDriftMonitor` from the Git
    Changes audit; never add a stored fact that only a hook can refresh.
11. **A new step of the hook sync goes in the right half.** In
    `SyncCommandHandler` put a per-repository step in `ApplyAsync` and a
    per-context step in `CompleteAsync`, which runs once for a run of
    notifications of one context. See "Hook sync batches" in
    `docs/architecture/04-runtime-communication-and-concurrency.md`.
12. **Do not read a new Feature's effective versions for a decision without
    `EffectiveVersionStartCheck`.** Create Feature ends before they are known;
    `FeatureVersionStage` resolves them in the background, and the start check
    waits for it.
13. **Only the Versions page changes `versionFiles` in `graymoon.json`.** It
    calls `WriteVersionFilesAsync`, which replaces only `versionFiles`, with the
    hash of the content it compared. When file and database differ, save,
    removal of a configured file and Update are refused until the user chose
    one (`CheckVersionFilesAsync`). Every other authoritative write keeps the
    section of the existing file.

### Feature membership

A Feature can have only some of the repositories of its Workspace.

1. **`FeatureMembership` is the only code that decides which repositories a
   context has.** Do not list `WorkspaceRepositories` by `WorkspaceId` for a
   Feature, and do not read `WorkspaceFeatureRepositories.State` for an answer
   of your own.
2. **Work on many repositories takes the members and leaves the others out.
   Work on one named repository is refused** with
   `RepositoryNotInFeatureException` before anything reaches the Worker.
   Never use the main checkout or a calculated folder in its place.
3. **An absent repository is not an error.** Nothing repairs it, counts it or
   adds it by itself, also not when a member depends on it.
4. **`Pending` never was a member and refuses nothing; `NeedsRepair` was one
   and can hold work,** so merge, publish and Update of the whole Feature are
   refused until Repair has run.

The steps for a new operation:
`docs/architecture/06-developer-extension-guide.md`, section 20A, the
paragraph "Which repositories a context has".

### Before merging a change that touches Feature/worktree data

- Grep the table/column you changed for every other query or write that reads
  it without a context filter - a "context-scoped write, workspace-scoped read"
  (or vice versa) split is exactly the shape of bug this section exists to
  prevent.
- Add a test that seeds a Feature context whose `WorkspaceRepositoryContextState`
  (or equivalent) is deliberately different from the shared link/row, and
  assert the context-scoped read/write actually used the context data, not the
  link - see
  `WorkspaceRepositoryLinkListQueryServiceTests.Feature_context_sort_keyset_and_level_grouping_use_context_state_not_shared_link`
  for the pattern.

## Tag-pinned repositories are never part of mutating operations

A repository checked out on a tag (Workspace tag pin in `graymoon.json`, or any
`CheckedOutTag` / `IsOnTag`) must not be included in Push, Sync Commits, Update
Dependencies, Return to Default, Prepare Workspace branch work, bulk Merge PRs...
return-to-default follow-ups, or any similar mutating multi-repo operation.

1. **Ask the policy, do not read the tag** - whether an operation may run on a
   repository is decided by `RepositoryOperationPolicy`
   (`GrayMoon.Application/Repositories/Policy`). Code that holds rows uses the
   `Allows(operation)` extensions; a service that loads its own rows uses
   `IWorkspaceRepositoryOperationPolicy` (`PartitionAsync` for a set,
   `EvaluateAsync` for one repository); a database query uses
   `RepositoryOperationPolicyExpressions`. Do not write `!wr.IsOnTag` or compare
   `CheckedOutTag` for an eligibility decision: `RepositoryPolicyConventionTests`
   fails. A new operation gets a value in `RepositoryOperation` and a row in the
   rule table. UI tips such as "Repositories checked out on a tag will not be
   affected" match this rule.
2. **Service paths leave tags untouched** - if a tag id still reaches an
   operation, skip it (do not mutate, do not fail the batch for that reason).
   Return to Default classifies `IsOnTag` as excluded, not blocking
   (`ClassifyRepository`, unattended batch, `ExecuteReturnToDefaultAsync`).
3. **Exceptions** - switching onto a tag (which records the pin) and leaving a
   tag through GrayMoon Switch Branch / checkout are intentional.

See `docs/architecture/06-developer-extension-guide.md` section 11 and
`docs/architecture/05-user-capability-reference.md` (tagged repositories /
Return to Default).

## Read only repositories are never written by GrayMoon

A Source repository can be read only in a Workspace (`WorkspaceRepositoryLink.IsReference`;
in a Feature a snapshot, `WorkspaceFeatureRepository.IsReferenceSnapshot`). GrayMoon
fetches, pulls (fast-forward only) and syncs it and reads its projects, and never
commits, pushes or updates it. The Workspace repository is never read only. User-facing
text says "read only" (no hyphen); identifiers say `Reference`, never `ReadOnly`.

1. **Same policy as tags** - ask `RepositoryOperationPolicy`; do not read
   `IsReference` or `IsReferenceSnapshot` for an eligibility decision. The rule
   table has a column for each state; a new operation needs all of them, plus
   `AllowedWhenArchived` when the provider would reject it for an archived
   repository (today only Push).
2. **Skip in bulk, refuse for one** - an action on several repositories leaves
   a read only repository out and returns it in `Skipped` with the reason
   (`RepositorySkipSummary` builds the one sentence the user sees). An action on
   one named repository is refused with the policy message. A skip is never a
   failure and never silent.
3. **Enforce in the service** - a check in a page or dialog alone does not
   protect REST and background callers.
4. **Mode changes go through `IWorkspaceReferenceOperations`** - never set
   `IsReference`, `SharedIsReference`, `LocalIsReference` or the
   `ReferenceDefault` columns directly; `WorkspaceReferenceProjection` is their
   only writer. The facade takes the structural Workspace lock and runs the
   activation check (unpushed commits in the Workspace checkout or a Feature
   worktree refuse the change) for every repository that becomes read only on
   this computer, whichever file makes it so. Scope `Local` writes
   `graymoon.local.json` first, then the database, then reconciles; scope
   `Shared` writes the database, then `graymoon.json`, then the recorded branch
   and commit. A local choice wins; `graymoon.json` is built from the shared
   columns only. See "This computer's settings" in
   `docs/architecture/03-data-model-and-persistence.md`.
5. **Recording never fails the cause** - the branch and commit of a read only
   repository are recorded after a mode change, a pull or a manual switch in
   the special context: in `graymoon.local.json` when a local override makes it
   read only, else in `graymoon.json`
   (`SetRepositoryReferenceRevisionsAsync`). A failed write is reported and the
   pull or switch still succeeds. Nothing is recorded from a Feature.
6. **Features** - a snapshot has no Feature branch; every checkout in it is
   refused by the Feature guard. Do not convert existing Feature rows when a
   Source becomes read only later.

See `docs/architecture/05-user-capability-reference.md` (the operation table)
and `docs/architecture/06-developer-extension-guide.md` section 11 (checklist
for a new operation).

## Rules from the 2026-11-10 code review

Every rule below comes from a confirmed defect of that review. The finding
number is in brackets; `docs/code-review/2026-11-10-fix-summary.md` (workspace
root) lists each fix by that number. Follow them in new code and when
editing nearby code; do not copy an existing violation because "the file
already does it".

### Blazor page jobs: page state only on the dispatcher

A job body (`StartJob`, `StartPageJob`, `StartWorkspaceJob`, any `Task.Run`)
runs on the thread pool while the dispatcher may be rendering the page.

1. **Never assign or mutate page fields that the markup reads from a job
   body** - collections such as `_slots`, `_linkByRepoId`, `prByRepositoryId`,
   `repoSyncStatus`, or any status dictionary. Load on the job thread into
   locals or a snapshot object, then apply it inside `InvokeAsync` /
   `SafeInvoke`. The apply step checks `_disposed` and the context generation
   first. [4, 14]
2. **A reload helper that a job awaits must be a load step plus a dispatcher
   apply step.** Do not make it "safe" by catching `InvalidOperationException`
   around a swap done on the job thread; that hides a broken circuit. [4]
   Copy `RefreshFromSync` (`ReloadWorkspaceDataFromFreshScopeAsync`): "Page
   jobs and cancellation" in
   `docs/architecture/04-runtime-communication-and-concurrency.md`.
3. **Capture the context before the job is queued.** Write
   `var contextId = RequireSelectedContextId();` (and the context generation)
   before `StartJob`, and use the captured values inside. Never call
   `RequireSelectedContextId()` inside a job lambda or inside a
   `ScopedExecutor.ExecuteAsync(svc => ...)` lambda that runs in a job: the
   user can change `?context=` mid-job and the job then targets another
   context's branches. Drop the result when the generation changed. [13]
   `WorkspacePageJobDisciplineTests` checks this.
   The same applies to an event handler that awaits without a job: read the
   context (and `_selectedContextId` / `_isFeatureContext`) before the first
   `await`, never after it.
4. **A running job must never touch page-owned disposables.** `Dispose()` of
   the page runs on navigation while the job goes on, and an
   `ObjectDisposedException` faults the whole rest of the job (an Update and
   Push then never pushes). Every page method a job body calls after its git or
   Worker work checks `_disposed` at entry and tolerates
   `ObjectDisposedException`; `ReloadWorkspaceDataAfterCancelAsync` is the
   reference example. The full story is in "Job terminal, queue state and the
   overlay" in `docs/architecture/04-runtime-communication-and-concurrency.md`.
5. **Do not gate one-time setup on `firstRender` when it needs loaded data.**
   The first render happens at the first `await` in `OnInitializedAsync`,
   before the data is there, so `if (firstRender && workspace != null)` never
   runs. Start hub connections and background refresh at the end of the load,
   or on any render while the connection is still null and the data is
   present. [5]
6. **Check that a job actually started.** `StartJob` / `StartWorkspaceJob` can
   return the handle of another running operation, or refuse. The service
   then shows the tab a warning toast itself, so do not add another one. A
   caller without an `IsJobRunning` guard must check the result and must not
   report "running" or "completed" for work that was dropped. [12]
7. **Every async load that can be restarted needs a generation guard and its
   own `CancellationTokenSource`.** Reopening a modal, changing a parameter
   (`RunId`), or typing a new search cancels the previous load and ignores its
   late result; a newer request is never silently dropped while an older one
   is in flight. `DebouncedQueryLoader` is the reference example.
   [28, AddFilesModal, GhaWorkflowLiveTerminal]
8. **Background loops in components catch every exception, log it, and keep
   going or stop cleanly.** Catching only `OperationCanceledException` lets
   one fault end the loop for good. `DisposeAsync` never rethrows a stored
   loop fault. [GhaWorkflowLiveTerminal]
9. **JS interop from render or dispose handles `JSDisconnectedException` and
   `InvalidOperationException`**, and is not called on every render when
   nothing changed. Focus an element once (first render or on open), not on
   every render. [LoadingOverlay, Workspaces.razor]
10. **Every submit path of a modal uses the same guard.** Enter, the button,
    and each mode (Save, Delete) share one "already submitting" check; a
    validation that exists on one tab exists on every tab that performs the
    same action. [ConnectorModal, SwitchBranchModal]
11. Start a page's workspace-sync hub through
    `WorkspaceSyncHubConnectionHelper`, not a hand-rolled `StartAsync`.
12. **Wrap the `Task.Run` body of a job with
    `using var _ = TerminalSinkContext.Use(handle.Terminal);`.** That is how
    Worker output reaches the job's terminal. `BackgroundJobService` and
    `WorkspaceOperationRunner` already do it for the jobs they start.
13. **Do not lower a dialog's z-index by hand while a job runs, and do not add
    a full-viewport variant of the overlay.** `LoadingOverlay` covers the page
    region only (below the top bar, right of the sidebar) and its
    `--z-loading-overlay` is already above dialogs and below toasts.
14. **Size dialogs against `var(--modal-vh)`, not `100vh`.** Dialogs that are not
    centered open below the top bar, so they have less than the viewport.
15. **`WorkerQueueStateService.HasWorkspaceJobsPending(workspaceId)`** is
    available for disabling Workspace actions while the Worker queue is busy.
    No page uses it today.
16. **`BackgroundJobOverlay` is keyed per exact URL path; that is intentional,
    do not "fix" it.** See "Job terminal, queue state and the overlay" in
    `docs/architecture/04-runtime-communication-and-concurrency.md`.
17. **Do not disable Blazor enhanced navigation (`data-enhance-nav="false"`)
    to work around a page bug.** It makes the link a full page load, which ends
    the circuit and every `BackgroundJobService` job in it, whichever page
    started it. Fix the bug under normal navigation.

### Service lifetimes and event subscriptions

1. **A singleton never holds per-circuit or per-user state.** One browser tab
   is one circuit; state in a singleton is shared by every tab. UI
   notification state (toasts, banners, selection) belongs in a scoped
   service. `IToastService` is scoped (one per tab); a singleton that has
   something to tell the user raises an event and a per-circuit component
   shows it (`FeatureRemovalQueue.Completed` to `MessageCorner.razor`). [15]
2. **Every subscription to a longer-lived object is removed in `Dispose`.**
   A component or scoped service that calls `OnStateChanged(...)` or `+=` on a
   singleton (`WorkerConnectionTracker`, queue state, hub helpers) must call
   the matching `RemoveStateChanged(...)` / `-=`. Keep the delegate in a field
   so the same instance is removed. Do not subscribe during prerender. [3]
3. **Do not inject a scoped service into a singleton.** When changing a
   lifetime, grep every consumer first.
4. A fan-out or a job that outlives the page resolves its own scope (see
   "DbContext handling").
5. **Do not use a toast as the only report of a failure.** `IToastService`,
   `MessageCornerService` and `WorkerNoticeService` are scoped, one instance per
   tab: a toast raised from a fresh DI scope, not the circuit's, reaches no
   one. Never inject them into a singleton or a hosted service.

### Destructive and merge operations

1. **"Not in the fetched set" is a reason to delete only when the fetch
   succeeded.** A sync or merge that removes rows missing from fresh data must
   limit deletions to the sources that answered successfully. A connector that
   failed (401, rate limit, timeout) contributes no deletions, and the result
   names what was skipped. [1] Connector state (removed, inactive, failed, an
   empty answer, a repository no longer returned) never deletes a repository
   that a Workspace links; only removing it from the Workspace does.
2. **Deleting or unlinking an entity removes every dependent table's rows**,
   in every context. When you add a table that references a repository, link
   or context, add it to the matching cleanup
   (`WorkspaceRepositoryLinkCleanup`) and its test in the same change. [16]
3. **Re-check the precondition when a queued destructive action runs.**
   A choice made in an analysis dialog (discard, force) covers what the user
   saw. If the repository changed between analysis and execution, skip it with
   a message; never carry `force` forward blindly. [18] In Remove Feature a
   consent reaches only the repositories the reviewed details listed with that
   risk, bound to the commit they showed (`expectedHeadSha`, `expectedSha`)
   and, for a discard, to the uncommitted changes
   (`expectedWorkingTreeFingerprint`); a consent without reviewed details authorizes nothing, and nothing is retried
   with force. The kinds of refusal that say work is at stake come from the
   Worker's evidence (`WorktreeRemovalErrorCodes`, `BranchDeleteFailureKinds`),
   never from the text of git's message.
4. **Rollback and cleanup must not depend on the folder being empty.** Mark a
   leftover folder with `PendingDeleteMarker` so a later Create of the same
   name can finish it. [19]
5. **A backup or integrity check that fails stops the operation** with a
   message naming the path and the cause. Do not log and continue, and do not
   let the raw exception end the process. Skip a backup of a missing or empty
   file. [17]
6. **Detach a folder before its Workspace link row is deleted.** The link
   rows are the only record of which folders GrayMoon manages. Any path that
   deletes a Workspace or a Workspace link first calls
   `WorkspaceRepositoryDetacher` (the Worker releases its file watchers and
   removes GrayMoon's Git hooks, `DetachRepositories`) under the structural
   lock, and deletes only when that succeeded for every repository. A missing
   folder is a success; a hook file that cannot be removed stops the operation
   with the file named. On the Worker only `GitSyncHooks` writes or deletes a
   hook file, and only files with GrayMoon's marker.
   `WorkspaceLinkDeletionConventionTests` lists the files that may delete.
7. **Pages never call `WorkspaceRepository` to remove or save a Workspace or
   to disable its Workspace repository.** They call
   `IWorkspaceRepositoryOperations` (`RemoveWorkspaceAsync`,
   `SaveWorkspaceAsync`, `DisableWorkspaceRepositoryAsync`), which detaches the
   folders first (rule 6).
8. **The Worker never deletes a hook on its own.** A hook of a Workspace the
   App no longer has (HTTP 404 from the capabilities endpoint) is dropped by
   `HookSyncDispatcher` before any work, and the hook file stays.
9. **Add, Import and Restore are three paths.** Add Workspace works only in a
   folder that is missing or empty (`ExistingWorkspaceFolder.AddBlockedReason`).
   Import from disk adopts a folder that is there and never deletes or changes
   its content. Restore from repository clones everything.
10. **`FeatureFolderCleaner` deletes only under a managed `...\features` root**,
    and never a folder that holds a `.git` directory, a worktree that is still
    registered, or a Feature that exists. Without a record (a worktree the
    removal unregistered, a pending-delete marker) it deletes only GrayMoon's
    own entries.
11. **The repository list of a Workspace definition changes only by an
    explicit edit.** `graymoon.json` owns the list. A write passes a
    `WorkspaceDefinitionEdit` that names what a person added or removed;
    "not in this Workspace" is never a reason to remove an entry, and "in this
    Workspace" is never a reason to add one. `.gitignore` and `codegraph.json`
    take their names from the same definition. One that cannot be read stops
    the write; the database never replaces it.
    `docs/architecture/06-developer-extension-guide.md`, section 20D.

### Failures, cancellation and waiting

1. **A step may be best-effort, but its outcome is always reported.** A
   Worker command returns `Success=false` (with the stderr tail) when its
   process exits non-zero; the App reads the response and surfaces at least a
   warning. Never discard a Worker response, and never
   `catch (Exception) { }` without logging and returning an outcome. [8]
2. **Inside a wait or poll loop, transient transport errors mean "not yet".**
   `HttpRequestException`, socket errors and a per-request timeout are retried
   until the loop's own deadline; the timeout message carries the last error.
   One DNS blip must not abort a multi-minute wait. [10]
3. **Parallel lanes observe each other's failure promptly.** When one lane
   faults, the other is cancelled at its next boundary, and the final message
   names where it stopped and what was not done. An unknown outcome is a
   failure. [11]
4. **Register for cancellation after the entry exists.** Add to the
   dictionary first, then `cancellationToken.Register(...)`; handle a token
   that is already cancelled, or the callback runs before the entry exists and
   the entry leaks. [9, CommandJobCancellationRegistry]
5. **A long-lived reader loop (`BackgroundService`, `Channel` reader) rethrows
   `OperationCanceledException` only when its own stopping token is
   cancelled.** Any other OCE is one item's failure: log it, fail that item,
   read the next. Shutdown loops (reconnect, retry) observe the stopping
   token. [30]
6. **Retry only what can succeed.** Do not retry `TaskCanceledException` when
   the caller's token is cancelled, and bound the total wait of a retry
   chain. [GitHubService.Http]
7. **Scope failure to what failed.** When a connection drops, fail the
   requests routed to that connection id, not every pending request; do not
   pick "the" Worker connection with `FirstOrDefault`. [32]
8. **Swap or dispose a shared `CancellationTokenSource` atomically**
   (`Interlocked.Exchange`, or one lock shared by Cancel and Finish). [AI
   runs, line stats]
9. **`First()` / `Single()` on user or configuration data needs a clear
   error.** Use `FirstOrDefault` and report "provider X is not configured".
10. **Process stdin writes are inside the `IOException` handling.** A process
    that exits before reading stdin yields its exit-code result, not an
    exception. [31]
11. **Bounded collections stay bounded.** A static or singleton dictionary,
    set or handler list needs a removal path (`_finishedInits`, pending maps,
    caches). Delete dead caches instead of leaving them.

### Worker: input, processes and git

1. **Every path that arrives from outside the Worker is validated before
   use** - Worker request DTO properties (`*Path`, `*Paths`) with
   `GitRepositoryPathValidator` (rejects rooted paths and `.`/`..`), and hook
   payloads against a workspace root the Worker already knows. The App is not
   a trusted source of paths. [21, 22] A repository name is resolved only
   through `WorkerRepositoryPaths.Resolve`, which throws for a name that is
   not one folder name (separator, `..`, rooted, wildcard, trailing dot).
   Before opening, measuring or writing a file at a validated path, also call
   `RepositoryPathContainment.GetEscapeReason`: the validator compares text
   and does not see a junction or symlink that leads out of the repository.
   For many files use one instance of it for the whole look. Before git
   discards or stages, ask `GitLinkGuard` under the same write lock: Git for
   Windows goes through a junction.
2. **Never build a command line by string interpolation.** Use
   `ArgumentList`; put `--` before refs and paths so a name starting with `-`
   is not an option; use `:(literal)` pathspecs. [21, GitCliRepositoryReader]
3. **Launch every process through `ICommandLineService` /
   `IBoundedProcessRunner`** and take an `IRepositoryAccess` lease for a new
   LibGit2Sharp handle or file walk. The decorators of both keep git inside
   the repository (`RepositoryBoundary`), so start a process in the root of
   the working tree, never in a folder below it, and pass git another folder
   only as `-C` in front of the subcommand of an argument list.
4. **Never assume `.git` is a directory.** In a Feature worktree it is a
   file. Resolve git-internal files with `git rev-parse --git-path <name>`
   (`MERGE_HEAD`, `index.lock`, hooks), never
   `Path.Combine(repo, ".git", ...)`. Test with a `GitScenarios` worktree. [20]
5. **Local HTTP listeners cap the body and check the content type** (64 KB,
   `application/json`, 413 / 400 otherwise) and stay bound to loopback. A
   loopback caller is not automatically trusted: any local process or a
   browser page can POST to `127.0.0.1`. [22]
6. **A SignalR handler never blocks on a bounded queue.** Use `TryWrite` and
   answer "queue full", or hand the wait to a background task, so
   `CancelCommand` is never stuck behind a `RequestCommand`. [23]
7. **No fire-and-forget work outside the pools.** Follow-up scans run through
   the matching pool with the job's cancellation, so the queue count and
   cancel cover them. [PushRepositoryCommand, UndoPushCommand]
8. A sweep that deletes takes the same lock as the code that adds.
   [FeatureFolderCleaner]
9. **The Worker is published as a Native AOT exe, so nothing in it may need
   reflection at run time.** Such code compiles, passes the unit tests (they
   run on the normal runtime) and then fails or does nothing in the published
   exe. The trim and AOT analyzer warnings are build errors in the Worker;
   never suppress one. In particular:
   - JSON goes through `WorkerJsonContext` (`Services/WorkerJsonContext.cs`):
     pass `WorkerJsonContext.Default.<Type>` to `JsonSerializer` and
     `ReadFromJsonAsync`, never a type argument with options. A new command
     adds its request and response type there, and so does any new type sent
     over the hub. `WorkerJsonContextTests` fails when one is missing or when
     the generated JSON differs from what reflection would write.
   - Never read a property by name (`GetType().GetProperty`). A fact the
     Worker needs from any request or response is an interface in
     `Jobs/CommandContracts.cs` (`ICommandOutcome`, `IWorkspaceScopedRequest`,
     `IRepositoryNamedRequest`, `IWorkspaceNamedRequest`); a type that has the
     property implements the interface (`CommandContractConventionTests`).
   - An options class bound from configuration has `{ get; set; }` properties.
     The generated binder skips an `init` property without an error, and the
     setting then has no effect (`WorkerOptionsBindingTests`).
   - Regular expressions are `[GeneratedRegex]` partial properties, not
     `RegexOptions.Compiled`, which the AOT exe can only interpret.
   - No `{@Value}` in a log template: Serilog reads the object by reflection.
     Log the JSON text from `WorkerJsonOptions.SerializeResponse` or the
     single values.
   - `dev/Test-WorkerAot.ps1` publishes the exe and runs
     `AotWorkerSmokeTests` against it; run it after a change to commands, the
     hub or startup.
10. **A non-zero exit is `Success=false`** with the stderr tail; a timeout is
    reported as a timeout.
11. **`System.CommandLine` is only for the Worker CLI** (`WorkerCli`). A Worker
    operation is an `ICommandHandler<TRequest, TResponse>` in
    `src/GrayMoon.Worker/Commands/`, dispatched by name.
12. **Follow the `add-worker-command` skill** (`.claude/skills/`) to add a
    command. It is the step-by-step recipe.
13. **GrayMoon never inspects or ends the programs that use a Feature.** The
    only exceptions are CodeGraph's index processes and the processes the
    Worker itself started, which an exclusive `IRepositoryAccess` claim cancels
    and, if needed, kills. When files are still in use, the Feature is removed
    anyway and its folder is marked for later deletion.

### Trust boundaries (App)

1. **Secure by default.** A secret, an allowlist or an origin check must be
   required from the first start, not "optional until configured". An empty
   allowlist means loopback only, with a startup warning - never "allow
   all". [7, Worker secret]
2. **An Origin whose host equals the request Host is not proof** (DNS
   rebinding). Accept loopback or a host listed in `GRAYMOON_AllowedHosts`.
   Do not add `AllowedHosts "*"` style defaults. [7]
   An Origin check alone does not cover reads: a same-origin GET carries no
   Origin. `RequestSecurityMiddleware` therefore also holds the request's
   `Host` to the same list on every path. Only `/health` and the Worker paths
   are exempt; a path joins that exemption only when it has its own
   authentication.
3. **An endpoint that returns a credential requires the paired Worker
   secret**, whatever the other middleware allows. Never return a PAT to an
   unauthenticated caller. [7]
4. **Everything that goes into an AI prompt passes `Sanitize` and
   `EvidenceRedactor`** - commit subjects and branch names as well as
   diffs. [AiPromptBuilder]
5. **Keep the raw value for I/O and escape only for output.** Do not download
   from an HTML-escaped URL or store an escaped path. A server-side fetch of
   a user-supplied URL has a size cap and a deliberate host policy.
   [MarkdownImageEmbedder]
6. A version or feature gate must not return before the writes that are
   always required. [GitChangesSnapshotPushHandler]
7. **Tokens never reach a command line, a log or disk** (`GitRemoteAuth`,
   `LogSafe`). Every git remote operation (clone, fetch, pull, push,
   ls-remote) goes through `GitProcessRunner.RunRemoteAsync`, the single entry
   point, where `GitRemoteAuth` supplies the token at run time. (On git older
   than 2.31 the token has to go in a `-c` argument.)
   The old source-derived token key is kept decrypt-only forever, so tokens
   stored with it still work; never encrypt with it and never remove it.

### Migrations

In addition to "Database schema changes":

- A tolerant `catch` in a migration clears the change tracker
  (`ChangeTracker.Clear()`), or the half-added entities are flushed by a
  later step.
- Every migration helper called from a tolerant block has the same catch
  shape; do not leave one call unguarded next to guarded ones.

### Tests

- **A fix ships with a regression test that fails on the old code.**
- **A failure-path test must seed data that the failure could destroy.**
  The connector-refresh fan-out test used `repoCount: 0` for the failing
  connector, so it could not see the deletion. Give the failing side rows and
  assert they survive. [1]
- Path and ref handling gets tricky-input cases: rooted, `..`, space, quote,
  leading `-`.
- A convention that matters (subscriptions removed, context captured, paths
  validated) gets a source-scan test under `*.Tests/Conventions/` once the
  existing violations are fixed.

### Documentation matches the code

When a document describes behavior the code does not have (single-instance
activation, idle polling tier), fix the code or the document in the same
change and say which. Do not describe intended behavior as current in
`docs/architecture/` or in this file. When an open item in
`docs/todo/defects/` is fixed, delete its note and update the index there.

## Buttons and short action labels never word-wrap

When adding or changing Blazor UX, button text must stay on a single line.
The same applies to short labels paired with buttons (checkbox captions such
as "Push committed", toolbar action text, and similar). Use Bootstrap
`text-nowrap` and/or `white-space: nowrap`, and on tight flex rows also
`flex-shrink: 0` / `flex-wrap: nowrap`, so a narrow column never stacks
"Commit" / "Commit All" or wraps a checkbox label. Do not rely on Bootstrap's
default `.btn` wrapping in a constrained layout.

## CSS: scoped and global stylesheets

The 2026-11-13 CSS review (`docs/todo/css-optimization-report.md`) found the
patterns below in the 49 scoped stylesheets (about 240 KB). Each has a rule.
An existing violation is never a pattern to copy.

### How the two kinds of stylesheet behave

- **Scoped** (`Component.razor.css`): the SDK adds a scope attribute
  (`[b-xxxx]`) to the last compound of each selector, or to the part before
  `::deep`. The rule then only matches elements written in that component's
  own `.razor` markup (or, with `::deep`, anything below them). The attribute
  counts as one class in specificity. Scoped `@keyframes` are renamed with
  the scope id. Every scoped file is rewritten on every build (`RewriteCss`)
  and ends up in `GrayMoon.App.styles.css`, which is linked last.
- **Global** (`wwwroot/app.css`, `wwwroot/css/*.css`): linked in
  `Components/App.razor` before the scoped bundle, so at equal specificity a
  scoped rule wins over a global one.

### Patterns found, and the rule for each

| Pattern found | Rule |
|---|---|
| The same rule copied into several components (the two merge pull request dialogs, the three branch dialogs, the repository pick lists, page callouts, split-button menus: about 12 KB) | A rule used by two or more components lives once, in a global file under `wwwroot/css/`. Never copy a rule into a second `.razor.css` |
| The same declarations under different selectors (grid table `th`/`td` in 9 files, page subtitle in 7 pages, the green GitHub-style button in 3 dialogs) | Give the elements one shared class with one global rule, instead of a private class per page |
| Rules for classes that no markup uses any more (`col-sync`, `col-deps`, `action-link`, ...) | When markup is deleted or a class is renamed, delete its rules in the same change |
| Rules without `::deep` for elements another component renders, so they can never match (header rules left in `WorkspaceRepositories.razor.css` after the header became `WorkspaceRepositoriesHeader`) | When markup moves to another component, its CSS moves with it. A selector without `::deep` must name a class from the component's own `.razor` file |
| Scoped rules that repeat a global rule with the same declarations | Search `app.css` and `wwwroot/css/` before writing a rule; do not restate what is there |
| `::deep` in front of a bare generic class (`::deep .col-repo`, `.dropdown-item`, `.modal-content`), which reaches into every child component; one page file with 168 `::deep` selectors | Anchor every `::deep` selector on a class that belongs to the component (`::deep .repositories-table td.col-repo`). A file that is mostly `::deep` is global CSS in a scoped file: keep it small or make it a global file on purpose |
| A selector repeated lower in the same file to override itself | One rule per selector per file; edit the first one |
| Longer selectors and `!important` added to beat `app.css` or Bootstrap | Allowed only with a comment that names the rule it must beat. Prefer fixing the general rule |
| Literal colors (`#505050`, `#868e96`, `#fff`) next to theme variables | Use the variables from `app.css` (`--text-muted`, `--bg-input`, `--border-light`, ...). Add a variable when a color is used twice |
| The same `@keyframes` under two names in two files | A shared animation is one global `@keyframes` |
| Class names built by concatenation, so a search cannot prove whether a rule is used | Write full class names in markup and code. If a name must be built, list the possible classes in a comment next to the rule |
| One stylesheet of 34 KB and 217 selectors | `ScopedCssBudgetTests` limits each file (36,000 bytes, 240 selectors) and the total. Do not raise the numbers to get a change through |

### When CSS has to change

Treat a CSS change like a code change with callers: find what it reaches
before editing.

1. **Find the elements.** Search `.razor`, `.cs` and `wwwroot/js` for each
   class in the selector. Remember child components and classes set from
   script (`classList`) or by Blazor, Bootstrap and Monaco.
2. **Find the competing rules.** Search every stylesheet for the same classes.
   Note which rule wins today and why (specificity, then order).
3. **Decide where the rule lives** (table above), then make the smallest
   change. Do not reorder rules, reformat a file or merge rules "while you
   are there": order is behavior.
4. **Adding:** reuse an existing class or variable first. New shared rules go
   in a global file; component-only rules in the scoped file, anchored on a
   class of that component.
5. **Moving a rule from scoped to global:** the selector loses the scope
   attribute (one class of specificity) and now comes before the scoped
   bundle. Prefix it with `:root ` to keep the specificity, check that no
   equal-specificity rule that used to lose now wins, check that the classes
   are not used by other components that the scoped rule did not reach, and
   move any `@keyframes` it uses. Add the `<link>` in `App.razor` after the
   existing global files and before `GrayMoon.App.styles.css`.
6. **Removing:** only with proof that no markup, code or script uses the
   class, including names built at run time. When unsure, keep the rule.
7. **Verify in the running app:** the changed element and its neighbors, at
   a wide and a narrow window, with hover, focus, disabled and open menu or
   dialog states. Scoped CSS changes need a build; `wwwroot` CSS is served
   from source in Development.
8. Conventions still apply: CRLF, ASCII hyphens in comments, buttons never
   wrap, gray unchecked checkboxes.

## Desktop history when features change

When you add a user-facing feature or change how an existing one behaves,
add one new file `../GrayMoon.Desktop/.history/<yyyy-mm-dd>-<slug>.md` in the
same turn (that folder lives in the Desktop repo, not this one).

- The file holds one bullet on one line. Never edit the entry of earlier work,
  also when you change the same feature again.
- Read or search `.history/` only to find something in the past.
- Style: `- **Short title** - one paragraph of what the
  user sees and how it works.` The separator is ` - ` (ASCII hyphen), never
  an em or en dash.
- Skip internal-only refactors, tests, docs-only edits, or plumbing with no
  user-visible behavior change.
- The entry is committed with the work it describes, under the rule of
  "Never commit or push without an explicit request".

The full rule is `../GrayMoon.Desktop/AGENTS.md`, "Desktop history". It applies where this section differs: any feature, bug fix or other change to product behavior needs an entry, and the closing sentence is required.

## Architecture docs stay current

`docs/architecture/` (numbered documents plus `README.md`) describes the
current state only. When a change alters behavior, data, a Worker command, a
concurrency rule or an extension point, update the relevant architecture doc
in the same change. Proposals and design notes for work not yet built go in
`docs/todo/`. Cite architecture docs by file name, not by section number.

## Never commit or push without an explicit request

**Never run `git commit` or `git push` (or stage, tag, amend, or open a pull
request) unless the user explicitly asks for that exact action in the current
message.** Requests like "update the README", "fix it" or "let me build it"
are not requests to commit or push. Leave the working tree's changes
uncommitted.

This covers this repository and the sibling `../GrayMoon.Desktop`.

A work authorization the person approved on the Agents page is that request for commit, push and pull requests, through `gm_` tools, in that Feature, until it ends. In a Feature a commit needs no request when `access` in `gm_workspace_status` holds `commit_in_features` or `commit`: commit after each finished step whose tests pass, with one `gm_changes_commit` call for all repositories and one concise message. When several agents work under a lead, only the lead commits, and it leaves out repositories another agent is still writing to. In a Feature a push and its pull requests need no request either when `access` holds `push` and the person asked for the work to be delivered. In the main checkouts every commit, push and pull request still needs the explicit request. Merge keeps its own approval. Raw `git commit`, `git push` and `gh` merges are never used. An explicit request, a work authorization and, in a Feature, that permission decide whether an agent may commit or push; the `gm_` tools are how it is done, in a Feature and in the main checkouts. An explicit request does not allow raw `git commit`, `git push` or a `gh` merge. When no `gm_` tool can do the requested action, stop and say so.

No AI attribution: no `Co-Authored-By` line and no "Generated with" line in commits, pull request bodies or squash messages.

## Scrollbars are gray

Every scrollbar, vertical or horizontal, is gray and keeps the system width ("auto") and its arrow buttons, never the browser's default white (see `.cursor/rules/gray-scrollbars.mdc`). `wwwroot/app.css` holds the one default: `html { scrollbar-color: #5a5a5a transparent; }`. `scrollbar-color` is inherited, so it reaches every scroll container and only recolors the browser's own scrollbar; a new scroll container needs no scrollbar CSS. Do not copy scrollbar rules into a component, do not write `::-webkit-scrollbar` rules to make a scrollbar gray (they draw a scrollbar without arrows, and Chromium and WebView2 ignore them on an element whose `scrollbar-color` is not `auto`, inherited or not), and never use a white or light thumb. A container may set its own gray `scrollbar-color` or `scrollbar-width: thin`. Only a container that must draw its scrollbar itself uses `::-webkit-scrollbar` rules and resets `scrollbar-color: auto` on itself: the shared `.gm-thin-scrollbar` class in `wwwroot/css/ai-generation.css` (its thumb is one flat fill, darker than the page's; the color has one definition there, `--gm-thin-scrollbar-thumb`), used by the AI suggestion text, the texts of the agent request tiles, the file trees (Changes, the review of a commit, Documents), the panel and the Outline of Branch Activity, and the folder and tool menus of the Feature selector. In theatre mode of Branch Activity the thumb of the panel and of its lists is transparent while nobody uses the panel, and has the gray of that class otherwise (`wwwroot/css/branch-activity.css`); that is no pattern for another place. The popup of a native `<select>` or `<datalist>` takes no page CSS; give the control `color-scheme: dark`. `GrayScrollbarConventionTests` guards this.

## Unchecked checkboxes and radios are gray

Every new checkbox or radio gets `class="form-check-input form-check-input-gray"` so it is gray, not Bootstrap white, until checked (see `.cursor/rules/gray-unchecked-checkbox-radio.mdc`). The class is defined in `wwwroot/app.css`. Do not add per-page overrides. Switches (`role="switch"`) are already gray and do not need it.

## Text parameters need `@`

A string component parameter written `Message="_field"` (no `@`) is a literal, so the dialog shows "_field" instead of the value. Write `Message="@_field"` for every string parameter (Message, Title, RepoName, ...); only non-string parameters may omit the `@`. `RazorStringParameterLiteralTests` fails on a text-like name given a bare field.

## Page query values use `[PageQuery]`, never `[SupplyParameterFromQuery]`

A routable page reads a query-string value with `[Parameter, PageQuery("name")]` (`int?` or `string`). `PageQueryRouteData` (called from `Routes.razor`) passes it with the route values, so the page gets its Workspace id and `?context=` in one parameter update. `[SupplyParameterFromQuery]` on a page is delivered separately and earlier, next to the previous route values: a switch from a Feature of one Workspace to another Workspace made every Workspace page load the first Workspace without its Feature (and store that as its selection) before loading the target. `PageQueryRouteDataTests` fails on a page that uses it.

A change of a `[PageQuery]` value replaces the page instance, because Blazor replaces a root component without a key when its parameters change: a context switch then loads the page twice (once on the old instance, once on the new). A page that applies a changed query value in `OnParametersSet(Async)` is marked `[KeepsInstanceOnQueryChange]`; `PageRouteView` keys it so the instance survives the query change (not a change of a route value). Do not mark a page that loads only in `OnInitializedAsync`: it would keep showing the previous context. On a marked page, select the context first and navigate second (`WorkspaceContextBar.SelectContextAsync`), so the parameter update finds the context already bound and loads nothing.

## Workspace profiles and capabilities

`WorkspaceCapabilities` is the single place where a Workspace profile (`Type`, `VersioningMode`, `CiProvider`) becomes behavior.

1. **Capabilities are derived, never persisted.**
2. **Gate on a capability** (`UsesDependencyGraph`, `UsesGitVersion`, ...),
   **never on `workspace.Type ==`.**
3. **Gate producers at orchestration and UI boundaries**, not in low-level git
   code.
4. **Resolve with `IWorkspaceCapabilitiesResolver` by WorkspaceId only.**
   Features inherit the profile of their Workspace.

More in `docs/architecture/06-developer-extension-guide.md`, "Workspace profile
capabilities".

## Orchestrators

1. **`DependencyUpdateOrchestrator` never runs `dotnet restore`.** Restore
   happens only in `PushOrchestrator`, after the push of each level, or from
   the manual restore actions.
2. **A failed fetch creates no branch.** `PrepareWorkspaceOrchestrator` fetches
   the selected repositories first (`IPrepareWorkspacePhases.FetchBasesAsync`)
   and stops when that fails.

## Messages and the Worker card

All messages share one design: "Messages" in `docs/architecture/02-system-architecture.md`.

1. **In a dialog or panel use the `Callout` component**
   (`<Callout Severity="MessageSeverity.Error" Title="..." Text="..." />`).
   Never write `gm-callout` markup or a Bootstrap alert by hand
   (`MessageMarkupConventionTests`).
2. **Above a grid use a one-line `Strip` callout in `.gm-strips`.** Only an
   informational strip gets a Dismiss.
3. **An operation result that should outlive the page goes to the message
   corner with `MessageCornerService.Post`** (keyed; it stays until closed).
4. **An action that needs the Worker starts with
   `if (WorkerNotice.RefuseIfUnavailable()) return;`.** The click is refused
   and the Worker card comes back.
5. **Do not disable a button, and do not show a toast or a dialog error,
   because the Worker is missing.** The button stays enabled (rule 4).
6. **A dialog that needs the Worker refuses before it opens.**
7. **"Worker not connected" is said only by the Worker card.** `Callout`,
   `ToastService`, `MessageCornerService.Post` and the Repositories page's
   `SetPageError` / `SetLevelError` drop a message that says it
   (`MessageText.IsWorkerUnavailable`, `WorkerNoticeService.TakeOver`), and any
   other error shown while the Worker is away also brings the card back. The
   per-repository errors in the Repositories grid are the only exception.
8. **Raise a toast with `IToastService.Show` / `ShowWarning` / `ShowError`**
   from a component or a circuit-scoped service.

## Rules of single features

These rules matter only when you change that feature. They are in
`docs/architecture/06-developer-extension-guide.md` and are as binding as the
rules here. Read the section before you touch the feature:

- **CodeGraph** - "CodeGraph rules"
- **GitHub polling** - "GitHub polling rules"
- **Git Changes and Monaco** - "Git Changes and Monaco rules"
- **AI text generation** - "AI text generation rules"
- **Filter box** - "Filter box rules"
- **Documents page** - "Documents page rules"

## Coding conventions

- **Line endings:** Always use **Windows (CRLF)** in every file created or edited. Do not use LF-only.
- In terminal commands that create or modify files, ensure output uses CRLF if the result is source code (e.g. when writing to a file from a script).
- **Hyphens only:** Never use em dash (U+2014) or en dash (U+2013) anywhere - user-visible strings, UI markup, comments, XML docs, logs, CSS, Markdown, or internal docs (including `.cursor/plans/`). ASCII hyphen-minus (`-`, U+002D) only, also in numeric spans (`0.1-2`) and compound terms (`workspace-repository link`). Do not introduce smart-quote typography that substitutes hyphens for em/en dashes. Empty table cells may use `-` as a placeholder. Third-party vendored sources (e.g. `bootstrap.min.css`, icon fonts) are excluded from edits unless the project intentionally forks them.
- **Primary constructors:** Prefer C# 12 primary constructors (`public sealed class MyService(ILogger<MyService> logger)`) for classes that only capture constructor parameters. Keep an explicit constructor only when the body has non-trivial side effects (e.g. mutating injected HttpClient, multi-step setup). For computed values from options, use a private readonly field with an initializer or a static helper. When using primary constructor parameters, reference them directly in the class body.
- **`sealed` by default:** All service, handler, command, and repository classes are `sealed`. Apply `sealed` to every new concrete class unless inheritance is explicitly required.
- **Modal state as sealed records:** UI modal state objects in page code-behind files (e.g. `WorkspaceRepositories.razor.cs`) use `private sealed record ModalState` with `init`-only properties and record-level defaults. Use a `sealed class` with mutable properties only when the modal needs to mutate state mid-display (e.g. a progress counter while fetching).
- **Worker DTOs as sealed classes:** Request and response types under `src/GrayMoon.Worker/Jobs/Requests/` and `src/GrayMoon.Worker/Jobs/Response/` are `sealed class` (not records) with `[JsonPropertyName("camelCase")]` on every property. Nullable fields default to `null`; required string fields use `string?` with a null-guard in the handler.

## Commands

Run the tests of the areas you touched, not the full App or Worker test project; CI runs every test. An area is a folder of the test project and its namespace. While you edit, run the class for the change. When a step is finished, run your areas and `Conventions` without Slow classes, as in the commands below. The skill `workspace-tests` of the Workspace repository has the list of areas and the details; without it, take the areas from the folder names. A run that matches no test is not a pass. Record the filter, the passed count and what only CI runs.

```powershell
# Build the solution
dotnet build GrayMoon.slnx

# Run tests (xUnit 3 on VSTest) - GrayMoon.Common.Tests as a whole, the App and Worker tests by area
dotnet test src/GrayMoon.Common.Tests/GrayMoon.Common.Tests.csproj
dotnet test src/GrayMoon.App.Tests/GrayMoon.App.Tests.csproj --filter "(FullyQualifiedName~.Tests.Sync.|FullyQualifiedName~.Tests.Conventions.)&Category!=Slow" -- RunConfiguration.TreatNoTestsAsError=true
dotnet test src/GrayMoon.Worker.Tests/GrayMoon.Worker.Tests.csproj --filter "(FullyQualifiedName~.Tests.Sync.|FullyQualifiedName~.Tests.Conventions.)&Category!=Slow" -- RunConfiguration.TreatNoTestsAsError=true

# Run a single test class
dotnet test src/GrayMoon.Common.Tests/GrayMoon.Common.Tests.csproj --filter "FullyQualifiedName~FilterSearchExpressionTests" -- RunConfiguration.TreatNoTestsAsError=true

# Run the App locally (port 8384)
dotnet run --project src/GrayMoon.App/GrayMoon.App.csproj

# Run the Worker locally
dotnet run --project src/GrayMoon.Worker/GrayMoon.Worker.csproj

# Restore .NET tools (includes GitVersion)
dotnet tool restore

# Docker build (version injected via arg, GitVersion disabled inside container)
docker build --build-arg VERSION=1.0.0 -t graymoon .
```

## Test setup conventions

Test time is dominated by setup, so shared setup lives in fixtures; do not repeat it per test.

- **Worker git tests**: start from `GitScenarios` (`CommittedRepository`, `ClonedRepository`, `SeededRemote`, `BareRemote`) or `TempGitRepositoryFixture`, never from your own `git init`/`config`/`commit`. They build the scenario once per run and copy it per test (`GitTemplateCache`). Add a scenario when a setup shape appears in a second class.
- **Worker temp directories**: clean up with `TestDirectory.Delete`, not `Directory.Delete` inside a swallowing `try/catch`. Git's read-only object files and long paths otherwise leak the directory.
- **App database tests**: call `db.Database.CreateSchemaAsync()` (or `TestDatabaseSchema.CopyInto`) instead of `EnsureCreatedAsync()`; it restores a prebuilt schema in about a millisecond instead of rebuilding it in about 100 ms.
- **Areas and Slow classes**: an App or Worker test file goes in its area folder, with the namespace `GrayMoon.<Project>.Tests.<Area>`; a file without a test can go in `Support`. `[Trait("Category", "Slow")]` on a class is the only trait and leaves the class out of the normal local run; the skill `workspace-tests` says when a class gets it. `TestAreaConventionTests` checks this.
- **Time**: a test must never depend on real elapsed time. Inject a `TimeProvider` and drive `ManualClock` (App.Tests) so the outcome is the same on a loaded CI runner. If a service has a poll or timeout setting, shorten it in the test instead of waiting.
- **Tests run in parallel**: all App and Worker tests run at the same time (`xunit.runner.json`), also two tests of one class. A test shares no changing static state, path or port with another test, and it waits for the end of the work it asserts, not for the first sign of it. `[TestClass(DisableParallelization = true)]` makes a class run alone; it needs a reason in a comment and is not for hiding an unstable test.
- **Ports and recorders**: a Worker test takes the port of an `HttpListener` from `ReservedPort` and an address nobody answers from `ClosedPort`, and holds both to its end. A fake that other threads write to keeps what it records in `Recorded<T>` (App.Tests) or in a concurrent collection, not in a `List`.
- **Scripts a test starts**: on Linux a test never executes a file its own process wrote. Linux refuses to start a file that is open for writing anywhere ("Text file busy"), and a child forked by a parallel test holds such a handle for a moment (issue 580). Link the name to a checked-in launcher and write only the file the launcher reads, as `AiCliRunnerTests.FakeCli` does with `TestAssets/fake-ai-cli.sh`.
- **Regression tests**: a fix ships with a test that fails on the old code, and a failure-path test seeds data the failure could destroy (a fan-out test whose failing side has zero rows proves nothing).

## UI and API use application facades

Pages, modals, and API endpoints gather arguments, start a job or return `IResult`, and show the result. They call `IWorkspace*Operations` (or Queries / `IWorkspaceGitChangesReadService`). They must not resolve `WorkspaceGitService`, orchestrators, or `IGitChangesWorkerClient`. Mutations take `IProgress<OperationProgress>?` and several return `OperationResult`.

`GrayMoon.Application` holds the contracts and does not reference `GrayMoon.App`; the implementations are in `src/GrayMoon.App/Services/Application/`.

`OperationCoordinator` admits every Workspace mutation. A facade takes the lock through `IWorkspaceOperationLock`: `TryStartStructural` for the whole Workspace, `TryStartContext` for one context. Which operation takes which: "App-side operation locking" in `docs/architecture/04-runtime-communication-and-concurrency.md`.

Add a new REST API group as a `Map*Endpoints` extension method called from `ApiEndpointRegistration.MapApiEndpoints`. Do not scatter `app.Map*` calls.

Allowed leftovers until a later pass:

- `IWorkspacePageService` bag properties already injected on the page
- `WorkspaceBranchHandler` bulk helpers (`FetchBranchesForWorkspaceAsync`, checkout/create helpers)
- Interactive Return-to-default dialogs on the Repositories page
- `IGitChangesWorkerClient` on the Changes page for the diff and the text of a linked file only (commit, stage, unstage and discard go through `IWorkspaceGitChangesOperations`)

New user-initiated mutations belong on the matching facade (`IWorkspaceUpdateOperations`, `IWorkspaceSyncOperations`, `IWorkspaceFileOperations`, `IWorkspaceGitChangesOperations`, `IWorkspaceBranchOperations`, and so on). Do not add a page or endpoint call to `WorkspaceGitService` or `IGitChangesWorkerClient` to bypass that.

`Workspace*Handler` services remain the orchestration layer behind the facades. When adding a new user-initiated multi-step operation, add it to the matching `IWorkspace*Operations` method (and existing handler if needed) rather than calling `WorkspaceGitService` from a page or endpoint.

## No default blue links

Default browser or Bootstrap blue link colors must not appear anywhere in GrayMoon unless a link is explicitly designed to be blue (for example an intentional `--accent-blue` style).

Global `.table tbody td a:not(.badge)` in `app.css` forces `--accent-blue` on every non-badge grid cell link. That includes plain text column links (Workflow, repository name, package id, and similar), not only badges and chips. New grid column links must override that rule on purpose; do not leave them on the default blue.

- Every new badge, chip, button-like anchor, icon link, or grid column text link that uses `<a>` must set its own `color` (white / white-ish on dark grids, or white on colored badges) and `text-decoration: none`.
- The override must win over `.table tbody td a:not(.badge)` (higher specificity, e.g. `.actions-table td a.actions-workflow-link` or `a:not(.badge)`, with `!important` when that global rule uses it).
- The override must cover `:hover` as well. `.table tbody td a:not(.badge):hover` is a separate global rule with higher specificity than a plain `td a.some-link` override, so a link that is white at rest still turns blue on hover. When the link text sits in a `<strong>` (white through `.table tbody td strong`), only the hover underline turns blue, because the underline takes the color of the `<a>`. Set `color` on the `:hover` rule too (example: `.repositories-table td a.repo-link:hover` in `WorkspaceRepositories.razor.css`).
- Check hover, not only the resting state: text and underline must both stay white / white-ish.
- Check a new link visually in Workspace Repositories, Repositories, and Actions grid rows before finishing: badge text and column text links must not be default blue.
- Do not rely on inherited or default `a` colors.
