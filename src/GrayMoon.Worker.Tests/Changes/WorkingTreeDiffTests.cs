using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>The last commit against the file in the folder: what every kind of change shows, and that nothing outside of the repository is read.</summary>
public sealed class WorkingTreeDiffTests : IDisposable
{
    /// <summary>A command makes the root it is given known to the whole process, so it is one of this test and not the folder for temporary files.</summary>
    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-root-").FullName;
    private readonly TempGitRepositoryFixture _repo;
    private readonly string _outside = Directory.CreateTempSubdirectory("graymoon-outside-").FullName;
    private readonly WorktreeTestServices _services = new();

    public WorkingTreeDiffTests() => _repo = new(Path.Combine(_root, "workspace", "repository"));

    public void Dispose()
    {
        _repo.Dispose();
        TestDirectory.Delete(_root);
        TestDirectory.Delete(_outside);
    }

    private Task<GitDiffDocument> DiffAsync(string path, string? from = null, IRepositoryAccess? access = null) =>
        new GitCliRepositoryGitChangesService(
                _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: access ?? _services.Access)
            .GetDiffAsync(_repo.RepositoryPath, new GitDiffRequest(path, GitDiffComparison.WorkingTree, from), CancellationToken.None);

    private static (GitDiffContentState, string?, string?) Texts(GitDiffDocument diff) => (diff.State, diff.OriginalContent, diff.ModifiedContent);

    private void Git(params string[] arguments) => Assert.Equal(0, _repo.RunGit(arguments).ExitCode);

    [Fact]
    public async Task A_file_that_is_staged_and_changed_again_is_shown_from_the_last_commit_to_the_folder()
    {
        _repo.CommitInitial("a.txt", "one\n");
        _repo.WriteFile("a.txt", "two\n");
        Git("add", "a.txt");
        Assert.Equal((GitDiffContentState.Normal, "one\n", "two\n"), Texts(await DiffAsync("a.txt")));

        _repo.WriteFile("a.txt", "three\n");
        var diff = await DiffAsync("a.txt");

        Assert.Equal((GitDiffContentState.Normal, "one\n", "three\n"), Texts(diff));
        Assert.Equal((GitDiffComparison.WorkingTree, null, null), (diff.Comparison, diff.Note, diff.ErrorMessage));
    }

    [Fact]
    public async Task New_deleted_and_renamed_files_have_the_side_that_is_there()
    {
        _repo.WriteFile("gone.txt", "gone\n");
        _repo.WriteFile("staged gone.txt", "gone too\n");
        _repo.WriteFile("kept.txt", "kept\n");
        _repo.CommitInitial("old.txt", "text\n");
        _repo.WriteFile("dir/new.txt", "new\n");
        _repo.DeleteFile("gone.txt");
        Git("rm", "-q", "staged gone.txt");
        Git("rm", "-q", "--cached", "kept.txt");
        Git("mv", "old.txt", "name.txt");
        _repo.WriteFile("name.txt", "text and more\n");
        _repo.WriteFile("staged.txt", "x\n");
        Git("add", "staged.txt");
        _repo.DeleteFile("staged.txt");

        Assert.Equal((GitDiffContentState.NewFile, "", "new\n"), Texts(await DiffAsync("dir/new.txt")));
        Assert.Equal((GitDiffContentState.DeletedFile, "gone\n", ""), Texts(await DiffAsync("gone.txt")));
        Assert.Equal((GitDiffContentState.DeletedFile, "gone too\n", ""), Texts(await DiffAsync("staged gone.txt")));
        // Deleted in the index only: the file is as it was, and that is said.
        var kept = await DiffAsync("kept.txt");
        Assert.Equal((GitDiffContentState.Normal, "kept\n", "kept\n"), Texts(kept));
        Assert.Contains("the same as in the last commit", kept.Note);
        Assert.Equal((GitDiffContentState.Normal, "text\n", "text and more\n"), Texts(await DiffAsync("name.txt", from: "old.txt")));
        // Staged as new and deleted since.
        var neither = await DiffAsync("staged.txt");
        Assert.Equal((GitDiffContentState.Error, GitRevisionErrorCodes.FileMissing), (neither.State, neither.ErrorCode));
        Assert.Contains("neither in the last commit nor in the folder", neither.ErrorMessage);
        // A folder took the place of a file of an older commit: there is no such file either.
        Assert.Equal(GitRevisionErrorCodes.FileMissing, (await DiffAsync("dir")).ErrorCode);
        // Every other failure is not "not there".
        Assert.Null((await DiffAsync("../a.txt")).ErrorCode);
    }

