using GrayMoon.Abstractions.Workspaces;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// A pull never touches a checkout with an unfinished merge, rebase or cherry-pick, and a pull that could not be
/// completed leaves the checkout as it was. Real git: every checkout starts with local commits and local changes that a
/// wrong pull would destroy, and the whole checkout (HEAD, branch, index, files) is compared before and after.
/// </summary>
public sealed class PullSafetyTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("pull-safety");
    private readonly BeforeCommand _commandLine;
    private readonly GitService _git;
    private readonly GitCliRepositoryReader _reader;

    public PullSafetyTests()
    {
        _commandLine = new BeforeCommand(new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions())));
        var runner = new GitProcessRunner(_commandLine, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        _reader = new GitCliRepositoryReader(runner, NullLogger<GitCliRepositoryReader>.Instance);
        _git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, _reader, new LibGit2SharpGitIgnoreService());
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

    /// <summary>Runs <see cref="Action"/> just before the first process whose arguments contain <see cref="Match"/>.</summary>
    private sealed class BeforeCommand(ICommandLineLauncher inner) : PassingCommandLine(inner)
    {
        public string? Match { get; set; }

        public Action? Action { get; set; }

        protected override Task<CommandLineResult> OnRunAsync(CommandLineCall call, Func<CancellationToken, Task<CommandLineResult>> run, CancellationToken cancellationToken)
        {
            if (Match is not null && call.Arguments.Contains(Match, StringComparison.Ordinal))
            {
                Match = null;
                Action?.Invoke();
            }

            return run(cancellationToken);
        }
    }
}
