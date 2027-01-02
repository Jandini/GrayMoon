# 01 - Product Model and User Workflows

## 1. Purpose of GrayMoon

GrayMoon is designed for development environments where one logical product is distributed across many Git repositories.

A typical Workspace may contain:

```text
shared libraries
NuGet packages
microservices
executables
test projects
infrastructure repositories
version/configuration repositories
```

Without GrayMoon, a cross-repository change often requires a developer to repeat the same work manually:

```mermaid
flowchart LR
  A["clone"] --> B["branch"]
  B --> C["update deps"]
  C --> D["restore"]
  D --> E["commit"]
  E --> F["push"]
  F --> G["wait packages"]
  G --> H["PR / Actions"]
  H --> I["merge / return"]
```

GrayMoon treats the repository collection as one coordinated Workspace.

Its purpose is not to replace Git or GitHub. It orchestrates them with knowledge of the Workspace dependency graph and persists enough state to present a coherent multi-repository view.

---

## 2. Core terminology

### Workspace

A Workspace is a named collection of repositories that belong together for development.

It owns:

```text
repository membership
workspace root
workspace profile (type, versioning, CI)
custom dependency declarations
configured files
version-file patterns
workspace-level settings
optional Workspace repository
```

Every Workspace repository has one main physical checkout under the Workspace root. A Workspace can additionally have Features, each with its own worktree checkout of every member repository.

### Workspace profile

Every Workspace has a profile made of three independent, persisted settings (`Workspace.Type`, `VersioningMode`, `CiProvider`, enums in `GrayMoon.Abstractions/Workspaces/`):

```text
Type            Basic | DotNetDependency (".NET Dependency")
VersioningMode  None  | GitVersion       ("Calculate versions with GitVersion")
CiProvider      None  | GitHubActions    ("GitHub Actions")
```

- **Basic**: Git repositories, branches, Features, pull requests, Changes and Files. No `.csproj`/NuGet discovery, no dependency levels, no generated packages, no dependency badges, no restore.
- **.NET Dependency**: adds .NET project and NuGet package discovery, dependency levels, dependency-aware update, package-aware (synchronized) push and `dotnet restore`.
- The axes are independent: a Basic Workspace may still calculate versions with GitVersion, and GitHub Actions is independent of GitHub being the source-control host.

The Workspace modal has tabs: Details (Name and Location), Type ("Workspace Type": ".NET Dependency" / "Basic"), Options (titled "Features"), Repo ("Workspace Repository") and Lock ("Repository Lock"). The tab panels share one height, the height of the tallest panel, so switching tabs does not resize the dialog. Picking a type sets the GitVersion and GitHub Actions defaults (`WorkspaceProfileDefaults.ForType`: .NET Dependency -> both on; Basic -> neither); the user may then override either. Use CodeGraph, shown on Options when the CodeGraph CLI is installed, is not changed by the type; below it is "Exclude build output (bin, obj)", which can be changed only while Use CodeGraph is ticked. The same dialog is Edit Workspace and Edit... in the context menu.

Behaviour never reads the persisted enums directly. `WorkspaceCapabilities` (derived, never persisted) turns the three values into flags such as `UsesRepositoryVersioning`, `DiscoversDotNetProjects`, `UsesDependencyGraph`, `UsesNuGetPackages`, `UsesDependencyAwareUpdate`, `UsesDependencyAwarePush`, `UsesPackageRestore` and `UsesCiIntegration`, and capabilities are resolved by Workspace id only. See 02 for the architecture.

Features inherit the profile of their Workspace; there is no per-Feature profile. Profile rules:

- Changing the type is refused while the Workspace has Features (same message as rename and root changes: "Rename and root changes are not possible while Features exist. Remove Features first."). Versioning and CI may change at any time.
- Basic -> .NET Dependency: discovery happens on the next Sync.
- .NET Dependency -> Basic: the .NET-derived state is cleared (`WorkspaceProfileTransition.ClearDotNetDerivedStateAsync`: projects, project dependencies, and the dependency level/dependencies/unmatched/repository-type fields on links and context states).
- Versioning off keeps persisted GitVersion values and `{@Repo}` version-file lines; they are treated as not applicable. CI off keeps persisted Actions rows.

### Feature

A Feature is a named, isolated working context inside a Workspace. Creating one runs `git worktree add` for every Workspace repository (or, when an AI agent creates it with `repositoryIds`, for these and the Workspace repository), on a new branch named after the Feature, starting from the commit the Workspace checkout is on. Worktrees live under `{Feature storage root}\{WorkspaceName}\features\{FeatureName}\{RepositoryName}`; when the Workspace has a Workspace repository, its worktree is the Feature root `{Feature storage root}\{WorkspaceName}\features\{FeatureName}` itself and the Source worktrees are nested in it.

A Feature lets a developer (or an AI agent) work on a cross-repository change without touching the main Workspace checkouts, and lets several such changes proceed side by side.

Feature lifecycle states (`WorkspaceFeatureLifecycleState`): `Creating`, `Ready`, `Removing`, `NeedsRepair`, and `CreatingScoped` for a creation with chosen repositories.

```mermaid
stateDiagram-v2
  [*] --> Creating : New Feature
  Creating --> Ready : every worktree created
  Creating --> NeedsRepair : a repository failed, Abort, or interrupted (reconciler)
  Ready --> NeedsRepair : worktree missing / untracked worktree under its root (reconciler)
  NeedsRepair --> Ready : Repair (Retry) or worktree found registered (reconciler)
  Ready --> Removing : Remove Feature
  NeedsRepair --> Removing : Remove Feature / Continue removal
  Creating --> Removing : Remove Feature (stuck create)
  Removing --> NeedsRepair : a repository removal failed, or interrupted ("Removal incomplete")
  Removing --> [*] : removed
  NeedsRepair --> [*] : Roll back
```

- A failed create writes Feature `LastError` "One or more worktrees failed to create." plus a per-repository error.
- `WorkspaceFeatureReconciler` runs when the Worker comes online (throttled): it marks a Feature stuck in `Creating`/`Removing` as NeedsRepair ("Interrupted while creating" / "Interrupted while removing"), marks rows whose worktree is not ready (folder missing, unknown to git, unfinished, unreadable) with the reason, and returns NeedsRepair rows to Ready when their worktree is finished. A `Pending` row (a repository that is still being added, or whose addition did not finish) stays as it is, with its reason: only the step that adds the repository, or Repair, finishes it. It never deletes worktrees or adopts untracked ones, and it leaves a Feature alone while its removal is still queued or running. A Feature left in `Removing` by a shutdown is marked the same way when GrayMoon starts.
- A terminal checkout of another branch inside a Feature worktree is drift, shown as a warning; it never moves a Feature to NeedsRepair.

The context selector lists every Feature with a friendly label (`FeatureSelectorPresentation`): Ready (no label), "Setting up...", "Removing...", "Needs attention", "Removal incomplete". Only Ready and NeedsRepair Features are selectable. A NeedsRepair Feature opens read-only (Sync, Push and Update disabled) with the banner "This Feature needs attention. Use Repair to continue." and a Repair button (section 22A). A `Creating` Feature still offers Remove (escape hatch for a stuck create); a `Removing` one does not.

### Context

Every Workspace page shows one context at a time:

```text
Workspace   the special context backed by the main checkouts (one per Workspace)
Feature     a context backed by that Feature's worktrees
```

The context is selected in the selector at the top of each Workspace page and is carried in the URL as `?context=<id>` (no value for the Workspace itself). Every page follows that value, so browser back and forward switch the context like the selector does. Internally it is a `WorkspaceFeatureContextId`, and every context-scoped operation receives it explicitly.

### Repository

A Repository is a Git repository discovered from a configured source connector, normally GitHub.

The same underlying Repository entity may be linked into a Workspace through `WorkspaceRepositoryLink`.

### WorkspaceRepositoryLink

This is the current Workspace-to-Repository membership record and, in today's implementation, also the main persisted projection of the repository's current checkout state for the special Workspace (Feature contexts use per-context state rows, see 03).

It includes data such as:

```text
GitVersion
BranchName
CheckedOutTag
DefaultBranchName
OutgoingCommits
IncomingCommits
DefaultBranchAheadCommits
DefaultBranchBehindCommits
BranchHasUpstream
DependencyLevel
Dependencies
UnmatchedDeps
RepositoryType
```

