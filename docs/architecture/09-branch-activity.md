# 09 - Branch Activity

Branch Activity is the map on the Git Changes page: the commits of the checked-out branches of one context, played as changes to repositories, folders and files, with the files that are not committed yet, beside the files of the stop that the timeline is at. This document covers what runs in the page and the browser.

Elsewhere: the stored histories are in `03-data-model-and-persistence.md` (section 13A); reading them, the reads of the page and the Worker commands are in `04-runtime-communication-and-concurrency.md` (section 9C), the status scans behind the uncommitted files in section 9 and 9A of the same document; the rows of the tree of Git Changes are in `07-git-changes-projection-and-tree.md`.

## The page

The page is one view without modes. The panel with the files is at the left, the map or the file viewer at the right, and the timeline with its controls below both. Nothing of it is mounted again when another part changes. `ChangesPageState` holds the stop, the open file, what the right side shows, whether the panel is shown, and the full page; each change gives a new value.

- **The stop** is what the map reports (`OnStopChanged`): Now, a commit, or on the way. Without a map or a history it is Now, and the timeline stays visible and is disabled with the reason as its title.
- **At Now** the panel has the commit box and the uncommitted files with Stage, Unstage and Undo. It has no "Details": what that shows of a file or of the branch is there at each commit, one step back.
- **At a commit** it has the commit with its short id, its author and its date, "This commit" or "Branch to here", Files or Commits, "Details", and the files of the commit without actions. The commit box stays in the page and is hidden, so the message stays.
- **At the start of the branch**, before the first commit, the panel says so and has no files. A file that is opened there is shown as its repository began the branch (`StartViewerSource`).
- **While commits are played** the map is shown: an open file goes when the playback starts. A file that is opened meanwhile keeps its text and says of which stop it is.
- **One dispatcher turn:** the stop, the list, the marked row, the selection of several rows and the open questions change together in `OnStopChanged`, without an await between. A render in between would offer an action of Now on a row of a commit.
- The answer to a report of the map does not wait for the files of a commit: the script sends the next report only after it, so a repository that takes long would hold up the timeline.
- **The guard:** `StartMutation` is asked before each Stage, Unstage, Undo and Commit, with the repositories of the click. It refuses when the stop is not Now, the files of the shown context are not known, a job of the page runs, the context is paused, or the Worker is away. The job asks again when it starts, except that of a commit: one that waits for its message is made also when the person went to a commit meanwhile, in the context and the repositories of the click. The list offers the actions only while the guard would allow them (`Actions`).
- **The right side** shows the map or the viewer (`ChangesViewer`, see `07-git-changes-projection-and-tree.md`). Below the viewer the map stays as it is: covered and `inert`. The messages of the map have a row of their own above both, beside the view buttons. The view buttons (`ChangesViewButtons`) stand at the same place over both: side panel, full page, Theatre, and in the corner Map or File (which leads back to the file that was open last). On the full page Previous change and Next change stand before them. Over the map they are buttons; in the bar of the viewer they are plain icons like those of the zoom. They have no look of their own for "on": the title says what the next press does.
- The page opens with what the browser kept of the context. A link with `?q=` goes to Now and searches there.

### The files of the panel

Uncommitted files and the files of a commit are rows of the same tree (`GitChangesTree`), which gets them from an `IChangeListSource`: `WorkingList` at Now and `CommitListSource` at a commit. Folder names are dimmer than file names; a selected folder has the normal text color.

- A click on a row selects the file and its mark on the map. The icon of a file opens it in the viewer, and the icon of the open file leads to its place on the map: a file without a place there leads to the nearest folder above it that has one, else to its repository, and at a commit the details say why.
- At another stop the map takes the place of the open file (`LeaveFileOfOtherStop`), also when Play leaves it. A commit that arrives at Now changes nothing. The file stays open when the same walk that changed the stop opened it (Previous and Next change, "Show the commit"), and when only the comparison of the commit changes. File then opens the file that was open last, as the new stop has it.
- The rows of the stop before stay until the new ones are there, and cannot be pressed (`inert`).
- `ChangesCommitStop` keeps the search and the closed folders from commit to commit. Every repository has its row from the start, in the final order, with its state: being read, not read with "Try again", or its files.
- The files of a commit, and of the branch up to it, come from the stored history (`RepositoryTimeline.FilesOfCommit` and `FilesUpTo`, and the database for a commit that a merge brought in). No list needs the Worker or a git process, so it is there in the time that the playback gives a commit. Repositories whose files are there together change the list once (`CommitChangesReader`). The list follows the history: a file that a commit renamed stays "renamed", also when it was rewritten later. `git diff` between the two ends would call that a deleted and a new file.
- While commits are played, the list goes with them. What is shown stays until the files of a later commit are ready, and then changes at once, at the place where the person scrolled it. Commits that come faster are left out (`ChangesCommitStop`). A file that is opened then is the one of the list: the playback goes back to its commit and rests there. An open file is not followed: the map takes its place.
- Files that come later move nothing that is in view: what comes above is added together with the scroll position in one render (`Arrivals`, `data-scroll-shift`, `virtual-scroll.js`). When files go, a row in view that is still there stays, or else the nearest row before it, and the list never stands behind its own end.
- Strips say that a commit is no longer on the branch, that a shallow clone lacks the parent, that a repository cannot be read or that a history is incomplete.
- A row of a file, folder or repository and a section has a copy button, also at a commit. It comes when the pointer is in the right part of the row or rests on the row for a second. It copies the paths of all files in the row.
- A commit is read only: the page uses `IHistoricalChangesReadService` for it, and no member of that changes a repository (`HistoricalChangesIsolationConventionTests`).

### Next and previous

In the viewer they go to the next change, then to the next file of the list, and after the last file to the next stop that has files. At Now there is no next stop: after the last file comes the first one again, and a file that is alone goes round in itself. Previous at the first file of Now goes to the newest commit, and without commits to the last file. When the next stop or its files are not there after 10 s, the walk ends and a message says which of the two it was. An open file that the search hides keeps its place in the order of all files, and the walk goes on from there. With the map at the right they select the next file on the map, and without a map the next one of the list.

## Data flow in the browser

```text
BranchActivityBridge (per circuit)  ->  BranchActivityView  ->  activity-host.js
                                                                  reads manifest, paths, chunks, side, pending
                                                                  model -> layout -> moment -> scene -> renderer
                                                                  camera, playback, stored state
```

