using System.ComponentModel;
using GrayMoon.Worker.Abstractions;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Watches one repository's working tree and relevant <c>.git</c> metadata paths, raising
/// <see cref="Changed"/> as an invalidation hint only - the caller must always re-run an authoritative
/// git status scan, never reconstruct state from the watcher event itself. Working-tree events also raise
/// <see cref="Observed"/> with a UTC receipt timestamp for coverage metadata; <c>.git</c> metadata only
/// invalidates and is not recorded as a normal file observation.
/// </summary>
public sealed class GitRepositoryWatcher : IDisposable, IReleasable, IRepositoryAccessObserver
{
    private static readonly string[] RelevantGitMetadataNames =
    [
        "index", "HEAD", "packed-refs", "MERGE_HEAD", "CHERRY_PICK_HEAD", "rebase-merge", "rebase-apply",
        // A repository in the reftable format keeps HEAD, the branches and their logs in tables that this file lists.
        "tables.list",
    ];

    private readonly string _repoPath;
    private readonly ILogger _logger;
    private FileSystemWatcher? _workTreeWatcher;
    private FileSystemWatcher? _gitDirWatcher;

    // In the parent folder, while the watched folder is gone or has no git folder: reports that it goes and that it comes back.
    private FileSystemWatcher? _returnWatcher;

    // Under the lifecycle lock. An error that a watcher reports from inside its own start is kept for that start.
    private readonly WatcherRestartLimit _restarts;
    private bool _isStarting;
    private Exception? _startError;

    // A linked worktree keeps its branch in the git folder it shares with the other worktrees of its repository.
    private readonly GitCommonFolderWatchers _commonFolders;
    private GitCommonFolderWatchers.Subscription? _commonFolder;
    private volatile GitFolders _folders = new(null, null);
    private bool _disposed;

    // Removals in progress strictly beneath this repository (it is an ancestor of a folder being deleted). While any is
    // open, events are ignored instead of reported or restarting the watcher mid-delete; one full refresh follows.
    private int _pausedBy;
    private volatile bool _missedWhilePaused;

    // Immediate child directories that are themselves Git working trees (nested repository or submodule).
    // A nested .git is a physical boundary, so events below such a directory never belong to this repository.
    // The set is treated as immutable and replaced wholesale on refresh, so event threads never see a half-built set.
    private volatile HashSet<string> _nestedRepoRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="commonFolders">Shared by all watchers of a process, so that the worktrees of a repository need one handle together.</param>
    public GitRepositoryWatcher(string repoPath, ILogger logger, GitCommonFolderWatchers? commonFolders = null)
    {
        _commonFolders = commonFolders ?? new GitCommonFolderWatchers(logger);
        _restarts = new WatcherRestartLimit(_commonFolders.Time);
        _repoPath = repoPath;
        _logger = logger;
        lock (_lifecycleLock)
        {
            Restart_NoLock();
        }
    }

    /// <summary>Invalidation hint - a relevant path changed. Never carries enough information to update
    /// state directly; the source of truth is always a fresh git status scan.</summary>
    public event Action? Changed;

    /// <summary>Working-tree filesystem observation (UTC receipt time + path/kind). Supplementary metadata
    /// only - does not replace <see cref="Changed"/> and must not drive Git state.</summary>
    public event Action<GitRepositoryObservedChange>? Observed;

    /// <summary>The watcher overflowed or failed and was recreated; callers should treat the current
    /// snapshot as potentially stale and trigger a full refresh.</summary>
    public event Action? Overflowed;

    /// <summary>What kept this repository from being watched or read is gone: its folder is back, it has another git
    /// folder, or a renewal repaired the watcher. The snapshot is stale, and scans that failed before say nothing about the next one.</summary>
    public event Action? Recovered;

    /// <summary>True while the work-tree OS watcher exists and is raising events. Diagnostic only.</summary>
    public bool IsWorkTreeWatching => _workTreeWatcher is { EnableRaisingEvents: true };

