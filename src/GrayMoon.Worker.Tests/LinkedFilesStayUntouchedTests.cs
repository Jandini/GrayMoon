using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// Git for Windows takes a junction for a plain folder: it deletes, overwrites and stages the files that it leads to. Whatever a
/// person discards, stages or commits here, the folder outside of the repository is the same afterwards, to the byte and the time.
/// On Linux Git takes a link for a link, and nothing is refused.
/// </summary>
public sealed class LinkedFilesStayUntouchedTests : IDisposable
{
    private const string Reason = "leaves the repository through a link";
    private static readonly DateTime Earlier = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Directory.CreateTempSubdirectory("gm-links-").FullName;
    private readonly string _outside;
    private readonly TempGitRepositoryFixture _repo;
    private readonly WorktreeTestServices _services = new();
    private readonly List<string> _links = [];

    public LinkedFilesStayUntouchedTests()
    {
        _outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        _repo = new TempGitRepositoryFixture(Path.Combine(_root, "ws", "repo"));
        _repo.WriteFile("a.txt", "a\n");
        _repo.WriteFile("src/s.txt", "s\n");
        _repo.WriteFile("lib/x.txt", "ours\n");
        _repo.WriteFile("lib/gone.txt", "ours too\n");
        CommitAll("base");
        WriteOutside("x.txt", "theirs\n");
        WriteOutside("sub/y.txt", "theirs too\n");
    }

    public void Dispose()
    {
        // Each one as a link: a recursive delete must not get to what it leads to.
        foreach (var link in _links.Where(IsLink))
        {
            if (OperatingSystem.IsWindows())
                Directory.Delete(link);
            else
                File.Delete(link);
        }

        _repo.Dispose();
        TestDirectory.Delete(_root);
    }

    private string InRepo(string name) => Path.Combine(_repo.RepositoryPath, name);

    private static bool IsLink(string path) =>
        new FileInfo(path).Attributes is var attributes && attributes != (FileAttributes)(-1) && attributes.HasFlag(FileAttributes.ReparsePoint);

