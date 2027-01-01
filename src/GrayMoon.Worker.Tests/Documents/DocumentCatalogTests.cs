using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.Documents;
using GrayMoon.Worker.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Documents;

/// <summary>A context root on disk for the Documents tests: <c>{Parent}/ws</c>, deleted with the test.</summary>
internal sealed class DocumentRoot : IDisposable
{
    public const string WorkspaceName = "ws";

    public DocumentRoot()
    {
        Parent = TestDirectory.Create("documents");
        Path = System.IO.Path.Combine(Parent, WorkspaceName);
        Directory.CreateDirectory(Path);
    }

    public string Parent { get; }

    public string Path { get; }

    public string Write(string relativePath, string content = "# title\n")
    {
        var full = System.IO.Path.Combine(Path, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public IReadOnlyList<string> CatalogPaths() =>
        DocumentCatalogStore.ReadPage(Path, null, 10_000).Rows.Select(r => r.RelativePath).ToList();

    public void Dispose() => TestDirectory.Delete(Parent);
}

public sealed class DocumentCatalogPathsTests
{
    [Theory]
    [InlineData("README.md", "README.md")]
    [InlineData("docs/design/a.md", "docs/design/a.md")]
    [InlineData("docs\\design\\a.md", "docs/design/a.md")]
    [InlineData("docs/.github/a.md", "docs/.github/a.md")]
    public void Accepts_a_path_inside_the_root(string path, string expected)
    {
        Assert.Null(DocumentCatalogPaths.GetRejection(path, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("\\\\server\\share\\a.md")]
    [InlineData("../outside.md")]
    [InlineData("docs/../../outside.md")]
    [InlineData("docs/./a.md")]
    [InlineData("docs//a.md")]
    [InlineData("docs/a.md/")]
    [InlineData(".git/config")]
    [InlineData("repo/.GIT/HEAD")]
    [InlineData(".graymoon/documents.db")]
    [InlineData("docs/a\u0001.md")]
    public void Refuses_a_path_that_leaves_the_root_or_names_metadata(string? path)
    {
        Assert.NotNull(DocumentCatalogPaths.GetRejection(path, out var normalized));
        Assert.Null(normalized);
    }

    [Fact]
    public void The_file_watcher_does_not_report_writes_to_the_cache_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "graymoon-documents-watch");
        var cache = Path.Combine(root, DocumentCatalogPaths.CacheFolderName);

        Assert.Null(GitRepositoryWatcher.TryCreateWorkTreeObservation(
            Path.Combine(cache, DocumentCatalogPaths.DatabaseFileName), GitRepositoryObservedChangeKind.Changed, DateTimeOffset.UtcNow, null, [], root));
        Assert.Null(GitRepositoryWatcher.TryCreateWorkTreeObservation(
            Path.Combine(cache, DocumentCatalogPaths.JournalFileName), GitRepositoryObservedChangeKind.Created, DateTimeOffset.UtcNow, null, [], root));
        Assert.Null(GitRepositoryWatcher.TryCreateWorkTreeObservation(
            cache, GitRepositoryObservedChangeKind.Created, DateTimeOffset.UtcNow, null, [], root));
        // A document next to the cache folder is still reported.
        Assert.NotNull(GitRepositoryWatcher.TryCreateWorkTreeObservation(
            Path.Combine(root, "docs", "a.md"), GitRepositoryObservedChangeKind.Changed, DateTimeOffset.UtcNow, null, [], root));
    }

    [Fact]
    public void A_feature_below_the_storage_folder_of_the_same_name_is_still_watched()
    {
        // Feature worktrees live under <home>/.graymoon/<Workspace>/features: the name of the cache folder is above
        // every file of a Feature. Only the folder directly under the watched repository is the cache.
        var repository = Path.Combine(Path.GetTempPath(), DocumentCatalogPaths.CacheFolderName, "Shop", "features", "checkout", "api");

        Assert.NotNull(GitRepositoryWatcher.TryCreateWorkTreeObservation(
            Path.Combine(repository, "docs", "a.md"), GitRepositoryObservedChangeKind.Changed, DateTimeOffset.UtcNow, null, [], repository));
        Assert.NotNull(GitRepositoryWatcher.TryCreateWorkTreeObservation(
            Path.Combine(repository, "src", DocumentCatalogPaths.CacheFolderName, "notes.md"),
            GitRepositoryObservedChangeKind.Changed, DateTimeOffset.UtcNow, null, [], repository));
        Assert.NotNull(GitRepositoryWatcher.TryCreateWorkTreeObservation(
            Path.Combine(repository, DocumentCatalogPaths.CacheFolderName + "-notes", "a.md"),
            GitRepositoryObservedChangeKind.Changed, DateTimeOffset.UtcNow, null, [], repository));
        Assert.Null(GitRepositoryWatcher.TryCreateWorkTreeObservation(
            Path.Combine(repository, DocumentCatalogPaths.CacheFolderName, DocumentCatalogPaths.DatabaseFileName),
            GitRepositoryObservedChangeKind.Changed, DateTimeOffset.UtcNow, null, [], repository));
    }
}

public sealed class DocumentDiscoveryServiceTests : IDisposable
{
    private readonly DocumentRoot _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public void Lists_markdown_files_of_every_depth_whatever_git_ignores()
    {
        _root.Write("README.md");
        _root.Write("docs/design/Plan.MD");
        _root.Write("docs/rules/style.mdc");
        _root.Write("node_modules/pkg/readme.markdown");
        _root.Write("bin/Debug/notes.md");
        _root.Write("docs/design/code.cs", "class A {}");
        _root.Write("docs/md", "not a markdown file");

        var result = new DocumentDiscoveryService(new DocumentFileSystem()).Discover(_root.Path, CancellationToken.None);

        Assert.False(result.LimitExceeded);
        Assert.Empty(result.InaccessiblePrefixes);
        Assert.Equal(
            ["README.md", "bin/Debug/notes.md", "docs/design/Plan.MD", "docs/rules/style.mdc", "node_modules/pkg/readme.markdown"],
            result.Rows.Select(r => r.RelativePath).Order(StringComparer.Ordinal));
        Assert.All(result.Rows, r => Assert.True(r.ModifiedUtcTicks > 0));
    }

    [Fact]
    public void Skips_git_metadata_at_any_depth_and_the_cache_folder_at_the_root()
    {
        _root.Write("a.md");
        _root.Write(".git/description.md");
        _root.Write("repo/.git/hooks/readme.md");
        _root.Write(".graymoon/stray.md");
        // Only the folder at the root is the cache; the same name deeper down is an ordinary folder.
        _root.Write("repo/.graymoon/kept.md");

        var result = new DocumentDiscoveryService(new DocumentFileSystem()).Discover(_root.Path, CancellationToken.None);

        Assert.Equal(["a.md", "repo/.graymoon/kept.md"], result.Rows.Select(r => r.RelativePath).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_folder_that_cannot_be_read_is_reported_and_the_walk_goes_on()
    {
        _root.Write("a.md");
        _root.Write("locked/secret.md");
        _root.Write("open/b.md");
        var fileSystem = new DenyingFileSystem(Path.Combine(_root.Path, "locked"));

        var result = new DocumentDiscoveryService(fileSystem).Discover(_root.Path, CancellationToken.None);

        Assert.Equal(["locked/"], result.InaccessiblePrefixes);
        Assert.Equal(["a.md", "open/b.md"], result.Rows.Select(r => r.RelativePath).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_root_that_cannot_be_read_fails_the_walk()
    {
        _root.Write("a.md");

        Assert.Throws<UnauthorizedAccessException>(() =>
            new DocumentDiscoveryService(new DenyingFileSystem(_root.Path)).Discover(_root.Path, CancellationToken.None));
    }

    [Fact]
    public void Stops_at_the_limit()
    {
        for (var i = 0; i < 5; i++)
            _root.Write($"d{i}.md");

        var result = new DocumentDiscoveryService(new DocumentFileSystem()).Discover(_root.Path, CancellationToken.None, maxDocuments: 3);

        Assert.True(result.LimitExceeded);
    }

    [Fact]
    public void A_cancelled_walk_throws()
    {
        _root.Write("a.md");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            new DocumentDiscoveryService(new DocumentFileSystem()).Discover(_root.Path, cts.Token));
    }

    internal sealed class DenyingFileSystem(string deniedDirectory) : IDocumentFileSystem
    {
        private readonly DocumentFileSystem _inner = new();

        public IEnumerable<FileSystemInfo> Enumerate(string directory) =>
            string.Equals(directory, deniedDirectory, StringComparison.OrdinalIgnoreCase)
                ? throw new UnauthorizedAccessException($"Access to the path '{directory}' is denied.")
                : _inner.Enumerate(directory);
    }
}

public sealed class DocumentCatalogStoreTests : IDisposable
{
    private readonly DocumentRoot _root = new();

    public void Dispose() => _root.Dispose();

    private DocumentCatalogPublishCounts Publish(
        IEnumerable<(string Path, long Ticks)> rows, string[]? inaccessible = null, string[]? written = null, long scanTicks = 1000) =>
        DocumentCatalogStore.PublishScan(
            _root.Path,
            rows.Select(r => new DocumentCatalogRow(r.Path, r.Ticks)).ToList(),
            inaccessible ?? [],
            written ?? [],
            scanTicks,
            CancellationToken.None);

    [Fact]
    public void A_root_without_a_cache_is_missing_and_the_first_publish_makes_it_ready()
    {
        Assert.Equal(DocumentCatalogCondition.Missing, DocumentCatalogStore.GetCondition(_root.Path));

        var counts = Publish([("a.md", 10), ("docs/b.md", 20)]);

        Assert.False(counts.Rebuilt);
        Assert.Equal(2, counts.Added);
        Assert.Equal(DocumentCatalogCondition.Ready, DocumentCatalogStore.GetCondition(_root.Path));
        var page = DocumentCatalogStore.ReadPage(_root.Path, null, 100);
        Assert.Equal([new DocumentCatalogRow("a.md", 10), new DocumentCatalogRow("docs/b.md", 20)], page.Rows);
        Assert.Null(page.NextAfter);
        Assert.Equal(1000, page.LastFullScanUtcTicks);
        Assert.False(page.LastScanWasPartial);
    }

    [Fact]
    public void The_cache_folder_ignores_itself_so_git_never_lists_it()
    {
        Publish([("a.md", 10)]);

        var ignore = Path.Combine(DocumentCatalogPaths.CacheFolder(_root.Path), DocumentCatalogPaths.IgnoreFileName);
        Assert.Equal(DocumentCatalogPaths.IgnoreFileContent, File.ReadAllText(ignore));
    }

    [Fact]
    public void An_empty_catalog_is_ready_not_missing()
    {
        Publish([]);

        Assert.Equal(DocumentCatalogCondition.Ready, DocumentCatalogStore.GetCondition(_root.Path));
        Assert.Empty(DocumentCatalogStore.ReadPage(_root.Path, null, 100).Rows);
    }

    [Fact]
    public void Pages_follow_each_other_without_a_gap_or_a_repeat()
    {
        Publish(Enumerable.Range(0, 25).Select(i => ($"d{i:D2}.md", (long)i)));

        var read = new List<string>();
        string? after = null;
        var pages = 0;
        do
        {
            var page = DocumentCatalogStore.ReadPage(_root.Path, after, 10);
            read.AddRange(page.Rows.Select(r => r.RelativePath));
            after = page.NextAfter;
            pages++;
        }
        while (after is not null);

        Assert.Equal(3, pages);
        Assert.Equal(Enumerable.Range(0, 25).Select(i => $"d{i:D2}.md"), read);
    }

    [Fact]
    public void The_next_publish_adds_updates_and_removes_and_raises_the_generation()
    {
        Publish([("keep.md", 10), ("change.md", 10), ("gone.md", 10)]);
        var before = DocumentCatalogStore.ReadPage(_root.Path, null, 100).Generation;

        var counts = Publish([("keep.md", 10), ("change.md", 99), ("new.md", 5)], scanTicks: 2000);

        Assert.False(counts.Rebuilt);
        Assert.Equal((1, 1, 1), (counts.Added, counts.Updated, counts.Removed));
        var page = DocumentCatalogStore.ReadPage(_root.Path, null, 100);
        Assert.Equal(
            [new DocumentCatalogRow("change.md", 99), new DocumentCatalogRow("keep.md", 10), new DocumentCatalogRow("new.md", 5)],
            page.Rows);
        Assert.True(page.Generation > before);
        Assert.Equal(2000, page.LastFullScanUtcTicks);
    }

    [Fact]
    public void Rows_under_a_folder_that_could_not_be_read_are_kept()
    {
        Publish([("open/a.md", 10), ("locked/b.md", 10), ("locked/deep/c.md", 10), ("lockedness.md", 10)]);

        // The scan saw nothing under locked/ and nothing named lockedness.md.
        var counts = Publish([("open/a.md", 10)], inaccessible: ["locked/"]);

        Assert.Equal(1, counts.Removed);
        Assert.Equal(["locked/b.md", "locked/deep/c.md", "open/a.md"], _root.CatalogPaths());
        Assert.True(DocumentCatalogStore.ReadPage(_root.Path, null, 100).LastScanWasPartial);
    }

    [Fact]
    public void A_row_written_while_the_scan_ran_keeps_its_newer_value()
    {
        Publish([("a.md", 10), ("deleted-meanwhile.md", 10)]);
        // A document was opened after the scan started: the Worker read it and stored what it saw.
        Assert.True(DocumentCatalogStore.TryUpsert(_root.Path, "a.md", 500));
        Assert.True(DocumentCatalogStore.TryDelete(_root.Path, "deleted-meanwhile.md"));

        // The scan observed the older state of both.
        Publish([("a.md", 10), ("deleted-meanwhile.md", 10)], written: ["a.md", "deleted-meanwhile.md"]);

        Assert.Equal([new DocumentCatalogRow("a.md", 500)], DocumentCatalogStore.ReadPage(_root.Path, null, 100).Rows);
    }

    [Theory]
    [InlineData("context.json")]
    [InlineData("notes.txt")]
    public void Other_files_in_the_folder_are_no_conflict_and_are_left_alone(string name)
    {
        // GrayMoon's agent context.json shares the folder with the cache; any other file must not break it either.
        var folder = DocumentCatalogPaths.CacheFolder(_root.Path);
        Directory.CreateDirectory(Path.Combine(folder, "their-folder"));
        var theirs = Path.Combine(folder, name);
        File.WriteAllText(theirs, "someone else's file");

        Assert.Null(DocumentCatalogStore.GetConflict(_root.Path));
        Assert.Equal(DocumentCatalogCondition.Missing, DocumentCatalogStore.GetCondition(_root.Path));
        Publish([("a.md", 10)]);
        Assert.Equal(DocumentCatalogCondition.Ready, DocumentCatalogStore.GetCondition(_root.Path));

        // A rebuild deletes only the cache's own files.
        File.WriteAllText(DocumentCatalogPaths.DatabaseFile(_root.Path), "damaged");
        Assert.True(Publish([("b.md", 20)]).Rebuilt);
        Assert.Equal(["b.md"], _root.CatalogPaths());
        Assert.Equal("someone else's file", File.ReadAllText(theirs));
        Assert.True(Directory.Exists(Path.Combine(folder, "their-folder")));
    }

    [Fact]
    public void Another_programs_database_is_a_conflict_and_is_left_alone()
    {
        var folder = DocumentCatalogPaths.CacheFolder(_root.Path);
        Directory.CreateDirectory(folder);
        var file = DocumentCatalogPaths.DatabaseFile(_root.Path);
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString();
        DocumentCatalogStore.EnsureProvider();
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE theirs (value TEXT); INSERT INTO theirs VALUES ('kept');";
            command.ExecuteNonQuery();
        }

        var before = File.ReadAllBytes(file);

        Assert.Equal(DocumentCatalogCondition.Conflict, DocumentCatalogStore.GetCondition(_root.Path));
        Assert.Contains("another program's database", DocumentCatalogStore.GetConflict(_root.Path));
        Assert.Throws<InvalidOperationException>(() => Publish([("a.md", 10)]));
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public void A_folder_at_a_cache_file_name_is_a_conflict_and_is_left_alone()
    {
        var blocking = Path.Combine(DocumentCatalogPaths.CacheFolder(_root.Path), DocumentCatalogPaths.DatabaseFileName);
        Directory.CreateDirectory(blocking);

        Assert.Equal(DocumentCatalogCondition.Conflict, DocumentCatalogStore.GetCondition(_root.Path));
        Assert.Throws<InvalidOperationException>(() => Publish([("a.md", 10)]));
        Assert.True(Directory.Exists(blocking));
    }

    [Fact]
    public void A_file_at_the_cache_folder_path_is_a_conflict_and_is_left_alone()
    {
        var blocking = DocumentCatalogPaths.CacheFolder(_root.Path);
        File.WriteAllText(blocking, "theirs");

        Assert.Equal(DocumentCatalogCondition.Conflict, DocumentCatalogStore.GetCondition(_root.Path));
        Assert.Throws<InvalidOperationException>(() => Publish([("a.md", 10)]));
        Assert.Equal("theirs", File.ReadAllText(blocking));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("this is not a database, and it is long enough to be read as a header")]
    public void A_damaged_database_is_missing_and_the_next_publish_replaces_it(string content)
    {
        Publish([("a.md", 10)]);
        File.WriteAllText(DocumentCatalogPaths.DatabaseFile(_root.Path), content);

        Assert.Equal(DocumentCatalogCondition.Missing, DocumentCatalogStore.GetCondition(_root.Path));

        var counts = Publish([("b.md", 20)]);

        Assert.True(counts.Rebuilt);
        Assert.Equal(["b.md"], _root.CatalogPaths());
    }
}

public sealed class DocumentCatalogCoordinatorTests : IDisposable
{
    private readonly DocumentRoot _root = new();
    private readonly RepositoryAccess _access = new(NullLogger<RepositoryAccess>.Instance);

    public void Dispose() => _root.Dispose();

    private DocumentCatalogCoordinator Coordinator(IDocumentFileSystem? fileSystem = null) =>
        new(_access, new DocumentDiscoveryService(fileSystem ?? new DocumentFileSystem()), TimeProvider.System,
            NullLogger<DocumentCatalogCoordinator>.Instance);

    [Fact]
    public async Task A_scan_builds_the_catalog_and_reports_what_changed()
    {
        _root.Write("README.md");
        _root.Write("docs/a.md");
        var coordinator = Coordinator();

        Assert.Equal(DocumentCatalogOutcomes.Missing, coordinator.ReadPage(_root.Path, null, 100).State);

        var first = await coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None);

        Assert.Equal(DocumentCatalogOutcomes.Success, first.Outcome);
        Assert.Equal(2, first.DocumentCount);
        Assert.False(first.Rebuilt);

        File.Delete(Path.Combine(_root.Path, "README.md"));
        _root.Write("docs/b.md");
        var second = await coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None);

        Assert.Equal(DocumentCatalogOutcomes.Success, second.Outcome);
        Assert.Equal((1, 1), (second.Added, second.Removed));
        var read = coordinator.ReadPage(_root.Path, null, 100);
        Assert.Equal(DocumentCatalogOutcomes.Ready, read.State);
        Assert.Equal(["docs/a.md", "docs/b.md"], read.Page!.Rows.Select(r => r.RelativePath));
        Assert.Equal(0, coordinator.ActiveRootCount);
    }

    [Fact]
    public async Task A_scan_does_not_change_what_git_reports()
    {
        using var repository = new TempGitRepositoryFixture();
        repository.CommitInitial();
        var coordinator = Coordinator();

        var result = await coordinator.ReconcileAsync(repository.RepositoryPath, null, CancellationToken.None);

        Assert.Equal(DocumentCatalogOutcomes.Success, result.Outcome);
        Assert.True(File.Exists(DocumentCatalogPaths.DatabaseFile(repository.RepositoryPath)));
        var status = repository.RunGit("status", "--porcelain=v2", "--untracked-files=all");
        Assert.Equal(0, status.ExitCode);
        Assert.Equal(string.Empty, status.Stdout.Trim());
    }

    [Fact]
    public async Task A_partial_scan_keeps_the_rows_it_could_not_check()
    {
        _root.Write("open/a.md");
        _root.Write("locked/b.md");
        Assert.Equal(DocumentCatalogOutcomes.Success, (await Coordinator().ReconcileAsync(_root.Path, null, CancellationToken.None)).Outcome);

        var denying = new DocumentDiscoveryServiceTests.DenyingFileSystem(Path.Combine(_root.Path, "locked"));
        var result = await Coordinator(denying).ReconcileAsync(_root.Path, null, CancellationToken.None);

        Assert.Equal(DocumentCatalogOutcomes.Partial, result.Outcome);
        Assert.Equal(1, result.InaccessibleCount);
        Assert.Equal(["locked/"], result.InaccessiblePrefixes);
        Assert.Equal(["locked/b.md", "open/a.md"], _root.CatalogPaths());
    }

    [Fact]
    public async Task A_scan_that_cannot_read_the_root_leaves_the_last_good_catalog()
    {
        _root.Write("a.md");
        _root.Write("b.md");
        Assert.Equal(DocumentCatalogOutcomes.Success, (await Coordinator().ReconcileAsync(_root.Path, null, CancellationToken.None)).Outcome);

        var result = await Coordinator(new DocumentDiscoveryServiceTests.DenyingFileSystem(_root.Path))
            .ReconcileAsync(_root.Path, null, CancellationToken.None);

        Assert.Equal(DocumentCatalogOutcomes.RootMissing, result.Outcome);
        Assert.Equal(["a.md", "b.md"], _root.CatalogPaths());
    }

    [Fact]
    public async Task A_conflicting_folder_stops_the_scan_and_stays_untouched()
    {
        _root.Write("a.md");
        var theirs = DocumentCatalogPaths.CacheFolder(_root.Path);
        File.WriteAllText(theirs, "theirs");
        var coordinator = Coordinator();

        var result = await coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None);

        Assert.Equal(DocumentCatalogOutcomes.Conflict, result.Outcome);
        Assert.Equal(DocumentCatalogOutcomes.Conflict, coordinator.ReadPage(_root.Path, null, 100).State);
        Assert.Equal("theirs", File.ReadAllText(theirs));
    }

    [Fact]
    public async Task The_agent_context_file_does_not_stop_the_scan()
    {
        _root.Write("a.md");
        var context = _root.Write(".graymoon/context.json", "{\"workspaceId\":1}");
        var coordinator = Coordinator();

        var result = await coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None);

        Assert.Equal(DocumentCatalogOutcomes.Success, result.Outcome);
        Assert.Equal(["a.md"], _root.CatalogPaths());
        Assert.Equal("{\"workspaceId\":1}", File.ReadAllText(context));
    }

    [Fact]
    public async Task A_root_that_is_not_on_disk_is_reported()
    {
        var gone = Path.Combine(_root.Parent, "not-there");
        var coordinator = Coordinator();

        Assert.Equal(DocumentCatalogOutcomes.RootMissing, (await coordinator.ReconcileAsync(gone, null, CancellationToken.None)).Outcome);
        Assert.Equal(DocumentCatalogOutcomes.RootMissing, coordinator.ReadPage(gone, null, 100).State);
        Assert.False(Directory.Exists(gone));
    }

    [Fact]
    public async Task While_the_folder_is_being_removed_nothing_is_read_or_written()
    {
        _root.Write("a.md");
        var coordinator = Coordinator();
        Assert.Equal(DocumentCatalogOutcomes.Success, (await coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None)).Outcome);

        using (await _access.AcquireExclusiveAsync([_root.Path], CancellationToken.None))
        {
            Assert.Equal(DocumentCatalogOutcomes.RemovalInProgress, coordinator.ReadPage(_root.Path, null, 100).State);
            Assert.Equal(DocumentCatalogOutcomes.RemovalInProgress, (await coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None)).Outcome);
            Assert.False(await coordinator.WriteRowAsync(_root.Path, "a.md", 999, CancellationToken.None));
        }

