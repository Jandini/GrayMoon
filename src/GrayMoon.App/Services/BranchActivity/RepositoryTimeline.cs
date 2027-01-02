using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using GrayMoon.App.Models;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>
/// Which stored history a timeline was built from. The stored commits of one source never change, but two sources can
/// have the same commits: a history gets a new generation for a new description, too.
/// </summary>
public readonly record struct TimelineSource(int HistoryId, long Generation);

/// <summary>A commit on the main line of a repository.</summary>
/// <param name="CommittedAtUtc">Null when the commit has no date Git can read.</param>
/// <param name="SideCount">Commits this merge brought in.</param>
public readonly record struct TimelineCommit(
    string Sha, DateTime? CommittedAtUtc, string AuthorName, string Subject, BranchHistoryCommitFlags Flags, int SideCount);

/// <summary>A path the commit changed against its first parent.</summary>
public readonly record struct TimelineFile(
    GitChangeKind Kind, string Path, string? OriginalPath, string? OldMode, string? NewMode, string? OldBlob, string? NewBlob);

/// <summary>
/// The playback of one repository without the others: its steps, its path table and what every step did to every path.
/// Immutable, so projections of different generations share it.
/// </summary>
public sealed class RepositoryTimeline
{
    internal RepositoryTimeline(
        int repositoryId, string name, TimelineSource? source, string? anchorSha, string contentKey, int sideCount, TimelineCommit[] commits, long?[] committedAt, long?[] ownTime, long?[] time,
        int[] firstEvent, int[] eventPath, int[] eventFrom, byte[] eventKind, byte[] eventNet, GitChangeKind[] eventChange, int[] eventOrigin, int[] rowParent, string[] rowName, bool[] rowIsAtStart)
    {
        RepositoryId = repositoryId;
        Name = name;
        Source = source;
        AnchorSha = anchorSha;
        ContentKey = contentKey;
        SideCount = sideCount;
        Commits = commits;
        CommittedAt = committedAt;
        OwnTime = ownTime;
        Time = time;
        FirstEvent = firstEvent;
        EventPath = eventPath;
        EventFrom = eventFrom;
        EventKind = eventKind;
        EventNet = eventNet;
        EventChange = eventChange;
        EventOrigin = eventOrigin;
        RowParent = rowParent;
        RowName = rowName;
        RowIsAtStart = rowIsAtStart;
    }

    public int RepositoryId { get; }
    public string Name { get; }

    /// <summary>Null when nothing is stored.</summary>
    public TimelineSource? Source { get; }

    /// <summary>The commit the first step changes, part of <see cref="ContentKey"/>. Null is the empty tree, or that nothing is stored.</summary>
    public string? AnchorSha { get; }

    /// <summary>A hash of the start, the commits and their files, side commits included. Equal keys mean equal content.</summary>
    internal string ContentKey { get; }

    /// <summary>The commits off the main line, also those that hang on no merge.</summary>
    public int SideCount { get; }

    /// <summary>Step <c>i + 1</c> of the repository is entry <c>i</c>.</summary>
    internal TimelineCommit[] Commits { get; }
    internal long?[] CommittedAt { get; }

    /// <summary>The committer time; a commit without a date has the one of the commit before it. Null while none was known.</summary>
    internal long?[] OwnTime { get; }

    /// <summary>
    /// The highest <see cref="OwnTime"/> up to here: a commit cannot come before its parent, whatever the clocks said.
    /// It depends on nothing after the commit, so a commit that is added later moves no step.
    /// </summary>
    internal long?[] Time { get; }

    /// <summary>Entry <c>i</c> is the first event of commit <c>i</c>; one more entry at the end holds the number of events.</summary>
    internal int[] FirstEvent { get; }
    internal int[] EventPath { get; }
    internal int[] EventFrom { get; }
    internal byte[] EventKind { get; }
    internal byte[] EventNet { get; }

    /// <summary>What Git says of the path after the event when it compares the start with it, without looking for renames.</summary>
    internal GitChangeKind[] EventChange { get; }

    /// <summary>The path at the start that the file after the event comes from, through renames and copies. -1 for a file that began on the branch.</summary>
    internal int[] EventOrigin { get; }
    internal int[] RowParent { get; }
    internal string[] RowName { get; }

    /// <summary>The start has a file at this path. Known only of paths that a commit touched.</summary>
    internal bool[] RowIsAtStart { get; }

    public int StepCount => Commits.Length;
    public int RowCount => RowName.Length;
    public int EventCount => EventPath.Length;

