# A failed Git Changes scan is only logged

Status: open, PLAUSIBLE: found by reading while building Branch Activity, not reproduced. Written 2026-12-25.

## What is wrong

When `git status` fails for a repository, `GitStatusRefreshCoordinator` in the Worker writes a warning to its log, and a scan of the file watcher is repeated a few times. Nothing about the failure is stored. `LastErrorCode` exists in both status tables and is read by the page, by the MCP answers and by Branch Activity, but the App only ever writes null to it (`GitChangesSnapshotPushHandler`).

So a repository that was scanned before keeps its last good result. "Clean" can be wrong, the person sees no sign of it, and an agent that asks `gm_workspace_status` gets the same answer as a fact.

## Direction

Report the outcome of the scan ("Failures, cancellation and waiting", rule 1): the Worker sends the error code and message, the App stores them beside the last good result, and a later good scan clears them. The page already has a place for the error. Decide which failures count, for example not a folder that is just being removed.

## Tests

A repository with a good result whose next scan fails shows the error and keeps its counts; the next good scan clears it; the same through the MCP answer.
