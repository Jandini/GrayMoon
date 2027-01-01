using System.Reflection;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// What happens when an OS watcher fails: no watcher is left behind, a failure that comes back at once does not turn into
/// a loop, and the next renewal repairs the rest. The OS watchers are real; their errors are raised by the test.
/// </summary>
public sealed class GitRepositoryWatcherFailureTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("watcher-failure");
    private readonly ManualTime _time = new();
    private readonly List<FileSystemWatcher> _started = [];
    private readonly GitCommonFolderWatchers _commonFolders;
    private readonly string _main;
    private readonly string _worktree;

    // Runs right after an OS watcher was started, still inside the start.
    private Action<FileSystemWatcher> _onStarted = _ => { };

    public GitRepositoryWatcherFailureTests()
    {
        _main = Path.Combine(_root, "main");
        _worktree = Path.Combine(_root, "wt");
        GitScenarios.CommittedRepository(_main);
        Git(_main, $"worktree add -q -b feature \"{_worktree}\"");
        _commonFolders = new GitCommonFolderWatchers(NullLogger.Instance)
        {
            Time = _time,
            Enable = watcher =>
            {
                lock (_started)
                    _started.Add(watcher);
                watcher.EnableRaisingEvents = true;
                _onStarted(watcher);
            },
        };
    }

    public void Dispose() => TestDirectory.Delete(_root);

    private static string Git(string repo, string args) => GitConfigTestSupport.Git(repo, args);

    private GitRepositoryWatcher Watch() => new(_worktree, NullLogger.Instance, _commonFolders);

    private static void Fail(FileSystemWatcher watcher, Exception? error = null) =>
        typeof(FileSystemWatcher).GetMethod("OnError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(watcher, [new ErrorEventArgs(error ?? new IOException("The limit is reached."))]);

    private FileSystemWatcher[] Started()
    {
        lock (_started)
            return [.. _started];
    }

    /// <summary>
    /// Waits for a state that holds while no thread is in the middle of a change. The events of a real removal arrive on threads of their
    /// own: without the lock a wait that is just being started already looks like one, and its thread finds a return as well as the test
    /// does. The event about a change is raised after it, so a test that counts events waits for them too.
    /// </summary>
    private static void WaitFor(GitRepositoryWatcher watcher, Func<bool> condition)
    {
        var gate = typeof(GitRepositoryWatcher).GetField("_lifecycleLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(watcher)!;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            lock (gate)
                return condition();
        }, TimeSpan.FromSeconds(20)));
    }

    private FileSystemWatcher Last(string path) => Started().Last(w => w.Path == path);

    private string SharedRefs => Path.Combine(_main, ".git", "refs");

    private void AssertNothingIsLeft()
    {
        Assert.Equal(0, _commonFolders.Count);
        Assert.DoesNotContain(Started(), w => w.EnableRaisingEvents);
    }

    [Fact]
    public void A_recovery_while_an_error_is_reported_leaves_no_watcher_behind()
    {
        var watcher = Watch();
        var reports = 0;
        watcher.Overflowed += () =>
        {
            if (Interlocked.Increment(ref reports) == 1)
                watcher.TryRecover();
        };

        Fail(Last(_worktree));
        Assert.True(watcher.IsHealthy);
        Assert.Equal(1, _commonFolders.Count);

        watcher.Dispose();
        AssertNothingIsLeft();
    }

    [Fact]
    public void Errors_of_two_watchers_at_once_leave_no_watcher_behind()
    {
        for (var round = 0; round < 20; round++)
        {
            var watcher = Watch();
            var workTree = Last(_worktree);
            var gitFolder = Started()[Array.IndexOf(Started(), workTree) + 1];
            Parallel.Invoke(() => Fail(workTree), () => Fail(gitFolder));
            Assert.True(watcher.IsHealthy);

            watcher.Dispose();
            AssertNothingIsLeft();
        }
    }

    [Fact]
    public void An_error_of_a_watcher_that_was_replaced_changes_nothing()
    {
        using var watcher = Watch();
        var replaced = Last(_worktree);
        Fail(replaced);
        var started = Started().Length;
        var reports = 0;
        watcher.Overflowed += () => reports++;

        Fail(replaced);

        Assert.Equal((started, 0), (Started().Length, reports));
        Assert.True(watcher.IsHealthy);
    }

    /// <summary>
    /// Linux reports the limit of inotify watches from inside the start. Starting again there would nest until the
    /// inotify instances of the user are used up too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_error_during_the_start_is_a_failed_start(bool ofTheSharedFolder)
    {
        var failures = 0;
        var isLimitReached = true;
        _onStarted = started =>
        {
            // Ends, so that a loop fails the test instead of the stack.
            if (isLimitReached && failures < 50 && started.Path == (ofTheSharedFolder ? SharedRefs : _worktree))
            {
                failures++;
                Fail(started);
            }
        };

        using var watcher = Watch();
        Assert.False(watcher.IsHealthy);
        Assert.Equal(1, failures);

        isLimitReached = false;
        Assert.True(watcher.TryRecover());
        Assert.True(watcher.IsHealthy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_second_failure_within_a_short_time_is_left_to_the_renewal(bool ofTheSharedFolder)
    {
        using var watcher = Watch();
        var folder = ofTheSharedFolder ? SharedRefs : _worktree;
        var reports = 0;
        watcher.Overflowed += () => reports++;

        Fail(Last(folder));
        Assert.True(watcher.IsHealthy);
        var started = Started().Length;
        Fail(Last(folder));

        Assert.False(watcher.IsHealthy);
        Assert.Equal((started, 2), (Started().Length, reports));
        Assert.True(watcher.TryRecover());
        Assert.True(watcher.IsHealthy);
    }

    /// <summary>
    /// A large checkout can do that several times. The watcher itself works, so it does not stay off, and it goes on
    /// without a restart; every loss is reported.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lost_events_restart_the_watcher_at_most_once_per_second(bool ofTheSharedFolder)
    {
        using var watcher = Watch();
        var folder = ofTheSharedFolder ? SharedRefs : _worktree;
        var reports = 0;
        var recoveries = 0;
        watcher.Overflowed += () => reports++;
        watcher.Recovered += () => recoveries++;
        int Starts() => Started().Count(w => w.Path == folder);

        for (var i = 0; i < 5; i++)
            Fail(Last(folder), new InternalBufferOverflowException());
        Assert.True(watcher.IsHealthy);
        Assert.Equal((2, 5), (Starts(), reports));

        _time.Advance(TimeSpan.FromSeconds(1));
        Fail(Last(folder), new InternalBufferOverflowException());
        Assert.True(watcher.IsHealthy);
        Assert.Equal((3, 6, 0), (Starts(), reports, recoveries));
    }

    /// <summary>The folder can be back before the wait for it began. Then its loss was the cause, and it is gone.</summary>
    [Fact]
    public void A_folder_that_is_found_back_starts_the_count_of_failures_over()
    {
        using var watcher = Watch();
        var recoveries = 0;
        watcher.Recovered += () => Interlocked.Increment(ref recoveries);
        var away = Path.Combine(_root, "away");
        _onStarted = started =>
        {
            if (started.Path == _root)
                Directory.Move(away, _worktree);
        };
        var workTree = Last(_worktree);
        Directory.Move(_worktree, away);
        Fail(workTree);
        Assert.True(watcher.IsHealthy);
        Assert.True(Volatile.Read(ref recoveries) > 0);

        Fail(Last(_worktree));
        Assert.True(watcher.IsHealthy);
    }

    [Fact]
    public void A_folder_that_comes_back_is_reported_as_a_recovery()
    {
        using var watcher = Watch();
        var recoveries = 0;
        watcher.Recovered += () => Interlocked.Increment(ref recoveries);
        var workTree = Last(_worktree);
        Git(_main, $"worktree remove --force \"{_worktree}\"");
        Fail(workTree);
        WaitFor(watcher, () => watcher.IsWaitingForReturn);
        Assert.Equal(0, Volatile.Read(ref recoveries));

        Git(_main, $"worktree add -q \"{_worktree}\" feature");
        // The folder can be reported before git has written its .git file.
        WaitFor(watcher, () => watcher.IsMetadataWatching && watcher.IsHealthy && Volatile.Read(ref recoveries) > 0);
        Assert.False(watcher.IsWaitingForReturn);
    }

    /// <summary>
    /// What <c>git worktree remove</c> does when it comes to the <c>.git</c> file first: the watcher starts again while the folder is still
    /// there. No error is raised by the test, because Linux raises none when a watched folder goes.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_folder_that_goes_after_its_git_file_is_waited_for(bool isBackAtOnce)
    {
        using var watcher = Watch();
        var recoveries = 0;
        watcher.Recovered += () => Interlocked.Increment(ref recoveries);
        int Starts() => Started().Count(w => w.Path == _worktree);
        File.Delete(Path.Combine(_worktree, ".git"));
        WaitFor(watcher, () => Starts() == 2 && watcher.IsHealthy);
        Assert.False(watcher.IsWaitingForReturn);

        Git(_main, "worktree prune");
        Directory.Delete(_worktree, recursive: true);
        if (!isBackAtOnce)
            WaitFor(watcher, () => watcher.IsWaitingForReturn);

        Git(_main, $"worktree add -q \"{_worktree}\" feature");
        // The git folder is watched only by a watcher that has seen the new folder. The event follows the state.
        WaitFor(watcher, () => watcher.IsMetadataWatching && watcher.IsHealthy && Volatile.Read(ref recoveries) > 0);
        Assert.False(watcher.IsWaitingForReturn);

        var changes = 0;
        watcher.Changed += () => Interlocked.Increment(ref changes);
        File.WriteAllText(Path.Combine(_worktree, "new.txt"), "new");
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref changes) > 0, TimeSpan.FromSeconds(20)));

        watcher.Dispose();
        AssertNothingIsLeft();
    }

    [Fact]
    public void An_error_while_waiting_for_the_folder_ends_the_waiting()
    {
        using var watcher = Watch();
        var workTree = Last(_worktree);
        Git(_main, $"worktree remove --force \"{_worktree}\"");
        Fail(workTree);
        WaitFor(watcher, () => watcher.IsWaitingForReturn);
        Assert.False(watcher.IsHealthy);

        Fail(Last(_root));
        Assert.DoesNotContain(Started(), w => w.EnableRaisingEvents);

        Git(_main, $"worktree add -q \"{_worktree}\" feature");
        Assert.True(watcher.TryRecover());
        Assert.True(watcher.IsHealthy);
    }

    /// <summary>
    /// Stopping an OS watcher does not wait for an event that is being delivered. The old parent watcher says nothing about the folder
    /// that is watched now.
    /// </summary>
    [Fact]
    public void A_late_event_of_a_parent_watcher_that_was_stopped_changes_nothing()
    {
        using var watcher = Watch();
        var recoveries = 0;
        watcher.Recovered += () => Interlocked.Increment(ref recoveries);
        var workTree = Last(_worktree);
        Git(_main, $"worktree remove --force \"{_worktree}\"");
        Fail(workTree);
        WaitFor(watcher, () => watcher.IsWaitingForReturn);
        var parent = Last(_root);
        Git(_main, $"worktree add -q \"{_worktree}\" feature");
        WaitFor(watcher, () => watcher.IsMetadataWatching && watcher.IsHealthy && Volatile.Read(ref recoveries) > 0);
        Assert.False(parent.EnableRaisingEvents);
        var current = Last(_worktree);

        typeof(GitRepositoryWatcher).GetMethod("OnParentEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(watcher, [parent, new FileSystemEventArgs(WatcherChangeTypes.Deleted, _root, "wt")]);

        Assert.True(current.EnableRaisingEvents);
        Assert.Same(current, Last(_worktree));
        Assert.True(watcher.IsHealthy);
    }

    /// <summary>A busy parent folder loses events; it is watched on, and what they said is found out by looking.</summary>
    [Fact]
    public void An_overflow_of_the_parent_while_the_folder_is_gone_does_not_end_the_waiting()
    {
        using var watcher = Watch();
        var workTree = Last(_worktree);
        Git(_main, $"worktree remove --force \"{_worktree}\"");
        Fail(workTree);
        WaitFor(watcher, () => watcher.IsWaitingForReturn);

        Fail(Last(_root), new InternalBufferOverflowException());
        Assert.True(watcher.IsWaitingForReturn);

        Git(_main, $"worktree add -q \"{_worktree}\" feature");
        WaitFor(watcher, () => watcher.IsMetadataWatching && watcher.IsHealthy);
    }

    [Fact]
    public void A_return_that_is_lost_in_an_overflow_of_the_parent_is_found()
    {
        using var watcher = Watch();
        var recoveries = 0;
        watcher.Recovered += () => Interlocked.Increment(ref recoveries);
        var workTree = Last(_worktree);
        Git(_main, $"worktree remove --force \"{_worktree}\"");
        Fail(workTree);
        WaitFor(watcher, () => watcher.IsWaitingForReturn);
        var parent = Last(_root);
        parent.EnableRaisingEvents = false;
        Git(_main, $"worktree add -q \"{_worktree}\" feature");

        Fail(parent, new InternalBufferOverflowException());

        WaitFor(watcher, () => watcher.IsMetadataWatching && watcher.IsHealthy && Volatile.Read(ref recoveries) > 0);
        Assert.Equal(1, Volatile.Read(ref recoveries));
        watcher.Dispose();
        AssertNothingIsLeft();
    }

    /// <summary>
    /// The thread that found the folder has not reported it yet, and the overflow arrives: the watcher is healthy already, and the return
    /// is still reported, once.
    /// </summary>
    [Fact]
    public async Task A_return_that_another_thread_has_found_is_reported_once()
    {
        using var isFound = new ManualResetEventSlim();
        using var mayReport = new ManualResetEventSlim();
        using var watcher = Watch();
        var recoveries = 0;
        watcher.Recovered += () =>
        {
            isFound.Set();
            Assert.True(mayReport.Wait(TimeSpan.FromSeconds(20)));
            Interlocked.Increment(ref recoveries);
        };
        var workTree = Last(_worktree);
        Git(_main, $"worktree remove --force \"{_worktree}\"");
        Fail(workTree);
        WaitFor(watcher, () => watcher.IsWaitingForReturn);
        var parent = Last(_root);
        parent.EnableRaisingEvents = false;
        Git(_main, $"worktree add -q \"{_worktree}\" feature");
        var finder = Task.Factory.StartNew(
            () => Fail(parent, new InternalBufferOverflowException()), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(isFound.Wait(TimeSpan.FromSeconds(20)));
        var started = Started().Length;

        Fail(parent, new InternalBufferOverflowException());

        Assert.True(watcher.IsHealthy);
        Assert.Equal((started, 0), (Started().Length, Volatile.Read(ref recoveries)));
        mayReport.Set();
        await finder;
        Assert.Equal(1, Volatile.Read(ref recoveries));
    }

    /// <summary>The report follows from what the restart found, not from what was there before it.</summary>
    [Fact]
    public void A_git_file_that_is_back_during_the_restart_is_reported_as_a_recovery()
    {
        using var watcher = Watch();
        using var reports = new System.Collections.Concurrent.BlockingCollection<string>();
        watcher.Recovered += () => reports.Add("recovered");
        watcher.Overflowed += () => reports.Add("overflowed");
        var pointer = Path.Combine(_worktree, ".git");
        var text = File.ReadAllText(pointer);
        // The parent is watched when there is no git folder, before the folder itself is watched again.
        _onStarted = started =>
        {
            if (started.Path == _root)
                File.WriteAllText(pointer, text);
        };

        File.Delete(pointer);
        // The event of the deletion can have done it already; then its thread reports.
        watcher.FollowGitFolder();

        Assert.True(reports.TryTake(out var report, TimeSpan.FromSeconds(20)));
        Assert.Equal("recovered", report);
        Assert.True(watcher.IsMetadataWatching);
        Assert.True(watcher.IsHealthy);
    }

    /// <summary>Nothing watches the folder then, so what kept scans from answering is not gone.</summary>
    [Fact]
    public void A_git_folder_that_cannot_be_watched_is_not_reported_as_a_recovery()
    {
        using var watcher = Watch();
        using var reports = new System.Collections.Concurrent.BlockingCollection<string>();
        watcher.Recovered += () => reports.Add("recovered");
        watcher.Overflowed += () => reports.Add("overflowed");
        var pointer = Path.Combine(_worktree, ".git");
        var text = File.ReadAllText(pointer);
        File.Delete(pointer);
        watcher.FollowGitFolder();
        Assert.True(reports.TryTake(out var gone, TimeSpan.FromSeconds(20)));
        Assert.Equal("overflowed", gone);
        _onStarted = started =>
        {
            if (started.Path == _worktree)
                Fail(started);
        };

        File.WriteAllText(pointer, text);
        watcher.FollowGitFolder();

        Assert.True(reports.TryTake(out var report, TimeSpan.FromSeconds(20)));
        Assert.Equal("overflowed", report);
        Assert.False(watcher.IsHealthy);
    }

    /// <summary>On Linux nothing else reports the loss, and a folder that was replaced looks as if nothing had happened.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_deletion_that_is_lost_in_an_overflow_of_the_parent_is_found(bool isReplaced)
    {
        using var watcher = Watch();
        File.Delete(Path.Combine(_worktree, ".git"));
        WaitFor(watcher, () => Started().Count(w => w.Path == _worktree) == 2 && watcher.IsHealthy);
        Git(_main, "worktree prune");
        var parent = Last(_root);
        parent.EnableRaisingEvents = false;
        Directory.Delete(_worktree, recursive: true);
        if (isReplaced)
            Directory.CreateDirectory(_worktree);

        Fail(parent, new InternalBufferOverflowException());

        WaitFor(watcher, () => isReplaced ? watcher.IsHealthy : watcher.IsWaitingForReturn);
        parent.EnableRaisingEvents = true;
        if (isReplaced)
        {
            var changes = 0;
            watcher.Changed += () => Interlocked.Increment(ref changes);
            File.WriteAllText(Path.Combine(_worktree, "new.txt"), "new");
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref changes) > 0, TimeSpan.FromSeconds(20)));
            return;
        }

        Git(_main, $"worktree add -q \"{_worktree}\" feature");
        WaitFor(watcher, () => watcher.IsMetadataWatching && watcher.IsHealthy);
    }

    [Fact]
    public async Task Only_branches_are_reported_from_the_shared_folder()
    {
        var reported = new List<string?>();
        using var subscription = _commonFolders.Subscribe(Path.Combine(_main, ".git"), Note, () => Note("missed"));
        Assert.Equal(64 * 1024, Last(SharedRefs).InternalBufferSize);

        Git(_main, "tag t");
        Git(_main, "update-ref refs/remotes/origin/feature HEAD");
        Git(_main, "update-ref refs/heads/last HEAD");
        for (var i = 0; i < 2000 && !Reported().Contains("refs/heads/last"); i++)
            await Task.Delay(10);

        // Events of one watcher come in the order of the changes: the tag and the remote branch came before the last one.
        Assert.Contains("refs/heads/last", Reported());
        Assert.All(Reported(), name => Assert.StartsWith("refs/heads/", name));

        void Note(string? name)
        {
            lock (reported)
                reported.Add(name);
        }

        List<string?> Reported()
        {
            lock (reported)
                return [.. reported];
        }
    }
}
