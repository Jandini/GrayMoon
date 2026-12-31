using System.Diagnostics;
using System.Runtime.CompilerServices;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// How a change that is made outside GrayMoon reaches the snapshot that the Worker sends: the real watcher, the real
/// coordinator and real git in a linked worktree without hooks. Nothing here asks for a scan.
/// </summary>
/// <remarks>
/// These tests need real time: they ask whether, and how soon, Windows or Linux reports what git wrote, and no clock of a
/// test moves that. What the coordinator makes of the events is tested with a clock that stands still
/// (<see cref="GitStatusRefreshLongestWaitTests"/>). So they hold that every change arrives, not how soon: on a busy
/// machine its load would decide that. The times are always written to the output. The tests with many rounds, and the ones
/// with 1000 files, run only with <c>GRAYMOON_MEASURE_ARRIVAL=1</c>: they also hold the limits, which means something
/// only on a quiet development machine:
/// <c>dotnet test GrayMoon.Worker.Tests --filter "FullyQualifiedName~LiveChangeArrivalTests&amp;Category=Long"</c>.
/// </remarks>
public sealed class LiveChangeArrivalTests(ITestOutputHelper output) : IDisposable
{
    // After it a change counts as lost. Far more than a loaded machine needs, and it costs time only when the test fails.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private const string MeasureVariable = "GRAYMOON_MEASURE_ARRIVAL";

    // The limits of the live map: half of the changes, and 95 of 100, arrive within this time. Only the measuring tests hold them.
    private const double MedianLimitMs = 3000;
    private const double Percentile95LimitMs = 5000;

    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-live-arrival-").FullName;

    public void Dispose() => TestDirectory.Delete(_root);

    /// <summary>What happens to the worktree. <c>Prepare</c> is not measured and has arrived before <c>Act</c> starts.</summary>
    private sealed record Change(Action<string, int> Prepare, Action<string, int> Act);

    private static readonly Dictionary<string, Change> Changes = new()
    {
        ["save"] = new((_, _) => { }, (r, i) => Write(r, "README.md", $"edit {i}\n")),
        ["new file"] = new((_, _) => { }, (r, i) => Write(r, $"src/new{i}.cs", "new\n")),
        ["commit"] = new(Stage, (r, i) => Git(r, $"commit -q -m c{i}")),
        ["commit --amend -m"] = new((_, _) => { }, (r, i) => Git(r, $"commit -q --amend -m amended{i}")),
        ["commit --allow-empty"] = new((_, _) => { }, (r, i) => Git(r, $"commit -q --allow-empty -m empty{i}")),
        ["reset --soft HEAD~1"] = new((r, i) => { Stage(r, i); Git(r, $"commit -q -m r{i}"); }, (r, _) => Git(r, "reset -q --soft HEAD~1")),
        ["update-ref"] = new((_, _) => { }, (r, i) => Git(r, $"update-ref refs/heads/feature {NewCommit(r, i)}")),
        ["stash"] = new((r, i) => Write(r, "README.md", $"stash {i}\n"), (r, _) => Git(r, "stash push -q")),
        ["checkout"] = new((r, i) => { if (i == 0) Git(r, "branch other"); }, (r, i) => Git(r, i % 2 == 0 ? "checkout -q other" : "checkout -q feature")),
        ["update-ref from the main checkout"] = new((_, _) => { }, (r, i) => Git(MainOf(r), $"update-ref refs/heads/feature {NewCommit(r, i)}")),
        ["rename the branch"] = new((_, _) => { }, (r, i) => Git(r, $"branch -m renamed{i}")),
    };

    public static TheoryData<string> Cases => new(Changes.Keys.Take(9));

    /// <summary>For a test that measures times with many rounds. What it does arrives in the other tests as well, with few rounds.</summary>
    private sealed class MeasureTheoryAttribute : TheoryAttribute
    {
        public MeasureTheoryAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
            : base(sourceFilePath, sourceLineNumber)
        {
            if (Environment.GetEnvironmentVariable(MeasureVariable) != "1")
                Skip = $"Measures times on a quiet machine: set {MeasureVariable}=1.";
        }
    }

    /// <summary>Two rounds: a change after one that has arrived arrives too, and a checkout goes there and back.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_change_outside_GrayMoon_arrives_without_a_scan_that_somebody_asked_for(string change) =>
        AssertArrived(await MeasureAsync(change, Worktree(change), repetitions: 2));

