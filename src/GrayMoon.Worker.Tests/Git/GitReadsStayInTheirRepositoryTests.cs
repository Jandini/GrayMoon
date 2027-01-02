using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Models;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Git;

/// <summary>
/// A repository of a Workspace lies inside the Workspace repository. When its <c>.git</c> is gone, because it is being
/// removed or by hand, git would search upwards and answer for the repository above.
/// </summary>
public sealed class GitReadsStayInTheirRepositoryTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("reads-stay");
    private readonly WorktreeTestServices _services = new();
    private readonly GitCliRepositoryGitChangesService _status;

    public GitReadsStayInTheirRepositoryTests() => _status = new GitCliRepositoryGitChangesService(
        _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: _services.Access);

    public void Dispose() => TestDirectory.Delete(_root);

    public enum Layout
    {
        Plain,

        /// <summary>The folder <c>.git</c> is there, but its deletion has begun.</summary>
        HalfDeleted,

        /// <summary>Workspace and repository are worktrees, as in a Feature.</summary>
        Feature,

        /// <summary>The repository is opened through a link that lies somewhere else.</summary>
        Link,

        /// <summary>The folder above it is a link.</summary>
        LinkAbove,
    }

    public static TheoryData<Layout> Layouts => [.. Enum.GetValues<Layout>()];

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task A_status_without_a_repository_fails_and_is_not_kept(Layout layout)
    {
        var path = await RepositoryAsync(layout);
        var cache = new GitChangesSnapshotCache();
        using var coordinator = new GitStatusRefreshCoordinator(
            _status, cache, Options.Create(new GitChangesOptions()), NullLogger<GitStatusRefreshCoordinator>.Instance);
        var published = 0;
        coordinator.SnapshotReady += (_, _) => published++;
        Assert.True((await coordinator.RefreshNowAsync(path, CancellationToken.None, includeLineStats: true)).Success);
        var before = cache.GetLatest(path);

        RemoveGit(path, layout);
        var result = await coordinator.RefreshNowAsync(path, CancellationToken.None, includeLineStats: true);

        Assert.False(result.Success);
        Assert.Null(result.Snapshot);
        Assert.Same(before, cache.GetLatest(path));
        Assert.Equal(1, published);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task The_other_reads_do_not_answer_for_the_repository_above(Layout layout)
    {
        var path = await RepositoryAsync(layout);
        File.WriteAllText(Path.Combine(path, "README.md"), "changed\n");
        var head = (await _services.Reader.GetHeadStateAsync(path, CancellationToken.None)).Commit!;
        var history = new GitRevisionReader(_services.Runner, new BranchRangeResolver(_services.Access), _services.Access);
        Assert.Equal(GitDiffContentState.Normal, (await DiffAsync(path)).State);

        RemoveGit(path, layout);

        Assert.Equal(GitDiffContentState.Error, (await DiffAsync(path)).State);
        Assert.Equal(HeadState.None, await _services.Reader.GetHeadStateAsync(path, CancellationToken.None));
        Assert.Null(await _services.Reader.GetRefSnapshotAsync(path, CancellationToken.None));
        if (layout == Layout.HalfDeleted)
        {
            var damaged = await Assert.ThrowsAsync<GitRevisionReadException>(() => history.GetBranchHistoryAsync(path, new GitBranchHistoryRequest(), CancellationToken.None));
            Assert.Equal(("Git cannot open this repository.", false), (damaged.Message, damaged.IsUnavailable));
        }
        else
            Assert.Equal(GitHistoryCoverage.Unavailable, (await history.GetBranchHistoryAsync(path, new GitBranchHistoryRequest(), CancellationToken.None)).Coverage);
        await Assert.ThrowsAsync<GitRevisionReadException>(() => history.CompareAsync(path, null, head, 0, CancellationToken.None));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => history.GetFileDiffAsync(path, null, head, "README.md", null, CancellationToken.None));
        await Assert.ThrowsAsync<GitRevisionReadException>(() => history.GetTreeAsync(path, head, null, 0, CancellationToken.None));
    }

    /// <summary>A removal holds the worktree and starts git in the main repository, with <c>-C</c>.</summary>
    [Fact]
    public async Task A_read_that_names_the_folder_does_not_answer_for_the_repository_above()
    {
        var path = await RepositoryAsync(Layout.Feature);
        var main = Path.Combine(_root, "main");
        string[] status = ["-C", path, "--no-optional-locks", "status", "--porcelain"];
        Assert.Equal(0, (await _services.Runner.RunAsync("git", status, main, null, CancellationToken.None, GitLockIntent.Read)).ExitCode);

        RemoveGit(path, Layout.Feature);

        var (exitCode, stdout, _) = await _services.Runner.RunAsync("git", status, main, null, CancellationToken.None, GitLockIntent.Read);
        Assert.NotEqual(0, exitCode);
        Assert.True(string.IsNullOrEmpty(stdout), stdout);
        Assert.Null(await GitDirectoryLocator.ResolveGitDirAsync(_services.Runner, path, CancellationToken.None, runFrom: main));
    }

    /// <summary>A link that cannot be followed: here it leads to itself.</summary>
    [Fact]
    public async Task A_link_that_leads_nowhere_is_a_failed_read_and_not_an_exception()
    {
        var first = Path.Combine(_root, "first");
        var second = Path.Combine(_root, "second");
        Directory.CreateDirectory(second);
        await RemoveWorktreeResidueTests.CreateJunctionAsync(first, second);
        Directory.Delete(second);
        await RemoveWorktreeResidueTests.CreateJunctionAsync(second, first);

        var result = await _status.GetStatusAsync(first, 1, CancellationToken.None);

        Assert.False(result.Success);
    }

    private Task<GitDiffDocument> DiffAsync(string path) =>
        _status.GetDiffAsync(path, new GitDiffRequest("README.md", GitDiffComparison.Unstaged), CancellationToken.None);

    /// <summary>A repository inside another one that has a change of its own, so that an answer for that one is seen.</summary>
    private async Task<string> RepositoryAsync(Layout layout)
    {
        var above = Path.Combine(_root, "above");
        GitScenarios.CommittedRepository(above);
        if (layout != Layout.Feature)
        {
            File.WriteAllText(Path.Combine(above, "above.txt"), "x\n");
            var path = Path.Combine(above, "repo");
            GitScenarios.CommittedRepository(path);
            if (layout is not (Layout.Link or Layout.LinkAbove))
                return path;

            var link = Path.Combine(_root, "link");
            await RemoveWorktreeResidueTests.CreateJunctionAsync(link, layout == Layout.Link ? path : above);
            return layout == Layout.Link ? link : Path.Combine(link, "repo");
        }

        var main = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(main);
        var feature = Path.Combine(_root, "features", "f");
        GitConfigTestSupport.Git(above, $"worktree add -q -b f \"{feature}\"");
        File.WriteAllText(Path.Combine(feature, "above.txt"), "x\n");
        var worktree = Path.Combine(feature, "repo");
        GitConfigTestSupport.Git(main, $"worktree add -q -b f \"{worktree}\"");
        return worktree;
    }

    private static void RemoveGit(string path, Layout layout)
    {
        var git = Path.Combine(path, ".git");
        if (layout == Layout.HalfDeleted)
            File.Delete(Path.Combine(git, "HEAD"));
        else if (File.Exists(git))
            File.Delete(git);
        else
            TestDirectory.Delete(git);
    }
}
