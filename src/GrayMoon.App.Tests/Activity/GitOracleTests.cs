using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Application.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// Git is the judge: after every step the state that was played has to be what Git finds between the tree playback
/// started from and the commit of the step. The histories are real repositories, and the state comes from the payload the
/// browser gets.
/// </summary>
[Trait("Category", "Slow")]
public sealed class GitOracleTests
{
    private const string Text = "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\n";

    /// <summary>Compares every step of one repository with <c>git ls-tree</c> and <c>git diff --raw --no-renames</c>.</summary>
    private static void AssertEveryStepIsWhatGitHas(GitStory git, Playback playback, int repoIndex, BranchHistoryLayout layout, int every = 1)
    {
        var anchor = git.LsTree(layout.AnchorSha);
        var shaAt = layout.Commits.Where(c => c.SpineIndex > 0).ToDictionary(c => c.SpineIndex!.Value, c => c.Commit.Sha);
        for (var position = 0; position <= playback.Reducer.StepCount; position++)
        {
            if (position % every != 0 && position != playback.Reducer.StepCount)
                continue;
            playback.Reducer.Seek(position);
            var spine = playback.Reducer.Vector[repoIndex];
            var sha = spine == 0 ? layout.AnchorSha : shaAt[spine];
            if (sha is null)
            {
                Assert.Empty(playback.Touched(repoIndex));
                continue;
            }

            var touched = playback.Touched(repoIndex);
            var tree = git.LsTree(sha);

            var expected = git.Diff(layout.AnchorSha, sha).ToDictionary(d => d.Key, d => d.Value switch
            {
                'A' => ActivityNetState.Added,
                'D' => ActivityNetState.Deleted,
                'M' or 'T' => ActivityNetState.Modified,
                _ => throw new InvalidOperationException($"{d.Value} {d.Key}"),
            });
            var changed = touched
                .Where(t => t.Value.Net is ActivityNetState.Added or ActivityNetState.Deleted or ActivityNetState.Modified)
                .ToDictionary(t => t.Key, t => t.Value.Net);
            Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal), changed.OrderBy(e => e.Key, StringComparer.Ordinal));

            Assert.All(touched.Where(t => t.Value.Net == ActivityNetState.TouchedUnchanged), t => Assert.Equal(anchor[t.Key], tree[t.Key]));
            Assert.All(touched.Where(t => t.Value.Net == ActivityNetState.Transient), t => Assert.False(anchor.ContainsKey(t.Key) || tree.ContainsKey(t.Key), t.Key));