        // The claim is gone: the catalog is as it was.
        Assert.Equal(["a.md"], _root.CatalogPaths());
        Assert.NotEqual(999, DocumentCatalogStore.ReadPage(_root.Path, null, 100).Rows[0].ModifiedUtcTicks);
    }

    [Fact]
    public async Task A_removal_is_not_held_up_by_the_cache()
    {
        _root.Write("a.md");
        var coordinator = Coordinator();
        await coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None);
        coordinator.ReadPage(_root.Path, null, 100);

        using (await _access.AcquireExclusiveAsync([_root.Path], CancellationToken.None))
        {
            // No connection is kept open between commands, so the folder deletes while the Worker runs.
            Directory.Delete(_root.Path, recursive: true);
        }

        Assert.False(Directory.Exists(_root.Path));
    }

    [Fact]
    public async Task Callers_that_arrive_during_a_scan_share_it()
    {
        _root.Write("a.md");
        var fileSystem = new GatedFileSystem();
        var coordinator = Coordinator(fileSystem);

        var first = coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None);
        await fileSystem.Entered.Task;
        var second = coordinator.ReconcileAsync(_root.Path, null, CancellationToken.None);
        fileSystem.Release.SetResult();

        var results = await Task.WhenAll(first, second);

        Assert.All(results, r => Assert.Equal(DocumentCatalogOutcomes.Success, r.Outcome));
        Assert.Equal(1, fileSystem.RootEnumerations);
        Assert.Equal(0, coordinator.ActiveRootCount);
    }

    private sealed class GatedFileSystem : IDocumentFileSystem
    {
        private readonly DocumentFileSystem _inner = new();
        private int _rootEnumerations;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int RootEnumerations => _rootEnumerations;

        public IEnumerable<FileSystemInfo> Enumerate(string directory)
        {
            Interlocked.Increment(ref _rootEnumerations);
            Entered.TrySetResult();
            Release.Task.Wait();
            return _inner.Enumerate(directory);
        }
    }
}

