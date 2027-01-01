# 03 - Data Model and Persistence

## 1. Persistence model

GrayMoon.App persists application state in SQLite through EF Core.

The database is more than configuration storage. It also contains durable projections of external/local state so the UI can render quickly without running Git or GitHub requests during every page render.

This means the database contains two categories:

```mermaid
flowchart TB
  subgraph Config["Authoritative GrayMoon configuration"]
    C1["Connectors"]
    C2["Repositories"]
    C3["Workspaces / membership"]
    C4["Configured files / patterns"]
    C5["Custom dependencies / settings"]
  end

  subgraph Proj["Cached / derived projections"]
    P1["Branch / GitVersion / commits"]
    P2["Projects / dependency levels"]
    P3["Pull requests / Actions"]
    P4["Git Changes status"]
    P5["File version mismatches"]
  end

  Ext["Git / filesystem / GitHub / registries"] -.->|"authoritative reality"| Proj
  Config --> Proj
```

### Authoritative GrayMoon configuration

Examples:

```text
Connectors
Repositories
Workspaces
Workspace repository membership
configured files
version patterns
custom dependencies
settings
```

### Cached / derived projections

Examples:

```text
current branch/version state
commit counts
project discovery
dependency levels
pull request state
Actions state
Git Changes state
configured-file mismatch state
```

Git, the filesystem, GitHub, and registries remain authoritative for the external reality behind these projections.

---

## 2. Database creation and migrations

There are no EF Core generated migrations (`src/GrayMoon.App/Data/Migrations/` holds only a README). The schema has two sources that must always agree:

```text
EF model          AppDbContext.cs / AppDbContext.Features.cs  -> EnsureCreated() builds a brand-new database
Startup patches   Migrations.cs / Migrations.Features.cs      -> Migrations.RunAllAsync patches an existing one
```

### Startup order (`Program.cs`)

```text
dbContext.Database.EnsureCreated()                        creates the file from the model only if it does not exist
Migrations.RunAllAsync(dbContext, logger)                 versioned patches (below)
TokenReencryptionService.ReencryptLegacyTokensAsync(...)  section 18; never throws
WorkerSecretService.InitializeAsync()                     graymoon-worker.secret next to the database
PRAGMA journal_mode=WAL / busy_timeout=5000 / synchronous=NORMAL (journal_mode is stored in the file; busy_timeout, foreign_keys and synchronous are per connection and are applied to every connection by SqliteConnectionPragmasInterceptor)
```

A `DatabaseMigrationException` is caught at the top of `Program.cs`, logged as fatal, and the App exits with code 1. Every other startup exception is logged the same way.

### Versioning with `PRAGMA user_version`

`Migrations.RunAllAsync` reads `PRAGMA user_version` and runs what is pending, in two modes:

| Version | What runs | Failure handling |
|---|---|---|
| 1 (`LegacyBaselineVersion`) | `RunLegacyBaselineAsync`: every patch written before versioning existed (`SeedDefaultWorkspaceRootPathAsync`, `HasSelfFileVersionToken`, `IsGenerated`, drop `GitHubApiUsageHourly`, `ExcludeAiWorkflows`, Git status line stats, repository `Role`, `MigrateWorkspaceFeatureContextSchemaAsync` incl. the one-time special Workspace context backfill) | Tolerant: each patch logs its own error and startup continues. A failed patch also clears the EF change tracker, so entities it left Added are not flushed by a later step. `Role` and fork support, which are strict steps too and have no catch of their own, run through `RunTolerantLegacyStepAsync` here. `user_version` is then set to 1. |
| 2 and later (`Migrations.StrictSteps`) | One entry per schema change, run in version order | Strict: each step runs in its own transaction, together with `PRAGMA user_version = N`. Any exception rolls the step back and throws `DatabaseMigrationException(version, name, backupPath, inner)`, which stops startup. |

Current strict steps:

```text
2   B2 orphan cleanup and WorkspaceProjects foreign key   (delete ProjectDependencies / WorkspaceProjects / WorkspaceFileLineStatuses rows whose
                                                           context no longer exists; rebuild WorkspaceProjects with the context FK ON DELETE CASCADE)
3   E1 case-insensitive Feature name index                 (recreate IX_WorkspaceFeatures_WorkspaceId_Name with Name COLLATE NOCASE;
                                                           skipped with a warning when a case-only duplicate already exists)
4   Workspace profile columns                              (Type, VersioningMode, CiProvider; backfill, see section 4)
5   Workspace repository role                              (WorkspaceRepositories.Role + filtered unique index)
6   Workspace manifest drift column                        (Workspaces.ManifestDriftDetectedAt)
7   Workspace recent Open-in tools                         (WorkspaceOpenInRecentTools table)
8   Feature context state GitVersionPending                (WorkspaceRepositoryContextStates.GitVersionPending)
9   SQLite read indexes                                    (IX_WorkspaceFeatureContexts_WorkspaceId,
                                                           IX_WorkspaceFileLineStatuses_Workspace_Context_Repo,
                                                           IX_WorkspaceFeatureRepositories_WorkspaceRepositoryId)
10  Workspace pinned AI provider column                    (Workspaces.PinnedAiProviderId)
11  WorkspaceProjects identity key                         (ProjectIdentityKey column + backfill from path / package id; unique (context, repo, name) index becomes
                                                           non-unique, unique IX_WorkspaceProjects_Context_Repo_Identity added; no rows deleted)
12  Ambiguous package reference usage                      (ambiguous package reference usage rows)
13  Git Changes path indexes                               (IX_WorkspaceGitContextChangeEntries_Context_Repo_Path, _Context_Path)
14  Git Changes content digest                             (WorkspaceGitContextRepositoryStatuses.ContentDigest, PathCount)
15  Fork support columns                                   (IsFork, ParentCloneUrl, pull request Parent* columns)
16  Repair special Workspace context backfill              (re-runs the baseline's special Workspace context backfill once every column exists; the
                                                           baseline copy throws part-way on a 0.1.0 database because step 14 adds ContentDigest later,
                                                           which left later Workspaces uncopied. Idempotent: it skips anything already copied)
17  Repository missing-from-provider column                (Repositories.MissingFromProviderSinceUtc)
18  Connector removed-at column                            (Connectors.RemovedAtUtc)
19  Reference repository columns                           (read only repository columns on links and Feature repositories)
20  Agent environment variables                            (AgentEnvironmentVariables table, section 17)
21  Effective versions and branch baselines                (WorkspaceRepositoryContextStates.EffectiveVersion, EffectiveVersionKind,
                                                           EffectiveVersionCommitSha, EffectiveVersionReasonCode; WorkspaceRepositoryBranchBaselines table
                                                           with its unique (context, repository, branch) index, section 22. The runner adds the four columns
                                                           before older steps too: step 16 inserts context state rows through EF)
22  Version file token not-checked reason                  (WorkspaceFileLineStatuses.NotCheckedReason, section 10)
23  Feature repository removal outcome                     (WorkspaceFeatureRepositories.RemovalOutcomeJson)
24  Effective version evidence key                         (WorkspaceRepositoryContextStates.EffectiveVersionEvidenceKey, section 22)
25  Remove the terminal colour setting                     (deletes the Settings row Terminal.ColorScheme; the green log colour was removed)
26  MCP grants and Workspace switch                        (McpGrants table, Workspaces.McpEnabled, section 18 and 4A)
27  Context state revision                                 (WorkspaceFeatureContexts.StateRevision, section 22)
28  Repository catalog freshness                           (Connectors.CatalogCompleteAtUtc, section 3)
29  Operation journal, holds and approvals                 (OperationReceipts, OperationHolds, OperationApprovals, section 18)
30  Merge authorizations                                   (MergeAuthorizations, section 18)
31  (development builds only: Workspaces.AgentSkillsEnabled; no longer a step, step 36 removes it)
32  Merge authorizations rename and Return to Default      (IntegrationAuthorizations renamed MergeAuthorizations, ReturnToDefault column, section 18)
33  Merge authorizations wrap                              (MergeAuthorizations.Wrap, default 0, section 18)
34  Shared and local read only projections                 (WorkspaceRepositories.SharedIsReference / LocalIsReference,
                                                           Workspaces.SharedReferenceDefault / LocalReferenceDefault / LocalSettingsProblem,
                                                           section 4B. The shared columns are filled from IsReference and
                                                           ReferenceDefault when added. The runner adds them before older steps
                                                           too: step 16 loads links through EF)
35  Merge authorizations plan                              (MergeAuthorizations.PlanLines / Methods, nullable, section 18)
36  Remove the Workspace agent skills switch               (drops Workspaces.AgentSkillsEnabled and the AgentIntegration.ReplacedTargets
                                                           setting when present; development builds only)
37  Work authorizations                                    (WorkAuthorizations, McpGrants.MaxCapabilities and OperationReceipts.AuthorizationId;
                                                           every existing grant keeps no ceiling: nothing more than its capabilities)
38  Branch history                                         (WorkspaceGitContextBranchHistories, WorkspaceGitContextCommits,
                                                           WorkspaceGitContextCommitFiles, section 13A; no existing row is read or written)
39  Git Changes file stamps and content version            (FileWriteTicks, FileLength on WorkspaceGitContextChangeEntries;
                                                           ContentVersion on WorkspaceGitContextRepositoryStatuses, filled from SnapshotVersion
                                                           where it is above zero; section 13. The runner adds them before older steps
                                                           too: step 16 copies rows through EF)
40  AI client permissions to the three choices             (McpGrants.Capabilities and MaxCapabilities; values only)
41  Repositories a stopped Feature removal left behind     (WorkspaceFeatureRepositories.State Removing to NeedsRepair where the Feature is
                                                           NeedsRepair and the state before the removal is not stored; values only)
42  Repositories a stopped Feature creation did not try    (WorkspaceFeatureRepositories.State Pending to NeedsRepair where the Feature is
                                                           NeedsRepair; values only)
43  Agent commit mark                                      (WorkspaceRepositoryContextStates.AgentHeadCommit and AgentOutgoingCommits,
                                                           section 22. The runner adds them before older steps too: step 16 inserts
                                                           context state rows through EF)
44  Operation that used an approval                       (OperationApprovals.ConsumedByOperationId, section 18)
45  Git Changes version of the last error                  (LastErrorVersion on WorkspaceGitContextRepositoryStatuses, section 13. The
                                                           runner adds it before older steps too: step 16 copies rows through EF)
46  Git Changes line count reasons                         (LineStatsReason and StagedLineStatsReason on
                                                           WorkspaceGitContextRepositoryStatuses, section 13. The step also clears the line
                                                           counts of each row with changed or staged files, which could be too low; the
                                                           page counts again. The runner adds only the columns before older steps)
47  Git Changes index ids                                  (IndexId on WorkspaceGitContextChangeEntries, section 13. The runner adds it
                                                           before older steps too: step 16 copies rows through EF)
```

A brand-new database also starts at `user_version` 0, so it runs the baseline and every strict step right after `EnsureCreated()`. Every step must therefore be a no-op against the current model's shape (guard with `pragma_table_info(...)`, `sqlite_master`, `CREATE ... IF NOT EXISTS`), and a backfill must run only on the branch that actually created the column (see `AddWorkspaceProfileColumnIfMissingAsync`).

### Pre-migration backup

Before any pending step (baseline or strict), `BackupDatabaseAsync` writes `VACUUM INTO '<db>.bak-yyyyMMdd-HHmmss'` (UTC) next to the database file (a plain copy of an open WAL database can be corrupt), runs `PRAGMA integrity_check` on the copy, and keeps the 3 newest `<db>.bak-*` files. A backup that cannot be written (disk full, permissions) or that fails the integrity check stops startup with a `DatabaseMigrationException` naming the backup path and the cause; no step runs and the database is unchanged. The backup is skipped for non-file databases (`:memory:` tests) and for a database with no row in any table (a brand-new install, which has nothing to lose). Its path travels in `DatabaseMigrationException` so the fatal log names the way back.

### Adding a schema change

1. Change the entity and its `modelBuilder.Entity<T>(...)` configuration (`AppDbContext.cs`, or `AppDbContext.Features.cs` for Feature context tables). This is what fresh databases get.
2. Write a `public static async Task MigrateXxxAsync(AppDbContext dbContext, ILogger? logger = null)` in `Migrations.cs` (Feature tables: `Migrations.Features.cs`). Guard every statement so it is idempotent and matches the fresh-database shape exactly (same column type, nullability, default, index name, collation and foreign keys). Use the helpers `AddNullableTextColumnIfMissingAsync` / `AddNullableIntegerColumnIfMissingAsync` where they fit.
3. No try/catch inside the method: an exception must reach `RunStrictStepAsync` so the step rolls back and startup stops. Do not open your own transaction; the step's transaction is already active on the connection. A step that must not block startup on legitimate existing data (like step 3) checks for it and returns with a warning instead.
4. Append `(nextVersion, "Name", dbContext => MigrateXxxAsync(dbContext))` to `Migrations.StrictSteps`. Never renumber, reorder, edit or delete a shipped entry or its method; never add to `RunLegacyBaselineAsync`.
5. New columns must be nullable or have a default.
6. Tests: a migration test for the step (pattern: `WorkspaceManifestDriftMigrationTests`, `WorkspaceProfileMigrationTests`, `FeatureNameIndexCollationMigrationTests`), runner behaviour in `MigrationsRunnerTests`, and the golden upgrade `UpgradeFrom010Tests` (`Fixtures/graymoon-0.1.0.db` upgraded to the current schema) must stay green.

### SQLite connection setup

```text
Connection string (Data Source from configuration; AppDatabase.WithDefaults adds each of the others only when absent):
  Data Source=db/graymoon.db      default when ConnectionStrings:DefaultConnection is unset
  Default Timeout=5               command timeout, seconds
  Foreign Keys=True

Per connection (SqliteConnectionPragmasInterceptor, on every open, sync and async):
  PRAGMA busy_timeout=5000
  PRAGMA foreign_keys=ON
  PRAGMA synchronous=NORMAL

Per connection, after startup (DatabaseWriteInterceptor, on every open):
  PRAGMA query_only=ON            only the write lease turns it off, for its own write

Once at startup (journal_mode is persisted in the file, the others are harmless to repeat):
  PRAGMA journal_mode=WAL
  PRAGMA busy_timeout=5000
  PRAGMA synchronous=NORMAL
```

