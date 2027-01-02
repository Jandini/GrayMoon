using System.Collections.Concurrent;
using System.Text;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>How the new files are read: some at once, never longer than the limit, and with the same result in whatever order they end.</summary>
public sealed class NewFileLineCountsTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-line-counts-").FullName;
    private readonly ManualTime _time = new();
    private readonly RepositoryAccess _access = new(NullLogger<RepositoryAccess>.Instance);
    private readonly ConcurrentQueue<string> _opened = new();
    private readonly NewFileLineCounts _counts;

    /// <summary>What the first read of a file waits for.</summary>
    private Func<string, CancellationToken, Task> _beforeRead = (_, _) => Task.CompletedTask;

    public NewFileLineCountsTests() => _counts = new NewFileLineCounts(_time, _access, path =>
    {
        var name = Path.GetFileName(path);
        _opened.Enqueue(name);
        return new Content(File.ReadAllBytes(path), token => _beforeRead(name, token));
    });

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>A repository with these new files. The first has one line, the second two, and so on.</summary>
    private GitChangeEntry[] NewFiles(string repository, params string[] names)
    {
        Directory.CreateDirectory(Path.Combine(_root, repository));
        return [.. names.Select((name, i) =>
        {
            var path = Path.Combine(_root, repository, name);
            File.WriteAllText(path, string.Concat(Enumerable.Repeat("line\n", i + 1)));
            File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime.AddDays(-1));
            return new GitChangeEntry { Path = name, WorktreeChange = GitChangeKind.Untracked, IsTracked = false };
        })];
    }

    private Task<NewFileLineCounts.Result> CountAsync(string repository, GitChangeEntry[] files, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_root, repository);
        return _counts.CountAsync(path, files, new RepositoryPathContainment(path), mayRead: true, cancellationToken).WaitAsync(Patience, CancellationToken.None);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Four_files_are_read_at_once_over_all_repositories_and_no_more()
    {
        var a = NewFiles("a", "1", "2", "3", "4", "5", "6");
        var b = NewFiles("b", "1", "2", "3", "4", "5", "6");
        var (active, most, four) = (0, 0, Signal());
        _beforeRead = async (_, token) =>
        {
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref most, now);
            if (now == 4)
                four.TrySetResult();
            await four.Task.WaitAsync(token);
            // Time for a fifth, which there may not be.
            await Task.Delay(50, token);
            Interlocked.Decrement(ref active);
        };

        var results = await Task.WhenAll(CountAsync("a", a), CountAsync("b", b));

        Assert.Equal([21, 21], results.Select(r => r.Lines));
        Assert.Equal(4, most);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    /// <summary>The log names the first file of the list, whichever read fails first.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_result_does_not_depend_on_which_read_ends_first(bool isFirstFileLast)
    {
        var files = NewFiles("a", "first", "ok", "second");
        var end = new Dictionary<string, TaskCompletionSource> { ["first"] = Signal(), ["second"] = Signal() };
        var (early, late) = isFirstFileLast ? ("second", "first") : ("first", "second");
        end[early].SetResult();
        _beforeRead = async (name, token) =>
        {
            if (name == "ok")
                return;
            await end[name].Task.WaitAsync(token);
            if (name == early)
                end[late].SetResult();
            throw new IOException("refused");
        };

        Assert.Equal(new NewFileLineCounts.Result(null, "NewFileNotRead", "first: refused"), await CountAsync("a", files));

        _beforeRead = (_, _) => Task.CompletedTask;
        _opened.Clear();
        Assert.Equal(6, (await CountAsync("a", files)).Lines);
        Assert.Equal(["first", "second"], _opened.Order());
    }

    /// <summary>
    /// The first four take 10 seconds together, and the four after them, which all begin only when those are over, more than what is left. They had less
    /// than the limit, so they get another try.
    /// </summary>
    [Fact]
    public async Task A_count_at_its_time_limit_gives_a_reason_and_the_next_one_reads_only_the_files_that_were_not_reached()
    {
        var files = NewFiles("a", "1", "2", "3", "4", "5", "6", "7", "8");
        var (began, four, all) = (0, Signal(), Signal());
        _beforeRead = async (_, token) =>
        {
            var now = Interlocked.Increment(ref began);
            if (now == 4)
            {
                _time.Advance(TimeSpan.FromSeconds(10));
                four.SetResult();
            }
            else if (now == 8)
            {
                all.SetResult();
            }

            await (now <= 4 ? four.Task : Task.Delay(Timeout.Infinite, token));
        };

        var counting = CountAsync("a", files);
        await all.Task.WaitAsync(Patience);
        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(new NewFileLineCounts.Result(null, "LineCountTimedOut", "4 of 8 new files in 30 s"), await counting);

        _beforeRead = (_, _) => Task.CompletedTask;
        _opened.Clear();
        Assert.Equal(36, (await CountAsync("a", files)).Lines);
        Assert.Equal(["5", "6", "7", "8"], _opened.Order());
    }

    /// <summary>
    /// A server that does not answer held the four places for 30 seconds. The repository behind it got the reason of a count that took too long and had
    /// read nothing, and nothing counts again by itself.
    /// </summary>
    [Fact]
    public async Task The_wait_for_a_place_to_read_is_not_taken_from_the_time_to_read()
    {
        var hanging = NewFiles("a", "h1", "h2", "h3", "h4");
        var waiting = NewFiles("b", "1", "2");
        var (began, four) = (0, Signal());
        _beforeRead = (name, token) =>
        {
            if (!name.StartsWith('h'))
                return Task.CompletedTask;
            if (Interlocked.Increment(ref began) == 4)
                four.SetResult();
            return Task.Delay(Timeout.Infinite, token);
        };
        var first = CountAsync("a", hanging);
        await four.Task.WaitAsync(Patience);
        var second = CountAsync("b", waiting);

        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal("LineCountTimedOut", (await first).Reason);
        Assert.Equal(new NewFileLineCounts.Result(3, null, null), await second);
    }

    /// <summary>As with a program between us and the disk that keeps a read for good. The scan may not wait for it, and it has a reason, so nobody asks again at once.</summary>
    [Fact]
    public async Task A_place_to_read_that_never_gets_free_ends_the_count_with_a_reason()
    {
        var (began, four, release) = (0, Signal(), Signal());
        _beforeRead = (_, _) =>
        {
            if (Interlocked.Increment(ref began) == 4)
                four.SetResult();
            return release.Task;
        };
        var first = CountAsync("a", NewFiles("a", "1", "2", "3", "4"));
        await four.Task.WaitAsync(Patience);
        var waiting = NewFiles("b", "5");
        var second = CountAsync("b", waiting);

        _time.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(new NewFileLineCounts.Result(null, "LineCountTimedOut", "no place to read 1 of 1 new files in 60 s"), await second);
        Assert.Equal(4, began);
        release.SetResult();
        await first;
        // It was never read, so nothing is said about the file.
        Assert.Equal(1, (await CountAsync("b", waiting)).Lines);
    }

    /// <summary>A file that is gone again ends the count before the look at the others.</summary>
    [Fact]
    public async Task A_count_that_ends_early_reads_nothing_and_keeps_the_counts_of_before()
    {
        var files = NewFiles("a", "1", "2");
        Assert.Equal(3, (await CountAsync("a", files)).Lines);
        _opened.Clear();

        var gone = files[0] with { Path = "0" };
        Assert.Equal(new NewFileLineCounts.Result(null, "NewFileNotRead", "0"), await CountAsync("a", [gone, .. files]));

        Assert.Equal(3, (await CountAsync("a", files)).Lines);
        Assert.Empty(_opened);
    }

    /// <summary>As with a server that does not answer. Nobody looks at the time then, so it has to end the read.</summary>
    [Theory]
    [InlineData("time")]
    [InlineData("caller")]
    [InlineData("removal")]
    public async Task A_read_that_does_not_come_back_ends(string with)
    {
        var files = NewFiles("a", "1");
        var reading = Signal();
        _beforeRead = (_, token) =>
        {
            reading.SetResult();
            return Task.Delay(Timeout.Infinite, token);
        };
        using var cancel = new CancellationTokenSource();
        var counting = CountAsync("a", files, cancel.Token);
        await reading.Task.WaitAsync(Patience);

        switch (with)
        {
            case "time":
                _time.Advance(TimeSpan.FromSeconds(30));
                Assert.Equal("LineCountTimedOut", (await counting).Reason);
                break;
            case "caller":
                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => counting);
                break;
            default:
                var removal = _access.AcquireExclusiveAsync([Path.Combine(_root, "a")], CancellationToken.None);
                await Assert.ThrowsAsync<PathUnderRemovalException>(() => counting);
                (await removal.WaitAsync(Patience)).Dispose();
                break;
        }

        // The place of the read is free again, and only the time says something about the file.
        _beforeRead = (_, _) => Task.CompletedTask;
        Assert.Equal(with == "time" ? null : 1, (await CountAsync("a", files)).Lines);
    }

    [Theory]
    [InlineData(0x0000_1000, true)]
    [InlineData(0x0004_0000, true)]
    [InlineData(0x0040_0000, true)]
    [InlineData(0x0000_0021, false)]
    // Pinned: wanted on this computer. Unpinned: may go, but is still here.
    [InlineData(0x0008_0000, false)]
    [InlineData(0x0010_0000, false)]
    public void A_file_is_only_online_by_its_attributes(int attributes, bool isOnlyOnline) =>
        Assert.Equal(isOnlyOnline, NewFileLineCounts.IsOnlyOnline((FileAttributes)attributes));

    /// <summary>A file whose first read waits.</summary>
    private sealed class Content(byte[] bytes, Func<CancellationToken, Task> beforeRead) : MemoryStream(bytes)
    {
        private bool _isRead;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_isRead)
            {
                _isRead = true;
                await beforeRead(cancellationToken);
            }

            return Read(buffer.Span);
        }
    }
}
