using System.Data.Common;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.App.Tests.HistoricalChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.ChangesPage.ChangesPageFixture;

namespace GrayMoon.App.Tests.ChangesPage;

/// <summary>
/// The page is as it was when the person comes back to it: from another page (<see cref="ReplacePageAsync"/>), another Feature, or after a reload, when only
/// the browser remembers. What the map itself keeps is in ActivityStateScriptTests and ActivityMemoryScriptTests.
/// </summary>
public sealed class ChangesPageMemoryTests
{
    private const string FileName = "src/a.cs";

    /// <summary>The ways to come back.</summary>
    public static TheoryData<string> Ways => ["another page", "reload"];

    private static async Task<(ChangesPageFixture Page, BrowserMemory Memory)> OpenAsync(bool isList = false, string? query = null)
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: [Changed(FileName), Changed("src/b.cs"), Changed("docs/c.md")]);
        page.Reviews.Answers["GetChangeTreeAsync"] = args => new FakeHistory()
            .Changed(FakeHistory.ApiRange, FakeHistory.Change("src/x.cs"), FakeHistory.Change("docs/y.cs"))
            .GetChangeTreeAsync((HistoricalMoment)args[0]!, (HistoricalComparison)args[1]!, (IReadOnlyList<int>?)args[2], (CancellationToken)args[3]!);
        page.Reviews.Answers["GetFileDiffAsync"] = _ => Task.FromResult(new HistoricalAnswer<GitRevisionFileDiff>(HistoricalOutcome.Failed, Error: "not here"));
        var memory = page.KeepInBrowser();
        if (isList)
            memory.Of(page.Workspace.Value)["intent"] = "ExplicitWorking";
        await page.OpenAsync(query);
        await page.WhenAsync(isList || query is not null ? ShowsWorking : ShowsActivity);
        if (isList || query is not null)
            await page.UntilAsync(() => page.Field<Task>("_initialLoadTask").IsCompleted, "the files");
        return (page, memory);
    }

    private static async Task ComeBackAsync(ChangesPageFixture page, string way, Func<string, bool> ready)
    {
        // A reload ends the circuit, and with it what it remembers.
        if (way == "reload")
            page.Get<WorkspaceGitChangesSelectionMemory>().Forget(page.Ctx.WorkspaceId, page.Workspace);
        var before = page.Page;
        await page.ReplacePageAsync();
        Assert.NotSame(before, page.Page);
        await page.WhenAsync(ready);
    }

    // ---- the review

    [Fact]
    public async Task An_open_review_is_open_again_with_its_commit_and_comparison()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync(new BranchActivityReview { Generation = "g", StepIndex = 3, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit, Comparison = "branch" });
        await page.WhenAsync(ShowsReview);
        var moment = page.Review.Moment;

        await ComeBackAsync(page, "another page", ShowsReview);

        Assert.Equal(moment, page.Review.Moment);
        Assert.Single(page.Reviews.Named("OpenStepAsync"));
        Assert.Equal(HistoricalComparison.BranchToHere, page.Review.Comparison);
        // The map is behind it, for the way back.
        Assert.False(page.Map.IsShown);
        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");
        await page.WhenAsync(ShowsActivity);
        Assert.True(page.Map.IsShown);
    }

    [Theory]
    [InlineData("opened with it")]
    [InlineData("selected in it")]
    public async Task The_file_of_a_review_is_selected_again(string how)
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync(new BranchActivityReview { Generation = "g", StepIndex = 3, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit, Path = how == "opened with it" ? "docs/y.cs" : null });
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("2 files"));
        if (how == "selected in it")
            await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == "docs/y.cs"), false, false)));

        await ComeBackAsync(page, "another page", h => ShowsReview(h) && h.Contains("2 files"));

        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == "docs/y.cs", "the file");
    }

    [Fact]
    public async Task The_comparison_the_closed_folders_and_the_search_of_a_review_come_back()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync();
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("2 files"));
        page.Browser.Forget();
        await page.OnPageAsync(() => page.Review.ComparisonChanged.InvokeAsync(HistoricalComparison.BranchToHere));
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("2 files"));
        // It is about this review: the map hears nothing of it.
        Assert.Equal(HistoricalComparison.BranchToHere, page.Review.Comparison);
        lock (page.Browser.Calls)
            Assert.DoesNotContain(page.Browser.Calls, c => c.Name.StartsWith("grayMoonActivity.", StringComparison.Ordinal));
        await page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(page.Tree.Rows.Single(r => r.Label == "docs")));
        await page.TypeInSearchAsync("cs");
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == "docs/y.cs");

        await ComeBackAsync(page, "another page", h => ShowsReview(h) && h.Contains("2 files"));

        Assert.Equal(HistoricalComparison.BranchToHere, page.Review.Comparison);
        Assert.Equal("cs", page.Review.FilterQuery);
        Assert.Contains(page.Tree.Rows, r => r.FilePath == "src/x.cs");
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == "docs/y.cs");
    }

    /// <summary>The search hides the open file. It is not gone, so it is there again, also in the memory.</summary>
    [Fact]
    public async Task The_open_file_of_a_review_comes_back_when_the_search_hides_it()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync(new BranchActivityReview { Generation = "g", StepIndex = 3, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit, Path = "docs/y.cs" });
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("2 files"));
        await page.TypeInSearchAsync("zzzz");

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await ComeBackAsync(page, "another page", h => ShowsReview(h) && h.Contains("of 2 files"));
            await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == "docs/y.cs", "the file");
            Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath is not null);
        }

        await page.TypeInSearchAsync("");
        Assert.Contains(page.Tree.Rows, r => r.Key == page.Tree.SelectedRow!.Key);
    }

    [Theory]
    [InlineData("Back to Branch Activity")]
    [InlineData("Branch Activity")]
    public async Task A_review_that_was_left_stays_closed(string button)
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync();
        await page.WhenAsync(ShowsReview);
        await page.Renderer.ClickLabelledAsync(button);
        Func<string, bool> shown = button == "Branch Activity" ? ShowsWorking : ShowsActivity;
        await page.WhenAsync(shown);

        await ComeBackAsync(page, "another page", shown);

        Assert.Null(page.Field<HistoricalMoment?>("_moment"));
    }

    [Fact]
    public async Task A_review_whose_commit_is_gone_opens_the_map_and_says_it_once()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync();
        await page.WhenAsync(ShowsReview);
        page.Reviews.Answers["IsOnBranchAsync"] = _ => Task.FromResult(false);

        await ComeBackAsync(page, "another page", ShowsActivity);
        Assert.Equal("This commit is no longer in the history of the branch.", Assert.Single(page.Toasts.Toasts).Message);

        await ComeBackAsync(page, "another page", ShowsActivity);
        await page.UntilAsync(() => page.Field<bool>("_isIntentKnown"), "the page is open");
        Assert.Single(page.Toasts.Toasts);
    }

    [Fact]
    public async Task A_review_that_cannot_be_checked_opens_the_map_and_is_tried_again_the_next_time()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync();
        await page.WhenAsync(ShowsReview);
        page.Reviews.Answers["IsOnBranchAsync"] = _ => throw new InvalidOperationException("database is locked");

        await ComeBackAsync(page, "another page", ShowsActivity);
        Assert.Contains("could not be opened", Assert.Single(page.Toasts.Toasts).Message);

        page.Reviews.Answers["IsOnBranchAsync"] = _ => Task.FromResult(true);
        await ComeBackAsync(page, "another page", ShowsReview);
    }

    [Fact]
    public async Task A_review_that_opens_does_not_show_the_map_first()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync();
        await page.WhenAsync(ShowsReview);
        var slow = page.Hold<bool>();
        page.Reviews.Answers["IsOnBranchAsync"] = _ => slow.Task;
        var asked = page.Reviews.Named("IsOnBranchAsync").Count;
        await page.ReplacePageAsync();
        await page.UntilAsync(() => page.Reviews.Named("IsOnBranchAsync").Count > asked, "the question");

        var html = await page.Renderer.HtmlAsync();
        Assert.False(ShowsActivity(html) || ShowsWorking(html) || ShowsReview(html));

        slow.SetResult(true);
        await page.WhenAsync(ShowsReview);
    }

    /// <summary>What was in the folder is read again, so it is no commit that could be gone.</summary>
    [Fact]
    public async Task A_review_of_uncommitted_files_is_open_again()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync(new BranchActivityReview { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = FileName });
        await page.WhenAsync(ShowsReview);

        await ComeBackAsync(page, "another page", ShowsReview);

        Assert.True(page.Review.Moment.IsUncommitted);
        Assert.Empty(page.Reviews.Named("IsOnBranchAsync"));
        Assert.Equal(new HistoricalFileKey(page.Ctx.RepositoryId, FileName), page.Review.InitialFile);
    }

    /// <summary>The usual case with agents: the file that was read is committed or thrown away while the person looks at something else.</summary>
    [Theory]
    [InlineData(true, "This file was committed.")]
    [InlineData(false, "This file has no uncommitted changes any more.")]
    public async Task An_uncommitted_file_that_is_gone_when_the_person_comes_back_is_said_to_be(bool isCommitted, string said)
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await StoreHistoryAsync(page, "start");
        await page.ScanAsync(files: [Changed(FileName), Changed("src/b.cs")]);
        await page.ReviewAsync(new BranchActivityReview { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = FileName });
        await page.WhenAsync(ShowsReview);
        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == FileName, "the file");

        await page.FollowAddressAsync("/workspaces/1/changes");
        if (isCommitted)
            await StoreHistoryAsync(page, "next", FileName);
        await page.ScanAsync(files: [Changed("src/b.cs")]);
        await ComeBackAsync(page, "another page", h => ShowsReview(h) && h.Contains(said));

        Assert.Null(page.Tree.SelectedRow);
        if (!isCommitted)
            return;
        page.Reviews.Answers["OpenCommitAsync"] = _ => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.Ok, FakeHistory.Moment()));
        await page.Renderer.ClickAsync("Show the commit");
        await page.WhenAsync(h => ShowsReview(h) && !h.Contains("git-changes-uncommitted"));
        Assert.Equal(Rig.Sha("next"), page.Reviews.Named("OpenCommitAsync")[^1][3]);
        Assert.Equal(new HistoricalFileKey(page.Ctx.RepositoryId, FileName), page.Review.InitialFile);
    }

    /// <summary>The history reaches the first commit, so it has no commit before it, and nobody read the file that is gone. An old commit of it is not the one that took it.</summary>
    [Fact]
    public async Task A_file_that_is_gone_before_it_was_read_is_not_said_to_be_in_an_old_commit()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await StoreHistoryAsync(page, "old", FileName, isWhole: true);
        await page.ScanAsync(files: [Changed("src/b.cs")]);

        await page.ReviewAsync(new BranchActivityReview { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = FileName });

        var html = await page.WhenAsync(h => ShowsReview(h) && (h.Contains("This file was") || h.Contains("This file has")));
        Assert.Contains("This file has no uncommitted changes any more.", html);
        Assert.DoesNotContain("Show the commit", html);
    }

    /// <summary>The branch as the App stores it, with the commit that took the file.</summary>
    private static async Task StoreHistoryAsync(ChangesPageFixture page, string tip, string? path = null, bool isWhole = false)
    {
        page.Head = tip;
        await using (var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var history = await db.WorkspaceGitContextBranchHistories.FirstOrDefaultAsync(h => h.WorkspaceFeatureContextId == page.Workspace.Value);
            if (history is null)
                db.Add(history = new WorkspaceGitContextBranchHistory { WorkspaceFeatureContextId = page.Workspace.Value, WorkspaceRepositoryId = page.Ctx.WorkspaceRepositoryId, BranchName = "feature/x", AnchorSha = isWhole ? null : Rig.Sha(tip) });
            (history.TipSha, history.Generation) = (Rig.Sha(tip), history.Generation + 1);
            if (path is not null)
                db.Add(new WorkspaceGitContextCommit { History = history, Sha = Rig.Sha(tip), Ordinal = 1, SpineIndex = 1, Subject = tip, FileCount = 1, Files = [new() { Kind = GitChangeKind.Modified, Path = path }] });
            await db.SaveChangesAsync();
        }

        page.Ctx.Resolve<IBranchHistoryNotifier>().Publish(new BranchHistoryChange(page.Ctx.WorkspaceId, page.Workspace.Value, page.Ctx.RepositoryId, 2));
    }

    /// <summary>The person does not wait for it.</summary>
    [Fact]
    public async Task A_view_that_is_chosen_while_the_review_opens_wins()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync();
        await page.WhenAsync(ShowsReview);
        var slow = page.Hold<bool>();
        page.Reviews.Answers["IsOnBranchAsync"] = _ => slow.Task;
        var asked = page.Reviews.Named("IsOnBranchAsync").Count;
        await page.ReplacePageAsync();
        await page.UntilAsync(() => page.Reviews.Named("IsOnBranchAsync").Count > asked, "the question");

        await page.ToggleAsync();
        await page.WhenAsync(ShowsWorking);
        slow.SetResult(true);

        await page.OnPageAsync(() => Task.CompletedTask);
        Assert.True(ShowsWorking(await page.Renderer.HtmlAsync()));
    }

    // ---- the searches

    [Fact]
    public async Task Each_view_has_its_search_text_again()
    {
        var (page, _) = await OpenAsync(isList: true);
        await using var ending = page;
        await page.TypeInSearchAsync("a.cs");
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await page.TypeInSearchAsync("map");

        await ComeBackAsync(page, "another page", ShowsActivity);

        Assert.Equal("map", page.Map.SearchText);
        Assert.Equal("map", page.Header.FilterQuery);
        await page.ToggleAsync();
        await page.WhenAsync(ShowsWorking);
        Assert.Equal("a.cs", page.Header.FilterQuery);
        await page.UntilAsync(() => page.Tree.Rows.Count(r => r.FilePath is not null) == 1, "the rows");
    }

    [Fact]
    public async Task A_search_that_was_cleared_stays_cleared()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.TypeInSearchAsync("map");
        await page.OnPageAsync(() => page.Header.OnFilterKeyDown.InvokeAsync(new KeyboardEventArgs { Key = "Escape" }));

        await ComeBackAsync(page, "another page", ShowsActivity);

        Assert.Equal("", page.Map.SearchText);
    }

    /// <summary>The link is for this visit: it shows its files, and the next visit is as the last one without a link.</summary>
    [Fact]
    public async Task A_link_with_a_filter_wins_for_its_visit_and_stores_nothing()
    {
        var (page, memory) = await OpenAsync(isList: true);
        await using var ending = page;
        await page.TypeInSearchAsync("a.cs");
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await page.ReviewAsync();
        await page.WhenAsync(ShowsReview);
        var before = (memory.Of(page.Workspace.Value).ToJsonString(), page.Get<WorkspaceGitChangesSelectionMemory>().Of(page.Ctx.WorkspaceId, page.Workspace));

        await page.FollowAddressAsync("/workspaces/1/changes?q=b.cs");
        await page.ReplacePageAsync();
        await page.WhenAsync(ShowsWorking);
        Assert.Equal("b.cs", page.Header.FilterQuery);
        await page.UntilAsync(() => page.Field<Task>("_initialLoadTask").IsCompleted && page.Field<bool>("_isBridgeOpen"), "all of the page");
        Assert.Equal(before, (memory.Of(page.Workspace.Value).ToJsonString(), page.Get<WorkspaceGitChangesSelectionMemory>().Of(page.Ctx.WorkspaceId, page.Workspace)));

        await page.FollowAddressAsync("/workspaces/1/changes");
        await ComeBackAsync(page, "another page", ShowsReview);
    }

    // ---- the list

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task The_closed_folders_of_the_list_are_closed_again(string way)
    {
        var (page, _) = await OpenAsync(isList: true);
        await using var ending = page;
        await page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(page.Tree.Rows.Single(r => r.Label == "docs")));
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == "docs/c.md");

        await ComeBackAsync(page, way, h => ShowsWorking(h) && h.Contains("docs"));

        Assert.Contains(page.Tree.Rows, r => r.FilePath == FileName);
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == "docs/c.md");
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task The_file_of_the_list_is_selected_again(string way)
    {
        var (page, _) = await OpenAsync(isList: true);
        await using var ending = page;
        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == FileName), false, false)));

        await ComeBackAsync(page, way, ShowsWorking);

        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == FileName, "the file");
    }

    // ---- another Feature and back

    [Fact]
    public async Task Each_context_has_its_own_state()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("one");
        await page.ScanAsync(files: [Changed(FileName), Changed("src/b.cs")]);
        await page.ScanAsync(feature, files: [Changed("only/here.cs"), Changed("src/b.cs")]);
        var memory = page.KeepInBrowser();
        foreach (var context in new[] { page.Workspace, feature })
            memory.Of(context.Value)["intent"] = "ExplicitWorking";
        await page.OpenAsync();
        await page.WhenAsync(ShowsWorking);
        await SelectAsync(page, page.Workspace, FileName);

        await page.ChooseAsync(feature);
        await SelectAsync(page, feature, "only/here.cs");
        await page.TypeInSearchAsync("cs");
        await page.ChooseAsync(page.Workspace);
        await FilesOfAsync(page, page.Workspace);
        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == FileName, "the file of the Workspace");
        await page.TypeInSearchAsync("a.cs");

        await page.ChooseAsync(feature);
        await FilesOfAsync(page, feature);
        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == "only/here.cs", "the file of the Feature");
        await page.UntilAsync(() => page.Header.FilterQuery == "cs", "the search of the Feature");
    }

    /// <summary>That the files could not be read does not mean that there are no changes any more.</summary>
    [Fact]
    public async Task A_load_that_failed_does_not_lose_the_search()
    {
        var (page, _) = await OpenAsync(isList: true);
        await using var ending = page;
        await page.TypeInSearchAsync("a.cs");
        page.Reads.Answers["GetContextSummariesAsync"] = _ => throw new InvalidOperationException("database is locked");
        await page.ReplacePageAsync();
        await page.UntilAsync(() => page.Field<string?>("_errorMessage") is not null, "the error");

        page.Reads.Answers.Remove("GetContextSummariesAsync");
        await page.CallAsync("LoadAsync");
        await page.WhenAsync(ShowsWorking);

        Assert.Equal("a.cs", page.Header.FilterQuery);
    }

    /// <summary>A Feature in which nothing was searched goes on with the search of the one before. That is no search of its own: cleared there, it is gone here too.</summary>
    [Theory]
    [InlineData("cleared where it came from")]
    [InlineData("cleared here")]
    public async Task A_search_that_came_along_to_another_Feature_is_not_stored_for_it(string then)
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("one");
        await page.ScanAsync(files: [Changed(FileName), Changed("src/b.cs")]);
        await page.ScanAsync(feature, files: [Changed(FileName), Changed("src/b.cs")]);
        var memory = page.KeepInBrowser();
        foreach (var context in new[] { page.Workspace, feature })
            memory.Of(context.Value)["intent"] = "ExplicitWorking";
        await page.OpenAsync();
        await FilesOfAsync(page, page.Workspace);
        await page.TypeInSearchAsync("a.cs");
        await page.ChooseAsync(feature);
        await FilesOfAsync(page, feature);
        Assert.Equal("a.cs", page.Header.FilterQuery);

        if (then == "cleared here")
            await page.TypeInSearchAsync("");
        await page.ChooseAsync(page.Workspace);
        await FilesOfAsync(page, page.Workspace);
        // Its own text, whatever was done with it elsewhere.
        Assert.Equal("a.cs", page.Header.FilterQuery);
        if (then != "cleared here")
            await page.TypeInSearchAsync("");

        await page.ChooseAsync(feature);
        await FilesOfAsync(page, feature);
        Assert.Equal("", page.Header.FilterQuery);
        await page.UntilAsync(() => page.Tree.Rows.Count(r => r.FilePath is not null) == 2, "all files");
    }

    /// <summary>The page clears the search when no file is left. The person did not do it.</summary>
    [Fact]
    public async Task A_search_that_came_along_is_not_stored_when_the_page_clears_it()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("one");
        await page.ScanAsync(files: [Changed(FileName)]);
        await page.ScanAsync(feature);
        var memory = page.KeepInBrowser();
        foreach (var context in new[] { page.Workspace, feature })
            memory.Of(context.Value)["intent"] = "ExplicitWorking";
        await page.OpenAsync();
        await FilesOfAsync(page, page.Workspace);
        await page.TypeInSearchAsync("a.cs");

        await page.ChooseAsync(feature);
        await FilesOfAsync(page, feature);
        await page.UntilAsync(() => page.Header.FilterQuery == "", "the empty box");

        Assert.Null(page.Get<WorkspaceGitChangesSelectionMemory>().Of(page.Ctx.WorkspaceId, feature).ListSearch);
    }

    /// <summary>Forgetting is not what the person came for.</summary>
    [Fact]
    public async Task What_cannot_be_forgotten_does_not_hold_the_files_back_and_is_tried_once_in_a_visit()
    {
        var asked = new FailingLookUp();
        await using var page = await CreateAsync(o => o.AddInterceptors(asked));
        await page.ScanAsync(files: [Changed(FileName)]);
        page.KeepInBrowser().Of(page.Workspace.Value)["intent"] = "ExplicitWorking";
        await page.OpenAsync();
        await FilesOfAsync(page, page.Workspace);
        await page.TypeInSearchAsync("a.cs");

        asked.IsOn = true;
        await ComeBackAsync(page, "another page", ShowsWorking);
        await FilesOfAsync(page, page.Workspace);
        await page.CallAsync("LoadAsync");

        Assert.Null(page.Field<string?>("_errorMessage"));
        Assert.Contains(page.Tree.Rows, r => r.FilePath == FileName);
        Assert.Equal("a.cs", page.Header.FilterQuery);
        Assert.Equal(1, asked.Count);
    }

    /// <summary>The database is locked when the page asks which contexts are still there.</summary>
    private sealed class FailingLookUp : DbCommandInterceptor
    {
        private readonly HashSet<DbCommand> _commands = new(ReferenceEqualityComparer.Instance); // the services register the options twice

        public bool IsOn { get; set; }
        public int Count => _commands.Count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!IsOn || !Regex.IsMatch(command.CommandText, "^SELECT \"w\"\\.\"WorkspaceFeatureContextId\"\\s+FROM \"WorkspaceFeatureContexts\" AS \"w\"\\s+WHERE \"w\"\\.\"WorkspaceFeatureContextId\" (IN|=)"))
                return ValueTask.FromResult(result);
            _commands.Add(command);
            throw new IOException("database is locked");
        }
    }

    [Fact]
    public async Task A_review_is_open_again_after_another_Feature_was_looked_at()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("one");
        page.KeepInBrowser();
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.ReviewAsync();
        await page.WhenAsync(ShowsReview);

        await page.ChooseAsync(feature);
        await page.WhenAsync(ShowsActivity);
        await page.ChooseAsync(page.Workspace);

        await page.WhenAsync(ShowsReview);
    }

    /// <summary>An old search would hide files, and nobody would know why.</summary>
    [Fact]
    public async Task After_a_reload_no_review_and_no_search_is_there()
    {
        var (page, memory) = await OpenAsync(isList: true);
        await using var ending = page;
        await page.TypeInSearchAsync("a.cs");
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await page.TypeInSearchAsync("map");
        await page.ReviewAsync();
        await page.WhenAsync(ShowsReview);

        await ComeBackAsync(page, "reload", ShowsActivity);

        Assert.Equal("", page.Map.SearchText);
        await page.ToggleAsync();
        await page.WhenAsync(ShowsWorking);
        Assert.Equal("", page.Header.FilterQuery);
        Assert.DoesNotContain("a.cs", memory.Of(page.Workspace.Value).ToJsonString() + string.Concat(memory.Texts.Values));
    }

    [Fact]
    public async Task What_was_remembered_of_a_removed_Feature_goes()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("one");
        page.Get<WorkspaceGitChangesSelectionMemory>().Set(page.Ctx.WorkspaceId, feature, new(page.Ctx.WorkspaceRepositoryId, FileName, false));
        page.Get<WorkspaceGitChangesSelectionMemory>().Set(page.Ctx.WorkspaceId, page.Workspace, new(page.Ctx.WorkspaceRepositoryId, FileName, false));
        await page.RemoveFeatureAsync(feature);

        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);

        await page.UntilAsync(() => page.Get<WorkspaceGitChangesSelectionMemory>().Contexts.All(c => c.ContextId != feature), "it is forgotten");
    }

    /// <summary>The list is drawn with its search from the first time on, so that nothing jumps.</summary>
    [Fact]
    public async Task The_first_list_that_is_drawn_has_the_search_already()
    {
        var (page, _) = await OpenAsync(isList: true);
        await using var ending = page;
        await page.TypeInSearchAsync("a.cs");
        var slow = page.Hold();
        page.Reads.Answers["GetContextAsync"] = args => ReadAsync(args);
        await page.ReplacePageAsync();
        Assert.Equal("a.cs", page.Field<string>("_filterQuery"));

        slow.SetResult();
        await page.WhenAsync(h => ShowsWorking(h) && h.Contains("a.cs"));
        Assert.Equal([FileName], page.Tree.Rows.Select(r => r.FilePath).OfType<string>());

        async Task<WorkspaceGitChangesView> ReadAsync(object?[] args)
        {
            await slow.Task;
            return await page.Get<WorkspaceGitChangesReadService>().GetContextAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
        }
    }

    private static async Task FilesOfAsync(ChangesPageFixture page, WorkspaceFeatureContextId context)
    {
        await page.UntilAsync(() => page.Field<WorkspaceFeatureContextId?>("_treeContextId") == context && page.Field<Task>("_initialLoadTask").IsCompleted, "the files");
        await page.WhenAsync(ShowsWorking);
    }

    private static async Task SelectAsync(ChangesPageFixture page, WorkspaceFeatureContextId context, string path)
    {
        await FilesOfAsync(page, context);
        await page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(page.Tree.Rows.Single(r => r.FilePath == path), false, false)));
    }

    // ---- the panel of the map

    [Fact]
    public async Task The_tab_of_the_panel_comes_from_the_map_and_goes_to_it()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await ReportAsync(page, new BranchActivityPanelTabs(ShowsOutline: true, ListsCommits: false));
        Assert.Matches("aria-pressed=\"true\"[^>]*>Outline<", await page.Renderer.HtmlAsync());

        await page.Renderer.ClickAsync("Commits");
        Assert.Contains("keepPanel(true, true)", page.Browser.Commands);
        await page.Renderer.ClickAsync("Details");
        Assert.Contains("keepPanel(false, true)", page.Browser.Commands);

        // What was on its way when the person pressed does not take it back.
        await ReportAsync(page, new BranchActivityPanelTabs(ShowsOutline: true, ListsCommits: false));
        Assert.Matches("aria-pressed=\"true\"[^>]*>Details<", await page.Renderer.HtmlAsync());
    }

    private static Task ReportAsync(ChangesPageFixture page, BranchActivityPanelTabs panel, BranchActivityPhase phase = BranchActivityPhase.Open) => page.OnPageAsync(() => page.Map.OnReport(
        (int)typeof(BranchActivityView).GetField("_mapNumber", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(page.Map)!,
        new BranchActivityReport { Phase = phase, RepositoryCount = 1, Panel = panel }));

    // ---- Back by the keyboard

    [Fact]
    public async Task Escape_goes_back_from_a_review_as_the_button_does_and_is_heard_only_there()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        Assert.Equal(0, page.Browser.Count("graymoonGitChangesBindReviewEscape"));
        await page.ReviewAsync();
        var html = await page.WhenAsync(ShowsReview);
        Assert.Matches("title=\"Back \\(Esc\\)\"[^>]*aria-label=\"Back to Branch Activity\"[^>]*aria-keyshortcuts=\"Escape\"", html);
        await page.UntilAsync(() => page.Browser.Count("graymoonGitChangesBindReviewEscape") == 1, "Escape is heard");
        page.Browser.Forget();

        await page.OnPageAsync(() => page.Page.BackFromEscapeAsync());

        await page.WhenAsync(ShowsActivity);
        Assert.Null(page.Get<WorkspaceGitChangesSelectionMemory>().Of(page.Ctx.WorkspaceId, page.Workspace).Review);
        await page.UntilAsync(() => page.Browser.Count("graymoonGitChangesUnbindDiffReviewEscape") == 1, "Escape is not heard any more");
        // One that was on its way.
        page.Browser.Forget();
        await page.OnPageAsync(() => page.Page.BackFromEscapeAsync());
        Assert.Equal(0, page.Browser.Count("grayMoonActivity.host.remember"));
    }

    // ---- the whole page for the map

    private const string Expanded = "git-changes-page grid-page--expanded";

    /// <summary>As the Documents page: the same icon and words, Escape gives the header back, and after another view it is so again.</summary>
    [Fact]
    public async Task The_map_can_have_the_whole_page_until_Escape()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await ReportAsync(page, new(false, false));
        var html = await page.WhenAsync(h => h.Contains("Give the map the whole page"));
        Assert.DoesNotContain(Expanded, html);
        // The two have not the same icon.
        Assert.Matches("title=\"Give the map the whole page\"[^>]*aria-pressed=\"false\"[^>]*><i class=\"bi bi-arrows-fullscreen\"", html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "bi-arrows-fullscreen"));

        await page.Renderer.ClickLabelledAsync("Give the map the whole page");
        html = await page.WhenAsync(h => h.Contains(Expanded));
        Assert.Matches("title=\"Show the page header \\(Esc\\)\"[^>]*aria-label=\"Show the page header\"[^>]*aria-pressed=\"true\"[^>]*><i class=\"bi bi-fullscreen-exit\"", html);
        await page.UntilAsync(() => page.Browser.Count("graymoonGitChangesBindReviewEscape") == 1, "Escape is heard");

        // The review has its header, and Escape there goes back to the map as it was.
        await page.ReviewAsync();
        Assert.DoesNotContain(Expanded, await page.WhenAsync(ShowsReview));
        await page.OnPageAsync(() => page.Page.BackFromEscapeAsync());
        await page.WhenAsync(h => ShowsActivity(h) && h.Contains(Expanded));

        // A search that nobody can see in the header goes first.
        await page.TypeInSearchAsync("api");
        await page.OnPageAsync(() => page.Page.BackFromEscapeAsync());
        Assert.Contains(Expanded, await page.Renderer.HtmlAsync());
        Assert.Equal("", page.Map.SearchText);
        page.Browser.Forget();
        await page.OnPageAsync(() => page.Page.BackFromEscapeAsync());
        Assert.DoesNotContain(Expanded, await page.Renderer.HtmlAsync());
        await page.UntilAsync(() => page.Browser.Count("graymoonGitChangesUnbindDiffReviewEscape") == 1, "Escape is not heard any more");
    }

    [Fact]
    public async Task The_key_of_the_search_brings_the_header_back()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await ReportAsync(page, new(false, false));
        await page.Renderer.ClickLabelledAsync("Give the map the whole page");
        await page.WhenAsync(h => h.Contains(Expanded));

        await page.OnPageAsync(() => page.Map.OnSearchRequested.InvokeAsync());

        Assert.DoesNotContain(Expanded, await page.Renderer.HtmlAsync());
        Assert.Contains(page.Browser.Commands, c => c.StartsWith("focusElement", StringComparison.Ordinal));
    }

    /// <summary>A map that is not there has no tools, and the way out stays.</summary>
    [Fact]
    public async Task The_header_can_come_back_while_the_map_is_read_again()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await ReportAsync(page, new(false, false));
        await page.Renderer.ClickLabelledAsync("Give the map the whole page");
        await ReportAsync(page, new(false, false), BranchActivityPhase.Failed);
        Assert.DoesNotContain("Zoom in", await page.WhenAsync(h => h.Contains(Expanded)));

        await page.Renderer.ClickLabelledAsync("Show the page header");

        Assert.DoesNotContain(Expanded, await page.Renderer.HtmlAsync());
    }

    /// <summary>With the tree hidden the button is not there: Escape shows the tree, as in the working changes, and then goes back.</summary>
    [Fact]
    public async Task Escape_first_shows_the_tree_of_a_wide_review()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        page.Reviews.Answers["GetFileDiffAsync"] = _ => Task.FromResult(new HistoricalAnswer<GitRevisionFileDiff>(HistoricalOutcome.Ok, new GitRevisionFileDiff
        {
            Document = new GitDiffDocument { Path = "src/x.cs", Comparison = GitDiffComparison.Revision, State = GitDiffContentState.Normal, OriginalContent = "a", ModifiedContent = "b" },
        }));
        await page.ReviewAsync(new BranchActivityReview { Generation = "g", StepIndex = 3, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit, Path = "src/x.cs" });
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("Hide file tree for wider review"));
        await page.Renderer.ClickLabelledAsync("Hide file tree for wider review");

        await page.OnPageAsync(() => page.Page.BackFromEscapeAsync());
        Assert.Contains("Hide file tree for wider review", await page.WhenAsync(ShowsReview));

        await page.OnPageAsync(() => page.Page.BackFromEscapeAsync());
        await page.WhenAsync(ShowsActivity);
    }

    [Fact]
    public async Task Escape_is_not_heard_any_more_after_the_page_was_left_during_a_review()
    {
        var (page, _) = await OpenAsync();
        await using var ending = page;
        await page.ReviewAsync();
        await page.UntilAsync(() => page.Browser.Count("graymoonGitChangesBindReviewEscape") == 1, "Escape is heard");
        var left = page.Page;
        page.Browser.Forget();

        await page.OnPageAsync(() => left.DisposeAsync().AsTask());

        Assert.Equal(1, page.Browser.Count("graymoonGitChangesUnbindDiffReviewEscape"));
        await page.OnPageAsync(() => left.BackFromEscapeAsync());
        Assert.Equal(0, page.Browser.Count("grayMoonActivity.host.remember"));
    }

    // ---- a map that could not be opened, and links

    /// <summary>The header of a map that is not there offers no search, and Refresh scans the files and asks no map.</summary>
    [Fact]
    public async Task After_the_history_failed_the_header_works_for_no_map()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("one");
        await page.ScanAsync(files: Changed(FileName));
        page.KeepInBrowser();
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        page.Browser.Failures["grayMoonActivity.host.remembered"] = new InvalidCastException("not readable");

        await page.ChooseAsync(feature);
        await page.WhenAsync(h => h.Contains("Branch Activity could not be opened."));

        Assert.True(page.Header.IsFilterDisabled);
        var asked = page.Histories.Calls.Count;
        await page.OnPageAsync(() => page.Header.OnRefresh.InvokeAsync());
        await page.UntilAsync(() => page.Scanner.Named("ScanWorkspaceAsync").Count == 1, "the scan");
        Assert.Equal(asked, page.Histories.Calls.Count);
    }

    /// <summary>The link was followed, and before its context was there the person chose another one.</summary>
    [Fact]
    public async Task A_link_that_a_choice_overtook_does_not_open_the_list_later()
    {
        await using var page = await CreateAsync();
        var (one, two) = (await page.AddFeatureAsync("one"), await page.AddFeatureAsync("two"));
        page.KeepInBrowser();
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        var (isAsked, slow) = (false, page.Hold());
        var contexts = Recorder<IWorkspaceFeatureContextResolver>.Create(page.Get<IWorkspaceFeatureContextResolver>());
        contexts.Answers["GetRequiredAsync"] = args => ReadAsync((WorkspaceFeatureContextId)args[0]!);
        typeof(GrayMoon.App.Components.Pages.WorkspaceGitChanges).GetProperty("ContextNavigation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(
            page.Page, ActivatorUtilities.CreateInstance<WorkspaceContextNavigationService>(page.Get<IServiceProvider>(), contexts.Service));
        await page.FollowAddressAsync($"/workspaces/1/changes?context={one.Value}&q=x");
        await page.UntilAsync(() => isAsked, "the link");

        await page.OnPageAsync(() => page.Header.SelectedContextIdChanged.InvokeAsync(two));
        slow.SetResult();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Field<Task>("_initialLoadTask").IsCompleted && page.Field<bool>("_isIntentKnown"), "the Feature");
        await page.FollowAddressAsync($"/workspaces/1/changes?context={two.Value}");

        await page.OnPageAsync(() => Task.CompletedTask);
        Assert.Equal(two, page.Field<WorkspaceFeatureContextId?>("_selectedContextId"));
        Assert.True(ShowsActivity(await page.Renderer.HtmlAsync()));

        async Task<WorkspaceFeatureContextInfo> ReadAsync(WorkspaceFeatureContextId context)
        {
            if (context == one)
            {
                isAsked = true;
                await slow.Task;
            }

            return await page.Get<IWorkspaceFeatureContextResolver>().GetRequiredAsync(context, page.Ctx.WorkspaceId, CancellationToken.None);
        }
    }
}
