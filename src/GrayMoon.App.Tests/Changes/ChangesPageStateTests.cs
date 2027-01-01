using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;

namespace GrayMoon.App.Tests.Changes;

/// <summary>What the page shows, event by event, without the page.</summary>
public sealed class ChangesPageStateTests
{
    private static readonly ChangesStop Now = new(IsNow: true, IsArrived: true, IsPlaying: false, Moment: null);
    private static readonly ChangesStop CatchUp = new(IsNow: true, IsArrived: false, IsPlaying: true, Moment: null);
    private static readonly ChangesStop Replay = new(IsNow: false, IsArrived: false, IsPlaying: true, Moment: null);
    private static readonly ChangesStop AtCommit = new(IsNow: false, IsArrived: false, IsPlaying: false, new BranchActivityReview { RepositoryId = 7, Sha = "a" });
    private static readonly ViewerFile File = new(7, "src/a.cs", null, IsStagedSide: false, Sha: null);

    [Fact]
    public void A_page_opens_at_now_with_the_panel_and_the_map()
    {
        var page = ChangesPageState.New();

        Assert.True(page is { Stop: { IsNow: true, IsArrived: false }, IsPanelShown: true, IsFullPage: false, IsFileShown: false, File: null, IsContextRemoved: false });
    }

    /// <summary>S-6, S-7: from the map back to the last open file.</summary>
    [Fact]
    public void The_map_and_the_last_file_take_turns()
    {
        var page = ChangesPageState.New();
        Assert.False(page.ShowFile(true).IsFileShown); // there is none

        page = page.Open(File);
        Assert.Equal((true, File), (page.IsFileShown, page.File));
        page = page.ShowFile(false);
        Assert.Equal((false, File), (page.IsFileShown, page.File));
        Assert.True(page.ShowFile(true).IsFileShown);
    }

    /// <summary>P-2, P-3.</summary>
    [Fact]
    public void No_choice_changes_another_one_and_all_stay_at_another_stop()
    {
        var page = ChangesPageState.New().Open(File) with { IsPanelShown = false, IsFullPage = true };

        foreach (var next in new[] { page.GoTo(AtCommit), page.GoTo(Replay), page.GoTo(AtCommit).GoTo(Now), page.ShowFile(false), page.RemoveContext() })
            Assert.Equal((false, true), (next.IsPanelShown, next.IsFullPage));
        Assert.True(page.GoTo(AtCommit).IsFileShown);
        Assert.True((page with { IsFullPage = false }) is { IsPanelShown: false, IsFileShown: true });
    }

    /// <summary>F-9: nothing of the context before is shown.</summary>
    [Fact]
    public void Another_context_closes_the_file_and_is_at_now()
    {
        var page = (ChangesPageState.New().Open(File) with { IsPanelShown = false, IsFullPage = true }).GoTo(AtCommit).RemoveContext().SwitchContext();

        Assert.True(page is { IsFileShown: false, File: null, IsContextRemoved: false, IsPanelShown: false, IsFullPage: true });
        Assert.True(page.Stop is { IsNow: true, IsArrived: false, Moment: null });
    }

    /// <summary>G-1, N-4: toward Now counts as Now.</summary>
    [Fact]
    public void A_change_starts_only_at_now()
    {
        var page = ChangesPageState.New();

        Assert.All([page, page.GoTo(Now), page.GoTo(CatchUp), page.Open(File)], p => Assert.True(p.StartMutation().IsAllowed));
        Assert.All([page.GoTo(AtCommit), page.GoTo(Replay), page.RemoveContext()], p => Assert.False(p.StartMutation().IsAllowed));
    }

    /// <summary>G-5: a question is about the files that were shown when it was asked. What is on the right side, and a commit that arrives, change none of them.</summary>
    [Fact]
    public void An_answer_counts_only_while_the_page_stayed_at_now()
    {
        var asked = ChangesPageState.New().GoTo(Now);
        var start = asked.StartMutation();

        Assert.All([asked, asked.Open(File), asked.Open(File).ShowFile(false), asked.GoTo(CatchUp), asked.GoTo(CatchUp).GoTo(Now), asked with { IsFullPage = true }], p => Assert.True(p.MayConfirm(start)));
        Assert.All([asked.GoTo(AtCommit), asked.GoTo(AtCommit).GoTo(Now), asked.SwitchContext(), asked.RemoveContext()], p => Assert.False(p.MayConfirm(start)));
        // Another page counts on its own and can be at the same number.
        Assert.False(ChangesPageState.New().GoTo(Now).MayConfirm(start));
        Assert.False(asked.GoTo(AtCommit).MayConfirm(asked.GoTo(AtCommit).StartMutation()));
    }

    /// <summary>B-10: who reads a commit of a removed Feature is not taken away from it.</summary>
    [Fact]
    public void A_removed_context_is_left_at_now()
    {
        Assert.False(ChangesPageState.New().MustSwitchContext);
        Assert.True(ChangesPageState.New().RemoveContext().MustSwitchContext);
        var reading = ChangesPageState.New().GoTo(AtCommit).RemoveContext();
        Assert.False(reading.MustSwitchContext);
        Assert.True(reading.GoTo(Now).MustSwitchContext);
    }

    /// <summary>K-1: one step for each press. K-2: the panel is no step.</summary>
    [Fact]
    public void Escape_goes_from_the_file_to_the_map_and_then_ends_the_full_page()
    {
        var page = ChangesPageState.New().Open(File) with { IsPanelShown = false, IsFullPage = true };
        Assert.True(page.HasEscape);

        page = page.Escape();
        Assert.True(page is { IsFileShown: false, IsFullPage: true, HasEscape: true });
        page = page.Escape();
        Assert.True(page is { IsFileShown: false, IsFullPage: false, HasEscape: false, IsPanelShown: false });
        Assert.Same(page, page.Escape());
    }

    [Fact]
    public void What_changes_nothing_is_the_same_object()
    {
        var page = ChangesPageState.New().GoTo(AtCommit).Open(File);

        Assert.Same(page, page.GoTo(AtCommit with { }));
        Assert.Same(page, page.Open(File with { }));
        Assert.Same(page, page.ShowFile(true));
    }
}
