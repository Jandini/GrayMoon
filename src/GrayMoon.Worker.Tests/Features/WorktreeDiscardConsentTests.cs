using System.Diagnostics;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// The consent to discard uncommitted changes is bound to the changes that were reviewed: a forced worktree removal
/// deletes nothing unless the uncommitted state is still the one the inspection reported. The commit is the reviewed one
/// in every test here, so only the uncommitted state decides.
/// </summary>
[Trait("Category", "Slow")]
public sealed class WorktreeDiscardConsentTests : IDisposable
{
    private const string Refusal =
        "Its uncommitted changes are not the ones that were reviewed, so nothing was discarded. Review the details.";

    /// <summary>What git always prints first with <c>--branch</c>.</summary>
    private const string Header = "# branch.oid 1111111111111111111111111111111111111111\0";

    private readonly string _root = TestDirectory.Create("consent");
    private readonly ITestOutputHelper _output;
    private readonly GitProcessCounter _counter;
    private readonly GitWorktreeService _worktrees;
    private readonly InspectWorktreeCommand _inspect;
    private readonly RemoveGitWorktreeCommand _remove;

    public WorktreeDiscardConsentTests(ITestOutputHelper output)
    {
        _output = output;
        _counter = new GitProcessCounter(WorktreeTestServices.NewCommandLine());
        _worktrees = new WorktreeTestServices(_counter).Worktrees;
        _inspect = new InspectWorktreeCommand(_worktrees);
        _remove = new RemoveGitWorktreeCommand(_worktrees);
    }

    public void Dispose() => TestDirectory.Delete(_root);

    // ---------------------------------------------------------------- work that came after the review is kept

    [Fact]
    public async Task A_reviewed_file_that_was_edited_again_is_kept()
    {
        var (main, worktree) = NewWorktree("edited");
        var file = Path.Combine(worktree, "work.txt");
        await File.WriteAllTextAsync(file, "reviewed\n");
        var review = await InspectAsync(main, worktree);

        await File.WriteAllTextAsync(file, "reviewed, and an hour more of work\n");

        await AssertKeptAsync(main, worktree, review, file, "reviewed, and an hour more of work\n");
    }

    [Fact]
    public async Task A_reviewed_tracked_file_that_was_edited_again_to_the_same_length_is_kept()
    {
        var (main, worktree) = NewWorktree("tracked");
        var file = Path.Combine(worktree, "README.md");
        await File.WriteAllTextAsync(file, "first edit\n");
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var review = await InspectAsync(main, worktree);

        await File.WriteAllTextAsync(file, "other edit\n");

        await AssertKeptAsync(main, worktree, review, file, "other edit\n");
    }

    [Fact]
    public async Task A_new_untracked_file_is_kept()
    {
        var (main, worktree) = NewWorktree("untracked");
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.txt"), "reviewed\n");
        var review = await InspectAsync(main, worktree);

        var added = Path.Combine(worktree, "later.txt");
        await File.WriteAllTextAsync(added, "after the review\n");

        await AssertKeptAsync(main, worktree, review, added, "after the review\n");
    }

    [Fact]
    public async Task A_new_file_inside_an_already_untracked_folder_is_kept()
    {
        var (main, worktree) = NewWorktree("folder");
        Directory.CreateDirectory(Path.Combine(worktree, "notes"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "notes", "a.txt"), "reviewed\n");
        var review = await InspectAsync(main, worktree);

        var added = Path.Combine(worktree, "notes", "b.txt");
        await File.WriteAllTextAsync(added, "after the review\n");

        await AssertKeptAsync(main, worktree, review, added, "after the review\n");
    }

    [Fact]
    public async Task Staged_content_that_was_replaced_is_kept()
    {
        var (main, worktree) = NewWorktree("staged");
        var file = Path.Combine(worktree, "work.txt");
        await File.WriteAllTextAsync(file, "reviewed\n");
        GitConfigTestSupport.Git(worktree, "add work.txt");
        var review = await InspectAsync(main, worktree);

        await File.WriteAllTextAsync(file, "replaced\n");
        GitConfigTestSupport.Git(worktree, "add work.txt");

        await AssertKeptAsync(main, worktree, review, file, "replaced\n");
    }

