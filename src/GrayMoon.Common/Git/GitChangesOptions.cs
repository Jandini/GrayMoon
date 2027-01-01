namespace GrayMoon.Common.Git;

/// <summary>Bounded-concurrency and debounce tuning for the Git Changes feature. Configurable.</summary>
// The properties are settable, not init-only: the Worker is a Native AOT exe whose generated configuration binder
// skips init-only properties without an error (WorkerOptionsBindingTests).
public sealed class GitChangesOptions
{
    /// <summary>
    /// Single shared concurrency bound for every repository-level batch operation in the Git Changes
    /// feature - status scans (background sweep, on-open warm-up, manual Refresh), stage/unstage/commit
    /// fan-out, and diff loads all gate on this one value rather than each carrying its own hard-coded
    /// limit. Default 8.
    /// </summary>
    public int MaxParallelRepositoryOperations { get; set; } = 8;

    /// <summary>Debounce window after a watcher event before running an authoritative status scan.</summary>
    public int WatcherDebounceMilliseconds { get; set; } = 400;

    /// <summary>
    /// The longest a watcher event waits for its status scan when other events keep extending the debounce window
    /// (a build that writes all the time). Counted from the first event that no scan has seen. Default 2000.
    /// </summary>
    public int WatcherLongestWaitMilliseconds { get; set; } = 2000;

    /// <summary>
    /// Bound for one watcher-driven status scan (the fire-and-forget path from <c>MarkDirty</c>). Keeps a
    /// hung owning scan from pinning the per-repository refresh tracker forever even when App CancelCommand
    /// never reaches it. Individual git processes still have their own <c>GitProcessOptions</c> timeouts;
    /// this is the outer budget for the whole scan loop. Default 120.
    /// </summary>
    public int WatcherScanTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Delays before each retry of a failed or timed-out watcher-driven status scan, in order; after the last
    /// entry the Worker stops retrying until the next watcher event or App scan. Empty disables retries.
    /// Default 5, 30, 120.
    /// </summary>
    public int[] WatcherScanRetryDelaysSeconds { get; set; } = [5, 30, 120];

    /// <summary>Idle time with no renewing operation before a repository's watcher lease is disposed.</summary>
    public int WatcherIdleGraceMinutes { get; set; } = 10;

    /// <summary>
    /// How often the Git-free watcher keeper (not the browser page) renews the Worker-side watchers of every
    /// context of every active workspace. Must stay comfortably below
    /// <see cref="WatcherIdleGraceMinutes"/> or leases would expire between sweeps. Default 3.
    /// An active workspace is any GrayMoon circuit currently on a <c>/workspaces/{id}/...</c> route
    /// (plus the configured workspace activity grace after leaving).
    /// </summary>
    public int WatcherRenewalIntervalMinutes { get; set; } = 3;

    /// <summary>
    /// How long a workspace stays "active" (and therefore in scope for background monitoring) after its
    /// last GrayMoon circuit leaves any <c>/workspaces/{id}/...</c> page or disconnects. Kept just under
    /// <see cref="WatcherIdleGraceMinutes"/> so the App stops renewing a workspace slightly before its
    /// Worker-side watcher leases would idle out anyway. Default 8.
    /// </summary>
    public int WorkspaceActivityGraceMinutes { get; set; } = 8;

    /// <summary>
    /// When false (the cutover default), Git Changes snapshots are written only to the context tables.
    /// Set true to also write the legacy special-Workspace tables. Rollback is turning this back on.
    /// </summary>
    public bool WriteLegacyGitChangesTables { get; set; }

    /// <summary>
    /// Internal hydration switch only (not a product inventory cap). At or below this total entry count
    /// the Changes page uses today's single-shot full hydration and default expand. Above it, summary-first
    /// open + lazy folder pages. Tuned from M0 (~1.5–2K is where full-circuit reload storms hurt). Default 1_500.
    /// </summary>
    public int FullHydrationMaxEntries { get; set; } = 1_500;

    /// <summary>
    /// Rows fetched per request when expanding a folder or paging the virtualizer in large mode.
    /// Scroll/expand continues until the prefix is exhausted. Default 200.
    /// </summary>
    public int TreePageSize { get; set; } = 200;

    /// <summary>
    /// Depth of folder summaries computed at persist time for Layer A badges. Reserved for Phase 3: nothing
    /// reads it yet. Default 2.
    /// </summary>
    public int FolderRollupDepth { get; set; } = 2;

    /// <summary>
    /// Soft bound on retained flattened tree rows in large mode (evict collapsed page caches).
    /// Must stay at least <see cref="TreePageSize"/> plus overscan. Default 500.
    /// </summary>
    public int CircuitVisibleRowBudget { get; set; } = 500;

    /// <summary>
    /// Per-repo paths inlined on one Worker→App SignalR message before chunked transfer (Phase 4).
    /// Placeholder until a byte budget is chosen from M0. Default 2_000.
    /// </summary>
    public int SnapshotPathsInlineMax { get; set; } = 2_000;

    /// <summary>
    /// Most changed paths one status scan may report. A scan above it (typically a clone still checking out its working
    /// tree, where every file not yet written shows as changed) is reported as a failed scan with error code
    /// <c>TooManyChanges</c> instead of being cached and sent: a Worker-to-App message beyond SignalR
    /// <c>MaximumReceiveMessageSize</c> (10 MB) makes the server close the connection, which put the Worker offline in a loop.
    /// Default 15_000.
    /// </summary>
    public int MaxChangesPerSnapshot { get; set; } = 15_000;

    /// <summary>Whether a scan with this many changed paths is refused (<see cref="MaxChangesPerSnapshot"/>).</summary>
    public bool IsAboveSnapshotLimit(int changes) => MaxChangesPerSnapshot > 0 && changes > MaxChangesPerSnapshot;

    /// <summary>Timeout for one <c>EnsureGitChangesWatchers</c> call. Default 30 seconds.</summary>
    public int WatcherEnsureTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// How often each active context is audited with a real status scan (the repair path for a change a watcher
    /// missed). The watcher keepalive never depends on it. Default 5.
    /// </summary>
    public int WatcherAuditIntervalMinutes { get; set; } = 5;

    /// <summary>Upper bound for one audit scan of one context. Default 900 seconds.</summary>
    public int WatcherAuditTimeoutSeconds { get; set; } = 900;

    /// <summary>Contexts audited at the same time across all workspaces. Default 2.</summary>
    public int WatcherAuditMaxParallelContexts { get; set; } = 2;

    /// <summary>Contexts renewed at the same time by one keeper tick. Default 4.</summary>
    public int WatcherKeeperMaxParallelContexts { get; set; } = 4;

    /// <summary>True when <paramref name="totalEntries"/> should use summary-first + lazy pages.</summary>
    public bool UseLargeHydration(int totalEntries) =>
        totalEntries > Math.Max(0, FullHydrationMaxEntries);
}
