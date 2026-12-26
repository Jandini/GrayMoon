using GrayMoon.App.Services.BranchActivity;
using static GrayMoon.App.Services.BranchActivity.ChangesPageIntent;
using static GrayMoon.App.Services.BranchActivity.ChangesPageView;
using static GrayMoon.App.Services.BranchActivity.WorkingChangesState;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The table in the remarks of <see cref="ChangesPageMode"/>, row by row.</summary>
public sealed class ChangesPageModeTests
{
    private static ChangesPageMode Historical(ChangesPageIntent intent, WorkingChangesState before, WorkingChangesState now)
    {
        var mode = ChangesPageMode.For(intent, before).ReviewMoment();
        Assert.True(mode.IsHistorical);
        return mode.SetChanges(now);
    }

    [Theory]
    [InlineData(Auto, Unknown, Working)]
    [InlineData(Auto, Clean, Activity)]
    [InlineData(Auto, Changed, Working)]
    [InlineData(ExplicitWorking, Unknown, Working)]
    [InlineData(ExplicitWorking, Clean, Working)]
    [InlineData(ExplicitWorking, Changed, Working)]
    [InlineData(ExplicitActivity, Unknown, Activity)]
    [InlineData(ExplicitActivity, Clean, Activity)]
    [InlineData(ExplicitActivity, Changed, Activity)]
    [InlineData((ChangesPageIntent)7, Clean, Activity)]
    public void The_view_follows_from_the_intent_and_the_changes(ChangesPageIntent intent, WorkingChangesState changes, ChangesPageView view) =>
        Assert.Equal(view, ChangesPageMode.For(intent, changes).View);

    [Fact]
    public void An_intent_that_does_not_exist_is_automatic() => Assert.Equal(Auto, ChangesPageMode.For((ChangesPageIntent)7).Intent);

    /// <summary>A new edit is Clean to Changed, a commit of everything is Changed to Clean.</summary>
    [Theory]
    [InlineData(Auto, Clean, Changed, Working)]
    [InlineData(Auto, Changed, Clean, Activity)]
    [InlineData(Auto, Unknown, Clean, Activity)]
    [InlineData(Auto, Unknown, Changed, Working)]
    [InlineData(Auto, Clean, Unknown, Activity)]
    [InlineData(Auto, Changed, Unknown, Working)]
    [InlineData(ExplicitWorking, Changed, Clean, Working)]
    [InlineData(ExplicitActivity, Clean, Changed, Activity)]
    public void New_changes_move_only_the_automatic_view(ChangesPageIntent intent, WorkingChangesState before, WorkingChangesState now, ChangesPageView view)
    {
        var mode = ChangesPageMode.For(intent, before).SetChanges(now);

        Assert.Equal(view, mode.View);
        Assert.Equal(intent, mode.Intent);
    }

    [Theory]
    [InlineData(Auto, Unknown, ExplicitActivity)]
    [InlineData(Auto, Clean, ExplicitWorking)]
    [InlineData(Auto, Changed, ExplicitActivity)]
    [InlineData(ExplicitWorking, Unknown, ExplicitActivity)]
    [InlineData(ExplicitWorking, Clean, Auto)]
    [InlineData(ExplicitWorking, Changed, ExplicitActivity)]
    [InlineData(ExplicitActivity, Unknown, ExplicitWorking)]
    [InlineData(ExplicitActivity, Clean, ExplicitWorking)]
    [InlineData(ExplicitActivity, Changed, Auto)]
    public void The_toggle_shows_the_other_view_and_returns_to_automatic_when_that_is_the_same(ChangesPageIntent intent, WorkingChangesState changes, ChangesPageIntent next)
    {
        var before = ChangesPageMode.For(intent, changes);
        var after = before.Toggle();

        Assert.Equal(next, after.Intent);
        Assert.Equal(before.View == Working ? Activity : Working, after.View);
    }

    [Theory]
    [InlineData(Auto, Clean, true)]
    [InlineData(ExplicitActivity, Clean, true)]
    [InlineData(ExplicitActivity, Changed, true)]
    [InlineData(ExplicitActivity, Unknown, true)]
    [InlineData(Auto, Changed, false)]
    [InlineData(Auto, Unknown, false)]
    [InlineData(ExplicitWorking, Clean, false)]
    public void The_history_is_entered_only_from_activity(ChangesPageIntent intent, WorkingChangesState changes, bool enters) =>
        Assert.Equal(enters, ChangesPageMode.For(intent, changes).ReviewMoment().IsHistorical);

