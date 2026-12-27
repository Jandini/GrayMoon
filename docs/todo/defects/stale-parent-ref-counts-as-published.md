# A parent branch deleted on GitHub can still count as published

Status: known limit, accepted 2026-12-24. Found in the review of the parent publication in Create Feature.

## What happens

Create Feature publishes a parent branch that is not on GitHub. It looks only at repositories whose current branch has no local `refs/remotes/origin/<branch>` (`MayNeedPublication` in `WorkspaceFeatureOperations.ParentPublication.cs`). When the branch was deleted on GitHub and this computer has not fetched since, the ref is still there. The parent then counts as published, nothing is checked, and a later pull request of the Feature has no base branch on GitHub.

## Why it is left

Asking GitHub for every repository would add a network call per repository to every Create, also when all parents are published, which is the normal case.

## What to do when it happens

Fetch the Workspace. The fetch prunes the ref, and `gm_pull_request_create` then refuses with `ParentBranchNotPublished` instead of sending the pull request. For the Feature that exists, push the parent branch by hand: nothing publishes it later. Only a Feature created after the fetch gets its parent branch published by Create.
