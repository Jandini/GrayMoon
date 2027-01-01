using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Sync;

/// <summary>
/// Issue 572: a fetch that loses the ref lock to another git process (a "git pull" outside GrayMoon that fired the
/// checkout hook) exits 1 although the ref already holds the fetched commit. That is not an error to show: the fetch
/// runs once more, and only a second failure is reported.
/// </summary>
public sealed class FetchRefLockRaceTests
{
    // The output of the real incident (Worker log of 2026-12-03).
    private const string LostRaceOutput =
        "error: cannot lock ref 'refs/remotes/origin/main': is at 78009804ca47cb17baeb434626b91cabe599fbcf but expected 19ab351297bf5af389bc9999e71c5bdedd7e4605\n"
        + "From https://github.com/Jandini/GrayMoon\n"
        + " * branch              main       -> FETCH_HEAD\n"
        + " ! 19ab3512..78009804  main       -> origin/main  (unable to update local ref)\n";

    [Fact]
    public async Task A_fetch_that_lost_the_ref_lock_runs_again_and_succeeds()
    {
        var runs = 0;
        var retries = 0;

        var result = await GitService.RunFetchRetryingRefLockRaceAsync(
            () => Task.FromResult<(int, string?, string?)>(++runs == 1 ? (1, null, LostRaceOutput) : (0, null, null)),
            () => retries++);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, runs);
        Assert.Equal(1, retries);
    }

    [Fact]
    public async Task A_second_lost_lock_is_reported_and_there_is_no_third_run()
    {
        var runs = 0;

        var result = await GitService.RunFetchRetryingRefLockRaceAsync(
            () =>
            {
                runs++;
                return Task.FromResult<(int, string?, string?)>((1, null, LostRaceOutput));
            });

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(LostRaceOutput, result.Stderr);
        Assert.Equal(2, runs);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "fatal: Authentication failed for 'https://github.com/acme/api.git/'")]
    [InlineData(128, "fatal: couldn't find remote ref demo")]
    public async Task Success_and_other_failures_run_once(int exitCode, string? stderr)
    {
        var runs = 0;

        var result = await GitService.RunFetchRetryingRefLockRaceAsync(
            () =>
            {
                runs++;
                return Task.FromResult<(int, string?, string?)>((exitCode, null, stderr));
            });

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(1, runs);
    }

    [Theory]
    [InlineData(LostRaceOutput, true)]
    [InlineData("error: cannot lock ref 'refs/remotes/origin/main': Unable to create 'C:/r/.git/refs/remotes/origin/main.lock': File exists.", true)]
    [InlineData(" ! [new branch]      demo       -> origin/demo  (unable to update local ref)", true)]
    [InlineData("fatal: couldn't find remote ref demo", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Recognises_a_ref_that_changed_or_was_locked_during_the_fetch(string? output, bool expected)
    {
        Assert.Equal(expected, GitService.IsConcurrentRefUpdate(output));
    }
}
