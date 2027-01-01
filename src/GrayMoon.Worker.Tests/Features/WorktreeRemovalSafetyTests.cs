using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// What a non-force worktree removal keeps, against real git. <c>git worktree remove</c> refuses modified and
/// untracked files and submodules, and nothing else (git 2.55): a clean worktree in the middle of a rebase, merge
/// or cherry-pick, a commit only a detached HEAD holds, ignored files and a repository nested in an ignored folder
/// are all deleted with exit code 0. The first test of each kind states what git does on its own, so a change in
/// git shows here; the others hold the Worker to the guard it adds.
/// </summary>
[Trait("Category", "Slow")]
public sealed class WorktreeRemovalSafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-wrs-").FullName;
    private readonly GitProcessCounter _counter;
    private readonly GitCliRepositoryReader _reader;
    private readonly GitWorktreeService _worktrees;
    private readonly CreateGitWorktreeCommand _create;
    private readonly RemoveGitWorktreeCommand _remove;

    public WorktreeRemovalSafetyTests()
    {
        _counter = new GitProcessCounter(WorktreeTestServices.NewCommandLine());
        var services = new WorktreeTestServices(_counter);
        var runner = services.Runner;
        _reader = services.Reader;
        _worktrees = services.Worktrees;
        var git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, _reader, new LibGit2SharpGitIgnoreService());
        _create = new CreateGitWorktreeCommand(git, _worktrees);
        _remove = new RemoveGitWorktreeCommand(_worktrees);
    }

    public void Dispose() => TestDirectory.Delete(_root);

    // ---------------------------------------------------------------- what git does on its own

    [Fact]
    public async Task Git_itself_removes_a_clean_worktree_with_an_unfinished_cherry_pick_a_detached_commit_and_a_nested_repository()
    {
        var (main, picking) = await NewWorktreeAsync("git-pick", "feat-git-pick");
        MarkCherryPickInProgress(picking);
        Assert.Equal(0, RawGitRemove(main, picking));

        var (main2, detached) = await NewWorktreeAsync("git-detached", "feat-git-detached");
        CommitOnDetachedHead(detached);
        Assert.Equal(0, RawGitRemove(main2, detached));

        var (main3, nesting) = await NewWorktreeAsync("git-nested", "feat-git-nested", gitignore: "bin/\n");
        CreateNestedRepository(Path.Combine(nesting, "bin", "inner"));
        Assert.Equal(0, RawGitRemove(main3, nesting));
        Assert.False(Directory.Exists(nesting));
    }

    [Fact]
    public async Task Git_itself_refuses_untracked_files_and_a_lock_and_exit_zero_means_unregistered()
    {
        var (main, dirty) = await NewWorktreeAsync("git-dirty", "feat-git-dirty");
        await File.WriteAllTextAsync(Path.Combine(dirty, "work.txt"), "w\n");
        Assert.NotEqual(0, RawGitRemove(main, dirty));
        Assert.True(await IsRegisteredAsync(main, dirty));

        var (main2, locked) = await NewWorktreeAsync("git-locked", "feat-git-locked");
        GitConfigTestSupport.Git(main2, $"worktree lock \"{locked}\"");
        Assert.NotEqual(0, RawGitRemove(main2, locked));
        Assert.True(await IsRegisteredAsync(main2, locked));

        // A zero exit always leaves the worktree unregistered, also when its folder was already gone.
        var (main3, clean) = await NewWorktreeAsync("git-clean", "feat-git-clean");
        Assert.Equal(0, RawGitRemove(main3, clean));
        Assert.False(await IsRegisteredAsync(main3, clean));
        var (main4, missing) = await NewWorktreeAsync("git-missing", "feat-git-missing");
        TestDirectory.Delete(missing);
        Assert.Equal(0, RawGitRemove(main4, missing));
        Assert.False(await IsRegisteredAsync(main4, missing));
    }

    [Fact]
    public async Task Git_itself_deletes_untracked_files_that_the_configuration_hides()
    {
        var (main, worktree) = await NewWorktreeAsync("git-hidden", "feat-git-hidden");
        GitConfigTestSupport.Git(main, "config status.showUntrackedFiles no");
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.txt"), "w\n");

        Assert.Equal(0, RawGitRemove(main, worktree));
        Assert.False(Directory.Exists(worktree));
    }

    // ---------------------------------------------------------------- the Worker's removal

    /// <summary>
    /// Git's own check before the delete is a <c>git status</c> that follows the setting: with it a worktree full of new files
    /// is clean, and was deleted without a word.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_files_are_kept_and_reported_when_the_configuration_hides_them(bool isGlobal)
    {
        var (main, worktree) = await NewWorktreeAsync("hidden", "feat-hidden");
        var global = Path.Combine(_root, "global.gitconfig");
        await File.WriteAllTextAsync(global, isGlobal ? "[status]\n\tshowUntrackedFiles = no\n" : "");
        if (!isGlobal)
            GitConfigTestSupport.Git(main, "config status.showUntrackedFiles no");
        using var configuration = new GitProcessEnvironmentScope(new Dictionary<string, string> { ["GIT_CONFIG_GLOBAL"] = global });
        var work = Path.Combine(worktree, "notes", "work.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(work)!);
        await File.WriteAllTextAsync(work, "not committed\n");

        var inspection = await new InspectWorktreeCommand(_worktrees).ExecuteAsync(
            new InspectWorktreeRequest { MainRepositoryPath = main, WorktreePath = worktree });
        var response = await RemoveAsync(main, worktree);

        Assert.True(inspection.IsDirty);
        Assert.Equal(1, inspection.UntrackedCount);
        Assert.False(response.Success);
        Assert.Equal(WorktreeRemovalErrorCodes.UncommittedChanges, response.ErrorCode);
        Assert.Equal("not committed\n", await File.ReadAllTextAsync(work));
        Assert.True(await IsRegisteredAsync(main, worktree));
    }

    /// <summary>The removal with consent deletes what the review showed, so the review may not leave it out.</summary>
    [Fact]
    public async Task A_file_in_the_place_of_a_submodule_is_reported_when_the_configuration_hides_submodules()
    {
        var (main, worktree) = await NewWorktreeAsync("hidden-lib", "feat-hidden-lib");
        var pointer = GitConfigTestSupport.Git(worktree, "rev-parse HEAD").Trim();
        GitConfigTestSupport.Git(worktree, $"update-index --add --cacheinfo 160000,{pointer},lib");
        GitConfigTestSupport.Git(worktree, "commit -q -m submodule");
        GitConfigTestSupport.Git(main, "config diff.ignoreSubmodules all");
        await File.WriteAllTextAsync(Path.Combine(worktree, "lib"), "mine\n");
        async Task<Jobs.Response.InspectWorktreeResponse> InspectAsync(bool review) => await new InspectWorktreeCommand(_worktrees).ExecuteAsync(
            new InspectWorktreeRequest { MainRepositoryPath = main, WorktreePath = worktree, IncludeWorkingTreeFingerprint = review });

        Assert.True((await InspectAsync(review: false)).IsDirty);
        Assert.Contains((await InspectAsync(review: true)).Uncommitted!.Entries, f => f.Path == "lib");
        var response = await RemoveAsync(main, worktree);

        Assert.Equal(WorktreeRemovalErrorCodes.UncommittedChanges, response.ErrorCode);
        Assert.Equal("mine\n", await File.ReadAllTextAsync(Path.Combine(worktree, "lib")));
    }

    [Fact]
    public async Task A_clean_worktree_is_removed_with_one_inventory_read_and_one_remove()
    {
        var (main, worktree) = await NewWorktreeAsync("clean", "feat-clean");
        _counter.Clear();

        var response = await RemoveAsync(main, worktree);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Null(response.FailureKind);
        Assert.False(Directory.Exists(worktree));
        Assert.False(await IsRegisteredAsync(main, worktree));
    }

    [Fact]
    public async Task The_guards_add_no_git_process_to_the_removal_of_a_clean_worktree_on_its_branch()
    {
        var (main, worktree) = await NewWorktreeAsync("count", "feat-count");
        _counter.Clear();

        var response = await RemoveAsync(main, worktree);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.True(_counter.Count == 2, $"Expected the inventory and the removal, saw:{Environment.NewLine}{_counter.Describe()}");
        Assert.Equal(1, _counter.CountOf("worktree list"));
        Assert.Equal(1, _counter.CountOf("worktree remove"));
    }

    [Fact]
    public async Task Ignored_files_go_with_the_worktree()
    {
        // Retention policy: files the repository declares ignored are build output and are removed with the
        // worktree, as git itself does. This test holds the decision; it is not an accident of the guard order.
        var (main, worktree) = await NewWorktreeAsync("ignored", "feat-ignored", gitignore: "bin/\n*.log\n");
        Directory.CreateDirectory(Path.Combine(worktree, "bin"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "bin", "app.dll"), "built\n");
        await File.WriteAllTextAsync(Path.Combine(worktree, "build.log"), "log\n");

        var response = await RemoveAsync(main, worktree);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    [Fact]
    public async Task Uncommitted_work_is_kept_and_reported_from_the_worktree_status_not_from_the_message()
    {
        var (main, worktree) = await NewWorktreeAsync("dirty", "feat-dirty");
        var untracked = Path.Combine(worktree, "work.txt");
        await File.WriteAllTextAsync(untracked, "not committed\n");
        await File.WriteAllTextAsync(Path.Combine(worktree, "README.md"), "edited\n");

        var response = await RemoveAsync(main, worktree);

        Assert.False(response.Success);
        Assert.Equal(WorktreeRemovalErrorCodes.UncommittedChanges, response.ErrorCode);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.UncommittedChanges), response.FailureKind);
        Assert.Equal("not committed\n", await File.ReadAllTextAsync(untracked));
        Assert.Equal("edited\n", await File.ReadAllTextAsync(Path.Combine(worktree, "README.md")));
        Assert.True(await IsRegisteredAsync(main, worktree));
    }

    [Fact]
    public async Task Staged_work_is_kept()
    {
        var (main, worktree) = await NewWorktreeAsync("staged", "feat-staged");
        await File.WriteAllTextAsync(Path.Combine(worktree, "staged.txt"), "s\n");
        GitConfigTestSupport.Git(worktree, "add staged.txt");

        var response = await RemoveAsync(main, worktree);

        Assert.False(response.Success);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.UncommittedChanges), response.FailureKind);
        Assert.True(File.Exists(Path.Combine(worktree, "staged.txt")));
    }

    [Fact]
    public async Task A_locked_worktree_is_kept_without_asking_git_and_removed_only_with_unlock()
    {
        var (main, worktree) = await NewWorktreeAsync("locked", "feat-locked");
        GitConfigTestSupport.Git(main, $"worktree lock --reason \"in use by a build\" \"{worktree}\"");
        _counter.Clear();

        var refused = await RemoveAsync(main, worktree);

        Assert.False(refused.Success);
        Assert.Equal(WorktreeRemovalErrorCodes.WorktreeLocked, refused.ErrorCode);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.WorktreeLocked), refused.FailureKind);
        Assert.Contains("in use by a build", refused.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, _counter.CountOf("worktree remove"));
        Assert.True(Directory.Exists(worktree));

        var unlocked = await RemoveAsync(main, worktree, unlock: true);
        Assert.True(unlocked.Success, unlocked.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    [Theory]
    [InlineData("CHERRY_PICK_HEAD")]
    [InlineData("MERGE_HEAD")]
    public async Task A_clean_worktree_with_an_unfinished_operation_is_kept(string marker)
    {
        var (main, worktree) = await NewWorktreeAsync("op-" + marker.ToLowerInvariant().Replace('_', '-'), "feat-op-" + marker.ToLowerInvariant().Replace('_', '-'));
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktree)!;
        await File.WriteAllTextAsync(Path.Combine(gitDir, marker), GitConfigTestSupport.Git(worktree, "rev-parse HEAD"));

        var response = await RemoveAsync(main, worktree);

        Assert.False(response.Success);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.OperationInProgress), response.FailureKind);
        Assert.True(Directory.Exists(worktree));
        Assert.True(await IsRegisteredAsync(main, worktree));
    }

    [Fact]
    public async Task A_clean_worktree_in_the_middle_of_a_real_rebase_is_kept()
    {
        var (main, worktree) = await NewWorktreeAsync("rebase", "feat-rebase");
        await File.WriteAllTextAsync(Path.Combine(main, "main.txt"), "m\n");
        GitConfigTestSupport.Git(main, "add -A");
        GitConfigTestSupport.Git(main, "commit -m main-moves");
        await File.WriteAllTextAsync(Path.Combine(worktree, "README.md"), "feature\n");
        GitConfigTestSupport.Git(worktree, "commit -am feature-change");
        await File.WriteAllTextAsync(Path.Combine(main, "README.md"), "main\n");
        GitConfigTestSupport.Git(main, "commit -am main-change");
        // The rebase stops on the conflict; resolving it leaves a clean tree with the rebase still open.
        GitConfigTestSupport.Git(worktree, "rebase main", allowFailure: true);
        await File.WriteAllTextAsync(Path.Combine(worktree, "README.md"), "main\n");
        GitConfigTestSupport.Git(worktree, "add README.md");
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktree)!;
        Assert.True(Directory.Exists(Path.Combine(gitDir, "rebase-merge")) || Directory.Exists(Path.Combine(gitDir, "rebase-apply")));

        var response = await RemoveAsync(main, worktree);

        Assert.False(response.Success);
        Assert.Contains(response.FailureKind, new[] { nameof(WorktreeRemovalFailureKind.OperationInProgress), nameof(WorktreeRemovalFailureKind.UncommittedChanges) });
        Assert.True(Directory.Exists(worktree));
    }

    [Fact]
    public async Task A_commit_only_the_detached_HEAD_holds_keeps_the_worktree_also_with_force()
    {
        var (main, worktree) = await NewWorktreeAsync("detached", "feat-detached");
        var lost = CommitOnDetachedHead(worktree);

        var refused = await RemoveAsync(main, worktree);
        var refusedWithForce = await RemoveAsync(main, worktree, force: true);

        Assert.False(refused.Success);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.UnpreservedCommits), refused.FailureKind);
        Assert.Contains(lost[..10], refused.ErrorMessage, StringComparison.Ordinal);
        Assert.False(refusedWithForce.Success);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.UnpreservedCommits), refusedWithForce.FailureKind);
        Assert.True(Directory.Exists(worktree));

        // Once a branch holds the commit there is nothing to lose and the same removal goes through.
        GitConfigTestSupport.Git(worktree, "branch rescued");
        var removed = await RemoveAsync(main, worktree);
        Assert.True(removed.Success, removed.ErrorMessage);
        Assert.Equal(lost, GitConfigTestSupport.Git(main, "rev-parse rescued").Trim());
    }

    [Fact]
    public async Task A_detached_worktree_on_a_commit_a_branch_holds_is_removed()
    {
        // A tag-pinned repository and a read only snapshot are detached by design, at a commit that is on a ref.
        var (main, worktree) = await NewWorktreeAsync("pinned", "feat-pinned");
        GitConfigTestSupport.Git(worktree, "checkout --quiet --detach main");

        var response = await RemoveAsync(main, worktree);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    [Fact]
    public async Task A_repository_nested_in_an_ignored_folder_keeps_the_worktree_also_with_force()
    {
        var (main, worktree) = await NewWorktreeAsync("nested", "feat-nested", gitignore: "scratch/\n");
        var nested = Path.Combine(worktree, "scratch", "experiment");
        CreateNestedRepository(nested);

        var refused = await RemoveAsync(main, worktree);
        var refusedWithForce = await RemoveAsync(main, worktree, force: true);

        Assert.False(refused.Success);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.NestedRepository), refused.FailureKind);
        Assert.Contains(Path.Combine("scratch", "experiment"), refused.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.NestedRepository), refusedWithForce.FailureKind);
        Assert.True(Directory.Exists(Path.Combine(nested, ".git")));
        Assert.True(await IsRegisteredAsync(main, worktree));
    }

    [Fact]
    public async Task An_untracked_nested_repository_keeps_the_worktree()
    {
        var (main, worktree) = await NewWorktreeAsync("nested-untracked", "feat-nested-untracked");
        CreateNestedRepository(Path.Combine(worktree, "inner"));

        var response = await RemoveAsync(main, worktree);

        Assert.False(response.Success);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.NestedRepository), response.FailureKind);
        Assert.True(Directory.Exists(Path.Combine(worktree, "inner", ".git")));
    }

    [Fact]
    public async Task A_worktree_with_a_submodule_is_kept()
    {
        var (main, worktree) = await NewWorktreeAsync("submodule", "feat-submodule");
        var library = Path.Combine(_root, "library");
        GitScenarios.CommittedRepository(library);
        GitConfigTestSupport.Git(worktree, $"-c protocol.file.allow=always submodule add \"{library.Replace('\\', '/')}\" lib");
        GitConfigTestSupport.Git(worktree, "commit -m add-submodule");

        var response = await RemoveAsync(main, worktree);

        Assert.False(response.Success);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.NestedRepository), response.FailureKind);
        Assert.True(File.Exists(Path.Combine(worktree, "lib", "README.md")));
        Assert.True(await IsRegisteredAsync(main, worktree));
    }

    [Fact]
    public async Task The_primary_checkout_is_never_removed()
    {
        var (main, _) = await NewWorktreeAsync("primary", "feat-primary");

        var response = await RemoveAsync(main, main, force: true);

        Assert.False(response.Success);
        Assert.Equal("CannotRemovePrimary", response.ErrorCode);
        Assert.True(File.Exists(Path.Combine(main, "README.md")));
    }

    [Fact]
    public async Task A_foreign_folder_at_a_path_that_is_not_registered_is_kept_and_not_reported_as_removed()
    {
        var (main, _) = await NewWorktreeAsync("foreign", "feat-foreign");
        var foreign = Path.Combine(_root, "features", "foreign", "not-a-worktree");
        Directory.CreateDirectory(foreign);
        await File.WriteAllTextAsync(Path.Combine(foreign, "mine.txt"), "someone's file\n");

        // No Feature storage root is given, as for any path GrayMoon does not manage: nothing may be deleted.
        var response = await RemoveAsync(main, foreign);

        Assert.False(response.Success);
        Assert.False(response.AlreadyRemoved);
        Assert.Equal(WorktreeRemovalErrorCodes.DisconnectedFolder, response.ErrorCode);
        Assert.True(response.ResidueRemaining);
        Assert.Equal("someone's file\n", await File.ReadAllTextAsync(Path.Combine(foreign, "mine.txt")));
    }

    [Fact]
    public async Task A_worktree_whose_folder_is_already_gone_is_unregistered()
    {
        var (main, worktree) = await NewWorktreeAsync("missing", "feat-missing");
        TestDirectory.Delete(worktree);

        var response = await RemoveAsync(main, worktree);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(await IsRegisteredAsync(main, worktree));
    }

    [Fact]
    public async Task A_removal_that_already_happened_answers_already_removed_so_a_lost_reply_can_be_asked_again()
    {
        var (main, worktree) = await NewWorktreeAsync("again", "feat-again");
        var first = await RemoveAsync(main, worktree);
        Assert.True(first.Success, first.ErrorMessage);
        Assert.False(first.AlreadyRemoved);

        _counter.Clear();
        var second = await RemoveAsync(main, worktree);

        Assert.True(second.Success, second.ErrorMessage);
        Assert.True(second.AlreadyRemoved);
        Assert.Equal(0, _counter.CountOf("worktree remove"));
    }

    [Fact]
    public void Nested_repository_search_ignores_the_worktrees_own_git_file_and_does_not_follow_links()
    {
        var folder = Path.Combine(_root, "search");
        Directory.CreateDirectory(Path.Combine(folder, "src", "deep"));
        File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: elsewhere\n");
        Assert.Null(GitWorktreeService.FindNestedRepository(folder));

        File.WriteAllText(Path.Combine(folder, "src", "deep", ".git"), "gitdir: elsewhere\n");
        Assert.Equal(Path.Combine("src", "deep"), GitWorktreeService.FindNestedRepository(folder));
    }

    [Fact]
    public async Task A_forced_removal_discards_the_reviewed_changes_of_a_worktree_that_is_still_on_the_reviewed_commit()
    {
        var (main, worktree) = await NewWorktreeAsync("force-same", "feat-force-same");
        var reviewedHead = GitConfigTestSupport.Git(worktree, "rev-parse HEAD").Trim();
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.txt"), "reviewed and given up\n");
        var reviewedChanges = await WorkingTreeReview.FingerprintAsync(_worktrees, main, worktree);

        var response = await RemoveAsync(main, worktree, force: true, expectedHeadSha: reviewedHead, expectedFingerprint: reviewedChanges);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.False(Directory.Exists(worktree));
    }

    /// <summary>
    /// The commit it moved to is on a branch, so no guard for lost commits keeps it. Without the expected commit it is removed.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_without_force_keeps_a_detached_worktree_that_is_on_another_commit_than_expected(bool isExpected)
    {
        var (main, worktree) = await NewWorktreeAsync("plain-moved", "feat-plain-moved");
        var expected = GitConfigTestSupport.Git(worktree, "rev-parse HEAD").Trim();
        await File.WriteAllTextAsync(Path.Combine(worktree, "later.txt"), "later\n");
        GitConfigTestSupport.Git(worktree, "add later.txt");
        GitConfigTestSupport.Git(worktree, "commit -m later");
        GitConfigTestSupport.Git(worktree, "checkout -q --detach");

        var response = await RemoveAsync(main, worktree, force: false, expectedHeadSha: isExpected ? expected : null);

        Assert.Equal((!isExpected, isExpected), (response.Success, await IsRegisteredAsync(main, worktree)));
        if (isExpected)
            Assert.Equal(nameof(WorktreeRemovalFailureKind.ChangedSinceReview), response.FailureKind);
    }

    [Fact]
    public async Task A_forced_removal_keeps_a_worktree_that_got_a_commit_after_the_review()
    {
        // The discard was authorized for what the dialog listed. A commit made since is not part of that, and the
        // files beside it are no longer the ones that were reviewed.
        var (main, worktree) = await NewWorktreeAsync("force-moved", "feat-force-moved");
        var reviewedHead = GitConfigTestSupport.Git(worktree, "rev-parse HEAD").Trim();
        await File.WriteAllTextAsync(Path.Combine(worktree, "later.txt"), "after the review\n");
        GitConfigTestSupport.Git(worktree, "add later.txt");
        GitConfigTestSupport.Git(worktree, "commit -m later");
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.txt"), "new work\n");

        var response = await RemoveAsync(main, worktree, force: true, expectedHeadSha: reviewedHead);

        Assert.False(response.Success);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.ChangedSinceReview), response.FailureKind);
        Assert.Equal("new work\n", await File.ReadAllTextAsync(Path.Combine(worktree, "work.txt")));
        Assert.True(await IsRegisteredAsync(main, worktree));
    }

    [Fact]
    public async Task Uncommitted_changes_are_named_as_the_reason_of_a_refusal_without_force()
    {
        // Why git refused is read while the removal still holds the folder exclusively, so no process may start in it.
        var (main, worktree) = await NewWorktreeAsync("reason", "feat-reason");
        var work = Path.Combine(worktree, "work.txt");
        await File.WriteAllTextAsync(work, "not committed\n");

        var response = await RemoveAsync(main, worktree);

        Assert.False(response.Success);
        Assert.Equal(WorktreeRemovalErrorCodes.UncommittedChanges, response.ErrorCode);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.UncommittedChanges), response.FailureKind);
        Assert.Equal("not committed\n", await File.ReadAllTextAsync(work));
        Assert.True(await IsRegisteredAsync(main, worktree));
    }

    /// <summary>Git's own words for it ("not a git repository: (NULL)") tell nobody what to do.</summary>
    [Theory]
    [InlineData("not a git file\n", false)]
    [InlineData("not a git file\n", true)]
    [InlineData("", false)]
    [InlineData("gitdir: gone/worktrees/x\n", false)]
    [InlineData("gitdir: gone/worktrees/x\n", true)]
    public async Task A_worktree_whose_git_file_leads_nowhere_is_kept_and_can_be_connected_again(string content, bool force)
    {
        var (main, worktree) = await NewWorktreeAsync("damaged", "feat-damaged");
        var gitFile = Path.Combine(worktree, ".git");
        File.SetAttributes(gitFile, FileAttributes.Normal); // git hides it on Windows, and a hidden file cannot be overwritten
        await File.WriteAllTextAsync(gitFile, content);

        var response = await RemoveAsync(main, worktree, force: force);

        Assert.False(response.Success);
        Assert.Equal("WorktreeUnreadable", response.ErrorCode);
        Assert.Equal(nameof(WorktreeRemovalFailureKind.GitRefusal), response.FailureKind);
        Assert.Contains(worktree, response.ErrorMessage);
        Assert.Contains($"run 'git worktree repair' in '{main}'", response.ErrorMessage);
        Assert.DoesNotContain("fatal", response.ErrorMessage);
        Assert.DoesNotContain("again.", response.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(worktree, "README.md")));

        GitConfigTestSupport.Git(main, "worktree repair");
        Assert.True((await RemoveAsync(main, worktree)).Success);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("in use by a build")]
    [InlineData("caf\u00e9 \"quoted\" -x")]
    public async Task A_refusal_after_the_unlock_locks_the_worktree_again_with_its_reason(string? reason)
    {
        // The consent to unlock was for a removal that did not happen. Without the lock, the next plain removal
        // would take a folder the person had protected.
        var (main, worktree) = await NewWorktreeAsync("relock", "feat-relock");
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.txt"), "not committed\n");
        await Lock(main, worktree, reason);
        var lockFile = Path.Combine(GitDirectoryLocator.TryReadGitDirFromWorkTree(worktree)!, "locked");
        var before = await File.ReadAllTextAsync(lockFile);

        var withoutForce = await RemoveAsync(main, worktree, unlock: true);
        Assert.Equal(WorktreeRemovalErrorCodes.UncommittedChanges, withoutForce.ErrorCode);
        Assert.Equal(before, await File.ReadAllTextAsync(lockFile));

        var notReviewed = await RemoveAsync(main, worktree, force: true, unlock: true, expectedFingerprint: "other");
        Assert.Equal(WorktreeRemovalErrorCodes.ChangedSinceReview, notReviewed.ErrorCode);
        Assert.Equal(before, await File.ReadAllTextAsync(lockFile));

        File.Delete(Path.Combine(worktree, "work.txt"));
        var later = await RemoveAsync(main, worktree);
        Assert.Equal(WorktreeRemovalErrorCodes.WorktreeLocked, later.ErrorCode);
        Assert.True(Directory.Exists(worktree));
    }

    [Theory]
    [InlineData("worktree unlock", true)]
    [InlineData("worktree remove", false)]
    public async Task A_removal_that_is_cancelled_after_git_unlocked_locks_the_worktree_again(string step, bool gitFinishesTheStep)
    {
        var (main, worktree) = await NewWorktreeAsync("relock-cancel", "feat-relock-cancel");
        await Lock(main, worktree, "mine");
        using var cancellation = new CancellationTokenSource();
        var services = new WorktreeTestServices(new CancelOn(step, cancellation, gitFinishesTheStep));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => services.Worktrees.RemoveWorktreeAsync(
            main, worktree, force: false, cancellation.Token, unlock: true));

        var (_, worktrees, _, _) = await _worktrees.ListWorktreesAsync(main, CancellationToken.None);
        var kept = GitWorktreeOccupancy.FindByPath(worktrees, worktree);
        Assert.NotNull(kept);
        Assert.True(kept.IsLocked);
        Assert.Equal("mine", kept.LockReason);
    }

    [Fact]
    public async Task A_worktree_that_was_not_locked_is_not_locked_by_a_refused_removal_with_unlock()
    {
        var (main, worktree) = await NewWorktreeAsync("never-locked", "feat-never-locked");
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.txt"), "not committed\n");

        var response = await RemoveAsync(main, worktree, unlock: true);

        Assert.Equal(WorktreeRemovalErrorCodes.UncommittedChanges, response.ErrorCode);
        var (_, worktrees, _, _) = await _worktrees.ListWorktreesAsync(main, CancellationToken.None);
        Assert.False(GitWorktreeOccupancy.FindByPath(worktrees, worktree)!.IsLocked);
    }

    private async Task Lock(string main, string worktree, string? reason)
    {
        string[] arguments = reason is null
            ? ["worktree", "lock", worktree]
            : ["worktree", "lock", "--reason", reason, worktree];
        var result = await WorktreeTestServices.NewCommandLine().RunAsync("git", arguments, main);
        Assert.Equal(0, result.ExitCode);
    }

    /// <summary>Cancels when a process with <paramref name="marker"/> in its arguments starts, before or after it did its work.</summary>
    private sealed class CancelOn(string marker, CancellationTokenSource cancellation, bool afterTheWork)
        : PassingCommandLine(WorktreeTestServices.NewCommandLine())
    {
        protected override async Task<CommandLineResult> OnRunAsync(CommandLineCall call, Func<CancellationToken, Task<CommandLineResult>> run, CancellationToken cancellationToken)
        {
            if (call.List is null || !call.Arguments.Contains(marker, StringComparison.Ordinal))
                return await run(cancellationToken);
            if (afterTheWork)
                await run(CancellationToken.None);
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }
    }

    private Task<Jobs.Response.RemoveGitWorktreeResponse> RemoveAsync(
        string main, string worktree, bool force = false, bool unlock = false, string? expectedHeadSha = null, string? expectedFingerprint = null)
        => _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = main,
            WorktreePath = worktree,
            Force = force,
            Unlock = unlock,
            ExpectedHeadSha = expectedHeadSha,
            ExpectedWorkingTreeFingerprint = expectedFingerprint,
        });

    private async Task<(string Main, string Worktree)> NewWorktreeAsync(string name, string branch, string? gitignore = null)
    {
        var main = Path.Combine(_root, name);
        GitScenarios.CommittedRepository(main);
        if (gitignore is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(main, ".gitignore"), gitignore);
            GitConfigTestSupport.Git(main, "add .gitignore");
            GitConfigTestSupport.Git(main, "commit -m ignore");
        }

        var head = (await _reader.GetHeadCommitAsync(main, CancellationToken.None))!;
        var worktree = Path.Combine(_root, "features", name, "repo");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = main,
            WorktreePath = worktree,
            BranchName = branch,
            BaseCommitSha = head,
            DivergenceBaseBranch = "main",
        });
        Assert.True(created.Success, created.ErrorMessage);
        return (main, worktree);
    }

    private async Task<bool> IsRegisteredAsync(string main, string worktree)
    {
        var (ok, worktrees, _, error) = await _worktrees.ListWorktreesAsync(main, CancellationToken.None);
        Assert.True(ok, error);
        return GitWorktreeOccupancy.FindByPath(worktrees, Path.GetFullPath(worktree)) != null;
    }

    /// <summary><c>git worktree remove</c> without the Worker, to state what git does on its own. Returns the exit code.</summary>
    private static int RawGitRemove(string main, string worktree)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git", $"worktree remove \"{worktree}\"")
        {
            WorkingDirectory = main,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = System.Diagnostics.Process.Start(psi)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    private static void MarkCherryPickInProgress(string worktree)
    {
        var gitDir = GitDirectoryLocator.TryReadGitDirFromWorkTree(worktree)!;
        File.WriteAllText(Path.Combine(gitDir, "CHERRY_PICK_HEAD"), GitConfigTestSupport.Git(worktree, "rev-parse HEAD"));
    }

    /// <summary>Detaches HEAD and commits there, so the new commit is on no branch. Returns its SHA.</summary>
    private static string CommitOnDetachedHead(string worktree)
    {
        GitConfigTestSupport.Git(worktree, "checkout --quiet --detach");
        File.WriteAllText(Path.Combine(worktree, "detached.txt"), "only here\n");
        GitConfigTestSupport.Git(worktree, "add detached.txt");
        GitConfigTestSupport.Git(worktree, "commit -m detached-work");
        return GitConfigTestSupport.Git(worktree, "rev-parse HEAD").Trim();
    }

    private static void CreateNestedRepository(string path)
    {
        GitScenarios.CommittedRepository(path, new CommitSpec(File: "inner.txt", Content: "inner\n", Message: "inner"));
    }
}
