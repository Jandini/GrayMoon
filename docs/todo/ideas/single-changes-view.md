# One view for Changes, the map and the review

Status: plan. The first delivery has the go of the person (2027-01-01) and is in work; V1, V1b, V2, V2b, V3 and C-1 are built and pushed in the Feature `single-view` and not in main; there is no pull request yet, and the last review and checks still run; the steps V4 to V12, C-3 and C-4 have no specification and no go. Decisions of the person: 2027-01-01. Read from the source of `589804775fd0`; nothing was run or measured.

The first delivery (V1, V1b, V2, V2b, V3, C-1) has its own specification: work item `changes-now-stop` in `docs/engineering/work-items/` of the workspace repository. That work item says what is built, and which choices the coordinator made for the person.

## Goal

Changes, the Branch Activity map and the review of a commit become one view. The person no longer jumps between pages, and there is nothing to keep in step between them (splitter, tree, selection, full screen). It is delivered in small steps, and each step can be used on its own.

At the end of the timeline the view shows the uncommitted changes, with everything needed to commit them. At an earlier commit it shows that commit for review.

## What the person decided

All on 2027-01-01.

1. The final goal is one view. Changes, the map and the review merge completely, step by step.
2. The timeline gets a last stop named exactly **"Now"**, after the newest commit. It always shows the uncommitted changes, paused or not. One step back is the newest commit, for review.
3. At Now the panel shows the commit box and the files, with stage and unstage, in place of the line "Details, Outline, Files, Commits, Changes". The same applies to a branch without commits.
4. At an earlier commit the head of the panel is a line for that commit.
5. At Now without changes it must be clear that everything is clean: the list says "Nothing to commit", with a button to review the newest commit. The items on the map can be faded then.
6. The map must not hold up the list of files.
7. Large change sets load as in Changes today: folder by folder, while the person opens and scrolls. No spinners.
8. The file icon opens the file viewer. Monaco and Mermaid today; later hex for binary files, HTML, text and pictures. The viewer takes the place of the map. Esc is one way back.
9. The person wants to see what happens during large work (stage or unstage many files, commit). The log lies over the right side only. Over the viewer it is dark as today; over the map it must look good and not darken the map much.
10. The message "... has no place on the map: there are too many new files" goes. A click on such a file leads somewhere useful instead.
11. The map can grow with the files, and the circle of a repository can change its size.
12. The line counts in the header must be correct. The header counts only files that are not staged; that staged files show no line counts is expected.
13. The full screen button hides the page header, as on the map. A side panel button beside it shows and hides the tree.
14. The Commit button stays at the right when the message has several lines.
15. The vertical scrollbar of the trees looks as if it had a border. It should be flat and darker.
16. Selecting a file, in the list or on the map, switches Follow on. The camera stays on that file while it is selected: new saves and commits light up but do not move it. Clearing the selection, Live or Play lets it follow the changes again. Moving or zooming the map by hand switches Follow off, as today.

## Target design

These are proposals. The person heard the main ones and did not object, or decided the points above.

### The parts

- **Left: one panel, never replaced.** The commit box and the list at Now; the line of the commit and its files at an earlier stop.
- **Right: the map or the viewer.** The map stays loaded behind the viewer and draws nothing while it is hidden.
- **The page** owns the selection, the open file, the data of the list, the panel, the full page, the right side and the commit box. **The map script** owns the playback and reports the stop.
- **"Is it Now?" is the one condition** for the list, its actions, the commit box and the guard before a change. Live only decides motion, sound and camera.
- The list and the commit work while the map loads or after it failed. Earlier stops need the map.

### At an earlier commit

- The line has the message, the author and the choice "This commit" or "Branch to here". A switch above the list selects Files or Commits. The line opens the details.
- The list has no actions there. They go at once when the person leaves Now.

### The list

- One tree, one renderer: the one that the review uses (`HistoricalChangesRows`), extended with actions and the selection of several files.
- The data model of Changes stays: everything up to 1,500 entries; above that folders with pages of 200 and a search in the database.
- Without spinners: old content stays until the new is ready, and a folder opens when its first page is there. A slow folder shows a still sign, and a failed one shows a row with Retry.
- After a switch to another Feature the list empties at once.

### Back from the viewer

- Esc goes one step at a time: dialog or menu, search text, viewer to map, full page, then the keys of the map. It never clears a message that the person types.
- One button Map/File stands beside the side panel and full screen buttons, always in the same place. It also leads back to the last file.
- The file icon of the open file leads to its place on the map. No animation. The page opens again as it was left.

### The log strip

- On the map: a see-through strip at the bottom, above the playback bar, about a third high, with a very light tint only behind it. The progress line with Abort is above it. The map stays usable. No spinner and no Matrix rain.
- On the viewer: dark, as today.
- The left panel is never covered; its actions are locked. The strip belongs to the job, so it stays when the person moves to another stop.
- Very short work shows no strip. The strip fades when the work is done and stays after a failure until the person closes it.
- Push, Sync and other pages keep the full overlay. The wait for an AI message uses the strip too.

### Files without a place on the map

The click leads to the mark of the file, else to its folder with a label "+N more", else to the repository with the reason. The row stays selected.

### The clean look