- The bridge tells the page when something of the open context changed. The page tells the host, and the host reads again. The data itself goes from the App to the browser over HTTP, not over the circuit.
- The host asks for at most 4 pieces at a time. A piece of another generation ends the read and it starts again, at most 5 times. A damaged piece ends the load: the new data is dropped and the map says so; a map that was already shown stays.
- `activity-model.js`, `activity-layout.js`, `activity-moment.js`, `activity-scene.js`, `activity-camera.js`, `activity-playback.js`, `activity-sound.js`, `activity-fade.js` and `activity-sky.js` touch no page element. `activity-host.js` connects them, the list and the panel, in one frame loop that draws only when something changed.
- To .NET the host reports single events only, one at a time, and the shown moment at most every 500 ms.
- While the whole view is out of sight nothing is drawn and playback does not go on.
- The timeline is not in the view: the page renders it below the map (`changes-playback`), from the state that the view raises (`OnTimelineChanged`), with new elements for each map. The view starts a map when the page has the timeline of that map, and gives the host its element and the one of the panel (`ChangesPanel`). The keys of the map work from all three.
- `setCovered` of the host is for something that lies over the map only: the map is not drawn, its camera stands still (in the theatre mode, where its space is seen below the panel, a new size, place or look of the space gives one still picture, without a fade or a circle on its way), no pointer and no key but those of the timeline reaches it, and no commit counts as seen. Loading, playback, reports and the timeline go on. The view calls it when its parameter `IsCovered` changes. A new map gets the state when it is mounted. One that begins covered draws one still picture in the theatre mode when it has its data, so that the panel looks the same after a reload, and nothing without that mode.
- The view is the map alone. The page has the panel beside it and gives its element (`PanelElement`); a map starts when there is one. The element around both has the space and the splitter (`data-activity="space"` and `"handle"`). The page gets what the panel needs with `OnPanelChanged` (`BranchActivityPanelState`).
- Every report names the shown moment (`report.stop`): whether it is Now, whether it arrived, whether it plays, and the commit with the choice "This commit" or "Branch to here". The list and the viewer of the page are about that stop. `OnStopChanged` is raised once for each change of it. When a map ends it is raised too, if the stop without a map is another one: Now when there is no timeline, else the remembered one.
- The map opens a file with `OnOpenFile`: Enter on the selected file, a double click on a file that is already in front, and the command `openFile`. It gives the repository and the path, which is that of the file at the shown commit; at Now it is the one in the list of uncommitted files, where a renamed file has its new path. The stop stays, and a playback that goes waits there. What the file changed is for the viewer to say, also when that is nothing.
- `showSideCommit` makes a commit that the shown merge brought in the commit of the stop, without a step and a generation, so the page lists its files. The map stays at the merge. The same commit again, and every movement of the playback, leads back to the merge.
- `BranchActivityTimeline` shows `Corner` at its right end in the place of "New commits appear here", also with Live off. Without a history it says why (`Reason` of its state).
- On a first load the map waits for the histories that are being read, says "Loading commits...", and opens by itself when each repository has an answer. Any answer counts, for the bar too: read, failed, a merge in progress, no checkout, and not read because the Worker is away or the monitoring is paused. The host reads the manifest again after each batch of events. The bar is the share of the repositories, and the text has no numbers: a history comes as a whole, so a count would stand still at 0 until the first one is there. The bar does not go back while the page waits. The bar for loading and arranging, gray too, takes its place. While nobody reads, there is a text and no bar. The bridge reports each of them as a change of the history, also when no commit came with it.
- Two cases have no answer in the row of the history. When the database took neither a history nor its failure, the row still says that it is read; `BranchHistoryHydrator` knows better (`HasUnstoredRead`), and the manifest and the bridge say "Failed" with the reason until the next read. A repository that joins while Activity is shown has no row; the bridge asks for its history at once. When the check of the histories itself fails, the page says so with "Try again", and the waiting map says "Not read yet". "Refresh" then does that check again, not only a read: only a check marks the context as viewed, and a history that nobody viewed for the retention time is deleted after a start of the App. When checks run together, the one that began last counts.

## Layout

- The map has the files that a commit of the branch or an uncommitted change touches, and the folders above them. Also one that is the same again or came and went is there. Nothing shows the other files of a repository.
- Every repository has a round area of its own. A folder is a bubble around its files; a folder that only holds one other folder has no bubble of its own.
- Repositories that depend on each other lie near each other, and those that others build on lie toward the middle. Dependencies are drawn as curves with an arrow, for the repositories that are selected or at the shown commit, or all of them ("Show all dependencies"). Those of the selection are gold, those of the shown commit blue and all others gray; a line that is several of these has the first of these colors, and where lines cross, it lies with its head over the others in that order. A line begins and its head ends at the edge of the drawn circles. Where the gap between two circles is shorter than 12 pixels, it begins in the first one, only as far in as it needs to be that long.
- The layout follows from the data and from what is stored of it, so a reload gives the same picture. A new commit is added into free places and nothing moves within its repository. When an area has to grow, its neighbours make way; one that the person moved stays. A commit makes no circle smaller, only files that are gone do.
- The circle of a repository has the size that its files on the map need, larger and smaller, without a reload. That is its size at Now and on the way to Now in Live, and the one that is stored; an earlier moment has its own (below). It grows at once. It gets smaller when no new file came for 10 s, and at the latest a minute after there was something to spare (`tighten` in `activity-layout.js`): an agent that writes and deletes files all the time would else make the circle go in and out, and with it everything around it. A folder gets smaller only when 60% of its places are enough, so a few files less change nothing. The files of such a folder that no commit has get places as if they were new then, further in, and so can those of new folders that stood behind it; a file of a commit and its folder keep their places. An empty new folder goes at the same time. The neighbours stay where they are when a circle gets smaller: nothing moves without a reason, and when it grows again they do not have to go aside a second time.
- At an earlier moment the circles have the size for the files that the branch touched up to there (`activity-moment.js`, a layer between the layout and the scene). The layout itself is not changed by a moment, and neither is what is stored.
  - In a repository everything stays where the layout has it. A folder without a touched file is not there, each other one is as large as its outermost touched file needs, and the circle of the repository is the smallest one around its folders. Without a touched file it is the smallest circle there is, with the name. The files keep their places, so a circle is larger than their number alone would need: with a quarter of the files it has about three quarters of its width.
  - Between the repositories there is one scale for the whole map: the smallest one at which no two circles are nearer to each other than the two nearest ones of the layout. Nobody changes sides, and going forward each circle only goes outwards. The middle of the scale is that of the map, or that of the circles that the person dragged: these stay, and the others keep away from them.
  - Both follow from the moment alone, so the same moment gives the same places on every way, also after a reload. What is selected or found is drawn also before something touched it, so its folder is there, and the circle has room for it.
  - At Now, and while commits that arrived in Live are played, the places are those of the layout: a new commit takes nothing away first.
  - A step moves the circles with `glideSizes` in `activity-scene.js`. It does less than `glide`, because a step can be shown for 30 ms only. A circle that would go less than a quarter of a pixel is there at once. New names wait until the circles rest, or for 2 s while one step follows the other. For a held or selected file the camera shows the same part of the map at every moment, so it stands still while the folder grows around it. When several commits are shown with one camera movement and what they changed goes out of the picture, the camera goes after it, but never nearer (`keep` in `activity-camera.js`).
  - While something is dragged nothing else moves. A repository that is let go at an earlier moment gets the place in the layout at which the others are around it as they were drawn. When others were dragged before, these stay, and it is where the hand left it.
- A change of the places is a movement of 600 ms (`glide` in `activity-scene.js`), from what is on the screen, also in the middle of another one. Names, arrows, rings and clicks are about the circles as they are drawn. Two circles that would cover each other on the way get smaller for that time, as much as it takes. A new folder grows at its place, and its files are there when its edge has come by. In a repository with very many folders that change their places at once (more than 200 000 pairs to compare) these are there at once, inside a circle that moves. Dots of files that change their places can pass over each other. With reduced motion, and while nobody sees the map, everything is there at once. The minimap shows the end of the way from the start.
- The camera goes with the held file on that way. Without Follow it goes with the selected file, folder or repository when the middle of that is in the picture and nothing covers it, neither the panel nor the buttons, the minimap or the author. Else it goes with the repository under the middle of the picture (`carry` in `activity-camera.js`), so what the person looks at stands still and the others make way.
- What the person drags stays where it was put (at most 2000; the oldest goes first). A file that no commit has keeps its place when it is committed. Up to 400 such entries of a repository are stored (a file can need up to three), and the layout is made again from them. With more, the arrangement itself is stored in their place (`wholeOf` in `activity-layout.js`): the bubbles, the circles, the places of the files of commits, and those of the first 400 uncommitted files by path. The others get the free places in the order of their paths, so with an unchanged list all are where they were. Until that list is here, no circle of this repository gets smaller. When files without a stored place changed while the page was closed, some of these can be at other places; a file of a commit never is. What is stored for one Workspace or Feature has 256 KB. When that is not enough, whole arrangements go first, before the folders of the list: of the repositories that nobody looked at, then of the one looked at longest ago (`fit` in `activity-state.js`). Looked at is the repository in the middle of the picture, or else the selected one. Such a repository keeps its place and is arranged anew there after a reload, and the details say of how many that is so.
- When a branch was rewritten, its paths keep their places while the page is open. After a reload the repository is arranged anew where it was.
- A repository without commits has an empty area, which holds its first uncommitted files. The panel lists those repositories, and the ones whose name has no room on the map.

