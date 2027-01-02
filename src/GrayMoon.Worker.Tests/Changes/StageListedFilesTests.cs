using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// Stage and unstage of the files that a search found: many at a time, without the ones it hides, and from a list that is as old as the last scan.
/// </summary>
[Trait("Category", "Slow")]
public sealed class StageListedFilesTests : IDisposable
{
    private readonly TempGitRepositoryFixture _repo = new();
    private readonly WorktreeTestServices _services = new();

    public void Dispose() => _repo.Dispose();

    private GitCliRepositoryGitChangesService Changes() => new(
        _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: _services.Access);

    private Task<GitMutationResult> StageAsync(GitChangeOperationScope scope, params string[] paths) =>
        Changes().StageAsync(_repo.RepositoryPath, new(scope, paths), 1, CancellationToken.None);

    private Task<GitMutationResult> UnstageAsync(GitChangeOperationScope scope, params string[] paths) =>
        Changes().UnstageAsync(_repo.RepositoryPath, new(scope, paths), 1, CancellationToken.None);

    private string[] Status() => _repo.RunGit("status", "--porcelain", "-uall").Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private void Git(params string[] arguments)
    {
        var (exitCode, stdout, stderr) = _repo.RunGit(arguments);
        Assert.True(exitCode == 0, stdout + stderr);
    }

    private void Delete(string path) => File.Delete(Path.Combine(_repo.RepositoryPath, path));

    /// <summary>More than one command line can hold on Windows.</summary>
    [Theory]
    [InlineData(1000)]
    [InlineData(5000)]
    public async Task Thousands_of_listed_files_are_staged_and_unstaged_and_no_other(int count)
    {
        var files = Enumerable.Range(0, count).Select(i => $"src/Some.Project.Name/Components/Folder{i % 10}/SomeComponentName{i}.cs").ToArray();
        const string hidden = "src/Some.Project.Name/Components/Folder1/Hidden.txt";
        foreach (var file in files.Where((_, i) => i % 2 == 0))
            _repo.WriteFile(file, "old\n");
        _repo.WriteFile(hidden, "old\n");
        _repo.CommitInitial("a.txt", "a\n");
        foreach (var file in files)
            _repo.WriteFile(file, "new\n");
        _repo.WriteFile(hidden, "new\n");

        var staged = await StageAsync(GitChangeOperationScope.Folder, files);

        Assert.True(staged.Success, staged.ErrorMessage);
        Assert.Equal(count, Status().Count(line => line[0] is 'M' or 'A' && line[1] == ' '));
        Assert.Equal([$" M {hidden}"], Status().Where(line => line[0] is not ('M' or 'A')));

        Git("add", "--all");
        var unstaged = await UnstageAsync(GitChangeOperationScope.Folder, files);

        Assert.True(unstaged.Success, unstaged.ErrorMessage);
        Assert.Equal([$"M  {hidden}"], Status().Where(line => line[0] is not (' ' or '?')));
    }

    /// <summary>A new file was deleted after the scan. Git refuses the whole list for one path that it does not find.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.ExplicitPaths)]
    public async Task What_is_still_there_is_staged(GitChangeOperationScope scope)
    {
        _repo.WriteFile("src/deleted.txt", "old\n");
        _repo.WriteFile("src/committed.txt", "old\n");
        _repo.CommitInitial("src/changed.txt", "old\n");
        _repo.WriteFile("src/changed.txt", "new\n");
        _repo.WriteFile("src/new.txt", "new\n");
        Delete("src/deleted.txt");

        // "committed" has no change any more, and "gone" was a new file.
        var result = await StageAsync(scope, "src/changed.txt", "src/new.txt", "src/deleted.txt", "src/committed.txt", "src/gone.txt");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["M  src/changed.txt", "D  src/deleted.txt", "A  src/new.txt"], Status().OrderBy(line => line[3..], StringComparer.Ordinal));
    }

    /// <summary>A staged new file was taken back and deleted after the scan.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.ExplicitPaths)]
    public async Task What_is_still_there_is_unstaged(GitChangeOperationScope scope)
    {
        _repo.WriteFile("src/deleted.txt", "old\n");
        _repo.CommitInitial("src/changed.txt", "old\n");
        _repo.WriteFile("src/changed.txt", "new\n");
        _repo.WriteFile("src/new.txt", "new\n");
        Delete("src/deleted.txt");
        Git("add", "--all");

        var result = await UnstageAsync(scope, "src/changed.txt", "src/new.txt", "src/deleted.txt", "src/gone.txt");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([" M src/changed.txt", " D src/deleted.txt", "?? src/new.txt"], Status().OrderBy(line => line[3..], StringComparer.Ordinal));
    }

    /// <summary>Before the first commit Git needs another command for it.</summary>
    [Fact]
    public async Task What_is_still_there_is_unstaged_without_a_commit()
    {
        _repo.WriteFile("new.txt", "new\n");
        Git("add", "--all");

        var result = await UnstageAsync(GitChangeOperationScope.Folder, "new.txt", "gone.txt");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["?? new.txt"], Status());
    }

    /// <summary>A folder is there as long as one of its files is, also when all of them were deleted.</summary>
    [Fact]
    public async Task A_deleted_folder_is_staged_and_unstaged()
    {
        _repo.CommitInitial("src/deep/a.txt", "old\n");
        Directory.Delete(Path.Combine(_repo.RepositoryPath, "src"), recursive: true);

        var staged = await StageAsync(GitChangeOperationScope.Folder, "src");
        Assert.True(staged.Success, staged.ErrorMessage);
        Assert.Equal(["D  src/deep/a.txt"], Status());

        var unstaged = await UnstageAsync(GitChangeOperationScope.Folder, "src");
        Assert.True(unstaged.Success, unstaged.ErrorMessage);
        Assert.Equal([" D src/deep/a.txt"], Status());
    }

    [Fact]
    public async Task When_nothing_of_the_list_can_be_staged_it_is_said_and_the_state_of_now_comes_back()
    {
        _repo.CommitInitial();
        _repo.WriteFile("other.txt", "new\n");

        var staged = await StageAsync(GitChangeOperationScope.Folder, "gone.txt");

        Assert.Equal((false, "Nothing was staged: the files have changed meanwhile."), (staged.Success, staged.ErrorMessage));
        Assert.Equal("other.txt", Assert.Single(staged.Snapshot!.Changes).Path);
    }
}
