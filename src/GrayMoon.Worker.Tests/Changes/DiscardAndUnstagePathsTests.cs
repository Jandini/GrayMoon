using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// Git reads a path as a pattern: <c>app/[id]/page.tsx</c> also fits <c>app/i/page.tsx</c>. Only the file that a person chose may be
/// discarded or unstaged. And what a discard of everything does with each kind of change.
/// </summary>
public sealed class DiscardAndUnstagePathsTests : IDisposable
{
    private readonly TempGitRepositoryFixture _repo = new();
    private readonly WorktreeTestServices _services = new();

    public void Dispose() => _repo.Dispose();

    private GitCliRepositoryGitChangesService Changes() => new(
        _services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: _services.Access);

    private static GitStageOperationRequest Named(params string[] paths) => new(GitChangeOperationScope.ExplicitPaths, paths);

    private string Status() => _repo.RunGit("status", "--porcelain", "-uall").Stdout;

    private void Git(params string[] arguments)
    {
        var (exitCode, stdout, stderr) = _repo.RunGit(arguments);
        Assert.True(exitCode == 0, stdout + stderr);
    }

    [Theory]
    [InlineData("[a].txt", "a.txt")]
    [InlineData("app/[id]/page.tsx", "app/i/page.tsx")]
    public async Task Discard_of_a_tracked_file_takes_no_other_that_fits_its_name_as_a_pattern(string chosen, string other)
    {
        _repo.WriteFile(chosen, "old\n");
        _repo.CommitInitial(other, "old\n");
        _repo.WriteFile(chosen, "new\n");
        _repo.WriteFile(other, "new\n");

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Named(chosen), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(("old\n", "new\n"), (_repo.ReadFile(chosen), _repo.ReadFile(other)));
    }

    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths, "[a].txt", "[a].txt", "a.txt")]
    [InlineData(GitChangeOperationScope.ExplicitPaths, "app/[id]/page.tsx", "app/[id]/page.tsx", "app/i/page.tsx")]
    [InlineData(GitChangeOperationScope.Folder, "app/[id]", "app/[id]/page.tsx", "app/i/page.tsx")]
    public async Task Discard_of_an_untracked_file_or_folder_deletes_no_other(GitChangeOperationScope scope, string named, string chosen, string other)
    {
        _repo.CommitInitial();
        _repo.WriteFile(chosen, "new\n");
        _repo.WriteFile(other, "new\n");

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, new(scope, [named]), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal((false, true), (File.Exists(Path.Combine(_repo.RepositoryPath, chosen)), File.Exists(Path.Combine(_repo.RepositoryPath, other))));
    }

    /// <summary>Without a commit Git needs another command for it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unstage_takes_no_other_file_that_fits(bool hasCommit)
    {
        if (hasCommit)
            _repo.CommitInitial();
        _repo.WriteFile("[a].txt", "new\n");
        _repo.WriteFile("a.txt", "new\n");
        Git("add", "--all");

        var result = await Changes().UnstageAsync(_repo.RepositoryPath, Named("[a].txt"), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("A  a.txt\n?? [a].txt\n", Status());
    }

    [Fact]
    public async Task A_text_file_is_not_shown_as_binary_because_of_another_that_fits()
    {
        _repo.WriteFile("[A]x.txt", "old\n");
        _repo.CommitInitial("Ax.txt", "old\n");
        _repo.WriteFile("[A]x.txt", "new\n");
        _repo.WriteFile("Ax.txt", "\0\u0001\n");

        var diff = await Changes().GetDiffAsync(_repo.RepositoryPath, new GitDiffRequest("[A]x.txt", GitDiffComparison.Unstaged), CancellationToken.None);

        Assert.Equal(("old\n", "new\n"), (diff.OriginalContent, diff.ModifiedContent));
    }

    /// <summary>What is staged stays staged; the working tree is that of the index afterwards.</summary>
    [Fact]
    public async Task Discard_of_everything_keeps_what_is_staged_and_takes_back_every_other_change()
    {
        foreach (var file in new[] { "changed.txt", "deleted.txt", "renamed.txt", "staged.txt", "both.txt", "moved.txt", "[x].txt", "folder/f.txt" })
            _repo.WriteFile(file, file + "\n");
        _repo.CommitInitial();
        _repo.WriteFile("staged.txt", "staged\n");
        _repo.WriteFile("both.txt", "staged\n");
        Git("mv", "moved.txt", "moved to.txt");
        Git("rm", "-q", "--cached", "folder/f.txt");
        Git("add", "staged.txt", "both.txt");
        _repo.WriteFile("both.txt", "again\n");
        _repo.WriteFile("changed.txt", "changed\n");
        _repo.WriteFile("[x].txt", "changed\n");
        _repo.DeleteFile("deleted.txt");
        File.Move(Path.Combine(_repo.RepositoryPath, "renamed.txt"), Path.Combine(_repo.RepositoryPath, "other name.txt"));
        Git("add", "-N", "other name.txt");
        _repo.WriteFile("new/n.txt", "new\n");
        Assert.Contains("renamed.txt", Status());

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, new(GitChangeOperationScope.Repository, []), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["D  folder/f.txt", "M  both.txt", "M  staged.txt", "R  moved.txt -> \"moved to.txt\""],
            Status().Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.Contains("other name")).Order(StringComparer.Ordinal));
        Assert.Equal(("staged\n", "changed.txt\n", "deleted.txt\n", "renamed.txt\n", "[x].txt\n"),
            (_repo.ReadFile("both.txt"), _repo.ReadFile("changed.txt"), _repo.ReadFile("deleted.txt"), _repo.ReadFile("renamed.txt"), _repo.ReadFile("[x].txt")));
        Assert.Equal((false, ""), (Directory.Exists(Path.Combine(_repo.RepositoryPath, "new")), _repo.ReadFile("other name.txt")));
    }

    /// <summary>Git restores nothing then, so nothing may be deleted before it says so: the new file and the link would be gone for nothing.</summary>
    [Fact]
    public async Task Discard_of_everything_during_a_conflict_is_refused_before_anything_changes()
    {
        MakeConflict();
        _repo.WriteFile("other.txt", "changed\n");
        _repo.WriteFile("new.txt", "new\n");
        var (before, conflict) = (Status(), _repo.ReadFile("a.txt"));

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, new(GitChangeOperationScope.Repository, []), 1, CancellationToken.None);

        Assert.Equal((false, "a.txt: This file has a conflict. Nothing was discarded. Resolve the conflict and try again."),
            (result.Success, result.ErrorMessage));
        Assert.Equal((before, "changed\n", "new\n", conflict), (Status(), _repo.ReadFile("other.txt"), _repo.ReadFile("new.txt"), _repo.ReadFile("a.txt")));
    }

    /// <summary>Named files are taken without those that have a conflict.</summary>
    [Fact]
    public async Task Discard_of_named_files_during_a_conflict_leaves_the_conflict()
    {
        MakeConflict();
        _repo.WriteFile("other.txt", "changed\n");
        var conflict = _repo.ReadFile("a.txt");

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Named("a.txt", "other.txt"), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(("UU a.txt\n", conflict, "other\n"), (Status(), _repo.ReadFile("a.txt"), _repo.ReadFile("other.txt")));
    }

    private void MakeConflict()
    {
        _repo.WriteFile("other.txt", "other\n");
        _repo.CommitInitial("a.txt", "base\n");
        Git("checkout", "-q", "-b", "side");
        _repo.WriteFile("a.txt", "side\n");
        Git("commit", "-q", "-a", "-m", "side");
        Git("checkout", "-q", "main");
        _repo.WriteFile("a.txt", "main\n");
        Git("commit", "-q", "-a", "-m", "main");
        Assert.NotEqual(0, _repo.RunGit("merge", "side").ExitCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restore_that_fails_names_the_new_files_that_are_gone_already(bool isEverything)
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("a.txt", "changed\n");
        string[] files = ["n1.txt", "n2.txt", "n3.txt", "n4.txt", "n5.txt", "n6.txt", "n7.txt"];
        foreach (var file in files)
            _repo.WriteFile(file, "new\n");
        var services = new WorktreeTestServices(new FailingRestore(WorktreeTestServices.NewCommandLine()));
        var changes = new GitCliRepositoryGitChangesService(
            services.Runner, new LibGit2SharpGitIgnoreService(), NullLogger<GitCliRepositoryGitChangesService>.Instance, access: services.Access);

        var result = await changes.DiscardAsync(
            _repo.RepositoryPath, isEverything ? new(GitChangeOperationScope.Repository, []) : Named(["a.txt", .. files]), 1, CancellationToken.None);

        Assert.Equal((false, "fatal: the disk is full. Already deleted: 7 new files (n1.txt, n2.txt, n3.txt, n4.txt, n5.txt and 2 more)."),
            (result.Success, result.ErrorMessage));
        Assert.DoesNotContain(files, f => File.Exists(Path.Combine(_repo.RepositoryPath, f)));
    }

    /// <summary>A file that another program has open.</summary>
    [WindowsFact]
    public async Task A_clean_that_fails_names_only_what_is_gone()
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("a.txt", "changed\n");
        _repo.WriteFile("b.txt", "new\n");
        _repo.WriteFile("c.txt", "new\n");
        GitMutationResult result;
        using (File.Open(Path.Combine(_repo.RepositoryPath, "c.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await Changes().DiscardAsync(_repo.RepositoryPath, new(GitChangeOperationScope.Repository, []), 1, CancellationToken.None);

        Assert.False(result.Success);
        Assert.EndsWith(". Already deleted: 1 new file (b.txt).", result.ErrorMessage);
        Assert.Equal(("changed\n", "new\n"), (_repo.ReadFile("a.txt"), _repo.ReadFile("c.txt")));
    }

    private sealed class FailingRestore(ICommandLineLauncher inner) : ICommandLineLauncher
    {
        public Task<CommandLineResult> LaunchAsync(
            string fileName, string arguments, IReadOnlyDictionary<string, string?>? environment, string? workingDirectory, string? stdin,
            CancellationToken cancellationToken, bool streamStdout, bool streamStderr, TimeSpan? timeout, TimeSpan? idleTimeout) =>
            inner.LaunchAsync(fileName, arguments, environment, workingDirectory, stdin, cancellationToken, streamStdout, streamStderr, timeout, idleTimeout);

        public Task<CommandLineResult> LaunchAsync(
            string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?>? environment, string? workingDirectory, byte[]? stdin,
            CancellationToken cancellationToken, bool streamStdout, bool streamStderr, TimeSpan? timeout, TimeSpan? idleTimeout) =>
            arguments.Contains("restore")
                ? Task.FromResult(new CommandLineResult(128, "", "fatal: the disk is full\n"))
                : inner.LaunchAsync(
                    fileName, arguments, environment, workingDirectory, stdin, cancellationToken, streamStdout, streamStderr, timeout, idleTimeout);
    }
}