    [Fact]
    public async Task Before_the_first_commit_every_file_is_new()
    {
        _repo.WriteFile("a.txt", "a\n");

        Assert.Equal((GitDiffContentState.NewFile, "", "a\n"), Texts(await DiffAsync("a.txt")));
    }

    [Fact]
    public async Task A_file_in_a_conflict_is_shown_with_its_markers()
    {
        _repo.CommitInitial("a.txt", "one\n");
        Git("checkout", "-q", "-b", "other");
        _repo.WriteFile("a.txt", "theirs\n");
        Git("commit", "-q", "-a", "-m", "theirs");
        Git("checkout", "-q", "main");
        _repo.WriteFile("a.txt", "ours\n");
        Git("commit", "-q", "-a", "-m", "ours");
        _repo.RunGit("merge", "other");

        var diff = await DiffAsync("a.txt");

        Assert.Equal((GitDiffContentState.Normal, "ours\n"), (diff.State, diff.OriginalContent));
        Assert.Contains("<<<<<<<", diff.ModifiedContent);
        Assert.Contains("theirs", diff.ModifiedContent);
    }

    [Fact]
    public async Task Binary_and_too_large_files_have_sizes_and_no_content()
    {
        File.WriteAllBytes(Path.Combine(_repo.RepositoryPath, "a.bin"), [1, 0, 2]);
        _repo.CommitInitial("a.txt", "a\n");
        File.WriteAllBytes(Path.Combine(_repo.RepositoryPath, "a.bin"), [1, 0, 2, 3]);
        File.WriteAllBytes(Path.Combine(_repo.RepositoryPath, "large.txt"), Enumerable.Repeat((byte)'a', 5 * 1024 * 1024 + 1).ToArray());

        var binary = await DiffAsync("a.bin");
        var large = await DiffAsync("large.txt");

        Assert.Equal((GitDiffContentState.Binary, null, null), Texts(binary));
        Assert.Equal((3L, 4L), (binary.OriginalSizeBytes, binary.ModifiedSizeBytes));
        Assert.Equal((GitDiffContentState.TooLarge, null, null), Texts(large));
        Assert.Equal(5 * 1024 * 1024 + 1, large.ModifiedSizeBytes);
    }

    /// <summary>The hub refuses a message over 10 MiB, and a character can take six bytes in it.</summary>
    [Fact]
    public async Task A_text_that_would_not_fit_in_one_message_is_too_large()
    {
        _repo.WriteFile("a.txt", new string('<', 2 * 1024 * 1024));

        Assert.Equal((GitDiffContentState.TooLarge, null, null), Texts(await DiffAsync("a.txt")));
    }

    [Fact]
    public async Task Text_that_differs_only_in_its_line_endings_says_so_and_unknown_bytes_are_not_shown()
    {
        _repo.CommitInitial("a.txt", "one\ntwo\n");
        _repo.WriteFile("a.txt", "one\r\ntwo\r\n");
        File.WriteAllBytes(Path.Combine(_repo.RepositoryPath, "latin.txt"), [0x61, 0xE9, 0x62]);

        Assert.Contains("Line endings", (await DiffAsync("a.txt")).Note);
        Assert.Equal(GitDiffContentState.UnsupportedEncoding, (await DiffAsync("latin.txt")).State);
    }

