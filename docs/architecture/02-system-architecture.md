# 02 - System Architecture

## 1. High-level architecture

GrayMoon is a distributed local-development application with a strict App/Worker boundary.

```mermaid
flowchart TB
  Browser["Browser / WebView2"]
  Browser -->|"Blazor Server circuit"| App

  subgraph App["GrayMoon.App"]
    UI["UI and page orchestration"]
    Appl["GrayMoon.Application implementations"]
    SQLite["SQLite / EF Core"]
    Conn["GitHub and registry connectors"]
    REST["REST API"]
    WorkerHub["WorkerHub /hub/worker"]
    SyncHub["WorkspaceSyncHub /hubs/workspace-sync"]
    DesktopOpt["optional DesktopNotificationHub /hubs/desktop"]
  end

  subgraph Worker["GrayMoon.Worker"]
    GitCmd["Git CLI + in-process LibGit2Sharp"]
    GitVer["GitVersion"]
    Filesys["filesystem"]
    Discover["project discovery"]
    Dotnet["dotnet restore"]
    GitChg["Git Changes"]
    Watch["file watchers"]
    Ai["AI CLI runner"]
    HookL["local hook listener"]
  end

  App <-->|"SignalR"| Worker
  Worker -->|"HTTP + Worker secret: /repos/{id}/connector, /workspaces/{id}/capabilities"| App
```

This separation is foundational.

GrayMoon.App in Docker mode cannot assume access to the developer's local repository paths.
GrayMoon.App is deployed in one of two mutually exclusive modes. In Docker it runs as the web app only and is reached from a browser. With GrayMoon.Desktop, the App is always started by Desktop as a child process on loopback and runs alongside it; Desktop never connects to a Docker-hosted App.

| Mode | Address | Database |
|---|---|---|
| Docker | `http://<host>:8384` | `/app/db/graymoon.db` (mounted volume) |
| Desktop | `http://127.0.0.1:8384` | `%LocalAppData%\GrayMoon\Data\graymoon.db` (Desktop passes the connection string) |

Code that only runs in Desktop mode (`/hubs/desktop`, `DesktopNotificationHub`, native launch and "Open in") may assume that the App and Desktop share one machine, one user and a loopback address. Code that Docker mode can reach may not, and does not depend on Desktop: a send through `IHubContext<DesktopNotificationHub>` reaches no one there. `Program.cs` decides the mode from the `--desktop <pipe-name>` argument (the local `isDesktopMode`; there is no service or setting to ask).

GrayMoon.Worker (the Worker, packaged as `graymoon-worker`) runs on the developer host as the signed-in user and performs operations against the real working copies. In Docker mode it is the only GrayMoon process on the host, so everything that needs host tools (git, GitVersion, `dotnet`, AI CLIs, `codegraph`) runs there.

The App and the Worker are a version-locked pair (section 9A).

---

## 2. Solution projects

`GrayMoon.slnx` contains eight projects, all under `src/`:

```text
GrayMoon.App             Blazor Server web app (ASP.NET Core)
GrayMoon.Worker          host-side worker (.NET tool / Windows Service / systemd)
GrayMoon.Application     application-facing operation contracts
GrayMoon.Abstractions    App-Worker wire contracts, hub method constants, profile enums
GrayMoon.Common          shared helpers used by App and Worker
GrayMoon.App.Tests
GrayMoon.Worker.Tests
GrayMoon.Common.Tests
```

### GrayMoon.App

`src/GrayMoon.App`

Responsibilities:

```text
Blazor Server UI
application-service implementations
orchestration
SQLite persistence
GitHub API interaction
connector management and token protection
Workspace capabilities (profiles) and CI provider seam
AI generation orchestration (never runs an AI CLI itself)
background jobs
browser notifications
REST endpoints
Worker command coordination and version lock
Desktop-mode integration
```

The App must not run local Git directly. In `Services/Features` it must not touch the disk either: `GrayMoon.App.Tests/Conventions/FeaturesDiskAccessArchitectureTests` fails on `Directory.`, `File.` or `Path.Exists(` in any file there except `WorkspaceContextPathResolver.cs`.

### GrayMoon.Worker

`src/GrayMoon.Worker`

Responsibilities:

```text
host-side Git (CLI processes and in-process LibGit2Sharp reads)
GitVersion
filesystem reads/writes
project discovery and packaging resolution
restore
Git Changes status/diff/mutations and file watchers
Git hooks and the local hook listener
worktree create/inspect/remove and Feature folder cleanup
CodeGraph init/watch/uninit (codegraph CLI)
Git evidence collection and AI CLI execution
Worker command execution
```

It is published as a Native AOT exe (`PublishAot` in `GrayMoon.Worker.csproj`) and supports console/service hosting. The host needs no .NET runtime: the Worker download is `graymoon-worker.exe` (Linux: `graymoon-worker`), the native Git library (`git2-*.dll`, `libgit2-*.so`) and `appsettings.json`. Native AOT has no JIT and no reflection over types the compiler did not see, so JSON goes through the generated `WorkerJsonContext`, facts read from any request or response go through the interfaces in `Jobs/CommandContracts.cs`, and the trim and AOT analyzer warnings are build errors. It reads repositories in process with `GrayMoon.LibGit2Sharp`, a build of LibGit2Sharp from the fork `Jandini/libgit2sharp` that marshals its buffers back under AOT (the upstream package returns nothing there, without an error); `dev/Test-LibGit2SharpAot.ps1` compares the two runtimes. Native AOT cannot be compiled for another operating system: the Windows exe is built on Windows (the App's `PublishWorkerBundle` target, and `dev/Build-WindowsWorkerZip.ps1` for the Docker image), the Linux exe in the Dockerfile. `dev/Test-WorkerAot.ps1` publishes the exe and runs `AotWorkerSmokeTests` against it, because the unit tests run on the normal runtime. The Test workflow (`test.yml`) runs those proofs in `libgit2-aot`, `worker-aot` and `worker-aot-linux`, always on a tag or a manual run and otherwise only when their inputs changed (`dev/AotCiPlan.ps1`, checked by `dev/Test-AotCiPlan.ps1`). The two Worker jobs run for a change in the Worker, `GrayMoon.Abstractions`, `GrayMoon.Common`, `GrayMoon.Worker.Tests`, `dev/Test-WorkerAot.ps1`, `GitVersion.yml` or `dotnet-tools.json`. `libgit2-aot` runs for a change in the AOT probe, its script, the Worker project file (it holds the `GrayMoon.LibGit2Sharp` version) or the Worker folders the probe calls (`Abstractions`, `Models`, `Services`). All three run for a change in `test.yml` or a root build file. The changed files are taken against the nearest ancestor commit that has a successful Test run of a push or a manual run, not against the commit before the push, whose Native AOT jobs may have failed; when the runs cannot be read or there is no such ancestor, the jobs run. So a successful Test run of a push, a tag or a manual run means the Native AOT inputs of its commit are proven. GitHub counts a skipped job as passed, so Desktop's wait for the Test run is unchanged. A new .NET SDK or a new version of a floating package (`10.0.*`, `GitVersion.MsBuild` `5.12.*`) with none of those files changed is caught at the next such change, tag or manual run. At start it refreshes `PATH` from the user environment (`Platform/Windows/HostEnvironmentPath.RefreshProcessPath`) so tools installed after the service was registered are found.

Service hosting comes from `Microsoft.Extensions.Hosting.WindowsServices` (Windows Service) and `Microsoft.Extensions.Hosting.Systemd` (Linux). `System.CommandLine` parses the command line of the exe (`WorkerCli.Build()`) and nothing else; Worker operations are `ICommandHandler<TRequest, TResponse>` classes dispatched by name. `run` is the default verb.

CLI verbs (`Cli/Handlers`):

```text
run
install
uninstall
start
stop
```

Worker commands are registered in `Cli/Handlers/RunCommandHandler.cs`; `Services/CommandDispatcher.cs` maps the command names to them. The newer names are constants in `GrayMoon.Abstractions/Worker/WorkerHubMethods`; the older ones (`SyncRepository`, `PushRepository`, `StageGitChanges`, ...) are string literals in the App and the Worker. Besides the sync, branch, push, file, version, restore and Git Changes commands, the set includes worktree commands (`ListGitWorktrees`, `CreateGitWorktree`, `RemoveGitWorktree`, `InspectWorktree`), Feature folder cleanup (`CleanupFeatureFolder`, `SweepPendingFeatureFolders`), `HoldWorktreeHookSyncs` (holds the Checkout syncs of new worktrees until Create Feature releases them), `GetGitVersionAtDefaultTip`, `GetGitVersionAtBranchPoint` (the parent branch version at a branch point, for effective versions; main pool, read only), Workspace repository commands (`AttachWorkspaceRepository`, `DiscardWorkspaceRoot`, `WriteRepositoryFile`, `PrepareLocalSettingsFile`: whether Git tracks or ignores `graymoon.local.json`, and on request its local exclude in the common Git folder; it never untracks or hides a file), CodeGraph (`InitCodeGraph`, `WatchCodeGraphInit`, `UninitCodeGraph`), AI (`CollectGitEvidence`, `GetAiProviders`, `GenerateAiText`), `SelfUpdate` and `GetHostInfo`. Internal service structure is in sections 10A to 10C.

Worker path contract: a Workspace command names the Workspace repository with `WorkspaceCommandRequest.WorkspaceRepositoryName`, and `WorkerRepositoryPaths.Resolve` maps that name to the Workspace root instead of `{root}\{name}`. The App builds these payloads through `WorkerWorkspaceArgs(WorkspaceRoot, WorkspaceFolderName, WorkspaceRepositoryName)`; `WorkerSendSiteGuardTests` fails any anonymous App payload that carries `workspaceRoot` and `repositoryName` without `workspaceRepositoryName`. `WriteRepositoryFile` writes through a temp file plus move, rejects absolute, `..` and `.git` paths, and supports `onlyIfChanged`.

### GrayMoon.Application

`src/GrayMoon.Application`

This is the application-facing contract assembly.

It does not reference `GrayMoon.App` (only Abstractions and Common). The implementations live in the App, most of them in `src/GrayMoon.App/Services/Application/`.

It contains:

```text
IWorkspace*Operations
OperationProgress
OperationResult (with the typed OperationOutcome: per target, per step, reason codes)
operation DTOs
automation-friendly contracts
Workspaces/WorkspaceCapabilities + IWorkspaceCapabilitiesResolver
Ai/IWorkspaceAiGenerationOperations
```

`GrayMoon.Application/Features` holds the Feature context contracts:

```text
WorkspaceFeatureContextId            execution identity (readonly record struct)
IWorkspaceFeatureOperations          create / repair / analyze remove / remove Feature
IWorkspaceFeatureContextResolver     special Workspace context, context info
IWorkspaceContextPathResolver        repository path for a context (main checkout or worktree)
IWorkspaceHookContextAttributor      repository path -> context for hook and watcher notifications
IWorkspaceSelectedFeatureContextService   last selected context (navigation only)
IWorkspaceExternalWorktreeOperations  clean up non-Feature worktrees
IWorkspaceOperationLock              hierarchical structural/context lock
```

Most `IWorkspace*Operations` methods take an explicit `WorkspaceFeatureContextId`.

Blazor pages and REST endpoints should use this boundary instead of reaching directly into orchestration internals where a suitable application operation exists.

This layer is also the seam for automation. The MCP server (section 14A) reads through the query side today; its mutation tools are not built yet.

### GrayMoon.Abstractions

`src/GrayMoon.Abstractions`

Shared App-Worker contracts: request/response DTOs, `WorkerHubMethods`, `WorkspaceCommandRequest`, `RepositoryOperationCapabilities`, and the profile enums (`WorkspaceType`, `WorkspaceVersioningMode`, `WorkspaceCiProvider`).

### GrayMoon.Common

`src/GrayMoon.Common`

Shared utilities and domain helpers, including:

```text
process/command-line helpers (CommandLineService, BoundedProcessRunner)
Git change models
filter/search expression parsing
common Git models and URL identity (RepositoryUrlIdentity)
graymoon.json manifest model (Manifest/WorkspaceManifest)
AI prompt building and answer parsing (Ai/AiPromptBuilder, AiGeneratedTextParser, evidence redaction)
log redaction (LogSafe)
```

### Test projects

There is one test project per production assembly that holds logic: Common, Worker and App.

The standard development contract is:

```text
dotnet build GrayMoon.slnx
dotnet test src/GrayMoon.Common.Tests/GrayMoon.Common.Tests.csproj
dotnet test src/GrayMoon.App.Tests/GrayMoon.App.Tests.csproj --filter "(FullyQualifiedName~.Tests.Sync.|FullyQualifiedName~.Tests.Conventions.)&Category!=Slow" -- RunConfiguration.TreatNoTestsAsError=true
```

The tests use xUnit 3 on VSTest. The App and Worker tests are in area folders, and a developer runs the areas of a change; the last line is the example for `Sync`. CI runs every test. The commands for the Worker and the rules are in `AGENTS.md`, sections "Commands" and "Test setup conventions".

---

## 3. UI architecture

GrayMoon uses interactive Blazor Server components.

The router (`Components/Routes.razor`) is static; each page declares its own interactive render mode and is a root component of the circuit. A navigation is a server render of the new page followed by one parameter update of the page's root component. A page's query-string values travel in that same update: a page property marked `[Parameter, PageQuery("name")]` is read from the URL by `PageQueryRouteData` during the server render and passed next to the route values. `[SupplyParameterFromQuery]` is not used on a page, because it is pushed from the circuit's location change at the start of the navigation together with the previous route values, so a page would see a Workspace id and a `?context=` that never belonged together (`PageQueryRouteDataTests` fails on it). Blazor replaces an interactive root component that has no key whenever its parameters change, so a change of `?context=` normally disposes the page and creates a new one. A page marked `[KeepsInstanceOnQueryChange]` (the Repositories page) is rendered by `PageRouteView` with a key made of its type and its route values without the query-bound ones: a query change then sets the parameters on the existing instance, and another Workspace still creates a new one (`PageRouteViewTests`). Mark a page only when it applies a changed query value in `OnParametersSet(Async)`.

Workspace pages are split into Razor markup and partial code-behind files to keep large workflows manageable.

Shared patterns include:

```text
modal components
page partials by workflow
FilterSearchInput
virtualized/paged query services
Callout, page strips and the message corner (ToastService, MessageCornerService, WorkerNoticeService)
BackgroundJobService
loading overlays
SignalR hub connections for refresh events
```

The UI is persistence-first.

Pages generally read fast SQLite projections, then schedule or react to background refreshes.

They should not synchronously execute Git just to paint a cell.

Workspace pages are gated by the Workspace profile (`WorkspacePageAccess`): Repositories, Changes, Documents and Files are always available; Projects, Packages and Dependencies only for a .NET Dependency Workspace; Actions only when a CI provider is set. Direct navigation to an unavailable page renders `WorkspacePageGate` instead of redirecting.

### Scrollbars

Every scrollbar is the browser's own, gray (`html { scrollbar-color: #5a5a5a transparent; }` in `wwwroot/app.css`, inherited) and at the system width. The panes beside or around a document use the slim width (`scrollbar-width: thin`): the left nav (`.nav-scrollable`), the markdown Preview of Documents and Changes (`.markdown-diff-viewer.markdown-body`), the Documents grid (`.documents-grid__body`) and the document outline. The file trees (Changes, review, Documents) and the outline and panel of Branch Activity use `.gm-thin-scrollbar` (`wwwroot/css/ai-generation.css`: 6px, no arrow buttons, a flat thumb in a darker gray, `#424242`, and `#5a5a5a` under the cursor). The color at rest has one definition, the registered property `--gm-thin-scrollbar-thumb` in that file. In theatre mode of Branch Activity the thumb in its panel is transparent while nobody uses the panel (`09-branch-activity.md`, "Theatre"). The tile column of the Agents page (`.ai-ops-attention`) uses it too. `.gm-thin-scrollbar` is also on the commit message, the AI suggestion text, the texts of the request tiles and the tool and repository menus of the Feature selector. The collapsed nav hides its scrollbar. `GrayScrollbarConventionTests` holds these rules, and `BranchActivityStyleConventionTests` holds the fill and the one color of the slim thumb.

### Context pages

A page of a Workspace keeps its instance when `?context=` changes, so whatever it holds for one context is either cleared or kept per context.

- A method takes the shown context once, before its first await, and checks that it is still shown before it assigns or acts. Dialogs that ask about the repositories of one context close when another one is shown.
- Errors and merge state of the Repositories page are kept per context. The hub event `RepositoryError` carries the context id.
- A change of `?context=` that cannot be read or stored is said in a toast, and page and address stay.
- What a person confirmed in a dialog runs on for the context it was confirmed in, also after the page shows another one or is left. For checking out, creating and updating branches, pull, merge, Prepare Workspace, Return to Default and Undo Push, failures and warnings are then said in the message corner; success says nothing there.
- Push, Update and Update and Push keep their errors in `WorkspaceOperationOutcomeStore` (in memory), which the Repositories page of that context shows.
- Fetch and Sync say nothing in the message corner. Their errors go to the rows and strip of their context while the page lives; after it is left, what they stored is read again.
- Work that runs beside a page load opens its own `AppDbContext`: `GitHubActionsService` reads the connector that way, because a bulk action asks for many workflows at once, and the AI workflow filter of Actions is stored that way, with a toast when it cannot be.

- The Git Changes page is one view and applies a change of `?context=` to its one instance. Its parts and their rules are in `09-branch-activity.md`.

### Messages

Every message uses one design, styled once in `wwwroot/css/messages.css`: a flat card with no icon, a bold summary and a gray detail. The severity colours are error, warning and success, each as a 7% tint over `#262628` with a 30% border; info is the dark "Night" card (`#18181a`, border `#3a3a3e`, no tint; the blue, Moonlight, Steel and Twilight alternatives are kept in a comment there). A card has at most one primary button (solid severity colour) and gray secondary buttons (`#3a3d41`).

- **Callouts** (`Components/Shared/Callout.razor`) are the messages inside dialogs and panels. The severity is the enum `MessageSeverity` (`Info`, `Success`, `Warning`, `Error`; `Services/Ui/MessageText.cs`). Give `Title` and `Text`, or only `Text`: `MessageText.Split` then takes the first line or sentence as the summary. A field error stays under its field. Only three other components, all in the bottom-right corner, write `gm-callout` markup themselves: `MessageCorner`, `WorkerCard` and `AgentDecisionCards`. Bootstrap alerts are not used (`MessageMarkupConventionTests`).
- **Page strips** are one-line callouts (`Strip`) in a `.gm-strips` column above a grid: the Repositories page shows Feature repair (blocking, no Dismiss), definition drift (the only dismissible strip) and page errors there; the Versions page shows the `graymoon.json` version files banner (Reload from disk / Keep GrayMoon's version, no Dismiss).
- **The bottom-right corner** (`.gm-corner` in `MainLayout`, 28rem wide) holds, top to bottom: the "N more" line, toasts (newest first), operation results, the Workspace action cards, the agent requests to decide and the Worker card. Each part is its own interactive component; they share the circuit-scoped `MessageCornerService`, where the action cards, the agent requests and the Worker card report how many items they show (`SetFixedCount`). At most 3 items show (`MessageCornerService.MaxVisible`); older toasts and results fold into "N more", the action cards, the agent requests and the Worker card never fold. While the playback controls of Branch Activity are on the screen, the corner sits above them (`--gm-corner-lift`), and above the strip of a running job while there is one (`JobLogStrip` is its CSS anchor `--job-log-strip`; no script moves the corner). The corner keeps to the space under the top bar: the agent requests take what the other parts leave and scroll. Cards do not shrink, so more of them than a low window has room for go over that height at the top. A Feature removal that waits for work in its Feature has a card that names what it waits for, and it goes when the removal starts. A Workspace's action cards also stay hidden while an AI agent's operation runs in it (`AgentActivity.IsAgentWorking` over `OperationCoordinator.ListAllActive`, re-rendered from `OperationCoordinator.Changed`), so Push Updated and the dependency cards do not appear between an agent's levels or on a page change; when the operation settles the card is computed again. Commits an agent made with `gm_changes_commit` are no reason for the card by themselves: `WorkspacePendingActionsService.ComputeNotification` gives none when no repository needs an update or has a commit to pull and `AgentCommitMark.Covers` is true for every repository with commits to push (the rule and the stored mark: `03-data-model-and-persistence.md`, "Agent commit mark"). With any other reason the card has all its rows, those with agent commits too. An action card (`WorkspacePendingActionsService`, circuit-scoped), drawn by `WorkspaceActionNotificationPanel` in `MainLayout`, is for the context selected in its Workspace: its title is the Workspace name, then, for a Feature, the Feature name in smaller muted text (`WorkspaceNotification.FeatureName`); the title links to that context (`/workspaces/{id}?context={ContextId}`), and its confirmation messages name the Feature instead of the Workspace. Closing a card (or starting one of its actions) stores a fingerprint of its state per Workspace and context: every repository with work, with its unmatched dependency count, out-of-date files and whether it has commits to push and to pull. The card stays hidden while a recomputed card has the same fingerprint; a different one shows it again, and the dismissal is forgotten when the context has no card at all. A page change (`RefreshAsync` with `NotificationRefreshTrigger.Navigation`) only updates or removes a card that is shown, and never adds one; a card is added only by the panel's first load when the tab opens or reloads (`NotificationRefreshTrigger.Initial`, for the Workspace of the page), a sync (`WorkspaceSynced`, `ContextSynced`), a finished agent operation or a repository membership change. Dismissals are kept per browser tab (circuit), not across a reload. The Repositories page follows the same event: an agent's operation in its Workspace reloads the grid (debounced while it reports progress, at once when it settles). Toasts (`IToastService`) stack and close after 2.5 s, or 6 s for an error or warning, with a timer line. Results (`MessageCornerService.Post`, keyed, "2 min ago") stay until closed: the Update / Push failure of the selected context (`WorkspaceOperationOutcomeStore`; closing it clears the store and the page's row errors) and what a repository fetch reported (connector errors, renamed repositories, repositories kept for Workspaces). A result's lines are `CornerLine`s. `Components/Shared/MessageLines.razor` draws them, both here and in the rename notice of the repositories dialog (a `Callout` in `WorkspaceRepositoriesModal`): one row each with no bullet and the line as its tooltip, the name in the title colour and a gray detail, an owner in small gray text in front, and a rename (`CornerLine.Rename`) as the old name in gray, an arrow icon and the new name.
- **The agent request cards** (`Components/AiOperations/AgentDecisionCards.razor`) show one card per request that waits for a person's decision (one-time approval, merge authorization, work authorization; not holds or operations to review), for every Workspace, on every page, while MCP is on. `AgentDecisionCard.Project` derives them from `AiOperationsView` and leaves out what is decided or past its time. A closed-up card names the request, the Workspace and Feature, the client on the next line in the muted color and the time left, and the close button stays in the top-right corner; opened, it renders the same tile as the Agents page (`ApprovalRequestTile`, `MergeAuthorizationTile`, `WorkAuthorizationTile`, styles in `wwwroot/css/agent-tiles.css`), so the text, the two-step approval and the lifetime choice are one code. Closed ids are in the circuit-scoped `ClosedAgentDecisionCards`: a closed card stays away until the tab reloads, the request and the red dot stay. On an Agents page that lists the request the card is hidden, by path (`/ai-operations` lists every Workspace's requests, `/workspaces/{id}/ai-operations` only its own), and it is back on the next page; that is not closing it.
- **The Worker card** (`WorkerCard.razor`, `WorkerNoticeService`) shows while the Worker cannot run commands, after a 4 s grace when the tab opens, and can be closed. Buttons that need the Worker stay enabled: their action starts with `WorkerNotice.RefuseIfUnavailable()`, which refuses it and brings the card back with a short outline. The card goes when the Worker is back. Repositories page jobs are refused this way in `StartPageJob` unless `PageJobOptions.NeedsWorker` is false (merging pull requests, which only talks to GitHub); the actions that start their job directly (Sync, Fetch, Return to Default, Push, Undo Push, Update, creating pull requests with a push) and the dialogs that need the Worker (Switch Branch, New Branch, Update Branch, Prepare, Remove Feature, Update, View File, Feature repair and roll back, AI Generate) refuse the same way before they start or open (`MessageMarkupConventionTests.Every_repositories_page_job_refuses_without_the_worker`).
- **"Worker not connected" is only ever said by the Worker card.** `MessageText.IsWorkerUnavailable` recognises the ways the App and the Worker say it ("Worker not connected", "The GrayMoon Worker is not connected", "Worker is offline", "Is the worker running?"). `WorkerNoticeService.TakeOver(message, severity)` is called by `Callout`, `ToastService` and the Repositories page's `SetPageError` / `SetLevelError`: such a message is not shown and the card comes back instead. Any other error shown while the Worker is unavailable shows as usual and also brings the card back, because the missing Worker is the likely cause ("Fetch failed. Return to default was aborted."); warnings and plain messages do not. `MessageCornerService.Post` drops a result that says only that. The per-repository errors in the Repositories grid are the one place a repository may still show it. Git Changes shows one quiet line in the diff pane while the Worker is away ("Worker not connected. Start the GrayMoon Worker to view diffs."), selecting a file there is refused, and the selected file's diff loads when the Worker is back. The AI provider menu does not read `graymoon.json` without the Worker, so it shows no notice; the provider button stays enabled and refuses.
- **An unavailable page** (`WorkspacePageGate`) is the crescent moon empty state (`.gm-moon`): a title, one sentence and a way back, in the vertical middle of the page.

