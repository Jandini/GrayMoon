using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>A scan says of every changed file when it was written last and how long it is, so that a second save can be seen.</summary>
public sealed class GitFileStampTests : IDisposable
{
    private static readonly DateTime Earlier = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly TempGitRepositoryFixture _repo = new();
    private readonly WorktreeTestServices _services = new();
    private readonly GitCliRepositoryGitChangesService _service;

    public GitFileStampTests() => _service = NewService(_services.Access);

    public void Dispose() => _repo.Dispose();

    private GitCliRepositoryGitChangesService NewService(IRepositoryAccess access) => new(
        _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: access);

    private async Task<IReadOnlyList<GitChangeEntry>> ScanAsync(string? path = null)
    {
        var result = await _service.GetStatusAsync(path ?? _repo.RepositoryPath, 1, CancellationToken.None);
        Assert.True(result.Success, result.ErrorMessage);
        return result.Snapshot!.Changes;
    }

    /// <summary>Git lists the file in the same way both times. In a worktree <c>.git</c> is a file and the folder is another one.</summary>
    [Fact]
    public async Task A_second_save_in_a_worktree_gives_another_stamp_and_a_scan_alone_does_not()
    {
        _repo.CommitInitial("a.txt", "one\n");
        var worktree = _repo.RepositoryPath + "-worktree";
        try
        {
            Assert.Equal(0, _repo.RunGit("worktree", "add", "-q", "-b", "other", worktree).ExitCode);
            var file = Path.Combine(worktree, "a.txt");
            File.WriteAllText(file, "two\n");
            File.SetLastWriteTimeUtc(file, Earlier);
            var first = Assert.Single(await ScanAsync(worktree));
            var again = Assert.Single(await ScanAsync(worktree));

            // The same length, only the time differs; then the same time, only the length differs.
            File.WriteAllText(file, "six\n");
            var saved = Assert.Single(await ScanAsync(worktree));
            File.WriteAllText(file, "longer\n");
            File.SetLastWriteTimeUtc(file, Earlier);
            var longer = Assert.Single(await ScanAsync(worktree));

            Assert.Equal(new GitFileStamp(Earlier.Ticks, 4), first.Stamp);
            Assert.Equal(first, again);
            Assert.NotNull(saved.Stamp);
            Assert.NotEqual(first.Stamp, saved.Stamp);
            Assert.Equal(first, saved with { Stamp = first.Stamp });
            Assert.Equal(new GitFileStamp(Earlier.Ticks, 7), longer.Stamp);
        }
        finally
        {
            _repo.RunGit("worktree", "remove", "--force", worktree);
        }
    }

    [Fact]
    public async Task Every_kind_of_change_with_a_file_has_a_stamp_and_the_others_have_none()
    {
        using var inner = new TempGitRepositoryFixture();
        inner.CommitInitial("inner.txt", "inner\n");
        _repo.WriteFile("staged.txt", "a\n");
        _repo.WriteFile("renamed.txt", "a long enough text to be found again\n");
        _repo.WriteFile("gone.txt", "a\n");
        _repo.WriteFile("gone-staged.txt", "a\n");
        _repo.WriteFile("kept.txt", "a\n");
        Assert.Equal(0, _repo.RunGit("-c", "protocol.file.allow=always", "submodule", "add", inner.RepositoryPath, "sub").ExitCode);
        _repo.CommitInitial("changed.txt", "a\n");

        _repo.WriteFile("changed.txt", "b\n");
        _repo.WriteFile("staged.txt", "b\n");
        _repo.RunGit("add", "staged.txt");
        _repo.RunGit("mv", "renamed.txt", "new name.txt");
        _repo.WriteFile("dir/untracked.txt", "b\n");
        _repo.DeleteFile("gone.txt");
        _repo.RunGit("rm", "-q", "gone-staged.txt");
        _repo.RunGit("rm", "-q", "--cached", "kept.txt");
        _repo.WriteFile("sub/inside.txt", "dirty\n");
        Directory.CreateDirectory(Path.Combine(_repo.RepositoryPath, "own"));
        GitScenarios.CommittedRepository(Path.Combine(_repo.RepositoryPath, "own"));

        var changes = await ScanAsync();

        Assert.Equal(
            [
                "changed.txt None Modified stamp", "dir/untracked.txt None Untracked stamp", "gone-staged.txt Deleted None -", "gone.txt None Deleted -",
                "kept.txt Deleted None -", "kept.txt None Untracked stamp", "new name.txt Renamed None stamp", "own/ None Untracked -",
                "staged.txt Modified None stamp", "sub None Modified -",
            ],
            changes.Select(c => $"{c.Path} {c.IndexChange} {c.WorktreeChange} {(c.Stamp is null ? "-" : "stamp")}").Order(StringComparer.Ordinal));
        Assert.All(changes.Where(c => c.Stamp is not null), c => Assert.Equal(Stamp(c.Path), c.Stamp));
    }

