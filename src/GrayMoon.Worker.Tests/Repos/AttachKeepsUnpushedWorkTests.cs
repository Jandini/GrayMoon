using GrayMoon.Common;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests.Repos;

/// <summary>
/// Attaching a folder that already is the repository never takes work away. "HEAD could not be read" is not "there are
/// no commits yet": only the second one may be followed by the checkout of the default branch, which moves the branch and
/// resets the index.
/// </summary>
/// <remarks>The set-up makes commits, all of them in a throwaway folder with a remote that is a folder too.</remarks>
[Trait("Category", "Slow")]
public sealed class AttachKeepsUnpushedWorkTests : IDisposable
{
    private readonly NestedRepositoryScenario _scenario = Create();
    private readonly WorkerCommandHost _host = new();
    private readonly string _unpushed;
    private readonly string _pushed;

    public AttachKeepsUnpushedWorkTests()
    {
        // One commit that only this repository has, a staged file, and an edit of it that is not staged: the staged
        // version is then nowhere but in the index.
        File.WriteAllText(Path.Combine(Repository, "mine.txt"), "committed, not pushed\n");
        NestedRepositoryScenario.Git(Repository, "add mine.txt");
        NestedRepositoryScenario.Git(Repository, "commit -q -m \"Not pushed\"");
        File.WriteAllText(Path.Combine(Repository, "staged.txt"), "staged\n");
        NestedRepositoryScenario.Git(Repository, "add staged.txt");
        File.WriteAllText(Path.Combine(Repository, "staged.txt"), "edited after staging\n");
        _unpushed = NestedRepositoryScenario.Git(Repository, "rev-parse HEAD");
        _pushed = NestedRepositoryScenario.Git(Repository, "rev-parse origin/main");
        Assert.NotEqual(_pushed, _unpushed);
    }

    private string Repository => _scenario.Nested;

    private string Remote => Path.Combine(_scenario.Root, "nested-remote.git");

    private string IndexLock => Path.Combine(Repository, ".git", "index.lock");

    private string BranchFile => Path.Combine(Repository, ".git", "refs", "heads", "main");

