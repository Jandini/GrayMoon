using GrayMoon.Abstractions.Worker;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// A second try for a repository that was never a member of its Feature. The first one left a branch and an entry for the
/// worktree, and somebody can have committed on that branch since.
/// </summary>
public sealed class CreateGitWorktreeRetryTests : IDisposable
{
    private const string Feature = "login";

    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-retry-").FullName;
    private readonly WorkerCommandHost _host = new();
    private readonly string _repo;
    private readonly string _worktree;
    private readonly string _base;

    public CreateGitWorktreeRetryTests()
    {
        _repo = Path.Combine(_root, "repo");
        GitScenarios.CommittedRepository(_repo);
        _worktree = Path.Combine(_root, "features", Feature, "repo");
        Directory.CreateDirectory(Path.GetDirectoryName(_worktree)!);
        _base = Git(_repo, "rev-parse HEAD");
        Git(_repo, $"worktree add -q -b {Feature} \"{_worktree}\"");
    }

    public void Dispose()
    {
        _host.Dispose();
        TestDirectory.Delete(_root);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_branch_that_has_moved_is_refused_and_keeps_its_commits(bool hasFolder)
    {
        var moved = MoveBranch(hasFolder);
        var before = Git(_repo, "worktree list --porcelain");

        var refused = await CreateAsync(requireBranchAtBase: true);

        Assert.Equal((false, CreateGitWorktreeErrorCodes.BranchNotAtBase), (refused.Success, refused.ErrorCode));
        Assert.Contains(moved, refused.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(_base, refused.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal((moved, before, hasFolder), (Git(_repo, $"rev-parse refs/heads/{Feature}"), Git(_repo, "worktree list --porcelain"), Directory.Exists(_worktree)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_branch_at_the_base_is_taken_over(bool hasFolder)
    {
        if (!hasFolder)
            TestDirectory.Delete(_worktree);

        var created = await CreateAsync(requireBranchAtBase: true);

        Assert.True(created.Success, created.ErrorMessage);
        Assert.Equal(_base, Git(_worktree, "rev-parse HEAD"));
    }

    /// <summary>Repair of a member: the commits on the branch are the work of the Feature.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_branch_of_a_member_is_taken_as_it_is(bool hasFolder)
    {
        var moved = MoveBranch(hasFolder);

        var created = await CreateAsync(requireBranchAtBase: false);

        Assert.True(created.Success, created.ErrorMessage);
        Assert.Equal(moved, Git(_worktree, "rev-parse HEAD"));
    }

    private string MoveBranch(bool hasFolder)
    {
        Git(_worktree, "commit -q --allow-empty -m work");
        var moved = Git(_worktree, "rev-parse HEAD");
        if (!hasFolder)
            TestDirectory.Delete(_worktree);
        return moved;
    }

    private async Task<CreateGitWorktreeResponse> CreateAsync(bool requireBranchAtBase) =>
        Assert.IsType<CreateGitWorktreeResponse>(await _host.RunAsync(WorkerHubMethods.CreateGitWorktree, new CreateGitWorktreeRequest
        {
            MainRepositoryPath = _repo,
            WorktreePath = _worktree,
            BranchName = Feature,
            BaseCommitSha = _base,
            RequireBranchAtBase = requireBranchAtBase,
        }));

    private static string Git(string workingDirectory, string args) => GitConfigTestSupport.Git(workingDirectory, args).Trim();
}
