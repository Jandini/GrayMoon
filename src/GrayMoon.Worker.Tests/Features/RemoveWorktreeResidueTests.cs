using System.Text.Json;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// D1: Worker-side residue cleanup after <c>git worktree remove</c>. Guard tests exercise
/// <see cref="GitWorktreeService.ValidateResidueRemovalGuards"/> directly (pure, no git needed); the rest use
/// real git, matching the pattern in <see cref="GitWorktreeCommandTests"/>.
/// </summary>
[Trait("Category", "Slow")]
public sealed class RemoveWorktreeResidueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-wtr-").FullName;
    private readonly GitService _git;
    private GitCliRepositoryReader _reader = null!;
    private WorktreeTestServices _services = null!;
    private GitWorktreeService _worktrees = null!;
    private readonly CreateGitWorktreeCommand _create;
    private readonly RemoveGitWorktreeCommand _remove;

    public RemoveWorktreeResidueTests()
    {
        var services = _services = new WorktreeTestServices();
        var runner = services.Runner;
        _reader = services.Reader;
        _worktrees = services.Worktrees;
        _git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, runner, _reader, new LibGit2SharpGitIgnoreService());
        _create = new CreateGitWorktreeCommand(_git, _worktrees);
        _remove = new RemoveGitWorktreeCommand(_worktrees);
    }

    public void Dispose()
    {
        TestDirectory.Delete(_root);
    }

    // ---- Safety guards (pure, one test per guard) --------------------------------------------------

    [Fact]
    public void Guard_fails_when_worktree_path_is_outside_the_feature_storage_root()
    {
        var storageRoot = Path.Combine(_root, "guard1", "features");
        var featureRoot = Path.Combine(storageRoot, "FeatureA");
        var outsidePath = Path.Combine(_root, "guard1", "elsewhere", "repo");

        var failure = GitWorktreeService.ValidateResidueRemovalGuards(
            worktreePath: outsidePath,
            mainRepositoryPath: Path.Combine(_root, "guard1", "main"),
            featureRootPath: featureRoot,
            featureStorageRoot: storageRoot,
            isRegisteredWorktree: false);

        Assert.NotNull(failure);
        Assert.Contains("not under", failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Guard_fails_when_worktree_path_is_the_primary_checkout()
    {
        var storageRoot = Path.Combine(_root, "guard2", "features");
        var featureRoot = Path.Combine(storageRoot, "FeatureA");
        var worktreePath = Path.Combine(featureRoot, "repo");

        var failure = GitWorktreeService.ValidateResidueRemovalGuards(
            worktreePath: worktreePath,
            mainRepositoryPath: worktreePath,
            featureRootPath: featureRoot,
            featureStorageRoot: storageRoot,
            isRegisteredWorktree: false);

        Assert.NotNull(failure);
        Assert.Contains("primary", failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Guard_fails_when_path_is_still_a_registered_worktree()
    {
        var storageRoot = Path.Combine(_root, "guard3", "features");
        var featureRoot = Path.Combine(storageRoot, "FeatureA");
        var worktreePath = Path.Combine(featureRoot, "repo");

        var failure = GitWorktreeService.ValidateResidueRemovalGuards(
            worktreePath: worktreePath,
            mainRepositoryPath: Path.Combine(_root, "guard3", "main"),
            featureRootPath: featureRoot,
            featureStorageRoot: storageRoot,
            isRegisteredWorktree: true);

        Assert.NotNull(failure);
        Assert.Contains("registered", failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Guard_fails_when_worktree_folder_has_a_top_level_git_directory()
    {
        var storageRoot = Path.Combine(_root, "guard4", "features");
        var featureRoot = Path.Combine(storageRoot, "FeatureA");
        var worktreePath = Path.Combine(featureRoot, "repo");
        Directory.CreateDirectory(Path.Combine(worktreePath, ".git"));

        var failure = GitWorktreeService.ValidateResidueRemovalGuards(
            worktreePath: worktreePath,
            mainRepositoryPath: Path.Combine(_root, "guard4", "main"),
            featureRootPath: featureRoot,
            featureStorageRoot: storageRoot,
            isRegisteredWorktree: false);

        Assert.NotNull(failure);
        Assert.Contains(".git", failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Guard_fails_when_worktree_path_is_too_shallow_under_the_storage_root()
    {
        var storageRoot = Path.Combine(_root, "guard5", "features");
        var worktreePath = Path.Combine(storageRoot, "OnlyOneLevel");

        var failure = GitWorktreeService.ValidateResidueRemovalGuards(
            worktreePath: worktreePath,
            mainRepositoryPath: Path.Combine(_root, "guard5", "main"),
            featureRootPath: Path.Combine(storageRoot, "FeatureA"),
            featureStorageRoot: storageRoot,
            isRegisteredWorktree: false);

        Assert.NotNull(failure);
        Assert.Contains("shallow", failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Guard_passes_for_a_well_formed_feature_repo_path()
    {
        var storageRoot = Path.Combine(_root, "guard6", "features");
        var featureRoot = Path.Combine(storageRoot, "FeatureA");
        var worktreePath = Path.Combine(featureRoot, "repo");

        var failure = GitWorktreeService.ValidateResidueRemovalGuards(
            worktreePath: worktreePath,
            mainRepositoryPath: Path.Combine(_root, "guard6", "main"),
            featureRootPath: featureRoot,
            featureStorageRoot: storageRoot,
            isRegisteredWorktree: false);

        Assert.Null(failure);
    }

    // ---- Residue cleanup, real git -----------------------------------------------------------------

    [Fact]
    public async Task A_folder_that_was_disconnected_outside_GrayMoon_is_kept_and_named_until_the_person_deletes_it()
    {
        var mainPath = Path.Combine(_root, "main1");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var storageRoot = Path.Combine(_root, "features");
        var featureRoot = Path.Combine(storageRoot, "orphan-feat");
        var worktreePath = Path.Combine(featureRoot, "main1");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "orphan-feat",
            BaseCommitSha = head,
        });
        Assert.True(created.Success, created.ErrorMessage);
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "build.log"), "output\n");

        // The main repository was deleted and cloned again, or a removal was cut off before it could be recorded:
        // nothing says whether build.log is residue or work.
        UnregisterWorktreeAdminFolder(mainPath);
        Assert.True(Directory.Exists(worktreePath));

        var result = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            FeatureRootPath = featureRoot,
            FeatureStorageRoot = storageRoot,
        });

        Assert.False(result.Success);
        Assert.Equal("DisconnectedFolder", result.ErrorCode);
        Assert.Equal("DisconnectedFolder", result.FailureKind);
        Assert.Equal(
            "This folder is no longer connected to its repository, so GrayMoon cannot tell whether it holds work. It was kept. "
            + "Check it and delete it yourself.",
            result.ErrorMessage);
        Assert.True(result.ResidueRemaining);
        Assert.Contains("build.log", result.ResidueSampleFiles!);
        Assert.Equal("output\n", await File.ReadAllTextAsync(Path.Combine(worktreePath, "build.log")));

        TestDirectory.Delete(worktreePath);
        var again = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            FeatureRootPath = featureRoot,
            FeatureStorageRoot = storageRoot,
        });
        Assert.True(again.Success, again.ErrorMessage);
        Assert.True(again.AlreadyRemoved);
        // The Feature root had only this one repo folder, so it is now empty and removed too.
        Assert.False(Directory.Exists(featureRoot));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disconnected_folder_is_kept_with_and_without_force_and_without_Feature_paths(bool force)
    {
        var (mainPath, worktreePath, _, _) = await NewDisconnectedWorktreeAsync("force-" + force);
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "work.txt"), "work\n");

        var result = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest { MainRepositoryPath = mainPath, WorktreePath = worktreePath, Force = force });

        Assert.False(result.Success);
        Assert.Equal("DisconnectedFolder", result.ErrorCode);
        Assert.True(File.Exists(Path.Combine(worktreePath, "work.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disconnected_folder_with_the_record_of_an_earlier_removal_is_cleaned(bool markerOfTheWholeFeature)
    {
        var (mainPath, worktreePath, featureRoot, storageRoot) = await NewDisconnectedWorktreeAsync("recorded");
        var marked = markerOfTheWholeFeature ? featureRoot : worktreePath;
        WriteMarker(marked, marked);

        var result = await RemoveFromFeatureAsync(mainPath, worktreePath, featureRoot, storageRoot);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.AlreadyRemoved);
        Assert.False(Directory.Exists(worktreePath));
    }

    [Fact]
    public async Task A_marker_that_names_another_folder_is_not_a_record()
    {
        var (mainPath, worktreePath, featureRoot, storageRoot) = await NewDisconnectedWorktreeAsync("copied");
        WriteMarker(worktreePath, Path.Combine(storageRoot, "another"));

        var result = await RemoveFromFeatureAsync(mainPath, worktreePath, featureRoot, storageRoot);

        Assert.Equal("DisconnectedFolder", result.ErrorCode);
        Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("cloned-later")]
    public async Task A_repository_in_a_marked_folder_is_never_deleted(string relative)
    {
        var (mainPath, worktreePath, featureRoot, storageRoot) = await NewDisconnectedWorktreeAsync("cloned");
        TestDirectory.Delete(worktreePath);
        GitScenarios.CommittedRepository(Path.Combine(worktreePath, relative));
        WriteMarker(worktreePath, worktreePath);

        var result = await RemoveFromFeatureAsync(mainPath, worktreePath, featureRoot, storageRoot);

        Assert.False(result.Success);
        Assert.Equal("NestedRepository", result.ErrorCode);
        Assert.True(File.Exists(Path.Combine(worktreePath, relative, "README.md")));
    }

    [Fact]
    public async Task An_empty_disconnected_folder_is_cleaned()
    {
        var (mainPath, worktreePath, featureRoot, storageRoot) = await NewDisconnectedWorktreeAsync("empty");
        TestDirectory.Delete(worktreePath);
        Directory.CreateDirectory(Path.Combine(worktreePath, "src", "empty"));

        var result = await RemoveFromFeatureAsync(mainPath, worktreePath, featureRoot, storageRoot);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(Directory.Exists(worktreePath));
    }

    [Fact]
    public async Task Files_a_removal_could_not_delete_are_recorded_and_cleaned_by_the_next_call()
    {
        if (!OperatingSystem.IsWindows())
            return; // Open files only block deletes on Windows.

        var (mainPath, worktreePath, featureRoot, storageRoot) = await NewWorktreeAsync("own-residue");
        await File.WriteAllTextAsync(Path.Combine(mainPath, ".git", "info", "exclude"), "open.log\n");
        var open = Path.Combine(worktreePath, "open.log");
        await File.WriteAllTextAsync(open, "x\n");
        using (new FileStream(open, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var first = await RemoveFromFeatureAsync(mainPath, worktreePath, featureRoot, storageRoot);
            Assert.True(first.Success, first.ErrorMessage);
            Assert.True(first.ResidueRemaining);
            Assert.Equal(1, first.ResidueFileCount);
        }

        var second = await RemoveFromFeatureAsync(mainPath, worktreePath, featureRoot, storageRoot);

        Assert.True(second.Success, second.ErrorMessage);
        Assert.True(second.AlreadyRemoved);
        Assert.False(second.ResidueRemaining);
        Assert.False(Directory.Exists(featureRoot));
    }

    [Fact]
    public async Task An_inspection_tells_a_leftover_of_our_removal_from_a_gone_folder_and_from_unknown_content()
    {
        var (mainPath, worktreePath, _, _) = await NewWorktreeAsync("asked-again");
        var inspect = new InspectWorktreeCommand(_worktrees);
        Task<InspectWorktreeResponse> AskAsync() => inspect.ExecuteAsync(new InspectWorktreeRequest { MainRepositoryPath = mainPath, WorktreePath = worktreePath });

        var registered = await AskAsync();
        Assert.True(registered is { IsRegistered: true, Exists: true, IsRemovalLeftover: null });

        UnregisterWorktreeAdminFolder(mainPath);
        var unknown = await AskAsync();
        Assert.True(unknown is { IsRegistered: false, Exists: true, IsRemovalLeftover: false });

        WriteMarker(worktreePath, worktreePath);
        var leftover = await AskAsync();
        Assert.True(leftover is { IsRegistered: false, Exists: true, IsRemovalLeftover: true });

        TestDirectory.Delete(worktreePath);
        var gone = await AskAsync();
        Assert.True(gone is { IsRegistered: false, Exists: false, IsRemovalLeftover: null, Error: null });
    }

    [Fact]
    public async Task An_inspection_during_the_removal_says_ask_again_instead_of_unknown_content()
    {
        var (mainPath, worktreePath, _, _) = await NewDisconnectedWorktreeAsync("asked-too-early");
        using var removal = await _services.Access.AcquireExclusiveAsync([worktreePath], CancellationToken.None);

        var asked = await new InspectWorktreeCommand(_worktrees).ExecuteAsync(
            new InspectWorktreeRequest { MainRepositoryPath = mainPath, WorktreePath = worktreePath });

        Assert.True(asked is { IsRegistered: false, Exists: true, IsRemovalLeftover: null });
        Assert.Contains("being removed", asked.Error);
    }

    [Fact]
    public async Task Leftovers_of_the_root_worktree_are_recorded_too()
    {
        if (!OperatingSystem.IsWindows())
            return; // Open files only block deletes on Windows.

        // The Feature root is itself a worktree: only the folder cleanup may delete it, and it needs the record.
        var mainPath = Path.Combine(_root, "repo-root");
        GitScenarios.CommittedRepository(mainPath);
        await File.WriteAllTextAsync(Path.Combine(mainPath, ".git", "info", "exclude"), "open.log\n");
        var storageRoot = Path.Combine(_root, "features");
        var worktreePath = Path.Combine(storageRoot, "rooted");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "rooted",
            BaseCommitSha = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None),
        });
        Assert.True(created.Success, created.ErrorMessage);
        var open = Path.Combine(worktreePath, "open.log");
        await File.WriteAllTextAsync(open, "x\n");
        using (new FileStream(open, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var removed = await RemoveFromFeatureAsync(mainPath, worktreePath, worktreePath, storageRoot);
            Assert.True(removed.Success, removed.ErrorMessage);
            Assert.True(removed.ResidueRemaining);
        }

        var asked = await new InspectWorktreeCommand(_worktrees).ExecuteAsync(
            new InspectWorktreeRequest { MainRepositoryPath = mainPath, WorktreePath = worktreePath });
        Assert.True(asked.IsRemovalLeftover);
        Assert.True(PendingDeleteMarker.TryRead(worktreePath)!.Names(worktreePath));
    }

    private Task<RemoveGitWorktreeResponse> RemoveFromFeatureAsync(string mainPath, string worktreePath, string featureRoot, string storageRoot)
        => _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            FeatureRootPath = featureRoot,
            FeatureStorageRoot = storageRoot,
        });

    private static void WriteMarker(string folder, string namedFolder)
        => File.WriteAllText(
            Path.Combine(folder, PendingDeleteMarker.FileName),
            new PendingDeleteMarker(namedFolder, "Shop", null, DateTime.UtcNow).Render());

    private async Task<(string Main, string Worktree, string FeatureRoot, string StorageRoot)> NewWorktreeAsync(string feature)
    {
        var mainPath = Path.Combine(_root, "repo-" + feature);
        GitScenarios.CommittedRepository(mainPath);
        var storageRoot = Path.Combine(_root, "features");
        var featureRoot = Path.Combine(storageRoot, feature);
        var worktreePath = Path.Combine(featureRoot, "repo");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = feature,
            BaseCommitSha = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None),
        });
        Assert.True(created.Success, created.ErrorMessage);
        return (mainPath, worktreePath, featureRoot, storageRoot);
    }

    private async Task<(string Main, string Worktree, string FeatureRoot, string StorageRoot)> NewDisconnectedWorktreeAsync(string feature)
    {
        var worktree = await NewWorktreeAsync(feature);
        UnregisterWorktreeAdminFolder(worktree.Main);
        return worktree;
    }

    [Fact]
    public async Task Locked_file_produces_residue_remaining_with_sample()
    {
        var mainPath = Path.Combine(_root, "main2");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var storageRoot = Path.Combine(_root, "features");
        var featureRoot = Path.Combine(storageRoot, "locked-feat");
        var worktreePath = Path.Combine(featureRoot, "main2");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "locked-feat",
            BaseCommitSha = head,
        });
        Assert.True(created.Success, created.ErrorMessage);

        // The file to be locked lives in its own subfolder so that, on the Linux branch below, only
        // that subfolder's write permission is removed; README.md and the .git file next to it in
        // worktreePath must still be deletable, matching the single-residue-file assertion below.
        var lockedDir = Path.Combine(worktreePath, "locked-dir");
        Directory.CreateDirectory(lockedDir);
        var lockedFilePath = Path.Combine(lockedDir, "locked.bin");
        await File.WriteAllTextAsync(lockedFilePath, "locked\n");

        var fingerprint = await WorkingTreeReview.FingerprintAsync(_worktrees, mainPath, worktreePath);
        RemoveGitWorktreeResponse result;
        if (OperatingSystem.IsWindows())
        {
            // Windows blocks deleting a file while another handle still has it open.
            using var openHandle = new FileStream(lockedFilePath, FileMode.Open, FileAccess.Read, FileShare.None);
            result = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
            {
                MainRepositoryPath = mainPath,
                WorktreePath = worktreePath,
                Force = true,
                ExpectedHeadSha = head,
                ExpectedWorkingTreeFingerprint = fingerprint,
                FeatureRootPath = featureRoot,
                FeatureStorageRoot = storageRoot,
            });
        }
        else
        {
            // Linux lets a process unlink a file it still has open (the inode survives until the last
            // handle closes), so an open handle proves nothing there. Unix instead requires write
            // access on the containing directory to remove an entry from it, so removing the write
            // bit on lockedDir produces a genuine, equivalent "cannot delete this" failure.
            var originalMode = File.GetUnixFileMode(lockedDir);
            File.SetUnixFileMode(lockedDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                result = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
                {
                    MainRepositoryPath = mainPath,
                    WorktreePath = worktreePath,
                    Force = true,
                    ExpectedHeadSha = head,
                    ExpectedWorkingTreeFingerprint = fingerprint,
                    FeatureRootPath = featureRoot,
                    FeatureStorageRoot = storageRoot,
                });
            }
            finally
            {
                File.SetUnixFileMode(lockedDir, originalMode);
            }
        }

        // Git unregisters the worktree even when it cannot finish deleting the folder on disk; the
        // call is still reported as a successful remove, with the leftover file called out honestly.
        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.ResidueRemaining);
        Assert.Equal(1, result.ResidueFileCount);
        Assert.NotNull(result.ResidueSampleFiles);
        Assert.Contains("locked.bin", Assert.Single(result.ResidueSampleFiles!));
        Assert.NotNull(result.ResidueMessage);
    }

    [Fact]
    public async Task Files_that_can_be_deleted_are_deleted_however_many_locked_files_there_are()
    {
        var (main, worktree, featureRoot, storageRoot) = await NewWorktreeAsync("many-locked");
        var head = await _reader.GetHeadCommitAsync(main, CancellationToken.None);

        // Three locked files whose retries, one after the other, take longer than the time limit of the cleanup.
        var lockedFolders = Enumerable.Range(1, 3).Select(i => Path.Combine(worktree, $"locked-{i}")).ToList();
        foreach (var folder in lockedFolders)
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "locked.bin"), "locked\n");
        }

        // Many, because Linux lists a folder in any order: some of them come after the locked ones.
        for (var i = 0; i < 40; i++)
            await File.WriteAllTextAsync(Path.Combine(worktree, $"open-{i}.txt"), "open\n");

        var fingerprint = await WorkingTreeReview.FingerprintAsync(_worktrees, main, worktree);
        var handles = new List<FileStream>();
        RemoveGitWorktreeResponse result;
        try
        {
            // The same two kinds of "cannot delete this" as in the test above.
            foreach (var folder in lockedFolders)
            {
                if (OperatingSystem.IsWindows())
                    handles.Add(new FileStream(Path.Combine(folder, "locked.bin"), FileMode.Open, FileAccess.Read, FileShare.None));
                else
                    File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            result = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
            {
                MainRepositoryPath = main,
                WorktreePath = worktree,
                Force = true,
                ExpectedHeadSha = head,
                ExpectedWorkingTreeFingerprint = fingerprint,
                FeatureRootPath = featureRoot,
                FeatureStorageRoot = storageRoot,
            });
        }
        finally
        {
            handles.ForEach(h => h.Dispose());
            if (!OperatingSystem.IsWindows())
            {
                foreach (var folder in lockedFolders)
                    File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(3, result.ResidueFileCount);
        Assert.All(result.ResidueSampleFiles!, file => Assert.EndsWith("locked.bin", file));
        Assert.Empty(Directory.EnumerateFiles(worktree, "open-*"));
    }

    [Fact]
    public async Task Feature_root_is_removed_only_when_it_becomes_empty()
    {
        var mainPath = Path.Combine(_root, "main3");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var storageRoot = Path.Combine(_root, "features");
        var featureRoot = Path.Combine(storageRoot, "two-repo-feat");
        var worktreePathA = Path.Combine(featureRoot, "repoA");
        var worktreePathB = Path.Combine(featureRoot, "repoB");
        foreach (var (path, branch) in new[] { (worktreePathA, "two-repo-a"), (worktreePathB, "two-repo-b") })
        {
            var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
            {
                MainRepositoryPath = mainPath,
                WorktreePath = path,
                BranchName = branch,
                BaseCommitSha = head,
            });
            Assert.True(created.Success, created.ErrorMessage);
        }

        var firstRemove = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePathA,
            FeatureRootPath = featureRoot,
            FeatureStorageRoot = storageRoot,
        });
        Assert.True(firstRemove.Success, firstRemove.ErrorMessage);
        Assert.False(firstRemove.ResidueRemaining);
        Assert.True(Directory.Exists(featureRoot), "Feature root still has repoB's worktree and must stay.");

        var secondRemove = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePathB,
            FeatureRootPath = featureRoot,
            FeatureStorageRoot = storageRoot,
        });
        Assert.True(secondRemove.Success, secondRemove.ErrorMessage);
        Assert.False(secondRemove.ResidueRemaining);
        Assert.False(Directory.Exists(featureRoot), "Feature root is now empty and should be removed.");
    }

    [Fact]
    public async Task Create_into_an_existing_empty_folder_succeeds()
    {
        var mainPath = Path.Combine(_root, "main4");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var worktreePath = Path.Combine(_root, "features", "empty-feat", "main4");
        Directory.CreateDirectory(worktreePath);

        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "empty-feat",
            BaseCommitSha = head,
        });

        Assert.True(created.Success, created.ErrorMessage);
        Assert.False(created.AlreadyExisted);
    }

    [Fact]
    public async Task Create_into_an_existing_non_empty_folder_still_fails()
    {
        var mainPath = Path.Combine(_root, "main5");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var worktreePath = Path.Combine(_root, "features", "nonempty-feat", "main5");
        Directory.CreateDirectory(worktreePath);
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "already-here.txt"), "x\n");

        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "nonempty-feat",
            BaseCommitSha = head,
        });

        Assert.False(created.Success);
        Assert.Equal("PathExists", created.ErrorCode);
    }

    [Fact]
    public async Task Junction_inside_worktree_is_removed_without_entering_it_and_target_survives()
    {
        var mainPath = Path.Combine(_root, "main6");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var storageRoot = Path.Combine(_root, "features");
        var featureRoot = Path.Combine(storageRoot, "junction-feat");
        var worktreePath = Path.Combine(featureRoot, "main6");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "junction-feat",
            BaseCommitSha = head,
        });
        Assert.True(created.Success, created.ErrorMessage);

        var targetDir = Path.Combine(_root, "outside-target");
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, "kept.txt");
        await File.WriteAllTextAsync(targetFile, "keep me\n");
        var junctionPath = Path.Combine(worktreePath, "link-out");
        await CreateJunctionAsync(junctionPath, targetDir);

        UnregisterWorktreeAdminFolder(mainPath);
        WriteMarker(worktreePath, worktreePath);

        var result = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            FeatureRootPath = featureRoot,
            FeatureStorageRoot = storageRoot,
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(result.ResidueRemaining);
        Assert.False(Directory.Exists(worktreePath));
        Assert.True(File.Exists(targetFile), "The junction target must survive cleanup.");
        Assert.Equal("keep me\n".ReplaceLineEndings(), (await File.ReadAllTextAsync(targetFile)).ReplaceLineEndings());
    }

    // ---- D5: locked worktrees -------------------------------------------------------------------------

    [Fact]
    public async Task Locked_worktree_is_removed_when_unlock_is_true()
    {
        var mainPath = Path.Combine(_root, "main8");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var worktreePath = Path.Combine(_root, "features", "locked-unlock-feat", "main8");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "locked-unlock-feat",
            BaseCommitSha = head,
        });
        Assert.True(created.Success, created.ErrorMessage);
        await RunGitAsync(mainPath, $"worktree lock --reason testing \"{worktreePath}\"");

        var result = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            Unlock = true,
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(Directory.Exists(worktreePath));
        var (listOk, worktrees, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.True(listOk);
        Assert.DoesNotContain(worktrees, w => string.Equals(
            Path.GetFullPath(w.WorktreePath ?? ""), Path.GetFullPath(worktreePath), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Locked_worktree_remove_fails_without_unlock_and_stays_locked()
    {
        var mainPath = Path.Combine(_root, "main9");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var worktreePath = Path.Combine(_root, "features", "locked-no-unlock-feat", "main9");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "locked-no-unlock-feat",
            BaseCommitSha = head,
        });
        Assert.True(created.Success, created.ErrorMessage);
        await RunGitAsync(mainPath, $"worktree lock --reason testing \"{worktreePath}\"");

        var result = await _remove.ExecuteAsync(new RemoveGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
        });

        Assert.False(result.Success);
        Assert.True(Directory.Exists(worktreePath));
        var (listOk, worktrees, _, _) = await _worktrees.ListWorktreesAsync(mainPath, CancellationToken.None);
        Assert.True(listOk);
        var still = worktrees.Single(w => string.Equals(
            Path.GetFullPath(w.WorktreePath ?? ""), Path.GetFullPath(worktreePath), StringComparison.OrdinalIgnoreCase));
        Assert.True(still.IsLocked);
    }

    // ---- Worker compatibility -----------------------------------------------------------------------

    [Fact]
    public void Old_app_request_without_feature_storage_fields_still_deserializes()
    {
        const string oldShapeJson = """{"mainRepositoryPath":"C:\\repo","worktreePath":"C:\\repo\\wt","force":true}""";

        var request = JsonSerializer.Deserialize<RemoveGitWorktreeRequest>(oldShapeJson, WorkerJsonOptions.SerializerOptions);

        Assert.NotNull(request);
        Assert.Equal("C:\\repo", request!.MainRepositoryPath);
        Assert.True(request.Force);
        Assert.Null(request.FeatureRootPath);
        Assert.Null(request.FeatureStorageRoot);
        Assert.False(request.Unlock);
    }

    [Fact]
    public async Task Old_app_request_without_feature_storage_fields_leaves_leftover_folder_in_place()
    {
        // An old App that does not send featureStorageRoot: no residue deletion, only an honest report.
        var mainPath = Path.Combine(_root, "main7");
        Directory.CreateDirectory(mainPath);
        await InitGitWithCommitAsync(mainPath);
        var head = await _reader.GetHeadCommitAsync(mainPath, CancellationToken.None);

        var worktreePath = Path.Combine(_root, "features", "old-app-feat", "main7");
        var created = await _create.ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = mainPath,
            WorktreePath = worktreePath,
            BranchName = "old-app-feat",
            BaseCommitSha = head,
        });
        Assert.True(created.Success, created.ErrorMessage);
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "build.log"), "output\n");
        UnregisterWorktreeAdminFolder(mainPath);

        // Equivalent to deserializing an old App's request JSON, which simply has no
        // featureRootPath/featureStorageRoot properties at all.
        var request = new RemoveGitWorktreeRequest { MainRepositoryPath = mainPath, WorktreePath = worktreePath };

        var result = await _remove.ExecuteAsync(request);

        Assert.False(result.Success);
        Assert.Equal("DisconnectedFolder", result.ErrorCode);
        Assert.True(result.ResidueRemaining);
        Assert.NotNull(result.ResidueMessage);
        Assert.True(File.Exists(Path.Combine(worktreePath, "build.log")), "Without the Feature storage fields, nothing should be deleted.");
    }

    [Fact]
    public void Old_worker_response_json_without_residue_fields_still_deserializes()
    {
        const string oldShapeJson = """{"success":true,"errorCode":null,"errorMessage":null,"alreadyRemoved":false}""";

        var response = JsonSerializer.Deserialize<RemoveGitWorktreeResponse>(oldShapeJson, WorkerJsonOptions.SerializerOptions);

        Assert.NotNull(response);
        Assert.True(response!.Success);
        Assert.False(response.AlreadyRemoved);
        Assert.False(response.ResidueRemaining);
        Assert.Equal(0, response.ResidueFileCount);
        Assert.Null(response.ResidueSampleFiles);
        Assert.Null(response.ResidueMessage);
    }

    // ---- helpers --------------------------------------------------------------------------------

    private static void UnregisterWorktreeAdminFolder(string mainRepositoryPath)
    {
        var adminRoot = Path.Combine(mainRepositoryPath, ".git", "worktrees");
        var entry = Directory.GetDirectories(adminRoot).Single();
        Directory.Delete(entry, true);
    }

    internal static async Task CreateJunctionAsync(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // NTFS junctions have no managed .NET API; mklink /J is the standard way to create one.
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd");
            await p.WaitForExitAsync();
            if (p.ExitCode != 0)
                throw new InvalidOperationException($"mklink /J failed: {await p.StandardError.ReadToEndAsync()}");
            return;
        }

        // Linux has no junction concept, only symlinks. A directory symlink exercises the exact same
        // GitService code path as a Windows junction: both are reported with FileAttributes.ReparsePoint,
        // and the residue walk skips the link itself without entering it on either platform.
        Directory.CreateSymbolicLink(linkPath, targetPath);
        await Task.CompletedTask;
    }

    private static Task InitGitWithCommitAsync(string repoPath)
    {
        GitScenarios.CommittedRepository(repoPath);
        return Task.CompletedTask;
    }

    private static async Task RunGitAsync(string repoPath, string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "git",
            Arguments = args,
            WorkingDirectory = repoPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git");
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"git {args} failed: {await p.StandardError.ReadToEndAsync()}");
    }
}
