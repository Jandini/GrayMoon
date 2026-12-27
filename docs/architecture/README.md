# GrayMoon Current Architecture

**State documented:** GrayMoon with worktree-backed Features, Workspace profiles (Basic and .NET Dependency), the Workspace repository (`graymoon.json`) and a local-only workspace name, CodeGraph on New Feature, central package versions, AI-generated commit/PR text, the Documents page (markdown catalog and reader), Worker auto-update, the Git Changes projection/tree pipeline, and Branch Activity  
**Code baseline reviewed through:** `94f308c0bbd335e2590e0f2854cf91f1c8f4b953`  
**Runtime:** .NET 10, ASP.NET Core / Blazor Server, EF Core 10, SQLite, GrayMoon.Worker .NET 10

This folder is the current-state architecture reference for GrayMoon. Proposals and design notes for work not yet built live in `docs/todo/`; once shipped, their behavior is folded into these documents.

The purpose is to answer four questions for a developer joining the project:

1. What problem does GrayMoon solve?
2. What can a user do with it today?
3. How are those capabilities implemented?
4. What architectural rules must be preserved when GrayMoon evolves?

A Workspace has one main checkout per repository (the special **Workspace** context) and zero or more **Features**. A Feature is a named set of `git worktree` checkouts, one per Workspace repository, on a branch of the same name. Every Workspace page shows one context at a time. Sections that still say "the Workspace" without qualification describe the special Workspace context.

## Reading order

Read these documents in order:

1. [01 - Product Model and User Workflows](01-product-model-and-user-workflows.md)  
   Why GrayMoon exists, its terminology, Workspace profiles, its pages, the Workspace repository and `graymoon.json` from the user's view, AI commit/PR text, Feature lifecycle and recovery, and the main end-to-end workflows.

2. [02 - System Architecture](02-system-architecture.md)  
   Process boundaries, project layout, service layering, connectors and token handling, Workspace capabilities, the App/Worker version lock, Worker Git/AI services and the repository access broker, REST/Application boundaries, and Desktop integration.

3. [03 - Data Model and Persistence](03-data-model-and-persistence.md)  
   SQLite ownership and the numbered migration steps, Workspace fields, the `graymoon.json` schema and ownership rules, projects/packaging/dependencies, PR/Actions/Git Changes persistence, file configuration, secrets, and Feature context tables.

4. [04 - Runtime Communication and Concurrency](04-runtime-communication-and-concurrency.md)  
   App-Worker SignalR and job pools, the repository access broker, operation locking, the Sync pipeline, Feature create/remove/reconcile internals, hook install and hook-driven synchronization, Git Changes watchers, Worker caches, browser broadcasts, polling, and cancellation.

5. [05 - User Capability Reference](05-user-capability-reference.md)  
   A page-by-page and operation-by-operation reference of current user functionality and the code paths behind it, including Features, local network security and AI generation.

6. [06 - Developer Extension Guide](06-developer-extension-guide.md)  
   Rules for adding or changing functionality without violating GrayMoon architecture, plus the list of known gaps and open review findings.

7. [07 - Git Changes Projection and File Tree](07-git-changes-projection-and-tree.md)  
   End-to-end Changes inventory: Worker status scan, SignalR snapshot push, SQLite projection, circuit load, tree builder and render path, and current scale behavior and limits. Unbuilt scale follow-ups live in `docs/todo/ideas/git-changes-large-changeset-scale.md`.

8. [08 - Dependency Explorer](08-dependency-explorer.md)  
   The Dependencies page: repository and project graphs, selection, focus and paths, how labels fit their nodes, and what the page leaves to the IDE.

9. [09 - Branch Activity](09-branch-activity.md)  
   The map of branch commits and uncommitted files on the Git Changes page, its playback, camera, search and file walk, the review of a commit, and what the browser keeps.

The companion Desktop shell is documented in `GrayMoon.Desktop/docs/architecture/` in the sibling repository.

## GrayMoon in one paragraph

GrayMoon is a control plane for a set of Git repositories. A Basic workspace is git only. A .NET Dependency workspace discovers projects and package relationships, calculates dependency levels, and updates, restores, and pushes in that order, including versions kept in `Directory.Packages.props`. Both profiles share branch operations, pull requests, GitHub Actions, and multi-repository Git Changes. GrayMoon.App owns orchestration and persisted state. GrayMoon.Worker (the Worker, executable `graymoon-worker`) runs on the developer machine and owns all local Git and filesystem work. The App must not touch local git.

