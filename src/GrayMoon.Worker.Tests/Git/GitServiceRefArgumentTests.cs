using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Git;

/// <summary>
/// A branch or tag name is put into a git command line, so a name git would read as an option, a refspec or a
/// revision expression must be refused before any git process is started.
/// </summary>
public sealed class GitServiceRefArgumentTests : IDisposable
{
    private readonly TempGitRepositoryFixture _repo = new();
    private readonly RecordingCommandLineService _recorder;
    private readonly GitService _git;

    public GitServiceRefArgumentTests()
    {
        var inner = new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions()));
        _recorder = new RecordingCommandLineService(inner);
        var runner = new GitProcessRunner(_recorder, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        var reader = new GitCliRepositoryReader(runner, NullLogger<GitCliRepositoryReader>.Instance);
        _git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, reader, new LibGit2SharpGitIgnoreService());
        _repo.CommitInitial();
    }

    public void Dispose() => _repo.Dispose();

    public static TheoryData<string> HostileNames => new()
    {
        "--force main",
        "--delete",
        ":main",
        "+main",
        "main --force",
        "main\" --force \"x",
        "main:refs/heads/other",
        "HEAD~1",
        "a..b",
    };

    [Theory]
    [MemberData(nameof(HostileNames))]
    public async Task Push_refuses_the_name_and_starts_no_git_process(string name)
    {
        var (success, error) = await _git.PushAsync(_repo.RepositoryPath, name, bearerToken: null);

        Assert.False(success);
        Assert.Contains("not a valid branch name", error, StringComparison.Ordinal);
        Assert.Empty(_recorder.Calls);
    }

    [Theory]
    [MemberData(nameof(HostileNames))]
    public async Task Pull_merge_checkout_delete_and_reset_refuse_the_name_and_start_no_git_process(string name)
    {
        var path = _repo.RepositoryPath;
        var ct = CancellationToken.None;

        Assert.False((await _git.PullAsync(path, name, null, ct)).Success);
        Assert.False((await _git.PullFastForwardOnlyAsync(path, name, null, ct)).Success);
        Assert.False((await _git.MergeFromRemoteAsync(path, name, ct)).Success);
        Assert.False((await _git.CheckoutBranchAsync(path, name, ct)).Success);
        Assert.False((await _git.CreateBranchAsync(path, name, "main", ct)).Success);
        Assert.False((await _git.DeleteBranchAsync(path, name, isRemote: true, force: false, ct)).Success);
        Assert.False((await _git.DeleteBranchAsync(path, name, isRemote: false, force: true, ct)).Success);
        Assert.False((await _git.ResetToRemoteAsync(path, name, keepChanges: false, ct)).Success);
        Assert.False((await _git.CheckoutTagAsync(path, name, ct)).Success);
        Assert.False((await _git.CheckoutTrackingAsync(path, name, ct)).Success);
        Assert.False((await _git.SetUnbornHeadAsync(path, name, ct)).Success);
        Assert.False((await _git.FetchMinimalAsync(path, name, null, null, ct)).Success);

        Assert.Empty(_recorder.Calls);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("feature/add-pdf")]
    [InlineData("release/1.2.x")]
    [InlineData("origin/main")]
    [InlineData("user@fix#123")]
    public void An_ordinary_name_is_accepted(string name) => Assert.True(GitRefArgument.IsSafe(name));

    [Fact]
    public async Task Checkout_of_an_ordinary_branch_still_runs()
    {
        _repo.RunGit("branch", "feature/ok");

        var (success, error) = await _git.CheckoutBranchAsync(_repo.RepositoryPath, "feature/ok", CancellationToken.None);

        Assert.True(success, error);
    }

    /// <summary>Records every process the git service asks for, then runs it.</summary>
    private sealed class RecordingCommandLineService(ICommandLineService inner) : ICommandLineService
    {
        public List<string> Calls { get; } = [];

        public Task<CommandLineResult> RunAsync(
            string fileName,
            string arguments,
            string? workingDirectory = null,
            string? stdin = null,
            CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false,
            bool mirrorFailureOutputAsStderr = false,
            TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            Calls.Add(arguments);
            return inner.RunAsync(fileName, arguments, workingDirectory, stdin, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout);
        }

        public Task<CommandLineResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            byte[]? stdinBytes = null,
            CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false,
            bool mirrorFailureOutputAsStderr = false,
            TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            Calls.Add(string.Join(" ", arguments));
            return inner.RunAsync(fileName, arguments, workingDirectory, stdinBytes, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout);
        }
    }
}