    [MeasureTheory]
    [Trait("Category", "Long")]
    [MemberData(nameof(Cases))]
    public async Task How_long_a_change_takes(string change) =>
        AssertWithinLimits(await MeasureAsync(change, Worktree(change), repetitions: 20));

    [Theory]
    [InlineData("default", "update-ref from the main checkout")]
    [InlineData("default", "rename the branch")]
    [InlineData("no reflog", "commit")]
    [InlineData("no reflog", "commit --amend -m")]
    [InlineData("no reflog", "commit --allow-empty")]
    [InlineData("no reflog", "reset --soft HEAD~1")]
    [InlineData("no reflog", "update-ref")]
    [InlineData("watched before it was a worktree", "save")]
    [InlineData("watched before it was a worktree", "commit")]
    [InlineData("watched before it was a worktree", "commit --amend -m")]
    [InlineData("watched before it was a worktree", "commit --allow-empty")]
    [InlineData("created again at its place", "save")]
    [InlineData("created again at its place", "commit --amend -m")]
    [InlineData("created again at its place", "commit --allow-empty")]
    public Task A_change_arrives_in_every_kind_of_worktree(string kind, string change) => ArrivesAsync(kind, change);

    [ReftableTheory]
    [InlineData("commit")]
    [InlineData("commit --amend -m")]
    [InlineData("commit --allow-empty")]
    [InlineData("update-ref")]
    [InlineData("checkout")]
    public Task A_change_arrives_in_a_repository_with_reftables(string change) => ArrivesAsync("reftable", change);

    /// <summary>For a test that turns a repository into the reftable format.</summary>
    private sealed class ReftableTheoryAttribute : TheoryAttribute
    {
        public ReftableTheoryAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
            : base(sourceFilePath, sourceLineNumber)
        {
            var version = GitConfigTestSupport.Git(Directory.GetCurrentDirectory(), "version").Split(' ')[2].Split('.');
            if (new Version(int.Parse(version[0]), int.Parse(version[1])) < new Version(2, 46))
                Skip = "Needs git 2.46 or later (git refs migrate).";
        }
    }

    private async Task ArrivesAsync(string kind, string change)
    {
        using var monitor = new Monitor();
        string worktree;
        if (kind == "watched before it was a worktree")
        {
            worktree = Path.Combine(_root, "wt");
            Directory.CreateDirectory(worktree);
            monitor.Watch(worktree);
            Worktree("repo", "wt");
        }
        else
        {
            worktree = Worktree("repo", "wt", reftable: kind == "reftable", reflog: kind != "no reflog");
            monitor.Watch(worktree);
            if (kind == "created again at its place")
            {
                var main = MainOf(worktree);
                Git(main, $"worktree remove --force \"{worktree}\"");
                Git(main, $"worktree add -q \"{worktree}\" feature");
            }
        }

        AssertArrived(await MeasureAsync(change, worktree, repetitions: 1, monitor));
    }

    /// <summary>A build writes into an ignored folder all the time while an agent saves a source file.</summary>
    [Fact]
    public async Task A_save_arrives_while_something_else_writes_all_the_time()
    {
        var worktree = Worktree("repo", "wt");
        File.WriteAllText(Path.Combine(worktree, ".gitignore"), "obj/\n");
        Git(worktree, "add -A");
        Git(worktree, "commit -q -m ignore");
        Directory.CreateDirectory(Path.Combine(worktree, "obj"));
        using var monitor = new Monitor();
        monitor.Watch(worktree);
        await monitor.SettleAsync();
        using var end = new CancellationTokenSource();
        var writer = Task.Run(() => WriteAllTheTimeAsync(worktree, end.Token));
        await Task.Delay(1000);

        var start = Stopwatch.GetTimestamp();
        Write(worktree, "README.md", "edit\n");
        var arrived = await monitor.WaitAsync(worktree, start, s => s.Changes.Any(c => c.Path == "README.md"));
        await end.CancelAsync();
        await writer;

        Assert.NotNull(arrived);
        output.WriteLine($"MEASURED save during a build: {Ms(start, arrived.At):0} ms");
    }

    [Fact]
    public Task Ten_repositories_save_and_commit_at_once() => SaveAndCommitAtOnceAsync(files: 1, rounds: 1, AssertArrived);