The dependency fields are only produced for .NET Dependency Workspaces.

### Workspace repository

A Workspace can name one of its imported GitHub repositories as its **Workspace repository**. It is optional and chosen in the Workspace modal (field "Workspace repository", with a `None` choice). A Workspace has at most one. Sections 4A and 4B describe the user workflows.

- The Workspace repository's working tree is the Workspace root folder itself. Source repositories stay in nested folders inside it and are ignored through a GrayMoon-managed section of the root `.gitignore`.
- It carries the Workspace definition, `graymoon.json` (section 4B).
- The Repositories page lists it first, under a "Workspace" header, with a Workspace badge, whatever its dependency level; in a flat (Basic) grid a "Repositories" header then precedes the Sources. In a .NET Dependency Workspace it takes part in the dependency graph like a Source repository: its own `.csproj` files (discovery skips the Source folders listed in `graymoon.json`, nested repositories and Git-ignored folders), version files and custom dependencies make it depend on Source repositories. It is always the top dependency level, so update and push reach it last, and nothing may depend on it: an edge into it (a Source `.csproj` reference, a version-file token or a custom dependency) is dropped.
- Enabling, disabling or changing it is refused while the Workspace has Features ("Cannot enable a Workspace repository while Features exist. Remove Features first." / "Cannot disable ..."), and refused up front when the Worker is unavailable or version-mismatched (`IWorkerBridge.GetUnavailableReason()`). Disabling removes the link only; files and `.git` stay on disk.
- A Feature is created in two phases: the Workspace repository root worktree first (its path is the Feature root), then the Source worktrees inside it. Removal and rollback take the Sources first and the root last.

### Project

A Workspace Project is a discovered `.csproj` or a generated/virtual package project. Projects exist only in .NET Dependency Workspaces.

Projects provide package identity, framework, project type, and package references used by dependency analysis.

### Dependency level

In a .NET Dependency Workspace, GrayMoon transforms repository dependency relationships into dependency levels. A Basic Workspace has no levels (the grid is a flat list).

Repositories in the same level can generally be processed in parallel.

Operations that must respect dependency order process one level before the next.

### Prepare Workspace

`Prepare Workspace` is the coordinated branch workflow for the main Workspace checkouts (section 7).

It creates a branch across the selected Workspace repositories and, only if every branch was created, optionally updates dependencies and pushes.

It is not a worktree Feature: it works on the main Workspace checkouts and is only offered in the special Workspace context.

### Return to Default

`Return to Default` safely moves selected Workspace repositories back to their default branches and cleans up the previous working branches according to explicit safety rules.

The safety logic is headless and shared:

```text
AnalyzeReturnToDefaultAsync
-> ReturnToDefaultPlan
-> explicit ReturnToDefaultOptions
-> ExecuteReturnToDefaultAsync
```

The UI and unattended/REST path use the same analysis.

---

## 3. Main application navigation

At the global level GrayMoon provides:

```text
Home
Workspaces
Repositories   (all repositories known from connectors, /repositories)
Connectors
Worker         (/worker)
Settings
```

On Repositories (`/repositories`), the name in the Repository column opens that repository on GitHub, the same way a repository name does on a Workspace's Repositories page.

Inside a Workspace the main navigation is (with Home above it):

```text
Repositories   (/workspaces/{id}; yellow dot while an operation runs)  always
Changes        (red dot when the selected context has uncommitted work)  always
Projects                                                 .NET Dependency only
Packages                                                 .NET Dependency only
Files                                                    always
Deps                                                     .NET Dependency only
Actions                                                  only when CI is enabled (follows CiProvider, not type)
```

