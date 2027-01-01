using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// <see cref="FeatureFolderCleaner"/>, <see cref="PendingDeleteMarker"/> and the two commands built on them: a removed
/// Feature's leftover folder is deleted, or marked pending deletion while a file is still in use, and the sweep later
/// deletes only folders that are marked, match their marker and do not belong to a live Feature.
/// </summary>
public sealed class FeatureFolderCleanerTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("graymoon-ffc-").FullName;
    private readonly string _storageRoot;
    private readonly FeatureFolderCleaner _cleaner = new(NullLogger<FeatureFolderCleaner>.Instance, new GrayMoon.Worker.Services.RepositoryAccess(NullLogger<GrayMoon.Worker.Services.RepositoryAccess>.Instance));

    public FeatureFolderCleanerTests()
    {
        _storageRoot = Path.Combine(_temp, "Shop", "features");
        Directory.CreateDirectory(_storageRoot);
    }

    public void Dispose()
    {
        TestDirectory.Delete(_temp);
    }

    [Fact]
    public async Task Removes_a_leftover_folder_with_no_open_files()
    {
        var root = CreateFeature("login-fix", ("Api/src/a.cs", "x"), ("Web/readme.md", "y"));

        var result = await _cleaner.CleanupAsync(_storageRoot, root, "Shop", "login-fix", retry: false, requireMarker: false, CancellationToken.None,
            removedWorktreePaths: [Path.Combine(root, "Api"), Path.Combine(root, "Web")]);

        Assert.Equal(FeatureFolderCleanupOutcome.Removed, result.Outcome);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task Missing_folder_counts_as_removed()
    {
        var result = await _cleaner.CleanupAsync(_storageRoot, Path.Combine(_storageRoot, "gone"), null, null, retry: false, requireMarker: false, CancellationToken.None);

        Assert.Equal(FeatureFolderCleanupOutcome.Removed, result.Outcome);
    }

    [Fact]
    public async Task Open_file_leaves_the_folder_marked_and_a_later_pass_removes_it()
    {
        if (!OperatingSystem.IsWindows())
            return; // Open files only block deletes on Windows.

        var root = CreateFeature("login-fix", ("Api/locked.txt", "x"), ("Api/free.txt", "y"));
        var lockedPath = Path.Combine(root, "Api", "locked.txt");

        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var first = await _cleaner.CleanupAsync(
                _storageRoot, root, "Shop", "login-fix", retry: false, requireMarker: false, CancellationToken.None,
                removedWorktreePaths: [Path.Combine(root, "Api")]);

            Assert.Equal(FeatureFolderCleanupOutcome.PendingDeletion, first.Outcome);
            Assert.Equal(1, first.RemainingFileCount);
            Assert.False(File.Exists(Path.Combine(root, "Api", "free.txt")));

            var marker = PendingDeleteMarker.TryRead(root);
            Assert.NotNull(marker);
            Assert.Equal(root, marker.Folder, ignoreCase: true);
            Assert.Equal("Shop", marker.Workspace);
            Assert.Equal("login-fix", marker.Feature);
            Assert.True(File.Exists(Path.Combine(root, "Api", PendingDeleteMarker.FileName)));
        }

        var second = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None);

        Assert.Equal(FeatureFolderCleanupOutcome.Removed, second.Outcome);
        Assert.False(Directory.Exists(root));
    }

    /// <summary>
    /// A claim that fails means that the Worker still works in the folder, a create of a new worktree for example. The check of
    /// the folder is then out of date, and a marker written now would vouch for whatever that work leaves there.
    /// </summary>
    [Theory]
    [InlineData(null, FeatureFolderCleanupOutcome.Refused)]
    [InlineData("Shop", FeatureFolderCleanupOutcome.PendingDeletion)]
    [InlineData("Elsewhere", FeatureFolderCleanupOutcome.Refused)]
    public async Task A_claim_that_fails_deletes_nothing_and_writes_no_marker(string? markedFor, FeatureFolderCleanupOutcome expected)
    {
        var root = CreateFeature("login-fix", ("Api/a.txt", "x"));
        if (markedFor != null)
            WriteMarker(root, root, workspace: markedFor);
        var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ToDictionary(f => f, File.ReadAllText);
        var cleaner = new FeatureFolderCleaner(NullLogger<FeatureFolderCleaner>.Instance, new FailingClaims());

        var result = await cleaner.CleanupAsync(
            _storageRoot, root, "Shop", "login-fix", retry: false, requireMarker: false, CancellationToken.None,
            removedWorktreePaths: [Path.Combine(root, "Api")]);

        Assert.Equal(before, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ToDictionary(f => f, File.ReadAllText));
        Assert.Equal(expected, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    /// <summary>A holder inside the Worker that does not let go: every claim runs into its time limit.</summary>
    private sealed class FailingClaims : IRepositoryAccess
    {
        public Task<IRepositoryExclusiveScope> AcquireExclusiveAsync(
            IReadOnlyCollection<string> paths, CancellationToken cancellationToken, RepositoryAccessTimings? timings = null)
            => throw new RepositoryAccessException("still held");

        public IRepositoryAccessLease? TryAcquireShared(
            string path, RepositoryAccessKind kind, Action? forceTerminate = null, IRepositoryExclusiveScope? owner = null) => throw new NotSupportedException();

        public IDisposable RegisterReleasable(string path, IReleasable releasable) => throw new NotSupportedException();

        public IDisposable RegisterAncestorObserver(string path, IRepositoryAccessObserver observer) => throw new NotSupportedException();

        public bool IsUnderRemoval(string path) => false;
    }

    [Fact]
    public async Task Rewritten_marker_keeps_the_original_names_and_time()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = CreateFeature("login-fix", ("Api/locked.txt", "x"));
        var markedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await File.WriteAllTextAsync(
            Path.Combine(root, PendingDeleteMarker.FileName),
            new PendingDeleteMarker(root, "Shop", "login-fix", markedUtc).Render());

        using (new FileStream(Path.Combine(root, "Api", "locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None);
            Assert.Equal(FeatureFolderCleanupOutcome.PendingDeletion, result.Outcome);
        }

        var marker = PendingDeleteMarker.TryRead(root);
        Assert.NotNull(marker);
        Assert.Equal("Shop", marker.Workspace);
        Assert.Equal("login-fix", marker.Feature);
        Assert.Equal(markedUtc, marker.MarkedUtc);
    }

    [Fact]
    public async Task Refuses_a_folder_that_holds_a_git_repository()
    {
        var root = CreateFeature("cloned", ("Api/readme.md", "x"));
        Directory.CreateDirectory(Path.Combine(root, "Api", ".git"));

        var result = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None);

        Assert.Equal(FeatureFolderCleanupOutcome.Refused, result.Outcome);
        Assert.True(File.Exists(Path.Combine(root, "Api", "readme.md")));
        Assert.Null(PendingDeleteMarker.TryRead(root));
    }

    [Fact]
    public async Task Refuses_a_worktree_that_is_still_registered()
    {
        var root = CreateFeature("live", ("Api/readme.md", "x"));
        var adminDir = Path.Combine(_temp, "main", ".git", "worktrees", "Api");
        Directory.CreateDirectory(adminDir);
        await File.WriteAllTextAsync(Path.Combine(root, "Api", ".git"), $"gitdir: {adminDir}\n");

        var result = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None);

        Assert.Equal(FeatureFolderCleanupOutcome.Refused, result.Outcome);
        Assert.True(File.Exists(Path.Combine(root, "Api", "readme.md")));
    }

    [Fact]
    public async Task Refuses_and_names_a_worktree_whose_registration_is_gone_without_a_record_of_its_removal()
    {
        var root = CreateDisconnectedFeature("stale", "Api", "Web");
        var command = new CleanupFeatureFolderCommand(_cleaner);

        var response = await command.ExecuteAsync(new CleanupFeatureFolderRequest
        {
            FeatureStorageRoot = _storageRoot,
            FeatureRootPath = root,
            RemovedWorktreePaths = [Path.Combine(root, "Api")],
        });

        Assert.Equal(nameof(FeatureFolderCleanupOutcome.Refused), response.Outcome);
        Assert.Equal("DisconnectedFolder", response.ErrorCode);
        Assert.StartsWith("Web: This folder is no longer connected to its repository", response.Message);
        Assert.True(File.Exists(Path.Combine(root, "Web", "readme.md")));
        Assert.True(File.Exists(Path.Combine(root, "Api", "readme.md")));
        Assert.Null(PendingDeleteMarker.TryRead(root));
    }

    [Fact]
    public async Task Deletes_a_worktree_whose_registration_is_gone_when_the_App_recorded_its_removal()
    {
        var root = CreateDisconnectedFeature("stale", "Api", "Web");

        var result = await _cleaner.CleanupAsync(
            _storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None,
            removedWorktreePaths: [Path.Combine(root, "Api"), Path.Combine(root, OperatingSystem.IsWindows() ? "WEB" : "Web") + Path.DirectorySeparatorChar]);

        Assert.Equal(FeatureFolderCleanupOutcome.Removed, result.Outcome);
        Assert.False(Directory.Exists(root));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Api")]
    public async Task Deletes_a_worktree_whose_registration_is_gone_when_a_marker_recorded_its_removal(string marked)
    {
        var root = CreateDisconnectedFeature("stale", "Api");
        var folder = Path.Combine(root, marked).TrimEnd(Path.DirectorySeparatorChar);
        WriteMarker(folder, folder);

        var result = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None);

        Assert.Equal(FeatureFolderCleanupOutcome.Removed, result.Outcome);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task The_record_of_the_root_worktree_does_not_cover_a_worktree_inside_it()
    {
        var root = CreateDisconnectedFeature("stale", ".", "Api");

        var result = await _cleaner.CleanupAsync(
            _storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None, removedWorktreePaths: [root]);

        Assert.Equal(FeatureFolderCleanupOutcome.Refused, result.Outcome);
        Assert.Equal("DisconnectedFolder", result.ErrorCode);
        Assert.True(File.Exists(Path.Combine(root, "Api", "readme.md")));
    }

    [Theory]
    [InlineData("Api/src/work.cs", "DisconnectedFolder", "Api: This folder is no longer connected")]
    [InlineData("notes.txt", "UnknownFiles", "'notes.txt' was not made by GrayMoon")]
    [InlineData("Api/.graymoon/notes.md", "DisconnectedFolder", "Api: This folder is no longer connected")]
    public async Task Files_of_unknown_origin_are_kept_and_named(string file, string code, string message)
    {
        var root = CreateFeature("unknown", (file, "work"), (".graymoon/context.json", "{}"));

        var result = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None);

        Assert.Equal(FeatureFolderCleanupOutcome.Refused, result.Outcome);
        Assert.Equal(code, result.ErrorCode);
        Assert.StartsWith(message, result.Message);
        Assert.Equal("work", await File.ReadAllTextAsync(Path.Combine(root, file)));
        Assert.True(File.Exists(Path.Combine(root, ".graymoon", "context.json")));
    }

    [Fact]
    public async Task What_GrayMoon_puts_next_to_the_repository_folders_is_cleaned_without_a_record()
    {
        var root = CreateFeature(
            "own", (".graymoon/context.json", "{}"), (".graymoon/documents.db", "x"), (".codegraph/codegraph.db", "x"), ("codegraph.json", "{}"));
        Directory.CreateDirectory(Path.Combine(root, "Api", "src"));

        var result = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None);

        Assert.Equal(FeatureFolderCleanupOutcome.Removed, result.Outcome);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task A_recorded_removal_covers_its_folder_and_not_the_one_beside_it()
    {
        var root = CreateFeature("beside", ("Api/a.txt", "x"), ("Web/b.txt", "work"));
        string[] removed = [Path.Combine(root, "Api")];

        var refused = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None, removedWorktreePaths: removed);

        Assert.Equal(FeatureFolderCleanupOutcome.Refused, refused.Outcome);
        Assert.StartsWith("Web: ", refused.Message);
        Assert.True(File.Exists(Path.Combine(root, "Web", "b.txt")));

        var web = Path.Combine(root, "Web");
        WriteMarker(web, web);
        var cleaned = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None, removedWorktreePaths: removed);
        Assert.Equal(FeatureFolderCleanupOutcome.Removed, cleaned.Outcome);
    }

    [Fact]
    public async Task A_recorded_removal_of_the_root_worktree_covers_its_own_files()
    {
        var root = CreateFeature("root", ("docs/readme.md", "x"), ("graymoon.json", "{}"));

        var result = await _cleaner.CleanupAsync(
            _storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None, removedWorktreePaths: [root]);

        Assert.Equal(FeatureFolderCleanupOutcome.Removed, result.Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cleanup_that_is_cancelled_leaves_its_record_with_the_files_that_are_left(bool alreadyMarked)
    {
        if (!OperatingSystem.IsWindows())
            return; // Open files only block deletes on Windows.

        // The marker sorts between the two folders: it must not go before the file in the last one.
        var root = CreateFeature("cancelled", ("Api/free.txt", "x"), ("Web/locked.txt", "y"));
        if (alreadyMarked)
            WriteMarker(root, root);
        var free = Path.Combine(root, "Api", "free.txt");
        using var cancellation = new CancellationTokenSource();
        using (new FileStream(Path.Combine(root, "Web", "locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // With retries the locked file keeps the cleanup busy for seconds, so the cancel always hits it in the middle.
            var cleanup = _cleaner.CleanupAsync(
                _storageRoot, root, "Shop", "cancelled", retry: true, requireMarker: alreadyMarked, cancellation.Token,
                removedWorktreePaths: alreadyMarked ? null : [Path.Combine(root, "Api"), Path.Combine(root, "Web")]);
            while (File.Exists(free) && !cleanup.IsCompleted)
                await Task.Delay(5);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cleanup);
        }

        Assert.True(PendingDeleteMarker.TryRead(root)?.Names(root));
        var later = await _cleaner.CleanupAsync(_storageRoot, root, "Shop", "cancelled", retry: false, requireMarker: true, CancellationToken.None);
        Assert.Equal(FeatureFolderCleanupOutcome.Removed, later.Outcome);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task The_record_is_deleted_last_and_only_when_nothing_else_is_left()
    {
        if (!OperatingSystem.IsWindows())
            return; // Open files only block deletes on Windows.

        var folder = CreateFeature("last", ("a.txt", "x"), ("Web/locked.txt", "y"));
        WriteMarker(folder, folder);
        using (new FileStream(Path.Combine(folder, "Web", "locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await GitWorktreeService.DeleteFolderRecursivelyWithRetryAsync(folder, CancellationToken.None, retry: false);
            Assert.False(File.Exists(Path.Combine(folder, "a.txt")));
            Assert.NotNull(PendingDeleteMarker.TryRead(folder));
        }

        await GitWorktreeService.DeleteFolderRecursivelyWithRetryAsync(folder, CancellationToken.None, retry: false);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    [Fact]
    public async Task The_copy_in_a_repository_folder_still_records_it_when_the_marker_at_the_top_is_gone()
    {
        var root = CreateFeature("copy", ("Api/a.txt", "x"));
        WriteMarker(Path.Combine(root, "Api"), root);

        var result = await _cleaner.CleanupAsync(_storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None);

        Assert.Equal(FeatureFolderCleanupOutcome.Removed, result.Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Where_letter_case_matters_the_record_of_one_folder_does_not_cover_the_other(bool byMarker)
    {
        if (OperatingSystem.IsWindows())
            return; // One folder there, whatever the letter case.

        var root = CreateFeature("case", ("api/a.txt", "x"), ("Api/b.txt", "work"));
        if (byMarker)
            WriteMarker(Path.Combine(root, "Api"), Path.Combine(root, "api"));

        var result = await _cleaner.CleanupAsync(
            _storageRoot, root, null, null, retry: false, requireMarker: false, CancellationToken.None, removedWorktreePaths: [Path.Combine(root, "api")]);

        Assert.Equal(FeatureFolderCleanupOutcome.Refused, result.Outcome);
        Assert.StartsWith("Api: ", result.Message);
        Assert.Equal("work", await File.ReadAllTextAsync(Path.Combine(root, "Api", "b.txt")));
    }

    private string CreateDisconnectedFeature(string name, params string[] worktrees)
    {
        var root = CreateFeature(name, [.. worktrees.Select(w => (w + "/readme.md", "x"))]);
        foreach (var worktree in worktrees)
            File.WriteAllText(Path.Combine(root, worktree, ".git"), $"gitdir: {Path.Combine(_temp, "main", ".git", "worktrees", "gone")}\n");
        return root;
    }

    [Theory]
    [InlineData(null, "C:\\x\\features\\a")]
    [InlineData("relative\\features", "relative\\features\\a")]
    public void ValidatePaths_requires_absolute_paths(string? storageRoot, string featureRoot)
    {
        Assert.NotNull(FeatureFolderCleaner.ValidatePaths(storageRoot, featureRoot));
    }

    [Fact]
    public void ValidatePaths_requires_a_folder_below_a_features_folder()
    {
        var storage = Path.Combine(_temp, "Shop", "features");

        Assert.Null(FeatureFolderCleaner.ValidatePaths(storage, Path.Combine(storage, "a")));
        Assert.Null(FeatureFolderCleaner.ValidatePaths(storage, Path.Combine(storage, "team", "login")));
        Assert.NotNull(FeatureFolderCleaner.ValidatePaths(storage, storage));
        Assert.NotNull(FeatureFolderCleaner.ValidatePaths(storage, Path.Combine(storage, "..", "x")));
        Assert.NotNull(FeatureFolderCleaner.ValidatePaths(storage, Path.Combine(_temp, "elsewhere")));
        var notFeatures = Path.Combine(_temp, "Shop");
        Assert.NotNull(FeatureFolderCleaner.ValidatePaths(notFeatures, Path.Combine(notFeatures, "a")));
    }

    [Fact]
    public void Marker_round_trips_and_ignores_text_without_a_block()
    {
        var marker = new PendingDeleteMarker(@"C:\x\features\a", "Shop", "a-->b", new DateTime(2026, 10, 9, 10, 12, 31, DateTimeKind.Utc));

        var parsed = PendingDeleteMarker.Parse(marker.Render());

        Assert.NotNull(parsed);
        Assert.Equal(marker.Folder, parsed.Folder);
        Assert.Equal("Shop", parsed.Workspace);
        Assert.Equal(marker.MarkedUtc, parsed.MarkedUtc);
        Assert.Null(PendingDeleteMarker.Parse("# This folder is pending deletion\n"));
    }

    [Fact]
    public async Task Sweep_removes_only_marked_matching_folders_that_are_not_excluded()
    {
        var marked = CreateFeature("marked", ("Api/a.txt", "x"));
        WriteMarker(marked, marked);
        var unmarked = CreateFeature("unmarked", ("Api/a.txt", "x"));
        var live = CreateFeature("live", ("Api/a.txt", "x"));
        WriteMarker(live, live);
        var mismatched = CreateFeature("mismatched", ("Api/a.txt", "x"));
        WriteMarker(mismatched, Path.Combine(_storageRoot, "other"));

        var command = new SweepPendingFeatureFoldersCommand(_cleaner);
        var response = await command.ExecuteAsync(new SweepPendingFeatureFoldersRequest
        {
            FeatureStorageRoot = _storageRoot,
            WorkspaceName = "Shop",
            ExcludeFeatureNames = ["LIVE"],
        });

        Assert.Equal(1, response.Removed);
        Assert.Equal(0, response.StillPending);
        Assert.Equal(0, response.Refused);
        Assert.False(Directory.Exists(marked));
        Assert.True(Directory.Exists(unmarked));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(mismatched));
    }

    [Fact]
    public async Task Sweep_finds_a_nested_feature_folder_and_removes_its_empty_parent()
    {
        var marked = CreateFeature("team/login", ("Api/a.txt", "x"));
        WriteMarker(marked, marked);
        var live = CreateFeature("team/live", ("Api/a.txt", "x"));
        WriteMarker(live, live);
        var lonely = CreateFeature("solo/old", ("Api/a.txt", "x"));
        WriteMarker(lonely, lonely);

        var command = new SweepPendingFeatureFoldersCommand(_cleaner);
        var response = await command.ExecuteAsync(new SweepPendingFeatureFoldersRequest
        {
            FeatureStorageRoot = _storageRoot,
            ExcludeFeatureNames = ["team/live"],
        });

        Assert.Equal(2, response.Removed);
        Assert.False(Directory.Exists(marked));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(Path.Combine(_storageRoot, "team")));
        Assert.False(Directory.Exists(Path.Combine(_storageRoot, "solo")));
        Assert.True(Directory.Exists(_storageRoot));
    }

    [Fact]
    public async Task Sweep_never_looks_inside_a_git_checkout()
    {
        var checkout = CreateFeature("live", ("Api/a.txt", "x"));
        await File.WriteAllTextAsync(Path.Combine(checkout, ".git"), "gitdir: somewhere\n");
        var inner = Path.Combine(checkout, "Api");
        WriteMarker(inner, inner);

        var command = new SweepPendingFeatureFoldersCommand(_cleaner);
        var response = await command.ExecuteAsync(new SweepPendingFeatureFoldersRequest { FeatureStorageRoot = _storageRoot });

        Assert.Equal(0, response.Removed + response.StillPending + response.Refused);
        Assert.True(File.Exists(Path.Combine(inner, "a.txt")));
    }

    [Fact]
    public async Task Sweep_of_a_missing_storage_root_does_nothing()
    {
        var command = new SweepPendingFeatureFoldersCommand(_cleaner);

        var response = await command.ExecuteAsync(new SweepPendingFeatureFoldersRequest
        {
            FeatureStorageRoot = Path.Combine(_temp, "Nope", "features"),
        });

        Assert.Equal(0, response.Removed + response.StillPending + response.Refused);
    }

    [Fact]
    public async Task Cleanup_command_reports_the_outcome_name()
    {
        var root = CreateFeature("done", ("Api/a.txt", "x"));
        var command = new CleanupFeatureFolderCommand(_cleaner);

        var response = await command.ExecuteAsync(new CleanupFeatureFolderRequest
        {
            FeatureStorageRoot = _storageRoot,
            FeatureRootPath = root,
            RemovedWorktreePaths = [Path.Combine(root, "Api")],
            Retry = true,
        });

        Assert.Equal(nameof(FeatureFolderCleanupOutcome.Removed), response.Outcome);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task Check_only_reports_an_existing_folder_without_touching_it()
    {
        var existing = CreateFeature("taken", ("notes.txt", "x"));
        var empty = CreateFeature("empty");
        var command = new CleanupFeatureFolderCommand(_cleaner);

        var taken = await command.ExecuteAsync(new CleanupFeatureFolderRequest
        {
            FeatureStorageRoot = _storageRoot,
            FeatureRootPath = existing,
            CheckOnly = true,
        });
        var emptyFolder = await command.ExecuteAsync(new CleanupFeatureFolderRequest
        {
            FeatureStorageRoot = _storageRoot,
            FeatureRootPath = empty,
            CheckOnly = true,
        });
        var free = await command.ExecuteAsync(new CleanupFeatureFolderRequest
        {
            FeatureStorageRoot = _storageRoot,
            FeatureRootPath = Path.Combine(_storageRoot, "free"),
            CheckOnly = true,
        });

        Assert.Equal(nameof(FeatureFolderCleanupOutcome.Present), taken.Outcome);
        Assert.Equal(nameof(FeatureFolderCleanupOutcome.Present), emptyFolder.Outcome);
        Assert.Equal(nameof(FeatureFolderCleanupOutcome.Removed), free.Outcome);
        Assert.True(File.Exists(Path.Combine(existing, "notes.txt")));
        Assert.True(Directory.Exists(empty));
    }

    [Fact]
    public async Task Only_if_marked_leaves_an_unmarked_folder_alone_and_cleans_a_marked_one()
    {
        var unmarked = CreateFeature("mine", ("notes.txt", "x"));
        var marked = CreateFeature("old", ("Api/a.txt", "x"));
        WriteMarker(marked, marked);
        var command = new CleanupFeatureFolderCommand(_cleaner);

        var untouched = await command.ExecuteAsync(new CleanupFeatureFolderRequest
        {
            FeatureStorageRoot = _storageRoot,
            FeatureRootPath = unmarked,
            OnlyIfMarked = true,
        });
        var cleaned = await command.ExecuteAsync(new CleanupFeatureFolderRequest
        {
            FeatureStorageRoot = _storageRoot,
            FeatureRootPath = marked,
            OnlyIfMarked = true,
        });

        Assert.Equal(nameof(FeatureFolderCleanupOutcome.NotMarked), untouched.Outcome);
        Assert.True(File.Exists(Path.Combine(unmarked, "notes.txt")));
        Assert.Equal(nameof(FeatureFolderCleanupOutcome.Removed), cleaned.Outcome);
        Assert.False(Directory.Exists(marked));
    }

    private string CreateFeature(string name, params (string RelativePath, string Content)[] files)
    {
        var root = Path.Combine(_storageRoot, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(root);
        foreach (var (relativePath, content) in files)
        {
            var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        return root;
    }

    private void WriteMarker(string folder, string markerFolder, string workspace = "Shop", string? feature = null) =>
        File.WriteAllText(
            Path.Combine(folder, PendingDeleteMarker.FileName),
            new PendingDeleteMarker(
                markerFolder,
                workspace,
                feature ?? Path.GetRelativePath(_storageRoot, folder).Replace(Path.DirectorySeparatorChar, '/'),
                DateTime.UtcNow).Render());

    [Fact]
    public async Task Sweep_ignores_a_marker_for_another_workspace_or_feature_name()
    {
        var otherWorkspace = CreateFeature("a", ("Api/a.txt", "x"));
        WriteMarker(otherWorkspace, otherWorkspace, workspace: "Elsewhere");
        var otherFeature = CreateFeature("b", ("Api/a.txt", "x"));
        WriteMarker(otherFeature, otherFeature, feature: "something-else");
        var good = CreateFeature("c", ("Api/a.txt", "x"));
        WriteMarker(good, good);

        var command = new SweepPendingFeatureFoldersCommand(_cleaner);
        var response = await command.ExecuteAsync(new SweepPendingFeatureFoldersRequest
        {
            FeatureStorageRoot = _storageRoot,
            WorkspaceName = "Shop",
        });

        Assert.Equal(1, response.Removed);
        Assert.True(Directory.Exists(otherWorkspace));
        Assert.True(Directory.Exists(otherFeature));
        Assert.False(Directory.Exists(good));
    }
}
