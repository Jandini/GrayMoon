# A clone that does not fetch the parent branch loses its remote row on the next sync

Status: known limit, confirmed by a test 2026-12-24, no fix planned. GrayMoon itself always clones with the full fetch refspec; this needs a clone made outside GrayMoon, for example with `git clone --single-branch`.

## What happens

1. The fetch refspec of the clone leaves the parent branch out, so `refs/remotes/origin/<parent>` never exists here.
2. Create Feature finds the parent on the remote with `ls-remote`, or publishes it, and stores the remote branch row.
3. The next sync or fetch sends the remote branches it reads from the local refs. The parent is not among them, so `RepositoryBranchWriter.PersistAsync` (or `PruneRemoteBranchesAsync`) removes the row.
4. `gm_pull_request_create` decides from the rows and refuses with `ParentBranchNotPublished`, although the branch is on GitHub.

Held by `CreateFeatureParentPublicationTests.The_next_sync_keeps_the_remote_row_only_when_the_clone_has_the_remote_tracking_ref`.

## What to do when it happens

Let the clone fetch all branches, then fetch the Workspace:

```text
git config remote.origin.fetch "+refs/heads/*:refs/remotes/origin/*"
```
