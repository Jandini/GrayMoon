using GrayMoon.Common;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// What a Feature branch with no upstream counts as its own, for each state of its parent branch: the commits on neither
/// the local parent branch nor origin/parent (<see cref="ParentBranchRefs"/>). The counts, the inspection before a removal
/// and the sync snapshot give the same answer, and an undo stops where the branch left the nearer of the two.
/// </summary>
[Trait("Category", "Slow")]
public sealed class DivergenceBaseCompareRefTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-divbase-").FullName;
    private readonly InterceptingCommandLine _commandLine = new(WorktreeTestServices.NewCommandLine());
    private readonly GitCliRepositoryReader _reader;
    private readonly GitWorktreeService _worktrees;
    private readonly GitService _git;
    private readonly string _main;
    private readonly string _worktree;

    public DivergenceBaseCompareRefTests()
    {
        var services = new WorktreeTestServices(_commandLine);
        _reader = services.Reader;
        _worktrees = services.Worktrees;
        _git = new GitService(Options.Create(new WorkerOptions()), NullLogger<GitService>.Instance, services.Runner, _reader, new LibGit2SharpGitIgnoreService());
        GitScenarios.SeededRemote(_root);
        GitConfigTestSupport.Git(_root, "clone -q origin.git repo");
        _main = Path.Combine(_root, "repo");
        Git(_main, "config user.email t@example.com");
        Git(_main, "config user.name T");
        _worktree = Path.Combine(_root, "features", "f", "repo");
    }

    public void Dispose() => TestDirectory.Delete(_root);

    [Fact]
    public async Task Local_parent_behind_origin_count()
    {
        await LocalParentBehindOriginAsync();
        Assert.Equal(0, await OutgoingAsync());
    }

    [Fact]
    public async Task Local_parent_behind_origin_inspection()
    {
        await LocalParentBehindOriginAsync();
        Assert.Equal(0, await AheadOfDefaultAsync());
    }

    [Fact]
    public async Task Local_parent_behind_origin_undo_keeps_the_commits_of_origin()
    {
        await LocalParentBehindOriginAsync();
        var baseSha = Git(_worktree, "rev-parse HEAD").Trim();
        Commit(_worktree, "own.txt");
        var (success, error) = await _git.ResetToRemoteAsync(_worktree, "feature/x", keepChanges: false, CancellationToken.None);
        Assert.True(success, error);
        Assert.Equal(baseSha, Git(_worktree, "rev-parse HEAD").Trim());
    }

    [Fact]
    public async Task No_local_parent_count()
    {
        await NoLocalParentAsync();
        Assert.Equal(0, await OutgoingAsync());
    }

    [Fact]
    public async Task No_local_parent_inspection()
    {
        await NoLocalParentAsync();
        Assert.Equal(0, await AheadOfDefaultAsync());
    }

    [Fact]
    public async Task Parent_not_published_keeps_its_count()
    {
        ParentWithCommit();
        await CreateFeatureAsync("parent");
        Commit(_worktree, "own.txt");
        Assert.Equal(1, await OutgoingAsync());
        Assert.Equal(1, await AheadOfDefaultAsync());
    }

    [Fact]
    public async Task Published_parent_with_newer_local_commits_count()
    {
        await LocalParentAheadOfOriginAsync();
        Assert.Equal(0, await OutgoingAsync());
    }

    [Fact]
    public async Task Published_parent_with_newer_local_commits_inspection()
    {
        await LocalParentAheadOfOriginAsync();
        Assert.Equal(0, await AheadOfDefaultAsync());
    }

    [Fact]
    public async Task Published_parent_with_newer_local_commits_undo_keeps_the_parent_commits()
    {
        await LocalParentAheadOfOriginAsync();
        var baseSha = Git(_worktree, "rev-parse HEAD").Trim();
        Commit(_worktree, "own.txt");
        var (success, error) = await _git.ResetToRemoteAsync(_worktree, "feature/x", keepChanges: false, CancellationToken.None);
        Assert.True(success, error);
        Assert.Equal(baseSha, Git(_worktree, "rev-parse HEAD").Trim());
    }

    [Theory]
    [InlineData("behind")]
    [InlineData("ahead")]
    [InlineData("diverged-from-local")]
    [InlineData("diverged-from-origin")]
    [InlineData("no-local")]
    [InlineData("not-published")]
    public async Task All_readers_count_only_the_commits_of_the_Feature_and_undo_removes_only_those(string parent)
    {
        await CreateFeatureOnParentAsync(parent);
        await AssertAllReadersAsync(0);

        var start = Git(_worktree, "rev-parse HEAD").Trim();
        Commit(_worktree, "own1.txt");
        Commit(_worktree, "own2.txt");
        await AssertAllReadersAsync(2);

        var (success, error) = await _git.ResetToRemoteAsync(_worktree, "feature/x", keepChanges: false, CancellationToken.None);

        Assert.True(success, error);
        Assert.Equal(start, Git(_worktree, "rev-parse HEAD").Trim());
        await AssertAllReadersAsync(0);
    }

    [Fact]
    public async Task Neither_parent_ref_keeps_the_default_branch()
    {
        ParentWithCommit();
        await CreateFeatureAsync("parent");
        Git(_main, "checkout -q main");
        Git(_main, "branch -D parent");

        await AssertAllReadersAsync(1);   // the commit of the lost parent is on nothing but this branch
    }

    [Fact]
    public async Task A_tag_with_the_name_of_the_parent_does_not_stand_in_for_it()
    {
        Git(_main, "tag parent");
        ParentWithCommit();
        await CreateFeatureAsync("refs/heads/parent");
        await AssertAllReadersAsync(0);
    }

    /// <summary>With both lines of a diverged parent merged in, going back to one would drop commits of the other.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Undo_is_refused_when_the_branch_merged_both_lines_of_a_diverged_parent(bool keepChanges)
    {
        await CreateFeatureOnParentAsync("diverged-from-local");
        Git(_worktree, "merge -q --no-edit origin/parent");
        await AssertAllReadersAsync(1);   // the merge commit
        var head = Git(_worktree, "rev-parse HEAD").Trim();

        var (success, error) = await _git.ResetToRemoteAsync(_worktree, "feature/x", keepChanges, CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Nothing was changed", error);
        Assert.Equal(head, Git(_worktree, "rev-parse HEAD").Trim());
        Assert.Equal("", Git(_worktree, "status --porcelain").Trim());
    }

    /// <summary>
    /// "git could not list the refs" is not "there is no parent": the default branch would then be compared with, which
    /// counts the commits of the parent as the Feature's and undoes them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_ref_listing_leaves_the_counts_unknown_and_refuses_the_undo(bool keepChanges)
    {
        await LocalParentAheadOfOriginAsync();
        Commit(_worktree, "own.txt");
        var head = Git(_worktree, "rev-parse HEAD").Trim();
        _commandLine.Intercept = (call, run) => IsParentListing(call)
            ? Task.FromResult(new CommandLineResult(128, "", "fatal: not now"))
            : run();

        var probe = await _reader.ProbeCommitCountsAsync(_worktree, "feature/x", "origin/main", CancellationToken.None);
        var ahead = await AheadOfDefaultAsync();
        var (success, error) = await _git.ResetToRemoteAsync(_worktree, "feature/x", keepChanges, CancellationToken.None);

        Assert.False(probe.CountsProbed);
        Assert.Null(probe.Outgoing);
        Assert.Null(ahead);
        Assert.False(success);
        Assert.Contains("Nothing was changed", error);
        Assert.Equal(head, Git(_worktree, "rev-parse HEAD").Trim());
        Assert.Equal("", Git(_worktree, "status --porcelain").Trim());
    }

    /// <summary>A branch compared with itself never has a commit of its own.</summary>
    [Theory]
    [InlineData(true, 1)]    // origin/parent has the first commit
    [InlineData(false, 2)]   // no origin/parent: the default branch
    public async Task A_branch_with_the_name_of_the_parent_is_not_compared_with_itself(bool published, int expected)
    {
        ParentWithCommit();
        if (published)
            Git(_main, "push -q origin parent");
        Git(_main, "checkout -q main");
        Git(_main, $"worktree add -q \"{_worktree}\" parent");
        await _git.SetDivergenceBaseBranchAsync(_worktree, "parent", CancellationToken.None);
        Commit(_worktree, "own.txt");

        await AssertAllReadersAsync(expected, "parent");
    }

    [Fact]
    public async Task An_undo_on_a_branch_with_the_name_of_the_parent_goes_back_to_the_default_branch()
    {
        ParentWithCommit();
        await _git.SetDivergenceBaseBranchAsync(_main, "parent", CancellationToken.None);

        var (success, error) = await _git.ResetToRemoteAsync(_main, "parent", keepChanges: false, CancellationToken.None);

        Assert.True(success, error);
        Assert.Equal(Git(_main, "rev-parse origin/main"), Git(_main, "rev-parse HEAD"));
    }

    /// <summary>The checkout can be switched in a terminal while the undo looks for its target.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_undo_changes_nothing_when_the_branch_is_switched_before_the_reset(bool keepChanges)
    {
        await LocalParentAheadOfOriginAsync();
        Git(_worktree, "checkout -q -b other");
        Commit(_worktree, "other.txt");
        var other = Git(_worktree, "rev-parse HEAD").Trim();
        Git(_worktree, "checkout -q feature/x");
        _commandLine.Intercept = async (call, run) =>
        {
            var result = await run();
            if (call.List is ["merge-base", ..])
                Git(_worktree, "checkout -q other");
            return result;
        };

        var (success, error) = await _git.ResetToRemoteAsync(_worktree, "feature/x", keepChanges, CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Nothing was changed", error);
        Assert.Equal(other, Git(_worktree, "rev-parse HEAD").Trim());
        Assert.Equal("", Git(_worktree, "status --porcelain").Trim());
    }

    private static bool IsParentListing(CommandLineCall call)
        => call.List is { } list && list.Contains("for-each-ref") && list.Contains("refs/heads/parent");

    private sealed class InterceptingCommandLine(ICommandLineLauncher inner) : PassingCommandLine(inner)
    {
        public Func<CommandLineCall, Func<Task<CommandLineResult>>, Task<CommandLineResult>>? Intercept { get; set; }

        protected override Task<CommandLineResult> OnRunAsync(
            CommandLineCall call, Func<CancellationToken, Task<CommandLineResult>> run, CancellationToken cancellationToken)
            => Intercept is { } intercept ? intercept(call, () => run(cancellationToken)) : run(cancellationToken);
    }

    private async Task CreateFeatureOnParentAsync(string parent)
    {
        switch (parent)
        {
            case "behind":
                await LocalParentBehindOriginAsync();
                break;
            case "ahead":
                await LocalParentAheadOfOriginAsync();
                break;
            case "no-local":
                await NoLocalParentAsync();
                break;
            case "not-published":
                ParentWithCommit();
                await CreateFeatureAsync("parent");
                break;
            default:
                ParentWithCommit();
                Commit(_main, "remote-only.txt");
                Git(_main, "push -q origin parent");
                Git(_main, "reset -q --hard HEAD~1");
                Commit(_main, "local-only.txt");
                await CreateFeatureAsync(parent == "diverged-from-local" ? "parent" : "origin/parent");
                break;
        }
    }

    private async Task AssertAllReadersAsync(int expected, string branch = "feature/x")
    {
        var snapshot = new LibGit2SharpLocalGitSnapshotReader()
            .Read(_worktree, new LocalGitSnapshotRequest("parent"), CancellationToken.None);
        Assert.Equal(
            (expected, expected, expected),
            (await OutgoingAsync(branch), await AheadOfDefaultAsync(), snapshot.CurrentBranchCounts!.Outgoing));
    }

    private void ParentWithCommit()
    {
        Git(_main, "checkout -q -b parent");
        Commit(_main, "p1.txt");
    }

    /// <summary>origin/parent has a commit the local parent lacks, and the Feature starts at origin/parent.</summary>
    private async Task LocalParentBehindOriginAsync()
    {
        ParentWithCommit();
        Commit(_main, "p2.txt");
        Git(_main, "push -q origin parent");
        Git(_main, "reset -q --hard HEAD~1");
        await CreateFeatureAsync("origin/parent");
    }

    private async Task NoLocalParentAsync()
    {
        ParentWithCommit();
        Git(_main, "push -q origin parent");
        Git(_main, "checkout -q main");
        Git(_main, "branch -D parent");
        await CreateFeatureAsync("origin/parent");
    }

    /// <summary>A Feature of today: it starts at the local parent, which has a commit that was not pushed.</summary>
    private async Task LocalParentAheadOfOriginAsync()
    {
        ParentWithCommit();
        Git(_main, "push -q origin parent");
        Commit(_main, "p2.txt");
        await CreateFeatureAsync("parent");
    }

    private async Task CreateFeatureAsync(string start)
    {
        var created = await new CreateGitWorktreeCommand(_git, _worktrees).ExecuteAsync(new CreateGitWorktreeRequest
        {
            MainRepositoryPath = _main,
            WorktreePath = _worktree,
            BranchName = "feature/x",
            BaseCommitSha = Git(_main, $"rev-parse {start}").Trim(),
            DivergenceBaseBranch = "parent",
        });
        Assert.True(created.Success, created.ErrorMessage);
    }

    private async Task<int?> OutgoingAsync(string branch = "feature/x")
        => (await _reader.ProbeCommitCountsAsync(_worktree, branch, "origin/main", CancellationToken.None)).Outgoing;

    private async Task<int?> AheadOfDefaultAsync()
        => (await new InspectWorktreeCommand(_worktrees).ExecuteAsync(new InspectWorktreeRequest
        {
            MainRepositoryPath = _main,
            WorktreePath = _worktree,
            DefaultBranch = "main",
            FeatureBranch = "feature/x",
        })).AheadOfDefault;

    private static void Commit(string repo, string file)
    {
        File.WriteAllText(Path.Combine(repo, file), "x\n");
        Git(repo, "add -A");
        Git(repo, $"commit -q -m {file}");
    }

    private static string Git(string repo, string args) => GitConfigTestSupport.Git(repo, args);
}
