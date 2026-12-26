# 09 - Branch Activity

Branch Activity is the map on the Git Changes page: the commits of the checked-out branches of one context, played as changes to repositories, folders and files, with the files that are not committed yet, and a read-only review of a commit. This document covers what runs in the page and the browser.

Elsewhere: the stored histories are in `03-data-model-and-persistence.md` (section 13A); reading them, the reads of the page and the Worker commands are in `04-runtime-communication-and-concurrency.md` (section 9C), the status scans behind the uncommitted files in section 9 and 9A of the same document; the tree of Git Changes is in `07-git-changes-projection-and-tree.md`.

## Page views

The page has three views: Working Changes, Activity (the map) and the review of a commit. `ChangesPageMode` holds which one is shown and every change of it; `WorkspaceGitChanges.Mode.cs` applies it.

- A context opens on the map. The Activity button in the search box switches between the map and Working Changes. Working Changes then stays for that context until the button is pressed again.
- New edits and new commits never change the view.
- Nothing is shown until the stored choice of the context is read. A link with `?q=` shows Working Changes for that visit and leaves the stored choice.
- The map stays mounted while a commit is reviewed. The body of Working Changes is rendered only while it is shown.
- A dialog that was asked from one view is refused when another view is shown at the time of the answer.

While the map is shown the Activity button has the number of uncommitted files. While Working Changes is shown it has a dot when there are commits that were not seen. Unseen commits are those after the last one seen, per repository; a repository that was never seen counts none.

## Data flow in the browser

```text
BranchActivityBridge (per circuit)  ->  BranchActivityView  ->  activity-host.js
                                                                  reads manifest, paths, chunks, side, tree, pending
                                                                  model -> layout -> scene -> renderer
                                                                  camera, playback, stored state
```

- The bridge tells the page when something of the open context changed. The page tells the host, and the host reads again. The data itself goes from the App to the browser over HTTP, not over the circuit.
- The host asks for at most 4 pieces at a time. A piece of another generation ends the read and it starts again, at most 5 times. A damaged piece ends the load: the new data is dropped and the map says so; a map that was already shown stays.
- `activity-model.js`, `activity-layout.js`, `activity-scene.js`, `activity-camera.js` and `activity-playback.js` touch no page element. `activity-host.js` connects them, the outline and the panel, in one frame loop that draws only when something changed.
- To .NET the host reports single events only, one at a time, and the shown moment at most every 500 ms.
- While the whole view is out of sight nothing is drawn and playback does not go on.
- On a first load the map waits for the histories that are still being read; "Show the map now" begins without them.

## Layout

- Every repository has a round area of its own. A folder is a bubble around its files; a folder that only holds one other folder has no bubble of its own.
- Repositories that depend on each other lie near each other, and those that others build on lie toward the middle. Dependencies are drawn as curves with an arrow, for the repositories that are selected or at the shown commit, or all of them ("Show all dependencies").
- The layout follows from the data and from what is stored of it, so a reload gives the same picture. A new commit is added into free places and nothing moves within its repository. When an area has to grow, its neighbours make way; one that the person moved stays.
- What the person drags stays where it was put (at most 2000; the oldest goes first). A file that no commit has keeps its place when it is committed. A repository keeps at most 400 such entries (a file can need up to three); with more, nothing moves while the page is open and the repository is arranged anew after a reload.
- When a branch was rewritten, its paths keep their places while the page is open. After a reload the repository is arranged anew where it was.
- A repository without commits has an empty area, which holds its first uncommitted files. The panel lists those repositories, and the ones whose name has no room on the map.

"Reset the layout" arranges everything anew: pins, opened folders, kept places and the stored view are gone, and the camera fits the map or follows again. The moment stays.

## Playback and Live

The position is a number of commits. The states are Idle, Playing, Paused and Live.

