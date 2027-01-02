using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>What the page says of a commit, and how the person gets to one and back: the numbers, the head of the panel, "Show the commit" and the walk.</summary>
[Trait("Category", "Slow")]
public sealed class ChangesPageAtACommitTests
{
    private const string Work = "src/work.cs", Last = "src/zebra.cs", Old = "src/old.cs";

    private static FakeHistory History(ChangesPageFixture page) => (FakeHistory)page.Reviews.Inner!;
    private static (string? Path, bool IsShown) Open(ChangesPageFixture page) => page.Field<ChangesPageState>("_page") is var state ? (state.File?.Path, state.IsFileShown) : default;

    private static async Task<ChangesPageFixture> OpenAsync(params GitRevisionFileChange[] ofTheCommit)
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: [Changed(Work), Changed(Last)]);
        var history = History(page).Changed(FakeHistory.ApiRange, ofTheCommit).Changed(FakeHistory.WebRange, FakeHistory.Change("w.ts", GitChangeKind.Deleted));
        foreach (var change in ofTheCommit)
            history.Put(FakeHistory.Parent, change.Path, "before").Put(FakeHistory.Commit, change.Path, "after");
        await page.OpenListAsync();
        return page;
    }

    // ---- the header

    /// <summary>The line of the numbers: the text of each part, in its order.</summary>
    private static string Numbers(string html)
    {
        var line = Regex.Match(html, "(?s)git-changes-header__summary\">(.*?)workspace-repos-title-spacer").Groups[1].Value;
        return string.Join(" | ", Regex.Matches(line, "(?s)<span class=\"git-changes-header__summary-item[^>]*>(.*?)</span>\\s*(?=<span class=\"git-changes-header|</span>|</div>)")
            .Select(m => Regex.Replace(Regex.Replace(m.Groups[1].Value, "<[^>]*>", " "), "\\s+", " ").Trim()));
    }

    [Fact]
    public async Task At_a_commit_the_header_has_its_repositories_and_its_files_by_kind_and_nothing_of_now()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old), FakeHistory.Change("b.cs"), FakeHistory.Change("new.cs", GitChangeKind.Added));
        await page.OpenMapAsync();
        var atNow = Numbers(await page.Renderer.HtmlAsync());
        Assert.Contains("2 changed", atNow, StringComparison.Ordinal);

        await page.GoToCommitAsync();
        await page.WhenAsync(h => h.Contains(">old.cs<", StringComparison.Ordinal));
        Assert.Equal("1 of 1 repository | M 2 | A 1", Numbers(await page.Renderer.HtmlAsync()));

        // Every repository of the branch to here.
        await page.ReportAsync(At(comparison: "branch"));
        await page.WhenAsync(h => h.Contains(">w.ts<", StringComparison.Ordinal));
        Assert.EndsWith("| M 2 | A 1 | D 1", Numbers(await page.Renderer.HtmlAsync()), StringComparison.Ordinal);

        await page.GoToNowAsync();
        Assert.Equal(atNow, Numbers(await page.Renderer.HtmlAsync()));
    }

    /// <summary>A number that is not complete would be a wrong one, and so would be one of the stop before.</summary>
    [Fact]
    public async Task Until_all_of_a_commit_is_read_the_header_has_no_numbers()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await page.OpenMapAsync();
        var web = History(page).Hold("repo:web");

        await page.GoToCommitAsync(At(comparison: "branch"));
        await page.WhenAsync(h => h.Contains(">old.cs<", StringComparison.Ordinal));
        Assert.Equal("", Numbers(await page.Renderer.HtmlAsync()));
        web.SetResult();
        await page.WhenAsync(h => Numbers(h).EndsWith("| M 1 | D 1", StringComparison.Ordinal));

        var api = History(page).Hold("repo:api");
        await page.ReportAsync(At(step: 2, sha: GrayMoon.App.Tests.Activity.Rig.Sha("another")));
        Assert.Equal("", Numbers(await page.Renderer.HtmlAsync()));
        api.SetResult();
        await page.WhenAsync(h => Numbers(h) == "1 of 1 repository | M 1");
        await page.ReportAsync(Playing());
        await page.WhenAsync(h => Numbers(h) == "1 of 1 repository | M 1");
        await page.ReportAsync(AtStart);
        Assert.Equal("", Numbers(await page.Renderer.HtmlAsync()));
    }

    /// <summary>The numbers of the others would look like those of the whole commit.</summary>
    [Fact]
    public async Task A_commit_of_which_a_repository_could_not_be_read_has_no_numbers_and_says_how_many_are_missing()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await page.OpenMapAsync();
        var changes = History(page).Changes;
        var (web, read) = (changes.FindIndex(c => c.Range == FakeHistory.WebRange), changes.Single(c => c.Range == FakeHistory.WebRange));
        changes[web] = new(read.Range, HistoricalOutcome.Failed, [], "Git said no");

        await page.GoToCommitAsync(At(comparison: "branch"));
        var html = await page.WhenAsync(h => h.Contains(">old.cs<", StringComparison.Ordinal) && h.Contains("Git said no", StringComparison.Ordinal));
        Assert.Equal("1 not known", Numbers(html));
        Assert.Contains("title=\"1 repository could not be read.\"", html, StringComparison.Ordinal);

        // It is read again, and its failed answer stays in the list until then.
        var held = History(page).Hold("repo:web");
        await page.OnPageAsync(() => { _ = page.Field<ChangesCommitStop>("_commitStop").Reader!.RetryAsync(); return Task.CompletedTask; });
        Assert.Equal("", Numbers(await page.Renderer.HtmlAsync()));
        changes[web] = read;
        held.SetResult();
        // The answer of this question is the one from when it was asked.
        await page.WhenAsync(h => Numbers(h) == "1 not known");

        await page.OnPageAsync(() => page.Field<ChangesCommitStop>("_commitStop").Reader!.RetryAsync());
        await page.WhenAsync(h => Numbers(h).EndsWith("| M 1 | D 1", StringComparison.Ordinal));
    }

    // ---- the head of the panel

    /// <summary>The id and the date are text that is never cut. The subject and the author are.</summary>
    [Theory]
    [InlineData("Dec 31, 2026, 2:05 PM")]
    [InlineData(null)]
    public async Task The_head_has_the_short_id_and_the_date_of_the_commit_as_text(string? ofTheMap)
    {
        var at = new DateTimeOffset(2026, 12, 31, 14, 5, 0, TimeSpan.Zero);
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        page.Reviews.Answers["OpenStepAsync"] = args => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.Ok, FakeHistory.Moment() is var moment
            ? moment with { WorkspaceId = (int)args[0]!, ContextId = (GrayMoon.Application.Features.WorkspaceFeatureContextId)args[1]!, Commit = moment.Commit with { CommittedAt = at } } : null));

        await page.GoToCommitAsync(At() with { Moment = ofTheMap is null ? null : new() { Sha = FakeHistory.Commit, Subject = "Add things", Author = "Ada", When = ofTheMap } });
        var html = await page.WhenAsync(h => h.Contains(">old.cs<", StringComparison.Ordinal));

        var head = Regex.Match(html, "(?s)class=\"pt-2\">(.*?)branch-activity-panel__switches").Groups[1].Value;
        Assert.Matches($"(?s)<span class=\"text-truncate[^\"]*\"><bdi>Add [^/]*.*</bdi></span>\\s*<code class=\"branch-activity-panel__sha[^\"]*\">{FakeHistory.Commit[..7]}</code>", head);
        Assert.Matches($"(?s)<span class=\"text-truncate\"><bdi>Ada</bdi></span>\\s*<span class=\"flex-shrink-0[^\"]*text-nowrap\">{Regex.Escape(ofTheMap ?? at.LocalDateTime.ToString("g"))}</span>", head);
    }

    // ---- "Show the commit"

    private static readonly ViewerNews Committed = new("This file was committed", ViewerNewsKind.Committed, FakeHistory.Commit, Old);

    private static async Task PressShowCommitAsync(ChangesPageFixture page)
    {
        await page.OpenFileAsync(Work);
        await page.OnPageAsync(() => page.Viewer.OnShowCommit.InvokeAsync(Committed));
    }

    [Fact]
    public async Task Show_the_commit_waits_for_a_map_that_is_still_loading()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        page.Browser.Answer("goTo", _ => true);

        await PressShowCommitAsync(page);
        Assert.Equal(0, page.Browser.Count("goTo"));
        Assert.Empty(page.Toasts.Toasts);

        await page.OpenMapAsync();
        await page.UntilAsync(() => page.Browser.Count("goTo") == 1, "the map goes there");
        Assert.Equal([page.Ctx.RepositoryId, FakeHistory.Commit], page.Browser.Calls.Single(c => c.Name == "goTo").Args);
        await page.ReportAsync(AtNow with { OutlineVersion = "b" });
        Assert.Equal(1, page.Browser.Count("goTo"));

        await page.GoToCommitAsync();
        Assert.Equal((Old, true), Open(page));
        Assert.Empty(page.Toasts.Toasts);
    }

    /// <summary>What the person opened meanwhile counts more.</summary>
    [Fact]
    public async Task Another_file_that_is_opened_meanwhile_ends_the_wait_for_the_map()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await PressShowCommitAsync(page);

        await page.OpenFileAsync(Last);
        await page.OpenMapAsync();

        Assert.Equal(0, page.Browser.Count("goTo"));
        Assert.Equal((Last, true), Open(page));
    }

    [Fact]
    public async Task Show_the_commit_says_it_when_there_can_be_no_map()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed(Work));
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        await page.OpenListAsync();
        await page.WhenAsync(h => h.Contains($">{BranchActivityNowText.HistoryNotOpened}", StringComparison.Ordinal));

        await PressShowCommitAsync(page);

        Assert.Equal("There is no map, so the commit cannot be shown.", page.Toasts.Message);
    }

    /// <summary>The page goes there by itself when the map is ready, and nobody waits for that call.</summary>
    [Fact]
    public async Task A_map_that_fails_when_it_is_ready_is_said()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        page.Browser.Answer("goTo", _ => throw new Microsoft.JSInterop.JSException("no"));
        await PressShowCommitAsync(page);
        Assert.Empty(page.Toasts.Toasts);

        await page.OpenMapAsync();

        await page.UntilAsync(() => page.Toasts.Message == "The map did not answer. Try again.", "it is said");
        Assert.Equal((Work, true), Open(page));
    }

    /// <summary>A later arrival at the same commit is another wish, and the file stays. Without an answer nobody knows whether the commit is there.</summary>
    [Theory]
    [InlineData(false, "This commit is not on the timeline.")]
    [InlineData(null, "The map did not answer. Try again.")]
    public async Task A_commit_that_the_map_does_not_go_to_is_said_and_forgotten(bool? answer, string said)
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await page.OpenMapAsync();
        page.Browser.Answer("goTo", _ => answer);

        await PressShowCommitAsync(page);
        Assert.Equal(said, page.Toasts.Message);

        await page.GoToCommitAsync();
        Assert.Equal((Work, false), Open(page)); // neither the file of the commit, nor that of Now at the commit
    }

    [Fact]
    public async Task The_file_of_the_commit_is_not_opened_after_the_person_went_to_another_one()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await page.OpenMapAsync();
        page.Browser.Answer("goTo", _ => true);
        await PressShowCommitAsync(page);

        await page.GoToCommitAsync(At(step: 2, sha: GrayMoon.App.Tests.Activity.Rig.Sha("another")));
        await page.ReportAsync(At());

        Assert.Equal((Work, false), Open(page));
    }

    /// <summary>The page hears of a commit before the map has loaded it.</summary>
    [Fact]
    public async Task Show_the_commit_waits_for_a_map_that_does_not_have_the_commit_yet()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await page.OpenMapAsync();
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Browser.Answer("goTo", _ => loading.Task.IsCompleted);
        page.Browser.Wait = name => name == "newest" ? loading.Task : Task.CompletedTask;

        await page.OpenFileAsync(Work);
        await page.OnPageAsync(() => { _ = page.Viewer.OnShowCommit.InvokeAsync(Committed); return Task.CompletedTask; });
        Assert.Equal((1, 1), (page.Browser.Count("goTo"), page.Browser.Count("newest")));
        Assert.Empty(page.Toasts.Toasts);
        loading.SetResult();
        await page.UntilAsync(() => page.Browser.Count("goTo") == 2, "the map goes there");
        await page.GoToCommitAsync();

        Assert.Equal((Old, true), Open(page));
        Assert.Empty(page.Toasts.Toasts);
        Assert.DoesNotContain("newest", page.Browser.Limited); // the history can take longer than Blazor waits
    }

    [Fact]
    public async Task Another_file_that_is_opened_while_the_map_loads_ends_the_wish()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await page.OpenMapAsync();
        var loading = new TaskCompletionSource();
        page.Browser.Answer("goTo", _ => false);
        page.Browser.Wait = name => name == "newest" ? loading.Task : Task.CompletedTask;
        await page.OpenFileAsync(Work);
        await page.OnPageAsync(() => { _ = page.Viewer.OnShowCommit.InvokeAsync(Committed); return Task.CompletedTask; });
        Assert.Equal(1, page.Browser.Count("newest"));

        await page.OpenFileAsync(Last);
        await page.OnPageAsync(() => { loading.SetResult(); return Task.CompletedTask; });

        Assert.Equal(1, page.Browser.Count("goTo"));
        Assert.Empty(page.Toasts.Toasts);
        Assert.Equal((Last, true), Open(page));
    }

    // ---- the walk at Now

    /// <summary>There is no stop after Now, and before it only when the branch has commits.</summary>
    [Theory]
    [InlineData(Last, +1, 3, Work)]
    [InlineData(Last, +1, 0, Work)]
    [InlineData(Work, -1, 0, Last)]
    public async Task At_now_the_walk_goes_round(string open, int way, int commits, string expected)
    {
        await using var page = await OpenAsync();
        await page.OpenMapAsync(AtNow with { StepCount = commits });
        await page.OpenFileAsync(open);

        await page.CallAsync("WalkOnAsync", way);

        Assert.Equal((expected, true), Open(page));
        Assert.Equal(expected, page.Tree.SelectedRow?.FilePath);
        Assert.DoesNotContain("next()", page.Browser.Commands);
    }

    [Fact]
    public async Task Previous_at_the_first_file_goes_to_the_newest_commit()
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await page.OpenMapAsync();
        await page.OpenFileAsync(Work);

        var walk = page.CallAsync("WalkOnAsync", -1);
        await page.UntilAsync(() => page.Browser.Commands.Contains("previous()"), "the map goes back");
        await page.ReportAsync(At(step: 3));
        await walk;

        Assert.Equal((Old, true), Open(page));
    }

    /// <summary>The walk ends then, and a person who pressed a button has to know why nothing follows.</summary>
    [Theory]
    [InlineData(true, "The files of this commit are still being read. Go on when they are listed.")]
    [InlineData(false, "The map did not go on. Try again.")]
    public async Task A_walk_that_has_to_wait_too_long_for_the_next_stop_says_so_once(bool isThere, string said)
    {
        await using var page = await OpenAsync(FakeHistory.Change(Old));
        await page.OpenMapAsync();
        await page.OpenFileAsync(Work);
        var held = History(page).Hold("repo:api");

        var walk = page.CallAsync("WalkOnAsync", -1);
        await page.UntilAsync(() => page.Browser.Commands.Contains("previous()"), "the map goes back");
        if (isThere)
            await page.ReportAsync(At(step: 3));
        await walk.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(said, Assert.Single(page.Toasts.Toasts).Message);
        held.SetResult();
        Assert.Equal((Work, !isThere), Open(page)); // at the other stop it is not the file of the stop any more
    }

    /// <summary>Its first change comes after its last one.</summary>
    [Theory]
    [InlineData(+1, "goToNextChange")]
    [InlineData(-1, "goToPreviousChange")]
    public async Task A_file_that_is_alone_goes_round_in_itself(int way, string step)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed(Work));
        await page.OpenListAsync();
        await page.OpenMapAsync(AtNow with { StepCount = 0 });
        await page.OpenFileAsync(Work);
        await page.UntilAsync(() => page.ShownTexts.Count == 1, "the text");

        await page.CallAsync("StepAsync", way);

        Assert.Equal([false, true], page.Browser.Calls.Where(c => c.Name == step).Select(c => c.Args[^1]));
        Assert.Equal((Work, true), Open(page));
        Assert.Single(page.ShownTexts); // it is not read again
    }
}