---

## 4. Application-service boundary

The preferred direction for mutations is:

```text
Page / Modal / REST endpoint
        |
        v
IWorkspace*Operations
        |
        v
GrayMoon.App implementation
        |
        v
orchestrator / repository / Worker bridge
```

Examples:

```text
IWorkspaceSyncOperations
IWorkspacePushOperations
IWorkspaceUpdateOperations
IWorkspaceBranchOperations
IWorkspacePullRequestOperations
IWorkspaceGitChangesOperations
IWorkspaceFileOperations
IWorkspacePreparationOperations
IWorkspaceCatalogOperations
IWorkspaceRepositoryOperations
IWorkspaceFeatureOperations
IWorkspaceExternalWorktreeOperations
IWorkspaceAiGenerationOperations
```

This matters because domain behavior should not be encoded only in a Razor page.

Return to Default is a good example of the desired shape:

```text
AnalyzeReturnToDefaultAsync
-> structured plan
-> UI/REST policy
-> ExecuteReturnToDefaultAsync
```

`IWorkspaceAiGenerationOperations` (implementation `Services/Ai/WorkspaceAiGenerationOperations`, scoped) is the AI entry point: `GetProvidersAsync(workspaceId, refresh)`, `PinProviderAsync`, `GenerateCommitMessageAsync(AiCommitScope, providerId, IProgress)` and `GeneratePullRequestTextAsync(AiPullRequestScope, providerId)`. Its `AiGenerationResult<T>` is never partial: if any repository in scope cannot be compared, nothing is generated. Worker side is section 10C.

---

## 5. Query layer

Large Workspace pages use dedicated query services instead of loading entire EF graphs into the circuit.

Examples include:

```text
IWorkspaceRepositoryLinkListQueryService
IWorkspaceProjectListQueryService
```

These provide:

```text
count
index
paged/virtualized results
targeted hydration
header summaries
snapshot queries
```

This is important for large Workspaces.

New read-heavy features should prefer the same pattern over loading a full Workspace aggregate and filtering it in memory.

---

## 6. Connector architecture

Connectors represent external systems.

Current connector types support source control and package registries, including GitHub and NuGet scenarios.

Connector responsibilities include:

```text
repository discovery
GitHub API access
authentication
package registry access
health checking
```

### Repository refresh

`GitHubRepositoryService.RefreshRepositoriesAsync` fetches every active GitHub connector in parallel (bounded by `MaxParallelOperations`) and merges the result with `GitHubRepositoryRepository.MergeRepositoriesAsync`. Connector state never removes a Workspace's repository. A repository that its connector no longer returns is deleted only when no Workspace links it; a linked one is kept with its links and dependent rows, `Repositories.MissingFromProviderSinceUtc` is set (cleared by the next fetch that returns it) and the result lists it in `KeptMissingFromProvider` with the Workspaces that use it. The merge cleans up only for a connector that returned at least one repository in that refresh, so an inactive connector, a connector whose fetch failed, and a connector that answered with an empty list all keep every stored row. A failed fetch (401, rate limit, timeout) sets the connector status to `Error` and is listed in `ConnectorErrors` with a "Skipped: ..." message. An empty answer for a connector that has stored repositories is listed there too ("The connector returned no repositories. Its stored repositories were left unchanged...") without changing the connector status; a token that lost its organization grant answers like this. A list GitHub marks with `X-GitHub-SSO: partial-results; organizations=<ids>` (the token is not authorized for those organizations' SAML SSO) is incomplete: `GitHubService.GetRepositoriesAsync` returns the IDs with the list (`GitHubRepositoryListing`), the organizations are named with one `GET organizations/{id}` each (its 403 `X-GitHub-SSO: required; url=...` gives the login and the authorize page, read by `GitHubSsoHeader`), the connector is passed to the merge as incomplete so its returned repositories are merged but none of its other rows is deleted or marked missing, and `ConnectorErrors` names the organizations. The authorize URL is a credential and is never logged or stored. A repository matched by clone URL is moved to the connector that returned it, which is how the repositories of a removed connector (`Connectors.RemovedAtUtc`, see `03-data-model-and-persistence.md`) are reassigned without user action; the merge ends with `RemovedConnectorCleanup.PurgeUnusedAsync`. Work that needs a token for a repository whose connector was removed is refused by `ConnectorHealthService` ("Repository X has no valid connector...") or, for a direct GitHub API call, by `GitHubService`. Test anchors: `GitHubFanOutTests`, `ConnectorRepositoryFeatureProtectionTests`.

Read-only GitHub calls retry 502/503 and `HttpRequestException` with backoff (3 attempts, 2 for live-feed polls). A per-request timeout is retried once, without backoff, and never when the caller cancelled (`GitHubService.Http.cs`, `ShouldRetryGet`), so a hung endpoint costs one extra attempt. 429 is not retried; the rate-limit tracker owns that pause.

### Token protection at rest

Connector tokens are encrypted with AES-256-GCM (`Services/Security/AesGcmTokenProtector`, format `v2:KEYID:BASE64(IV||CIPHERTEXT||TAG)`). `TokenEncryptionKeyProvider` picks the current key:

1. a configured `TokenKey` (key id `TokenKeyId`, else `configured`) always wins;
2. otherwise a per-install random key file `graymoon.key` next to the database (key id `install`), created on first start; DPAPI CurrentUser on Windows, raw bytes with file mode 600 elsewhere;
3. if the key file cannot be read or created, startup does not fail: the legacy key is used and an error is logged.

The legacy source-derived key (key id `default`) is decrypt-only and never encrypts new values. At startup, after migrations, `TokenReencryptionService.ReencryptLegacyTokensAsync` re-encrypts legacy tokens with the current key and never throws. A token that cannot be decrypted surfaces as connector health "Token needs to be re-entered." Details of the stored columns are in 03.

### How tokens reach Git

The App never sends a token in a Worker command payload. The Worker asks for it when a remote operation needs it: `WorkerTokenProvider` calls App `GET /repos/{id}/connector` with the Worker secret header on every request and keeps no token in memory, so a rotated or revoked token is picked up by the next operation (`InvalidateByConnectorId` has nothing to clear). Worker secret and request security are in 05 section 33.

Git remote authentication is injected per process by `Worker/Services/GitRemoteAuth`, never written into repository config:

- git 2.31 or newer: `GIT_CONFIG_COUNT` / `GIT_CONFIG_KEY_n` / `GIT_CONFIG_VALUE_n` environment entries (`http.extraHeader`, empty `credential.helper`, `core.askpass`), appended after any `GIT_CONFIG_COUNT` already in the environment, so the secret stays off the command line;
- older git: the same settings as `-c` options before the subcommand.

`GitProcessRunner` resolves which transport the machine's git supports. `LogSafe` redacts `http.extraHeader` values in logs and in streamed command output.

---

## 7. Workspace service layer

Major Workspace service responsibilities include:

### WorkspaceService

Workspace CRUD and root-path resolution.

The per-Workspace `RootPath` is the source of truth when present.

Global settings provide defaults for new Workspaces.

### WorkspaceGitService

The main App-side facade for many Git-oriented Workspace operations.

It coordinates Worker requests for:

```text
sync
fetch
project refresh
branch operations
commit synchronization
return to default
restore
other repository operations
```

### WorkspaceRepositoryStateWriter

Central persistence seam for mutable repository checkout state.

It accepts a `RepositoryStateSnapshot` plus write options and only rewrites the state groups that were actually probed.

That "probed groups only" rule prevents partial Worker responses from blanking unrelated fields. It also drops project rows unless the Workspace `DiscoversDotNetProjects` (section 7A).

It writes only for a repository the context has (`FeatureMembership.WithState`): in a Feature a row in `Pending`, `Ready`, `NeedsRepair` or `Removing`. A report about any other repository writes nothing and returns "not applied". What a worktree reports while its repository is still being added is kept, and nothing counts it: the levels, counts, plans and the `IsInSync` of the Feature read `FeatureMembership.Members`. `ContextStateWriteConventionTests` lists every method that creates a state row and every type that sets a checkout fact.

### Repositories of a context

`Services/Features/FeatureMembership` is the one place that turns the state of a Feature row into an answer. The special Workspace context has every repository of its Workspace.

```text
Members            Ready                             grids, header, graph, project and package lists, versions, push
                                                     plan, update levels, Git Changes, Actions, pull requests, MCP rows, merge
WithHistory        Ready, NeedsRepair, Removing      Branch Activity
WithState          Pending and the three above       writes of reported state
WithBranch         all states but Pending            look-up of the pull requests of a branch
BlocksPublishing   NeedsRepair, not on a tag and     merge, publish and Update of the whole Feature are refused
                   not a read only snapshot
```

A repository the Feature does not have is in no list and is no end of a dependency there. A bulk operation does not mention it; an operation on that one repository is refused (`RepositoryNotInFeatureException`, policy reason `NotInFeature`).

While `BlocksPublishing` has a repository, the lost worktree can hold work, so nothing of the Feature is published without it: the push, Update, Update and Push, version file, pull request create and merge facades and the merge plan refuse with a text that names each such repository and Repair (`IWorkspaceRepositoryOperationPolicy.GetPublishingRefusalAsync`). MCP answers `FeatureRepositoryNeedsRepair` with `repair` and names `gm_feature_repair`, or with `ask_user` when a removal of the Feature did not finish, which Repair refuses. `gm_publish` that updates and pushes answers the same when only the Feature itself needs repair. A repository that is still being added refuses nothing.

### RepositoryBranchWriter

`Services/Workspaces/RepositoryBranchWriter` is the single owner of branch row changes (full refresh, add, remove, prune, `origin/<name>` normalization). Details in 03.

### WorkspaceProjectRepository

Owns persisted Workspace projects and project dependency relationships.

It also computes repository-level dependency information used by orchestration.

Project snapshots enter through `ReconcileProjectSnapshotAsync`: projects are keyed by repository-relative path, packages resolve only by an unambiguous PackageId, and a failed scan never changes rows. The Worker's `RefreshRepositoryProjects` returns no project list when the repository folder is missing, which is a failed scan, not an empty one. Details in 03. Known gap: the batched sync merges projects in `WorkspaceRepositoryStateWriter` and edges in `PersistVersionsAsync` as two commits.

### WorkspaceFileVersionService

Owns configured-file version validation and update planning.

### WorkspacePullRequestService

Owns persisted current-branch PR refresh and reconciliation.

### WorkspaceActionService / repositories

Own GitHub Actions persistence and refresh logic.

### Feature services

`src/GrayMoon.App/Services/Features`:

```text
WorkspaceFeatureOperations          Create / Repair / Remove Feature orchestration, initial context seeding
WorkspaceFeatureContextResolver     special Workspace context lookup/creation, context info
WorkspaceContextPathResolver        per-context repository paths
WorkspaceHookContextAttributor      maps reported repository paths to contexts
WorkspaceRepositoryDetacher         (Services/Workspaces) "these repositories leave this Workspace": pauses monitoring,
                                    sends DetachRepositories, reports per repository; called before any link row is deleted
WorkspaceSelectedFeatureContextService / WorkspaceContextNavigationService   ?context=<id> and the remembered selection
WorkspaceBranchOccupancyService     which branches are checked out by a Feature or other worktree
WorkspaceExternalWorktreeOperations cleanup of external (non-Feature) worktrees
WorkspaceNativeLaunchService        paths for the Desktop "Open in..." flyout
WorkspaceFeatureReconciler          singleton + hosted service; runs when the Worker goes Online, 60 s throttle,
                                    single-flight, 4 parallel Worker calls, skips structurally busy Workspaces,
                                    never deletes worktrees
FeatureBranchPolicy / FeatureBranchGuard   pure rules and messages / service-side enforcement that keeps every
                                    repository of a Feature on its Feature branch
FeatureRemovalQueue / FeatureRemovalDeparture   background Remove Feature (bounded concurrency, FIFO) and the
                                    dialog-confirm departure to the special Workspace
FeatureFinalizationCoordinator      barrier between seed and deferred hook syncs after create (15 min max wait)
FeatureFolderCleanupService         pending-delete Feature folder sweeps through the Worker
FeatureLeftoverCleanupService       removes what a failed creation of chosen repositories left, when it holds no work
FeatureCodeGraphService             per-Feature CodeGraph index
FeatureOperationLog                 Feature operation logging
WorkspaceRemoteRefresh              fetch-only refresh of the Workspace before a Feature removal
WorkerPath                          Worker-host path joining (below)
InspectWorktreeWorkerResponse / WorktreeDiskStatus   App view of Worker InspectWorktree
```