"Reset the layout" arranges everything anew: pins, kept places and the stored view are gone, and the camera fits the map or follows again. The moment stays.

## Playback and Live

The timeline has a stop at the start, one for each commit, and after the newest commit one more: **Now**, where the map shows what is not committed. At the newest commit it does not. The position is a number of commits, and Now has the same one as the newest commit. Two facts stand beside it in `activity-playback.js`: `isNow`, and `live`, the choice of the person for Live.

| State | `isNow` | What it is |
|---|---|---|
| Idle | true | A branch without commits. Now is its one stop, and `live` is a choice there too |
| Playing | true | A first story, on the way to Now |
| Playing | false | A replay. Its last step leads to Now |
| Paused | false | Stopped at a commit, also at the newest one |
| Paused | true | Now with Live off |
| Live | true | Now with Live on, or on the way there while new commits are played |

- `arrived` is true at Now, when nothing is on the way there and the scrubber is not held over a commit. Then the map shows the uncommitted files. A story arrives when its last commit had its time.
- Live has an effect at Now and on the way there only. With Live on, new commits and saves move the map. With Live off they are there at once, without motion, ring, sound or a move of the camera, and the Live button counts the commits. At a commit new commits are only counted.
- A step, a seek, the walk from file to file, an open file, a click on a search result or a file that the list sends does not change `live`. `toNow` goes to Now and `stopAt` to a commit, and both keep it. Only Space at Now, `L` and the Live button change it. The end of a search brings back the stop from before it with the `live` of that time, also when the person changed it during the search. When that commit is gone, the map is at Now, as after a reload. At Now `setLive` changes the state together with the choice, so the two never differ. Switched off on the way to new commits, the map is at Now at once.
- End, the button Now, the end of a search and an uncommitted file that the list sends go to Now at once. Only `L` and the Live button play the commits that were counted meanwhile.
- While the scrubber is held, its text is that of the place where it is held: "Now" at the last stop, also when the drag began at a commit. Without an open map (it failed, or has nothing to show) the Live button cannot be pressed. A branch without commits has an open map.
- The first visit plays from the start. A visit with reduced motion opens at Now. A stored stop opens as it was; playback that was left goes on. Now opens without a message, also when the commits of the stored state are gone.
- The camera that follows goes to the newest commit when the person steps back from Now to it, and once when the person goes to Now from another commit.
- At 1x, the lowest speed and the default, a commit is shown for 840 to 4400 ms by how much it changes, shorter within a group of commits and for a long history; a quiet time of 10 minutes or more gets up to 1800 ms. Speeds are 1, 2, 4 and 8.
- In Live at most 60 new commits are played one by one. The circles of a commit that changes more than 24 files are at its folders, at most 24 of them.
- With reduced motion new commits are not played: Live is at Now at once, and there are no circles or rings. Replay and playing from an earlier moment show each commit for at least 1600 ms at 1x, so 800 ms at 2x.
- When the commit of the position is gone, the position is after the last one before it.

The controls under the map are First commit, Previous commit, Play, Replay, Next commit, Now, the speed, the Live switch (an icon, blue while it is on), the scrubber and the text of the position. The scrubber has one value more than there are commits, for Now, and the marks behind it end before that value, so each is below the position of its commit. At Now the text is "Now" alone, also for a screen reader; on the way there and at the newest commit it is the commit. The subject of the commit is at the right end of that text. "New commits appear here" is there at Now with Live on. Live, pressed while it is on, switches it off and the map stays at Now. Switched on, it also switches Follow on (see Live and the camera). Next commit and Now are unavailable only at Now. Without commits only the Live switch can be used. Dates are in the time zone of the browser.

Play and Pause are one button. It is Pause only while a story plays. At Now and on the way to new commits it is a gray Play that does nothing, and its title names the Live button. At the newest commit it goes to Now. What a press does is chosen when the button is drawn and not at the press, so it does what the person read, also when the state changed a moment before. Space switches Live off and on at Now, when no control has the focus.

## Camera

The camera follows or is free.

- While it follows, it goes to what the shown commit changed and to saved files. A target that is in view and large enough changes nothing; targets that come close together in time, or go back and forth, are framed together.
- It zooms out, pans and zooms in to a far target, with a limit on its speed. A target that it cannot reach in time is shown from further away.
- Pan, zoom, fit and a double click that moves the camera end following. A double click on a file that is already in front opens it in the page instead. "Follow the changes" resumes at the last target, and in Live at what is live. A single click on a file holds it, without a movement ("The held file").

### The held file

A selected file is the held file: Follow goes on, and the camera and the list stay at it (`hold` in the host). Each way to select a file does this: a row, the keyboard, a search result, the map, a file from Changes and the walk from file to file.

- With Live on, saves and commits light up on the map and do not move the camera. They are kept until the file is let go, however long that takes (`saves` and `missed`). What was saved before the file was selected is not gone to any more.
- The file is let go, and Follow stays on, by: no selection, a folder or repository, a file without a place, Live switched on, Play, a step, Now, a chosen commit, the start of a drag of the timeline (also when Escape cancels it), and a file that has no mark any more. Without a selection or a mark, and with Live on, the camera then goes to what came meanwhile: saves, and commits that arrived. When nothing came it stays where it is until the next target, also when the map gets larger. Only when nothing of the map is left in view does a camera that follows show the whole map (`leaveEmptyPlace`): the held file is gone with all around it, what was saved is gone, or the stored view is from before that. It waits for the lists that can still come, for a move to saved files and for the end of the playback. A view that the person moved by hand stays. At Now every button and key that lets the file go and changes nothing else does what Follow does there: the camera goes to all that is not committed, or stays, and never goes to the newest commit. At a commit or at the start it goes back to what is shown.
- A movement by hand, a drag of a mark and the Follow button switch Follow off, and that lets the file go too. It stays selected. Follow, switched on again, follows the changes.
- Live switched off keeps the hold. A commit of the file, and a change that is undone while a commit has the file, keep it as well. A replay goes on, and the camera stays at the file.
- A camera that is at the held file goes with it when the file gets another place. After a click on the map, a second click on a row or the whole map the camera is not at the file, and a new layout shows the whole map.
- On the way to Now a click on a file that has no place yet goes to Now at once, with Live as it is, and then to the file. When its list is not here yet, the answer waits for it.
- The end of a search brings back the view with the hold that was there before. A reload does the same. A new file has no place until its list is here, so the hold waits for that list and for Now.
- The title of the button is then "Following the selected file (F)". Its name and its state stay those of Follow.

## Next and Previous file

The two arrow buttons in the page header, or Alt+Down and Alt+Up, walk from file to file.

- The walk goes through the files of the shown commit in the order of the tree (folders before files, then by name), then to the first file of the next commit that has files, or the last file of the one before. Commits without files are left out.
- After the last file of the newest commit come the uncommitted files, at Now, ordered by the time they were last written; those without a time come last, by repository and path. A file that a newer commit has meanwhile is walked at that commit.
- At Now with uncommitted files the walk begins in their list: at the selected one, also when the newest commit has that file too, else at the start of the list. So Next goes to the first of them and Previous to the last file of the newest commit. With a selected file that only the newest commit has, it begins at that file. A walk that comes to Now from the newest commit goes through the whole list from its start, whatever is selected. At Now without uncommitted files there is no next file, and Previous goes to the last file of the newest commit.
- The walk selects the file; the camera goes to it and follows, and the list of files and the list of commits show it.
- The walk holds each file that it comes to, so neither a save nor a new commit moves the camera or the list. The timeline stops at the commit of the file, or at Now for an uncommitted file, and Live stays as it is. Playing, seeking or a selection in another way ends the walk. The saves that came meanwhile are shown when no file is held any more.

At an end of the way the button is marked as unavailable and keeps the focus.

## Uncommitted files