public sealed class DocumentCatalogCommandTests : IDisposable
{
    private readonly DocumentRoot _root = new();
    private readonly RepositoryAccess _access = new(NullLogger<RepositoryAccess>.Instance);
    private readonly DocumentCatalogCoordinator _coordinator;

    public DocumentCatalogCommandTests()
    {
        _coordinator = new DocumentCatalogCoordinator(
            _access, new DocumentDiscoveryService(new DocumentFileSystem()), TimeProvider.System,
            NullLogger<DocumentCatalogCoordinator>.Instance);
    }

    public void Dispose() => _root.Dispose();

    private Task<Jobs.Response.ReadDocumentFileResponse> ReadAsync(string? relativePath, bool asBase64 = false) =>
        new ReadDocumentFileCommand(_coordinator, _access).ExecuteAsync(new ReadDocumentFileRequest
        {
            WorkspaceRoot = _root.Parent,
            WorkspaceName = DocumentRoot.WorkspaceName,
            RelativePath = relativePath,
            AsBase64 = asBase64,
        });

    private Task<Jobs.Response.ReconcileDocumentCatalogResponse> ScanAsync() =>
        new ReconcileDocumentCatalogCommand(_coordinator).ExecuteAsync(new ReconcileDocumentCatalogRequest
        {
            WorkspaceRoot = _root.Parent,
            WorkspaceName = DocumentRoot.WorkspaceName,
        });