Feature worktree paths (`{ManagedFeatureStorageRoot}\{FeatureName}\{RepositoryName}`) are composed in the App with `WorkerPath`, never `System.IO.Path`, because they must match the path the Worker sees. `WorkerPath` follows the Worker's path style: it infers the separator from the path text itself (POSIX when it starts with `/`, otherwise Windows `\`), so a path the Worker handed back keeps its own shape and a Linux Worker works the same way. The default storage root is derived from the Worker's `UserProfilePath` (`{profile}\.graymoon` or `{profile}/.graymoon`).

---

## 7A. Workspace capabilities (profiles)

A Workspace has three independent persisted profile axes (`Type`, `VersioningMode`, `CiProvider`; enums in `GrayMoon.Abstractions/Workspaces`). Behavior never branches on them directly.

`WorkspaceCapabilities` (`GrayMoon.Application/Workspaces/WorkspaceCapabilities.cs`) is the single place where profile configuration becomes behavior. It is derived and never persisted:

```text
UsesRepositoryVersioning          VersioningMode != None
UsesGitVersion                    VersioningMode == GitVersion
DiscoversDotNetProjects           Type == DotNetDependency
UsesDependencyGraph               "
UsesNuGetPackages                 "
UsesDependencyAwareUpdate         "
UsesDependencyAwarePush           "
UsesPackageRestore                "
UsesGeneratedPackagesFromVersionFiles   "
UsesCiIntegration                 CiProvider != None
UsesGitHubActions                 CiProvider == GitHubActions
Legacy                            .NET Dependency + GitVersion + GitHub Actions
ToRepositoryOperationCapabilities()   Worker wire subset (versioning, .NET discovery)
```

Rules:

- `IWorkspaceCapabilitiesResolver` (`Services/Workspaces/WorkspaceCapabilitiesResolver`) resolves by WorkspaceId only, never by context id; Features inherit the profile.
- Decisions belong at orchestration and UI boundaries. Low-level Git code does not know the profile.
- Dependency state is gated at producers, not inside `WorkspaceProjectRepository`: `WorkspaceStateRecomputeScope.RecomputeDependencyStatsAsync` is the only sanctioned recompute entry, and `WorkspaceRepositoryStateWriter` drops project rows when `DiscoversDotNetProjects` is false.
- Push: `WorkspacePushStrategySelector` picks `BasicGitPushStrategy` (parallel, no levels, no registry wait, no restore) or `DotNetDependencyPushStrategy` (level-ordered, package-aware). Update without `UsesDependencyAwareUpdate` updates version files only, as one group. Restore entry points do nothing unless `UsesPackageRestore`.
- Host prerequisites: `HostPrerequisiteRequirements.For(capabilities)` - Git always; GitVersion if `UsesGitVersion`; .NET SDK if `UsesGitVersion`, `UsesPackageRestore` or `UsesDependencyAwareUpdate`; the union over all Workspaces (Git only when there are none).

CI provider seam (`Services/Ci`): `IWorkspaceCiProviderResolver` -> `IWorkspaceCiProvider` (`NoCiProvider`, `GitHubActionsCiProvider`) -> `IPushCiRunWatch` (`NoOpPushCiRunWatch`, `GitHubActionsPushRunWatch`). Its consumers are the Actions page, synchronized push and the MCP tool `gm_ci`. For `gm_ci` the provider answers two questions in neutral terms (`CiModels.cs`): the state of exactly one commit (`ReadCommitStatusAsync`: a `CiState` and its `CiRun`s, with opaque string ids) and the failed jobs of a run with their log (`ReadFailuresAsync`). Each provider maps its own words to `CiState`; a word it does not know and an answer it did not get are `Unknown`, never passed. `GitHubActionsCommitCi` is the GitHub half; a GitLab or Azure DevOps provider is one more `IWorkspaceCiProvider`, an enum value and a resolver case, with no change to the tool, its schema or the skills. Source control features (for example PR check runs in the merge dialog) never consult the CI provider.

Worker side: App-initiated commands carry `RepositoryOperationCapabilities` on `WorkspaceCommandRequest`, and the Worker chooses its `IRepositoryVersionProvider` (GitVersion or no-op) from them, so a Basic Workspace without versioning runs neither GitVersion nor `dotnet tool restore`. Hook-driven syncs have no App request: the Worker `IWorkspaceCapabilityProvider` uses a per-Workspace cache warmed by inbound commands, then calls App `GET /workspaces/{workspaceId}/capabilities` (Worker secret required), and otherwise falls back to full enrichment (not cached; a hook sync never fails for this). Hook scripts stay profile-agnostic. Saving a profile does not invalidate the Worker cache; the next App command re-warms it. Runtime detail is in 04.

---

## 7B. Repository operation policy

Whether an operation may run on a repository is decided in one place. Four facts about a repository can say no: it is on a tag, it is read only in the Workspace, it is a read only snapshot in a Feature, or it is archived on the provider. The rule table and what the user sees are in 05 ("Read only repositories and the operation policy"); the rules for new code are in 06 (section 11). This section is how the parts fit together.

```text
GrayMoon.Application/Repositories/Policy        pure, no database, no Worker
  RepositoryOperation            the operations (Sync, Pull, Push, Commit, Stage, ...)
  RepositoryOperationPolicy      Rules (one row per operation) and Evaluate
  RepositoryPolicySubject        the facts about one repository in one context
  RepositoryOperationDecision    Allowed / Refused / Skipped, a reason, a message
  IWorkspaceRepositoryOperationPolicy   loads subjects and applies the rules
  RepositorySkip, RepositoryEligibility, RepositorySkipSummary

GrayMoon.App/Services/Policy                    reads the database and the Worker
  WorkspaceRepositoryOperationPolicyService   the one loader of subjects
  RepositoryPolicySubjectExtensions           link.Allows(operation) for code that holds rows
  RepositoryOperationPolicyExpressions        the same rules inside a database query
  ReferenceActivationRule / ReferenceActivationChecker   may a repository become read only
  ReferenceRevisionRecorder                   branch and commit of read only repositories -> graymoon.json
  ReferenceImportGuard                        a repository added from an existing folder
  ArchivedRepositoryVerifier, IRepositoryArchiveProbe   asks the provider again about "archived"
```

### The rule table and the decision

`RepositoryOperationPolicy.Rules` has one `Rule` per `RepositoryOperation`: `AllowedOnTag`, `Reference`, `ReferenceSnapshot` (each `Allowed`, `IndividualOnly` or `Forbidden`), the message for a tag, and `AllowedWhenArchived` (false only for `Push`). An operation without a row throws, and `RepositoryOperationPolicyMatrixTests` fails until a new operation has an expected answer.

`Evaluate(operation, scope, subject)` checks in this order and stops at the first no:

1. On a tag and the rule does not allow a tag.
2. Archived and the rule does not allow archived.
3. The Workspace repository: allowed. It is never read only, because GrayMoon writes the Workspace definition there. Steps 1 and 2 still apply to it.
4. A read only snapshot and the snapshot rule does not permit the scope.
5. Read only and the reference rule does not permit the scope.

The scope says how a no is reported, and for `IndividualOnly` whether it is a no at all. `Bulk` is an action on several repositories: a repository that is not allowed is `Skipped` and the action goes on. `Individual` is an action on one repository the user named: it is `Refused` with the message. `Individual` never answers `Skipped` and `Bulk` never answers `Refused`. `IndividualOnly` (Return to Default as a plain switch, stage, unstage, discard) is allowed for `Individual` and not for `Bulk`.

### The subject and where it is read from

`RepositoryPolicySubject` holds `IsWorkspaceRepository`, `IsReference`, `BranchName`, `CheckedOutTag`, `IsFeatureContext`, `IsReferenceSnapshot` and `IsArchived`. The tag and the snapshot flag belong to a context, so the row they come from matters:

- `RepositorySubjectSource.Context`: the special Workspace reads the shared link (`WorkspaceRepositoryLink`); a Feature reads its own state row (`WorkspaceRepositoryContextState`, `WorkspaceFeatureRepository`). A Feature never borrows the tag of the Workspace checkout.
- `RepositorySubjectSource.ContextStateFirst`: the state row of the context when one exists, in the Workspace too. Only the push plan uses it (`RepositorySubjectSources.PushPlan`), because it has always read the state this way.

`IsReference` is the flag of the link and is the same in every context. `IsReferenceSnapshot` is the flag of the Feature's own row. `IsArchived` is `Repository.Archived`, the value of the last fetch or check.

`WorkspaceRepositoryOperationPolicyService` is the only code that decides which row holds the state of a context. It uses contexts from `IDbContextFactory`, so it is safe beside the circuit's context and in parallel work. A Feature has subjects for its members only: `EvaluateAsync` refuses any other repository of the Workspace with the reason `NotInFeature`, and `PartitionAsync` skips it when the caller named it or it has a row in the Feature.

### Three ways to ask

- **A service that loads its own rows** uses `IWorkspaceRepositoryOperationPolicy`: `PartitionAsync` for a set (answers `RepositoryEligibility`: the eligible ids and the `RepositorySkip` list), `EvaluateAsync` for one named repository, `GetSubjectsAsync` when it needs the facts. Callers today: the push services and operations, branch operations and handler, commit sync, Git Changes operations, pull request operations, version files, project refresh, AI generation.
- **Code that already holds rows** (pages, row components, planners) uses the extensions: `link.Allows(operation)`, with the context flag and the scope where they matter. A page disables a button with it; that is presentation, and the service still decides.
- **A database query** (the header counters in `WorkspaceRepositoryLinkListQueryService`) writes `RepositoryOperationPolicyExpressions.Allows(...)` or `IsOnTag(...)` and calls `.ExpandRepositoryPolicy()` before it runs. The calls are replaced by column comparisons built from the same `Rules`, always with the `Bulk` scope. `RepositoryOperationPolicyExpressionsTests` compares the query form with `Evaluate` for every operation.

Enforcement is in the service, so the dialog, the REST endpoint and the bulk path get the same answer. A check only in a page is not a check.

### Skips

A bulk operation carries what it left out in `Skipped` (`RepositorySkip`: id, name, reason, message). `RepositorySkipSummary.Describe` turns the list into one short sentence of counts that names no repository, for example "Skipped 2 🔒 read only repos and 1 repo on a tag.", with read only, tag and archived repositories, and those without a worktree in the Feature, counted apart. The UI shows it as information beside the result, never in place of an error. REST results carry the list in `Skipped`, with the reason by name (`RepositoryOperationReason` is serialized as text). The push lane of a pipelined Update and Push reports its skips through the `onSkipped` callback of `IPushLane.RunPushLaneAsync`, and `UpdateAndPushOrchestrator` puts them on the push result; Return to Default fills `Skipped` on `OperationResult`, `UnattendedReturnToDefaultResult` and `UnattendedReturnToDefaultBatchResult`. Test anchor: `RepositorySkipReportingTests`.

### Becoming and staying read only

The policy only reads the flags. These parts set and keep them:

- `WorkspaceReferenceOperations` (`IWorkspaceReferenceOperations`) changes the flag of one repository, of all, and the Workspace default. It runs as the structural operation `reference-mode` (04), so no other operation runs in any context meanwhile.
- `ReferenceActivationChecker` asks the Worker (`InspectWorktree`) about every checkout of the repository on this machine, the Workspace checkout and each Feature worktree. `ReferenceActivationRule` judges one answer: unpushed commits or an unreadable upstream state block, uncommitted changes warn. One blocked repository refuses the whole change.
- `ReferenceImportGuard` runs the same check for a repository that is added from a folder that already exists and would start read only; a blocked one is made writable and reported.
- `ReferenceRevisionRecorder` writes the branch and commit of read only repositories into `graymoon.json` when read only is turned on and after a pull or a manual switch through GrayMoon. Never from a Sync or a hook, and never for a Feature (03). A recording that fails after a manual switch does not fail the switch: the checkout result carries it as `Warning`, `WorkspaceBranchHandler.CheckoutBranchAsync` passes it on, and the Repositories page shows it as a warning toast (also after Return to Default on a read only repository, which is a plain switch).
- A Feature takes a read only repository as a detached snapshot of its commit (`IsReferenceSnapshot`, `SourceBranchName`); the snapshot is never pulled or switched.
- On the Worker, a pull of a read only repository is `git pull --ff-only` and nothing is pushed (`pullOnly`).
- `ArchivedRepositoryVerifier` asks the provider again for the repositories of a Workspace that are marked archived and clears the mark of one that is not archived any more. It never sets the mark; no answer keeps it.

### What keeps it in one place

- `RepositoryOperationPolicyMatrixTests`: every operation has a row and an expected answer for a tag, read only, a snapshot and archived.
- `RepositoryPolicyConventionTests`: the tag of a checkout is read only by the policy and a list of types, each with a reason. It scans compiled calls, so a read inside a query expression is not seen, and it does not cover the read only flags.
- `RepositoryPolicySubjectSourceTests` and `WorkspaceRepositoryOperationPolicyServiceTests`: which row a context reads.
- `ReferenceRepositoryEnforcementTests`, `RepositorySkipReportingTests`, `ReferenceActivationTests`, `WorkspaceReferenceOperationsTests`, `ArchivedRepositoryPolicyTests`: the services refuse or skip, and the mode change.

---

## 8. Orchestration layer

GrayMoon has workflows that span many repositories and therefore cannot be expressed as one Worker command.

Examples:

```mermaid
flowchart TB
  Prep["PrepareWorkspaceOrchestrator"]
  Dep["DependencyUpdateOrchestrator"]
  Push["PushOrchestrator / WorkspacePushService"]
  Sync["WorkspaceCommitSyncHandler / WorkspaceSyncHandler"]
  Branch["WorkspaceBranchUpdateHandler"]
  Undo["WorkspaceUndoPushHandler"]
  Prep --> WorkerOps["Worker local operations"]
  Dep --> WorkerOps
  Push --> WorkerOps
  Sync --> WorkerOps
  Branch --> WorkerOps
  Undo --> WorkerOps
```

Orchestrators own:

```text
batch planning
dependency ordering
parallelism boundaries
progress reporting
error aggregation
batch-end recomputation
```

The Worker remains responsible for concrete local operations.

### 8A. Update and Push entry point

Update and Push (the combined run that updates dependency levels and pushes them) has exactly one application entry point: `IWorkspaceUpdateAndPushOperations` (`GrayMoon.Application`), implemented by the scoped `WorkspaceUpdateAndPushOperations` (`GrayMoon.App/Services/Application`). Every start goes through `ExecuteAsync(UpdateAndPushCommand, UpdateAndPushObserver, ct)`:

```text
Repositories page   Update and Push, Level N Only
Notification popup  Push Updated, Level N Only
Prepare Workspace   Update and Push option (through PrepareWorkspacePhases)
REST                POST /api/workspaces/{id}/update-and-push and /update-and-push/approve
```

Update Only and Push Only stay standalone operations. No page, component or endpoint chains an update and a push itself; `UpdateAndPushEntryPointArchitectureTests` scans `Components/**` member by member and fails when one does (its `KnownViolations` list is empty and must stay empty).

Commands (both carry the Workspace and the `WorkspaceFeatureContextId`, which the caller captures once when the user starts the action):

```text
StartUpdateAndPush            MaxLevel (null = every level), CommitMessage, IncludeDepsInCommitMessage, RestorePackages,
                              Origin (RepositoriesPage / NotificationPopup / PrepareWorkspace / Rest),
                              ReviewedDefaultBranchRepoIds (null skips the re-check)
ApproveNormalPushContinuation PendingApprovalId from an earlier ApprovalRequired result
```

Options are explicit in the command; callers keep their own defaults (Repositories, the notification popup and the Prepare Workspace dialog leave restore off unless Restore packages is ticked). REST prepare-workspace still restores when `restorePackages` is omitted. The popup and Prepare Workspace include dependency names in the commit message and send no custom message.

Result: `UpdateAndPushExecutionResult` with `RunId`, `Status`, `Summary`, the update and push results, `PushedRepoCount` and `PendingApprovalId`. Statuses:

```text
Completed          update and push finished
NothingToPush      the update finished and nothing needed pushing
UpdateFailed       the update reported failure; nothing is pushed
PushFailed         the push stopped; repository and level errors are in the result
ApprovalRequired   a synchronized push is not possible; waits for the user's "Continue with normal push?"
Rejected           refused before changing anything (missing or wrong context, default-branch state changed since the
                   user confirmed, unknown / used / expired / mismatched approval)
```

Policy, in this order:

1. Validate the context and begin one outcome record for the run (`WorkspaceOperationOutcomeStore.Begin(..., runId)`).
2. For a start command carrying `ReviewedDefaultBranchRepoIds`, read the stored repository snapshots once (no Worker call) and refuse with `Rejected` when an in-scope repository is on its default branch that the user was not shown.
3. Run the two-lane engine (`UpdateAndPushOrchestrator`). `Pipelined = false` guarantees it changed nothing. In that case run the sequential update; when it fails stop with `UpdateFailed` (a failed update never reaches the push); otherwise plan and run a synchronized push.
4. When the synchronized push is not possible (`SynchronizedPushNotPossibleException`) return `ApprovalRequired` and keep a pending approval in `UpdateAndPushApprovalStore`. A normal push is never started without it.
5. `ApproveNormalPushContinuation` consumes the approval, re-plans, pushes only the repositories that are both still pending and were approved with `synchronizedPush: false`, and does not run the update again.

Supporting parts:

