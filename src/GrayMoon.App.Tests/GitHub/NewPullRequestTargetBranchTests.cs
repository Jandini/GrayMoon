using GrayMoon.App.Components.Modals;
using GrayMoon.App.Services.PullRequests;
using GrayMoon.Application;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// The pull request base rule shared by the New Pull Request dialog and gm_pull_request_create
/// (<see cref="PullRequestBaseResolver"/>), and the dialog's use of it (<see cref="NewPullRequestTargetBranch"/>).
/// </summary>
public sealed class NewPullRequestTargetBranchTests
{
    private static string? Base(string? parent, string defaultBranch, string head, IReadOnlyList<string> candidates) =>
        PullRequestBaseResolver.Choose(parent, defaultBranch, head, candidates, remoteBranchesKnown: true).BaseBranch;

    private static NewPrTargetRepo Target(string? parent) =>
        new(1, "example-org", "alpha", "feature/foo", "main", parent, "https://github.com/example-org/alpha.git");

    [Fact]
    public void Workspace_defaults_to_repository_default_branch()
    {
        Assert.Equal("main", Base(null, "main", "feature/foo", ["develop", "main", "release/3.0"]));
    }

    [Fact]
    public void Feature_with_existing_parent_preselects_parent()
    {
        Assert.Equal("develop", Base("develop", "main", "feature/foo", ["develop", "main"]));
    }

    [Fact]
    public void A_parent_recorded_with_origin_prefix_is_matched_by_its_short_name()
    {
        Assert.Equal("release/3.0", Base("origin/release/3.0", "main", "feature/foo", ["main", "release/3.0"]));
    }

    /// <summary>Decision 2026-12-17: a parent branch that is not on the remote never falls back to the default branch.</summary>
    [Fact]
    public void A_parent_that_is_not_on_the_remote_chooses_no_base_and_asks_to_push_it()
    {
        var choice = PullRequestBaseResolver.Choose("embedded-documents", "main", "feature/foo", ["main", "release/3.0"], remoteBranchesKnown: true);

        Assert.Null(choice.BaseBranch);
        Assert.Equal(PullRequestBaseProblem.ParentBranchNotPublished, choice.Problem);
        Assert.Contains("Push embedded-documents first", choice.Message);
    }

    [Fact]
    public void A_parent_with_no_remote_branches_known_yet_is_not_guessed()
    {
        var choice = PullRequestBaseResolver.Choose("develop", "main", "feature/foo", ["main"], remoteBranchesKnown: false);

        Assert.Null(choice.BaseBranch);
        Assert.Equal(PullRequestBaseProblem.RemoteBranchesUnknown, choice.Problem);
    }

    [Fact]
    public void Old_Feature_without_parent_falls_back_to_default()
    {
        Assert.Equal("main", Base(null, "main", "feature/foo", ["main", "develop"]));
    }

    [Fact]
    public void Multi_repository_parents_resolve_independently()
    {
        var remotesA = NewPullRequestTargetBranch.BuildBaseCandidates(new WorkspaceBranchesSnapshot
        {
            RemoteBranches = ["origin/develop", "origin/main"],
            DefaultBranch = "main",
        });
        var remotesB = NewPullRequestTargetBranch.BuildBaseCandidates(new WorkspaceBranchesSnapshot
        {
            RemoteBranches = ["origin/release/3.0", "origin/main"],
            DefaultBranch = "main",
        });
        var remotesC = NewPullRequestTargetBranch.BuildBaseCandidates(new WorkspaceBranchesSnapshot
        {
            RemoteBranches = ["origin/main"],
            DefaultBranch = "main",
        });

        Assert.Equal("develop", Base("develop", "main", "feature/foo", remotesA));
        Assert.Equal("release/3.0", Base("release/3.0", "main", "feature/foo", remotesB));
        Assert.Null(Base("old-topic", "main", "feature/foo", remotesC));
        Assert.Equal("main", Base(null, "main", "feature/foo", remotesC));
    }

    [Fact]
    public void BuildBaseCandidates_uses_remote_short_names_not_only_local()
    {
        var candidates = NewPullRequestTargetBranch.BuildBaseCandidates(new WorkspaceBranchesSnapshot
        {
            LocalBranches = ["feature/foo"],
            RemoteBranches = ["origin/develop", "origin/main", "origin/hotfix/x"],
            DefaultBranch = "main",
        });

        Assert.Contains("develop", candidates);
        Assert.Contains("main", candidates);
        Assert.Contains("hotfix/x", candidates);
        Assert.DoesNotContain("feature/foo", candidates);
        Assert.DoesNotContain("origin/main", candidates);
    }

    [Fact]
    public void Parent_equal_to_head_is_not_preselected()
    {
        Assert.Equal("main", Base("feature/foo", "main", "feature/foo", ["feature/foo", "main"]));
    }

    /// <summary>The dialog no longer preselects the default branch for an unpublished parent; it shows the request instead.</summary>
    [Fact]
    public void The_dialog_preselects_nothing_and_asks_to_push_a_parent_that_is_not_on_the_remote()
    {
        var snapshot = new WorkspaceBranchesSnapshot { RemoteBranches = ["origin/main"], DefaultBranch = "main" };

        var resolution = NewPullRequestTargetBranch.Resolve(Target("embedded-documents"), snapshot);

        Assert.Equal(string.Empty, resolution.SelectedBase);
        Assert.Equal("Push embedded-documents first", resolution.Notice);
        Assert.Contains("not on the remote", resolution.NoticeDetail);
        Assert.Contains("main", resolution.Candidates);
    }

    [Fact]
    public void The_dialog_keeps_a_target_the_user_picked_and_preselects_a_published_parent()
    {
        var snapshot = new WorkspaceBranchesSnapshot { RemoteBranches = ["origin/main", "origin/develop"], DefaultBranch = "main" };

        Assert.Equal("main", NewPullRequestTargetBranch.Resolve(Target("embedded-documents"), snapshot, currentSelection: "main").SelectedBase);
        var published = NewPullRequestTargetBranch.Resolve(Target("develop"), snapshot);
        Assert.Equal("develop", published.SelectedBase);
        Assert.Null(published.Notice);
    }
}
