---
name: graymoon-operation-recovery
description: Follow GrayMoon operations and handle an interrupted call, a partial or unknown result, a hold or an abort without unsafe retries. Use when a GrayMoon call returned an operationId or said ask_user.
metadata:
  graymoon-bundle: "15"
---
# Operations and recovery

Every change returns a receipt with an `operationId`, an outcome and a `nextAction`.

- Still running: `gm_operation_status` with `waitMs` waits for it. The operation continues when your request is dropped; ask for its status, do not start it again. `gm_operation_list` finds an id you lost.
- `Partial`: `gm_operation_status` with `targets` set to problems lists what failed or was left. Repeat only those. What was pushed stays pushed: after a partial Update and Push never run the same call again; push what is left with `gm_push`, or ask the user.
- `Unknown` after a push, merge or pull request: the remote may have changed. Read state again (`gm_workspace_refresh`, `gm_workspace_status`) before deciding; never blindly repeat it.
- Pass the same `idempotencyKey` when you must retry the same call.
- `gm_operation_cancel` asks an operation to stop; wait for its final state.
- `ask_user`, a hold, or an operation a person aborted: stop and tell the user. Do not continue with another tool or with git.
