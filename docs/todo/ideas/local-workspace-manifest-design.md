# Local workspace manifest - design

Status: implemented. The current behavior is described in `docs/architecture/03-data-model-and-persistence.md`, "This computer's settings (`graymoon.local.json`)"; this note keeps the reasoning and the decisions. Baseline: mcp, 7d2c547eec69eea3509fb8768c344523b713de06. Companion: [implementation plan](local-workspace-manifest-implementation.md).

## Decisions made during implementation

Every claim under "Current implementation" was checked against the code before work started and held.

1. **Effective columns stay.** `IsReference`, `ReferenceDefault` and `McpEnabled` remain the effective values every reader and the repository policy use. Shared and local projections were added beside them (`SharedIsReference`, `LocalIsReference`, `SharedReferenceDefault`, `LocalReferenceDefault`, `LocalSettingsProblem`, strict step 34, backfilled from the effective columns). `WorkspaceReferenceProjection` is their only writer.
2. **The file is the source of truth.** The database holds a projection of `graymoon.local.json`; `ReconcileAsync` rebuilds it. `graymoon.json` is built only from the shared columns.
3. **A blocked activation from an outside or hand edit stays writable.** It is not rewritten in the file; it is reported as pending in `LocalSettingsProblem` and retried on the next reconcile.
4. **An untrusted local file** (unreadable, invalid, tracked by Git) keeps the last projection, turns MCP off here (fail closed), makes AI reads fail with the reason, and refuses every local write. It is never overwritten.
5. **Sparse writes.** A local choice equal to the shared value removes the override.
6. **New Sources** start with the shared default; `AdoptNewSourcesAsync` then writes a local override when this computer's default differs.
7. **Shared reads honor `ForContext`;** the local file always uses the canonical special Workspace path.
8. **Strict parse.** An unknown key, a shared-only key or a duplicate refuses the whole file.
9. **CodeGraph locally** never writes `codegraph.json` or `.gitignore`. Turned on here without `codegraph.json`, setup is reported as required and no index is built.
10. **MCP locally** never writes client project files; it writes context files, installs skills when enabled and turns the access state on. When no client file lists GrayMoon, a notice says so.
11. **AI usage** is recorded only in `graymoon.local.json`.
12. **Reconcile** does nothing while the Worker is offline. The background reconcile runs under the structural lock (overlay key `/workspaces/{id}/local-settings`) and is skipped while another operation holds it.
13. **An unparseable `graymoon.json`** is no longer replaced from the database: the authoritative write fails and says to fix the file by hand.

## Objective
Multiple developers must be able to restore the same workspace and independently choose AI models, indexing, MCP access and the repositories they work on, without committing personal preferences. Preserve reproducibility of shared definitions and existing safety checks. No changes to agentSkills, its installation/update mechanism or ownership files; plugin migration is out of scope.

## Current implementation
- Common/Manifest/WorkspaceManifest.cs defines nullable codegraph, mcp, agentSkills, ai.providers, versionFiles, workspace.profile and workspace.reference; repository entries contain reference, tag, branch and commit. workspace.reference is a default for newly added sources, not a blanket lock on existing sources.
- App/Services/WorkspaceManifest/WorkspaceManifestService.cs builds the shared definition from DB links, preserves file-owned switches and revision pins, writes AI usage and switches directly, and compares shared membership/profile/reference flags against DB. ForContext can target a feature checkout. The current gate protects some but not all writers. Worker file access already supports conditional writes.
- App/Services/Application/WorkspaceReferenceOperations.cs changes IsReference and ReferenceDefault, runs ReferenceActivationChecker before locking, rewrites the definition and records heads. This is the existing repository lock, not a new lock concept. App/Services/Policy/WorkspaceRepositoryOperationPolicyService.cs uses IsReference and feature reference snapshots; the same effective policy must govern UI and MCP.
- ManagedGitIgnoreSection conditionally ignores .codegraph; SyncDefinitionToDiskAsync also writes codegraph.json when enabled. McpWorkspaceSetup writes project client entries and per-context .graymoon/context.json; McpClientConfigFiles uses fixed loopback URL and token environment variable names, not tokens.
- Existing AI manifest does not store pinned provider, credentials or executable paths; keep their current local storage. RestoreDependencies uses workspace capabilities and repository policy; do not introduce a local profile override.

## Ownership and precedence
| Property | Shared | Local |
|---|---|---|
| version, workspace.profile, connectors, membership, versionFiles | authoritative | forbidden |
| workspace.reference | shared new-source default | optional local new-source default |
| repositories[].reference | shared baseline, explicit all-source policy | per-source override |
| tag + commit | shared reproducibility pin | forbidden |
| branch + commit for reference | shared recorded revision | separate local reference revision only |
| ai.providers | optional team defaults | per-provider model overrides and usage recording |
| codegraph | optional team default | activation override |
| mcp | optional team default | activation override, never authorization |
| agentSkills | unchanged | forbidden |

Use a dedicated sparse WorkspaceLocalManifest schema (independent version 1), not a generic JSON merge or a full WorkspaceManifest. Read shared then apply allowed local fields then existing product defaults. Missing/null means inherit for booleans; false is explicit. For AI merge by normalized provider ID, not array replacement; absent provider inherits, present provider with absent/empty model explicitly selects product default (same existing model semantics). Preserve unknown provider IDs. Reject duplicate normalized identities and invalid types; retain unknown future fields losslessly or refuse mutation. Reject structural overrides with clear diagnostics.