    private Task<Jobs.Response.ReadDocumentCatalogResponse> CatalogAsync(string? after = null, int take = 100) =>
        new ReadDocumentCatalogCommand(_coordinator).ExecuteAsync(new ReadDocumentCatalogRequest
        {
            WorkspaceRoot = _root.Parent,
            WorkspaceName = DocumentRoot.WorkspaceName,
            After = after,
            Take = take,
        });

    [Fact]
    public async Task Scan_then_read_the_catalog_in_pages()
    {
        _root.Write("a.md");
        _root.Write("docs/b.md");
        _root.Write("docs/c.md");

        Assert.Equal("missing", (await CatalogAsync()).State);
        var scan = await ScanAsync();
        Assert.Equal("success", scan.Outcome);
        Assert.Equal(3, scan.DocumentCount);

        var first = await CatalogAsync(take: 2);
        Assert.Equal("ready", first.State);
        Assert.Equal(["a.md", "docs/b.md"], first.Rows!.Select(r => r.RelativePath));
        Assert.Equal("docs/b.md", first.NextAfter);

        var second = await CatalogAsync(after: first.NextAfter, take: 2);
        Assert.Equal(["docs/c.md"], second.Rows!.Select(r => r.RelativePath));
        Assert.Null(second.NextAfter);
        Assert.Equal(first.Generation, second.Generation);
    }