- `UpdateAndPushOrchestrator` is the two-lane engine and is unchanged by the entry point. It depends on `IDependencyUpdateLane` (implemented by `DependencyUpdateOrchestrator`) and `IPushLane` (implemented by `WorkspacePushService`), registered in `Program.cs` as forwarding registrations to the concrete classes, so tests can substitute fake lanes (`UpdateAndPushOrchestratorPipelineTests`).
- `UpdateAndPushApprovalStore` (singleton, in memory) holds each pending approval for 30 minutes, single use, bound to its Workspace and context. An App restart drops it; the user starts again.
- `UpdateAndPushResultPresenter` turns a result into one notice (none, info, error or approval request); the Repositories page (errors already on the grid) and the popup both use it so the wording and the approval prompt cannot drift apart.
- `GetDefaultBranchTargetsAsync` / `GetDefaultBranchReviewAsync` read the whole Feature context (not the capped notification list) to build the default-branch warning and the set of repositories on their default branch at warning time.
- The popup and the page start the job through `BackgroundJobService`; the job body only calls `ExecuteAsync`. Locks and approvals are described in `04-runtime-communication-and-concurrency.md` section 3B.


---

## 9. App-Worker bridge

`WorkerBridge` sends commands over `WorkerHub` (`/hub/worker`). The path from before the rename, `/hub/agent`, stays mapped to the same hub with the same protection, because an installed Worker service has its `--hub-url` in its arguments (`WorkerHubRoutes.Path` and `LegacyPath`).

The App generates a request ID and waits through a response-delivery mechanism.

Conceptually:

```text
App
  RequestCommand(requestId, commandName, payload)
        |
        v
Worker
  enqueue by command category
  execute handler
        |
        v
App
  ResponseCommand(requestId, payload)
```

Command output can also stream back for the terminal/loading overlay.

The App uses generous SignalR message sizing because repository sync responses can include branch lists and project/package graphs.

The reverse direction is plain HTTP from the Worker to the App, authenticated with the Worker secret: `GET /repos/{id}/connector` (token for a remote operation, section 6) and `GET /workspaces/{id}/capabilities` (profile for hook syncs, section 7A).

---

## 9A. App/Worker version lock

The App and the Worker are a matched pair. `WorkerConnectionTracker` states are `Offline`, `Connecting`, `Online` and `VersionMismatch`.

- `Services/Worker/WorkerVersionPolicy` is the one definition of "same version": trim, drop a leading `v`, drop SemVer build metadata after `+`, compare ignoring case. The pre-release label counts, so two CI builds from different commits are different versions.
- On a mismatch, `WorkerBridge.SendCommandAsync` refuses every command except `SelfUpdate` and `GetHostInfo`. The `SelfUpdate` request shape (`installUrl`) must never change, so any older Worker can still be updated.
- A Worker that reports a damaged install (`ReportInstallDamage`) is refused the same way, with a reinstall message; see `04-runtime-communication-and-concurrency.md`.
- `IWorkerBridge.GetUnavailableReason()` lets an operation refuse before it mutates anything (Restore, Enable Workspace repository, AI provider probe, `FeatureFolderCleanupService`).
- The self-update ends only when a Worker reports the same product version. While it runs, `WorkerConnectionTracker.IsSelfUpdateInProgress` is set, so the expected disconnect is not reported as an unexpected offline.
- A self-update that fails is not left as `installing`. The unattended `install-worker.ps1` reports any failure to `POST /api/worker/install-failure` (reason `install-failed`, or `logon-password` for a stale service password), and an update that neither finishes nor reports within `WorkerConnectionTracker.DefaultSelfUpdateTimeout` (15 minutes) is failed the same way. `WorkerConnectionTracker.InstallFailed` then drives one "GrayMoon Worker update failed" Windows notification (`WorkerDesktopNotificationPolicy`), the Home nav circle, the red `error` badge and the red Install tab; it clears when a new update starts or a matching Worker connects. This applies to an update started from the startup dialog, the always-update setting and the Worker page alike.
- There are no per-feature Worker capability flags. A new command ships with the matching App.
- Known window: a Worker counts as Online until it reports its version, a moment after connecting.

---

## 10. Worker command pipeline

The Worker has five bounded command pools:

```text
main command pool
Git Changes status/read pool
Git diff pool
Git AI pool
code symbol pool
```

This prevents expensive or long-running mutations from making Git Changes status and diff feel unresponsive. The read pool takes `GetGitChangeStatus`, `ListGitWorktrees`, `InspectWorktree`, `GetGitBranchHistory`; `QueryCodeSymbols` has a pool of one; the diff pool also takes the file reads of the version-file check (`CheckFileVersions`, `ResolveGeneratedPackageReferences`); the AI commands run in their own AI pool. The `RequestCommand` handler never waits for room in a full queue, so a `CancelCommand` is always delivered at once. Pool sizes, routing and cancellation are in 04.

Core hosted services include:

```text
SignalRConnectionHostedService
HookListenerHostedService
MainJobBackgroundService
ReadJobBackgroundService
DiffJobBackgroundService
AiJobBackgroundService
GitChangesSnapshotPublisher
```

Commands are routed by command name to the appropriate pool.

---

## 10A. Worker Git services

All are singletons registered in `Cli/Handlers/RunCommandHandler.cs`. The split is deliberate: never merge them back into one service, never split them into per-noun interfaces, and never expose LibGit2Sharp types outside these Worker services.

```text
IGitRepositoryReader -> GitCliRepositoryReader
    local read-only inspection (ref snapshot, commit counts, branches, tags, checked-out tag,
    default origin ref, origin URL, HEAD); always the read lane, --no-optional-locks
IGitService -> GitService
    clone, fetch, pull, push, checkout, branch, tag, commit, merge, reset, init, remotes,
    origin HEAD repair, divergence base, safe.directory, stage+commit, GitVersion; forwards sync hooks to GitSyncHooks
GitSyncHooks
    the single owner of GrayMoon's sync hooks: marker, hook names, scripts, install, removal (04, section 7)
IGitWorktreeService -> GitWorktreeService
    list / create / remove / inspect worktrees (native git only)
ILocalGitSnapshotReader -> LibGit2SharpLocalGitSnapshotReader
    in-process ref/count snapshot, used by SyncRepositoryCommand only
IGitIgnoreService -> LibGit2SharpGitIgnoreService
IRepositoryConfigurationInitializer -> RepositoryConfigurationInitializer   (writes local core.longpaths)
GitVersionResultCache, GitHooksLocationCache
IGitChangesMonitoring -> GitRepositoryWatcherManager                 which folders are watched, for which Workspace
IRepositoryGitChangesService -> GitCliRepositoryGitChangesService   (Git Changes feature contract)
IRepositoryAccess -> RepositoryAccess                                (section 10B)
```

Git CLI versus LibGit2Sharp: mutations, remote operations, worktrees and GitVersion run as git processes through `GitProcessRunner`. In-process LibGit2Sharp is used for the sync snapshot, `.gitignore` evaluation, raw config reads (`LibGit2SharpConfigReader`), the GitVersion input fingerprint and the `core.longpaths` write. LibGit2Sharp is referenced only by the Worker and pinned to an exact version (native dependency). Fallback rules and the sync pipeline are in 04.

---

## 10B. Repository access broker

`IRepositoryAccess` / `RepositoryAccess` (`Worker/Abstractions/IRepositoryAccess.cs`) is the single Worker owner of "who may touch this folder".

- Every git process, LibGit2Sharp repository open and file walk holds a shared lease (`TryAcquireShared(path, ReadOnly|Mutating, ...)`). A path at or beneath an exclusive claim gets no lease and the caller throws `PathUnderRemovalException`.
- Exclusive claims (`AcquireExclusiveAsync`) are taken by worktree removal and Feature folder cleanup. They release registered `IReleasable` handles (file watchers), cancel ReadOnly holders at once, give Mutating holders a short grace period, wait for zero leases, and as a last resort terminate only processes the Worker itself started.
- Choke points: `ICommandLineService` is `RepositoryAccessCommandLineService` and `IBoundedProcessRunner` is `RepositoryAccessBoundedProcessRunner`, both wrapping the plain runners with the same lease guard. `GitAccessClassifier` maps known read-only git subcommands to ReadOnly and anything else to Mutating.
- App side, `PathUnderRemoval` from `GetGitChangeStatus` is an expected result, not an error.

Rule: new Worker code that starts a process goes through `ICommandLineService` or `IBoundedProcessRunner`; a new LibGit2Sharp open or long-lived handle takes a lease or registers `IReleasable`. Timings and the removal sequence are in 04.

---

## 10C. Worker AI services

The App never runs git or an AI CLI. One click of an AI control is:

```text
App: resolve provider + model (graymoon.json ai.providers, else default) and check availability
Worker CollectGitEvidence   one request for all repositories (GitEvidenceCollector, bounded fan-out); a PR reads
                            in two phases, Discovery then Enrichment of chosen files, cached per commits in the App
App: AiPromptBuilder (Common) builds one prompt under a hard token budget (a PR: PullRequestEvidence engine)
Worker GenerateAiText       one CLI process (AiCliRunner); a PR too large for one packet uses up to 8 map calls
                            and one final call
App: AiGeneratedTextParser validates the JSON answer strictly
```

- Commands `CollectGitEvidence`, `GetAiProviders`, `GenerateAiText` run in the dedicated Worker AI pool (`MaxConcurrentAiCommands`). The App reads CLI availability from `GetHostInfo` and does not call `GetAiProviders`.
- `Common/BoundedProcessRunner` runs from an argument list, stops a process at its stdout cap and logs only the executable, timing and sizes, never arguments or prompts. In the Worker it is behind the repository access lease (10B).
- `AiCliRunner`: availability probe `<exe> --version` (15 s timeout, cached 5 min in the Worker). The App takes the probe from the startup `GetHostInfo` (`HostInfoCache`) and does not probe again when a menu opens. For the `cursor` provider the App names the CLI (`cursorCliName` on `GetHostInfo` and `GenerateAiText`: `grok`, `cursor-agent` or null) from the choice in Settings, Open in..., Cursor (`CursorCliChoice`, read from the database for every request). A named CLI is the only one the Worker looks for or starts, also for its version, and the probe cache keeps one result per name; a name the adapter does not have is refused. Null uses the adapter's own order. Answer cap 256 KiB, stderr cap 16 KiB; each run gets an empty `%TEMP%\graymoon-ai\<guid>` folder, deleted afterwards. Generation timeout `AiGeneration:TimeoutSeconds` (default 120).
- Provider adapters (`Worker/Services/Ai/AiCliAdapters.cs`, `IAiCliAdapter`): `ClaudeCliAdapter` (`claude -p`, JSON schema output, tools disabled), `CodexCliAdapter` (`codex exec`, read-only sandbox, tools and user config disabled), `CursorCliAdapter` (Grok Build 2.x, or Cursor Agent where it is still installed: `agent`, then `cursor-agent`, then `grok`, or only the CLI the App names; ask mode, cannot remove its read tools). An answer is the JSON object that ends the output, on one line or many (`TryParseObject`). Model names are validated by `AiProviderConfiguration.IsValidModel` and no argument spans lines.
- Errors are classified (`AiGenerationErrorKind`: not signed in, unsupported model, unsupported CLI options, timeout, invalid output) and shown as one redacted line inside the AI control; Commit and Create keep working.
- Environment variables: the App sends the variables listed for the provider (`AgentEnvironmentStore.ResolveAsync`, Worker page Environment tab) as `environment` on `GenerateAiText`. The Worker checks every name and value again (`AiCliRunner.EnvironmentError`, rules in `Common/Ai/AgentEnvironment`) and applies them to the CLI process before its own protective variables (`GIT_DIR` and the other `GIT_*` removals, `NO_COLOR`, `TERM`), which therefore always win. Values are never logged.
- Known variables and fixes come from the adapter: `IAiCliAdapter.KnownEnvironmentVariables` is reported per provider in `GetHostInfo` / `GetAiProviders` (`knownEnvironmentVariables`) and feeds the name suggestions. Each entry also carries `currentValue`: what that variable is set to on the Worker host already (`HostEnvironmentVariables.Read`: the Worker process, then on Windows the user's and the machine's stored environment, since a service keeps the environment it was started with), sent only for an installed CLI and only for the variables an adapter names. The first successful host check of an App process (`HostInfoCache`, normally the startup check on Home) passes those values to `AgentEnvironmentStore.ImportHostValuesAsync`, which lists each for its agent unless the agent already gets that name from the list; later checks do not import again, so a row the user removed stays removed until the App restarts. `IAiCliAdapter.SuggestEnvironmentFix` names the variable for one recognized failure. Today only `CursorCliAdapter` has one: "unable to get local issuer certificate" (a TLS-inspecting company proxy whose root certificate is only in the Windows store) gives `NODE_OPTIONS=--use-system-ca`. A failed run that started, did not time out and did not already have the fix (from the request or the Worker's own environment) returns it as `environmentFix`. The Worker never retries. The App (`WorkspaceAiGenerationOperations`) stores the fix with `AgentEnvironmentStore.ApplyFixAsync` and sends `GenerateAiText` once more; the second answer's fix is ignored, so there is at most one retry. The result carries the warning `EnvironmentVariableAdded` (or the failure text says the variable was added), naming the variable and never its value.

The pinned provider per Workspace is local state (`Workspaces.PinnedAiProviderId`, `WorkspaceAiProviderPins`), never written to `graymoon.json`. User behavior is in 01 and 05.

---

## 11. Local hook listener

The Worker exposes a local loopback HTTP listener, normally on:

```text
127.0.0.1:9191
```

Managed Git hooks POST notifications to this listener.

The hook listener turns them into Worker notification jobs, which collect repository state and push it back to the App over SignalR.

Hook failure must not block the developer's normal Git command.

### Trust boundary

The listener is bound to loopback, but a loopback caller is not trusted: any local process, or a web page through a cross-site POST, can reach it. `HookListenerHostedService` therefore checks every request before a job is queued:

| Check | Answer when it fails |
|---|---|
| `Content-Type` is `application/json` (a browser form or "simple" fetch cannot send it without a preflight) | 400 |
| Body is at most 64 KB (`MaxBodyBytes`), declared or chunked; no more than that is buffered | 413 |
| Body is JSON with `repositoryId`, `workspaceId` and `repositoryPath` | 400 |
| `repositoryPath` is a working tree GrayMoon manages (`HookRepositoryPathPolicy`) | 400 |

`HookRepositoryPathPolicy` accepts a path that is an existing directory with `.git` (a directory, or the pointer file of a Feature worktree) and either:

- lies under a workspace root the App has named in a command since the Worker started (`KnownWorkspaceRoots`, fed by `WorkerRepositoryPaths.GetWorkspacePath`, at most 256 roots; beyond that the one named longest ago is dropped), or
- belongs to a repository whose hooks folder holds a GrayMoon sync hook for the same workspace and repository ids. This covers the time right after a Worker restart, before the App has sent a command, and a Feature worktree that is still being created. The check reads the `.git` pointer, `commondir` and the hook files; git is not started for an unvetted path.

A network path (`\\host\share`) is accepted only under a known root and is never probed otherwise. Rejections are logged as warnings with the reason; the response carries only the status code.

---

## 12. Browser synchronization

A separate Workspace synchronization hub (`/hubs/workspace-sync`) broadcasts server-side state changes to connected browser circuits.

Typical concepts include:

```text
ContextSynced / ContextRepositorySynced / ContextGitChangesUpdated   (carry a contextId)
WorkspaceSynced / RepositorySynced / GitChangesUpdated               (legacy, Workspace-level)
RepositoryError
```

See `04-runtime-communication-and-concurrency.md` section 17 for which events are sent per context.

Pages debounce refreshes and often reload only the affected rows.

Browser broadcasts are notifications to re-read persisted state, not authoritative state payloads.

---

## 13. Background jobs and page lifetime

Long-running Workspace operations must survive page navigation correctly.

The process-wide `OperationCoordinator` admits every Workspace mutation over `WorkspaceOperationRunner`, the hierarchical lock: structural operations lock the whole Workspace, ordinary operations lock one Feature context (see "App-side operation locking" in `04-runtime-communication-and-concurrency.md`).

`BackgroundJobService` provides circuit/page overlay handles over those operations.

Important design rule:

- the operation belongs to the process/application, not to a disposed Razor component;
- page components must not keep background work dependent on page-owned disposable state;
- navigating to another page should not make an unrelated job appear to have moved there.

---

## 14. Desktop mode

GrayMoon can run through a separate native desktop wrapper (GrayMoon.Desktop, WPF + WebView2), which starts the App as a child process with `--desktop <pipe-name>`.

Desktop integration provides native host behaviors such as:

```text
window context/title
open local repository folder
Explorer/native shell actions
clipboard/external URL integration
open a context or repository in Cursor, Claude or Codex (command line or Windows app), VS Code, Visual Studio, Terminal
install host prerequisites and the Worker (elevated helper)
startup Worker upgrade prompt
```

Desktop-mode hosting (`src/GrayMoon.App/Desktop/DesktopHostingExtensions.cs`):

- Kestrel listens only on the fixed loopback address `http://127.0.0.1:8384` (`DesktopPort`). The port is fixed because an installed Worker Windows Service has its `--hub-url` baked into the service command line at install time; it is the same port as Docker/dev hosting.
- If the address is in use, the App exits with code 62 (`AddressInUseExitCode`); Desktop's `AppProcessManager` maps that code to a "port 8384 is already in use" message. Keep the two values in sync.
- The startup named pipe reports the bound URL, PID and version to Desktop as the readiness signal, not as port discovery.

Desktop mode maps an extra hub, `DesktopNotificationHub` at `/hubs/desktop` (only when `isDesktopMode`). Messages:

```text
server -> Desktop   Notify, WorkspaceChanged, TopBarVisibleChanged,
                    WorkerUpgradeRequired (WorkerUpgradePrompt.ClientEventName)
Desktop -> server   SetTopBarVisible(bool), SetWorkerAutoUpdate(bool), UpgradeWorker() (WorkerUpgradePrompt.UpgradeMethodName)
```

`WorkspaceChanged` (window title and tray label) is sent by `WorkspaceTopBarService` only for a circuit of the Desktop WebView: a circuit whose request carried a user agent without the `GrayMoonDesktop` token is a browser tab, and it neither sends the message nor writes `DesktopWorkspaceContextTracker`. The Worker page uses the same answer for its Desktop-only parts and falls back to the page bridge probe only when the request is not known.

`Notify` (`DesktopNotification`, a Windows notification whose click brings GrayMoon to the front and opens `NavigationPath`, when it has one; Desktop shows it only while GrayMoon is in the tray) is sent when a Worker self-update ends and by `AgentDecisionDesktopNotifier` for each new agent request that waits for a decision (section 14A).

On every connect the hub replays the current `WorkspaceChanged`, `TopBarVisibleChanged` and any pending `WorkerUpgradeRequired`; the prompt carries `AutoUpdate`, the stored `Worker.AutoUpdate` setting (also the checkbox on the Worker page Install tab), and Desktop then calls `UpgradeWorker` without showing the dialog. `SetWorkerAutoUpdate` stores that setting. `UpgradeWorker` sends the Worker `SelfUpdate` with an `installUrl` of `{scheme}://{host}/api/worker/install`; a failed round trip while `IsSelfUpdateInProgress` is set means the install script already stopped the Worker and is treated as success. Concurrent installs (Desktop elevated install and Worker self-update) are serialized by the machine-wide mutex `Global\GrayMoonWorkerInstall` in the App-served `install-worker.ps1`, not by Desktop.

GrayMoon.App remains the core application.

Native OS process behavior belongs at the Desktop boundary, not in the normal web/container App.

---

## 14A. MCP server (Desktop only)

GrayMoon.App serves the Model Context Protocol at `/mcp` for AI agents on the same computer (Claude Code, Codex, Grok Build and the Cursor app). Code: `src/GrayMoon.App/Services/Mcp/`. SDK: `ModelContextProtocol.AspNetCore` 2.4.1, Streamable HTTP only (legacy SSE off), `StatefulForInitializeClients` sessions, server name `graymoon`, protocol floor `2025-06-18` (`McpHosting.ProtocolFloor`; an older `MCP-Protocol-Version` header is refused with 400). The Worker has no MCP dependency.

### Where it exists and who gets in

- Mapped only in Desktop mode, where the App binds `127.0.0.1`. Never in Docker. `AddGrayMoonMcpCore` (grants, tools) is registered everywhere so the Settings page and tests can resolve it; `AddGrayMoonMcpServer` and `MapGrayMoonMcp` run only in Desktop mode.
- `McpAccessState`: one installation switch, the `Mcp.Enabled` setting, default off. Off answers 404 at once.
- `RequestSecurityMiddleware` refuses any `/mcp` request that carries an `Origin` header (a browser page), before anything else.
- `McpAccessMiddleware`, in this order: switch off 404; peer not loopback 403; protocol below the floor 400; source over the failed-attempt limit (`McpFailedAttemptLimiter`) 429; missing, unknown or revoked bearer token 401 with a bare `WWW-Authenticate: Bearer`. There is no OAuth and no protected-resource metadata. A request that passes carries its grant as `HttpContext.User`; the grant is looked up on every request, so a revoked token stops at once, also inside a session.
- `McpGrantStore`: one active grant per client id (`claude`, `codex`, `cursor`; `McpClients`). Creating one revokes the client's previous grant. A grant of any other client id (an earlier build's `gemini`) is refused and not listed. A token is `gmcp_` plus 256 random bits in base64url (`McpToken`); only its SHA-256 hash is stored. Capabilities are a flag set (`McpCapabilities`); a grant always has Read. `CommitInFeatures` (`commit_in_features` for an agent) gives Commit inside a Feature only (`McpCaller.InFeature`), so what such a grant may do depends on the context (`McpCaller.DependsOnContext`). A grant can also have a ceiling (`MaxCapabilities`, null by default): what a person allows its client to ask for in one Feature at a time, only commit and push (`McpCaller.Elevatable`). See "Work authorizations" below. The last seen client name and version are recorded.
- `McpWorkspaceAccess`: a grant sees only Workspaces whose `Workspaces.McpEnabled` is on (the copy of `graymoon.json` `mcp`, 03 section 4A). Any other id is answered as not found, the same as a missing one.

