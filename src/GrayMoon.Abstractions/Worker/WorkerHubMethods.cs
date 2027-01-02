namespace GrayMoon.Abstractions.Worker;

/// <summary>
/// SignalR hub method names used between the app and the worker. Use these constants to avoid typos and drift.
/// </summary>
public static class WorkerHubMethods
{
    /// <summary>App → Worker: send a command (requestId, command, args, optional operationId).</summary>
    public const string RequestCommand = "RequestCommand";

    /// <summary>App → Worker: cancel a previously sent command (requestId). Used when the App aborts a background job.</summary>
    public const string CancelCommand = "CancelCommand";

    /// <summary>Worker → App: command completed (requestId, payload).</summary>
    public const string ResponseCommand = "ResponseCommand";

    /// <summary>Worker → App: streaming command line / stdout / stderr (requestId, streamLabel, kind, text). streamLabel drives the UI prefix (repo, workspace, or command).</summary>
    public const string CommandOutput = "CommandOutput";

    /// <summary>Worker → App: repository sync result from hooks (notification).</summary>
    public const string SyncCommand = "SyncCommand";

    /// <summary>Worker → App: report worker SemVer on connect/reconnect.</summary>
    public const string ReportSemVer = "ReportSemVer";

    /// <summary>Worker → App: report worker job queue status (total pending, per-workspace counts).</summary>
    public const string ReportQueueStatus = "ReportQueueStatus";

    /// <summary>Worker to App: report that the Worker install is damaged (reason). Sent once after ReportSemVer; the App then refuses every command except the update and diagnostics.</summary>
    public const string ReportInstallDamage = "ReportInstallDamage";

    /// <summary>App → Worker: request worker self-update (InstallUrl in payload). Allowed even when the Worker version does not match the App, so the payload must stay unchanged.</summary>
    public const string SelfUpdate = "SelfUpdate";

    /// <summary>App → Worker: host diagnostics (Worker, dotnet, git and GitVersion versions) for the Worker page. Allowed even when the Worker version does not match the App.</summary>
    public const string GetHostInfo = "GetHostInfo";

    /// <summary>App → Worker: check configured version files and return per-line staleness (read-only, no file writes).</summary>
    public const string CheckFileVersions = "CheckFileVersions";

    /// <summary>App → Worker: resolve current HEAD commit SHAs for named repositories (read-only, <c>git rev-parse HEAD</c> only).</summary>
    public const string GetHeadCommits = "GetHeadCommits";

    /// <summary>
    /// App → Worker: check whether a local branch has to be published on <c>origin</c>, and publish its name there at a
    /// commit <c>origin</c> already has. Answers with one of <see cref="PublishBranchNameVerdicts"/>.
    /// </summary>
    public const string PublishBranchName = "PublishBranchName";

    /// <summary>
    /// App -> Worker: the parent branch and the base commit of a repository that joins an existing Feature. Fetches one
    /// branch and changes no checkout. A refusal is one of <see cref="ResolveFeatureBaseRefusals"/>.
    /// </summary>
    public const string ResolveFeatureBase = "ResolveFeatureBase";

    /// <summary>App → Worker: for configured .csproj version files, resolve which PackageReference Include name each version-pattern line refers to (read-only, no file writes).</summary>
    public const string ResolveGeneratedPackageReferences = "ResolveGeneratedPackageReferences";

    /// <summary>App -> Worker: the parent branch version at a branch point and whether the commit is on origin/&lt;parent&gt; (read-only: <c>git merge-base --is-ancestor</c>, GitVersion <c>/b /c /nocache</c>).</summary>
    public const string GetGitVersionAtBranchPoint = "GetGitVersionAtBranchPoint";

    /// <summary>Worker → App: an unsolicited Git Changes status snapshot for one repository (watcher-driven or post-mutation refresh).</summary>
    public const string GitChangesSnapshotUpdated = "GitChangesSnapshotUpdated";

    /// <summary>Worker to App: the Git status of one repository could not be read, and no retry is left (<c>GitChangesScanFailedNotification</c>).</summary>
    public const string GitChangesScanFailed = "GitChangesScanFailed";

    /// <summary>App → Worker: list linked worktrees for one repository (<c>git worktree list --porcelain</c>).</summary>
    public const string ListGitWorktrees = "ListGitWorktrees";

    /// <summary>App → Worker: create a Feature linked worktree from a committed HEAD SHA (offline-safe, no <c>--force</c>).</summary>
    public const string CreateGitWorktree = "CreateGitWorktree";

    /// <summary>App → Worker: remove a linked worktree; force only when the request explicitly authorizes it.</summary>
    public const string RemoveGitWorktree = "RemoveGitWorktree";

    /// <summary>App → Worker: report everything removal needs to know about one worktree, checked live (read-only).</summary>
    public const string InspectWorktree = "InspectWorktree";

    /// <summary>App → Worker: delete a removed Feature's leftover folder, or mark it pending deletion when files are still in use.</summary>
    public const string CleanupFeatureFolder = "CleanupFeatureFolder";