    /// <summary>About how many bytes this holds in memory.</summary>
    internal long Weight =>
        1000L + EventCount * 18L + RowName.Sum(n => 40L + n.Length * 2) + Commits.Sum(c => 300L + (c.Subject.Length + c.AuthorName.Length) * 2);

    /// <summary>The entry of this commit in <see cref="Commits"/>, or -1.</summary>
    internal int IndexOf(string sha) => Array.FindIndex(Commits, c => c.Sha == sha);

    /// <summary>The files that a commit changed against its first parent, as Git listed them.</summary>
    internal List<GitRevisionFileChange> FilesOfCommit(int commit)
    {
        var files = new List<GitRevisionFileChange>(FirstEvent[commit + 1] - FirstEvent[commit]);
        for (var e = FirstEvent[commit]; e < FirstEvent[commit + 1]; e++)
            files.Add(Change(GitKindOf((ActivityEventKind)EventKind[e]), EventPath[e], EventFrom[e]));
        return files;
    }

    /// <summary>
    /// The files that differ between the start and a commit. A file counts as renamed or copied when a commit did it, whatever was written to it since:
    /// Git compares only the two ends, and calls a file that was renamed and then mostly rewritten a deleted and a new one.
    /// </summary>
    internal List<GitRevisionFileChange> FilesUpTo(int commit)
    {
        // The last event of each path; a path that a rename left has none.
        const int Untouched = -1, Left = -2;
        var last = new int[RowCount];
        Array.Fill(last, Untouched);
        for (var e = 0; e < FirstEvent[commit + 1]; e++)
        {
            last[EventPath[e]] = e;
            if (EventKind[e] == (byte)ActivityEventKind.Renamed)
                last[EventFrom[e]] = Left;
        }

        // Asked only of paths that an event touched, and of the source of a copy: the start has that one when nothing touched it.
        bool IsThere(int row) => last[row] == Untouched || last[row] >= 0 && EventNet[last[row]] is not ((byte)ActivityNetState.Deleted or (byte)ActivityNetState.Transient);

        var files = new List<GitRevisionFileChange>();
        var fromElsewhere = new Dictionary<int, List<string>>();
        for (var row = 0; row < last.Length; row++)
        {
            if (last[row] == Untouched || !IsThere(row))
                continue;
            var change = EventChange[last[row]];
            if (change == GitChangeKind.None)
                continue;
            var origin = EventOrigin[last[row]];
            if (change != GitChangeKind.Added || origin < 0)
                files.Add(Change(change, row, -1));
            else if (fromElsewhere.TryGetValue(origin, out var paths))
                paths.Add(PathOf(row));
            else
                fromElsewhere.Add(origin, [PathOf(row)]);
        }

        // One file can be at several paths now. When its own path is empty, the last of them is the file and the others are copies, as Git says it.
        foreach (var (origin, paths) in fromElsewhere)
        {
            paths.Sort(StringComparer.Ordinal);
            for (var i = 0; i < paths.Count; i++)
            {
                files.Add(new GitRevisionFileChange
                {
                    Kind = i == paths.Count - 1 && !IsThere(origin) ? GitChangeKind.Renamed : GitChangeKind.Copied, Path = paths[i], OriginalPath = PathOf(origin),
                });
            }
        }

        for (var row = 0; row < last.Length; row++)
        {
            if (last[row] != Untouched && RowIsAtStart[row] && !IsThere(row) && !fromElsewhere.ContainsKey(row))
                files.Add(Change(GitChangeKind.Deleted, row, -1));
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return files;
    }

    private GitRevisionFileChange Change(GitChangeKind kind, int row, int from) => new() { Kind = kind, Path = PathOf(row), OriginalPath = from < 0 ? null : PathOf(from) };

    private string PathOf(int row)
    {
        var names = new Stack<string>();
        for (; row >= 0; row = RowParent[row])
            names.Push(RowName[row]);
        return string.Join('/', names);
    }

    private static GitChangeKind GitKindOf(ActivityEventKind kind) => kind switch
    {
        ActivityEventKind.Added => GitChangeKind.Added,
        ActivityEventKind.Modified => GitChangeKind.Modified,
        ActivityEventKind.Deleted => GitChangeKind.Deleted,
        ActivityEventKind.Renamed => GitChangeKind.Renamed,
        ActivityEventKind.Copied => GitChangeKind.Copied,
        ActivityEventKind.TypeChanged => GitChangeKind.TypeChanged,
        _ => throw new InvalidOperationException($"A timeline has no change of the kind {kind}."),
    };
}

/// <summary>
/// Builds a <see cref="RepositoryTimeline"/> from the commits of the main line, oldest first: each commit, then its files.
/// The first commit is a change from the anchor, and each one after it from the commit before, so the old side of the
/// first change of a path is what the anchor has there. The side commits are only counted.
/// </summary>
public sealed class RepositoryTimelineBuilder(int repositoryId, string name, TimelineSource? source = null, string? anchorSha = null)
{
    private readonly ContentHash _content = new(anchorSha);
    private int _sideCount;
    private readonly List<TimelineCommit> _commits = [];
    private readonly List<int> _firstEvent = [];
    private readonly List<int> _eventPath = [];
    private readonly List<int> _eventFrom = [];
    private readonly List<byte> _eventKind = [];
    private readonly List<byte> _eventNet = [];
    private readonly List<GitChangeKind> _eventChange = [];
    private readonly List<int> _eventOrigin = [];