The yellow dot on Repositories (`RepositoriesNotificationDot`) is shown while the Workspace has a running operation whose overlay is the Repositories page in any context (`WorkspaceJobKeys.IsRepositoriesOverlay`: the overlay key is `WorkspaceJobKeys.RepositoriesOverlayKey`, or that path plus `?context=` for a Feature's Fetch): every job started on that page (Update, Push, Sync, Fetch, Return to Default, pull requests, branches, ...) and the structural operations that report there (Create / Repair / Roll back Feature, enable the Workspace repository, remove an external worktree, the read only switches). It reads every running operation of the Workspace, since two contexts can each run one. Its tooltip is one line: the operation's progress message, then its level and CI results when the report has them ("Waiting for CI in 7 repositories | Level 5 of 7 | CI 3 passed"; the clocks are left out because a tooltip would show them stale). It follows the Workspace, not the Feature context: most of those operations hold the Workspace-wide lock and their overlay shows on Repositories in every context; a Fetch locks only its context and its overlay shows only there. It goes away when the operation completes, fails or is aborted; a Changes commit or a Git Changes scan does not show it. The catalog Repositories item has no dot.

Page availability has a single policy, `WorkspacePageAccess` (resolved by Workspace id, so a Feature context gets its Workspace's answer). The navigation hides unavailable pages. Navigating directly to one does not redirect: the page renders `WorkspacePageGate` with "Projects are only available for .NET Dependency workspaces." (same for Packages, Dependencies) or "CI is not enabled for this workspace." and a "Back to Repositories" link, and never runs its data queries.

### Repositories

The operational control plane.

This page combines current Git state, version state, dependency information, pull-request state, and action status.

It is the primary place from which users initiate coordinated repository operations.

The grid follows the profile (`WorkspaceGridPresentation`): the Version column only when versioning is on; dependency badges and level grouping only for .NET Dependency (otherwise a flat list); Update, Push Updated, Level Only and Update & Push only with dependency-aware update; Restore only with package restore. Without dependency-aware update the header shows a standalone "Update Files" action while a version file is out of date, and bulk "Merge PRs..." moves to the header Branch/Feature menu (there are no level headers to host it).

### Changes

The multi-repository Git Changes experience.

It provides:

```text
changed-file tree
staged / unstaged state
multi-selection
diff view
stage / unstage
discard
one adaptive Commit button (Commit Staged / Commit All)
optional push after commit
AI-generated commit message (section 18A)
```

### Projects

Displays discovered projects across the Workspace (.NET Dependency only).

Typical columns include:

```text
Name
Type
Framework
File
```

### Packages

Displays package-producing projects and matched package registries (.NET Dependency only).

Used to understand which Workspace projects publish packages consumed by other Workspace repositories.

### Files

Displays user-configured repository files that GrayMoon should track or version-manage. Available in every profile.

Supports file discovery, viewing, version-pattern configuration, and version updates.

### Deps

Visualizes the repository dependency graph (.NET Dependency only).

Dependencies come from more than `.csproj` references. GrayMoon can combine:

```text
PackageReference relationships
configured version-file token references
generated package relationships
custom user-declared dependencies
```

A `PackageReference` with no `Version` uses central package management: its version is the `PackageVersion` entry in the
nearest `Directory.Packages.props` inside the repository. The Worker reads it from there, rewrites that entry when
dependency versions are updated, and stages the file with the project when the update is committed.

### Actions

Shows GitHub Actions workflows for the current repository branches across the Workspace. Available only when the Workspace's CI provider is GitHub Actions.

Supports filtering, rerun/start behavior, cancellation where available, progress refresh, and logs.

---

## 4. Workspace creation and import

A Workspace has a name, a root path and a profile (section 2).

Repositories are selected from configured connectors. The Workspace modal and the Restore Workspace dialog share one repository picker (`RepositoryPicker`): a single searchable input with keyboard navigation and an attached Fetch action that refreshes repositories from connectors.

GrayMoon supports existing local repository layouts as well as repository creation/cloning through the Worker.

The App stores the Workspace configuration; the Worker inspects and modifies the local filesystem.

Important behavior:

- Workspace root is per Workspace.
- The global root setting acts as a default, not as the permanent source of truth for every Workspace.
- Repository membership is explicit.
- Save/import flows may take time because the Worker validates local repositories and obtains Git state.
- When the chosen root folder already is a Git repository whose origin matches an imported repository, the modal pre-selects it as the Workspace repository, and nested repositories found on disk are offered for import.

### Deleting a Workspace

A Workspace without Features is deleted after a normal confirmation. A Workspace with Features can also be deleted, but only after ticking an acknowledgement: "Removing this workspace loses track of its Features. Folders on disk are left in place." Deletion drops GrayMoon's tracking only; no worktree, branch or folder is touched.

---

## 4A. Workspace repository workflows

From the user's view a Workspace repository makes the Workspace itself a Git repository that can be shared and restored on another computer.

**Enable / adopt** (Workspace modal, pick a repository for "Workspace repository"). The Worker attaches the root folder:

```text
root already has .git with the same origin  -> adopted as is (when no commit is checked out, because an
                                               earlier attach stopped: finished as a fresh attach)
root has .git with a different origin       -> refused ("Root already has a different Git repository")
root is empty                               -> cloned into the root
root is non-empty without .git              -> git init, add origin, fetch, check out the default branch
                                               (an empty remote gives an unborn main)
```

Files already in the folder are never overwritten. A file that the repository also contains is kept as it is and shows in Changes as a modification against the repository's version; the save reports how many were kept and names the first ones.

The picker also offers the Workspace's own Source repositories, marked **Source**. Choosing one moves it: the repository is checked out again in the Workspace root and stops being a Source. Its earlier folder is left on disk and is no longer managed (it then shows as untracked in the Workspace repository); the dialog says so before the save and the result repeats it. When the attach fails, the repository stays a Source with all its state.

When the chosen repository will be set up (it is not the current Workspace repository), the Repo tab shows a **New Branch** field, prefilled with `graymoon/workspace-setup`. After a fresh attach GrayMoon creates that branch from the branch the attach checked out, checks it out, and only then writes `graymoon.json`, the managed `.gitignore` section and, when the definition has `"codegraph": true`, `codegraph.json`, so nothing is written on the default branch. An invalid name, or a name that already exists on the remote, stops the save before anything changes; an existing branch is never reused. A repository with no commits gets no setup branch (the files are written on its unborn branch), and neither does an adopted folder. A cloned repository that already has a `graymoon.json` keeps the repositories it lists, and every Source of this Workspace is added to it. An adopted repository's files are left untouched, and adopting imports the definition's version files. GrayMoon never commits these files and never pushes the setup branch; the files appear in Changes like any other edit, and the user commits and pushes the branch.

**Add, Import, Restore.** The Workspaces page has one split button. **Add Workspace** creates a new Workspace in a folder that does not exist or is empty; a folder with content is refused and the dialog points to Import. The chevron menu holds **Import from disk**, which turns a folder that is already there into a Workspace (from its own `graymoon.json` when it has one, otherwise from the repositories in it that GrayMoon knows, with a profile the user picks) without deleting, resetting or checking out anything in it, and **Restore from repository**. Details are in 05.

**Restore** (**Restore from repository** in the **Add Workspace** menu on the Workspaces page, dialog "Restore Workspace"). The user picks a GitHub repository; a preflight reads `graymoon.json` through the GitHub API from the branch chosen in the dialog's Branch field (the provider's default branch is preselected, so a setup branch can be restored before it is merged) and reports which repositories and connectors are missing on this computer. Restore stays disabled, and any previous preview is cleared, until that read finishes. Restore clones the Workspace repository into an empty root and checks out that branch, creates the Workspace with the profile from the definition, links the Source repositories it finds, merges the definition's version files into the database (file wins) and runs an initial Sync. A failure or cancellation before the Workspace is usable rolls everything back. A failed `.gitignore` or definition write afterwards is a warning on a successful restore, repaired later from the drift banner. Missing repositories are reported (as `owner/name`) and stay in the shared files as pending repositories (section 4B).

**Drift.** After a Sync that includes the Workspace repository (and after Workspace-repository checkouts or hook syncs in the special context), GrayMoon compares `graymoon.json` with the database. On a difference the Repositories page shows "Workspace definition on disk differs from this Workspace." with **Dismiss** and, unless only pending repositories differ, **Write Workspace definition to disk**. A missing or unreadable file also counts as drift; writing creates a missing one and refuses to replace an unreadable one.

The banner names the pending repositories with the reason, then the repositories the definition does not have ("The Workspace definition does not have X."), then the read only differences; one sentence names at most five. **Write Workspace definition to disk** adds the repositories the definition does not have and writes this Workspace's profile, read only state and connectors; it removes no pending repository. The button shows only after the page has compared, and only when something else than pending repositories differs. A connector that only pending repositories use is not something else. After the write the page compares again, so with a pending repository the banner stays without the button. When only that comparison fails, the message says so, and the files are written.

**A repository that arrives with the definition.** When a Sync or a Pull in the Workspace handled the Workspace repository and `graymoon.json` then lists a repository the Workspace does not have, GrayMoon tries to add it inside the same operation. A repository GrayMoon already knows is added at once. One it does not know is looked for with the repository fetch of the Repositories page, and the overlay shows "Fetching repositories..."; the fetch runs only when a connector for the repository's host is configured. A repository that is found is added as a Source with the read only state the file gives it, its version files are imported, the managed `.gitignore` section is rewritten and the repository is synced (cloned). The overlay names no repository in this step: it shows "Adding missing repositories..." and, while the added repositories are cloned, "Added x of y repositories..." (`WorkspaceIncomingRepositories.AddingMessage` / `AddedProgress`, which rewords the sync's own count). `graymoon.json` is not rewritten. What could not be added stays on the yellow banner with the reason: no active connector for the host, the connector reported an error or did not return the repository, a folder of that name is already in the Workspace, or a Feature exists (the repositories of a Workspace cannot change while it has Features). A pull or checkout made outside a GrayMoon Sync or Pull adds nothing; the banner then says "Sync adds ...". A repository that was not added is a pending repository: it stays in the shared files until a person removes it there (section 4B).

## 4B. graymoon.json from the user's view

`graymoon.json` (root of the Workspace repository) is the shareable Workspace definition. It holds:

```text
version             schema version (1)
workspace.profile   type / versioning / ci
connectors          GitHub connector URLs of the Source repositories
repositories        Source repositories by URL and connector, with an optional tag + commit pin
versionFiles        configured version files and their patterns (section 13)
codegraph           optional workspace-wide switch (section 22C)
ai                  optional, AI providers and models for commit/PR text (section 18A)
```

The Workspace name is the folder on this computer. It is not written to `graymoon.json`. A leftover `workspace.name` in an older file is ignored, and the next rewrite leaves it out.

- The file owns the repository list. A repository that it lists and this Workspace does not have is **pending**. Every write keeps its entry, its connector and its line in `.gitignore` and `codegraph.json`, whatever the reason is that it could not be added. It becomes a Source through Sync or Pull.
- The list changes only when a person changes it in GrayMoon: adding a Source adds its entry, removing a Source removes it, and writing from the drift banner or setting up a Workspace repository adds every Source that is missing in the file. Any other write (profile, read only state, CodeGraph) adds no repository and removes none. A Source that the file does not list, for example because it was removed on another computer, stays in this Workspace and is named on the banner. It has no line in `.gitignore` then, so Git shows its folder as untracked in the Workspace repository.
- Removing a Source changes the shared files first, before its Git hooks and its data in GrayMoon. When `graymoon.json` cannot be written, nothing is removed. When a later step fails, the message names the step: save again to complete the removal, or use "Write Workspace definition to disk" to add the repository to the file again.
- A file that cannot be read is never replaced, and `.gitignore` and `codegraph.json` are not written either: which repositories belong into them is not known.
- GrayMoon rewrites it when Source membership, the profile or the team's read only state changes, and when the user writes it from the drift banner. These rewrites keep the `versionFiles` of an existing file as they are; only the Versions page changes them, after it compared them with the database (section 13).
- `codegraph`, `ai` and tag pins are file-owned: rewrites keep them and drift ignores them. Drift compares only repositories, connectors and profile; it also ignores a leftover name and `versionFiles`, which the Versions page compares itself.
- When the Workspace repository is synced in the special context, its `versionFiles` are imported into the database (file wins); entries of repositories not in this Workspace are skipped on import and preserved on write.
- When a Source repository is checked out on a tag in the special context, the tag and its commit are pinned in the file (not committed); leaving the tag through GrayMoon clears the pin. A fresh clone of a pinned Source is checked out at the pinned commit.
- The read only state of Source repositories and the default for new ones are database-owned and compared by drift. For a read only repository on a branch the file also records `branch` and `commit` (file-owned, like a tag pin); a fresh clone is checked out on that branch at that commit.
- Nothing machine-local (the Workspace name, paths, IDs, credentials, the pinned AI provider) is ever written.

