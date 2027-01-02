# 05 - User Capability Reference

This document maps current user capabilities to the main implementation areas that own them.

It is intentionally practical. A developer should be able to find the responsible code from the user behavior.

---

## 1. Workspaces

### User capabilities

```text
list Workspaces
search
create a new, empty Workspace (Add Workspace)
restore from a Workspace repository (Add Workspace menu: "Restore from repository")
import a folder that is already on disk (Add Workspace menu: "Import from disk")
edit name/path
choose the Workspace profile
choose, change or remove the Workspace repository
set default
remove (refused while the Workspace has Features; GrayMoon's Git hooks are removed from the repositories)
select repositories
```

### Primary implementation areas

```text
Workspaces page (Workspaces.razor), WorkspaceModal, RestoreWorkspaceModal
Shared RepositoryPicker
WorkspaceService
WorkspaceRepository
WorkspaceProfileTransition / WorkspaceProfileDefaults
IWorkspaceRepositoryOperations
Worker repository/filesystem commands
Workspace catalog/query services
```

### Persistence

```text
Workspace (Type, VersioningMode, CiProvider, ManifestDriftDetectedAt, PinnedAiProviderId, ...)
WorkspaceRepositoryLink
Repository
Settings/default root
```

### Workspace profile

The Workspace modal has tabs: **Details** (**Name** and **Location**), **Type** (**Workspace Type**: **Basic** / **.NET Dependency**), **Options** (titled **Features**: **Calculate versions with GitVersion**, **Show GitHub Actions**, and, when the CodeGraph CLI is installed, **Use CodeGraph** with **Exclude build output (bin, obj)** below it), **Repo** (**Workspace Repository**) and **Lock** (**Repository Lock**). The panels share the height of the tallest one, so switching tabs does not resize the dialog. Picking a type sets the GitVersion and GitHub Actions defaults (`WorkspaceProfileDefaults.ForType`: .NET Dependency turns both on, Basic turns both off); the user may override either. Use CodeGraph is not changed by the type. The dialog opens without waiting for the Worker's host check: until the check has answered (`CodeGraphOfferCheck`, re-read every 2 seconds while the dialog is open), Use CodeGraph is shown with its stored value and disabled; an answer enables it, or hides it when the CodeGraph CLI is not installed. Save has no spinner; it is disabled while a save runs. Use CodeGraph and Exclude build output are stored in `graymoon.json` ("Save for the team", and always from Add Workspace) or `graymoon.local.json`, not on `Workspace` (`WorkspaceCodeGraphActivation.SaveAsync`; 01 and 03 have the rules). Exclude build output is disabled while Use CodeGraph is unticked, shows where its value comes from, and shows a note when a save for this computer would change the tracked `codegraph.json`. After a failed save both show what is stored. Saving it on starts a CodeGraph index for the Workspace folder when the Worker says one is missing; the overlay offers Background. The same dialog is Edit Workspace on the Workspaces page and Edit... in the context menu. A save writes the files of the context it was opened from: Edit Workspace on the Workspaces page writes `graymoon.json`, the managed `.gitignore` block and `codegraph.json` in the special Workspace and indexes the Workspace folder; Edit... in the context menu passes the selected context (`WorkspaceSettingsHost.OpenAsync(workspaceId, contextId)`, `IWorkspaceManifestService.ForContext`), so inside a Feature it reads Use CodeGraph from, and writes those files in, that Feature's Workspace repository worktree, indexes the Feature folder, and leaves the special Workspace's files alone. The name, the profile, the Workspace repository choice and the Lock tab are stored in the database and are not per context. Add Workspace refuses a ticked Use CodeGraph with no Workspace repository before it creates the Workspace (`WorkspaceCodeGraphActivation.MissingWorkspaceRepositoryMessage`). On the Workspaces list, whose path has no Workspace id, `WorkspaceSettingsHost` shows the index overlay for `WorkspaceCodeGraphActivation.ActiveWorkspaceId`, so it covers Add Workspace as well as Edit. Enter saves from the fields; on the tabs, the Lock tab and the footer buttons the key stops at the focused button. The dialog body scrolls when the dialog would be taller than the window. Saving from the context menu reloads the page, unless a job is running in that tab (`IBackgroundJobService.HasRunningJobs`): a reload would end the circuit and the job, so a warning toast asks the user to reload later. The three axes (`Type`, `VersioningMode`, `CiProvider`) are persisted on `Workspace`; behavior is derived from them through `WorkspaceCapabilities`, never from `Type` directly.

```text
Rules
  Features inherit the profile; there is no per-Feature profile
  the type cannot change while Features exist (versioning and CI can)
  Basic -> .NET Dependency: projects are discovered on the next Sync
  .NET Dependency -> Basic: projects, project dependencies, dependency levels and
    repository types are cleared (links and Feature context states)
  versioning off keeps GitVersion values and {@Repo} file configurations (treated as not applicable)
  CI off keeps Actions rows
  a profile change rewrites graymoon.json (SyncDefinitionToDiskAsync)
```

Page and action gating:

```text
Repositories, Changes, Files     always
Projects                         .NET Dependency (DiscoversDotNetProjects)
Packages                         .NET Dependency (UsesNuGetPackages)
Dependencies                     .NET Dependency (UsesDependencyGraph)
Actions                          CI provider set (UsesCiIntegration); follows CI, not the type
```

`WorkspacePageAccess` is the single policy for the left navigation and the pages. Direct navigation to an unavailable page renders `WorkspacePageGate`, the crescent moon empty state: the title "Projects/Packages/Dependencies are only available for .NET Dependency workspaces." or "CI is not enabled for this workspace.", one sentence (`WorkspacePageAccess.GetUnavailableDetail`) and a **Back to Repositories** button (**Back to Workspaces** when the Workspace does not exist); it never redirects. The GrayMoon logo at the top of the expanded navigation is a link to https://graymoon.io that opens outside the App (`target="_blank"`: a new browser tab, and in GrayMoon.Desktop the system browser through its new-window handling); with the navigation collapsed the logo is hidden and takes no clicks.

On the Repositories grid (`WorkspaceGridPresentation`), a Basic Workspace has no Version column when versioning is off, a flat list (no dependency level groups), no dependency badges, no Update / Push Updated / Level Only / Update & Push controls, no Restore in the Sync menu, a standalone **Update Files** button shown only while a version file is out of date, and **Merge PRs...** in the header Branch menu (a flat grid has no level-header menus).

### Workspace dialogs and the repository picker

Add Workspace and Restore Workspace use the shared `RepositoryPicker` (`Components/Shared/RepositoryPicker.razor`, `RepositoryPickerState`, `wwwroot/js/repository-picker.js`):

```text
one input that becomes the search box; in-memory, case-insensitive filter
Up / Down / Enter / NumpadEnter / Escape (Escape closes only the list)
list is position: fixed and placed from the input, so it never resizes the modal;
  it opens upward only when there is no room below
choices read "org/repository"; the connector name is added only when two choices collide
Fetch next to the picker runs RepositoryService.RefreshRepositoriesAsync (Workspaces.FetchRepositoriesAsync)
  under the page LoadingOverlay, GitHub request log in the overlay terminal;
  the selection follows a rename merge (MergedRepositoryIdMap) and clears when the repository is gone
Add Workspace offers "None" (the Workspace repository is optional); Restore has no "None"
Import from disk uses the same picker for its Folder field (no Fetch)
```

The Workspaces page header has one split button (`wwwroot/css/split-button.css`): **Add Workspace**, and a chevron that opens a menu with **Restore from repository** and **Import from disk**. The three paths do not overlap:

| | Folder before | Definition comes from | Clones |
|---|---|---|---|
| Add Workspace | none or empty | the dialog | the Workspace repository, if chosen; Sources at Sync |
| Import from disk | exists with repositories | the folder's `graymoon.json`, or the dialog when it has none | only Sources that are missing on disk |
| Restore from repository | none or empty | the remote repository | everything |

Add Workspace only adds. While the name is typed the modal asks the Worker for the folder's state (`WorkspaceService.GetDirectoryStateAsync`, the check Restore uses) and `ExistingWorkspaceFolder.AddBlockedReason` decides: a folder that exists and is not empty shows "This folder already exists and is not empty. Use Import from disk to add it as a Workspace." and Save stays disabled. A folder that could not be checked is blocked too; it is never assumed to be free. The check runs again right before the Workspace is created.

### Deleting a Workspace

Remove Workspace removes the GrayMoon Workspace and the Git hooks GrayMoon installed in its repositories. Repositories, folders, branches and everything else on disk stay. It goes through `IWorkspaceRepositoryOperations.RemoveWorkspaceAsync`:

```text
1  Worker connected and version-matched?   no  -> refused, nothing changed (the dialog shows no Worker message;
                                                  Remove stays enabled, a click is refused and brings back the Worker card)
2  Workspace structural lock               held -> refused "Another operation is running in this workspace..."
3  Workspace has Features?                 yes -> refused "This workspace has N Features: a, b. Remove the Features first..."
4  DetachRepositories for every link (04, section 7): the Worker releases its file watchers on the folders,
   removes GrayMoon's hooks and puts the user's own replaced hooks back
5  any repository Failed                   -> nothing is deleted; the dialog stays open with one line per repository
6  delete the Workspace row (cascades), while Git Changes monitoring of the Workspace is still paused
```

