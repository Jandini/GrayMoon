# 07 - Git Changes Projection and File Tree

**State documented:** current Git Changes end-to-end path (Worker scan → App persistence → Blazor tree)  
**Scope:** how changed files are collected, stored, loaded into the circuit, and rendered. Large change sets are handled by summary-first open, lazy paged expand, virtualization, server-side search and a content digest; the work that is not built yet (folder rollup table, chunked Worker transfer, deltas) is in `docs/todo/ideas/git-changes-large-changeset-scale.md`.

This document is the precise current-state reference for the Changes page inventory and tree. Product-facing workflow text is in `01-product-model-and-user-workflows.md` (section 18). Watcher leases, pools and mutation consistency are in `04-runtime-communication-and-concurrency.md` (sections 9-13). Page capabilities are in `05-user-capability-reference.md` (sections 21-22). Persisted tables are in `03-data-model-and-persistence.md` (section 13).

## 1. End-to-end data flow

```mermaid
flowchart TB
  subgraph Worker
    FS["FileSystemWatcher"] --> Coord["GitStatusRefreshCoordinator"]
    Cmd["GetGitChangeStatus"] --> Coord
    Coord --> CLI["git status --porcelain=v2 -z --untracked-files=all"]
    CLI --> Snap["GitChangeSnapshot<br/>all GitChangeEntry paths"]
    Snap --> Cache["GitChangesSnapshotCache"]
    Snap --> Pub["GitChangesSnapshotPublisher"]
  end

  subgraph App
    Pub -->|"SignalR GitChangesSnapshotUpdated"| Q["WorkspaceGitChangesWriteQueue"]
    Cmd -->|"ResponseCommand snapshot"| Scanner["GitChangesWorkspaceScanner"]
    Scanner --> Q
    Q --> Handler["GitChangesSnapshotPushHandler"]
    Handler --> DB["SQLite<br/>WorkspaceGitContextRepositoryStatuses<br/>+ WorkspaceGitContextChangeEntries"]
    Handler --> Hub["ContextGitChangesUpdated"]
    Handler --> N["IWorkspaceGitChangesNotifier"]
  end

  subgraph Circuit["Blazor Server circuit"]
    Hub --> Documents["WorkspaceDocuments"]
    N --> Page["WorkspaceGitChanges.LookForNewsAsync<br/>patches the repositories that differ"]
    Load["WorkspaceGitChanges.LoadAsync<br/>open, other context, a look that failed"] --> Read
    Page --> Read["WorkspaceGitChangesReadService"]
    Read --> View["WorkspaceGitChangesView in memory"]
    View --> Builder["GitChangesTreeBuilder.Build"]
    Builder --> Rows["IReadOnlyList of GitChangesTreeRow"]
    Rows --> Tree["GitChangesTree.razor<br/>@foreach every row"]
  end
```

GrayMoon never runs git from the App. The Changes page never calls the Worker to paint the tree: it reads SQLite only. Worker scans happen on watcher debounce, periodic and reconnect audits, manual Refresh, post-mutation snapshots, and post-sync rescans.

## 2. How changed files are collected (Worker)

### Command and pool

| Piece | Location |
|---|---|
| Request | `GrayMoon.Worker/Jobs/Requests/GetGitChangeStatusRequest.cs` |
| Response | `GrayMoon.Worker/Jobs/Response/GetGitChangeStatusResponse.cs` (`Snapshot: GitChangeSnapshot?`) |
| Handler | `GetGitChangeStatusCommand` |
| Pool | Worker **read** pool (`ReadOnlyCommands`: `GetGitChangeStatus`, `EnsureGitChangesWatchers`, `ListGitWorktrees`, `InspectWorktree`) |
| Scan implementation | `GitCliRepositoryGitChangesService.GetStatusAsync` |
| Coalescing | `GitStatusRefreshCoordinator.RefreshNowAsync` |
| Watchers | `GitRepositoryWatcher` / `GitRepositoryWatcherManager` |

`GetGitChangeStatusCommand` registers the path in `GitChangesRepositoryRegistry`, acquires a watcher lease, then refreshes through the coordinator (so concurrent requests coalesce into one scan).

### Authoritative scan

`GitCliRepositoryGitChangesService.GetStatusAsync` runs:

```text
git --no-optional-locks status --porcelain=v2 -z --branch --untracked-files=all
```

Optional (user-visible scans with `includeLineStats: true` only):

```text
git --no-optional-locks diff --numstat -z
git --no-optional-locks diff --cached --numstat
```

They run after the status and after the write times of the files are read, so a file saved meanwhile has a newer time in the next scan and its older count is not taken for the new one. Git leaves new files out, so `NewFileLineCounts` adds their lines, as Git counts them once they are staged:

- A file is read in blocks to its end, whatever its size. A zero byte among the first 8,000 bytes makes it binary, and it adds none. `.gitattributes` and `core.bigFileThreshold` are not looked at.
- A link is one line, as in Git. A file that a link leads to outside of the repository adds none, and so does a repository in the repository. `-z` gives the paths of Git unquoted for the same check.
- The counts stay in memory with the size and the write time of their files, so a save of one file does not read the others again. A file saved less than 2 seconds before a count is read again the next time. The counts go with the file, or with the refresh tracker of the repository. Each count adds only the files it read and drops only the ones it knew and that are not new any more, under one lock: a stage or a commit counts beside a scan and does not write an older state back.
- First comes a look at every file that opens none. When it finds one that can have no number, the count ends and nothing is read. Then up to 4 files are read at once, over all repositories of the Worker; the result does not depend on the order in which the reads end.
- The count may take 30 seconds in one scan, from its first place among the 4 reads on. The look at the files has 30 seconds of its own. The wait for that first place ends 60 seconds after the begin of the count, with the reason `LineCountTimedOut`; no file is remembered as too long for it, and like each reason it starts no count by itself. The count runs under a read-only access lease. The limit, a cancelled caller and a removal of the folder also end a read that is waiting for the disk or a server. Windows cannot end the opening of a file, a question about its attributes, and a read that its driver does to the end in the call; the count ends right after those.
- A file whose read began in the first 3 seconds of the time to read and did not end by the limit is remembered with its size and write time as too long. Until it is saved again, the reason comes at once and no file is read.
- A file that is only online (a cloud folder: the attributes `Offline`, `RecallOnOpen`, `RecallOnDataAccess`) is not read, because that would download it. Its reason is `NewFileNotRead`.
- Above `GitChangesOptions.MaxChangesPerSnapshot` nothing is counted and nothing is kept.