The full schema and write rules are in 03.

---

## 5. Repository synchronization

Workspace synchronization refreshes GrayMoon's knowledge of each local repository.

A full repository sync may:

```text
ensure repository exists
clone if needed
configure Git safe-directory handling
fetch refs and tags
run GitVersion                     (only when versioning is on)
determine branch/default branch
calculate incoming/outgoing commits
calculate divergence from default
determine upstream state
discover projects                  (.NET Dependency only)
refresh branches/tags
install/update GrayMoon Git hooks
persist resulting state
```

The UI is persistence-first: pages normally render SQLite state instead of running Git synchronously during rendering.

A failed clone stays failed: the row shows "not cloned" (or "error" for a failed fetch of an existing clone) with a short sanitized reason, never in sync. When GitHub requires SAML SSO authorization for the token, the row says so in one line ("GitHub SSO authorization required for ORG.", `GitHubSsoAuthorization.BuildSsoRowText`) with an "Authorize SSO" link to the validated GitHub organization or enterprise SSO page and Retry (the per-repository Sync). What to do is said once per connector and authorize page in a red banner above the grid, `Connector "x" uses a token that needs to be authorized.`, with **Authorize** on the right when GitHub gave the page (`GitHubSsoBanners`, built by `GitHubSsoBanner.Build`). The same banner appears when a GitHub API call for one of the Workspace's organizations was refused, with **Check again**, which repeats the refused request and removes the banner once it succeeds. Without an authorize page the banner says what to do (`GitHubSsoAuthorization.BuildSsoExplanation`, the only home of that text).

---

## 6. Branch workflows

### New Branch

GrayMoon can create a branch across Workspace repositories.

The branch operation can use a selected base and coordinates state persistence after checkout.

When a repository already has a local branch of that name, GrayMoon checks that branch out as it is and creates nothing. The chosen base is not used there, so the branch may be older than the user expects. GrayMoon says so in a warning that names the repositories, for New Branch, Create Branches and Prepare Workspace alike.

### Switch Branch

GrayMoon can switch repositories to a common branch.

Common branch computation intentionally ignores incompatible states such as repositories pinned to tags. Read only repositories and repositories without commits are not asked either: a branch is listed when every other repository has it. A read only repository is switched along with the others when it has the branch, and stays where it is when it does not.

Individual repositories can also be switched independently. Branch lists carry ownership badges: a branch checked out by a Feature or by another worktree cannot be checked out here.

### Tags

Repositories can be checked out at tags.

A tagged repository is considered pinned/read-only for many write operations.

GrayMoon records:

```text
CheckedOutTag
HasNewerTag
```

and blocks inappropriate push/update/commit workflows until the user returns to a branch.

### Read only repositories

A Source repository can be read only in a Workspace (in code: a reference repository, `WorkspaceRepositoryLink.IsReference`). GrayMoon still fetches, pulls and syncs it and reads its projects for the dependency graph, but never commits, pushes or updates it. The Workspace repository is never read only.

- **This computer or the team.** With a Workspace repository, every lock choice is this computer's by default and is stored in `graymoon.local.json`, which Git ignores; the team's state is in `graymoon.json`, which the user commits. This computer's choice wins; "Use shared" removes it. The Lock tab says how many repositories are set on this computer, shows a problem with that file (unreadable, tracked by Git, or a lock still pending its check) above the buttons, and has a separate "For the team:" row (Lock All, Unlock All and "New repositories locked") whose confirmation previews how many entries of `graymoon.json` change and how many repositories keep their own setting here. Without a Workspace repository there is only one state, kept in the database. Data model 03, section 4B.
- **Where it is set.** Edit Workspace's Lock tab is "Repository Lock": Lock All and Unlock All (regular buttons with a padlock) and the switch "New repositories are locked as read only" (the default for repositories added later; it changes no existing repository). Lock All and Unlock All ask in a dark gray callout that sits in space the dialog already has, so the dialog does not grow. The switch does not show a loading overlay. One repository is changed with the Lock / Unlock button in the Switch Branch dialog. Lock All and Unlock All apply immediately; they are not part of Save. Details on that dialog are labeled Workspace Name and Workspace Location.
- **Turning it on is checked.** GrayMoon inspects the Workspace checkout and every Feature worktree of the repository. Unpushed commits, or a branch whose upstream state cannot be read, refuse the change for all selected repositories and nothing is written. Uncommitted changes are a warning only. Turning it off needs no check. The loading overlay says "Making N repositories read only..." and then "Made X of Y repos read only" (or "writable" when unlocking). It counts repositories and does not name one.
- **What the user sees.** A padlock after the repository name on Repositories, in the Switch Branch dialog title and in the Changes tree. The commits badge of a read only row offers pull only. Actions on all repositories leave read only repositories out and report only how many, for example "Skipped 3 🔒 read only repos." (Switch Branch for all repositories is the exception: it switches a read only repository that has the branch); an action on one named repository is refused with "Repository is read only.".
- **Pull.** A pull is fast-forward only and never pushes. A branch with local commits is refused.
- **Changes.** A read only repository is never committed. Staging, unstaging and discarding one named repository still work; Stage All, Unstage All, Discard All and Commit leave it out. A repository on a tag is treated the same way in Changes (padlock, never committed, left out of actions on all repositories), because a commit on a tag checkout has no branch to be pushed from.
- **Features.** A read only Source joins a new Feature as a snapshot: a detached worktree at the commit the Workspace checkout had, with no Feature branch. Every checkout in a snapshot is refused. A Source made read only later keeps its existing Feature branches; the flag stops the writes.
- **Search and lists.** The search box takes `ro:yes` and `ro:no`. The Workspaces list has a Read only column (None, Some, All).
- **Definition file.** The state, and for a read only repository the branch and commit it is at, are written to `graymoon.json` (version 2) and applied by Restore Workspace. See 03, section 4A. With no Workspace repository, Edit Workspace says the read only state and those commits are not recorded in a definition, and that restoring the Workspace on another computer needs a Workspace repository.

A repository archived on the provider is a different state: the provider decided it, and only Push reads it (a push of an archived repository is left out of a bulk push and refused for one repository). Edit Workspace and the Switch Branch dialog suggest making an archived repository read only. GrayMoon asks the provider whether a repository marked archived still is, when the Repositories page opens and before a push.

### Update branch from default

GrayMoon can update a current working branch from the repository default branch.

The user sees divergence and conflict results per repository.

New Branch, Switch Branch to another branch and Return to Default are Workspace-only; inside a Feature the branch rules of section 22B apply.

---

## 7. Prepare Workspace workflow

Prepare Workspace is a coordinated multi-repository workflow on the main Workspace checkouts.

```mermaid
flowchart TB
  A["choose repositories, branch name and options"] --> B["create branches in parallel (hooks suppressed, state synced inline)"]
  B --> G{"branch gate: every selected repo on the new branch?"}
  G -- "no" --> S["stop: nothing else runs, created branches are kept"]
  G -- "yes" --> M{"mode"}
  M --> M1["branches only"]
  M --> M2["Update only"]
  M --> M3["Push only (page runs its normal push)"]
  M --> M4["Update + Push (two lanes)"]
```

