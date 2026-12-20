using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using static GrayMoon.App.Tests.Policy.Characterization.PolicyHarness;

namespace GrayMoon.App.Tests;

/// <summary>
/// The dependency action card in the bottom-right corner (issues #9 and #10): a Feature card names its Feature and
/// context, a dismissal holds until the card's state changes, and a page change never adds a card.
/// </summary>
public sealed class WorkspaceActionCardTests
{
    private const int WorkspaceId = 7;
    private const int FeatureContextId = 12;

    [Fact]
    public void A_Feature_card_carries_the_Feature_name_and_context_and_a_Workspace_card_carries_neither()
    {
        var links = new[] { Dto(1, "a", unmatchedDeps: 1) };

        var feature = WorkspacePendingActionsService.ComputeNotification(WorkspaceId, "ws", links, null, FeatureContextId, "embedded-documents");
        var workspace = WorkspacePendingActionsService.ComputeNotification(WorkspaceId, "ws", links);

        Assert.NotNull(feature);
        Assert.Equal(FeatureContextId, feature.ContextId);
        Assert.Equal("embedded-documents", feature.FeatureName);
        Assert.Equal("ws", feature.WorkspaceName);
        Assert.NotNull(workspace);
        Assert.Null(workspace.ContextId);
        Assert.Null(workspace.FeatureName);
    }

    [Fact]
    public void A_dismissed_card_stays_hidden_while_its_state_is_the_same()
    {
        var service = NewService();
        Show(service, Compute(unmatchedDeps: 1, outgoing: 2));

        service.Dismiss(WorkspaceId);
        Show(service, Compute(unmatchedDeps: 1, outgoing: 2));
        Navigate(service, Compute(unmatchedDeps: 1, outgoing: 2));

        Assert.Empty(service.Notifications);
    }

    [Fact]
    public void A_dismissed_card_stays_hidden_when_only_the_number_of_commits_to_push_changes()
    {
        var service = NewService();
        Show(service, Compute(unmatchedDeps: 1, outgoing: 2));

        service.Dismiss(WorkspaceId);
        Show(service, Compute(unmatchedDeps: 1, outgoing: 3));

        Assert.Empty(service.Notifications);
    }

    [Fact]
    public void A_dismissed_card_comes_back_when_an_unmatched_count_changes()
    {
        var service = NewService();
        Show(service, Compute(unmatchedDeps: 1));

        service.Dismiss(WorkspaceId);
        Show(service, Compute(unmatchedDeps: 2));

        var card = Assert.Single(service.Notifications);
        Assert.Equal(2, card.Repos[0].UnmatchedDeps);
    }

    [Fact]
    public void A_dismissed_card_comes_back_after_the_notification_went_away_and_returned()
    {
        var service = NewService();
        Show(service, Compute(unmatchedDeps: 1));

        service.Dismiss(WorkspaceId);
        service.Apply(WorkspaceId, null, null, NotificationRefreshTrigger.StateChange);
        Show(service, Compute(unmatchedDeps: 1));

        Assert.Single(service.Notifications);
    }

    [Fact]
    public void A_navigation_refresh_never_adds_a_card_but_updates_one_that_is_shown()
    {
        var service = NewService();

        Navigate(service, Compute(unmatchedDeps: 1));
        Assert.Empty(service.Notifications);

        Show(service, Compute(unmatchedDeps: 1));
        Navigate(service, Compute(unmatchedDeps: 3));

        var card = Assert.Single(service.Notifications);
        Assert.Equal(3, card.Repos[0].UnmatchedDeps);
    }

    [Fact]
    public void The_first_load_of_a_circuit_adds_the_card()
    {
        var service = NewService();
        var card = Compute(unmatchedDeps: 1);

        service.Apply(WorkspaceId, card.ContextId, card, NotificationRefreshTrigger.Initial);

        Assert.Single(service.Notifications);
    }

    [Fact]
    public void A_navigation_to_another_context_removes_the_old_card_and_adds_none()
    {
        var service = NewService();
        Show(service, Compute(unmatchedDeps: 1));

        var featureCard = Compute(unmatchedDeps: 1, contextId: FeatureContextId, featureName: "f");
        service.Apply(WorkspaceId, FeatureContextId, featureCard, NotificationRefreshTrigger.Navigation);

        Assert.Empty(service.Notifications);
    }

    [Fact]
    public void A_dismissal_holds_only_for_its_own_context()
    {
        var service = NewService();
        var featureCard = Compute(unmatchedDeps: 1, contextId: FeatureContextId, featureName: "f");
        service.Apply(WorkspaceId, FeatureContextId, featureCard, NotificationRefreshTrigger.StateChange);

        service.Dismiss(WorkspaceId);
        Show(service, Compute(unmatchedDeps: 1));

        var card = Assert.Single(service.Notifications);
        Assert.Null(card.ContextId);
    }

    private static WorkspacePendingActionsService NewService() => new(null!, null!, null!);

    private static WorkspaceNotification Compute(int unmatchedDeps = 0, int outgoing = 0, int? contextId = null, string? featureName = null)
    {
        WorkspaceRepositoryLinkListItemDto[] links = [Dto(1, "a", unmatchedDeps: unmatchedDeps, outgoing: outgoing)];
        var notification = WorkspacePendingActionsService.ComputeNotification(WorkspaceId, "ws", links, null, contextId, featureName);
        Assert.NotNull(notification);
        return notification;
    }

    private static void Show(WorkspacePendingActionsService service, WorkspaceNotification notification) =>
        service.Apply(WorkspaceId, notification.ContextId, notification, NotificationRefreshTrigger.StateChange);

    private static void Navigate(WorkspacePendingActionsService service, WorkspaceNotification notification) =>
        service.Apply(WorkspaceId, notification.ContextId, notification, NotificationRefreshTrigger.Navigation);
}