A missing folder, a folder that is not a repository and a repository without GrayMoon hooks are successes. Only a real problem stops the removal (a hook file that cannot be deleted, the user's own hook that cannot be renamed back, a folder the Worker cannot let go of, Git unable to read the repository), and the message names the repository, the file and what to do (`DetachFailureText`). The repositories that were already cleaned get their hooks back on the next Sync if the Workspace is kept. After a success a toast says which repositories got the user's own hooks back.

The same detach runs before every other path that ends GrayMoon's management of a folder, with the same messages: removing a Source repository in the Repositories dialog or settings (`SaveWorkspaceAsync`; a save that removes nothing needs neither the Worker nor the lock; see "Removing a Source" below), disabling the Workspace repository (`DisableWorkspaceRepositoryAsync`), a Source that becomes the Workspace repository (its old folder; a failure there is a warning, the move stands), a rolled-back restore or import, and a link undone after a lost attach answer. `WorkspaceLinkDeletionConventionTests` fails when Workspace or link rows are deleted anywhere else.

**Removing a Source** in a Workspace with a Workspace repository changes `graymoon.json`, `.gitignore` and `codegraph.json` before the detach (04, section 3). When the definition cannot be read or written, the save is refused: "Nothing was removed. ..." with the reason. When a later step fails, the message names it: "X was not removed completely: the step "Git hooks" failed. ... graymoon.json no longer lists it, but this Workspace still has it. Save again to complete the removal, or use "Write Workspace definition to disk" to add it to graymoon.json again." When the Worker does not answer, the message says that GrayMoon does not know whether the file was changed. Pending repositories (01, section 4B) stay in the files. **Adding a Source** adds only its entry; a write that fails is a warning of the save, and the banner names the repository.

### Import from disk

`IWorkspaceImportOperations` (`WorkspaceRepositoryOperations.Import.cs`), dialog `ImportWorkspaceModal` (rules in `ImportWorkspaceFlow`). Shaped like Restore: read-only preflight, preview, one operation with rollback, result panel, then the normal full Sync.

```text
Folder          picker of the folders under the workspace root that are not a Workspace (Worker ListWorkspaceRootFolders);
                the Workspace is named like its folder
Preflight       Worker InspectWorkspaceFolder (reads only): root repository and origin, child repositories and origins,
                the text of graymoon.json; origins are matched to the imported repositories (RepositoryUrlIdentity)
```

| Folder | Import |
|---|---|
| Git repository with a valid `graymoon.json` | The file decides profile, Source repositories, read only flags and version files (`RestoreDefinitionEvaluator`, the code Restore uses), read from disk as it is now. The root is adopted as the Workspace repository, never cloned over. Sources on disk are linked as they are (no checkout, reset or pull); listed Sources that are missing are cloned by the Sync; repositories on disk that the file does not list stay unmanaged and are shown. `graymoon.json` is rewritten only under Restore's rule. |
| Folder that is not a Git repository | The user picks the profile. Child repositories whose origin matches an imported repository are linked. Nothing is written into the folder. |
| Git repository without `graymoon.json` | As the row above for the children. The root repository is not linked and nothing is written into it; the preview says it can be chosen in settings afterwards. |

Refused before anything is created: the Workspace repository is not imported into GrayMoon ("Import it through Connectors, then import this folder."), an invalid definition, a newer schema, an unknown profile, a name that is already a Workspace, a folder with no repository GrayMoon knows. A repository in a folder whose name is not the repository's name is not linked and the preview says why. A failure after the Workspace row was created takes it back: the hooks the adopt wrote (detach), then the rows. The folder's content is never deleted or changed, and `DiscardWorkspaceRoot` is never sent. The hooks are written by the Sync at the end, with the new Workspace's ids.

### Workspace repository

```text
User can
  choose a Workspace repository in the Workspace modal (enable, change or disable)
  restore a Workspace from a Workspace repository
  see it first on the Repositories page, under its own "Workspace" group header
  read on the definition-drift banner which repositories are pending and why, and which the definition does not have
  resolve it with "Write Workspace definition to disk" (not offered when only pending repositories differ) or "Dismiss"
  get a repository that arrived with a pulled definition added by Sync or Pull, or read on the banner why it was not

Rules
  at most one per Workspace; Role = Workspace on WorkspaceRepositoryLink
  working tree is the Workspace root folder; Sources are nested folders ignored by a managed .gitignore section
  the definition owns the repository list: no write removes a pending repository or adds a Source nobody added
  enable and disable are refused while Features exist; disable never deletes files or .git
  enable and restore are refused unless the Worker is connected with the same GrayMoon version (App/Worker version lock)
  restore validates graymoon.json before creating anything and rolls back a Workspace whose restore fails
  takes part in the dependency graph (own projects, version files, custom dependencies); always the top level; edges into it are dropped
  Feature create: root worktree first, then Sources; remove and rollback: Sources first, root last
```

The grid header for the Workspace-role row is titled **Workspace** ("Workspace repository" is only the modal field label). In a flat (Basic) grid, a second **Repositories** header (`VirtualSlotKind.SourcesHeader`) precedes the Source rows when there is at least one; a level-grouped grid shows the level groups instead. Each of the two headers has its own menu with **Merge PRs...** over its own repository set.

Implementation areas:

```text
IWorkspaceRepositoryOperations / WorkspaceRepositoryOperations (enable, disable, restore)
IWorkspaceManifestService / WorkspaceManifestService (graymoon.json, managed .gitignore, drift, version files)
IRemoteWorkspaceManifestReader / GitHubRemoteWorkspaceManifestReader (read-only graymoon.json preflight)
RestoreDefinitionEvaluator (definition validation and local resolution, shared by preflight and post-clone check)
WorkerVersionPolicy + WorkerBridge (version lock: only SelfUpdate and GetHostInfo run on a version mismatch)
Worker: AttachWorkspaceRepository, DiscardWorkspaceRoot, WriteRepositoryFile, WorkerRepositoryPaths.Resolve
WorkspaceFeatureOperations (two-phase Feature create, Sources-first removal)
```

**Enable.** The Worker command `AttachWorkspaceRepository` attaches the repository to the Workspace root:

```text
root has .git with a matching origin    adopt (AdoptedExisting). When HEAD is unborn and the remote has a default
                                        branch (an earlier attach stopped before its checkout), the checkout is
                                        finished and the result is a fresh attach, not an adopt.
                                        Refused before the fetch when HEAD cannot be read
root has .git with another origin       refused: "Root already has a different Git repository"
root is empty or missing                clone into it
root not empty, no .git                 git init, add origin, fetch tags, check out the tracking default branch
                                        or an unborn main for an empty remote
then                                    safe.directory, long paths, hooks
```

The default-branch checkout never overwrites a file that is already in the folder, never moves a branch that exists and never drops staged files. "No commits" needs git's own answer (`IGitRepositoryReader.ReadHeadCommitAsync`): a timeout, a damaged ref or commit, or a branch that is gone but still has a reflog is "not readable" and refuses the attach. The branch to check out is read in the same way: at another commit than origin's, or not readable, is refused. `git checkout --no-overwrite-ignore -b <branch> --track origin/<branch>` runs first; when git itself refuses (exit code 1: an untracked or ignored file would be overwritten), or when an earlier attach stopped with the branch already at origin's commit, `GitService.CheckoutTrackingKeepingFilesAsync` takes over. A checkout that was stopped or failed in any other way ends the attach, because what it left behind is not known. The method refuses a repository with commits or with staged files, and an existing branch at another commit; its result says why (`KeepFilesCheckoutFailure`), and the command shows that reason. Its `update-ref` names the expected old value, so git itself refuses a branch that appeared in between. It sets the branch, its upstream and the index without touching the working tree (`read-tree --empty`, which finds a left `index.lock` before anything is changed, then `update-ref`, `symbolic-ref`, `branch --set-upstream-to`, `reset`), writes only the missing files (`checkout-index -a`) and returns the existing files that differ (`ls-files --modified`). The response carries them as `keptFiles` (at most 20 names) and `keptFileCount`; the App reports them as a warning on the successful `OperationResult` (`WorkspaceRepositoryOperations.KeptFilesMessage`), which both dialogs show as a toast.

A Source repository of the Workspace can be chosen (`WorkspaceModal.BuildWorkspaceRepositoryChoices` lists it with the **Source** badge and the Repo tab shows `SourceRepositoryHint`). `LinkAndAttachAsync` then changes the existing link's role to Workspace instead of adding a link, so nothing is deleted before the attach has succeeded: a failed or cancelled attach sets the role back to Source and the link keeps its state. After a successful attach the link and its dependent rows (`WorkspaceRepositoryLinkCleanup.DeleteDependentsAsync`) are replaced by a new Workspace-role link in one transaction, because the old state described the Source checkout. That checkout is never deleted; the result carries `MovedFromSourceMessage` as a warning.

Only a fresh attach (not an adopt) then writes `graymoon.json`, the managed `.gitignore` section and, when the definition has `codegraph` true, `codegraph.json` (`WriteSharedFilesAsync` with `AddAllUnlisted`, and with `KeepCodeGraphExclude`, so `exclude` stays as it is): a definition that was cloned keeps its repositories, and every Source is added. When the dialog passed a setup branch (`EnableWorkspaceRepositoryAsync(..., setupBranchName)`, the Repo tab's **New Branch** field, default `WorkspaceSetupBranch.DefaultName` = `graymoon/workspace-setup`), the files are written on that new branch: the name is validated (`WorkspaceSetupBranch.Validate`) before the lock is taken, the remote branches are read through the connector (`IRemoteRepositoryBranchReader`) before anything is linked or cloned and a name that exists there (ignoring case) fails with nothing changed, and after the attach the existing `CreateBranch` Worker command creates the branch from the branch the attach checked out. The files are written only when the Worker reports HEAD on the new branch; otherwise the operation fails, nothing is written, and the link and the clone stay (removing the link would make a retry adopt the folder without a branch). No setup branch is created for an adopted folder or a repository with no commits. GrayMoon does not commit or push the branch. A remote with more branches than the connector reads (`RemoteBranchList.Truncated`) is only checked against the ones that were read. An adopted folder keeps its `graymoon.json` as it is. On a fresh attach a failed write of one of the shared files fails the operation with a message but keeps the link and the attached repository; the drift banner repairs it. Enable then scans Git Changes for the repository so the Changes dot updates. Worker commands carry `WorkspaceRepositoryName` so `WorkerRepositoryPaths.Resolve` maps the Workspace repository to the Workspace root and every other repository to a nested folder.

**Restore** (Workspaces page, **Restore from repository** in the **Add Workspace** menu, dialog title "Restore Workspace") is two steps.

`PreflightRestoreAsync` reads `graymoon.json` from the selected branch through the GitHub contents API (`?ref=`; the default branch when no branch is given) (no Worker, no clone, no database change), validates it (a missing file, invalid JSON, a newer schema and unknown profile values are blocking errors) and previews the profile, the Source repository count and the connectors and repositories missing on this computer. Choosing a repository clears the previous preview immediately and lists its remote branches (`IRemoteRepositoryBranchReader`, paginated, default first; a list over 2000 branches is flagged `Truncated`, never cut silently); the provider's default branch is selected, and only then, and after each committed branch choice (never while typing or filtering), is one manifest preflight started. A late answer for an earlier repository or branch is dropped. Restore stays disabled while that read is in progress, and is enabled only when the preflight is valid and the name, the folder and the Worker are all OK.

`RestoreFromRepositoryAsync` takes the same `branchName`: the definition is validated at that branch, the Worker `AttachWorkspaceRepository` clones the root and checks out that branch (`branchName` in the request; a missing or unsafe branch fails the attach, never falls back to the default), and the definition is read again from the cloned copy, so a branch tip that moved since the preflight is validated again rather than trusted. Only the Workspace repository uses the branch; Source repositories keep their own rules, and the branch is not written to `graymoon.json`. Steps:

```text
1  repeat the definition check; refuse a non-empty destination folder; refuse when the Worker is unavailable
2  create the Workspace row as Basic / None / None          (from here on a failure rolls back)
3  clone the repository into the empty root (requireEmptyRoot)
4  re-read and re-validate the cloned graymoon.json (the remote may have moved since the preflight)
5  apply the profile (WorkspaceProfileTransition)
6  link every Source repository that resolves by normalized URL (one batch)
7  merge versionFiles into the database (file wins; entries of repositories not here are skipped)
8  write the managed .gitignore                                (failure = warning, no rollback)
9  rewrite graymoon.json only when required                    (failure = warning, no rollback)
10 the caller starts the initial Sync
```

Rollback: an exception, a failed step or a cancellation (`OperationCanceledException`) in steps 3-7 calls `RollbackRestoreAsync`: the Worker command `DiscardWorkspaceRoot` deletes the root only when it is empty or a clean clone of the restored repository (a folder that existed, empty, before the restore is emptied but kept), then the Workspace row and links are deleted. Anything left behind is reported as `CleanupResidue`.

Warnings: steps 8 and 9 run after the Workspace is usable, so a failure there is a warning on a successful restore ("Workspace restored, but .gitignore could not be updated: ..." or "Workspace restored, but the Workspace definition could not be written: ..."); the drift banner repairs it.

The definition is rewritten only when nothing is missing on this computer (repositories, connectors, version files) and its canonical form differs from the file (for example duplicates, or the Workspace repository listed as its own Source). A different Workspace name alone never triggers a rewrite. Missing Source repositories and connectors never block a valid definition; they are reported as "owner/name" and host names, and drift reports them afterwards. They stay in the definition, the managed `.gitignore` section and `codegraph.json` as pending repositories.

Dialog result: a clean success opens the Workspace directly. The result panel appears only when something needs action (missing items, a warning, or "Workspace restored, but the initial Sync did not complete."). The Update Worker button opens the Worker page.

**Version lock.** App/Worker compatibility is the version lock, not a per-feature check: `WorkerConnectionTracker` compares the Worker's product SemVer with the App's (build metadata ignored, see `WorkerVersionPolicy`), and `WorkerBridge` refuses every command except `SelfUpdate` and `GetHostInfo` while the state is `VersionMismatch`. The Worker update therefore works against any Worker version, and the global Worker badge and Worker page direct the user to update (section 3).

The Git Changes watcher ignores events under nested repository folders, and Workspace file search skips nested repositories, so the root's view does not include Source repositories.

---

## 2. Connectors

### User capabilities

```text
configure GitHub source connector
configure package/registry connectors
validate connection
store credentials securely
use connector for repository/GitHub/package operations
```

Deleting a connector never removes a repository that a Workspace uses. The delete dialog says how many such repositories there are. They stay in their Workspaces, with their branches, pull requests and Features, and show a "no connector" badge in the grid ("No connector" in the Repositories page connector column). Local work keeps working; work that needs a token is refused with "Repository X has no valid connector. Add or repair a connector that can access it, then fetch repositories." The next Fetch Repositories by any connector that returns the same clone URL takes the repository over automatically, and the removed connector is purged once none of its repositories is left. Repositories of the deleted connector that no Workspace uses are deleted with it. A repository its connector no longer returns shows a "not found on provider" badge in the grid.

A repository refresh never removes a repository that a Workspace uses: when the connector no longer returns it, it stays in the Workspace and the Repositories page lists it under "Not found on the provider" with the Workspaces that use it. Only repositories no Workspace uses leave the list, and only for a connector that returned at least one repository. A connector that answers with no repositories at all changes nothing and is named in the connector error list. When GitHub says it left organizations out because the token is not authorized for their single sign-on (`X-GitHub-SSO: partial-results`), the repositories it did return are added and updated, nothing else of that connector changes, and the connector error list names the organizations.

### Connector dialog

The Add / Edit Connector dialog (`ConnectorModal`) accepts what the user knows in **API Base URL**: the endpoint itself, a repository or organization URL, an SSH clone address, or a host. `ConnectorUrlResolver` (text only, no network) turns it into the endpoint candidates:

| Typed | GitHub connector | NuGet connector |
|---|---|---|
| `github.com/...` | `https://api.github.com/` | `https://nuget.pkg.github.com/OWNER/index.json` (the owner is the first path segment) |
| `SUBDOMAIN.ghe.com/...` | `https://api.SUBDOMAIN.ghe.com/` | the generic feed candidates |
| any other host | `HOST/api/v3/`, then `api.HOST/`, then the address as typed | `.../v3/index.json`, then `.../index.json` |
| `nuget.org` | - | `https://api.nuget.org/v3/index.json` |

A GitHub Packages feed needs its owner (organization or user): a feed address without one is refused with a message and no request is made. Each owner needs its own connector.

**ProGet** is a third connector type (`ConnectorType.ProGet`): a NuGet feed on a ProGet server, read through `NuGetService` like a NuGet connector (`ConnectorHelpers.IsPackageRegistry`). Its dialog has **Server URL**, **Feed** and **API Key** (no User Name, no Create button). Server URL takes the server (`https://proget.example.com`) or any feed address; the feed is read from `/nuget/FEED/...` or `/feeds/FEED/...`, else from the Feed box. The connector is saved with the feed endpoint `SERVER/nuget/FEED/v3/index.json` as its API Base URL; the dialog shows that as server and feed again when it is edited (`ConnectorFormAutoFill.SplitProGetAddress`). Each feed needs its own connector, and the untouched name becomes "ProGet FEED".

Test for ProGet: `SERVER/health?format=json` (no key needed) must name the application ProGet, otherwise the test fails on the address and the API key is never sent. Then the feed endpoint is read, first without the key (a public feed needs none) and, when refused, with Basic sign-in as the user `api` with the key as password. The same sign-in is used for package lookups. Without a feed name, the key is used to list the server's NuGet feeds (`api/management/feeds/list`): a single feed is taken, several are offered in the Feed dropdown, and none (most keys may not list feeds) asks the user to type the name. The Feed box has an attached dropdown button: opening it loads the server's NuGet feeds on demand (`ConnectorEndpointTester.ListProGetFeedsAsync`, once per server address and key, the key again sent only after the health page identified ProGet) and lists them under the box, drawing past the bottom of the dialog so the dialog does not cut the list off; a click or the Down / Up keys put a feed in the box, typing narrows the loaded list to the names that contain the text, and any typed name is still accepted. When there is nothing to list, the dropdown says why (no Server URL, no API key, not a ProGet server, or a key that may not list feeds). The Feed box has its own mark: a tick when the feed was found, an X with the reason when it is missing or not on the server. A NuGet connector that points at ProGet is left as it is (it keeps its previous sign-in); switching its type to ProGet in Edit moves it to this one.

The **Test** button next to the box (`ConnectorEndpointTester`) probes the candidates in order, writes the first one that answers as the right kind of API into the box, and shows the result as marks at the end of the boxes: a green tick in the address box when an endpoint was found, a red X with the reason under the box when not; a green tick in the token box when the endpoint accepted the token, a red X with the reason under it when it refused the token, and no token mark while no token is entered. The result in words is the tooltip of the marks. Changing the address clears both marks and drops a running test; changing the token clears the token mark only. For GitHub, after the token signs in (`GET user`), `GitHubSsoDetector` looks for organizations the token still must be authorized for (single sign-on): it reads the first 100 repositories and `user/orgs`, follows an `X-GitHub-SSO: partial-results` header (`GET organizations/{id}`, at most 10), and asks each organization it sees one small question (the branches of one of its private repositories, else its repository list; at most 20), because GitHub can list an organization's repositories and still refuse them. When any is refused, the token still gets its tick, and a red message under the token box names the organizations with **Authorize** (one button per authorize page). A failed repository list is an X. A GitHub token is sent only to a host that has already answered as a GitHub API without it; each answer is read up to 256 KB (the repository list up to 2 MB) and each request times out after 10 seconds. The address may name a private host, because an on-premises GitHub or feed lives there.

**Add** / **Update** run the same step first when the address is not the endpoint yet, and stay open when no endpoint is found. An address that already is the endpoint is saved as typed with no request, so existing connectors are not rewritten. The test after saving (status column, `GitHubService.TestConnectionAsync`, also run by `TokenHealthBackgroundService` at startup) runs the same detection: an SSO-limited token stays healthy, its status badge reads **SSO** (yellow) and the tooltip names the organizations (`ConnectorTestResult.Warning`, stored in `LastError` without any URL). The Connectors page also shows the red banner with **Authorize** for every refusal since the App started (`GitHubSsoRequirementStore`, in memory only).

**Create** next to the token opens the "new personal access token" page of the site the address belongs to (`github.com`, the Enterprise Server host, or the `ghe.com` tenant). Without a usable address it opens nothing and says "API Base URL is required to create a token." under the address box. It is offered for every GitHub connector and for a NuGet connector that is blank or on GitHub Packages (scope `read:packages` only).

`ConnectorFormAutoFill` holds what the dialog fills in by itself. In Add mode the name follows the type ("GitHub", "NuGet", then "NuGet OWNER" once a GitHub Packages owner is known) until the user types a name. On a type switch the address is replaced only when it is blank or still the previous type's default; NuGet starts blank.

### Implementation areas

```text
Connector models/repository
connector services/factory
ConnectorUrlResolver / ConnectorEndpointTester / ConnectorFormAutoFill (connector dialog)
ConnectorHealthService
token protection
GitHubRepositoryService
package registry services
```

---

## 3. Worker management

### User capabilities

```text
see Worker presence/status (global badge, Worker page)
install Worker (copy the install command, Download, or one-click Install from Desktop)
pair a manually installed Worker (one-time pairing code, section 33)
update a Worker whose version does not match the App ("Update Now")
inspect host prerequisites (Host tab)
run as service
cancel commands where supported
```

### Worker page

```text
Install tab       labelled "Update" and shown red while the state is VersionMismatch (also red while Offline,
                  except during a Desktop restart);
                  shows the PowerShell install command (served by GET /api/worker/install),
                  the "Reinstall the Worker to finish securing GrayMoon" notice,
                  "Show pairing code", and a stale Windows service password notice
                  footer: "Update Now" on a mismatch (sends SelfUpdate), "Install" in Desktop mode
                  (gray "Installing" while that install runs, gray "Restarting" while a restart runs), "Download"
Uninstall tab
Host tab          only while Online or VersionMismatch; Worker version, .NET SDK, Git, GitVersion,
                  CodeGraph (codeGraphVersion; listed with its install command, never required: the npm
                  command when the Worker found Node.js (nodeVersion), else CodeGraph's Windows installer),
                  Claude (claudeVersion; listed with its install command, never required),
                  Codex (codexVersion; listed with its install command, never required),
                  Grok Build (cursorAgentVersion; listed with its install command, never required;
                  with Grok CLI or Cursor Agent chosen in Settings, Open in..., this is the version of that CLI.
                  With Cursor Agent chosen the row and the note say Cursor Agent, and a missing one has no
                  install command and is left out of "Install Now": GrayMoon does not install Cursor Agent)
                  footer in Desktop: "Install Now" for missing prerequisites, and "Restart"
                  (restarts the Worker service so an AI agent installed afterwards is on its PATH)
Environment tab   always shown; a grid of the environment variables GrayMoon sets when it starts an AI agent:
                  Scope (All, or an installed agent: Claude, Codex, Grok Build; every agent while the Worker is
                  offline; a row keeps a scope whose agent is "(not installed)"), Name, Value, and a remove
                  button (x in a circle). The Scope box shows the icon of the chosen scope: the agent's
                  own icon, or the AI glyph (stars) for All; the open list is the browser's and is text only.
                  The grid shows exactly three rows and scrolls the rest under sticky column headers,
                  so the text above, "Add" and the footer stay in place and the tab itself does not scroll.
                  "Add" appends a row with scope All. Typing a name suggests the
                  variables the installed agents are known to read (all of them for All, one agent's for that
                  agent); picking one fills its usual value when the value is empty.
                  footer: the first problem (a name that is not letters, digits and underscores, a name
                  listed twice in one scope, a value that is not one line), "Revert" and "Save"; nothing is
                  stored until Save. A list GrayMoon changed meanwhile reloads when the grid has no edits,
                  else a note says so.
                  At startup (the first host check of the App) a known variable that is already set on the
                  Worker host (NODE_OPTIONS for Grok Build, CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP for Claude)
                  is listed for its agent with the value found there, when that CLI is installed and the
                  agent does not already get the name from the list (its own row or an All row). A row
                  removed afterwards stays removed until the App starts again.
```

`GetHostInfo` (one of the two commands allowed on a version mismatch) supplies the host versions and which AI CLIs are installed. It probes .NET, Git, GitVersion, CodeGraph, Node.js and each AI CLI together, at most four at a time. Node.js (`nodeVersion`) is not a row and is never installed by GrayMoon: it only picks the CodeGraph install command (`HostPrerequisiteInstallCommands.CodeGraph`). Required prerequisites follow the Workspace profiles (`HostPrerequisiteRequirements.For`): Git always, GitVersion when any Workspace uses it, the .NET SDK when any Workspace uses GitVersion, package restore or dependency-aware update. Missing optional tools are labelled "(optional)". The Home nav circle is red only while the Worker is down, and it clears as soon as the Worker is up; it does not check host prerequisites or connectors. CodeGraph, Claude, Codex and Grok Build count as missing (so Install Now offers them, `HostPrerequisiteState.GetInstallableMissingIds`) but are never required; a chosen Cursor Agent counts as missing and is not offered. Until the Worker is updated to the version of the App, an older Worker ignores the CLI choice in the host check: it takes the first CLI it finds, which can be Grok, and the row shows that version.

### Environment variables for AI agents

The Environment tab accepts any variable. Only two are offered as name suggestions (they come from the agent adapters, `IAiCliAdapter.KnownEnvironmentVariables`): `NODE_OPTIONS` for Grok Build and `CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP` for Claude. The tables below list other variables the agents' own documentation describes and that are useful for how GrayMoon runs them; type them by hand. They were read from the vendor pages on 2026-11-20 and are not checked by GrayMoon, so confirm a variable against the installed CLI version before relying on it. "(path)", "(URL)", "(key)" and "(number)" mean you supply the value.

Commit message and pull request text runs start the CLI without tools, so variables about commands, shells and terminals only matter for Open in Cursor, Grok CLI, Cursor Agent, Claude CLI and Codex CLI. The Claude and Codex Windows apps do not get any.

Grok Build (provider id `cursor`). The table was read and verified for its predecessor, Cursor Agent (source: cursor.com/docs/cli/reference/configuration, authentication); none of it has been confirmed for Grok Build 2.x behind a proxy. Grok Build's own pages name `XAI_API_KEY` for an API key and `GROK_HOME` for the configuration folder:

```text
NODE_OPTIONS            --use-system-ca   trusts the Windows certificate store as well as the bundled list; fixes
                                          "unable to get local issuer certificate" behind a TLS-inspecting proxy.
                                          GrayMoon adds it for Grok Build by itself on that error,
                                          after the options already listed (or found on the host at startup). Not on Cursor's pages;
                                          verified on the Node 24.5 the CLI bundles (NODE_USE_SYSTEM_CA=1 is ignored
                                          there, it is read from Node 24.6 on)
NODE_EXTRA_CA_CERTS     (path)            one extra PEM certificate to trust; Cursor's documented setting for proxies
                                          that inspect SSL
HTTPS_PROXY             (URL)             proxy for HTTPS traffic
HTTP_PROXY              (URL)             proxy for HTTP traffic
NODE_USE_ENV_PROXY      1                 needed for the CLI to honor HTTP_PROXY and HTTPS_PROXY
CURSOR_API_KEY          (key)             signs in without a browser; useful when the Worker runs as a service
CURSOR_CONFIG_DIR       (path)            moves the CLI configuration folder
```

Cursor's pages list no variable for telemetry, update checks or `NO_PROXY`. A proxy that does not support HTTP/2 streaming (Zscaler) is handled in the CLI configuration file (`network.useHttp1ForAgent`), not by a variable.

Codex (source: the Codex "Environment variables" page, learn.chatgpt.com/docs/config-file/environment-variables):

```text
CODEX_CA_CERTIFICATE    (path)            PEM bundle for corporate TLS interception or private root certificates;
                                          takes precedence over SSL_CERT_FILE. Codex's counterpart of the Cursor fix
SSL_CERT_FILE           (path)            fallback PEM bundle when CODEX_CA_CERTIFICATE is unset
CODEX_API_KEY           (key)             API key for non-interactive runs (codex exec, which GrayMoon uses)
CODEX_HOME              (path)            root of Codex state (config, sign-in, logs, sessions); default ~/.codex,
                                          and the folder must already exist
RUST_LOG                debug             log filter and verbosity (error, warn, info, debug, trace); codex exec
                                          defaults to error
```

Codex's pages document no proxy variable (`HTTPS_PROXY`, `NO_PROXY`) and no variable that turns off telemetry or update checks; those are settings in its `config.toml`. GrayMoon starts `codex exec` with `--ignore-user-config`, so a commit message or pull request text run does not read that file.

Claude (Claude Code; source: code.claude.com/docs/en/env-vars, which lists about 400 variables):

```text
CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP   1          stops Claude Code from ending background shell commands
                                                        under memory pressure. macOS and Linux only: Windows has
                                                        no memory-pressure signal, so it has no effect there.
                                                        Needs Claude Code 2.1.193 or later
HTTPS_PROXY                                  (URL)      proxy for HTTPS traffic
HTTP_PROXY                                   (URL)      proxy for HTTP traffic
NO_PROXY                                     (hosts)    domains and addresses that bypass the proxy
DISABLE_AUTOUPDATER                          1          stops background self-updates; "claude update" still works
CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC     1          turns off auto-update, telemetry, error reporting, feedback
                                                        and release notes together. Any non-empty value disables,
                                                        "0" and "false" included
DISABLE_TELEMETRY                            1          telemetry only. Any non-empty value opts out
API_TIMEOUT_MS                               600000     time for one API attempt to return response headers
                                                        (default 10 minutes)
CLAUDE_CODE_MAX_OUTPUT_TOKENS                (number)   output tokens per request
CLAUDE_CODE_EFFORT_LEVEL                     low        reasoning effort: low, medium, high, xhigh, max
CLAUDE_CODE_GIT_BASH_PATH                    (path)     bash.exe on Windows, when Claude Code cannot find it
BASH_DEFAULT_TIMEOUT_MS                      120000     default timeout of a foreground command (default 2 minutes)
CLAUDE_CODE_DISABLE_TERMINAL_TITLE           1          stops Claude Code from renaming the terminal tab
ANTHROPIC_BASE_URL                           (URL)      sends requests through a proxy or company gateway
ANTHROPIC_API_KEY                            (key)      API key instead of the subscription sign-in
CLAUDE_CODE_USE_BEDROCK                      1          use Amazon Bedrock (CLAUDE_CODE_USE_VERTEX, _USE_FOUNDRY
                                                        for the other providers)
CLAUDE_CONFIG_DIR                            (path)     moves the Claude Code configuration folder (default ~/.claude)
```

Claude Code needs no certificate variable for a TLS-inspecting proxy: `CLAUDE_CODE_CERT_STORE` defaults to `bundled,system`, so it already trusts the operating system's store. A client certificate is set with `CLAUDE_CODE_CLIENT_CERT`, `CLAUDE_CODE_CLIENT_KEY` and `CLAUDE_CODE_CLIENT_KEY_PASSPHRASE`.

A proxy or certificate needed by every agent can be listed once with scope All; an agent that does not read a variable ignores it. Values are stored encrypted, so a key or token may be listed, but it is then passed to every start of that agent.

### Install script guards

`App/Resources/install-worker.ps1` is shared by the manual command, the Desktop elevated install and `SelfUpdate` (`irm .../api/worker/install | iex`), so its guards cover all three:

```text
machine-wide mutex Global\GrayMoonWorkerInstall, held from before the service stops until the script ends;
  an abandoned mutex counts as acquired; released on every exit; a second install waits, then does its own full install
unique download zip %TEMP%\graymoon-worker-windows-install-<guid>.zip
after Expand-Archive every archive entry must exist on disk; otherwise the script fails
  before "graymoon-worker.exe install" (a partial install missing git2-*.dll breaks every
  LibGit2Sharp call until the Worker restarts)
```

The guards are pinned by `GrayMoon.App.Tests`. The App tracks a running self-update (`WorkerConnectionTracker.IsSelfUpdateInProgress`, `BeginSelfUpdate` / `EndSelfUpdate` in `WorkerBridge`); it ends only when a Worker reports the same product version.

### Worker CLI

```text
run
install
uninstall
start
stop
```

### Implementation areas

```text
Worker.razor
WorkerHub
WorkerConnectionTracker / WorkerVersionPolicy
WorkerPairingService
HostPrerequisiteRequirements / HostPrerequisiteState
install-worker.ps1
Worker CLI
SignalRConnectionHostedService
Worker queue state services
Desktop: DesktopNotificationHub.UpgradeWorker (SelfUpdate), WorkerInstaller
```

---

## 4. Repositories page

### User sees

Per repository:

```text
name
GitVersion (when versioning is on)
branch/tag
divergence
PR
dependency status (.NET Dependency only)
incoming/outgoing state
sync/status, including "not cloned" / "error" with a short reason
Actions-related status (CI on)
"off feature branch" badge (Feature context)
```

The Workspace-role repository is pinned first under a **Workspace** header. Source repositories are grouped by dependency level in a .NET Dependency Workspace, or listed flat under a **Repositories** header otherwise (section 1).

### User can initiate

```text
sync/fetch
branch operations
tag operations
update branch from default
dependency updates (.NET Dependency)
push
pull/sync commits
Undo Push
custom dependencies
configured-file dependency diagnostics
create PR
merge PR, bulk Merge PRs...
restore packages (.NET Dependency)
Prepare Workspace
Return to Default
Authorize SSO (after an SSO clone failure)
```

### Implementation areas

```text
WorkspaceRepositories.razor + partials
WorkspaceRepositoriesHeader / WorkspaceRepositoriesLevelHeader / WorkspaceRepositoriesRow
WorkspaceGridPresentation
IWorkspaceRepositoryLinkListQueryService
WorkspaceGitService
Workspace*Operations
WorkspaceProjectRepository
WorkspacePushService
WorkspacePullRequestService
WorkspaceStateRecomputeScope
BackgroundJobService
```

---

## 5. Synchronize repository / Workspace

### User goal

Refresh GrayMoon so the persisted grid reflects the real local Git state.

### Worker work

May include:

```text
clone/validate repository
fetch
GitVersion (only when the profile uses it)
branch/default branch
commit counts
tags/refs
project discovery (.NET Dependency only)
hook installation
```

### App work

```text
persist repository snapshot
merge project state
recompute dependencies
refresh PR as needed
import versionFiles from graymoon.json when the Sync includes the Workspace repository (special context)
detect definition drift when the Sync includes the Workspace repository
add the repositories graymoon.json lists and the Workspace does not have (IWorkspaceSyncOperations only, special
  context, when the Sync or Pull handled the Workspace repository): fetch repositories if one is unknown, link, sync
broadcast Workspace sync
```

### Clone failures and GitHub SSO

A GitHub API call refused for SSO (a 403 with `X-GitHub-SSO: required`, or naming SAML enforcement) is turned into one short message without GitHub's text or URL (`GitHubSsoRefusal`, `GitHubApiErrorHelper`). The Repositories page shows the banner `Connector "x" uses a token that needs to be authorized.` with **Authorize**; Restore From Repository shows the same message with **Authorize** and **Retry** where the branches could not be listed.

A failed clone stays failed: the row shows **not cloned** (or **error** when the repository was already cloned and the fetch failed) with a short sanitized reason, never InSync. A folder created by the failed clone that holds only `.git` (or nothing) is deleted; other content is left and the message says to move it aside. After a failed fetch or a failed checkout of the recorded commit, the disk decides: without a `.git` in the folder (an empty folder, or a clone that was removed again) the row says **not cloned**, otherwise **error**.

When GitHub rejects the token for SAML SSO (`GitHubSsoAuthorization`, `GitRemoteFailureKind.ssoAuthorizationRequired`, detected only from explicit markers and winning over a generic 403), the row shows "GitHub SSO authorization required" with an explanation naming the OAuth app and organization, and an **Authorize SSO** link:

```text
shown only for an exact https://github.com URL on the default port with path /orgs/{slug}/sso or
  /enterprises/{slug}/sso (TryValidateAuthorizationUrl, re-validated in RepositorySsoPresentation)
target=_blank rel="noopener noreferrer" referrerpolicy="no-referrer"
available on clone and clone-into only, not on fetch
retry = the normal per-repository Sync; GrayMoon never opens the browser or polls for the authorization
SSO failures are never retried automatically (GitRetryClassifier)
authorization_request is redacted in logs and the overlay terminal
the URL is never persisted: the sentence lasts for the page session and is dropped on reload or
  context switch; the not-cloned / error status persists
one token across N repositories gives N independent rows; one authorization covers the organization
```

---

## 6. Branch menu

Branch menu (header split button, `WorkspaceRepositoriesHeader.razor`) in the special Workspace context:

```text
Prepare Workspace
New Branch
Switch Branch
Create PR
Merge PRs...        (flat grid only; a level-grouped grid has it in each level-header menu)
Return to Default
```

The menu controls the Workspace's main checkouts.

In a Feature context the primary button reads **Feature** and the menu offers:

```text
Create PR
Merge PRs...
Remove Feature
```

The primary button follows `DeterminePrimaryAction`: **Create PR** when at least one repository has a creatable PR; otherwise **Branch** in the Workspace; in a Feature **Remove** only when `AllFeaturePrsCompleted` (at least one PR, none open, nothing creatable), else **Feature**. A fresh Feature with no commits and no PR shows **Feature**. The level header hides Return to Default in a Feature context, and Return to Default is refused service-side in a Feature ("Return to Default is a Workspace action.").

### New Branch

Creates the selected branch across repositories. Not offered in a Feature.

When a local branch of that name is already in a repository, nothing is created there: the Worker (`GitService.CreateBranchAsync`) checks the existing branch out as it is, the chosen base is not used, and the response says `alreadyExisted`. This is decided before the create, so a create that fails for any other reason (a base that does not exist, local changes in the way) is a failure and never ends on another branch. The caller reports it as a warning built by `BranchAlreadyExistedWarning.Describe`, for example "Branch 'feature/x' already existed in 2 repositories (api, web). It was checked out as it is and was not created from the base branch.": New Branch for one repository (`CreateBranchApiResult.AlreadyExisted`), Create Branches (`BranchCreationOutcome.AlreadyExistedByRepositoryId`) and Prepare Workspace (`PrepareWorkspaceResult.BranchAlreadyExisted`, also in the REST response as `branchAlreadyExisted`). Test anchors: `GitServiceCreateBranchTests`, `CreateBranchesOutcomeTests`.

A repository without commits has no base to branch from (git answers "'main' is not a commit"). When HEAD is unborn and the base does not exist either, the Worker runs `git checkout -b <new>` without a start point: the new branch takes the place of the unborn one, and the index and the files stay. The base is not used. Git runs no post-checkout hook there, so New Branch for one repository (`WorkspaceBranchOperations.CreateBranchAsync`) records the branch the Worker reports checked out itself, as a checkout does. A checkout in such a repository (`GitService.CheckoutBranchAsync`) is a success for the branch it is already on and moves the unborn HEAD for any other name.

GitVersion cannot compute a version for such a repository. The Version cell shows "unresolved" and the row shows one sentence, "Repository has no commits yet, so it has no version.", instead of GitVersion's output. For any other GitVersion failure the row shows the message of the exception GitVersion printed ("GitVersion: ..."), without the log lines and the stack trace (`GitVersionFailureText`); the full output is in the Worker log. GitVersion is not started for a repository without commits, nor when git cannot read the commit; the row then shows what git said.

### Switch Branch

Computes compatible/common branches and performs coordinated checkout. Not offered as a bulk action in a Feature.

The list of common branches (`WorkspaceBranchOperations.GetCommonBranchesAsync`) is the intersection over the repositories the checkout depends on. Three kinds of repository are not asked: one on a tag, a read only one (`RepositoryOperationPolicy.IsOptional`, `ReferenceRule.Optional`), and one with no branch at all, which is a repository without commits. The checkout (`WorkspaceBranchHandler.CheckoutBranchForWorkspaceAsync`) switches a read only repository when it has a local or remote branch of that name and otherwise leaves it where it is: not attempted, not counted, not a skip and not an error. A repository without commits is still attempted and shows git's answer on its row. Test anchors: `ReferenceRepositoryEnforcementTests`, `ServiceGapCharacterizationTests`.

### Create PR

Starts multi-repository PR creation (section 24). Which repositories are offered is `PullRequestEligibility` (`Services/PullRequests`), the rule `gm_pull_request_create` uses too: allowed by the policy, on a branch that is not the default branch, with commits to merge (ahead of the default branch; in a Feature, ahead of its parent branch or with a HEAD that differs from the Feature's base commit), on GitHub, and without an open pull request in the repository or its upstream fork. The PR targets the branch the head was created from (`PullRequestBaseResolver`): the Feature's parent branch, or in the Workspace context the recorded branch baseline (`WorkspaceRepositoryBranchBaseline`), else the default branch.

### Merge PRs...

Opens `BulkMergePullRequestsModal` over the scope (a level, the Workspace or Repositories header set, or all repositories). Candidates are resolved from the persisted PR table, not from the virtualized render cache. The "Return to default branch" checkbox shares its remembered value with the single-PR dialog and is hidden in a Feature. When checked, **Merged** (default) or **All repositories** chooses the return set: Merged returns only repositories whose PR just merged; All repositories also returns every other repository in the same dialog scope that had no open PR and is not on a tag (tag checkouts are never returned). Returning after a bulk merge uses `ReturnToDefaultUnattendedBatchAsync`: ids deduped, branches refreshed in parallel, one PR refresh, eligible repositories returned in parallel (tag checkouts completed as untouched), one recompute only when at least one returned. Overlay progress shows counts only (no "(failed)" annotation); repository failures surface on the workspace afterward. When every row succeeded but a branch could not be deleted, the closing toast is the warning of section 14 instead of the success message; repositories the return left out by policy are appended to the success message.

### Return to Default

Runs shared preflight and cleanup execution (section 14).

---

## 7. Per-repository branch/tag controls

The user can:

```text
inspect branches/tags
refresh refs
checkout branch
checkout tag
set upstream
delete branch where supported
update branch from default
```

Tagged repositories are intentionally protected from mutating workflows: a repository checked out on a tag (including a Workspace tag pin in `graymoon.json`) is never a candidate for Push, Sync Commits, Update Dependencies, Return to Default, Prepare Workspace branch work, or bulk Merge PRs... return-to-default follow-ups. Those operations leave the tag checkout untouched rather than failing it.

### Read only repositories and the operation policy

Whether an operation runs on a repository is decided in one place, `RepositoryOperationPolicy` (`GrayMoon.Application/Repositories/Policy`). How the policy is put together (subject, sources, the three ways to ask, skips) is in 02, section 7B. The table is its rule table. "all" is an action on several repositories (a repository that is not allowed is skipped and named), "one" is an action on one named repository (it is refused with a message).

```text
operation                              on a tag   read only   snapshot in a Feature
Sync (Workspace), Fetch                yes        yes         yes
Sync from a row, Sync of a level       no         yes         yes
Refresh projects, Restore packages     no         yes         yes
Pull                                   no         yes (fast-forward only)   no
Switch Branch (one repository)         yes        yes         no
Checkout in all repositories           yes        when it has the branch (never required)   no
Create branch                          yes        no          no
Return to Default                      no         one: plain switch to the default branch; all: no   no
Return to Default cleanup              no         no          no
Delete local branch                    yes        yes         no
Delete remote branch / forced delete   yes        no          no
Update Branch from Default             no         no          no
Update dependencies, version files     no         no          no
Commit by GrayMoon (after an update)   no         no          no
Commit in Changes                      no         no          no
Push                                   no         no          no     (also no for a repository archived on the provider)
Set upstream                           yes        no          no
Undo push                              no         no          no
Create / merge pull request            no         no          no
Run workflow                           yes        no          no
Stage, unstage, discard                yes        one: yes; all: no         one: yes; all: no
Create Feature branch                  no (detached at the tag)   no (snapshot)   no
```

The Workspace repository is never read only: the read only columns do not apply to it. The archived rule does.

Changes treats a repository on a tag like a read only one. A tag checkout has no branch, so a commit there would leave the tag behind on a detached HEAD that no push can send. Commit is refused ("Repository is on a tag. Checkout a branch before committing."), and Commit, Stage All, Unstage All and Undo across all repositories leave the repository out and name it; staging, unstaging and discarding that one repository still work. The page reads the tag state from the policy (`WorkspaceGitChangesRepositoryView.IsOnTag`, `IsLocked` for read only or on a tag).

The buttons of a row ask the same table. In a Feature the commits badge of a read only snapshot is off, because a snapshot allows neither pull nor push; a repository on a tag has it off for the same reason. A branch without an upstream can become read only when its commit is on the remote.

A pull request of a repository that does not allow Merge PR (read only, a snapshot) keeps its chip, but the merge segment is dimmed and its title gives the reason (`PullRequestChip.MergeBlockedReason`, from `BlockedReason(RepositoryOperation.MergePullRequest)`). A click still opens the merge dialog so the pull request can be inspected; there the reason is shown and the merge action is disabled, while Close pull request and the title edit work as before. Merge PRs... lists such a pull request with the reason as its status ("Repository is read only. Not merged."), with a disabled checkbox that Select all leaves out (`BulkMergePrRow.MergeBlockedReason`); View details still opens it. `WorkspacePullRequestOperations.MergeAsync` / `MergeManyAsync` refuse the same repositories for REST and any other caller.

Messages: "Repository is on a tag; checkout a branch first.", "Repository is pinned to a tag. Checkout a branch before pushing.", "Repository is on a tag. Checkout a branch before committing.", "Repository is read only.", "Repository is a read only snapshot in this Feature.", "Repository is archived on the provider. Pushes are rejected.". A bulk action reports its skips in one sentence built by `RepositorySkipSummary` (read only, tag and archived repositories counted apart); skips are shown as information and never in place of an error or a warning. The REST responses carry them in `Skipped` with the reason by name.

Read only is set in Edit Workspace's Lock tab ("Repository Lock": Lock All, Unlock All, "New repositories are locked as read only", "Use shared", and the "For the team:" row) and with Lock / Unlock in the Switch Branch dialog; both call `IWorkspaceReferenceOperations` (`SetAllAsync`, `SetRepositoryAsync`, `SetDefaultAsync`, `ResetLocalAsync`). With a Workspace repository the plain actions and the Switch Branch button write `graymoon.local.json` (scope `Local`) and the team row writes `graymoon.json` (scope `Shared`); this computer's choice wins, and every repository that becomes read only here is checked first, whichever file makes it so (03, section 4B). Lock All and Unlock All apply immediately and are not part of Save. Enter in the Workspace dialog does not save while a lock confirmation is open. Turning it on is refused, for every selected repository, when one of them has unpushed commits or an unreadable upstream state in the Workspace checkout or in a Feature worktree; uncommitted changes are a warning. The search box takes `ro:yes` and `ro:no`; the Workspaces list shows None, Some or All; the definition banner names repositories whose read only state differs from `graymoon.json`; the Restore Workspace preview has a Read only row.

Switch Branch marks branches held elsewhere (`WorkspaceBranchOccupancyService`, `BranchOccupancyKind`): **Current**, **Feature** (checked out by a Feature), **Workspace** (held by the special Workspace checkout), **Worktree** (an external worktree). Checkout is allowed only for unoccupied or current branches; an ordinary delete only for unoccupied ones. Deleting a Feature-held branch opens Remove Feature; deleting an external-worktree branch runs `AnalyzeExternalWorktreeCleanupAsync` with an inline confirmation (a dirty worktree needs a second confirmation) and `RemoveExternalWorktreeAsync`. Delete errors show the server's error text. The Tags-tab entry point passes the repository id so badges appear there too.

### Feature branch guard

A Feature keeps every repository on its Feature branch (the Feature name), or detached at its tag when the repository is tag-pinned. `FeatureBranchPolicy` / `IFeatureBranchGuard` enforce this service-side for the dialog, REST and bulk paths:

```text
create branch               refused ("A Feature keeps every repository on its Feature branch...")
checkout another branch     refused; remote branches too
checkout a tag              only in tag-pinned repositories (moves the pin)
tag-pinned repo -> branch   refused ("This repository is pinned to a tag in this Feature...")
Return to Default           refused ("Return to Default is a Workspace action.")
fetch, delete, set upstream, Update Branch from Default    always allowed
```

In a Feature, Switch Branch hides New Branch, shows the own branch as **This Feature** (checkable), shows **Return to Feature branch** when the repository has drifted, and warns that a delete affects a branch shared by the Workspace and all Features. A repository that is off its Feature branch (for example after a terminal checkout) shows an **off feature branch** badge on its row; clicking it opens Switch Branch. Drift is a warning only, never NeedsRepair.

Implementation:

```text
IWorkspaceBranchOperations
WorkspaceBranchOperations
WorkspaceGitService.Branches
RepositoryBranchWriter
WorkspaceBranchOccupancyService
FeatureBranchPolicy / IFeatureBranchGuard
SwitchBranchModal
Worker branch commands
```

---

## 8. Prepare Workspace

### User input

```text
branch name
based on (default branches, or a branch common to every repository)
skip repos on tags (shown only when a repository is on a tag)
update dependencies
push changes (enabled only with "Update dependencies")
restore packages (starts unticked; when unticked, the push does not restore locally)
commit message options
```

### Flow

```text
0 fetch the selected repositories ("Fetching the base branches...",
  IPrepareWorkspacePhases.FetchBasesAsync -> the Quick Fetch's FetchCommits)
1 create branches in parallel with inline state sync, hooks suppressed
  (WorkspaceBranchHandler.CreateBranchesWithOutcomeAsync -> BranchCreationOutcome)
2 branch gate: every targeted repository must be provably on the new branch
3 then one of: branches only | update only | update and push as two lanes
```

A new branch starts at `origin/<base>` when that ref exists, which is only as new as the last fetch, so step 0 fetches first (sync before prepare). A repository whose fetch fails, or a Worker that is not connected, stops the workflow before any branch is created: each failed repository shows "Fetch failed: ..." and the page shows `PrepareWorkspaceOrchestrator.FetchFailedMessage`. The fetch moves no branch and changes no working tree. The page, the REST `prepare-workspace` endpoint and the MCP tool `gm_workspace_prepare` all run this one orchestrator. The MCP tool has the dialog's defaults (update dependencies where the profile has it, leave repositories on tags alone), except that it never pushes.

The branch gate (`PrepareWorkspaceOrchestrator.GetBranchFailures`) counts as a failure a reported error, a requested repository that was never targeted, an attempt with no result, and a success whose checked-out branch is unknown or different. Any failure, or zero targeted repositories, stops the workflow with "Prepare Workspace stopped: branches could not be created in all selected repositories. No dependency updates or pushes were started." (`PrepareWorkspaceResult.BranchesStoppedMessage`), or "Prepare Workspace stopped: no repositories were selected."; nothing is updated, committed or pushed, and branches already created are left in place.

A repository where the branch was already there passes the gate (it is on the branch), but the branch was not created from the chosen base. The run goes on, the orchestrator logs it, and `PrepareWorkspaceResult.BranchAlreadyExisted` names those repositories: the page shows the warning of New Branch (above) and REST returns `branchAlreadyExisted`.

Update and push (both options) runs through the same shared combined operation as the Repositories page and the popup (`IWorkspaceUpdateAndPushOperations`, origin `PrepareWorkspace`): the two-lane pipeline when possible, otherwise the sequential update followed by a synchronized push. The dialog's Restore packages choice is `RestorePackages` on that run. The box starts unticked, and an unticked box does not restore during the combined run or a later normal push. Push only uses the same choice. When a synchronized push is not possible, the run stops after the update with "Continue with normal push?" (the page asks; REST returns 409 with a `pendingApprovalId`) and pushes only after the user agrees. Update only and Push only stay standalone. Update only commits only in the selected repositories (`onlyRepositoryIds`), version files included, so a repository that was not selected gets no commit on the branch it is on. `PrepareWorkspaceResult` carries `BranchesCreated`, `BranchErrors`, `Update`, `Combined` and `PushPending` (Push only). REST `/prepare-workspace` returns the same stop message. REST `POST /api/workspaces/{id}/update-and-push` runs the same operation for the Workspace context (200 done or nothing to push, 409 approval required or refused, 400 failed) and `POST .../update-and-push/approve` with `pendingApprovalId` continues a normal push.

### Implementation

```text
PrepareWorkspaceModal
WorkspaceRepositories.PrepareWorkspace
IWorkspacePreparationOperations
PrepareWorkspaceOrchestrator
IPrepareWorkspacePhases / PrepareWorkspacePhases
UpdateAndPushOrchestrator
IWorkspacePushOperations
```

---

## 9. Dependency update

Available only when the profile has dependency-aware update (.NET Dependency). A Workspace without it updates version files only, through **Update Files**.

### User can

```text
update all pending repositories (Update)
update one repository
update by dependency level (Level N Only)
update version files only (Update Files)
Update & Push... (two lanes)
choose commit-message behavior
optionally continue to push
```

While dependencies are unmatched and nothing is incoming, the header shows a yellow **Push Updated** split button instead of Update and Push (`DetermineUpdateControl`; menu: Level N Only, Update Only, Update Files, Push Only, and Undo Push Commits when a push is recommended). The header of that level N in the grid also shows a small yellow **push updated** badge in front of its repository count (`WorkspaceRepositoriesLevelHeader.DetermineShowsPushUpdated`); it runs Level N Only and is disabled by the same rule as the header button (`DetermineUpdateDisabled`). No other level shows it, and it is absent while the header shows Update.

On the Workspace (never in a Feature), the lowest level where a Source repository still has an open pull request shows a **merge** badge of the same style (`DetermineShowsMerge`, from `WorkspaceRepositoryHeaderStateDto.LowestLevelWithOpenPr`, which counts every repository and not only the rows virtual scrolling has loaded). It opens Merge PRs... for that level, the same as the level menu item, and is disabled when the level menu's actions are. Push updated usually sits one level above it. When one level shows both, the merge badge is gray (`DetermineMergeIsMuted`), because the dependencies of that level are out of date and Push Updated comes first; Merge PRs... of a level that shows push updated (badge or menu item) first asks "The dependencies of Level N are out of date ... merge anyway?" and opens the dialog only on Merge Anyway. Both badges are centered in the level header (`.dependency-level-action-badge` in `wwwroot/css/dependency-level-header.css`).

### Internal plan

Based on:

```text
project dependencies
current GitVersion values
configured-file tokens
custom dependencies
generated packages
tag/write eligibility
```

In a Feature context, repositories whose Feature PR is merged get their GitVersion from the default-branch tip before the update ("versions from default", section 32).

### Effective versions

Producers are compared through their **effective version**, not the calculated GitVersion. A repository whose branch GrayMoon created and that still sits on that branch point reuses the version its parent branch already published (data in `03-data-model-and-persistence.md`, section 22). `EffectiveVersionResolver` decides per repository and context:

| Kind | When |
|---|---|
| `InheritedVerified` | allowed by `RepositoryOperationPolicy` (Push), a recorded branch point, `HeadCommit` equals it, at least one required package, the Worker's `GetGitVersionAtBranchPoint` says the commit is on `origin/<parent>` and returns the parent's version there, and every required package is `Available` at that version on its mapped connector |
| `InheritedUnverified` | the same first conditions, no required packages, and at least one `{@Repo}` version-file token uses its version (a service image stamped in a compose `.env`, for example): there is no package to look up, so it inherits the parent version without a registry call (reason `TokenConsumersOnly`) |
| `Own` | everything deterministic that is not inheritance: protected by policy, no branch point, not on it, no version consumer at all (or no GitVersion in the profile), not on the remote parent, the parent branch itself not on the remote (never pushed; asked again on every resolution), parent version not computable, or a required package `VersionNotFound` (also: no registry has it after a registry sync that answered) |
| `Unresolved` | on the branch point and otherwise eligible, but a lookup answered with anything else (401/403, timeout, 5xx, malformed, a failed registry sync); also a read only snapshot whose source branch version cannot be calculated (or whose source branch is not on the remote) while something uses its version |

**Read only snapshots.** A Feature holds a read only repository as a detached worktree (`IsReferenceSnapshot`). GitVersion on a detached HEAD versions "(no branch)", not the branch the commit was taken from: a commit three commits after tag `1.2.0` on `main` is `1.2.1-main.3` in the Workspace and `1.2.0` in the snapshot. A snapshot is therefore never `Own` because of policy. When it was taken from a branch (`SourceBranchName`), its effective version is that branch's version at the snapshot's `HeadCommit`, asked from the Worker with the same `GetGitVersionAtBranchPoint` (`RepositoryBranchBaselineReader.LoadReferenceSnapshotSourceBranchesAsync` gives the branch): `InheritedUnverified`, reason `ReferenceSnapshot`, with or without a version consumer, and without a registry lookup (a snapshot never publishes, and the Workspace uses that version without a lookup too). When the Worker gives no version (the commit is not on `origin/<source>`, or GitVersion fails) and a repository in the Feature uses the snapshot's version, it is `Unresolved` and operations stop with "Cannot calculate the version of the read only snapshot {repository}: ... Nothing was changed."; when nothing uses it, it is `Own` with reason `BaselineNotOnRemoteParent` or `ParentVersionUnavailable`. A snapshot taken from a tag or from a detached Source has no source branch and stays `Own` (`PolicyProtected`): its detached GitVersion is what the Workspace calculates too. The stored version is reused for the same HEAD like any inherited decision; a decision stored before this rule (`PolicyProtected`) is replaced on the next refresh.

Required packages are the package ids of the repository (physical and generated, `PackageId` else `ProjectName`) that csproj consumers in the context reference; version consumers also include `{@Repo}` version-file tokens. `PackageAvailabilityVerifier` deduplicates lookups per (connector, package, version), runs them bounded by `MaxParallelOperations`, and caches only `Available` for 2 minutes (`PackageAvailabilityCache`, injected `TimeProvider`); a fresh answer of any other kind clears the cached one.

It runs after every state write for a context (`WorkspaceStateRecomputeScope.RecomputeAsync`, which runs in the hook sync queue that "Applying pending repository changes..." waits for: a decision that came from a branch point check of the current HEAD, the same parent branch and branch point, and the same required packages on the same registries (`EffectiveVersionEvidenceKey`) is kept without a Worker or registry call, anything else is checked with cached answers; a failure is logged and leaves the stored decisions), after each update level's version refresh for the repositories that committed (they left the branch point, so no Worker or registry call), and at the start of an operation with fresh answers (`EffectiveVersionStartCheck`): Update, Update and Push (both lanes and the sequential path run the same update) and Prepare Workspace check after reading the project files and before the first level; bulk Push checks in `WorkspacePushOperations.GetPlanForLinksAsync`, after it has waited for the Git events of the Workspace that are not applied yet (`IWorkerSyncNotificationBarrier`, "Applying {n} pending repository changes..." only when there are any), as Update does: the plan reads the stored commit, outgoing count and effective version, and a commit whose event is still queued would otherwise be left out as "nothing to push". When a repository in scope is `Unresolved` the operation stops before any change with "Cannot verify the published package {id} {version} for {repository}: connector {name} returned HTTP 403. Fix the connector and run again. Nothing was changed." (`WorkspacePushPlan.StopMessage` for Push). A repository that must publish because a package is missing is reported as "{repository}: package {id} {version} is not published; publishing {own version} instead." Push of one named repository does not run the check.

A consumer that references the inherited version gets no update and no unmatched badge; a real mismatch (an older pin) is still rewritten. `{@Repo}` resolves to the effective version, `{@Repo:branch}` and `{@Repo:commit}` are unchanged, and a rewrite is a real commit, after which the repository has its own version. A file that stamps its own repository's `{@Repo}` gets no special rule: it is compared with the effective version while the repository inherits, and with the calculated GitVersion after a commit.

### Implementation

```text
IWorkspaceUpdateOperations
DependencyUpdateOrchestrator
UpdateAndPushOrchestrator
WorkspaceProjectRepository
WorkspaceFileVersionService
Worker file/project/restore commands
```

---

## 10. Restore packages

### User can

Restore package state from the Workspace or dependency-level workflows (.NET Dependency only; restore methods do nothing without `UsesPackageRestore`).

### Internal behavior

Uses discovered project paths and calls `dotnet restore` through the Worker.

Restore also runs in `PushOrchestrator` after each level's push. `DependencyUpdateOrchestrator` never restores. A restore that fails after a pushed level does not fail the push: when it is the only problem, the run ends as done with a warning (`OperationResult.Warnings`, "Push finished, but package restore failed in N repositories.", shown with `IToastService.ShowWarning`: amber, 6 seconds like an error), and the repository keeps its restore error in the grid. Next to a real push failure it stays part of the failed run.

---

## 11. Push

### User can

```text
push one repository
push pending repositories
run synchronized push
run Push Updated workflow
run Update & Push (two lanes)
```

### Which repositories a bulk push selects

`WorkspaceRepository.GetRepositoryIdsNeedingPushAsync` (called by the push plan, the package wait and the push lane, which adds what the update committed) decides from the context's state row, with no Worker call:

| # | Condition | Result |
|---|---|---|
| 1 | Not allowed by `RepositoryOperationPolicy` | not pushed (policy skip) |
| 2 | Outgoing commits | push |
| 3 | `BranchHasUpstream` is not `false` | not pushed |
| 4 | No upstream, and no recorded branch point or `HeadCommit` is not on it | push (the rule before effective versions) |
| 5 | No upstream, on the branch point, inheritance valid for this HEAD | not pushed: "Skipped push of {repository}: no commits, required packages verified at {version}." (`InheritedUnverified`: "Skipped push of {repository}: no commits, version files use the parent version {version}.") |
| 6 | No upstream, on the branch point, `Own` for this HEAD, no version consumer | not pushed: "Skipped push of {repository}: no commits, and no repository in this context uses its version." |
| 7 | No upstream, on the branch point, `Own`, a version consumer | push: it must publish |

The Repositories grid Version cell shows the effective version when the inheritance is valid (`WorkspaceRepositoryLink.IsVersionInherited`), in `.version-inner--inherited` (the theme's secondary text color, a little brighter than the muted calculated version), titled "Inherited published version {effective} from {parent branch} at {short SHA}. Calculated GitVersion: {calculated}. Click to copy effective version." (for `InheritedUnverified`: "Inherited version ... (used by version files only, no package to check). ..."; for a read only snapshot: "Version {effective} of {source branch} at {short SHA}, the commit this read only snapshot stays at. GitVersion of the detached checkout: {calculated}. Click to copy version.") Otherwise it shows the calculated GitVersion as before; for `Unresolved` the title adds the reason. Click copies the displayed value, and the clicked state is keyed by repository and displayed value (`WorkspaceRepositories.VersionClickKey`). REST and other read models keep `GitVersion`.

An unresolved, missing or stale decision gets row 4's result. Rows 5 and 6 are "no work" (`WorkspacePushPlan.NoWork`, `GetPushNoWorkReasonsAsync`), not policy skips. A consumer that references an inherited version passes the package wait on its first lookup. A push of one repository (`PushSingleAsync`) always pushes, subject to policy. Because a skipped branch has no commits, no pull request can exist for it.

### What the overlay shows while the plan is built

The Push button builds its plan inside the page job (`WorkspaceRepositories.OnPushClickAsync` -> `PreparePushAsync`, scopes of its own through `ScopedExecutor`), so the loading overlay is up from the click and Abort stops the plan ("Push cancelled."). `IWorkspacePushOperations.GetPlanAsync` takes an optional `IProgress<OperationProgress>` and reports "Checking versions..." (`WorkspacePushOperations.CheckingVersionsMessage`), then "Checked {x} of {y} repositories..." (`EffectiveVersionResolver.CheckedMessage`) as each branch point GitVersion run on the Worker finishes; Update shows the same count. Nothing is prepared while it runs: the plan only checks archived state, effective versions and the selection. No repository names and no other steps are shown. A repository whose stored decision is inherited for its current HEAD keeps that parent version even at an operation start (`bypassCache`): the parent version at a fixed commit does not change, so the Worker is not asked and it is not counted; only the registry is asked again. A Push with nothing new therefore makes registry calls and no GitVersion runs. With progress the resolver also writes one line per repository to the job's overlay terminal (label `versions`, `EffectiveVersionResolver.TerminalLine`): "{repository}: uses the published parent version {version} (...)", "uses the parent version" for `InheritedUnverified`, "own version {version} (...)" with the reason, and an unverifiable package as a red (stderr) line. The background refresh passes no progress and writes nothing. Without the synchronized-push dialog the same job goes on into the push. When the dialog is needed the job ends and the dialog opens with the plan; Proceed starts the push job without building the plan again. A stop message is a toast when the job ends, and so is "No repositories to push.", which counts the "no work" branches in one sentence instead of listing them (`WorkspaceRepositories.NothingToPushMessage`; each one's sentence is in the log). Prepare Workspace's push stage, the notification panel's push and Update and Push report the same plan steps; Update's own start check reports the counted step too.

### When Push asks for attention

`RepositoryOperationPolicyExpressions.HasCommitsToPush(outgoingCommits)` is the one rule: a repository asks for a push only when it has outgoing commits. The header's yellow Push button (`IsPushRecommended`, the four header queries of `WorkspaceRepositoryLinkListQueryService`, expanded by `ExpandRepositoryPolicy`), the yellow commits badge (`CommitsBadge.DetermineColors`) and the notification panel (`WorkspacePendingActionsService`) all use it, after the Push policy. A branch without an upstream and without commits does not count; its commits badge is the neutral gray cloud (`--badge-neutral-bg`, the gray of the PR "none" and dependencies "none" badges). Push stays available as the plain button and still pushes such a branch when the selection table above says so (rows 4 and 7). Clicking the gray cloud badge first asks to confirm (`WorkspaceRepositories.UpstreamOnlyPushMessage`: no commits were made, push the branch anyway to set its upstream?); Set upstream goes on with the usual single-repository push.

The notification panel (the card at the bottom right) has one more rule: it does not appear when the only reason for it are commits that an agent made with `gm_changes_commit` in that context, before and after a push, also when the push failed (the push reports that itself). It appears as before for a commit of a person, for commits GrayMoon does not know the author of, for an update and for commits to pull; it then lists the repositories with agent commits too, because Push pushes them as well. The Push button and the commits badge of the Repositories page count agent commits like any other. The rule and its limits are in `03-data-model-and-persistence.md`, "Agent commit mark".

### Synchronized push

Uses dependency levels and package registry waiting (.NET Dependency). A Basic Workspace pushes in parallel with no levels, registry wait or restore (`WorkspacePushStrategySelector` -> `BasicGitPushStrategy` / `DotNetDependencyPushStrategy`).

### Update and Push (two lanes)

`UpdateAndPushOrchestrator` runs the update lane (`DependencyUpdateOrchestrator`, raising `onLevelCompleted` after every level, including levels with nothing to update) and the push lane (`WorkspacePushService.RunPushLaneAsync`, own DI scope, plus a fresh scope and DbContext for every level it receives, so it never reads back entities it tracked before the update rewrote them) connected by a single-reader channel, so level N is pushed while level N+1 is being updated and a level's CI/package wait overlaps later updates. Before each level, the lane matches registries only for required package ids that still have none, so a package created by an earlier level of this run is found after that level is pushed. `TwoLaneProgress` shows whichever lane reported last in the normal overlay. When `CanRunPushLaneAsync` fails (an unmatched package whose producer is not in this run, or no registry is reachable) nothing runs and the page falls back to the sequential update-then-push with its "Continue with normal push?" prompt. On an update exception the channel is completed, the push lane settles, and the exception is rethrown.

### Implementation

```text
IWorkspacePushOperations
WorkspacePushOperations
WorkspacePushService
PushOrchestrator
UpdateAndPushOrchestrator
package registry services
Worker Git push command
```

---

## 12. Pull / synchronize commits

### User signal

Incoming/outgoing badges and sync actions.

### Behavior

Pull/sync logic avoids simply pushing when incoming commits first require reconciliation.

Implementation:

```text
IWorkspaceSyncOperations
WorkspaceCommitSyncHandler
Worker commit-sync command
```

---

## 13. Undo Push

### User can

Revert outgoing commits while choosing whether to keep changes.

### Implementation

```text
WorkspaceRepositories.UndoPush
IWorkspaceSyncOperations.UndoPushAsync
WorkspaceUndoPushHandler
Worker undo/reset command path
```

The Worker (`UndoPushCommand`, `GitService.ResetToRemoteAsync`) first reads which branch is checked out. The branch name of the request comes from stored state, and `git reset` moves whatever is checked out: when the checkout is on another branch (switched outside GrayMoon and not stored yet) or on no branch, the undo is refused with "The repository is on branch 'x', not 'y'. Sync it and try again. Nothing was changed." and git changes nothing. Otherwise it runs `git reset --mixed` (keep changes) or `--hard` to `origin/<branch>`. The `--hard` one is refused before the branch moves when a link is in the way (see the paragraph that starts with "Git for Windows takes a junction for a plain folder"). When that ref does not exist because the branch was never pushed, the target is `git merge-base --all HEAD <compare refs>`, where the compare refs are the ones the outgoing count uses (`IGitRepositoryReader.GetNoUpstreamCompareRefsAsync`: the Feature's parent branch, local and on `origin`, whichever exist, otherwise the default origin branch). With both, git answers the nearer merge base, so no commit of the parent branch is undone. With no compare ref, no common commit or more than one merge base (the branch merged both lines of a diverged parent) the undo fails and changes nothing. The same holds when git cannot list those refs, and when the checkout is switched before the reset: the branch is read again under the write lock. The command never pushes or fetches, so the request carries no connector token and `ResetToRemoteAsync` takes none. The state it reports afterwards includes the projects only after a discarding undo in a Workspace that discovers projects: the reset put the project files of the remote commit back and no git hook reports a reset. After "keep changes" the files are as they were, so nothing is scanned and the stored projects stay. The Undo Push Commits dialog says the same: a branch that is on the remote goes back to its `origin` branch, a branch that was never pushed goes back to where it left its base branch, and nothing is pushed.

---

## 14. Return to Default

Workspace context only; refused in a Feature.

### Analysis

`AnalyzeReturnToDefaultAsync` returns:

```text
ReturnToDefaultPlan
ReturnToDefaultRepositoryPlan
```

It refreshes enough state to determine:

```text
already on default
tag checkout (excluded - never mutated, does not block the plan)
ahead of default
upstream
PR merged/closed/open
blocking reason
whether explicit discard confirmation is needed
```

### Execution

`ExecuteReturnToDefaultAsync` receives explicit `ReturnToDefaultOptions`. Repositories on a tag are skipped (untouched), not reported as errors.

### A branch that could not be deleted

The Worker (`ReturnToDefaultBranchCommand`) deletes the remote branch (when asked) before the fetch and the local branch after the checkout. A delete that fails does not stop the return: the repository still ends on the default branch and is pulled. The failure is reported, not only logged: the response carries `remoteBranchDeleteError` and `localBranchDeleteError`, and `WorkspaceGitService.ReturnToDefaultDirectAsync` returns a `ReturnToDefaultOutcome` whose `Warning` is one sentence, for example "graymoon-api: returned to the default branch, but the remote branch 'feature/x' was not deleted (remote: Permission denied)." (`ReturnToDefaultOutcome.DescribeBranchDeleteFailure`).

Every caller passes it on as a warning of a run that succeeded:

```text
ExecuteReturnToDefaultAsync          OperationResult.Warnings + WarningSummary
ReturnToDefaultUnattendedAsync       UnattendedReturnToDefaultResult.Warnings
ReturnToDefaultUnattendedBatchAsync  UnattendedReturnToDefaultRepositoryResult.Warning, batch.Warnings
IWorkspaceBranchOperations
  .ReturnToDefaultAsync (REST)       ReturnToDefaultApiResult.warning
```

The Repositories page shows an amber warning toast (`ToastService.ShowWarning`) after a single, level or all-repositories return, after a merge that returns, and after a bulk merge whose rows all succeeded; several warnings are summed up by `ReturnToDefaultWarnings.Summarize`. When a run also has a failed repository, the failure is what is shown and the warnings go to the App log. Test anchors: `ReturnToDefaultBranchCommandTests`, `ReturnToDefaultUnattendedBatchTests`.

### UI policy

Single-repository (the yellow Return to {branch} button in the Branch dialog), level, and all-repositories flows run analysis under the page loading overlay, including the command terminal, then render the appropriate existing GrayMoon confirmation UI. When that single repository needs no confirmation, the return continues on the same overlay.

### Unattended policy

REST/post-merge flows call the same analysis first and abort safely when analysis/PR refresh is insufficient. The unattended policy deletes the remote branch only when there is an upstream, force-deletes the local branch and never closes PRs. When GitHub did not answer about the pull request, only a repository with nothing to lose returns, without force ("No answer is not 'no pull request'" in `04-runtime-communication-and-concurrency.md`). Bulk merge uses the batch form (section 6); single-repository callers keep abort-all behavior (`ReturnToDefaultUnattendedAsync`). Both results name the repositories the policy left out (on a tag, read only) in `Skipped`, as `ExecuteReturnToDefaultAsync` does; the page shows them as information when there is no error and no warning to show.

---

## 15. Projects page

Available only for .NET Dependency Workspaces (section 1).

### User sees

Discovered Workspace projects with:

```text
name
type
framework
file
```

### Implementation

```text
WorkspaceProjects page
IWorkspaceProjectListQueryService
WorkspaceProjectRepository
Worker project discovery
```

---

## 16. Packages page

Available only for .NET Dependency Workspaces (section 1).

### User sees

Package-producing projects and matched registry, plus a **Used by** count: the other workspace repositories that restore the package in the selected context. That includes repositories that get it transitively through another workspace package, because `dotnet restore` downloads it there too. The package's own repository is never counted. Before the selected context has been synced the cell is empty. After a sync, a package with no referencing repositories shows 0 in a darker badge. When several projects publish the same package id, Used by still lists those repositories on each of them. Dependencies and push order leave that package out until one publisher remains; the next sync of a referencing repository then stores the normal dependency and removes the extra list. Hovering the count lists the repositories, marking transitive ones "via <package>", with a copy button. The count is gray whether or not it opens GitHub settings. The color does not report Actions access.

A **Needs** count on the same row lists the other workspace packages that projects in this package's repository restore, including packages reached through another workspace package, because `dotnet restore` downloads those too. Other packages published by that package's repository are included as well, marked via that package. Packages that repository itself publishes are left out, and every package row from that repository shows the same list. Before the selected context has been synced the cell is empty. After a sync, a repository that restores no other workspace package shows 0 in a darker badge. Hovering the count lists the packages, marking transitive ones "via <package>", with a copy button. A package name opens that package's settings on GitHub when it is a GitHub package. The note under the list says to open a package, or click the badge to open them all. Clicking the badge opens each of those settings pages. The badge stays gray, and the color does not report Actions access.

### User can

Synchronize registry matching. When the package is on GitHub Packages, clicking the count opens the package settings page on GitHub (`/orgs/{owner}/packages/nuget/{id}/settings`; GitHub serves this route for user-owned packages too). The user adds the listed repositories there under "Manage Actions access", which `GITHUB_TOKEN` restores in GitHub Actions need for private packages. GitHub has no public API for that list, so GrayMoon neither reads nor changes it.

### Implementation

```text
WorkspacePackages page
WorkspaceProjectRepository package queries
  GetPackageDependentRepositoriesAsync / ResolvePackageDependentRepositories (Used by)
  GetPackageAccessNeedsAsync / ResolvePackageAccessNeeds (Needs)
  AmbiguousPackageReferences (consumers of a package id published by several projects; not a graph edge)
RepositoryUrlHelper.GetGitHubNuGetPackageSettingsUrl
connector/package-registry services
```

---

## 17. Dependencies page

Available only for .NET Dependency Workspaces (section 1).

### User sees

Repositories by dependency level (Levels), one repository with its neighbours (Neighbours) or the drawn graph (Graph), with a panel for the selected repository: used by, depends on, the projects and files behind each dependency, and why an indirect one exists. See `08-dependency-explorer.md`.

### Sources

```text
PackageReference
configured file tokens
generated packages
custom dependencies
```

### Implementation

```text
WorkspaceDependencies page
WorkspaceProjectRepository
dependency graph calculation
repository dependency-level projection
```

---

## 18. Custom dependencies

### User can

Add or remove manual repository dependency edges.

### UI rules

```text
implicit edges shown locked
circular choices prevented
custom edges editable
```

### Persistence

`WorkspaceRepositoryCustomDependencies`

Edited in `CustomDependenciesModal`, stored through `WorkspaceRepositoryCustomDependencyRepository`. The edges are merged with those of projects, packages and version files before the dependency levels are calculated (03, section 9).

---

## 19. Versions page

Available in every profile. The page is the component `WorkspaceVersions` at `/workspaces/{id}/versions`. It was called Files before; the old address `/workspaces/{id}/files` still opens it (`WorkspaceVersionsRouteTests`).

### User can

```text
search configured files
find/add files from repositories
view content
remove configuration
configure version patterns
update versions
```

Tokens `{@Repo:branch}` and `{@Repo:commit}` apply in every Workspace. The out-of-date check compares a `{@Repo:commit}` line with the commit GrayMoon has recorded for that repository in the current context (from the last sync, hook or operation); when none is recorded the badge counts the token and its tooltip says "not checked: No commit is recorded for Repo. Sync the repository." instead of showing the file as up to date. Update, Update and Push and Prepare Workspace read the commits those tokens name from the checkouts once at their start and store them, so a `git reset` or rebase GrayMoon never heard of cannot make them decide from an old commit; when such a commit cannot be read the operation stops before it changes anything and names the repository. Update writes the commit it reads from the checkout at that moment. A `{@Repo}` line of a repository whose version could not be calculated is shown the same way ("not checked: No version is known for Repo. Sync the repository."), and so is every line of a file that a link leads to outside of its repository ("not checked: The path leaves the repository through a link."); such a file is not read. A `{@Repo:branch}` line of a repository without a branch (pinned to a tag, or read only in a Feature) is not compared and not reported. `{@Repo}` (the GitVersion version) needs repository versioning: the dialog rejects it with "requires repository versioning (GitVersion) to be enabled for this workspace", and existing `{@Repo}` lines are skipped while versioning is off.

### Version files in graymoon.json

Version file configurations are stored in `graymoon.json` as `versionFiles`. After a configuration save and a configured file's removal the page calls `WriteVersionFilesAsync`, which replaces only `versionFiles` (entries of repositories not linked here are preserved). They come back into the database (file wins; entries of repositories not linked here are skipped) when:

```text
a Sync includes the Workspace repository in the special context (ImportVersionFilesFromDefinitionAsync)
a folder with a definition is imported with Import from disk (MergeVersionFilesIntoDatabaseAsync)
a Workspace is restored (MergeVersionFilesIntoDatabaseAsync)
the user clicks Reload from disk on the Versions page (ReloadVersionFilesFromDefinitionAsync; the only one that also removes)
```

The page compares the `graymoon.json` of the main Workspace checkout with the database (`CheckVersionFilesAsync`, also while a Feature is selected) when it opens, when the window gets the focus back (`AppActivityStateService.WindowFocused` / `BecameActive`), when the Worker comes back, and before a configuration save, a configured file's removal and Update. When they differ, a warning strip names the files that changed, are only on disk or are only in GrayMoon, with two buttons:

```text
Reload from disk         the configurations become those of the file; one the file does not list is removed, its file stays in the list
Keep GrayMoon's version  versionFiles in the file are replaced, only while the file is still the one that was compared
```

Until the user chooses, the save, the removal and Update change nothing. The Configure dialog stays open with the typed pattern and shows the same message and buttons. A missing or unreadable `graymoon.json` shows the reason without buttons and blocks the same actions. Without a Workspace repository nothing is compared; with one, these actions need the Worker.

Drift detection ignores them.

### Implementation

```text
WorkspaceVersions page
IWorkspaceFileOperations
WorkspaceFileSearchService
WorkspaceFileVersionService
WorkspaceFileRepository
WorkspaceFileVersionConfigRepository
WorkspaceManifestService (WriteVersionFilesAsync, version-file import/merge)
Worker SearchFiles / file commands
```

---

## 20. Version-file dependencies

Configured version tokens do two jobs:

1. validate/update file values;
2. create dependency relationships between repositories.

Mismatch state contributes to repository dependency badges.

---

## 21. Git Changes page

### Navigation

`/workspaces/{WorkspaceId}/changes`

### User can

```text
view all changed repositories/files
filter
expand/collapse tree
multi-select
view diff
navigate previous/next diff
stage
unstage
discard
show the map of the commits and uncommitted files, and the files of a commit (09-branch-activity.md)
commit with the adaptive Commit button (Commit Staged / Commit All)
generate a commit message with an AI provider (section 34)
optionally Push committed / Generate commit message on commit (Commit menu, "On Commit")
copy path
resize splitter
use Ctrl/Cmd+Enter commit shortcut
```

### The view and what is kept

The page is one view: the files at the left, the map or an open file at the right, and the timeline below both (`09-branch-activity.md`, "The page"). The commit box and the Stage and Undo actions are there while the timeline is at Now; at a commit the files are read only. The icon of a file opens it at the right, and the icon of the open file leads to its place on the map; folders and repositories have no icon. The stop of the timeline, the open file, the selected file and the search text are there again after going to another page or context and back, and after a reload all but the search text. The left side has one width, which it shares with the tree of Documents.

The commit box is the first line of the side at Now: message, Commit button, and AI segments are one line while the message is empty or has one line, and the buttons go below the box when it needs more. In the tree the letter of a file and the number of files stand at the end of the row. The copy button, Stage, Unstage and Undo take that place when the pointer is in the right part of the row or rests on the row for a second, and when Tab reaches them; else the letter stays. While an action runs a still hourglass is there.

While there is a text in the search, Stage, Unstage, Undo and Copy of a section, a repository or a folder take only the files that the search found there, also those in closed folders and those further down in the list. The tooltip says how many: "Stage 4 found files", "Undo 1 found file", "Copy 4 found paths". The files are those of the click: another text, also while Undo asks, does not change them. While the search is not complete, also while it is read again after the files changed, these buttons are off ("Stage: the search is not complete"). Stage and Unstage leave out a file that is gone meanwhile and take the others; when none is left, Stage says "Nothing was staged: the files have changed meanwhile." A found repository name finds all files of the repository. Stage and Undo leave an untracked folder that Git does not list file by file out, and the tooltip says it ("Stage 4 found files, 1 untracked folder is left out"). Commit takes what it always takes: a line below the Commit button says how many files of that commit the search hides ("8 files are hidden by the search").

### Commit control

There is one primary Commit button: **Commit Staged** (yellow with black text) when any repository has staged content, otherwise **Commit All** (blue) (`WorkspaceCommitModeHelper.ResolveOfferedMode`). Files staged outside GrayMoon (`git rm`, an IDE, an agent) count too. The keyed alternatives carry the captured mode, so a watcher refresh that flips the label mid-click cannot commit the wrong set. The button is joined to an AI provider segment and a chevron menu (`[Commit Staged|All][provider][chevron]`). The menu's **On Commit** header holds **Generate commit message** and **Push committed**, both remembered per Workspace across a reload (F5 or Ctrl+F5) until the App restarts. **Generate commit message** starts ticked until you change it; **Push committed** starts unticked. Only providers the Worker can run are listed above that header; when none are available the divider above it is omitted. Ctrl/Cmd+Enter targets only the primary commit element, never the AI segment or the chevron. While the message is empty or fits into one line of the whole width of the side, the control is attached to the right edge of the box, at every width; a text that is longer than the place beside it moves with the caret. With a line break, or a text that needs a second line, the control is on its own row below, with its right edge at the same place (`placeCommitControl` in `git-changes-splitter.js`).

The click fixes the mode, the message source and what the default-branch dialog confirmed. The repositories are decided when the commit job starts, after the dialog and after the AI wrote the message: the job re-reads the context's persisted Changes state and `WorkspaceCommitTargetPlanner` plans the run. A repository that got changes after the click is committed too and the terminal names it (and says the AI message does not describe it); a repository of the click whose counts are now zero is still sent and comes back as skipped ("no changes to commit"); a repository now on its default branch that the user did not confirm is not committed and is reported as skipped with that reason; a repository that left the context is reported as skipped. When the re-read fails, the repositories of the click are committed and the terminal says so. Test anchor: `WorkspaceCommitTargetPlannerTests`.

Commit All stages with `git add --all` and then checks that the working tree has nothing left unstaged. If files are still settling it tries again, twice, pausing 250 ms and then 750 ms. A submodule whose own files are modified or untracked cannot be staged from the parent, so that case fails at once and the message names the submodule; a submodule that only points at a new commit is staged with the rest.

For Git `add` is the word that a conflict is solved, also when the markers are still in the file. GrayMoon takes only one thing for that word: staging that one file by itself (`GitConflictGuard`, asked in the Worker under the lock of the repository, before the git command). A commit in a repository that has a file in conflict is refused in both modes, and so is the commit of a version update: "src/a.cs: This file has a conflict. Nothing was committed. Solve the conflict, then stage this file by itself." Stage of everything, of a folder or of several chosen files is refused when one of them is in conflict, and nothing is staged; so is the one file that a search found in a folder, when the button of the folder is used. Unstage is refused for a file in conflict, also by itself: Git would make a plain change of it, and the next commit would take its markers. Undo of a repository, a folder or chosen files is refused when one of them is in conflict, the message names it, and nothing is undone. The other files can still be staged, unstaged and undone. Undo Push Commits with "Keep changes" is refused for the same reason while a file is in conflict ("Nothing was undone."); without it the undo discards the conflict with all other changes and is allowed. Git itself refuses to check out another branch, tag or commit. This is the same in a merge, a rebase, a cherry-pick and after a `stash pop`; the error code is `FilesInConflict`. GrayMoon does not look for markers in the text: a file that a person staged by itself is committed as it is.

Commit, Stage All, Unstage All and the multi-selection Stage/Unstage fan out over the repositories in parallel (bounded by `MaxParallelRepositoryOperations`) and are not atomic. Every repository records exactly one result (`RepositoryOutcomes`): committed or staged, skipped (nothing to commit), or failed with a reason. A repository that records nothing is reported as failed, never dropped. The toast, the job terminal and one `Workspace commit finished` log line carry the same per-repository summary. The commit message is cleared only when no repository failed; if any failed it stays in the box and in memory. `WorkspaceGitChangesOperations` reads what it needs through a short-lived `AppDbContext` per call, because the page calls it in parallel on one scoped instance and a single EF Core context allows only one operation at a time.

### Directory rows

`git status --untracked-files=all` reports a nested, non-ignored Git repository as one untracked entry ending in `/`. `GitChangesTreeBuilder` decides the node kind from the entry itself (`IsDirectoryPath`), never from whether the node has children. Such an entry renders as a directory row (`IsDirectoryEntry`): a folder name with the "untracked folder" hint, no icon, no status letter, no diff, no Stage or Undo; its copy button still copies the path. When a parent folder has the same name, the folder row wins. Staging a parent folder still stages a nested repository inside it, as git does; with a text in the search it is left out.

### Diff states

The UI handles cases such as:

```text
normal text
new/deleted/renamed
binary
large file
unavailable/unsupported diff
```

`.md`, `.markdown`, `.mdown`, `.mkdn`, `.mkd`, `.mdwn`, `.mkdown`, `.mdtxt`, `.mdtext`, `.markdn`, and `.mdc` (Cursor project rules) open on Preview, with Source still available as the Monaco diff. Other extensions stay on the Monaco diff only.

Preview images are embedded by the App as data URIs (`MarkdownImageEmbedder`), because the page has no access to the repository files and no GitHub session. Repository-relative images are read through the Worker; remote `http(s)` images are downloaded by the App from any host. Arbitrary hosts are a deliberate choice (README badges and screenshots live on CDNs), bounded instead by size and count: at most 24 images per document, 2 MB per remote image, 256 KB per SVG, and an SVG with script or event handlers is not embedded. The `src` is read out of rendered HTML, so it is HTML-decoded for the request or the Worker path (`a.svg?x=1&amp;y=2` is requested as `?x=1&y=2`) and matched in its escaped form only when the output is rewritten. A remote image that could not be embedded becomes a small text chip with its `alt` text. The one remote image that is not downloaded as it is: the Actions workflow badge of a private repository (`https://github.com/{owner}/{repo}/actions/workflows/{file}/badge.svg`). github.com serves it to a browser session only and answers 404 to a token, so when its download fails and the document's repository has a GitHub connector, the App reads the workflow name and the conclusion of the latest completed run on the badge's branch (the default branch when the URL has no `branch`; `event` is honoured) from `api.github.com` and draws the badge itself (`GitHubWorkflowBadge`: name, then passing, failing or no status). The token is sent only for a URL whose host is exactly `github.com`, and only to `api.github.com`; a badge the token cannot read keeps the text chip.

### Implementation

```text
WorkspaceGitChanges.razor + partials (WorkspaceGitChanges.Ai.cs for generation)
GitChangesTree / GitChangesTreeBuilder
WorkspaceCommitModeHelper
ChangesPageState, Components/Changes (panel, viewer, buttons), Components/BranchActivity
IWorkspaceGitChangesOperations
GitChangesWorkerClient
WorkspaceGitChangesWriteQueue
GitChangesSnapshotPushHandler
Worker Git Changes commands
Monaco integration
```

A file that a link (symbolic link or junction) leads to outside of its repository stays in the list, because the list is Git's, but GrayMoon does not open it: in place of the difference stands "The path leaves the repository through a link." The file view says the same, a picture in a markdown preview is not shown, and the texts for an AI provider name the file without its content. A link to a place inside the same repository works like any file; one from the Workspace repository into another repository in its folder leaves it. The Documents page shows the whole Workspace folder: it does not list what is in a linked folder, but opens such a document by its path or from a link in another document when it is inside the Workspace folder. A file that is itself a link and is not staged shows the path it leads to as its text on the map of the branch, as Git stores it.

Undo of a file, a selection, a folder, a repository or everything asks first and takes only the files that the page had when it asked. A file that an editor or an agent writes between the question and the click stays and is in the list afterwards, also when a file of the question is a folder by then. When the files cannot be read, nothing is asked ("Could not read the files to undo."). A file that is gone meanwhile stops nothing, and what is staged stays staged. When none of them is a change any more: "Nothing was undone: the files have changed meanwhile." To bring a committed file back Git deletes what is in its place: a folder with all that is in it, or a file where its folder was. When that holds a file that the question did not name, also an ignored one, the undo is refused on every system before anything changes: "src/a.txt/inner.txt: This is in the place of src/a.txt, and Git would delete it. Nothing was discarded. Move it away and try again." An empty folder is no reason.

Git for Windows takes a junction for a plain folder. Discard, stage, and a commit that stages files therefore refuse before anything changes when a file is behind a junction that leaves the repository, also when it is one of many: "src/link/x.txt: The path leaves the repository through a link. Nothing was staged. Remove the link, or add it to .gitignore if its folder was never committed." The files that are not behind it can still be staged, discarded or committed by themselves. Discard of everything removes a junction that Git does not track, as a link, and the files it leads to stay; when one cannot be removed, the message names it and those that are gone already. It restores only the files that Git lists as changed. An undo in several repositories names the one that refused. When a link to a folder is in the place of a committed file, or in a folder there, discard refuses wherever the link leads, because Git would delete that folder with all that is in it. During a conflict the discard of everything is refused before anything changes. When it fails later, the message says which links and new files are deleted already. Undo Push Commits without "Keep changes" is refused in the same cases, also when Changes shows nothing for the folder, before the branch moves: "lib/x.txt: The path leaves the repository through a link. Nothing was undone. Remove the link and try again, or undo with "Keep changes"." The message has the name of the repository, and the other repositories are undone. With "Keep changes" no file is touched and a link refuses nothing. On Linux Git has a link as one entry and nothing is refused. Pull, merge, switching a branch and adding a repository to a folder that has files are Git's own and can still write behind such a junction (`06-developer-extension-guide.md`, "Links inside a repository").

### Monaco diff viewer

Monaco is vendored under `src/GrayMoon.App/wwwroot/monaco/`. `App.razor` loads only its AMD loader (`monaco/vs/loader.js`); the editor itself is loaded by the first diff viewer. `GitDiffViewer.razor` with `GitDiffViewer.razor.js` holds one editor per component instance through its own JavaScript module (`IJSObjectReference`), so each editor is created, updated and disposed on its own; `MarkdownDiffViewer` and the Documents page use the same module pattern, the rest of the App uses global `window.*` scripts. `MonacoLanguageMapper` (Common, called by the Worker's diff) maps a file name to Monaco's language id.

**Its CSS and enhanced navigation.** Monaco adds its own `<link>` and `<style>` tags to `<head>` at run time (`editor.main.css`, theme colors, token colors of each language). No server response contains them, and Blazor's enhanced navigation makes `<head>` equal to the server's markup on every navigation, so it deletes them. `data-permanent` does not help: it only stops two different nodes from being matched, and these nodes have no counterpart at all. Without the CSS the syntax colors are gone, scrolling and layout break, and Monaco's hidden `textarea.inputarea` shows as a small resizable box. Monaco does not add the CSS again, because `ensureMonacoLoaded()` loads it only once.

The fix is in `GitDiffViewer.razor.js`:

- `trackHeadInjections` records, with a `MutationObserver`, every node in `<head>` that carries Monaco's signature (not those of other libraries);
- `restoreHeadInjectionsIfMissing` appends the recorded nodes that are no longer connected; `init()` calls it on every mount;
- `ensureEnhancedLoadListenerAttached` also calls it on Blazor's `enhancedload` event, once for the module and not per editor. This covers a click on the link of the page that is already open: that is an enhanced navigation too and removes the CSS, but the component is not created again, so `init()` does not run.

### Inventory and tree (current behavior)

Opening `/workspaces/{id}/changes` reads SQLite only (`IWorkspaceGitChangesReadService`) - never `GetGitChangeStatus` for the initial paint. Small inventories hydrate fully and open expanded; larger ones (above `FullHydrationMaxEntries`) open summary-first with repositories collapsed and load folder children on expand via `GetEntryPageAsync`. `GitChangesTree.razor` uses `Virtualize`. When something new is stored the page patches the affected repositories only, and does nothing when their content digest and error are unchanged. The filter runs in-circuit in Full mode and as a paged server-side search in Summary mode ("N matches", more pages load on scroll). The header shows the added and deleted lines only when they are known for each repository with unstaged files, and until then "counting lines" or "lines not read" with the reason in the tooltip. End-to-end detail: `07-git-changes-projection-and-tree.md`.

---

### While GrayMoon creates or removes a Feature's folders

While the shown Feature is being created, repaired, removed or rolled back, Git Changes and Documents show the note "GrayMoon is creating or removing these folders; status appears when it is done". It appears and disappears without a reload. Git Changes does not say "No changes" then, but the Commits button at that place stays when the Feature has commits to show. Its Refresh button does nothing, and the stored state stays on the page. Documents' Refresh still refreshes the list of documents. Git status is read once when the work ends. The note is never shown for the Workspace context.

---

## 21A. Documents page

`WorkspaceDocuments` (`/workspaces/{id}/documents`, always available, between Changes and Projects in the navigation) lists every markdown file under the selected context root and renders one of them. It lists files whether Git tracks, ignores or has never seen them, in every repository and outside every repository.

### User sees

- A full-width grid with a header row as high as the bar of the tree next to it (one rule in `documents.css` gives the grid header, the tree's bar and the document's bar their height): Name, Location (the folder, relative to the context root; the root itself shows the Workspace or Feature name; left aligned, and a path too long for the column loses its start behind an ellipsis so the folder that holds the file stays visible, with the full path in the tooltip), Last modified. Newest first by default; every column sorts. Rows are virtualized. The Git status letters of a row sit at the right edge of its Name cell.
- The shared filter box. A plain term matches the file name, `path:value` matches the folder. Terms combine as in every grid (`and`, `or`, parentheses). An unknown field such as `status:x` matches nothing. Matches are highlighted in the Name column. The sort order does not change with the query. A click on a folder of the tree, while the list is shown, writes the search (see the tree below).
- **Status toggles** inside the filter box at its right end: one for each status letter the documents carry (M, A, D, and R, C, T, U when there are such documents; none when nothing is changed), in the letter's Changes color, gray when on, with the number of documents in the tooltip. Each is switched on its own; the list keeps the documents that carry a letter that is on, and all documents when none is. A letter that is on stays in the box while no document carries it, so it can be switched off (`DocumentStatusFilter`). Then **Next document** and **Previous document** (down and up chevrons, as on Changes), **Back**, **Forward** and **Refresh**. While a refresh runs, Refresh is disabled and the top right corner of the header says what runs; otherwise that corner shows when the folder was last scanned, or that the list is behind (see "When the folder is scanned").
- The status letters are the letters, texts and colors of the Changes tree (`GitChangeStatusPresentation`, shared by both). A path that is staged and changed is one row with both letters. A clean file shows nothing. A file under no configured repository, or in a repository without a stored Git status, shows a gray `?` (unknown, not clean).
- A changed markdown file that the catalog does not hold (a deletion, or a file created after the last scan) is a row built from the Git projection, with no time.

### Reading view

Choosing a row replaces the grid by the reading view (the grid is hidden, not removed, so its scroll position is there on return):

- the rendered document (`MarkdownDiffViewer`, the viewer of the Changes preview: same sanitizing, link policy, diagrams, zoom). A document opened from the list, the tree, a link or previous / next starts at its beginning, or at the heading a link names. Back and Forward return to where that document was left. The same document again (another mode, Working tree / Staged) keeps its place. The viewer does this in the browser: the page names the document when it sets the content (`SetHtmlAsync` `positionKey`, the path) and asks for the stored place only for Back and Forward (`restorePosition`); the script follows the scroll position as it changes, because the pane is hidden when the list returns and a hidden element reports 0, and keeps the place of the last 200 documents until the session ends. The Changes preview names no document and is not affected;
- the open document **follows the disk** by itself; see "When the open document changes on disk";
- a breadcrumb of the path below the context root, the status letters and the reading time. Every part of the breadcrumb is a button (`DocumentCrumb`): a folder shows that folder in the tree (the tree is shown when it was hidden, opened down to the folder, the folder is opened and put at the top of the panel), and the last part, the document, shows the document in the tree. A tree filter that hides the place gives way, as for the target button. The target button (crosshair) in the tree's bar puts the open document at the top of the panel, as far as the tree can scroll (near the end of the list the row stays lower but visible); opening a document only keeps its row in view, so the tree does not jump while documents are read one after another. The open document does not change. The tree is scrolled by the position of the line (`DocumentTree.IndexOfFolder` / `IndexOfDocument` and the fixed row height), not by looking the row up, because the rows are virtualized and the line may not be rendered;
- for a changed document the Changes / After / Before modes of the Changes preview, with a Working tree / Staged switch when the path has both, and previous / next change;
- next / previous document of the list as it is filtered and sorted: the chevron buttons after the filter box in the page header (Alt+Down, Alt+Up). They are enabled while a document of the list is open; the tooltip gives its place ("4 of 8");
- an **Outline** of the document's headings (it marks the heading the reader is at and follows the document as it scrolls; the page script does this in the browser, with no round trip; its width is changed by dragging its left edge and is stored in the browser; on by default; the choice is stored in the browser under `graymoon.documents.view`, apart from the Changes preview's own preference) and an optional folder **tree** in a column of its own, with a bar as high as the document's. As in the trees of Changes, folder names are dimmer than file names, folders and repositories have no icon, and files keep theirs. The column is resized by dragging its right edge, with the splitter of the Changes page (`git-changes-splitter.js`: the width of the left side of Changes, the map and the review, never below 20rem and at most 70 percent, so a drag in one is seen in all; stored in the browser per Workspace). The tree and the outline scroll with thin scrollbars. The bar holds a filter for the tree only (a plain term matches anywhere in the path, `path:` the folder; the list does not see it), a funnel toggle (on: the tree shows the documents of the list, so the list's query and status toggles apply; off: every document, to reach a neighbour of the open document; stored with the view preference), a button that shows the open document in the tree (a filter that hides it gives way) and collapse all. A narrowed tree of up to 200 documents opens down to its matches, and closes those folders again when the filter goes. The line below the tree counts what it shows. While the list is shown, a click on a folder opens or closes it and also makes it the search of the list: `path:docs/architecture` in front of the phrase that was there (`DocumentSearchMatcher.InFolder`), so it works with an empty search too. The folder of an earlier click and the `path:` terms of a plain phrase are replaced; a phrase with `or` or parentheses is kept whole as `path:folder and (phrase)`. The filter grammar has no quoting, so a folder with a space or a parenthesis becomes several `path:` terms that all have to match (`My Docs/x` is `path:My path:Docs/x`). `path:` matches with `/` and `\` alike. While the search is the one the click produced, the tree follows the phrase without the folder (`TreeListQuery`), so the other folders stay in the tree and can be clicked next; editing the search ends that. While a document is read, a folder click only opens and closes;
- the list button (Esc) returns to the grid with the focus on the row that was read. Typing in the filter box does the same without moving the focus: a search is a request for the list. **Enter** in the filter box, with a search or a status toggle active, opens the first document of the list (the list is filtered once more first, so it is the list of the text in the box). The button that shows and hides the tree is the first one of the document's bar, next to the tree column, before the list button. The tree is not tied to an open document: the header row of the grid has the same button (same icon) before the Name label, over the file icons (`HeadStart` of `DocumentsGrid`), and the tree column then sits to the left of the grid, so a document is found by its folder without opening another one first. Choosing a document in the tree opens it; the tree stays as it was shown or hidden when the reader opens and when it returns to the list. In the markup the tree column is the left side of the splitter and the grid and the document pane (`documents-reader__pane`) share its right side; the page element carries `documents-page--reading` while a document is open, which is what the page script asks.
- The expand button at the right end of the document's bar (the icons of the full page of Changes) hides the page header, so the document has the whole height of the page; the button again, or Esc, brings the header back, and a second Esc returns to the list. The choice lasts while the page is open and applies only while a document is read. Alt+Left / Right / Up / Down still work while the header is hidden.
- Leaving the page and coming back in the same browser tab shows what was there: the search, the status toggles, and the document that was open when it still exists in that Workspace or Feature (`WorkspaceDocumentsViewMemory`, circuit-scoped, one view per Workspace; nothing is stored in the browser or the database). When a document was open, the page shows the document's pane as loading until that document is on screen again, not the list. The trail of Back and Forward starts again with that document.
- **Back** and **Forward** in the page header (Alt+Left, Alt+Right) move along the documents read in this session, however each was opened (list, tree, link, previous / next), as in a browser: a new choice after Back drops what was ahead. From the list, Back returns to the document that was being read. A document that is gone is reported and skipped. The trail (`DocumentTrail`) holds 100 documents and ends with the session. While the document has the whole page the header is hidden, so the document's bar shows the same four buttons (next / previous document, Back, Forward) in front of the zoom buttons, divided from them. Both places render one fragment (`NavigationButtons` in `WorkspaceDocuments.razor`), so tooltips and the enabled state are the same.

A link to another markdown file opens it in place. The boundary is the owning repository (as on Changes), or the context root for a document under no repository; a link into another repository is refused with a message. A link that cannot be opened leaves the document and the trail as they are. There is no source view and no stage, commit, discard or edit control here; those stay on Changes.

Keyboard: `/` focuses the filter box, Enter in the box moves to the first row, Up / Down move between rows, Enter opens.

### When the folder is scanned

The list comes from a catalog the Worker keeps per context root; opening the page does not walk the disk.

The list is **behind** when a repository of the context has a stored Git status (`WorkerScannedAt`, the newest one is `DocumentGitOverlay.NewestStatusUtcTicks`) newer than the start of the last document scan (`last_full_scan_utc_ticks`). Both times come from the Worker. The signal is the existing Git watchers' `ContextGitChangesUpdated`; Documents has no watcher of its own. A list that is behind is scanned by itself. `DocumentRefreshScheduler` holds the rules.

| Situation | Behavior |
|---|---|
| Page opens, catalog exists | The catalog is shown at once. It is scanned only when it is behind. |
| The list falls behind | One scan after a fixed 3 seconds (later changes do not extend it), and not sooner after the end of the previous scan than the larger of 15 seconds and 10 times the duration of that scan. No toast, no Git status refresh. A change during a scan leads to one more. |
| The browser tab is hidden or Desktop is minimized | No automatic scan. One when it is shown again, if the list is behind. |
| Page opens, no catalog yet | One scan with a loading state. |
| A complete, valid query matches nothing and no scan of this session saw the whole folder | One scan, once per session. Then the query in the box is applied again. |
| Refresh | Always scans, after one Git status refresh of the context (not beside it, or that status would start the next scan). Query, sort, status toggles and scroll position stay. |
| A document is opened | The Worker reads the file and stores its current time; a file that is gone loses its row and the message says so. |
| A scan fails, is cancelled, cannot read some folders or finds more than 200,000 documents | The list stays as it was and the reason is shown above it. Refresh is the retry. After a failed scan no scan starts by itself until one succeeds. |

The top right corner of the header says `Scanned 2 minutes ago`, `Changes found, refreshing soon` (behind, a scan is planned), `Scanning for documents...` or `May be out of date` (behind, automatic scans stopped; the tooltip has the reason). It never says that the list is up to date: a file in no repository of the Workspace gives no signal, and is updated by whichever scan runs next. Any change in a repository counts, also of a source file, because the signal names no file. The periodic Git audit stores a new status every few minutes, so an idle open page scans about that often.

A session is one activation of the page for one context, and a planned scan ends with it. A status toggle never starts a scan.

### When the open document changes on disk

The page reads the open document again after a Git signal of the repository that owns it (after the rows were rebuilt), when its status changes, and, for a document in no repository, when a scan finds a newer time. `DocumentReloadPacer` allows one read every 2 seconds, one at a time, and none in a hidden tab. It does not wait for the scan. The same content does nothing.

New content goes through `MarkdownDiffViewer.UpdateHtmlAsync` (`updateHtml` in the script), not `SetHtmlAsync`: no loading panel, no scrolling to the change, no toast. The script compares the new HTML block by block (paragraph, heading, list, table, code, diagram) with the HTML the shown blocks had before diagrams and colors were added. Unchanged blocks keep their elements. Changed blocks are drawn in an invisible copy of the pane and swapped in one step, the first unchanged block on screen stays at its height, and the new blocks fade in for 1.5 seconds (not with reduced motion). The outline, the reading time and the mode buttons follow.

| Situation | Behavior |
|---|---|
| A clean document is edited while it is read | It stays the plain document; Changes / After / Before appear. The mode on screen is kept until the user chooses another one or opens another document. |
| The file is committed while Changes is shown | The plain document is shown. |
| Text is selected in a block that changed (with Find open: anywhere) | The update waits until nothing is selected, then the page reads the document again. |
| Find is open | The matches are found again and the current one stays current. |
| A diagram is open in the large view | It stays open. |
| A changed diagram cannot be drawn | The last good one stays until the next version can. |
| The file was deleted or cannot be read, twice in a row (many editors replace the file when they save) | The text stays under a notice that says so. The notice goes when the file can be read again. |
| Another document or mode is chosen during a reload | The reload is dropped and done again for what is open then. |

### Implementation areas

- Page: `Components/Pages/WorkspaceDocuments.razor`, `.razor.cs` (catalog, grid, session rules), `.Reading.cs` (reading view), `.razor.js` (keyboard, focus, stored preference); components in `Components/Documents/`; styles in `wwwroot/css/documents.css`.
- Facade: `IWorkspaceDocumentsOperations` (`GrayMoon.Application/Documents`), implemented by `WorkspaceDocumentsOperations`. The page calls nothing else for data.
- In-memory model: `Services/Documents` (`DocumentCatalogMerger`, `DocumentRowQuery`, `DocumentTree`, `DocumentOutline`, `DocumentTrail`) and `DocumentSearchMatcher`.
- Refresh by itself: `DocumentRefreshScheduler` (the list) and `DocumentReloadPacer` (the open document), both in `Services/Documents`, owned by the page and driven by `TimeProvider`. `MarkdownViewerUpdateTests` runs `updateHtml` on a small stand-in for the DOM.
- Worker: `Services/Documents` and the three commands in `Commands/DocumentCatalogCommands.cs`; see "Documents catalog" in `04-runtime-communication-and-concurrency.md`.

---

## 22. Git Changes watcher behavior

Opening relevant Workspace pages activates watcher leases.

File edits from IDEs trigger Worker-side filesystem events.

Events are debounced and result in new snapshots.

Watchers eventually expire after inactivity.

Explicit refresh requests a real status rescan.

---

## 22A. Forked repositories

A repository that is a fork shows a teal **Fork** badge in Workspace Repositories (clickable, opens the original repository), Repositories and the repository modal. Pull request lookup for a fork checks the fork (`head=forkOwner:branch`) and the upstream repository. One found PR shows one badge, as for any repository; PRs in both show two badges, the second labelled with the upstream repository. A PR that exists only upstream is link-only: GrayMoon does not merge, close, edit or review it, and it is not an "open PR" for merge actions, but it counts as an existing PR (Create PR is not offered) and an open upstream PR blocks "all Feature PRs completed". Create PR always creates the PR inside the fork.

## 23. Pull request column

### States

Repository grid can display:

```text
none
create
open PR number
merged
closed/other state
mergeability/check-related styling
```

An open pull request whose branch is the repository default branch (the row is checked out on the default branch) is gray instead of a mergeability color, and its title says "on the default branch" (`PullRequestChip.GetOpenPrClass`, `.pr-badge-default-branch`). It still opens and merges the same way. A merged or closed pull request on the default branch is gray too, with the same class, instead of purple or red (`GetMergedPrClass`, `GetClosedPrClass`); the words "merged" and "closed" stay and the title ends with "on the default branch". A pull request that lives in the upstream repository of a fork keeps its color in every state.

### Persistence

`WorkspaceRepositoryPullRequests` (special Workspace) and `WorkspaceRepositoryContextPullRequests` (per context).

### Refresh

Driven by branch/current state and GitHub API refresh. PR state is looked up by head branch name, so a PR created or merged from any machine or tool is found.

---

## 24. Create Pull Requests

### User can

Create PRs for:

```text
single repository
dependency level
Workspace set
Feature
```

### Dialog

`NewPullRequestModal` uses one layout for one or many repositories: tabs **Details** (title, description, **Draft pull request**), **Branch** (one row per repository: head branch and target picker, plus a **Refresh** link) and **Review** (optional reviewers with a filter), with **Create** and **Push & Create**. Each row of a target menu has **Apply all**, which sets that branch on every repository whose candidates include it and whose head is not that branch; the others keep their target. The open menu is a top-layer popover placed on the target cell (`newPullRequestModal.placeOpenTargetMenu`), so the repository list keeps its own scroll and the dialog does not grow to fit the menu. The AI provider selector sits at the right of the tab bar (section 34) and writes one title and one Markdown description shared by every PR in the dialog.

### Loading behavior

```text
first paint      one bulk read, IWorkspaceBranchOperations.GetBranchesForRepositoriesAsync: one fresh DbContext,
                 a fixed number of queries whatever the repository count; no Worker, no remote, no persistence,
                 no WorkspaceSynced (guarded by an N+1 test)
default target   NewPullRequestTargetBranch.Resolve -> PullRequestBaseResolver.Choose (shared with gm_pull_request_create):
                 the parent branch the head was created from (Feature row, or the Workspace branch baseline,
                 without origin/) when it is on the remote; when it is not (never pushed) nothing is preselected,
                 never the default branch instead, and the row shows "Push {parent} first" (the user may still
                 pick a target); with no recorded parent the default branch, else another remote branch;
                 never the head branch
background       repositories with no persisted remote branches are refreshed in the background
Refresh link     fetches every target's branches (RefreshBranches, one WorkspaceSynced per repository)
                 and keeps selections that are still valid
Apply all        NewPullRequestTargetBranch.BaseToApply: the clicked branch, in that repository's own
                 spelling, when it is a candidate and not the head; otherwise the row is left unchanged
reviewers        loaded only when the Review tab is first opened; PullRequestService.GetReviewerCandidatesAsync
                 asks each distinct GitHub repository once and caches for 5 minutes (failures not cached)
```

---

## 25. Merge Pull Requests

### User sees

```text
checks
reviews
mergeability
conflicts
local working state
unpushed/incoming state
changed files
merge method
```

### User can

```text
merge
close PR
optionally Return to Default (hidden in a Feature)
navigate to repository Actions
bulk merge through Merge PRs... (section 6)
```

PR check runs in the merge dialog come from source control, independent of the Workspace CI setting. A job that runs for the push and for the pull request counts as two checks; a re-run replaces the run it repeats, and when a workflow ran again for the same event and branch on the same commit (for example after the pull request was closed and reopened) only its newest run counts. When GitHub does not answer, the dialog says "Checks status unknown".

---

## 26. Actions page

Available only when the Workspace has a CI provider (GitHub Actions), independent of the Workspace type (section 1).

### User can

```text
search repository/workflow
filter status
refresh
start workflow
rerun
rerun failed
abort/cancel
bulk run/re-run
run/re-run one dependency level or the Workspace repository
open logs
```

Each repository row shows the runs of one branch, its CI branch (`UnpublishedBranchRules.CiBranch`, resolved per row from the snapshot of the viewed context by `WorkspaceActions.ResolveCiBranch`). It is the checked-out branch, except while that branch has no upstream and no commits (the gray cloud badge): GitHub has never run anything on it, so the row shows, refreshes, re-runs and starts the workflows of the recorded parent branch (the Feature row or the branch baseline, without `origin/`), and the Branch column shows that parent with an arrow icon and a tooltip naming both branches. A branch with no recorded parent stays on its own branch. Once the branch has a commit or an upstream the row switches to it on the next sync.

A row is one workflow. One commit can get a run per trigger (a push and a pull request), so of the newest commit's latest run per trigger the row shows the one with the worst state (`CiStates.Combine`, the rule `gm_ci` uses), and among equals the newest. A failed run is therefore not hidden behind a passed one of the same commit, and Re-run and Logs act on the run shown.

In a .NET Dependency Workspace the grid is grouped like the Repositories grid: the Workspace repository first (when it has a connector), then `Level N` from the highest level down, then `No dependencies`. A Feature uses its own levels. Inside a group the order is unchanged (errors, failed, aborted, running, success, then name), so a running workflow moves to the top of its own level and never leaves it; each header appears once. A group whose rows are all hidden by the status chips or the search is not rendered, header included. A Basic Workspace keeps the flat list with no headers.

Each group header shows, right after its title, how many workflows of the group failed or are running (there is no dependency-graph link here), and ends with "N repositories" (all repositories of the group, hidden or not). Hovering it opens a menu:

- **Run** starts every workflow of the group that supports `workflow_dispatch` and is not already running, on the CI branch of each repository (above). It is disabled when there is none.
- **Re-run** is listed only when the group has failed workflows, and re-runs each of them.
- **Abort** cancels every running workflow of the group on GitHub. It is disabled when nothing in the group is running. Read only and tag-pinned repositories are included, as with Abort on a single row; the overlay then waits until the runs stop showing as running.

All three ignore the status chips and the search and respect the AI toggle. Run and Re-run leave out read only and tag-pinned repositories (`RepositoryOperationPolicy`, bulk scope). All workflows of the group start at once; GrayMoon does not wait for one level before the next. The menu is disabled during a refresh or another bulk action. "Re-run Failed Jobs Only" and "Run again" stay on the page header button and act on the whole grid.

Every bulk action (page header or group menu) has two phases under the loading overlay. First the workflows are started ("Starting 3 of 8"). Then the overlay waits for GitHub to list the runs ("Waiting for actions to start...", or "Waiting for actions to stop..." after Abort, then "Waiting for 3 of 8" once 3 of the 8 are listed), refreshing only the started repositories, for up to about 30 seconds, so the grid shows them running and the live monitoring is on when the overlay closes. Abort ends only this wait: nothing that was started is cancelled, and GrayMoon keeps looking for the missing runs out of sight. The action ends with one toast, for example "Started 7 of 8 workflows in Level 2. Failed: Api.", with "GitHub does not show N of them yet." added when the wait ran out. A workflow that could not be started shows `error` with GitHub's message on its repository row; the others still start.

Each workflow row shows the newest run of that workflow on the branch: the one created last (`created_at`, then the run id), the order GitHub's own runs list uses (`GitHubWorkflowRunRecency.NewestFirst`). It is never chosen by `updated_at`, because GitHub rewrites `updated_at` on runs that are months old. The branch's runs come from two GitHub lists merged by run id (`GitHubService.GetWorkflowRunsForBranchAsync`): the repository's latest 100 runs of every branch, which has a new run at once, and the `?branch=` filtered list, which has older runs of a quiet branch but gets a new run only minutes after it was created (in one case over 15 minutes). Without the first list, a run going on would not show as running. Last Run shows when that run ended, or last updated while it is still running ("2 min ago", or the date and time after a week), and the wall-clock length of the run in a smaller gray font aligned to the right of the cell (for example "4m 12s"). When the column is too narrow for both, the relative time ellipsizes and the length stays visible. GitHub's run list has no duration field and no end time, and its `updated_at` is not one (GitHub rewrites it months later). For a finished run the length is `run_duration_ms` of GitHub's run timing (`GitHubService.GetWorkflowRunDurationAsync`), read once per run attempt and cached for 12 hours, and the end is `run_started_at` plus that length. When GitHub reports no length, the cell is empty. While a run is still going, the length is now minus `run_started_at` and the time is `updated_at`. A run that has not started yet shows only the relative time. Billable runner time is not requested.



### Status categories

```text
error
failed
running
aborted
success
none
```

The success chip starts on. When the page loads, or a refresh updates the grid, and any workflow is running, success turns off so those rows are hidden. Clicking the chip shows them again for as long as something is running; when nothing is running, success turns back on, and the next run hides it again. A refresh that is still in progress does not turn success back on until it finishes. Turning the chip off while nothing is running leaves success hidden until the next click. The other chips stay as the user set them.

### Polling

Adaptive by page/browser activity.

Repository hook sync can trigger targeted refresh.

### Logs of a run

"Open logs" (`GhaLogsModal`) reads the logs when the dialog opens and does not poll: one `GetWorkflowRunJobsAsync` call for the jobs, then one `GetJobLogsAsync` call per job for its full text, in parallel up to `MaxParallelOperations`. The first job shows as soon as its log arrives; the others follow in job order. Reopening the dialog drops a load that is still running.

---

## 27. Pending action notifications

GrayMoon derives Workspace notifications from state such as:

```text
unmatched dependencies
out-of-date version files
outgoing commits
new branch without upstream
incoming commits
```

The service can identify the lowest dependency level that needs work.

The popup lists at most 100 repositories, but its actions (Update, Push, Pull, Undo Push Commits) and the default-branch warning in front of Update and Push work on every repository of the selected context, read from that context's own branch, tag and counters. The context is fixed when the button is pressed. Pull with nothing left to pull reports "Nothing to pull."; an action whose repositories cannot be loaded reports "<action> could not be started." and starts nothing.

---

## 28. Loading overlays and terminal output

Long-running jobs display progress through the GrayMoon loading overlay.

The overlay shows the job's progress message with the spinner: "Level n" as the caption above the spinner, the time left of a wait (mm:ss) under it, then the message, such as "Waiting for 3 packages..." or "Found 1 of 3 packages" during a synchronized push, or "Waiting for CI in 2 repositories" during a CI wait. A structured report (`OperationProgress` with a stage, a wait or repository rows; see `04-runtime-communication-and-concurrency.md`) is shown in this same layout (`OperationProgressView.OverlayMessage`), and the time left moves every second without a new report. The labeled fields (Level, Left, CI) are shown on the Agents tile only, not in the overlay.

Worker command output can be streamed into a terminal-style area. Commands are gray, output is yellow and errors are red; there is one color scheme (the green one and its setting were removed, strict step 25). The Settings page sets whether the log shows when an overlay opens (`Terminal.ShowByDefault`, default on) and whether the backdrop is transparent.

Operations remain process-wide even if the initiating page is disposed.

### Terminal styles

`CommandLog` draws the lines for the overlay and for `JobLogStrip` (`04-runtime-communication-and-concurrency.md`, section 4B). The global terminal styles are in `wwwroot/css/loading-overlay.css`; a line's color comes from its class: `--out` (yellow), `--err` (red), `--cmd` (gray). The live terminal in an Actions row (`GhaWorkflowLiveTerminal`) is a fixed board of 8 lines without scrolling, under a header with the caption and a progress bar (`actions-gha-terminal__caption`, `actions-gha-terminal__progress`, `actions-gha-terminal__scroll` in `GhaWorkflowLiveTerminal.razor.css`). Its colors are set in `loading-overlay.css` with long selectors and `!important`, because the running row's own `td { color }` rule would win otherwise.

---

## 29. Search/filter language

Workspace grids use the shared filter-expression parser.

Capabilities include:

```text
words
implicit AND
explicit AND
OR
parentheses
field filters such as repo:
```

Pages may layer domain-specific predicates over the shared parser.

`and` binds tighter than `or`, and a space means `and`: `a b or c` is `(a and b) or c`. A query with a syntax error is not refused: it falls back to matching every word (split at spaces, all must match), so the user still sees results. Each grid has its own static matcher class (`WorkspacePackageSearchMatcher`, `ConnectorSearchMatcher`, `DocumentSearchMatcher`, ...) that says which fields exist and how a term matches a row.

Limits: a query is at most 1000 characters (`FilterSearchExpression.MaxQueryLength`, the box's `maxlength`) and parentheses nest at most 64 deep (`MaxNestingDepth`); deeper nesting is a syntax error, like a missing `)`.

### The filter box

`FilterSearchInput` is the one search box of every grid. The browser owns it while the user types: `wwwroot/js/filterSearchInput.js` colors `and`, `or`, parentheses and `field:value`, turns the text red when the syntax is invalid, shows the clear button and follows the horizontal scroll, all in the same task as the keystroke. No keystroke is sent to the server. The typed text reaches the server (`ValueChanged`) after 150 ms without a keystroke, and at once for Escape, Enter (`OnCommandKeyDown`, raised for these two keys only, after the text on screen was committed), the clear button and when the box loses the focus.

The component's markup is constant: it renders the input's `value` once and never renders the colored copy or `data-filter-state` (`empty`, `valid`, `invalid`, set by the script on the wrapper and read by the stylesheet). A value changed by the page (Escape clears the filter) is handed to the script, not rendered. A render that arrives late can therefore never overwrite what was typed since.

The script has its own copy of the grammar (one pass, no allocation per token) because validity must be known without a round trip. `FilterSearchInputScriptTests` runs the script in a JavaScript engine against `FilterSearchExpression`, so the two cannot drift: change the parser and the script together.

---

## 30. Desktop integration

When running in Desktop mode, GrayMoon may provide native actions such as opening a repository folder or external URL.

The context selector also shows an **Open in...** flyout for the selected context: Cursor, Claude and Codex (one entry each, opened the way Settings says), VS Code and Visual Studio (each only when Desktop detects it), Terminal and Explorer, with a per-repository sub-flyout. That folder list, and the same list on a pinned tool button, grows with the app window up to one third of its height and then scrolls with a thin vertical scrollbar. On a pinned tool button, the list and the tool's tooltip are placed against the window below the button and moved left near its right edge, but not over the sidebar, so the page neither cuts them nor gets a scrollbar; that list is no taller than the space below the button when this is less than one third. Each tool can be added to or removed from the button row next to the selector (persisted per Workspace); using a tool does not add it. The button row stays usable while the selector itself is disabled (a running job of this page in this context or a Workspace-wide one, or a page load; on Repositories a job in another context does not disable it): the selector trigger and New Feature follow that block, but launching a tool only posts a path to Desktop and takes no Workspace lock, so only the tool just clicked locks itself until its "Starting..." toast closes. The Open in... flyout lives inside the dropdown, so it is reachable only while the selector is enabled; pin a tool to keep it available during a job. The App resolves the paths (`IWorkspaceNativeLaunchService`); Desktop only launches the tool. Settings, **Open in...** chooses the way for each agent (`FeatureOpenInTools.Agents`, `OpenInAgent.Ways`): Grok CLI, Cursor Agent or Windows app for Cursor, and Command line or Windows app for Claude and Codex. The first one is the default. When the preferred way is not installed, the button opens the first installed way of that list, and its label says which (Claude CLI or Claude). Grok CLI starts only `grok` and Cursor Agent only `cursor-agent`, so a person whose company blocks Grok can use Cursor Agent while Grok is installed. The button on the row is the agent, so it stays when the choice changes. Grok CLI, Cursor Agent, Cursor, Claude CLI and Codex CLI (`OpenInTool.AgentScope`) are also posted with the environment variables listed for that agent and for All on the Worker page (Environment tab); VS Code, Visual Studio, Terminal and Explorer start with an unchanged environment, and so does an AI tool with nothing listed. The Claude and Codex apps get no variables: Windows starts them from a link (`claude://`, `codex://`), which cannot carry any. The tools render only when this client's WebView bridge (window.graymoonDesktop) answers; Desktop:PipeName is process-wide and only triggers the installed-tool scan, so a browser tab on the Desktop-launched App never shows them.

The web/container application remains fully functional without Desktop.

---

## 31. Current intentional limitations

AI agents change something only through the tools of the MCP server (section 35), within the permissions you give each client.

Feature limitations in the current code:

```text
Features can only be based on the current Workspace (no "default branches" or "from another Feature" base)
New Feature always gives every Workspace repository a worktree (no repository picker); only an AI agent chooses
  repositories (gm_feature_create with repositoryIds) and adds others later (gm_feature_add_repositories)
one branch per repository per Feature (the Feature name); no adopting an existing branch
Workspace repository membership, rename and root change are blocked while Features exist.
  The Repositories dialog explains that a Feature has worktrees of the repositories of this Workspace,
  so the list cannot change until the Feature is removed
REST endpoints always act on the special Workspace context; there are no Feature endpoints
```

Those are future architecture projects and must not be described as current product behavior in this documentation.

### Known gaps

```text
"Versions from default" (section 32) needs the local default branch to contain the origin/<default> tip:
  GitVersion versions the local branch, so a default branch that is behind fails with the advice to pull it
bulk New Branch / Switch Branch (BranchModal) has no worktree-occupancy awareness; a bulk switch can hit
  "already checked out" for a branch held by a Feature
the context selector has no type-to-filter
the drift banner offers at most Write / Dismiss (no diff review); only an added repository is applied from the file
the Workspace repository must be an imported GitHub repository (no local-only Workspace repository)
Restore does not import unknown repositories; missing ones are only reported
```

---

## 32. Features (worktree contexts)

### User sees

The context selector at the top of every Workspace page lists **Workspace** plus every Feature with a state label (`FeatureSelectorPresentation`):

```text
Ready          no label; selectable
Creating       "Setting up..."; not selectable, still removable (escape hatch for a stuck create)
Removing       "Removing..."; not selectable, not removable
CreatingScoped "Setting up..." while it is created, "Not created" for what a failed creation left; not selectable, removable
NeedsRepair    "Needs attention", or "Removal incomplete" when a removal stopped part-way; selectable, read-only
```

The selector also has **+** (New Feature), **-** per Feature (Remove Feature), a **Switch Workspace** flyout on the Workspace row (other Workspaces, each with a Feature sub-flyout loaded on hover), and the Open in... flyout and pinned tool buttons (section 30). The selected context is in the URL (`?context=<id>`) and is remembered per Workspace.

Workspace pages read the selected context's own persisted state (checkout projection, Git Changes, projects, file status, PRs, Actions). Generated packages stay global to the Workspace.

A NeedsRepair Feature opens read-only (Sync, Push and Update disabled) with the banner "This Feature needs attention. Use Repair to continue." and a **Repair** button that opens the Feature Status dialog. The repository that needs repair is listed in that dialog and not in the grids. Merge, push, pull request creation and Update of the whole Feature are refused until Repair has run, with a text that names it.

### User can

```text
create a Feature ("+" in the selector, New Feature dialog)
open Workspace settings (Edit..., the last item in the context menu; a divider between Open in... and Edit... when Open in... is shown, and one divider above Edit... when it is not)
switch between Workspace and Features
remove a Feature ("-" in the selector or the Feature menu)
repair, roll back or continue removing a Feature (Feature Status dialog)
open the Feature in a native tool (Desktop only)
work in the Feature with the normal Workspace pages
```

### New Feature

The dialog asks for a Feature name, which is also the branch name. "Based on" is fixed to **Current Workspace**. The name is validated on every keystroke (`FeatureNameValidator`): non-empty, at most 100 characters, no spaces or control characters, not `@`, none of `~ ^ : ? * [ \`, no `..`, `@{`, leading `-`, trailing `/` or `.`, `//`, none of `< > " |`, no Windows reserved names (CON, PRN, AUX, NUL, COM1-9, LPT1-9), none of `& ; % ! $` or a backtick; anything accepted also passes `git check-ref-format --branch`. Duplicate Feature names are checked case-insensitively on Create.

Creation (structural lock `create-feature`):

```text
reject a name that is already a branch in any repository (listed as "X of Y" repositories) or an existing Feature
reject a name that nests with an existing Feature (NestedFeatureName: "team" vs "team/login", either direction, case-insensitive)
finish a pending-delete folder of the same name first
reject the name when its folder already exists on disk (FeatureFolderExists; any file, folder or link, checked read only)
record HEAD of every Workspace repository (one GetHeadCommits)
synchronize the repositories whose checkout is not where the Workspace's stored state says (a commit, switch or
  reset made outside GrayMoon); the overlay says "Synchronizing N repositories that changed outside GrayMoon..."
  then "Synchronized X of Y repositories" and does not name them; when one cannot be synchronized, stop with the
  repository named and create nothing
publish the parent branch of each repository where it is not on the remote yet, by name only: no commits are uploaded.
  New Feature checks on the first click; when something has to be published it lists the branches and repositories, and
  the button becomes "Publish and create". Refused, with nothing published anywhere, when such a branch has commits that
  are on no remote branch (ParentHasUnpushedCommits: repository, branch and count) or cannot be checked
commit the intent in one transaction: Feature Creating + context + one Pending row per repository
git worktree add, Workspace repository first (its worktree is the Feature root
  {ManagedFeatureStorageRoot}\{FeatureName}), then the Sources in parallel to
  {ManagedFeatureStorageRoot}\{FeatureName}\{RepositoryName},
  on a new branch from the recorded commit, or detached when the repository is on a tag
seed the new context from the Workspace: checkout structure, projects, dependency levels and file statistics;
  GitVersion is left empty and marked pending (GitVersionPending) until the Feature's own first GitVersion probe,
  dependency edges into a pending repository show as pending, not matched or mismatched, and the unmatched
  count of a repository with dependencies starts pending (gray "? of N"), never the Workspace's count
select the new Feature (New Feature only; gm_feature_create leaves the selection as it is)
CodeGraph: start the index build by default (FeatureCodeGraphService.ShouldIndexByDefaultAsync: the CodeGraph CLI
  is installed, including with no Workspace repository and no graymoon.json, and graymoon.json does not say
  "codegraph": false; one that is there and cannot be read counts as off unless this computer has its own choice). New Feature shows that default as "Create CodeGraph index", ticked, and the user may untick
  it; the checkbox is hidden when the default is off. The overlay follows the build and offers Background
  instead of Abort. codegraph.json is written in the Feature only. When its graymoon.json cannot be read, there is no
  index, the Feature is ready, and the reason stays in the message corner ("Feature created with a warning.")
after Create (FeatureVersionStage): the effective versions, then the dependency badges recomputed against them
```

`gm_feature_add_repositories` (MCP) gives a Feature that is Ready repositories it does not have, each with a worktree on the Feature branch. Each has its own result. It does not change the selection, and like `gm_feature_create` it publishes the name of a missing parent branch without asking. `gm_workspace_status` lists the repositories a Feature does not have, and its dependencies view shows which of them use a repository of the Feature. Update leaves references to them as they are and names them in its result.

`gm_feature_repair` (MCP) runs the same Repair as the **Repair** button. It never discards or forces anything, and an agent is told to ask you when a repository fails again. When no CodeGraph index was started because `graymoon.json` of the Feature cannot be read, the Feature is ready all the same: the Feature Status dialog stays open with the reason, and the receipt is `Partial` with "Warning: ..." and nothing to do next (`gm_feature_create` too). Roll back and Continue removal stay with a person.

`gm_feature_create` (MCP) runs the same Create with the dialog's defaults, for every repository or, with `repositoryIds`, for these and the Workspace repository only: it has no CodeGraph argument, so the index is started exactly when New Feature would tick its checkbox. It does not follow the build in the overlay terminal, so its operation ends when the Feature is ready; the build goes on in the Worker. It publishes parent branches without asking (the permission to create a Feature covers it) and its receipt names them. It does not select the new Feature: the Workspace's remembered selection (the context a page opens without `?context=`) changes only when a person creates a Feature in the UI (`selectAsWorkspaceContext`, decided 2026-12-17).

A Feature repository on its branch point whose parent branch was never pushed (or whose branch point is not on `origin/<parent>`) uses the version the Workspace inherited for the same commit (reason `ParentContext`, see `03-data-model-and-persistence.md`), so right after Create its dependency badges equal the Workspace's instead of turning red. Gray "? of N" stays for the states that are not known yet: the version stage still running, a GitVersion still pending without such an inheritance, `Unresolved`, `ParentVersionProbeFailed`.

A parent branch that is on the remote and only has newer commits here is left as it is, and so is a repository without `origin`, on a tag, read only or archived. When publishing fails in one repository, no Feature is created and the message names what was published (it stays on the remote) and what was not. An Abort that comes after a branch was published says so in the same way.

Uncommitted Workspace changes are not copied. If any repository fails, or the create is aborted after the intent is committed, the Feature is kept in **NeedsRepair** with the error. An Abort before that creates nothing: the New feature dialog stays open and a "New feature was cancelled." toast is shown, not an error.

### Feature Status (repair)

`FeatureStatusPanel` ("Feature Status" dialog) shows each repository's state and error and offers:

```text
Repair             RepairFeatureAsync (structural repair-feature): re-creates Pending / NeedsRepair
                   worktrees and Ready ones that are no longer finished (idempotent), skips finished
                   ones, then reads their projects. A repository that was never a member and fails
                   again does not keep the Feature in NeedsRepair; the dialog stays open and names it.
                   Refused while the Feature is being created or removed
Roll back          RollbackFeatureAsync (structural rollback-feature): refuses a folder with uncommitted
                   changes or one that was not finished, removes created worktrees and branches
                   non-force, Sources first and root last
Remove             opens Remove Feature
Continue removal   when a removal stopped part-way (IsRemoveIncomplete); replaces Repair / Roll back
```

`WorkspaceFeatureReconciler` (on every Worker connect, throttled) marks Features stuck in Creating or Removing as NeedsRepair ("Interrupted while creating" / "Interrupted while removing"), marks a Ready Feature whose worktree is not ready (missing folder, unknown to git, unfinished, unreadable) as NeedsRepair with that reason, and returns a row to Ready when its worktree is finished. It never deletes worktrees.

### Remove Feature

The dialog opens at once, from stored facts (`GetRemoveFeatureSummaryAsync`: one database read, no Worker command, no pull request refresh): how many repositories the Feature has, how many an earlier removal already removed and what it left unfinished, and how many repositories had uncommitted changes when GrayMoon last looked, said as a record and never as "clean". It can be confirmed as it is. Removal is safe first: nothing is forced, and a repository that is not safe to remove is kept and reported while the others are removed.

```text
opened from stored facts (no live check):
  Delete local Feature branches       checkbox, on when a repository has a Feature branch
  Delete remote Feature branches      checkbox, on when GrayMoon recorded a push for a Feature branch
  Pull changes into the Workspace     checkbox, on when a pull request is recorded and every recorded one is merged
  Review details                      button: checks every repository now (AnalyzeRemoveFeatureAsync)
  Remove Feature                      always enabled; red, never the green "safe" button

after Review details (live: one InspectWorktree per repository and one pull request refresh):
  the per-repository status, the completed / abandoned / active headline, the same two branch checkboxes, and
  Pull changes into the Workspace with the choice the person made before the review
  risk confirmations, each shown only when its risk is present:
    Permanently discard uncommitted changes in N repositories          (dirty, staged or conflicted)
    Delete local Feature branches that have commits not in the default branch (N)  (ahead of default, no merged PR)
    Unlock and remove N locked worktrees                                (git worktree lock)
  Remove Feature is enabled when every shown confirmation is ticked; green only when the live details are safe
```

`InspectWorktree` reads HEAD, the branch, its upstream with the ahead and behind counts and the changes from one `git status --porcelain=v2 --branch`, reuses those answers for the Feature branch when the worktree is on it, and reports an unfinished merge, rebase or cherry-pick (`hasOperationInProgress`, shown as a conflict). The details list the uncommitted files of each repository whose changes a discard would delete (at most 20 entries for each, 5 shown before "Show more"), and say which of them exist nowhere else. Ignored files, and files git was told not to check, go with the folder and are not listed; the dialog says so. Cancel stops waiting for a review. A consent is only honoured for the repositories the reviewed details (`RemoveFeatureOptions.AnalyzedPlan`) showed with that risk: a discard for the ones listed as changed (and only while the worktree is still on the reviewed commit with the reviewed changes), an unlock for the ones listed as locked, a forced branch delete for the ones listed with commits that are not merged (and only while the branch tip is the reviewed one). A consent without reviewed details authorizes nothing.

An AI agent can remove a Feature only through `gm_merge`, and only after a person authorized it on the Agents page: at the end of a complete merge or wrap, or, when no pull request is open and pushed, as a run that only removes the Feature. Before it removes the Feature, the run pulls the main checkouts that are behind, as the checkbox of the dialog does (the card says Remove Feature and whether pushed branches are deleted on the remote). It never discards, unlocks or forces anything: a Feature whose removal could lose work is kept, the agent gets each repository with its risks, and a person removes it here.

A repository the Feature holds without a branch (a read only snapshot, or one on a tag) is often on a commit that is not on the default branch, such as a release tag. That history is not work of the Feature: while the live HEAD is still the commit the repository was created at (`RemoveFeatureRepositoryPlan.IsUnchangedDetachedCheckout`), it is no risk, in the dialog and in the removal that ends an agent's merge run (`gm_merge`, `FeatureRemoval.Risks`). A commit made there moves HEAD, so its commits not on the default branch count again, a HEAD the Worker did not report never counts as unchanged, and a count that is missing for a changed one keeps the Feature in a merge run. A tag-pinned repository checked out on another tag inside the Feature still counts its commits, so a merge run keeps the Feature and a person removes it. Commits made on a detached checkout and then abandoned by checking the original commit out again are not seen (git warned when they were left). Uncommitted changes, conflicts, a lock, unpushed commits and an unknown status count as in every other repository, and the Worker still keeps a folder whose commit no branch or tag holds.

Confirming (`FeatureRemovalDeparture`) queues the removal in `FeatureRemovalQueue` (up to 4 removals at once, the rest in order), selects the special Workspace and navigates to the same page without `?context=`. Before the removal the queue fetches the Workspace's repositories (`IWorkspaceRemoteRefresh`, no Sync). With "Pull changes into the Workspace" ticked it then pulls every main checkout that is behind, on the branch it is on and without a push. A checkout that cannot be pulled (a conflict, local changes in the way, a failed fetch, other work running in the Workspace) stays as it was, does not stop the removal, and is named with its reason in a warning in place of the plain message. Removal takes no Workspace lock, so Sync and other operations keep running. A removal waits until the work already running in the Feature has ended; the message corner shows a card that names what it waits for. The outcome is shown on whatever page is open, with a per-repository report; a Feature folder that was kept is a warning card in the corner.

Per repository, Sources side by side and the root last, each with its own outcome:

```text
Worktree       git worktree remove without --force. Kept and reported, with the reason, when it has uncommitted
               changes, is locked, is in the middle of a merge / rebase / cherry-pick, is on a commit no branch or
               tag holds, contains another Git repository, lost its
               connection to the repository, was moved, is on a drive that is not connected, or cannot
               be read by git. --force only with the reviewed discard consent for
               that repository. Files in use: the folder is unregistered and marked for later deletion
Local branch   only when requested, and only after the worktree is gone. Deleted when git calls it merged, or when
               a merged pull request merged exactly its tip (looked up only for repositories whose branch git
               kept); otherwise kept and reported. -D only with the reviewed force consent, leased on the reviewed tip
Remote branch  only when requested. Deleted with a lease on the Feature branch tip (refused when the remote tip
               moved). Without reviewed details only together with a local branch that was deleted as merged
Root           the Workspace repository's worktree: only when every Source worktree is removed; until then
               "Workspace repository worktree kept until all repository worktrees are removed."
```

CodeGraph is stopped and uninitialized before the first worktree goes. Remove judges the Feature branch (`refs/heads/<FeatureName>`), not whatever the worktree has checked out; a branch the worktree was on instead is named in the report as kept. Ignored files (build output) go with the worktree, as git itself decides.

The Feature is finished when every worktree is removed and no branch delete is left unresolved. A branch that was kept for a reason (not requested, not merged, a refused lease) is resolved and reported; a branch delete that failed (for example no connection) is not. Until then the Feature is NeedsRepair with a text such as "Feature removal is incomplete: 37 of 40 repositories removed. ...", every repository keeps its state and its reason (Feature Status shows them), and removing again runs only what is not resolved: repositories that are already removed are never sent to the Worker again, and a failed branch delete is retried without touching anything else. When the Worker gives no answer to a removal (a timeout, a dropped connection), GrayMoon reads the repository's worktree list instead of sending the removal again: unregistered means removed, still registered means failed, and a list that cannot be read is reported as not known. The result also carries the typed outcome (`OperationResult.Outcome`: per repository the Worktree, LocalBranch, RemoteBranch and Residue steps with a status, a reason code and the consent a blocked step would need).

When the Feature is gone, everything an AI agent asked for or was allowed in it ends too, for example an approved commit and push: it leaves the Agents page at once. While the removal is incomplete it stays. A hold on AI work in the Feature stays on the Agents page until a person resumes it. Roll back and removing a Workspace do the same.

GrayMoon never looks for or ends the programs using a Feature (other than CodeGraph's own index processes). When files are still in use, the Feature is removed anyway and its folder is left with a `GRAYMOON-PENDING-DELETE.md` marker (readable by a person or an AI agent working there); the dialog result shows this as information, not a warning. The folder is deleted silently later: when the Worker connects (every GrayMoon start), when the Workspace is opened (at most every 15 minutes, skipped while the Workspace is structurally busy), or before a new Feature reuses the name. While a folder is still in use, GrayMoon also retries it every 30 minutes; this timer only runs after a removal left a folder behind and stops once nothing is left. Only marked folders under the Workspace's managed Feature storage root are deleted, never one that holds a Git repository, a still-registered worktree, content GrayMoon cannot account for, or a Feature that exists.

### Versions from default

Inside a Feature, merge the deepest PRs first, then Sync: for repositories whose Feature PR is merged, `WorkspaceGitService.ApplyDefaultTipVersionsForMergedFeatureReposAsync` runs Worker `GetGitVersionAtDefaultTip` (GitVersion at the tip of `origin/<base>`, no checkout, where the base is the branch the pull request merged into: the parent branch the Feature was created from (`branch` in the request), else the default branch) with `/b <base> /c <sha> /nocache`; the answer counts only when GitVersion versioned that branch at that commit, so a local branch that is behind `origin/<base>` gives a failure that names both commits and says to pull `<base>` when it does not contain the commit, instead of another version) and replaces the context GitVersion, so Update Dependencies writes the merged versions into higher levels. The wrap of a Feature (`gm_merge` `wrap`) pulls the main checkouts on that base after each wave for this reason. Only when the profile uses repository versioning. This is why per-level Return to Default is not needed in a Feature (see the known gap in section 31).

### Branch ownership

Switch Branch marks branches that are checked out by a Feature, the Workspace or another worktree, and refuses to delete a Feature-owned branch (use Remove Feature instead). Branch rules inside a Feature are in section 7.

### Settings

The Settings page (`/settings`) keeps its title fixed; the sections below it scroll. Sections, in order: **Desktop** (only inside GrayMoon Desktop, detected by the WebView bridge), **Open in...** (Desktop only: Grok CLI, Cursor Agent or Windows app for Cursor, command line or Windows app for Claude and Codex, `AgentOpenInPreferences`. The field shows only the way the button opens now, and the help text says when the preferred way is not installed. In the list a way that is not installed has a gray "Not installed" after its name and cannot be chosen; an agent with no installed way shows a gray "Not installed" in a field that does not open. The control is `ChoiceDropdown`: the field is as wide as its own text, the list can be wider), **AI agents** (Desktop only), **Workspace** (workspace root and Feature storage root; each path saves with Save or Enter), **Loading overlay** (Show command log, Transparent background, and a sample of the log colors) and **Branch Activity** (Sound theme, kept by the browser; see `09-branch-activity.md`, "Sound"). Switches save as they change.

**Start GrayMoon when I sign in** (Desktop section) asks Desktop over the bridge (`DesktopSignInStartupClient`, commands `GetSignInStartup` / `SetSignInStartup`, 15 second answer limit). Desktop starts hidden in the tray at sign-in. The switch is disabled while a request runs and in a copy Desktop did not install ("Available in the installed GrayMoon Desktop."). When Task Manager turned GrayMoon off, the switch shows off and says so; turning it on here turns it back on in Windows. A refused change shows the reason under the section and the switch shows the state Windows kept. The registry handling is in `GrayMoon.Desktop/docs/architecture/01-product-and-host-behavior.md`, section 5a.

**Feature storage root** on the Settings page (`FeatureStorageRootPath`). When empty, GrayMoon uses `{userprofile}\.graymoon` (or `{userprofile}/.graymoon` on a Linux Worker) as reported by the Worker and saves it on first Feature creation. The managed root of a Workspace is `{FeatureStorageRootPath}\{WorkspaceName}\features`; existing Features keep the root recorded when the Workspace's first Feature was created.

Divergence badges in a Feature are computed against the Feature's parent branch, not the default branch. For a Feature branch without an upstream the outgoing count, and the count the removal check uses, hold the commits on neither the local parent branch nor `origin/<parent>` (`ParentBranchRefs`); the default branch is used only when neither exists. A branch is never compared with its own ref, and when git cannot list the refs the count is unknown, not zero. After the parent branch was rebased or force-pushed both locally and on `origin`, the old parent commits the branch started from count as its own, and Undo discards them.

### Implementation

```text
WorkspaceContextBar / WorkspaceFeatureSelector / FeatureSelectorPresentation
CreateFeatureModal / RemoveFeatureModal / FeatureStatusPanel
IWorkspaceFeatureOperations -> WorkspaceFeatureOperations
FeatureRemovalQueue / FeatureRemovalDeparture
FeatureFinalizationCoordinator (seed barrier)
WorkspaceFeatureReconciler
FeatureBranchPolicy / IFeatureBranchGuard
FeatureCodeGraphService
IWorkspaceFeatureContextResolver
WorkspaceService.ResolveFeatureStorageRootPathAsync
WorkspaceBranchOccupancyService
IWorkspaceExternalWorktreeOperations
FeatureAdmissionService (the shared worktree step, and adding repositories to a Feature)
Worker GetHeadCommits / PublishBranchName / ResolveFeatureBase / CreateGitWorktree / RemoveGitWorktree / ListGitWorktrees / InspectWorktree
Worker GetGitVersionAtDefaultTip / InitCodeGraph / WatchCodeGraphInit / UninitCodeGraph
FeatureFolderCleanupService -> Worker CleanupFeatureFolder / SweepPendingFeatureFolders (FeatureFolderCleaner)
```

---

## 33. Local network security (no user login)

GrayMoon has no user accounts. These rules stop another program or web page on the same machine from
reading tokens or triggering actions through the browser GrayMoon's UI runs in.

### REST API (`/api/...`, `/repos/...`)

```text
a non-GET request with no Origin header passes unchanged (scripts, curl, the Worker)
a non-GET request with an Origin header is rejected (403) unless:
  the Origin's host is a loopback name (localhost, 127.0.0.1, ::1, 0.0.0.0) or a listed host (below)
  and the request also carries X-GrayMoon-Request: 1
    (a cross-site page cannot add that header without a CORS preflight, which GrayMoon does not allow)
GET requests are not affected by the Origin rule; the request host rule below covers them
```

### SignalR hubs

```text
/hub/worker (and the legacy /hub/agent alias): any request carrying an Origin header is rejected (403); the Worker's .NET client sends none
/hubs/workspace-sync, /hubs/desktop, /_blazor: a request with no Origin header passes;
  one with an Origin header passes only when its host is a loopback name or a listed host
```

### Listed hosts (`GRAYMOON_AllowedHosts`)

```text
listed hosts = the AllowedHosts setting (';' separated; set with the GRAYMOON_AllowedHosts environment variable)
               plus the optional Security:AllowedOrigins entries
a bare * is not a host and is ignored; *.example.com matches any subdomain
empty list   -> only loopback Origins and loopback request hosts are accepted, and the App logs one
                warning at startup that names GRAYMOON_AllowedHosts
```

An Origin whose host equals the request's `Host` or `X-Forwarded-Host` header is **not** accepted on that
ground: under DNS rebinding the hostile page's own name arrives in both. A reverse-proxy or LAN host name
has to be listed.

- **Desktop** starts the App with `GRAYMOON_AllowedHosts=localhost;127.0.0.1;[::1]`.
- **Docker** ships no `AllowedHosts` value (`appsettings.json` has none), so a container works from a
  browser on the same machine (`http://localhost:8384`) and rejects browser pages served under any other
  name until that name is listed, for example `-e "GRAYMOON_AllowedHosts=localhost;nas.local;192.168.1.10"`.
  The same setting drives ASP.NET Core host filtering, so once it is set every name used to reach the App
  (including `localhost`, which a Worker on the Docker host uses) must be in the list.

### Request host (every path, every method)

```text
a request whose Host header is a loopback name or a listed host passes
a request with no Host header passes (no browser sends one)
/health and the Worker paths (/hub/worker, /hub/agent, /repos/{id}/connector,
  /workspaces/{id}/capabilities, /api/worker/pair) are not checked: a container probe and a Worker on
  another machine use names nobody lists, and the Worker paths require the Worker secret (below)
any other request is rejected (403) with a plain-text message that names GRAYMOON_AllowedHosts;
  the first rejection is logged as a warning with the host, later ones are not logged
```

This is what stops a DNS-rebinding page from reading data. Such a page is same-origin with GrayMoon, so
its GET requests carry no Origin header and the rules above never see them; the `Host` header still names
the hostile host. The check runs with an empty list too (loopback only), so pages and `GET /api/...` data
are not readable through a rebound name in any configuration.

Behind a reverse proxy, list the name the proxy sends as `Host` as well as the public name: a proxy that
replaces `Host` with its upstream name (the nginx default without `proxy_set_header Host $host`) is
otherwise rejected.

Git hooks post to the **Worker's** local listener (`127.0.0.1:<port>/hook/*`), not to the App, so they are
outside this middleware.

### Worker secret (`/hub/worker`, `/repos/{id}/connector`, `/workspaces/{id}/capabilities`)

Only the real Worker may open the Worker hub connection, fetch a connector token, or read a Workspace's
capabilities (the Worker's hook-sync path uses them when no App command has warmed its cache).

```text
secret: generated on first start, kept in graymoon-worker.secret next to the database
  (plain text; file mode 600 on Linux; if the file is missing at startup a new secret is generated)
header: X-GrayMoon-Worker-Secret, sent by the Worker on the hub connection and on these requests
wrong secret                      -> 401, always (constant-time comparison)
missing secret                    -> 401 (Security:RequireWorkerSecret defaults to true), from the first start
  explicit opt-out Security:RequireWorkerSecret=false:
                                     /hub/worker and /workspaces/{id}/capabilities accept a missing secret
                                     with a warning until some Worker has presented the correct secret
                                     (setting Security:WorkerSecretSeen), then 401
  /repos/{id}/connector            -> always 401 without the valid secret, whatever the setting says;
                                     the endpoint checks the secret itself as well as the middleware
/repos/{id}/connector, /workspaces/{id}/capabilities and /api/worker/pair
  with any Origin header          -> 403 (the Worker and the install script never send one)
```

How a Worker gets the secret (the install script returned by `GET /api/worker/install` never contains it):

```text
GrayMoon Desktop   the elevated installer copies the secret file to %ProgramData%\GrayMoon\worker.secret
manual / Docker    GrayMoon > Worker shows a one-time pairing code (valid 10 minutes, works once,
                   discarded after 5 wrong attempts); the install script asks for it and calls
                   POST /api/worker/pair { "code": "..." }  ->  { "secret": "..." }  (401 if wrong or expired;
                   403 if the request has an Origin header)
```

The Worker reads the secret from the `GRAYMOON_WORKER_SECRET` environment variable, then from
`worker.secret` under its machine-wide GrayMoon data folder (`%ProgramData%\GrayMoon` on Windows). The file
sits outside the install folder so a Worker update keeps it. A Worker without a secret (installed before
this feature, or installed by hand without a pairing code) is refused with 401 and shows as offline; the
fix is to reinstall it from GrayMoon > Worker with a pairing code (Desktop: Install Worker). Setting
`Security:RequireWorkerSecret=false` (`GRAYMOON_Security__RequireWorkerSecret=false`) lets such a Worker
connect again with the "Reinstall the Worker to finish securing GrayMoon" notice, but it still cannot
fetch connector tokens, so remote git operations fail until it is paired.

### Self-update and hook listener hardening

```text
SelfUpdate rejects an installUrl that is not http(s) or contains ' " % ^ \ ` $ & | < > ; ( ) or CR/LF;
  it runs cmd.exe /c start "" /b powershell.exe ... irm '<url>' | iex (Windows only)
the Worker hook listener allows at most 64 in-flight requests (503 above that); a port bind failure
  gives an actionable error and fails startup
it answers 400 to a body that is not application/json or whose repositoryPath is not a managed
  working tree, and 413 to a body over 64 KB; nothing is queued for a rejected request
```

### Implementation

```text
RequestSecurityMiddleware
WorkerSecretMiddleware / WorkerSecretService / WorkerPairingService
SecurityOptions (Security:AllowedOrigins, Security:RequireWorkerSecret); AllowedHosts (GRAYMOON_AllowedHosts)
ConnectorEndpoints.IsPairedWorkerRequest
Worker: WorkerSecretProvider, SignalRConnectionHostedService, WorkerTokenProvider, IWorkspaceCapabilityProvider,
        SelfUpdateCommand, HookListenerHostedService
Desktop: WorkerInstaller (secret hand-off)
```

---

## 34. AI-generated commit messages and PR text

### User can

```text
Changes page      click the provider segment of the Commit control to write ONE commit message for exactly
                  what the button would commit (Commit Staged or Commit All); it only fills the message box
                  "Generate commit message" (On Commit) starts ticked, so Commit writes the message first when the box is empty; untick it to stop that
New PR dialog     click the provider selector at the right of the tab bar to write ONE title and ONE Markdown
                  description shared by every PR in the dialog; when the branch name holds a ticket id
                  (ABC-123, the one the default title leads with) and the written title does not name it,
                  the ticket id is put in front of the title
both              pick an available provider in the menu (pins it for the Workspace on this machine; choosing the
                  provider that is already pinned removes it until another is pinned; never generates);
                  a CLI that is not installed is omitted; when none are available the menu says "No AI agents
                  available" and links to the Worker page, or gives the reason an installed CLI cannot be used
```

Providers are Claude (`claude`), Codex (`codex`) and Grok Build (`agent`, then `cursor-agent`, then `grok`; the editor's `cursor` command is not the agent). Grok Build 2.x replaced Cursor Agent and takes the same options; Cursor Agent keeps working for teams that have not been moved. The provider id stays `cursor`. Settings, Open in..., Cursor also chooses the CLI for AI text: with Grok CLI only `grok` is used, with Cursor Agent only `cursor-agent`, and the other names are not started, also not to read a version; when the chosen CLI is not installed, AI text for this provider is not available and the message names the command. With no saved choice or with Windows app the order above applies, and `agent` can be Grok. A new choice counts at once. Each CLI must be installed and signed in for the Worker's user. Credentials never go in `graymoon.json`.

### Behavior

```text
generate on commit   with "Generate commit message" ticked, a provider pinned and an empty box, Commit writes
                     the message first, with no lock (other pages and contexts stay usable), puts it in the
                     box, then starts the commit job, which commits, then pushes if "Push committed" is
                     ticked; the log strip shows on Changes from the click, for the write and the commit
                     (Abort during the write cancels it); its terminal shows the AI steps, the CLI call and
                     the message labelled "ai" (never the prompt); only
                     the repositories the message was written for are committed, and one that changed while
                     it was written is left for the next commit and named in a warning; if the provider fails
                     or the write is cancelled nothing is committed; a typed message is always committed as typed
survives navigation  clicking the provider keeps writing when you leave Changes, reload, or switch Feature /
                     Workspace; a Feature and the Workspace can be written at the same time; each context keeps
                     its own message (typed or written); Cancel stops only the context on screen. While that
                     context is still on screen and the scope has not moved, the text goes straight into the box;
                     otherwise it is kept for that context (the message, or a suggestion if the box was edited)
checkboxes           Generate commit message starts ticked and Push committed starts unticked; both stay as set across F5 and Ctrl+F5 until the App restarts
PR text remembered   the New PR title and description are kept per Workspace and Feature context across closing
                     the dialog, leaving Repositories, F5 and Ctrl+F5 (not an App restart), until every PR of a
                     Create succeeds or both fields are emptied; closing the dialog does not stop a write, and its
                     text, suggestion or error shows when the dialog next opens for that context; Cancel stops it
PR comparison        each repository compares its head with the target selected in the Branch tab, never the
                     default branch; PR generation does not run in an overlay job
apply policy         AiTextApplyPolicy.Decide: text goes straight into the field only if the field was empty at
                     the click, has not been edited since and the scope is unchanged; otherwise it is offered as a
                     suggestion with Replace, Copy or Dismiss and the reason (edited, changes moved on, branch
                     selection changed)
all-or-nothing       if any repository cannot be compared (missing target ref, no merge base, no commits ahead,
                     conflicts), nothing is generated and the message names the repositories
failures             stay inside the AI control as one redacted red callout (not signed in, unsupported model,
                     unsupported CLI, timeout, invalid output); Commit and Create still work
recovered Grok       when Grok Build returns a verified success result but the Windows CLI exits nonzero, and the
exit                 App validates the commit/PR shape, the text is kept and an amber dismissible warning
                     callout appears instead of the red failure (role=status); dismiss clears only the
                     warning, not the text; Commit / Create are not blocked; a later normal generation for
                     that context clears the warning. Invalid or incomplete text still fails red with nothing
                     applied. Claude and Codex are unchanged. The launcher root cause is unproven
                     (installer/update state is a hypothesis only).
```

### Configuration

`graymoon.json` may hold `"ai": { "providers": [ { "provider": "claude|codex|cursor", "model": "..." } ] }`; it is file-owned (kept on every rewrite, ignored by drift) and Feature contexts read it from the special Workspace. Unknown providers are kept and shown as a notice; a duplicate or an unsafe model disables that provider. Default models: Claude `haiku`, Grok Build `composer-2.5`, Codex its CLI default; an explicit model wins. The pinned provider is `Workspaces.PinnedAiProviderId`, local only.

`graymoon.local.json` may hold the same `ai.providers` list for this computer; an entry there replaces the shared entry of the same provider (03, section 4B), and a local file that cannot be read stops the run with its reason. A run writes the provider and the model it sent into this computer's file, never into `graymoon.json` (`IWorkspaceManifestService.RecordAiProviderInUseAsync`, `AiProviderConfiguration.WithProviderInUse`), once the request has gone to the provider and whatever the provider answered: a provider that is not listed gets an entry at the end, an entry without a model gets the model, and an entry that names a model stays as written. Codex, which is sent no model, is written as `{ "provider": "codex" }`. A provider that was not used stays out of the file, and a run that stops before the provider is called (configuration error, CLI not installed, nothing to describe, failed evidence) writes nothing. The file is the special Workspace's `graymoon.json`, also for a run in a Feature; it changes in the working tree only when its text changes, and the user commits the Workspace repository. Without a Workspace repository or a definition file nothing is written. When the write fails, the generated text is kept and a warning says that graymoon.json could not be updated (`AiGenerationWarningCodes.DefinitionNotUpdated`); when the run already carries another warning or failed, the failed write is in the log only. With Commit All, the commit message of the run that adds the entry does not mention it, because the changes are read before the provider is called.

### Flow

```text
resolve provider and model, check availability (the startup GetHostInfo; menus do not probe); a provider
                            the Worker's host check does not list (older Worker) is filled in by HostInfoCache
                            as not installed, so it is shown as unavailable with a reason, never an exception
Worker CollectGitEvidence   one request for all repositories, bounded fan-out, never mutates or fetches;
                            PR: also every commit's subject and shortstat, oldest first (git log --reverse
                            --shortstat, no bodies), up to 200 per repository (60 above 10 repositories);
                            a longer branch keeps its oldest and newest halves and counts the middle;
                            chore(deps) commits (git log --grep, basic regexp, no case) are read and capped
                            apart, so they never take the room of the branch's work
App: dependency updates     PR (DependencyUpdateCommits.Apply): when any
                            repository has another commit, every chore(deps) commit is left out and counted
                            (coverage: "N dependency update commits (chore(deps)) left out"); when none has,
                            they are the history
PR evidence phases          PR only (PreparePullRequestEvidenceAsync): CollectGitEvidence phase Discovery (refs,
                            inventory, history; "unchanged" when the head and base commits equal those of the
                            cached entry), then phase Enrichment for only the files the plan chose (project
                            files, the highest-scored files, hash only for a path and size several repositories
                            share; at most 400). Limits shrink with the repository count (patch bytes
                            96,000 / count between 1,500 and 12,000; inventory 100 above 50 repositories;
                            history 60 above 10). A repository the Worker calls unchanged with no cache entry
                            fails the run (Evidence); nothing is guessed
PullRequestEvidenceCache    App singleton, in memory only: redacted copies per workspace, context, repository,
                            head and base branch and commits, 30 minutes, at most 512 entries (LRU); a moved
                            branch is a new key, so it is read again. The fingerprint of the commits
                            (PullRequestEvidencePreparation.FingerprintOf) goes with the result
PullRequestEvidenceAggregator  PR: one evidence index for all repositories (Common): dependency deltas (d),
                            risk candidates such as migrations and public API (k), test changes (t), commit
                            intent (c, fixup/squash folded, reverted pairs dropped, one line for a subject
                            committed in several repositories) and net changes (n); identical facts of many
                            repositories become one unit with their aliases (r1-r100), ranked Critical,
                            Substantive, Intent, Routine
PullRequestEvidencePacker   PR: fills the budget fairly (critical units first and always; then one unit of each
                            repository; then deficit round robin by tier), lists what it left out with ids, and
                            states coverage and limitations; one projection for the CLI prompt, one for MCP
AiPromptBuilder             one prompt under a hard budget (commit 4,000 / PR 8,000 estimated tokens),
                            secrets redacted, evidence wrapped as untrusted data (every piece of repository
                            text, including the commit prompt's recent subjects used as a style reference, is
                            redacted and cannot close the evidence block). A PR whose critical units do not fit
                            one packet is written in two levels: up to 8 map calls, each over one part of the
                            repositories, return a ledger of claims that cite evidence ids (checked against the
                            part's ids; an invalid ledger fails the run, InvalidOutput), then one final call
                            writes the text from the shared units and the ledgers, which it is told are
                            summaries, not independent evidence. One click is at most 9 provider calls
Worker GenerateAiText       one CLI process in its own empty temp folder, no tools (Grok Build: read-only ask mode),
                            timeout AiGeneration:TimeoutSeconds (default 120); Grok Build may return success=true
                            with optional warning metadata (ProviderExitedAfterResult) when a verified success
                            envelope was recovered after a nonzero exit - never on timeout, cancel, start
                            failure or truncated stdout; the process gets the environment variables
                            listed for the provider and for All (Worker page, Environment tab)
App: known failure          when Grok Build fails with "unable to get local issuer certificate" the Worker names
                            NODE_OPTIONS=--use-system-ca; the App stores it for Grok Build (added to a
                            NODE_OPTIONS already listed, never a second row), reports "Added the environment
                            variable ... Trying again..." and sends GenerateAiText once more. The text then
                            shows a notice naming the variable; a second failure is the error, with the
                            same note. No other failure adds a variable or retries.
AiGeneratedTextParser       strict JSON check in the App; the result is never partial; a Worker warning is
                            attached to AiGenerationResult only after this validation succeeds
```

All three Worker commands run on the AI pool (04, section 2). The App never runs git or an AI CLI.

### Implementation

```text
Components/Ai: AiProviderControl, AiMenuCheckItem, AiSuggestionPanel; wwwroot/css/ai-generation.css (gm-ai-error / gm-ai-warning), js/gm-ai-menu.js
WorkspaceGitChanges.Ai.cs / NewPullRequestModal.Ai.cs
AiTextGenerationRuns<TText>          app-wide click-to-write runs, one per Workspace and Feature context, outside any page or circuit; Error, Warning and Offer are per context; Cancel and the end of a run share one locked handle, so a late Cancel is a no-op
WorkspaceGitChangesCommitGeneration   the commit message runs (stores into WorkspaceGitChangesCommitMessageMemory)
WorkspacePullRequestTextGeneration    the New PR title and description runs (stores into WorkspacePullRequestDraftMemory)
WorkspacePullRequestDraftMemory       the New PR title and description, per Workspace and Feature context; an AI draft keeps the fingerprint of the commits it was written from, and when the dialog opens again the commits are read (discovery only) and a moved branch shows "The branches have new commits since..." with Generate again (advisory: fields and Create are unchanged)
WorkspaceGitChangesCommitMessageMemory   the message, per Workspace and Feature context
WorkspaceGitChangesPushAfterCommitMemory / WorkspaceGitChangesGenerateMessageOnCommitMemory   the two On Commit checkboxes, per Workspace
IWorkspaceAiGenerationOperations -> WorkspaceAiGenerationOperations (AiGenerationResult may carry AiGenerationWarning)
AiTextApplyPolicy, AiPromptBuilder, PullRequestEvidence/ (Aggregator, Packer, Prompts, Partitioner), PullRequestHistory, CommitHistoryCondenser, GitCommitLogParser, AiGeneratedTextParser, AiGenerationWarning (Common)
WorkspaceAiGenerationOperations.PullRequestEvidence.cs (phases, enrichment plan, map/reduce), PullRequestEvidenceCache (App)
Worker: GitEvidenceCollector, AiCliRunner, AiCliAdapters, AiCliDiagnostics (correlated recovery logs; anomaly-only Cursor launcher snapshot)
```
---

## 35. AI agents (MCP, Desktop only)

GrayMoon Desktop can let AI agents on this computer (Claude Code, Codex, and Grok Build with the Cursor app) use Workspaces through the Model Context Protocol. Nothing is open by default. Two places:

- Settings, **AI agents**, **Let AI agents connect to GrayMoon** - the switch for this installation. Off refuses every agent.
- Edit Workspace, **AI agents** tab, **Let AI agents use GrayMoon in this Workspace** - one switch per Workspace, for this computer, off until you turn it on; it needs a Workspace repository. The tab is there only in GrayMoon Desktop and applies at once. Turning it on also turns the switch above on and connects each AI tool found on this computer, so there is nothing else to set up. The tab lists each tool: **Ready**, or why it is not, with **Connect** or **Try again**. The choice is stored in `graymoon.local.json`, and no file in Git changes. Turning it off closes only this Workspace; the tools stay connected for your other Workspaces. An agent finds its Workspace and context from the folder it was opened in (`gm_workspace_status` with `path`); in the folder of a Workspace that is off it is told so and to ask you, never to use another Workspace that is on.
- Settings, **AI agents**, **one row per client** - **Connect** adds GrayMoon to that client's own settings for your Windows user (`claude mcp add --scope user`, `~/.codex/config.toml`, `~/.cursor/mcp.json`, and `~/.grok/config.toml` where Grok Build is installed; other servers and settings stay), makes a token and puts it into that client's per-user environment variable (`GRAYMOON_MCP_TOKEN_CLAUDE`, `_CODEX`, `_CURSOR`); the token is never shown. Grok Build and the Cursor app are one row, **Grok Build (Cursor)**, with one token; when Grok Build is installed later, the row asks for **Connect** again, because until then Grok Build uses the entry of Claude Code and would act as Claude Code. One list chooses what the client may do, and the row says it in full: **Look only** reads and changes nothing through GrayMoon; **Work in Features** (recommended, and what a new client starts with) pulls, creates Features and branches and commits in Features without asking, asks you once per Feature before it pushes or opens pull requests and before every merge or risky removal, and never commits in the main checkouts; **Work everywhere on its own** also commits, pushes and opens pull requests in the main checkouts without asking, and still asks before every merge or risky removal. Creating a Feature can publish the name of its parent branch on GitHub, and returning to the default branch can delete a branch there that holds nothing to lose. A client set up before these three choices got the nearest one with the update: only reading stays **Look only**, committing and pushing everywhere is **Work everywhere on its own**, and everything else is **Work in Features**. The list limits GrayMoon's tools, not what an agent runs in its own terminal. The client must be restarted to see its new list of tools. **Replace token** revokes the old one and keeps the choice. **Disconnect** (gray until pointed at) stops it at once and removes the token and the entry. The row shows when the client last connected and as what. Terminals and editors opened before a token was created must be restarted; a tool opened with GrayMoon Desktop's **Open in** always gets the current token.

An agent sees only Workspaces that are on. It reads Workspace and Feature lists, repository state and attention, details, dependency levels and impact, Git Changes (stored state), and pull requests. What it may change depends on the client's choice in Settings (Work in Features for a new client): it can refresh, pull, commit, update dependencies, push, prepare a Workspace, create and repair Features, add repositories to them and open pull requests, each through the same operations as the pages. Removing a Feature, merging a pull request and integrating a Feature's pull requests wait for a person's approval on **Agents**. A client with **Work in Features** commits there by itself after each finished step, one message for all repositories; the push it requests for one Feature, and may do it there only after you approved it on **Agents** and until the time you chose runs out. No tool runs git or a raw Worker command, or takes a file path. A browser page cannot reach the endpoint (any request with an `Origin` header is refused), and it answers only on `127.0.0.1`.

### GrayMoon plugin for AI tools

The GrayMoon plugin holds seven short skills, each a guide for one kind of work (workspace, changes, publish, feature, merge, CI, operation recovery): which GrayMoon tool does the whole job across repositories, what needs you, and what never to do with git instead. It is optional. The MCP server itself tells every connected agent the basic rules, and a skill never lets an agent do more than you chose for it in Settings, AI agents.

GrayMoon shows no install guide for the plugin now: the **Plugin for AI tools** card on Home is hidden. The plugin is the GitHub repository `Jandini/GrayMoon.Skills`; install it with your AI tool's own plugin manager.

- Your AI tool installs, updates and removes the plugin. GrayMoon runs none of these commands, does not check whether the plugin is installed, and a GrayMoon update does not change it.
- When the plugin was written for another version of GrayMoon's tools, the agent tells you whether to update the plugin or GrayMoon. Nothing is blocked.

### Limits and troubleshooting

- One agent call covers many repositories: committing and opening pull requests take a list of repositories and run as one operation on Agents, with a result for each repository. **Update and Push** is one call too; it stops and tells the agent to ask you before it commits on a default branch, and when the synchronized push cannot complete it leaves the update committed and unpushed for you to continue in GrayMoon.
- When an agent asks for something its permission does not cover, GrayMoon names the missing permission and tells the agent to ask you. Change it in Settings, AI agents; a connected client sees new tools after it reconnects, within an hour at most.
- Once a Workspace has Features, an agent must name the Feature (or the main checkouts) for every change; GrayMoon never guesses it from what is selected on screen.
- GrayMoon controls only what an agent asks GrayMoon to do. An agent that can run a shell can still run git or edit files directly; that work does not appear on Agents and no hold stops it. Use the client's own permission settings for that.
- You do not have to tell the agent that you decided. After its other work it waits in an open call to GrayMoon, and when you approve or deny on **Agents** it goes on by itself; the same holds for the end of an operation and for CI. Claude Code and Grok Build (Cursor) can wait up to 30 minutes in one call. Codex ends a call after 5 minutes, so there one call waits 280 seconds, the agent calls again, and its turn stays open. A client that does not support progress messages waits 45 seconds in a call. A shorter tool timeout set in the client itself ends the call earlier; your request stays open in GrayMoon.
- GrayMoon cannot wake an agent that has no open call to it, or whose program is closed. A hold is seen by such an agent the next time it calls GrayMoon.
- A client that reports 401: the token variable was not in its environment. Terminals and editors started before **Connect** made the token do not see it; start them again. **Replace token** and **Disconnect** take effect at once.
- Grok Build asks before each tool call unless its permissions allow `MCPTool(graymoon__*)` (`Mcp(graymoon:*)` in the older Cursor CLI); Settings shows this note until the client has connected. Cursor may show no progress during a long wait.
- Reads answer from GrayMoon's stored state and work without the Worker (they say how fresh it is); every change, and the reads that look into files (Git evidence), need it, and without it they answer that the Worker is unavailable and change nothing.
- Turning the installation switch off refuses every agent at once, also one that waits in an open call, and keeps the grants; operations agents already started keep running until they finish or a person aborts them on Agents. **Disconnect** removes a client's access for good and also stops what it was allowed to do: its running operations are asked to stop (as **Abort** does, so AI work in their scopes is held) and what you had approved for it (commit and push in a Feature, merges) is revoked. A running merge run also checks before every wave that its client still has its access with every capability merge run needs and that the Workspace is still on.
- A Workspace's AI agents switch is stored in `graymoon.json`, which is repository content: anyone who can change that file in the Workspace repository (a pull, a restore, a collaborator's commit) can turn agent access to the Workspace on or off on this computer the next time someone opens that Workspace's **AI agents** tab, which reads it. The installation switch and a client's token are still required.

### Agents

The **Agents** page (in the navigation right after Repositories, in both menus; `/ai-operations`, or `/workspaces/{id}/ai-operations` when opened from a Workspace's navigation, which then stays on that Workspace; in the left navigation while **Let AI agents connect to GrayMoon** is on) shows only what GrayMoon did for agents, never an agent's own thinking or edits. In a Workspace's navigation the item shows a solid red dot while something in that Workspace needs a person (a request to approve, a merge authorization, a request to commit or push in a Feature, a hold or an operation to review after a restart), and a hollow blue ring while AI work in that Workspace only runs or an agent waits there for CI; work in other Workspaces does not light it. In the main navigation the item shows only the solid dot, for every Workspace, and its tooltip names those Workspaces. While an AI agent's operation runs the Worker badge in the top bar turns blue and reads "running". Opened from a Workspace it has the Workspace page header: the Feature selector and its tools, and a search box. Opened from a Workspace, **Recent** shows only that Workspace: the operations of the selected Workspace or Feature and the Workspace-wide ones, without a **Where** column; opened from the left navigation it shows every Workspace with **Where**. The tiles are scoped the same way to the Workspace (all its Features) and name only the Feature, not the Workspace. The search filters only **Recent** (plain words match the client, operation, place, result and details; `client:`, `op:`, `where:` and `result:` match one of them). What needs a person and what runs are tiles in a panel that opens to the left of **Recent** (above it on a narrow window); the grid slides right to make room and takes the width back when nothing is left. Each **Recent** row starts with a colored dot for its result (the result is its tooltip; a running one pulses), and an operation that finishes while the page is open flashes once as one stripe across its row.

A request that waits for your decision also shows as a card in the bottom-right corner of every page, whatever Workspace it is for: what is asked, the Workspace and Feature, the client on the next line and the time left. The close button stays in the top-right corner, closed up and opened. **Review request** opens the full request, the same as on the Agents page, and you approve or deny it there without leaving the page; **Show less** closes it up again. The **x** hides the card in that tab until the tab is reloaded; the request stays on the Agents page and the red dot stays. On an Agents page that lists the request its card is hidden, because the request itself is there, and it shows again when you leave: the **Agents** page of the left navigation lists every Workspace, a Workspace's page only its own, so requests of other Workspaces still show as cards there. A card goes when its request is decided, here or on the Agents page, or when its time runs out. Holds and operations to review have no card.

In GrayMoon.Desktop each new request also shows a Windows notification while GrayMoon is in the tray: what is asked, the Workspace and Feature, and the client. While the window is open, also minimized or behind another window, no notification shows, also not later; the card is in the window, and the red dot stays. The same rule holds for the notifications about the Worker. Clicking it brings GrayMoon to the front on the page it was on, where the request card is; you approve in GrayMoon, not in the notification. A request that was waiting when GrayMoon started is announced once. In Docker there are no Windows notifications.

The tiles stand in three groups, top to bottom: what waits for you (requests, stopped AI work, operations to review), what runs (operations, also while they are cancelled, and agents waiting for CI), and what you allowed (**Revoke**). In each group the newest is on top, whatever its type: by when it was asked, stopped or started, and an approved commit and push by when you approved it. A group without tiles takes no space, and the page never scrolls by itself. After **Approve...**, while the red **Yes, approve** shows, a new tile does not move that tile: it shows directly under it until you confirm or cancel, and then the normal order returns. A tile above it that is decided elsewhere or runs out still moves it up.

The page lists:

- **Waiting for your decision** - a request to remove a Feature or merge a pull request (**Approve...** then **Yes, approve**, or **Deny**), and a merge authorization (**Approve...** / **Deny** while it waits, **Revoke** while it is approved or running). An approval allows that exact request once; if what it showed changed before it runs, nothing runs. The agent that waits for your decision goes on by itself, so you need not write to it. A merge authorization allows one run for 4 hours; once approved its text folds to one line, **What you approved**, under the **Revoke** button. Deny holds AI work in that scope. An agent cannot ask for a merge run while a repository on the merged branch has uncommitted changes: it is told to ask you what to do with them first. In the main checkouts a merge run returns the repositories still on the branch with no pull request and no commits of their own to the default branch level by level, before the next level is updated and pushed; with no pull request open at all, the merge run you authorize only returns the branch to the default branch, lowest level first. A repository with commits but no pull request still blocks it until a pull request is opened.
- **Commit in a Feature** or **Commit and push in a Feature** - a client asks to work in one Feature on its own for a time. The tile shows what GrayMoon knows: the operations, the Workspace, the Feature and its branch, and the repositories GrayMoon may commit to (never a read only one or one on a tag). The agent's note stands below, labelled as written by the agent and not checked. **Allow for** offers 1 hour to 7 days (8 hours unless the agent asked for less), then **Approve...** and **Yes, approve**, or **Deny**, which refuses only this request and holds nothing. A request nobody answers lapses after 30 minutes. An approved one shows until when it is allowed and when it was last used, with **Revoke**; it leaves the page when its time ends. It covers any number of commits, and with push also pushes, pull requests and dependency updates, in that Feature only; it never allows a merge. **Abort** of one of that client's operations in the Feature ends it too, and so does choosing less for the client in Settings; choosing more again does not bring it back. **Revoke** stops nothing that already runs; **Abort** does. It limits and records what is done through GrayMoon; it does not stop an agent that runs git itself.
- **Running** - AI operations with client, scope (a link to it), start time and progress. The tile has one fixed height: the current step's message in up to two lines, then one row of labeled fields (**Level** 5 of 7, **Left** 4:12, **CI** 3 passed, 1 failed, with the failed part in red); a CI wait says in the message how many repositories it still waits for ("Waiting for CI in 2 repositories"), and **CI** appears once a repository has a result; both count only repositories that have CI, and a merge in a Workspace without dependency levels shows no **Level**; a package wait says its count in the message ("Found 3 of 8 packages"), and the time the operation has been running is next to its start time. The row stays empty for a step without them. No repository rows and no SHAs are on the tile: hover the message for the full text and one line per repository (name, pull request, CI state and counts, full SHA), or the **CI** field for the same list. A plain text message that starts with a repository name ("Repo: ...") shows that name in bold. **Abort** asks that exact operation to stop; it shows Cancelling until its work returns, and AI work in its scope is held for every client.
  An agent waiting for CI (`gm_ci` with `wait`) has a **Check CI** tile here too, with the client, the scope, how long it has waited and the **CI** count. It only reads, so the tile has no **Abort**, locks nothing and leaves no row in **Recent**. One agent's repeated or parallel calls for the same Workspace or Feature share one tile, which goes when CI finished or failed, or 30 seconds after the agent stopped asking.
- **Held** - scopes where AI work is stopped, why and by whom. **Resume AI** releases the hold and starts nothing; agents had been told to ask you.
- **To review after a restart** - operations that were running when GrayMoon stopped. Their result is unknown and they were not run again; **Mark reviewed** clears them.
- **Recent** - the last 50 AI operations with their result. When there are none, the grid shows a gray robot with **No AI operations yet** (or **No AI operations here yet** inside a Workspace).

AI work never shows the page's loading overlay and never disables a page: a person can browse Changes, documents and pull requests and switch Features while an agent works. When a person's own action needs the lock an AI operation holds, the action is not started and a card in the bottom-right corner names the agent, its operation (the intent's label) and where it is now (its progress text, such as the level or what it waits for), as plain sentences without quotation marks: Example agent is running Updating and pushing. Now Waiting for CI on level 2, with **View Agents** and **Abort AI operation** (that exact operation); closing the card is waiting. On Repositories, Fetch and Fetch branches lock only the selected context, so AI work in another Feature or the Workspace does not stop them. An agent's push, Update and Push, pull request create and Merge Feature lock only their own context too; AI work that locks the whole Workspace (Merge Workspace, Return to Default, Sync, Pull, Update, Prepare, Create or Repair Feature) still stops them. Nothing is queued or retried. An action that calls an operation without a page job (`IWorkspaceOperationLock.TryStartStructural` / `TryStartContext` from a dialog) still shows its own "already running" message instead of the card.
