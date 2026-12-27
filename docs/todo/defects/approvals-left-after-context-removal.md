# What can still be left open after a Feature or Workspace is removed

Status: open, PLAUSIBLE. Found in the review of `RemovedContextApprovals` on 2026-12-24; read from the code, not reproduced.

Removing a Feature or a Workspace ends its open work authorizations, merge authorizations and one-time approvals in the transaction of the deletion. These cases are not covered. None of them lets an agent do anything: context ids are never reused.

## 1. A request stored just after the deletion

`gm_authorization` resolves the context first and inserts the request afterwards, with no lock between them (`AuthorizationTool`). A request that lands right after the deletion stays pending for up to 30 minutes. `WorkAuthorizationStore.ApproveAsync` does not check the context, so a person can approve it, and it is then listed until it expires.

Fix: request and approve require in the same statement that the context exists.

## 2. A running merge authorization whose run is gone

A `Running` merge authorization is left to its run, which closes it at its end. When the App stopped during the run, or the Workspace was deleted, the row can stay listed until it expires, up to 4 hours. Check first whether the App already recovers such rows when it starts.

## 3. A decision made at the same moment as the deletion

`DecideAsync` in `OperationApprovalStore` and `MergeAuthorizationStore` reads the row and saves it without a condition on its state. A decision at the same moment as the deletion can overwrite `Expired` or `Closed`, and a deny then places a hold on a removed context.

Fix: a conditional update, as `WorkAuthorizationStore` does.

## 4. A hold on a removed Feature

Owner question. Only a person releases a hold, so it stays after its Feature is removed and keeps the Agents dot red until someone clicks Resume AI. On the Workspace's Agents page it shows no Feature, so it looks like a hold on the Workspace itself.

## 5. No test keeps the rule

No convention test checks that every deletion of a Feature context or a Workspace goes through `RemovedContextApprovals`.
