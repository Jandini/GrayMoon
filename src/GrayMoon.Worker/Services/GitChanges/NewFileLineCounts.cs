using System.Buffers;
using System.Collections.Concurrent;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Counts the lines of new files, which <c>git diff --numstat</c> leaves out, as Git counts them once they are staged. A file is read in blocks to its
/// end, whatever its size. The counts are kept with the size and the write time of their files, so a save of one file does not read the others again.
/// Runs under a read-only <see cref="IRepositoryAccess"/> lease: an open file keeps its folder from being removed.
/// </summary>
/// <param name="open">Opens a file to read it; null for the disk. Only tests give one.</param>
internal sealed class NewFileLineCounts(TimeProvider time, IRepositoryAccess? access, Func<string, Stream>? open = null)
{
    /// <summary>The longest time for the look at the new files of one scan, and from its first place to read on for their content.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long after its begin a count still waits for its first place to read. Who has the places gives them back after <see cref="Limit"/>, so that is
    /// time for two counts before it. With the limit for reading it stays below <see cref="GitChangesOptions.WatcherScanTimeoutSeconds"/>, which ends
    /// the scan without the files.
    /// </summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How many files are read at once, over all repositories. The first read of a file is slow when a virus scanner looks at it, and some of them
    /// together are over sooner.
    /// </summary>
    internal const int MostReads = 4;

    /// <summary>A zero byte among the first ones makes a file binary for Git. One after them does not.</summary>
    private const int BytesGitLooksAt = 8_000;

    private const int BlockSize = 128 * 1024;

