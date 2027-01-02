using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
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

    private static GitStageOperationRequest Confirmed(GitChangeOperationScope scope, params string[] files) =>
        new(scope, scope == GitChangeOperationScope.Folder ? ["src"] : [], files);

    private string FullPath(string file) => Path.Combine(_repo.RepositoryPath, file);

    /// <summary>A person confirmed the files of the question. An editor or an agent wrote others before the click.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.Repository)]
    public async Task Discard_takes_only_the_confirmed_files_of_its_scope(GitChangeOperationScope scope)
    {
        foreach (var file in new[] { "src/changed.txt", "src/deleted.txt", "src/both.txt", "src/late.txt", "src/late deleted.txt" })
            _repo.WriteFile(file, file + "\n");
        _repo.CommitInitial();
        _repo.WriteFile("src/both.txt", "staged\n");
        Git("add", "--all");
        _repo.WriteFile("src/both.txt", "again\n");
        _repo.WriteFile("src/changed.txt", "changed\n");
        _repo.DeleteFile("src/deleted.txt");
        _repo.WriteFile("src/new/n.txt", "new\n");
        _repo.WriteFile("src/late.txt", "late\n");
        _repo.DeleteFile("src/late deleted.txt");
        _repo.WriteFile("src/new/late.txt", "late\n");
        _repo.WriteFile("src/late/l.txt", "late\n");

        var result = await Changes().DiscardAsync(
            _repo.RepositoryPath, Confirmed(scope, "src/both.txt", "src/changed.txt", "src/deleted.txt", "src/new/n.txt", "src/gone meanwhile.txt"), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(" D \"src/late deleted.txt\"\n M src/late.txt\n?? src/late/l.txt\n?? src/new/late.txt\nM  src/both.txt\n",
            string.Concat(Status().Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).Select(l => l + "\n")));
        Assert.Equal(("staged\n", "late\n", "late\n"), (_repo.ReadFile("src/both.txt"), _repo.ReadFile("src/late.txt"), _repo.ReadFile("src/new/late.txt")));
        Assert.Equal(5, result.Snapshot!.Changes.Count);
    }

    [Theory]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.Repository)]
    public async Task Discard_with_an_empty_list_takes_nothing(GitChangeOperationScope scope)
    {
        _repo.CommitInitial("src/a.txt", "a\n");
        _repo.WriteFile("src/a.txt", "changed\n");
        _repo.WriteFile("src/new.txt", "new\n");
        var before = Status();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Confirmed(scope), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal((before, "changed\n"), (Status(), _repo.ReadFile("src/a.txt")));
    }

    /// <summary>The named new file is a folder now, and what is in it was never named.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths)]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.Repository)]
    public async Task Discard_of_a_new_file_that_became_a_folder_deletes_nothing_in_it(GitChangeOperationScope scope)
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("src/was.txt/inner.txt", "never named\n");
        _repo.WriteFile("src/b.txt", "new\n");

        var result = await Changes().DiscardAsync(
            _repo.RepositoryPath,
            scope == GitChangeOperationScope.ExplicitPaths ? Named("src/was.txt", "src/b.txt") : Confirmed(scope, "src/was.txt", "src/b.txt"), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("?? src/was.txt/inner.txt\n", Status());
    }

    private static GitStageOperationRequest Asked(GitChangeOperationScope scope, params string[] files) =>
        scope == GitChangeOperationScope.ExplicitPaths ? Named(files) : Confirmed(scope, files);

    /// <summary>To write a committed file again git deletes what is in its place. What came there after the question, also an ignored file, was never named.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths, "inner.txt")]
    [InlineData(GitChangeOperationScope.Folder, "inner.txt")]
    [InlineData(GitChangeOperationScope.Repository, "inner.txt")]
    [InlineData(GitChangeOperationScope.ExplicitPaths, "deep/inner.log")]
    [InlineData(GitChangeOperationScope.Repository, "deep/inner.log")]
    public async Task Discard_is_refused_when_a_folder_with_other_files_is_in_the_place_of_a_committed_file(GitChangeOperationScope scope, string inner)
    {
        _repo.WriteFile(".gitignore", "*.log\n");
        _repo.WriteFile("src/b.txt", "b\n");
        _repo.CommitInitial("src/a.txt", "a\n");
        _repo.WriteFile("src/b.txt", "changed\n");
        _repo.WriteFile("src/new.txt", "new\n");
        _repo.DeleteFile("src/a.txt");
        _repo.WriteFile("src/a.txt/" + inner, "never named\n");
        var before = Status();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Asked(scope, "src/a.txt", "src/b.txt", "src/new.txt"), 1, CancellationToken.None);

        Assert.Equal("never named\n", _repo.ReadFile("src/a.txt/" + inner));
        Assert.Equal((false, $"src/a.txt/{inner}: This is in the place of src/a.txt, and Git would delete it. Nothing was discarded. Move it away and try again."),
            (result.Success, result.ErrorMessage));
        Assert.Equal((before, "changed\n", "new\n"), (Status(), _repo.ReadFile("src/b.txt"), _repo.ReadFile("src/new.txt")));
    }

    /// <summary>The question named both, or nothing is in the folder: then nothing is lost that was not named.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths, true)]
    [InlineData(GitChangeOperationScope.Folder, true)]
    [InlineData(GitChangeOperationScope.Repository, true)]
    [InlineData(GitChangeOperationScope.ExplicitPaths, false)]
    [InlineData(GitChangeOperationScope.Repository, false)]
    public async Task Discard_brings_a_committed_file_back_when_its_folder_is_empty_or_named_too(GitChangeOperationScope scope, bool hasFile)
    {
        _repo.CommitInitial("src/a.txt", "a\n");
        _repo.DeleteFile("src/a.txt");
        Directory.CreateDirectory(FullPath("src/a.txt/deep"));
        if (hasFile)
            _repo.WriteFile("src/a.txt/deep/inner.txt", "named\n");

        var result = await Changes().DiscardAsync(
            _repo.RepositoryPath, hasFile ? Asked(scope, "src/a.txt", "src/a.txt/deep/inner.txt") : Asked(scope, "src/a.txt"), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(("", "a\n"), (Status(), _repo.ReadFile("src/a.txt")));
    }

    /// <summary>The old place of a renamed file is written too.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths)]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.Repository)]
    public async Task Discard_of_a_rename_is_refused_when_other_files_are_in_the_old_place(GitChangeOperationScope scope)
    {
        _repo.CommitInitial("src/old.txt", "one\ntwo\nthree\n");
        File.Move(FullPath("src/old.txt"), FullPath("src/new.txt"));
        Git("add", "-N", "src/new.txt");
        _repo.WriteFile("src/old.txt/inner.txt", "never named\n");

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Asked(scope, "src/new.txt"), 1, CancellationToken.None);

        Assert.Equal(("never named\n", "one\ntwo\nthree\n"), (_repo.ReadFile("src/old.txt/inner.txt"), _repo.ReadFile("src/new.txt")));
        Assert.Equal((false, "src/old.txt/inner.txt: This is in the place of src/old.txt, and Git would delete it. Nothing was discarded. Move it away and try again."),
            (result.Success, result.ErrorMessage));
    }

    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths, "dir")]
    [InlineData(GitChangeOperationScope.Folder, "dir")]
    [InlineData(GitChangeOperationScope.Repository, "dir")]
    [InlineData(GitChangeOperationScope.Repository, "dir.log")]
    public async Task Discard_is_refused_when_another_file_is_in_the_place_of_the_folder(GitChangeOperationScope scope, string folder)
    {
        _repo.WriteFile(".gitignore", "*.log\n");
        Git("add", ".gitignore");
        _repo.WriteFile($"src/{folder}/deep/f.txt", "f\n");
        Git("add", "-f", $"src/{folder}/deep/f.txt");
        _repo.CommitInitial("src/b.txt", "b\n");
        Directory.Delete(FullPath("src/" + folder), recursive: true);
        _repo.WriteFile("src/" + folder, "never named\n");
        _repo.WriteFile("src/b.txt", "changed\n");

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Asked(scope, $"src/{folder}/deep/f.txt", "src/b.txt"), 1, CancellationToken.None);

        Assert.Equal(("never named\n", "changed\n"), (_repo.ReadFile("src/" + folder), _repo.ReadFile("src/b.txt")));
        Assert.Equal((false, $"src/{folder}: This is in the place of src/{folder}/deep/f.txt, and Git would delete it. Nothing was discarded. Move it away and try again."),
            (result.Success, result.ErrorMessage));
    }

    /// <summary>Git has a link as one entry, and replaces it with the folder. A junction always has a full path, so this needs a symbolic link.</summary>
    [FileLinkFact]
    public async Task Discard_is_refused_when_a_link_is_in_the_place_of_the_folder()
    {
        _repo.WriteFile("src/other/f.txt", "other\n");
        Git("add", "src/other/f.txt");
        _repo.CommitInitial("src/dir/f.txt", "f\n");
        Directory.Delete(FullPath("src/dir"), recursive: true);
        Directory.CreateSymbolicLink(FullPath("src/dir"), "other");
        var before = Status();

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Named("src/dir/f.txt"), 1, CancellationToken.None);

        Assert.Equal((false, "src/dir: This is in the place of src/dir/f.txt, and Git would delete it. Nothing was discarded. Move it away and try again."),
            (result.Success, result.ErrorMessage));
        Assert.Equal(("other", before), (new DirectoryInfo(FullPath("src/dir")).LinkTarget, Status()));
    }

    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths)]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.Repository)]
    public async Task Discard_says_it_when_none_of_the_files_is_a_change_any_more(GitChangeOperationScope scope)
    {
        _repo.CommitInitial("src/a.txt", "a\n");
        _repo.WriteFile("src/late.txt", "late\n");

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Asked(scope, "src/a.txt", "src/gone.txt"), 1, CancellationToken.None);

        Assert.Equal((false, "Nothing was undone: the files have changed meanwhile."), (result.Success, result.ErrorMessage));
        Assert.Equal(["src/late.txt"], result.Snapshot!.Changes.Select(c => c.Path));
    }

    /// <summary>More than one command line can hold on Windows.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths)]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.Repository)]
    public async Task Discard_takes_a_thousand_files(GitChangeOperationScope scope)
    {
        var files = Enumerable.Range(0, 1000).Select(i => $"src/Some.Project.Name/Components/Folder{i % 10}/SomeComponentName{i}.cs").ToArray();
        foreach (var file in files.Where((_, i) => i % 2 == 0))
            _repo.WriteFile(file, "old\n");
        _repo.CommitInitial("a.txt", "a\n");
        foreach (var file in files)
            _repo.WriteFile(file, "new\n");
        _repo.WriteFile("src/late.txt", "late\n");

        var result = await Changes().DiscardAsync(
            _repo.RepositoryPath, scope == GitChangeOperationScope.ExplicitPaths ? Named(files) : Confirmed(scope, files), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("?? src/late.txt\n", Status());
    }

    /// <summary>The list names a renamed file by its new path only. Its content is under the old one.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths)]
    [InlineData(GitChangeOperationScope.Folder)]
    [InlineData(GitChangeOperationScope.Repository)]
    public async Task Discard_of_a_confirmed_rename_brings_the_old_file_back(GitChangeOperationScope scope)
    {
        _repo.CommitInitial("src/old.txt", "one\ntwo\nthree\n");
        File.Move(FullPath("src/old.txt"), FullPath("src/new.txt"));
        Git("add", "-N", "src/new.txt");
        var listed = (await Changes().GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None)).Snapshot!.Changes;
        Assert.Equal(["src/new.txt"], listed.Select(c => c.Path));

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Asked(scope, "src/new.txt"), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(("one\ntwo\nthree\n", ""), (_repo.ReadFile("src/old.txt"), _repo.ReadFile("src/new.txt")));
    }

    /// <summary>As without the list: a folder that held only new files goes with them, and one with something in it stays.</summary>
    [Fact]
    public async Task Discard_of_confirmed_files_leaves_no_empty_folder_of_new_files()
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("deep/er/new.txt", "new\n");
        _repo.WriteFile("other/er/new.txt", "new\n");
        _repo.WriteFile("other/late.txt", "late\n");

        var result = await Changes().DiscardAsync(
            _repo.RepositoryPath, Confirmed(GitChangeOperationScope.Repository, "deep/er/new.txt", "other/er/new.txt"), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal((false, false, "late\n"), (Directory.Exists(FullPath("deep")), Directory.Exists(FullPath("other/er")), _repo.ReadFile("other/late.txt")));
    }

    /// <summary>A conflict refuses the repository, also one that came after the question.</summary>
    [Theory]
    [InlineData("a.txt", "other.txt", "new.txt")]
    [InlineData("other.txt", "new.txt")]
    public async Task Discard_of_confirmed_files_of_a_repository_during_a_conflict_is_refused(params string[] confirmed)
    {
        MakeConflict();
        _repo.WriteFile("other.txt", "changed\n");
        _repo.WriteFile("new.txt", "new\n");
        var (before, conflict) = (Status(), _repo.ReadFile("a.txt"));

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Confirmed(GitChangeOperationScope.Repository, confirmed), 1, CancellationToken.None);

        Assert.Equal((false, "a.txt: This file has a conflict. Nothing was discarded. Resolve the conflict and try again."), (result.Success, result.ErrorMessage));
        Assert.Equal((before, "changed\n", conflict), (Status(), _repo.ReadFile("other.txt"), _repo.ReadFile("a.txt")));
    }

    [Fact]
    public async Task A_confirmed_path_outside_of_the_repository_is_refused()
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("new.txt", "new\n");

        var result = await Changes().DiscardAsync(
            _repo.RepositoryPath, Confirmed(GitChangeOperationScope.Repository, "new.txt", "../outside.txt"), 1, CancellationToken.None);

        Assert.Equal((false, "InvalidPath", "new\n"), (result.Success, result.ErrorCode, _repo.ReadFile("new.txt")));
    }

    /// <summary>The request of the App, as its bytes arrive.</summary>
    [Fact]
    public async Task The_command_hands_the_confirmed_files_on()
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("new.txt", "new\n");
        _repo.WriteFile("late.txt", "late\n");
        var folder = new DirectoryInfo(_repo.RepositoryPath);
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            workspaceRoot = folder.Parent!.Parent!.FullName, workspaceName = folder.Parent.Name, repositoryName = folder.Name,
            scope = (int)GitChangeOperationScope.Repository, paths = Array.Empty<string>(), confirmedPaths = new[] { "new.txt" },
        });
        var request = System.Text.Json.JsonSerializer.Deserialize(json, WorkerJsonContext.Default.DiscardGitChangesRequest)!;

        var response = await new DiscardGitChangesCommand(Changes(), new GitChangesSnapshotCache()).ExecuteAsync(request);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("?? late.txt\n", Status());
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

    /// <summary>To leave the conflict out and report success says that it is undone too.</summary>
    [Theory]
    [InlineData(GitChangeOperationScope.ExplicitPaths, true, "src/a.txt", "src/other.txt", "src/new.txt")]
    [InlineData(GitChangeOperationScope.ExplicitPaths, true, "src/a.txt")]
    [InlineData(GitChangeOperationScope.Folder, true, "src/a.txt", "src/other.txt", "src/new.txt")]
    [InlineData(GitChangeOperationScope.Folder, true, "src/other.txt", "src/new.txt")] // the page did not know of the conflict
    [InlineData(GitChangeOperationScope.Folder, false)]
    public async Task Discard_of_files_or_a_folder_with_a_conflict_is_refused_before_anything_changes(GitChangeOperationScope scope, bool isConfirmed, params string[] files)
    {
        MakeConflict("src/");
        _repo.WriteFile("src/other.txt", "changed\n");
        _repo.WriteFile("src/new.txt", "new\n");
        var (before, conflict) = (Status(), _repo.ReadFile("src/a.txt"));
        var request = new GitStageOperationRequest(scope, scope == GitChangeOperationScope.Folder ? ["src"] : files, isConfirmed ? files : null);

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, request, 1, CancellationToken.None);

        Assert.Equal((false, "src/a.txt: This file has a conflict. Nothing was discarded. Resolve the conflict and try again."),
            (result.Success, result.ErrorMessage));
        Assert.Equal((before, "changed\n", "new\n", conflict), (Status(), _repo.ReadFile("src/other.txt"), _repo.ReadFile("src/new.txt"), _repo.ReadFile("src/a.txt")));
    }

    /// <summary>Only what is undone counts: a conflict elsewhere in the repository is not touched.</summary>
    [Fact]
    public async Task Files_beside_a_conflict_can_be_discarded()
    {
        MakeConflict();
        _repo.WriteFile("other.txt", "changed\n");
        var conflict = _repo.ReadFile("a.txt");

        var result = await Changes().DiscardAsync(_repo.RepositoryPath, Named("other.txt"), 1, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(("UU a.txt\n", conflict, "other\n"), (Status(), _repo.ReadFile("a.txt"), _repo.ReadFile("other.txt")));
    }

    private void MakeConflict(string folder = "")
    {
        var file = folder + "a.txt";
        _repo.WriteFile(folder + "other.txt", "other\n");
        _repo.CommitInitial(file, "base\n");
        Git("checkout", "-q", "-b", "side");
        _repo.WriteFile(file, "side\n");
        Git("commit", "-q", "-a", "-m", "side");
        Git("checkout", "-q", "main");
        _repo.WriteFile(file, "main\n");
        Git("commit", "-q", "-a", "-m", "main");
        Assert.NotEqual(0, _repo.RunGit("merge", "side").ExitCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, true)]
    public async Task A_restore_that_fails_names_the_new_files_that_are_gone_already(bool isEverything, bool isConfirmed = false)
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
            _repo.RepositoryPath, isEverything ? new(GitChangeOperationScope.Repository, [], isConfirmed ? ["a.txt", .. files] : null) : Named(["a.txt", .. files]), 1, CancellationToken.None);

        Assert.Equal((false, "fatal: the disk is full. Already deleted: 7 new files (n1.txt, n2.txt, n3.txt, n4.txt, n5.txt and 2 more)."),
            (result.Success, result.ErrorMessage));
        Assert.DoesNotContain(files, f => File.Exists(Path.Combine(_repo.RepositoryPath, f)));
    }

    /// <summary>A file that another program has open.</summary>
    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clean_that_fails_names_only_what_is_gone(bool isConfirmed)
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("a.txt", "changed\n");
        _repo.WriteFile("b.txt", "new\n");
        _repo.WriteFile("c.txt", "new\n");
        GitMutationResult result;
        using (File.Open(Path.Combine(_repo.RepositoryPath, "c.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await Changes().DiscardAsync(
                _repo.RepositoryPath, new(GitChangeOperationScope.Repository, [], isConfirmed ? ["a.txt", "b.txt", "c.txt"] : null), 1, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(["a.txt", "c.txt"], result.Snapshot!.Changes.Select(c => c.Path).Order(StringComparer.Ordinal));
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