They are shown at Now only, with Live on and with Live off. At every commit, on the way to Now and with the scrubber held over a commit the map does not show them. New files also get their places only then. The page reads the list of one repository at a time, when its status changed (limits in `04-runtime-communication-and-concurrency.md`, section 9C).

- With at least one uncommitted file, only these files stand out, each as one mark with the letter and color of its uncommitted change (`looksOf` in `activity-scene.js`). What the commits did to it is not shown on it. Everything else is dark (see Live and the camera), also a file that was committed a moment ago. Without any, Now shows the state of the branch. Now is no commit, so nothing there has a mark of the newest one: no author, no blue circle, area or dependencies, and no current row in the lists (`markShown` in the host, with `arrived`). All of it is there at the commit, in a replay, and on the way to Now while a commit is played.
- An earlier commit is shown as that commit, without anything that is not committed.
- A file that no commit has gets the next free place of its folder. There is no limit for a folder: a list has at most 1500 files of a repository (`GitChangePaths.MostListed`). Its ring is dashed when it is added, renamed or copied, and whole when it is only changed.
- A folder with such files, and a mark that stands for them, has the color that most of them have.
- With Live on, a saved file gets one ring around its mark, in the light color of a selection; a commit has two in the color of its kind. It grows by at least 22 pixels in 900 ms and begins when the camera is there. A file rings at most every 2 seconds: a save inside them rings once when they are over. More than 24 files of one repository in one list ring at their folders, at most 24 of them; at most 96 rings run at a time. New data, such as a commit in another repository, keeps the rings that wait: they begin when that commit was shown. Reduced motion shows no ring.
- A save is a file that is new in the list, or has another kind or write time than in the list before. Staging alone writes nothing and has no ring. A file whose changes were thrown away has one ring where it is or was, and the camera does not go there: it left the list while the checkout stayed at the same commit. The first list of a visit, and the first after a time in which the page did not listen (hidden, Worker away, a failed read), ring nothing and do not move the camera.
- A commit is shown as two circles that grow with the mark and are never smaller than a size that can be seen. They wait until the camera has arrived.
- When a file is committed it has the look of the branch again and nothing moves. A new file that leaves the list without a commit fades.
- A following camera goes to the files saved in the last 20 seconds, at most every 4 seconds, after the circles of a commit. It does not come so near that one folder fills more than two fifths of the view. A commit leads: its move counts for the 4 seconds, and saves that came meanwhile are framed together afterwards.
- A repository with too many files to list gives the places of its new files back; with an unknown status they stay as they were. Both are named at the repository on the map and in the panel, with the number.

## Panel and list of commits

What the panel has at each stop is in "The page". Its splitter gives it a width that is shared with the tree of Documents: a drag in one of them gives both the width that is then shown (`data-width-of="activity"` in `git-changes-splitter.js`, stored in the browser per Workspace), so nothing jumps from one page to the other. The default width (22rem) and the least width (20rem) are written once, in `.git-changes-splitter__left` (`git-changes.css`). In theatre mode the map goes on below the panel, and the line of the splitter and the scrollbar of the panel show only while the panel is used: see "Theatre".

While the timeline is at Now or on the way there (`isNow` in the report; `hasUncommitted` is about the map, which shows the files when it arrived), the list has the uncommitted files, and never those of commits.

- A click on a file selects its mark on the map and goes to it (below). A file that has no place there (the history of its repository is not read yet, or cannot be read) is selected in the tree, and the map goes to the nearest folder above it that has a place, else to its repository. At a commit the details name the file and the reason (`Selection.Missing`). When the file gets its place while that is still selected, it is selected itself.
- A file that is selected on the map is selected in the tree: closed folders above it are opened, and the tree scrolls to it once. Nothing else scrolls the tree, also not a save.
- The last known files of a repository with an unknown status stay in the tree; on the map they do not stand out.

A click on a file selects it and goes to it, at Now and at a commit. A second click on the same row shows the whole map with the selection kept, and a third goes to it again. This holds for a click and for the keyboard, also while the camera follows. After a pan, a zoom, a fit, a move by the playback or a drag that gives the mark another place, the click goes to the row again. A click on a file holds it ("The held file"). With a folder or a repository a camera that follows goes on following at the next commit or save.

The panel does not wait for the map. `host.remembered` gives the page what the browser keeps of the context: Now, the selection, and whether the list of a commit has its commits in place of its files (`BranchActivityRemembered`). The page reads it again for each map it opens, and mounts the view after that. Until the map is open the panel shows this; then it shows what the map reports. When there is no map (its script, the history or its data failed) the stop is Now and the panel has the uncommitted files, whatever was remembered. That is not kept.

- At Now the list is there as soon as the page has the files, also while the map loads or waits. At an earlier stop it is not shown first and removed then. When the histories cannot be opened, the script cannot start or the history does not load, the timeline is disabled, and the list is shown wherever the map was left; the record stays as it is.
- Folders, pages, search, copy and the icon need no map. A pressed row is marked at once. Without a map the page keeps it in `FileToShow`; the map selects and holds it when it opens, before what was remembered. Why a file has no place is said only when a map is open.
- "Files" or "Commits" that was chosen early stays, and the map keeps it when it starts. What needs the map says that it loads, or why there is none.
- When the histories cannot be opened, no script starts. The view says it in the place of the map, with "Try again" (`IsHistoryFailed`).

`BranchActivityNowText` has the words for what is known of the uncommitted files. The header, the corner of the full page and the panel use the same object, which the page makes from what the bridge and the page know. The page and the bridge hear of a commit one after the other. When the page has no file any more and the bridge still counts some, nothing is said and the header shows no zero, until the next answer of the bridge. When that one counts files that the page does not have, their number is said. While the page reads, "No changes" stays only as long as the bridge says that it is so; a failure, a pause or an absent Worker is always said first. A repository that needs repair or is being removed has files that Changes does not list (`IsNotListed`); it is named, and they are not called "not shown yet". A repository without a checkout keeps the files of its last read (`BranchActivityRepositoryStatus.HasOldFiles`), and a line names it. When Branch Activity cannot be opened the page closes the bridge and forgets what it told: a bridge that listens only to a part would not correct it. Of an error the first line is said, 160 characters at most, and the tooltip has all of it.

The header shows a zero only when it is a fact, and else how many repositories are not known.

At a commit the header has the numbers of that commit for what is compared: in how many repositories something changed, and the files by kind (`GitChangesCommitNumbers`). Lines are not counted there. Nothing is shown while repositories are read, also when one is read again, because numbers of some of them would look like those of the whole commit. When some could not be read, "1 not known" stands in their place, and its tooltip says how many could not be read; the list names them.

Above the list, `BranchActivityNowState` says at Now what is known when there is no file. "Nothing to commit" needs proof (`BranchActivityStatus.IsClean`) and is one quiet line without a button, in the middle of the panel on the moon of the pages that a Workspace does not have (`gm-moon--panel` in `messages.css`). In theatre mode it is a full crescent among the stars with a soft light from one side, and does not move. Previous commit in the playback bar goes to the newest commit. Without a checkout the panel says that. Else it says that it is not known what is uncommitted, and why: monitoring is paused, the Worker is not connected, a read failed, there was no read since the last interruption, or Branch Activity could not be opened, with "Try again". Beside files one line names the repositories that are not known. Three names at most are written, then the number of the others.

A search at Now that finds no uncommitted file says "No uncommitted file matches" in the list of files, and below that what the map found in the commits. When the map found nothing too, it says "No file matches".

The list of commits ("Commits" in the head of a commit) is not changed by uncommitted files. It is one list, without pages (`BranchActivityOutline`):

- only the rows in view and up to 40 before and after them are in the page; `virtual-scroll.js` says what is in view, and empty places above and below keep the scrollbar as long as the whole list;
- when rows come or go above, what the person sees stays at its place;
- a far goal is a number at the list (`data-scroll-to`), so the browser scrolls before it draws the rows of that render, and no empty list is seen;
- while the camera follows it scrolls to the shown commit, but not for 3 seconds after the person used the list.

