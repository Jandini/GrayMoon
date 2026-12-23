# A Feature cannot open pull requests when its parent branch was never published

Status: open, found 2026-12-23. To fix before unattended agent work is tried.

## What happened

The main checkouts of `GrayMoon.Skills` and `GrayMoon.Website` were on a branch (`engineering`) that existed only on this computer. A Feature was created from it, an AI client committed and pushed one file in each repository, and `gm_pull_request_create` refused both with `ParentBranchNotPublished`: "The parent branch engineering is not on the remote. Push engineering first; the pull request is not opened to the default branch instead."

The refusal is right. The gap is what comes next:

- The client may commit and push only inside a Feature (work authorization). Publishing the parent is a push of a main checkout, so `gm_publish` refused it with `AuthorizationRequired`, not elevatable.
- No other `gm_` tool publishes a branch of a main checkout, and raw `git push` is not allowed.

So the agent had to stop and the person pushed the two branches by hand. The local parent was identical to the default branch in both repositories (0 commits ahead, 0 behind), so the push uploaded nothing but the branch name.

## Why it matters

An unattended run stops here every time a repository's working branch was never pushed. That is the normal state of a repository that joined the Workspace after the working branch was created, or that has had no change on it yet.

## Not decided

Where the fix belongs and what it may do. Options seen so far, none chosen:

- Create Feature (or the first push of a Feature) publishes the parent branch when it is not on the remote.
- `gm_pull_request_create` publishes the parent when the local parent has no commits the remote default branch lacks.
- Create Feature refuses, or warns, when a parent is not published, so the person fixes it before any work starts.

Open questions: what happens when the unpublished parent holds local commits of its own; whether the person's approval of the Feature's work covers publishing the parent.
