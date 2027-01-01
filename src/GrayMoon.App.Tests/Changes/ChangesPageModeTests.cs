using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components.Web;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>What the Changes page shows, and what stays when it shows something else.</summary>
[Trait("Category", "Slow")]
public sealed class ChangesPageModeTests
{
    private const string FileName = "src/a.cs";

    [Fact]
    public async Task A_clean_context_opens_with_its_activity()
    {
        await using var page = await OpenAsync();

        var html = await page.WhenAsync(ShowsActivity);

        Assert.DoesNotContain("No changes", html);
        Assert.Contains("aria-pressed=\"true\"", Button(html, "Branch Activity"));
        await page.UntilAsync(() => page.Histories.Named("EnsureWatchedAsync").Count > 0, "the histories are watched");
    }

    /// <summary>The map is the first line of the review. What waits to be committed is a number at the way to it.</summary>
    [Fact]
    public async Task A_changed_context_opens_with_its_activity_too_and_says_how_many_files_wait()
    {
        await using var page = await OpenAsync(Changed(FileName), Changed("src/b.cs"));

        var html = await page.WhenAsync(h => ShowsActivity(h) && Waiting(h).Length > 0);

        Assert.Equal("2", Waiting(html));
        Assert.Matches("title=\"Show the working changes - 2 uncommitted files\"[^>]*aria-pressed=\"true\"", Button(html, "Branch Activity"));
        Assert.Empty(Remembered(page));
        await page.UntilAsync(() => page.Histories.Named("EnsureWatchedAsync").Count > 0, "the histories are watched");
    }

