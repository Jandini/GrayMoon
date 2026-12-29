using System.Globalization;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>What can be said about the uncommitted files of a repository now. The names are in the answer to the browser too.</summary>
public enum BranchActivityPendingState
{
    /// <summary>The stored list is current.</summary>
    Known,

    /// <summary>The number is known, and there are too many to draw (<see cref="PendingFiles.StatesOf"/>). The list is not given.</summary>
    TooMany,

    /// <summary>Never scanned, the last scan failed, or nobody can scan now.</summary>
    Unknown,

    /// <summary>There is no working tree in this context, and so no list: <see cref="PendingFilesReader"/> gives null.</summary>
    NoCheckout,
}

/// <summary>The rules for the uncommitted files that <see cref="BranchActivityBridge"/> and <see cref="PendingFilesReader"/> have in common.</summary>
public static class PendingFiles
{
    /// <summary>Also the limit up to which the Worker reads the stamps.</summary>
    public const int MostPerRepository = GitChangePaths.MostListed;
    public const int MostPerContext = 6000;

    /// <summary>
    /// The version of a list as the browser gets it: a text of digits. The Worker counts in ticks since the year 1, and a number in JavaScript
    /// cannot tell two of those apart.
    /// </summary>
    public static string? ToBrowserVersion(long? version) => version?.ToString(CultureInfo.InvariantCulture);

    public static BranchActivityMonitoring MonitoringOf(int contextId, IWorkspaceGitChangesMonitoringPause pause, IWorkerBridge worker) =>
        pause.IsPaused(contextId) ? BranchActivityMonitoring.Paused
        : worker.GetUnavailableReason() is not null ? BranchActivityMonitoring.WorkerAway
        : BranchActivityMonitoring.Active;

    /// <summary>
    /// The state of every repository of a context. When all lists together are too long, the shortest ones are given for as long as they fit.
    /// </summary>
    /// <param name="counts">Every repository of the context, with null when its number is not known. Which of those has no checkout is not asked here.</param>
    public static IReadOnlyDictionary<int, BranchActivityPendingState> StatesOf(IEnumerable<(int RepositoryId, int? Count)> counts)
    {
        var states = new Dictionary<int, BranchActivityPendingState>();
        var sum = 0L;
        foreach (var (repositoryId, count) in counts.OrderBy(c => c.Count).ThenBy(c => c.RepositoryId))
        {
            sum += count ?? 0;
            states[repositoryId] = count is null ? BranchActivityPendingState.Unknown
                : count > MostPerRepository || sum > MostPerContext ? BranchActivityPendingState.TooMany
                : BranchActivityPendingState.Known;
        }

        return states;
    }
}

