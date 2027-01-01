using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// A new Feature worktree is registered with <c>git worktree add --no-checkout</c> and filled by
/// <c>git checkout --progress</c>, whose progress output keeps it alive on the clone tier. Before this, the add wrote the
/// files itself in silence under the 60 s default timeout, so a repository whose checkout takes longer could never get a
/// Feature worktree.
/// </summary>
[Trait("Category", "Slow")]
public sealed class GitWorktreeCheckoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-wt-checkout-").FullName;
    private readonly RecordingCommandLine _commandLine = new(new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions())));
    private readonly GitCliRepositoryReader _reader;
    private readonly GitWorktreeService _worktrees;
    private readonly RepositoryAccess _access;
    private readonly CapturingLogger<GitWorktreeService> _log = new();

    /// <summary>The beginning of README.md in <see cref="GitScenarios.CommittedRepository"/>, as when its checkout was cut off.</summary>
    private const string HalfWritten = "x";

    public GitWorktreeCheckoutTests()
    {
        var services = new WorktreeTestServices(_commandLine, _log);
        _reader = services.Reader;
        _worktrees = services.Worktrees;
        _access = services.Access;
    }

    public void Dispose() => TestDirectory.Delete(_root);

    [Fact]
    public async Task Create_fills_the_worktree_with_a_progress_checkout_bounded_only_by_inactivity()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");

        var created = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head!, CancellationToken.None);

        Assert.True(created.Success, created.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));

        var add = Assert.Single(_commandLine.Calls, c => c.Arguments is ["worktree", "add", ..]);
        Assert.Contains("--no-checkout", add.Arguments);

        var checkout = Assert.Single(_commandLine.Calls, c => c.Arguments is ["checkout", ..]);
        Assert.Equal(["checkout", "--progress", "--force"], checkout.Arguments);
        Assert.Equal(Path.GetFullPath(worktreePath), checkout.WorkingDirectory);
        Assert.Equal(Timeout.InfiniteTimeSpan, checkout.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(180), checkout.IdleTimeout);

        var status = await _commandLine.RunAsync("git", ["status", "--porcelain"], worktreePath);
        Assert.Equal(0, status.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(status.Stdout), status.Stdout);
    }

    [Fact]
    public async Task Failed_checkout_removes_the_unfinished_worktree_and_its_new_branch_but_nothing_else()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);
        // Data the cleanup must not touch: another branch, and a worktree of an earlier Feature.
        Assert.Equal(0, (await _commandLine.RunAsync("git", ["branch", "keep"], mainPath)).ExitCode);
        var otherWorktree = Path.Combine(_root, "features", "OLD-1", "main");
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, otherWorktree, "OLD-1", head!, CancellationToken.None)).Success);

        _commandLine.FailCheckout = true;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        var failed = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head!, CancellationToken.None);

        Assert.False(failed.Success);
        Assert.Equal("CheckoutFailed", failed.ErrorCode);
        Assert.Contains("simulated checkout failure", failed.ErrorMessage);
        Assert.DoesNotContain("removing the unfinished worktree failed", failed.ErrorMessage);

        var (listOk, worktrees, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.True(listOk);
        Assert.Null(GitWorktreeOccupancy.FindByPath(worktrees, Path.GetFullPath(worktreePath)));
        Assert.NotNull(GitWorktreeOccupancy.FindByPath(worktrees, Path.GetFullPath(otherWorktree)));
        Assert.False(Directory.Exists(worktreePath));
        Assert.NotEqual(0, (await _commandLine.RunAsync("git", ["rev-parse", "--verify", "--quiet", "refs/heads/ABC-1"], mainPath)).ExitCode);
        Assert.Equal(0, (await _commandLine.RunAsync("git", ["rev-parse", "--verify", "--quiet", "refs/heads/keep"], mainPath)).ExitCode);
        Assert.True(File.Exists(Path.Combine(otherWorktree, "README.md")));
        Assert.True(File.Exists(Path.Combine(mainPath, "README.md")));

        // Nothing is left that would block or fool a retry.
        _commandLine.FailCheckout = false;
        var retried = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head!, CancellationToken.None);
        Assert.True(retried.Success, retried.ErrorMessage);
        Assert.False(retried.AlreadyExisted);
        Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));
    }

    [Fact]
    public async Task Failed_checkout_keeps_a_file_a_person_put_there_meanwhile_and_names_it()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        var notes = Path.Combine(worktreePath, "notes.txt");
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is ["checkout", ..])
                File.WriteAllText(notes, "mine");
        };

        var failed = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head!, CancellationToken.None);

        Assert.Equal("CheckoutFailed", failed.ErrorCode);
        Assert.Contains("notes.txt", failed.ErrorMessage);
        Assert.Equal("mine", File.ReadAllText(notes));
    }

    [Fact]
    public async Task Failed_checkout_of_a_detached_worktree_removes_the_worktree()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        _commandLine.FailCheckout = true;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        var failed = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, null, head!, CancellationToken.None);

        Assert.Equal("CheckoutFailed", failed.ErrorCode);
        var (_, worktrees, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.Null(GitWorktreeOccupancy.FindByPath(worktrees, Path.GetFullPath(worktreePath)));
        Assert.True(File.Exists(Path.Combine(mainPath, "README.md")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ABC-1")]
    public async Task Repair_recreates_a_worktree_that_a_killed_add_left_unfinished(string? branchName)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, branchName, head);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, branchName, head, CancellationToken.None);

        Assert.True(repaired.Success, repaired.ErrorMessage);
        Assert.False(repaired.AlreadyExisted);
        Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));
        Assert.NotEqual(HalfWritten, File.ReadAllText(Path.Combine(worktreePath, "README.md")));
        var status = await _commandLine.RunAsync("git", ["status", "--porcelain"], worktreePath);
        Assert.Equal(0, status.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(status.Stdout), status.Stdout);
        Assert.True(File.Exists(Path.Combine(mainPath, "README.md")));
    }

    [Fact]
    public async Task A_finished_worktree_is_still_reported_as_existing_and_left_alone()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None)).Success);
        File.WriteAllText(Path.Combine(worktreePath, "work.txt"), "user work");

        var again = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.True(again.Success);
        Assert.True(again.AlreadyExisted);
        Assert.Equal("user work", File.ReadAllText(Path.Combine(worktreePath, "work.txt")));
    }

    /// <summary>
    /// Only the names were compared: a repository file that somebody had edited in the unfinished folder was deleted without a word.
    /// </summary>
    [Theory]
    [InlineData("README.md", "appended", false)]
    [InlineData("a.win", "appended", false)]
    [InlineData("a.win", "same length", false)]
    [InlineData("a.win", "appended", true)]
    [InlineData("a.up", "beginning changed", false)]
    [InlineData("deep/\u00e9 '.dat", "last byte", false)]
    public async Task An_unfinished_worktree_with_an_edited_file_is_kept_until_the_file_is_moved_out(string name, string edit, bool isCutOffInTheAttributes)
    {
        var (mainPath, worktreePath, head, whole) = await LeaveCutOffWorktreeAsync(isCutOffInTheAttributes);
        var path = Path.Combine(worktreePath, name);
        var mine = whole[name].ToArray();
        mine = edit switch
        {
            "appended" => [.. mine, .. "mine\n"u8],
            "beginning changed" => [.. "mine\n"u8, .. mine],
            "same length" => [.. mine[..^4], .. "me\r\n"u8],
            _ => [.. mine[..^1], (byte)(mine[^1] + 1)],
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, mine);

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("WorktreeUnfinished", refused.ErrorCode);
        Assert.Contains($"content that is not in the commit ('{name.Replace("'", "\\u0027")}')", refused.ErrorMessage);
        Assert.Equal(mine, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetDirectories(GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!, "graymoon-*"));

        // What the message says works.
        var movedOut = Path.Combine(_root, "mine");
        File.Move(path, movedOut);
        await AssertRepairedAsync(mainPath, worktreePath, head, whole);
        Assert.Equal(mine, File.ReadAllBytes(movedOut));
    }

    /// <summary>What the checkout was cut off in stops nothing: git writes the same beginning again, with its line endings and filters.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Files_that_were_written_whole_or_in_part_are_written_again(bool isCutOffInTheAttributes)
    {
        var (mainPath, worktreePath, head, whole) = await LeaveCutOffWorktreeAsync(isCutOffInTheAttributes);
        foreach (var (name, length) in new[] { ("README.md", 0), ("a.win", 501), ("a.up", 77), ("deep/\u00e9 '.dat", 90_000) })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(worktreePath, name))!);
            File.WriteAllBytes(Path.Combine(worktreePath, name), whole[name][..length]);
        }

        await AssertRepairedAsync(mainPath, worktreePath, head, whole);
    }

    [Theory]
    [InlineData("README.md", true)]
    [InlineData("mine.md", false)]
    public async Task A_link_is_compared_by_where_it_leads(string target, bool isRepaired)
    {
        if (OperatingSystem.IsWindows())
            return; // Git writes a plain file there unless links are allowed.

        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        File.CreateSymbolicLink(Path.Combine(mainPath, "link"), "README.md");
        GitConfigTestSupport.Git(mainPath, "add link");
        GitConfigTestSupport.Git(mainPath, "commit -q -m link");
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        File.CreateSymbolicLink(Path.Combine(worktreePath, "link"), target);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal(isRepaired, repaired.Success);
        Assert.Equal(target, new FileInfo(Path.Combine(worktreePath, "link")).LinkTarget);
        if (!isRepaired)
            Assert.Contains("'link'", repaired.ErrorMessage);
    }

    [Fact]
    public async Task Failed_checkout_keeps_a_repository_file_a_person_edited_meanwhile()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        var readme = Path.Combine(worktreePath, "README.md");
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is ["checkout", ..])
                File.WriteAllText(readme, "mine");
        };

        var failed = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("CheckoutFailed", failed.ErrorCode);
        Assert.Contains("'README.md'", failed.ErrorMessage);
        Assert.Equal("mine", File.ReadAllText(readme));
    }

    /// <summary>
    /// Git was asked with the name from the disk. It compares names exactly, finds nothing under that one, and says so with an empty
    /// answer and exit code 0: the edit counted as unchanged and was deleted.
    /// </summary>
    [Theory]
    [InlineData("src/b.cs", "Src/b.cs", "mine", false)]
    [InlineData("README.md", "readme.md", "mine", false)]
    [InlineData("src/b.cs", "Src/b.cs", "two", true)]
    [InlineData("src/b.cs", "Src/b.cs", "tw", true)]
    public async Task A_file_whose_name_has_another_case_on_disk_is_compared(string committedName, string nameOnDisk, string content, bool isRepaired)
    {
        if (!OperatingSystem.IsWindows())
            return; // There these are two different files.

        var (mainPath, worktreePath, head) = await LeaveUnfinishedWorktreeWithAsync(("Src/a.cs", "one"), ("src/b.cs", "two"));
        Directory.CreateDirectory(Path.Combine(worktreePath, "Src"));
        File.WriteAllText(Path.Combine(worktreePath, "Src", "a.cs"), "one");
        File.Delete(Path.Combine(worktreePath, committedName));
        var path = Path.Combine(worktreePath, nameOnDisk);
        File.WriteAllText(path, content);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal(isRepaired, repaired.Success);
        if (isRepaired)
        {
            Assert.Equal("two", File.ReadAllText(path));
            await AssertCleanOnAsync(worktreePath, "ABC-1", head);
            return;
        }

        Assert.Equal("WorktreeUnfinished", repaired.ErrorCode);
        Assert.Contains($"content that is not in the commit ('{nameOnDisk}')", repaired.ErrorMessage);
        Assert.Equal(content, File.ReadAllText(path));
    }

    /// <summary>Two files of the commit are one file on Windows: git can compare it with one of them at most.</summary>
    [Fact]
    public async Task A_file_that_two_names_of_the_commit_share_is_kept()
    {
        if (!OperatingSystem.IsWindows())
            return; // There these are two different files.

        var (mainPath, worktreePath, head) = await LeaveUnfinishedWorktreeWithAsync(("a.txt", "one"), ("A.txt", "two"));
        var path = Path.Combine(worktreePath, "a.txt");
        File.WriteAllText(path, "mine");

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("WorktreeUnfinished", refused.ErrorCode);
        Assert.Contains("could not compare ('a.txt')", refused.ErrorMessage);
        Assert.Equal("mine", File.ReadAllText(path));
    }

    /// <summary>
    /// Without <c>core.longpaths</c> git cannot look at the file: <c>git diff</c> writes that to stderr, leaves the file out of its
    /// list and exits with 0. Git cannot delete the file either, but it deleted everything else and dropped the entry of the worktree.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_whose_path_is_too_long_for_git_is_kept(bool isUndo)
    {
        if (!OperatingSystem.IsWindows())
            return; // There is no such limit there.

        var name = string.Concat(Enumerable.Repeat(new string('d', 60) + "/", 4)) + "a.txt";
        var (mainPath, worktreePath, head) = await LeaveUnfinishedWorktreeWithAsync((name, "one"));
        GitConfigTestSupport.Git(mainPath, "config core.longpaths false");
        if (isUndo)
            worktreePath = Path.Combine(_root, "features", "ABC-2", "main");
        var path = Path.Combine(worktreePath, name);
        void Write()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "mine");
        }

        // As when the setting could not be written before the checkout.
        if (isUndo)
        {
            _commandLine.FailCheckout = true;
            _commandLine.BeforeRun = arguments =>
            {
                if (arguments is not ["checkout", ..])
                    return;
                GitConfigTestSupport.Git(mainPath, "config core.longpaths false");
                Write();
            };
        }
        else
        {
            Write();
            // Another program holds the configuration, so the setting cannot be written.
            File.WriteAllText(Path.Combine(mainPath, ".git", "config.lock"), "");
        }

        var refused = await _worktrees.CreateWorktreeAsync(
            mainPath, worktreePath, isUndo ? "ABC-2" : "ABC-1", head, CancellationToken.None);

        Assert.Equal(isUndo ? "CheckoutFailed" : "WorktreeUnfinished", refused.ErrorCode);
        Assert.True(File.Exists(Path.Combine(worktreePath, ".git")), refused.ErrorMessage);
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Contains("could not be compared", refused.ErrorMessage);
    }

    /// <summary>The commit has a submodule there. Git leaves submodules out of a comparison when it is configured to.</summary>
    [Fact]
    public async Task A_file_in_the_place_of_a_submodule_is_kept_when_the_configuration_hides_submodules()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var pointer = GitConfigTestSupport.Git(mainPath, "rev-parse HEAD").Trim();
        GitConfigTestSupport.Git(mainPath, $"update-index --add --cacheinfo 160000,{pointer},lib");
        GitConfigTestSupport.Git(mainPath, "commit -q -m submodule");
        GitConfigTestSupport.Git(mainPath, "config diff.ignoreSubmodules all");
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        var lib = Path.Combine(worktreePath, "lib");
        File.WriteAllText(lib, "mine");

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("WorktreeUnfinished", refused.ErrorCode);
        Assert.Contains("'lib'", refused.ErrorMessage);
        Assert.Equal("mine", File.ReadAllText(lib));
    }

    /// <summary>The name reaches the Worker with a replacement character, so git cannot be asked what belongs into the file.</summary>
    [Fact]
    public async Task A_file_whose_name_is_not_valid_text_is_kept()
    {
        if (!OperatingSystem.IsLinux())
            return; // Every name is valid text on Windows.

        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        Shell(mainPath, "printf one > \"$(printf 'b\\377')\"");
        GitConfigTestSupport.Git(mainPath, "add .");
        GitConfigTestSupport.Git(mainPath, "commit -q -m name");
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        Shell(worktreePath, "printf mine > \"$(printf 'b\\377')\"");

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("WorktreeUnfinished", refused.ErrorCode);
        Assert.Contains("could not be compared", refused.ErrorMessage);
        Assert.Equal("mine", Shell(worktreePath, "cat b*"));
    }

    /// <summary>The other file of the pair is one of the commit, unchanged, and would have answered for both.</summary>
    [Fact]
    public async Task Two_files_whose_names_read_the_same_are_kept()
    {
        if (!OperatingSystem.IsLinux())
            return; // Every name is valid text on Windows.

        var (mainPath, worktreePath, head) = await LeaveUnfinishedWorktreeWithAsync(("b\ufffd", "one"));
        File.WriteAllText(Path.Combine(worktreePath, "b\ufffd"), "one");
        Shell(worktreePath, "printf mine > \"$(printf 'b\\377')\"");

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("WorktreeUnfinished", refused.ErrorCode);
        Assert.Contains("Two files have a name that reads", refused.ErrorMessage);
        Assert.Equal("mine", Shell(worktreePath, "cat \"$(printf 'b\\377')\""));
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_is_kept()
    {
        if (!OperatingSystem.IsWindows())
            return; // The tests can run as root there, which reads everything.

        var (mainPath, worktreePath, head) = await LeaveUnfinishedWorktreeWithAsync(("deep/a.txt", "one"));
        var deep = Directory.CreateDirectory(Path.Combine(worktreePath, "deep"));
        var path = Path.Combine(deep.FullName, "a.txt");
        File.WriteAllText(path, "mine");
        var rule = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        var access = deep.GetAccessControl();
        access.AddAccessRule(rule);
        deep.SetAccessControl(access);
        try
        {
            var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

            Assert.Equal("WorktreeUnfinished", refused.ErrorCode);
            Assert.Contains("could not be compared", refused.ErrorMessage);
        }
        finally
        {
            access.RemoveAccessRule(rule);
            deep.SetAccessControl(access);
        }

        Assert.Equal("mine", File.ReadAllText(path));
    }

    /// <summary>
    /// Comparing takes longer the larger the repository is. What a person writes after git has looked at a file, or right before
    /// the delete, was not seen.
    /// </summary>
    [Theory]
    [InlineData("checkout-index", "b.win", "changed")]
    [InlineData("checkout-index", "b.win", "same length")]
    [InlineData("checkout-index", "notes.txt", "new")]
    [InlineData("unlock", "b.win", "changed")]
    [InlineData("unlock", "b.win", "moved")]
    [InlineData("unlock", "deep/notes.txt", "new")]
    public async Task A_file_that_changes_while_an_unfinished_worktree_is_checked_is_kept(string during, string name, string change)
    {
        var (mainPath, worktreePath, head, whole) = await LeaveCutOffWorktreeAsync(isCutOffInTheAttributes: false);
        var path = Path.Combine(worktreePath, name);
        var content = change == "same length" ? [.. whole[name][..^4], .. "me\r\n"u8] : "mine"u8.ToArray();
        _commandLine.BeforeRun = arguments =>
        {
            if (!arguments.Contains(during))
                return;
            _commandLine.BeforeRun = null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (change == "moved")
                File.Move(path, Path.Combine(_root, "moved"));
            else
                File.WriteAllBytes(path, content);
        };

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Null(_commandLine.BeforeRun);
        Assert.Equal("WorktreeUnfinished", refused.ErrorCode);
        Assert.Contains($"changed while it was checked ('{name}')", refused.ErrorMessage);
        Assert.Equal(HalfWritten, File.ReadAllText(Path.Combine(worktreePath, "README.md")));
        if (change != "moved")
            Assert.Equal(content, File.ReadAllBytes(path));
        // Still protected and still known as unfinished.
        Assert.Equal("initializing", File.ReadAllText(Path.Combine(GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!, "locked")).Trim());

        if (change == "new")
            File.Delete(path);
        else
            File.WriteAllBytes(path, whole[name]);
        await AssertRepairedAsync(mainPath, worktreePath, head, whole);
    }

    [Fact]
    public async Task Failed_checkout_keeps_a_file_a_person_writes_while_the_files_are_compared()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        var notes = Path.Combine(worktreePath, "notes.txt");
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is ["checkout", ..])
                File.WriteAllText(Path.Combine(worktreePath, "README.md"), HalfWritten);
            else if (arguments.Contains("checkout-index"))
                File.WriteAllText(notes, "mine");
        };

        var failed = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("CheckoutFailed", failed.ErrorCode);
        Assert.Contains("'notes.txt'", failed.ErrorMessage);
        Assert.Equal("mine", File.ReadAllText(notes));
    }

    private static string Shell(string folder, string script)
    {
        var start = new System.Diagnostics.ProcessStartInfo("sh", ["-c", script]) { WorkingDirectory = folder, RedirectStandardOutput = true };
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    /// <summary>The files go into the commit through the index: on Windows two of them can be one file on disk.</summary>
    private async Task<(string MainPath, string WorktreePath, string Head)> LeaveUnfinishedWorktreeWithAsync(params (string Name, string Content)[] files)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        foreach (var (name, content) in files)
        {
            File.WriteAllText(Path.Combine(_root, "content"), content);
            var blob = GitConfigTestSupport.Git(mainPath, "hash-object -w ../content").Trim();
            GitConfigTestSupport.Git(mainPath, $"-c core.ignorecase=false update-index --add --cacheinfo 100644,{blob},{name}");
        }

        GitConfigTestSupport.Git(mainPath, "commit -q -m files");
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        Assert.All(files, f => Assert.Contains(f.Name, GitConfigTestSupport.Git(mainPath, "ls-tree -r -z --name-only HEAD").Split('\0')));
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        return (mainPath, worktreePath, head);
    }

    /// <summary>With line endings, a filter, binary content and more than one buffer. Every file is there except the ones a test writes itself.</summary>
    private async Task<(string MainPath, string WorktreePath, string Head, Dictionary<string, byte[]> Whole)> LeaveCutOffWorktreeAsync(bool isCutOffInTheAttributes)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var lines = string.Concat(Enumerable.Range(0, 200).Select(i => $"line {i}\n"));
        File.WriteAllText(Path.Combine(mainPath, ".gitattributes"), "*.win text eol=crlf\n*.up filter=up -text\n*.dat -text\n");
        File.WriteAllText(Path.Combine(mainPath, "a.win"), lines);
        File.WriteAllText(Path.Combine(mainPath, "b.win"), lines);
        File.WriteAllText(Path.Combine(mainPath, "a.up"), lines);
        Directory.CreateDirectory(Path.Combine(mainPath, "deep"));
        File.WriteAllBytes(Path.Combine(mainPath, "deep", "\u00e9 '.dat"), [.. Enumerable.Range(0, 200_000).Select(i => (byte)(i * 7 / 3))]);
        GitConfigTestSupport.Git(mainPath, "config filter.up.smudge \"tr a-z A-Z\"");
        GitConfigTestSupport.Git(mainPath, "config filter.up.clean \"tr A-Z a-z\"");
        GitConfigTestSupport.Git(mainPath, "add .");
        GitConfigTestSupport.Git(mainPath, "commit -q -m files");
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;

        var finished = Path.Combine(_root, "features", "whole", "main");
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, finished, "whole", head, CancellationToken.None)).Success);
        var whole = Directory.GetFiles(finished, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != ".git")
            .ToDictionary(f => Path.GetRelativePath(finished, f).Replace('\\', '/'), File.ReadAllBytes);
        Assert.StartsWith("LINE 0", System.Text.Encoding.ASCII.GetString(whole["a.up"]));
        Assert.Contains("\r\n", System.Text.Encoding.ASCII.GetString(whole["a.win"]));

        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        File.WriteAllBytes(Path.Combine(worktreePath, ".gitattributes"), isCutOffInTheAttributes ? whole[".gitattributes"][..9] : whole[".gitattributes"]);
        File.WriteAllBytes(Path.Combine(worktreePath, "b.win"), whole["b.win"]);
        return (mainPath, worktreePath, head, whole);
    }

    private async Task AssertRepairedAsync(string mainPath, string worktreePath, string head, Dictionary<string, byte[]> whole)
    {
        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        Assert.True(repaired.Success, repaired.ErrorMessage);
        Assert.False(repaired.AlreadyExisted);
        Assert.All(whole, f => Assert.Equal(f.Value, File.ReadAllBytes(Path.Combine(worktreePath, f.Key))));
        await AssertCleanOnAsync(worktreePath, "ABC-1", head);
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("deep/er/notes \u00e9.txt")]
    public async Task An_unfinished_worktree_that_holds_a_file_of_a_person_is_kept(string name)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        var notes = Path.Combine(worktreePath, name);
        Directory.CreateDirectory(Path.GetDirectoryName(notes)!);
        File.WriteAllText(notes, "mine");

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.False(repaired.Success);
        Assert.Equal("WorktreeUnfinished", repaired.ErrorCode);
        Assert.Contains(Path.GetFileName(notes), repaired.ErrorMessage);
        Assert.Equal("mine", File.ReadAllText(notes));
    }

    [Theory]
    [InlineData("mine, do not touch")]
    [InlineData("")]
    public async Task An_unfinished_worktree_that_a_person_locked_is_kept(string reason)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        // Cut off during our own checkout, where git holds no lock, and locked by a person since then.
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!;
        File.WriteAllText(Path.Combine(gitDir, "graymoon-create-unfinished"), "");
        var lockFile = Path.Combine(gitDir, "locked");
        File.WriteAllText(lockFile, reason);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.False(repaired.Success);
        Assert.Equal("WorktreeUnfinished", repaired.ErrorCode);
        Assert.Contains("locked", repaired.ErrorMessage);
        Assert.Equal(reason, File.ReadAllText(lockFile));
        Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));
    }

    [Fact]
    public async Task A_worktree_that_is_finished_while_the_cleanup_waits_for_the_folder_is_kept()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!;
        // The second inventory is the one the removal reads once it holds the folder.
        var lists = 0;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is ["worktree", "list", ..] && ++lists == 2)
            {
                File.Delete(Path.Combine(gitDir, "index.lock"));
                GitConfigTestSupport.Git(worktreePath, "reset --hard");
            }
        };

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.False(repaired.Success);
        Assert.Equal("WorktreeUnfinished", repaired.ErrorCode);
        Assert.True(File.Exists(Path.Combine(gitDir, "index")));
        Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));
    }

    [Fact]
    public async Task Unfinished_worktree_whose_branch_has_moved_is_created_again_on_that_branch()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        var moved = (await _commandLine.RunAsync("git", ["commit-tree", "-p", head, "-m", "work", $"{head}^{{tree}}"], mainPath)).Stdout!.Trim();
        Assert.Equal(0, (await _commandLine.RunAsync("git", ["update-ref", "refs/heads/ABC-1", moved], mainPath)).ExitCode);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.True(repaired.Success, repaired.ErrorMessage);
        Assert.False(repaired.AlreadyExisted);
        await AssertCleanOnAsync(worktreePath, "ABC-1", moved);
    }

    public enum Folder { Missing, Empty, OnlyEmptyFolders }

    /// <summary>Git keeps the registration of a worktree whose folder somebody deleted; Create reported it as existing.</summary>
    [Theory]
    [InlineData(Folder.Missing, "ABC-1", false)]
    [InlineData(Folder.Missing, "ABC-1", true)]
    [InlineData(Folder.Missing, null, false)]
    [InlineData(Folder.Empty, "ABC-1", false)]
    [InlineData(Folder.Empty, "ABC-1", true)]
    [InlineData(Folder.Empty, null, false)]
    [InlineData(Folder.OnlyEmptyFolders, "ABC-1", true)]
    public async Task A_registered_worktree_without_its_folder_is_created_again_with_its_commits(Folder folder, string? branchName, bool hasCommits)
    {
        // Below the main repository, as when the Workspace itself is one: git asked in an empty folder answers for it.
        var (mainPath, worktreePath, head) = await CreateFinishedAsync(branchName, belowMain: true);
        var tip = hasCommits ? await CommitAsync(worktreePath) : head;
        var other = Path.Combine(_root, "features", "gone", "main");
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, other, "gone", head, CancellationToken.None)).Success);
        TestDirectory.Delete(other);
        Empty(worktreePath, folder);

        var inspected = await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", branchName, CancellationToken.None);
        Assert.True(inspected is { IsRegistered: true, IsFinished: false, HeadSha: null, Branch: null });
        Assert.Equal(folder != Folder.Missing, inspected.Exists);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, branchName, head, CancellationToken.None);

        Assert.True(repaired.Success, repaired.ErrorMessage);
        Assert.False(repaired.AlreadyExisted);
        await AssertCleanOnAsync(worktreePath, branchName, tip);
        inspected = await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", branchName, CancellationToken.None);
        Assert.True(inspected is { IsRegistered: true, Exists: true, IsFinished: true });
        var (_, all, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.NotNull(GitWorktreeOccupancy.FindByPath(all, other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_registered_folder_with_files_but_without_its_git_file_is_kept(bool isARepositoryOfItsOwn)
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1", belowMain: true);
        File.WriteAllText(Path.Combine(worktreePath, "README.md"), "hours of work");
        File.Delete(Path.Combine(worktreePath, ".git"));
        if (isARepositoryOfItsOwn)
        {
            GitConfigTestSupport.Git(worktreePath, "init -q");
            GitConfigTestSupport.Git(worktreePath, "add .");
        }

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.False(repaired.Success);
        Assert.Equal("DisconnectedFolder", repaired.ErrorCode);
        Assert.Contains($"'{worktreePath}'", repaired.ErrorMessage);
        Assert.Contains("no longer connected to its repository", repaired.ErrorMessage);
        Assert.DoesNotContain("Remove", repaired.ErrorMessage);
        Assert.Equal("hours of work", File.ReadAllText(Path.Combine(worktreePath, "README.md")));
        var inspected = await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", "ABC-1", CancellationToken.None);
        Assert.True(inspected is { IsRegistered: true, Exists: true, IsFinished: false, HeadSha: null, IsDirty: null });
        Assert.False(string.IsNullOrWhiteSpace(inspected.Error));

        // What the message says works.
        TestDirectory.Delete(worktreePath);
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None)).Success);
        await AssertCleanOnAsync(worktreePath, "ABC-1", head);
    }

    /// <summary>
    /// The Feature folder is the worktree of the Workspace repository, and the worktrees of the other repositories are in it.
    /// Deleting it because its <c>.git</c> file is lost would delete all their work.
    /// </summary>
    [Fact]
    public async Task A_folder_without_its_git_file_that_holds_other_worktrees_is_never_to_be_deleted()
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        var api = Path.Combine(_root, "Api");
        GitScenarios.CommittedRepository(api);
        var inside = Path.Combine(worktreePath, "Api");
        Assert.True((await _worktrees.CreateWorktreeAsync(
            api, inside, "ABC-1", (await _reader.GetHeadCommitAsync(api, CancellationToken.None))!, CancellationToken.None)).Success);
        File.WriteAllText(Path.Combine(inside, "README.md"), "hours of work");
        File.Delete(Path.Combine(worktreePath, ".git"));

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("DisconnectedFolder", refused.ErrorCode);
        Assert.Contains("'Api'", refused.ErrorMessage);
        Assert.DoesNotContain("delete it", refused.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(mainPath, refused.ErrorMessage);

        GitConfigTestSupport.Git(mainPath, AdvisedCommand(refused.ErrorMessage!));
        var again = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        Assert.True(again is { Success: true, AlreadyExisted: true }, again.ErrorMessage);
        Assert.Equal("hours of work", File.ReadAllText(Path.Combine(inside, "README.md")));
        Assert.Equal("M README.md", GitConfigTestSupport.Git(inside, "status --porcelain").Trim());
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("gone")]
    public async Task A_link_in_place_of_the_folder_is_kept_and_named(string target)
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        TestDirectory.Delete(worktreePath);
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        if (OperatingSystem.IsWindows())
            Assert.Equal(0, (await _commandLine.RunAsync("cmd", ["/c", "mklink", "/J", worktreePath, elsewhere])).ExitCode); // Needs no privilege.
        else
            Directory.CreateSymbolicLink(worktreePath, elsewhere);
        if (target == "gone")
            Directory.Delete(elsewhere);

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        var removed = await _worktrees.RemoveWorktreeAsync(mainPath, worktreePath, force: false, CancellationToken.None);

        Assert.Equal("DisconnectedFolder", refused.ErrorCode);
        Assert.Contains("link", refused.ErrorMessage);
        Assert.Contains(elsewhere, refused.ErrorMessage);
        Assert.Equal("DisconnectedFolder", removed.ErrorCode);
        Assert.Contains("link", removed.ErrorMessage);
        Assert.DoesNotContain("again", removed.ErrorMessage);
        Assert.NotNull(new DirectoryInfo(worktreePath).LinkTarget);
        var (_, all, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.NotNull(GitWorktreeOccupancy.FindByPath(all, worktreePath));
        if (OperatingSystem.IsWindows())
            Directory.Delete(worktreePath);
        else
            File.Delete(worktreePath); // A link without its target is no folder there.
    }

    /// <summary>
    /// The <c>.git</c> file of a folder that a person renamed still leads to the entry of the old path, with everything that is
    /// staged. A new worktree at the old path takes over that entry (measured with git 2.55), and then both folders use it.
    /// </summary>
    [Theory]
    [InlineData("repository folder")]
    [InlineData("Feature folder")]
    public async Task An_entry_that_a_renamed_folder_still_uses_is_not_replaced(string renamed)
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        File.WriteAllText(Path.Combine(worktreePath, "staged.txt"), "s\n");
        GitConfigTestSupport.Git(worktreePath, "add staged.txt");
        var featureRoot = Path.GetDirectoryName(worktreePath)!;
        var moved = renamed == "Feature folder" ? Path.Combine(featureRoot + "-old", "main") : worktreePath + "-old";
        if (renamed == "Feature folder")
            Directory.Move(featureRoot, featureRoot + "-old");
        else
            Directory.Move(worktreePath, moved);

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("WorktreeMoved", refused.ErrorCode);
        Assert.Contains($"moved or copied to '{moved}'", refused.ErrorMessage);
        Assert.False(Directory.Exists(worktreePath));

        // A removal would take the entry, and with it the only way to what is staged there.
        var kept = await new RemoveGitWorktreeCommand(_worktrees).ExecuteAsync(
            new RemoveGitWorktreeRequest { MainRepositoryPath = mainPath, WorktreePath = worktreePath });
        Assert.Equal("WorktreeMoved", kept.ErrorCode);
        Assert.Equal("GitRefusal", kept.FailureKind);
        Assert.Contains($"moved or copied to '{moved}'", kept.ErrorMessage);
        Assert.DoesNotContain("again", kept.ErrorMessage);
        Assert.Equal("A  staged.txt", GitConfigTestSupport.Git(moved, "status --porcelain").Trim());
    }

    /// <summary>
    /// Moving the folder back puts it where the removal deletes it, with its ignored files. A person who renamed or copied it to
    /// keep it needs a way that leaves it where it is.
    /// </summary>
    [Theory]
    [InlineData("repository folder")]
    [InlineData("Feature folder")]
    public async Task A_renamed_folder_can_be_kept_as_the_refusal_of_a_removal_says(string renamed)
    {
        var (mainPath, worktreePath, _) = await CreateFinishedAsync("ABC-1");
        var featureRoot = Path.GetDirectoryName(worktreePath)!;
        GitConfigTestSupport.Git(worktreePath, "checkout -q --detach");
        var lost = await CommitAsync(worktreePath);
        GitConfigTestSupport.Git(worktreePath, "checkout -q ABC-1");
        File.WriteAllText(Path.Combine(worktreePath, ".gitignore"), "*.local\n");
        File.WriteAllText(Path.Combine(worktreePath, "staged.txt"), "s\n");
        GitConfigTestSupport.Git(worktreePath, "add .gitignore staged.txt");
        File.WriteAllText(Path.Combine(worktreePath, "settings.local"), "mine");
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!;
        var moved = renamed == "Feature folder" ? Path.Combine(featureRoot + "-old", "main") : worktreePath + "-old";
        if (renamed == "Feature folder")
            Directory.Move(featureRoot, featureRoot + "-old");
        else
            Directory.Move(worktreePath, moved);

        var refused = await RemoveAsync();
        Assert.Equal("WorktreeMoved", refused.ErrorCode);
        Assert.Contains("Move it back if it may be deleted with the Feature.", refused.ErrorMessage);
        Assert.EndsWith("To keep it, first commit or copy what is staged there, then delete its '.git' file and move it out of the Feature folder if it is in there.", refused.ErrorMessage);

        // Without the entry nothing would hold this commit, whichever way the person takes.
        var attached = File.ReadAllText(Path.Combine(gitDir, "HEAD"));
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), lost + "\n");
        Assert.Equal("UnpreservedCommits", (await RemoveAsync()).ErrorCode);
        File.Delete(Path.Combine(moved, ".git"));
        Assert.Equal("UnpreservedCommits", (await RemoveAsync()).ErrorCode);
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), attached);

        var removed = await RemoveAsync();

        Assert.True(removed.Success, removed.ErrorMessage);
        Assert.False(Directory.Exists(gitDir));
        Assert.Equal("s\n", File.ReadAllText(Path.Combine(moved, "staged.txt")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(moved, "settings.local")));
        Assert.True(File.Exists(Path.Combine(moved, "README.md")));

        Task<RemoveGitWorktreeResponse> RemoveAsync() => new RemoveGitWorktreeCommand(_worktrees).ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath, WorktreePath = worktreePath, FeatureRootPath = featureRoot, FeatureStorageRoot = Path.GetDirectoryName(featureRoot),
        });
    }

    /// <summary>Git follows a symbolic ref: without <c>--no-deref</c> the branch it points to is deleted and the ref stays.</summary>
    [Fact]
    public async Task Undoing_a_create_never_deletes_a_branch_that_its_own_one_points_to()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        GitConfigTestSupport.Git(mainPath, "branch other");
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is ["checkout", ..])
                GitConfigTestSupport.Git(mainPath, "symbolic-ref refs/heads/ABC-1 refs/heads/other");
        };

        var failed = await _worktrees.CreateWorktreeAsync(mainPath, Path.Combine(_root, "features", "ABC-1", "main"), "ABC-1", head, CancellationToken.None);

        Assert.Equal("CheckoutFailed", failed.ErrorCode);
        Assert.Equal(head, GitConfigTestSupport.Git(mainPath, "rev-parse --verify --quiet refs/heads/other", allowFailure: true).Trim());
        Assert.True(File.Exists(Path.Combine(mainPath, ".git", "logs", "refs", "heads", "other")));
        Assert.Equal("", GitConfigTestSupport.Git(mainPath, "for-each-ref refs/heads/ABC-1").Trim());
    }

    /// <summary>What refuses the create is found before the unfinished worktree goes; else its branch would stay without an entry.</summary>
    [Theory]
    [InlineData("claimed folder", "PathUnderRemoval")]
    [InlineData("checked out", "BranchOccupied")]
    [InlineData("bisect", "BranchOccupied")]
    public async Task An_unfinished_worktree_stays_when_it_cannot_be_created_again(string obstacle, string expected)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var featureRoot = Path.Combine(_root, "features", "ABC-1");
        var worktreePath = Path.Combine(featureRoot, "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        if (obstacle == "checked out")
            GitConfigTestSupport.Git(mainPath, "checkout -q --ignore-other-worktrees ABC-1");
        else if (obstacle == "bisect")
            File.WriteAllText(Path.Combine(mainPath, ".git", "BISECT_START"), "ABC-1\n");

        using (obstacle == "claimed folder" ? await _access.AcquireExclusiveAsync([featureRoot], CancellationToken.None) : null)
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, patience.Token);
            Assert.Equal(expected, refused.ErrorCode);
        }

        Assert.Equal(HalfWritten, File.ReadAllText(Path.Combine(worktreePath, "README.md")));
        var (_, all, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.NotNull(GitWorktreeOccupancy.FindByPath(all, worktreePath));

        if (obstacle == "checked out")
            GitConfigTestSupport.Git(mainPath, "checkout -q main");
        File.Delete(Path.Combine(mainPath, ".git", "BISECT_START"));
        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        Assert.True(repaired.Success, repaired.ErrorMessage);
    }

    /// <summary>A cherry-pick or revert of several commits that somebody finished by hand leaves only git's list of what was to come.</summary>
    [Theory]
    [InlineData("revert")]
    [InlineData("cherry-pick")]
    public async Task A_forgotten_sequence_can_be_ended_as_the_refusal_says_without_changing_a_file(string operation)
    {
        var (mainPath, worktreePath, _) = await CreateFinishedAsync("ABC-1");
        for (var i = 0; i < 3; i++)
        {
            File.WriteAllText(Path.Combine(worktreePath, "README.md"), $"v{i}\n");
            GitConfigTestSupport.Git(worktreePath, $"commit -q -am c{i}");
        }

        // Both stop at a conflict in the first of two commits.
        GitConfigTestSupport.Git(worktreePath, operation == "revert" ? "revert --no-edit HEAD~2 HEAD~1" : "cherry-pick HEAD~2 HEAD~1", allowFailure: true);
        File.WriteAllText(Path.Combine(worktreePath, "README.md"), "solved\n");
        GitConfigTestSupport.Git(worktreePath, "commit -q -am solved");
        var head = GitConfigTestSupport.Git(worktreePath, "rev-parse HEAD");

        var refused = await _worktrees.RemoveWorktreeAsync(mainPath, worktreePath, force: false, CancellationToken.None);
        Assert.Equal("OperationInProgress", refused.ErrorCode);
        Assert.Contains("changes no file", refused.ErrorMessage);
        GitConfigTestSupport.Git(worktreePath, AdvisedCommand(refused.ErrorMessage!));

        Assert.Equal(head, GitConfigTestSupport.Git(worktreePath, "rev-parse HEAD"));
        Assert.Equal("solved\n", File.ReadAllText(Path.Combine(worktreePath, "README.md")));
        var removed = await _worktrees.RemoveWorktreeAsync(mainPath, worktreePath, force: false, CancellationToken.None);
        Assert.True(removed.Success, removed.ErrorMessage);
    }

    /// <summary><c>git branch -D</c> deletes whatever the branch is at that moment; a commit made after the check would be lost.</summary>
    [Fact]
    public async Task A_branch_that_moves_right_before_its_deletion_is_kept()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var moved = GitConfigTestSupport.Git(mainPath, $"commit-tree -p {head} -m work {head}^{{tree}}").Trim();
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is ["branch", "-D", ..] or ["update-ref", ..])
                GitConfigTestSupport.Git(mainPath, $"update-ref refs/heads/ABC-1 {moved}");
        };

        var failed = await _worktrees.CreateWorktreeAsync(mainPath, Path.Combine(_root, "features", "ABC-1", "main"), "ABC-1", head, CancellationToken.None);

        Assert.Equal("CheckoutFailed", failed.ErrorCode);
        Assert.Equal(moved, GitConfigTestSupport.Git(mainPath, "rev-parse refs/heads/ABC-1").Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undoing_a_create_takes_the_branch_with_its_config_unless_it_is_in_use(bool usedElsewhere)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["checkout", ..])
                return;
            GitConfigTestSupport.Git(mainPath, "config branch.ABC/1.x.remote origin");
            GitConfigTestSupport.Git(mainPath, "config branch.ABC/1.x.merge refs/heads/ABC/1.x");
            GitConfigTestSupport.Git(mainPath, "config branch.ABC/1.xy.remote other");
            if (usedElsewhere)
                GitConfigTestSupport.Git(mainPath, "checkout -q --ignore-other-worktrees ABC/1.x");
        };

        var failed = await _worktrees.CreateWorktreeAsync(mainPath, Path.Combine(_root, "features", "ABC-1", "main"), "ABC/1.x", head, CancellationToken.None);

        Assert.Equal("CheckoutFailed", failed.ErrorCode);
        Assert.Equal(usedElsewhere, GitConfigTestSupport.Git(mainPath, "rev-parse --verify --quiet refs/heads/ABC/1.x", allowFailure: true).Length > 0);
        Assert.Equal(usedElsewhere, File.Exists(Path.Combine(mainPath, ".git", "logs", "refs", "heads", "ABC", "1.x")));
        Assert.Equal(usedElsewhere ? "origin" : null, GitConfigTestSupport.NativeGet(mainPath, "branch.ABC/1.x.remote"));
        Assert.Equal("other", GitConfigTestSupport.NativeGet(mainPath, "branch.ABC/1.xy.remote"));
        Assert.Equal(usedElsewhere, failed.ErrorMessage!.Contains("in use", StringComparison.Ordinal) || failed.ErrorMessage.Contains("checked out", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("revert")]
    [InlineData("sequence between two commits")]
    [InlineData("bisect")]
    public async Task An_unfinished_revert_sequence_or_bisect_is_seen(string operation)
    {
        var (mainPath, worktreePath, _) = await CreateFinishedAsync("ABC-1");
        for (var i = 0; i < 3; i++)
        {
            File.WriteAllText(Path.Combine(worktreePath, "README.md"), $"v{i}\n");
            GitConfigTestSupport.Git(worktreePath, $"commit -q -am c{i}");
        }

        if (operation == "bisect")
        {
            GitConfigTestSupport.Git(worktreePath, "bisect start");
        }
        else if (operation == "revert")
        {
            GitConfigTestSupport.Git(worktreePath, "revert --no-edit HEAD~1", allowFailure: true);
        }
        else
        {
            GitConfigTestSupport.Git(worktreePath, "revert --no-edit HEAD~2 HEAD~1", allowFailure: true);
            File.WriteAllText(Path.Combine(worktreePath, "README.md"), "solved\n");
            GitConfigTestSupport.Git(worktreePath, "commit -q -am solved");
            Assert.Equal("", GitConfigTestSupport.Git(worktreePath, "status --porcelain").Trim());
        }

        var inspected = await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, null, "ABC-1", CancellationToken.None);
        var removed = await _worktrees.RemoveWorktreeAsync(mainPath, worktreePath, force: false, CancellationToken.None);

        Assert.True(inspected.HasOperationInProgress);
        Assert.Equal("OperationInProgress", removed.ErrorCode);
        Assert.DoesNotContain("again", removed.ErrorMessage);
        Assert.True(Directory.Exists(worktreePath));
    }

    [Theory]
    [InlineData(Folder.Missing)]
    [InlineData(Folder.Empty)]
    public async Task A_locked_registration_without_its_folder_is_kept_with_its_reason(Folder folder)
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        GitConfigTestSupport.Git(mainPath, $"worktree lock --reason \"on the USB drive\" \"{worktreePath}\"");
        Empty(worktreePath, folder);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.False(repaired.Success);
        Assert.Equal("WorktreeLocked", repaired.ErrorCode);
        Assert.Contains("on the USB drive", repaired.ErrorMessage);
        Assert.Contains(worktreePath, repaired.ErrorMessage);
        Assert.Equal(folder == Folder.Empty, Directory.Exists(worktreePath));
        var inspected = await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", "ABC-1", CancellationToken.None);
        Assert.True(inspected is { IsRegistered: true, IsLocked: true, LockReason: "on the USB drive", IsFinished: false });
    }

    /// <summary>What git left of a create that failed would refuse the next create of that name.</summary>
    [Fact]
    public async Task A_failed_add_leaves_no_branch()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        // Git makes the branch first, and then cannot write the entry of the worktree.
        var entries = Path.Combine(mainPath, ".git", "worktrees");
        File.WriteAllText(entries, "in the way");

        var failed = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.False(failed.Success);
        Assert.Equal("GitFailed", failed.ErrorCode);
        Assert.Equal("", GitConfigTestSupport.Git(mainPath, "branch --list ABC-1").Trim());

        File.Delete(entries);
        var retried = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        Assert.True(retried.Success, retried.ErrorMessage);
    }

    public enum AddCutOff { AfterTheBranch, WhileInitializing, AtTheEnd }

    /// <summary>An abort kills <c>git worktree add</c> between any two of its steps.</summary>
    [Theory]
    [InlineData(AddCutOff.AfterTheBranch)]
    [InlineData(AddCutOff.WhileInitializing)]
    [InlineData(AddCutOff.AtTheEnd)]
    public async Task A_cancelled_add_leaves_no_worktree_and_no_branch(AddCutOff cutOff)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        using var cancellation = new CancellationTokenSource();
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["worktree", "add", ..])
                return;
            if (cutOff == AddCutOff.AfterTheBranch)
                GitConfigTestSupport.Git(mainPath, $"branch ABC-1 {head}");
            else
                GitConfigTestSupport.Git(mainPath, $"worktree add --no-checkout -b ABC-1 \"{worktreePath}\" {head}");
            if (cutOff == AddCutOff.WhileInitializing)
                File.WriteAllText(Path.Combine(GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!, "locked"), "initializing");
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, cancellation.Token));

        var (_, all, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.Null(GitWorktreeOccupancy.FindByPath(all, Path.GetFullPath(worktreePath)));
        Assert.Equal("", GitConfigTestSupport.Git(mainPath, "branch --list ABC-1").Trim());
        Assert.False(File.Exists(Path.Combine(worktreePath, ".git")));
    }

    /// <summary>An abort in the middle of the checkout: some files are written, one of them in part.</summary>
    [Fact]
    public async Task A_checkout_that_is_cancelled_in_the_middle_leaves_no_worktree_and_no_branch()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        using var cancellation = new CancellationTokenSource();
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["checkout", ..])
                return;
            File.WriteAllText(Path.Combine(worktreePath, "README.md"), HalfWritten);
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, cancellation.Token));

        var (_, all, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.Null(GitWorktreeOccupancy.FindByPath(all, Path.GetFullPath(worktreePath)));
        Assert.Equal("", GitConfigTestSupport.Git(mainPath, "branch --list ABC-1").Trim());
        Assert.False(Directory.Exists(worktreePath));
    }

    /// <summary>The Feature branch of a worktree that is created again was there before, so an undo never takes it.</summary>
    [Fact]
    public async Task A_cancelled_add_of_an_existing_branch_keeps_the_branch()
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        var tip = await CommitAsync(worktreePath);
        TestDirectory.Delete(worktreePath);
        using var cancellation = new CancellationTokenSource();
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["worktree", "add", ..])
                return;
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, cancellation.Token));

        Assert.Equal(tip, GitConfigTestSupport.Git(mainPath, "rev-parse refs/heads/ABC-1").Trim());
    }

    /// <summary>Git's own lock is no wish of a person: a killed add leaves it, and somebody then deleted the folder.</summary>
    [Fact]
    public async Task A_killed_add_whose_folder_was_deleted_is_created_again()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        TestDirectory.Delete(worktreePath);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.True(repaired.Success, repaired.ErrorMessage);
        await AssertCleanOnAsync(worktreePath, "ABC-1", head);
        var (_, all, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.False(GitWorktreeOccupancy.FindByPath(all, worktreePath)!.IsLocked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_registration_on_a_drive_that_is_not_connected_is_kept(bool locked)
    {
        if (!OperatingSystem.IsWindows())
            return; // Only there a path names its drive.
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var letter = Enumerable.Range('D', 23).Select(c => (char)c).First(c => !used.Contains(c));

        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        GitConfigTestSupport.Git(worktreePath, "checkout -q --detach");
        var lost = await CommitAsync(worktreePath);
        GitConfigTestSupport.Git(worktreePath, "checkout -q ABC-1");
        File.WriteAllText(Path.Combine(worktreePath, "staged.txt"), "s\n");
        GitConfigTestSupport.Git(worktreePath, "add staged.txt");

        // Another worktree whose folder is not where git knows it: its entry must outlive the advised command.
        var other = Path.Combine(_root, "features", "other", "main");
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, other, "other", head, CancellationToken.None)).Success);
        File.WriteAllText(Path.Combine(other, "staged.txt"), "s\n");
        GitConfigTestSupport.Git(other, "add staged.txt");
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.Move(other, elsewhere);

        var moved = $@"{letter}:\features\ABC-1\main";
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!;
        File.WriteAllText(Path.Combine(gitDir, "gitdir"), moved.Replace('\\', '/') + "/.git\n");

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, moved, "ABC-1", head, CancellationToken.None);

        Assert.Equal("DriveNotConnected", repaired.ErrorCode);
        Assert.Contains($@"{letter}:\", repaired.ErrorMessage);
        Assert.Contains("not connected", repaired.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(gitDir, "HEAD")), "The registration must stay.");

        if (locked)
            GitConfigTestSupport.Git(mainPath, $"worktree lock --reason away \"{moved}\"");
        var kept = await new RemoveGitWorktreeCommand(_worktrees).ExecuteAsync(
            new RemoveGitWorktreeRequest { MainRepositoryPath = mainPath, WorktreePath = moved, Unlock = locked });
        Assert.Equal("DriveNotConnected", kept.ErrorCode);
        Assert.Equal("GitRefusal", kept.FailureKind);
        Assert.Contains($@"{letter}:\", kept.ErrorMessage);
        Assert.DoesNotContain("again", kept.ErrorMessage);
        Assert.Contains($"'git worktree remove \"{moved}\"' in '{mainPath}'", kept.ErrorMessage);
        Assert.Equal(locked, File.Exists(Path.Combine(gitDir, "locked")));
        Assert.True(File.Exists(Path.Combine(gitDir, "HEAD")), "The registration must stay.");

        // The advised command would drop a commit that only this entry holds, so that one is named first.
        var attached = File.ReadAllText(Path.Combine(gitDir, "HEAD"));
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), lost + "\n");
        var unpreserved = await _worktrees.RemoveWorktreeAsync(mainPath, moved, force: false, CancellationToken.None, unlock: locked);
        Assert.Equal("UnpreservedCommits", unpreserved.ErrorCode);
        Assert.DoesNotContain("worktree remove", unpreserved.ErrorMessage);
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), attached);

        var advised = System.Text.RegularExpressions.Regex.Matches(kept.ErrorMessage!, "'git (worktree [^']+)'").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(locked ? 2 : 1, advised.Count);
        foreach (var command in advised)
            GitConfigTestSupport.Git(mainPath, command);
        Assert.False(Directory.Exists(gitDir));
        Assert.Equal("A  staged.txt", GitConfigTestSupport.Git(elsewhere, "status --porcelain").Trim());

        var removed = await _worktrees.RemoveWorktreeAsync(mainPath, moved, force: false, CancellationToken.None);
        Assert.True(removed.Success, removed.ErrorMessage);
        Assert.Equal(head, GitConfigTestSupport.Git(mainPath, "rev-parse refs/heads/ABC-1").Trim());
    }

    [Fact]
    public async Task Repair_names_the_way_to_connect_a_worktree_whose_git_file_leads_nowhere()
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        File.WriteAllText(Path.Combine(worktreePath, "README.md"), "hours of work");
        File.Delete(Path.Combine(worktreePath, ".git"));
        File.WriteAllText(Path.Combine(worktreePath, ".git"), "gitdir: gone/worktrees/x\n");

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        Assert.Equal("WorktreeUnreadable", refused.ErrorCode);
        Assert.DoesNotContain("fatal", refused.ErrorMessage);
        GitConfigTestSupport.Git(mainPath, AdvisedCommand(refused.ErrorMessage!));

        var again = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        Assert.True(again is { Success: true, AlreadyExisted: true }, again.ErrorMessage);
        Assert.Equal("hours of work", File.ReadAllText(Path.Combine(worktreePath, "README.md")));
    }

    /// <summary>
    /// A rebase detaches HEAD, so the inventory does not show the branch there, and <c>git worktree add --force</c> does not
    /// check it. Two worktrees would then write the same branch.
    /// </summary>
    [Theory]
    [InlineData("rebase")]
    [InlineData("bisect")]
    [InlineData("checkout")]
    public async Task A_branch_that_another_worktree_uses_is_not_checked_out_again(string use)
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        var tip = await CommitAsync(worktreePath);
        var other = Path.Combine(_root, "other");
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, other, "other", head, CancellationToken.None)).Success);
        await CommitAsync(other);
        GitConfigTestSupport.Git(other, "checkout -q --ignore-other-worktrees ABC-1");
        if (use == "rebase")
            GitConfigTestSupport.Git(other, "rebase other", allowFailure: true);
        if (use == "bisect")
        {
            GitConfigTestSupport.Git(other, "bisect start");
            GitConfigTestSupport.Git(other, "checkout -q --detach");
        }

        TestDirectory.Delete(worktreePath);
        var (_, before, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.Equal(use != "checkout", GitWorktreeOccupancy.FindByPath(before, other)!.IsDetached);

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.False(repaired.Success);
        Assert.Equal("BranchOccupied", repaired.ErrorCode);
        Assert.Contains("other", repaired.ErrorMessage);
        Assert.False(Directory.Exists(worktreePath));
        Assert.Equal(tip, GitConfigTestSupport.Git(mainPath, "rev-parse refs/heads/ABC-1").Trim());
        var (_, after, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.NotNull(GitWorktreeOccupancy.FindByPath(after, worktreePath));
    }

    /// <summary>
    /// The branch was there before this create. When the checkout fails, it stays, and so does the registration: without
    /// it the next try could not tell that the branch belongs to this worktree.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_checkout_of_an_existing_branch_can_be_repeated(bool cancelled)
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        var tip = await CommitAsync(worktreePath);
        TestDirectory.Delete(worktreePath);
        using var cancellation = new CancellationTokenSource();
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["checkout", ..])
                return;
            File.WriteAllText(Path.Combine(worktreePath, "README.md"), "main");
            if (cancelled)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
        };

        if (cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, cancellation.Token));
        }
        else
        {
            var failed = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
            Assert.Equal("CheckoutFailed", failed.ErrorCode);
            Assert.DoesNotContain("removed", failed.ErrorMessage);
        }

        Assert.Equal(tip, GitConfigTestSupport.Git(mainPath, "rev-parse refs/heads/ABC-1").Trim());
        var inspected = await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", "ABC-1", CancellationToken.None);
        Assert.True(inspected is { IsRegistered: true, Exists: true, IsFinished: false });
        _commandLine.FailCheckout = false;
        _commandLine.BeforeRun = null;

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.True(repaired.Success, repaired.ErrorMessage);
        await AssertCleanOnAsync(worktreePath, "ABC-1", tip);
    }

    /// <summary>A new Feature never takes over a branch that is already there: only a registration of this path vouches for it.</summary>
    [Theory]
    [InlineData("feature/ABC-1", false, false)]
    [InlineData("ABC-1", true, false)]
    [InlineData("ABC-1", false, true)]
    public async Task A_branch_without_a_registration_is_not_taken_over_and_the_advice_keeps_its_commits(string branchName, bool isPushed, bool isKeptNameTaken)
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync(branchName);
        var tip = await CommitAsync(worktreePath);
        if (isPushed)
        {
            var remote = Path.Combine(_root, "remote.git");
            GitConfigTestSupport.Git(mainPath, $"init -q --bare \"{remote}\"");
            GitConfigTestSupport.Git(mainPath, $"remote add origin \"{remote}\"");
            GitConfigTestSupport.Git(mainPath, $"push -q -u origin {branchName}");
        }

        if (isKeptNameTaken)
            GitConfigTestSupport.Git(mainPath, $"branch {branchName}-kept {head}");
        GitConfigTestSupport.Git(mainPath, $"worktree remove \"{worktreePath}\"");

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, branchName, head, CancellationToken.None);

        var kept = isKeptNameTaken ? $"{branchName}-kept-2" : $"{branchName}-kept";
        Assert.False(refused.Success);
        Assert.Equal("GitFailed", refused.ErrorCode);
        Assert.Equal(
            $"Branch '{branchName}' already exists and belongs to no worktree, so it was not touched. To keep its commits, rename it: "
            + $"run 'git branch -m \"{branchName}\" \"{kept}\"' in '{mainPath}'. Then try again. "
            + $"The Feature then starts without them; to bring them back, merge '{kept}' into it.",
            refused.ErrorMessage);
        Assert.Equal(tip, GitConfigTestSupport.Git(mainPath, $"rev-parse refs/heads/{branchName}").Trim());
        Assert.False(Directory.Exists(worktreePath));

        // What the message says works.
        GitConfigTestSupport.Git(mainPath, AdvisedCommand(refused.ErrorMessage!));
        var created = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, branchName, head, CancellationToken.None);

        Assert.True(created.Success, created.ErrorMessage);
        await AssertCleanOnAsync(worktreePath, branchName, head);
        Assert.Equal(tip, GitConfigTestSupport.Git(mainPath, $"rev-parse refs/heads/{kept}").Trim());
        if (isKeptNameTaken)
            Assert.Equal(head, GitConfigTestSupport.Git(mainPath, $"rev-parse refs/heads/{branchName}-kept").Trim());
        if (isPushed)
        {
            Assert.Equal(tip, GitConfigTestSupport.Git(mainPath, $"rev-parse refs/remotes/origin/{branchName}").Trim());
            Assert.Equal($"refs/remotes/origin/{branchName}", GitConfigTestSupport.Git(mainPath, $"for-each-ref --format=%(upstream) refs/heads/{kept}").Trim());
            Assert.Equal("", GitConfigTestSupport.Git(mainPath, $"for-each-ref --format=%(upstream) refs/heads/{branchName}").Trim());

            // The remote branch still has the old commits, so the new one cannot be pushed without them.
            File.WriteAllText(Path.Combine(worktreePath, "new.txt"), "new work\n");
            GitConfigTestSupport.Git(worktreePath, "add new.txt");
            GitConfigTestSupport.Git(worktreePath, "commit -q -m new");
            Assert.NotEqual(tip, await _reader.GetHeadCommitAsync(worktreePath, CancellationToken.None));
            var push = await _commandLine.RunAsync("git", ["push", "-u", "origin", branchName], worktreePath);
            Assert.NotEqual(0, push.ExitCode);
            Assert.Contains("non-fast-forward", push.Stdout + push.Stderr);
        }

        // Merging it, as the message says, brings the commits back and makes the push possible again.
        GitConfigTestSupport.Git(worktreePath, $"merge -q --no-edit {kept}");
        GitConfigTestSupport.Git(worktreePath, $"merge-base --is-ancestor {tip} HEAD");
        if (isPushed)
            GitConfigTestSupport.Git(worktreePath, $"push -q -u origin {branchName}");
    }

    /// <summary>A rebase detaches HEAD, so the list shows no worktree on the branch, and git refuses to rename it.</summary>
    [Fact]
    public async Task A_branch_that_a_rebase_uses_is_not_advised_to_be_renamed()
    {
        var (mainPath, otherPath, head) = await CreateFinishedAsync("ABC-1");
        GitConfigTestSupport.Git(otherPath, "checkout -q --detach");
        var rebase = Path.Combine(GitDirectoryLocator.TryReadGitDirFromWorkTree(otherPath)!, "rebase-merge");
        Directory.CreateDirectory(rebase);
        File.WriteAllText(Path.Combine(rebase, "head-name"), "refs/heads/ABC-1\n");

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, Path.Combine(_root, "features", "second", "main"), "ABC-1", head, CancellationToken.None);

        Assert.False(refused.Success);
        Assert.Equal("BranchOccupied", refused.ErrorCode);
        Assert.Contains("unfinished rebase", refused.ErrorMessage);
        Assert.DoesNotContain("branch -m", refused.ErrorMessage);
    }

    /// <summary>
    /// The App was ended during a create and started again: the Worker still writes the files. Roll back asked at that moment
    /// and was told of uncommitted changes that nobody had made.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_question_about_the_changes_waits_for_the_create_that_still_writes_the_worktree(bool createFails)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        var atCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var goOn = new ManualResetEventSlim();
        _commandLine.FailCheckout = createFails;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["checkout", ..])
                return;
            atCheckout.TrySetResult();
            goOn.Wait();
        };
        var create = Task.Run(() => _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None));
        await Task.WhenAny(atCheckout.Task, create);
        Assert.False(create.IsCompleted);
        try
        {
            // The cheap question of the list and of Repair is answered at once: not finished.
            var meanwhile = await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", "ABC-1", CancellationToken.None);
            Assert.True(meanwhile is { IsRegistered: true, Exists: true, IsFinished: false });
            Assert.Empty(WaitLines());

            var before = _commandLine.Calls.Count;
            var asked = _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", "ABC-1", CancellationToken.None, includeWorkingTreeFingerprint: true);
            using var gaveUp = new CancellationTokenSource();
            var abandoned = _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", "ABC-1", gaveUp.Token, includeWorkingTreeFingerprint: true);
            Assert.Equal(before, _commandLine.Calls.Count);
            gaveUp.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            Assert.Equal(3, WaitLines().Count);
            Assert.All(WaitLines(), l => Assert.Contains(worktreePath, l));
            Assert.Contains("CreateEnded=False", WaitLines()[2]);

            goOn.Set();
            Assert.Equal(!createFails, (await create).Success);
            var inspected = await asked;

            Assert.Equal(4, WaitLines().Count);
            Assert.Matches(@"WaitedMs=\d+ CreateEnded=True", WaitLines()[3]);
            await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", "ABC-1", CancellationToken.None, includeWorkingTreeFingerprint: true);
            Assert.Equal(4, WaitLines().Count);
            Assert.Equal(!createFails, inspected.IsRegistered);
            Assert.Equal(!createFails, inspected.Exists);
            if (createFails)
                return;
            Assert.True(inspected is { IsFinished: true, IsDirty: false, Uncommitted.PathCount: 0 });
            Assert.True((await _worktrees.RemoveWorktreeAsync(mainPath, worktreePath, force: false, CancellationToken.None)).Success);
        }
        finally
        {
            goOn.Set();
            await create;
        }

        List<string> WaitLines() => [.. _log.Entries.Where(e => e.Level == LogLevel.Information && e.Message.Contains("its create") || e.Message.Contains("the create of")).Select(e => e.Message)];
    }

    /// <summary>
    /// The reply of a create was lost and the call is repeated, while the Worker still writes the files. Taken for one that was
    /// cut off, the running create would be stopped and its files deleted.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeated_create_waits_for_the_one_that_still_writes_the_same_worktree(bool isFirstStopped)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        var atCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var goOn = new ManualResetEventSlim();
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["checkout", ..])
                return;
            _commandLine.BeforeRun = null;
            atCheckout.TrySetResult();
            goOn.Wait();
        };
        using var stop = new CancellationTokenSource();
        var first = Task.Run(() => _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, stop.Token));
        await Task.WhenAny(atCheckout.Task, first);
        Assert.False(first.IsCompleted);
        try
        {
            var before = _commandLine.Calls.Count;
            var repeated = _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None, requireBranchAtBase: true);
            using var gaveUp = new CancellationTokenSource();
            var abandoned = _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, gaveUp.Token);
            gaveUp.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            Assert.Equal(before, _commandLine.Calls.Count);

            // Another worktree does not wait.
            var other = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath + "-2", "ABC-2", head, CancellationToken.None);
            Assert.True(other.Success, other.ErrorMessage);

            if (isFirstStopped)
                stop.Cancel();
            goOn.Set();
            if (isFirstStopped)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            else
                Assert.True((await first).Success);
            var again = await repeated;

            Assert.True(again.Success, again.ErrorMessage);
            Assert.Equal(!isFirstStopped, again.AlreadyExisted);
            Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));
        }
        finally
        {
            goOn.Set();
            await Task.WhenAny(first);
        }
    }

    /// <summary>A line can be late or lost, so two of them fit into the window the App ships with.</summary>
    [Fact]
    public void A_create_that_waits_says_so_well_within_the_window_of_the_App()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "GrayMoon.App");
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(app, "appsettings.json")), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var shipped = settings.RootElement.GetProperty("WorkerBridge").GetProperty("CommandTimeoutSeconds").GetInt32();
        var unset = Regex.Match(File.ReadAllText(Path.Combine(app, "Services", "Worker", "WorkerBridgeOptions.cs")), @"int CommandTimeoutSeconds \{ get; init; \} = (\d+);");
        Assert.True(unset.Success, "The default of CommandTimeoutSeconds is declared in another way now.");

        var window = Math.Min(shipped, int.Parse(unset.Groups[1].Value));

        Assert.InRange(_worktrees.CreateWaitReportInterval.TotalSeconds, 1, window / 2.0);
    }

    private static string RepositoryRoot([CallerFilePath] string thisFile = "")
    {
        // The build output can live outside the repository (--artifacts-path), so fall back to this source file.
        foreach (var origin in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(thisFile)! })
        {
            var folder = new DirectoryInfo(origin);
            while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "GrayMoon.slnx")))
                folder = folder.Parent;
            if (folder is not null)
                return folder.FullName;
        }

        throw new InvalidOperationException("GrayMoon.slnx was not found above the test output or the test source.");
    }

    /// <summary>
    /// The App gives up on a command that sends nothing for its inactivity window, and the create that runs has no upper limit.
    /// A path that nobody uses is not remembered, and one that somebody waits for is.
    /// </summary>
    [Fact]
    public async Task A_create_that_waits_says_so_and_the_path_is_forgotten_after_the_last_one()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        _worktrees.CreateWaitReportInterval = TimeSpan.FromMilliseconds(20);
        var atCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var goOn = new ManualResetEventSlim();
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["checkout", ..])
                return;
            _commandLine.BeforeRun = null;
            atCheckout.TrySetResult();
            goOn.Wait();
        };
        var first = Task.Run(() => _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None));
        await Task.WhenAny(atCheckout.Task, first);
        Assert.False(first.IsCompleted);
        try
        {
            var lines = 0;
            var text = "";
            var saidTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<(bool Success, GitWorktreeInfo? Worktree, bool AlreadyExisted, string? ErrorCode, string? ErrorMessage)> repeated;
            using (new CommandLineStreamScope(e =>
            {
                text = e.Text;
                if (Interlocked.Increment(ref lines) == 2)
                    saidTwice.TrySetResult();
            }))
            {
                repeated = _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
            }

            await saidTwice.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(worktreePath, text, StringComparison.Ordinal);

            using var gaveUp = new CancellationTokenSource();
            var abandoned = _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, gaveUp.Token);
            gaveUp.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

            // The one that gave up took no turn away: a later one still waits for the first.
            var before = _commandLine.Calls.Count;
            var late = _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
            Assert.Equal((1, before, false, false), (_worktrees.CreateTurnCount, _commandLine.Calls.Count, repeated.IsCompleted, late.IsCompleted));

            goOn.Set();
            Assert.True((await first).Success);
            Assert.True((await repeated).AlreadyExisted);
            Assert.True((await late).AlreadyExisted);
            Assert.Equal(0, _worktrees.CreateTurnCount);
        }
        finally
        {
            goOn.Set();
            await Task.WhenAny(first);
        }
    }

    /// <summary>Entries come and go while others ask for the same path: at no time do two creates run in it.</summary>
    [Fact]
    public async Task Many_creates_of_one_path_run_one_at_a_time_while_its_entry_comes_and_goes()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        int running = 0, most = 0;
        // The first step of a create in its turn.
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["worktree", "list", ..])
                return;
            InterlockedMax(ref most, Interlocked.Increment(ref running));
            Thread.Yield();
            Interlocked.Decrement(ref running);
        };

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 6; i++)
            {
                var created = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
                Assert.True(created.Success, created.ErrorMessage);
            }
        })));

        Assert.Equal((1, 0), (most, _worktrees.CreateTurnCount));

        static void InterlockedMax(ref int target, int value)
        {
            for (var seen = Volatile.Read(ref target); value > seen; seen = Volatile.Read(ref target))
                Interlocked.CompareExchange(ref target, value, seen);
        }
    }

    /// <summary>A <c>.git</c> file that leads nowhere is not a finished worktree either.</summary>
    [Fact]
    public async Task A_worktree_that_git_cannot_read_is_not_reported_as_existing()
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        File.Delete(Path.Combine(worktreePath, ".git")); // Hidden, so it cannot be overwritten.
        File.WriteAllText(Path.Combine(worktreePath, ".git"), "gitdir: " + Path.Combine(_root, "nowhere"));

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.False(repaired.Success);
        Assert.Contains(worktreePath, repaired.ErrorMessage);
        Assert.Equal("WorktreeUnreadable", repaired.ErrorCode);
        Assert.Contains($"run 'git worktree repair' in '{mainPath}'", repaired.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));
        var inspected = await _worktrees.InspectWorktreeAsync(mainPath, worktreePath, "main", "ABC-1", CancellationToken.None);
        Assert.True(inspected is { IsRegistered: true, Exists: true, IsFinished: null });
    }

    private async Task<(string MainPath, string WorktreePath, string Head)> CreateFinishedAsync(string? branchName, bool belowMain = false)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(belowMain ? mainPath : _root, "features", "ABC-1", "main");
        var created = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, branchName, head, CancellationToken.None);
        Assert.True(created.Success, created.ErrorMessage);
        return (mainPath, worktreePath, head);
    }

    private async Task<string> CommitAsync(string worktreePath)
    {
        File.WriteAllText(Path.Combine(worktreePath, "README.md"), Path.GetFileName(worktreePath) + " work\n");
        GitConfigTestSupport.Git(worktreePath, "commit -q -am work");
        return (await _reader.GetHeadCommitAsync(worktreePath, CancellationToken.None))!;
    }

    private static void Empty(string worktreePath, Folder folder)
    {
        TestDirectory.Delete(worktreePath);
        if (folder != Folder.Missing)
            Directory.CreateDirectory(worktreePath);
        if (folder == Folder.OnlyEmptyFolders)
            Directory.CreateDirectory(Path.Combine(worktreePath, "src", "deep"));
    }

    private static Task AssertCleanOnAsync(string worktreePath, string? branchName, string commit)
    {
        Assert.Equal("", GitConfigTestSupport.Git(worktreePath, "status --porcelain").Trim());
        Assert.Equal(commit, GitConfigTestSupport.Git(worktreePath, "rev-parse HEAD").Trim());
        Assert.Equal(branchName ?? "", GitConfigTestSupport.Git(worktreePath, "branch --show-current").Trim());
        return Task.CompletedTask;
    }

    /// <summary>
    /// Deleting the files is only offered when nothing but files can be lost with them. The other half of the advice has to
    /// lead to a working worktree in every case.
    /// </summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("commits", false)]
    [InlineData("merge", false)]
    [InlineData("submodule", false)]
    public async Task Starting_over_is_only_offered_when_it_loses_nothing(string holds, bool offered)
    {
        var (mainPath, worktreePath, head) = await CreateFinishedAsync("ABC-1");
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!;
        if (holds == "commits")
            await CommitAsync(worktreePath);
        if (holds == "merge")
            File.WriteAllText(Path.Combine(gitDir, "MERGE_HEAD"), head + "\n");
        if (holds == "submodule")
            GitScenarios.CommittedRepository(Path.Combine(worktreePath, "lib"));
        File.Delete(Path.Combine(gitDir, "index"));

        var refused = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("WorktreeUnfinished", refused.ErrorCode);
        Assert.Equal(offered, refused.ErrorMessage!.Contains("except the '.git' file"));
        var tip = GitConfigTestSupport.Git(mainPath, "rev-parse refs/heads/ABC-1");
        GitConfigTestSupport.Git(worktreePath, AdvisedCommand(refused.ErrorMessage));
        var again = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        Assert.True(again is { Success: true, AlreadyExisted: true }, again.ErrorMessage);
        Assert.Equal(tip, GitConfigTestSupport.Git(mainPath, "rev-parse refs/heads/ABC-1"));
        Assert.Equal(holds == "merge", File.Exists(Path.Combine(gitDir, "MERGE_HEAD")));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("ABC-1", false)]
    [InlineData("ABC-1", true)]
    public async Task A_finished_worktree_that_lost_its_index_is_kept_and_works_again_after_the_advice(string? branchName, bool staleLock)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, branchName, head, CancellationToken.None)).Success);
        var edited = Path.Combine(worktreePath, "README.md");
        File.WriteAllText(edited, "hours of work");
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!;
        File.Delete(Path.Combine(gitDir, "index"));
        var indexLock = Path.Combine(gitDir, "index.lock");
        if (staleLock)
            File.WriteAllText(indexLock, "");

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, branchName, head, CancellationToken.None);

        Assert.False(repaired.Success);
        Assert.Equal("WorktreeUnfinished", repaired.ErrorCode);
        Assert.Contains(worktreePath, repaired.ErrorMessage);
        Assert.Equal(staleLock, repaired.ErrorMessage!.Contains($"'{indexLock}'"));
        Assert.Equal("hours of work", File.ReadAllText(edited));

        File.Delete(indexLock);
        GitConfigTestSupport.Git(worktreePath, AdvisedCommand(repaired.ErrorMessage));
        var again = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, branchName, head, CancellationToken.None);

        Assert.True(again.Success, again.ErrorMessage);
        Assert.True(again.AlreadyExisted);
        Assert.Equal("hours of work", File.ReadAllText(edited));
    }

    /// <summary><c>git reset</c> would do the same for the index, but it also ends the merge: the next commit loses its second parent.</summary>
    [Theory]
    [InlineData("merge", "MERGE_HEAD")]
    [InlineData("cherry-pick", "CHERRY_PICK_HEAD")]
    public async Task The_advice_for_a_lost_index_changes_nothing_but_the_index(string operation, string record)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None)).Success);
        File.WriteAllText(Path.Combine(mainPath, "README.md"), "theirs\n");
        GitConfigTestSupport.Git(mainPath, "commit -q -am theirs");
        var theirs = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        File.WriteAllText(Path.Combine(worktreePath, "README.md"), "ours\n");
        GitConfigTestSupport.Git(worktreePath, "commit -q -am ours");
        GitConfigTestSupport.Git(worktreePath, $"{operation} {theirs}", allowFailure: true);
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!;
        Assert.True(File.Exists(Path.Combine(gitDir, record)), "The operation must have stopped at the conflict.");
        File.Delete(Path.Combine(gitDir, "index"));
        var before = Directory.GetFiles(gitDir, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        var conflict = File.ReadAllText(Path.Combine(worktreePath, "README.md"));

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);
        Assert.Equal("WorktreeUnfinished", repaired.ErrorCode);
        GitConfigTestSupport.Git(worktreePath, AdvisedCommand(repaired.ErrorMessage!));

        var after = Directory.GetFiles(gitDir, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        Assert.True(after.Remove(Path.Combine(gitDir, "index")));
        Assert.Equal(before.OrderBy(f => f.Key), after.OrderBy(f => f.Key));
        Assert.Equal(conflict, File.ReadAllText(Path.Combine(worktreePath, "README.md")));
    }

    /// <summary>
    /// A create that was cut off without any proof of it (an older GrayMoon) looks the same as a lost index. The text has to
    /// be right for it too: it can start over when it holds no work, and what was not written shows as a change.
    /// </summary>
    [Fact]
    public async Task A_create_cut_off_without_a_proof_starts_over_after_the_advice()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        File.WriteAllText(Path.Combine(mainPath, "second.txt"), "s\n");
        GitConfigTestSupport.Git(mainPath, "add second.txt");
        GitConfigTestSupport.Git(mainPath, "commit -q -m second");
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        await LeaveUnfinishedWorktreeAsync(mainPath, worktreePath, "ABC-1", head);
        File.Delete(Path.Combine(GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!, "locked"));

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("WorktreeUnfinished", repaired.ErrorCode);
        Assert.Contains("delete everything in it except the '.git' file and try again.", repaired.ErrorMessage);
        Assert.Contains("files that were not written show as deleted", repaired.ErrorMessage);
        Assert.Equal(HalfWritten, File.ReadAllText(Path.Combine(worktreePath, "README.md")));

        File.Delete(Path.Combine(worktreePath, "README.md"));
        Assert.Equal([Path.Combine(worktreePath, ".git")], Directory.GetFileSystemEntries(worktreePath));
        var again = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.True(again.Success, again.ErrorMessage);
        Assert.Equal("s\n", File.ReadAllText(Path.Combine(worktreePath, "second.txt")).ReplaceLineEndings("\n"));
        Assert.Equal("", (await _commandLine.RunAsync("git", ["status", "--porcelain"], worktreePath)).Stdout!.Trim());
    }

    /// <summary>The git command the message tells a person to run, without <c>git</c>; there must be exactly one.</summary>
    private static string AdvisedCommand(string message)
    {
        var match = System.Text.RegularExpressions.Regex.Match(message, "run 'git ([^']+)'", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.True(match.Success, message);
        return match.Groups[1].Value;
    }

    /// <summary>
    /// The checkout of our own create stops in the middle and nothing cleans up after it, as when the Worker is killed.
    /// Git leaves no lock then ("initializing" is only there while <c>git worktree add</c> itself writes the files).
    /// </summary>
    [Fact]
    public async Task A_create_that_was_cut_off_during_its_checkout_is_recreated()
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var worktreePath = Path.Combine(_root, "features", "ABC-1", "main");
        string? gitDir = null;
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is ["checkout", ..])
            {
                gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath);
                File.WriteAllText(Path.Combine(worktreePath, "README.md"), HalfWritten);
                File.WriteAllText(Path.Combine(gitDir!, "index.lock"), "");
            }

            if (arguments is ["worktree", "remove", ..])
                throw new InvalidOperationException("the Worker is gone");
        };
        Assert.False((await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None)).Success);
        Assert.Equal(HalfWritten, File.ReadAllText(Path.Combine(worktreePath, "README.md")));
        Assert.False(File.Exists(Path.Combine(gitDir!, "locked")));
        _commandLine.FailCheckout = false;
        _commandLine.BeforeRun = null;

        var repaired = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.True(repaired.Success, repaired.ErrorMessage);
        Assert.NotEqual(HalfWritten, File.ReadAllText(Path.Combine(worktreePath, "README.md")));
        // The proof ends with the create: from here on nothing may treat the worktree as unfinished.
        Assert.Empty(Directory.GetFiles(GitDirectoryLocator.TryReadGitDirFromWorkTree(worktreePath)!, "graymoon-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_worktree_created_below_a_marked_folder_is_not_covered_by_that_marker(bool alreadyExists)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var featureRoot = Path.Combine(_root, "features", "ABC-1");
        var worktreePath = Path.Combine(featureRoot, "main");
        var leftover = Path.Combine(featureRoot, "Old");
        Directory.CreateDirectory(leftover);
        if (alreadyExists)
            Assert.True((await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None)).Success);
        var marker = new PendingDeleteMarker(featureRoot, "Shop", "ABC-1", DateTime.UtcNow).Render();
        File.WriteAllText(Path.Combine(featureRoot, PendingDeleteMarker.FileName), marker);
        File.WriteAllText(Path.Combine(leftover, PendingDeleteMarker.FileName), marker);
        Assert.True(PendingDeleteMarker.Covers(worktreePath));

        var created = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.True(created.Success, created.ErrorMessage);
        Assert.Equal(alreadyExists, created.AlreadyExisted);
        Assert.False(PendingDeleteMarker.Covers(worktreePath));
        Assert.True(PendingDeleteMarker.Covers(leftover), "The leftover beside it is still recorded.");
    }

    /// <summary>The marker is withdrawn before the checkout. When that fails, it must not come back over what is kept.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkout_that_fails_after_the_marker_was_withdrawn_leaves_no_marker_over_the_folder(bool holdsAFileOfAPerson)
    {
        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var featureRoot = Path.Combine(_root, "features", "ABC-1");
        var worktreePath = Path.Combine(featureRoot, "main");
        var leftover = Path.Combine(featureRoot, "Old");
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "old.txt"), "x");
        var marker = new PendingDeleteMarker(featureRoot, "Shop", "ABC-1", DateTime.UtcNow).Render();
        File.WriteAllText(Path.Combine(featureRoot, PendingDeleteMarker.FileName), marker);
        File.WriteAllText(Path.Combine(leftover, PendingDeleteMarker.FileName), marker);
        var notes = Path.Combine(worktreePath, "notes.txt");
        var coveredAtCheckout = true;
        _commandLine.FailCheckout = true;
        _commandLine.BeforeRun = arguments =>
        {
            if (arguments is not ["checkout", ..])
                return;
            coveredAtCheckout = PendingDeleteMarker.Covers(worktreePath);
            if (holdsAFileOfAPerson)
                File.WriteAllText(notes, "work");
        };

        var created = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

        Assert.Equal("CheckoutFailed", created.ErrorCode);
        Assert.False(coveredAtCheckout);
        Assert.Equal(holdsAFileOfAPerson, File.Exists(notes));
        Assert.Equal(holdsAFileOfAPerson, Directory.Exists(worktreePath));
        Assert.False(PendingDeleteMarker.Covers(worktreePath));
        Assert.True(PendingDeleteMarker.Covers(leftover), "The leftover beside it still waits to be deleted.");
        Assert.True(File.Exists(Path.Combine(leftover, "old.txt")));
    }

    [Fact]
    public async Task A_marker_that_cannot_be_withdrawn_stops_the_create()
    {
        if (!OperatingSystem.IsWindows())
            return; // Open files only block deletes on Windows.

        var mainPath = Path.Combine(_root, "main");
        GitScenarios.CommittedRepository(mainPath);
        var head = (await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None))!;
        var featureRoot = Path.Combine(_root, "features", "ABC-1");
        var worktreePath = Path.Combine(featureRoot, "main");
        Directory.CreateDirectory(featureRoot);
        var marker = Path.Combine(featureRoot, PendingDeleteMarker.FileName);
        File.WriteAllText(marker, new PendingDeleteMarker(featureRoot, "Shop", "ABC-1", DateTime.UtcNow).Render());

        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var created = await _worktrees.CreateWorktreeAsync(mainPath, worktreePath, "ABC-1", head, CancellationToken.None);

            Assert.False(created.Success);
            Assert.Equal("PendingDeleteMarkerInUse", created.ErrorCode);
            Assert.Contains(marker, created.ErrorMessage);
            Assert.Contains("Delete that file yourself", created.ErrorMessage);
        }

        Assert.False(Directory.Exists(worktreePath));
    }

    /// <summary>
    /// What a <c>git worktree add</c> killed by the old 60 s timeout leaves behind (seen in a user's logs): the worktree
    /// is registered and locked with reason "initializing", its index was never written, a stale <c>index.lock</c>
    /// remains, and only some files exist.
    /// </summary>
    private async Task LeaveUnfinishedWorktreeAsync(string mainPath, string worktreePath, string? branchName, string head)
    {
        string[] add = branchName is null
            ? ["worktree", "add", "--no-checkout", "--detach", "--", worktreePath, head]
            : ["worktree", "add", "--no-checkout", "-b", branchName, "--", worktreePath, head];
        Assert.Equal(0, (await _commandLine.RunAsync("git", add, mainPath)).ExitCode);
        var gitDir = (await _commandLine.RunAsync("git", ["rev-parse", "--absolute-git-dir"], worktreePath)).Stdout!.Trim();
        File.WriteAllText(Path.Combine(gitDir, "locked"), "initializing");
        File.WriteAllText(Path.Combine(gitDir, "index.lock"), "");
        File.WriteAllText(Path.Combine(worktreePath, "README.md"), HalfWritten);
        Assert.False(File.Exists(Path.Combine(gitDir, "index")));
    }

    private sealed record Call(IReadOnlyList<string> Arguments, string? WorkingDirectory, TimeSpan? Timeout, TimeSpan? IdleTimeout);

    /// <summary>Runs real git, records each argument-list call, and can fail the worktree checkout on demand.</summary>
    private sealed class RecordingCommandLine(ICommandLineLauncher inner) : PassingCommandLine(inner)
    {
        private readonly ConcurrentQueue<Call> _calls = new();

        public bool FailCheckout { get; set; }

        public Action<IReadOnlyList<string>>? BeforeRun { get; set; }

        public IReadOnlyList<Call> Calls => _calls.ToArray();

        protected override Task<CommandLineResult> OnRunAsync(CommandLineCall call, Func<CancellationToken, Task<CommandLineResult>> run, CancellationToken cancellationToken)
        {
            if (call.List is not { } arguments)
                return run(cancellationToken);
            _calls.Enqueue(new Call(arguments, call.WorkingDirectory, call.Timeout, call.IdleTimeout));
            BeforeRun?.Invoke(arguments);
            return FailCheckout && arguments is ["checkout", ..]
                ? Task.FromResult(new CommandLineResult(1, "", "simulated checkout failure"))
                : run(cancellationToken);
        }
    }
}
