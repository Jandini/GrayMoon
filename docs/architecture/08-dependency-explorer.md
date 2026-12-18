# Dependency explorer

The Dependencies page remains usable without any code indexing. It retains the existing context and repository filters, type colours, and saved repository layout.

- Hover: highlight direct incoming (amber) and outgoing (blue) edges.
- Select: open the inspector, traverse relationships, adjust direction/depth, and navigate selection history.
- Focus: hide unrelated nodes without moving or saving their positions. Return to overview restores the previous viewport.
- Path: pick a starting node, select a destination, then find the shortest directed dependency path within the current graph.
- Open project graph: native, context-scoped project dependencies with immediate cross-repository neighbours.
- Explore indexed code: optional CodeGraph symbol search scoped by repository or project directory; inspect an indexed symbol's callers and callees. The call slice can cross repositories in the same index.

CodeGraph queries use the installed CLI via the Worker read pool. They do not initialize an index, invoke an AI model, or access private database tables. Search and relationship payloads are bounded. An absent, disabled, building or incompatible index does not prevent the native explorer. Unsupported or ambiguous definition responses are reported rather than guessed.

Project directory scoping is a practical approximation (not a compiler-resolved MSBuild item list). CodeGraph query results may be incomplete due to indexing coverage, truncation, stale files, or dynamic dispatch. Call graph counts describe the loaded slice, not whole-workspace impact. Existing feature/workspace settings control indexing.

## Validation

- Run `node --test dev/dependency-explorer.test.cjs` to exercise directed path finding against the vendored Cytoscape build.
- Worker tests cover symbol search scoping, ambiguous overload rejection, call edge direction and queue routing.
- Manually validate hover, focus, panel resizing, keyboard Escape, and saved layouts in the browser; validate the installed CodeGraph CLI's JSON compatibility on Windows and Linux.

## Follow-up

Full namespace/type containment maps, source/diff integration, semantic change snapshots, architecture metrics, and automatic freshness notification are not included in this iteration. No Roslyn or second index is required by the current design.

## Native GrayMoon presentation

The Dependencies route keeps the workspace grid header, WorkspaceContextBar, FilterSearchInput, Bootstrap button variants and Bootstrap Icons. Symbol search replaces the repository search in that same header instead of adding a second toolbar. The inspector uses the shared Changes/Documents viewer chrome and tree rows. Canvas neutral colours and incoming/outgoing highlights are resolved from the application's theme tokens; original repository type shapes and semantic colours are unchanged. No independent theme, font, button skin or extra UI library is introduced. Inspect the actual page at wide and narrow widths before merging, including keyboard focus, disabled actions, overflow and graph resizing.

Inspector navigation uses existing Bootstrap chevrons: left/right for selection history, down/right for expanded/collapsed relationship sections. Projects and Indexed code are compact drill-down rows with a quarter-rem gap before the trailing chevron, which is optically lowered by one pixel. Relationship direction is conveyed by text and graph edge colours, not decorative directional arrows in the inspector. Expansion state stays local to the current graph.