    public void Dispose()
    {
        _host.Dispose();
        _scenario.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_timeout_while_HEAD_is_read_is_a_failure_and_moves_nothing(bool everyReadBeforeTheFetch)
    {
        // The failure real git cannot be made to give. Everything after it is real git.
        var answered = 0;
        _host.Processes.AnswerInstead = start =>
        {
            var fetched = _host.Processes.Starts.Any(s => s.Arguments.StartsWith("fetch ", StringComparison.Ordinal));
            if (fetched || (answered > 0 && !everyReadBeforeTheFetch))
                return null;
            answered++;
            return new CommandLineResult(-1, null, "The command timed out.");
        };

        await AssertRefusedAndUnchangedAsync("could not be read");
        Assert.True(answered > 0);
        Assert.DoesNotContain(_host.Processes.Starts, start => start.Arguments.StartsWith("fetch ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("empty", "real")]
    [InlineData("empty", "new commits")]
    [InlineData("empty", "succeeds")]
    [InlineData("garbage", "real")]
    [InlineData("garbage", "new commits")]
    [InlineData("garbage", "succeeds")]
    [InlineData("gone", "real")]
    [InlineData("gone", "new commits")]
    [InlineData("gone", "new commits to the staged file")]
    public async Task A_branch_whose_ref_file_is_damaged_is_a_failure_and_moves_nothing(string file, string fetch)
    {
        // An empty file is what a power loss leaves. A file that is gone reads exactly like "no commits yet"; only the
        // reflog of the branch still says that there were commits.
        // "succeeds": a git that does not look at the other refs on a fetch.
        if (file == "gone")
            File.Delete(BranchFile);
        else
            File.WriteAllText(BranchFile, file == "empty" ? "" : "not a commit\n");
        if (fetch.StartsWith("new commits", StringComparison.Ordinal))
            PushFromAnotherClone(fetch == "new commits" ? "theirs.txt" : "staged.txt");
        if (fetch == "succeeds")
        {
            _host.Processes.AnswerInstead = start =>
                start.Arguments.StartsWith("fetch ", StringComparison.Ordinal) ? new CommandLineResult(0, "", "") : null;
        }

        await AssertRefusedAndUnchangedAsync("could not be read");
    }

    [Fact]
    public async Task A_missing_commit_object_is_a_failure_and_moves_nothing()
    {
        var file = Path.Combine(Repository, ".git", "objects", _unpushed[..2], _unpushed[2..]);
        File.SetAttributes(file, FileAttributes.Normal);
        File.Delete(file);

        await AssertRefusedAndUnchangedAsync("could not be read");
    }

    [Fact]
    public async Task A_default_branch_with_unpushed_commits_is_not_moved_when_HEAD_is_on_a_branch_without_commits()
    {
        // "git checkout --orphan" leaves this: HEAD really has no commits, and the branch the attach checks out exists.
        NestedRepositoryScenario.Git(Repository, "symbolic-ref HEAD refs/heads/fresh");

        await AssertRefusedAndUnchangedAsync("already has a branch 'main'");
    }

    [Fact]
    public async Task A_lost_default_branch_is_not_created_again_when_HEAD_is_on_a_branch_without_commits()
    {
        NestedRepositoryScenario.Git(Repository, "symbolic-ref HEAD refs/heads/fresh");
        File.Delete(BranchFile);

        await AssertRefusedAndUnchangedAsync("'main'");
    }

    [Fact]
    public async Task The_checkout_that_keeps_files_does_not_move_an_existing_branch_for_any_caller()
    {
        NestedRepositoryScenario.Git(Repository, "symbolic-ref HEAD refs/heads/fresh");
        NestedRepositoryScenario.Git(Repository, "read-tree --empty");

        await AssertDirectCallRefusedAsync(KeepFilesCheckoutFailure.BranchAtAnotherCommit);
    }

    [Fact]
    public async Task The_checkout_that_keeps_files_does_not_replace_a_lost_branch_for_any_caller()
    {
        // Only the reflog still says that the branch had commits.
        NestedRepositoryScenario.Git(Repository, "symbolic-ref HEAD refs/heads/fresh");
        NestedRepositoryScenario.Git(Repository, "read-tree --empty");
        File.Delete(BranchFile);

        await AssertDirectCallRefusedAsync(KeepFilesCheckoutFailure.BranchNotReadable);
    }

    [Fact]
    public async Task A_branch_that_appears_after_the_checks_is_not_moved()
    {
        // Another program creates the branch between the last read and the write: only git itself can refuse then.
        NestedRepositoryScenario.Git(Repository, "symbolic-ref HEAD refs/heads/fresh");
        NestedRepositoryScenario.Git(Repository, "read-tree --empty");
        NestedRepositoryScenario.Git(Repository, "update-ref -d refs/heads/main");
        _host.Processes.BeforeStart = start =>
        {
            if (start.Arguments.StartsWith("update-ref ", StringComparison.Ordinal))
                NestedRepositoryScenario.Git(Repository, $"update-ref refs/heads/main {_unpushed}");
        };

        var result = await _host.Get<IGitService>().CheckoutTrackingKeepingFilesAsync(Repository, "main", CancellationToken.None);

        Assert.Equal(KeepFilesCheckoutFailure.GitFailed, result.Failure);
        Assert.Contains("already exists", result.GitMessage);
        Assert.Equal(_unpushed, NestedRepositoryScenario.Git(Repository, "rev-parse main"));
        Assert.Equal("ref: refs/heads/fresh", File.ReadAllText(Path.Combine(Repository, ".git", "HEAD")).Trim());
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(-1, false)]
    [InlineData(128, false)]
    public async Task A_checkout_that_was_stopped_ends_the_attach(int exitCode, bool leavesLock)
    {
        // A git that is stopped at the time limit cannot take its lock away any more.
        StartOverWithoutCommits();
        _host.Processes.AnswerInstead = start =>
        {
            if (!start.Arguments.StartsWith("checkout ", StringComparison.Ordinal))
                return null;
            if (leavesLock)
                File.WriteAllText(IndexLock, "");
            return new CommandLineResult(exitCode, null, "The checkout was stopped.");
        };

        await AssertRefusedAndUnchangedAsync("The checkout was stopped.");
        AssertNoBranchWasSet();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lock_that_a_stopped_git_left_ends_the_attach(bool branchWasCreated)
    {
        // With the branch at origin's commit there is no plain checkout that would meet the lock first.
        StartOverWithoutCommits("other");
        NestedRepositoryScenario.Git(Repository, "fetch -q origin");
        if (branchWasCreated)
            NestedRepositoryScenario.Git(Repository, "update-ref refs/heads/main refs/remotes/origin/main");
        File.WriteAllText(IndexLock, "");

        await AssertRefusedAndUnchangedAsync("index.lock");
        AssertNoBranchWasSet();

        // The person takes the lock away, and the same attach is finished.
        File.Delete(IndexLock);
        AssertFinished(await AttachAsync());
    }

    [Fact]
    public async Task An_unreadable_branch_of_the_remote_is_not_called_a_branch_at_another_commit()
    {
        NestedRepositoryScenario.Git(Repository, "symbolic-ref HEAD refs/heads/fresh");
        var fetched = 0;
        _host.Processes.AnswerInstead = start =>
            start.Arguments.Contains("refs/remotes/origin/main", StringComparison.Ordinal) && ++fetched > 1
                ? new CommandLineResult(-1, null, "The command timed out.")
                : null;

        await AssertRefusedAndUnchangedAsync("on the remote could not be read");
        Assert.True(fetched > 1);
    }

    [Fact]
    public async Task A_name_that_is_not_valid_is_called_that()
    {
        // The remote names its default branch, so any text can arrive here.
        StartOverWithoutCommits();
        _host.Processes.AnswerInstead = start =>
            start.Arguments.Contains("ls-remote", StringComparison.Ordinal) ? new CommandLineResult(0, "ref: refs/heads/ma^in\tHEAD\n", "")
            : start.Arguments.Contains("refs/remotes/origin/ma^in", StringComparison.Ordinal) ? new CommandLineResult(0, _pushed + "\n", "")
            : null;

        await AssertRefusedAndUnchangedAsync("'ma^in' is not a valid branch name.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_checkout_that_keeps_files_refuses_commits_and_staged_files_for_any_caller(bool withoutCommits)
    {
        if (withoutCommits)
            NestedRepositoryScenario.Git(Repository, "symbolic-ref HEAD refs/heads/fresh");

        await AssertDirectCallRefusedAsync(withoutCommits ? KeepFilesCheckoutFailure.HasStagedFiles : KeepFilesCheckoutFailure.HasCommits);
    }

    [Fact]
    public async Task A_healthy_repository_is_adopted_and_nothing_moves()
    {
        var before = State();

        var response = await AttachAsync();

        Assert.True(response.Success, response.ErrorMessage);
        Assert.True(response.AdoptedExisting);
        Assert.False(response.IsUnborn);
        Assert.Equal("main", response.Branch);
        Assert.Equal(before, State());
        Assert.Equal(_unpushed, NestedRepositoryScenario.Git(Repository, "rev-parse main"));
    }

    [Fact]
    public async Task A_repository_without_commits_is_checked_out_and_keeps_the_files_of_the_person()
    {
        // What an attach leaves that stopped before its checkout: the remote is set and there is no commit.
        StartOverWithoutCommits();

        var response = await AttachAsync();

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(response.AdoptedExisting);
        Assert.False(response.IsUnborn);
        Assert.Equal("main", response.Branch);
        Assert.Equal(["README.md"], response.KeptFiles);
        Assert.Equal(_pushed, NestedRepositoryScenario.Git(Repository, "rev-parse HEAD"));
        Assert.Equal("origin/main", NestedRepositoryScenario.Git(Repository, "rev-parse --abbrev-ref main@{upstream}"));
        Assert.Equal("nested edit\n", File.ReadAllText(Path.Combine(Repository, "README.md")));
        Assert.Equal("committed, not pushed\n", File.ReadAllText(Path.Combine(Repository, "mine.txt")));
        Assert.Equal("edited after staging\n", File.ReadAllText(Path.Combine(Repository, "staged.txt")));
    }

    [Fact]
    public async Task What_was_staged_before_the_first_commit_is_not_lost()
    {
        // The remote has a file of the same name, so the plain checkout refuses. The staged version differs from the file
        // in the folder and exists only in the index.
        StartOverWithoutCommits();
        PushFromAnotherClone("staged.txt");
        File.WriteAllText(Path.Combine(Repository, "staged.txt"), "staged\n");
        NestedRepositoryScenario.Git(Repository, "add staged.txt");
        File.WriteAllText(Path.Combine(Repository, "staged.txt"), "edited after staging\n");

        await AssertRefusedAndUnchangedAsync("staged files that are not committed yet: staged.txt.");
        Assert.False(File.Exists(BranchFile));
    }

    [Fact]
    public async Task A_new_repository_with_staged_files_the_remote_does_not_have_is_checked_out_with_them()
    {
        StartOverWithoutCommits();
        File.Delete(Path.Combine(Repository, "README.md"));
        NestedRepositoryScenario.Git(Repository, "add mine.txt");
        var staged = NestedRepositoryScenario.Git(Repository, "rev-parse :mine.txt");

        var response = await AttachAsync();

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal(_pushed, NestedRepositoryScenario.Git(Repository, "rev-parse HEAD"));
        Assert.Equal(staged, NestedRepositoryScenario.Git(Repository, "rev-parse :mine.txt"));
    }

    [Theory]
    [InlineData("other")]
    [InlineData("main")]
    public async Task An_attach_after_a_refused_checkout_is_finished(string unbornBranch)
    {
        StartOverWithoutCommits(unbornBranch);
        NestedRepositoryScenario.Git(Repository, "fetch -q origin");
        Assert.ThrowsAny<Exception>(() => NestedRepositoryScenario.Git(Repository, "checkout -b main --track origin/main"));
        Assert.False(Directory.Exists(Path.Combine(Repository, ".git", "logs", "refs", "heads")), "The refused checkout left a reflog.");
        Assert.Equal("", NestedRepositoryScenario.Git(Repository, "ls-files --cached"));

        AssertFinished(await AttachAsync());
    }

    [Fact]
    public async Task An_attach_that_stopped_after_it_created_the_branch_is_finished()
    {
        StartOverWithoutCommits("other");
        NestedRepositoryScenario.Git(Repository, "fetch -q origin");
        NestedRepositoryScenario.Git(Repository, "update-ref refs/heads/main refs/remotes/origin/main");

        AssertFinished(await AttachAsync());
    }

    [Fact]
    public async Task A_first_commit_that_was_undone_counts_as_no_commits()
    {
        // The reflog of HEAD stays; the branch and its reflog are gone on purpose.
        NestedRepositoryScenario.Git(Repository, "update-ref -d HEAD");
        NestedRepositoryScenario.Git(Repository, "read-tree --empty");
        Assert.True(File.Exists(Path.Combine(Repository, ".git", "logs", "HEAD")));

        AssertFinished(await AttachAsync());
    }

    [Theory]
    [InlineData(".git/info/exclude")]
    [InlineData(".gitignore")]
    public async Task An_ignored_file_that_the_repository_has_too_keeps_its_content(string ignoredBy)
    {
        StartOverWithoutCommits();
        File.WriteAllText(Path.Combine(Repository, ignoredBy), "README.md\n");

        AssertFinished(await AttachAsync());
    }

    [Fact]
    public async Task A_cancel_after_the_branch_was_created_does_not_leave_the_checkout_half_done()
    {
        StartOverWithoutCommits("other");
        using var cancel = new CancellationTokenSource();
        _host.Processes.BeforeStart = start =>
        {
            if (start.Arguments.StartsWith("symbolic-ref HEAD ", StringComparison.Ordinal))
                cancel.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AttachAsync(cancel.Token));

        Assert.Equal("main", NestedRepositoryScenario.Git(Repository, "branch --show-current"));
        Assert.Equal("README.md", NestedRepositoryScenario.Git(Repository, "ls-files --cached"));
        Assert.Equal("", NestedRepositoryScenario.Git(Repository, "diff --cached --name-only"));
        Assert.Equal("nested edit\n", File.ReadAllText(Path.Combine(Repository, "README.md")));
    }

    /// <summary>The default branch is checked out at origin's commit and the README of the person is still theirs.</summary>
    private void AssertFinished(AttachWorkspaceRepositoryResponse response)
    {
        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("main", response.Branch);
        Assert.False(response.IsUnborn);
        Assert.Equal(["README.md"], response.KeptFiles);
        Assert.Equal(_pushed, NestedRepositoryScenario.Git(Repository, "rev-parse HEAD"));
        Assert.Equal("nested edit\n", File.ReadAllText(Path.Combine(Repository, "README.md")));
    }

    private void StartOverWithoutCommits(string branch = "main")
    {
        BreakAt(Repository, BrokenGit.Removed);
        NestedRepositoryScenario.Git(Repository, $"init --initial-branch={branch}");
        NestedRepositoryScenario.Git(Repository, $"remote add origin \"{Remote}\"");
        NestedRepositoryScenario.Git(Repository, "config core.autocrlf false");
    }

    private async Task AssertDirectCallRefusedAsync(KeepFilesCheckoutFailure reason)
    {
        var before = State();

        var result = await _host.Get<IGitService>().CheckoutTrackingKeepingFilesAsync(Repository, "main", CancellationToken.None);

        Assert.Equal(before, State());
        Assert.Equal(reason, result.Failure);
        AssertNoBranchWasSet();
    }

    private void AssertNoBranchWasSet() =>
        Assert.DoesNotContain(_host.Processes.Starts, start => start.Arguments.StartsWith("update-ref ", StringComparison.Ordinal)
            || start.Arguments.StartsWith("symbolic-ref HEAD ", StringComparison.Ordinal));

    private async Task AssertRefusedAndUnchangedAsync(string reason)
    {
        var before = State();

        var response = await AttachAsync();

        var after = State();
        var answer = $"Success={response.Success}, AdoptedExisting={response.AdoptedExisting}, Branch={response.Branch}, {response.ErrorMessage}";
        var ran = string.Join(Environment.NewLine, _host.Processes.Starts.Select(start => start.Arguments));
        Assert.True(before == after, $"Before:\n{before}\nAfter:\n{after}\nAnswer: {answer}\nCommands:\n{ran}");
        Assert.False(response.Success, $"The attach reported success. {answer}\nCommands:\n{ran}");
        Assert.Contains(reason, response.ErrorMessage);
    }

    private async Task<AttachWorkspaceRepositoryResponse> AttachAsync(CancellationToken cancellationToken = default) =>
        Assert.IsType<AttachWorkspaceRepositoryResponse>(await _host.RunAsync("AttachWorkspaceRepository", new AttachWorkspaceRepositoryRequest
        {
            WorkspaceRoot = _scenario.Outer,
            WorkspaceName = _scenario.RepositoryName,
            CloneUrl = Remote,
            WorkspaceId = 1,
            RepositoryId = 5,
        }, cancellationToken));

    /// <summary>
    /// The branch, HEAD, the reflogs, the staged versions and the files of the person. Read from the files and with
    /// <c>ls-files</c>, because the other commands of git do not answer on a damaged ref.
    /// </summary>
    private string State()
    {
        var git = Path.Combine(Repository, ".git");
        var files = Directory.EnumerateFiles(Repository).Order(StringComparer.Ordinal)
            .Select(file => $"{Path.GetFileName(file)}: {File.ReadAllText(file).Trim()}");
        return string.Join('\n',
        [
            "HEAD " + Read(Path.Combine(git, "HEAD")),
            "main " + Read(BranchFile),
            "reflog HEAD " + Read(Path.Combine(git, "logs", "HEAD")),
            "reflog main " + Read(Path.Combine(git, "logs", "refs", "heads", "main")),
            "index " + NestedRepositoryScenario.Git(Repository, "ls-files --stage"),
            .. files,
        ]);

        static string Read(string file) => File.Exists(file) ? File.ReadAllText(file).Trim() : "(none)";
    }

    private void PushFromAnotherClone(string file)
    {
        var other = Path.Combine(_scenario.Root, "other");
        NestedRepositoryScenario.Git(_scenario.Root, $"clone -q \"{Remote}\" \"{other}\"");
        NestedRepositoryScenario.Git(other, "config user.email test@example.com");
        NestedRepositoryScenario.Git(other, "config user.name Test");
        NestedRepositoryScenario.Git(other, "config commit.gpgsign false");
        File.WriteAllText(Path.Combine(other, file), "from another clone\n");
        NestedRepositoryScenario.Git(other, "add -A");
        NestedRepositoryScenario.Git(other, "commit -q -m \"From another clone\"");
        NestedRepositoryScenario.Git(other, "push -q origin HEAD:main");
    }
}
