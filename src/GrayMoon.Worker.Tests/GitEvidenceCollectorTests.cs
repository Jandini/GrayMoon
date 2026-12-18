using System.Text;
using GrayMoon.Common;
using GrayMoon.Common.Ai;
using GrayMoon.Worker.Services.GitEvidence;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests;

public sealed class GitEvidenceCollectorTests : IDisposable
{
    private readonly TempGitRepositoryFixture _repo = new();
    private readonly CountingRunner _runner = new(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance));
    private readonly GitEvidenceCollector _collector;

    public GitEvidenceCollectorTests() => _collector = new GitEvidenceCollector(_runner);

    public void Dispose() => _repo.Dispose();

    private static GitEvidenceRepositoryScope Scope(string? head = null, string? target = null) =>
        new() { RepositoryId = 7, RepositoryName = "repo", HeadBranch = head, BaseBranch = target };

    private Task<RepositoryGitEvidence> CommitEvidence(GitCommitEvidenceMode mode, GitEvidenceLimits? limits = null) =>
        _collector.CollectCommitAsync(_repo.RepositoryPath, Scope(), mode, limits ?? new GitEvidenceLimits(), CancellationToken.None);

    private Task<RepositoryGitEvidence> PullRequestEvidence(string head, string target, GitEvidenceLimits? limits = null) =>
        _collector.CollectPullRequestAsync(_repo.RepositoryPath, Scope(head, target), limits ?? new GitEvidenceLimits(), CancellationToken.None);

    private string Head() => _repo.RunGit("rev-parse", "HEAD").Stdout.Trim();

    private void Commit(string path, string content, string message)
    {
        _repo.WriteFile(path, content);
        _repo.RunGit("add", "--all");
        _repo.RunGit("commit", "-m", message);
    }

    /// <summary>Publishes the current HEAD as origin/<paramref name="branch"/> without a network: a remote-tracking ref.</summary>
    private void Publish(string branch) => _repo.RunGit("update-ref", $"refs/remotes/origin/{branch}", Head());

    [Fact]
    public async Task Staged_mode_reads_only_the_index_even_in_a_partly_staged_file()
    {
        _repo.CommitInitial("src/Service.cs", "class Service\n{\n}\n");
        _repo.WriteFile("src/Service.cs", "class Service\n{\n    void Staged() { }\n}\n");
        _repo.RunGit("add", "src/Service.cs");
        _repo.WriteFile("src/Service.cs", "class Service\n{\n    void Staged() { }\n    void NotStaged() { }\n}\n");
        _repo.WriteFile("src/Other.cs", "unstaged only\n");

        var evidence = await CommitEvidence(GitCommitEvidenceMode.Staged);

        Assert.True(evidence.Success);
        var file = Assert.Single(evidence.Files);
        Assert.Equal("src/Service.cs", file.Path);
        Assert.Contains("+    void Staged() { }", file.Patch);
        Assert.DoesNotContain("NotStaged", file.Patch);
        Assert.Equal(GitEvidenceFileCategory.Source, file.Category);
        Assert.Equal("Initial commit", Assert.Single(evidence.RecentSubjects));
        Assert.Equal(Head(), evidence.HeadOid);
    }

    [Fact]
    public async Task All_mode_describes_the_final_working_tree_once_and_includes_untracked_files()
    {
        _repo.CommitInitial("src/Service.cs", "one\n");
        _repo.WriteFile("src/Service.cs", "two\n");
        _repo.RunGit("add", "src/Service.cs");
        _repo.WriteFile("src/Service.cs", "three\n");
        _repo.WriteFile("src/New.cs", "class New { }\n");
        _repo.WriteFile(".gitignore", "ignored/\n");
        _repo.WriteFile("ignored/secret.txt", "never listed\n");

        var evidence = await CommitEvidence(GitCommitEvidenceMode.All);

        var service = Assert.Single(evidence.Files, f => f.Path == "src/Service.cs");
        // HEAD to working tree: "one" -> "three", never the intermediate staged "two".
        Assert.Contains("-one", service.Patch);
        Assert.Contains("+three", service.Patch);
        Assert.DoesNotContain("two", service.Patch);
        Assert.Equal(1, service.Added);
        Assert.Equal(1, service.Deleted);

        var added = Assert.Single(evidence.Files, f => f.Path == "src/New.cs");
        Assert.True(added.IsUntracked);
        Assert.Equal(GitEvidenceChange.Added, added.Change);
        Assert.Contains("+class New { }", added.Patch);

        Assert.DoesNotContain(evidence.Files, f => f.Path.StartsWith("ignored/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unborn_branch_compares_with_the_empty_tree()
    {
        _repo.WriteFile("README.md", "hello\n");
        _repo.RunGit("add", "README.md");

        var evidence = await CommitEvidence(GitCommitEvidenceMode.Staged);

        Assert.True(evidence.Success);
        Assert.True(evidence.IsUnbornHead);
        var file = Assert.Single(evidence.Files);
        Assert.Equal(GitEvidenceChange.Added, file.Change);
        Assert.Contains("+hello", file.Patch);
    }

    [Fact]
    public async Task Rename_delete_binary_and_paths_with_spaces_are_reported_without_guessing()
    {
        _repo.WriteFile("docs/old name.md", string.Join('\n', Enumerable.Range(0, 20).Select(i => $"line {i}")) + "\n");
        _repo.WriteFile("gone.txt", "bye\n");
        File.WriteAllBytes(Path.Combine(_repo.RepositoryPath, "image.png"), [0x89, 0x50, 0x00, 0x01]);
        _repo.RunGit("add", "--all");
        _repo.RunGit("commit", "-m", "Initial");

        _repo.RunGit("mv", "docs/old name.md", "docs/new name.md");
        _repo.WriteFile("docs/new name.md", string.Join('\n', Enumerable.Range(0, 20).Select(i => i == 3 ? "changed" : $"line {i}")) + "\n");
        _repo.RunGit("rm", "-q", "gone.txt");
        File.WriteAllBytes(Path.Combine(_repo.RepositoryPath, "image.png"), [0x89, 0x50, 0x00, 0x02]);
        _repo.RunGit("add", "--all");

        var evidence = await CommitEvidence(GitCommitEvidenceMode.Staged);

        var renamed = Assert.Single(evidence.Files, f => f.Path == "docs/new name.md");
        Assert.Equal(GitEvidenceChange.Renamed, renamed.Change);
        Assert.Equal("docs/old name.md", renamed.OldPath);
        Assert.Contains("+changed", renamed.Patch);

        Assert.Equal(GitEvidenceChange.Deleted, Assert.Single(evidence.Files, f => f.Path == "gone.txt").Change);

        var binary = Assert.Single(evidence.Files, f => f.Path == "image.png");
        Assert.True(binary.IsBinary);
        Assert.Null(binary.Patch);
    }

    [Fact]
    public async Task Sensitive_files_are_listed_but_never_read()
    {
        _repo.CommitInitial();
        _repo.WriteFile("deploy/server.pem", "-----BEGIN PRIVATE KEY-----\nabc\n");
        _repo.WriteFile(".env", "API_KEY=supersecretvalue\n");

        var evidence = await CommitEvidence(GitCommitEvidenceMode.All);

        Assert.All(evidence.Files.Where(f => f.Path is "deploy/server.pem" or ".env"), f =>
        {
            Assert.True(f.IsSensitive);
            Assert.Null(f.Patch);
        });
        Assert.Equal(2, evidence.Files.Count(f => f.IsSensitive));
    }

    [Fact]
    public async Task Huge_change_is_bounded_at_collection_time()
    {
        _repo.CommitInitial("src/Big.cs", "start\n");
        var big = new StringBuilder();
        for (var i = 0; i < 100_000; i++)
            big.Append("    var value").Append(i).Append(" = ").Append(i).Append(";\n");
        _repo.WriteFile("src/Big.cs", big.ToString());
        _repo.WriteFile("src/Small.cs", "class Small { }\n");
        _repo.RunGit("add", "--all");

        var limits = new GitEvidenceLimits { MaxPatchBytesPerFile = 1_000, MaxPatchBytesPerRepository = 4_000 };
        var evidence = await CommitEvidence(GitCommitEvidenceMode.Staged, limits);

        var file = Assert.Single(evidence.Files, f => f.Path == "src/Big.cs");
        Assert.Equal(100_000, file.Added);
        Assert.NotNull(file.Patch);
        Assert.True(Encoding.UTF8.GetByteCount(file.Patch!) <= 1_000);
        Assert.True(file.PatchTruncated);
        // The big file's diff process was stopped near the cap, never read to the end (about 3 MB).
        Assert.True(_runner.MaxStdoutBytesSeen < 64_000, $"read {_runner.MaxStdoutBytesSeen} bytes");
        Assert.Contains("class Small", Assert.Single(evidence.Files, f => f.Path == "src/Small.cs").Patch);
    }

    [Fact]
    public async Task Pull_request_compares_with_the_selected_parent_branch_not_the_default()
    {
        // main -- M1 -- M2
        //   \
        //    release/2.0 -- R1 -- R2
        //                          \
        //                           feature/BAM-2874 -- F1 -- F2
        _repo.CommitInitial("base.txt", "base\n");
        _repo.RunGit("checkout", "-q", "-b", "release/2.0");
        Commit("release.txt", "R1\n", "R1 release work");
        Commit("release.txt", "R1\nR2\n", "R2 release work");
        Publish("release/2.0");
        _repo.RunGit("checkout", "-q", "-b", "feature/BAM-2874");
        Commit("src/Feature.cs", "F1\n", "F1 feature start");
        Commit("src/Feature.cs", "F1\nF2\n", "F2 feature finish");
        var featureHead = Head();
        _repo.RunGit("checkout", "-q", "main");
        Commit("main.txt", "M1\n", "M1 main work");
        Commit("main.txt", "M1\nM2\n", "M2 main work");
        Publish("main");
        _repo.RunGit("checkout", "-q", "feature/BAM-2874");

        var evidence = await PullRequestEvidence("feature/BAM-2874", "release/2.0");

        Assert.True(evidence.Success, evidence.ErrorMessage);
        Assert.Equal("origin/release/2.0", evidence.BaseRef);
        Assert.Equal(featureHead, evidence.HeadOid);
        Assert.Equal(2, evidence.CommitCount);
        Assert.Equal(["F1 feature start", "F2 feature finish"], evidence.Commits.Select(c => c.Subject));
        Assert.Equal(featureHead, evidence.Commits[^1].Oid);
        Assert.All(evidence.Commits, c => Assert.Equal((1, 1), (c.FilesChanged, c.Added)));
        Assert.Equal(0, evidence.CommitsOmitted);
        var file = Assert.Single(evidence.Files);
        Assert.Equal("src/Feature.cs", file.Path);
        Assert.DoesNotContain(evidence.Files, f => f.Path is "release.txt" or "main.txt");

        // Against main the same branch would also carry R1/R2; the selected base decides, nothing else.
        var againstMain = await PullRequestEvidence("feature/BAM-2874", "main");
        Assert.Equal(4, againstMain.CommitCount);
        Assert.Contains(againstMain.Files, f => f.Path == "release.txt");
    }

    [Fact]
    public async Task Pull_request_history_of_a_long_branch_lists_a_strong_middle_commit_not_only_its_ends()
    {
        // Regression: the history kept only the oldest and newest halves, so a decisive commit in the middle of a long
        // branch was only counted. Candidates are now chosen across the whole branch.
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/long");
        string[] subjects = ["Start 1", "Tweak 2", "Tweak 3", "Remove the legacy importer API", "Tweak 5", "Tweak 6", "Final 7"];
        var content = new StringBuilder();
        foreach (var subject in subjects)
        {
            content.Append(subject).Append('\n');
            Commit("src/Long.cs", content.ToString(), subject);
        }

        var evidence = await PullRequestEvidence("feature/long", "main", new GitEvidenceLimits { MaxHistoryCommits = 4 });

        Assert.True(evidence.Success, evidence.ErrorMessage);
        Assert.Equal(7, evidence.CommitCount);
        Assert.Equal(["Start 1", "Tweak 2", "Remove the legacy importer API", "Final 7"], evidence.Commits.Select(c => c.Subject));
        Assert.All(evidence.Commits, c => Assert.False(c.StatsUnknown));
        Assert.Equal(3, evidence.CommitsOmitted);
        Assert.Equal(GitEvidenceReadStatus.Complete, evidence.HistoryStatus);
    }

    [Fact]
    public async Task A_chore_deps_line_in_a_commit_body_does_not_make_the_commit_a_dependency_update()
    {
        // Regression: git log --grep matched any message line, so this commit's work was filed under dependency updates.
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/body");
        _repo.WriteFile("src/Orders.cs", "class Orders { }\n");
        _repo.RunGit("add", "--all");
        _repo.RunGit("commit", "-q", "-m", "Add order export", "-m", "chore(deps): also bumps nothing");

        var evidence = await PullRequestEvidence("feature/body", "main");

        Assert.Equal("Add order export", Assert.Single(evidence.Commits).Subject);
        Assert.Empty(evidence.DependencyCommits);
    }

    [Fact]
    public async Task Merge_commits_are_counted_and_never_listed()
    {
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/m");
        Commit("src/A.cs", "a\n", "Add A");
        _repo.RunGit("checkout", "-q", "-b", "side");
        Commit("src/B.cs", "b\n", "Add B");
        _repo.RunGit("checkout", "-q", "feature/m");
        _repo.RunGit("merge", "-q", "--no-ff", "-m", "Merge side", "side");

        var evidence = await PullRequestEvidence("feature/m", "main");

        Assert.Equal(3, evidence.CommitCount);
        Assert.Equal(1, evidence.MergeCommitCount);
        Assert.Equal(["Add A", "Add B"], evidence.Commits.Select(c => c.Subject).Order());
        Assert.Equal(2, evidence.Files.Count);
    }

    [Fact]
    public async Task A_history_cut_at_its_cap_is_marked_truncated_and_still_counted_exactly()
    {
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/many");
        var content = new StringBuilder();
        for (var i = 1; i <= 30; i++)
        {
            content.Append(i).Append('\n');
            Commit("src/Many.cs", content.ToString(), $"Change number {i:00} of a branch with a rather long subject");
        }

        var evidence = await PullRequestEvidence("feature/many", "main", new GitEvidenceLimits { MaxHistoryMetadataBytes = 1_000, MaxHistoryCommits = 5 });

        Assert.True(evidence.Success, evidence.ErrorMessage);
        Assert.Equal(GitEvidenceReadStatus.Truncated, evidence.HistoryStatus);
        Assert.Equal(30, evidence.CommitCount);
        Assert.Equal(30, evidence.Commits.Count + evidence.CommitsOmitted);
        Assert.Equal(5, evidence.Commits.Count);
    }

    [Fact]
    public async Task Discovery_reads_no_patch_and_reads_nothing_after_the_refs_when_the_commits_are_the_expected_ones()
    {
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/d");
        Commit("src/D.cs", "d\n", "Add D");

        var first = await _collector.CollectPullRequestAsync(_repo.RepositoryPath, Scope("feature/d", "main"), new GitEvidenceLimits(), CancellationToken.None, GitEvidencePhase.Discovery);
        Assert.True(first.Success, first.ErrorMessage);
        Assert.False(first.Unchanged);
        Assert.Null(Assert.Single(first.Files).Patch);
        Assert.Equal(GitEvidenceReadStatus.Complete, first.InventoryStatus);

        _runner.Calls.Clear();
        var scope = Scope("feature/d", "main");
        scope.ExpectedHeadOid = first.HeadOid;
        scope.ExpectedBaseOid = first.BaseOid;
        var again = await _collector.CollectPullRequestAsync(_repo.RepositoryPath, scope, new GitEvidenceLimits(), CancellationToken.None, GitEvidencePhase.Discovery);

        Assert.True(again.Unchanged);
        Assert.Equal(2, _runner.Calls.Count);
        Assert.All(_runner.Calls, args => Assert.Contains("rev-parse", args));

        Commit("src/D.cs", "d\ne\n", "Extend D");
        var moved = await _collector.CollectPullRequestAsync(_repo.RepositoryPath, scope, new GitEvidenceLimits(), CancellationToken.None, GitEvidencePhase.Discovery);
        Assert.False(moved.Unchanged);
        Assert.Equal(2, moved.CommitCount);
    }

    [Fact]
    public async Task Enrichment_reads_selected_patches_between_immutable_commits_and_identifies_equal_changes()
    {
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/e");
        _repo.WriteFile("src/One.cs", "same line\n");
        _repo.WriteFile("src/Two.cs", "same line\n");
        _repo.WriteFile("src/Three.cs", "other line\n");
        _repo.WriteFile(".env", "TOKEN=abcdefgh12345678\n");
        _repo.RunGit("add", "--all");
        _repo.RunGit("commit", "-q", "-m", "Add files");
        var discovery = await _collector.CollectPullRequestAsync(_repo.RepositoryPath, Scope("feature/e", "main"), new GitEvidenceLimits(), CancellationToken.None, GitEvidencePhase.Discovery);
        // The branch moves on after the discovery: the enrichment still reads the discovered commits.
        Commit("src/One.cs", "changed later\n", "Later");

        var scope = Scope();
        scope.HeadOid = discovery.HeadOid;
        scope.MergeBaseOid = discovery.MergeBaseOid;
        scope.Files =
        [
            new GitEvidenceFileRequest { Path = "src/One.cs", Added = 1, Deleted = 0 },
            new GitEvidenceFileRequest { Path = "src/Two.cs", Added = 1, Deleted = 0, HashOnly = true },
            new GitEvidenceFileRequest { Path = "src/Three.cs", Added = 1, Deleted = 0 },
            new GitEvidenceFileRequest { Path = ".env", Added = 1, Deleted = 0 },
        ];
        var enriched = await _collector.CollectEnrichmentAsync(_repo.RepositoryPath, scope, new GitEvidenceLimits(), 10_000, CancellationToken.None);

        Assert.True(enriched.Success, enriched.ErrorMessage);
        var one = Assert.Single(enriched.Files, f => f.Path == "src/One.cs");
        var two = Assert.Single(enriched.Files, f => f.Path == "src/Two.cs");
        var three = Assert.Single(enriched.Files, f => f.Path == "src/Three.cs");
        Assert.Contains("+same line", one.Patch);
        Assert.DoesNotContain("changed later", one.Patch);
        Assert.Null(two.Patch);
        Assert.NotNull(one.PatchHash);
        Assert.Equal(one.PatchHash, two.PatchHash);
        Assert.NotEqual(one.PatchHash, three.PatchHash);
        Assert.DoesNotContain(enriched.Files, f => f.Path == ".env");
        Assert.DoesNotContain(_runner.Calls, args => args.Any(a => a.Contains(".env", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("src/./x.cs")]
    [InlineData("")]
    public async Task Enrichment_refuses_a_path_that_is_not_plain_and_relative(string path)
    {
        _repo.CommitInitial("base.txt", "base\n");
        var head = Head();
        var scope = Scope();
        scope.HeadOid = head;
        scope.MergeBaseOid = head;
        scope.Files = [new GitEvidenceFileRequest { Path = path }];

        var evidence = await _collector.CollectEnrichmentAsync(_repo.RepositoryPath, scope, new GitEvidenceLimits(), 10_000, CancellationToken.None);

        Assert.Equal(GitEvidenceErrorCodes.InvalidComparison, evidence.ErrorCode);
        Assert.DoesNotContain(_runner.Calls, args => args.Contains("diff"));
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("main")]
    [InlineData("--output=x")]
    [InlineData("0123456789012345678901234567890123456789")]
    public async Task Enrichment_compares_only_full_object_ids_that_exist(string oid)
    {
        _repo.CommitInitial("base.txt", "base\n");
        var scope = Scope();
        scope.HeadOid = oid;
        scope.MergeBaseOid = Head();
        scope.Files = [new GitEvidenceFileRequest { Path = "base.txt" }];

        var evidence = await _collector.CollectEnrichmentAsync(_repo.RepositoryPath, scope, new GitEvidenceLimits(), 10_000, CancellationToken.None);

        Assert.Equal(GitEvidenceErrorCodes.InvalidComparison, evidence.ErrorCode);
        Assert.DoesNotContain(_runner.Calls, args => args.Contains("diff"));
    }

    [Fact]
    public async Task The_process_gate_bounds_git_processes_across_parallel_collections()
    {
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/g");
        Commit("src/G.cs", "g\n", "Add G");
        var concurrency = new ConcurrencyRunner(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance));
        var collector = new GitEvidenceCollector(concurrency);

        using var gate = new SemaphoreSlim(2);
        using (GitEvidenceCollector.UseProcessGate(gate))
        {
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
                collector.CollectPullRequestAsync(_repo.RepositoryPath, Scope("feature/g", "main"), new GitEvidenceLimits(), CancellationToken.None)));
        }

        Assert.True(concurrency.Peak <= 2, $"peak {concurrency.Peak}");
        Assert.True(concurrency.Total > 6);
    }

    /// <summary>
    /// Benchmark (Long): the git processes of one discovery do not grow with the branch. A branch twenty times longer
    /// reads its history in the same number of processes (one metadata scan, one stats read of the chosen commits),
    /// lists only the cap, still counts every commit exactly, and a second discovery of unmoved commits stops after the refs.
    /// </summary>
    [Fact]
    [Trait("Category", "Long")]
    public async Task Discovery_runs_the_same_number_of_git_processes_for_a_branch_twenty_times_longer()
    {
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/long");
        for (var i = 1; i <= 20; i++)
            _repo.RunGit("commit", "-q", "--allow-empty", "-m", $"Step {i} of the long branch");
        Commit("src/Feature.cs", "feature\n", "Add the feature");
        var limits = new GitEvidenceLimits { MaxHistoryCommits = 60 };

        async Task<(RepositoryGitEvidence Evidence, int Processes)> DiscoverAsync(GitEvidenceRepositoryScope scope)
        {
            var counting = new ConcurrencyRunner(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance));
            var evidence = await new GitEvidenceCollector(counting).CollectPullRequestAsync(
                _repo.RepositoryPath, scope, limits, CancellationToken.None, GitEvidencePhase.Discovery);
            return (evidence, counting.Total);
        }

        var (shortBranch, shortProcesses) = await DiscoverAsync(Scope("feature/long", "main"));
        for (var i = 21; i <= 420; i++)
            _repo.RunGit("commit", "-q", "--allow-empty", "-m", $"Step {i} of the long branch");
        var (longBranch, longProcesses) = await DiscoverAsync(Scope("feature/long", "main"));
        var unmoved = Scope("feature/long", "main");
        unmoved.ExpectedHeadOid = longBranch.HeadOid;
        unmoved.ExpectedBaseOid = longBranch.BaseOid;
        var (again, againProcesses) = await DiscoverAsync(unmoved);

        Assert.Equal(21, shortBranch.CommitCount);
        Assert.Equal(421, longBranch.CommitCount);
        Assert.Equal(GitEvidenceReadStatus.Complete, longBranch.HistoryStatus);
        Assert.Equal(60, longBranch.Commits.Count);
        Assert.Equal(361, longBranch.CommitsOmitted);
        Assert.Equal(shortProcesses, longProcesses);
        Assert.True(again.Unchanged);
        Assert.True(againProcesses < longProcesses, $"unchanged {againProcesses}, read {longProcesses}");
    }

    /// <summary>Records how many processes ran at the same time.</summary>
    private sealed class ConcurrencyRunner(IBoundedProcessRunner inner) : IBoundedProcessRunner
    {
        private int _running;

        public int Peak { get; private set; }

        public int Total { get; private set; }

        public async Task<BoundedProcessResult> RunAsync(BoundedProcessRequest request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _running);
            lock (this)
            {
                Peak = Math.Max(Peak, now);
                Total++;
            }

            try
            {
                return await inner.RunAsync(request, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    [Fact]
    public async Task Pull_request_history_reads_dependency_updates_apart_so_they_never_take_the_room_of_the_work()
    {
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/text");
        Commit("src/Text.cs", "1\n", "Expand text decoding");
        Commit("src/App.csproj", "v1\n", "chore(deps): update package versions");
        Commit("src/Text.cs", "1\n2\n", "Add code page tests");
        Commit("src/App.csproj", "v2\n", "chore(deps): update versions (1)");
        Commit("src/App.csproj", "v3\n", "Chore(Deps): Update package versions");
        Commit("src/Text.cs", "1\n2\n3\n", "Mention chore(deps) in a subject that is not one");

        var evidence = await PullRequestEvidence("feature/text", "main", new GitEvidenceLimits { MaxHistoryCommits = 3 });

        Assert.True(evidence.Success, evidence.ErrorMessage);
        Assert.Equal(6, evidence.CommitCount);
        // Three commits of work fit a cap of three: the dependency updates did not push any of them out.
        Assert.Equal(["Expand text decoding", "Add code page tests", "Mention chore(deps) in a subject that is not one"], evidence.Commits.Select(c => c.Subject));
        Assert.Equal(0, evidence.CommitsOmitted);
        Assert.Equal(
            ["chore(deps): update package versions", "chore(deps): update versions (1)", "Chore(Deps): Update package versions"],
            evidence.DependencyCommits.Select(c => c.Subject));
        Assert.Equal(0, evidence.DependencyCommitsOmitted);
    }

    [Fact]
    public async Task Pull_request_dependency_updates_are_selected_even_when_git_is_set_to_extended_patterns()
    {
        // With grep.patternType=extended, "^chore(deps)" would be a group that matches "choredeps" and never "chore(deps)".
        _repo.RunGit("config", "grep.patternType", "extended");
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/x");
        Commit("src/A.cs", "a\n", "Add A");
        Commit("src/App.csproj", "v1\n", "chore(deps): update package versions");

        var evidence = await PullRequestEvidence("feature/x", "main");

        Assert.Equal("Add A", Assert.Single(evidence.Commits).Subject);
        Assert.Equal("chore(deps): update package versions", Assert.Single(evidence.DependencyCommits).Subject);
    }

    [Fact]
    public async Task Pull_request_excludes_target_only_commits_after_the_parent_advanced()
    {
        _repo.CommitInitial("base.txt", "base\n");
        _repo.RunGit("checkout", "-q", "-b", "develop");
        Publish("develop");
        _repo.RunGit("checkout", "-q", "-b", "feature/x");
        Commit("src/X.cs", "x\n", "Add X");
        _repo.RunGit("checkout", "-q", "develop");
        Commit("parent-only.txt", "later\n", "Parent moved on");
        Publish("develop");
        _repo.RunGit("checkout", "-q", "feature/x");

        var evidence = await PullRequestEvidence("feature/x", "develop");

        Assert.Equal(1, evidence.CommitCount);
        Assert.Equal("src/X.cs", Assert.Single(evidence.Files).Path);
    }

    [Fact]
    public async Task Pull_request_ignores_uncommitted_changes()
    {
        _repo.CommitInitial("base.txt", "base\n");
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/y");
        Commit("committed.txt", "in the branch\n", "Commit");
        _repo.WriteFile("dirty.txt", "not committed\n");
        _repo.WriteFile("base.txt", "edited but not committed\n");

        var evidence = await PullRequestEvidence("feature/y", "main");

        Assert.Equal("committed.txt", Assert.Single(evidence.Files).Path);
    }

    [Fact]
    public async Task Missing_target_is_an_error_never_a_fallback_to_another_branch()
    {
        _repo.CommitInitial();
        Publish("main");
        _repo.RunGit("checkout", "-q", "-b", "feature/z");
        Commit("z.txt", "z\n", "Z");

        var evidence = await PullRequestEvidence("feature/z", "release/9.9");

        Assert.False(evidence.Success);
        Assert.Equal(GitEvidenceErrorCodes.TargetBranchNotFound, evidence.ErrorCode);
        Assert.Empty(evidence.Files);
    }

    [Fact]
    public async Task Missing_source_unrelated_histories_and_no_commits_are_explicit_errors()
    {
        _repo.CommitInitial();
        Publish("main");

        Assert.Equal(GitEvidenceErrorCodes.SourceBranchNotFound, (await PullRequestEvidence("feature/none", "main")).ErrorCode);
        Assert.Equal(GitEvidenceErrorCodes.NoCommitsAhead, (await PullRequestEvidence("main", "main")).ErrorCode);

        _repo.RunGit("checkout", "-q", "--orphan", "island");
        _repo.RunGit("rm", "-rq", "--cached", ".");
        Commit("island.txt", "x\n", "Unrelated root");
        Assert.Equal(GitEvidenceErrorCodes.NoMergeBase, (await PullRequestEvidence("island", "main")).ErrorCode);
    }

    [Fact]
    public async Task A_tag_named_like_the_target_branch_is_never_used()
    {
        _repo.CommitInitial("base.txt", "base\n");
        _repo.RunGit("tag", "release");
        _repo.RunGit("checkout", "-q", "-b", "feature/t");
        Commit("t.txt", "t\n", "T");

        // No origin/release branch exists, only a tag called release: that is an error, not the tag.
        var evidence = await PullRequestEvidence("feature/t", "release");

        Assert.Equal(GitEvidenceErrorCodes.TargetBranchNotFound, evidence.ErrorCode);
    }

    [Theory]
    [InlineData("-c")]
    [InlineData("--upload-pack=evil")]
    [InlineData("main..HEAD")]
    [InlineData("a b")]
    [InlineData("HEAD~1")]
    [InlineData("x@{1}")]
    public async Task Branch_names_that_could_be_options_or_revision_expressions_are_rejected(string name)
    {
        _repo.CommitInitial();
        var evidence = await PullRequestEvidence(name, "main");
        Assert.Equal(GitEvidenceErrorCodes.InvalidBranchName, evidence.ErrorCode);
    }

    [Fact]
    public async Task Evidence_collection_never_changes_the_repository()
    {
        _repo.CommitInitial("a.txt", "a\n");
        _repo.WriteFile("a.txt", "b\n");
        _repo.RunGit("add", "a.txt");
        _repo.WriteFile("a.txt", "c\n");
        _repo.WriteFile("new.txt", "n\n");
        var statusBefore = _repo.RunGit("status", "--porcelain=v2").Stdout;
        var indexBefore = File.ReadAllBytes(Path.Combine(_repo.RepositoryPath, ".git", "index"));

        await CommitEvidence(GitCommitEvidenceMode.All);
        await CommitEvidence(GitCommitEvidenceMode.Staged);

        Assert.Equal(statusBefore, _repo.RunGit("status", "--porcelain=v2").Stdout);
        Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(_repo.RepositoryPath, ".git", "index")));
        Assert.All(_runner.Calls, args => Assert.DoesNotContain(args, a => a is "add" or "commit" or "fetch" or "reset" or "checkout" or "stash"));
    }

    [Fact]
    public async Task Cancellation_stops_collection()
    {
        _repo.CommitInitial();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _collector.CollectCommitAsync(_repo.RepositoryPath, Scope(), GitCommitEvidenceMode.All, new GitEvidenceLimits(), cts.Token));
    }

    /// <summary>Records every git argument list and the largest stdout actually read.</summary>
    private sealed class CountingRunner(IBoundedProcessRunner inner) : IBoundedProcessRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public int MaxStdoutBytesSeen { get; private set; }

        public async Task<BoundedProcessResult> RunAsync(BoundedProcessRequest request, CancellationToken cancellationToken)
        {
            lock (Calls)
                Calls.Add(request.Arguments);
            var result = await inner.RunAsync(request, cancellationToken);
            lock (Calls)
                MaxStdoutBytesSeen = Math.Max(MaxStdoutBytesSeen, result.Stdout.Length);
            return result;
        }
    }
}