"Details", a button in the head at a commit that looks pressed while it is on, shows the commit, the selection or an overview in place of the list. The icon of a file in it opens that file in the viewer, and leads back to the map when that file is open, as in the file list; its name selects it on the map. A merge lists the commits that it brought in, and a click on one lists its files (`showSideCommit`). The panel has no symbols of a file: only the search can find symbols, by name and in the current code, when the person asks for it (`QueryCodeSymbols` in section 9C of `04-runtime-communication-and-concurrency.md`).

## The whole page for the map

The button "Full page" of the view buttons hides the page header, with the map and with a file (`grid-page--expanded` in `app.css` is shared with the Documents page). Panel, tools and timeline stay, and Previous change and Next change, which are in the header, stand first in the view buttons. At Now the right end of the timeline then has the kinds and line counts of the header and the state of the scan (`ChangesCorner`), in place of "New commits appear here"; without any numbers that text stays. Escape gives the header back, after what is open over the page, a search text and an open file; `/` gives it back too, because the search box is in the header. In theatre mode the space with the stars is then also behind the playback bar and in the margins around the view; the marks do not go there ("Theatre"). It is kept when the person chooses another Feature, and ends when the page is left.

## The fade of the buttons on the map and of the minimap

The buttons on the map and the minimap lie over the map and fade when nobody uses them. The playback bar, the author, messages and panels do not fade (in theatre mode the line and the scrollbar of the panel do, see "Theatre"). The view buttons of the page fade only in theatre mode and only over the map, and come back when the cursor moves or when Tab reaches them. In the bar of the viewer they cover nothing and stay.

The buttons are there when the map opens, and fade 3 seconds after the last use.

- They come back when the cursor moves on the map, with a press or a touch on it, with the keyboard focus, or with a key that switches Follow or the sound on or off. The host compares what the buttons show as on before and after the whole key handler, so Alt+Down and Alt+Up count when they switch Follow on.
- They stay while the cursor is on them, while a press on them or a touch on the map goes on, and while one of them has a focus that the browser shows (`:focus-visible`).
- A cursor at rest does not bring them back, also when something changes below it: the host compares the place of the cursor.

The minimap has two conditions. `hidden` means that it is not needed (the whole map is in view, or there are no repositories) and has priority. The mark of the host means that it is faded. It is faded when the map opens.

- Only a movement by hand shows it: a drag or a pinch of the map, the wheel, the arrow keys, zoom, and a drag or a click in the minimap. The camera, a drag of a repository or a file, a selection and the size of the window do not.
- It stays 3 seconds after the last movement, while the cursor is on it, and until a drag in it or a drag or pinch of the map ends, also when the hand rests.
- It fades at once when the whole map is asked for (the key 0, the button, a double click on an empty place) and when Follow goes on, which is seen in the next drawn frame (`showMinimap`). This ends every hold; the next movement of a drag that goes on shows it again.
- The cursor alone never shows it, so a cursor that rests where a faded minimap is does not bring it back.

`activity-fade.js` makes one fader for each of the two, and a third one for the bars of the panel ("Theatre"), each with holds and at most one timer; no timer runs after the fade or during a hold. The host writes `data-activity-tools-faded` and `data-activity-preview-faded` on the stage, and the first of them also on the view buttons of the page (`viewButtonsElement`), and `branch-activity.css` does the rest with `opacity` and `pointer-events`: a press goes to the map from the start of the fade, and the buttons stay in the tab order. With reduced motion there is no transition. A fade draws no frame, calls nothing in .NET and moves no name: `measure()` reads only `hidden`, so a faded minimap keeps its place for the names, and one that is needed is still written in each draw.

In the host, `byHand` ends Follow and does not know the minimap. `moveMap` is the movement by hand that shows it, `dragMap` adds the hold for a drag or a pinch of the map, and `showWhole` conceals it. A new kind of movement by hand has to use one of them. A drag in the minimap holds it (`dragPreview`). A blur of the window and a map that is hidden or out of sight end the holds of a press, a touch and a drag, whose end the browser no longer reports (`onBlur`).

## Search

The search box of the page filters the map. It searches repositories, paths, commits and authors.

- Matches are ringed on the map. The list of files shows only the matches and the way to them, and the list of commits only the matching commits. What the person opens or closes while searching is kept apart.
- Enter and Shift+Enter go to the next and the previous result. With text in the box the first Escape clears it, and clearing puts back the view, the selection, the stop and the choice for Live from before the search.
- At most 100 results are offered.

## Live and the camera

At Now the map shows where work is going on, and with Live on the camera goes there. Switching Live on switches Follow on and frames once all that is live; when nothing is, the camera stays. A hand on the map or Follow off ends that until Live or Follow is pressed, and Live itself stays on. The frame gets wider at once for a new place and narrower only with a save that comes 8 seconds or more after the last new place. A frame wider than the map is the whole map.

Follow, switched on at Now, does the same with Live on and off: it goes to all that is live, and not to the newest commit, and without anything the camera stays. With Live off it stays there when more is saved. A reload at Now gives back the stored camera, unless Live is on and has new commits to play.

Live, and so bright, are:

- the uncommitted files, for as long as they are that. Not those of a repository whose status is unknown. A repository with too many of them is live itself.
- with Live on and while nothing is uncommitted, fresh files, for 60 seconds: saved, thrown away, or in a commit that arrived in Live and is played. Of a commit with more than 24 files all files are bright too, but the thin ring and the name are only those of the repository. What came while the page was hidden, and what was too much to play, is not fresh. They have a thin still ring and their name wherever they are a dot. One timer, at steps of 5 seconds, ends that for all that are due, in one fade; nothing else is drawn for it.

With something live, everything else steps far back: the folders and the repository around a live file to 0.7, other repositories to 0.55, and all other dots, folders, lines and arrows to 0.25, without names. Names of repositories stay readable (a contrast of at least 4.5 to 1). Search matches, what the pointer is on and the selection stay at full strength, and so does a commit that arrives while it is played. A mark that stands for files that are not drawn themselves, of a part of a folder, a folder or a repository, is the live file at that zoom: at full strength, in the full color of its change, and never hidden below a neighbour. The folders on the way stay at 0.7 only where the live file itself is drawn. This does not depend on Follow. It takes 600 ms, and 300 ms when the map leaves Now; with reduced motion no time. It is the same with Live off.

While nothing is uncommitted and the context is clean, all of the map has less light at Now (the clean look), with Live on and with Live off: the circles of the repositories 0.7, everything else 0.4, also the one mark that stands for all files of a small repository. Colors do not change, and a name is never weaker than 0.6, so that of a repository keeps its contrast. What stands out otherwise does so here too: the selection, search matches, what the pointer is on, and fresh files until their 60 seconds are over (around them the rest keeps 0.7 and 0.4). Only fresh files and a commit that is played have the look of work in a mark that stands for them; a match or a selection in such a mark is bright and no more. A small name of a repository has its full strength, as in the dark above: it has a contrast of 4.5 to 1 on the usual background there, and at 0.7 it would have 2.9 to 1. A commit that arrives in the clean look is played in it, with its files bright, for as long as the context is known to be clean (`isCleanPlayed`). What is played for another reason has the light of always: a first story, a replay, and Live that goes on from a commit. The first uncommitted file ends the look. Its status comes before the list that says which file it is, and until the list is there the look stays, so that the map only gets darker. When the list fails or does not come within 3 seconds, the map has its usual light (`keepLook`). It comes in 600 ms and goes in 300 ms when the map leaves Now. The two values are `CLEAN` in `activity-scene.js`, each from 0.25 to 1. Clean is `BranchActivityStatus.IsClean`, which the page gives to the script with the counts (`setPending`): a count of 0 alone does not say it, because a repository can be unknown. While something is not known, and nothing is live, nothing steps back.

At a commit and in a replay the section "Dimming, letters and colors" applies.

## Sound

