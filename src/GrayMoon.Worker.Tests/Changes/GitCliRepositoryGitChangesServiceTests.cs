using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

[Trait("Category", "Slow")]
public sealed class GitCliRepositoryGitChangesServiceTests : IDisposable
{
    private readonly TempGitRepositoryFixture _repo = new();
    private readonly GitCliRepositoryGitChangesService _service;

    public GitCliRepositoryGitChangesServiceTests()
    {
        var commandLine = new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions()));
        var runner = new GitProcessRunner(commandLine, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        _service = new GitCliRepositoryGitChangesService(
            runner,
            new LibGit2SharpGitIgnoreService(),
            NullLogger<GitCliRepositoryGitChangesService>.Instance);
    }

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task Repository_with_no_commits_reports_unborn_branch()
    {
        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(result.Snapshot!.IsUnbornBranch);
        Assert.Null(result.Snapshot.HeadCommit);
    }

    [Fact]
    public async Task A_comparison_of_two_commits_is_refused_and_not_answered_from_the_index()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "staged\n");
        _repo.RunGit("add", "file.txt");

        var diff = await _service.GetDiffAsync(_repo.RepositoryPath, new GitDiffRequest("file.txt", GitDiffComparison.Revision), CancellationToken.None);

        Assert.Equal(GitDiffContentState.Error, diff.State);
        Assert.Null(diff.ModifiedContent);
    }

    [Fact]
    public async Task Modified_file_appears_as_unstaged_change()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "changed\n");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        var change = Assert.Single(result.Snapshot!.Changes);
        Assert.Equal("file.txt", change.Path);
        Assert.Equal(GitChangeKind.None, change.IndexChange);
        Assert.Equal(GitChangeKind.Modified, change.WorktreeChange);
    }

    [Fact]
    public async Task Staged_file_appears_as_staged_change()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "changed\n");
        _repo.RunGit("add", "file.txt");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        var change = Assert.Single(result.Snapshot!.Changes);
        Assert.Equal(GitChangeKind.Modified, change.IndexChange);
        Assert.Equal(GitChangeKind.None, change.WorktreeChange);
    }

    [Fact]
    public async Task File_with_both_staged_and_unstaged_modification()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "staged change\n");
        _repo.RunGit("add", "file.txt");
        _repo.WriteFile("file.txt", "staged change\nplus unstaged\n");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        var change = Assert.Single(result.Snapshot!.Changes);
        Assert.Equal(GitChangeKind.Modified, change.IndexChange);
        Assert.Equal(GitChangeKind.Modified, change.WorktreeChange);
    }

    [Fact]
    public async Task Untracked_file_appears_as_untracked_change()
    {
        _repo.CommitInitial();
        _repo.WriteFile("new.txt", "hello\n");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        var change = Assert.Single(result.Snapshot!.Changes);
        Assert.Equal("new.txt", change.Path);
        Assert.False(change.IsTracked);
        Assert.Equal(GitChangeKind.Untracked, change.WorktreeChange);
    }

    [Fact]
    public async Task Deleted_file_appears_as_change()
    {
        _repo.CommitInitial("file.txt", "content\n");
        _repo.DeleteFile("file.txt");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        var change = Assert.Single(result.Snapshot!.Changes);
        Assert.Equal(GitChangeKind.Deleted, change.WorktreeChange);
    }

    [Fact]
    public async Task Rename_is_detected_after_staging()
    {
        _repo.CommitInitial("old.txt", "content that persists so the rename similarity is detected\n");
        _repo.RunGit("mv", "old.txt", "new.txt");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        var change = Assert.Single(result.Snapshot!.Changes);
        Assert.Equal("new.txt", change.Path);
        Assert.Equal("old.txt", change.OriginalPath);
        Assert.Equal(GitChangeKind.Renamed, change.IndexChange);
    }

    [Fact]
    public async Task Conflict_state_marks_entry_as_conflicted()
    {
        _repo.CommitInitial("file.txt", "base\n");
        _repo.RunGit("checkout", "-b", "feature");
        _repo.WriteFile("file.txt", "feature change\n");
        _repo.RunGit("commit", "-am", "feature change");
        _repo.RunGit("checkout", "main");
        _repo.WriteFile("file.txt", "main change\n");
        _repo.RunGit("commit", "-am", "main change");
        _repo.RunGit("merge", "feature");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        var change = Assert.Single(result.Snapshot!.Changes);
        Assert.True(change.IsConflicted);
        Assert.True(result.Snapshot.IsMerging);
    }

    [Fact]
    public async Task Line_stats_are_omitted_unless_requested()
    {
        _repo.CommitInitial("file.txt", "a\n");
        _repo.WriteFile("file.txt", "a\nb\n");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(result.Snapshot!.Insertions);
        Assert.Null(result.Snapshot.Deletions);
        Assert.Null(result.Snapshot.StagedInsertions);
        Assert.Null(result.Snapshot.StagedDeletions);
    }

    [Fact]
    public async Task Line_stats_count_tracked_additions_and_deletions()
    {
        _repo.CommitInitial("file.txt", "a\nb\nc\n");
        _repo.WriteFile("file.txt", "a\nx\n");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true);

        Assert.True(result.Success);
        Assert.Equal(1, result.Snapshot!.Insertions);
        Assert.Equal(2, result.Snapshot.Deletions);
        Assert.Equal(0, result.Snapshot.StagedInsertions);
        Assert.Equal(0, result.Snapshot.StagedDeletions);
    }

    [Fact]
    public async Task Line_stats_count_staged_additions_and_deletions()
    {
        _repo.CommitInitial("file.txt", "a\nb\nc\n");
        _repo.WriteFile("file.txt", "a\nx\n");
        _repo.RunGit("add", "file.txt");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true);

        Assert.True(result.Success);
        Assert.Equal(0, result.Snapshot!.Insertions);
        Assert.Equal(0, result.Snapshot.Deletions);
        Assert.Equal(1, result.Snapshot.StagedInsertions);
        Assert.Equal(2, result.Snapshot.StagedDeletions);
    }

    [Fact]
    public async Task Line_stats_count_untracked_file_lines()
    {
        _repo.CommitInitial("file.txt", "a\n");
        _repo.WriteFile("new.txt", "lots\nof\nlines\n");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true);

        Assert.True(result.Success);
        Assert.Equal(3, result.Snapshot!.Insertions);
        Assert.Equal(0, result.Snapshot.Deletions);
    }

    [Fact]
    public async Task Line_stats_add_untracked_lines_to_tracked_numstat()
    {
        _repo.CommitInitial("file.txt", "a\n");
        _repo.WriteFile("file.txt", "a\nb\n");
        _repo.WriteFile("new.txt", "x\ny\n");

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true);

        Assert.True(result.Success);
        Assert.Equal(3, result.Snapshot!.Insertions);
        Assert.Equal(0, result.Snapshot.Deletions);
    }

    [Fact]
    public async Task Line_stats_skip_binary_untracked_files()
    {
        _repo.CommitInitial("file.txt", "a\n");
        File.WriteAllBytes(Path.Combine(_repo.RepositoryPath, "blob.bin"), [0x00, 0x01, 0x02]);

        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true);

        Assert.True(result.Success);
        Assert.Equal(0, result.Snapshot!.Insertions);
        Assert.Equal(0, result.Snapshot.Deletions);
    }

    [Fact]
    public async Task Line_stats_on_unborn_repo_are_zero()
    {
        var result = await _service.GetStatusAsync(_repo.RepositoryPath, 1, CancellationToken.None, includeLineStats: true);

        Assert.True(result.Success);
        Assert.Equal(0, result.Snapshot!.Insertions);
        Assert.Equal(0, result.Snapshot.Deletions);
    }

    [Fact]
    public async Task Stage_explicit_path_moves_file_from_changed_to_staged()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "changed\n");

        var stageResult = await _service.StageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["file.txt"]),
            2,
            CancellationToken.None);

        Assert.True(stageResult.Success);
        var change = Assert.Single(stageResult.Snapshot!.Changes);
        Assert.Equal(GitChangeKind.Modified, change.IndexChange);
        Assert.Equal(GitChangeKind.None, change.WorktreeChange);
    }

    [Fact]
    public async Task Stage_folder_stages_all_descendants_including_untracked()
    {
        _repo.CommitInitial();
        _repo.WriteFile("src/a.txt", "a\n");
        _repo.WriteFile("src/b.txt", "b\n");

        var stageResult = await _service.StageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.Folder, ["src"]),
            2,
            CancellationToken.None);

        Assert.True(stageResult.Success);
        Assert.Equal(2, stageResult.Snapshot!.Changes.Count);
        Assert.All(stageResult.Snapshot.Changes, c => Assert.Equal(GitChangeKind.Added, c.IndexChange));
    }

    [Fact]
    public async Task Stage_repository_stages_every_changed_file()
    {
        _repo.CommitInitial("tracked.txt", "original\n");
        _repo.WriteFile("tracked.txt", "changed\n");
        _repo.WriteFile("untracked.txt", "new\n");

        var stageResult = await _service.StageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.Repository, []),
            2,
            CancellationToken.None);

        Assert.True(stageResult.Success);
        Assert.Equal(2, stageResult.Snapshot!.Changes.Count);
        Assert.All(stageResult.Snapshot.Changes, c => Assert.Equal(GitChangeKind.None, c.WorktreeChange));
    }

    [Fact]
    public async Task Stage_explicit_ignored_path_drops_it_and_stages_the_rest()
    {
        _repo.CommitInitial();
        _repo.WriteFile(".gitignore", ".work\n");
        _repo.RunGit("add", ".gitignore");
        _repo.RunGit("commit", "-m", "ignore .work");
        _repo.WriteFile("file.txt", "changed\n");
        _repo.WriteFile(".work/Ignored.csproj", "<Project />\n");

        var stageResult = await _service.StageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["file.txt", ".work/Ignored.csproj"]),
            2,
            CancellationToken.None);

        Assert.True(stageResult.Success);
        var change = Assert.Single(stageResult.Snapshot!.Changes, c => c.IsStaged);
        Assert.Equal("file.txt", change.Path);
        Assert.DoesNotContain(stageResult.Snapshot.Changes, c => c.Path.Contains(".work", StringComparison.OrdinalIgnoreCase) && c.IsStaged);
    }

    [Fact]
    public async Task Stage_only_ignored_paths_is_a_successful_no_op()
    {
        _repo.CommitInitial();
        _repo.WriteFile(".gitignore", ".work\n");
        _repo.RunGit("add", ".gitignore");
        _repo.RunGit("commit", "-m", "ignore .work");
        _repo.WriteFile(".work/Ignored.csproj", "<Project />\n");

        var stageResult = await _service.StageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, [".work/Ignored.csproj"]),
            2,
            CancellationToken.None);

        Assert.True(stageResult.Success, stageResult.ErrorMessage);
        Assert.DoesNotContain(stageResult.Snapshot!.Changes, c => c.IsStaged);
    }

    [Fact]
    public async Task Stage_tracked_and_deleted_tracked_files_that_match_an_ignore_rule()
    {
        _repo.WriteFile("edited.tmp", "one\n");
        _repo.WriteFile("gone.tmp", "one\n");
        _repo.WriteFile(".gitignore", "*.tmp\n");
        _repo.RunGit("add", "-f", ".gitignore", "edited.tmp", "gone.tmp");
        _repo.RunGit("commit", "-m", "init");
        _repo.WriteFile("edited.tmp", "two\n");
        _repo.DeleteFile("gone.tmp");

        var stageResult = await _service.StageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["edited.tmp", "gone.tmp"]),
            2,
            CancellationToken.None);

        Assert.True(stageResult.Success, stageResult.ErrorMessage);
        Assert.Equal(2, stageResult.Snapshot!.Changes.Count(c => c.IsStaged));
    }

    [Fact]
    public async Task Stage_path_with_glob_characters_is_literal()
    {
        _repo.CommitInitial();
        _repo.WriteFile("[x].cs", "a\n");
        _repo.WriteFile("x.cs", "b\n");

        var stageResult = await _service.StageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["[x].cs"]),
            2,
            CancellationToken.None);

        Assert.True(stageResult.Success, stageResult.ErrorMessage);
        var staged = Assert.Single(stageResult.Snapshot!.Changes, c => c.IsStaged);
        Assert.Equal("[x].cs", staged.Path);
    }

    [Fact]
    public async Task Unstage_explicit_path_moves_file_back_to_changed()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "changed\n");
        _repo.RunGit("add", "file.txt");

        var unstageResult = await _service.UnstageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["file.txt"]),
            2,
            CancellationToken.None);

        Assert.True(unstageResult.Success);
        var change = Assert.Single(unstageResult.Snapshot!.Changes);
        Assert.Equal(GitChangeKind.None, change.IndexChange);
        Assert.Equal(GitChangeKind.Modified, change.WorktreeChange);
    }

    [Fact]
    public async Task Unstage_repository_clears_all_staged_changes()
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("a.txt", "a changed\n");
        _repo.WriteFile("b.txt", "b\n");
        _repo.RunGit("add", "--all");

        var unstageResult = await _service.UnstageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.Repository, []),
            2,
            CancellationToken.None);

        Assert.True(unstageResult.Success);
        Assert.All(unstageResult.Snapshot!.Changes, c => Assert.Equal(GitChangeKind.None, c.IndexChange));
    }

    [Fact]
    public async Task Unstage_on_unborn_branch_falls_back_to_reset_and_succeeds()
    {
        _repo.WriteFile("a.txt", "a\n");
        _repo.RunGit("add", "--all");

        var unstageResult = await _service.UnstageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.Repository, []),
            2,
            CancellationToken.None);

        Assert.True(unstageResult.Success);
        var change = Assert.Single(unstageResult.Snapshot!.Changes);
        Assert.Equal(GitChangeKind.None, change.IndexChange);
        Assert.Equal(GitChangeKind.Untracked, change.WorktreeChange);
    }

    [Fact]
    public async Task Discard_explicit_path_reverts_modified_tracked_file_from_index()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "changed\n");

        var discardResult = await _service.DiscardAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["file.txt"]),
            2,
            CancellationToken.None);

        Assert.True(discardResult.Success);
        Assert.Empty(discardResult.Snapshot!.Changes);
        Assert.Equal("original\n", _repo.ReadFile("file.txt"));
    }

    [Fact]
    public async Task Discard_explicit_path_deletes_untracked_file()
    {
        _repo.CommitInitial();
        var fullPath = _repo.WriteFile("new.txt", "hello\n");

        var discardResult = await _service.DiscardAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["new.txt"]),
            2,
            CancellationToken.None);

        Assert.True(discardResult.Success);
        Assert.Empty(discardResult.Snapshot!.Changes);
        Assert.False(File.Exists(fullPath));
    }

    [Fact]
    public async Task Discard_leaves_staged_content_untouched_for_partially_staged_file()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "staged change\n");
        _repo.RunGit("add", "file.txt");
        _repo.WriteFile("file.txt", "staged change\nplus unstaged\n");

        var discardResult = await _service.DiscardAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["file.txt"]),
            2,
            CancellationToken.None);

        Assert.True(discardResult.Success);
        var change = Assert.Single(discardResult.Snapshot!.Changes);
        Assert.Equal(GitChangeKind.Modified, change.IndexChange);
        Assert.Equal(GitChangeKind.None, change.WorktreeChange);
        Assert.Equal("staged change\n", _repo.ReadFile("file.txt"));
    }

    [Fact]
    public async Task Discard_folder_reverts_and_deletes_all_descendants()
    {
        _repo.CommitInitial("src/tracked.txt", "original\n");
        _repo.WriteFile("src/tracked.txt", "changed\n");
        _repo.WriteFile("src/untracked.txt", "new\n");

        var discardResult = await _service.DiscardAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.Folder, ["src"]),
            2,
            CancellationToken.None);

        Assert.True(discardResult.Success);
        Assert.Empty(discardResult.Snapshot!.Changes);
        Assert.Equal("original\n", _repo.ReadFile("src/tracked.txt"));
        Assert.False(File.Exists(Path.Combine(_repo.RepositoryPath, "src/untracked.txt")));
    }

    [Fact]
    public async Task Discard_repository_reverts_and_deletes_every_unstaged_change()
    {
        _repo.CommitInitial("tracked.txt", "original\n");
        _repo.WriteFile("tracked.txt", "changed\n");
        _repo.WriteFile("untracked.txt", "new\n");

        var discardResult = await _service.DiscardAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.Repository, []),
            2,
            CancellationToken.None);

        Assert.True(discardResult.Success);
        Assert.Empty(discardResult.Snapshot!.Changes);
        Assert.Equal("original\n", _repo.ReadFile("tracked.txt"));
        Assert.False(File.Exists(Path.Combine(_repo.RepositoryPath, "untracked.txt")));
    }

    [Fact]
    public async Task Discard_repository_leaves_staged_changes_untouched()
    {
        _repo.CommitInitial("staged.txt", "original\n");
        _repo.WriteFile("staged.txt", "staged change\n");
        _repo.RunGit("add", "staged.txt");
        _repo.WriteFile("unstaged.txt", "unstaged\n");
        _repo.RunGit("add", "--all");
        _repo.WriteFile("unstaged.txt", "unstaged\nplus more\n");

        var discardResult = await _service.DiscardAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.Repository, []),
            2,
            CancellationToken.None);

        Assert.True(discardResult.Success);
        Assert.All(discardResult.Snapshot!.Changes, c => Assert.Equal(GitChangeKind.None, c.WorktreeChange));
        Assert.Equal("staged change\n", _repo.ReadFile("staged.txt"));
    }

    /// <summary>A success would say that the file was undone. The markers of the merge stay as they are.</summary>
    [Fact]
    public async Task Discard_refuses_a_conflicted_file_and_names_it()
    {
        _repo.CommitInitial("file.txt", "base\n");
        _repo.RunGit("checkout", "-b", "feature");
        _repo.WriteFile("file.txt", "feature change\n");
        _repo.RunGit("commit", "-am", "feature change");
        _repo.RunGit("checkout", "main");
        _repo.WriteFile("file.txt", "main change\n");
        _repo.RunGit("commit", "-am", "main change");
        _repo.RunGit("merge", "feature");
        var merged = _repo.ReadFile("file.txt");

        var discardResult = await _service.DiscardAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["file.txt"]),
            2,
            CancellationToken.None);

        Assert.False(discardResult.Success);
        Assert.StartsWith("file.txt: This file has a conflict.", discardResult.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("<<<<<<<", merged, StringComparison.Ordinal);
        Assert.Equal(merged, _repo.ReadFile("file.txt"));
    }

    [Fact]
    public async Task Discard_rejects_path_traversal()
    {
        _repo.CommitInitial();

        var discardResult = await _service.DiscardAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["../outside.txt"]),
            2,
            CancellationToken.None);

        Assert.False(discardResult.Success);
        Assert.Equal("InvalidPath", discardResult.ErrorCode);
    }

    [Fact]
    public async Task Commit_staged_creates_a_commit_and_clears_staged_changes()
    {
        _repo.CommitInitial("file.txt", "original\n");
        _repo.WriteFile("file.txt", "changed\n");
        _repo.RunGit("add", "file.txt");

        var commitResult = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("Update file.txt", StageAllFirst: false),
            2,
            CancellationToken.None);

        Assert.True(commitResult.Success);
        Assert.False(string.IsNullOrWhiteSpace(commitResult.CommitSha));
        Assert.Empty(commitResult.Snapshot!.Changes);
    }

    [Fact]
    public async Task Commit_all_with_dirty_submodule_content_fails_at_once_naming_the_submodule()
    {
        using var inner = new TempGitRepositoryFixture();
        inner.CommitInitial("inner.txt", "inner\n");

        _repo.CommitInitial("tracked.txt", "original\n");
        var add = _repo.RunGit("-c", "protocol.file.allow=always", "submodule", "add", inner.RepositoryPath, "sub");
        Assert.Equal(0, add.ExitCode);
        _repo.RunGit("commit", "-m", "Add submodule");

        // Content inside the submodule: the parent cannot stage it, so it never settles.
        _repo.WriteFile("sub/untracked-inside.txt", "dirty\n");
        _repo.WriteFile("tracked.txt", "changed\n");

        var result = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("Commit all", StageAllFirst: true),
            2,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("StageFailed", result.ErrorCode);
        Assert.Contains("Submodule sub", result.ErrorMessage);
        Assert.DoesNotContain("still had unstaged", result.ErrorMessage);
    }

    [Fact]
    public async Task Commit_all_stages_a_submodule_that_only_has_a_new_commit()
    {
        using var inner = new TempGitRepositoryFixture();
        inner.CommitInitial("inner.txt", "inner\n");

        _repo.CommitInitial("tracked.txt", "original\n");
        _repo.RunGit("-c", "protocol.file.allow=always", "submodule", "add", inner.RepositoryPath, "sub");
        _repo.RunGit("commit", "-m", "Add submodule");

        // Advance the submodule's own HEAD (a new commit, nothing left dirty inside it).
        var subPath = Path.Combine(_repo.RepositoryPath, "sub");
        File.WriteAllText(Path.Combine(subPath, "inner.txt"), "moved on\n");
        RunGitIn(subPath, "add", "--all");
        RunGitIn(subPath, "-c", "user.name=T", "-c", "user.email=t@example.com", "commit", "-m", "Advance");

        var result = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("Bump submodule", StageAllFirst: true),
            2,
            CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
    }

    private static void RunGitIn(string workingDirectory, params string[] args)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task Commit_all_stages_everything_then_commits()
    {
        _repo.CommitInitial("tracked.txt", "original\n");
        _repo.WriteFile("tracked.txt", "changed\n");
        _repo.WriteFile("untracked.txt", "new\n");

        var commitResult = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("Commit everything", StageAllFirst: true),
            2,
            CancellationToken.None);

        Assert.True(commitResult.Success);
        Assert.Empty(commitResult.Snapshot!.Changes);

        Assert.Equal("changed\n", _repo.ReadFile("tracked.txt"));
        Assert.Equal("new\n", _repo.ReadFile("untracked.txt"));
    }

    [Fact]
    public async Task Commit_all_with_one_staged_and_many_unstaged_commits_everything()
    {
        _repo.CommitInitial("staged.txt", "s0\n");
        _repo.WriteFile("a.txt", "a0\n");
        _repo.WriteFile("b.txt", "b0\n");
        _repo.RunGit("add", "a.txt", "b.txt", "staged.txt");
        _repo.RunGit("commit", "-m", "base");

        _repo.WriteFile("staged.txt", "s1\n");
        _repo.RunGit("add", "staged.txt");
        _repo.WriteFile("a.txt", "a1\n");
        _repo.WriteFile("b.txt", "b1\n");
        _repo.WriteFile("untracked.txt", "u1\n");

        var commitResult = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("Commit all mixed", StageAllFirst: true),
            2,
            CancellationToken.None);

        Assert.True(commitResult.Success);
        Assert.Empty(commitResult.Snapshot!.Changes);
        Assert.Equal("s1\n", _repo.ReadFile("staged.txt"));
        Assert.Equal("a1\n", _repo.ReadFile("a.txt"));
        Assert.Equal("b1\n", _repo.ReadFile("b.txt"));
        Assert.Equal("u1\n", _repo.ReadFile("untracked.txt"));
    }

    [Fact]
    public async Task Commit_all_with_many_files_stages_and_commits_everything()
    {
        _repo.CommitInitial("seed.txt", "seed\n");

        const int fileCount = 184;
        for (var i = 0; i < fileCount; i++)
        {
            _repo.WriteFile($"bulk/file-{i:D3}.txt", $"content-{i}\n");
        }

        // One file already staged must not shrink Commit All to staged-only.
        _repo.RunGit("add", "bulk/file-000.txt");

        var commitResult = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("Commit all 184 files", StageAllFirst: true),
            2,
            CancellationToken.None);

        Assert.True(commitResult.Success, commitResult.ErrorMessage);
        Assert.Empty(commitResult.Snapshot!.Changes);

        var (lsExit, lsOut, _) = _repo.RunGit("ls-files", "bulk");
        Assert.Equal(0, lsExit);
        var tracked = (lsOut ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(fileCount, tracked.Length);
    }

    [Fact]
    public async Task Commit_staged_with_one_staged_and_many_unstaged_commits_only_staged()
    {
        _repo.CommitInitial("staged.txt", "s0\n");
        _repo.WriteFile("a.txt", "a0\n");
        _repo.WriteFile("b.txt", "b0\n");
        _repo.RunGit("add", "a.txt", "b.txt", "staged.txt");
        _repo.RunGit("commit", "-m", "base");

        _repo.WriteFile("staged.txt", "s1\n");
        _repo.RunGit("add", "staged.txt");
        _repo.WriteFile("a.txt", "a1\n");
        _repo.WriteFile("b.txt", "b1\n");
        _repo.WriteFile("untracked.txt", "u1\n");

        var commitResult = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("Commit staged only", StageAllFirst: false),
            2,
            CancellationToken.None);

        Assert.True(commitResult.Success);
        Assert.NotNull(commitResult.Snapshot);
        Assert.Contains(commitResult.Snapshot.Changes, c => c.Path == "a.txt");
        Assert.Contains(commitResult.Snapshot.Changes, c => c.Path == "b.txt");
        Assert.Contains(commitResult.Snapshot.Changes, c => c.Path == "untracked.txt");
        Assert.DoesNotContain(commitResult.Snapshot.Changes, c => c.Path == "staged.txt");
        Assert.Equal("s1\n", _repo.ReadFile("staged.txt"));
        Assert.Equal("a1\n", _repo.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Commit_on_unborn_branch_creates_the_first_commit()
    {
        _repo.WriteFile("first.txt", "hello\n");

        var commitResult = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("First commit", StageAllFirst: true),
            2,
            CancellationToken.None);

        Assert.True(commitResult.Success);
        Assert.False(commitResult.Snapshot!.IsUnbornBranch);
        Assert.NotNull(commitResult.Snapshot.HeadCommit);
    }

    [Fact]
    public async Task A_commit_in_a_worktree_returns_its_parent_through_the_command()
    {
        var root = Directory.CreateTempSubdirectory("graymoon-commit-parent-").FullName;
        try
        {
            var main = Path.Combine(root, "main");
            GitScenarios.CommittedRepository(main);
            var workspace = Path.Combine(root, "features");
            var worktree = Path.Combine(workspace, "repo");
            Directory.CreateDirectory(workspace);
            RunGitIn(main, "worktree", "add", "-q", "-b", "feature", worktree);
            var before = (await _service.GetStatusAsync(worktree, 1, CancellationToken.None)).Snapshot!.HeadCommit;
            File.WriteAllText(Path.Combine(worktree, "new.txt"), "new\n");
            var command = new GrayMoon.Worker.Commands.CommitGitChangesCommand(_service, new GitChangesSnapshotCache());

            var result = await command.ExecuteAsync(new GrayMoon.Worker.Jobs.Requests.CommitGitChangesRequest
            {
                WorkspaceRoot = root, WorkspaceName = "features", RepositoryName = "repo", CommitMessage = "Add new.txt", StageAllFirst = true,
            });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.NotNull(before);
            Assert.Equal(before, result.ParentSha);
            Assert.NotEqual(before, result.CommitSha);
        }
        finally
        {
            TestDirectory.Delete(root);
        }
    }

    [Fact]
    public async Task A_first_commit_has_no_parent()
    {
        _repo.WriteFile("first.txt", "hello\n");

        var result = await _service.CommitAsync(_repo.RepositoryPath, new GitCommitOperationRequest("First commit", StageAllFirst: true), 2, CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.CommitSha);
        Assert.Null(result.ParentSha);
    }

    /// <summary>The commits of the second parent are not the caller's, so no single parent may be reported.</summary>
    [Fact]
    public async Task A_commit_that_ends_a_merge_reports_no_parent()
    {
        _repo.CommitInitial();
        _repo.RunGit("checkout", "-b", "other");
        _repo.WriteFile("other.txt", "other\n");
        _repo.RunGit("add", "--all");
        _repo.RunGit("commit", "-m", "Other");
        _repo.RunGit("checkout", "main");
        Assert.Equal(0, _repo.RunGit("merge", "--no-ff", "--no-commit", "other").ExitCode);

        var result = await _service.CommitAsync(_repo.RepositoryPath, new GitCommitOperationRequest("Merge other", StageAllFirst: false), 2, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(3, _repo.RunGit("rev-list", "--parents", "-n", "1", "HEAD").Stdout.Trim().Split(' ').Length);
        Assert.Null(result.ParentSha);
    }

    [Fact]
    public async Task Commit_with_nothing_staged_fails_with_stable_error_code()
    {
        _repo.CommitInitial();

        var commitResult = await _service.CommitAsync(
            _repo.RepositoryPath,
            new GitCommitOperationRequest("Nothing to commit", StageAllFirst: false),
            2,
            CancellationToken.None);

        Assert.False(commitResult.Success);
        Assert.Equal("NothingStaged", commitResult.ErrorCode);
    }

    [Fact]
    public async Task Stage_rejects_path_traversal()
    {
        _repo.CommitInitial();

        var stageResult = await _service.StageAsync(
            _repo.RepositoryPath,
            new GitStageOperationRequest(GitChangeOperationScope.ExplicitPaths, ["../outside.txt"]),
            2,
            CancellationToken.None);

        Assert.False(stageResult.Success);
        Assert.Equal("InvalidPath", stageResult.ErrorCode);
    }

    [Fact]
    public async Task GetDiff_unstaged_compares_index_to_working_tree()
    {
        _repo.CommitInitial("file.txt", "line one\n");
        _repo.WriteFile("file.txt", "line one\nline two\n");

        var diff = await _service.GetDiffAsync(
            _repo.RepositoryPath,
            new GitDiffRequest("file.txt", GitDiffComparison.Unstaged),
            CancellationToken.None);

        Assert.Equal(GitDiffContentState.Normal, diff.State);
        Assert.Equal("line one\n", diff.OriginalContent);
        Assert.Equal("line one\nline two\n", diff.ModifiedContent);
    }

    /// <summary>The hub refuses a message over 10 MiB and closes the connection. Each side is below its own limit here.</summary>
    [Theory]
    [InlineData(GitDiffComparison.Unstaged, "An ordinary line of text.\n", 4_900_000)]
    [InlineData(GitDiffComparison.Staged, "An ordinary line of text.\n", 4_900_000)]
    [InlineData(GitDiffComparison.Unstaged, "\u0001", 1_000_000)]
    [InlineData(GitDiffComparison.Staged, "\u0001", 1_000_000)]
    public async Task GetDiff_of_two_sides_that_do_not_fit_in_one_message_is_too_large(GitDiffComparison comparison, string line, int size)
    {
        var text = string.Concat(Enumerable.Repeat(line, size / line.Length));
        _repo.CommitInitial("file.txt", text);
        _repo.WriteFile("file.txt", text + "changed\n");
        if (comparison == GitDiffComparison.Staged)
            _repo.RunGit("add", "file.txt");

        var diff = await _service.GetDiffAsync(_repo.RepositoryPath, new GitDiffRequest("file.txt", comparison), CancellationToken.None);

        Assert.Equal((GitDiffContentState.TooLarge, null, null), (diff.State, diff.OriginalContent, diff.ModifiedContent));
        Assert.Equal((text.Length, text.Length + 8), (diff.OriginalSizeBytes, diff.ModifiedSizeBytes));
    }

    [Fact]
    public async Task GetDiff_still_shows_a_new_ordinary_text_of_almost_five_megabytes()
    {
        var text = string.Concat(Enumerable.Repeat("An ordinary line of text.\n", 4_900_000 / 26));
        _repo.CommitInitial("other.txt", "other\n");
        _repo.WriteFile("file.txt", text);

        var diff = await _service.GetDiffAsync(_repo.RepositoryPath, new GitDiffRequest("file.txt", GitDiffComparison.Unstaged), CancellationToken.None);

        Assert.Equal((GitDiffContentState.NewFile, text), (diff.State, diff.ModifiedContent));
    }

    [Fact]
    public async Task GetDiff_staged_compares_head_to_index()
    {
        _repo.CommitInitial("file.txt", "line one\n");
        _repo.WriteFile("file.txt", "line one\nline two\n");
        _repo.RunGit("add", "file.txt");

        var diff = await _service.GetDiffAsync(
            _repo.RepositoryPath,
            new GitDiffRequest("file.txt", GitDiffComparison.Staged),
            CancellationToken.None);

        Assert.Equal(GitDiffContentState.Normal, diff.State);
        Assert.Equal("line one\n", diff.OriginalContent);
        Assert.Equal("line one\nline two\n", diff.ModifiedContent);
    }

    [Fact]
    public async Task GetDiff_staged_compares_a_renamed_file_with_its_old_path()
    {
        _repo.CommitInitial("old.txt", "line one\n");
        _repo.RunGit("mv", "old.txt", "new.txt");

        var diff = await _service.GetDiffAsync(
            _repo.RepositoryPath,
            new GitDiffRequest("new.txt", GitDiffComparison.Staged, "old.txt"),
            CancellationToken.None);
        var outside = await _service.GetDiffAsync(
            _repo.RepositoryPath,
            new GitDiffRequest("new.txt", GitDiffComparison.Staged, "../old.txt"),
            CancellationToken.None);

        Assert.Equal((GitDiffContentState.Normal, "line one\n", "line one\n"), (diff.State, diff.OriginalContent, diff.ModifiedContent));
        Assert.Equal(GitDiffContentState.Error, outside.State);
    }

    [Fact]
    public async Task GetDiff_new_untracked_file_has_empty_original()
    {
        _repo.CommitInitial();
        _repo.WriteFile("new.txt", "brand new content\n");

        var diff = await _service.GetDiffAsync(
            _repo.RepositoryPath,
            new GitDiffRequest("new.txt", GitDiffComparison.Unstaged),
            CancellationToken.None);

        Assert.Equal(GitDiffContentState.NewFile, diff.State);
        Assert.Equal(string.Empty, diff.OriginalContent);
        Assert.Equal("brand new content\n", diff.ModifiedContent);
    }

    [Fact]
    public async Task GetDiff_deleted_file_has_empty_modified()
    {
        _repo.CommitInitial("file.txt", "content\n");
        _repo.DeleteFile("file.txt");

        var diff = await _service.GetDiffAsync(
            _repo.RepositoryPath,
            new GitDiffRequest("file.txt", GitDiffComparison.Unstaged),
            CancellationToken.None);

        Assert.Equal(GitDiffContentState.DeletedFile, diff.State);
        Assert.Equal("content\n", diff.OriginalContent);
        Assert.Equal(string.Empty, diff.ModifiedContent);
    }

    [Fact]
    public async Task GetDiff_rejects_path_traversal()
    {
        _repo.CommitInitial();

        var diff = await _service.GetDiffAsync(
            _repo.RepositoryPath,
            new GitDiffRequest("../outside.txt", GitDiffComparison.Unstaged),
            CancellationToken.None);

        Assert.Equal(GitDiffContentState.Error, diff.State);
        Assert.NotNull(diff.ErrorMessage);
    }
}