- At the newest commit the state is Live, unless Pause was pressed there. Only Live moves on with new commits; otherwise the control counts the unseen ones.
- The first visit plays from the start. A visit with reduced motion opens at the newest commit. A stored paused moment opens paused; playback that was left goes on.
- A commit is shown for 420 to 2200 ms by how much it changes, shorter within a group of commits and for a long history; a quiet time of 10 minutes or more gets up to 900 ms. Speeds are 0.5, 1, 2, 4 and 8.
- In Live at most 60 new commits are played one by one. The circles of a commit that changes more than 24 files are at its folders, at most 24 of them.
- With reduced motion new commits are not played: Live and Replay are at the newest commit at once, and there are no circles or rings. Playing from an earlier moment shows each commit for at least 800 ms.
- When the commit of the position is gone, the position is after the last one before it.

The controls under the map are First, Previous commit, Play, Stop, Next commit, Last, Replay, the speed, the Live switch, the scrubber and the text of the position. Stop holds the shown commit; in Live it leaves Live. Live, pressed while Live, stays at the shown commit. Dates are in the time zone of the browser.

## Camera

The camera follows or is free.

- While it follows, it goes to what the shown commit changed and to saved files. A target that is in view and large enough changes nothing; targets that come close together in time, or go back and forth, are framed together.
- It zooms out, pans and zooms in to a far target, with a limit on its speed. A target that it cannot reach in time is shown from further away.
- Pan, zoom, fit and a double click that moves the camera end following. A double click on a file that is already in front opens its review instead. "Follow the changes" resumes at the last target. A single click selects and the camera goes on following at the next commit or save.

## Next and Previous file

The two arrow buttons in the page header, or Alt+Down and Alt+Up, walk from file to file.

- The walk goes through the files of the shown commit in the order of the tree (folders before files, then by name), then to the first file of the next commit that has files, or the last file of the one before. Commits without files are left out.
- After the last file of the newest commit come the uncommitted files, ordered by the time they were last written; those without a time come last, by repository and path. A file that a newer commit has meanwhile is walked at that commit.
- The walk selects the file; the camera goes to it and follows, and the outline and the list of commits show it.
- While the walk goes on, neither a save nor a new commit moves the camera or the outline. Playback is paused if it is not at the newest commit. Playing, seeking or a click elsewhere ends the walk, and the saves that came meanwhile are shown then.

At an end of the way the button is marked as unavailable and keeps the focus.

## Uncommitted files

They are shown only in Live: at the newest commit and not stopped. Stop, a seek or a held scrubber hides them, and Live brings them back. New files also get their places only then. The page reads the list of one repository at a time, when its status changed (limits in `04-runtime-communication-and-concurrency.md`, section 9C).

- A changed file has a light dot at the upper right of its mark, apart from it by a gap. The letter of the last commit stays. From a radius of 14 device pixels the dot has its own letter.
- A file that no commit has gets the next free place of its folder (at most 200 new files per folder; the folder says how many have none). Its ring is dashed when it is added, renamed or copied, and whole when it is only changed.
- A repository or folder mark that stands for such files has the same dot.
- A saved file gets one calm ring at its dot, at most every 2 seconds; many saves at once are rung at their folders. Reduced motion shows no ring.
- A save is a file that is new in the list, or has another kind, staging or write time than in the list before. The first list of a visit, and the first after a time in which the page did not listen (hidden, Worker away, a failed read), ring nothing and do not move the camera.
- A commit is shown as two circles that grow with the mark and are never smaller than a size that can be seen. They wait until the camera has arrived.
- When a file is committed its dot goes and nothing moves. A new file that leaves the list without a commit fades.
- A following camera goes to the files saved in the last 20 seconds, at most every 4 seconds, after the circles of a commit. It does not come so near that one folder fills more than two fifths of the view. A commit leads: its move counts for the 4 seconds, and saves that came meanwhile are framed together afterwards.
- A repository with too many files to list gives the places of its new files back; with an unknown status they stay as they were. Both are named at the repository on the map and in the panel, with the number.

## Outline and panel

The panel on the left switches between Details and Outline; the outline between Files and Commits. It has a splitter and a width that is shared with the review.

