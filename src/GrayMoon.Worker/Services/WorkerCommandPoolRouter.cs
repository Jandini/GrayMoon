using GrayMoon.Abstractions.Worker;

namespace GrayMoon.Worker.Services;

/// <summary>The Worker job pools. Each is a bounded queue drained by its own hosted service.</summary>
public enum WorkerCommandPool
{
    Main,
    Read,
    Diff,
    Ai,
    CodeSymbol,
}

/// <summary>Chooses the pool for a command by name. Everything not listed here runs on the main pool.</summary>
public static class WorkerCommandPoolRouter
{
    /// <summary>Commands that only read repository state (never touch the index or working tree) and can
    /// run on the dedicated read pool instead of queuing behind long-running writes.</summary>
    private static readonly HashSet<string> ReadOnlyCommands =
        ["GetGitChangeStatus", "EnsureGitChangesWatchers", WorkerHubMethods.ListGitWorktrees, WorkerHubMethods.InspectWorktree,
         WorkerHubMethods.GetGitChangesMonitoring, WorkerHubMethods.ListWorkspaceRootFolders, WorkerHubMethods.InspectWorkspaceFolder,
         // A scan of a context root for markdown files: long, and it never touches a working tree or an index. Not
         // on the main pool, whose queue status disables the Workspace's actions while it has work.
         WorkerHubMethods.ReconcileDocumentCatalog,
         // Branch Activity: the history of one repository each, read in the background.
         WorkerHubMethods.GetGitBranchHistory];

    /// <summary>Short reads that someone is waiting for get their own dedicated pool, separate from
    /// <see cref="ReadOnlyCommands"/>, so they never queue behind a workspace status rescan (which can fan out many
    /// GetGitChangeStatus calls) or any other command: opening a diff, and the two file reads of the version-file
    /// check, which the App waits for each time it applies hook syncs. Those two take milliseconds, but waited up
    /// to 7.5 s on the main pool behind a GitVersion run and up to 45 s on the read pool behind status scans and
    /// worktree inspections of 16 to 26 s each (logs of 2026-11-25, rounds 2 and 3).</summary>
    private static readonly HashSet<string> DiffCommands =
        ["GetGitFileDiff", WorkerHubMethods.CheckFileVersions, WorkerHubMethods.ResolveGeneratedPackageReferences,
         // Changes a flag in memory. On the main pool a release would wait behind the very work it is meant to follow.
         WorkerHubMethods.HoldWorktreeHookSyncs,
         // Documents: a page of the catalog and one file, both short reads the page waits for.
         WorkerHubMethods.ReadDocumentCatalog, WorkerHubMethods.ReadDocumentFile,
         // Branch Activity: reads of Git objects that the page waits for.
         WorkerHubMethods.CompareGitRevisions, WorkerHubMethods.GetGitRevisionFileDiff, WorkerHubMethods.GetGitRevisionTree,
         WorkerHubMethods.GetGitRevisionFile];

    /// <summary>AI commands: bounded read-only Git evidence and one provider CLI process per generation. They get
    /// their own pool so a long CLI run never holds a main-pool slot (Sync, push, Update, hook syncs) or a read-pool
    /// slot (status scans).</summary>
    private static readonly HashSet<string> AiCommands =
        [WorkerHubMethods.CollectGitEvidence, WorkerHubMethods.GenerateAiText, WorkerHubMethods.GetAiProviders];

    public static WorkerCommandPool Resolve(string command)
    {
        // Several processes that compare the whole Workspace with its index, for up to a minute: one at a time, and
        // never in a slot that a diff or the version-file check of a hook sync waits for.
        if (command == WorkerHubMethods.QueryCodeSymbols)
            return WorkerCommandPool.CodeSymbol;
        if (DiffCommands.Contains(command))
            return WorkerCommandPool.Diff;
        if (ReadOnlyCommands.Contains(command))
            return WorkerCommandPool.Read;
        if (AiCommands.Contains(command))
            return WorkerCommandPool.Ai;
        return WorkerCommandPool.Main;
    }
}
