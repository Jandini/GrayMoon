# A replaced job handle keeps the services of a closed tab

Status: open, small. Found in the review of the log strip on 2027-01-01. Confirmed in the code, not measured.

`BackgroundJobService` (one per tab) keeps one `BackgroundJobHandle` for each key. A handle of a Workspace operation listens to `WorkspaceOperation.Changed`, and the service listens to the handle. When the next operation starts under the same key, `Attach` replaces the handle and does not dispose it. `Dispose` of the service then reaches only the handles that are still in `_jobs`.

The chain operation, handle, service stays as long as the operation is known. `OperationCoordinator` keeps the last 256 settled operations of the whole App (`SettledKept`). So after a tab is closed, its job service, and what that service refers to, stays in memory until 256 later operations have settled. It is bounded and nothing wrong is shown: a settled operation raises no more changes.

Fix: `Attach` disposes the handle it replaces, inside its lock. First check who still holds it: the work of an ended job may use its handle until it returns, and the log strip shows an ended job while it fades. `Dispose` of a bound handle only ends the subscription, so its texts and its log stay readable. `StartJob` and `RunWithoutLockAsync` replace handles too.
