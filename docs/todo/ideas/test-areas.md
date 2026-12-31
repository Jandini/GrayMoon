# Test areas: run only the tests a change needs, in seconds

Status: now the work item `docs/engineering/work-items/test-areas/` in the Workspace repository, which wins where this note differs; nothing is built. Written 2026-12-31, reviewed by two independent reviewers. Measured at GrayMoon `a04aa673` on one Windows machine with 12 logical cores, Debug, one run each.

## 1. Problem

`AGENTS.md` tells an agent to run the tests of the touched projects and then the full App and Worker test projects. That takes roughly 17 minutes: `GrayMoon.Worker.Tests` 6 min 40 s, `GrayMoon.App.Tests` about 10 min (476 s for the `BranchActivity` folder and 132 s for the rest). CI runs the whole suite on a pull request anyway.

The goal is speed during development: run what the change needs, at a high level. "I did not touch the UI, so I do not run UI tests." A relevant test that was left out costs one CI round trip and nothing more. It does not have to be exact; `gm-impact` can refine the selection later.

Today a filter cannot do this. 377 of the 551 App test files and nearly all Worker test files are in one flat folder, and the traits do not help:

| `Category` | State |
|---|---|
| `Long` | Used. `.github/workflows/test.yml` skips it on pushes, tags and manual runs, and runs it on a pull request. Stays. |
| `PullRequest` | Obsolete. Marked tests with real processes and watchers; CI filtered on it from 2026-10-08 (#398) to 2026-10-11 (#430). Goes. |
| `WatcherReliability` | Never had a consumer (#499). Goes. |
| `BranchActivityScript` | A speed mark for the JavaScript tests (#689) without a consumer, missing on at least 8 classes of the same kind. `Slow` replaces it. |

## 2. Proposal

- Each App and Worker test class goes in one of 14 area folders. The folder is also the namespace: `GrayMoon.App.Tests.Changes`. An agent filters with `FullyQualifiedName~.Tests.Changes.`.
- A test that renders a page or component goes in `<Area>/Pages`. "No UI" leaves out `Ui` and `.Pages.`.
- Classes that take more than 15 s alone get `[Trait("Category", "Slow")]` and leave the normal local run.
- Test bodies do not change. Files move, and namespace lines, references and traits are corrected.
- Shared helpers (`TestDatabaseSchema`, `TestCoordinator`, `ComponentTestRenderer`, `GitScenarios` and others) go in a folder `Support` and keep the root namespace.
- One small guard, `TestAreaConventionTests` beside `TestProcessStateConventionTests` in the Worker tests, fails on a test outside an area folder, a namespace that does not match, or a `Category` other than `Slow` and `Long`.
- No selection script and no path map.

A folder is better than an `Area` trait: a file always has a folder, a trait can be forgotten, and two sources can disagree.

## 3. Measured times

Wall time of `dotnet test --no-build`, without `Slow` and `Long`. Add about 5 s for a build without a change, about 20 s after an App edit.

| Area | App | Worker |
|---|---|---|
| Policy | 12 s (2773 tests) | - |
| Repos | 21 s (1123) | 14 s (152) |
| Activity | 18 s (630) | - |
| Features | 20 s (864) | 16 s (202) |
| Agents | 21 s (857) | 6 s (89) |
| Sync | 16 s (717) | 28 s (253) |
| Changes | 19 s (687) | 19 s (261) |
| GitHub | 11 s (645) | - |
| Infra | 5 s (488) | 7 s (194) |
| Documents | 6 s (414) | 3 s (86) |
| Ui | 6 s (364) | - |
| Conventions | 8 s (241) | 3 s (26) |
| Database | 12 s (181) | - |
| Git | - | 24 s (255) |

Combined: App Changes with Conventions 23 s, the same without page tests 16 s; App Sync with Conventions 22 s.

The areas were timed with the rules of section 6 before the corrections below them, so the times will shift a little.

## 4. The skill

`.claude/skills/graymoon-tests/SKILL.md` in the Workspace repository, registered in `customSkills` of `.engineering/profile.json`:

````markdown
---
name: graymoon-tests
description: Run only the GrayMoon tests a change needs, by area and without the slow classes. Use before any dotnet test in GrayMoon or GrayMoon.Desktop, and when adding a test.
---

# Which tests to run

CI runs every test on each pull request. Locally, run only what your change can break, in seconds. A test you leave out costs at most one CI round trip, so do not run more "to be safe".

## Areas

Each test class is in one area folder of `src/GrayMoon.App.Tests` or `src/GrayMoon.Worker.Tests`. The folder is also the namespace. Times are without slow tests and without the build.

| Area | Run it when you touched | App | Worker |
|---|---|---|---|
| Activity | the Branch Activity map, its services and history store | 18 s | - |
| Agents | MCP tools, AI operations, agent decisions, AI text, AI CLIs | 21 s | 6 s |
| Policy | rules for reference and archived repositories; also for each Sync or Features change | 12 s | - |
| Database | `Data`, migrations, EF repositories, write locks | 12 s | - |
| Changes | Git Changes, commit, stage, diff, watchers, past changes | 19 s | 19 s |
| Features | Features, contexts, worktrees | 20 s | 16 s |
| GitHub | GitHub, CI, pull requests, Actions, connectors | 11 s | - |
| Documents | Documents page, markdown, file tree | 6 s | 3 s |
| Sync | sync, pull, push, update, merge, branches, versions, dependencies | 16 s | 28 s |
| Infra | Worker connection, jobs, locks, security, install, hosting | 5 s | 7 s |
| Ui | shared components, modals, messages, menus, CSS, page scripts | 6 s | - |
| Repos | workspace definition, manifest, repositories grid, projects, CodeGraph | 21 s | 14 s |
| Git | the git process layer, `GitService` | - | 24 s |
| Conventions | always: tests that read the source text | 8 s | 3 s |

Choose by common sense; one to three areas are normal.

- Shared code (`Services/Application`, `Services/Workspaces`, `Components/Pages`, `GrayMoon.Application`): take the area from the feature word in the file name. Without one, take `Repos`.
- `GrayMoon.Common` or `GrayMoon.Abstractions`: run `GrayMoon.Common.Tests` whole (17 s) and the area of the caller.
- Worker code: run the Worker areas, and `Conventions` in App too.
- No markup, CSS or page code touched: leave out `Ui` and add `&FullyQualifiedName!~.Pages.` to the filter.

## Three steps

Run these in the `GrayMoon` repository folder.

1. While you edit: the class for what you changed.

 ```
 dotnet test src/GrayMoon.App.Tests/GrayMoon.App.Tests.csproj --filter "FullyQualifiedName~SyncCommandHandlerTests" -- RunConfiguration.TreatNoTestsAsError=true
 ```

2. When a step is finished: your areas and `Conventions`, once for each project you touched.

 ```
 dotnet test src/GrayMoon.App.Tests/GrayMoon.App.Tests.csproj --filter "(FullyQualifiedName~.Tests.Changes.|FullyQualifiedName~.Tests.Conventions.)&Category!=Slow&Category!=Long" -- RunConfiguration.TreatNoTestsAsError=true
 ```

 For the Worker, use `src/GrayMoon.Worker.Tests/GrayMoon.Worker.Tests.csproj` with the same filter.

3. Before the push: a slow class by name, only when you changed that class or the file it is named after. Expect about 1 to 2 minutes. To find them, search the area folder for `"Slow"`. All `Activity*ScriptTests` are slow, so a change in `wwwroot/js/activity` needs its script class by name.

Do not run a whole App or Worker test project unless the person asks.

## Rules

- Copy area names from the folder list and look at the passed count. A misspelled area is not reported when `Conventions` still matches.
- Let `dotnet test` build. Use `--no-build` only to repeat a run without an edit.
- Report the filter, the passed count and what you left to CI. Never write "all tests pass" for a selection.

## A new test

- Put it in its area folder, with the namespace `GrayMoon.App.Tests.<Area>` or `GrayMoon.Worker.Tests.<Area>`. A test that renders a page or component goes in `<Area>/Pages`.
- Run the class alone. If it takes more than 15 s without the build, put `[Trait("Category", "Slow")]` on the class. Every `Activity*ScriptTests` class gets it too.
- `[Trait("Category", "Long")]` is only for scale and stress tests.

## GrayMoon.Desktop

For any Desktop change, run `src/GrayMoon.Desktop.Tests` whole (9 s). No test compares the contracts that Desktop and GrayMoon share, so check both sides by hand when you change one.
````

## 5. AGENTS.md

These replace the sentence "Run the tests of the projects you touched, then the full App and Worker test projects. Record the passed count." under Commands:

```
Run the tests of the areas you touched, not the whole App or Worker test project; CI runs everything on the pull request. Each App and Worker test class is in one area folder, which is also its namespace. While you edit, run the class for what you changed. When a step is finished, run your areas and `Conventions` in each project you touched: `--filter "(FullyQualifiedName~.Tests.<Area>.|FullyQualifiedName~.Tests.Conventions.)&Category!=Slow&Category!=Long"`. After a Worker change also run `Conventions` in App; after a Sync or Features change also run `Policy` in App. Run a slow class, by name, only when you changed it or the file it is named after. A run that matches no test is not a pass. Record the filter, the passed count and what you left to CI.
```

And the "Long tests" bullet under Test setup conventions:

```
- **Areas, slow and long tests**: an App or Worker test file goes in its area folder, with the namespace `GrayMoon.<Project>.Tests.<Area>`; a test that renders a page or component goes in `<Area>/Pages`. `TestAreaConventionTests` fails on a test outside an area folder and on an unknown `Category`. A class that takes more than 15 seconds when it runs alone, and every `Activity*ScriptTests` class, gets `[Trait("Category", "Slow")]` and is left out of the normal local run. A scale or stress test that takes many seconds gets `[Trait("Category", "Long")]`; CI runs it only for a pull request.
```

The whole-project App and Worker lines in the command block become one area example. `docs/architecture/02-system-architecture.md` also lists whole-project commands and changes with them.

## 6. Where each class goes

Regular expressions over the full class name, first match wins. They place all 571 App and 188 Worker classes of `a04aa673`.

App:

```
Activity  \.Tests\.(BranchActivity|BranchHistory)\.
Agents  \.Tests\.Mcp\.|\.Tests\.Operations\.(?!Merge)
Policy  \.Tests\.Policy\.
Conventions  \.Tests\.Conventions\.|Discipline|Architecture|\.Tests\.(OperationProgressDelivery|WorkerSendSiteGuard|RazorStringParameterLiteral)
Repos  \.Tests\.RepositoriesPageContext\.
Database  Migration|RaceTests$|\.Tests\.(Database|DbWrite|UpgradeFrom010|Sqlite|ReactiveSchema|BatchLookup)
Changes  \.Tests\.(ChangesPage|HistoricalChanges)\.|\.Tests\.(GitChanges|WorkspaceGitChange|WorkspaceCommit|GitDiffViewer)
Agents  \.Tests\.(Ai|Agent|Mcp|CursorCli)
Features  Feature|\.Tests\.(ExternalWorktree|MainCheckoutsPull|Scoped|WorkspaceContext|WorkspaceHookContext|WorkspaceBranchOccupancy|WorkspaceBranchHandlerOccupancy|PausedContext|WorkspaceB4ContextLeak|ContextState|SpecialWorkspaceContext)
GitHub  PullRequest|\.Tests\.(GitHub|Gha|Ci[A-Z]|Connector|Fork|ReleaseList|UnpublishedBranchCi|WorkspaceCi|WorkspaceAction|ActionRow)
Documents  Markdown|\.Tests\.(Document|FileTree|FilePath|Mermaid|WorkspaceDocuments)
Sync  \.Tests\.Operations\.Merge|\.Tests\.(Sync|Push|Pull|UpdateAndPush|UpdateLevel|ReturnToDefault|CommitSync|PrepareWorkspace|SelectivePush|EffectiveVersion|FileVersion|Package|Dependency|Branch|CreateBranches|SwitchBranch|WorkspacePush|WorkspaceUpdateAndPush|WorkspaceDependency|WorkspaceGitService|WorkspaceBranch|WorkspaceSyncHub|WorkspaceIncoming|LateMergeFailure|BulkMerge|ReadOnlyMergeControls|RepositoryDependency|ParallelFanOut|TwoLaneProgress)
Infra  \.Tests\.(Worker|Host|InstallWorker|RequestSecurity|Token|Operation|WorkspaceOperation|BackgroundJob|Desktop|AppBackgroundWork|KeyedRerunGuard|DebouncedQueryLoader|OpenInTool)
Ui  Dialog|\.Tests\.(Message|Modal|NavMenu|Toast|Menu|FilterSearch|Page|Sidebar|HomeNav|LeavingPage|LevelActionHighlight|RepositoriesNotificationDot|RepositoryPicker|WorkspaceTopBar|WorkspaceRoute|WorkspaceVersionsRoute|WorkspacePageAccess)
Repos  .
```

Worker:

```
Conventions  \.Tests\.Conventions\.|ConventionTests$
Agents  \.Tests\.(Ai|CursorCli)
Documents  \.Tests\.(Document|TextFileGuard|WriteRepositoryFile|SafeText)
Git  \.Tests\.GitStaysInItsRepository
Features  Worktree|Feature|LinkedFiles
Changes  GitChanges|GitRepositoryWatcher|GitStatus|WorkingTreeDiff|DiscardAndUnstage|LiveChangeArrival|GitEvidence|GitFileStamp|GitRevision|GitHistoryParser|GitPathspec|GitListingOutput|BranchRange|DivergenceBase|DiscardWorkspaceRoot|RepositoryStateCaptureStamp
Sync  \.Tests\.(Sync|PullSafety|CommitSync|Push|GitVersion|GitSyncHooks|GitHooks|GitServiceSyncHooks|GitServiceUndoUnpushed|ReferenceTransactionHook|Hook|UpdateBranch|ReturnToDefault|FetchCommits|FetchRefLock|PublishBranchName|CsProj|CentralPackage|ProjectPackaging|UpdateFileVersions|CheckFileVersions|FileVersion|DotnetRestore|GetHeadCommits|HeadCommitReport|GetRepositoryVersion|RepositorySyncProjectMapper|MissingRemoteRef)
Infra  \.Tests\.(Worker|Command|CancelCommand|TrackedJobQueue|CodeSymbolJobPool|SignalR|IntakeResponse|SelfUpdate|ServiceLogon|HostEnvironment|GetHostInfo|AotWorker|RepositoryAccess|RepositoryWriteLease|RepositoryPassCoalescer|MappedDrive)
Repos  \.Tests\.(CodeGraph|WorkspaceFolder|GetWorkspaceRepositories|SearchFiles|Detach|WorkspaceRoot|WorkspaceRepositoryDiscovery|Attach|WorkspaceCapability|PrepareLocalSettings)
Git  .
```

Corrections from the review, which win over the rules:

| Project | Classes | Area |
|---|---|---|
| App | `StaleHookSnapshot`, `StoredHeadCommitPaths`, `RepositoryStateEvidence`, `RepositoryStateDriftMonitor`, `WorkspaceRepositoryStateWriter`, `WorkspaceProfileSyncState`, `WorkspaceProfileVersionState`, `WorkerSyncNotificationQueueBatch`, `WorkerSyncNotificationBarrier`, `LeftMerge`, `MergeDialogContext` | Sync |
| App | `ActionsPageWork`, `ConnectorRepositoryFeatureProtection` | GitHub |
| App | `DiscardConsentDialog` | Features |
| App | `WorkerPageCursorCli` | Agents |
| App | `DebouncedQueryLoader`, `KeyedRerunGuard` | Ui |
| App | `RepositoriesNotificationDot`, `RepositoryPickerState`, `LevelActionHighlight`, `WorkspaceSettingsDialogGuard` | Repos |
| App | `RepositoryOutcomes` | Changes |
| App | `WorkspaceOpenInRecentToolsDb` | Infra |
| Worker | `LinkedFilesStayUntouched`, `LinkedFilesStayUnread` | Changes |
| Worker | `DivergenceBaseCompareRef` | Features |
| Worker | `LocalGitSnapshotParity`, `RepositoryStateCaptureStamp` | Sync |
| Worker | `DiscardWorkspaceRootCommand` | Repos |

Slow classes to start with. Most were not timed alone, so check each against the 15 s rule:

- App: `BranchActivity.ActivityLayoutScriptTests`, `BranchActivity.ActivityHostScriptTests`, `BranchActivity.ActivityRendererScriptTests`, `BranchActivity.ActivitySceneScriptTests`, `BranchActivity.ActivityStateScriptTests`, `BranchActivity.ActivityKeptPlacesScriptTests`, `BranchActivity.ActivitySoundScriptTests`, `BranchActivity.ActivityLimitScriptTests`, `BranchActivity.ActivityOutlineChainScriptTests`, `BranchActivity.ActivityFileWalkScriptTests`, `BranchActivity.ActivitySaveScriptTests`, `BranchActivity.ActivityOutlineCommitScriptTests`, `BranchActivity.ActivityLiveScriptTests`, `BranchActivity.ActivityUncommittedScriptTests`, `BranchActivity.ActivityDoubleClickScriptTests`, `BranchActivity.ActivityPreviewFadeScriptTests`, `BranchActivity.ActivityCameraScriptTests`, `BranchActivity.GitOracleTests`, `BranchActivity.ActivityPendingEndpointTests`, `ChangesPage.ChangesPageContextTests`, `ChangesPage.ChangesPageModeTests`, `RepositoriesPageContext.RepositoriesPageContextTests`, `Conventions.FeatureMembershipConventionTests`, `Conventions.HumanOnlyDecisionConventionTests`, `FeatureAdditionTests`; all other `Activity*ScriptTests`; `WorkspaceFeatureReconcilerTests`, `RemoveFeatureSafeFirstTests`, `FeatureNeedsRepairRefusalTests`, `ScopedRecomputeTests`.
- Worker: `PullSafetyTests`, `AttachKeepsUnpushedWorkTests`, `GitWorktreeCheckoutTests`, `GitEvidenceCollectorTests`, `LiveChangeArrivalTests`, `DivergenceBaseCompareRefTests`, `LinkedFilesStayUntouchedTests`, `WorktreeRemovalSafetyTests`, `ResolveFeatureBaseCommandTests`, `GitServiceFewerProcessesTests`, `GitStaysInItsRepositoryWithoutGitTests`, `GitCliRepositoryGitChangesServiceTests`, `BranchRangeTests`, `LocalGitSnapshotParityTests`, `GitBoundarySpellingTests`, `InheritedGitEnvironmentTests`, `GitVersionParityTests`, `CommitSyncPullOnlyTests`, `PublishBranchNameCommandTests`, `AttachWorkspaceRepositoryCommandTests`, `GitStaysInItsRepositoryWithOnlyHeadTests`, `GitStaysInItsRepositoryWithDanglingWorktreeTests`, `InspectWorktreeCommandTests`, `GitStaysInItsRepositoryWithEmptyGitTests`; `GitVersionAtBranchPointTests`, `SyncRepositoryTagPinTests`, `ReferenceTransactionHookTests`, `FetchCommitsCommandTests`, `HookSyncCapabilitiesTests`, `RemoveWorktreeResidueTests`, `WorktreeDiscardConsentTests`, `WorktreeRepositoryFolderTests`.

## 7. Splitting the heaviest classes

xUnit runs the tests of one class one after another and different classes in parallel, so a heavy class can be split into several without changing a test. Folders alone change nothing here. Measured with six classes: `PullSafetyTests` 79 s to 41 s, `ActivityLayoutScriptTests` 71 s to 50 s. Git processes compete with each other, and a split cannot go below the longest single test. It helps small runs, not the full suite.

Split only when each test has its own temp folder, static state is keyed by a value of the test, there is no speed assertion or watcher wait, and the class fixture is cheap. Do not split a class in a non-parallel collection (`LargeHistoryTests`) or a base class with derived classes (`GitStaysInItsRepositoryTests`).

Order: `FeatureAdditionTests`, `ChangesPageContextTests`, `RepositoriesPageContextTests`, `GitWorktreeCheckoutTests`, `PullSafetyTests`, `LinkedFilesStayUntouchedTests`, `AttachKeepsUnpushedWorkTests`, `ActivityHostScriptTests`, `ActivitySceneScriptTests`.

## 8. Order of work

1. One mechanical pull request: move about 540 files, replace the traits, add the guard, the `AGENTS.md` texts and the skill. Proof: the same test count per project before and after, and green CI.
2. Small pull requests that split heavy classes, each with a time before and after.
3. Later: time the areas again, and look at `gm-impact`.

## 9. Open

- Decision: move the files in one pull request, while no other Feature is open?
- Decision: leave slow classes to CI unless the class, or the file it is named after, changed?
- Decision: split the heaviest classes afterwards?
- GitHub does not require the Test workflow before a merge into `main` (checked 2026-12-31). This proposal relies on CI, so the check should be required.
- The move was not built. Namespace collisions are possible; the names `Repos`, `Infra` and `Database` avoid the ones that were found. The area `Activity` has the name of the .NET type `System.Diagnostics.Activity`; the product name Branch Activity does not change.
- A filter that matches no test exits with 0. `RunConfiguration.TreatNoTestsAsError=true` makes it exit with 1, but not when only one of two areas is misspelled.
- `ReferenceTransactionHookTests.Creating_a_branch_reports_with_the_repository_identity` failed once in the Worker Sync run (no hook report arrived) and passed 3 of 3 alone. The cause is not known. One App test failed once in five runs of the filter `Feature`; its name was not captured.