    [MeasureTheory]
    [Trait("Category", "Long")]
    [InlineData(1)]
    [InlineData(1000)]
    public Task How_long_ten_repositories_take_that_save_and_commit_at_once(int files) =>
        SaveAndCommitAtOnceAsync(files, rounds: 10, AssertWithinLimits);

    private async Task SaveAndCommitAtOnceAsync(int files, int rounds, Action<IReadOnlyList<Sample>> assert)
    {
        using var monitor = new Monitor();
        var worktrees = Enumerable.Range(0, 10).Select(n => Worktree($"repo{n}", $"wt{n}", files)).ToList();
        worktrees.ForEach(monitor.Watch);
        await monitor.SettleAsync();
        foreach (var change in new[] { "save", "commit" })
        {
            var samples = new List<Sample>();
            for (var round = 0; round < rounds; round++)
            {
                var i = round;
                if (change == "commit")
                    worktrees.ForEach(w => Stage(w, 100 + i));
                await monitor.SettleAsync();
                samples.AddRange(await Task.WhenAll(worktrees.Select(w => Task.Run(() => OneAsync(monitor, w, Changes[change], i)))));
            }

            Report($"ten at once, {files} files each, {change}", samples, monitor);
            assert(samples);
        }
    }

    [Fact]
    public Task A_save_arrives_in_each_of_ten_repositories_that_are_written_to_all_the_time() =>
        SaveDuringTenBuildsAsync(files: 1, rounds: 1, AssertArrived);

    /// <summary>What the longest wait costs, and what it gives.</summary>
    [MeasureTheory]
    [Trait("Category", "Long")]
    [InlineData(1000)]
    public Task How_long_a_save_takes_in_ten_repositories_that_are_written_to_all_the_time(int files) =>
        SaveDuringTenBuildsAsync(files, rounds: 10, AssertWithinLimits);

    /// <summary>Ten builds at once, and a new file in each repository per round.</summary>
    private async Task SaveDuringTenBuildsAsync(int files, int rounds, Action<IReadOnlyList<Sample>> assert)
    {
        using var monitor = new Monitor();
        var worktrees = Enumerable.Range(0, 10).Select(n => Worktree($"repo{n}", $"wt{n}", files)).ToList();
        foreach (var worktree in worktrees)
        {
            File.WriteAllText(Path.Combine(worktree, ".gitignore"), "obj/\n");
            Directory.CreateDirectory(Path.Combine(worktree, "obj"));
            monitor.Watch(worktree);
        }

        await monitor.SettleAsync();
        using var end = new CancellationTokenSource();
        var writers = worktrees.ConvertAll(w => Task.Run(() => WriteAllTheTimeAsync(w, end.Token)));
        await Task.Delay(3000);
        var begin = Stopwatch.GetTimestamp();
        var processes = monitor.GitProcesses;
        var scans = worktrees.Sum(monitor.Count);
        var samples = new List<Sample>();
        for (var round = 0; round < rounds; round++)
        {
            var i = round;
            samples.AddRange(await Task.WhenAll(worktrees.Select(async w =>
            {
                var start = Stopwatch.GetTimestamp();
                Write(w, $"new{i}.txt", "x");
                var arrived = await monitor.WaitAsync(w, start, s => s.Changes.Any(c => c.Path == $"new{i}.txt"));
                return new Sample(arrived is null ? null : Ms(start, arrived.At), 0, 0);
            })));
        }

        var seconds = Stopwatch.GetElapsedTime(begin).TotalSeconds;
        output.WriteLine($"MEASURED ten builds: {(monitor.GitProcesses - processes) / seconds:0.0} git processes and "
            + $"{(worktrees.Sum(monitor.Count) - scans) / seconds:0.0} scans per second for ten repositories, over {seconds:0} s");
        await end.CancelAsync();
        await Task.WhenAll(writers);
        Report("ten builds, save", samples, monitor);
        assert(samples);
    }