The outline has everything that the map has, as a list, for the keyboard and a screen reader; long lists are shown in pages.

While the camera follows, the outline follows too:

- it shows what the shown commit changed, opens the folders on the way as far as there is room, and closes those that it opened when they are no longer needed;
- folders that the person opened or closed are left alone, and nothing moves for 3 seconds after the person used the list;
- saved files are followed after a commit, at most every 4 seconds, and the list of commits scrolls to the shown commit.

A selection made elsewhere is shown in the outline at once, also when the camera does not follow.

The panel shows the commit, the selection or an overview. A merge lists the commits that it brought in, and they can be reviewed. A selected file shows its symbols from an existing CodeGraph index; they are not read while playback runs (see section 9C of `04-runtime-communication-and-concurrency.md`).

## Search

The search box of the page filters the map. It searches repositories, paths, commits and authors.

- Matches are ringed on the map. The outline shows only the matches and the way to them, and the list of commits only the matching commits. What the person opens or closes while searching is kept apart.
- Enter and Shift+Enter go to the next and the previous result. With text in the box the first Escape clears it, and clearing puts back the view, selection and position from before the search.
- At most 100 results are offered.

## Dimming, letters and colors

While the camera follows, the shown commit is lit: the other files of a repository that has something lit are weaker (0.7) and other repositories weaker again (0.55). These stay at full strength: the lit files, search matches, uncommitted files, what the pointer is on, the selection with everything in it, and the repositories that have a dependency with the selected one.

Files are a ring with a letter, folders are filled. Letters are those of the Changes tree (A, M, D, R, C, T), with `=` for a file that is the same again and `x` for one that was added and removed; `!` marks a conflict in the dot of an uncommitted file. Added is green, modified and copied amber, deleted red, renamed blue, the others gray. Letters are drawn from a radius of 8 device pixels.

## Review of a commit

"Review" (Enter), or a double click on a file, opens the commit in the layout of Git Changes: a tree, a diff and the markdown preview. It is read only: it uses `IHistoricalChangesReadService` and `IUncommittedChangesReadService` only, and no member of them changes a repository (`HistoricalChangesIsolationConventionTests`).

- The top line switches between "This commit" and "Branch to here", says the number of files and has "Back". The second choice is off when the commit was never the state of the Workspace.
- Warnings say that a commit is no longer on the branch, that a shallow clone lacks the parent, that a repository cannot be read, that a history is incomplete or that merged changes are included.
- Diagrams of a markdown preview from history are drawn in a frame that can load nothing and are shown as images (`wwwroot/js/diagram-frame.js`).
- A double click on a file with uncommitted changes in Live opens those changes. What is shown then never changes by itself: a line says that the file changed, was committed or renamed, or has no uncommitted changes any more, with a button to show the new state.
- Escape goes back, also while the keyboard is in the text of the diff. It does nothing while a dialog, a menu or an overlay is open; what the diff has open takes it first (find box, selection, menu, hover, see `07-git-changes-projection-and-tree.md`). In the search box with text the first Escape clears it, and with an empty box it goes back. While the tree is hidden, the first Escape shows it.
- A file that the search hides stays open and is remembered; Next and Previous go on from its place in the order of all files to the nearest shown file, and it stays open when there is none in that direction. The order of all files is kept and made anew when the files are read again (another comparison, "Refresh"); a search changes only which of them are shown. After "Refresh" both sides of the diff keep their place.

## Keys

With the focus on the map or the page, and no dialog, menu or overlay over it:

```text
arrows       pan              [  ]        previous, next commit
+  -         zoom             Home  End   first, last commit
0            whole map        f           follow the changes
Space        play, stop       l           go live
Enter        review           /           search box
Escape       cancel a drag    Alt+Down, Alt+Up   next, previous file
```

## What is kept where

In the circuit, per Workspace and context (`WorkspaceGitChangesSelectionMemory`, at most 50 contexts, gone with a reload): the selected file of Working Changes, the text of both searches, and the review that was left (moment, comparison, file, closed folders). Coming back to the page opens that review again.

