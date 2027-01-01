# A watched folder that is replaced can stay unwatched until the renewal

Status: open, PLAUSIBLE. Found on 2027-01-01 with the correction of `GitRepositoryWatcher` for a worktree that is removed and added again at once; read from the code, not reproduced.

Two folders at the same path cannot be told apart when they have the same git folder. The creation time does not help: Windows kept the old one in 123 of 200 replacements. These cases are left.

## 1. Two replacements within 10 s, Windows

Each one ends the watch with "access denied". The second counts as a second failure, so the watcher stays off until the next renewal (every 3 minutes). "Access denied" does not start the count over, because a drive that refuses access reports the same and would be restarted without end.

## 2. A lost deletion of `.git`, Linux

Linux raises no error when a watched folder goes, so the event of the deleted `.git` is all there is. When it is lost in an overflow within 1 s of another one, the watcher keeps running on the old folder. It counts as healthy, so the renewal does not repair it.

Fix: an identity of the folder (file id, inode) that is compared after each loss and at the renewal.