    /// <summary>True while the <c>.git</c> metadata OS watcher exists and is raising events. Diagnostic only.</summary>
    public bool IsMetadataWatching => _gitDirWatcher is { EnableRaisingEvents: true };

    /// <summary>Why no metadata watcher is running (null when it is). A linked worktree has a <c>.git</c> file, not a directory.</summary>
    public string? MetadataWatcherSkipReason { get; private set; }

    /// <summary>True while the folder is gone and its parent is watched for its return, which raises <see cref="Recovered"/>.</summary>
    internal bool IsWaitingForReturn => _returnWatcher is not null && !IsWorkTreeWatching;

    /// <summary>
    /// True when every OS watcher this repository needs is running: the work tree and, when the repository has a
    /// readable git metadata directory, that directory and the one it shares with other worktrees too. This is
    /// what an entry's health means; an entry whose watcher failed to start or restart is degraded and must not be reported as watched.
    /// </summary>
    public bool IsHealthy =>
        !_disposed && IsWorkTreeWatching && (_folders.Git is null || IsMetadataWatching) && _commonFolder is null or { IsWatching: true };

    // Larger than the 8 KB default so a burst (checkout, build output) is less likely to overflow the buffer.
    internal const int WatcherBufferBytes = 64 * 1024;

    /// <summary>
    /// Finds the directory holding this repository's index, HEAD and ref markers. A normal checkout has a
    /// <c>.git</c> directory; a linked worktree has a <c>.git</c> file whose <c>gitdir:</c> line names a
    /// per-worktree directory inside the main repository's <c>.git/worktrees</c>. Internal for unit tests.
    /// </summary>
    internal static string? ResolveGitMetadataDirectory(string repoPath, out string? skipReason)
    {
        skipReason = null;
        var dotGit = Path.Combine(repoPath, ".git");
        if (Directory.Exists(dotGit))
        {
            return dotGit;
        }

        if (!File.Exists(dotGit))
        {
            skipReason = ".git not found";
            return null;
        }

        try
        {
            foreach (var line in ReadShared(dotGit).Split('\n'))
            {
                const string prefix = "gitdir:";
                if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var target = line[prefix.Length..].Trim();
                var resolved = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(repoPath, target));
                if (Directory.Exists(resolved))
                {
                    return resolved;
                }

                skipReason = $".git file points to a missing directory ({resolved})";
                return null;
            }

            skipReason = ".git file has no gitdir line";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            skipReason = $".git file is unreadable ({ex.GetType().Name})";
        }