/// <summary>Reads the stored list of uncommitted files of one repository. The database only, never the Worker.</summary>
public sealed class PendingFilesReader(
    IDbContextFactory<AppDbContext> dbContextFactory, IWorkspaceGitChangesMonitoringPause pause, IWorkerBridge worker,
    WorkspaceGitChangesListening listening)
{
    /// <summary>Null when the context is not in the Workspace, or the repository has no checkout in it.</summary>
    public async Task<ActivityPendingFiles?> ReadAsync(int workspaceId, int contextId, int repositoryId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var scans = await (
            from link in FeatureMembership.WithHistory(db, new WorkspaceFeatureContextId(contextId))
            where db.WorkspaceFeatureContexts.Any(c => c.WorkspaceFeatureContextId == contextId && c.WorkspaceId == workspaceId)
            join status in db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == contextId)
                on link.WorkspaceRepositoryId equals status.WorkspaceRepositoryId into statuses
            from scan in statuses.DefaultIfEmpty()
            select new
            {
                link.RepositoryId,
                link.WorkspaceRepositoryId,
                IsNotCloned = db.WorkspaceRepositoryContextStates.Any(s => s.WorkspaceFeatureContextId == contextId
                    && s.WorkspaceRepositoryId == link.WorkspaceRepositoryId
                    && s.SyncStatus == RepoSyncStatus.NotCloned),
                IsScanned = scan != null && scan.LastErrorCode == null,
                PathCount = scan == null || scan.LastErrorCode != null ? null : scan.PathCount,
                ContentVersion = scan == null ? null : scan.ContentVersion,
                HeadCommit = scan == null ? null : scan.HeadCommit,
                SnapshotVersion = scan == null ? (long?)null : scan.SnapshotVersion,
            })
            .ToListAsync(cancellationToken);
        // A good scan counts also when the last sync found no checkout: a person can have cloned it since.
        if (scans.Find(s => s.RepositoryId == repositoryId) is not { } asked || (asked.IsNotCloned && !asked.IsScanned))
            return null;

        var isCurrent = PendingFiles.MonitoringOf(contextId, pause, worker) == BranchActivityMonitoring.Active;
        ActivityPendingFiles Answer(int? count, long? version, long? snapshotVersion, string? head, IReadOnlyList<StoredFile> files)
        {
            // The number of this repository can be from the second read: another scan can have been stored since the first one.
            var state = PendingFiles.StatesOf(scans.Select(s => (s.RepositoryId, s.RepositoryId == repositoryId ? count : s.PathCount)))[repositoryId];
            return new ActivityPendingFiles
            {
                ContextId = contextId,
                RepositoryId = repositoryId,
                State = state.ToString(),
                Version = PendingFiles.ToBrowserVersion(version),
                Gap = listening.GapOf(contextId, repositoryId, snapshotVersion),
                HeadSha = head,
                Count = count,
                Entries = state == BranchActivityPendingState.Known
                    ? [.. files.GroupBy(f => f.Path, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => ToEntry([.. g]))]
                    : null,
            };
        }

        var withoutFiles = Answer(isCurrent ? asked.PathCount : null, asked.ContentVersion, asked.SnapshotVersion, asked.HeadCommit, []);
        if (withoutFiles.Entries is null)
            return withoutFiles;

        // One statement, so that the version, the commit and the files are of the same scan. The first row has the scan also without files.
        var rows = await (
            from scan in db.WorkspaceGitContextRepositoryStatuses.AsNoTracking()
            where scan.WorkspaceFeatureContextId == contextId && scan.WorkspaceRepositoryId == asked.WorkspaceRepositoryId
            // Too many files join with nothing. The condition is a part of the key because SQLite has no other way for it.
            join entry in db.WorkspaceGitContextChangeEntries.AsNoTracking()
                on new { scan.WorkspaceFeatureContextId, scan.WorkspaceRepositoryId, IsGiven = scan.PathCount <= PendingFiles.MostPerRepository }
                equals new { entry.WorkspaceFeatureContextId, entry.WorkspaceRepositoryId, IsGiven = true } into files
            from file in files.DefaultIfEmpty()
            select new
            {
                scan.ContentVersion,
                scan.HeadCommit,
                scan.LastErrorCode,
                scan.PathCount,
                scan.SnapshotVersion,
                File = file == null ? null : new StoredFile(file.Path, file.OriginalPath, file.IndexChange, file.WorktreeChange, file.IsConflicted, file.FileWriteTicks, file.FileLength),
            })
            .ToListAsync(cancellationToken);
        var row = rows.FirstOrDefault();
        return Answer(row is { LastErrorCode: null } ? row.PathCount : null, row?.ContentVersion, row?.SnapshotVersion, row?.HeadCommit, [.. rows.Select(r => r.File).OfType<StoredFile>()]);
    }

    /// <param name="files">One, or two when the file was deleted in the index and is still in the folder.</param>
    private static ActivityPendingEntry ToEntry(IReadOnlyList<StoredFile> files)
    {
        var isConflicted = files.Any(f => f.IsConflicted);
        var index = files.Select(f => f.Index).FirstOrDefault(k => k != GitChangeKind.None);
        var worktree = files.Select(f => f.Worktree).FirstOrDefault(k => k != GitChangeKind.None);
        return new ActivityPendingEntry(
            files[0].Path, files.Select(f => f.OriginalPath).FirstOrDefault(p => p is not null), KindOf(index, worktree, isConflicted),
            IsStaged: index != GitChangeKind.None, IsChanged: worktree != GitChangeKind.None, isConflicted,
            files.Select(f => f.Stamp).FirstOrDefault(s => s is not null));
    }

    /// <summary>One letter for the path, compared with the last commit.</summary>
    private static string KindOf(GitChangeKind index, GitChangeKind worktree, bool isConflicted) => (index, worktree) switch
    {
        (GitChangeKind.Deleted, GitChangeKind.Deleted) => "D",
        _ when isConflicted => "M",
        // Deleted in the index and still there: the last commit has the path too.
        (GitChangeKind.Deleted, GitChangeKind.Untracked) => "M",
        // Staged as new, so a commit adds it. Also when the file was deleted in the folder since: that is not staged.
        (GitChangeKind.Added, _) => "A",
        (GitChangeKind.Renamed, _) => "R",
        (GitChangeKind.Copied, _) => "C",
        (_, GitChangeKind.None) => Letter(index),
        _ => Letter(worktree),
    };

    private static string Letter(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added or GitChangeKind.Untracked => "A",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed => "R",
        GitChangeKind.Copied => "C",
        GitChangeKind.TypeChanged => "T",
        _ => "M",
    };

    private sealed record StoredFile(string Path, string? OriginalPath, GitChangeKind Index, GitChangeKind Worktree, bool IsConflicted, long? WriteTicks, long? Length)
    {
        public string? Stamp => WriteTicks is null || Length is null ? null : string.Create(CultureInfo.InvariantCulture, $"{WriteTicks}-{Length}");
    }
}