`busy_timeout`, `foreign_keys` and `synchronous` are per connection, so a startup PRAGMA alone would not cover later pooled or factory connections. `AppDatabase.UseAppDatabase` (`Data/AppDatabase.cs`) builds the options of the `AddDbContextFactory<AppDbContext>` registration, so every scoped and factory context gets the pragmas and the write lease. The scoped `AppDbContext` is created from that factory (registering both `AddDbContext` and `AddDbContextFactory` fails on EF Core 10).

No shared cache: GrayMoon adds no `Cache=` setting. With a shared cache a lock conflict is `SQLITE_LOCKED`, `busy_timeout` does not apply to it and readers wait for the writer. A configured connection string that sets `Cache=` itself is kept as it is; do not set `Cache=Shared` there. With the default cache and WAL a reader is never blocked by the writer and sees the last committed state.

### Write discipline (one write lease)

SQLite has one write transaction at a time, and a writer it blocks polls and gives up after the command timeout, so a steady stream of writes can starve another one. In the App, writers therefore wait for each other before they ask SQLite: `DatabaseWriteGate` (`Data/DatabaseWriteGate.cs`, one singleton) hands out one write lease at a time, in the order it was asked for. `DatabaseWriteInterceptor` (`Data/DatabaseWriteInterceptor.cs`) takes and releases it, so no caller does.

| Write | Lease held |
|---|---|
| Explicit transaction, and every `SaveChanges` | From before `BEGIN IMMEDIATE` until the transaction is cleared or disposed (`LeasedTransaction`) |
| `ExecuteUpdate`, `ExecuteDelete`, `ExecuteSqlRaw` outside a transaction | For that one command |
| Anything left over | Until the connection is closed or disposed |

- `AppDbContext` sets `Database.AutoTransactionBehavior = Always`, so a save of a single row has a transaction and takes the lease too.
- The lease belongs to the connection: everything inside one transaction shares it. Reading takes none. Synchronous writes wait in the same line and block their thread; a cancelled asynchronous waiter leaves the line.
- A waiter gives up after 30 seconds with `DatabaseWriteTimeoutException`, which names the running operation (when there is one), the first 200 characters of the holder's last statement and how long it has held the lease. No parameter values. A lease held longer than 1 second is logged once as a warning with the same description. The time in the line does not count against the 5 second command timeout.
- The guard: after the startup block of `Program.cs` (migrations and their `VACUUM INTO` backup write before it) every connection opens with `query_only=ON`. A write that does not own the lease (raw ADO.NET, a write sent through a query) fails at once with "attempt to write a readonly database".
- An in-memory database (tests) gets neither the lease nor the guard. A test of them needs a WAL database file with the App's options.
- A second process on the same file is not in this line; `busy_timeout=5000` is what covers it.

Rules for callers:

- **Lock order:** take any other lock first and the lease (the write or the transaction) second. Never write through a second context while holding the lease: that write waits for itself and ends in the 30 second error. The projection gate comes before the transaction; asking for it inside an open one is refused (`FeatureFinalizationCoordinator.RefuseInsideTransaction`).
- **Never block a page's thread on the line:** page code calls `OperationHoldStore.PlaceAsync` and `OperationCoordinator.RequestCancelAsync`, not the synchronous forms, which block until they could write. A transaction of the same circuit could then never go on (04, the person's hold).
- **Short transactions:** load, compute and call the Worker, git, the network or a hub outside the transaction; inside it read only what the decision needs, and write. Open every explicit transaction with `using`; one that is never disposed blocks all writes. Do not save on a context while a query on it is still being read.
- Keep Worker, git and HTTP work parallel, but give each parallel task its own factory context, or collect results and persist once. Never share an `AppDbContext` across tasks, and never capture a circuit `AppDbContext` in `Task.Run`, `WorkspaceOperationRunner` or `BackgroundJobService` closures.
- Batch: mutate, then one `SaveChanges`; never `SaveChanges` in a loop.
- Serialized write paths: `WorkspaceGitChangesWriteQueue` and `WorkerSyncNotificationQueue` are single-reader channels; `WorkerSyncNotificationQueue` stores each notification's state and runs one recompute per run of consecutive notifications of one context (04, "Hook sync batches"); `SyncRecomputeCoalescer` keeps that recompute from overlapping a pull's recompute of the same (workspaceId, contextId); `SyncBackgroundService.DefaultMaxConcurrency` = 4 (`Sync:MaxConcurrency` overrides it).
- Short-lived per-call contexts in background services (`TokenHealthBackgroundService` checks connectors in parallel and persists once in its own scope; `WorkspaceActionRepository` uses a factory context per call; `WorkspaceAiProviderPins` uses the factory).

### Two writers of one row (lost races)

Several writers read a row, decide from what they read (add it, update it, remove it) and save, each on its own context: the hook sync queue, operations, the polling of every open tab. Nothing puts them in one line, so one of them can save after the other changed the same row. EF Core reports that in two ways: `DbUpdateConcurrencyException` when a row it loaded is gone, and a unique index violation when a row it found missing was added. Neither is an error of the operation. Each writer of such a table handles it; a table that only one serialized path writes needs nothing.

```text
RepositoryBranches                          AppDbContext.SaveChangesAsync itself (AppDbContext.BranchRows.cs): a stored row
                                            that was to be added is dropped; a removed row that was to be removed is
                                            forgotten, one that was to be updated is stored again; the save is repeated
WorkspaceRepositoryContextStates            first row of a link in a context: the writer that lost stages its write again on
                                            the stored row and saves the same context again
                                            (WorkspaceRepositoryStateWriter.SaveStagedAsync; the dependency stats and the
                                            file-version counters through ContextStateRowSave.SaveAdoptingStoredStateRowsAsync)
WorkspaceRepositoryContextPullRequests,     every Upsert of WorkspacePullRequestRepository repeats its read-decide-save on a
WorkspaceRepositoryPullRequests             new factory context (DbWriteConflict.RetryAsync)
WorkspaceRepositoryContextActions,          both Upserts of WorkspaceActionRepository, the same way
WorkspaceRepositoryActions
WorkspaceFeatureContexts (special context), GetOrCreateSpecialWorkspaceContextIdAsync and SetSelectedAsync, the same way: the
WorkspaceSelectedFeatureContexts            caller that lost reads the row the other one stored
Settings                                    AppSettingRepository.SetValueAsync: on the scope's context, so only the collided
                                            Setting is detached and read again; other pending changes stay
WorkspaceProjects, ProjectDependencies      not retried but serialized: the project merge and the generated-package sync
                                            (SyncGeneratedPackageDependenciesAsync) both hold the projection gate. The sync
                                            takes the special Workspace's gate first; a Feature's sync then takes its own,
                                            and the special Workspace's sync takes the gate of every Feature of the Workspace
                                            by ascending context id, because it also writes to their rows (it reads the
                                            Features again after taking the gates, so one created meanwhile is covered).
                                            The registry mapping (SetPackagesMatchedConnectorsAsync) is a set-based update
                                            that loads no row
```

`DbWriteConflict` (`Data/DbWriteConflict.cs`) is the shared part: `IsLostRace`, `IsUniqueViolation`, and `RetryAsync`, which repeats a whole read-decide-save at most three times. Its delegate must read again on every call, so it creates its own factory context. On a scoped context the tracker is never cleared for this, because other services of the scope hold rows in it; those writers settle only the row that collided. After a lost race the stored row is what a later, uncontended call would have stored (the later save decides). A conflict on a row that is not this writer's, a foreign key failure (the link or the context was deleted) and a race lost three times are rethrown.

Not handled, by decision: a write to the state row of a Feature that is being removed (the row is deleted by the removal; the hook sync and the version stage log it and go on). Test anchors: `BranchRowSaveRaceTests`, `ContextStateRowCreationRaceTests`, `DerivedStateRowCreationRaceTests`, `PullRequestRowSaveRaceTests`, `ActionRowSaveRaceTests`, `OneTimeRowCreationRaceTests`, `ProjectRowWriterGateTests`, `DbWriteConflictTests`.

Runtime concurrency rules are in 04 section 20. `GrayMoon.App.Tests/Database/SqlitePerformanceTests.cs` covers the SQLite setup and contention paths.

---

## 3. Repository identity

### Repository

Represents a source repository known from a connector.

Important fields include:

```text
ConnectorId
RepositoryName
OrgName
CloneUrl
GitHubRepositoryId / provider identity
visibility/archive metadata
```

`MissingFromProviderSinceUtc` (nullable) is set when a repository refresh finds that the connector no longer returns a repository a Workspace links. The repository is kept, never deleted; the next fetch that returns it clears the value. Only repositories no Workspace links are deleted by a refresh (`GitHubRepositoryRepository.MergeRepositoriesAsync`).

