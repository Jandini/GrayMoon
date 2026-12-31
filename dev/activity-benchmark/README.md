# Branch Activity renderer benchmark

Runs one scripted trace on a generated graph through the renderer of the App in a visible Edge window, and writes raw and summarized numbers. It holds the limits of the work item `branch-activity` (design section 8). It needs Node.js 24, PowerShell 7 and Edge, installs nothing and downloads nothing. The renderer is the file of the App itself, `src/GrayMoon.App/wwwroot/js/activity/activity-renderer.js` (WebGL2), with its own theme. Since 2026-12-31 it draws in one of two looks, see "Two looks"; the saved runs are from before the stars of 2026-12-30. It was chosen on 2026-12-25 over Canvas 2D and Cytoscape, which ran through the same trace; their adapters are deleted, and their numbers are below under "The saved runs". It prepares text for some milliseconds in each frame, so a picture counts as painted when no name is missing in it any more.

## Run

```
node run.mjs --out <folder outside the repository>
```

Just before a measuring run, on the quiet machine: `node empty-picture.mjs --window`. It shows an empty picture in a window for about half a minute (it flickers) and says whether the pace on this screen is within the gate of M and what other programs, the window manager of Windows among them, use meanwhile. When it says `NOT READY`, a measuring run would fail for a reason that is not the map's.

Before a measuring run: nothing else uses the machine, it runs on mains power, the screen stays on and unlocked, and nobody uses the mouse or keyboard. Each run opens its own window; the harness ends only the browser it started. The default plan is `decision` with 3 runs: M and L at 1920x1080, paced at pixel ratio 1 and 1.5, and with vsync at 1.5; 18 runs, about 40 minutes, in one look; twice that with `--look usual,theatre`. `--plan full` runs every fixture, viewport, pixel ratio and mode: 72 runs, a little under 3 hours.

The set for the limits of design section 8: eight cells, 24 runs, about an hour, after the renderer and the harness are committed:

```
node run.mjs --out <folder> --fixtures M,L --viewports 1920x1080,1366x768 --dpr 1,1.5 --modes paced --runs 3
```

The smallest set that says whether theatre mode keeps the limits of M and L, with the usual look beside it: four cells, 12 runs:

```
node run.mjs --out <folder> --fixtures M,L --viewports 1920x1080 --dpr 1.5 --modes paced --look usual,theatre --runs 3
```

A short part, for a look:

```
node run.mjs --out <folder> --fixtures M --viewports 1366x768 --dpr 1.5 --modes vsync --look usual,theatre --runs 1 --playback 6 --screenshots
```

`--screenshots` (only with `vsync`) saves pictures for a comparison by eye and changes the run; leave it out when numbers count. `--summarize` builds the summary again from `raw/`. `node --test benchmark.test.mjs` checks the fixtures, the shared modules and the summary without a browser.

The harness does not start on battery, with a locked screen, or in a folder that has runs already. A run fails, with its reason in its raw file, in the output and in `summary.md`, when one of these is found:

- before or after the run: battery, a locked screen, another screen, resolution, scaling or refresh rate than at the start (each raw file has them), a changed file of the renderer or of the harness;
- after the load, each step and the ten mounts: a lost graphics context (counted for the whole page, not for the last mount), a page that was hidden, a minimized window, a window that someone moved or resized, a restarted GPU process, an error in the page.

The exit code is 1 when a run failed. Not found: a monitor that is off while the screen is not locked, and a window that another one covers.

In `environment.json` and the raw files, the field `webgl` of the environment record comes from a throwaway canvas, `rendererInfo` from the map's own context.

Written to the folder: `environment.json` (the machine, the plan, the Git revision, the files of the renderer and of the harness that differ from it, and a hash of the renderer file and of the harness), `fixtures/`, `raw/` (one file for each run, also a failed one, with one row for each frame), `summary.json` and `summary.md`.

## When a cell has a verdict

These rules were decided on 2026-12-25, before the measuring run they are for.

