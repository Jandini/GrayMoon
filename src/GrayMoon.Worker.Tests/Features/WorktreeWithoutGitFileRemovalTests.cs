using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// Removing a registered worktree whose folder is gone, empty, or has files but no <c>.git</c> file. Git started in such a
/// folder answers for the repository above it, here the worktree of the Workspace repository, so its changes or its merge
/// were reported as the ones of the worktree, and no removal could ever finish.
/// </summary>
public sealed class WorktreeWithoutGitFileRemovalTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("no-git-file");
    private readonly GitWorktreeService _worktrees = new WorktreeTestServices().Worktrees;
    private readonly RemoveGitWorktreeCommand _remove;
    private readonly string _above;
    private readonly string _main;
    private readonly string _worktree;

    public WorktreeWithoutGitFileRemovalTests()
    {
        _remove = new RemoveGitWorktreeCommand(_worktrees);
        _above = Path.Combine(_root, "features", "ABC-1");
        _main = Path.Combine(_root, "Api");
        _worktree = Path.Combine(_above, "Api");
        GitScenarios.CommittedRepository(_above);
        GitScenarios.CommittedRepository(_main);
        GitConfigTestSupport.Git(_main, $"worktree add -q -b ABC-1 \"{_worktree}\"");
    }

    public void Dispose() => TestDirectory.Delete(_root);

    public static TheoryData<string, bool> Above => new()
    {
        { "dirty", false }, { "dirty", true }, { "merge", false }, { "merge", true },
    };

    [Theory]
    [MemberData(nameof(Above))]
    public async Task An_empty_folder_is_removed_with_its_entry(string above, bool force)
    {
        PrepareAbove(above);
        TestDirectory.Delete(_worktree);
        Directory.CreateDirectory(Path.Combine(_worktree, "src", "deep"));

        var removed = await RemoveAsync(force);

        Assert.True(removed.Success, removed.ErrorMessage);
        Assert.False(Directory.Exists(_worktree));
        Assert.Null(await FindEntryAsync());
        Assert.Equal("ABC-1", removed.Branch);
        Assert.NotEmpty(GitConfigTestSupport.Git(_main, "rev-parse refs/heads/ABC-1"));
    }

    [Theory]
    [MemberData(nameof(Above))]
    public async Task Files_without_the_git_file_are_kept_and_named_for_what_they_are(string above, bool force)
    {
        PrepareAbove(above);
        File.Delete(Path.Combine(_worktree, ".git"));
        File.WriteAllText(Path.Combine(_worktree, "README.md"), "hours of work");

        var removed = await RemoveAsync(force);

        Assert.False(removed.Success);
        Assert.Equal("DisconnectedFolder", removed.ErrorCode);
        Assert.Equal("DisconnectedFolder", removed.FailureKind);
        Assert.DoesNotContain("again", removed.ErrorMessage);
        Assert.Equal("hours of work", File.ReadAllText(Path.Combine(_worktree, "README.md")));
        Assert.NotNull(await FindEntryAsync());
    }

    [Fact]
    public async Task An_empty_folder_that_a_program_has_open_keeps_its_entry()
    {
        if (!OperatingSystem.IsWindows())
            return; // Elsewhere the working folder of a program can be deleted.

        TestDirectory.Delete(_worktree);
        Directory.CreateDirectory(_worktree);
        using var program = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", ["/c", "set /p x="])
        {
            WorkingDirectory = _worktree, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        try
        {
            var refused = await RemoveAsync(force: false);

            Assert.False(refused.Success);
            Assert.Equal("PathInUse", refused.FailureKind);
            Assert.Contains(_worktree, refused.ErrorMessage);
            Assert.NotNull(await FindEntryAsync());
        }
        finally
        {
            program.StandardInput.Close();
            await program.WaitForExitAsync();
        }

        Assert.True((await RemoveAsync(force: false)).Success);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("files")]
    public async Task Commits_that_only_the_entry_holds_are_named_first(string folder)
    {
        GitConfigTestSupport.Git(_worktree, "checkout -q --detach");
        File.WriteAllText(Path.Combine(_worktree, "README.md"), "work\n");
        GitConfigTestSupport.Git(_worktree, "commit -q -am work");
        var lost = GitConfigTestSupport.Git(_worktree, "rev-parse HEAD").Trim();
        if (folder == "files")
            File.Delete(Path.Combine(_worktree, ".git"));
        else
            TestDirectory.Delete(_worktree);
        if (folder == "empty")
            Directory.CreateDirectory(_worktree);

        var removed = await RemoveAsync(force: true, head: lost);

        Assert.False(removed.Success);
        Assert.Equal("UnpreservedCommits", removed.ErrorCode);
        Assert.DoesNotContain("again", removed.ErrorMessage);
        Assert.NotNull(await FindEntryAsync());

        // The message has to work without a folder as well.
        var advised = System.Text.RegularExpressions.Regex.Match(removed.ErrorMessage!, @"\(git branch <name> ([0-9a-f]+)\)");
        Assert.True(advised.Success, removed.ErrorMessage);
        GitConfigTestSupport.Git(_main, $"branch rescued {advised.Groups[1].Value}");
        Assert.Equal(lost, GitConfigTestSupport.Git(_main, "rev-parse rescued").Trim());
        var again = await RemoveAsync(force: true, head: lost);
        Assert.Equal(folder != "files", again.Success);
    }

    [Fact]
    public async Task A_lock_is_read_from_the_entry_and_not_from_the_worktree_above()
    {
        // The Feature folder is a worktree itself, and somebody locked that one for another reason.
        var outer = Path.Combine(_root, "features", "ABC-2");
        GitConfigTestSupport.Git(_above, $"worktree add -q -b ABC-2 \"{outer}\"");
        GitConfigTestSupport.Git(_above, $"worktree lock --reason outer \"{outer}\"");
        var inner = Path.Combine(outer, "Api");
        GitConfigTestSupport.Git(_main, $"worktree add -q -b ABC-2 \"{inner}\"");
        GitConfigTestSupport.Git(_main, $"worktree lock --reason inner \"{inner}\"");
        File.Delete(Path.Combine(inner, ".git"));

        var plain = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest { MainRepositoryPath = _main, WorktreePath = inner });
        var unlocked = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest { MainRepositoryPath = _main, WorktreePath = inner, Unlock = true });

        Assert.Contains("inner", plain.ErrorMessage);
        Assert.Equal("DisconnectedFolder", unlocked.ErrorCode);
        Assert.Equal("inner", (await FindEntryAsync(inner))!.LockReason);
    }

    [Fact]
    public async Task A_repository_in_a_folder_that_lost_its_git_file_is_named_and_not_to_be_deleted()
    {
        File.Delete(Path.Combine(_worktree, ".git"));
        GitScenarios.CommittedRepository(Path.Combine(_worktree, "lib"));

        var removed = await RemoveAsync(force: true);

        Assert.Equal("NestedRepository", removed.ErrorCode);
        Assert.Contains("'lib'", removed.ErrorMessage);
        Assert.DoesNotContain("delete", removed.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("again", removed.ErrorMessage); // Roll back shows it too; the App says what to do next.
        Assert.True(File.Exists(Path.Combine(_worktree, "lib", "README.md")));
    }

    private void PrepareAbove(string state)
    {
        if (state == "dirty")
            File.WriteAllText(Path.Combine(_above, "README.md"), "changed above\n");
        else
            File.WriteAllText(Path.Combine(_above, ".git", "MERGE_HEAD"), GitConfigTestSupport.Git(_above, "rev-parse HEAD"));
    }

    private async Task<GitWorktreeInfo?> FindEntryAsync(string? path = null)
        => GitWorktreeOccupancy.FindByPath((await _worktrees.ListWorktreesAsync(_main, CancellationToken.None)).Worktrees, path ?? _worktree);

    private Task<RemoveGitWorktreeResponse> RemoveAsync(bool force, string? head = null)
        => _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = _main,
            WorktreePath = _worktree,
            Force = force,
            ExpectedHeadSha = head ?? GitConfigTestSupport.Git(_main, "rev-parse refs/heads/ABC-1").Trim(),
        });
}
