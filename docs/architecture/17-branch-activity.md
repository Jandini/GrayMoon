# Branch Activity

Branch Activity is an alternate surface in the Changes page. A clean context opens it automatically; the attached graph toggle selects it explicitly, and the existing Refresh action remains in the search control. The working Changes UI stays mounted and hidden during graph review. A historical inspection pins the explicit mode and does not stage, commit, discard or check out anything.

## Runtime

- The App resolves the selected workspace and Feature and its own repository membership. It reads the recorded origin/parent and status projection; it does not run Git or access developer files. History is requested in bounded parallelism (four concurrent requests).
- Worker command GetBranchActivity runs in the read pool. It resolves HEAD and the local parent branch, chooses a verified first-parent anchor, and reads one NUL-delimited raw log range. Feature creation origin is preferred while on the first-parent spine. On divergence it finds a first-parent ancestor reachable from the parent. A stale, incomplete or unavailable range is labeled instead of invented. Read-only/tag/reference snapshots can be represented as neutral hubs.
- Raw object IDs and modes identify the materialized touched domain. The browser validates a contiguous first-parent history and creates reversible deltas. Merges are single first-parent tree transitions. Independent ready events are ordered by committer time with deterministic identity tie-breakers; no causal ordering is claimed across repositories.
- The graph renderer runs locally in the browser using Canvas 2D. It uses GrayMoon theme tokens, radial repository hubs, structural file/directory branches, bounded scene detail, a minimap, pointer-centered zoom, draggable nodes, camera Follow, seek, replay and speed controls. Current dependency edges are context-qualified layout information, not evidence of historical dependencies. Layout and viewing state are kept in local browser storage; source content is not stored there.
- A context/repository-scoped SQLite cache stores the last complete immutable materialized range, with cascade cleanup and stale-write protection. The graph can paint cached history while the Worker verifies refs, explicitly marked partial until verification. History refreshes reuse complete in-circuit history for unchanged repository targets. Explicit Refresh recollects the ranges. A previously viewed immutable workspace revision vector is preserved during live replacement, or the new history is held until explicit Go live. Pending work indicators are separate from historical events.
- Historical Changes uses a separate read-only list of files from an individual commit or cumulative branch moment. The App resolves file rows from the collected immutable history, not arbitrary client-supplied object IDs. GetBranchActivityDiff reads bounded Git blobs in the diff pool. Existing Monaco and sanitized Markdown/Mermaid viewers display the content. No working-tree fallback is allowed; linked documents and images are intentionally omitted until a revision-scoped resolver is available.

## Verification

Run node --test tests/branch-activity/*.test.mjs for Git fixtures, raw log framing, tree equivalence, deterministic playback, bounded layout, exact vector reconciliation and frame lifecycle tests. The normal Test workflow runs these and .NET tests. Canvas test doubles do not establish actual browser/WebView2 performance or appearance.

## Remaining acceptance work

This is a testable initial integration, not a declaration that all 29 design criteria are fulfilled. Normalized shared history inventory for a future commit timeline, full-DAG review inventory, paged untouched-tree expansion, historical link/image resolution, CodeGraph enrichment, operation-aware grouping and comparative renderer benchmarks remain to be completed. The graph must not be considered release-ready until real App/Worker/desktop testing and independent review confirm behavior.