- A cell has a verdict only with three complete, undisturbed runs, of a renderer and a harness without changes against the recorded revision. Otherwise it is `not decided`, with the reasons.
- A run is `BUSY` when more than 10% of the processor was in use in the two seconds before or after it, when other programs used more than 10% during it, or when one of these is not known. One failed or `BUSY` run makes the cell `not decided`, and the whole cell is measured again with three new runs in a folder of its own (`--fixtures`, `--viewports` and `--dpr` with one value each).
- A cell with three undisturbed runs is never measured again because its result is bad.
- Every run is kept and reported, also a failed, busy or repeated one.
- All eight cells have to pass. The verdict of a cell is that of the run in the middle (by the p95 of all moving frames), and every run that misses a gate is named.

`summary.md` names the graphics context that the map really drew with (version and card, read from the context itself; `rendererInfo` in the raw files), and has the verdicts with the share of frames with missing names beside each, then all runs with all gates and the load, then the numbers of the middle run. The load that other programs cause during a run is in it too (`Others during`: the whole machine without this browser and this program, from two readings outside the measured parts). What Windows does for the picture of this browser, for example in its window manager, counts as others.

## What flickers in the window, and why

Every picture that Edge showed in this trace was compared with the ones before and after it (M, 1920x1080, pixel ratio 1, in Edge without a window, on a busy machine). While the picture moves, there was no empty picture and none that differs from two equal neighbors. A person who watches the windows still sees this:

| What one sees | Why |
|---|---|
| The map goes away and comes back, ten times, near the end | The step `remount` closes and opens the map to find a leak. About 0.15 s without a map each time, measured once |
| The map jumps between 50 moments | The step `seek` goes to random moments without a transition |
| Rings appear on up to 200 marks at once, and go | The step `search` |
| Names go and come back within 0.05 to 0.4 s while the map moves | `page/scene.js`, the simple stand-in of this benchmark, chooses the names anew whenever it builds its list. That stays as it is. The App had the same defect in `activity-scene.js`; there it is fixed |
| A horizontal line through a moving picture | Only in `paced`. `--disable-gpu-vsync`: a new picture can come while the screen draws the old one. Expected from the option; a record of pictures cannot show it |
| The whole window changes between two dark colors all the time | Not in `run.mjs`. `page/empty.html`, when it is opened in a window. It tests the pace |

## Two modes

- `paced`: Edge starts with `--disable-frame-rate-limit --disable-gpu-vsync`, and the page draws at 60 Hz by its own clock, whatever the screen can do. A picture that needs longer than a slot loses the slot. Use it for the frame time gates on a screen below 60 Hz. The page must keep the pace: without it Edge queues frames until it stands still for seconds.
- `vsync`: the frame rate of the screen; what a person sees there. At 30 Hz every interval is 33 ms, so the frame time gates are left out.

## Two looks

`--look` says which look the map has: `theatre` (the default, as in the App), `usual`, or both with a comma. In `run.mjs` the look is the last part of the name of a cell and a column of `summary.md`, so two looks are never one result. With both, the two runs of a cell follow each other, on the same machine at nearly the same time. The canvas is as large as the window in both, and the trace has the same steps with the same times.

- `usual`: the map alone, without stars, on the whole canvas. This is the look of the App with theatre mode off, and the reference.
- `theatre`: stars, and a free area that begins at 22% of the width, as beside an open panel. The marks go on to the left of it with less light (`area` and `shade` of the renderer). The camera frames the free area, so the overview is a little smaller than in the usual look; `pan` goes the same way in both. The page has no panel: `live.mjs` has a real one.

A run from before 2026-12-31 has no look in its name, and `summary.md` says `not recorded`. Those of 2026-12-30 had the stars on the whole canvas, the earlier ones no stars. A run fails when the page does not draw the look that was asked for.

## What is measured

