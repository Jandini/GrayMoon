using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Sync;

/// <summary>
/// Create Feature publishes the name of a parent branch that is only on this computer. Real git repositories: a bare
/// origin.git, the clone ws/repo, and a second clone that stands for another person.
/// </summary>
[Trait("Category", "Slow")]
public sealed class PublishBranchNameCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-pbn-").FullName;
    private readonly RecordingCommandLineService _recorder;
    private readonly GitService _git;
    private readonly PublishBranchNameCommand _command;
    private readonly PublishBranchNameCommand _commandWithoutToken;

    public PublishBranchNameCommandTests()
    {
        _recorder = new RecordingCommandLineService(
            new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions())));
        var runner = new GitProcessRunner(_recorder, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        var reader = new GitCliRepositoryReader(runner, NullLogger<GitCliRepositoryReader>.Instance);
        var git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, reader, new LibGit2SharpGitIgnoreService());
        _git = git;
        _command = new PublishBranchNameCommand(git, reader, new FixedToken());
        _commandWithoutToken = new PublishBranchNameCommand(git, reader, new NoWorkerToken());
    }

    public void Dispose() => TestDirectory.Delete(_root);

    private string Origin => Path.Combine(_root, "origin.git");

    [Fact]
    public async Task A_branch_that_is_only_local_needs_publication_and_the_inspection_pushes_nothing()
    {
        var repo = CloneOnLocalBranch();

        var response = await RunAsync(publish: false, Head(repo));

        Assert.Equal((true, PublishBranchNameVerdicts.NeedsPublication), (response.Success, response.Verdict));
        Assert.Null(response.UnpushedCommits);
        Assert.Equal(["refs/heads/main"], OriginBranches());
        Assert.DoesNotContain(_recorder.Commands, c => c.Contains("push"));
    }

    [Fact]
    public async Task Publish_creates_the_name_on_origin_at_the_inspected_commit_and_nothing_else()
    {
        var repo = CloneOnLocalBranch();
        var sha = Head(repo);

        var response = await RunAsync(publish: true, sha);

        Assert.Equal((true, PublishBranchNameVerdicts.Published), (response.Success, response.Verdict));
        Assert.Equal(["refs/heads/engineering", "refs/heads/main"], OriginBranches());
        Assert.Equal(sha, Git(Origin, "rev-parse refs/heads/engineering"));
        Assert.Equal(sha, Git(repo, "rev-parse refs/remotes/origin/engineering"));
        // The commit is named, so a commit made while the push runs is not carried along.
        var push = Assert.Single(_recorder.Commands, c => c.Contains("push"));
        Assert.Equal(
            ["push", "--porcelain", "--force-with-lease=refs/heads/engineering:", "--", "origin", $"{sha}:refs/heads/engineering"],
            push);
    }

    [Fact]
    public async Task It_works_in_a_worktree_whose_git_folder_is_a_file()
    {
        var repo = CloneOnLocalBranch();
        Git(repo, "worktree add -q -b other ../linked");
        Assert.True(File.Exists(Path.Combine(_root, "ws", "linked", ".git")));

        var inspected = await RunAsync(publish: false, Head(repo), branch: "other", repository: "linked");
        var published = await RunAsync(publish: true, Head(repo), branch: "other", repository: "linked");

        Assert.Equal(PublishBranchNameVerdicts.NeedsPublication, inspected.Verdict);
        Assert.Equal(PublishBranchNameVerdicts.Published, published.Verdict);
        Assert.Equal(["refs/heads/main", "refs/heads/other"], OriginBranches());
    }

    [Fact]
    public async Task Commits_another_branch_of_origin_has_are_not_unpushed()
    {
        var repo = CloneOnLocalBranch();
        Commit(repo, "one");
        Git(repo, "push -q origin HEAD:refs/heads/release");

        var response = await RunAsync(publish: false, Head(repo));

        Assert.Equal(PublishBranchNameVerdicts.NeedsPublication, response.Verdict);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commits_no_branch_of_origin_has_are_counted_and_never_uploaded(bool publish)
    {
        var repo = CloneOnLocalBranch();
        Commit(repo, "one");
        Commit(repo, "two");
        // Another remote that has them does not make them public on origin.
        Git(repo, "update-ref refs/remotes/backup/engineering HEAD");

        var response = await RunAsync(publish, Head(repo));

        Assert.Equal((false, PublishBranchNameVerdicts.UnpushedCommits, 2), (response.Success, response.Verdict, response.UnpushedCommits));
        Assert.Contains("2 commits", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["refs/heads/main"], OriginBranches());
        Assert.DoesNotContain(_recorder.Commands, c => c.Contains("push"));
    }

    [Fact]
    public async Task A_branch_somebody_else_published_is_already_there_also_when_this_one_is_ahead()
    {
        // D31 as clarified 2026-12-24: a parent that is on GitHub and merely ahead here is not refused.
        var repo = CloneOnLocalBranch();
        Git(OtherClone(), "push -q origin main:refs/heads/engineering");
        Commit(repo, "only here");

        var response = await RunAsync(publish: false, Head(repo));

        Assert.Equal((true, PublishBranchNameVerdicts.AlreadyOnRemote), (response.Success, response.Verdict));
    }

    [Theory]
    [InlineData("same commit")]
    [InlineData("another commit")]
    [InlineData("ahead here")]
    public async Task A_branch_on_origin_that_the_clone_does_not_fetch_is_already_there(string state)
    {
        // A single-branch clone: no fetch ever creates refs/remotes/origin/engineering here.
        var repo = CloneOnLocalBranch();
        Git(repo, "config remote.origin.fetch +refs/heads/main:refs/remotes/origin/main");
        var other = OtherClone();
        if (state == "another commit")
            Commit(other, "only on origin");
        Git(other, "push -q origin HEAD:refs/heads/engineering");
        if (state == "ahead here")
            Commit(repo, "only here");
        var onOrigin = Git(Origin, "rev-parse refs/heads/engineering");

        var response = await RunAsync(publish: false, Head(repo));

        Assert.Equal((true, PublishBranchNameVerdicts.AlreadyOnRemote, (string?)null), (response.Success, response.Verdict, response.ErrorMessage));
        Assert.Equal("", GitConfigTestSupport.Git(repo, "for-each-ref refs/remotes/origin/engineering").Trim());
        Assert.Equal(onOrigin, Git(Origin, "rev-parse refs/heads/engineering"));
    }

    [Fact]
    public async Task A_branch_on_origin_whose_name_only_ends_the_same_is_another_branch()
    {
        var repo = CloneOnLocalBranch();
        // git ls-remote matches the end of a ref name.
        Git(OtherClone(), "push -q origin main:refs/heads/team/refs/heads/engineering");

        var response = await RunAsync(publish: false, Head(repo));

        Assert.Equal(PublishBranchNameVerdicts.NeedsPublication, response.Verdict);
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("engineering")]
    [InlineData("abc1234")]
    [InlineData("")]
    public async Task The_push_itself_refuses_anything_but_a_full_commit_id(string sha)
    {
        var repo = CloneOnLocalBranch();

        var (verdict, error) = await _git.PublishBranchNameAsync(repo, "engineering", sha, "token", CancellationToken.None);

        Assert.Equal(PublishBranchNameVerdicts.Failed, verdict);
        Assert.Contains("full commit id", error, StringComparison.Ordinal);
        Assert.Empty(_recorder.Commands);
        Assert.Equal(["refs/heads/main"], OriginBranches());
    }

    [Fact]
    public async Task A_repository_without_origin_has_nothing_to_publish_to()
    {
        var repo = Path.Combine(_root, "ws", "repo");
        GitScenarios.CommittedRepository(repo);

        var response = await RunAsync(publish: false, Head(repo), branch: "main");

        Assert.Equal((true, PublishBranchNameVerdicts.NoRemote), (response.Success, response.Verdict));
        Assert.DoesNotContain(_recorder.Commands, c => c.Contains("fetch") || c.Contains("push"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_local_branch_that_moved_since_it_was_checked_is_not_published(bool publish)
    {
        var repo = CloneOnLocalBranch();
        var inspected = Head(repo);
        Commit(repo, "made after the check");

        var response = await RunAsync(publish, inspected);

        Assert.Equal((false, PublishBranchNameVerdicts.Moved), (response.Success, response.Verdict));
        Assert.Equal(["refs/heads/main"], OriginBranches());
    }

    [Fact]
    public async Task A_branch_that_appeared_on_origin_after_the_check_is_left_as_it_is_there()
    {
        var repo = CloneOnLocalBranch();
        var sha = Head(repo);
        Assert.Equal(PublishBranchNameVerdicts.NeedsPublication, (await RunAsync(publish: false, sha)).Verdict);
        var other = OtherClone();
        Commit(other, "work of somebody else");
        Git(other, "push -q origin HEAD:refs/heads/engineering");

        var response = await RunAsync(publish: true, sha);

        Assert.Equal((false, PublishBranchNameVerdicts.RemoteChanged), (response.Success, response.Verdict));
        Assert.Equal(Head(other), Git(Origin, "rev-parse refs/heads/engineering"));
    }

    [Fact]
    public async Task A_branch_that_appeared_on_origin_behind_the_local_one_is_not_fast_forwarded()
    {
        // Without the empty lease git would take this push as a plain fast-forward of somebody else's branch.
        var repo = CloneOnLocalBranch();
        var older = Head(repo);
        Commit(repo, "on origin/release");
        Git(repo, "push -q origin HEAD:refs/heads/release");
        Git(OtherClone(), $"push -q origin {older}:refs/heads/engineering");

        var response = await RunAsync(publish: true, Head(repo));

        Assert.Equal(PublishBranchNameVerdicts.RemoteChanged, response.Verdict);
        Assert.Equal(older, Git(Origin, "rev-parse refs/heads/engineering"));
    }

    [Fact]
    public async Task A_branch_that_appeared_on_origin_at_the_very_same_commit_is_already_there()
    {
        var repo = CloneOnLocalBranch();
        Git(OtherClone(), "push -q origin main:refs/heads/engineering");

        var response = await RunAsync(publish: true, Head(repo));

        Assert.Equal((true, PublishBranchNameVerdicts.AlreadyOnRemote), (response.Success, response.Verdict));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_origin_that_cannot_be_reached_fails_with_the_text_of_git(bool publish)
    {
        var repo = CloneOnLocalBranch();
        Directory.Move(Origin, Origin + ".gone");

        var response = await RunAsync(publish, Head(repo));

        Assert.Equal((false, PublishBranchNameVerdicts.Failed), (response.Success, response.Verdict));
        Assert.Contains("origin.git", response.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_push_the_remote_declines_fails_and_is_not_taken_for_a_changed_remote()
    {
        var repo = CloneOnLocalBranch();
        // A setting, not a hook: git on Linux ignores a hook file without the executable bit, and the push would succeed.
        Git(Origin, "config receive.hideRefs refs/heads/engineering");

        var response = await RunAsync(publish: true, Head(repo));

        Assert.Equal((false, PublishBranchNameVerdicts.Failed), (response.Success, response.Verdict));
        Assert.Contains("remote rejected", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("deny updating a hidden ref", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["refs/heads/main"], OriginBranches());
    }

    [Fact]
    public async Task Without_a_connector_token_nothing_is_contacted()
    {
        var repo = CloneOnLocalBranch();

        var response = await _commandWithoutToken.ExecuteAsync(Request(publish: true, Head(repo), "engineering", "repo"));

        Assert.Equal((false, PublishBranchNameVerdicts.Failed), (response.Success, response.Verdict));
        Assert.Contains("token", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["refs/heads/main"], OriginBranches());
    }

    [Theory]
    [InlineData("--force", null)]
    [InlineData("+main", null)]
    [InlineData("a..b", null)]
    [InlineData("main:refs/heads/other", null)]
    [InlineData("engineering", "HEAD")]
    [InlineData("engineering", "--all")]
    [InlineData("engineering", "abc1234")]
    public async Task A_name_or_commit_git_could_read_as_something_else_starts_no_git_process(string branch, string? sha)
    {
        CloneOnLocalBranch();

        var response = await RunAsync(publish: true, sha ?? new string('a', 40), branch);

        Assert.Equal((false, PublishBranchNameVerdicts.Failed), (response.Success, response.Verdict));
        Assert.Empty(_recorder.Commands);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("C:\\Windows")]
    public async Task A_repository_name_that_is_not_one_folder_name_is_refused(string repository)
    {
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(publish: true, new string('a', 40), repository: repository));
        Assert.Empty(_recorder.Commands);
    }

    /// <summary>ws/repo on the local branch engineering, at the commit of origin/main.</summary>
    private string CloneOnLocalBranch()
    {
        var repo = GitScenarios.ClonedRepository(_root, push: true);
        // The copied clone still names the template's origin.
        Git(repo, $"remote set-url origin \"{Origin}\"");
        Git(repo, "checkout -q -b engineering");
        return repo;
    }

    private string OtherClone()
    {
        Git(_root, $"clone -q \"{Origin}\" other");
        var other = Path.Combine(_root, "other");
        Git(other, "config user.email other@example.com");
        Git(other, "config user.name Other");
        return other;
    }

    private static void Commit(string repo, string text)
    {
        File.WriteAllText(Path.Combine(repo, "file.txt"), text + "\n");
        Git(repo, "add -A");
        Git(repo, $"commit -q -m \"{text}\"");
    }

    private static string Head(string repo) => Git(repo, "rev-parse HEAD");

    private string[] OriginBranches() =>
        Git(Origin, "for-each-ref --format=%(refname)").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private Task<PublishBranchNameResponse> RunAsync(bool publish, string sha, string branch = "engineering", string repository = "repo")
        => _command.ExecuteAsync(Request(publish, sha, branch, repository));

    private PublishBranchNameRequest Request(bool publish, string sha, string branch, string repository) => new()
    {
        WorkspaceRoot = _root,
        WorkspaceName = "ws",
        RepositoryName = repository,
        RepositoryId = 7,
        BranchName = branch,
        ExpectedSha = sha,
        Publish = publish,
    };

    private static string Git(string workingDirectory, string args) => GitConfigTestSupport.Git(workingDirectory, args).Trim();

    private sealed class FixedToken : IWorkerTokenProvider
    {
        public Task<string?> GetTokenForRepositoryAsync(int repositoryId, CancellationToken cancellationToken) => Task.FromResult<string?>("token");

        public void InvalidateByConnectorId(int connectorId) { }
    }

    /// <summary>The argument list of every git process, without --version (which only picks how the token travels).</summary>
    private sealed class RecordingCommandLineService(ICommandLineService inner) : ICommandLineService
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string[]> _commands = new();

        public IReadOnlyCollection<string[]> Commands => _commands;

        public Task<CommandLineResult> RunAsync(
            string fileName, string arguments, string? workingDirectory = null, string? stdin = null, CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false, TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            if (arguments != "--version")
                _commands.Enqueue(arguments.Split(' '));
            return inner.RunAsync(fileName, arguments, workingDirectory, stdin, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);
        }

        public Task<CommandLineResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, byte[]? stdin = null, CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false, TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            _commands.Enqueue([.. arguments]);
            return inner.RunAsync(fileName, arguments, workingDirectory, stdin, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);
        }
    }
}
