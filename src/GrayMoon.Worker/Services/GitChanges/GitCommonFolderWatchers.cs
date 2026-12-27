using GrayMoon.Worker.Abstractions;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Watches the branches in the git folder that the linked worktrees of a repository share. A worktree has its own index
/// and HEAD, but a commit moves its branch in this folder, and without a reflog, or when the branch is moved from another
/// checkout, nothing else changes. One folder is watched once for all its worktrees, from the first one until the last
/// one leaves, or until the folder itself is removed.
/// </summary>
/// <remarks>
/// Only <c>refs</c>, <c>packed-refs</c> and the list of reftables are watched, not the objects that every fetch writes.
/// Subscribers are called outside the lock.
/// </remarks>
public sealed class GitCommonFolderWatchers(ILogger logger, IRepositoryAccess? access = null)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SharedFolder> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Starts every OS watcher of the process, those of the repositories too. Tests see them here and let them fail.</summary>
    internal Action<FileSystemWatcher> Enable { get; init; } = watcher => watcher.EnableRaisingEvents = true;

    /// <summary>The clock for the distance between restarts.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How many folders are watched. Used by tests.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
                return _folders.Count;
        }
    }

    /// <param name="onRefChanged">Gets the full name of the ref (<c>refs/heads/x</c>), or null when it can be any of them.</param>
    /// <param name="onMissed">Events may have been lost.</param>
    public Subscription Subscribe(string commonFolder, Action<string?> onRefChanged, Action onMissed)
    {
        var key = RepositoryPathKey.Normalize(commonFolder);
        Subscription subscription;
        Subscription[] missed = [];
        lock (_gate)
        {
            if (!_folders.TryGetValue(key, out var folder))
            {
                folder = new SharedFolder(this, key);
                _folders[key] = folder;
                // A folder that is being removed releases it on the spot.
                folder.Registration = access?.RegisterReleasable(key, folder);
            }

            subscription = new Subscription(this, folder, onRefChanged, onMissed);
            if (!folder.IsWatching)
            {
                folder.Start_NoLock();
                if (folder.IsWatching)
                {
                    missed = [.. folder.Subscriptions];
                }
            }

            folder.Subscriptions.Add(subscription);
        }

        // Watched again after a failure: the others are current only with a scan.
        foreach (var other in missed)
        {
            other.OnMissed();
        }

        return subscription;
    }

    /// <summary>One worktree that wants to know. Disposing it ends the watch when it was the last one.</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly GitCommonFolderWatchers _owner;
        private readonly SharedFolder _folder;

        internal Subscription(GitCommonFolderWatchers owner, SharedFolder folder, Action<string?> onRefChanged, Action onMissed)
        {
            _owner = owner;
            _folder = folder;
            OnRefChanged = onRefChanged;
            OnMissed = onMissed;
        }

        internal Action<string?> OnRefChanged { get; }

        internal Action OnMissed { get; }

        /// <summary>False when the folder cannot be watched or was removed.</summary>
        public bool IsWatching => _folder.IsWatching;

        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (_folder.Subscriptions.Remove(this) && _folder.Subscriptions.Count == 0)
                {
                    _folder.End_NoLock();
                }
            }
        }
    }

    internal sealed class SharedFolder(GitCommonFolderWatchers owner, string path) : IReleasable
    {
        private readonly List<FileSystemWatcher> _watchers = [];
        private readonly WatcherRestartLimit _restarts = new(owner.Time);
        private volatile bool _isWatching;
        private bool _hasEnded;

        // An error that a watcher reports from inside its own start.
        private bool _isStarting;
        private Exception? _startError;

        public List<Subscription> Subscriptions { get; } = [];

        public IDisposable? Registration { get; set; }

        public bool IsWatching => _isWatching;

        /// <summary>Called by the access broker when the repository that owns the folder is being removed.</summary>
        public void Release()
        {
            lock (owner._gate)
            {
                End_NoLock();
            }
        }

        public void End_NoLock()
        {
            _hasEnded = true;
            Stop_NoLock();
            Registration?.Dispose();
            if (owner._folders.TryGetValue(path, out var current) && ReferenceEquals(current, this))
            {
                owner._folders.Remove(path);
            }
        }

        public void Start_NoLock()
        {
            if (_hasEnded)
            {
                return;
            }

            _isStarting = true;
            _startError = null;
            try
            {
                Watch_NoLock(path, isRecursive: false, name => name == "packed-refs" ? (true, null) : default);
                // A fetch or a push writes many refs at once, and only a branch can be checked out.
                Watch_NoLock(Path.Combine(path, "refs"), isRecursive: true,
                    name => GitRepositoryWatcher.BranchOf("refs/" + name) is { } branch ? (true, branch) : default,
                    GitRepositoryWatcher.WatcherBufferBytes);
                var reftable = Path.Combine(path, "reftable");
                if (Directory.Exists(reftable))
                {
                    Watch_NoLock(reftable, isRecursive: false, name => name == "tables.list" ? (true, null) : default);
                }

                _isWatching = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                owner.LogNotWatched(ex, path);
                Stop_NoLock();
            }
            finally
            {
                _isStarting = false;
            }
        }

        private void Watch_NoLock(string folder, bool isRecursive, Func<string, (bool Counts, string? Ref)> read, int? bufferBytes = null)
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = isRecursive,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
            };
            if (bufferBytes is { } bytes)
            {
                watcher.InternalBufferSize = bytes;
            }

            _watchers.Add(watcher);
            watcher.Changed += OnEvent;
            watcher.Created += OnEvent;
            watcher.Deleted += OnEvent;
            watcher.Renamed += OnEvent;
            watcher.Error += OnError;
            owner.Enable(watcher);
            if (_startError is { } error)
            {
                throw new IOException($"The watcher of {folder} failed while it was started.", error);
            }

            void OnEvent(object sender, FileSystemEventArgs e)
            {
                if (e.Name is not { } name || read(name) is not { Counts: true } change)
                {
                    return;
                }

                foreach (var subscription in Current())
                {
                    subscription.OnRefChanged(change.Ref);
                }
            }
        }

        private void OnError(object sender, ErrorEventArgs e)
        {
            lock (owner._gate)
            {
                if (_hasEnded || !_watchers.Contains((FileSystemWatcher)sender))
                {
                    return;
                }

                if (_isStarting)
                {
                    // Raised inside the start, on Linux when the limit of watches is reached: the start fails.
                    _startError = e.GetException();
                    return;
                }

                var action = _restarts.Decide(e.GetException());
                if (action != WatcherErrorAction.KeepRunning)
                {
                    Stop_NoLock();
                    if (action == WatcherErrorAction.Restart)
                    {
                        Start_NoLock();
                    }

                    owner.LogFailed(e.GetException(), path, _isWatching);
                }
            }
            foreach (var subscription in Current())
            {
                subscription.OnMissed();
            }
        }

        private Subscription[] Current()
        {
            lock (owner._gate)
                return [.. Subscriptions];
        }

        private void Stop_NoLock()
        {
            _isWatching = false;
            _watchers.ForEach(watcher => watcher.Dispose());
            _watchers.Clear();
        }
    }

    private void LogNotWatched(Exception ex, string path) =>
        logger.LogWarning(ex, "[GCDiag] The shared git folder {Path} cannot be watched; its worktrees are degraded until a renewal recovers them", path);

    private void LogFailed(Exception ex, string path, bool isWatching) =>
        logger.LogWarning(ex, "[GCDiag] The watcher of the shared git folder {Path} failed: watching again={IsWatching}", path, isWatching);
}