    [Theory]
    [InlineData("ExplicitWorking", true, true)]
    [InlineData("ExplicitWorking", false, true)]
    [InlineData("Auto", false, false)]
    [InlineData("ExplicitActivity", false, false)] // stored by an earlier version
    public async Task What_the_person_chose_before_wins(string intent, bool isClean, bool isList)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: isClean ? [] : [Changed(FileName)]);
        page.Remember(_ => intent);
        await page.OpenAsync();
        Func<string, bool> chosen = isList ? ShowsWorking : ShowsActivity;

        await page.WhenAsync(chosen);
        await page.UntilAsync(() => page.Field<BranchActivityStatus?>("_activityStatus") is not null, "the state");
        Assert.True(chosen(await page.Renderer.HtmlAsync()));
    }

    [Fact]
    public async Task No_view_is_shown_before_it_is_known_which_one_belongs_to_the_context()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        var held = page.Hold();
        page.Browser.Wait = name => name == "grayMoonActivity.host.remembered" ? held.Task : Task.CompletedTask;
        var opening = page.OpenAsync();
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.remembered") == 1 && page.Field<object?>("_view") is not null, "the page has its data");

        Assert.DoesNotContain("No changes", await page.Renderer.HtmlAsync());
        Assert.Equal(0, page.Maps);

        held.SetResult();
        await opening;
        await page.WhenAsync(ShowsActivity);
    }

    [Fact]
    public async Task The_page_opens_when_the_browser_remembers_nothing_readable()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.Browser.Failures["grayMoonActivity.host.remembered"] = new Microsoft.JSInterop.JSException("no storage");
        await page.OpenAsync();

        await page.WhenAsync(ShowsActivity);
    }

    /// <summary>The assumption a4-filter-box-group: toggle and Refresh are segments of the group with the filter box.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_toggle_and_refresh_are_in_the_group_with_the_filter_box(bool isActivity)
    {
        await using var page = await (isActivity ? OpenAsync(Changed(FileName)) : OpenListAsync(Changed(FileName)));
        var html = await page.WhenAsync(isActivity ? ShowsActivity : ShowsWorking);

        var group = html[html.IndexOf("workspace-context-search__field", StringComparison.Ordinal)..];
        group = group[..group.IndexOf("</div>", group.IndexOf("aria-label=\"Refresh\"", StringComparison.Ordinal), StringComparison.Ordinal)];
        Assert.Matches("(?s)filter-search-wrap.*aria-label=\"Branch Activity\".*aria-label=\"Refresh\"", group);
        Assert.Single(Regex.Matches(html, "aria-label=\"Refresh\""));
        Assert.DoesNotContain(">Refresh<", Regex.Replace(html, "\\s+", ""));
    }

    [Fact]
    public async Task Away_and_back_loses_nothing_of_the_working_changes()
    {
        await using var page = await OpenListAsync(Changed(FileName), Changed("src/b.cs"));
        var row = page.Tree.Rows.Single(r => r.FilePath == FileName);
        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(row, false, false)));
        await page.CallAsync("OnWorkspaceCommitMessageInput", new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "half a mess" });
        await page.TypeInSearchAsync("a.cs");
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the diff");
        page.Browser.Forget();

        await page.ToggleAsync();
        var activity = await page.WhenAsync(ShowsActivity);
        Assert.DoesNotContain("id=\"git-changes-splitter\"", activity); // the map has a splitter of its own
        await page.ToggleAsync();

        var html = await page.WhenAsync(ShowsWorking);
        Assert.Contains("half a mess</textarea>", html);
        Assert.Contains("value=\"a.cs\"", html);
        Assert.Equal(FileName, page.Tree.SelectedRow?.FilePath);
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the diff in the new viewer");
        Assert.Single(page.Worker.Named("GetDiffAsync"));
        Assert.DoesNotContain("git-changes-activity", html);
    }

    /// <summary>
    /// The page opens with a remembered file while the history is shown, so its difference waits for Working Changes. The file
    /// tree can be read again before that, and the difference must still be read then.
    /// </summary>
    [Theory]
    [InlineData("activity", 0)]
    [InlineData("activity", 1)]
    [InlineData("activity", 2)]
    [InlineData("review", 1)]
    public async Task A_remembered_file_gets_its_difference_however_often_the_tree_was_read_before(string from, int reads)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed(FileName));
        page.Get<WorkspaceGitChangesSelectionMemory>().Set(page.Ctx.WorkspaceId, page.Workspace, new(page.Ctx.WorkspaceRepositoryId, FileName, false));
        page.Remember(_ => "ExplicitActivity");
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        if (from == "review")
            await page.ReviewAsync();
        await page.UntilAsync(() => page.Field<GitChangesTreeRow?>("_selectedRow") is not null, "the file is selected");
        for (var i = 0; i < reads; i++)
            await page.CallAsync("LoadAsync");
        Assert.Empty(page.Worker.Named("GetDiffAsync"));

        await page.ToggleAsync();

        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference");
        Assert.DoesNotContain("Loading diff", await page.WhenAsync(h => !h.Contains("Loading diff")));
        Assert.Single(page.Worker.Named("GetDiffAsync"));
    }

    [Fact]
    public async Task The_choice_is_stored_and_the_histories_are_left_alone_in_working_changes()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.UntilAsync(() => page.Field<BranchActivityStatus?>("_activityStatus") is not null, "the state");
        Assert.Empty(page.Histories.Named("EnsureWatchedAsync"));
        Assert.Equal(0, page.Maps);

        await page.ToggleAsync();
        await page.UntilAsync(() => page.Histories.Named("EnsureWatchedAsync").Count == 1, "watched");
        await page.ToggleAsync();

        Assert.Equal(["Auto", "ExplicitWorking"], Remembered(page));
        Assert.Single(page.Histories.Named("EnsureWatchedAsync"));
    }

    [Fact]
    public async Task Each_view_searches_with_its_own_text()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.TypeInSearchAsync("working");

        await page.ToggleAsync();
        await page.WhenAsync(h => ShowsActivity(h) && !h.Contains("value=\"working\""));
        await page.TypeInSearchAsync("map");
        Assert.Equal("map", page.Map.SearchText);
        await page.OnPageAsync(() => page.Map.OnSearchChanged.InvokeAsync(new BranchActivitySearch("map", 4, 1, [])));
        Assert.Contains("2 of 4", await page.Renderer.HtmlAsync());

        await page.ReviewAsync();
        await page.TypeInSearchAsync("review");
        Assert.Equal("review", page.Review.FilterQuery);
        Assert.Equal("map", page.Map.SearchText);

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");
        Assert.Equal("map", page.Header.FilterQuery);
        await page.ToggleAsync();
        Assert.Equal("working", page.Header.FilterQuery);
    }

    /// <summary>The two buttons of the list walk the files of the map, each with its own end.</summary>
    [Fact]
    public async Task The_map_has_next_and_previous_file_in_the_header()
    {
        await using var page = await OpenAsync(Changed(FileName));
        static string Button(string html, string label) => System.Text.RegularExpressions.Regex.Match(html, $"<button[^>]*aria-label=\"{label}\"[^>]*>").Value;
        var html = await page.Renderer.HtmlAsync();
        Assert.Matches("title=\"Next file \\(Alt\\+Down\\)\".*disabled", Button(html, "Next file"));
        Assert.Matches("title=\"Previous file \\(Alt\\+Up\\)\".*disabled", Button(html, "Previous file"));
        Assert.Equal("", Button(html, "Next change"));

        await page.OnPageAsync(() => page.Map.OnFileStepsChanged.InvokeAsync(new BranchActivityFileSteps(CanNext: true, CanPrevious: false)));
        html = await page.Renderer.HtmlAsync();
        Assert.DoesNotContain("disabled", Button(html, "Next file"));
        // Not disabled: it would lose the focus at the end of the way.
        Assert.Contains("aria-disabled=\"true\"", Button(html, "Previous file"));
        Assert.DoesNotContain(" disabled=", Button(html, "Previous file"));
        Assert.DoesNotMatch(" disabled[ >]", Button(html, "Previous file").Replace("disabled\"", "", StringComparison.Ordinal));

        // The list has its own.
        await page.ToggleAsync();
        html = await page.WhenAsync(h => !ShowsActivity(h));
        Assert.DoesNotContain("disabled", Button(html, "Next change"));
        Assert.Equal("", Button(html, "Next file"));
    }

    [Fact]
    public async Task Escape_clears_the_search_of_the_map()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.TypeInSearchAsync("map");

        await page.OnPageAsync(() => page.Header.OnFilterKeyDown.InvokeAsync(new KeyboardEventArgs { Key = "Escape" }));

        Assert.Equal("", page.Map.SearchText);
    }

    /// <summary>As in the filter box of every page. The page stays where it is, and what is remembered is cleared too.</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("review")]
    public async Task Escape_clears_the_search_of_the_list_and_of_a_review(string view)
    {
        await using var page = await OpenAsync(Changed(FileName));
        await page.WhenAsync(ShowsActivity);
        Func<string, bool> shown = view == "list" ? ShowsWorking : ShowsReview;
        await (view == "list" ? page.ToggleAsync() : page.ReviewAsync());
        await page.WhenAsync(shown);
        await page.TypeInSearchAsync("cs");

        await page.OnPageAsync(() => page.Header.OnFilterKeyDown.InvokeAsync(new KeyboardEventArgs { Key = "Escape" }));

        Assert.Equal("", page.Header.FilterQuery);
        Assert.True(shown(await page.Renderer.HtmlAsync()));
        var visit = page.Get<GrayMoon.App.Services.GitChanges.WorkspaceGitChangesSelectionMemory>().Of(page.Ctx.WorkspaceId, page.Workspace);
        Assert.Equal("", view == "list" ? visit.ListSearch : visit.Review!.Search);
    }

    [Fact]
    public async Task A_review_ends_at_the_same_map()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);

        await page.ReviewAsync(new BranchActivityReview { Generation = "g", StepIndex = 3, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit, Path = "a.md", Comparison = "branch" });

        var html = await page.Renderer.HtmlAsync();
        Assert.True(ShowsReview(html));
        Assert.Contains("git-changes-activity\" style=\"display:none\"", html);
        Assert.False(page.Map.IsShown);
        // The way to the working changes, as in Activity.
        Assert.Matches("title=\"Show the working changes\"[^>]*aria-pressed=\"true\"", Button(html, "Branch Activity"));
        Assert.Equal(["g", 3], page.Reviews.Named("OpenStepAsync")[0][2..4]);
        Assert.Equal(new HistoricalFileKey(FakeHistory.ApiId, "a.md"), page.Review.InitialFile);
        Assert.Equal(HistoricalComparison.BranchToHere, page.Review.Comparison);

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");

        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.True(page.Map.IsShown);
        Assert.Equal(1, page.Maps);
    }

    /// <summary>A double click on a file of the map. The comparison comes with it and is for this review only.</summary>
    [Theory]
    [InlineData("commit", "src/deep/f350.cs")]
    [InlineData("branch", "src/deep/f350.cs")]
    [InlineData("branch", "gone.cs")]
    public async Task A_review_of_a_file_opens_at_the_file_with_its_comparison_and_stores_nothing(string comparison, string path)
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        var history = new FakeHistory().Changed(FakeHistory.ApiRange, [.. Enumerable.Range(0, 400).Select(i => FakeHistory.Change($"src/deep/f{i}.cs"))]);
        page.Reviews.Answers["GetChangeTreeAsync"] = args => history.GetChangeTreeAsync((HistoricalMoment)args[0]!, (HistoricalComparison)args[1]!, (IReadOnlyList<int>?)args[2], (CancellationToken)args[3]!);
        page.Reviews.Answers["GetFileDiffAsync"] = _ => Task.FromResult(new HistoricalAnswer<GrayMoon.Common.Git.GitRevisionFileDiff>(HistoricalOutcome.Failed, Error: "not here"));
        page.Browser.Forget();

        await page.ReviewAsync(new BranchActivityReview { Generation = "g", StepIndex = 3, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit, Path = path, Comparison = comparison });

        await page.WhenAsync(h => ShowsReview(h) && h.Contains("400 files"));
        Assert.Equal(comparison == "branch" ? HistoricalComparison.BranchToHere : HistoricalComparison.ThisCommit, page.Review.Comparison);
        if (path == "gone.cs")
        {
            Assert.Null(page.Tree.SelectedRow);
            Assert.Empty(page.Reviews.Named("GetFileDiffAsync"));
        }
        else
        {
            var shown = await page.WhenAsync(h => System.Text.RegularExpressions.Regex.IsMatch(h, "data-scroll-row=\"\\d+:"));
            Assert.Equal(path, page.Tree.SelectedRow?.FilePath);
            // It comes into view, and its rows are there in the same render.
            Assert.Equal(path, page.Tree.Rows.ElementAt(int.Parse(System.Text.RegularExpressions.Regex.Match(shown, "data-scroll-row=\"\\d+:(\\d+):28\"").Groups[1].Value) / 28).FilePath);
            Assert.Contains("git-changes-tree__row--selected", shown);
            Assert.Contains(page.Tree.Rows, r => r.FilePath == path); // a repository with so many files is closed otherwise
            Assert.Equal(path, ((HistoricalFile)Assert.Single(page.Reviews.Named("GetFileDiffAsync"))[1]!).Change.Path);
        }

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");
        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.Equal(1, page.Maps); // it was never gone, so the file is selected as before
        Assert.Empty(Remembered(page).Where(intent => intent is null)); // that is how a comparison is stored
        await page.ReviewAsync(new BranchActivityReview { Generation = "g", StepIndex = 3, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit, Comparison = "commit" });
        Assert.Equal(HistoricalComparison.ThisCommit, page.Review.Comparison);
        Assert.Null(page.Review.InitialFile);
    }

    /// <summary>The line beside "Changes" is the one of Working Changes, from the same markup.</summary>
    [Fact]
    public async Task The_header_of_a_review_is_the_one_of_working_changes_with_the_commit()
    {
        static string Summary(string html) => Regex.Match(html, "<div class=\"text-muted mb-0 workspace-repos-subtitle git-changes-header__summary\">(.*?)</div>", RegexOptions.Singleline).Groups[1].Value;
        static string Letters(string html) => string.Join('|', Regex.Matches(Summary(html), "<span class=\"[^\"]*--active\" title=\"[^\"]*\">\\s*<span class=\"git-changes-tree__status[^>]*>.*?</span>.*?</span>", RegexOptions.Singleline).Select(m => Regex.Replace(m.Value, "\\s+", " ")));
        await using var page = await OpenListAsync(Changed("a.cs"), Changed("b.cs"));
        var working = await page.WhenAsync(h => ShowsWorking(h) && h.Contains("title=\"Modified\""));
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        page.Reviews.Answers["GetChangeTreeAsync"] = args => new FakeHistory().Changed(FakeHistory.ApiRange, FakeHistory.Change("x.cs"), FakeHistory.Change("y.cs"))
            .GetChangeTreeAsync((HistoricalMoment)args[0]!, (HistoricalComparison)args[1]!, (IReadOnlyList<int>?)args[2], (CancellationToken)args[3]!);

        await page.ReviewAsync();
        var review = await page.WhenAsync(h => ShowsReview(h) && h.Contains("title=\"Modified\""));

        Assert.NotEqual("", Letters(working));
        Assert.Equal(Letters(working), Letters(review));
        Assert.Matches("workspace-subtitle-name\">[^<]+</span>\\s*<span class=\"git-changes-header__summary-item\">\\s*1 of 1 repository", Summary(review));
        Assert.Contains(FakeHistory.Commit[..7] + "</code>", Summary(review));
        Assert.DoesNotContain("staged", Summary(review));
        Assert.DoesNotContain("\u00B7", Summary(review));

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");
        await page.ToggleAsync();
        Assert.Equal(Summary(working), Summary(await page.WhenAsync(ShowsWorking)));
    }

    /// <summary>From the map to the file, a save, the text of it, the commit and back. Nothing of it changes a repository.</summary>
    [Fact]
    public async Task An_uncommitted_file_is_reviewed_until_it_is_committed()
    {
        await using var page = await OpenAsync(Changed(FileName), Changed("src/b.cs"));
        await page.WhenAsync(ShowsActivity);
        var text = "one";
        page.Worker.Answers["GetDiffAsync"] = args => Task.FromResult(new GitChangesDiffResult
        {
            Success = true, Diff = new() { Path = (string)args[4]!, Comparison = (GrayMoon.Common.Git.GitDiffComparison)args[5]!, State = GrayMoon.Common.Git.GitDiffContentState.Normal, OriginalContent = "before", ModifiedContent = text },
        });

        await page.ReviewAsync(new BranchActivityReview { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = FileName });
        var html = await page.WhenAsync(h => ShowsReview(h) && h.Contains("Not committed yet."));
        await page.UntilAsync(() => page.Browser.Count("setDiff") == 1, "the file");
        Assert.Contains("Uncommitted in graymoon-api", html);
        Assert.Equal(FileName, page.Tree.SelectedRow?.FilePath);
        Assert.Equal(GrayMoon.Common.Git.GitDiffComparison.WorkingTree, page.Worker.Named("GetDiffAsync")[0][5]);
        Assert.Empty(page.Reviews.Named("OpenSideCommitAsync"));

        text = "two";
        await page.ScanAsync(files: [Changed(FileName) with { Stamp = new(2, 2) }, Changed("src/b.cs")]);
        await page.WhenAsync(h => h.Contains("This file changed."));
        Assert.Equal(1, page.Browser.Count("setDiff"));
        await page.Renderer.ClickAsync("Refresh");
        Assert.Equal(2, page.Browser.Count("setDiff"));

        // The history is another one now. Whether the moment is still on the branch is a question about commits.
        await page.RewriteHistoryAsync();
        await page.WhenKnownAsync(s => s.Repositories[0].TipSha is not null, "the history");
        Assert.Empty(page.Reviews.Named("IsOnBranchAsync"));
        page.Reviews.Answers["OpenCommitAsync"] = _ => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.Ok, FakeHistory.Moment()));
        await page.OnPageAsync(() => page.Review.OnReviewCommit.InvokeAsync(new(page.Ctx.RepositoryId, FakeHistory.Commit, FileName)));
        html = await page.WhenAsync(h => h.Contains(FakeHistory.Commit[..7] + "</code>"));
        Assert.DoesNotContain("git-changes-uncommitted", html);
        Assert.Equal(new HistoricalFileKey(page.Ctx.RepositoryId, FileName), page.Review.InitialFile);

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");
        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.Empty(page.Mutations);
    }

    [Fact]
    public async Task Too_many_files_while_one_is_reviewed_take_nothing_away()
    {
        await using var page = await OpenAsync(Changed(FileName));
        await page.WhenAsync(ShowsActivity);
        await page.ReviewAsync(new BranchActivityReview { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = FileName });
        await page.WhenAsync(h => h.Contains("Not committed yet."));

        await page.ScanAsync(files: [Changed(FileName), .. Enumerable.Range(0, PendingFiles.MostPerRepository).Select(i => Changed($"{i}.cs"))]);

        await page.WhenAsync(h => h.Contains("graymoon-api: It has too many uncommitted files to list them here. What is shown can be out of date."));
        Assert.Equal(FileName, page.Tree.SelectedRow?.FilePath);
        await page.ScanAsync(files: [Changed(FileName)]);
        await page.WhenAsync(h => h.Contains("Not committed yet."));
    }

    /// <summary>The person went to another Feature while a moment was opened. It is not shown there, and nothing is said of it.</summary>
    [Theory]
    [InlineData("OpenStepAsync", false)]
    [InlineData("OpenStepAsync", true)]
    [InlineData("OpenCommitAsync", false)]
    [InlineData("OpenCommitAsync", true)]
    public async Task A_moment_that_comes_after_another_Feature_was_chosen_opens_nothing(string way, bool fails)
    {
        await using var page = await OpenAsync(Changed(FileName));
        await page.WhenAsync(ShowsActivity);
        var feature = await page.AddFeatureAsync("other");
        var held = page.Hold<HistoricalAnswer<HistoricalMoment>>();
        page.Reviews.Answers[way] = _ => held.Task;
        Task opening;
        if (way == "OpenStepAsync")
        {
            opening = page.ReviewAsync();
        }
        else
        {
            await page.ReviewAsync(new BranchActivityReview { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = FileName });
            opening = page.OnPageAsync(() => page.Review.OnReviewCommit.InvokeAsync(new(page.Ctx.RepositoryId, FakeHistory.Commit, FileName)));
        }

        await page.UntilAsync(() => page.Reviews.Named(way).Count == 1, "the question");
        await page.ChooseAsync(feature);
        await page.WhenAsync(ShowsActivity);
        if (fails)
            held.SetException(new InvalidOperationException("The database is busy."));
        else
            held.SetResult(new(HistoricalOutcome.Ok, FakeHistory.Moment()));
        await opening;

        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.Null(page.Field<HistoricalMoment?>("_moment"));
        Assert.Empty(page.Toasts.Toasts);
    }

    [Fact]
    public async Task Uncommitted_files_of_a_repository_that_left_are_not_opened()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);

        await page.ReviewAsync(new BranchActivityReview { RepositoryId = 9999, IsUncommitted = true, Path = FileName });

        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.Contains("no such repository", page.Toasts.Message);
    }

    [Fact]
    public async Task A_commit_beside_the_line_is_opened_by_its_id()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);

        await page.ReviewAsync(new BranchActivityReview { RepositoryId = FakeHistory.ApiId, Sha = "abc" });

        Assert.Equal([FakeHistory.ApiId, "abc"], page.Reviews.Named("OpenSideCommitAsync")[0][2..4]);
        Assert.True(ShowsReview(await page.Renderer.HtmlAsync()));
    }

    [Fact]
    public async Task A_moment_that_is_gone_is_not_opened_and_the_reason_is_said()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        page.Reviews.Answers["OpenStepAsync"] = _ => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.GenerationGone));

        await page.ReviewAsync();

        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.Contains("history changed", page.Toasts.Message);
    }

    /// <summary>The Worker was away when the moment was read and is there again when that is said.</summary>
    [Theory]
    [InlineData(HistoricalOutcome.WorkerUnavailable, null)]
    [InlineData(HistoricalOutcome.WorkerUnavailable, "Worker not connected.")]
    [InlineData(HistoricalOutcome.Failed, "Worker not connected.")]
    [InlineData(HistoricalOutcome.Failed, null)]
    public async Task A_moment_that_could_not_be_read_is_always_said(HistoricalOutcome outcome, string? error)
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        page.Reviews.Answers["OpenStepAsync"] = _ => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(outcome, Error: error));

        await page.ReviewAsync();

        Assert.Single(page.Toasts.Toasts);
    }

    /// <summary>A moment is still being opened, and the person asks for one on the map of another context. Theirs opens, and the end of the first does not count for it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_moment_is_opened_while_one_of_the_context_before_is_still_read(bool isBackAgain)
    {
        await using var page = await OpenAsync(Changed(FileName));
        await page.WhenAsync(ShowsActivity);
        var feature = await page.AddFeatureAsync("other");
        var (first, second) = (page.Hold<HistoricalAnswer<HistoricalMoment>>(), page.Hold<HistoricalAnswer<HistoricalMoment>>());
        var asked = 0;
        page.Reviews.Answers["OpenStepAsync"] = _ => (asked++ == 0 ? first : second).Task;
        var before = page.ReviewAsync();
        await page.ChooseAsync(feature);
        await page.WhenAsync(ShowsActivity);
        if (isBackAgain)
        {
            await page.ChooseAsync(page.Workspace);
            await page.WhenAsync(ShowsActivity);
        }

        var now = page.ReviewAsync();
        await page.OnPageAsync(() => Task.CompletedTask); // the page can be busy; it asks in its turn before this one
        Assert.Equal(2, asked);
        first.SetResult(new(HistoricalOutcome.Ok, FakeHistory.Moment()));
        await before;
        Assert.Null(page.Field<HistoricalMoment?>("_moment"));
        await page.ReviewAsync(); // one is on its way
        Assert.Equal(2, asked);

        var moment = FakeHistory.Moment();
        second.SetResult(new(HistoricalOutcome.Ok, moment));
        await now;
        Assert.Same(moment, page.Field<HistoricalMoment?>("_moment"));
    }

    /// <summary>"Show the commit" was pressed, and the person went to another Feature and came back to the same review. It stays what it was.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_that_comes_after_the_person_went_away_and_back_does_not_take_the_review(bool fails)
    {
        await using var page = await OpenAsync(Changed(FileName));
        await page.WhenAsync(ShowsActivity);
        var feature = await page.AddFeatureAsync("other");
        await page.ReviewAsync(new BranchActivityReview { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = FileName });
        await page.WhenAsync(ShowsReview);
        var held = page.Hold<HistoricalAnswer<HistoricalMoment>>();
        page.Reviews.Answers["OpenCommitAsync"] = _ => held.Task;
        var opening = page.OnPageAsync(() => page.Review.OnReviewCommit.InvokeAsync(new(page.Ctx.RepositoryId, FakeHistory.Commit, FileName)));
        await page.ChooseAsync(feature);
        await page.WhenAsync(ShowsActivity);
        await page.ChooseAsync(page.Workspace);
        await page.WhenAsync(ShowsReview);

        if (fails)
            held.SetException(new InvalidOperationException("The database is busy."));
        else
            held.SetResult(new(HistoricalOutcome.Ok, FakeHistory.Moment()));
        await opening;

        Assert.True(page.Field<HistoricalMoment?>("_moment")!.IsUncommitted);
        Assert.Empty(page.Toasts.Toasts);
    }

    [Fact]
    public async Task Review_on_the_map_does_not_wait_for_a_commit_that_was_asked_for_before()
    {
        await using var page = await OpenAsync(Changed(FileName));
        await page.WhenAsync(ShowsActivity);
        await page.ReviewAsync(new BranchActivityReview { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = FileName });
        await page.WhenAsync(ShowsReview);
        var held = page.Hold<HistoricalAnswer<HistoricalMoment>>();
        page.Reviews.Answers["OpenCommitAsync"] = _ => held.Task;
        var opening = page.OnPageAsync(() => page.Review.OnReviewCommit.InvokeAsync(new(page.Ctx.RepositoryId, FakeHistory.Commit, FileName)));
        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");
        var moment = FakeHistory.Moment();
        page.Reviews.Answers["OpenStepAsync"] = _ => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.Ok, moment));

        await page.ReviewAsync();
        Assert.Same(moment, page.Field<HistoricalMoment?>("_moment"));
        held.SetResult(new(HistoricalOutcome.Ok, FakeHistory.Moment()));
        await opening;
        Assert.Same(moment, page.Field<HistoricalMoment?>("_moment"));
    }

    /// <summary>
    /// The map stores what was seen last and says it while it ends. In the list the page goes on, and its bridge hears it. A page that ends has closed the
    /// bridge before its map ends: nobody hears it, and the next page reads what is stored.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_was_seen_last_is_known_after_the_map_ended(bool isPageGone)
    {
        await using var page = await ChangesPageFixture.CreateAsync();
        var memory = page.KeepInBrowser();
        await page.ScanAsync(files: Changed(FileName));
        await page.OpenAsync();
        if (!ShowsActivity(await page.WhenAsync(h => ShowsActivity(h) || ShowsWorking(h))))
            await page.ToggleAsync();
        await page.UntilAsync(() => page.Browser.Count("load") > 0 || page.Browser.Count("grayMoonActivity.host.mount") > 0, "the map");
        var map = page.Map;
        bool? isHeard = null;
        page.Browser.Answer("dispose", _ =>
        {
            memory.Of(page.Workspace.Value)["lastSeen"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["repositoryId"] = page.Ctx.RepositoryId, ["sha"] = "seen" });
            map.OnLastSeen(0, [new(page.Ctx.RepositoryId, "seen", null)]);
            isHeard = page.LastSeen == "seen";
            return null;
        });
        Assert.Null(page.LastSeen);

        await (isPageGone ? page.ReplacePageAsync() : page.ToggleAsync());

        await page.UntilAsync(() => page.LastSeen == "seen", "what was seen last");
        Assert.Equal(!isPageGone, isHeard);
    }

    [Fact]
    public async Task An_answer_about_a_moment_that_comes_after_the_person_left_opens_nothing()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.ToggleAsync();
        var held = page.Hold<HistoricalAnswer<HistoricalMoment>>();
        page.Reviews.Answers["OpenStepAsync"] = _ => held.Task;
        var review = page.ReviewAsync();

        await page.ToggleAsync();
        held.SetResult(new(HistoricalOutcome.Ok, FakeHistory.Moment()));
        await review;

        Assert.True(ShowsWorking(await page.Renderer.HtmlAsync()));
    }

    [Fact]
    public async Task Working_changes_leaves_the_review_for_the_changes()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.ToggleAsync();
        await page.ReviewAsync();

        await page.ToggleAsync();

        var html = await page.WhenAsync(ShowsWorking);
        Assert.False(ShowsReview(html));
        Assert.DoesNotContain("git-changes-activity", html);
    }

    // The working changes beside the map.

    /// <summary>The map is at now and shows what is not committed, and the panel lists the files.</summary>
    private static async Task<ChangesPageFixture> OpenOutlineAsync(params GitChangeEntry[] files)
    {
        var page = await OpenAsync(files);
        page.Browser.Answer("visit", _ => true);
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") > 0, "the map");
        await SelectedOnMapAsync(page, null);
        await page.Renderer.ClickAsync("Outline");
        await page.WhenAsync(h => h.Contains("git-changes-tree__row--section"));
        return page;
    }

    /// <summary>The map reports what is selected on it.</summary>
    private static Task SelectedOnMapAsync(ChangesPageFixture page, string? path) => page.OnPageAsync(() => page.Map.OnReport(0, new BranchActivityReport
    {
        Phase = BranchActivityPhase.Open, RepositoryCount = 1, OutlineVersion = "a", IsInspectorOpen = true, IsNow = true, HasUncommitted = true, OpensChanges = true, Overview = new() { Totals = [0, 0, 0, 0, 0, 0] },
        Selection = path is null ? null : new() { Kind = BranchActivityNodeKind.File, RepositoryId = page.Ctx.RepositoryId, Path = path, Title = path },
    }));

    private static Task PressAsync(ChangesPageFixture page, string path, bool isStaged) =>
        page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == path && r.IsStagedSection == isStaged), false, false)));

    private static Task ShowChangesAsync(ChangesPageFixture page, string? path) => page.OnPageAsync(() => page.Map.OnChanges(0, new(path is null ? null : page.Ctx.RepositoryId, path)));

    /// <summary>The same sections, rows and letters as in the list, and nothing that changes a file.</summary>
    [Fact]
    public async Task The_outline_of_the_map_is_the_tree_of_the_changes_without_its_actions()
    {
        await using var page = await OpenOutlineAsync(Staged("src/s.cs"), Changed(FileName), new() { Path = "src/new.cs", IndexChange = GitChangeKind.None, WorktreeChange = GitChangeKind.Untracked });
        static List<string> RowsOf(ChangesPageFixture page) => page.Tree.Rows.Select(r => $"{r.Kind} {r.Label} {r.Depth} {r.Count} {r.IsStagedSection}").ToList();
        var html = await page.Renderer.HtmlAsync();
        var beside = RowsOf(page);

        Assert.True(page.Tree.IsReadOnly);
        Assert.Equal(["STAGED", "CHANGED"], page.Tree.Rows.Where(r => r.Kind == GitChangesTreeRowKind.Section).Select(r => r.Label.ToUpperInvariant()));
        Assert.Matches("git-changes-tree__status--added\" title=\"New file\">\\s*A\\s*<", html);
        Assert.Matches("git-changes-tree__status--modified\" title=\"Modified\">\\s*M\\s*<", html);
        Assert.Contains("<span class=\"git-changes-tree__detail\">2 files</span>", html);
        // Every row has a copy button, and no other one that acts on it.
        var actions = Regex.Matches(html, "<button[^>]*class=\"git-changes-tree__action-btn[^>]*>").Select(m => m.Value).ToList();
        Assert.NotEmpty(actions);
        Assert.All(actions, button => Assert.Matches("title=\"Copy (path|all paths)\"", button));
        Assert.DoesNotContain(">Changes</button>", html); // the button of the map in the header leads there

        await page.ToggleAsync();
        await page.WhenAsync(ShowsWorking);
        Assert.False(page.Tree.IsReadOnly);
        Assert.Equal(beside, RowsOf(page));
    }

    [Fact]
    public async Task A_file_that_is_pressed_beside_the_map_is_selected_there_and_changes_opens_it()
    {
        await using var page = await OpenOutlineAsync(Changed(FileName), Changed("src/b.cs"));
        page.Browser.Forget();

        await PressAsync(page, "src/b.cs", isStaged: false);
        Assert.Equal($"visit({page.Ctx.RepositoryId}, \"src/b.cs\")", Assert.Single(page.Browser.Commands, c => c.StartsWith("visit", StringComparison.Ordinal)));
        await SelectedOnMapAsync(page, "src/b.cs");
        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.Equal("src/b.cs", page.Tree.SelectedRow?.FilePath);
        Assert.Empty(page.Worker.Named("GetDiffAsync"));

        await ShowChangesAsync(page, "src/b.cs");
        await page.WhenAsync(ShowsWorking);
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference");
        Assert.Equal("src/b.cs", page.Tree.SelectedRow?.FilePath);
        Assert.Single(page.Worker.Named("GetDiffAsync"));
        Assert.Equal("ExplicitWorking", Remembered(page)[^1]);
    }

    /// <summary>The map has one mark for a file that is staged and changed again. The row that was pressed says which of the two differences is meant.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_in_both_sections_opens_from_the_one_that_was_pressed(bool isStaged)
    {
        await using var page = await OpenOutlineAsync(new GitChangeEntry { Path = FileName, IndexChange = GitChangeKind.Modified, WorktreeChange = GitChangeKind.Modified });
        await PressAsync(page, FileName, isStaged);
        await SelectedOnMapAsync(page, FileName);
        Assert.Equal(isStaged, page.Tree.SelectedRow?.IsStagedSection);

        await ShowChangesAsync(page, FileName);
        await page.WhenAsync(ShowsWorking);
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference");
        Assert.Equal((FileName, isStaged), (page.Tree.SelectedRow?.FilePath, page.Tree.SelectedRow!.IsStagedSection));
    }

    [Fact]
    public async Task Changes_without_a_selected_file_opens_the_list_without_one()
    {
        await using var page = await OpenOutlineAsync(Changed(FileName));
        await ShowChangesAsync(page, null);
        await page.WhenAsync(ShowsWorking);
        Assert.Null(page.Tree.SelectedRow);
        Assert.Empty(page.Worker.Named("GetDiffAsync"));
    }

    /// <summary>The icon of a file beside the map is the short way to its difference, of the section that it was pressed in.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_icon_of_a_file_beside_the_map_opens_it_in_the_list(bool isStaged)
    {
        await using var page = await OpenOutlineAsync(new GitChangeEntry { Path = FileName, IndexChange = GitChangeKind.Modified, WorktreeChange = GitChangeKind.Modified });

        await page.OnPageAsync(() => page.Tree.OnShowOnMap.InvokeAsync(page.Tree.Rows.Single(r => r.FilePath == FileName && r.IsStagedSection == isStaged)));

        await page.WhenAsync(ShowsWorking);
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference");
        Assert.Equal((FileName, isStaged), (page.Tree.SelectedRow?.FilePath, page.Tree.SelectedRow!.IsStagedSection));
    }

    /// <summary>Too many new files of one folder have no mark. The person hears that, and the button opens the file all the same.</summary>
    [Fact]
    public async Task A_file_without_a_place_on_the_map_can_be_opened_too()
    {
        await using var page = await OpenOutlineAsync(Changed(FileName));
        page.Browser.Answer("visit", _ => false);
        await PressAsync(page, FileName, isStaged: false);
        await page.UntilAsync(() => page.Toasts.Toasts.Count > 0, "the message");
        Assert.StartsWith("a.cs has no place on the map", Assert.Single(page.Toasts.Toasts).Message);
        Assert.Equal(FileName, page.Tree.SelectedRow?.FilePath);

        await ShowChangesAsync(page, null);
        await page.WhenAsync(ShowsWorking);
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference");
        Assert.Equal(FileName, page.Tree.SelectedRow?.FilePath);
    }

    /// <summary>A file that is selected on the map is in the tree, also when the person closed what it is in.</summary>
    [Fact]
    public async Task A_file_that_is_selected_on_the_map_comes_into_the_tree()
    {
        await using var page = await OpenOutlineAsync(Changed(FileName));
        await page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(page.Tree.Rows.First(r => r.Kind == GitChangesTreeRowKind.Repository)));
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == FileName);

        await SelectedOnMapAsync(page, FileName);

        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == FileName, "the row");
    }

    /// <summary>The page opens with the map, whose search leaves out the file that was open in the list. The list has it all the same, unless another one is asked for.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_search_of_the_map_does_not_forget_the_file_of_the_list(bool isOtherAsked)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: [Changed(FileName), Changed("src/b.cs")]);
        var memory = page.Get<WorkspaceGitChangesSelectionMemory>();
        memory.Set(page.Ctx.WorkspaceId, page.Workspace, new(page.Ctx.WorkspaceRepositoryId, FileName, false));
        memory.Change(page.Ctx.WorkspaceId, page.Workspace, v => v with { MapSearch = "b.cs" });
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Field<bool>("_isRestoreOwed"), "the file is left out");

        if (isOtherAsked)
            await ShowChangesAsync(page, "src/b.cs");
        else
            await page.ToggleAsync(); // the map is not open yet: it does not say what is selected

        await page.WhenAsync(ShowsWorking);
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference");
        Assert.Equal(isOtherAsked ? "src/b.cs" : FileName, page.Tree.SelectedRow?.FilePath);
        Assert.Single(page.Worker.Named("GetDiffAsync"));
    }

    /// <summary>The map shows a renamed file at its old place too. The tree has one row for it.</summary>
    [Fact]
    public async Task The_old_place_of_a_renamed_file_is_its_one_row()
    {
        await using var page = await OpenOutlineAsync(new GitChangeEntry { Path = "src/after.cs", OriginalPath = "src/before.cs", IndexChange = GitChangeKind.Renamed, WorktreeChange = GitChangeKind.None });
        await SelectedOnMapAsync(page, "src/before.cs");
        Assert.Equal("src/after.cs", page.Tree.SelectedRow?.FilePath);
    }

    /// <summary>Beside the map the tree is filtered with the search of the map, and in the list with that of the list.</summary>
    [Fact]
    public async Task The_tree_has_the_search_of_the_view_that_shows_it()
    {
        await using var page = await OpenOutlineAsync(Changed(FileName), Changed("src/b.cs"));
        string Files() => string.Join(' ', page.Tree.Rows.Where(r => r.FilePath is not null).Select(r => r.FilePath));

        await page.TypeInSearchAsync("b.cs");
        await page.UntilAsync(() => Files() == "src/b.cs", "the search of the map");
        await page.ToggleAsync();
        await page.WhenAsync(ShowsWorking);
        await page.UntilAsync(() => Files() == "src/a.cs src/b.cs", "all files");
        await page.TypeInSearchAsync("a.cs");
        await page.UntilAsync(() => Files() == "src/a.cs", "the search of the list");
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await SelectedOnMapAsync(page, null);
        if (!(await page.Renderer.HtmlAsync()).Contains("git-changes-tree__row--section"))
            await page.Renderer.ClickAsync("Outline");
        await page.UntilAsync(() => Files() == "src/b.cs", "the search of the map again");
    }

    /// <summary>The map is shown, with this number of uncommitted files at the switch.</summary>
    private static Task<string> KnowsAsync(ChangesPageFixture page, int files) => page.WhenAsync(html => Waiting(html) == (files == 0 ? "" : files.ToString()));

    /// <summary>The number at the switch, as it is seen.</summary>
    private static string Waiting(string html) => Regex.Match(html, "<span class=\"git-changes-header__count\" aria-hidden=\"true\">([^<]*)</span>").Groups[1].Value;

    /// <summary>The words that a screen reader is told when they appear.</summary>
    private static string Said(string html) => Regex.Match(html, "<span class=\"visually-hidden\" role=\"status\">([^<]*)</span>\\s*<button[^>]*aria-label=\"Branch Activity\"").Groups[1].Value.Trim();

    /// <summary>An agent works: it edits and commits again and again. The person watches it.</summary>
    [Fact]
    public async Task The_map_stays_while_files_change_and_are_committed_and_the_number_follows()
    {
        await using var page = await OpenAsync();
        Assert.Equal("", Said(await page.WhenAsync(ShowsActivity)));

        for (var i = 0; i < 2; i++)
        {
            await page.ScanAsync(files: Changed(FileName));
            var html = await KnowsAsync(page, 1);
            Assert.True(ShowsActivity(html));
            Assert.Contains("title=\"Show the working changes - 1 uncommitted file\"", Button(html, "Branch Activity"));
            Assert.DoesNotContain("git-changes-header__dot", html);
            Assert.Equal("There are uncommitted changes", Said(html));

            // The words are the same for every number, so they are read once.
            await page.ScanAsync(files: [Changed(FileName), Changed("src/b.cs")]);
            html = await KnowsAsync(page, 2);
            Assert.Contains("title=\"Show the working changes - 2 uncommitted files\"", Button(html, "Branch Activity"));
            Assert.Equal("There are uncommitted changes", Said(html));

            await page.ScanAsync();
            html = await KnowsAsync(page, 0);
            Assert.True(ShowsActivity(html));
            Assert.Contains("title=\"Show the working changes\"", Button(html, "Branch Activity"));
            Assert.Equal("", Said(html));
        }

        Assert.Equal(1, page.Maps);
        Assert.Empty(Remembered(page));
    }

    /// <summary>To commit by hand is one click to the list, and it is still there for the next commit.</summary>
    [Fact]
    public async Task The_list_that_the_person_chose_stays_when_everything_is_committed()
    {
        await using var page = await OpenAsync(Changed(FileName));
        await page.WhenAsync(ShowsActivity);
        await page.ToggleAsync();
        Assert.Equal("", Waiting(await page.WhenAsync(ShowsWorking)));

        await page.ScanAsync();
        await page.UntilAsync(() => page.Field<BranchActivityStatus?>("_activityStatus")?.UncommittedFiles == 0, "the page knows");
        await page.CallAsync("LoadAsync");

        Assert.Contains(">No changes<", await page.Renderer.HtmlAsync());
        Assert.Equal(["ExplicitWorking"], Remembered(page));
    }

    [Fact]
    public async Task New_changes_and_a_new_history_do_not_end_a_review()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.WhenKnownAsync(_ => true, "the first state"); // it is a new history too, and must not stand for the one below
        await page.ReviewAsync();
        page.Reviews.Answers["IsOnBranchAsync"] = _ => Task.FromResult(false);

        await page.ScanAsync(files: Changed(FileName));
        await KnowsAsync(page, 1); // a review belongs to Activity
        await page.RewriteHistoryAsync();

        var html = await page.WhenAsync(h => h.Contains("Return to current branch"));
        Assert.True(ShowsReview(html));
        await page.Renderer.ClickAsync("Return to current branch");
        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));
        Assert.Contains("There are uncommitted changes", await page.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_removed_feature_gives_way_to_the_workspace()
    {
        await using var page = await OpenFeatureAsync();

        await page.RemoveFeatureAsync(page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value);

        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_selectedContextId") == page.Workspace, "the Workspace");
        Assert.DoesNotContain("context=", page.Url.Uri);
    }

    [Fact]
    public async Task A_review_of_a_removed_feature_stays_until_the_person_leaves_it()
    {
        await using var page = await OpenFeatureAsync();
        await page.ReviewAsync();
        var feature = page.Field<WorkspaceFeatureContextId?>("_selectedContextId");

        await page.RemoveFeatureAsync(feature!.Value);
        await page.UntilAsync(() => page.Field<ChangesPageMode>("_mode").IsContextRemoved, "it is known");
        Assert.True(ShowsReview(await page.Renderer.HtmlAsync()));
        Assert.Equal(feature, page.Field<WorkspaceFeatureContextId?>("_selectedContextId"));

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_selectedContextId") == page.Workspace, "the Workspace");
    }

    [Theory]
    [InlineData("working")]
    [InlineData("activity")]
    [InlineData("review")]
    public async Task Another_context_starts_with_what_was_chosen_there(string from)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed(FileName));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, files: Changed("src/feature.cs"));
        page.Remember(context => context == feature.Value == (from == "working") ? "Auto" : "ExplicitWorking");
        await page.OpenAsync();
        await page.WhenAsync(from == "working" ? ShowsWorking : ShowsActivity);
        if (from == "review")
            await page.ReviewAsync();
        await page.TypeInSearchAsync("");

        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(feature));

        var html = await page.WhenAsync(from == "working" ? ShowsActivity : ShowsWorking);
        Assert.False(ShowsReview(html));
        if (from == "working")
            Assert.Equal(feature, page.Map.ContextId);
        else
            // Its history is not watched: nobody looked at it.
            Assert.DoesNotContain(page.Histories.Named("EnsureWatchedAsync"), a => Equals(a[0], feature));
    }

    /// <summary>
    /// A map stores what was seen when it ends, and the bridge gets it from there at the next visit. So it has to end before the
    /// browser is asked what it remembers: a commit seen in the last moment would count as new otherwise.
    /// </summary>
    [Theory]
    [InlineData("context")]
    [InlineData("page")]
    public async Task What_was_seen_last_is_stored_before_it_is_read_again(string how)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature);
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") == 1, "the map");
        await page.UntilAsync(() => page.Field<bool>("_isBridgeOpen"), "the bridge");
        page.Browser.Forget();

        await (how == "page" ? page.ReplacePageAsync() : page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(feature)));
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") == 1, "the next map");

        List<string> calls = [.. page.Browser.Calls.Select(c => c.Name)];
        Assert.InRange(calls.IndexOf("dispose"), 0, calls.IndexOf("grayMoonActivity.host.remembered") - 1);
    }

    [Fact]
    public async Task A_page_that_replaces_another_one_keeps_the_bridge()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);

        await page.ReplacePageAsync();
        await page.WhenAsync(ShowsActivity);
        await page.ScanAsync(files: Changed(FileName));

        await KnowsAsync(page, 1);
    }

    [Fact]
    public async Task A_search_that_ends_with_the_page_is_taken_quietly()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.OnPageAsync(() => page.Map.OnSearchChanged.InvokeAsync(new BranchActivitySearch("api", 2, 0, [])));
        await page.WhenAsync(html => html.Contains("1 of 2"));
        var search = page.Map.OnSearchChanged;

        await page.Renderer.DisposeAsync();

        Assert.Null(await Record.ExceptionAsync(() => page.OnPageAsync(() => search.InvokeAsync(null))));
        Assert.NotNull(page.Field<BranchActivitySearch?>("_activityMatches"));
    }

    [Fact]
    public async Task The_bridge_ends_with_the_page()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        var bridge = page.Bridge;

        await page.Renderer.DisposeAsync();

        // A page that is gone hears nothing, and neither does anybody who asks after it.
        var updates = 0;
        using var subscription = bridge.Subscribe(act => act(), _ => { updates++; return Task.CompletedTask; });
        await page.ScanAsync(files: Changed(FileName));
        Assert.False(bridge.IsBusy);
        Assert.Equal(0, updates);
    }

    [Fact]
    public async Task Refresh_scans_and_checks_the_histories_in_activity_only()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.Renderer.ClickLabelledAsync("Refresh");
        await page.UntilAsync(() => page.Scanner.Named("ScanWorkspaceAsync").Count == 1, "the scan");
        Assert.Empty(page.Histories.Named("RequestRefreshAsync"));

        await page.ToggleAsync();
        await page.WhenAsync(h => !Button(h, "Refresh").Contains("disabled"));
        await page.Renderer.ClickLabelledAsync("Refresh");

        await page.UntilAsync(() => page.Scanner.Named("ScanWorkspaceAsync").Count == 2, "the second scan");
        await page.UntilAsync(() => page.Histories.Named("RequestRefreshAsync").Count == 1, "the histories");

        // The map is still there behind the review, and nobody looks at it.
        await page.ReviewAsync();
        await page.WhenAsync(h => !Button(h, "Refresh").Contains("disabled"));
        await page.Renderer.ClickLabelledAsync("Refresh");
        await page.UntilAsync(() => page.Scanner.Named("ScanWorkspaceAsync").Count == 3, "the third scan");
        Assert.Single(page.Histories.Named("RequestRefreshAsync"));
    }

    /// <summary>The histories do not depend on the status scan, so a scan that runs keeps nobody from checking them.</summary>
    [Fact]
    public async Task A_running_scan_does_not_hold_refresh_in_activity()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        var scan = page.Hold<GitChangesScanOutcome>();
        page.Scanner.Answers["ScanWorkspaceAsync"] = _ => scan.Task;
        await page.Renderer.ClickLabelledAsync("Refresh");
        Assert.Contains("disabled", Button(await page.WhenAsync(h => Button(h, "Refresh").Contains("disabled")), "Refresh"));
        await page.UntilAsync(() => page.Scanner.Named("ScanWorkspaceAsync").Count == 1, "the scan");

        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        Assert.DoesNotContain("disabled", Button(await page.Renderer.HtmlAsync(), "Refresh"));
        await page.Renderer.ClickLabelledAsync("Refresh");

        await page.UntilAsync(() => page.Histories.Named("RequestRefreshAsync").Count == 1, "the histories");
        Assert.Single(page.Scanner.Named("ScanWorkspaceAsync"));
        Assert.Empty(page.Toasts.Toasts);
        scan.SetResult(GitChangesScanOutcome.Scanned);
    }

    /// <summary>The scan has read the files, and the page still loads what it found: what changed since then needs a scan of its own.</summary>
    [Fact]
    public async Task Refresh_in_activity_is_not_lost_when_the_scan_before_it_is_ending()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => !page.IsScanRunning, "no scan runs");
        var (scans, end) = (page.Scanner.Named("ScanWorkspaceAsync").Count, page.HoldDatabase());
        await page.Renderer.ClickLabelledAsync("Refresh");
        await page.UntilAsync(() => end.IsAsked, "the page loads what the scan found");

        await page.Renderer.ClickLabelledAsync("Refresh");
        await page.Renderer.ClickLabelledAsync("Refresh");
        Assert.True(page.IsScanRunning);
        Assert.Equal(scans + 1, page.Scanner.Named("ScanWorkspaceAsync").Count);
        end.Release();

        await page.UntilAsync(() => page.Scanner.Named("ScanWorkspaceAsync").Count > scans + 1 && !page.IsScanRunning, "the scan that was asked for");
        Assert.Equal(scans + 2, page.Scanner.Named("ScanWorkspaceAsync").Count);
        Assert.Empty(page.Toasts.Toasts);
    }

    /// <summary>Abort ends the refresh, also the one that waits.</summary>
    [Fact]
    public async Task Abort_ends_the_refresh_that_waits_too()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        var scan = page.Hold<GitChangesScanOutcome>();
        page.Scanner.Answers["ScanWorkspaceAsync"] = args => scan.Task.WaitAsync((CancellationToken)args[2]!);
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await page.Renderer.ClickLabelledAsync("Refresh");
        await page.UntilAsync(() => page.Scanner.Named("ScanWorkspaceAsync").Count == 1, "the scan");
        await page.Renderer.ClickLabelledAsync("Refresh");

        await page.CallAsync("AbortScan");

        await page.UntilAsync(() => !page.IsScanRunning, "the end");
        await page.Renderer.HtmlAsync();
        Assert.Single(page.Scanner.Named("ScanWorkspaceAsync"));
    }

    [Fact]
    public async Task Refresh_scans_nothing_for_a_feature_that_is_gone()
    {
        await using var page = await OpenFeatureAsync();
        await page.ReviewAsync();
        await page.RemoveFeatureAsync(page.Field<WorkspaceFeatureContextId?>("_selectedContextId")!.Value);
        await page.UntilAsync(() => page.Field<ChangesPageMode>("_mode").IsContextRemoved, "it is known");

        await page.Renderer.ClickLabelledAsync("Refresh");

        Assert.Empty(page.Scanner.Named("ScanWorkspaceAsync"));
        Assert.Contains("was removed", page.Toasts.Message);
    }

    // ---- nothing takes the list away

    [Fact]
    public async Task A_commit_that_leaves_nothing_stays_in_the_list_with_its_result()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.CallAsync("OnWorkspaceCommitMessageInput", new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Message" });
        page.Operations.Answers["CommitAsync"] = _ => Task.FromResult(new GitChangesCommitResult { Success = true, Snapshot = page.Snapshot() });

        await page.CallAsync("CommitWorkspaceAsync", WorkspaceCommitMode.All, false);

        await page.UntilAsync(() => page.Toasts.Toasts.Any(t => t.Message.Contains("Committed")) && !page.IsJobRunning, "the result");
        await page.UntilAsync(() => page.Field<BranchActivityStatus?>("_activityStatus")?.UncommittedFiles == 0, "the page knows");
        await page.WhenAsync(h => h.Contains(">No changes<"));
        Assert.Equal(0, page.Maps);
    }

    [Fact]
    public async Task A_question_is_not_taken_away_when_the_changes_are_gone_and_its_answer_counts()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.OnPageAsync(() => page.Tree.OnDiscard.InvokeAsync(new(page.Ctx.WorkspaceRepositoryId, GrayMoon.Common.Git.GitChangeOperationScope.ExplicitPaths, [FileName], "f")));

        await page.ScanAsync();
        await page.UntilAsync(() => page.Field<BranchActivityStatus?>("_activityStatus")?.UncommittedFiles == 0, "the page knows");
        Assert.Contains("modal-dialog", await page.Renderer.HtmlAsync());

        await page.CallAsync("OnConfirmModalYesAsync");
        await page.UntilAsync(() => page.Mutations.Count == 1, "it is done");
        Assert.Equal(0, page.Maps);
    }

    [Fact]
    public async Task What_was_typed_is_there_again_when_there_are_changes_again()
    {
        await using var page = await OpenListAsync(Changed(FileName));
        await page.CallAsync("OnWorkspaceCommitMessageInput", new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "half a mess" });

        await page.ScanAsync();
        await page.CallAsync("LoadAsync");
        await page.WhenAsync(h => h.Contains(">No changes<"));
        await page.ScanAsync(files: Changed(FileName));
        await page.CallAsync("LoadAsync");

        Assert.Contains("half a mess</textarea>", await page.WhenAsync(h => h.Contains("git-changes-commit-message")));
        Assert.Empty(Remembered(page));
    }

    // ---- a link with a filter

    [Theory]
    [InlineData(true, "ExplicitActivity")]
    [InlineData(false, "ExplicitActivity")]
    [InlineData(true, "Auto")]
    [InlineData(false, "Auto")]
    public async Task A_link_with_a_filter_shows_the_files_and_changes_no_choice(bool isPageOpen, string intent)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: [Changed(FileName), Changed("src/b.cs")]);
        page.Remember(_ => intent);
        await page.OpenAsync(isPageOpen ? null : "a.cs");
        if (isPageOpen)
        {
            await page.WhenAsync(ShowsActivity);
            await page.ReviewAsync();
            await page.FollowLinkAsync("a.cs");
        }

        var html = await page.WhenAsync(ShowsWorking);

        Assert.Contains("value=\"a.cs\"", html);
        Assert.False(ShowsReview(html));
        await page.UntilAsync(() => page.Field<bool>("_isBridgeOpen"), "the bridge");
        Assert.True(ShowsWorking(await page.Renderer.HtmlAsync()));
        Assert.Equal([FileName], page.Tree.Rows.Where(r => r.FilePath is not null).Select(r => r.FilePath));
        Assert.Empty(Remembered(page));
    }

    // ---- what goes wrong is said

    [Fact]
    public async Task Changes_that_could_not_be_loaded_are_said_over_the_map_and_over_a_review()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        page.Reads.Answers["GetContextSummariesAsync"] = _ => throw new InvalidOperationException("locked");
        await page.CallAsync("LoadAsync");

        const string text = "The working changes could not be loaded.";
        Assert.Contains(text, await page.Renderer.HtmlAsync());
        await page.ReviewAsync();
        Assert.Contains(text, await page.Renderer.HtmlAsync());

        page.Reads.Answers.Remove("GetContextSummariesAsync");
        await page.CallAsync("LoadAsync");
        Assert.DoesNotContain(text, await page.Renderer.HtmlAsync());
    }

    /// <summary>The page does not go over to the list by itself: the view says what is wrong in the place of the map, and its panel has the files.</summary>
    [Fact]
    public async Task An_activity_that_cannot_be_opened_is_said_and_can_be_tried_again()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed(FileName));
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        await page.OpenAsync();

        var html = await page.WhenAsync(h => h.Contains("could not be opened"));
        // Once for a screen reader: the message is the alert, and nothing else says it.
        Assert.Single(Regex.Matches(html, ">Branch Activity could not be opened"));
        Assert.Matches("role=\"alert\"[^>]*>\\s*<div class=\"gm-callout__body\">\\s*<div class=\"gm-callout__title\">Branch Activity could not be opened", html);
        Assert.False(ShowsWorking(html));
        Assert.Equal(0, page.Browser.Count("grayMoonActivity.host.mount"));
        // What opened halfway is closed: it would tell a number once, and never correct it.
        Assert.Single(page.HistoryNews.Named("remove_Changed"));
        // The way to the files is there, and no number that nobody knows.
        Assert.Equal("", Waiting(html));
        await page.ToggleAsync();
        await page.WhenAsync(ShowsWorking);
        await page.ToggleAsync();
        await page.WhenAsync(h => !ShowsWorking(h) && h.Contains("could not be opened"));
        Assert.Equal(0, page.Browser.Count("grayMoonActivity.host.mount"));

        // The button that was pressed is gone after it: the focus is not lost with it.
        page.Browser.Forget();
        await page.Renderer.ClickAsync("Try again");
        html = await page.WhenAsync(h => h.Contains("could not be opened"));
        Assert.Matches($"<button[^>]* id=\"{Focused(page)}\"[^>]*>Try again", html);

        page.HistoryNews.Answers.Remove("add_Changed");
        page.Browser.Forget();
        await page.Renderer.ClickAsync("Try again");
        await page.WhenAsync(h => ShowsActivity(h) && !h.Contains("could not be opened"));
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") == 1, "the map");
        Assert.Equal("git-changes-filter", Focused(page));
        await KnowsAsync(page, 1);
        Assert.Equal(3, page.HistoryNews.Named("add_Changed").Count); // It listens now, and does not only look as if it did.

        static string Focused(ChangesPageFixture page) => (string)Assert.Single(page.Browser.Calls, c => c.Name == "focusElement").Args[0]!;
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(Microsoft.JSInterop.JSDisconnectedException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task A_browser_that_is_gone_breaks_nothing(Type failure)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        var exception = (Exception)Activator.CreateInstance(failure, "gone")!;
        page.Browser.Failures["grayMoonActivity.host.remembered"] = page.Browser.Failures["grayMoonActivity.host.remember"] = page.Browser.Failures["focusElement"] = exception;
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);

        await page.OnPageAsync(() => page.Map.OnSearchRequested.InvokeAsync());
        await page.ToggleAsync();

        await page.WhenAsync(ShowsWorking);
        Assert.Empty(page.Toasts.Toasts);
    }

    [Fact]
    public async Task A_search_box_that_cannot_be_reached_is_said()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        page.Browser.Failures["focusElement"] = new Microsoft.JSInterop.JSException("focusElement is not a function");

        await page.OnPageAsync(() => page.Map.OnSearchRequested.InvokeAsync());

        Assert.Contains("search box", page.Toasts.Message);
    }

    [Fact]
    public async Task Without_the_worker_the_buttons_stay_and_refresh_starts_nothing()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        page.Ctx.WorkerBridge.IsWorkerConnected = false;

        var html = await page.Renderer.HtmlAsync();
        Assert.DoesNotContain("disabled", Button(html, "Refresh"));
        Assert.DoesNotContain("disabled", Button(html, "Branch Activity"));
        await page.Renderer.ClickLabelledAsync("Refresh");

        Assert.Empty(page.Scanner.Named("ScanWorkspaceAsync"));
        Assert.Empty(page.Histories.Named("RequestRefreshAsync"));
        Assert.Empty(page.Toasts.Toasts);
    }

    [Fact]
    public async Task Histories_that_cannot_be_checked_are_said_and_can_be_tried_again()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.Histories.Answers["EnsureWatchedAsync"] = _ => Task.FromException(new InvalidOperationException("locked"));
        await page.OpenAsync();
        await page.WhenAsync(h => h.Contains("The histories could not be checked."));

        page.Histories.Answers.Remove("EnsureWatchedAsync");
        await page.Renderer.ClickAsync("Try again");

        await page.WhenAsync(h => !h.Contains("The histories could not be checked."));
    }

    private const string NotChecked = "The histories could not be checked.";

    [Fact]
    public async Task Refresh_that_works_ends_the_message_about_the_histories()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        page.Histories.Answers["EnsureWatchedAsync"] = _ => Task.FromException(new InvalidOperationException("locked"));
        await page.OpenAsync();
        await page.WhenAsync(h => h.Contains(NotChecked) && !Button(h, "Refresh").Contains("disabled"));

        page.Histories.Answers.Remove("EnsureWatchedAsync");
        await page.Renderer.ClickLabelledAsync("Refresh");

        await page.WhenAsync(h => !h.Contains(NotChecked));
    }

    /// <summary>The check of the opened page takes long. The person went to the list and back, which checks again and works, and then the first one fails.</summary>
    [Fact]
    public async Task An_older_check_that_fails_late_says_nothing()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync();
        var held = page.Hold<bool>();
        page.Histories.Answers["EnsureWatchedAsync"] = _ => (Task)held.Task;
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Histories.Named("EnsureWatchedAsync").Count == 1, "the first check");
        await page.ToggleAsync();
        await page.WhenAsync(h => !ShowsActivity(h));
        page.Histories.Answers.Remove("EnsureWatchedAsync");
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Histories.Named("EnsureWatchedAsync").Count == 2, "the second check");
        await page.OnPageAsync(() => Task.CompletedTask); // it ends in the same turn of the page

        held.SetException(new InvalidOperationException("locked"));
        await page.OnPageAsync(() => Task.CompletedTask); // the page has heard of it
        // Whatever it makes the page show is there when a later state of the bridge is. That one has the first history.
        Assert.Null(page.Field<BranchActivityStatus?>("_activityStatus")?.Repositories[0].TipSha);
        await page.RewriteHistoryAsync();
        await page.WhenKnownAsync(s => s.Repositories[0].TipSha is not null, "the history");

        Assert.DoesNotContain(NotChecked, await page.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_renewal_that_fails_while_the_map_is_open_is_said()
    {
        await using var page = await OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Histories.Named("EnsureWatchedAsync").Count == 1, "the first check");
        page.Histories.Answers["EnsureWatchedAsync"] = _ => Task.FromException(new InvalidOperationException("locked"));

        page.PassDays();

        await page.WhenAsync(h => h.Contains(NotChecked));
    }

    [Fact]
    public void The_app_loads_the_scripts_in_their_order_and_the_style_before_the_scoped_ones()
    {
        var app = File.ReadAllText(Path.Combine(AppSource(), "Components", "App.razor"));

        Assert.Equal(["model", "layout", "scene", "camera", "playback", "state", "sound", "fade", "sky", "host"],
            Regex.Matches(app, "js/activity/activity-([a-z-]+)\\.js").Select(m => m.Groups[1].Value).Where(n => !n.StartsWith("renderer", StringComparison.Ordinal)));
        Assert.True(app.IndexOf("css/branch-activity.css", StringComparison.Ordinal) is > 0 and var style && style < app.IndexOf("GrayMoon.App.styles.css", StringComparison.Ordinal));
    }

    private static async Task<ChangesPageFixture> OpenAsync(params GrayMoon.Common.Git.GitChangeEntry[] files)
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: files);
        await page.OpenAsync();
        return page;
    }

    private static async Task<ChangesPageFixture> OpenListAsync(params GrayMoon.Common.Git.GitChangeEntry[] files)
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: files);
        await page.OpenListAsync();
        return page;
    }

    private static async Task<ChangesPageFixture> OpenFeatureAsync()
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: Changed(FileName));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature);
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        page.Url.NavigateTo($"/workspaces/{page.Ctx.WorkspaceId}/changes?context={feature.Value}");
        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(feature));
        await page.UntilAsync(() => page.Field<BranchActivityView?>("_activityView")?.ContextId == feature, "the map of the Feature");
        await page.WhenAsync(ShowsActivity);
        return page;
    }

    private static List<string?> Remembered(ChangesPageFixture page) =>
        page.Browser.Calls.Where(c => c.Name == "grayMoonActivity.host.remember")
            .Select(c => (string?)c.Args[2]!.GetType().GetProperty("intent")!.GetValue(c.Args[2])).ToList();

    private static string Button(string html, string label) => Regex.Match(html, $"<button[^>]*aria-label=\"{label}\"[^>]*>").Value;
}