    /// <summary>
    /// A file saved this short before the count is read again the next time: a second save can get the same write time, which is up to 2 seconds
    /// old on some file systems.
    /// </summary>
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);

    /// <summary>A file whose read began this soon after the first place and did not end by the limit cannot be counted: the next count would give it no more time.</summary>
    private static readonly TimeSpan HadTheWholeLimit = Limit / 10;

    /// <summary>The content is on a server, and a read or only the opening downloads it. The last two are the recall flags of Windows, which .NET has no names for.</summary>
    private const FileAttributes OnlyOnline = FileAttributes.Offline | (FileAttributes)0x0004_0000 | (FileAttributes)0x0040_0000;

    private readonly Lock _keptGate = new();

    /// <summary>By repository, then by file. A dictionary of files is never changed, only replaced: a count reads it without the lock.</summary>
    private readonly Dictionary<string, Dictionary<string, Kept>> _kept = new(StringComparer.OrdinalIgnoreCase);

    // Lives as long as the Worker, and has no handle to free.
    private readonly SemaphoreSlim _reads = new(MostReads);

    /// <param name="Lines">Null when the file alone takes longer than the limit.</param>
    private readonly record struct Kept(GitFileStamp Stamp, int? Lines);

    /// <param name="Lines">Null with a <paramref name="Reason"/>, and without one when a file had to be read and that was not allowed.</param>
    /// <param name="Reason">One of <see cref="GitLineStatsReasons"/>.</param>
    /// <param name="Detail">For the log: the file, or how far the count got.</param>
    internal readonly record struct Result(int? Lines, string? Reason, string? Detail);

    /// <summary>Drops the kept counts of a repository.</summary>
    public void Forget(string repoPath)
    {
        lock (_keptGate)
            _kept.Remove(GitChangesSnapshotCache.NormalizeKey(repoPath));
    }

    private Dictionary<string, Kept>? KeptOf(string key)
    {
        lock (_keptGate)
            return _kept.GetValueOrDefault(key);
    }

    /// <summary>
    /// Adds what a count has read, and drops the files that it knew at its begin and that are not new any more. What another count of the repository has
    /// stored meanwhile stays: a stage or a commit counts beside a scan.
    /// </summary>
    private void Keep(string key, Dictionary<string, Kept>? known, List<string> files, Dictionary<string, Kept> read)
    {
        var gone = known?.Keys.Except(files, StringComparer.Ordinal).ToList() ?? [];
        if (gone.Count == 0 && read.Count == 0)
            return;

        lock (_keptGate)
        {
            var merged = new Dictionary<string, Kept>(_kept.GetValueOrDefault(key) ?? [], StringComparer.Ordinal);
            foreach (var path in gone)
                merged.Remove(path);
            foreach (var (path, kept) in read)
                merged[path] = kept;
            if (merged.Count == 0)
                _kept.Remove(key);
            else
                _kept[key] = merged;
        }
    }

    internal static bool IsOnlyOnline(FileAttributes attributes) => (attributes & OnlyOnline) != 0;

    /// <param name="mayRead">
    /// False for an answer that somebody waits for: no file is opened, and when the lines of one are not known there is no number and no reason.
    /// </param>
    /// <exception cref="PathUnderRemovalException">The folder is being removed.</exception>
    public async Task<Result> CountAsync(
        string repoPath, IReadOnlyList<GitChangeEntry> changes, RepositoryPathContainment containment, bool mayRead, CancellationToken cancellationToken)
    {
        var key = GitChangesSnapshotCache.NormalizeKey(repoPath);
        var files = changes.Where(c => !c.IsTracked && c.WorktreeChange == GitChangeKind.Untracked).Select(c => c.Path).ToList();
        var known = KeptOf(key);
        if (files.Count == 0)
        {
            Keep(key, known, files, []);
            return new Result(0, null, null);
        }

        using var lease = access is null
            ? null
            : access.TryAcquireShared(repoPath, RepositoryAccessKind.ReadOnly) ?? throw new PathUnderRemovalException(repoPath);
        using var limit = new CancellationTokenSource(Limit, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease?.Yield ?? CancellationToken.None, limit.Token);
        var count = new OneCount(this, repoPath, files, known, limit, stop.Token);
        var result = await count.RunAsync(containment, mayRead);

        // Each file is closed by now.
        cancellationToken.ThrowIfCancellationRequested();
        if (lease is { Yield.IsCancellationRequested: true })
            throw new PathUnderRemovalException(repoPath);

        Keep(key, known, files, count.Read);
        return result;
    }

    /// <summary>
    /// One count of the new files of a repository. First a look at each file, which opens none, then the reads, some at once. The result does not
    /// depend on the order in which they end.
    /// </summary>
    private sealed class OneCount(
        NewFileLineCounts owner, string repoPath, List<string> files, Dictionary<string, Kept>? known, CancellationTokenSource limit, CancellationToken stop)
    {
        private readonly Lock _gate = new();
        private readonly long _started = owner.Time.GetTimestamp();
        private TimeSpan _until = Limit;
        private bool _hasPlace;
        private readonly long _settledBefore = (owner.Time.GetUtcNow() - Settled).UtcTicks;
        private (int Index, string Detail)? _unread;
        private int _lines;
        private int _done;

        /// <summary>The files that this count read to their end, or that take too long.</summary>
        public Dictionary<string, Kept> Read { get; } = new(StringComparer.Ordinal);

        private TimeSpan Elapsed => owner.Time.GetElapsedTime(_started);

        public async Task<Result> RunAsync(RepositoryPathContainment containment, bool mayRead)
        {
            var toRead = new List<(int Index, string FullPath, GitFileStamp Stamp)>();
            var found = LookAtAll(containment, toRead);
            if (found is null && mayRead && toRead.Count > 0 && MayGoOn())
            {
                GoOnUntil(LongestWait);
                // Without the token: who stops the count waits until each file is closed.
                await Parallel.ForEachAsync(
                    toRead, new ParallelOptions { MaxDegreeOfParallelism = MostReads }, async (file, _) => await CountAsync(file.Index, file.FullPath, file.Stamp));
            }

            return found
                ?? (_done == files.Count
                    ? _unread is { } unread ? new Result(null, GitLineStatsReasons.NewFileNotRead, unread.Detail) : new Result(_lines, null, null)
                    : limit.IsCancellationRequested ? TimedOut(toRead.Count > 0 && mayRead && !_hasPlace && _until == LongestWait
                        ? $"no place to read {toRead.Count} of {files.Count} new files in {LongestWait.TotalSeconds:0} s"
                        : $"{_done} of {files.Count} new files in {Limit.TotalSeconds:0} s")
                    : default);
        }

        private static Result TimedOut(string detail) => new(null, GitLineStatsReasons.LineCountTimedOut, detail);

        /// <summary>Asked before each file and after each block, so neither many files nor a very large one goes past the limit.</summary>
        private bool MayGoOn()
        {
            if (stop.IsCancellationRequested)
                return false;
            if (Elapsed < _until)
                return true;
            limit.Cancel();
            return false;
        }

        /// <param name="until">A time after the begin of the count.</param>
        private void GoOnUntil(TimeSpan until)
        {
            _until = until;
            var left = until - Elapsed;
            limit.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }

        /// <summary>The time to read begins with the first place. The other repositories had it until then.</summary>
        /// <returns>Whether this read has nearly all of that time.</returns>
        private bool BeginRead()
        {
            lock (_gate)
            {
                if (!_hasPlace)
                {
                    _hasPlace = true;
                    GoOnUntil(Elapsed + Limit);
                }

                return Elapsed <= _until - Limit + HadTheWholeLimit;
            }
        }

        /// <summary>Adds the files whose lines are known and lists the others. A result when a file has no number: then the others do not matter and none is read.</summary>
        private Result? LookAtAll(RepositoryPathContainment containment, List<(int Index, string FullPath, GitFileStamp Stamp)> toRead)
        {
            for (var index = 0; index < files.Count && MayGoOn(); index++)
            {
                var path = files[index];
                int? lines;
                try
                {
                    lines = LinesWithoutContent(path, containment, out var info);
                    if (info is not null)
                    {
                        var stamp = new GitFileStamp(info.LastWriteTimeUtc.Ticks, info.Length);
                        if (known is not null && known.TryGetValue(path, out var before) && before.Stamp == stamp)
                        {
                            if (before.Lines is null)
                                return TimedOut($"{path}: longer than {Limit.TotalSeconds:0} s, and not saved since");
                            lines = before.Lines;
                        }
                        else if (IsOnlyOnline(info.Attributes))
                        {
                            return new Result(null, GitLineStatsReasons.NewFileNotRead, $"{path}: only online");
                        }
                        else
                        {
                            toRead.Add((index, info.FullName, stamp));
                            continue;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new Result(null, GitLineStatsReasons.NewFileNotRead, $"{path}: {ex.Message}");
                }

                if (lines is null)
                    return new Result(null, GitLineStatsReasons.NewFileNotRead, path);
                _lines += lines.Value;
                _done++;
            }

            return null;
        }

        /// <summary>The lines of what is no file to read; null when it cannot be read, or with <paramref name="file"/> when its content decides.</summary>
        private int? LinesWithoutContent(string path, RepositoryPathContainment containment, out FileInfo? file)
        {
            file = null;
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

            file = info;
            return null;
        }

        private async Task CountAsync(int index, string fullPath, GitFileStamp stamp)
        {
            if (stop.IsCancellationRequested)
                return;

            int? lines = null;
            string? error = null;
            var beganEarly = false;
            try
            {
                // Other repositories can have all the places.
                await owner._reads.WaitAsync(stop);
                try
                {
                    ThrowWhenOver();
                    beganEarly = BeginRead();
                    lines = await ReadLinesAsync(fullPath);
                }
                finally
                {
                    owner._reads.Release();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                if (!beganEarly || !limit.IsCancellationRequested)
                    return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
            }

            lock (_gate)
            {
                if (error is null && stamp.WriteTicks < _settledBefore)
                    Read[files[index]] = new Kept(stamp, lines);
                if (error is not null && (_unread is not { } first || index < first.Index))
                    _unread = (index, $"{files[index]}: {error}");
                if (error is null && lines is null)
                    return;
                _lines += lines ?? 0;
                _done++;
            }
        }

        private void ThrowWhenOver()
        {
            if (!MayGoOn())
                throw new OperationCanceledException(stop);
        }

        private async Task<int> ReadLinesAsync(string fullPath)
        {
            await using var stream = owner.Open(fullPath);
            var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
            try
            {
                var read = await stream.ReadAtLeastAsync(buffer, BytesGitLooksAt, throwOnEndOfStream: false, stop);
                if (buffer.AsSpan(0, Math.Min(read, BytesGitLooksAt)).Contains((byte)0))
                    return 0;

                var count = 0;
                var last = (byte)'\n';
                while (read > 0)
                {
                    count += buffer.AsSpan(0, read).Count((byte)'\n');
                    last = buffer[read - 1];
                    ThrowWhenOver();
                    read = await stream.ReadAsync(buffer, stop);
                }

                return last == (byte)'\n' ? count : count + 1;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private TimeProvider Time => time;

    // Asynchronous, so that the end of the count also ends a read that the disk or a server does not answer.
    private Stream Open(string fullPath) =>
        open?.Invoke(fullPath) ?? new FileStream(fullPath, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete, BufferSize = 0, Options = FileOptions.Asynchronous,
        });
}