    [Fact]
    public async Task A_submodule_shows_the_commit_it_is_at()
    {
        using var inner = new TempGitRepositoryFixture();
        inner.CommitInitial("inner.txt", "inner\n");
        Git("-c", "protocol.file.allow=always", "submodule", "add", inner.RepositoryPath, "sub");
        _repo.CommitInitial("a.txt", "a\n");
        var sub = Path.Combine(_repo.RepositoryPath, "sub");
        var first = _repo.RunGit("-C", sub, "rev-parse", "HEAD").Stdout!.Trim();
        inner.WriteFile("inner.txt", "more\n");
        inner.RunGit("commit", "-q", "-a", "-m", "more");
        Git("-C", sub, "-c", "protocol.file.allow=always", "pull", "-q", inner.RepositoryPath);
        var second = _repo.RunGit("-C", sub, "rev-parse", "HEAD").Stdout!.Trim();

        var diff = await DiffAsync("sub");

        Assert.NotEqual(first, second);
        Assert.Equal((GitDiffContentState.Normal, $"Subproject commit {first}\n", $"Subproject commit {second}\n"), Texts(diff));
        Assert.Contains("repository of its own", diff.Note);
        // One that nobody added yet: Git names it with a slash.
        GitScenarios.CommittedRepository(Directory.CreateDirectory(Path.Combine(_repo.RepositoryPath, "own")).FullName);
        Assert.Equal(GitDiffContentState.NewFile, (await DiffAsync("own/")).State);
        Directory.CreateDirectory(Path.Combine(_repo.RepositoryPath, "folder"));
        Assert.Equal(GitDiffContentState.Error, (await DiffAsync("folder")).State);
    }

    /// <summary>
    /// Git lists every untracked file by its own path. The one entry that is a folder is a repository inside this one, and it can be
    /// removed on its own: the lease of the folder around it does not cover that.
    /// </summary>
    [Fact]
    public async Task The_only_folder_in_the_list_is_a_repository_and_it_has_a_lease_of_its_own()
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("folder/deep/x.txt", "x\n");
        Directory.CreateDirectory(Path.Combine(_repo.RepositoryPath, "empty"));
        GitScenarios.CommittedRepository(Directory.CreateDirectory(Path.Combine(_repo.RepositoryPath, "own")).FullName);
        using (var unborn = new TempGitRepositoryFixture(Path.Combine(_repo.RepositoryPath, "unborn")))
        {
            var changes = await new GitCliRepositoryGitChangesService(
                    _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: _services.Access)
                .GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

            Assert.Equal(["folder/deep/x.txt", "own/", "unborn/"], changes.Snapshot!.Changes.Select(c => c.Path).Order(StringComparer.Ordinal));
            Assert.StartsWith("Subproject commit ", (await DiffAsync("own/")).ModifiedContent);
            Assert.Equal((GitDiffContentState.NewFile, "", "No commit yet\n"), Texts(await DiffAsync("unborn/")));
        }