    private static async Task WriteAllTheTimeAsync(string worktree, CancellationToken end)
    {
        for (var n = 0; !end.IsCancellationRequested; n++)
        {
            await File.WriteAllTextAsync(Path.Combine(worktree, "obj", $"o{n % 50}.txt"), $"{n}", CancellationToken.None);
            await Task.Delay(100, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Of_the_shared_branches_only_the_one_that_is_checked_out_counts()
    {
        var worktree = Worktree("repo", "wt");
        var main = MainOf(worktree);
        Git(main, "branch other");
        var sibling = Path.Combine(_root, "sibling");
        Git(main, $"worktree add -q -b sibling \"{sibling}\"");
        using var monitor = new Monitor();
        monitor.Watch(worktree);
        monitor.Watch(sibling);
        var known = WatchKnownWorktree(monitor, main);
        await KnownChangeArrivesAsync(monitor, known);
        Assert.Equal(1, monitor.Manager.CommonFolderCount);

        // The branch of the sibling and one that nobody has checked out.
        var before = (monitor.Count(worktree), monitor.Count(sibling));
        Git(main, $"update-ref refs/heads/other {NewCommit(main, 1)}");
        await KnownChangeArrivesAsync(monitor, known);
        Assert.Equal(before, (monitor.Count(worktree), monitor.Count(sibling)));
        var start = Stopwatch.GetTimestamp();
        Git(sibling, "commit -q --allow-empty -m sibling");
        var committed = Git(sibling, "rev-parse HEAD").Trim();
        Assert.NotNull(await monitor.WaitAsync(sibling, start, s => s.HeadCommit == committed));
        await KnownChangeArrivesAsync(monitor, known);
        Assert.Equal(before.Item1, monitor.Count(worktree));

        // After a switch the other branch counts and the one before does not.
        start = Stopwatch.GetTimestamp();
        Git(worktree, "checkout -q other");
        Assert.NotNull(await monitor.WaitAsync(worktree, start, s => s.BranchName == "other"));
        await KnownChangeArrivesAsync(monitor, known);
        var switched = monitor.Count(worktree);
        Git(main, $"update-ref refs/heads/feature {NewCommit(main, 2)}");
        await KnownChangeArrivesAsync(monitor, known);
        Assert.Equal(switched, monitor.Count(worktree));
        var moved = NewCommit(main, 3);
        start = Stopwatch.GetTimestamp();
        Git(main, $"update-ref refs/heads/other {moved}");
        Assert.NotNull(await monitor.WaitAsync(worktree, start, s => s.HeadCommit == moved));
    }

    [Fact]
    public async Task The_shared_folder_is_let_go_with_its_last_worktree_and_when_its_repository_is_removed()
    {
        var first = Worktree("repo", "wt");
        var main = MainOf(first);
        var second = Path.Combine(_root, "second");
        Git(main, $"worktree add -q -b second \"{second}\"");
        using var monitor = new Monitor();
        monitor.Watch(first);
        monitor.Watch(second);
        Assert.Equal((1, 2), (monitor.Manager.CommonFolderCount, monitor.Manager.HealthyWatcherCount));

        (await monitor.Access.AcquireExclusiveAsync([first], CancellationToken.None)).Dispose();
        Assert.Equal((1, 1), (monitor.Manager.CommonFolderCount, monitor.Manager.HealthyWatcherCount));

        // The repository itself: no handle in it is left, and none comes back while it is being removed.
        using (await monitor.Access.AcquireExclusiveAsync([main], CancellationToken.None))
        {
            Assert.Equal((0, 0), (monitor.Manager.CommonFolderCount, monitor.Manager.HealthyWatcherCount));
            monitor.Manager.Touch(second);
            Assert.Equal(0, monitor.Manager.CommonFolderCount);
        }

        (await monitor.Access.AcquireExclusiveAsync([second], CancellationToken.None)).Dispose();
        Assert.Equal((0, 0), (monitor.Manager.CommonFolderCount, monitor.Manager.ActiveWatcherCount));

        monitor.Manager.Acquire(second).Dispose();
        Assert.Equal((1, 1), (monitor.Manager.CommonFolderCount, monitor.Manager.HealthyWatcherCount));
        monitor.Manager.Dispose();
        Assert.Equal(0, monitor.Manager.CommonFolderCount);
    }

    [Fact]
    public async Task Waiting_for_a_folder_to_come_back_does_not_keep_its_parent()
    {
        var worktree = Worktree("repo", Path.Combine("feature", "wt"));
        var main = MainOf(worktree);
        using var monitor = new Monitor();
        monitor.Watch(worktree);
        await monitor.SettleAsync();
        Git(main, $"worktree remove --force \"{worktree}\"");
        await monitor.UntilAsync(
            () => (monitor.Manager.HealthyWatcherCount, monitor.Manager.CommonFolderCount) == (0, 0),
            () => $"handles left: {monitor.Manager.HealthyWatcherCount} of the worktree, {monitor.Manager.CommonFolderCount} of the shared folder");
        // The wait for the folder starts after its handles are gone.
        await monitor.SettleAsync();

        var feature = Path.Combine(_root, "feature");
        Directory.Delete(feature);
        Assert.False(Directory.Exists(feature));
        Directory.CreateDirectory(feature);
    }

    /// <summary>The scans that fail while the folder is gone must not put off the one after it is back.</summary>
    [Fact]
    public async Task A_worktree_that_is_added_again_after_failed_scans_arrives_soon()
    {
        var worktree = Worktree("repo", "wt");
        var main = MainOf(worktree);
        // A retry would come after an hour: only the return of the folder can bring the scan.
        using var monitor = new Monitor(new GitChangesOptions { WatcherScanRetryDelaysSeconds = [3600] });
        monitor.Watch(worktree);
        await monitor.SettleAsync();
        Git(main, $"worktree remove --force \"{worktree}\"");
        Assert.True(await monitor.HasFailedScanAsync());

        var start = Stopwatch.GetTimestamp();
        Git(main, $"worktree add -q \"{worktree}\" feature");
        Assert.NotNull(await monitor.WaitAsync(worktree, start, s => s.Changes.Count == 0));
    }

    /// <summary>What the watcher of the main checkout makes of the work in a worktree of it.</summary>
    [Fact]
    public async Task Work_in_a_worktree_is_no_reason_to_scan_the_main_checkout()
    {
        var worktree = Worktree("repo", "wt");
        var main = MainOf(worktree);
        using var monitor = new Monitor();
        monitor.Watch(main);
        var known = WatchKnownWorktree(monitor, main);
        await KnownChangeArrivesAsync(monitor, known);
        var before = monitor.Count(main);

        for (var i = 0; i < 3; i++)
        {
            Stage(worktree, i);
            Git(worktree, $"commit -q -m c{i}");
            await monitor.SettleAsync();
        }

        Git(worktree, "tag t");
        Git(worktree, "update-ref refs/remotes/origin/feature HEAD");
        await KnownChangeArrivesAsync(monitor, known);
        output.WriteLine($"scans of the main checkout for 3 commits, a tag and a remote branch in a worktree: {monitor.Count(main) - before}");
        Assert.Equal(before, monitor.Count(main));

        // Its own index and its own branch still count, wherever the branch is moved from.
        var start = Stopwatch.GetTimestamp();
        Stage(main, 9);
        Assert.NotNull(await monitor.WaitAsync(main, start, s => s.Changes.Any(c => c.Path == "README.md" && c.IsStaged)));
        await KnownChangeArrivesAsync(monitor, known);
        var branch = Git(main, "symbolic-ref HEAD").Trim();
        var moved = NewCommit(main, 9);
        start = Stopwatch.GetTimestamp();
        Git(worktree, $"update-ref {branch} {moved}");
        Assert.NotNull(await monitor.WaitAsync(main, start, s => s.HeadCommit == moved));
    }

    /// <summary>One more worktree of the repository, for <see cref="KnownChangeArrivesAsync"/>.</summary>
    private string WatchKnownWorktree(Monitor monitor, string main)
    {
        var known = Path.Combine(_root, "known");
        Git(main, $"worktree add -q -b known \"{known}\"");
        monitor.Watch(known);
        return known;
    }

    /// <summary>
    /// For a check that something was not scanned: moves the branch of a worktree that has no part in it, and waits until that has
    /// arrived. The events of all branches in a git folder come in one order, so by then the ones before it are known, however late the system
    /// reports them. Those of a checkout itself come on their own; they are late only when they are later than this one and a second.
    /// A scan of that worktree is not one of the others, so it hides none of theirs.
    /// </summary>
    private async Task KnownChangeArrivesAsync(Monitor monitor, string known)
    {
        var commit = NewCommit(known, ++_knownChanges);
        var start = Stopwatch.GetTimestamp();
        Git(known, $"update-ref refs/heads/known {commit}");
        Assert.NotNull(await monitor.WaitAsync(known, start, s => s.HeadCommit == commit));
        await monitor.SettleAsync();
    }

    private int _knownChanges;

    // ---------------------------------------------------------------- measuring

    private sealed record Sample(double? Arrival, double Duration, int Scans);

    private async Task<IReadOnlyList<Sample>> MeasureAsync(string change, string worktree, int repetitions, Monitor? given = null)
    {
        using var own = given is null ? new Monitor() : null;
        var monitor = given ?? own!;
        monitor.Watch(worktree);
        var samples = new List<Sample>();
        for (var i = 0; i < repetitions; i++)
        {
            Changes[change].Prepare(worktree, i);
            await monitor.SettleAsync();
            samples.Add(await OneAsync(monitor, worktree, Changes[change], i));
            if (samples[^1].Arrival is null)
                break;
        }

        Report(change, samples, monitor);
        if (samples[^1].Arrival is null)
            output.WriteLine($"watcher: {GitRepositoryWatcher.ResolveGitMetadataDirectory(worktree, out _)}; events in the git folder: " + string.Join(", ", monitor.MetadataEvents(worktree)));
        return samples;
    }

    private static async Task<Sample> OneAsync(Monitor monitor, string worktree, Change change, int i)
    {
        var scans = monitor.Count(worktree);
        monitor.ForgetEvents(worktree);
        var start = Stopwatch.GetTimestamp();
        change.Act(worktree, i);
        var done = Stopwatch.GetTimestamp();
        // Asked only when the first snapshot is there, so that the question does not slow down what is measured.
        await monitor.WaitAsync(worktree, start, _ => true);
        var expected = await monitor.ReadAsync(worktree);
        var arrived = await monitor.WaitAsync(
            worktree, start,
            s => s.HeadCommit == expected.HeadCommit && s.BranchName == expected.BranchName && Paths(s).SequenceEqual(Paths(expected)));
        return new Sample(arrived is null ? null : Math.Max(0, Ms(done, arrived.At)), Ms(start, done), monitor.Count(worktree) - scans);

        static IEnumerable<string> Paths(GitChangeSnapshot s) => s.Changes.Select(c => $"{c.IndexChange} {c.WorktreeChange} {c.Path}").Order(StringComparer.Ordinal);
    }

    private void Report(string name, IReadOnlyList<Sample> samples, Monitor monitor)
    {
        foreach (var note in monitor.TakeNotes())
            output.WriteLine(note);
        var times = samples.Where(s => s.Arrival is not null).Select(s => s.Arrival!.Value).Order().ToList();
        output.WriteLine(times.Count == 0
            ? $"MEASURED {name}: NOTHING ARRIVED"
            : $"MEASURED {name}: n={times.Count} median={At(times, 0.5):0} p95={At(times, 0.95):0} max={times[^1]:0} ms after it was done; "
                + $"the change itself {samples.Average(s => s.Duration):0} ms, scans per change {samples.Average(s => s.Scans):0.0}, missed {samples.Count - times.Count}");
    }

    private static void AssertArrived(IReadOnlyList<Sample> samples) => Assert.DoesNotContain(samples, s => s.Arrival is null);

    private static void AssertWithinLimits(IReadOnlyList<Sample> samples)
    {
        AssertArrived(samples);
        var times = samples.Select(s => s.Arrival!.Value).Order().ToList();
        Assert.True(At(times, 0.5) <= MedianLimitMs, $"The median is {At(times, 0.5):0} ms, the limit {MedianLimitMs} ms.");
        Assert.True(At(times, 0.95) <= Percentile95LimitMs, $"The 95th percentile is {At(times, 0.95):0} ms, the limit {Percentile95LimitMs} ms.");
    }

    private static double At(List<double> sorted, double share) => sorted[(int)Math.Ceiling(share * sorted.Count) - 1];

    private static double Ms(long from, long to) => Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;

    // ---------------------------------------------------------------- repositories

    private string Worktree(string name, string folder = "wt", int files = 1, bool reftable = false, bool reflog = true)
    {
        var main = Path.Combine(_root, name.Replace(" ", "").Replace("~", "") + "-main");
        GitScenarios.CommittedRepository(main);
        if (reftable)
            Git(main, "refs migrate --ref-format=reftable");
        Directory.CreateDirectory(Path.Combine(_root, "no-hooks"));
        Git(main, $"config core.hooksPath \"{GitConfigTestSupport.ForGitConfig(Path.Combine(_root, "no-hooks"))}\"");
        if (!reflog)
        {
            // Git goes on writing a log that is there already, whatever the setting says.
            Git(main, "config core.logAllRefUpdates false");
            Directory.Delete(Path.Combine(main, ".git", "logs"), recursive: true);
        }

        if (files > 1)
        {
            for (var f = 0; f < files; f++)
                Write(main, $"src/d{f % 40}/f{f}.cs", $"file {f}\n");
            Git(main, "add -A");
            Git(main, "commit -q -m files");
        }

        var worktree = Path.Combine(_root, folder);
        Git(main, $"worktree add -q -b feature \"{worktree}\"");
        return worktree;
    }

    private static string MainOf(string worktree) =>
        Path.GetDirectoryName(Path.GetFullPath(Git(worktree, "rev-parse --path-format=absolute --git-common-dir").Trim()))!;

    private static string NewCommit(string repo, int i) => Git(repo, $"commit-tree HEAD^{{tree}} -p HEAD -m u{i}").Trim();

    private static void Stage(string repo, int i)
    {
        Write(repo, "README.md", $"staged {i}\n");
        Git(repo, "add README.md");
    }

    private static void Write(string repo, string path, string content)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static string Git(string repo, string args) => GitConfigTestSupport.Git(repo, args);

    // ---------------------------------------------------------------- the Worker

    private sealed record Arrived(long At, GitChangeSnapshot Snapshot);

    /// <summary>The watcher, the coordinator and the status reader as the Worker has them, with its default options.</summary>
    private sealed class Monitor : IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, List<Arrived>> _snapshots = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _events = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<IDisposable> _held = [];
        private readonly GitCliRepositoryGitChangesService _status;
        private readonly GitStatusRefreshCoordinator _coordinator;
        private readonly GitRepositoryWatcherManager _manager;

        private readonly GitProcessCounter _processes = new(WorktreeTestServices.NewCommandLine());

        public GitRepositoryWatcherManager Manager => _manager;

        public RepositoryAccess Access { get; }

        public int GitProcesses => _processes.Count;

        private readonly List<string> _notes = [];
        private int _failedScans;

        public Monitor(GitChangesOptions? given = null)
        {
            var services = new WorktreeTestServices(_processes);
            Access = services.Access;
            var options = Options.Create(given ?? new GitChangesOptions());
            var cache = new GitChangesSnapshotCache();
            _status = new GitCliRepositoryGitChangesService(services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance);
            _coordinator = new GitStatusRefreshCoordinator(new ScanNotes(_status, this), cache, options, NullLogger<GitStatusRefreshCoordinator>.Instance);
            _coordinator.SnapshotReady += (path, snapshot) =>
            {
                var at = Stopwatch.GetTimestamp();
                lock (_gate)
                    _snapshots[path].Add(new Arrived(at, snapshot));
            };
            _manager = new GitRepositoryWatcherManager(
                _coordinator, cache, new GitChangesRepositoryRegistry(), options, NullLoggerFactory.Instance,
                NullLogger<GitRepositoryWatcherManager>.Instance, services.Access);
        }

        public void Watch(string path)
        {
            lock (_gate)
            {
                if (!_snapshots.TryAdd(path, []))
                    return;
                _events[path] = [];
            }

            _held.Add(_manager.Acquire(path));
            if (GitRepositoryWatcher.ResolveGitMetadataDirectory(path, out _) is not { } gitFolder)
                return;
            var probe = new FileSystemWatcher(gitFolder) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName };
            FileSystemEventHandler note = (_, e) =>
            {
                lock (_gate)
                    _events[path].Add($"{e.ChangeType} {e.Name}");
            };
            probe.Changed += note;
            probe.Created += note;
            probe.Deleted += note;
            probe.Renamed += (_, e) => note(this, e);
            probe.EnableRaisingEvents = true;
            _held.Add(probe);
        }

        public int Count(string path)
        {
            lock (_gate)
                return _snapshots[path].Count;
        }

        public void ForgetEvents(string path)
        {
            lock (_gate)
                _events[path].Clear();
        }

        public List<string> MetadataEvents(string path)
        {
            lock (_gate)
                return [.. _events[path].Distinct()];
        }

        public async Task<GitChangeSnapshot> ReadAsync(string path) => (await _status.GetStatusAsync(path, 0, CancellationToken.None)).Snapshot!;

        /// <summary>Until a scan has failed.</summary>
        public async Task<bool> HasFailedScanAsync()
        {
            var start = Stopwatch.GetTimestamp();
            while (Volatile.Read(ref _failedScans) == 0 && Stopwatch.GetElapsedTime(start) < Patience)
                await Task.Delay(10);
            return Volatile.Read(ref _failedScans) > 0;
        }

        /// <summary>The scans that failed or were slow since the last call, for the output: they explain a late change.</summary>
        public List<string> TakeNotes()
        {
            lock (_gate)
            {
                List<string> notes = [.. _notes];
                _notes.Clear();
                return notes;
            }
        }

        private void Note(string path, long start, string? failure)
        {
            var took = Stopwatch.GetElapsedTime(start);
            if (failure is null && took < TimeSpan.FromSeconds(2))
                return;
            if (failure is not null)
                Interlocked.Increment(ref _failedScans);
            lock (_gate)
                _notes.Add($"scan of {Path.GetFileName(path)}: {took.TotalMilliseconds:0} ms, {(failure is null ? "slow" : "FAILED: " + failure)}");
        }

        /// <summary>The status reader, with a note of every scan that fails or is slow.</summary>
        private sealed class ScanNotes(IRepositoryGitChangesService inner, Monitor monitor) : IRepositoryGitChangesService
        {
            public async Task<GitChangeStatusResult> GetStatusAsync(string repoPath, long snapshotVersion, CancellationToken cancellationToken, bool includeLineStats = false)
            {
                var start = Stopwatch.GetTimestamp();
                try
                {
                    var result = await inner.GetStatusAsync(repoPath, snapshotVersion, cancellationToken, includeLineStats);
                    monitor.Note(repoPath, start, result.Success ? null : $"{result.ErrorCode} {result.ErrorMessage}");
                    return result;
                }
                catch (Exception ex)
                {
                    monitor.Note(repoPath, start, ex.GetType().Name);
                    throw;
                }
            }

            public Task<GitDiffDocument> GetDiffAsync(string repoPath, GitDiffRequest request, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public Task<GitMutationResult> StageAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public Task<GitMutationResult> UnstageAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public Task<GitMutationResult> DiscardAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public Task<GitCommitResult> CommitAsync(string repoPath, GitCommitOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken) =>
                throw new NotSupportedException();
        }

        public async Task<Arrived?> WaitAsync(string path, long after, Predicate<GitChangeSnapshot> isIt)
        {
            var start = Stopwatch.GetTimestamp();
            while (true)
            {
                lock (_gate)
                {
                    if (_snapshots[path].FirstOrDefault(a => a.At > after && isIt(a.Snapshot)) is { } arrived)
                        return arrived;
                }

                if (Stopwatch.GetElapsedTime(start) > Patience)
                    return null;
                await Task.Delay(10);
            }
        }

        /// <summary>Until <paramref name="isIt"/>; fails with what it is instead when that never comes.</summary>
        public async Task UntilAsync(Func<bool> isIt, Func<string> instead)
        {
            var start = Stopwatch.GetTimestamp();
            while (!isIt())
            {
                if (Stopwatch.GetElapsedTime(start) > Patience)
                    Assert.Fail($"Not within {Patience.TotalSeconds:0} s: {instead()}");
                await Task.Delay(10);
            }
        }

        /// <summary>
        /// Until nothing was dirty or scanned for a second. An event that the system reports later than that is still to come, so nothing
        /// is compared after this alone: see <see cref="KnownChangeArrivesAsync"/>.
        /// </summary>
        public async Task SettleAsync()
        {
            var quietSince = Stopwatch.GetTimestamp();
            string[] busy = [];
            await UntilAsync(
                () =>
                {
                    string[] paths;
                    lock (_gate)
                        paths = [.. _snapshots.Keys];
                    busy = [.. paths.Where(p => _coordinator.GetState(p) != RepositoryRefreshState.Clean).Select(p => Path.GetFileName(p)!)];
                    if (busy.Length > 0)
                        quietSince = Stopwatch.GetTimestamp();
                    return Stopwatch.GetElapsedTime(quietSince) >= TimeSpan.FromSeconds(1);
                },
                () => $"no second without a scan or a change that waits for one; last busy: {string.Join(", ", busy)}");
        }

        public void Dispose()
        {
            _held.ForEach(h => h.Dispose());
            _manager.Dispose();
            _coordinator.Dispose();
        }
    }
}