When every repository is known to be clean, the whole map steps back: repositories to 0.7, files and folders to about 0.4. Colors stay, and names of repositories stay readable. Files of a new commit stay bright for the 60 seconds of today. While any state is not known, nothing is faded and nothing says "Nothing to commit".

### Map growth

- The map grows already: new files get free places, circles are fitted around their folders, and neighbours are pushed apart.
- The limit of 200 new files per folder is the cause of the message in decision 10. Raise or remove it after a measurement with 1,500 files in one folder.
- The circle of a repository changes its size smoothly; with reduced motion at once.
- The size means the number of files. It does not follow activity or the shown moment, because the neighbours would then move all the time.

### Viewers

The type of the file selects the viewer. Order: Monaco and Markdown/Mermaid (exist), pictures, text, hex, HTML. HTML runs isolated, without scripts; the source shows first, with a switch to the preview. SVG is shown as an image only.

## Steps

S, M and L are relative sizes, not times.

### The view

| Step | Content | Size | Needs |
|---|---|---|---|
| V1 | Commit button stays at the right (built 2027-01-01, in the Feature) | S | - |
| V1b | Flat and darker scrollbar in the trees, for every scrollbar of the shared slim style (built 2027-01-01, in the Feature) | S | - |
| V2 | The stop "Now", states that are really known, and the clean look (built 2027-01-01, in the Feature) | M-L | - |
| V2b | A selected file switches Follow on, and the camera stays on it until the selection is cleared, or Live, Play or a step to another commit (built 2027-01-01, in the Feature) | S-M | V2 |
| V3 | The list does not wait for the map; "Nothing to commit" (built 2027-01-01, in the Feature, with the same texts in Changes) | S-M | V2, else the list shows and goes again |
| V4 | One renderer for the trees, with actions and several selected files | M | Tests for loading while scrolling first; none were found |
| V5 | No spinners in the list and the viewer | M | V4 |
| V6 | The log strip, first over the diff | M | - |
| V7 | The page owns the panel and the full page; the three buttons | M | - |
| V8 | The merge: commit box, stage, unstage and Undo at Now, beside the map | L | V2 to V7 |
| V9 | Files without a place lead to their folder or repository | S-M | V8 |
| V10 | The review moves into the view; the old views go | L | V8 |
| V11 | New viewers, one at a time | S-M each | V10 |
| V12 | Map growth | M | C-3 |

### The counts

| Step | Content | Size | Needs |
|---|---|---|---|
| C-1 | Never a wrong number: "counting lines" or "lines not read" instead (built 2027-01-01, in the Feature) | M | - |
| C-2 | New files of every size are counted, with Git's rule for binary files | S | Taken into the first delivery with C-1 |
| C-3 | Exact moves: a deleted and a new file with the same content are one moved file | M-L | C-1 |
| C-4 | Line counts for a commit and for "Branch to here" | M | - |

**C-3.** The scan compares the content of deleted files with new files of the same size, and keeps the result while the files do not change. The index of Git is not touched. A file that was moved and edited stays "deleted" and "new" until it is staged.
A real example of 2027-01-01 is the Feature `test-areas` before its commit, when its test files were moved and not staged: 24 modified, 761 deleted and about 762 new files. With exact moves that is an estimated 25 modified, 761 moved and 1 new. Moves are probably also what fills a folder of the map, so C-3 comes before V12.

## Limits found in the source

| Limit | Value | Where |
|---|---|---|
| Entries that the list loads completely | 1,500, above that pages of 200 | Changes page |
| Uncommitted files that the map gets | 1,500 per repository, 6,000 per context | `PendingFiles.cs` |
| Dots that the map draws | 6,000 | map script |
| New files per folder that get a place | 200 (`MOST_NEW`) | `activity-layout.js`; no document says why |
| Kept entries of the layout per repository | 400 (`MOST_KEPT`); above that the repository is arranged anew after a reload | `activity-layout.js` |
| Record of the map in the browser | 256 KB | reason for the limit of 400 |
| Changed files that a scan accepts | 15,000 (`TooManyChanges`) | Worker |
| Text of a file in the viewer | 5 MB for each side | Worker |
| Raw bytes of a file | 2 MB, only the version in the folder | Worker; the committed version needs a new Worker command |
| Line counts of a commit | do not exist | C-4 |

Files that commits touched have no limit of 200: a test lays out 8,000 in one folder.

## Open checks

- Measure the map with 1,500 new files in one folder, then decide the two limits.
- Look at the clean look, the strip on the map and the narrow panel on screen, with Theatre on and off.
- How long the overlay "Loading changes..." covers the early list.
- The cost of C-3 with many large files.
- Raw bytes of both sides, ranges and other encodings for the viewers.
- Every place that today asks "is Live on" or "is the map at the end". The design of `changes-now-stop` has the list for the map script.

## Related defects

- **Commit All probably commits files in conflict.** PLAUSIBLE, not reproduced. It runs `git add --all` and commits (`GitCliRepositoryGitChangesService`), and no check for conflicts was found on that way; only the AI message refuses them (`WorkspaceGitChanges.Ai.cs`). Conflict markers could then be committed. Changes has this today, so it is work of its own. Confirm it with a test before V8 brings the commit box to the map.
- A failed scan was only logged, so "clean" could be wrong. The first delivery corrected it (`docs/architecture/07-git-changes-projection-and-tree.md`, section 2).