## The most important architecture rule

GrayMoon is a two-process system:

```mermaid
flowchart TB
  subgraph AppSide["GrayMoon.App"]
    UI["UI / Blazor"]
    Orch["Orchestration"]
    DB["SQLite"]
    GH["GitHub / connectors"]
    Hub["WorkerHub + WorkspaceSyncHub<br/>(+ DesktopNotificationHub in Desktop mode)"]
  end

  subgraph WorkerSide["GrayMoon.Worker"]
    Git["Local Git"]
    FS["Filesystem"]
    GV["GitVersion"]
    GC["Git Changes"]
    Hooks["Hook listener"]
    Restore["dotnet restore"]
  end

  UI --> Orch
  Orch --> DB
  Orch --> GH
  Orch --> Hub
  Hub <-->|"SignalR"| Git
  Hub <--> FS
  Hub <--> GV
  Hub <--> GC
  Hub <--> Hooks
  Hub <--> Restore
```

GrayMoon.App must not directly operate the developer's local repositories.

## Current Workspace model

```mermaid
flowchart TB
  WS["Workspace"]
  SC["Workspace context<br/>(main checkouts under RootPath)"]
  F1["Feature context 'feat-x'<br/>(worktrees under ManagedFeatureStorageRoot\\feat-x)"]
  A["RepoA"]
  B["RepoB"]
  A1["RepoA worktree"]
  B1["RepoB worktree"]
  WS --> SC
  WS --> F1
  SC --> A
  SC --> B
  F1 --> A1
  F1 --> B1
```

Each `WorkspaceRepositoryLink` represents membership plus the persisted checkout projection of the special Workspace context. Each context, including the special one, also has its own per-context projection rows keyed by `WorkspaceFeatureContextId` (see 03, section 22).

Important current derived state includes:

```text
GitVersion
current branch or checked-out tag
incoming / outgoing commits
divergence from default branch
upstream state
dependency level and mismatch counts
project count / repository type
pull request state
GitHub Actions state
Git Changes status
configured-file mismatch state
```

These observations are tracked per context. Operations always receive an explicit `WorkspaceFeatureContextId`; the selected context is carried in the page URL (`?context=<id>`; a bare Workspace URL falls back to the remembered selection, then the special Workspace).

## Core user surfaces

A Workspace exposes:

```mermaid
flowchart LR
  Repos["Repositories"]
  Changes["Changes"]
  Projects["Projects"]
  Packages["Packages"]
  Versions["Versions"]
  Deps["Deps"]
  Actions["Actions"]
  Repos --- Changes
  Repos --- Projects
  Repos --- Packages
  Repos --- Versions
  Repos --- Deps
  Repos --- Actions
```

The Repositories page is the main operational dashboard. The remaining pages provide focused views over source control, project/package discovery, configured files, dependency relationships, and GitHub workflow state.

## Core workflows

GrayMoon's differentiating workflows are:

- Workspace profiles (Basic Git-only vs .NET dependency, optional GitVersion and GitHub Actions) that gate pages and workflows;
- an optional Workspace repository whose `graymoon.json` makes the Workspace definition portable and restorable;
- coordinated Workspace branch preparation;
- dependency-aware updates across many repositories;
- synchronized push ordered by dependency level;
- package availability waiting before downstream pushes;
- configured version-file validation and update;
- multi-repository Git Changes;
- Branch Activity: the history of the checked-out branches of a Workspace or Feature, read in the background and kept in the database;
- AI-generated commit messages and pull request text through locally installed CLIs (Claude, Codex, Grok Build) run by the Worker;
- PR creation and merge across repositories;
- live GitHub Actions visibility;
- hook-driven local state synchronization;
- worktree-backed Features that run the same workflows in parallel, isolated checkouts.

## Documentation policy going forward

This folder is a **current-state reference**, not a historical archive. The repository README is the developer entry point, `AGENTS.md` holds build commands and coding rules (`CLAUDE.md` only imports it), and `docs/todo/` holds proposals that are not built yet.

When functionality changes:

- update the relevant document here in the same change as the code;
- do not add design, prompt, plan, review or analysis documents anywhere under `docs/` (or the workspace root);
- record still-open problems in the "Known gaps" section of the relevant document (06 section 24 collects the cross-cutting ones), and remove them when fixed;
- write current behavior only - no "was", "used to", PR numbers or plan unit ids;
- cite these documents by file name from code comments and `AGENTS.md`.

The goal is one coherent description of what GrayMoon is now.