### Tools and results

`McpToolCatalog` lists the `IMcpTool` registrations in a fixed order and dispatches calls by name; there are no resources, prompts, elicitation or Tasks, and `tools.listChanged` is false. `McpWireFilters` removes the SDK's logging capability from the initialize answer. Each tool's input schema is strict (`McpSchema`: `additionalProperties: false`, typed bounds); an argument that does not fit is a protocol error (`InvalidParams`).

Every result is built by hand (`McpResult`): the first text line is a status line, then compact JSON.

- Query: `result=<matches|no_match|empty_scope|not_ready|incomplete|unchanged> coverage=<complete|partial|unknown>`.
- Refusal (`isError` true, the call was understood but nothing was done): `refused reason=<Reason> nextAction=<action>`. A Workspace or context the grant may not see is `WorkspaceNotFoundOrInaccessible` / `ContextNotFound`.
- A receipt's `nextAction` follows from its state and outcome, unless the operation reports its own (`OperationReportDetail.NextAction`; `gm_feature_add_repositories`, `gm_feature_repair` and `gm_feature_create` with `repositoryIds` do, `gm_feature_create` for a Feature that is left in NeedsRepair, and `gm_return_to_default` with `wait` when it requested a person's review). A person's stop (`ask_user`) comes before both. `retry_same_call` means the same arguments with a new `idempotencyKey`: the old key returns the first receipt. `add_repositories` means that the Feature was created without the repositories that failed: they are added with `gm_feature_add_repositories`, because the name is taken now. `repair` means `gm_feature_repair`. `FeatureAdditionAnswers` gives each reason of an addition its status and next action, and throws for one it does not know.

The catalog is 14 tools: the 11 of 2026-12-20 (it was 24), `gm_feature_add_repositories`, `gm_feature_repair`, and `gm_authorization`, which is listed only for a grant with a ceiling that adds something (`McpToolDefinition.OptedInOnly`). A tool is there only when it needs what GrayMoon knows and `git` does not: the dependency order, versions and packages, CI, approvals, or many repositories at once. Restore, rolling back and removing a Feature are not tools: an agent can run `dotnet restore` itself, and a person rolls back or removes a Feature in GrayMoon (`gm_merge` still removes one it merged completely, with or without `wrap`). No old name is kept, since MCP had not been released. `McpCatalogExperimentTests` holds the exact list by grant (3, 14 and 13 tools for the three choices of Settings) against the stored earlier catalogs in `Fixtures/Mcp`, and `McpPayloadBenchmarkTests` holds its size.

A Feature can lack repositories of its Workspace, and the reads say so (`McpNonMember`, `McpFeatureGaps`):

- The first page of the status view has `absentRepositories` (id and name) with `addAbsentWith`, the tool that adds them, and `unfinishedRepositories`: those that are being added, need repair or are leaving, each with its state, stored error, message and next action. A Feature with every repository has none of them. `absentRepositories`, `edgesUnknown` and `affected` (for every context) show 20 repositories at most (`McpCutList`); the count beside each is the total, and `absentMoreIds`, `edgesUnknownMoreIds` and `affectedMoreIds` have the ids of the rest, for `repositoryIds`.
- A call that names such a repository is refused with the code of `RepositoryNotInFeatureException` and the next action that follows: `RepositoryNotInFeature` and `FeatureRepositoryAdmitting` with `add_repositories`, `FeatureRepositoryNeedsRepair` with `repair` (`ask_user` when a removal did not finish), `FeatureRepositoryLeaving` with `ask_user`. `RepositoryNotInContext` is for an id the Workspace does not have (`McpContextReads.RefuseMissingAsync`). The status view does not refuse, it lists them in `notInFeature`. `gm_workspace_prepare` and `gm_workspace_refresh` skip them with the reason.
- The dependencies view answers for every repository of the Workspace. The levels are those of the members. What leads to or from another repository comes from the projects of the main checkouts (`WorkspaceProjectRepository.GetOutsideDependenciesAsync`), and only the structure is taken: no version, level or branch. Each entry says `member`, the state of a repository that is none, and the `kinds` of its dependency; `note` says where they come from. A repository, member or not, without a project in the main checkouts is in `edgesUnknown` and makes the answer `partial`: a package of a version file does not count as a project. A reference to a package of an absent repository that was added inside the Feature is not shown. The view adds nothing to the Feature.
- The receipt of Update, of Update and Push and of Prepare lists each absent repository that a member in its scope depends on as a `Skipped` target with the reason `RepositoryNotInFeature` (`DependencyUpdateRunResult.AbsentDependencies`, also in the REST answer), also when the run failed or its push stopped it (`IDependencyUpdateLane.DescribeStoppedRunAsync`). A run that ends with an exception has no result to list them in. References to it and its lines in version files stay as they are.

The evidence view of `gm_workspace_status` (`Tools/McpEvidenceView.cs`) is for a commit message about changes the agent did not make. It scans local Git, takes the repositories and the mode `gm_changes_commit` would take (the same `ModeOf`, `IsTarget` and `MayCommit`), and returns what `IWorkspaceAiGenerationOperations.CollectEvidenceAsync` collects for them: totals and up to 30 ranked files per repository with line counts, fewer above 20 repositories, the rest counted. Paths pass the redactor and code is never returned. Read-only, tagged and conflicted repositories are named in `leftOut`, unread ones in `unknown`. It covers commits only; pull request text is written by GrayMoon in `gm_pull_request_create`.

```text
gm_workspace_status    the one read (WorkspaceStatusTool); scope: workspaceId and contextId, or path (the agent's working directory: the Workspace and context whose folder holds it, McpPathContexts); no argument at all lists the Workspaces this grant may see (McpWorkspaceListView). view:
                         status (default)  per-repository state; select attention|all, sinceRevision, cursor paging; or repositoryIds: named repositories, clean or not, each with a details object, and notFound (ids the Workspace does not have) and notInFeature (no member of the Feature: state, message, nextAction); the first page also says the Workspace, its Workspace repository, the profile's capabilities and the grant's access
                         files             the changed files of one, several or all repositories, grouped by repository, paged (McpFilesView)
                         dependencies      levels, ambiguous packages, and with repositoryIds what each depends on and affects, also outside the Feature (McpDependenciesView)
                         contexts          the Workspace context and its Features with lifecycle state and StateRevision, profile, Worker (McpContextList)
                       refresh: true reads local Git first (McpLocalScan) in the status and files views
gm_workspace_refresh   the existing Sync: clone missing, fetch, refresh state; pull: true then pulls, one after another and never pushed (Worker skipPush), what is behind after the fetch, where the policy allows it (IWorkspaceSyncOperations.PullBehindAsync); a repository whose fetch failed is not pulled; of several asked repositories, one that is not a member of the Feature is reported as skipped with the reason, and one asked for alone is refused; structural lock (LocalMutation)
gm_workspace_prepare   Prepare Workspace: fetch first, branch from the fresh remote base, then update and commit unless updateDependencies is false or the profile has no update; repositories on a tag are left out unless named; never pushes (LocalMutation; the update needs Commit and is refused without it)
gm_changes_commit      the Changes page's Commit, for many commits: a retry with the same idempotencyKey is answered first; then local Git is read in the same call (`McpLocalScan.ReadAsync`), so a file written a moment ago is committed and no refresh is needed. Without repositories it takes every repository the page commits (WorkspaceCommitModeHelper.IsRepositoryTarget; read only and tag ones left out by RepositoryOperationPolicy), in the page's offered mode (all changes when nothing is staged, else what is staged; a repository in conflict does not count for the mode, and its commit is a Failed target with the file and the reason while the others are committed; stageAll overrides, staging needs LocalMutation); repositories: [{repositoryId}] narrows it. When Git could not be read at all, or in a named repository, it is refused LocalGitNotRead and nothing is committed; otherwise a repository that could not be read is a Failed target and the others are committed. The repositories commit at the same time (GitChangesOptions.MaxParallelRepositoryOperations). Refuses DefaultBranchCommits (ask_user) until allowDefaultBranch (Commit); push: true is the page's "Push committed" in the same operation: exactly the repositories that committed, at once, without a package wait (also RemotePush, checked before anything is committed); a failed push keeps the commit and is named per repository. Inside the operation it first waits for the Git events that have arrived (`IWorkerSyncNotificationBarrier`), and after the commits, before a push, it stores the agent commit mark of each new commit (`03-data-model-and-persistence.md`, "Agent commit mark"); a mark that cannot be stored is a warning in the log and does not change the receipt. It waits up to 15 seconds and answers as soon as it is done. A complete success is one line ("Committed. <repository> <sha>, ... Not pushed."), no receipt (`McpOperationStart.BriefOnSuccess`); any other result, and gm_operation, gives the whole receipt. An own message per repository and waitMs are still accepted, no longer listed. `McpUnattendedCommitTests` holds the size of the answer and of the tool
gm_publish             everything that brings commits to the remotes (PublishTool), by mode; omitted: update_and_push where the profile updates dependencies, push in other profiles and when repositoryIds is given:
                         update_and_push   the combined Update and Push through IWorkspaceUpdateAndPushOperations.ExecuteAsync (McpUpdateAndPush); maxLevel; locks only its context
                         push              what the context has to push, or repositoryIds only (the receipt names the named ones with nothing to push and the others that are ahead); synchronized push only; locks only its context (McpPush)
                         update            Update dependencies level by level, committing each level, no push; structural lock (McpDependencyUpdate)
                       an argument of another mode is refused (NotForThisMode); the updates refuse DefaultBranchCommits until allowDefaultBranch (Commit; the modes that push also need RemotePush)
gm_pull_request_create Create PR as the New Pull Request dialog with its defaults: every eligible repository (PullRequestEligibility) or repositoryIds, the base from PullRequestBaseResolver (no baseBranch argument), title?, body?, draft? (both texts left out: the Workspace's pinned AI provider writes them inside the operation, refused NoAiProvider without one, and a failed generation pushes and opens nothing; body alone: title from the branch name); unpushed branches pushed first; at most 50; locks only its context (RemotePush)
gm_ci                  what CI says about the head commit of every repository of a context, through IWorkspaceCiProvider; wait; failed jobs with step and log lines (Read; see below)
gm_merge               the pull requests of a Feature or of the Workspace context in dependency waves under one merge authorization: plans, starts the operation, which requests the authorization, waits for the person, plans again, compares and runs (IWorkspaceMergeOperations); the receipt carries the plan; dryRun only plans; method only when the user named one; wrap=true runs the whole wrap (PlanWrapAsync), refused as WrapUnavailable, and takes no maxWaves or returnToDefault; a Feature's run that merges every open pull request pulls the main checkouts that are behind and removes the Feature last, under the same authorization; a Feature with no open and pushed pull request gets a run that only does these two last steps (Destructive alone), or the refusal RemovalCouldLoseWork with each repository's risks; refuses NeedsPullRequest, UncommittedChanges, MergeMethodNotAllowed and MergeMethodsUnknown before anything is requested; in a Feature it locks only the Feature; the Workspace context's run (returns repositories to default, its Sync adds repositories from graymoon.json) and a Feature's wrap take the structural lock (Destructive + Commit + RemotePush)
                       repositoryId: only that repository's open pull request (McpSinglePullRequestMerge, Destructive). GrayMoon passes the number and the head itself: the stored head of a pushed, up to date checkout, else HeadNotCurrent; refused OutOfDependencyOrder (ask_user, no override, no approval row) while a writable repository of a lower level has an open pull request on the same branch; without approvalId it requests the approval and answers at once with the approvalId and nextAction=wait; with it it waits for the decision ("Long waits"), reads the pull request again and merges once
gm_return_to_default   returns the safe ones without approval; for the others it requests one review at the end of the same call (only with Destructive, else the user is told to do it in GrayMoon) and names the approvalId (nextAction=wait), and a call with that id waits for the decision ("Long waits") and returns them; deleteRemoteBranches defaults to true as the dialog does, false keeps them; the remote delete does not need RemotePush: a remote branch with nothing to lose (every commit on it pulled, on a tip merged at its head or with nothing beyond the default branch) goes without approval, one that holds or may hold other commits makes the repository needs_review, and the approval (its summary names the remote deletes, its arguments and facts include them) covers the delete; structural lock (LocalMutation)
gm_authorization       asks a person to allow commit, or commit and push, in one Feature for a time (AuthorizationTool; Read, listed only for a grant with a ceiling). action: request (operations, note?, hours? 1 to 8, only fewer than the default 8), get (waits up to waitMs for the decision; request takes waitMs too; default 0, at most 1800000, see "Long waits"), release (gives it back). get and release of its own authorization also answer a client that may no longer ask, whose list no longer has the tool (`McpToolDefinition.ActionsWithoutOptIn`), so it reads that the authorization ended. Refusals: NotElevatable (request only), FeatureContextRequired, AlreadyActive (another request is open in this Feature), AuthorizationNotFound, ScopeRequired (no authorizationId and no workspaceId) and InvalidArgument (an argument that does not go with the action, or operations that name neither commit nor push). It never approves
gm_feature_create      New Feature from the current branches, with the dialog's defaults: no CodeGraph argument, the index starts when New Feature would tick it (CLI installed, switch not false), and the build is not followed in the overlay; the facade's lock joins the MCP operation; the new Feature does not become the Workspace's selected context, only a UI create does; a parent branch that is not on the remote is published by name first (ParentPublicationConsent.All, OpenWorld) and named in the receipt, a parent with unpushed commits is a Blocked receipt (LocalMutation)
                       repositoryIds: only these and the Workspace repository (CreateFeatureWithRepositoriesAsync); an empty list is refused EmptyScope. The receipt then has contextId (OperationReportDetail.ContextId, because the operation is structural), feature.rootFolder and one target per repository with the detail object of gm_feature_add_repositories, addedAutomatically for the Workspace repository when it was not named. One Source that failed: Partial, add_repositories. A creation that stopped was taken back: Failed, no contextId, create_with_different_name, also after a lost Worker reply. Refused before a change: Blocked with its own next action (FeatureCreateTool.ToScopedReport)
gm_feature_add_repositories  gives the Feature contextId the repositories repositoryIds, both required (IWorkspaceFeatureOperations.AddRepositoriesAsync, 04 section 5C). First AnswerAdditionWithoutLockAsync: a call that names only members is outcome=NoOp with every target and no operationId, also while another operation holds the Feature, and a call that cannot start is refused with a FeatureAdditionRefusals reason. Otherwise an operation that locks only its context. Each target has a detail object (folder, branch, parentBranch, baseCommit, reason, nextAction, usedDefaultBranch, localOnlyCommits, publishedParent, unpublishedParent) and the receipt a feature object (rootFolder; partial while the dependency levels are owed). A parent branch that is not on the remote is published by name, as in gm_feature_create (LocalMutation, OpenWorld)
gm_feature_repair            runs Repair of the Feature contextId (IWorkspaceFeatureOperations.RepairFeatureAsync, 04 section 5C), under the structural lock as on the page. First GetRepairRefusalAsync: what Repair refuses is refused without an operation, with a FeatureAdditionRefusals reason (RemovalNotFinished ask_user; FeatureNotReady and FeatureBeingRemoved wait; FeatureNotCreated create_with_different_name; NotAFeature fix_arguments). Targets are the repositories it tried, with folder, branch, reason and nextAction. NoOp when nothing needed repair, Partial when something was repaired and something failed, or when the Feature is ready with a warning (RepairFeatureResult.Warning, no CodeGraph index because its graymoon.json cannot be read), with nextAction none. A repository that fails again is ask_user; one that is still being added to a Ready Feature, or whose worktree could not be checked, is retry_same_call. The operation does not follow the CodeGraph build. It is safe to repeat, so a lost Worker reply leaves it Failed and settled (LocalMutation)
gm_operation           an operation this grant started (OperationTool): its receipt, with progress as an object (one-line message, stage, wait, per-repository CI rows; 04 section 4A); waitMs (default 5000, at most 1800000, see "Long waits") until it settles, or with afterSequence until it changes; from the journal once it left memory; targets all|problems: the per-target results, paged; cancel: true asks it to stop and places no hold; without operationId this grant's operations from the journal, newest first
```