    [Fact]
    public async Task Reading_a_document_returns_its_text_and_stores_its_time()
    {
        _root.Write("old.md");
        await ScanAsync();
        // Created after the scan: the catalog does not know it yet.
        var full = _root.Write("docs/new.md", "# New\n\ntext\n");

        var response = await ReadAsync("docs/new.md");

        Assert.Equal("ok", response.State);
        Assert.Equal("# New\n\ntext\n", response.Content);
        Assert.Equal(new FileInfo(full).LastWriteTimeUtc.Ticks, response.ModifiedUtcTicks);
        Assert.Equal(["docs/new.md", "old.md"], _root.CatalogPaths());
    }

    [Fact]
    public async Task Reading_a_document_that_is_gone_removes_only_its_row()
    {
        _root.Write("stays.md");
        var gone = _root.Write("gone.md");
        await ScanAsync();
        File.Delete(gone);

        var response = await ReadAsync("gone.md");

        Assert.Equal("missing", response.State);
        Assert.Equal(["stays.md"], _root.CatalogPaths());
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("/abs.md")]
    [InlineData(".git/config")]
    [InlineData(".graymoon/documents.db")]
    [InlineData("")]
    public async Task A_path_that_leaves_the_root_is_refused_and_removes_nothing(string path)
    {
        _root.Write("a.md");
        File.WriteAllText(Path.Combine(_root.Parent, "outside.md"), "# outside");
        await ScanAsync();

        var response = await ReadAsync(path);

        Assert.Equal("invalidPath", response.State);
        Assert.Null(response.Content);
        Assert.Equal(["a.md"], _root.CatalogPaths());
    }

