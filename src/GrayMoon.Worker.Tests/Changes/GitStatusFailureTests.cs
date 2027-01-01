using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>A status with line counts runs three git processes at once. Its answer means that all of them have ended.</summary>
public sealed class GitStatusFailureTests : IDisposable
{
    private readonly string _repo = TestDirectory.Create("status-failure");

    public void Dispose() => TestDirectory.Delete(_repo);

    [Fact]
    public async Task A_status_that_fails_is_answered_when_the_counts_beside_it_have_ended()
    {
        var git = new HeldCounts();
        var service = new GitCliRepositoryGitChangesService(
            new GitProcessRunner(git, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance),
            new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance);

        var status = service.GetStatusAsync(_repo, 1, CancellationToken.None, includeLineStats: true);
        await git.AreCounting;
        Assert.False(status.IsCompleted);

        git.End();
        var result = await status;
        Assert.Equal((false, "GitStatusFailed", "fatal: broken"), (result.Success, result.ErrorCode, result.ErrorMessage));
    }

    /// <summary>The status fails at once; the counts end when the test says so.</summary>
    private sealed class HeldCounts : ICommandLineService
    {
        private readonly TaskCompletionSource _areCounting = new();
        private readonly TaskCompletionSource<CommandLineResult> _counts = new();
        private int _started;

        public Task AreCounting => _areCounting.Task;

        public void End() => _counts.SetResult(new CommandLineResult(128, null, "fatal: broken"));

        public Task<CommandLineResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, byte[]? stdin = null, CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false, TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            if (!arguments.Contains("--numstat"))
                return Task.FromResult(new CommandLineResult(128, null, "fatal: broken"));
            if (Interlocked.Increment(ref _started) == 2)
                _areCounting.SetResult();
            return _counts.Task;
        }

        public Task<CommandLineResult> RunAsync(
            string fileName, string arguments, string? workingDirectory = null, string? stdin = null, CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false, TimeSpan? timeout = null, TimeSpan? idleTimeout = null) =>
            throw new NotSupportedException();
    }
}
