# Pages stay old after a lost SignalR connection

Status: open, found 2027-01-01. Confirmed by a test for Changes, which is corrected. For the other pages it is read from the code only.

1. `WorkspaceSyncHubConnectionHelper` connects again automatically, but no page handles `Reconnected` or `Closed`. What was sent during the outage is lost, and nothing reads again.
2. The automatic reconnect gives up after about 42 seconds, and `TryStartAsync` after its last attempt. Then the page has no news until it is loaded again.
3. Affected: `WorkspaceRepositories.Realtime.cs`, `WorkspaceActions.razor.cs`, `WorkspaceDocuments.razor.cs` and `WorkspaceActionNotificationPanel.razor`.

Direction: take the news from a notifier in the same process and compare with what is stored, as `WorkspaceGitChanges.Realtime.cs` does. Each event needs such a notifier first.