The speaker, the last button on the map, or `M`, lets the map be heard. In a replay there are a quiet bed, one bell for each commit, and a layer that follows the movement of the camera; in Live there is a quieter form of it that comes with the work (below). It is off by default. The theme is a choice of the Settings page, section **Branch Activity**: Glass, Deep, Sparse or Blade, and Blade until the person chooses. Choosing one does not switch the sound on. A map takes the theme when it opens and keeps it; one that is open, for example in another tab, has the new one when it is opened again. The page asks the scripts for the names and the choice and gives them the new one (`soundThemes` and `keepSoundTheme` in `activity-host.js`), and its row says so when the browser does not let it read or keep the choice. Both choices are for the browser (`graymoon.activity.v1.sound` and `.soundTheme`), not for a context. Everything is made in `activity-sound.js` with Web Audio; there are no sound files.

- Only a story that the person starts with Play or Replay is heard, or one that runs when the sound is switched on. One that starts by itself is silent. Next is one bell.
- The same history gives the same notes: they are counted in the time of the story, not of the frames. At most 6 bells in a second.
- In a replay the bells and pads ring longer at 1x only. The note of a commit in Live or of a single step does not depend on the speed.
- In Live nothing sounds before the first save or commit. A save is one small note when its ring begins on the map, also when the ring waited for the camera or for its 2 seconds: the host asks the scene for the rings that began (`begun`) and feeds them to the sound with the files (`saves`). A ring that is suppressed gives none, and with reduced motion, where there is no ring, the note comes at once. The pitch belongs to repository and path. A new file is brighter, a deleted one lower, and a file that was thrown away or only staged is silent. The same file again within 30 seconds is softer. More than 4 rings at once are a sweep of 4 notes; there are at most 2 single saves in a second and 20 notes in a minute. A commit has its full voice, at most one in 2 seconds.
- A map without any commit counts as Live for the ear while Live is on (`heardAs` in `activity-sound.js`). The first commits of its branches, made while the map is open, sound as live commits, also at the first visit, where the playback shows them as a story that starts by itself (`firstCommits` in `activity-host.js`). Commits that came while the view was hidden are not heard this way.
- The bed of Live comes in with the first of these, at -36 dBFS (5 dB below that of a replay in Blade, 6 dB in the other themes), is lower still after 3 minutes without a break, and gets brighter with the saves of the last minute. While it is there the camera is heard, also when a hand moves it. 45 seconds after the last save or commit everything fades for 8 seconds and the engine sleeps. That is planned with each save on the clock of the audio, so there is no timer and no frame for it. Commits that came while the view was hidden, or were still being read when it was, are silent after the return; when that read fails, all commits of the next one that succeeds are silent too, also a commit that is new by then.
- While it is off there is no `AudioContext`, and the host makes no call for it in a frame. While it is on, `step()` puts each answer of the playback in a list, and the sound gets it at the end of a command, or in a frame after the next one was asked for. A mistake in the sound is therefore reported and the map goes on.
- The browser starts sound only after the person did something in the page. With a stored choice there is no engine before the first press or key after the page was loaded, anywhere in the page. A map that opens later in the same page, for example after a visit to another page of the App, makes its engine at once (`navigator.userActivation`), so that Live is heard without a new press. When the browser refuses or does not answer, the title of the button says why nothing is heard. An engine that the person asked for with a press while the view was hidden is made when the view is back.
- After Pause, the end or hiding the page the engine sleeps within 8 seconds; it is closed when the sound is switched off or the map ends.

The values are data: `TUNING` is what all themes have in common, and each theme in `PRESETS` replaces some of them. Its value `mode` names the notes in `MODES`. The theme Blade is in a minor mode, and only there does a larger commit sound as a pad that bends into its note, with a drum at the largest commit and a hum of the flight. No voice of another theme changes its pitch.

## Theatre

**Theatre**, one of the view buttons of the page, switches theatre mode on and off: a night sky with stars behind the panel and the map (on the full page also behind the playback bar and the margins), a map that goes on below the panel, and a panel without a background of its own. It is on until the person switches it off. With it off the view has its usual look, with no stars. The choice is for the browser (`graymoon.activity.v1.sky`, `1` or `0`; the name is from the time when the button switched only the stars), not for a context; every other value and a storage that cannot be read count as on. When the browser does not keep it, the choice holds for the maps that open later in the same page, and the title of the button says so. A map that is open does not take over a choice made in another tab.

### The space and the free area

There is one canvas, and the host moves it (`place` of the renderer): with the mode off it is in the stage, with the mode on in `branch-activity__space` behind the body, which is the panel and the map, and on the full page in `branch-activity-space`, which is also behind the playback bar and fills the margins up to the top bar and the menu of the App. That last element stands before the view and stays when a new map replaces the old one; the host never empties it, and gives it its box from `main` and `article`. On the usual page the space is the box of the body: it lies in the first row of the grid of `branch-activity__view`, and the playback bar in the second has the background of the page. It has the round corners of the frame of the usual look, which the frame of the keyboard focus also has; on the full page it is square and goes from edge to edge.

- The stage beside the panel is the free area in both looks. The camera, Follow, the zoom, the minimap, the author and the messages know no other size, so a press on the button moves no mark.
- The host reads the boxes again when the stage, the space or `main` changes its size, when the full page begins or ends, and when the body or `main` scrolls. The renderer gets the result with each frame as `area`: where the free area is in the canvas, where the marks are cut (`clip`), and where the panel ends (`free`). In the usual look `area` is null. The canvas gets a new size only when the space has one, so a drag of the splitter does not clear it. That size is in whole pixels: a space with a part of a pixel gets the next larger one, and its element cuts the rest. Otherwise the browser would stretch the picture, or show the page at the right or bottom edge.
- The marks go on below the panel (`reach` of `activity-scene.js`), with 35% of their light there. Names and counts do not: the panel has text of its own. That change is soft for both: 48 pixels wide, from 15 pixels left of the free area, where the text of the panel ends, to 33 pixels inside it. So nothing of a name is left where the panel has text, and at the edge of the free area it has about a quarter of its light. The shaders do it (`shade` of the look). `measure()` counts those 33 pixels as covered, so that a name that has room beside them gets its place there. The rings of a save and the circles of a commit are for the free area: one that does not reach into it is not drawn. The rings that fade out, around a file that is not live any more or in place of one that is gone, are drawn below the panel too.
- Marks below the panel come after those of the free area, and names in a second run, with what is left of the places and of the limits: 6000 dots and 220 names, half of both with less detail. So the free area is served first. A name of the second run can still stand in the free area, in room that is left there: its circle is then just left of the edge.
- The map does not go on below the playback bar. On the full page the stars do; on the usual page the space ends above the bar. In the narrow layout the panel is below the map: there the marks end with the stage, nothing is darker, and only the stars go on.
- The host writes the mark `data-activity-theatre` on the section (`.branch-activity`) and on the view buttons when the map opens, so the loading has the look too. Later changes of the look come with the frame that has it, so the page and the picture change together. The mark goes when the map cannot be drawn, and when the map ends. `branch-activity.css` does the rest and changes only what is painted, so nothing moves. Until the first frame the place of the canvas has the color of the sky, without stars. During a failure the view has its usual look.
- The page is on the screen before its map, for up to seconds on the first visit. So `activity-host.js` also writes the choice on the document, as `data-activity-sky`: when it loads, after each navigation of Blazor (which replaces the attributes of the document), and when the choice changes. While no map has opened (`data-activity-opened` on the section), the place for it has the color of the sky. A section that will have no map has the class `branch-activity--none` and its usual look.
- An open file is see-through over the covered map: the viewer has no background of its own, and the tint `--activity-theatre-file` (`app.css`) lies between it and the map. The covered map is one still picture, without its buttons, minimap and author, so this costs no drawing. Theatre can be switched there too.
- While a file covers the map, the mark and the canvas stay as they are, so the picture is there at once when the map shows again, and the look of the panel does not change.
- The panel has a tint (`--activity-theatre-tint`) of 8% in place of its background, which ends softly in its last 8 pixels. Over the space without a mark every text has at least the contrast of the solid panel. Over the brightest marks of the map the main text has 5.8 to 1, `--text-secondary` 2.5 to 1 and `--text-muted` 1.7 to 1, less than on the solid panel: that was chosen so that more of the map shows. `ActivityRendererScriptTests` holds these values. The page messages above the map lie over the space on the full page.