`Connectors.CatalogCompleteAtUtc` (nullable, strict step 28) is when a repository refresh last stored the full list of that connector (`RepositoryRepository.MergeRepositoriesAsync` sets it for every connector that answered completely, in the merge's transaction). MCP `gm_repository_search` reports complete coverage only when every active connector has it; otherwise its result says the catalog may be incomplete and asks the user to refresh repositories.

`Connectors.RemovedAtUtc` (nullable) marks a removed connector. `ConnectorRepository.DeleteAsync` deletes the connector's repositories that no Workspace links; when none is left it deletes the connector row, otherwise the row stays as a soft delete: `RemovedAtUtc` set, token cleared, inactive, `Status` `Removed`, and the name changed to `<name> (removed <id>)` because `ConnectorName` is unique and the old name must be free again. The `Repositories.ConnectorId` foreign key still cascades, so the connector row is deleted only when it has no repository. `ConnectorRepository` reads, the token health check and the restore context skip removed connectors; `Connector.IsRemoved` is the check for code that holds a connector from `Repository.Connector`. `RemovedConnectorCleanup.PurgeUnusedAsync` (run at the end of every repository merge) deletes a removed connector's repositories that no Workspace links any more and then the connector row once it has no repository, which is what happens after the merge's clone URL match moved its repositories to another connector.

Fork fields: `IsFork` and `ParentCloneUrl` (the immediate parent's clone URL, provider-neutral, null when not a fork). Both are set by repository sync (`GitHubRepositoryService`; the parent comes from `GET repos/{owner}/{repo}` because the list endpoint only returns the `fork` flag, and is looked up once per fork then reused from the stored value). Both pull request tables (`WorkspaceRepositoryPullRequests` and `WorkspaceRepositoryContextPullRequests`) carry nullable `Parent*` columns (`ParentPullRequestNumber`, `ParentState`, `ParentMergeable`, `ParentMergeableState`, `ParentHtmlUrl`, `ParentMergedAt`, `ParentChangedFiles`) describing the pull request for the same head branch in the upstream repository. They are real columns so SQL header counts can see upstream PRs. `PullRequestInfo.Compose(own, parent)` builds the model: only own PR, only upstream PR (flagged `IsInParentRepository`, link-only), both (own is primary, upstream in `ParentPullRequest`), or none. Added by strict step 15 and, idempotently, in the legacy baseline so EF reads during baseline do not fail.
The database uses provider identity where available and does not rely solely on repository name.

### WorkspaceRepositoryLink

Table: `WorkspaceRepositories`

Unique:

```text
WorkspaceId + RepositoryId
```

This represents membership of a Repository in a Workspace.

Today it also stores most of the current checkout projection:

```text
Role
GitVersion
BranchName
CheckedOutTag
HasNewerTag
DefaultBranchName
Projects
OutgoingCommits
IncomingCommits
DefaultBranchBehindCommits
DefaultBranchAheadCommits
BranchHasUpstream
SyncStatus
DependencyLevel
Dependencies
UnmatchedDeps
OutOfDateFileLines
OutOfDateFileRepos
TotalFileConfigRepos
HasSelfFileVersionToken
TotalFileLines
RepositoryType
IsReference                bool, default false: read only in this Workspace on this computer (strict step 19), the effective
                           value every reader uses; never true for Role = Workspace. Written only through
                           WorkspaceReferenceProjection: LocalIsReference when set, else SharedIsReference (section 4B)
SharedIsReference          bool, default false: read only for the team, the value graymoon.json carries (strict step 34)
LocalIsReference           nullable bool: this computer's override from graymoon.local.json; null follows the team (strict step 34)
```

It also owns one-to-one or one-to-many current projections such as PR, Actions, Git status, and Git change entries.

This "membership plus current checkout state" combination is a key assumption for the special Workspace context.

Worktree-backed Features do not write these columns. Each Feature context stores the same checkout projection in `WorkspaceRepositoryContextStates` (section 22). The special Workspace context dual-writes: the link columns stay authoritative for legacy readers and a context state row is kept in step.

`WorkspaceRepositoryLink` also has `[NotMapped]` overlay fields (`HeadCommit`, `FeatureBaseCommitSha`, `ParentBranchName`, `FeaturePinnedTag`, `GitVersionPending`, `UncommittedChangedFileCount`) and `WithBranchOverride(...)`, which context-aware readers use to project a Feature's state onto a link-shaped object without persisting it.

### Workspace repository role and definition drift

`WorkspaceRepositoryLink.Role` (`WorkspaceRepositoryRole`, stored as an integer in `WorkspaceRepositories.Role`, default `Source`) marks the one repository that is the Workspace repository (`Workspace`).

A filtered unique index, `IX_WorkspaceRepositories_WorkspaceId_WorkspaceRole` (`WorkspaceId` where `Role = 1`), allows at most one Workspace-role link per Workspace. Strict migration step 5 adds the column and the index.

`Workspaces.ManifestDriftDetectedAt` (nullable `DateTime`, strict migration step 6) is set when a check after a Sync finds `graymoon.json` different from the database, and cleared when they agree, on Dismiss, or when the Workspace repository is disabled. It is reconciliation state, not Git state.

`graymoon.json` itself is not persisted in the database. The database owns its values (Workspace profile, the name, connector and read only state of a Source, `versionFiles`); the file owns the list of repositories and the parts that exist only there (`codegraph`, `codegraphExcludeBuildOutput`, `ai`, per-repository tag pins, the entries of pending repositories). The Workspace name is the folder on this computer and is not stored in the file. Schema, ownership, write, import and drift rules are in section 4A. Feature contexts never run drift detection.

---

## 4. Workspace

`Models/Workspace.cs`, table `Workspaces`:

```text
WorkspaceId
Name                       required, max 200
IsDefault
RootPath                   max 500
LastSyncedAt
IsInSync
ExcludeAiWorkflows         default true
Type                       WorkspaceType: Basic (0) | DotNetDependency (1)
VersioningMode             WorkspaceVersioningMode: None (0) | GitVersion (1)
CiProvider                 WorkspaceCiProvider: None (0) | GitHubActions (1)
ManagedFeatureStorageRoot  max 1000
ManifestDriftDetectedAt    nullable DateTime (TEXT)
PinnedAiProviderId         nullable, max 32 (claude | codex | cursor)
ReferenceDefault           bool, default false: new Source repositories start read only on this computer (strict step 19);
                           effective: LocalReferenceDefault when set, else SharedReferenceDefault
SharedReferenceDefault     bool, default false: graymoon.json workspace.reference (strict step 34)
LocalReferenceDefault      nullable bool: graymoon.local.json workspace.reference (strict step 34)
LocalSettingsProblem       nullable text: why graymoon.local.json is not in effect as written (unreadable, invalid, tracked
                           by Git, or a read only override still pending its check), shown by the read only settings (strict step 34)
Repositories               navigation to WorkspaceRepositoryLink
```

`RootPath` is per Workspace.

`Type`, `VersioningMode` and `CiProvider` are the three independent profile axes (enums in `GrayMoon.Abstractions.Workspaces`). The model defaults are Basic / None / None, so a Workspace in a brand-new database starts as a plain Git Workspace. Strict step 4 (`MigrateWorkspaceProfileColumnsAsync`) adds the three columns as `INTEGER NOT NULL DEFAULT 0` and, only on the run that actually created them, backfills every existing row to `Type=1, VersioningMode=1, CiProvider=1` (DotNetDependency / GitVersion / GitHubActions), so pre-profile Workspaces keep their behaviour. The type is never inferred from whether projects exist. Profile values are never read directly for behaviour: `WorkspaceCapabilities` (derived, never persisted, resolved by WorkspaceId) turns them into flags (02, 06).

`ManagedFeatureStorageRoot` is set the first time a Feature is created (`WorkerPath.Combine(FeatureStorageRootPath, WorkspaceName, "features")`) and is not relocated afterwards, so existing worktrees keep their paths when the Settings value or the Workspace name changes.

`ManifestDriftDetectedAt` is definition reconciliation state (section 3 and 4A).

`PinnedAiProviderId` is the one AI provider pinned for this Workspace on this machine (strict step 10). It is local state only and never written to `graymoon.json`; `WorkspaceAiProviderPins` reads and writes it through the context factory.

`LastSyncedAt` and `IsInSync` describe the special Workspace context's persisted synchronization state (Feature contexts have their own on `WorkspaceFeatureContexts`).

---

## 4A. Workspace definition file (`graymoon.json`)

When a Workspace has a Workspace-role repository, its root holds `graymoon.json`, the shareable definition of the Workspace. Only `IWorkspaceManifestFile` (`GrayMoon.Common/Manifest/WorkspaceManifestFile`, singleton in App and Worker) names, serializes or parses the file; the App's `WorkspaceManifestService` reads and writes it through the Worker (`WorkspaceRepositoryFileAccess`, Worker `WriteRepositoryFile`: temp file + move, `onlyIfChanged`, rejects absolute, `..` and `.git` paths). It is never committed by GrayMoon; changes appear in Git Changes.

### Schema (`WorkspaceManifest`, `version` 1 or 2)

```text
version            int, key "version" (WorkspaceManifestFile.MaxSchemaVersion = 2); a value > 2 is rejected:
                   "Workspace definition schema N is newer than this GrayMoon".
                   Written as the higher of the version the model carries and the version its content needs (2 when
                   any reference or branch is present, else 1). The level is sticky: a version 1 file stays 1 until
                   read only data needs 2; a version 2 file is never written back as 1, even when every repository is
                   writable again. WorkspaceManifestSchemaPolicy.KeepSchema lifts the database-built model to the
                   version of the file on disk and makes every reference explicit (true or false).
                   reference or branch in a version 1 file is rejected
workspace          required object. The local Workspace name is not stored. A leftover name is ignored
                   and omitted the next time the file is written.
workspace.profile  { type: basic|dotNetDependency, versioning: none|gitVersion, ci: none|githubActions }
                   missing -> basic / none / none
connectors[]       { type: "github", url: normalized web root } - GitHub connectors of Source repositories only; NuGet never written
workspace.reference  bool?, lenient; the read only default for new Source repositories. Omitted when null
repositories[]     { name, repositoryUrl (CloneUrl as stored), connectorUrl, reference?, tag?, branch?, commit? }
                   Source role only, never the Workspace repository itself.
                   reference: bool?, lenient. Written (true or false, on every entry, with workspace.reference)
                   only when the default is on or a Source is read only; an entry without it takes workspace.reference
codegraph          bool?, lenient (true/false or "true"/"false"), omitted when null
codegraphExcludeBuildOutput
                   bool?, lenient like codegraph, omitted when null: whether exclude of codegraph.json gets the build output patterns
mcp                bool?, lenient like codegraph, omitted when null: "Let AI agents use GrayMoon" for this Workspace
versionFiles[]     { repository (folder name of a Source or the Workspace repo), path ("/" separators), pattern [lines] }
                   omitted when empty
ai                 { providers: [ { provider: claude|codex|cursor|<unknown kept>, model? } ] }, omitted when null
```

### Ownership

```text
DB-owned    workspace.profile, workspace.reference, connectors, repositories (name/url/connector/reference), versionFiles
File-owned  codegraph, codegraphExcludeBuildOutput, mcp, ai, repositories[].tag / branch / commit pins   (kept on every rewrite;
            ignored by drift; mcp has a copy on this computer, Workspaces.McpEnabled, see below)
Never       anything local: the Workspace name (folder), pinned AI provider, credentials, paths, local ids, the provider
            and model a run used (recorded in graymoon.local.json, section 4B), this computer's read only choices
```

### Serialization and parsing

- `Serialize`: System.Text.Json, camelCase, indented; connectors sorted by `url`, repositories by `name`, versionFiles by `repository` then `path` (all ordinal ignore-case); LF line endings plus a trailing newline. Optional sections are omitted when null.
- `TryParse` (case-insensitive) fails on: empty content, invalid JSON, newer schema, a missing `workspace` object, an invalid tag pin, a versionFile without `repository` or `path`, an `ai` provider entry without `provider` or `providers` that is not a list. A leftover `workspace.name` is ignored.
- `ai` (read into `WorkspaceManifestAi`): unknown and duplicate providers are kept in the file and checked when used (a duplicate or an unsafe model disables that provider with a message; an unknown id shows a notice). Feature contexts read `ai` from the special Workspace's file.
- URL identity (`GrayMoon.Common/Git/RepositoryUrlIdentity`): `NormalizeConnectorUrl` lowercases scheme and host, drops the default port, a trailing slash and `/api/v3`; `NormalizeRepositoryUrl` turns https, http, ssh and scp forms into `https://host/owner/repo` (lower host, no `.git`). The connector URL is `RepositoryUrlHelper.GetWebRootFromConnectorApiBase(ApiBaseUrl)`.

### Tag pins

`WorkspaceDefinitionTagPin`: `tag` plus the full 40 or 64 hex `commit`, both or neither. Recorded in the file only when a Source repository in the special context is checked out on a tag through GrayMoon or a Sync finds it on a tag (`WorkspaceBranchOperations.SetRepositoryTagPinAsync`, `WorkspaceGitService.RecordCheckedOutTagPinsAsync`); cleared when the user leaves the tag through GrayMoon. The Worker's `SyncRepositoryCommand.CheckoutPinnedCommitAsync` checks a freshly cloned Source out at the pinned commit read from the root's `graymoon.json`; an invalid pin or missing commit fails the sync and removes the clone.

### Read only state and the recorded revision

`WorkspaceDefinitionRevisionPin.TryNormalize` decides which pin forms are valid: none, `tag` + `commit`, or `branch` + `commit` on an entry that is read only. `branch` with `tag`, `branch` without `commit`, and `branch` + `commit` on a writable entry are errors that name the repository.

- `BuildFromDatabaseAsync` writes `workspace.reference` and every `repositories[].reference` from the shared columns (`SharedReferenceDefault`, `SharedIsReference`), never from the effective ones, so this computer's overrides never reach the shared file. `WorkspaceRepositoryRevisionPins.CopyOnto` carries `branch` + `commit` from the file onto entries the database marks read only and drops them for the others; a tag pin is always carried.
- `SetRepositoryReferenceRevisionsAsync` records the branch and commit of a read only repository. It is called after a mode change, after a pull of a read only repository and after a manual switch of one, in the special context only. It returns a result and never throws: recording never fails the pull or switch that caused it; the next one records again.
- `IWorkspaceManifestFile.ReadPinnedRevision` gives the Worker the commit and branch of an entry. `SyncRepositoryCommand.CheckoutPinnedCommitAsync` checks a freshly cloned read only Source out with `git checkout -B <branch> <commit>` and sets the upstream when `origin/<branch>` exists. A missing commit removes the clone and fails that repository's sync.
- Restore (`RestoreDefinitionEvaluator`, `WorkspaceRepositoryOperations.RestoreIntoWorkspaceAsync`) sets the shared default and each link's shared state before the first Sync. Import from disk then reconciles a `graymoon.local.json` the folder already holds (section 4B). A folder that already exists and has unpushed commits is kept writable on this computer (`ReferenceImportGuard` writes a local override; without a Workspace repository it changes the database) and the Workspaces page shows the warning.

### Writing

- `BuildFromDatabaseAsync` produces the DB-owned parts, including `versionFiles`.
- `WriteSharedFilesAsync(workspaceId, WorkspaceDefinitionEdit)` is the write of the three shared files (`graymoon.json`, the managed `.gitignore` section, `codegraph.json`) of the target checkout: the main one, or the one of a Feature through `ForContext`. It does nothing without a Workspace repository. Under the gate of the Workspace (04, section 3) it reads and parses the file, joins it with the database, writes it when the content differs, then writes `.gitignore`, and `codegraph.json` when the written definition has `codegraph` true. The names in both come from the written definition.
- `WorkspaceDefinitionMerge.Merge` (pure) joins the two. The file owns the repository list: a listed Source gets the values of the database and keeps its URL, tag, branch and commit; an entry this Workspace does not have (pending) stays as it is, with its connector. Repositories are compared by normalized URL; of two entries with the same URL the first stays, and an entry of the Workspace repository itself goes. Only the edit changes the list: `AddedRepositoryIds`, `RemovedRepositoryUrls` (a removal wins) and `AddAllUnlisted` (write-back and Enable). `WorkspaceDefinitionEdit.None` adds and removes nothing. When the read only default changes, a pending entry without its own `reference` gets the old default written into it. `codegraph`, `ai`, `mcp` and `versionFiles` are kept from the file. Connectors that no entry uses are left out. Without a file every Source is written, with the version files of the database.
- An existing file that cannot be read or parsed, an empty one included, is never replaced, and then no shared file is written: "could not be read ... Nothing was written; fix the file by hand". A rewrite from the database would lose what only the file has.
- The write is conditional on the hash of the content that was read (`ExpectedSha256`). A file that changed in between is not overwritten: "graymoon.json changed on disk. Nothing was written to it."
- The result (`WorkspaceSharedFilesResult`) says `WrittenOrEqual`, `NotWritten` or `NotKnown` (the Worker's answer was lost) for the definition, and names each dependent file that failed. An abort stops the operation only until the definition is sent. A repository name that is not one folder name (`WorkspaceDefinitionMerge.NameThatIsNoFolder`; `RepositoryFolderNameParityTests` holds it equal to the rule of the Worker, `WorkerRepositoryPaths.GetRepositoryNameRejection`) reaches no dependent file; the failure names it.
- `WriteAuthoritativeManifestAsync` writes only the definition, without an edit (Restore and Import). `WriteManagedGitIgnoreAsync` and `WriteCodeGraphConfigAsync` write one dependent file with the names of the definition in its checkout, or of the Sources when it has none, and fail when the definition cannot be read. `SharedFileWriterConventionTests` lists the places that may call these two and `WriteCodeGraphBuildOutputAsync`.
- The shared `mcp` is read and kept, but no GrayMoon page writes it. `GetMcpSettingAsync` reads graymoon.json and graymoon.local.json and stores the effective value in `Workspaces.McpEnabled`, the copy the MCP server reads on every call; a local file that cannot be trusted stores false (fail closed). `GetMcpSwitchAsync` returns that effective value (false without a Workspace repository); a shared read that fails leaves the copy as it was. The files stay the switch: a value pulled from the remote takes effect when Settings next reads it. `SetMcpLocalAsync` writes only graymoon.local.json.
- `SetCodeGraphEnabledAsync` writes `codegraph` true or false, and `codegraphExcludeBuildOutput` in the same write when the save has a value for it, and leaves every other property alone. It fails when there is no Workspace repository (the flag is not stored) or the definition is missing. A later authoritative rewrite keeps the value it wrote. Workspace settings then calls `SyncDefinitionToDiskAsync`, so `codegraph.json` follows the new switch, and starts an index of the Workspace folder only when the Worker reports `Started` or `AlreadyRunning`.
- `WriteVersionFilesAsync` replaces only `versionFiles` and keeps the entries of repositories not linked here (`WithUnlinkedEntriesAsync`). The Versions page calls it after a configuration save, a configured file's removal and Keep GrayMoon's version. It takes the hash of the content the caller compared (`CheckVersionFilesAsync`) and writes with `ExpectedSha256`, so a file that changed since then is not overwritten.
- `SyncDefinitionToDiskAsync` is `WriteSharedFilesAsync` without an edit, with the problem as text. It is called after a profile, read only or CodeGraph change and at the end of a save in the Repositories dialog. Only the shared `codegraph` makes it write `codegraph.json`, never a switch turned on only on this computer. An index build for a Feature is separate: Create Feature (when an index was asked for) and Repair Feature (effective switch on) write `codegraph.json` in the Feature root whatever the shared switch says, and never in the main checkout (`WriteCodeGraphConfigAsync` with the context of the Feature). When the definition of the Feature cannot be read, its result carries the reason (`DefinitionProblem`) and no index is started.
- Managed `.gitignore` (`ManagedGitIgnoreSection`): between `# <graymoon-repositories>` and `# </graymoon-repositories>`, one `/<Name>/` per repository of the definition (sorted) plus `/.codegraph/` and `/graymoon.local.json`, always, so no personal preference changes the shared `.gitignore`; lines outside the markers are preserved byte for byte; CRLF is kept when the file already uses it, else LF; a start marker with no end marker gets a new section appended.
- `codegraph.json` (`CodeGraphConfigFile`): GrayMoon owns `include` (`Name/` per repository of the definition). `include` also overrides each repository's `.gitignore`, so build output would be indexed. The effective `codegraphExcludeBuildOutput` (`graymoon.local.json`, else the `graymoon.json` of the same checkout) decides about `**/bin/` and `**/obj/` in `exclude`: true puts each there once, false removes both (and `exclude` itself when that leaves it empty), no value leaves `exclude` as it is, and so does a local file that cannot be trusted (logged). The file belongs to CodeGraph: other entries and properties are kept, and GrayMoon stores nothing of its own there. A file whose root is not a JSON object, or whose `exclude` is not a list while there is a value, is never overwritten; the message names the cause. `WriteCodeGraphBuildOutputAsync` changes only the two patterns, for a save for this computer: it never creates the file, and leaves every byte when the patterns are right already. `WorkspaceDefinitionEdit.KeepCodeGraphExclude` writes the shared files without a change of `exclude`: a dialog saved with Use CodeGraph off, and attaching a Workspace repository, whose dialog writes `exclude` afterwards when the switch is on.
- Adopting an existing root that already is this repository leaves `.gitignore` and `graymoon.json` untouched.

### Reading into the database

- `CheckVersionFilesAsync` compares `versionFiles` on disk with the database (order, line endings and path separators do not count; entries of repositories not linked here are ignored) and answers `WorkspaceVersionFilesState`. Nothing is stored. `ReloadVersionFilesFromDefinitionAsync` runs only when the user clicks Reload from disk: it imports like a Sync and also removes the configurations of linked repositories the file does not list (the `WorkspaceFiles` rows stay); a missing or unreadable file changes nothing.
- Sync that includes the Workspace repository in the special context imports `versionFiles` (`ImportVersionFilesFromDefinitionAsync` -> `MergeVersionFilesFromDefinitionAsync`, file wins). Entries of repositories not linked here are skipped on import and preserved on write.
- Restore creates the Workspace row as Basic / None / None, applies the file's profile through `WorkspaceProfileTransition`, merges `versionFiles` (`MergeVersionFilesIntoDatabaseAsync`, file wins), and skips the definition rewrite when any repository, connector or version file is missing locally. A leftover `workspace.name` is not a reason to rewrite; the Workspace repository listed as its own Source is ignored. The name chosen in Restore is the folder on this computer.

### Drift

`DetectDriftAsync` (special context only; throws for a Feature context) compares the parsed file with the database:

```text
compared   repositories by normalized URL (added / removed names), connectors by normalized URL, profile type / versioning / ci,
           the read only state of each repository (ChangedReference) and the default (ReferenceDefaultChanged)
pending    PendingConnectors: added connectors that only pending repositories refer to; ListsWorkspaceRepository: the
           file has an entry for the Workspace repository itself, which is no pending repository
ignored    a leftover workspace.name, versionFiles, codegraph, ai, tag pins, the recorded branch and commit
drift      a missing or unparsable file counts as drift, with the reason
```

Triggers: a full or single Sync that includes the Workspace repository, a Workspace-repository branch or tag checkout in the special context, and a non-refs-only hook sync of the Workspace-role repository. Detection runs fire-and-forget in its own DI scope and sets or clears `Workspaces.ManifestDriftDetectedAt`. `WorkspaceManifestDrift.DetectedAt` is the stored value. A removal that stopped after the definition changed, a definition write of an added Source that failed, and the write-back compare as well.

**Banner.** `HasOnlyPendingDifferences` is true when every difference is a pending repository or one of `PendingConnectors`: a write keeps both, so the Repositories page offers no write-back. A pending connector that a listed Source also refers to is not in `PendingConnectors`, because a write gives that Source the connector of the database. `DescribeUnlistedRepositories` and `DescribeReferenceDifferences` are the sentences for the Sources that the file does not list and for the read only state. The page keeps the differences of its last comparison and compares again when the stored `ManifestDriftDetectedAt` is not the one it knows, so a comparison made elsewhere (a removal that stopped, a hook sync) is shown at the next reload. Dismiss and write-back first end a comparison that the page still waits for, so its older result is not stored after them.

**Incoming repositories.** The result also carries `IncomingRepositories`: the entries behind the added names, with URL, connector and read only state. `IWorkspaceIncomingRepositories` (`WorkspaceIncomingRepositories`) uses them. `WorkspaceSyncOperations` calls `AddAsync` after `SyncAsync`, `PullAsync` and `PullLevelAsync` in the special context; it does nothing unless the repositories the operation handled include the Workspace repository. It classifies each entry from stored data (linked already, a Feature exists, known to the repository list, a connector for the host or none), runs `IRepositoryCatalogRefresher.RefreshRepositoriesAsync` only when an unknown repository has a connector, links what is known as Source rows (`IsReference` from the file, inside `DbWriteConflict.RetryAsync`), then calls `MergeVersionFilesFromDefinitionAsync` and `WriteManagedGitIgnoreAsync` and compares again. It never writes `graymoon.json`. The facade syncs the added repositories in the same operation. Nothing about an attempt is stored: the banner's text comes from `DescribeAsync`, which classifies the same way without fetching, so it is always what the stored data says now.

---

## 4B. This computer's settings (`graymoon.local.json`)

`graymoon.local.json` sits next to `graymoon.json` in the root of the special Workspace's Workspace repository checkout. It holds the overrides of one person on one computer, so two people can restore the same definition and still choose their own AI models, CodeGraph, agent access and read only repositories without committing anything. There is one file per Workspace checkout: every context, a Feature included, uses the special Workspace's file, and it is never copied into a Feature worktree. A Workspace without a Workspace repository has no local file and keeps its state in the database as before. `GrayMoon.Common/Manifest/WorkspaceLocalManifest.cs` holds the model, the parser, the serializer and the resolver (`WorkspaceEffectiveSettings`).

### Schema (`version` 1, sparse and strict)

```text
version                  required, 1; any other value is refused ("not supported by this GrayMoon")
codegraph                bool or null: this computer's CodeGraph switch
codegraphExcludeBuildOutput
                         bool or null: whether codegraph.json excludes bin and obj, chosen on this computer
mcp                      bool or null: "Let AI agents use GrayMoon" on this computer
workspace.reference      bool or null: this computer's read only default for Sources added later
ai.providers[]           { provider, model? }: merged with the shared list by provider id (case ignored); a local entry
                         replaces the shared one, a model left out means GrayMoon's default. No credentials or paths
repositories[]           { repositoryUrl (normalized), reference: bool, referenceRevision?: { branch, commit } }
                         referenceRevision only with reference: true and a full commit hash; never a tag
```

Null or absent inherits. Precedence is local, then shared, then the product default. A key the parser does not know, a shared-only key (`versionFiles`, `connectors`, `workspace.profile`, a repository `tag`, `branch` or `commit`), a duplicate provider or repository, or a type that does not fit makes the whole file invalid: it is shown as a problem and never rewritten. `Serialize` writes only what is set, with repositories sorted by normalized URL, two-space indent, LF and a trailing newline; choosing the shared value removes the override instead of repeating it.

### Storage and Git hygiene

`WorkspaceLocalSettings` (scoped) is the only reader and writer:

- `ReadAsync` reads through the Worker (`GetFileContents`). With `checkGit` the Worker also says whether Git tracks the file; a tracked file is not trusted.
- `UpdateAsync` serializes writes per Workspace, then runs the Worker's `PrepareLocalSettingsFile`: it refuses a tracked file (the message names `git rm --cached`; GrayMoon never untracks, never uses `assume-unchanged` or `skip-worktree`), and when the file is not ignored adds `/graymoon.local.json` to the local exclude of the common Git folder (`git rev-parse --git-path info/exclude`) and checks again. Only then does it read, apply the change and write with compare and swap (`WriteConditionalAsync`, the hash of the bytes read, `mustNotExist` for a new file). A conflict re-reads and re-applies, at most 3 times. A file that cannot be read or parsed is never overwritten. It does not touch the database.
- The managed `.gitignore` section always lists `/graymoon.local.json` (section 4A), so a fresh clone ignores it without the exclude.

### Database projection

The file is the source of truth; the database holds a projection that readers use (`IsReference`, `ReferenceDefault`, `McpEnabled` stay the effective values, so every existing reader and the repository policy are unchanged). `WorkspaceReferenceProjection` (`Data/AppDbContext.Reference.cs`) is the only code that sets the shared and local columns and recomputes the effective one.

`ReconcileAsync` brings the projection in step with the file:

- A file that cannot be trusted (unreadable, invalid, tracked) keeps the last projection and stores the reason in `Workspaces.LocalSettingsProblem`. Without a connected Worker nothing is known and nothing changes.
- A repository the file makes read only that is writable now goes through `ReferenceActivationChecker` first. One that is blocked, or cannot be checked, stays writable and is reported as pending ("Read only on this computer is pending: ..."), so work that is only on this machine is never stranded. The file is not rewritten; the next reconcile tries again.
- It runs after every local change, when the Workspace page opens and wherever drift detection runs (`WorkspaceManifestHooks.ReconcileLocalSettingsInBackground`, under the structural lock and skipped while another operation holds it), and when Import from disk adopts a folder.

New Sources (Add, the Workspace dialog's Save, Import, incoming repositories) get the shared default as their shared state; `AdoptNewSourcesAsync` then writes a local override for each when this computer's default differs, and reconciles.

### What reads which file

```text
read only        IWorkspaceReferenceOperations: SetRepositoryAsync, SetAllAsync/SetDefaultAsync with Local, ResetLocalAsync
                 write graymoon.local.json; SetAllAsync/SetDefaultAsync with Shared write the shared columns and graymoon.json
revision         ReferenceRevisionRecorder: a repository read only by a local override records its head in
                 repositories[].referenceRevision of the local file; one read only for the team records into graymoon.json
ai               ReadAiAsync merges both; an untrusted local file fails the read. RecordAiProviderInUseAsync writes only the
                 local file, and only when the effective entry does not name a model
codegraph        GetCodeGraphSwitchAsync is effective (Create / Repair Feature, Workspace settings); the definition sync
                 writes codegraph.json only for the shared switch, but an index build of Create / Repair Feature
                 writes it in the Feature root whatever that switch says; .gitignore always lists /.codegraph/. On this computer with no codegraph.json: setup is required
codegraph...Output GetCodeGraphBuildOutputSettingAsync is effective (Workspace settings). Every write of codegraph.json follows the
                 effective value, so a local value reaches that tracked file; a save for this computer writes graymoon.local.json and the two patterns
mcp              McpEnabled is effective and fails closed; McpWorkspaceSetup.SetLocalAsync writes graymoon.local.json
                 and the context files; AI tools are connected per Windows user, outside the Workspace
drift            compares graymoon.json with the shared projection only; local problems are not drift
```

Old GrayMoon versions ignore `graymoon.local.json`, so on such a version only the shared settings apply.

## 5. Branch and tag inventory

`RepositoryBranches` stores branch/tag inventory per `WorkspaceRepositoryLink`.

Fields include:

```text
BranchName
IsRemote
IsDefault
IsTag
SortIndex
LastSeenAt
```

This table is the persisted ref inventory. Remote rows are stored as `origin/<name>`.

Unique: `WorkspaceRepositoryId + BranchName + IsRemote` (plus the non-unique `IX_RepositoryBranches_WorkspaceRepositoryId`). A workspace checkout runs every repository at once, and each checkout's hook sync can insert the same ref this checkout is inserting. The later writer keeps the row already stored and still writes its other branch changes, so that repository does not show a checkout failure. The checkouts stay parallel. The handling is in `AppDbContext.SaveChangesAsync` (`AppDbContext.BranchRows.cs`), not in each writer: every save of any context drops an added branch row whose key is already stored and writes the rest, so the push completion, the state writer (`ApplyAsync` / `ApplyBatchAsync`, including the project-merge save), the hook sync and fetch all survive a lost race, and a new writer is covered by default. A save that adds branch rows opens a transaction first (on SQLite that is `BEGIN IMMEDIATE`, which takes the database write lock), reads under that lock which of its added rows are stored, drops those, inserts the rest and commits; when the caller already has a transaction open, that one holds the lock. No other writer can commit between the read and the insert, so the insert of a stored row is never sent and nothing is retried. A unique violation that still occurs (two added rows with the same key in one save) is a real conflict and is rethrown. The same save also survives the opposite race, a row that another writer removed first: Return to Default deletes the local branch, the `reference-transaction` hook reports the same deletion, and both the hook sync and the operation's own result remove the row. EF Core reports the second one as `DbUpdateConcurrencyException`. When every row it names is a branch row, the save forgets the rows it wanted to remove (they are gone), stores the rows it wanted to update again (this writer still lists them, and the later save decides, as for every row that did not collide) and is repeated, at most three times. A conflict on any other kind of row is rethrown. Test anchor: `BranchRowSaveRaceTests`. Before this the read ran without the lock, the losing insert failed, EF Core logged two errors with a stack trace, and the save was repeated (App logs of 2026-11-25 and 2026-11-26). Without it, a first push of a new branch could fail after one level when the hook sync stored `origin/<branch>` while the push waited on the Worker, ending Push Updated early. `BranchRowSaveRaceTests` covers each path; `RepositoryBranchWriterRaceTests` proves on a database file in WAL mode that a competing insert is refused as busy during the save.

`Services/Workspaces/RepositoryBranchWriter` is the single owner of branch row changes. `PersistAsync` is the authoritative full refresh; `AddLocalBranchesAsync`, `AddRemoteBranchAsync`, `RemoveBranchAsync`, `PruneRemoteBranchesAsync` and `ToRemoteBranchName` (the one place the `origin/` normalization happens) handle incremental changes and never touch tag rows. The writer changes `RepositoryBranches` rows only: the tag a checkout is on, `HasNewerTag` and the upstream flag are per-context state, written by `WorkspaceRepositoryStateWriter` (`ApplyTagRefreshAsync` for a tag refresh, `ApplyAsync` for the upstream flag) to the context the refresh, fetch or delete ran in, and mirrored onto `WorkspaceRepositoryLink` only for the special Workspace. Package restore (`WorkspaceGitService.GetSkippedRepositoryIdsAsync`, through the operation policy) reads the tag pin the same way: the link for the special Workspace, the context state for a Feature. Test anchor: `FeatureContextBranchRefreshScopingTests`. `WorkspaceGitService`, `WorkspaceBranchOperations` (create, set-upstream, delete) and Return to default delegate to it. `WorkspaceFeatureOperations` records the remote row of a parent branch that Create published or found on the remote, records the Feature branch after Create and Repair, and removes rows only after git confirms the delete (Remove local, Remove remote, roll back); Kept, KeptUnmerged and Failed leave the row. Each Feature write uses its own DI scope, and a failed row write is logged and reconciled by the next branch refresh, so it never fails an operation whose git work already succeeded.

Quick Fetch (`WorkspaceGitService.QuickFetchAsync`, also the refresh the Feature removal queue runs before a removal) writes the tag rows and the local and remote branch rows the Worker's `FetchCommits` listed after its pruning fetch, through `WorkspaceRepositoryStateWriter` with `BranchesProbed`; when the Worker could not list the branches it refreshes only tags and leaves branch rows alone. Branches created or deleted outside GrayMoon arrive through the `reference-transaction` hook as a branch-lists-only snapshot. Remaining exceptions to the single-owner rule: `WorkspacePushService` still adds remote rows inline, and `BuildSnapshot` injects the expected Feature branch at display time only. Test anchor: `FeatureBranchPersistenceTests`.

Never drop, cap or delay tags to speed up sync.

Current checkout identity is stored separately on the Workspace repository link through `BranchName` / `CheckedOutTag`.

Synthetic detached-head placeholders are explicitly filtered out and must never be persisted as real branch names.

Known gap: the unique index does not include `IsTag`, so a tag and a local branch with the same name collide on insert in `RepositoryBranchWriter.PersistAsync`.

---

## 6. Project persistence

`WorkspaceProjects` stores projects discovered in Workspace repositories, per Feature context.

Current uniqueness (`IX_WorkspaceProjects_Context_Repo_Identity`, partial: non-null key and context):

```text
WorkspaceFeatureContextId + RepositoryId + IsGenerated + ProjectIdentityKey
```

`ProjectIdentityKey` is the case-folded normalized `ProjectFilePath` for a physical project (`ProjectIdentity.PhysicalKey`) and the case-folded `PackageId` for a generated row (`GeneratedKey`); `WorkspaceProject.RefreshIdentityKey()` maintains it. Project names are not unique. `WorkspaceFeatureContextId + RepositoryId + ProjectName` and `WorkspaceId + RepositoryId + ProjectName` remain as non-unique indexes (`IX_WorkspaceProjects_Context_Repo_Name`, `IX_WorkspaceProjects_Workspace_Repo_Name`). Each Feature gets its own copy of the physical project rows and their `ProjectDependencies` edges when it is created; generated projects stay on the special Workspace context.

Project fields include:

```text
ProjectName
ProjectType
ProjectFilePath
TargetFramework
PackageId
IsGenerated
MatchedConnectorId
```

`MatchedConnectorId` is written by `PackageRegistrySyncService`. A registry lookup that throws is logged at warning and is not a miss: when no registry has the package and at least one lookup failed, the stored value is left unchanged so the next sync retries (test: `PackageRegistrySyncLookupFailureTests`).

### Project classification and packaging

The Worker classifies each `.csproj` (`CsProjFileParser`), in this order:

```text
test package reference, also with OutputType Exe                            -> Test
  (Microsoft.NET.Test.Sdk, xunit, xunit.v3, xunit.v3.mtp-*, xunit.v3.core, xunit.v3.core.mtp-*, NUnit, MSTest.TestFramework;
  read from the project file only, not from Directory.Build.props)
OutputType Exe / WinExe                                                     -> Executable
Sdk="Microsoft.NET.Sdk.Web"                                                 -> Service
otherwise package vs library (IsPackagedAsNuGet):
  effective IsPackable = false   -> Library, even with a PackageId
  effective IsPackable = true    -> Package, even without a PackageId (stored PackageId = effective PackageId or project name)
  IsPackable unset               -> Package only when the effective PackageId is non-empty
```

The SDK default "class libraries are packable" is deliberately not adopted, and `GeneratePackageOnBuild` is not consulted.

Effective `IsPackable` / `PackageId` come from `ProjectPackagingResolver` (Worker, no MSBuild evaluation). Layers, later unconditional values winning:

```text
1. nearest Directory.Build.props (walking up to the repository root only),
   plus parents it imports through GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../') (parent first)
2. the .csproj in document order, including literal relative unconditional imports inside the repository
   and property groups that are direct children of an unconditional Target
3. nearest Directory.Build.targets (same GetPathOfFileAbove parent chain)
```

`ImportDirectoryBuildProps` / `ImportDirectoryBuildTargets = false` in the project are honoured. Imports are followed to `MaxImportDepth = 16`, cycle-safe. Not evaluated (by design, documented on the class): conditions (a conditional property group, property or Target is skipped), wildcard imports, other property functions, `Choose`/`When`, SDK and NuGet props/targets, files outside the repository root, and disables through environment or global properties. A value that still contains `$(...)` does not change the effective value.

Generated projects represent virtual/package-producing entities inferred from GrayMoon configuration or CI behavior.

They are intentionally protected from deletion by normal physical project reconciliation.

Generated rows are workspace-global and belong to the special Workspace context. `WorkspaceProjectRepository.SyncGeneratedPackageDependenciesAsync` takes the context whose file check resolved the packages: only the special Workspace context creates and removes generated rows, so a Feature whose version file is missing or different never drops a package for the whole Workspace. Each context updates and removes only the edges of its own consumer projects, so each context's edge carries the version that context resolved. The special Workspace context also adds a missing edge for another context's consumer (a new Feature has the edge before its own first check) and never changes it afterwards. Test anchor: `WorkspaceProjectRepositoryGeneratedPackageTests`.

---

## 7. Project dependencies

`ProjectDependencies` stores internal project relationships.

Each row connects:

```text
DependentProjectId
ReferencedProjectId
Version
```

Only Workspace-internal package relationships become persisted project dependency edges. The package-target index (`PackageTargetIndex` in `WorkspaceProjectRepository.Merge.cs`) is keyed by non-empty effective `PackageId` only, with no `ProjectName` fallback, so a project that is not a package (section 6) is never a dependency target. A physical producer wins over a generated row of the same id; more than one producer is ambiguous, creates no edge and logs a warning naming the producers. The referencing projects are stored in `AmbiguousPackageReferences` (dependent project, package id, version) so the Packages page can list them. That list is replaced when the consumer is scanned, deleted with the consumer project, and deleted when the context no longer has any project with that package id. It is not a graph edge: dependency levels and synchronized push still ignore an ambiguous package. The next scan of the consumer after a single producer remains writes the normal edge and removes the usage row. Dependents are matched to rows by physical path. Edges whose referenced project stopped being a unique producer are dropped (and logged as needing a consumer rescan) and levels recomputed. Generated package rows keep a `PackageId` and take part.

Project snapshots reach the database through one entry point, `WorkspaceProjectRepository.ReconcileProjectSnapshotAsync` (`WorkspaceProjectRepository.Reconcile.cs`), used by the manual refresh (all repositories and a single repository), the sync state writer (single and batch). Each repository result is a `ProjectScanOutcome`: `Success`, `EmptySuccess` (an authoritative empty scan removes the repository's physical projects, never generated rows) or `Failure` (failed, cancelled or not scanned: its projects and edges are left untouched and its repository type is not changed). The call takes the projection gate once; when it merges both projects and edges it runs them in one database transaction, so a fault rolls back the whole projection, while a projects-only call is a single `SaveChanges`, already atomic, and stays off an explicit transaction because every other writer waits while a transaction is open. It is refused inside a transaction the caller already opened, because the projection gate comes before the transaction. Worker discovery always happens before the call. The batched sync still merges the whole edge graph in `WorkspaceGitService.PersistVersionsAsync` right after the projects commit, so its projects and edges are two commits.

The project graph is later collapsed into repository-level relationships and dependency levels.

---

## 8. Custom repository dependencies

`WorkspaceRepositoryCustomDependencies` stores explicit user-declared repository dependencies.

Unique:

```text
DependentWorkspaceRepositoryId
ReferencedWorkspaceRepositoryId
```

These are merged with implicit relationships discovered from project references and configured files.

The UI prevents circular dependency choices and distinguishes user-declared edges from implicit locked edges.

`WorkspaceRepositoryCustomDependencyRepository` reads and writes the rows; the user edits them in `CustomDependenciesModal`.

---

## 9. Dependency-level projection

Repository-level dependency metrics are currently persisted on `WorkspaceRepositoryLink`.

They include:

```text
DependencyLevel
Dependencies
UnmatchedDeps
RepositoryType
```

Configured file references contribute additional diagnostics:

```text
OutOfDateFileLines
OutOfDateFileRepos
TotalFileConfigRepos
HasSelfFileVersionToken
```

The repository grid reads these values directly.

How the level is calculated (`WorkspaceProjectRepository.DependencyStats.cs`): a topological sort of the repositories (Kahn's algorithm: take every repository without open dependencies, give it the current level, remove its edges, go on with the next level). Level 1 has no dependencies. When a cycle leaves repositories over, no repository gets a level. The edges are merged before the sort (`BuildRepoDependencyEdgeSetsAsync`): project `PackageReference` entries, generated packages, repository tokens of version files (`{@repository}`, `{@repository:branch}`, `{@repository:commit}`) and the user's custom dependencies.

The Workspace-role repository takes part, but it is always stored as the top level (highest source level + 1), and an edge that points at it is dropped (`IsEdgeIntoWorkspaceRole`), so it never closes a cycle and is updated and pushed last.

The levels drive the grouping of the grid, the order of the synchronized push and the dependency update. `ImplicitReferencedRepoIdsBySource` gives the implicit references of one repository split into `FromProject`, `FromFile` and `FromPackage`, so the interface can say where an edge comes from.

A batch recomputation must operate on a complete snapshot after all repository changes in the batch have been persisted.

---

## 10. Configured files

### WorkspaceFile

Represents a user-selected file in a Workspace repository.

Fields include:

```text
WorkspaceId
RepositoryId
FileName
FilePath
IsMissingOnDisk
```

`FilePath` is relative to the repository root.

### WorkspaceFileVersionConfig

One optional version-pattern configuration per file.

The pattern contains repository tokens used to validate or update file lines.

### WorkspaceFileLineStatus

Persists current mismatch details for configured file tokens.

Typical data includes:

```text
WorkspaceId
WorkspaceFeatureContextId
RepositoryId
FilePath
FileName
TokenName
CurrentValue
ExpectedValue
NotCheckedReason
```

Unique: `WorkspaceFeatureContextId + RepositoryId + FilePath + TokenName`.

This table supports diagnostics and dependency badge computation. Every check deletes the rows of its context and writes them again.

A row is either a token that was compared and is out of date (`CurrentValue`, `ExpectedValue`), or a token the check could not compare (`NotCheckedReason` set, the values null). There are two such cases: a `{@Repo:commit}` token of a repository whose HEAD commit the context has not stored, and a `{@Repo}` token of a repository without a version (GitVersion failed) in a Workspace that uses repository versioning. A token that names a Workspace repository the Feature does not have is not applicable: it is not compared, not reported and not counted, also when the Worker cannot read the file, and Update leaves its line as it is. A version that is still being calculated for a new Feature (`GitVersionPending`) is not reported, and neither is a `{@Repo:branch}` token of a repository without a branch: a tag pin or a read only snapshot has none on purpose, and a badge for it could never be cleared. A token that was not checked counts in `OutOfDateFileRepos` like an out-of-date one, so the file never looks up to date; the badge tooltip shows "not checked" and the reason.

The check (`WorkspaceFileVersionService.CheckAndPersistFileVersionStatusAsync`) takes every expected value from the context's stored state: the effective version, `BranchName` and `HeadCommit` of `WorkspaceRepositoryContextStates`. It makes no `GetHeadCommits` call. Every configured file is sent to the Worker, also one whose tokens all have no value (with nothing to compare), so its missing-on-disk state is refreshed by every check; a file the Worker reports missing has no "not checked" rows. A Feature never reads the Workspace's row or the link for a value. Only the update (`UpdateAllVersionsAsync`), whose value is written into a file and committed, reads the commit from the checkout. `DependencyUpdateOrchestrator` reads the commits its tokens name once at its start (`ReadLiveCommitTokenHeadsAsync`), stores them through `WorkspaceRepositoryStateWriter.WriteHeadCommitsAsync` and stops when one cannot be read.

`HeadCommit` is written with replace semantics whenever a snapshot probed identity (`WorkspaceRepositoryStateWriter.ApplyIdentity`): a blank commit clears it. Every path that moves HEAD stores the new one:

```text
hook syncs, Sync, Pull, Push, Undo Push        RepositoryStateProbe / the command's snapshot
Update (commits with hooks off)                RefreshRepositoryVersion after the commits; a repository that could not be
                                               refreshed, or was not reached before an abort, gets the repository error
                                               "... The commit was made, but the repository's commit and version were not
                                               refreshed. Sync the repository."
New Branch, Create Branches, Prepare Workspace CreateBranch returns headCommitSha in every case
Return to Default                              the state in the response, also when it failed at the pull after the checkout
Update, Update and Push, Prepare Workspace     the commits version files name are read from the checkouts at the start
```

A notification or response without a state snapshot is not applied: a hook notification without `State` is logged and ignored, a pull that reports none writes only the sync status, and a successful Return to Default without one is reported as a failure. `RefreshRepositoryVersion` fails for a folder that is not there. What still cannot be detected is a HEAD moved with no hook GrayMoon hears (`git reset`, a rebase, a foreign `core.hooksPath`, a notification lost while the Worker was disconnected): the badge compares with the old commit until the next hook, Sync or Update.

`WorkspaceFile` and `WorkspaceFileVersionConfig` are shared by all contexts of a Workspace. Per-context file presence (`IsMissingOnDisk`, `LastCheckedAt`) is stored in `WorkspaceFileContextStates`. A file that is missing in a context is left out of the badge counters and of the version update there.

---

## 11. Pull request projection

`WorkspaceRepositoryPullRequests` is one-to-one with `WorkspaceRepositoryId` and serves the special Workspace context. Per-context PR state lives in `WorkspaceRepositoryContextPullRequests` (unique `WorkspaceFeatureContextId + WorkspaceRepositoryId`).

Persisted fields include:

```text
PullRequestNumber
State
Mergeable
MergeableState
HtmlUrl
MergedAt
ChangedFiles
LastCheckedAt
```

This allows the repository grid to render PR state immediately after page refresh.

The service refreshes the projection for the current branch and clears/reconciles stale PR state after branch changes.

---

## 12. Actions projection

`WorkspaceRepositoryActions` is one-to-one with `WorkspaceRepositoryId` and serves the special Workspace context. Per-context Actions state lives in `WorkspaceRepositoryContextActions` (unique `WorkspaceFeatureContextId + WorkspaceRepositoryId`).

It stores:

```text
aggregate status
HtmlUrl
UpdatedAt
BranchName
RunId
WorkflowId
WorkflowName
WorkflowsJson
LastCheckedAt
```

Each workflow object inside `WorkflowsJson` also keeps `RunStartedAt` (GitHub `run_started_at`) next to `UpdatedAt`, so the Actions grid can show wall-clock duration without another API call or a new column.



The persisted `BranchName` is used to verify that cached workflow state belongs to the repository's current branch.

---

## 13. Git Changes persisted read model

### WorkspaceGitRepositoryStatus

One row per `WorkspaceRepositoryId`.

Stores the latest Worker-reported snapshot metadata:

```text
SnapshotVersion
BranchName
HeadCommit
detached/unborn flags
merge/rebase/cherry-pick state
staged/changed/conflict counts
ContentVersion (context table only; migration 39)
insertions/deletions (working tree and staged; null when they are not known)
LineStatsReason, StagedLineStatsReason (context table only; migration 46)
scan/persist timestamps
ContentDigest, PathCount (nullable; migration 14)
last error (stored in the context table only)
LastErrorVersion (context table only; migration 45)
```

`SnapshotVersion` orders the Worker's snapshots. `ContentVersion` is the version of the snapshot that last changed what the uncommitted files are: it takes the new snapshot's version when the entry rows differ, when `HeadCommit` changed, or when it was null. Line counts and a repeated identical scan do not move it. The line counts are always those of the stored files or null; null with a reason (`GitLineStatsReasons`) is a count that failed, null without one is a count that nobody has made yet (`07-git-changes-projection-and-tree.md`, section 3). Branch Activity uses it to tell whether its list of uncommitted files is current.

Feature contexts use `WorkspaceGitContextRepositoryStatuses` (unique `WorkspaceFeatureContextId + WorkspaceRepositoryId`) and `WorkspaceGitContextChangeEntries` with the same shape. `ContentDigest` (SHA-256 over every entry plus the status fields the page shows) and `PathCount` are computed in `GitChangesSnapshotPushHandler` so the page can skip a repaint for identical content. Legacy writes are off by default (`GitChangesOptions.WriteLegacyGitChangesTables`), so the special Workspace context writes only the context tables. The legacy `WorkspaceGitRepositoryStatus` and entry tables are used only by the one-time upgrade copy and by row cleanup. The Merge pull request dialog and bulk merge read the uncommitted count (staged + changed) from the special Workspace context status row; no row means 0.

A failed read sets `LastErrorCode`, `LastErrorMessage` and `LastErrorVersion` and keeps every other column and the entries of the last good read. While an error is stored, the state of the repository is not known. Which read wins is decided by the versions (`07-git-changes-projection-and-tree.md`, section 3). When the first read of a repository fails, its row has the error, zeros and `SnapshotVersion` 0: it has no result (`WorkspaceGitContextRepositoryStatus.HasResult`), and the readers that take a row for a good read leave it out. The older table stores no error. Its error columns are read only by the one-time upgrade copy.

### WorkspaceGitChangeEntry

Stores changed paths for the latest snapshot.

After a new snapshot the entries of the repository are exactly the entries of that snapshot, but only the differences are written: `GitChangesSnapshotPushHandler` reads the stored rows inside its transaction and `GitChangesRowDiff` compares whole rows (every stored column except the key), counting equal ones, because one path can have more than one entry. Rows that are gone are deleted and rows that are new are added; a changed row is one of each. An unchanged snapshot writes no entry row, but still updates the status row and moves the context's `StateRevision`. The context entries and, while they are written, the legacy entries are stored the same way. There is no cap on entry count.

Fields include:

```text
Path                 MaxLength 2000
OriginalPath         MaxLength 2000
IndexChange
WorktreeChange
IsTracked
IsConflicted
IsSubmodule
```

The context table also has `FileWriteTicks` and `FileLength` (nullable; migration 39): the last write time and length of the file on disk when the Worker scanned it (`04-runtime-communication-and-concurrency.md`, section 9). The stamp is part of the row comparison, so a file that was saved again keeps its row and gets the new stamp, and it is not part of `ContentDigest`. `IndexId` (nullable; migration 47) is the id of the staged content, for a file with a change on both sides only: another part of it can be staged without a save, and then nothing else in the row differs. It is part of the row and not of `ContentDigest`. The legacy tables carry neither.

The page reads these rows instead of invoking Git during rendering. `WorkspaceGitChangesReadService` loads **all** context entries for the selected Feature context into `WorkspaceGitChangesView` in one query (grouped by repository). Status rows (`StagedCount` / `ChangedCount` / `ConflictCount`, optional line stats) are the only aggregated fields; folder summaries are not persisted.

See `07-git-changes-projection-and-tree.md` for the full projection and tree pipeline.

---

## 13A. Branch history

The App keeps the history of every checkout that Branch Activity has shown: the commits of its branch and the paths each commit changed. It holds no file content. The tables are a cache of what Git says and can be deleted; the next opening reads them again. How they are filled is in `04-runtime-communication-and-concurrency.md` (section 9C).

### WorkspaceGitContextBranchHistories

One row per `(WorkspaceFeatureContextId, WorkspaceRepositoryId)` (unique), with `ON DELETE CASCADE` from the context and from the `WorkspaceRepositoryLink`.

```text
BranchName, TipSha                      the branch and HEAD the stored commits were read for
RangePolicy, Coverage, Reason           which commits belong to the range and how complete they are
ParentRef, ParentSource, ExcludedShas   what the range was measured against
AnchorSha                               the commit playback starts from; null = the empty tree
StickyAnchorSha, RecordedBaseSha        the anchor kept for a default branch, and the recorded origin of the branch
RangeKey                                SHA-256 over the range; an unchanged key lets the Worker answer "not modified"
Generation                              raised by every published change
State                                   Missing, Loading, Ready, Stale, Deferred or Failed
LastError
SpineCount, CommitCount
RefreshedAtUtc                          when the stored answer was written, not when it was last checked
LastViewedAtUtc                         when Branch Activity last showed it
```

A read that fails, is deferred or cannot reach the repository changes only `State`, `LastError`, `Coverage` and `Reason`. The commits and the columns that describe them always come from one read.

### WorkspaceGitContextCommits and WorkspaceGitContextCommitFiles

```text
commit   HistoryId (cascade), Sha (unique in the history), Ordinal (1 = oldest), ParentShas (space separated),
         AuthorName, AuthoredAtUtc, CommittedAtUtc, Subject, SpineIndex, MergedBySha,
         Flags (IsMerge = 1, IsIntegration = 2, IsShallowBoundary = 4), FileCount
file     CommitId (cascade), Seq, Kind, Path, OriginalPath, Similarity, OldMode, NewMode, OldBlob, NewBlob
```

`SpineIndex` is the place on the first-parent chain from HEAD; a commit that came in through a merge has `MergedBySha` instead.

### Cleanup

- Remove Feature deletes a repository's history in the transaction that marks its Feature row `Removed`, and the Feature's histories with its other projections. `WorkspaceRepositoryLinkCleanup` deletes them when a repository is unlinked.
- When the App starts it deletes histories whose context or link is gone or whose Feature row is `Removed`, and histories that were last viewed more than `BranchHistory:RetentionDays` (90) days ago. Commits are deleted 200 per transaction; the history row is first marked `Missing`. This runs at start only.

---

## 14. RepositoryStateSnapshot and partial writes

`WorkspaceRepositoryStateWriter` is a central correctness mechanism.

Worker operations do not always probe every category of repository state.

For example, one operation may know:

```text
branch
GitVersion
outgoing/incoming
```

but not project or tag details.

The state writer therefore accepts write options / probed groups and only updates fields whose values are authoritative for that operation.

Do not replace this with a naive "copy all response properties to the row" implementation.

A context gets a `WorkspaceRepositoryContextStates` row only for a repository it has. The state writer creates one for every repository row that is not `Removed`; the dependency stats recompute, the version file counters and the seed of a new Feature create and change rows of members (`Ready`) only. In a Feature a dependency counts only when both repositories are members, and Update rewrites a package reference only then.

---

## 15. Project merge semantics

Project reconciliation for a repository:

```text
discover projects
compare with persisted physical projects
add new
update existing
remove disappeared physical projects
preserve generated rows
rebuild relevant dependency edges
recompute repository graph metrics
```

Projects are matched by physical path (the project identity key); the worker derives the PackageId from (local `PackageId` element, then `AssemblyName`, then file name), so a project whose classification changes (for example `IsPackable=false` added) is updated in place (type `Library`, `PackageId` null) on the next sync; no migration is involved.

Only `DotNetDependency` Workspaces persist project rows: `WorkspaceRepositoryStateWriter` drops project data unless `WorkspaceCapabilities.DiscoversDotNetProjects`, and Workspace-wide recompute goes through `WorkspaceStateRecomputeScope.RecomputeDependencyStatsAsync`.

This logic is central to dependency-aware orchestration.

---

## 16. PR and Actions cache philosophy

PR and Actions rows are caches, not configuration.

The branch on which they were obtained matters.

A cached remote state that belongs to a previous branch must not be shown as if it belongs to the current branch.

This is why branch transitions trigger reconciliation/refresh.

---

## 17. Settings and preferences

GrayMoon uses persisted Settings for application preferences and defaults.

Examples include:

```text
default Workspace root
UI preferences
last selections
other application settings
```

Keys are defined in `AppSettingRepository`:

```text
WorkspaceRootPath
FeatureStorageRootPath   (Feature worktree root; empty means {userprofile}\.graymoon from the Worker)
Terminal.ShowByDefault     (default true: GetTerminalShowByDefaultAsync, read by the layout and Settings)
Terminal.TransparentBackdrop
Sidebar.Collapsed
TopBar.Show
OpenIn.WindowsApp.{cursor|claude|codex}   (the way the Open-in button opens the agent, OpenInWayIds.FromStored:
                           cli = command line (Grok CLI for cursor), cursorAgent = Cursor Agent (cursor only),
                           app = Windows app, true = Windows app as an earlier version saved it;
                           no value or false = no saved choice, the first way of the list.
                           For cursor it also names the CLI that AI text uses: cli = grok,
                           cursorAgent = cursor-agent, else the Worker's own order)
Security:WorkerSecretSeen   (true once a Worker presented the correct Worker secret; from then on a Worker without one is rejected)
```

Per-Workspace preferences live on their own rows, not in Settings:

```text
WorkspaceSelectedFeatureContexts   last selected Feature context per Workspace (section 22)
WorkspaceOpenInRecentTools         Open-in tools pinned on the feature-selector bar (PK WorkspaceId + ToolId; Position = left-to-right order)
Workspaces.PinnedAiProviderId      AI provider pinned on this machine (section 4)
```

Environment variables for the AI agents GrayMoon starts (Worker page, Environment tab) are machine-level and have their own table:

```text
AgentEnvironmentVariables          one row per variable: Scope ("all" or an AI provider id: claude, codex, cursor),
                                   Name (NOCASE; unique with Scope, so a scope lists a name once whatever its case),
                                   ProtectedValue (encrypted with ITokenProtector like a connector token, section 18),
                                   Position (grid order)
```

`AgentEnvironmentStore` (singleton, factory-created contexts) is the only reader and writer. `SaveAsync` replaces the list in one transaction after `AgentEnvironment.ListError` (Common) accepts it; `ApplyFixAsync` adds or extends one row when an agent fails for a reason a variable fixes; `ImportHostValuesAsync` adds a row for a known variable the user already has set on the Worker host (once per App process, from the first host check), never for a name the agent already gets from the list. All three run behind one gate. `ResolveAsync(providerId)` gives the variables one agent starts with: every `all` row, then the agent's own rows on top. A row whose value cannot be decrypted is left out and logged. The list is never written to `graymoon.json`, because a value can be a key or a token.

AI provider and model choices shared with the team are in the `ai` section of `graymoon.json` (section 4A), not in the database. Process-level options (for example `AiGeneration:TimeoutSeconds`, `Sync:MaxConcurrency`, `TokenKey`) come from ASP.NET Core configuration, not the Settings table.

A Workspace-specific persisted value should take precedence over a global default where the domain supports per-Workspace configuration.

### State kept in the browser

The Git Changes page keeps view state in the localStorage of the browser, not in the database:

```text
graymoon.gitChanges.tree.{workspaceId}.{contextId}        closed and decided folders of the tree
graymoon.gitChanges.selection.{workspaceId}.{contextId}   selected file
graymoon.git-changes.md-view                              view of a markdown file
graymoon.activity.v1.{workspaceId}.{contextId}            Branch Activity (09-branch-activity.md), with an index in graymoon.activity.v1.index
graymoon.activity.v1.sky                                  theatre mode of Branch Activity (the button Theatre), on unless it is 0; the name is from when it was only the stars
graymoon.activity.v1.sound, .soundTheme                   sound of Branch Activity and its theme
```

---

## 18. Secret storage

Connector tokens are encrypted before persistence; callers go through `ITokenProtector` and never implement encryption themselves. The database never holds cleartext tokens.

```text
Cipher       AES-256-GCM (AesGcmTokenProtector)
Format       v2:KEYID:BASE64(IV || CIPHERTEXT || TAG)
Key source   TokenEncryptionKeyProvider, in precedence order:
  1. TokenKey configuration (settings or environment) - always wins, never replaced;
     key id = TokenKeyId, else "configured"; a value that is not 32 bytes is derived to 32 bytes with a warning
  2. per-install key file graymoon.key next to the database (path from DatabasePathResolver):
     random 32 bytes generated on first start; DPAPI CurrentUser on Windows, file mode 600 elsewhere; key id "install"
  3. if the key file cannot be read or created: log an error and use the legacy key (startup never fails);
     the next start tries the file again
Legacy key   the old source-derived key, key id "default" (LegacyKeyId), kept decrypt-only forever
```

At startup, right after migrations, `TokenReencryptionService.ReencryptLegacyTokensAsync` re-encrypts every token that still carries the legacy key id onto the current key. It never throws; a token that cannot be decrypted is left alone and connector health reports "Token needs to be re-entered."

Runtime operations obtain decrypted credentials through the connector layer; the Worker receives tokens per command and passes them to git as `-c http.extraHeader=...`, never writing them to disk.

The operation journal of AI (MCP) operations, `OperationReceipts` (strict step 29, `OperationJournal`), has one row per operation an agent started: id, intent, Workspace and context, grant, the agent's idempotency key and the SHA-256 fingerprint of its arguments (unique per grant, intent and key), execution state, outcome, a bounded summary (2,000 characters) and per-target results (200 targets, the message and each text of the target's detail at most 300 characters; `TargetsJson` is a list, or an object `{targets, detail}` when the operation reports a detail: its next action and its Feature), the cancel request and the times. It never holds a prompt, a secret, a diff or command output. The row is written when the work starts, before it can change anything, and updated when the operation settles, before its lock is released. At App start every row that did not settle becomes RecoveryRequired with outcome Unknown; GrayMoon never runs it again. Settled rows are deleted after 7 days or past 1,000 per Workspace; RecoveryRequired rows stay. `OperationHolds` holds a person's stops on AI work (a context, or the whole Workspace when `ContextId` is null; active while `ReleasedAt` is null). `OperationApprovals` holds one-time approvals of AI operations: grant, intent, scope, argument and evidence fingerprints, state (Pending, Approved, Denied, Expired, Consumed), expiry and `ConsumedByOperationId` (nullable, strict step 44): the operation that used the approval, written in the same update as Consumed, so a repeated call gets the receipt of that operation. It is null in an approval that was not used and in rows used before the column existed. It has no foreign key, because the journal deletes old receipts. Operations a person starts are not journaled.

The context id in `OperationReceipts`, `OperationHolds`, `OperationApprovals`, `MergeAuthorizations` and `WorkAuthorizations` has no foreign key, so these rows outlive their Feature and Workspace. What is still open in the last three is ended by `RemovedContextApprovals` in the transaction that deletes the Feature or Workspace: pending and approved rows become Expired (`OperationApprovals`) or Closed (the two authorization tables), and a Running merge authorization is closed by its run. Receipts stay as history, and holds stay until a person resumes. A new table of requests or approvals with a context id is added there in the same change.

The merge workflow's authorizations, `MergeAuthorizations` (strict step 30, renamed from `IntegrationAuthorizations` with its `ReturnToDefault` column by step 32 on a database already past step 30; `MergeAuthorizationStore`), are separate from grants and one-time approvals: one row per authorization an agent requested for a Feature, with the grant, Workspace and context, the frozen repository ids (comma separated), the merge method (`Method`, -1 when each repository has its own) and the method per repository (`Methods`, strict step 35, null on older rows), wave limit, whether each merged level returns to default (`ReturnToDefault`, Workspace context only), whether it authorizes the whole wrap of the context (`Wrap`, strict step 33, default 0), the SHA-256 fingerprint of the plan the person saw and the plan itself, one line per fact (`PlanLines`, strict step 35, null on older rows), so a refused run can say what changed, a bounded summary (4,000 characters), state (Pending, Approved, Denied, Expired, Revoked, Running, Closed) and its times. A request lapses after 30 minutes; an approval lasts 4 hours and starts one run; the row is closed when that run ends, or when its Feature or Workspace is deleted before a run started. Only GrayMoon's UI approves, denies or revokes one (`HumanOnlyDecisionConventionTests`); a denial places an ApprovalDenied hold on the Feature.

Work authorizations, `WorkAuthorizations` (strict step 37; `WorkAuthorizationStore`), let one client commit, or commit and push, in one Feature for a time: id (`AuthorizationId`, primary key), `McpGrantId`, `WorkspaceId`, `ContextId`, `Capabilities` (Commit, or Commit and RemotePush), the agent's `Note`, `RequestedHours` (null: the default), `State` (Pending, Approved, Denied, Expired, Revoked, Closed), `RequestedAt`, `DecidedAt`, `ExpiresAt` and `LastUsedAt`. The unique filtered index `IX_WorkAuthorizations_Open` allows one pending or approved row per grant and context. A request lapses after 30 minutes; an approval lasts 1 hour to 7 days. A row past `ExpiresAt` counts for nothing whatever its state says. Closed means that the agent released it or that its Feature was removed. Changing a grant's `Capabilities` or `MaxCapabilities` marks its open rows that are above the ceiling now, or add nothing to the base any more, as Revoked in the same transaction, and nothing reopens a row. `Note` is stored on one line: a line break or tab becomes a space, other control and format characters are removed, and it ends at 500 characters. Rows are kept as the audit trail and never pruned. `OperationReceipts.AuthorizationId` (step 37, nullable) names the one an operation relied on. Only GrayMoon's UI approves, denies or revokes one; a denial places no hold.

MCP bearer tokens (`McpGrants`) are never stored: a grant keeps only the SHA-256 hash of its token (`McpToken.Hash`), its client id, capabilities, `MaxCapabilities` (strict step 37: what a person allows the client to ask for in one Feature at a time; null: nothing more; kept as chosen when `Capabilities` change), timestamps and the client name and version last seen. The token itself is shown to no one; GrayMoon Desktop writes it into the client's per-user environment variable (02 section 14A).

ASP.NET Core Data Protection (`DataProtection-Keys/` next to the database) is unrelated: it protects antiforgery and circuit state only. The Worker pairing secret `graymoon-worker.secret` also lives next to the database (`WorkerSecretService`, 05 section 33).

---

## 19. Persistence-first UI rule

The UI should normally:

```text
read persisted projection
render immediately
schedule/receive refresh
persist new projection
broadcast lightweight notification
re-read projection
```

It should not:

```text
render
block on N Git operations
block on N GitHub calls
then finally show the page
```

This design is visible throughout the repository grid, Git Changes, PR status, and Actions.

---

## 20. Derived-state recomputation rule

When many repositories are updated concurrently, do not let every repository independently recompute the same Workspace-wide graph and overwrite one another.

GrayMoon intentionally uses batch boundaries such as `WorkspaceStateRecomputeScope` or caller-owned recompute calls.

Pattern:

```text
update repository A state
update repository B state
update repository C state
all writes complete
→ recompute dependency/file-version aggregate once
→ broadcast WorkspaceSynced once
```

This avoids read-then-overwrite races.

---

## 21. Database design rules for contributors

When adding persisted state:

1. decide whether it is configuration or a cache/projection;
2. identify its authority;
3. define its refresh trigger;
4. define its invalidation trigger;
5. define its uniqueness key;
6. add a strict migration step (section 2) and keep new columns nullable or defaulted;
7. index the fields used by Workspace list/query services;
8. do not create multiple competing sources of truth;
9. keep large page reads in query services rather than navigation-heavy EF graphs;
10. decide whether the state is Workspace-wide (membership, configuration) or per Feature context (anything observed from a checkout), and key per-context rows by `WorkspaceFeatureContextId`.

---

## 22. Feature contexts and worktree persistence

Entity configuration is in `src/GrayMoon.App/Data/AppDbContext.Features.cs`; entities are in `src/GrayMoon.App/Models/Features/`.

```mermaid
flowchart TB
  W["Workspace"]
  SC["WorkspaceFeatureContext<br/>Kind = Workspace (one per Workspace)"]
  F["WorkspaceFeature"]
  FC["WorkspaceFeatureContext<br/>Kind = Feature"]
  FR["WorkspaceFeatureRepository<br/>(one worktree per member repository)"]
  CS["Per-context projections<br/>state, PR, Actions, Git Changes,<br/>projects, file status"]
  SEL["WorkspaceSelectedFeatureContext"]

  W --> SC
  W --> F
  F --> FC
  FC --> FR
  SC --> CS
  FC --> CS
  W --> SEL
```

### WorkspaceFeatures

Unique: `WorkspaceId + Name`, with `Name` collated `NOCASE` (`UseCollation("NOCASE")` on fresh databases; strict step 3 on upgraded ones, skipped with a warning while a case-only duplicate exists), so `Foo` and `foo` are the same Feature name.

```text
Name                     max 200, NOCASE
LifecycleState           Creating | Ready | Removing | NeedsRepair | CreatingScoped (a creation of chosen repositories: while the
                         Workspace is structurally busy it runs, otherwise it is what a failed one left)
BaseKind                 CurrentWorkspace | DefaultBranches | Feature (only CurrentWorkspace is used)
BaseWorkspaceFeatureId   FK to WorkspaceFeatures, ON DELETE RESTRICT (cleared before a Workspace delete)
CreatedAt / UpdatedAt
LastError
```

The Feature branch is the Feature name; there is no branch column (repositories pinned to a tag have no Feature branch).

### WorkspaceFeatureContexts

The execution identity for every context-scoped operation (`WorkspaceFeatureContextId` in `GrayMoon.Application.Features`).

```text
WorkspaceId
Kind                 Workspace (0) | Feature (1)
WorkspaceFeatureId   (null for the special Workspace context; filtered unique when not null)
LastSyncedAt / IsInSync
StateRevision        long, starts at 0 (strict step 27)
```

`StateRevision` goes up by one after every save that adds, changes or removes a row of the context's repository state or Git Changes projection. Only the two writers of those rows bump it (`WorkspaceRepositoryStateWriter` and `GitChangesSnapshotPushHandler`, through `ContextStateRevision.BumpAsync`), and `FeatureAdmissionService` when a repository becomes a member, with `StateRevision = StateRevision + 1` after the data is stored, so a reader may be told "changed" once too often but never "unchanged" for changed data. MCP `gm_workspace_status` returns it, and a caller that passes it back as `sinceRevision` gets `unchanged` without rows.

A filtered unique index (`IX_WorkspaceFeatureContexts_Workspace_KindWorkspace`, `Kind = 0`) guarantees one special Workspace context per Workspace; `IX_WorkspaceFeatureContexts_WorkspaceId` (strict step 9) serves lookups. The legacy baseline backfilled the special context for Workspaces that existed before Features; new ones get it on demand (`GetOrCreateSpecialWorkspaceContextIdAsync`).

### WorkspaceFeatureRepositories

Unique: `WorkspaceFeatureContextId + WorkspaceRepositoryId`; `IX_WorkspaceFeatureRepositories_WorkspaceRepositoryId` (strict step 9).

```text
WorktreePath       Workspace-role repository: the Feature root {ManagedFeatureStorageRoot}\{FeatureName}
                   Source repository:         {ManagedFeatureStorageRoot}\{FeatureName}\{RepositoryName}  (WorkerPath.Combine)
BaseCommitSha      HEAD of the Workspace checkout when the Feature was created
ParentBranchName   Workspace branch at creation, from the same GetHeadCommits snapshot (null when on a tag or detached)
RemovalOutcomeJson what Remove Feature last did to this repository, step by step (strict step 23; null until a removal ran)
PinnedTag          tag the Workspace checkout was on, if any (worktree is detached)
IsReferenceSnapshot  bool, default false (strict step 19): the Source was read only when the Feature was created; the
                   worktree is detached at BaseCommitSha with no Feature branch and ParentBranchName is null
SourceBranchName   branch the Workspace checkout was on, for a snapshot that is not on a tag; display only (max 200)
State              Pending | Ready | NeedsRepair | Removing | Removed
CreatedAt
LastError
```

`ManagedFeatureStorageRoot` is persisted as `{FeatureStorageRootPath}\{WorkspaceName}\features` (section 4), and `WorktreePath` is stored in the Worker's path shape. A legacy drive-root `\.graymoon` storage value is ignored (`WorkerPath.IsLegacyWindowsDriveRootGraymoonPath`).

`Pending` is the stored intent of a repository that is being added; it is not a member. A failed addition keeps it with the reason in `LastError`, and it says nothing about the lifecycle of the Feature. Only the insert of the intent writes it. A full creation that stops (a failed worktree, an exception, an Abort) makes each row that is not `Ready` `NeedsRepair` in the transaction that makes the Feature `NeedsRepair`, and the reconciler does the same for a creation that the App stop cut off, so Repair never calls a full Feature Ready while repositories of it are missing. In an addition and in Repair a row becomes `Ready` only after its state row and its projects are stored. A creation of chosen repositories that stops is taken back instead (`04-runtime-communication-and-concurrency.md`, section 5C).

Removal states: Remove Feature sets every live row to `Removing` when it starts, and sets a repository's row to `Removed` right after its worktree is unregistered, in its own short-lived context, so a crash can resume. A removal that stops (refused, failed or cancelled) puts each row it did not remove back to the state it had before, which `RemovalOutcomeJson` keeps, and leaves the reason in `LastError`. The row becomes `NeedsRepair` instead when that state is not known, or when the command that removes the worktree was sent and its end was never heard (stored before the command is sent), because nobody knows whether the worktree is still there; the reconciler makes a complete one that has a state row Ready. A row stays `Removing` only when git no longer knows its folder as a worktree, or when the App stopped during the removal; the next action is to remove again. `IsRemoveIncompleteAsync` is true while any row has a `RemovalOutcomeJson` or is `Removing` or `Removed`.

### Per-context projections

All are unique on `WorkspaceFeatureContextId + WorkspaceRepositoryId` (or `+ FileId`), with `ON DELETE CASCADE` from the context:

```text
WorkspaceRepositoryContextStates       checkout projection: the link's projection columns (BranchName, CheckedOutTag,
                                       HasNewerTag, GitVersion, commit counts, SyncStatus, dependency and file-version
                                       metrics, TotalFileLines, RepositoryType) plus HeadCommit, GitVersionPending, the EffectiveVersion* columns
                                       and the agent commit mark (AgentHeadCommit, AgentOutgoingCommits)
WorkspaceRepositoryContextPullRequests
WorkspaceRepositoryContextActions
WorkspaceGitContextRepositoryStatuses
WorkspaceGitContextChangeEntries       (non-unique indexes on (context, repo, Path) and (context, Path); migration 13)
WorkspaceGitContextBranchHistories     (commits and changed paths below it, section 13A)
WorkspaceFileContextStates
```

`GitVersionPending` (nullable bool, strict step 8): the seed sets it true on every new Feature row and leaves `GitVersion` null, because the Workspace's version describes another branch; the first GitVersion probe for that context clears it (`WorkspaceRepositoryStateWriter`). While it is set the version shows as not yet known rather than unresolved (`IsVersionUnresolved` is false), and `RecomputeAndPersistRepositoryDependencyStatsAsync` treats edges into the repository as pending, never matched or mismatched, unless the row stores an inheritance that is valid for its HEAD (I10): dependents then use the inherited version, which does not need the repository's own GitVersion. The seed also starts `UnmatchedDeps` as null (pending) for every repository with dependencies instead of copying the Workspace's count, which compares against the Workspace's versions; the seed's own recompute and the version stage's recompute after it has written the effective versions replace it.

`SyncStatus` (on the link and on the context state) has the column default `NeedsSync` for rows added by SQL. EF always writes the value the entity holds: the configured sentinel is a value no row has, so a row inserted as `InSync` is stored as `InSync`. For the special Workspace the state writer copies the status of the state row onto the link only when the write decided a status (`SyncStatusWrite.Derive`, `InSync`, `Error`); a write that leaves the status alone (`Leave`: a fetch, a branch-lists-only hook) leaves the link's status too. Test anchors: `WorkspaceRepositoryStateWriterTests.The_first_sync_stores_in_sync_and_a_later_write_that_leaves_the_status_keeps_it`, `A_write_that_leaves_the_status_does_not_copy_the_rows_status_onto_the_link`.

The first rows of a repository that is added to a Feature, or that Repair finds without one, come from `WorkspaceRepositoryStateWriter.AddMissingStatesAsync`, only when there is no row and never from the Workspace: from the values of its Feature row when the worktree was just created, else with unknown values until it is read (`04-runtime-communication-and-concurrency.md`, section 5C).

The seed of a creation (`SeedInitialFeatureProjectionsAsync`) is an idempotent upsert for the repositories that are `Ready`. An existing context row (from an early Sync) only gets structure reconciled (branch, tag, projects, type, dependency level, counts, file-line stats), never GitVersion, SyncStatus or commit counts. `DependencyLevel`, `Dependencies` and `UnmatchedDeps` are copied from the Workspace; projects are matched with `ProjectKeyComparer` on (RepositoryId, name); generated packages stay Workspace-global.

`WorkspaceProjects` and `WorkspaceFileLineStatuses` carry a nullable `WorkspaceFeatureContextId` column instead of a separate table. On `WorkspaceProjects` it is a foreign key `ON DELETE CASCADE` (fresh databases and, after strict step 2, upgraded ones); `WorkspaceFileLineStatuses` has no foreign key on either, so the two shapes match. Rows with a null context id belong to the special Workspace only. Remove Feature does not rely on cascades: `DeleteContextScopedProjectDataAsync` explicitly deletes the context's `ProjectDependencies`, `WorkspaceProjects` and `WorkspaceFileLineStatuses` with `ExecuteDeleteAsync`. The rows of a Feature are deleted in one transaction (`RemovedContextApprovals.DeleteFeatureAsync`, section 18), all or none. Writers of Feature-scoped `WorkspaceProjects` / `ProjectDependencies` go through `FeatureFinalizationCoordinator.AcquireProjectionAsync`.

Readers have context-scoped overloads: `GetByWorkspaceIdAsync`, dependency edges, lines and graph, `GetPackagesByWorkspaceIdAsync(workspaceId, contextId)` (the context's real packages plus all generated ones), push-plan tag exclusion, and the notification `repoIdsThatNeedPush`.

### Agent commit mark

GrayMoon remembers the commits an agent made with `gm_changes_commit`, so the Workspace action card does not ask a person to push them. The mark is two nullable columns of the context's state row (strict step 43), and null in rows from before:

```text
AgentHeadCommit        the full SHA of the last agent commit
AgentOutgoingCommits   how many agent commits lie directly on each other up to it
```

`AgentCommitMark.Covers` is the rule: the mark covers a repository when `AgentHeadCommit` equals the stored `HeadCommit` and the stored count of outgoing commits is known and not more than `AgentOutgoingCommits`. In the main checkouts the count is the link's, in a Feature the state row's; the commit and the mark are always the state row's. A mark for another commit has no effect, so nothing removes it.

`AgentCommitMark.After` decides the mark after a commit, from the state stored before it and the parent the Worker read from the new commit (`parentSha` of `CommitGitChanges`; null for a first commit, a merge commit or a failed read). The first line that applies decides:

```text
the parent is null                                                 no mark
the parent is the stored HeadCommit and the stored count is 0      the new commit, count 1
the parent is AgentHeadCommit                                      the new commit, count + 1 (also when the hook of the commit before is late)
anything else                                                      no mark
```

So no other commit is ever below the marked ones, and a commit of a person above them changes `HeadCommit`. Three limits follow. While the hook of a person's commit above an agent commit is missed, the card comes only when the repository is read again. A fetch stores the count and not the commit, so between an agent commit and its late hook the card can appear until the hook arrives. There is one mark per repository in a context: when a person switches the branch or resets it below the marked commits and an agent then commits again, the card can appear for the earlier agent commits.

`WorkspaceRepositoryStateWriter.WriteAgentCommitMarksAsync` is the only writer: it updates existing state rows of one context without reading them, bumps `StateRevision` when a row changed, and never writes the link. A hook, a fetch and a push leave the columns alone.

### Effective versions and branch baselines

The version dependents and `{@Repo}` tokens use is the **effective version**, stored per context on `WorkspaceRepositoryContextStates` (strict step 21). `GitVersion` stays the calculated GitVersion; it is never rewritten.

```text
EffectiveVersion            the version dependents use (InheritedVerified, InheritedUnverified), or the calculated GitVersion it was resolved with (Own)
EffectiveVersionKind        int: Own = 0, InheritedVerified = 1, Unresolved = 2, InheritedUnverified = 3; null = never resolved
EffectiveVersionCommitSha   the HeadCommit it was resolved for
EffectiveVersionEvidenceKey 32 hex characters (strict step 24): 16 for the parent branch with the branch point, 16 for the
                            required packages with the registry each is mapped to; null for a decision that needed no
                            branch point check, and for one stored before the column existed
EffectiveVersionReasonCode  EffectiveVersionReasonCodes: Verified, NotOnBaseline, NoBaseline, BaselineNotOnRemoteParent, ParentBranchNotOnRemote,
                            PolicyProtected, NoRequiredPackages, TokenConsumersOnly, ReferenceSnapshot, ParentVersionUnavailable, ParentVersionProbeFailed, PackageNotPublished,
                            RegistryAuthenticationFailed, RegistryFailure, RegistryTimeout, RegistryUnexpectedResponse, ParentContext
```

`ParentBranchNotOnRemote` is the Worker answering that `origin/<parent>` does not exist (the parent branch was never pushed, for example a Feature cut from an unpublished Workspace branch): the repository uses its own version, nothing is shown as a failure, and the reason is never reused, so the parent branch is found on the next resolution after it is pushed or fetched. `BaselineNotOnRemoteParent` is `origin/<parent>` existing without the commit, which is reused for the same HEAD. `ParentVersionProbeFailed` is a Worker call that failed (no connection, a timeout, no answer): the repository keeps its own version for now and the reason is never reused, so the next resolution asks again. `ParentVersionUnavailable` is GitVersion answering without a version, which is reused for the same HEAD. `ParentContext` is a Feature repository on its branch point whose parent branch published nothing (the Worker answered `ParentBranchNotOnRemote` or `BaselineNotOnRemoteParent`) while the special Workspace stores a valid inheritance (I10) for the same commit: the Feature uses that version, with the Workspace's kind (`InheritedVerified`, or `InheritedUnverified` for token consumers only), so its badges equal the Workspace's. It is a database read, with no Worker or registry call of its own, and it applies only while the Workspace's stored evidence key still matches the Workspace's current required packages (second half) and those cover every package the Feature requires (compared by package id, because a Feature's own project rows carry no registry mapping yet). Otherwise the repository keeps its own version under the Worker's reason, as before. `ParentContext` is never reused as a decision or as a parent version: the next resolution asks the Worker again and inherits from the parent branch, under `Verified`, once it is published. Every decision, an own version too, is logged at Information with its reason. A parent version the Worker did calculate is kept in memory per checkout, parent branch and commit (`BranchPointVersionCache`, singleton, not persisted): it belongs to the commit, so a repository whose packages cannot be verified (unresolved, which stores no version) does not run GitVersion again in every recompute.

A stored branch point decision is reused by the refresh after a state write only while its commit and its evidence key (`EffectiveVersionResolver.EvidenceKeyOf`) are both unchanged: another parent branch, another branch point, a package that became required or stopped being required, or a package mapped to another registry makes the check run again. The stored parent version is reused, also at an operation start, while the first half of the key is unchanged (a row without a key keeps the parent version it recorded for its commit and is checked once). The registry's answer is not in the key: availability changes with time and is asked again by every operation start. The column is added ahead of the strict steps as well (`AddEffectiveVersionEvidenceKeyColumnAsync`), because strict step 16 inserts context state rows through the EF model.

Only `WorkspaceRepositoryStateWriter.WriteEffectiveVersionAsync` writes them, only on an existing state row, and only when the decision changed; hook snapshots never touch them and nothing is mirrored onto the link. Every reader goes through `EffectiveVersionRules`: a stored `InheritedVerified` or `InheritedUnverified` counts only while `HeadCommit` equals `EffectiveVersionCommitSha` (I10), otherwise the calculated `GitVersion` is the expected version. This holds only if `HeadCommit` follows every HEAD move GrayMoon makes or sees, so every report that sets `IdentityProbed` carries the HEAD commit: the Worker's `SyncRepository` and `RefreshRepositoryVersion` responses (`commit`, on a branch as well as on a tag), the post-push and post-undo snapshots, `RepositoryStateProbe` (hooks, Commit Sync, Return to Default), and the App's checkout writes from `CheckoutBranch` / `CheckoutTag`. The writer keeps the stored SHA when a snapshot carries none, so a report without HEAD would leave an inheritance alive after the branch got commits of its own. `RefreshRepositoryVersion` matters most here: Update and Update and Push commit with hooks switched off and refresh the committed repositories with it, so the next level's `{@Repo}` tokens see the commit's own version. `WorkspaceProjectRepository.GetContextVersionAndLevelByRepoAsync` is the one accessor: the update plan, the unmatched-dependency badge (`RecomputeAndPersistRepositoryDependencyStatsAsync`) and `{@Repo}` tokens (`WorkspaceFileVersionService.ResolveTokenValuesAsync`) read it. A Feature repository without its own state row has no version there and no token value; nothing borrows the Workspace's link (rule 20A.2). Push plans keep reading the consumers' actual reference versions.

The **branch baseline** is where a branch GrayMoon created started:

- a Feature: its `WorkspaceFeatureRepositories` row (`ParentBranchName`, `BaseCommitSha`), none for `PinnedTag` or `IsReferenceSnapshot` (a read only snapshot has no branch; its effective version comes from `SourceBranchName` at its `HeadCommit`, reason `ReferenceSnapshot`, see `05-user-capability-reference.md`);
- the special Workspace: `WorkspaceRepositoryBranchBaselines`, unique on `(WorkspaceFeatureContextId, WorkspaceRepositoryId, BranchName)`, with `ParentBranchName` (the base as requested, without `origin/`), `BaseCommitSha`, `ResolvedStartRef` (diagnostic) and `CreatedAtUtc`; cascades with the context and the link, and `WorkspaceRepositoryLinkCleanup` deletes it explicitly.

The Worker's `CreateBranch` resolves the start ref to one commit (`rev-parse --verify <start>^{commit}`), creates the branch at that commit and returns `resolvedStartRef` and `baseCommitSha`; both are null for a branch that already existed and for a repository without commits. New Branch / REST (`WorkspaceBranchOperations.CreateBranchAsync`) and Create Branches / Prepare Workspace (`WorkspaceGitService.CreateBranchesWithOutcomeAsync`) write the row (`BranchBaselineRecorder`, through `WorkspaceRepositoryStateWriter.RecordBranchBaselineAsync`) before the state snapshot, and set `HeadCommit` to `headCommitSha`, the commit the Worker read after the checkout (the base commit of a new branch, the tip of one that already existed, null without commits). The same branch name created again replaces the row; deleting the local branch through GrayMoon deletes it. A failed write leaves the branch, is logged and reported as a warning (`BranchCreationOutcome.BaselineWarnings`, `CreateBranchApiResult.Warning`); that branch then has no baseline. `RepositoryBranchBaselineReader` reads the baseline of the checked-out branch; it never reads `DefaultBranchName` or link state, so a branch GrayMoon did not create has none.

How the kind is decided is in `05-user-capability-reference.md` (Dependency update and Push).

### WorkspaceSelectedFeatureContexts

Primary key `WorkspaceId`. It remembers which context the user last viewed. It is a navigation preference only; operations always take an explicit `WorkspaceFeatureContextId`.

### What stays Workspace-wide

```text
WorkspaceRepositories membership
RepositoryBranches inventory
WorkspaceRepositoryCustomDependencies
WorkspaceFiles / WorkspaceFileVersionConfigs
generated WorkspaceProjects
```

Membership changes (adding Sources, changing membership in the Repositories modal, enabling or disabling the Workspace repository) and Workspace rename or root change are refused while a Workspace has Features (`WorkspaceRepository`, `WorkspaceRepositoryOperations`, `WorkspaceProfileTransition`).

Unlinking or deleting a repository goes through `WorkspaceRepositoryLinkCleanup.DeleteDependentsAsync`, which deletes every dependent row explicitly (no reliance on cascades): projects and their dependency edges, custom dependency edges, legacy Git Changes rows, branches, PR and Actions rows, and the Versions page rows of that repository in every context of the Workspace (`WorkspaceFiles`, `WorkspaceFileVersionConfigs`, `WorkspaceFileContextStates`, `WorkspaceFileLineStatuses`). A new table that references a repository or link is added there and to `WorkspaceRepositoryLinkCleanupTests` in the same change.

### Known gaps

- The special Workspace still dual-writes the legacy link columns and the context state rows (section 3). The legacy Git Changes status/entry tables are no longer written by default (section 13); only the upgrade copy and cleanup use them.
- `WorkspaceFileLineStatuses.WorkspaceFeatureContextId` has no foreign key (fresh and upgraded databases alike), so it relies on the explicit delete at Remove Feature.
- The `RepositoryBranches` unique index excludes `IsTag` (section 5).