Example local file:
```json
{
  "version": 1,
  "codegraph": false,
  "mcp": true,
  "ai": { "providers": [{ "provider": "codex" }] },
  "repositories": [
    { "repositoryUrl": "https://github.com/example/a", "reference": true,
      "referenceRevision": { "branch": "main", "commit": "0123456789012345678901234567890123456789" } },
    { "repositoryUrl": "https://github.com/example/b", "reference": false }
  ]
}
```
Use existing RepositoryUrlIdentity normalization; never use machine DB IDs or names as identity. Orphan overrides remain inert and visible for cleanup; never add membership. Do not store credentials, paths, grants or tokens.

## Repository locking semantics
Individual or subset changes write local only. Explicit shared Lock all/Unlock all writes reference on all current source entries and leaves the new-source default unchanged unless explicitly selected. An explicit shared action must be distinguishable in UI/API; selecting all individually never silently promotes. Existing local overrides continue to win; preview effective results and offer separate reset. A local unlock of a shared reference is permitted but cannot bypass tag, archived, feature snapshot, Git or authorization restrictions. Workspace repository is never a reference. Preserve activation preflight, unpushed/dirty work protections and operation locking for every effective writable-to-reference transition, including incoming shared changes and reset. If activation is blocked, report pending configuration and block unsafe mutations until reconciled; never silently discard work.

Record local reference heads only locally, with provenance. Shared revision remains untouched by local unlock or lock; shared revision writes only from explicitly shared operations or existing shared-reference update workflows with no local override. Local lock may inherit a compatible shared revision if no local revision exists; otherwise record the checked safe head. Never mix tag commits and reference revisions. Existing feature snapshots are immutable safety constraints, not retroactively rewritten by preferences. New features use effective state and appropriate revision; preserve existing feature lifecycle semantics. Local override reset removes local reference revision, then revalidates inherited state.

## Storage and lifecycle
Canonical graymoon.local.json lives in special Workspace repository root on the Worker machine, one per workspace checkout, not copied into feature worktrees. All contexts resolve that canonical path even when shared operations target a feature. Shared baseline for workspace-wide preferences comes from special Workspace; feature-specific shared revision data remains context-aware as today. No local file required on clean clone. For workspaces without a workspace repository retain existing DB behavior; no new filesystem convention in this change. Never delete local settings during sync/repair/feature removal; warn before workspace deletion if settings would be lost. Separate local and shared DB projections (or retain shared fields and compute effective centrally); never rebuild shared from effective flags. Shared drift compares shared projection only. Local parse/read errors are separate diagnostics, not drift; retain last valid snapshot for display, fail closed for policy-changing operations and MCP authorization if state cannot be trusted.

## Git and generated files
Add unconditional root /graymoon.local.json and /.codegraph/ to managed ignore section, independent of preferences. Ensure ignore before first write (local Git exclude as fallback on older checkouts; resolve common git dir correctly). Detect already tracked local file and refuse normal writes until explicit untrack remediation; never auto-remove user data. Exclude local manifest from GrayMoon staging, evidence, PR text and MCP generic file access as appropriate; do not conceal a tracked leak from Changes. No skip-worktree/assume-unchanged. Shared .gitignore changes only for deterministic migration/membership.
CodeGraph config is shared if tracked: only explicit shared setup/membership changes may write it; local toggle controls index lifecycle only. If config missing, use verified CLI local config mechanism or ignored generated config where supported; otherwise report setup required rather than silently dirtying tracked files. Preserve custom config and avoid deleting tracked data.
MCP project entries are portable shared wiring, independent of local activation. Local toggle gates server access and context generation, not tracked client files. Explicit shared setup can install portable entries. Where clients support verified local registration, offer local setup without changing tracked files; otherwise explain shared setup/manual registration needed. Never ignore whole existing client config directories. Keep per-context context.json ignored and validate IDs; do not use it as authorization. Global server enablement, client grants and workspace grants remain independent and required; local true alone must never authorize a client. Local false denies workspace access even if shared true. Preserve existing explicit MCP enable skills installation behavior and shared agentSkills semantics; skill-generated changes remain the intentional exception to local-only cleanliness until plugin migration.

## Migration and UX
Existing manifests remain valid: no automatic stripping or schema churn. Legacy shared values are defaults; first local edit writes only sparse override. Optional explicit team cleanup can remove personal shared defaults after each developer has captured their desired values; no silent migration commit. Keep existing schema policy and nullable fields. Workspace settings shows effective value and Shared/Local source, reset to shared, and explicit shared edit action. Repository grid lock action defaults local; bulk shared action explicitly labeled, with preview. Show errors and pending reconciliation, not false success. Local changes do not appear as ordinary Git changes or shared drift. No new general-purpose local configuration editor required.

## Robustness
Serialize read-modify-write per canonical workspace/path and use Worker compare-and-swap, bounded conflict retry with fresh merge, atomic replace, no-op writes and cancellation. Never overwrite malformed shared/local files. File write and DB projection are not one transaction: persist intent, reconcile idempotently, surface failures and prevent stale policy use. Cache immutable effective snapshots with invalidation on local/shared edits, sync, restore, worker reconnect and membership changes; avoid per-repository disk calls. Never weaken existing operation protections or grants. See implementation acceptance matrix.
