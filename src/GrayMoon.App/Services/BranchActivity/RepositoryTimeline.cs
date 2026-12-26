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
        int[] firstEvent, int[] eventPath, int[] eventFrom, byte[] eventKind, byte[] eventNet, int[] rowParent, string[] rowName)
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
        RowParent = rowParent;
        RowName = rowName;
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
    internal int[] RowParent { get; }
    internal string[] RowName { get; }

    public int StepCount => Commits.Length;
    public int RowCount => RowName.Length;
    public int EventCount => EventPath.Length;

    /// <summary>About how many bytes this holds in memory.</summary>
    internal long Weight =>
        1000L + EventCount * 10L + RowName.Sum(n => 40L + n.Length * 2) + Commits.Sum(c => 300L + (c.Subject.Length + c.AuthorName.Length) * 2);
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
        Touch(ref state, hasOldSide ? file.OldBlob : null, file.OldMode);
        state.Blob = file.Kind == GitChangeKind.Deleted ? null : file.NewBlob;
        state.Mode = file.NewMode;
        if (file.Kind == GitChangeKind.Renamed)
        {
            Touch(ref states[from], file.OldBlob, file.OldMode);
            states[from].Blob = null;
        }

        _eventPath.Add(row);
        _eventFrom.Add(from);
        _eventKind.Add((byte)kind);
        _eventNet.Add((byte)state.Net);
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
            [.. _eventPath], [.. _eventFrom], [.. _eventKind], [.. _eventNet], [.. _rowParent], [.. _rowName]);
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
    private static void Touch(ref PathState state, string? oldBlob, string? oldMode)
    {
        if (state.IsTouched)
            return;
        state = new PathState { IsTouched = true, AnchorBlob = oldBlob, AnchorMode = oldMode };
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

        public readonly ActivityNetState Net => (AnchorBlob, Blob) switch
        {
            (null, null) => ActivityNetState.Transient,
            (null, _) => ActivityNetState.Added,
            (_, null) => ActivityNetState.Deleted,
            _ => AnchorBlob == Blob && AnchorMode == Mode ? ActivityNetState.TouchedUnchanged : ActivityNetState.Modified,
        };
    }
}