The answers of stage, unstage, discard and commit run the two git commands and use the kept counts, but open no new file, because a person waits for them. When a new file has no kept count, the lines that are not staged have no numbers and no reason, and the App asks for the count as it does after a scan of the watcher.

When lines cannot be counted, the snapshot is good all the same: its files stay, the numbers are null, and a reason (`GitLineStatsReasons`) says why. `LineStatsReason` is for the lines that are not staged, `StagedLineStatsReason` for the staged ones, and each pair fails alone. The reasons are `NumstatFailed`, `NewFileNotRead` (gone again, locked or only online) and `LineCountTimedOut`. The files that were read to their end until the time limit are kept, so the next count reads only the others; a file that was not read to its end starts again. The Worker logs one warning with the repository and the reason. Nothing counts again by itself.

Watcher and audit scans leave `includeLineStats` false; the App's `GitChangesLineStatsRefresh` later requests a stats-bearing scan when counts are missing and there is no reason. Requests for one repository and context are debounced into one scan; a new request replaces the pending one in a single atomic swap that cancels it, so concurrent snapshots never leave two scans running.

A visit of Changes asks for a count of the whole Workspace, all contexts one after the other. When a scan or other work of the page runs at that moment, the request follows at its end. While that count runs, a request for one repository is kept: the scan of its context covers it when the request came before that scan began and the scan was done. Each other one is made again at the end, because its change can be newer than the scan. Requests for the whole Workspace during that count, for example of a second tab or of a person who comes back, give together one more count at its end: a file can have changed in a context that the count had passed while nobody had Changes open.

`IGitChangesLineStatsRefresh.IsCounting` is true for a repository of a context from its request until the count has ended, well or not, also while the request waits. The count of a Workspace has ended for a context when it goes on to the next one, unless a request for it is kept. `CountingChanged` is raised when that can have changed, on any thread; what the count found is stored by then. A listener that fails is logged and stops neither the count nor the other listeners. A failed count is one warning in the log of the App, and nothing counts again by itself: the next change, refresh or visit does.

`GitPorcelainV2Parser.Parse` turns the porcelain output into `IReadOnlyList<GitChangeEntry>`. There is **no path pagination** and **no path truncation** on the Worker; the only cap is `GitChangesOptions.MaxChangesPerSnapshot` (default 15,000), above which the scan fails with `TooManyChanges` instead of producing a snapshot. Nested ignored directories are not listed as individual files; an untracked nested git repository appears as one directory entry ending in `/` (`--untracked-files=all`).

### Snapshot model (`GrayMoon.Common.Git`)

```text
GitChangeSnapshot
  Version, BranchName, HeadCommit, detached/unborn/merge/rebase/cherry-pick flags
  Changes: IReadOnlyList<GitChangeEntry>   // every path
  ScannedAt
  Insertions / Deletions / StagedInsertions / StagedDeletions  // nullable
  LineStatsReason / StagedLineStatsReason                      // why they could not be counted

GitChangeEntry
  Path, OriginalPath
  IndexChange, WorktreeChange
  IsTracked, IsConflicted, IsSubmodule
```

`GitChangesSnapshotCache` (Worker singleton) holds the latest snapshot per watched repository and issues monotonic versions (seeded from `DateTime.UtcNow.Ticks` so a Worker restart is not rejected as stale). `StampAfterMutation` re-versions mutation results so a mid-mutation watcher scan cannot win over the correct post-mutation snapshot.

### Push vs request/response

Two ways a full snapshot reaches the App:

1. **Solicited:** App `GitChangesWorkspaceScanner` → `GetGitChangeStatus` → `ResponseCommand` → scanner builds `GitChangesSnapshotNotification` → write queue.
2. **Unsolicited:** watcher-driven coordinator scan → `GitChangesSnapshotPublisher` → SignalR `WorkerHubMethods.GitChangesSnapshotUpdated` → `WorkerHub.GitChangesSnapshotUpdated` → same write queue.

In both cases the payload includes the **entire** `Changes` list for that repository.

A read that failed has its own message, `GitChangesScanFailedNotification` (workspace, repository, path, version, code, text), and takes the same write queue:

- `WorkerHub.GitChangesScanFailed` (`WorkerHubMethods.GitChangesScanFailed`) takes the failures that the Worker reports: `GitStatusRefreshCoordinator.ScanFailed` → `GitChangesSnapshotPublisher` → SignalR. The Worker reports a scan that failed when nothing tries it again: one that somebody asked for at once, one of the file watcher after its last retry (04, section 9). So the scanner of the App only logs a failure that the Worker answered. The version is that of the scan, or the next one when the scan ended without a result.
- `GitChangesWorkspaceScanner` makes one itself (code `NoAnswer`) when its read got no answer: a time limit, or an error on the way. Its text is always the same, and the log has what happened. Its version is one above the highest version that was stored, or waited in the write queue, when the read was asked for. A good read that was stored meanwhile and the late answer of the same read are both newer.
- It is no failed read when the caller cancelled it, when the context is or was paused meanwhile, or when the Worker went away or was replaced.

## 3. How the App persists snapshots

| Piece | Role |
|---|---|
| `WorkspaceGitChangesWriteQueue` | Single reader; stores only the newest waiting snapshot and the newest waiting failure of each checkout |
| `GitChangesSnapshotPushHandler` | Version gate, store the differences of the entries, broadcast |
| Context tables | Always written: `WorkspaceGitContextRepositoryStatuses`, `WorkspaceGitContextChangeEntries` |
| Legacy tables | Only when `GitChangesOptions.WriteLegacyGitChangesTables` and the context is the special Workspace |

Per repository + context, the handler:

