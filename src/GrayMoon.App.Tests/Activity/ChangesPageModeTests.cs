using GrayMoon.App.Services.BranchActivity;
using static GrayMoon.App.Services.BranchActivity.ChangesPageIntent;
using static GrayMoon.App.Services.BranchActivity.ChangesPageView;

namespace GrayMoon.App.Tests.Activity;

/// <summary>The table in the remarks of <see cref="ChangesPageMode"/>, row by row.</summary>
public sealed class ChangesPageModeTests
{
    /// <summary>What an earlier version stored for "the map, whatever changed" is what everybody has now.</summary>
    [Theory]
    [InlineData(Auto, ChangesPageView.Activity, Auto)]
    [InlineData(ExplicitWorking, Working, ExplicitWorking)]
    [InlineData(ExplicitActivity, ChangesPageView.Activity, Auto)]
    [InlineData((ChangesPageIntent)7, ChangesPageView.Activity, Auto)]
    public void The_map_is_shown_unless_the_person_chose_the_list(ChangesPageIntent stored, ChangesPageView view, ChangesPageIntent intent)
    {
        foreach (var mode in new[] { ChangesPageMode.For(stored), ChangesPageMode.For(ExplicitWorking).SwitchContext(stored) })
            Assert.Equal((view, intent), (mode.View, mode.Intent));
    }

    [Fact]
    public void The_toggle_shows_the_other_view_and_that_is_the_choice()
    {
        var list = ChangesPageMode.For().Toggle();
        Assert.Equal((Working, ExplicitWorking), (list.View, list.Intent));

        var map = list.Toggle();
        Assert.Equal((ChangesPageView.Activity, Auto), (map.View, map.Intent));
    }

    [Theory]
    [InlineData(Auto, true)]
    [InlineData(ExplicitWorking, false)]
    public void The_history_is_entered_only_from_activity(ChangesPageIntent intent, bool enters) =>
        Assert.Equal(enters, ChangesPageMode.For(intent).ReviewMoment().IsHistorical);

    [Fact]
    public void No_event_leaves_the_history()
    {
        var mode = ChangesPageMode.For().ReviewMoment();

        foreach (var next in new[] { mode.RemoveContext(), mode.Toggle(), mode.ReviewMoment() })
            Assert.Equal((ChangesPageView.Historical, Auto), (next.View, next.Intent));
    }

    [Fact]
    public void The_history_has_two_exits()
    {
        var reading = ChangesPageMode.For().ReviewMoment();

        Assert.Equal((ChangesPageView.Activity, Auto), (reading.BackToActivity().View, reading.BackToActivity().Intent));
        // The button of the header is the same choice as in Activity.
        Assert.Equal((Working, ExplicitWorking), (reading.ToWorkingChanges().View, reading.ToWorkingChanges().Intent));
    }

    [Fact]
    public void The_exits_of_the_history_do_nothing_elsewhere()
    {
        foreach (var mode in new[] { ChangesPageMode.For(), ChangesPageMode.For(ExplicitWorking) })
        {
            Assert.Same(mode, mode.BackToActivity());
            Assert.Same(mode, mode.ToWorkingChanges());
        }
    }

    [Fact]
    public void Another_context_starts_with_its_own_intent()
    {
        var mode = ChangesPageMode.For().ReviewMoment().RemoveContext().SwitchContext(ExplicitWorking);

        Assert.Equal((Working, ExplicitWorking, false), (mode.View, mode.Intent, mode.IsContextRemoved));
        Assert.Equal(ChangesPageView.Activity, mode.SwitchContext().View);
    }

    [Fact]
    public void A_removed_context_is_left_at_once_or_after_the_history()
    {
        Assert.True(ChangesPageMode.For().RemoveContext().MustSwitchContext);
        var reading = ChangesPageMode.For().ReviewMoment().RemoveContext();
        Assert.False(reading.MustSwitchContext);
        Assert.True(reading.BackToActivity().MustSwitchContext);
        Assert.True(reading.ToWorkingChanges().MustSwitchContext);
    }

    [Fact]
    public void A_mutation_runs_only_when_it_was_started_in_working_changes()
    {
        var working = ChangesPageMode.For(ExplicitWorking);
        var activity = ChangesPageMode.For();

        Assert.True(working.StartMutation().IsAllowed);
        Assert.False(activity.StartMutation().IsAllowed);
        Assert.False(activity.ReviewMoment().StartMutation().IsAllowed);
        Assert.False(working.RemoveContext().StartMutation().IsAllowed);
    }

    [Fact]
    public void A_question_is_answered_only_while_the_page_showed_nothing_else_since()
    {
        var asked = ChangesPageMode.For(ExplicitWorking);
        var start = asked.StartMutation();

        Assert.True(asked.MayConfirm(start));
        Assert.False(asked.Toggle().MayConfirm(start));
        Assert.False(asked.Toggle().Toggle().MayConfirm(start));
        Assert.False(asked.SwitchContext(ExplicitWorking).MayConfirm(start));
        Assert.False(asked.RemoveContext().MayConfirm(start));
        // It still may run: the click was in Working Changes.
        Assert.True(start.IsAllowed);
        // Another page counts on its own and can be at the same number.
        Assert.False(ChangesPageMode.For(ExplicitWorking).MayConfirm(start));
        var refused = ChangesPageMode.For().StartMutation();
        Assert.False(ChangesPageMode.For().MayConfirm(refused));
    }
}
