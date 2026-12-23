# A Feature cannot open pull requests when its parent branch was never published

Status: open, found 2026-12-23. The fix was decided on 2026-12-23 and is not built. To fix before unattended agent work is tried.

## What happened

The main checkouts of `GrayMoon.Skills` and `GrayMoon.Website` were on a branch (`engineering`) that existed only on this computer. A Feature was created from it, an AI client committed and pushed one file in each repository, and `gm_pull_request_create` refused both with `ParentBranchNotPublished`: "The parent branch engineering is not on the remote. Push engineering first; the pull request is not opened to the default branch instead."

The refusal is right. The gap is what comes next:

- The client may commit and push only inside a Feature (work authorization). Publishing the parent is a push of a main checkout, so `gm_publish` refused it with `AuthorizationRequired`, not elevatable.
- No other `gm_` tool publishes a branch of a main checkout, and raw `git push` is not allowed.

So the agent had to stop and the person pushed the two branches by hand. The local parent was identical to the default branch in both repositories (0 commits ahead, 0 behind), so the push uploaded nothing but the branch name.

## Why it matters

An unattended run stops here every time a repository's working branch was never pushed. That is the normal state of a repository that joined the Workspace after the working branch was created, or that has had no change on it yet.

## Decided fix (Matt, 2026-12-23)

Create Feature publishes the parent branch when it is not on GitHub yet, **by name only**: the branch appears on GitHub and no new commits are uploaded.

- **An agent creates the Feature** (`gm_feature_create`): GrayMoon publishes the parent and reports it in the receipt.
- **A person creates the Feature**: the dialog has one extra click, "Publish and create", and only when a publication is needed.
- **A parent with commits of its own that are not on GitHub**: Create Feature refuses and names the branch and the number of unpushed commits. It neither publishes them nor creates the Feature.
- **Permission**: publishing the parent by name is covered by the permission to create a Feature (`McpCapabilities.LocalMutation`), and the receipt reports it. A work authorization belongs to a Feature and cannot exist before the Feature does.
- **A repository with no remote**: the rule does not apply.
- **The MCP contract version is not raised.**

### Where it is built

| Place | Today | Change |
|---|---|---|
| `WorkspaceFeatureOperations.CreateFeatureCoreAsync` (App) | Reads HEAD of every repository from the Worker and stores the parent branch per repository; does not look whether the parent is on the remote | Publishes the parent of each repository that needs it; refuses before anything is created when a parent has unpushed commits |
| `GetHeadCommitsCommand` (Worker) | Returns commit, branch, tag and the refs that collide with the new Feature's name | Also returns the facts this decision needs: whether the branch is on the remote, and whether publishing it would upload commits |
| `SetUpstreamBranch` (Worker command, `SetUpstreamBranchCommand`) | Runs `git push -u origin <branch>` and pushes whatever the branch points at. Its request has no expected commit | Takes the expected commit SHA and refuses when the branch has moved, so that nothing but the checked commit is published |
| `CreateFeatureModal.razor` | One button, "New Feature" | "Publish and create" when a publication is needed |
| `FeatureCreateTool` (`Services/Mcp/Tools/WorkspaceMutationTools.cs`) | Its description ends with "Local only." | The text and the receipt say that an unpublished parent is published |
| Skill `graymoon-publish` | "`ParentBranchNotPublished`: ask the user to push that branch." | The line is changed in GrayMoon.Skills and ships through the `release-skills` procedure, never by editing the copy in `Resources/AgentPlugin` |

Only a repository that gets a Feature branch is concerned. A repository on a tag and a read only one have no parent branch recorded.