| Metric | How | Limit |
|---|---|---|
| Frame time (`shown`), decides the gates | The browser's own record of shown frames: `DrawFrame` events of the DevTools timeline between two marks, only those of the process of the page (the other windows of the browser have a compositor in another process). A frame that was drawn and never shown counts as late | Frames given to the compositor, not photons. Counted, not matched: a frame that nobody asked for can hide one that was not shown. `late` counts intervals over one and a half slots; the gate of M is a p95 of 25 ms, which is one and a half slots; the former 16.7 ms is reported beside it. L has 33 ms and no tolerance |
| `callback`, `timestamp` | The page's clock at the start of two drawn frames, and the time stamps `requestAnimationFrame` gave them | For comparison only, see below |
| Names missing | The share of the drawn frames in which WebGL2 left names out because their text was not ready. Such a frame costs less than a whole one and still counts in the frame time | Reported and no gate. `-`: runs from before this was recorded. The fixtures have only plain Latin names, so it says nothing about a Workspace with many Chinese ones |
| Script | Sum of all animation frame callbacks until the next drawn frame; `scene` is the stand-in of the scene, `draw` the call into the renderer | |
| Input | Real key and wheel events through DevTools; from the event's timestamp to the start of the frame after the renderer painted | Up to one refresh too long |
| `nextPresentedAfterKey` | Event Timing API, steps of 8 ms, nothing below 16 ms | The next frame, whether or not it has the change |
| First render, interactive | From navigation to the frame after the first paint; interactive is the end of the last task over 50 ms in the second after it | Local files, no server work |
| Heap | JavaScript objects and array buffers after garbage collection. The gate is the growth from the first to the tenth time the map was opened; the growth since the first load, the former gate, is reported beside it | No GPU memory: see `processMemory` |
| Idle | Draw calls, paints of the renderer, animation callbacks and presented frames in 10 s | |
| CPU time | Per process and step, from `SystemInfo.getProcessInfo`. For the GPU process it is the raster and driver work | Includes the short preparation of a step; the time of the GPU itself is not measured |

## The way of measuring and two gates changed after a result

Until 2026-12-25 the frame gates used the time stamps of `requestAnimationFrame`. The first measuring run showed about one late frame in twenty for WebGL2, although its script needs less than 1 ms. The frames were not late. Without a frame limit Edge opens the next frame right after the last one and holds it for about 17 ms, so a frame usually gets a time stamp that is about 14 ms old. When the timer of the page comes after that, the frame gets a fresh one: the page sees 33 ms and then 1 ms for two frames that were 17 ms apart. The shorter the script, the longer the wait, and the more often this happens. Proof without an adapter: a canvas that is only filled with one color had 6.5 to 8.6% late frames by the time stamps, for WebGL2 and for 2D, and none by the clock of the page.

The gates now use the record of the shown frames, which the same runs had saved before anyone knew the result. The pace, the trace and the number of runs stayed the same, and L lost a tolerance of 8 ms the code gave it by mistake.

Two gates of design section 8 were changed as well. **The person approved both changes on 2026-12-25, after the first measuring run and knowing its result.** The limits were not these from the start:

| Gate | Before | Since 2026-12-25 | Reason |
|---|---|---|---|
| M, frame time | p95 at most 16.7 ms | p95 at most 25 ms: fewer than 5% of the frames a refresh late at 60 Hz | An empty picture does not reach 16.7 ms either (next section) |
| Memory | Growth from the first load to the tenth time under 5% | Growth from the first to the tenth time the map was opened under 5% | The first load creates things that are kept; a leak shows as growth with each time |

**With the former text no candidate passes M.** WebGL2 has a p95 of 19 ms against 16.7 ms and a growth of 9.3% since the load against 5%; Canvas and Cytoscape fail both as well. With the gates as they are now, Canvas and WebGL2 pass M, and only WebGL2 passes L. L kept its limits of 33 ms and 100 ms; its memory is counted in the new way too, which changes no result there. `summary.md` shows the former text beside each gate; it decides nothing.

### Why 16.7 ms cannot be reached

A check of 2026-12-25 drew nothing but one color on a canvas of 1920x1080 at pixel ratio 1.5, at the pace of this harness, and read the same record of shown frames. It ran in Edge without a window, on the same graphics card. `node empty-picture.mjs` repeats it; `empty-picture.json` has the numbers of the table. Three runs of 20 s for each line, 1,170 to 1,200 frames each:

| Picture | Pace | p50 | p95 of the three runs | Frames over 16.7 ms |
|---|---|---|---|---|
| One color, 2D | timer, as here | 16.6 to 16.7 ms | 18.1, 18.5, 18.2 ms | 47 to 48% |
| One color, WebGL2 | timer, as here | 16.7 ms | 18.1, 18.2, 22.7 ms | 48 to 49% |
| One color, 2D | exact | 16.7 ms | 17.5, 17.3, 17.2 ms | 40 to 43% |
| One color, WebGL2 | exact | 16.7 ms | 17.8, 20.8, 18.3 ms | 40 to 43% |

