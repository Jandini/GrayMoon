# Pull request lookup: what the "no answer" fix left open

Status: open, none built. Written 2026-12-23 after the review of the fix that keeps the stored pull request when GitHub does not answer. Behavior today: `docs/architecture/04-runtime-communication-and-concurrency.md`, "No answer is not 'no pull request'".

| Item | What happens now | Where |
|---|---|---|
| Close pull request is not recorded locally | A merge is stored before the refresh that follows it; a close is not. When that refresh gets no answer, the badge stays open until GitHub answers. | `WorkspacePullRequestService.ClosePullRequestAsync` (compare `PersistMergedAsync`) |
| A repository that always fails fills the log | Every poll that asks (60 s) writes an error and a warning with a stack for the same repository, for example after its token lost access. A connector without a token writes the warning. | `GitHubService.Http.cs`, `WorkspacePullRequestService.RefreshPullRequestsAsync` and `RefreshContextPullRequestsAsync` |
| A 404 on the list keeps the row | A repository that was deleted, renamed away or is no longer accessible shows its last pull request until the branch changes. A 404 does not say which of these it is. | `GitHubService.GetPullRequestForBranchAsync` |
| A closed, unmerged pull request forces the local delete | The direct return forces the delete of the local branch for a merged or a closed pull request. The agent's classification counts only a merged one, because the commits of a closed one are on no default branch. | `WorkspaceGitService.ReturnToDefaultDirectAsync`, `McpReturnToDefault.Classify` |
| Unused method | `GetPullRequestsForWorkspaceAsync` has no callers. | `GitHubPullRequestService` |