    [Fact]
    public async Task Work_in_a_worktree_that_was_clean_at_the_review_is_kept()
    {
        var (main, worktree) = NewWorktree("was-clean");
        var review = await InspectAsync(main, worktree);

        var added = Path.Combine(worktree, "later.txt");
        await File.WriteAllTextAsync(added, "after the review\n");

        await AssertKeptAsync(main, worktree, review, added, "after the review\n");
    }

    [Fact]
    public async Task A_file_that_was_deleted_at_the_review_and_written_again_is_kept()
    {
        var (main, worktree) = NewWorktree("restored");
        var file = Path.Combine(worktree, "README.md");
        File.Delete(file);
        var review = await InspectAsync(main, worktree);

        await File.WriteAllTextAsync(file, "written again\n");

        await AssertKeptAsync(main, worktree, review, file, "written again\n");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_forced_removal_without_a_fingerprint_discards_nothing(string? fingerprint)
    {
        var (main, worktree) = NewWorktree("blank");
        var file = Path.Combine(worktree, "work.txt");
        await File.WriteAllTextAsync(file, "work\n");

        await AssertKeptAsync(main, worktree, fingerprint, file, "work\n");
    }

    [Fact]
    public async Task A_status_that_fails_gives_no_fingerprint_and_keeps_the_worktree()
    {
        var (main, worktree) = NewWorktree("broken");
        var file = Path.Combine(worktree, "work.txt");
        await File.WriteAllTextAsync(file, "work\n");
        var review = await InspectAsync(main, worktree);
        await File.WriteAllTextAsync(Path.Combine(GitDirectoryLocator.TryReadGitDirFromWorkTree(worktree)!, "index"), "not an index");

        var inspection = await _inspect.ExecuteAsync(InspectRequest(main, worktree));
        Assert.Null(inspection.WorkingTreeFingerprint);
        Assert.False(string.IsNullOrWhiteSpace(inspection.Error));

        var response = await RemoveAsync(main, worktree, review);
        Assert.False(response.Success);
        Assert.Equal(WorktreeRemovalErrorCodes.ChangedSinceReview, response.ErrorCode);
        Assert.Contains("nothing was discarded", response.ErrorMessage);
        Assert.Equal("work\n", await File.ReadAllTextAsync(file));
    }

    // ---------------------------------------------------------------- what was reviewed is discarded

    [Fact]
    public async Task The_reviewed_changes_are_discarded_when_nothing_changed_since()
    {
        var (main, worktree) = NewWorktree("same");
        await File.WriteAllTextAsync(Path.Combine(worktree, "README.md"), "edited\n");
        await File.WriteAllTextAsync(Path.Combine(worktree, "staged.txt"), "staged\n");
        GitConfigTestSupport.Git(worktree, "add staged.txt");
        Directory.CreateDirectory(Path.Combine(worktree, "notes"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "notes", "a.txt"), "untracked\n");

        var first = await InspectAsync(main, worktree);
        // A person's own git status refreshes the index; that is not a change.
        GitConfigTestSupport.Git(worktree, "status");
        var second = await InspectAsync(main, worktree);
        Assert.NotNull(first);
        Assert.Equal(first, second);

        _counter.Clear();
        var response = await RemoveAsync(main, worktree, first);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
        // The check is the last thing before git deletes.
        var calls = _counter.Calls.Select(c => c.Arguments).ToList();
        var remove = calls.FindIndex(c => c.StartsWith("worktree remove", StringComparison.Ordinal));
        Assert.Contains("--untracked-files=all", calls[remove - 1]);
    }

    [Fact]
    public async Task A_locked_worktree_is_unlocked_and_removed_with_the_reviewed_fingerprint()
    {
        var (main, worktree) = NewWorktree("locked");
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.txt"), "reviewed\n");
        GitConfigTestSupport.Git(main, $"worktree lock \"{worktree}\"");
        var review = await InspectAsync(main, worktree);

        var response = await RemoveAsync(main, worktree, review, unlock: true);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    [Fact]
    public async Task An_ignored_file_that_came_after_the_review_does_not_keep_the_worktree()
    {
        var (main, worktree) = NewWorktree("ignored");
        await File.WriteAllTextAsync(Path.Combine(worktree, ".gitignore"), "bin/\n");
        var review = await InspectAsync(main, worktree);

        Directory.CreateDirectory(Path.Combine(worktree, "bin"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "bin", "out.dll"), "build output\n");
        var response = await RemoveAsync(main, worktree, review);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    [Fact]
    public async Task A_worktree_whose_folder_is_gone_needs_no_fingerprint()
    {
        var (main, worktree) = NewWorktree("gone");
        TestDirectory.Delete(worktree);
        Assert.Null(await InspectAsync(main, worktree));

        var response = await RemoveAsync(main, worktree, fingerprint: null);

        Assert.True(response.Success, response.ErrorMessage);
    }

    [Theory]
    [InlineData("with space.txt")]
    [InlineData("it's quoted.txt")]
    [InlineData("-leading-dash.txt")]
    [InlineData("caf\u00e9 \u0142\u00f3d\u017a \u65e5\u672c \ud83d\ude80.txt")]
    public async Task Unusual_names_are_removed_when_unchanged_and_kept_when_edited(string name)
    {
        var (main, worktree) = NewWorktree("names");
        var file = Path.Combine(worktree, name);
        await File.WriteAllTextAsync(file, "reviewed\n");
        var review = await InspectAsync(main, worktree);
        Assert.NotNull(review);

        await File.WriteAllTextAsync(file, "edited after the review\n");
        await AssertKeptAsync(main, worktree, review, file, "edited after the review\n");

        var response = await RemoveAsync(main, worktree, await InspectAsync(main, worktree));
        Assert.True(response.Success, response.ErrorMessage);
    }

    [Fact]
    public async Task A_name_with_a_double_quote_and_a_line_break_is_kept_when_edited()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows does not allow these characters in a file name.

        var (main, worktree) = NewWorktree("quote");
        var file = Path.Combine(worktree, "say \"hi\"\nagain.txt");
        await File.WriteAllTextAsync(file, "reviewed\n");
        var review = await InspectAsync(main, worktree);

        await File.WriteAllTextAsync(file, "edited after the review\n");

        await AssertKeptAsync(main, worktree, review, file, "edited after the review\n");
    }

    [Fact]
    public async Task A_change_behind_a_link_does_not_keep_the_worktree_and_is_not_deleted()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "theirs.txt");
        await File.WriteAllTextAsync(target, "one\n");
        var (main, worktree) = NewWorktree("link");
        CreateDirectoryLink(Path.Combine(worktree, "linked"), outside);
        var review = await InspectAsync(main, worktree);
        Assert.NotNull(review);

        await File.WriteAllTextAsync(target, "changed outside the worktree\n");
        Assert.Equal(review, await InspectAsync(main, worktree));
        var response = await RemoveAsync(main, worktree, review);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("changed outside the worktree\n", await File.ReadAllTextAsync(target));
    }