The selection modes of the read never mix, so an answer is always about the selection that was asked: an argument that does not belong to the view is refused (`NotForThisView`), as are arguments without a scope (`ScopeRequired`), `repositoryIds` together with `select`, `sinceRevision`, `limit` or `cursor` in the status view (`SelectionConflict`), an empty list (`EmptySelection`) and `refresh` with a `cursor` or `sinceRevision` (`RefreshWithCursor`). The `unchanged` answer repeats the selection and the counts. `gm_operation` takes `limit` and `cursor` with an operation id only together with `targets`, and no `cursor` with `afterSequence`. Every cursor is bound to its context, selection and revision (`McpToolArguments.EncodeCursor`).

`gm_ci` (`Tools/CiTool.cs`) asks about the head commit stored for the context itself, never the shared link, after the Git events on their way were applied (`IWorkerSyncNotificationBarrier`). A commit that is not pushed was never seen by CI and is `not_pushed`, not the result of the commit before it; an answer the provider did not give is `unknown` and makes the coverage partial. Passed repositories are only named. For a failure it reads the failed jobs, at most 6 logs a call and lowest dependency level first, and returns the lines that report an error with a little context (`CiLogExcerpt`, at most 40 lines of 400 characters), redacted like any evidence. `wait: true` waits ("Long waits") until the first failure, until nothing is pending, or until the wait limit of the call. It reads only the repositories with a pending CI run: every 6 s in the first minute, then every 30 s or 2 s for each pending repository, whichever is longer. A repository the provider did not answer for during the wait (`CiCommitStatus.NoAnswer`, set only where the read of `GitHubActionsCommitCi` fails without a refusal of GitHub, so not for a rejected token or a missing repository) is read again; at the wait limit it is `unknown` with the last error, and the answer tells the agent to call again. `Unknown` for another reason, such as a missing connector or an unknown conclusion, ends the wait for that repository. A commit whose CI run does not start counts as pending for 5 minutes, counted across calls for each grant, context, repository and commit (`McpCiWaits`, which forgets a time when the run starts or 30 minutes after the last read); after that the repository is not pending, its state stays `not_started`, never green, and its text says that no CI run started for this commit within 5 minutes. A run that waits for a person is not pending. The commits are the ones from the start of the call. While it waits, `McpCiWaits` (singleton, in memory) holds one entry per grant and context, which the Agents page shows and its dot counts as running; it is no operation (no lock, no journal), and it outlives a call that answered pending by 30 s so that the next call carries it on. Read only repositories are left out unless named. A Workspace without a CI provider is refused (`NotSupportedByProfile`). It is read only: nothing is started, rerun or cancelled. In the GitHub provider a commit without a run follows the merge run's rule: only an earlier run that a push or pull request started means this commit gets one too. Test anchors: `McpCiToolTests`, `CiCommitStatusTests`.

A push plan is built from stored state, which did not know a commit made a moment before. `McpPush` therefore waits for the Git events on their way (the same barrier) before it plans, so commit and then push need no refresh between them; agents used to run one each time.

Every read comes from the database GrayMoon already keeps (`McpContextReads`), and no tool takes a repository file path. `gm_workspace_status` with `path` is how an agent finds where it works: `McpPathContexts` resolves the folder of every context of every Workspace (`IWorkspaceContextPathResolver.GetContextRootAsync`, off Workspaces too) and takes the deepest folder that holds the path (separators equal, no case for a drive-letter path). When the matched Workspace's stored switch (`Workspaces.McpEnabled`, a copy) is off, its `graymoon.json` is read (`IMcpSwitchFile`, `GetMcpSwitchAsync`, which refreshes the copy): a file that says on makes it open at once, a file that cannot be read answers `WorkspaceSwitchNotRead`. A context of a Workspace that is off answers `WorkspaceNotOpenToAgents` without its name or ids, a path in no folder `NotInWorkspace`, and a path in no folder while some Feature folder could not be resolved `PathNotResolved`; each tells the agent to ask the user and never to pick another Workspace. The server instructions and the graymoon-workspace skill send the agent there first (Edx1 was taken for the GrayMoon folder on 2026-12-15, when only Edx1 was on). The one read that reaches the Worker is the local status scan (`McpLocalScan` over `IGitChangesWorkspaceScanner`, the Git Changes page's own scan: `git status` in the read pool, no fetch, at most 20 s): the status and files views run it when the caller passes `refresh: true`, and the files view also for a repository that never had a good read. The files view says `source` (`local_git` or `stored`); the status view says when the scan could not run and the state is the stored one. A repository is unknown when no read ever brought a result or when its last read failed, and unknown state is never reported as clean. `unknownCount` counts both kinds. In the status view `changesState` is then `unknown` (no read, or no checkout) or `error` (the last read failed, with its text in the details); the counts of the last good read stay beside `error`, and there are none without one. The files view lists each of them in `unknown`, with `error` when a read failed, also when files of its last good read are in the answer; the coverage is then `partial`. When no asked repository ever had a good read, the files view answers `not_ready` with the reason `ReadFailed` (each of them failed) or `NotScanned`, and a `nextAction`: `start_worker`, `ask_user` when Git or the Worker answered each read with a failure, else `retry` (`NoAnswer`, `ScanTimedOut`, or no read). The evidence view leaves the unknown ones out of the repositories and of the mode, as `gm_changes_commit` does. The first status page, the contexts view and the Workspace list also say what the calling grant may do (`McpAccessInfo`); for a grant with a ceiling the Workspace list and the status add `elevatable`, what it may ask for in this context (empty outside a Feature), and `authorization`, its open work authorization there (id, state, operations, `expiresAt`). In the first status page these two stand beside `access`. The first status page, the contexts view and the Workspace list also report `mcpContract` (`McpToolContract.Version`). Cursors are opaque, bound to their query and revision; a foreign or stale cursor is refused with `CursorStale`.

The Agents page (`Components/Pages/AiOperations.razor`, nav item and `AiOperationsNotificationDot` while MCP is on) reads and decides through `AiOperationsControls` (scoped per circuit, `Components/AiOperations`): the coordinator's unsettled AI operations (`ListAllActive`), pending approvals, open merge authorizations, pending and approved work authorizations, holds and the journal. `AiOperationsView.Attention(workspaceId)` gives the dot two counts, items that need a person (approvals, pending merge and work authorizations, holds, RecoveryRequired receipts) and running AI operations, for one Workspace in the Workspace menu (the dot's `WorkspaceId` parameter: the solid red dot of the other menu items for a person, a hollow blue ring for running) or for every Workspace in the main menu, which shows only the solid dot. It is the only caller of the human-only methods (`HumanOnlyDecisionConventionTests`: approve, deny, revoke, release a hold, `OperationJournal.ResolveRecoveryAsync`), and Abort is `RequestCancel` as `OperationActor.Human` (the coordinator places the hold). The stores raise `Changed` on every write and the controls forward an AI operation's change as `Changed` only when its execution state changes, so the page, the dot and the corner cards re-read the database without polling and never for progress. Progress in the same state raises `ProgressChanged` instead, at most once a second (`ProgressInterval`: a rate limit of UI updates, not a retry), and only while an Agents page listens. The page then replaces the running operations it shows with their current in-memory snapshots (`WithCurrentProgress`) and renders only when one is newer; it does the same with every view it loaded, because a load reads the operations before the database. So every running tile shows its operation's message, wait, CI fields and repository rows within about a second. The dot and the corner cards show no progress and do not listen. An approval, a merge authorization or a work authorization that runs out changes no row: the controls therefore set one timer to the first end among all they loaded and raise `Changed` then (when the read after that fails, once more 10 seconds later), and the page leaves out what is past its time on every render. The page sorts the tiles itself, whatever order the stores return: the groups are waiting (pending requests, holds, receipts to review), running (operations and CI waits) and allowed (approved work authorizations, approved and running merge authorizations), each newest first and by id at equal times. A request tile reports its confirm step (`AgentRequestTileBase.OnConfirming`); until it ends, the page keeps the order the waiting group had when the step began and puts tiles that arrive directly under the confirming one (`InPlaceWhileConfirming`). The corner cards ignore the report. Test anchor: `AgentTileOrderTests`. The same requests are cards in the corner of every page (section "Messages").

`AgentDecisionDesktopNotifier` (hosted singleton) sends Desktop one `Notify` per new request id, without a path: a click brings GrayMoon to the front, where the request card is. The App does not know the window: Desktop shows a `Notify` only while GrayMoon is in the tray and drops it otherwise, and a dropped one is not shown later. It subscribes to the three stores and `McpAccessState`, uses the same projection as the cards, and keeps the announced ids that still wait in memory. It reads and announces only while a Desktop is connected to the hub (`OnDesktopConnected` with the connection id), so a request that already waited when the App started is announced once, when Desktop connects. An id counts as announced only when a connection that was there before the send is still there after it; otherwise the next connection announces it. The title is the request; the message has the place on one line and the client on the next, never the agent's note or summary; each name is one line of at most 60 characters (`AgentRequestText.OneLine`, also in the closed-up cards), because a Feature name may be 100 characters long and may hold Unicode line separators. In Docker the hub is not mapped and nothing is sent.

Destructive tools (`McpApprovalGate`): a call without an approval id requests an `OperationApprovals` row bound to grant, intent, scope, the arguments and the facts shown; a call with the id refuses before admission unless a person approved it (`ApprovalPending`, `ApprovalDenied`, `ApprovalExpired`, `ApprovalNotFound` for another grant or intent) and uses it inside the admitted work against facts read again, so it is consumed only by work that runs. An operation that ends before it uses the approval leaves it approved, and the next call with it can start the work. The approval records the operation that used it (`ConsumedByOperationId`, written in the update that sets `Consumed`): a call of the same grant and intent with a used approval gets the receipt of that operation, and so does an operation that finds its approval used by another one. `ApprovalUsed` is the answer only when the journal does not know that operation any more. A person's decision only changes a row and no message goes to the agent, so a call with the `approvalId` of a pending approval waits for the decision (`OperationApprovalStore.WaitForDecisionAsync`, woken by the store's `Changed` event, held by `McpCallWait`, see "Long waits") and reads the Workspace access and the facts only after it. This applies to the single merge of `gm_merge` and to `gm_return_to_default`. The call that requests the approval does not wait for the decision, so the agent has the id before it tells the person: it answers with the `approvalId` and `nextAction=wait`. A wait that ends undecided answers `ApprovalPending` with `nextAction=wait` and the agent calls again. The merge run of a Workspace or Feature does not hold the call: a client cancelled such a call before the person decided (Edx1, 2026-12-15), so the operation it starts requests the authorization and waits for the decision itself (`MergeAuthorizationStore.WaitForDecisionAsync`, up to `RequestLifetime`, holding its lock (the Feature, or the whole Workspace in the Workspace context) while it waits); a denial, revocation or expiry ends it Blocked with nothing merged, and a cancelled wait closes the request. A retry with the same `idempotencyKey` is answered from the operation before anything is planned (`McpOperations.ReplayAsync`). A request that was pending when the App stopped belongs to no operation any more: approving it runs nothing, and it expires after 30 minutes. After the approval the plan is made again and compared line by line with the stored one (`McpMerge.PlanLines`, `MergeAuthorizations.PlanLines`: level, pull request, head and method of the repositories in scope, what returns to default, the base checkouts of a wrap); a repository the run does not touch is no difference, and `ChangedSinceReview` names each repository with the old and new value. Both stores log the request, the decision and the use at Information. The removal at the end of a Feature's wrap never sets `AllowDiscardUncommitted`, `AllowForceDeleteLocalBranches` or `AllowUnlockWorktrees`. It sets `DeleteRemoteBranches` by the Remove dialog's rule (`RemoveFeatureRepositoryPlan.HasRemoteFeatureBranchToDelete`: some Feature branch was pushed), whether or not the grant has RemotePush (decided 2026-12-17): the person authorizes the wrap, whose plan says that the Feature is removed. It waits for the queue's `Completed` event of that Feature and cannot be cancelled once queued, as on the page. The single merge uses the page's Workspace-level read-only check and sends the expected head to the provider. The merge workflow (`IWorkspaceMergeOperations`, `Services/Merging`; Merge Workspace or Merge Feature on Agents) runs in a Feature or in the Workspace context, one dependency level per wave (the lowest level still open; `maxWaves` is the number of levels). A Workspace without dependency levels (the Basic profile, `WorkspaceCapabilities.UsesDependencyGraph` false, `MergeContextFacts.UsesDependencyLevels`, `MergePlan.UsesDependencyLevels`) has one wave (`MergePlan.WaveOf`, "Wave 1"): the order of its merges does not matter, so every pull request in scope merges in that wave, with no Return to Default before it and no Update and Push, and `returnToDefault` false is not limited to one wave; the wave still waits for the checks of all of them and merges none while one cannot (decided 2026-12-21: such a run used to stop with "The dependency level of the remaining pull requests is unknown" and merge nothing). In a Workspace with levels, a pull request in scope without its level refuses the plan before an authorization is requested (`WorkspaceMergeOperations.LevelsUnknownRefusal`, `nextAction=ask_user`: refresh the context), so the run never stops on it. Repositories on the merged branch with uncommitted changes (staged, changed or in conflict, from the stored Git Changes status) are `MergePlan.Uncommitted`: the plan is refused with `UncommittedChanges` and `nextAction=ask_user` before an authorization is requested, and a wave that finds any stops the run before it updates, pushes or merges anything, so a person decides what happens to them; both name up to 5 paths per repository (`MergeTarget.UncommittedPaths`). Every repository merges with its own method (`MergeRun.Methods`): the requested one, else the merge dialog's default, the first of squash, merge and rebase that the repository's switches and its base branch's rulesets allow (`GitHubPullRequestMergeService.GetMergeMethodsAsync`, `ApplyBranchRules`). A method some repository forbids refuses the plan (`MergeMethodNotAllowed`), as does a repository GitHub did not answer for (`MergeMethodsUnknown`); rulesets that could not be read are named in the summary the person approves. In the Workspace context with `returnToDefault`, a wave first returns every repository at or below its level that is still on the merged branch with nothing to merge and nothing to lose (`MergeTarget.ReturnsToDefault`: not read only, no uncommitted changes, and no pull request with 0 commits beyond the default branch, or a merged pull request) through `IMergeSteps.ReturnToDefaultAsync`, so the level never pins a producer's branch version; one it does not return stops the run before the Update and Push (confirmed by `In_the_Workspace_context_a_lower_level_without_a_pull_request_returns_before_the_next_levels_Update_and_Push`, issue 2, 2026-12-17: such a repository used to stay on the branch until the end of the run). A wave then runs Update and Push up to that level only (`IMergeSteps.UpdateAndPushAsync`, `MaxLevel` = the level), so the level's pins move to the versions its merged producers have on the default branch and the push lane waits for those packages; it is refused before anything changes when it would commit on a default branch (`GetDefaultBranchReviewAsync`, the same rule as `gm_publish`), and the wave is not merged. The context is then read again, and a repository that gained commits without a pull request stops the run. Every pull request of the level is then made ready before any of them merges: the provider's head equals the context's pushed head (upstream set, nothing outgoing), there is no conflict (`dirty`, `behind`, `draft` or not mergeable stops), GitHub has computed mergeability, and in a Workspace that uses GitHub Actions the check runs of the head commit passed (`IMergeSteps.ReadChecksAsync`; `GitHubPullRequestMergeService.SummarizeChecks` counts every check run of the commit, from every page: a later attempt replaces an earlier one of the same name only within its check suite, so a job that runs for the push and for the pull request counts twice and both runs must have passed. The workflow runs of the commit (`GetWorkflowRunsForCommitAsync`) say which suites are out of date: when a workflow ran more than once for the same event and head branch on that commit (a reopened pull request, a run cancelled by its concurrency group), only its newest run counts; a run of another branch on the same commit replaces nothing and counts too. A newest run that has no check runs yet counts by its own status, whether it replaces an older run or not: queued is pending, `startup_failure` is failed. A newest run that is not completed is pending for as long as it is not, also when all its listed jobs are done, because GitHub creates the check of a job that needs another one only after that one. A suite without a workflow run belongs to another app and counts, and so does a run without a suite. A list of check runs or workflow runs that could not be read, or not whole, is `ChecksState.Unknown` and is read again at the next poll, never taken for a commit without CI; a commit without check runs waits only while a run started by a push or a pull request (`event` push or pull_request*) is on the branch, and counts as without CI otherwise: runs started by hand or on a schedule never mean a new commit gets CI, `MergeSteps.WithoutCheckRun`); the level's merge methods are read again right before its first merge, and one that is no longer allowed stops the level whole; pending states are waited for on the App's clock for all pull requests of the level together: every 15 s poll reads each one not yet ready, against one deadline for the level, 30 minutes after the wait started (`MergeTiming.ReadinessTimeout`), so a level never waits longer than that whatever its number of pull requests; a conflict or a red check stops the wait at once, the deadline stops it with every pull request not yet ready named, and either way nothing of the level is merged (confirmed by `The_pull_requests_of_a_level_are_polled_together_and_the_report_carries_the_level_deadline` and `A_level_times_out_at_one_deadline_not_one_per_pull_request`, 2026-12-17: each pull request used to have its own 30 minutes, one after another). The level's CI report (`ChecksWaitProgress`, one row per pull request) carries that deadline, so the Agents tile and `gm_operation` show the time left. Reviews are not judged: each merge is tried even when GitHub reports `blocked`, since the person's token may be allowed to override a required review, and the first merge GitHub refuses stops the whole run (merged repositories of that level stay on the branch for a person to return); after the wave it refreshes the context's pull requests and syncs it (in a Feature, merged producers then use the version at the default branch tip, `ApplyDefaultTipVersionsForMergedFeatureReposAsync`). A level above the next one is never updated or pushed by an earlier wave. It checks the authorization before every merge, stops at the first wave that does not merge completely, at the wave limit or when the authorization ends, and reports a merge whose reply was lost as Unknown without sending it again. In a Feature it deletes nothing; the Feature is removed afterwards. In the Workspace context a merged producer's version is only known once its checkout is on the default branch, so right after each wave, before the refresh, the level returns to the default branch as the merge dialog's Return To Default does for all repositories of the level: the merged repositories and the level's other repositories still on the merged branch without an open pull request, through `IMergeSteps.ReturnToDefaultAsync`, which is the dialog's own `IWorkspaceSyncOperations.ReturnToDefaultBatchAsync` (fetch, forced pull request refresh, the return refused where commits could be lost, local branch deleted, and the remote branch deleted after a merged pull request where the provider did not delete it; called directly, since the run of the Workspace context already holds the structural lock). A repository it does not return stops the run before the next level. When nothing is left to merge, every other repository still on the merged branch (the branches of the authorized pull requests, fixed at the first wave) returns the same way, one batch per dependency level, lowest first; one that is not returned stays and makes the run Partial. With no open pull request at all in the Workspace context, the merged branches are the branches the writable repositories are on (`MergePlan.Branches`, `WorkspaceMergeOperations.WorkingBranches`): `MergePlan.CanRun` is true when a repository `ReturnsToDefault`, and `gm_merge` requests an authorization for a return-only run (empty merge scope, `returns` by level) instead of answering `NoMatch`; the run merges nothing and returns them lowest level first. A repository with commits on such a branch is still `NeedsPullRequest`. In a Feature nothing returns. `gm_merge` `returnToDefault` (Workspace only, default true; stored on the authorization) set to false returns nothing and is allowed for one level only (`maxWaves` 1), since the next level would pin the producers' branch versions; the engine refuses such a run of more levels before it merges. A repository with no open pull request whose commits beyond the default branch sit on a merged branch is `NeedsPullRequest` (the stored `DefaultBranchAheadCommits`; an unknown count blocks nothing): `MergePlan.CanRun` is false and `gm_merge` refuses with `NeedsPullRequest` and requests no authorization, and a run that meets one (Update and Push gave it a dependency commit) stops before the next wave, since the authorized scope never grows. Test anchors: `MergeEngineTests`, `McpMergeToolTests`.

