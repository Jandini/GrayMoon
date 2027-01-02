# Undo and commit: what the review of `single-view` left open

Status: open. Found on 2027-01-02 by an independent review that read the code. Nothing here was run. Point 1 is as in the release before that work; for the others the reviewer only thinks so.

## 1. Undo leaves a file in conflict without saying so

Undo of a file, a folder or a selection takes files in conflict out (`ListUnstagedAsync` in `GitCliRepositoryGitChangesService`) and reports success. The question counted them: "Undo changes to 3 files?" undoes two. Undo of only the file in conflict does nothing and says nothing. No text is lost. Undo of a whole repository refuses in the same state and names the file.

Owner question: refuse as for the whole repository, or undo the others and name what stayed. `Discard_of_named_files_during_a_conflict_leaves_the_conflict` holds the behavior of today and changes with the answer.

## 2. "Unstage all" tries `git reset` after any failure

The second command is for a branch without a commit, but the condition is not that exact. PLAUSIBLE: after a passing failure during a merge whose conflicts are solved, `git reset` removes `MERGE_HEAD`, and the next commit has one parent.

## 3. The output of a failed `git commit` is not redacted

A hook that prints a secret it found brings it into the log of the Worker and the message. PLAUSIBLE.

## 4. A commit that was made can be reported as cancelled

An Abort after `git commit` and before the reads that follow it ends these with the token of the caller. PLAUSIBLE, a short moment.

## 5. A request to discard without `ConfirmedPaths` takes everything

The App always sends them. To refuse without them would be the safer default.