            // The whole tree, untouched files included, follows from the start and the state.
            var played = anchor.Keys.ToHashSet(StringComparer.Ordinal);
            played.ExceptWith(touched.Where(t => t.Value.Net == ActivityNetState.Deleted).Select(t => t.Key));
            played.UnionWith(touched.Where(t => t.Value.Net == ActivityNetState.Added).Select(t => t.Key));
            Assert.Equal(tree.Keys.Order(StringComparer.Ordinal), played.Order(StringComparer.Ordinal));
        }
    }

    /// <summary>What a list shows of each step: of the commit alone, and of the branch up to it. Renames apart, both have to be what Git finds.</summary>
    private static void AssertEveryListIsWhatGitHas(GitStory git, RepositoryTimeline timeline)
    {
        foreach (var commit in timeline.Commits)
        {
            var at = timeline.IndexOf(commit.Sha);
            var parent = at == 0 ? timeline.AnchorSha : timeline.Commits[at - 1].Sha;
            Assert.Equal(Sorted(git.Diff(parent, commit.Sha)), Sorted(Apart(timeline.FilesOfCommit(at))));
            Assert.Equal(Sorted(git.Diff(timeline.AnchorSha, commit.Sha)), Sorted(Apart(timeline.FilesUpTo(at))));
        }

        static IEnumerable<KeyValuePair<string, char>> Sorted(Dictionary<string, char> files) => files.OrderBy(f => f.Key, StringComparer.Ordinal);

        // A rename is a deleted and a new file for a diff without renames, and a copy is a new one.
        static Dictionary<string, char> Apart(List<GitRevisionFileChange> files) => files
            .SelectMany(f => f.Kind switch
            {
                GitChangeKind.Renamed => [(f.OriginalPath!, 'D'), (f.Path, 'A')],
                GitChangeKind.Copied or GitChangeKind.Added => [(f.Path, 'A')],
                GitChangeKind.Deleted => [(f.Path, 'D')],
                GitChangeKind.TypeChanged => [(f.Path, 'T')],
                _ => new[] { (f.Path, 'M') },
            })
            .ToDictionary(f => f.Item1, f => f.Item2, StringComparer.Ordinal);
    }

    private static string Listed(List<GitRevisionFileChange> files) => string.Join(", ", files.Select(f => $"{f.Kind} {(f.OriginalPath is { } from ? from + " > " : "")}{f.Path}"));

    [Fact]
    public void The_lists_follow_a_file_through_renames_and_changes_that_are_taken_back()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a", Text).Put("b", "b\n").Put("link", "link\n").Put("run", "run\n").Put("gone", "gone\n"))
            .Commit("rename", t => t.Move("a", "dir/a").Delete("gone"))
            .Commit("again", t => t.Move("dir/a", "c").Put("new", "new\n"))
            .Commit("rewrite", t => t.Put("c", "all of it is another text\n").Delete("new"))
            .Commit("types", t => t.Put("link", "b", StoryTree.Symlink).Mode("run", StoryTree.Executable))
            .Commit("replace", t => t.Put("a", "a new file at the old place\n"))
            .Commit("back", t => t.Delete("a").Delete("c").Put("a", Text).Put("link", "link\n").Mode("run", StoryTree.Regular).Put("gone", "gone\n"));
        var (timeline, _) = git.Timeline(1, "api", "back", "base");

        AssertEveryListIsWhatGitHas(git, timeline);

        string UpTo(string name) => Listed(timeline.FilesUpTo(timeline.IndexOf(git[name])));
        Assert.Equal("Renamed a > dir/a, Deleted gone", UpTo("rename"));
        Assert.Equal("Renamed a > c, Deleted gone, Added new", UpTo("again"));
        // Git finds no rename between the ends, because nothing of the text is left. The history knows it.
        Assert.Equal("Renamed a > c, Deleted gone", UpTo("rewrite"));
        Assert.Equal("Renamed a > c, Deleted gone, TypeChanged link, Modified run", UpTo("types"));
        // Another file is at the old place: what left it is a copy of what was there.
        Assert.Equal("Modified a, Copied a > c, Deleted gone, TypeChanged link, Modified run", UpTo("replace"));
        Assert.Equal("", UpTo("back"));
        Assert.Equal("Renamed dir/a > c, Added new", Listed(timeline.FilesOfCommit(timeline.IndexOf(git["again"]))));
        Assert.Equal(-1, timeline.IndexOf(git["base"]));
    }

    private static (Playback Playback, BranchHistoryLayout Layout) Play(GitStory git, string tip, params string[] excluded)
    {
        var (timeline, layout) = git.Timeline(1, "api", tip, excluded);
        return (Playback.Of([timeline], checkpointInterval: 3), layout);
    }

    [Fact]
    public void A_change_that_is_taken_back_leaves_no_difference_but_was_there()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", Text).Put("b.txt", "b"))
            .Commit("change", t => t.Put("a.txt", Text + "nine\n").Put("new.txt", "n"))
            .Commit("back", t => t.Put("a.txt", Text).Delete("new.txt"))
            .Commit("gone", t => t.Delete("a.txt"))
            .Commit("again", t => t.Put("a.txt", Text))
            .Commit("other", t => t.Put("a.txt", "other"));

        var (playback, layout) = Play(git, "other", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal(["a.txt Modified 1 0", "new.txt Added 1 1"], playback.At(1));
        Assert.Equal(["a.txt TouchedUnchanged 2 0", "new.txt Transient 2 1"], playback.At(2));
        Assert.Equal(["a.txt Deleted 3 0", "new.txt Transient 2 1"], playback.At(3));
        Assert.Equal(["a.txt TouchedUnchanged 4 0", "new.txt Transient 2 1"], playback.At(4));
        Assert.Equal(["a.txt Modified 5 0", "new.txt Transient 2 1"], playback.At(5));
        Assert.Equal([], playback.At(0));
    }

    [Fact]
    public void A_file_stays_one_file_through_a_chain_of_renames_and_back()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("src/a.txt", Text).Put("keep.txt", "k"))
            .Commit("to b", t => t.Move("src/a.txt", "src/b.txt"))
            .Commit("to c", t => t.Move("src/b.txt", "lib/deep/c.txt").Put("lib/deep/c.txt", Text + "nine\n"))
            .Commit("home", t => t.Move("lib/deep/c.txt", "src/a.txt").Put("src/a.txt", Text));

        var (playback, layout) = Play(git, "home", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal(["src/a.txt Deleted 0 -1", "src/b.txt Added 1 0"], playback.At(1));
        Assert.Equal(["lib/deep/c.txt Added 2 0", "src/a.txt Deleted 0 -1", "src/b.txt Transient 0 -1"], playback.At(2));
        Assert.Equal(["lib/deep/c.txt Transient 0 -1", "src/a.txt TouchedUnchanged 3 0", "src/b.txt Transient 0 -1"], playback.At(3));
    }

    [Fact]
    public void A_rename_onto_a_deleted_path_brings_its_own_file_and_a_new_file_on_a_path_that_was_left_is_another()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", "something else entirely\n").Put("b.txt", Text))
            .Commit("delete a", t => t.Delete("a.txt"))
            .Commit("b becomes a", t => t.Move("b.txt", "a.txt"))
            .Commit("new b", t => t.Put("b.txt", "completely new\n"));

        var (playback, layout) = Play(git, "new b", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal(["a.txt Deleted 1 0"], playback.At(1));
        Assert.Equal(["a.txt Modified 1 1", "b.txt Deleted 0 -1"], playback.At(2));
        Assert.Equal(["a.txt Modified 1 1", "b.txt Modified 1 2"], playback.At(3));
    }

    [Fact]
    public void Copies_modes_types_and_submodules()
    {
        const string SubmoduleA = "1111111111111111111111111111111111111111";
        const string SubmoduleB = "2222222222222222222222222222222222222222";
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", Text).Put("run.sh", "#!/bin/sh\n").Put("link", "target\n").Put("sub", SubmoduleA, StoryTree.Submodule))
            // Git looks for the source of a copy among the files the commit changed.
            .Commit("copy", t => t.Copy("a.txt", "copy.txt").Put("a.txt", Text + "nine\n"))
            .Commit("mode", t => t.Mode("run.sh", StoryTree.Executable))
            .Commit("type", t => t.Mode("link", StoryTree.Symlink))
            .Commit("submodule", t => t.Put("sub", SubmoduleB, StoryTree.Submodule))
            .Commit("back", t => t.Mode("run.sh", StoryTree.Regular).Mode("link", StoryTree.Regular).Put("sub", SubmoduleA, StoryTree.Submodule))
            .Commit("file becomes folder", t => t.Delete("link").Put("link/inside.txt", "i"));

        var (playback, layout) = Play(git, "file becomes folder", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal(["a.txt Modified 1 0", "copy.txt Added 1 1"], playback.At(1));
        Assert.Contains((int)ActivityEventKind.Copied, playback.Events(e => e.Kind));
        Assert.Contains((int)ActivityEventKind.TypeChanged, playback.Events(e => e.Kind));
        Assert.Contains("run.sh Modified 1 2", playback.At(2));
        Assert.Contains("link Modified 1 3", playback.At(3));
        Assert.Contains("run.sh TouchedUnchanged 2 2", playback.At(5));
        Assert.Contains("sub TouchedUnchanged 2 4", playback.At(5));
    }

    [Fact]
    public void A_merge_is_one_step_and_the_commits_it_brought_in_are_not_applied_again()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", Text).Put("main.txt", "m"))
            .Commit("one", t => t.Put("one.txt", "1"))
            .Commit("side 1", t => t.Put("side.txt", "s").Put("a.txt", Text + "side\n"), ["one"])
            .Commit("side 2", t => t.Put("side.txt", "s2").Delete("one.txt"), ["side 1"])
            .Commit("two", t => t.Put("two.txt", "2"), ["one"])
            .Merge("merge side", "two", "side 2", "one")
            .Commit("upstream", t => t.Put("main.txt", "m2").Put("upstream.txt", "u"), ["base"])
            .Merge("merge main", "merge side", "upstream", "base")
            .Commit("last", t => t.Delete("side.txt"));

        var (playback, layout) = Play(git, "last", "upstream");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal(["one", "two", "merge side", "merge main", "last"], playback.Steps(s => s.Subject));
        Assert.Equal([0, 0, 1, 3, 0], playback.Steps(s => s.Flags));
        Assert.Equal([0, 0, 2, 0, 0], playback.Steps(s => s.SideCount));
        Assert.Equal((5, 2), (playback.Manifest.Repositories[0].SpineCount, playback.Manifest.Repositories[0].SideCount));
        // The second side commit changed side.txt again. The main line saw it once.
        Assert.Contains("side.txt Added 1 4", playback.At(3));
    }

    [Fact]
    public void A_history_from_the_first_commit_starts_from_nothing_and_a_rebased_one_from_its_new_base()
    {
        using var git = new GitStory();
        git.Commit("root", t => t.Put("a.txt", Text).Put("dir/b.txt", "b"))
            .Commit("main", t => t.Put("dir/b.txt", "main"))
            .Commit("mine", t => t.Put("a.txt", Text + "mine\n"), ["root"])
            .Commit("mine 2", t => t.Put("dir/b.txt", "mine"), ["mine"])
            .Commit("mine rebased", t => t.Put("a.txt", Text + "mine\n"), ["main"])
            .Commit("mine 2 rebased", t => t.Put("dir/b.txt", "mine"), ["mine rebased"]);

        var (all, allLayout) = Play(git, "main");
        Assert.Null(allLayout.AnchorSha);
        AssertEveryStepIsWhatGitHas(git, all, 0, allLayout);
        Assert.Equal(["a.txt Added 1 0", "dir/b.txt Added 2 1"], all.At(2));

        var (before, beforeLayout) = Play(git, "mine 2", "main");
        Assert.Equal(git["root"], beforeLayout.AnchorSha);
        AssertEveryStepIsWhatGitHas(git, before, 0, beforeLayout);

        var (after, afterLayout) = Play(git, "mine 2 rebased", "main");
        Assert.Equal(git["main"], afterLayout.AnchorSha);
        AssertEveryStepIsWhatGitHas(git, after, 0, afterLayout);
    }

    [Fact]
    public void A_merge_can_keep_one_side_and_drop_the_other()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", Text).Put("b.txt", "b"))
            .Commit("ours", t => t.Put("a.txt", "ours"))
            .Commit("theirs", t => t.Put("a.txt", "theirs").Put("new.txt", "n").Delete("b.txt"), ["base"])
            .Commit("keep ours", _ => { }, ["ours", "theirs"])
            .Commit("theirs 2", t => t.Put("a.txt", "theirs 2"), ["theirs"])
            .Commit("take theirs", t => t.Put("a.txt", "theirs 2").Put("new.txt", "n").Delete("b.txt"), ["keep ours", "theirs 2"]);

        var (playback, layout) = Play(git, "take theirs", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal([1, 0, 3], playback.Steps(s => s.EventCount));
        Assert.Equal([0, 1, 1], playback.Steps(s => s.SideCount));
    }

    [Fact]
    public void Names_that_are_swapped_changed_only_in_case_or_become_the_other_thing()
    {
        const string Other = "red\ngreen\nblue\nyellow\nwhite\nblack\n";
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", Text).Put("b.txt", Other).Put("Readme.md", Text + "readme\n").Put("thing/one.txt", "1").Put("thing/two.txt", "2"))
            .Commit("swap", t => t.Put("a.txt", Other).Put("b.txt", Text))
            .Commit("case", t => t.Move("Readme.md", "README.md"))
            .Commit("folder becomes file", t => t.Delete("thing/one.txt").Delete("thing/two.txt").Put("thing", "a file now"))
            .Commit("and back", t => t.Delete("thing").Put("thing/one.txt", "1").Move("README.md", "Readme.md"));

        var (playback, layout) = Play(git, "and back", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        // Git says of a swap that both changed, and nothing is claimed beyond that.
        Assert.Equal(["a.txt Modified 1 0", "b.txt Modified 1 1"], playback.At(1));
        Assert.Contains("README.md Added 1 2", playback.At(2));
        Assert.Contains("Readme.md TouchedUnchanged 2 2", playback.At(4));
        Assert.Contains("thing Transient 2 3", playback.At(4));
    }

    [Fact]
    public void One_source_renamed_and_copied_in_one_commit()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", Text))
            .Commit("split", t => t.Copy("a.txt", "b.txt").Move("a.txt", "c.txt"))
            .Commit("change", t => t.Put("b.txt", Text + "b\n").Put("c.txt", Text + "c\n"));

        var (playback, layout) = Play(git, "change", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal([(int)ActivityEventKind.Renamed, (int)ActivityEventKind.Copied], playback.Events(e => e.Kind).Take(2).Order());
        // One of the two is the old file, the other one is new.
        var after = playback.Touched(0);
        Assert.Equal((ActivityNetState.Deleted, 0), (after["a.txt"].Net, after["a.txt"].Count));
        Assert.NotEqual(after["b.txt"].Lineage, after["c.txt"].Lineage);
    }

    [Fact]
    public void A_history_without_a_common_root_can_be_merged_in()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", Text))
            .Commit("one", t => t.Put("a.txt", Text + "one\n"))
            .Commit("foreign root", t => t.Put("lib/x.txt", "x").Put("lib/y.txt", "y"), [])
            .Commit("foreign 2", t => t.Put("lib/x.txt", "x2"), ["foreign root"])
            .Commit("import", t => t.Put("lib/x.txt", "x2").Put("lib/y.txt", "y"), ["one", "foreign 2"]);

        var (playback, layout) = Play(git, "import", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal(git["base"], layout.AnchorSha);
        Assert.Equal([0, 2], playback.Steps(s => s.SideCount));
    }

    [Fact]
    public void A_shallow_clone_starts_from_the_tree_at_its_boundary()
    {
        using var git = new GitStory();
        git.Commit("not there", t => t.Put("old.txt", "o").Put("a.txt", "0"))
            .Commit("boundary", t => t.Put("a.txt", Text))
            .Commit("side not there", t => t.Put("side.txt", "0"), ["not there"])
            .Commit("side boundary", t => t.Put("side.txt", "s"), ["side not there"])
            .Commit("one", t => t.Put("a.txt", Text + "one\n").Delete("old.txt"), ["boundary"])
            .Commit("merge", t => t.Put("side.txt", "s"), ["one", "side boundary"])
            .Commit("back", t => t.Put("a.txt", Text));

        var history = git.Read("back", [], "boundary", "side boundary");
        var layout = BranchHistoryLayout.Create(history, history.Commits);
        var playback = Playback.Of([GitStory.TimelineOf(1, "api", layout)]);

        Assert.Equal(git["boundary"], layout.AnchorSha);
        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        Assert.Equal(["one", "merge", "back"], playback.Steps(s => s.Subject));
        Assert.Equal([0, 1, 0], playback.Steps(s => s.SideCount));
        // The commit at the boundary is stored, but it is neither a step nor a side commit.
        Assert.Equal((5, 3, 1), (history.Commits.Count, playback.Manifest.Repositories[0].SpineCount, playback.Manifest.Repositories[0].SideCount));
    }

    [Fact]
    public void Paths_that_only_Git_can_have()
    {
        string[] paths = ["with space/a b.txt", "line\nbreak.txt", "tab\there.txt", "\u00fcmlaut/\u6587\u4ef6.txt", "Case.txt", "case.txt", "-dash", "quote\"it", "@", ":100644", "<script>&amp;.md"];
        using var git = new GitStory();
        git.Commit("base", t => t.Put("start", "s"))
            .Commit("add", t => Array.ForEach(paths, p => t.Put(p, p)))
            .Commit("remove", t => t.Delete("Case.txt").Delete("line\nbreak.txt"));

        var (playback, layout) = Play(git, "remove", "base");

        AssertEveryStepIsWhatGitHas(git, playback, 0, layout);
        playback.Reducer.Seek(1);
        Assert.Equal(paths.Order(StringComparer.Ordinal), playback.Touched(0).Keys);
    }

    /// <summary>
    /// Three repositories with drawn histories: every kind of change, branches that come back by a merge, upstream merges,
    /// and clocks that are wrong by years, equal, or not readable at all.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Drawn_histories_keep_the_order_of_every_repository_and_the_state_Git_has(int seed)
    {
        var random = new Random(seed);
        var stories = new List<GitStory>();
        try
        {
            var played = new List<(GitStory Git, RepositoryTimeline Timeline, BranchHistoryLayout Layout)>();
            for (var r = 0; r < 3; r++)
            {
                var git = new GitStory();
                stories.Add(git);
                Draw(git, random, steps: 22);
                var (timeline, layout) = git.Timeline(r + 1, $"repo-{r}", "tip", "upstream");
                played.Add((git, timeline, layout));
            }

            // Small pieces: steps are split over chunks, and tables over pages.
            var limits = new ActivityLimits(ChunkSteps: 7, ChunkBytes: 1500, PathPageBytes: 1200);
            var playback = Playback.Of(played.Select(p => p.Timeline).ToList(), limits, checkpointInterval: 5);

            var repoIndex = playback.Steps(s => s.RepoIndex);
            var sha = playback.Steps(s => s.Sha);
            for (var r = 0; r < played.Count; r++)
            {
                var line = played[r].Layout.Commits.Where(c => c.SpineIndex > 0).OrderBy(c => c.SpineIndex).Select(c => c.Commit.Sha);
                Assert.Equal(line, sha.Where((_, i) => repoIndex[i] == r));
                AssertEveryStepIsWhatGitHas(played[r].Git, playback, r, played[r].Layout, every: 9);
                AssertEveryListIsWhatGitHas(played[r].Git, played[r].Timeline);
            }

            var time = playback.Steps(s => s.Time);
            Assert.All(time.Zip(time.Skip(1)), pair => Assert.True(pair.First <= pair.Second, $"{pair.First} > {pair.Second}"));

            // Every way to a position gives the same state.
            var states = Enumerable.Range(0, playback.Reducer.StepCount + 1).Select(p => playback.At(p, 1)).ToList();
            for (var i = 0; i < 60; i++)
            {
                var position = random.Next(states.Count);
                Assert.Equal(states[position], playback.At(position, 1));
            }
        }
        finally
        {
            stories.ForEach(s => s.Dispose());
        }
    }

    private static void Draw(GitStory git, Random random, int steps)
    {
        string Content() => string.Join('\n', Enumerable.Range(0, 12).Select(_ => random.Next(6))) + "\n";
        long Time() => random.Next(4) switch
        {
            0 => 1_700_000_000,
            1 => 1_700_000_000 + random.Next(100_000),
            2 => 1_500_000_000 + random.Next(100_000_000),
            _ => 1_900_000_000 + random.Next(1000),
        };
        void Change(StoryTree tree)
        {
            for (var n = random.Next(1, 5); n > 0; n--)
            {
                var files = tree.Files.Keys.ToList();
                var file = files.Count == 0 ? null : files[random.Next(files.Count)];
                var name = $"{(random.Next(2) == 0 ? "src/" : "")}{(random.Next(3) == 0 ? "deep/er/" : "")}f{random.Next(14)}.txt";
                switch (file is null ? 0 : random.Next(9))
                {
                    case 0 or 1: tree.Put(name, Content()); break;
                    case 2: tree.Delete(file!); break;
                    case 3 or 4 when !tree.Files.ContainsKey(name): tree.Move(file!, name); break;
                    case 5 when !tree.Files.ContainsKey(name): tree.Copy(file!, name).Put(file!, tree.Files[file!].Content + "x\n"); break;
                    case 6: tree.Mode(file!, tree.Files[file!].Mode == StoryTree.Regular ? StoryTree.Executable : StoryTree.Regular); break;
                    // The content of the start again, so that differences disappear.
                    case 7 when git.TreeOf("base").Files.TryGetValue(file!, out var old): tree.Put(file!, old.Content, old.Mode); break;
                    default: tree.Put(file!, tree.Files[file!].Content + random.Next(5) + "\n"); break;
                }
            }
        }

        git.Commit("base", t => { for (var i = 0; i < 9; i++) t.Put($"src/f{i}.txt", Content()); }, [], Time())
            .Commit("upstream", t => t.Put("up/stream.txt", "u").Put("src/f1.txt", "upstream\n"), ["base"], Time());
        var tip = "base";
        for (var i = 0; i < steps; i++)
        {
            var name = i == steps - 1 ? "tip" : $"c{i}";
            if (i == steps / 2)
            {
                git.Merge(name, tip, "upstream", "base", Time());
            }
            else if (random.Next(5) == 0)
            {
                git.Commit(name + "-side", Change, [tip], Time()).Commit(name + "-side-2", Change, [name + "-side"], Time());
                git.Commit(name + "-main", Change, [tip], Time());
                git.Merge(name, name + "-main", name + "-side-2", tip, Time());
            }
            else
            {
                git.Commit(name, Change, [tip], Time());
            }

            tip = name;
        }
    }
}