    /// <summary>App → Worker: delete every Feature folder marked pending deletion under one Feature storage root (background cleanup).</summary>
    public const string SweepPendingFeatureFolders = "SweepPendingFeatureFolders";

    /// <summary>
    /// App → Worker: hold back (or release) the Checkout syncs of worktrees that were just created. Create Feature
    /// holds them until its version step has ended, so their GitVersion runs do not compete with it.
    /// </summary>
    public const string HoldWorktreeHookSyncs = "HoldWorktreeHookSyncs";

    /// <summary>App → Worker: attach a remote repository to the Workspace root as its working tree (clone into an empty root, or init + fetch + checkout in a non-empty one).</summary>
    public const string AttachWorkspaceRepository = "AttachWorkspaceRepository";

    /// <summary>App → Worker: roll back the Workspace root of a failed restore; deletes only an empty folder or a clean clone of the restored repository.</summary>
    public const string DiscardWorkspaceRoot = "DiscardWorkspaceRoot";

    /// <summary>App → Worker: repositories leave a Workspace; release the Worker's file watchers on their folders and remove the Git hooks GrayMoon installed there. Deletes nothing else.</summary>
    public const string DetachRepositories = "DetachRepositories";

    /// <summary>App → Worker: list the repository folders the Worker holds file watchers on, for one Workspace or for all.</summary>
    public const string GetGitChangesMonitoring = "GetGitChangesMonitoring";

    /// <summary>App -&gt; Worker, read only: commits of the checked-out branch that its parent does not have, with their files, in pages.</summary>
    public const string GetGitBranchHistory = "GetGitBranchHistory";

    /// <summary>App -&gt; Worker, read only: the files that differ between two commits, in pages.</summary>
    public const string CompareGitRevisions = "CompareGitRevisions";

    /// <summary>App -&gt; Worker, read only: both sides of one file between two commits.</summary>
    public const string GetGitRevisionFileDiff = "GetGitRevisionFileDiff";

    /// <summary>App -&gt; Worker, read only: the direct children of a folder in the tree of a commit.</summary>
    public const string GetGitRevisionTree = "GetGitRevisionTree";

    /// <summary>App -&gt; Worker, read only: the bytes of one file as a commit has it; never the file on disk.</summary>
    public const string GetGitRevisionFile = "GetGitRevisionFile";

    /// <summary>App -&gt; Worker, read only: finds symbols of the current code by name in an existing CodeGraph index; never builds one.</summary>
    public const string QueryCodeSymbols = "QueryCodeSymbols";

    /// <summary>App → Worker: list the folders directly under the workspace root (candidates for Import from disk).</summary>
    public const string ListWorkspaceRootFolders = "ListWorkspaceRootFolders";

    /// <summary>App → Worker: read-only look at one folder under the workspace root: its Git repositories, their origins and its Workspace definition file.</summary>
    public const string InspectWorkspaceFolder = "InspectWorkspaceFolder";

    /// <summary>Documents: one page of the markdown catalog of a context root. Never scans.</summary>
    public const string ReadDocumentCatalog = "ReadDocumentCatalog";

    /// <summary>Documents: scans a context root for markdown files and replaces its catalog.</summary>
    public const string ReconcileDocumentCatalog = "ReconcileDocumentCatalog";

    /// <summary>Documents: reads one file by its path relative to the context root.</summary>
    public const string ReadDocumentFile = "ReadDocumentFile";

    /// <summary>App → Worker: write one text file inside a repository working tree (atomic, UTF-8 without BOM, optionally only when the content changed).</summary>
    public const string WriteRepositoryFile = "WriteRepositoryFile";

    /// <summary>App → Worker: whether a personal file in a repository root is tracked or ignored by Git; optionally ignores it through the local Git exclude.</summary>
    public const string PrepareLocalSettingsFile = "PrepareLocalSettingsFile";

    /// <summary>App → Worker: start building a CodeGraph index in a Feature root (the index builds in the background on the Worker).</summary>
    public const string InitCodeGraph = "InitCodeGraph";

    /// <summary>App → Worker: remove the CodeGraph index from a Feature root (<c>codegraph uninit</c>), stopping an index build still running there.</summary>
    public const string UninitCodeGraph = "UninitCodeGraph";

    /// <summary>App → Worker: stream the output of the CodeGraph index build running in a Feature root until it ends or a bounded wait passes; cancelling stops only the watch.</summary>
    public const string WatchCodeGraphInit = "WatchCodeGraphInit";

    /// <summary>App → Worker: read-only, bounded Git evidence for an AI commit message or pull request text, for every repository of one generation.</summary>
    public const string CollectGitEvidence = "CollectGitEvidence";

    /// <summary>
    /// App → Worker: which AI CLIs (Claude, Codex, Grok Build) the Worker's account can run.
    /// The App reads the same probe from <see cref="GetHostInfo"/>; Commit and New Pull Request do not call this.
    /// </summary>
    public const string GetAiProviders = "GetAiProviders";

    /// <summary>App → Worker: one AI CLI call for a complete prepared prompt, run without tools in an empty folder.</summary>
    public const string GenerateAiText = "GenerateAiText";
}