    private void WriteOutside(string path, string content)
    {
        var file = Path.Combine(_outside, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        File.SetLastWriteTimeUtc(file, Earlier);
    }

    /// <summary>Every file and folder of the folder outside, with its content and its time.</summary>
    private string Outside() => string.Join("\n", Directory.EnumerateFileSystemEntries(_outside, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(e => Path.GetRelativePath(_outside, e) + (Directory.Exists(e) ? "/" : $" {Convert.ToHexString(File.ReadAllBytes(e))} {File.GetLastWriteTimeUtc(e).Ticks}")));

    private string Index() => _repo.RunGit("ls-files", "-s").Stdout + _repo.RunGit("rev-parse", "HEAD").Stdout;

    private void CommitAll(string message)
    {
        Assert.Equal(0, _repo.RunGit("add", "--all").ExitCode);
        Assert.Equal(0, _repo.RunGit("commit", "-q", "-m", message).ExitCode);
    }

    private async Task LinkAsync(string link, string target)
    {
        link = Path.GetFullPath(link);
        if (OperatingSystem.IsWindows())
            Assert.Equal(0, (await WorktreeTestServices.NewCommandLine().RunAsync("cmd", ["/c", "mklink", "/J", link, target])).ExitCode);
        else
            Directory.CreateSymbolicLink(link, target);
        _links.Add(link);
    }

    /// <summary><c>lib</c> of the last commit is a link now.</summary>
    private Task ReplaceFolderAsync()
    {
        Directory.Delete(InRepo("lib"), recursive: true);
        return LinkAsync(InRepo("lib"), _outside);
    }

    private GitCliRepositoryGitChangesService Changes() => new(
        _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: _services.Access);

    private GitService Git() => new(
        Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, _services.Runner, _services.Reader, new LibGit2SharpGitIgnoreService());

    private static GitStageOperationRequest All => new(GitChangeOperationScope.Repository, []);

    private static GitStageOperationRequest Paths(string[] paths) =>
        paths.Length == 0 ? All : new(GitChangeOperationScope.ExplicitPaths, paths);

    private static void AssertRefused(bool success, string? message, string path, string nothing)
    {
        Assert.False(success);
        Assert.Contains(path, message, StringComparison.Ordinal);
        Assert.Contains(Reason, message, StringComparison.Ordinal);
        Assert.Contains(nothing, message, StringComparison.Ordinal);
        Assert.Contains("Remove the link", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("lib/x.txt", "lib/x.txt")]
    [InlineData("lib/gone.txt", "lib/gone.txt")]
    [InlineData("lib/sub/y.txt", "lib/sub/y.txt")]
    [InlineData("lib/", "lib")]
    [InlineData("lib/", "a.txt", "lib")]
    [InlineData("lib/")]
    public async Task Discard_below_a_link_that_replaced_a_folder_is_refused_before_anything_changes(string named, params string[] paths)
    {
        await ReplaceFolderAsync();
        _repo.WriteFile("a.txt", "changed\n");
        _repo.WriteFile("new.txt", "new\n");
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Paths(paths), 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(result.Success, result.ErrorMessage, named, "Nothing was discarded.");
        Assert.True(IsLink(InRepo("lib")));
        Assert.Equal(("changed\n", "new\n"), (_repo.ReadFile("a.txt"), _repo.ReadFile("new.txt")));
    }

    [Theory]
    [InlineData("src/link", "src/link/x.txt")]
    [InlineData("src/link", "src")]
    [InlineData("deep/er/link", "deep/er/link/sub/y.txt")]
    [InlineData("deep/er/link", "deep")]
    public async Task Discard_of_a_file_or_folder_below_an_untracked_link_is_refused(string link, params string[] paths)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(InRepo(link))!);
        await LinkAsync(InRepo(link), _outside);
        _repo.WriteFile("src/s.txt", "changed\n");
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Paths(paths), 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(result.Success, result.ErrorMessage, link + "/", "Nothing was discarded.");
        Assert.True(IsLink(InRepo(link)));
        Assert.Equal("changed\n", _repo.ReadFile("src/s.txt"));
    }

    /// <summary>
    /// Git clean removes such a link by itself, but not when it would leave something in the folder, as an ignored file. Then it goes
    /// into the folder and deletes the rest one by one.
    /// </summary>
    [Theory]
    [InlineData("nothing special")]
    [InlineData("ignored file")]
    [InlineData("repository")]
    public async Task Discard_of_everything_removes_an_untracked_link_and_leaves_what_it_leads_to(string inside)
    {
        _repo.WriteFile(".gitignore", "*.log\n");
        CommitAll("ignore");
        if (inside == "ignored file")
            WriteOutside("keep.log", "log\n");
        if (inside == "repository")
            GitScenarios.CommittedRepository(Directory.CreateDirectory(Path.Combine(_outside, "inner")).FullName);
        await LinkAsync(InRepo("one"), _outside);
        await LinkAsync(InRepo("src/two"), _outside);
        Directory.CreateDirectory(InRepo("deep/er"));
        await LinkAsync(InRepo("deep/er/three"), _outside);
        _repo.WriteFile("deep/new.txt", "new\n");
        _repo.WriteFile("a.txt", "changed\n");
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.Snapshot!.Changes);
        Assert.DoesNotContain(_links, IsLink);
        Assert.False(Directory.Exists(InRepo("deep")));
        Assert.Equal("a\n", _repo.ReadFile("a.txt"));
    }

    /// <summary>The files outside equal those of the last commit, so Git lists only the one it does not know.</summary>
    [Fact]
    public async Task Discard_of_everything_does_not_take_a_link_for_untracked_that_stands_for_a_committed_folder()
    {
        WriteOutside("x.txt", "ours\n");
        WriteOutside("gone.txt", "ours too\n");
        await ReplaceFolderAsync();
        var before = Outside();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, All, 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        if (OperatingSystem.IsWindows())
            AssertRefused(result.Success, result.ErrorMessage, "lib/", "Nothing was discarded.");
    }

