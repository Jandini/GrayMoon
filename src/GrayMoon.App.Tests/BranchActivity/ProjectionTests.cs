using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The order of the steps, their groups, and how the result is cut into pieces.</summary>
public sealed class ProjectionTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>A repository with one commit for each time. A commit is named after the repository and its number.</summary>
    private static RepositoryTimeline Line(int id, string name, params long?[] times) => LineBy("Ada", id, name, times);

    private static RepositoryTimeline LineBy(string author, int id, string name, params long?[] times)
    {
        var builder = new RepositoryTimelineBuilder(id, name);
        for (var i = 0; i < times.Length; i++)
        {
            // Unspecified, as the database gives it back.
            DateTime? at = times[i] is { } t ? DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime, DateTimeKind.Unspecified) : null;
            builder.AddCommit(new TimelineCommit($"{name}{i + 1}", at, author, $"{name}{i + 1}", BranchHistoryCommitFlags.None, 0));
            builder.AddFile(Added($"src/{name}{i + 1}.cs"));
        }

        return builder.Build();
    }

    private static TimelineFile Added(string path) => new(GitChangeKind.Added, path, null, null, "100644", null, "b1");

    private static string Order(params RepositoryTimeline[] lines) => string.Join(' ', Playback.Of(lines).Steps(s => s.Subject));

    [Fact]
    public void Steps_go_by_time_across_repositories() =>
        Assert.Equal("a1 b1 a2 c1 b2", Order(Line(1, "a", 10, 30), Line(2, "b", 20, 50), Line(3, "c", 40)));

    [Fact]
    public void A_commit_never_comes_before_its_parent_whatever_the_clock_said()
    {
        // a2 claims to be older than a1: it takes the time of a1 instead of going back.
        Assert.Equal("b1 a1 a2 b2", Order(Line(1, "a", 50, 10), Line(2, "b", 20, 60)));
        var playback = Playback.Of([Line(1, "a", 50, 10)]);
        Assert.Equal([50, 50], playback.Steps(s => s.Time));
        Assert.Equal([50, 10], playback.Steps(s => s.CommittedAt));
    }

    [Fact]
    public void A_commit_without_a_date_stays_next_to_its_neighbours()
    {
        Assert.Equal("a1 a2 b1 a3", Order(Line(1, "a", 10, null, 30), Line(2, "b", 20)));
        // Nothing before it has a date either. It comes first: a time taken from a later commit would move it when that one is added.
        Assert.Equal("a1 b1 a2", Order(Line(1, "a", null, 30), Line(2, "b", 20)));
        Assert.Equal("a1 a2 b1", Order(Line(1, "a", null, null), Line(2, "b", 20)));
        Assert.Equal([null, 30], Playback.Of([Line(1, "a", null, 30)]).Steps(s => s.Time));
    }

    [Fact]
    public void Commits_of_one_time_stay_together_and_the_order_of_the_input_makes_no_difference()
    {
        RepositoryTimeline[] lines = [Line(3, "b", 10, 10, 20), Line(1, "a", 10, 10), Line(2, "c", 5, 10)];
        Assert.Equal("c1 a1 a2 b1 b2 c2 b3", Order(lines));
        Assert.Equal("c1 a1 a2 b1 b2 c2 b3", Order([.. lines.Reverse()]));
    }

    [Fact]
    public void A_new_commit_does_not_swap_two_steps_of_other_repositories()
    {
        Assert.Equal("A1 B1 AA1 B2", Order(Line(1, "A", 10), Line(2, "B", 12, 20), Line(3, "AA", 20)));
        Assert.Equal("A1 B1 A2 AA1 B2", Order(Line(1, "A", 10, 15), Line(2, "B", 12, 20), Line(3, "AA", 20)));
    }

    /// <summary>Clocks that are right, equal, years off or not readable, and repositories that share a name.</summary>
    [Fact]
    public void Commits_added_to_any_repository_leave_the_order_of_all_others()
    {
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            long? Time() => random.Next(6) switch { 0 => null, 1 => 4_000_000_000, 2 => random.Next(3), 3 => 1000, _ => 1000 + random.Next(40) };
            var times = Enumerable.Range(0, 4).Select(_ => Enumerable.Range(0, random.Next(7)).Select(_ => Time()).ToList()).ToList();
            List<(int Repository, int Commit)> Played()
            {
                // Two of them have one name, as forks of one repository do.
                var playback = Playback.Of(times.Select((t, i) => Line(i + 1, $"r{i / 2}", [.. t])).ToList());
                return playback.Steps(s => s.RepoIndex).Zip(playback.Steps(s => s.SpineIndex)).ToList();
            }

            var order = Played();
            for (var addition = 0; addition < 6; addition++)
            {
                var repository = random.Next(4);
                var known = times[repository].Count;
                for (var n = random.Next(1, 4); n > 0; n--)
                    times[repository].Add(Time());

                var next = Played();

                Assert.Equal(order, next.Where(s => s.Repository != repository || s.Commit <= known));
                Assert.All(next.GroupBy(s => s.Repository), line => Assert.Equal(Enumerable.Range(1, line.Count()), line.Select(s => s.Commit)));
                order = next;
            }
        }
    }

    [Fact]
    public void After_a_clock_in_the_future_the_steps_keep_their_order_and_their_own_distances()
    {
        const long Future = 4_000_000_000;
        var playback = Playback.Of([Line(1, "a", 0, Future, 1000, 1100, 90_000, 90_100), Line(2, "b", 95_000)]);

        Assert.Equal("a1 b1 a2 a3 a4 a5 a6", string.Join(' ', playback.Steps(s => s.Subject)));
        Assert.Equal([0, 95_000, Future, Future, Future, Future, Future], playback.Steps(s => s.Time));
        Assert.Equal([0, 1, 2, 3, 3, 4, 4], playback.Steps(s => s.GroupId));
    }

    [Theory]
    [InlineData(GitChangeKind.None)]
    [InlineData(GitChangeKind.Unmerged)]
    [InlineData(GitChangeKind.Untracked)]
    [InlineData((GitChangeKind)42)]
    public void A_kind_that_the_format_has_no_number_for_is_refused(GitChangeKind kind)
    {
        var builder = new RepositoryTimelineBuilder(1, "a");
        builder.AddCommit(new TimelineCommit("s", null, "Ada", "s", BranchHistoryCommitFlags.None, 0));
        Assert.Throws<InvalidOperationException>(() => builder.AddFile(Added("a.txt") with { Kind = kind }));
    }

    [Fact]
    public void Steps_of_one_author_in_one_repository_form_a_group_until_ten_minutes_pass()
    {
        var playback = Playback.Of([Line(1, "a", 0, 599, 1199, 5000), LineBy("Bob", 2, "b", 1198)]);
        Assert.Equal("a1 a2 b1 a3 a4", string.Join(' ', playback.Steps(s => s.Subject)));
        Assert.Equal([0, 0, 1, 2, 3], playback.Steps(s => s.GroupId));
        Assert.Equal([0, 1], Playback.Of([Line(1, "a", 0, 600)]).Steps(s => s.GroupId));
        Assert.Equal(["Ada", "Bob"], playback.Chunks.SelectMany(c => c.Authors));
    }

    [Fact]
    public void Nothing_to_play_has_no_pieces()
    {
        var projection = BranchActivityProjectionBuilder.Build("g", [Line(1, "a")]);
        Assert.Equal((0, 0, 0), (projection.StepCount, projection.ChunkCount, projection.PathPageCount));
        Assert.Null(projection.Chunk(0));
        Assert.Null(projection.PathPage(0));
        Assert.Equal(0, Playback.Of(projection).Reducer.Position);
    }

    [Fact]
    public void Every_piece_stays_below_its_limit_and_is_close_to_it_whatever_the_text_is()
    {
        var limits = new ActivityLimits(ChunkSteps: 40, ChunkBytes: 6000, PathPageBytes: 5000);
        string[] text = ["plain", "\"quoted\" \\ & <b>'+`", "\u00fcml\u00e4ut \u6587\u4ef6", "\ud83d\ude80 rocket", "tab\tline\u0001"];
        var random = new Random(7);
        var lines = Enumerable.Range(1, 4).Select(id =>
        {
            var builder = new RepositoryTimelineBuilder(id, $"r{id}");
            for (var c = 0; c < 60; c++)
            {
                var word = text[random.Next(text.Length)];
                builder.AddCommit(new TimelineCommit(Convert.ToHexStringLower(random.NextBytes(20)), new DateTime(2026, 1, 1).AddMinutes(random.Next(90_000)),
                    $"{word} {random.Next(30)}", string.Concat(Enumerable.Repeat(word, random.Next(1, 20))), BranchHistoryCommitFlags.None, random.Next(3)));
                for (var f = random.Next(5) == 0 ? 400 : random.Next(4); f > 0; f--)
                    builder.AddFile(Added($"{word}/{random.Next(5)}/{f}-{word}.cs"));
            }

            return builder.Build();
        }).ToList();
        var projection = BranchActivityProjectionBuilder.Build(new string('f', 32), lines, limits);

        var chunks = Playback.ChunksOf(projection).ConvertAll(c => JsonSerializer.SerializeToUtf8Bytes(c, Web).Length);
        var pages = Playback.PagesOf(projection).ConvertAll(p => JsonSerializer.SerializeToUtf8Bytes(p, Web).Length);
        Assert.All(chunks, size => Assert.InRange(size, 1, limits.ChunkBytes));
        Assert.All(pages, size => Assert.InRange(size, 1, limits.PathPageBytes));
        // A limit that is never used would also stay below it.
        Assert.True(chunks.Max() > limits.ChunkBytes * 0.9, $"largest chunk {chunks.Max()}");
        Assert.True(pages.Take(pages.Count - 1).Min() > limits.PathPageBytes * 0.8, $"smallest page {pages.Min()}");
        Assert.All(projection.Chunks, c => Assert.True(c.StepCount <= limits.ChunkSteps));

        var whole = Playback.Of(lines);
        var pieces = Playback.Of(projection);
        Assert.Equal(whole.Steps(s => s.Sha), pieces.Steps(s => s.Sha));
        Assert.Equal(whole.Events(e => e.StepIndex), pieces.Events(e => e.StepIndex));
        Assert.Equal(whole.Events(e => e.PathIndex), pieces.Events(e => e.PathIndex));
        for (var r = 0; r < lines.Count; r++)
            Assert.Equal(whole.At(whole.Reducer.StepCount, r), pieces.At(pieces.Reducer.StepCount, r));
    }

    [Fact]
    public void A_commit_goes_into_one_chunk_when_a_chunk_can_hold_it()
    {
        var builder = new RepositoryTimelineBuilder(1, "a");
        foreach (var files in new[] { 60, 60, 2 })
        {
            builder.AddCommit(new TimelineCommit($"s{files}", new DateTime(2026, 1, 1), "Ada", "s", BranchHistoryCommitFlags.None, 0));
            for (var f = 0; f < files; f++)
                builder.AddFile(Added($"f{f}"));
        }

        var projection = BranchActivityProjectionBuilder.Build("g", [builder.Build()], new ActivityLimits(10, 1900, 100_000));
        Assert.Equal([(0, 1, 60), (1, 2, 62)], projection.Chunks.Select(c => (c.FirstStep, c.StepCount, c.EventCount)));
    }

    [Fact]
    public void Rows_are_added_at_the_end_with_folders_before_their_files()
    {
        var before = Line(1, "a", 1, 2);
        var after = Line(1, "a", 1, 2, 3);
        Assert.Equal(["src", "a1.cs", "a2.cs"], before.RowName);
        Assert.Equal([-1, 0, 0], before.RowParent);
        Assert.Equal(before.RowName, after.RowName.Take(before.RowCount));
    }

    [Fact]
    public void A_very_deep_path_is_no_problem()
    {
        var builder = new RepositoryTimelineBuilder(1, "a");
        builder.AddCommit(new TimelineCommit("s", null, "Ada", "deep", BranchHistoryCommitFlags.None, 0));
        builder.AddFile(Added(string.Join('/', Enumerable.Repeat("d", 100_000))));
        Assert.Equal(100_000, builder.Build().RowCount);
    }

    [Fact]
    public void The_reducer_refuses_chunks_that_do_not_belong_together()
    {
        RepositoryTimeline[] lines = [Line(1, "a", 1, 2, 3)];
        var projection = BranchActivityProjectionBuilder.Build("g", lines, new ActivityLimits(1, 100_000, 100_000));
        var other = BranchActivityProjectionBuilder.Build("h", lines, new ActivityLimits(1, 100_000, 100_000));
        var (manifest, chunks) = (Playback.Of(projection).Manifest, Playback.ChunksOf(projection));

        Assert.Throws<ArgumentException>(() => new BranchActivityReducer(manifest, [chunks[0], chunks[1]]));
        Assert.Throws<ArgumentException>(() => new BranchActivityReducer(manifest, [chunks[0], chunks[2], chunks[1]]));
        Assert.Throws<ArgumentException>(() => new BranchActivityReducer(manifest, [chunks[0], other.Chunk(1)!, chunks[2]]));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(4, 3)]
    [InlineData(7, 3)]
    [InlineData(8, 4)]
    [InlineData(9000, 4)]
    public void Intensity_has_five_levels(int count, int expected) =>
        Assert.Equal(expected, new ActivityPathState(ActivityNetState.Modified, count, 0).Intensity);
}

file static class RandomBytes
{
    public static byte[] NextBytes(this Random random, int count)
    {
        var bytes = new byte[count];
        random.NextBytes(bytes);
        return bytes;
    }
}
