using System.Text.RegularExpressions;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The viewer of the open file: one test for each row of the table "Viewer and timeline" of the single view, over the real script viewers.</summary>
public sealed class ChangesViewerTests
{
    // ---- the stop changes

    /// <summary>F-1.</summary>
    [Fact]
    public async Task A_step_to_a_commit_that_changed_the_file_shows_its_diff_and_keeps_the_place()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1"), "a.cs");
        Assert.Equal(("before", "1", false), page.LastDiff);

        await page.GoToAsync(new Stop("two").Has("a.cs", "2"));

        Assert.Equal(("before", "2", true), page.LastDiff);
        Assert.Contains("(two)", await page.HtmlAsync());
        Assert.Equal(2, page.Js.Named("setDiff").Count);
    }

    /// <summary>F-2.</summary>
    [Fact]
    public async Task At_a_stop_that_did_not_change_the_file_it_says_so()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1"), "a.cs");

        await page.GoToAsync(new Stop("two").Has("a.cs", "1", label: "not changed here", before: "1"));

        Assert.Equal(("1", "1", true), page.LastDiff);
        Assert.Contains("Not changed here", await page.HtmlAsync());
        Assert.Equal("not changed here", page.Shown[^1].Label);
    }

    /// <summary>F-3.</summary>
    [Fact]
    public async Task At_a_stop_without_the_file_the_last_text_stays_and_says_from_when_it_is()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1"), "a.cs");

        await page.GoToAsync(new Stop("two"));
        await page.GoToAsync(new Stop("three"));

        Assert.Contains("Not in this commit - shown as at one", await page.HtmlAsync());
        Assert.Single(page.Js.Named("setDiff"));
        Assert.Single(page.Shown);

        await page.GoToAsync(new Stop("four").Has("a.cs", "4"));
        Assert.DoesNotContain("shown as at", await page.HtmlAsync());
        Assert.Equal(("before", "4", true), page.LastDiff);
    }

    /// <summary>F-3 as the page has it since another stop leads back to the map: the button "File" opens the last file again, as the new stop has it. Another file has no text to keep.</summary>
    [Fact]
    public async Task The_last_file_opened_again_at_a_stop_without_it_keeps_its_text_and_another_file_does_not()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1"), "a.cs");

        await page.SetAsync(p => (p.Source, p.File) = (new Stop("two"), Stop.File("a.cs") with { Sha = "2" }));
        Assert.Contains("Not in this commit - shown as at one", await page.HtmlAsync());
        Assert.Single(page.Js.Named("setDiff"));
        Assert.DoesNotContain("clear", page.Js.Calls.Select(c => c.Name));

        await page.SetAsync(p => (p.Source, p.File) = (new Stop("three").Has("a.cs", "3"), Stop.File("a.cs") with { Sha = "3" }));
        Assert.DoesNotContain("shown as at", await page.HtmlAsync());
        Assert.Equal("3", page.LastDiff.After);

        await page.ClickAsync("b.cs");
        Assert.Contains("Not in this commit", await page.HtmlAsync());
        Assert.DoesNotContain("shown as at", await page.HtmlAsync());
    }

    /// <summary>With a newer history the page has another object for the commit at which it still is.</summary>
    [Theory]
    [InlineData(null, "Not in this commit - shown as at one")]
    [InlineData("web commit", "Not in this commit - shown as at web commit")]
    public async Task Another_object_for_the_same_stop_changes_nothing_of_what_is_said(string? stopName, string said)
    {
        await using var page = await Page.OpenAsync(new Stop("one", isFixed: true).Has("a.cs", "1", stopName: stopName), "a.cs");
        await page.GoToAsync(new Stop("two", isFixed: true));
        Assert.Contains(said, await page.HtmlAsync());

        await page.GoToAsync(new Stop("two", isFixed: true));
        Assert.Contains(said, await page.HtmlAsync());

        await page.GoToAsync(new Stop("two", isFixed: true).Fails("a.cs", "no"));
        Assert.Contains(said["Not in this commit - s".Length..], await page.HtmlAsync());
    }

    /// <summary>F-4: no read and no blink on the way, and one read at the stop where it rests.</summary>
    [Fact]
    public async Task While_the_playback_runs_nothing_is_read_and_it_is_once_at_the_end()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1"), "a.cs");
        var html = await page.HtmlAsync();
        var (stops, calls) = (Enumerable.Range(2, 5).Select(i => new Stop($"stop {i}").Has("a.cs", $"{i}")).ToList(), page.Js.Calls.Count);

        foreach (var stop in stops)
            await page.SetAsync(p => (p.Source, p.IsSettled, p.Revision) = (stop, false, p.Revision + 1));
        Assert.All(stops, s => Assert.Empty(s.Opened));
        Assert.Equal((html, calls), (await page.HtmlAsync(), page.Js.Calls.Count));

        await page.SetAsync(p => p.IsSettled = true);
        Assert.Equal([0, 0, 0, 0, 1], stops.Select(s => s.Opened.Count));
        Assert.Equal(("before", "6", true), page.LastDiff);
        Assert.Equal(2, page.Js.Named("setDiff").Count);
    }

    /// <summary>The text stays while the map goes on. A step alone is not settled for a moment too, and says nothing.</summary>
    [Fact]
    public async Task While_the_timeline_plays_the_line_says_from_which_stop_the_text_is()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1", label: "not changed here"), "a.cs");
        await page.SetAsync(p => p.IsSettled = false);
        Assert.Contains(">Not changed here</span>", await page.HtmlAsync());

        await page.SetAsync(p => p.IsPlaying = true);
        Assert.Contains(">Shown as at one while playing</span>", await page.HtmlAsync());

        await page.SetAsync(p => (p.Source, p.IsSettled, p.IsPlaying) = (new Stop("two").Has("a.cs", "2"), true, false));
        Assert.DoesNotContain("Shown as at", await page.HtmlAsync());
        Assert.Equal(("before", "2", true), page.LastDiff);
    }

    [Fact]
    public async Task The_note_of_a_text_from_another_stop_names_what_its_document_says()
    {
        await using var page = await Page.OpenAsync(new Stop("api commit").Has("w.cs", "1", stopName: "web commit"), "w.cs");
        await page.SetAsync(p => p.IsPlaying = true);
        Assert.Contains(">Shown as at web commit while playing</span>", await page.HtmlAsync());

        await page.SetAsync(p => (p.Source, p.IsPlaying) = (new Stop("two"), false));

        Assert.Contains(">Not in this commit - shown as at web commit</span>", await page.HtmlAsync());
    }

    [Fact]
    public async Task What_became_of_the_changes_stays_said_while_the_timeline_plays()
    {
        var now = new Stop("Now").Has("a.cs", "1", readAt: "head");
        await using var page = await Page.OpenAsync(now, "a.cs");
        now.News = new("This file was committed", ViewerNewsKind.Committed, "sha");
        await page.SetAsync(p => p.Revision++);

        await page.SetAsync(p => (p.IsSettled, p.IsPlaying) = (false, true));

        Assert.Contains(">This file was committed. Shown as at Now while playing</span>", await page.HtmlAsync());
    }

    /// <summary>After a reload the text is one without changes already, which would be said for a moment.</summary>
    [Fact]
    public async Task Until_it_is_known_whether_a_commit_took_the_changes_it_is_said_that_they_are_gone()
    {
        var now = new Stop("Now") { News = new("Gone", ViewerNewsKind.NoChanges, IsKnown: false) }.Has("a.cs", "1", label: "not changed here");
        await using var page = await Page.OpenAsync(now, "a.cs", readAt: "old head");
        Assert.DoesNotContain("ot changed here", await page.HtmlAsync());
        Assert.Contains(">Gone</span>", await page.HtmlAsync());

        now.News = new("This file was committed", ViewerNewsKind.Committed, "sha");
        await page.SetAsync(p => p.Revision++);

        Assert.Contains(">This file was committed</span>", await page.HtmlAsync());
        Assert.Equal(["old head", "old head"], now.Asked);

        // The history of the next commit is not read yet, and that takes nothing back.
        now.News = new("Gone", ViewerNewsKind.NoChanges, IsKnown: false);
        await page.SetAsync(p => p.Revision++);
        Assert.Contains(">This file was committed</span>", await page.HtmlAsync());
        Assert.Single(now.Opened);
    }

    /// <summary>A replay ends where it began: nothing is given to the editor again.</summary>
    [Fact]
    public async Task The_same_text_at_another_stop_is_not_set_again()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1").Has("a.md", "1"), "a.cs");
        await page.GoToAsync(new Stop("two").Has("a.cs", "1").Has("a.md", "1"));
        Assert.Single(page.Js.Named("setDiff"));
        Assert.Contains("(two)", await page.HtmlAsync());

        await page.ClickAsync("a.md");
        await page.GoToAsync(new Stop("three").Has("a.cs", "1").Has("a.md", "1"));
        Assert.Single(page.Js.Named("setHtml"));
        Assert.Empty(page.Js.Named("updateHtml"));
    }

    [Fact]
    public async Task A_file_that_is_clicked_while_the_playback_runs_is_read_at_once()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1").Has("b.cs", "b"), "a.cs");
        await page.SetAsync(p => p.IsSettled = false);

        await page.ClickAsync("b.cs");

        Assert.Equal(("before", "b", false), page.LastDiff);
    }

    // ---- at Now

    /// <summary>F-5.</summary>
    [Fact]
    public async Task A_file_that_is_saved_again_is_renewed_and_waits_for_a_selection()
    {
        var now = new Stop("Now").Has("a.cs", "1", readAt: "head");
        await using var page = await Page.OpenAsync(now, "a.cs");
        page.Js.RefusesUpdates = true;

        now.Has("a.cs", "2", readAt: "head");
        await page.RenewAsync();
        now.Has("a.cs", "3", readAt: "head");
        await page.RenewAsync();
        Assert.Equal(["2", "3"], page.Js.Named("updateDiff").Select(a => a[2]));
        Assert.Single(page.Js.Named("setDiff"));

        page.Js.RefusesUpdates = false;
        await page.ResumeAsync<GitDiffViewer>();
        Assert.Equal(["2", "3", "3"], page.Js.Named("updateDiff").Select(a => a[2]));

        // It is there now, so nothing is left to do.
        await page.ResumeAsync<GitDiffViewer>();
        await page.RenewAsync();
        Assert.Equal(3, page.Js.Named("updateDiff").Count);
        Assert.Equal(4, now.Opened.Count);
    }

    [Fact]
    public async Task A_document_that_is_saved_again_is_renewed_in_the_same_way()
    {
        var now = new Stop("Now").Has("a.md", "1", readAt: "head");
        await using var page = await Page.OpenAsync(now, "a.md");
        page.Js.RefusesUpdates = true;

        now.Has("a.md", "2", readAt: "head");
        await page.RenewAsync();
        page.Js.RefusesUpdates = false;
        await page.ResumeAsync<MarkdownDiffViewer>();

        // html, name, isolated, other version
        Assert.All(page.Js.Named("updateHtml"), a => Assert.Equal(["Changes of 2", "7/a.md", false, false], a[1..]));
        Assert.Equal(2, page.Js.Named("updateHtml").Count);
        Assert.Single(page.Js.Named("setHtml"));
    }

    [Fact]
    public async Task A_step_does_not_wait_for_a_selection()
    {
        await using var page = await Page.OpenAsync(new Stop("Now").Has("a.cs", "1", readAt: "head").Has("a.md", "1"), "a.cs");
        page.Js.RefusesUpdates = true;

        await page.GoToAsync(new Stop("two", isIsolated: true).Has("a.cs", "2").Has("a.md", "2"));
        Assert.Equal(("before", "2", true), page.LastDiff);

        await page.ClickAsync("a.md");
        await page.GoToAsync(new Stop("three", isIsolated: true).Has("a.md", "3"));
        Assert.Equal(["Changes of 3", null, "7/a.md", false, true], page.Js.Named("setHtml")[^1][1..]);
    }

    /// <summary>F-6 and F-7: the text stays as it is, and the line says what became of it.</summary>
    [Theory]
    [InlineData(ViewerNewsKind.Committed, "Show the commit")]
    [InlineData(ViewerNewsKind.NoChanges, "Close")]
    public async Task When_the_changes_are_gone_the_text_stays_and_says_what_became_of_it(ViewerNewsKind kind, string button)
    {
        var now = new Stop("Now").Has("a.cs", "1", readAt: "head");
        await using var page = await Page.OpenAsync(now, "a.cs");
        var news = new ViewerNews("What became of it", kind, "sha", "b.cs");

        now.News = news;
        await page.RenewAsync();

        Assert.Single(now.Opened);
        Assert.Equal(["head"], now.Asked);
        Assert.Contains("What became of it", await page.HtmlAsync());
        await page.PressAsync(button);
        Assert.Equal(kind == ViewerNewsKind.Committed ? [news] : [], page.Commits);
        Assert.Equal(kind == ViewerNewsKind.NoChanges ? 1 : 0, page.Closed);

        // It is asked about the text that is on screen, also later, and the file can have changes again.
        now.News = null;
        now.Has("a.cs", "again", readAt: "newer head");
        await page.RenewAsync();
        // Once more for the text, which is of another commit than the question was.
        Assert.Equal(["head", "head", "head"], now.Asked);
        Assert.DoesNotContain("What became of it", await page.HtmlAsync());
        await page.RenewAsync();
        Assert.Equal("newer head", now.Asked[^1]);
    }

    /// <summary>The way to the new changes of a file that was committed is a click on its row. A page that only renders again is no click.</summary>
    [Fact]
    public async Task A_click_on_the_open_file_reads_it_again_only_when_there_is_news()
    {
        var now = new Stop("Now").Has("a.cs", "1", readAt: "head");
        await using var page = await Page.OpenAsync(now, "a.cs");
        await page.ClickAsync("a.cs");
        Assert.Single(now.Opened);

        now.News = new("This file was committed, and it has new changes", ViewerNewsKind.Committed, "sha", "a.cs");
        now.Has("a.cs", "2", readAt: "new head");
        await page.RenewAsync();
        await page.SetAsync(_ => { });
        Assert.Single(now.Opened);

        await page.ClickAsync("a.cs");
        Assert.Equal(("before", "2", true), page.LastDiff);
        Assert.DoesNotContain("was committed", await page.HtmlAsync());
    }

    /// <summary>F-8.</summary>
    [Fact]
    public async Task A_file_that_was_renamed_is_followed_and_keeps_its_place()
    {
        var now = new Stop("Now").Has("old.cs", "1", readAt: "head");
        await using var page = await Page.OpenAsync(now, "old.cs");

        now.Has("old.cs", "1 and more", readAt: "head", newPath: "new.cs");
        await page.RenewAsync();

        Assert.Equal("1 and more", Assert.Single(page.Js.Named("updateDiff"))[2]);
        Assert.Contains("new.cs", await page.HtmlAsync());
        Assert.Equal("new.cs", page.Values.File!.Path);
    }

    /// <summary>F-12: the labels above the text are those of the side, so the text goes with them at once.</summary>
    [Fact]
    public async Task The_other_side_of_a_file_comes_at_once_and_keeps_the_place()
    {
        var now = new Stop("Now").Has("a.cs", "1", readAt: "head");
        await using var page = await Page.OpenAsync(now, "a.cs");
        page.Js.RefusesUpdates = true;

        now.Has("a.cs", "2", readAt: "head", isStaged: true);
        await page.RenewAsync();

        Assert.Equal(("before", "2", true), page.LastDiff);
        Assert.True(page.Values.File!.IsStagedSide);
    }

    [Fact]
    public async Task After_a_reload_it_is_still_said_what_became_of_the_text_from_before()
    {
        var now = new Stop("Now") { News = new("This file was committed", ViewerNewsKind.Committed, "sha", "a.cs") }.Has("a.cs", "1", label: "not changed here");
        await using var page = await Page.OpenAsync(now, "a.cs", readAt: "old head");

        Assert.Equal(["old head"], now.Asked);
        Assert.Equal("1", page.LastDiff.After);
        Assert.Contains("This file was committed", await page.HtmlAsync());

        // Only the first file is the one from before.
        await page.RenewAsync();
        Assert.Equal(["old head", "old head"], now.Asked);
        now.Has("b.cs", "b");
        await page.ClickAsync("b.cs");
        Assert.Equal(2, now.Asked.Count);
    }

    [Fact]
    public async Task What_was_known_from_before_a_reload_is_not_said_of_another_file()
    {
        var now = new Stop("Now").Has("a.cs", "1").Has("b.cs", "b");
        now.Hold("a.cs");
        await using var page = await Page.OpenAsync(now, null, readAt: "old head"); // the first render would wait for the file
        await page.ClickAsync("a.cs");
        now.News = new("This file was committed", ViewerNewsKind.Committed, "sha", "a.cs");

        await page.ClickAsync("b.cs");

        Assert.Equal(["old head"], now.Asked);
        Assert.Equal("b", page.LastDiff.After);
        Assert.DoesNotContain("was committed", await page.HtmlAsync());
    }

    /// <summary>With many saves a read would never end, if each of them began it again.</summary>
    [Fact]
    public async Task What_is_saved_while_the_file_is_read_is_read_after_that()
    {
        var now = new Stop("Now").Has("a.cs", "1");
        await using var page = await Page.OpenAsync(now, "a.cs");
        now.Has("a.cs", "2");
        now.Hold("a.cs");
        await page.RenewAsync();
        await page.RenewAsync();
        await page.RenewAsync();
        Assert.Equal(2, now.Opened.Count);

        now.Has("a.cs", "3");
        now.Release("a.cs");
        await page.UntilAsync(() => now.Opened.Count == 3);
        await page.UntilAsync(() => page.Js.Named("updateDiff").Count > 0 && (string?)page.Js.Named("updateDiff")[^1][2] == "3");
        Assert.Equal(3, now.Opened.Count);
    }

    /// <summary>At Now, where the text is from another commit: it goes on saying from which.</summary>
    [Fact]
    public async Task A_text_from_another_stop_says_so_also_after_news_of_Now()
    {
        await using var page = await Page.OpenAsync(new Stop("one", isFixed: true).Has("a.cs", "1"), "a.cs");
        var now = new Stop("Now");
        await page.GoToAsync(now);
        await page.RenewAsync();
        Assert.Equal(2, now.Opened.Count);
        Assert.Contains("Not in this commit - shown as at one", await page.HtmlAsync());

        // And a text of Now that is gone was of Now.
        now.Has("a.cs", "now", readAt: null);
        await page.RenewAsync();
        now.Files.Clear();
        await page.RenewAsync();
        Assert.Contains("Not in this commit any more", await page.HtmlAsync());
    }

    [Fact]
    public async Task A_commit_is_not_read_again_by_itself_not_even_after_a_failure()
    {
        var one = new Stop("one", isFixed: true).Has("a.cs", "1").Fails("b.cs", "no");
        await using var page = await Page.OpenAsync(one, "a.cs");
        await page.RenewAsync();
        await page.ClickAsync("gone.cs");
        await page.RenewAsync();
        Assert.Equal(2, one.Opened.Count);

        await page.ClickAsync("b.cs");
        await page.RenewAsync();
        await page.RenewAsync();
        Assert.Equal(3, one.Opened.Count);
        Assert.Contains("Retry", await page.HtmlAsync());

        // "Try again" in the list had an answer, first for another repository. The viewer does not ask for the list again.
        one.Has("b.cs", "b");
        await page.AnswerAsync(one, 8);
        Assert.Equal(3, one.Opened.Count);
        await page.AnswerAsync(one, 7);
        await page.AnswerAsync(one, 7);
        Assert.Equal([false, false, false, false], one.Retries);
        Assert.Equal("b", page.LastDiff.After);

        await page.GoToAsync(new Stop("two", isFixed: true).Has("b.cs", "b"));
        Assert.False(one.IsHeard);
    }

    /// <summary>"This commit" and "Branch to here" are two answers about one commit, which has one name.</summary>
    [Theory]
    [InlineData("This commit", "Not in this commit - shown as in Branch to here")]
    [InlineData("Branch to here", "Not in this commit any more")]
    public async Task A_text_from_the_other_comparison_says_from_which(string comparison, string said)
    {
        await using var page = await Page.OpenAsync(new Stop("one", isFixed: true) { Comparison = "Branch to here" }.Has("a.cs", "1"), "a.cs");
        await page.GoToAsync(new Stop("one", isFixed: true) { Comparison = comparison });
        Assert.Contains(said, await page.HtmlAsync());

        if (comparison == "This commit")
        {
            await page.GoToAsync(new Stop("one", isFixed: true) { Comparison = comparison }.Fails("a.cs", "no"));
            Assert.Contains("Shown as in Branch to here", await page.HtmlAsync());
        }
    }

    // ---- reads that take long, and reads that fail

    /// <summary>A page that asks again by itself does not take the message and its button away meanwhile.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_was_said_about_a_file_stays_until_the_next_answer(bool isFailure)
    {
        var now = isFailure ? new Stop("Now").Fails("a.cs", "Git said no") : new Stop("Now");
        await using var page = await Page.OpenAsync(now, "a.cs");
        var html = await page.HtmlAsync();
        Assert.Contains(isFailure ? "Retry" : "Not in this commit.", html);

        now.Hold("a.cs");
        await page.RenewAsync();
        Assert.Equal((2, html), (now.Opened.Count, await page.HtmlAsync()));

        var two = new Stop("two", isFixed: true).Has("a.cs", "2");
        two.Hold("a.cs");
        await page.GoToAsync(two);
        Assert.Equal((1, html), (two.Opened.Count, await page.HtmlAsync()));
        two.Release("a.cs");
        await page.UntilAsync(() => page.Js.Named("setDiff").Count == 1);
        Assert.DoesNotContain(isFailure ? "Retry" : "Not in this commit.", await page.HtmlAsync());
    }

    /// <summary>The page ends the files of a commit when it leaves it, also while one of them is read.</summary>
    [Fact]
    public async Task A_moment_that_the_page_left_is_no_failure()
    {
        var one = new Stop("one", isFixed: true).Has("a.cs", "1");
        await using var page = await Page.OpenAsync(one, "a.cs");
        one.Files["b.cs"] = () => throw new MomentEndedException();
        await page.SetAsync(p => p.IsSettled = false);
        await page.ClickAsync("b.cs");
        Assert.DoesNotContain("Retry", await page.HtmlAsync());
        Assert.Contains("aria-busy=\"false\"", await page.HtmlAsync()); // nothing is read

        await page.SetAsync(p => (p.Source, p.IsSettled) = (new Stop("two", isFixed: true).Has("b.cs", "b"), true));
        Assert.Equal("b", page.LastDiff.After);
    }

    /// <summary>F-10.</summary>
    [Fact]
    public async Task The_old_text_stays_as_it_is_until_the_new_one_is_complete()
    {
        var one = new Stop("one").Has("a.cs", "1").Has("b.md", "b");
        await using var page = await Page.OpenAsync(one, "a.cs");
        var html = await page.HtmlAsync();

        one.Hold("b.md");
        one.Hold("render b.md");
        await page.ClickAsync("b.md");
        Assert.Equal(html.Replace("aria-busy=\"false\"", "aria-busy=\"true\""), await page.HtmlAsync());
        one.Release("b.md");
        await page.UntilAsync(() => one.Rendered.Count == 1);
        Assert.Equal(html.Replace("aria-busy=\"false\"", "aria-busy=\"true\""), await page.HtmlAsync());

        one.Release("render b.md");
        await page.UntilAsync(() => page.Js.Named("setHtml").Count == 1);
        Assert.Contains("b.md", await page.HtmlAsync());
    }

    /// <summary>F-13, and the answers come in any order.</summary>
    [Fact]
    public async Task Of_several_clicks_the_last_one_counts()
    {
        var one = new Stop("one").Has("a.cs", "a").Has("b.cs", "b").Has("c.cs", "c");
        await using var page = await Page.OpenAsync(one, "a.cs");
        one.Hold("b.cs");
        await page.ClickAsync("b.cs");
        await page.ClickAsync("c.cs");
        one.Release("b.cs");
        await page.SettleAsync();

        Assert.Equal(["a", "c"], page.Js.Named("setDiff").Select(a => a[2]));
        Assert.Equal(["a.cs", "c.cs"], page.Shown.Select(d => d.File.Path));

        // Also the way back to the file that is on screen while another one is read.
        one.Hold("b.cs");
        await page.ClickAsync("b.cs");
        await page.SetAsync(p => p.File = page.Shown[^1].File);
        one.Release("b.cs");
        await page.SettleAsync();
        Assert.Equal("c.cs", page.Shown[^1].File.Path);
        Assert.Equal("c", page.LastDiff.After);
    }

    [Fact]
    public async Task A_read_that_ends_after_the_stop_changed_shows_nothing()
    {
        var one = new Stop("one").Has("a.cs", "a").Has("b.cs", "b of one");
        await using var page = await Page.OpenAsync(one, "a.cs");
        one.Hold("b.cs");
        await page.ClickAsync("b.cs");

        // The file that was clicked is the one that the next stop is asked for.
        await page.GoToAsync(new Stop("two").Has("a.cs", "a of two").Has("b.cs", "b of two"));
        one.Release("b.cs");
        await page.SettleAsync();

        Assert.Equal(["a", "b of two"], page.Js.Named("setDiff").Select(a => a[2]));
        Assert.False(page.LastDiff.KeepsPlace);
    }

    /// <summary>F-9.</summary>
    [Theory]
    [InlineData("a.cs")]
    [InlineData("a.md")]
    public async Task In_another_Feature_it_is_empty_at_once_and_stays_so(string path)
    {
        var one = new Stop("Now").Has(path, "secret");
        await using var page = await Page.OpenAsync(one, path);
        one.Hold(path);
        await page.RenewAsync();

        await page.SetAsync(p => (p.Source, p.File) = (new Stop("Now").Has(path, "other"), null));
        one.Release(path);
        await page.SettleAsync();

        var html = await page.HtmlAsync();
        Assert.Contains("Select a file to view its diff", html);
        Assert.DoesNotContain(path, html);
        Assert.Equal(1, page.Js.Named("clear").Count);
        Assert.Single(page.Shown);
        // The next file begins without a place.
        await page.ClickAsync(path);
        Assert.Equal(2, page.Js.Named(path == "a.cs" ? "setDiff" : "setHtml").Count);
    }

    /// <summary>F-11.</summary>
    [Fact]
    public async Task A_file_that_cannot_be_read_says_so_with_Retry_and_nowhere_else()
    {
        var one = new Stop("one").Has("a.cs", "a").Fails("b.cs", "Git said no");
        await using var page = await Page.OpenAsync(one, "a.cs");

        await page.ClickAsync("b.cs");
        var html = await page.HtmlAsync();
        Assert.Contains("Git said no", html);
        Assert.Contains("git-diff-viewer-container\" style=\"display:none\"", html);
        Assert.Empty(page.Toasts.Messages);

        one.Has("b.cs", "b");
        await page.PressAsync("Retry");
        Assert.Equal([false, false, true], one.Retries);
        Assert.Equal("b", page.LastDiff.After);
        Assert.DoesNotContain("Git said no", await page.HtmlAsync());
    }

    [Fact]
    public async Task At_a_stop_that_cannot_be_read_the_last_text_stays_and_says_from_when_it_is()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1"), "a.cs");

        await page.GoToAsync(new Stop("two").Throws("a.cs"));
        var html = await page.HtmlAsync();
        Assert.Contains("The file could not be read.", html);
        Assert.Contains("Shown as at one", html);
        Assert.Empty(page.Toasts.Messages);

        await page.GoToAsync(new Stop("three").Has("a.cs", "3"));
        Assert.Equal(("before", "3", true), page.LastDiff);
        Assert.DoesNotContain("could not", await page.HtmlAsync());
    }

    [Fact]
    public async Task Without_the_Worker_the_file_is_read_when_it_is_back()
    {
        var one = new Stop("one").Without("a.cs");
        await using var page = await Page.OpenAsync(one, "a.cs", isWorkerThere: false);
        Assert.Contains("The file was not read yet.", await page.HtmlAsync());
        Assert.DoesNotContain("Retry", await page.HtmlAsync());

        one.Has("a.cs", "1");
        await page.BringWorkerBackAsync();
        await page.UntilAsync(() => page.Js.Named("setDiff").Count == 1);
        Assert.DoesNotContain("not read yet", await page.HtmlAsync());
    }

    /// <summary>The Worker card says that it is gone. What the person reads stays without a word.</summary>
    [Fact]
    public async Task A_newer_text_that_the_Worker_cannot_give_leaves_the_old_one()
    {
        var now = new Stop("Now").Has("a.cs", "1");
        await using var page = await Page.OpenAsync(now, "a.cs");
        var html = await page.HtmlAsync();

        now.Without("a.cs");
        await page.RenewAsync();
        Assert.Equal(html, await page.HtmlAsync());

        now.Has("a.cs", "2");
        await page.RenewAsync();
        Assert.Single(page.Js.Named("updateDiff"));
    }

    [Fact]
    public async Task A_file_that_is_opened_where_it_is_not_says_so()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "a"), "a.cs");
        await page.ClickAsync("no.cs");

        var html = await page.HtmlAsync();
        Assert.Contains("Not in this commit.", html);
        Assert.DoesNotContain("Retry", html);

        await page.GoToAsync(new Stop("two").Has("no.cs", "here"));
        Assert.Equal(("before", "here", false), page.LastDiff);
    }

    // ---- next and previous change

    /// <summary>K-7.</summary>
    [Theory]
    [InlineData(+1)]
    [InlineData(-1)]
    public async Task After_the_last_change_the_next_file_is_entered_at_that_end(int way)
    {
        var one = new Stop("one").Has("a.cs", "a").Has("b.cs", "b");
        await using var page = await Page.OpenAsync(one, "a.cs");
        page.Js.HasMoreChanges = true;
        Assert.True(await page.StepAsync(way));
        Assert.Empty(page.Passed);

        page.Js.HasMoreChanges = false;
        page.OnPassed = p => p.File = Stop.File("b.cs");
        Assert.False(await page.StepAsync(way));

        Assert.Equal([way], page.Passed);
        Assert.Equal(("b", way < 0), ((string)page.Js.Named("setDiff")[^1][2]!, (bool)page.Js.Named("setDiff")[^1][4]!));
    }

    /// <summary>The page reads the list to find the next file. Another press meanwhile would begin from the same file, and the one after it would never be seen.</summary>
    [Fact]
    public async Task A_second_press_while_the_page_looks_for_the_next_file_does_not_skip_one()
    {
        var one = new Stop("one").Has("a.cs", "a").Has("b.cs", "b");
        await using var page = await Page.OpenAsync(one, "a.cs");
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Looking = found.Task;
        page.OnPassed = p => p.File = Stop.File("b.cs");

        var first = page.BeginStepAsync(+1);
        Assert.True(await page.BeginStepAsync(+1).WaitAsync(TimeSpan.FromSeconds(20)));
        found.SetResult();
        Assert.False(await first);
        await page.SettleAsync();

        Assert.Equal([+1], page.Passed);
        Assert.Equal("b", page.LastDiff.After);
        page.Looking = Task.CompletedTask;
        Assert.False(await page.StepAsync(+1));
    }

    /// <summary>To the next stop, where the same file can be the first one.</summary>
    [Fact]
    public async Task The_walk_goes_on_at_the_next_stop()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "1"), "a.cs");
        page.OnPassed = p => p.IsSettled = false;
        await page.StepAsync(-1);

        await page.SetAsync(p => (p.Source, p.IsSettled) = (new Stop("zero").Has("a.cs", "0"), true));

        var last = page.Js.Named("setDiff")[^1];
        Assert.Equal(["0", true, false], [last[2], last[4], last[5]]);
    }

    /// <summary>A walk that found no file has nothing to do with the file that the person opens later.</summary>
    [Fact]
    public async Task A_walk_that_led_nowhere_is_forgotten()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.cs", "a").Has("b.cs", "b"), "a.cs");
        await page.StepAsync(-1);
        await page.ClickAsync("b.cs");
        Assert.Equal(false, page.Js.Named("setDiff")[^1][4]);
    }

    [Fact]
    public async Task Nobody_is_taken_past_a_file_that_is_still_read()
    {
        var one = new Stop("one").Has("a.cs", "a").Has("b.cs", "b");
        await using var page = await Page.OpenAsync(one, "a.cs");
        one.Hold("b.cs");
        await page.ClickAsync("b.cs");

        Assert.True(await page.StepAsync(+1));
        Assert.Empty(page.Passed);
        one.Release("b.cs");
    }

    [Theory]
    [InlineData("same.cs")] // not changed here
    [InlineData("bad.cs")]
    [InlineData("a.bin")]
    public async Task A_file_without_changes_to_go_to_is_passed(string path)
    {
        var one = new Stop("one").Has("same.cs", "x", label: "not changed here").Fails("bad.cs", "no").Has("a.bin", "", state: GitDiffContentState.Binary);
        await using var page = await Page.OpenAsync(one, path);
        page.Js.HasMoreChanges = true;

        Assert.False(await page.StepAsync(+1));
        Assert.Equal([+1], page.Passed);
    }

    [Fact]
    public async Task The_walk_in_a_document_goes_to_its_changes_after_it_was_drawn()
    {
        var one = new Stop("one").Has("a.cs", "a").Has("b.md", "b");
        await using var page = await Page.OpenAsync(one, "a.cs");
        page.OnPassed = p => p.File = Stop.File("b.md");
        await page.StepAsync(-1);

        Assert.Equal(["setHtml", "goToPreviousChange"], page.Js.Calls.Select(c => c.Name).Where(n => n is "setHtml" or "goToPreviousChange").TakeLast(2));
    }

    // ---- documents

    /// <summary>B-5. The zoom of a document. A text has none of these buttons: the editor has its own.</summary>
    [Fact]
    public async Task The_buttons_of_the_zoom_are_there_for_a_document_and_not_for_a_text()
    {
        var one = new Stop("one").Has("a.cs", "a").Has("b.md", "b");
        await using var page = await Page.OpenAsync(one, "b.md");

        foreach (var button in new[] { "Zoom in document", "Zoom out document", "Reset document zoom" })
            await page.PressAsync(button);
        Assert.Equal(["in", "out", "reset"], page.Js.Named("zoomPreview").Select(a => a[^1]));

        await page.ClickAsync("a.cs");
        Assert.DoesNotContain("document zoom", await page.HtmlAsync(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The diagrams of a commit are never drawn like those of the folder, whichever of them came first.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_document_goes_to_the_viewer_with_its_own_isolation(bool isFirstIsolated)
    {
        await using var page = await Page.OpenAsync(new Stop("first", isFirstIsolated).Has("a.md", "1"), "a.md");
        await page.GoToAsync(new Stop("second", !isFirstIsolated).Has("a.md", "2"));
        // Also when the text is the same.
        await page.GoToAsync(new Stop("third", isFirstIsolated).Has("a.md", "2"));
        await page.ClickAsync("b.md");

        Assert.Equal(isFirstIsolated, page.Js.Named("setHtml")[0][5]);
        Assert.Equal([!isFirstIsolated, isFirstIsolated], page.Js.Named("updateHtml").Select(a => a[3]));
        Assert.All(page.Js.Named("updateHtml"), a => Assert.Equal(true, a[4]));
    }

    [Fact]
    public async Task A_link_opens_its_file_and_Back_returns_to_where_it_was()
    {
        var one = new Stop("one").Has("a.md", "a").Has("b.md", "b", label: "not changed here");
        one.Links["b.md#part"] = () => new ViewerLink(one.Document("b.md"), "part");
        one.Links["#top"] = () => new ViewerLink(null, "top");
        one.Links["x.cs"] = () => new ViewerLink(null, null, "No document");
        await using var page = await Page.OpenAsync(one, "a.md");

        await page.FollowAsync("#top");
        await page.FollowAsync("x.cs");
        Assert.Equal("top", page.Js.Named("scrollToHeading")[0][1]);
        Assert.Equal(["No document"], page.Toasts.Messages);

        await page.FollowAsync("b.md#part");
        Assert.Equal(["After of b", "part", "7/b.md", false, false], page.Js.Named("setHtml")[^1][1..]);
        Assert.Equal("b.md", page.Values.File!.Path); // the page took it over, and that read nothing again
        Assert.Single(one.Opened);
        Assert.Contains("Back to the file you came from", await page.HtmlAsync());

        await page.PressAsync("Back to the file you came from");
        Assert.Equal(["Changes of a", null, "7/a.md", true, false], page.Js.Named("setHtml")[^1][1..]);
        Assert.DoesNotContain("Back to the file you came from", await page.HtmlAsync());
    }

    /// <summary>A file that the person opens is shown from its first change, also when the viewer had it before. Its news keep the place.</summary>
    [Theory]
    [InlineData("a.cs", "b.md", "setDiff")]
    [InlineData("b.md", "a.cs", "setHtml")]
    public async Task A_file_that_is_opened_again_after_another_one_begins_anew(string path, string other, string call)
    {
        var now = new Stop("Now").Has("a.cs", "a", readAt: "head").Has("b.md", "b", readAt: "head");
        await using var page = await Page.OpenAsync(now, path);
        await page.ClickAsync(other);
        await page.ClickAsync(path);
        Assert.Equal(2, page.Js.Named(call).Count);
        if (call == "setDiff")
            Assert.False(page.LastDiff.KeepsPlace);

        now.News = new("This file was committed", ViewerNewsKind.Committed, "sha", path);
        await page.RenewAsync();
        now.Has(path, "new");
        await page.ClickAsync(path);
        Assert.Equal(call == "setDiff" ? 3 : 2, page.Js.Named(call).Count);
        Assert.Equal(call == "setDiff" ? 0 : 1, page.Js.Named("updateHtml").Count);
    }

    /// <summary>The text from before is still there, and its links work.</summary>
    [Fact]
    public async Task A_link_can_be_followed_at_a_stop_that_could_not_be_read()
    {
        var one = new Stop("one").Has("a.md", "a").Has("b.md", "b");
        one.Links["b.md"] = () => new ViewerLink(one.Document("b.md"), null);
        await using var page = await Page.OpenAsync(one, "a.md");
        await page.GoToAsync(new Stop("two").Fails("a.md", "no"));

        await page.FollowAsync("b.md");

        Assert.Equal("Changes of b", page.Js.Named("setHtml")[^1][1]);
        Assert.Contains("Shown as at one", await page.HtmlAsync());
    }

    /// <summary>It goes to a place in the text from before. That this stop could not be read is as true as it was.</summary>
    [Fact]
    public async Task A_link_that_only_scrolls_takes_no_message_away()
    {
        var one = new Stop("one").Has("a.md", "a");
        one.Links["#top"] = () => new ViewerLink(null, "top");
        one.Links["x.cs"] = () => new ViewerLink(null, null, "No document");
        await using var page = await Page.OpenAsync(one, "a.md");
        var two = new Stop("two", isFixed: true).Fails("a.md", "Git said no");
        await page.GoToAsync(two);

        await page.FollowAsync("#top");
        await page.FollowAsync("x.cs");
        Assert.Contains("Git said no", await page.HtmlAsync());

        two.Has("a.md", "a of two");
        await page.PressAsync("Retry");
        Assert.DoesNotContain("Git said no", await page.HtmlAsync());
        Assert.Contains("a of two", (string)page.Js.Named("updateHtml")[^1][1]!);
    }

    [Fact]
    public async Task A_link_that_failed_is_over_when_it_works()
    {
        var one = new Stop("one").Has("a.md", "a");
        one.Links["#top"] = () => throw new InvalidOperationException("broken");
        await using var page = await Page.OpenAsync(one, "a.md");
        await page.FollowAsync("#top");
        Assert.Contains("The linked file could not be read.", await page.HtmlAsync());

        one.Links["#top"] = () => new ViewerLink(null, "top");
        await page.PressAsync("Retry");
        Assert.DoesNotContain("could not be read", await page.HtmlAsync());
    }

    [Fact]
    public async Task A_document_that_is_too_large_shows_its_source_and_says_why()
    {
        var one = new Stop("one").Has("a.md", "a");
        one.TooLarge = "Too large for a preview.";
        await using var page = await Page.OpenAsync(one, "a.md");

        Assert.Equal("a", page.LastDiff.After);
        Assert.Contains("Too large for a preview", await page.HtmlAsync());
        Assert.Empty(page.Toasts.Messages);
        Assert.Empty(page.Js.Named("graymoonStorageSet")); // it is no choice of the person
    }

    [Fact]
    public async Task The_choice_of_source_and_mode_is_kept_and_taken_up()
    {
        var one = new Stop("one").Has("a.md", "a").Has("b.md", "b");
        await using var page = await Page.OpenAsync(one, "a.md", preference: "{\"surface\":\"source\",\"previewMode\":\"after\"}");
        Assert.Empty(page.Js.Named("setHtml"));

        await page.PressAsync("Preview");
        Assert.Equal("After of a", page.Js.Named("setHtml")[^1][1]);
        await page.PressAsync("Before");
        Assert.Equal("Before of a", page.Js.Named("setHtml")[^1][1]);
        Assert.Equal("{\"surface\":\"preview\",\"previewMode\":\"before\"}", page.Js.Named("graymoonStorageSet")[^1][1]);

        await page.PressAsync("Source");
        Assert.Single(page.Js.Named("setDiff"));
        await page.ClickAsync("b.md");
        Assert.Equal("b", page.LastDiff.After);
    }

    [Fact]
    public async Task A_new_file_has_only_its_text_after()
    {
        await using var page = await Page.OpenAsync(new Stop("one").Has("a.md", "a", state: GitDiffContentState.NewFile), "a.md");
        Assert.Equal("After of a", page.Js.Named("setHtml")[^1][1]);
    }

    [Fact]
    public async Task After_its_end_nothing_is_read_any_more()
    {
        var one = new Stop("one").Without("a.cs");
        var page = await Page.OpenAsync(one, "a.cs", isWorkerThere: false);
        await page.DisposeAsync();

        await page.BringWorkerBackAsync();
        Assert.Single(one.Opened);
    }

    /// <summary>The files of one stop. A test changes them, holds their answers back and lets them fail.</summary>
    private sealed class Stop(string name, bool isIsolated = false, bool isFixed = false) : IFileViewerSource
    {
        public bool IsFixed => isFixed;
        public string? Comparison { get; init; }
        public event Action<int>? Renewed;
        public bool IsHeard => Renewed is not null;
        public void Answer(int repositoryId) => Renewed?.Invoke(repositoryId);

        private readonly Dictionary<string, TaskCompletionSource> _held = [];

        public Dictionary<string, Func<ViewerAnswer<ViewerDocument>>> Files { get; } = [];
        public Dictionary<string, Func<ViewerLink>> Links { get; } = [];
        public List<ViewerFile> Opened { get; } = [];
        public List<bool> Retries { get; } = [];
        public List<string> Rendered { get; } = [];
        public string? TooLarge { get; set; }
        public ViewerNews? News { get; set; }

        /// <summary>The commits that news were asked since.</summary>
        public List<string> Asked { get; } = [];

        public string Name => name;

        public static ViewerFile File(string path) => new(7, path, null, IsStagedSide: false, Sha: null);

        public Stop Has(
            string path, string text, string? label = null, string before = "before", string? readAt = null, string? newPath = null, bool isStaged = false,
            GitDiffContentState state = GitDiffContentState.Normal, string? stopName = null)
        {
            Files[path] = () => new(HistoricalOutcome.Ok, new TestDocument(this)
            {
                File = new(7, newPath ?? path, newPath is null ? null : path, isStaged, null),
                Diff = new() { Path = newPath ?? path, Comparison = GitDiffComparison.Revision, State = state, OriginalContent = before, ModifiedContent = text },
                Label = label, StopName = stopName, ReadAt = readAt, BeforeLabel = "(before)", AfterLabel = isStaged ? "(Index)" : $"({name})",
            });
            // Under its new path it is the same file.
            if (newPath is not null)
                Files[newPath] = Files[path];
            return this;
        }

        public Stop Fails(string path, string error) => Answers(path, () => new(HistoricalOutcome.Failed, Error: error));
        public Stop Without(string path) => Answers(path, () => new(HistoricalOutcome.WorkerUnavailable, Error: "Worker not connected."));
        public Stop Throws(string path) => Answers(path, () => throw new InvalidOperationException("broken"));

        private Stop Answers(string path, Func<ViewerAnswer<ViewerDocument>> answer)
        {
            Files[path] = answer;
            return this;
        }

        public ViewerDocument Document(string path) => Files[path]().Value!;

        public void Hold(string key) => _held[key] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(string key)
        {
            _held.Remove(key, out var held);
            held!.SetResult();
        }

        /// <summary>It does not listen to the cancellation: an answer can come all the same.</summary>
        private Task WaitAsync(string key) => _held.TryGetValue(key, out var held) ? held.Task : Task.CompletedTask;

        public async Task<ViewerAnswer<ViewerDocument>> OpenAsync(ViewerFile file, bool isRetry, CancellationToken cancellationToken)
        {
            Opened.Add(file);
            Retries.Add(isRetry);
            var answer = Files.GetValueOrDefault(file.Path) ?? (() => new(HistoricalOutcome.FileMissing, Error: "Not in this commit"));
            await WaitAsync(file.Path);
            return answer();
        }

        public Task<ViewerNews?> FindNewsAsync(ViewerFile file, string? readAt, CancellationToken cancellationToken)
        {
            if (readAt is null)
                return Task.FromResult<ViewerNews?>(null);
            Asked.Add(readAt);
            return Task.FromResult(News);
        }

        private sealed class TestDocument(Stop stop) : ViewerDocument
        {
            public override bool IsIsolated => stop._isIsolated;

            public override async Task<ViewerAnswer<ViewerRendering>> RenderAsync(MarkdownProsePreviewMode mode, CancellationToken cancellationToken)
            {
                stop.Rendered.Add(File.Path);
                await stop.WaitAsync("render " + File.Path);
                return new(HistoricalOutcome.Ok, stop.TooLarge is { } why ? new(null, why) : new($"{mode} of {Diff.ModifiedContent}"));
            }

            public override Task<ViewerAnswer<ViewerLink>> FollowLinkAsync(string href, MarkdownProsePreviewMode mode, CancellationToken cancellationToken) =>
                Task.FromResult(new ViewerAnswer<ViewerLink>(HistoricalOutcome.Ok, stop.Links[href]()));
        }

        private readonly bool _isIsolated = isIsolated;
    }

    /// <summary>What the page gives to the viewer. A change of it is a render of the page.</summary>
    private sealed class Parameters
    {
        public Stop Source { get; set; } = null!;
        public ViewerFile? File { get; set; }
        public int Revision { get; set; }
        public bool IsSettled { get; set; } = true;
        public bool IsPlaying { get; set; }
        public string? ReadAt { get; init; }
    }

    private sealed class Page : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly Activator _activator = new();
        private readonly WorkerConnectionTracker _tracker = new();
        private readonly FakeWorkerBridge _bridge;
        private readonly ComponentTestRenderer _renderer;

        public Script Js { get; } = new();
        public RecordingToasts Toasts { get; } = new();
        public Parameters Values { get; }
        public List<ViewerDocument> Shown { get; } = [];
        public List<int> Passed { get; } = [];
        public List<ViewerNews> Commits { get; } = [];
        public int Closed { get; private set; }

        /// <summary>What the page waits for before it goes to another file.</summary>
        public Task Looking { get; set; } = Task.CompletedTask;

        /// <summary>What the page does when the walk leaves the file.</summary>
        public Action<Parameters>? OnPassed { get; set; }

        private Page(Parameters values, bool isWorkerThere, string? preference)
        {
            Values = values;
            Js.Preference = preference;
            _bridge = new FakeWorkerBridge { IsWorkerConnected = isWorkerThere };
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IJSRuntime>(Js);
            services.AddSingleton<IToastService>(Toasts);
            services.AddSingleton(new WorkerNoticeService(_tracker, _bridge));
            services.AddSingleton<IComponentActivator>(_activator);
            _services = services.BuildServiceProvider();
            _renderer = new ComponentTestRenderer(_services);
        }

        public static async Task<Page> OpenAsync(Stop stop, string? path, string? readAt = null, bool isWorkerThere = true, string? preference = null)
        {
            var page = new Page(new() { Source = stop, File = path is null ? null : Stop.File(path), ReadAt = readAt }, isWorkerThere, preference);
            await page._renderer.RenderAsync<Host>(new() { ["Page"] = page });
            await page.SettleAsync();
            return page;
        }

        public (string Before, string After, bool KeepsPlace) LastDiff => Js.Named("setDiff")[^1] is var a ? ((string)a[1]!, (string)a[2]!, (bool)a[5]!) : default;

        public Task<string> HtmlAsync() => _renderer.HtmlAsync();

        public async Task SetAsync(Action<Parameters> change)
        {
            await _renderer.Dispatcher.InvokeAsync(() =>
            {
                change(Values);
                _activator.Get<Host>().Render();
            });
            await SettleAsync();
        }

        /// <summary>What was begun and waits for nobody is over after a few turns of the dispatcher.</summary>
        public async Task SettleAsync()
        {
            for (var i = 0; i < 20; i++)
                await _renderer.Dispatcher.InvokeAsync(async () => await Task.Yield());
        }

        public Task GoToAsync(Stop stop) => SetAsync(p => p.Source = stop);
        public Task RenewAsync() => SetAsync(p => p.Revision++);
        public Task ClickAsync(string path) => SetAsync(p => p.File = Stop.File(path));

        public async Task UntilAsync(Func<bool> isReached)
        {
            var end = DateTime.UtcNow.AddSeconds(20);
            while (!await _renderer.Dispatcher.InvokeAsync(isReached))
            {
                Assert.True(DateTime.UtcNow < end, "It was waited for in vain.");
                await Task.Delay(10);
            }

            await SettleAsync();
        }

        public async Task ResumeAsync<T>() where T : ScriptViewer
        {
            await _renderer.Dispatcher.InvokeAsync(() => _activator.Get<T>().ResumeUpdateAsync());
            await SettleAsync();
        }

        public async Task FollowAsync(string href)
        {
            await _renderer.Dispatcher.InvokeAsync(() => _activator.Get<MarkdownDiffViewer>().OpenLinkAsync(href));
            await SettleAsync();
        }

        public async Task<bool> StepAsync(int way)
        {
            var isInFile = await _renderer.Dispatcher.InvokeAsync(() => _activator.Get<ChangesViewer>().StepChangeAsync(way));
            await SettleAsync();
            return isInFile;
        }

        /// <summary>A repository that could not be read was asked again, and not by the viewer.</summary>
        public async Task AnswerAsync(Stop stop, int repositoryId)
        {
            await _renderer.Dispatcher.InvokeAsync(() => stop.Answer(repositoryId));
            await SettleAsync();
        }

        /// <summary>A press that nobody waits for.</summary>
        public Task<bool> BeginStepAsync(int way) => _renderer.Dispatcher.InvokeAsync(() => _activator.Get<ChangesViewer>().StepChangeAsync(way));

        /// <param name="button">Its text, or its label.</param>
        public async Task PressAsync(string button)
        {
            await (Regex.IsMatch(button, "^(Back|Zoom|Reset)") ? _renderer.ClickLabelledAsync(button) : _renderer.ClickAsync(button));
            await SettleAsync();
        }

        public async Task BringWorkerBackAsync()
        {
            _bridge.IsWorkerConnected = true;
            _tracker.OnWorkerConnected("back");
            await SettleAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _services.DisposeAsync();
        }

        /// <summary>Takes over the file that is shown, as the page does.</summary>
        private sealed class Host : ComponentBase
        {
            [Parameter] public Page Page { get; set; } = null!;

            public void Render() => StateHasChanged();

            protected override void BuildRenderTree(RenderTreeBuilder builder)
            {
                var (page, values) = (Page, Page.Values);
                builder.OpenComponent<ChangesViewer>(0);
                builder.AddAttribute(1, "Source", values.Source);
                builder.AddAttribute(2, "File", values.File);
                builder.AddAttribute(3, "Revision", values.Revision);
                builder.AddAttribute(4, "IsSettled", values.IsSettled);
                builder.AddAttribute(5, "ReadAt", values.ReadAt);
                builder.AddAttribute(6, "OnShown", EventCallback.Factory.Create<ViewerDocument>(this, document =>
                {
                    page.Shown.Add(document);
                    values.File = document.File;
                }));
                builder.AddAttribute(7, "OnPastLastChange", EventCallback.Factory.Create<int>(this, async way =>
                {
                    page.Passed.Add(way);
                    await page.Looking;
                    page.OnPassed?.Invoke(values);
                }));
                builder.AddAttribute(8, "OnShowCommit", EventCallback.Factory.Create<ViewerNews>(this, page.Commits.Add));
                builder.AddAttribute(9, "OnClose", EventCallback.Factory.Create(this, () => page.Closed++));
                builder.AddAttribute(10, "IsPlaying", values.IsPlaying);
                builder.CloseComponent();
            }
        }

        public sealed class RecordingToasts : IToastService
        {
#pragma warning disable CS0067
            public event Action? OnShow;
#pragma warning restore CS0067
            public List<string> Messages { get; } = [];
            public string? Message => null;
            public bool IsVisible => false;
            public bool IsError => false;
            public bool IsWarning => false;
            public long ShownId => 0;
            public IReadOnlyList<ToastItem> Toasts => [];
            public void Dismiss(long id) { }
            public void Show(string message) => Messages.Add(message);
            public void ShowError(string message) => Messages.Add(message);
            public void ShowWarning(string message) => Messages.Add(message);
            public void Hide() { }
        }

        private sealed class Activator : IComponentActivator
        {
            private readonly CreatedComponents _created = new();

            public T Get<T>() => _created.OfType<T>().Last();

            public IComponent CreateInstance(Type componentType)
            {
                var component = (IComponent)System.Activator.CreateInstance(componentType)!;
                _created.Add(component);
                return component;
            }
        }
    }
}
