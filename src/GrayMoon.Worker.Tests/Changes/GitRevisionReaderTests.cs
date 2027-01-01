using System.Text;
using System.Text.Json;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using LibGit2Sharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>Commits, comparisons, trees and file contents read by commit id, against real git.</summary>
public sealed class GitRevisionReaderTests : IDisposable
{
    private static readonly string LongText = string.Concat(Enumerable.Range(0, 40).Select(i => $"line {i}\n"));

    private readonly HistoryRepository _repo = new();

    public void Dispose() => _repo.Dispose();

    private Task<GitBranchHistory> ReadAsync(GitRevisionReader? reader = null, GitBranchHistoryRequest? request = null) =>
        (reader ?? _repo.Reader()).GetBranchHistoryAsync(_repo.Path, request ?? new() { ParentBranch = "main" }, CancellationToken.None);

    private static Task<GitRevisionFileDiff> DiffAsync(HistoryRepository repo, string? from, string to, string path, string? originalPath = null) =>
        repo.Reader().GetFileDiffAsync(repo.Path, from, to, path, originalPath, CancellationToken.None);

    // ---------------------------------------------------------------- a repository that cannot be opened

    public enum Damage
    {
        HeadIsGone,
        HeadIsEmpty,
        HeadIsNoise,

        /// <summary>The worktree is whole, the repository it belongs to is not.</summary>
        HeadOfTheMainRepositoryIsGone,
        WorktreePointsToNothing,
        MainRepositoryIsGone,
    }

    /// <summary>With a HEAD that says nothing the repository opens, and a commit can be read by its id. Its history needs HEAD.</summary>
    [Theory]
    [InlineData(Damage.HeadIsGone, "Git cannot open this repository.", false)]
    [InlineData(Damage.HeadIsEmpty, "The repository could not be read: ", true)]
    [InlineData(Damage.HeadIsNoise, "The repository could not be read: ", true)]
    [InlineData(Damage.HeadOfTheMainRepositoryIsGone, "Git cannot open this repository.", true)]
    [InlineData(Damage.WorktreePointsToNothing, "Git cannot open this repository.", false)]
    [InlineData(Damage.MainRepositoryIsGone, "Git cannot open this repository.", false)]
    public async Task A_folder_that_git_cannot_open_fails_with_that_reason_and_does_not_count_as_missing(Damage damage, string expected, bool hasTree)
    {
        var path = Break(damage);

        var history = await new GetGitBranchHistoryCommand(_repo.Reader()).ExecuteAsync(RequestFor(path));
        var tree = await Record.ExceptionAsync(() => _repo.Reader().GetTreeAsync(path, _repo.First, null, 0, CancellationToken.None));

        Assert.False(history.Success);
        Assert.Null(history.History);
        Assert.StartsWith(expected, history.ErrorMessage);
        // The App shows it to a person, also in a browser on another computer.
        Assert.DoesNotContain(Path.GetFileName(_repo.Root), history.ErrorMessage);
        if (hasTree)
            Assert.Null(tree);
        else
            Assert.Equal((expected, false), (tree!.Message, Assert.IsType<GitRevisionReadException>(tree).IsUnavailable));
    }

    /// <summary>An empty folder is what a clone that failed leaves: GrayMoon calls that "not cloned", and there is nothing Git could open.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_that_is_missing_or_has_no_repository_is_not_on_this_computer(bool isThere)
    {
        var path = Path.Combine(_repo.Root, "other");
        if (isThere)
            Directory.CreateDirectory(path);

        var history = await _repo.Reader().GetBranchHistoryAsync(path, new(), CancellationToken.None);
        var tree = await Assert.ThrowsAsync<GitRevisionReadException>(() => _repo.Reader().GetTreeAsync(path, _repo.First, null, 0, CancellationToken.None));

        Assert.Equal((GitHistoryCoverage.Unavailable, "The repository is not on this computer."), (history.Coverage, history.Reason));
        Assert.Equal(("The repository is not on this computer.", true), (tree.Message, tree.IsUnavailable));
    }

    /// <summary>The diff of the working tree tells the two apart as well.</summary>
    [Theory]
    [InlineData(false, "This is a folder, and there is no repository in it.")]
    [InlineData(true, "Git cannot open this repository.")]
    public void A_folder_in_the_working_tree_says_whether_a_repository_is_in_it(bool hasDamagedRepository, string expected)
    {
        var inner = Path.Combine(_repo.Path, "inner");
        Directory.CreateDirectory(inner);
        if (hasDamagedRepository)
        {
            HistoryRepository.GitIn(inner, "init", "-q");
            File.Delete(Path.Combine(inner, ".git", "HEAD"));
        }

        var diff = WorkingTreeDiffReader.Read(_repo.Access, _repo.Path, new GitDiffRequest("inner/", GitDiffComparison.WorkingTree), CancellationToken.None);

        Assert.Equal((GitDiffContentState.Error, expected), (diff.State, diff.ErrorMessage));
    }

    /// <summary>
    /// Git needs no HEAD of the main repository for the status of a worktree. So the scans of such a worktree go on working, and none of
    /// them tells the App when the main repository is repaired.
    /// </summary>
    [Theory]
    [InlineData(Damage.HeadIsGone, false)]
    [InlineData(Damage.HeadOfTheMainRepositoryIsGone, true)]
    public async Task The_status_scan_of_a_worktree_works_while_the_main_repository_has_no_head(Damage damage, bool works)
    {
        var path = Break(damage);
        var services = new WorktreeTestServices();
        var status = new GitCliRepositoryGitChangesService(
            services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: services.Access);

        Assert.Equal(works, (await status.GetStatusAsync(path, 1, CancellationToken.None)).Success);
    }