The wrap ("wrap the workspace up", `gm_merge` `wrap`, `MergeRun.Wrap`, stored as `MergeAuthorizations.Wrap`) is the same run with the steps around it that hand a context back ready for the next development, decided by GrayMoon from its state; the agent passes only the context and `wrap`. `PlanWrapAsync` refuses (nothing requested) while any writable repository of the context has uncommitted changes, on whatever branch; the merged branches are the pull requests' branches and the branches the writable repositories work on, in a Feature too; the pull requests to open are the ones the New Pull Request dialog would open, each to the base it preselects (`McpPullRequestPlans` with `refuseWhenNone` false, `PullRequestBaseResolver`), and a repository that needs one GrayMoon cannot open refuses the plan; pull requests to open need the Workspace's pinned AI provider to be available (`AiProviderMenu.Pinned`), with no fallback text. In a Feature every repository in scope needs its main checkout on the branch its pull request merges into (the Feature's recorded parent, else the default branch), clean, with an upstream and nothing outgoing (`WorkspaceMergeOperations.BaseCheckoutProblem`), and the run locks the whole Workspace. The run plans the wrap again under the lock and compares it with the approved one (`McpMerge.PlanLines`: the merge plan, the pull requests to open, the base checkouts, the follow-up), then opens the pull requests first (`IMergeWrapSteps.OpenPullRequestsAsync`: planned again and compared with the approved ones, text from `GeneratePullRequestTextAsync`, then `McpPullRequestOpener`, the Push and Create that `gm_pull_request_create` uses); anything not opened stops the run before a merge. In a Feature, after each wave and before its refresh, the main checkout of every merged repository is checked again and pulled (`IWorkspaceSyncOperations.PullWithoutPushAsync`), so `GetGitVersionAtDefaultTip` reads the merged version at the base tip and the next level is pinned to it; one that cannot be pulled stops the run. Without dependency levels the pull requests to open merge with the others in the one wave, and the Update and Push of the main checkouts is not run (`WrapPlan.UpdatesWorkspace` false); with levels, a pull request to open whose level is unknown refuses the wrap before anything runs. When nothing is left to merge, a Feature whose base is not the default branch gets Update and Push of the main checkouts (all levels, refused before a default-branch commit), then the main checkouts that are behind are pulled (`IMergeWrapSteps.PullMainCheckoutsAsync`, described below), and then the Feature is removed through `IFeatureRemovalQueue` (pushed Feature branches deleted on the remote, as the Remove dialog ticks) only when the Remove dialog's review shows no risk (`FeatureRemoval.Risks`, the same checks as for a leftover Feature, listed below: a merged pull request speaks only for the commit it merged, so a repository with later commits on its branch keeps the Feature; commits not on the default branch count only when they are the Feature's own, `RemoveFeatureRepositoryPlan.HasOwnCommitsNotOnDefault`, see Remove Feature in `05-user-capability-reference.md`); otherwise it is kept and the run reports why. In the Workspace context the run ends with the usual Return To Default. `IMergeWrapSteps` is registered by `AddGrayMoonMcpCore`. A plain merge run of a Feature ends with the same pull and removal: when its plan leaves no pull request open (`maxWaves` covers every level), the person reads the removal in the summary they authorize, the plan lines record it, and `MergeRun.RemoveFeature` runs it when nothing is left to merge, after one more check of the authorization. A run that leaves levels open, a run that stops early and the merge of one pull request (`repositoryId`) keep the Feature. The removal goes through the queue of the Remove dialog, which takes no Workspace lock, and the pull before it is an operation of its own, so this run still locks only the Feature.

The pull before the removal (in a merge run, a wrap and a leftover Feature's run) is `IMainCheckoutsPull`: a fetch of every repository of the Workspace that began after the last merge, then `PullBehindAsync` for each one that is behind, on the branch it is on, never a push. The authorization is checked before it and again after it, right before the removal. The plan has one constant line for it ("pulls the main checkouts"), because which checkouts are behind is known only after that fetch and must not read as a changed plan. The receipt has one result for each repository that was pulled, skipped or not pulled, beside the result of its merge. A pull that did not work never stops the removal: the run is then Partial, also when it merged nothing, and its summary names at most three repositories with their reasons and counts the rest. The removal queue is not told to pull again; it still fetches.

The removal ends the run as follows. A Feature kept because of a risk ends the run Partial, with the reason. A GitHub pause (rate limit) or a failed answer at this final review therefore keeps the Feature although every pull request merged; the run neither waits nor reads again. When every risk is one that can pass (GitHub did not answer, a status that could not be read, commits that could not be counted; `FeatureRemovalRiskKinds.CanPass`), the summary tells the agent to call `gm_merge` for the Feature again later, which plans only the removal under a new authorization; for any other risk it says that a person removes it. Test anchors: `MergeWrapEngineTests`, `McpMergeToolTests`.

A leftover Feature (`gm_merge` in a Feature where no pull request is open and pushed; no wrap, no `repositoryId`; decided 2026-12-23) gets a run that only pulls the main checkouts and removes it. `IWorkspaceMergeOperations.PlanLeftoverRemovalAsync` reads the Remove dialog's review before anything is requested. Planning, also with `dryRun`, reads GitHub and the Worker: the review refreshes the stored pull request rows of the Feature, and this happens before the check for commit and push. Without the Worker the answer is `WorkerUnavailable`, for a dry run too. The plan is made again after the review; when the refresh found an open and pushed pull request, or the plan is refused, the call goes on as for every merge (capability check included). When the only risks are commits without an open pull request or an open pull request that is not pushed, the answer stays `NeedsPullRequest` (`nextAction=fix_arguments`: `gm_pull_request_create`, or `gm_publish` for the open one), and `UncommittedChanges` (`nextAction=ask_user`) when there are uncommitted changes beside such work, which tells the agent never to commit conflicts or changes in a read only or tag-pinned repository (`FeatureRemovalRiskKinds`). Any other risk makes it the refusal `RemovalCouldLoseWork` (`nextAction=ask_user`), which names each repository with its risks and its uncommitted files, and says that ignored files are not listed; a review that cannot be read answers `RemovalNotReviewed`. Without a risk one operation starts and waits for the person like every merge run: the same `MergeAuthorizationStore`, lifetime and Feature lock. Its plan lines hold each repository with its state, `MergeAuthorization.OnlyRemovesFeatureLine` (by which the Agents page shows Remove Feature instead of Merge Feature) and whether pushed branches are deleted on the remote. After the approval the plan is compared (a pull request opened since is `ChangedSinceReview`), then `MergeRun.Leftover` goes straight to the last steps of a Feature's run: a check of the authorization, the pull of the main checkouts, one more check, the review read again (`IMergeWrapSteps.RemoveLeftoverFeatureAsync`; a risk keeps the Feature and the outcome names it), and the same queue. When the authorization or the access ended in between, the reason says that the Feature was not removed. Remote branches are deleted only when the person read that they are. The risks are `FeatureRemoval.Risks`, one list for this run and for the end of a merge run or wrap: a status that could not be read, uncommitted changes, conflicts, unpushed commits, the Feature's own commits without a merged pull request, a locked worktree, a worktree that is not on the Feature branch (a detached HEAD or another branch; not asked of a read only or tag-pinned repository, which has no Feature branch), an open pull request, a Feature branch that is not at the commit its pull request merged (commits pushed after the merge would be lost with the remote branch), and a count of commits that is missing. A pull request state GitHub did not answer for is a risk only for a branch with commits beyond the default branch; a branch without any has nothing to lose. The removal of a leftover Feature needs "ask to merge or remove" (Destructive, in the grant's base) and neither commit nor push (`McpMerge.NeededForRemoval`), because it commits and pushes nothing; a merge still needs commit and push too, asked for once the plan shows that there is one. Test anchors: `McpLeftoverFeatureTests`, `RemoveFeatureDetachedRepositoryRiskTests`.

Return to Default for agents (`Tools/ReturnToDefaultTools.cs`, `McpReturnToDefault`) reuses `IWorkspaceSyncOperations.AnalyzeReturnToDefaultAsync` (fetch and pull request refresh) and `ExecuteReturnToDefaultAsync`, with its own, stricter safety rule: a repository is safe only when no commit can be lost - its HEAD is the commit its merged pull request merged (the analysis now collects that head SHA in `WorkspacePullRequestService.RefreshPullRequestsAsync`, so a squash-merged branch whose head branch GitHub deleted and the fetch pruned still counts), or it has nothing beyond the default branch, or its pull request is merged and every commit is pushed (a closed pull request does not count, an unreadable pull request state never counts as merged, and an ahead, upstream or unpushed count that was never computed is never read as zero: the plan carries `AheadOfDefaultIfKnown` and `HasUpstreamIfKnown`), there are no uncommitted changes, and, when its remote branch is to go, the remote holds nothing that was not pulled or merged. A safe repository is returned with its local branch deleted, with force (`AllowForceDeleteLocalBranch`) only for a merged pull request so that git itself keeps a branch whose stored count was stale, and its remote branch deleted only when its pull request is merged and `deleteRemoteBranches` is on (the default, as the dialog's ticked box; a safe return of an unmerged branch keeps its remote copy, so what that copy holds never makes the return need review); pull requests are never closed. Any other repository needs review: without an approval it is left untouched, reported Blocked and put in the review the call requests (the receipt then says `nextAction=wait`), with one it runs only when the facts read again inside the admitted work (branch, head, ahead, outgoing, incoming, upstream, pull request, uncommitted, remote choice) still match what the person approved, else nothing at all runs (`ChangedSinceReview`). A Feature context is refused (`NotWorkspace`); a finished Feature is wrapped up, removed by `gm_merge` when nothing is left to merge, or removed by a person.

Work authorizations (`WorkAuthorizationStore`, table `WorkAuthorizations`): a client whose own permissions (the base) stop below commit or push can be allowed to ask for them. With "Work in Features" that is the push: it commits in a Feature without one, and an authorization for a commit alone is refused as already allowed. Without a ceiling that adds something to the base nothing here applies and a grant is answered from its base alone, except that `gm_authorization` `get` and `release` still answer about the grant's own earlier authorizations.

- The ceiling is part of the one choice a person makes per client in Settings (`McpGrantStore.SetAccessAsync` writes the base and the ceiling in one transaction): Commit and push for **Work in Features**, nothing for the other two. It holds commit and push only and can never add merge or removal. What the base already gives in a Feature is no extra (`McpCaller.Extras`). Replacing or renewing a token keeps both.
- `gm_authorization` `request` makes one pending row for the grant and the Feature; it lapses after 30 minutes. One row per grant and Feature is open at a time; the same request again returns it. The person approves it on the Agents page for 1 hour to 7 days (preselected: the hours the agent asked for, else 8 hours), denies it, or revokes it later. While it waits the answers say `nextAction=wait`, so the agent goes on with other work; a denied, expired or revoked one says `ask_user`. A denial places no hold.
- `McpEffectiveAccess.ResolveAsync` is the one answer to "may this client commit or push here": the base, Commit in a Feature for a grant with `CommitInFeatures`, plus the operations of an approved, unexpired authorization of the same grant and Feature, never above the ceiling. It reads the database for every question and every client, never the grant the call came with, so a revoked or reduced grant, a changed ceiling and an ended authorization count at once, also after a long wait. `gm_changes_commit`, `gm_publish`, `gm_pull_request_create` and `gm_workspace_prepare` ask it before they plan, and `McpOperations.StartAsync` asks again before it admits any operation. The last use is recorded (`TryUseAsync`) before the work may run; when the authorization ended in between, the operation settles Blocked and nothing was changed. That receipt keeps its idempotency key: the refusal (`AuthorizationRequired`) carries the `operationId`, and both it and the receipt say that a retry needs a new `idempotencyKey`, also once a new authorization is approved. When the client's own permissions grew in between, so nothing is missing any more, that refusal says to run it again with a new key (`nextAction=fix_arguments`) instead of asking the user. The journal row keeps the authorization's id.
- A tool is listed when the ceiling covers it, not only the base. So a listed tool can answer `AuthorizationRequired` (`missing`, `elevatable`, `hint`; `nextAction=ask_user`, or `wait` while a request for exactly that is waiting) until a person approved an authorization for that Feature. For a grant whose ceiling adds nothing to its base the list holds only what the base covers.
- A merge (`gm_merge`) and a reviewed return to default wait for a person's approval of their own. They need Destructive in the base and take commit and push from the ceiling (`McpEffectiveAccess.CoversWithOwnApproval`; the removal of a leftover Feature needs neither); a work authorization is neither needed nor used, and never allows a merge.
- It ends at its time, when the person revokes it, when the agent releases it, when the grant is revoked, and when a person cancels an AI operation of that grant in that Feature (which also places the hold, 04 section 4A).
- It also ends when a person changes what the client may do: `SetAccessAsync` marks, in the same transaction, every pending or approved authorization of the grant as Revoked that has an operation above the ceiling now (`McpCaller.Ceiling`), or that adds nothing to the base any more (`McpCaller.Extras`). So an approved commit and push stays when the base is raised to include commit, and its push still works. The whole authorization ends, not only the part above the ceiling, and raising the ceiling again never brings it back. It returns how many ended (`McpAccessChange`), and Settings says so.
- It ends when its Feature is removed. Every deletion of a Feature context (Remove Feature, also at the end of a merge run or wrap, and Roll back) and of a Workspace goes through `RemovedContextApprovals`, which ends in the same transaction what is open there: pending and approved work authorizations and merge authorizations become Closed, pending and approved one-time approvals become Expired. A deletion that fails ends nothing. After the commit the stores raise `Changed`, so the Agents page, the dot, the corner cards and the desktop notifier drop them at once, and a `gm_authorization` `get`, also one that waits, answers `closed` with `nextAction=none`. A Running merge authorization is left alone: it belongs to a run, which can be the one that removes the Feature, and the run closes it at its end. Holds stay until a person resumes. It is GrayMoon's clean-up and not a decision, so it uses none of the human-only methods (`HumanOnlyDecisionConventionTests`).
- An ended authorization lets no new operation start. Revoking it, its expiry, a release and a lowered ceiling do not stop an operation that is already running: that one finishes. A person stops it with Abort (a cancel), which ends the authorization too.
- `WorkAuthorizationStore.Changed` tells the Agents page, the corner cards and the desktop notifier to re-read. A subscriber that throws is logged and changes no result of the store.
- It is bound to the client, the Feature, the operations and the time, not to files or a specification. It is least privilege and an audit trail for work done through GrayMoon, not a security boundary: an agent that can run git itself can commit and push without it (see the trust limits below).

MCP-first rules of the tools (`McpServerInstructions`, `McpChangesMutation`, `McpToolArguments.ResolveMutationContextAsync`):

- The initialize answer carries `McpServerInstructions.Text` (at most 800 characters): in a GrayMoon Workspace a user's "workspace" or "feature" means GrayMoon's Workspace or Feature; work on a whole Workspace or Feature goes through one `gm_` call; in one repository the agent may use `git` to read and never runs `git commit` or `git push` itself; commit, push, pull requests, CI results, merge and branches go through `gm_` tools; it starts with `gm_workspace_status` and its working directory, and reads CI through `gm_ci`; in a Feature it commits each finished step without being asked when its access allows, and otherwise commits, pushes or merges only when asked; it tells the user about uncommitted changes, follows the receipt, does the `nextAction` of a refusal, and asks the user on `ask_user`, a hold or a missing tool. A client without any skill gets it, so the server is usable without the plugin.
- Batch tools (`gm_changes_commit`, `gm_pull_request_create`) check every entry before admission; one bad entry refuses the call and changes nothing (`ScopeRequired`, `EmptyScope`, `DefaultBranchCommits`, `RepositoryRepeated`, `RepositoryNotInContext`, `MessageRequired`, `NotOnBranch`; for pull requests `EmptySelection`, `NothingToCreate` or the one repository's skip reason such as `NothingToMerge`, `TooManyRepositories`, `TitleRequired`, and `ParentBranchNotPublished` or `RemoteBranchesUnknown` with `nextAction=ask_user`). Admitted work is one operation with one journal row and one result per repository (`Succeeded`, `Partial`, `Failed`, `Cancelled`). The single-repository arguments of the earlier tool list (`repositoryId`, `title`, ...) are still validated and accepted (`McpSchema.AcceptingLegacy`) but no longer advertised.
- `gm_pull_request_create` follows the MCP-works-like-the-UI rule: it takes no base and no per-repository list of pull requests. Without `repositoryIds` it covers every repository the New Pull Request dialog would offer (`PullRequestEligibility`); the others are reported as `Skipped` targets with their reason (`NothingToMerge`, `OnDefaultBranch`, `PullRequestOpen`, `NotAllowed`, ...). Each base comes from `PullRequestBaseResolver`, the dialog's rule: the Feature parent branch, or in the Workspace context the `WorkspaceRepositoryBranchBaseline` of the checked-out branch, else the default branch; when the parent branch is not among the persisted remote branches (never pushed) the call is refused before anything is pushed or sent, `ParentBranchNotPublished` with `nextAction=ask_user`, and never falls back to the default branch. Each target's message names the base. It reads the stored state again inside the admitted operation: a repository with an open stored pull request is `Skipped`, one whose branch moved is `Failed`; the branches `IWorkspacePushOperations.GetRepositoryIdsNeedingPushAsync` names are pushed first, unsynchronized, as Push & Create does (a failed push fails that repository only); the rest go to `CreateAsync` in one call. The stored pull request is as new as the last check, so the skip prevents a duplicate after a retry, not one opened outside GrayMoon since.
- The `update_and_push` mode of `gm_publish` chains nothing itself. It refuses `DefaultBranchCommits` (ask the user) until the caller passes `allowDefaultBranch: true`, then passes the repositories on their default branch as `ReviewedDefaultBranchRepoIds` so the run refuses when another one moved there. `ApprovalRequired` (the synchronized push could not complete) becomes a `Blocked` receipt with `ask_user`: the update is committed, nothing more is pushed, and the normal-push continuation is not reachable from MCP. Its receipt separates the two lanes: `UpdateAndPushObserver.ReportLevel` (raised by `UpdateAndPushOrchestrator` when a level is handed to the push lane and by `WorkspacePushService.PushLevelAsync` right after a level's pushes) gives the adapter (`LaneProgress`) the progress line "update: committed through level U; push: M pushed through level K", one `Succeeded` target per pushed repository while it runs, and after a failure a `Partial` target for every repository committed but not pushed. A repository pushed in the level that then failed is counted too. The failure summary says the pushed ones stay pushed and not to run the call again as it is; nothing is rolled back, resumed or replayed.
- A change without `contextId` is refused `ContextRequired` once the Workspace has a Feature (the refusal names the main context id); reads still default to the main checkouts. No tool reads a selected context from the UI.
- A call of a tool that exists but that the grant lacks answers `CapabilityRequired` with `missing` (the permission names of Settings) and tells the agent to ask the user and not to do the work another way (for a tool that is not listed it adds that the list shows it after a reconnect; a listed tool that lacks a permission for this call names the choice in Settings instead); a name that is no tool stays a protocol error. The tool list is cached by clients for at most one hour (`McpToolCatalog.ListTimeToLive`) and the grant is checked on every call.

The push mode of `gm_publish` never falls back to an unsynchronized push: when the package wait cannot run, the push is Blocked and a person decides in GrayMoon. The prepare gate lives in `PrepareWorkspaceOrchestrator` (`IPrepareWorkspacePhases.FetchBasesAsync`), so the page, `POST .../prepare` and MCP all fetch before any branch is created, and a failed or unknown fetch, or a missing Worker, creates nothing (`FetchFailedMessage`). `IWorkspacePullRequestOperations.CreateAsync` takes an optional context: null keeps the page's behaviour (the special Workspace decides), MCP passes the context the branch is checked out in. `IWorkspaceAiGenerationOperations.CollectEvidenceAsync` is the collection half of a generation; it checks no provider and writes nothing.

Every mutation tool goes through `McpOperations.StartAsync`: the idempotency key (per grant and intent, stored on the journal row with a SHA-256 fingerprint of the arguments without `idempotencyKey` and `waitMs`) is checked first, so a retry gets the first operation's receipt even after a person stopped AI work or ended its work authorization; a key reused with other arguments is refused `IdempotencyKeyReused`. Then what the grant may do in the context now is read (`McpEffectiveAccess`, for every start; `AuthorizationRequired`, or `CapabilityRequired` for a grant without a ceiling, with the permission that is missing now; a revoked or replaced grant is `CapabilityRequired` with "The access of this client was removed or replaced."). Then the coordinator admits the work with actor `grant:<id>`; refusals are `OperationBusy` (with a description of the holder, never its id), `UserAbortPending` or `ApprovalDenied` (from the hold's reason, `nextAction: ask_user`), and `WorkerUnavailable` before anything starts. The work runs in its own DI scope, never on the request; the call waits at most `waitMs` (default 5000, at most 15000; `gm_changes_commit` waits 15000 by default) and never past the wait limit of the call ("Long waits") for the operation to settle, using the App's `TimeProvider`; this short wait needs no progress token. `gm_operation` is how an agent waits longer. A dropped request or an elapsed wait changes nothing about the operation. The receipt's status line is `operationId=... state=... outcome=... nextAction=...`; its JSON carries the cancel (`requestedBy`: `user_ui`, `agent_client`, `system`), per-status counts, the first 20 targets and `nextAction` (`check_operation` while running, `ask_user` after a person's cancel, Unknown, RecoveryRequired or Blocked).

Settings offers one list of three choices per client (`McpCapabilityPresets`, 2026-12-27; before that six steps and a second list for the ceiling, 13 combinations): **Look only** (Read), **Work in Features** (Read, LocalMutation, CommitInFeatures and Destructive, with commit and push as the ceiling; recommended, and what a new client gets) and **Work everywhere on its own** (Read, LocalMutation, Commit, RemotePush and Destructive). Strict step 40 gave every grant of the earlier permissions one of them: read alone is Look only, commit and push everywhere is Work everywhere on its own, the rest is Work in Features. An open work authorization for a commit alone ends with it, because it allows nothing any more. Replace token and Connect keep the choice. Creating, revoking and changing a grant, approving, denying, revoking an authorization and releasing a hold are called only from `GrayMoon.App.Components` (`HumanOnlyDecisionConventionTests`).

Not exposed: connector tokens, raw Worker commands, file writes, any tool that takes a path that is not a reported changed file or catalog entry, Worker update or restart, removal with consents (discard, unlock, force delete, remote branch delete), pull request close, and any approval or authorization decision.

### Long waits

Nothing but the answer of an open call tells an agent that a person decided or that work ended: GrayMoon cannot start a turn of an agent. A tool therefore holds its call open, and the client continues the agent when the answer comes. `McpCallWait` (singleton) is the only owner of such a wait; no tool keeps a long wait of its own. It is used by `gm_authorization` (request and get), `gm_operation`, `gm_ci` with `wait`, and by the single merge of `gm_merge` and `gm_return_to_default` with an `approvalId`.

The wait limit counts from the start of the tool call, and all waits of one call share it (`McpToolCall.StartedAt`, `McpCallWait.EndOf`):

| Call | Wait limit | Why |
|---|---|---|
| Claude Code, Grok Build (Cursor) | 30 minutes | The time a person has to decide a request (`McpCallWait.MaxWaitMs`, also the largest `waitMs`) |
| Codex | 280 s | Codex ends every call after 300 s, whatever it is sent |
| Any call without a progress token | 45 s (`SilentLimit`) | MCP permits progress messages only with a token, and a client closes a silent call after 60 s |

The limit of each client is `McpClientInfo.WaitLimit` in `McpClients`. The wait is the shortest of `waitMs`, what is left of the limit, and the time until the request expires. A `waitMs` above the wait limit of the call is shortened to it; one above 1800000 is refused by the schema. The value 0 answers at once.

- While it waits, GrayMoon sends `notifications/progress` on the stream of the call: one before the wait starts, then one every 15 s. A message that fails is logged and the wait goes on.
- The decision, the end of the operation or its change wakes the wait through the `Changed` events of the stores and the coordinator. Only `gm_ci` reads on an interval, because a CI provider sends GrayMoon no event.
- At the limit, and at once when GrayMoon closes, the tool answers what it knows (pending, or still running), and the agent calls again. A dropped call ends the wait; the request and the operation stay.
- When a person revokes or replaces the grant or switches MCP off (`McpGrantStore.Changed`, `McpAccessState.Changed`), the wait ends with the refusal `CapabilityRequired` and `nextAction=ask_user`, which names the reason. A reduced grant does not end it: the start of the work reads the grant again (`McpEffectiveAccess`) and refuses what is missing.
- After the wait the tool reads the Workspace access and the facts, and only then starts work.

Test anchor: `McpProgressTests`.

### Client setup

Settings, "AI agents" (Desktop host only, `Settings.Mcp.cs`):

- the installation switch;
- The Workspace switch (Edit Workspace, AI agents tab, `WorkspaceAiAgentsSection`; reading it there refreshes the `McpEnabled` copy, the effective value of `graymoon.local.json` then `graymoon.json`, false when the local file cannot be trusted). It is this computer's: `McpWorkspaceSetup.SetLocalAsync` always writes an explicit `mcp` in `graymoon.local.json` and, when on, the context files and the installation switch. No file Git tracks changes, and nothing in the UI writes `mcp` in `graymoon.json` any more; a value someone committed there is still read while this computer has none. The tab shows on only when the installation switch is on too. Turning it on connects every AI tool found on the computer that is not ready (`McpClientConnector`), and the tab lists each tool with its real state. A setting that could not be read shows no switch, only that and "Try again" (`McpWorkspaceStatus.ReadFailed`). An open Workspace never authorizes a client by itself: the installation switch and the client's grant still decide;
- one row per client: its state, what it may do (capability step), what it may ask for in one Feature at a time (shown only when it would add something), Connect, Replace token, Disconnect (or Remove token when only a token is left), last use.

A client is connected for the Windows user, not per repository. `McpClientConnector` (`Components/AiOperations`: it creates grants, so it is UI code) asks GrayMoon Desktop through `IMcpDesktop` (`DesktopMcpTokenClient`, bridge command `ManageMcpClients`) which clients are installed, which name GrayMoon in their own user configuration, and the SHA-256 of the token in each variable. A client is Ready only when it is registered and that hash belongs to its active grant, so the page never says a client can use GrayMoon when it cannot see it. Connect makes a token when there is no valid one (keeping the client's permissions and ceiling), then registers the client; a failure is shown with its reason. A new token needs a new process environment, so the tab then asks to close open terminals and editors. The entry holds only the loopback URL and the name of the variable, never a token. Desktop writes it (GrayMoon.Desktop `docs/architecture/02-runtime-architecture-and-integration.md`). GrayMoon writes no client file into a Workspace repository; a `graymoon` entry an earlier version wrote there keeps working, and a person can delete it.

Each context root (the Workspace folder and every Feature that is not being removed) gets `.graymoon/context.json` (`workspaceId`, `contextId`, kind, Feature name) and a self-ignoring `.graymoon/.gitignore`; Create and Repair Feature write it for a Workspace that is on (`WorkspaceFeatureOperations.WriteMcpContextFilesAsync`, logged only on failure).

Disconnect in Settings goes through `AiOperationsControls.RevokeGrantAsync` (human-only, like the other decisions): the grant is revoked, its open work authorizations and its approved or running merge authorizations are revoked, and each of its running operations gets a person's cancel request (which also places the UserAbort hold). `MergeTool.CheckRunAllowedAsync` is the per-wave check of a run: the authorization is still running, the grant is still active and covers `McpMerge.Needed` (Destructive from its base, commit and push from its ceiling; only Destructive for the removal of a leftover Feature), and the Workspace still has `McpEnabled`. Merging a pull request (the single merge of `gm_merge` and the merge run's merges) passes the context to `IWorkspacePullRequestOperations.MergeAsync`, so a Feature's read only snapshot refuses it, and `WorkspacePullRequestService.MergePullRequestAsync` stores the merge in that context's pull request rows (a Feature's own projection, refreshed for the Feature's branch), never in the Workspace's row of the main checkouts (fixed 2026-12-21: a Feature merge was written to the Workspace's row). Opening pull requests through `IWorkspacePullRequestOperations.CreateAsync` (the New Pull Request dialog, `gm_pull_request_create`, the wrap) reads the opened ones back from GitHub into the context's rows (`WorkspacePullRequestService.RefreshForContextAsync`, forced); a failed read is logged and leaves the results as they are. Trust limits: the MCP gates bind an agent that reaches GrayMoon only through `/mcp`. An agent that can also run shell commands can use git, the REST API and the Blazor UI directly (local requests without an Origin are accepted there), so grants, holds and approvals are not a sandbox against it; the workspace switch is read from `graymoon.local.json` and `graymoon.json`, so whoever can change those files controls it.

**GrayMoon plugin for AI tools.** The agent skills are a plugin in their own repository, GrayMoon.Skills, with their own version and releases. The user's AI tool installs, updates and removes it with its own plugin manager. GrayMoon ships no skill, installs and updates none, and does not know whether one is installed: the tools, their descriptions and `McpServerInstructions.Text` are enough to work, and every tool enforces permissions whatever a skill says. The plugin holds no MCP configuration; Settings, AI agents, registers the server and the token.

The two sides meet in one number. `McpToolContract.Version` is the version of the tool names, arguments and result fields a guide may name, and `gm_workspace_status` reports it as `mcpContract`. The plugin declares the number it was written for (`extensions.io.graymoon.mcpContract` in its `plugin.json`, and in its `graymoon-workspace` skill); on a difference the agent tells the user which side to update. The number informs and blocks nothing. `McpToolContractTests` compares the tool and argument names with `TestAssets/mcp-contract.json` and fails on a difference: something removed or renamed needs a higher version, something added is only recorded. No test sees a changed result field or meaning, so the author raises the version for those. The version is 2 since a Feature can have only some repositories of its Workspace: `nextAction` got new values, and an agent adds repositories and repairs a Feature itself. A plugin written for version 1 sends the user to update the plugin.

`AgentPluginOnboarding` (content in `AgentPluginGuides`) shows how to install the plugin, and renders only where the App serves MCP. No page shows it now: Home held it until 2026-12-30, and the component is kept for a later place. It is text with copy buttons: GrayMoon runs none of the commands. How they were checked on 2026-12-28: the Claude Code (2.1.358) and Codex (0.180.0) commands ran against GitHub in empty profiles, and a Codex version change against a local copy; the Grok Build and Cursor commands come from the vendors' documentation and were not run.

The token reaches the client through GrayMoon Desktop, not through `/hubs/desktop` (unauthenticated for local processes): the page calls `DesktopMcpTokenClient`, which posts `SetMcpTokenVariable` over the WebView2 bridge; Desktop checks the origin (privileged command), the variable name (one of the three) and the token shape, and sets or removes the per-user environment variable. A failed write revokes the grant it was for. Terminals and editors started before the change do not see the new variable.

---

## 15. REST API

GrayMoon exposes thin Workspace operation endpoints.

Examples include:

```text
list/get Workspaces
list repository snapshots
update dependencies
update and push (with the normal-push approval continuation)
push
Prepare Workspace
sync
Return to Default
pull
Undo Push
restore packages
create/merge PRs
Git Changes read/stage/unstage/commit
update file versions
```

`Program.cs` calls `ApiEndpointRegistration.MapApiEndpoints()`, which calls one `Map*Endpoints()` extension method per feature (`src/GrayMoon.App/Api/Endpoints`). New groups are added there.

Every `WorkspaceOperationsEndpoints` handler resolves and acts on the special Workspace context (`GetOrCreateSpecialWorkspaceContextIdAsync`). No endpoint maps `IWorkspaceFeatureOperations`: Features cannot be created, listed, repaired or removed through REST.

Request security is described in 05 section 33. In short: `RequestSecurityMiddleware` accepts a browser Origin only when its host is loopback or listed in `GRAYMOON_AllowedHosts` (an empty list means loopback only, with a startup warning; equality with the request Host is not accepted) and holds the request's own `Host` to the same list on every path and method except `/health` and the Worker paths, and the Worker-only endpoints require the Worker secret from the first start (`Security:RequireWorkerSecret` defaults to true; `GET /repos/{id}/connector` requires it unconditionally).

`POST /update-and-push` returns 200 for Completed and NothingToPush, 409 for ApprovalRequired (with `pendingApprovalId`) and Rejected, and 400 for UpdateFailed and PushFailed; `/update-and-push/approve` takes that `pendingApprovalId`. A client must ask its human before approving a normal push. Omitting `reviewedDefaultBranchRepoIds` skips the default-branch re-check, and no endpoint returns the default-branch review yet. `/prepare-workspace` reports its combined step the same way. There is no MCP server yet; when one is built it should call these operations or endpoints, never orchestrators or the Worker.

The REST layer should delegate to the same Application operations used by the UI.

It should not become an independent second implementation of Workspace rules.

---

## 16. Architectural constraints for future work

When adding functionality:

1. keep local Git/filesystem work in the Worker, and keep the App's `Services/Features` free of disk access;
2. keep orchestration in the App;
3. persist expensive remote/local observations and render from SQLite;
4. use Application contracts for reusable mutations;
5. use query services for large read surfaces;
6. preserve batch recomputation boundaries;
7. keep remote credentials transient: the Worker fetches tokens on demand and injects them per process;
8. avoid page-owned business rules when a headless operation can own them;
9. ask `WorkspaceCapabilities`, never compare `Workspace.Type` directly, and gate producers rather than readers;
10. compose Worker-host paths with `WorkerPath`, never `System.IO.Path`;
11. route every Worker process through the repository access broker;
12. ship new Worker commands with the matching App; no Worker capability flags.

---

## 17. Known gaps

- The special Workspace still writes both the legacy Workspace-level state tables and the context tables.
- The Worker capability cache is not invalidated on profile save; hook syncs in that window may use the previous profile.
- `IGitVersionService` has not been split out of `GitService`; only `SyncRepositoryCommand` uses the in-process snapshot reader.
- Neither App nor Desktop blocks a second Worker install request; the install script mutex is the only guard.
- Update and Push re-checks default-branch state once, when the run starts. A repository that moves onto its default branch while the run is in progress is not detected (a per-level check would add a read per level).
- A connector token that expires or is revoked between runs is not detected before a run starts: the health flag is set at start-up and by the Connectors page only, and remote failures are recognised by message text. The plan is `docs/todo/ideas/connector-token-failure-handling.md`.
