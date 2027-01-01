using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>The line counts of a scan are those of Git, or there is a reason in their place. Never a number that is too low.</summary>
public sealed class GitLineCountTests : IDisposable
{
    private static readonly DateTime Earlier = new(2026, 11, 3, 4, 5, 6, DateTimeKind.Utc);

    private readonly TempGitRepositoryFixture _repo = new();
    private readonly WorktreeTestServices _services;
    private readonly Git _git = new();
    private readonly Clock _clock = new();
    private readonly CapturingLogger<GitCliRepositoryGitChangesService> _log = new();
    private readonly GitCliRepositoryGitChangesService _service;

    public GitLineCountTests()
    {
        _repo.CommitInitial("old.txt", "a\nb\n");
        _services = new WorktreeTestServices(_git);
        _service = new GitCliRepositoryGitChangesService(_services.Runner, new LibGit2SharpGitIgnoreService(), _log, _clock, _services.Access);
    }

    public void Dispose() => _repo.Dispose();

    private string PathOf(string name) => Path.Combine(_repo.RepositoryPath, name);

    private async Task<GitChangeSnapshot> ScanAsync()
    {
        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true);
        Assert.True(result.Success, result.ErrorMessage);
        return result.Snapshot!;
    }

    private void Write(string name, string text, DateTime? saved = null)
    {
        _repo.WriteFile(name, text);
        File.SetLastWriteTimeUtc(PathOf(name), saved ?? Earlier);
    }

    private static (int?, string?) Unstaged(GitChangeSnapshot snapshot) => (snapshot.Insertions, snapshot.LineStatsReason);

    /// <summary>What Git says about the new files when they are staged.</summary>
    private int LinesOfGit()
    {
        _repo.RunGit("add", "--all");
        return GitNumstatParser.Parse(_repo.RunGit("diff", "--cached", "--numstat").Stdout).Insertions;
    }

    /// <summary>A build of 2027-01-01 showed +120,040 for these files.</summary>
    [Fact]
    public async Task A_new_text_file_counts_at_any_size_as_Git_counts_it()
    {
        Write("small.txt", string.Concat(Enumerable.Repeat("line\n", 120_040)));
        Write("large.txt", string.Concat(Enumerable.Repeat(new string('x', 59) + "\n", 120_000)));
        Assert.True(new FileInfo(PathOf("large.txt")).Length > 5 * 1024 * 1024);

        Assert.Equal((240_040, null), Unstaged(await ScanAsync()));
        Assert.Equal(240_040, LinesOfGit());
    }

    /// <summary>Git looks for a zero byte in the first 8,000 bytes only.</summary>
    [Theory]
    [InlineData(7_999, 0)]
    [InlineData(8_000, 3)]
    [InlineData(200_000, 3)]
    public async Task A_new_file_is_binary_by_the_rule_of_Git(int zeroAt, int lines)
    {
        var bytes = new byte[300_000];
        Array.Fill(bytes, (byte)'x');
        (bytes[10], bytes[250_000], bytes[zeroAt]) = ((byte)'\n', (byte)'\n', 0);
        File.WriteAllBytes(PathOf("new.dat"), bytes);

        Assert.Equal((lines, null), Unstaged(await ScanAsync()));
        Assert.Equal(lines, LinesOfGit());
    }

    [Fact]
    public async Task An_empty_file_adds_no_line_and_a_last_line_without_an_end_counts()
    {
        Write("empty.txt", "");
        Write("one.txt", "one");
        Write("two.txt", "one\r\ntwo");

        Assert.Equal((3, null), Unstaged(await ScanAsync()));
        Assert.Equal(3, LinesOfGit());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_count_of_Git_that_fails_gives_a_reason_for_its_own_numbers_only(bool isStaged)
    {
        Write("old.txt", "a\nb\nc\n");
        _repo.RunGit("add", "--all");
        Write("old.txt", "a\nb\nc\nd\ne\n");
        Write("new.txt", "one\n");
        _git.Fails = arguments => arguments.Contains("--numstat") && arguments.Contains("--cached") == isStaged;
        // Without the numbers of Git the new files are not read, so this one is no reason.
        using var held = isStaged ? null : new FileStream(PathOf("new.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var snapshot = await ScanAsync();

        Assert.Equal(["new.txt", "old.txt"], snapshot.Changes.Select(c => c.Path).Distinct().Order());
        Assert.Equal(isStaged ? (3, 0, null) : (null, null, "NumstatFailed"), (snapshot.Insertions, snapshot.Deletions, snapshot.LineStatsReason));
        Assert.Equal(isStaged ? (null, null, "NumstatFailed") : (1, 0, null), (snapshot.StagedInsertions, snapshot.StagedDeletions, snapshot.StagedLineStatsReason));
        var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning).Message;
        Assert.Contains(_repo.RepositoryPath, warning);
        Assert.Contains("NumstatFailed", warning);
        Assert.Contains("fatal: broken", warning);
    }

    [Fact]
    public async Task A_scan_that_counts_has_no_reason_and_one_that_does_not_count_has_neither()
    {
        Write("new.txt", "one\n");

        var counted = await ScanAsync();
        var plain = (await _service.GetStatusAsync(_repo.RepositoryPath, 2, CancellationToken.None)).Snapshot!;

        Assert.Equal((1, 0, 0, 0, null, null),
            (counted.Insertions, counted.Deletions, counted.StagedInsertions, counted.StagedDeletions, counted.LineStatsReason, counted.StagedLineStatsReason));
        Assert.Equal((null, null, null, null), (plain.Insertions, plain.StagedInsertions, plain.LineStatsReason, plain.StagedLineStatsReason));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_file_that_cannot_be_read_is_a_reason_and_no_number(bool isLocked)
    {
        Write("new.txt", "one\n");
        Write("other.txt", "one\n");
        using var held = isLocked ? new FileStream(PathOf("new.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        if (!isLocked)
            _git.After = arguments =>
            {
                if (arguments.Contains("status"))
                    File.Delete(PathOf("new.txt"));
            };

        var snapshot = await ScanAsync();

        Assert.Equal((null, null, "NewFileNotRead"), (snapshot.Insertions, snapshot.Deletions, snapshot.LineStatsReason));
        Assert.Equal((0, 0, null), (snapshot.StagedInsertions, snapshot.StagedDeletions, snapshot.StagedLineStatsReason));
        Assert.Equal(2, snapshot.Changes.Count);
        Assert.Contains("new.txt", Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning).Message);
    }

    /// <summary>The list has it as one folder, and there is no file of this repository to read.</summary>
    [Fact]
    public async Task A_repository_in_the_repository_adds_no_lines()
    {
        using var inner = new TempGitRepositoryFixture(PathOf("inner"));
        inner.CommitInitial();
        Write("new.txt", "one\n");

        var snapshot = await ScanAsync();

        Assert.Contains(snapshot.Changes, c => c.Path == "inner/");
        Assert.Equal((1, null), Unstaged(snapshot));
    }

    /// <summary>Git stores where a link leads to, and that is one line.</summary>
    [FileLinkFact]
    public async Task A_link_inside_the_repository_is_one_line_wherever_it_leads()
    {
        Write("new.txt", "one\ntwo\n");
        File.CreateSymbolicLink(PathOf("link.txt"), "new.txt");
        File.CreateSymbolicLink(PathOf("dead.txt"), "nothing.txt");

        Assert.Equal((4, null), Unstaged(await ScanAsync()));
    }

    [Fact]
    public async Task A_save_of_one_file_reads_no_other_new_file_again()
    {
        Write("new.txt", "one\n");
        Write("other.txt", "one\ntwo\n");
        Assert.Equal((3, null), Unstaged(await ScanAsync()));

        Write("new.txt", "one\ntwo\nthree\n", Earlier.AddMinutes(1));
        // Nobody can open it now, so its lines can only be the kept ones.
        using var held = new FileStream(PathOf("other.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Equal((5, null), Unstaged(await ScanAsync()));
    }

    /// <summary>The size or the write time alone is enough to read a file again.</summary>
    [Theory]
    [InlineData("abc\n", 1)]
    [InlineData("abcde\n", 0)]
    public async Task A_save_that_keeps_the_size_or_the_time_is_read_again(string text, int minutesLater)
    {
        Write("new.txt", "a\nb\n");
        Assert.Equal((2, null), Unstaged(await ScanAsync()));

        Write("new.txt", text, Earlier.AddMinutes(minutesLater));

        Assert.Equal((1, null), Unstaged(await ScanAsync()));
    }

    /// <summary>A second save in the same moment can leave the time of the first one. Git reads such a file again too.</summary>
    [Fact]
    public async Task A_file_saved_in_the_moment_of_the_count_is_read_again()
    {
        var saved = Earlier;
        _clock.UtcNow = Earlier.AddSeconds(1);
        Write("new.txt", "a\nb\n", saved);
        Assert.Equal((2, null), Unstaged(await ScanAsync()));

        Write("new.txt", "abc\n", saved);

        Assert.Equal((1, null), Unstaged(await ScanAsync()));
    }

    [Fact]
    public async Task The_kept_counts_of_a_file_that_is_no_longer_new_and_of_a_forgotten_repository_are_gone()
    {
        Write("new.txt", "a\nb\n");
        Assert.Equal((2, null), Unstaged(await ScanAsync()));

        _repo.RunGit("add", "--all");
        Assert.Equal((0, null), Unstaged(await ScanAsync()));
        _repo.RunGit("reset");
        // Same size and time: only a count of its own can find the difference.
        Write("new.txt", "abc\n");
        Assert.Equal((1, null), Unstaged(await ScanAsync()));

        _service.Forget(_repo.RepositoryPath);
        Write("new.txt", "a\nb\n");
        Assert.Equal((2, null), Unstaged(await ScanAsync()));
    }

    [Fact]
    public async Task A_count_at_its_time_limit_gives_a_reason_and_the_next_one_goes_on_from_there()
    {
        Write("a.txt", "one\n");
        Write("b.txt", "one\n");
        Write("c.txt", "one\n");
        _clock.StepAtEachLook = TimeSpan.FromSeconds(12);

        var snapshot = await ScanAsync();
        Assert.Equal((null, null, "LineCountTimedOut"), (snapshot.Insertions, snapshot.Deletions, snapshot.LineStatsReason));
        Assert.Equal(3, snapshot.Changes.Count);

        _clock.StepAtEachLook = TimeSpan.Zero;
        using var held = new FileStream(PathOf("a.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal((3, null), Unstaged(await ScanAsync()));
    }

    /// <summary>Each block asks for the time, so one file cannot take longer.</summary>
    [Fact]
    public async Task One_very_large_file_stops_at_the_time_limit_too()
    {
        Write("large.txt", new string('x', 4_000_000));
        _clock.StepAtEachLook = TimeSpan.FromSeconds(5);

        Assert.Equal((null, "LineCountTimedOut"), Unstaged(await ScanAsync()));
    }

    [Fact]
    public async Task A_count_that_its_caller_cancelled_gives_no_snapshot()
    {
        Write("new.txt", new string('x', 4_000_000));
        using var cancel = new CancellationTokenSource();
        _clock.OnLook = cancel.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.GetStatusAsync(_repo.RepositoryPath, 1, cancel.Token, includeLineStats: true));
    }

    /// <summary>An open file keeps its folder on Windows, and a large one is open for long.</summary>
    [Fact]
    public async Task A_removal_of_the_folder_ends_a_count_and_does_not_wait_for_it()
    {
        Write("new.txt", new string('x', 4_000_000));
        Task<IRepositoryExclusiveScope>? removal = null;
        _clock.OnLook = () => removal ??= _services.Access.AcquireExclusiveAsync([_repo.RepositoryPath], CancellationToken.None);

        await Assert.ThrowsAsync<PathUnderRemovalException>(ScanAsync);
        (await removal!.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
    }

    /// <summary>The next scan compares the times: with the newer one here, the older count would look like the one of now.</summary>
    [Fact]
    public async Task A_save_during_the_count_is_newer_than_the_time_in_the_snapshot()
    {
        Write("old.txt", "a\nb\nc\n");
        _git.After = arguments =>
        {
            if (arguments.Contains("--numstat") && !arguments.Contains("--cached"))
                Write("old.txt", "a\nb\nc\nd\n", Earlier.AddMinutes(1));
        };

        var snapshot = await ScanAsync();

        Assert.Equal((1, Earlier.Ticks), (snapshot.Insertions, Assert.Single(snapshot.Changes).Stamp!.WriteTicks));
    }

    /// <summary>The real git, with what a test does to it.</summary>
    private sealed class Git : ICommandLineLauncher
    {
        private readonly ICommandLineLauncher _inner = WorktreeTestServices.NewCommandLine();

        /// <summary>The commands that answer with an error.</summary>
        public Func<IReadOnlyList<string>, bool>? Fails { get; set; }

        /// <summary>Runs after a git process has ended and before its answer is known.</summary>
        public Action<IReadOnlyList<string>>? After { get; set; }

        public Task<CommandLineResult> LaunchAsync(
            string fileName, string arguments, IReadOnlyDictionary<string, string?>? environment, string? workingDirectory, string? stdin,
            CancellationToken cancellationToken, bool streamStdout, bool streamStderr, TimeSpan? timeout, TimeSpan? idleTimeout) =>
            _inner.LaunchAsync(fileName, arguments, environment, workingDirectory, stdin, cancellationToken, streamStdout, streamStderr, timeout, idleTimeout);

        public async Task<CommandLineResult> LaunchAsync(
            string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?>? environment, string? workingDirectory, byte[]? stdin,
            CancellationToken cancellationToken, bool streamStdout, bool streamStderr, TimeSpan? timeout, TimeSpan? idleTimeout)
        {
            if (Fails?.Invoke(arguments) == true)
                return new CommandLineResult(128, null, "fatal: broken");
            var result = await _inner.LaunchAsync(
                fileName, arguments, environment, workingDirectory, stdin, cancellationToken, streamStdout, streamStderr, timeout, idleTimeout);
            After?.Invoke(arguments);
            return result;
        }
    }

    /// <summary>The real time, which a test makes go faster each time somebody looks.</summary>
    private sealed class Clock : TimeProvider
    {
        private long _ahead;

        public TimeSpan StepAtEachLook { get; set; }

        /// <summary>The time of day; the real one when a test sets none.</summary>
        public DateTime? UtcNow { get; set; }

        public override DateTimeOffset GetUtcNow() => UtcNow ?? base.GetUtcNow();

        public Action? OnLook { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            OnLook?.Invoke();
            return Interlocked.Add(ref _ahead, StepAtEachLook.Ticks) + DateTime.UtcNow.Ticks;
        }
    }
}