    [Theory]
    [InlineData(true, "lib/x.txt")]
    [InlineData(true, "a.txt", "lib/x.txt")]
    [InlineData(true, "lib")]
    [InlineData(true)]
    [InlineData(false, "src/link/x.txt")]
    [InlineData(false, "src")]
    [InlineData(false)]
    public async Task Stage_through_a_link_that_leaves_is_refused_before_anything_is_staged(bool replaced, params string[] paths)
    {
        await (replaced ? ReplaceFolderAsync() : LinkAsync(InRepo("src/link"), _outside));
        _repo.WriteFile("a.txt", "changed\n");
        var (before, index) = (Outside(), Index());

        var result = await Changes().StageAsync(_repo.RepositoryPath, Paths(paths), 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        AssertNoneOfOutsideIsInTheIndex();
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(result.Success, result.ErrorMessage, replaced ? "lib/" : "src/link/", "Nothing was staged.");
        Assert.Contains(".gitignore", result.ErrorMessage);
        Assert.Equal(index, Index());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_commit_that_stages_everything_is_refused_and_one_of_the_staged_files_is_not(bool replaced)
    {
        await (replaced ? ReplaceFolderAsync() : LinkAsync(InRepo("src/link"), _outside));
        _repo.WriteFile("a.txt", "changed\n");
        var (before, index) = (Outside(), Index());

        var all = await Changes().CommitAsync(_repo.RepositoryPath, new GitCommitOperationRequest("all", StageAllFirst: true), 1, CancellationToken.None);

        Assert.Equal(before, Outside());
        AssertNoneOfOutsideIsInTheIndex();
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(all.Success, all.ErrorMessage, replaced ? "lib/" : "src/link/", "Nothing was staged.");
        Assert.Equal(index, Index());

        _repo.RunGit("add", "a.txt");
        var staged = await Changes().CommitAsync(_repo.RepositoryPath, new GitCommitOperationRequest("staged", StageAllFirst: false), 2, CancellationToken.None);
        Assert.True(staged.Success, staged.ErrorMessage);
        AssertNoneOfOutsideIsInTheIndex();
    }

    /// <summary>The commit of updated dependencies and version files.</summary>
    [Theory]
    [InlineData("lib/x.txt")]
    [InlineData("a.txt", "lib")]
    public async Task A_commit_of_named_files_is_refused_through_a_link_that_leaves(params string[] paths)
    {
        await ReplaceFolderAsync();
        _repo.WriteFile("a.txt", "changed\n");
        var (before, index) = (Outside(), Index());

        var (success, committed, message) = await Git().StageAndCommitAsync(_repo.RepositoryPath, paths, "named", CancellationToken.None);

        Assert.Equal(before, Outside());
        AssertNoneOfOutsideIsInTheIndex();
        if (!OperatingSystem.IsWindows())
            return;
        AssertRefused(success, message, "lib/", "Nothing was staged.");
        Assert.False(committed);
        Assert.Equal(index, Index());
    }

    [Fact]
    public async Task What_is_not_below_the_link_is_staged_committed_and_discarded_as_before()
    {
        await LinkAsync(InRepo("src/link"), _outside);
        _repo.WriteFile("a.txt", "changed\n");
        _repo.WriteFile("lib/x.txt", "changed\n");
        _repo.WriteFile("lib/new.txt", "new\n");
        var before = Outside();

        var staged = await Changes().StageAsync(_repo.RepositoryPath, Paths(["a.txt"]), 1, CancellationToken.None);
        var folder = await Changes().StageAsync(_repo.RepositoryPath, new(GitChangeOperationScope.Folder, ["lib"]), 2, CancellationToken.None);
        _repo.WriteFile("src/s.txt", "changed\n");
        var discarded = await Changes().DiscardAsync(_repo.RepositoryPath, Paths(["src/s.txt"]), 3, CancellationToken.None);
        var (success, committed, message) = await Git().StageAndCommitAsync(_repo.RepositoryPath, ["a.txt"], "named", CancellationToken.None);

        Assert.Equal((null, null, null, null), (staged.ErrorMessage, folder.ErrorMessage, discarded.ErrorMessage, message));
        Assert.Equal((true, true), (success, committed));
        Assert.Equal(["a.txt", "lib/new.txt", "lib/x.txt"], _repo.RunGit("diff", "--name-only", "HEAD~1", "HEAD").Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(("s\n", before), (_repo.ReadFile("src/s.txt"), Outside()));
    }

    /// <summary>A link inside the repository, and a Workspace that is itself reached through one.</summary>
    [Fact]
    public async Task Links_that_do_not_leave_the_repository_change_nothing()
    {
        await LinkAsync(Path.Combine(_root, "alias"), Path.Combine(_root, "ws"));
        await LinkAsync(InRepo("in"), InRepo("src"));
        var path = Path.Combine(_root, "alias", "repo");
        _repo.WriteFile("src/new.txt", "new\n");

        var staged = await Changes().StageAsync(path, All, 1, CancellationToken.None);
        Assert.True(staged.Success, staged.ErrorMessage);
        Assert.Contains("src/new.txt", _repo.RunGit("diff", "--cached", "--name-only").Stdout);
        _repo.RunGit("reset", "-q");
        var discarded = await Changes().DiscardAsync(path, All, 2, CancellationToken.None);

        Assert.True(discarded.Success, discarded.ErrorMessage);
        Assert.Equal((false, "s\n"), (File.Exists(InRepo("src/new.txt")), _repo.ReadFile("src/s.txt")));
    }

    /// <summary>Git leaves the junction where it is, and what GrayMoon deletes after it is the link.</summary>
    [Theory]
    [InlineData("src/link")]
    [InlineData("lib")]
    [InlineData("packages")]
    public async Task The_removal_of_a_worktree_removes_the_link_only(string link)
    {
        _repo.WriteFile(".gitignore", "packages\n");
        CommitAll("ignore");
        var head = _repo.RunGit("rev-parse", "HEAD").Stdout.Trim();
        var storage = Path.Combine(_root, "features");
        var worktree = Path.Combine(storage, "next", "repo");
        var created = await new CreateGitWorktreeCommand(Git(), _services.Worktrees).ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = _repo.RepositoryPath, WorktreePath = worktree, BranchName = "next", BaseCommitSha = head,
        });
        Assert.True(created.Success, created.ErrorMessage);
        if (link == "lib")
            Directory.Delete(Path.Combine(worktree, link), recursive: true);
        await LinkAsync(Path.Combine(worktree, link), _outside);
        var before = Outside();

        var review = await new InspectWorktreeCommand(_services.Worktrees).ExecuteAsync(new InspectWorktreeRequest
        {
            MainRepositoryPath = _repo.RepositoryPath, WorktreePath = worktree, IncludeWorkingTreeFingerprint = true,
        });
        var removed = await new RemoveGitWorktreeCommand(_services.Worktrees).ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = _repo.RepositoryPath, WorktreePath = worktree, Force = true, ExpectedHeadSha = head,
            ExpectedWorkingTreeFingerprint = review.WorkingTreeFingerprint, FeatureRootPath = Path.GetDirectoryName(worktree), FeatureStorageRoot = storage,
        });

        Assert.Equal(before, Outside());
        Assert.True(removed.Success, removed.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    private void AssertNoneOfOutsideIsInTheIndex()
    {
        var index = _repo.RunGit("ls-files", "-s").Stdout;
        foreach (var file in new[] { "x.txt", "sub/y.txt" })
            Assert.DoesNotContain(_repo.RunGit("hash-object", Path.Combine(_outside, file)).Stdout.Trim(), index);
    }
}