        using var claim = await _services.Access.AcquireExclusiveAsync([Path.Combine(_repo.RepositoryPath, "own")], CancellationToken.None);
        await Assert.ThrowsAsync<PathUnderRemovalException>(() => DiffAsync("own/"));
        Assert.Equal(GitDiffContentState.NewFile, (await DiffAsync("folder/deep/x.txt")).State);
    }

    private async Task LinkAsync(string name, string target)
    {
        var link = Path.Combine(_repo.RepositoryPath, name);
        if (OperatingSystem.IsWindows())
            Assert.Equal(0, (await WorktreeTestServices.NewCommandLine().RunAsync("cmd", ["/c", "mklink", "/J", link, target])).ExitCode);
        else
            Directory.CreateSymbolicLink(link, target);
    }

    /// <summary>Git lists the files below an untracked junction as if they were in the repository.</summary>
    [Fact]
    public async Task A_path_that_leads_out_of_the_repository_through_a_link_is_refused_and_not_read()
    {
        _repo.CommitInitial("a.txt", "a\n");
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret\n");
        _repo.WriteFile("inside/b.txt", "b\n");
        await LinkAsync("out", _outside);
        await LinkAsync("in", Path.Combine(_repo.RepositoryPath, "inside"));
        try
        {
            var refused = await DiffAsync("out/secret.txt");

            Assert.Equal((GitDiffContentState.Error, null, null), Texts(refused));
            Assert.Null(refused.ModifiedSizeBytes);
            Assert.Contains("leaves the repository through a link", refused.ErrorMessage);
            // One that stays inside is read, and the link itself is only the path that it has.
            Assert.Equal((GitDiffContentState.NewFile, "", "b\n"), Texts(await DiffAsync("in/b.txt")));
            Assert.DoesNotContain("secret\n", (await DiffAsync("out")).ModifiedContent);

            // The images and documents of the preview come with another command.
            var file = await ContentsAsync("out/secret.txt");
            Assert.Null(file.ContentBase64);
            Assert.Contains("leaves the repository through a link", file.ErrorMessage);
            Assert.Equal("b\n", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String((await ContentsAsync("in/b.txt")).ContentBase64!)));
        }
        finally
        {
            Directory.Delete(Path.Combine(_repo.RepositoryPath, "out"));
            Directory.Delete(Path.Combine(_repo.RepositoryPath, "in"));
        }
    }

    private Task<GrayMoon.Worker.Jobs.Response.GetFileContentsResponse> ContentsAsync(string path, IRepositoryAccess? access = null)
    {
        var workspace = Path.GetDirectoryName(_repo.RepositoryPath)!;
        return new GetFileContentsCommand(access ?? _services.Access).ExecuteAsync(new GetFileContentsRequest
        {
            WorkspaceRoot = Path.GetDirectoryName(workspace), WorkspaceName = Path.GetFileName(workspace), RepositoryName = Path.GetFileName(_repo.RepositoryPath),
            FilePath = path, AsBase64 = true,
        });
    }

    [Theory]
    [InlineData("../a.txt")]
    [InlineData("a.txt", "../b.txt")]
    [InlineData("")]
    public async Task A_path_outside_of_the_repository_is_refused(string path, string? from = null)
    {
        _repo.CommitInitial("a.txt", "a\n");

        var diff = await DiffAsync(path, from);

        Assert.Equal((GitDiffContentState.Error, null, null), Texts(diff));
        Assert.NotNull(diff.ErrorMessage);
    }

    [Fact]
    public async Task A_file_another_program_writes_is_read_and_one_it_keeps_for_itself_is_not()
    {
        var path = _repo.WriteFile("a.txt", "a\n");
        await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Assert.Equal((GitDiffContentState.NewFile, "", "a\n"), Texts(await DiffAsync("a.txt")));
        if (!OperatingSystem.IsWindows())
            return;
        await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var held = await DiffAsync("a.txt");
            Assert.Equal(GitDiffContentState.Error, held.State);
            Assert.Contains("could not be read now", held.ErrorMessage);
            Assert.DoesNotContain(_repo.RepositoryPath, held.ErrorMessage);
        }
    }

    [Fact]
    public async Task The_read_changes_nothing_and_leaves_the_index_alone()
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("a.txt", "b\n");
        var index = Path.Combine(_repo.RepositoryPath, ".git", "index");
        var before = (File.GetLastWriteTimeUtc(index), Convert.ToHexString(File.ReadAllBytes(index)));

        await DiffAsync("a.txt");

        Assert.Equal(before, (File.GetLastWriteTimeUtc(index), Convert.ToHexString(File.ReadAllBytes(index))));
        Assert.Equal("b\n", File.ReadAllText(Path.Combine(_repo.RepositoryPath, "a.txt")));
        using var claim = await _services.Access.AcquireExclusiveAsync([_repo.RepositoryPath], CancellationToken.None);
        Assert.True(_services.Access.IsUnderRemoval(_repo.RepositoryPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task It_is_read_under_a_lease_that_a_removal_can_take_back(bool isRefused)
    {
        _repo.CommitInitial("a.txt", "a\n");
        var access = new RemovalAccess(_services.Access, isRefused);

        await Assert.ThrowsAsync<PathUnderRemovalException>(() => DiffAsync("a.txt", access: access));
        await Assert.ThrowsAsync<PathUnderRemovalException>(() => ContentsAsync("a.txt", access));

        Assert.Equal([RepositoryAccessKind.ReadOnly, RepositoryAccessKind.ReadOnly], access.Asked.Select(a => a.Kind));
        Assert.Equal(isRefused ? 0 : 2, access.Returned);
    }
}