    private readonly List<int> _rowParent = [];
    private readonly List<string> _rowName = [];
    private readonly List<PathState> _rowState = [];
    private readonly Dictionary<string, int> _rowOfPath = new(StringComparer.Ordinal);
    private readonly Dictionary<(int Parent, string Name), int> _rowOfSegment = [];

    public void AddCommit(TimelineCommit commit)
    {
        _commits.Add(commit);
        _firstEvent.Add(_eventPath.Count);
        _content.Add("commit", commit.Sha, Text(commit.CommittedAtUtc?.Ticks), commit.AuthorName, commit.Subject, Text((long)commit.Flags), Text(commit.SideCount));
    }

    /// <summary>A commit off the main line, oldest first. Its id says everything else about it, except what a shallow clone cuts off.</summary>
    public void AddSideCommit(string sha, string? mergedBySha, BranchHistoryCommitFlags flags, int fileCount)
    {
        _sideCount++;
        _content.Add("side", sha, mergedBySha, Text((long)flags), Text(fileCount));
    }

    /// <summary>A file of the commit added last.</summary>
    /// <exception cref="InvalidOperationException">The format has no number for the kind.</exception>
    public void AddFile(in TimelineFile file)
    {
        var kind = KindOf(file.Kind);
        _content.Add("file", Text((long)kind), file.Path, file.OriginalPath, file.OldMode, file.NewMode, file.OldBlob, file.NewBlob);
        var from = file.OriginalPath is null ? -1 : RowOf(file.OriginalPath);
        var row = RowOf(file.Path);
        var states = CollectionsMarshal.AsSpan(_rowState);

        // For a rename and a copy the old side is the one of the source: the path itself was not there.
        ref var state = ref states[row];
        var hasOldSide = file.Kind is not (GitChangeKind.Added or GitChangeKind.Renamed or GitChangeKind.Copied);
        Touch(ref state, row, hasOldSide ? file.OldBlob : null, file.OldMode);
        state.Blob = file.Kind == GitChangeKind.Deleted ? null : file.NewBlob;
        state.Mode = file.NewMode;
        if (file.Kind is GitChangeKind.Renamed or GitChangeKind.Copied)
        {
            // The source of a copy can be a path that no commit touched: then the start has it.
            state.Origin = states[from].IsTouched ? states[from].Origin : from;
        }
        else if (file.Kind == GitChangeKind.Added)
        {
            state.Origin = state.AnchorBlob is null ? -1 : row;
        }

        if (file.Kind == GitChangeKind.Renamed)
        {
            Touch(ref states[from], from, file.OldBlob, file.OldMode);
            states[from].Blob = null;
        }

        _eventPath.Add(row);
        _eventFrom.Add(from);
        _eventKind.Add((byte)kind);
        _eventNet.Add((byte)state.Net);
        _eventChange.Add(state.Change);
        _eventOrigin.Add(state.Origin);
    }

    public RepositoryTimeline Build()
    {
        var committedAt = _commits.Select(c => ToUnixSeconds(c.CommittedAtUtc)).ToArray();
        long? last = null;
        var ownTime = Array.ConvertAll(committedAt, own => last = own ?? last);
        long? highest = null;
        var time = Array.ConvertAll(ownTime, own => highest = highest > own ? highest : own);
        return new RepositoryTimeline(
            repositoryId, name, source, anchorSha, _content.ToKey(), _sideCount, [.. _commits], committedAt, ownTime, time, [.. _firstEvent, _eventPath.Count],
            [.. _eventPath], [.. _eventFrom], [.. _eventKind], [.. _eventNet], [.. _eventChange], [.. _eventOrigin],
            [.. _rowParent], [.. _rowName], [.. _rowState.Select(s => s.AnchorBlob is not null)]);
    }

