using GrayMoon.App.Components.Modals;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Policy;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.App.Tests.Sync;

/// <summary>
/// Issue 561: a pull request of a read only repository cannot be merged, and the service refuses it. The controls
/// say so before the click: the chip looks disabled, the merge dialog's merge action is disabled, and Merge PRs...
/// lists the pull request without letting it be selected.
/// </summary>
public sealed class ReadOnlyMergeControlsTests
{
    private static WorkspaceRepositoryLink Link(bool isReference = false, bool isSnapshot = false, WorkspaceRepositoryRole role = WorkspaceRepositoryRole.Source) =>
        new() { BranchName = "feature/x", IsReference = isReference, IsReferenceSnapshot = isSnapshot, Role = role };

    private static PullRequestInfo OpenPr(bool inParent = false) =>
        new() { Number = 12, State = "open", Mergeable = true, MergeableState = "clean", IsInParentRepository = inParent };

    [Fact]
    public void A_read_only_repository_has_the_policy_message_as_its_merge_reason()
    {
        Assert.Equal(RepositoryOperationPolicy.ReferenceMessage, Link(isReference: true).BlockedReason(RepositoryOperation.MergePullRequest));
        Assert.Equal(
            RepositoryOperationPolicy.ReferenceSnapshotMessage,
            Link(isReference: true, isSnapshot: true).BlockedReason(RepositoryOperation.MergePullRequest, isFeatureContext: true));
        Assert.Equal(
            RepositoryOperationPolicy.ReferenceMessage,
            Link(isReference: true).BlockedReason(RepositoryOperation.MergePullRequest, scope: RepositoryOperationScope.Bulk));
    }

    [Fact]
    public void An_ordinary_repository_and_the_Workspace_repository_have_no_merge_reason()
    {
        Assert.Null(Link().BlockedReason(RepositoryOperation.MergePullRequest));
        Assert.Null(Link(isReference: true, role: WorkspaceRepositoryRole.Workspace).BlockedReason(RepositoryOperation.MergePullRequest));
    }

    [Fact]
    public void The_chip_of_a_read_only_repository_is_shown_as_blocked_with_the_reason()
    {
        var pr = OpenPr();

        Assert.True(PullRequestChip.IsMergeBlocked(pr, RepositoryOperationPolicy.ReferenceMessage));
        Assert.Equal(
            "PR #12 - Repository is read only. Merge is not available. Click to view the pull request.",
            PullRequestChip.GetMergeButtonTitle(pr, isOnDefaultBranch: false, RepositoryOperationPolicy.ReferenceMessage));
    }

    [Fact]
    public void The_chip_of_an_ordinary_repository_still_offers_the_merge()
    {
        var pr = OpenPr();

        Assert.False(PullRequestChip.IsMergeBlocked(pr, null));
        Assert.Equal("Merge pull request #12", PullRequestChip.GetMergeButtonTitle(pr, isOnDefaultBranch: false, null));
        Assert.Equal("PR #12 - on the default branch", PullRequestChip.GetMergeButtonTitle(pr, isOnDefaultBranch: true, null));
    }

    [Fact]
    public void An_upstream_pull_request_is_link_only_and_never_shown_as_blocked()
    {
        Assert.False(PullRequestChip.IsMergeBlocked(OpenPr(inParent: true), RepositoryOperationPolicy.ReferenceMessage));
    }

    [Fact]
    public void The_merge_action_of_the_dialog_is_disabled_for_a_read_only_repository_that_GitHub_would_merge()
    {
        var details = new PullRequestMergeDetails { Number = 12, Mergeable = true, MergeableState = "clean", AllowedMergeMethods = [MergeMethod.Squash] };
        Assert.True(details.CanMergeNow);

        Assert.False(MergePullRequestModal.IsMergeActionDisabled(false, false, false, details, null));
        Assert.True(MergePullRequestModal.IsMergeActionDisabled(false, false, false, details, RepositoryOperationPolicy.ReferenceMessage));
        Assert.Equal(
            "Repository is read only. The pull request cannot be merged from GrayMoon.",
            MergePullRequestModal.GetMergeBlockedText(RepositoryOperationPolicy.ReferenceMessage));
    }

    [Fact]
    public void A_bulk_merge_row_of_a_read_only_repository_is_never_selected_and_shows_the_reason()
    {
        var row = new BulkMergePrRow
        {
            RepositoryId = 1,
            RepositoryName = "graymoon-shared",
            PrNumber = 12,
            IsSelected = true,
            MergeBlockedReason = RepositoryOperationPolicy.ReferenceMessage,
        };

        Assert.False(row.CanSelect);
        Assert.False(row.IsSelected);

        // What the snapshot load and Select all do to every row.
        row.IsSelected = true;
        row.Status = BulkMergeRowStatus.Ready;

        Assert.False(row.IsSelected);
        Assert.Equal("Repository is read only. Not merged.", BulkMergePullRequestsModal.GetRowStatusText(row));
    }

    [Fact]
    public void A_bulk_merge_row_of_an_ordinary_repository_is_selected_as_before()
    {
        var row = new BulkMergePrRow { RepositoryId = 1, RepositoryName = "graymoon-api", PrNumber = 12, IsSelected = true };
        row.Status = BulkMergeRowStatus.Ready;
        row.Mergeable = true;

        Assert.True(row.CanSelect);
        Assert.True(row.IsSelected);
        Assert.Equal("Ready to merge", BulkMergePullRequestsModal.GetRowStatusText(row));
    }
}
