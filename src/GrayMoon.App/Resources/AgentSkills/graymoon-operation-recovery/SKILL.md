---
name: graymoon-operation-recovery
description: Follow, recover and stop GrayMoon operations, and handle a person's abort, a hold, or an unknown or partial result without unsafe retries. Use when a GrayMoon call returned an operationId, was interrupted, or said ask_user.
metadata:
  graymoon-bundle: "1"
---
# Operations, aborts and recovery

Every GrayMoon change runs as an operation with an `operationId`. It keeps running if you disconnect.

## Follow

- `gm_operation_status` with the `operationId` (and `waitMs` to wait for a change) gives the current state.
- `gm_operation_details` gives per repository results. `gm_operation_list` lists your recent operations.
- If you were disconnected, ask for the same `operationId`. Never send the mutation again blindly; a retry with the same `idempotencyKey` returns the same operation instead of running it twice.

## Stop

`gm_operation_cancel` asks your own operation to stop. It shows cancelling until the work returns.

## A person stepped in

If the result says the operation was cancelled by a person, or `nextAction=ask_user`, or a call is refused as held: summarize what is known to have happened and ask the user whether the stop was deliberate. Start no further changes in that Feature or Workspace until the user resumes AI work in GrayMoon. Reading is still allowed. Never get around a hold with another client, another token, or Git.

## Unknown and partial results

- `Unknown`: GrayMoon could not confirm the effect (for example a lost reply or a restart). Never assume nothing happened: read `gm_operation_details`, refresh the affected repositories (`gm_workspace_refresh`) and check before doing anything again.
- `Partial`: some targets succeeded. Do not repeat the ones that did; act only on what is still outstanding.
