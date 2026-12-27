using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Reads the <see cref="GitFileStamp"/> of the files of a scan: one metadata query for each, and no file is opened. Runs under a
/// read-only <see cref="IRepositoryAccess"/> lease, because the scan holds none after its git process ended.
/// </summary>
internal static class GitFileStamps
{
    /// <returns>The entries with their stamps, and how many files the file system refused to say anything about.</returns>
    /// <exception cref="PathUnderRemovalException">The folder is being removed.</exception>
    public static (IReadOnlyList<GitChangeEntry> Changes, int Refused) Add(
        string repoPath, IReadOnlyList<GitChangeEntry> changes, IRepositoryAccess? access, CancellationToken cancellationToken)
    {
        if (changes.Count == 0 || GitChangePaths.Count(changes) > GitChangePaths.MostListed)
            return (changes, 0);

        IRepositoryAccessLease? lease = null;
        if (access is not null)
            lease = access.TryAcquireShared(repoPath, RepositoryAccessKind.ReadOnly) ?? throw new PathUnderRemovalException(repoPath);
        using (lease)
        {
            var refused = 0;
            var containment = new RepositoryPathContainment(repoPath);
            var stamped = new List<GitChangeEntry>(changes.Count);
            foreach (var entry in changes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (lease is { Yield.IsCancellationRequested: true })
                    throw new PathUnderRemovalException(repoPath);

                GitFileStamp? stamp = null;
                // Git for Windows lists the files below a junction. One that leads somewhere else has no stamp.
                if (HasFile(entry)
                    && GitRepositoryPathValidator.Validate(repoPath, entry.Path) is { IsValid: true, FullPath: { } fullPath }
                    && containment.GetFolderEscapeReason(fullPath) is null)
                {
                    try
                    {
                        stamp = Of(fullPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        refused++;
                    }
                }

                stamped.Add(stamp is null ? entry : entry with { Stamp = stamp });
            }

            return (stamped, refused);
        }
    }

    /// <summary>
    /// A path deleted in the index can still be in the folder; that file has an entry of its own. In a conflict the same letters say
    /// which side deleted it, so there only the disk knows.
    /// </summary>
    private static bool HasFile(GitChangeEntry entry) =>
        !entry.IsSubmodule
        && (entry.IsConflicted
            || (entry.WorktreeChange != GitChangeKind.Deleted
                && (entry.IndexChange, entry.WorktreeChange) != (GitChangeKind.Deleted, GitChangeKind.None)));

    /// <summary>Of the file itself. For a symbolic link that is the link and not what it leads to.</summary>
    internal static GitFileStamp? Of(string fullPath)
    {
        var info = new FileInfo(fullPath);
        var attributes = info.Attributes;
        if (attributes == (FileAttributes)(-1))
            return null;
        if (!attributes.HasFlag(FileAttributes.Directory))
            return new GitFileStamp(info.LastWriteTimeUtc.Ticks, info.Length);

        // Git has a link to a folder as a file. A real folder is only in a scan when it is a repository of its own.
        return attributes.HasFlag(FileAttributes.ReparsePoint) ? new GitFileStamp(info.LastWriteTimeUtc.Ticks, 0) : null;
    }
}