- **Branch gate.** A repository counts as failed when it reported an error, was never targeted, returned no result, or ends on an unknown or different branch. Any failure (or zero targeted repositories) stops the workflow with "Prepare Workspace stopped: branches could not be created in all selected repositories. No dependency updates or pushes were started." The branches already created stay; there is no rollback. An empty selection stops with "Prepare Workspace stopped: no repositories were selected."
- **Update + Push** runs as two lanes (`UpdateAndPushOrchestrator`): the update lane updates level by level and hands each finished level to the push lane, which pushes it (and waits for its packages) while the update continues with the higher levels. The overlay shows one combined progress: the latest lane report, with its level and wait as labeled fields (05 section 28). Registries are matched once before any level for package ids the plan already requires. An unmatched package whose producer is not in this run refuses the pipeline up front: the run falls back to the sequential update followed by the synchronized push, and if that is not possible either, asks "Continue with normal push?" before pushing (Prepare Workspace and REST use the same operation and the same approval). A package this run will publish is not a reason to refuse. After the level that publishes it is pushed, and before the next level starts, only the still-unmatched ids are matched again (`SyncRegistriesForPackageIdsAsync`). Ids that already have a registry are not looked up again. The Packages page Sync still scans every package.
- **When a push fails mid-run.** The update does not carry on to the end. It finishes the level it is on and stops there, and the closing message names the failed level, what is committed locally but not pushed, and where the update stopped, for example "Push stopped at level 2: Timed out waiting for package dependencies ... Level 3 is committed locally but not pushed. The update stopped after level 3." The same text is on the failed level's callout. Nothing is rolled back: the local commits stay, and Push Synchronized continues from them. A push-lane error that used to appear only as an exception after the whole update now reports the same way.
- **A failed package restore is a warning, not a stop.** After a pushed level, a `dotnet restore` that fails shows "Package restore failed for <repo>: <reason>" on that repository and in the job terminal, and the next level still starts. When that is the only problem the run ends as done with a warning (`OperationResult.Warnings`, `Success` true): a toast says "Push finished, but package restore failed in N repositories." and the API answers 200 with a `warning` field. A failed push next to it is still a failed run.
- **Package wait is registry-based and CI-agnostic.** The push lane waits for a level's packages by asking the package registry whether each required package@version exists (WorkspacePushService, window PushWaitDependencyTimeoutMinutesPerDependency per package, never shortened below the time already left). A required package that still has no registry is part of that wait: each poll asks every active NuGet connector whether the package id exists, stores the first connector that has it, and from then on confirms the version on that connector only. When the wait ends and a missing package still has no registry, the level stops with "Synchronized push could not continue: N required package mapping(s) have no registry. Check the NuGet connector configuration and token." When every missing package has a registry but the version never appears, the timeout names the missing packages and asks the user to run Push Synchronized again. A registry request that fails in transit (connection error, request timeout) does not stop the level: it is asked again on the next poll, and if the wait still times out the message ends with the last registry error. GrayMoon does not depend on GitHub Actions or any CI product: the package may be built and published by any tool. The CI terminal shown during a push is display only and never influences the wait.
- The last Update / Push failure per Workspace context is kept in WorkspaceOperationOutcomeStore (written by the operation facades) and shown, while the Repositories page has that context selected, as a result card in the bottom-right message corner ("Push stopped", with when it started), so a failure that happens after the user left or reloaded the page is still visible. The card lists the level errors and then names up to three failed repositories with the first line of their error; the rest are counted. Closing the card clears the stored failure and the row errors. A push, pull or undo push of a repository that is not on a branch (detached HEAD, for example commits made on a tag checkout outside GrayMoon) fails with "Not on a branch (detached HEAD): commits made here belong to no branch and cannot be pushed. Create a branch from the current commit, or checkout a branch, then try again."; GrayMoon reports it and does not repair it.
- The operation deliberately suppresses hook-driven races while it is making coordinated changes.

It is designed to turn a many-repository branch preparation into one intentional action.

---

## 8. Dependency discovery and graph

Dependency discovery runs only in .NET Dependency Workspaces. A Basic Workspace produces no projects, levels, generated packages or dependency badges.

GrayMoon discovers `.csproj` projects and package references through the Worker.

For each project it can persist:

```text
project name
project file path
project type
target framework
PackageId
PackageReference relationships
matched package connector
```

The graph is then mapped from projects to repositories.

Dependency sources include:

1. project package references;
2. configured file tokens;
3. generated/virtual package relationships;
4. custom repository dependencies.

```mermaid
flowchart LR
  Csproj["csproj PackageReference"] --> Graph["Workspace dependency graph"]
  FileTok["file-config tokens"] --> Graph
  Gen["generated package edges"] --> Graph
  Custom["custom repo dependencies"] --> Graph
  Graph --> Levels["dependency levels"]
  Levels --> Push["ordered push / update"]
```

The graph drives:

```text
repository ordering
dependency levels
update planning
push planning
package waiting
dependency mismatch badges
```

---

## 9. Dependency update workflow

GrayMoon compares dependency versions used by a repository with the current GitVersion of the referenced Workspace repositories.

When updates are required, GrayMoon can:

```text
refresh project state
calculate required package/version changes
update project references
update configured version-file lines
commit resulting changes
process repositories in dependency order
```

Update never runs `dotnet restore`; restore runs after each pushed level during synchronized push, or from the manual restore actions.

In a Workspace without dependency-aware update (Basic), Update only rewrites configured version files, in one group.

Repositories pinned to tags are protected from write operations.

The workflow is designed to make dependency/version synchronization deterministic across a multi-repository Workspace.

---

## 10. Push and synchronized push

A normal push operates on repositories with:

```text
outgoing commits
or
a branch without upstream
```

In a Basic Workspace push is plain Git: repositories are pushed in parallel with no levels, no package wait and no restore.

In a .NET Dependency Workspace synchronized push is the more important orchestration path.

Conceptually:

```text
Level 1
  push package-producing repositories
  wait for required package versions to appear

Level 2
  push dependent repositories
  wait as required

Level N
  continue
```

This prevents downstream builds from starting before the package versions they reference are actually available. The CI run watch during push is used only when the Workspace's CI provider is GitHub Actions.

Connector credentials are passed at runtime. GrayMoon does not persist credentials into repository Git configuration.

---

## 11. Pull and commit synchronization

GrayMoon tracks:

```text
IncomingCommits
OutgoingCommits
BranchHasUpstream
```

and uses that state to guide pull/sync/push decisions.

If incoming commits exist, the appropriate operation synchronizes the local branch before blindly pushing outgoing changes.

Operations can run across a repository or a dependency level.

---

## 12. Undo Push

GrayMoon can undo outgoing commits across applicable repositories.

The user chooses whether to keep the reverted changes in the working tree.

A branch that is on the remote is reset to its `origin` ref. A branch that was never pushed (a new Feature branch, for example) has no such ref: it is reset to the commit where it left the branch its outgoing commits are counted against - the Feature's parent branch (here or on the remote, whichever it left later), otherwise the default branch. When it has merged both lines of a parent branch that differs here and on the remote, there is no single such commit, and the undo is refused. Undo never pushes and never contacts the remote. In a Feature, a repository that is part of it but has no usable worktree is left out, and the answer names it with the reason.

The operation is safety-sensitive and updates persisted repository state afterward.

---

## 13. Configured files and version patterns

Users can add arbitrary files from Workspace repositories to GrayMoon's file catalog. This works in every profile.

A configured file stores:

```text
repository
relative path
display file name
optional version pattern
```

Version patterns reference Workspace repositories through tokens:

```text
{@Repo}          the repository's GitVersion (requires versioning)
{@Repo:branch}   the repository's current branch
{@Repo:commit}   the repository's current commit
```

With versioning off, the Files dialog rejects a `{@Repo}` token ("requires repository versioning (GitVersion) to be enabled for this workspace") and existing `{@Repo}` lines are skipped.

GrayMoon can validate a file against the expected repository versions and update the file when needed.

The file system remains Worker-owned.

Configured-file references also contribute dependency relationships to the Workspace graph (.NET Dependency only). Interpreting a `.csproj` version file as a generated NuGet package is also .NET Dependency only.

When the Workspace has a Workspace repository, version files are stored in `graymoon.json` too (section 4B), so a restored Workspace gets them back. When `versionFiles` on disk differ from the Workspace (edited outside GrayMoon), the Versions page shows a banner with **Reload from disk** and **Keep GrayMoon's version**, and saving a configuration, removing a configured file and Update wait for that choice.

---

## 14. Projects, packages, and generated packages

All three exist only in .NET Dependency Workspaces.

### Projects

Physical `.csproj` projects discovered from the checkout.

A project is classified as Test (a test package reference, also when it is a program), Executable (`Exe`/`WinExe`), Service (`Microsoft.NET.Sdk.Web`), then Package or Library. It is a Package when its effective `IsPackable` is true, or when `IsPackable` is unset and it has a non-empty `PackageId`; `IsPackable=false` makes it a Library even with a `PackageId`. The values are read from the project and its nearest `Directory.Build.props`/`.targets` without MSBuild evaluation (details in 03).

### Packages

Projects with package identities that can be matched to configured package registries.

### Generated/virtual packages

GrayMoon can model packages that are produced by CI or configuration even when there is no normal physical package-producing `.csproj` in the checkout.

Generated package rows participate in dependency and push planning and are protected from deletion by normal physical project reconciliation.

---

## 15. Pull requests

