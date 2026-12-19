# Dependency explorer

The Dependencies page shows how repositories and their .NET projects depend on each other. It stops at projects: classes, methods and call graphs belong to the IDE and to CodeGraph. Both graphs come from GrayMoon's own data (`WorkspaceProjectRepository`) for the selected context, and need no code index and no Worker call.

## What the user can do

- Hover: highlight direct incoming (amber) and outgoing (blue) edges.
- Select: open the inspector, walk relationships, change direction and depth, and go back and forward through the selection history.
- Focus: hide unrelated nodes without moving them or saving positions. Overview puts the previous viewport back; after a window resize it fits the graph instead.
- Path: set a starting node, select a destination, and find the shortest directed dependency path in the current graph.
- Projects: open the projects of the selected repository with their direct neighbours in other repositories. **Repositories** goes back with the same selection and zoom.

Counts and paths cover the graph on screen, which a filter or search may have reduced.

## Implementation

- `WorkspaceDependencies.razor` loads the data and passes it to `wwwroot/js/cytoscape-graph.js`, which owns selection, focus, paths and the inspector. These never call the server, except for opening a project graph.
- `ProjectDependencyGraph.ForRepository` selects the projects by repository id. Repository names are not unique.
- The project graph and the page load share the scoped `AppDbContext`, so both run through `PageContextBinding.RunLatestAsync`. A context switch during a project load runs the context's load next, and the project result is dropped.
- Only the repository graph saves node positions. The project graph never writes them.
- Node colours and shapes show the project type; a repository shows its repository type.
- `dependencyNodeBox` breaks a name into at most three lines that fit the node: after a separator, between PascalCase words, and inside a word only when the word alone is too wide. A longer name ends with `...`; the inspector shows it in full. A diamond (tests) grows with its text. Cytoscape wraps only at whitespace, so a raw .NET name must not be used as a label.
- Cytoscape draws on a canvas and cannot read CSS variables, so `dependencyGraphTheme` resolves the theme tokens for it.

## Tests

`node --test dev/dependency-explorer.test.cjs` covers paths, theme tokens and labels, and runs in the `test` workflow. `ProjectDependencyGraphTests`, `PageContextBindingTests` and `ContextPageBindingDisciplineTests` cover the selection of projects and the load order.