    [Fact]
    public void No_event_leaves_the_history()
    {
        foreach (var intent in new[] { Auto, ExplicitActivity })
        {
            var mode = ChangesPageMode.For(intent, Clean).ReviewMoment();
            foreach (var next in new[] { mode.SetChanges(Changed), mode.SetChanges(Clean), mode.SetChanges(Unknown), mode.RemoveContext(), mode.Toggle(), mode.ReviewMoment() })
                Assert.Equal((ChangesPageView.Historical, intent), (next.View, next.Intent));
        }
    }

    [Theory]
    [InlineData(Auto, Clean, Clean, Auto)]
    [InlineData(Auto, Clean, Changed, Auto)] // the map was used, so Auto does not close it
    [InlineData(ExplicitActivity, Clean, Clean, ExplicitActivity)]
    [InlineData(ExplicitActivity, Changed, Changed, ExplicitActivity)]
    public void Back_to_activity_shows_activity_whatever_happened(ChangesPageIntent intent, WorkingChangesState before, WorkingChangesState now, ChangesPageIntent next)
    {
        var mode = Historical(intent, before, now).BackToActivity();

        Assert.Equal((Activity, next), (mode.View, mode.Intent));
    }

    [Theory]
    [InlineData(Auto, Clean, Clean, ExplicitWorking)]
    [InlineData(Auto, Clean, Changed, Auto)]
    [InlineData(ExplicitActivity, Changed, Changed, Auto)]
    [InlineData(ExplicitActivity, Unknown, Unknown, ExplicitWorking)]
    public void Working_changes_shows_working(ChangesPageIntent intent, WorkingChangesState before, WorkingChangesState now, ChangesPageIntent next)
    {
        var mode = Historical(intent, before, now).ToWorkingChanges();

        Assert.Equal((Working, next), (mode.View, mode.Intent));
    }

    /// <summary>An agent works: it edits and commits again and again.</summary>
    [Fact]
    public void A_map_that_was_used_is_not_closed_by_new_changes()
    {
        var mode = ChangesPageMode.For(Auto, Clean).UseMap();

        foreach (var changes in new[] { Changed, Unknown, Clean, Changed, Changed, Clean, Changed })
        {
            mode = mode.SetChanges(changes);
            Assert.Equal((Activity, Auto), (mode.View, mode.Intent));
        }

        Assert.Equal(Changed, mode.Changes);
    }

    [Fact]
    public void Closing_a_used_map_shows_the_changes_and_auto_goes_on()
    {
        var closed = ChangesPageMode.For(Auto, Clean).UseMap().SetChanges(Changed).Toggle();

        Assert.Equal((Working, Auto), (closed.View, closed.Intent));
        // After the commit the map comes back by itself, and that one was not used.
        var again = closed.SetChanges(Clean);
        Assert.Equal(Activity, again.View);
        Assert.Equal(Working, again.SetChanges(Changed).View);
        // Without changes there is nothing Auto could show: the choice is explicit, as ever.
        Assert.Equal(ExplicitWorking, ChangesPageMode.For(Auto, Clean).UseMap().Toggle().Intent);
    }

    [Fact]
    public void A_review_and_the_way_back_are_use_of_the_map()
    {
        var back = Historical(Auto, Clean, Changed).BackToActivity();

        Assert.Equal((Activity, Auto), (back.View, back.Intent));
        Assert.Equal(Activity, back.SetChanges(Clean).SetChanges(Changed).View);
        // The other way out closes the map.
        var working = Historical(Auto, Clean, Changed).ToWorkingChanges();
        Assert.Equal(Working, working.SetChanges(Clean).SetChanges(Changed).View);
    }

    /// <summary>To open the map with the button is as deliberate as a click in it.</summary>
    [Fact]
    public void A_map_that_the_button_opened_is_used()
    {
        var opened = ChangesPageMode.For(ExplicitWorking, Clean).Toggle();

        Assert.Equal((Activity, Auto), (opened.View, opened.Intent));
        Assert.Equal((Activity, Auto), (opened.SetChanges(Changed).View, opened.SetChanges(Changed).Intent));
        Assert.Equal(Working, opened.SetChanges(Changed).Toggle().View);
    }