In the browser, under `graymoon.activity.v1.{workspaceId}.{contextId}` with an index (`activity-state.js`): the chosen view, the moment, Live and playing, following, speed, comparison, camera, panel choices, opened folders, the selection, the layout with its pins, and the last seen commit of each repository. A state is at most 262,144 characters, for at most 30 contexts. Expansions, pins, places and last seen commits are each at most 2000; a repository has at most 200 earlier pins and 400 kept places. A state that is too large drops, in this order: expansions; the basis of repositories, one at a time (such a repository is arranged anew at its place); pins of folders and files; pins of repositories; places; last seen commits. Two tabs are merged setting by setting. Lists of uncommitted files are not stored.

The other browser keys of the page are listed in `03-data-model-and-persistence.md`.

## Renderer and benchmark

`activity-renderer.js` draws with WebGL 2 and no library, in instanced draw calls. It prepares text over several frames and builds itself again after a lost context. When the map cannot be drawn, the outline and the details go on, with "Try again". A slow machine gets fewer details.

`dev/activity-benchmark` measures the drawing; its `README.md` says how to run it. `node run.mjs --out <folder>` measures the renderer on a generated graph in a visible Edge window. WebGL 2 was chosen over two other techniques measured with it on 2026-12-25: Canvas 2D missed the limits of the large map L, and Cytoscape missed those of both M and L. `node live.mjs --out <folder>` runs the map of the App with all its modules against a server that answers its reads, without .NET, SignalR or the Worker: following and free camera over 10 repositories that change twice a second, and the pointer. It measures the time of pictures, that nothing is drawn after the last change, and the growth of the heap. `ActivityBenchmarkSceneTests` holds the stand-in scene of the benchmark equal to `activity-scene.js`.

Measured on 2026-12-26 (GrayMoon `064eb8b9`, WebGL 2, Edge, 3840x2160 at 29 Hz, Intel UHD):

```text
map  p95 of a picture            longest frame     heap growth (under 5%)
M    up to 18.5 ms (limit 25)    35.3 ms           2.8-3.4%
L    up to 18.9 ms (limit 33)    35.0 ms (lim 100) 1.5-1.6%
```

While idle no frame was drawn. An empty page takes 18.4 ms on this screen, so the times show that the map keeps up with this screen, not how fast it could be. WebView2, a 60 Hz screen and VDI were not measured.

While following, memory stayed level in runs of up to 150 cycles. Two lists of the drawing double once when more than 8,192 circles are shown (about 0.46 MB together) and stay at that size.

## Known limits

- The search does not find the commits that a merge brought in.
- After a `git fetch` in a terminal that moves the parent branch, the map learns of it with the next commit, GrayMoon operation, Refresh or opening of the page.
- A branch with more than 64 MB of history data is read again by Git for every page of the answer.
- While playback runs the outline moves at most every 500 ms, so commits that are shown for less are left out, at every speed (a commit in a group is shown for as little as 70 to 230 ms at 1x). Circles last about a second, so those of commits that follow sooner overlap; when several commits come in one frame only the last one has circles.
- After a reload a rewritten repository is arranged anew. Pinned areas can cover each other; the panel says so.
- The cards of the message corner can cover a part of the map; the camera does not make room for them.
- The links of a diagram in a historical preview cannot be clicked and its text cannot be selected, because it is an image. The source view has the text.
- The browser stores paths, commit ids and times of private repositories per browser profile, not per GrayMoon user. They stay after a Workspace is removed until 30 newer contexts push them out.
- Two tabs that save at the same moment can lose a change. Ids start again with a new database, so an old state can then apply to another Workspace; what does not fit it is treated as gone.
- The place in a diff and whether the tree of a review was hidden are not remembered.
- The Features menu does not close on Escape.
- In the inline view of a diff, "Refresh" inside a long block of removed lines jumps to the top.