    // ---------------------------------------------------------------- what the inspection reports and costs

    [Fact]
    public async Task Only_an_inspection_that_asks_for_the_fingerprint_lists_every_untracked_file()
    {
        var (main, worktree) = NewWorktree("asked");
        Directory.CreateDirectory(Path.Combine(worktree, "notes"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "notes", "a.txt"), "a\n");
        await File.WriteAllTextAsync(Path.Combine(worktree, "notes", "b.txt"), "b\n");

        _counter.Clear();
        var plain = await _inspect.ExecuteAsync(new InspectWorktreeRequest { MainRepositoryPath = main, WorktreePath = worktree });
        Assert.Null(plain.WorkingTreeFingerprint);
        Assert.Null(plain.Error);
        Assert.Equal(1, plain.UntrackedCount);
        Assert.Equal(0, _counter.CountOf("--untracked-files=all"));
        var plainCount = _counter.Count;

        _counter.Clear();
        var asked = await _inspect.ExecuteAsync(InspectRequest(main, worktree));
        Assert.NotNull(asked.WorkingTreeFingerprint);
        Assert.Null(asked.Error);
        Assert.Equal(2, asked.UntrackedCount);
        // One more process, only for new files in a folder: which folders have tracked files. The status itself stays one.
        Assert.Equal(1, _counter.CountOf("ls-files"));
        Assert.Equal(1, _counter.CountOf("status"));
        Assert.Equal(plainCount + 1, _counter.Count);
    }