### The bars of the panel

In theatre mode the line of the splitter and the scrollbar of the panel are not visible at rest. They are there while the cursor is on the panel or on the splitter, while the splitter is dragged, and while the person scrolls in the panel or touches it; the scrollbar also while something in the panel has a focus that the browser shows.

- CSS knows the cursor and the focus. For the rest the host writes `data-activity-panel-used`, with the third fader: until 250 ms after the last movement of a scroll or a touch, and after the end of a drag.
- A scroll counts only within 250 ms after an input in the panel, or after a scroll that counted. What the host scrolls itself, when the list follows the commits, never counts (`noteScroll`).
- They come and go in 0.2 s, at once with reduced motion. The thumb of the scrollbar has no transition of its own, so its container fades the registered color `--gm-thin-scrollbar-thumb` and the thumb takes it from there. The theatre mode draws no thumb: the shared class `.gm-thin-scrollbar` does (`ai-generation.css`). They keep their width, so the content does not move.
- None of this draws a frame of the map, and at rest there is no timer.

### The stars

- In theatre mode the background is `#05070c` and the area of a repository is `#0d111a` with 32% opacity. Every color with a share of one of the two gets it from there: folders, repositories, the marks for several files, the dots with a letter and the plates of the names are darker. Fonts, sizes, widths and all other colors are the same. The four colors are the `--activity-sky-` and `--activity-star-` variables in `app.css`; in the usual look nothing reads them.
- `activity-sky.js` knows where the stars are and how bright they are, from the camera of each frame that the host draws. They go the other way than the map, the farthest 10.4% of its way and the nearest 55%; one doubling of the zoom takes them through 20% of the depth. A drag of a repository, a ring and the playback with a still camera move none of them, and a new size of the free area is no movement for them. They repeat in a square of 1.05 times the longer side of the space, and their middle is that of the free area: when the splitter is dragged or the panel opens or closes, all of them go with that middle, half as far as the edge of the free area.
- At rest they have 60% of their light, during a movement and for 200 ms after it all of it. About 1.1 s after the last movement they are back at rest, and only the host asks for the frames until then. At rest no frame is drawn. When the map goes out of sight they are at rest at once.
- The renderer draws them behind everything else, as one draw call of 2200 points whose light is added to the background. Their places are the same every time. They are not in the scene, so a press on a star beside the panel is a press on the empty map. Their program is made when it is needed for the first time.
- A press on the button gives the renderer the other look (`setLook`: the colors, the stars and the soft edge), moves the canvas (`place`) and gives it the size of its new place, all before the next picture. The graphics context and the prepared names stay, so nothing goes for a moment and no mark moves. While the map cannot be drawn it changes the choice only, and "Try again" begins with it. When the stars are what fails, the map says so as for every other failure; without them it draws again.
- With less detail on a slow machine there are no stars. The dark background, the tint and the bars of the panel stay, and the title of the button says why. They come back with the detail. With reduced motion they stand still at 60%.

## Dimming, letters and colors

With "Branch to here", the default, and at a commit, while the camera follows, the shown commit is lit: the other files of a repository that has something lit are weaker (0.7) and other repositories weaker again (0.55). These stay at full strength: the lit files, search matches, what the pointer is on, the selection with everything in it, and the repositories that have a dependency with the selected one.

With "Branch to here" a file has the letter and color of what the branch did to it up to the shown commit. With "This commit" the files of that commit have those of what this commit did, as in the list, and so have their folders and the marks that stand for them; the dark ones keep those of the branch.

The button beside Follow on the map switches between "Branch to here" and "This commit"; it is pressed for "This commit". With it the map is as dark as at Now (see Live and the camera), whether the camera follows or not: the files of the shown commit are at full strength, their folders and their repository at 0.7, the circles and names of other repositories at 0.55 and everything else at 0.25, also the one mark that stands for all files of a small repository. A merge has the files that it changed itself; a commit without files has its repository. What a person selects, searches or points at stays at full strength. Commits that begin within 300 ms of each other while they are played are bright together, and the next ones follow at once, so that nothing flickers. These groups are counted from the start of the history and not from the shown commit, so the files of a commit can be bright up to 300 ms before it is the shown one. Before the first commit nothing is dark, and at Now and on the way to new commits only the rules of "Live and the camera" hold; the choice is kept and holds again at a commit. Neither the camera nor the playback nor the sound knows of the choice.

Files are a ring with a letter, folders are filled. Letters are those of the Changes tree (A, M, D, R, C, T), with `=` for a file that is the same again and `X` for one that was added and removed; `U`, in red, is an uncommitted file in conflict. Added is green, modified and copied amber, deleted red, renamed blue, the others gray. Letters are drawn from a radius of 8 device pixels.

The circle of a selected repository, its name and the arrows of its dependencies are gold. The circle of the shown commit and its arrows are blue, with the same lines; a repository that is both is gold. A circle that would tell that its history is old or could not be read is gold too while it is selected, and the details say it. The gold is the one of modified files; a file has it only at its own dot. With a selected file or folder the dependencies of its repository are gold and the circle of the repository is not; that is on purpose. A selected file or folder has a light ring, which is not lost among the gold dots, and a gold name; the name of its repository stays as it is. That name is always in the picture while the mark is: at the edge, below the buttons, the minimap or the author it moves aside. Names that a search found are blue.

The selected file or folder always has its name while its mark is in the picture, at every zoom, also when the mark stands for many files. That name is placed first: names of repositories and other files make way, and at the edge it is moved inwards. Moving the view then builds the list of what is drawn again in each frame, only as long as the name is at the edge.

## Documents from history

A markdown preview of a commit is not trusted: its diagrams are drawn in a frame that can load nothing and are shown as images (`wwwroot/js/diagram-frame.js`).

## Escape

Each press does one step: what is open over the page, then a text in the search box while the keyboard is there, then the open file (the map shows), then the full page. What the viewer has open takes the key first (find box, selection, menu, hover, see `07-git-changes-projection-and-tree.md`). It never changes the commit message or the side panel. The page hears the key only while it has a step for it (`FollowEscapeAsync`); else it belongs to the map.

## Keys

With the focus on the map or the page, and no dialog, menu or overlay over it. The keys of the timeline ([ ], l, Home, End and Space) work while the map is covered too. [ ] and l work wherever the focus is. Home, End and Space do only on the map, in the timeline, or when nothing has the focus: a list, the panel, a document or a picture scrolls or acts with them. The other keys need the map, the timeline or the panel. While a button has the focus, for example after a click on it, only Space and Enter are for the button. With a button in the panel the arrows, Home and End are for the list there. A field that takes keys itself, such as the search box or the slider of the playback, keeps every key (`input`, `select`, `textarea`, `[contenteditable]`, `[role="textbox"]`, the code editor).

```text
arrows       pan              [  ]        previous, next commit
+  -         zoom             Home  End   start, Now
0            whole map        f           follow the changes
Space        play, pause;     l           Now with Live on
             at Now Live      /           search box
             on, off
Enter        open the
             selected file
m            sound
Escape       cancel a drag    Alt+Down, Alt+Up   next, previous file
```

## What is kept where

In the circuit, per Workspace and context (`WorkspaceGitChangesSelectionMemory`, at most 50 contexts, gone with a reload): the search text and the folders that were closed at a commit. The commit message has its own memory.

In the browser, under `graymoon.gitChanges.view.{workspaceId}.{contextId}` (`ChangesStoredView`): the open file with its side, the commit its text was read at, and whether the viewer or the map is shown. The stop is not in it: the map keeps that, and the file follows it. Whether the side panel is hidden is one choice for all contexts.