    /// <summary>The folder of the checkout, in a clone of its own: the one of the scenario is open.</summary>
    private string Break(Damage damage)
    {
        var main = Path.Combine(_repo.Root, "ws", "damaged");
        var worktree = Path.Combine(_repo.Root, "ws", "tree-of-damaged");
        HistoryRepository.GitIn(_repo.Root, "clone", "-q", _repo.OriginPath, main);
        HistoryRepository.GitIn(main, "worktree", "add", "-q", "-b", "other", worktree);
        var head = Path.Combine(main, ".git", "HEAD");
        switch (damage)
        {
            case Damage.HeadIsEmpty:
                File.WriteAllText(head, "");
                break;
            case Damage.HeadIsNoise:
                File.WriteAllText(head, "\0\0\0 no reference\n");
                break;
            case Damage.WorktreePointsToNothing:
                File.Delete(Path.Combine(worktree, ".git")); // hidden, so it cannot be written over
                File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {Path.Combine(_repo.Root, "nothing").Replace('\\', '/')}\n");
                break;
            case Damage.MainRepositoryIsGone:
                TestDirectory.Delete(main);
                break;
            default:
                File.Delete(head);
                break;
        }

        return damage is Damage.HeadOfTheMainRepositoryIsGone or Damage.WorktreePointsToNothing or Damage.MainRepositoryIsGone ? worktree : main;
    }

    /// <summary>The root of a request is known to the whole process from then on, so it is never the temp folder, which has those of the other tests.</summary>
    private GetGitBranchHistoryRequest RequestFor(string path) => new()
    {
        WorkspaceRoot = _repo.Root,
        WorkspaceName = "ws",
        RepositoryName = Path.GetFileName(path),
    };

    // ---------------------------------------------------------------- history