    /// <summary>The numbers of the format are not those of Git's own list, which has kinds that no commit can have.</summary>
    private static ActivityEventKind KindOf(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => ActivityEventKind.Added,
        GitChangeKind.Modified => ActivityEventKind.Modified,
        GitChangeKind.Deleted => ActivityEventKind.Deleted,
        GitChangeKind.Renamed => ActivityEventKind.Renamed,
        GitChangeKind.Copied => ActivityEventKind.Copied,
        GitChangeKind.TypeChanged => ActivityEventKind.TypeChanged,
        _ => throw new InvalidOperationException($"A commit cannot have a change of the kind {kind}."),
    };

    private static string? Text(long? number) => number?.ToString(CultureInfo.InvariantCulture);

    /// <summary>The first change of a path says what the anchor has there.</summary>
    private static void Touch(ref PathState state, int row, string? oldBlob, string? oldMode)
    {
        if (state.IsTouched)
            return;
        state = new PathState { IsTouched = true, AnchorBlob = oldBlob, AnchorMode = oldMode, Origin = oldBlob is null ? -1 : row };
    }

    /// <summary>The database gives a UTC time back without saying that it is one.</summary>
    internal static long? ToUnixSeconds(DateTime? utc) =>
        utc is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToUnixTimeSeconds() : null;

    /// <summary>
    /// The row of a path; new rows for the folders that have none yet, then for the path. Segments are looked up one by
    /// one, so a path of any depth costs no more than its length.
    /// </summary>
    private int RowOf(string path)
    {
        if (_rowOfPath.TryGetValue(path, out var row))
            return row;

        row = -1;
        for (var start = 0; start <= path.Length;)
        {
            var end = path.IndexOf('/', start);
            if (end < 0)
                end = path.Length;
            var parent = row;
            var segment = path[start..end];
            if (!_rowOfSegment.TryGetValue((parent, segment), out row))
            {
                row = _rowName.Count;
                _rowOfSegment.Add((parent, segment), row);
                _rowParent.Add(parent);
                _rowName.Add(segment);
                _rowState.Add(default);
            }

            start = end + 1;
        }

        _rowOfPath.Add(path, row);
        return row;
    }

    /// <summary>Hashes texts with their lengths, so that no two lists of texts look the same.</summary>
    private sealed class ContentHash
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly ArrayBufferWriter<byte> _buffer = new();

        public ContentHash(string? anchorSha) => Add("anchor", anchorSha);

        public void Add(params ReadOnlySpan<string?> texts)
        {
            foreach (var text in texts)
            {
                BinaryPrimitives.WriteInt32LittleEndian(_buffer.GetSpan(sizeof(int)), text?.Length ?? -1);
                _buffer.Advance(sizeof(int));
                // The characters as they are, so that this needs no encoding that could change one.
                _buffer.Write(MemoryMarshal.AsBytes(text.AsSpan()));
            }

            _hash.AppendData(_buffer.WrittenSpan);
            _buffer.ResetWrittenCount();
        }

        public string ToKey() => Convert.ToHexStringLower(_hash.GetCurrentHash());
    }

    /// <summary>What is at a path at the anchor and now. An object that is null is not there.</summary>
    private struct PathState
    {
        public bool IsTouched;
        public string? AnchorBlob;
        public string? AnchorMode;
        public string? Blob;
        public string? Mode;

        /// <summary>The path at the anchor that the file comes from, or -1.</summary>
        public int Origin;

        public readonly ActivityNetState Net => (AnchorBlob, Blob) switch
        {
            (null, null) => ActivityNetState.Transient,
            (null, _) => ActivityNetState.Added,
            (_, null) => ActivityNetState.Deleted,
            _ => AnchorBlob == Blob && AnchorMode == Mode ? ActivityNetState.TouchedUnchanged : ActivityNetState.Modified,
        };

        public readonly GitChangeKind Change => Net switch
        {
            ActivityNetState.Added => GitChangeKind.Added,
            ActivityNetState.Deleted => GitChangeKind.Deleted,
            ActivityNetState.Modified => TypeOf(AnchorMode) == TypeOf(Mode) ? GitChangeKind.Modified : GitChangeKind.TypeChanged,
            _ => GitChangeKind.None,
        };

        /// <summary>A file, a link or a submodule. The rest of the mode is whether the file can be run.</summary>
        private static string? TypeOf(string? mode) => mode is { Length: 6 } ? mode[..3] : mode;
    }
}