In the browser, under `graymoon.activity.v1.{workspaceId}.{contextId}` with an index (`activity-state.js`): the moment, Now, Live and playing, following, speed, "This commit" or "Branch to here", camera, whether the panel lists the commits, the folders that are open in the outline, those closed with "This commit", the selection, the layout with its pins, and the last seen commit of each repository. Of the speed the number is stored: a stored value that is not 1, 2, 4 or 8, for example 0.5, opens as 1, and the next save stores 1. A state is at most 262,144 characters, for at most 30 contexts. Expansions, pins, places and last seen commits are each at most 2000; a repository has at most 200 earlier pins and 400 kept places. A state that is too large drops, in this order: expansions; the basis of repositories, one at a time (such a repository is arranged anew at its place); pins of folders and files; pins of repositories; places; last seen commits. A state from before 2026-12-27 can also have `expanded`, the folders whose untouched files the map showed: it is not read and goes with the next save, so the version of the state is the same. A selection or a pin on such a file finds nothing and changes nothing. The state has version 2. A state of version 1 has no `isNow` and no `isHolding`: it is read without damage, with `isNow` from `followLive` and `isHolding` false, and the next save stores version 2. The choice for Live is stored at Now only: a stop at a commit opens with Live on. Every other version counts as damaged and opens as a first visit, so an older GrayMoon loses a state of version 2. `isHolding` says that the selected file is held, and is stored only with Follow on and a selection. Two tabs are merged setting by setting; the moment, Now, Live and playing are one setting, and so are the selection and `isHolding`. Lists of uncommitted files are not stored.

The sound, its theme and theatre mode are choices of the browser and not of a context. The other browser keys of the page are listed in `03-data-model-and-persistence.md`.

## Renderer and benchmark

`activity-renderer.js` draws with WebGL 2 and no library, in instanced draw calls. It prepares text over several frames and builds itself again after a lost context. When the map cannot be drawn, the list and the details go on, with "Try again". A slow machine gets fewer details and no stars. `theme` makes the look from the CSS variables, for the usual look or for theatre mode, and `setLook` changes it while the map is there. `place` moves the canvas into another element without a new graphics context, and `area` of `draw` says which part of the canvas is free ("Theatre").

`dev/activity-benchmark` measures the drawing; its `README.md` says how to run it. `node run.mjs --out <folder>` measures the renderer on a generated graph in a visible Edge window, in theatre mode with a free area as beside a panel. `--look usual,theatre` does the same trace in both looks; the look is a part of the name of each result. WebGL 2 was chosen over two other techniques measured with it on 2026-12-25: Canvas 2D missed the limits of the large map L, and Cytoscape missed those of both M and L. `node live.mjs --out <folder>` runs the map of the App with all its modules against a server that answers its reads, without .NET, SignalR or the Worker: following and free camera over 10 repositories that change twice a second, and the pointer, with the panel open and in the look that `--look` names. It measures the time of pictures, that nothing is drawn after the last change, the growth of the heap, and that at rest nothing of the map is drawn, also not by a scroll or the cursor in the panel. `ActivityBenchmarkSceneTests` holds the stand-in scene of the benchmark equal to `activity-scene.js`.

Measured on 2026-12-26 (GrayMoon `064eb8b9`, WebGL 2, Edge, 3840x2160 at 29 Hz, Intel UHD):

```text
map  p95 of a picture            longest frame     heap growth (under 5%)
M    up to 18.5 ms (limit 25)    35.3 ms           2.8-3.4%
L    up to 18.9 ms (limit 33)    35.0 ms (lim 100) 1.5-1.6%
```

These numbers are from before the map had stars and theatre mode. While idle no frame was drawn. An empty page takes 18.4 ms on this screen, so the times show that the map keeps up with this screen, not how fast it could be. That run had no 60 Hz screen, and WebView2 and VDI were not measured.

While following, memory stayed level in runs of up to 150 cycles. Two lists of the drawing double once when more than 8,192 circles are shown (about 0.46 MB together) and stay at that size.

Measured on 2026-12-31 (GrayMoon `0d2aac0e`, WebGL 2, Edge 159, Intel UHD Graphics 620, 2560x1440 at 60 Hz, scaling 150%): `run.mjs`, paced, 1600x900 at pixel ratio 1.5 and 1920x1080 at 1, the usual look and theatre mode, 3 runs of each cell, 24 runs. The panel then left 16% of the light of the marks and had a tint of 20%, which is the same work for a picture as the values of today. The space was then also behind the playback bar and had square corners; the smaller space with round ones is not measured here.

```text
map  worst p95 of a picture      longest frame     heap growth (under 5%)
M    18.8 ms (limit 25)          45.6 ms           up to 4.7% theatre, 4.4% usual
L    21.0 ms (limit 33)          46.2 ms (lim 100) up to 1.8%
```

No cell has a verdict: other programs used 11.5 to 20.4% of the processor during the runs (limit 10%), so all 24 runs are marked BUSY. Each run by itself was inside the limits in both looks and drew nothing at rest. The two looks differ little.

`live.mjs` followed fixture M at 1600x900 and pixel ratio 1.5, 3 runs in each look:

- At rest with the open panel there was no drawing, no frame callback and no new timer in all 6 runs, also with a scroll and with the cursor in the panel.
- The limit of 25 ms was missed in both looks alike (p95 27.9 to 28.6 ms). The map went to less detail, and in each theatre run it had no stars for a part of the time.
- Each run drew two more single pictures after the last change, 5 s apart, the last one up to 11.8 s after it. This fits the end of the marks of fresh files at such steps ("Live and the camera"); no run named the timer, so it is not proven. So the idle gate was missed too.
- 4 of the 6 runs were BUSY, so there is no verdict here either.
- Runs in turns with `93f7e974`, before theatre mode (3 each, `follow`, two heap cycles instead of ten, all BUSY, so no verdict): p95 27.6 to 28.5 ms before and 27.8 to 27.9 ms in the usual look, on a map area of 1242x900 (1241x899 in the new one); 28.2 to 28.8 ms before and 27.9 to 28.8 ms in theatre mode, on a canvas of 1600x900. The old map drew the two late pictures too. So theatre mode did not bring the missed limits.

Not measured: 1920x1080 at pixel ratio 1.5 (it does not fit this screen), `vsync`, the `free` and `pointer` cells of `live.mjs`, WebView2 and VDI.

## Known limits

- The search does not find the commits that a merge brought in.
- At an earlier moment the whole map gets smaller only as far as its two nearest circles allow. Where two large repositories lie side by side, the small ones around them keep their distance.
- After a `git fetch` in a terminal that moves the parent branch, the map learns of it with the next commit, GrayMoon operation, Refresh or opening of the page.
- A branch with more than 64 MB of history data is read again by Git for every page of the answer.
- While playback runs the list moves at most every 500 ms, so commits that are shown for less are left out, at every speed (a commit in a group is shown for as little as about 140 to 460 ms at 1x, and 70 to 230 ms at 2x). Circles last about a second, so those of commits that follow sooner overlap; when several commits come in one frame only the last one has circles.
- After a reload a rewritten repository is arranged anew. Pinned areas can cover each other; the panel says so.
- The cards of the message corner can cover a part of the map; the camera does not make room for them.
- The links of a diagram in a historical preview cannot be clicked and its text cannot be selected, because it is an image. The source view has the text.
- The browser stores paths, commit ids and times of private repositories per browser profile, not per GrayMoon user. They stay after a Workspace is removed until 30 newer contexts push them out.
- Two tabs that save at the same moment can lose a change. Ids start again with a new database, so an old state can then apply to another Workspace; what does not fit it is treated as gone.
- The place in a diff is not remembered after a reload.
- The Features menu does not close on Escape.
- In the inline view of a diff, "Refresh" inside a long block of removed lines jumps to the top.
