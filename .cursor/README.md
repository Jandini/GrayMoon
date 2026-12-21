# Cursor rules for GrayMoon

This folder contains rules and instructions for Cursor when working on this repo.

## Windows environment

- **Line endings:** Always use **Windows (CRLF)** in generated or edited code. Do not use LF-only.
- **Terminal:** Commands run in **PowerShell**. Use `;` to chain commands, not `&&` (e.g. `cd path; dotnet build`).
- **The request summary** must be very brief - one or two sentences. Ask if I want more details before generating more.

## Rules in `.cursor/rules/`

| Rule | Purpose |
| --- | --- |
| `windows-eol-and-shell.mdc` | CRLF line endings and PowerShell command syntax |
| `summary-of-changes.mdc` | Brief end-of-task summary |
| `hyphens-not-em-en-dashes.mdc` | ASCII hyphen only |
| `ascii-diagram-alignment.mdc` | Alignment of ASCII diagrams |
| `primary-constructors.mdc` | Prefer C# primary constructors |
| `dbcontext-scoped-lifetime.mdc` | No concurrent use of the circuit-scoped `AppDbContext` |
| `feature-context-scoping.mdc` | Feature (worktree) data must be filtered by `WorkspaceFeatureContextId` |
| `ui-application-facades.mdc` | Pages call `IWorkspace*Operations`, not internal services |
| `blazor-page-jobs.mdc` | Page state only on the dispatcher, context captured before a job is queued, restartable loads guarded |
| `service-lifetimes-and-subscriptions.mdc` | No per-circuit state in singletons; subscriptions removed in `Dispose` |
| `destructive-and-merge-operations.mdc` | Deletes only after a successful fetch, full dependent cleanup, re-check before queued destructive work |
| `failures-and-cancellation.mdc` | Best-effort steps report their outcome; wait loop, cancellation and reader loop rules |
| `worker-input-and-processes.mdc` | Worker path validation, `ArgumentList`, `.git` may be a file, bounded listener and queues |
| `trust-boundaries.mdc` | Secure-by-default secrets, hosts and origins; sanitized AI prompts |
| `no-commit-or-push.mdc` | No commit or push without an explicit request; propose a commit message instead |
| `gray-unchecked-checkbox-radio.mdc` | New checkboxes and radios use `form-check-input-gray` so they are gray until checked |

The rule for the "Recent GrayMoon changes" list in the Desktop `HISTORY.md` is in the workspace root (`.cursor/rules/update-desktop-history.mdc`); `AGENTS.md` has a summary.

The same conventions are described in more detail in `CLAUDE.md` and `AGENTS.md` in the repository root. The architecture (current state only) is in `docs/architecture/`; update the relevant file there in the same change as the behavior.