        return null;
    }

    /// <summary>
    /// The git directory that <paramref name="gitDir"/> shares its branches with (its <c>commondir</c> file); null for a
    /// normal checkout, which has them in its own.
    /// </summary>
    private static string? ResolveCommonDirectory(string gitDir)
    {
        try
        {
            var pointer = Path.Combine(gitDir, "commondir");
            if (!File.Exists(pointer) || ReadShared(pointer).Trim() is not { Length: > 0 } target)
            {
                return null;
            }

            var resolved = Path.GetFullPath(Path.Combine(gitDir, target));
            return Directory.Exists(resolved) ? resolved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Being written: its next event, or the next renewal, looks again.
            return null;
        }
    }

    /// <summary>Reads a small file of git without keeping git from replacing it meanwhile.</summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Caller holds <see cref="_lifecycleLock"/> and has disposed the watchers before.</summary>
    private void Start_NoLock()
    {
        _isStarting = true;
        _startError = null;
        try
        {
            RefreshNestedRepoRoots();
            _workTreeWatcher = new FileSystemWatcher(_repoPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size,
                InternalBufferSize = WatcherBufferBytes,
            };
            _workTreeWatcher.Changed += OnWorkTreeChanged;
            _workTreeWatcher.Created += OnWorkTreeCreated;
            _workTreeWatcher.Deleted += OnWorkTreeDeleted;
            _workTreeWatcher.Renamed += OnWorkTreeRenamed;
            _workTreeWatcher.Error += OnError;
            Enable_NoLock(_workTreeWatcher);

            // Each watcher runs before what it reports is read, so a worktree that is just being created is not missed.
            var gitDir = ResolveGitMetadataDirectory(_repoPath, out var skipReason);
            MetadataWatcherSkipReason = skipReason;
            if (gitDir is not null)
            {
                _gitDirWatcher = new FileSystemWatcher(gitDir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    InternalBufferSize = WatcherBufferBytes,
                };
                _gitDirWatcher.Changed += OnGitMetadataEvent;
                _gitDirWatcher.Created += OnGitMetadataEvent;
                _gitDirWatcher.Deleted += OnGitMetadataEvent;
                _gitDirWatcher.Renamed += OnGitMetadataEvent;
                _gitDirWatcher.Error += OnError;
                Enable_NoLock(_gitDirWatcher);
            }

            var commonDir = gitDir is null ? null : ResolveCommonDirectory(gitDir);
            _folders = new GitFolders(gitDir, commonDir);
            if (commonDir is not null)
            {
                _commonFolder = _commonFolders.Subscribe(commonDir, OnSharedRefsEvent, OnSharedRefsMissed);
            }

            _logger.LogInformation(
                "[GCDiag] git watcher started for {RepoPath}: workTree={WorkTree} metadata={Metadata} metadataSkipReason={SkipReason} commonFolder={CommonFolder}",
                _repoPath, IsWorkTreeWatching, IsMetadataWatching, MetadataWatcherSkipReason, _commonFolder?.IsWatching);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GCDiag] Failed to start git repository watcher for {RepoPath}; the entry is degraded until a renewal recovers it", _repoPath);
            // Leave nothing half-started: health is derived from the OS watchers, and a partial set would look watched.
            DisposeWatchers();
        }
        finally
        {
            _isStarting = false;
        }
    }

    private void Enable_NoLock(FileSystemWatcher watcher)
    {
        _commonFolders.Enable(watcher);
        if (_startError is { } error)
        {
            throw new IOException($"The watcher of {watcher.Path} failed while it was started.", error);
        }
    }

    /// <summary>
    /// Restarts the OS watchers when they are not healthy (a failed start or a failed restart after an error).
    /// Returns whether the watcher is healthy afterwards. A restart can miss changes, so a successful recovery
    /// raises <see cref="Recovered"/> and the caller treats the current snapshot as stale.
    /// </summary>
    public bool TryRecover()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (IsHealthy)
            {
                return true;
            }

            Restart_NoLock();
        }

        var healthy = IsHealthy;
        _logger.Log(
            healthy ? LogLevel.Information : LogLevel.Warning,
            "[GCDiag] git watcher recovery for {RepoPath}: healthy={Healthy}",
            _repoPath, healthy);
        if (healthy)
        {
            Recovered?.Invoke();
        }

        return healthy;
    }

    /// <summary>
    /// Restarts the watchers when the git folder of this repository is not the one they were started for: the folder became
    /// a worktree after it was watched, or its <c>.git</c> file points somewhere else now. Returns whether it did.
    /// What happened before is unseen, so <see cref="Recovered"/> is raised, or <see cref="Overflowed"/> when no git folder is watched afterwards.
    /// </summary>
    public bool FollowGitFolder() => FollowGitFolder(deletedIn: null);

    /// <param name="deletedIn">The work-tree watcher that reported that <c>.git</c> was deleted; null when something else asks.</param>
    private bool FollowGitFolder(object? deletedIn)
    {
        bool hasGitFolder;
        lock (_lifecycleLock)
        {
            if (_disposed || !IsWorkTreeWatching)
            {
                return false;
            }

            var gitDir = ResolveGitMetadataDirectory(_repoPath, out _);
            var folders = new GitFolders(gitDir, gitDir is null ? null : ResolveCommonDirectory(gitDir));
            // A pointer that is there but cannot be read now is being written. Its next event comes here again.
            var isBeingWritten = gitDir is null
                ? Path.Exists(Path.Combine(_repoPath, ".git"))
                : folders.Common is null && File.Exists(Path.Combine(gitDir, "commondir")) && gitDir == _folders.Git;
            // The .git that is watched was deleted and there is one again. It can be in another folder at the same path, and only this tells:
            // Linux raises no error for a folder that went.
            var isReplaced = deletedIn is not null && ReferenceEquals(deletedIn, _workTreeWatcher)
                && _folders.Git is not null && Path.Exists(Path.Combine(_repoPath, ".git"));
            if (!isReplaced && (folders == _folders || isBeingWritten))
            {
                return false;
            }

            Restart_NoLock();
            // What counts is what the restart found: the .git file can be the first thing that goes when the whole folder is removed, and it
            // can be back since it was looked for above.
            hasGitFolder = WaitForReturn_NoLock() || IsWatchingGitFolder;
        }

        (hasGitFolder ? Recovered : Overflowed)?.Invoke();
        return true;
    }

    /// <summary>Caller holds <see cref="_lifecycleLock"/>.</summary>
    /// <remarks>
    /// Linux raises nothing when a watched folder is removed. What a removal always deletes is <c>.git</c>, and that can be long before
    /// the folder itself goes. So a folder without a git folder is watched from its parent too, which reports it on every system. That
    /// starts before the folder is watched: it cannot go unseen in between.
    /// </remarks>
    private void Restart_NoLock()
    {
        DisposeWatchers();
        var wasWaiting = _returnWatcher is not null;
        if (!wasWaiting && Directory.Exists(_repoPath) && ResolveGitMetadataDirectory(_repoPath, out _) is null)
        {
            WatchParent_NoLock();
        }

        Start_NoLock();
        if (IsWorkTreeWatching ? _folders.Git is not null : !wasWaiting)
        {
            StopWaitingForReturn_NoLock();
        }
    }

    private readonly object _lifecycleLock = new();

    private bool IsWatchingGitFolder => IsWorkTreeWatching && _folders.Git is not null;

    /// <summary>The git directory of the work tree, and the one it shares with other worktrees when that is another one.</summary>
    private sealed record GitFolders(string? Git, string? Common);

    private void OnWorkTreeChanged(object sender, FileSystemEventArgs e) =>
        HandleWorkTreeEvent(sender, e, GitRepositoryObservedChangeKind.Changed, oldPath: null);

    private void OnWorkTreeCreated(object sender, FileSystemEventArgs e) =>
        HandleWorkTreeEvent(sender, e, GitRepositoryObservedChangeKind.Created, oldPath: null);

    private void OnWorkTreeDeleted(object sender, FileSystemEventArgs e) =>
        HandleWorkTreeEvent(sender, e, GitRepositoryObservedChangeKind.Deleted, oldPath: null);

    private void OnWorkTreeRenamed(object sender, RenamedEventArgs e) =>
        HandleWorkTreeEvent(sender, e, GitRepositoryObservedChangeKind.Renamed, oldPath: e.OldFullPath);

    /// <summary>
    /// Classifies a work-tree FS event into an observation (or null when ignored). Internal for unit tests
    /// without depending on live FileSystemWatcher event counts.
    /// </summary>
    internal static GitRepositoryObservedChange? TryCreateWorkTreeObservation(
        string fullPath,
        GitRepositoryObservedChangeKind kind,
        DateTimeOffset observedAt,
        string? oldPath,
        IReadOnlyCollection<string>? nestedRepoRoots = null,
        string? repositoryRoot = null)
    {
        if (IsUnderGitDirectory(fullPath))
        {
            return null;
        }

        // The Documents index lives in the context root and is Git-ignored. A write there is never a change of the
        // repository, and reporting it would start a git status after every catalog write. Only the folder directly
        // under the watched repository is the cache: a Feature's files all lie below a folder of the same name.
        if (repositoryRoot is not null && Documents.DocumentCatalogPaths.IsUnderCacheFolder(repositoryRoot, fullPath))
        {
            return null;
        }

        if (IsUnderNestedRepository(fullPath, nestedRepoRoots))
        {
            return null;
        }

        return new GitRepositoryObservedChange
        {
            ObservedAt = observedAt,
            Path = fullPath,
            Kind = kind,
            OldPath = oldPath,
        };
    }

    private void HandleWorkTreeEvent(object sender, FileSystemEventArgs e, GitRepositoryObservedChangeKind kind, string? oldPath)
    {
        if (Volatile.Read(ref _pausedBy) > 0)
        {
            _missedWhilePaused = true;
            return;
        }

        if (kind != GitRepositoryObservedChangeKind.Changed && AffectsNestedRepoSet(e.FullPath))
        {
            RefreshNestedRepoRoots();
        }

        if (string.Equals(Path.GetFileName(e.FullPath), ".git", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(e.FullPath) is { } parent
            && IsSamePath(parent, _repoPath))
        {
            FollowGitFolder(kind == GitRepositoryObservedChangeKind.Deleted ? sender : null);
            return;
        }

        var observation = TryCreateWorkTreeObservation(e.FullPath, kind, DateTimeOffset.UtcNow, oldPath, _nestedRepoRoots, _repoPath);
        if (observation is null)
        {
            return;
        }

        Changed?.Invoke();
        Observed?.Invoke(observation);
    }

    /// <summary>The current set of nested repository roots (full paths). Internal for unit tests.</summary>
    internal IReadOnlyCollection<string> NestedRepoRoots => _nestedRepoRoots;

    /// <summary>Recomputes the nested repository roots from the immediate child directories of the watched repository.</summary>
    internal void RefreshNestedRepoRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var child in Directory.EnumerateDirectories(_repoPath))
            {
                if (WorkerRepositoryPaths.HasGitMetadata(child))
                {
                    roots.Add(Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not enumerate nested repositories under {RepoPath}", _repoPath);
        }

        _nestedRepoRoots = roots;
    }

    // True for an immediate child directory of the watched repository, or for the .git entry directly inside one
    // (git init / git clone create the folder first and its .git moments later).
    private bool AffectsNestedRepoSet(string fullPath)
    {
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null)
        {
            return false;
        }

        if (IsSamePath(parent, _repoPath))
        {
            return true;
        }

        return string.Equals(Path.GetFileName(fullPath), ".git", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(parent) is { } grandParent
            && IsSamePath(grandParent, _repoPath);
    }

    private static bool IsSamePath(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsUnderNestedRepository(string fullPath, IReadOnlyCollection<string>? nestedRepoRoots)
    {
        if (nestedRepoRoots is null || nestedRepoRoots.Count == 0)
        {
            return false;
        }

        var separator = Path.DirectorySeparatorChar;
        foreach (var root in nestedRepoRoots)
        {
            if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
                || fullPath.StartsWith(root + separator, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnderGitDirectory(string fullPath)
    {
        var separator = Path.DirectorySeparatorChar;
        return fullPath.Contains($"{separator}.git{separator}", StringComparison.OrdinalIgnoreCase)
            || fullPath.EndsWith($"{separator}.git", StringComparison.OrdinalIgnoreCase);
    }

    private void OnGitMetadataEvent(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _pausedBy) > 0)
        {
            _missedWhilePaused = true;
            return;
        }

        if (e.Name is { } relative)
        {
            // The worktrees of this repository keep their own index and HEAD in here. They have watchers of their own.
            // The log of a ref is written with the ref.
            if (IsBelow(relative, "worktrees") || IsBelow(relative, Path.Combine("logs", "refs")))
            {
                return;
            }

            // Of the branches only the own one matters to the status: the others belong to worktrees, a fetch or a push.
            if (IsBelow(relative, "refs"))
            {
                if (BranchOf(relative) is { } branch && IsCheckedOut(branch))
                {
                    Changed?.Invoke();
                }

                return;
            }
        }

        var name = Path.GetFileName(e.FullPath);
        if (string.Equals(name, "commondir", StringComparison.OrdinalIgnoreCase))
        {
            FollowGitFolder();
            return;
        }

        var parentDirectoryName = Path.GetFileName(Path.GetDirectoryName(e.FullPath) ?? string.Empty);

        var isRelevant =
            RelevantGitMetadataNames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            RelevantGitMetadataNames.Contains(parentDirectoryName, StringComparer.OrdinalIgnoreCase);

        if (isRelevant)
        {
            // Metadata noise still invalidates status; it is not a working-tree file observation.
            Changed?.Invoke();
        }
    }

    private static bool IsBelow(string relative, string folder) =>
        relative.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>The full name of the branch whose file this is, relative to the git folder; null when it is not a branch.</summary>
    internal static string? BranchOf(string relative)
    {
        var name = relative.Replace('\\', '/');
        return name.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
            ? name
            : null;
    }

    /// <summary>Something changed in the folder that holds the branches of all worktrees of this repository.</summary>
    /// <param name="branch">The full name of the ref; null when it can be any of them.</param>
    private void OnSharedRefsEvent(string? branch)
    {
        if (_disposed)
        {
            return;
        }

        if (Volatile.Read(ref _pausedBy) > 0)
        {
            _missedWhilePaused = true;
            return;
        }

        if (branch is null || IsCheckedOut(branch))
        {
            Changed?.Invoke();
        }
    }

    private void OnSharedRefsMissed()
    {
        if (!_disposed)
        {
            Overflowed?.Invoke();
        }
    }

    // Read for every event: which branch counts changes with every checkout.
    private bool IsCheckedOut(string branch)
    {
        if (_folders.Git is not { } gitDir)
        {
            return false;
        }

        try
        {
            const string prefix = "ref:";
            var head = ReadShared(Path.Combine(gitDir, "HEAD")).Trim();
            return head.StartsWith(prefix, StringComparison.Ordinal)
                && string.Equals(head[prefix.Length..].Trim(), branch, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // The worktree is being removed.
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not known, and the status scan finds out.
            _logger.LogDebug(ex, "Could not read HEAD of {RepoPath}; a change of {Branch} counts as its own", _repoPath, branch);
            return true;
        }
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        var error = e.GetException();
        var isBack = false;
        WatcherErrorAction action;
        lock (_lifecycleLock)
        {
            // An error of a watcher that was replaced meanwhile says nothing about the ones that run now.
            if (_disposed || (!ReferenceEquals(sender, _workTreeWatcher) && !ReferenceEquals(sender, _gitDirWatcher)))
            {
                return;
            }

            if (_isStarting)
            {
                // Raised inside the start, on Linux when the limit of watches is reached: the start fails.
                _startError = error;
                return;
            }

            if (Volatile.Read(ref _pausedBy) > 0)
            {
                // A delete beneath this folder overflows the buffer by design. Keep the watcher; resume reports it.
                _missedWhilePaused = true;
                return;
            }

            action = _restarts.Decide(error);
            if (action == WatcherErrorAction.KeepRunning)
            {
                // What is kept from events: one that was lost can have been a nested repository, or the git folder (below).
                RefreshNestedRepoRoots();
            }
            else
            {
                _logger.LogWarning(error, "[GCDiag] Git repository watcher overflow/failure for {RepoPath}", _repoPath);
                if (action == WatcherErrorAction.Restart)
                {
                    var before = _folders;
                    Restart_NoLock();
                    isBack = WaitForReturn_NoLock();
                    if (!isBack && IsWatchingGitFolder)
                    {
                        // The folder, or its git folder, went and is back before the loss was handled. Nobody else reports that: the
                        // watchers that would have are stopped now.
                        var hasOtherGitFolder = _folders != before;
                        if (hasOtherGitFolder)
                        {
                            _restarts.Reset();
                        }

                        isBack = hasOtherGitFolder || IsOfDeletedFolder(error);
                    }
                }
                else
                {
                    DisposeWatchers();
                    if (!Directory.Exists(_repoPath))
                    {
                        isBack = WaitForReturn_NoLock();
                    }
                }

                _logger.Log(
                    IsWorkTreeWatching ? LogLevel.Information : LogLevel.Warning,
                    "[GCDiag] git watcher after error for {RepoPath}: workTreeWatching={WorkTree}",
                    _repoPath, IsWorkTreeWatching);
            }
        }

        if (action == WatcherErrorAction.KeepRunning && FollowGitFolder())
        {
            return;
        }

        // Reported after the restart, whatever its outcome: a scan that began before it could miss what nobody watched.
        (isBack ? Recovered : Overflowed)?.Invoke();
    }

    /// <summary>
    /// Windows ends the watch of a folder that is deleted with "access denied". It says nothing about the folder that is at the path now,
    /// and a system that refuses a watch again and again reports the same, so it does not start the count of failures over.
    /// </summary>
    private static bool IsOfDeletedFolder(Exception error) => OperatingSystem.IsWindows() && error is Win32Exception { NativeErrorCode: 5 };

    /// <summary>
    /// The watched folder was removed by somebody else, and it often comes back (a worktree that is removed and added
    /// again). Waits for that in its parent folder. Returns true when it was gone and is back already. Caller holds
    /// <see cref="_lifecycleLock"/>.
    /// </summary>
    private bool WaitForReturn_NoLock()
    {
        if (IsWorkTreeWatching || _returnWatcher is not null)
        {
            return false;
        }

        var wasGone = !Directory.Exists(_repoPath);
        // It can have come back before the wait began.
        if (!WatchParent_NoLock() || !Directory.Exists(_repoPath))
        {
            return false;
        }

        if (wasGone)
        {
            _restarts.Reset();
        }

        Restart_NoLock();
        return wasGone;
    }

    /// <summary>Returns whether the parent folder is watched now. Caller holds <see cref="_lifecycleLock"/>.</summary>
    private bool WatchParent_NoLock()
    {
        if (Path.GetDirectoryName(Path.GetFullPath(_repoPath)) is not { } parent)
        {
            return false;
        }

        try
        {
            _returnWatcher = new FileSystemWatcher(parent) { NotifyFilter = NotifyFilters.DirectoryName };
            _returnWatcher.Created += OnParentEvent;
            _returnWatcher.Deleted += OnParentEvent;
            _returnWatcher.Renamed += OnParentEvent;
            _returnWatcher.Error += OnReturnError;
            _commonFolders.Enable(_returnWatcher);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogInformation(ex, "[GCDiag] cannot wait for {RepoPath} to come back; a renewal recovers its watcher", _repoPath);
            StopWaitingForReturn_NoLock();
            return false;
        }
    }

    /// <summary>
    /// Events of a busy parent were lost: its watcher runs on, and the folder itself says what they were. Any other error means that the
    /// parent folder went too, or cannot be watched: the next renewal looks for the folder.
    /// </summary>
    private void OnReturnError(object sender, ErrorEventArgs e)
    {
        var error = e.GetException();
        var isBack = false;
        lock (_lifecycleLock)
        {
            if (_disposed || !ReferenceEquals(sender, _returnWatcher))
            {
                return;
            }

            if (error is not InternalBufferOverflowException)
            {
                StopWaitingForReturn_NoLock();
                _logger.LogInformation(error, "[GCDiag] stopped waiting for {RepoPath} to come back; a renewal recovers its watcher", _repoPath);
                return;
            }

            if (!IsWorkTreeWatching && !Directory.Exists(_repoPath))
            {
                return;
            }

            // Also when it is watched and there: it can be another folder than the one that is watched.
            isBack = FollowFolder_NoLock();
        }

        ReportFolder(isBack);
    }

    private void OnParentEvent(object sender, FileSystemEventArgs e)
    {
        var gone = e.ChangeType == WatcherChangeTypes.Deleted ? e.FullPath : (e as RenamedEventArgs)?.OldFullPath;
        var isGone = gone is not null && IsSamePath(gone, _repoPath);
        if (!isGone && !IsSamePath(e.FullPath, _repoPath))
        {
            return;
        }

        bool isBack;
        lock (_lifecycleLock)
        {
            // An event of a watcher that was stopped can still arrive. Gone is news only while the folder is watched, and back only while it is not.
            if (_disposed || !ReferenceEquals(sender, _returnWatcher) || IsWorkTreeWatching != isGone)
            {
                return;
            }

            isBack = FollowFolder_NoLock();
        }

        ReportFolder(isBack);
    }

    /// <summary>The folder came, went or was replaced: starts the watchers again. Returns whether it is back. Caller holds <see cref="_lifecycleLock"/>.</summary>
    private bool FollowFolder_NoLock()
    {
        var wasWatched = IsWorkTreeWatching;
        _restarts.Reset();
        Restart_NoLock();
        // Another folder can be in the place of the one that went.
        return !wasWatched || IsWorkTreeWatching;
    }

    /// <summary>Must run outside of <see cref="_lifecycleLock"/>.</summary>
    private void ReportFolder(bool isBack)
    {
        _logger.LogInformation("[GCDiag] {RepoPath} is {State}: workTreeWatching={WorkTree}", _repoPath, isBack ? "back" : "gone", IsWorkTreeWatching);
        (isBack ? Recovered : Overflowed)?.Invoke();
    }

    /// <summary>Caller holds <see cref="_lifecycleLock"/>.</summary>
    private void StopWaitingForReturn_NoLock()
    {
        if (_returnWatcher is null)
        {
            return;
        }

        _returnWatcher.Created -= OnParentEvent;
        _returnWatcher.Deleted -= OnParentEvent;
        _returnWatcher.Renamed -= OnParentEvent;
        _returnWatcher.Error -= OnReturnError;
        _returnWatcher.Dispose();
        _returnWatcher = null;
    }

    /// <inheritdoc />
    public void Release() => Dispose();

    /// <inheritdoc />
    public void ClaimBeneathStarted() => Interlocked.Increment(ref _pausedBy);

    /// <inheritdoc />
    public void ClaimBeneathEnded()
    {
        if (Interlocked.Decrement(ref _pausedBy) > 0 || _disposed)
        {
            return;
        }

        if (_missedWhilePaused)
        {
            _missedWhilePaused = false;
            Overflowed?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            _disposed = true;
            DisposeWatchers();
            StopWaitingForReturn_NoLock();
        }
    }

    private void DisposeWatchers()
    {
        _commonFolder?.Dispose();
        _commonFolder = null;
        if (_workTreeWatcher != null)
        {
            _workTreeWatcher.EnableRaisingEvents = false;
            _workTreeWatcher.Changed -= OnWorkTreeChanged;
            _workTreeWatcher.Created -= OnWorkTreeCreated;
            _workTreeWatcher.Deleted -= OnWorkTreeDeleted;
            _workTreeWatcher.Renamed -= OnWorkTreeRenamed;
            _workTreeWatcher.Error -= OnError;
            _workTreeWatcher.Dispose();
            _workTreeWatcher = null;
        }

        if (_gitDirWatcher != null)
        {
            _gitDirWatcher.EnableRaisingEvents = false;
            _gitDirWatcher.Changed -= OnGitMetadataEvent;
            _gitDirWatcher.Created -= OnGitMetadataEvent;
            _gitDirWatcher.Deleted -= OnGitMetadataEvent;
            _gitDirWatcher.Renamed -= OnGitMetadataEvent;
            _gitDirWatcher.Error -= OnError;
            _gitDirWatcher.Dispose();
            _gitDirWatcher = null;
        }
    }
}
