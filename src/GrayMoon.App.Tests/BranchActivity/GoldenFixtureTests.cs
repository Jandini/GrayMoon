using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// The contract between the reducer here and the one in the browser: <c>Fixtures/BranchActivity/*.json</c>. Each file holds
/// stored histories (<c>input</c>), the payload the App makes of them (<c>manifest</c>, <c>pathPages</c>,
/// <c>chunks</c>), the state after every step (<c>states</c>) and positions to jump to in that order (<c>seeks</c>).
/// </summary>
/// <remarks>
/// The inputs were read from real repositories that <see cref="Scenarios"/> draws. To write the files again after a
/// decision to change the format or a rule, run this class with <c>GRAYMOON_RECORD_ACTIVITY_FIXTURES=1</c> and read the
/// difference. A test never writes them otherwise.
/// </remarks>
public sealed class GoldenFixtureTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NewLine = "\r\n",
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.Default,
        RespectRequiredConstructorParameters = true,
    };

    public sealed record Fixture(
        string Name, string Description, ActivityLimits Limits, List<InputRepository> Input,
        JsonNode Manifest, JsonNode PathPages, JsonNode Chunks, List<State> States, List<int> Seeks);

    /// <param name="History">The stored row, without its keys and times. Null when nothing is stored.</param>
    public sealed record InputRepository(int Id, string Name, bool IsReference, int? Level, List<int> DependsOn, int SideCount, InputHistory? History, List<InputCommit> Commits);

    public sealed record InputHistory(
        BranchHistoryState State, GitHistoryCoverage Coverage, GitHistoryRangePolicy Policy, GitHistoryParentSource ParentSource,
        long Generation, string? Branch, string? ParentRef, string? TipSha, string? AnchorSha, string? Reason, string? Error);

    public sealed record InputCommit(string Sha, DateTime? CommittedAtUtc, string Author, string Subject, int Flags, int SideCount, List<TimelineFile> Files);

    /// <param name="Paths">Every path that is not untouched, by repository and row.</param>
    public sealed record State(int Step, List<int> Vector, List<PathState> Paths);

    public sealed record PathState(int Repo, int Row, string Path, int Net, int Count, int Intensity, int Lineage);

    public static TheoryData<string> Names => [.. Scenarios.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public void The_App_makes_the_recorded_payload_and_states_of_the_recorded_input(string name)
    {
        if (Environment.GetEnvironmentVariable("GRAYMOON_RECORD_ACTIVITY_FIXTURES") == "1")
            Record(name);
        var file = Read(name);

        var made = Make(file.Name, file.Description, file.Limits, file.Input);

        AssertSame(file.Manifest, made.Manifest, "manifest");
        AssertSame(file.PathPages, made.PathPages, "pathPages");
        AssertSame(file.Chunks, made.Chunks, "chunks");
        AssertSame(JsonSerializer.SerializeToNode(file.States, Json)!, JsonSerializer.SerializeToNode(made.States, Json)!, "states");
    }

    /// <summary>What the test of the browser does: only the payload is used, and every position is reached by jumping.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void The_payload_alone_gives_every_state(string name)
    {
        var file = Read(name);
        var playback = new Playback(
            file.Manifest.Deserialize<ActivityManifest>(Json)!, file.PathPages.Deserialize<List<ActivityPathPage>>(Json)!, file.Chunks.Deserialize<List<ActivityEventChunk>>(Json)!,
            checkpointInterval: 4);

        Assert.Equal(playback.Reducer.StepCount + 1, file.States.Count);
        Assert.Equal(file.States.Select(s => s.Step).Order(), file.Seeks.Distinct().Order());
        foreach (var step in file.Seeks)
        {
            playback.Reducer.Seek(step);
            AssertSame(JsonSerializer.SerializeToNode(file.States[step], Json)!, JsonSerializer.SerializeToNode(StateOf(playback, step), Json)!, $"step {step}");
        }
    }

    [Fact]
    public void Together_they_hold_every_kind_of_event_and_every_state()
    {
        var files = Scenarios.Keys.Select(Read).ToList();
        var chunks = files.SelectMany(f => f.Chunks.Deserialize<List<ActivityEventChunk>>(Json)!).ToList();
        Assert.Equal(Enum.GetValues<ActivityEventKind>().Select(k => (int)k), chunks.SelectMany(c => c.Events.Kind).Distinct().Order());
        Assert.Equal(Enum.GetValues<ActivityNetState>().Skip(1).Select(k => (int)k), files.SelectMany(f => f.States).SelectMany(s => s.Paths).Select(p => p.Net).Distinct().Order());
        Assert.Contains(files, f => f.Chunks.AsArray().Count > 2 && f.PathPages.AsArray().Count > 2);
    }

    private static void AssertSame(JsonNode expected, JsonNode actual, string what)
    {
        if (!JsonNode.DeepEquals(expected, actual))
            Assert.Fail($"{what}: expected\n{expected.ToJsonString()}\nbut was\n{actual.ToJsonString()}");
    }

    private static Fixture Read(string name) =>
        JsonSerializer.Deserialize<Fixture>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "BranchActivity", name + ".json")), Json)!;

    private static Fixture Make(string name, string description, ActivityLimits limits, List<InputRepository> input)
    {
        var timelines = input.ConvertAll(r =>
        {
            var builder = new RepositoryTimelineBuilder(r.Id, r.Name, anchorSha: r.History?.AnchorSha);
            for (var i = 0; i < r.SideCount; i++)
                builder.AddSideCommit($"side {i}", null, BranchHistoryCommitFlags.None, 0);
            foreach (var c in r.Commits)
            {
                builder.AddCommit(new TimelineCommit(c.Sha, c.CommittedAtUtc, c.Author, c.Subject, (BranchHistoryCommitFlags)c.Flags, c.SideCount));
                foreach (var file in c.Files)
                    builder.AddFile(file);
            }

            return builder.Build();
        });
        var rows = input.ConvertAll(r => new ActivityRepositoryRow(r.Id, r.Name, r.IsReference, r.History is not { } h ? null : new WorkspaceGitContextBranchHistory
        {
            State = h.State, Coverage = h.Coverage, RangePolicy = h.Policy, ParentSource = h.ParentSource, Generation = h.Generation, BranchName = h.Branch,
            ParentRef = h.ParentRef, TipSha = h.TipSha, AnchorSha = h.AnchorSha, Reason = h.Reason, LastError = h.Error,
        }));
        var topology = new ActivityTopology(
            input.ToDictionary(r => r.Id, r => r.Level),
            input.SelectMany(r => r.DependsOn.Select(d => (r.Id, On: d))).ToLookup(d => d.Id, d => d.On));

        var projection = BranchActivityProjectionBuilder.Build("fixture", timelines, limits);
        var (manifest, pages, chunks) = (BranchActivityManifest.Create(1, 1, rows, projection, topology), Playback.PagesOf(projection), Playback.ChunksOf(projection));
        var playback = new Playback(manifest, pages, chunks);
        var states = Enumerable.Range(0, projection.StepCount + 1).Select(step =>
        {
            playback.Reducer.Seek(step);
            return StateOf(playback, step);
        }).ToList();

        // Backwards, then from both ends to the middle, then twice the same.
        var last = projection.StepCount;
        List<int> seeks = [.. Enumerable.Range(0, last + 1).Reverse(), .. Enumerable.Range(0, last + 1).Select(i => i % 2 == 0 ? i / 2 : last - i / 2), last, last, 0, 0];
        return new Fixture(
            name, description, limits, input, JsonSerializer.SerializeToNode(manifest, Json)!, JsonSerializer.SerializeToNode(pages, Json)!, JsonSerializer.SerializeToNode(chunks, Json)!, states, seeks);
    }

    private static State StateOf(Playback playback, int step)
    {
        var paths = new List<PathState>();
        for (var repo = 0; repo < playback.Manifest.Repositories.Count; repo++)
        {
            for (var row = 0; row < playback.Manifest.Repositories[repo].PathCount; row++)
            {
                var state = playback.Reducer[repo, row];
                if (state.Net != ActivityNetState.Untouched)
                    paths.Add(new PathState(repo, row, playback.PathOf(repo, row), (int)state.Net, state.Count, state.Intensity, state.Lineage));
            }
        }

        return new State(step, [.. playback.Reducer.Vector], paths);
    }

    // Recording.

    private static readonly Dictionary<string, (string Description, ActivityLimits Limits, Func<List<InputRepository>> Draw)> Scenarios = new()
    {
        ["one-repository"] = (
            "Every kind of change in one repository: taken back, deleted and added again, a chain of renames, a rename onto a deleted path, a copy, mode and type changes, and a merge with side commits.",
            BranchActivityProjectionBuilder.DefaultLimits, DrawOneRepository),
        ["small-pieces"] = (
            "The same history with small limits: a commit is split over chunks, and the path table over pages.",
            new ActivityLimits(ChunkSteps: 3, ChunkBytes: 1300, PathPageBytes: 820), DrawOneRepository),
        ["workspace"] = (
            "Repositories side by side: wrong clocks, equal times, a missing date, a shallow clone, one without commits of its own, one that cannot be read, one that is being read and one that was never read.",
            BranchActivityProjectionBuilder.DefaultLimits, DrawWorkspace),
    };

    private const string Text = "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\n";

    private static List<InputRepository> DrawOneRepository()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("src/a.txt", Text).Put("src/old.txt", "old\n").Put("run.sh", "#!/bin/sh\n").Put("link", "target\n").Put("docs/readme.md", "read me\n"))
            .Commit("Change two files", t => t.Put("src/a.txt", Text + "nine\n").Put("notes.txt", "n\n"))
            .Commit("Take both back", t => t.Put("src/a.txt", Text).Delete("notes.txt"), author: "Grace")
            .Commit("Delete the readme", t => t.Delete("docs/readme.md"))
            .Commit("Add the readme again", t => t.Put("docs/readme.md", "read me again\n"))
            .Commit("Rename a to b", t => t.Move("src/a.txt", "src/b.txt"))
            .Commit("Rename b to c and change it", t => t.Move("src/b.txt", "lib/deep/c.txt").Put("lib/deep/c.txt", Text + "nine\n"))
            .Commit("Delete old", t => t.Delete("src/old.txt"))
            .Commit("Rename c to old", t => t.Move("lib/deep/c.txt", "src/old.txt"))
            .Commit("Another a", t => t.Put("src/a.txt", "not the first a\n"))
            .Commit("Copy old", t => t.Copy("src/old.txt", "src/copy.txt").Put("src/old.txt", Text + "nine\nten\n"), author: "Grace")
            .Commit("Make it run", t => t.Mode("run.sh", StoryTree.Executable))
            .Commit("Make it a link", t => t.Mode("link", StoryTree.Symlink))
            .Commit("side 1", t => t.Put("side/one.txt", "1\n"), ["Make it a link"])
            .Commit("side 2", t => t.Put("side/one.txt", "2\n").Put("side/<two> & \"three\".txt", "2\n"), ["side 1"], author: "Linus")
            .Commit("Meanwhile", t => t.Put("src/a.txt", "still another a\n"), ["Make it a link"])
            .Merge("Merge the side", "Meanwhile", "side 2", "Make it a link")
            .Commit("Not runnable after all", t => t.Mode("run.sh", StoryTree.Regular));
        return [Repository(1, "api", git, "Not runnable after all", ["base"])];
    }

    private static List<InputRepository> DrawWorkspace()
    {
        using var api = new GitStory();
        using var lib = new GitStory();
        using var web = new GitStory();
        const long Start = 1_700_000_000;
        api.Commit("base", t => t.Put("a.txt", "a\n"), time: Start)
            .Commit("api 1", t => t.Put("a.txt", "a1\n"), time: Start + 100)
            .Commit("api 2, clock in the past", t => t.Put("b.txt", "b\n"), time: Start - 900_000)
            .Commit("api 3, same time as lib", t => t.Delete("a.txt"), time: Start + 5000);
        lib.Commit("base", t => t.Put("lib.txt", "l\n"), time: Start)
            .Commit("lib 1", t => t.Put("lib.txt", "l1\n"), time: Start + 90, author: "Grace")
            .Commit("lib 2", t => t.Put("lib.txt", "l2\n"), time: Start + 5000, author: "Grace")
            .Commit("lib 3", t => t.Put("lib.txt", "l\n"), time: Start + 5000, author: "Grace");
        web.Commit("cut off here", t => t.Put("web.txt", "w\n"), time: Start)
            .Commit("web 1", t => t.Put("web.txt", "w1\n"), time: Start + 200);

        var undated = Repository(1, "api", api, "api 3, same time as lib", ["base"]) with { Level = 2, DependsOn = [2] };
        undated.Commits[1] = undated.Commits[1] with { CommittedAtUtc = null, Subject = "api 2, no date" };
        return
        [
            undated,
            new InputRepository(4, "broken", false, 1, [], 0, new InputHistory(
                BranchHistoryState.Failed, GitHistoryCoverage.Unavailable, GitHistoryRangePolicy.None, GitHistoryParentSource.None, 0, null, null, null, null,
                "The checkout is not there.", "The checkout is not there."), []),
            Repository(5, "even", lib, "base", ["base"]) with { IsReference = true, Level = 1 },
            Repository(2, "lib", lib, "lib 3", ["base"]) with { Level = 1 },
            new InputRepository(6, "new", false, null, [], 0, null, []),
            new InputRepository(7, "reading", false, null, [], 0, new InputHistory(
                BranchHistoryState.Loading, GitHistoryCoverage.Complete, GitHistoryRangePolicy.None, GitHistoryParentSource.None, 0, null, null, null, null, null, null), []),
            Repository(3, "web", web, "web 1", [], shallowAt: ["cut off here"]) with { Level = 3, DependsOn = [1, 2] },
        ];
    }

    private static InputRepository Repository(int id, string name, GitStory git, string tip, string[] excluded, params string[] shallowAt)
    {
        var history = git.Read(tip, excluded, shallowAt);
        var layout = BranchHistoryLayout.Create(history, history.Commits);
        return new InputRepository(id, name, false, null, [], layout.Commits.Count(c => c.SpineIndex is null),
            new InputHistory(
                BranchHistoryState.Ready, history.Coverage, history.RangePolicy, GitHistoryParentSource.Recorded, 1, history.BranchName, "refs/remotes/origin/main",
                history.HeadSha, layout.AnchorSha, null, null),
            layout.Commits.Where(c => c.SpineIndex > 0).OrderBy(c => c.SpineIndex).Select(c => new InputCommit(
                c.Commit.Sha, c.Commit.CommittedAt?.UtcDateTime, c.Commit.AuthorName, c.Commit.Subject, (int)c.Flags, layout.Commits.Count(s => s.MergedBySha == c.Commit.Sha),
                c.Commit.Files.Select(f => new TimelineFile(f.Kind, f.Path, f.OriginalPath, f.OldMode, f.NewMode, f.OldBlob, f.NewBlob)).ToList())).ToList());
    }

    private static void Record(string name)
    {
        var (description, limits, draw) = Scenarios[name];
        var text = JsonSerializer.Serialize(Make(name, description, limits, draw()), Json) + "\r\n";
        var source = Path.Combine(ConventionSource.AppDirectory, "..", "GrayMoon.App.Tests", "Fixtures", "BranchActivity");
        foreach (var directory in new[] { source, Path.Combine(AppContext.BaseDirectory, "Fixtures", "BranchActivity") })
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, name + ".json"), text);
        }
    }
}