GrayMoon persists PR state for the current branch of each Workspace repository.

It can:

```text
discover current PR
create PR
create PRs for multiple repositories
refresh mergeability/check state
merge
close
update title
generate PR title and description with AI (section 18A)
```

The repository grid displays PR state without requiring a fresh GitHub query for every render.

PR state is reconciled when branch state changes.

PR state comes from GitHub by head branch name, so a PR created or merged from any machine or tool is recognized. The PR's base branch is not compared with where the branch started.

In New Pull Request the default target is the branch the head was created from (`PullRequestBaseResolver`, also used by `gm_pull_request_create`): in a Feature its parent branch (the branch the Workspace was on when the Feature was created), in the special Workspace the recorded branch baseline of a branch GrayMoon created (Prepare Workspace, New Branch), never the head branch. When that parent branch is not on the remote (it was never pushed), nothing is preselected and the row asks "Push {parent} first": GrayMoon never opens such a pull request to the default branch on its own. A branch with no recorded parent defaults to the default branch. **Apply all** on a target-menu row sets that branch on every repository that has it and is not using it as the head.

---

## 16. Merge workflow

The merge dialog combines remote GitHub state and local Workspace state.

It can show:

```text
GitHub checks
review state
mergeability / conflict status
allowed merge methods
changed files
local uncommitted changes
unpushed commits
incoming commits
```

The dialog may link to the Actions page with a repository filter.

After merge, users can optionally continue into Return to Default for the Workspace.

---

## 17. GitHub Actions

Available only when the Workspace's CI provider is GitHub Actions (section 2).

The Actions page retrieves and persists workflow state for the current repository branch.

Capabilities include:

```text
status filters
text/repository/workflow search
run workflow
rerun
rerun failed
abort/cancel where supported
bulk operations
grouping by dependency level with run/re-run per level
view logs
adaptive polling
targeted refresh after repository synchronization
```

In a .NET Dependency Workspace the grid is grouped under the same headers as the Repositories grid (Workspace repository, levels from the highest down, No dependencies), and each header menu runs or re-runs the workflows of that group only. See `05-user-capability-reference.md`.

Workspace setting `ExcludeAiWorkflows` controls whether AI-driven workflows are included in the operational grid/status accounting.

---

## 18. Git Changes

Git Changes is a Workspace-wide source-control page.

It is designed to feel immediate while still being correct across many repositories.

Capabilities include:

```text
staged and unstaged groups
repository/file tree
multi-selection
search
change statistics
Monaco diff
stage/unstage
discard
adaptive Commit button
optional push after commit
AI commit message
copy path
keyboard shortcuts
Activity map of commits and uncommitted files
files and diffs of each commit, read only
```

The page is one view. At the left are the files, at the right the **map** or an open file, and below both the timeline. The map plays the commits of the checked-out branches of the shown context as changes to repositories, folders and files, with the files that are not committed yet marked on it. The timeline decides what the whole page is about: at **Now** the left side has the commit box and the uncommitted files with Stage, Unstage and Undo; at a commit it has the files of that commit, read only. An open file follows the timeline. Three buttons show or hide the side panel, hide the page header, and switch between the map and the file. See `09-branch-activity.md`.

There is one Commit button. It reads "Commit Staged" when any repository has staged content (commits only what is staged) and "Commit All" otherwise (stages everything, then commits) (`WorkspaceCommitModeHelper.ResolveOfferedMode`). Commit Staged is yellow with black text, Commit All is blue. The mode is captured when the button is rendered, never re-inferred at click time. The button is joined to an AI provider segment and a chevron menu; the menu's "On Commit" header holds "Generate commit message" (starts ticked, until you change it) and "Push committed" (starts unticked). Both are remembered per Workspace across a reload, F5 or Ctrl+F5, until GrayMoon restarts. Ctrl/Cmd+Enter triggers only the Commit button.

A nested, non-ignored Git repository shows as one "untracked folder" row with no diff and no stage or undo actions.

The page reads a persisted SQLite projection.

The Worker owns Git status scanning, diff generation, mutations, and filesystem watchers.

The projection stores every changed path for the selected context. Small inventories open fully expanded from one read. Large ones open summary-first with repositories collapsed, load folder children page by page on expand, render through a virtualized list, and filter with a paged server-side search; every path stays reachable. Precise types, services and scale behavior are in `07-git-changes-projection-and-tree.md`.

---

## 18A. AI-generated commit messages and PR text

GrayMoon can write a commit message or a pull-request title and description with a local AI CLI: Claude (`claude`), Codex (`codex`) or Grok Build (`agent`, which replaced Cursor Agent). The Worker runs the CLI as the signed-in user; the App never runs git or an AI CLI.

- **Provider selection.** The AI segment shows the pinned provider. Choosing a provider in the menu only pins it for this Workspace on this machine (never written to `graymoon.json`) and never generates. Choosing the provider that is already pinned removes it until another is pinned. The menu lists only providers the Worker can run; a CLI that is not installed is omitted. Which CLIs are installed comes from the startup host check, so opening Changes or New Pull Request does not probe them. When none are available, the menu (Changes and New Pull Request) shows "No AI agents available", which opens the Worker page to install one, or gives the reason when an installed CLI cannot be used (`AiMenuEmptyItem`). Providers and models may be listed in `graymoon.json` `ai.providers`; otherwise defaults apply.
- **Commit message (Changes).** Clicking the provider segment writes one shared commit message for exactly what the Commit button would commit, and only fills the message box. That write keeps going if you leave Changes, reload, or switch between a Feature and the Workspace, and both can be written at the same time. Each context keeps its own message, so the text written for a Feature is there when you come back to it. Cancel stops only the context on screen. With "Generate commit message" ticked, a provider pinned and the box empty, Commit first writes the message, with no lock, so the Repositories page and other work stay usable while the AI runs; the message lands in the box, then the commit job starts, commits, and pushes if "Push committed" is ticked; Changes shows a strip with the log of the work from the click, through the write and the commit, and the log shows the message (never the prompt). The commit includes only the repositories the message was written for: a repository that got changes while the AI wrote is left uncommitted and named ("... changed while the commit message was being written - left for the next commit."). If generation fails or is cancelled, nothing is committed. A typed message is always committed as typed.
- **PR text (New Pull Request).** The same selector sits on the dialog's tab bar. It writes one title and one Markdown description shared by every PR; each repository compares its head with the target selected in the Branch tab, never silently the default branch. The title and description are remembered per Workspace and Feature context, so closing the dialog, leaving Repositories or reloading (F5 / Ctrl+F5) keeps them, until every PR of a Create succeeds or both fields are emptied. Closing the dialog does not stop a write; its text, suggestion or error is there the next time the dialog opens for that context. Only Cancel stops it. Create and Push & Create are unchanged.
- **Apply policy** (`AiTextApplyPolicy`). Text goes straight into the field only if the field was empty at the click, was not edited meanwhile and the scope (changes, or the head/base pairs) did not move. Otherwise it is offered as a suggestion with Replace, Copy and Dismiss and the reason.
- **All or nothing.** If any repository cannot be compared (missing target ref, no merge base, no commits ahead, conflicts), nothing is generated and the message names the repositories.
- **Evidence.** Staged mode reads HEAD vs index only; All mode reads HEAD vs the working tree plus untracked files (respecting `.gitignore`). PR mode compares `merge-base..head` against `origin/<selected base>` without fetching and excludes uncommitted changes. PR mode also sends the branch history: the first line of every commit (merges left out), oldest first, with its size; dependency update commits (subject starting `chore(deps)`, as Update and Push writes them) are left out of the whole history when any repository has another commit, and the coverage line says how many; fixups fold into their commit, a commit and its revert both drop out, and a workspace commit made in several repositories is one line naming them. Commit messages are written so that their first line summarizes the whole commit, which is what makes that history useful. Collection never mutates a repository; sensitive files, links, and files that a link leads to outside of the repository are never read, and secrets are redacted. One prompt under a fixed token budget, one provider call per click.
- A provider failure stays inside the AI control as one redacted line; Commit and Create keep working.

Architecture and provider command lines are in 02 and 04.

---

## 19. Hook-driven state updates

GrayMoon writes Git hooks into managed repositories so state can update even when Git is changed outside the GrayMoon UI.

Hooks include:

```text
post-commit
post-checkout
post-merge
pre-push
reference-transaction   (branches created or deleted outside GrayMoon; git 2.28+)
```

The hook calls the local Worker HTTP listener.

The Worker gathers the required repository state and sends a synchronization notification back to the App, which attributes it to the special Workspace or the Feature whose worktree it came from.

This is how an IDE or command-line Git operation can update GrayMoon without the user pressing Refresh.

The hooks are removed again when GrayMoon stops managing a folder: Remove Workspace, removing a repository from a Workspace, disabling the Workspace repository, a Source repository that becomes the Workspace repository (its old folder), and a rolled-back restore or import. Only files that carry GrayMoon's marker are deleted, and a hook of the user's own that GrayMoon had renamed to `<name>.replaced-by-graymoon` at install is renamed back. Removing a Workspace is refused while it has Features, needs a connected Worker, and stops with the repository and file named when a folder cannot be cleaned; nothing is removed from GrayMoon in that case. Import from disk hooks the repositories again through its Sync. Hooks left behind by a Workspace removed with an older GrayMoon stay on disk: the Worker drops their notifications (the App answers that the Workspace does not exist) and never deletes a hook on its own.

---

## 20. Return to Default

Return to Default is a cleanup workflow for the main Workspace checkouts. It is hidden and refused in a Feature context ("Return to Default is a Workspace action."); a Feature is cleaned up with Remove Feature instead.

The shared preflight analyzes:

```text
current/default branch
tag state
commits ahead of default
upstream presence
pull request state
whether explicit destructive confirmation is required
```

The UI then asks for appropriate choices such as remote branch deletion or force deletion where the current policy permits it.

Execution is separate from analysis.

A branch delete that fails (the remote refuses it, or Git will not delete the local branch) does not stop the return: the repository still ends on its default branch. GrayMoon then shows a warning that names the repository and the branch that is still there, instead of reporting a plain success. Repositories that were left out because they are on a tag or read only are named as information.

This pattern is important for automation because safety logic is not owned solely by the modal.

---

## 21. Typical end-to-end development flow

A common GrayMoon workflow (.NET Dependency Workspace) is:

```text
1. Open Workspace
2. Synchronize current repository state
3. Prepare Workspace on a coordinated branch
4. Make code changes in external tools
5. Observe Git Changes update through watchers/hooks
6. Update dependency/package versions
7. Commit (optionally with an AI-written message)
8. Push in dependency order
9. Wait for package publication
10. Create PRs
11. Monitor GitHub Actions
12. Merge
13. Return repositories to default branches
```

In a Basic Workspace steps 6 and 9 drop out and push is a plain parallel push.

GrayMoon's product value is the coordination between these steps, not any single Git command in isolation.

---

## 22. Feature workflow

A Feature runs the same flow in isolated worktrees:

```text
1. Open Workspace (special context), make sure it is on the commit to start from
2. "+" in the context selector -> New Feature -> name (also the branch name)
3. GrayMoon creates one worktree per repository and selects the new Feature (a Feature an AI agent creates through MCP is not selected)
4. Open the Feature in an IDE or terminal (Desktop "Open in..." flyout, or the paths directly)
5. Work, commit, update dependencies, push from the Feature context as usual
6. Create PR (the target defaults to the branch the Workspace was on when the Feature was created)
7. Merge
8. Remove Feature ("-" in the selector or Feature menu -> Remove Feature)
```