    [Fact]
    public async Task Thousands_of_untracked_files_cost_one_status_process()
    {
        const int files = 5000;
        var (main, worktree) = NewWorktree("many");
        for (var i = 0; i < files; i++)
        {
            var folder = Path.Combine(worktree, "data", (i / 100).ToString());
            if (i % 100 == 0)
                Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, $"f{i}.txt"), "x");
        }

        _counter.Clear();
        var inspectWatch = Stopwatch.StartNew();
        var review = await InspectAsync(main, worktree);
        inspectWatch.Stop();
        Assert.NotNull(review);
        Assert.Equal(1, _counter.CountOf("status"));

        var status = GitConfigTestSupport.Git(worktree, "--no-optional-locks status --porcelain=v2 -z --branch --untracked-files=all");
        var hashWatch = Stopwatch.StartNew();
        Assert.Equal(review, WorkingTreeFingerprint.Compute(worktree, status).Value);
        hashWatch.Stop();
        _output.WriteLine($"{files} untracked files: inspection {inspectWatch.ElapsedMilliseconds} ms, of which the fingerprint without git {hashWatch.ElapsedMilliseconds} ms");

        _counter.Clear();
        var response = await RemoveAsync(main, worktree, review);
        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal(1, _counter.CountOf("status"));
    }

    // ---------------------------------------------------------------- the fingerprint itself

    [Fact]
    public void The_fingerprint_does_not_depend_on_the_order_or_the_branch_headers()
    {
        var folder = FolderWithGitFile("order");
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "b");

        var one = WorkingTreeFingerprint.Compute(folder, "# branch.oid 1\0# branch.ab +1 -0\0? a.txt\0? b.txt\0");
        var two = WorkingTreeFingerprint.Compute(folder, "# branch.oid 1\0# branch.ab +0 -3\0? b.txt\0? a.txt\0");

        Assert.NotNull(one.Value);
        Assert.Equal(one.Value, two.Value);
        Assert.Matches("^[0-9a-f]{64}$", one.Value);
        var clean = WorkingTreeFingerprint.Compute(folder, Header).Value;
        Assert.NotNull(clean);
        Assert.NotEqual(one.Value, clean);
    }

    [Fact]
    public void A_file_that_disappears_after_the_status_counts_as_deleted()
    {
        var folder = FolderWithGitFile("vanished");
        var file = Path.Combine(folder, "a.txt");
        File.WriteAllText(file, "a");
        var present = WorkingTreeFingerprint.Compute(folder, Header + "? a.txt\0");
        File.Delete(file);
        var missing = WorkingTreeFingerprint.Compute(folder, Header + "? a.txt\0");

        Assert.NotNull(present.Value);
        Assert.NotNull(missing.Value);
        Assert.NotEqual(present.Value, missing.Value);
    }

    [Fact]
    public void A_rename_is_one_entry_with_its_old_path()
    {
        const string head = "2 R. N... 100644 100644 100644 1111111111111111111111111111111111111111 1111111111111111111111111111111111111111 R100 new name.txt\0";
        var folder = FolderWithGitFile("rename");

        var one = WorkingTreeFingerprint.Compute(folder, Header + head + "? old.txt\0");
        var two = WorkingTreeFingerprint.Compute(folder, Header + head + "? other.txt\0");

        Assert.NotNull(one.Value);
        Assert.NotEqual(one.Value, two.Value);
    }

    [Theory]
    [InlineData("x unknown record\0")]
    [InlineData("1 .M N... 100644\0")]
    [InlineData("2 R. N... 100644 100644 100644 1 1 R100 new.txt\0")]
    [InlineData("? lost\ufffdname.txt\0")]
    public void Output_that_cannot_be_read_gives_no_fingerprint(string status)
    {
        var result = WorkingTreeFingerprint.Compute(FolderWithGitFile("unreadable"), Header + status);

        Assert.Null(result.Value);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public void A_folder_that_is_not_a_worktree_gives_no_fingerprint()
    {
        // git would answer for a repository above it.
        var folder = Path.Combine(_root, "plain");
        Directory.CreateDirectory(folder);

        var result = WorkingTreeFingerprint.Compute(folder, Header);

        Assert.Null(result.Value);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("? work.txt\0")]
    public void A_status_without_its_first_header_is_lost_output_and_not_a_clean_tree(string? status)
    {
        var result = WorkingTreeFingerprint.Compute(FolderWithGitFile("lost"), status);

        Assert.Null(result.Value);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task A_forced_removal_without_the_reviewed_commit_discards_nothing(string? head)
    {
        var (main, worktree) = NewWorktree("no-head");
        var file = Path.Combine(worktree, "work.txt");
        await File.WriteAllTextAsync(file, "work\n");
        var review = await InspectAsync(main, worktree);

        var response = await _worktrees.RemoveWorktreeAsync(
            main, worktree, force: true, CancellationToken.None, expectedHeadSha: head, expectedWorkingTreeFingerprint: review);

        Assert.False(response.Success);
        Assert.Equal(WorktreeRemovalErrorCodes.ChangedSinceReview, response.ErrorCode);
        Assert.Equal(Refusal, response.ErrorMessage);
        Assert.Equal("work\n", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task A_conflict_that_was_resolved_after_the_review_is_kept_and_an_unchanged_one_is_discarded()
    {
        var (main, worktree) = NewWorktree("conflict");
        var file = Path.Combine(worktree, "README.md");
        await File.WriteAllTextAsync(file, "ours\n");
        GitConfigTestSupport.Git(worktree, "commit -am ours");
        GitConfigTestSupport.Git(worktree, "checkout --quiet -b theirs HEAD~1");
        await File.WriteAllTextAsync(file, "theirs\n");
        GitConfigTestSupport.Git(worktree, "commit -am theirs");
        GitConfigTestSupport.Git(worktree, "checkout --quiet feat-conflict");
        GitConfigTestSupport.Git(worktree, "merge theirs", allowFailure: true);
        Assert.StartsWith("UU", GitConfigTestSupport.Git(worktree, "status --porcelain"));
        var head = GitConfigTestSupport.Git(worktree, "rev-parse HEAD").Trim();
        var review = await InspectAsync(main, worktree);
        Assert.NotNull(review);

        await File.WriteAllTextAsync(file, "resolved by hand after the review\n");
        await AssertKeptAsync(main, worktree, review, file, "resolved by hand after the review\n", head);

        var response = await RemoveAsync(main, worktree, await InspectAsync(main, worktree), head: head);
        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    [Fact]
    public async Task A_renamed_file_that_was_edited_after_the_review_is_kept_and_an_unchanged_one_is_discarded()
    {
        var (main, worktree) = NewWorktree("renamed");
        GitConfigTestSupport.Git(worktree, "mv README.md \"new name.md\"");
        Assert.Contains("\0README.md\0", GitConfigTestSupport.Git(worktree, "status --porcelain=v2 -z"));
        var file = Path.Combine(worktree, "new name.md");
        // Edited before the review too: git's record of the rename then stays the same after the second edit, and only the
        // file itself tells them apart.
        await File.WriteAllTextAsync(file, "edited before the review\n");
        Assert.StartsWith("RM", GitConfigTestSupport.Git(worktree, "status --porcelain"));
        var review = await InspectAsync(main, worktree);
        Assert.NotNull(review);

        await File.WriteAllTextAsync(file, "edited after the review\n");
        await AssertKeptAsync(main, worktree, review, file, "edited after the review\n");

        var response = await RemoveAsync(main, worktree, await InspectAsync(main, worktree));
        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    [Fact]
    public async Task A_locked_worktree_with_other_changes_is_refused_before_it_is_unlocked()
    {
        var (main, worktree) = NewWorktree("locked-changed");
        var file = Path.Combine(worktree, "work.txt");
        await File.WriteAllTextAsync(file, "reviewed\n");
        GitConfigTestSupport.Git(main, $"worktree lock --reason mine \"{worktree}\"");
        var review = await InspectAsync(main, worktree);
        await File.WriteAllTextAsync(file, "edited after the review\n");

        _counter.Clear();
        var response = await RemoveAsync(main, worktree, review, unlock: true);

        Assert.Equal(WorktreeRemovalErrorCodes.ChangedSinceReview, response.ErrorCode);
        Assert.Equal(0, _counter.CountOf("worktree unlock"));
    }

    // ---------------------------------------------------------------- helpers

    private async Task AssertKeptAsync(string main, string worktree, string? fingerprint, string file, string content, string? head = null)
    {
        _counter.Clear();
        var response = await RemoveAsync(main, worktree, fingerprint, head: head);

        Assert.True(File.Exists(file), "The file that came after the review was deleted.");
        Assert.Equal(content, await File.ReadAllTextAsync(file));
        Assert.False(response.Success);
        Assert.Equal(WorktreeRemovalErrorCodes.ChangedSinceReview, response.ErrorCode);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.ChangedSinceReview), response.FailureKind);
        Assert.Equal(Refusal, response.ErrorMessage);
        Assert.Equal(0, _counter.CountOf("worktree remove"));
        var (_, worktrees, _, _) = await _worktrees.ListWorktreesAsync(main, CancellationToken.None);
        Assert.NotNull(GitWorktreeOccupancy.FindByPath(worktrees, worktree));
    }

    private static InspectWorktreeRequest InspectRequest(string main, string worktree) => new()
    {
        MainRepositoryPath = main,
        WorktreePath = worktree,
        IncludeWorkingTreeFingerprint = true,
    };

    private async Task<string?> InspectAsync(string main, string worktree)
        => (await _inspect.ExecuteAsync(InspectRequest(main, worktree))).WorkingTreeFingerprint;

    private Task<RemoveGitWorktreeResponse> RemoveAsync(string main, string worktree, string? fingerprint, bool unlock = false, string? head = null)
        => _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = main,
            WorktreePath = worktree,
            Force = true,
            Unlock = unlock,
            ExpectedHeadSha = head ?? GitConfigTestSupport.Git(main, "rev-parse HEAD").Trim(),
            ExpectedWorkingTreeFingerprint = fingerprint,
        });

    private (string Main, string Worktree) NewWorktree(string name)
    {
        var main = Path.Combine(_root, name);
        GitScenarios.CommittedRepository(main);
        var worktree = Path.Combine(_root, "features", name, "repo");
        GitConfigTestSupport.Git(main, $"worktree add -b feat-{name} \"{worktree}\"");
        return (main, worktree);
    }

    private string FolderWithGitFile(string name)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: elsewhere\n");
        return folder;
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // A junction needs no privilege, unlike a symbolic link, and .NET has no API to create one.
        using var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
