using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Mcp;

/// <summary>One agent waiting for the CI of one context through <c>gm_ci</c>, as the Agents page shows it.</summary>
public sealed record McpCiWaitView(int GrantId, string ClientLabel, int WorkspaceId, int ContextId, DateTimeOffset StartedAt, OperationProgress Progress);

/// <summary>
/// The CI waits of agents that go on now, so the Agents page and its dot do not look idle while an agent waits. A wait
/// is a read, not an operation: it takes no lock, cannot be aborted and is never written to the journal. Kept in memory.
/// <para>
/// One entry per client and context: calls made in parallel share it, and a wait that ended while CI still ran stays
/// for <see cref="NextCallGrace"/>, because the agent is told to call again. Any other end removes it at once.
/// </para>
/// <para>
/// It also remembers, for longer than an entry, since when a commit has no CI run, so the time a client waits for one
/// goes on in its next call (<see cref="WithoutRunSince"/>).
/// </para>
/// </summary>
public sealed class McpCiWaits(TimeProvider clock) : IDisposable
{
    /// <summary>How long an entry outlives a call that answered "pending": the time an agent needs to call again.</summary>
    internal static readonly TimeSpan NextCallGrace = TimeSpan.FromSeconds(30);

    /// <summary>How long a client waits for the CI run of one commit to start.</summary>
    internal static readonly TimeSpan RunStartLimit = TimeSpan.FromMinutes(5);

    /// <summary>How long after its last read a commit without a run is remembered.</summary>
    internal static readonly TimeSpan WithoutRunMemory = TimeSpan.FromMinutes(30);

    private readonly object _gate = new();
    private readonly Dictionary<(int GrantId, int ContextId), Entry> _entries = [];

    /// <summary>The commits without a run: when that was read first and last.</summary>
    private readonly Dictionary<(int GrantId, int ContextId, int RepositoryId, string Commit), (DateTimeOffset First, DateTimeOffset Last)> _withoutRun = [];

    private sealed class Entry(McpCaller caller, int workspaceId, int contextId, DateTimeOffset startedAt)
    {
        public readonly SortedDictionary<string, OperationRepositoryProgress> Rows = new(StringComparer.OrdinalIgnoreCase);
        public int Calls;
        public ITimer? Expiry;

        public McpCiWaitView View { get; private set; } = new(caller.GrantId, McpClients.NameOf(caller.ClientId), workspaceId, contextId, startedAt,
            OperationProgress.WaitingForChecks(null, startedAt, null, []));

        /// <summary>Takes the rows into the report; false when it says the same as before.</summary>
        public bool Refresh()
        {
            var next = OperationProgress.WaitingForChecks(null, View.StartedAt, null, [.. Rows.Values]);
            if (next.SameAs(View.Progress))
                return false;
            View = View with { Progress = next };
            return true;
        }
    }

    /// <summary>
    /// Raised outside the lock, on any thread, when a wait starts or ends or a repository's CI changed; never for a poll
    /// that found nothing new.
    /// </summary>
    public event Action? Changed;

    /// <summary>The waits that go on now, oldest first.</summary>
    public IReadOnlyList<McpCiWaitView> List()
    {
        lock (_gate)
            return [.. _entries.Values.Select(e => e.View).OrderBy(v => v.StartedAt)];
    }

    /// <summary>Shows a call's wait until the returned value is disposed.</summary>
    public Call Begin(McpCaller caller, int workspaceId, int contextId, IEnumerable<OperationRepositoryProgress> repositories)
    {
        var key = (caller.GrantId, contextId);
        bool changed;
        lock (_gate)
        {
            changed = !_entries.TryGetValue(key, out var entry);
            if (entry is null)
                _entries[key] = entry = new Entry(caller, workspaceId, contextId, clock.GetUtcNow());
            entry.Calls++;
            entry.Expiry?.Dispose();
            entry.Expiry = null;
            changed |= Apply(entry, repositories);
        }

        if (changed)
            Changed?.Invoke();
        return new Call(this, key);
    }

    /// <summary>
    /// When this client first read that CI has no run for the commit. <paramref name="readAt"/> is this read, which is the
    /// first one when nothing is remembered. Each read also drops what was last read longer ago than
    /// <see cref="WithoutRunMemory"/>, of every client.
    /// </summary>
    public DateTimeOffset WithoutRunSince(int grantId, int contextId, int repositoryId, string commit, DateTimeOffset readAt)
    {
        var key = (grantId, contextId, repositoryId, commit);
        lock (_gate)
        {
            foreach (var (old, times) in _withoutRun)
            {
                if (readAt - times.Last >= WithoutRunMemory)
                    _withoutRun.Remove(old);
            }

            var first = _withoutRun.TryGetValue(key, out var known) ? known.First : readAt;
            _withoutRun[key] = (first, readAt);
            return first;
        }
    }

    /// <summary>A run of the commit started, so there is nothing left to count.</summary>
    public void RunStarted(int grantId, int contextId, int repositoryId, string commit)
    {
        lock (_gate)
            _withoutRun.Remove((grantId, contextId, repositoryId, commit));
    }

    private static bool Apply(Entry entry, IEnumerable<OperationRepositoryProgress> repositories)
    {
        foreach (var row in repositories)
            entry.Rows[row.Name] = row;
        return entry.Refresh();
    }

    private void Report((int, int) key, IEnumerable<OperationRepositoryProgress> repositories)
    {
        bool changed;
        lock (_gate)
            changed = _entries.TryGetValue(key, out var entry) && Apply(entry, repositories);
        if (changed)
            Changed?.Invoke();
    }

    private void End((int, int) key, bool callsAgain)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry) || --entry.Calls > 0)
                return;
            if (callsAgain)
            {
                entry.Expiry = clock.CreateTimer(_ => Expire(key, entry), null, NextCallGrace, Timeout.InfiniteTimeSpan);
                return;
            }

            _entries.Remove(key);
        }

        Changed?.Invoke();
    }

    private void Expire((int, int) key, Entry entry)
    {
        lock (_gate)
        {
            // A call that began while the timer fired took the entry over (it cleared Expiry).
            if (entry.Expiry is null || entry.Calls > 0 || !_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
                return;
            entry.Expiry.Dispose();
            _entries.Remove(key);
        }

        Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
                entry.Expiry?.Dispose();
            _entries.Clear();
            _withoutRun.Clear();
        }
    }

    /// <summary>One <c>gm_ci</c> call that waits. Disposing it ends its part of the wait, also when the call failed or was cancelled.</summary>
    public sealed class Call(McpCiWaits owner, (int, int) key) : IDisposable
    {
        private bool _callsAgain;
        private bool _ended;

        public void Report(IEnumerable<OperationRepositoryProgress> repositories) => owner.Report(key, repositories);

        /// <summary>The answer says "pending: call again", so the wait stays shown for a moment after this call.</summary>
        public void ExpectNextCall() => _callsAgain = true;

        public void Dispose()
        {
            if (_ended)
                return;
            _ended = true;
            owner.End(key, _callsAgain);
        }
    }
}
