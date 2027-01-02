using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>A status with line counts runs more git processes after the status. Its answer means that all of them have ended.</summary>
public sealed class GitStatusFailureTests : IDisposable
{
    private readonly string _repo = TestDirectory.Create("status-failure");

    public void Dispose() => TestDirectory.Delete(_repo);

    private Task<GitChangeStatusResult> ScanAsync(HeldCount git) =>
        new GitCliRepositoryGitChangesService(
            new GitProcessRunner(git, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance),
            new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance)
            .GetStatusAsync(_repo, 1, CancellationToken.None, includeLineStats: true);

    [Fact]
    public async Task A_status_that_fails_starts_no_counts()
    {
        var git = new HeldCount { FailsStatus = true };

        var result = await ScanAsync(git).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((false, "GitStatusFailed", "fatal: broken"), (result.Success, result.ErrorCode, result.ErrorMessage));
        Assert.Equal(0, git.Counts);
    }

    [Fact]
    public async Task A_count_that_throws_is_answered_when_the_one_beside_it_has_ended()
    {
        var git = new HeldCount();

        var status = ScanAsync(git);
        await git.IsCounting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(status.IsCompleted);

        git.End();
        await Assert.ThrowsAsync<PathUnderRemovalException>(() => status);
    }

    /// <summary>The count of the staged lines throws at once; the other one ends when the test says so.</summary>
    private sealed class HeldCount : ICommandLineService
    {
        private readonly TaskCompletionSource _isCounting = new();
        private readonly TaskCompletionSource<CommandLineResult> _count = new();
        private int _counts;

        public bool FailsStatus { get; init; }

        public int Counts => _counts;

        public Task IsCounting => _isCounting.Task;

        public void End() => _count.SetResult(new CommandLineResult(0, "", ""));

        public Task<CommandLineResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, byte[]? stdin = null, CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false, TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            if (!arguments.Contains("--numstat"))
            {
                return Task.FromResult(FailsStatus
                    ? new CommandLineResult(128, null, "fatal: broken")
                    : new CommandLineResult(0, arguments.Contains("status") ? "# branch.head main\0" : ".git", ""));
            }

            if (Interlocked.Increment(ref _counts) == 2)
                _isCounting.SetResult();
            return arguments.Contains("--cached") ? Task.FromException<CommandLineResult>(new PathUnderRemovalException(workingDirectory!)) : _count.Task;
        }

        public Task<CommandLineResult> RunAsync(
            string fileName, string arguments, string? workingDirectory = null, string? stdin = null, CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false, TimeSpan? timeout = null, TimeSpan? idleTimeout = null) =>
            throw new NotSupportedException();
    }
}
