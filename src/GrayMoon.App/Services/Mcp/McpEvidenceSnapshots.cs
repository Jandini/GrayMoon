using System.Security.Cryptography;
using GrayMoon.Application.Ai;
using GrayMoon.Common.Ai;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// One pull request evidence overview an agent received: the index it was cut from and the exact comparison (branches
/// and commits) it describes. Immutable apart from the bytes spent on expansions.
/// </summary>
public sealed class McpEvidenceSnapshot(
    string id,
    int workspaceId,
    int contextId,
    PullRequestEvidenceIndex index,
    IReadOnlyList<PullRequestEvidenceCommits> commits,
    string fingerprint,
    IReadOnlyList<string> omitted,
    DateTimeOffset createdAt)
{
    private int _expandedBytes;
    private int _nextOmitted;

    public string Id { get; } = id;
    public int WorkspaceId { get; } = workspaceId;
    public int ContextId { get; } = contextId;
    public PullRequestEvidenceIndex Index { get; } = index;
    public IReadOnlyList<PullRequestEvidenceCommits> Commits { get; } = commits;
    public string Fingerprint { get; } = fingerprint;

    /// <summary>The ids the overview could not show, most important first: what a cursor expansion walks.</summary>
    public IReadOnlyList<string> Omitted { get; } = omitted;
    public DateTimeOffset CreatedAt { get; } = createdAt;

    public int ExpandedBytes => Volatile.Read(ref _expandedBytes);

    /// <summary>How many of <see cref="Omitted"/> earlier expansions without ids already returned.</summary>
    public int NextOmitted => Volatile.Read(ref _nextOmitted);

    /// <summary>Moves the position of the next expansion without ids from <paramref name="from"/> to <paramref name="to"/>; false when another expansion moved it first.</summary>
    public bool TryAdvance(int from, int to) => Interlocked.CompareExchange(ref _nextOmitted, to, from) == from;

    /// <summary>Spends <paramref name="bytes"/> of the snapshot's expansion budget, or nothing when they do not fit.</summary>
    public bool TrySpend(int bytes, int limit)
    {
        while (true)
        {
            var current = Volatile.Read(ref _expandedBytes);
            if (current + bytes > limit)
                return false;
            if (Interlocked.CompareExchange(ref _expandedBytes, current + bytes, current) == current)
                return true;
        }
    }
}

public enum McpEvidenceLookup
{
    Found,
    Expired,
    ScopeMismatch,
}

/// <summary>
/// The pull request evidence snapshots of this App process, so an agent can expand an overview and bind
/// <c>gm_pull_request_create</c> to the evidence it wrote from. Ids are random (never derived from content), entries live
/// 30 minutes and at most <see cref="MaxSnapshots"/> are kept (the oldest goes first). A snapshot is only ever read in the
/// Workspace and context it was made in. Memory only: an App restart ends every snapshot, which reads as expired.
/// </summary>
public sealed class McpEvidenceSnapshots(TimeProvider timeProvider)
{
    public const int MaxSnapshots = 32;
    public static readonly TimeSpan TimeToLive = TimeSpan.FromMinutes(30);

    /// <summary>Bytes all expansions of one snapshot may return together.</summary>
    public const int MaxExpandedBytes = 256 * 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, McpEvidenceSnapshot> _snapshots = new(StringComparer.Ordinal);

    public McpEvidenceSnapshot Add(
        int workspaceId,
        int contextId,
        PullRequestEvidenceIndex index,
        IReadOnlyList<PullRequestEvidenceCommits> commits,
        string fingerprint,
        IReadOnlyList<string> omitted)
    {
        var snapshot = new McpEvidenceSnapshot(
            "ev-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
            workspaceId, contextId, index, commits, fingerprint, omitted, timeProvider.GetUtcNow());
        lock (_gate)
        {
            Prune();
            _snapshots[snapshot.Id] = snapshot;
            while (_snapshots.Count > MaxSnapshots)
                _snapshots.Remove(_snapshots.Values.OrderBy(s => s.CreatedAt).First().Id);
        }

        return snapshot;
    }

    public (McpEvidenceSnapshot? Snapshot, McpEvidenceLookup Result) Get(string id, int workspaceId, int contextId)
    {
        lock (_gate)
        {
            Prune();
            if (!_snapshots.TryGetValue(id, out var snapshot))
                return (null, McpEvidenceLookup.Expired);
            return snapshot.WorkspaceId == workspaceId && snapshot.ContextId == contextId
                ? (snapshot, McpEvidenceLookup.Found)
                : (null, McpEvidenceLookup.ScopeMismatch);
        }
    }

    private void Prune()
    {
        var now = timeProvider.GetUtcNow();
        foreach (var old in _snapshots.Values.Where(s => now - s.CreatedAt > TimeToLive).Select(s => s.Id).ToList())
            _snapshots.Remove(old);
    }
}