    [Fact]
    public async Task A_binary_file_with_a_markdown_name_is_not_returned_as_text()
    {
        var full = _root.Write("blob.md");
        File.WriteAllBytes(full, [0x4D, 0x5A, 0x00, 0x00, 0x01, 0x00, 0x00, 0xFF, 0x00, 0x00]);

        var response = await ReadAsync("blob.md");

        Assert.NotEqual("ok", response.State);
        Assert.Null(response.Content);
    }

    [Fact]
    public async Task An_image_is_returned_as_bytes_and_never_becomes_a_catalog_row()
    {
        _root.Write("a.md");
        await ScanAsync();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01];
        File.WriteAllBytes(_root.Write("docs/img/logo.png", string.Empty), png);

        var response = await ReadAsync("docs/img/logo.png", asBase64: true);

        Assert.Equal("ok", response.State);
        Assert.Equal(png, Convert.FromBase64String(response.ContentBase64!));
        Assert.Equal("image/png", response.ContentType);
        Assert.Equal(["a.md"], _root.CatalogPaths());
    }

    [Fact]
    public async Task While_the_folder_is_being_removed_a_read_is_refused()
    {
        _root.Write("a.md");

        using (await _access.AcquireExclusiveAsync([_root.Path], CancellationToken.None))
        {
            Assert.Equal("removalInProgress", (await ReadAsync("a.md")).State);
        }
    }

    [Fact]
    public void The_commands_run_outside_the_main_pool()
    {
        Assert.NotEqual(
            WorkerCommandPoolRouter.Resolve("SyncRepository"),
            WorkerCommandPoolRouter.Resolve(GrayMoon.Abstractions.Worker.WorkerHubMethods.ReconcileDocumentCatalog));
        Assert.NotEqual(
            WorkerCommandPoolRouter.Resolve("SyncRepository"),
            WorkerCommandPoolRouter.Resolve(GrayMoon.Abstractions.Worker.WorkerHubMethods.ReadDocumentCatalog));
        Assert.NotEqual(
            WorkerCommandPoolRouter.Resolve("SyncRepository"),
            WorkerCommandPoolRouter.Resolve(GrayMoon.Abstractions.Worker.WorkerHubMethods.ReadDocumentFile));
    }
}