    /// <summary>In a conflict "deleted" can be what the other side did, and the file is still there.</summary>
    [Fact]
    public async Task A_file_in_a_conflict_has_a_stamp_also_when_one_side_deleted_it()
    {
        _repo.CommitInitial("a.txt", "one\n");
        _repo.RunGit("checkout", "-q", "-b", "other");
        _repo.RunGit("rm", "-q", "a.txt");
        _repo.RunGit("commit", "-q", "-m", "delete");
        _repo.RunGit("checkout", "-q", "main");
        _repo.WriteFile("a.txt", "two\n");
        _repo.RunGit("commit", "-q", "-a", "-m", "change");
        _repo.RunGit("merge", "other");

        var change = Assert.Single(await ScanAsync());

        Assert.True(change is { IsConflicted: true, WorktreeChange: GitChangeKind.Deleted });
        Assert.Equal(Stamp("a.txt"), change.Stamp);
    }

    [Fact]
    public void A_symbolic_link_is_not_followed()
    {
        var target = _repo.WriteFile("target.txt", "a\n");
        var link = Path.Combine(_repo.RepositoryPath, "link");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            return; // Windows lets only some accounts make one.
        }

        var before = GitFileStamps.Of(link);
        File.WriteAllText(target, "much longer than before\n");
        File.SetLastWriteTimeUtc(target, Earlier);

        Assert.NotNull(before);
        Assert.Equal(before, GitFileStamps.Of(link));
        File.Delete(target);
        Assert.Equal(before, GitFileStamps.Of(link));
        Assert.Null(GitFileStamps.Of(target));
    }

    /// <summary>A junction on Windows, which every account can make.</summary>
    [Fact]
    public async Task A_link_to_a_folder_is_not_followed_either()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_repo.RepositoryPath, "folder")).FullName;
        var link = Path.Combine(_repo.RepositoryPath, "folder-link");
        if (OperatingSystem.IsWindows())
            Assert.Equal(0, (await WorktreeTestServices.NewCommandLine().RunAsync("cmd", ["/c", "mklink", "/J", link, folder])).ExitCode);
        else
            Directory.CreateSymbolicLink(link, folder);

        var before = GitFileStamps.Of(link);
        Directory.SetLastWriteTimeUtc(folder, Earlier);
        var after = GitFileStamps.Of(link);
        Directory.Delete(link);

        Assert.NotNull(before);
        Assert.Equal(before, after);
        Assert.Null(GitFileStamps.Of(folder));
    }

    [Theory]
    [InlineData(1500, true)]
    [InlineData(1501, false)]
    public async Task Above_the_limit_no_file_is_asked(int count, bool hasStamps)
    {
        for (var i = 0; i < count; i++)
            _repo.WriteFile($"src/{i:D4}.txt", "");

        var changes = await ScanAsync();

        Assert.Equal((count, hasStamps ? count : 0), (changes.Count, changes.Count(c => c.Stamp is not null)));
    }

    /// <summary>The git process ended and gave its lease back; from there on the files have one of their own.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_files_are_read_under_a_lease_that_a_removal_can_take_back(bool isRefused)
    {
        _repo.WriteFile("a.txt", "a\n");
        _repo.WriteFile("b.txt", "b\n");
        var access = new RemovalAccess(_services.Access, isRefused);

        await Assert.ThrowsAsync<PathUnderRemovalException>(
            () => NewService(access).GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None));

        Assert.Equal((RepositoryAccessKind.ReadOnly, _repo.RepositoryPath), Assert.Single(access.Asked));
        Assert.Equal(isRefused ? 0 : 1, access.Returned);
    }

    [Fact]
    public async Task A_removal_can_start_when_the_scan_is_done()
    {
        _repo.WriteFile("a.txt", "a\n");
        await ScanAsync();

        using var claim = await _services.Access.AcquireExclusiveAsync([_repo.RepositoryPath], CancellationToken.None);

        Assert.True(_services.Access.IsUnderRemoval(_repo.RepositoryPath));
    }

    private GitFileStamp Stamp(string path)
    {
        var info = new FileInfo(Path.Combine(_repo.RepositoryPath, path));
        return new GitFileStamp(info.LastWriteTimeUtc.Ticks, info.Length);
    }
}

/// <summary>A removal that refuses the lease, or gives it and wants it back at once.</summary>
internal sealed class RemovalAccess(IRepositoryAccess inner, bool isRefused) : IRepositoryAccess
{
    public List<(RepositoryAccessKind Kind, string Path)> Asked { get; } = [];

    public int Returned { get; private set; }

    public IRepositoryAccessLease? TryAcquireShared(string path, RepositoryAccessKind kind, Action? forceTerminate = null, IRepositoryExclusiveScope? owner = null)
    {
        Asked.Add((kind, path));
        return isRefused ? null : new Lease(this);
    }

    public Task<IRepositoryExclusiveScope> AcquireExclusiveAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken, RepositoryAccessTimings? timings = null) =>
        inner.AcquireExclusiveAsync(paths, cancellationToken, timings);

    public IDisposable RegisterReleasable(string path, IReleasable releasable) => inner.RegisterReleasable(path, releasable);

    public IDisposable RegisterAncestorObserver(string path, IRepositoryAccessObserver observer) => inner.RegisterAncestorObserver(path, observer);

    public bool IsUnderRemoval(string path) => true;

    private sealed class Lease(RemovalAccess access) : IRepositoryAccessLease
    {
        public CancellationToken Yield => new(canceled: true);

        public void Dispose() => access.Returned++;
    }
}