    [Fact]
    public async Task Commits_carry_their_header_and_the_files_against_the_first_parent()
    {
        var a = _repo.Commit("add", tree => _repo.Put(tree, "src/big.txt", LongText), _repo.First);
        var b = _repo.Commit("move", tree => { tree.Remove("src/big.txt"); _repo.Put(tree, "src/moved.txt", LongText + "x\n"); }, a);
        var c = _repo.Commit("copy", tree => { _repo.Put(tree, "src/moved.txt", LongText + "y\n"); _repo.Put(tree, "copy.txt", LongText + "x\n"); }, b);
        var d = _repo.Commit("link", tree => { tree.Remove("copy.txt"); _repo.Put(tree, "README.md", "target", Mode.SymbolicLink); }, c);
        _repo.CheckOut("feature", d);

        var history = await ReadAsync();

        Assert.Equal([d, c, b, a], history.Commits.Select(x => x.Sha));
        Assert.Equal(("add", "Ann Author"), (history.Commits[3].Subject, history.Commits[3].AuthorName));
        Assert.Equal([_repo.First], history.Commits[3].Parents);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 12, 1, 0, TimeSpan.Zero), history.Commits[3].CommittedAt);
        Assert.Equal(history.Commits[3].CommittedAt, history.Commits[3].AuthoredAt);

        var added = Assert.Single(history.Commits[3].Files);
        Assert.Equal((GitChangeKind.Added, "src/big.txt", null, null, "100644"), (added.Kind, added.Path, added.OldMode, added.OldBlob, added.NewMode));
        Assert.Equal(_repo.Git("rev-parse", a + ":src/big.txt").Trim(), added.NewBlob);

        var moved = Assert.Single(history.Commits[2].Files);
        Assert.Equal((GitChangeKind.Renamed, "src/moved.txt", "src/big.txt"), (moved.Kind, moved.Path, moved.OriginalPath));
        Assert.InRange(moved.Similarity!.Value, 90, 99);
        Assert.Equal(added.NewBlob, moved.OldBlob);

        Assert.Equal([(GitChangeKind.Copied, "copy.txt", "src/moved.txt", 100), (GitChangeKind.Modified, "src/moved.txt", null, null)],
            history.Commits[1].Files.Select(f => (f.Kind, f.Path, f.OriginalPath, f.Similarity)));

        Assert.Equal([(GitChangeKind.TypeChanged, "README.md", "100644", "120000"), (GitChangeKind.Deleted, "copy.txt", "100644", null)],
            history.Commits[0].Files.Select(f => (f.Kind, f.Path, f.OldMode, f.NewMode)));
        Assert.Null(history.Commits[0].Files[1].NewBlob);
    }

    [Fact]
    public async Task A_merge_is_listed_once_with_its_diff_against_the_first_parent_and_the_side_commits_stay()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var side = _repo.Commit("side", _repo.First);
        var f2 = _repo.Commit("f2", f1);
        var merge = _repo.Merge(f2, side);
        _repo.CheckOut("feature", merge);

        var history = await ReadAsync();

        Assert.Equal(merge, history.Commits[0].Sha);
        Assert.Equal([f2, side], history.Commits[0].Parents);
        Assert.Equal("side.txt", Assert.Single(history.Commits[0].Files).Path);
        Assert.Equal(4, history.Commits.Count);
        Assert.Equal("side.txt", Assert.Single(history.Commits.Single(c => c.Sha == side).Files).Path);
    }

    [Fact]
    public async Task Paths_with_every_kind_of_character_survive()
    {
        string[] paths = [" lead and trail ", "-dash.txt", ":100644 x", "@", "dir/tab\there.txt", "new\nline.txt", "quote\"'.txt", "\u00fc\u4e2d\U0001F600.txt", "\r"  + "return.txt"];
        var f1 = _repo.Commit("paths", tree => { foreach (var path in paths) _repo.Put(tree, path, path); }, _repo.First);
        _repo.CheckOut("feature", f1);

        var fromLog = Assert.Single((await ReadAsync()).Commits).Files.Select(f => f.Path);
        var fromCompare = (await _repo.Reader().CompareAsync(_repo.Path, _repo.First, f1, 0, CancellationToken.None)).Files.Select(f => f.Path);

        Assert.Equal(paths.Order(StringComparer.Ordinal), fromLog.Order(StringComparer.Ordinal));
        Assert.Equal(paths.Order(StringComparer.Ordinal), fromCompare.Order(StringComparer.Ordinal));
        foreach (var path in paths)
        {
            var bytes = await _repo.Reader().GetFileBytesAsync(_repo.Path, f1, path, 1000, CancellationToken.None);
            Assert.Equal(path, Encoding.UTF8.GetString(bytes));
        }
    }

    [Fact]
    public async Task The_settings_of_the_user_do_not_change_the_answer()
    {
        var f1 = _repo.Commit("f1 \u00fc", _repo.First);
        var root = _repo.Commit("root");
        var merge = _repo.Merge(f1, root);
        _repo.CheckOut("feature", merge);
        var expected = JsonSerializer.Serialize(await ReadAsync());

        foreach (var (key, value) in new[]
                 {
                     ("log.showRoot", "false"), ("log.showSignature", "true"), ("i18n.logOutputEncoding", "ISO-8859-1"), ("diff.renames", "false"),
                     ("log.diffMerges", "off"), ("color.ui", "always"), ("log.decorate", "full"), ("log.date", "relative"), ("format.pretty", "raw"),
                     ("diff.noprefix", "true"), ("core.quotePath", "true"),
                 })
            _repo.Git("config", key, value);

        Assert.Equal(expected, JsonSerializer.Serialize(await ReadAsync()));
    }

    [Fact]
    public async Task A_commit_with_an_unreadable_author_date_is_listed_without_one()
    {
        var broken = BrokenCommit("-5 +0000", "1700000000 +5130");
        _repo.CheckOut("feature", HistoryRepository.GitIn(_repo.Path,
            $"tree {TreeOf(broken)}\nparent {broken}\nauthor A <a@x> 1700000060 +0000\ncommitter A <a@x> 1700000060 +0000\n\ntip\n",
            ["hash-object", "-t", "commit", "-w", "--stdin"]).Trim());

        var commit = (await ReadAsync()).Commits[1];

        Assert.Equal(broken, commit.Sha);
        Assert.Null(commit.AuthoredAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), commit.CommittedAt);
    }

    [Fact]
    public async Task A_checked_out_commit_libgit2_cannot_parse_is_an_error_with_a_reason()
    {
        _repo.CheckOut("feature", BrokenCommit("1700000000 +0000", "notadate +0000"));

        var error = await Assert.ThrowsAsync<GitRevisionReadException>(() => ReadAsync());

        Assert.Contains("could not be read", error.Message);
        Assert.False(error.IsUnavailable);
    }

    private string TreeOf(string sha) => _repo.Git("rev-parse", sha + "^{tree}").Trim();

    private string BrokenCommit(string authored, string committed) => HistoryRepository.GitIn(_repo.Path,
        $"tree {TreeOf(_repo.First)}\nparent {_repo.First}\nauthor A <a@x> {authored}\ncommitter A <a@x> {committed}\n\nodd\n",
        ["hash-object", "-t", "commit", "-w", "--stdin", "--literally"]).Trim();

    [Fact]
    public async Task Pages_describe_one_range_and_run_git_once()
    {
        var expected = new List<string>();
        var tip = _repo.First;
        for (var i = 0; i < 6; i++)
        {
            tip = _repo.Commit("c" + i, tree => { for (var f = 0; f < 5; f++) _repo.Put(tree, $"c{i}/f{f}.txt", $"{i}{f}"); }, tip);
            expected.InsertRange(0, Enumerable.Range(0, 5).Select(f => $"c{i}/f{f}.txt"));
        }

        _repo.CheckOut("feature", tip);
        var reader = _repo.Reader(pageBudget: 1000);
        _repo.Processes.Clear();

        var first = await ReadAsync(reader);
        // The branch moves on between two pages: the pages still name the range of the first one.
        _repo.Branch("feature", _repo.Commit("later", tip));
        var pages = new List<GitBranchHistory> { first };
        while (pages[^1].Next is { } next)
            pages.Add(await ReadAsync(reader, new() { Continuation = next }));

        Assert.True(pages.Count > 6);
        Assert.Equal(1, _repo.Processes.Count);
        Assert.Equal(expected, pages.SelectMany(p => p.Commits).SelectMany(c => c.Files).Select(f => f.Path));
        Assert.All(pages, p => Assert.Equal(first.RangeKey, p.RangeKey));
        // A commit goes on over pages until a part says it is the last.
        var parts = pages.SelectMany(p => p.Commits).ToList();
        Assert.Equal(6, parts.Count(c => !c.FilesContinue));
        Assert.Contains(parts, c => c.FilesContinue);
        Assert.Equal(6, parts.Select(c => c.Sha).Distinct().Count());
    }

    [Fact]
    public async Task A_page_whose_result_is_no_longer_kept_is_read_again()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var f2 = _repo.Commit("f2", f1);
        _repo.CheckOut("feature", f2);
        var time = new TimerOnlyClock();
        var reader = _repo.Reader(pageBudget: 1, time: time);
        var first = await ReadAsync(reader);
        _repo.Processes.Clear();

        time.FireAll();
        var second = await ReadAsync(reader, new() { Continuation = first.Next });

        Assert.Equal(f2, Assert.Single(first.Commits).Sha);
        Assert.Equal(f1, Assert.Single(second.Commits).Sha);
        Assert.Null(second.Next);
        Assert.Equal(1, _repo.Processes.Count);
    }

    [Fact]
    public async Task A_page_whose_key_is_not_the_one_of_its_commits_is_refused()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.CheckOut("feature", _repo.Commit("f2", f1));
        var reader = _repo.Reader(pageBudget: 1);
        var next = (await ReadAsync(reader)).Next!;

        await Assert.ThrowsAsync<GitRevisionReadException>(() => ReadAsync(reader, new() { Continuation = next with { HeadSha = f1 } }));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => ReadAsync(reader, new() { Continuation = next with { HeadSha = "HEAD" } }));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => ReadAsync(reader, new() { Continuation = next with { ExcludedShas = ["--all"] } }));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => ReadAsync(reader, new() { Continuation = next with { ExcludedShas = null! } }));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => ReadAsync(reader, new() { Continuation = next with { ExcludedShas = [null!] } }));
    }

    [Fact]
    public async Task A_page_that_starts_outside_of_the_result_is_refused()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.CheckOut("feature", _repo.Commit("f2", f1));
        var reader = _repo.Reader(pageBudget: 1);
        var next = (await ReadAsync(reader)).Next!;
        Assert.Equal((1, 0), (next.SkipCommits, next.SkipFiles));

        async Task Refused(Func<Task> read) =>
            Assert.Equal("The page starts outside of the result.", (await Assert.ThrowsAsync<GitRevisionReadException>(read)).Message);

        foreach (var page in new[] { next with { SkipCommits = -1 }, next with { SkipCommits = 2 }, next with { SkipFiles = -1 }, next with { SkipFiles = 1 } })
            await Refused(() => ReadAsync(reader, new() { Continuation = page }));
        foreach (var offset in new[] { -1, 1, int.MaxValue })
        {
            await Refused(() => reader.CompareAsync(_repo.Path, _repo.First, f1, offset, CancellationToken.None));
            await Refused(() => reader.GetTreeAsync(_repo.Path, _repo.First, null, offset, CancellationToken.None));
        }

        // Two equal trees differ in nothing, and the first page of nothing is no error.
        Assert.Empty((await reader.CompareAsync(_repo.Path, f1, f1, 0, CancellationToken.None)).Files);
    }

    [Fact]
    public async Task A_kept_page_is_served_only_for_the_repository_it_was_read_from()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        _repo.CheckOut("feature", _repo.Commit("f2", f1));
        HistoryRepository.GitIn(_repo.Root, "clone", "-q", _repo.OriginPath, "without-the-branch");
        var reader = _repo.Reader(pageBudget: 1);
        var next = (await ReadAsync(reader)).Next;

        await Assert.ThrowsAsync<GitRevisionReadException>(() =>
            reader.GetBranchHistoryAsync(Path.Combine(_repo.Root, "without-the-branch"), new() { Continuation = next }, CancellationToken.None));

        Assert.Equal(f1, Assert.Single((await ReadAsync(reader, new() { Continuation = next })).Commits).Sha);
    }

    [Fact]
    public async Task A_partial_clone_is_not_completed_from_its_remote()
    {
        var a = _repo.Commit("add", tree => _repo.Put(tree, "big.txt", LongText), _repo.First);
        var b = _repo.Commit("move", tree => { tree.Remove("big.txt"); _repo.Put(tree, "moved.txt", LongText + "x\n"); }, a);
        _repo.CheckOut("feature", b);
        _repo.Git("push", "-q", "origin", "feature");
        HistoryRepository.GitIn(_repo.OriginPath, "config", "uploadpack.allowFilter", "true");
        HistoryRepository.GitIn(_repo.Root, "clone", "-q", "--filter=blob:none", "--no-checkout", "--branch", "feature", new Uri(_repo.OriginPath).AbsoluteUri, "partial");
        var clone = Path.Combine(_repo.Root, "partial");
        string Missing() => HistoryRepository.GitIn(clone, "rev-list", "--objects", "--missing=print", "--all");
        var before = Missing();
        Assert.Contains("?", before);

        var history = await Assert.ThrowsAsync<GitRevisionReadException>(() => _repo.Reader().GetBranchHistoryAsync(clone, new() { ParentBranch = "main" }, CancellationToken.None));
        var comparison = await Assert.ThrowsAsync<GitRevisionReadException>(() => _repo.Reader().CompareAsync(clone, a, b, 0, CancellationToken.None));

        Assert.Equal(before, Missing());
        Assert.All([history, comparison], e => Assert.Equal("This is a partial clone, and a file Git needs to find renames is not on this computer.", e.Message));
    }

    [Fact]
    public void Results_are_kept_only_up_to_a_total_size()
    {
        const long half = RecentResults<string>.MaxTotalBytes / 2;
        var results = new RecentResults<string>(new TimerOnlyClock());

        results.Add("a", "a", half);
        results.Add("b", "b", half);
        Assert.Equal(2, results.Count);
        results.Add("c", "c", 1);
        Assert.False(results.TryGet("a", out _));
        Assert.Equal(2, results.Count);

        // One that is too large pushes out nothing else, and does not leave its earlier version behind.
        results.Add("c", "c", 2 * half + 1);
        Assert.False(results.TryGet("c", out _));
        Assert.True(results.TryGet("b", out _));
    }

    [Fact]
    public void Only_a_few_results_are_kept_and_not_for_long()
    {
        var time = new TimerOnlyClock();
        var results = new RecentResults<string>(time);
        for (var i = 0; i < 6; i++)
            results.Add("k" + i, "v" + i, 1);

        Assert.Equal(4, results.Count);
        Assert.False(results.TryGet("k1", out _));
        Assert.True(results.TryGet("k5", out var value));
        Assert.Equal("v5", value);

        time.FireAll();
        Assert.Equal(0, results.Count);
        Assert.All(time.Due, due => Assert.Equal(TimeSpan.FromMinutes(2), due));
    }

    [Fact]
    public async Task Git_that_is_too_old_makes_the_repository_unavailable_with_the_version_it_needs()
    {
        _repo.CheckOut("feature", _repo.Commit("f1", _repo.First));
        var runner = Runner(new CommandLineResult(128, "", "fatal: unknown value for --diff-merges: first-parent\n"));

        var history = await new GitRevisionReader(runner, new BranchRangeResolver(_repo.Access), _repo.Access)
            .GetBranchHistoryAsync(_repo.Path, new() { ParentBranch = "main" }, CancellationToken.None);

        Assert.Equal((GitHistoryCoverage.Unavailable, "Branch Activity needs Git 2.31 or newer.", ""), (history.Coverage, history.Reason, history.RangeKey));
        Assert.Empty(history.Commits);
    }

    [Fact]
    public async Task A_git_that_fails_is_an_error_and_not_an_empty_history()
    {
        _repo.CheckOut("feature", _repo.Commit("f1", _repo.First));
        var runner = Runner(new CommandLineResult(-1, "", "Operation timed out after 120s."));

        var error = await Assert.ThrowsAsync<GitRevisionReadException>(() => new GitRevisionReader(runner, new BranchRangeResolver(_repo.Access), _repo.Access)
            .GetBranchHistoryAsync(_repo.Path, new() { ParentBranch = "main" }, CancellationToken.None));

        Assert.Contains("timed out", error.Message);
        Assert.False(error.IsUnavailable);
    }

    [Fact]
    public async Task Subjects_and_paths_of_a_history_are_not_written_to_the_log()
    {
        var f1 = _repo.Commit("secret-subject", tree => _repo.Put(tree, "secret-path.txt", "x"), _repo.First);
        _repo.CheckOut("feature", f1);
        var log = new CapturingLogger<CommandLineService>();
        var runner = new GitProcessRunner(new CommandLineService(log, Options.Create(new ProcessExecutionOptions())), Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        var reader = new GitRevisionReader(runner, new BranchRangeResolver(_repo.Access), _repo.Access);

        Assert.Single((await ReadAsync(reader)).Commits);
        Assert.Single((await reader.CompareAsync(_repo.Path, _repo.First, f1, 0, CancellationToken.None)).Files);

        Assert.NotEmpty(log.Entries);
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("secret", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- comparison

    [Fact]
    public async Task Two_commits_and_a_root_commit_are_compared_as_trees()
    {
        var a = _repo.Commit("a", tree => _repo.Put(tree, "README.md", "changed\n"), _repo.First);
        var b = _repo.Commit("b", tree => { _repo.Put(tree, "README.md", "x\n"); _repo.Put(tree, "b.txt", "b"); }, a);
        var reader = _repo.Reader();

        var cumulative = await reader.CompareAsync(_repo.Path, _repo.First, b, 0, CancellationToken.None);
        var root = await reader.CompareAsync(_repo.Path, null, _repo.First, 0, CancellationToken.None);

        // README.md was changed and changed back: it is no difference between the two trees.
        Assert.Equal([(GitChangeKind.Added, "b.txt")], cumulative.Files.Select(f => (f.Kind, f.Path)));
        Assert.Equal([(GitChangeKind.Added, "README.md")], root.Files.Select(f => (f.Kind, f.Path)));
        Assert.Null(root.NextOffset);
    }

    [Fact]
    public async Task A_merge_compared_with_its_first_parent_shows_what_it_brought_in()
    {
        var f1 = _repo.Commit("f1", _repo.First);
        var merge = _repo.Merge(f1, _repo.Commit("side", _repo.First));

        var files = (await _repo.Reader().CompareAsync(_repo.Path, f1, merge, 0, CancellationToken.None)).Files;

        Assert.Equal([(GitChangeKind.Added, "side.txt")], files.Select(f => (f.Kind, f.Path)));
    }

    [Fact]
    public async Task A_change_of_the_file_mode_alone_is_a_change_with_the_same_content()
    {
        var a = _repo.Commit("run", tree => _repo.Put(tree, "run.sh", "x"), _repo.First);
        var b = _repo.Commit("mode", tree => _repo.Put(tree, "run.sh", "x", Mode.ExecutableFile), a);
        _repo.CheckOut("feature", b);

        var compared = Assert.Single((await _repo.Reader().CompareAsync(_repo.Path, a, b, 0, CancellationToken.None)).Files);
        var listed = Assert.Single((await ReadAsync()).Commits[0].Files);
        var diff = (await DiffAsync(_repo, a, b, "run.sh")).Document;

        foreach (var file in new[] { compared, listed })
        {
            Assert.Equal((GitChangeKind.Modified, "run.sh", "100644", "100755"), (file.Kind, file.Path, file.OldMode, file.NewMode));
            Assert.Equal(file.OldBlob, file.NewBlob);
        }

        Assert.Equal((GitDiffContentState.Normal, "x", "x"), (diff.State, diff.OriginalContent, diff.ModifiedContent));
    }

    [Fact]
    public async Task A_comparison_comes_in_pages_from_one_git_process()
    {
        var a = _repo.Commit("a", tree => { for (var i = 0; i < 10; i++) _repo.Put(tree, $"f{i}.txt", $"{i}"); }, _repo.First);
        var reader = _repo.Reader(pageBudget: 700);
        _repo.Processes.Clear();

        var paths = new List<string>();
        int? offset = 0;
        var pages = 0;
        while (offset is { } at)
        {
            var page = await reader.CompareAsync(_repo.Path, _repo.First, a, at, CancellationToken.None);
            paths.AddRange(page.Files.Select(f => f.Path));
            offset = page.NextOffset;
            pages++;
        }

        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"f{i}.txt"), paths);
        Assert.True(pages > 2);
        Assert.Equal(1, _repo.Processes.Count);
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("main")]
    [InlineData("abc1234")]
    [InlineData("--output=x")]
    [InlineData("")]
    public async Task Only_a_full_commit_id_is_accepted(string revision)
    {
        var reader = _repo.Reader();
        _repo.Processes.Clear();

        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.CompareAsync(_repo.Path, null, revision, 0, CancellationToken.None));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.CompareAsync(_repo.Path, revision, _repo.First, 0, CancellationToken.None));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetFileDiffAsync(_repo.Path, null, revision, "README.md", null, CancellationToken.None));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetTreeAsync(_repo.Path, revision, null, 0, CancellationToken.None));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetFileBytesAsync(_repo.Path, revision, "README.md", 10, CancellationToken.None));
        Assert.Equal(0, _repo.Processes.Count);
    }

    [Fact]
    public async Task An_id_that_is_no_commit_of_the_repository_is_said_to_be_missing()
    {
        var blob = _repo.Git("rev-parse", _repo.First + ":README.md").Trim();
        foreach (var id in new[] { new string('a', 40), blob })
        {
            var error = await Assert.ThrowsAsync<GitRevisionReadException>(() => _repo.Reader().CompareAsync(_repo.Path, _repo.First, id, 0, CancellationToken.None));
            // Only an id Git does not know is a commit that is gone. The id of a file never was one.
            Assert.Equal(($"Commit {id[..7]} is not in this repository.", id == blob ? null : GitRevisionErrorCodes.CommitMissing), (error.Message, error.ErrorCode));
        }
    }

    // ---------------------------------------------------------------- file diff

    [Fact]
    public async Task A_file_diff_has_both_sides_of_the_commits_and_not_of_the_disk()
    {
        var a = _repo.Commit("a", tree => _repo.Put(tree, "docs/old.md", "one\r\ntwo\n"), _repo.First);
        var b = _repo.Commit("b", tree => { tree.Remove("docs/old.md"); _repo.Put(tree, "docs/new.md", "one\r\ntwo\nthree\n"); }, a);
        Directory.CreateDirectory(Path.Combine(_repo.Path, "docs"));
        File.WriteAllText(Path.Combine(_repo.Path, "docs", "new.md"), "on disk");
        _repo.Processes.Clear();

        var renamed = await DiffAsync(_repo, a, b, "docs/new.md", "docs/old.md");
        var added = await DiffAsync(_repo, a, b, "docs/new.md");
        var deleted = await DiffAsync(_repo, a, b, "docs/old.md");
        var root = await DiffAsync(_repo, null, _repo.First, "README.md");

        Assert.Equal(("one\r\ntwo\n", "one\r\ntwo\nthree\n"), (renamed.Document.OriginalContent, renamed.Document.ModifiedContent));
        Assert.Equal((GitDiffContentState.Normal, GitDiffComparison.Revision, "docs/old.md"), (renamed.Document.State, renamed.Document.Comparison, renamed.Document.OriginalPath));
        Assert.Equal((9L, 15L), (renamed.Document.OriginalSizeBytes, renamed.Document.ModifiedSizeBytes));
        Assert.Equal((GitDiffContentState.NewFile, ""), (added.Document.State, added.Document.OriginalContent));
        Assert.Equal((GitDiffContentState.DeletedFile, ""), (deleted.Document.State, deleted.Document.ModifiedContent));
        Assert.Equal((GitDiffContentState.NewFile, "x\n"), (root.Document.State, root.Document.ModifiedContent));
        Assert.All([renamed, added, deleted, root], d => Assert.Null(d.Note));
        Assert.Equal(0, _repo.Processes.Count);
    }

    [Fact]
    public async Task Bytes_decide_between_text_binary_and_an_unsupported_encoding()
    {
        var utf16 = new UnicodeEncoding(false, true);
        byte[] WithMark(Encoding encoding, string text) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
        var a = _repo.Commit("a", tree =>
        {
            _repo.Put(tree, "binary.bin", [1, 2, 0, 3]);
            _repo.Put(tree, "late.bin", [.. Encoding.ASCII.GetBytes(new string('x', 9000)), 0]);
            _repo.Put(tree, "le.txt", WithMark(utf16, "gr\u00fcn\n"));
            _repo.Put(tree, "be.txt", WithMark(new UnicodeEncoding(true, true), "gr\u00fcn\n"));
            _repo.Put(tree, "utf32.txt", WithMark(new UTF32Encoding(false, true), "gr\u00fcn\n"));
            _repo.Put(tree, "mark.txt", WithMark(new UTF8Encoding(true), "gr\u00fcn\n"));
            _repo.Put(tree, "latin1.txt", Encoding.Latin1.GetBytes("gr\u00fcn\n"));
            _repo.Put(tree, "big.txt", new byte[5 * 1024 * 1024 + 1].Select(_ => (byte)'x').ToArray());
            _repo.Put(tree, "angles.txt", new byte[2 * 1024 * 1024].Select(_ => (byte)'<').ToArray());
        }, _repo.First);
        var b = _repo.Commit("b", tree => _repo.Put(tree, "mark.txt", "gr\u00fcn\n"), a);

        async Task<GitDiffDocument> Of(string path) => (await DiffAsync(_repo, _repo.First, a, path)).Document;

        foreach (var path in new[] { "le.txt", "be.txt", "utf32.txt", "mark.txt" })
            Assert.Equal((GitDiffContentState.NewFile, "gr\u00fcn\n"), ((await Of(path)).State, (await Of(path)).ModifiedContent));
        foreach (var (path, state) in new[]
                 {
                     ("binary.bin", GitDiffContentState.Binary), ("late.bin", GitDiffContentState.Binary), ("latin1.txt", GitDiffContentState.UnsupportedEncoding),
                     // The second one is small as a file and too large for a message of the hub.
                     ("big.txt", GitDiffContentState.TooLarge), ("angles.txt", GitDiffContentState.TooLarge),
                 })
        {
            var document = await Of(path);
            Assert.Equal((path, state), (path, document.State));
            Assert.Null(document.ModifiedContent);
            Assert.NotNull(document.ModifiedSizeBytes);
        }

        Assert.Contains("encoding or byte order mark", (await DiffAsync(_repo, a, b, "mark.txt")).Note);
    }

    [Fact]
    public async Task Lfs_pointers_links_and_submodules_are_shown_as_what_the_commit_has()
    {
        const string pointer = "version https://git-lfs.github.com/spec/v1\noid sha256:0123\nsize 5\n";
        var a = _repo.Commit("a", tree =>
        {
            _repo.Put(tree, "image.png", pointer);
            _repo.Put(tree, "link", "../outside.txt", Mode.SymbolicLink);
            tree.AddGitLink("module", new ObjectId(new string('c', 40)));
        }, _repo.First);
        var b = _repo.Commit("b", tree => tree.AddGitLink("module", new ObjectId(new string('d', 40))), a);

        var lfs = await DiffAsync(_repo, _repo.First, a, "image.png");
        var link = await DiffAsync(_repo, _repo.First, a, "link");
        var module = await DiffAsync(_repo, a, b, "module");

        Assert.Equal(pointer, lfs.Document.ModifiedContent);
        Assert.Contains("Git LFS", lfs.Note);
        Assert.Equal("../outside.txt", link.Document.ModifiedContent);
        Assert.Contains("symbolic link", link.Note);
        Assert.Equal(($"Subproject commit {new string('c', 40)}\n", $"Subproject commit {new string('d', 40)}\n"),
            (module.Document.OriginalContent, module.Document.ModifiedContent));
        Assert.Contains("submodule", module.Note);
        var change = Assert.Single((await _repo.Reader().CompareAsync(_repo.Path, a, b, 0, CancellationToken.None)).Files);
        Assert.Equal(("160000", new string('d', 40)), (change.NewMode, change.NewBlob));

        // Neither is a file whose bytes a preview may ask for.
        foreach (var path in new[] { "link", "module" })
        {
            var error = await Assert.ThrowsAsync<GitRevisionReadException>(() => _repo.Reader().GetFileBytesAsync(_repo.Path, a, path, 1000, CancellationToken.None));
            Assert.StartsWith("Not a regular file", error.Message);
        }
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("/etc/passwd")]
    [InlineData("a\\..\\..\\b")]
    [InlineData("nul\0char")]
    [InlineData("")]
    public async Task A_path_that_leaves_the_repository_is_refused(string path)
    {
        var reader = _repo.Reader();

        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetFileDiffAsync(_repo.Path, null, _repo.First, path, null, CancellationToken.None));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetFileDiffAsync(_repo.Path, _repo.First, _repo.First, "README.md", path, CancellationToken.None));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetFileBytesAsync(_repo.Path, _repo.First, path, 10, CancellationToken.None));
        if (path.Length > 0)
            await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetTreeAsync(_repo.Path, _repo.First, path, 0, CancellationToken.None));
    }

    // ---------------------------------------------------------------- tree and bytes

    [Fact]
    public async Task A_folder_is_listed_with_the_kind_of_each_child_in_pages()
    {
        var a = _repo.Commit("a", tree =>
        {
            _repo.Put(tree, "dir/a.txt", "a");
            _repo.Put(tree, "dir/link", "a.txt", Mode.SymbolicLink);
            _repo.Put(tree, "dir/run.sh", "x", Mode.ExecutableFile);
            _repo.Put(tree, "dir/sub/deep.txt", "d");
            tree.AddGitLink("dir/zmodule", new ObjectId(new string('c', 40)));
        }, _repo.First);
        var reader = _repo.Reader(treePage: 3);

        var root = await reader.GetTreeAsync(_repo.Path, a, null, 0, CancellationToken.None);
        var first = await reader.GetTreeAsync(_repo.Path, a, "dir", 0, CancellationToken.None);
        var second = await reader.GetTreeAsync(_repo.Path, a, "dir", first.NextOffset!.Value, CancellationToken.None);

        Assert.Equal([("README.md", GitTreeEntryKind.File), ("dir", GitTreeEntryKind.Folder)], root.Entries.Select(e => (e.Name, e.Kind)));
        Assert.Equal([("a.txt", GitTreeEntryKind.File), ("link", GitTreeEntryKind.Symlink), ("run.sh", GitTreeEntryKind.File)], first.Entries.Select(e => (e.Name, e.Kind)));
        Assert.Equal([("sub", GitTreeEntryKind.Folder), ("zmodule", GitTreeEntryKind.Submodule)], second.Entries.Select(e => (e.Name, e.Kind)));
        Assert.Null(second.NextOffset);
        foreach (var path in new[] { "missing", "dir/a.txt", "DIR", "dir/zmodule" })
            await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetTreeAsync(_repo.Path, a, path, 0, CancellationToken.None));
    }

    [Fact]
    public async Task File_bytes_are_those_of_the_commit_and_never_those_on_disk()
    {
        byte[] image = [0x89, 0x50, 0, 0xFF, 0x0D, 0x0A, 0x0A];
        var a = _repo.Commit("a", tree => _repo.Put(tree, "img/a.png", image), _repo.First);
        Directory.CreateDirectory(Path.Combine(_repo.Path, "img"));
        File.WriteAllBytes(Path.Combine(_repo.Path, "img", "only-on-disk.png"), image);
        var reader = _repo.Reader();

        Assert.Equal(image, await reader.GetFileBytesAsync(_repo.Path, a, "img/a.png", image.Length, CancellationToken.None));
        var missing = await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetFileBytesAsync(_repo.Path, a, "img/only-on-disk.png", 1000, CancellationToken.None));
        Assert.Equal(($"The file is not in commit {a[..7]}: img/only-on-disk.png", GitRevisionErrorCodes.FileMissing), (missing.Message, missing.ErrorCode));
        var folder = await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetFileBytesAsync(_repo.Path, a, "img", 1000, CancellationToken.None));
        Assert.Equal(GitRevisionErrorCodes.FileMissing, folder.ErrorCode);
        var tooLarge = await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetFileBytesAsync(_repo.Path, a, "img/a.png", image.Length - 1, CancellationToken.None));
        Assert.Contains("too large", tooLarge.Message);
        Assert.Null(tooLarge.ErrorCode);
    }

    [Fact]
    public async Task A_commit_compared_with_itself_gives_the_file_as_it_has_it_or_says_that_it_is_not_there()
    {
        var a = _repo.Commit("a", tree => _repo.Put(tree, "a.txt", "a\n"u8.ToArray()), _repo.First);

        var diff = await DiffAsync(_repo, a, a, "a.txt");
        var missing = await Assert.ThrowsAsync<GitRevisionReadException>(() => DiffAsync(_repo, a, a, "b.txt"));
        var noCommit = await Assert.ThrowsAsync<GitRevisionReadException>(() => DiffAsync(_repo, a, new string('a', 40), "b.txt"));

        Assert.Equal((GitDiffContentState.Normal, "a\n", "a\n", null), (diff.Document.State, diff.Document.OriginalContent, diff.Document.ModifiedContent, diff.Note));
        Assert.Equal(GitRevisionErrorCodes.FileMissing, missing.ErrorCode);
        Assert.Equal(GitRevisionErrorCodes.CommitMissing, noCommit.ErrorCode);
    }

    [Fact]
    public async Task A_folder_that_is_being_removed_is_not_opened()
    {
        var access = new RepositoryAccess(NullLogger<RepositoryAccess>.Instance);
        var reader = new GitRevisionReader(_repo.Runner, new BranchRangeResolver(access), access);
        using (await access.AcquireExclusiveAsync([_repo.Path], CancellationToken.None))
        {
            await Assert.ThrowsAsync<PathUnderRemovalException>(() => reader.GetBranchHistoryAsync(_repo.Path, new(), CancellationToken.None));
            await Assert.ThrowsAsync<PathUnderRemovalException>(() => reader.GetTreeAsync(_repo.Path, _repo.First, null, 0, CancellationToken.None));
        }

        Assert.Single((await reader.GetTreeAsync(_repo.Path, _repo.First, null, 0, CancellationToken.None)).Entries);
    }

    [Fact]
    public async Task The_common_folder_of_a_linked_worktree_is_read_under_a_lease_of_its_own()
    {
        _repo.Branch("feature", _repo.Commit("f1", _repo.First));
        var worktree = Path.Combine(_repo.Root, "worktree");
        _repo.Git("worktree", "add", "-q", worktree, "feature");
        var reader = _repo.Reader();
        Task<GitBranchHistory> Read() => reader.GetBranchHistoryAsync(worktree, new() { ParentBranch = "main" }, CancellationToken.None);

        using (await _repo.Access.AcquireExclusiveAsync([_repo.Path], CancellationToken.None))
            await Assert.ThrowsAsync<PathUnderRemovalException>(Read);

        Assert.Single((await Read()).Commits);
    }

    [Fact]
    public async Task Every_read_gives_its_leases_back()
    {
        _repo.Branch("feature", _repo.Commit("f1", _repo.First));
        var worktree = Path.Combine(_repo.Root, "worktree");
        _repo.Git("worktree", "add", "-q", worktree, "feature");
        var reader = _repo.Reader();
        foreach (var read in Reads(reader, worktree, CancellationToken.None))
            await read();
        await Assert.ThrowsAsync<GitRevisionReadException>(() => reader.GetTreeAsync(worktree, new string('a', 40), null, 0, CancellationToken.None));

        // Without any time to wait, a lease that is still held is an error here.
        var now = new RepositoryAccessTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        using var claim = await _repo.Access.AcquireExclusiveAsync([_repo.Path, worktree], CancellationToken.None, now);
    }

    [Fact]
    public async Task A_cancelled_read_ends_as_cancelled_and_not_as_an_error_or_a_removal()
    {
        _repo.CheckOut("feature", _repo.Commit("f1", _repo.First));
        foreach (var read in Reads(_repo.Reader(), _repo.Path, new CancellationToken(canceled: true)))
        {
            var error = await Record.ExceptionAsync(read);
            Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.IsNotType<PathUnderRemovalException>(error);
        }
    }

    [Fact]
    public async Task The_container_gives_reader_and_resolver_the_access_of_the_worker()
    {
        await using var services = new ServiceCollection()
            .AddSingleton(_repo.Runner)
            .AddSingleton<IRepositoryAccess>(_repo.Access)
            .AddSingleton<BranchRangeResolver>()
            .AddSingleton<IGitRevisionReader, GitRevisionReader>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        using var claim = await _repo.Access.AcquireExclusiveAsync([_repo.Path], CancellationToken.None);

        Assert.Throws<PathUnderRemovalException>(() => services.GetRequiredService<BranchRangeResolver>().Resolve(_repo.Path, new(), CancellationToken.None));
        await Assert.ThrowsAsync<PathUnderRemovalException>(() => services.GetRequiredService<IGitRevisionReader>().GetTreeAsync(_repo.Path, _repo.First, null, 0, CancellationToken.None));
    }

    private IEnumerable<Func<Task>> Reads(GitRevisionReader reader, string path, CancellationToken cancellationToken) =>
    [
        () => reader.GetBranchHistoryAsync(path, new() { ParentBranch = "main" }, cancellationToken),
        () => reader.CompareAsync(path, null, _repo.First, 0, cancellationToken),
        () => reader.GetFileDiffAsync(path, null, _repo.First, "README.md", null, cancellationToken),
        () => reader.GetTreeAsync(path, _repo.First, null, 0, cancellationToken),
        () => reader.GetFileBytesAsync(path, _repo.First, "README.md", 1000, cancellationToken),
    ];

    private static GitProcessRunner Runner(CommandLineResult answer) =>
        new(new FixedCommandLine(answer), Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);

    private sealed class FixedCommandLine(CommandLineResult answer) : ICommandLineService
    {
        public Task<CommandLineResult> RunAsync(string fileName, string arguments, string? workingDirectory = null, string? stdin = null,
            CancellationToken cancellationToken = default, bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false,
            TimeSpan? timeout = null, TimeSpan? idleTimeout = null) => Task.FromResult(answer);

        public Task<CommandLineResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, byte[]? stdin = null,
            CancellationToken cancellationToken = default, bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false,
            TimeSpan? timeout = null, TimeSpan? idleTimeout = null) => Task.FromResult(answer);
    }

    /// <summary>Timers fire when the test says so.</summary>
    private sealed class TimerOnlyClock : TimeProvider
    {
        private readonly List<Entry> _timers = [];

        public List<TimeSpan> Due { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Entry(callback, state);
            _timers.Add(timer);
            Due.Add(dueTime);
            return timer;
        }

        public void FireAll()
        {
            foreach (var timer in _timers.ToList())
                timer.Fire();
        }

        private sealed class Entry(TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            public void Fire()
            {
                if (!_disposed)
                    callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
