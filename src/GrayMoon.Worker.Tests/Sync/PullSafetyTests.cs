using GrayMoon.Abstractions.Workspaces;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Sync;

/// <summary>
/// A pull never touches a checkout with an unfinished merge, rebase or cherry-pick, and a pull that could not be
/// completed leaves the checkout as it was. Real git: every checkout starts with local commits and local changes that a
/// wrong pull would destroy, and the whole checkout (HEAD, branch, index, files) is compared before and after.
/// </summary>
[Trait("Category", "Slow")]
public sealed class PullSafetyTests : IDisposable
{
    /// <summary>Ends a test that hangs. No outcome depends on it.</summary>
    private static readonly TimeSpan Hung = TimeSpan.FromMinutes(2);

    private readonly string _root = TestDirectory.Create("pull-safety");
    private readonly BeforeCommand _commandLine;
    private readonly RunnerLog _runnerLog = new();
    private GitService _git;
    private GitCliRepositoryReader _reader;

    public PullSafetyTests()
    {
        _commandLine = new BeforeCommand(new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions())));
        (_git, _reader) = Services(_commandLine);
    }

    private (GitService Git, GitCliRepositoryReader Reader) Services(ICommandLineService commandLine)
    {
        var runner = new GitProcessRunner(commandLine, Options.Create(new GitProcessOptions()), _runnerLog);
        var reader = new GitCliRepositoryReader(runner, NullLogger<GitCliRepositoryReader>.Instance);
        return (new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, reader, new LibGit2SharpGitIgnoreService()), reader);
    }

    public void Dispose() => TestDirectory.Delete(_root);

    [Theory]
    [InlineData("merge", false, false)]
    [InlineData("merge", true, false)]
    [InlineData("merge", false, true)]
    [InlineData("rebase", false, false)]
    [InlineData("rebase", true, false)]
    [InlineData("cherry-pick", false, false)]
    [InlineData("cherry-pick", true, false)]
    public async Task A_pull_leaves_an_unfinished_operation_alone_and_names_it(string operation, bool resolutionStaged, bool pullOnly)
    {
        var repo = GitScenarios.CloneBehindRemote(_root);
        if (pullOnly)
            StartOperationWithoutLocalCommit(repo);
        else
            StartOperation(repo, operation, resolutionStaged);
        var before = Snapshot(repo);

        var response = await PullAsync(pullOnly: pullOnly);

        Assert.Equal(before, Snapshot(repo));
        Assert.False(response.Success);
        Assert.False(response.MergeConflict);
        Assert.Contains($"A {operation} is in progress", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(operation, response.OperationInProgress);
        Assert.False(response.MergeAbortFailed);
    }

    [Fact]
    public async Task A_pull_leaves_an_unfinished_merge_in_a_linked_worktree_alone()
    {
        // In a linked worktree .git is a file and MERGE_HEAD is in the main repository's worktrees folder.
        var main = GitScenarios.CloneBehindRemote(_root);
        Git(main, "checkout -q -b parked");
        var worktree = Path.Combine(_root, "feature", "repo");
        Git(main, $"worktree add -q \"{worktree}\" main");
        Assert.True(File.Exists(Path.Combine(worktree, ".git")), "a linked worktree has a .git file");
        StartOperation(worktree, "merge", resolutionStaged: false);
        var before = Snapshot(worktree);

        var response = await PullAsync(workspace: "feature");

        Assert.Equal(before, Snapshot(worktree));
        Assert.False(response.Success);
        Assert.Contains("A merge is in progress", response.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pull_does_not_step_into_a_cherry_pick_of_several_commits_between_two_of_them()
    {
        // After "git commit" of the first resolution CHERRY_PICK_HEAD is gone; only the sequencer folder says that the
        // second commit is still to come.
        var repo = GitScenarios.CloneBehindRemote(_root);
        Git(repo, "checkout -q -b side");
        foreach (var file in new[] { "one.txt", "two.txt" })
        {
            File.WriteAllText(Path.Combine(repo, file), "side\n");
            Git(repo, "add -A");
            Git(repo, $"commit -q -m {file}");
        }

        Git(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "one.txt"), "mine\n");
        Git(repo, "add -A");
        Git(repo, "commit -q -m local");
        GitConfigTestSupport.Git(repo, "cherry-pick main..side", allowFailure: true);
        File.WriteAllText(Path.Combine(repo, "one.txt"), "resolved\n");
        Git(repo, "commit -q -a -m resolved");
        Assert.False(File.Exists(Path.Combine(repo, ".git", "CHERRY_PICK_HEAD")));
        Assert.True(File.Exists(Path.Combine(repo, ".git", "sequencer", "todo")));
        var before = Snapshot(repo);

        var response = await PullAsync();

        Assert.Equal(before, Snapshot(repo));
        Assert.False(response.Success);
        Assert.Contains("A cherry-pick is in progress", response.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", false)]
    [InlineData("true", true)]
    [InlineData("merges", true)]
    public async Task A_pull_that_hits_a_conflict_leaves_the_checkout_as_it_was(string pullRebase, bool rebaseAutoStash)
    {
        var repo = DivergedClone(localFile: "README.md");
        Git(repo, $"config pull.rebase {pullRebase}");
        Git(repo, $"config rebase.autoStash {(rebaseAutoStash ? "true" : "false")}");
        if (rebaseAutoStash)
            File.WriteAllText(Path.Combine(repo, "tracked.txt"), "my unstaged edit\n");
        var before = Snapshot(repo);

        var response = await PullAsync();

        Assert.Equal(before, Snapshot(repo));
        Assert.False(response.Success);
        Assert.True(response.MergeConflict);
        Assert.False(response.MergeAbortFailed);
        Assert.Equal("main", response.Branch);
    }

    [Fact]
    public async Task A_pull_that_hits_a_conflict_names_the_files_after_it_undid_the_merge()
    {
        var repo = DivergedClone(localFile: "README.md");
        var before = Snapshot(repo);

        var response = await PullAsync();

        Assert.Equal(before, Snapshot(repo));
        Assert.True(response.MergeConflict);
        // Once, although git lists the file with three stages.
        Assert.Equal(["README.md"], response.ConflictedPaths ?? []);
        var sent = System.Text.Json.JsonSerializer.Serialize(response, WorkerJsonContext.Default.CommitSyncRepositoryResponse);
        Assert.Contains("\"conflictedPaths\":[\"README.md\"]", sent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pull_that_local_changes_block_says_so(bool pullOnly)
    {
        var repo = GitScenarios.CloneBehindRemote(_root);
        File.WriteAllText(Path.Combine(repo, "README.md"), "my edit\n");
        var before = Snapshot(repo);

        var response = await PullAsync(pullOnly);

        Assert.Equal(before, Snapshot(repo));
        Assert.True(response.LocalChangesBlockPull);
        Assert.False(response.MergeConflict);
        Assert.Null(response.ConflictedPaths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkout_that_is_not_on_a_branch_is_told_from_a_fetch_that_failed(bool pullOnly)
    {
        var repo = GitScenarios.CloneBehindRemote(_root);
        Git(repo, "checkout -q --detach");
        var detached = await PullAsync(pullOnly);
        Git(repo, "checkout -q main");
        Git(repo, $"remote set-url origin \"{Path.Combine(_root, "no-such-remote")}\"");
        var before = Snapshot(repo);
        var notFetched = await PullAsync(pullOnly);

        Assert.True(detached.NotOnBranch);
        Assert.False(detached.FetchFailed);
        Assert.False(notFetched.NotOnBranch);
        Assert.True(notFetched.FetchFailed);
        Assert.Equal(before, Snapshot(repo));
    }

    [Fact]
    public async Task A_pull_with_pull_rebase_set_merges_and_keeps_the_local_commit()
    {
        var repo = DivergedClone(localFile: "local.txt");
        Git(repo, "config pull.rebase true");
        var localCommit = Git(repo, "rev-parse HEAD").Trim();

        var response = await PullAsync();

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal(localCommit, Git(repo, "rev-parse HEAD^1").Trim());
        Assert.Equal("from the remote\n", Read(repo, "README.md"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pull_with_merge_autoStash_set_does_not_change_local_changes(bool staged)
    {
        var repo = DivergedClone(localFile: "README.md");
        Git(repo, "config pull.rebase false");
        Git(repo, "config merge.autoStash true");
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "my edit\n");
        if (staged)
            Git(repo, "add tracked.txt");
        var before = Snapshot(repo);

        var response = await PullAsync();

        Assert.False(response.Success);
        Assert.Equal(before, Snapshot(repo));
        Assert.Equal("", Git(repo, "stash list"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_changes_in_the_way_are_not_stashed_into_a_conflict_by_merge_autoStash(bool pullOnly)
    {
        var repo = GitScenarios.CloneBehindRemote(_root);
        Git(repo, "config merge.autoStash true");
        File.WriteAllText(Path.Combine(repo, "README.md"), "my edit\n");
        var before = Snapshot(repo);

        var response = await PullAsync(pullOnly);

        Assert.Equal(before, Snapshot(repo));
        Assert.False(response.Success);
        Assert.False(response.MergeConflict);
    }

    [Fact]
    public async Task A_merge_without_a_conflict_that_cannot_be_committed_is_undone()
    {
        var repo = DivergedClone(localFile: "local.txt");
        Git(repo, "config pull.rebase false");
        Git(repo, "config commit.gpgSign true");
        Git(repo, "config gpg.program graymoon-no-such-program");
        var before = Snapshot(repo);

        var response = await PullAsync();

        Assert.Equal(before, Snapshot(repo));
        Assert.False(response.Success);
        Assert.False(response.MergeConflict);
        Assert.False(string.IsNullOrWhiteSpace(response.ErrorMessage));
    }

    [Fact]
    public async Task A_refused_pull_is_not_a_conflict_because_a_file_name_says_so()
    {
        var repo = DivergedClone(localFile: "local.txt");
        Git(repo, "config pull.rebase false");
        var publisher = Path.Combine(_root, "publisher");
        File.WriteAllText(Path.Combine(publisher, "merge conflict.txt"), "theirs\n");
        Git(publisher, "add -A");
        Git(publisher, "commit -q -m more");
        Git(publisher, "push -q origin main");
        File.WriteAllText(Path.Combine(repo, "merge conflict.txt"), "mine, untracked\n");
        var before = Snapshot(repo);

        var response = await PullAsync();

        Assert.Equal(before, Snapshot(repo));
        Assert.False(response.Success);
        Assert.False(response.MergeConflict);
    }

    [Fact]
    public async Task An_abort_that_fails_is_reported_as_failed()
    {
        var repo = DivergedClone(localFile: "README.md");
        Git(repo, "config pull.rebase false");
        var head = Git(repo, "rev-parse HEAD").Trim();
        // Another git process takes the index lock between the conflict and the abort.
        _commandLine.Match = "merge --abort";
        _commandLine.Action = () => File.WriteAllText(Path.Combine(repo, ".git", "index.lock"), "");

        var response = await PullAsync();

        Assert.True(File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "the abort must have failed for this test");
        Assert.False(response.Success);
        Assert.True(response.MergeConflict);
        Assert.True(response.MergeAbortFailed);
        Assert.Contains("could not be undone", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("index.lock", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(head, Git(repo, "rev-parse HEAD").Trim());
    }

    [Theory]
    [InlineData("fetch")]
    [InlineData("rev-parse HEAD")]
    public async Task An_abort_that_fails_is_reported_when_the_job_is_cancelled_after_it(string cancelledAt)
    {
        var repo = DivergedClone(localFile: "README.md");
        Git(repo, "config pull.rebase false");
        var head = Git(repo, "rev-parse HEAD").Trim();
        using var job = new CancellationTokenSource();
        _commandLine.Match = "merge --abort";
        _commandLine.Action = () =>
        {
            File.WriteAllText(Path.Combine(repo, ".git", "index.lock"), "");
            // The abort is not cancellable; the job is cancelled at a later git call.
            _commandLine.Match = cancelledAt;
            _commandLine.Action = job.Cancel;
        };

        var response = await PullAsync(cancellationToken: job.Token);

        Assert.True(job.IsCancellationRequested, "the job must have been cancelled after the abort for this test");
        Assert.True(File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "the abort must have failed for this test");
        Assert.False(response.Success);
        Assert.Contains("could not be undone", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("index.lock", response.ErrorMessage, StringComparison.Ordinal);
        Assert.True(response.MergeAbortFailed);
        Assert.True(response.MergeConflict);
        Assert.Equal("main", response.Branch);
        Assert.Equal(head, Git(repo, "rev-parse HEAD").Trim());
    }

    public enum PullingCommand
    {
        Pull,
        Push,
        ReturnToDefault,
    }

    [Theory]
    [InlineData(PullingCommand.Pull)]
    [InlineData(PullingCommand.Push)]
    [InlineData(PullingCommand.ReturnToDefault)]
    public async Task A_pull_cancelled_while_git_runs_undoes_its_own_merge_and_stays_cancelled(PullingCommand command)
    {
        var repo = DivergedClone(localFile: "README.md");
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "my unstaged edit\n");
        var before = Snapshot(repo);
        using var job = new CancellationTokenSource();
        var mergeWasOpen = false;
        CancelWhenThePullHasConflicted(job, () => mergeWasOpen = File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")));

        var ended = await Record.ExceptionAsync(() => RunAsync(command, job.Token));

        Assert.True(mergeWasOpen, "git must have opened the merge before the cancel for this test");
        Assert.False(File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "the merge of the cancelled pull is still open");
        Assert.Equal(before, Snapshot(repo));
        Assert.IsAssignableFrom<OperationCanceledException>(ended);
    }

    [Theory]
    [InlineData(PullingCommand.Pull)]
    [InlineData(PullingCommand.Push)]
    [InlineData(PullingCommand.ReturnToDefault)]
    public async Task A_cancelled_pull_that_cannot_undo_its_merge_answers_with_that_failure(PullingCommand command)
    {
        var repo = DivergedClone(localFile: "README.md");
        var head = Git(repo, "rev-parse HEAD").Trim();
        using var job = new CancellationTokenSource();
        CancelWhenThePullHasConflicted(job, () => File.WriteAllText(Path.Combine(repo, ".git", "index.lock"), ""));

        var response = await RunAsync(command, job.Token);

        Assert.True(File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "the abort must have failed for this test");
        Assert.False(response.Success);
        Assert.Contains("could not be undone", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("index.lock", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(repo, response.MergeLeftOpenIn);
        Assert.Equal(head, Git(repo, "rev-parse HEAD").Trim());
    }

    [Fact]
    public async Task A_pull_whose_git_is_killed_in_the_middle_of_its_merge_undoes_the_merge()
    {
        // The merge has no conflict; git has written MERGE_HEAD and waits for the program that signs the merge commit.
        var repo = DivergedClone(localFile: "local.txt");
        var signing = Path.Combine(_root, "signing");
        Git(repo, "config commit.gpgSign true");
        Git(repo, $"config gpg.program \"{WaitingSigner(signing)}\"");
        var before = Snapshot(repo);
        using var job = new CancellationTokenSource();
        var signerWaits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(_root, "signing");
        watcher.Created += (_, _) => signerWaits.TrySetResult();
        watcher.EnableRaisingEvents = true;

        var pull = PullAsync(cancellationToken: job.Token);
        try
        {
            await Task.WhenAny(signerWaits.Task, pull).WaitAsync(Hung);
            Assert.True(File.Exists(signing) && File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "git must be in the middle of the merge for this test");
            await job.CancelAsync();
            var ended = await Record.ExceptionAsync(() => pull);

            Assert.Equal(before, Snapshot(repo));
            Assert.IsAssignableFrom<OperationCanceledException>(ended);
        }
        finally
        {
            // Ends the signer when the test failed before git was killed.
            File.Delete(signing);
        }
    }

    /// <summary>
    /// A program that creates <paramref name="signing"/> and does not end while that file is there. The launcher is the
    /// checked-in one (see <c>AiCliRunnerTests.FakeCli</c>); what is written here is only read.
    /// </summary>
    private string WaitingSigner(string signing)
    {
        var signer = Path.Combine(_root, "signer.sh");
        if (OperatingSystem.IsWindows())
            File.Copy(Path.Combine(AppContext.BaseDirectory, "TestAssets", "fake-ai-cli.sh"), signer);
        else
            File.CreateSymbolicLink(signer, AiCliRunnerTests.UnixLauncher.Value);
        var file = signing.Replace('\\', '/');
        File.WriteAllText(signer + ".body", $": > '{file}'\nwhile [ -e '{file}' ]; do sleep 1; done\nexit 1\n");
        return signer.Replace('\\', '/');
    }

    [Theory]
    [InlineData("merge", false, true)]
    [InlineData("merge", false, false)]
    [InlineData("merge", true, false)]
    [InlineData("rebase", false, false)]
    public async Task An_operation_that_somebody_starts_while_the_pull_waits_for_its_turn_is_left_alone(string operation, bool fastForwardOnly, bool cancelled)
    {
        var repo = GitScenarios.CloneBehindRemote(_root);
        using var job = new CancellationTokenSource();
        var turn = Turn(repo);
        await turn.WaitAsync();
        Task<Models.GitPullResult> pull;
        string before;
        try
        {
            pull = fastForwardOnly ? _git.PullFastForwardOnlyAsync(repo, "main", null, job.Token) : _git.PullAsync(repo, "main", null, job.Token);
            // From here on the check in front of the queue is behind the pull.
            await _runnerLog.Waits.Task.WaitAsync(Hung);
            if (operation == "rebase")
                StopInARebaseWithoutChanges(repo);
            else
                StartOperation(repo, operation, resolutionStaged: false);
            before = Snapshot(repo);
            if (cancelled)
                await job.CancelAsync();
        }
        finally
        {
            turn.Release();
        }

        if (cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pull);
        }
        else
        {
            var result = await pull;
            Assert.Equal(before, Snapshot(repo));
            Assert.False(result.Success);
            Assert.False(result.MergeLeftOpen, "the caller aborts the merge a pull left open");
            Assert.Equal(operation, result.OperationInProgress);
        }

        Assert.Equal(before, Snapshot(repo));
    }

    [Fact]
    public async Task A_turn_that_comes_together_with_the_cancellation_is_not_taken()
    {
        var repo = GitScenarios.CloneBehindRemote(_root);
        var runner = new GitProcessRunner(_commandLine, Options.Create(new GitProcessOptions()), _runnerLog);
        using var job = new CancellationTokenSource();
        var turn = Turn(repo);
        await turn.WaitAsync();
        var ran = false;
        var waiting = runner.WithRepoWriteLockAsync(repo, _ => Task.FromResult(ran = true), job.Token);
        await _runnerLog.Waits.Task.WaitAsync(Hung);

        // Callbacks of a token run last registered first: the turn is given away before the wait hears of the cancellation.
        using (job.Token.Register(() => turn.Release()))
            job.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.False(ran, "the cancelled caller took its turn");
        Assert.True(await turn.WaitAsync(Hung), "the cancelled caller kept the repository");
        turn.Release();
    }

    [Fact]
    public async Task A_cancelled_pull_does_not_abort_the_merge_of_a_command_that_waited_for_its_turn()
    {
        // The pull conflicts and is cancelled. While it undoes its merge, a person aborts that merge and returns to the
        // default branch, whose conflict stays open for them. That command goes first whenever the pull lets go of the
        // repository between the end of git and its undo.
        var repo = DivergedClone(localFile: "README.md");
        using var job = new CancellationTokenSource();
        var turn = Turn(repo);
        Task<string>? other = null;
        _commandLine.On("pull --no-rebase", async (run, _) =>
        {
            await run();
            _commandLine.On("ls-files --unmerged", async (runList, _) =>
            {
                if (turn.Wait(0))
                {
                    turn.Release();
                    other = AbortAndReturnToDefaultAsync();
                    await other;
                }
                else
                {
                    other = AbortAndReturnToDefaultAsync();
                }

                return await runList();
            });
            await job.CancelAsync();
            throw new OperationCanceledException(job.Token);
        });

        var ended = await Record.ExceptionAsync(() => _git.PullAsync(repo, "main", null, job.Token));

        Assert.NotNull(other);
        var openMerge = await other;
        Assert.Contains("in progress MERGE_HEAD", openMerge, StringComparison.Ordinal);
        Assert.Equal(openMerge, Snapshot(repo));
        Assert.IsAssignableFrom<OperationCanceledException>(ended);

        async Task<string> AbortAndReturnToDefaultAsync()
        {
            var open = GitOperationInProgress.MergeOpenedAt(Path.Combine(repo, ".git"));
            Assert.NotNull(open);
            await _git.AbortMergeAsync(repo, open.Value, CancellationToken.None);
            var response = await RunAsync(PullingCommand.ReturnToDefault, CancellationToken.None);
            Assert.False(response.Success, "the return must conflict for this test");
            return Snapshot(repo);
        }
    }

    /// <summary>The first attempt of the pull fails with an error that is tried again, and leaves no merge.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_merge_that_somebody_opens_between_two_attempts_is_not_the_merge_of_the_pull(bool cancelled)
    {
        var repo = GitScenarios.CloneBehindRemote(_root);
        using var job = new CancellationTokenSource();
        Task<string>? somebody = null;
        _commandLine.On("pull --no-rebase", (_, _) =>
        {
            somebody = InTheNextTurnAsync(repo, () =>
            {
                StartOperation(repo, "merge", resolutionStaged: false);
                if (cancelled)
                    job.Cancel();
            });
            return Task.FromResult(new CommandLineResult(128, null, "fatal: unable to access 'https://example.com/': Recv failure: Connection reset by peer"));
        });

        var (response, ended) = await PullToItsEndAsync(job.Token);

        Assert.NotNull(somebody);
        Assert.Equal(await somebody, Snapshot(repo));
        if (cancelled)
            Assert.IsAssignableFrom<OperationCanceledException>(ended);
        else
            Assert.Equal("merge", response!.OperationInProgress);
    }

    /// <summary>
    /// The first attempt is stopped by its time limit in the middle of its merge, so the second attempt finds a merge.
    /// Proves that a merge found at the start of an attempt is undone when an earlier attempt of the same pull opened it,
    /// and only then: a merge of the same commit that somebody opened after aborting that one is theirs.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_merge_that_the_first_attempt_left_open_is_undone_unless_somebody_replaced_it(bool cancelled, bool replaced)
    {
        var repo = DivergedClone(localFile: "README.md");
        var expected = Snapshot(repo);
        using var job = new CancellationTokenSource();
        Task<string>? somebody = null;
        _commandLine.On("pull --no-rebase", async (run, _) =>
        {
            await run();
            Assert.True(File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "the first attempt must have opened a merge for this test");
            somebody = InTheNextTurnAsync(repo, () =>
            {
                if (replaced)
                {
                    Git(repo, "merge --abort");
                    GitConfigTestSupport.Git(repo, "merge origin/main", allowFailure: true);
                    File.WriteAllText(Path.Combine(repo, "README.md"), "my half-done resolution\n");
                }

                if (cancelled)
                    job.Cancel();
            });
            return new CommandLineResult(-1, null, "Operation timed out after 120s.");
        });

        var (response, ended) = await PullToItsEndAsync(job.Token);

        Assert.NotNull(somebody);
        var leftBySomebody = await somebody;
        Assert.Equal(replaced ? leftBySomebody : expected, Snapshot(repo));
        if (cancelled)
            Assert.IsAssignableFrom<OperationCanceledException>(ended);
        else
            Assert.False(response!.Success);
    }

    /// <summary>
    /// The job is cancelled while its Feature folder is being removed, or the removal itself ends git. The Worker's own
    /// process service guards the folder. The merge goes with the folder, so nothing is started there to undo it.
    /// </summary>
    [Theory]
    [InlineData(PullingCommand.Pull, true)]
    [InlineData(PullingCommand.Push, true)]
    [InlineData(PullingCommand.ReturnToDefault, true)]
    [InlineData(PullingCommand.Pull, false)]
    [InlineData(PullingCommand.Push, false)]
    [InlineData(PullingCommand.ReturnToDefault, false)]
    public async Task A_pull_that_ends_while_its_folder_is_being_removed_asks_for_no_git_there(PullingCommand command, bool jobCancelled)
    {
        var repo = DivergedClone(localFile: "README.md");
        var access = new RepositoryAccess(NullLogger<RepositoryAccess>.Instance);
        var asked = new AskedCommandLine(new RepositoryAccessCommandLineService(_commandLine, access));
        (_git, _reader) = Services(asked);
        using var job = new CancellationTokenSource();
        Task<IRepositoryExclusiveScope>? removal = null;
        _commandLine.On("pull --no-rebase", async (run, evicted) =>
        {
            await run();
            asked.Calls.Clear();
            _commandLine.Started.Clear();
            // The claim holds from this call on. It waits for this git, and with no grace it ends it.
            removal = access.AcquireExclusiveAsync([repo], CancellationToken.None,
                new RepositoryAccessTimings(jobCancelled ? Hung : TimeSpan.Zero, Hung, Hung));
            if (jobCancelled)
                await job.CancelAsync();
            await Task.Delay(Timeout.Infinite, evicted);
            throw new InvalidOperationException("git must have been ended");
        });

        (bool Success, string? ErrorMessage, string? MergeLeftOpenIn) response = default;
        var ended = await Record.ExceptionAsync(async () => response = await RunAsync(command, job.Token));

        Assert.NotNull(removal);
        using var scope = await removal.WaitAsync(Hung);
        Assert.Empty(_commandLine.Started);
        Assert.Empty(asked.Calls);
        Assert.True(File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "the merge must have been open for this test");
        // A pull and a push that nobody cancelled answer with the reason.
        if (jobCancelled || command == PullingCommand.ReturnToDefault)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(ended);
        }
        else
        {
            Assert.Null(ended);
            Assert.False(response.Success);
            Assert.Contains("is being removed", response.ErrorMessage, StringComparison.Ordinal);
            Assert.Null(response.MergeLeftOpenIn);
        }
    }

    /// <summary>The pull has ended with a conflict; the job is cancelled and the removal starts before the state is read.</summary>
    [Fact]
    public async Task Return_to_default_cancelled_after_its_conflict_starts_no_git_in_a_folder_being_removed()
    {
        var repo = DivergedClone(localFile: "README.md");
        var access = new RepositoryAccess(NullLogger<RepositoryAccess>.Instance);
        (_git, _reader) = Services(new RepositoryAccessCommandLineService(_commandLine, access));
        using var job = new CancellationTokenSource();
        Task<IRepositoryExclusiveScope>? removal = null;
        _commandLine.On("ls-files --unmerged", async (run, _) =>
        {
            var result = await run();
            _commandLine.Started.Clear();
            removal = access.AcquireExclusiveAsync([repo], CancellationToken.None, new RepositoryAccessTimings(Hung, Hung, Hung));
            await job.CancelAsync();
            return result;
        });

        var ended = await Record.ExceptionAsync(() => RunAsync(PullingCommand.ReturnToDefault, job.Token));

        Assert.NotNull(removal);
        using var scope = await removal.WaitAsync(Hung);
        Assert.Empty(_commandLine.Started);
        Assert.True(File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "the merge must have been open for this test");
        Assert.IsAssignableFrom<OperationCanceledException>(ended);
    }

    private async Task<(CommitSyncRepositoryResponse? Response, Exception? Ended)> PullToItsEndAsync(CancellationToken cancellationToken)
    {
        CommitSyncRepositoryResponse? response = null;
        var ended = await Record.ExceptionAsync(async () => response = await PullAsync(cancellationToken: cancellationToken));
        return (response, ended);
    }

    private static SemaphoreSlim Turn(string repo) => GitProcessRunner.RepoLocks.GetOrAdd(Path.GetFullPath(repo), _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Queues <paramref name="action"/> right behind the git process that runs now, before a later attempt of its pull.
    /// Returns the checkout as the action left it.
    /// </summary>
    private static async Task<string> InTheNextTurnAsync(string repo, Action action)
    {
        var turn = Turn(repo);
        await turn.WaitAsync();
        try
        {
            action();
            return Snapshot(repo);
        }
        finally
        {
            turn.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Return_to_default_cancelled_after_its_pull_conflicted_does_not_leave_the_merge_open_silently(bool abortFails)
    {
        var repo = DivergedClone(localFile: "README.md");
        var before = Snapshot(repo);
        using var job = new CancellationTokenSource();
        // Git has ended and the pull has looked at what it left; the next step reads the state for the answer.
        _commandLine.Match = "ls-files --unmerged";
        _commandLine.Action = () =>
        {
            if (abortFails)
                File.WriteAllText(Path.Combine(repo, ".git", "index.lock"), "");
            job.Cancel();
        };

        var run = RunAsync(PullingCommand.ReturnToDefault, job.Token);

        if (abortFails)
        {
            var response = await run;
            Assert.False(response.Success);
            Assert.Contains("could not be undone", response.ErrorMessage, StringComparison.Ordinal);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Equal(before, Snapshot(repo));
        }
    }

    [Fact]
    public async Task Return_to_default_cancelled_while_it_ends_with_a_conflict_undoes_the_merge()
    {
        // The state is read, but nobody waits for the answer that would report the conflict.
        var repo = DivergedClone(localFile: "README.md");
        var before = Snapshot(repo);
        using var job = new CancellationTokenSource();
        var probe = new RepositoryStateProbe(_reader, new CountingCsProjFileService(), CapabilityTestDoubles.RealFactory(_git));

        var ended = await Record.ExceptionAsync(() => new ReturnToDefaultBranchCommand(
                _git, _reader, new CancelsAfterReading(probe, job), NullLogger<ReturnToDefaultBranchCommand>.Instance)
            .ExecuteAsync(new ReturnToDefaultBranchRequest
            {
                WorkspaceRoot = _root,
                WorkspaceName = "ws",
                RepositoryName = "repo",
                CurrentBranchName = "main",
                Capabilities = RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: false),
            }, job.Token));

        Assert.True(job.IsCancellationRequested, "the state must have been read for this test");
        Assert.Equal(before, Snapshot(repo));
        Assert.IsAssignableFrom<OperationCanceledException>(ended);
    }

    public enum SomebodyMeanwhile
    {
        LeavesTheMerge,
        AbortsTheMerge,
        OpensAnotherMerge,
    }

    /// <summary>The pull has returned its conflict and the repository is free; then the job is cancelled.</summary>
    [Theory]
    [InlineData(SomebodyMeanwhile.LeavesTheMerge)]
    [InlineData(SomebodyMeanwhile.AbortsTheMerge)]
    [InlineData(SomebodyMeanwhile.OpensAnotherMerge)]
    public async Task Return_to_default_cancelled_after_its_pull_returned_aborts_only_the_merge_of_that_pull(SomebodyMeanwhile somebody)
    {
        var repo = DivergedClone(localFile: "README.md");
        var expected = Snapshot(repo);
        using var job = new CancellationTokenSource();
        var probe = new CancelsAfterReading(new RepositoryStateProbe(_reader, new CountingCsProjFileService(), CapabilityTestDoubles.RealFactory(_git)), job, () =>
        {
            Act(repo, somebody);
            if (somebody == SomebodyMeanwhile.OpensAnotherMerge)
                expected = Snapshot(repo);
        });

        ReturnToDefaultBranchResponse? response = null;
        var ended = await Record.ExceptionAsync(async () => response = await new ReturnToDefaultBranchCommand(
                _git, _reader, probe, NullLogger<ReturnToDefaultBranchCommand>.Instance)
            .ExecuteAsync(new ReturnToDefaultBranchRequest
            {
                WorkspaceRoot = _root,
                WorkspaceName = "ws",
                RepositoryName = "repo",
                CurrentBranchName = "main",
                Capabilities = RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: false),
            }, job.Token));

        Assert.True(job.IsCancellationRequested, "the pull must have returned for this test");
        Assert.Equal(expected, Snapshot(repo));
        if (somebody == SomebodyMeanwhile.OpensAnotherMerge)
        {
            Assert.Null(ended);
            Assert.False(response!.Success);
            Assert.True(response.MergeAbortFailed);
            Assert.Equal(repo, response.MergeLeftOpenIn);
            Assert.Contains("was not aborted", response.ErrorMessage, StringComparison.Ordinal);
        }
        else
        {
            Assert.IsAssignableFrom<OperationCanceledException>(ended);
        }
    }

    /// <summary>The same for a pull, and the pull before a push, that ended with a conflict and was not cancelled.</summary>
    [Theory]
    [InlineData(PullingCommand.Pull, SomebodyMeanwhile.LeavesTheMerge)]
    [InlineData(PullingCommand.Pull, SomebodyMeanwhile.AbortsTheMerge)]
    [InlineData(PullingCommand.Pull, SomebodyMeanwhile.OpensAnotherMerge)]
    [InlineData(PullingCommand.Push, SomebodyMeanwhile.OpensAnotherMerge)]
    public async Task A_pull_that_conflicted_aborts_only_its_own_merge(PullingCommand command, SomebodyMeanwhile somebody)
    {
        var repo = DivergedClone(localFile: "README.md");
        var expected = Snapshot(repo);
        Task<string>? meanwhile = null;
        // The last step of the pull that holds the repository. The next turn is somebody's, and the abort waits behind it.
        _commandLine.On("ls-files --unmerged", async (run, _) =>
        {
            var result = await run();
            meanwhile = InTheNextTurnAsync(repo, () => Act(repo, somebody));
            return result;
        });

        var response = await RunAsync(command, CancellationToken.None);

        Assert.NotNull(meanwhile);
        var leftBySomebody = await meanwhile;
        Assert.False(response.Success);
        if (somebody == SomebodyMeanwhile.OpensAnotherMerge)
        {
            Assert.Equal(leftBySomebody, Snapshot(repo));
            Assert.Equal(repo, response.MergeLeftOpenIn);
            Assert.Contains("was not aborted", response.ErrorMessage, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(expected, Snapshot(repo));
            Assert.Null(response.MergeLeftOpenIn);
        }
    }

    /// <summary>
    /// The pull's own merge is gone, so the person must not read that the pull is still in the middle of one, nor be told
    /// to abort a merge that is not the pull's.
    /// </summary>
    [Theory]
    [InlineData(PullingCommand.Pull)]
    [InlineData(PullingCommand.Push)]
    [InlineData(PullingCommand.ReturnToDefault)]
    public async Task Another_merge_that_is_open_when_the_merge_of_the_pull_is_gone_is_not_reported_as_the_merge_of_the_pull(PullingCommand command)
    {
        var repo = DivergedClone(localFile: "README.md");
        using var job = new CancellationTokenSource();
        Task<string>? meanwhile = null;
        // The last step of the pull that holds the repository. The next turn is somebody's, and the abort waits behind it.
        _commandLine.On("ls-files --unmerged", async (run, _) =>
        {
            var result = await run();
            meanwhile = InTheNextTurnAsync(repo, () => Act(repo, SomebodyMeanwhile.OpensAnotherMerge));
            // Return to Default undoes the merge of its pull only when it is cancelled.
            if (command == PullingCommand.ReturnToDefault)
                await job.CancelAsync();
            return result;
        });

        var response = await RunAsync(command, job.Token);

        Assert.NotNull(meanwhile);
        Assert.Equal(await meanwhile, Snapshot(repo));
        Assert.False(response.Success);
        Assert.Equal(repo, response.MergeLeftOpenIn);
        Assert.NotNull(response.ErrorMessage);
        Assert.False(response.ErrorMessage.StartsWith("The pull stopped in the middle of a merge", StringComparison.Ordinal), response.ErrorMessage);
        Assert.DoesNotContain("abort it", response.ErrorMessage, StringComparison.Ordinal);
        Assert.StartsWith("Another merge is open in this repository.", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("The pull's own merge is already gone.", response.ErrorMessage, StringComparison.Ordinal);
    }

    private static void Act(string repo, SomebodyMeanwhile somebody)
    {
        Assert.True(File.Exists(Path.Combine(repo, ".git", "MERGE_HEAD")), "the pull must have left its merge open for this test");
        if (somebody == SomebodyMeanwhile.LeavesTheMerge)
            return;

        Git(repo, "merge --abort");
        if (somebody != SomebodyMeanwhile.OpensAnotherMerge)
            return;

        // Another commit, and a merge that "git merge --abort" would undo with the resolution in it.
        Git(repo, "checkout -q -b side");
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "side\n");
        Git(repo, "commit -q -a -m side");
        Git(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "mine\n");
        Git(repo, "commit -q -a -m mine");
        GitConfigTestSupport.Git(repo, "merge side", allowFailure: true);
        Assert.Contains("tracked.txt", Git(repo, "ls-files --unmerged"), StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "my half-done resolution\n");
    }

    private sealed class CancelsAfterReading(IRepositoryStateProbe inner, CancellationTokenSource job, Action? beforeCancel = null) : IRepositoryStateProbe
    {
        public async Task<RepositoryStateCapture> CaptureAsync(string repoPath, RepositoryStateProbeOptions options, CancellationToken ct = default)
        {
            var state = await inner.CaptureAsync(repoPath, options, ct);
            beforeCancel?.Invoke();
            await job.CancelAsync();
            return state;
        }
    }

    /// <summary>
    /// The real git pull runs to its conflict; then <paramref name="then"/> runs, the job is cancelled, and the process
    /// call ends the way it does for a cancel while git runs.
    /// </summary>
    private void CancelWhenThePullHasConflicted(CancellationTokenSource job, Action then)
    {
        _commandLine.Match = "pull --no-rebase";
        _commandLine.AfterExit = () =>
        {
            then();
            job.Cancel();
            job.Token.ThrowIfCancellationRequested();
        };
    }

    private async Task<(bool Success, string? ErrorMessage, string? MergeLeftOpenIn)> RunAsync(PullingCommand command, CancellationToken cancellationToken)
    {
        var versionProviders = CapabilityTestDoubles.RealFactory(_git);
        var capabilities = RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: false);
        switch (command)
        {
            case PullingCommand.Pull:
                var pulled = await PullAsync(cancellationToken: cancellationToken);
                return (pulled.Success, pulled.ErrorMessage, pulled.MergeAbortFailed ? pulled.MergeLeftOpenIn : null);
            case PullingCommand.Push:
                var pushed = await new PushRepositoryCommand(
                        _git, _reader, new CountingCsProjFileService(), versionProviders, new GitRemoteIntegrateService(_git, _reader),
                        new Hub.HubConnectionProvider(), NullLogger<PushRepositoryCommand>.Instance)
                    .ExecuteAsync(new PushRepositoryRequest
                    {
                        WorkspaceRoot = _root, WorkspaceName = "ws", RepositoryName = "repo", WorkspaceId = 1, RepositoryId = 2, Capabilities = capabilities,
                    }, cancellationToken);
                return (pushed.Success, pushed.ErrorMessage, pushed.MergeAbortFailed ? pushed.MergeLeftOpenIn : null);
            default:
                var returned = await new ReturnToDefaultBranchCommand(
                        _git, _reader, new RepositoryStateProbe(_reader, new CountingCsProjFileService(), versionProviders),
                        NullLogger<ReturnToDefaultBranchCommand>.Instance)
                    .ExecuteAsync(new ReturnToDefaultBranchRequest
                    {
                        WorkspaceRoot = _root, WorkspaceName = "ws", RepositoryName = "repo", CurrentBranchName = "main", Capabilities = capabilities,
                    }, cancellationToken);
                return (returned.Success, returned.ErrorMessage, returned.MergeAbortFailed ? returned.MergeLeftOpenIn : null);
        }
    }

    /// <summary>The clone behind the remote with a local commit to <paramref name="localFile"/> and an untracked file.</summary>
    private string DivergedClone(string localFile)
    {
        var repo = GitScenarios.CloneBehindRemote(_root);
        File.WriteAllText(Path.Combine(repo, localFile), "my commit\n");
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "tracked\n");
        Git(repo, "add -A");
        Git(repo, "commit -q -m local");
        File.WriteAllText(Path.Combine(repo, "untracked.txt"), "my untracked file\n");
        return repo;
    }

    /// <summary>
    /// Leaves <paramref name="operation"/> stopped at a conflict in <c>shared.txt</c> with a half-done resolution, on top
    /// of a local commit, with an untracked file beside it.
    /// </summary>
    private static void StartOperation(string repo, string operation, bool resolutionStaged)
    {
        Git(repo, "checkout -q -b side");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "side\n");
        Git(repo, "add -A");
        Git(repo, "commit -q -m side");
        Git(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "mine\n");
        Git(repo, "add -A");
        Git(repo, "commit -q -m local");
        GitConfigTestSupport.Git(repo, $"{operation} side", allowFailure: true);
        Assert.Contains("shared.txt", Git(repo, "ls-files --unmerged"), StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(repo, "shared.txt"), "my half-done resolution\n");
        if (resolutionStaged)
            Git(repo, "add shared.txt");
        File.WriteAllText(Path.Combine(repo, "untracked.txt"), "my untracked file\n");
    }

    /// <summary>
    /// A rebase of one local commit that stopped at a command, with nothing changed and nothing staged: git itself would
    /// let a pull merge into the detached HEAD.
    /// </summary>
    private static void StopInARebaseWithoutChanges(string repo)
    {
        File.WriteAllText(Path.Combine(repo, "local.txt"), "mine\n");
        Git(repo, "add -A");
        Git(repo, "commit -q -m local");
        GitConfigTestSupport.Git(repo, "rebase -q -x false HEAD~1", allowFailure: true);
        Assert.True(Directory.Exists(Path.Combine(repo, ".git", "rebase-merge")), "the rebase must have stopped for this test");
    }

    /// <summary>A read only repository is only pulled without local commits, so the merge starts from the remote's commit.</summary>
    private static void StartOperationWithoutLocalCommit(string repo)
    {
        Git(repo, "checkout -q -b side");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "side\n");
        Git(repo, "add -A");
        Git(repo, "commit -q -m side");
        Git(repo, "checkout -q main");
        Git(repo, "merge -q --no-ff --no-commit side");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "my edit of the merge\n");
    }

    private Task<CommitSyncRepositoryResponse> PullAsync(bool pullOnly = false, string workspace = "ws", CancellationToken cancellationToken = default)
    {
        var versionProviders = CapabilityTestDoubles.RealFactory(_git);
        var command = new CommitSyncRepositoryCommand(
            _git,
            new GitRemoteIntegrateService(_git, _reader),
            new RepositoryStateProbe(_reader, new CountingCsProjFileService(), versionProviders),
            versionProviders);
        return command.ExecuteAsync(new CommitSyncRepositoryRequest
        {
            WorkspaceRoot = _root,
            WorkspaceName = workspace,
            RepositoryName = "repo",
            WorkspaceId = 1,
            RepositoryId = 2,
            Capabilities = RepositoryOperationCapabilities.For(calculateVersion: false, discoverProjects: false),
            PullOnly = pullOnly,
            SkipPush = true,
        }, cancellationToken);
    }

    /// <summary>HEAD, the branch, the operation in progress, the index with its conflict stages, and every file.</summary>
    private static string Snapshot(string repo)
    {
        var gitDir = Path.GetFullPath(Path.Combine(repo, Git(repo, "rev-parse --git-dir").Trim()));
        string[] markers = ["MERGE_HEAD", "CHERRY_PICK_HEAD", "rebase-merge", "rebase-apply"];
        var files = Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(repo, f).Replace('\\', '/'))
            .Where(f => f != ".git" && !f.StartsWith(".git/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(f => $"{f}: {Read(repo, f)}");
        return string.Join('\n',
        [
            "HEAD " + Git(repo, "rev-parse HEAD").Trim(),
            "branch " + GitConfigTestSupport.Git(repo, "symbolic-ref -q HEAD", allowFailure: true).Trim(),
            "in progress " + string.Join(' ', markers.Where(m => Path.Exists(Path.Combine(gitDir, m)))),
            "index", Git(repo, "ls-files --stage"),
            "files", .. files,
        ]);
    }

    private static string Read(string repo, string file) => File.ReadAllText(Path.Combine(repo, file)).Replace("\r\n", "\n");

    private static string Git(string repo, string args) => GitConfigTestSupport.Git(repo, args);

    /// <summary>
    /// Runs <see cref="Action"/> just before the first process whose arguments contain <see cref="Match"/>, and
    /// <see cref="AfterExit"/> when it has ended.
    /// </summary>
    private sealed class BeforeCommand(ICommandLineLauncher inner) : PassingCommandLine(inner)
    {
        public string? Match { get; set; }

        public Action? Action { get; set; }

        public Action? AfterExit { get; set; }

        /// <summary>The arguments of every process that reached this service.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Started { get; } = [];

        private Func<Func<Task<CommandLineResult>>, CancellationToken, Task<CommandLineResult>>? _instead;

        /// <summary><paramref name="instead"/> answers for the first process whose arguments contain <paramref name="match"/>; its first argument runs it.</summary>
        public void On(string match, Func<Func<Task<CommandLineResult>>, CancellationToken, Task<CommandLineResult>> instead) => (Match, _instead) = (match, instead);

        protected override async Task<CommandLineResult> OnRunAsync(CommandLineCall call, Func<CancellationToken, Task<CommandLineResult>> run, CancellationToken cancellationToken)
        {
            Started.Enqueue(call.Arguments);
            if (Match is not null && call.Arguments.Contains(Match, StringComparison.Ordinal))
            {
                Match = null;
                if (_instead is { } instead)
                {
                    _instead = null;
                    return await instead(() => run(cancellationToken), cancellationToken);
                }

                Action?.Invoke();
                if (AfterExit is { } afterExit)
                {
                    AfterExit = null;
                    var result = await run(cancellationToken);
                    afterExit();
                    return result;
                }
            }

            return await run(cancellationToken);
        }
    }

    /// <summary>Records every process a command asks for, also one the folder leases refuse to start.</summary>
    private sealed class AskedCommandLine(ICommandLineService inner) : ICommandLineService
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = [];

        public Task<CommandLineResult> RunAsync(string fileName, string arguments, string? workingDirectory = null, string? stdin = null,
            CancellationToken cancellationToken = default, bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false,
            TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            Calls.Enqueue(arguments);
            return inner.RunAsync(fileName, arguments, workingDirectory, stdin, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);
        }

        public Task<CommandLineResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, byte[]? stdinBytes = null,
            CancellationToken cancellationToken = default, bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false,
            TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            Calls.Enqueue(string.Join(' ', arguments));
            return inner.RunAsync(fileName, arguments, workingDirectory, stdinBytes, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);
        }
    }

    /// <summary>Says when a git command has queued for its turn in a repository.</summary>
    private sealed class RunnerLog : ILogger<GitProcessRunner>
    {
        public TaskCompletionSource Waits { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Waiting for the turn", StringComparison.Ordinal))
                Waits.TrySetResult();
        }
    }
}
