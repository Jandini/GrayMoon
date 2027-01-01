using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;

namespace GrayMoon.Worker.Tests.Features;

/// <summary>
/// Where the worktree of a repository that joins a Feature starts. Real git repositories: a bare origin.git, the main
/// checkout ws/repo with a linked worktree beside it, and a second clone that stands for another person. Every case
/// also holds that the main checkout keeps its HEAD, its branches and its files.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ResolveFeatureBaseCommandTests : IDisposable
{
    private const string Feature = "team/login";

    private readonly string _root = Directory.CreateTempSubdirectory("graymoon-rfb-").FullName;
    private readonly WorkerCommandHost _host = new();
    private readonly string _repo;

    public ResolveFeatureBaseCommandTests()
    {
        _repo = GitScenarios.ClonedRepository(_root, push: true);
        // The copied clone still names the template's origin.
        Git(_repo, $"remote set-url origin \"{Origin}\"");
        Git(_repo, "worktree add -q -b other-feature ../linked");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "a change of the person\n");
    }

    public void Dispose()
    {
        _host.Dispose();
        TestDirectory.Delete(_root);
    }

    private string Origin => Path.Combine(_root, "origin.git");

    [Fact]
    public async Task The_base_is_the_tip_on_origin_and_only_that_branch_is_fetched()
    {
        var tip = PushFromOther("engineering", "first");
        PushFromOther("unrelated", "second");
        Git(Path.Combine(_root, "other"), "tag v9");
        Git(Path.Combine(_root, "other"), "push -q origin v9");

        var response = await ResolveAsync("engineering");

        AssertBase(response, "engineering", tip);
        Assert.True(response.ParentOnOrigin);
        Assert.False(response.UsedDefaultBranch);
        Assert.Null(response.LocalOnlyCommits);
        Assert.Equal(["refs/remotes/origin/engineering", "refs/remotes/origin/main"], Refs(_repo, "refs/remotes/origin"));
        Assert.Empty(Refs(_repo, "refs/tags"));
    }

    [Fact]
    public async Task Commits_that_only_the_local_parent_has_are_counted_and_the_base_stays_the_tip_on_origin()
    {
        var tip = PushFromOther("engineering", "first");
        var linked = Path.Combine(_root, "ws", "linked");
        Git(linked, "checkout -q -b engineering main");
        Commit(linked, "one");
        Commit(linked, "two");

        var response = await ResolveAsync("engineering");

        AssertBase(response, "engineering", tip);
        Assert.Equal(2, response.LocalOnlyCommits);
    }

    [Theory]
    [InlineData("engineering")]
    [InlineData(null)]
    public async Task Without_such_a_branch_or_a_candidate_the_default_branch_is_the_parent(string? candidate)
    {
        var tip = PushFromOther("main", "newer on origin");

        var response = await ResolveAsync(candidate);

        AssertBase(response, "main", tip);
        Assert.True(response.UsedDefaultBranch);
        Assert.Null(response.LocalOnlyCommits);
    }

    [Fact]
    public async Task A_default_branch_that_the_clone_does_not_know_is_asked_for()
    {
        Git(Origin, "branch -m main trunk");
        Git(_repo, "update-ref -d refs/remotes/origin/main");
        var response = await ResolveAsync(null);

        AssertBase(response, "trunk", Git(Origin, "rev-parse refs/heads/trunk"));
        Assert.True(response.UsedDefaultBranch);
    }

    [Fact]
    public async Task A_local_parent_whose_commits_origin_has_is_published_by_name()
    {
        Git(_repo, "branch engineering main");
        var sha = Git(_repo, "rev-parse main");

        var response = await ResolveAsync("engineering");

        AssertBase(response, "engineering", sha);
        Assert.True(response.Published);
        Assert.True(response.ParentOnOrigin);
        Assert.Equal(sha, Git(Origin, "rev-parse refs/heads/engineering"));
    }

    [Fact]
    public async Task Without_consent_nothing_is_published()
    {
        Git(_repo, "branch engineering main");

        var response = await ResolveAsync("engineering", consent: false);

        AssertRefused(response, ResolveFeatureBaseRefusals.PublicationRequired);
        Assert.Equal(["refs/heads/main"], Refs(Origin, "refs/heads"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_local_parent_with_unpushed_commits_is_refused_and_nothing_is_uploaded(bool wasOnOrigin)
    {
        var linked = Path.Combine(_root, "ws", "linked");
        Git(linked, "checkout -q -b engineering main");
        Commit(linked, "only here");
        // The branch was on origin and was deleted there: the ref this clone still has proves nothing.
        if (wasOnOrigin)
            Git(_repo, "update-ref refs/remotes/origin/engineering refs/heads/engineering");

        var response = await ResolveAsync("engineering");

        AssertRefused(response, ResolveFeatureBaseRefusals.UnpushedCommits);
        Assert.Contains("1 commit ", response.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["refs/heads/main"], Refs(Origin, "refs/heads"));
    }

    /// <summary>Nobody can push to an archived repository, so a refusal would have no way out.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repository_nobody_can_push_to_starts_at_the_local_tip_and_says_that_it_is_not_published(bool hasUnpushedCommits)
    {
        var linked = Path.Combine(_root, "ws", "linked");
        Git(linked, "checkout -q -b engineering main");
        if (hasUnpushedCommits)
            Commit(linked, "only here");

        var response = await ResolveAsync("engineering", consent: false, cannotBePushed: true);

        AssertBase(response, "engineering", Git(linked, "rev-parse HEAD"));
        Assert.Equal((true, false, false, false), (response.ParentNotPublished, response.Published, response.ParentOnOrigin, response.UsedDefaultBranch));
        Assert.Equal(["refs/heads/main"], Refs(Origin, "refs/heads"));
    }

    [Fact]
    public async Task A_repository_nobody_can_push_to_starts_at_the_tip_on_origin_when_the_branch_is_there()
    {
        var tip = PushFromOther("engineering", "first");

        var response = await ResolveAsync("engineering", consent: false, cannotBePushed: true);

        AssertBase(response, "engineering", tip);
        Assert.Equal((false, true), (response.ParentNotPublished, response.ParentOnOrigin));
    }

    [Fact]
    public async Task Without_a_connector_token_origin_is_not_asked()
    {
        _host.Token = null;

        AssertRefused(await ResolveAsync("main"), ResolveFeatureBaseRefusals.NoToken);
        Assert.DoesNotContain(_host.Processes.Starts, p => p.Arguments.Contains("fetch", StringComparison.Ordinal));
    }

    /// <summary>It is not a default branch, and the answer does not call it one.</summary>
    [Theory]
    [InlineData("engineering", true)]
    [InlineData("work", false)]
    public async Task Without_origin_and_a_default_branch_the_checked_out_branch_is_named_as_that(string candidate, bool usedCheckedOut)
    {
        Git(_repo, "remote remove origin");
        Git(_repo, "branch -m main work");

        var response = await ResolveAsync(candidate);

        AssertBase(response, "work", Git(_repo, "rev-parse refs/heads/work"));
        Assert.Equal((usedCheckedOut, false), (response.UsedCheckedOutBranch, response.UsedDefaultBranch));
    }

    [Theory]
    [InlineData("engineering")]
    [InlineData(null)]
    public async Task A_fetch_that_fails_refuses_and_the_local_branch_is_no_substitute(string? candidate)
    {
        Git(_repo, "branch engineering main");
        Directory.Move(Origin, Origin + ".gone");

        var response = await ResolveAsync(candidate);

        AssertRefused(response, ResolveFeatureBaseRefusals.FetchFailed);
        Assert.Contains("origin.git", response.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("engineering", "engineering", false)]
    [InlineData("engineering", "main", true)]
    [InlineData(null, "main", true)]
    public async Task A_repository_without_origin_starts_from_the_tip_of_its_local_parent(string? candidate, string parent, bool usedDefault)
    {
        Git(_repo, "remote remove origin");
        if (parent == "engineering")
        {
            var linked = Path.Combine(_root, "ws", "linked");
            Git(linked, "checkout -q -b engineering main");
            Commit(linked, "only here");
        }

        var response = await ResolveAsync(candidate);

        AssertBase(response, parent, Git(_repo, $"rev-parse refs/heads/{parent}"));
        Assert.Equal((usedDefault, false, false), (response.UsedDefaultBranch, response.ParentOnOrigin, response.Published));
        Assert.DoesNotContain(_host.Processes.Starts, p => p.Arguments.Contains("fetch", StringComparison.Ordinal) || p.Arguments.Contains("push", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("team/login")]
    [InlineData("team/login/part")]
    [InlineData("team")]
    public async Task An_existing_branch_that_the_Feature_branch_collides_with_refuses(string existing)
    {
        PushFromOther("engineering", "first");
        Git(_repo, $"branch {existing} main");

        var response = await ResolveAsync("engineering");

        AssertRefused(response, ResolveFeatureBaseRefusals.Collision);
        Assert.Contains(existing, response.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["refs/remotes/origin/main"], Refs(_repo, "refs/remotes/origin"));
    }

    [Fact]
    public async Task A_Feature_branch_that_is_only_on_origin_refuses_too()
    {
        PushFromOther(Feature, "work of somebody else");
        Git(_repo, "fetch -q origin");

        AssertRefused(await ResolveAsync("main"), ResolveFeatureBaseRefusals.Collision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tag_and_a_read_only_repository_stay_at_the_HEAD_of_the_main_checkout(bool readOnly)
    {
        PushFromOther("main", "newer on origin");
        if (!readOnly)
        {
            Git(_repo, "tag v1 main");
            Git(_repo, "checkout -q v1");
        }

        var response = await ResolveAsync("main", readOnly: readOnly);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal((true, (string?)null, Git(_repo, "rev-parse HEAD")), (response.Detached, response.ParentBranch, response.BaseCommit));
        Assert.Equal(readOnly ? (null, "main") : ("v1", null), (response.Tag, response.SourceBranch));
        Assert.DoesNotContain(_host.Processes.Starts, p => p.Arguments.Contains("fetch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("--upload-pack=x", Feature)]
    [InlineData("a..b", Feature)]
    [InlineData("main", "-D")]
    [InlineData("main", "")]
    public async Task A_name_git_could_read_as_something_else_starts_no_git_process(string candidate, string featureBranch)
    {
        var response = await RunAsync(Request(candidate, featureBranch));

        AssertRefused(response, ResolveFeatureBaseRefusals.Failed);
        Assert.Empty(_host.Processes.Starts);
    }

    [Fact]
    public async Task A_Feature_branch_that_cannot_be_read_is_not_a_free_name()
    {
        _host.Processes.AnswerInstead = start => start.Arguments.Contains($"refs/heads/{Feature}", StringComparison.Ordinal)
            ? new CommandLineResult(-1, null, "The command timed out.")
            : null;

        AssertRefused(await ResolveAsync("main"), ResolveFeatureBaseRefusals.Failed);
    }

    /// <summary>Runs the command, and holds that the main checkout and its local branches are as before.</summary>
    private async Task<ResolveFeatureBaseResponse> ResolveAsync(string? candidate, bool consent = true, bool readOnly = false, bool cannotBePushed = false)
    {
        var before = Checkout();
        var request = Request(candidate, Feature, consent, readOnly);
        request.CannotBePushed = cannotBePushed;
        var response = await RunAsync(request);
        Assert.Equal(before, Checkout());
        return response;
    }

    private string[] Checkout() =>
    [
        Git(_repo, "rev-parse HEAD --symbolic-full-name HEAD"),
        Git(_repo, "for-each-ref \"--format=%(refname) %(objectname)\" refs/heads refs/tags"),
        Git(_repo, "status --porcelain"),
        File.ReadAllText(Path.Combine(_repo, "README.md")),
        Git(_repo, "worktree list"),
    ];

    private async Task<ResolveFeatureBaseResponse> RunAsync(ResolveFeatureBaseRequest request) =>
        Assert.IsType<ResolveFeatureBaseResponse>(await _host.RunAsync(WorkerHubMethods.ResolveFeatureBase, request));

    private ResolveFeatureBaseRequest Request(string? candidate, string featureBranch, bool consent = true, bool readOnly = false) => new()
    {
        WorkspaceRoot = _root,
        WorkspaceName = "ws",
        RepositoryName = "repo",
        RepositoryId = 7,
        CandidateParentBranch = candidate,
        FeatureBranch = featureBranch,
        ReadOnly = readOnly,
        PublishParentBranch = consent,
    };

    private static void AssertBase(ResolveFeatureBaseResponse response, string parent, string sha)
    {
        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal((parent, sha, false, (string?)null), (response.ParentBranch, response.BaseCommit, response.Detached, response.Refusal));
    }

    private static void AssertRefused(ResolveFeatureBaseResponse response, string refusal)
    {
        Assert.Equal((false, refusal, (string?)null), (response.Success, response.Refusal, response.BaseCommit));
        Assert.False(string.IsNullOrWhiteSpace(response.ErrorMessage));
    }

    /// <summary>Another person commits on <paramref name="branch"/> and pushes it. Returns the commit.</summary>
    private string PushFromOther(string branch, string text)
    {
        var other = Path.Combine(_root, "other");
        if (!Directory.Exists(other))
        {
            Git(_root, $"clone -q \"{Origin}\" other");
            Git(other, "config user.email other@example.com");
            Git(other, "config user.name Other");
        }

        Commit(other, text);
        Git(other, $"push -q origin HEAD:refs/heads/{branch}");
        return Git(other, "rev-parse HEAD");
    }

    private static void Commit(string repo, string text)
    {
        File.WriteAllText(Path.Combine(repo, "file.txt"), text + "\n");
        Git(repo, "add -A");
        Git(repo, $"commit -q -m \"{text}\"");
    }

    private static string[] Refs(string repo, string prefix) =>
        Git(repo, $"for-each-ref --format=%(refname) {prefix}").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => !name.EndsWith("/HEAD", StringComparison.Ordinal)).ToArray();

    private static string Git(string workingDirectory, string args) => GitConfigTestSupport.Git(workingDirectory, args).Trim();
}
