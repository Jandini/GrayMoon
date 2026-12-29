# Dependency explorer

The Dependencies page answers what uses a repository, what it depends on, and why. It stops at projects: classes, methods and call graphs belong to the IDE and to CodeGraph. Everything comes from GrayMoon's own data (`WorkspaceProjectRepository`) for the selected context, and needs no code index and no Worker call. In a Feature it shows the repositories the Feature has, and a dependency counts only between two of them.

## Views

The page opens in **Levels**. The browser remembers the view the user picks (`graymoon-deps-view`), for every workspace.

- **Levels**: one band per dependency level, highest first, with the repositories wrapped into rows at normal text size. The Workspace repository has its own band on top; a repository without a level is in "No level". Lines are drawn only for the repository under the pointer or the selected one, to its direct neighbours: blue to what it uses, amber from what uses it. What it reaches through others stays visible, the rest is dimmed.
- **Neighbours**: the selected repository between what uses it and what it depends on. Without a selection it lists every repository to pick from.
- **Graph**: the drawn graph (Cytoscape and dagre). Nodes can be dragged; positions are stored in the browser per workspace and Feature, and **Reset** restores the automatic layout. A large workspace is hard to read here: dagre puts every repository of a level on one line.

The scope menu (Levels and Graph) shows all repositories, or one level with what it references directly. Search finds and selects, it never removes anything: matches are listed under the search box and highlighted, a click or Enter (the first match) selects one. Selecting a repository outside the scope sets the scope back to all.

`?level=<n>` opens the page at a level and `?repo=<id>` with a repository selected.

## The panel

Selecting a repository opens `DependencyInspector`. Its answers always cover the whole workspace, whatever the scope hides.

- **Used by** and **Depends on** list the direct neighbours. A row expands to everything behind that dependency: each project reference with its version (tests are marked and come last), generated packages, version files and a custom dependency.
- **Depends on indirectly** lists what is reached only through others. **Why?** names every direct dependency that leads there; all of them must go before the indirect one does.
- Previous and next walk the selection history. Escape or Close clears the selection.

## Implementation

- `WorkspaceDependencies.razor` loads the graph and owns the view, scope, search and selection. The views and the panel are in `Components/Dependencies`.
- `RepositoryDependencyExplorer` answers the questions from one loaded `RepositoryDependencyGraph` without a database.
- `RepositoryDependencyNode.DependencyLevel` is the level in the context the graph was read for: the shared link for the Workspace, `WorkspaceRepositoryContextStates` for a Feature. A Feature repository without a state row has no level; the Workspace's level is never shown instead.
- `GetRepositoryDependencyCausesAsync` is built from the same edge sets as the graph, so a pair has causes exactly when the graph has its edge. The panel calls it through `IScopedServiceExecutor`, because the page may be loading through the circuit's `AppDbContext`, and drops an answer that belongs to an earlier graph.
- `wwwroot/js/dependency-levels.js` marks the tiles (`data-relation`, which Blazor never renders) and draws the lines into the svg behind them. `wwwroot/js/cytoscape-graph.js` draws the Graph view, highlights what the page tells it and reports clicks.
- The colours of the repository types are in `wwwroot/css/dependency-types.css`. Cytoscape draws on a canvas and cannot read CSS variables: it repeats the type colours in its node styles, and `dependencyGraphTheme` resolves the theme tokens for it.
- `dependencyNodeBox` breaks a name in the Graph view into at most three lines that fit the node: after a separator, between PascalCase words, and inside a word only when the word alone is too wide. A diamond (tests) grows with its text. Cytoscape wraps only at whitespace, so a raw .NET name must not be used as a label.

## Tests

`node --test dev/dependency-explorer.test.cjs` covers the relations, highlighting, theme tokens and labels, and runs in the `test` workflow. `RepositoryDependencyExplorerTests`, `RepositoryDependencyCausesTests` and `ContextPageBindingDisciplineTests` cover the answers, the context scoping and the load order.