1. Rejects `snapshot.Version <=` persisted `SnapshotVersion` of the context row. With dual-write on, a legacy row whose version is already equal or higher skips only the legacy write for that snapshot; the context tables are still written and broadcast.
2. Updates status counts (`StagedCount` / `ChangedCount` / `ConflictCount` derived from the entry list) and the line counts: the numbers of the snapshot or their reasons, each of the two pairs alone. A side without files has zeros. When the snapshot did not count, the stored numbers and reasons go, except in step 3.
3. Inside its transaction, reads the stored change entries of that context+repo and compares them with `snapshot.Changes` (`GitChangesRowDiff`: whole rows, equal ones counted). A snapshot that did not count gets the stored numbers and reasons back only when no file can have changed: no row and no stamp differs, `HeadCommit` is equal, each row that has a file (`GitChangePaths.HasFile`) has a stamp, except a repository in the repository, which adds no line whatever is in it, each row that is staged and changed has the same `IndexId` (a part of a file can be staged without a save, which moves lines from one side to the other), and there are at most `GitChangePaths.MostListed` rows. So the audit of an unchanged repository keeps its numbers, and a count that failed is not tried again. A new content with the same size and write time is not seen.
4. Deletes the entries that are gone and adds the new ones.
5. Commits, asks `GitChangesLineStatsRefresh` for a count when a side with files has no numbers and no reason, then `IWorkspaceGitChangesNotifier.Publish` and SignalR `ContextGitChangesUpdated(workspaceId, contextId, repositoryId)`. The handler computes `ContentDigest` (SHA-256 over the sorted entry tuples plus branch, head, state flags, counts, line stats and their reasons; `GitChangesContentDigest`) and `PathCount`, and stores both on the status row, where the Changes page compares the digest with the one it shows. With dual-write on it also broadcasts the legacy `GitChangesUpdated`.

The stored entries are always exactly those of the last stored snapshot; only the differing rows are written. An unchanged snapshot writes no entry row but still updates the status row, moves the context's `StateRevision` and publishes. The digest and the new rows are computed before the transaction (the digest again inside it when stored counts were kept, which is for a short list only), which holds the database's write lease (03, "Write discipline (one write lease)").

A failure (`HandleFailureAsync`) goes to the context of its path only, as a snapshot does:

- It is stored when its version is above `SnapshotVersion` and above `LastErrorVersion`; without a row it makes one. A failure of a paused context or of an unknown path is dropped.
- The same code and text as the stored failure change only `LastErrorVersion`, without a new `StateRevision` and without a message: a repository that is not cloned fails at each read, and no page and no cursor of a `gm_` tool has to start again for it.
- Another failure changes the three error columns only, moves the `StateRevision` and publishes. The digest stays, because the files are the same: the Changes page compares the error too.
- A snapshot removes the error when its version is `LastErrorVersion` or above. The same version is possible: the App takes the next one for a read without an answer, and after the clock of the Worker went back a scan can get just that one.

So the stored row is the same in whichever order a snapshot and a failure arrive. The read service of the page leaves out a repository whose first read failed, as it does one that was never read.

`Path` / `OriginalPath` are `MaxLength(2000)` on `WorkspaceGitContextChangeEntry`.

## 4. How the UI loads and builds the tree

### Page open (no Worker)

`WorkspaceGitChanges.LoadAsync` (`Components/Pages/WorkspaceGitChanges.razor.cs`):

1. Loads the Workspace name for the header.
2. Calls `GetContextSummariesAsync` first. When distinct path count is at or below `GitChangesOptions.FullHydrationMaxEntries` (default 1_500), hydrates with `GetContextAsync` (**Full** mode). Above the threshold, keeps summary-only repos (**Summary** mode) and seeds every repository as collapsed; an active filter does not change the mode, it runs as a server-side search overlay.
3. `RebuildRows()` → `GitChangesTreeBuilder.Build` (Full) or `BuildFromCache` + `GitChangesTreeNodeCache` (Summary).
4. Optionally restores a remembered file selection. The in-memory `WorkspaceGitChangesSelectionMemory` is per circuit, so it covers SPA navigation only; every selection is also written to browser localStorage (`graymoon.gitChanges.selection.{workspaceId}.{contextId}`, like the tree expand state) and read back when the memory is empty, which is what makes the selection survive F5 / Ctrl+F5. A stored file that no longer exists is dropped. The open file is kept in `graymoon.gitChanges.view.{workspaceId}.{contextId}` (`ChangesStoredView`). The open folders of the tree are kept per context in `graymoon.gitChanges.tree.{workspaceId}.{contextId}` (`WorkspaceGitChanges.TreeState.cs`). At which stop the page starts is in `09-branch-activity.md`. The diff fetch is the only Worker call on open, and it does not gate the tree. In Summary mode, restoring a selection expands ancestors and `GetEntryPageAsync`-hydrates those prefixes.

When the open file is not in the list any more, the line above its text says what became of it: it was committed (with "Show the commit"), it was renamed, or it has no uncommitted changes any more. "Show the commit" goes there as soon as the map is open, and the file is opened there under the name that it has in that commit. The page can hear of a commit before the map has loaded it, so a map without the commit first reads what the App has now (`newest` in `activity-host.js`) and is asked once more. When there can be no map, the map does not answer, or the commit is not on the timeline then, a message says so and nothing else changes.

`GetContextAsync` / `LoadContextAsync` still load every entry for the context when Full mode is chosen. Summary mode leaves `Changes` empty until the user expands a repository or folder; children come from `GetEntryPageAsync`. Path indexes: `(context, repo, Path)` and `(context, Path)` (migration 13).

