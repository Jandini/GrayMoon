# Undo and commit: what the review of `single-view` left open

Status: open. Found on 2027-01-02 by an independent review that read the code. Nothing here was run. The reviewer thinks that they are older than that work.

## 1. "Unstage all" tries `git reset` after any failure

The second command is for a branch without a commit, but the condition is not that exact. PLAUSIBLE: after a passing failure during a merge whose conflicts are solved, `git reset` removes `MERGE_HEAD`, and the next commit has one parent.

## 2. The output of a failed `git commit` is not redacted

A hook that prints a secret it found brings it into the log of the Worker and the message. PLAUSIBLE.

## 3. A commit that was made can be reported as cancelled

An Abort after `git commit` and before the reads that follow it ends these with the token of the caller. PLAUSIBLE, a short moment.

## 4. A request to discard without `ConfirmedPaths` takes everything

The App always sends them. To refuse without them would be the safer default.