**Create, from the user's view.** The name is validated on every keystroke (valid Git branch name and safe Windows folder name, see 05). On Create GrayMoon checks for a duplicate name (case-insensitive), refuses a name that nests with an existing Feature (`NestedFeatureName`: one name is the other plus `/`, such as `team` and `team/login`, because one folder would contain the other's worktrees and Git cannot hold both branches), finishes any leftover pending-delete folder of the same name, refuses (`FeatureFolderExists`) when anything already exists at the Feature's folder path, even an empty folder or one made by hand (Worker `CleanupFeatureFolder` with `checkOnly`, read only), reads every repository's HEAD, and refuses with an "X of Y" list when the branch already exists in some repositories. It then records the Feature (Creating, one pending row per repository) in one transaction, creates the Workspace repository's root worktree first, then the Source worktrees in parallel, seeds the Feature's projections from the Workspace (versions arrive from each new worktree's first GitVersion run), marks the Feature Ready and selects it. Any repository failure, or Abort, leaves it in NeedsRepair. An Abort before the Feature is recorded creates nothing and is not an error: Create returns `CreateFeatureResult.CancelledCondition`, the dialog stays open with the name and only a "New feature was cancelled." toast is shown. The overlay runs the whole create; see 04 for the pipeline.

**Versions from default inside a Feature.** When versioning is on and a repository's Feature PR is merged, Sync in the Feature replaces that repository's version with the GitVersion of its `origin/<default>` tip (no checkout), so Update Dependencies writes default-branch versions into higher levels. This is why a Feature needs no per-level Return to Default.

**Remove Feature.** The dialog opens at once from what GrayMoon has stored and can be confirmed as it is: clean folders are removed, and a folder with uncommitted changes, a lock, an unfinished merge, a commit no branch holds, another repository inside it, or a folder whose content GrayMoon cannot account for is kept and listed in the result, with nothing discarded. "Review details" checks every worktree live through the Worker and refreshes PRs once; it then shows each authorization checkbox only when its risk exists, and Remove is enabled only when every shown box is ticked:

```text
"Permanently discard uncommitted changes in N repositories"         dirty, staged or conflicted worktrees
"Delete local Feature branches that have commits not in the
 default branch (N)"                                                branch ahead of default, no merged PR
"Unlock and remove N locked worktrees"                              locked worktrees
```

Plus "Delete local Feature branches" (on by default when any exists) and "Delete remote Feature branches" (on by default when any Feature branch was pushed; otherwise "No remote Feature branches to delete (this Feature was never pushed)."). A remote branch is deleted with a lease: it is refused if the remote tip moved since analysis. Remove is disabled while any repository's disk state is unknown (Worker not connected or inspection failed). A read only repository or one on a tag is no risk for being on commits outside the default branch while it is still on the commit the Feature was created with. Removal judges the Feature branch itself, so a drifted checkout's other branch is reported as kept.

Where changes would be discarded, the dialog lists the files first; ignored files are deleted with a folder without being listed, and the dialog says so.

After confirming, the user is returned to the special Workspace view and the removal runs in the background (`FeatureRemovalQueue`, up to 4 Features at once, others queued); the outcome arrives as a toast on whatever page is open, with a per-repository report. Sources are removed first, the root last. The main Workspace checkouts are fetched and never switched. They are pulled only when "Pull changes into the Workspace" is ticked in the dialog, which it is when GrayMoon recorded at least one pull request for the Feature and every one is merged: then each checkout that is behind is pulled on the branch it is on, before anything is removed, and nothing is pushed. A checkout that cannot be pulled is left as it was and named with its reason, and the Feature is removed all the same. Once every worktree is unregistered the Feature folder is always handed to the Worker's `CleanupFeatureFolder`, also when the Feature has no Workspace repository row and no worktree reported leftovers, so GrayMoon's own files outside every worktree (`codegraph.json`, `.codegraph`, `.graymoon`) do not keep the folder and block the next Create of that name. Any other file or folder there keeps the Feature folder, and the message says so. If some files are still in use, the Feature is removed anyway and its folder is marked pending deletion and cleaned up later in the background, without asking the user. GrayMoon never inspects or ends other programs that use the Feature (apart from CodeGraph's own processes, section 22C).

Git checks each repository again at the moment its worktree is removed. "Discard uncommitted changes" covers only the repositories the dialog listed with uncommitted work; a repository that was clean in the dialog and has changes by then is skipped with "changed since the check, run Remove again." and keeps its worktree, the other repositories are still removed, and the Feature shows as needing attention until Remove is run again. A removal interrupted by closing GrayMoon is shown as "Interrupted while removing" on the next start and can be continued.

Constraints:

```text
Feature name must be a valid branch name not already present in any Workspace repository
Feature names are unique per Workspace, case-insensitive
New Feature gives every Workspace repository a worktree (no repository picker); the base is always the current Workspace.
  An AI agent can create a Feature with some of them and add others later (gm_feature_create with repositoryIds,
  gm_feature_add_repositories). A repository the Feature does not have is in no list there and is not an error
repositories on a tag get a detached worktree at that tag
uncommitted Workspace changes are not carried into the Feature
while Features exist: no rename or root change, no type change, no adding repositories or other
  change of the Workspace's repositories. The Repositories dialog says a Feature has worktrees of the
  repositories of this Workspace, so that list cannot change until the Feature is removed. What a failed
  creation left counts as a Feature too. Enabling and disabling the Workspace repository is also refused
deleting a connector or fetching repositories never removes a repository a Workspace or Feature uses
a Workspace with Features can be deleted only after the acknowledgement in section 4
the Branch-menu actions Prepare Workspace, New Branch, Switch Branch and Return to Default are Workspace-only
```

### 22A. Feature recovery

A NeedsRepair Feature shows "This Feature needs attention. Use Repair to continue." and a Repair button that opens the Feature Status dialog (`FeatureStatusPanel`) with each repository's state and error:

- **Repair** (`RepairFeatureAsync`): re-runs worktree creation for repositories that are Pending or NeedsRepair and for Ready ones whose worktree is no longer finished (creation is idempotent, finished ones are skipped), then seeds projections once every member is Ready. A repository that is still being added and fails again is named, and the Feature is Ready without it.
- **Roll back** (`RollbackFeatureAsync`): removes the worktrees and branches that were created, non-force; refused while a folder has uncommitted work or was not finished. It never deletes the default branch or the branch of the primary checkout. Sources first, root last. The Feature folder is then deleted, or marked pending deletion when files in it are still in use, so the same name can be created again.
- **Continue removal**: shown instead when an earlier removal did not finish ("Removal incomplete"); repair is not offered then.

### 22B. Feature branch rules

A Feature keeps every repository on its Feature branch (the Feature name), or detached at its tag when the repository is tag-pinned. The rules are enforced service-side for the dialogs, REST and bulk paths (`FeatureBranchPolicy` / `IFeatureBranchGuard`):

- Creating a branch is refused ("A Feature keeps every repository on its Feature branch. To work on another branch, create another Feature or use the Workspace.").
- Switch Branch hides New Branch, blocks other local and remote branches, shows the own branch as "This Feature", and allows tag checkout only for tag-pinned repositories.
- Return to Default is refused. Fetch, branch delete, set upstream and Update Branch from Default stay available; delete warns that branches are shared by the Workspace and all Features.
- A read only Source is held as a snapshot (detached at the commit the Feature was created from, no Feature branch). Every checkout in it is refused ("Repository is a read only snapshot in this Feature."), and Remove Feature treats an unchanged snapshot as nothing to lose.
- A repository moved off its Feature branch outside GrayMoon shows an "off feature branch" badge; clicking it opens Switch Branch with "Return to Feature branch". Drift is a warning only.

### 22C. Optional CodeGraph integration

`"codegraph"` in `graymoon.json` is the workspace-wide switch. When it is `true`, GrayMoon maintains `codegraph.json` in the Workspace repository (its `include` lists the folder of every repository in `graymoon.json`, since they are Git-ignored there). The managed `.gitignore` section always lists `/.codegraph/`. `false` turns that maintenance off and hides the New Feature checkbox. An absent property leaves the maintenance off. `"codegraph"` in `graymoon.local.json` overrides the switch on this computer only (03, section 4B): it decides the index (Create and Repair Feature, Workspace settings), but it never makes GrayMoon maintain `codegraph.json` as the shared switch does. An index build for a Feature is separate: Create Feature (when an index was asked for) and Repair Feature (effective switch on) write `codegraph.json` in the Feature root only, from the `graymoon.json` of that Feature, before the index starts and whatever the shared switch says. The main checkout is not changed.

In Edit Workspace, Use CodeGraph shows where its value comes from ("Set on this computer" or "The team's setting") and saves for this computer unless "Save for the team" is ticked; Add Workspace saves for the team. Turned on here while the Workspace repository has no `codegraph.json`, no index is built and Save says the team setup is required.

**Exclude build output (bin, obj)** is one setting per Workspace, `"codegraphExcludeBuildOutput"` in `graymoon.json` or, for this computer, in `graymoon.local.json` (local wins). CodeGraph indexes a repository listed in `include` although its `.gitignore` leaves build output out, so the setting decides about `**/bin/` and `**/obj/` in `exclude` of `codegraph.json`: `true` adds them, `false` removes them, and with no value in either file `exclude` stays as it is. The patterns cannot be edited in the dialog. With no stored value the tickbox is unticked; ticking Use CodeGraph then ticks it, and a save that changes neither stores nothing. That tick does not come when the setting could not be read. When the value stored at the save is not the one an untouched tickbox showed (the save attached a Workspace repository that has a value, or a file changed), the save stops before it writes a CodeGraph setting, says so, and the dialog shows the stored value; only a click replaces a stored value. "Save for the team" stores the shown value in `graymoon.json` and removes this computer's value. A save for this computer stores a value the person changed in `graymoon.local.json`, and only when it differs from the team's. CodeGraph has no personal file, so a save for this computer also changes the two patterns in an existing `codegraph.json`, which Git tracks, and the dialog says so. A save with Use CodeGraph unticked changes neither the setting nor `exclude`. After a failed save both tickboxes show what is stored. From a Feature, only the `codegraph.json` of that Feature changes. An existing index follows at the next CodeGraph sync.

Workspace settings (Edit Workspace, and Edit... at the bottom of the context menu) edit this switch on the Options tab when the CodeGraph CLI is installed. Saving a ticked box writes `"codegraph": true` and, when the Worker says the Workspace folder has no index yet, starts `codegraph init` there. The overlay offers Background, which stops only the watching; the build continues. An index that is already there does not open the overlay. Unticking writes `"codegraph": false` and does not delete an index. With no Workspace repository, Save says the switch lives in the Workspace definition and needs a Workspace repository, and does not claim the flag was stored. CodeGraph is not a host prerequisite; the same install check is `HostInfoRead.IsCodeGraphInstalled`.

Creating a Feature does not require that switch. When the CodeGraph CLI is installed, the New Feature dialog shows **Create CodeGraph index**, ticked by default, even when the Workspace has no Workspace repository and no `graymoon.json`. Unticking it skips the index for that Feature even when the switch is on. An explicit `"codegraph": false` hides the box.

- At the end of Create, when the box is ticked, and at the end of Repair when the switch is on, the Worker starts `codegraph init` in the Feature root in the background. The overlay shows its output with a Background button instead of Abort; Background stops only the watching, the build continues and the operation completes.
- At the start of Remove and Roll back, before any worktree goes, GrayMoon stops a running build, ends the CodeGraph processes recorded in the Feature's `.codegraph` folder (typically an AI tool's MCP daemon that keeps the database open), runs `codegraph uninit` and deletes `.codegraph` if that fails. Files of `.codegraph` that are committed in the Workspace repository (CodeGraph's own `.gitignore`) are put back afterwards, so removing the index never leaves the Feature with an uncommitted change. This runs even when the switch is off, because a ticked box can leave an index behind, and a leftover index blocks removing the worktree.
- Every CodeGraph failure is logged and never fails the Feature operation. One is also shown: when the `graymoon.json` of the Feature is there and cannot be read, no index is started, the Feature is ready, and "The CodeGraph index was not started: graymoon.json of this Feature could not be read (...)." stays in the message corner after Create, or in the Feature Status dialog after Repair. CodeGraph is never required by a Workspace profile. The Worker page's Host tab shows its version when installed, and otherwise its install command (`npm i -g @colbymchenry/codegraph` when the Worker found Node.js on the host, else CodeGraph's Windows installer, which brings its own Node.js runtime); GrayMoon Desktop's Install Now installs it with the other missing tools.

### 22D. Known gaps

- A Feature can only be based on the current Workspace checkout; other bases are reserved in the model but refused.
- The bulk New/Switch Branch dialog has no worktree-occupancy awareness, so a bulk switch can fail for a branch held by a Feature.
- There are no Feature endpoints in the REST API; REST acts on the special Workspace only.
- The drift banner offers at most Write and Dismiss; there is no diff review. Of a drifted `graymoon.json` only an added repository is applied to the Workspace (by the next Sync or Pull); a removed repository, the profile, connectors and read only state are not, and a Feature-proposed `graymoon.json` is never applied.
- The Workspace repository must be an imported GitHub repository; there is no local-only Workspace repository.