`GetEntryPageAsync` (unfiltered) groups and pages **in SQLite**: one raw-SQL CTE restricts to the section and a binary `Path` range on the `(context, repo, Path)` index, groups by next path segment, and returns `take + 1` rows after the keyset cursor (`f:name` / `p:name`), so only one page of rows is materialised. Order is folders and directory entries first, then files, each by `NOCASE` name with a binary tiebreak (identical to the builder's ordinal-ignore-case order for ASCII names; `GroupDirectChildren` / `OrderChildren` remain the in-memory reference and serve the filtered path). Summaries also carry per-repository changed-kind counts so the header chips work without entries. Bulk consumers (copy all paths, Undo confirmation) and selection checks use `GetEntryPathsAsync` and `EntryExistsAsync`, which read Layer B on demand and retain nothing.

### Live updates

The page has no hub connection for this: a message that is sent while a connection is down is lost, and nothing would tell the page afterwards. `WorkspaceGitChanges.Realtime.cs` listens to `IWorkspaceGitChangesNotifier` in its own process, as the map beside it does. The news only says that something is stored in a context. The page then reads what is stored for each repository of it (`GetContextStampsAsync`: content digest and error, one small query), compares that with `_view`, and patches **only the repositories that differ**, came or went. It also looks once when it begins to listen and after each successful load, so it finds what was stored in between. One look runs at a time, and news during one starts another. When the look fails, or the load before it failed, the whole load runs; when that fails too, the next news tries again, also one that came during that load. The look ends with the page. Full mode re-reads that repository's entries (`GetRepositoryAsync`). Summary mode reads only its status row and kind counts (`GetRepositorySummaryAsync`), drops its node caches, and re-fetches the first page of each expanded prefix (Outcome `PatchedOnly`). The drop and re-fetch run with intermediate tree paints suppressed (`_quietCacheRefreshDepth`; also a patch that finishes while another is re-fetching defers its paint to that one), so the repository's rows never flash empty or "Loading..." - this matters right after a reload, when the scan activated by route activity pushes one snapshot per repository. Fetches in flight are tracked by cache object, so a fetch started before an invalidation is discarded and never blocks its replacement. If the patched counts cross `FullHydrationMaxEntries` (and no filter is active) the page reloads into the other mode. It does not reload sibling repositories. News of other contexts is ignored.

### The lines in the header

The header adds up the lines that are not staged (`GitChangesSummaryStats`), and only when each repository with such files has both numbers. One without them is enough for no sum: a sum that leaves it out would be wrong. The numbers of a repository whose last read failed are from the read before it, so they count as not known. A repository without unstaged files is not in the sum and needs no numbers. With +0 -0 there is nothing.

In place of the sum the header has a text (`GitChangesLinesNote`, the one place for these words), and its tooltip names the reason and at most three repositories, then the number of the others:

- "counting lines" while a repository without numbers is being counted or waits for it, also by a Refresh of the page. This has priority.
- "lines not read" otherwise. The reason is that of the count; else a failed read of the repository, a pause of monitoring, an absent Worker, or "Not counted yet". When the header already says "1 not known" with its tooltip, a failed read, a pause and an absent Worker are not said of the lines again.

The page keeps the repositories that it shows as counting. One that stopped counting stays in that state until its row was read again, also after a scan of the page, so nothing else shows between the end of the count and the numbers. A count that ended while the page loaded has its rows read again at the end of the load, and of two live reads of one repository only the newer one is used.

### Status scans and the page

Opening the page does not start a status scan. Scans are activated by workspace route activity (`WorkspaceGitChangesRouteActivity` → `WorkspaceGitChangesActivation`), monitoring (`GitChangesWatcherKeeper` renews watchers without git, `GitChangesAuditScheduler` scans), line-stats fill-in, Sync post-hooks, and the Refresh button. Route activity is held by `WorkspaceGitChangesActivityBinder`, an interactive server island (`prerender: false`) in the static `MainLayout`, so the lease lives as long as the circuit; the watcher lifecycle that depends on it is in `04-runtime-communication-and-concurrency.md`.

### Tree construction

`GitChangesTreeBuilder` (`App/Services/GitChanges/GitChangesTreeBuilder.cs`) is a pure function. Shape:

```text
Staged (section) → Repository → Folder* → File
Changed (section) → Repository → Folder* → File
```

Output is a flattened `List<GitChangesTreeRow>` (kinds: `Section`, `Repository`, `Folder`, `File`, `More`). Collapsed keys omit descendants from the list. **Full** mode: default `_collapsedKeys` empty (fully expanded). **Summary** mode: repositories start collapsed; expanding fetches the **first page** of that prefix (plus first pages of already-open child folders). A repository or folder is drawn open only when its first page is there (`BuildFromCache`); until then it is closed, with a still sign in the place of the arrow. A partially loaded level ends with a `More` sentinel row; when the virtualizer renders it, the next page is fetched, so the circuit only retains what was scrolled to and every file stays reachable. Caches of collapsed prefixes are evicted once retained children exceed `CircuitVisibleRowBudget` (never expanded ones); a failed fetch says "Could not be read" in its row, and it is read again only when the person presses "Try again" or opens the folder again. The rows of a commit come from the same builder (`BuildOfCommit`): their keys begin with `commit/`, and they have a `RepositoryId` but no `WorkspaceRepositoryId`, so that no action finds a repository for them. Revealing a selected or walked file pages its ancestors until the file is cached.

Filter (`WorkspaceGitChangeSearchMatcher`) runs **client-side** over hydrated entries in Full mode. In Summary mode it runs **server-side**: `IWorkspaceGitChangesReadService.SearchEntriesAsync` streams entries in `(repository id, path)` keyset order, applies the same predicate (`WorkspaceGitChangeSearchMatcher.Compile`, parsed once), keeps only matches, and returns a page plus a cursor; the first page also reports the total match count and the paths of all matches (`GitChangesFoundFiles`), from the same reading. The page (`WorkspaceGitChanges.Search.cs`) debounces typing, cancels the previous query, and holds the hits fetched so far and those paths (`SearchState`). Results render as a normal tree with every folder open and a "Loading more matches..." sentinel that fetches the next page until every match is listed; a "N matches" line shows the total, and section counts are hidden until all pages are loaded. Search results use their own expand state, never persisted and never touching the browse tree's page caches, so clearing the filter returns to the browse tree instantly. A live update re-runs the search to the loaded depth, a snapshot-version change between pages restarts the cursor, and the change walk collects its list with the same paged search. Supported tokens: plain text, `repo:`, `status:`, `staged:`, `ext:` (via `FilterSearchExpression`).

While there is a text in the search, the buttons of a section, a repository or a folder (Stage, Unstage, Undo and Copy) take only what the search found there, also those in closed folders and those whose page is not fetched. `WorkspaceGitChanges.Found.cs` is the one place that says which these are: the tree asks it for the number in the tooltip (`FoundActionOf`), and the action asks it for the paths at the click. In Full mode it runs the matcher over `_view`; in Summary mode it has the paths of the first page of the search. They are not known from the first letter until that page is there, from a live update until the search is read again for it (`_viewNumber`), and after a search that failed; the buttons are off then, and a click that was on its way does nothing. Stage and Unstage send the paths with the scope `Folder`, not `ExplicitPaths`: the Worker takes only `ExplicitPaths` with one path for the word of a person that a conflict is solved. A path to stage that is gone since the scan is left out in the Worker (`FindStillThereHoldingLockAsync`): `git add` would refuse the whole list for it. To unstage, Git does that itself. Undo keeps its scope and sends them as `confirmedPaths`. An untracked folder that Git does not list file by file is found and its path is copied, but Stage and Undo do not take it, and their tooltips say so. Test anchors: `ChangesPageFoundFilesTests`, `GitChangesFoundFilesTests`, `StageListedFilesTests`.

Directory entries (`path` ending in `/`) become `IsDirectoryEntry` Folder rows: no diff, no Stage/Undo.

### Rendering

`GitChangesTree.razor` renders with Blazor `Virtualize` over the flattened row list (fixed row height `FileTree.RowHeightPx`, 28px, `@key="row.Key"`). Only the viewport (+ overscan) is synced to the browser; lazy child fetch is Summary-mode expand via `GetEntryPageAsync`. Diff content is separate (Monaco / markdown preview) and loads per selected file through `GetGitFileDiff` on the Worker **diff** pool.

A file row has its icon, a button that opens the file in the viewer, or leads from the open file to its place on the map, which Tab reaches as it does the other buttons of a row; a Changed or Staged section keeps its icon; folder and repository rows have none, and folder names are dimmer than file names (not that of a selected folder). File, folder, repository and section rows have a copy button (a file copies its path, the others the paths of their files), also at a commit, where the tree has no Stage or Undo. The paths are those of all files in the row, also of the ones that are in closed folders; at Now a text in the search leaves only those of the found files. At a commit they are still all of them; a repository of a commit that says why it shows no files has no button. While the files of a row are read, the spinner is in the place of its arrow. The last button of a row is centered on the column of the status letters. The buttons take the place of the letter or the number when the pointer is in the right part of the row (`git-changes-tree__near`, a third of the row and at least three buttons wide) or rests on the row for a second, so a pointer that goes over the list leaves the letters. This is CSS only.

The files of a commit are rows of the same tree (`CommitListSource`), without actions: see `09-branch-activity.md`, "The files of the panel".

The markdown preview (`MarkdownDiffViewer.razor.js`) has its own zoom. Ctrl+wheel over the document (a touchpad pinch arrives the same way), and Ctrl+plus / Ctrl+minus / Ctrl+0 while focus is in the preview, and the zoom in / zoom out / reset icons left of the expand control in the preview chrome (`MarkdownDiffViewer.ZoomAsync`), set CSS `zoom` on the document element only (50% to 300%) and cancel the browser's page zoom, so the rest of the page keeps its size and the text re-wraps to the pane. The level is shared by every preview in the browser tab and kept in sessionStorage (`graymoon.git-changes.md-preview-zoom`), so it survives a page reload until the tab is closed. A Mermaid diagram scales with the document: it is fitted against its frame as the frame is at 100%, so on screen it grows and shrinks with the text, and the frame grows with it up to the visible pane height; a diagram larger than its frame is clipped around its centre and panned with Alt-drag. The Monaco diff and the Mermaid lightbox are not affected. The vendored Mermaid bundle carries one local patch for label wrapping on fractional display scaling (`MermaidBundleWrapPatchTests`).

Every fenced code block of the preview has a copy icon in its top-right corner, shown only while the pointer is over that block. `wrapCodeBlock` puts the `pre` in a `div.markdown-code-block` frame and adds the button (`.markdown-code-copy`) outside the `pre`, so it stays in the corner while the code scrolls and is not part of the copied text; a click writes that block's text to the clipboard and shows the "Copied!" toast. A Mermaid diagram keeps its own zoom, reset and expand controls; a diagram that falls back to its source (`pre.mermaid-fallback`) gets the copy icon.

The **Changes** mode marks insertions and deletions on the parsed documents (`MarkdownHtmlDiff`), so its HTML is always well formed. Blocks (paragraphs, headings, lists and their items, tables and their rows) are aligned first; words are compared only inside two blocks of the same kind that share at least 35 percent of their words, and any other block is shown whole as deleted or inserted, so text of unrelated blocks is never mixed. Cells of a row that kept its column count are compared column by column. A code block or Mermaid diagram is never compared word by word. The marks are `ins.diffins` / `del.diffdel`, and `diffmod` on both sides of a replacement.

HTML written in a markdown file is rendered when its tag is plain document HTML (`MarkdownProseDiffService.RawHtmlTags`: text, lists, tables with `colgroup` and `colspan`, images, anchors such as `<a id="..."></a>`, `details`), about what GitHub renders. Any other tag stays the text that was typed: a literal `<PackageVersion>` in a sentence, and `script`, `style`, `iframe`, `form` and its controls. The decision is made per tag while Markdig renders (`SafeRawHtmlExtension`); the sanitizer then runs over the whole result as before, so an event attribute, a `javascript:` URL or a style other than `width`, `text-align` and `vertical-align` never reaches the browser, whoever wrote it. The Documents page uses the same service.

A fenced code block that names a language is syntax highlighted in the browser by highlight.js (`highlightCodeIn`), in Changes, Before and After alike. The library is vendored unchanged under `wwwroot/highlight` (version and file list in its `README.md`) and loaded on first use: `highlight.min.js` is the "common" build, and `languages/` adds PowerShell, F#, Dockerfile and Batch. A fence without a language, or with a language highlight.js does not know, stays plain monospace; the language is never guessed (`highlightAuto` is not used). The server keeps the `language-xxx` class Markdig writes and the sanitizer drops `style`, so the colors are `hljs-*` classes styled in `wwwroot/css/git-changes.css`. Highlighting changes only the markup inside `code`, never its text, so the copy icon and Find are unaffected, and a Mermaid fence is still a diagram. `MarkdownPreviewHighlightTests` runs the vendored files and holds the language and alias set.

A link of the preview is followed inside the preview (`followLink`), from the document and from a Mermaid node with a click target, in the inline diagram and in the expanded one. Mermaid stays at `securityLevel: 'strict'`: it draws such a node inside an SVG link (`xlink:href`), which `linkHref` reads next to `href`. `linkKind` tells three kinds apart. A link with a scheme or a host is opened by the browser in a new tab (`openSafeLinks` sets `target="_blank"` only on these). A link that is only `#heading` scrolls the document to the element with that id; heading ids are the ones GitHub makes (`AutoIdentifierOptions.GitHub` in `MarkdownProseDiffService`), because that is what such links are written for. Every other link is a path and goes to the page (`MarkdownDiffViewer.OnOpenLink`). In the expanded diagram a press starts a pan and captures the pointer, so the link under it is followed when the pointer is released within 4 pixels of where it was pressed (`onLink` of `attachPanZoom`), and the click that may follow a pan is swallowed; a drag never follows a link. A Gantt `click` is not covered: Mermaid draws no link element for it.

`ChangesViewer` follows the link and asks its `IFileViewerSource` for the document. `MarkdownLinkResolver.Resolve` turns the link into a repository-relative path against the directory of the file shown (`/path` starts at the repository root); the image embedder joins paths with the same `CombinePath`. A path that climbs above the repository root, and a file whose extension is not markdown (`IsMarkdownPath`, the list Changes uses), do not navigate. Otherwise the Worker reads the file (`IGitChangesWorkerClient.GetFileTextAsync`, the `GetFileContents` command, where `GitRepositoryPathValidator` and `RepositoryPathContainment` check that the path stays inside the repository on disk, links included); a file that is not there does not navigate, which includes a file whose change is a deletion. Each case that does not navigate shows a toast with the reason. The answer is a `ViewerLink` with the document of the other file, a heading, or the message of why nothing opens. At Now a file that is a change opens as its diff, so Source, Changes, Before and After apply; another one opens as it is on disk. At a commit the file is the one of that commit. The row of the file is marked in the list when the list has it. `other.md#heading` scrolls to the heading after the diagrams are drawn (`setHtml` with a heading id).

Each followed link keeps the file the user came from (`_back` of `ChangesViewer`); the Back button of the preview header (`MarkdownDiffViewer.CanGoBack`) pops it and shows that file from its top, as a change when it is one (also when it is not on disk). The header names the file shown, with its repository path as tooltip. The header has the same height with and without the Back button, and the button is level with the file name: the header centers its items, and the button, which is taller than one line of the header, has a negative block margin (`.markdown-diff-viewer-header__back` in `wwwroot/css/git-changes.css`). Any other way to a file - the tree, the change walk, the restored selection - clears the history. `MarkdownPreviewLinkTests` holds the resolver, the heading ids, the Worker read and the wiring of the script; the script is not run in a browser by a test.

A read only repository (`GitChangesTreeRow.IsReference`) shows a padlock (`ReferenceLockIcon`) after its name. The label of a repository row is its own component, `GitChangesRepositoryLabel`, so it can be rendered in a test outside the virtualized list. The commit planner leaves it out (`WorkspaceCommitTargetPlanner`, `ReferenceReason`) and so does the planner of Undo across all repositories (`WorkspaceDiscardTargetPlanner.PlanAll`); Commit, Stage All, Unstage All and Discard All skip it, while staging, unstaging and discarding that one repository still work. A repository on a tag (`GitChangesTreeRow.IsOnTag`, filled by `WorkspaceGitChangesReadService` from the operation policy) is handled the same way: the same padlock with its own tooltip, left out by both planners (`OnTagReason`; `IsLocked` on the view means read only or on a tag), and a commit there is refused by the policy. The rules are in 05 ("Read only repositories and the operation policy").

### Next change while a file is read or compared

Whether a file has a change to go to is known only when it was read and compared. Until then Next / Previous change stay in the file; "no change here" would take the person to the next file, past one that was never seen.

- **Reading:** `ChangesViewer` does nothing while it reads the text and until its editor or preview has it, because that still holds the file before and would answer for that one. A read that ends in an error, a binary file and a missing Worker hold nobody: the next press goes on to the next file.
- **Comparing:** Monaco compares the two texts in the background. Until that is done, `SimpleDiffNavigator` (`GitDiffViewer.razor.js`) answers "still in this file" (`_keepStep`). Monaco also reports that the comparison of the former file is gone, with `null` for the changes; that is not an answer about the new one.

The press is not repeated afterwards: the diff viewer goes to the first change of the file by itself, or to the last one when the file was reached with Previous change. A press in the other direction is used up too: the person is at the change by which the file was entered, and the next press counts. Only a newer text of the open file, which keeps its place, makes the step when the changes are known.

**Limit:** when Monaco's comparison itself fails, it tells nobody. `onDidUpdateDiff` does not come, and `waitForDiff()` of its view model waits for a finished comparison and never ends (0.52.2). Next / Previous change then stay in that file; choosing another file in the tree goes on.

### The file viewer

`ChangesViewer` (`Components/Changes`) shows the open file as the stop of the timeline has it, at Now and at a commit. It knows neither of the two: it asks an `IFileViewerSource`, of which the page makes a new one for each stop. `WorkingViewerSource` reads the working tree (`WorkingFileReader`), `CommitViewerSource` reads a commit, and `StartViewerSource` the files before the first commit of the branch. What they answer is a `ViewerDocument`: the two texts, a label and a note, the preview, the links, and whether its diagrams have to be drawn isolated.

- **What is on screen stays** until the next text is complete, the preview included. A read that ends after another one began changes nothing, and there is no spinner. While the playback, a replay, the first story or a catch-up runs (`IsSettled` is false) the viewer follows nothing and reads once when it rests; a file that the person clicks is read at once. Meanwhile the line above the text says "Shown as at ... while playing" (`IsPlaying`, which the page does not set for one single step or for new commits on their way to Now).
- **Another stop:** the same file in the same place, by line. A file that the commit did not change is shown with "Not changed here". One that is not there leaves its last text, which says from which stop or which comparison it is, also when the person opens the file again there with the button File. One that cannot be read leaves it too when the viewer follows the stop; when the person opened it there, only the error with Retry is shown. It names the commit of the repository of the file at that stop (`StopName`), as the label of the side does, because the stop can be a commit of another repository; before the first commit of that repository it is "the start of the branch". What a commit has is read once (`IsFixed`): a new `Revision` reads nothing there. What could not be read is asked for again by Retry, or comes when the list asked again with success (`Renewed`). The page names the repository of the open or selected file to `CommitChangesReader` (`Wanted`), which asks it first, because only two are read at a time.
- **The start of the branch:** nothing has changed there, so each file is shown with "Not changed here", as the commit has it that its repository starts from (`OpenStartAsync`, one question for each file). A file that came later is not there, and the last text of this file stays with "Not in this commit - shown as at ...".
- **The Worker:** without one the file waits and is read when it is back. The Worker card comes back for a file, a way back or a link that the person asked for, and not for each stop of the timeline. When another Worker took over before the old one was known to be gone (`FollowNewWorkerAsync`), what got no answer and what failed is asked for again; a text on screen is not.
- **Now:** each new `Revision` of the page asks first whether the changes on screen still exist (`FindNewsAsync`, with the commit that they were read at). When they were committed or are gone the text stays and the line above it says so, with a button. A scan is often newer than the history, and a history can also stay away: no map was opened yet, the Worker is away, the context is paused, or its read failed or was put off. As long as the stored history is not of the last commit it is not known whether a commit took the changes (`UncommittedEndAnswer.IsKnown`), for whatever reason. That decides only which sentence is shown: a file that changes again is renewed, and when the changes are gone the line says "No uncommitted changes any more". The next `Revision`, which comes with the history too, asks again, and when the history names the commit the line becomes "This file was committed". Once said, that stays while the history of a later commit is read. That the changes are gone stays said too when a scan fails, until the file has changes again. The commit that is asked from (`ViewerDocument.ReadAt`, kept by the page for a reload) moves on only when it is known that no commit up to there took the changes: not while the history is missing, behind or failed, not with a scan that failed, and not for a scan that came between the question and the text. A folder that differs from the last commit needs no history: its text is the newest state, so the commit moves on to that one and no older commit is news for it. Git reads the list of the files before the last commit, so a scan during a commit has the new commit and still the change that it took; for the same reason "and it has new changes" is said only when the folder is read and differs from the last commit; the folder is compared again only when the file or the last commit changed. Otherwise the newer text is shown in its place, and waits while text is selected (`updateDiff` and `updateHtml`; `OnUpdateWanted` follows when nothing is selected any more). Known limits: (1) the only sign of "This file was committed" is a later commit that touched this path, so it is also said when the changes were undone by hand and a pull or another commit touched the file for another reason, or when a commit of somebody else arrives while the changes are still there. (2) While a history cannot be read (`Failed`, `Deferred`), a commit that took the file is shown as "No uncommitted changes any more". (3) So is an amend that took them, because the commit that is asked from is not in the history any more.
- **The side at Now** is the one that was open for as long as the file has it. A renamed file is followed to its new path, and its staged diff compares it with the old path in the last commit. A file in conflict has no text of its own in the index, where it would look like a new file, so the folder is compared with the last commit. So is a file that the scan knows no change of, because the next scan can find one: "Not changed here" is said only when the texts are the same, and "No changes known" when they cannot be compared (binary, too large, Git LFS).
- **The walk:** `StepChangeAsync` goes to the next change and tells the page with `OnPastLastChange` when there is none. The next file is then entered at its first change, or at its last one on the way back. When the next file is the open one, the page calls `GoRoundAsync`, which goes from the last change to the first one without a new read.
- **Isolation belongs to the document,** not to the viewer: the one `MarkdownDiffViewer` shows files of both kinds, so each call says whether the diagrams are drawn in the closed frame, and a diagram that was drawn in the other way is drawn again.
- **The place** is kept under the name of the file without the commit, and `HasSameText` keeps the editor from getting a text that it has.
- **Quick steps in the editor:** Monaco leaves two promises alone that end with an error when the next text comes soon. `setDiff` makes the view model of each comparison itself and disposes it before its texts, because Monaco never ends one that it made itself ("no diff result available"). `moveCursor` switches the search for the word at the cursor off for the moves of the script, because it is dropped with the text ("Canceled").

### Escape in the viewer

Escape goes back to the map also while the keyboard is in the text of the diff (`graymoonGitChangesBindReviewEscape` in `wwwroot/js/git-changes-splitter.js`, `BackFromEscapeAsync`). The keyboard of Monaco is a text field that marks every Escape as used, so the mark says nothing there. A marked Escape counts only when it comes from that text area (`.git-diff-viewer textarea`). Elsewhere in the viewer the mark is respected: the accessible view (F7) closes itself without stopping the key. What Monaco used is told apart because Monaco stops the event when one of its commands handled the key (a selection, a menu); only an Escape that comes out of the editor reaches the page. The listener is at the window, so the keys of the map, which are heard at the document, come first in any order of their start: a drag in the map ends with Escape, and the file stays open. An open hover closes without stopping the event, so `keepEscapeOfHover` in `GitDiffViewer.razor.js` stops it. A find box that is open is closed by the page with `closeFindWidget`, also when the focus is not in its side of the diff. An update of Monaco has to keep the stopping of the event: `SplitterScriptTests` checks it in the vendored `editor.main.js`, and `GitDiffViewerLoadTests` holds the hover.

## 5. What lives where (memory and serialization)

| Layer | What it holds for a large change set |
|---|---|
| Worker process | Full porcelain parse + `GitChangeSnapshot` in coordinator/cache for each watched repo |
| Worker → App SignalR | Full `GitChangesSnapshotNotification` JSON (all paths). App `MaximumReceiveMessageSize` = **10 MiB** (`Program.cs`) |
| App SQLite | One row per entry per context+repo; a snapshot writes only the differences |
| App write path | Transient EF entities for the whole entry set of one repo |
| Blazor circuit | Full mode: `_view` (all entries) + `_rows`. Summary mode: summaries + `TreeNodeCache` for expanded prefixes + virtualized `_rows` |
| Circuit → browser | Virtualized tree window (+ overscan); not every logical row |

Worker→App snapshots and the SQLite comparison (writes too, when most rows change) are still O(paths) per repository (not planned now; see the todo document). Circuit open and live update for large inventories are summary-first and per-repo.

`GitChangesOptions` also carries hydration knobs (`FullHydrationMaxEntries`, `TreePageSize`, …) in addition to parallelism, watcher debounce/idle/renewal, and legacy dual-write. There is still **no** product inventory cap.

## 6. Current limits, batching, pagination, virtualization

| Concern | Today |
|---|---|
| Change-count limit | `GitChangesOptions.MaxChangesPerSnapshot` (default 15,000); a scan above it fails with `TooManyChanges`. `FullHydrationMaxEntries` is an internal hydration switch only |
| Path pagination / lazy folder children | `GetEntryPageAsync` + expand in Summary mode |
| Tree virtualization | `Virtualize` with fixed 28px rows |
| Client inventory | Full context on Full-mode open; Summary mode holds summaries + expanded prefix pages |
| Filter | Full client scan of `_view` in Full mode; Summary mode uses paged server-side search (`SearchEntriesAsync`) and holds the paths of all matches |
| Persist strategy | Compare the stored rows of the repository with the snapshot; write the differences |
| Worker scan batching | Per-repo coalescing only; parallel across repos via `MaxParallelRepositoryOperations` |
| Diff | On demand, one file; soft size / binary / encoding states in `GitDiffDocument`. `TooLarge` is a side over 5 MiB, or both sides together over 8 MiB as JSON (`GitRevisionReader.MaxDiffJsonBytes`), at Now, on the map and at a commit alike. The JSON size is an upper bound (`JsonSizeOf`), so an edited file of source code is too large from about 3 MB a side; a new or deleted one has one side |
| SignalR receive cap | 10 MiB (shared with Sync and other large commands) |

Circuit open, expand, virtualize, search and live-update shape no longer grow with path count. The SQLite comparison and Worker→App payload size remain O(paths); possible follow-ups are in `docs/todo/ideas/git-changes-large-changeset-scale.md`.

## 7. Why UX degrades around ~5K+ files

The circuit and DOM cliffs for large inventories are removed (summary open, collapsed repos, virtualize, per-repo live patch, server-side search, digest no-op). Remaining pain follows from hops that are still O(paths):

1. **Persist.** Every snapshot reads the stored rows of its repository to compare them, and one that changes many rows writes many SQLite rows while other writes wait.
2. **Worker→App full snapshot JSON.** Near the 10 MiB hub receive cap at ~50K short paths (chunked transfer is a todo item).
3. **Search cost.** Server-side search is an O(N) streamed scan in SQLite (about 0.5 s to page all 5K matches of a 20K inventory); FTS5 stays an option if larger inventories need it.
4. **Worker porcelain cost.** `--untracked-files=all` can itself be expensive before any UI work starts.

Small workspaces (at or below `FullHydrationMaxEntries`) keep the single-shot Full path: one SQLite read, default expand, no summary round trip.

## 8. Related types and services (index)

```text
Common:     GitChangeEntry, GitChangeSnapshot, GitChangesSnapshotNotification, GitChangesScanFailedNotification, GitChangesOptions
Worker:     GetGitChangeStatusCommand, GitCliRepositoryGitChangesService, GitStatusRefreshCoordinator,
            GitChangesSnapshotCache, GitChangesSnapshotPublisher, GitRepositoryWatcher*
App read:   IWorkspaceGitChangesReadService / WorkspaceGitChangesReadService,
            WorkspaceGitChangesView (+ Repository / Entry views)
App write:  WorkspaceGitChangesWriteQueue, GitChangesSnapshotPushHandler,
            GitChangesWorkspaceScanner, GitChangesWatcherKeeper, GitChangesAuditScheduler,
            GitChangesLineStatsRefresh, WorkspaceGitChangesActivation
App UI:     WorkspaceGitChanges*.cs / .razor, GitChangesTree.razor, GitChangesTreeBuilder,
            WorkspaceGitChangeSearchMatcher, IWorkspaceGitChangesOperations, GitChangesWorkerClient
DB:         WorkspaceGitContextRepositoryStatuses, WorkspaceGitContextChangeEntries
            (+ legacy WorkspaceGitRepositoryStatuses / WorkspaceGitChangeEntries when dual-write on)
Hubs:       WorkerHub.GitChangesSnapshotUpdated, WorkerHub.GitChangesScanFailed; WorkspaceSyncHub ContextGitChangesUpdated
```

## 9. Known gaps (scale)

The inventory is uncapped and every path stays reachable (scroll, expand, search). What is still O(paths), per repository and per snapshot:

- Worker `git status` scan and the full `GitChangesSnapshotNotification` JSON (about 145 bytes per short path; a 50K-path repository is about 8.9 MiB against the 10 MiB hub receive cap, so very large or long-path snapshots can be rejected).
- The App's read and comparison of the repository's entry set, and the writes of the rows that differ, on the single write queue. A first snapshot, or one in which most entries changed, still writes them all.
- Opening Summary mode still computes folder-level numbers on the fly; there is no persisted folder rollup table.
- Search is an O(N) streamed scan (about 0.5 s to page 5K matches of 20K paths).

Reference timings (Windows laptop, in-memory SQLite, synthetic untracked trees, measured when every snapshot rewrote all rows; the benchmark code was removed afterwards): 25K paths: persist 1.2 s, read 62 ms, build tree 54 ms; 50K paths: persist 3.6 s, read 151 ms, build tree 137 ms.

Follow-ups, none scheduled: `docs/todo/ideas/git-changes-large-changeset-scale.md`. Any follow-up must keep every changed path reachable and must not introduce caps or "first N" truncation.

Watcher keepalive and audit gaps (repair time equals the audit interval, no audit on return from Idle, audit cost on very large workspaces) are listed under Known gaps in `04-runtime-communication-and-concurrency.md`.