The machine was not quiet: 33 to 87% of the processor was in use, by other work too. The high values come from the runs with the most frames that lost a slot. The saved measuring runs, on a quiet machine (2 to 4%), have 18.0 to 19.0 ms for WebGL2.

- The cause is the pace and not the renderer. `setTimeout` comes 0.3 ms late at the median and 1.5 ms at p95, and the next one is on time again, so a long interval follows a short one. The picture of M adds less than 1 ms.
- "Exact" ends the timer 3 ms early and then asks the clock in a loop of messages until the slot begins. The p95 falls to 17.2 to 17.5 ms for an empty 2D picture and to 17.2 to 17.7 ms for WebGL2 at M. It keeps a processor core busy, and it does not reach 16.7 ms either. The harness does not use it.
- 60 Hz is 16.67 ms. A p95 of 16.7 ms asks that 95 of 100 intervals are at most 0.03 ms too long. No renderer can do that at this pace; it would take a faster pace than 60 Hz, or a limit with room for the pace, which M has now.

### The saved runs

This comparison cannot be repeated, because the two other renderers are deleted; its raw files are kept outside the repository, with the evidence of the work item `branch-activity`.

The saved runs of 2026-12-25 (1920x1080, pixel ratio 1.5, paced), old and new. The values are the worst of the runs:

| Cell | Runs | Late, old | Late, new | Worst p95 of a gated step, old | new | Longest, old | new | Frame gate, old way of measuring | new way, former limit | new way, limit of today | Memory since load, former gate | Memory, first to tenth time, gate of today |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| M Cytoscape | 3 | 60 to 66% | 82 to 86% | 133 ms | 133 ms | 500 ms | 481 ms | FAIL | FAIL | FAIL | 8.9% FAIL | 5.7% FAIL |
| M Canvas | 3 | 0.7 to 0.9% | 0.0% | 21 ms | 19 ms | 37 ms | 29 ms | pass | FAIL | pass | 8.7% FAIL | 2.7% pass |
| M WebGL2 | 2 | 5.0 to 5.3% | 0.0% | 33 ms | 19 ms | 49 ms | 37 ms | FAIL | FAIL | pass | 9.3% FAIL | 3.3% pass |
| L Cytoscape | 2 | 63% | 82 to 83% | 175 ms | 164 ms | 865 ms | 592 ms | FAIL | FAIL | FAIL | 2.5% pass | 2.3% pass |
| L Canvas | 3 | 6.6 to 9.0% | 6.6 to 10.7% | 36 ms | 43 ms | 214 ms | 219 ms | FAIL | FAIL | FAIL | 3.0% pass | 1.2% pass |
| L WebGL2 | 3 | 4.9 to 5.9% | 0.0 to 0.1% | 33 ms | 19 ms | 36 ms | 36 ms | pass | pass | pass | 3.1% pass | 1.1% pass |

The limit of L did not change, so its two columns are the same. The frames of these runs were not told apart by process. A later trace of the harness had no `DrawFrame` event of another process, and these runs have none in the 10 s of idle and, for Canvas and WebGL2, exactly one for each drawn frame, so no number changes.

One run of M WebGL2 and one of L Cytoscape failed because their windows had another size. The WebGL2 candidate of these runs was the first version of the adapter, before it became the file of the App.

### What the picture has since 2026-12-26

The runs of 2026-12-25 drew the map as it was then. Since 2026-12-26 the App draws more, and `page/scene.js` gives a renderer the same: signs for renamed, copied and type-changed files, dashed rings of new uncommitted files, and calm rings when they are saved (`pan`, `zoom` and `travel`), what steps back while a commit is shown and two circles for each changed file with the times of the App (`playback`). So a run from now on has more to draw than the saved ones, and its numbers are not compared with theirs. Not in the picture: the curves from where a renamed file came, the marks of a repository with a state that is not known, and names beside a circle.

The page could not draw with the renderer of the App from the first commit of the map (names beside a circle) until this change. No measuring run was made in that time. `ActivityBenchmarkSceneTests` in `GrayMoon.App.Tests` compares the columns, constants and styles of the stand-in with those of `activity-scene.js` and fails when they differ.

## Uncommitted changes: live.mjs

    node live.mjs --out <folder>

`run.mjs` measures the renderer with stand-ins for the rest of the map. `live.mjs` measures the map of the App as it is: `activity-host.js` mounts it with all its modules, and the server of the harness answers its requests. .NET, SignalR and the Worker are not in it.

