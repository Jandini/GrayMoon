using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// For Git <c>add</c> is the word that a conflict is solved, whatever is in the file. Only a person gives it: by staging that one file by
/// itself. Everything that takes more than the one file is refused and leaves the conflict as it was.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ConflictedFilesTests : IDisposable
{
    private const string Conflicted = "src/a.txt";
    private const string Other = "src/other.txt";
    private const string HowToGoOn = "stage this file by itself";

    private readonly TempGitRepositoryFixture _repo = new();
    private readonly GitCliRepositoryGitChangesService _service;
    private readonly GitService _git;
    private string _head = "";

    public ConflictedFilesTests()
    {
        var services = new WorktreeTestServices();
        _service = new GitCliRepositoryGitChangesService(
            services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: services.Access);
        _git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, services.Runner, services.Reader, new LibGit2SharpGitIgnoreService());
    }

    public void Dispose() => _repo.Dispose();

    public static TheoryData<string> Operations => ["merge", "rebase", "cherry-pick", "stash pop"];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Commit_all_does_not_commit_a_file_in_conflict(string operation)
    {
        StartConflict(operation);

        var result = await CommitAsync(stageAllFirst: true);

        Assert.DoesNotContain("<<<<<<<", Git("show", $"HEAD:{Conflicted}"));
        Assert.False(result.Success);
        Assert.Equal("FilesInConflict", result.ErrorCode);
        Assert.StartsWith($"{Conflicted}: ", result.ErrorMessage);
        Assert.Contains("Nothing was committed.", result.ErrorMessage);
        Assert.Contains(HowToGoOn, result.ErrorMessage);
        AssertNothingChanged();
        Assert.Contains(result.Snapshot!.Changes, c => c.Path == Conflicted && c.IsConflicted);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task A_solved_file_that_is_staged_by_itself_is_committed(string operation)
    {
        StartConflict(operation);
        _repo.WriteFile(Conflicted, "solved\n");

        // Solved in an editor is not enough: GrayMoon cannot know that the person is done.
        Assert.Equal("FilesInConflict", (await CommitAsync(stageAllFirst: true)).ErrorCode);
        var staged = await StageAsync(GitChangeOperationScope.ExplicitPaths, Conflicted);
        var result = await CommitAsync(stageAllFirst: true);

        Assert.True(staged.Success, staged.ErrorMessage);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("solved\n", Git("show", $"HEAD:{Conflicted}"));
        Assert.Equal("mine\n", Git("show", $"HEAD:{Other}"));
    }

    /// <summary>A search found one file in a folder, and the person pressed the button of the folder: nobody said that the conflict is solved.</summary>
    [Fact]
    public async Task The_one_found_file_of_a_folder_is_not_staged_by_itself()
    {
        StartConflict("merge");

        var result = await StageAsync(GitChangeOperationScope.Folder, Conflicted);

        Assert.Equal("FilesInConflict", result.ErrorCode);
        AssertNothingChanged();
    }

    [Fact]
    public async Task One_file_that_is_named_twice_is_staged_by_itself()
    {
        StartConflict("merge");
        _repo.WriteFile(Conflicted, "solved\n");

        var result = await StageAsync(GitChangeOperationScope.ExplicitPaths, Conflicted, Conflicted.Replace('/', '\\'));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("", Git("ls-files", "-u"));
    }

    // A rebase has no branch checked out, so the undo is refused for that.
    [Theory]
    [InlineData("merge")]
    [InlineData("cherry-pick")]
    [InlineData("stash pop")]
    public async Task Undo_that_keeps_the_changes_does_not_take_the_conflict_away(string operation)
    {
        StartConflict(operation);
        Git("update-ref", "refs/remotes/origin/main", "main~1");
        var conflict = Git("ls-files", "-u");

        var (success, error) = await _git.ResetToRemoteAsync(_repo.RepositoryPath, "main", keepChanges: true, TestContext.Current.CancellationToken);
        await CommitAsync(stageAllFirst: true);

        Assert.DoesNotContain("<<<<<<<", Git("show", $"HEAD:{Conflicted}"));
        Assert.False(success);
        Assert.Equal($"{Conflicted}: This file has a conflict. Nothing was undone. Solve the conflict, then stage this file by itself, or undo without \"Keep changes\".", error);
        Assert.Equal(conflict, Git("ls-files", "-u"));
        Assert.Equal(operation == "merge", _repo.RunGit("rev-parse", "--verify", "--quiet", "MERGE_HEAD").ExitCode == 0);
        AssertNothingChanged();
    }

    // The person gives up the merge with all changes: no marker stays that a later commit could take.
    [Theory]
    [InlineData("merge")]
    [InlineData("cherry-pick")]
    [InlineData("stash pop")]
    public async Task Undo_that_discards_the_changes_is_allowed_and_leaves_no_marker(string operation)
    {
        StartConflict(operation);
        Git("update-ref", "refs/remotes/origin/main", "main~1");

        var (success, error) = await _git.ResetToRemoteAsync(_repo.RepositoryPath, "main", keepChanges: false, TestContext.Current.CancellationToken);

        Assert.True(success, error);
        Assert.Equal(Git("rev-parse", "origin/main"), Git("rev-parse", "HEAD"));
        Assert.Equal("base\n", _repo.ReadFile(Conflicted));
        Assert.Equal("", Git("status", "--porcelain"));
        Assert.NotEqual(0, _repo.RunGit("rev-parse", "--verify", "--quiet", "MERGE_HEAD").ExitCode);
    }

    // Git itself refuses these. This holds that no option of ours (-B, -b with a start) gets around it.
    [Theory]
    [InlineData("other branch")]
    [InlineData("same branch")]
    [InlineData("new branch")]
    [InlineData("new branch that exists")]
    [InlineData("tag")]
    [InlineData("commit")]
    [InlineData("branch at a commit")]
    [InlineData("tracking branch")]
    public async Task A_checkout_does_not_take_the_conflict_away(string what)
    {
        StartConflict("merge");
        Git("update-ref", "refs/remotes/origin/remote", "side");
        Git("tag", "v1");
        var (path, head, ct) = (_repo.RepositoryPath, _head.Trim(), TestContext.Current.CancellationToken);
        var conflict = Git("ls-files", "-u");

        var success = what switch
        {
            "other branch" => (await _git.CheckoutBranchAsync(path, "side", ct)).Success,
            "same branch" => (await _git.CheckoutBranchAsync(path, "main", ct)).Success,
            "new branch" => (await _git.CreateBranchAsync(path, "new", "main", ct)).Success,
            "new branch that exists" => (await _git.CreateBranchAsync(path, "side", "main", ct)).Success,
            "tag" => (await _git.CheckoutTagAsync(path, "v1", ct)).Success,
            "commit" => (await _git.CheckoutCommitAsync(path, head, ct)).Success,
            "branch at a commit" => (await _git.CheckoutBranchAtCommitAsync(path, "main", head, ct)).Success,
            _ => (await _git.CheckoutTrackingAsync(path, "remote", ct)).Success,
        };

        Assert.False(success);
        Assert.Equal(conflict, Git("ls-files", "-u"));
        Assert.Equal("main", Git("branch", "--show-current").Trim());
        Git("rev-parse", "--verify", "MERGE_HEAD");
    }

    [Fact]
    public async Task Commit_staged_names_the_file_in_conflict()
    {
        StartConflict("merge");
        Git("add", Other);

        var result = await CommitAsync(stageAllFirst: false);

        Assert.Equal("FilesInConflict", result.ErrorCode);
        Assert.StartsWith($"{Conflicted}: ", result.ErrorMessage);
        Assert.Equal(_head, Git("rev-parse", "HEAD"));
    }

    [Theory]
    [InlineData(GitChangeOperationScope.Repository)]
    [InlineData(GitChangeOperationScope.EntireSection)]
    [InlineData(GitChangeOperationScope.Folder, "src")]
    [InlineData(GitChangeOperationScope.ExplicitPaths, "src")]
    [InlineData(GitChangeOperationScope.ExplicitPaths, Conflicted, Other)]
    public async Task Staging_more_than_the_one_file_does_not_solve_its_conflict(GitChangeOperationScope scope, params string[] paths)
    {
        StartConflict("merge");

        var result = await StageAsync(scope, paths);

        Assert.False(result.Success);
        Assert.Equal("FilesInConflict", result.ErrorCode);
        Assert.StartsWith($"{Conflicted}: ", result.ErrorMessage);
        Assert.Contains("Nothing was staged.", result.ErrorMessage);
        AssertNothingChanged();
    }

    [Fact]
    public async Task Other_files_are_staged_beside_a_conflict()
    {
        StartConflict("merge");

        var result = await StageAsync(GitChangeOperationScope.ExplicitPaths, Other);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(Other, Git("diff", "--cached", "--name-only", "--diff-filter=M").Trim());
        Assert.NotEqual("", Git("ls-files", "-u"));
    }

    // Git puts the version of the last commit in the index: the file is then a plain change, and its markers are committed with the next commit.
    [Theory]
    [InlineData(GitChangeOperationScope.Repository)]
    [InlineData(GitChangeOperationScope.Folder, "src")]
    [InlineData(GitChangeOperationScope.ExplicitPaths, Conflicted)]
    public async Task Unstaging_does_not_take_the_conflict_away(GitChangeOperationScope scope, params string[] paths)
    {
        StartConflict("merge");
        Git("add", Other);

        var unstaged = await _service.UnstageAsync(_repo.RepositoryPath, new GitStageOperationRequest(scope, paths), 2, TestContext.Current.CancellationToken);
        await CommitAsync(stageAllFirst: true);

        Assert.DoesNotContain("<<<<<<<", Git("show", $"HEAD:{Conflicted}"));
        Assert.False(unstaged.Success);
        Assert.Equal("FilesInConflict", unstaged.ErrorCode);
        Assert.Contains("Nothing was unstaged.", unstaged.ErrorMessage);
        Assert.NotEqual("", Git("ls-files", "-u"));
        Assert.Contains(Other, Git("diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task Another_file_is_unstaged_beside_a_conflict()
    {
        StartConflict("merge");
        Git("add", Other);

        var result = await _service.UnstageAsync(
            _repo.RepositoryPath, new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, [Other]), 2, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.ErrorMessage);
        AssertNothingChanged();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_one_side_deleted_is_solved_by_itself_too(bool keep)
    {
        _repo.CommitInitial(Conflicted, "base\n");
        Git("checkout", "-b", "side");
        _repo.DeleteFile(Conflicted);
        Commit("theirs");
        Git("checkout", "main");
        _repo.WriteFile(Conflicted, "ours\n");
        Commit("ours");
        _repo.RunGit("merge", "side");
        Assert.NotEqual("", Git("ls-files", "-u"));

        Assert.Equal("FilesInConflict", (await CommitAsync(stageAllFirst: true)).ErrorCode);
        if (!keep)
            _repo.DeleteFile(Conflicted);
        var staged = await StageAsync(GitChangeOperationScope.ExplicitPaths, Conflicted);
        var result = await CommitAsync(stageAllFirst: false);

        Assert.True(staged.Success, staged.ErrorMessage);
        Assert.Equal("", Git("ls-files", "-u"));
        // Kept as it was in the last commit: the merge has nothing staged and Commit Staged says so.
        Assert.Equal(!keep, result.Success);
        Assert.Equal(keep ? Conflicted : "", Git("ls-files", "--", Conflicted).Trim());
    }

    [Fact]
    public async Task Several_files_in_conflict_are_counted_and_named()
    {
        string[] files = ["1.txt", "2.txt", "3.txt", "4.txt", "5.txt", "6.txt", "7.txt"];
        void WriteAll(string text)
        {
            foreach (var file in files)
                _repo.WriteFile(file, text);
        }

        WriteAll("base\n");
        Commit("base");
        Git("checkout", "-b", "side");
        WriteAll("theirs\n");
        Commit("theirs");
        Git("checkout", "main");
        WriteAll("ours\n");
        Commit("ours");
        _repo.RunGit("merge", "side");

        var result = await CommitAsync(stageAllFirst: true);

        Assert.StartsWith("7 files have a conflict (1.txt, 2.txt, 3.txt, 4.txt, 5.txt and 2 more). Nothing was committed. ", result.ErrorMessage);
        Assert.Contains("stage each of them by itself", result.ErrorMessage);
    }

    [Fact]
    public async Task A_version_update_does_not_commit_a_project_in_conflict()
    {
        StartConflict("merge");

        var (success, committed, error) = await _git.StageAndCommitAsync(_repo.RepositoryPath, [Conflicted], "update versions", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("<<<<<<<", Git("show", $"HEAD:{Conflicted}"));
        Assert.False(success);
        Assert.False(committed);
        Assert.StartsWith($"{Conflicted}: ", error);
        Assert.Contains("Nothing was committed.", error);
        AssertNothingChanged();
    }

    /// <summary>A file with the markers of a conflict, and another one with a plain change that is not staged.</summary>
    private void StartConflict(string operation)
    {
        _repo.WriteFile(Other, "base\n");
        _repo.CommitInitial(Conflicted, "base\n");
        if (operation == "stash pop")
        {
            _repo.WriteFile(Conflicted, "theirs\n");
            Git("stash");
        }
        else
        {
            Git("checkout", "-b", "side");
            _repo.WriteFile(Conflicted, "theirs\n");
            Commit("theirs");
            Git("checkout", "main");
        }

        _repo.WriteFile(Conflicted, "ours\n");
        Commit("ours");
        _repo.RunGit([.. operation.Split(' '), .. operation == "stash pop" ? Array.Empty<string>() : ["side"]]);
        _repo.WriteFile(Other, "mine\n");

        _head = Git("rev-parse", "HEAD");
        Assert.Contains("<<<<<<<", _repo.ReadFile(Conflicted));
        Assert.NotEqual("", Git("ls-files", "-u"));
    }

    private void AssertNothingChanged()
    {
        Assert.Equal(_head, Git("rev-parse", "HEAD"));
        Assert.NotEqual("", Git("ls-files", "-u"));
        Assert.DoesNotContain(Other, Git("diff", "--cached", "--name-only"));
    }

    private Task<GitMutationResult> StageAsync(GitChangeOperationScope scope, params string[] paths) =>
        _service.StageAsync(_repo.RepositoryPath, new GitStageOperationRequest(scope, paths), 1, TestContext.Current.CancellationToken);

    private Task<GitCommitResult> CommitAsync(bool stageAllFirst) =>
        _service.CommitAsync(_repo.RepositoryPath, new GitCommitOperationRequest("The commit", stageAllFirst), 3, TestContext.Current.CancellationToken);

    private void Commit(string message)
    {
        Git("add", "--all");
        Git("commit", "-m", message);
    }

    private string Git(params string[] args)
    {
        var (exitCode, stdout, stderr) = _repo.RunGit(args);
        Assert.True(exitCode == 0, $"git {string.Join(' ', args)}: {stderr}{stdout}");
        return stdout;
    }
}
