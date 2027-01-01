using GrayMoon.App.Services.GitChanges;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// The commit targets used to be fixed at the click, before the default-branch dialog and the AI step (up to
/// 600 s). A repository that got changes in that window was not committed and nothing said so.
/// </summary>
public sealed class WorkspaceCommitTargetPlannerTests
{
    private static WorkspaceGitChangesRepositoryView Repo(int id, int staged = 0, int changed = 0, string branch = "feature/x", string? defaultBranch = "main") =>
        new()
        {
            WorkspaceRepositoryId = id,
            RepositoryId = id + 100,
            RepositoryName = "repo-" + id,
            BranchName = branch,
            DefaultBranchName = defaultBranch,
            StagedCount = staged,
            ChangedCount = changed,
            Changes = [],
        };

    [Fact]
    public void Undo_across_all_repositories_leaves_a_read_only_repository_out_and_names_it()
    {
        var writable = Repo(1, changed: 2);
        var readOnly = Repo(2, changed: 3) with { IsReference = true };
        var clean = Repo(3);

        var plan = WorkspaceDiscardTargetPlanner.PlanAll([writable, readOnly, clean]);

        Assert.Equal([1], plan.Targets.Select(r => r.WorkspaceRepositoryId));
        Assert.Equal([2], plan.LeftOut.Select(r => r.WorkspaceRepositoryId));
    }

    [Fact]
    public void Undo_across_only_read_only_repositories_has_no_target()
    {
        var plan = WorkspaceDiscardTargetPlanner.PlanAll([Repo(2, changed: 3) with { IsReference = true }]);

        Assert.Empty(plan.Targets);
        Assert.Single(plan.LeftOut);
    }

    [Fact]
    public void Undo_on_one_named_read_only_repository_is_allowed_by_the_policy_and_Undo_across_all_is_not()
    {
        var subject = new GrayMoon.Application.Repositories.Policy.RepositoryPolicySubject(
            IsWorkspaceRepository: false, IsReference: true, BranchName: "main", CheckedOutTag: null, IsFeatureContext: false, IsReferenceSnapshot: false);

        Assert.True(GrayMoon.Application.Repositories.Policy.RepositoryOperationPolicy.IsAllowed(
            GrayMoon.Application.Repositories.Policy.RepositoryOperation.Discard,
            subject,
            GrayMoon.Application.Repositories.Policy.RepositoryOperationScope.Individual));
        Assert.False(GrayMoon.Application.Repositories.Policy.RepositoryOperationPolicy.IsAllowed(
            GrayMoon.Application.Repositories.Policy.RepositoryOperation.Discard,
            subject,
            GrayMoon.Application.Repositories.Policy.RepositoryOperationScope.Bulk));
    }

    [Fact]
    public void Commit_All_includes_a_repository_that_became_dirty_after_the_click_and_names_it()
    {
        var atClick = new[] { Repo(1, changed: 2) };
        var current = new[] { Repo(1, changed: 2), Repo(2, changed: 1), Repo(3) };

        var plan = WorkspaceCommitTargetPlanner.Plan(WorkspaceCommitMode.All, atClick, current);

        Assert.Equal([1, 2], plan.Targets.Select(t => t.WorkspaceRepositoryId));
        Assert.Equal(["repo-2"], plan.AddedSinceClick);
        Assert.Empty(plan.LeftOut);
    }

    /// <summary>
    /// Issue 16, decision 6: the AI wrote the message for the click's repositories before the commit started. A
    /// repository that changed while it was written is not committed under that message: it is left and named.
    /// </summary>
    [Fact]
    public void Commit_with_an_AI_message_leaves_a_repository_that_changed_while_it_was_written_for_the_next_commit()
    {
        var atClick = new[] { Repo(1, changed: 2) };
        var current = new[] { Repo(1, changed: 3), Repo(2, changed: 1), Repo(3) };

        var plan = WorkspaceCommitTargetPlanner.Plan(WorkspaceCommitMode.All, atClick, current, messageWrittenForClick: true);

        Assert.Equal([1], plan.Targets.Select(t => t.WorkspaceRepositoryId));
        Assert.Equal(["repo-2"], plan.LeftForNextCommit);
        Assert.Empty(plan.AddedSinceClick);
        Assert.Empty(plan.LeftOut);
        Assert.Equal(
            "repo-2 changed while the commit message was being written - left for the next commit.",
            WorkspaceCommitTargetPlanner.DescribeLeftForNextCommit(plan.LeftForNextCommit!));
    }

    [Fact]
    public void Commit_Staged_uses_the_current_staged_counts()
    {
        var atClick = new[] { Repo(1, staged: 1) };
        var current = new[] { Repo(1, staged: 1), Repo(2, staged: 3), Repo(3, changed: 4) };

        var plan = WorkspaceCommitTargetPlanner.Plan(WorkspaceCommitMode.Staged, atClick, current);

        Assert.Equal([1, 2], plan.Targets.Select(t => t.WorkspaceRepositoryId));
        Assert.Equal(["repo-2"], plan.AddedSinceClick);
    }

    [Fact]
    public void A_clicked_repository_whose_counts_are_zero_now_is_still_sent_so_the_Worker_decides()
    {
        var plan = WorkspaceCommitTargetPlanner.Plan(WorkspaceCommitMode.All, [Repo(1, changed: 2)], [Repo(1)]);

        Assert.Equal([1], plan.Targets.Select(t => t.WorkspaceRepositoryId));
        Assert.Empty(plan.AddedSinceClick);
    }

    [Fact]
    public void A_repository_on_its_default_branch_that_was_not_confirmed_is_left_out_with_the_reason()
    {
        var atClick = new[] { Repo(1, changed: 1, branch: "main") };
        var current = new[] { Repo(1, changed: 1, branch: "main"), Repo(2, changed: 1, branch: "main"), Repo(3, changed: 1) };

        var plan = WorkspaceCommitTargetPlanner.Plan(WorkspaceCommitMode.All, atClick, current);

        // 1 was confirmed in the dialog, 3 is on a feature branch, 2 would be a commit to main nobody agreed to.
        Assert.Equal([1, 3], plan.Targets.Select(t => t.WorkspaceRepositoryId));
        var (repository, reason) = Assert.Single(plan.LeftOut);
        Assert.Equal(2, repository.WorkspaceRepositoryId);
        Assert.Contains("default branch (main)", reason);
    }

    [Fact]
    public void A_clicked_repository_that_moved_to_its_default_branch_after_the_click_is_left_out()
    {
        var plan = WorkspaceCommitTargetPlanner.Plan(
            WorkspaceCommitMode.All, [Repo(1, changed: 1)], [Repo(1, changed: 1, branch: "main")]);

        Assert.Empty(plan.Targets);
        Assert.Equal(1, Assert.Single(plan.LeftOut).Repository.WorkspaceRepositoryId);
    }

    [Fact]
    public void A_clicked_repository_that_left_the_context_is_reported()
    {
        var plan = WorkspaceCommitTargetPlanner.Plan(WorkspaceCommitMode.All, [Repo(1, changed: 1), Repo(2, changed: 1)], [Repo(1, changed: 1)]);

        Assert.Equal([1], plan.Targets.Select(t => t.WorkspaceRepositoryId));
        var (repository, reason) = Assert.Single(plan.LeftOut);
        Assert.Equal(2, repository.WorkspaceRepositoryId);
        Assert.Contains("no longer part of this context", reason);
    }
}