- `follow` and `free`: fixture M, ten repositories, each with a new list of one to three files every 500 ms for 60 s, with Follow on and off. Then ten cycles in which 1,500 new files appear and go.
- `pointer`: 15 s each with Follow on and the pointer still, Follow on and the pointer moving over the map, Follow off and the pointer moving. It has no gate and counts the full builds.

The page has the parts of the view of today: the space behind it, the open panel of 22rem with the splitter, and the map beside it. The view fills the window, so in theatre mode the canvas is as large as the window; with `--look usual` it is as large as the map area, and that is the reference. A run fails when the page has another look, canvas or panel than that. The rows of the outline are the same all the time: what .NET does for them in the App is not measured.

After the heap cycles, `follow` and `free` have three parts with the map at rest, which means that for 5 s it asked for no frame and had no timer (the rings of saved files fall up to 65 s after the last change, so this can take a minute): nobody does anything (`untouched`), the wheel turns over the panel for 5 s (`panel scroll`), and the cursor moves over the panel for 5 s (`panel cursor`), each with 4.5 s of nothing after it. In all three the map may draw no picture, ask for no frame and have no new timer at the end. The browser shows pictures of the panel meanwhile; they are in the raw file (`presented`) and not judged. The run fails when the panel did not really scroll or the cursor was not on it.

Then `below` times one build of the list of the map without and with the part below the panel, in a scene of its own: the marks there and the second run of the names together, at the view as it is and four times nearer. The App has no way to time the names alone. It has no gate.

Gates: 95% of the pictures within 25 ms; no drawing, no frame and nothing shown from 2 s after the last change (`Idle gate`); nothing of the map in the three parts at rest (`Rest gate`); heap growth under 5% from the first to the tenth cycle with the same file names. The rules of the verdict are those above (3 complete runs, none of them BUSY).

- The map draws only when something changed. So a wait begins at the picture before or at the moment when the map asked for a frame, whichever is later. A picture that was drawn and never shown counts as one that never came.
- The heap is read after a forced collection. Files with new names have their own column, MB per 1,000 names, without a gate: a name has a number in the map until new history data arrives. The column before and after says whether the heap falls then.
- The idle gate is not the rest gate. With Follow on, the camera still goes to what was saved up to 4 s after the last change (`BETWEEN_MOVES_MS` of `activity-host.js`), so `follow` can miss the idle gate while the map comes to rest as it should. A second reason fits the runs: the marks of fresh files end after 60 s (`FRESH_MS`), and `fallLater()` of `activity-host.js` ends them at whole steps of 5 s (`FALL_STEP_MS`), by the code up to 65 s after the last change (not measured). A step can draw more than one picture, as its end can be a fade of 600 ms (`LIVE_FADE_MS`, `relevel` of `activity-scene.js`); in the fixture it drew one. In trials `free` missed it too, in some runs and in both looks, with drawing that ended 2.3 s after the last change; its cause is not known. Read the two columns, not only the verdict.
- In theatre mode the map takes the stars away when it is slow. A run with pictures without stars makes its cell `not decided`: it did not measure theatre mode.
- `--software` and `--headless` are for trying the harness. Their frame times say nothing about the map.

## Files

`run.mjs` is the measurement; in `lib/`, `summary.mjs` has the numbers, the gates and the rules of the verdict, `state.mjs` what is checked around a run, `trace.mjs` the record of the shown frames. `empty-picture.mjs` with `page/empty.html` measures the pace without a picture. `crossing.mjs` with `page/crossing.html` looks at the pixels of the marks of files around the size where the letter begins, `--software` without the graphics card. `names-cost.mjs` counts and times, in Node and without a browser, how often the scene of the App is built with and without names that wait before they come back. `generate-fixtures.mjs` writes the fixtures in the payload format of design section 3 with a fixed seed. `page/` holds the trace and simple stand-ins for the shared modules (model, layout, scene, camera). The DrawList that the renderer gets is described in `page/scene.js`. `live.mjs` with `page/live.html` and `page/live.js` measures uncommitted changes; its lists come from `lib/live-fixture.mjs`, its numbers from `lib/live-summary.mjs`, and `live.test.mjs` holds both. `lib/payload.mjs` turns a fixture into the form of the App.
