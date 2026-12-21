# Smart Documents refresh

**Status:** design, not built. Both decisions are made (see the end).
**Written:** 2026-12-22, checked against the code of that day.

## Problem

The Documents page shows a catalog that only a scan updates. Opening the page does not scan, and nothing tells the page that files changed, so the list can be hours old. The Git status letters are live, but **Last modified**, the default sort, is not.

## Goal

1. A changed file leads to a refresh of the list without a click.
2. Many changes lead to few scans.
3. Between a change and its scan, the page knows and says that the list is behind.

The goal is to keep up with files that change during work, not to track every file on disk. See "Limits".

## Design

The existing Git watchers are the trigger. No new watcher, Worker command, hub message or database column.

```text
 file saved
     |
     v
 Git watcher -> git status -> stored projection -> ContextGitChangesUpdated
                              (exists today)             |
                                                         v
                                        page: "Changes found, refreshing soon"
                                                         |
                                                         |  delay and minimum gap
                                                         v
                                              one scan, list updated in place
```

### How the page knows it is behind

One comparison:

> The list is **behind** when a repository of the context has a Git status (`WorkerScannedAt`) newer than the start of the last document scan (`last_full_scan_utc_ticks`).

- Both times exist today and both come from the Worker's clock.
- `GetGitOverlayAsync`, which the page already calls when it opens and on every signal, also returns the newest `WorkerScannedAt`.
- The same rule covers a change while the page is open and a change stored while it was closed.
- A change during a document scan gets a Git status that is newer than the scan's start, so the list is still behind afterwards and is scanned again.

A second save of an already modified file changes nothing in the Git status itself, but it does produce a new status with a new time. That is why the time is compared and not the content (`ContentDigest`).

### When the page scans

| Rule | Value |
|---|---|
| Delay after the list falls behind | 3 seconds, **fixed**. Later changes do not extend it, so constant changes cannot postpone the refresh forever. |
| Gap after the previous scan ended | The larger of 15 seconds and 10 times the duration of that scan. A slow scan therefore uses at most about a tenth of the time. |
| Page opened | The list is shown at once. When it is behind, the same rules apply. |
| Browser tab hidden | No scan. The page stays marked and scans when the tab is shown. |
| Refresh button | As today: scans now and refreshes Git status. |
| An automatic scan fails | Automatic scans stop and the reason is shown. A successful Refresh starts them again. |

An automatic scan does not ask for a Git status refresh (that would produce a new status and start the next scan) and shows no toast. For the same reason Refresh starts its document scan after the Git status refresh has ended, not beside it.

The rules live in `DocumentRefreshScheduler`, a plain class owned by the page, with `TimeProvider`. A planned scan belongs to the session and ends with it, on a context switch or when the page is left.

### What the user sees

The top right corner of the header, where the scan state is today:

| State | Text |
|---|---|
| Nothing new | `Scanned 2 minutes ago` (as today) |
| Behind, scan planned | `Changes found, refreshing soon` |
| Scanning | `Scanning for documents...` (as today) |
| Behind, automatic scans stopped | `May be out of date` (tooltip: the reason, and that Refresh scans now) |

It does not say "Up to date", because of the limits below. Query, sort, toggles, scroll position, open folders and the open document stay. Rows can move, because the default sort is by time.

### The open document reloads by itself

**Why a reload looks bad today.** `ReloadCurrentAsync` goes through `ShowAsync`, the path that opens a document:

- an opaque "Loading document..." panel covers the text during the read;
- `setHtml` replaces the whole content, so every diagram turns into nothing and is drawn again, code loses its colors for a moment and images load again;
- while the diagrams are missing the document is shorter, so the reading position can shift;
- selected text, the current search match and the zoom of a diagram are lost.

**When it reloads.** It does not wait for the scan. A Git signal for the repository that owns the document reads that one document again, at most every 2 seconds. The same content does nothing at all. A document outside every repository is read again when a scan finds a newer time. A hidden tab waits until it is shown.

**How it looks.** A new viewer function, `updateHtml`, next to `setHtml`:

1. No loading panel. The old text stays until the new one is complete.
2. The new HTML is compared with the shown HTML block by block (paragraph, heading, list, table, code, diagram). The viewer keeps the HTML of each block as it was before diagrams and colors were added, so the comparison is exact.
3. Unchanged blocks are not touched: their diagrams, images, colors and zoom stay.
4. Changed blocks are prepared out of sight, diagrams drawn and code colored, and then put in place in one step.
5. The first unchanged block on screen stays at exactly the same height in the window, whatever changed above it.
6. Changed blocks get a faint background that fades within about a second and a half. No fade when the system asks for reduced motion.

The outline, reading time and status letters change with it. The page never scrolls to the change, and shows no toast.

**Details that decide whether it feels right**

| Situation | Behavior |
|---|---|
| A clean document is edited for the first time | It stays the plain document. Opening it would show the Changes mode with insertions and deletions; a reload must not switch to that by itself. The Changes button becomes available. |
| The mode was Changes and the file is committed | There is nothing left to compare, so the plain document is shown. |
| Text is selected in a block that changed | The update waits until the selection is gone. |
| Search is open | Matches are found again; the page does not scroll to one. |
| A diagram is open in the large view | It stays open; the document behind it is updated. |
| A changed diagram has an error (half-written file) | The last good diagram stays until the next version can be drawn. |
| The file was deleted or cannot be read | The text stays, with a notice above it that says so. |

The notice "The Git status of this document changed" with its Reload button goes away.

## Limits

- **Files outside the Workspace's repositories** do not trigger a refresh: a clone that is not in the Workspace, or a loose file when there is no Workspace repository. They are still updated by any scan that runs.
- **Any change in a repository triggers**, also a source file, a stage or a commit, because the signal does not name files. The gap limits the cost. If measuring shows it matters, the Worker can add "a markdown file or folder changed" to its snapshot.
- **The periodic Git audit** stores a new time every 5 minutes, so an idle open page scans about that often. The same audit makes up for a signal that was lost while the Worker was offline.

## Steps

1. Newest `WorkerScannedAt` in `DocumentGitOverlay`; `DocumentRefreshScheduler` with its tests.
2. Page: planned scan, header texts, hidden tab.
3. Viewer: `updateHtml`; page: reload of the open document. Checked by eye on a long document with diagrams, tables and code while it is being written.
4. Measure on the largest Workspace while an agent edits code: scan duration and scans per minute. Adjust the two values.
5. Update 05 "Documents page" ("When the folder is scanned"), the Documents paragraph in `CLAUDE.md` and `GrayMoon.Desktop/HISTORY.md`. Delete this note.

Tests that carry the design:

- a Git status newer than the last scan's start marks the list as behind, an older one does not;
- a change during a scan leads to one more scan;
- constant changes still give a scan after 3 seconds, and never two within the gap;
- Refresh does not trigger an automatic scan after itself;
- a failed automatic scan is not repeated;
- a hidden tab scans once when it is shown;
- a planned scan of one context never runs for another;
- a reload with the same content does not call the viewer;
- a reload keeps the mode on screen when a clean document becomes a changed one;
- a reload that finishes after another document was opened is dropped;
- `updateHtml` keeps the elements of unchanged blocks, and the first visible unchanged block does not move.

## Decisions

| # | Question | Decision |
|---|---|---|
| 1 | A watcher of its own on the context root, or the existing Git watchers? | **The existing Git watchers** (2026-12-22). The page has to keep up with files that change, not track every file. |
| 2 | The open document changed on disk: show a notice, or reload it by itself? | **Reload by itself** (2026-12-22), and it must look good: no flash, no jump, only the changed parts are replaced. |