    [Fact]
    public void Use_is_of_one_context_and_only_of_a_map_that_is_shown()
    {
        var used = ChangesPageMode.For(Auto, Clean).UseMap();

        Assert.Equal(Working, used.SwitchContext(Auto, Clean).SetChanges(Changed).View);
        // The last word of a map that was closed a moment ago.
        var working = ChangesPageMode.For(Auto, Changed);
        Assert.Same(working, working.UseMap());
        Assert.Equal((ChangesPageView.Historical, Auto), (used.ReviewMoment().UseMap().View, used.Intent));
        // An explicit intent stays what it is.
        Assert.Equal(ExplicitActivity, ChangesPageMode.For(ExplicitActivity, Clean).UseMap().SetChanges(Changed).Intent);
        Assert.Equal(Working, ChangesPageMode.For(ExplicitActivity, Clean).UseMap().SetChanges(Changed).Toggle().View);
        Assert.True(used.RemoveContext().MustSwitchContext);
    }

    [Fact]
    public void The_exits_of_the_history_do_nothing_elsewhere()
    {
        var mode = ChangesPageMode.For(Auto, Changed);

        Assert.Same(mode, mode.BackToActivity());
        Assert.Same(mode, mode.ToWorkingChanges());
    }

    [Fact]
    public void Another_context_starts_with_its_own_intent_and_changes()
    {
        var mode = ChangesPageMode.For(ExplicitActivity, Changed).ReviewMoment().RemoveContext().SwitchContext();

        Assert.Equal((Working, Auto, Unknown, false), (mode.View, mode.Intent, mode.Changes, mode.IsContextRemoved));
        Assert.Equal(Activity, mode.SwitchContext(Auto, Clean).View);
    }

    [Fact]
    public void A_removed_context_is_left_at_once_or_after_the_history()
    {
        Assert.True(ChangesPageMode.For(ExplicitActivity).RemoveContext().MustSwitchContext);
        var reading = ChangesPageMode.For(ExplicitActivity).ReviewMoment().RemoveContext();
        Assert.False(reading.MustSwitchContext);
        Assert.True(reading.BackToActivity().MustSwitchContext);
        Assert.True(reading.ToWorkingChanges().MustSwitchContext);
    }

    [Fact]
    public void A_mutation_runs_only_when_it_was_started_in_working_changes()
    {
        var working = ChangesPageMode.For(ExplicitWorking, Changed);
        var activity = ChangesPageMode.For(ExplicitActivity, Changed);

        Assert.True(working.StartMutation().IsAllowed);
        Assert.False(activity.StartMutation().IsAllowed);
        Assert.False(activity.ReviewMoment().StartMutation().IsAllowed);
        Assert.False(working.RemoveContext().StartMutation().IsAllowed);
    }

    [Fact]
    public void A_question_is_answered_only_while_the_page_showed_nothing_else_since()
    {
        var asked = ChangesPageMode.For(Auto, Changed);
        var start = asked.StartMutation();

        Assert.True(asked.MayConfirm(start));
        Assert.True(asked.SetChanges(Changed).MayConfirm(start));
        // An agent commits while the dialog is open: the page shows Activity, and later Working again.
        Assert.False(asked.SetChanges(Clean).MayConfirm(start));
        Assert.False(asked.SetChanges(Clean).SetChanges(Changed).MayConfirm(start));
        Assert.False(asked.Toggle().Toggle().MayConfirm(start));
        Assert.False(asked.SwitchContext(Auto, Changed).MayConfirm(start));
        Assert.False(asked.RemoveContext().MayConfirm(start));
        // It still may run: the click was in Working Changes.
        Assert.True(start.IsAllowed);
        // Another page counts on its own and can be at the same number.
        Assert.False(ChangesPageMode.For(Auto, Changed).MayConfirm(start));
        var refused = ChangesPageMode.For(ExplicitActivity).StartMutation();
        Assert.False(ChangesPageMode.For(ExplicitActivity).MayConfirm(refused));
    }
}
