using System.Text.RegularExpressions;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using static GrayMoon.App.Tests.HistoricalChanges.FakeHistory;

namespace GrayMoon.App.Tests.HistoricalChanges;

/// <summary>The review of uncommitted files that change while they are read: what is shown stays, and a line says what happened.</summary>
public sealed class UncommittedReviewTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private readonly FakeUncommitted _files = new FakeUncommitted().Save("a.cs", "one").Save("b.cs", "other");
    private int _updates;

    private async Task<ViewRig> OpenAsync(string? path = "a.cs")
    {
        var rig = new ViewRig(new FakeHistory(), _files);
        rig.Js.Preference = "{\"surface\":\"source\"}";
        await rig.ShowAsync(FakeUncommitted.Moment, file: path is null ? null : new(ApiId, path)).WaitAsync(Limit);
        return rig;
    }

    /// <summary>The page heard of another list or another last commit.</summary>
    private Task UpdateAsync(ViewRig rig, string? filter = null)
    {
        rig.Newest = $"{++_updates}";
        return rig.ChangeAsync(FakeUncommitted.Moment, filter: filter).WaitAsync(Limit);
    }

    /// <summary>The line above the file with its buttons, as it is read.</summary>
    private static async Task<string> LineAsync(ViewRig rig)
    {
        var line = Assert.Single(Regex.Matches(await rig.Renderer.HtmlAsync(), "<div class=\"git-changes-uncommitted\">(.*?)</div>", RegexOptions.Singleline)).Groups[1].Value;
        return Regex.Replace(Regex.Replace(line, "<[^>]*>", " "), "\\s+", " ").Trim();
    }

    [Fact]
    public async Task It_is_the_same_view_with_the_files_of_the_folder_and_only_copies_paths()
    {
        _files.Note = "A part of this is staged.";
        await using var rig = await OpenAsync();

        var html = await rig.Renderer.HtmlAsync();

        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Contains("A part of this is staged.", html);
        Assert.Contains($"({Parent[..7]}, last commit)", html);
        Assert.Contains("(not committed)", html);
        Assert.Contains("2 files", html);
        Assert.Equal([("before", "one")], rig.Js.Diffs);
        HistoricalMarkupTests.AssertOnlyCopies(html);
        foreach (var action in new[] { "Branch to here", "Stage", "Undo", "Discard", "Changed</", "draggable", "contextmenu", "textarea" })
            Assert.DoesNotContain(action, html);
        Assert.Equal(0, rig.History.TreeReads);
    }

    [Fact]
    public async Task A_saved_file_is_not_shown_by_itself_and_the_line_says_it_once()
    {
        await using var rig = await OpenAsync();
        _files.DiffReads.Clear();

        _files.Save("a.cs", "two");
        await UpdateAsync(rig);
        Assert.Equal("This file changed. Refresh", await LineAsync(rig));
        Assert.Equal(["a.cs"], _files.DiffReads);
        _files.Save("a.cs", "three");
        await UpdateAsync(rig);

        Assert.Equal("This file changed. Refresh", await LineAsync(rig));
        // The second save is no news, so nothing is read for it.
        Assert.Equal(["a.cs"], _files.DiffReads);
        Assert.Equal([("before", "one")], rig.Js.Diffs);
    }

    [Fact]
    public async Task The_next_file_is_a_new_one_after_Refresh()
    {
        await using var rig = await OpenAsync();
        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
        Assert.Equal("b.cs", rig.Tree.SelectedRow?.FilePath);

        _files.Save("b.cs", "two").Save("c.cs", "new");
        await UpdateAsync(rig);
        await rig.Renderer.ClickAsync("Refresh");
        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);

        Assert.Equal("c.cs", rig.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task Refresh_shows_the_newest_text_at_the_same_place()
    {
        await using var rig = await OpenAsync();
        _files.Save("a.cs", "two").Save("c.cs", "new", GitChangeKind.Added);
        await UpdateAsync(rig);

        await rig.Renderer.ClickAsync("Refresh");

        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Equal([("before", "one"), ("before", "two")], rig.Js.Diffs);
        Assert.Equal([false, true], rig.Js.Named("setDiff").Select(a => (bool)a[5]!));
        Assert.Contains("3 files", await rig.Renderer.HtmlAsync());
        Assert.Equal("a.cs", rig.Tree.SelectedRow?.FilePath);
        // The same again is no news, and the next save is.
        await UpdateAsync(rig);
        Assert.Equal("Not committed yet.", await LineAsync(rig));
        _files.Save("a.cs", "three");
        await UpdateAsync(rig);
        Assert.Equal("This file changed. Refresh", await LineAsync(rig));
    }

    /// <summary>The viewer never had the file, so there is no place in it to keep, and it cannot answer for it yet.</summary>
    [Fact]
    public async Task Refresh_after_a_file_that_could_not_be_read_shows_it_as_a_new_one()
    {
        await using var rig = await OpenAsync();
        _files.FileError = "in use";
        await rig.ClickFileAsync("b.cs").WaitAsync(Limit);
        _files.FileError = null;
        _files.Save("b.cs", "two").Save("c.cs", "new");
        await UpdateAsync(rig);
        var held = rig.Js.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = rig.Renderer.ClickAsync("Refresh");
        for (var i = 0; i < 400 && rig.Js.Diffs.Count < 2; i++)
            await Task.Delay(25);
        Assert.Equal([false, false], rig.Js.Named("setDiff").Select(a => (bool)a[5]!));

        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
        var open = rig.Tree.SelectedRow?.FilePath;
        rig.Js.HeldDiff = null;
        held.SetResult();
        await refresh.WaitAsync(Limit);

        Assert.Equal("b.cs", open);
        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
        Assert.Equal("c.cs", rig.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task The_document_stays_until_the_newest_one_is_read_and_when_it_cannot_be()
    {
        await using var rig = await OpenAsync();
        _files.Save("a.cs", "two");
        await UpdateAsync(rig);
        var held = _files.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _files.FileError = "in use";

        var refresh = rig.Renderer.ClickAsync("Refresh");
        Assert.DoesNotContain("Loading diff", await rig.Renderer.HtmlAsync());
        held.SetResult();
        await refresh.WaitAsync(Limit);

        Assert.Equal("This file changed. Refresh", await LineAsync(rig));
        Assert.Equal([("before", "one")], rig.Js.Diffs);
        Assert.Contains(rig.Toasts.Toasts, t => t.Message.Contains("in use"));

        (_files.HeldDiff, _files.FileError) = (null, null);
        await rig.Renderer.ClickAsync("Refresh");
        Assert.Equal(("before", "two"), rig.Js.Diffs[^1]);
    }

    /// <summary>The scan of a save can come after the file was opened with that text; and a touched file has another time and the same text.</summary>
    [Fact]
    public async Task A_save_that_is_shown_already_is_no_news()
    {
        await using var rig = await OpenAsync();
        _files.DiffReads.Clear();
        _files.Save("a.cs", "one");

        await UpdateAsync(rig);
        await UpdateAsync(rig);

        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Equal(["a.cs"], _files.DiffReads);
    }

    /// <summary>The file has another time, and it could not be read to see whether it has another text.</summary>
    [Fact]
    public async Task A_file_that_cannot_be_read_now_is_not_said_to_have_changed()
    {
        await using var rig = await OpenAsync();
        _files.Save("a.cs", "one");
        _files.FileError = "in use";
        await UpdateAsync(rig);
        Assert.Equal("It is not known now whether this file changed. Refresh", await LineAsync(rig));

        _files.FileError = null;
        await UpdateAsync(rig);
        Assert.Equal("Not committed yet.", await LineAsync(rig));

        // One that could not be read from the start, and still cannot, has no news either.
        _files.FileError = "in use";
        await rig.ClickFileAsync("b.cs").WaitAsync(Limit);
        _files.Save("b.cs", "again");
        await UpdateAsync(rig);
        Assert.Equal("Not committed yet.", await LineAsync(rig));
        _files.FileError = null;
        await UpdateAsync(rig);
        Assert.Equal("This file changed. Refresh", await LineAsync(rig));
    }

    [Fact]
    public async Task A_committed_file_stays_with_the_way_to_its_commit()
    {
        await using var rig = await OpenAsync();
        _files.Files.Remove("a.cs");
        (_files.Head, _files.End) = (Commit, null);
        await UpdateAsync(rig);
        // The list is newer than the history. It does not guess.
        Assert.Equal("This file has no uncommitted changes any more. Refresh", await LineAsync(rig));

        _files.End = new UncommittedEnd(Commit, "a.cs");
        await UpdateAsync(rig);
        Assert.Equal("This file was committed. Show the commit", await LineAsync(rig));
        Assert.Equal([("before", "one")], rig.Js.Diffs);
        Assert.Equal("a.cs", rig.Tree.SelectedRow?.FilePath);

        await rig.Renderer.ClickAsync("Show the commit");
        Assert.Equal([new ReviewedCommit(ApiId, Commit, "a.cs")], rig.Reviewed);
    }

    [Fact]
    public async Task A_file_that_its_commit_renamed_is_shown_there_under_its_new_path()
    {
        await using var rig = await OpenAsync();
        _files.Files.Remove("a.cs");
        (_files.Head, _files.End) = (Commit, new UncommittedEnd(Commit, "src/b.cs"));
        await UpdateAsync(rig);

        await rig.Renderer.ClickAsync("Show the commit");

        Assert.Equal([new ReviewedCommit(ApiId, Commit, "src/b.cs")], rig.Reviewed);
    }

    [Fact]
    public async Task A_file_with_new_changes_after_its_commit_offers_both()
    {
        await using var rig = await OpenAsync();
        _files.Save("a.cs", "two");
        (_files.Head, _files.End) = (Commit, new UncommittedEnd(Commit, "a.cs"));

        await UpdateAsync(rig);
        Assert.Equal("This file was committed, and it has new changes. Show the commit Show the new changes", await LineAsync(rig));
        await rig.Renderer.ClickAsync("Show the new changes");

        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Equal(("before", "two"), rig.Js.Diffs[^1]);
        Assert.Contains($"({Commit[..7]}, last commit)", await rig.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_commit_of_other_files_is_no_news_for_this_one()
    {
        await using var rig = await OpenAsync();
        _files.Head = Commit;

        await UpdateAsync(rig);

        Assert.Equal("Not committed yet.", await LineAsync(rig));
    }

    [Fact]
    public async Task Discarded_changes_stay_until_the_person_leaves_them()
    {
        await using var rig = await OpenAsync();
        _files.Files.Remove("a.cs");

        await UpdateAsync(rig);
        Assert.Equal("This file has no uncommitted changes any more. Refresh", await LineAsync(rig));
        Assert.Contains("a.cs", await rig.Renderer.HtmlAsync());
        await rig.Renderer.ClickAsync("Refresh");

        var html = await rig.Renderer.HtmlAsync();
        Assert.DoesNotContain("a.cs", html);
        Assert.Contains("Select a file to view its diff", html);
        Assert.Null(rig.Selected[^1]);
    }

    [Fact]
    public async Task A_renamed_file_is_followed_only_when_the_person_asks()
    {
        await using var rig = await OpenAsync();
        _files.Files.Remove("a.cs");
        _files.Save("z.cs", "one", GitChangeKind.Renamed, from: "a.cs");

        await UpdateAsync(rig);
        Assert.Equal("This file was renamed to z.cs. Refresh", await LineAsync(rig));
        Assert.Equal("a.cs", rig.Tree.SelectedRow?.FilePath);
        await rig.Renderer.ClickAsync("Refresh");

        Assert.Equal("z.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Equal(new HistoricalFileKey(ApiId, "z.cs"), rig.Selected[^1]);
    }

    [Fact]
    public async Task Without_a_file_or_with_an_unchanged_one_it_says_that_the_list_is_another_one()
    {
        await using var rig = await OpenAsync(path: null);
        _files.Save("b.cs", "again");
        await UpdateAsync(rig);
        Assert.Equal("Not committed yet.", await LineAsync(rig)); // the same names

        _files.Save("c.cs", "new", GitChangeKind.Added);
        await UpdateAsync(rig);
        Assert.Equal("The list of files changed. Refresh", await LineAsync(rig));
        Assert.DoesNotContain("c.cs", await rig.Renderer.HtmlAsync());
        await rig.ClickFileAsync("a.cs").WaitAsync(Limit);
        Assert.Equal("The list of files changed. Refresh", await LineAsync(rig));

        // A search that hides the open file does not close it.
        await UpdateAsync(rig, filter: "c.cs");
        await rig.Renderer.ClickAsync("Refresh");
        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Contains("c.cs", await rig.Renderer.HtmlAsync());
        Assert.Equal(("before", "one"), rig.Js.Diffs[^1]);
    }

    [Fact]
    public async Task A_list_that_is_not_known_now_is_said_and_takes_nothing_away()
    {
        await using var rig = await OpenAsync();
        _files.ListError = "Paused.";

        await UpdateAsync(rig);

        Assert.Equal("api: Paused. What is shown can be out of date.", await LineAsync(rig));
        Assert.Contains("a.cs", await rig.Renderer.HtmlAsync());
        _files.ListError = null;
        await UpdateAsync(rig);
        Assert.Equal("Not committed yet.", await LineAsync(rig));
    }

    // ---- a file that is not there any more when the review opens

    /// <summary>The page remembers the file and the last commit it was read at.</summary>
    private async Task<ViewRig> ComeBackAsync(string path, string? sha)
    {
        var rig = new ViewRig(new FakeHistory(), _files) { InitialFileSha = sha };
        await rig.ShowAsync(FakeUncommitted.Moment, file: new(ApiId, path)).WaitAsync(Limit);
        return rig;
    }

    [Fact]
    public async Task A_file_that_was_committed_meanwhile_is_said_to_be_and_its_commit_is_offered()
    {
        _files.Head = Commit;
        _files.End = new(Commit, "moved.cs");
        await using var rig = await ComeBackAsync("gone.cs", Parent);

        Assert.Equal("This file was committed. Show the commit", await LineAsync(rig));
        Assert.Null(rig.Tree.SelectedRow);
        // Another look says the same, and the file stays the one that the page remembers.
        await UpdateAsync(rig);
        Assert.Equal("This file was committed. Show the commit", await LineAsync(rig));
        Assert.Empty(rig.Selected);

        await rig.Renderer.ClickAsync("Show the commit");
        Assert.Equal([new ReviewedCommit(ApiId, Commit, "moved.cs")], rig.Reviewed);
    }

    [Fact]
    public async Task A_file_that_is_gone_without_a_commit_is_said_to_be()
    {
        _files.Head = Commit;
        await using var rig = await ComeBackAsync("gone.cs", Parent);
        Assert.Equal("This file has no uncommitted changes any more. Refresh", await LineAsync(rig));

        await rig.Renderer.ClickAsync("Refresh");

        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Equal([null], rig.Selected);
    }

    /// <summary>Git calls a new file that was moved Added at its new place, and a stash looks the same as a discard: the work is still there, and nothing here can say so.</summary>
    [Theory]
    [InlineData("stayed")]
    [InlineData("came back")]
    public async Task A_new_file_that_was_moved_is_not_said_to_be_discarded(string who)
    {
        _files.Save("new.cs", "work", GitChangeKind.Added);
        var rig = who == "stayed" ? await OpenAsync("new.cs") : null;
        _files.Files.Remove("new.cs");
        _files.Save("src/new.cs", "work", GitChangeKind.Added);
        if (rig is null)
            rig = await ComeBackAsync("new.cs", Parent);
        else
            await UpdateAsync(rig);
        await using var ending = rig;

        Assert.Equal("This file has no uncommitted changes any more. Refresh", await LineAsync(rig));
        await rig.Renderer.ClickAsync("Refresh");
        Assert.Contains(rig.Tree.Rows, r => r.FilePath == "src/new.cs");
    }

    /// <summary>Any old commit of the file could be meant.</summary>
    [Fact]
    public async Task A_file_that_was_never_read_is_not_said_to_be_committed()
    {
        _files.End = new(Commit, "gone.cs");
        await using var rig = await ComeBackAsync("gone.cs", sha: null);

        Assert.Equal("This file has no uncommitted changes any more. Refresh", await LineAsync(rig));
    }

    [Fact]
    public async Task A_file_that_was_renamed_meanwhile_is_opened_under_its_new_name()
    {
        _files.Save("new.cs", "one", GitChangeKind.Renamed, from: "old.cs");
        await using var rig = await ComeBackAsync("old.cs", Parent);
        Assert.Equal("This file was renamed to new.cs. Refresh", await LineAsync(rig));

        await rig.Renderer.ClickAsync("Refresh");

        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Equal("new.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Equal([new HistoricalFileKey(ApiId, "new.cs")], rig.Selected);
    }

    /// <summary>It is only gone until an agent writes it again.</summary>
    [Fact]
    public async Task A_file_that_comes_back_can_be_shown()
    {
        await using var rig = await ComeBackAsync("gone.cs", Parent);
        Assert.Equal("This file has no uncommitted changes any more. Refresh", await LineAsync(rig));

        _files.Save("gone.cs", "again");
        await UpdateAsync(rig);
        Assert.Equal("This file changed. Refresh", await LineAsync(rig));
        await rig.Renderer.ClickAsync("Refresh");

        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Equal([("before", "again")], rig.Js.Diffs);
    }

    [Fact]
    public async Task Another_file_ends_what_was_said_of_the_one_that_is_gone()
    {
        await using var rig = await ComeBackAsync("gone.cs", Parent);

        await rig.ClickFileAsync("b.cs").WaitAsync(Limit);
        await UpdateAsync(rig);

        Assert.Equal("Not committed yet.", await LineAsync(rig));
    }

    /// <summary>A search hides files. They are not gone.</summary>
    [Fact]
    public async Task A_file_that_the_search_hides_is_not_said_to_be_gone()
    {
        await using var rig = new ViewRig(new FakeHistory(), _files) { InitialFileSha = Parent, InitialFilter = "b.cs" };
        await rig.ShowAsync(FakeUncommitted.Moment, file: new(ApiId, "a.cs")).WaitAsync(Limit);

        Assert.Equal("Not committed yet.", await LineAsync(rig));
    }

    [Fact]
    public async Task The_page_is_told_the_last_commit_the_shown_text_is_of()
    {
        await using var rig = await OpenAsync();
        Assert.Equal([Parent], rig.FileShas);

        // A commit of other files: the text is the same, and it is of the new commit now.
        _files.Head = Commit;
        await UpdateAsync(rig);
        Assert.Equal([Parent, Commit], rig.FileShas);

        _files.Head = new string('e', 40);
        _files.Save("a.cs", "two");
        await UpdateAsync(rig);
        Assert.Equal([Parent, Commit], rig.FileShas);
        await rig.Renderer.ClickAsync("Refresh");
        Assert.Equal([Parent, Commit, new string('e', 40)], rig.FileShas);
    }

    /// <summary>What happened to one file is not said of the next one, however late the answer comes.</summary>
    [Fact]
    public async Task The_line_is_about_the_file_that_is_open()
    {
        await using var rig = await OpenAsync();
        _files.Save("a.cs", "two");
        var held = _files.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = UpdateAsync(rig);

        var click = rig.ClickFileAsync("b.cs");
        _files.HeldDiff = null;
        held.SetResult();
        await Task.WhenAll(update, click).WaitAsync(Limit);

        Assert.Equal("Not committed yet.", await LineAsync(rig));
        Assert.Equal(("before", "other"), rig.Js.Diffs[^1]);
    }

    [Fact]
    public async Task A_document_is_renewed_in_place_and_its_images_come_from_the_folder()
    {
        _files.Save("read.md", "# One\n\n![i](i.png)");
        await using var rig = new ViewRig(new FakeHistory(), _files);
        await rig.ShowAsync(FakeUncommitted.Moment, file: new(ApiId, "read.md")).WaitAsync(Limit);
        Assert.Contains("data:image/png", rig.Js.Documents[^1]);
        Assert.Empty(rig.History.FileReads);
        var name = (string?)rig.Js.Named("setHtml")[^1][3];
        Assert.NotNull(name);

        _files.Save("read.md", "# Two");
        await UpdateAsync(rig);
        Assert.Empty(rig.Js.Named("updateHtml"));
        await rig.Renderer.ClickAsync("Refresh");

        var update = Assert.Single(rig.Js.Named("updateHtml"));
        Assert.Contains("Two", (string)update[1]!);
        Assert.Equal(name, update[2]);
        Assert.Single(rig.Js.Documents);
    }
}
