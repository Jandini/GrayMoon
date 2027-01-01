using System.Collections.Concurrent;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Counts the lines of new files, which <c>git diff --numstat</c> leaves out, as Git counts them once they are staged. A file is read in blocks to its
/// end, whatever its size. The counts are kept with the size and the write time of their files, so a save of one file does not read the others again.
/// Runs under a read-only <see cref="IRepositoryAccess"/> lease: an open file keeps its folder from being removed.
/// </summary>
internal sealed class NewFileLineCounts(TimeProvider time, IRepositoryAccess? access)
{
    /// <summary>The longest time for the new files of one scan. The scan has its place among the parallel ones for that long.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>A zero byte among the first ones makes a file binary for Git. One after them does not.</summary>
    private const int BytesGitLooksAt = 8_000;

    private const int BlockSize = 128 * 1024;

    /// <summary>
    /// A file saved this short before the count is read again the next time: a second save can get the same write time, which is up to 2 seconds
    /// old on some file systems.
    /// </summary>
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Dictionary<string, Kept>> _kept = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct Kept(GitFileStamp Stamp, int Lines);

    /// <param name="Lines">Null with a <paramref name="Reason"/>.</param>
    /// <param name="Reason">One of <see cref="GitLineStatsReasons"/>.</param>
    /// <param name="Detail">For the log: the file, or how far the count got.</param>
    internal readonly record struct Result(int? Lines, string? Reason, string? Detail);

    /// <summary>Drops the kept counts of a repository.</summary>
    public void Forget(string repoPath) => _kept.TryRemove(GitChangesSnapshotCache.NormalizeKey(repoPath), out _);

    /// <exception cref="PathUnderRemovalException">The folder is being removed.</exception>
    public Result Count(
        string repoPath, IReadOnlyList<GitChangeEntry> changes, RepositoryPathContainment containment, CancellationToken cancellationToken)
    {
        var key = GitChangesSnapshotCache.NormalizeKey(repoPath);
        var files = changes.Where(c => !c.IsTracked && c.WorktreeChange == GitChangeKind.Untracked).ToList();
        if (files.Count == 0)
        {
            _kept.TryRemove(key, out _);
            return new Result(0, null, null);
        }

        using var lease = access is null
            ? null
            : access.TryAcquireShared(repoPath, RepositoryAccessKind.ReadOnly) ?? throw new PathUnderRemovalException(repoPath);
        var known = _kept.GetValueOrDefault(key);
        // Only the files that are new now, so a file that was staged or deleted leaves nothing behind.
        var kept = new Dictionary<string, Kept>(files.Count, StringComparer.Ordinal);
        var settledBefore = (time.GetUtcNow() - Settled).UtcTicks;
        var started = time.GetTimestamp();
        var lines = 0;
        var done = 0;
        string? unread = null;
        var isOver = false;
        byte[]? buffer = null;

        foreach (var file in files)
        {
            if (!MayGoOn())
            {
                isOver = true;
                break;
            }

            try
            {
                if (CountFile(file.Path) is { } count)
                    lines += count;
                else if (!isOver)
                    unread ??= file.Path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unread ??= $"{file.Path}: {ex.Message}";
            }

            if (isOver)
                break;
            done++;
        }

        // What was not reached keeps its older count; it is compared with the file again before it is used.
        if (isOver && known is not null)
        {
            foreach (var file in files.Skip(done))
            {
                if (known.TryGetValue(file.Path, out var older))
                    kept.TryAdd(file.Path, older);
            }
        }

        _kept[key] = kept;
        return isOver ? new Result(null, GitLineStatsReasons.LineCountTimedOut, $"{done} of {files.Count} new files in {Limit.TotalSeconds:0} s")
            : unread is not null ? new Result(null, GitLineStatsReasons.NewFileNotRead, unread)
            : new Result(lines, null, null);

        // Asked before each file and after each block, so neither many files nor a very large one goes past the limit.
        bool MayGoOn()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (lease is { Yield.IsCancellationRequested: true })
                throw new PathUnderRemovalException(repoPath);
            return time.GetElapsedTime(started) < Limit;
        }

        // Null when the file cannot be read, and when the time is over.
        int? CountFile(string path)
        {
            if (GitRepositoryPathValidator.Validate(repoPath, path) is not { IsValid: true, FullPath: { } fullPath })
                return null;
            if (containment.GetFolderEscapeReason(fullPath) is { } folderEscape)
                return folderEscape == RepositoryPathContainment.LeavesThroughLink ? 0 : null;

            var info = new FileInfo(fullPath);
            var attributes = info.Attributes;
            if (attributes == (FileAttributes)(-1))
                return null;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null)
            {
                // Git stores where the link leads to, as one line, and reads no file behind it.
                return containment.GetEscapeReason(fullPath) switch
                {
                    null => 1,
                    RepositoryPathContainment.LeavesThroughLink => 0,
                    _ => null,
                };
            }

            // A repository of its own, which the list has as one folder.
            if (attributes.HasFlag(FileAttributes.Directory))
                return 0;

            var stamp = new GitFileStamp(info.LastWriteTimeUtc.Ticks, info.Length);
            if (known is not null && known.TryGetValue(path, out var before) && before.Stamp == stamp)
            {
                kept[path] = before;
                return before.Lines;
            }

            if (ReadLines(fullPath) is not { } read)
                return null;
            if (stamp.WriteTicks < settledBefore)
                kept[path] = new Kept(stamp, read);
            return read;
        }

        int? ReadLines(string fullPath)
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            buffer ??= new byte[BlockSize];
            var read = stream.ReadAtLeast(buffer, BytesGitLooksAt, throwOnEndOfStream: false);
            if (buffer.AsSpan(0, Math.Min(read, BytesGitLooksAt)).Contains((byte)0))
                return 0;

            var count = 0;
            var last = (byte)'\n';
            while (read > 0)
            {
                count += buffer.AsSpan(0, read).Count((byte)'\n');
                last = buffer[read - 1];
                if (!MayGoOn())
                {
                    isOver = true;
                    return null;
                }

                read = stream.Read(buffer);
            }

            return last == (byte)'\n' ? count : count + 1;
        }
    }
}
